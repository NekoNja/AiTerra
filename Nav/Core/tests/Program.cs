// 离线 A/B 运行器。只在 Harness.csproj 里编译:mod 工程也会扫到这个文件,没有 NAV_HARNESS 时内容为空。
// 场景格式见 导航测试协议.md。三个硬门槛在 Harness.Audit 里独立回放判定,任一违反该配置判不合格。
#if NAV_HARNESS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AiTerra.Nav.Core;
using AiTerra.Nav.Core.Tests;


namespace AiTerra.Nav.Core.Tests
{
    // 场景文件的格式见 导航测试协议.md 第 1 节。
    // 协议之外加了几处:profile 可写 pick=N axe=N;地图可用 U 挖不动、L 岩浆、^ 尖刺、? 未知、b 背景墙;
    // # group: ab 表示区分配置用的场景;# legs: x y; x y 是到达 goal 之后依次要去的目标。
    // 写错的场景直接报错,不猜,否则算法问题和场景问题分不开。
    public sealed class Scenario
    {
        public const int MineTicks = 26;
        public const int GrassTicks = 8;
        public const int TreeTicks = 60;

        public string Name { get; init; }
        public GridView View { get; init; }
        public TilePos Start { get; init; }
        public TilePos Goal { get; init; }
        public ResourceVector Stock { get; init; }
        public NavProfile Profile { get; init; }
        public string Expect { get; init; }
        public int MaxDescent { get; init; }

        // 空是协议的基线场景,必须全过;ab 是用来区分配置的,允许不同配置结果不同
        public string Group { get; init; } = "";

        // 连续任务依次要到的目标,中途不补给,铺的绳和放的方块留在世界里
        public IReadOnlyList<TilePos> Legs { get; init; }
        public IReadOnlyList<TilePos> AllGoals => Legs ?? new[] { Goal };
        public bool IsBaseline => Group.Length == 0;

        public static readonly NavMaterials Materials = new();
        public static int RopeItem => Materials.RopeItem;
        public static int PlatformItem => Materials.PlatformItem;
        public static int SolidItem => Materials.SolidItems[0];

        public static Scenario Load(string path)
        {
            string fallback = Path.GetFileNameWithoutExtension(path);
            return Parse(File.ReadAllText(path), fallback);
        }

        public static Scenario Parse(string text, string fallbackName)
        {
            var lines = text.Replace("\r", "").Split('\n');
            int split = Array.IndexOf(lines, "---");
            if (split < 0) throw new FormatException($"{fallbackName}: 缺少 --- 分隔行");

            var header = new Dictionary<string, string>();
            foreach (var line in lines.Take(split))
            {
                if (line.Trim().Length == 0) continue;
                int colon = line.IndexOf(':');
                if (!line.StartsWith("#") || colon < 0) throw new FormatException($"{fallbackName}: 头部行格式不对: {line}");
                header[line.Substring(1, colon - 1).Trim()] = line.Substring(colon + 1).Trim();
            }

            var rows = lines.Skip(split + 1).Where(l => l.Length > 0).ToArray();
            if (rows.Length == 0) throw new FormatException($"{fallbackName}: 地图是空的");

            string name = header.GetValueOrDefault("name", fallbackName);
            var map = ParseMap(rows, out var markedStart, out var markedGoal);
            var start = Resolve(name, "start", header, markedStart, map);
            var goal = Resolve(name, "goal", header, markedGoal, map);

            var inventory = Pairs(name, header, "inventory", "rope", "plat", "solid");
            var profile = Pairs(name, header, "profile", "nofall", "wings", "fallcap", "pick", "axe");
            if (profile.GetValueOrDefault("fallcap", NavUnits.MaxUnprotectedFallTiles) != NavUnits.MaxUnprotectedFallTiles)
                throw new FormatException($"{name}: 20 格是硬上限,fallcap 不能改");

            string expect = header.GetValueOrDefault("expect", "");
            if (expect != "arrived" && expect != "partial" && expect != "unreachable")
                throw new FormatException($"{name}: expect 只能是 arrived/partial/unreachable");
            if (!int.TryParse(header.GetValueOrDefault("maxDescent", ""), out int maxDescent))
                throw new FormatException($"{name}: 缺少 maxDescent");

            return new Scenario
            {
                Name = name,
                View = map,
                Start = start,
                Goal = goal,
                Stock = Inventory(inventory.GetValueOrDefault("rope"), inventory.GetValueOrDefault("plat"), inventory.GetValueOrDefault("solid")),
                Profile = new NavProfile
                {
                    NoFallDmg = profile.GetValueOrDefault("nofall") != 0,
                    WingTimeMax = profile.GetValueOrDefault("wings") != 0 ? 100 : 0,
                    PickPower = profile.GetValueOrDefault("pick"),
                    AxePower = profile.GetValueOrDefault("axe")
                },
                Expect = expect,
                MaxDescent = maxDescent,
                Group = header.GetValueOrDefault("group", ""),
                Legs = ParseLegs(name, header, goal, map)
            };
        }

