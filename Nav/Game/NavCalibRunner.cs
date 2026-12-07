using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【寻路校准:批量规划 / 实跑】(11-23)。都在主线程 Tick 里推进(NavCalibSystem.PostUpdateEverything)。
    //   规划:每道题 × (不用校准 / 用校准) 各算一次走廊,后台线程一个一个算(同时只跑一个,不抢 CPU),算完回主线程挂到题目上
    //   实跑:一道一道来:传送到起点 → 等落稳 → /nav2/go 同一套(NavRunner.Go StandAt + nearRow)→ 每 10 帧记一次人在哪、在走什么边,
    //        重规划次数涨了记一个重规划点,结束记终点(失败带 reason/detail)。超时就取消记 timeout。
    //        "calib":"both" 每道题先关校准跑一次、再开校准跑一次(NavCalib.Enabled 临时切,跑完放回)。
    // 实跑会传送人、会挖会搭:只在测试世界用(直播世界别跑,用规划就够看)
    public static class NavCalibRunner
    {
        // ---- 规划 ----
        sealed record PlanJob(int Problem, bool Calib);
        static readonly Queue<PlanJob> _planQueue = new();
        static System.Threading.Tasks.Task<PlanRec> _planTask;
        static PlanJob _planNow;
        public static int PlanPending => _planQueue.Count + (_planNow != null ? 1 : 0);

        public static void QueuePlan(int problem, bool calib) => _planQueue.Enqueue(new PlanJob(problem, calib));

        // ---- 实跑 ----
        sealed record RunJob(int Problem, bool Calib, bool Restore = true);
        static readonly Queue<RunJob> _runQueue = new();
        static RunJob _runNow;
        static RunRec _rec;
        static int _stage, _navId, _waitFrames, _lastReplans = -1, _lastCorrReplans = -1;
        static uint _goFrame, _lastSample;
        static System.Diagnostics.Stopwatch _wall = new();
        static bool _savedEnabled = true, _touchedEnabled;
        static TileSnap _snap;
        public static int TimeoutSeconds = 300;
        public static string RunStatus = "空闲";
        public static int RunPending => _runQueue.Count + (_runNow != null ? 1 : 0);
        public static bool Running => _runNow != null;

        public static void QueueRun(int problem, bool calib, bool restore = true) => _runQueue.Enqueue(new RunJob(problem, calib, restore));

        public static void Cancel()
        {
            _planQueue.Clear();
            _runQueue.Clear();
            if (_runNow != null) { if (_navId != 0) NavRunner.Cancel(); Finish("cancelled", "requested", "外部取消"); }
            RunStatus = "已取消";
        }

        public static void Reset()
        {
            _planQueue.Clear(); _planTask = null; _planNow = null;
            _runQueue.Clear(); _runNow = null; _rec = null; _stage = 0; _snap = null;
            if (_touchedEnabled) { NavCalib.Enabled = _savedEnabled; _touchedEnabled = false; }
            RunStatus = "空闲";
        }

        public static void Tick()
        {
            if (Main.gameMenu) return;
            TickPlan();
            TickRun();
        }

        static void TickPlan()
        {
            if (_planTask != null)
            {
                if (!_planTask.IsCompleted) return;
                var p = NavCalib.Find(_planNow.Problem);
                if (_planTask.IsFaulted)
                {
                    DiagLog.Write($"[navcalib] 题 {_planNow.Problem} 规划出错 {_planTask.Exception?.InnerException?.Message}");
                    if (p != null) { p.Plans.Add(new PlanRec { Calib = _planNow.Calib, Reason = "error: " + _planTask.Exception?.InnerException?.Message, At = DateTime.Now.ToString("MM-dd HH:mm:ss") }); Trim(p.Plans); NavCalib.Touch(); }
                }
                else if (p != null)
                {
                    var r = _planTask.Result;
                    p.Plans.Add(r);
                    Trim(p.Plans);
                    NavCalib.Touch();
                    DiagLog.Write($"[navcalib] 题 {p.Id} 规划{(r.Calib ? "(校准)" : "(不校准)")} {(r.Found ? "有路" : r.Reason)} 粗格 {r.Cells.Length} 挖 {r.DigCells} 代价 {r.Cost:0} 校准格 {r.CalibCells} {r.Ms:0}ms");
                }
                _planTask = null; _planNow = null;
            }
            if (_planQueue.Count == 0) return;
            var job = _planQueue.Dequeue();
            var prob = NavCalib.Find(job.Problem);
            var pl = Main.LocalPlayer;
            if (prob == null || pl == null || !pl.active) return;
            var fn = NavRunner.PreparePreview(pl, new TilePos(prob.Fx, prob.Fy), new TilePos(prob.Tx, prob.Ty), job.Calib);
            _planNow = job;
            _planTask = System.Threading.Tasks.Task.Run(fn);
        }

        static void Trim<T>(List<T> list) { while (list.Count > 12) list.RemoveAt(0); }

        static void TickRun()
        {
            var pl = Main.LocalPlayer;
            if (_runNow == null)
            {
                if (_runQueue.Count == 0)
                {
                    if (_touchedEnabled) { NavCalib.Enabled = _savedEnabled; _touchedEnabled = false; }
                    return;
                }
                if (pl == null || !pl.active || pl.dead) return;
                _runNow = _runQueue.Dequeue();
                var p0 = NavCalib.Find(_runNow.Problem);
                if (p0 == null) { _runNow = null; return; }
                if (!_touchedEnabled) { _savedEnabled = NavCalib.Enabled; _touchedEnabled = true; }
                NavCalib.Enabled = _runNow.Calib;
                _rec = new RunRec { Calib = _runNow.Calib, Start = new[] { p0.Fx, p0.Fy }, At = DateTime.Now.ToString("MM-dd HH:mm:ss") };
                if (NavRunner.IsActive) NavRunner.Cancel();
                RecedingNav.Stop();
                // 记下这一片地形,跑完放回:不然前一趟挖的路、搭的桥留给后一趟,前后对比不公平(11-23 第一次对比:
                // 不校准那趟在上面搭了平台,校准那趟就从上面平台走了,和预览规划的路线都不一样)
                _snap = _runNow.Restore ? TileSnap.Take(p0.Fx, p0.Fy, p0.Tx, p0.Ty) : null;
                HttpServerSystem.QueueTeleport(p0.Fx, p0.Fy);
                _stage = 1; _waitFrames = 0; _navId = 0; _lastReplans = -1; _lastCorrReplans = -1;
                RunStatus = $"题 {p0.Id}{(_runNow.Calib ? "(校准)" : "(不校准)")}:传送到起点 ({p0.Fx},{p0.Fy})";
                DiagLog.Write($"[navcalib] 实跑 题 {p0.Id} {(_runNow.Calib ? "用校准" : "不用校准")} ({p0.Fx},{p0.Fy})->({p0.Tx},{p0.Ty})");
                return;
            }
            var p = NavCalib.Find(_runNow.Problem);
            if (p == null || pl == null || !pl.active) { _runNow = null; return; }
            if (_stage == 1)
            {
                // 传送后等落稳(最多 3 秒)
                _waitFrames++;
                if (_waitFrames < 30 || (pl.velocity.Y != 0f && _waitFrames < 180)) return;
                _navId = NavRunner.ReserveId();
                NavRunner.Go(_navId, new StandAt(new TilePos(p.Tx, p.Ty)), nearRow: true);
                _goFrame = Main.GameUpdateCount; _lastSample = 0;
                _wall.Restart();
                _stage = 2;
                RunStatus = $"题 {p.Id}{(_runNow.Calib ? "(校准)" : "(不校准)")}:寻路中";
                return;
            }
            // _stage == 2:跟着记
            if (pl.dead) { Finish("died", "died", "人死了"); return; }
            uint now = Main.GameUpdateCount;
            double secs = (now - _goFrame) / 60.0;
            string state = "", reason = "", detail = "", kind = "";
            int replans = 0, corrReplans = 0;
            bool sample = now - _lastSample >= 10;
            var st = NavRunner.StateOf(_navId);
            if (st == null) { Finish("superseded", "superseded", "被别的寻路顶掉"); return; }
            state = st.Value.State;
            bool done = state is "arrived" or "failed" or "cancelled";
            if (sample || done)
            {
                _lastSample = now;
                try
                {
                    using var doc = JsonDocument.Parse(NavRunner.StatusJson(_navId));
                    var o = doc.RootElement;
                    kind = o.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";
                    reason = o.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "";
                    detail = o.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
                    replans = o.TryGetProperty("replans", out var rp) && rp.TryGetInt32(out int rpi) ? rpi : 0;
                    if (o.TryGetProperty("corridor", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("replans", out var cr) && cr.TryGetInt32(out int cri)) corrReplans = cri;
                }
                catch { }
                int x = (int)(pl.Center.X / 16f), y = (int)((pl.position.Y + pl.height - 1) / 16f);
                int kc = NavRunner.KindOfStatus(kind);
                var last = _rec.Track.Count > 0 ? _rec.Track[^1] : null;
                if (last == null || last[0] != x || last[1] != y || last[2] != kc) _rec.Track.Add(new[] { x, y, kc });
                if (_lastReplans >= 0 && replans > _lastReplans || _lastCorrReplans >= 0 && corrReplans > _lastCorrReplans)
                    _rec.Marks.Add(new CalibMark { X = x, Y = y, Type = "replan", Text = $"{secs:0}秒 重规划(局部 {replans} 次 / 走廊 {corrReplans} 次)" });
                _lastReplans = replans; _lastCorrReplans = corrReplans;
                _rec.Replans = replans; _rec.CorridorReplans = corrReplans;
            }
            if (done) { Finish(state, reason, detail); return; }
            if (secs > TimeoutSeconds) { NavRunner.Cancel(); Finish("timeout", "timeout", $"超过 {TimeoutSeconds} 秒"); return; }
        }

        static void Finish(string state, string reason, string detail)
        {
            var p = NavCalib.Find(_runNow.Problem);
            var pl = Main.LocalPlayer;
            if (_rec != null && p != null)
            {
                _rec.State = state; _rec.Reason = reason ?? ""; _rec.Detail = detail ?? "";
                _rec.Seconds = _goFrame > 0 && _stage == 2 ? Math.Round((Main.GameUpdateCount - _goFrame) / 60.0, 1) : 0;
                _rec.WallSeconds = Math.Round(_wall.Elapsed.TotalSeconds, 1);
                if (pl != null)
                {
                    int x = (int)(pl.Center.X / 16f), y = (int)((pl.position.Y + pl.height - 1) / 16f);
                    _rec.Marks.Add(new CalibMark { X = x, Y = y, Type = state == "arrived" ? "end" : "fail", Text = $"{state} {reason} {detail}".Trim() });
                }
                p.Runs.Add(_rec);
                Trim(p.Runs);
                NavCalib.Touch();
                DiagLog.Write($"[navcalib] 实跑 题 {p.Id} {(_rec.Calib ? "用校准" : "不用校准")} 结束 {state} {reason} {_rec.Seconds}秒 重规划 {_rec.Replans}/{_rec.CorridorReplans} 轨迹 {_rec.Track.Count} 点 {detail}");
            }
            string restored = "";
            if (_snap != null)
            {
                if (NavRunner.IsActive) NavRunner.Cancel();
                int n = _snap.Restore();
                restored = $",地形放回 {n} 格";
                DiagLog.Write($"[navcalib] 题 {_runNow.Problem} 跑完放回地形 {n} 格(范围 {_snap.Range})");
                _snap = null;
                // 人可能被放回的方块埋住:送回起点(原样地形上能站的地方)
                if (p != null) HttpServerSystem.QueueTeleport(p.Fx, p.Fy);
            }
            RunStatus = $"题 {_runNow.Problem} 跑完:{state} {_rec?.Seconds}秒{restored}{(RunPending > 1 ? $",还剩 {RunPending - 1} 趟" : "")}";
            _runNow = null; _rec = null; _stage = 0; _navId = 0; _goFrame = 0;
        }

        // ---- 出题:地下随机挑能站的点配成对(给 agent / 测试用)----
        public static List<(int fx, int fy, int tx, int ty)> Suggest(int n, int minDx, int maxDx, int seed, int y0, int y1)
        {
            var rng = new Random(seed);
            var list = new List<(int, int, int, int)>();
            for (int tries = 0; list.Count < n && tries < n * 400; tries++)
            {
                int fx = rng.Next(200, Main.maxTilesX - 200), fy = rng.Next(y0, y1);
                if (!SnapStand(fx, fy, 40, out var a)) continue;
                int dir = rng.Next(2) == 0 ? -1 : 1;
                int tx = a.X + dir * rng.Next(minDx, maxDx + 1);
                if (tx < 200 || tx >= Main.maxTilesX - 200) tx = a.X - dir * rng.Next(minDx, maxDx + 1);
                if (tx < 200 || tx >= Main.maxTilesX - 200) continue;
                int ty = Math.Clamp(a.Y + rng.Next(-120, 121), y0, y1);
                if (!SnapStand(tx, ty, 40, out var b)) continue;
                list.Add((a.X, a.Y, b.X, b.Y));
            }
            return list;
        }

        // 脚站的那一格:身子 2×3 是空的(没液体),脚下那行有实心或平台。先往下找再往上找,左右各 3 列
        public static bool SnapStand(int x, int y, int range, out TilePos at)
        {
            at = new TilePos(x, y);
            for (int dx = 0; dx <= 3; dx++)
                foreach (int sx in dx == 0 ? new[] { x } : new[] { x - dx, x + dx })
                {
                    for (int k = 0; k <= range; k++)
                        if (Stand(sx, y + k)) { at = new TilePos(sx, y + k); return true; }
                    for (int k = 1; k <= range; k++)
                        if (Stand(sx, y - k)) { at = new TilePos(sx, y - k); return true; }
                }
            return false;
        }

        static bool Stand(int x, int y)
        {
            if (x < 2 || y < 4 || x >= Main.maxTilesX - 3 || y >= Main.maxTilesY - 3) return false;
            for (int c = x - 1; c <= x + 1; c++)
            {
                for (int r = y - 2; r <= y; r++)
                {
                    var t = Main.tile[c, r];
                    if (t.LiquidAmount > 0) return false;
                    if (t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) return false;
                }
            }
            var g = Main.tile[x, y + 1];
            var g2 = Main.tile[x + 1, y + 1];
            bool Foot(Tile t) => t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]);
            return Foot(g) || Foot(g2);
        }
    }

    // 一片地形的快照(实跑前记、跑完放回)。范围 = 起终点包围盒左右各 MarginX 列、上下各 MarginY 行(和走廊采样余量一样),
    // 只记寻路会改的:方块(种类/帧/斜坡/半砖/虚化)、墙、液体。放回只动变了的格。单机测试世界用
    public sealed class TileSnap
    {
        const int MarginX = 220, MarginY = 160;
        struct Rec { public bool Has, Half, Act; public ushort Type, Wall; public short Fx, Fy; public byte Slope, Liq; public int LiqType; }
        readonly int _x0, _y0, _w, _h;
        readonly Rec[] _r;
        public string Range => $"({_x0},{_y0})-({_x0 + _w - 1},{_y0 + _h - 1})";

        TileSnap(int x0, int y0, int w, int h) { _x0 = x0; _y0 = y0; _w = w; _h = h; _r = new Rec[w * h]; }

        static Rec Read(Tile t) => new()
        {
            Has = t.HasTile, Type = t.TileType, Fx = t.TileFrameX, Fy = t.TileFrameY, Slope = (byte)t.Slope, Half = t.IsHalfBlock, Act = t.IsActuated,
            Wall = t.WallType, Liq = t.LiquidAmount, LiqType = t.LiquidType,
        };

        public static TileSnap Take(int ax, int ay, int bx, int by)
        {
            int x0 = Math.Max(1, Math.Min(ax, bx) - MarginX), x1 = Math.Min(Main.maxTilesX - 2, Math.Max(ax, bx) + MarginX);
            int y0 = Math.Max(1, Math.Min(ay, by) - MarginY), y1 = Math.Min(Main.maxTilesY - 2, Math.Max(ay, by) + MarginY);
            var s = new TileSnap(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
            for (int y = 0; y < s._h; y++)
                for (int x = 0; x < s._w; x++)
                    s._r[y * s._w + x] = Read(Main.tile[x0 + x, y0 + y]);
            return s;
        }

        // 放回,返回改了几格
        public int Restore()
        {
            int n = 0;
            for (int y = 0; y < _h; y++)
                for (int x = 0; x < _w; x++)
                {
                    var o = _r[y * _w + x];
                    var t = Main.tile[_x0 + x, _y0 + y];
                    var now = Read(t);
                    if (now.Has == o.Has && now.Type == o.Type && now.Fx == o.Fx && now.Fy == o.Fy && now.Slope == o.Slope && now.Half == o.Half
                        && now.Act == o.Act && now.Wall == o.Wall && now.Liq == o.Liq && now.LiqType == o.LiqType) continue;
                    t.HasTile = o.Has; t.TileType = o.Type; t.TileFrameX = o.Fx; t.TileFrameY = o.Fy;
                    t.Slope = (Terraria.ID.SlopeType)o.Slope; t.IsHalfBlock = o.Half; t.IsActuated = o.Act;
                    t.WallType = o.Wall; t.LiquidAmount = o.Liq; t.LiquidType = o.LiqType;
                    Main.Map.Update(_x0 + x, _y0 + y, 255);
                    n++;
                }
            if (n > 0) Main.refreshMap = true;
            return n;
        }
    }
}
