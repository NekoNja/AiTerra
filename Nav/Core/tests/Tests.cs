// 回归断言:dotnet run --project tests/Harness.csproj -- test
#if NAV_HARNESS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AiTerra.Nav.Game;

namespace AiTerra.Nav.Core.Tests
{
    public static class Tests
    {
        static int _pass, _fail;

        static void T(string name, bool ok, string detail = "")
        {
            if (ok) _pass++;
            else { _fail++; Console.WriteLine($"FAIL {name} {detail}"); }
        }

        static bool Throws<E>(Action action) where E : Exception
        {
            try { action(); return false; }
            catch (E) { return true; }
        }

        static string _only;

        static void Section(string name, Action body)
        {
            if (_only != null && _only != name) return;
            var clock = Stopwatch.StartNew();
            body();
            Console.WriteLine($"[{name}] {clock.ElapsedMilliseconds}ms");
        }

        public static int RunAll(List<Scenario> scenes, string only = null)
        {
            _only = only;
            Section("Findings", Findings);
            Section("Basics", Basics);
            Section("Delta_", Delta_);
            Section("JumpTable_", JumpTable_);
            Section("Moves", Moves);
            Section("Falls", Falls);
            Section("Climbing", Climbing);
            Section("Ropes", Ropes);
            Section("Placement", Placement);
            Section("Goals", Goals);
            Section("ResultSemantics", ResultSemantics);
            Section("Envelopes", Envelopes);
            Section("Loader", Loader);
            Section("Campaigns", Campaigns);
            Section("Gates", () => Gates(scenes));
            Section("Protocol", () => Protocol(scenes));
            Section("Closure", () => Closure(scenes));
            Section("Exec", () => Exec(scenes));
            Section("HalfStart", HalfStart);
            Section("HookSprint", () => HookSprintBench.Checks(T));
            Section("PlannerGoals", PlannerGoals);
            Section("IceLanding", IceLanding);
            Section("MineUp", MineUp);
            Section("Water", Water);
            Section("LavaWade", LavaWade);
            Section("HotTiles", HotTiles);
            Section("Day2", Day2);
            Section("NavPlant",NavPlant);
            Section("SmoothJumps", SmoothJumps);
            Section("DungeonLedge", DungeonLedge);
            Section("PlatBody", PlatBody);
            Section("LegacyGoals", LegacyGoals);
            Section("Wings", Wings);
            Section("Grapples", Grapples);
            Section("Cruises", Cruises);
            Section("CaveCabins", CaveCabins);
            Section("SwimOut", SwimOut);
            Section("SwimAcross", SwimAcross);
            Section("Corridor", Corridor);
            Section("CarryJump", CarryJump);
            Section("BuildPenalty", BuildPenalty);
            Section("Honey1119", Honey1119);
            Section("Blast1122", Blast1122);
            Section("WetPit1123", WetPit1123);
            Section("HuntLake1123", HuntLake1123);
            Section("FurniturePass1123", FurniturePass1123);
            Section("HookDig1123", HookDig1123);
            Section("SlopePull1123", SlopePull1123);
            Section("HangAdapt1123", HangAdapt1123);
            Section("JumpHook1123", JumpHook1123);
            Section("ThinIce1123", ThinIce1123);
            Section("FeatherFall1125", FeatherFall1125);
            Section("WadeStand1128", WadeStand1128);
            Section("LavaPocket1204", LavaPocket1204);
            Section("Bench", Bench);
            Console.WriteLine($"pass={_pass} fail={_fail}");
            return _fail == 0 ? 0 : 1;
        }

        // 【水上漂液面压在贴地边的终点身子里】(11-28 G3,11-27 鱼 #256/#257 (1920~1931,394~398) 连 12 次「施工后终点站不住」):
        // 有水上漂时快照把液面那格(上面一格没水)记成 PlatTop。人从水底迈台阶上岸,终点身子顶上那行压着液面,
        // 以前 Standable 当成"身子压着平台"不认,StepUp/MineStairUp 生成不出来、或者生成了复核又不认。
        // 现在贴地边用 StandableWading:没方块的液面 PlatTop 不挡;真平台(有方块)照旧挡
        // 【12-05 bug 4】12-04 21:36 克在 (3332,914):大岩浆池边上的小洞,人站在岩浆底(一只脚踩在石头上),无尽黑曜石皮(岩浆=Wade)。
        // 去地下神圣 (3596,1084) 走廊第 1 段连着 3 次 Exhausted 展开=1。地形取自 docs\stuck\20261204_213623_17892.txt(900~921 行,x 3308~3355),
        // 上面补 4 行空、外框封死;+ 当空格,~ 当水,L 当免疫岩浆
        static void LavaPocket1204()
        {
            var raw = Raw(
                "##################################################",
                "#................................................#",
                "#................................................#",
                "#................................................#",
                "#................................................#",
                "#.....##..########lllllllllllll###############...#",
                "#.........#######.llllllll###l################...#",
                "#......#########.lllllll####ll############.......#",
                "#llll########.ll.lllll.l#################........#",
                "#llllllllll#llllllllll.#################......G..#",
                "#lllllllllllllllllllll##################.####....#",
                "#llllllllllllllllllllll.l#######################.#",
                "#llll######.lllllllllll.ll################..######",
                "#############lllllllllll##################..######",
                "#wwww############llllll###################..######",
                "#www############llllll###################...######",
                "#www###########llllll####################...######",
                "#www###########lllllll##....###############.######",
                "#www######.###lllllllllllll.######################",
                "#ww#######.####llllllllllPl#################.#####",
                "#..#############.lllllllll########################",
                "############..##.llllllll#########################",
                "##################llllll##########################",
                "###################lll############################",
                "###################l##############################",
                "##################################################",
                "##################################################",
                "##################################################");
            var profile = new NavProfile { PickPower = 150 };
            var plan = RoutePlanner.Plan(raw.view, profile, AnchorPose.OnGround(raw.s.X, raw.s.Y), new NearestStand(raw.g, 3), ResourceVector.Empty);
            var r = plan.Result;
            T("岩浆底小洞:能规划出去", plan.Ready || r.IsPartial && r.Path.Count > 0, $"{r.Status} 展开{r.Expanded} 边{r.Path.Count} {Kinds(r)} 终点{r.End.Tile}");

            // 同一处再加上水上漂(无尽 buff):液面(有液体、上面一格没液体)当平台顶,同 NavSnapshot
            var v = raw.view;
            var cells = new NavCell[v.Width * v.Height];
            for (int y = 0; y < v.Height; y++)
                for (int x = 0; x < v.Width; x++)
                {
                    var c = v[x, y];
                    const NavCellFlags liquid = NavCellFlags.Water | NavCellFlags.Wade;
                    if (c.Has(liquid) && !c.Has(NavCellFlags.Solid) && y > 0 && !v[x, y - 1].Has(liquid))
                        c = c with { Flags = c.Flags | NavCellFlags.PlatTop };
                    cells[y * v.Width + x] = c;
                }
            var walk = new GridView(v.OriginX, v.OriginY, v.Width, v.Height, cells);
            plan = RoutePlanner.Plan(walk, profile, AnchorPose.OnGround(raw.s.X, raw.s.Y), new NearestStand(raw.g, 3), ResourceVector.Empty);
            r = plan.Result;
            T("岩浆底小洞+水上漂:能规划出去", plan.Ready || r.IsPartial && r.Path.Count > 0, $"{r.Status} 展开{r.Expanded} 边{r.Path.Count} {Kinds(r)} 终点{r.End.Tile}");
        }

        static void WadeStand1128()
        {
            // 0 列墙;1~2 列是水池(4 行是液面),人在池底 (1,7);3 列 7 行是台阶,右边 6 行是岸
            var raw = Raw(
                "##########",
                "#........#",
                "#........#",
                "#........#",
                "#........#",
                "#........#",
                "#......G.#",
                "#P.#######",
                "##########");
            var v = raw.view;
            NavCell[] Cells(bool platform)
            {
                var cells = new NavCell[v.Width * v.Height];
                for (int y = 0; y < v.Height; y++)
                    for (int x = 0; x < v.Width; x++)
                    {
                        int wx = v.OriginX + x, wy = v.OriginY + y;
                        var c = v[wx, wy];
                        if ((wx == 1 || wx == 2) && wy >= 4 && wy <= 7)
                            c = wy == 4
                                ? new NavCell(NavCellFlags.PlatTop | NavCellFlags.Water | (platform ? NavCellFlags.Occupied : NavCellFlags.None), (ushort)(platform ? 10 : 0), 255)
                                : new NavCell(NavCellFlags.Water, 0, 255);
                        cells[y * v.Width + x] = c;
                    }
                return cells;
            }
            var wade = new GridView(v.OriginX, v.OriginY, v.Width, v.Height, Cells(false));
            var plat = new GridView(v.OriginX, v.OriginY, v.Width, v.Height, Cells(true));
            var ow = new GridOverlay(wade);
            var op = new GridOverlay(plat);
            T("水上漂液面压身子:Standable 不认、StandableWading 认", !ow.Standable(2, 6) && ow.StandableWading(2, 6), "");
            T("真平台压身子:StandableWading 照旧不认", !op.StandableWading(2, 6), "");

            var r = Go(wade, new TilePos(1, 7), new StandAt(raw.g), Items());
            var up = r.Path.FirstOrDefault(e => e.Kind == EdgeKind.StepUp && e.From.Tile == new TilePos(1, 7));
            T("水底迈台阶上岸:液面压着终点身子照样出 StepUp", r.Status == SearchStatus.Complete && up != null && up.To.Tile == new TilePos(2, 6), $"{r.Status} {Kinds(r)}");
            string why = "没走到";
            bool replayed = r.Status == SearchStatus.Complete && Replay(wade, new TilePos(1, 7), Items(), r, out why);
            T("水底迈台阶上岸:整条路回放前置都成立", replayed, why);
            if (up != null)
            {
                var live = new GridOverlay(plat);
                T("液面那格换成真平台:这条 StepUp 复核不成立", !up.PreconditionsHold(live, Items()), up.WhyNot(live, Items()));
            }
        }

        // 【羽落】(11-25):适配层把重力/落速 ÷3 传进来(NavSnapshot.Calm),跳表照常建。一跳更高、同一层跳得更远、下落慢、摔不疼;
        // 滑翔不再叠 1/3;水里的常数也 ÷3
        static void FeatherFall1125()
        {
            var plain = new NavProfile();
            var ff = plain with { FeatherFall = true, Gravity = plain.Gravity / 3f, MaxFallSpeed = plain.MaxFallSpeed / 3f };
            var a = JumpTable.For(plain);
            var b = JumpTable.For(ff);
            int topA = a.Keys.Min(k => k.Dy), topB = b.Keys.Min(k => k.Dy);
            T("羽落跳得更高", topB <= topA - 3, $"普通 {topA} 行 羽落 {topB} 行 RiseRows={JumpTable.RiseRows(ff)}");
            int farA = a.Keys.Where(k => k.Dy == 0).Max(k => Math.Abs(k.Dx)), farB = b.Keys.Where(k => k.Dy == 0).Max(k => Math.Abs(k.Dx));
            T("羽落同层跳更远", farB > farA, $"普通 {farA} 列 羽落 {farB} 列");
            T("羽落下落慢", b.FallTicks(20) > a.FallTicks(20) * 2, $"20 行 普通 {a.FallTicks(20)} 羽落 {b.FallTicks(20)} 帧");
            T("羽落免摔", ff.FallImmune && !plain.FallImmune);
            T("羽落滑翔不叠", ff.GlideMult == 1f && MathF.Abs(plain.GlideMult - 1f / 3f) < 1e-6f);
            T("羽落水里也除三", MathF.Abs(JumpTable.WetProfile(ff).Gravity * 3f - JumpTable.WetProfile(plain).Gravity) < 1e-5f);
            T("普通档案范围不变", topA >= JumpTable.MinDy && farA <= JumpTable.MaxDx, $"{topA} {farA}");
            Console.WriteLine($"  羽落跳表:最高 {topB} 行(普通 {topA}),同层最远 {farB} 列(普通 {farA}),原语 {b.PrimCount}(普通 {a.PrimCount})");
        }

        // 【镐力不够用炸弹开路】(11-22,BlastPlan + Actions/NavBlast.cs)。U = 当前镐挖不动的实心(黑檀石/猩红石)
        // 【挖进水坑底一步都规划不出来】(11-22 大师档 克 (3184,853)/(3275,728):往下挖挖穿进水,MineDown 前置不成立,
        // 之后从脚下规划 Exhausted 展开=1 连续 78 次,mine_item 整批拉黑)。竖井两格宽、灌满水,连着一条水隧道
        static void WetPit1123()
        {
            var pick = new NavProfile { PickPower = 55 };
            var pit = Raw(
                "########################################",
                "#......................................#",
                "#......................................#",
                "#......................................#",
                "###########################wwwwwwwwww..#",
                "#########wwwwwwwwwwwwwwwwwwwwwwwwwwwww.#",
                "#########wwwwwwwwwwwwwwwwwwwwwwwwwwwww.#",
                "#########ww#############################",
                "#########ww#############################",
                "########wPw#############################",
                "########################################",
                "########################################",
                "########################################",
                "#...................................G..#",
                "#......................................#",
                "########################################");
            foreach (bool iw in new[] { true, false })
            {
                var plan = RoutePlanner.Plan(pit.view, pick, AnchorPose.OnGround(pit.s.X, pit.s.Y), new StandAt(pit.g), Items(solid: 20), ignoreWater: iw);
                Console.WriteLine($"  wetpit ignoreWater={iw} NoWetDig={TileRules.NoWetDig}: {plan.Result.Status} 展开{plan.Result.Expanded} 边{plan.Result.Path.Count} {string.Join(" ", plan.Result.Path.Select(e => e.Kind))}");
                if (iw) T("wetpit:下水模式 坑底贴水挖出去", plan.Ready, $"{plan.Result.Status} 展开{plan.Result.Expanded}");
            }
        }

        // 【雪原湖底小坑出不去】(11-23 地下狩猎 1123_054638 帧 23512:人沉在 (2282,836),头顶 2~3 行水、上面一层天花板,
        // 往上游到天花板下的空气缝、往左游出天花板再跳出水;每趟 Exhausted 展开 28~29,40 趟全失败)。地形照现场 hunt_navfail/23512.txt
        static void HuntLake1123()
        {
            var lake = Raw(
                "##................#######.......",
                "####..............#....###......",
                "####....................###.....",
                "###......................##.....",
                "#.........................#.....",
                "................................",
                "................................",
                ".............................###",
                ".............................###",
                "...............................#",
                "......................G........#",
                ".......#########################",
                "......####.....................#",
                "wwwwwwwwwwwwwwwwwwwwwwwwwwwwwww.",
                "wwwwww#wwwwwwwwwwwwwwwwwwwwwwwww",
                "...ww#wwPwwwwwwwwwwwwwwwwwwwwwww",
                "...######wwwwwwwwwwwwwwwwwwwwwww",
                "##########wwwwwwwwwwwwwwwwwwwwww",
                "###############wwwwwwwwwwwwwwwww",
                "#################.wwwwww###wwwww",
                "###########################wwwww",
                "###########################wwwww");
            var prof = new NavProfile { PickPower = 35, MaxRunSpeed = 3.3f, SwimJumpTicks = 30, SwimJumpSpeed = 5.01f, WetJumpTicks = 30, WetJumpSpeed = 5.01f, SwimRunSpeed = 1.65f, SwimRunAccel = 0.044f };
            var plan = RoutePlanner.Plan(lake.view, prof, AnchorPose.OnGround(lake.s.X, lake.s.Y), new StandAt(lake.g), Items(), ignoreWater: true);
            Console.WriteLine($"  湖底小坑:{plan.Result.Status} 展开{plan.Result.Expanded} 边{plan.Result.Path.Count} {string.Join(" ", plan.Result.Path.Select(e => e.Kind))}");
            T("湖底小坑:贴水挖开再游出去", plan.Ready && plan.WetDig && plan.Result.Path.Any(e => e.Kind == EdgeKind.MineForward), $"{plan.Result.Status} 展开{plan.Result.Expanded}");
        }

        // 【家具不挡挖】(11-23 地下狩猎 (2306,743):往前挖时身子要经过的格里有不实心的家具(罐子/钟乳石),以前要求先清掉它、
        // 家具又清不了,挖掘边整条作废,8.6 万节点搜不出去)。头那一格是石头、下面两格是家具:挖掉石头就能横着过去
        // 【薄冰落地砸碎】(11-23 湖底 vy=5.01 卡住):原版 CheckIceBreak 落地那帧 vy>7、没冰鞋就砸碎 162 薄冰。
        // 从 6 行高掉/跳到薄冰上会穿下去,规划不能把它当落点;3 行以内、冰鞋照常
        static string TestsDir([System.Runtime.CompilerServices.CallerFilePath] string path = "") => System.IO.Path.GetDirectoryName(path);

        static void ThinIce1123()
        {
            GridView Ice(GridView v, int row, int x0, int x1)
            {
                var cells = new NavCell[v.Width * v.Height];
                for (int y = 0; y < v.Height; y++)
                    for (int x = 0; x < v.Width; x++)
                        cells[y * v.Width + x] = y == row && x >= x0 && x <= x1 ? v[x, y] with { Flags = v[x, y].Flags | NavCellFlags.ThinIce } : v[x, y];
                return new GridView(0, 0, v.Width, v.Height, cells);
            }
            var tall = Raw(
                "##########",
                "#........#",
                "#........#",
                "#........#",
                "#P.......#",
                "####.....#",
                "#........#",
                "#........#",
                "#........#",
                "#........#",
                "#.....G..#",
                "##########");
            var plain = RoutePlanner.Plan(tall.view, new NavProfile(), AnchorPose.OnGround(tall.s.X, tall.s.Y), new StandAt(tall.g), Items());
            T("薄冰:普通地面 6 行掉下去能到", plain.Ready, $"{plain.Result.Status} {Kinds(plain.Result)}");
            var iced = Ice(tall.view, 11, 1, 8);
            var onIce = RoutePlanner.Plan(iced, new NavProfile(), AnchorPose.OnGround(tall.s.X, tall.s.Y), new StandAt(tall.g), Items());
            T("薄冰:6 行掉到薄冰上不算落点", !onIce.Ready, $"{onIce.Result.Status} {Kinds(onIce.Result)}");
            var skate = RoutePlanner.Plan(iced, new NavProfile { IceSkate = true }, AnchorPose.OnGround(tall.s.X, tall.s.Y), new StandAt(tall.g), Items());
            T("薄冰:穿冰鞋照常掉下去", skate.Ready, $"{skate.Result.Status} {Kinds(skate.Result)}");

            var low = Raw(
                "##########",
                "#........#",
                "#........#",
                "#........#",
                "#P.......#",
                "####.....#",
                "#........#",
                "#.....G..#",
                "##########");
            var lowIce = RoutePlanner.Plan(Ice(low.view, 8, 1, 8), new NavProfile(), AnchorPose.OnGround(low.s.X, low.s.Y), new StandAt(low.g), Items());
            T("薄冰:3 行落差落上去不碎", lowIce.Ready, $"{lowIce.Result.Status} {Kinds(lowIce.Result)}");

            // 冰盖水塘(11-23 直播档副本湖底 (2281,834)->(2296,831),现场 snaps/ice_pond_1123.json,Nek 只有云朵瓶没翅膀):
            // 右边水面上一层薄冰,冰下隔一行空气。以前水里起跳连接器按翅膀滑翔算下落(落速 3.33),规划出从高 9 行飘到 (2293,831) 的跳,
            // 实机按 0.4 加速落到 vy 9,半路把 (2288,832) 的冰砸穿掉回水里。现在:落到冰上的跳落差不超过 3 行、不砸冰
            var dump = PlanDump.Load(System.IO.Path.Combine(TestsDir(), "snaps", "ice_pond_1123.json"));
            var pondView = dump.View();
            var pondPlan = RoutePlanner.Plan(pondView, dump.Profile, dump.Start, dump.Goal(), dump.StockVector(), default,
                dump.IgnoreWater, dump.NoDig, dump.NoMine, dump.BlockedMoves());
            string Jumps(SearchResult r) => string.Join(" | ", r.Path.Where(e => e.Jump != null).Select(e =>
                $"({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y}) 水{(e.Jump.Swim ? 1 : 0)} 连{e.Jump.Controls?.Length ?? 0} 最高{e.Jump.ApexRow} 落{e.Jump.Dy} 砸冰{(e.Jump.BreaksIce ? 1 : 0)}"));
            bool OntoIce(NavEdge e) => Enumerable.Range(0, dump.Profile.BodyCols).Any(c => pondView[e.To.Tile.X + c, e.To.Tile.Y + 1].Has(NavCellFlags.ThinIce));
            T("薄冰:冰盖水塘规划得出", pondPlan.Ready, $"{pondPlan.Result.Status} {Kinds(pondPlan.Result)}");
            T("薄冰:冰盖水塘落到冰上的跳落差 ≤3 行", pondPlan.Result.Path.Where(e => e.Jump != null && OntoIce(e)).All(e => e.Jump.Dy - e.Jump.ApexRow <= 3 && !e.Jump.BreaksIce), Jumps(pondPlan.Result));
            // 连接器按键:没翅膀时松开跳以后不再按(实机会触发云朵瓶二段跳,模型里没有)
            T("薄冰:水里起跳松开后不再按跳", pondPlan.Result.Path.Where(e => e.Jump?.Controls != null && e.Jump.Swim).All(e =>
                e.Jump.Controls.SkipWhile(c => (c & JumpTable.CtlJump) != 0).All(c => (c & JumpTable.CtlJump) == 0)), Jumps(pondPlan.Result));

            // 【浅水落点】(11-23 狩猎复测 P145Combat 071857,snaps/ice_hunt_1123.json):人在水底 (2335,801),头顶是薄冰,左边 2 格缺口通水面,
            // 水面那层(795 行)浅水下是冰/石头。以前连接器只认身子完全出水的落点,附近没有,展开 15 就 Exhausted、人在水底站 207 秒。
            // 现在脚那一行泡水、头露出来的站位也算落点:从缺口跳出去停在目标旁边的浅水石头上。目标本身在石柱正下方,要贴着冰面平着钻进去,还到不了
            var hunt = PlanDump.Load(System.IO.Path.Combine(TestsDir(), "snaps", "ice_hunt_1123.json"));
            var huntView = hunt.View();
            var huntPlan = RoutePlanner.Plan(huntView, hunt.Profile, hunt.Start, hunt.Goal(), hunt.StockVector(), default,
                hunt.IgnoreWater, hunt.NoDig, hunt.NoMine, hunt.BlockedMoves());
            var huntEnd = huntPlan.Result.Path.Count > 0 ? huntPlan.Result.Path[^1].To.Tile : hunt.Start.Tile;
            bool headDry = (new GridOverlay(huntView).BodyFlags(huntEnd.X, huntEnd.Y - 1, hunt.Profile.BodyCols, hunt.Profile.BodyRows - 1) & NavCellFlags.Water) == 0;
            T("浅水:水底跳出缺口停到目标旁边头露出水面", headDry && Math.Abs(huntEnd.X - hunt.GoalX) <= 3 && huntEnd.Y <= hunt.GoalY,
                $"{huntPlan.Result.Status} 终点({huntEnd.X},{huntEnd.Y}) {Kinds(huntPlan.Result)} {Jumps(huntPlan.Result)}");

            // 【换冰再跳】(11-23 主播:放置或替换方块防止从薄冰上掉下去):4 格高的墙那边地面全是薄冰,只能跳过墙,落下来(落差 ≥4 行,vy≥7.2)一定砸冰。
            // 身上有土块:站在起跳位把落点的薄冰换成土块再跳(PlaceJump,改动是落点那几格);没方块照旧到不了
            var wall = Raw(
                "############",
                "#..........#",
                "#..........#",
                "#..........#",
                "#..........#",
                "#..........#",
                "#...#......#",
                "#...#......#",
                "#...#......#",
                "#.P.#...G..#",
                "############");
            var wallIce = Ice(wall.view, 10, 5, 10);
            var bare = RoutePlanner.Plan(wallIce, new NavProfile(), AnchorPose.OnGround(wall.s.X, wall.s.Y), new StandAt(wall.g), Items());
            T("换冰:没方块跳过墙落到薄冰上不行", !bare.Ready, $"{bare.Result.Status} {Kinds(bare.Result)}");
            if (Environment.GetEnvironmentVariable("TB_ICE_DBG") == "1") EdgeGen.IceDbg = Console.WriteLine;
            var swap = RoutePlanner.Plan(wallIce, new NavProfile(), AnchorPose.OnGround(wall.s.X, wall.s.Y), new StandAt(wall.g), Items(solid: 10));
            var swapEdge = swap.Result.Path.FirstOrDefault(e => e.Kind == EdgeKind.PlaceJump);
            string edits = swapEdge == null ? "" : string.Join(" ", swapEdge.Edits.Select(ed => $"{ed.Kind}({ed.Tile.X},{ed.Tile.Y})"));
            T("换冰:有土块先把落点薄冰换掉再跳", swap.Ready && swapEdge != null && swapEdge.Edits.Length > 0
                && swapEdge.Edits.All(ed => ed.Kind == EditKind.Place && ed.Tile.Y == 10 && wallIce[ed.Tile.X, ed.Tile.Y].Has(NavCellFlags.ThinIce)),
                $"{swap.Result.Status} {Kinds(swap.Result)} 改 {edits}");
            // 换完的那一格:不再是薄冰,这一跳在换过的地形上落得住
            if (swapEdge != null)
            {
                var after = new GridOverlay(wallIce);
                foreach (var ed in swapEdge.Edits) after = after.With(ed.Tile.X, ed.Tile.Y, ed.Cell);
                T("换冰:换过的格不是薄冰、这一跳落得住", swapEdge.Edits.All(ed => !ed.Cell.Has(NavCellFlags.ThinIce) && ed.Cell.Has(NavCellFlags.Solid))
                    && swapEdge.Jump.Check(after, swapEdge.From.Tile.X, swapEdge.From.Tile.Y) == JumpFit.Fits && swapEdge.Jump.BreaksIce, edits);
                // 前置复核在前面几条边改过的地形上做(起跳位可能站在前一条边垫的块上)
                var before = new GridOverlay(wallIce);
                foreach (var e in swap.Result.Path.TakeWhile(e => e != swapEdge))
                    foreach (var ed in e.Edits) before = before.With(ed.Tile.X, ed.Tile.Y, ed.Cell);
                T("换冰:前置复核过得去(放置规则认换冰)", swapEdge.PreconditionsHold(before, Items(solid: 10)),
                    $"{swapEdge.WhyNot(before, Items(solid: 10))} 路线 {Kinds(swap.Result)}");
            }

            var table = JumpTable.For(new NavProfile());
            T("薄冰:砸冰落差 3 行不碎 5 行碎", !table.BreaksIceFalling(3) && table.BreaksIceFalling(5), $"vy3={table.FallImpactVy(3):0.00} vy4={table.FallImpactVy(4):0.00} vy5={table.FallImpactVy(5):0.00}");
            // 冰上盖一格满水:原版先判湿(vy 减半)再判冰裂,掉 4 行落地前一帧就湿了不碎;5 行湿之前已经 7.6,照碎。水深不到湿判定框(10.5 像素)等于没水
            T("薄冰:冰上一格满水 4 行不碎 5 行碎", !table.BreaksIceFalling(4, 16f) && table.BreaksIceFalling(5, 16f) && table.BreaksIceFalling(4) && table.BreaksIceFalling(4, 0.2f), "");

            // 【头顶低时横跨两格缺口】(11-23 狩猎复测 P145Combat 13:33,snaps/ice_gapwalk_1123.json):人在水底 (2338,800),
            // 冰台 (2336~2338,796) 头顶 (2336,791~792) 悬一根石柱,站着离头 6 像素,任何跳都撞;冰面那行水只有 3/255。
            // 原版从左边浅台走过去、掉进缺口十来像素就被 StepUp 抬上冰台。以前三趟都 Exhausted(展开 194~198)
            var gap = PlanDump.Load(System.IO.Path.Combine(TestsDir(), "snaps", "ice_gapwalk_1123.json"));
            var gapPlan = RoutePlanner.Plan(gap.View(), gap.Profile, gap.Start, gap.Goal(), gap.StockVector(), default,
                gap.IgnoreWater, gap.NoDig, gap.NoMine, gap.BlockedMoves());
            bool GapWalked(SearchResult r) => r.Path.Any(e => e.Kind == EdgeKind.Walk && Math.Abs(e.To.Tile.X - e.From.Tile.X) == 2);
            T("窄缺口:冰台石柱底下水里游上来、横跨缺口走上冰台", gapPlan.Ready && GapWalked(gapPlan.Result), $"{gapPlan.Result.Status} {Kinds(gapPlan.Result)}");
            string[] Gap(bool lowCeiling) => new[]
            {
                "##########",
                lowCeiling ? "##########" : "#........#",
                lowCeiling ? "##########" : "#........#",
                "#........#",
                "#........#",
                "#.P....G.#",
                "####..####",
                "####..####",
                "####..####",
                "#........#",
                "##########",
            };
            var lowGap = Raw(Gap(true));
            var lowPlan = RoutePlanner.Plan(lowGap.view, new NavProfile(), AnchorPose.OnGround(lowGap.s.X, lowGap.s.Y), new StandAt(lowGap.g), Items());
            T("窄缺口:天花板压头跳不了,走过两格缺口", lowPlan.Ready && GapWalked(lowPlan.Result), $"{lowPlan.Result.Status} {Kinds(lowPlan.Result)}");
            var highGap = Raw(Gap(false));
            var highPlan = RoutePlanner.Plan(highGap.view, new NavProfile(), AnchorPose.OnGround(highGap.s.X, highGap.s.Y), new StandAt(highGap.g), Items());
            T("窄缺口:头顶空着照旧跳过去,不出走缺口的边", highPlan.Ready && !GapWalked(highPlan.Result), $"{highPlan.Result.Status} {Kinds(highPlan.Result)}");

            // 【水坑里先挖檐口再跳上岸】(11-23 狩猎复测 P145Combat 14:38,snaps/dig_jump_1123.json):人在水坑 (2323,798),
            // 左边房间入口 (2320~2321,793) 檐口离地板 2 行,人站不进 (2321,795);坑口上方是天花板。以前 12 秒 BudgetExceeded 往右边山上绕。
            // 现在:水里连接器撞头/撞墙照原版贴住、横速分档改细,能跳到坑左边的半砖 (2322,796);站在半砖上(脚陷 8 像素,迈不了整格台阶,
            // 不能出 MineStairUp)先挖掉落点身上和头顶的格,再水里小跳上去(PlaceJump,只有 Clear)
            var pit = PlanDump.Load(System.IO.Path.Combine(TestsDir(), "snaps", "dig_jump_1123.json"));
            var pitView = pit.View();
            var pitPlan = RoutePlanner.Plan(pitView, pit.Profile, pit.Start, pit.Goal(), pit.StockVector(), default,
                pit.IgnoreWater, pit.NoDig, pit.NoMine, pit.BlockedMoves());
            var digJump = pitPlan.Result.Path.FirstOrDefault(e => e.Kind == EdgeKind.PlaceJump);
            T("先挖再跳:水坑里挖掉檐口跳上左岸进房间", pitPlan.Ready && digJump != null && digJump.Edits.Length > 0 && digJump.Edits.All(ed => ed.Kind == EditKind.Clear),
                $"{pitPlan.Result.Status} {Kinds(pitPlan.Result)}");
            T("先挖再跳:脚陷在半砖里不出挖台阶", pitPlan.Result.Path.All(e => e.Kind != EdgeKind.MineStairUp
                || !(pitView[e.From.Tile.X, e.From.Tile.Y + 1].Shape == TileShape.HalfBlock || pitView[e.From.Tile.X + 1, e.From.Tile.Y + 1].Shape == TileShape.HalfBlock)),
                Kinds(pitPlan.Result));

            // 【封死的水窝:贴水挖那轮要轮得上】(11-23 狩猎 P145Combat 20:04 #8,snaps/wet_pocket_1123.json):人在干洞 (2338,804),
            // 维京海盗泡在左边隔两三格石头的水窝里,站位 (2331,803)。不贴水挖到不了,以前主流程 + 拆盖再搜把狩猎的 4 秒用完,
            // 贴水挖再搜一次没轮上(BudgetExceeded 展开 41)。现在目标挨着水时不贴水的几轮最多用一半时间
            var pocket = PlanDump.Load(System.IO.Path.Combine(TestsDir(), "snaps", "wet_pocket_1123.json"));
            var pocketPlan = RoutePlanner.Plan(pocket.View(), pocket.Profile, pocket.Start, pocket.Goal(), pocket.StockVector(), default,
                pocket.IgnoreWater, pocket.NoDig, pocket.NoMine, pocket.BlockedMoves());
            T("封死的水窝:狩猎 4 秒内挖开贴水的格进去", pocketPlan.Ready && pocketPlan.WetDig, $"{pocketPlan.Result.Status} 贴水挖={pocketPlan.WetDig} {Kinds(pocketPlan.Result)}");
        }

        // 【钩爪+挖掘:竖井里挂着挖口子往上爬】(11-23 主播批 hook-dig-proposal-1123)。四格宽、33 行深的竖井,墙是整块,
        // 身上没方块没绳(挖台阶每行要挖好几格、超挖格额度),有钩爪、镐力 35。要钩墙挂着、往墙里挖口子翻进去,一路往上
        static void HookDig1123()
        {
            var rows = new List<string> { new string('#', 30) };
            for (int i = 0; i < 3; i++) rows.Add("#" + new string('.', 28) + "#");
            rows.Add("##########....################");
            for (int i = 0; i < 33; i++) rows.Add("##########....################");
            rows.Add(new string('#', 30));
            var chars = rows.Select(r => r.ToCharArray()).ToList();
            chars[3][16] = 'G';
            chars[37][11] = 'P';
            var m = Raw(chars.Select(c => new string(c)).ToArray());
            var prof = Hooked(300f) with { PickPower = 35, DigCap = 40 };
            bool was = EdgeGen.HookDig;
            try
            {
                EdgeGen.HookDig = false;
                var off = RoutePlanner.Plan(m.view, prof, AnchorPose.OnGround(m.s.X, m.s.Y), new StandAt(m.g), Items());
                Console.WriteLine($"  竖井 关挂着挖:{off.Result.Status} 展开{off.Result.Expanded} {Kinds(off.Result)}");
                EdgeGen.HookDig = true;
                var on = RoutePlanner.Plan(m.view, prof, AnchorPose.OnGround(m.s.X, m.s.Y), new StandAt(m.g), Items());
                int digs = on.Result.Path.Count(e => e.Kind == EdgeKind.Grapple && e.Grapple.DigWhileHanging);
                Console.WriteLine($"  竖井 开挂着挖:{on.Result.Status} 展开{on.Result.Expanded} 挂着挖{digs}次 {Kinds(on.Result)}");
                T("挂着挖:竖井爬得上去", on.Ready && digs > 0, $"{on.Result.Status} {Kinds(on.Result)}");
                if (on.Ready)
                {
                    var w0 = new GridOverlay(m.view);
                    foreach (var e in on.Result.Path)
                    {
                        if (e.Kind == EdgeKind.Grapple && e.Grapple.DigWhileHanging)
                            T($"挂着挖:({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y}) 前置成立", e.PreconditionsHold(w0, Items(), prof), e.WhyNot(w0, Items(), prof));
                        foreach (var ed in e.Edits) w0 = w0.With(ed.Tile.X, ed.Tile.Y, ed.Cell);
                    }
                }
            }
            finally { EdgeGen.HookDig = was; }
        }

        // 【起跳空中出钩】(11-23 主播:"钩爪接跳跃+二段跳空中钩爪")。高处台子离站位 21 行,站着钩差一截够不着;
        // 原地起跳到顶再出钩就够得着。不挖不搭(镐 0、没材料)。有二段跳时也要成
        static void JumpHook1123()
        {
            var rows = new List<string> { new string('#', 20) };
            for (int i = 1; i <= 28; i++) rows.Add("#" + new string('.', 18) + "#");
            rows.Add(new string('#', 20));
            var chars = rows.Select(r => r.ToCharArray()).ToList();
            for (int x = 12; x <= 18; x++) { chars[6][x] = '#'; chars[7][x] = '#'; }
            chars[5][15] = 'G';
            chars[28][4] = 'P';
            var m = Raw(chars.Select(c => new string(c)).ToArray());
            bool was = EdgeGen.JumpHooks; GrappleSim.JumpHookTrace = Environment.GetEnvironmentVariable("JUMPHOOK_TRACE") == "1";
            try
            {
                foreach (bool extra in new[] { false, true })
                {
                    var prof = Hooked(300f) with { PickPower = 0, ExtraJumps = extra, ExtraJumpTicks = extra ? 11 : 0 };
                    EdgeGen.JumpHooks = false;
                    var off = RoutePlanner.Plan(m.view, prof, AnchorPose.OnGround(m.s.X, m.s.Y), new StandAt(m.g), Items());
                    EdgeGen.JumpHooks = true;
                    var on = RoutePlanner.Plan(m.view, prof, AnchorPose.OnGround(m.s.X, m.s.Y), new StandAt(m.g), Items());
                    var jh = on.Result.Path.FirstOrDefault(e => e.Kind == EdgeKind.Grapple && e.Grapple.JumpLead);
                    Console.WriteLine($"  起跳出钩 二段跳={extra}:关 {off.Result.Status} {Kinds(off.Result)} | 开 {on.Result.Status} {Kinds(on.Result)}"
                        + (jh != null ? $" 出钩第{jh.Grapple.JumpFireAt}帧 二段跳第{jh.Grapple.JumpExtraAt}帧 钩({jh.Grapple.Hook.X},{jh.Grapple.Hook.Y})" : ""));
                    if (!extra) T("起跳出钩:关掉时站着钩不上去", !off.Ready, $"{off.Result.Status} {Kinds(off.Result)}");
                    T($"起跳出钩:二段跳={extra} 开着时钩得上去", on.Ready && jh != null, $"{on.Result.Status} {Kinds(on.Result)}");
                    if (jh != null)
                    {
                        T($"起跳出钩:二段跳={extra} 复核成立", jh.PreconditionsHold(new GridOverlay(m.view), Items(), prof), jh.WhyNot(new GridOverlay(m.view), Items(), prof));
                        if (extra) T("起跳出钩:有二段跳就用", jh.Grapple.JumpExtraAt > 0, $"{jh.Grapple.JumpExtraAt}");
                    }
                }
            }
            finally { EdgeGen.JumpHooks = was; }
        }

        // 【挂着挖按真实挂点现算口子】(11-23 钩爪+挖掘 B)。两格宽竖井(机器人自己挖的)里钩头贴井壁竖直飞,判定框差几像素
        // 挂点就差几行,规划时定不了口子在哪。执行时 GrappleExec.Adapt 拿真实挂点调 EdgeGen.HangDigPicks 现算。
        // 这里把井壁上射程里每一个挂得住的点都当"真实挂点"试一遍:大多数都要算得出口子、落点比起点高,挖的格都够得着
        static void HangAdapt1123()
        {
            foreach (int width in new[] { 2, 3 })
            {
                var rows = new List<string> { new string('#', 24) };
                for (int i = 0; i < 30; i++) rows.Add("##########" + new string('.', width) + new string('#', 14 - width));
                rows.Add(new string('#', 24));
                var chars = rows.Select(r => r.ToCharArray()).ToList();
                chars[30][10] = 'P';
                var m = Raw(chars.Select(c => new string(c)).ToArray());
                var prof = Hooked(300f) with { PickPower = 35, DigCap = 40 };
                var w = new GridOverlay(m.view);
                var start = AnchorPose.OnGround(m.s.X, m.s.Y).BodyBox(prof);
                double cx = start.Left + prof.WidthPx / 2, cy = start.Top + prof.HeightPx / 2;
                int hangs = 0, ok = 0, bad = 0;
                var seen = new HashSet<(TilePos, int)>();
                for (int ty = 1; ty < m.s.Y - 3; ty++)
                    foreach (int tx in new[] { 9, 10 + width })   // 左右井壁
                    {
                        int face = tx == 9 ? 1 : -1;
                        double ax = tx * NavUnits.TilePx + 8 + face * 7, ay = ty * NavUnits.TilePx + 8;
                        if ((ax - cx) * (ax - cx) + (ay - cy) * (ay - cy) > (prof.HookRangePx - GrappleSim.RangeMargin) * (prof.HookRangePx - GrappleSim.RangeMargin)) continue;
                        bool u = false;
                        if (GrappleSim.Hang(w, prof, start, ax, ay, ref u, loose: true) is not { } h) continue;
                        if (!seen.Add((h.Hook, (int)Math.Round(h.Top)))) continue;
                        if (h.Top + prof.HeightPx > start.Top + prof.HeightPx - 2 * NavUnits.TilePx) continue;   // 挂得不比站着高两行:规划也不用
                        hangs++;
                        var unknown = new System.Runtime.CompilerServices.StrongBox<bool>();
                        var pick = EdgeGen.HangDigPicks(w, prof, start, h, unknown).FirstOrDefault(k => k.Plan.LandRow < m.s.Y);
                        if (pick == null) { Console.WriteLine($"    {width} 格宽 钩({h.Hook.X},{h.Hook.Y}) 停({h.Left:0},{h.Top:0}) 同高={h.Level} 算不出口子"); continue; }
                        ok++;
                        // 挖的格都要从挂着的位置够得着;挖完以后落点站得住
                        bool reach = true;
                        for (int i = 0; i < pick.Cells.Count; i++)
                            reach &= TileReach.InRange(i < pick.FirstCount ? pick.FirstBox : pick.RestBox, pick.Cells[i], prof.TileRangeX, prof.TileRangeY);
                        var dug = w;
                        foreach (var t in pick.Cells) dug = dug.With(t.X, t.Y, NavCell.Air);
                        if (!reach || !dug.Standable(pick.Plan.LandCol, pick.Plan.LandRow, prof.BodyCols, prof.BodyRows)) bad++;
                    }
                Console.WriteLine($"  {width} 格宽竖井:挂得住 {hangs} 处,现算出口子 {ok} 处,够不着/站不住 {bad} 处");
                {
                    var c2 = chars.Select(r => (char[])r.Clone()).ToList();
                    for (int x = 1; x < 23; x++) { c2[1][x] = '.'; c2[2][x] = '.'; c2[3][x] = '.'; }
                    c2[3][16] = 'G';
                    var m2 = Raw(c2.Select(c => new string(c)).ToArray());
                    bool was = EdgeGen.HookDig;
                    try
                    {
                        EdgeGen.HookDig = true;
                        var plan = RoutePlanner.Plan(m2.view, prof, AnchorPose.OnGround(m2.s.X, m2.s.Y), new StandAt(m2.g), Items());
                        int digs = plan.Result.Path.Count(e => e.Kind == EdgeKind.Grapple && e.Grapple.DigWhileHanging);
                        Console.WriteLine($"  {width} 格宽竖井 规划:{plan.Result.Status} 展开{plan.Result.Expanded} 挂着挖{digs}次 {Kinds(plan.Result)} 挂点不稳也规划{EdgeGen.HookDigSpreads}处");
                        EdgeGen.HookDigSpreads = 0;
                        T($"现算口子:{width} 格宽竖井规划得出挂着挖", plan.Ready && digs > 0, $"{plan.Result.Status} {Kinds(plan.Result)}");
                        if (plan.Ready)
                        {
                            var w0 = new GridOverlay(m2.view);
                            foreach (var e in plan.Result.Path)
                            {
                                if (e.Kind == EdgeKind.Grapple && e.Grapple.DigWhileHanging)
                                    T($"现算口子:{width} 格宽 ({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y}) 前置成立", e.PreconditionsHold(w0, Items(), prof), e.WhyNot(w0, Items(), prof));
                                foreach (var ed in e.Edits) w0 = w0.With(ed.Tile.X, ed.Tile.Y, ed.Cell);
                            }
                        }
                    }
                    finally { EdgeGen.HookDig = was; }
                }
                T($"现算口子:{width} 格宽竖井挂点大多算得出", hangs >= 4 && ok * 3 >= hangs * 2, $"{ok}/{hangs}");
                T($"现算口子:{width} 格宽竖井算出的口子都够得着、落点站得住", bad == 0, $"{bad}");
            }
        }

        // 【拉的路上认斜坡】(11-23 钩爪+挖掘 A)。崖壁朝人那一面整列是斜坡(天然洞壁常见),不挖不搭只能钩崖顶。
        // 以前拉的路上蹭到斜坡整条作废(GrappleSim.Pull shaped → -1),现在按钩跑那套三角形斜块碰撞接着算;半砖仍作废
        static void SlopePull1123()
        {
            var m = Raw(
                "##############",
                "#............#",
                "#............#",
                "#.........G..#",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#..P....######",
                "##############");
            var prof = Hooked(300f) with { PickPower = 0 };
            bool was = GrappleSim.SlopePull;
            try
            {
                foreach (var shape in new[] { TileShape.Full, TileShape.SlopeDownRight, TileShape.SlopeUpRight, TileShape.HalfBlock })
                {
                    var view = Reshape(m.view, Enumerable.Range(5, 7).Select(y => (8, y, shape)).ToArray());
                    GrappleSim.SlopePull = false;
                    var off = RoutePlanner.Plan(view, prof, AnchorPose.OnGround(m.s.X, m.s.Y), new StandAt(m.g), Items());
                    GrappleSim.SlopePull = true;
                    var on = RoutePlanner.Plan(view, prof, AnchorPose.OnGround(m.s.X, m.s.Y), new StandAt(m.g), Items());
                    Console.WriteLine($"  斜坡崖壁 {shape}:旧 {off.Result.Status} {Kinds(off.Result)} | 新 {on.Result.Status} {Kinds(on.Result)}");
                    bool hooked = on.Ready && on.Result.Path.Any(e => e.Kind == EdgeKind.Grapple);
                    if (shape == TileShape.HalfBlock) T("斜坡拉:半砖崖壁仍不钩", !hooked, $"{on.Result.Status} {Kinds(on.Result)}");
                    else if (shape == TileShape.Full) T("斜坡拉:整块崖壁新旧都钩得上", off.Ready && hooked, $"{off.Result.Status} / {on.Result.Status}");
                    // 12-01 改:天花板斜块(◤◥)崖壁拉的阶段不用。传奇档无刷怪实测两处(钩点就是 ◤、人从开口一侧被拉过去,和这里的 ◥ 镜像)
                    // 模型挂点和实况差 19~29px、pull_stuck/landed_row 共 6 次;见 GrappleSim.TouchesCeilSlope / _ceilHit
                    else if (shape == TileShape.SlopeUpRight) T("斜坡拉:天花板斜块崖壁不钩(12-01 实测对不上)", !hooked, $"{on.Result.Status} {Kinds(on.Result)}");
                    else
                    {
                        T($"斜坡拉:{shape} 崖壁旧模型钩不上", !off.Ready, $"{off.Result.Status} {Kinds(off.Result)}");
                        T($"斜坡拉:{shape} 崖壁钩得上去", hooked, $"{on.Result.Status} {Kinds(on.Result)}");
                        if (hooked)
                        {
                            var w0 = new GridOverlay(view);
                            foreach (var e in on.Result.Path.Where(e => e.Kind == EdgeKind.Grapple))
                                T($"斜坡拉:{shape} 钩爪边复核成立", e.PreconditionsHold(w0, Items(), prof), e.WhyNot(w0, Items(), prof));
                        }
                    }
                }
            }
            finally { GrappleSim.SlopePull = was; }
        }

        static void FurniturePass1123()
        {
            var m = Raw(
                "############",
                "#...#......#",
                "#..........#",
                "#G.......P.#",
                "############");
            var cells = new NavCell[m.view.Width * m.view.Height];
            for (int y = 0; y < m.view.Height; y++)
                for (int x = 0; x < m.view.Width; x++)
                    cells[y * m.view.Width + x] = (x == 4 && y is 2 or 3) ? new NavCell(NavCellFlags.Furniture | NavCellFlags.Occupied, 0) : m.view[x, y];
            var view = new GridView(0, 0, m.view.Width, m.view.Height, cells);
            var plan = RoutePlanner.Plan(view, new NavProfile { PickPower = 35 }, AnchorPose.OnGround(m.s.X, m.s.Y), new StandAt(m.g), Items());
            T("家具不挡挖:挖掉头那格横着过去", plan.Ready && plan.Result.Path.Any(e => e.Kind == EdgeKind.MineForward), $"{plan.Result.Status} 展开{plan.Result.Expanded} {Kinds(plan.Result)}");
            T("家具不挡挖:家具没被当成要挖的格", plan.Ready && plan.Result.Path.SelectMany(e => e.Edits).All(ed => ed.Tile.X != 4 || ed.Tile.Y == 1), Kinds(plan.Result));
        }

        static void Blast1122()
        {
            var iron = new NavProfile { PickPower = 40 };
            bool Any(int x, int y) => true;
            string Show(BlastPlan.Result r) => $"{r.Why} 到={r.Reached} 炸[{string.Join(" ", r.Bombs.Select(b => $"{b.X},{b.Y}"))}] 路{r.Path.Count} 看{r.Visited}";

            // 1. 平地上一堵 3 格厚、顶到天花板的黑檀石墙:寻路过不去,泛洪要炸,第一颗炸人这一侧的墙面
            var wall = Raw(
                "#############",
                "#....UUU....#",
                "#....UUU....#",
                "#P...UUU...G#",
                "#############");
            var plan = RoutePlanner.Plan(wall.view, iron, AnchorPose.OnGround(wall.s.X, wall.s.Y), new StandAt(wall.g), ResourceVector.Empty);
            T("blast:铁镐寻路过不去", !plan.Ready, plan.Result.Status.ToString());
            var r = BlastPlan.Find(wall.view, iron, wall.s, wall.g, Any);
            T("blast:墙:要炸", r.Reached && r.Why == "bomb" && r.Bombs.Count >= 3, Show(r));
            T("blast:墙:先炸人这一侧", r.Bombs.Count > 0 && r.Bombs[0].X == 5, Show(r));
            T("blast:墙:路从人走到目标", r.Path.Count > 0 && Math.Abs(r.Path[0].X - wall.s.X) <= 1 && Math.Abs(r.Path[0].Y - wall.s.Y) <= 1 && Math.Abs(r.Path[^1].X - wall.g.X) <= 2, Show(r));

            // 2. 同样一堵墙换成土(挖得动):不是镐力的问题,不炸
            var dirt = Raw(
                "#############",
                "#....###....#",
                "#....###....#",
                "#P...###...G#",
                "#############");
            var rd = BlastPlan.Find(dirt.view, iron, dirt.s, dirt.g, Any);
            T("blast:土墙不炸", rd.Reached && rd.Bombs.Count == 0 && rd.Why == "no_bomb_needed", Show(rd));

            // 3. 炸不动的(地牢砖/神庙砖这类,explodable 说不行):到不了,照旧报失败
            var rn = BlastPlan.Find(wall.view, iron, wall.s, wall.g, (x, y) => false);
            T("blast:炸不动就不炸", !rn.Reached && rn.Bombs.Count == 0, Show(rn));

            // 4. 墙上头有条不长的绕路:绕过去比炸便宜,不炸
            var detour = Map(
                "#...........#",
                "#....UUU....#",
                "#....UUU....#",
                "#P...UUU...G#",
                "#############");
            var rdt = BlastPlan.Find(detour.view, iron, detour.s, detour.g, Any);
            T("blast:能绕就不炸", rdt.Reached && rdt.Bombs.Count == 0, Show(rdt));

            // 5. 炸不成的墙格拉黑:换一条(这里墙下面一行也是 U,拉黑了整面墙就到不了)
            var banned = new HashSet<TilePos>();
            for (int y = 0; y < wall.view.Height; y++) banned.Add(new TilePos(5, y));
            var rb = BlastPlan.Find(wall.view, iron, wall.s, wall.g, Any, banned);
            T("blast:拉黑整面墙到不了", !rb.Reached, Show(rb));
            banned.Clear(); banned.Add(r.Bombs[0]);
            var rb1 = BlastPlan.Find(wall.view, iron, wall.s, wall.g, Any, banned);
            T("blast:拉黑一格换旁边那格", rb1.Reached && rb1.Bombs.Count > 0 && !rb1.Bombs.Contains(r.Bombs[0]), Show(rb1));

            // 6. 目标就在黑檀石里(goal_blocked):炸进去
            var inside = Raw(
                "#############",
                "#.....UUUUUU#",
                "#.....UUUUUU#",
                "#P....UUUGUU#",
                "#############");
            var ri = BlastPlan.Find(inside.view, iron, inside.s, inside.g, Any);
            T("blast:目标在石头里", ri.Reached && ri.Bombs.Count > 0 && ri.Bombs[0].X == 6, Show(ri));
            // 精确站位(StandAt,不按行就近):身子要正好站在目标上,站位那几格也得炸开(11-22 实测:按 ±1 列算到了,接着规划还是 goal_blocked)
            var re = BlastPlan.Find(inside.view, iron, inside.s, inside.g, Any, exact: true);
            T("blast:精确站位炸到站位那几格", re.Reached && re.Path[^1] == inside.g && re.Bombs.Contains(new TilePos(inside.g.X + 1, inside.g.Y)) && re.Bombs.Count > ri.Bombs.Count, Show(re));

            // 7. 先挖一段土再碰到黑檀石:第一颗炸的是黑檀石的第一格(土交给寻路挖)
            var mixed = Raw(
                "#############",
                "#..##UU.....#",
                "#..##UU.....#",
                "#P.##UU....G#",
                "#############");
            var rm = BlastPlan.Find(mixed.view, iron, mixed.s, mixed.g, Any);
            T("blast:土后面的黑檀石", rm.Reached && rm.Bombs.Count > 0 && rm.Bombs.All(b => b.X is 5 or 6) && rm.Bombs[0].X == 5, Show(rm));

            // 8. 搭的/家具/门这种挖不动的不算炸得动
            var builtCell = new NavCell(NavCellFlags.Solid | NavCellFlags.Unbreakable | NavCellFlags.Built | NavCellFlags.Occupied);
            T("blast:玩家盖的不炸", !BlastPlan.IsBombCell(builtCell));
            T("blast:挖不动的实心才炸", BlastPlan.IsBombCell(new NavCell(NavCellFlags.Solid | NavCellFlags.Unbreakable | NavCellFlags.Occupied))
                && !BlastPlan.IsBombCell(new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied)));

            // 9. 镐力够(65)就不是炸的事:同一堵墙在快照里不会标 Unbreakable,这里用土墙代替已经测过;
            //    再测一下起点被埋(四周全是 U)也能从人身边往外炸
            var buried = Raw(
                "#############",
                "#UUUUUUUUUUU#",
                "#UU..UUUUUUU#",
                "#UU..UUUUUUU#",
                "#UUP.UUUUUGU#",
                "#############");
            var rbu = BlastPlan.Find(buried.view, iron, buried.s, buried.g, Any);
            T("blast:埋在石头里往外炸", rbu.Reached && rbu.Bombs.Count > 0 && rbu.Bombs[0].X == 5, Show(rbu));
        }

        // 【搭方块的罚】(主播 11-10:搭一块 = 走 10 秒路;放绳每根一次)。RoutePlanner.Refine
        static void BuildPenalty()
        {
            RoutePlan Both(GridView view, NavProfile profile, TilePos s, TilePos g, ResourceVector stock, out RoutePlan plain)
            {
                var saved = RoutePlanner.RefinePrices;
                RoutePlanner.RefinePrices = null;
                plain = RoutePlanner.Plan(view, profile, AnchorPose.OnGround(s.X, s.Y), new StandAt(g), stock);
                RoutePlanner.RefinePrices = saved;
                return RoutePlanner.Plan(view, profile, AnchorPose.OnGround(s.X, s.Y), new StandAt(g), stock);
            }
            string Show(RoutePlan p) { var (b, r) = RoutePlanner.BuiltOn(p.Result.Path); return $"{p.Result.Status} 方块{b} 绳{r} 挖{p.Result.Path.Sum(e => e.TilesCleared)} 耗时{p.Result.Path.Sum(e => e.Ticks)}t 价{p.Result.Cost:0} [{Kinds(p.Result)}] {p.Refined}"; }

            // 一堵 10 格高、2 格厚的土墙,上面敞着:只搭那轮垫几块翻过去就算数,以前直接用;加罚以后挖穿更便宜
            var rows = new List<string> { new string('#', 22) };
            for (int y = 1; y <= 14; y++)
            {
                var line = ("#" + new string('.', 20) + "#").ToCharArray();
                if (y >= 5) { line[10] = '#'; line[11] = '#'; }
                if (y == 14) { line[2] = 'P'; line[17] = 'G'; }
                rows.Add(new string(line));
            }
            rows.Add(new string('#', 22));
            var wall = Raw(rows.ToArray());
            var bag = Items(plat: 50, solid: 50);
            var dug = Both(wall.view, new NavProfile { PickPower = 55 }, wall.s, wall.g, bag, out _);
            T("加罚:有镐挖穿墙,一块不搭", dug.Ready && RoutePlanner.BuiltOn(dug.Result.Path) == (0, 0), Show(dug));
            var noPick = Both(wall.view, new NavProfile(), wall.s, wall.g, bag, out var noPickPlain);
            T("加罚:只能搭的地方照旧搭", noPick.Ready && noPick.Refined == null
                && RoutePlanner.BuiltOn(noPick.Result.Path) == RoutePlanner.BuiltOn(noPickPlain.Result.Path), Show(noPick));

            // 上下两条三格高的走廊(顶着头跳不起来)。上面那条 P、G 之间一个 6 格宽的坑(底下岩浆),直着过去要铺 5 块;
            // 绕路:左头掉到下走廊,往右走,过一个 2 格宽的小坑(铺 1 块),右头两级台子跳回上走廊
            var loop = Raw(Loop());
            var around = Both(loop.view, new NavProfile(), loop.s, loop.g, bag, out var straight);
            T("加罚:不加时直着铺 5 块", straight.Ready && RoutePlanner.BuiltOn(straight.Result.Path) == (5, 0), Show(straight));
            T("加罚:多绕 200 帧省 4 块", around.Ready && around.Refined != null && RoutePlanner.BuiltOn(around.Result.Path) == (1, 0), Show(around));
            if (around.Ready)
            {
                string walked = Drive(new FakeBody(new GridOverlay(loop.view), new NavProfile(), loop.s), around.Result.Path, new NavProfile());
                T("加罚:绕的那条走得到", walked == null, walked);
            }

            // 崖高从 4 到 12:换了路就一定搭得更少,没换就和原来一样
            for (int h = 4; h <= 12; h++)
            {
                var cliff = Raw(PenaltyCliff(h));
                var up = Both(cliff.view, new NavProfile { PickPower = 55 }, cliff.s, cliff.g, bag, out var piled);
                var (b0, r0) = RoutePlanner.BuiltOn(piled.Result.Path);
                var (b1, r1) = RoutePlanner.BuiltOn(up.Result.Path);
                T($"加罚:崖{h} 不会搭得更多", up.Ready && (up.Refined != null ? b1 + r1 < b0 + r0 : (b1, r1) == (b0, r0)), Show(piled) + " => " + Show(up));
            }

            // 价钱:罚只在加罚的表里,按块、按根算
            var events = new[] { new CostEvent(CostEventKind.BlockPlaced, 2), new CostEvent(CostEventKind.RopeLine, 1) };
            var ctx = new CostContext(bag, bag, 0);
            T("加罚:Mid 表不收", new PriceTableCost(PriceTableCost.Mid).Score(events, ctx) == 0f);
            T("加罚:加罚表每块 600 每根绳 300", new PriceTableCost(PriceTableCost.MidBuildPenalty).Score(events, ctx) == 1500f);
            // 封顶:比最便宜的路还低就搜不到,而且不算证明
            var capped = LabelSearch.Run(new SearchRequest
            {
                View = wall.view, Profile = new NavProfile { PickPower = 55 }, Start = AnchorPose.OnGround(wall.s.X, wall.s.Y), Goal = new StandAt(wall.g),
                Stock = bag, Policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(100, 100), DominanceMode.IgnoreEdits),
                Envelope = new NavEnvelope(-1000, 1000), CostBound = 300f
            });
            T("加罚:封顶以下没路不算证明", capped.Status != SearchStatus.Complete && !capped.IsProof, $"{capped.Status} {capped.Cost}");
        }

        static string[] Loop()
        {
            const int w = 52;
            var rows = new char[19][];
            for (int y = 0; y < rows.Length; y++) rows[y] = new string('#', w).ToCharArray();
            void Air(int x0, int x1, int y0, int y1) { for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++) rows[y][x] = '.'; }
            Air(42, 50, 1, 4);     // 右头空腔加高,跳台子要净空
            Air(1, 50, 5, 7);      // 上走廊
            Air(1, 9, 8, 14);      // 左头空腔,从上走廊掉到下走廊
            Air(45, 50, 8, 11);    // 右头空腔。列 42..44 的第 8 行留着,是上走廊地面伸出来的台子
            Air(42, 44, 9, 11);
            Air(1, 50, 12, 14);    // 下走廊
            for (int x = 47; x <= 50; x++) rows[12][x] = '#';   // 右头中间那级台子
            Air(22, 27, 8, 9);     // 上走廊的大坑
            for (int x = 22; x <= 27; x++) rows[10][x] = 'L';
            Air(24, 25, 15, 16);   // 下走廊的小坑
            rows[17][24] = rows[17][25] = 'L';
            rows[7][14] = 'P';
            rows[7][34] = 'G';
            return rows.Select(r => new string(r)).ToArray();
        }

        // 左边平地,右边一整块 h 格高的土崖,目标在崖顶
        static string[] PenaltyCliff(int h)
        {
            const int w = 40, ground = 20;
            var rows = new char[ground + 2][];
            for (int y = 0; y < rows.Length; y++) rows[y] = new string('#', w).ToCharArray();
            for (int y = 1; y <= ground; y++)
                for (int x = 1; x < w - 1; x++)
                    rows[y][x] = x >= 20 && y > ground - h ? '#' : '.';
            rows[ground][10] = 'P';
            rows[ground - h][24] = 'G';
            return rows.Select(r => new string(r)).ToArray();
        }

        // Codex 审查提出的问题,每条一个可执行的复现
        static void Findings()
        {
            // P0-01:目标格还是实心,不能算挖空
            var solidGoal = Raw("##########", "#........#", "#........#", "#.P...#..#", "##########");
            var mined = Go(solidGoal.view, solidGoal.s, new MineTile(new TilePos(6, 3)), Items(), new NavProfile { PickPower = 40 });
            var afterMine = new GridOverlay(solidGoal.view);
            foreach (var e in mined.Path) afterMine = e.Apply(afterMine);
            T("P0-01 挖空才算完成", mined.Status == SearchStatus.Complete && !afterMine[6, 3].Has(NavCellFlags.Solid),
                $"{mined.Status} path={mined.Path.Count} 目标实心={afterMine[6, 3].Has(NavCellFlags.Solid)}");

            var unknownGoal = Raw("##########", "#........#", "#........#", "#.P...?..#", "##########");
            var unknownMine = Go(unknownGoal.view, unknownGoal.s, new MineTile(new TilePos(6, 3)), Items(), new NavProfile { PickPower = 40 });
            T("P0-01 未知格不能完成", unknownMine.Status != SearchStatus.Complete, unknownMine.Status.ToString());

            // P0-02:唯一的跳跃通道穿过未知格,不能宣称已证明不可达。
            // 未知列离崖边 3 格,人站在崖边时身体一圈摸不到,只有跳跃轨迹会穿过它
            var corridor = Raw(
                "#####################",
                "#........??.........#",
                "#........??.........#",
                "#........??.........#",
                "#........??.........#",
                "#........??.........#",
                "#.P......??.....G...#",
                "######...??...#######",
                "######LLL??LLL#######",
                "#####################");
            var open = Go(corridor.view, corridor.s, new StandAt(corridor.g), Items());
            T("P0-02 通道未知不算证明", open.Status != SearchStatus.Complete && !open.IsProof, $"{open.Status} proof={open.IsProof}");

            // P0-03:放开限制的搜索不能还带着挖阶方向
            // 目标在左上,但左边的岩石挖不动,只能朝远离目标的右边挖台阶上去,再走回来
            const string awayStairs = "# start: 9 21\n# goal: 2 10\n# profile: pick=40\n# expect: arrived\n# maxDescent: 0\n---\n"
                + "########################\n#......................#\n#......................#\n#......................#\n"
                + "#......................#\n#......................#\n#......................#\n#......................#\n"
                + "#......................#\n#......................#\n#......................#\n"
                + "UUUUUUUU################\nUUUUUUUU################\nUUUUUUUU################\nUUUUUUUU################\n"
                + "UUUUUUUU################\nUUUUUUUU################\nUUUUUUUU################\nUUUUUUUU################\n"
                + "UUUUUUUU...#############\nUUUUUUUU...#############\nUUUUUUUU...#############\n########################\n";
            var away = Scenario.Parse(awayStairs, "away");
            var awayRun = Harness.Run(away, new RunConfig(PriceTableCost.Mid, 20, 40));
            T("P0-03 只能反向挖时要能到", awayRun.Outcome == "arrived", $"{awayRun.Outcome} {awayRun.FailReason}");

            var awayOpen = Go(away.View, away.Start, new StandAt(away.Goal), Items(), new NavProfile { PickPower = 40 }, towardOnly: false);
            T("P0-03 放开后不再受限", !awayOpen.Restricted, $"{awayOpen.Status} restricted={awayOpen.Restricted}");

            // P0-03:穷尽但不是证明时,不能报 unreachable
            T("P0-03 不是证明不报不可达", Harness.Classify(new SearchResult { Status = SearchStatus.Exhausted, IsProof = false }) != "unreachable", "");

            // P0-04:路径上后来多了实心块,前置条件必须失败,ReadSet 必须包含这一格
            var shaft = Map(Pit(10));
            var fell = Go(shaft.view, shaft.s, new StandAt(shaft.g), Items());
            var fall = fell.Path.First(e => e.Kind == EdgeKind.Fall);
            int midRow = (fall.From.Tile.Y + fall.To.Tile.Y) / 2;
            var blocked = new GridOverlay(shaft.view).With(fall.To.Tile.X, midRow, new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26));
            T("P0-04 路径被堵要失败", !fall.PreconditionsHold(blocked, Items()), "前置仍然成立");
            T("P0-04 ReadSet 含路径格", Reads(fall, new GridOverlay(shaft.view), Items()).Contains(new TilePos(fall.To.Tile.X, midRow)), "");

            // P0-04:放置目标现在有家具,不能靠 Apply 变出结果
            var ditch = Raw("#################", "#...............#", "#...............#", "#.P.........G...#", "####........#####", "####........#####", "####LLLLLLLL#####", "#################");
            var bridged = Go(ditch.view, ditch.s, new StandAt(ditch.g), Items(plat: 20));
            var first = bridged.Path.First(e => e.Kind == EdgeKind.Bridge);
            var taken = new GridOverlay(ditch.view).With(first.Edits[0].Tile.X, first.Edits[0].Tile.Y,
                new NavCell(NavCellFlags.Furniture | NavCellFlags.Occupied));
            T("P0-04 施工不能被变出来", !first.PreconditionsHold(taken, Items(plat: 20)), "目标格有家具,前置仍然成立");

            // P1:混合物品的费用不能受分组影响
            var cost = new PriceTableCost(PriceTableCost.High);
            var both = Items(rope: 10, plat: 10);
            float apart = cost.Score(new[] { new CostEvent(CostEventKind.ItemUse, 1, Scenario.RopeItem) }, new CostContext(both, both, 0))
                + cost.Score(new[] { new CostEvent(CostEventKind.ItemUse, 1, Scenario.PlatformItem) }, new CostContext(both, Items(rope: 9, plat: 10), 0));
            float together = cost.Score(new[]
            {
                new CostEvent(CostEventKind.ItemUse, 1, Scenario.RopeItem),
                new CostEvent(CostEventKind.ItemUse, 1, Scenario.PlatformItem)
            }, new CostContext(both, both, 0));
            T("P1 混合物品分组不变", Math.Abs(apart - together) < 0.01f, $"分开={apart} 合并={together}");

            // P1:Phi 在硬边界内也要有软惩罚
            var phi = new TaskEnvelopePolicy(20, 40, SoftPenalty.Phi);
            var band = phi.Create(new TilePos(0, 100), new TilePos(0, 100));
            T("P1 Phi 带内生效", phi.PenaltyTicks(new[] { 100, 110 }, band, 100) > 0f, "带内下探 10 行惩罚为 0");
            T("P1 Phi 起终点之间不收费", new TaskEnvelopePolicy(20, 40, SoftPenalty.Phi) is var between
                && between.PenaltyTicks(new[] { 100, 110 }, between.Create(new TilePos(0, 100), new TilePos(0, 120)), 120) == 0f, "");

            // 修复后的补充回归
            T("目标格清掉靠的是 MineTarget 边", mined.Path.Count > 0 && mined.Path[mined.Path.Count - 1].Kind == EdgeKind.MineTarget, Kinds(mined));

            var fallIntoUnknown = Raw("##########", "#........#", "#........#", "#........#", "#........#", "#........#", "#.P....G.#", "####..####", "####..####", "####?.####", "##########");
            var seen = Go(fallIntoUnknown.view, fallIntoUnknown.s, new StandAt(fallIntoUnknown.g), Items());
            T("已知路线不受未知格影响", seen.Status == SearchStatus.Complete, seen.Status.ToString());

            var pit = Map(Pit(30));
            var roped = Go(pit.view, pit.s, new StandAt(pit.g), Items(rope: 40));
            var ropeDown = roped.Path.First(e => e.Kind == EdgeKind.RopeDown);
            T("建绳失败能回到崖边", ropeDown.Fallback == ropeDown.From, $"{ropeDown.Fallback}");
            T("建绳覆盖下降路径", Reads(ropeDown, new GridOverlay(pit.view), Items(rope: 40)).Contains(new TilePos(ropeDown.Edits[0].Tile.X, ropeDown.To.Tile.Y - 5)), "");
            var cutRope = new GridOverlay(pit.view).With(ropeDown.Edits[0].Tile.X, ropeDown.To.Tile.Y - 2, new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26));
            T("建绳路径被堵要失败", !ropeDown.PreconditionsHold(cutRope, Items(rope: 40)), "");

            // 同一条路线,世界里井中间多了一层实心,审计要自己看出走不通
            var sealedRows = Pit(30);
            sealedRows[15] = new string('#', sealedRows[15].Length);
            var sealedPit = Map(sealedRows.ToArray());
            var auditPit = new Scenario
            {
                Name = "sealed", View = sealedPit.view, Start = pit.s, Goal = pit.g, Stock = Items(rope: 40),
                Profile = new NavProfile(), Expect = "arrived", MaxDescent = 0
            };
            T("审计:绳路被堵算误报", Harness.Audit(auditPit, new RunResult { Outcome = "arrived", Path = roped.Path })
                .Any(v => v.Gate == Harness.FalseArrived));

            var c30 = Map(Cliff(30));
            var stepped = Go(c30.view, c30.s, new StandAt(c30.g), Items(plat: 40));
            var placeJump = stepped.Path.First(e => e.Kind == EdgeKind.PlaceJump);
            T("放块加起跳算两次动作", placeJump.Events.First(e => e.Kind == CostEventKind.ActionStart).Amount == 2, "");

            // 审计必须自己判,不能靠规划器
            var flat = Scenario.Parse(FlatText, "audit");
            var start = AnchorPose.OnGround(flat.Start.X, flat.Start.Y);
            var noPick = FakeEdge(EdgeKind.MineTarget, start, start, edits: new[]
            {
                new TileEdit(new TilePos(5, 6), NavCell.Air, EditKind.Clear)
            });
            T("审计:没镐却挖了", Harness.Audit(flat, new RunResult { Outcome = "partial", Path = new[] { noPick } }).Any(v => v.Gate == Harness.IllegalEdit));
            var floating = FakeEdge(EdgeKind.Bridge, start, start, consumption: Items(plat: 1), edits: new[]
            {
                new TileEdit(new TilePos(6, 2), new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied))
            });
            var withPlat = flat.Leg(flat.View, flat.Start, flat.Goal, Items(plat: 5));
            T("审计:悬空放置", Harness.Audit(withPlat, new RunResult { Outcome = "partial", Path = new[] { floating } }).Any(v => v.Gate == Harness.IllegalEdit));
            var through = FakeEdge(EdgeKind.Fall, start, AnchorPose.OnGround(flat.Goal.X, flat.Goal.Y));
            var wall = Scenario.Parse(FlatText.Replace("#..........#\n#..........#\n#..........#\n#..........#\n#..........#", "#..........#\n#..........#\n#....##....#\n#....##....#\n#....##....#"), "wall");
            var jumpedThrough = FakeEdge(EdgeKind.Walk, AnchorPose.OnGround(wall.Start.X, wall.Start.Y), AnchorPose.OnGround(5, 5));
            T("审计:终点在墙里算误报", Harness.Audit(wall.Leg(wall.View, wall.Start, new TilePos(5, 5), wall.Stock), new RunResult { Outcome = "arrived", Path = new[] { jumpedThrough } })
                .Any(v => v.Gate == Harness.FalseArrived));
        }

        static ResourceVector Items(int rope = 0, int plat = 0, int solid = 0) => Scenario.Inventory(rope, plat, solid);

        static (GridView view, TilePos s, TilePos g) Raw(params string[] rows)
        {
            var view = Scenario.ParseMap(rows, out var s, out var g);
            return (view, s ?? default, g ?? default);
        }

        // 自动加封顶和头顶空间,否则身体伸到窗口外会被当成未知
        static (GridView view, TilePos s, TilePos g) Map(params string[] body)
        {
            int width = body.Max(r => r.Length);
            var rows = new List<string> { new string('#', width) };
            for (int i = 0; i < 3; i++) rows.Add("#" + new string('.', width - 2) + "#");
            rows.AddRange(body);
            return Raw(rows.ToArray());
        }

        static SearchResult Go(GridView view, TilePos start, NavGoal goal, ResourceVector stock, NavProfile profile = null,
            NavEnvelope? envelope = null, DominanceMode dominance = DominanceMode.ExactEdits, int budget = 15000,
            float weight = Harness.HeuristicWeight, bool towardOnly = true) =>
            LabelSearch.Run(new SearchRequest
            {
                View = view,
                Profile = profile ?? new NavProfile(),
                Start = AnchorPose.OnGround(start.X, start.Y),
                Goal = goal,
                Stock = stock,
                Policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(100, 100), dominance),
                Envelope = envelope ?? new NavEnvelope(-1000, 1000),
                BuildTowardGoalOnly = towardOnly,
                HeuristicWeight = weight,
                MaxExpansions = budget
            });

        static string Kinds(SearchResult r) =>
            string.Join(",", r.Path.GroupBy(e => e.Kind).Select(g => $"{g.Key}x{g.Count()}"));

        static int Used(SearchResult r, int item) => r.Path.Sum(e => e.Consumption[item]);

        static TilePos[] Reads(NavEdge edge, in GridOverlay world, ResourceVector stock, NavProfile profile = null)
        {
            edge.PreconditionsHold(world, stock, out var reads, profile);
            return reads;
        }

        // 每条路线都在世界上回放一遍,前后置条件都要成立
        static bool Replay(GridView view, TilePos start, ResourceVector stock, SearchResult r, out string why, NavProfile profile = null)
        {
            var world = new GridOverlay(view);
            var pose = AnchorPose.OnGround(start.X, start.Y);
            foreach (var edge in r.Path)
            {
                why = $"{edge.Kind} {edge.From.Tile}->{edge.To.Tile}";
                if (edge.From != pose) { why += " 不连续"; return false; }
                if (!edge.PreconditionsHold(world, stock, out var reads, profile)) { why += " 前置不成立"; return false; }
                if (reads.Length == 0) { why += " ReadSet 空"; return false; }
                if (!stock.TryTake(edge.Consumption, out stock)) { why += " 库存"; return false; }
                world = edge.Apply(world);
                if (!edge.Post.TilesHold(world)) { why += " 后置不成立"; return false; }
                pose = edge.To;
            }
            why = "";
            return true;
        }

        static SearchResult Arrive(string name, GridView view, TilePos start, NavGoal goal, ResourceVector stock,
            EdgeKind? must = null, NavProfile profile = null)
        {
            var r = Go(view, start, goal, stock, profile);
            T(name + ":到达", r.Status == SearchStatus.Complete, $"{r.Status} exp={r.Expanded} end={r.End.Tile.X},{r.End.Tile.Y} {Kinds(r)}");
            if (r.Status != SearchStatus.Complete) return r;
            T(name + ":回放", Replay(view, start, stock, r, out var why, profile), why);
            if (must != null) T(name + ":用到 " + must, r.Path.Any(e => e.Kind == must), Kinds(r));
            return r;
        }

        static void Basics()
        {
            T("floor-neg", TilePos.FromWorld(new WorldPx(-1, -17)) == new TilePos(-1, -2));
            T("center", new TilePos(2, 3).Center == new WorldPx(40, 56));
            T("roundtrip", new TilePos(3209, 438).Center.ToTile() == new TilePos(3209, 438));

            var p = new NavProfile();
            T("cols", p.BodyCols == 2 && p.BodyRows == 3);
            var g = AnchorPose.OnGround(10, 20).BodyBox(p);
            T("ground-box", g == new PxBox(166, 294, 20, 42));
            T("ground-rect", TileRect.Covering(g) == new TileRect(10, 18, 11, 20));
            T("rope-c", AnchorPose.OnRope(10, 20, RopeSide.Center).BodyBox(p).Left == 158);
            T("rope-r", AnchorPose.OnRope(10, 20, RopeSide.Right).BodyBox(p).Left == 164);
            T("rope-l", AnchorPose.OnRope(10, 20, RopeSide.Left).BodyBox(p).Left == 152);
            T("rope-none", Throws<ArgumentOutOfRangeException>(() => AnchorPose.OnRope(1, 1, RopeSide.None)));
            T("key-eq", AnchorPose.OnGround(1, 2) == AnchorPose.OnGround(1, 2));
            T("three-cols", TileRect.Covering(new PxBox(45, 16, 20, 42)) == new TileRect(2, 1, 4, 3));
            T("four-rows", TileRect.Covering(new PxBox(32, 10, 20, 42)) == new TileRect(2, 0, 3, 3));

            NavGoal goal = new NearestStand(new TilePos(1, 2), 3);
            T("goal", goal.Requested == new TilePos(1, 2) && ((NearestStand)goal).Radius == 3);
            T("goal-r0", Throws<ArgumentOutOfRangeException>(() => new NearestStand(new TilePos(1, 2), 0)));
            T("goal-kind", new StandAt(new TilePos(1, 1)) != (NavGoal)new ReachTile(new TilePos(1, 1)));

            var a = ResourceVector.From(new[] { Kv(965, 10), Kv(2, 5), Kv(965, 3), Kv(94, 0) });
            T("merge", a[965] == 13 && a[2] == 5 && a[94] == 0 && a.KindCount == 2);
            T("neg", Throws<ArgumentOutOfRangeException>(() => ResourceVector.From(new[] { Kv(1, -1) })));
            T("covers", a.Covers(Vec(965, 13)) && !a.Covers(Vec(965, 14)) && !a.Covers(Vec(7, 1)) && a.Covers(ResourceVector.Empty));
            T("take", a.TryTake(Vec(965, 13), out var rest) && rest[965] == 0 && rest.KindCount == 1 && rest[2] == 5);
            T("take-fail", !a.TryTake(Vec(2, 6), out var same) && ReferenceEquals(same, a));
            T("take-all", Vec(1, 2).TryTake(Vec(1, 2), out var none) && ReferenceEquals(none, ResourceVector.Empty));
            T("eq", ResourceVector.From(new[] { Kv(1, 2), Kv(3, 4) }).Equals(ResourceVector.From(new[] { Kv(3, 4), Kv(1, 2) })));

            var env = new NavEnvelope(100, 200);
            T("env-in", env.Contains(100, 200) && !env.Contains(99, 150));
            T("env-exc", env.Excursion(210) == 10 && env.Excursion(90) == 10 && env.Excursion(150) == 0);
            T("env-return", env.AllowsEdge(210, 205, 210) && !env.AllowsEdge(210, 205, 212) && env.AllowsEdge(150, 120, 180));
            T("env-swing", !env.AllowsEdge(150, 150, 201) && !env.AllowsEdge(205, 90, 205));
            T("env-bad", Throws<ArgumentOutOfRangeException>(() => new NavEnvelope(5, 4)));
            T("clamp", NavCell.ClampMineTicks(70000) == ushort.MaxValue && NavCell.ClampMineTicks(-5) == 0);

            var solid = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 30);
            var cells = new NavCell[10 * 8];
            for (int x = 0; x < 10; x++) cells[5 * 10 + x] = solid;
            var view = new GridView(0, 0, 10, 8, cells, 7);
            cells[0] = solid;
            T("cloned", view[0, 0] == NavCell.Air);
            T("outside", view[-1, 0].Has(NavCellFlags.Unknown) && view[10, 0].Has(NavCellFlags.Unknown));
            T("len", Throws<ArgumentException>(() => new GridView(0, 0, 2, 2, new NavCell[3])));

            var o = new GridOverlay(view);
            T("stand", o.CanStand(2, 4));
            T("stand-air", !o.CanStand(2, 3));
            T("stand-solid", !o.CanStand(2, 5));
            T("stand-edge", !o.CanStand(9, 4) && !o.BodyClear(9, 4));

            var plat = new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied);
            var over = o.With(2, 3, plat);
            T("plat-pass", over.BodyClear(2, 4));
            T("plat-no-stand", !over.CanStand(2, 4));
            T("plat-support", over.CanStand(2, 2));

            var door = o.With(3, 3, new NavCell(NavCellFlags.Door | NavCellFlags.Occupied));
            T("门能穿过去,但不能挖", door.BodyClear(2, 4) && !TileRules.CanClear(door, new TilePos(3, 3), new NavProfile { PickPower = 100 }));
            var spike = o.With(3, 3, new NavCell(NavCellFlags.Solid | NavCellFlags.Hazard | NavCellFlags.Spike | NavCellFlags.Occupied, 20));
            T("刺能挖", TileRules.CanClear(spike, new TilePos(3, 3), new NavProfile { PickPower = 40 }));
            T("刺没镐挖不了", !TileRules.CanClear(spike, new TilePos(3, 3), new NavProfile()));
            var mine = o.With(3, 3, new NavCell(NavCellFlags.Solid | NavCellFlags.Hazard | NavCellFlags.Occupied, 20));
            T("别的危险格(地雷)还是不挖", !TileRules.CanClear(mine, new TilePos(3, 3), new NavProfile { PickPower = 40 }));
            // 竖井保护:地狱直通车的井里寻路不放块(11-05)
            var stanceNear = new PxBox(1 * 16, 2 * 16, 20, 42);
            var placeRules = new ProvisionalPlacementRules();
            NoPlaceZones.Set(2, 4, 0);
            var inShaft = placeRules.Check(new PlacementQuery(PlaceKind.SolidBlock, new TilePos(3, 3), stanceNear), o, new NavProfile());
            NoPlaceZones.Clear();
            T("竖井保护:井里不放块", inShaft == PlacementVerdict.Forbidden, inShaft.ToString());
            T("竖井保护:清掉以后照常判", placeRules.Check(new PlacementQuery(PlaceKind.SolidBlock, new TilePos(3, 3), stanceNear), o, new NavProfile()) != PlacementVerdict.Forbidden);
            var midCost = new PriceTableCost(PriceTableCost.Mid);
            var costCtx = new CostContext(ResourceVector.Empty, ResourceVector.Empty, 0);
            float dirt = midCost.Score(new[] { new CostEvent(CostEventKind.TileCleared, 20) }, costCtx);
            float spikeCost = midCost.Score(new[] { new CostEvent(CostEventKind.TileCleared, 20), new CostEvent(CostEventKind.HazardCleared, 1) }, costCtx);
            T("挖刺和挖普通砖一个价", spikeCost == dirt, $"{dirt} vs {spikeCost}");
            var lavaBody = o.With(3, 4, new NavCell(NavCellFlags.Lava, 0, 255));
            T("lava-body", lavaBody.BodyClear(2, 4) && !lavaBody.CanStand(2, 4));
            T("half-over", o.With(3, 5, NavCell.Air).CanStand(2, 4));
            T("lava-foot", !o.With(3, 5, new NavCell(NavCellFlags.Lava, 0, 255)).HasSupport(2, 4));
            T("spike-foot", !o.With(2, 5, new NavCell(NavCellFlags.Solid | NavCellFlags.Hazard | NavCellFlags.Occupied)).CanStand(2, 4));
            T("no-floor", !o.With(2, 5, NavCell.Air).With(3, 5, NavCell.Air).CanStand(2, 4));

            T("box-touch", o.BoxClear(new PxBox(32, 80 - 42, 20, 42)));
            T("box-hit", !o.BoxClear(new PxBox(32, 80 - 41, 20, 42)));
            T("box-any", o.AnyIn(new PxBox(0, 76, 8, 8), NavCellFlags.Solid));

            T("cost-event", new CostEvent(CostEventKind.ItemUse, 1, 965) == new CostEvent(CostEventKind.ItemUse, 1, 965));
            T("policy", new NavPolicy(null, null, DominanceMode.ExactEdits).Dominance == DominanceMode.ExactEdits);
        }

        static KeyValuePair<int, int> Kv(int item, int count) => new(item, count);
        static ResourceVector Vec(int item, int count) => ResourceVector.From(new[] { Kv(item, count) });

        static void Delta_()
        {
            var cells = new NavCell[80];
            var solid = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 30);
            for (int x = 0; x < 10; x++) cells[50 + x] = solid;
            var view = new GridView(0, 0, 10, 8, cells);
            var o = new GridOverlay(view);

            var c1 = new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied);
            var c2 = new NavCell(NavCellFlags.Rope | NavCellFlags.Occupied);
            var ab = o.With(1, 1, c1).With(2, 2, c2);
            var ba = o.With(2, 2, c2).With(1, 1, c1);
            T("read", ab[1, 1] == c1 && ab[2, 2] == c2 && ab[3, 3] == NavCell.Air);
            T("base-intact", view[1, 1] == NavCell.Air && o[1, 1] == NavCell.Air);
            T("order", ab.SameContent(ba) && ab.Edits.ContentHash == ba.Edits.ContentHash && ab.Edits.Count == 2);
            T("diff", !ab.SameContent(o.With(1, 1, c2).With(2, 2, c1)));
            T("diff-count", !ab.SameContent(o.With(1, 1, c1)));
            var rewrite = o.With(1, 1, c2).With(1, 1, c1);
            T("rewrite", rewrite.Edits.Count == 1 && rewrite[1, 1] == c1 && rewrite.SameContent(o.With(1, 1, c1)));
            var restored = o.With(1, 5, NavCell.Air).With(1, 5, solid);
            T("restore", restored.Edits.Count == 0 && restored.Edits.ContentHash == 0 && restored.SameContent(o));
            T("noop", ReferenceEquals(o.With(1, 1, NavCell.Air).Edits, Delta.Empty));
            T("edit-outside", Throws<ArgumentOutOfRangeException>(() => o.With(99, 0, c1)));
            T("other-view", !o.SameContent(new GridOverlay(new GridView(0, 0, 10, 8, new NavCell[80]))));

            var chain = o;
            for (int i = 0; i < 64; i++) chain = chain.With(i % 10, i % 8, c1);
            T("chain-read", chain[3, 3] == c1 && chain.Edits.TryGet(3, 3, out _));

            // 长链(跨好几张索引):随机改、改回、覆盖,读出来的必须和逐格记账一致;顺序不同内容相同时 SameContent 要认
            var rnd = new Random(1104);
            var model = new Dictionary<(int X, int Y), NavCell>();
            var pool = new[] { c1, c2, solid, NavCell.Air };
            var longChain = o;
            for (int i = 0; i < 400; i++)
            {
                int x = rnd.Next(10), y = rnd.Next(8);
                var c = pool[rnd.Next(pool.Length)];
                longChain = longChain.With(x, y, c);
                model[(x, y)] = c;
            }
            bool allMatch = true;
            int netCount = 0;
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 10; x++)
                {
                    var want = model.TryGetValue((x, y), out var m) ? m : view[x, y];
                    allMatch &= longChain[x, y] == want;
                    if (want != view[x, y]) netCount++;
                }
            T("long-chain-read", allMatch);
            T("long-chain-count", longChain.Edits.Count == netCount, $"{longChain.Edits.Count} vs {netCount}");
            var shuffled = o;
            foreach (var kv in model.OrderBy(_ => rnd.Next()))
                shuffled = shuffled.With(kv.Key.X, kv.Key.Y, kv.Value);
            T("long-chain-same", longChain.SameContent(shuffled) && shuffled.SameContent(longChain));
            T("long-chain-diff", !longChain.SameContent(shuffled.With(0, 0, longChain[0, 0] == c1 ? c2 : c1)));
            var fork1 = longChain.With(4, 4, c1);
            var fork2 = longChain.With(4, 4, c2);
            var base44 = model.TryGetValue((4, 4), out var m44) ? m44 : view[4, 4];
            T("long-chain-fork", fork1[4, 4] == c1 && fork2[4, 4] == c2 && longChain[4, 4] == base44);
            // 改回底图的格,索引里也得读到底图的值
            var reverted = longChain.With(4, 4, c1).With(4, 4, view[4, 4]);
            for (int i = 0; i < 40; i++) reverted = reverted.With(i % 10, 7, c2);
            T("long-chain-revert", reverted[4, 4] == view[4, 4] && Enumerable.Range(0, 10).All(x => reverted[x, 7] == c2));
        }

        static void JumpTable_()
        {
            var p = new NavProfile();
            var table = new JumpTable(p);
            // 最多上升 93px,即 5.8 格
            T("jt:rise5", table.Get(0, -5).Count > 0 && table.Get(3, -5).Count > 0);
            T("jt:no-rise6", table.Get(0, -6).Count == 0 && table.Get(3, -6).Count == 0);
            T("jt:flat-range", table.Get(9, 0).Count > 0 && table.Get(12, 0).Count == 0);
            var f = table.Get(3, 0)[0];
            T("jt:fields", f.Swept.Length > 0 && f.Ticks > 0 && f.ApexRow < 0 && f.FallRows == -f.ApexRow, $"apex={f.ApexRow} ticks={f.Ticks}");
            T("jt:sorted", table.Keys.All(k =>
            {
                var list = table.Get(k.Dx, k.Dy);
                return Enumerable.Range(1, list.Count - 1).All(i => list[i - 1].Ticks <= list[i].Ticks);
            }));
            T("jt:fall", table.FallTicks(20) == 44 && table.FallTicks(0) == 0, table.FallTicks(20).ToString());
            T("jt:delayed-steer", table.Keys.Any(k => table.Get(k.Dx, k.Dy).Any(j => j.SteerDelay > 0)));
            T("jt:cache", ReferenceEquals(JumpTable.For(p), JumpTable.For(p with { PickPower = 99 })));
            T("jt:rebuild", !ReferenceEquals(JumpTable.For(p), JumpTable.For(p with { JumpSpeed = 6f })));

            // 只压住一点的格子不算落脚点,实测这种落点会随机擦过去掉下去
            var prims = table.Keys.SelectMany(k => table.Get(k.Dx, k.Dy)).ToList();
            float Overlap(JumpPrim j, int col) =>
                MathF.Min(j.LandLeft + p.WidthPx, (col + 1) * 16f) - MathF.Max(j.LandLeft, col * 16f);
            JumpFit LandOn(JumpPrim j, int col)
            {
                const int width = 60, height = 40, x = 30, y = 20;
                var cells = new NavCell[width * height];
                var solid = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26);
                cells[(y + 1) * width + x] = cells[(y + 1) * width + x + 1] = solid;
                cells[(y + j.Dy + 1) * width + x + col] = solid;
                return j.Check(new GridOverlay(new GridView(0, 0, width, height, cells)), x, y);
            }
            T("jt:firm-cols", prims.All(j => Enumerable.Range(j.LandMinCol, j.LandMaxCol - j.LandMinCol + 1)
                .All(col => Overlap(j, col) >= JumpTable.FirmPx)));
            var sliver = prims.Where(j => j.Dy != 0 && Overlap(j, j.LandMaxCol + 1) > 0f)
                .First(j => LandOn(j, j.LandMaxCol) == JumpFit.Fits);
            T("jt:sliver-landing", LandOn(sliver, sliver.LandMaxCol + 1) == JumpFit.Blocked,
                $"压住 {Overlap(sliver, sliver.LandMaxCol + 1):0.0}px");
        }

        static void Moves()
        {
            var flat = Map("#.P..........G..#", "#################");
            Arrive("平地", flat.view, flat.s, new StandAt(flat.g), Items());

            var step = Map("#..........G.#", "#.P....#######", "##############");
            Arrive("台阶", step.view, step.s, new StandAt(step.g), Items());

            // 墙在起跳点旁边:要先升过墙头才能转向,空地轨迹会撞墙
            var wall = Map("#...........#", "#.......G...#", "#......######", "#......######", "#......######", "#......######", "#.P....######", "#############");
            Arrive("贴墙跳 5 格", wall.view, wall.s, new StandAt(wall.g), Items(), EdgeKind.Jump);

            var narrow = Map("#.P......#", "####.#####", "####.#####", "####G#####", "##########");
            T("单格竖井下不去", Go(narrow.view, narrow.s, new StandAt(narrow.g), Items()).Status != SearchStatus.Complete);

            // 一整列刺从地板顶到天花板:跳不过去,只能挖穿(1104 地牢刺墙、刺坑全报 no_route)
            var pick = new NavProfile { PickPower = 40 };
            var spikeWall = Raw("##############", "#.....^......#", "#.....^......#", "#.....^......#", "#.P...^...G..#", "##############");
            Arrive("刺墙挖过去", spikeWall.view, spikeWall.s, new StandAt(spikeWall.g), Items(), EdgeKind.MineForward, pick);
            var hardWall = Raw("##############", "#.....U......#", "#.....U......#", "#.....U......#", "#.P...U...G..#", "##############");
            T("挖不动的墙还是过不去", Go(hardWall.view, hardWall.s, new StandAt(hardWall.g), Items(), pick).Status != SearchStatus.Complete);
            // 深坑上盖着一层裂砖:裂砖上照走,踩塌了掉进坑有清陷阱兜底(11-05 主播定)
            var crackedFloor = Raw("##############", "#............#", "#............#", "#............#", "#.P.....G....#", "###xxxxxxxx###", "###........###", "###........###", "###........###", "##############");
            var overCracked = Arrive("裂砖地面照走", crackedFloor.view, crackedFloor.s, new StandAt(crackedFloor.g), Items(), null, pick);
            bool OnX(AnchorPose pose) => Enumerable.Range(pose.Tile.X, 2).All(c => crackedFloor.view[c, pose.Tile.Y + 1].Has(NavCellFlags.Cracked));
            T("裂砖地面照走:踩着裂砖到", overCracked.Path.Any(e => OnX(e.To)) && overCracked.Path.All(e => e.Edits.Length == 0), Kinds(overCracked));
            // 目标在裂砖盖住的坑底:挖开裂砖下去
            var crackedPit = Raw("##############", "#............#", "#............#", "#............#", "#.P..........#", "###xxxxxxxx###", "###........###", "###........###", "###......G.###", "##############");
            Arrive("裂砖坑底", crackedPit.view, crackedPit.s, new StandAt(crackedPit.g), Items(), null, pick);
            // 1105 新世界地牢 (509,1082):人在一排平台底下,平台上面隔一行是之前自己搭桥铺的一排土。
            // 跳穿平台站上去要把那排土挖开,但人站在平台下面够不着、也没有"隔着平台挖"的动作
            var underBridge = Raw(
                "UUUUUUUUUUUUUU",
                "U............U",
                "U............U",
                "U.........G..U",
                "U############U",
                "U............U",
                "U~~~~~~~~~~~~U",
                "U............U",
                "U............U",
                "U....P.......U",
                "UUUUUUUUUUUUUU");
            var outFromUnder = Go(underBridge.view, underBridge.s, new StandAt(underBridge.g), Items(solid: 50), pick);
            T("压在自己搭的桥下:挖开爬出去", outFromUnder.Status == SearchStatus.Complete, $"{outFromUnder.Status} 展开{outFromUnder.Expanded} {string.Join(" ", outFromUnder.Path.Select(e => e.Kind))}");
            // 竖井保护:从井左边走到右边,中间一大段要搭桥,井(13..15 三列)正好在中间。
            // 不保护时桥直着铺过井口;保护后井里一块都不放,桥铺到井边跳过去,对面落点再放块
            // 洞里都有背景墙(b),放块有地方贴;没背景墙时原版也放不了悬空的块,那样谁都过不去
            var crossing = Raw(
                "##############################",
                "#bbbbbbbbbbbbbbbbbbbbbbbbbbbb#",
                "#bbbbbbbbbbbbbbbbbbbbbbbbbbbb#",
                "#bbbbbbbbbbbbbbbbbbbbbbbbbbbb#",
                "#bbbbbbbbbbbbbbbbbbbbbbbbbbbb#",
                "#bbbbbbbbbbbbbbbbbbbbbbbbbbbb#",
                "#bbbbbbbbbbbbbbbbbbbbbbbbbbbb#",
                "#bPbbbbbbbbbbbbbbbbbbbbbbbGbb#",
                "#####bbbbbbbbbbbbbbbbbbb######",
                "#####bbbbbbbbbbbbbbbbbbb######",
                "#####bbbbbbbbbbbbbbbbbbb######",
                "#####bbbbbbbbbbbbbbbbbbb######",
                "#####LLLLLLLLLLLLLLLLLLL######",
                "##############################");
            bool InShaftCols(TilePos t) => t.X >= 13 && t.X <= 15;
            bool PlacesInShaft(SearchResult r) => r.Path.Any(e => e.Edits.Any(ed => ed.Kind == EditKind.Place && InShaftCols(ed.Tile)));
            // 走游戏里那套完整规划(最后一轮不限施工方向):Go 默认只朝目标施工,同一行的目标不许放块跳
            SearchResult Cross() => RoutePlanner.Plan(crossing.view, pick, AnchorPose.OnGround(crossing.s.X, crossing.s.Y), new StandAt(crossing.g), Items(solid: 50)).Result;
            var bridged = Cross();
            T("竖井保护:不保护时桥铺过井口", bridged.Status == SearchStatus.Complete && PlacesInShaft(bridged), $"{bridged.Status} {Kinds(bridged)}");
            NoPlaceZones.Set(13, 15, 0);
            var guarded = Cross();
            NoPlaceZones.Clear();
            T("竖井保护:横穿竖井照样走得到", guarded.Status == SearchStatus.Complete, $"{guarded.Status} {Kinds(guarded)}");
            T("竖井保护:横穿竖井一块不放进井里", !PlacesInShaft(guarded), string.Join(" ", guarded.Path.SelectMany(e => e.Edits).Where(ed => ed.Kind == EditKind.Place).Select(ed => $"({ed.Tile.X},{ed.Tile.Y})")));
            // 箱子在刺坑底:坑底一排刺,站不住,挖掉一格才站得下
            var spikePit = Raw("##########", "#........#", "#........#", "#.P......#", "###....###", "###^^G^###", "##########");
            Arrive("刺坑底挖出站位", spikePit.view, spikePit.s, new StandAt(spikePit.g), Items(), null, pick);
        }

        static string[] Pit(int depth)
        {
            var rows = new List<string> { "#.P....#", "###....#" };
            for (int i = 0; i < depth - 2; i++) rows.Add("###....#");
            rows.Add("###.G..#");
            rows.Add("########");
            return rows.ToArray();
        }

        static void Falls()
        {
            var pit20 = Map(Pit(20));
            var r20 = Go(pit20.view, pit20.s, new StandAt(pit20.g), Items());
            T("20 格能落", r20.Status == SearchStatus.Complete && r20.Path.Any(e => e.Kind == EdgeKind.Fall), $"{r20.Status} {Kinds(r20)}");

            var pit21 = Map(Pit(21));
            var blocked = Go(pit21.view, pit21.s, new StandAt(pit21.g), Items());
            T("21 格不生成", blocked.Status == SearchStatus.Exhausted && blocked.IsProof, $"{blocked.Status} {Kinds(blocked)}");
            T("extraFall 不放宽", Go(pit21.view, pit21.s, new StandAt(pit21.g), Items(), new NavProfile { ExtraFallTiles = 10 }).Status == SearchStatus.Exhausted);
            var winged = Go(pit21.view, pit21.s, new StandAt(pit21.g), Items(), new NavProfile { WingTimeMax = 100 });
            T("有翅膀就算豁免(11-07 主播定)", winged.Status == SearchStatus.Complete, $"{winged.Status} {Kinds(winged)}");
            var immune = Go(pit21.view, pit21.s, new StandAt(pit21.g), Items(), new NavProfile { NoFallDmg = true });
            T("noFallDmg 豁免", immune.Status == SearchStatus.Complete && immune.Path.Any(e => e.Kind == EdgeKind.Fall), $"{immune.Status}");
        }

        static string[] Cliff(int high, char face = '#')
        {
            var rows = new List<string> { "#.............G.....#" };
            for (int i = 0; i < high; i++) rows.Add("#.........." + new string(face, 10));
            rows[rows.Count - 1] = "#.P......." + "." + new string(face, 10);
            rows.Add(new string('#', 21));
            return rows.ToArray();
        }

        static void Climbing()
        {
            var c30 = Map(Cliff(30));
            var c12 = Map(Cliff(12, 'U'));
            Arrive("30 格平台贴崖", c30.view, c30.s, new StandAt(c30.g), Items(plat: 40), EdgeKind.PlaceJump);
            Arrive("12 格只有土", c12.view, c12.s, new StandAt(c12.g), Items(solid: 30));

            var c14 = Map(Cliff(14, (char)85));
            var one = Go(c14.view, c14.s, new StandAt(c14.g), Items(solid: 1));
            T("材料不够到不了", one.Status != SearchStatus.Complete && Used(one, Scenario.SolidItem) <= 1, $"{one.Status}");

            var pick = Arrive("10 格只有镐", Map(Cliff(10)).view, Map(Cliff(10)).s, new StandAt(Map(Cliff(10)).g), Items(), EdgeKind.MineStairUp, new NavProfile { PickPower = 40 });
            T("挖台阶清的是整条通道", pick.Path.Where(e => e.Kind == EdgeKind.MineStairUp).All(e => e.TilesCleared >= 1), Kinds(pick));
            // 11-23 MasterTest (2529,1362):要挖的格被前一步连带挖掉(跨两格的物件)。已空的格当挖完,前置照样成立;
            // 支撑台阶那格(Require 实心)没了还是要判失败
            {
                var c10 = Map(Cliff(10));
                var stairEdge = pick.Path.FirstOrDefault(e => e.Kind == EdgeKind.MineStairUp && e.Edits.Any(d => d.Kind == EditKind.Clear));
                if (stairEdge == null) T("挖台阶边有清格", false, Kinds(pick));
                else
                {
                    var before = new GridOverlay(c10.view);
                    foreach (var prev in pick.Path.TakeWhile(e => e != stairEdge))
                        foreach (var d in prev.Edits) before = before.With(d.Tile.X, d.Tile.Y, d.Cell);
                    T("挖台阶边本来前置成立", stairEdge.PreconditionsHold(before, Items(), new NavProfile { PickPower = 40 }),
                        stairEdge.WhyNot(before, Items(), new NavProfile { PickPower = 40 }));
                    var dig = stairEdge.Edits.First(d => d.Kind == EditKind.Clear);
                    var gone = before.With(dig.Tile.X, dig.Tile.Y, default(NavCell));
                    T("要挖的格已经空了前置照样成立", stairEdge.PreconditionsHold(gone, Items(), new NavProfile { PickPower = 40 }),
                        stairEdge.WhyNot(gone, Items(), new NavProfile { PickPower = 40 }));
                    var lead = stairEdge.Require.First();
                    var noStep = before.With(lead.Tile.X, lead.Tile.Y, default(NavCell));
                    T("台阶那格没了前置不成立", !stairEdge.PreconditionsHold(noStep, Items(), new NavProfile { PickPower = 40 }), "台阶没了还放行");
                }
            }

            foreach (var mode in new[] { DominanceMode.ExactEdits, DominanceMode.IgnoreEdits })
            {
                var d = Go(c12.view, c12.s, new StandAt(c12.g), Items(plat: 30, solid: 30), dominance: mode);
                T("支配模式 " + mode, d.Status == SearchStatus.Complete, d.Status.ToString());
                Console.WriteLine($"  {mode}: exp={d.Expanded} gen={d.Generated} cost={d.Cost:0}");
            }
        }

        static void Ropes()
        {
            var rows = new List<string> { "#.........G...#" };
            for (int i = 0; i < 38; i++) rows.Add("#.r.##########".PadRight(15, '#'));
            rows.Add("#.r..##########");
            rows.Add("#.r..##########");
            rows.Add("#....##########");
            rows.Add("#.P..##########");
            rows.Add("###############");
            var rope = Map(rows.ToArray());
            var stock = Items(plat: 100, solid: 100);
            var r = Arrive("现成长绳优先", rope.view, rope.s, new StandAt(rope.g), stock, EdgeKind.RopeClimb);
            T("没动用材料", Used(r, Scenario.PlatformItem) + Used(r, Scenario.SolidItem) == 0, Kinds(r));

            var pit = Map(Pit(30));
            var enough = Arrive("铺绳下 30 格", pit.view, pit.s, new StandAt(pit.g), Items(rope: 40), EdgeKind.RopeDown);
            T("绳数是落差加一", Used(enough, Scenario.RopeItem) == 31, Used(enough, Scenario.RopeItem).ToString());
            var shortRope = Arrive("绳不够松手落", pit.view, pit.s, new StandAt(pit.g), Items(rope: 15), EdgeKind.RopeDown);
            T("松手落差不超 20", shortRope.Path.All(e => Harness.UnprotectedFall(e) <= 20));
            T("绳太少不下", Go(pit.view, pit.s, new StandAt(pit.g), Items(rope: 5)).Status != SearchStatus.Complete);

            var wallUp = new List<string> { "#.......G....#" };
            for (int i = 0; i < 14; i++) wallUp.Add("#.....########");
            wallUp.Add("#.P...########");
            wallUp.Add("##############");
            var up = Map(wallUp.ToArray());
            Arrive("铺绳上 15 格", up.view, up.s, new StandAt(up.g), Items(rope: 30), EdgeKind.RopeUp);
        }

        static void Placement()
        {
            var rules = new ProvisionalPlacementRules();
            var board = Raw("........", "...T....", "........", "....b...", "...bb...", "..#.....").view;
            var world = new GridOverlay(board);
            var far = new PxBox(3000, 3000, 20, 42);
            var near = new PxBox(16, 16, 20, 42);
            var p = new NavProfile();
            PlacementVerdict V(PlaceKind kind, int x, int y, PxBox stance, NavProfile profile) =>
                rules.Check(new PlacementQuery(kind, new TilePos(x, y), stance), world, profile);

            T("放:够不着", V(PlaceKind.Platform, 2, 4, far, p) == PlacementVerdict.NeedReposition);
            T("放:有锚", V(PlaceKind.Platform, 2, 4, near, p) == PlacementVerdict.Ready);
            T("放:悬空", V(PlaceKind.Platform, 6, 1, near, p) == PlacementVerdict.NeedSupport);
            T("放:本格和邻格都有墙", V(PlaceKind.SolidBlock, 4, 3, near, p) == PlacementVerdict.Ready);
            T("放:树无斧", V(PlaceKind.Platform, 3, 1, near, p) == PlacementVerdict.Forbidden);
            T("放:树有斧", V(PlaceKind.Platform, 3, 1, near, new NavProfile { AxePower = 40 }) == PlacementVerdict.NeedClear);
            T("放:已有支撑", V(PlaceKind.SolidBlock, 2, 5, near, p) == PlacementVerdict.AlreadySatisfied);

            // 头顶只有 3 行净空,垫不高,绕不过去,只能在这一格放
            var grass = Raw("#################", "#...............#", "#...............#", "#.P.........G...#", "####c.......#####", "####........#####", "####........#####", "####LLLLLLLL#####", "#################");
            var r = Go(grass.view, grass.s, new StandAt(grass.g), Items(plat: 20));
            T("草先清再放", r.Status == SearchStatus.Complete && r.Path.Any(e => e.TilesCleared > 0), $"{r.Status} {Kinds(r)}");

            var tree = Raw("#################", "#...............#", "#...............#", "#.P.........G...#", "####T.......#####", "####........#####", "####........#####", "####LLLLLLLL#####", "#################");
            T("树无斧不通", Go(tree.view, tree.s, new StandAt(tree.g), Items(plat: 20), towardOnly: false).Status == SearchStatus.Exhausted);
            var axe = Go(tree.view, tree.s, new StandAt(tree.g), Items(plat: 20), new NavProfile { AxePower = 40 });
            T("树有斧能过", axe.Status == SearchStatus.Complete && axe.Path.Any(e => e.TilesCleared > 0), $"{axe.Status} {Kinds(axe)}");
        }

        static void Goals()
        {
            var sky = Map("#...............#", "#.P.............#", "#################", "#################", "#......G........#", "#.....#####.....#", "#################");
            var near = Go(sky.view, sky.s, new NearestStand(new TilePos(7, sky.s.Y + 2), 6), Items());
            T("NearestStand 不穿岩石", near.ResolvedGoal == null || near.ResolvedGoal.Value.Y <= sky.s.Y, $"{near.ResolvedGoal}");

            var rock = Raw("?????", "#####", "#####", "#####", "#####");
            var inside = Go(rock.view, new TilePos(1, 0), new NearestStand(new TilePos(2, 2), 1), Items());
            T("半径内没落点", inside.Status == SearchStatus.Exhausted && inside.ResolvedGoal == null, $"{inside.Status}");

            var flat = Map("#.P..........G..#", "#################");
            var resolved = Go(flat.view, flat.s, new NearestStand(new TilePos(10, flat.s.Y - 1), 3), Items());
            T("NearestStand 解析", resolved.Status == SearchStatus.Complete && resolved.ResolvedGoal?.Y == flat.s.Y, $"{resolved.Status} {resolved.ResolvedGoal}");

            var reach = Go(flat.view, flat.s, new ReachTile(new TilePos(13, flat.s.Y + 1)), Items());
            T("ReachTile 够到就停", reach.Status == SearchStatus.Complete && reach.End.Tile.X < 12, $"{reach.Status} {reach.End.Tile.X}");
            var fringe = new TilePos(flat.s.X - 1, flat.s.Y);
            var shortReach = new NavProfile { TileRangeX = 1 };
            var chest = Go(flat.view, flat.s, new ReachTile(fringe, Interaction: true), Items(), shortReach);
            var item = Go(flat.view, flat.s, new ReachTile(fringe), Items(), shortReach);
            T("箱子目标按交互范围停在原位", chest.Status == SearchStatus.Complete && chest.Path.Count == 0);
            T("物品使用距离仍按物品范围", item.Status != SearchStatus.Complete || item.Path.Count > 0);

            var c10 = Map(Cliff(10));
            var mine = Go(c10.view, c10.s, new MineTile(new TilePos(12, c10.s.Y - 3)), Items(), new NavProfile { PickPower = 40 });
            T("MineTile", mine.Status == SearchStatus.Complete, $"{mine.Status}");
            var hard = Map("#U.......#", "#........#", "#........#", "#.P..G...#", "##########");
            var refused = Go(hard.view, hard.s, new MineTile(new TilePos(1, hard.s.Y - 3)), Items(), new NavProfile { PickPower = 40 });
            T("挖不动的目标", refused.Status != SearchStatus.Complete, $"{refused.Status}");
        }

        static void ResultSemantics()
        {
            var c30 = Map(Cliff(30));
            var tiny = Go(c30.view, c30.s, new StandAt(c30.g), Items(plat: 40), budget: 3);
            T("超预算只算 Partial", tiny.Status == SearchStatus.BudgetExceeded && tiny.IsPartial && !tiny.IsProof, $"{tiny.Status}");

            var hole = Raw("???????", "?.....?", "?.....?", "?.....?", "?.P...?", "?#####?", "???????");
            var open = Go(hole.view, hole.s, new StandAt(new TilePos(20, 4)), Items());
            T("碰到未知不算穷尽", open.Status == SearchStatus.MapIncomplete, $"{open.Status}");

            var flat = Map("#.P..........G..#", "#################");
            var cancel = new System.Threading.CancellationTokenSource();
            cancel.Cancel();
            var request = new SearchRequest
            {
                View = flat.view,
                Profile = new NavProfile(),
                Start = AnchorPose.OnGround(flat.s.X, flat.s.Y),
                Goal = new StandAt(flat.g),
                Stock = Items(),
                Policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(8, 12), DominanceMode.ExactEdits),
                Envelope = new NavEnvelope(-99, 99)
            };
            T("可取消", LabelSearch.Run(request, cancel.Token).Status == SearchStatus.Cancelled);

            var sliced = new LabelSearch(request);
            int slices = 1;
            while (!sliced.Advance(2)) slices++;
            var whole = LabelSearch.Run(request);
            T("分片结果相同", sliced.Result.Status == whole.Status && Math.Abs(sliced.Result.Cost - whole.Cost) < 0.01f && slices > 1, $"{slices}");
        }

        static void Envelopes()
        {
            var basin = Map("#.P..................G.#", "####..............######", "####..............######", "####..............######", "####..............######", "####..............######", "########################");
            var narrow = new NavEnvelope(-10, basin.s.Y + 2);
            var blocked = Go(basin.view, basin.s, new StandAt(basin.g), Items(), envelope: narrow);
            T("窄带内穷尽", blocked.Status == SearchStatus.Exhausted && blocked.Path.All(e => e.MaxY <= basin.s.Y + 2), $"{blocked.Status} {Kinds(blocked)}");
            var wide = Go(basin.view, basin.s, new StandAt(basin.g), Items(), envelope: new NavEnvelope(-10, basin.s.Y + 20));
            T("放宽后能到", wide.Status == SearchStatus.Complete && wide.Path.Any(e => e.MaxY > basin.s.Y + 2), $"{wide.Status} {Kinds(wide)}");

            var flat = Map("#.P..........G..#", "#################");
            T("起点在带外也走得动", Go(flat.view, flat.s, new StandAt(flat.g), Items(), envelope: new NavEnvelope(-50, -40)).Status == SearchStatus.Complete);

            var policy = new TaskEnvelopePolicy(8, 12);
            var first = policy.Create(new TilePos(0, 100), new TilePos(0, 100));
            T("边界绑定起终点", first.Top == 88 && first.Bottom == 108);
            T("超预算不放宽", !policy.TryWiden(first, SearchStatus.BudgetExceeded, out _));
            T("穷尽才放宽", policy.TryWiden(first, SearchStatus.Exhausted, out var wider) && wider.Bottom > first.Bottom);
            int widenings = 0;
            for (var band = first; policy.TryWiden(band, SearchStatus.Exhausted, out var next) && widenings < 50; band = next) widenings++;
            T("放宽一定会结束", widenings > 0 && widenings < 10, widenings.ToString());

            var cost = new PriceTableCost(PriceTableCost.High);
            var stock = Items(rope: 10);
            var context = new CostContext(stock, stock, 0);
            float apart = 0f, left = 10f;
            for (int i = 0; i < 3; i++)
            {
                var now = new CostContext(stock, Items(rope: 10 - i), 0);
                apart += cost.Score(new[] { new CostEvent(CostEventKind.ItemUse, 1, Scenario.RopeItem) }, now);
                left--;
            }
            float together = cost.Score(new[] { new CostEvent(CostEventKind.ItemUse, 3, Scenario.RopeItem) }, context);
            T("费用不受分组影响", Math.Abs(apart - together) < 0.01f, $"{apart} {together}");

            // maxDescentY 按起终点较低者算。路线低于它时必须测得出来,绳下到目标则是 0
            var dip = Scenario.Parse(DipScene, "dip");
            var run = Harness.Run(dip, new RunConfig(PriceTableCost.Mid, 20, 40));
            T("maxDescentY 测得出下探", run.Outcome == "arrived" && Harness.MaxDescent(dip, run) == 5,
                $"{run.Outcome} {Harness.MaxDescent(dip, run)}");
        }

        const string DipScene = "# start: 2 5\n# goal: 21 5\n# expect: arrived\n# maxDescent: 5\n---\n"
            + "########################\n#......................#\n#......................#\n#......................#\n#......................#\n"
            + "#.P..................G.#\n####..............######\n####..............######\n####..............######\n####..............######\n"
            + "####..............######\n########################\n";

        static void Loader()
        {
            const string good = "# name: t\n# start: 2 5\n# goal: 9 5\n# inventory: rope=1 plat=2 solid=3\n# profile: nofall=1 wings=1 fallcap=20 pick=40 axe=7\n# expect: arrived\n# maxDescent: 4\n---\n############\n#..........#\n#..........#\n#..........#\n#..........#\n#.P......G.#\n############\n";
            var s = Scenario.Parse(good, "x");
            T("加载字段", s.Name == "t" && s.Start == new TilePos(2, 5) && s.Goal == new TilePos(9, 5) && s.MaxDescent == 4);
            T("加载库存", s.Stock[Scenario.RopeItem] == 1 && s.Stock[Scenario.PlatformItem] == 2 && s.Stock[Scenario.SolidItem] == 3);
            T("加载能力", s.Profile.NoFallDmg && s.Profile.HasWings && s.Profile.PickPower == 40 && s.Profile.AxePower == 7);

            var chars = Scenario.Parse("# start: 1 3\n# goal: 3 3\n# expect: arrived\n# maxDescent: 0\n---\n#w~Tcr\n......\n......\n......\n", "chars").View;
            T("协议字符", chars[0, 0].Has(NavCellFlags.Solid) && chars[1, 0].Has(NavCellFlags.Water) && chars[2, 0].Has(NavCellFlags.PlatTop)
                && chars[3, 0].Has(NavCellFlags.Axe) && chars[4, 0].Has(NavCellFlags.Cut) && chars[5, 0].Has(NavCellFlags.Rope));

            T("拒绝未知字符", Throws<FormatException>(() => Scenario.Parse(good.Replace("#.P", "#zP"), "z")));   // x 现在是裂砖
            T("拒绝改 fallcap", Throws<FormatException>(() => Scenario.Parse(good.Replace("fallcap=20", "fallcap=30"), "x")));
            T("拒绝坐标不一致", Throws<FormatException>(() => Scenario.Parse(good.Replace("# start: 2 5", "# start: 3 5"), "x")));
            T("拒绝地图外坐标", Throws<FormatException>(() => Scenario.Parse(good.Replace("# start: 2 5\n", "# start: 99 99\n").Replace("#.P", "#.."), "x")));
            T("拒绝未知配置项", Throws<FormatException>(() => Scenario.Parse(good.Replace("nofall=1", "nofal=1"), "x")));
            T("拒绝缺分隔行", Throws<FormatException>(() => Scenario.Parse(good.Replace("---\n", ""), "x")));
            T("拒绝不等宽地图", Throws<FormatException>(() => Scenario.Parse(good.Replace("#.P......G.#", "#.P.....G.#"), "x")));

            var legs = Scenario.Parse(good.Replace("# expect:", "# group: ab\n# legs: 3 5; 8 5\n# expect:"), "x");
            T("legs 解析", legs.AllGoals.Count == 3 && legs.AllGoals[2] == new TilePos(8, 5) && !legs.IsBaseline, legs.AllGoals.Count.ToString());
            T("没有 legs 只有一段", s.AllGoals.Count == 1 && s.AllGoals[0] == s.Goal && s.IsBaseline);
            T("拒绝地图外的 legs", Throws<FormatException>(() => Scenario.Parse(good.Replace("# expect:", "# legs: 99 99\n# expect:"), "x")));
        }

        // 故意造出三种违规,确认审计器真的会判不合格
        static void Gates(List<Scenario> scenes)
        {
            var flat = scenes.First(s => s.Name == "flat-same-level");
            var start = AnchorPose.OnGround(flat.Start.X, flat.Start.Y);

            var fake = Harness.Audit(flat, new RunResult { Outcome = "arrived" });
            T("门槛:没到却报 arrived", fake.Any(v => v.Gate == Harness.FalseArrived));

            var fall = FakeEdge(EdgeKind.Fall, start, AnchorPose.OnGround(flat.Start.X, flat.Start.Y + 21));
            T("门槛:21 格下落", Harness.Audit(flat, new RunResult { Outcome = "partial", Path = new[] { fall } }).Any(v => v.Gate == Harness.UnsafeFall));
            var immune = Scenario.Parse(FlatText, "immune");
            var ok = FakeEdge(EdgeKind.Fall, AnchorPose.OnGround(immune.Start.X, immune.Start.Y), AnchorPose.OnGround(immune.Start.X, immune.Start.Y + 21));
            T("门槛:免疫不算违规", !Harness.Audit(immune, new RunResult { Outcome = "partial", Path = new[] { ok } }).Any(v => v.Gate == Harness.UnsafeFall));

            var greedy = FakeEdge(EdgeKind.Walk, start, start, consumption: Items(rope: 5));
            T("门槛:库存透支", Harness.Audit(flat, new RunResult { Outcome = "partial", Path = new[] { greedy } }).Any(v => v.Gate == Harness.Overdraft));

            var hidden = FakeEdge(EdgeKind.Bridge, start, start,
                edits: new[] { new TileEdit(new TilePos(3, 3), new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied)) });
            T("门槛:偷放不记账", Harness.Audit(flat, new RunResult { Outcome = "partial", Path = new[] { hidden } }).Any(v => v.Gate == Harness.Overdraft));

            var tables = new[] { PriceTableCost.Low, PriceTableCost.High, PriceTableCost.Mid };
            var bands = new[] { (8, 12), (12, 24), (20, 40) };
            foreach (var table in tables)
            {
                foreach (var (down, up) in bands)
                {
                    var config = new RunConfig(table, down, up);
                    foreach (var scene in scenes)
                    {
                        var result = Harness.RunScene(scene, config);
                        T($"硬门槛 {config.Name} {scene.Name}", result.Violations.Count == 0,
                            string.Join("; ", result.Violations.Select(v => v.Gate + " " + v.Detail)));
                    }
                }
            }
        }

        const string FlatText = "# start: 2 5\n# goal: 9 5\n# profile: nofall=1\n# expect: arrived\n# maxDescent: 0\n---\n############\n#..........#\n#..........#\n#..........#\n#..........#\n#..........#\n############\n";

        static NavEdge FakeEdge(EdgeKind kind, AnchorPose from, AnchorPose to, ResourceVector consumption = null, TileEdit[] edits = null) => new()
        {
            Kind = kind,
            From = from,
            To = to,
            Consumption = consumption ?? ResourceVector.Empty,
            Events = Array.Empty<CostEvent>(),
            Edits = edits ?? Array.Empty<TileEdit>(),
            FeetRows = new[] { from.Tile.Y, to.Tile.Y },
            MinY = Math.Min(from.Tile.Y, to.Tile.Y),
            MaxY = Math.Max(from.Tile.Y, to.Tile.Y),
            Require = Array.Empty<CellExpect>(),
            Post = new Postcondition(to, Array.Empty<CellExpect>()),
            BodyCols = 2,
            BodyRows = 3
        };

        // 协议的 13 个基线场景,用默认配置逐个核对预期结果。区分场景允许配置之间结果不同,只查硬门槛
        static void Protocol(List<Scenario> scenes)
        {
            var baseline = scenes.Where(s => s.IsBaseline).ToList();
            T("基线场景数量", baseline.Count == 13, baseline.Count.ToString());
            var config = new RunConfig(PriceTableCost.Mid, 12, 24);
            foreach (var scene in baseline)
            {
                var result = Harness.RunScene(scene, config);
                var run = result.Run;
                T("场景 " + scene.Name, Harness.Passed(scene, run, result.Violations), Harness.JsonLine(scene, config, result));
                Console.WriteLine($"  {scene.Name,-26} {run.Outcome,-11} ticks={run.Path.Sum(e => e.Ticks),-5} exp={run.Expanded,-6} {run.PlanMs,7:0.0}ms {run.FailReason}");
            }
        }

        // 最小物理,每帧顺序和 Perception/PhysicsSimulator.Step 一致:横向、跳跃、重力、移动。
        // 绳照 tModLoader.dll 里 Player.Update 和 FindPulley 的 IL 写的。
        // 只有方块、平台和绳,没有斜坡和液体。它验证的是执行器和模型彼此一致,不能代替进游戏
        sealed class FakeBody : IExecWorld
        {
            // 和 JumpTable 一样按人身上的 runSlowdown,空中减半
            float Slowdown => _p.RunSlowdown > 0f ? _p.RunSlowdown : 0.2f;
            const int RopeUseTicks = 15;

            GridOverlay _world;
            readonly NavProfile _p;
            int _jump, _ropeCount, _side, _useCooldown;
            float _pace = 1f, _gravity = 0.4f;
            bool _release = true;

            public float X, Y, Vx, Vy;
            public bool OnRope;
            public int RopesPlaced, BlocksPlaced, TilesMined;
            public int LeftInputs,RightInputs;
            public float PeakSpeed;
            TilePos? _digging;
            int _digTicks;

            public FakeBody(in GridOverlay world, NavProfile profile, TilePos feet)
            {
                _world = world;
                _p = profile;
                X = feet.X * 16 + (profile.BodyCols * 16 - profile.WidthPx) / 2f;
                Y = (feet.Y + 1) * 16 - profile.HeightPx + JumpTable.DropAt(world, feet.X, feet.Y, profile.BodyCols);
            }

            int RopeCol => (int)(X + _p.WidthPx / 2) / 16;
            int GrabRow => (int)(Y - 8f) / 16;

            // 陷在半砖里时和适配层一样算到上一行
            int FeetRow
            {
                get
                {
                    int row = (int)MathF.Floor((Y + _p.HeightPx - 1f) / 16f);
                    var cols = TileRect.Covering(new PxBox(X, Y, _p.WidthPx, _p.HeightPx));
                    for (int col = cols.MinX; col <= cols.MaxX; col++)
                        if (_world[col, row].IsSupport && _world[col, row].Shape != TileShape.Full) return row - 1;
                    return row;
                }
            }

            public BodyState State => new(X, Y + _p.HeightPx, Vx, Vy, Vy == 0f && !OnRope, _release,
                OnRope ? GrabRow + _p.BodyRows : FeetRow, OnRope);

            public NavCell CellAt(int x, int y) => _world[x, y];

            bool HasRope(int x, int y) => _world[x, y].Has(NavCellFlags.Rope);

            // 拿着绳对着绳点,原版顺着绳往下找第一个空格。否则放在这格本身,四邻要有东西挂着,方块不能压着身体
            void Use(TilePos aim, int item)
            {
                if (--_useCooldown > 0) return;
                _useCooldown = RopeUseTicks;

                var materials = new NavMaterials();
                bool rope = item == materials.RopeItem;
                int y = aim.Y;
                if (rope)
                    while (HasRope(aim.X, y)) y++;
                var cell = _world[aim.X, y];
                bool anchored = HasRope(aim.X, y - 1) || HasRope(aim.X, y + 1) || Holds(aim.X - 1, y) || Holds(aim.X + 1, y)
                    || Holds(aim.X, y - 1) || Holds(aim.X, y + 1)
                    || (cell.Has(NavCellFlags.Wall) && new[] { (aim.X - 1, y), (aim.X + 1, y), (aim.X, y - 1), (aim.X, y + 1) }
                        .Any(p => _world[p.Item1, p.Item2].Has(NavCellFlags.Wall)));
                if (cell.Has(NavCellFlags.Solid | NavCellFlags.PlatTop | NavCellFlags.Unknown) || !anchored) return;
                if (!rope && Overlaps(aim.X, y)) return;

                var placed = rope ? NavCellFlags.Rope : item == materials.PlatformItem ? NavCellFlags.PlatTop : NavCellFlags.Solid;
                _world = _world.With(aim.X, y, new NavCell(placed | NavCellFlags.Occupied, 5));
                if (rope) RopesPlaced++;
                else BlocksPlaced++;
            }

            bool Overlaps(int x, int y) =>
                X < (x + 1) * 16 && X + _p.WidthPx > x * 16 && Y < (y + 1) * 16 && Y + _p.HeightPx > y * 16;

            // 挖一格要挥够它的耗时,换格重新算
            void Dig(TilePos tile)
            {
                var cell = _world[tile.X, tile.Y];
                if (!cell.Has(NavCellFlags.Occupied | NavCellFlags.Solid)) return;
                if (_digging != tile)
                {
                    _digging = tile;
                    _digTicks = 0;
                }
                if (++_digTicks < cell.MineTicks) return;

                const NavCellFlags kept = NavCellFlags.Wall | NavCellFlags.Water | NavCellFlags.Lava | NavCellFlags.Honey;
                _world = _world.With(tile.X, tile.Y, new NavCell(cell.Flags & kept, 0, cell.LiquidAmount));
                TilesMined++;
            }

            bool Holds(int x, int y) => _world[x, y].Has(NavCellFlags.Solid | NavCellFlags.PlatTop);

            bool FindPulley(in ExecKeys keys)
            {
                if ((!keys.Up && !keys.Down) || !HasRope(RopeCol, GrabRow)) return false;

                int col = RopeCol;
                float center = col * 16 + 8 - _p.WidthPx / 2;
                float y = HasRope(col, GrabRow - 1) || HasRope(col, GrabRow + 1) ? Y : GrabRow * 16 + 22;
                int nearest = 1;
                float best = MathF.Abs(X - (center + 6));
                if (MathF.Abs(X - center) < best) { nearest = 0; best = MathF.Abs(X - center); }
                if (MathF.Abs(X - (center - 6)) < best) nearest = -1;

                foreach (int side in new[] { nearest, 1, -1 })
                {
                    if (Blocked(center + side * 6, Y)) continue;
                    OnRope = true;
                    _side = side;
                    X = center + side * 6;
                    Y = y;
                    Vx = 0f;
                    return true;
                }
                return false;
            }

            // 往上下探一段身体,被挡就换到绳的另一侧
            void ShiftSide(float probe)
            {
                float center = RopeCol * 16 + 8 - _p.WidthPx / 2;
                bool Clear(float x) => !Blocked(x, probe < 0f ? Y + probe : Y) && !Blocked(x, Y + probe);
                if (Clear(X)) return;
                if (Clear(center + 6)) { _side = 1; X = center + 6; }
                else if (Clear(center - 6)) { _side = -1; X = center - 6; }
            }

            void Climb(in ExecKeys keys)
            {
                int col = RopeCol;
                bool canRise = HasRope(col, (int)(Y - 16f) / 16);
                bool linked = HasRope(col, GrabRow - 1) || HasRope(col, GrabRow + 1);
                if (!canRise && Vy < 0f) Vy = 0f;

                if (!linked)
                {
                    if (keys.Down) { _ropeCount = 10; OnRope = false; Vy = 1f; }
                    else { Vy = 0f; Y = (int)(Y - 16f) / 16 * 16 + 22; }
                }
                else if (keys.Up && canRise)
                {
                    ShiftSide(-MathF.Abs(Vy) - 2f);
                    if (Vy > 0f) Vy *= 0.7f;
                    Vy -= Vy > -3f ? 0.2f : 0.02f;
                    Vy = MathF.Max(Vy, -8f);
                }
                else if (keys.Down)
                {
                    ShiftSide(MathF.Abs(Vy) + 2f);
                    if (Vy < 0f) Vy *= 0.7f;
                    Vy += Vy < 3f ? 0.2f : 0.1f;
                    Vy = MathF.Min(Vy, _p.MaxFallSpeed);
                }
                else
                {
                    Vy *= 0.7f;
                    if (Vy > -0.1f && Vy < 0.1f) Vy = 0f;
                }

                if (Blocked(X, Y + Vy)) Vy = 0f;
                Y += Vy;
            }

            public void Step(in ExecKeys keys)
            {
                if (keys.Place is { } aim) Use(aim, keys.PlaceItem);
                if (keys.Mine is { } dig) Dig(dig);
                if (_ropeCount > 0) _ropeCount--;
                if (!OnRope && !keys.Jump && _ropeCount == 0) FindPulley(keys);

                if (OnRope)
                {
                    if (!HasRope(RopeCol, GrabRow))
                    {
                        OnRope = false;
                        Vy -= _p.Gravity;
                    }
                    if (keys.Jump)
                    {
                        OnRope = false;
                        _jump = _p.JumpHeightTicks;
                        Vy = -_p.JumpSpeed;
                    }
                    if (OnRope)
                    {
                        Climb(keys);
                        _release = !keys.Jump;
                        return;
                    }
                }

                // 数字核对过 Player.Update 和 WaterCollision
                bool wet = _world.AnyIn(new PxBox(X, Y, _p.WidthPx, _p.HeightPx), NavCellFlags.Water | NavCellFlags.Wade);
                _pace = wet && !_p.WaterFullMove ? 0.5f : 1f;   // ignoreWater(猪鲨翅膀等)不减半
                _gravity = wet ? 0.2f : _p.Gravity;
                float maxFall = wet ? 5f : _p.MaxFallSpeed, jumpSpeed = wet ? 6.01f : _p.JumpSpeed;
                int jumpTicks = wet ? 30 : _p.JumpHeightTicks;

                if(keys.Left)LeftInputs++;
                if(keys.Right)RightInputs++;
                if (keys.Right && Vx < _p.MaxRunSpeed)
                {
                    if (Vx < -Slowdown) Vx += Slowdown;
                    Vx += _p.RunAcceleration;
                }
                else if(keys.Right&&Vx<_p.GroundSpeed)
                {
                    if(Vy==0)Vx+=_p.RunAcceleration*0.2f;   // 原版 accRunSpeed 分支 0.2 倍(11-23 源码核对;以前写的 0.1)
                }
                else if (keys.Left && Vx > -_p.MaxRunSpeed)
                {
                    if (Vx > Slowdown) Vx -= Slowdown;
                    Vx -= _p.RunAcceleration;
                }
                else if(keys.Left&&Vx>-_p.GroundSpeed)
                {
                    if(Vy==0)Vx-=_p.RunAcceleration*0.2f;
                }
                else
                {
                    float slow = Vy == 0f ? Slowdown : Slowdown / 2f;
                    Vx = MathF.Abs(Vx) <= slow ? 0f : Vx - MathF.Sign(Vx) * slow;
                }
                PeakSpeed=MathF.Max(PeakSpeed,MathF.Abs(Vx));

                if (keys.Jump)
                {
                    if (_jump > 0)
                    {
                        if (Vy == 0f) _jump = 0;
                        else { Vy = -jumpSpeed; _jump--; }
                    }
                    else if (Vy == 0f && _release)
                    {
                        Vy = -jumpSpeed;
                        _jump = jumpTicks - 1;
                    }
                    _release = false;
                }
                else
                {
                    _jump = 0;
                    _release = true;
                }

                Vy = MathF.Min(Vy + _gravity, maxFall);
                MoveX(keys.Down);
                MoveY(keys.Down);
            }

            bool Blocked(float x, float y)
            {
                var box = TileRect.Covering(new PxBox(x, y, _p.WidthPx, _p.HeightPx));
                for (int row = box.MinY; row <= box.MaxY; row++)
                    for (int col = box.MinX; col <= box.MaxX; col++)
                    {
                        var cell = _world[col, row];
                        if (cell.Has(NavCellFlags.Solid | NavCellFlags.Door | NavCellFlags.Unknown)
                            && y + _p.HeightPx > Top(cell, row)) return true;
                    }
                return false;
            }

            static float Top(in NavCell cell, int row) =>
                row * 16f + (cell.Shape == TileShape.Full ? 0f : JumpTable.HalfDropPx);

            void MoveX(bool down)
            {
                float next = X + Vx * _pace;
                if (!Blocked(next, Y)) { X = next; return; }

                // 贴墙迈上一格,门槛同原版:下落或着地、没按 Down
                float lifted = MathF.Floor((Y + _p.HeightPx - 1f) / 16f) * 16f - _p.HeightPx;
                if (Vy >= _gravity && !down && !Blocked(X, lifted) && !Blocked(next, lifted))
                {
                    Y = lifted;
                    X = next;
                    return;
                }
                Vx = 0f;
            }

            void MoveY(bool down)
            {
                float step = Vy * _pace;
                float bottom = Y + _p.HeightPx, next = bottom + step;
                if (Vy < 0f)
                {
                    if (Blocked(X, Y + step)) { Vy = 0f; _jump = 0; return; }
                    Y += step;
                    return;
                }

                var cols = TileRect.Covering(new PxBox(X, Y, _p.WidthPx, _p.HeightPx));
                for (int row = (int)MathF.Ceiling(bottom / 16f) - 1; row * 16f < next; row++)
                {
                    for (int col = cols.MinX; col <= cols.MaxX; col++)
                    {
                        var cell = _world[col, row];
                        if (!cell.Has(NavCellFlags.Solid | NavCellFlags.Door | NavCellFlags.Unknown)
                            && (down || !cell.Has(NavCellFlags.PlatTop))) continue;
                        float top = Top(cell, row);
                        if (top < bottom || top >= next) continue;
                        Y = top - _p.HeightPx;
                        Vy = 0f;
                        return;
                    }
                }
                Y += step;
            }
        }

        // 按路线逐边执行,出错时返回现场,成功返回 null
        static readonly bool _driveTrace = Environment.GetEnvironmentVariable("DRIVE_TRACE") == "1";
        static string Drive(FakeBody body, IReadOnlyList<NavEdge> path, NavProfile profile)
        {
            for (int i = 0; i < path.Count; i++)
            {
                var edge = path[i];
                var step = new EdgeStep(edge, i + 1 < path.Count ? path[i + 1] : null, body.State, profile, body,EdgeExecs.RunEnd(path,i), 1, EdgeExecs.CarryAfter(path, i));
                while (true)
                {
                    var keys = default(ExecKeys);
                    var status = step.Tick(body.State, ref keys);
                    if (_driveTrace && edge.Kind == EdgeKind.RopeUp) Console.WriteLine($"  [drive] x={body.X:0.0} y={body.Y:0.0} row={body.State.FeetRow} rope={body.OnRope} mine={keys.Mine} place={keys.Place} up={keys.Up} jump={keys.Jump} L={keys.Left} R={keys.Right}");
                    if (status == ExecStatus.Done) break;
                    if (status != ExecStatus.Running)
                        return $"边{i + 1}/{path.Count} {edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) {status} {step.Why} 人 x={body.X:0.0} row={body.State.FeetRow} v=({body.Vx:0.00},{body.Vy:0.00})";
                    body.Step(keys);
                }
            }
            return null;
        }

        // 上层隧道经 2 格宽的竖井通下层隧道,下层隧道接一个大洞,人站在洞底。地下全是背景墙,土石混杂
        static (GridView View, AnchorPose Start) CaveMine()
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
            return (new GridView(0, 0, width, height, cells), AnchorPose.OnGround(65, 50));
        }

        static (GridView view, TilePos s, TilePos g) Pool() => Raw(
            "####################",
            "#..................#",
            "#..................#",
            "#..................#",
            "#..................#",
            "#..P...............#",
            "#######wwwwww#######",
            "#######wwwwww#######",
            "#######wwwwww#######",
            "#######wwwwww#######",
            "####################");

        // 实测 (3284,566):生命水晶泡在水里,靠近它的短路全部 budget,因为身体碰到一格水就算不能走
        // 1103 地牢 (5983,740) 往左上跳上 (5980,736) 那一格宽的台子,实机连掉 5 次,一次都没挨打。
        // 地图照 /map_rect 抄的(x0=5974,y0=726),四周加了一圈墙,所以坐标都 +1
        static readonly string[] DungeonLedgeMap =
        {
            "########################",
            "#......#################",
            "#.........###.....###..#",
            "#..........##.....###..#",
            "#.................###..#",
            "#.................##...#",
            "#..................#...#",
            "#..................#...#",
            "#..###.................#",
            "#..####................#",
            "#.~####G...............#",
            "#..##..#..........######",
            "#..#.................###",
            "#.....................##",
            "#......................#",
            "#.........P............#",
            "#..........###.........#",
            "#.........#####........#",
            "#.......########.......#",
            "#.....############.....#",
            "########################",
        };

        static void DungeonLedge()
        {
            // 实机的形状:跳之前站的那格 (5984,741) 是半砖,旁边 (5983,742) 是斜坡。字符地图画不出来,这里补上
            var raw = Raw(DungeonLedgeMap);
            var view = Reshape(raw.view, (11, 16, TileShape.HalfBlock), (10, 17, TileShape.SlopeDownRight));
            var world = new GridOverlay(view);
            var start = AnchorPose.OnGround(raw.s.X, raw.s.Y);
            // 实机这个人(赫耳墨斯之靴 + 暗影套)规划时日志打出来的数。runSlowdown 0.35,空中每帧减 0.175
            var profile = new NavProfile { MaxRunSpeed = 4.83f, SprintSpeed = 6.9f, RunAcceleration = 0.196f, RunSlowdown = 0.35f };
            var plan = RoutePlanner.Plan(view, profile, start, new StandAt(raw.g), ResourceVector.Empty);
            string shape = string.Join(" ", plan.Result.Path.Select(e => $"{e.Kind}({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y})"));
            T("一格宽的台子规划得上去", plan.Ready, $"{plan.Result.Status} {shape}");
            if (!plan.Ready) return;
            // 以前模型按空中减速 0.1 算松手时机,实际 0.175,横向差 10px 掉下去
            string driven = Drive(new FakeBody(world, profile, raw.s), plan.Result.Path, profile);
            T("按实测减速也跳得上去", driven == null, $"{driven} | {shape}");
        }

        // 改几格的形状(半砖、斜坡),其余照抄
        static GridView Reshape(GridView v, params (int X, int Y, TileShape Shape)[] cells)
        {
            var copy = new NavCell[v.Width * v.Height];
            for (int y = 0; y < v.Height; y++)
                for (int x = 0; x < v.Width; x++)
                    copy[y * v.Width + x] = v[v.OriginX + x, v.OriginY + y];
            foreach (var (x, y, shape) in cells)
            {
                int i = (y - v.OriginY) * v.Width + x - v.OriginX;
                copy[i] = copy[i] with { Shape = shape };
            }
            return new GridView(v.OriginX, v.OriginY, v.Width, v.Height, copy);
        }

        // 1103 出门往东连跳:贪心那一轮出来的路在平地上一路跳,换成走路;中间真有坑才留着跳
        static void SmoothJumps()
        {
            var profile = new NavProfile();
            var policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(12, 24), DominanceMode.ExactEdits);
            SearchResult Greedy(NavEdge jump) => new() { Status = SearchStatus.BudgetExceeded, Path = new[] { jump }, End = jump.To };
            NavEdge LongJump(GridView view, TilePos s, int minX) =>
                Generated(WideContext(profile), AnchorPose.OnGround(s.X, s.Y), new GridOverlay(view), ResourceVector.Empty)
                    .Where(e => e.Kind == EdgeKind.Jump && e.To.Kind == PoseKind.Ground && e.To.Tile.Y == s.Y && e.To.Tile.X >= minX)
                    .OrderBy(e => e.To.Tile.X).FirstOrDefault();

            var flat = Raw("##############################", "#............................#", "#............................#",
                "#............................#", "#............................#", "#............................#",
                "#..P.........................#", "##############################");
            var hop = LongJump(flat.view, flat.s, flat.s.X + 5);
            T("平地上有长跳可换", hop != null);
            if (hop != null)
            {
                var walked = RoutePlanner.SmoothJumps(flat.view, profile, Greedy(hop), policy, null, -1);
                T("平地长跳换成走路", walked.Path.All(e => e.Kind == EdgeKind.Walk), string.Join(",", walked.Path.Select(e => e.Kind)));
                T("换完落点不变", walked.Path.Count > 0 && walked.Path[^1].To == hop.To && walked.Path[0].From == hop.From);
                T("换完更快", walked.Path.Sum(e => e.Ticks) < hop.Ticks, $"{walked.Path.Sum(e => e.Ticks)} vs {hop.Ticks}");
            }

            var pitRows = new List<string> { "##############################", "#............................#", "#............................#",
                "#............................#", "#............................#", "#............................#",
                "#..P.........................#" };
            for (int i = 0; i < 12; i++) pitRows.Add("######...#####################");
            pitRows.Add("##############################");
            var pit = Raw(pitRows.ToArray());
            var over = LongJump(pit.view, pit.s, 9);
            T("深坑上有跳", over != null, string.Join(" ", Generated(WideContext(profile), AnchorPose.OnGround(pit.s.X, pit.s.Y), new GridOverlay(pit.view), ResourceVector.Empty)
                .Select(e => $"{e.Kind}->({e.To.Tile.X},{e.To.Tile.Y})")));
            if (over != null)
            {
                var kept = RoutePlanner.SmoothJumps(pit.view, profile, Greedy(over), policy, null, -1);
                // 可以换成走到坑边再跳,但不能掉进坑里,终点不变
                T("深坑照跳", kept.Path.Any(e => e.Kind == EdgeKind.Jump) && kept.Path.All(e => e.To.Tile.Y <= pit.s.Y)
                    && kept.Path[^1].To == over.To, string.Join(",", kept.Path.Select(e => $"{e.Kind}->({e.To.Tile.X},{e.To.Tile.Y})")));
            }
        }

        // 【带速起跳】(11-23,JumpPrim.Carry)。靴子/疾旋鼬冲刺速度跑着过起跳点直接跳,空中按着方向横速不衰减(原版没翅膀时
        // accRunSpeed 分支空中什么都不做),执行层不再把横速压在跑速
        static string[] CarryMap(int width, int floorRow, int startX, int goalX, Func<int, int, char> at)
        {
            var rows = new List<string> { new string('#', width) };
            for (int y = 1; y < floorRow + 14; y++)
            {
                var c = new char[width];
                for (int x = 0; x < width; x++)
                    c[x] = x == 0 || x == width - 1 || y == floorRow + 13 ? '#'
                        : y == floorRow - 1 && x == startX ? 'P' : y == floorRow - 1 && x == goalX ? 'G' : at(x, y);
                rows.Add(new string(c));
            }
            return rows.ToArray();
        }

        // 照 Drive 走一遍,数总帧数,收每条跳的落地误差(JumpExec 的 Note)
        static string LastBadLand = "";
        static string DriveCount(FakeBody body, IReadOnlyList<NavEdge> path, NavProfile profile, List<float> landErr, out int ticks)
        {
            ticks = 0;
            for (int i = 0; i < path.Count; i++)
            {
                var edge = path[i];
                var step = new EdgeStep(edge, i + 1 < path.Count ? path[i + 1] : null, body.State, profile, body, EdgeExecs.RunEnd(path, i), 1, EdgeExecs.CarryAfter(path, i));
                while (true)
                {
                    var keys = default(ExecKeys);
                    var status = step.Tick(body.State, ref keys);
                    if (status == ExecStatus.Done) break;
                    if (status != ExecStatus.Running)
                        return $"边{i + 1}/{path.Count} {edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) {status} {step.Why} 人 x={body.X:0.0} row={body.State.FeetRow} v=({body.Vx:0.00},{body.Vy:0.00})";
                    body.Step(keys);
                    if (++ticks > 20000) return "超过 20000 帧";
                }
                if (edge.Kind == EdgeKind.Jump && System.Text.RegularExpressions.Regex.Match(step.Why ?? "", @"落地误差 (-?[0-9.]+)px") is { Success: true } m)
                { landErr.Add(float.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)); if (MathF.Abs(landErr[^1]) > 8f) LastBadLand = $"边{i + 1} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) {step.Why}"; }
            }
            return null;
        }

        static void CarryJump()
        {
            var boots = new NavProfile { SprintSpeed = 6f };
            // 疾旋鼬(Port145 坐骑,docs/CHILLET_EGG_1123.md 实测):跑速 3、冲刺 6.5、加速 0.32、身高 46
            var chillet = new NavProfile { SprintSpeed = 6.5f, RunAcceleration = 0.32f, HeightPx = 46 };

            // 物理:带速表四档、空中按着方向横速不变、带速表比普通表跳得远
            var table = JumpTable.For(boots);
            T("靴子有四档带速表(最高档=冲刺−减速−余量)", table.CarryTables.Count == 4 && MathF.Abs(table.CarryTables[^1].CarrySpeed - (6f - 0.2f - JumpTable.CarryPlanSlack)) < 1e-3f,
                string.Join(",", table.CarryTables.Select(t => t.CarrySpeed.ToString("0.00"))));
            T("没冲刺速度不建带速表", JumpTable.For(new NavProfile()).CarryTables.Count == 0);
            T("挑档:不超过到点速度的最高一档", table.CarryFor(5.5f)?.CarrySpeed is float c5 && c5 <= 5.5f && c5 > 4.5f && table.CarryFor(2.9f) == null);
            int Far(JumpTable t) => t.Keys.Where(k => k.Dy == 0 && k.Dx > 0).Select(k => k.Dx).DefaultIfEmpty(0).Max();
            int farNormal = Far(table), farCarry = Far(table.CarryFor(6f));
            T("满速带速跳比普通跳远 4 格以上", farCarry >= farNormal + 4, $"带速 {farCarry} 普通 {farNormal}");
            var longPrim = table.CarryFor(6f).Get(farCarry, 0).FirstOrDefault();
            if (longPrim != null)
            {
                var rep = JumpTable.ReplayFor(boots, longPrim, longPrim.Ticks);
                int air = rep.TakeWhile(s => s.Bottom < 0f || s.Vy < 0f).Count();
                T("空中按着方向横速保持起跳速度", rep.Take(Math.Min(air, longPrim.SteerTicks)).All(s => MathF.Abs(s.Vx - longPrim.StartSpeed) < 0.01f),
                    string.Join(",", rep.Take(12).Select(s => s.Vx.ToString("0.00"))));
            }
            T("助跑 4 格过了跑速接着加", JumpTable.RunSpeedAfter(chillet, 0f, 64f) > 3.5f && JumpTable.RunSpeedAfter(boots, 0f, 64f) < 3.2f,
                $"疾旋鼬 {JumpTable.RunSpeedAfter(chillet, 0f, 64f):0.00} 靴 {JumpTable.RunSpeedAfter(boots, 0f, 64f):0.00}");

            // 跨坑:30 格助跑道,中间 11 格宽 12 格深的坑。不能挖不能搭,普通跳(跑速 3)过不去,只有带着冲刺速度起跳
            foreach (var (name, prof) in new[] { ("靴子", boots), ("疾旋鼬", chillet) })
            {
                var pit = Raw(CarryMap(80, 10, 3, 72, (x, y) => y < 10 || y >= 10 && x >= 40 && x < 51 && y < 22 ? '.' : '#'));
                var plan = RoutePlanner.Plan(pit.view, prof, AnchorPose.OnGround(pit.s.X, pit.s.Y), new StandAt(pit.g), ResourceVector.Empty);
                string shape = string.Join(" ", plan.Result.Path.Where(e => e.Kind != EdgeKind.Walk).Select(e => $"{e.Kind}({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y}){(e.Jump?.Carry == true ? $"带速{e.Jump.StartSpeed:0.0}" : "")}"));
                T($"{name}跨坑规划得出", plan.Ready, $"{plan.Result.Status} {shape}");
                if (!plan.Ready) continue;
                T($"{name}跨坑用的是带速起跳", plan.Result.Path.Any(e => e.Jump?.Carry == true), shape);
                var errs = new List<float>();
                string driven = DriveCount(new FakeBody(new GridOverlay(pit.view), prof, pit.s), plan.Result.Path, prof, errs, out int t);
                Console.WriteLine($"  [带速起跳] {name}跨坑 {t} 帧 {shape} 落地误差 {string.Join(",", errs.Select(e => e.ToString("0.0")))}");
                T($"{name}跨坑跑得过去", driven == null, $"{driven} | {shape}");
                T($"{name}跨坑落地误差 8px 内", errs.Count > 0 && errs.All(e => MathF.Abs(e) <= 8f), string.Join(",", errs.Select(e => e.ToString("0.0"))) + " | " + LastBadLand);
                LabelSearch.CarryJumps = false;
                try
                {
                    var off = RoutePlanner.Plan(pit.view, prof, AnchorPose.OnGround(pit.s.X, pit.s.Y), new StandAt(pit.g), ResourceVector.Empty);
                    if (prof == boots) T($"{name}关掉带速起跳就过不去", !off.Ready || off.Result.Path.All(e => e.To.Tile.Y <= pit.s.Y) == false, off.Result.Status.ToString());
                }
                finally { LabelSearch.CarryJumps = true; }
            }

            // 平地远跳:120 格平地,每隔 12 格一道 3 格高的矮墙(要跳)。带速起跳跑着过墙,比每道墙前停下对位快,落点照样准
            foreach (var (name, prof) in new[] { ("靴子", boots), ("疾旋鼬", chillet) })
            {
                var hurdles = Raw(CarryMap(130, 10, 3, 122, (x, y) => y < 10 && !(y >= 7 && x >= 20 && x <= 110 && (x - 20) % 12 == 0) ? '.' : '#'));
                int Run(bool carry, List<float> errs, out string why, out int carryEdges)
                {
                    LabelSearch.CarryJumps = carry;
                    try
                    {
                        var plan = RoutePlanner.Plan(hurdles.view, prof, AnchorPose.OnGround(hurdles.s.X, hurdles.s.Y), new StandAt(hurdles.g), ResourceVector.Empty);
                        carryEdges = plan.Result.Path.Count(e => e.Jump?.Carry == true);
                        if (!plan.Ready) { why = plan.Result.Status.ToString(); return -1; }
                        why = DriveCount(new FakeBody(new GridOverlay(hurdles.view), prof, hurdles.s), plan.Result.Path, prof, errs, out int t);
                        return t;
                    }
                    finally { LabelSearch.CarryJumps = true; }
                }
                var errOn = new List<float>(); var errOff = new List<float>();
                int on = Run(true, errOn, out string whyOn, out int nCarry), off = Run(false, errOff, out string whyOff, out _);
                Console.WriteLine($"  [带速起跳] {name}矮墙跑道 带速 {on} 帧 / 停下对位 {off} 帧,带速边 {nCarry},落地误差 {string.Join(",", errOn.Select(e => e.ToString("0.0")))}");
                T($"{name}矮墙跑道:带速起跳跑完", on > 0 && whyOn == null, whyOn);
                T($"{name}矮墙跑道:关掉也跑完", off > 0 && whyOff == null, whyOff);
                T($"{name}矮墙跑道:用了带速起跳", nCarry >= 4, $"带速边 {nCarry}");
                T($"{name}矮墙跑道:带速起跳快两成以上", on > 0 && off > 0 && on < off * 0.8f, $"带速 {on} 帧 / 停下对位 {off} 帧");
                T($"{name}矮墙跑道:落地误差 8px 内", errOn.Count > 0 && errOn.All(e => MathF.Abs(e) <= 8f), string.Join(",", errOn.Select(e => e.ToString("0.0"))) + " | " + LastBadLand);
            }

            // 坑洼地面不回头(11-23 主播:"地势不平的地面还是有回头"):每 5 格高低差一格的台阶,隔 15 格一道 3 格高的矮墙。
            // 骑疾旋鼬的参数:规划里不往回走,执行时往回的帧很少,下台阶不在空中反向刹车
            {
                int Ground(int x) => 10 + ((x / 5) % 2);   // 地面行:10、11 交替
                var bumpy = Raw(CarryMap(130, 12, 3, 122, (x, y) =>
                {
                    int g = Ground(x);
                    bool wall = x >= 20 && x <= 110 && (x - 20) % 15 == 0 && y >= g - 3 && y < g;
                    return y < g && !wall ? '.' : '#';
                }));
                var start = new TilePos(3, Ground(3) - 1); var goal = new TilePos(122, Ground(122) - 1);
                var plan = RoutePlanner.Plan(bumpy.view, chillet, AnchorPose.OnGround(start.X, start.Y), new StandAt(goal), ResourceVector.Empty);
                T("坑洼跑道规划得出", plan.Ready, plan.Result.Status.ToString());
                if (plan.Ready)
                {
                    int backEdges = plan.Result.Path.Count(e => e.To.Tile.X < e.From.Tile.X);
                    T("坑洼跑道规划不往回走", backEdges == 0, $"往回 {backEdges} 条 " + string.Join(" ", plan.Result.Path.Where(e => e.To.Tile.X < e.From.Tile.X).Select(e => $"{e.Kind}({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y})")));
                    var body = new FakeBody(new GridOverlay(bumpy.view), chillet, start);
                    int back = 0, ticks = 0; var errs = new List<float>();
                    string why = null;
                    for (int i = 0; i < plan.Result.Path.Count && why == null; i++)
                    {
                        var path = plan.Result.Path; var edge = path[i];
                        var step = new EdgeStep(edge, i + 1 < path.Count ? path[i + 1] : null, body.State, chillet, body, EdgeExecs.RunEnd(path, i), 1, EdgeExecs.CarryAfter(path, i));
                        while (true)
                        {
                            var keys = default(ExecKeys);
                            var st = step.Tick(body.State, ref keys);
                            if (st == ExecStatus.Done) break;
                            if (st != ExecStatus.Running) { why = $"边{i + 1} {edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) {st} {step.Why}"; break; }
                            body.Step(keys);
                            if (body.Vx < -0.3f) back++;
                            if (Environment.GetEnvironmentVariable("CARRY_DBG") == "1" && i >= 17 && i <= 25) Console.WriteLine($"    e{i + 1} {edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}){(edge.Jump?.Carry == true ? $" 带速{edge.Jump.StartSpeed:0.00}" : "")} x={body.X:0.0} vx={body.Vx:0.00} vy={body.Vy:0.00} k={(keys.Left ? "L" : "")}{(keys.Right ? "R" : "")}{(keys.Jump ? "J" : "")}");
                            if (++ticks > 20000) { why = "超时"; break; }
                        }
                    }
                    Console.WriteLine($"  [带速起跳] 疾旋鼬坑洼跑道 {ticks} 帧 往回帧 {back} 边 {plan.Result.Path.Count} {string.Join(" ", plan.Result.Path.GroupBy(e => e.Kind).Select(g => $"{g.Key}x{g.Count()}"))}");
                    T("坑洼跑道跑完", why == null, why);
                    T("坑洼跑道往回的帧少于 20", back < 20, $"往回 {back} 帧");
                }
            }

            // 到起跳点不够快:不跳,刹住交回重规划(人还在起跳那一行)
            {
                var pit = Raw(CarryMap(80, 10, 3, 72, (x, y) => y < 10 || y >= 10 && x >= 40 && x < 51 && y < 22 ? '.' : '#'));
                var plan = RoutePlanner.Plan(pit.view, boots, AnchorPose.OnGround(pit.s.X, pit.s.Y), new StandAt(pit.g), ResourceVector.Empty);
                var path = plan.Result.Path;
                int k = path.ToList().FindIndex(e => e.Jump?.Carry == true);
                T("有带速跳可测", k >= 10 && path.Skip(k - 10).Take(10).All(e => e.Kind == EdgeKind.Walk), $"k={k}");
                if (k >= 10)
                {
                    // 模拟被打断过:离起跳点 10 格的地方从站着起跑,靴子跑 10 格到不了带速档
                    var jump = path[k];
                    var body = new FakeBody(new GridOverlay(pit.view), boots, path[k - 10].From.Tile);
                    string why = DriveCount(body, path.Skip(k - 10).ToList(), boots, new List<float>(), out _);
                    T("不够快不跳、停在起跳点报 carry_slow", why != null && why.Contains("carry_slow") && body.State.FeetRow == jump.From.Tile.Y && body.State.Grounded
                        && MathF.Abs(body.X - (jump.From.Tile.X * 16 + (boots.BodyCols * 16 - boots.WidthPx) / 2f)) <= 16f, $"{why} x={body.X:0.0}");
                }
            }
        }

        static void NavPlant()
        {
            const int width=210,height=12;
            var cells=new NavCell[width*height];
            for(int y=9;y<height;y++)for(int x=0;x<width;x++)cells[y*width+x]=new NavCell(NavCellFlags.Solid|NavCellFlags.Occupied);
            var view=new GridView(0,0,width,height,cells);var world=new GridOverlay(view);
            foreach(int dir in new[]{1,-1})foreach(float initial in new[]{0f,6f,10f})
            {
                var profile=new NavProfile{SprintSpeed=initial==10?10:6};
                int start=dir>0?5:195,goal=dir>0?185:15;
                var path=new List<NavEdge>();
                for(int x=start;x!=goal;x+=dir)path.Add(FakeEdge(EdgeKind.Walk,AnchorPose.OnGround(x,8),AnchorPose.OnGround(x+dir,8)));
                var body=new FakeBody(world,profile,new TilePos(start,8)){Vx=dir*initial};
                string failed=Drive(body,path,profile);
                T($"高速连续行走 dir={dir} v={initial}",failed==null,failed);
                float target=goal*16+(profile.BodyCols*16-profile.WidthPx)/2f;
                T("终点提前滑行刹停",MathF.Abs(body.X-target)<=1.5f&&MathF.Abs(body.Vx)<=.05f,$"x={body.X} target={target} vx={body.Vx}");
                T("连续平路不逐格反向按键",(dir>0?body.LeftInputs:body.RightInputs)<=2,$"left={body.LeftInputs} right={body.RightInputs}");
                T("冲刺速度进入实际执行",body.PeakSpeed>5.5f,$"peak={body.PeakSpeed}");
                T("提前刹车不消耗建材",body.BlocksPlaced==0&&body.RopesPlaced==0);
            }
            var deadzone=default(ExecKeys);
            Steering.RunToward(1.54f,new BodyState(0,144,0,0,true,true,8),new NavProfile(),ref deadzone);
            T("静止小误差仍能收敛",deadzone.Right&&!deadzone.Left);
            const int sw=40,sh=70;
            var terrain=new NavCell[sw*sh];
            for(int y=45;y<sh;y++)for(int x=0;x<sw;x++)terrain[y*sw+x]=new NavCell(NavCellFlags.Solid|NavCellFlags.Occupied);
            for(int y=10;y<=14;y++)for(int x=10;x<=30;x++)terrain[y*sw+x]=new NavCell(NavCellFlags.Solid|NavCellFlags.Occupied);
            for(int x=15;x<26;x++)terrain[30*sw+x]=new NavCell(NavCellFlags.Solid|NavCellFlags.Occupied|NavCellFlags.Built);
            for(int y=20;y<45;y++)terrain[y*sw+20]=new NavCell(NavCellFlags.Axe|NavCellFlags.Occupied);
            var surface=new GridView(0,0,sw,sh,terrain);var line=MainlandSurface.Trace(surface);
            T("地表排除空岛屋顶树冠",line[20]==45,$"top={line[20]}");
            var stand=MainlandSurface.Stand(surface,20,new NavProfile());
            T("地表脚行是草地上一行",stand.HasValue&&stand.Value.Y==44,$"{stand}");
            for(int x=0;x<sw;x++)terrain[35*sw+x]=new NavCell(NavCellFlags.Solid|NavCellFlags.Occupied);
            var caveRoof=new GridView(0,0,sw,sh,terrain);
            T("大洞顶上跨窗口的陆地不误选洞底",MainlandSurface.Trace(caveRoof,25)[20]==35);
            var treeGoal=RoutePlanner.Plan(surface,new NavProfile{AxePower=20},AnchorPose.OnGround(3,44),new ReachTile(new TilePos(20,44)),Items(solid:99,plat:99),noDig:true);
            T("砍树接近只走现成路",treeGoal.Ready&&treeGoal.Result.Path.All(e=>e.Edits.Length==0),treeGoal.Result.Status.ToString());
            terrain[45*sw+20]=NavCell.Air;
            var empty=new GridView(0,0,sw,sh,new NavCell[sw*sh]);
            T("无大陆时不选悬空目标",MainlandSurface.Stand(empty,20,new NavProfile())==null);
            // 11-06 旧世界家附近:地表层被直通车/裂谷切成两段,底下一层大洞,再往下才有横跨窗口的地层。
            // 以前地表两段都不算(没贴到窗口两边),落点掉进 500 多行;现在占窗口一半的那段算陆地
            const int cw=200,ch=70;
            var cut=new NavCell[cw*ch];
            for(int y=30;y<45;y++)for(int x=0;x<cw;x++)if(x<98||x>101)cut[y*cw+x]=new NavCell(NavCellFlags.Solid|NavCellFlags.Occupied);
            for(int y=55;y<ch;y++)for(int x=0;x<cw;x++)cut[y*cw+x]=new NavCell(NavCellFlags.Solid|NavCellFlags.Occupied);
            for(int y=48;y<51;y++)for(int x=150;x<180;x++)cut[y*cw+x]=new NavCell(NavCellFlags.Solid|NavCellFlags.Occupied);
            var cutView=new GridView(0,0,cw,ch,cut);var cutTop=MainlandSurface.Trace(cutView,20);
            T("竖井切断的地表仍是陆地",cutTop[50]==30&&cutTop[150]==30,$"top50={cutTop[50]} top150={cutTop[150]}");
            T("竖井本身落到下层",cutTop[99]==55,$"top99={cutTop[99]}");
            var shaftStand=MainlandSurface.Stand(cutView,99,new NavProfile(),wideFromY:20);
            T("目标正对竖井时站到井口旁的地表上",shaftStand.HasValue&&shaftStand.Value.Y==29,$"{shaftStand}");
            var cutStand=MainlandSurface.Stand(cutView,50,new NavProfile(),wideFromY:20);
            T("切断地表上的站位在地表上一行",cutStand.HasValue&&cutStand.Value.Y==29,$"{cutStand}");
            for(int y=30;y<45;y++)for(int x=0;x<cw;x++)cut[y*cw+x]=NavCell.Air;
            var islandTop=MainlandSurface.Trace(new GridView(0,0,cw,ch,cut),20);
            T("窄的悬空地块还是不算陆地",islandTop[160]==55,$"top160={islandTop[160]}");
        }

        static void Day2()
        {
            var cells = new NavCell[30 * 12];
            for (int x = 0; x < 30; x++) cells[7 * 30 + x] = new NavCell(NavCellFlags.Solid | NavCellFlags.Unbreakable);
            cells[8 * 30 + 25] = new NavCell(NavCellFlags.Water, 0, 255);
            var floorView = new GridView(0, 0, 30, 12, cells);
            var floorWorld = new GridOverlay(floorView);
            // 11-05 起间隔是 1 整格(原来 2 格):隔一层地板的水不算贴水
            T("隔一层地板的水不算贴水", !WaterClearance.Near(floorWorld, 25, 6, 2, 3));
            // 水和人在同一高度:(26,6) 一格水。目标 (25,6) 两种站法(左列 24/25)都贴水
            cells[8 * 30 + 25] = default;
            // 11-09 起一两格的小水洼不算水(WaterClearance.SmallWaterCells):这里要测真水,(26,3..6) 一柱 4 格深
            for (int wy = 3; wy <= 6; wy++) cells[wy * 30 + 26] = new NavCell(NavCellFlags.Water, 0, 255);
            var view = new GridView(0, 0, 30, 12, cells);
            var world = new GridOverlay(view);
            T("1整格间隔可通行", !WaterClearance.Near(world, 23, 6, 2, 3));
            T("贴着水不可通行", WaterClearance.Near(world, 24, 6, 2, 3));
            T("像素碰撞箱复核", WaterClearance.Near(world, new PxBox(23 * 16 + 13, 4 * 16, 20, 42)));
            var profile = new NavProfile();
            var unsafeGoal = new StandAt(new TilePos(25, 6));
            var stopped = RoutePlanner.Plan(view, profile, AnchorPose.OnGround(2, 6), unsafeGoal, ResourceVector.Empty);
            T("接近目标也不豁免水间隔", !stopped.Ready, $"{stopped.Result.Status} {Kinds(stopped.Result)} wet={stopped.Result.WetCells}");
            T("普通路线没有违规边", stopped.Result.Path.All(e => !WaterClearance.EdgeNear(world, e, profile)));
            var noDig = RoutePlanner.Plan(view, profile, AnchorPose.OnGround(2, 6), unsafeGoal, ResourceVector.Empty, noDig: true);
            T("noDig同样保持间隔", !noDig.Ready && noDig.Result.Path.All(e => !WaterClearance.EdgeNear(world, e, profile)));
            var nearStart = RoutePlanner.Plan(view, profile, AnchorPose.OnGround(25, 6), unsafeGoal, ResourceVector.Empty);
            T("起点就在目标但贴水不假报到达", !nearStart.Ready);
            var explicitWet = RoutePlanner.Plan(view, profile, AnchorPose.OnGround(2, 6), unsafeGoal, ResourceVector.Empty, ignoreWater: true);
            T("显式潜水救援仍可关闭间隔", explicitWet.Ready);
            var from = new TilePos(2100, 300); var goal = new TilePos(2200, 500);
            T("默认快照", SnapshotWindow.TryCreate(from, goal, 0, 8400, 2400, out var first));
            T("扩大快照", SnapshotWindow.TryCreate(from, goal, 1, 8400, 2400, out var second));
            T("窗口扩大覆盖折线侧路", second.MinX < first.MinX && second.MaxX > first.MaxX && second.MinY < first.MinY && second.MaxY > first.MaxY);
            T("最大快照", SnapshotWindow.TryCreate(from, goal, 2, 8400, 2400, out var last));
            T("快照预算有界", (long)(last.MaxX-last.MinX+1)*(last.MaxY-last.MinY+1)<=SnapshotWindow.MaxCells);
            T("重试次数有界", !SnapshotWindow.TryCreate(from, goal, 3, 8400, 2400, out _));
            T("拒绝越界目标", !SnapshotWindow.TryCreate(from, new TilePos(int.MaxValue, 20), 0, 8400, 2400, out _));
            T("边界钳到世界", SnapshotWindow.TryCreate(new TilePos(2,2),new TilePos(10,10),2,100,100,out var edge)&&edge.MinX==0&&edge.MinY==0&&edge.MaxX==99&&edge.MaxY==99);
            T("拒绝全图级快照", !SnapshotWindow.TryCreate(new TilePos(1,1),new TilePos(8000,2000),2,8400,2400,out _));
            // Same-height rooms joined only below a 160-row barrier. Existing rope shafts model a folded dungeon corridor.
            const int cw=40,ch=220;
            var folded=new NavCell[cw*ch];
            for(int y=0;y<ch;y++)for(int x=0;x<cw;x++)
            {
                NavCellFlags flags=x==0||x==cw-1||y==0||y>=212||x==16&&y<=160
                    ? NavCellFlags.Solid|NavCellFlags.Occupied|NavCellFlags.Unbreakable : NavCellFlags.None;
                if((x==4||x==30)&&y>0&&y<212)flags=NavCellFlags.Rope|NavCellFlags.Occupied;
                if(y==6&&(x>=2&&x<=7||x>=28&&x<=33))flags|=NavCellFlags.PlatTop|NavCellFlags.Occupied;
                folded[y*cw+x]=new NavCell(flags);
            }
            var foldedPlan=RoutePlanner.Plan(new GridView(0,0,cw,ch,folded),profile,AnchorPose.OnGround(4,5),new StandAt(new TilePos(30,5)),ResourceVector.Empty,noDig:true);
            T("noDig可沿深折返现成通道绕过160行墙",foldedPlan.Ready,$"{foldedPlan.Result.Status} exp={foldedPlan.Result.Expanded}");
            T("折返路线确实从墙底绕行且不施工",foldedPlan.Ready&&foldedPlan.Result.Path.Any(e=>e.To.Tile.Y>160)&&foldedPlan.Result.Path.All(e=>e.Edits.Length==0));
            bool Wall(int x,int y)=>x>=10||y>=9;
            var shot=BombAim.Solve(64,64,2000,64,5,Wall);
            T("珠子很远但第一道墙可炸",shot!=null&&shot.HitX>=9&&shot.HitX<=10);
            T("投掷保持真实飞行时间",shot!=null&&shot.FlightTicks>0&&shot.FlightTicks<180);
            T("没有墙不乱扔",BombAim.Solve(64,64,2000,64,5,(x,y)=>false)==null);
            T("无法达到的墙不伪造远投",BombAim.Solve(64,64,2000,64,5,(x,y)=>x>=100||y>=9)==null);
            T("拒绝非法投掷速度",BombAim.Solve(64,64,200,64,float.NaN,Wall)==null);
        }

        // 【11-19 蜂蜜 #20 + 地下狩猎挖格上限】
        static void Honey1119()
        {
            // 两格薄水是小水洼(贴着走、挖开都行);同样两格蜂蜜不算小,当大片液体
            var wv = Raw("#######", "#.....#", "#.ww..#", "#######");
            var wm = WaterClearance.SmallWaterMask(wv.view);
            T("蜂蜜:两格水算小水洼", wm != null && wm[2 * 7 + 2]);
            var hv = Raw("#######", "#.....#", "#.yy..#", "#######");
            var hm = WaterClearance.SmallWaterMask(hv.view);
            T("蜂蜜:两格蜂蜜不算小水洼", hm == null || !hm[2 * 7 + 2]);

            // 挖穿一堵墙才过得去,墙顶上贴着一格液体:水(小水洼)照挖,蜂蜜不挖(挖开就流出来)
            var pick = new NavProfile { PickPower = 100 };
            string[] Wall(char liquid) => new[]
            {
                "###########",
                "#####" + liquid + "#####",
                "#....#....#",
                "#....#....#",
                "#P...#...G#",
                "###########",
            };
            var waterWall = Raw(Wall('w'));
            var wp = RoutePlanner.Plan(waterWall.view, pick, AnchorPose.OnGround(waterWall.s.X, waterWall.s.Y), new StandAt(waterWall.g), ResourceVector.Empty);
            T("蜂蜜:贴着一格水的墙照挖", wp.Ready && wp.Result.Path.Sum(e => e.TilesCleared) > 0, $"{wp.Result.Status} {Kinds(wp.Result)}");
            var honeyWall = Raw(Wall('y'));
            var hp = RoutePlanner.Plan(honeyWall.view, pick, AnchorPose.OnGround(honeyWall.s.X, honeyWall.s.Y), new StandAt(honeyWall.g), ResourceVector.Empty);
            T("蜂蜜:贴着蜂蜜的墙不挖", !hp.Ready && !hp.Result.Path.Any(e => e.Edits.Any(d => d.Kind == EditKind.Clear && d.Tile.X == 5 && d.Tile.Y == 2)), $"{hp.Result.Status} {Kinds(hp.Result)}");

            // 挖格上限(地下狩猎每只怪最多挖几格):墙 3 格,上限 2 到不了,上限 5 到得了
            var rock = Raw(Wall('#'));
            var capped = RoutePlanner.Plan(rock.view, pick with { DigCap = 2 }, AnchorPose.OnGround(rock.s.X, rock.s.Y), new StandAt(rock.g), ResourceVector.Empty);
            T("挖格上限:超了就不挖", !capped.Ready && capped.Result.Path.Sum(e => e.TilesCleared) <= 2, $"{capped.Result.Status} 挖{capped.Result.Path.Sum(e => e.TilesCleared)}");
            var enough = RoutePlanner.Plan(rock.view, pick with { DigCap = 5 }, AnchorPose.OnGround(rock.s.X, rock.s.Y), new StandAt(rock.g), ResourceVector.Empty);
            T("挖格上限:够就挖过去", enough.Ready && enough.Result.Path.Sum(e => e.TilesCleared) <= 5, $"{enough.Result.Status} 挖{enough.Result.Path.Sum(e => e.TilesCleared)}");
            var free = RoutePlanner.Plan(rock.view, pick, AnchorPose.OnGround(rock.s.X, rock.s.Y), new StandAt(rock.g), ResourceVector.Empty);
            T("挖格上限:不给就不限", free.Ready, free.Result.Status.ToString());

            // 蜂蜜块上没翅膀跳不起来(原版 sticky:跳 帧÷10 速度÷5):上 3 格的台子,普通地面跳得上去,蜂蜜块上到不了
            string[] Ledge(char floor) => new[]
            {
                "##########",
                "#........#",
                "#........#",
                "#........#",
                "#.....G..#",
                "#....#####",
                "#....#####",
                "#P...#####",
                "#" + new string(floor, 4) + "#####",
                "##########",
            };
            var normal = Raw(Ledge('#'));
            var np = RoutePlanner.Plan(normal.view, new NavProfile(), AnchorPose.OnGround(normal.s.X, normal.s.Y), new StandAt(normal.g), ResourceVector.Empty);
            T("蜂蜜块:普通地面跳得上台子", np.Ready && np.Result.Path.Any(e => e.Kind == EdgeKind.Jump), $"{np.Result.Status} {Kinds(np.Result)}");
            var sticky = Raw(Ledge('Y'));
            var sp = RoutePlanner.Plan(sticky.view, new NavProfile(), AnchorPose.OnGround(sticky.s.X, sticky.s.Y), new StandAt(sticky.g), ResourceVector.Empty);
            T("蜂蜜块:没翅膀跳不上去", !sp.Ready, $"{sp.Result.Status} {Kinds(sp.Result)}");
            // 蜂蜜里走路加价:同一条路,地上铺一层浅蜂蜜比没有贵
            var dryRun = Raw("##########", "#........#", "#........#", "#........#", "#P......G#", "##########");
            var wetRun = Raw("##########", "#........#", "#........#", "#........#", "#P..yy..G#", "##########");
            var dr = Go(dryRun.view, dryRun.s, new StandAt(dryRun.g), ResourceVector.Empty);
            var hr = Go(wetRun.view, wetRun.s, new StandAt(wetRun.g), ResourceVector.Empty);
            T("蜂蜜:泡着走比干地贵", dr.Status == SearchStatus.Complete && (hr.Status != SearchStatus.Complete || hr.Cost > dr.Cost), $"{dr.Cost:0} vs {hr.Status} {hr.Cost:0}");

            // 蜂蜜池底(7 行深)有翅膀:按蜂蜜物理(重力 0.1、位移 ×0.25)也飞得出去(11-19 测试存档 (4924,807) 实机飞出来了)
            foreach (var (liq, name) in new[] { ('w', "水"), ('y', "蜂蜜") })
            {
                var rows = new List<string> { "##############################" };
                for (int i = 0; i < 5; i++) rows.Add("#............................#");
                rows.Add("#..........................G.#");
                for (int i = 0; i < 6; i++) rows.Add("#########" + new string(liq, 8) + "#############");
                rows.Add("#########" + liq + liq + "P" + new string(liq, 5) + "#############");
                rows.Add("##############################");
                var parsed = Scenario.ParseMap(rows.ToArray(), out var ps, out var pg);
                var cells = new NavCell[parsed.Width * parsed.Height];
                var raw = new GridOverlay(parsed);
                var liquidCell = liq == 'w' ? new NavCell(NavCellFlags.Water, 0, 255) : new NavCell(NavCellFlags.Water | NavCellFlags.Sticky, 0, 255);
                for (int y = 0; y < parsed.Height; y++)
                    for (int x = 0; x < parsed.Width; x++)
                        cells[y * parsed.Width + x] = x == ps.Value.X && y == ps.Value.Y ? liquidCell : raw[x, y];
                var view = new GridView(0, 0, parsed.Width, parsed.Height, cells);
                var r = LabelSearch.Run(new SearchRequest
                {
                    View = view, Profile = Winged(), Start = AnchorPose.OnGround(ps.Value.X, ps.Value.Y), Goal = new StandAt(pg.Value), Stock = ResourceVector.Empty,
                    Policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(100, 100), DominanceMode.ExactEdits),
                    Envelope = new NavEnvelope(-1000, 1000), BuildTowardGoalOnly = true, HeuristicWeight = Harness.HeuristicWeight,
                    MaxExpansions = 15000, WaterGap = WaterClearance.RequiredGap
                });
                T($"蜂蜜:{name}池底有翅膀飞得出去", r.Status == SearchStatus.Complete && r.Path[0].Jump?.Swim == true, $"{r.Status} exp={r.Expanded} {Kinds(r)}");
                Console.WriteLine($"  {name}池底起飞 {r.Status} {Kinds(r)} ticks={r.Path.Sum(e => e.Ticks)}");
            }
        }

        static void Water()
        {
            var pool = Pool();
            var world = new GridOverlay(pool.view);
            var profile = new NavProfile();
            var start = AnchorPose.OnGround(pool.s.X, pool.s.Y);
            const int bottom = 9;

            T("水底站得住", world.Standable(9, bottom));
            T("蜂蜜先不进", !world.With(9, bottom, new NavCell(NavCellFlags.Honey, 0, 255)).Standable(9, bottom));
            T("岩浆还是不进", !world.With(9, bottom, new NavCell(NavCellFlags.Lava, 0, 255)).Standable(9, bottom));

            var down = RoutePlanner.Plan(pool.view, profile, start, new StandAt(new TilePos(10, bottom)), ResourceVector.Empty, ignoreWater: true);
            T("不花材料能下到水底", down.Ready, $"{down.Result.Status} exp={down.Result.Expanded}");
            if (down.Ready)
            {
                string walked = Drive(new FakeBody(world, profile, pool.s), down.Result.Path, profile);
                T("下水走得到", walked == null, walked);
                var wade = down.Result.Path.Last(e => e.Kind == EdgeKind.Walk);
                T("水里走路慢一倍", wade.Ticks == 2 * Generated(WideContext(profile), start, world, ResourceVector.Empty).First(e => e.Kind == EdgeKind.Walk).Ticks, $"{wade.Ticks}");
            }

            var jump = JumpTable.For(profile).Get(3, 0)[0];
            var dry = Raw("##########", "#........#", "#........#", "#........#", "#........#", "#........#", "#........#", "#........#", "#.P......#", "##########");
            var open = new GridOverlay(dry.view);
            var cell = jump.Swept[jump.Swept.Length / 2];
            T("干地上这条弧线走得通", jump.Check(open, dry.s.X, dry.s.Y) == JumpFit.Fits);
            T("跳跃弧线碰到水算走不通",
                jump.Check(open.With(dry.s.X + cell.X, dry.s.Y + cell.Y, new NavCell(NavCellFlags.Water, 0, 255)), dry.s.X, dry.s.Y) == JumpFit.Blocked);

            var climb = RoutePlanner.Plan(pool.view, profile, AnchorPose.OnGround(10, bottom), new StandAt(new TilePos(15, pool.s.Y)), Items(solid: 20));
            T("垫方块能爬出水", climb.Ready, $"{climb.Result.Status} exp={climb.Result.Expanded}");
            if (climb.Ready)
            {
                string climbed = Drive(new FakeBody(world, profile, new TilePos(10, bottom)), climb.Result.Path, profile);
                T("爬出水走得到", climbed == null, climbed);
            }

            var air = RoutePlanner.NearestAirStand(world, new TilePos(10, bottom), profile, 30);
            T("水底换气去最近的岸", air == new TilePos(12, pool.s.Y), $"{air}");
            var breathe = RoutePlanner.Plan(pool.view, profile, AnchorPose.OnGround(10, bottom), new StandAt(air.Value), Items(solid: 20), ignoreWater: true);
            T("换气的路规划得到", breathe.Ready, $"{breathe.Result.Status} exp={breathe.Result.Expanded}");
            if (breathe.Ready)
            {
                string reached = Drive(new FakeBody(world, profile, new TilePos(10, bottom)), breathe.Result.Path, profile);
                T("换气的路走得到", reached == null, reached);
            }
            var walled = Raw("##########", "#www#....#", "#www#....#", "#www#.P..#", "##########");
            T("隔着岩石的洞不算换气点", RoutePlanner.NearestAirStand(new GridOverlay(walled.view), new TilePos(2, 3), profile, 30) == null);

            // 实测 (2097,433):台阶那格是平台,人走到位了上不去,每次卡掉 110 帧再重规划,一次救援人就淹死了
            // 实测 (1930,360):路线穿 19 行深的水池,下潜、被氧气保护拉上来、接着下潜,一直循环
            var ditch = Raw("####################", "#..................#", "#..................#", "#..................#", "#.P................#", "###wwwwwwwwwwwww####", "####################");
            var ditchWorld = new GridOverlay(ditch.view);
            var ditchStart = AnchorPose.OnGround(ditch.s.X, ditch.s.Y);
            var farBank = new StandAt(new TilePos(17, ditch.s.Y));
            var bridged = RoutePlanner.Plan(ditch.view, profile, ditchStart, farBank, Items(solid: 20));
            T("窄岸不满足2格时也不能假报到达", !bridged.Ready && bridged.WaterBlocked, $"{bridged.Result.Status} 水格={bridged.Result.WetCells} {Kinds(bridged.Result)}");
            if (bridged.Ready)
            {
                string crossed = Drive(new FakeBody(ditchWorld, profile, ditch.s), bridged.Result.Path, profile);
                T("干路走得到", crossed == null, crossed);
            }
            var waded = RoutePlanner.Plan(ditch.view, profile, ditchStart, farBank, ResourceVector.Empty);
            T("没材料也不下水", !waded.Ready && waded.WaterBlocked, $"{waded.Result.Status} blocked={waded.WaterBlocked} {Kinds(waded.Result)}");
            var wetGoal = RoutePlanner.Plan(ditch.view, profile, ditchStart, new StandAt(new TilePos(9, ditch.s.Y + 1)), Items(solid: 20));
            T("水中目标不能隐式关闭避水", !wetGoal.Ready, $"{wetGoal.Result.Status} {Kinds(wetGoal.Result)}");
            var rushed = RoutePlanner.Plan(ditch.view, profile, ditchStart, farBank, Items(solid: 20), default, ignoreWater: true);
            T("下水的路不绕水", rushed.Ready && rushed.Result.Path.All(e => e.Kind != EdgeKind.Bridge), $"{rushed.Result.Status} {Kinds(rushed.Result)}");

            // 水在地板下面,隔一层地板:11-05 起间隔 1 格,这层地板就是那 1 格,下层走廊照走
            var twoFloors = Raw("##########################", "#........................#", "#........................#", "#........................#",
                "#..####################..#", "#........................#", "#........................#", "#.P....................G.#",
                "##########################", "######wwwwwwwwwwwwww######", "##########################");
            var kept = RoutePlanner.Plan(twoFloors.view, profile, AnchorPose.OnGround(twoFloors.s.X, twoFloors.s.Y), new StandAt(twoFloors.g), Items(solid: 20));
            T("隔一层地板的水走得到", kept.Ready, $"{kept.Result.Status} {Kinds(kept.Result)}");
            T("隔一层地板的水照走下层", kept.Result.Path.Any(e => e.To.Tile.Y == twoFloors.s.Y && e.To.Tile.X is >= 5 and <= 20), Kinds(kept.Result));
            // 11-09 主播 11-08 定"浅水能走":下层走廊地上两格的小水洼直接走过去(测试存档丛林为了一格水洼垫柱子架了 8 格桥)
            var puddle = Raw("##########################", "#........................#", "#........................#", "#........................#",
                "#..####################..#", "#........................#", "#........................#", "#.P.......ww...........G.#",
                "##########################");
            var through = RoutePlanner.Plan(puddle.view, profile, AnchorPose.OnGround(puddle.s.X, puddle.s.Y), new StandAt(puddle.g), Items(solid: 20));
            T("小水洼直接走过去", through.Ready && through.Result.Path.Any(e => e.To.Tile.Y == puddle.s.Y && e.To.Tile.X is >= 8 and <= 12)
                && through.Result.Path.All(e => e.Consumption.KindCount == 0), $"{through.Result.Status} {Kinds(through.Result)}");
            // 水就在下层走廊里(人站的那一行旁边),而且是一大片(13 格,不算小水洼):下层中段贴水,要从上层绕
            var wetFloor = Raw("##########################", "#........................#", "#........................#", "#........................#",
                "#..####################..#", "#........................#", "#........................#", "#.P.....wwwwwwwwwwwww..G.#",
                "##########################");
            var around = RoutePlanner.Plan(wetFloor.view, profile, AnchorPose.OnGround(wetFloor.s.X, wetFloor.s.Y), new StandAt(wetFloor.g), Items(solid: 20));
            T("下层贴水绕上层", around.Ready && around.Result.Path.All(e => e.To.Tile.Y != wetFloor.s.Y || e.To.Tile.X < 7 || e.To.Tile.X > 21), $"{around.Result.Status} {Kinds(around.Result)}");
            var direct = RoutePlanner.Plan(wetFloor.view, profile, AnchorPose.OnGround(wetFloor.s.X, wetFloor.s.Y), new StandAt(wetFloor.g), Items(solid: 20), default, ignoreWater: true);
            T("不管水时走下层", direct.Ready && direct.Result.Path.Any(e => e.To.Tile.Y == wetFloor.s.Y && e.To.Tile.X is >= 8 and <= 12), Kinds(direct.Result));

            var ditchGoal = new StandAt(new TilePos(9, ditch.s.Y + 1));
            T("水里的目标认得出", RoutePlanner.GoalInWater(ditchWorld, ditchGoal, profile));
            T("岸上的目标不算", !RoutePlanner.GoalInWater(ditchWorld, farBank, profile));
            var shore = RoutePlanner.NearestDryStand(ditchWorld, ditchGoal.Requested, profile, 30);
            // 11-05 起间隔 1 格:右岸离水隔一格的位置就是安全岸
            T("隔 1 格的岸算安全岸", shore == new TilePos(17, ditch.s.Y), $"{shore}");
            var sealedPool = Raw("##########", "#www#....#", "#www#....#", "#www#.P..#", "##########");
            T("封死的水找保留1格的岸", RoutePlanner.NearestDryStand(new GridOverlay(sealedPool.view), new TilePos(2, 3), profile, 30) == new TilePos(5, 3), $"{RoutePlanner.NearestDryStand(new GridOverlay(sealedPool.view), new TilePos(2, 3), profile, 30)}");

            var stair = Raw("############", "############", "############", "#..........#", "#..........#", "#.P.~......#", "############");
            var digger = new NavProfile { PickPower = 40 };
            bool DigsStair(in GridOverlay w) => Generated(WideContext(digger), AnchorPose.OnGround(stair.s.X, stair.s.Y), w, ResourceVector.Empty)
                .Any(e => e.Kind == EdgeKind.MineStairUp && e.To.Tile.X > stair.s.X);
            var platStep = new GridOverlay(stair.view);
            T("平台不算台阶", !DigsStair(platStep));
            T("实心才算台阶", DigsStair(platStep.With(stair.s.X + 2, stair.s.Y, new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26))));

            var pick = new NavProfile { PickPower = 40 };
            var dug = RoutePlanner.Plan(pool.view, pick, AnchorPose.OnGround(10, bottom), new StandAt(new TilePos(16, bottom)), ResourceVector.Empty, ignoreWater: true);
            // 11-22 主播改:"只要不涉及到水里挖掘"——下水模式下水底也不横着挖(TileRules.NoWetDig),憋气由氧气保护管
            // 11-22 起普通人能从 4 格深的水底跳出去(水里连接器),上岸后在干地上往下挖到目标:挖的格都不在水里、不贴水
            bool WetClear(TilePos t) { var w0 = new GridOverlay(pool.view); return w0[t.X, t.Y].Has(NavCellFlags.Water) || w0[t.X - 1, t.Y].Has(NavCellFlags.Water)
                || w0[t.X + 1, t.Y].Has(NavCellFlags.Water) || w0[t.X, t.Y - 1].Has(NavCellFlags.Water) || w0[t.X, t.Y + 1].Has(NavCellFlags.Water); }
            T("水底不横着挖(水里不挖)", !(dug.Ready && dug.Result.Path.Any(e => e.Edits.Any(d => d.Kind == EditKind.Clear && WetClear(d.Tile)))), $"{dug.Result.Status} {Kinds(dug.Result)}");

            // 11-22 起:没脚蹼水里起跳 30 帧 6.01,4 格深的水一跳就出去,不用工具、不用材料
            var bare = RoutePlanner.Plan(pool.view, profile, AnchorPose.OnGround(10, bottom), new StandAt(new TilePos(15, pool.s.Y)), ResourceVector.Empty);
            T("没工具没材料也能跳出 4 格深的水", bare.Ready && bare.Result.Path.Any(e => e.Jump?.Swim == true), $"{bare.Result.Status} {Kinds(bare.Result)}");
            if (bare.Ready)
            {
                string out4 = Drive(new FakeBody(world, profile, new TilePos(10, bottom)), bare.Result.Path, profile);
                T("跳出 4 格深的水走得到", out4 == null, out4);
            }
        }

        // 岩浆免疫(黑曜石皮、熔岩靴)时快照把岩浆格标成 Wade:物理按水算,但不像水那样要隔 2 格躲。
        // 1104 地狱挖狱石:喝了药照样被当成墙,掉进岩浆坑后起点算不出姿态,一直 bad_start
        static void LavaWade()
        {
            // 18 格宽的沟,跳不过去;沟里一格深。头顶留足跳的空间
            string[] Trench(char liquid, int width) => new[] { new string('#', 32) }
                .Concat(Enumerable.Repeat("#" + new string('.', 30) + "#", 8))
                .Append("#.P" + new string('.', 26) + "G.#")
                .Append("#####" + new string(liquid, width) + new string('#', 27 - width))
                .Append(new string('#', 32)).ToArray();
            var profile = new NavProfile();
            var hot = Raw(Trench('L', 18));
            var safe = Raw(Trench('l', 18));
            var start = AnchorPose.OnGround(hot.s.X, hot.s.Y);
            int bottom = hot.s.Y + 1;

            var blocked = RoutePlanner.Plan(hot.view, profile, start, new StandAt(hot.g), ResourceVector.Empty);
            T("不免疫时岩浆沟过不去", !blocked.Ready, $"{blocked.Result.Status} {Kinds(blocked.Result)}");
            var waded = RoutePlanner.Plan(safe.view, profile, start, new StandAt(safe.g), ResourceVector.Empty);
            T("免疫时从岩浆沟里趟过去", waded.Ready && waded.Result.Path.Any(e => e.To.Tile.Y == bottom), $"{waded.Result.Status} {Kinds(waded.Result)}");
            if (waded.Ready)
            {
                var world = new GridOverlay(safe.view);
                string walked = Drive(new FakeBody(world, profile, safe.s), waded.Result.Path, profile);
                T("岩浆沟走得到", walked == null, walked);
                var hotWalk = waded.Result.Path.First(e => e.Kind == EdgeKind.Walk && e.To.Tile.Y == bottom);
                int dryWalk = Generated(WideContext(profile), start, world, ResourceVector.Empty).First(e => e.Kind == EdgeKind.Walk).Ticks;
                T("岩浆里走路和水里一样慢一倍", hotWalk.Ticks == 2 * dryWalk, $"{hotWalk.Ticks} vs {dryWalk}");
            }

            var safeWorld = new GridOverlay(safe.view);
            var hotWorld = new GridOverlay(hot.view);
            T("泡在免疫岩浆里有站姿", safeWorld.CanOccupy(10, bottom));
            T("不免疫泡在岩浆里没有站姿", !hotWorld.CanOccupy(10, bottom));
            T("免疫岩浆不算水,不用隔 2 格躲", !WaterClearance.Near(safeWorld, 10, bottom, 2, 3));

            var digger = new NavProfile { PickPower = 40 };
            T("贴着岩浆的格不免疫不挖", !TileRules.CanClear(hotWorld, new TilePos(4, bottom), digger));
            T("贴着岩浆的格免疫时照挖", TileRules.CanClear(safeWorld, new TilePos(4, bottom), digger));

            var jump = JumpTable.For(profile).Get(3, 0)[0];
            var dry = Raw("##########", "#........#", "#........#", "#........#", "#........#", "#........#", "#........#", "#........#", "#.P......#", "##########");
            var cell = jump.Swept[jump.Swept.Length / 2];
            T("跳跃弧线碰到免疫岩浆也走不通",
                jump.Check(new GridOverlay(dry.view).With(dry.s.X + cell.X, dry.s.Y + cell.Y, new NavCell(NavCellFlags.Wade, 0, 255)), dry.s.X, dry.s.Y) == JumpFit.Blocked);

            // 沟窄到跳得过去时跳,不下去泡着:免疫有时限
            var narrow = Raw(Trench('l', 3));
            var hop = RoutePlanner.Plan(narrow.view, profile, AnchorPose.OnGround(narrow.s.X, narrow.s.Y), new StandAt(narrow.g), ResourceVector.Empty);
            T("窄岩浆沟跳过去不下去", hop.Ready && hop.Result.Path.All(e => e.To.Tile.Y != bottom), $"{hop.Result.Status} {Kinds(hop.Result)}");

            var lavaCell = new CoarseCell(16, 0, 0, 16, 0, 0, 14);
            var waterCell = new CoarseCell(16, 0, 16, 0, 0, 0, 14);
            T("走廊:不免疫不进岩浆格", !CorridorPlanner.Passable(lavaCell, new CorridorOptions()));
            T("走廊:免疫能进岩浆格", CorridorPlanner.Passable(lavaCell, new CorridorOptions { AllowLava = true }));
            T("走廊:岩浆格比同样的水格贵",
                CorridorPlanner.StepCost(lavaCell, 1, 0, new CorridorOptions { AllowLava = true }) > CorridorPlanner.StepCost(waterCell, 1, 0, new CorridorOptions { AllowWater = true }));
        }

        // 烫的方块(狱炎石砖):没防火时绕开贴着它的路,有防火(黑曜石皮/骷髅,或身上带着药)照常走最近的。
        // 1105 地狱遗迹里挖狱石,一路踩着狱炎石砖走,Burning 烧死
        static void HotTiles()
        {
            // 地板中间一块 2 格宽的狱炎石砖:没防火时跳过去,不踩也不贴着走。头顶留足跳的空间
            var patch = Raw(
                "##################",
                "#................#",
                "#................#",
                "#................#",
                "#................#",
                "#................#",
                "#................#",
                "#................#",
                "#.P............G.#",
                "#######hh#########",
                "##################");
            var start = AnchorPose.OnGround(patch.s.X, patch.s.Y);
            var bare = RoutePlanner.Plan(patch.view, new NavProfile { FireSafe = false }, start, new StandAt(patch.g), ResourceVector.Empty);
            T("没防火时跳过狱炎石砖,不在旁边落脚", bare.Ready && !bare.Result.Path.Any(e => e.To.Tile.X is >= 5 and <= 9), $"{bare.Result.Status} {Kinds(bare.Result)}");
            var safe = RoutePlanner.Plan(patch.view, new NavProfile { FireSafe = true }, start, new StandAt(patch.g), ResourceVector.Empty);
            T("有防火时照常走到", safe.Ready, $"{safe.Result.Status} {Kinds(safe.Result)}");
            // 只有烫的路:没防火也照走,不能报到不了;只是贵
            var only = Raw(
                "############",
                "#..........#",
                "#..........#",
                "#..........#",
                "#.P......G.#",
                "##hhhhhhhh##",
                "############");
            var os = AnchorPose.OnGround(only.s.X, only.s.Y);
            var forced = RoutePlanner.Plan(only.view, new NavProfile { FireSafe = false }, os, new StandAt(only.g), ResourceVector.Empty);
            var calm = RoutePlanner.Plan(only.view, new NavProfile { FireSafe = true }, os, new StandAt(only.g), ResourceVector.Empty);
            T("只有烫的路时没防火也照走", forced.Ready, $"{forced.Result.Status} {Kinds(forced.Result)}");
            T("没防火时踩狱炎石砖更贵", forced.Ready && calm.Ready && forced.Result.Cost > calm.Result.Cost, $"{forced.Result.Cost} vs {calm.Result.Cost}");
            Thorns();
        }

        // 腐化地的荆棘(11-06 主播:寻路对荆棘惩罚太高)。以前算 Hazard:身子不能碰也不让清,一丛荆棘就是一堵墙
        static void Thorns()
        {
            var cell = new NavCell(NavCellFlags.Thorn | NavCellFlags.Cut | NavCellFlags.Occupied, 10);
            var open = new GridOverlay(Raw("#####", "#...#", "#...#", "#...#", "#####").view).With(2, 2, cell);
            T("荆棘:身子能穿过", open.BodyClear(1, 3) || open.BodyClear(2, 3), "BodyClear");
            T("荆棘:能清(不用镐也行,挥一下就断)", TileRules.CanClear(open, new TilePos(2, 2), new NavProfile()));

            // 一条 3 行高的隧道,中间一丛荆棘把身子要过的格占满,没有别的路
            var tunnel = Raw(
                "############",
                "#..........#",
                "#....ttt...#",
                "#.P..ttt..G#",
                "############");
            var ts = AnchorPose.OnGround(tunnel.s.X, tunnel.s.Y);
            var noDig = RoutePlanner.Plan(tunnel.view, new NavProfile(), ts, new StandAt(tunnel.g), ResourceVector.Empty, noDig: true);
            T("荆棘:不挖的寻路也能硬穿过去(以前 no_route)", noDig.Ready, $"{noDig.Result.Status} {Kinds(noDig.Result)}");
            var clear = Raw(
                "############",
                "#..........#",
                "#..........#",
                "#.P.......G#",
                "############");
            var cs = AnchorPose.OnGround(clear.s.X, clear.s.Y);
            var plain = RoutePlanner.Plan(clear.view, new NavProfile(), cs, new StandAt(clear.g), ResourceVector.Empty, noDig: true);
            T("荆棘:硬穿比没荆棘贵", noDig.Ready && plain.Ready && noDig.Result.Cost > plain.Result.Cost, $"{noDig.Result.Cost} vs {plain.Result.Cost}");
            var dig = RoutePlanner.Plan(tunnel.view, new NavProfile { PickPower = 55 }, ts, new StandAt(tunnel.g), ResourceVector.Empty);
            T("荆棘:能挖的寻路照样到", dig.Ready, $"{dig.Result.Status} {Kinds(dig.Result)}");
        }

        static (GridView view, TilePos s, TilePos g) LowRoof() => Raw(
            "##############",
            "##############",
            "##############",
            "##############",
            "##############",
            "#............#",
            "#............#",
            "#.....P......#",
            "##############",
            "##############");

        // 实测 (3331,481):洞顶就在头上,脚下空着,站不到目标。先挖开头顶再垫方块
        // 旧接口转给 nav2 之后用到的三种目标:行号差一点的走路、够得着就行、挖空这一格
        static void LegacyGoals()
        {
            var profile = new NavProfile { PickPower = 35, AxePower = 35 };
            var (view, s, _) = Map(
                "#..............#",
                "#..............#",
                "#..............#",
                "#..............#",
                "#.P............#",
                "################",
                "################",
                "################");
            int floor = s.Y + 1;
            var world = new GridOverlay(view);
            int? Near(int y) => RoutePlanner.NearestStandRow(world, new TilePos(10, y), profile, 3);
            T("脚行不动", Near(s.Y) == s.Y);
            T("给地板往上一行", Near(floor) == s.Y);
            T("给头顶往下两行", Near(s.Y - 2) == s.Y);
            T("离地面太远不改", Near(s.Y - 4) == null, $"{Near(s.Y - 4)}");

            var reach = RoutePlanner.Plan(view, profile, AnchorPose.OnGround(s.X, s.Y), new ReachTile(new TilePos(12, s.Y)), ResourceVector.Empty);
            T("够得着就停", reach.Ready && reach.Result.Path.Count > 0 && reach.Result.Path.Last().To.Tile.X < 12, Kinds(reach.Result));
            T("够得着开得到", Drive(new FakeBody(world, profile, s), reach.Result.Path, profile) == null);

            var target = new TilePos(10, floor + 1);
            var mine = RoutePlanner.Plan(view, profile, AnchorPose.OnGround(s.X, s.Y), new MineTile(target), ResourceVector.Empty);
            T("挖目标格规划得到", mine.Ready, $"{mine.Result.Status} {Kinds(mine.Result)}");
            var body = new FakeBody(world, profile, s);
            T("挖目标格开得到", Drive(body, mine.Result.Path, profile) == null);
            T("目标格挖空了", !body.CellAt(target.X, target.Y).Has(NavCellFlags.Occupied | NavCellFlags.Solid));
        }

        // 实测 (2095,299):一排工作台压在脚这一行,人站在下面的地板上,规划直接报 bad_start
        static void PlatBody()
        {
            var profile = new NavProfile();
            bool Replays(SearchResult r, GridView view, TilePos from)
            {
                var w = new GridOverlay(view);
                return r.Path.All(e => e.PreconditionsHold(w, ResourceVector.Empty, profile))
                    && Drive(new FakeBody(w, profile, from), r.Path, profile) == null;
            }

            var bench = Map(
                "#............#",
                "#............#",
                "#..~P~~~~...G#",
                "##############");
            var world = new GridOverlay(bench.view);
            T("压着平台落不住", !world.CanStand(bench.s.X, bench.s.Y) && !world.Standable(bench.s.X, bench.s.Y));
            T("压着平台待得住", world.CanOccupy(bench.s.X, bench.s.Y) && world.Walkable(bench.s.X, bench.s.Y));
            T("压着平台也不能进岩浆", !world.With(bench.s.X, bench.s.Y - 1, new NavCell(NavCellFlags.Lava, 0, 255)).CanOccupy(bench.s.X, bench.s.Y));
            T("压着平台也穿得过门", world.With(bench.s.X, bench.s.Y - 1, new NavCell(NavCellFlags.Door | NavCellFlags.Occupied)).CanOccupy(bench.s.X, bench.s.Y));
            T("悬空不算待得住", !world.CanOccupy(bench.g.X - 2, bench.g.Y - 1));

            var leave = Go(bench.view, bench.s, new StandAt(bench.g), Items());
            T("从平台里走得出来", leave.Status == SearchStatus.Complete, $"{leave.Status}");
            T("走出来只用走路", leave.Path.All(e => e.Kind == EdgeKind.Walk), Kinds(leave));
            T("走出来开得到", Replays(leave, bench.view, bench.s));

            var enter = Go(bench.view, bench.g with { X = bench.g.X - 1 }, new StandAt(bench.s), Items());
            T("走得进平台下面", enter.Status == SearchStatus.Complete && enter.Path.All(e => e.Kind == EdgeKind.Walk), $"{enter.Status} {Kinds(enter)}");
            T("走进去开得到", Replays(enter, bench.view, bench.g with { X = bench.g.X - 1 }));

            var low = Map(
                "#............#",
                "#...~~~~.....#",
                "#............#",
                "#.P........G.#",
                "##############");
            var under = Go(low.view, low.s, new StandAt(low.g), Items());
            T("从矮平台下面走过去", under.Status == SearchStatus.Complete && under.Path.All(e => e.Kind == EdgeKind.Walk), $"{under.Status} {Kinds(under)}");
            T("矮平台下面开得到", Replays(under, low.view, low.s));

            var top = Map(
                "#........#",
                "#..G.....#",
                "#..~P~...#",
                "##########");
            var climb = Go(top.view, top.s, new StandAt(top.g), Items());
            T("从平台里跳得上平台", climb.Status == SearchStatus.Complete && climb.Path.Any(e => e.Kind == EdgeKind.Jump), $"{climb.Status} {Kinds(climb)}");
            T("跳上平台开得到", Replays(climb, top.view, top.s));

            // 落下来会先停在平台上,这个姿态不能当落点
            var drop = Map(
                "#P......#",
                "###.....#",
                "#.......#",
                "#.......#",
                "#.......#",
                "#...~~..#",
                "#.......#",
                "#.......#",
                "#...G...#",
                "#########");
            var fall = Go(drop.view, drop.s, new StandAt(drop.g with { Y = drop.g.Y - 4 }), Items());
            T("下落停在平台上面", fall.Status == SearchStatus.Complete && fall.Path.Last().To.Tile.Y == drop.g.Y - 4, $"{fall.Status} {Kinds(fall)}");
        }

        static void MineUp()
        {
            var roof = LowRoof();
            var world = new GridOverlay(roof.view);
            var profile = new NavProfile { PickPower = 40 };
            var start = AnchorPose.OnGround(roof.s.X, roof.s.Y);
            var stock = Items(solid: 5);

            var up = Generated(WideContext(profile), start, world, stock).FirstOrDefault(e => e.Kind == EdgeKind.MineUp);
            T("头顶实心时能往上挖", up != null);
            if (up == null) return;
            T("先挖后垫", up.Edits.Length == 5 && up.Edits.Take(4).All(e => e.Kind == EditKind.Clear) && up.Edits[4].Kind == EditKind.Place, $"{up.Edits.Length}");
            T("升一行", up.To.Tile == new TilePos(roof.s.X, roof.s.Y - 1), $"{up.To}");
            T("用掉一块材料", !ResourceVector.Empty.Covers(up.Consumption), "");
            T("往上挖前置成立", up.PreconditionsHold(world, stock, profile));

            var body = new FakeBody(world, profile, roof.s);
            string one = Drive(body, new[] { up }, profile);
            T("往上挖开得到", one == null, one);
            T("往上挖到了上一行", body.State.FeetRow == roof.s.Y - 1 && body.TilesMined == 4 && body.BlocksPlaced == 1, $"row={body.State.FeetRow} mined={body.TilesMined} placed={body.BlocksPlaced}");

            T("没镐不往上挖", Generated(WideContext(new NavProfile()), start, world, stock).All(e => e.Kind != EdgeKind.MineUp));
            T("没材料不往上挖", Generated(WideContext(profile), start, world, ResourceVector.Empty).All(e => e.Kind != EdgeKind.MineUp));
            T("头顶空着是 PillarUp", Generated(WideContext(profile), start, world.With(roof.s.X, roof.s.Y - 3, NavCell.Air).With(roof.s.X + 1, roof.s.Y - 3, NavCell.Air)
                .With(roof.s.X, roof.s.Y - 4, NavCell.Air).With(roof.s.X + 1, roof.s.Y - 4, NavCell.Air), stock).Any(e => e.Kind == EdgeKind.PillarUp));
            T("挖不动就不往上挖", Generated(WideContext(profile), start,
                world.With(roof.s.X, roof.s.Y - 3, new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied | NavCellFlags.Unbreakable)), stock).All(e => e.Kind != EdgeKind.MineUp));

            var plan = RoutePlanner.Plan(roof.view, profile, start, new StandAt(new TilePos(roof.s.X, roof.s.Y - 3)), Items(solid: 20));
            T("连着往上挖搜得到", plan.Ready, $"{plan.Result.Status} exp={plan.Result.Expanded}");
            if (!plan.Ready) return;
            string climbed = Drive(new FakeBody(world, profile, roof.s), plan.Result.Path, profile);
            T("连着往上挖开得到", climbed == null, climbed);
        }

        // 实测 15:38 那局:目标 (3260,436) 在树下,搜 10 秒后报 map_incomplete;地下目标带着 236 块土搜到预算用完,报 no_route
        // 【冰上落地】(12-01 主播"冰太滑"):悬空的窄台子是冰时,带横速落上去刹车要滑 3~4 格。
        // 同一地形石头台子/冰台子各规划一次:冰台子选的跳必须过冰检查;关掉冰检查选的跳,在冰检查下至少有一条是滑出去的
        static void IceLanding()
        {
            const int width = 60, height = 30, floor = 22;
            NavCell Build(bool ice, int x, int y)
            {
                if (y >= floor && (x < 12 || y >= height - 2)) return new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 30);
                if (y == 18 && x >= 19 && x <= 20) return new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied | (ice ? NavCellFlags.Slippery : 0), 30);
                return NavCell.Air;
            }
            GridView Grid(bool ice) { var c = new NavCell[width * height]; for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) c[y * width + x] = Build(ice, x, y); return new GridView(0, 0, width, height, c); }
            var start = AnchorPose.OnGround(8, floor - 1);
            var goal = new StandAt(new TilePos(19, 17));
            var profile = new NavProfile();
            string Jumps(RoutePlan p) => string.Join(" ", p.Result.Path.Where(e => e.Jump != null).Select(e => $"({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y}) vx={e.Jump.LandVx:0.00} 冰停{e.Jump.IceDx}"));
            var iceView = Grid(true);
            var iced = RoutePlanner.Plan(iceView, profile, start, goal, ResourceVector.Empty);
            // 2 格宽的冰台子:从坑这边远跳上去,落地横速近 3,冰上要滑 3 格,哪条跳都停不住 —— 宁可报到不了,也不规划滑下去的路
            bool allFit = !iced.Ready || iced.Result.Path.Where(e => e.Jump != null).All(e => e.Jump.Check(new GridOverlay(iceView), e.From.Tile.X, e.From.Tile.Y) == JumpFit.Fits);
            T("冰台子上落地的跳都过冰检查(停不住就不出)", allFit, $"{iced.Result.Status} {Jumps(iced)}");
            JumpPrim.CheckIce = false;
            RoutePlan old;
            try { old = RoutePlanner.Plan(Grid(true), profile, start, goal, ResourceVector.Empty); }
            finally { JumpPrim.CheckIce = true; }
            bool oldSlides = old.Ready && old.Result.Path.Where(e => e.Jump != null).Any(e => e.Jump.Check(new GridOverlay(iceView), e.From.Tile.X, e.From.Tile.Y) == JumpFit.Blocked);
            T("不按冰算时选的跳在冰上会滑出", oldSlides, Jumps(old));
            Console.WriteLine($"  冰:{Jumps(iced)} | 不按冰:{Jumps(old)}");
        }

        static void PlannerGoals()
        {
            const int width = 50, height = 44, ground = 20, trunk = 30;
            var profile = new NavProfile { PickPower = 35, AxePower = 35 };
            var dirt = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 30);
            var cells = new NavCell[width * height];
            for (int row = ground; row < height; row++)
                for (int col = 0; col < width; col++)
                    cells[row * width + col] = dirt;
            for (int row = ground - 5; row < ground; row++)
                cells[row * width + trunk] = new NavCell(NavCellFlags.Occupied | NavCellFlags.Axe, 60);
            cells[ground * width + trunk] = new NavCell(dirt.Flags | NavCellFlags.Unbreakable);

            var view = new GridView(0, 0, width, height, cells);
            var world = new GridOverlay(view);
            var start = AnchorPose.OnGround(10, ground - 1);
            var materials = new NavMaterials();
            var stock = ResourceVector.From(new[]
            {
                new KeyValuePair<int, int>(materials.SolidItems.First(), 236),
                new KeyValuePair<int, int>(materials.RopeItem, 500)
            });

            var blocked = RoutePlanner.Plan(view, profile, start, new StandAt(new TilePos(trunk, ground)), stock);
            T("树下的目标不用搜", blocked.GoalBlocked && !blocked.Ready && blocked.Result.Expanded == 0, $"{blocked.Result.Status} exp={blocked.Result.Expanded}");
            T("提示这一列能站的脚行", blocked.StandRow == ground - 1, $"{blocked.StandRow}");

            var dug = RoutePlanner.Plan(view, profile, start, new StandAt(new TilePos(15, ground + 8)), stock);
            T("地下目标不用搜到预算用完", dug.Ready, $"{dug.Result.Status} exp={dug.Result.Expanded}");
            T("地下目标只挖不花材料", dug.Ready && dug.Result.Path.All(e => e.Consumption.Covers(ResourceVector.Empty) && ResourceVector.Empty.Covers(e.Consumption)), Kinds(dug.Result));

            // 地下有背景墙、土石混杂时挖法组合太多,挖过的格子不同就算不同标签的话预算不够用
            var rough = (NavCell[])cells.Clone();
            for (int row = ground - 3; row < height; row++)
                for (int col = 0; col < width; col++)
                {
                    ref var cell = ref rough[row * width + col];
                    cell = cell with { Flags = cell.Flags | NavCellFlags.Wall };
                    if (cell.MineTicks > 0 && (col * 7 + row * 13) % 3 == 0) cell = cell with { MineTicks = 45 };
                }
            var deep = RoutePlanner.Plan(new GridView(0, 0, width, height, rough), profile, start, new StandAt(new TilePos(25, ground + 19)), stock);
            T("土石混杂的深目标搜得到", deep.Ready, $"{deep.Result.Status} exp={deep.Result.Expanded}");
            T("深目标也不花材料", deep.Ready && deep.Result.Path.All(e => ResourceVector.Empty.Covers(e.Consumption)), Kinds(deep.Result));

            var bare = profile with { PickPower = 0, AxePower = 0 };
            var stuck = RoutePlanner.Plan(view, bare, start, new StandAt(new TilePos(15, ground + 8)), ResourceVector.Empty);
            T("到不了也给脚行提示", !stuck.Ready && !stuck.GoalBlocked && stuck.StandRow == ground - 1, $"{stuck.Result.Status} {stuck.StandRow}");

            // 实测 16:27 那局:挖到洞里之后回不去,回隧道、挖进洞顶、横穿岩壁全都预算用完
            var (caveView, caveStart) = CaveMine();
            foreach (var (name, target) in new[] { ("回上层隧道", new TilePos(30, 14)), ("挖进洞顶", new TilePos(62, 28)), ("横穿岩壁", new TilePos(82, 44)), ("站进洞顶岩石", new TilePos(65, 35)) })
            {
                var trip = RoutePlanner.Plan(caveView, profile, caveStart, new StandAt(target), stock);
                T($"洞里{name}搜得到", trip.Ready, $"{trip.Result.Status} exp={trip.Result.Expanded}");
                if (!trip.Ready) continue;
                string walked = Drive(new FakeBody(new GridOverlay(caveView), profile, caveStart.Tile), trip.Result.Path, profile);
                T($"洞里{name}开得到", walked == null, walked);
            }

            T("在地里往上找脚行", RoutePlanner.NearestStandRow(world, new TilePos(15, ground + 3), profile) == ground - 1);
            T("悬空往下找脚行", RoutePlanner.NearestStandRow(world, new TilePos(15, ground - 6), profile) == ground - 1);
            T("站得住就是原行", RoutePlanner.NearestStandRow(world, new TilePos(15, ground - 1), profile) == ground - 1);
        }

        // 实测 (3299,453) 是半砖:站上去脚低 8px,按平地算刚够到的落点其实撞在方块侧面,贴着掉下去
        static void HalfStart()
        {
            const int width = 40, height = 30, x = 15, y = 20;
            var profile = new NavProfile();
            var table = JumpTable.For(profile);
            var solid = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26);
            var cells = new NavCell[width * height];
            cells[(y + 1) * width + x] = cells[(y + 1) * width + x + 1] = solid with { Shape = TileShape.HalfBlock };
            cells[(y - 4) * width + x + 3] = solid;
            var view = new GridView(0, 0, width, height, cells);
            var world = new GridOverlay(view);
            var goal = new TilePos(x + 2, y - 5);

            T("半砖上脚是陷着的", JumpTable.DropAt(world, x, y, profile.BodyCols) == JumpTable.HalfDropPx);
            T("有一列整块就不陷", JumpTable.DropAt(world.With(x + 1, y + 1, solid), x, y, profile.BodyCols) == 0);
            T("半砖表的原语都从陷着的高度起跳",
                table.LowStart.Keys.All(k => table.LowStart.Get(k.Dx, k.Dy).All(j => j.StartDropPx == JumpTable.HalfDropPx)));

            var flat = table.Get(2, -5)[0];
            var tight = new NavEdge
            {
                Kind = EdgeKind.Jump,
                From = AnchorPose.OnGround(x, y),
                To = AnchorPose.OnGround(goal.X, goal.Y),
                Ticks = flat.Ticks,
                Jump = flat,
                JumpCol = x,
                BodyCols = profile.BodyCols,
                BodyRows = profile.BodyRows,
                Consumption = ResourceVector.Empty,
                Edits = Array.Empty<TileEdit>(),
                Require = Array.Empty<CellExpect>()
            };
            string bumped = Drive(new FakeBody(world, profile, new TilePos(x, y)), new[] { tight }, profile);
            T("平地原语从半砖起跳够不到", bumped != null, bumped ?? "开到了");
            T("站位不对前置不成立", !tight.PreconditionsHold(world, ResourceVector.Empty, profile));

            var plan = RoutePlanner.Plan(view, profile, AnchorPose.OnGround(x, y), new StandAt(goal), ResourceVector.Empty);
            var jump = plan.Result.Path?.FirstOrDefault(e => e.Jump != null);
            T("半砖起跳有路", plan.Ready && jump != null, plan.Result.Status.ToString());
            if (jump == null) return;
            T("半砖起跳用陷着的原语", jump.Jump.StartDropPx == JumpTable.HalfDropPx, $"hold={jump.Jump.HoldTicks}");
            string driven = Drive(new FakeBody(world, profile, new TilePos(x, y)), plan.Result.Path, profile);
            T("半砖起跳开得到", driven == null, driven);

            var filled = world.With(jump.From.Tile.X, y + 1, solid);
            T("脚下填实后原语作废", !jump.PreconditionsHold(filled, ResourceVector.Empty, profile));

            // 实测 (3363,431):右脚踩斜坡,左脚悬空,人陷进下一行 6px,往左脚下放方块原版不让放,进度一直是 0
            bool BridgesUnderFeet(TileShape shape)
            {
                var ground = new NavCell[width * height];
                for (int col = x + 1; col < width; col++) ground[(y + 1) * width + col] = solid;
                ground[(y + 1) * width + x + 1] = solid with { Shape = shape };
                var stock = ResourceVector.From(new[] { new KeyValuePair<int, int>(new NavMaterials().SolidItems.First(), 20) });
                var edges = Generated(WideContext(profile), AnchorPose.OnGround(x, y),
                    new GridOverlay(new GridView(0, 0, width, height, ground)), stock);
                return edges.Any(e => e.Kind == EdgeKind.Bridge && e.Edits.Any(d => d.Tile == new TilePos(x, y + 1)));
            }
            T("站在整块边上能往脚下搭", BridgesUnderFeet(TileShape.Full));
            T("陷在斜坡上不往脚下搭", !BridgesUnderFeet(TileShape.SlopeDownRight));
            T("陷在半砖上不往脚下搭", !BridgesUnderFeet(TileShape.HalfBlock));

            // 实测 (3347,563):站在半砖上贴着整格台阶,游戏迈不上去,StepUp 原地走 46 帧,重规划还是它
            GridView StepTerrain(TileShape under, TileShape lead)
            {
                var ground = new NavCell[width * height];
                ground[(y + 1) * width + x] = ground[(y + 1) * width + x + 1] = solid with { Shape = under };
                ground[y * width + x + 2] = solid with { Shape = lead };
                ground[(y + 1) * width + x + 2] = solid;
                return new GridView(0, 0, width, height, ground);
            }
            bool StepsUp(TileShape under, TileShape lead) =>
                Generated(WideContext(profile), AnchorPose.OnGround(x, y),
                    new GridOverlay(StepTerrain(under, lead)), ResourceVector.Empty).Any(e => e.Kind == EdgeKind.StepUp);
            T("整块上迈得上整格台阶", StepsUp(TileShape.Full, TileShape.Full));
            T("半砖上迈不上整格台阶", !StepsUp(TileShape.HalfBlock, TileShape.Full));
            T("半砖上迈得上半砖台阶", StepsUp(TileShape.HalfBlock, TileShape.HalfBlock));

            var stepTerrain = StepTerrain(TileShape.Full, TileShape.Full);
            var stepStart = AnchorPose.OnGround(x, y);
            var step = Generated(WideContext(profile), stepStart, new GridOverlay(stepTerrain), ResourceVector.Empty)
                .Single(e => e.Kind == EdgeKind.StepUp);
            var blockedBody = new BodyState(step.To.BodyBox(profile).Left, (y + 1) * 16f, 0, 0, true, true, y);
            var execution = new EdgeStep(step, null, blockedBody, profile, runEnd: step.To.Tile);
            var keys = new ExecKeys();
            T("贴住台阶未上升时继续按方向", execution.Tick(blockedBody, ref keys) == ExecStatus.Running && keys.Right);
            var status = ExecStatus.Running;
            for (int i = 0; i < 60 && status == ExecStatus.Running; i++)
                status = execution.Tick(blockedBody, ref keys);
            T("角色仍在原脚行时台阶失败而非完成", status == ExecStatus.Failed && execution.Why.StartsWith("stepup_blocked"));
            var fallback = RoutePlanner.Plan(stepTerrain, profile, stepStart, new StandAt(step.To.Tile), ResourceVector.Empty,
                noDig: true, blockedMoves: new HashSet<(EdgeKind, TilePos, TilePos)> { (step.Kind, step.From.Tile, step.To.Tile) });
            T("屏蔽卡住的台阶后用跳跃到同一目标", fallback.Ready && fallback.Result.Path.Any(e => e.Kind == EdgeKind.Jump)
                && fallback.Result.Path.All(e => e.Kind != EdgeKind.StepUp), fallback.Result.Status.ToString());

            // 实测 (3034,665):头顶是沙子,挖开身前一格沙子塌下来又填上,同一格跑了 7 趟
            var sand = solid with { Flags = solid.Flags | NavCellFlags.Falling };
            var pick = profile with { PickPower = 100 };
            NavEdge Tunnel(int stack, NavCell block)
            {
                var ground = new NavCell[width * height];
                for (int col = x; col < width; col++)
                {
                    ground[(y + 1) * width + col] = solid;
                    for (int row = y; row > y - 3 - stack; row--) ground[row * width + col] = col > x + 1 ? block : default;
                }
                return Generated(WideContext(pick), AnchorPose.OnGround(x, y),
                        new GridOverlay(new GridView(0, 0, width, height, ground)), ResourceVector.Empty)
                    .FirstOrDefault(e => e.Kind == EdgeKind.MineForward);
            }
            var through = Tunnel(2, sand);
            T("沙堆下横挖要先清头顶的沙子", through != null && through.TilesCleared == 5, $"{through?.TilesCleared}");
            T("沙堆从顶上往下挖", through != null && through.Edits[0].Tile == new TilePos(x + 2, y - 4)
                && through.Edits[1].Tile == new TilePos(x + 2, y - 3), through == null ? "" : through.Edits[0].Tile.ToString());
            var deep = Tunnel(9, sand);
            T("沙子堆得够不着时只挖身前,整根算进耗时", deep != null && deep.TilesCleared == 3 && deep.Ticks > Tunnel(2, solid).Ticks * 3,
                $"{deep?.TilesCleared} {deep?.Ticks}");
            T("石头不塌,不用清头顶", Tunnel(2, solid)?.TilesCleared == 3);

            // 房子的墙不挖。不挖就到不了时才开 DigBuilt
            var built = solid with { Flags = solid.Flags | NavCellFlags.Built };
            T("玩家盖的不横挖", Tunnel(0, built) == null);
            var hut = new NavCell[width * height];
            for (int col = 0; col < width; col++) hut[(y + 1) * width + col] = solid;
            for (int row = 0; row <= y; row++) hut[row * width + x + 4] = hut[row * width + x - 2] = built;
            var hutView = new GridView(0, 0, width, height, hut);
            var outHut = RoutePlanner.Plan(hutView, pick, AnchorPose.OnGround(x, y), new StandAt(new TilePos(x + 8, y)), ResourceVector.Empty);
            T("关在屋里时拆墙出去", outHut.Ready && outHut.Result.Path.Any(e => e.TilesCleared > 0), outHut.Result.Status.ToString());
            var noDig = RoutePlanner.Plan(hutView, pick, AnchorPose.OnGround(x, y), new StandAt(new TilePos(x + 8, y)), ResourceVector.Empty, default, false, true);
            T("noDig 宁可到不了也不挖", !noDig.Ready, noDig.Result.Status.ToString());
            var noMine = RoutePlanner.Plan(hutView, pick, AnchorPose.OnGround(x, y), new StandAt(new TilePos(x + 8, y)), ResourceVector.Empty, default, false, false, true);
            T("noMine 也不挖", !noMine.Result.Path.Any(e => e.TilesCleared > 0), noMine.Result.Status.ToString());
        }

        // 一条原语单独验证:起跳点脚下一小段实心,落点铺一长条平台。原语在这张图上不成立就跳过
        static string FlyPrim(JumpPrim prim, NavProfile profile, out bool skipped)
        {
            const int width = 90, height = 44, x = 40, y = 22;
            var cells = new NavCell[width * height];
            var solid = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26);
            var plat = new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied, 10);
            var ground = prim.StartDropPx == 0 ? solid : solid with { Shape = TileShape.HalfBlock };

            int landRow = y + prim.Dy + 1;
            for (int col = Math.Max(0, x + prim.Dx - 14); col < Math.Min(width, x + prim.Dx + 16); col++)
                cells[landRow * width + col] = plat;
            int first = Math.Min(x, x - prim.Steer * prim.RunUpTiles), last = Math.Max(x, x - prim.Steer * prim.RunUpTiles) + 1;
            for (int col = first; col <= last; col++) cells[(y + 1) * width + col] = ground;

            var world = new GridOverlay(new GridView(0, 0, width, height, cells));
            skipped = !prim.Fits(world, x, y);
            if (skipped) return null;

            var edge = new NavEdge
            {
                Kind = EdgeKind.Jump,
                From = AnchorPose.OnGround(x, y),
                To = AnchorPose.OnGround(x + prim.Dx, y + prim.Dy),
                Ticks = prim.Ticks,
                Jump = prim,
                JumpCol = x,
                BodyCols = profile.BodyCols,
                BodyRows = profile.BodyRows
            };
            return Drive(new FakeBody(world, profile, new TilePos(x, y)), new[] { edge }, profile);
        }

        static void Exec(List<Scenario> scenes)
        {
            // 没实现的动作一律不动
            foreach (var kind in Enum.GetValues<EdgeKind>().Where(k => !EdgeExecs.Supported.Contains(k)))
            {
                var keys = default(ExecKeys);
                var exec = EdgeExecs.For(new NavEdge { Kind = kind });
                exec.Begin(new NavEdge { Kind = kind }, null, default, new NavProfile());
                T($"{kind} 返回 NotSupported", exec.Tick(default, ref keys) == ExecStatus.NotSupported && !keys.Left && !keys.Right && !keys.Jump && !keys.Down, "");
            }
            T("所有边种都有执行器", Enum.GetValues<EdgeKind>().All(EdgeExecs.Supported.Contains), "");
            T("EdgeStep 把 NotSupported 传出来", new EdgeStep(new NavEdge { Kind = (EdgeKind)200 }, null, default, new NavProfile()) is var unsupported
                && Press(unsupported) == ExecStatus.NotSupported, "");

            // 跳跃表的每条原语都要按记录的键落到记录的位置
            var profile = new NavProfile();
            var table = JumpTable.For(profile);
            int flown = 0, skippedPrims = 0;
            var misses = new List<string>();
            foreach (var sheet in new[] { table, table.LowStart })
            {
                foreach (var (dx, dy) in sheet.Keys)
                {
                    foreach (var prim in sheet.Get(dx, dy))
                    {
                        var miss = FlyPrim(prim, profile, out bool skipped);
                        if (skipped) { skippedPrims++; continue; }
                        flown++;
                        if (miss != null) misses.Add($"({dx},{dy}) low={prim.StartDropPx} hold={prim.HoldTicks} steer={prim.Steer} delay={prim.SteerDelay} run={prim.RunUpTiles}: {miss}");
                    }
                }
            }
            Console.WriteLine($"  原语:飞了 {flown} 条,跳过 {skippedPrims} 条,没落准 {misses.Count} 条");
            foreach (var miss in misses.Take(6)) Console.WriteLine("  " + miss);
            T("原语覆盖够多", flown > 150, $"{flown}");
            T("每条原语都落准", misses.Count == 0, $"{misses.Count}");

            // 场景全程:只用实现了的动作规划,再逐边开过去
            int driven = 0, planned = 0;
            var wrecks = new List<string>();
            var used = new HashSet<EdgeKind>();
            foreach (var scene in scenes)
            {
                var plan = RoutePlanner.Plan(scene.View, scene.Profile, AnchorPose.OnGround(scene.Start.X, scene.Start.Y),
                    new StandAt(scene.Goal), scene.Stock);
                if (!plan.Ready) continue;
                planned++;
                T($"{scene.Name} 路线只含已实现动作", plan.Result.Path.All(e => EdgeExecs.Supported.Contains(e.Kind)), Kinds(plan.Result));
                used.UnionWith(plan.Result.Path.Select(e => e.Kind));

                var body = new FakeBody(new GridOverlay(scene.View), scene.Profile, scene.Start);
                var wreck = Drive(body, plan.Result.Path, scene.Profile);
                if (wreck != null) { wrecks.Add($"{scene.Name}: {wreck}"); continue; }
                driven++;
                var end = plan.Result.End.Tile;
                T($"{scene.Name} 开到终点", body.State.FeetRow == end.Y && MathF.Abs(body.X - (end.X * 16 + 6)) <= 2f,
                    $"x={body.X:0.0} row={body.State.FeetRow} 终点=({end.X},{end.Y})");
            }
            Console.WriteLine($"  场景:{planned} 个有路,开完 {driven} 个,用到 {string.Join(",", used.OrderBy(k => k))}");
            foreach (var wreck in wrecks.Take(6)) Console.WriteLine("  " + wreck);
            T("场景全程开完", wrecks.Count == 0, $"{wrecks.Count}");
            T("基础动作都开过", new[] { EdgeKind.Walk, EdgeKind.Jump, EdgeKind.Fall, EdgeKind.Drop }.All(used.Contains), string.Join(",", used));
            T("绳边都开过", new[] { EdgeKind.RopeDown }.All(used.Contains), string.Join(",", used));
            T("垫方块都开过", new[] { EdgeKind.Bridge, EdgeKind.PillarUp }.All(used.Contains), string.Join(",", used));
            T("场景里开过挖台阶", used.Contains(EdgeKind.MineStairUp), string.Join(",", used));

            // 走到半路多了一堵墙:卡住要报出来,不能一直顶着
            var hall = Raw("##############", "#............#", "#............#", "#............#", "#.P........G.#", "##############");
            var route = Go(hall.view, hall.s, new StandAt(hall.g), Items());
            var walled = new GridOverlay(hall.view);
            for (int row = 2; row <= 4; row++) walled = walled.With(7, row, new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26));
            var blocked = Drive(new FakeBody(walled, new NavProfile(), hall.s), route.Path, new NavProfile());
            T("撞墙报卡住", blocked != null && blocked.Contains("stuck"), blocked ?? "没报");

            // 落差里多了一块平台:人停在半路,报落错行
            var shaft = Map(Pit(10));
            var fell = Go(shaft.view, shaft.s, new StandAt(shaft.g), Items());
            var fall = fell.Path.First(e => e.Kind == EdgeKind.Fall);
            var ledged = new GridOverlay(shaft.view)
                .With(fall.To.Tile.X, fall.From.Tile.Y + 4, new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied, 10))
                .With(fall.To.Tile.X + 1, fall.From.Tile.Y + 4, new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied, 10));
            var caught = Drive(new FakeBody(ledged, new NavProfile(), fall.From.Tile), new[] { fall }, new NavProfile());
            T("半路被接住报落错行", caught != null && caught.Contains("landed_row"), caught ?? "没报");

            Landing();

            // 白名单:绳路线不许进计划,而且穷尽不能算证明;放开后告诉调用方缺什么
            var pit = Map(Pit(30));
            var filtered = LabelSearch.Run(new SearchRequest
            {
                View = pit.view,
                Profile = new NavProfile(),
                Start = AnchorPose.OnGround(pit.s.X, pit.s.Y),
                Goal = new StandAt(pit.g),
                Stock = Items(rope: 40),
                Policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(40, 40), DominanceMode.ExactEdits),
                Envelope = new NavEnvelope(-10, 80),
                AllowedEdges = new HashSet<EdgeKind> { EdgeKind.Walk, EdgeKind.StepUp, EdgeKind.Jump, EdgeKind.Fall, EdgeKind.Drop },
                BuildTowardGoalOnly = false
            });
            T("白名单挡掉绳路线", filtered.Status != SearchStatus.Complete && filtered.Restricted && !filtered.IsProof,
                $"{filtered.Status} restricted={filtered.Restricted} proof={filtered.IsProof}");
            var withRope = RoutePlanner.Plan(pit.view, new NavProfile(), AnchorPose.OnGround(pit.s.X, pit.s.Y), new StandAt(pit.g), Items(rope: 40));
            T("身上有绳就铺绳下去", withRope.Ready && withRope.Result.Path.Any(e => e.Kind == EdgeKind.RopeDown), Kinds(withRope.Result));
            var noRope = RoutePlanner.Plan(pit.view, new NavProfile { PickPower = 35 }, AnchorPose.OnGround(pit.s.X, pit.s.Y), new StandAt(pit.g), Items());
            T("没绳有镐就挖下去", noRope.Ready && noRope.Result.Path.Any(e => e.Kind.ToString().StartsWith("Mine")), Kinds(noRope.Result));
            var bareHands = RoutePlanner.Plan(pit.view, new NavProfile(), AnchorPose.OnGround(pit.s.X, pit.s.Y), new StandAt(pit.g), Items());
            T("什么都没有就到不了", !bareHands.Ready && bareHands.Needs.Count == 0, $"{bareHands.Result.Status}");

            RopeRoutes();
        }

        // 绳的几种走法各开一遍。绳的摆法都按游戏里的几何:站着时头顶上一格是绳才抓得到
        static void RopeRoutes()
        {
            // 井比安全摔落高度深,跳不下去,只能走绳
            var shaft = new List<string>
            {
                "##############",
                "#....r.......#",
                "#....r.......#",
                "#....r.......#",
                "#.P..r.......#",
                "#####r.#######"
            };
            shaft.AddRange(Enumerable.Repeat("####.r..######", 24));
            shaft.Add("####.r.G######");
            shaft.Add("##############");
            var climbed = RopeRun("现成长绳下到坑底", Items(), shaft.ToArray());
            T("下坑走的是现成的绳", climbed != null && climbed.Any(e => e.Kind == EdgeKind.RopeGrab) && climbed.Any(e => e.Kind == EdgeKind.RopeClimb),
                climbed == null ? "没路" : string.Join(",", climbed.Select(e => e.Kind)));

            var up = RopeRun("顺现成的绳爬上平台", Items(),
                "##############",
                "#............#",
                "#............#",
                "#............#",
                "#...r..G.....#",
                "#...r######..#",
                "#...r#.......#",
                "#...r#.......#",
                "#...r#.......#",
                "#...r#.......#",
                "#...r#.......#",
                "#.P.r#.......#",
                "##############");
            T("上平台走的是现成的绳", up != null && up.Any(e => e.Kind == EdgeKind.RopeExit), up == null ? "没路" : string.Join(",", up.Select(e => e.Kind)));

            var built = RopeRun("铺绳爬上崖", Items(rope: 30),
                "##############",
                "#............#",
                "#............#",
                "#............#",
                "#.......G....#",
                "#.....########",
                "#.....########",
                "#.....########",
                "#.....########",
                "#.....########",
                "#.....########",
                "#.P...########",
                "##############");
            T("崖上走的是 RopeUp", built != null && built.Any(e => e.Kind == EdgeKind.RopeUp), built == null ? "没路" : string.Join(",", built.Select(e => e.Kind)));

            // 实测 (3383,455):平台下面挂着绳,穿平台时一路按 Down 会被绳抓住,挂在半空
            var past = RopeRun("穿平台经过绳列", Items(),
                "##############",
                "#............#",
                "#............#",
                "#...P........#",
                "#~~~~~~~~~~~~#",
                "#...r........#",
                "#...r........#",
                "#...r........#",
                "#...r........#",
                "#...r........#",
                "#.G..........#",
                "##############");
            T("穿平台走的是 Drop", past != null && past.Any(e => e.Kind == EdgeKind.Drop), past == null ? "没路" : string.Join(",", past.Select(e => e.Kind)));

            // 实测 (3531,479):爬柱留下一竖条平台,中途松 Down 就被下一层接住,一次只下一行,重规划用完就失败
            var stacked = RopeRun("连着穿竖排平台", Items(),
                "##############",
                "#............#",
                "#............#",
                "#...P........#",
                "####~~########",
                "####.~########",
                "####.~########",
                "####.~########",
                "####..########",
                "####..########",
                "####..########",
                "####.G########",
                "##############");
            T("竖排平台一次穿到底", stacked != null && stacked.Count(e => e.Kind == EdgeKind.Drop) == 1, stacked == null ? "没路" : string.Join(",", stacked.Select(e => e.Kind)));

            // 绳顶贴在平台下面:井比安全摔落深,只能穿平台抓绳下去
            var mouth = new List<string>
            {
                "##############",
                "#............#",
                "#............#",
                "#............#",
                "#.P..........#",
                "####~~########",
                "####r.########"
            };
            mouth.AddRange(Enumerable.Repeat("####r.########", 26));
            mouth.Add("####.G########");
            mouth.Add("##############");
            var dropped = RopeRun("穿平台抓绳下井", Items(), mouth.ToArray());
            T("下井走的是穿平台抓绳", dropped != null && dropped.Any(e => e.Kind == EdgeKind.RopeGrab && e.To.Tile.Y > e.From.Tile.Y),
                dropped == null ? "没路" : string.Join(",", dropped.Select(e => e.Kind)));

            // 半路有台阶,一根绳要越过它直接到顶
            var ledged = RopeRun("铺绳越过半路的台阶", Items(rope: 30),
                "##############",
                "#............#",
                "#............#",
                "#............#",
                "#............#",
                "#............#",
                "#.......G....#",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.P..####...##",
                "#######.....##",
                "##############");
            T("越过台阶走的是 RopeUp", ledged != null && ledged.Any(e => e.Kind == EdgeKind.RopeUp), ledged == null ? "没路" : string.Join(",", ledged.Select(e => e.Kind)));

            // 绳只铺缺的那段,上面接着用现成的
            var joined = RopeRun("铺绳接上已有的绳", Items(rope: 30),
                "##############",
                "#....r.......#",
                "#....r.......#",
                "#....r.......#",
                "#....r.......#",
                "#....r.G.....#",
                "#....r########",
                "#....r########",
                "#.....########",
                "#.....########",
                "#.....########",
                "#.....########",
                "#.....########",
                "#.P...########",
                "##############");
            // 崖太高一跳上不去,贴着崖壁放一块当垫脚
            var stepped = RopeRun("贴崖放块再跳", Items(plat: 6),
                "##############",
                "#............#",
                "#............#",
                "#............#",
                "#............#",
                "#............#",
                "#.......G....#",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.P.....######",
                "##############");
            T("贴崖走的是 PlaceJump", stepped != null && stepped.Any(e => e.Kind == EdgeKind.PlaceJump),
                stepped == null ? "没路" : string.Join(",", stepped.Select(e => e.Kind)));

            MineCases();

            var joint = joined?.FirstOrDefault(e => e.Kind == EdgeKind.RopeUp);
            T("接绳只花缺的那段", joint != null && joint.Edits.Length < joint.From.Tile.Y - joint.To.Tile.Y + 4, joint == null ? "没走 RopeUp" : $"{joint.Edits.Length} 根");
        }

        // # 的挖掘耗时远大于走路,进度要跟着时间走才不会被判卡住
        static void MineCases()
        {
            var pick = new NavProfile { PickPower = 35 };
            var tunnel = RopeRun("横着挖穿", Items(),
                pick,
                "##############",
                "#.....###....#",
                "#.....###....#",
                "#.P...###..G.#",
                "##############");
            T("横挖走的是 MineForward", tunnel != null && tunnel.Any(e => e.Kind == EdgeKind.MineForward),
                tunnel == null ? "没路" : string.Join(",", tunnel.Select(e => e.Kind)));

            var down = RopeRun("往下挖", Items(),
                pick,
                "############",
                "#..........#",
                "#..........#",
                "#..P.......#",
                "############",
                "####......##",
                "####......##",
                "####.G....##",
                "############");
            // 11-08 起地板下面是空腔时走"挖开脚下掉下去"(带挖格的 Fall,EdgeGen.MineDropIn),比一格格 MineDown 短
            T("下挖走的是 MineDown 或挖开脚下下落", down != null && down.Any(e => e.Kind == EdgeKind.MineDown || e.Kind == EdgeKind.Fall && e.Edits.Length > 0),
                down == null ? "没路" : string.Join(",", down.Select(e => e.Kind)));
        }

        static IReadOnlyList<NavEdge> RopeRun(string name, ResourceVector stock, params string[] rows) =>
            RopeRun(name, stock, new NavProfile(), rows);

        static IReadOnlyList<NavEdge> RopeRun(string name, ResourceVector stock, NavProfile profile, params string[] rows)
        {
            var map = Raw(rows);
            var plan = RoutePlanner.Plan(map.view, profile, AnchorPose.OnGround(map.s.X, map.s.Y), new StandAt(map.g), stock);
            if (!plan.Ready)
            {
                T($"{name} 有路", false, $"{plan.Result.Status} needs={string.Join(",", plan.Needs)}");
                return null;
            }

            var body = new FakeBody(new GridOverlay(map.view), profile, map.s);
            var wreck = Drive(body, plan.Result.Path, profile);
            var end = plan.Result.End.Tile;
            T($"{name} 开到终点", wreck == null && body.State.FeetRow == end.Y && !body.OnRope, wreck ?? $"row={body.State.FeetRow} rope={body.OnRope}");
            return plan.Result.Path;
        }

        // 这几种落地现场是进游戏才碰到的,物理桩算不出来,直接喂状态
        static void Landing()
        {
            var profile = new NavProfile();
            float Left(int col) => col * 16 + (profile.BodyCols * 16 - profile.WidthPx) / 2f;
            BodyState At(float left, int row, float vx = 0f, bool grounded = true) =>
                new(left, (row + 1) * 16f, vx, grounded ? 0f : 1f, grounded, true, row);
            ExecStatus Tick(EdgeStep step, BodyState body, out ExecKeys keys)
            {
                keys = default;
                return step.Tick(body, ref keys);
            }

            var walk = new NavEdge { Kind = EdgeKind.Walk, From = AnchorPose.OnGround(8, 13), To = AnchorPose.OnGround(7, 13), Ticks = 6 };

            // 实测沙尘暴里 (2904,369):Vx 一直 0.04~0.08,起跳前等站稳等到被判卡住
            T("没风还按原来的判据", !Steering.Settled(Left(9), At(Left(9) + 3f, 13, -0.08f)), "");
            T("风里漂着也算站稳", Steering.Settled(Left(9), At(Left(9) + 3f, 13, -0.08f) with { Windy = true }), "");
            T("风里跑着不算站稳", !Steering.Settled(Left(9), At(Left(9) + 3f, 13, -1f) with { Windy = true }), "");

            // 11-14 冰面:往目标跑 3px/帧。普通地面松手滑 22px;冰上(减速 0.02)松手要滑 225px,反向按(减速+加速 ≈0.076)约 59px 停住。
            // 所以冰上 100px 外先松手滑,进了 59px 再反向刹
            var iceKeys = default(ExecKeys);
            Steering.Toward(Left(9), At(Left(9) - 100f, 13, 3f), ref iceKeys);
            T("普通地面离 100px 还接着跑", iceKeys.Right && !iceKeys.Left, $"L={iceKeys.Left} R={iceKeys.Right}");
            iceKeys = default;
            Steering.Toward(Left(9), At(Left(9) - 100f, 13, 3f) with { IceSlowdown = 0.02f }, ref iceKeys);
            T("冰上离 100px 松手滑", !iceKeys.Left && !iceKeys.Right, $"L={iceKeys.Left} R={iceKeys.Right}");
            iceKeys = default;
            Steering.Toward(Left(9), At(Left(9) - 50f, 13, 3f) with { IceSlowdown = 0.02f }, ref iceKeys);
            T("冰上离 50px 反向刹", iceKeys.Left && !iceKeys.Right, $"L={iceKeys.Left} R={iceKeys.Right}");
            iceKeys = default;
            Steering.RunToward(Left(9), At(Left(9) - 50f, 13, 3f) with { IceSlowdown = 0.02f }, new NavProfile(), ref iceKeys);
            T("冰上 RunToward 到刹车距离反向按", iceKeys.Left && !iceKeys.Right, $"L={iceKeys.Left} R={iceKeys.Right}");
            iceKeys = default;
            Steering.RunToward(Left(9), At(Left(9) - 50f, 13, 0.2f) with { IceSlowdown = 0.02f }, new NavProfile(), ref iceKeys);
            T("冰上 RunToward 刹慢了松手", !iceKeys.Left, $"L={iceKeys.Left} R={iceKeys.Right}");
            // 11-14 强风(原版 HorizontalMovement 末尾):逆风空中按着键每帧被推 0.072,顺风不加速,站着不按被推到 w 为止
            float wBig = -0.06f * 1.37f;
            T("逆风空中按键推 0.072", MathF.Abs(JumpTable.ApplyWind(2f, wBig, true, true) - (2f - 0.072f)) < 1e-4, $"{JumpTable.ApplyWind(2f, wBig, true, true)}");
            T("顺风不加速", JumpTable.ApplyWind(-2f, wBig, true, true) == -2f, $"{JumpTable.ApplyWind(-2f, wBig, true, true)}");
            T("站着被推到 w 为止", MathF.Abs(JumpTable.ApplyWind(0f, wBig, false, false) - wBig) < 1e-4, $"{JumpTable.ApplyWind(0f, wBig, false, false)}");
            T("没风不动", JumpTable.ApplyWind(1.3f, 0f, true, true) == 1.3f, "");

            // 一整段平路:第一条边就按整段终点算刹车(3 条边 = 46px 外已经要刹)
            var icePath = Enumerable.Range(0, 3).Select(i => new NavEdge { Kind = EdgeKind.Walk, From = AnchorPose.OnGround(9 + i, 13), To = AnchorPose.OnGround(10 + i, 13), Ticks = 5 }).ToList();
            T("平路整段的终点", EdgeExecs.RunEnd(icePath, 0) is { } re && re.X == 12, $"{EdgeExecs.RunEnd(icePath, 0)}");
            var iceRun = new EdgeStep(icePath[0], icePath[1], At(Left(9), 13, 3.1f), new NavProfile(), runEnd: EdgeExecs.RunEnd(icePath, 0));
            iceKeys = default;
            iceRun.Tick(At(Left(9) + 2f, 13, 3.1f) with { IceSlowdown = 0.02f }, ref iceKeys);
            T("冰上整段第一条边就刹", iceKeys.Left && !iceKeys.Right, $"L={iceKeys.Left} R={iceKeys.Right}");

            // 实测 (3069,450) 的斜坡角:Vy 是 0,脚在起点和落点之间,下一 tick 接着掉
            var fall = new NavEdge { Kind = EdgeKind.Fall, From = AnchorPose.OnGround(10, 10), To = AnchorPose.OnGround(8, 13), Ticks = 15 };
            var falling = new EdgeStep(fall, walk, At(Left(10), 10), profile);
            T("坡角上短暂落地不算落错行", Tick(falling, At(Left(9) + 8, 11, -1.7f), out _) == ExecStatus.Running, falling.Why);
            Tick(falling, At(Left(9), 12, -1.7f, grounded: false), out _);
            T("掉到目标行才算完成", Tick(falling, At(Left(8) + 6, 13, -1.7f), out _) == ExecStatus.Done, falling.Why);

            var rest = new EdgeStep(fall, walk, At(Left(10), 10), profile);
            var stopped = ExecStatus.Running;
            for (int tick = 0; tick < 8 && stopped == ExecStatus.Running; tick++) stopped = Tick(rest, At(Left(9), 11), out _);
            T("停在别的行才报落错", stopped == ExecStatus.Failed && rest.Why.Contains("landed_row"), rest.Why);

            var far = new EdgeStep(fall, walk, At(Left(10), 10), profile);
            T("落到目标行但离太远先走过去", Tick(far, At(Left(8) + 20, 13, -1f), out var farKeys) == ExecStatus.Running && farKeys.Left, far.Why);

            // 实测:落在 LandDx,离 Dx 还差 20px,后面接同向 Walk
            var prim = new JumpPrim { Dx = -6, Dy = 2, LandDx = -5, HoldTicks = 4, Steer = -1, SteerTicks = 10, Ticks = 30 };
            var jump = new NavEdge { Kind = EdgeKind.Jump, From = AnchorPose.OnGround(20, 10), To = AnchorPose.OnGround(14, 12), Ticks = 30, Jump = prim };
            var onward = new NavEdge { Kind = EdgeKind.Walk, From = AnchorPose.OnGround(14, 12), To = AnchorPose.OnGround(13, 12), Ticks = 6 };

            EdgeStep Flown()
            {
                var step = new EdgeStep(jump, onward, At(Left(20), 10), profile);
                Tick(step, At(Left(20), 10), out _);
                for (int tick = 0; tick < 6; tick++) Tick(step, At(Left(18), 9, -3f, grounded: false), out _);
                return step;
            }

            var shortLand = Flown();
            T("落点没到目标列不交接", Tick(shortLand, At(Left(14) + 20, 12, -3f), out var shortKeys) == ExecStatus.Running && shortKeys.Left, shortLand.Why);
            T("跑到位才交接", Tick(shortLand, At(Left(14) + 3, 12, -3f), out _) == ExecStatus.Done, shortLand.Why);
            T("落地误差进日志", shortLand.Why.Contains("落地误差"), shortLand.Why);

            // 11-23:下一条接着往同方向走时,往前 DashLeadPx(24px)以内直接交接不走回来;再远才回
            var nearOver = Flown();
            T("往前冲 20px 内接着走", Tick(nearOver, At(Left(14) - 20, 12, -1f), out _) == ExecStatus.Done, nearOver.Why);
            var longLand = Flown();
            T("过头太多要回来", Tick(longLand, At(Left(14) - 30, 12, -1f), out var backKeys) == ExecStatus.Running && backKeys.Right, longLand.Why);

            var wrongRow = Flown();
            var landed = ExecStatus.Running;
            for (int tick = 0; tick < 8 && landed == ExecStatus.Running; tick++) landed = Tick(wrongRow, At(Left(16), 11), out _);
            T("跳跃停在别的行报落错", landed == ExecStatus.Failed && wrongRow.Why.Contains("landed_row"), wrongRow.Why);

            // 实测 (3384,469) 的斜坡:站在上面按上键抓不住绳,要跳起来抓
            var grab = new NavEdge { Kind = EdgeKind.RopeGrab, From = AnchorPose.OnGround(10, 10), To = AnchorPose.OnRope(11, 10, RopeSide.Center), Ticks = 8 };
            var grabbing = new EdgeStep(grab, null, At(Left(10), 10), profile);
            bool hopped = false, pressedTogether = false;
            for (int tick = 0; tick < 12 && !hopped; tick++)
            {
                Tick(grabbing, At(Left(10), 10), out var grabKeys);
                hopped = grabKeys.Jump;
                pressedTogether = grabKeys.Jump && grabKeys.Up;
            }
            T("地上抓不住就跳起来抓", hopped && !pressedTogether, $"hopped={hopped} together={pressedTogether}");
            T("空中按上键抓绳", Tick(grabbing, At(Left(10), 9, 0f, grounded: false), out var airKeys) == ExecStatus.Running && airKeys.Up && !airKeys.Jump, "");
            T("抓住就完成", Tick(grabbing, new BodyState(Left(11), 176f, 0f, 0f, false, true, 10, true), out _) == ExecStatus.Done, grabbing.Why);
        }

        static ExecStatus Press(EdgeStep step)
        {
            var keys = default(ExecKeys);
            return step.Tick(default, ref keys);
        }

        static readonly (string Name, NavCell Cell)[] Changes =
        {
            ("空气", NavCell.Air),
            ("未知", NavCell.Unknown),
            ("实心", new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26)),
            ("平台", new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied, 10)),
            ("绳", new NavCell(NavCellFlags.Rope | NavCellFlags.Occupied, 5)),
            ("水", new NavCell(NavCellFlags.Water, 0, 255)),
            ("岩浆", new NavCell(NavCellFlags.Lava, 0, 255)),
            ("尖刺", new NavCell(NavCellFlags.Hazard | NavCellFlags.Occupied)),
            ("挖不动", new NavCell(NavCellFlags.Solid | NavCellFlags.Unbreakable | NavCellFlags.Occupied))
        };

        // 把任何规则都能看成读远处格子的情况:实测后的放置规则就算读别的格,依赖集也不用跟着改
        sealed class FarAnchorRules : IPlacementRules
        {
            public PlacementVerdict Check(in PlacementQuery query, in GridOverlay world, NavProfile profile) =>
                world[query.Target.X + 7, query.Target.Y + 3].Has(NavCellFlags.Solid) ? PlacementVerdict.Ready : PlacementVerdict.NeedSupport;
        }

        static EdgeGenContext WideContext(NavProfile profile) => new()
        {
            Profile = profile,
            Jumps = JumpTable.For(profile),
            Envelope = new NavEnvelope(-100000, 100000)
        };

        static List<NavEdge> Generated(EdgeGenContext context, AnchorPose pose, in GridOverlay world, ResourceVector stock)
        {
            var edges = new List<NavEdge>();
            new EdgeGen(context).Expand(pose, world, stock, edges);
            return edges;
        }

        sealed record Sampled(NavEdge Edge, GridOverlay World, ResourceVector Stock, EdgeGenContext Context);

        // 所有路线边,加上路线沿途每种类型若干条没走的边。放在哪一步的世界和库存里就在哪一步验证
        static List<Sampled> EdgeSample(List<Scenario> scenes, int offRoutePerKind)
        {
            var sample = new List<Sampled>();
            var config = new RunConfig(PriceTableCost.Mid, 12, 24);
            foreach (var scene in scenes)
            {
                var context = WideContext(scene.Profile);
                var kept = new Dictionary<EdgeKind, int>();
                var world = new GridOverlay(scene.View);
                var stock = scene.Stock;
                foreach (var edge in Harness.RunScene(scene, config).Run.Path)
                {
                    sample.Add(new Sampled(edge, world, stock, context));
                    foreach (var other in Generated(context, edge.From, world, stock))
                    {
                        int seen = kept.GetValueOrDefault(other.Kind);
                        if (seen >= offRoutePerKind) continue;
                        kept[other.Kind] = seen + 1;
                        sample.Add(new Sampled(other, world, stock, context));
                    }
                    world = edge.Apply(world);
                    if (stock.TryTake(edge.Consumption, out var left)) stock = left;
                }
            }
            sample.AddRange(RareEdges());
            return sample;
        }

        // 场景路线碰不到的边:脚下铺绳、已有绳上的动作、绳底松手、挖目标格
        static IEnumerable<Sampled> RareEdges()
        {
            var well = Raw(
                "##############",
                "#............#",
                "#............#",
                "#............#",
                "#............#",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.......######",
                "#.....P.######",
                "##############");
            var context = WideContext(new NavProfile { PickPower = 40 }) with { MineTarget = new TilePos(8, 10) };
            var world = new GridOverlay(well.view);
            var stock = Items(rope: 40);
            var start = AnchorPose.OnGround(well.s.X, well.s.Y);
            var ground = Generated(context, start, world, stock);
            foreach (var edge in ground) yield return new Sampled(edge, world, stock, context);

            var roped = ground.First(e => e.Kind == EdgeKind.RopeUp).Apply(world);
            foreach (var grab in Generated(context, start, roped, stock).Where(e => e.Kind == EdgeKind.RopeGrab))
                foreach (var edge in Generated(context, grab.To, roped, stock).Append(grab))
                    yield return new Sampled(edge, roped, stock, context);

            var roof = LowRoof();
            var roofWorld = new GridOverlay(roof.view);
            var roofStock = Items(solid: 5);
            foreach (var edge in Generated(context, AnchorPose.OnGround(roof.s.X, roof.s.Y), roofWorld, roofStock).Where(e => e.Kind == EdgeKind.MineUp))
                yield return new Sampled(edge, roofWorld, roofStock, context);

            var hanging = Raw(
                "############",
                "#....r.....#",
                "#....r.....#",
                "#....r.....#",
                "#....r.....#",
                "#....r.....#",
                "#....r.....#",
                "#..........#",
                "#..........#",
                "#..........#",
                "#..........#",
                "#..........#",
                "############");
            var free = new GridOverlay(hanging.view);
            foreach (var edge in Generated(context, AnchorPose.OnRope(5, 9, RopeSide.Center), free, stock))
                yield return new Sampled(edge, free, stock, context);

            // 绳顶贴在平台下面、半路接已有的绳
            var mouth = Raw(
                "############",
                "#..........#",
                "#..........#",
                "#..........#",
                "#.P........#",
                "##~~########",
                "##r.########",
                "##r.########",
                "##r.########",
                "##r.########",
                "##r.########",
                "############");
            var platform = new GridOverlay(mouth.view);
            foreach (var edge in Generated(context, AnchorPose.OnGround(2, 4), platform, stock).Where(e => e.Kind == EdgeKind.RopeGrab))
                yield return new Sampled(edge, platform, stock, context);

            var rejoin = Raw(
                "##############",
                "#....r.......#",
                "#....r.......#",
                "#....r.......#",
                "#....r.......#",
                "#....r.......#",
                "#....r########",
                "#....r########",
                "#.....########",
                "#.....########",
                "#.....########",
                "#...P.########",
                "##############");
            var partial = new GridOverlay(rejoin.view);
            foreach (var edge in Generated(context, AnchorPose.OnGround(rejoin.s.X, rejoin.s.Y), partial, stock).Where(e => e.Kind == EdgeKind.RopeUp))
                yield return new Sampled(edge, partial, stock, context);
        }

        // 施工边看到不到得了同一处,铺绳看是不是同一根绳,不施工的动作必须还是这个动作
        static bool StillOffered(NavEdge offered, NavEdge edge)
        {
            if (offered.To == edge.To) return offered.Kind == edge.Kind || edge.Edits.Length > 0;
            return edge.Kind is EdgeKind.RopeDown or EdgeKind.RopeUp && offered.Kind == edge.Kind
                && offered.Edits[0].Tile == edge.Edits[0].Tile;
        }

        // 世界变了只是让这条边没必要,不是走不通:垫脚的格已经有了;绳的半路多了落点,
        // 生成器只铺到第一处落点;绳变长了,原来的绳端成了半路,生成器只展开绳端和能下绳的行
        static bool Superseded(NavEdge edge, in GridOverlay world)
        {
            var to = edge.To.Tile;
            if (edge.Kind is EdgeKind.Bridge or EdgeKind.PlaceJump) return world.HasSupport(to.X, to.Y, edge.BodyCols);
            if (edge.Kind == EdgeKind.RopeClimb)
                return world[to.X, to.Y - edge.BodyRows + Math.Sign(to.Y - edge.From.Tile.Y)].Has(NavCellFlags.Rope);
            if (edge.Kind != EdgeKind.RopeDown) return false;
            int col = edge.Edits[0].Tile.X;
            for (int row = edge.From.Tile.Y + 1; row < to.Y; row++)
                for (int x = col - edge.BodyCols + 1; x <= col; x++)
                    if (world.Standable(x, row, edge.BodyCols, edge.BodyRows)) return true;
            return false;
        }

        // 依赖闭环。读集外的格子怎么变都不能让判定翻转;判定还成立时,生成器也要还认这条边,
        // 否则前置比生成宽松,执行前验证会放过已经走不通的边
        static void Closure(List<Scenario> scenes)
        {
            // Codex 的反例:唯一的锚点不在身体、路径和目标里,只有放置规则读它。
            // 原例是 (9,10)→(5,4),真实跳高只有 5.8 格,跳不了 6 行,这里降一行成 (5,5),锚点 (4,6)
            var ledge = Raw(
                "################",
                "#..............#",
                "#..............#",
                "#..............#",
                "#..............#",
                "#..............#",
                "#...#..........#",
                "#..............#",
                "#..............#",
                "#..............#",
                "#........P.....#",
                "################");
            var profile = new NavProfile();
            var world0 = new GridOverlay(ledge.view);
            var placeJump = Generated(WideContext(profile), AnchorPose.OnGround(9, 10), world0, Items(plat: 5))
                .FirstOrDefault(e => e.Kind == EdgeKind.PlaceJump && e.To.Tile == new TilePos(5, 5));
            T("反例:PlaceJump 生成了", placeJump != null, "");
            T("反例:锚点在读集里", Reads(placeJump, world0, Items(plat: 5)).Contains(new TilePos(4, 6)), "");
            T("反例:去掉锚点前置失败", !placeJump.PreconditionsHold(world0.With(4, 6, NavCell.Air), Items(plat: 5)), "");

            // 规则读什么,读集就有什么
            var far = new TilePos(placeJump.Edits[0].Tile.X + 7, placeJump.Edits[0].Tile.Y + 3);
            var withFar = world0.With(far.X, far.Y, new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26));
            T("换规则读集自动跟上", placeJump.PreconditionsHold(withFar, Items(plat: 5), out var farReads, profile, new FarAnchorRules())
                && farReads.Contains(far), $"len={farReads.Length}");
            T("不成立时不给半截读集", !placeJump.PreconditionsHold(world0, Items(), out var noReads) && noReads.Length == 0, "");

            int stale = 0, flips = 0, unread = 0, tried = 0;
            var loose = new Dictionary<string, int>();
            var examples = new Dictionary<string, string>();
            var sample = EdgeSample(scenes, 3);
            foreach (var (edge, world, stock, context) in sample)
            {
                if (!edge.PreconditionsHold(world, stock, out var reads, context.Profile))
                {
                    stale++;
                    if (examples.Count < 8) examples[$"生成即失效 {edge.Kind}"] = $"{edge.From.Tile.X},{edge.From.Tile.Y}->{edge.To.Tile.X},{edge.To.Tile.Y}";
                    continue;
                }

                var read = new HashSet<TilePos>(reads);
                int minX = read.Min(c => c.X) - 2, maxX = read.Max(c => c.X) + 2;
                int minY = read.Min(c => c.Y) - 2, maxY = read.Max(c => c.Y) + 2;
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        if (!world.View.Contains(x, y)) continue;
                        foreach (var (name, cell) in Changes)
                        {
                            if (world[x, y] == cell) continue;
                            var changed = world.With(x, y, cell);
                            tried++;
                            if (!edge.PreconditionsHold(changed, stock, context.Profile))
                            {
                                flips++;
                                if (!read.Contains(new TilePos(x, y))) unread++;
                                continue;
                            }
                            if (Superseded(edge, changed) || Generated(context, edge.From, changed, stock).Any(e => StillOffered(e, edge))) continue;
                            string key = $"{edge.Kind}/{name}";
                            loose[key] = loose.GetValueOrDefault(key) + 1;
                            examples.TryAdd(key, $"{edge.From.Tile.X},{edge.From.Tile.Y}->{edge.To.Tile.X},{edge.To.Tile.Y} 改({x},{y})");
                        }
                    }
                }
            }

            Console.WriteLine($"  闭环:{sample.Count} 条边,{tried} 次改动,{flips} 次翻转,读集外翻转 {unread} 次");
            Console.WriteLine("  覆盖:" + string.Join(" ", sample.GroupBy(s => s.Edge.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key}={g.Count()}")));
            foreach (var entry in loose.OrderByDescending(e => e.Value))
                Console.WriteLine($"  宽松 {entry.Key}={entry.Value} 例 {examples[entry.Key]}");
            T("生成的边前置都成立", stale == 0, $"{stale} {string.Join(";", examples.Where(e => e.Key.StartsWith("生成即失效")).Select(e => e.Key + " " + e.Value))}");
            T("读集外的格不影响判定", unread == 0, $"{unread}");
            T("前置不比生成宽松", loose.Count == 0, $"{loose.Count} 类");
        }

        // 连续任务:上一段花掉的材料下一段没有,上一段放的东西下一段还在
        static void Campaigns()
        {
            const string gaps = "# start: 2 3\n# goal: 13 3\n# legs: 26 3\n# inventory: plat=#PLAT#\n# expect: arrived\n# maxDescent: 0\n---\n"
                + "##############################\n#............................#\n#............................#\n"
                + "#.P..........................#\n####......#########......#####\n####......#########......#####\n####LLLLLL#########LLLLLL#####\n##############################\n";
            var enough = Scenario.Parse(gaps.Replace("#PLAT#", "12"), "enough");
            var both = Harness.RunScene(enough, new RunConfig(PriceTableCost.Mid, 12, 24));
            T("材料够走完两段", both.Run.Outcome == "arrived" && both.LegsDone == 2 && both.Violations.Count == 0, $"{both.Run.Outcome} {both.LegsDone}");

            var shortStock = Scenario.Parse(gaps.Replace("#PLAT#", "7"), "short");
            var one = Harness.RunScene(shortStock, new RunConfig(PriceTableCost.Mid, 12, 24));
            T("第一段花掉的材料第二段没有", one.Run.Outcome == "partial" && one.LegsDone == 1 && one.LegsTotal == 2, $"{one.Run.Outcome} {one.LegsDone} {one.Run.FailReason}");
            T("透支仍会被查出", one.Violations.Count == 0, string.Join(";", one.Violations));

            var kept = Scenario.Parse(gaps.Replace("# legs: 26 3\n", "# legs: 2 3\n").Replace("#PLAT#", "6"), "back");
            var round = Harness.RunScene(kept, new RunConfig(PriceTableCost.Mid, 12, 24));
            T("上一段搭的桥下一段还能走", round.Run.Outcome == "arrived" && Harness.Used(round.Run, Scenario.PlatformItem) <= 6,
                $"{round.Run.Outcome} {Harness.Used(round.Run, Scenario.PlatformItem)}");
        }

        // 地狱直通车:竖井挂着绳,走廊要顺着绳上下,不在井里放航点,也不绕到老远去挖(11-06)。
        // 'R' 挂绳的井(3 列空 + 井壁),'r' 同样但井壁外有岩浆。井口在第 2 行(地面那一行),井底在洞里
        static void ShaftCorridor(Func<CoarseGrid, int, int, TilePos> At)
        {
            var rows = new List<string>
            {
                "....................",
                "....................",
            };
            for (int y = 2; y < 23; y++)
                rows.Add(y == 12 ? "########R....#######" : y is 15 or 16 ? "########r###########" : "########R###########");
            rows.Add("........R...........");
            rows.Add("####################");
            var shaft = CorridorPlanner.FromAscii(0, 0, rows.ToArray());
            int col = 8 * CoarseGrid.Cell + 1;
            bool InShaft(TilePos p) { var (cx, cy) = shaft.CellOf(p); return shaft[cx, cy].Rope > 0; }

            // 地面 → 井底的洞:走到井口、抓绳、滑到底、松手往右走。不挖
            var start = At(shaft, 1, 1);
            var goal = At(shaft, 18, 23);
            var r = CorridorPlanner.Plan(shaft, start, goal);
            string pic = CorridorPlanner.Render(shaft, r, start, goal);
            T("shaft down: found", r.Found, r.Reason);
            T("shaft down: no dig", r.DigCells == 0, "dig=" + r.DigCells + "\n" + pic);
            T("shaft down: one ride", r.Rides.Count == 1, "rides=" + r.Rides.Count + "\n" + pic);
            if (r.Rides.Count == 1)
            {
                var (k, ride) = r.Rides.First();
                T("shaft down: ride column", ride.Col == col, ride.ToString());
                T("shaft down: grab at the mouth", ride.EntrySide == 0 && ride.EntryRow == 2 * CoarseGrid.Cell, ride.ToString());
                T("shaft down: let go at the bottom", ride.ExitSide == 0 && ride.ExitRow == 23 * CoarseGrid.Cell + 3, ride.ToString());
                T("shaft down: walk after ride", k < r.Waypoints.Count - 1, $"k={k} n={r.Waypoints.Count}");
                T("shaft down: lava around the shaft is fine on the rope", r.CellPath.Contains((8, 15)), pic);
            }
            foreach (var (wp, i) in r.Waypoints.Select((w, i) => (w, i)))
                T("shaft down: no waypoint inside the shaft", r.Rides.ContainsKey(i) || !InShaft(wp), wp + "\n" + pic);

            // 半路出井:目标在井右边 12 行那个洞里。滑到 12 行那格的底,往右开口出去
            goal = At(shaft, 11, 12);
            r = CorridorPlanner.Plan(shaft, start, goal);
            pic = CorridorPlanner.Render(shaft, r, start, goal);
            T("shaft mid: found", r.Found, r.Reason + "\n" + pic);
            if (r.Rides.Count == 1)
            {
                var ride = r.Rides.Values.First();
                T("shaft mid: exits to the right", ride.ExitSide == 1, ride + "\n" + pic);
                T("shaft mid: exit row in the cave cell", ride.ExitRow / CoarseGrid.Cell == 12, ride.ToString());
            }
            else T("shaft mid: one ride", false, "rides=" + r.Rides.Count + "\n" + pic);

            // 反过来:洞里 → 地面,从井底抓绳爬到井口
            r = CorridorPlanner.Plan(shaft, At(shaft, 18, 23), At(shaft, 1, 1));
            pic = CorridorPlanner.Render(shaft, r, At(shaft, 18, 23), At(shaft, 1, 1));
            T("shaft up: found", r.Found, r.Reason);
            if (r.Rides.Count == 1)
            {
                var ride = r.Rides.Values.First();
                T("shaft up: grab at the bottom", ride.EntrySide == 0 && ride.EntryRow == 23 * CoarseGrid.Cell + 3, ride.ToString());
                T("shaft up: let go at the mouth", ride.ExitSide == 0 && ride.ExitRow == 2 * CoarseGrid.Cell, ride.ToString());
            }
            else T("shaft up: one ride", false, "rides=" + r.Rides.Count + "\n" + pic);

            // 人已经挂在井里(滑到一半被打断):直接从脚下接着滑,不先松手
            r = CorridorPlanner.Plan(shaft, new TilePos(col, 30), goal: At(shaft, 18, 23), startOnRope: true);
            T("shaft resume: found", r.Found, r.Reason);
            T("shaft resume: ride starts at once", r.Rides.ContainsKey(0) && r.Rides[0].EntrySide == 0 && r.Rides[0].EntryRow / CoarseGrid.Cell == 7,
                string.Join(" ", r.Rides.Select(kv => kv.Key + ":" + kv.Value)));

            // 不挂绳不准顺着井往下掉:把绳去掉(井还是空的),走廊要么挖、要么报没路,不会走井里
            var noRope = CorridorPlanner.FromAscii(0, 0, rows.Select(s => s.Replace('R', '.').Replace('r', '.')).ToArray());
            r = CorridorPlanner.Plan(noRope, start, At(noRope, 18, 23));
            T("no rope: no rides", r.Rides.Count == 0, "rides=" + r.Rides.Count);

            // 井在 240 列外:走过去坐绳下去再走回来(≈500),比原地挖穿 20 格石头(≈1600)便宜
            var wide = new List<string> { new string('.', 130), new string('.', 130) };
            for (int y = 2; y < 23; y++) wide.Add(new string('#', 120) + "R" + new string('#', 9));
            wide.Add(new string('.', 130));
            wide.Add(new string('#', 130));
            var far = CorridorPlanner.FromAscii(0, 0, wide.ToArray());
            r = CorridorPlanner.Plan(far, At(far, 2, 1), At(far, 2, 23));
            T("far shaft: found", r.Found, r.Reason);
            T("far shaft: takes the rope", r.Rides.Count == 1 && r.DigCells == 0, $"rides={r.Rides.Count} dig={r.DigCells} cost={r.Cost:0}");
        }

        // 规模基线:64×40 的起伏地形
        // 两级寻路的上层:粗粒度走廊。每个字符一个 4x4 粗格
        static void Corridor()
        {
            TilePos At(CoarseGrid g, int cx, int cy) => g.Center(cx, cy);
            bool Through(CorridorResult r, int cx, int cy) => r.CellPath.Contains((cx, cy));

            // 一条平路:找到,航点均匀,最后一个是目标,不挖
            var flat = CorridorPlanner.FromAscii(0, 0,
                "....................................",
                "....................................",
                "####################################");
            var r = CorridorPlanner.Plan(flat, At(flat, 1, 1), At(flat, 34, 1));
            T("corridor flat found", r.Found, r.Reason);
            T("corridor flat no dig", r.DigCells == 0, "dig=" + r.DigCells);
            T("corridor flat ends at goal", r.Waypoints[^1] == At(flat, 34, 1));
            T("corridor flat spaced", r.Waypoints.Count >= 2 && r.Waypoints.Count <= 4, "n=" + r.Waypoints.Count);
            for (int i = 1; i < r.Waypoints.Count; i++)
                T("corridor flat spacing", Math.Abs(r.Waypoints[i].X - r.Waypoints[i - 1].X) <= 56 + 28 + CoarseGrid.Cell, $"{r.Waypoints[i - 1]}->{r.Waypoints[i]}");
            // 航点落在 Spot(底行中间),不是格中心
            T("corridor waypoint on spot", r.Waypoints[0].Y == 1 * CoarseGrid.Cell + CoarseGrid.Cell - 1, r.Waypoints[0].ToString());

            // 一座小山:顺着坡翻过去,不挖(翻山 ≈ 90,挖穿 8 格 ≈ 640)
            var hill = CorridorPlanner.FromAscii(0, 0,
                "....................",
                ".........##.........",
                "........####........",
                ".......######.......",
                "......########......",
                "####################");
            r = CorridorPlanner.Plan(hill, At(hill, 1, 4), At(hill, 18, 4));
            T("corridor hill found", r.Found, r.Reason);
            T("corridor hill climbs over", Through(r, 9, 0) || Through(r, 10, 0), CorridorPlanner.Render(hill, r, At(hill, 1, 4), At(hill, 18, 4)));
            T("corridor hill no dig", r.DigCells == 0, "dig=" + r.DigCells);

            // 下水模式(AllowWater)下,目标在湖底下面的石头里:不从湖底往下挖(贴水不挖、憋气,11-22 OrbMP),从岸边干地挖下去
            var lakeOver = CorridorPlanner.FromAscii(0, 0,
                "..........",
                "##~~~~~~~#",
                "##~~~~~~~#",
                "##########",
                "##########",
                "##########",
                "##########",
                "###.######",
                "##########");
            var wetOpt = new CorridorOptions { AllowWater = true };
            r = CorridorPlanner.Plan(lakeOver, At(lakeOver, 0, 0), At(lakeOver, 3, 7), wetOpt);
            bool wetDig = false;
            for (int i = 1; i < r.CellPath.Count; i++)
            {
                var (ax, ay) = r.CellPath[i - 1];
                var (bx, by) = r.CellPath[i];
                if (lakeOver[ax, ay].Water >= 8 && lakeOver[bx, by].Air == 0) wetDig = true;
            }
            T("走廊(下水):湖底下的目标从岸边挖,不从湖底挖", r.Found && !wetDig, CorridorPlanner.Render(lakeOver, r, At(lakeOver, 0, 0), At(lakeOver, 3, 7)));
            r = CorridorPlanner.Plan(lakeOver, At(lakeOver, 0, 0), At(lakeOver, 5, 2), wetOpt);
            T("走廊(下水):目标在湖底照样能去", r.Found, r.Reason);

            // 一整坨裂砖:往上不直穿(要一格一格挖),绕旁边的通道;往下照样穿(落上去就塌)
            var crackedMass = CorridorPlanner.FromAscii(0, 0,
                "........",
                "#xx###.#",
                "#xx###.#",
                "#xx###.#",
                "#xx###.#",
                "#xx###.#",
                "#xx###.#",
                "#......#",
                "########");
            r = CorridorPlanner.Plan(crackedMass, At(crackedMass, 1, 7), At(crackedMass, 1, 0));
            bool InCracked(CorridorResult res) => res.CellPath.Any(c => crackedMass[c.cx, c.cy].Cracked > 0);
            T("corridor cracked mass up: found", r.Found, r.Reason);
            T("corridor cracked mass up: goes round", !InCracked(r), CorridorPlanner.Render(crackedMass, r, At(crackedMass, 1, 7), At(crackedMass, 1, 0)));
            r = CorridorPlanner.Plan(crackedMass, At(crackedMass, 1, 0), At(crackedMass, 1, 7));
            T("corridor cracked mass down: falls through", r.Found && InCracked(r), CorridorPlanner.Render(crackedMass, r, At(crackedMass, 1, 0), At(crackedMass, 1, 7)));

            // 山谷:走谷底,不从上空飞过去(悬空格一格 32,顺坡下去再上来便宜得多)
            var valley = CorridorPlanner.FromAscii(0, 0,
                "....................",
                "##................##",
                "###..............###",
                "####............####",
                "#####..........#####",
                "####################");
            r = CorridorPlanner.Plan(valley, At(valley, 0, 0), At(valley, 19, 0));
            T("corridor valley found", r.Found, r.Reason);
            T("corridor valley walks the floor", Through(r, 9, 4) || Through(r, 10, 4), CorridorPlanner.Render(valley, r, At(valley, 0, 0), At(valley, 19, 0)));
            T("corridor valley not in the sky", !Through(r, 9, 0) && !Through(r, 10, 0), "飞过去了");
            // 航点不落在悬空格
            foreach (var wp in r.Waypoints)
            {
                var (wx, wy) = valley.CellOf(wp);
                T("corridor valley waypoint on ground", valley[wx, wy].Stand > 0 || wp == At(valley, 19, 0), wp.ToString());
            }

            ShaftCorridor(At);

            // 别借道地狱(12-05 克 #472):墙厚 5 格,底下一行(地狱)两头有洞下得去、是通的。不管地狱:绕下去走地狱;起终点都在地狱上面时:宁可挖穿墙
            var hell = CorridorPlanner.FromAscii(0, 0,
                "........#####.......",
                "........#####.......",
                "........#####.......",
                "........#####.......",
                "........#####.......",
                "#..##############..#",
                "....................",
                "####################");
            int hellRow = hell.Y0 + 6 * CoarseGrid.Cell + CorridorOptions.HellMarginRows;   // 缓冲带顶 = 第 6 行粗格顶
            r = CorridorPlanner.Plan(hell, At(hell, 5, 4), At(hell, 15, 4));
            T("corridor hell: no HellRow detours through hell", r.Found && r.CellPath.Any(c => c.cy == 6), CorridorPlanner.Render(hell, r, At(hell, 5, 4), At(hell, 15, 4)));
            r = CorridorPlanner.Plan(hell, At(hell, 5, 4), At(hell, 15, 4), new CorridorOptions { HellRow = hellRow });
            T("corridor hell: avoided when start/goal above", r.Found && !r.CellPath.Any(c => c.cy == 6) && r.DigCells > 0, CorridorPlanner.Render(hell, r, At(hell, 5, 4), At(hell, 15, 4)));
            r = CorridorPlanner.Plan(hell, At(hell, 5, 6), At(hell, 15, 4), new CorridorOptions { HellRow = hellRow });
            T("corridor hell: start in hell is free to use it", r.Found && r.DigCells == 0, CorridorPlanner.Render(hell, r, At(hell, 5, 6), At(hell, 15, 4)));

            // 口在 38 行外,绕路几百,挖穿 1 格 60 更便宜;禁挖时才绕
            var farGap = new List<string>();
            for (int y = 0; y < 40; y++) farGap.Add("..........#.........");
            farGap.Add("....................");
            farGap.Add("####################");
            var far = CorridorPlanner.FromAscii(0, 0, farGap.ToArray());
            r = CorridorPlanner.Plan(far, At(far, 1, 2), At(far, 18, 2));
            T("corridor far gap digs", r.Found && r.DigCells == 1 && Through(r, 10, 2), $"found={r.Found} dig={r.DigCells}");
            r = CorridorPlanner.Plan(far, At(far, 1, 2), At(far, 18, 2), new CorridorOptions { AllowDig = false });
            T("corridor far gap no-dig detours", r.Found && r.DigCells == 0 && Through(r, 10, 40), $"found={r.Found} dig={r.DigCells}");

            // 挖不动的墙(地牢砖)连地板一起:绕不了就 no_route
            var dungeon = CorridorPlanner.FromAscii(0, 0,
                "..........X.........",
                "..........X.........",
                "..........X.........",
                "XXXXXXXXXXXXXXXXXXXX");
            r = CorridorPlanner.Plan(dungeon, At(dungeon, 1, 2), At(dungeon, 18, 2));
            T("corridor unmineable blocks", !r.Found && r.Reason == "no_route", r.Reason);

            // 水:大半是水的格不走,除非 AllowWater
            var lake = CorridorPlanner.FromAscii(0, 0,
                "....................",
                "........~~~~........",
                "........~~~~........",
                "####################");
            r = CorridorPlanner.Plan(lake, At(lake, 1, 2), At(lake, 18, 2));
            T("corridor lake avoided", r.Found && !r.CellPath.Any(c => lake[c.cx, c.cy].Water >= 8), r.Reason);
            r = CorridorPlanner.Plan(lake, At(lake, 1, 2), At(lake, 18, 2), new CorridorOptions { AllowWater = true });
            T("corridor lake crossed when allowed", r.Found && r.CellPath.Any(c => lake[c.cx, c.cy].Water >= 8), r.Reason);

            // 岩浆/未同步永远不走
            var lava = CorridorPlanner.FromAscii(0, 0,
                "....................",
                "........LLLL........",
                "########LLLL########");
            r = CorridorPlanner.Plan(lava, At(lava, 1, 1), At(lava, 18, 1));
            T("corridor lava avoided", r.Found && !r.CellPath.Any(c => lava[c.cx, c.cy].Lava > 0), r.Reason);
            var unknown = CorridorPlanner.FromAscii(0, 0,
                "..........??........",
                "..........??........",
                "XXXXXXXXXXXXXXXXXXXX");
            r = CorridorPlanner.Plan(unknown, At(unknown, 1, 1), At(unknown, 18, 1));
            T("corridor unknown blocks", !r.Found, r.Reason);

            // 目标埋在挖不动的格里:走廊到旁边即可,终点仍是原目标
            var buried = CorridorPlanner.FromAscii(0, 0,
                "....................",
                "....................",
                "################.###",
                "################.X##");
            var goal = At(buried, 17, 3);
            r = CorridorPlanner.Plan(buried, At(buried, 1, 1), goal);
            T("corridor buried goal", r.Found && r.Waypoints[^1] == goal, r.Reason);

            // 封掉上次失败的那片粗格(山顶)后要换路:只能挖
            r = CorridorPlanner.Plan(hill, At(hill, 1, 4), At(hill, 18, 4), null, new HashSet<(int, int)> { (9, 0), (10, 0) });
            T("corridor blocked summit forces dig", r.Found && r.DigCells >= 1 && !Through(r, 9, 0) && !Through(r, 10, 0), $"found={r.Found} dig={r.DigCells}");

            // 起点不在格子里
            r = CorridorPlanner.Plan(flat, new TilePos(-5, 2), At(flat, 3, 1));
            T("corridor outside grid", !r.Found && r.Reason == "outside_grid", r.Reason);

            // 规模:3000x600 格 = 750x150 粗格,挖不动的横墙逼着来回绕,也要在几十毫秒内出结果
            var bigRows = new List<string>();
            var open = new string('.', 750);
            for (int y = 0; y < 150; y++) bigRows.Add(y % 20 == 19 ? new string('X', 740) + ".........." : open);
            var big = CorridorPlanner.FromAscii(0, 0, bigRows.ToArray());
            r = CorridorPlanner.Plan(big, At(big, 2, 1), At(big, 2, 148));
            T("corridor big found", r.Found, r.Reason);
            T("corridor big fast", r.Ms < 400, $"{r.Ms:0}ms exp={r.Expanded}");
            Console.WriteLine($"  corridor big {r.Ms:0}ms expanded={r.Expanded} waypoints={r.Waypoints.Count} dig={r.DigCells}");
        }

        // ---- 翅膀和钩爪(11-07)----
        static NavProfile Winged(float hook = 0f) => new NavProfile { WingTimeMax = 100, HookRangePx = hook, HookShootSpeed = 11.5f };
        static NavProfile Hooked(float range = 360f) => new NavProfile { HookRangePx = range, HookShootSpeed = 11.5f };

        // 高崖,顶上是开阔的天空(sky 行)。P 在崖脚,G 站在崖顶
        static string[] SkyCliff(int high, int sky)
        {
            var rows = new List<string>();
            for (int i = 0; i < sky; i++) rows.Add("#" + new string('.', 30) + "#");
            rows.Add("#" + new string('.', 19) + "G" + new string('.', 10) + "#");
            for (int i = 0; i < high; i++) rows.Add("#" + new string('.', 13) + new string('#', 17) + "#");
            rows[rows.Count - 1] = "#..P" + new string('.', 10) + new string('#', 17) + "#";
            rows.Add(new string('#', 32));
            return rows.ToArray();
        }

        // 宽沟,沟底是岩浆:掉下去不行,只能搭桥或飞过去
        static string[] LavaGap(int gap)
        {
            int right = 48 - 10 - gap;
            var rows = new List<string>();
            for (int i = 0; i < 40; i++) rows.Add("#" + new string('.', 48) + "#");
            rows.Add("#.......P.." + new string('.', gap) + "..G" + new string('.', right - 3) + "#");
            for (int i = 0; i < 5; i++) rows.Add("#" + new string('#', 10) + new string('.', gap) + new string('#', right) + "#");
            rows.Add("#" + new string('#', 10) + new string('L', gap) + new string('#', right) + "#");
            rows.Add(new string('#', 50));
            return rows.ToArray();
        }

        static void Wings()
        {
            var plain = JumpTable.For(new NavProfile());
            var clock = Stopwatch.StartNew();
            var winged = JumpTable.For(Winged());
            long ms = clock.ElapsedMilliseconds;
            T("没翅膀没有飞行表", plain.Flight == null);
            T("有翅膀有飞行表", winged.Flight != null && winged.Flight.PrimCount > 0 && winged.LowStart.Flight != null, $"prims={winged.Flight?.PrimCount}");
            int top = winged.Flight.Keys.Min(k => k.Dy);
            T("满飞能升 40 行以上", top <= -40, $"最高 {top}");
            T("飞行原语都按住跳超过 15 帧", winged.Flight.Keys.All(k => winged.Flight.Get(k.Dx, k.Dy).All(p => (p.HoldTicks > 15 || p.ReflapAt > 0) && p.FastAir)), string.Join(";", winged.Flight.Keys.SelectMany(k => winged.Flight.Get(k.Dx, k.Dy)).Where(p => !((p.HoldTicks > 15 || p.ReflapAt > 0) && p.FastAir)).Take(3).Select(p => $"({p.Dx},{p.Dy}) h={p.HoldTicks} re={p.ReflapAt} dash={p.DashAt} fast={p.FastAir}")));
            T("飞行表有滑翔和复飞", winged.Flight.Keys.Any(k => winged.Flight.Get(k.Dx, k.Dy).Any(p => p.HoldTicks > 115))
                && winged.Flight.Keys.Any(k => winged.Flight.Get(k.Dx, k.Dy).Any(p => p.ReflapAt > 0)));
            var noRe = JumpTable.For(Winged() with { ExtraJumps = true });
            T("有二段跳不生成复飞", noRe.Flight.Keys.All(k => noRe.Flight.Get(k.Dx, k.Dy).All(p => p.ReflapAt == 0)));
            T("普通跳不按飞行横速", plain.Keys.All(k => plain.Get(k.Dx, k.Dy).All(p => !p.FastAir)));
            // 启发函数不按飞行放低(放低后洞穴里搜索扩散、超 12 秒),飞行表自己的下界只留着看
            T("有翅膀时启发下界不变", winged.MinTicksPerRowUp == plain.MinTicksPerRowUp && winged.Flight.MinTicksPerRowUp < plain.MinTicksPerRowUp, $"{winged.MinTicksPerRowUp:0.00} vs {plain.MinTicksPerRowUp:0.00} 飞行 {winged.Flight.MinTicksPerRowUp:0.00}");
            Console.WriteLine($"  飞行表 {winged.Flight.Keys.Count} 个落点 {winged.Flight.PrimCount} 条 建表 {ms}ms 每行最少 {winged.MinTicksPerRowUp:0.00} tick(普通 {plain.MinTicksPerRowUp:0.00})");

            // 【二段跳/飞毯表】(11-14,肉前寻路)
            int plainTop = plain.Keys.Min(k => k.Dy), plainFar = plain.Keys.Max(k => Math.Abs(k.Dx));
            var cloud = JumpTable.For(new NavProfile { ExtraJumps = true, ExtraJumpTicks = 11 });
            T("云朵瓶有二段跳表", cloud.Flight != null && cloud.Flight.PrimCount > 0, $"prims={cloud.Flight?.PrimCount}");
            int cloudTop = cloud.Flight.Keys.Min(k => k.Dy);
            T("二段跳比普通跳高", cloudTop < plainTop, $"二段跳最高 {cloudTop} 普通 {plainTop}");
            T("二段跳原语有第二次按键", cloud.Flight.Keys.All(k => cloud.Flight.Get(k.Dx, k.Dy).All(p => p.ReflapAt > 0)));
            var carpet = JumpTable.For(new NavProfile { HasCarpet = true });
            int carpetFar = carpet.Flight.Keys.Max(k => Math.Abs(k.Dx));
            T("飞毯比普通跳远", carpetFar > plainFar + 10, $"飞毯最远 {carpetFar} 普通 {plainFar}");
            T("飞毯平飞同一行落点", carpet.Flight.Get(30, 0).Count > 0 || carpet.Flight.Get(-30, 0).Count > 0);
            var both = JumpTable.For(new NavProfile { ExtraJumps = true, ExtraJumpTicks = 11, HasCarpet = true });
            T("二段跳+飞毯又高又远", both.Flight.Keys.Min(k => k.Dy) <= cloudTop && both.Flight.Keys.Max(k => Math.Abs(k.Dx)) >= carpetFar - 4,
                $"高 {both.Flight.Keys.Min(k => k.Dy)} 远 {both.Flight.Keys.Max(k => Math.Abs(k.Dx))}");
            Console.WriteLine($"  二段跳表 {cloud.Flight.PrimCount} 条 最高 {cloudTop};飞毯表 {carpet.Flight.PrimCount} 条 最远 {carpetFar};两样都有 {both.Flight.PrimCount} 条");

            var c30 = Map(SkyCliff(30, 24));
            var none = Go(c30.view, c30.s, new StandAt(c30.g), Items());
            T("30 格崖没材料没翅膀到不了", none.Status != SearchStatus.Complete, $"{none.Status}");
            var fly = Arrive("30 格崖飞上去", c30.view, c30.s, new StandAt(c30.g), Items(), EdgeKind.Jump, Winged());
            T("30 格崖用的是飞行原语", fly.Path.Any(e => e.Jump?.HoldTicks > 15), Kinds(fly));
            T("30 格崖不搭不挖", fly.Path.All(e => e.Edits.Length == 0), Kinds(fly));
            Console.WriteLine($"  30 格崖 exp={fly.Expanded} {Kinds(fly)} ticks={fly.Path.Sum(e => e.Ticks)}");

            var gap = Map(LavaGap(20));
            var stuck = Go(gap.view, gap.s, new StandAt(gap.g), Items());
            T("20 格岩浆沟没翅膀过不去", stuck.Status != SearchStatus.Complete, $"{stuck.Status}");
            var cross = Arrive("20 格岩浆沟飞过去", gap.view, gap.s, new StandAt(gap.g), Items(), EdgeKind.Jump, Winged());
            T("岩浆沟不搭桥", cross.Path.All(e => e.Kind != EdgeKind.Bridge), Kinds(cross));
            var bridged = Go(gap.view, gap.s, new StandAt(gap.g), Items(plat: 40), Winged());
            T("有平台也宁可飞", bridged.Status == SearchStatus.Complete && Used(bridged, Scenario.PlatformItem) == 0, $"{bridged.Status} {Kinds(bridged)}");

            // 有翅膀的人从 40 格高处直接跳下(不限下落高度)
            var deep = Map(Pit(40));
            var down = Arrive("40 格深坑有翅膀直接下", deep.view, deep.s, new StandAt(deep.g), Items(), null, Winged());
            T("40 格深坑不用绳", down.Path.All(e => e.Consumption.KindCount == 0), Kinds(down));

            // 11-09 主播:"能不搭方块就不搭"。人在矮洞里,头顶两格厚的顶板,上面是 20 多行高的大洞,目标站在悬空的台子上。
            // 以前挖过的分支不生成飞行,只能挖穿顶板再搭柱子上去;现在挖开就飞
            var roof = new List<string>();
            for (int i = 0; i < 4; i++) roof.Add("#" + new string('.', 30) + "#");
            roof.Add("#" + new string('.', 19) + "G" + new string('.', 10) + "#");
            roof.Add("#" + new string('.', 17) + "#####" + new string('.', 8) + "#");
            for (int i = 0; i < 20; i++) roof.Add("#" + new string('.', 30) + "#");
            roof.Add(new string('#', 32));
            roof.Add(new string('#', 32));
            roof.Add("#" + new string('.', 30) + "#");
            roof.Add("#" + new string('.', 30) + "#");
            roof.Add("#....P" + new string('.', 25) + "#");
            roof.Add(new string('#', 32));
            var cave = Map(roof.ToArray());
            var digFly = Arrive("挖穿顶板再飞", cave.view, cave.s, new StandAt(cave.g), Items(plat: 40, solid: 100), null, Winged() with { PickPower = 100 });
            T("挖穿顶板再飞:不搭方块", Used(digFly, Scenario.SolidItem) == 0 && Used(digFly, Scenario.PlatformItem) == 0, Kinds(digFly) + " " + string.Join(" ", digFly.Path.Select(e => $"{e.Kind}{e.From.Tile}->{e.To.Tile} s{e.Consumption[Scenario.SolidItem]} p{e.Consumption[Scenario.PlatformItem]} ed{e.Edits.Length}")));
            T("挖穿顶板再飞:挖了也飞了", digFly.Path.Any(e => e.TilesCleared > 0) && digFly.Path.Any(e => e.Jump?.HoldTicks > 15), Kinds(digFly));
            EdgeGen.FlightsAfterEdits = false;
            var oldWay = Go(cave.view, cave.s, new StandAt(cave.g), Items(plat: 40, solid: 100), Winged() with { PickPower = 100 });
            EdgeGen.FlightsAfterEdits = true;
            T("挖穿顶板:以前要搭方块", oldWay.Status != SearchStatus.Complete || Used(oldWay, Scenario.SolidItem) + Used(oldWay, Scenario.PlatformItem) > 0, $"{oldWay.Status} {Kinds(oldWay)}");
            Console.WriteLine($"  挖穿顶板再飞 exp={digFly.Expanded} {Kinds(digFly)} ticks={digFly.Path.Sum(e => e.Ticks)} | 以前 {oldWay.Status} exp={oldWay.Expanded} {Kinds(oldWay)}");

            // 11-09 局部空中连接器:左边石柱顶起飞,洞顶挂下一根石柱挡着直飞,右边台子高 11 行、隔 40 列,底下岩浆。
            // 预计算表凑不出"先贴低处钻过石柱、最后猛升上台子",以前只能铺桥(测试存档丛林空洞 1831,822 → 1867,810)
            var cave2 = new List<string>();
            int caveW = 58;
            string Row(Func<int, char> at) { var sb = new System.Text.StringBuilder(); for (int c = 0; c < caveW; c++) sb.Append(at(c)); return sb.ToString(); }
            for (int r = 0; r < 38; r++)
                cave2.Add(Row(c =>
                {
                    if (c == 0 || c == caveW - 1 || r <= 1) return '#';
                    if (c >= 26 && c <= 33 && r <= 13) return '#';                  // 洞顶垂下来的石柱
                    if (c >= 44 && r >= 10) return '#';                             // 右边台子
                    if (c >= 4 && c <= 9 && r >= 21) return '#';                    // 左边起飞的石柱
                    if (r >= 34) return 'L';                                        // 底下岩浆
                    if (r == 20 && c == 6) return 'P';
                    if (r == 9 && c == 46) return 'G';
                    return '.';
                }));
            var stal = Raw(cave2.ToArray());
            var fast = Winged() with { MaxRunSpeed = 4.29f, RunAcceleration = 0.114f, WingRunSpeed = 6.25f };
            var hop = Arrive("钻过石柱飞上台子", stal.view, stal.s, new StandAt(stal.g), Items(plat: 60, solid: 60), null, fast);
            T("钻过石柱飞上台子:不搭方块", Used(hop, Scenario.SolidItem) == 0 && Used(hop, Scenario.PlatformItem) == 0, Kinds(hop));
            Console.WriteLine($"  钻过石柱 exp={hop.Expanded} {Kinds(hop)} 连接器={hop.Path.Count(e => e.Jump?.Controls != null)} ticks={hop.Path.Sum(e => e.Ticks)}");
        }

        // 11-09 水里起跳(JumpTable.SwimConnect):人站在 7 格深的水坑底,目标在右岸 16 格外。
        // 以前跳跃检查把水格当墙、跳跃表只有干地物理,水底一条跳的边都没有,只能放绳垫柱子爬出去(测试存档 (1852,748) 水坑)
        static void SwimOut()
        {
            var rows = new List<string> { "##############################" };
            for (int i = 0; i < 5; i++) rows.Add("#............................#");
            rows.Add("#..........................G.#");
            for (int i = 0; i < 6; i++) rows.Add("#########wwwwwwww#############");
            rows.Add("#########wwPwwwww#############");
            rows.Add("##############################");
            var parsed = Scenario.ParseMap(rows.ToArray(), out var ps, out var pg);
            var raw = new GridOverlay(parsed);
            var cells = new NavCell[parsed.Width * parsed.Height];
            for (int y = 0; y < parsed.Height; y++)
                for (int x = 0; x < parsed.Width; x++)
                    cells[y * parsed.Width + x] = x == ps.Value.X && y == ps.Value.Y ? new NavCell(NavCellFlags.Water, 0, 255) : raw[x, y];
            var view = new GridView(0, 0, parsed.Width, parsed.Height, cells);
            var start = ps.Value;
            var stock = Items(rope: 30, plat: 40, solid: 40);
            foreach (var (name, profile) in new[]
            {
                ("翅膀", Winged()),
                ("翅膀+人鱼", Winged() with { Merman = true }),
                ("人鱼没翅膀", new NavProfile { Merman = true })
            })
            {
                var r = LabelSearch.Run(new SearchRequest
                {
                    View = view, Profile = profile, Start = AnchorPose.OnGround(start.X, start.Y), Goal = new StandAt(pg.Value), Stock = stock,
                    Policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(100, 100), DominanceMode.ExactEdits),
                    Envelope = new NavEnvelope(-1000, 1000), BuildTowardGoalOnly = true, HeuristicWeight = Harness.HeuristicWeight,
                    MaxExpansions = 15000, WaterGap = WaterClearance.RequiredGap
                });
                T($"水里起跳({name}):到达", r.Status == SearchStatus.Complete, $"{r.Status} exp={r.Expanded} {Kinds(r)}");
                if (r.Status != SearchStatus.Complete) continue;
                T($"水里起跳({name}):不放绳不搭方块", r.Path.All(e => e.Consumption.KindCount == 0), Kinds(r));
                T($"水里起跳({name}):从水底直接跳出去", r.Path[0].Kind == EdgeKind.Jump && r.Path[0].Jump?.Swim == true, Kinds(r));
                T($"水里起跳({name}):回放", Replay(view, start, stock, r, out var why, profile), why);
                Console.WriteLine($"  水里起跳({name}) exp={r.Expanded} {Kinds(r)} ticks={r.Path.Sum(e => e.Ticks)}");
            }
            var dry = Winged().Merman;
            var none = LabelSearch.Run(new SearchRequest
            {
                View = view, Profile = new NavProfile(), Start = AnchorPose.OnGround(start.X, start.Y), Goal = new StandAt(pg.Value), Stock = stock,
                Policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(100, 100), DominanceMode.ExactEdits),
                Envelope = new NavEnvelope(-1000, 1000), BuildTowardGoalOnly = true, HeuristicWeight = Harness.HeuristicWeight,
                MaxExpansions = 15000, WaterGap = WaterClearance.RequiredGap
            });
            // 11-22 起普通人也跑水里连接器(只在头顶水深一跳够得着的站位):7 格深的坑底跳出去,不放绳不搭方块
            T("水里起跳:普通人也能跳出去", !dry && none.Status == SearchStatus.Complete && none.Path.Any(e => e.Jump?.Swim == true)
                && none.Path.All(e => e.Consumption.KindCount == 0), $"{none.Status} {Kinds(none)}");
            if (none.Status == SearchStatus.Complete) T("水里起跳(普通人):回放", Replay(view, start, stock, none, out var whyNone, new NavProfile()), whyNone);
        }

        // 【游过深水】(11-22 主播:"为啥不直接走而是搭方块")。实测 MasterTest 蘑菇湖:没翅膀、没二段跳,深水湖只会垫柱子 + 铺 20 格桥(搭 31 块)。
        // 现在:掉进水里不算摔(原版 wet 重置摔落起点)、水底按水里物理跳(水下跳跃表)、出水口跑水里连接器,憋气按原版 23 秒算,水里放方块另加价
        static void SwimAcross()
        {
            var profile = new NavProfile();   // 普通人:没翅膀、没二段跳、不是人鱼
            var stock = Items(rope: 40, plat: 80, solid: 80);

            // 40 格宽、7 格深的湖,两岸和水面齐平,湖底中间一块 2 格高的石包(走不上去,要在水里跳)
            var lake = new List<string> { new string('#', 52) };
            for (int i = 0; i < 4; i++) lake.Add("#" + new string('.', 50) + "#");
            lake.Add("#.P" + new string('.', 46) + "G.#");
            for (int r = 0; r < 7; r++)
                lake.Add("######" + new string('w', 18) + (r >= 5 ? "##" : "ww") + new string('w', 20) + "######");
            lake.Add(new string('#', 52));
            var lv = Raw(lake.ToArray());
            var lakeWorld = new GridOverlay(lv.view);
            var across = RoutePlanner.Plan(lv.view, profile, AnchorPose.OnGround(lv.s.X, lv.s.Y), new StandAt(lv.g), stock, ignoreWater: true);
            T("深湖:到达", across.Ready, $"{across.Result.Status} exp={across.Result.Expanded} {Kinds(across.Result)}");
            if (across.Ready)
            {
                var p = across.Result.Path;
                T("深湖:游过去不铺桥不垫柱子", p.All(e => e.Consumption.KindCount == 0 && e.Kind is not (EdgeKind.Bridge or EdgeKind.PillarUp or EdgeKind.PlaceJump)), Kinds(across.Result));
                T("深湖:水底石包用水下跳", p.Any(e => e.Jump?.Underwater == true), Kinds(across.Result));
                T("深湖:水里不挖", p.All(e => e.TilesCleared == 0), Kinds(across.Result));
                T("深湖:回放", Replay(lv.view, lv.s, stock, across.Result, out var why, profile), why);
                string driven = Drive(new FakeBody(lakeWorld, profile, lv.s), p, profile);
                T("深湖:假身体走得到", driven == null, driven);
                Console.WriteLine($"  深湖 {Kinds(across.Result)} ticks={p.Sum(e => e.Ticks)} 展开{across.Result.Expanded}");
            }
            // 有镐也一样(挖的那几轮不该把湖底挖穿)
            var pick = profile with { PickPower = 100 };
            var withPick = RoutePlanner.Plan(lv.view, pick, AnchorPose.OnGround(lv.s.X, lv.s.Y), new StandAt(lv.g), stock, ignoreWater: true);
            T("深湖(带镐):游过去不搭不挖", withPick.Ready && withPick.Result.Path.All(e => e.Consumption.KindCount == 0 && e.TilesCleared == 0),
                $"{withPick.Result.Status} {Kinds(withPick.Result)}");

            // 水里不减速(11-22 OrbMP 猪鲨翅膀 ignoreWater):水下跳跃表按全速建,假身体也按全速走,规划和执行要对得上
            var full = profile with { WaterFullMove = true };
            var fullWet = JumpTable.WetProfile(full);
            T("ignoreWater:水下档案不缩放", fullWet.Gravity == 0.2f && fullWet.JumpSpeed > 6f && fullWet.MaxRunSpeed == profile.MaxRunSpeed,
                $"g={fullWet.Gravity} js={fullWet.JumpSpeed} run={fullWet.MaxRunSpeed}");
            var winged = JumpTable.WetProfile(profile with { WingTimeMax = 180, WingAccelMult = 2f });
            T("水下档案带上翅膀空中加速倍数", winged.WingAccelMult == 2f && !winged.HasWings, $"{winged.WingAccelMult} {winged.HasWings}");
            // 7 格深的湖全速一跳就出水(按 1 帧也升 5.6 行),水下跳不成立;换 12 格深、湖底有 2 格石包的湖,目标在石包另一边的湖底
            // (鱼鳃不用换气,只核对水下跳的规划和全速执行对得上)
            var deep = new List<string> { new string('#', 52) };
            for (int i = 0; i < 4; i++) deep.Add("#" + new string('.', 50) + "#");
            deep.Add("#.P" + new string('.', 46) + "..#");
            for (int r = 0; r < 12; r++)
                deep.Add("######" + new string('w', 18) + (r >= 10 ? "##" : "ww") + new string('w', 20) + "######");
            deep.Add(new string('#', 52));
            var dv = Raw(deep.ToArray());
            var deepWorld = new GridOverlay(dv.view);
            var fullGills = full with { BreathTicks = 0 };
            var fullAcross = RoutePlanner.Plan(dv.view, fullGills, AnchorPose.OnGround(dv.s.X, dv.s.Y), new StandAt(new TilePos(35, 17)), ResourceVector.Empty, ignoreWater: true);
            T("ignoreWater 深湖:到湖底不搭,石包用水下跳", fullAcross.Ready && fullAcross.Result.Path.All(e => e.Consumption.KindCount == 0)
                && fullAcross.Result.Path.Any(e => e.Jump?.Underwater == true), $"{fullAcross.Result.Status} {Kinds(fullAcross.Result)}");
            if (fullAcross.Ready)
            {
                string drivenFull = Drive(new FakeBody(deepWorld, fullGills, dv.s), fullAcross.Result.Path, fullGills);
                T("ignoreWater 深湖:全速的假身体走得到", drivenFull == null, drivenFull);
                // 同一条路让减半的身体走(就是 OrbMP 那种:规划按一种物理、人按另一种)
                string drivenHalf = Drive(new FakeBody(deepWorld, profile with { BreathTicks = 0 }, dv.s), fullAcross.Result.Path, fullGills);
                Console.WriteLine($"  ignoreWater 深湖 {Kinds(fullAcross.Result)} ticks={fullAcross.Result.Path.Sum(e => e.Ticks)} 减半身体走:{drivenHalf ?? "也到了"}");
            }

            // 水里放方块另加价:同样一块,放在湖面上比放在干地上贵 WetBuildPenaltyTicks
            var cost = new PriceTableCost(PriceTableCost.Mid);
            var ctx = new CostContext(ResourceVector.Empty, ResourceVector.Empty, 0);
            float dry = cost.Score(new[] { new CostEvent(CostEventKind.BlockPlaced, 1) }, ctx);
            float wetB = cost.Score(new[] { new CostEvent(CostEventKind.BlockPlaced, 1), new CostEvent(CostEventKind.WetBlockPlaced, 1) }, ctx);
            T("水面上放方块另加价", wetB - dry == PriceTableCost.WetBuildPenaltyTicks, $"{dry} {wetB}");

            // 憋气:140 格长、整条泡在水里的隧道(两头是开口的水坑),水里走一格约 10 帧,游过去要 1400 帧以上,憋不住 → 不游
            // 左右两个小房间中间是一整堵墙(地面上过不去),房间地板上各有一个 4 格宽 5 格深的水坑,坑底由一条 4 行高、142 格长的水下隧道连着
            const int W = 160;
            string Line(Func<int, char> at) => new string(Enumerable.Range(0, W).Select(at).ToArray());
            var tunnel = new List<string> { new string('#', W) };
            for (int r = 1; r <= 4; r++)
                tunnel.Add(Line(c => c == 0 || c == W - 1 || c >= 9 && c <= W - 11 ? '#' : r == 4 && c == 2 ? 'P' : r == 4 && c == W - 3 ? 'G' : '.'));
            tunnel.Add(Line(c => c >= 4 && c <= 7 || c >= W - 11 && c <= W - 8 ? 'w' : '#'));
            for (int r = 6; r <= 9; r++) tunnel.Add(Line(c => c >= 4 && c <= W - 8 ? 'w' : '#'));
            tunnel.Add(new string('#', W));
            var tv = Raw(tunnel.ToArray());
            var held = RoutePlanner.Plan(tv.view, profile, AnchorPose.OnGround(tv.s.X, tv.s.Y), new StandAt(tv.g), ResourceVector.Empty, ignoreWater: true);
            // 不给工具材料:只有水下这一条路,憋不住就该报到不了
            T("长水下隧道:憋不住气就不游", !held.Ready, $"{held.Result.Status} breath={held.Result.BreathFiltered} {Kinds(held.Result)}");
            var gills = profile with { BreathTicks = 0 };
            var swum = RoutePlanner.Plan(tv.view, gills, AnchorPose.OnGround(tv.s.X, tv.s.Y), new StandAt(tv.g), ResourceVector.Empty, ignoreWater: true);
            T("长水下隧道:不用换气(鱼鳃)就游过去", swum.Ready, $"{swum.Result.Status} exp={swum.Result.Expanded} {Kinds(swum.Result)}");
            var shortTunnel = profile with { BreathTicks = 1400 * 4 };
            var swum2 = RoutePlanner.Plan(tv.view, shortTunnel, AnchorPose.OnGround(tv.s.X, tv.s.Y), new StandAt(tv.g), ResourceVector.Empty, ignoreWater: true);
            T("长水下隧道:潜水头盔(×4 气)游得过去", swum2.Ready, $"{swum2.Result.Status} {Kinds(swum2.Result)}");

            // 30 行深的水井,底下是箱子:掉进水里不算摔,直接掉下去(以前超 20 行只能放绳/垫柱子)
            var shaft = new List<string> { new string('#', 20) };
            for (int i = 0; i < 4; i++) shaft.Add("#" + new string('.', 18) + "#");
            shaft.Add("#.P................#");
            shaft.Add("#####...###########");
            for (int r = 0; r < 30; r++) shaft.Add("#####www###########");
            shaft[^1] = "#####wGw###########";
            shaft.Add(new string('#', 20));
            for (int i = 0; i < shaft.Count; i++) shaft[i] = shaft[i].PadRight(20, '#');
            var sv = Raw(shaft.ToArray());
            var dive = RoutePlanner.Plan(sv.view, profile, AnchorPose.OnGround(sv.s.X, sv.s.Y), new ReachTile(sv.g, Interaction: true), stock, ignoreWater: true);
            T("30 行深水井:掉下去够到箱子", dive.Ready, $"{dive.Result.Status} {Kinds(dive.Result)}");
            T("30 行深水井:不放绳不垫柱子", dive.Ready && dive.Result.Path.All(e => e.Consumption.KindCount == 0), Kinds(dive.Result));
            // 11-22 游戏里实测:蘑菇湖下面金箱顺着 27 行深的直井掉下去就到了,可井壁是直的、没脚蹼跳不上来,人在井底淹死。
            // 水下目标要先试一次回程(LabelSearch.CanReturn):手里没绳没方块就爬不回去,不该下去
            var noWayBack = RoutePlanner.Plan(sv.view, profile, AnchorPose.OnGround(sv.s.X, sv.s.Y), new ReachTile(sv.g, Interaction: true), ResourceVector.Empty, ignoreWater: true);
            T("30 行深水井:没材料回不来就不下去", !noWayBack.Ready, $"{noWayBack.Result.Status} breath={noWayBack.Result.BreathFiltered} {Kinds(noWayBack.Result)}");
            // 浅的水下目标(湖底 7 格深、跳得出去)照样去:深湖中间湖底一格当目标
            var lakeBottom = RoutePlanner.Plan(lv.view, profile, AnchorPose.OnGround(lv.s.X, lv.s.Y), new StandAt(new TilePos(15, 12)), ResourceVector.Empty, ignoreWater: true);
            T("湖底目标跳得出来就去", lakeBottom.Ready, $"{lakeBottom.Result.Status} {Kinds(lakeBottom.Result)}");

            // 总开关 /nav_caps {"swim":false}(EdgeGen.SwimOn):关掉回到 11-22 以前,深湖只能搭着过去,4 格深的水不用材料出不来
            EdgeGen.SwimOn = false;
            try
            {
                var off = RoutePlanner.Plan(lv.view, profile, AnchorPose.OnGround(lv.s.X, lv.s.Y), new StandAt(lv.g), stock, ignoreWater: true);
                T("游泳关:深湖不游(要搭)", !off.Ready || off.Result.Path.Any(e => e.Consumption.KindCount > 0), $"{off.Result.Status} {Kinds(off.Result)}");
                var pool = Pool();
                var offOut = RoutePlanner.Plan(pool.view, profile, AnchorPose.OnGround(10, 9), new StandAt(new TilePos(15, pool.s.Y)), ResourceVector.Empty);
                T("游泳关:没材料爬不出 4 格深的水", !offOut.Ready, $"{offOut.Result.Status} {Kinds(offOut.Result)}");
            }
            finally { EdgeGen.SwimOn = true; }
        }

        // 这条边身体经过水(落点或竖直经过的段)
        static bool EdgeWet(GridView view, NavEdge e)
        {
            var w = new GridOverlay(view);
            if ((w.BodyFlags(e.To.Tile.X, e.To.Tile.Y, 2, 3) & NavCellFlags.Water) != 0) return true;
            foreach (var s in e.Sweeps)
                for (int f = Math.Min(s.FromFeet, s.ToFeet); f <= Math.Max(s.FromFeet, s.ToFeet); f++)
                    if ((w.BodyFlags(s.Col, f, 2, 3) & NavCellFlags.Water) != 0) return true;
            return false;
        }

        // 翅膀巡航(CruiseSim):平地上飞 100 格,刹在目标上方落下;中间有堵高墙就不飞
        // 11-07 测试存档地下金箱:网挡在箱子前面(网不让碰也不让清)、箱子在四面封死的木屋里(墙是"盖的",普通几轮不让拆),
        // 两种都是规划搜满 12 秒没结果
        static void CaveCabins()
        {
            const int width = 40, height = 30, y = 20;
            var rock = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 26);
            var pick = new NavProfile() with { PickPower = 100 };

            // 3 格高的通道,中间一列网
            var web = new NavCell(NavCellFlags.Cut | NavCellFlags.Hazard | NavCellFlags.Occupied | NavCellFlags.Web, 10);
            var tunnel = new NavCell[width * height];
            for (int row = 0; row < height; row++)
                for (int col = 0; col < width; col++)
                    tunnel[row * width + col] = row >= y - 2 && row <= y && col >= 2 && col <= 37 ? (col == 20 ? web : default) : rock;
            var tunnelView = new GridView(0, 0, width, height, tunnel);
            var through = RoutePlanner.Plan(tunnelView, pick, AnchorPose.OnGround(5, y), new StandAt(new TilePos(30, y)), ResourceVector.Empty);
            T("网挡路时有镐就清掉过去", through.Ready && through.Result.Path.Any(e => e.Edits.Any(d => d.Tile.X == 20 && d.Kind == EditKind.Clear)),
                through.Result.Status.ToString());
            var bare = RoutePlanner.Plan(tunnelView, new NavProfile(), AnchorPose.OnGround(5, y), new StandAt(new TilePos(30, y)), ResourceVector.Empty, default, false, true);
            T("不挖时身子照旧不穿网", !bare.Ready, bare.Result.Status.ToString());
            bool clearWeb = TileRules.CanClear(new GridOverlay(tunnelView), new TilePos(20, y), pick);
            var mineCell = web with { Flags = web.Flags & ~NavCellFlags.Web };
            bool clearMine = TileRules.CanClear(new GridOverlay(new GridView(20, y, 1, 1, new[] { mineCell })), new TilePos(20, y), pick);
            T("网能清,没有网标记的危险格还是不清", clearWeb && !clearMine, $"{clearWeb} {clearMine}");

            // 洞里一间木屋:外壳一格厚,里面 9x6,四面封死
            NavCell[] Cave(NavCell shell, bool gap, bool crack = false)
            {
                var cells = new NavCell[width * height];
                for (int row = 0; row < height; row++)
                    for (int col = 0; col < width; col++)
                    {
                        bool open = row >= 8 && row <= y && col >= 2 && col <= 37;
                        bool wall = row >= 12 && row <= 19 && col >= 22 && col <= 32;
                        bool inside = row >= 13 && row <= 18 && col >= 23 && col <= 31;
                        cells[row * width + col] = !open ? rock : wall && !inside ? shell : default;
                    }
                if (gap) for (int row = 16; row <= 18; row++) cells[row * width + 22] = default;   // 3 格高的门洞,人走得出去
                if (crack) cells[17 * width + 22] = default;                                         // 1 格的缝,人钻不过
                return cells;
            }
            var built = rock with { Flags = rock.Flags | NavCellFlags.Built, MineTicks = 10 };
            var start = AnchorPose.OnGround(5, y);
            var goal = new StandAt(new TilePos(26, 18));
            var cabin = new GridView(0, 0, width, height, Cave(built, false));
            bool sealedBuilt = RoutePlanner.SealedPocket(new GridOverlay(cabin), goal, start, pick, out bool shellBuilt);
            T("封死的木屋认得出来", sealedBuilt && shellBuilt, $"{sealedBuilt} {shellBuilt}");
            bool sealedRock = RoutePlanner.SealedPocket(new GridOverlay(new GridView(0, 0, width, height, Cave(rock, false))), goal, start, pick, out bool shellRock);
            T("天然石洞封死也认得出,但不算盖的", sealedRock && !shellRock, $"{sealedRock} {shellRock}");
            T("墙上有人走得过的门洞就不算封死", !RoutePlanner.SealedPocket(new GridOverlay(new GridView(0, 0, width, height, Cave(built, true))), goal, start, pick, out _));
            T("一格的缝人钻不过,还算封死", RoutePlanner.SealedPocket(new GridOverlay(new GridView(0, 0, width, height, Cave(built, false, true))), goal, start, pick, out bool crackBuilt) && crackBuilt);
            T("人在屋里不算封死", !RoutePlanner.SealedPocket(new GridOverlay(cabin), goal, AnchorPose.OnGround(24, 18), pick, out _));
            var into = RoutePlanner.Plan(cabin, pick, start, goal, ResourceVector.Empty);
            T("封死的木屋直接拆墙进去", into.Ready && into.Result.Path.Any(e => e.TilesCleared > 0), into.Result.Status.ToString());
            // 执行前复核要按规划时的配置:路线标了"要拆盖的",拆墙那条边按允许拆复核才成立
            var wallEdge = into.Result.Path.FirstOrDefault(e => e.Edits.Any(d => cabin[d.Tile.X, d.Tile.Y].Has(NavCellFlags.Built)));
            var live = new GridOverlay(cabin);
            T("路线标了要拆盖的,按允许拆复核才成立", into.DigBuilt && wallEdge != null
                && wallEdge.PreconditionsHold(live, ResourceVector.Empty, pick with { DigBuilt = true })
                && !wallEdge.PreconditionsHold(live, ResourceVector.Empty, pick),
                $"{into.DigBuilt} {wallEdge?.Kind}");
            var keepOut = RoutePlanner.Plan(cabin, pick, start, goal, ResourceVector.Empty, default, false, false, true);
            T("noMine 还是不拆", !keepOut.Result.Path.Any(e => e.TilesCleared > 0), keepOut.Result.Status.ToString());
        }

        static void Cruises()
        {
            GridView Flat(int width, int height, int ground, Func<int, int, bool> extra = null)
            {
                var cells = new NavCell[width * height];
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        bool solid = y >= ground || x == 0 || x == width - 1 || (extra?.Invoke(x, y) ?? false);
                        cells[y * width + x] = solid ? new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 30) : NavCell.Air;
                    }
                return new GridView(3000, 200, width, height, cells);
            }
            var p = Winged() with { SprintSpeed = 6f, MaxRunSpeed = 3.81f, RunAcceleration = 0.102f, WingRunSpeed = 6.25f };
            var view = Flat(240, 100, 90);
            var start = AnchorPose.OnGround(3010, 289).BodyBox(p);
            bool unk = false;
            double target = 3110 * 16 + 8;
            var plan = CruiseSim.Plan(new GridOverlay(view), p, start.Left, start.Top, 0, 1, target, ref unk);
            T("平地巡航有计划", plan != null, "");
            if (plan != null)
            {
                Console.WriteLine($"  巡航 100 格:落 ({plan.LandCol},{plan.LandRow}) 最高脚行 {plan.ApexRow} 用时 {plan.Ticks} 帧 横速最快 {plan.MaxSpeed:0.00} 平均 {(plan.LandCol - 3010) * 16.0 / plan.Ticks:0.00}px/帧");
                T("落在目标附近", Math.Abs(plan.LandCol - 3110) <= 3 && plan.LandRow == 289, $"({plan.LandCol},{plan.LandRow})");
                T("横速冲到翅膀上限附近", plan.MaxSpeed > 6.0, $"{plan.MaxSpeed:0.00}");
                T("比走路快(平均 4px/帧以上)", (plan.LandCol - 3010) * 16.0 / plan.Ticks > 4.0, $"{(plan.LandCol - 3010) * 16.0 / plan.Ticks:0.00}");
            }
            var walled = Flat(240, 100, 90, (x, y) => x == 3060 - 3000 && y < 90);
            bool unk2 = false;
            var blocked = CruiseSim.Plan(new GridOverlay(walled), p, start.Left, start.Top, 0, 1, target, ref unk2);
            T("中间一堵到顶的墙:在墙前刹车落下", blocked != null && blocked.LandCol < 3059 && blocked.LandCol > 3030 && blocked.LandRow == 289, blocked == null ? "null" : $"落 ({blocked.LandCol},{blocked.LandRow})");
            // 起飞点右边 2 格有堵 8 格高的墙(房子):不先直升就只能原地蹦一下;先直升 40 帧就飞过去了
            var house = Flat(240, 100, 90, (x, y) => x == 3013 - 3000 && y >= 82);
            bool unk4 = false, unk5 = false;
            var flat0 = CruiseSim.Plan(new GridOverlay(house), p, start.Left, start.Top, 0, 1, target, ref unk4, 0);
            var rise40 = CruiseSim.Plan(new GridOverlay(house), p, start.Left, start.Top, 0, 1, target, ref unk5, 40);
            Console.WriteLine($"  起飞旁边有墙:不直升落 {(flat0 == null ? "null" : flat0.LandCol.ToString())} 先直升40帧落 {(rise40 == null ? "null" : rise40.LandCol.ToString())}");
            // 有了 ClimbOver(前面有挡就原地往上爬),不先直升也能飞过去
            T("起飞旁边有墙也能飞远", rise40 != null && Math.Abs(rise40.LandCol - 3110) <= 3 && flat0 != null && Math.Abs(flat0.LandCol - 3110) <= 3, $"{flat0?.LandCol} {rise40?.LandCol}");
            var lowWall = Flat(240, 100, 90, (x, y) => x == 3060 - 3000 && y >= 80);
            bool unk3 = false;
            var over = CruiseSim.Plan(new GridOverlay(lowWall), p, start.Left, start.Top, 0, 1, target, ref unk3);
            T("10 格矮墙飞得过去", over != null && Math.Abs(over.LandCol - 3110) <= 3, over == null ? "null" : $"({over.LandCol},{over.LandRow})");
            // 前面一堵 40 行高的崖(崖顶平台往右延伸):没钩爪就落在崖脚;有钩爪滑翔时钩崖壁补满翅膀,直接飞上崖顶
            var cliff = Flat(260, 100, 90, (x, y) => x >= 3150 - 3000 && y >= 50);
            double cliffTarget = 3200 * 16 + 8;
            bool unk6 = false, unk7 = false;
            var noHook = CruiseSim.Plan(new GridOverlay(cliff), p, start.Left, start.Top, 0, 1, cliffTarget, ref unk6);
            var tr = new List<string>();
            var hooked = CruiseSim.Plan(new GridOverlay(cliff), p with { HookRangePx = 440f, HookShootSpeed = 14f }, start.Left, start.Top, 0, 1, cliffTarget, ref unk7, out _, 0, tr.Add);
            if (Environment.GetEnvironmentVariable("CRUISE_TRACE") == "1") tr.ForEach(Console.WriteLine);
            Console.WriteLine($"  前面有崖:没钩爪落 {(noHook == null ? "null" : $"({noHook.LandCol},{noHook.LandRow})")} 有钩爪落 {(hooked == null ? "null" : $"({hooked.LandCol},{hooked.LandRow}) 补翅膀{hooked.Refuels}次")}");
            T("没钩爪落在崖脚", noHook != null && noHook.LandCol < 3150 && noHook.LandRow == 289, noHook == null ? "null" : $"({noHook.LandCol},{noHook.LandRow})");
            T("有钩爪空中补翅膀飞上崖顶", hooked != null && hooked.Refuels >= 1 && hooked.LandRow == 249 && hooked.LandCol > 3150, hooked == null ? "null" : $"({hooked.LandCol},{hooked.LandRow}) 补{hooked.Refuels}");

            // 主播截图那种:头顶 8 行有一层实心(天桥、草皮)盖到 3080 列。顶着它横飞,出了遮挡再往上,照样飞到目标
            var roofed = Flat(240, 100, 90, (x, y) => y == 81 && x < 3080 - 3000);
            bool unk8 = false;
            var under = CruiseSim.Plan(new GridOverlay(roofed), p, start.Left, start.Top, 0, 1, target, ref unk8, out string whyRoof);
            Console.WriteLine($"  头顶有一层:{(under == null ? "null " + whyRoof : $"落 ({under.LandCol},{under.LandRow}) {under.Ticks}帧")}");
            T("头顶被挡也能起飞(顶着横飞,翅膀用完落下)", under != null && under.LandCol >= 3060 && under.LandRow == 289, under == null ? whyRoof : $"({under.LandCol},{under.LandRow})");
            bool unk9 = false;
            var underHook = CruiseSim.Plan(new GridOverlay(roofed), p with { HookRangePx = 440f, HookShootSpeed = 14f }, start.Left, start.Top, 0, 1, target, ref unk9);
            Console.WriteLine($"  头顶有一层+钩爪:{(underHook == null ? "null" : $"落 ({underHook.LandCol},{underHook.LandRow}) 补{underHook.Refuels}次")}");
            T("头顶被挡有钩爪:钩顶补翅膀飞到目标", underHook != null && Math.Abs(underHook.LandCol - 3110) <= 3 && underHook.Refuels >= 1, underHook == null ? "null" : $"({underHook.LandCol},{underHook.LandRow}) 补{underHook.Refuels}");

            // 刹车规则:离目标还剩刹车距离才刹
            T("刹车距离随速度变长", CruiseSim.BrakeDistance(6, p) > CruiseSim.BrakeDistance(3, p) && CruiseSim.BrakeDistance(0, p) == 0);

            // 【悬浮板悬停横移】(11-11):飞行 170 帧、翼速 6.5、悬停 10 / ×10、升速 1.66(wingsLogic 22)。
            // 直播 #216:不会悬停时一直按跳往上冲,40 列一跳升 70 行,远的航点冲出快照顶(72 行)全判 unknown
            var hb = p with { WingTimeMax = 170, WingRunSpeed = 6.5f, WingMaxRiseMult = 1.66f, HoverRunSpeed = 10f, HoverAccelMult = 10f };
            var hbNoHover = hb with { HoverRunSpeed = 0f, HoverAccelMult = 0f };
            var sky72 = Flat(240, 80, 72);   // 地面上方只有 72 行(和 NavRunner.CruiseSkyRows 一样),再往上是快照外
            var hs = AnchorPose.OnGround(3010, 271).BodyBox(hb);
            double far = 3150 * 16 + 8;
            bool u1 = false, u2 = false;
            var htr = new List<string>();
            var hov = CruiseSim.Plan(new GridOverlay(sky72), hb, hs.Left, hs.Top, 0, 1, far, ref u1, out string whyHov, 0, htr.Add);
            if (Environment.GetEnvironmentVariable("CRUISE_TRACE") == "1") htr.ForEach(Console.WriteLine);
            var old = CruiseSim.Plan(new GridOverlay(sky72), hbNoHover, hs.Left, hs.Top, 0, 1, far, ref u2, out string whyOld);
            Console.WriteLine($"  悬浮板 140 列:悬停 {(hov == null ? "null " + whyHov : $"落 ({hov.LandCol},{hov.LandRow}) 最高脚行 {hov.ApexRow} {hov.Ticks}帧 最快 {hov.MaxSpeed:0.0}")};" +
                $" 不悬停 {(old == null ? "null " + whyOld : $"落 ({old.LandCol},{old.LandRow}) 最高脚行 {old.ApexRow} {old.Ticks}帧")}");
            // 170 帧悬停 ×10 ≈ 106 列,用完滑翔落下;140 列一口气到不了,但不能再被快照顶挡住
            T("悬浮板 140 列一跳飞过 120 列", hov != null && hov.LandCol >= 3130 && hov.LandRow == 271, hov == null ? whyHov : $"({hov.LandCol},{hov.LandRow})");
            bool u4 = false;
            var near = CruiseSim.Plan(new GridOverlay(sky72), hb, hs.Left, hs.Top, 0, 1, 3110 * 16 + 8, ref u4, out string whyNear);
            Console.WriteLine($"  悬浮板 100 列:{(near == null ? "null " + whyNear : $"落 ({near.LandCol},{near.LandRow}) 最高脚行 {near.ApexRow} {near.Ticks}帧")}");
            T("悬浮板 100 列落准(悬停刹车)", near != null && Math.Abs(near.LandCol - 3110) <= 2 && near.LandRow == 271, near == null ? whyNear : $"({near.LandCol},{near.LandRow})");
            T("悬停不往高处冲(最高离地 12 行以内)", hov != null && 271 - hov.ApexRow <= 12, hov == null ? "null" : $"升 {271 - hov.ApexRow} 行");
            T("悬停横速到 9 以上", hov != null && hov.MaxSpeed > 9.0, hov == null ? "null" : $"{hov.MaxSpeed:0.00}");
            T("悬停平均 7px/帧以上", hov != null && (hov.LandCol - 3010) * 16.0 / hov.Ticks > 7.0, hov == null ? "null" : $"{(hov.LandCol - 3010) * 16.0 / hov.Ticks:0.00}");
            // 10 格矮墙:悬停看到前面低处有挡就回去往上升,翻过墙再接着悬停
            var hwall = Flat(240, 80, 72, (x, y) => x == 3080 - 3000 && y >= 62);
            bool u3 = false;
            var hover2 = CruiseSim.Plan(new GridOverlay(hwall), hb, hs.Left, hs.Top, 0, 1, far, ref u3, out string whyWall);
            Console.WriteLine($"  悬浮板 + 10 格矮墙:{(hover2 == null ? "null " + whyWall : $"落 ({hover2.LandCol},{hover2.LandRow}) 最高脚行 {hover2.ApexRow} {hover2.Ticks}帧")}");
            T("悬浮板翻过 10 格矮墙", hover2 != null && hover2.LandCol > 3100 && hover2.LandRow == 271, hover2 == null ? whyWall : $"({hover2.LandCol},{hover2.LandRow})");
            T("悬停刹车比松手刹车短得多", CruiseSim.BrakeDistance(10, hb, true) < CruiseSim.BrakeDistance(10, hb, false) / 3,
                $"{CruiseSim.BrakeDistance(10, hb, true):0} vs {CruiseSim.BrakeDistance(10, hb, false):0}");
        }

        static void Grapples()
        {
            // 12 格崖(和 Climbing 里那张一样,头顶只有 4 行):没材料、有钩爪 → 钩崖顶边沿翻上去
            var c12 = Map(Cliff(12));
            var none = Go(c12.view, c12.s, new StandAt(c12.g), Items());
            T("12 格崖没材料没钩爪到不了", none.Status != SearchStatus.Complete, $"{none.Status}");
            var hook = Arrive("12 格崖钩上去", c12.view, c12.s, new StandAt(c12.g), Items(), EdgeKind.Grapple, Hooked());
            var g = hook.Path.FirstOrDefault(e => e.Kind == EdgeKind.Grapple);
            if (g != null)
            {
                var plan = g.Grapple;
                T("钩点在崖顶边沿", plan.Hook.X == 11 && plan.Hook.Y <= c12.g.Y + 2, $"hook=({plan.Hook.X},{plan.Hook.Y}) aim=({plan.AimX:0},{plan.AimY:0}) goal=({c12.g.X},{c12.g.Y})");
                T("钩爪边执行前能重放", GrappleSim.Replays(new GridOverlay(c12.view), plan));
                Console.WriteLine($"  钩崖 hook=({plan.Hook.X},{plan.Hook.Y}) 拉{plan.PullTicks} 空中{plan.AirTicks} hold={plan.ReleaseHold} 落({plan.LandCol},{plan.LandRow}) 共{plan.Ticks}tick");
            }
            // 11-23 起有"起跳空中出钩"(跳 6 行多再钩 120px 够得着 12 格崖顶),射程不够这条只在它关着时成立
            bool jhWas = EdgeGen.JumpHooks;
            EdgeGen.JumpHooks = false;
            var shortHook = Go(c12.view, c12.s, new StandAt(c12.g), Items(), Hooked(120f));
            EdgeGen.JumpHooks = jhWas;
            T("射程不够钩不上(起跳出钩关)", shortHook.Status != SearchStatus.Complete, $"{shortHook.Status} {Kinds(shortHook)}");
            var shortJump = Go(c12.view, c12.s, new StandAt(c12.g), Items(), Hooked(120f));
            Console.WriteLine($"  射程 120 起跳出钩开着:{shortJump.Status} {Kinds(shortJump)}");

            // 头顶 9 行有一块平台:钩平台拉进去,跳上去
            var plat = Map(
                "#....................#",
                "#.........G..........#",
                "#........~~~~........#",
                "#....................#",
                "#....................#",
                "#....................#",
                "#....................#",
                "#....................#",
                "#....................#",
                "#....................#",
                "#....................#",
                "#.........P..........#",
                "######################");
            var up = Arrive("钩头顶平台", plat.view, plat.s, new StandAt(plat.g), Items(), EdgeKind.Grapple, Hooked());
            if (up.Path.FirstOrDefault(e => e.Kind == EdgeKind.Grapple) is { } pe)
                T("钩的是平台", pe.Grapple.Platform && plat.view[pe.Grapple.Hook.X, pe.Grapple.Hook.Y].Has(NavCellFlags.PlatTop), $"({pe.Grapple.Hook.X},{pe.Grapple.Hook.Y})");

            // 测试存档实测(11-07):一格宽的土柱,人在左下方。拉过去要贴在柱子左侧,不能算进柱子里
            var pillar = Map(
                "#...................#",
                "#.........G.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#.........#.........#",
                "#..P......#.........#",
                "#####################");
            var climb = Arrive("钩一格宽的柱子", pillar.view, pillar.s, new StandAt(pillar.g), Items(), EdgeKind.Grapple, Hooked(440f) with { HookShootSpeed = 14f });
            // 同一根柱子,左边一溜斜坡(11-07 洞里实测:原版顺着斜坡把人推上去,模型按整块算,停的地方差 48px)
            {
                var src = pillar.view;
                var cells = new NavCell[src.Width * src.Height];
                for (int yy = 0; yy < src.Height; yy++)
                    for (int xx = 0; xx < src.Width; xx++)
                    {
                        var c = src[src.OriginX + xx, src.OriginY + yy];
                        cells[yy * src.Width + xx] = xx == 10 && c.Has(NavCellFlags.Solid) && yy < src.Height - 1 ? c with { Shape = TileShape.SlopeDownLeft } : c;
                    }
                var slopedView = new GridView(src.OriginX, src.OriginY, src.Width, src.Height, cells);
                bool wasSp = GrappleSim.SlopePull;
                GrappleSim.SlopePull = false;
                var sloped = Go(slopedView, pillar.s, new StandAt(pillar.g), Items(), Hooked(440f) with { HookShootSpeed = 14f });
                T("拉的路上要蹭斜坡就不钩(SlopePull 关)", !sloped.Path.Any(e => e.Kind == EdgeKind.Grapple && e.Grapple.Hook.X == 10), Kinds(sloped));
                // 11-23 SlopePull 开:柱子朝人这面是 ◣ 的直边,按三角形斜块碰撞照墙挡,钩得上(真不真要实机看)
                GrappleSim.SlopePull = true;
                var sloped2 = Go(slopedView, pillar.s, new StandAt(pillar.g), Items(), Hooked(440f) with { HookShootSpeed = 14f });
                GrappleSim.SlopePull = wasSp;
                T("斜块直边朝人当墙钩(SlopePull 开)", sloped2.Path.Any(e => e.Kind == EdgeKind.Grapple && e.Grapple.Hook.X == 10), Kinds(sloped2));
            }
            // 原版钩头按中心 10x10 的框判压没压到格(AI_007),不是 18x18:贴着墙面 6 像素往上飞,不会提前挂到墙上,一直飞到顶上那层
            {
                var solidCell = new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 20);
                NavCell Wall(int x, int yy) => (x == 10 && yy >= 3 && yy <= 13) || (yy == 2 && x >= 8 && x <= 12) ? solidCell : default;
                bool unk = false;
                var hit = GrappleSim.FlyHook(Wall, Hooked(440f), 154, 13 * 16, 154, 0, out _, ref unk);
                T("钩头贴着墙往上飞,挂到顶上那层而不是墙", hit == new TilePos(9, 2), $"{hit}");
                T("桌子书架的顶面挂不上,平台和门挂得上",
                    !GrappleSim.Latchable(new NavCell(NavCellFlags.PlatTop | NavCellFlags.Furniture | NavCellFlags.Occupied))
                    && GrappleSim.Latchable(new NavCell(NavCellFlags.PlatTop | NavCellFlags.Occupied))
                    && GrappleSim.Latchable(new NavCell(NavCellFlags.Door | NavCellFlags.Occupied)));
                T("半砖的钩点在下半格", GrappleSim.HookCenterY(solidCell with { Shape = TileShape.HalfBlock }, 5) == 5 * 16 + 12
                    && GrappleSim.HookCenterY(solidCell, 5) == 5 * 16 + 8);
            }
            if (climb.Path.FirstOrDefault(e => e.Kind == EdgeKind.Grapple) is { } ce)
            {
                var gp = ce.Grapple;
                float pillarLeft = 10 * NavUnits.TilePx;
                Console.WriteLine($"  钩柱 aim=({gp.AimX:0},{gp.AimY:0}) hook=({gp.Hook.X},{gp.Hook.Y}) 挂在 left={gp.HangLeft:0.0} top={gp.HangTop:0.0} 柱左边={pillarLeft}");
                T("挂着时身体在柱子左边", gp.HangLeft + 20f <= pillarLeft + 0.01f, $"right={gp.HangLeft + 20f:0.0}");
            }
            // 和测试存档那次一样的相对位置:横 9 格、高 11 行,钩柱顶那格
            {
                var w9 = new GridOverlay(pillar.view);
                int top9 = pillar.g.Y + 1;
                var start9 = AnchorPose.OnGround(10 - 9, top9 + 11).BodyBox(new NavProfile());
                bool unk9 = false;
                var p9 = GrappleSim.TryPlan(w9, Hooked(440f) with { HookShootSpeed = 14f }, start9, new TilePos(10, top9), -1, false, ref unk9);
                Console.WriteLine(p9 == null ? "  横9高11:没计划" : $"  横9高11 aim=({p9.AimX:0},{p9.AimY:0}) hook=({p9.Hook.X},{p9.Hook.Y}) 挂 left={p9.HangLeft:0.0} top={p9.HangTop:0.0} 柱左边={10 * 16}");
                T("横9高11挂在柱子左边", p9 == null || p9.HangLeft + 20f <= 160.01f, p9 == null ? "" : $"right={p9.HangLeft + 20f:0.0}");
            }

            // 同一根柱子放在游戏里的真实坐标(3188 列,294..305 行):坐标五万多像素时 float 精度只有 0.004px
            {
                int ox = 3150, oy = 260, ww = 80, hh = 60;
                var cells = new NavCell[ww * hh];
                for (int yy = 0; yy < hh; yy++)
                    for (int xx = 0; xx < ww; xx++)
                    {
                        int wx = ox + xx, wy = oy + yy;
                        bool solid = wy >= 306 || (wx == 3188 && wy >= 294);
                        cells[yy * ww + xx] = solid ? new NavCell(NavCellFlags.Solid | NavCellFlags.Occupied, 30) : NavCell.Air;
                    }
                var bigView = new GridView(ox, oy, ww, hh, cells);
                var startBig = AnchorPose.OnGround(3179, 305).BodyBox(new NavProfile());
                bool unkBig = false;
                var pb = GrappleSim.TryPlan(new GridOverlay(bigView), Hooked(440f) with { HookShootSpeed = 14f }, startBig, new TilePos(3188, 294), -1, false, ref unkBig);
                Console.WriteLine(pb == null ? "  真实坐标:没计划" : $"  真实坐标 aim=({pb.AimX:0.0},{pb.AimY:0.0}) hook=({pb.Hook.X},{pb.Hook.Y}) 挂 left={pb.HangLeft:0.0} top={pb.HangTop:0.0} 落({pb.LandCol},{pb.LandRow}) 柱左边={3188 * 16}");
                T("真实坐标挂在柱子左边", pb != null && pb.HangLeft + 20f <= 3188 * 16 + 0.01f, pb == null ? "没计划" : $"right={pb.HangLeft + 20f:0.0}");
            }

            // 改了地形(钩点被挖掉)就不能照原计划执行
            if (g != null)
            {
                var dug = new GridOverlay(c12.view).With(g.Grapple.Hook.X, g.Grapple.Hook.Y, NavCell.Air);
                T("钩点没了重放不成立", !g.PreconditionsHold(dug, Items(), Hooked()));
            }
            ChainGrapples();
            DashJumps();
            BeeFlights();
        }

        // 【连钩】(11-16 主播:"为什么钩爪不能接钩爪的使用二次调整位置")。30 行高的崖,地上一钩够不着崖顶;
        // 半空有一块孤石,站不上去(一格宽)。先钩孤石挂在它下面,再打第二钩钩崖顶边沿翻上去
        static void ChainGrapples()
        {
            var body = new List<string>();
            for (int b = 0; b < 40; b++)
            {
                var row = new char[30];
                for (int x = 0; x < 30; x++)
                {
                    bool wall = x == 0 || x == 29 || b == 39;
                    bool cliff = x >= 20 && b >= 9;
                    // 孤石正上方一格是刺:顶上站不了人(11-23 格角改成原版的先挡横向以后,钩孤石能贴着它滑上去、跳上一格宽的孤石顶站住,就不用连钩了)
                    bool rock = x == 8 && b == 19, spike = x == 8 && b == 18;
                    row[x] = wall || cliff || rock ? '#' : spike ? '^' : '.';
                }
                if (b == 8) row[24] = 'G';
                if (b == 38) row[17] = 'P';
                body.Add(new string(row));
            }
            var m = Map(body.ToArray());
            var prof = Hooked();
            bool was = EdgeGen.ChainGrapples;
            try
            {
                EdgeGen.ChainGrapples = false;
                var off = Go(m.view, m.s, new StandAt(m.g), Items(), prof);
                T("连钩关掉时上不去", off.Status != SearchStatus.Complete, $"{off.Status} {Kinds(off)}");
                EdgeGen.ChainGrapples = true;
                var on = Arrive("连钩上 30 行崖", m.view, m.s, new StandAt(m.g), Items(), EdgeKind.Grapple, prof);
                var ce = on.Path.FirstOrDefault(e => e.Kind == EdgeKind.Grapple && e.Grapple.Chained);
                T("用的是连钩", ce != null, Kinds(on));
                if (ce != null)
                {
                    var gp = ce.Grapple;
                    Console.WriteLine($"  连钩 第一钩({gp.Lead.Hook.X},{gp.Lead.Hook.Y}) 挂 left={gp.Lead.HangLeft:0.0} top={gp.Lead.HangTop:0.0} 拉{gp.Lead.PullTicks}"
                        + $" → 第二钩({gp.Hook.X},{gp.Hook.Y}) 挂上时 top={gp.LatchTop:0.0} 拉{gp.PullTicks} 落({gp.LandCol},{gp.LandRow}) 共{gp.Ticks}tick");
                    T("连钩用到了孤石", gp.Lead.Hook == new TilePos(8, 23) || gp.Hook == new TilePos(8, 23), $"({gp.Lead.Hook.X},{gp.Lead.Hook.Y})→({gp.Hook.X},{gp.Hook.Y})");
                    T("连钩能重放", GrappleSim.Replays(new GridOverlay(m.view), gp));
                    var noRock = new GridOverlay(m.view).With(8, 23, NavCell.Air).With(8, 22, NavCell.Air);
                    T("孤石没了连钩重放不成立", !GrappleSim.Replays(noRock, gp));
                }
                // 双钩(Swap):第一钩不收、人不掉,第二钩挂上时旧钩收掉,只往新钩拉;
                // 其余多钩类(Both):两钩都挂着,拉向两钩中点
                foreach (var (kind, name) in new[] { (HookChainKind.Swap, "双钩"), (HookChainKind.Both, "多钩") })
                {
                    var multi = prof with { HookChain = kind };
                    var don = Go(m.view, m.s, new StandAt(m.g), Items(), multi);
                    var de = don.Path.FirstOrDefault(e => e.Kind == EdgeKind.Grapple && e.Grapple.Chained);
                    Console.WriteLine($"  {name}连钩:{don.Status} {Kinds(don)}" + (de == null ? "" :
                        $" 第一钩({de.Grapple.Lead.Hook.X},{de.Grapple.Lead.Hook.Y}) 第二钩({de.Grapple.Hook.X},{de.Grapple.Hook.Y}) 拉向({de.Grapple.PullX:0},{de.Grapple.PullY:0}) 落({de.Grapple.LandCol},{de.Grapple.LandRow})"));
                    // 多钩(Both)拉向两钩中点:孤石在 8 列、崖边在 20 列,中点离崖顶 6 行 6 列,松手跳不上去,这张图上本来就上不去(11-23 格角按原版改了以后,人挂在孤石侧面而不是钻到底下,中点跟着变)。只查双钩
                    if (kind == HookChainKind.Swap) T(name + "连钩上崖", don.Status == SearchStatus.Complete && de != null && !de.Grapple.BothHooks, Kinds(don));
                    else if (de != null) T(name + "连钩是两钩一起挂", de.Grapple.BothHooks, Kinds(don));
                    if (de != null)
                    {
                        T(name + "连钩能重放", GrappleSim.Replays(new GridOverlay(m.view), de.Grapple));
                        T(name + "挂第二钩时人没掉", de.Grapple.LatchTop == de.Grapple.Lead.HangTop);
                        T(name + "拉向" + (kind == HookChainKind.Both ? "两钩中点" : "新钩"),
                            kind == HookChainKind.Both ? de.Grapple.PullX != de.Grapple.HookX : de.Grapple.PullX == de.Grapple.HookX);
                    }
                }
            }
            finally { EdgeGen.ChainGrapples = was; }
        }

        // 【冲刺边】(11-16):克苏鲁之盾起冲 14.5,空中也能冲。16 格宽的岩浆坑普通跳过不去,冲刺跳过得去
        static void DashJumps()
        {
            var body = new List<string>();
            for (int b = 0; b < 10; b++)
            {
                var row = new char[60];
                for (int x = 0; x < 60; x++)
                {
                    bool wall = x == 0 || x == 59;
                    bool pit = x >= 20 && x < 36;
                    bool ground = b >= 6 && !pit || b == 9;
                    row[x] = wall || ground ? 'U' : pit && b >= 7 ? 'L' : '.';
                }
                if (b == 5) { row[8] = 'P'; row[50] = 'G'; }
                body.Add(new string(row));
            }
            var m = Map(body.ToArray());
            var plain = new NavProfile();
            T("没冲刺没有飞行表", JumpTable.For(plain).Flight == null);
            var off = Go(m.view, m.s, new StandAt(m.g), Items(), plain);
            T("没冲刺过不去 16 格岩浆坑", off.Status != SearchStatus.Complete, $"{off.Status} {Kinds(off)}");
            var dash = new NavProfile { DashSpeed = 14.5f };
            var table = JumpTable.For(dash);
            T("有冲刺有飞行表(只放冲刺原语)", table.Flight != null && table.Flight.Keys.All(k => table.Flight.Get(k.Dx, k.Dy).All(p => p.DashAt > 0)),
                $"prims={table.Flight?.PrimCount}");
            int far = table.Flight.Keys.Where(k => k.Dy == 0).Max(k => Math.Abs(k.Dx));
            Console.WriteLine($"  冲刺表 {table.Flight.PrimCount} 条,同一行最远 {far} 格(普通跳 {table.Keys.Where(k => k.Dy == 0).Max(k => Math.Abs(k.Dx))} 格)");
            T("冲刺跳同一行能远到 18 格以上", far >= 18, $"{far}");
            if (Environment.GetEnvironmentVariable("DASH_TRACE") == "1")
            {
                var g = new NavProfile { DashSpeed = 14.5f, Gravity = 0.36f, MaxRunSpeed = 3.15f, SprintSpeed = 3f, RunAcceleration = 0.084f, RunSlowdown = 0.2f };
                foreach (var pr in JumpTable.For(g).Flight.Get(21, 0).Where(p => p.DashAt == 1 && p.RunUpTiles == 0))
                {
                    var tr = JumpTable.TrackFor(g, pr, 60);
                    Console.WriteLine($"  模型 (21,0) hold={pr.HoldTicks} steerTicks={pr.SteerTicks} LandLeft={pr.LandLeft:0.0} LandDx={pr.LandDx} Ticks={pr.Ticks} 轨迹:" + string.Join(" ", tr.Take(58).Select((v, i) => $"{i + 1}:{v:0.0}")));
                }
            }
            var on = Arrive("冲刺跳过岩浆坑", m.view, m.s, new StandAt(m.g), Items(), EdgeKind.Jump, dash);
            var de = on.Path.FirstOrDefault(e => e.Kind == EdgeKind.Jump && e.Jump.DashAt > 0);
            T("用的是冲刺跳", de != null, Kinds(on));
            if (de != null)
            {
                var pr = de.Jump;
                Console.WriteLine($"  冲刺跳 ({de.From.Tile.X},{de.From.Tile.Y})→({de.To.Tile.X},{de.To.Tile.Y}) hold={pr.HoldTicks} 冲刺@{pr.DashAt} 冲完@{pr.DashEnd} run={pr.RunUpTiles} 共{pr.Ticks}tick");
                T("冲刺原语耗时算到冷却好", pr.Ticks >= pr.DashEnd + dash.DashCooldown);
                var tr = JumpTable.TrackFor(dash, pr, pr.DashAt + 2);
                float v = pr.DashAt >= 2 ? tr[pr.DashAt - 1] - tr[pr.DashAt - 2] : float.NaN;
                T("重放里冲刺那帧横速 14.5", pr.DashAt < 2 || MathF.Abs(MathF.Abs(v) - 14.5f) < 0.01f, $"{v:0.000}");
            }
        }

        // 【骑蜂飞】(11-16):涂蜜护目镜。30 行高的崖没翅膀没钩爪上不去,骑蜂飞得上去;骑着在空中是悬停物理(松开跳不往下掉)
        static void BeeFlights()
        {
            var body = new List<string>();
            for (int b = 0; b < 40; b++)
            {
                var row = new char[30];
                for (int x = 0; x < 30; x++)
                    row[x] = x == 0 || x == 29 || b == 39 || x >= 20 && b >= 9 ? 'U' : '.';
                if (b == 8) row[24] = 'G';
                if (b == 38) row[3] = 'P';
                body.Add(new string(row));
            }
            var m = Map(body.ToArray());
            var off = Go(m.view, m.s, new StandAt(m.g), Items(), new NavProfile());
            T("没蜜蜂上不去 30 行崖", off.Status != SearchStatus.Complete, $"{off.Status} {Kinds(off)}");
            var bee = new NavProfile { BeeFlyTicks = 320 };
            var table = JumpTable.For(bee);
            T("有蜜蜂有飞行表(只放骑蜂原语)", table.Flight != null && table.Flight.Keys.All(k => table.Flight.Get(k.Dx, k.Dy).All(p => p.Bee && p.FallRows == 0)),
                $"prims={table.Flight?.PrimCount}");
            Console.WriteLine($"  骑蜂表 {table.Flight.PrimCount} 条,最高 {table.Flight.Keys.Min(k => k.Dy)} 行,最远 {table.Flight.Keys.Max(k => Math.Abs(k.Dx))} 列");
            foreach (var (name, prof) in new[] { ("只冲刺", new NavProfile { DashSpeed = 14.5f, Gravity = 0.39f }), ("只骑蜂", new NavProfile { BeeFlyTicks = 320, Gravity = 0.39f }),
                ("冲刺+骑蜂+云朵瓶", new NavProfile { DashSpeed = 14.5f, BeeFlyTicks = 320, ExtraJumps = true, ExtraJumpTicks = 11, Gravity = 0.39f }), ("翅膀", Winged() with { Gravity = 0.39f }) })
            {
                var sw = Stopwatch.StartNew();
                var t = JumpTable.For(prof);
                Console.WriteLine($"  建表 {name}:{sw.ElapsedMilliseconds}ms 飞行表 {t.Flight?.PrimCount} 条");
            }
            if (Environment.GetEnvironmentVariable("BEE_TRACE") == "1")
            {
                var g = new NavProfile { BeeFlyTicks = 320, Gravity = 0.4f, MaxRunSpeed = 3.12f, SprintSpeed = 3f, RunAcceleration = 0.0832f, RunSlowdown = 0.2f };
                foreach (var pr in JumpTable.For(g).Flight.Get(-46, -11).Where(p => p.Bee && p.HoldTicks == 30 && p.BeeCoast == 60))
                {
                    var rep = JumpTable.TrackFor(g, pr, 140);
                    Console.WriteLine($"  模型骑蜂 (-46,-11) steer={pr.Steer}@{pr.SteerDelay}+{pr.SteerTicks} LandLeft={pr.LandLeft:0.0} LandDx={pr.LandDx} Ticks={pr.Ticks} 轨迹:" + string.Join(" ", rep.Select((v, i) => $"{i + 1}:{v:0.0}").Where((_, i) => i % 5 == 4 || i > 125)));
                }
            }
            var on = Arrive("骑蜂上 30 行崖", m.view, m.s, new StandAt(m.g), Items(), EdgeKind.Jump, bee);
            var be = on.Path.FirstOrDefault(e => e.Kind == EdgeKind.Jump && e.Jump.Bee);
            T("用的是骑蜂飞", be != null, Kinds(on));
            if (be != null)
            {
                var pr = be.Jump;
                Console.WriteLine($"  骑蜂 ({be.From.Tile.X},{be.From.Tile.Y})→({be.To.Tile.X},{be.To.Tile.Y}) 按跳{pr.HoldTicks} 悬停{pr.BeeCoast} 方向{pr.Steer}@{pr.SteerDelay}+{pr.SteerTicks} 共{pr.Ticks}tick 扫过{pr.Swept.Length}格 PassFloor={pr.PassFloor.Length}");
                T("骑蜂原语按骑着的身高扫格(4 行)", pr.Swept.Min(c => c.Y) <= pr.ApexRow - 3, $"最高格 {pr.Swept.Min(c => c.Y)} apex {pr.ApexRow}");
                T("骑蜂降落也记 PassFloor(平台会接住)", pr.PassFloor.Length > 0);
            }
        }

        static void Bench()
        {
            var rows = new List<string>();
            var random = new Random(7);
            for (int y = 0; y < 40; y++)
            {
                var c = new char[64];
                for (int x = 0; x < 64; x++)
                {
                    bool border = x == 0 || x == 63 || y == 0 || y == 39;
                    int ground = 26 + (int)(6 * Math.Sin(x / 7.0)) + (int)(3 * Math.Sin(x / 2.3));
                    c[x] = border || (y >= ground && random.Next(100) < 96) ? '#' : '.';
                }
                rows.Add(new string(c));
            }
            var view = Scenario.ParseMap(rows.ToArray(), out _, out _);
            var world = new GridOverlay(view);
            int Floor(int x)
            {
                for (int y = 1; y < view.Height - 1; y++)
                    if (world.CanStand(x, y)) return y;
                return 1;
            }

            var start = new TilePos(3, Floor(3));
            var goal = new TilePos(59, Floor(59));
            foreach (var (name, stock, pick, wings) in new[]
            {
                ("无材料", Items(), 0, false),
                ("有材料", Items(plat: 50, solid: 50), 0, false),
                ("材料加镐", Items(plat: 50, solid: 50), 40, false),
                ("翅膀钩爪", Items(), 0, true),
                ("翅膀钩爪加材料镐", Items(plat: 50, solid: 50), 40, true)
            })
            {
                // 走完整流程:普通权重搜不完会转贪心,和实际运行一致
                var scene = new Scenario
                {
                    Name = "bench-" + name,
                    View = view,
                    Start = start,
                    Goal = goal,
                    Stock = stock,
                    Profile = wings ? Winged(360f) with { PickPower = pick } : new NavProfile { PickPower = pick },
                    Expect = "arrived",
                    MaxDescent = 40
                };
                NavProfiler.Enabled = true; NavProfiler.Reset();
                var run = Harness.Run(scene, new RunConfig(PriceTableCost.Mid, 12, 24));
                Console.WriteLine("    profile: " + NavProfiler.Report());
                NavProfiler.Enabled = false;
                var violations = Harness.Audit(scene, run);
                Console.WriteLine($"  bench[{name}] {run.Outcome} exp={run.Expanded} replans={run.Replans} {run.PlanMs:0}ms");
                T("bench " + name, Harness.Passed(scene, run, violations), $"{run.Outcome} {run.FailReason}");
            }
        }
    }
}
#endif