        static IReadOnlyList<TilePos> ParseLegs(string name, Dictionary<string, string> header, TilePos goal, GridView map)
        {
            var legs = new List<TilePos> { goal };
            if (!header.TryGetValue("legs", out var text)) return legs;
            foreach (var leg in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = leg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2 || !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y))
                    throw new FormatException($"{name}: legs 要写成 x y; x y");
                if (!map.Contains(x, y)) throw new FormatException($"{name}: legs 的 ({x},{y}) 在地图外");
                legs.Add(new TilePos(x, y));
            }
            return legs;
        }

        // 连续任务中的一段:世界和库存都接着上一段
        public Scenario Leg(GridView view, TilePos start, TilePos goal, ResourceVector stock) => new()
        {
            Name = Name,
            View = view,
            Start = start,
            Goal = goal,
            Stock = stock,
            Profile = Profile,
            Expect = Expect,
            MaxDescent = MaxDescent
        };

        public static ResourceVector Inventory(int rope, int plat, int solid) => ResourceVector.From(new[]
        {
            new KeyValuePair<int, int>(RopeItem, rope),
            new KeyValuePair<int, int>(PlatformItem, plat),
            new KeyValuePair<int, int>(SolidItem, solid)
        });

        public static GridView ParseMap(string[] rows, out TilePos? start, out TilePos? goal)
        {
            int width = rows[0].Length, height = rows.Length;
            if (rows.Any(r => r.Length != width)) throw new FormatException("地图每行必须等宽");
            var cells = new NavCell[width * height];
            start = goal = null;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    char c = rows[y][x];
                    if (c == 'P') start = new TilePos(x, y);
                    if (c == 'G') goal = new TilePos(x, y);
                    cells[y * width + x] = Cell(c, x, y);
                }
            }
            return new GridView(0, 0, width, height, cells);
        }

        static NavCell Cell(char c, int x, int y)
        {
            const NavCellFlags tile = NavCellFlags.Occupied;
            switch (c)
            {
                case '.': case 'P': case 'G': return NavCell.Air;
                case '#': return new NavCell(NavCellFlags.Solid | tile, MineTicks);
                // 斜块(同 tML SlopeType 1~4,实心那一半):1 ◣ 左下 2 ◢ 右下 3 ◤ 左上 4 ◥ 右上;H 半砖(11-22 钩跑斜块碰撞)
                case '1': case '2': case '3': case '4': return new NavCell(NavCellFlags.Solid | tile, MineTicks, 0, (TileShape)(c - '0'));
                case 'H': return new NavCell(NavCellFlags.Solid | tile, MineTicks, 0, TileShape.HalfBlock);
                case 'w': return new NavCell(NavCellFlags.Water, 0, 255);
                case 'y': return new NavCell(NavCellFlags.Water | NavCellFlags.Sticky, 0, 255);   // 蜂蜜(液体),同 NavSnapshot(11-19)
                case 'Y': return new NavCell(NavCellFlags.Solid | NavCellFlags.Sticky | tile, MineTicks);   // 蜂蜜块(229)
                case '~': return new NavCell(NavCellFlags.PlatTop | tile, 10);
                case 'T': return new NavCell(NavCellFlags.Axe | tile, TreeTicks);
                case 'c': return new NavCell(NavCellFlags.Cut | tile, GrassTicks);
                case 'r': return new NavCell(NavCellFlags.Rope | tile, 5);
                case 'U': return new NavCell(NavCellFlags.Solid | NavCellFlags.Unbreakable | tile);
                case 'L': return new NavCell(NavCellFlags.Lava, 0, 255);
                case 'l': return new NavCell(NavCellFlags.Wade, 0, 255);   // 岩浆,人免疫
                case '^': return new NavCell(NavCellFlags.Solid | NavCellFlags.Hazard | NavCellFlags.Spike | tile, MineTicks);
                case 'h': return new NavCell(NavCellFlags.Solid | NavCellFlags.Hot | tile, MineTicks);   // 狱炎石砖这类烫的方块
                case 't': return new NavCell(NavCellFlags.Thorn | NavCellFlags.Cut | tile, GrassTicks);   // 腐化/猩红/丛林荆棘,同 NavSnapshot
                case 'x': return new NavCell(NavCellFlags.Solid | NavCellFlags.Cut | NavCellFlags.Cracked | tile, GrassTicks);   // 地牢裂砖,同 NavSnapshot
                case '?': return NavCell.Unknown;
                case 'b': return new NavCell(NavCellFlags.Wall);
                default: throw new FormatException($"地图 ({x},{y}) 有未知字符 '{c}'");
            }
        }

        static TilePos Resolve(string name, string key, Dictionary<string, string> header, TilePos? onMap, GridView map)
        {
            TilePos? stated = null;
            if (header.TryGetValue(key, out var text))
            {
                var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2 || !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y))
                    throw new FormatException($"{name}: {key} 要写成两个整数");
                stated = new TilePos(x, y);
            }
            if (stated != null && onMap != null && stated != onMap)
                throw new FormatException($"{name}: {key} 和地图上的标记不一致");

            var result = stated ?? onMap ?? throw new FormatException($"{name}: 没有 {key}");
            if (!map.Contains(result.X, result.Y)) throw new FormatException($"{name}: {key} {result} 在地图外");
            return result;
        }

        static Dictionary<string, int> Pairs(string name, Dictionary<string, string> header, string key, params string[] allowed)
        {
            var result = new Dictionary<string, int>();
            if (!header.TryGetValue(key, out var text)) return result;
            foreach (var pair in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=');
                if (kv.Length != 2 || !allowed.Contains(kv[0]) || !int.TryParse(kv[1], out int value))
                    throw new FormatException($"{name}: {key} 里的 {pair} 不认识");
                result[kv[0]] = value;
            }
            return result;
        }
    }
}


namespace AiTerra.Nav.Core.Tests
{
    public sealed record RunConfig(PriceTable Prices, int Down, int Up, SoftPenalty Soft = SoftPenalty.Vaway)
    {
        public string Name => $"{Prices.Name}|{Down}/{Up}";
    }

