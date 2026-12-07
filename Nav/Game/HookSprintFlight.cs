using System;
using System.Collections.Generic;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 走廊/地表里的一段钩跑(HookSprintSim,11-22)。每个循环开始时拿人的真实状态和实时地图(含附近敌怪)重选一次按法
    // (同一个 HookSprintSim.Choose),循环里按 HookSprintSim.Keys 逐帧按键:松一帧跳 → 二段跳 → 甩钩 → 拉 → 按跳松钩 → 下一个循环。
    // 挑不出能用的按法、或离目标近了:按 BestFinish 收尾(空中刹车/滑翔落地、落地反向刹到跑速以下)就交回 NavRunner。
    // 移动键全归这里
    public sealed class HookSprintFlight
    {
        const int LandTicks = 2;
        const int StallTicks = 180, HardCapTicks = 3000;
        double _bestProg;
        double _lastL, _lastT;
        int _backLog;
        int _progTick;
        // 钩头出手后比仿真多飞这么多帧还没挂上就算没钩到
        const int HookGraceTicks = 10;
        // 离目标不到这么多格(再加刹车距离)就收尾。/nav_caps {"sprint_finish":N} 调(11-22 近距离冲过头,对比实测用)
        public static int FinishNearTiles = 4;
        static double FinishNear => FinishNearTiles * NavUnits.TilePx;

        readonly HookSprintPlan _plan;
        readonly NavProfile _p;
        public readonly int TargetIndex;
        SprintCycle _cyc;
        CycleRun _run;
        bool _inCycle;
        SprintFinish? _fin;
        int _finT, _groundT, _ticks, _still, _cycles, _misses, _pull, _fireTick, _expectTicks, _cycleStart;
        double _expectX;
        public string Why { get; private set; } = "";
        public HookSprintPlan Plan => _plan;
        public int FlyTicks => _ticks;
        public int Cycles => _cycles;
        public int Misses => _misses;
        public bool Hooking => _inCycle && _run.Fired;
        public string FinishNote { get; private set; } = "";
        // 每帧 (人中心 x, y, vx, vy),落地后 NavRunner 写速度曲线
        public readonly List<(float X, float Y, float Vx, float Vy)> Track = new();

        public HookSprintFlight(HookSprintPlan plan, NavProfile profile, int targetIndex)
        {
            _plan = plan;
            _p = profile;
            TargetIndex = targetIndex;
        }

        // 0 = 还在跑,1 = 落地收尾完,-1 = 失败(Why)
        public int Tick(Player pl)
        {
            pl.controlLeft = pl.controlRight = pl.controlUp = pl.controlDown = pl.controlJump = false;
            pl.controlHook = false;
            _ticks++;
            Track.Add((pl.Center.X, pl.Center.Y, pl.velocity.X, pl.velocity.Y));
            // 超时看进度,不看整段预计帧数:整段规划的仿真常在半路挑不出就提前收尾(预计 271 帧),执行端实际能一路钩下去(11-22 起伏段跑了 843 帧、走了 225 列,被旧的"预计×2+300"判超时、禁了这一趟巡航)
            double prog = _plan.Dir * pl.Center.X;
            if (_ticks == 1 || prog > _bestProg + 2 * NavUnits.TilePx) { _bestProg = prog; _progTick = _ticks; }
            if (_ticks > HardCapTicks)
            {
                Why = $"timeout {_ticks}帧(预计{_plan.Ticks}) 人在({(int)(pl.Center.X / 16)},{NavSnapshot.FeetRowOf(pl)})";
                return -1;
            }
            if (_fin == null && _ticks - _progTick > StallTicks)
            {
                FinishNote = $"{StallTicks} 帧没往前 2 格";
                KillHooks(pl);
                _inCycle = false;
                BeginFinish(pl, StateOf(pl));
            }
            if (pl.mount.Active || pl.pulley || pl.lavaWet || pl.shimmerWet || pl.wet && !HookSprintSim.WaterCross)
            {
                Why = $"interrupted 坐骑={pl.mount.Active} 绳={pl.pulley} 水={pl.wet} 岩浆={pl.lavaWet} 蜂蜜={pl.honeyWet}";
                return -1;
            }
            var s = StateOf(pl);
            // 最后一道防摔:往下掉快到摔伤行数(差 3 行)、没挂着也没钩头在飞,就朝最近的实心块甩钩(挂上重置下落起点)。
            // 11-22 长测:斜块叠成的陡崖,仿真把斜块当整块、以为能落在台阶上,实际贴着斜面滑下去 41 格摔死
            if (!_p.NoFallDmg && !_p.FeatherFall && !s.Hooked && !s.HookFly && s.Vy > 4 && NavSnapshot.FeetRowOf(pl) - pl.fallStart >= NavUnits.MaxUnprotectedFallTiles - 3
                && _ticks - _saveTick > 20 && SaveHook(pl))
            {
                _saveTick = _ticks;
                DiagLog.Write($"[nav2] 钩跑 防摔甩钩 人({(int)(pl.Center.X / 16)},{NavSnapshot.FeetRowOf(pl)}) 已掉{NavSnapshot.FeetRowOf(pl) - pl.fallStart}行 v=({s.Vx:0.0},{s.Vy:0.0})");
                _saving = true;
                return 0;
            }
            // 防摔钩:飞着就等,挂上就按跳松(重置下落起点、还给一次跳),松掉或没挂上就接着钩跑(不收尾:收尾落地会回寻路走路,11-22 长测因此慢了 40 秒)
            if (_saving && _fin == null)
            {
                if (s.HookFly && _ticks - _saveTick < 40) return 0;
                if (s.Hooked && _ticks - _saveTick < 60) { pl.controlJump = pl.releaseJump; if (_plan.Dir > 0) pl.controlRight = true; else pl.controlLeft = true; return 0; }
                if (s.Hooked || s.HookFly) KillHooks(pl);
                _saving = false;
                s = StateOf(pl);
            }
            if (_fin is { } f)
            {
                // 收尾 4 秒还没落稳:放弃(之前收尾阶段没有进度检查,卡住要等 3000 帧总上限)
                // 人已经在地上(多半是往前收尾、按着方向一直在跑):按落地算,不算钩跑失败(11-30 传奇档:判成失败,后面 2500 列整趟不钩跑)
                if (_finT > 240)
                {
                    if (s.Grounded && !s.HookFly) { FinishNote = $"收尾 {_finT} 帧,人在地上 v={s.Vx:0.00},按落地算"; return 1; }
                    Why = $"收尾 {_finT} 帧没落稳 人在({(int)(pl.Center.X / 16)},{NavSnapshot.FeetRowOf(pl)})"; return -1;
                }
                // 收尾时还挂着(没钩到又挂上了别处):先按跳松掉
                if (s.Hooked) { pl.controlJump = pl.releaseJump; return 0; }
                // 落稳:在地上、横速不超过【现在】的跑速上限。用实时值:开跑时的档案不含途中拿到的加成(路过向日葵 3.0→3.64),
                // 往前收尾落地后一直按着方向跑,横速停在 3.64,按旧的 3.0 永远认不出落地
                double runCap = Math.Max(_p.MaxRunSpeed, global::AiTerra.PhysicsSimulator.LiveRunCap(pl)) + 0.05;
                bool down = HookSprintSim.FinishDown(f, s, _p);
                if (s.Grounded && !down) _groundT++; else _groundT = 0;
                // 往前收尾(不刹车)在地上连着 10 帧也算落地:本来就要接着往前走,不必等降到跑速
                if (s.Grounded && !down && (Math.Abs(s.Vx) <= runCap || f.Steer == f.Dir && _groundT >= 10))
                {
                    if (++_still >= LandTicks) return 1;
                }
                else _still = 0;
                var (fs, fj) = HookSprintSim.FinishKeys(f, _finT++, s, _p, f.BreakFall ? HookSprintSim.Clearance(NavSnapshot.CellAt, _p, s) : 99);
                Apply(pl, fs, fj);
                // 穿平台掉到目标那一层。收尾仿真已经保证落下去不摔伤;FallGuard 按"一直穿到底"估会把下键撤掉(11-22 战斗平台顶层卡了 3000 帧),这几帧信任它
                if (pl.controlDown = HookSprintSim.FinishDown(f, s, _p)) global::AiTerra.FallGuard.Trust();
                return 0;
            }
            if (_inCycle)
            {
                if (s.Hooked && !_run.Latched)
                {
                    _run.LatchRem = _plan.Dir * (s.Hx - (s.L + _p.WidthPx / 2.0));
                    _run.Latched = true;
                    _pull = 0;
                }
                if (HookSprintSim.CycleOver(_cyc, _run, s)) { _inCycle = false; _cycles++; }
                else if (_run.Released)
                {
                    if (s.Hooked) { _run.Released = false; }   // 按了跳没松掉(原版要新按下):松一帧再按,Keys 会重新判
                    else
                    {
                        _inCycle = false;
                        _cycles++;
                    }
                }
                else if (_run.Fired && !_run.Latched && !s.HookFly && _ticks > _fireTick + 2 || _run.Fired && !_run.Latched && _ticks > _fireTick + _expectTicks + HookGraceTicks)
                {
                    _misses++;
                    DiagLog.Write($"[nav2] 钩跑 没钩到 瞄({_cyc.AimTile.X},{_cyc.AimTile.Y}) 人({(int)(pl.Center.X / 16)},{NavSnapshot.FeetRowOf(pl)}) 出手{_ticks - _fireTick}帧,重选");
                    KillHooks(pl);
                    _inCycle = false;
                    s = StateOf(pl);
                }
                // 和仿真对不上、人在往下掉:超出这一下预计帧数 12 帧还在空中,或者已经掉了 12 行以上,就结束这一下、按当前空中状态重选
                // (重选的仿真不许摔伤,会挑钩墙/二段跳)。11-22 雪山陡坡:"跳 15 帧不出钩滑翔"仿真 4 帧落地,实际跳出坡边掉 36 格摔死
                // 同一次下落只切一次;计划里的钩还没到出手时间不切(11-22 长测第二趟:每 7 帧切一次,重选出"第 23 帧出钩"永远出不了手,掉 41 格摔死)
                else if (!s.Hooked && !s.HookFly && !(_run.Fired && !_run.Latched) && s.Vy > 1 && !s.Grounded
                    && pl.fallStart != _reFall && (_cyc.EndAt > 0 || _run.Fired || _run.Off > _cyc.FireAt)
                    && (_ticks - _cycleStart > _expectTicks + 12 || !_p.NoFallDmg && !_p.FeatherFall && NavSnapshot.FeetRowOf(pl) - pl.fallStart >= 12))
                {
                    _reTick = _ticks;
                    _reFall = pl.fallStart;
                    if (_reLog++ < 20) DiagLog.Write($"[nav2] 钩跑 第{_cycles + 1}下和仿真对不上(预计{_expectTicks}帧 实际{_ticks - _cycleStart}帧 已掉{NavSnapshot.FeetRowOf(pl) - pl.fallStart}行) 人({(int)(pl.Center.X / 16)},{NavSnapshot.FeetRowOf(pl)}) v=({s.Vx:0.0},{s.Vy:0.0}),重选");
                    _inCycle = false;
                    _cycles++;
                }
            }
            if (!_inCycle && !StartCycle(pl, s))
            {
                BeginFinish(pl, s);
                var (fs, fj) = HookSprintSim.FinishKeys(_fin.Value, _finT++, s, _p, _fin.Value.BreakFall ? HookSprintSim.Clearance(NavSnapshot.CellAt, _p, s) : 99);
                Apply(pl, fs, fj);
                if (pl.controlDown = HookSprintSim.FinishDown(_fin.Value, s, _p)) global::AiTerra.FallGuard.Trust();
                return 0;
            }
            s.PullTicks = _pull;
            // 保险:挂着的钩点在身后(往回拽)就立刻松,不管在哪个阶段(11-22 长测 4 处被往回拉 9~18 帧);记现场
            if (s.Hooked && _plan.Dir * (s.Hx - (s.L + _p.WidthPx / 2.0)) < -4)
            {
                if (_backLog++ < 20) DiagLog.Write($"[nav2] 钩跑 钩点在身后 人({(int)(pl.Center.X / 16)},{NavSnapshot.FeetRowOf(pl)}) 钩({(int)(s.Hx / 16)},{(int)(s.Hy / 16)}) v=({s.Vx:0.0},{s.Vy:0.0}) 第{_cycles + 1}下 off{_run.Off} 出手{_run.Fired} 挂上{_run.Latched} 松了{_run.Released} relJump={s.RelJump} 瞄({_cyc.AimTile.X},{_cyc.AimTile.Y}) 第{_cyc.FireAt}帧 拉{_pull}帧");
                pl.controlJump = pl.releaseJump;
                if (pl.releaseJump) _run.Released = true;
                return 0;
            }
            HookSprintSim.Track(_cyc, ref _run, s);
            var (steer, jump, fire, release) = HookSprintSim.Keys(_cyc, _run, s, _p, _cyc.BreakFall ? HookSprintSim.Clearance(NavSnapshot.CellAt, _p, s) : 99);
            Apply(pl, steer, jump);
            // 这一下要冲刺(克苏鲁之盾这类):交给 DashGuard 替原版"双击"
            if (HookSprintSim.DashNow(_cyc, _run) is int dd && dd != 0 && !s.Hooked && !global::AiTerra.DashGuard.Request(pl, dd, "钩跑冲刺") && _dashLog++ < 10)
                DiagLog.Write($"[nav2] 钩跑 冲刺没冲出去:冷却{pl.dashDelay} 钩{pl.grapCount}");
            if (fire)
            {
                Cursor.AimPx((float)_cyc.AimX, (float)_cyc.AimY);
                pl.releaseHook = true;
                pl.controlHook = true;
                _run.Fired = true;
                _fireTick = _ticks;
            }
            else if (_run.Fired && !_run.Latched) pl.controlHook = true;   // 按住不放,重按会收回重打
            if (release) _run.Released = true;
            // 拉到贴住不动(和仿真同一条):1.4.5 规则下按跳就是一次完整的钩爪跳
            if (s.Hooked && _pull > 1 && _p.GrappleJump145 && Math.Abs(pl.position.X - _lastL) + Math.Abs(pl.position.Y - _lastT) < 1.0) _run.ForceRelease = true;
            _lastL = pl.position.X; _lastT = pl.position.Y;
            if (s.Hooked) _pull++;
            _run.Off++;
            return 0;
        }

        static void Apply(Player pl, int steer, bool jump)
        {
            pl.controlJump = jump;
            if (steer > 0) pl.controlRight = true;
            else if (steer < 0) pl.controlLeft = true;
        }

        bool StartCycle(Player pl, SprintState s)
        {
            int dir = _plan.Dir;
            double cx = s.L + _p.WidthPx / 2.0;
            // 加上刹车距离(空中反向每帧减 runSlowdown+runAcceleration ≈ 0.28):11-22 起伏段 10.7 的横速在 4 格处才收尾,冲过终点 9 列又走回来
            double vxDir = Math.Max(0, dir * s.Vx), brake = vxDir * vxDir / (2 * (_p.RunSlowdown + _p.RunAcceleration));
            if (dir * (_plan.TargetX - cx) < FinishNear + brake) { FinishNote = "到了目标附近"; return false; }
            if (s.Hooked || s.HookFly) { FinishNote = "开循环时还挂着/钩头在飞"; return false; }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            HookSprintSim.Choice ch = null;
            int sims = 0;
            bool unk = false, pre = false;
            Func<double, double, bool> danger = null;
            // 上一下拉着的时候后台已经按仿真预计的结束状态算好了:实际状态和预计差不多就直接用(现算要 20~50ms,直播画面会卡一两帧)
            if (_next != null)
            {
                if (_next.IsCompleted && !_next.IsFaulted && Close(_nextFrom, s)) { (ch, sims, unk) = _next.Result; danger = _nextDanger; pre = true; }
                _next = null;
            }
            var w = Window(pl, dir);
            if (pre && ch != null)
            {
                var fresh = NpcDanger(pl);
                if (!HookSprintSim.Verify(w, _p, s, ch.Cycle, fresh)) { pre = false; ch = null; }
            }
            if (pre) _preHits++; else _preMiss++;
            if (!pre)
            {
                danger = NpcDanger(pl);
                // 当场现算用不带前瞻的(约 5ms;带前瞻 20~50ms 会卡帧),最多 25ms(地下钩点多,11-22 现算最慢 0.8 秒)
                HookSprintSim.Deadline = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 40;
                try { ch = HookSprintSim.Choose(w, _p, s, dir, _plan.TargetX, ref unk, danger, out sims, false, _plan.RowLimit); }
                finally { HookSprintSim.Deadline = 0; }
            }
            _maxMs = Math.Max(_maxMs, clock.ElapsedMilliseconds);
            if (ch == null)
            {
                FinishNote = $"第{_cycles + 1}下挑不出能用的钩法(仿真{sims}种{(unk ? ",有未知格" : "")}{(danger != null ? ",避开附近的怪" : "")})";
                return false;
            }
            // 上一个循环预计到哪、实际到哪(日志看模型准不准)
            string err = _cycles > 0 ? $" 上一下差 {cx - _expectX:+0;-0}px" : "";
            if (ch.SlopeFallback) _slopeHooks++;
            _cyc = ch.Cycle;
            _run = default;
            _inCycle = true;
            _pull = 0;
            _cycleStart = _ticks;
            _expectTicks = Math.Max(4, ch.Ticks);
            _expectX = ch.End.L + _p.WidthPx / 2.0;
            PrecomputeNext(w, ch.End, NpcDanger(pl));
            if (_cycles < 3 || _cycles % 5 == 0 || !pre && clock.ElapsedMilliseconds > 30)
                DiagLog.Write($"[nav2] 钩跑 第{_cycles + 1}下 人({(int)(cx / 16)},{NavSnapshot.FeetRowOf(pl)}) v=({s.Vx:0.0},{s.Vy:0.0}) 二段跳{(s.ExtraAvail ? "有" : "无")} → {(ch.BackJump ? "先反向跳" + _cyc.BackTicks + "帧 " : "")}{(_cyc.JumpDelay < 0 ? "落地就跳" : _cyc.JumpDelay > 0 ? $"晚{_cyc.JumpDelay}帧" : "")}跳{_cyc.Hold}帧 {(_cyc.EndAt > 0 ? $"不出钩滑翔{_cyc.EndAt}帧" : $"第{_cyc.FireAt}帧钩({_cyc.AimTile.X},{_cyc.AimTile.Y})")}{(_cyc.Jump2At > 0 ? $" 第{_cyc.Jump2At}帧二段跳" : "")} {(_cyc.ReleaseDist < 0 ? "拉到一半松" : $"离钩点{_cyc.ReleaseDist:0}px松")} 预计{ch.Ticks}帧到x={_expectX / 16:0.0} v={ch.End.Vx:0.0}{err} 仿真{sims}种{(pre ? "(后台预算)" : "")}{clock.ElapsedMilliseconds}ms");
            return true;
        }

        int _preHits, _preMiss, _slopeHooks, _reTick = -100, _reLog, _reFall = int.MinValue; long _maxMs;
        System.Threading.Tasks.Task<(HookSprintSim.Choice, int, bool)> _next;
        SprintState _nextFrom;
        Func<double, double, bool> _nextDanger;

        void PrecomputeNext(GridOverlay w, SprintState from, Func<double, double, bool> danger)
        {
            var p = _p; int dir = _plan.Dir; double target = _plan.TargetX; var rl = _plan.RowLimit;
            _nextFrom = from; _nextDanger = danger;
            _next = System.Threading.Tasks.Task.Run(() =>
            {
                bool u = false;
                var c = HookSprintSim.Choose(w, p, from, dir, target, ref u, danger, out int n, rl);
                return (c, n, u);
            });
        }

        // 实际状态和仿真预计的差不多(十几像素、一点几的速度,跳跃状态一样);用之前 Verify 还会拿实际状态把这一下复核一遍
        static bool Close(in SprintState a, in SprintState b) =>
            Math.Abs(a.L - b.L) <= 12 && Math.Abs(a.T - b.T) <= 12 && Math.Abs(a.Vx - b.Vx) <= 1.5 && Math.Abs(a.Vy - b.Vy) <= 1.5
            && a.Grounded == b.Grounded && a.ExtraAvail == b.ExtraAvail && a.RelJump == b.RelJump && !b.Hooked && !b.HookFly;

        void BeginFinish(Player pl, SprintState s)
        {
            KillHooks(pl);
            var w = Window(pl, _plan.Dir);
            bool unk = false;
            var f = HookSprintSim.BestFinish(w, _p, s, _plan.Dir, _plan.TargetX, ref unk, NpcDanger(pl), out int col, out int row, out int ft, targetRow: _plan.TargetRow);
            if (f == null)
                f = HookSprintSim.BestFinish(w, _p, s, _plan.Dir, _plan.TargetX, ref unk, null, out col, out row, out ft, targetRow: _plan.TargetRow);
            _fin = f ?? new SprintFinish(_plan.Dir, -_plan.Dir, false);
            _finT = 0;
            DiagLog.Write($"[nav2] 钩跑 收尾({FinishNote}) 人({(int)(pl.Center.X / 16)},{NavSnapshot.FeetRowOf(pl)}) v=({s.Vx:0.0},{s.Vy:0.0}) 空中{(_fin.Value.Steer == -_plan.Dir ? "刹车" : _fin.Value.Steer == 0 ? "松手" : "接着往前")}{(_fin.Value.Extra ? "+二段跳" : _fin.Value.BreakFall ? "+落地前二段跳破摔" : "")} {(f != null ? $"预计落({col},{row}) {ft}帧{(_fin.Value.DropTo > 0 ? $" 按住下穿平台到{_fin.Value.DropTo}行" : "")}" : "仿真都落不下来,硬刹")} 共{_cycles}下 没钩到{_misses}次 兜底钩坡面{_slopeHooks}次 后台预算命中{_preHits}/{_preHits + _preMiss} 现算最慢{_maxMs}ms");
        }

        GridOverlay Window(Player pl, int dir)
        {
            int cx = (int)(pl.Center.X / NavUnits.TilePx), cy = (int)(pl.Center.Y / NavUnits.TilePx);
            int reach = (int)(_p.HookRangePx / NavUnits.TilePx) + 40;
            int minX = Math.Max(1, Math.Min(cx - 8, cx + dir * reach)), maxX = Math.Min(Main.maxTilesX - 2, Math.Max(cx + 8, cx + dir * reach));
            // 往下看 70 行:山顶往下谷底常在 40 行开外,窗口外当未知格,往下的按法全被否掉(11-22 起伏段两次在山顶提前收尾)
            int minY = Math.Max(1, cy - 40), maxY = Math.Min(Main.maxTilesY - 2, cy + 70);
            return new GridOverlay(NavSnapshot.Capture(minX, minY, maxX, maxY));
        }

        // 附近的敌怪当成不能碰的框(外扩 12 像素,按现在的位置)。没怪返回 null
        Func<double, double, bool> NpcDanger(Player pl)
        {
            List<(double L, double T, double R, double B)> boxes = null;
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                var n = Main.npc[i];
                if (!n.active || n.friendly || n.damage <= 0 || n.dontTakeDamage && n.lifeMax <= 5 || n.townNPC) continue;
                if (Math.Abs(n.Center.X - pl.Center.X) > 70 * 16 || Math.Abs(n.Center.Y - pl.Center.Y) > 45 * 16) continue;
                (boxes ??= new()).Add((n.position.X - 12, n.position.Y - 12, n.position.X + n.width + 12, n.position.Y + n.height + 12));
            }
            if (boxes == null) return null;
            double w = _p.WidthPx, h = _p.HeightPx;
            return (l, t) =>
            {
                foreach (var b in boxes)
                    if (l < b.R && l + w > b.L && t < b.B && t + h > b.T) return true;
                return false;
            };
        }

        SprintState StateOf(Player pl)
        {
            var s = new SprintState
            {
                L = pl.position.X, T = pl.position.Y, Vx = pl.velocity.X, Vy = pl.velocity.Y,
                Jump = pl.jump, RelJump = pl.releaseJump, ExtraAvail = pl.AnyExtraJumpUsable(),
                Hooked = pl.grappling[0] >= 0, PullTicks = _pull, FallStartRow = pl.fallStart, DashDelay = pl.dashDelay,
            };
            try
            {
                foreach (var j in Terraria.ModLoader.ExtraJumpLoader.OrderedJumps)
                    if (pl.GetJumpState(j).Active) { s.ExtraActive = true; break; }
            }
            catch { }
            if (s.Hooked)
            {
                double hx = 0, hy = 0; int n = 0;
                for (int gi = 0; gi < pl.grapCount && gi < pl.grappling.Length; gi++)
                {
                    if (pl.grappling[gi] < 0) continue;
                    var proj = Main.projectile[pl.grappling[gi]];
                    hx += proj.Center.X; hy += proj.Center.Y; n++;
                }
                if (n == 0) { var p0 = Main.projectile[pl.grappling[0]]; hx = p0.Center.X; hy = p0.Center.Y; n = 1; }
                s.Hx = hx / n; s.Hy = hy / n;
            }
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                var proj = Main.projectile[i];
                if (proj.active && proj.owner == pl.whoAmI && Main.projHook[proj.type] && proj.ai[0] == 0f)
                {
                    s.HookFly = true; s.Fx = proj.Center.X; s.Fy = proj.Center.Y; s.Fvx = proj.velocity.X; s.Fvy = proj.velocity.Y;
                    break;
                }
            }
            // 站在斜块/半砖上:脚陷在那一格里,仿真按整块算等于身体卡进实心块,第一帧就"落地"(11-22 45° 草坡:"跳 15 帧"仿真 4 帧落地、
            // 实际跳了 31 帧,还冲出坡边掉 22~36 格)。脚所在那一格是实心的就把人抬到那一格顶上、当站在地上
            if (!s.Hooked && Math.Abs(s.Vy) < 3 && s.Jump == 0 && SnapOnShaped(_p, s.L, ref s.T)) s.Vy = 0;
            return s;
        }

        int _saveTick = -100; bool _saving; int _dashLog;

        // 朝钩爪射程内最近的实心块(身体中心以下优先、其次前方)出钩
        bool SaveHook(Player pl)
        {
            double cx = pl.Center.X, cy = pl.Center.Y, range = _p.HookRangePx * 0.85;
            int rc = (int)(range / NavUnits.TilePx), c0 = (int)(cx / NavUnits.TilePx), r0 = (int)(cy / NavUnits.TilePx);
            double best = double.MaxValue, bx = 0, by = 0;
            for (int dr = -2; dr <= rc; dr++)
                for (int dc = -rc; dc <= rc; dc++)
                {
                    if (!NavSnapshot.CellAt(c0 + dc, r0 + dr).Has(NavCellFlags.Solid)) continue;
                    double tx = (c0 + dc + 0.5) * NavUnits.TilePx, ty = (r0 + dr + 0.5) * NavUnits.TilePx;
                    double d = Math.Sqrt((tx - cx) * (tx - cx) + (ty - cy) * (ty - cy));
                    if (d > range || d < NavUnits.TilePx * 1.5) continue;
                    double score = d - (_plan.Dir * dc > 0 ? 8 : 0) - (dr > 0 ? 8 : 0);
                    if (score < best) { best = score; bx = tx; by = ty; }
                }
            if (best == double.MaxValue) return false;
            _inCycle = false;
            Cursor.AimPx((float)bx, (float)by);
            pl.releaseHook = true;
            pl.controlHook = true;
            return true;
        }

        internal static bool SnapOnShaped(NavProfile p, double left, ref double top)
        {
            double bottom = top + p.HeightPx;
            int r = (int)Math.Floor((bottom - 0.001) / NavUnits.TilePx);
            if (bottom - r * NavUnits.TilePx >= NavUnits.TilePx - 0.5) return false;
            int c0 = (int)Math.Floor(left / NavUnits.TilePx), c1 = (int)Math.Floor((left + p.WidthPx - 0.001) / NavUnits.TilePx);
            for (int c = c0; c <= c1; c++)
                if (NavSnapshot.CellAt(c, r).Has(NavCellFlags.Solid))
                {
                    top = r * NavUnits.TilePx - p.HeightPx;
                    return true;
                }
            return false;
        }

        static void KillHooks(Player pl)
        {
            if (pl.grappling[0] >= 0) pl.RemoveAllGrapplingHooks();
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                var proj = Main.projectile[i];
                if (proj.active && proj.owner == pl.whoAmI && Main.projHook[proj.type]) proj.Kill();
            }
        }
    }
}
