using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【钩跑接进巡航】(11-22,见 Core/HookSprint.cs):没翅膀、没蜜蜂/扫帚/羽翼史莱姆,背包或钩爪栏有会拉人的钩爪、有能用的二段跳时,
    // 走廊/地表远路"巡航"那一步改成钩跑:TryCruise 对各个航点仿真整段,比走路快 HookSprintSim.MinGain 倍以上才跑,落地后接着走后面的航点。
    // 跑失败(超时/被打断)这一趟不再巡航,和别的巡航一样。/nav_caps {"hooksprint":false} 关;{"hooksprint_air":false} 允许贴地滑。
    // 【速度曲线】/nav_caps {"speedlog":true}:每趟寻路逐帧记 (帧, x, y, vx, vy, 阶段) 写到 AiTerraLogs/<本场>/speed/,结束时日志里给路径和用时
    public static partial class NavRunner
    {
        const int SprintCruiseMaxCols = 320;
        // 钩跑最短 12 列就试(别的巡航 32):钩跑起步不用先起飞,短也划算。11-22 起伏段在第二座山脚剩 29 列,32 列门槛下一路走到终点(主播:"落在山底后继续赶路的话其实应该会很快到终点")
        const int SprintMinCols = 6;   // 11-22 主播:"默认移动速度我希望用当前的这种快速移动法,实在不行再用普通方法"
        static int MinCruiseCols(NavProfile p) => SprintOnly(p) ? SprintMinCols : CruiseMinCols;
        // 【近了不钩跑】(11-22 主播:"钩爪跳,钩爪云瓶跑。在近距离的时候经常冲过头,所以我希望如果距离过近,10-20格以内时,可以不用钩爪跳的高阶操作")。
        // 朝的那个点(终点或走廊航点)横向不到 SprintNearCols 列、高低差不到 SprintNearRise 行:不朝它钩跑,直接走/普通跳(更远的航点照样试)。
        // 高低差大的(要上 8 行以上的坎/台子)照旧钩:那是"中途放绳子的地方用钩爪"(11-22 主播)。/nav_caps {"sprint_near":N} 调,0 = 不限
        public static int SprintNearCols = 16;
        const int SprintNearRise = 8;
        static bool SprintTooNear(int fromCol, int tx, int ty) => SprintNearCols > 0 && Math.Abs(tx - fromCol) < SprintNearCols && Math.Abs(ty - _row) < SprintNearRise;

        // 【冲过头两次,这一趟不钩跑了】(11-22 战斗平台 ArenaGround:钩跑冲过目标、走回来又钩跑冲过去,来回循环)。
        // 落地比这一下朝的那一列还远 SprintOvershootCols 列以上算冲过头;同一趟第 SprintOvershootMax 次就关钩跑,剩下的路走过去
        const int SprintOvershootCols = 2, SprintOvershootMax = 2;
        static int _sprintAimCol, _sprintOvershoots, _sprintOvershootJob = -1, _sprintOffJob = -1;

        static bool SprintOnly(NavProfile p) => !p.HasWings && !p.HasBee && !p.HasBroom && !p.HasPillion && HookSprintSim.Usable(p);

        // 钩跑失败后:失败点前后这么多列内不再钩跑;同一趟失败满这么多次才整趟不巡航(11-30)
        const int SprintBanCols = 40, SprintBanMax = 3;
        // 钩跑兜回原处(12-01,见 SprintLooped):封起跳点左右 SprintBanCols 列、上下 SprintLoopBanRows 行(只封那一层,高处/低处别的路照样钩)
        const int SprintLoopBanRows = 25;
        static int _sprintBanJob = -1, _sprintBanCount, _sprintBanCol;
        // 这一趟所有封过的点(原来只记最后一个,后一次失败会把前一个封的地方放开)。Rows <= 0 = 只看列
        static readonly List<(int Col, int Row, int Rows)> _sprintBans = new();
        static bool SprintBanned(int col)
        {
            if (_sprintBanJob != _job.Id) return false;
            foreach (var b in _sprintBans)
                if (Math.Abs(col - b.Col) < SprintBanCols && (b.Rows <= 0 || Math.Abs(_row - b.Row) < b.Rows)) { _sprintBanCol = b.Col; return true; }
            return false;
        }
        // 记一个封禁点,返回这一趟第几次
        static int AddSprintBan(int col, int row, int rows)
        {
            if (_sprintBanJob != _job.Id) { _sprintBanJob = _job.Id; _sprintBanCount = 0; _sprintBans.Clear(); }
            _sprintBans.Add((col, row, rows));
            _sprintBanCol = col;
            return ++_sprintBanCount;
        }

        // 【钩跑兜回原处】(12-01,11-30 传奇档收播 #596 去 (3600,420)):在 (3281,500) 那个死胡同小坑规划出 72 条边的路(先往西下洞、
        // 绕到 (3224,507) 再往上回东边 (3291,449))。走到 (3229,499) 时"走路途中改成钩跑"朝东边航点 30 (3412,449):整段仿真只预计
        // 2 下落 (3234,509),执行端每一下按实时状态重选、一路钩回 (3281,496) 小坑里,180 帧没进展收尾落 (3281,500)——又回到这段路的
        // 规划起点。落地按"成功"算(不封钩跑、重规划计数清零),"这一趟已经落过"只拿【预计】落点 (3234,509) 比,拦不住,于是又规划同一条
        // 72 边的路、又在 (3229,499) 钩跑回去,每圈 17 秒一直转。
        // 现在落地时看实际落点:起跳点离这段路的规划起点 LoopAwayCols 列以上、却落回规划起点 LoopBackTiles 格内,或者又落在这一趟
        // 钩跑实际落过的地方,就是兜圈:按失败算,封起跳点那一片(SprintLoopBanRows),下一圈走路照寻路的路线走
        const int LoopAwayCols = 8, LoopBackTiles = 3;
        static string SprintLooped(int landCol, int landRow, int startCol)
        {
            if (_planStartJob == _job.Id && Math.Abs(startCol - _planStart.X) >= LoopAwayCols
                && Math.Abs(landCol - _planStart.X) <= LoopBackTiles && Math.Abs(landRow - _planStart.Y) <= LoopBackTiles)
                return $"从 {startCol} 列起跳(离这段路的规划起点 ({_planStart.X},{_planStart.Y}) {Math.Abs(startCol - _planStart.X)} 列),落回了规划起点";
            if (Math.Abs(startCol - landCol) >= LoopAwayCols)
                foreach (var q in _lands)
                    if (Math.Abs(q.Item1 - landCol) <= 4 && Math.Abs(q.Item2 - landRow) <= 4)
                        return $"又落在这一趟钩跑实际落过的 ({q.Item1},{q.Item2})";
            return null;
        }

        const int SprintRetryTicks = 45;
        static int _landJob = -1;
        static readonly HashSet<(int, int)> _lands = new();
        static uint _sprintTryAt;
        static int _sprintFails;
        static uint _sprintFailTick;
        static int _sprintFailCol;
        static bool TrySprintAgain(NavEdge edge)
        {
            // 施工边(垫柱子、放绳上下、铺桥、垫方块跳)开工前也先试钩跑,不受退避限制(11-22 主播:"中途有放绳子的地方,我希望在那里可以用钩爪而不是放绳子";
            // 长测 (3922,330) 垫柱子+放绳爬 8 行的坎用了 185 帧)
            bool build = edge.Kind is EdgeKind.PillarUp or EdgeKind.RopeUp or EdgeKind.RopeDown or EdgeKind.Bridge or EdgeKind.PlaceJump;
            if (!build && edge.Kind is not (EdgeKind.Walk or EdgeKind.StepUp or EdgeKind.Jump or EdgeKind.Fall)) return false;
            if (!build && Main.GameUpdateCount < _sprintTryAt) return false;
            // 后台还在算:不进 TryBeginCruise(每次进去要在主线程准备 20~70ms),等它算完再来
            if (_sprintTask != null && !_sprintTask.IsCompleted) { _sprintTryAt = Main.GameUpdateCount + 4; return build && Main.GameUpdateCount - _sprintLaunchTick < 120; }
            var pl = Main.LocalPlayer;
            if (pl == null || pl.velocity.Y != 0f) return false;
            if (!SprintOnly(NavSnapshot.ProfileOf(pl))) return false;
            // 寻路正往反方向绕(接下来 8 条边净往回走):不插钩跑,不然钩跑朝终点一飞又把绕路抵消了
            if (_path != null && _index < _path.Count)
            {
                int last = Math.Min(_index + 8, _path.Count - 1);
                int ndx = _path[last].To.Tile.X - _path[_index].From.Tile.X, gdx = ReportGoal.X - _col;
                if (ndx != 0 && gdx != 0 && Math.Sign(ndx) != Math.Sign(gdx)) return false;
            }
            // 连续试不成就退避(45→90→180→240 帧):每次试要仿真几十到两百多毫秒,长测里一路每 45 帧试一次、一直卡
            _sprintTryAt = Main.GameUpdateCount + (uint)Math.Min(240, SprintRetryTicks << Math.Min(_sprintFails, 3));
            if (_corridor is { } cr ? cr.RideHere == null && !cr.NoCruise && TryBeginCruise(pl, takeoff: false) : !_cruiseFailed && TryBeginSurfaceCruise(pl, takeoff: false))
            {
                _sprintFails = 0;
                DiagLog.Write($"[nav2] #{_job.Id} 走路途中改成钩跑");
                return true;
            }
            // 后台还在算:几帧后再回来看,不算失败。施工边(放绳/垫柱子等)前原地等它算完(最多 2 秒),能钩就不搭
            if (_sprintPending) { _sprintTryAt = Main.GameUpdateCount + 4; return build && Main.GameUpdateCount - _sprintLaunchTick < 120; }
            _sprintFails++;
            return false;
        }

        // 脚站在 r 行时头顶(往上 40 行)实心超过 12 行:在山肚子里
        static bool UnderThick(GridOverlay g, NavProfile p, int c, int r)
        {
            int solid = 0;
            for (int y = r - p.BodyRows - 40; y <= r - p.BodyRows; y++) if (g[c, y].Has(NavCellFlags.Solid)) solid++;
            return solid > 12;
        }

        // 从 (c, 脚行 r) 往下 30 行内第一个能站的地方,往前 12 列每列都能在上下 3 行里找到站处 = 开阔的路(不是洞)
        static bool OpenAhead(GridOverlay g, NavProfile p, int c, int r, int dir, System.Collections.Concurrent.ConcurrentDictionary<(int, int), bool> cache)
        {
            if (cache.TryGetValue((c, r), out bool v)) return v;
            int rs = -1;
            for (int y = r; y <= r + 30 && rs < 0; y++) if (g.Standable(c, y, p.BodyCols, p.BodyRows)) rs = y;
            bool ok = rs >= 0;
            // 头顶(往上 40 行)实心超过 12 行 = 山肚子里的洞,不算开阔(11-22 主播截图:常钻进山下的洞道而不是走上面;树冠叶子层一般就几行)
            for (int k = 0; ok && k <= 6; k += 6)
            {
                int cc = c + dir * k, solid = 0;
                for (int y = rs - p.BodyRows - 40; y <= rs - p.BodyRows; y++) if (g[cc, y].Has(NavCellFlags.Solid)) solid++;
                if (solid > 12) ok = false;
            }
            for (int k = 1; ok && k <= 12; k++)
            {
                bool any = false;
                for (int y = rs - 3; y <= rs + 3 && !any; y++) any = g.Standable(c + dir * k, y, p.BodyCols, p.BodyRows);
                ok = any;
            }
            cache[(c, r)] = ok;
            return ok;
        }

        // 一列的地表行:从航线上方 40 行开始;起点在实心里就往上找到顶,在空气里就往下找第一块实心或平台。找不到给很深(不限)
        static int SurfaceRowOf(GridOverlay g, int col, int refR)
        {
            static bool Ground(in NavCell c) => !c.Has(NavCellFlags.Unknown) && c.Has(NavCellFlags.Solid | NavCellFlags.PlatTop);
            int start = refR - 40;
            if (Ground(g[col, start]))
            {
                int r = start;
                while (r > start - 80 && Ground(g[col, r - 1])) r--;
                return r;
            }
            for (int r = start; r <= refR + 80; r++)
                if (Ground(g[col, r])) return r;
            return refR + 1000;
        }

        static void DropHookSprint()
        {
            if (_hookSprint == null) return;
            var p = Main.LocalPlayer;
            if (p != null) KillOwnHooks(p, "钩跑中断");
            _hookSprint = null;
        }

        static bool TryBeginHookSprint(Player player, NavProfile profile, int fromCol, int dir, int j, int tx, int ty, string name, string ofCount,
            GridView view, Func<int, int> refRow, StringBuilder tried, System.Diagnostics.Stopwatch clock)
        {
            bool unk = false;
            // 深度线:走廊航线往下 8 行(朝终点那段按终点行)。钩跑每一下结束、收尾落点都不许更低(11-22 长测:钩跑一路往下掉进洞,预计落 377 行、实际 401 行,寻路往上挖 40 行台阶)
            bool finalLeg = _corridor is { } fcr0 ? j == fcr0.Waypoints.Count - 1 : Math.Abs(tx - Goal.X) <= 1;
            // 再加地表线(11-22 主播:"如果只靠深度线的话会有些片面,加一条地表线可能更有利于长距离规划"):航线自己也会放错
            // (悬空土石那段航点就埋在土石中间),取"航线 +8"和"地表 +4"里浅的那条。地表 = 从航线上方往下第一块实心或平台;
            // 水不算(湖底、沟底照样能下),山体里面、洞里下不去。朝终点那段只按终点行(终点可能在树冠下面)
            var surfGrid = new GridOverlay(view);
            var surfCache = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();   // 执行端后台预算线程也会调
            int Surf(int c)
            {
                if (surfCache.TryGetValue(c, out int r0)) return r0;
                int r = SurfaceRowOf(surfGrid, c, refRow(c));
                surfCache[c] = r;
                return r;
            }
            // 再参考寻路自己算好、接下来要走的路线:每列脚最深到哪一行,允许到那 +6(11-22 长测:粗格航点比实际下坡地面高十几行,
            // 寻路自己走在 398 行、深度线却在 390 行,钩跑一直被判"比航线低太多",只能走)。取三条里最宽的
            var pathRows = new Dictionary<int, int>();
            if (_path != null)
                for (int k = _index; k < _path.Count; k++)
                {
                    var e = _path[k];
                    int a = Math.Min(e.From.Tile.X, e.To.Tile.X), b = Math.Max(e.From.Tile.X, e.To.Tile.X) + profile.BodyCols - 1, fr = Math.Max(e.From.Tile.Y, e.To.Tile.Y);
                    for (int c = a; c <= b; c++) pathRows[c] = pathRows.TryGetValue(c, out int old) ? Math.Max(old, fr) : fr;
                }
            int RefAt(int c) => pathRows.TryGetValue(c, out int pr) ? pr : refRow(c);
            // 永远不比"起点脚下 +2"更严:落在起点高度以上不算低(11-22 长测 4000~4100 山头:树冠/平台把地表线抬高,落 305 行比起点 321 还高也被判太低,七成路在走)
            int startFloor = _row + 2;
            // 人工地表线(surface-line-tool 会话做的,主播在大地图上画):有就用"人工线 +6"代替航线和自动地表线
            Func<int, int> limit = c => finalLeg ? Math.Max(ty + 8, startFloor) : Math.Max(Math.Max(ManualSurface.TryRow(c, out int mr) ? mr + 6 : Math.Min(refRow(c) + 8, Surf(c) + 4), pathRows.TryGetValue(c, out int pr) && !UnderThick(surfGrid, profile, c, pr) ? pr + 6 : int.MinValue), startFloor);
            // 比深度线低,但落下去往前是开阔的路也行(11-22 主播截图:活树中间那层叶子是走廊航线,树冠下面的地面明明能钩着跑;
            // 之前掉进洞那次往前被石头堵死,这里分得开)
            var openCache = new System.Collections.Concurrent.ConcurrentDictionary<(int, int), bool>();
            Func<int, int, bool> rowLimit = (c, r) => r <= limit(c) || !finalLeg && OpenAhead(surfGrid, profile, c, r, dir, openCache);
            // 整段仿真放后台线程(11-22 主播:"当前寻路游戏会卡卡的"——地下一次要算 0.1~6.7 秒,一趟合计 38 秒都卡在主线程)。
            // 第一次进来开算、照常走路;之后走路途中每几帧回来看一眼,算完而且人还在起点附近才接手
            var key = (_job.Id, j, tx, ty);
            _sprintPending = false;
            if (_sprintTask != null)
            {
                if (!_sprintTask.IsCompleted)
                {
                    _sprintPending = true;
                    tried.Append(_sprintKey == key ? $" 钩跑{name}:后台算中" : " 钩跑:后台在算别的航点");
                    return false;
                }
                var task = _sprintTask;
                _sprintTask = null;
                // 算的时候人照常在走:往前走了 20 列以内、高低差 4 行以内都还能用(开工后每一下按实际状态重选);原来卡 6 列,边走边算总被作废、一直重算
                bool same = _sprintKey == key && dir * (fromCol - _sprintFrom.Col) >= -2 && dir * (fromCol - _sprintFrom.Col) <= 20 && Math.Abs(_row - _sprintFrom.Row) <= 4;
                if (same && !task.IsFaulted)
                {
                    var (spDone, whyDone, rlDone, ms) = task.Result;
                    return FinishHookSprint(spDone, whyDone, rlDone, ms, profile, fromCol, dir, j, ty, name, ofCount, tried, RefAt);
                }
                if (task.IsFaulted) DiagLog.Write($"[nav2] #{_job.Id} 钩跑后台规划出错 {task.Exception?.InnerException?.Message}");
            }
            double startTop = player.position.Y;
            HookSprintFlight.SnapOnShaped(profile, player.position.X, ref startTop);   // 站在斜块上:按整块顶算(见 StateOf)
            var grid = new GridOverlay(view);
            double sx = player.position.X, svx = player.velocity.X, target = tx * NavUnits.TilePx + NavUnits.TilePx / 2.0;
            _sprintKey = key;
            _sprintDir = dir;
            _sprintFrom = (fromCol, _row);
            _sprintLaunchTick = Main.GameUpdateCount;
            _sprintTask = System.Threading.Tasks.Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool u = false;
                // 总共最多 1 秒,超时后面几下只用已经算出的候选(整段就规划得短一些)
                HookSprintSim.Deadline = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency;
                try
                {
                    var r = HookSprintSim.Plan(grid, profile, sx, startTop, svx, dir, target, ref u, out string w, rowLimit: rowLimit, targetRow: finalLeg ? ty : -1);
                    return (r, w, rowLimit, sw.ElapsedMilliseconds);
                }
                finally { HookSprintSim.Deadline = 0; }
            });
            _sprintPending = true;
            tried.Append($" 钩跑{name}:开始后台规划");
            return false;
        }

        // 后台算完了:同一趟、同一方向、人往前走了 60 列以内、高低差 8 行以内就直接接手(落点已经走过了 FinishHookSprint 会拒)(不再截地图窗口,不看航点编号——
        // 人往前走航点编号就变,11-22 雪地按编号认领,算好的全被当成别的航点作废,一直重算、一直走路)。
        // 返回 null = 没有可认领的结果(没算/还在算/作废了),true/false = 接手成没成
        static bool? AdoptSprint(NavProfile profile, int fromCol, int dir, Func<int, int> refRow, string ofCount, StringBuilder tried)
        {
            if (_sprintTask == null) return null;
            if (!_sprintTask.IsCompleted) { _sprintPending = true; tried.Append(" 钩跑:后台算中"); return false; }
            var task = _sprintTask;
            _sprintTask = null;
            _sprintPending = false;
            if (task.IsFaulted) { DiagLog.Write($"[nav2] #{_job.Id} 钩跑后台规划出错 {task.Exception?.InnerException?.Message}"); return null; }
            // 算的时候还没封、算完这里已经封了(失败/兜圈):不认领(12-01)
            if (SprintBanned(fromCol)) { tried.Append($" 钩跑:后台结果不用,离封了的点 ({_sprintBanCol}) 不到 {SprintBanCols} 列"); return null; }
            int moved = dir * (fromCol - _sprintFrom.Col);
            if (_sprintKey.Item1 != _job.Id || _sprintDir != dir || moved < -2 || moved > 60 || Math.Abs(_row - _sprintFrom.Row) > 8)
            {
                tried.Append($" 钩跑:后台结果作废(走了{moved}列 高低差{_row - _sprintFrom.Row})");
                return null;
            }
            var pathRows = PathRows(profile);
            int RefAt(int c) => pathRows.TryGetValue(c, out int pr) ? pr : refRow(c);
            var (sp, why, rl, ms) = task.Result;
            int j = _sprintKey.Item2;
            return FinishHookSprint(sp, why, rl, ms, profile, fromCol, dir, j, _sprintKey.Item4, j >= 0 ? $"航点{j + 1}" : $"({_sprintKey.Item3},{_sprintKey.Item4})", ofCount, tried, RefAt);
        }

        static Dictionary<int, int> PathRows(NavProfile profile)
        {
            var pathRows = new Dictionary<int, int>();
            if (_path != null)
                for (int k = _index; k < _path.Count; k++)
                {
                    var e = _path[k];
                    int a = Math.Min(e.From.Tile.X, e.To.Tile.X), b = Math.Max(e.From.Tile.X, e.To.Tile.X) + profile.BodyCols - 1, fr = Math.Max(e.From.Tile.Y, e.To.Tile.Y);
                    for (int c = a; c <= b; c++) pathRows[c] = pathRows.TryGetValue(c, out int old) ? Math.Max(old, fr) : fr;
                }
            return pathRows;
        }

        static int _sprintDir;
        static System.Threading.Tasks.Task<(HookSprintPlan, string, Func<int, int, bool>, long)> _sprintTask;
        static (int, int, int, int) _sprintKey;
        static (int Col, int Row) _sprintFrom;
        static bool _sprintPending;
        static uint _sprintLaunchTick;

        // 后台算完以后的检查和开工(主线程)
        static bool FinishHookSprint(HookSprintPlan sp, string why, Func<int, int, bool> rowLimit, long simMs, NavProfile profile, int fromCol, int dir, int j, int ty, string name, string ofCount, StringBuilder tried, Func<int, int> RefAt)
        {
            int tx = _sprintKey.Item3;
            _sprintFailTick = Main.GameUpdateCount; _sprintFailCol = fromCol;   // 先记成失败,成了在下面清掉
            if (sp == null) { tried.Append($" 钩跑{name}:{why}(后台{simMs}ms)"); return false; }
            sp.RowLimit = rowLimit;
            if (!rowLimit(sp.LandCol, sp.LandRow)) { tried.Append($" 钩跑{name}:落({sp.LandCol},{sp.LandRow})比航线低太多"); return false; }
            // 朝终点那一段落点要和终点差 3 行以内(11-22 地牢门口:终点在活树树冠下面的地上,钩跑把落在树冠叶子层上(差 16 行)当成到了,
            // 寻路往回绕下去、走路途中又改成钩跑飞回树冠,来回循环)。中途航点照旧 24 行
            // 中途航点只拦"落得比航线高 24 行以上"(树顶、高台);落得低由深度线和开阔判断管(11-22 起伏段:谷底落点和山顶航点差 52 行,整段作废七八次,一半路在走)
            bool final = _corridor is { } fcr ? j == fcr.Waypoints.Count - 1 : Math.Abs(tx - Goal.X) <= 1;
            if (dir * (sp.LandCol - fromCol) < SprintMinCols * 2 / 3 || (final ? Math.Abs(sp.LandRow - ty) > 3 : RefAt(sp.LandCol) - sp.LandRow > CruiseRowSlack))
            { tried.Append($" 钩跑{name}:落({sp.LandCol},{sp.LandRow})不合适"); return false; }
            // 同一趟里钩跑实际落过这附近(落地时记,只记实际的:记预计落点会误伤中途收尾后重新规划同一落点,11-22 长测平台区卡了一下):不再落到同一处(防"钩跑落下→寻路绕回去→又钩跑"的循环)
            if (_landJob != _job.Id) { _lands.Clear(); _landJob = _job.Id; }
            if (_lands.Any(q => Math.Abs(q.Item1 - sp.LandCol) <= 4 && Math.Abs(q.Item2 - sp.LandRow) <= 4)) { tried.Append($" 钩跑{name}:落({sp.LandCol},{sp.LandRow})这一趟已经落过"); return false; }
            int walk = HookSprintSim.WalkTicks(profile, Math.Abs(sp.LandCol - fromCol) * (double)NavUnits.TilePx);
            // 寻路已算好的路线走到落点那一列的预计帧数(含跳坎、爬坡、下坡)比平地估计准得多(11-22 长测:陡坡/树冠一带平地估计 67~381 帧,
            // 实际走了 177~1214 帧,钩跑一路被判"不比走路快")。路线没到落点就把剩下的按平地补上;平地估计当下限
            if (_path != null && _index < _path.Count)
            {
                int sum = 0, lastX = fromCol;
                bool reached = false;
                for (int k = _index; k < _path.Count; k++)
                {
                    sum += Math.Max(0, _path[k].Ticks);
                    lastX = _path[k].To.Tile.X;
                    if (dir * (lastX - sp.LandCol) >= 0) { reached = true; break; }
                }
                if (!reached) sum += HookSprintSim.WalkTicks(profile, Math.Abs(sp.LandCol - lastX) * (double)NavUnits.TilePx);
                walk = Math.Max(walk, sum);
            }
            if (sp.Ticks * HookSprintSim.GainFor(profile) > walk) { tried.Append($" 钩跑{name}:{sp.Ticks}帧不比走路{walk}帧快"); return false; }
            _sprintFailTick = 0;
            _sprintAimCol = tx;
            _hookSprint = new HookSprintFlight(sp, profile, j);
            _step = null;
            _path = Array.Empty<NavEdge>();
            _index = 0;
            _phase = Phase.Cruise;
            DiagLog.Write($"[nav2] #{_job.Id} 钩跑 ({fromCol},{_row}) -> {name}{(j >= 0 ? ofCount : "")} ({tx},{ty}) 预计落 ({sp.LandCol},{sp.LandRow}) {sp.Cycles}下 约{sp.Ticks}帧(走路约{walk}帧) 横速最快{sp.MaxSpeed:0.0} 平均{sp.AvgSpeed:0.0} 最高脚行{sp.ApexRow}{(HookSprintSim.AirOnly ? "" : " 允许贴地滑")} 后台仿真{simMs}ms");
            Publish("running");
            return true;
        }

        // 钩跑中:同 TickBeeCruise
        static bool TickHookSprint(Player player)
        {
            AxisLock.Take(Owner, Axes, () => IsActive);
            int st = _hookSprint.Tick(player);
            if (st == 0 && LavaGuard.Apply(player, "钩跑", _hookSprint.Plan.LandRow)) { DiagLog.Write($"[nav2] #{_job.Id} 钩跑中下面是岩浆,作废这段"); st = -1; }
            if (st == 0) { Publish("running"); return true; }
            var run = _corridor;
            var hs = _hookSprint;
            _hookSprint = null;
            AxisLock.Release(Owner);
            KillOwnHooks(player, "钩跑结束");
            if (_landJob != _job.Id) { _lands.Clear(); _landJob = _job.Id; }
            int landCol = (int)(player.Center.X / NavUnits.TilePx);
            // 起跳点(轨迹第一帧):兜圈时封这里
            int startCol = hs.Track.Count > 0 ? (int)(hs.Track[0].X / NavUnits.TilePx) : landCol;
            int startRow = hs.Track.Count > 0 ? (int)((hs.Track[0].Y + player.height / 2f - 1f) / NavUnits.TilePx) : _row;
            string looped = st > 0 ? SprintLooped(landCol, _row, startCol) : null;   // 要在记这次落点之前看
            if (st > 0) _lands.Add((landCol, _row));   // 按距离比(左右上下 4 格内),11-22 长测:按 3x3 分桶,预计落 (4550,368) 和实际落 (4553,370) 跨桶没拦住,坑里来回 7 次
            string curve = SaveCurve($"hooksprint_{_job.Id}", hs.Track);
            if (st < 0)
            {
                // 钩跑失败只封失败点前后 SprintBanCols 列,同一趟失败满 SprintBanMax 次才整趟不巡航
                // (11-30 传奇档:一次失败就关整趟,左地牢→右地牢后 2500 列全走路)
                AddSprintBan(landCol, _row, 0);
                bool giveUp = _sprintBanCount >= SprintBanMax;
                DiagLog.Write($"[nav2] #{_job.Id} 钩跑失败 {hs.Why},{(giveUp ? $"这一趟第 {_sprintBanCount} 次,不再巡航" : $"离这里 {SprintBanCols} 列内不钩跑(这一趟第 {_sprintBanCount} 次)")} 共{hs.Cycles}下 没钩到{hs.Misses}次{curve}");
                if (giveUp)
                {
                    if (run != null) run.NoCruise = true;
                    else _cruiseFailed = true;
                }
                // 失败时人多半已经往前飞了一大段:越过的航点也推掉,别回头走(11-22 战斗平台:失败后回到第 1 段,往回走了 100 列)
                if (run != null && hs.TargetIndex >= 0)
                {
                    int next = run.Index;
                    while (next < hs.TargetIndex && hs.Plan.Dir * (run.Waypoints[next].X - landCol) <= CorridorLegRadius / 2) next++;
                    run.Index = Math.Max(run.Index, next);
                }
            }
            else
            {
                double dist = Math.Abs(hs.Track.Count > 0 ? hs.Track[^1].X - hs.Track[0].X : 0);
                DiagLog.Write($"[nav2] #{_job.Id} 钩跑落地{(hs.FinishNote.StartsWith("收尾 ") ? "(" + hs.FinishNote + ")" : "")} ({landCol},{_row}) 预计 ({hs.Plan.LandCol},{hs.Plan.LandRow}) 差 {landCol - hs.Plan.LandCol} 列 {_row - hs.Plan.LandRow} 行 用{hs.FlyTicks}帧(预计{hs.Plan.Ticks}) 平均{(hs.FlyTicks > 0 ? dist / hs.FlyTicks : 0):0.00}px/帧 共{hs.Cycles}下 没钩到{hs.Misses}次{curve}");
                if (looped != null)
                {
                    // 兜圈按失败算:封起跳点那一层,满 SprintBanMax 次(失败+兜圈合计)整趟不巡航
                    int n = AddSprintBan(startCol, startRow, SprintLoopBanRows);
                    LoopJobCheck(); _sprintLoops++;
                    bool giveUp = n >= SprintBanMax;
                    if (giveUp)
                    {
                        if (run != null) run.NoCruise = true;
                        else _cruiseFailed = true;
                    }
                    DiagLog.Write($"[nav2] #{_job.Id} 钩跑兜回原处:{looped}。按失败算,起跳点 ({startCol},{startRow}) 左右 {SprintBanCols} 列、上下 {SprintLoopBanRows} 行内不再钩跑,照寻路的路线走{(giveUp ? $";这一趟第 {n} 次,不再巡航" : $"(这一趟第 {n} 次)")}");
                }
                if (_sprintOvershootJob != _job.Id) { _sprintOvershootJob = _job.Id; _sprintOvershoots = 0; }
                // 只看这一趟的最终目标(越过中途航点是好事):起跳时在目标这一侧、落地跑到另一侧 2 列以外
                var ult = _job.Destination ?? (run != null ? run.Final.Requested : Goal);
                int over = hs.Plan.Dir * (startCol - ult.X) < 0 ? hs.Plan.Dir * (landCol - ult.X) : 0;
                _sprintAimCol = ult.X;
                if (over >= SprintOvershootCols && ++_sprintOvershoots >= SprintOvershootMax)
                {
                    _sprintOffJob = _job.Id;
                    DiagLog.Write($"[nav2] #{_job.Id} 钩跑冲过头 {over} 列(朝 {_sprintAimCol} 列),这一趟第 {_sprintOvershoots} 次,剩下的路不钩跑了");
                }
                else if (over >= SprintOvershootCols) DiagLog.Write($"[nav2] #{_job.Id} 钩跑冲过头 {over} 列(朝 {_sprintAimCol} 列),这一趟第 {_sprintOvershoots} 次");
                if (run != null && hs.TargetIndex >= 0)
                {
                    // 钩跑常提前收尾落地:只跳过人已经越过的航点,别直接推到这一趟的目标航点
                    // (11-22 长测:朝航点 32 (5092) 的钩跑在 4428 落地,走廊直接到第 32 段,步行规划一次算 660 列、连续 12 秒超时)
                    int next = run.Index;
                    while (next < hs.TargetIndex && hs.Plan.Dir * (run.Waypoints[next].X - landCol) <= CorridorLegRadius / 2) next++;
                    if (next >= hs.TargetIndex) next = SkipPassedWaypoints(run, hs.TargetIndex, hs.Plan.Dir, landCol, _row);
                    run.Index = Math.Max(run.Index, next);
                    SkipToFinalIfNear(run, landCol, _row);
                }
            }
            // 落地后 0.5 秒就可以再试钩跑(平时走路途中隔 2 秒):收尾多半是这一下挑不出,落地换了位置往往就有了
            _sprintTryAt = Main.GameUpdateCount + 30;
            _corridorLegNeeded = true;
            BlockedMoves.Clear(); ReblockFailedMoves();
            _windowRetries = 0; _partialLegs = 0; _samePartialEnd = 0; _replans = 0; _nearest = int.MaxValue; _poseWait = 0; _waited = 0;
            _bkCause = "巡航后";
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }

        // ---- 速度曲线(/nav_caps {"speedlog":true}) ----
        public static bool SpeedLog;
        static int _speedJob = -1;
        static uint _speedStart;
        static readonly List<(uint T, float X, float Y, float Vx, float Vy, string Phase)> _speed = new();

        static void SpeedLogTick(Player p)
        {
            if (!SpeedLog || _job == null) return;
            if (_speedJob != _job.Id) { _speed.Clear(); _speedJob = _job.Id; _speedStart = Main.GameUpdateCount; }
            if (_speed.Count > 60 * 600) return;
            string ph = _phase == Phase.Cruise ? (_hookSprint != null ? "HookSprint" : _beeCruise != null ? "BeeCruise" : "Cruise") : _phase == Phase.Running ? (_step?.Edge.Kind.ToString() ?? "Running") : _phase.ToString();
            _speed.Add((Main.GameUpdateCount - _speedStart, p.Center.X, p.Center.Y, p.velocity.X, p.velocity.Y, ph));
        }

        static void SpeedLogEnd(string state)
        {
            if (!SpeedLog || _job == null || _speedJob != _job.Id || _speed.Count == 0) return;
            try
            {
                string dir = Path.Combine(LogRoot.Dir, "speed");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"nav_{_job.Id}_{state}.csv");
                var sb = new StringBuilder("t,x,y,vx,vy,phase\n");
                foreach (var q in _speed) sb.Append(System.FormattableString.Invariant($"{q.T},{q.X:0.0},{q.Y:0.0},{q.Vx:0.00},{q.Vy:0.00},{q.Phase}\n"));
                File.WriteAllText(path, sb.ToString());
                var a = _speed[0]; var b = _speed[^1];
                DiagLog.Write($"[nav2] #{_job.Id} 速度曲线 {path} 共{b.T + 1}帧={(b.T + 1) / 60.0:0.0}秒 横移{Math.Abs(b.X - a.X) / 16:0}格 纵移{(b.Y - a.Y) / 16:+0;-0}格 平均横速{Math.Abs(b.X - a.X) / Math.Max(1, b.T):0.00}px/帧");
            }
            catch (Exception e) { DiagLog.Write($"[nav2] 速度曲线写不了:{e.Message}"); }
            _speed.Clear();
            _speedJob = -1;
        }

        static string SaveCurve(string name, List<(float X, float Y, float Vx, float Vy)> track)
        {
            if (!SpeedLog || track == null || track.Count == 0) return "";
            try
            {
                string dir = Path.Combine(LogRoot.Dir, "speed");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, name + ".csv");
                var sb = new StringBuilder("t,x,y,vx,vy\n");
                for (int i = 0; i < track.Count; i++)
                    sb.Append(System.FormattableString.Invariant($"{i},{track[i].X:0.0},{track[i].Y:0.0},{track[i].Vx:0.00},{track[i].Vy:0.00}\n"));
                File.WriteAllText(path, sb.ToString());
                return " 曲线 " + path;
            }
            catch { return ""; }
        }
    }
}