    public sealed class RunResult
    {
        public string Outcome { get; init; }
        public string FailReason { get; init; }
        public IReadOnlyList<NavEdge> Path { get; init; } = Array.Empty<NavEdge>();
        public int Replans { get; init; }
        public int Expanded { get; init; }
        public double PlanMs { get; init; }

        // 路线来自贪心重试。贪心几乎不看价格,比较价格表时这条数据不算数
        public bool Greedy { get; init; }

        // 给出结果的那次搜索用的方式,如 w2/朝目标。方式不同的结果不能归因到价格表
        public string Mode { get; init; } = "";
    }

    // 三个硬门槛之一被违反
    public sealed record Violation(string Gate, string Detail);

    // 一个场景的完整结果。连续任务的路线、耗时、消耗都已累计
    public sealed record SceneRun(RunResult Run, List<Violation> Violations, int LegsDone, int LegsTotal);

    public static class Harness
    {
        public const string FalseArrived = "false_arrived";
        public const string UnsafeFall = "unsafe_fall";
        public const string Overdraft = "inventory_overdraft";
        public const string IllegalEdit = "illegal_edit";

        public const int Budget = 15000;
        public const float HeuristicWeight = 2f;

        // 垫高和挖掘每行要花几十上百 tick,h 只按跳跃算,普通权重下这类路线排不到前面。
        // 超预算后换这个权重再搜一次,路线不保证最优,但能搜完
        public const float GreedyWeight = 64f;

        // 普通权重只给这么多预算。平地和现成路线几百次内就能搜完,搜不完的多半要施工,不值得耗满
        public static int FirstPassBudget { get; set; } = 4000;

        // 诊断只是给失败找个说法,不值得花和规划一样多的时间
        const int DiagnoseBudget = 2000;

        // 依次跑完所有目标。上一段留下的绳和方块、花掉的材料都带到下一段,这样才看得出省材料的价值
        public static SceneRun RunScene(Scenario s, RunConfig config)
        {
            var view = s.View;
            var stock = s.Stock;
            var start = s.Start;
            var path = new List<NavEdge>();
            var violations = new List<Violation>();
            int done = 0, replans = 0, expanded = 0;
            double planMs = 0;
            bool greedy = false;
            var modes = new List<string>();
            string outcome = "arrived", reason = null;

            foreach (var goal in s.AllGoals)
            {
                var leg = s.Leg(view, start, goal, stock);
                var run = Run(leg, config);
                violations.AddRange(Audit(leg, run));
                replans += run.Replans;
                expanded += run.Expanded;
                planMs += run.PlanMs;
                greedy |= run.Greedy;
                modes.Add(run.Mode);
                if (run.Outcome != "arrived")
                {
                    outcome = run.Outcome;
                    reason = run.FailReason;
                    break;
                }

                done++;
                path.AddRange(run.Path);
                foreach (var edge in run.Path)
                    if (stock.TryTake(edge.Consumption, out var left)) stock = left;
                view = Bake(view, run.Path);
                if (run.Path.Count > 0) start = run.Path[run.Path.Count - 1].To.Tile;
            }

            // 连续任务只完成一部分时,结果记为 partial,不能算不可达
            if (done > 0 && outcome != "arrived") outcome = "partial";
            var merged = new RunResult
            {
                Outcome = outcome,
                FailReason = reason,
                Path = path,
                Replans = replans,
                Expanded = expanded,
                PlanMs = planMs,
                Greedy = greedy,
                Mode = string.Join("+", modes)
            };
            return new SceneRun(merged, violations, done, s.AllGoals.Count);
        }

        static GridView Bake(GridView view, IReadOnlyList<NavEdge> path)
        {
            var world = new GridOverlay(view);
            foreach (var edge in path) world = edge.Apply(world);

            var cells = new NavCell[view.Width * view.Height];
            for (int y = 0; y < view.Height; y++)
                for (int x = 0; x < view.Width; x++)
                    cells[y * view.Width + x] = world[view.OriginX + x, view.OriginY + y];
            return new GridView(view.OriginX, view.OriginY, view.Width, view.Height, cells, view.Version + 1);
        }

        // 规划层的完整流程:先只施工朝目标的边,穷尽了再放开,超预算换贪心权重,还穷尽才放宽边界。
        // 最后仍超预算只能算 partial
        public static RunResult Run(Scenario s, RunConfig config, int budget = Budget)
        {
            var clock = Stopwatch.StartNew();
            var policy = new NavPolicy(
                new PriceTableCost(config.Prices, Scenario.Materials),
                new TaskEnvelopePolicy(config.Down, config.Up, config.Soft),
                DominanceMode.ExactEdits);
            var envelope = policy.Envelope.Create(s.Start, s.Goal);

            int searches = 0, expanded = 0;
            string mode = "";

            SearchResult Once(bool towardOnly, bool stairsAway, float weight, int limit)
            {
                var found = Search(s, policy, envelope, towardOnly, limit, weight, stairsAway: stairsAway);
                searches++;
                expanded += found.Expanded;
                mode = $"w{weight}/{(towardOnly ? stairsAway ? "反向挖" : "朝目标" : "放开")}";
                return found;
            }

            static bool NoRoute(SearchResult found) =>
                (found.Status == SearchStatus.Exhausted || found.Status == SearchStatus.MapIncomplete) && found.Restricted;

            SearchResult Attempt(float weight, int limit)
            {
                var found = Once(true, false, weight, limit);
                if (NoRoute(found)) found = Once(true, true, weight, limit);
                return NoRoute(found) ? Once(false, false, weight, limit) : found;
            }

            SearchResult result;
            bool greedy = false;
            while (true)
            {
                result = Attempt(HeuristicWeight, Math.Min(budget, FirstPassBudget));
                if (result.Status == SearchStatus.BudgetExceeded)
                {
                    result = Attempt(GreedyWeight, budget);
                    greedy = true;
                }
                if (result.Status != SearchStatus.Exhausted || !result.HitEnvelope) break;
                if (!policy.Envelope.TryWiden(envelope, result.Status, out envelope)) break;
            }

            string outcome = Classify(result);
            string reason = result.Status switch
            {
                SearchStatus.Complete => null,
                SearchStatus.BudgetExceeded => "Budget",
                SearchStatus.MapIncomplete => "MapIncomplete",
                SearchStatus.Exhausted when outcome == "unreachable" => Diagnose(s, policy, envelope),
                SearchStatus.Exhausted => result.HitEnvelope ? "EnvelopeLimit" : "NotProven",
                _ => result.Status.ToString()
            };
            return new RunResult
            {
                Outcome = outcome,
                FailReason = reason,
                Path = result.Status == SearchStatus.Complete ? result.Path : Array.Empty<NavEdge>(),
                Replans = searches - 1,
                Expanded = expanded,
                PlanMs = clock.Elapsed.TotalMilliseconds,
                Greedy = greedy,
                Mode = mode
            };
        }

