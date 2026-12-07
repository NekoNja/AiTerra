using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【分段重叠衔接】(11-16 主播:"目前寻路最大的问题就是走回头路")。
    // 长路线被走廊切成一段一段,每段规划到航点附近一个站位停下,到了再从那里规划下一段。11-13 以来的直播日志里
    // 约 1800 次段与段衔接,370 多次下一段第一步就掉头:这一段为了"到航点"多走的那几格,下一段又走回来。
    // 现在走到这一段末尾前(离段终点 SpliceTailCells 格以内的某个站位 P),后台从 P 直接规划到下一个航点;
    // 人走到 P 时规划好了就把这一段剩下的边换成新路线,航点只当方向参考,不再非要走到。没算好就照旧走完这一段。
    // 开关 /nav_caps {"splice":false}。
    public static partial class NavRunner
    {
        public static bool SpliceOn = true;
        // 拼接点离这一段终点最多这么多格(横竖相加)
        const int SpliceTailCells = 12;

        sealed class PrePlan
        {
            public int Job, Leg, NextLeg, Split;
            public IReadOnlyList<NavEdge> Owner;
            public NavGoal Goal;
            public GridView View;
            public Task<RoutePlan> Task;
            public CancellationTokenSource Cts;
            public uint Started;
            public TilePos? NearSpot;   // 最后一段"按附近行"挑出来的站位
            public bool Mounted;        // 开算时骑没骑着(只有寻路自己骑的疾旋鼬才会是 true),应用时对不上就不换
        }
        static PrePlan _pre;

        static void DropPre()
        {
            if (_pre == null) return;
            try { _pre.Cts.Cancel(); } catch { }
            _pre = null;
        }

        // 下一段的目标(同 NextLeg + ApplyLeg 的普通航点那一支)。滑绳/过水/压顶跳过/最后一段要"按附近行"的,不拼:交回原流程
        static bool NextLegGoal(CorridorRun run, TilePos from, out int next, out NavGoal goal)
        {
            next = -1; goal = null;
            if (run.OnFinal || run.RideHere != null || run.FloatHere != null) return false;
            int n1 = run.Index + 1;
            next = n1;
            var fin = run.Final.Requested;
            bool noSpecialAhead = !run.Rides.Keys.Any(k => k >= n1) && !run.Floats.Keys.Any(k => k >= n1);
            if (noSpecialAhead && Math.Abs(fin.X - from.X) < CorridorMinDx && Math.Abs(fin.Y - from.Y) < CorridorMinDy) next = run.Waypoints.Count - 1;
            if (run.Rides.ContainsKey(next) || run.Floats.ContainsKey(next)) return false;
            if (next >= run.Waypoints.Count - 1)
            {
                // 最后一段:原目标。"按附近行"的在 StartPre 拍了快照以后定成具体站位(同 StartPlanning)
                next = run.Waypoints.Count - 1;
                goal = run.Final;
                return true;
            }
            if (CappedWaypoint(run.Waypoints[next], run.Waypoints[next + 1])) return false;
            goal = new NearestStand(SnapWaypoint(run.Waypoints[next], from.Y, run.SurfaceHint.Contains(next)) ?? run.Waypoints[next], CorridorLegRadius);   // 没同步时放的航点同步后可能埋在地里,挪到能站处
            return true;
        }

        // 每条边开始前调(BeginEdge 里,_step 为空时)。true = 刚把路线换成了预先算好的下一段,调用方从新路线第 0 条边开始
        static bool TickSplice(Player player, in BodyState body)
        {
            if (_pre != null && (_pre.Job != _job.Id || !ReferenceEquals(_pre.Owner, _path) || _corridor == null || _corridor.Index != _pre.Leg || _index > _pre.Split))
                DropPre();
            // 骑着坐骑(史莱姆)不拼:预先算的路线按骑着的参数算,到航点要下坐骑,对不上(11-17)。
            // 寻路自己骑的疾旋鼬(11-23)照拼:跨段一直骑着,以前每段终点都刹停、下一段从静止起步,主播看着"老是回头";
            // 开算和应用时骑乘状态不一样(中途下了坐骑/又骑上)就不换
            bool chillet = player.mount.Active && global::AiTerra.Chillet.Riding(player) && ChilletOurs;
            if (!SpliceOn || _corridor is not { } run || _partial || _leadRunning || _takeoff != null || _path.Count < 2 || player.mount.Active && !chillet) return false;

            if (_pre == null) { StartPre(player, run); if (_pre != null) _pre.Mounted = player.mount.Active; }
            if (_pre == null || _index != _pre.Split) return false;
            if (_pre.Mounted != player.mount.Active)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 段衔接:预先算的时候{(_pre.Mounted ? "骑着" : "没骑")},现在{(player.mount.Active ? "骑着" : "没骑")},不换");
                DropPre();
                return false;
            }

            var pre = _pre;
            if (!pre.Task.IsCompletedSuccessfully)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 段衔接:到拼接点 ({_path[_index].From.Tile.X},{_path[_index].From.Tile.Y}) 下一段还没算好({Main.GameUpdateCount - pre.Started} 帧),照旧走完这一段");
                DropPre();
                return false;
            }
            var plan = pre.Task.Result;
            var route = plan.Result.Path;
            if (!plan.Ready || route.Count == 0 || !AtStart(route[0], body))
            {
                DiagLog.Write($"[nav2] #{_job.Id} 段衔接:下一段从拼接点算出来 {plan.Result.Status} 边={route.Count},不换,照旧走完这一段");
                DropPre();
                return false;
            }
            int dropped = _path.Count - _index;
            var oldEnd = _path[_path.Count - 1].To.Tile;
            var wp = run.Waypoints[pre.NextLeg];
            run.Index = pre.NextLeg;
            _job = _job with { Goal = pre.Goal, NearRow = false, Shore = false };
            if (pre.NearSpot is { } ns) _flexSpot = ns;
            _takeoffTried = false;
            BlockedMoves.Clear(); ReblockFailedMoves();
            _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue;
            _view = pre.View;
            var walked = WalkFlatJumps(route);
            DiagLog.Write($"[nav2] #{_job.Id} 段衔接:在 ({route[0].From.Tile.X},{route[0].From.Tile.Y}) 提前接上段 {run.Index + 1}/{run.Waypoints.Count} -> ({wp.X},{wp.Y}),"
                + $"不去原段终点 ({oldEnd.X},{oldEnd.Y}),换掉剩下 {dropped} 条边,新路线 {walked.Count} 条 {RouteShape(walked)}(算了 {Main.GameUpdateCount - pre.Started} 帧)");
            _pre = null;
            _path = walked;
            NoteLegRoute(walked);
            _index = 0;
            _buildRetryIndex = -1;
            _bkCause = "拼接";
            _splices++;
            return true;
        }

        // 找拼接点、开后台规划。拼接点之前的边不能挖/搭(快照是现在拍的,那些改动还没发生)
        static void StartPre(Player player, CorridorRun run)
        {
            // 有翅膀、还能巡航的:下一段可能整段飞,交回原流程(CorridorLeg 里试巡航)
            if (!run.NoCruise && !_cruiseFailed && NavSnapshot.UseWings && PhysicsSimulator.WingTimeMaxOf(player) > 0f) return;
            var end = _path[_path.Count - 1].To;
            if (end.Kind != PoseKind.Ground) return;
            int split = -1;
            for (int k = _index + 1; k < _path.Count; k++)
            {
                var e = _path[k - 1];
                if (e.Edits is { Length: > 0 }) return;   // 拼接点之前要挖/搭:先不拼(走过那条边以后再看)
                var p = _path[k].From;
                if (p.Kind != PoseKind.Ground) continue;
                if (Math.Abs(p.Tile.X - end.Tile.X) + Math.Abs(p.Tile.Y - end.Tile.Y) > SpliceTailCells) continue;
                split = k;
                break;
            }
            if (split < 0) return;
            var at = _path[split].From;
            if (!NextLegGoal(run, at.Tile, out int next, out var goal)) return;
            // 有蜜蜂坐骑、下一段够远:下一段多半骑蜂巡航,交回原流程(CorridorLeg 里试巡航)
            if ((_profile.HasBee || _profile.HasBroom) && !run.NoCruise && !_cruiseFailed && Math.Abs(goal.Requested.X - at.Tile.X) >= CruiseMinCols) return;
            if (!SnapshotWindow.TryCreate(at.Tile, goal.Requested, 0, Main.maxTilesX, Main.maxTilesY, out var bounds)) return;
            var view = NavSnapshot.Capture(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
            if (view[goal.Requested.X, goal.Requested.Y].Has(NavCellFlags.Unknown)) return;
            var profile = _profile;
            TilePos? nearSpot = null;
            if (next == run.Waypoints.Count - 1 && run.FinalNearRow)
            {
                var spot = RoutePlanner.NearestStandSpot(new GridOverlay(view), goal.Requested, profile, NearRowReach) ?? goal.Requested;
                goal = new StandAt(spot);
                nearSpot = spot;
            }
            // 终点在水里、微光边上这些要改目标的,交回原流程(StartPlanning 里处理)
            if (!_job.IgnoreWater && RoutePlanner.GoalInWater(new GridOverlay(view), goal, profile) || ShimmerNear(goal.Requested, profile, 2)) return;
            var stock = _job.NoPlace ? ResourceVector.Empty : NavSnapshot.StockOf(player);
            bool ignoreWater = _job.IgnoreWater, noDig = _job.NoDig, noMine = _job.NoMine;
            var blocked = BlockedMoves.Count == 0 ? null : new HashSet<(EdgeKind, TilePos, TilePos)>(BlockedMoves);
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            _pre = new PrePlan
            {
                Job = _job.Id, Leg = run.Index, NextLeg = next, Split = split, Owner = _path, Goal = goal, View = view, Cts = cts, Started = Main.GameUpdateCount, NearSpot = nearSpot,
                Task = Task.Run(() => RoutePlanner.Plan(view, profile, at, goal, stock, token, ignoreWater, noDig, noMine, blocked), token),
            };
            DiagLog.Write($"[nav2] #{_job.Id} 段衔接:从第 {split + 1}/{_path.Count} 条边的起点 ({at.Tile.X},{at.Tile.Y}) 预先算下一段 -> 航点 {next + 1} ({goal.Requested.X},{goal.Requested.Y})(这一段终点 ({end.Tile.X},{end.Tile.Y}))");
        }

        // ---- 回头统计 ----
        // 每条新路线(开工、段衔接、重规划、让路后、拼接)第一条横着走的边,和上一条横着走的边反向:记一次"一接上就反向",
        // 接着同方向走了多少格记成回头格数。任务结束时日志一行汇总,直播后按原因看还剩哪类
        static string _bkCause = "开工";
        static int _bkLastDir, _bkRevDir, _splices;
        static string _bkRevCause;
        static readonly Dictionary<string, (int Joints, int Revs, int Tiles)> _bk = new();

        static void BacktrackReset()
        {
            _bk.Clear(); _bkCause = "开工"; _bkLastDir = 0; _bkRevDir = 0; _bkRevCause = null; _splices = 0; _bkRun = 0; _bkBudget = 0;
        }

        // 走回的格数最多算到"反向前那一段同方向走过的格数"为止:钩爪往左钩 1 格、接着往右走 37 格,只算走回 1 格
        static int _bkRun, _bkBudget;

        static void NoteBacktrack(NavEdge e, bool firstOfPath)
        {
            int dx = e.To.Tile.X - e.From.Tile.X, d = Math.Sign(dx), ax = Math.Abs(dx);
            if (firstOfPath && _bkCause != null)
            {
                var c = _bkCause;
                _bk.TryGetValue(c, out var v);
                v.Joints++;
                if (d != 0 && _bkLastDir != 0 && d != _bkLastDir) { v.Revs++; _bkRevDir = d; _bkRevCause = c; _bkBudget = _bkRun; }
                _bk[c] = v;
                _bkCause = null;
            }
            if (d == 0) return;
            if (_bkRevDir != 0)
            {
                if (d == _bkRevDir && _bkBudget > 0 && _bkRevCause != null && _bk.TryGetValue(_bkRevCause, out var v))
                {
                    int back = Math.Min(ax, _bkBudget);
                    v.Tiles += back; _bkBudget -= back; _bk[_bkRevCause] = v;
                }
                if (d != _bkRevDir || _bkBudget <= 0) _bkRevDir = 0;
            }
            _bkRun = d == _bkLastDir ? _bkRun + ax : ax;
            _bkLastDir = d;
        }

        static string BacktrackSummary()
        {
            if (_bk.Count == 0) return "";
            return $"回头统计 拼接{_splices}次 | " + string.Join(" ", _bk.Select(kv => $"{kv.Key}:衔接{kv.Value.Joints} 反向{kv.Value.Revs} 走回{kv.Value.Tiles}格"));
        }
    }
}
