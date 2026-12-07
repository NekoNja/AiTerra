// 挖掘密集地形的规划速度基准。跑法:dotnet run -c Release --project Harness.csproj -- digbench [--quick]
// 1104 直播实测:地牢裂砖区每次规划 12 秒只展开 2200 个标签(平时每秒一两千);
// 地下深矿一次规划挖了 40 行 MineDown 也到 12 秒上限。两个毛病分开量:每秒展开数(单次开销)和展开总数(搜索范围)
#if NAV_HARNESS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AiTerra.Nav.Game;

namespace AiTerra.Nav.Core.Tests
{
    public static class DigBench
    {
        // 方块/绳/挖格/帧数汇总(12-01 地下寻路 A/B 用)
        static string Sum(IReadOnlyList<NavEdge> path) { var (b, rp) = RoutePlanner.BuiltOn(path); return $"方块{b} 绳{rp} 挖{path.Sum(e => e.TilesCleared)} 帧{path.Sum(e => e.Ticks)}"; }

        const int DirtTicks = 26;
        const int CrackedTicks = 5;

        static readonly NavCell Dirt = new(NavCellFlags.Solid | NavCellFlags.Occupied, DirtTicks);
        static readonly NavCell Cracked = new(NavCellFlags.Solid | NavCellFlags.Occupied | NavCellFlags.Cut | NavCellFlags.Cracked, CrackedTicks);

        static GridView Grid(int width, int height, Func<int, int, NavCell> at)
        {
            var cells = new NavCell[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    cells[y * width + x] = at(x, y);
            return new GridView(0, 0, width, height, cells);
        }

        // 裂砖堆里的小气泡:像 1104 地牢楼梯下面那间。人站在气泡里(脚 70 行),裂砖一直铺到 caveTop,下面是个洞
        static GridView Pocket(int caveTop) => Grid(160, 200, (x, y) =>
            y < 20 ? NavCell.Air
            : x >= 40 && x < 120 && y >= 40 && y < caveTop
                ? (x >= 79 && x <= 82 && y >= 66 && y <= 70 ? NavCell.Air : Cracked)
            : x >= 50 && x < 110 && y >= caveTop && y < caveTop + 12 ? NavCell.Air
            : Dirt);

        // 平地往下的一整块土:像从地面规划去 100 多行下的矿
        static GridView Ground() => Grid(160, 200, (x, y) => y < 30 ? NavCell.Air : Dirt);

        // 地下洞穴:地面下随机掏一堆弯弯曲曲的洞,像真实地下。目标在远处深处
        static GridView Cave(int seed)
        {
            const int W = 220, H = 160;
            var cells = new NavCell[W * H];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    cells[y * W + x] = y < 30 + (int)(4 * Math.Sin(x / 9.0)) ? NavCell.Air : Dirt;
            var rnd = new Random(seed);
            for (int walk = 0; walk < 60; walk++)
            {
                int cx = rnd.Next(5, W - 5), cy = rnd.Next(35, H - 5);
                double angle = rnd.NextDouble() * Math.PI * 2;
                for (int step = 0; step < 70; step++)
                {
                    int r = rnd.Next(100) < 15 ? 3 : 1;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            int x = cx + dx, y = cy + dy;
                            if (x > 0 && x < W - 1 && y > 0 && y < H - 1) cells[y * W + x] = NavCell.Air;
                        }
                    angle += (rnd.NextDouble() - 0.5) * 1.2;
                    cx += (int)Math.Round(Math.Cos(angle) * 1.5);
                    cy += (int)Math.Round(Math.Sin(angle) * 1.0);
                    if (cx < 2 || cx >= W - 2 || cy < 32 || cy >= H - 2) break;
                }
            }
            return new GridView(0, 0, W, H, cells);
        }

        static TilePos Floor(GridView view, int x, int fromY)
        {
            var w = new GridOverlay(view);
            for (int y = fromY; y < view.Height - 2; y++)
                if (w.CanStand(x, y)) return new TilePos(x, y);
            return new TilePos(x, fromY);
        }

        // Tests.CaveMine 的地形:实心岩体里掏了隧道、竖井和一间大洞,人在洞底,目标在洞右边的岩壁里(回归 "洞里横穿岩壁搜得到")
        static GridView CaveMine()
        {
            const int width = 100, height = 70;
            var cells = new NavCell[width * height];
            for (int row = 0; row < height; row++)
                for (int col = 0; col < width; col++)
                    cells[row * width + col] = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied | NavCellFlags.Wall,
                        (ushort)((col * 7 + row * 13) % 3 == 0 ? 45 : 30));
            void Carve(int left, int top, int right, int bottom)
            {
                for (int row = top; row <= bottom; row++)
                    for (int col = left; col <= right; col++)
                        cells[row * width + col] = new NavCell(NavCellFlags.Wall);
            }
            Carve(10, 12, 60, 14);
            Carve(20, 15, 21, 34);
            Carve(18, 35, 50, 37);
            Carve(50, 36, 75, 50);
            return new GridView(0, 0, width, height, cells);
        }

        sealed record Case(string Name, GridView View, TilePos Start, NavGoal Goal, ResourceVector Stock, NavProfile Profile = null);

        static IEnumerable<Case> Cases()
        {
            var none = ResourceVector.Empty;
            var bag = Scenario.Inventory(60, 60, 60);
            yield return new("裂砖气泡 站位 40 行下", Pocket(110), new TilePos(80, 70), new NearestStand(new TilePos(78, 115), 10), none);
            yield return new("裂砖气泡 站位 40 行下 带材料", Pocket(110), new TilePos(80, 70), new NearestStand(new TilePos(78, 115), 10), bag);
            var ground = Ground();
            yield return new("地面 挖矿 40 行下", ground, new TilePos(80, 29), new MineTile(new TilePos(90, 70)), none);
            yield return new("地面 挖矿 100 行下 带材料", ground, new TilePos(80, 29), new MineTile(new TilePos(90, 130)), bag);
            var cave = Cave(11);
            var cs = Floor(cave, 6, 20);
            yield return new("洞穴 远处深处 带材料", cave, cs, new NearestStand(Floor(cave, 205, 120), 12), bag);
            yield return new("洞穴 远处深处 无材料", cave, cs, new NearestStand(Floor(cave, 205, 120), 12), none);
            yield return new("洞穴 中距离 带材料", cave, cs, new NearestStand(Floor(cave, 110, 80), 12), bag);
            var mine = CaveMine();
            var mineBag = Scenario.Inventory(500, 0, 236);
            var mineProfile = new NavProfile { PickPower = 35, AxePower = 35 };
            yield return new("岩洞 横穿岩壁", mine, new TilePos(65, 50), new StandAt(new TilePos(82, 44)), mineBag, mineProfile);
            yield return new("岩洞 挖进洞顶", mine, new TilePos(65, 50), new StandAt(new TilePos(62, 28)), mineBag, mineProfile);
            yield return new("岩洞 回上层隧道", mine, new TilePos(65, 50), new StandAt(new TilePos(30, 14)), mineBag, mineProfile);
        }