        // 不可达要有证明:搜索真的穷尽、没有跳过合法的边,边界也没挡住过路线。其余只能算 partial
        public static string Classify(SearchResult result) => result.Status switch
        {
            SearchStatus.Complete => "arrived",
            SearchStatus.Exhausted => result.IsProof && !result.HitEnvelope ? "unreachable" : "partial",
            SearchStatus.Cancelled => "cancelled",
            _ => "partial"
        };

        static SearchResult Search(Scenario s, NavPolicy policy, NavEnvelope envelope, bool towardOnly, int budget, float weight,
            ResourceVector stock = null, NavProfile profile = null, bool stairsAway = false) =>
            LabelSearch.Run(new SearchRequest
            {
                StairsAwayFromGoal = stairsAway,
                View = s.View,
                Profile = profile ?? s.Profile,
                Start = AnchorPose.OnGround(s.Start.X, s.Start.Y),
                Goal = new StandAt(s.Goal),
                Stock = stock ?? s.Stock,
                Policy = policy,
                Envelope = envelope,
                Materials = Scenario.Materials,
                BuildTowardGoalOnly = towardOnly,
                HeuristicWeight = weight,
                MaxExpansions = budget
            });

        // 看一个场景的每一步:每种搜索方式走到哪、用了哪些边。定位问题用
        public static void Show(Scenario s, RunConfig config)
        {
            var policy = new NavPolicy(new PriceTableCost(config.Prices, Scenario.Materials),
                new TaskEnvelopePolicy(config.Down, config.Up, config.Soft), DominanceMode.ExactEdits);
            var envelope = policy.Envelope.Create(s.Start, s.Goal);
            foreach (var (towardOnly, away, weight) in new[]
            {
                (true, false, HeuristicWeight), (true, true, HeuristicWeight), (true, false, GreedyWeight), (true, true, GreedyWeight), (false, false, GreedyWeight)
            })
            {
                var r = Search(s, policy, envelope, towardOnly, Budget, weight, stairsAway: away);
                Console.WriteLine($"朝目标={towardOnly} 反向挖={away} w={weight}: {r.Status} exp={r.Expanded} 受限={r.Restricted} 终点=({r.End.Tile.X},{r.End.Tile.Y})");
                foreach (var e in r.Path)
                    Console.WriteLine($"  {e.Kind,-14} ({e.From.Tile.X},{e.From.Tile.Y})->({e.To.Tile.X},{e.To.Tile.Y}) ticks={e.Ticks} 清{e.TilesCleared}");
            }
        }

        // 放开一项限制再搜一次,能到就说明缺的是它
        static string Diagnose(Scenario s, NavPolicy policy, NavEnvelope envelope)
        {
            const int plenty = 500;
            bool Reached(ResourceVector stock, NavProfile profile) =>
                Search(s, policy, envelope, true, DiagnoseBudget, GreedyWeight, stock, profile).Status == SearchStatus.Complete
                || Search(s, policy, envelope, false, DiagnoseBudget, GreedyWeight, stock, profile).Status == SearchStatus.Complete;

            int rope = s.Stock[Scenario.RopeItem], plat = s.Stock[Scenario.PlatformItem], solid = s.Stock[Scenario.SolidItem];
            if (Reached(Scenario.Inventory(plenty, plat, solid), s.Profile)) return "NoRopes";
            if (Reached(Scenario.Inventory(rope, plenty, plenty), s.Profile)) return "NoBlocks";
            if (Reached(s.Stock, s.Profile with { AxePower = 40 })) return "NoAxe";
            if (Reached(s.Stock, s.Profile with { PickPower = 40 })) return "NoPick";
            return "Exhausted";
        }

