using System;
using System.Text.Json;
using Terraria;
using AiTerra.Nav.Game;

namespace AiTerra
{
    internal static class NavPlantHttp
    {
        public static bool Handles(string path)
        {
#if NAV_PLANT_LIVE_TEST
            if(path.StartsWith("/test/navplant/",StringComparison.Ordinal))return true;
#endif
            return path is "/nav_recede" or "/nav2/go" or "/surface_goal" or "/plant_sites" or "/plant_trees" or "/plant_trees_status" or "/plant_trees_stop";
        }
        static (int Status, string Body) Game(Func<(int Status, string Body)> work) => HttpServerSystem.OnMain(work, out var answer, 2500) ? answer : Day2Http.Fail("game_busy", 503);
        static int? N(JsonElement o, string key, int? fallback = null)
        { if (!o.TryGetProperty(key, out var v)) return fallback; if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int n)) throw new ArgumentException(key); return n; }
        // reach 到了要用的工具比空手短多少格:最好的镐/锤/斧(或指定那一种)的 tileBoost,再减一格余量(和种树一样)
        static int ToolBoost(Terraria.Player p, string tool)
        {
            int Best(System.Func<Terraria.Item, int> power)
            {
                Terraria.Item best = null;
                foreach (var it in p.inventory) if (it != null && !it.IsAir && power(it) > 0 && (best == null || power(it) > power(best))) best = it;
                return best == null ? int.MaxValue : best.tileBoost;
            }
            int pick = Best(i => i.pick), hammer = Best(i => i.hammer), axe = Best(i => i.axe);
            int boost = tool switch { "pick" or "镐" => pick, "hammer" or "锤" => hammer, "axe" or "斧" => axe, _ => System.Math.Min(pick, System.Math.Min(hammer, axe)) };
            return (boost == int.MaxValue ? 0 : boost) - 1;
        }
        static bool? B(JsonElement o, string key)
        { if (!o.TryGetProperty(key, out var v)) return null; if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException(key); return v.GetBoolean(); }
        public static (int Status, string Body) Dispatch(string path, string payload)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload); var o = doc.RootElement;
                if (o.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_params");
#if NAV_PLANT_LIVE_TEST
                if(path=="/test/navplant/prepare")return Game(()=>Day2Http.Ok(NavPlantLiveFixture.Prepare(N(o,"boots",1)==1)));
                if(path=="/test/navplant/info")return Game(()=>Day2Http.Ok(NavPlantLiveFixture.Info()));
                if(path=="/test/navplant/geometry")return Game(()=>Day2Http.Ok(NavPlantLiveFixture.Geometry()));
                if(path=="/test/navplant/tree")return Game(()=>Day2Http.Ok(NavPlantLiveFixture.Tree()));
                if(path=="/test/navplant/quit"){MainThread.Queue(()=>Main.instance.Exit());return Day2Http.Ok(new{ok=true});}
#endif
                if (path == "/plant_trees_status") return Game(() => (200, PlantTrees.StatusJson()));
                if (path == "/plant_trees_stop") return Game(() => { PlantTrees.Stop(); return Day2Http.Ok(new { ok = true }); });
                if (path == "/nav_recede" || path == "/nav2/go")
                {
                    int? gx = N(o, "gx"), gy = N(o, "gy"); if (!gx.HasValue || !gy.HasValue) return Day2Http.Fail("coordinates_required");
                    bool stand = B(o, "stand") == true, reach = B(o, "reach") == true, mine = B(o, "exact") == true, snap = B(o, "snap") == true;
                    bool noMine = B(o, "no_dig") == true || B(o, "noDig") == true, noBuild = B(o, "no_build") == true;
                    bool? surface = B(o, "surface"); string mode = "";
                    bool corridor = B(o, "corridor") != false;   // 两级寻路默认开,"corridor":false 这趟一次规划到底
                    // 9.2(11-06 砸祭坛:reach 停在离祭坛 5~6 格,神锤够不着)。reach 算"够得着"要按到了要用的工具算手长:
                    // "tool":"hammer"/"pick"/"axe" 用那件最好的工具;"range_boost" 直接给;都不给按镐/锤/斧里最短的那把,再留一格余量
                    string reachTool = o.TryGetProperty("tool", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() : "";
                    int? rangeBoostIn = o.TryGetProperty("range_boost", out var rbv) && rbv.ValueKind == JsonValueKind.Number ? rbv.GetInt32() : null;
                    if (o.TryGetProperty("mode", out var m)) { if (m.ValueKind != JsonValueKind.String) throw new ArgumentException("mode"); mode = m.GetString(); }
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        if (gx < 0 || gy < 0 || gx >= Main.maxTilesX || gy >= Main.maxTilesY) return Day2Http.Fail("out_of_bounds");
                        RecedingNav.Mode selected = mode switch { "surface" => RecedingNav.Mode.Surface, "exact" or "stand" => RecedingNav.Mode.Stand, "reach" => RecedingNav.Mode.Reach, "mine" => RecedingNav.Mode.Mine, "snap" => RecedingNav.Mode.Snap, "near" or "" => RecedingNav.Mode.Near, _ => (RecedingNav.Mode)(-1) };
                        if ((int)selected < 0) return Day2Http.Fail("bad_mode");
                        bool precise = stand || reach || mine || snap || mode.Length > 0;
                        if (mode.Length == 0) selected = stand ? RecedingNav.Mode.Stand : reach ? RecedingNav.Mode.Reach : mine ? RecedingNav.Mode.Mine : snap ? RecedingNav.Mode.Snap : path == "/nav2/go" ? RecedingNav.Mode.Stand : RecedingNav.Mode.Near;
                        if (surface == true && precise && selected != RecedingNav.Mode.Surface) return Day2Http.Fail("conflicting_modes");
                        if (surface == true || surface != false && !precise && path == "/nav_recede" && SurfaceResolver.AutoSurface(p, gx.Value, gy.Value)) selected = RecedingNav.Mode.Surface;
                        PlantTrees.Stop(); Harvest.Stop();
                        // 远路先看看坐晶塔是不是明显更近(11-06 主播:寻路前提醒能用传送塔)。只提醒,照样出发;
                        // 回包带 pylon_hint,同时推一条 pylon_hint 事件(DSH 的工具结果里"期间事件"看得到)
                        string pylonHint = Pylons.Hint(p, gx.Value, gy.Value);
                        if (pylonHint != null) { EventBus.Emit("pylon_hint", "{\"text\":\"" + HttpServerSystem.JsonEscPublic(pylonHint) + "\"}"); DiagLog.Write("[pylon] " + pylonHint); }
                        if (path == "/nav2/go")
                        {
                            RecedingNav.Stop(); int job = NavRunner.ReserveId(); NavRunner.MarkTravel(job);
                            var tile = new Nav.Core.TilePos(gx.Value, gy.Value);
                            Nav.Core.NavGoal goal = selected == RecedingNav.Mode.Mine ? new Nav.Core.MineTile(tile) : selected == RecedingNav.Mode.Reach ? new Nav.Core.ReachTile(tile) : new Nav.Core.StandAt(tile);
                            NavRunner.Go(job, goal, nearRow: selected == RecedingNav.Mode.Near, rangeBoost: selected == RecedingNav.Mode.Reach ? rangeBoostIn ?? ToolBoost(p, reachTool) : 0, noDig: noBuild, noMine: noMine, surface: selected == RecedingNav.Mode.Surface, corridor: corridor);
                            return Day2Http.Ok(new { ok = true, accepted = true, id = job, mode = selected.ToString().ToLowerInvariant(), corridor = corridor && NavRunner.CorridorAuto, pylon_hint = pylonHint });
                        }
                        RecedingNav.Start(gx.Value, gy.Value, selected, rangeBoost: selected == RecedingNav.Mode.Reach ? rangeBoostIn ?? ToolBoost(p, reachTool) : 0, resumable: true, noMine: noMine, noBuild: noBuild, corridor: corridor);
                        return Day2Http.Ok(new { ok = true, accepted = true, id = NavRunner.CurrentId, mode = selected.ToString().ToLowerInvariant(), requested = new[] { gx.Value, gy.Value }, corridor = corridor && NavRunner.CorridorAuto, note = "poll /nav_recede_done or /nav2/status", pylon_hint = pylonHint });
                    });
                }
                if (path == "/surface_goal")
                {
                    int? surfaceX = N(o, "x") ?? N(o, "gx"); if (!surfaceX.HasValue) return Day2Http.Fail("x_required");
                    return Game(() =>
                    {
                        if (surfaceX < 0 || surfaceX >= Main.maxTilesX) return Day2Http.Fail("out_of_bounds");
                        var p = Main.LocalPlayer; var goal = SurfaceResolver.Resolve(surfaceX.Value, NavSnapshot.ProfileOf(p));
                        return goal.HasValue ? Day2Http.Ok(new { ok = true, requested_x = surfaceX.Value, gx = goal.Value.X, gy = goal.Value.Y, ground_y = goal.Value.Y + 1, mode = "surface" }) : Day2Http.Fail("surface_not_found", 409);
                    });
                }
                int spacing = N(o, "spacing", 4).Value, headroom = N(o, "headroom", 16).Value, radius = N(o, "radius", 60).Value, count = N(o, "count", 10).Value, limit = N(o, "limit", 100).Value;
                int? x = N(o, "x"), y = N(o, "y"), x0 = N(o, "x0"), y0 = N(o, "y0"), w = N(o, "w"), h = N(o, "h");
                if (spacing < 3 || spacing > 16 || headroom < 6 || headroom > 30 || radius < 1 || radius > 255 || count < 1 || count > 100 || limit < 1 || limit > 1000) return Day2Http.Fail("bad_params");
                if (x.HasValue != y.HasValue || (x0.HasValue || y0.HasValue || w.HasValue || h.HasValue) && !(x0.HasValue && y0.HasValue && w.HasValue && h.HasValue)) return Day2Http.Fail("bad_rectangle");
                if (w is <= 0 || h is <= 0 || w.HasValue && (long)w.Value * h.Value > 262144) return Day2Http.Fail("coverage_too_large");
                return Game(() =>
                {
                    var p = Main.LocalPlayer;
                    if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                    var sites = x.HasValue ? new System.Collections.Generic.List<TreeSite> { TreeSites.Check(x.Value, y.Value, spacing, headroom) }
                        : TreeSites.Scan(x0 ?? (int)(p.Center.X / 16) - radius, y0 ?? (int)(p.Bottom.Y / 16) - radius, w ?? (2 * radius + 1), h ?? (2 * radius + 1), spacing, headroom);
                    if (path == "/plant_trees") return PlantTrees.Start(sites, count, spacing, headroom, out string why) ? Day2Http.Ok(new { ok = true, accepted = true, note = "poll /plant_trees_status" }) : Day2Http.Fail(why, 409);
                    return Day2Http.Ok(new { ok = true, total = sites.Count, sites = sites.GetRange(0, Math.Min(limit, sites.Count)), spacing, headroom });
                });
            }
            catch (JsonException) { return Day2Http.Fail("bad_json"); }
            catch (ArgumentException e) { return Day2Http.Fail("bad_params", 400, e.Message); }
        }
    }
}
