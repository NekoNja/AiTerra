using System;
using System.Collections.Generic;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【寻路校准用的"只规划不走"】(11-23,NavCalib.cs)。和开工建走廊同一套:CorridorField.Capture + CorridorPlanner.Plan,
    // 没路就放宽余量 2、4 倍重采(PlanCorridorWidening),竖井照 KnownShafts 采,长段照 SubdivideLegs 补航点。
    // 走廊选项照 MakeCorridorOptions 抄(那边要读 _job,这里按"普通远路、能挖、不下水"给)
    public static partial class NavRunner
    {
        // 主线程调:读角色/装备/井,返回一个能在后台线程跑的规划函数
        public static Func<PlanRec> PreparePreview(Player player, TilePos from, TilePos to, bool calib)
        {
            var profile = NavSnapshot.ProfileOf(player);
            var shafts = KnownShafts(from, to);
            bool canFly = NavSnapshot.UseWings && PhysicsSimulator.WingTimeMaxOf(player) > 0f;
            bool ignoreWater = NavSnapshot.WaterMode;
            var opt = new CorridorOptions
            {
                AllowDig = true, AllowWater = ignoreWater, AllowLava = LavaWade.AllowForPlan(player), CanFly = canFly,
                SurfaceRow = (int)Main.worldSurface,
                HellRow = Main.UnderworldLayer,
                UndergroundFactor = global::AiTerra.Terrain.RemixLayers.UndergroundFactor(to.Y <= (int)Main.worldSurface && SprintOnly(profile) ? Math.Max(UndergroundFactor, 5f) : UndergroundFactor, to.Y),
                SlimeFloat = NavSnapshot.UseSlime && !ignoreWater && SlimeFloat.HasSaddle(player),
                UnknownPassable = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient,
            };
            int pick = profile.PickPower;
            bool onRope = player.pulley && Math.Abs((int)(player.Center.X / 16f) - from.X) <= 1;
            return () =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                CoarseGrid grid = null; CorridorResult res = null; string note = ""; int widen;
                for (widen = 1; widen <= MaxCorridorWiden; widen *= 2)
                {
                    grid = CorridorField.Capture(from, to, pick, out note, widen, shafts, calib);
                    res = CorridorPlanner.Plan(grid, from, to, opt, null, onRope);
                    if (res.Found) break;
                }
                if (widen > MaxCorridorWiden) widen = MaxCorridorWiden;
                var rec = new PlanRec { Calib = calib, Found = res.Found, Reason = res.Reason, Cost = res.Cost, Expanded = res.Expanded, Widen = widen, DigCells = res.DigCells, Note = note, At = DateTime.Now.ToString("MM-dd HH:mm:ss") };
                if (res.Found)
                {
                    SubdivideLegs(from, res);
                    var floats = new HashSet<(int, int)>();
                    var cells = new List<int[]>(res.CellPath.Count);
                    int calibCells = 0;
                    for (int i = 0; i < res.CellPath.Count; i++)
                    {
                        var (cx, cy) = res.CellPath[i];
                        if (i > 0 && res.CellPath[i - 1] == res.CellPath[i]) continue;   // 抓绳/松手原地换状态
                        int dy = i > 0 ? cy - res.CellPath[i - 1].cy : 0;
                        int kind = CellKind(grid, cx, cy, dy, res.OnRope[i], opt);
                        var c = grid.Center(cx, cy);
                        cells.Add(new[] { c.X, c.Y, kind });
                        rec.KindCells[kind]++;
                        if (grid.CalibMul != null) { int ci = cy * grid.Cols + cx; if (grid.CalibMul[ci] != 1f || grid.CalibAdd[ci] != 0f) calibCells++; }
                    }
                    rec.Cells = cells.ToArray();
                    rec.CalibCells = calibCells;
                    rec.Waypoints = res.Waypoints.ConvertAll(w => new[] { w.X, w.Y }).ToArray();
                }
                rec.Ms = clock.Elapsed.TotalMilliseconds;
                return rec;
            };
        }

        // 粗格路线每一格按走廊的价钱表认成哪种走法(和 CorridorPlanner.StepCost 的分类一致)
        static int CellKind(CoarseGrid grid, int cx, int cy, int dy, bool onRope, CorridorOptions opt)
        {
            var c = grid[cx, cy];
            if (onRope) return NavCalib.KRope;
            if (c.Unknown > 0) return NavCalib.KOther;
            if (CorridorPlanner.FloatCell(grid, cx, cy, opt) || c.Water >= 8 || c.Lava >= 8) return NavCalib.KSwim;
            if (c.Air == 0 || c.Air < 6 || c.Cracked >= 8 && dy <= 0) return NavCalib.KDig;
            if (CorridorPlanner.IsSky(c)) return dy > 0 ? NavCalib.KFall : opt.CanFly ? NavCalib.KFly : NavCalib.KBuild;
            if (dy < 0) return NavCalib.KJump;
            if (dy > 0) return NavCalib.KFall;
            return NavCalib.KWalk;
        }

        // 实跑时 /nav2/status 的 kind(边的种类或巡航阶段)→ 走法
        public static int KindOfStatus(string kind) => kind switch
        {
            "Walk" => NavCalib.KWalk,
            "StepUp" or "Jump" => NavCalib.KJump,
            "Fall" or "Drop" => NavCalib.KFall,
            "Grapple" or "HookSprint" => NavCalib.KHook,
            "MineForward" or "MineStairUp" or "MineDown" or "MineTarget" or "MineUp" => NavCalib.KDig,
            "Bridge" or "PlaceJump" or "PillarUp" => NavCalib.KBuild,
            "Cruise" or "BeeCruise" or "AirPass" or "MountFly" => NavCalib.KFly,
            "RopeGrab" or "RopeClimb" or "RopeExit" or "RopeDown" or "RopeUp" or "RopeRide" => NavCalib.KRope,
            "SlimeFloat" => NavCalib.KSwim,
            _ => NavCalib.KOther,
        };
    }
}