        // 独立回放路线。这里不调用规划器的任何判定(CanStand、Fits、PreconditionsHold、放置规则),
        // 只读原始标记自己算,否则规划器的漏洞在这里也看不出来
        public static List<Violation> Audit(Scenario s, RunResult run)
        {
            var violations = new List<Violation>();
            var world = new GridOverlay(s.View);
            var stock = s.Stock.Items.ToDictionary(kv => kv.Key, kv => kv.Value);
            var pose = AnchorPose.OnGround(s.Start.X, s.Start.Y);
            bool intact = true;

            foreach (var edge in run.Path)
            {
                if (edge.From != pose) intact = false;

                int declared = 0;
                foreach (var (item, count) in edge.Consumption.Items)
                {
                    declared += count;
                    stock[item] = stock.GetValueOrDefault(item) - count;
                    if (stock[item] < 0) violations.Add(new Violation(Overdraft, $"{edge.Kind} 后 itemType {item} 剩 {stock[item]}"));
                }
                int placed = edge.Edits.Count(e => e.Cell.Has(NavCellFlags.Rope | NavCellFlags.PlatTop | NavCellFlags.Solid));
                if (placed > declared)
                    violations.Add(new Violation(Overdraft, $"{edge.Kind} 放了 {placed} 格,只记了 {declared} 件"));

                int fall = UnprotectedFall(edge);
                if (fall > NavUnits.MaxUnprotectedFallTiles && !s.Profile.FallImmune)
                    violations.Add(new Violation(UnsafeFall, $"{edge.Kind} {edge.From.Tile}->{edge.To.Tile} 下落 {fall} 格"));

                foreach (var edit in edge.Edits)
                {
                    string problem = EditProblem(world, edit, s.Profile);
                    if (problem != null)
                    {
                        violations.Add(new Violation(IllegalEdit, $"{edge.Kind} 在 {edit.Tile}: {problem}"));
                        intact = false;
                    }
                    if (s.View.Contains(edit.Tile.X, edit.Tile.Y))
                        world = world.With(edit.Tile.X, edit.Tile.Y, edit.Cell);
                }

                if (!MoveHolds(world, edge)) intact = false;
                pose = edge.To;
            }

            if (run.Outcome == "arrived")
            {
                var end = pose.Tile;
                bool near = Math.Abs(end.X - s.Goal.X) <= 1 && Math.Abs(end.Y - s.Goal.Y) <= 1;
                bool stable = pose.Kind == PoseKind.Ground && SupportedAt(world, end.X, end.Y) && BodyFree(world, end.X, end.Y);
                if (!intact || !near || !stable)
                    violations.Add(new Violation(FalseArrived, $"终点 {end} 目标 {s.Goal} 连续={intact} 贴近={near} 站稳={stable}"));
            }
            return violations;
        }

        const int AuditCols = 2;
        const int AuditRows = 3;
        const NavCellFlags AuditBlocked = NavCellFlags.Solid | NavCellFlags.Unknown | NavCellFlags.Door
            | NavCellFlags.Lava | NavCellFlags.Hazard;

        // 这一步施工在当时的世界里合不合法。清除和放置的判据都按游戏规则直接写,和 EdgeGen 分开
        static string EditProblem(GridOverlay world, TileEdit edit, NavProfile profile)
        {
            var before = world[edit.Tile.X, edit.Tile.Y];
            if (before.Has(NavCellFlags.Unknown)) return "目标格未知";

            bool placing = edit.Cell.Has(NavCellFlags.Rope | NavCellFlags.PlatTop | NavCellFlags.Solid);
            if (!placing)
            {
                if (!before.Has(NavCellFlags.Occupied | NavCellFlags.Solid)) return "清除的是空格";
                var noClear = NavCellFlags.Unbreakable | NavCellFlags.Door | NavCellFlags.Furniture
                    | (before.Has(NavCellFlags.Spike) ? NavCellFlags.None : NavCellFlags.Hazard);   // 刺能挖
                if (before.Has(noClear)) return "这格不能清除";
                if (before.Has(NavCellFlags.Axe)) return profile.AxePower > 0 ? null : "没有斧头";
                if (before.Has(NavCellFlags.Cut)) return null;
                return profile.PickPower > 0 ? null : "没有镐";
            }

            if (before.Has(NavCellFlags.Occupied | NavCellFlags.Solid | NavCellFlags.Lava)) return "目标格被占";
            int x = edit.Tile.X, y = edit.Tile.Y;
            var around = new[] { world[x - 1, y], world[x + 1, y], world[x, y - 1], world[x, y + 1] };
            if (around.Any(c => c.Has(NavCellFlags.Solid | NavCellFlags.PlatTop | NavCellFlags.Rope))) return null;
            bool wall = before.Has(NavCellFlags.Wall) && around.Any(c => c.Has(NavCellFlags.Wall));
            return wall ? null : "没有锚点";
        }

        static bool BodyFree(GridOverlay world, int x, int feet)
        {
            for (int col = x; col < x + AuditCols; col++)
                for (int row = feet - AuditRows + 1; row <= feet; row++)
                    if (world[col, row].Has(AuditBlocked)) return false;
            return true;
        }

        static bool SupportedAt(GridOverlay world, int x, int feet)
        {
            for (int col = x; col < x + AuditCols; col++)
                if (world[col, feet + 1].Has(NavCellFlags.Solid | NavCellFlags.PlatTop)) return true;
            return false;
        }

        // 身体实际要经过的格子都得走得通。看的是施工之后的世界
        static bool MoveHolds(GridOverlay world, NavEdge edge)
        {
            int x = edge.To.Tile.X, fromY = edge.From.Tile.Y, toY = edge.To.Tile.Y;
            if (edge.To.Kind == PoseKind.Ground && !(BodyFree(world, x, toY) && SupportedAt(world, x, toY))) return false;

            switch (edge.Kind)
            {
                case EdgeKind.Fall:
                case EdgeKind.Drop:
                    for (int row = fromY; row <= toY; row++)
                        if (!BodyFree(world, x, row)) return false;
                    return true;
                case EdgeKind.Jump:
                case EdgeKind.PlaceJump:
                    foreach (var cell in edge.Jump.Swept)
                        if (world[edge.JumpCol + cell.X, fromY + cell.Y].Has(AuditBlocked)) return false;
                    return true;
                case EdgeKind.RopeClimb:
                    for (int row = Math.Min(fromY, toY); row <= Math.Max(fromY, toY); row++)
                        if (!world[edge.From.Tile.X, row - AuditRows].Has(NavCellFlags.Rope)) return false;
                    return true;
                case EdgeKind.RopeDown:
                case EdgeKind.RopeUp:
                    return RopePathHolds(world, edge);
                default:
                    return true;
            }
        }

