using System;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【寻路骑疾旋鼬】(11-23,规则见 Core/Chillet.cs,全文 docs/CHILLET_EGG_1123.md)。
    // 每趟开工(TickWait,规划之前):远路(离目标 ≥ ChilletMinTiles 格)、人不在水里、没挂钩、没骑别的、Chillet.TravelRule 允许
    // (没翅膀、不在飞行坐骑模式;肉后有翅膀就不骑)→ 骑上,再规划:规划按 NavSnapshot.ChilletMounted 的参数(跑 6.5/冲撞 16/不能钩)。
    // 骑着时 CanCruise 返回 false(钩跑/翅膀巡航都不用,钩一挂上就下坐骑)。
    // 下来:路线下一条边要抓绳/甩钩(ChilletDismountFor,同史莱姆)、人进水、这趟结束(我们骑上的才下;boss 战中交给 ChilletRide)。
    // 每到一个走廊航点(新的一段)可以重新骑。/nav_caps {"chillet":false} 或 /chillet {"nav":false} 关
    public static partial class NavRunner
    {
        public static int ChilletMinTiles = 40;
        static int _chilletJob = -1;
        static bool _chilletOff;         // 这一段因为绳/钩/水下来了:到下一个航点前不再骑
        static uint _chilletOnTick;
        public static int ChilletRides, ChilletOffEdge, ChilletOffWater, ChilletOffEnd;
        public static long ChilletRideTicks;

        static bool ChilletOurs => global::AiTerra.ChilletRide.Owner == "nav";

        // TickWait 开头调(规划之前)。true = 这一帧骑上了,下一帧按骑着的参数规划
        // /chillet {"nav":false}(直播出问题时一键关):寻路正在走就当场重规划,TickWait 里落地就下坐骑、按不骑的身子重算
        public static void ChilletNavSwitchedOff()
        {
            if (_job == null || _phase is Phase.Idle or Phase.Paused) return;
            if (_phase == Phase.Running) Replan("寻路骑乘开关关了,下坐骑重算");
        }

        static bool TryChilletMount(Player player)
        {
            if (_job == null) return false;
            if (_chilletJob != _job.Id) { _chilletJob = _job.Id; _chilletOff = false; }
            // 骑着下水:坐骑在水里没建模,下来按游泳规划(防溺水在救时不管)
            if (global::AiTerra.Chillet.Riding(player) && player.wet && !Bot.Oxygen.Active)
            {
                global::AiTerra.Chillet.Dismount(player, "寻路", "进水了");
                if (ChilletOurs) global::AiTerra.ChilletRide.Owner = "";
                _chilletOff = true; ChilletOffWater++;
                return true;
            }
            // 寻路骑乘开关关了(/chillet {"nav":false},直播出问题时用):我们骑上的,落地就下来
            if (!global::AiTerra.Chillet.UseNav)
            {
                if (global::AiTerra.Chillet.Riding(player) && ChilletOurs && player.velocity.Y == 0f)
                {
                    global::AiTerra.Chillet.Dismount(player, "寻路", $"#{_job.Id} 寻路骑乘开关关了");
                    global::AiTerra.ChilletRide.Owner = "";
                    return true;
                }
                return false;
            }
            int pc = (int)(player.Center.X / 16f), pr = NavSnapshot.FeetRowOf(player);
            // 这一段去哪:走廊的当前航点,没有走廊就是终点
            var g = _corridor is { } run && !run.OnFinal ? run.Waypoint : Goal;
            bool under = Underground(pc, pr) || Underground(g.X, g.Y);
            // 【只在地下骑】(11-23 实测,docs/CHILLET_EGG_1123.md):地表 430/500 格骑着 54/65 秒,走路+克苏鲁盾冲刺 39 秒、钩跑 41/35 秒
            // (执行层跳的时候横速压在跑速 3 保落点,冲刺速度用不上;骑着身高 46px 还多挖 3 处缝);洞穴 215 行骑着 26 秒、不骑 50 秒。
            // 所以这一段起点、航点都在地表就不骑,骑着的(我们骑的)也下来
            // 【地表:能钩跑先钩跑,钩跑不了骑疾旋鼬代替走路】(11-23 主播)。实测西线 430 格钩跑 22.5 秒、骑 25.8 秒、走路 51 秒。
            // 钩跑能不能用要不骑的时候看(骑着 ProfileOf 是坐骑的身子);这一趟钩跑冲过头被关了(_sprintOffJob)、走廊不巡航的就骑
            if (!player.mount.Active) _sprintUsable = SprintOnly(NavSnapshot.ProfileOf(player));
            bool sprintFirst = _sprintUsable && HookSprintSim.Enabled && _sprintOffJob != _job.Id && !(_corridor?.NoCruise ?? _cruiseFailed)
                && !SprintTooNear(pc, g.X, g.Y);   // 近了钩跑不出手(SprintNearCols),也骑
            if ((ChilletOnlyUnder || sprintFirst) && !under)
            {
                if (global::AiTerra.Chillet.Riding(player) && ChilletOurs && player.velocity.Y == 0f)
                {
                    global::AiTerra.Chillet.Dismount(player, "寻路", $"#{_job.Id} 这一段在地表{(sprintFirst ? ",钩跑优先" : "")}(人 {pr} 行、航点 {g.Y} 行,地面线 {SurfaceRowAt(pc)}/{SurfaceRowAt(g.X)})");
                    global::AiTerra.ChilletRide.Owner = "";
                    return true;
                }
                return false;
            }
            if (_chilletOff || player.mount.Active || player.wet || player.grappling[0] >= 0 || player.pulley || _job.IgnoreWater && !NavSnapshot.WaterMode) return false;
            // 【悬空、挂在绳上不骑】(12-05 bug 3:12-04 21:24 克在直通车 A 井边被怪打下井,TickWait 报"骑着疾旋鼬悬空落不了地,先下坐骑",
            // 抓绳反射刚按上+右,下一帧这里又骑上(骑着抓不了绳),接着掉,每 60 帧一轮,从 719 行一路掉到 1124 行)。
            // 人在空中/绳上时骑上去只会接着掉:等落地站稳再说
            if (player.velocity.Y != 0f && !NearlyGrounded(player) || OnRopeTile(player)) return false;
            var prof = NavSnapshot.ProfileOf(player);
            if (!global::AiTerra.Chillet.TravelRule(player, prof.HasWings || prof.HasBroom, out _)) return false;
            int dist = Math.Abs(Goal.X - pc) + Math.Abs(Goal.Y - pr);
            if (dist < ChilletMinTiles) return false;
            if (!global::AiTerra.Chillet.Mount(player, "寻路", $"#{_job.Id} 远路 {dist} 格,{(Underground(pc, pr) ? "人在地下" : "这一段去地下")}")) return false;
            global::AiTerra.ChilletRide.Owner = "nav";
            ChilletRides++;
            _chilletOnTick = Main.GameUpdateCount;
            return true;
        }

        // /chillet {"only_under":true}:只在地下骑。11-23 起默认地表也骑(钩跑能用时让钩跑,见上),配置 ChilletSurface
        public static bool ChilletOnlyUnder = false;
        static bool _sprintUsable;
        const int UnderRows = 12;

        // 这一格在不在地下:比这一列的地面线(从天上往下第一块实心块)低 UnderRows 行以上。
        // 不用 Main.worldSurface:「鱼与克的145大师」worldSurface 529,地形在 320 行上下,整片地表都会算成地下
        static bool Underground(int col, int row) => row > SurfaceRowAt(col) + UnderRows;

        static readonly System.Collections.Generic.Dictionary<int, (int Row, uint Tick)> _surfCache = new();
        public static int SurfaceRowAt(int col)
        {
            col = Math.Clamp(col, 1, Main.maxTilesX - 2);
            if (_surfCache.TryGetValue(col, out var c) && Main.GameUpdateCount - c.Tick < 3600) return c.Row;
            int row = Main.maxTilesY - 1;
            // 从 0.4×worldSurface 往下找:上面是空岛,空岛下面不算地下
            for (int y = Math.Max(40, (int)(Main.worldSurface * 0.4)); y < Main.maxTilesY - 1; y++)
            {
                var t = Main.tile[col, y];
                if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) { row = y; break; }
                if (t.LiquidAmount > 0 && y > 100) { row = y; break; }   // 湖面、海面
            }
            _surfCache[col] = (row, Main.GameUpdateCount);
            return row;
        }

        // 骑着时这条边要抓绳/甩钩:先下来重新规划(原版骑着不能抓绳,钩一挂上就下坐骑)
        static bool ChilletDismountFor(NavEdge edge)
        {
            var p = Main.LocalPlayer;
            if (!global::AiTerra.Chillet.Riding(p)) return false;
            if (edge.Kind is not (EdgeKind.RopeGrab or EdgeKind.RopeClimb or EdgeKind.RopeDown or EdgeKind.RopeUp or EdgeKind.RopeExit or EdgeKind.Grapple)) return false;
            global::AiTerra.Chillet.Dismount(p, "寻路", $"#{_job?.Id} 遇到 {edge.Kind}");
            if (ChilletOurs) global::AiTerra.ChilletRide.Owner = "";
            _chilletOff = true; ChilletOffEdge++;
            return true;
        }

        // 到了下一个走廊航点:这一段可以重新骑
        static void ChilletLeg() => _chilletOff = false;

        // 这一趟结束:我们骑上的下来(boss 战中留给战斗那边管)
        static void ChilletAtEnd()
        {
            var p = Main.LocalPlayer;
            if (_chilletOnTick > 0) { ChilletRideTicks += Main.GameUpdateCount - _chilletOnTick; _chilletOnTick = 0; }
            if (!ChilletOurs || !global::AiTerra.Chillet.Riding(p)) return;
            if (global::AiTerra.ChilletRide.InFight && global::AiTerra.ChilletRide.RideRule(p, -1, out _)) { global::AiTerra.ChilletRide.Owner = "fight"; return; }
            if (p.velocity.Y != 0f) { _chilletLand = true; return; }   // 空中下坐骑会从坐骑高度掉下来:落地再下
            global::AiTerra.Chillet.Dismount(p, "寻路", "这一趟结束");
            global::AiTerra.ChilletRide.Owner = "";
            ChilletOffEnd++;
        }
        static bool _chilletLand;

        // 每帧(NavRunner 空闲时也调):结束时在空中的,落地再下
        public static void ChilletIdleTick(Player p)
        {
            if (!_chilletLand || p == null) return;
            if (IsActive || !ChilletOurs || !global::AiTerra.Chillet.Riding(p)) { _chilletLand = false; return; }
            if (p.velocity.Y != 0f) return;
            _chilletLand = false;
            global::AiTerra.Chillet.Dismount(p, "寻路", "这一趟结束(落地)");
            global::AiTerra.ChilletRide.Owner = "";
            ChilletOffEnd++;
        }

        public static string ChilletStatsJson() =>
            $"{{\"rides\":{ChilletRides},\"ride_secs\":{ChilletRideTicks / 60.0:0.0},\"off_edge\":{ChilletOffEdge},\"off_water\":{ChilletOffWater},\"off_end\":{ChilletOffEnd},\"min_tiles\":{ChilletMinTiles},\"only_under\":{(ChilletOnlyUnder ? "true" : "false")}}}";
    }
}