        // 游戏里存下的慢规划现场,原样跑两遍(第一遍带 JIT),看离线能不能复现、时间花在哪
        static bool ReplayDigBuilt;
        static bool ReplayNoWings;
        // --crop 左右,上,下:只留起点和目标外框四周这么多格,看小窗口能不能快
        static int[] ReplayCrop;
        // --edgesdig:--edges 用现场的镐斧(会挖),默认不挖不搭
        static bool ReplayEdgesDig, ReplayPath;
        static TilePos? FlyDbg;
        static int FlyDbgMinDx;
        static bool ReplayNoHook, ReplayNoWingOnly, ReplayNoDashBee;
        static TilePos? ReplayEdgesAt;

        // digbench --snap <现场> --chainscan [--kind drop|swap|both]:在现场窗口里找"一钩够不着、连钩上得去"的台子(11-16 找联机实测连钩的地方)。
        // 每个站位只报一个,同一个落点只报一次
        static int ChainScan(string path, string[] args)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var dump = PlanDump.Load(path);
            var view = dump.View();
            var p = dump.Profile;
            int kindAt = Array.IndexOf(args, "--kind");
            if (kindAt >= 0 && kindAt + 1 < args.Length)
                p = p with { HookChain = args[kindAt + 1] switch { "swap" => HookChainKind.Swap, "both" => HookChainKind.Both, _ => HookChainKind.Drop } };
            var w = new GridOverlay(view);
            var spots = new HookSpots(view);
            float range = p.HookRangePx - GrappleSim.RangeMargin;
            int reach2 = (int)(range * 2 / NavUnits.TilePx) + 1;
            Console.WriteLine($"现场 {Path.GetFileName(path)} 窗口 ({view.OriginX},{view.OriginY}) {view.Width}x{view.Height} 钩爪射程 {p.HookRangePx} 类 {p.HookChain}");
            var landed = new HashSet<TilePos>();
            int stands = 0, tried = 0, found = 0;
            for (int y = view.OriginY + 4; y < view.OriginY + view.Height - 2 && found < 30 && tried < 40000; y++)
                for (int x = view.OriginX + 2; x < view.OriginX + view.Width - 3 && found < 30 && tried < 40000; x += 2)
                {
                    if (!w.Standable(x, y, p.BodyCols, p.BodyRows)) continue;
                    stands++;
                    var start = AnchorPose.OnGround(x, y).BodyBox(p);
                    double cx = start.Left + p.WidthPx / 2, cy = start.Top + p.HeightPx / 2;
                    foreach (var s in spots.In(x - reach2, y - reach2, x + reach2, y - GrappleSim.MinRise))
                    {
                        double hx = s.Tile.X * 16 + 8, hy = s.Tile.Y * 16 + 8;
                        double d = Math.Sqrt((hx - cx) * (hx - cx) + (hy - cy) * (hy - cy));
                        if (d <= range || d > range * 2) continue;
                        tried++;
                        bool unk = false;
                        var plan = GrappleSim.TryChain(w, p, start, s.Tile, s.Side, s.Platform, ref unk);
                        if (plan == null || !landed.Add(new TilePos(plan.LandCol, plan.LandRow))) continue;
                        found++;
                        Console.WriteLine($"  站 ({x},{y}) → 落 ({plan.LandCol},{plan.LandRow}) 升 {y - plan.LandRow} 行 | 第一钩 ({plan.Lead.Hook.X},{plan.Lead.Hook.Y}) 第二钩 ({plan.Hook.X},{plan.Hook.Y}) {plan.Ticks}帧");
                        break;
                    }
                }
            Console.WriteLine($"站位 {stands} 试 {tried} 找到 {found} 用时 {clock.ElapsedMilliseconds}ms");
            return 0;
        }

        // digbench --snap <现场> --flyscan:在现场窗口里找"普通跳到不了、冲刺跳/骑蜂一条边能到"的落点(11-16 找联机实测冲刺和骑蜂的地方)。
        // 现场里没有冲刺/蜜蜂参数时按克苏鲁之盾、涂蜜护目镜补上。冲刺报横跨 ≥13 列的,骑蜂报升 ≥12 行的
        static int FlyScan(string path)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var dump = PlanDump.Load(path);
            var view = dump.View();
            var p = dump.Profile;
            if (!p.HasDash) p = p with { DashSpeed = 14.5f };
            if (!p.HasBee) p = p with { BeeFlyTicks = 320, BeeHeightPx = p.HeightPx + 16 };
            var table = JumpTable.For(p);
            var w = new GridOverlay(view);
            Console.WriteLine($"现场 {Path.GetFileName(path)} 窗口 ({view.OriginX},{view.OriginY}) {view.Width}x{view.Height} 飞行表 {table.Flight?.PrimCount} 条");
            var seen = new HashSet<TilePos>();
            int dash = 0, bee = 0;
            for (int y = view.OriginY + 6; y < view.OriginY + view.Height - 2 && (dash < 15 || bee < 15); y++)
                for (int x = view.OriginX + 2; x < view.OriginX + view.Width - 3 && (dash < 15 || bee < 15); x += 3)
                {
                    if (!w.Standable(x, y, p.BodyCols, p.BodyRows)) continue;
                    var jumps = table.FromStance(w, x, y, p.BodyCols);
                    foreach (var (dx, dy) in jumps.Flight.Keys)
                    {
                        if (jumps.Get(dx, dy).Count > 0) continue;
                        var to = new TilePos(x + dx, y + dy);
                        if (seen.Contains(to) || !view.Contains(to.X, to.Y) || !w.Standable(to.X, to.Y, p.BodyCols, p.BodyRows)) continue;
                        foreach (var pr in jumps.Flight.Get(dx, dy))
                        {
                            bool isDash = pr.DashAt > 0 && Math.Abs(dx) >= 13 && dash < 15, isBee = pr.Bee && dy <= -12 && bee < 15;
                            if (!isDash && !isBee || pr.Check(w, x, y) != JumpFit.Fits) continue;
                            seen.Add(to);
                            if (isDash) dash++; else bee++;
                            Console.WriteLine($"  {(isDash ? "冲刺" : "骑蜂")} 站 ({x},{y}) → 落 ({to.X},{to.Y}) dx={dx} dy={dy} {pr.Ticks}帧");
                            break;
                        }
                    }
                }
            Console.WriteLine($"冲刺 {dash} 骑蜂 {bee} 用时 {clock.ElapsedMilliseconds}ms");
            return 0;
        }

        static int Replay(string path)
        {
            NavProfiler.Enabled = true;
            var dump = PlanDump.Load(path);
            // --from x,y / --goal x,y:换起点(站地上)和终点(StandAt),同一份地形查别的路段
            int fromAt = Array.IndexOf(Environment.GetCommandLineArgs(), "--from");
            if (fromAt >= 0) { var q = Environment.GetCommandLineArgs()[fromAt + 1].Split(','); dump.StartX = int.Parse(q[0]); dump.StartY = int.Parse(q[1]); dump.StartKind = 0; }
            int goalAt = Array.IndexOf(Environment.GetCommandLineArgs(), "--goal");
            if (goalAt >= 0) { var q = Environment.GetCommandLineArgs()[goalAt + 1].Split(','); dump.GoalX = int.Parse(q[0]); dump.GoalY = int.Parse(q[1]); dump.GoalType = nameof(StandAt); }
            // --ropes N:绳(965)数量改成 N(12-01 A/B:直播克身上只有 5 根绳)
            int ropesAt = Array.IndexOf(Environment.GetCommandLineArgs(), "--ropes");
            if (ropesAt >= 0) { int n = int.Parse(Environment.GetCommandLineArgs()[ropesAt + 1]); dump.Stock = dump.Stock.Where(p => p[0] != 965).Append(new[] { 965, n }).ToArray(); }
            if (ReplayDigBuilt) dump.Profile = dump.Profile with { DigBuilt = true };
            if (ReplayNoWings) dump.Profile = dump.Profile with { WingTimeMax = 0, HookRangePx = 0 };
            if (ReplayNoHook) dump.Profile = dump.Profile with { HookRangePx = 0 };
            if (ReplayNoWingOnly) dump.Profile = dump.Profile with { WingTimeMax = 0 };
            if (ReplayNoDashBee) dump.Profile = dump.Profile with { DashSpeed = 0f, BeeFlyTicks = 0 };
            if (Environment.GetCommandLineArgs().Contains("--dashbee")) dump.Profile = dump.Profile with { DashSpeed = 14.5f, BeeFlyTicks = 320, BeeHeightPx = dump.Profile.HeightPx + 16 };
            // 旧现场没存人鱼(11-09 前):测试存档戴着月亮贝壳,水里是人鱼
            if (Environment.GetCommandLineArgs().Contains("--merman")) dump.Profile = dump.Profile with { Merman = true };
            if (Environment.GetCommandLineArgs().Contains("--halfjump")) dump.Profile = dump.Profile with { GrappleJump145 = false };   // 钩爪松手按 tML 半跳算(11-23 对比用)
            // --sprint 6:冲刺速度换成这个(模拟穿赫尔墨斯靴/骑疾旋鼬),比带速起跳前后的规划耗时(11-23)
            int sprintAt = Array.IndexOf(Environment.GetCommandLineArgs(), "--sprint");
            if (sprintAt >= 0) dump.Profile = dump.Profile with { SprintSpeed = float.Parse(Environment.GetCommandLineArgs()[sprintAt + 1], System.Globalization.CultureInfo.InvariantCulture) };
            var view = dump.View();
            // --noice:去掉薄冰位(11-23 前的规划:薄冰当普通实心),对比用
            if (Environment.GetCommandLineArgs().Contains("--noice"))
            {
                var cells = new NavCell[view.Width * view.Height];
                for (int yy = 0; yy < view.Height; yy++)
                    for (int xx = 0; xx < view.Width; xx++)
                    {
                        var c = view[view.OriginX + xx, view.OriginY + yy];
                        cells[yy * view.Width + xx] = c with { Flags = c.Flags & ~NavCellFlags.ThinIce };
                    }
                view = new GridView(view.OriginX, view.OriginY, view.Width, view.Height, cells, view.Version);
            }
            // --clear x0,y0,x1,y1:把这个矩形里的格清成空气(保留液体),模拟现场后来挖开的台阶
            int clearAt = Array.IndexOf(Environment.GetCommandLineArgs(), "--clear");
            if (clearAt >= 0)
            {
                var q = Environment.GetCommandLineArgs()[clearAt + 1].Split(',').Select(int.Parse).ToArray();
                var cells = new NavCell[view.Width * view.Height];
                for (int yy = 0; yy < view.Height; yy++)
                    for (int xx = 0; xx < view.Width; xx++)
                    {
                        int wx = view.OriginX + xx, wy = view.OriginY + yy;
                        var c = view[wx, wy];
                        bool hit = wx >= q[0] && wx <= q[2] && wy >= q[1] && wy <= q[3];
                        cells[yy * view.Width + xx] = hit ? new NavCell(c.Flags & (NavCellFlags.Water | NavCellFlags.Wall), 0, c.LiquidAmount) : c;
                    }
                view = new GridView(view.OriginX, view.OriginY, view.Width, view.Height, cells, view.Version);
            }
            if (ReplayCrop is { Length: 3 } cr)
            {
                var g = dump.Goal().Requested;
                view = view.Crop(Math.Min(dump.StartX, g.X) - cr[0], Math.Min(dump.StartY, g.Y) - cr[1], Math.Max(dump.StartX, g.X) + cr[0], Math.Max(dump.StartY, g.Y) + cr[2]);
                Console.WriteLine($"裁成 ({view.OriginX},{view.OriginY}) {view.Width}x{view.Height}");
            }
            Console.WriteLine($"现场 {Path.GetFileName(path)}: 窗口 {view.Width}x{view.Height} 起 ({dump.StartX},{dump.StartY}) 目标 {dump.GoalType} ({dump.GoalX},{dump.GoalY}) r={dump.GoalRadius}"
                + $" 库存 {dump.Stock.Length} 种 镐 {dump.Profile.PickPower} 斧 {dump.Profile.AxePower} 挡边 {dump.Blocked.Length} 不管水={dump.IgnoreWater} 不挖={dump.NoDig} 不挖矿={dump.NoMine}");
            Console.WriteLine($"  游戏里 {dump.Status} 展开 {dump.Expanded} {dump.ElapsedMs:0}ms 超时={dump.TimedOut} | {dump.Profiler}");
            // --ascii r:起点/目标周围 r 格画出来。# 实心能挖 X 挖不动 B 盖的 = 平台 | 绳 ~ 水 L 岩浆 ^ 危险 o 有物件 ? 未知 S 起点 G 目标
            int asciiAt = Array.IndexOf(Environment.GetCommandLineArgs(), "--ascii");
            if (asciiAt >= 0)
            {
                int r = int.Parse(Environment.GetCommandLineArgs()[asciiAt + 1]);
                var g = dump.Goal().Requested;
                int x0 = Math.Min(dump.StartX, g.X) - r, x1 = Math.Max(dump.StartX, g.X) + r, y0 = Math.Min(dump.StartY, g.Y) - r, y1 = Math.Max(dump.StartY, g.Y) + r;
                for (int y = y0; y <= y1; y++)
                {
                    var sb = new System.Text.StringBuilder($"{y,5} ");
                    for (int x = x0; x <= x1; x++)
                    {
                        if (x == dump.StartX && y == dump.StartY) { sb.Append('S'); continue; }
                        if (x == g.X && y == g.Y) { sb.Append('G'); continue; }
                        if (!view.Contains(x, y)) { sb.Append(' '); continue; }
                        var c = view[x, y];
                        char ch = c.Has(NavCellFlags.Unknown) ? '?' : c.Has(NavCellFlags.Unbreakable) && c.Has(NavCellFlags.Solid) ? 'X'
                            : c.Has(NavCellFlags.Built) && c.Has(NavCellFlags.Solid) ? 'B' : c.Has(NavCellFlags.Slippery) ? 'I' : c.Has(NavCellFlags.Solid) ? '#' : c.Has(NavCellFlags.PlatTop) ? '='
                            : c.Has(NavCellFlags.Rope) ? '|' : c.Has(NavCellFlags.Lava) ? 'L' : c.Has(NavCellFlags.Water) ? '~' : c.Has(NavCellFlags.Hazard) ? '^'
                            : c.Has(NavCellFlags.Occupied) ? 'o' : '.';
                        sb.Append(ch);
                    }
                    Console.WriteLine(sb.ToString());
                }
                Console.WriteLine($"cols {x0}..{x1}");
                return 0;
            }
            // --swimdbg x,y,steer,ticks:从这个站位按住跳(+方向)逐帧走水里物理,再跑一次水里连接器
            int sdi = Array.IndexOf(Environment.GetCommandLineArgs(), "--swimdbg");
            if (sdi >= 0)
            {
                var q = Environment.GetCommandLineArgs()[sdi + 1].Split(",").Select(int.Parse).ToArray();
                var prof = dump.Profile;
                var w0 = new GridOverlay(view);
                var tb = JumpTable.For(prof).FromStance(w0, q[0], q[1], prof.BodyCols);
                var ft = tb.Flight ?? tb;
                byte c = (byte)(JumpTable.CtlJump | (q[2] > 0 ? JumpTable.CtlRight : q[2] < 0 ? JumpTable.CtlLeft : 0));
                var ctl = Enumerable.Repeat(c, q[3]).ToArray();
                foreach (var line in ft.SwimDebug(w0, q[0], q[1], ctl)) Console.WriteLine("    " + line);
                var sw2 = Stopwatch.StartNew();
                JumpTable.SwimCheckDbg = (p, ww, cx, cy) =>
                {
                    if (p == null) { Console.WriteLine($"    抓不到 落点≈({cx},{cy})"); return; }
                    string why = "";
                    foreach (var o in p.Swept) { var c = ww[cx + o.X, cy + o.Y]; if (c.Has(GridOverlay.JumpForbidden & ~NavCellFlags.Water & ~NavCellFlags.Wade)) { why = $"扫过({cx + o.X},{cy + o.Y}){c.Flags}"; break; } }
                    Console.WriteLine($"    复核不合 ({cx + p.Dx},{cy + p.Dy}) d=({p.Dx},{p.Dy}) 落脚列{p.LandMinCol}..{p.LandMaxCol} LandDx{p.LandDx} {why}");
                };
                var got = ft.SwimConnect(w0, q[0], q[1], dump.Goal().Requested, q.Length > 4 ? q[4] : 1500, 24, out int ex);
                JumpTable.SwimCheckDbg = null;
                Console.WriteLine($"  水里连接器 落地{JumpTable.SwimDbg[0]} 水底{JumpTable.SwimDbg[1]} 截{JumpTable.SwimDbg[2]} 不稳{JumpTable.SwimDbg[3]} 不合{JumpTable.SwimDbg[4]} 超时{JumpTable.SwimDbg[5]} 再湿{JumpTable.SwimDbg[6]} 出界{JumpTable.SwimDbg[7]} 撞{JumpTable.SwimDbg[8]} 合{JumpTable.SwimDbg[9]}");
                Console.WriteLine($"  水里连接器 {sw2.Elapsed.TotalMilliseconds:0.0}ms 展开 {ex} 段 落点 {got.Count}: " + string.Join(" ", got.Select(g => $"({q[0] + g.Dx},{q[1] + g.Dy})t{g.Ticks}")));
            }
            // --flydbg x,y,minDx:列出这个站位往右(minDx<0 往左)远处能落脚的飞行键,每条轨迹被哪一格挡住
            if (FlyDbg is { } fd)
            {
                var prof = dump.Profile;
                var w0 = new GridOverlay(view);
                var fl = JumpTable.For(prof).FromStance(w0, fd.X, fd.Y, prof.BodyCols).Flight;
                Console.WriteLine($"  飞行表 {fl.Keys.Count} 键 {fl.PrimCount} 条 冲刺{prof.SprintSpeed} 翼速{prof.WingRunSpeed} 跑速{prof.MaxRunSpeed}");
                var sw = Stopwatch.StartNew();
                int ab = Array.IndexOf(Environment.GetCommandLineArgs(), "--airbudget");
                int airBudget = ab >= 0 ? int.Parse(Environment.GetCommandLineArgs()[ab + 1]) : 2500;
                int ag = Array.IndexOf(Environment.GetCommandLineArgs(), "--airgreed");
                if (ag >= 0) JumpTable.AirGreed = float.Parse(Environment.GetCommandLineArgs()[ag + 1]);
                fl.AirConnect(w0, fd.X, fd.Y, dump.Goal().Requested, 50, 24, out _);   // 先热一下,计时不含 JIT
                JumpTable.AirGridTicks = JumpTable.AirFieldTicks = JumpTable.AirCaptureTicks = JumpTable.AirCaptures = 0;
                sw.Restart();
                var air = fl.AirConnect(w0, fd.X, fd.Y, dump.Goal().Requested, airBudget, 24, out int airExp);
                Console.WriteLine($"  连接器 {sw.Elapsed.TotalMilliseconds:0.0}ms 展开 {airExp} 段 落点 {air.Count}:");
                Console.WriteLine($"    读格 {JumpTable.AirGridTicks * 1000.0 / Stopwatch.Frequency:0.0}ms 距离场 {JumpTable.AirFieldTicks * 1000.0 / Stopwatch.Frequency:0.0}ms 重算 {JumpTable.AirCaptures} 次 {JumpTable.AirCaptureTicks * 1000.0 / Stopwatch.Frequency:0.0}ms");
                foreach (var ap in air.OrderBy(q => -q.Dx))
                    Console.WriteLine($"    -> ({fd.X + ap.Dx},{fd.Y + ap.Dy}) d=({ap.Dx},{ap.Dy}) {ap.Ticks}t apex{ap.ApexRow} 按键{string.Concat(ap.Controls.Select(c => (char)(48 + c)))}");
                int shown = 0;
                foreach (var (dx, dy) in fl.Keys.OrderBy(k => -Math.Abs(k.Dx)))
                {
                    if (FlyDbgMinDx >= 0 ? dx < FlyDbgMinDx : dx > FlyDbgMinDx) continue;
                    if (!w0.Standable(fd.X + dx, fd.Y + dy, prof.BodyCols, prof.BodyRows)) continue;
                    if (++shown > 40) break;
                    var sb = new System.Text.StringBuilder($"    ({fd.X + dx},{fd.Y + dy}) d=({dx},{dy}):");
                    foreach (var prim in fl.Get(dx, dy))
                    {
                        var fit = prim.Check(w0, fd.X, fd.Y);
                        string why = "";
                        if (fit != JumpFit.Fits)
                            foreach (var o in prim.Swept)
                            {
                                var c = w0[fd.X + o.X, fd.Y + o.Y];
                                if (c.Has(GridOverlay.JumpForbidden)) { why = $"@({fd.X + o.X},{fd.Y + o.Y}){c.Flags}"; break; }
                            }
                        sb.Append($" [{fit} h{prim.HoldTicks}{(prim.ReflapAt > 0 ? $"r{prim.ReflapAt}+{prim.ReflapHold}" : "")} s{prim.Steer}/{prim.SteerDelay} apex{prim.ApexRow} {why}]");
                    }
                    Console.WriteLine(sb.ToString());
                }
                return 0;
            }
            // --edges x,y:只列这个地面站位能生成的边(不挖不搭的配置),查"为什么连旁边都走不过去"
            // --map x0,y0,x1,y1:把快照里这一片画出来(# 实心 / 斜块 ~ 水 - 平台 + 家具等不实心 . 空)
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--map") is int mi && mi >= 0)
            {
                var q = Environment.GetCommandLineArgs()[mi + 1].Split(',').Select(int.Parse).ToArray();
                for (int my = q[1]; my <= q[3]; my++)
                {
                    var sb = new System.Text.StringBuilder($"{my,5} ");
                    for (int mx = q[0]; mx <= q[2]; mx++)
                    {
                        var c = view[mx, my];
                        sb.Append(c.Has(NavCellFlags.Unknown) ? '?' : c.Has(NavCellFlags.Solid) ? (c.Shape == TileShape.Full ? '#' : '/') : c.Has(NavCellFlags.PlatTop) ? '-' : c.Has(NavCellFlags.Water) ? '~' : c.Has(NavCellFlags.Occupied) ? '+' : '.');
                    }
                    Console.WriteLine(sb.ToString());
                }
                Console.WriteLine($"      x0={q[0]}");
                return 0;
            }
            if (ReplayEdgesAt is { } at)
            {
                var bare = ReplayEdgesDig ? dump.Profile : dump.Profile with { PickPower = 0, AxePower = 0 };
                if (Environment.GetCommandLineArgs().Contains("--wetdig")) bare = bare with { WetDig = true };
                var gen = new EdgeGen(new EdgeGenContext { Profile = bare, Jumps = JumpTable.For(bare), Envelope = new NavEnvelope(-100000, 100000), Target = dump.Goal().Requested });
                var edges = new List<NavEdge>();
                var pose = AnchorPose.OnGround(at.X, at.Y);
                var world = new GridOverlay(view);
                Console.WriteLine($"  站位 ({at.X},{at.Y}) 能站={world.Standable(at.X, at.Y, bare.BodyCols, bare.BodyRows)} 身体格={world.BodyFlags(at.X, at.Y, bare.BodyCols, bare.BodyRows)}");
                for (int col = 0; col < bare.BodyCols; col++)
                {
                    var under = world[at.X + col, at.Y + 1];
                    Console.WriteLine($"  脚下 ({at.X + col},{at.Y + 1}) {under.Flags} 挖{under.MineTicks}t 能清={TileRules.CanClear(world, new TilePos(at.X + col, at.Y + 1), bare)}");
                }
                // --cells:把站位周围 9x9 每格的标记打出来(11-23 查狩猎"只出一条边")
                if (Environment.GetCommandLineArgs().Contains("--cells"))
                    for (int cy = at.Y - 6; cy <= at.Y + 2; cy++)
                        for (int cx = at.X - 4; cx <= at.X + 4; cx++)
                        {
                            var c = world[cx, cy];
                            if (c.Flags != NavCellFlags.None) Console.WriteLine($"    格 ({cx},{cy}) {c.Flags} 形{c.Shape}{(c.LiquidAmount > 0 ? $" 液{c.LiquidAmount}" : "")}");
                        }
                gen.Expand(pose, world, ResourceVector.Empty, edges);
                foreach (var e in edges.OrderBy(e => e.Kind.ToString()).ThenBy(e => e.To.Tile.X))
                    Console.WriteLine($"    {e.Kind} -> ({e.To.Tile.X},{e.To.Tile.Y}) {e.To.Kind} {e.Ticks}t 改{e.Edits.Length}"
                        + (e.Jump is { } jj ? $" [h{jj.HoldTicks} apex{jj.ApexRow} 砸冰={jj.BreaksIce} 连接器={(jj.Controls != null ? jj.Controls.Length : 0)} 飞={jj.FastAir} 水={jj.Swim}]" : "")
                        + (e.Grapple is { } gp ? $" 钩({gp.Hook.X},{gp.Hook.Y}) 瞄({gp.AimX:0},{gp.AimY:0}) 挂 left={gp.HangLeft:0.0} 脚底={gp.HangTop + bare.HeightPx:0.0} hold={gp.ReleaseHold} steer={gp.Steer}/{gp.SteerDelay}/{gp.SteerTicks} 最高脚行={gp.ApexRow}{(gp.JumpLead ? $" 起跳出钩@{gp.JumpFireAt}" : gp.Chained ? " 连钩" : "")}" : ""));
                Console.WriteLine($"  共 {edges.Count} 条 看到未知={gen.SawUnknown}");
                Console.WriteLine($"  挂着挖:挂点{EdgeGen.HookDigHangs} 正上方{EdgeGen.HookDigNoSide} 格不行{EdgeGen.HookDigCellBad} 口子空{EdgeGen.HookDigEmpty} 没地板{EdgeGen.HookDigNoFloor} 重放变{EdgeGen.HookDigReplay} 落不住{EdgeGen.HookDigNoLand} 出边{EdgeGen.HookDigEmitted}");
                return 0;
            }
            EdgeGen.AirRunAt = new();
            for (int round = 0; round < 2; round++)
            {
                Delta.ResetStats();
                NavProfiler.Reset();
                var clock = Stopwatch.StartNew();
                var plan = RoutePlanner.Plan(view, dump.Profile, dump.Start, dump.Goal(), dump.StockVector(), default,
                    dump.IgnoreWater, dump.NoDig, dump.NoMine, dump.BlockedMoves());
                var r = plan.Result;
                string kinds = string.Join(" ", r.Path.GroupBy(e => e.Kind).Select(g => $"{g.Key}x{g.Count()}"));
                Console.WriteLine($"  离线第 {round + 1} 遍 {r.Status}{(plan.TimedOut ? " 超时" : "")} 展开 {r.Expanded} {clock.Elapsed.TotalMilliseconds:0}ms 边 {r.Path.Count} {kinds} | {Sum(r.Path)}");
                Console.WriteLine($"    跳跃缓存 命中{EdgeGen.JumpHit} 现算{EdgeGen.JumpMiss} 有修改{EdgeGen.JumpEdited}"); EdgeGen.JumpHit = EdgeGen.JumpMiss = EdgeGen.JumpEdited = 0;
                Console.WriteLine($"    起跳出钩边 {EdgeGen.JumpHookEmitted}"); EdgeGen.JumpHookEmitted = 0; if (EdgeGen.HookDig) { Console.WriteLine($"    挂着挖:挂点{EdgeGen.HookDigHangs} 正上方{EdgeGen.HookDigNoSide} 格不行{EdgeGen.HookDigCellBad} 口子空{EdgeGen.HookDigEmpty} 没地板{EdgeGen.HookDigNoFloor} 重放变{EdgeGen.HookDigReplay} 落不住{EdgeGen.HookDigNoLand} 出边{EdgeGen.HookDigEmitted}"); EdgeGen.HookDigHangs = EdgeGen.HookDigNoSide = EdgeGen.HookDigCellBad = EdgeGen.HookDigEmpty = EdgeGen.HookDigNoFloor = EdgeGen.HookDigReplay = EdgeGen.HookDigNoLand = EdgeGen.HookDigEmitted = 0; }
                Console.WriteLine($"    {Delta.StatsLine()} | {NavProfiler.Report()}");
                Console.WriteLine($"    跳 {NavProfiler.Calls[NavProfiler.Jumps]} 次 平均 {NavProfiler.Ticks[NavProfiler.Jumps] * 1e6 / Stopwatch.Frequency / Math.Max(1, NavProfiler.Calls[NavProfiler.Jumps]):0}us | 走 {NavProfiler.Calls[NavProfiler.Walk]} 次");
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "--primsim") is int ps and >= 0 && round == 0)
                {
                    int want = int.Parse(Environment.GetCommandLineArgs()[ps + 1]);   // 第几条边(从 1 数)
                    var e = r.Path[want - 1];
                    var tbl = JumpTable.For(dump.Profile);
                    tbl = (e.Jump.StartDropPx > 0 ? tbl.LowStart : tbl);
                    tbl = e.Jump.FastAir ? tbl.Flight : tbl;
                    Console.WriteLine($"  第 {want} 条 {e.Kind} ({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y}) hold={e.Jump.HoldTicks} re={e.Jump.ReflapAt}+{e.Jump.ReflapHold} flap={e.Jump.FlapOn}/{e.Jump.FlapOff}/{e.Jump.FlapUntil} 起跳低{e.Jump.StartDropPx} 跳速{dump.Profile.JumpSpeed} 跳帧{dump.Profile.JumpHeightTicks} 重力{dump.Profile.Gravity}");
                    if (e.Jump.Swim)
                    {
                        foreach (var line in tbl.SwimDebug(new GridOverlay(view), e.From.Tile.X, e.From.Tile.Y, e.Jump.Controls)) Console.WriteLine("    " + line);
                        goto primDone;
                    }
                    int i = 0;
                    foreach (var st in tbl.Replay(e.Jump, e.Jump.Ticks)) Console.WriteLine($"    {++i} {e.From.Tile.X * 16 + st.Left:0.0} {(e.From.Tile.Y + 1) * 16 + st.Bottom:0.0} {st.Vx:0.00} {st.Vy:0.00}{(st.Held ? "J" : "")}");
                }
                primDone:
                if (ReplayPath && round == 0)
                    foreach (var e in r.Path)
                        Console.WriteLine($"      {e.Kind} ({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y}) 改{e.Edits.Length} 挖{e.TilesCleared} t{e.Ticks}{(e.Grapple is { } gq ? $" 钩({gq.Hook.X},{gq.Hook.Y}) 挂left={gq.HangLeft:0} 挂脚底={gq.HangTop + dump.Profile.HeightPx:0} hold={gq.ReleaseHold} 二段跳@{gq.ReleaseExtraAt}" : "")}{(e.Jump != null ? $" hold={e.Jump.HoldTicks}{(e.Jump.ReflapAt > 0 ? $" 复飞@{e.Jump.ReflapAt}+{e.Jump.ReflapHold}" : "")}{(e.Jump.Controls != null ? $" 连接器{e.Jump.Controls.Length}帧" : "")} steer={e.Jump.Steer}/{e.Jump.SteerDelay}/{e.Jump.SteerTicks} 跑{e.Jump.RunUpTiles} 落left={e.Jump.LandLeft:0.0} 落vx={e.Jump.LandVx:0.00} 落列{e.Jump.LandDx} 滑列{e.Jump.SlideMinCol}..{e.Jump.SlideMaxCol} 落踩{e.Jump.LandMinCol}..{e.Jump.LandMaxCol}" : "")}");
                Console.WriteLine($"    连接器 触发{EdgeGen.AirCalls} 现算{EdgeGen.AirRunsTotal} 落点{EdgeGen.AirFound} 出边{EdgeGen.AirEmitted}");
                Console.WriteLine($"    水里起跳 现算{EdgeGen.SwimRunsTotal} 落点{EdgeGen.SwimFound} 出边{EdgeGen.SwimEmitted}");
                EdgeGen.SwimRunsTotal = EdgeGen.SwimFound = EdgeGen.SwimEmitted = 0;
                if (EdgeGen.AirRunAt != null) Console.WriteLine("    连接器站位 " + string.Join(" ", EdgeGen.AirRunAt.Select(a => $"({a.X},{a.Y}){a.Found}")));
                EdgeGen.AirRunAt = new();
                EdgeGen.AirCalls = EdgeGen.AirRunsTotal = EdgeGen.AirFound = EdgeGen.AirEmitted = 0;
                Console.WriteLine($"    飞 改过{EdgeGen.FlEditCalls} 没改{EdgeGen.FlPlainCalls} 键{EdgeGen.FlKeys} 落点{EdgeGen.FlLand} 查{EdgeGen.FlChecks} 出{EdgeGen.FlEmit} 查落点{EdgeGen.FlLandTicks * 1000 / Stopwatch.Frequency}ms");
                EdgeGen.FlKeys = EdgeGen.FlLand = EdgeGen.FlChecks = EdgeGen.FlEmit = EdgeGen.FlLandTicks = EdgeGen.FlEditCalls = EdgeGen.FlPlainCalls = 0;
            }
            return 0;
        }

        // 用现场窗口按 CorridorField 的规则拼粗格,跑走廊规划,画图。走廊 no_route 时看是哪一层把路断了:
        // 'r' 是从起点能到的粗格,其余字符同 CorridorPlanner.Render
        static int Coarse(string path)
        {
            var dump = PlanDump.Load(path);
            var view = dump.View();
            int cell = CoarseGrid.Cell;
            int x0 = view.OriginX, y0 = view.OriginY, cols = view.Width / cell, rows = view.Height / cell;
            var cells = new CoarseCell[cols * rows];
            for (int cy = 0; cy < rows; cy++)
                for (int cx = 0; cx < cols; cx++)
                {
                    int air = 0, solid = 0, water = 0, lava = 0, unknown = 0, unmineable = 0, stand = 0, cracked = 0, spot = CoarseCell.NoSpot, spotRank = -1, hard = 0;
                    for (int ty = 0; ty < cell; ty++)
                        for (int tx = 0; tx < cell; tx++)
                        {
                            int x = x0 + cx * cell + tx, y = y0 + cy * cell + ty;
                            var c = view[x, y];
                            if (c.Has(NavCellFlags.Unknown)) { unknown++; continue; }
                            bool wet = c.Has(NavCellFlags.Water | NavCellFlags.Honey | NavCellFlags.Lava);
                            if (c.Has(NavCellFlags.Lava)) lava++; else if (wet) water++;
                            if (c.Has(NavCellFlags.Solid) && !c.Has(NavCellFlags.Cracked))
                            {
                                solid++;
                                if (c.Has(NavCellFlags.Unbreakable)) { unmineable++; hard |= 1 << (ty * cell + tx); }
                                continue;
                            }
                            air++;
                            if (c.Has(NavCellFlags.Cracked)) { cracked++; continue; }
                            var below = view[x, y + 1];
                            bool footing = below.Has(NavCellFlags.Solid | NavCellFlags.PlatTop) && !below.Has(NavCellFlags.Cracked | NavCellFlags.Spike);
                            if (footing && !wet) stand++;
                            int rank = (wet ? 0 : 4) + (footing ? 2 : 0) + (ty >= cell / 2 ? 1 : 0);
                            if (rank > spotRank) { spotRank = rank; spot = ty * cell + tx; }
                        }
                    cells[cy * cols + cx] = new CoarseCell((byte)air, (byte)solid, (byte)water, (byte)lava, (byte)unknown, (byte)unmineable, (byte)spot, (byte)stand, (byte)cracked, Walls: CoarseCell.WallsOf(hard), HRows: CoarseCell.HRowsOf(hard), VCols: CoarseCell.VColsOf(hard));
                }
            var grid = new CoarseGrid(x0, y0, cols, rows, cells);
            var start = new TilePos(dump.StartX, dump.StartY);
            var goal = new TilePos(dump.GoalX, dump.GoalY);
            var opt = new CorridorOptions { AllowDig = !dump.NoDig && !dump.NoMine, AllowWater = dump.IgnoreWater };
            var result = CorridorPlanner.Plan(grid, start, goal, opt);
            Console.WriteLine($"粗格 {cols}x{rows} 原点 ({x0},{y0}) 起 ({start.X},{start.Y}) 终 ({goal.X},{goal.Y}): {(result.Found ? "找到" : result.Reason)} 展开 {result.Expanded} 航点 {result.Waypoints.Count} 挖 {result.DigCells}");
            var map = CorridorPlanner.Render(grid, result, start, goal).Split('\n');
            if (!result.Found)
            {
                // 从起点、终点各泛洪一次,标出能到的格:起点那片 'r',终点那片 'g'
                bool[] Flood(TilePos from)
                {
                    var seen = new bool[cols * rows];
                    var (sx, sy) = grid.CellOf(from);
                    var queue = new Queue<(int, int)>();
                    if (grid.Contains(sx, sy)) { queue.Enqueue((sx, sy)); seen[sy * cols + sx] = true; }
                    while (queue.Count > 0)
                    {
                        var (cx, cy) = queue.Dequeue();
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = cx + dx, ny = cy + dy;
                                if (!grid.Contains(nx, ny) || seen[ny * cols + nx]) continue;
                                if (!CorridorPlanner.Passable(grid[nx, ny], opt)) continue;
                                if (dx != 0 && dy != 0 && !CorridorPlanner.Passable(grid[cx + dx, cy], opt) && !CorridorPlanner.Passable(grid[cx, cy + dy], opt)) continue;
                                seen[ny * cols + nx] = true;
                                queue.Enqueue((nx, ny));
                            }
                    }
                    return seen;
                }
                var fromStart = Flood(start);
                var fromGoal = Flood(goal);
                Console.WriteLine($"起点那片 {fromStart.Count(b => b)} 格,终点那片 {fromGoal.Count(b => b)} 格");
                for (int cy = 0; cy < rows; cy++)
                {
                    var line = map[cy].ToCharArray();
                    for (int cx = 0; cx < cols; cx++)
                        if (line[cx] is '.' or ' ' or '+' or '#')
                        {
                            if (fromStart[cy * cols + cx]) line[cx] = 'r';
                            else if (fromGoal[cy * cols + cx]) line[cx] = 'g';
                        }
                    map[cy] = new string(line);
                }
            }
            for (int cy = 0; cy < rows; cy++) Console.WriteLine($"{y0 + cy * cell,5} {map[cy]}");
            return 0;
        }

        public static int Run(string[] args)
        {
            ReplayDigBuilt = args.Contains("--digbuilt");
            ReplayNoWings = args.Contains("--nowings");
            ReplayEdgesDig = args.Contains("--edgesdig");
            ReplayPath = args.Contains("--path");
            int fdi = Array.IndexOf(args, "--flydbg");
            if (fdi >= 0) { var q = args[fdi + 1].Split(','); FlyDbg = new TilePos(int.Parse(q[0]), int.Parse(q[1])); FlyDbgMinDx = int.Parse(q[2]); }
            if (args.Contains("--noflyedit")) EdgeGen.FlightsAfterEdits = false;
            if (args.Contains("--nodigfirst")) RoutePlanner.DigFirst = false;
            if (args.Contains("--nomargin")) JumpPrim.UseMargin = false;
            if (args.Contains("--noslide")) JumpPrim.CheckSlide = false;   // 刹车最远点不查(12-01 对比用)
            if (args.Contains("--noice2")) JumpPrim.CheckIce = false;   // 冰上落地按干地刹车(12-01 改前对比用)
            if (args.Contains("--icedbg")) EdgeGen.IceDbg = Console.WriteLine;   // 换冰生成器逐条打印(11-23)
            if (args.Contains("--hookdig")) EdgeGen.HookDig = true;          // 钩爪+挖掘(11-23 起默认开)
            if (args.Contains("--nohookdig")) EdgeGen.HookDig = false;
            if (args.Contains("--nojumphook")) EdgeGen.JumpHooks = false;
            if (args.Contains("--jumphooktrace")) GrappleSim.JumpHookTrace = true;
            if (args.Contains("--noslopepull")) GrappleSim.SlopePull = false;   // 拉的路上蹭斜坡就作废(11-23 A 之前)
            int cropAt = Array.IndexOf(args, "--crop");
            if (cropAt >= 0 && cropAt + 1 < args.Length) ReplayCrop = args[cropAt + 1].Split(',').Select(int.Parse).ToArray();
            ReplayNoHook = args.Contains("--nohook");
            ReplayNoDashBee = args.Contains("--nodashbee");
            ReplayNoWingOnly = args.Contains("--nowingonly");
            int edgesAt = Array.IndexOf(args, "--edges");
            if (edgesAt >= 0 && edgesAt + 1 < args.Length && args[edgesAt + 1].Split(',') is [var ex, var ey])
                ReplayEdgesAt = new TilePos(int.Parse(ex), int.Parse(ey));
            if (args.Contains("--trace")) RoutePlanner.Trace = Console.WriteLine;
            int budgetAt = Array.IndexOf(args, "--budget");
            if (budgetAt >= 0 && budgetAt + 1 < args.Length && int.TryParse(args[budgetAt + 1], out int budget))
            {
                RoutePlanner.BudgetOverride = budget;
                RoutePlanner.PlanSecondsOverride = 600;
            }
            if (args.Contains("--nopatch")) EdgeGen.PatchMinEdits = int.MaxValue;
            // --wettable:量水下跳跃表建一次多久(11-22)
            if (args.Contains("--wettable"))
            {
                var sw0 = Stopwatch.StartNew(); var dryT = JumpTable.For(new NavProfile { DashSpeed = 14.5f, MaxRunSpeed = 3.3f }); long a = sw0.ElapsedMilliseconds;
                var wetT = JumpTable.WetFor(new NavProfile { DashSpeed = 14.5f, MaxRunSpeed = 3.3f }); long b = sw0.ElapsedMilliseconds - a;
                Console.WriteLine($"干地表 {a}ms {dryT.PrimCount} 条;水下表 {b}ms {wetT.PrimCount} 条 键 {wetT.Keys.Count}");
                return 0;
            }
            // --carrytable:量带速起跳表(11-23)多花的建表时间:同一个人不穿靴子 / 穿靴子(冲刺 6)/ 骑疾旋鼬
            if (args.Contains("--carrytable"))
            {
                foreach (var (name, p) in new[] { ("没冲刺", new NavProfile { MaxRunSpeed = 3.01f }), ("靴子", new NavProfile { MaxRunSpeed = 3.02f, SprintSpeed = 6f }),
                    ("疾旋鼬", new NavProfile { MaxRunSpeed = 3.03f, SprintSpeed = 6.5f, RunAcceleration = 0.32f, HeightPx = 46 }) })
                {
                    var sw0 = Stopwatch.StartNew(); var t = JumpTable.For(p); long ms = sw0.ElapsedMilliseconds;
                    Console.WriteLine($"{name}:建表 {ms}ms 普通表 {t.PrimCount} 条,带速表 {t.CarryTables.Count} 张 {t.CarryTables.Sum(c => c.PrimCount)} 条 键 {t.CarryTables.Sum(c => c.Keys.Count)}");
                }
                return 0;
            }
            if (args.Contains("--nochain")) EdgeGen.ChainGrapples = false;
            // --buildpen N:搭一块方块/放一根绳的罚换成 N 帧,和默认 600 做 A/B;0 = 不做加罚重搜(11-10 以前的行为)
            int penAt = Array.IndexOf(args, "--buildpen");
            if (penAt >= 0 && penAt + 1 < args.Length && float.TryParse(args[penAt + 1], out float pen))
                RoutePlanner.RefinePrices = pen <= 0 ? null : PriceTableCost.Mid with { PerBlockPlaced = pen, PerRopeLine = pen };
            int pjAt = Array.IndexOf(args, "--pjdx");
            if (pjAt >= 0 && pjAt + 1 < args.Length && int.TryParse(args[pjAt + 1], out int pjdx))
                EdgeGen.PlaceJumpMaxDx = pjdx;
            int plentyAt = Array.IndexOf(args, "--plenty");
            if (plentyAt >= 0 && plentyAt + 1 < args.Length && int.TryParse(args[plentyAt + 1], out int plenty))
                LabelSearch.PlentyStock = plenty;
            int snapAt = Array.IndexOf(args, "--snap");
            if (snapAt >= 0 && snapAt + 1 < args.Length && args.Contains("--chainscan")) return ChainScan(args[snapAt + 1], args);
            if (snapAt >= 0 && snapAt + 1 < args.Length && args.Contains("--flyscan")) return FlyScan(args[snapAt + 1]);
            if (snapAt >= 0 && snapAt + 1 < args.Length) return args.Contains("--coarse") ? Coarse(args[snapAt + 1]) : Replay(args[snapAt + 1]);

            var profile = new NavProfile { PickPower = 65 };
            bool quick = args.Contains("--quick");
            int onlyAt = Array.IndexOf(args, "--only");
            string only = onlyAt >= 0 && onlyAt + 1 < args.Length ? args[onlyAt + 1] : null;
            int fixedBudget = quick ? 500 : 3000;
            NavProfiler.Enabled = true;
            if (args.Contains("--nosum")) LabelSearch.GreedySum = false;
            if (args.Contains("--trace")) RoutePlanner.Trace = Console.WriteLine;

            // 热身:第一次跑带 JIT 编译的时间
            var warm = Cases().First();
            RoutePlanner.Plan(warm.View, profile, AnchorPose.OnGround(warm.Start.X, warm.Start.Y), warm.Goal, warm.Stock);

            foreach (var c in Cases())
            {
                if (only != null && !c.Name.Contains(only)) continue;
                // 纯搜索:固定展开数,量每秒展开多少。贪心权重、同站位只留一条,和游戏里只挖那一轮一样
                Delta.ResetStats();
                NavProfiler.Reset();
                var clock = Stopwatch.StartNew();
                var raw = LabelSearch.Run(new SearchRequest
                {
                    View = c.View,
                    Profile = c.Profile ?? profile,
                    Start = AnchorPose.OnGround(c.Start.X, c.Start.Y),
                    Goal = c.Goal,
                    Stock = c.Stock,
                    Policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(12, 24), DominanceMode.IgnoreEdits),
                    Envelope = new NavEnvelope(-1000, 1000),
                    HeuristicWeight = 64f,
                    MaxExpansions = fixedBudget
                });
                double ms = clock.Elapsed.TotalMilliseconds;
                Console.WriteLine($"[{c.Name}] 纯搜索 {raw.Status} 展开 {raw.Expanded} 生成 {raw.Generated} {ms:0}ms = {raw.Expanded / Math.Max(1e-3, ms / 1000):0}/s 边 {raw.Path.Count}");
                Console.WriteLine($"    {Delta.StatsLine()} | {NavProfiler.Report()}");

                if (quick) continue;
                // 完整流程,和游戏里一样 12 秒上限
                Delta.ResetStats();
                NavProfiler.Reset();
                clock.Restart();
                var plan = RoutePlanner.Plan(c.View, c.Profile ?? profile, AnchorPose.OnGround(c.Start.X, c.Start.Y), c.Goal, c.Stock);
                ms = clock.Elapsed.TotalMilliseconds;
                var r = plan.Result;
                string kinds = string.Join(" ", r.Path.GroupBy(e => e.Kind).Select(g => $"{g.Key}x{g.Count()}"));
                Console.WriteLine($"[{c.Name}] 完整流程 {r.Status}{(plan.TimedOut ? " 超时" : "")} 展开 {r.Expanded} {ms:0}ms 边 {r.Path.Count} {kinds} | {Sum(r.Path)}");
                Console.WriteLine($"    {Delta.StatsLine()} | {NavProfiler.Report()}");
            }
            return 0;
        }
    }
}
#endif