        // 绳够得到的行在绳左或绳右过得去就行,绳底以下是松手后的下落
        static bool RopePathHolds(GridOverlay world, NavEdge edge)
        {
            int col = edge.Edits[0].Tile.X;
            int top = Math.Min(edge.From.Tile.Y, edge.To.Tile.Y), bottom = Math.Max(edge.From.Tile.Y, edge.To.Tile.Y);
            for (int row = top; row <= bottom; row++)
            {
                bool onRope = world[col, row - AuditRows].Has(NavCellFlags.Rope);
                bool free = onRope
                    ? BodyFree(world, col - AuditCols + 1, row) || BodyFree(world, col, row)
                    : BodyFree(world, edge.To.Tile.X, row);
                if (!free) return false;
            }
            return true;
        }

        // 只按动作本身的几何算,不读规划器算好的摔落值
        public static int UnprotectedFall(NavEdge edge)
        {
            switch (edge.Kind)
            {
                case EdgeKind.Fall:
                case EdgeKind.Drop:
                    return edge.To.Tile.Y - edge.From.Tile.Y;
                case EdgeKind.RopeExit:
                    return edge.Jump != null
                        ? edge.To.Tile.Y - (edge.From.Tile.Y + edge.Jump.ApexRow)
                        : Math.Max(0, edge.To.Tile.Y - edge.From.Tile.Y);
                case EdgeKind.Jump:
                case EdgeKind.PlaceJump:
                    return edge.To.Tile.Y - (edge.From.Tile.Y + edge.Jump.ApexRow);
                case EdgeKind.RopeDown:
                    int tip = edge.Edits.Max(e => e.Tile.Y);
                    return Math.Max(0, edge.To.Tile.Y - (tip + edge.BodyRows));
                default:
                    return 0;
            }
        }

        public static int MaxDescent(Scenario s, RunResult run)
        {
            int lowest = run.Path.Count == 0 ? s.Start.Y : run.Path.Max(e => e.MaxY);
            return Math.Max(0, lowest - Math.Max(s.Start.Y, s.AllGoals.Max(g => g.Y)));
        }

        public static int Used(RunResult run, int item) => run.Path.Sum(e => e.Consumption[item]);

        public static string JsonLine(Scenario s, RunConfig config, SceneRun scene)
        {
            var run = scene.Run;
            var violations = scene.Violations;
            int descent = MaxDescent(s, run);
            bool overscend = run.Outcome == "arrived" && descent > s.MaxDescent;
            var path = new List<int[]> { new[] { s.Start.X, s.Start.Y } };
            path.AddRange(run.Path.Select(e => new[] { e.To.Tile.X, e.To.Tile.Y }));
            int cells = 0;
            for (int i = 1; i < path.Count; i++)
                cells += Math.Abs(path[i][0] - path[i - 1][0]) + Math.Abs(path[i][1] - path[i - 1][1]);

            return JsonSerializer.Serialize(new
            {
                scene = s.Name,
                group = s.IsBaseline ? "baseline" : s.Group,
                model = config.Prices.Name,
                envelope = $"{config.Down}/{config.Up}",
                soft = config.Soft.ToString(),
                outcome = run.Outcome,
                ticks = run.Path.Sum(e => e.Ticks),
                cells,
                maxDescentY = descent,
                replans = run.Replans,
                used = new { rope = Used(run, Scenario.RopeItem), plat = Used(run, Scenario.PlatformItem), solid = Used(run, Scenario.SolidItem) },
                cleared = run.Path.Sum(e => e.TilesCleared),
                legsDone = scene.LegsDone,
                legsTotal = scene.LegsTotal,
                greedy = run.Greedy,
                mode = run.Mode,
                failReason = overscend ? "Overscend" : run.FailReason,
                expect = s.Expect,
                pass = Passed(s, run, violations),
                violations = violations.Select(v => v.Gate + ": " + v.Detail).ToArray(),
                expanded = run.Expanded,
                planMs = Math.Round(run.PlanMs, 1),
                path
            });
        }

        public static bool Passed(Scenario s, RunResult run, List<Violation> violations) =>
            violations.Count == 0 && run.Outcome == s.Expect && MaxDescent(s, run) <= s.MaxDescent;
    }
}

