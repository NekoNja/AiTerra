#if NAV_HARNESS
// 钩跑(HookSprint)离线基准:dotnet run -c Release --project Harness.csproj -- hooksprint [--csv 目录]
// 平地 300 格 / 起伏地表 / 带沟三段,云朵瓶、沙暴瓶、加速靴几种配置,和走路比用时;--csv 把每帧速度写出来
using System.Text;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Core.Tests
{
    static class HookSprintBench
    {
        const int Sky = 60, Depth = 12;

        // ground[x] = 地表那一行(第一格实心);gap 里 -1 = 坑(深到底)
        static GridView Build(int[] ground) => Build(ground, -1, -1, 0);

        // 湖:x0~x1 列地面往下挖 depth 行,灌满水到原地面那一行
        static GridView Build(int[] ground, int lx0, int lx1, int depth)
        {
            int w = ground.Length, h = Sky + Depth + 20;
            var rows = new string[h];
            for (int y = 0; y < h; y++)
            {
                var sb = new StringBuilder(w);
                for (int x = 0; x < w; x++)
                {
                    int g = ground[x];
                    bool lake = x >= lx0 && x <= lx1;
                    bool solid = x == 0 || x == w - 1 || y == h - 1 || (g >= 0 ? y >= g + (lake ? depth : 0) : y >= h - 3);
                    sb.Append(solid ? '#' : lake && g >= 0 && y >= g ? 'w' : '.');
                }
                rows[y] = sb.ToString();
            }
            return Scenario.ParseMap(rows, out _, out _);
        }

        static int[] Flat(int n) { var g = new int[n]; Array.Fill(g, Sky); return g; }

        static int[] Rough(int n)
        {
            var g = new int[n];
            var rnd = new Random(7);
            int y = Sky;
            for (int x = 0; x < n; x++)
            {
                if (x > 8 && x < n - 12 && rnd.Next(6) == 0) y = Math.Clamp(y + rnd.Next(-2, 3), Sky - 8, Sky + 6);
                g[x] = y;
            }
            return g;
        }

        static int[] Mountains(int n)
        {
            var g = Flat(n);
            foreach (int m in new[] { 50, 190 })
                for (int x = 0; x < n; x++)
                {
                    int d = x - m;
                    int h = d < 0 ? 0 : d < 20 ? d * 2 : d < 50 ? 40 : d < 70 ? 40 - (d - 50) * 2 : 0;
                    if (h > 0) g[x] = Math.Min(g[x], Sky - h + 2);
                }
            return g;
        }

        static int[] Gaps(int n)
        {
            var g = Flat(n);
            int[] at = { 40, 90, 150, 210, 260 };
            int[] wid = { 6, 10, 8, 12, 7 };
            for (int i = 0; i < at.Length; i++)
                for (int x = at[i]; x < at[i] + wid[i] && x < n - 10; x++) g[x] = -1;
            return g;
        }

        // 离线回归(Tests.RunAll 的 HookSprint 节)
        public static void Checks(Action<string, bool, string> T)
        {
            var p = new NavProfile { HookRangePx = 300f, HookShootSpeed = 11.5f, HookPullSpeed = 11f, ExtraJumps = true, ExtraJumpTicks = 11 };
            {
                // 80 列宽、12 行深的湖:钩着湖底过去(11-22 主播:"人物遇水卡住了,你能尝试用钩爪强行过水吗")
                var lw = new GridOverlay(Build(Flat(330), 110, 189, 12));
                bool lu = false;
                var lp = HookSprintSim.Plan(lw, p, 6 * 16 + 6, Sky * 16 - p.HeightPx, 0, 1, 306 * 16 + 8, ref lu, out string lwhy);
                T("钩跑:80 列的湖钩着过去", lp != null && lp.LandCol >= 290, lp == null ? lwhy : $"落 {lp.LandCol} {lp.Ticks} 帧");
            }
            T("钩跑:空中超速每帧只掉 0.1(按着方向也一样)", Math.Abs(HookSprintSim.Horizontal(p, 11, 1, false, false) - 10.9) < 1e-6, "");
            T("钩跑:地上超速每帧掉 0.2", Math.Abs(HookSprintSim.Horizontal(p, 11, 1, true, false) - 10.8) < 1e-6, "");
            var sand = p with { ExtraJumpRunMult = 2f, ExtraJumpAccMult = 1.5f };
            T("钩跑:沙暴瓶生效时 3~6 之间按方向加 0.12", Math.Abs(HookSprintSim.Horizontal(sand, 4, 1, false, true) - 4.12) < 1e-6, "");
            T("钩跑:没二段跳也能用(11-22 主播要求)", HookSprintSim.Usable(p with { ExtraJumps = false, ExtraJumpTicks = 0 }), "");
            T("钩跑:有翅膀不用", !HookSprintSim.Usable(p with { WingTimeMax = 60 }), "");
            T("钩跑:失谐钩爪不用", !HookSprintSim.Usable(p with { HookTeleports = true }), "");
            foreach (var (name, g) in new[] { ("平地", Flat(330)), ("带沟", Gaps(330)), ("大山", Mountains(330)) })
            {
                var w = new GridOverlay(Build(g));
                int sx = 6, feet = g[sx] - 1;
                double left = sx * 16 + 6, top = (feet + 1) * 16 - p.HeightPx, target = (sx + 300) * 16 + 8;
                bool unk = false;
                var plan = HookSprintSim.Plan(w, p, left, top, 0, 1, target, ref unk, out string why, keepTrack: true);
                int walk = HookSprintSim.WalkTicks(p, 300 * 16);
                T($"钩跑:{name} 300 格跑得到", plan != null && Math.Abs(plan.LandCol - (sx + 300)) <= 8, plan == null ? why : $"落 {plan.LandCol}");
                if (plan == null) continue;
                T($"钩跑:{name} 比走路快{(name == "大山" ? "" : "一倍以上")}", plan.Ticks * (name == "大山" ? 1 : 2) < walk, $"{plan.Ticks} vs {walk}");
                // 没掉进沟里(脚最多沉到沟沿下 6 行,被钩子拉出来的不算;沟深 15)
                bool dry = true;
                foreach (var q in plan.Track)
                {
                    int col = (int)(q.X / 16);
                    if (col >= 0 && col < g.Length && g[col] < 0 && q.Y + p.HeightPx / 2.0 > Sky * 16 + 96) { if (dry) Console.WriteLine($"    进沟 第{plan.Track.IndexOf(q)}帧 x={q.X / 16:0.0} 脚={(q.Y + p.HeightPx / 2.0) / 16:0.00} 地面={Sky}"); dry = false; }
                }
                T($"钩跑:{name} 没掉进沟", dry, "");
            }
        }

        // 游戏里 /tiles_dump 导出的一块地形(# 实心 . 空 - 平台 w 水):hooksprint --map 文件 起点列 脚行 方向 终点列 [--probe]
        // 11-22 鱼与克猩红斜隧道:游戏里钩跑每次只挪 2~3 列就落地被拒
        static int MapProbe(string[] args, int at)
        {
            var rows = File.ReadAllLines(args[at + 1]);
            var w = new GridOverlay(Scenario.ParseMap(rows, out _, out _));
            int sx = int.Parse(args[at + 2]), feet = int.Parse(args[at + 3]), dir = int.Parse(args[at + 4]), tx = int.Parse(args[at + 5]);
            var p = new NavProfile { HookRangePx = 450f, HookShootSpeed = 12.5f, HookPullSpeed = 11f, HookSizePx = 18f, GrappleJump145 = true };
            if (args.Contains("--bottle")) p = p with { ExtraJumps = true, ExtraJumpTicks = 11 };
            if (args.Contains("--dash")) p = p with { DashSpeed = 14.5f, DashCap = 12f, DashDecay = 0.985f, DashDecay2 = 0.94f, DashCooldown = 30 };
            HookSprintSim.Debug = args.Contains("--probe") ? Console.WriteLine : null;
            bool unk = false;
            var plan = HookSprintSim.Plan(w, p, sx * 16 + 6, (feet + 1) * 16 - p.HeightPx, 0, dir, tx * 16 + 8, ref unk, out string why, keepTrack: true);
            Console.WriteLine(plan == null ? $"规划失败:{why}" : $"落 ({plan.LandCol},{plan.LandRow}) {plan.Cycles}下 {plan.Ticks}帧 平均{plan.AvgSpeed:0.0}");
            if (plan != null && args.Contains("--track"))
                for (int i = 0; i < plan.Track.Count; i += 6) Console.WriteLine($"  {i} ({plan.Track[i].X / 16:0.0},{(plan.Track[i].Y + p.HeightPx / 2.0) / 16:0.0}) v=({plan.Track[i].Vx:0.0},{plan.Track[i].Vy:0.0})");
            return 0;
        }

        public static int Run(string[] args)
        {
            int mapAt = Array.IndexOf(args, "--map");
            if (mapAt >= 0) return MapProbe(args, mapAt);
            int csvAt = Array.IndexOf(args, "--csv");
            string csv = csvAt >= 0 && csvAt + 1 < args.Length ? args[csvAt + 1] : null;
            var baseP = new NavProfile
            {
                HookRangePx = 300f, HookShootSpeed = 11.5f, HookPullSpeed = 11f, HookSizePx = 18f,
                ExtraJumps = true, ExtraJumpTicks = 11
            };
            var configs = new (string Name, NavProfile P)[]
            {
                ("钩爪+云朵瓶", baseP),
                ("钩爪+沙暴瓶", baseP with { ExtraJumpTicks = 45, ExtraJumpRunMult = 2f, ExtraJumpAccMult = 1.5f }),
                ("钩爪+云+加速靴", baseP with { SprintSpeed = 6f }),
                ("蝙蝠钩(14)+云", baseP with { HookPullSpeed = 14f, HookShootSpeed = 13.5f, HookRangePx = 500f }),
                ("钩爪+云 1.4.5跳", baseP with { GrappleJump145 = true }),
                ("抓钩(无瓶)", baseP with { ExtraJumps = false, ExtraJumpTicks = 0, GrappleJump145 = true }),
                ("钻石钩(无瓶)", baseP with { ExtraJumps = false, ExtraJumpTicks = 0, HookRangePx = 450f, HookShootSpeed = 12.5f, GrappleJump145 = true }),
                ("钻石钩+克盾(无瓶)", baseP with { ExtraJumps = false, ExtraJumpTicks = 0, HookRangePx = 450f, HookShootSpeed = 12.5f, GrappleJump145 = true, DashSpeed = 14.5f, DashCap = 12f, DashDecay = 0.985f, DashDecay2 = 0.94f, DashCooldown = 30 }),
                ("钻石钩+沙暴瓶", baseP with { HookRangePx = 450f, HookShootSpeed = 12.5f, ExtraJumpTicks = 45, ExtraJumpRunMult = 2f, ExtraJumpAccMult = 1.5f }),
                ("钻石钩+云朵瓶", baseP with { HookRangePx = 450f, HookShootSpeed = 12.5f }),
            };
            var terrains = new (string Name, int[] G)[] { ("平地300", Flat(330)), ("起伏", Rough(330)), ("带沟", Gaps(330)), ("大山", Mountains(330)), ("湖80", Flat(330)) };
            var lakes = new System.Collections.Generic.Dictionary<string, (int, int, int)> { ["湖80"] = (110, 189, 12) };
            foreach (bool air in args.Contains("--float") ? new[] { false, true } : args.Contains("--air") ? new[] { false, true } : new[] { false })
            {
            bool fl = args.Contains("--float") && air;
            HookSprintSim.AirOnly = args.Contains("--float") || air;
            HookSprintSim.Float = fl;
            Console.WriteLine(args.Contains("--float") ? (fl ? "== 滞留模式" : "== 速度模式") : air ? "== 只许空中(甩钩→松钩→二段跳)" : "== 自由选(含贴地滑)");
            foreach (var (tn, g) in terrains)
            {
                var view = lakes.TryGetValue(tn, out var lk) ? Build(g, lk.Item1, lk.Item2, lk.Item3) : Build(g);
                var w = new GridOverlay(view);
                int sx = 6;
                int feet = g[sx] - 1;
                foreach (var (cn, p) in configs)
                {
                    double left = sx * 16 + (32 - p.WidthPx) / 2.0, top = (feet + 1) * 16 - p.HeightPx;
                    double target = (sx + 300) * 16 + 8;
                    bool unk = false;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    HookSprintSim.Debug = args.Contains("--probe") && Environment.GetEnvironmentVariable("HS_PROBE") == tn + "|" + cn ? Console.WriteLine : null;
                    var plan = HookSprintSim.Plan(w, p, left, top, 0, 1, target, ref unk, out string why, keepTrack: true);
                    clock.Stop();
                    int walk = HookSprintSim.WalkTicks(p, 300 * 16);
                    if (plan == null) { Console.WriteLine($"{tn,-6} {cn,-14}{(air ? "[空中]" : "")} 不行:{why}"); continue; }
                    double dist = plan.LandCol - sx;
                    Console.WriteLine($"{tn,-6} {cn,-14}{(air ? "[空中]" : "")} 落({plan.LandCol},{plan.LandRow}) 走了 {dist} 列 用 {plan.Ticks} 帧 = {plan.Ticks / 60.0:0.0}s,"
                        + $" 循环 {plan.Cycles},最快 {plan.MaxSpeed:0.0} 平均 {plan.AvgSpeed:0.00} px/帧,落地 {plan.Track.Count(q => q.Vy == 0)} 帧 最快下落 {plan.Track.Max(q => q.Vy):0.0},最高脚行 {plan.ApexRow}(地面 {feet}),"
                        + $" 走平地 300 列 {walk} 帧 = {walk / 60.0:0.0}s,仿真 {clock.ElapsedMilliseconds}ms");
                    if (args.Contains("--cycles"))
                        foreach (var c in plan.Plan) Console.WriteLine($"     hold{c.Hold} fire@{c.FireAt} aim({c.AimTile.X},{c.AimTile.Y}) rel{c.ReleaseDist}");
                    if (csv != null)
                    {
                        Directory.CreateDirectory(csv);
                        var sb = new StringBuilder("t,x,y,vx,vy\n");
                        for (int i = 0; i < plan.Track.Count; i++)
                        {
                            var q = plan.Track[i];
                            sb.Append($"{i},{q.X:0.0},{q.Y:0.0},{q.Vx:0.00},{q.Vy:0.00}\n");
                        }
                        File.WriteAllText(Path.Combine(csv, $"sim_{(air ? "air_" : "")}{tn}_{cn.Replace('+', '_').Replace('(', '_').Replace(')', '_').Replace(' ', '_')}.csv"), sb.ToString());
                    }
                }
            }
            }
            return 0;
        }
    }
}
#endif
