using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // /nav2 的执行端:拍快照、后台规划、逐边执行、对不上就重规划。
    // 和 RecedingNav 并存,谁后启动谁接管,旧路径的代码没有动过。
    //
    // 线程:Go/Cancel/StatusJson 在 HTTP 线程,只碰 _pendingGo、_cancelWanted、_report;其余都在主线程
    public static partial class NavRunner
    {
        enum Phase { Idle, WaitGround, Planning, Running, Paused, Ride, Cruise, AirPass, Float, MountFly }

        sealed record Report(int Id, string State, string Reason, string Detail, string Pause,
            int Edge, int Edges, string Kind, float Progress, int Gx, int Gy, int Col, int Row, int Replans, string Needs)
        {
            public TilePos Requested { get; init; }
            public TilePos? Destination { get; init; }
            public bool Surface { get; init; }
            public int CorridorLeg { get; init; }
            public int CorridorLegs { get; init; }
            public TilePos? Waypoint { get; init; }
            public int CorridorReplans { get; init; }
        }

        const string Owner = "nav2";
        const Ax Axes = Ax.Move | Ax.Jump | Ax.Vertical;
        static readonly IExecWorld World = new NavSnapshot.LiveWorld();

        const int MaxReplans = 5;
        // 离目标近了这么多格,重规划次数重新算。长路程一路总会碰到几次落点偏差,不该攒到一起判失败
        const int ReplanProgressCells = 10;
        const int DoorOpenTicks = 30;
        const int MaxWaitTicks = 240;
        const int StarvedTicks = 30;

        // 这条边要用手而战斗正拿着时,最多原地等这么久
        const int MaxHandWaitTicks = 300;

        // tb_nav 给的行常常差一点:坐标按头顶算差 2,给地板差 1。1104 放宽到 8:模型从地图上挑的点常落在洞里半空
        // ((790,404) 那一列能站的是 413),差 3 行以上就按原样硬规划,目标悬空要搭台子,搜索在裂砖区直接爆到 12 秒
        const int NearRowReach = 8;

        // 一趟最多走这么多段没搜到终点的路。每段都得比开工时离目标近,这个数只防来回打转
        const int MaxPartialLegs = 40;

        // 判不出站立姿态时最多再等这么久。刚复活或刚被撞开时人还没落稳
        const int MaxPoseWaitTicks = 60, PoseRetryTicks = 10;

        // 到达验收:最后一条边停稳后,碰撞箱离对齐位不超过这么多像素
        const float ArriveSlackPx = 8f;

        // 非最后一条边结束时允许的偏差。跑着过去不用对齐,下一条边自己会走到位
        const float PassSlackPx = 16f;

        // 开始一条边时人和 From 的偏差上限,再远就是被撞走了
        const float OffRouteSlackPx = 24f;

        static int _nextId;
        static Request _pendingGo;
        static int _cancelWanted;
        static Report _report;
        static uint _lastUpdate;

        // Shore:目标原本在水里,Goal 已经换成最近的岸
        // Guard/DigCap:只有地下狩猎(HuntMode.Dig)给(11-19):这一趟的禁挖区(拍快照时那些格挖不动)和这一趟最多挖几格
        sealed record Request(int Id, NavGoal Goal, bool NearRow, int RangeBoost, bool IgnoreWater, bool NoDig = false, bool Shore = false, bool NoMine = false, bool Surface = false, TilePos? Destination = null, bool Corridor = true, bool NoPlace = false, DigGuard Guard = null, int DigCap = 0);

        // 正在跑的这一趟带的禁挖区(NavSnapshot.Capture 每次拍快照取)。不是地下狩猎发的寻路就是 null
        public static DigGuard ActiveGuard => _phase != Phase.Idle ? _job?.Guard : null;
        // 这一趟(还没开下一趟之前也留着)实际挖掉了几格,按走完的边累计;TotalDugCells 开游戏以来的总数。地下狩猎统计用
        public static int DugCells { get; private set; }
        public static int TotalDugCells { get; private set; }

        static Phase _phase;
        static Request _job;
        static NavProfile _profile;
        static Task<RoutePlan> _planTask;
        static CancellationTokenSource _cancel;
        static IReadOnlyList<NavEdge> _path = Array.Empty<NavEdge>();
        static int _index;
        static EdgeStep _step;
        static readonly HashSet<(EdgeKind Kind, TilePos From, TilePos To)> BlockedMoves = new();
        // 同一条边执行失败的次数,一趟导航内累计(走廊换段、重算都不清)。到 RepeatFailBlock 次就拉黑:
        // 原来只有上台阶失败、碰水才拉黑,别的边失败只重规划,规划出来还是它。1105 新世界地牢 (595,936)
        // 抓绳 + 从绳上跳到 931 行,每次都落回 936 行,同一个计划重复 6 次、走廊重算 3 次全是这一条
        static readonly Dictionary<(EdgeKind Kind, TilePos From, TilePos To), int> FailedMoves = new();
        const int RepeatFailBlock = 2;

        static void NoteFailedMove(NavEdge edge)
        {
            var key = (edge.Kind, edge.From.Tile, edge.To.Tile);
            int n = FailedMoves.TryGetValue(key, out int seen) ? seen + 1 : 1;
            FailedMoves[key] = n;
            // 12-02 克 K9:挖格的边失败,日志写那格是什么、为什么;挖不动/到拉黑次数的那格本趟当挖不动(BadDigCells)
            BadDigCells.OnEdgeFailed(_job?.Id ?? 0, edge, n, n >= RepeatFailBlock && !BlockedMoves.Contains(key),
                _step != null && ReferenceEquals(_step.Edge, edge) ? _step.Why : "");
            // 钩爪:换个起点钩到同一个落点算同一回事。11-10 神庙 (1555,1215):每次重规划起点差一格,同一个落点连着失败 6 次
            // (都是落在高 2 行的地方),每条边各记 1 次,谁也没到拉黑的数,25 秒后整趟重算才换路
            if (edge.Kind == EdgeKind.Grapple)
            {
                var any = (edge.Kind, LabelSearch.AnyFrom, edge.To.Tile);
                int m = FailedMoves.TryGetValue(any, out int was) ? was + 1 : 1;
                FailedMoves[any] = m;
                if (m >= RepeatFailBlock && BlockedMoves.Add(any))
                    DiagLog.Write($"[nav2] #{_job.Id} 钩爪到 ({edge.To.Tile.X},{edge.To.Tile.Y}) 失败 {m} 次,不管从哪钩,这个落点不要了");
                NoteStuckGrapple(edge);
            }
            if (n < RepeatFailBlock || !BlockedMoves.Add(key)) return;
            DiagLog.Write($"[nav2] #{_job.Id} {edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) 执行失败 {n} 次,这条边拉黑");
        }

        // 【钩完人没动:这一片起点的钩爪都不要】(11-23 寻路校准实跑,MasterTest 题 4 (3472,1298),每趟必现,寻路校准会话加):
        // 人站在斜坡上、身边贴着一块石头,钩一出手就挂在身边,人往左挪 8px 停住。按落点拉黑以后,下一轮从隔壁一格起点钩隔壁落点,
        // 又同样失败 2 次,一共连着 4 次重规划(244 秒那趟)。钩完人离起点不超过 1 格 = 钩没把人带走,和落点无关:
        // 起点附近 StuckRadius 格内这种失败累计 RepeatFailBlock 次,这一片起点出发的钩爪一律拉黑(写进 FailedMoves,ReblockFailedMoves 会补回)
        const int StuckRadius = 2;
        static void NoteStuckGrapple(NavEdge edge)
        {
            var from = edge.From.Tile;
            if (Math.Abs(_col - from.X) > 1 || Math.Abs(_row - from.Y) > 1) return;   // 人被带走了,是落点的问题,按落点拉黑就够
            var key = (EdgeKind.Grapple, from, LabelSearch.AnyTo);
            FailedMoves[key] = FailedMoves.TryGetValue(key, out int was) ? was + 1 : 1;
            int near = 0;
            foreach (var (k, n) in FailedMoves)
                if (k.Kind == EdgeKind.Grapple && k.To == LabelSearch.AnyTo && Math.Abs(k.From.X - from.X) <= StuckRadius && Math.Abs(k.From.Y - from.Y) <= StuckRadius)
                    near += Math.Min(n, RepeatFailBlock);
            if (near < RepeatFailBlock) return;
            for (int dy = -StuckRadius; dy <= StuckRadius; dy++)
                for (int dx = -StuckRadius; dx <= StuckRadius; dx++)
                {
                    var k = (EdgeKind.Grapple, new TilePos(from.X + dx, from.Y + dy), LabelSearch.AnyTo);
                    FailedMoves[k] = Math.Max(RepeatFailBlock, FailedMoves.GetValueOrDefault(k));
                    BlockedMoves.Add(k);
                }
            DiagLog.Write($"[nav2] #{_job.Id} 钩爪在 ({from.X},{from.Y}) 附近钩完人都没动({near} 次),这一片 {2 * StuckRadius + 1}x{2 * StuckRadius + 1} 起点不再用钩爪");
        }

        // 【上一趟拉黑的边,在原地紧接着再开一趟时接着认】(11-28 G3,11-27 鱼 #190→#191 (5012,733)、#256→#257 (1925,396)):
        // 以前每开一趟就把 FailedMoves 清空,上一趟刚试了两次才拉黑的 Drop/Fall/MineStairUp,下一趟(多半是鱼马上重发同一个目标)
        // 又各试两次、又一样失败,两趟都栽在同一个地方。现在新一趟开工时人还在上一趟结束的地方附近(CarryRadius 格内)、
        // 隔得不久(CarryTicks 内),上一趟已经拉黑(失败 ≥RepeatFailBlock 次)的边照旧拉黑;没到次数的不带(只失败一次多半是偶然)
        const uint CarryTicks = 90 * 60;
        const int CarryRadius = 4;
        static uint _lastFinishTick;
        static (int X, int Y) _lastFinishAt = (-1, -1);
        static void ResetFailedMoves()
        {
            var keep = new List<KeyValuePair<(EdgeKind Kind, TilePos From, TilePos To), int>>();
            var p = Main.LocalPlayer;
            bool carry = false;
            if (p != null && _lastFinishAt.X >= 0 && Main.GameUpdateCount - _lastFinishTick <= CarryTicks)
            {
                int c = (int)(p.Center.X / 16f), r = NavSnapshot.FeetRowOf(p);
                if (Math.Abs(c - _lastFinishAt.X) <= CarryRadius && Math.Abs(r - _lastFinishAt.Y) <= CarryRadius)
                {
                    carry = true;
                    foreach (var kv in FailedMoves)
                        if (kv.Value >= RepeatFailBlock) keep.Add(kv);
                }
            }
            BadDigCells.OnNewTrip(carry, _job?.Id ?? 0);   // 12-02 克 K9:本趟挖不动的格,跟拉黑边一样的带法
            BlockedMoves.Clear();
            FailedMoves.Clear();
            foreach (var kv in keep) { FailedMoves[kv.Key] = kv.Value; BlockedMoves.Add(kv.Key); }
            if (keep.Count > 0)
                DiagLog.Write($"[nav2] #{_job?.Id} 上一趟在这附近拉黑的 {keep.Count} 条边接着拉黑:"
                    + string.Join(" ", keep.Take(6).Select(k => $"{k.Key.Kind}({k.Key.From.X},{k.Key.From.Y})->({k.Key.To.X},{k.Key.To.Y})")));
        }

        // 走廊换段、重算时会清 BlockedMoves,反复失败过的边要重新拉黑
        static void ReblockFailedMoves()
        {
            foreach (var (key, n) in FailedMoves)
                if (n >= RepeatFailBlock) BlockedMoves.Add(key);
        }
        static int _replans, _nearest;
        static int _waited;
        static int _handWait;
        static int _poseWait;
        static bool _partial;
        static int _partialLegs;
        // 走半截停在同一格几次了。走廊航点进不去时(蜂巢壳里、封死的空腔),局部寻路每次都走到壳外同一格就超预算,
        // 离航点"57->7"看着有进展,走廊就一直不换航点(11-08 直播丛林蜂巢,每次规划 12 秒)
        static int _samePartialEnd;
        static TilePos _lastPartialEnd = new(-1, -1);
        static string _pause;
        static uint _planStarted;
        static int _col, _row;
        static int _windowRetries;
        static bool _snapshotHasUnknown;
        // 这次规划用的快照,只给规划完的诊断读
        static GridView _view;
        static bool _waterSafeReached;
        static bool _rejectedByLiveWater;
        static TilePos _requested;
        static bool _surfaceLegNeeded;

        // 两级寻路:远目标先在 4x4 粗格上算一条走廊,nav2 一个航点一个航点地走(Core/CorridorPlanner.cs)。
        // nav2 的快照窗口只比起终点包围盒宽 64 列,长途一次规划窗口外的通道等于不存在,预算一用完就退成直线硬挖;
        // 分成 ≤56 格的航段后每段窗口都小,预算都够,绕路的决定在粗格上一次算完
        sealed class CorridorRun
        {
            public List<TilePos> Waypoints;          // 最后一个是原目标
            public int Index;                        // 正在走第几个航点
            public NavGoal Final;                    // 原目标,连同 NearRow 一起留到最后一段
            public bool FinalNearRow;
            public int Replans;
            public int Rebuilds;                     // 人离航点太远(打架被推走、死了复活)时从脚下重建的次数
            public readonly HashSet<(int cx, int cy)> Blocked = new();
            public CoarseGrid Grid;
            public int Widen = 1;                    // 采样余量放宽到了几倍,见 PlanCorridorWidening
            public int DigCells;
            public string Note = "";
            // Waypoints[i] 是一段滑绳的起点时 Rides[i] 是那段滑绳(地狱直通车)。到了 i 先滑绳,滑完走 i+1
            public Dictionary<int, RopeRun> Rides = new();
            // 走廊里用到的竖井。滑绳失败一次就整趟不用井了(NoShaft),从脚下按没有井重算
            public List<ShaftLine> Shafts = new();
            public bool NoShaft;
            // Waypoints[i] 是骑史莱姆过水的进水点时 Floats[i] 是对岸上岸点(11-16)
            public Dictionary<int, TilePos> Floats = new();
            public HashSet<int> SurfaceHint = new();   // 没同步时按地表估的航点(CorridorResult.SurfaceHint)
            public TilePos? FloatHere => Floats.TryGetValue(Index, out var f) ? f : null;
            // 巡航失败过一次(超时、被打断):这一趟不再巡航,老老实实走
            public bool NoCruise;
            public bool OnFinal => Index >= Waypoints.Count - 1;
            public TilePos Waypoint => Waypoints[Math.Min(Index, Waypoints.Count - 1)];
            public RopeRun RideHere => Rides.TryGetValue(Index, out var r) ? r : null;
        }
        static CorridorRun _corridor;
        static bool _corridorLegNeeded;
        static bool _forceCorridor;   // 这一趟近目标局部规划没搜到,已经改用走廊(11-26,见 FinishUnplanned)
        static RopeRide _ride;
        static SlimeFloat _float;
        // 这一趟史莱姆过水失败过:不再用,重算走廊时当没有鞍
        static bool _noFloat;
        static CruiseFlight _cruise;
        static BeeCruiseFlight _beeCruise;   // 骑蜂巡航(BeeCruise.cs),和 _cruise 同用 Phase.Cruise
        static HookSprintFlight _hookSprint; // 钩跑(HookSprint.cs,11-22),同用 Phase.Cruise

        // ---- 地狱直通车(11-06)----
        // 走廊要不要把竖井算进去:上下差这么多行以上、井离起点或终点不太远,才把它采进网格。
        // 绳太短的不算(nav2 自己会爬)
        const int ShaftMinTrip = 60, ShaftMaxDetour = 1500, ShaftMinRows = 40, OtherShaftMargin = 400;

        // 登记过的竖井(兴趣点"地狱直通车")。绳从井口那一行往下一路连着才算,绳顶、绳底按地图现找
        static (int, int) _shaftGapNoted;
        static List<ShaftLine> KnownShafts(TilePos from, TilePos to)
        {
            var list = new List<ShaftLine>();
            if (Math.Abs(to.Y - from.Y) < ShaftMinTrip) return list;
            var poi = Poi.Find(Hellevator.PoiName);
            if (poi != null && Math.Min(Math.Abs(poi.X - from.X), Math.Abs(poi.X - to.X)) <= ShaftMaxDetour && HellShaft() is { } s) list.Add(s);
            // 【没登记的井也认】(11-16 bug 1:新井开工后 POI 改指 309 列,旧井 3368 寻路完全不认)。
            // 起点、终点之间(两边各放宽 OtherShaftMargin 列)所有 ≥ShaftMinRows 行的绳都采进来,离得近的优先,最多 4 根
            try
            {
                int x0 = Math.Min(from.X, to.X) - OtherShaftMargin, x1 = Math.Max(from.X, to.X) + OtherShaftMargin;
                var more = RopeShafts.InSpan(x0, x1, ShaftMinRows);
                more.Sort((a, b) => Math.Min(Math.Abs(a.Col - from.X), Math.Abs(a.Col - to.X)).CompareTo(Math.Min(Math.Abs(b.Col - from.X), Math.Abs(b.Col - to.X))));
                foreach (var m in more)
                {
                    if (list.Count >= 4) break;
                    if (list.Exists(o => Math.Abs(o.Col - m.Col) <= 2 && o.Top <= m.Bottom && m.Top <= o.Bottom)) continue;
                    list.Add(m);
                }
            }
            catch (Exception e) { DiagLog.Write($"[nav2] 找井出错 {e.Message}"); }
            // 最近连着滑不成的井不采(11-28 G3,见 RopeShafts.NoteFail)
            int dropped = list.RemoveAll(sl => RopeShafts.RecentFails(sl.Col, sl.Top, sl.Bottom) >= RopeShafts.FailLimit);
            if (dropped > 0) DiagLog.Write($"[nav2] #{_job?.Id} 走廊不采 {dropped} 根最近连着滑不成的井");
            return list;
        }

        // 登记过的直通车那根绳(井口到井底,断一两格当连着),没有返回 null
        static ShaftLine HellShaft()
        {
            var poi = Poi.Find(Hellevator.PoiName);
            if (poi == null) return null;
            int col = poi.X;
            static bool Rope(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileRope[Main.tile[x, y].TileType];
            int top = -1;
            for (int y = poi.Y - 3; y <= poi.Y + 3 && top < 0; y++) if (Rope(col, y)) top = y;
            if (top < 0) return null;
            while (Rope(col, top - 1)) top--;
            int bottom = top;
            while (Rope(col, bottom + 1)) bottom++;
            // 【断了一两格不算断】(11-10 直播:直通车绳在 (3332,297) 缺了一格,绳顶到断口只有 10 行 < 40,
            // 整口井没登记,寻路不坐直通车,一格一格爬着下去)。断口 ≤2 行跳过去接着往下找,顺带记一笔让人去补
            while (bottom - top < ShaftMinRows * 50)
            {
                int gap = 1;
                while (gap <= 2 && !Rope(col, bottom + gap)) gap++;
                if (gap > 2) break;
                if (_shaftGapNoted != (col, bottom + 1)) { _shaftGapNoted = (col, bottom + 1); DiagLog.Write($"[nav2] 地狱直通车的绳在 ({col},{bottom + 1}) 断了 {gap - 1} 格,先当连着用,记得补上"); }
                bottom += gap;
                while (Rope(col, bottom + 1)) bottom++;
            }
            if (bottom - top < ShaftMinRows) return null;
            return new ShaftLine(col, top, bottom);
        }

        // 【目标就在直通车的绳上】(11-12 直播:肥鱼挂在 3332 列直通车上,发 (3332,1500)/(3332,1400)/(3331,1100) 想往下,
        // 绳那一列两边是井壁、旁边没落脚处,一律按"空中目标"报 air_unreachable,人挂在绳上不动)。
        // 目标在绳那一列 ±1、绳顶到绳底(脚行)之间,人又正挂在这根绳上:直接顺着绳滑/爬到那一行停住,算到了
        static TilePos? _ropeTarget;
        static TilePos? _flexSpot;   // 按附近行挑出来的目标格(PlanNear 只对它放宽)
        // 【11-16 联机第三天 bug 1 放宽】以前只认 POI 那口井、只在人正挂在绳上时才认,人站在井底/集水坑/井口、
        // 或者井没登记(旧井 3368),井里的目标一律 air_unreachable。现在:
        //   ① 目标列 ±1 有一根 ≥RopeShafts.MinRows 行的绳经过目标行(任何井,不只 POI);
        //   ② 人挂在这根绳上 → 直接滑;人就在井里/井旁 6 列内、高度在绳的范围里 → 抓绳(隔着井壁先挖开)再滑;
        //   ③ 人离得远 → 先走到绳的一头(井口,人在井底下面就去井底),到了抓绳滑到目标行(_ropePending,Finish 里接上)
        // 目标行站得住(井底台子、侧面出口)而人又没挂在绳上:照常规划,不走这里
        static (ShaftLine Shaft, int Row)? _ropePending;
        static bool TryRopeTarget(Player p)
        {
            var t = _requested;
            if (p == null) return false;
            var s = RopeShafts.At(t);
            if (s == null && HellShaft() is { } h && Math.Abs(t.X - h.Col) <= 1 && t.Y >= h.Top && t.Y <= h.Bottom + 3) s = h;
            if (s == null) return false;
            int pc = (int)(p.Center.X / 16f), feet = NavSnapshot.FeetRowOf(p);
            bool hanging = p.pulley && Math.Abs(pc - s.Col) <= 1;
            // 联机下目标那段没加载:IsAir 当"未知"不算空中,这里照样按井里的目标处理(At 已经确认是往下通的绳)
            if (!hanging && !AirPass.IsAir(t) && RopeShafts.Loaded(t.X, t.Y)) return false;
            // 这根绳最近连着滑不成(11-28 G3,战斗平台1 3599 列连失败 3 次):不再抓绳,照普通目标规划(空中目标飞/钩/搭上去)。
            // 人已经挂在这根绳上不算(那就是抓住了,直接滑)
            if (!hanging && RopeShafts.RecentFails(s.Col, s.Top, s.Bottom) is int rf && rf >= RopeShafts.FailLimit)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 目标 ({t.X},{t.Y}) 在 {s.Col} 列绳上({s.Top}~{s.Bottom}),可这根绳最近滑了 {rf} 次都没成"
                    + $"({RopeShafts.FailWhy(s.Col, s.Top, s.Bottom)}):不抓绳,照普通目标走(飞/钩/搭)");
                return false;
            }
            int row = Math.Clamp(t.Y, s.Top + 3, s.Bottom + 3);
            _ropeTarget = new TilePos(s.Col, row);
            _corridorLegNeeded = false; _corridor = null;
            if (hanging)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 目标 ({t.X},{t.Y}) 在 {s.Col} 列绳上({s.Top}~{s.Bottom}),人挂着这根绳:顺着绳滑到 {row} 行停住");
                BeginRide(p, new RopeRun(s.Col, feet, row, 0, 0));
                return true;
            }
            int dx = pc - s.Col;
            if (Math.Abs(dx) <= 6 && feet >= s.Top && feet <= s.Bottom + 4)
            {
                int side = Math.Abs(dx) <= 1 ? 0 : Math.Sign(dx);
                DiagLog.Write($"[nav2] #{_job.Id} 目标 ({t.X},{t.Y}) 在 {s.Col} 列绳上({s.Top}~{s.Bottom}),人在旁边 ({pc},{feet}):{(side == 0 ? "抓绳" : "挖开井壁抓绳")}滑到 {row} 行");
                BeginRide(p, new RopeRun(s.Col, feet, row, side, 0));
                return true;
            }
            // 离得远:先去绳的一头。人比绳底还低(在地狱)就去井底,否则去井口
            bool viaBottom = feet > s.Bottom + 4 && Math.Abs(feet - (s.Bottom + 3)) < Math.Abs(feet - s.Top);
            var entry = viaBottom ? new TilePos(s.Col, s.Bottom + 3) : new TilePos(s.Col, s.Top - 1);
            _ropePending = (s, row);
            _ropeTarget = null;
            _job = _job with { Goal = new StandAt(entry), NearRow = true, Surface = false };
            _corridorLegNeeded = _job.Corridor && CorridorAuto;
            DiagLog.Write($"[nav2] #{_job.Id} 目标 ({t.X},{t.Y}) 在 {s.Col} 列绳上({s.Top}~{s.Bottom}),人在 ({pc},{feet}) 不在井里:先去{(viaBottom ? "井底" : "井口")} ({entry.X},{entry.Y}),到了抓绳滑到 {row} 行");
            Publish("waiting");
            return true;
        }

        // 站在 t(身体左列, 脚行)时身子外扩 pad 格碰到微光
        static bool ShimmerNear(TilePos t, NavProfile profile, int pad)
        {
            for (int x = t.X - pad; x <= t.X + profile.BodyCols - 1 + pad; x++)
                for (int y = t.Y - profile.BodyRows + 1 - pad; y <= t.Y + pad; y++)
                    if (Predicates.InBounds(x, y) && Main.tile[x, y].LiquidAmount > 0 && Main.tile[x, y].LiquidType == Terraria.ID.LiquidID.Shimmer) return true;
            return false;
        }

        // 微光目标最近的岸:能站、身子外扩 2 格不碰微光(11-16 联机测试:外扩 1 格时挑了湖面上的平台,平台下面就是微光,
        // 落地多滑了几格掉进去沉了 120 行)。比目标低的位置加价(湖底下面的洞看着近,其实要穿过微光才到)
        static TilePos? NearestShimmerShore(in GridOverlay world, TilePos t, NavProfile profile, int radius)
        {
            TilePos? best = null;
            int bestCost = int.MaxValue;
            for (int y = t.Y - radius; y <= t.Y + radius; y++)
                for (int x = t.X - radius; x <= t.X + radius; x++)
                {
                    int cost = Math.Abs(x - t.X) + Math.Abs(y - t.Y) + (y > t.Y ? 3 * (y - t.Y) : 0);
                    if (cost >= bestCost || !world.Standable(x, y, profile.BodyCols, profile.BodyRows)) continue;
                    if (ShimmerNear(new TilePos(x, y), profile, 2)) continue;
                    bestCost = cost;
                    best = new TilePos(x, y);
                }
            return best;
        }

        // 走到井口/井底了(Finish arrived 之前):抓绳滑到目标行
        static bool BeginPendingRope(Player p)
        {
            if (_ropePending is not { } pr || p == null) return false;
            _ropePending = null;
            int pc = (int)(p.Center.X / 16f), feet = NavSnapshot.FeetRowOf(p);
            int dx = pc - pr.Shaft.Col;
            if (Math.Abs(dx) > 6) return false;
            _ropeTarget = new TilePos(pr.Shaft.Col, pr.Row);
            _corridor = null; _corridorLegNeeded = false;
            AxisLock.Release(Owner);
            DiagLog.Write($"[nav2] #{_job.Id} 到了 ({pc},{feet}),抓 {pr.Shaft.Col} 列的绳滑到 {pr.Row} 行");
            BeginRide(p, new RopeRun(pr.Shaft.Col, feet, pr.Row, Math.Abs(dx) <= 1 ? 0 : Math.Sign(dx), 0));
            return true;
        }
        // POST /nav_backend {"corridor":false} 关掉;单趟用 /nav_recede 的 "corridor":false
        public static bool CorridorAuto = true;
        // 目标近到这个程度就不费事算走廊,直接给 nav2(它的快照窗口够用)
        public const int CorridorMinDx = 96, CorridorMinDy = 48;
        const int MaxCorridorReplans = 3;
        const int MaxCorridorRebuilds = 6;
        const int MaxCorridorWiden = 4;   // 走廊没路时采样余量最多放宽到 4 倍(左右 800 列、上下 600 行)
        // 航点附近找站位的半径(格)。航点落在粗格里的代表性空气格上,一般当场就能站
        const int CorridorLegRadius = 10;

        public static bool IsActive =>
            _phase != Phase.Idle || Volatile.Read(ref _pendingGo) != null || Volatile.Read(ref _cancelWanted) != 0;

        public static int ReserveId() => Interlocked.Increment(ref _nextId);
        public static int CurrentId=>Volatile.Read(ref _report)?.Id??0;
        // 正在跑的这一趟要去哪(主线程用;没在跑是 null)。12-05:肉山平台防掉落钩看它,寻路自己要下平台时让路
        public static TilePos? ActiveGoal { get { var j = _job; return _phase != Phase.Idle && j != null ? j.Goal.Requested : null; } }
        // 走廊进度(12-03 水矢看门狗用):这一趟 id、第几段(1 起)、共几段、这一段的航点。没走廊 Legs=0
        public static (int Id, int Leg, int Legs, TilePos? Waypoint) CorridorNow
        {
            get { var r = Volatile.Read(ref _report); return r == null ? (0, 0, 0, null) : (r.Id, r.CorridorLeg, r.CorridorLegs, r.Waypoint); }
        }

        // 某一趟导航的最新状态(waiting/planning/running/paused/arrived/failed/cancelled)和原因。
        // 已经不是这一趟(被别的导航顶掉了)返回 null
        public static (string State, string Reason)? StateOf(int id)
        {
            var r = Volatile.Read(ref _report);
            return r != null && r.Id == id ? (r.State, r.Reason) : null;
        }

        // 立即返回 id,真正开工在下一次 Update
        public static int Go(int gx, int gy)
        {
            int id = ReserveId();
            Go(id, new StandAt(new TilePos(gx, gy)));
            return id;
        }

        // nearRow:调用方给的行不一定是脚所在行,开工时换成附近能站的行
        // rangeBoost:到了要用的工具比空手短或长多少格,ReachTile 按它算够不够得着
        // ignoreWater:不绕水,只求最快到
        // noDig:只走现成的路,不挖不放
        // noMine:绝不挖,但还能搭方块和平台
        // corridor:远目标先算粗走廊再分段走(默认开)。false = 老样子一次规划到底
        // noPlace:能挖,但一块方块、一根绳都不放(规划时当身上没材料)。捡掉落用:东西掉在岩石缝里要挖过去,但不值得为它搭东西
        // guard/digCap:地下狩猎专用(见 Request),别的调用方不给
        public static void Go(int id, NavGoal goal, bool nearRow = false, int rangeBoost = 0, bool ignoreWater = false, bool noDig = false, bool noMine = false, bool surface = false, bool corridor = true, bool noPlace = false, DigGuard guard = null, int digCap = 0)
        {
            var tile = goal.Requested;
            Volatile.Write(ref _report, new Report(id, "queued", "", "", null, 0, 0, "", 0f, tile.X, tile.Y, 0, 0, 0, "") {Requested=tile,Surface=surface});
            // 下水模式(/nav_caps {"water":true}):所有导航都不避水,目标在水里也直接去(11-08 主播)
            ignoreWater |= NavSnapshot.WaterMode;
            // 设计稿施工期间、人在工地附近:不挖方块(11-26 树屋群:为了走近放置点在树冠里挖了一条通道,把要挂东西的那格树叶挖没了)。
            // 照常走、飞、钩、搭平台;搭的有账(NavScaffold),收工时拆
            noMine |= TemplateBuild.NavNoMineNow();
            var dropped = Interlocked.Exchange(ref _pendingGo, new Request(id, goal, nearRow, rangeBoost, ignoreWater, noDig, NoMine: noMine,Surface:surface, Corridor: corridor, NoPlace: noPlace, Guard: guard, DigCap: digCap));
            if (dropped != null)
                RecedingNav.Nav2Finished(dropped.Id, "cancelled", "superseded", "", dropped.Goal.Requested.X, dropped.Goal.Requested.Y);
        }

        public static void Cancel()
        {
            // 还没开工的也要作废:光留取消标记的话,下一帧先清标记再接任务,人照样出发
            var dropped = Interlocked.Exchange(ref _pendingGo, null);
            if (dropped != null)
                Volatile.Write(ref _report, new Report(dropped.Id, "cancelled", "requested", "", null, 0, 0, "", 0f,
                    dropped.Goal.Requested.X, dropped.Goal.Requested.Y, 0, 0, 0, ""));
            Volatile.Write(ref _cancelWanted, 1);
        }

        // ---- 打完特殊怪捡掉落(11-09 主播:"打完捡了再走","如果捡不下了就打开宠物放东西进去",见 Flow/FightLoot.cs) ----
        // 只对赶路任务(/nav2/go、/nav_recede、RecedingNav 发的,发的地方调 MarkTravel):别的模块(钓鱼、盖房、捡东西……)
        // 盯着自己的 id,挂起它们的任务它们会以为被顶掉。挂起时 id 不变,/nav2/status?id= 报 paused、pause_reason "loot";
        // 捡完按原参数、同一个 id 重发(从人现在的位置重新规划)
        static readonly HashSet<int> _travelIds = new();
        static Request _suspended;
        static Report _suspendedReport;
        static Report _dropped;   // 作废的那一趟最后的状态,/nav2/status?id= 查它时返回(不然报 superseded)

        public static void MarkTravel(int id)
        {
            lock (_travelIds)
            {
                _travelIds.Add(id);
                if (_travelIds.Count > 64) _travelIds.Remove(_travelIds.Min());
            }
        }

        static bool IsTravel(int id) { lock (_travelIds) return _travelIds.Contains(id); }
        public static bool CurrentIsTravel => _job != null && _phase != Phase.Idle && IsTravel(_job.Id);
        public static int SuspendedId => _suspended?.Id ?? 0;
        // 导航在跑,或者赶路为了捡掉落挂起着:闲时自己干活的模块(挂旗、钓鱼、收获、种树)看这个,别在捡东西的空档插进来
        public static bool Busy => IsActive || _suspended != null;

        // 外面叫停(/nav2/cancel、/halt、RecedingNav.Stop):捡掉落时挂起的那一趟也一起作废。
        // 模块里自己收导航(LootSweep 捡到一件、潜水开始)走 Cancel(),不动挂起的那一趟
        // (11-09 测试:潜水捡银币时 Harvest 收导航,把挂起的赶路也作废了)
        public static void CancelFromOutside(string why = "requested")
        {
            if (_suspended != null) { FightLoot.Abort("导航被叫停"); global::AiTerra.NavBlast.Abort("导航被叫停"); DropSuspended("cancelled", why); }
            Cancel();
        }

        public static bool SuspendForLoot(string why = "先去捡掉落")
        {
            if (_suspended != null || _job == null || _phase == Phase.Idle || !IsTravel(_job.Id)) return false;
            var job = _job;
            // 走廊每段把目标换成这一段的航点,原目标在 _corridor.Final:接回时要去原目标
            // (11-09 测试:接回后只走到当前航点就报 arrived,原来的终点丢了)
            if (_corridor is { } cr) job = job with { Goal = cr.Final, NearRow = cr.FinalNearRow };
            ReleaseOurHook("挂起去捡掉落");
            _step?.Abort(); _step = null; _ride = null; _float?.Dismount(Main.LocalPlayer); _float = null; _cruise = null; _beeCruise = null; DropHookSprint(); _savedPath = null; _takeoff = null; _air = null; DropLead();
            _cancel?.Cancel();
            AxisLock.Release(Owner);
            _phase = Phase.Idle; _pause = null;
            var r = Volatile.Read(ref _report);
            var basis = r != null && r.Id == job.Id ? r
                : new Report(job.Id, "paused", "", "", null, 0, 0, "", 0f, job.Goal.Requested.X, job.Goal.Requested.Y, _col, _row, _replans, "") { Requested = job.Goal.Requested };
            _suspendedReport = basis with { State = "paused", Pause = "loot" };
            _suspended = job;
            DiagLog.Write($"[nav2] #{job.Id} {why},这一趟挂起");
            return true;
        }

        // 捡完了接着这一趟。挂起期间别人发了新导航就不接了(那趟算被顶掉)
        public static void ResumeSuspended(string why)
        {
            var job = _suspended;
            if (job == null) return;
            if (IsActive) { DropSuspended("cancelled", $"superseded #{CurrentId}"); return; }
            _suspended = null; _suspendedReport = null;
            DiagLog.Write($"[nav2] #{job.Id} 捡完了({why}),接着这一趟");
            Go(job.Id, job.Goal, job.NearRow, job.RangeBoost, job.IgnoreWater, job.NoDig, job.NoMine, job.Surface, job.Corridor, job.NoPlace, job.Guard, job.DigCap);
        }

        public static void DropSuspended(string state, string why)
        {
            var job = _suspended;
            if (job == null) return;
            _dropped = (_suspendedReport ?? new Report(job.Id, state, why, "", null, 0, 0, "", 0f, job.Goal.Requested.X, job.Goal.Requested.Y, _col, _row, _replans, "")) with { State = state, Reason = why, Pause = null };
            _suspended = null; _suspendedReport = null;
            DiagLog.Write($"[nav2] #{job.Id} 挂起的这一趟作废:{state} {why}");
            RecedingNav.Nav2Finished(job.Id, state, why, "", job.Goal.Requested.X, job.Goal.Requested.Y);
        }

        // 人死过一次,这一趟就作废,由调用方重新决定。接着走的话是从出生点往回赶,路线也全变了
        public static void OnRespawn()
        {
            if (_phase != Phase.Idle) Finish("failed", "died", "人死了,在出生点复活");
        }

        // 滑绳时不让:挂在绳上停下来点灯,滑绳的状态就丢了
        // 正在顺着直通车的绳滑(RopeRide 自己管上下键);RopeCatch 这时不插手
        public static bool Riding => _phase == Phase.Ride;
        // 正在执行自己规划的离地动作(掉、跳、飞、钩爪):落点核过,RopeCatch 这类反射不插手(有翅膀后会规划穿过绳旁的长下落)
        public static bool PlannedAirborne => _phase == Phase.Cruise || _phase == Phase.AirPass || _phase == Phase.Running
            && _step?.Edge.Kind is EdgeKind.Fall or EdgeKind.Drop or EdgeKind.Jump or EdgeKind.Grapple or EdgeKind.RopeExit;
        static bool _hookHeld;
        // 这次任务自己打出去的钩爪还挂着。边失败、任务结束时收回,不然人吊在半空,重规划在 TickWait 里报 not_supported
        static bool _ourHook;

        // 自己的钩头全收回:挂着的(RemoveAllGrapplingHooks)和还在飞的(钩爪弹幕)
        static void KillOwnHooks(Player p, string why)
        {
            int killed = 0;
            if (p.grappling[0] >= 0) { p.RemoveAllGrapplingHooks(); killed++; }
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                var proj = Main.projectile[i];
                if (proj.active && proj.owner == p.whoAmI && Main.projHook[proj.type]) { proj.Kill(); killed++; }
            }
            if (killed > 0) DiagLog.Write($"[nav2] 收回钩爪 {killed} 个:{why}");
        }

        static void ReleaseOurHook(string why)
        {
            if (!_ourHook) return;
            _ourHook = false;
            var p = Main.LocalPlayer;
            if (p == null || p.grappling[0] < 0) return;
            p.RemoveAllGrapplingHooks();
            DiagLog.Write($"[nav2] 收回钩爪:{why}");
        }
        public static bool CanYieldForLighting => _phase != Phase.Ride && _phase != Phase.Cruise && _phase != Phase.AirPass && (_step == null
            || _step.Edge.Kind is EdgeKind.Walk or EdgeKind.StepUp);
        internal static bool AllowsPassingUse => _phase == Phase.Running && _pause == null
            && _step?.Edge.Kind == EdgeKind.Walk;

        public static bool NeedsHand => _step?.Edge.PlaceItem > 0
            || _step?.Edge.TilesCleared > 0;

        public static bool Placing => _step?.Edge.PlaceItem > 0;

        public static void PauseForLighting()
        {
            if (_job == null || _phase == Phase.Idle || !CanYieldForLighting) return;
            SavePathForPause();
            _leadRunning = false;   // 后台那次规划下面跟着叫停了,先走的几步走完照常重规划
            _step?.Abort(); _step = null;
            _cancel?.Cancel();
            AxisLock.Release(Owner);
            _phase = Phase.WaitGround; _waited = 0; _pause = "lighting";
            Publish("paused");
        }

        public static void ResumeAfterLighting()
        {
            if (_pause != "lighting" || _phase == Phase.Idle) return;
            _pause = null; _lastUpdate = Main.GameUpdateCount;
            Publish("waiting");
        }

        // 让给战斗的这段时间不算导航在跑:走位和开火都拿回去,打完从人现在的位置重新规划
        public static bool FightPaused => _pause == FightPause;

        const string FightPause = "fight";

        // 站稳时才停。绳上、搭建、半空停下来人会掉下去
        public static bool CanYieldForFight(Player player) =>
            _phase != Phase.Idle && _phase != Phase.Cruise && _phase != Phase.AirPass && _job != null && player.velocity.Y == 0f && !player.pulley
            && (_step == null || _step.Edge.Kind is EdgeKind.Walk or EdgeKind.StepUp or EdgeKind.MineForward
                or EdgeKind.MineDown or EdgeKind.MineStairUp or EdgeKind.MineTarget
                // 架桥也让:人站在刚铺好的平台上,停下来打不会掉。以前一路铺 113 格桥不停,
                // 巨型陆龟连撞 4 下 120+ 把人撞死(11-08 测试存档,"走位没管 寻路中")
                or EdgeKind.Bridge);

        // 12-04 #42 急情(刚被敌怪本体打中、血低于三成身边有怪、穿墙怪贴到几格内,见 FightBreak.UrgentWhy)时放宽:
        // 落下/下平台的边在半空也让(本来就在往下掉,松手只是不再控落点),起跳那一帧也让;等落地/规划中人在空中也让。
        // 绳上、钩着、搭建、巡航/飞行坐骑/漂浮这些照旧不让(松手会掉下去)。12-03 直播:先走的几步以 Fall 收尾、
        // 人停在那等后台规划,幻灵 2 格内连打两下 253/222,CanYieldForFight 一直不放
        public static bool CanYieldUrgent(Player player) =>
            CanYieldForFight(player)
            || _phase is Phase.WaitGround or Phase.Planning or Phase.Running && _job != null && !player.pulley && player.grappling[0] < 0
               && (_step == null || _step.Edge.Kind is EdgeKind.Fall or EdgeKind.Drop
                   || player.velocity.Y == 0f && _step.Edge.Kind == EdgeKind.Jump);

        public static void PauseForFight()
        {
            DiagLog.Write($"[nav2] #{_job.Id} 怪贴过来了,先打");
            SavePathForPause();
            _leadRunning = false;   // 后台那次规划下面跟着叫停了,先走的几步走完照常重规划
            _step?.Abort(); _step = null;
            _cancel?.Cancel();
            AxisLock.Release(Owner);
            _phase = Phase.WaitGround; _waited = 0; _pause = FightPause;
            Publish("paused");
        }

        public static void ResumeAfterFight()
        {
            if (!FightPaused || _phase == Phase.Idle) return;
            DiagLog.Write($"[nav2] #{_job.Id} 打完了,接着走");
            _pause = null; _lastUpdate = Main.GameUpdateCount;
            Publish("waiting");
        }

        public static bool ReservesForLighting(int x, int y)
        {
            if (_phase == Phase.Idle) return false;
            for (int i = _index; i < _path.Count; i++)
            {
                var edge = _path[i];
                foreach (var edit in edge.Edits)
                    if (edit.Tile.X == x && edit.Tile.Y == y) return true;
                if (edge.Kind is EdgeKind.RopeUp or EdgeKind.RopeDown
                    && x == edge.To.Tile.X
                    && y >= Math.Min(edge.From.Tile.Y, edge.To.Tile.Y) - 3
                    && y <= Math.Max(edge.From.Tile.Y, edge.To.Tile.Y) + 3) return true;
            }
            return false;
        }

        // 每 tick 在 SetControls 里调。返回 true 表示这一 tick 的控制键归这里
        public static bool Update(Player player)
        {
            try { return UpdateInner(player); }
            catch (Exception e)
            {
                // SetControls 外层会吞异常,不记下来就是人站着不动、日志一片空白
                EventLog.W(Ev.Fail, $"[nav2] EXC {e.GetType().Name}: {e.Message} @ {e.StackTrace?.Split('\n')[0]?.Trim()}");
                Finish("failed", "exception", e.Message);
                return false;
            }
        }

        // 【闲时预热跳跃表】(11-11):换了装备、进出水,运动参数一变,下一次规划开头要先整张建表(带飞行的约半秒),
        // 人站着等。闲着时每 2 秒看一眼,表不在缓存里就后台先建好
        const int WarmEveryTicks = 120;
        static uint _warmAt;
        static bool _beeLand;
        static Task _warm;
        public static void WarmJumps(Player player)
        {
            // 任务在骑蜂边半路结束(取消/失败/到了):还骑着蜜蜂就按下降落,落地再下坐骑(空中直接下会摔)
            if (_beeLand && player != null)
            {
                if (player.mount.Active && (player.mount.Type is Terraria.ID.MountID.Bee or Terraria.ID.MountID.QueenSlime || NavSnapshot.IsBroomType(player.mount.Type)))
                {
                    if (player.velocity.Y != 0f && !player.wet) { player.controlDown = true; player.controlJump = player.controlUp = false; return; }
                    int mt = player.mount.Type;
                    player.mount.Dismount(player);
                    DiagLog.Write($"[nav2] 任务结束时还骑着{(mt == Terraria.ID.MountID.Bee ? "蜜蜂" : mt == Terraria.ID.MountID.QueenSlime ? "羽翼史莱姆" : NavSnapshot.BroomName(mt))},落地后下坐骑");
                }
                _beeLand = false;
            }
            if (Main.GameUpdateCount < _warmAt || _warm is { IsCompleted: false } || player == null || !player.active || player.dead) return;
            _warmAt = Main.GameUpdateCount + WarmEveryTicks;
            var profile = NavSnapshot.ProfileOf(player);
            var calm = NavSnapshot.LastCalm;
            bool needCalm = calm != null && !ReferenceEquals(calm, profile) && !JumpTable.Cached(calm);
            bool wet = player.wet;   // 水里起步的规划还要水里那张表(EdgeGen.WetTable)
            if (JumpTable.Cached(profile) && !needCalm && !wet) return;
            _warm = Task.Run(() => { JumpTable.For(profile); if (needCalm) JumpTable.For(calm); if (wet) { JumpTable.WetFor(profile); if (calm != null) JumpTable.WetFor(calm); } });
        }

        static bool UpdateInner(Player player)
        {
            _col = (int)(player.position.X / NavUnits.TilePx);
            _row = NavSnapshot.FeetRowOf(player);
            TakeRequests();
            if (_phase == Phase.Idle) return false;
            _lastUpdate = Main.GameUpdateCount;
            SpeedLogTick(player);

            if (!player.active || player.dead) { Finish("failed", "no_player"); return false; }
            if (FightPaused) return false;
            // 空中目标:路上(走、跳、巡航、飞)身子擦过就算到,剩下的路不走了,松手自然落下
            if (_airTarget is { } airAt && !_airDone && _phase != Phase.AirPass && AirPass.Passed(player, airAt))
            {
                _airDone = true;
                Finish("arrived", "", $"路上经过了空中目标 ({airAt.X},{airAt.Y})");
                return false;
            }
            // 走到门前原版自己开门,键盘操作默认不开,这里放开
            player.doorHelper.AllowOpeningDoorsByVelocityAloneForATime(DoorOpenTicks);

            // 等落地、规划中人在空中、下面是岩浆:先飞起来往安全地挪(见 LavaGuard)
            if (_phase is Phase.WaitGround or Phase.Planning && LavaGuard.Apply(player, "等落地")) return true;

            switch (_phase)
            {
                case Phase.WaitGround: TickWait(player); return false;
                case Phase.Planning: TickPlanning(player); return false;
                case Phase.Paused: TickPaused(player); return false;
                case Phase.Ride: return TickRide(player);
                case Phase.Float: return TickFloat(player);
                case Phase.Cruise: return _hookSprint != null ? TickHookSprint(player) : _beeCruise != null ? TickBeeCruise(player) : TickCruise(player);
                case Phase.AirPass: return TickAirPass(player);
                case Phase.MountFly: return _mf != null ? TickMountFly(player) : false;   // 飞行坐骑模式(NavRunner.MountFly.cs)
                default: return TickRunning(player);
            }
        }

        // 走廊里的一段滑绳。移动键全归这里(打怪的按跳会松了绳),只有挖开口时拿手,滑的时候手留给打怪
        static bool TickRide(Player player)
        {
            if (!_ride.NeedsHand && AxisLock.Has(Owner, Ax.Use)) AxisLock.Release(Owner);
            if (!AxisLock.Take(Owner, _ride.NeedsHand ? Axes | Ax.Use : Axes, () => IsActive))
            {
                // 别人占着键:挂在绳上不动就是安全的,等它放开
                Publish("paused");
                return false;
            }
            int st = _ride.Tick(player);
            if (st == 0) { Publish("running"); return true; }
            var run = _corridor;
            var ride = _ride;
            _ride = null;
            AxisLock.Release(Owner);
            if (st < 0)
            {
                RopeShafts.NoteFail(ride.Run.Col, ride.Top, ride.Bottom, ride.Why);   // 同一根连失败两次就换办法(11-28 G3)
                Finish("failed", "rope_ride", ride.Why);
                return true;
            }
            RopeShafts.NoteOk(ride.Run.Col, ride.Top, ride.Bottom);
            // 目标就是绳上这一行(TryRopeTarget):挂到了就算到,不再往下走
            if (_ropeTarget is { } rt)
            {
                Finish("arrived", "", $"挂在直通车绳上 ({rt.X},{_row}),目标行 {rt.Y}");
                return true;
            }
            // 滑完了:人挂在出口那一行(或站在绳头),接着走下一个航点,nav2 从绳上起步
            run.Index++;
            SkipToFinalIfNear(run, _col, _row);
            _takeoffTried = false;
            _corridorLegNeeded = true;
            BlockedMoves.Clear(); ReblockFailedMoves();
            _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue; _poseWait = 0; _waited = 0;
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        // ---- 翅膀巡航(11-07)----
        // 走廊里前面的航点够远、人有翅膀、站在干地上:先在快照上用 CruiseSim 仿真"按住跳飞起来滑过去、到点刹车落下",
        // 路上不碰东西、落点站得住才飞。从最远的航点往近了试,成了就整段飞过去,落地后接着走后面的航点
        public const int CruiseMinCols = 32, CruiseMaxCols = 160;
        // 骑蜂一段最远:满速 6 列/秒飞 5 秒、疲劳期再慢慢飞(11-16 主播:"蜜蜂可以飞 10 秒")。远的航点仿真报 tired 就试近一点的
        const int BeeCruiseMaxCols = 240;
        static int MaxCruiseCols(NavProfile p) => p.HasBroom ? BroomCruiseMaxCols : p.HasWings ? CruiseMaxCols : p.HasBee ? BeeCruiseMaxCols : SprintOnly(p) ? SprintCruiseMaxCols : CruiseMaxCols;
        // 【女巫扫帚模式】(11-20):有扫帚/UFO/猪鲨坐骑/海盗船就骑它巡航(无限飞,连有翅膀也优先它:横速 7.75~9、不用落地补飞行时间)。
        // 仿真和执行是骑蜂那一套(BeeCruiseSim/BeeCruiseFlight),档案换成这只坐骑的数(NavSnapshot.BroomProfile)。一段最远 400 列
        const int BroomCruiseMaxCols = 400;
        // 悬停坐骑巡航用的档案:扫帚类优先;没有扫帚、没翅膀有蜜蜂才骑蜂;都不是返回 null(走翅膀/羽翼史莱姆那套)
        static NavProfile HoverCruiseProfile(NavProfile p, Player player) =>
            p.HasBroom ? NavSnapshot.BroomProfile(p, player) : !p.HasWings && p.HasBee ? p : null;
        // 只有羽翼史莱姆能飞(没翅膀、没蜜蜂):巡航按骑着它的档案规划和执行
        static bool PillionOnly(NavProfile p) => !p.HasWings && !p.HasBee && p.HasPillion;
        static NavProfile CruiseProfile(NavProfile p, Player player) => PillionOnly(p) ? NavSnapshot.PillionProfile(p, player) : p;
        // 巡航的几种试法(直升几帧 × 用哪份档案)。羽翼史莱姆(11-18):先试"升高再滑翔"(不悬停,飞得远:升 27 格再以 7.7 滑),
        // 都不行再试"跳+下悬停"(保持高度横飞 80 帧,过沟、过岩浆这种不能掉高度的地方)。实测一起飞就悬停一段只有 46~62 格
        static System.Collections.Generic.IEnumerable<(int Rise, NavProfile Profile)> CruiseTries(NavProfile p, Player player)
        {
            var cp = CruiseProfile(p, player);
            var flat = cp.Pillion ? cp with { HoverRunSpeed = 0f } : cp;
            foreach (int rise in CruiseRises) yield return (rise, flat);
            if (cp.Pillion) yield return (0, cp);
        }
        // 骑上以后身子往上长(脚不动):规划用的左上角 y 往上挪
        static double CruiseTop(NavProfile cp, Player player) => player.position.Y + player.height - cp.HeightPx;
        // 落点离目标航点那一行差太多(掉进坑里、落在高处平台上)就不飞
        const int CruiseRowSlack = 24;
        // 快照往上留这么多行,往下留这么多行(落点)。
        // 【72 → 160】(11-14 主播:"为什么会分为 40 段,理论上 5 段以内就能飞到"):Test2 出生点→渔场每段都"不巡航 unknown (x,275)",
        // 要飞 120~160 列远的航点时仿真先爬得更高再滑翔,好翅膀爬到 70 行开外就出了 72 行的快照,被当成未知格放弃,只好一段段走。
        // 窗口最多约 176×250 格,抓一次很快
        const int CruiseSkyRows = 160, CruiseDropRows = 40;

        // 起飞先直升几帧的几种试法(起飞点旁边有房子、墙时先升过去),0 优先
        static readonly int[] CruiseRises = { 0, 20, 40 };
        // 这一趟巡航失败过(超时、被打断):不再巡航。走廊的记在 CorridorRun.NoCruise,地表模式记这里
        static bool _cruiseFailed;

        static bool CanCruise(Player player, out NavProfile profile)
        {
            profile = null;
            if (_cruiseFailed || _job.IgnoreWater && !NavSnapshot.WaterMode) return false;
            // 撒旦军队进行中、人在不能建造区里:不巡航(主播 11-09:"天国里人物不易飞超过20格高";
            // 转去另一个门时巡航飞到桥面上方 53 格,怪全在脚下够不着)
            if (Dd2.ZoneOn && Dd2.InZone((int)(player.Center.X / 16f), (int)(player.Center.Y / 16f))) return false;
            if (player.velocity.Y != 0f || player.wet || player.pulley || player.mount.Active || player.grappling[0] >= 0) return false;
            profile = NavSnapshot.ProfileOf(player);
            // 没翅膀有蜜蜂坐骑:骑蜂巡航(11-16)。关了翅膀(nav_caps wings:false)ProfileOf 里 HasWings 就是 false
            // 没翅膀、没蜜蜂、有明胶后座:骑羽翼史莱姆巡航(11-18,NavSnapshot.PillionProfile),用翅膀巡航那套
            return profile.HasWings || profile.HasBee || profile.HasPillion || profile.HasBroom || SprintOnly(profile);
        }

        // 走廊:前面同一方向、够远的航点
        // takeoff:原地飞不起来时要不要去附近找起飞点(见 FindTakeoff)。铺桥前那次再试飞不找,飞不了就照常铺
        static bool TryBeginCruise(Player player, bool takeoff = true)
        {
            var run = _corridor;
            if (run == null || run.NoCruise || !CanCruise(player, out var profile)) return false;
            int fromCol = (int)(player.Center.X / NavUnits.TilePx);
            int dir = 0;
            var targets = new List<(int Index, int X, int Y)>();
            var refs = new List<TilePos> { new(fromCol, _row) };
            // 下一个航点远过 CruiseMaxCols:粗格走廊在悬空的直线上不拐弯,两个航点能隔 400 列。
            // 以前这种一律不飞,交给 nav2 在行 320 上铺 371 格桥走了 3 分钟(11-08 测试存档 2492→2084,直播 #1 高空架桥同一段)。
            // 沿起点到航点的连线先飞一段,落地后下一趟再接着飞(TargetIndex = -1,不推进航点)
            if (!run.Rides.ContainsKey(run.Index) && run.Waypoint is var far && Math.Abs(far.X - fromCol) > MaxCruiseCols(profile)
                && Math.Abs(far.Y - _row) <= CruiseSkyRows - 20)
            {
                int fdir = Math.Sign(far.X - fromCol), fromRow = _row;
                int LineRow(int col) => fromRow + (int)Math.Round((far.Y - fromRow) * Math.Clamp((col - fromCol) / (double)(far.X - fromCol), 0, 1));
                for (int d = CruiseMinCols; d <= MaxCruiseCols(profile); d += CruiseMinCols)
                {
                    int x = fromCol + fdir * d;
                    targets.Add((-1, x, LineRow(x)));
                }
                return CruiseOrTakeoff(player, profile, fromCol, fdir, targets, LineRow, $"/{run.Waypoints.Count} 途中", takeoff);
            }
            for (int i = run.Index; i < run.Waypoints.Count; i++)
            {
                if (run.Rides.ContainsKey(i)) break;                       // 滑绳那段不飞
                // 没同步时按估计地面线放的航点,同步了以后挪到真实能站处再比落点高低(11-17:估计 407 行、真实地表 318~336 行,巡航全判"落点不合适")
                var wp = SnapWaypoint(run.Waypoints[i], _row, run.SurfaceHint.Contains(i)) ?? run.Waypoints[i];
                int d = Math.Sign(wp.X - fromCol);
                if (d == 0 || (dir != 0 && d != dir)) break;                // 只朝一个方向
                if (Math.Abs(wp.X - fromCol) > MaxCruiseCols(profile) || Math.Abs(wp.Y - _row) > CruiseSkyRows - 20) break;
                dir = d;
                targets.Add((i, wp.X, wp.Y));
                refs.Add(wp);
            }
            // 落点按离它最近的那个航点比高低:飞到一半提前落下也行,但不能掉进峡谷、落到高台上
            int RefRow(int col) => refs.OrderBy(r => Math.Abs(r.X - col)).First().Y;
            return CruiseOrTakeoff(player, profile, fromCol, dir, targets, RefRow, $"/{run.Waypoints.Count}", takeoff);
        }

        // 巡航;飞不起来就(一段只找一次)在附近找个头顶空的起飞点,先走过去,到了再飞。
        // 11-09 测试:走廊开头人在一格宽的竖窄道里,6 种试法全落回原地,第一段交给 nav2,在丛林地下空洞上铺了 25 格平台桥
        // (主播:"人物不知道为什么开始搭建方块")。换起飞点原来只接在地表导航上,走廊这里没接
        static bool CruiseOrTakeoff(Player player, NavProfile profile, int fromCol, int dir, List<(int Index, int X, int Y)> targets,
            Func<int, int> refRow, string ofCount, bool takeoff)
        {
            if (TryCruise(player, profile, fromCol, dir, targets, refRow, ofCount)) { _takeoff = null; return true; }
            // (骑蜂也找:落点头顶有东西骑不上时,走到附近空的地方再飞,11-17 联机在湖边原地骑不上改成从湖底挖隧道)
            if (!takeoff || SprintOnly(profile) || dir == 0 || targets.Count == 0 || _takeoff != null || _takeoffTried) return false;
            _takeoffTried = true;
            if (FindTakeoff(player, profile, fromCol, dir, targets, refRow, out var at))
            {
                _takeoff = at;
                _cruiseRetry = true;
                DiagLog.Write($"[nav2] #{_job.Id} 原地飞不起来,先走到 ({at.X},{at.Y}) 再起飞(头顶 {TakeoffClearRows} 行空、仿真落点合适)");
            }
            return false;
        }

        // 【贴墙爬升】(11-26 主播:"为什么寻路不能沿着左侧的石头平台一路飞,翅膀不能飞时用钩爪重置,然后继续往上飞")。
        // 普通巡航只管横着飞远(目标要在 32 列外),近处高台(直播档撒旦平台:地面到行人地板 80~130 行开阔空中)局部规划只认站得住的格,
        // "飞一段→钩住石壁补满翅膀→再飞"拆不出来,12 秒超时。这里:目标比人高 WallClimbMinRows 行以上、横向 WallClimbMaxCols 列内,
        // 有翅膀和钩爪,就仿真"一直往上升,翅膀用完朝上方/斜上方打钩补满(CruiseSim.RiseAim),升过目标那层再横飞过去落下"。
        // 落点要在目标那层(差 2 行内)、离目标 10 列内、不在地板另一边才飞。同一趟同一个起点只试一次
        const int WallClimbMinRows = 20, WallClimbMaxCols = 90;
        static int _climbTriedJob = -1;
        static TilePos _climbTriedAt;
        static bool TryBeginWallClimb(Player player)
        {
            if (_job == null || _takeoff != null || !CanCruise(player, out var profile) || !profile.HasWings || !profile.HasHook || profile.Pillion) return false;
            int fromCol = (int)(player.Center.X / NavUnits.TilePx);
            var at = new TilePos(fromCol, _row);
            if (_climbTriedJob == _job.Id && Math.Abs(_climbTriedAt.X - at.X) <= 2 && Math.Abs(_climbTriedAt.Y - at.Y) <= 2) return false;
            // 目标:走廊里从当前航点往后挑最远的一个(高 WallClimbMinRows 行以上、横向 WallClimbMaxCols 列内、挪到站得住的地方);没走廊就是终点
            var cands = new List<(int Index, TilePos T)>();
            if (_corridor is { } run)
            {
                for (int i = run.Index; i < run.Waypoints.Count; i++)
                {
                    var w = run.Waypoints[i];
                    if (Math.Abs(w.X - fromCol) > WallClimbMaxCols) break;
                    if (_row - w.Y >= WallClimbMinRows) cands.Add((i, w));
                }
                cands.Reverse();
            }
            else if (_row - Goal.Y >= WallClimbMinRows && Math.Abs(Goal.X - fromCol) <= WallClimbMaxCols) cands.Add((-1, Goal));
            if (cands.Count == 0) return false;
            _climbTriedJob = _job.Id; _climbTriedAt = at;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var tried = new System.Text.StringBuilder();
            int cols = profile.BodyCols, rows = profile.BodyRows;
            foreach (var (idx, raw) in cands)
            {
                var goal = SnapWaypoint(raw, raw.Y) ?? raw;
                int up = _row - goal.Y;
                if (up < WallClimbMinRows) continue;
                int minX = Math.Max(1, Math.Min(fromCol, goal.X) - 60), maxX = Math.Min(Main.maxTilesX - 2, Math.Max(fromCol, goal.X) + 60);
                int minY = Math.Max(1, goal.Y - 40), maxY = Math.Min(Main.maxTilesY - 2, _row + 30);
                var view = NavSnapshot.Capture(minX, minY, maxX, maxY);
                var grid = new GridOverlay(view);
                if (!grid.Standable(goal.X, goal.Y, cols, rows)) { tried.Append($" ({goal.X},{goal.Y})站不住"); continue; }
                // 从脚在 (c,r) 站着起飞仿真一次;成了返回计划
                CruisePlan Sim(int c, int r, double left0, double top0, double vx0, out string why)
                {
                    why = "";
                    // 主线程上仿真,一次进来总共最多 WallClimbMaxMs(11-26 实测没钩点的几次 0.6~1.5 秒,画面会卡)
                    if (clock.ElapsedMilliseconds > WallClimbMaxMs) { why = "仿真超时间预算"; return null; }
                    int dx = goal.X - c;
                    // escape:往上升顶到地板/石头时往哪边贴着顶横飞找出口(11-26 撒旦平台:洞在石头块里,只能从地板东头绕上去)。两边都试
                    foreach (int dir in dx == 0 ? new[] { 1, -1 } : new[] { Math.Sign(dx) })
                    foreach (int escape in new[] { dir, -dir })
                    {
                        if (clock.ElapsedMilliseconds > WallClimbMaxMs) { why = "仿真超时间预算"; break; }
                        bool unknown = false;
                        var plan = CruiseSim.Plan(grid, profile, left0, top0, vx0, dir, goal.X * NavUnits.TilePx + NavUnits.TilePx / 2.0, ref unknown, out why, 0, targetRow: goal.Y, riseToRow: goal.Y - 2, escapeDir: escape);
                        if (plan == null) continue;
                        if (Math.Abs(plan.LandRow - goal.Y) > 2 || Math.Abs(plan.LandCol - goal.X) > 10 || BehindFloor(view, plan.LandCol, plan.LandRow, goal.Y))
                        { why = $"落({plan.LandCol},{plan.LandRow}) 补{plan.Refuels} 最高{plan.ApexRow}"; continue; }
                        return plan;
                    }
                    return null;
                }
                var here = Sim(fromCol, _row, player.position.X, CruiseTop(profile, player), player.velocity.X, out string whyHere);
                if (here != null)
                {
                    _cruise = new CruiseFlight(here, profile, idx);
                    _step = null;
                    _path = Array.Empty<NavEdge>();
                    _index = 0;
                    _phase = Phase.Cruise;
                    DiagLog.Write($"[nav2] #{_job.Id} 贴墙爬升 ({fromCol},{_row}) -> ({goal.X},{goal.Y}){(idx >= 0 ? $" 航点{idx + 1}/{_corridor.Waypoints.Count}" : "")} 高{up}行{(here.EscapeDir != 0 ? $" 顶住往{(here.EscapeDir > 0 ? "右" : "左")}找出口" : "")} 仿真补翅膀{here.Refuels}次 预计落 ({here.LandCol},{here.LandRow}) 最高脚行{here.ApexRow} 约{here.Ticks}帧 仿真{clock.ElapsedMilliseconds}ms");
                    Publish("running");
                    return true;
                }
                tried.Append($" ({goal.X},{goal.Y})原地:{whyHere}");
                // 原地钩不到墙:附近(同一片地面)找个起飞点,先走过去(到了 StartPlanning 会再进来试)。离墙近的地方钩得到
                double slack = cols * NavUnits.TilePx - profile.WidthPx;
                for (int d = 3, sims = 0; d <= WallClimbTakeoffCols && sims < WallClimbTakeoffSims; d += 3)
                    foreach (int s in new[] { Math.Sign(goal.X - fromCol) is var g && g != 0 ? g : 1, Math.Sign(goal.X - fromCol) is var g2 && g2 != 0 ? -g2 : -1 })
                    {
                        int c = fromCol + s * d;
                        for (int r = _row - 8; r <= _row + 8; r++)
                        {
                            if (!grid.Standable(c, r, cols, rows)) continue;
                            sims++;
                            var plan = Sim(c, r, c * NavUnits.TilePx + slack / 2, (r + 1) * NavUnits.TilePx - profile.HeightPx, 0, out _);
                            if (plan == null) break;
                            _takeoff = new TilePos(c, r);
                            DiagLog.Write($"[nav2] #{_job.Id} 贴墙爬升:原地钩不到墙,先走到起飞点 ({c},{r}) 再升(去 ({goal.X},{goal.Y}) 高{up}行,仿真补翅膀{plan.Refuels}次);{tried} 仿真{clock.ElapsedMilliseconds}ms");
                            return false;
                        }
                    }
            }
            DiagLog.Write($"[nav2] #{_job.Id} 不贴墙爬升 ({fromCol},{_row}){tried} 仿真{clock.ElapsedMilliseconds}ms");
            return false;
        }
        const int WallClimbTakeoffCols = 48, WallClimbTakeoffSims = 24, WallClimbMaxMs = 300;

        // 走到起飞点了,下一次规划前再试一次飞(走廊模式 StartPlanning 不会自己试)
        static bool _cruiseRetry;
        // 【能不搭就不搭】(11-09 主播:"有搭方块功能的情况下,只要出现了搭方块才能到的地方,意味着有优化空间,除非目标点没有落脚空间")。
        // 路线里只要有一条要搭方块的边(铺桥/垫跳/垫柱),开工前先试飞。巡航本身要 32 列以上,离目标近的(多半是目标没落脚处)照常搭
        const int BuildRunMin = 1;
        // 这条路径里上次在第几条边试过;隔 BuildRetryGap 条边以上才再试(一串桥每格都试会刷屏)
        static int _buildRetryIndex = -1;
        const int BuildRetryGap = 10;

        // 地表模式(按 240 列一段走):朝这一段的终点飞,终点太远就先飞 160 列。高低按起点到终点连线算。
        // 普通导航(没走廊、不是地表模式)也一样试:32~96 列这种不开走廊的距离以前根本不飞,
        // 有翅膀也在湖上铺 86 格平台、从水坑底下挖隧道(11-08 直播 #1390/#1394/#496,主播:"有翅膀为什么不飞")。
        // 落点高低不合适(目标在地下、要挖进去的)TryCruise 自己会拒
        static bool TryBeginSurfaceCruise(Player player, bool takeoff = true)
        {
            if (_corridor != null || !CanCruise(player, out var profile)) return false;
            var goal = Goal;
            int fromCol = (int)(player.Center.X / NavUnits.TilePx);
            int dist = Math.Abs(goal.X - fromCol), dir = Math.Sign(goal.X - fromCol);
            if (dist < MinCruiseCols(profile) || dir == 0) return false;
            int fromRow = _row;
            int RowAt(int col) => fromRow + (int)Math.Round((goal.Y - fromRow) * Math.Clamp((col - fromCol) / (double)(goal.X - fromCol), 0, 1));
            var targets = new List<(int Index, int X, int Y)>();
            for (int d = Math.Min(dist, MaxCruiseCols(profile)); d >= MinCruiseCols(profile); d -= CruiseMinCols)
            {
                int x = fromCol + dir * d;
                targets.Add((-1, x, RowAt(x)));
            }
            targets.Reverse();   // TryCruise 从后往前试(最远的先)
            // 走去起飞点的半路上就飞得起来了:直接飞,起飞点作废(不然落地后又走回去)。
            // 原地飞不起来(头顶是树冠、屋檐):附近换个头顶空的地方先走过去。一趟只找一次,找不到就照常规划
            return CruiseOrTakeoff(player, profile, fromCol, dir, targets, RowAt, "", takeoff);
        }

        // 【换起飞点】(11-08 测试 510→430:起点贴着生命树树冠,6 种试法全部"落(509,314)不合适",铺了 72 格桥)。
        // 左右 TakeoffSearchCols 列内、脚这一行上下 3 行里找:脚下有地、身体那几格空、没水,头顶 TakeoffClearRows 行全空;
        // 再用同一个 CruiseSim 从那里起飞仿真一次,落点合适才算。近的先、朝目标那边先
        // 32 列:510→430 那棵生命树,树干东边起飞往西被树干和横枝挡死,能飞的地方在横枝西边 26 列外
        const int TakeoffSearchCols = 32, TakeoffClearRows = 10;
        static TilePos? _takeoff;
        static bool _takeoffTried;

        static bool FindTakeoff(Player player, NavProfile profile, int fromCol, int dir, List<(int Index, int X, int Y)> targets, Func<int, int> refRow, out TilePos at)
        {
            at = default;
            if (targets.Count == 0) return false;
            var (_, tx, ty) = targets[^1];
            int minX = Math.Max(1, Math.Min(fromCol - TakeoffSearchCols, tx) - 8), maxX = Math.Min(Main.maxTilesX - 2, Math.Max(fromCol + TakeoffSearchCols, tx) + 8);
            int minY = Math.Max(1, Math.Min(_row, ty) - CruiseSkyRows), maxY = Math.Min(Main.maxTilesY - 2, Math.Max(_row, ty) + CruiseDropRows);
            var grid = new GridOverlay(NavSnapshot.Capture(minX, minY, maxX, maxY));
            int w = player.width, h = player.height, sims = 0;
            string first = "";
            for (int k = 2; k <= TakeoffSearchCols; k++)
                foreach (int s in new[] { dir, -dir })
                {
                    int c = fromCol + s * k;
                    for (int r = _row - 3; r <= _row + 3; r++)
                    {
                        double px = c * NavUnits.TilePx + NavUnits.TilePx / 2.0 - w / 2.0, py = (r + 1) * NavUnits.TilePx - h;
                        if (!TakeoffSpot(px, py, w, h, r)) continue;
                        // 规划器也得认这里站得进去:TakeoffSpot 只看实心块,家具、平台柱这些身体进不去的格它看不见。
                        // 11-09/11-10 直播出生点 (3202,317):挑中屋里家具格 (3228,314),规划 12 秒超时 ×3,整趟 failed
                        if (!grid.Standable(c, r, profile.BodyCols, profile.BodyRows) && !grid.Standable(c - profile.BodyCols + 1, r, profile.BodyCols, profile.BodyRows)) continue;
                        // 贴着水的不要:规划器不让在离水不足的地方落脚,这个起飞点永远走不到,每次把 12 秒预算搜完
                        // (11-09 测试存档地表水塘中间一根石柱 (1920,311),连续三次 BudgetExceeded)
                        if (!_job.IgnoreWater && NavSnapshot.WaterNearBox(px, py, w, h)) continue;
                        bool unknown = false;
                        sims++;
                        // 骑蜂(11-17):原地骑不上(头顶有东西)也找附近的起飞点,同一套仿真看起飞后落点合不合适
                        var hp = HoverCruiseProfile(profile, player);
                        var plan = hp != null
                            ? BeeCruiseSim.Plan(grid, hp, px, py, dir, tx * NavUnits.TilePx + NavUnits.TilePx / 2.0, ref unknown, out string why, needTakeoff: true)
                            : PillionOnly(profile)
                            ? CruiseSim.Plan(grid, NavSnapshot.PillionProfile(profile, Main.LocalPlayer), px, py + profile.HeightPx - NavSnapshot.PillionProfile(profile, Main.LocalPlayer).HeightPx, 0, dir, tx * NavUnits.TilePx + NavUnits.TilePx / 2.0, ref unknown, out why, 0, targetRow: ty)
                            : CruiseSim.Plan(grid, profile, px, py, 0, dir, tx * NavUnits.TilePx + NavUnits.TilePx / 2.0, ref unknown, out why, 0, targetRow: ty);
                        if (plan == null || dir * (plan.LandCol - c) < CruiseMinCols * 2 / 3 || Math.Abs(plan.LandRow - refRow(plan.LandCol)) > CruiseRowSlack
                            || BehindFloor(grid, plan.LandCol, plan.LandRow, refRow(plan.LandCol)))
                        {
                            if (first.Length == 0) first = $";第一个 ({c},{r}):" + (plan == null ? why : $"落({plan.LandCol},{plan.LandRow})不合适");
                            continue;
                        }
                        at = new TilePos(c, r);
                        return true;
                    }
                }
            DiagLog.Write($"[nav2] #{_job.Id} 原地飞不起来,附近 {TakeoffSearchCols} 列也没找到能起飞的地方(仿真 {sims} 次{first})");
            return false;
        }

        // 身体那几格空、没液体,脚下那行有实心或平台,头顶 TakeoffClearRows 行全空
        static bool TakeoffSpot(double px, double py, int w, int h, int footRow)
        {
            int c0 = (int)Math.Floor(px / NavUnits.TilePx), c1 = (int)Math.Floor((px + w - 1) / NavUnits.TilePx);
            int r0 = (int)Math.Floor(py / NavUnits.TilePx);
            if (c0 < 1 || c1 >= Main.maxTilesX - 1 || r0 - TakeoffClearRows < 1 || footRow + 1 >= Main.maxTilesY - 1) return false;
            bool footing = false;
            for (int x = c0; x <= c1; x++)
            {
                for (int y = r0 - TakeoffClearRows; y <= footRow; y++)
                {
                    var t = Main.tile[x, y];
                    if (t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) return false;
                    if (y >= r0 && t.LiquidAmount > 0) return false;
                }
                var f = Main.tile[x, footRow + 1];
                if (f.HasTile && !f.IsActuated && (Main.tileSolid[f.TileType] || Main.tileSolidTop[f.TileType])) footing = true;
            }
            return footing;
        }

        // 【落点在航点那层地板下面】(11-26 直播档撒旦平台:从 (3409,313) 往航点 (3568,209) 巡航,仿真落在 (3524,227),
        // 高低只差 18 行(<24 算合适),可那是行人地板(220 行,整排蓝图保护)底下的洞穴。落下以后"离终点够近,跳过航点直接去",
        // 在洞里局部规划越走越深,困在座子底下)。落点比参考航点低时,落点那一列从航点往下到落点之间有实心块(平台不算)就不要
        static bool BehindFloor(GridView view, int landCol, int landRow, int refRowY)
        {
            if (landRow <= refRowY + 1) return false;
            for (int r = refRowY + 1; r < landRow; r++)
                if (view.Contains(landCol, r) && view[landCol, r].Has(NavCellFlags.Solid)) return true;
            return false;
        }
        static bool BehindFloor(GridOverlay grid, int landCol, int landRow, int refRowY)
        {
            if (landRow <= refRowY + 1) return false;
            for (int r = refRowY + 1; r < landRow; r++)
                if (grid[landCol, r].Has(NavCellFlags.Solid)) return true;
            return false;
        }

        static bool TryCruise(Player player, NavProfile profile, int fromCol, int dir, List<(int Index, int X, int Y)> targets,
            Func<int, int> refRow, string ofCount)
        {
            if (dir == 0 || targets.Count == 0) return false;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var tried = new System.Text.StringBuilder();
            int sprintTries = 0;
            // 钩跑走后台(11-22):有算好的就直接认领,在算就先走着,都不截地图窗口(截一次 50~70ms,主线程)
            if (SprintOnly(profile) && AdoptSprint(profile, fromCol, dir, refRow, ofCount, tried) is bool adopted)
            {
                if (adopted || _sprintPending) return adopted;
            }
            for (int k = targets.Count - 1; k >= 0; k--)
            {
                var (j, tx, ty) = targets[k];
                if (Math.Abs(tx - fromCol) < MinCruiseCols(profile)) break;
                // 钩跑只开一个后台规划(朝最远的那个航点),别的航点不再截图
                if (SprintOnly(profile) && _sprintTask != null) break;
                int minX = Math.Min(fromCol, tx) - 8, maxX = Math.Max(fromCol, tx) + 8;
                int minY = Math.Min(_row, ty) - CruiseSkyRows, maxY = Math.Max(_row, ty) + CruiseDropRows;
                minX = Math.Max(1, minX); minY = Math.Max(1, minY);
                maxX = Math.Min(Main.maxTilesX - 2, maxX); maxY = Math.Min(Main.maxTilesY - 2, maxY);
                var view = NavSnapshot.Capture(minX, minY, maxX, maxY);
                string name = j >= 0 ? $"航点{j + 1}" : $"({tx},{ty})";
                var hp = HoverCruiseProfile(profile, player);
                if (hp != null)
                {
                    // 骑蜂巡航(11-16):一段最多 BeeCruiseSim.MaxFlyTicks 帧,远的航点仿真报 tired,接着试近一点的。
                    // 扫帚类(11-20)同一套仿真,不累;飞不了的(洞里、落点不合适)有翅膀再试翅膀
                    string hl = hp.BeeTireless ? "骑" + NavSnapshot.BroomName(hp.BeeMount) : "骑蜂";
                    bool alsoWings = profile.HasWings || PillionOnly(profile);
                    bool bunk = false;
                    var bp = BeeCruiseSim.Plan(new GridOverlay(view), hp, player.position.X, player.position.Y, dir, tx * NavUnits.TilePx + NavUnits.TilePx / 2.0, ref bunk, out string bwhy, needTakeoff: !(_corridor is { } bcr && j == bcr.Waypoints.Count - 1));
                    if (bp == null) { tried.Append($" {hl}{name}:{bwhy}"); if (!alsoWings) continue; }
                    else if (dir * (bp.LandCol - fromCol) < CruiseMinCols * 2 / 3 || Math.Abs(bp.LandRow - refRow(bp.LandCol)) > CruiseRowSlack || BehindFloor(view, bp.LandCol, bp.LandRow, refRow(bp.LandCol)))
                    { tried.Append($" {hl}{name}:落({bp.LandCol},{bp.LandRow})不合适"); if (!alsoWings) continue; }
                    else
                    {
                        _beeCruise = new BeeCruiseFlight(bp, hp, j);
                        _step = null;
                        _path = Array.Empty<NavEdge>();
                        _index = 0;
                        _phase = Phase.Cruise;
                        DiagLog.Write($"[nav2] #{_job.Id} {hl}巡航 ({fromCol},{_row}) -> {name}{(j >= 0 ? ofCount : "")} ({tx},{ty}) 预计落 ({bp.LandCol},{bp.LandRow}) 最高脚行{bp.ApexRow} 约{bp.Ticks}帧 横速最快{bp.MaxSpeed:0.0} 仿真{clock.ElapsedMilliseconds}ms");
                        Publish("running");
                        return true;
                    }
                }
                // 钩跑(11-22):没翅膀/坐骑、有钩爪和二段跳。仿真整段"跳→甩钩→松钩→二段跳",比走路快 MinGain 倍以上才用
                if (SprintOnly(profile))
                {
                    if (_sprintOffJob == _job.Id) { tried.Append($" 钩跑:这一趟冲过头 {_sprintOvershoots} 次,不钩了"); break; }
                    if (SprintBanned(fromCol)) { tried.Append($" 钩跑:离上次失败点 ({_sprintBanCol}) 不到 {SprintBanCols} 列"); break; }
                    if (SprintTooNear(fromCol, tx, ty)) { tried.Append($" 钩跑{name}:不到{SprintNearCols}列,直接走"); continue; }
                    if (++sprintTries > 3) break;   // 最多试 3 个航点:每个整段仿真约 50~150ms,长测里一次试了一圈卡了 0.5 秒
                    // 同一个地方(6 列内)刚试过且失败,90 帧内不再试(不管从哪个入口进来:走廊每段开头、走路途中、施工前)
                    if (sprintTries == 1 && Main.GameUpdateCount - _sprintFailTick < 90 && Math.Abs(fromCol - _sprintFailCol) < 6) { tried.Append(" 钩跑:这里刚试过"); break; }
                    if (TryBeginHookSprint(player, profile, fromCol, dir, j, tx, ty, name, ofCount, view, refRow, tried, clock)) return true;
                    continue;
                }
                foreach (var (rise, cp) in CruiseTries(profile, player))
                {
                    bool unknown = false;
                    var plan = CruiseSim.Plan(new GridOverlay(view), cp, player.position.X, CruiseTop(cp, player), player.velocity.X,
                        dir, tx * NavUnits.TilePx + NavUnits.TilePx / 2.0, ref unknown, out string why, rise, targetRow: ty);
                    if (plan == null) { tried.Append($" {name}/直升{rise}:{why}"); continue; }
                    if (dir * (plan.LandCol - fromCol) < CruiseMinCols * 2 / 3 || Math.Abs(plan.LandRow - refRow(plan.LandCol)) > CruiseRowSlack)
                    { tried.Append($" {name}/直升{rise}:落({plan.LandCol},{plan.LandRow})不合适"); continue; }
                    if (BehindFloor(view, plan.LandCol, plan.LandRow, refRow(plan.LandCol)))
                    { tried.Append($" {name}/直升{rise}:落({plan.LandCol},{plan.LandRow})在航点那层地板下面"); continue; }
                    _cruise = new CruiseFlight(plan, cp, j);
                    _step = null;
                    _path = Array.Empty<NavEdge>();
                    _index = 0;
                    _phase = Phase.Cruise;
                    DiagLog.Write($"[nav2] #{_job.Id} 巡航{(cp.Pillion ? (cp.CanHover ? "(羽翼史莱姆 悬停)" : "(羽翼史莱姆)") : "")} ({fromCol},{_row}) -> {name}{(j >= 0 ? ofCount : "")} ({tx},{ty}) 直升{rise} 补翅膀{plan.Refuels} 预计落 ({plan.LandCol},{plan.LandRow}) 最高脚行{plan.ApexRow} 约{plan.Ticks}帧 横速最快{plan.MaxSpeed:0.0} 仿真{clock.ElapsedMilliseconds}ms");
                    Publish("running");
                    return true;
                }
            }
            if (tried.Length > 0) DiagLog.Write($"[nav2] #{_job.Id} 不巡航 ({fromCol},{_row}){tried} 仿真{clock.ElapsedMilliseconds}ms");
            return false;
        }

        // 骑蜂巡航中(11-16):同 TickCruise。失败时人可能还骑着在空中,TickWait 会按下降落再下坐骑
        static bool TickBeeCruise(Player player)
        {
            AxisLock.Take(Owner, Axes, () => IsActive);
            int st = _beeCruise.Tick(player);
            if (st == 0 && LavaGuard.Apply(player, "骑蜂巡航", _beeCruise.Plan.LandRow)) { DiagLog.Write($"[nav2] #{_job.Id} 骑蜂巡航中下面是岩浆,作废这段"); st = -1; }
            if (st == 0) { Publish("running"); return true; }
            var run = _corridor;
            var bc = _beeCruise;
            _beeCruise = null;
            AxisLock.Release(Owner);
            int landCol = (int)(player.Center.X / NavUnits.TilePx);
            if (st < 0)
            {
                DiagLog.Write($"[nav2] #{_job.Id} {bc.Label}巡航失败 {bc.Why},这一趟不再巡航");
                if (run != null) run.NoCruise = true;
                else _cruiseFailed = true;
            }
            else
            {
                DiagLog.Write($"[nav2] #{_job.Id} {bc.Label}巡航落地 ({landCol},{_row}) 预计 ({bc.Plan.LandCol},{bc.Plan.LandRow}) 差 {landCol - bc.Plan.LandCol} 列 {_row - bc.Plan.LandRow} 行 飞{bc.FlyTicks}帧(预计{bc.Plan.Ticks})");
                if (run != null && bc.TargetIndex >= 0)
                {
                    int next = SkipPassedWaypoints(run, bc.TargetIndex, bc.Plan.Dir, landCol, _row);
                    run.Index = Math.Max(run.Index, next);
                    SkipToFinalIfNear(run, landCol, _row);
                }
            }
            _corridorLegNeeded = true;
            BlockedMoves.Clear(); ReblockFailedMoves();
            _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue; _poseWait = 0; _waited = 0;
            _bkCause = "巡航后";
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        // 巡航中:移动键全归这里。半空没法让给别人,锁拿不到也照飞
        static bool TickCruise(Player player)
        {
            AxisLock.Take(Owner, Axes, () => IsActive);
            int st = _cruise.Tick(player);
            if (st == 0 && LavaGuard.Apply(player, "巡航", _cruise.Plan.LandRow)) { DiagLog.Write($"[nav2] #{_job.Id} 巡航中下面是岩浆,作废这段巡航"); st = -1; }
            if (st == 0) { Publish("running"); return true; }
            var run = _corridor;
            var cruise = _cruise;
            _cruise = null;
            AxisLock.Release(Owner);
            // 巡航里打出去补翅膀的钩头:飞着的、挂上的都收回。落地比钩头先到时,钩头挂上会把人拽回半空(11-07 测试存档 4701 列)
            if (cruise.Hooking || cruise.FiredHook || player.grappling[0] >= 0) KillOwnHooks(player, "巡航结束");
            int landCol = (int)(player.Center.X / NavUnits.TilePx);
            if (st < 0)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 巡航失败 {cruise.Why},这一趟不再巡航");
                if (run != null) run.NoCruise = true;
                else _cruiseFailed = true;
            }
            else
            {
                DiagLog.Write($"[nav2] #{_job.Id} 巡航落地 ({landCol},{_row}) 预计 ({cruise.Plan.LandCol},{cruise.Plan.LandRow}) 差 {landCol - cruise.Plan.LandCol} 列 {_row - cruise.Plan.LandRow} 行 空中补翅膀{cruise.Refuels}次(仿真{cruise.Plan.Refuels}){(cruise.HoverLog.Length > 0 ? " 悬停" + cruise.HoverLog : "")}");
                // 落地点之后的第一个航点接着走(落得早就还是目标航点)
                if (run != null && cruise.TargetIndex >= 0)
                {
                    int next = SkipPassedWaypoints(run, cruise.TargetIndex, cruise.Plan.Dir, landCol, _row);
                    run.Index = Math.Max(run.Index, next);
                    SkipToFinalIfNear(run, landCol, _row);
                }
            }
            _corridorLegNeeded = true;
            BlockedMoves.Clear(); ReblockFailedMoves();
            _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue; _poseWait = 0; _waited = 0;
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        // 起终点之间横着有一片 ≥FloatMinCols 列连续的水面(水面上一格是空的),人有史莱姆鞍、这趟没失败过、不是下水模式
        const int FloatMinCols = 8;
        static bool FloatWorth(Player p, TilePos a, TilePos b)
        {
            if (p == null || _noFloat || !NavSnapshot.UseSlime || _job == null || _job.IgnoreWater || !SlimeFloat.HasSaddle(p)) return false;
            int x0 = Math.Min(a.X, b.X), x1 = Math.Max(a.X, b.X);
            int y0 = Math.Min(a.Y, b.Y) - 6, y1 = Math.Max(a.Y, b.Y) + 12;
            int run = 0;
            for (int x = x0; x <= x1; x++)
            {
                bool surface = false;
                for (int y = y0; y <= y1 && !surface; y++)
                {
                    if (!Predicates.InBounds(x, y) || !Predicates.InBounds(x, y - 1)) continue;
                    var t = Main.tile[x, y]; var up = Main.tile[x, y - 1];
                    surface = t.LiquidAmount > 128 && t.LiquidType == Terraria.ID.LiquidID.Water && !(t.HasTile && Main.tileSolid[t.TileType])
                        && up.LiquidAmount < 128 && !(up.HasTile && Main.tileSolid[up.TileType]);
                }
                run = surface ? run + 1 : 0;
                if (run >= FloatMinCols) return true;
            }
            return false;
        }

        // 从人那一列沿水面往目标方向(找不到再往反方向)找第一个能站的岸:水面那一行上下 6 行内,脚下实心/平台、身子 3 格没水没实心
        static bool FloatToShore(Player p)
        {
            if (_noFloat || !NavSnapshot.UseSlime || _job == null || _job.IgnoreWater || !SlimeFloat.HasSaddle(p)) return false;
            int px = (int)(p.Center.X / 16f), py = NavSnapshot.FeetRowOf(p);
            // 浅水坑里站得住就照常规划:水没过身子 2 格以上、或者人没站稳(漂着/在往下沉)才浮
            int deep = 0;
            for (int y = py - 2; y <= py; y++) if (Predicates.InBounds(px, y) && Main.tile[px, y].LiquidAmount > 64) deep++;
            if (deep < 2 && p.velocity.Y == 0f) return false;
            // 水面那一行:从人往上找到第一格没水的
            int surf = py;
            while (surf > 2 && Predicates.InBounds(px, surf) && Main.tile[px, surf].LiquidAmount > 0) surf--;
            int goalDir = Math.Sign(_requested.X - px);   // 按这一趟的最终目标,不按走廊当前那一小段
            foreach (int dir in goalDir == 0 ? new[] { 1, -1 } : new[] { goalDir, -goalDir })
            {
                for (int d = 1; d <= 300; d++)
                {
                    int x = px + dir * d;
                    if (!Predicates.InBounds(x, surf)) break;
                    // 碰到挡着水面的高墙(水面上下都实心)就不往这边找了
                    bool wall = true;
                    for (int y = surf - 6; y <= surf && wall; y++) if (!(Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileSolid[Main.tile[x, y].TileType])) wall = false;
                    if (wall) break;
                    for (int y = surf - 6; y <= surf + 3; y++)
                    {
                        if (!Predicates.InBounds(x, y + 1) || !Predicates.InBounds(x + 1, y - 2)) continue;
                        bool body = true;
                        for (int bx = x; bx <= x + 1 && body; bx++)
                            for (int by = y - 2; by <= y && body; by++)
                            {
                                var t = Main.tile[bx, by];
                                if (t.LiquidAmount > 0 || t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) body = false;
                            }
                        if (!body) continue;
                        var f0 = Main.tile[x, y + 1];
                        if (!(f0.HasTile && (Main.tileSolid[f0.TileType] || Main.tileSolidTop[f0.TileType])) || f0.LiquidAmount > 0) continue;
                        var land = new TilePos(x, y);
                        DiagLog.Write($"[nav2] #{_job.Id} 人在水里 ({px},{py}),水面 {surf} 行:骑史莱姆浮到岸 ({x},{y}),不垫柱不搭桥");
                        BeginFloat(p, land);
                        return true;
                    }
                }
            }
            return false;
        }

        static void BeginFloat(Player player, TilePos land)
        {
            _float = new SlimeFloat(player, land);
            _step = null;
            _path = Array.Empty<NavEdge>();
            _index = 0;
            _phase = Phase.Float;
            Publish("running");
        }

        // 骑史莱姆过水。移动键全归这里;手留给打怪
        static bool TickFloat(Player player)
        {
            if (!AxisLock.Take(Owner, Axes, () => IsActive)) { Publish("paused"); return false; }
            int st = _float.Tick(player);
            if (st == 0) { Publish("running"); return true; }
            var fl = _float;
            _float = null;
            AxisLock.Release(Owner);
            var run = _corridor;
            // 不在走廊里(人泡在水里自己浮到岸,FloatToShore):到了就从岸上重新规划
            if (st > 0 && (run == null || run.FloatHere == null))
            {
                _phase = Phase.WaitGround;
                _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue; _poseWait = 0; _waited = 0;
                if (run != null) _corridorLegNeeded = true;
                Publish("waiting");
                return true;
            }
            if (st < 0 || run == null)
            {
                // 过不去:这一趟不再用史莱姆,从脚下重算走廊(水面不能走,老办法绕/搭)
                _noFloat = true;
                DiagLog.Write($"[nav2] #{_job.Id} 史莱姆过水失败({fl.Why}),这一趟不用史莱姆,从 ({_col},{_row}) 重算走廊");
                DropCorridor("史莱姆过水失败");
                _corridorLegNeeded = _job.Corridor && CorridorAuto;
                _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue; _poseWait = 0; _waited = 0;
                _phase = Phase.WaitGround;
                Publish("waiting");
                return true;
            }
            // 到了对岸:下一个航点就是上岸点。它要是又是一段过水的起点(两片湖中间一小块地),接着浮;否则跳到它后面
            run.Index = Math.Min(run.Index + 1, run.Waypoints.Count - 1);
            if (run.FloatHere is { } nextLand)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 上岸点就是下一段过水的起点,接着浮");
                BeginFloat(player, nextLand);
                return true;
            }
            if (!run.OnFinal) run.Index++;
            SkipToFinalIfNear(run, _col, _row);
            _takeoffTried = false;
            _corridorLegNeeded = true;
            BlockedMoves.Clear(); ReblockFailedMoves();
            _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue; _poseWait = 0; _waited = 0;
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        // 到了一段滑绳的起点(或者开工时人就挂在绳上):开始滑
        static void BeginRide(Player player, RopeRun ride)
        {
            // 骑着坐骑抓不了绳(原版 FindPulley 要 !mount.Active)。局部规划的抓绳边有 ChilletDismountFor,走廊的滑绳段以前没有:
            // 11-24 晚家门口井口鱼 23/23、克 9/9 grab_failed,11-25 实测落绳每帧 mount=True。先下来,这一段到下个航点前不再骑
            if (global::AiTerra.Chillet.Riding(player))
            {
                global::AiTerra.Chillet.Dismount(player, "寻路", $"#{_job?.Id} 走廊滑绳 {ride.Col} 列");
                if (ChilletOurs) global::AiTerra.ChilletRide.Owner = "";
                _chilletOff = true; ChilletOffEdge++;
            }
            _ride = new RopeRide(ride, player);
            _step = null;
            _path = Array.Empty<NavEdge>();
            _index = 0;
            _phase = Phase.Ride;
            Publish("running");
        }

        static void TakeRequests()
        {
            if (Interlocked.Exchange(ref _cancelWanted, 0) != 0 && _phase != Phase.Idle)
                Finish("cancelled", "requested");

            var go = Interlocked.Exchange(ref _pendingGo, null);
            if (go == null) return;
            if (_phase != Phase.Idle) Finish("cancelled", "superseded", $"被 {go.Id} 取代");


            _job = go;
            _path = Array.Empty<NavEdge>();
            _index = 0;
            DropPre(); BacktrackReset();
            ResetFailedMoves();
            _spikeStartAt = (-1, -1);
            _spikeStarts = 0;
            _replans = 0;
            _nearest = int.MaxValue;
            _waited = 0;
            _sinkRow = int.MinValue; _sinkNoted = false;
            _poseWait = 0;
            _plateDigs = 0;
            _plateDigsTotal = 0;
            _plateDigAt = (-1, -1);
            _crackedDigs = 0;
            _partial = false;
            _partialLegs = 0; _samePartialEnd = 0;
            _windowRetries = 0;
            _waterSafeReached = false;
            _rejectedByLiveWater = false;
            _requested=go.Goal.Requested;
            _surfaceLegNeeded=go.Surface;
            _corridor = null;
            _ride = null;
            _float = null; _noFloat = false;
            // 巡航失败只管这一趟。以前从不清,地表巡航失败一次之后整局都不再飞
            _cruiseFailed = false;
            _slimeTried = false; _slimeMounted = false;
            _savedPath = null;
            _takeoff = null; _takeoffTried = false; _cruiseRetry = false; _buildRetryIndex = -1;
            _corridorLegNeeded = go.Corridor && CorridorAuto && !go.Surface;
            _forceCorridor = false;
            _pause = null;
            _phase = Phase.WaitGround;
            DropLead();
            _air = null; _airTarget = null; _airDone = false; _airLaunchTried = false; _airNote = null;
            _ropeTarget = null;
            _ropePending = null;
            _flexSpot = null;
            DugCells = 0;
            DiagLog.Write($"[nav2] #{go.Id} 开工 goal=({Goal.X},{Goal.Y}) {go.Goal.GetType().Name}{(go.NearRow ? " 按附近行" : "")}"
                + (go.NoDig ? " 不挖不放" : go.NoMine ? " 不挖" : "") + (go.NoPlace ? " 不放" : "")
                + (go.Guard != null ? $" 地下狩猎:最多挖 {go.DigCap} 格,禁挖区 {go.Guard.Summary}" : ""));
            if (TryRopeTarget(Main.LocalPlayer)) return;
            if (!DetectAir()) return;
            Publish("waiting");
        }

        // ---- 空中目标经过即到(11-11,见 AirPass)----
        // _airTarget:这一趟的原目标悬在半空。_job.Goal 换成了附近的起飞点,到了起飞点飞过去;路上身子擦过它也算到
        static TilePos? _airTarget;
        static bool _airDone, _airLaunchTried;
        static AirFlight _air;
        // 空中目标飞不到、改去下面最近能站的格:到了 detail 里带上这句
        static string _airNote;
        const int AirFallbackRows = 40, AirFallbackCols = 16;

        // 人离这一趟的最终目标(不是走廊航点)横竖都不超过 CloseCols/CloseRows,而且站在地上
        const int CloseCols = 2, CloseRows = 2;
        static bool CloseEnough(out string note)
        {
            note = null;
            var p = Main.LocalPlayer;
            if (p == null || p.dead || _job == null) return false;
            if (p.velocity.Y != 0f || p.pulley || p.grappling[0] >= 0) return false;
            int cx = (int)(p.Center.X / 16f), feet = NavSnapshot.FeetRowOf(p);
            // 11-25 鱼 二.2:目标 (3200,800),人已经站在 (3201,800),还报 budget(走廊没到最后一段 / 精确站位都不认)。
            // 离最终要去的那格(不是走廊中间的航点)1 列 1 行以内、站稳了:不管什么目标都算到了
            var fin = _requested;
            if (Math.Abs(fin.X - cx) <= 1 && Math.Abs(fin.Y - feet) <= 1)
            {
                note = $"人在 ({cx},{feet}),已经在目标 ({fin.X},{fin.Y}) 旁边 1 格内";
                return true;
            }
            if (_corridor is { OnFinal: false }) return false;
            bool loose = _job.NearRow || _flexSpot != null || _job.Goal is NearestStand or ReachTile || _job.Surface;
            if (!loose) return false;
            var g = _job.Destination ?? _requested;
            int dx = Math.Abs(g.X - cx), dy = Math.Abs(g.Y - feet);
            if (dx > CloseCols || dy > CloseRows) return false;
            // 隔着墙的两格不算(挖矿目标本身是实心格,不看这条)
            if (_job.Goal is not ReachTile && !Terraria.Collision.CanHitLine(p.position, p.width, p.height, new Microsoft.Xna.Framework.Vector2(g.X * 16f + 2f, g.Y * 16f + 2f), 12, 12)) return false;
            note =$"人在 ({cx},{feet}),离目标 ({g.X},{g.Y}) 差 {dx} 列 {dy} 行,最后一步算不出来就停这里";
            return true;
        }

        // 只认"去附近"的目标:tb_nav 默认的按附近行、捡东西的 NearestStand、地表模式。
        // 精确站位(StandAt 不按附近行)是施工那些模块要站在半空搭东西,照旧
        // 返回 false = 这一趟已经结束(空中目标飞不到,直接报失败)
        static bool DetectAir()
        {
            var p = Main.LocalPlayer;
            if (p == null) return true;
            var t = _requested;
            bool eligible = _job.Surface || _job.Goal is NearestStand { Radius: <= 5 } || _job.Goal is StandAt && _job.NearRow;
            if (!eligible || !AirPass.IsAir(t)) return true;
            var profile = NavSnapshot.ProfileOf(p);
            _airTarget = t;
            if (AirPass.Passed(p, t)) return true;   // 已经擦着了,UpdateInner 下一帧就报到
            if (_job.Surface) { DiagLog.Write($"[nav2] #{_job.Id} 目标 ({t.X},{t.Y}) 在空中:先走到那一列地面,到了飞过去"); return true; }
            if (AirPass.FindLaunch(t, profile, !_job.IgnoreWater, out var launch, out string why))
            {
                _airLaunchTried = true;
                _job = _job with { Goal = new StandAt(launch), NearRow = false };
                DiagLog.Write($"[nav2] #{_job.Id} 目标 ({t.X},{t.Y}) 在空中:不搭台子,先去起飞点 ({launch.X},{launch.Y})(升 {launch.Y - t.Y} 行),到了飞过去,经过就算到");
            }
            else
            {
                // 飞不到也不搭高台上去(主播:"不要搭建一个超大平台到达目标点")。
                // 【改去最近能站的地方】(11-23 大师档 鱼:tb_nav 到雪原(3300,795)、祭坛(3633,655)多次 air_unreachable,只能自己换点):
                // 目标下面/旁边找最近能站的格,走到那儿报到,detail 写清楚差多少;找不到才照旧失败
                _airDone = true;
                var near = NavSnapshot.Capture(Math.Max(0, t.X - AirFallbackCols - 2), Math.Max(0, t.Y - 8), Math.Min(Main.maxTilesX - 1, t.X + AirFallbackCols + 2), Math.Min(Main.maxTilesY - 1, t.Y + AirFallbackRows + 4));
                if (RoutePlanner.NearestStandSpot(new GridOverlay(near), t, profile, AirFallbackRows, AirFallbackCols) is { } spot)
                {
                    _airNote = $"目标 ({t.X},{t.Y}) 在空中够不着({why}),改停在最近能站的 ({spot.X},{spot.Y})";
                    _job = _job with { Goal = new StandAt(spot), NearRow = true };
                    _requested = spot;
                    DiagLog.Write($"[nav2] #{_job.Id} {_airNote}");
                    return true;
                }
                Finish("failed", "air_unreachable", $"目标 ({t.X},{t.Y}) 在空中,{why},下面 {AirFallbackRows} 行、左右 {AirFallbackCols} 列也没有能站的地方。不搭台子上去,换个低一点/旁边有落脚处的点");
                return false;
            }
            return true;
        }

        // 到了(Finish arrived 之前):目标在空中还没经过,就从这里飞过去。
        // 这里飞不过去就(一趟一次)换个起飞点走过去再飞。接上了返回 true
        static bool BeginAirFlight(Player p)
        {
            if (_airTarget is not { } t || _airDone || p == null) return false;
            if (AirPass.Passed(p, t)) { _airDone = true; return false; }
            var profile = NavSnapshot.ProfileOf(p);
            int rise = _row - t.Y;
            if (p.velocity.Y == 0f && rise <= AirPass.MaxRiseRows(profile) && AirPass.LineClear(p.position.X, p.position.Y, p.width, p.height, t))
            {
                _air = new AirFlight(t);
                _step = null; _path = Array.Empty<NavEdge>(); _index = 0;
                _phase = Phase.AirPass;
                DiagLog.Write($"[nav2] #{_job.Id} 起飞 ({_col},{_row}) 飞向空中目标 ({t.X},{t.Y}) 升 {rise} 行(最多 {AirPass.MaxRiseRows(profile)})");
                Publish("running");
                return true;
            }
            if (_airLaunchTried) return false;
            _airLaunchTried = true;
            if (!AirPass.FindLaunch(t, profile, !_job.IgnoreWater, out var launch, out string why))
            {
                DiagLog.Write($"[nav2] #{_job.Id} 到了 ({_col},{_row}),空中目标 ({t.X},{t.Y}) 飞不过去:{why}");
                return false;
            }
            if (launch.Y == _row && Math.Abs(launch.X - _col) <= 1) return false;
            if (_corridor != null) { _corridor = null; _corridorLegNeeded = false; }
            _job = _job with { Goal = new StandAt(launch), NearRow = false, Surface = false };
            DiagLog.Write($"[nav2] #{_job.Id} 到了 ({_col},{_row}) 但飞不到空中目标 ({t.X},{t.Y}),先去起飞点 ({launch.X},{launch.Y})");
            _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue; _poseWait = 0; _waited = 0;
            _path = Array.Empty<NavEdge>(); _index = 0; _step = null;
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        static bool TickAirPass(Player player)
        {
            AxisLock.Take(Owner, Axes, () => IsActive);
            int st = _air.Tick(player);
            if (st == 0) { Publish("running"); return true; }
            var air = _air;
            _air = null;
            _airDone = true;
            AxisLock.Release(Owner);
            if (st > 0) Finish("arrived", "", $"飞过空中目标 ({_airTarget?.X},{_airTarget?.Y}) 用了 {air.Ticks} 帧,松手落下");
            else Finish("failed", "air_unreachable", air.Why);
            return true;
        }

        // ---- 边走边算(11-11,见 RoutePlanner.QuickLead)----
        // 规划 LeadWaitTicks 帧(0.1 秒)还没出来:小搜索出开头几步先走,整条路从那几步的终点接着算。
        // 走完那几步整条路还没出来就站着等(和以前一样),出来了接着走
        const int LeadWaitTicks = 6;
        sealed record LeadInput(GridView View, NavProfile Profile, AnchorPose Start, NavGoal Target, ResourceVector Stock,
            bool IgnoreWater, bool NoDig, bool NoMine, IReadOnlySet<(EdgeKind, TilePos, TilePos)> Blocked);
        static LeadInput _leadIn;
        static Task<(IReadOnlyList<NavEdge> Path, bool Complete, string Note)> _leadTask;
        static bool _leadTried;
        // 正在走的这几步是先走的,后台在从它的终点算整条路(_planTask)
        static bool _leadRunning;

        static void DropLead()
        {
            _leadIn = null; _leadTask = null; _leadTried = false; _leadRunning = false;
        }

        // 发令那一刻就和整条规划一起开跑(另一个线程),LeadWaitTicks 帧内整条路出来了就不用它
        static void StartLead()
        {
            if (_leadIn == null || _takeoff != null || _startPatch != null) return;
            // 地下狩猎不先走:先走的那几步只走现成的路,常常朝绕远的方向走一段,整条(挖过去的)路出来又得走回来
            if (_job?.Guard != null) return;
            var inp = _leadIn;
            var token = _cancel.Token;
            _leadTask = Task.Run(() => RoutePlanner.QuickLead(inp.View, inp.Profile, inp.Start, inp.Target, inp.IgnoreWater, inp.Blocked, token));
        }

        static void TickLead(Player player)
        {
            if (_leadTried || _leadTask == null) return;
            uint waited = Main.GameUpdateCount - _planStarted;
            if (waited < LeadWaitTicks || !_leadTask.IsCompleted) return;
            _leadTried = true;
            var lead = _leadTask.IsCompletedSuccessfully ? _leadTask.Result : default;
            string err = _leadTask.IsFaulted ? " 出错:" + _leadTask.Exception?.GetBaseException().GetType().Name + " " + _leadTask.Exception?.GetBaseException().Message
                + " @ " + _leadTask.Exception?.GetBaseException().StackTrace?.Split('\n')[0]?.Trim() : "";
            _leadTask = null;
            if (lead.Path == null || lead.Path.Count == 0)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 规划 {waited} 帧还没出来,先走几步也没找到(只走现成的路 {lead.Note}{err}),接着等");
                return;
            }
            var input = _leadIn;
            var body = NavSnapshot.BodyOf(player);
            if (!AtStart(lead.Path[0], body)) return;
            // 原来那次规划作废(它是从脚下算的);整条路改从先走那几步的终点算
            _cancel.Cancel();
            _cancel.Dispose();
            _cancel = new CancellationTokenSource();
            var cancel = _cancel.Token;
            var end = lead.Path[lead.Path.Count - 1].To;
            if (lead.Complete)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 规划 {waited} 帧还没出来,小搜索直接到了:{lead.Path.Count} 条边 {RouteShape(lead.Path)}");
                _partial = false;
            }
            else
            {
                _passLog.Clear();
                bool flexLead = input.Target is StandAt fl && _flexSpot == fl.Requested;
                var leadBlocked = input.Blocked == null ? null : new HashSet<(EdgeKind Kind, TilePos From, TilePos To)>(input.Blocked);
                _planTask = flexLead
                    ? Task.Run(() => RoutePlanner.PlanNear(input.View, input.Profile, end, input.Target, input.Stock, cancel, input.IgnoreWater, input.NoDig, input.NoMine, leadBlocked), cancel)
                    : Task.Run(() => RoutePlanner.Plan(input.View, input.Profile, end, input.Target, input.Stock, cancel, input.IgnoreWater, input.NoDig, input.NoMine, leadBlocked), cancel);
                _planStarted = Main.GameUpdateCount;
                _partial = true;
                _leadRunning = true;
                DiagLog.Write($"[nav2] #{_job.Id} 规划 {waited} 帧还没出来,先走 {lead.Path.Count} 条边 ({input.Start.Tile.X},{input.Start.Tile.Y})->({end.Tile.X},{end.Tile.Y}) {RouteShape(lead.Path)},边走边从那里接着算");
            }
            _path = WalkFlatJumps(lead.Path);
            NoteLegRoute(_path);
            _index = 0;
            _step = null;
            _buildRetryIndex = -1;
            _phase = Phase.Running;
            Publish("running");
        }

        const int MaxWaitWetTicks = 900;
        // 蜂蜜里往下沉时记的最低脚行(还在沉就不算等待超时),和这一趟有没有记过日志。开工(TakeRequests)时清
        static int _sinkRow = int.MinValue;
        static bool _sinkNoted;

        // 【在空中别急着判失败】(11-27 bug 15 not_grounded:人在下落/跳跃中发 tb_nav、/nav_recede,等 241 tick 还在空中就整趟失败;
        // 11-26 两个人的日志里 18 次:传送到天上往下掉(羽落慢慢落)、掉下绳挨打被顶起来、钩爪边卡住挨打、换完气浮在水面 901 帧)。现在:
        //   ① 还在往下落/往下沉(脚行比这段悬空里到过的最低还低)就接着等,不计入 _waited —— 落得慢(羽落、滑翔、水里、蜂蜜)也等得到落地;
        //   ② 没在往下落、等满原来的时限(干地 240 / 水里坐骑 900):脚底下半格内就是地、竖直速度不大(在斜坡/砖角上颠、站在怪头上),
        //      当站着,按当前位置接着规划(起点姿态那段自己会对齐/小跳);
        //      泡在水里浮着不沉(防溺水没在救):别人没占着跳/上键就松开,让人沉到水底再规划(水底起跳那套接得上);
        //   ③ 兜底:没往下落累计到 3 倍时限、或这一段连续悬空 90 秒,才报 not_grounded(写清最低脚行、vy、水里、坐骑)
        static int _airLowRow;
        static uint _airLastTick, _airTotal;
        static bool _airReleaseNoted;
        static int _airGroundTries;
        const int AirAbsMaxTicks = 60 * 90;
        // 这一段连续悬空了几帧(上一帧还在等落地才算连续)
        static int AirTicks => Main.GameUpdateCount - _airLastTick <= 2 ? (int)_airTotal : 0;

        // true = 接着等(或已经 Finish);false = 当站着,按当前位置往下规划
        static bool AirborneKeepWaiting(Player player, bool slow)
        {
            int feetNow = NavSnapshot.FeetRowOf(player);
            uint now = Main.GameUpdateCount;
            if (now - _airLastTick > 2) { _airLowRow = feetNow; _airTotal = 0; _airReleaseNoted = false; _airGroundTries = 0; }
            _airLastTick = now;
            _airTotal++;
            if (feetNow > _airLowRow) { _airLowRow = feetNow; _waited = 0; }   // ① 还在往下落/往下沉
            int cap = slow ? MaxWaitWetTicks : MaxWaitTicks;
            ++_waited;
            if (_waited <= cap && _airTotal <= AirAbsMaxTicks) return true;
            // ② 贴着地:当站着接着规划(这段悬空里最多 3 次;_airTotal 不清,兜底照样算)
            if (_airGroundTries < 3 && Math.Abs(player.velocity.Y) <= 2f && !player.pulley && player.grappling[0] < 0 && SupportJustBelow(player))
            {
                _airGroundTries++;
                DiagLog.Write($"[nav2] #{_job.Id} 悬空 {_waited} 帧没往下落,脚底下就是地(vy={player.velocity.Y:0.00} 人({_col},{feetNow})),按当前位置接着规划 第{_airGroundTries}次");
                _waited = 0;
                _poseWait = 0;   // 这一帧就试规划,别被"每 10 帧试一次"挡掉
                return false;
            }
            // ② 水里浮着不沉:松开跳/上键(别人占着就不动)
            if (player.wet && !player.lavaWet && !player.honeyWet && !Bot.Oxygen.Active && player.mount.Active == false)
            {
                string hj = AxisLock.Held(Ax.Jump), hv = AxisLock.Held(Ax.Vertical);
                if ((hj.Length == 0 || hj == Owner) && (hv.Length == 0 || hv == Owner))
                {
                    player.controlJump = false; player.controlUp = false;
                    if (!_airReleaseNoted) { _airReleaseNoted = true; DiagLog.Write($"[nav2] #{_job.Id} 泡在水里 {_waited} 帧没往下沉 人({_col},{feetNow}) vy={player.velocity.Y:0.00},松开跳/上键沉到底再规划"); }
                }
            }
            // ③ 兜底
            if (_waited > cap * 3 || _airTotal > AirAbsMaxTicks)
            {
                Finish("failed", "not_grounded", $"等了 {_waited} tick 还在空中(没往下落;这段连续悬空 {_airTotal} tick,到过的最低脚行 {_airLowRow},现在 {feetNow} vy={player.velocity.Y:0.00})"
                    + (slow ? $"(wet={player.wet} mount={player.mount.Type} oxygen={Bot.Oxygen.State} shimmering={player.shimmering})" : ""));
                _airLastTick = 0;
            }
            return true;
        }

        // 脚底往下半格(8px)内有实心块/平台顶
        static bool SupportJustBelow(Player p)
        {
            float bottom = p.position.Y + p.height;
            int row = (int)((bottom + 8f) / 16f);
            if (row * 16f - bottom > 8f) return false;
            int left = (int)(p.position.X / 16f), right = (int)((p.position.X + p.width - 1f) / 16f);
            for (int x = left; x <= right; x++)
            {
                if (!Predicates.InBounds(x, row)) continue;
                var t = Main.tile[x, row];
                if (t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType])) return true;
            }
            return false;
        }

        // 身子中间那列、从头到脚有绳子格
        static bool OnRopeTile(Player p)
        {
            int cx = (int)(p.Center.X / 16f);
            int y0 = (int)(p.position.Y / 16f), y1 = (int)((p.position.Y + p.height - 1f) / 16f);
            for (int y = y0; y <= y1; y++)
                if (Predicates.InBounds(cx, y) && Main.tile[cx, y].HasTile && Main.tileRope[Main.tile[cx, y].TileType]) return true;
            return false;
        }

        // 脚底 3px 内有实心块/平台顶,竖直速度又小:当站着(水里、斜坡上 velocity.Y 常不是正好 0)
        static bool NearlyGrounded(Player p)
        {
            if (Math.Abs(p.velocity.Y) > 1.5f || p.pulley || p.grappling[0] >= 0) return false;
            float bottom = p.position.Y + p.height;
            int row = (int)((bottom + 2f) / 16f);
            if (row * 16f - bottom > 3f) return false;
            int left = (int)(p.position.X / 16f), right = (int)((p.position.X + p.width - 1f) / 16f);
            for (int x = left; x <= right; x++)
            {
                if (!Predicates.InBounds(x, row)) continue;
                var t = Main.tile[x, row];
                if (t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType])) return true;
            }
            return false;
        }

        static void TickWait(Player player)
        {
            if (_ourHook && player.grappling[0] >= 0) ReleaseOurHook("开工前");
            // 开工时挂着钩爪(上一趟巡航/钩爪边残留的,或者别的原因):收回,等落地再规划。以前直接报 not_supported,
            // 人吊在半空后面每一趟都秒失败(11-07 测试存档地牢金箱一圈后 10 个全没走)
            // 落地保护刚甩出去刹车的钩不收:它挂上那一帧重置摔落起点、下一帧自己按跳松开,收了就白甩、人直接摔(11-22 地牢掉 53 格)
            if (player.grappling[0] >= 0 && FallGuard.HookBraking) return;
            if (player.grappling[0] >= 0) { KillOwnHooks(player, "开工时挂着"); return; }
            // 飞行坐骑模式(11-20):骑着扫帚这类直接飞过去、过不去就挖(NavRunner.MountFly.cs);规划不出才往下走普通寻路
            if (TryBeginMountFly(player)) return;
            // 远路骑疾旋鼬(11-23,NavRunner.Chillet.cs):这一帧骑上/下来了就等下一帧
            if (TryChilletMount(player)) return;
            // 骑史莱姆、疾旋鼬按坐骑的参数规划(NavSnapshot.ProfileOf,11-14 / 11-23);别的坐骑物理没建模:先下来再规划
            if (player.mount.Active && player.mount.Type != Terraria.ID.MountID.Slime && !global::AiTerra.Chillet.IsChillet(player.mount.Type))
            {
                // 骑蜂边半路作废、人还骑着蜜蜂在空中:按着下降落到地面再下来(空中直接下坐骑会摔)
                if ((player.mount.Type is Terraria.ID.MountID.Bee or Terraria.ID.MountID.QueenSlime || NavSnapshot.IsBroomType(player.mount.Type)) && player.velocity.Y != 0f && !player.wet)
                {
                    player.controlLeft = player.controlRight = player.controlJump = player.controlUp = false;
                    player.controlDown = true;
                    return;
                }
                DiagLog.Write($"[nav2] #{_job.Id} 骑着坐骑 {player.mount.Type},先下来再规划");
                player.QuickMount();
                return;
            }

            // 【水里/骑史莱姆不按 241 tick 判悬空】(11-16 联机第三天 bug 4:浅水坑、湖里、被防溺水骑上史莱姆,
            // 一律"等了 241 tick 还在空中"整段失败,只能 /control 推出去)。
            //   防溺水没在救、人泡在水里还骑着史莱姆:先下来(史莱姆漂着永远落不了地),沉到底/踩到浅水底再规划(水底起跳那套接得上)
            //   脚底下贴着地(水里、斜坡上竖直速度不是正好 0):当落地
            //   人在液体里、骑着坐骑、防溺水在救:沉下去要好几秒,等久一点(MaxWaitWetTicks)
            // 【去井口的路上已经到了井边/掉进了井里】(11-16 联机测试:走到井沿被蜂王撞下井,目标还是井口,在井里一遍遍重规划爬绳):
            // 人离那根绳 6 列内、高度在绳的范围里,就直接抓绳滑到目标行,不用非走到井口
            if (_ropePending is { } rp && Math.Abs((int)(player.Center.X / 16f) - rp.Shaft.Col) <= 6)
            {
                int f = NavSnapshot.FeetRowOf(player);
                if (f >= rp.Shaft.Top && f <= rp.Shaft.Bottom + 4 && BeginPendingRope(player)) return;
            }
            // 【在水里要上水面:骑史莱姆浮上去、浮到岸】(11-16 主播:"寻路想去水面的话就用史莱姆代替,而不是搭建绳索和方块")。
            // 人泡在水里、有鞍:骑上(没骑的话),朝目标那边沿水面浮到第一个能站的岸,上岸再规划
            if (player.wet && !player.lavaWet && !Bot.Oxygen.Active && FloatToShore(player)) return;
            if (player.mount.Active && player.mount.Type == Terraria.ID.MountID.Slime && player.wet && !Bot.Oxygen.Active)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 泡在水里骑着史莱姆(漂着落不了地),先下来再规划");
                player.QuickMount();
                if (_slimeMounted) _slimeMounted = false;
                return;
            }
            if (player.velocity.Y != 0f && !NearlyGrounded(player))
            {
                // 【骑着疾旋鼬在井里一直"在空中"】(11-25 鱼 二.1:从海边井、家下面那口井往下,导航连着报"等了 901 tick 还在空中(mount=56)",
                // 重发能走一段,一段一段断)。疾旋鼬贴着井壁往下蹭/慢慢落,竖直速度一直不是 0,等满 900 帧就整趟失败。
                // 骑着疾旋鼬悬空超过 1 秒:先下坐骑(普通人照常落,摔落保护管着),落地再规划
                // 11-27:按连续悬空帧数(AirTicks)算,_waited 现在往下落时会清零
                if (player.mount.Active && global::AiTerra.Chillet.IsChillet(player.mount.Type) && !player.wet && AirTicks > 60)
                {
                    DiagLog.Write($"[nav2] #{_job.Id} 骑着疾旋鼬悬空 {_waited} 帧落不了地,先下坐骑再等落地 人({_col},{NavSnapshot.FeetRowOf(player)}) vy={player.velocity.Y:0.00}");
                    player.QuickMount();
                    _waited = 0;
                    _airLastTick = 0;   // 11-27:下了坐骑重新数悬空
                    _chilletOff = true;  // 12-05:这一段不再骑(见 TryChilletMount 悬空不骑),到下一个航点再说
                    return;
                }
                // 挂在绳上往下滑(按着下):松开下键停住,站稳在绳上再规划(原版挂绳不按键竖直速度归 0)
                if (player.mount.Active == false && AirTicks > 30 && OnRopeTile(player))
                {
                    player.controlDown = false; player.controlUp = false;
                    if (AirTicks % 60 == 31) DiagLog.Write($"[nav2] #{_job.Id} 挂在绳上往下滑,松开等停住再规划 人({_col},{NavSnapshot.FeetRowOf(player)}) vy={player.velocity.Y:0.00}");
                }
                bool slow = player.wet || player.mount.Active || Bot.Oxygen.Active || player.shimmering;
                // 【泡在蜂蜜里往下沉:还在沉就接着等】(11-19 #20 测试存档蜂巢大蜂蜜池 (4880,878):原版蜂蜜里最大落速 3、位移 ×0.25,
                // 每帧只沉 0.75px,沉到池底 (4879,928) 要 1000 多帧,等满 900 帧报 not_grounded,人泡在蜂蜜里不动,直到防溺水接手)。
                // 脚行比上次记的低就算还在沉,不计入等待;沉到底(或卡住不再往下)再规划,池底起跳按蜂蜜物理(JumpTable.Swim)
                if (player.honeyWet && !player.lavaWet)
                {
                    int feet = NavSnapshot.FeetRowOf(player);
                    if (feet > _sinkRow) { _sinkRow = feet; _waited = 0; }
                    if (!_sinkNoted) { _sinkNoted = true; DiagLog.Write($"[nav2] #{_job.Id} 泡在蜂蜜里往下沉 ({_col},{feet}),蜂蜜里每帧只沉 0.75px,沉到底再规划"); }
                }
                if (AirborneKeepWaiting(player, slow)) return;   // 11-27(bug 15):见 AirborneKeepWaiting
            }
            _waited = 0;
            if (_crackedDigs > 0 && ItemUseCoordinator.IsActive) return;   // 挖裂砖那一镐挥完再搜
            if (_poseWait > 0 && ++_poseWait % PoseRetryTicks != 0) return;   // 每试一次都要抓一遍快照,别每帧来
            if (TryResumeSaved(player)) return;
            StartPlanning(player);
        }

        // 【让给打怪/插火把之后接着走原路线】(11-08 直播:打完怪要停 2~13 秒、插一支火把重算 6~12 秒,主播要 ≤3 秒)。
        // 停之前在走的路线留着;回来时人站在接下来几条边里某一条的起点上,就从那条接着走,不重新规划。
        // 对不上(被走位推走、掉下去了)才重新规划。边开始前 BeginEdge 照样对照真实世界复核,地形变了会自己重算
        static IReadOnlyList<NavEdge> _savedPath;
        static int _savedIndex;
        const int ResumeLookahead = 4;

        static void SavePathForPause()
        {
            _savedPath = _phase == Phase.Running && _index < _path.Count ? _path : null;
            _savedIndex = _index;
        }

        static bool TryResumeSaved(Player player)
        {
            var path = _savedPath;
            _savedPath = null;
            if (path == null || _corridorLegNeeded || _surfaceLegNeeded || _pause != null) return false;
            var body = NavSnapshot.BodyOf(player);
            for (int k = _savedIndex; k < path.Count && k < _savedIndex + ResumeLookahead; k++)
            {
                if (!AtStart(path[k], body)) continue;
                _path = path;
                _index = k;
                _step = null;
                _phase = Phase.Running;
                DiagLog.Write($"[nav2] #{_job.Id} 接着走原路线 边 {k + 1}/{path.Count}(停之前在第 {_savedIndex + 1} 条)");
                Publish("running");
                return true;
            }
            DiagLog.Write($"[nav2] #{_job.Id} 原路线对不上(人在 ({_col},{_row})),重新规划");
            return false;
        }

        static TilePos Goal => _job.Goal.Requested;
        // 对外报的 goal:走廊中途仍是原目标,当前航点在 corridor 字段里
        static TilePos ReportGoal => _airTarget ?? (_corridor is { } run && !run.OnFinal ? run.Final.Requested : Goal);

        static void StartPlanning(Player player)
        {
            if(_job.Surface&&_surfaceLegNeeded&&!SurfaceLeg(player))return;
            CorridorCheck(player);
            if (CorridorBuildPending(player)) return;   // 走廊在后台建,原地等
            if (_phase != Phase.WaitGround) return;   // 这一段是滑绳(BeginRide),或者走廊里已经收工
            // 走廊模式走到了换的起飞点:再试一次这一段的巡航(地表模式下面那行自己会试)
            if (_cruiseRetry && _takeoff == null)
            {
                _cruiseRetry = false;
                if (_corridor is { RideHere: null } && TryBeginCruise(player, takeoff: false)) return;
            }
            // 近处高台:贴墙爬升(飞→钩石壁补翅膀→再飞,11-26)
            if (TryBeginWallClimb(player)) return;
            // 地表模式的长段:有翅膀就飞过去(走廊模式在 CorridorLeg 里试)
            if (TryBeginSurfaceCruise(player)) return;
            // 走廊航点在规划走廊时还没同步(按估计的地面线放的),现在同步了、埋在地里:挪到同一列附近能站的地方
            if (_corridor is { OnFinal: false } && _job.Goal is NearestStand lg && SnapWaypoint(lg.Requested, _row, _corridor.SurfaceHint.Contains(_corridor.Index)) is { } snapped && snapped != lg.Requested)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 走廊航点 ({lg.Requested.X},{lg.Requested.Y}) 现在看站不了,挪到 ({snapped.X},{snapped.Y})");
                _job = _job with { Goal = new NearestStand(snapped, lg.Radius) };
            }
            var goal = Goal;
            if (!SnapshotWindow.TryCreate(new TilePos(_col, _row), goal, _windowRetries, Main.maxTilesX, Main.maxTilesY, out var bounds))
            { Finish("failed", "snapshot_limit", "目标越界、跨度过大或快照超过1048576格预算"); return; }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var view = NavSnapshot.Capture(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
            _view = view;
            _snapshotHasUnknown = view.HasUnknown;
            // 【目标那片还没同步:照样规划,先走近】(11-15 大肥鱼:去西边猩红/空岛/沙漠,目标几百格外客户端没加载,
            // 这里一开工就报 map_incomplete,只好自己 200 格一段挪过去,失败几十次)。
            // 终点是未知格搜不到,搜索会报 MapIncomplete,PartialRoute 先走离目标最近的那段,走近了地图同步过来再接着算
            if (view[goal.X, goal.Y].Has(NavCellFlags.Unknown))
            {
                if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient)
                {
                    Finish("failed", "map_incomplete", "目标区块未同步，无法规划到该坐标");
                    return;
                }
                if (_partialLegs == 0) DiagLog.Write($"[nav2] #{_job.Id} 目标 ({goal.X},{goal.Y}) 那片还没同步过来,先往那边走,走近了再算");
            }
            var profile = NavSnapshot.ProfileOf(player);
            if (_job.RangeBoost != 0)
                profile = profile with { TileRangeX = profile.TileRangeX + _job.RangeBoost, TileRangeY = profile.TileRangeY + _job.RangeBoost };
            // 地下狩猎的挖格上限(11-19):这一趟已经挖了 DugCells 格,剩下的额度给规划器;用完了就当没带镐(只走现成的路)
            if (_job.DigCap > 0)
            {
                int left = _job.DigCap - DugCells;
                profile = left > 0 ? profile with { DigCap = left, PreferDig = true } : profile with { PickPower = 0, AxePower = 0 };
            }
            // 目标那片还没同步:"按附近行"留到地图来了再定,不然定死在一个可能站不了的格上
            // 原始目标在不在微光里:要在"按附近行"换点之前看(换完的点常常就贴在微光液面上,11-16 联机测试掉进去两次)
            bool shimmerGoal = ShimmerNear(Goal, profile, 1);
            if (_job.NearRow && !view[goal.X, goal.Y].Has(NavCellFlags.Unknown))
            {
                // 只认第一次的结果:重规划时人和地形都变了,目标不能跟着漂
                var spot = RoutePlanner.NearestStandSpot(new GridOverlay(view), goal, profile, NearRowReach) ?? goal;
                if (spot != goal) DiagLog.Write($"[nav2] #{_job.Id} 目标 ({goal.X},{goal.Y}) 站不了,改到 ({spot.X},{spot.Y})");
                _job = _job with { Goal = new StandAt(spot), NearRow = false };
                _flexSpot = spot;   // 这格是挑出来的,附近能站的都行:要搭才到就换(RoutePlanner.PlanNear)
            }
            if (!_job.IgnoreWater && RoutePlanner.GoalInWater(new GridOverlay(view), _job.Goal, profile))
            {
                // 寻路不下水,只走到最近的岸上。真要下去用 /dive
                if (RoutePlanner.NearestDryStand(new GridOverlay(view), Goal, profile, RoutePlanner.ShoreSearchRadius) is not { } shore)
                {
                    Finish("failed", "no_shore", $"({Goal.X},{Goal.Y}) 在水里,附近找不到能站的岸");
                    return;
                }
                DiagLog.Write($"[nav2] #{_job.Id} 目标 ({Goal.X},{Goal.Y}) 在水里,改去岸上 ({shore.X},{shore.Y})");
                _job = _job with { Goal = new StandAt(shore), Shore = true };
            }
            // 【微光里的目标:去最近的岸】(11-16 bug 2)。人进了微光就穿过方块往下沉,下水模式也不进;
            // 规划层本来就把微光当 Hazard 不让身子碰,目标落在微光里只会搜不到
            if (shimmerGoal || ShimmerNear(Goal, profile, 2))
            {
                // 湖面宽时湖心 24 格内没有岸(11-16 联机测试:返回空,照原目标规划,在微光上面搭了 22 格桥,走上去掉进去):逐步放大,
                // 还找不到就报 no_shore,绝不往微光里规划
                TilePos? sshore = null;
                foreach (int rad in new[] { 24, 48, 96 })
                    if ((sshore = NearestShimmerShore(new GridOverlay(view), Goal, profile, rad)) != null) break;
                if (sshore is not { } ss)
                {
                    Finish("failed", "no_shore", $"({Goal.X},{Goal.Y}) 在微光里,96 格内找不到离微光 2 格以上能站的岸。别下去(会穿过方块往下沉)");
                    return;
                }
                DiagLog.Write($"[nav2] #{_job.Id} 目标 ({Goal.X},{Goal.Y}) 在微光里,改去岸上 ({ss.X},{ss.Y})(人进微光会往下沉)");
                _job = _job with { Goal = new StandAt(ss), NearRow = false, Shore = true };
            }
            _startPatch = null;
            if (!NavSnapshot.TryPoseOf(player, new GridOverlay(view), profile, out var start)
                && SpikeStartAllowed()
                && SpikeColumnStart(player, view, profile, out var onSpikes, out start, out _startPatch))
            {
                view = onSpikes;
                _view = view;
            }
            else if (!NavSnapshot.TryPoseOf(player, new GridOverlay(view), profile, out start))
            {
                // 【站在压力板上】:板子算危险,模型不认这个站姿,一步都规划不出来;人站在上面一直踩着机关掉血
                // (1103 地牢 (5981,742) 飞镖机关一直扎,导航全报 bad_start)。挖掉板子再规划,那个机关也就废了。
                // 【站在刺上】同理(1104 地牢 (614,788) 脚下 (615,789) 是刺,bad_start 连报,人在刺上掉血),一起挖。
                // 挖的这段不算等姿态的时间
                // 11-27(bug 3):挖的那一镐最多等 PoseDigHoldTicks,手一直被占着就不等了(以前会永远 waiting)
                if (ItemUseCoordinator.IsActive && _plateDigsTotal > 0 && Main.GameUpdateCount - _poseDigAt < PoseDigHoldTicks || MinePlateUnder(player) || MineWebs(player, profile)
                    || MineWedge(player, new GridOverlay(view), profile) || SlopeHop(player)
                    || _poseWait >= MaxPoseWaitTicks / 2 && StepToStand(player, new GridOverlay(view), profile)) { _poseWait = 1; return; }
                if (_poseWait >= MaxPoseWaitTicks) Finish("failed", "bad_start", $"({_col},{_row}) 附近没有模型认可的站立姿态。"
                    + NavSnapshot.WhyNoPose(player, new GridOverlay(view), profile));
                else if (_poseWait == 0) _poseWait = 1;
                return;
            }
            _poseWait = 0;

            _waterSafeReached |= !NavSnapshot.WaterNearBody(player);

            var stock = _job.NoPlace ? ResourceVector.Empty : NavSnapshot.StockOf(player);
            _profile = profile;
            // 上一次的规划(先走几步时后台在算的那次)还在跑就叫停,不然白占 CPU 跑满 12 秒
            _cancel?.Cancel();
            _cancel?.Dispose();
            _cancel = new CancellationTokenSource();
            DropLead();
            var cancel = _cancel.Token;
            // 正在走去换的起飞点:这一段的目标是那一格,到了再试巡航(见 FindTakeoff)
            NavGoal target = _takeoff is { } tk ? new StandAt(tk) : _job.Goal;
            bool ignoreWater = _job.IgnoreWater, noDig = _job.NoDig, noMine = _job.NoMine;
            var blockedMoves = BlockedMoves.Count == 0 ? null : new HashSet<(EdgeKind, TilePos, TilePos)>(BlockedMoves);
            NavProfiler.Enabled = true;
            RoutePlanner.SlowPlanSink ??= SaveSlowPlan;
            RoutePlanner.Trace ??= NotePass;
            _passLog.Clear();
            bool flex = target is StandAt fs && _flexSpot == fs.Requested;
            _planTask = flex
                ? Task.Run(() => RoutePlanner.PlanNear(view, profile, start, target, stock, cancel, ignoreWater, noDig, noMine, blockedMoves), cancel)
                : Task.Run(() => RoutePlanner.Plan(view, profile, start, target, stock, cancel, ignoreWater, noDig, noMine, blockedMoves), cancel);
            _planStarted = Main.GameUpdateCount;
            NotePlanStart(start.Tile);   // 兜圈兜底(NavRunner.LoopGuard.cs,12-01)
            _leadIn = new LeadInput(view, profile, start, target, stock, ignoreWater, noDig, noMine, blockedMoves);
            StartLead();
            _phase = Phase.Planning;
            DiagLog.Write($"[nav2] #{_job.Id} 规划 start=({start.Tile.X},{start.Tile.Y}) 窗口 {view.Width}x{view.Height} 快照 {clock.ElapsedMilliseconds}ms"
                + $" 跑速{profile.MaxRunSpeed:0.###} 冲刺{profile.SprintSpeed:0.###} 加速{profile.RunAcceleration:0.###} 减速{profile.RunSlowdown:0.###}"
                + (NavSnapshot.WadeLava ? $" 岩浆按水走({LavaWade.Describe()})" : ""));
            Publish("planning");
        }

        static bool SurfaceLeg(Player player)
        {
            var profile=NavSnapshot.ProfileOf(player);
            var destination=_job.Destination??SurfaceResolver.Resolve(_requested.X,profile,!_job.IgnoreWater);
            if(!destination.HasValue){Finish("failed","surface_not_found","目标列附近没有已同步、与大陆相连并满足避水间隔的地表站位");return false;}
            int delta=destination.Value.X-_col;
            var leg=Math.Abs(delta)<=SurfaceResolver.LegColumns?destination
                :SurfaceResolver.Resolve(_col+Math.Sign(delta)*SurfaceResolver.LegColumns,profile,!_job.IgnoreWater);
            if(!leg.HasValue){Finish("failed","surface_waypoint_blocked","下一段地表没有安全站位，未将空中坐标作为施工目标");return false;}
            // 换段:上一段巡航落地后建的走廊终点是上一段的落点,留着的话 CorridorCheck 会把人拉回去
            // (11-08 直播 #1381 走到终点 (1299,327) 又飞回 1586,在两头来回转了一百多秒)
            if(_corridor!=null)DropCorridor("地表换段");
            _job=_job with{Destination=destination,Goal=new StandAt(leg.Value),NearRow=false};
            _surfaceLegNeeded=false;
            RecedingNav.Nav2GoalResolved(_job.Id,destination.Value.X,destination.Value.Y);
            DiagLog.Write($"[nav2] #{_job.Id} 地表 requested=({_requested.X},{_requested.Y}) destination=({destination.Value.X},{destination.Value.Y}) leg=({leg.Value.X},{leg.Value.Y})");
            return true;
        }

        // ---- 两级寻路 ----
        // 每次规划前调。要开新一段就装航点;不然看人是不是离当前航点太远了(打架被推走、死了复活在出生点):
        // 太远就从脚下重建走廊,不然 nav2 要一次搜一百多列(1104 实测夜里被推回 100 列后一段搜 12 秒)
        static void CorridorCheck(Player player)
        {
            if (_corridorLegNeeded) { CorridorLeg(player); return; }
            var run = _corridor;
            if (run == null) return;
            var from = new TilePos(_col, _row);
            // 走廊的终点已经在身后:人离这一趟的总目标比走廊终点还近,这条走廊作废,不往回走
            // (11-08 主播:"到了更远的航点后,就不要返回之前更近的导航了")
            var ultimate = _job.Destination ?? run.Final.Requested;
            if (Math.Abs(run.Final.Requested.X - ultimate.X) > Math.Abs(from.X - ultimate.X) + CorridorBehindSlack)
            {
                DropCorridor($"终点 ({run.Final.Requested.X},{run.Final.Requested.Y}) 已在身后,人在 ({from.X},{from.Y})");
                if (_job.Surface) SurfaceLeg(player);
                return;
            }
            var wp = run.Waypoint;
            if (Math.Abs(wp.X - from.X) < CorridorMinDx && Math.Abs(wp.Y - from.Y) < CorridorMinDy) return;
            // 人就在细规划为这个航点规划出来的那条路上(它自己选的绕路):不算"被推远了",照旧对这个航点重新规划,不重建走廊。
            // 11-12 直播 #1030:坑底航点 (2065,725) 走不到下一个航点,细规划爬回 40 行上面挖隧道;挖到一半打完怪"前置不成立",
            // 这里嫌人离 (2027,741) 太远重建走廊,新走廊第一个航点又是那个坑底,人走回坑底再爬上去重挖,白绕一圈
            if (OnLegRoute(wp, from))
            {
                if (_legRouteNoted != _legRouteWp)
                {
                    _legRouteNoted = _legRouteWp;
                    DiagLog.Write($"[nav2] #{_job.Id} 人在 ({from.X},{from.Y}) 还在去航点 ({wp.X},{wp.Y}) 的原路线上,不重建走廊,从这里接着规划");
                }
                return;
            }
            if (run.Rebuilds >= MaxCorridorRebuilds) return;
            run.Rebuilds++;
            if (PlanCorridorWidening(run, from, $"人在 ({from.X},{from.Y}) 离航点 ({wp.X},{wp.Y}) 太远,重建 {run.Rebuilds}/{MaxCorridorRebuilds}", NavSnapshot.ProfileOf(player).PickPower) < 0) return;
            BlockedMoves.Clear(); ReblockFailedMoves(); _replans = 0; _nearest = int.MaxValue; _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0;
            ApplyLeg();
        }

        // 走廊终点比人离总目标远出这么多列,才算"在身后"
        const int CorridorBehindSlack = 8;

        // 最近一次细规划(走廊模式)是朝哪个航点规划的、路上经过哪些格(边的起点、终点)
        static TilePos? _legRouteWp, _legRouteNoted;
        static int _legRouteJob = -1;
        static readonly HashSet<TilePos> _legRoute = new();
        // 人离路线上的格这么近(格,横竖都算)就算还在路线上
        const int LegRouteSlack = 2;

        static void NoteLegRoute(IReadOnlyList<NavEdge> route)
        {
            if (_corridor == null || route == null || route.Count == 0) return;
            var wp = _corridor.Waypoint;
            if (_legRouteWp != wp || _legRouteJob != _job.Id) { _legRoute.Clear(); _legRouteWp = wp; _legRouteJob = _job.Id; }
            // 同一个航点的几次规划都记着:中途重规划过的那几段都算这个航点的路
            foreach (var e in route) { _legRoute.Add(e.From.Tile); _legRoute.Add(e.To.Tile); }
        }

        static bool OnLegRoute(TilePos wp, TilePos at)
        {
            if (_legRouteWp != wp || _legRouteJob != _job.Id || _legRoute.Count == 0) return false;
            for (int dx = -LegRouteSlack; dx <= LegRouteSlack; dx++)
                for (int dy = -LegRouteSlack; dy <= LegRouteSlack; dy++)
                    if (_legRoute.Contains(new TilePos(at.X + dx, at.Y + dy))) return true;
            return false;
        }

        // 扔掉走廊。这一段的目标可能还是走廊里的航点:换回走廊的原目标;地表模式让下一次 SurfaceLeg 重新定段
        static void DropCorridor(string why)
        {
            var run = _corridor;
            if (run == null) return;
            _corridor = null;
            _corridorLegNeeded = false;
            if (_job.Surface) _surfaceLegNeeded = true;
            else _job = _job with { Goal = run.Final, NearRow = run.FinalNearRow };
            DiagLog.Write($"[nav2] #{_job.Id} 走廊作废:{why}");
        }

        // 开工(或走完一段)时调:远目标先算走廊,把当前航点装成这一段的目标。走廊算不出来就整段交给 nav2,和以前一样
        static System.Threading.Tasks.Task<(CorridorRun, int)> _corridorBuild;
        static int _corridorBuildJob = -1;
        // 【后台走廊卡死】(11-22 大师档直播:克 23:00 起每趟寻路都 waiting、edges=0,只能重开客户端)。
        // 原因:#112 开了后台建图,建完之前停下打怪、接着死了 → Finish 没管它,_corridorBuild 留着一个"建完没人收"的任务;
        // 下一趟是近目标(按附近行),CorridorLeg 在近目标那行就 return、走不到收结果那里,StartPlanning 见它不空就 return,永远等。
        // 现在:任务结束/换任务就丢;别的任务开的丢;建完了没人收就收;超时丢掉、这一趟不再后台建;等着时每 3 秒写一行
        static readonly System.Diagnostics.Stopwatch _corridorBuildClock = new();
        static long _corridorBuildNoteMs;
        static int _corridorBuildTimedOutJob = -1;
        public static int CorridorBuildTimeoutMs = 12000;

        static void DropCorridorBuild(string why)
        {
            if (_corridorBuild == null) return;
            DiagLog.Write($"[nav2] #{_job?.Id} 丢掉后台走廊(#{_corridorBuildJob} 开的,{(_corridorBuild.IsCompleted ? "已算完" : $"算了 {_corridorBuildClock.ElapsedMilliseconds}ms 还没完")}):{why}");
            _corridorBuild = null;
            _corridorBuildJob = -1;
        }

        // true = 后台还在算,这一帧原地等
        static bool CorridorBuildPending(Player player)
        {
            if (_corridorBuild == null) return false;
            if (_corridorBuildJob != _job.Id) { DropCorridorBuild("不是这一趟开的"); return false; }
            if (_corridorBuild.IsCompleted)
            {
                // 算完了没人收(中间停下打怪/近目标那行 return 了):现在收
                _corridorLegNeeded = true;
                CorridorLeg(player);
                if (_corridorBuild != null) DropCorridorBuild("收不了");
                return false;
            }
            long ms = _corridorBuildClock.ElapsedMilliseconds;
            if (ms > CorridorBuildTimeoutMs)
            {
                DropCorridorBuild($"超过 {CorridorBuildTimeoutMs / 1000} 秒,这一趟不用走廊");
                _corridorBuildTimedOutJob = _job.Id;
                _corridorLegNeeded = false;
                return false;
            }
            if (ms - _corridorBuildNoteMs >= 3000)
            {
                _corridorBuildNoteMs = ms;
                DiagLog.Write($"[nav2] #{_job.Id} 走廊还在后台算 {ms / 1000} 秒,人原地等");
            }
            _corridorLegNeeded = true;
            return true;
        }

        static void CorridorLeg(Player player)
        {
            _corridorLegNeeded = false;
            var from = new TilePos(_col, _row);
            if (_corridor == null)
            {
                var target = _job.Goal.Requested;
                // 近目标也开走廊:中间隔着一片水面、能骑史莱姆浮过去(nav2 自己不会骑,只会搭桥垫柱,11-16 联机测试第二片湖卡住)
                if (!_forceCorridor && Math.Abs(target.X - from.X) < CorridorMinDx && Math.Abs(target.Y - from.Y) < CorridorMinDy && !FloatWorth(player, from, target)) { DropCorridorBuild("目标近,不用走廊"); return; }
                if (_corridorBuildTimedOutJob == _job.Id) return;   // 这一趟后台建图超时过,不再建
                // 开工建走廊放后台线程(11-22 主播:"当前寻路游戏会卡卡的"——采样整片地图 + 粗格搜索在主线程要 1.5~2.7 秒,画面冻住)。
                // 第一次进来开算、人原地等(_corridorBuild 不为空时 StartPlanning 直接返回),之后每帧回来看一眼,算完接着走
                if (_corridorBuild == null)
                {
                    var profile = NavSnapshot.ProfileOf(player);
                    var shafts = _job.NoDig || _job.NoMine ? new List<ShaftLine>() : KnownShafts(from, target);
                    var opt = MakeCorridorOptions();
                    bool onRope = player.pulley;
                    int pick = profile.PickPower;
                    var final = _job.Goal; bool nearRow = _job.NearRow;
                    _corridorBuildJob = _job.Id;
                    _corridorBuildClock.Restart(); _corridorBuildNoteMs = 0;
                    _corridorBuild = System.Threading.Tasks.Task.Run(() =>
                    {
                        var grid = CorridorField.Capture(from, target, pick, out var note, 1, shafts);
                        var run = new CorridorRun { Final = final, FinalNearRow = nearRow, Grid = grid, Note = note, Shafts = shafts };
                        int planned = PlanCorridorWidening(run, from, "开工", pick, opt, onRope);
                        return (run, planned);
                    });
                    _corridorLegNeeded = true;
                    return;
                }
                if (!_corridorBuild.IsCompleted) { _corridorLegNeeded = true; return; }
                var task = _corridorBuild;
                _corridorBuild = null;
                if (task.IsFaulted) { DiagLog.Write($"[nav2] #{_job.Id} 走廊后台建图出错 {task.Exception?.InnerException?.Message},这段不用走廊"); return; }
                if (_corridorBuildJob != _job.Id) { _corridorLegNeeded = true; return; }   // 别的任务开的,重开
                var (run, planned) = task.Result;
                // 一段直达但要滑绳(比如人就挂在井里、目标在井底旁边):照样走走廊
                if (planned != 1 && !(planned == 0 && (run.Rides.Count > 0 || run.Floats.Count > 0))) return;
                _corridor = run;
            }
            // 这一段是滑绳、人已经挂在那根绳上(开工时就在井里,或者刚滑完一段接着滑):直接滑
            if (_corridor.RideHere is { } ride && player.pulley && Math.Abs((int)(player.Center.X / 16f) - ride.Col) <= 1)
            {
                BeginRide(player, ride);
                return;
            }
            // 人就在水里、走廊第一段就是过水:直接骑史莱姆浮过去
            if (_corridor.Index == 0 && _corridor.FloatHere is { } land0 && player.wet)
            {
                BeginFloat(player, land0);
                return;
            }
            // 有翅膀、前面航点够远:整段飞过去
            if (_corridor.RideHere == null && TryBeginCruise(player)) return;
            ApplyLeg();
        }

        // 先在现有网格上算;没路多半是采样范围太窄、真路绕到范围外面去了(1105 新世界地牢入口往西绕下去):
        // 余量放宽 2 倍、4 倍重采再算,粗格 A* 只要几毫秒。封过的粗格按 tile 坐标搬到新网格(网格原点都是 4 的倍数,一格对一格)
        static int PlanCorridorWidening(CorridorRun run, TilePos from, string why, int pickPower, CorridorOptions opt = null, bool? onRopeNow = null)
        {
            int planned = PlanCorridor(run, from, why, opt, onRopeNow);
            for (int widen = run.Widen * 2; planned < 0 && widen <= MaxCorridorWiden; widen *= 2)
            {
                var old = run.Grid;
                var grid = CorridorField.Capture(from, run.Final.Requested, pickPower, out var note, widen, run.NoShaft ? null : run.Shafts);
                var moved = run.Blocked.Select(c => new TilePos(old.X0 + c.cx * CoarseGrid.Cell, old.Y0 + c.cy * CoarseGrid.Cell))
                    .Where(grid.Covers).Select(grid.CellOf).ToList();
                run.Blocked.Clear();
                foreach (var c in moved) run.Blocked.Add(c);
                if (grid.Covers(from)) run.Blocked.Remove(grid.CellOf(from));
                run.Grid = grid;
                run.Note = note;
                run.Widen = widen;
                planned = PlanCorridor(run, from, $"{why} 余量放宽 {widen} 倍", opt, onRopeNow);
            }
            return planned;
        }

        // /nav_caps {"underground":1.6}:地下粗格代价倍数(1 = 和地表一样)
        public static float UndergroundFactor = 2.5f;   // 11-17 1.6→2.5(主播:"地下弯弯绕绕,肯定不如先走到地表再下去快")

        // 【航点挪到能站的地方】(11-17 联机超长寻路:没同步的区域按估计地面线放的航点,走近同步了一看埋在地里 19 行,
        // 航点 10 格内找不到站位,no_route 三次整趟失败)。航点附近(上 SnapUp 下 SnapDown 行、左右 SnapSide 列)已经同步、
        // 本身站不了:在能站的格里挑一个。没同步、本来就站得了、找不到都原样返回。
        // 挑哪个:离人现在那一行近的优先,离航点近的其次(11-17 主播:"挖下去然后挖上去何意味" —— 只挑离航点最近的,
        // 挑中了山体里 380 行的小洞而不是 318 行的地表,从地表挖下去钻洞、下一段又挖楼梯爬回地表。人在地表走就挑地表,往地下去才挑洞)
        // 往上找得远:没同步时按西边地面线放的航点,东边是一整座山(11-17 (3961,407) 在山体里,山顶在 360 行以上)
        const int SnapUp = 100, SnapDown = 20, SnapSide = 4;
        static TilePos? SnapWaypoint(TilePos wp, int refRow, bool surface = false)
        {
            int x0 = Math.Max(1, wp.X - SnapSide), x1 = Math.Min(Main.maxTilesX - 3, wp.X + SnapSide);
            int y0 = Math.Max(1, wp.Y - SnapUp - 4), y1 = Math.Min(Main.maxTilesY - 3, wp.Y + SnapDown + 2);
            var grid = new GridOverlay(NavSnapshot.Capture(x0, y0, x1 + 2, y1 + 2));
            int cols = _profile?.BodyCols ?? 2, rows = _profile?.BodyRows ?? 3;
            if (grid[wp.X, wp.Y].Has(NavCellFlags.Unknown)) return wp;
            // 头顶 OpenRows 行露天(没有实心块):算地表。surface = 这个航点是没同步时按地表估的(CorridorRun.SurfaceHint),
            // 那就要挪到露天的地表上,哪怕原航点那格是山底下一个站得了的洞(11-17 主播:"claude 又开挖了")
            bool Open(int x, int y)
            {
                for (int r = y - rows - 1; r >= Math.Max(y0, y - rows - OpenRows); r--)
                    for (int c = x; c < x + cols; c++)
                        if (grid[c, r].Has(NavCellFlags.Solid)) return false;
                return true;
            }
            bool ok = grid.Standable(wp.X, wp.Y, cols, rows);
            if (ok && (!surface || Open(wp.X, wp.Y))) return wp;
            // 【不隔着挖不动的地板挪】(11-26 直播档撒旦平台:走廊航点 (3672,221) 埋在蓝图保护的行人地板(220 行)下面的石头里,
            // 这里按"离人那一行近"挪到了地板上面 (3672,219);人在地板下面的洞里,局部寻路 8 万多节点搜完也到不了,一段段 12 秒超时)。
            // 候选站位那一列、从原航点到候选之间有挖不动的实心块,就是在地板另一边,不选
            bool Across(int x, int y)
            {
                int a = Math.Min(y, wp.Y), b = Math.Max(y, wp.Y);
                for (int r = a; r <= b; r++)
                    if (grid[x, r] is var c && c.Has(NavCellFlags.Solid) && c.Has(NavCellFlags.Unbreakable)) return true;
                return false;
            }
            TilePos? best = null;
            double bestScore = double.MaxValue;
            for (int y = Math.Max(y0 + 4, wp.Y - SnapUp); y <= wp.Y + SnapDown && y <= y1 - 2; y++)
                for (int x = x0; x <= x1; x++)
                {
                    if (!grid.Standable(x, y, cols, rows) || Across(x, y)) continue;
                    // 主播在大地图上画的禁行框(NavCalib)里的站位加 200:走廊绕开了框,航点挪站位别又挪回框里(11-23 校准会话 MasterTest 题1)
                    double score = Math.Abs(y - refRow) + 0.5 * Math.Abs(y - wp.Y) + 0.5 * Math.Abs(x - wp.X) + (surface && !Open(x, y) ? 80 : 0) + (NavCalib.InAvoid(x, y) ? 200 : 0);
                    if (score < bestScore) { bestScore = score; best = new TilePos(x, y); }
                }
            if (best == null) best = SnapDownToGround(wp, cols, rows);
            return best ?? wp;
        }
        const int OpenRows = 20;

        // 【半空航点往下落到地面】(11-20 长距离寻路分析 ①,23 单):有翅膀时走廊把路线排进高空,长段补航点按直线插出来的点
        // 落在开阔半空 (3700,362),下面 40~50 行才是地,SnapDown 20 行找不到站位就原样返回,NearestStand 半径 10 无解,
        // 0 展开 Exhausted,走廊重算三次一模一样(克 #447~#455、鱼 #364/#928~#938)。现在往下最多 SnapFarDown 行、左右 SnapFarSide 列,
        // 每列取最高的站位,挑离原航点列最近的
        const int SnapFarDown = 120, SnapFarSide = 12;
        static TilePos? SnapDownToGround(TilePos wp, int cols, int rows)
        {
            int x0 = Math.Max(1, wp.X - SnapFarSide), x1 = Math.Min(Main.maxTilesX - 3 - cols, wp.X + SnapFarSide);
            int y0 = Math.Max(1, wp.Y - rows - 2), y1 = Math.Min(Main.maxTilesY - 3, wp.Y + SnapFarDown + 2);
            var grid = new GridOverlay(NavSnapshot.Capture(x0, y0, x1 + cols + 1, y1 + 1));
            TilePos? best = null;
            int bestScore = int.MaxValue;
            for (int x = x0; x <= x1; x++)
                for (int y = wp.Y; y <= y1 - 1; y++)
                {
                    if (grid[x, y].Has(NavCellFlags.Unknown)) break;
                    if (!grid.Standable(x, y, cols, rows)) continue;
                    int score = Math.Abs(x - wp.X) * 2 + (y - wp.Y);
                    if (score < bestScore) { bestScore = score; best = new TilePos(x, y); }
                    break;   // 这一列最高的站位就够了
                }
            if (best is { } b) DiagLog.Write($"[nav2] 走廊航点 ({wp.X},{wp.Y}) 在半空,往下 {b.Y - wp.Y} 行落到地面 ({b.X},{b.Y})");
            return best;
        }

        // 【长段补航点】(11-17 联机超长寻路去东边海边:客户端没同步的地图走廊按"能走但贵"算,3780 列到 6120 列连成一条
        // 2340 列的直线没有航点,最后一段规划窗口超预算 snapshot_limit,整趟失败)。相邻两个航点(或起点到第一个)横着超过
        // MaxLegCols 列或竖着超过 MaxLegRows 行,中间按直线均匀补点;滑绳、过水那一段(i→i+1)不拆。航点下标变了,Rides/Floats 跟着挪
        const int MaxLegCols = 120, MaxLegRows = 60;
        static int SubdivideLegs(TilePos from, CorridorResult result)
        {
            var src = result.Waypoints;
            var wps = new List<TilePos>(src.Count);
            var map = new int[src.Count];
            var prev = from;
            for (int i = 0; i < src.Count; i++)
            {
                var wp = src[i];
                bool special = i > 0 && (result.Rides.ContainsKey(i - 1) || result.Floats.ContainsKey(i - 1));
                int n = special ? 1 : Math.Max((Math.Abs(wp.X - prev.X) + MaxLegCols - 1) / MaxLegCols, (Math.Abs(wp.Y - prev.Y) + MaxLegRows - 1) / MaxLegRows);
                for (int k = 1; k < n; k++)
                    wps.Add(new TilePos(prev.X + (wp.X - prev.X) * k / n, prev.Y + (wp.Y - prev.Y) * k / n));
                map[i] = wps.Count;
                wps.Add(wp);
                prev = wp;
            }
            int added = wps.Count - src.Count;
            if (added == 0) return 0;
            result.Waypoints = wps;
            result.Rides = result.Rides.ToDictionary(kv => map[kv.Key], kv => kv.Value);
            result.Floats = result.Floats.ToDictionary(kv => map[kv.Key], kv => kv.Value);
            result.SurfaceHint = new HashSet<int>(result.SurfaceHint.Select(i => map[i]));
            return added;
        }

        // 1 = 有走廊(≥2 个航点);0 = 一段直达(航点只剩目标,run 已指向最后一段);-1 = 没路
        // 走廊选项要读角色、装备,在主线程准备好(开工建走廊挪到后台线程用,11-22)
        static CorridorOptions MakeCorridorOptions() => new CorridorOptions { AllowDig = !_job.NoDig && !_job.NoMine, AllowWater = _job.IgnoreWater,
                AllowLava = LavaWade.AllowForPlan(Main.LocalPlayer), CanFly = NavSnapshot.UseWings && PhysicsSimulator.WingTimeMaxOf(Main.LocalPlayer) > 0f,
                HellRow = Main.UnderworldLayer,   // 起终点都不在地狱就别借道地狱(12-05 #472,CorridorPlanner.HellCost)
                // 开阔天空里往上按钩爪射程看有没有东西可钩(11-26 贴墙爬升,CorridorPlanner.BareSkyUpCost)
                HookCells = (int)(NavSnapshot.ProfileOf(Main.LocalPlayer).HookRangePx / (NavUnits.TilePx * CoarseGrid.Cell)),
                // 地表以下(按原版 worldSurface)的粗格贵 UndergroundFactor 倍:能走地面就走地面(11-16 主播)
                // 能钩跑时地表大约快一倍、洞里只能走:地下再贵一倍(至少 5)。11-22 主播截图:常钻进山下的洞道而不是走上面。
                // 只对地表目标:目标本身在地下(洞穴晶塔这类)时还这么算,走廊会绕到山顶/天上再找井下去(11-22 鱼与克去洞穴晶塔,爬山卡住、走回头路)
                // 颠倒世界(11-29):目标不在顶上那层地表就不偏好地表(RemixLayers.UndergroundFactor),不然从地狱空洞的家出门会被拉去 1200 行上面
                SurfaceRow = (int)Main.worldSurface, UndergroundFactor = global::AiTerra.Terrain.RemixLayers.UndergroundFactor(Main.LocalPlayer != null && _job.Goal.Requested.Y <= (int)Main.worldSurface && SprintOnly(NavSnapshot.ProfileOf(Main.LocalPlayer)) ? Math.Max(UndergroundFactor, 5f) : UndergroundFactor, _job.Goal.Requested.Y),
                // 有史莱姆鞍:水面能骑着浮过去,不搭不挖(11-16 主播)。这趟失败过、下水模式(本来就游)、/nav_caps slime 关了都不用
                SlimeFloat = NavSnapshot.UseSlime && !_noFloat && !_job.IgnoreWater && Main.LocalPlayer != null && SlimeFloat.HasSaddle(Main.LocalPlayer),
                UnknownPassable = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient };

        static int PlanCorridor(CorridorRun run, TilePos from, string why, CorridorOptions opt = null, bool? onRopeNow = null)
        {
            opt ??= MakeCorridorOptions();
            var final = run.Final.Requested;
            // 人挂在井里的绳上(滑到一半被打断、刚滑完一段):从绳上起步,走廊可以直接接着滑
            var me = Main.LocalPlayer;
            bool onRope = onRopeNow ?? (me != null && me.pulley);
            var result = CorridorPlanner.Plan(run.Grid, from, final, opt, run.Blocked.Count == 0 ? null : run.Blocked, onRope);
            if (!result.Found)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 走廊 {why} {result.Reason} ({from.X},{from.Y})->({final.X},{final.Y}) 展开={result.Expanded} {result.Ms:0}ms {run.Note}");
                return -1;
            }
            int added = SubdivideLegs(from, result);
            run.Waypoints = result.Waypoints;
            run.Rides = result.Rides;
            run.Floats = result.Floats;
            run.SurfaceHint = result.SurfaceHint;
            run.Index = 0;
            if (added > 0) DiagLog.Write($"[nav2] #{_job.Id} 走廊 长段(超过 {MaxLegCols} 列或 {MaxLegRows} 行)中间补了 {added} 个航点");
            run.DigCells = result.DigCells;
            string rides = result.Rides.Count == 0 ? "" : " 滑绳:" + string.Join(" ", result.Rides.Select(kv =>
                $"[航点{kv.Key + 1} 绳{kv.Value.Col}列 {kv.Value.EntryRow}→{kv.Value.ExitRow}{(kv.Value.ExitSide != 0 ? (kv.Value.ExitSide > 0 ? " 右边出" : " 左边出") : "")}]"));
            if (result.Floats.Count > 0) rides += " 史莱姆过水:" + string.Join(" ", result.Floats.Select(kv => $"[航点{kv.Key + 1} ({result.Waypoints[kv.Key].X},{result.Waypoints[kv.Key].Y})→({kv.Value.X},{kv.Value.Y})]"));
            if (result.Waypoints.Count < 2)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 走廊 {why} 一段直达 ({from.X},{from.Y})->({final.X},{final.Y}) 展开={result.Expanded} {result.Ms:0}ms{rides}");
                return 0;
            }
            DiagLog.Write($"[nav2] #{_job.Id} 走廊 {why} ({from.X},{from.Y})->({final.X},{final.Y}) 航点 {result.Waypoints.Count} 粗格 {result.CellPath.Count} 挖 {result.DigCells} 代价 {result.Cost:0} 展开={result.Expanded} {result.Ms:0}ms {run.Note}{rides} 航点:"
                + string.Join(" ", result.Waypoints.Select(w => $"({w.X},{w.Y})")));
            return 1;
        }

        // 【头顶被压住的航点跳过】(11-09 主播:"航点掉 82 行绕路")。测试存档丛林往上:航点 (1898,475) 是 2 列宽的小台子,
        // 正上方 5 行压着两格石头,下一个航点 (1917,443) 在上面 32 行。到了以后原地飞 9 帧就撞头、旁边悬空躲不开,
        // 只能掉 82 行绕上去(这一段 1041 帧,别的段 250~450)。航点头顶 CappedRows 行里,能盖住航点那一列的两种站法都被
        // 实心块(平台、虚化的不算)压着、下一个航点又在上面 CappedRise 行以上:这一段直接去下一个航点
        const int CappedRows = 6, CappedRise = 8;

        static bool CappedWaypoint(TilePos wp, TilePos next)
        {
            if (next.Y > wp.Y - CappedRise) return false;
            int cols = _profile?.BodyCols ?? 2, rows = _profile?.BodyRows ?? 3;
            for (int x = wp.X - cols + 1; x <= wp.X; x++)
            {
                bool open = true;
                for (int r = wp.Y - rows; r > wp.Y - rows - CappedRows && open; r--)
                    for (int c = x; c < x + cols && open; c++)
                        if (BlocksRise(c, r)) open = false;
                if (open) return false;
            }
            return true;
        }

        static bool BlocksRise(int x, int y)
        {
            if (!Predicates.InBounds(x, y)) return true;
            var t = Main.tile[x, y];
            return t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
        }

        // 当前航点装成这一段的目标。最后一段用原目标,NearRow 也还回去;上一段改道上岸的标记清掉
        static void ApplyLeg()
        {
            var run = _corridor;
            // 头顶被压住、下一个在上面的航点跳过(一次最多跳 2 个;滑绳起点不跳)
            for (int skip = 0; skip < 2 && !run.OnFinal && run.RideHere == null && !run.Rides.ContainsKey(run.Index + 1) && run.FloatHere == null && !run.Floats.ContainsKey(run.Index + 1)
                && CappedWaypoint(run.Waypoint, run.Waypoints[run.Index + 1]); skip++)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 走廊 航点 {run.Index + 1} ({run.Waypoint.X},{run.Waypoint.Y}) 头顶被压住、下一个 ({run.Waypoints[run.Index + 1].X},{run.Waypoints[run.Index + 1].Y}) 在上面,跳过");
                run.Index++;
            }
            if (run.OnFinal) { _job = _job with { Goal = run.Final, NearRow = run.FinalNearRow, Shore = false }; return; }
            var wp = run.Waypoint;
            if (run.RideHere is { } ride)
            {
                // 滑绳的起点:绳头(井口、井底台子)就站到绳旁边;半路进井站到井壁外面,到了从那里开口。
                // 井壁外面多半是石头:用 StandAt,nav2 会挖出站的地方。NearestStand 不穿实心块,
                // 11-06 实测 (3329,319) 在石头里,0 展开就 Exhausted,走廊重算两次才碰巧换到一个洞口
                NavGoal stand = ride.EntrySide == 0 ? new NearestStand(new TilePos(ride.Col, ride.EntryRow), RideEntryRadius)
                    : new StandAt(new TilePos(ride.Col + 3 * ride.EntrySide, ride.EntryRow));
                _job = _job with { Goal = stand, NearRow = false, Shore = false };
                DiagLog.Write($"[nav2] #{_job.Id} 走廊 段 {run.Index + 1}/{run.Waypoints.Count} -> 滑绳起点 ({stand.Requested.X},{stand.Requested.Y}),到了抓 {ride.Col} 列的绳");
                return;
            }
            _job = _job with { Goal = new NearestStand(wp, CorridorLegRadius), NearRow = false, Shore = false };
            DiagLog.Write($"[nav2] #{_job.Id} 走廊 段 {run.Index + 1}/{run.Waypoints.Count} -> ({wp.X},{wp.Y})");
        }

        // 滑绳起点附近找站位的半径:井口两边离绳 2 格就有地,井底台子左右各 5 格
        const int RideEntryRadius = 4;

        // 离终点已经在不开走廊的范围里(开工就在这儿的话会直接规划):剩下的航点不走了,直接去终点。
        // 11-09 测试存档去世纪之花球茎:巡航落在航点 (1930,795),后面还有 (1948,816) 再折回 (1929,822),
        // 主播看到"快到花的时候往右走了一段"。后面有滑绳的航点照走
        // 【巡航落地后跳过已经过的航点:往下拐的不跳】(11-19 联机第五天 二·补5 D,主播"克你卡住啦""又不动了"):
        // 克从家 (2999,457) 去 (3000,1075) 挖钛金,走廊 33 个航点:先往东飞到 (3195,470),再沿 3196 列一路往下。
        // 巡航落在 (3194,470) 后,以前只看横向"航点不在飞行方向前面就算经过了",后面往下的航点横着只差 1~2 列,全被跳掉,
        // 直接拿 600 行外的终点规划:每段 12 秒超时、只走半截,200 秒里看着一直不动。离线量过:同一片石头,目标在正下方 30~120 行
        // 0.3~0.65 秒就算完。现在:巡航目标那个航点照旧按横向算;它后面的航点还得和落点上下差不到 CorridorLegRadius 行才算经过,
        // 遇到第一个不算经过的就停(往下、往回拐的那一段照常一段段走)
        static int SkipPassedWaypoints(CorridorRun run, int targetIndex, int dir, int landCol, int landRow)
        {
            int next = targetIndex;
            while (next < run.Waypoints.Count - 1)
            {
                var w = run.Waypoints[next];
                bool passedX = dir * (w.X - landCol) <= CorridorLegRadius / 2;
                bool nearY = Math.Abs(w.Y - landRow) <= CorridorLegRadius;
                if (!passedX || next > targetIndex && !nearY) break;
                next++;
            }
            return next;
        }

        static void SkipToFinalIfNear(CorridorRun run, int col, int row)
        {
            if (run.OnFinal || run.Rides.Keys.Any(k => k >= run.Index) || run.Floats.Keys.Any(k => k >= run.Index)) return;
            var fin = run.Final.Requested;
            if (Math.Abs(fin.X - col) >= CorridorMinDx || Math.Abs(fin.Y - row) >= CorridorMinDy) return;
            // 剩下那段中间隔着水面、能骑史莱姆:不跳,走廊里那段过水照走
            if (FloatWorth(Main.LocalPlayer, new TilePos(col, row), fin)) return;
            DiagLog.Write($"[nav2] #{_job.Id} 走廊 离终点 ({fin.X},{fin.Y}) 够近了,跳过剩下 {run.Waypoints.Count - 1 - run.Index} 个航点直接去");
            run.Index = run.Waypoints.Count - 1;
        }

        // 到了这一段的终点:地表模式接下一段,走廊接下一个航点。接上了返回 true,真到终点返回 false
        static bool NextLeg()
        {
            if (_takeoff is { } tk)
            {
                _takeoff = null;
                DiagLog.Write($"[nav2] #{_job.Id} 到了起飞点 ({_col},{_row}),试巡航");
                _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue;
                _phase = Phase.WaitGround;
                Publish("waiting");
                return true;
            }
            if (_job.Surface && _job.Destination is { } destination && Goal != destination)
            {
                DropCorridor("地表换段");
                _surfaceLegNeeded = true;
            }
            else if (_corridor is { } run && !run.OnFinal)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 走廊 段 {run.Index + 1}/{run.Waypoints.Count} 到了 ({_col},{_row})");
                // 到了滑绳的起点:先滑绳,滑完 TickRide 再接下一个航点
                if (run.RideHere is { } ride)
                {
                    BeginRide(Main.LocalPlayer, ride);
                    return true;
                }
                // 到了进水点:骑史莱姆浮过去,到对岸 TickFloat 再接下一个航点
                if (run.FloatHere is { } land)
                {
                    BeginFloat(Main.LocalPlayer, land);
                    return true;
                }
                run.Index++;
                _bkCause = "段衔接";
                SlimeOffAtLeg();
                ChilletLeg();
                SkipToFinalIfNear(run, _col, _row);
                _takeoffTried = false;   // 每一段都可以重新找一次起飞点
                _corridorLegNeeded = true;
                BlockedMoves.Clear(); ReblockFailedMoves();
            }
            else return false;
            _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue;
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        // 这一段 nav2 没走通:封掉出问题的那片粗格,从脚下重算走廊再试;走廊也没路了才算真失败。
        // 规划失败(budget/no_route/map_incomplete)封航点周围:这一段整体不可规划;
        // 执行失败(execution_mismatch)封正在走的那条边的落点周围:问题在人跟前,不在航点
        // (1104 实测 (1505,307) 一条 Bridge 边卡住 12 次,三次重算都封的是 30 列外的航点,第一条边还是它)。
        // 最后一段(目标本身)失败时只在离目标还远时重算,近了就是 nav2 自己的事
        static bool CorridorRetry(string reason, string detail)
        {
            var run = _corridor;
            if (run == null) return false;
            if (reason == "rope_ride")
            {
                // 滑绳没成(抓不住、井里流进了岩浆、开不了口):这一趟不再用井,从人现在的位置按没有井重算
                if (run.NoShaft || run.Replans >= MaxCorridorReplans) return false;
                run.NoShaft = true;
                run.Replans++;
                var here = new TilePos(_col, _row);
                var pick = NavSnapshot.ProfileOf(Main.LocalPlayer).PickPower;
                run.Grid = CorridorField.Capture(here, run.Final.Requested, pick, out var n0);
                run.Note = n0;
                run.Blocked.Clear();
                if (PlanCorridorWidening(run, here, $"滑绳失败({detail}),不用竖井重算", pick) < 0) return false;
                _path = Array.Empty<NavEdge>(); _index = 0;
                BlockedMoves.Clear(); ReblockFailedMoves();
                _replans = 0; _nearest = int.MaxValue; _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _partial = false; _poseWait = 0; _waited = 0;
                _corridorLegNeeded = true;
                _phase = Phase.WaitGround;
                Publish("waiting");
                return true;
            }
            // snapshot_limit(11-17):走廊这一段太长,规划窗口超预算 —— 从这里重算走廊(会补航点),不直接失败
            if (reason is "not_supported" or "not_grounded" or "requested" or "exception" or "bad_start" or "air_unreachable") return false;
            if (run.Replans >= MaxCorridorReplans) { DiagLog.Write($"[nav2] #{_job.Id} 走廊 已重算 {run.Replans} 次,这次 {reason} 不再试"); return false; }
            var from = new TilePos(_col, _row);
            var final = run.Final.Requested;
            bool execution = reason == "execution_mismatch" && _index < _path.Count;
            if (execution)
            {
                var to = _path[_index].To.Tile;
                if (run.Grid.Covers(from) && run.Grid.Covers(to) && run.Grid.CellOf(from) == run.Grid.CellOf(to))
                {
                    // 落点就在脚下这格:封前进方向紧挨着的那排粗格,逼它换个方向离开这格。
                    // 不能把脚下这格也封了:起点四周全封,A* 一个格都展不开(1104 实测 展开=1 no_route)
                    var (fx, fy) = run.Grid.CellOf(from);
                    int dx = Math.Sign(to.X - from.X), dy = Math.Sign(to.Y - from.Y);
                    if (dx == 0 && dy == 0) dx = -1;
                    for (int k = -1; k <= 1; k++)
                    {
                        if (dx != 0) run.Blocked.Add((fx + dx, fy + k));
                        if (dy != 0) run.Blocked.Add((fx + k, fy + dy));
                    }
                }
                else BlockAround(run, to, from);
            }
            else if (run.OnFinal)
            {
                if (Math.Abs(final.X - from.X) < CorridorMinDx / 2 && Math.Abs(final.Y - from.Y) < CorridorMinDy / 2) return false;
            }
            else BlockAround(run, run.Waypoint, from);
            // 之前封过的格里现在站着人也要放开,不然起点出不去
            if (run.Grid.Covers(from)) run.Blocked.Remove(run.Grid.CellOf(from));
            run.Replans++;
            _step?.Abort();
            _step = null;
            _cancel?.Cancel();
            if (PlanCorridorWidening(run, from, $"重算 {run.Replans}/{MaxCorridorReplans} 因 {reason} {detail}", NavSnapshot.ProfileOf(Main.LocalPlayer).PickPower) < 0) return false;
            _path = Array.Empty<NavEdge>();
            _index = 0;
            BlockedMoves.Clear(); ReblockFailedMoves();
            _replans = 0; _nearest = int.MaxValue; _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _partial = false; _poseWait = 0; _waited = 0;
            _corridorLegNeeded = true;
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        // 封 tile 周围 3x3 粗格,人站着的那格(keep)不封
        static void BlockAround(CorridorRun run, TilePos tile, TilePos keep)
        {
            if (!run.Grid.Covers(tile)) return;
            var (cx, cy) = run.Grid.CellOf(tile);
            var keepCell = run.Grid.Covers(keep) ? run.Grid.CellOf(keep) : (-1, -1);
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if ((cx + dx, cy + dy) == keepCell) continue;
                    run.Blocked.Add((cx + dx, cy + dy));
                }
        }

        // 超预算/超时的规划现场存成文件(本局日志目录 snaps/),离线用 digbench --snap 原样复现。一局最多存这么多个。
        // 1104 直播:地牢裂砖区和地狱里 12 秒只展开两三千个标签,平时每秒上万,离线合成的地形复现不出来,只能存现场
        // 12-05:原来一局 30 个,12-04 直播开播 25 分钟就存满,21:2x 井边那几次 12 秒超时都没存下来。改成前 20 个照存,之后每 60 秒最多 1 个,一局最多 120 个(每个 300~500KB)
        const int MaxPlanDumps = 120, FreePlanDumps = 20;
        static readonly TimeSpan PlanDumpGap = TimeSpan.FromSeconds(60);
        static int _planDumps;
        static DateTime _lastPlanDump;

        static void SaveSlowPlan(PlanDump dump)
        {
            if (_planDumps >= MaxPlanDumps) return;
            if (!RoutePlanner.DumpAll && _planDumps >= FreePlanDumps && DateTime.Now - _lastPlanDump < PlanDumpGap) return;
            _lastPlanDump = DateTime.Now;
            string dir = LogRoot.Dir;
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                dir = System.IO.Path.Combine(dir, "snaps");
                System.IO.Directory.CreateDirectory(dir);
                string path = System.IO.Path.Combine(dir, $"plan_{DateTime.Now:HHmmss}_{dump.Status}_{dump.Expanded}.json");
                dump.Save(path);
                _planDumps++;
                DiagLog.Write($"[nav2] 慢规划现场已存 snaps/{System.IO.Path.GetFileName(path)} {dump.ElapsedMs:0}ms 展开 {dump.Expanded} 窗口 {dump.Width}x{dump.Height}");
            }
            catch (Exception e) { DiagLog.Write($"[nav2] 慢规划现场没存上: {e.Message}"); }
        }

        static void TickPlanning(Player player)
        {
            if (!_planTask.IsCompleted)
            {
                // 【规划时贴着刺就先挖掉】(11-20 神庙模式测试被扎死:人贴着刺的侧面/头顶站着,起点合法,
                // 规划器在神庙里一算就是 12 秒,每 40 帧挨一下 20~37 血,扎了二十多下死了)。挖掉碰着的那格,规划照常算
                if (Main.GameUpdateCount % 10 == 0 && TouchingSpike(player) && MinePlateUnder(player))
                    DiagLog.Write($"[nav2] #{_job.Id} 规划时贴着刺,先挖掉碰着的那格");
                TickLead(player);
                return;
            }
            _leadTask = null;
            if (_planTask.IsFaulted) { Finish("failed", "exception", _planTask.Exception?.GetBaseException().Message); return; }
            if (_planTask.IsCanceled) { Finish("cancelled", "requested"); return; }

            var plan = _planTask.Result;
            var result = plan.Result;
            bool mapIncomplete = Incomplete(result);
            if (mapIncomplete && _windowRetries < SnapshotWindow.MaxRetries
                && SnapshotWindow.TryCreate(new TilePos(_col, _row), Goal, _windowRetries + 1, Main.maxTilesX, Main.maxTilesY, out _))
            {
                _windowRetries++;
                DiagLog.Write($"[nav2] #{_job.Id} 地图不完整,扩大快照重搜 第{_windowRetries}次 unknown={_snapshotHasUnknown}");
                // 【先退回 WaitGround 再重搜】(11-20 神庙卡一小时):StartPlanning 里 CorridorCheck 之后有
                // "_phase != WaitGround 就返回",这里还在 Planning,重搜一次都没真开 —— 下一帧又看到同一个旧结果,
                // 两次"扩大"在 2 帧内用完,永远只搜了第一个 ±64 列的小窗口,要往旁边绕 140 列的神庙就报 map_incomplete
                _phase = Phase.WaitGround;
                StartPlanning(player);
                return;
            }
            LastPlanExpanded = result.Expanded;   // 狩猎分辨"起点被困"和"目标够不着"(11-19 二·补5 A,见 NavProgress.cs)
            DiagLog.Write($"[nav2] #{_job.Id} 规划完 {result.Status} 边={result.Path.Count} 水格={result.WetCells} 展开={result.Expanded} 用时 {Main.GameUpdateCount - _planStarted}f {RouteShape(result.Path)}"
                + (plan.Refined != null ? " | 少搭方块换了路:" + plan.Refined : "")
                + (result.Status == SearchStatus.BudgetExceeded ? " | 分段 " + NavProfiler.Report() : "")
                + (JumpTable.Rebuilds != _jtSeen ? $" | 跳表重建 {JumpTable.Rebuilds - _jtSeen} 次({JumpTable.LastRebuild})" : "")
                + (Main.GameUpdateCount - _planStarted >= SlowPlanTicks ? " | 慢,各轮:" + string.Join(" /", _passLog.Select(l => l.Trim())) : ""));
            _jtSeen = JumpTable.Rebuilds;
            if (plan.NearAlt is { } na && _job.Goal is StandAt)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 目标 ({Goal.X},{Goal.Y}) 要搭东西才站得上,换到附近不用搭的 ({na.X},{na.Y})");
                _job = _job with { Goal = new StandAt(na) };
                _flexSpot = na;
            }
            LogFlatJump(result.Path);
            // 去起飞点的路没规划出来:起飞点作废,直接规划本来要去的地方。以前起飞点一直留着,每次重算都拿它当目标
            if (_takeoff != null && !plan.Ready)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 起飞点 ({_takeoff.Value.X},{_takeoff.Value.Y}) 走不到({result.Status}),不去了,照常规划");
                _takeoff = null;
                _cruiseRetry = false;
                _phase = Phase.WaitGround;   // 同上:还在 Planning 时 StartPlanning 直接返回,这次重算不会发生
                StartPlanning(player);
                return;
            }
            var route = plan.Ready ? result.Path : PartialRoute(result);
            if (route == null)
            {
                // 【没路先挖身边的裂砖】塌了一半的裂砖竖井里,悬着的单块裂砖顶住头,"走出去往下掉"这条边就生不出来;
                // 挖前方又要求挖完站得住,悬空处站不住。两条都不成立,规划穷尽(1105 地牢 (382,561),展开 144 就 Exhausted)。
                // 裂砖一镐就碎、常连锁塌一片,挖掉够得着的再重规划。等挖完再搜,见 TickWait
                if (result.Status == SearchStatus.Exhausted && DigCrackedNear(player)) { _phase = Phase.WaitGround; _poseWait = 1; return; }
                if (result.Status == SearchStatus.Exhausted && FreshRetry(player)) return;
                FinishUnplanned(plan);
                return;
            }

            _partial = !plan.Ready;
            // 【先挖完再规划,让飞行能用】规划器里飞行边只在这条分支还没挖没搭时生成(有改动的分支逐格查长轨迹太慢,11-07 拖到超时)。
            // 所以"先挖出窄道、后面要过空洞"的路线,挖完以后整条分支都没有飞行,只能铺桥
            // (11-09 测试:丛林窄道出发,MineForward/MineStairUp 之后铺 23 格桥、垫 4 次跳;主播:"能不搭方块就不搭方块")。
            // 有翅膀、路线先挖后搭:只走到最后一条挖格的边,挖开的格子成了真实世界,再规划时飞行边就都能用
            if (_profile.HasWings && route.Count > 0)
            {
                int firstBuild = -1;
                for (int k = 0; k < route.Count; k++)
                    if (route[k].Kind is EdgeKind.Bridge or EdgeKind.PlaceJump or EdgeKind.PillarUp) { firstBuild = k; break; }
                int lastDig = -1;
                for (int k = firstBuild - 1; k >= 0; k--)
                    if (route[k].Edits is { Length: > 0 }) { lastDig = k; break; }
                if (lastDig >= 0)
                {
                    DiagLog.Write($"[nav2] #{_job.Id} 路线先挖(第 {lastDig + 1} 条 {route[lastDig].Kind})后搭(第 {firstBuild + 1} 条 {route[firstBuild].Kind}):先走到挖完那里重新规划,挖开以后能算飞行");
                    route = route.Take(lastDig + 1).ToList();
                    _partial = true;
                }
            }
            // 规划时允许拆盖的(封死的木屋、关在屋里),执行和复核也按允许拆算。_profile 每次开始规划都重置
            if (plan.DigBuilt && !_profile.DigBuilt)
            {
                _profile = _profile with { DigBuilt = true };
                DiagLog.Write($"[nav2] #{_job.Id} 这条路要拆盖的方块(封死的屋子),复核按允许拆算");
            }
            if (plan.WetDig && !_profile.WetDig)
            {
                _profile = _profile with { WetDig = true };
                DiagLog.Write($"[nav2] #{_job.Id} 人泡在水坑里,贴水不挖就出不去:这条路允许挖贴水的格,复核按这个算");
            }
            route = WalkFlatJumps(route);
            if (TrySlimeMount(player, route)) return;
            _path = route;
            NoteLegRoute(route);
            _index = 0;
            _step = null;
            _buildRetryIndex = -1;
            if (_path.Count == 0) { if (!NextLeg()) Finish("arrived", "", ArrivedNote); return; }
            _phase = Phase.Running;
            Publish("running");
        }

        // 超预算时搜索留下的是离目标最近的那段路。长路常常前面都通,只是最后一段没搜完(1101_041630:108 条边
        // 升了 93 行,离家 12 行时报失败,重发一遍结果一样)。走到头离目标近了,再搜就快了。
        // 路线要比现在离目标近,不然就是原地转;还不能执行的边截在它前面
        static IReadOnlyList<NavEdge> PartialRoute(SearchResult result)
        {
            if (result.Status is not (SearchStatus.BudgetExceeded or SearchStatus.MapIncomplete) || _partialLegs >= MaxPartialLegs) return null;
            var edges = result.Path.TakeWhile(e => EdgeExecs.Supported.Contains(e.Kind)).ToList();
            if (edges.Count == 0) return null;

            var end = edges[edges.Count - 1].To.Tile;
            int left = Math.Abs(end.X - Goal.X) + Math.Abs(end.Y - Goal.Y);
            int now = Math.Abs(_col - Goal.X) + Math.Abs(_row - Goal.Y);
            if (left >= now) return null;
            if (end == _lastPartialEnd) _samePartialEnd++;
            else { _lastPartialEnd = end; _samePartialEnd = 0; }
            // 第二次停在同一格:当这个航点到不了,交给走廊按 budget 重算(封航点周围那几格)。最后一段没有航点可换,照旧走
            if (_samePartialEnd >= 1 && _corridor != null && !_corridor.OnFinal)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 走半截又停在 ({end.X},{end.Y}),和上次一样,航点多半进不去,换航点");
                return null;
            }

            _partialLegs++;
            DiagLog.Write($"[nav2] #{_job.Id} 没搜到终点,先走 {edges.Count} 条边到 ({end.X},{end.Y}),离目标 {now}->{left} 第 {_partialLegs} 段");
            return edges;
        }

        static int _jtSeen;
        // 规划超过 1 秒就把每一轮(光走/只搭/挖/全动作…)的结果和耗时记进"规划完"那一行,看时间花在哪一轮
        const int SlowPlanTicks = 60;
        static readonly System.Collections.Concurrent.ConcurrentQueue<string> _passLog = new();
        static void NotePass(string line) { if (_passLog.Count < 24) _passLog.Enqueue(line); }

        // 【中途续算/重规划没路:站稳了从脚下重新算一次】(11-20 神庙):
        //   #1410 钩爪落地行不对重规划,从 (5024,1339) 展开 6 就 Exhausted(人还带着 -7.3 的横速、刚封了那条钩爪边);
        //   #1413 "先走 7 条边、从终点接着算",从斜井 (4972,1364) 续算展开 69 Exhausted。
        //   同一个地方新开一单 2~9 秒就到。所以续算/重规划报没路时先不判死:等人站稳(PoseRetryTicks),
        //   清掉这一趟封的边、快照从当前位置重抓,再算一次。每个位置只重来一次、每趟最多 3 次,防止原地兜圈
        static int _freshRetryJob = -1, _freshRetries;
        static TilePos _freshRetryAt;
        const int MaxFreshRetries = 3;
        static bool FreshRetry(Player player)
        {
            if (_job == null) return false;
            if (_freshRetryJob != _job.Id) { _freshRetryJob = _job.Id; _freshRetries = 0; _freshRetryAt = new TilePos(int.MinValue, int.MinValue); }
            var here = new TilePos(_col, _row);
            if (_freshRetries >= MaxFreshRetries || _freshRetryAt == here) return false;
            // 只有中途的规划才重来:开工第一次就没路(真到不了)照旧报失败
            bool midway = _leadRunning || _replans > 0 || _partialLegs > 0 || _index > 0 || Math.Abs(player.velocity.X) > 1f;
            if (!midway) return false;
            _freshRetries++;
            _freshRetryAt = here;
            DiagLog.Write($"[nav2] #{_job.Id} 中途规划没路(续算={_leadRunning} 重规划{_replans}次 横速{player.velocity.X:0.0}),站稳了从脚下 ({_col},{_row}) 重新算 {_freshRetries}/{MaxFreshRetries}");
            BlockedMoves.Clear();
            DropLead();
            _leadRunning = false;
            _phase = Phase.WaitGround;
            _poseWait = 1;
            return true;
        }

        static bool Incomplete(SearchResult result) => result.Status == SearchStatus.MapIncomplete
            || (result.Status == SearchStatus.BudgetExceeded && result.SawUnloadedSection);

        // 同一个站位最多挖几次压力板和刺。挖不掉(镐够不着、被别的占手)就照常报 bad_start,别一直挥。
        // 刺常是一排,比压力板给得多。人挪了位置(挖掉脚下的刺掉下去一层)就重新数:
        // 1105 新世界地牢 (247,1033)-(247,1047) 一整根隔行刺的竖井,一层挖两格掉两行,挖到第 8 格报 bad_start。
        // 一趟总数另有上限兜底,防止原地来回挖不完
        const int MaxPlateDigs = 8;
        const int MaxPlateDigsPerJob = 64;
        static int _plateDigs, _plateDigsTotal;
        static (int Col, int Row) _plateDigAt;
        // 11-27(bug 3):起点姿态那段"挖的那一镐还在挥就等"最多等这么久。以前只看 ItemUseCoordinator.IsActive,
        // 手被别的活占着(或那一单永远不结束)时 _poseWait 每次清回 1,永远报不出 bad_start,寻路一直 waiting
        static uint _poseDigAt;
        const int PoseDigHoldTicks = 240;

        static bool IsPlate(int type) => type is Terraria.ID.TileID.PressurePlates or Terraria.ID.TileID.WeightedPressurePlate
            || Terraria.ID.TileID.Sets.PressurePlate[type] != -1 || NavSnapshot.IsSpike(type);

        // 身体占的格和脚下那行里有压力板或刺就挖它。开挖了返回 true。
        // 【只挖碰着身子的,脚下先挖】人站在刺上每 40 帧挨一下(1105 地牢一下 41~55 血)。上一版从头顶那行扫起、
        // 身子周围 4x4 全挖,脚下扎人的那几格排在最后,站在刺上连挖 8 格被扎死。现在顺序:脚下 → 身子两侧 → 头顶
        static bool TouchingSpike(Player player)
        {
            int x0 = (int)((player.position.X - 1f) / NavUnits.TilePx), x1 = (int)((player.position.X + player.width + 1f) / NavUnits.TilePx);
            int y0 = (int)((player.position.Y - 1f) / NavUnits.TilePx), y1 = (int)((player.position.Y + player.height + 1f) / NavUnits.TilePx);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    if (Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && !Main.tile[x, y].IsActuated && NavSnapshot.IsSpike(Main.tile[x, y].TileType)) return true;
            return false;
        }

        static bool MinePlateUnder(Player player)
        {
            if (ItemUseCoordinator.IsActive) return false;
            if (_plateDigAt != (_col, _row)) { _plateDigAt = (_col, _row); _plateDigs = 0; }
            if (_plateDigs >= MaxPlateDigs || _plateDigsTotal >= MaxPlateDigsPerJob) return false;
            int left = (int)(player.position.X / NavUnits.TilePx), right = (int)((player.position.X + player.width - 1) / NavUnits.TilePx);
            // 碰撞箱外扩一像素才算碰着:原版贴着刺的侧面也扎
            int touchL = (int)((player.position.X - 1f) / NavUnits.TilePx), touchR = (int)((player.position.X + player.width + 1f) / NavUnits.TilePx);
            int top = (int)((player.position.Y - 1f) / NavUnits.TilePx);
            foreach (var (x, y) in TouchOrder(left, right, touchL, touchR, top, _row))
            {
                if (!Predicates.InBounds(x, y) || !Main.tile[x, y].HasTile || !IsPlate(Main.tile[x, y].TileType)) continue;
                int pick = ClearWay.PickSlot(player);
                if (pick < 0) return false;
                // 挖不动的跳过,挖下一格:1105 第三个世界地牢 (5850,1291) 那格刺上面摆着箱子,原版不让挖托着箱子的格,
                // 对着它连挥 3 次都没进度,人站在刺上一直挨扎,扎死了
                if (!DigTable.MineableWith(x, y, NavSnapshot.ProfileOf(player).PickPower)) continue;
                if (!Reach.CanMine(player, x, y)) return false;
                _plateDigs++;
                _plateDigsTotal++;
                _poseDigAt = Main.GameUpdateCount;
                ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = y, Slot = pick, Strict = true });
                DiagLog.Write($"[nav2] #{_job.Id} 站在{(NavSnapshot.IsSpike(Main.tile[x, y].TileType) ? "刺" : "压力板")}上没法规划,先挖掉({x},{y}) 第{_plateDigs}次");
                return true;
            }
            return false;
        }

        // 【陷在蜘蛛网里】(11-23 地下狩猎 (2348,851):人陷在一片网里,脚下 (2348,852) 是网,网算危险格,
        // 模型不认这个站姿,bad_start)。网不扎人,一挥就断:身子碰着的网(头顶往下)和脚下那行的网都砍掉,
        // 砍完掉下去再规划。和挖压力板共用次数上限,人挪了位置重新数
        static bool MineWebs(Player player, NavProfile profile)
        {
            if (ItemUseCoordinator.IsActive) return false;
            if (_plateDigAt != (_col, _row)) { _plateDigAt = (_col, _row); _plateDigs = 0; }
            if (_plateDigs >= MaxPlateDigs || _plateDigsTotal >= MaxPlateDigsPerJob) return false;
            int row = NavSnapshot.FeetRowOf(player);
            float slack = (profile.BodyCols * NavUnits.TilePx - profile.WidthPx) / 2f;
            int col = (int)MathF.Round((player.position.X - slack) / NavUnits.TilePx);
            // 碰撞箱碰着的列,加上 TryPoseOf 会试的站姿列(人没对齐时站姿列可能比碰撞箱宽一列)
            int x0 = Math.Min((int)((player.position.X - 1f) / NavUnits.TilePx), col - 1);
            int x1 = Math.Max((int)((player.position.X + player.width + 1f) / NavUnits.TilePx), col + profile.BodyCols);
            int top = Math.Min((int)((player.position.Y - 1f) / NavUnits.TilePx), row - profile.BodyRows + 1);
            // 先砍身子正中那几列(从头顶往下),最后砍脚下:砍了脚下的人就往下掉
            var order = Enumerable.Range(top, row - top + 2)
                .SelectMany(y => Enumerable.Range(x0, x1 - x0 + 1).Select(x => (X: x, Y: y)))
                .OrderBy(t => t.Y > row ? 1 : 0)
                .ThenBy(t => t.X >= col && t.X < col + profile.BodyCols ? 0 : 1)
                .ThenBy(t => t.Y);
            foreach (var (x, y) in order)
            {
                if (!Predicates.InBounds(x, y) || !Main.tile[x, y].HasTile || Main.tile[x, y].TileType != Terraria.ID.TileID.Cobweb) continue;
                // 狩猎禁挖区只管实心格(见 NavSnapshot 的 guarded),网照砍
                if (Blueprints.ProtectsFromNav(x, y) || !Reach.CanMine(player, x, y)) continue;
                int pick = ClearWay.PickSlot(player);
                if (pick < 0) return false;
                _plateDigs++;
                _plateDigsTotal++;
                _poseDigAt = Main.GameUpdateCount;
                ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = y, Slot = pick, Strict = true });
                DiagLog.Write($"[nav2] #{_job.Id} 陷在蜘蛛网里没法规划,先砍掉({x},{y}) 第{_plateDigs}次");
                return true;
            }
            return false;
        }

        // 【身子压着斜坡:跳开】(11-24 克文第 13 条,现场 20261123_224112:腐化沟里身子压着黑檀石斜坡 (4191,385) SlopeUpRight、
        // (4182,432) SlopeDownRight,模型认不出站姿,MineWedge 也帮不上(那几格读成 Unbreakable),寻路连报 4 次 bad_start,克站着不动)。
        // 玩家的做法是跳开:JumpCoordinator 往有地的那边小跳 2 列,同一个位置最多两次,再规划
        static (int, int) _slopeHopAt = (-1, -1);
        static int _slopeHops;
        // 【原地小跳别等成死循环】(11-27 bug 3,现场 20261126_220640 #395、220642 #245):这里和 StepToStand 以前用 JumpCoordinator.Start,
        // 它要在起跳点先把横速跑满才按跳(站着原地凑不齐),起跳后也不自己结束;这两处见 IsActive 就 return true → 起点姿态那段每次 _poseWait=1,
        // 永远到不了 MaxPoseWaitTicks 报 bad_start,寻路一直 waiting(克 /nav2 #395 等了几分钟,鱼神庙模式 80 秒没动一步)。
        // 现在用 StartHop(站着就跳、落地/90 帧自己结束),这里再兜一层:我们发的小跳 2 秒还没完就停掉它,不是我们发的不等
        static uint _hopAt;
        const int HopWaitTicks = 120;
        static bool HopBusy()
        {
            if (!JumpCoordinator.IsActive) return false;
            if (_hopAt != 0 && Main.GameUpdateCount - _hopAt <= HopWaitTicks) return true;
            if (_hopAt != 0)
            {
                JumpCoordinator.Stop();
                DiagLog.Write($"[nav2] #{_job?.Id} 原地小跳 {HopWaitTicks} 帧还没跳完,停掉接着规划");
            }
            _hopAt = 0;
            return false;
        }
        static void StartHopFromHere(bool right, float toX)
        {
            JumpCoordinator.StartHop(right, toX);
            _hopAt = Main.GameUpdateCount;
            if (_hopAt == 0) _hopAt = 1;
            _hopsThisJob++;
        }
        // 一趟最多原地小跳几次:同一位置的次数(_slopeHops/_steps)人一挪就清零,两格之间来回跳会没完
        static int _hopJobId = -1, _hopsThisJob;
        const int MaxHopsPerJob = 6;
        static bool HopBudgetSpent()
        {
            if (_job == null) return true;
            if (_hopJobId != _job.Id) { _hopJobId = _job.Id; _hopsThisJob = 0; }
            return _hopsThisJob >= MaxHopsPerJob;
        }
        static bool SlopeHop(Player player)
        {
            if (HopBusy()) return true;
            if (player.velocity.Y != 0f || player.pulley || player.grappling[0] >= 0 || player.mount.Active) return false;
            if (HopBudgetSpent()) return false;   // 11-27
            if (_slopeHopAt != (_col, _row)) { _slopeHopAt = (_col, _row); _slopeHops = 0; }
            if (_slopeHops >= 2) return false;
            int x0 = (int)(player.position.X / 16f), x1 = (int)((player.position.X + player.width - 1) / 16f);
            int y0 = (int)(player.position.Y / 16f), y1 = (int)((player.position.Y + player.height - 1) / 16f);
            int sx = -1;
            for (int x = x0 - 1; x <= x1 + 1 && sx < 0; x++)
                for (int y = y0; y <= y1; y++)
                {
                    if (!Predicates.InBounds(x, y)) continue;
                    var t = Main.tile[x, y];
                    if (t.HasUnactuatedTile && Main.tileSolid[t.TileType] && (t.Slope != Terraria.ID.SlopeType.Solid || t.IsHalfBlock)) { sx = x; break; }
                }
            if (sx < 0) return false;
            int cx = (int)(player.Center.X / 16f), feet = y1;
            bool Ground(int c) => Predicates.InBounds(c, feet + 1) && Main.tile[c, feet + 1].HasUnactuatedTile && (Main.tileSolid[Main.tile[c, feet + 1].TileType] || Main.tileSolidTop[Main.tile[c, feet + 1].TileType]);
            int dir = sx >= cx ? -1 : 1;
            if (!Ground(cx + dir * 2) && Ground(cx - dir * 2)) dir = -dir;
            _slopeHops++;
            StartHopFromHere(dir > 0, player.Center.X + dir * 32f);   // 11-27:原地小跳(旧 Start 站着起不了跳)
            DiagLog.Write($"[nav2] #{_job.Id} 身子压着斜坡 ({sx},{y0}..{y1}) 没有站姿:往{(dir > 0 ? "右" : "左")}跳开 2 格再规划 第{_slopeHops}次");
            return true;
        }

        // 【起点站不住:就近跳到一个能站的格】(11-25/26 P0-1:站在微光液面/花盆上、水里漂着、半空挂着,模型认不出站姿,
        // 以前等满 60 帧就报 bad_start,挖矿连 6 次 start_unstable 收工)。左右 8 列、上下 3 行里找一个模型认可的站姿(CanOccupy),
        // 中间经过的格不能是危险格(微光、岩浆),离人最近的那个;朝它跳过去(JumpCoordinator,跳的时候按住方向),落地再规划。
        // 同一个位置最多跳 2 次,还不行照旧报 bad_start
        static (int, int) _stepAt;
        static int _steps;
        static bool StepToStand(Player player, in GridOverlay world, NavProfile profile)
        {
            if (HopBusy()) return true;   // 11-27:见 HopBusy
            if (player.pulley || player.grappling[0] >= 0 || player.mount.Active) return false;
            if (HopBudgetSpent()) return false;   // 11-27
            if (_stepAt != (_col, _row)) { _stepAt = (_col, _row); _steps = 0; }
            if (_steps >= 2) return false;
            int row = NavSnapshot.FeetRowOf(player);
            float slack = (profile.BodyCols * NavUnits.TilePx - profile.WidthPx) / 2f;
            int col = (int)MathF.Round((player.position.X - slack) / NavUnits.TilePx);
            int bestX = int.MinValue, bestY = 0, bestD = int.MaxValue;
            for (int dx = -8; dx <= 8; dx++)
                for (int dy = -3; dy <= 3; dy++)
                {
                    int x = col + dx, y = row + dy;
                    if (dx == 0 && dy == 0) continue;
                    if (!world.CanOccupy(x, y, profile.BodyCols, profile.BodyRows)) continue;
                    // 中间那段身子扫过的格不能是危险格(免得朝微光湖里跳)
                    bool safe = true;
                    int step = Math.Sign(dx);
                    for (int cx = col; safe && cx != x; cx += step == 0 ? 1 : step)
                    {
                        if (step == 0) break;
                        for (int ry = Math.Min(row, y) - profile.BodyRows; ry <= Math.Max(row, y) && safe; ry++)
                            if (world[cx, ry].Has(GridOverlay.BodyUnsafe)) safe = false;
                    }
                    if (!safe) continue;
                    int d = Math.Abs(dx) * 2 + Math.Abs(dy) + (dy < 0 ? 1 : 0);
                    if (d < bestD) { bestD = d; bestX = x; bestY = y; }
                }
            if (bestX == int.MinValue) return false;
            _steps++;
            float toX = bestX * NavUnits.TilePx + profile.BodyCols * NavUnits.TilePx / 2f;
            bool right = toX >= player.Center.X;
            StartHopFromHere(right, toX);   // 11-27:原地小跳(旧 Start 站着起不了跳、也不自己结束)
            DiagLog.Write($"[nav2] #{_job.Id} 起点 ({col},{row}) 没有站姿(wet={player.wet} 水上漂={player.waterWalk || player.waterWalk2} vy={player.velocity.Y:0.00}):"
                + $"朝最近能站的 ({bestX},{bestY}) 跳过去再规划 第{_steps}次");
            return true;
        }

        // 【卡在方块中间】(9.6,11-06 凌晨砸祭坛:人卡在两块土中间 (3658,564),一直报 bad_start 不动,手动按左才出来)。
        // 模型要身子 2×3 格都不压方块、脚下有东西踩。人现在这一列和左右各一列,哪个站姿要挖的格最少(都挖得动、够得着、
        // 不在蓝图保护区里、脚下踩得住)就挖那几格,挖完再规划。和挖压力板共用次数上限,挖不出来照旧报 bad_start
        static bool MineWedge(Player player, in GridOverlay world, NavProfile profile)
        {
            if (ItemUseCoordinator.IsActive) return false;
            if (_plateDigAt != (_col, _row)) { _plateDigAt = (_col, _row); _plateDigs = 0; }
            if (_plateDigs >= MaxPlateDigs || _plateDigsTotal >= MaxPlateDigsPerJob) return false;
            int pick = ClearWay.PickSlot(player);
            if (pick < 0) return false;
            int row = NavSnapshot.FeetRowOf(player);
            float slack = (profile.BodyCols * NavUnits.TilePx - profile.WidthPx) / 2f;
            int col = (int)MathF.Round((player.position.X - slack) / NavUnits.TilePx);
            List<(int X, int Y)> best = null;
            foreach (int x in new[] { col, col - 1, col + 1 })
            {
                var cells = new List<(int, int)>();
                bool ok = true, supported = false;
                for (int c = x; c < x + profile.BodyCols && ok; c++)
                {
                    supported |= world[c, row + 1].IsSupport;
                    if (world[c, row + 1].Has(GridOverlay.BodyUnsafe)) ok = false;
                    for (int r = row - profile.BodyRows + 1; r <= row && ok; r++)
                    {
                        if (!world[c, r].Has(GridOverlay.BodyBlocking)) continue;
                        if (world[c, r].Has(NavCellFlags.Unknown) || Blueprints.ProtectsFromNav(c, r) || !Predicates.InBounds(c, r)
                            // 11-27(bug 3):快照里是实心、世界里那格却没方块(神庙模式围栏把没墙的空格当实心):挖不出东西,别对着空格挖 8 次
                            || !Main.tile[c, r].HasTile
                            || _job.Guard != null && _job.Guard.Forbids(c, r)   // 地下狩猎的禁挖区(11-19)
                            || !DigTable.MineableWith(c, r, profile.PickPower) || !Reach.CanMine(player, c, r)) { ok = false; break; }
                        cells.Add((c, r));
                    }
                }
                if (!ok || !supported || cells.Count == 0) continue;
                if (best == null || cells.Count < best.Count) best = cells;
            }
            if (best == null) return false;
            // 先挖头顶那行(挖完不会让人往下掉)
            var (tx, ty) = best.OrderBy(t => t.Y).First();
            _plateDigs++;
            _plateDigsTotal++;
            _poseDigAt = Main.GameUpdateCount;
            ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = tx, TargetWy = ty, Slot = pick, Strict = true });
            DiagLog.Write($"[nav2] #{_job.Id} 卡在方块中间没法规划(要挖 {best.Count} 格),先挖({tx},{ty}) 第{_plateDigs}次");
            return true;
        }

        // 【站在刺柱上】脚下的刺下面 3 行内还有刺,或者 3 行内没有落脚的地方:挖掉它只会掉到下一格刺上、一路往下挖
        // (1105 三次被扎死都是这样:隔行一格刺的竖井,挖一格掉两行又站在刺上,(669,1056)→(669,1066)、(1189,1228)→(1189,1234))。
        // 这时不挖脚下:把脚下这几格刺当成普通实心块规划,让路线从旁边、上面出去。规划器不会把落脚点选在刺上,
        // 不会规划成往下挖进下一格刺。普通的"站在一格刺上、下面就是地"还是照旧先挖掉(规则 4)
        // 起步把脚下的刺当实心块规划时换掉的那几格,第一条边复核要照样换(见 BeginEdge)。新规划清掉
        static List<(int X, int Y, NavCell Cell)> _startPatch;

        // 同一个站位这样规划过 MaxSpikeStarts 次人还在原地(没走出去),就别再试了,退回挖脚下:
        // 宁可往下掉一层,也不能站在刺上一直重规划挨扎
        const int MaxSpikeStarts = 2;
        static (int Col, int Row) _spikeStartAt = (-1, -1);
        static int _spikeStarts;

        static bool SpikeStartAllowed()
        {
            if (_spikeStartAt != (_col, _row)) { _spikeStartAt = (_col, _row); _spikeStarts = 0; }
            if (_spikeStarts >= MaxSpikeStarts)
            {
                if (_spikeStarts == MaxSpikeStarts) DiagLog.Write($"[nav2] #{_job.Id} 刺柱上 ({_col},{_row}) 从旁边出去试了 {_spikeStarts} 次没走成,退回挖脚下");
                _spikeStarts++;
                return false;
            }
            _spikeStarts++;
            return true;
        }

        static bool SpikeColumnStart(Player player, GridView view, NavProfile profile, out GridView patched, out AnchorPose start,
            out List<(int X, int Y, NavCell Cell)> changes)
        {
            patched = null;
            start = default;
            changes = null;
            int left = (int)(player.position.X / NavUnits.TilePx), right = (int)((player.position.X + player.width - 1) / NavUnits.TilePx);
            var under = new List<(int X, int Y, NavCell Cell)>();
            bool column = false;
            for (int x = left; x <= right; x++)
            {
                var cell = view[x, _row + 1];
                if (!cell.Has(NavCellFlags.Spike)) continue;
                under.Add((x, _row + 1, new NavCell((cell.Flags & ~(NavCellFlags.Spike | NavCellFlags.Hazard)) | NavCellFlags.Solid,
                    cell.MineTicks, cell.LiquidAmount, cell.Shape)));
                bool landing = false;
                for (int dy = 2; dy <= 4 && !landing && !column; dy++)
                {
                    var below = view[x, _row + dy];
                    if (below.Has(NavCellFlags.Spike | NavCellFlags.Hazard)) column = true;
                    else if (below.IsSupport) landing = true;
                }
                if (!landing) column = true;
            }
            if (under.Count == 0 || !column) return false;
            patched = view.WithCells(under);
            if (!NavSnapshot.TryPoseOf(player, new GridOverlay(patched), profile, out start)) return false;
            changes = under;
            DiagLog.Write($"[nav2] #{_job.Id} 站在刺柱上 ({_col},{_row}):脚下的刺挖了只会掉到下面的刺上,不挖,当实心块规划从旁边/上面出去");
            return true;
        }

        static IEnumerable<(int X, int Y)> TouchOrder(int left, int right, int touchL, int touchR, int top, int feet)
        {
            for (int x = left; x <= right; x++) yield return (x, feet + 1);
            for (int y = feet; y >= top; y--)
            {
                if (touchL < left) yield return (touchL, y);
                if (touchR > right) yield return (touchR, y);
            }
            if (touchL < left) yield return (touchL, feet + 1);
            if (touchR > right) yield return (touchR, feet + 1);
            for (int x = left; x <= right; x++) yield return (x, top);
        }

        // 一趟最多挖几块裂砖。挖完还是没路就照常报 no_route
        const int MaxCrackedDigs = 6;
        static int _crackedDigs;

        // 身体周围(头顶两行、两侧三列、脚下三行)够得着的裂砖挖一块。离身子近的先挖,头顶那几行优先 ---
        // 卡住的多半是头顶那块(1105 (384,559) 顶住人往右迈)。开挖了返回 true
        static bool DigCrackedNear(Player player)
        {
            if (_crackedDigs >= MaxCrackedDigs || ItemUseCoordinator.IsActive) return false;
            int pick = ClearWay.PickSlot(player);
            if (pick < 0) return false;
            int left = (int)(player.position.X / NavUnits.TilePx), right = (int)((player.position.X + player.width - 1) / NavUnits.TilePx);
            int top = (int)(player.position.Y / NavUnits.TilePx);
            float cx = player.Center.X / NavUnits.TilePx, cy = player.Center.Y / NavUnits.TilePx;
            int bx = -1, by = -1;
            float best = float.MaxValue;
            for (int y = top - 2; y <= _row + 3; y++)
                for (int x = left - 3; x <= right + 3; x++)
                {
                    if (!Predicates.InBounds(x, y)) continue;
                    var tile = Main.tile[x, y];
                    if (!tile.HasTile || tile.IsActuated || !DigTable.IsCracked(tile.TileType) || !Reach.CanMine(player, x, y)) continue;
                    float d = (x + 0.5f - cx) * (x + 0.5f - cx) + (y + 0.5f - cy) * (y + 0.5f - cy) - (y < _row - 1 ? 4f : 0f);
                    if (d < best) { best = d; bx = x; by = y; }
                }
            if (bx < 0) return false;
            _crackedDigs++;
            ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = bx, TargetWy = by, Slot = pick, Strict = true });
            DiagLog.Write($"[nav2] #{_job.Id} 没路,先挖身边的裂砖({bx},{by}) 第{_crackedDigs}次");
            return true;
        }

        // 同一行上跳 4 格以上:走路本该更便宜,记下第一处为什么走不过去。每次规划只记一条
        const int FlatJumpCols = 4;
        static void LogFlatJump(IReadOnlyList<NavEdge> path)
        {
            if (_view == null) return;
            foreach (var edge in path)
            {
                if (edge.Kind != EdgeKind.Jump || edge.From.Kind != PoseKind.Ground || edge.To.Tile.Y != edge.From.Tile.Y
                    || Math.Abs(edge.To.Tile.X - edge.From.Tile.X) < FlatJumpCols) continue;
                string why = NavSnapshot.WhyNoWalk(_view, edge.From.Tile, edge.To.Tile, edge.BodyCols, edge.BodyRows);
                DiagLog.Write($"[nav2] #{_job.Id} 平地跳 ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) 不走的原因:{why}");
                return;
            }
        }

        // 【平地跳换成走路】(11-14 主播:"跳到前面但是人物跳过了,就会回头走回目标点,再往前跳跃")。
        // 规划器是加权贪心搜索:一条跳 38 格的边一下离目标很近,展开 3 个节点就返回,不和走路比价;
        // 而平地起跳要先往回助跑 4 格(run=4),落地冲过航点再倒回来,下一段又往回助跑。Test2 出生点→渔场 6 段全是这样。
        // 同一行起落、这一行一路走得通(WhyNoWalk)、不挖不搭的跳,换成一格一格走:没有助跑、不回头,速度一路带着
        const string WalkOk = "这一行一路走得通,是代价选了跳";
        static IReadOnlyList<NavEdge> WalkFlatJumps(IReadOnlyList<NavEdge> route)
        {
            if (_view == null || route == null || route.Count == 0) return route;
            List<NavEdge> outList = null;
            int ticks = Math.Max(1, (int)MathF.Round(NavUnits.TilePx / _profile.GroundSpeed));
            int replaced = 0;
            for (int i = 0; i < route.Count; i++)
            {
                var e = route[i];
                bool flat = e.Kind == EdgeKind.Jump && e.From.Kind == PoseKind.Ground && e.To.Kind == PoseKind.Ground
                    && e.To.Tile.Y == e.From.Tile.Y && Math.Abs(e.To.Tile.X - e.From.Tile.X) >= FlatJumpCols
                    && (e.Edits == null || e.Edits.Length == 0)
                    // 冲刺跳(11-16)不换:就是为了平地上比走快一倍,不往回助跑,落地刹车和冷却都算在模型里
                    && !(e.Jump is { DashAt: > 0, RunUpTiles: 0 })
                    && NavSnapshot.WhyNoWalk(_view, e.From.Tile, e.To.Tile, e.BodyCols, e.BodyRows) == WalkOk;
                if (!flat) { outList?.Add(e); continue; }
                outList ??= route.Take(i).ToList();
                int dir = Math.Sign(e.To.Tile.X - e.From.Tile.X), y = e.From.Tile.Y;
                for (int x = e.From.Tile.X; x != e.To.Tile.X; x += dir)
                {
                    var to = AnchorPose.OnGround(x + dir, y);
                    outList.Add(new NavEdge
                    {
                        Kind = EdgeKind.Walk, From = AnchorPose.OnGround(x, y), To = to, Ticks = ticks,
                        Consumption = ResourceVector.Empty, Events = new[] { new CostEvent(CostEventKind.Ticks, ticks) },
                        Edits = Array.Empty<TileEdit>(), FeetRows = new[] { y, y }, MinY = y, MaxY = y,
                        Require = Array.Empty<CellExpect>(), Post = new Postcondition(to, Array.Empty<CellExpect>()),
                        BodyCols = e.BodyCols, BodyRows = e.BodyRows
                    });
                }
                replaced++;
            }
            if (outList == null) return route;
            DiagLog.Write($"[nav2] #{_job.Id} 平地跳 {replaced} 处换成走路,路线 {RouteShape(outList)}");
            return outList;
        }

        // 路线由哪些动作组成,相邻同类合成一段
        static string RouteShape(IReadOnlyList<NavEdge> path)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < path.Count;)
            {
                int run = i;
                while (run < path.Count && path[run].Kind == path[i].Kind) run++;
                sb.Append(path[i].Kind).Append('x').Append(run - i).Append(' ');
                i = run;
            }
            return sb.ToString();
        }

        // 【goal_blocked 说要几镐力】(11-20 联机第六天 C-神庙砖:寻路站位压着神庙砖只回"挖不动",不说要镐力 210)。
        // 目标身体那几格(左右各 1 列、往上 3 行)里要镐力最高、身上的镐又挖不动的那格,用 PickNeed.Explain 说清楚;都挖得动/不是镐力问题返回空串
        static string PickHint()
        {
            var p = Main.LocalPlayer;
            if (p == null) return "";
            int bestNeed = 0, bx = 0, by = 0;
            for (int x = Goal.X - 1; x <= Goal.X + 1; x++)
                for (int y = Goal.Y - 3; y <= Goal.Y; y++)
                {
                    int need = global::AiTerra.PickNeed.MinPick(x, y);
                    if (need > bestNeed) { bestNeed = need; bx = x; by = y; }
                }
            if (bestNeed <= 0) return "";
            int slot = global::AiTerra.ClearWay.PickSlot(p);
            int have = slot >= 0 ? p.inventory[slot].pick : 0;
            return have >= bestNeed ? "" : ";" + global::AiTerra.PickNeed.Explain(p, bx, by);
        }

        static void FinishUnplanned(RoutePlan plan)
        {
            string needs = string.Join(",", plan.Needs);
            if (plan.Needs.Count > 0) { Finish("failed", "not_supported", "这条路要用还没实现的动作", needs); return; }
            string hint = plan.StandRow is { } row && row != Goal.Y ? $"。gy 是脚所在行,这一列能站的是 {row}" : "";
            // 12-02 bug 8:目标压着/隔着 1.4.5 不可破坏墙(双地牢封锁墙)时说清楚,不是镐力问题
            hint += global::AiTerra.UnbreakableWall.NavHint(Goal.X, Goal.Y);
            if (plan.GoalBlocked) { Finish("failed", "goal_blocked", "身体要占的格挖不动:上面压着树或箱子,或者镐不够硬" + PickHint() + hint); return; }
            if (plan.WaterBlocked) { Finish("failed", "water_blocked", "当前路线无法保持身体离水至少2格;普通导航不会放宽这个间隔"); return; }
            var status = Incomplete(plan.Result) ? SearchStatus.MapIncomplete : plan.Result.Status;
            // 【近目标搜不出来,用走廊再算一次】(11-26 直播档撒旦座子 (3596,219) 底下的洞:洞顶第 220 行是整排蓝图保护的平台地板,
            // 去 14 格外的平台站位,局部窗口里根本没有出口,每次 12 秒 budget;近目标又从不开走廊,人就一直困着)。
            // 走廊看整片地图、知道穿不过保护地板(CorridorPlanner.WallCross),会从洞穴绕出去。每趟只试一次
            if (status is SearchStatus.BudgetExceeded or SearchStatus.MapIncomplete && _corridor == null && !_forceCorridor
                && _job != null && _job.Corridor && CorridorAuto && !_job.Surface)
            {
                _forceCorridor = true;
                _windowRetries = 0;
                DiagLog.Write($"[nav2] #{_job.Id} 近目标局部规划 {status} 没搜到,改用走廊看整片地图再算一次(出口可能在窗口外)");
                _corridorLegNeeded = true;
                _phase = Phase.WaitGround;
                return;
            }
            if (status == SearchStatus.Exhausted && _rejectedByLiveWater)
            {
                Finish("failed", "water_blocked", "实际碰撞箱触及水体2格间隔，重规划未找到安全替代路线");
                return;
            }
            string reason = status switch
            {
                SearchStatus.BudgetExceeded => "budget",
                SearchStatus.MapIncomplete => "map_incomplete",
                SearchStatus.ExecutionMismatch => "bad_start",
                SearchStatus.Cancelled => "requested",
                _ => "no_route"
            };
            // 单机没有未加载区块,这时只是快照窗口外的路没搜
            string detail = status switch
            {
                SearchStatus.MapIncomplete => _snapshotHasUnknown ? $"扩大快照{_windowRetries}次后仍有未同步区块;未知格保持不可通行" : $"扩大快照{_windowRetries}次后仍触及窗口边界,范围外的通道尚未搜索",
                SearchStatus.BudgetExceeded => plan.TimedOut
                    ? $"本轮规划达到 {RoutePlanner.MaxPlanSeconds} 秒上限，尚未找到完整路线"
                    : $"搜了 {plan.Result.Expanded} 个节点还没找到路,不代表到不了",
                _ => plan.Result.Status.ToString()
            };
            Finish(plan.Result.Status == SearchStatus.Cancelled ? "cancelled" : "failed", reason, detail + hint);
        }

        // 只在脚踏实地时让路:空中松手也改变不了落点,不如把这条边跑完。
        // 任务优先级由 SetControls 统一处理;这里只处理实际的控制权冲突。
        static string YieldReason(Player player)
        {
            return AxisLock.Take(Owner, Axes, () => IsActive) ? null : "axis:" + AxisLock.Held(Ax.Move);
        }

        static void TickPaused(Player player)
        {
            string reason = YieldReason(player);
            if (reason != null)
            {
                if (reason != _pause) { _pause = reason; Publish("paused"); }
                return;
            }
            // 让路期间人被挪走了,原路线作废,不算失败
            DiagLog.Write($"[nav2] #{_job.Id} 接着走,重新规划");
            _bkCause = "让路后";
            _pause = null;
            _phase = Phase.WaitGround;
            Publish("waiting");
        }

        static bool TickRunning(Player player)
        {
            var body = NavSnapshot.BodyOf(player);
            // 水里起跳那条边(JumpPrim.Swim)规划时就允许贴着水飞(主播 11-08 定"飞越水面不限,只管落点"):
            // 11-09 测试存档游出水坑往右飞,掠过 (1870,753) 一个 3 格小水洼,半空被这里打断重规划,从水洼边绕了 42 条边
            // 跳/飞/钩在空中时也不查:规划器只管落点不贴水(主播 11-08 "飞越水面不限")
            bool swimEdge = _step?.Edge.Jump?.Swim == true || _step?.Edge.Kind is EdgeKind.Jump or EdgeKind.Grapple;
            if (!_job.IgnoreWater && _waterSafeReached && !swimEdge && NavSnapshot.WaterNearBody(player))
            {
                if (body.Grounded) player.velocity.X = 0;
                // The measured body is already inside the margin. Let the new route
                // recover to dry ground and enforce the margin again once it does.
                _waterSafeReached = false;
                ReplanForWater("水体或位置变化:身体距离水不足2格");
                return false;
            }
            if (!NavSnapshot.WaterNearBody(player)) _waterSafeReached = true;
            if (body.Grounded)
            {
                string reason = YieldReason(player);
                if (reason != null)
                {
                    DiagLog.Write($"[nav2] #{_job.Id} 让路 {reason}");
                    _step?.Abort();
                    _step = null;
                    AxisLock.Release(Owner);
                    _pause = reason;
                    _phase = Phase.Paused;
                    Publish("paused");
                    return false;
                }
            }

            // 战斗拿着手时这条边挖不了,原地等它打完。不走 _step.Tick:45 帧没进展就判卡住,白吃一次重规划。
            // 等够上限(怪打不死)就照常往下走,让卡住判定收场,不能一直站着
            if (body.Grounded && NeedsHand && Combat.HoldsHand && _handWait < MaxHandWaitTicks)
            {
                _handWait++;
                player.controlLeft = player.controlRight = false;
                player.controlJump = player.controlDown = player.controlUp = false;
                Publish("running");
                return true;
            }

            var keys = default(ExecKeys);
            // 上一条边结束的同一 tick 接下一条,跑动中间不能漏一帧按键
            for (int turn = 0; turn <= _path.Count; turn++)
            {
                if (_step == null && !BeginEdge(body)) return false;

                var status = _step.Tick(body, ref keys);
                if (_step.Edge.Kind is EdgeKind.Jump or EdgeKind.Grapple && _jumpTrace.Length < MaxTraceChars)
                    _jumpTrace.Append(' ').Append(body.Left.ToString("0.0")).Append(',').Append(body.Bottom.ToString("0.0"))
                        .Append(',').Append(body.Vx.ToString("0.00")).Append(',').Append(body.Vy.ToString("0.00"))
                        .Append(body.Grounded ? "g" : "").Append(keys.Left ? "L" : "").Append(keys.Right ? "R" : "").Append(keys.Jump ? "J" : "").Append(keys.Hook ? "H" : "").Append(body.Hooked ? "h" : "");
                if (status == ExecStatus.Running) break;
                if (status == ExecStatus.NotSupported)
                {
                    Finish("failed", "not_supported", $"边 {_index} 是 {_step.Edge.Kind}", _step.Edge.Kind.ToString());
                    return false;
                }
                if (status == ExecStatus.Failed)
                {
                    var edge = _step.Edge;
                    if (edge.Kind == EdgeKind.Grapple) ReleaseOurHook($"钩爪边失败 {_step.Why}");
                    var stepUp = edge.Kind == EdgeKind.StepUp ? edge
                        : edge.Kind == EdgeKind.Walk && _index > 0 && _path[_index - 1].Kind == EdgeKind.StepUp
                            ? _path[_index - 1] : null;
                    bool fellBack = stepUp != null && body.Grounded && body.FeetRow == stepUp.From.Tile.Y
                        && MathF.Abs(body.Left - AlignedLeft(stepUp.From.Tile.X)) <= OffRouteSlackPx;
                    if (fellBack)
                        BlockedMoves.Add((stepUp.Kind, stepUp.From.Tile, stepUp.To.Tile));
                    NoteFailedMove(edge);
                    if (edge.Kind is EdgeKind.Jump or EdgeKind.Grapple)
                        DiagLog.Write($"[nav2] #{_job.Id} 跳的实况 ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y})"
                            + (edge.Grapple is { } gp
                                ? $" 模型:钩({gp.Hook.X},{gp.Hook.Y}){(gp.HookHalf ? "半砖" : "")} 瞄({gp.AimX:0},{gp.AimY:0}) 挂 left={gp.HangLeft:0.0} 脚底={gp.HangTop + _profile.HeightPx:0.0}"
                                  + $" hold={gp.ReleaseHold}{(gp.ReleaseExtraAt > 0 ? $" 二段跳@{gp.ReleaseExtraAt}" : "")} steer={gp.Steer}/{gp.SteerDelay}/{gp.SteerTicks} 空中{gp.AirTicks}t 最高脚行={gp.ApexRow} 落({gp.LandCol},{gp.LandRow})"
                                : "")
                            // 二段跳/飞毯这类长跳(11-14):带上原语参数和模型每 6 帧的左缘(相对起跳),和实况对着看
                            + (edge.Jump is { FastAir: true } jp
                                ? $" 模型:hold={jp.HoldTicks} 复按@{jp.ReflapAt}+{jp.ReflapHold} steer={jp.Steer}/{jp.SteerDelay}/{jp.SteerTicks} 跑{jp.RunUpTiles} 计划{jp.Ticks}t"
                                  + $" 连接器{jp.Controls?.Length ?? 0}帧 水{(jp.Swim ? 1 : 0)} 砸冰{(jp.BreaksIce ? 1 : 0)} 最高{jp.ApexRow} 左缘每6帧:"
                                  + string.Join(",", JumpTable.TrackFor(_profile, jp, jp.Ticks + 30).Where((_, i) => i % 6 == 0).Select(v => v.ToString("0")))
                                : "")
                            + $" 每帧 左px,脚底px,vx,vy:{_jumpTrace}");
                    Replan($"{(fellBack ? "stepup_blocked" : edge.Kind.ToString())}: {_step.Why} {Scene(body)}");
                    return false;
                }

                if (!EdgeArrived(body)) return false;
                keys = default;
                // Expose an atomic edge boundary before starting the next jump or construction action.
                // 战斗拿着手时照明借不到,这里停下只会每条边断一帧
                if (AutoLighting.CanBorrowNow && body.Grounded && !Combat.HoldsHand) break;
            }

            if (!_job.IgnoreWater && _waterSafeReached && body.Grounded && _step?.Edge.Jump?.Swim != true)
            {
                float lookX = keys.Right ? MathF.Max(player.velocity.X, _profile.MaxRunSpeed)
                    : keys.Left ? MathF.Min(player.velocity.X, -_profile.MaxRunSpeed) : player.velocity.X;
                if (NavSnapshot.WaterNearBody(player, lookX))
                {
                    player.velocity.X = 0;
                    ReplanForWater("继续移动会进入水体2格间隔");
                    return false;
                }
            }
            player.controlLeft = keys.Left;
            player.controlRight = keys.Right;
            player.controlJump = keys.Jump;
            player.controlDown = keys.Down;
            player.controlUp = keys.Up;
            if (keys.Mount)
            {
                // 骑蜂边:直接上/下蜜蜂坐骑(护目镜可能在背包里,坐骑栏被走位换成了史莱姆鞍)
                if (player.mount.Active) player.mount.Dismount(player);
                else if (player.mount.CanMount(Terraria.ID.MountID.Bee, player)) player.mount.SetMount(Terraria.ID.MountID.Bee, player);
                DiagLog.Write($"[nav2] 骑蜂边:{(player.mount.Active ? $"骑上 {player.mount.Type}" : "下坐骑")} 高{player.height} 飞行时间{player.mount.FlyTime}");
            }
            if (keys.Dash != 0 && !DashGuard.Request(player, keys.Dash, "寻路冲刺边")) DiagLog.Write($"[nav2] 冲刺没冲出去:冷却{player.dashDelay} 钩{player.grapCount} 坐骑{player.mount.Active}");
            ApplyHook(player, keys);
            // 空中出意外(撞到没算到的岩石、被打飞)正往岩浆里掉:接管按键飞起来,这条边作废,落到安全地再重新规划
            if (!body.Grounded && _step != null && LavaGuard.Apply(player, "执行边", _step.Edge.To.Tile.Y))
            {
                if (_step != null) { NoteFailedMove(_step.Edge); Replan($"lava_guard: {_step?.Edge.Kind} 途中下面是岩浆,作废"); }
                return true;
            }
            // 这几种边就是要离地或松手,落点模型核过。走路不算:走着悬空了是模型错了,正该拦
            if (_step?.Edge.Kind is EdgeKind.Fall or EdgeKind.Drop or EdgeKind.RopeGrab or EdgeKind.RopeExit or EdgeKind.RopeDown or EdgeKind.RopeUp or EdgeKind.Grapple)
                FallGuard.Trust();
            UseHand(player, keys);
            Publish("running");
            return true;
        }

        // 钩爪边:按下钩爪键那一 tick 鼠标对着钩点。按住不放(原版 releaseHook 为真才发射,按住不会重打);
        // 不是钩爪边就不碰 controlHook
        static void ApplyHook(Player player, in ExecKeys keys)
        {
            if (_step?.Edge.Kind != EdgeKind.Grapple)
            {
                _hookHeld = false;
                return;
            }
            // 挂在台子侧面按跳:原版(GrappleMovement)要这一帧的拉力 velocity.Y 恰好是 0 才给一跳,否则只是松手往下掉。
            // 贴着墙时横向被挡,竖直每帧只走剩余距离的一部分,无限逼近钩点高度却到不了 0
            // (11-07 测试存档逐帧:-0.91、-0.36、-0.14…最后 -0.00x,按跳只松了手)。差不到半像素就吸到同高,和模型一致
            if (keys.Jump && player.grappling[0] >= 0)
            {
                // 挂着好几个钩头(多钩类连钩)时拉向它们的平均高度
                float hy = 0f;
                int n = 0;
                for (int gi = 0; gi < player.grapCount && gi < player.grappling.Length; gi++)
                {
                    if (player.grappling[gi] < 0) continue;
                    var proj = Main.projectile[player.grappling[gi]];
                    hy += proj.position.Y + proj.height / 2f;
                    n++;
                }
                if (n == 0) { var p0 = Main.projectile[player.grappling[0]]; hy = p0.position.Y + p0.height / 2f; n = 1; }
                hy /= n;
                if (MathF.Abs(hy - player.Center.Y) < 0.5f) player.position.Y = hy - player.height / 2f;
            }
            if (keys.Hook)
            {
                Cursor.AimPx(keys.HookX, keys.HookY);
                _ourHook = true;
                if (!_hookHeld) player.releaseHook = true;
                player.controlHook = true;
                _hookHeld = true;
            }
            else
            {
                player.controlHook = false;
                _hookHeld = false;
            }
        }

        // 放东西、挖和挥武器抢同一只手,只在要用的 tick 才拿 Use,用完马上还给战斗
        static void UseHand(Player player, in ExecKeys keys)
        {
            var tile = keys.Place ?? keys.Mine;
            if (tile == null)
            {
                if (AxisLock.Has(Owner, Ax.Use))
                {
                    AxisLock.Release(Owner);
                    AxisLock.Take(Owner, Axes, () => IsActive);
                }
                return;
            }

            // 11-24 克文第 15b 条:要挖的格头顶是会掉的沙子,先把沙子换成土/石再挖(SandSwap)
            if (keys.Place == null && !keys.MineWithAxe && SandSwap(player, tile.Value.X, tile.Value.Y) is { } swap)
            {
                int bslot = PlaceAction.HomeInHotbar(swap.item.ToString());
                if (bslot >= 0 && AxisLock.Take(Owner, Axes | Ax.Use, () => IsActive))
                {
                    Cursor.AimTile(swap.x, swap.y);
                    player.selectedItem = bslot;
                    if (player.itemTime == 0) player.controlUseItem = true;
                    return;
                }
            }
            int slot = keys.Place != null ? PlaceAction.HomeInHotbar(keys.PlaceItem.ToString())
                : keys.MineWithAxe ? AxeSlot(player)
                : ClearWay.PickSlot(player);
            if (slot < 0 || !AxisLock.Take(Owner, Axes | Ax.Use, () => IsActive)) return;
            if (keys.Place != null) NavScaffold.Watch(tile.Value.X, tile.Value.Y, player.inventory[slot], _job?.Id ?? 0);   // 垫的每一块都记账
            Cursor.AimTile(tile.Value.X, tile.Value.Y);
            player.selectedItem = slot;
            if (player.itemTime == 0) player.controlUseItem = true;
        }

        // 【挖格前先换掉头顶的沙子】(11-24 主播补充,克文第 15b 条:地下寻路、挖井、挖矿顺带挖路挖到会下落的沙子(沙块、泥沙、各种群系沙),
        // 头顶的沙一直往下塌,挖一格塌一片,人在原地耗很久,被埋/被怪打大概率死,地下沙漠一带最严重)。主播的办法:挖之前先把头顶的沙换成不会掉的方块。
        // 用原版"替换方块":手拿土/石对着有方块的格按使用键,原版自己挖掉旧的放上新的(Player.PlaceThing_TryReplacingTiles)。
        // 原版的限制(PlaceThing_CheckSpecificValidtyCaseForBlockSwap):把会掉的换成不会掉的时,镐力不到 110、这格上面又是会掉的,就不让换 ——
        // 所以一串沙子只能从最上面那格往下换。这里找要挖那格头顶这一串会掉的方块里,原版允许换、又够得着的最上面那格,一帧换一格;
        // 换不了(够不着、身上没土石、试了 SwapMaxTicks 帧没换成)就照常挖。返回要对着放的格和用哪种方块,不用换返回 null
        const int SwapMaxTicks = 45, SwapColumnMax = 8;
        static (int x, int y) _swapCell = (-1, -1);
        static int _swapTicks;
        static readonly HashSet<(int, int)> _swapGaveUp = new();
        static (int x, int y, int item)? SandSwap(Player p, int x, int y)
        {
            if (!SandSwapEnabled || !Predicates.InBounds(x, y - 1)) return null;
            static bool Falls(int cx, int cy) => Predicates.InBounds(cx, cy) && Main.tile[cx, cy].HasUnactuatedTile && Terraria.ID.TileID.Sets.Falling[Main.tile[cx, cy].TileType];
            if (!Falls(x, y - 1)) return null;
            int pick = ClearWay.PickSlot(p) is int ps and >= 0 ? p.inventory[ps].pick : 0;
            // 这一串最上面那格往下找第一格原版让换的:上面不是会掉的(或者镐力 >= 110)
            int top = y - 1;
            while (top - 1 > y - 1 - SwapColumnMax && Falls(x, top - 1)) top--;
            int target = pick >= 110 ? y - 1 : top;
            if (Falls(x, target - 1) && pick < 110) return null;   // 一串太长(>8 格)顶上还是沙:换不了
            if (_swapGaveUp.Contains((x, target)) || Blueprints.ProtectsFromNav(x, target)) return null;
            int block = Unstick.BlockItem(p);
            if (block <= 0) return null;
            var bitem = Terraria.ID.ContentSamples.ItemsByType[block];
            if (!Reach.CanPlaceWith(p, x, target, bitem)) return null;
            if (_swapCell != (x, target)) { _swapCell = (x, target); _swapTicks = 0; DiagLog.Write($"[nav2] 要挖 ({x},{y}),头顶 ({x},{target}) 是会掉的 {Main.tile[x, target].TileType},先换成 {bitem.Name}"); }
            if (++_swapTicks > SwapMaxTicks) { _swapGaveUp.Add((x, target)); DiagLog.Write($"[nav2] ({x},{target}) 换了 {SwapMaxTicks} 帧没换成,照常挖"); return null; }
            return (x, target, block);
        }
        // /nav_caps {"sand_swap":false} 可关
        public static bool SandSwapEnabled = true;

        static int AxeSlot(Player player)
        {
            int slot = -1, best = 0;
            for (int i = 0; i < player.inventory.Length; i++)
            {
                var item = player.inventory[i];
                if (item != null && !item.IsAir && item.axe > best) { best = item.axe; slot = i; }
            }
            return PlaceAction.HomeSlot(slot);
        }

        // 边开始前对照真实世界复核一次,路线是几秒前的快照算的
        static bool BeginEdge(in BodyState body)
        {
            // 走廊段末尾:预先算好下一段、走到拼接点就换路线(LegSplice.cs)
            TickSplice(Main.LocalPlayer, body);
            var edge = _path[_index];
            var next = _index + 1 < _path.Count ? _path[_index + 1] : null;
            _legRunOn = false;
            if (next == null && LegRunOn(edge) is { } runOn) { next = runOn; _legRunOn = true; }
            if (SlimeDismountFor(edge) || ChilletDismountFor(edge)) { Replan($"下坐骑去 {edge.Kind}"); return false; }
            // 同一条掉落边掉下去又回到上面 LoopEdgeMax 次:拉黑换路(NavRunner.LoopGuard.cs,12-01)
            if (LoopEdgeBlocked(edge)) { Replan($"{edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) 兜圈拉黑,换路"); return false; }

            // 【钩跑隔一会儿再试】(11-22)巡航只在每段开头试一次,段间衔接(LegSplice)不试;钩跑一段常因为怪、陡坡提前收尾,
            // 落地后剩下的路就全成了走路(测试起伏地表 300 格只钩了开头 60 帧)。走路/跳的边开工前,隔 SprintRetryTicks 帧再试一次
            if (TrySprintAgain(edge)) return false;

            // 【连着施工前先试飞】接下来要连着铺桥/垫方块跳/垫柱子 BuildRunMin 条以上,有翅膀就从这儿先试一次巡航,飞得了就不铺了。
            // 巡航只在每段开头试过一次,那时人可能还在窄道里飞不起来;走出来到了空洞边上,nav2 照样一格格铺
            // (11-09 测试:丛林地下空洞上铺 25 格平台桥,主播:"人物不知道为什么开始搭建方块")
            if (edge.Kind is EdgeKind.Bridge or EdgeKind.PlaceJump or EdgeKind.PillarUp && (_buildRetryIndex < 0 || _index - _buildRetryIndex >= BuildRetryGap))
            {
                _buildRetryIndex = _index;
                int run = 0;
                for (int k = _index; k < _path.Count && _path[k].Kind is EdgeKind.Bridge or EdgeKind.PlaceJump or EdgeKind.PillarUp or EdgeKind.Walk or EdgeKind.Jump; k++)
                    if (_path[k].Kind is EdgeKind.Bridge or EdgeKind.PlaceJump or EdgeKind.PillarUp) run++;
                var pl = Main.LocalPlayer;
                // 原地飞不起来就顺带找起飞点(一段一次):找到了改道先去那儿,到了再飞(主播:"能不搭方块就不搭方块")
                var before = _takeoff;
                if (run >= BuildRunMin && (_corridor is { } cr ? cr.RideHere == null && TryBeginCruise(pl) : TryBeginSurfaceCruise(pl)))
                {
                    DiagLog.Write($"[nav2] #{_job.Id} 前面要施工 {run} 条边,改成飞过去");
                    return false;
                }
                if (_takeoff is { } tk && before == null)
                {
                    Replan($"前面要施工 {run} 条边,先去起飞点 ({tk.X},{tk.Y})");
                    return false;
                }
            }

            if (EdgeExecs.Supported.Contains(edge.Kind))
            {
                var live = new GridOverlay(NavSnapshot.Around(edge));
                // 起步站在刺柱上、规划时把脚下的刺当实心块了:第一条边复核也照这样换,不然真实世界里脚下是刺,
                // 起点站不住,前置永远不成立(1105 (1287,1235) 同一条 Jump 前置不成立 6 次,人站在刺上被扎死)
                if (_index == 0 && _startPatch != null)
                    foreach (var (px, py, pc) in _startPatch)
                        if (live.View.Contains(px, py)) live = live.With(px, py, pc);
                if (!_job.IgnoreWater && !WaterClearance.Near(live, edge.From.Tile.X, edge.From.Tile.Y, _profile.BodyCols, _profile.BodyRows)
                    && WaterClearance.EdgeNear(live, edge, _profile))
                {
                    Replan("水体变化:下一段不能保持2格间隔");
                    return false;
                }
                if (!edge.PreconditionsHold(live, NavSnapshot.StockOf(Main.LocalPlayer), _profile))
                {
                    NoteFailedMove(edge);
                    Replan($"{edge.Kind}: 前置不成立 {Scene(body)} 原因:{edge.WhyNot(live, NavSnapshot.StockOf(Main.LocalPlayer), _profile)}");   // 原因 11-23 寻路校准会话加
                    return false;
                }
                if (!AtStart(edge, body))
                {
                    Replan($"{edge.Kind}: 人不在起点 {Scene(body)}");
                    return false;
                }
            }

            // 【蜂蜜里的边放宽超时】(11-19 #20 测试:蜂蜜池底挖路 "MineForward: timeout ticks=237 limit=236",重规划还是同一条)。
            // 泡在蜂蜜里位移 ×0.25、站在蜂蜜块上跑速 ×0.25,边的耗时是按干地算的,超时按 4 倍放宽
            var lp = Main.LocalPlayer;
            int slow = lp != null && (lp.honeyWet || lp.sticky || HoneyAlong(lp, edge)) ? 4 : 1;
            _step = new EdgeStep(edge, next, body, _profile, World, EdgeExecs.RunEnd(_path,_index), slow, EdgeExecs.CarryAfter(_path, _index));
            _hurts.Clear();
            _jumpTrace.Clear();
            _handWait = 0;
            return true;
        }

        // 【走廊航点不停】(11-14 主播:"接着修停顿")。走廊每段的最后一条走路边后面没有边,执行器当终点刹车停稳,
        // 下一段从静止起步:Test2 出生点→渔场 345 行平路每 40 列停一下。下一个航点在同一方向、前面那格走得通时,
        // 给它补一条"同方向再走一格"的后续边(只用来判"接着走、不刹车",不执行),验收也按中途边算
        static bool _legRunOn;
        static NavEdge LegRunOn(NavEdge edge)
        {
            if (_corridor is not { } run || run.OnFinal || run.RideHere != null || run.Index + 1 >= run.Waypoints.Count) return null;
            if (edge.Kind is not (EdgeKind.Walk or EdgeKind.StepUp) || edge.To.Kind != PoseKind.Ground || _view == null) return null;
            int dir = Math.Sign(edge.To.Tile.X - edge.From.Tile.X);
            var after = run.Waypoints[run.Index + 1];
            if (dir == 0 || Math.Sign(after.X - edge.To.Tile.X) != dir) return null;
            int x = edge.To.Tile.X + dir, y = edge.To.Tile.Y;
            if (!_view.Contains(x, y) || !new GridOverlay(_view).Walkable(x, y, edge.BodyCols, edge.BodyRows)) return null;
            var to = AnchorPose.OnGround(x, y);
            return new NavEdge
            {
                Kind = EdgeKind.Walk, From = edge.To, To = to, Ticks = 1, Consumption = ResourceVector.Empty,
                Events = Array.Empty<CostEvent>(), Edits = Array.Empty<TileEdit>(), FeetRows = new[] { y, y }, MinY = y, MaxY = y,
                Require = Array.Empty<CellExpect>(), Post = new Postcondition(to, Array.Empty<CellExpect>()),
                BodyCols = edge.BodyCols, BodyRows = edge.BodyRows
            };
        }

        // 这条边从人身边到落点(身子 + 脚下一行,左右各多一列)碰不碰蜂蜜/蜂蜜块(11-19 #20,放宽超时用)。
        // 原版 sticky 只看脚下正中那一格,人半个身子踩在蜂蜜块上照样被粘(StickyMovement 看贴着身子的蜂蜜块)
        static bool HoneyAlong(Player p, NavEdge edge)
        {
            int x0 = Math.Min((int)(p.position.X / 16f), edge.To.Tile.X) - 1;
            int x1 = Math.Max((int)((p.position.X + p.width) / 16f), edge.To.Tile.X + 1) + 1;
            int y0 = Math.Min((int)(p.position.Y / 16f), edge.To.Tile.Y - 2);
            int y1 = Math.Max(NavSnapshot.FeetRowOf(p), edge.To.Tile.Y) + 1;
            if (x1 - x0 > 40 || y1 - y0 > 40) return false;   // 长跳/长飞不管
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    if (!Predicates.InBounds(x, y)) continue;
                    var t = Main.tile[x, y];
                    if (t.LiquidAmount > 0 && t.LiquidType == Terraria.ID.LiquidID.Honey) return true;
                    if (t.HasTile && t.TileType == Terraria.ID.TileID.HoneyBlock) return true;
                }
            return false;
        }

        static bool AtStart(NavEdge edge, in BodyState body) => edge.From.Kind == PoseKind.Rope
            ? body.OnRope && MathF.Abs(body.FeetRow - edge.From.Tile.Y) <= 1
            : (body.FeetRow == edge.From.Tile.Y
                // 走路/掉落边起点在斜坡平台上被抬高一行(见 EdgeExecs.SlopeLifted)
                || edge.Kind is EdgeKind.Walk or EdgeKind.Fall or EdgeKind.Drop && EdgeExecs.SlopeLifted(World, body, edge.From.Tile.Y, _profile.WidthPx))
              && MathF.Abs(body.Left - AlignedLeft(edge.From.Tile.X)) <= OffRouteSlackPx;

        // 执行器报完成之后再独立验收一次,验收的是真实玩家,不是模型
        // 人已经过了这一段的航点(往这条边的方向),而且下一个航点也在这个方向上、高低差不远:不必回去够航点
        static bool PassedLegEnd(NavEdge edge, in BodyState body)
        {
            if (_corridor is not { } run || run.OnFinal || run.RideHere != null || run.FloatHere != null) return false;
            int dir = Math.Sign(edge.To.Tile.X - edge.From.Tile.X);
            if (dir == 0 || !body.Grounded) return false;
            var wp = run.Waypoint;
            var nx = run.Waypoints[run.Index + 1];
            if (Math.Sign(nx.X - wp.X) != dir) return false;
            int col = (int)((body.Left + _profile.WidthPx / 2f) / NavUnits.TilePx);
            return (col - wp.X) * dir >= 0 && Math.Abs(body.FeetRow - wp.Y) <= CorridorLegRadius;
        }

        static bool EdgeArrived(in BodyState body)
        {
            var edge = _step.Edge;
            // 冲刺跳冲过头了:不算失败、不拉黑,从这里重算后面的路(往前有进展,重规划计数会清零)
            if (_step.Overshot)
            {
                // 冲过了这一段的航点、下一个航点还在前面(11-23 主播:"骑疾旋鼬老是回头"):当这一段到了,直接接下一段。
                // 以前照旧拿身后的航点重算,冲撞跳每次多冲 1.6~1.8 格,一趟西线 5 次往回走 2~5 格
                if (PassedLegEnd(edge, body))
                {
                    DiagLog.Write($"[nav2] #{_job.Id} 冲刺跳冲过了航点 ({_corridor.Waypoint.X},{_corridor.Waypoint.Y}),不回头,接下一段");
                    _step?.Abort(); _step = null; DropPre();
                    if (NextLeg()) return false;
                }
                Replan($"冲刺跳冲过头 {(body.Left - AlignedLeft(edge.To.Tile.X)) / NavUnits.TilePx:0.0} 格,从这里接着算");
                return false;
            }
            // 挂着挖按真实挂点现算过口子(GrappleExec.Adapt,11-23 钩跑会话 B):落点本来就和计划不同,不算失败、不拉黑,从这里重算
            if (_step.HangAdapted && !body.OnRope && body.Grounded && body.FeetRow != edge.To.Tile.Y)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 边 {_index + 1}/{_path.Count} {edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) 现算过口子 实际 {_step.Ticks}t {_step.Why}");
                Replan($"挂着挖现算过口子,落在行 {body.FeetRow},从这里接着算");
                return false;
            }
            bool last = _index + 1 == _path.Count;
            // 走廊段末尾补了后续边(LegRunOn)的,验收按中途边的宽松标准;走完了照样接下一段
            bool strict = last && !_legRunOn;
            // 挂绳的行是名义值:抓住时人在哪就是哪,后面的爬绳自己会调到位
            bool hanging = edge.To.Kind == PoseKind.Rope;
            float offset = hanging ? 0f : MathF.Abs(body.Left - AlignedLeft(edge.To.Tile.X));
            bool onPose = hanging
                ? body.OnRope && MathF.Abs(body.FeetRow - edge.To.Tile.Y) <= 1
                : !body.OnRope && (body.FeetRow == edge.To.Tile.Y
                    // 中途连着跑的走路边跑过斜坡平台被抬高一行(见 EdgeExecs.SlopeLifted)
                    || !strict && edge.Kind == EdgeKind.Walk && EdgeExecs.SlopeLifted(World, body, edge.To.Tile.Y, _profile.WidthPx));
            // 下一条是同方向的冲刺跳:往前 DashLeadPx 以内都算到了(冲刺跳能边跑边起跳,见 ExecBase.DashLeadPx)
            int edgeDir = Math.Sign(edge.To.Tile.X - edge.From.Tile.X);
            // 带速起跳(11-23)同理:跑着过起跳点就跳,往前一点不碍事。
            // 跳/下台阶落地往前冲了一点、下一条接着往同方向走(11-23 主播"地势不平还是有回头"):也按这个放宽,不走回来
            var nextEdge = _index + 1 < _path.Count ? _path[_index + 1] : null;
            bool runsOnNext = nextEdge != null && edge.Kind is EdgeKind.Jump or EdgeKind.Fall
                && nextEdge.Kind is EdgeKind.Walk or EdgeKind.StepUp or EdgeKind.Fall && Math.Sign(nextEdge.To.Tile.X - nextEdge.From.Tile.X) == edgeDir;
            bool dashNext = !strict && edgeDir != 0 && nextEdge != null
                && (ExecBase.IsMovingDashStart(nextEdge, edgeDir) || ExecBase.IsCarryStart(nextEdge, edgeDir) || runsOnNext)
                && (body.Left - AlignedLeft(edge.To.Tile.X)) * edgeDir > 0;
            if (!onPose || offset > (strict ? ArriveSlackPx : dashNext ? ExecBase.DashLeadPx : PassSlackPx))
            {
                if (edge.Kind == EdgeKind.StepUp && body.Grounded && body.FeetRow == edge.From.Tile.Y)
                {
                    BlockedMoves.Add((edge.Kind, edge.From.Tile, edge.To.Tile));
                    Replan($"stepup_blocked: {Scene(body)}");
                    return false;
                }
                NoteFailedMove(edge);
                Replan($"{edge.Kind}: 验收没过 offset={offset:0.0} {Scene(body)}");
                return false;
            }

            DiagLog.Write($"[nav2] #{_job.Id} 边 {_index + 1}/{_path.Count} {edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) 完成 计划 {edge.Ticks}t 实际 {_step.Ticks}t {_step.Why}");
            if (edge.TilesCleared > 0) { DugCells += edge.TilesCleared; TotalDugCells += edge.TilesCleared; }
            // 地下狩猎自查:挖掉的格在不在禁挖区(出生点/晶塔/微光/蓝图这些按位置的;特殊方块挖掉以后看不出来)。在的话记一条,方便查漏
            if (_job.Guard is { } dgd && edge.Edits is { Length: > 0 })
                foreach (var ed in edge.Edits)
                    if (ed.Kind == EditKind.Clear && dgd.Why(ed.Tile.X, ed.Tile.Y) is { } bad)
                        DiagLog.Write($"[nav2] #{_job.Id} 地下狩猎挖进了禁挖区!({ed.Tile.X},{ed.Tile.Y}) {bad}");
            if (edge.Kind == EdgeKind.Grapple) _ourHook = false;   // 按跳时原版已经松了钩
            if (edge.Kind == EdgeKind.Grapple)
                DiagLog.Write($"[nav2] #{_job.Id} 钩的实况{(edge.Grapple.Lead is { } gl ? $" 连钩({edge.Grapple.HookChainNote()}) 第一钩=({gl.Hook.X},{gl.Hook.Y}) 瞄({gl.AimX:0},{gl.AimY:0}) 挂 left={gl.HangLeft:0.0} 脚底={gl.HangTop + _profile.HeightPx:0.0}" : "")} hook=({edge.Grapple.Hook.X},{edge.Grapple.Hook.Y}) aim=({edge.Grapple.AimX:0},{edge.Grapple.AimY:0}) hold={edge.Grapple.ReleaseHold} steer={edge.Grapple.Steer} delay={edge.Grapple.SteerDelay} 每帧 左px,脚底px,vx,vy:{_jumpTrace}");
            // 翅膀飞行边(11-07 新加)成功也记一份逐帧实况,拿来对模型
            if (edge.Kind == EdgeKind.Jump && edge.Jump != null && edge.Jump.FastAir)
                DiagLog.Write($"[nav2] #{_job.Id} 飞的实况{(edge.Jump.Swim ? " 水里起跳" : "")} hold={edge.Jump.HoldTicks}{(edge.Jump.ReflapAt > 0 ? $" 复飞@{edge.Jump.ReflapAt}+{edge.Jump.ReflapHold}" : "")}{(edge.Jump.Controls != null ? $" 连接器 按键{string.Concat(System.Linq.Enumerable.Select(edge.Jump.Controls, c => (char)('0' + c)))}" : "")} steer={edge.Jump.Steer} delay={edge.Jump.SteerDelay} ticks={edge.Jump.SteerTicks} 每帧 左px,脚底px,vx,vy:{_jumpTrace}");
            NoteBacktrack(edge, _index == 0);
            NoteLoopEdgeDone(edge);
            _step = null;
            _index++;
            if (!last) return true;

            if (_partial && _leadRunning)
            {
                // 先走的几步走完了:整条路(从这里算的)出来了就接着走,没出来就站这儿等它
                _partial = false;
                _leadRunning = false;
                _phase = Phase.Planning;
                Publish("planning");
                return false;
            }
            if (_partial)
            {
                _partial = false;
                _phase = Phase.WaitGround;
                Publish("waiting");
                return false;
            }
            if (NextLeg()) return false;
            Finish("arrived", "", ArrivedNote);
            return false;
        }

        static string ArrivedNote => !_job.Shore ? ""
            : Predicates.InBounds(_requested.X, _requested.Y) && Main.tile[_requested.X, _requested.Y].LiquidAmount > 0 && Main.tile[_requested.X, _requested.Y].LiquidType == Terraria.ID.LiquidID.Shimmer
                ? $"目标在微光里,停在最近的岸上 ({Goal.X},{Goal.Y})。别下去(会穿过方块往下沉);转换物品直接 /shimmer,岸边 8 格内就行"
                : $"目标在水里,停在最近的岸上 ({Goal.X},{Goal.Y}),下水用 tb_dive";

        static void ReplanForWater(string why)
        {
            if (_step?.Edge is { } edge)
                BlockedMoves.Add((edge.Kind, edge.From.Tile, edge.To.Tile));
            _rejectedByLiveWater = true;
            Replan(why);
        }

        // 这条边执行期间挨的打。落点对不上时一起记进日志:是被刺、被箭射偏的,还是动作本身没做对,一眼看得出
        // (1103 地牢竖井同一跳连掉 6 次 10 行,血一路掉,原来的日志看不出原因)
        static readonly StringBuilder _hurts = new();

        // 跳跃这条边每一帧的实况。没落到位时整段写进日志,拿去和离线模拟逐帧对
        // (1103 地牢 (5983,740) 那一跳离线怎么跑都上得去,实机连掉 5 次)
        static readonly StringBuilder _jumpTrace = new();
        const int MaxTraceChars = 6000;

        public static void NoteHurt(Player.HurtInfo info)
        {
            if (_phase == Phase.Idle || _hurts.Length > 200) return;
            var src = info.DamageSource;
            string who = src.SourceNPCIndex >= 0 && src.SourceNPCIndex < Main.maxNPCs ? Main.npc[src.SourceNPCIndex].TypeName
                : src.SourceProjectileType > 0 ? "弹幕" + Lang.GetProjectileName(src.SourceProjectileType).Value
                : src.SourceOtherIndex >= 0 ? "环境" + src.SourceOtherIndex : "?";
            _hurts.Append(' ').Append(who).Append('-').Append(info.Damage);
        }

        // 【骑史莱姆】(11-14 主播:"寻路用史莱姆坐骑跳很高")。骑鞍竖直位移是速度的 2 倍,起跳每帧 15.7px 连 13 帧(11-14 实测),
        // 平地一跳约 22 格高,平时 5.01×15 只有 6 格。没翅膀、坐骑栏是史莱姆鞍、这趟路线要搭方块/垫柱子/挖着往上时:
        // 骑上去重新规划一次(骑着的人物参数见 NavSnapshot.ProfileOf)。每趟只试一次;骑上以后要爬绳、甩钩爪的边先下坐骑
        // (原版骑着不能抓绳,甩钩爪会自动下坐骑);到了终点下坐骑。/nav_caps {"slime":false} 关
        static bool _slimeTried, _slimeMounted;
        static bool TrySlimeMount(Player player, IReadOnlyList<NavEdge> route)
        {
            if (_slimeTried || !NavSnapshot.UseSlime || player.mount.Active || _profile.HasWings || player.velocity.Y != 0f || player.wet) return false;
            if (!route.Any(e => e.Kind is EdgeKind.PillarUp or EdgeKind.MineUp or EdgeKind.Bridge or EdgeKind.PlaceJump or EdgeKind.MineStairUp)) return false;
            if (!NavSnapshot.HasSlimeSaddle(player) || !player.mount.CanMount(Terraria.ID.MountID.Slime, player)) return false;
            _slimeTried = true;
            player.QuickMount();
            if (!player.mount.Active) { DiagLog.Write($"[nav2] #{_job.Id} 想骑史莱姆没骑上"); return false; }
            _slimeMounted = true;
            DiagLog.Write($"[nav2] #{_job.Id} 路线要搭/挖着往上({RouteShape(route)}),骑上史莱姆重新规划(跳得高)");
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        // 骑着时这条边要抓绳/甩钩爪:先下坐骑,按不骑重新规划
        static bool SlimeDismountFor(NavEdge edge)
        {
            var p = Main.LocalPlayer;
            if (!p.mount.Active || p.mount.Type != Terraria.ID.MountID.Slime) return false;
            if (edge.Kind is not (EdgeKind.RopeGrab or EdgeKind.RopeClimb or EdgeKind.RopeDown or EdgeKind.RopeUp or EdgeKind.RopeExit or EdgeKind.Grapple)) return false;
            p.QuickMount();
            DiagLog.Write($"[nav2] #{_job.Id} 骑着史莱姆遇到 {edge.Kind},先下坐骑重新规划");
            return true;
        }


        // 【到了走廊航点就下史莱姆】(11-17 主播:"为什么会一路骑着史莱姆")。骑上是因为那一段要挖着/搭着往上,
        // 以前要到整趟结束才下来:后面几百列一直骑着,骑着不能骑蜂巡航、不能冲刺和甩钩爪,只能走和挖。
        // 现在每到一个航点(包括提前拼接)就下来,下一段真要往上挖/搭再骑
        static void SlimeOffAtLeg()
        {
            if (!_slimeMounted) return;
            var p = Main.LocalPlayer;
            if (p != null && p.mount.Active && p.mount.Type == Terraria.ID.MountID.Slime && p.velocity.Y == 0f)
            {
                p.QuickMount();
                DiagLog.Write($"[nav2] #{_job.Id} 到了走廊航点,下史莱姆(下一段要往上挖/搭再骑)");
            }
            _slimeMounted = false;
            _slimeTried = false;
        }
        static void SlimeDismountAtEnd()
        {
            var p = Main.LocalPlayer;
            if (_slimeMounted && p != null && p.mount.Active && p.mount.Type == Terraria.ID.MountID.Slime) p.QuickMount();
            _slimeMounted = false;
        }

        static void Replan(string why)
        {
            if (_hurts.Length > 0) why += " 这条边上挨打:" + _hurts;
            var body = NavSnapshot.BodyOf(Main.LocalPlayer);
            int left = Math.Abs((int)(body.Left / NavUnits.TilePx) - Goal.X) + Math.Abs(body.FeetRow - Goal.Y);
            if (left <= _nearest - ReplanProgressCells) { _nearest = left; _replans = 0; }
            DiagLog.Write($"[nav2] #{_job.Id} 重规划 {_replans + 1}/{MaxReplans}: {why}");
            _bkCause = "重规划";
            DropPre();
            _step?.Abort();
            _step = null;
            if (++_replans > MaxReplans) { Finish("failed", "execution_mismatch", why); return; }
            _phase = Phase.WaitGround;
            Publish("waiting");
        }

        static void Finish(string state, string reason, string detail = "", string needs = "")
        {
            if (_job == null) return;
            // 到了起飞点(或者普通到达),空中目标还没经过:飞过去,飞完再报到
            // 走到井口/井底了,目标在绳上:抓绳滑过去,滑完再报到(TryRopeTarget 远的那种)
            if (state == "arrived" && _phase != Phase.Ride && BeginPendingRope(Main.LocalPlayer)) return;
            if (state == "arrived" && _phase != Phase.AirPass && BeginAirFlight(Main.LocalPlayer)) return;
            if (state == "arrived" && _airTarget is { } airT && !_airDone)
                detail = (string.IsNullOrEmpty(detail) ? "" : detail + ";") + $"目标 ({airT.X},{airT.Y}) 在空中,没飞过去,停在 ({_col},{_row})";
            if (state == "arrived" && _airNote != null) detail = (string.IsNullOrEmpty(detail) ? "" : detail + ";") + _airNote;
            // 【差一两格算不出最后一步:就算到了】(11-23 大师档 鱼 #457/#459:人已经走到离目标 1 格,最后一段 12 秒 budget,
            // 规划各轮都是 MapIncomplete 证明不了没路,白等 12 秒再报失败)。只给"去附近"的目标,施工要的精确站位照旧
            if (state == "failed" && reason is "budget" or "no_route" && CloseEnough(out var closeNote))
            {
                DiagLog.Write($"[nav2] #{_job.Id} {reason} 但{closeNote},按到了算");
                state = "arrived"; reason = ""; detail = closeNote;
            }
            if (state == "failed" && CorridorRetry(reason, detail)) return;
            // 镐力不够:有粘性炸弹就先炸开路再接着走(11-22,见 NavRunner.Blast.cs)
            if (TryBlast(state, reason, detail)) return;
            detail = BlastNote(detail);
            ReleaseOurHook($"任务结束 {state} {reason}");
            SlimeDismountAtEnd();
            ChilletAtEnd();
            if (Main.LocalPlayer is { } bp && bp.mount.Active && (bp.mount.Type is Terraria.ID.MountID.Bee or Terraria.ID.MountID.QueenSlime || NavSnapshot.IsBroomType(bp.mount.Type) && !global::AiTerra.BroomRide.Holding && !NavSnapshot.UseBroom)) _beeLand = true;
            // 飞行坐骑模式:骑着飞的这一趟停了(到了/取消/失败)也不下坐骑,交给 BroomRide 记着
            if (NavSnapshot.UseBroom && Main.LocalPlayer is { } bp2 && bp2.mount.Active && NavSnapshot.IsBroomType(bp2.mount.Type)) global::AiTerra.BroomRide.Adopt(bp2);
            if (state == "failed" && _corridor is { } cr) detail = (detail ?? "") + $";走廊 第{cr.Index + 1}/{cr.Waypoints.Count}段 重算{cr.Replans}次";
            _step?.Abort();
            _step = null;
            _ride = null;
            _float?.Dismount(Main.LocalPlayer); _float = null;
            _cruise = null; _beeCruise = null; DropHookSprint();
            _air = null;
            DropLead();
            _savedPath = null;
            _takeoff = null;
            _cancel?.Cancel();
            DropCorridorBuild($"任务结束 {state} {reason}");
            AxisLock.Release(Owner);
            _phase = Phase.Idle;
            _pause = null;
            _lastFinishTick = Main.GameUpdateCount; _lastFinishAt = (_col, _row);   // 给下一趟带拉黑的边用(ResetFailedMoves)
            DropPre();
            SpeedLogEnd(state);
            DiagLog.Write($"[nav2] #{_job.Id} 结束 {state} {reason} {detail}");
            if (_job.Guard is { } dg) DiagLog.Write($"[nav2] #{_job.Id} 地下狩猎这一趟挖了 {DugCells}/{_job.DigCap} 格,快照里累计标成禁挖 {dg.MarkedCells} 格({dg.MarkedLine()})");
            if (BacktrackSummary() is { Length: > 0 } bks) DiagLog.Write($"[nav2] #{_job.Id} {bks}");
            var goal = ReportGoal;
            Volatile.Write(ref _report, new Report(_job.Id, state, reason, detail ?? "", null,
                _index, _path.Count, "", 0f, goal.X, goal.Y, _col, _row, _replans, needs){Requested=_requested,Surface=_job.Surface,Destination=_job.Destination,
                CorridorLeg=_corridor?.Index+1??0,CorridorLegs=_corridor?.Waypoints.Count??0,Waypoint=_corridor?.Waypoint,CorridorReplans=_corridor?.Replans??0});
            RecedingNav.Nav2Finished(_job.Id, state, reason, detail, goal.X, goal.Y);
        }

        static void Publish(string state)
        {
            var edge = _step?.Edge ?? (_index < _path.Count ? _path[_index] : null);
            var goal = ReportGoal;
            Volatile.Write(ref _report, new Report(_job.Id, state, "", "", _pause,
                _index, _path.Count, edge?.Kind.ToString() ?? (_ride != null ? "RopeRide" : _float != null ? "SlimeFloat" : _cruise != null ? "Cruise" : _beeCruise != null ? "BeeCruise" : _hookSprint != null ? "HookSprint" : _air != null ? "AirPass" : ""), _step?.Progress ?? 0f,
                goal.X, goal.Y, _col, _row, _replans, ""){Requested=_requested,Surface=_job.Surface,Destination=_job.Destination,
                CorridorLeg=_corridor?.Index+1??0,CorridorLegs=_corridor?.Waypoints.Count??0,Waypoint=_corridor?.Waypoint,CorridorReplans=_corridor?.Replans??0});
        }

        static float AlignedLeft(int col) =>
            col * NavUnits.TilePx + (_profile.BodyCols * NavUnits.TilePx - _profile.WidthPx) / 2f;

        // 失败现场:光说 stuck 没法查,要有人在哪、速度多少、走到第几条边
        static string Scene(in BodyState body) => string.Create(CultureInfo.InvariantCulture,
            $"边 {_index + 1}/{_path.Count} 人 left={body.Left:0.#} bottom={body.Bottom:0.#} row={body.FeetRow} v=({body.Vx:0.##},{body.Vy:0.##}) ground={body.Grounded} rope={body.OnRope}");

        public static string StatusJson(int? id = null)
        {
            var r = Volatile.Read(ref _report);
            if (id.HasValue && _suspended is { } sj && sj.Id == id.Value && _suspendedReport is { } sr) r = sr;
            else if (id.HasValue && _dropped is { } dr && dr.Id == id.Value && (r == null || r.Id != id.Value)) r = dr;
            if (r == null) return "{\"ok\":true,\"id\":0,\"state\":\"idle\",\"paused\":false}";
            if (id.HasValue && id.Value != r.Id)
                return "{\"ok\":false,\"id\":" + id.Value + ",\"state\":\"superseded\",\"paused\":false}";

            string pause = r.Pause;
            bool live = r.State is "waiting" or "planning" or "running" or "paused";
            if (pause == null && live && Main.gamePaused) pause = "game";
            // SetControls 前面有一串原语会提前 return,轮不到这里时要看得出来
            if (pause == null && live && Main.GameUpdateCount - _lastUpdate > StarvedTicks) pause = "starved";

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"id\":").Append(r.Id)
              .Append(",\"state\":\"").Append(r.State).Append('"')
              .Append(",\"paused\":").Append(pause != null ? "true" : "false")
              .Append(",\"pause_reason\":\"").Append(HttpServerSystem.JsonEscPublic(pause ?? "")).Append('"')
              .Append(",\"reason\":\"").Append(r.Reason).Append('"')
              .Append(",\"detail\":\"").Append(HttpServerSystem.JsonEscPublic(r.Detail)).Append('"')
              .Append(",\"needs\":\"").Append(r.Needs).Append('"')
              .Append(",\"goal\":[").Append(r.Gx).Append(',').Append(r.Gy).Append(']')
              .Append(",\"requested\":[").Append(r.Requested.X).Append(',').Append(r.Requested.Y).Append(']')
              .Append(",\"destination\":[").Append(r.Destination?.X??r.Gx).Append(',').Append(r.Destination?.Y??r.Gy).Append(']')
              .Append(",\"mode\":\"").Append(r.Surface?"surface":"precise").Append('"')
              .Append(",\"corridor\":").Append(r.CorridorLegs > 0
                  ? $"{{\"leg\":{r.CorridorLeg},\"legs\":{r.CorridorLegs},\"waypoint\":[{r.Waypoint?.X ?? 0},{r.Waypoint?.Y ?? 0}],\"replans\":{r.CorridorReplans}}}"
                  : "null")
              .Append(",\"pos\":[").Append(r.Col).Append(',').Append(r.Row).Append(']')
              .Append(",\"edge\":").Append(r.Edge).Append(",\"edges\":").Append(r.Edges)
              .Append(",\"kind\":\"").Append(r.Kind).Append('"')
              .Append(",\"progress\":").Append(r.Progress.ToString("0.##", CultureInfo.InvariantCulture))
              .Append(",\"replans\":").Append(r.Replans)
              .Append(",\"loops\":").Append(LoopStatusJson(r.Id))
              .Append('}');
            return sb.ToString();
        }
    }
}