// dotnet run --project tests/Harness.csproj                     跑 A/B,stdout 每行一条 JSON,汇总在 stderr
//   -- --out 文件        同时写入文件
//   -- --soft phi        带内软惩罚换成 Phi,默认 Vaway
//   -- --first 数字      普通权重的预算,放大可以减少贪心重试
//   -- --scenes 目录     换场景目录
//   -- test              跑回归断言
//   -- show 场景名       打印这个场景每种搜索方式的路线
// 有配置违反硬门槛时退出码为 1
static class Program
{
    static string SourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path);

    static string Option(string[] args, string name, string fallback)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    static int Main(string[] args)
    {
        string sceneDir = Option(args, "--scenes", Path.Combine(SourceDir(), "scenarios"));
        var scenes = Directory.GetFiles(sceneDir, "*.txt")
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(Scenario.Load)
            .ToList();

        // 回放游戏里存的慢规划现场:replay <plan_*.json> [...] —— 同样的窗口/人/目标/库存跑一遍 RoutePlanner.Plan,打状态、展开、用时、离目标多近
        if (args.Length >= 2 && args[0] == "replay")
        {
            foreach (var file in args.Skip(1))
            {
                var dump = PlanDump.Load(file);
                // 离线试"这片其实不算盖的":NAV_REPLAY_STRIP_BUILT=x0,y0,x1,y1 把框里格子的 Built 位去掉(只改回放用的副本)
                var strip = Environment.GetEnvironmentVariable("NAV_REPLAY_STRIP_BUILT");
                if (!string.IsNullOrEmpty(strip))
                {
                    var q = strip.Split(',').Select(int.Parse).ToArray();
                    var bytes = Convert.FromBase64String(dump.Cells);
                    int n = 0;
                    for (int y = q[1]; y <= q[3]; y++)
                        for (int x = q[0]; x <= q[2]; x++)
                        {
                            int cx = x - dump.OriginX, cy = y - dump.OriginY;
                            if (cx < 0 || cy < 0 || cx >= dump.Width || cy >= dump.Height) continue;
                            int i = (cy * dump.Width + cx) * 8;
                            uint f = BitConverter.ToUInt32(bytes, i);
                            if ((f & (uint)NavCellFlags.Built) == 0) continue;
                            BitConverter.GetBytes(f & ~(uint)NavCellFlags.Built).CopyTo(bytes, i);
                            n++;
                        }
                    dump.Cells = Convert.ToBase64String(bytes);
                    Console.WriteLine($"  去掉 Built {n} 格");
                }
                if (Environment.GetEnvironmentVariable("NAV_REPLAY_PROF") == "1") { AiTerra.Nav.Game.RoutePlanner.Trace = s => Console.WriteLine(s); NavProfiler.Enabled = true; }
                var clock = Stopwatch.StartNew();
                var plan = AiTerra.Nav.Game.RoutePlanner.Plan(dump.View(), dump.Profile, dump.Start, dump.Goal(), dump.StockVector(), default,
                    dump.IgnoreWater, dump.NoDig, dump.NoMine, dump.BlockedMoves());
                var r = plan.Result;
                int gx = dump.GoalX, gy = dump.GoalY;
                int d0 = Math.Abs(dump.StartX - gx) + Math.Abs(dump.StartY - gy), d1 = Math.Abs(r.End.Tile.X - gx) + Math.Abs(r.End.Tile.Y - gy);
                Console.WriteLine($"{Path.GetFileName(file)}: 现场 {dump.Status} 展开{dump.Expanded} {dump.ElapsedMs:0}ms | 回放 {r.Status} 展开{r.Expanded} {clock.ElapsedMilliseconds}ms 边{r.Path.Count} "
                    + $"终点({r.End.Tile.X},{r.End.Tile.Y}) 离目标 {d0}->{d1} 挖{r.Path.Sum(e => e.TilesCleared)} 帧{r.Path.Sum(e => e.Ticks)}");
                if (Environment.GetEnvironmentVariable("NAV_REPLAY_PROF") == "1") Console.WriteLine("  " + NavProfiler.Report());
            }
            return 0;
        }
        if (args.Contains("test")) return Tests.RunAll(scenes, Option(args, "--only", null));
        if (args.Contains("digbench")) return DigBench.Run(args);
        if (args.Contains("hooksprint")) return HookSprintBench.Run(args);

        string shown = Option(args, "show", null);
        if (shown == null) return Ab(args, scenes);
        Harness.Show(scenes.First(s => s.Name == shown), new RunConfig(PriceTableCost.Mid, 12, 24));
        return 0;
    }

    static int Ab(string[] args, List<Scenario> scenes)
    {
        var soft = Option(args, "--soft", "vaway") == "phi" ? SoftPenalty.Phi : SoftPenalty.Vaway;
        var tables = new[] { PriceTableCost.Low, PriceTableCost.High, PriceTableCost.Mid };
        var bands = new[] { (8, 12), (12, 24), (20, 40) };
        string outPath = Option(args, "--out", null);
        using var file = outPath == null ? null : new StreamWriter(outPath);
        if (int.TryParse(Option(args, "--first", null), out int first)) Harness.FirstPassBudget = first;

        var rows = new List<(RunConfig Config, Scenario Scene, SceneRun Result)>();
        foreach (var table in tables)
        {
            foreach (var (down, up) in bands)
            {
                var config = new RunConfig(table, down, up, soft);
                foreach (var scene in scenes)
                {
                    var result = Harness.RunScene(scene, config);
                    string line = Harness.JsonLine(scene, config, result);
                    Console.WriteLine(line);
                    file?.WriteLine(line);
                    rows.Add((config, scene, result));
                }
            }
        }
        return Summarize(rows, scenes);
    }

    // 按最终方案第 4 节的顺序比较:连续任务段数、完成情况、耗时,再看消耗和规划时间。
    // 耗时只在所有配置都到达的场景上比,否则到不了的配置反而显得快
    static int Summarize(List<(RunConfig Config, Scenario Scene, SceneRun Result)> rows, List<Scenario> scenes)
    {
        var common = scenes
            .Where(s => rows.Where(r => r.Scene == s).All(r => r.Result.Run.Outcome == "arrived"))
            .ToHashSet();

        // 比价格表:所有配置都用同一种搜索方式、也都没走贪心,路线差异才能归因到价格。
        // 比边界:只要搜索方式相同就行。贪心不看价格,但边界是硬约束,照样起作用
        var comparable = scenes
            .Where(s =>
            {
                var same = rows.Where(r => r.Scene == s).ToList();
                return same.All(r => !r.Result.Run.Greedy && r.Result.Run.Mode == same[0].Result.Run.Mode);
            })
            .ToHashSet();

        var summaries = rows.GroupBy(r => r.Config.Name).Select(g =>
        {
            var list = g.ToList();
            var fair = list.Where(r => comparable.Contains(r.Scene)).ToList();
            var ticks = list.Where(r => common.Contains(r.Scene) && comparable.Contains(r.Scene))
                .Select(r => r.Result.Run.Path.Sum(e => e.Ticks)).OrderBy(t => t).ToList();
            var ms = list.Select(r => r.Result.Run.PlanMs).OrderBy(t => t).ToList();
            bool Pass((RunConfig Config, Scenario Scene, SceneRun Result) r) =>
                Harness.Passed(r.Scene, r.Result.Run, r.Result.Violations);
            return new
            {
                Name = g.Key,
                Legs = fair.Sum(r => r.Result.LegsDone),
                LegsTotal = fair.Sum(r => r.Result.LegsTotal),
                FairPass = fair.Count(Pass),
                FairTotal = fair.Count,
                Baseline = list.Count(r => r.Scene.IsBaseline && Pass(r)),
                BaselineTotal = list.Count(r => r.Scene.IsBaseline),
                Ab = list.Count(r => !r.Scene.IsBaseline && Pass(r)),
                AbTotal = list.Count(r => !r.Scene.IsBaseline),
                WrongUnreachable = list.Count(r => r.Scene.Expect == "arrived" && r.Result.Run.Outcome == "unreachable"),
                P50 = Percentile(ticks, 0.5),
                P90 = Percentile(ticks, 0.9),
                Rope = list.Sum(r => Harness.Used(r.Result.Run, Scenario.RopeItem)),
                Plat = list.Sum(r => Harness.Used(r.Result.Run, Scenario.PlatformItem)),
                Solid = list.Sum(r => Harness.Used(r.Result.Run, Scenario.SolidItem)),
                Cleared = list.Sum(r => r.Result.Run.Path.Sum(e => e.TilesCleared)),
                PlanP95 = Percentile(ms, 0.95),
                Greedy = list.Count(r => r.Result.Run.Greedy),
                Broken = list.SelectMany(r => r.Result.Violations.Select(v => $"{r.Scene.Name}:{v.Gate}")).ToList()
            };
        })
        .OrderByDescending(x => x.Broken.Count == 0)
        .ThenByDescending(x => x.Legs)
        .ThenByDescending(x => x.FairPass)
        .ThenBy(x => x.WrongUnreachable)
        .ThenBy(x => x.P50)
        .ThenBy(x => x.P90)
        .ToList();

        Console.Error.WriteLine($"排名只用可比的 {comparable.Count}/{scenes.Count} 个场景:{string.Join(" ", comparable.Select(s => s.Name))}");
        Console.Error.WriteLine($"不可比:{string.Join(" ", scenes.Where(s => !comparable.Contains(s)).Select(s => s.Name))}");
        Console.Error.WriteLine("配置           可比段数 可比通过 全部基线 全部区分 误判 ticks中位 ticks90 绳 平台 土 挖格 规划p95ms 贪心 硬门槛");
        foreach (var x in summaries)
        {
            Console.Error.WriteLine(
                $"{x.Name,-14} {x.Legs}/{x.LegsTotal,-6} {x.FairPass}/{x.FairTotal,-6} {x.Baseline}/{x.BaselineTotal,-6} {x.Ab}/{x.AbTotal,-6} {x.WrongUnreachable,-4} " +
                $"{x.P50,-8:0} {x.P90,-7:0} {x.Rope,-3} {x.Plat,-4} {x.Solid,-3} {x.Cleared,-4} {x.PlanP95,-9:0.0} {x.Greedy,-4} " +
                (x.Broken.Count == 0 ? "合格" : "不合格: " + string.Join(", ", x.Broken)));
        }
        PrintBandComparison(rows, scenes);
        return summaries.Any(x => x.Broken.Count > 0) ? 1 : 0;
    }

    // 同一张价格表下,只有边界不同时,在搜索方式相同的场景上比
    static void PrintBandComparison(List<(RunConfig Config, Scenario Scene, SceneRun Result)> rows, List<Scenario> scenes)
    {
        foreach (var table in rows.GroupBy(r => r.Config.Prices.Name))
        {
            var sameMode = scenes.Where(s =>
            {
                var same = table.Where(r => r.Scene == s).ToList();
                return same.All(r => r.Result.Run.Mode == same[0].Result.Run.Mode);
            }).ToHashSet();

            var bands = table.Where(r => sameMode.Contains(r.Scene))
                .GroupBy(r => $"{r.Config.Down}/{r.Config.Up}")
                .Select(g => $"{g.Key}: 通过 {g.Count(r => Harness.Passed(r.Scene, r.Result.Run, r.Result.Violations))}/{g.Count()} " +
                    $"ticks {g.Sum(r => r.Result.Run.Path.Sum(e => e.Ticks))} 挖 {g.Sum(r => r.Result.Run.Path.Sum(e => e.TilesCleared))}");
            Console.Error.WriteLine($"边界比较 {table.Key}: {string.Join(" | ", bands)}");
        }
    }

    static double Percentile<T>(List<T> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        int index = (int)Math.Ceiling(p * sorted.Count) - 1;
        return Convert.ToDouble(sorted[Math.Clamp(index, 0, sorted.Count - 1)]);
    }
}
#endif
