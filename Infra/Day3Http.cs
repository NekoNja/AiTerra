using System;
using System.Linq;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
    // 1103 直播修的几处:回城重试、存过的箱子、战斗日志
    internal static class Day3Http
    {
        public static bool Handles(string path) =>
            path is "/buff_stations" or "/inv_tidy" or "/recall" or "/recall_status" or "/recall_stop" or "/summon" or "/summon_status" or "/summon_stop" or "/summon_site"
                or "/farm" or "/farm_status" or "/farm_stop" or "/find_walls" or "/debug_mount" or "/tile_use" or "/tile_use_status" or "/tile_use_stop" or "/clentaminate" or "/clentaminate_status" or "/clentaminate_stop"
                or "/build_template" or "/build_template_status" or "/build_template_stop"
                or "/loot_go" or "/loot_go_status" or "/loot_go_stop" or "/boss_loot" or "/stash_chests" or "/combat_log" or "/auto_consume"
                or "/debug_spawn" or "/debug_give" or "/debug_kill" or "/debug_npc" or "/debug_hp" or "/debug_take" or "/debug_tile" or "/debug_wind" or "/debug_shot_trace"
                or "/world_switch" or "/world_switch_status" or "/world_list"
                or "/pet_bank" or "/void_bag" or "/ig_bags" or "/tp_mate" or "/gear_advice" or "/inventory_ui" or "/guard" or "/guard_stop" or "/sky_climb" or "/sky_climb_status" or "/sky_climb_stop" or "/hook_dig" or "/hook_dig_status" or "/hook_dig_stop" or "/shimmer" or "/shimmer_reroll" or "/shimmer_reroll_status" or "/shimmer_reroll_stop" or "/home_stash" or "/home_stash_status" or "/home_stash_stop"
                or "/place_station" or "/place_station_status" or "/place_station_stop" or "/background_run"
                or "/reforge" or "/reforge_status" or "/reforge_stop"
                or "/pylons" or "/pylon_go" or "/pylon_go_status" or "/pylon_go_stop" or "/pylon_place" or "/pylon_shops" or "/pylon_buy" or "/pylon_buy_status" or "/pylon_buy_stop"
                or "/npc_homes" or "/npc_home" or "/tile_dump" or "/protect_area" or "/debug_time" or "/debug_item_trace" or "/pylon_site"
                or "/sell" or "/sell_status" or "/sell_stop" or "/parry" or "/emp_hits"
                or "/spawn_house" or "/spawn_house_status" or "/spawn_house_stop" or "/map_sync";

        // 溶液名字 → 物品 id。空 = 0(原版自己挑);认不出 = -1
        static int SolutionId(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return 0;
            if (int.TryParse(s, out int id)) return id;
            if (s.Contains("绿") || s.Contains("green") || s.Contains("净化") || s.Contains("pure")) return Terraria.ID.ItemID.GreenSolution;
            if (s.Contains("深蓝") || s.Contains("dark")) return Terraria.ID.ItemID.DarkBlueSolution;
            if (s.Contains("蓝") || s.Contains("blue") || s.Contains("神圣") || s.Contains("hallow")) return Terraria.ID.ItemID.BlueSolution;
            if (s.Contains("紫") || s.Contains("purple")) return Terraria.ID.ItemID.PurpleSolution;
            if (s.Contains("红") || s.Contains("red")) return Terraria.ID.ItemID.RedSolution;
            return -1;
        }

        // /sell 的 items:["水晶碎块", {"item":"蛛网","keep":20}, 502] 或 "水晶碎块、蛛网"
        static System.Collections.Generic.List<SellJob.Want> SellWants(JsonElement obj)
        {
            var list = new System.Collections.Generic.List<SellJob.Want>();
            if (!obj.TryGetProperty("items", out var v)) return list;
            void One(JsonElement e)
            {
                if (e.ValueKind == JsonValueKind.String)
                    foreach (var s in (e.GetString() ?? "").Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
                        list.Add(new SellJob.Want { Name = s.Trim() });
                else if (e.ValueKind == JsonValueKind.Number) list.Add(new SellJob.Want { Name = e.GetRawText() });
                else if (e.ValueKind == JsonValueKind.Object)
                {
                    string name = e.TryGetProperty("item", out var n) ? (n.ValueKind == JsonValueKind.Number ? n.GetRawText() : n.GetString())
                        : e.TryGetProperty("name", out var n2) ? n2.GetString() : "";
                    int keep = e.TryGetProperty("keep", out var k) && k.ValueKind == JsonValueKind.Number ? k.GetInt32() : 0;
                    list.Add(new SellJob.Want { Name = name ?? "", Keep = keep });
                }
            }
            if (v.ValueKind == JsonValueKind.Array) foreach (var e in v.EnumerateArray()) One(e);
            else One(v);
            return list;
        }

        static System.Collections.Generic.List<string> SellKeep(JsonElement obj)
        {
            var list = new System.Collections.Generic.List<string>();
            if (!obj.TryGetProperty("keep", out var v)) return list;
            if (v.ValueKind == JsonValueKind.Array)
                foreach (var e in v.EnumerateArray()) list.Add(e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText());
            else if (v.ValueKind == JsonValueKind.String)
                list.AddRange((v.GetString() ?? "").Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries));
            return list;
        }

        // 【名字清单参数】(11-19 联机第五天 B 组:/pet_bank items、/home_stash only 要一次给好几样):
        // ["夜光钥匙", 3, "souls"] 或 "夜光钥匙、金箱";数字当 id。没给返回空
        static System.Collections.Generic.List<string> NameList(JsonElement obj, string key)
        {
            var list = new System.Collections.Generic.List<string>();
            if (!obj.TryGetProperty(key, out var v)) return list;
            if (v.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in v.EnumerateArray())
                    if (e.ValueKind is JsonValueKind.String or JsonValueKind.Number) list.Add(e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText());
            }
            else if (v.ValueKind == JsonValueKind.String)
                list.AddRange((v.GetString() ?? "").Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries));
            else if (v.ValueKind == JsonValueKind.Number) list.Add(v.GetRawText());
            list.RemoveAll(string.IsNullOrWhiteSpace);
            return list;
        }

        static (int Status, string Body) Game(Func<(int Status, string Body)> work) =>
            HttpServerSystem.OnMain(work, out var result, timeoutMs: 2500) ? result : Day2Http.Fail("game_busy", 503);

        // 【11-18 联机第四天 bug】数字参数以前只认 JSON 整数:"4988"、4988.0 都抛 "must be an integer",agent 重发一次才好。
        // 现在数字、数字字符串、整数值的浮点都认(HttpParams.TryInt);null 当没给
        static long? Number(JsonElement obj, string key)
        {
            if (!obj.TryGetProperty(key, out var n) || n.ValueKind == JsonValueKind.Null) return null;
            if (!HttpParams.TryInt(n, out long value)) throw new ArgumentException(key + " must be an integer (数字或数字字符串都行)");
            return value;
        }

        // 12-04 #45:认不出物品时多给 candidates(模糊匹配的候选,名字+id);其余字段和以前的 Day2Http.Fail("unknown_item", 400, name) 一样
        static (int Status, string Body) UnknownItem(string name)
        {
            var (st, body) = Day2Http.Fail("unknown_item", 400, name);
            string cands = ItemFuzzy.CandidatesJson(name ?? "");   // 只读物品名表,哪个线程都行
            return body.EndsWith("}") ? (st, body.Substring(0, body.Length - 1) + ",\"candidates\":" + cands + "}") : (st, body);
        }

        // 12-02 通用 C / K13:/ig_bags 409 以前只有短码(no_bag 等),PowerShell 拿到也看不出原因 —— 每个短码一句人话
        static string IgBagsWhy(string code, string what) => code switch
        {
            "no_bag" => string.IsNullOrEmpty(what) || what == "all"
                ? "背包里没有「更好的体验」的袋子(药水袋/旗帜盒),没地方收也没地方取;东西都在背包里"
                : $"背包里没有 what={what} 那种袋子(potion = 药水袋,banner = 旗帜盒);不写 what 就是所有袋子",
            "not_in_bag" => "袋子里没有这件(要取的东西可能本来就在背包里,或在虚空袋/宠物里:/void_bag、/pet_bank)",
            "unknown_item" => "认不出 item,给物品名或 id",
            "inventory_full" or "full" => "背包满了取不出来,先腾格子",
            _ => "取不出来:背包可能满了,或袋子里那件被锁;看 result",
        };

        // 【11-18 联机第四天 bug】文本参数以前只认字符串:/summon、/shimmer 的 item 给数字 4988 反而抛 "must be a string"。
        // 现在数字转成文本("4988",各路由接着按 id 解析)、true/false 转 "true"/"false"、null 当空;对象/数组才报错
        static string Text(JsonElement obj, string key)
        {
            if (!obj.TryGetProperty(key, out var s)) return "";
            return HttpParams.AsText(s) ?? throw new ArgumentException(key + " must be a string or number");
        }

        public static (int Status, string Body) Dispatch(string path, string payload)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
                var obj = doc.RootElement;
                if (obj.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_request");

                if (path == "/recall")
                {
                    int tries = (int)(Number(obj, "tries") ?? 0);
                    // "keep_tasks":true:回城不叫停手上的任务(11-19 克 bug 18:去哥布林重铸的路上 /recall 抄近路,重铸被"外部叫停";
                    // 重铸/交易这类自己会从新位置接着寻路)。默认照旧:回城 = 不干手上的活了
                    bool rkeep = obj.TryGetProperty("keep_tasks", out var rkv) && rkv.ValueKind == JsonValueKind.True;
                    return Game(() => Recall.Start(tries, out string why, halt: !rkeep)
                        // 12-04 #50:床离家远时顶层也带 bed_warning(回的是床,不是家)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /recall_status\"" + Recall.BedWarningJson(Terraria.Main.LocalPlayer) + ",\"status\":" + Recall.StatusJson() + "}")
                        : Day2Http.Fail(why, 409));
                }
                if (path == "/recall_status") return Game(() => (200, Recall.StatusJson()));

                // 用召唤物(召 boss):{"item":"机械魔眼"} 或 id。举着的时候战斗不换手、走位照常,用掉了才算(11-08 直播)
                if (path == "/summon")
                {
                    string sname = Text(obj, "item");
                    int stype = int.TryParse(sname, out int sid) ? sid : (string.IsNullOrWhiteSpace(sname) ? 0 : Math.Max(0, HttpServerSystem.ResolveItemNamePublic(sname)));
                    int stries = (int)(Number(obj, "tries") ?? 0);
                    // "force":true:离天亮太近也召(默认拒,见 Flow/NightBoss.cs,11-19 克 bug 4)
                    bool sforce = obj.ValueKind == System.Text.Json.JsonValueKind.Object && obj.TryGetProperty("force", out var sfv) && sfv.ValueKind == System.Text.Json.JsonValueKind.True;
                    // 召唤地点(11-26,见 Flow/SummonSite.cs):地表线以下/群系不对默认先走过去再召;"walk":false 只回原因不走;"here":true 就地召
                    bool shere = obj.ValueKind == System.Text.Json.JsonValueKind.Object && obj.TryGetProperty("here", out var shv) && shv.ValueKind == System.Text.Json.JsonValueKind.True;
                    bool swalk = !(obj.ValueKind == System.Text.Json.JsonValueKind.Object && obj.TryGetProperty("walk", out var swv) && swv.ValueKind == System.Text.Json.JsonValueKind.False);
                    return Game(() => SummonJob.Start(stype, stries, out string why, obj.ValueKind == System.Text.Json.JsonValueKind.Object && obj.TryGetProperty("day", out var sday) && sday.ValueKind == System.Text.Json.JsonValueKind.True, sforce, shere, swalk)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /summon_status\",\"status\":" + SummonJob.StatusJson() + "}")
                        : Day2Http.Fail(why, 409, sname));
                }
                if (path == "/summon_status") return Game(() => (200, SummonJob.StatusJson()));
                // 只看不召:{"item":"明胶水晶"} → 这里能不能召(地表线/群系)、不能的话会走去哪
                if (path == "/summon_site")
                {
                    string qn = Text(obj, "item");
                    int qt = int.TryParse(qn, out int qid) ? qid : (string.IsNullOrWhiteSpace(qn) ? 0 : Math.Max(0, HttpServerSystem.ResolveItemNamePublic(qn)));
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (p == null || !p.active) return Day2Http.Fail("no_player", 409);
                        if (qt <= 0) return Day2Http.Fail("no_item", 400, qn);
                        SummonSite.ResetCache();
                        var rule = SummonSite.For(qt);
                        var v = SummonSite.Here(p, qt);
                        string pw = "";
                        var t = v.Ok ? null : SummonSite.Pick(p, qt, out pw);
                        int ly = SummonSite.LineRow((int)(p.Center.X / 16f), out string lsrc);
                        return (200, "{\"ok\":true,\"item\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(qt)) + "\",\"has_rule\":" + (rule != null ? "true" : "false")
                            + ",\"boss\":\"" + HttpServerSystem.JsonEscPublic(rule?.Boss ?? "") + "\",\"need_biome\":\"" + (rule?.Need.ToString() ?? "") + "\",\"prefer_biome\":\"" + (rule?.Prefer.ToString() ?? "") + "\""
                            + ",\"here\":" + v.Json() + ",\"walk_to\":" + (t != null ? t.Json() : "null") + ",\"pick_why\":\"" + HttpServerSystem.JsonEscPublic(pw) + "\""
                            + ",\"manual_line_points\":" + Nav.Game.ManualSurface.Points + ",\"line_here\":" + ly + ",\"line_here_src\":\"" + lsrc + "\"}");
                    });
                }
                if (path == "/emp_hits") return Game(() => (200, EmpressHits.StatusJson()));
                if (path == "/summon_stop") return Game(() => { SummonJob.Stop(); return (200, SummonJob.StatusJson()); });

                // 去捡地上的东西(怪物掉的,boss 掉落优先):{"radius":60,"x":..,"y":..,"seconds":120}。/loot_all 只是开着箱子时全拿
                // 指定拾取(11-09 主播):{"items":["暗影之魂", 521] 或 "暗影之魂、光明之魂"} 只捡这几种,地上的都算
                if (path == "/loot_go")
                {
                    int? lx = (int?)Number(obj, "x"), ly = (int?)Number(obj, "y");
                    int lr = (int)(Number(obj, "radius") ?? 60), ls = (int)(Number(obj, "seconds") ?? 120);
                    System.Collections.Generic.HashSet<int> only = null;
                    // 12-02 克 K1:{"only":[...]} 也认(和 /loot 的 only 一个叫法;以前不认,当成"没点名"只捡怪物掉的,回"范围里没有")
                    bool hasItems = obj.TryGetProperty("items", out _), hasOnly = !hasItems && obj.TryGetProperty("only", out _);
                    if (hasItems || hasOnly)
                    {
                        only = new System.Collections.Generic.HashSet<int>();
                        foreach (var name in hasItems ? System.Linq.Enumerable.Select(SellWants(obj), w => w.Name) : NameList(obj, "only"))
                        {
                            int t = int.TryParse(name.Trim(), out int tid) ? tid : Math.Max(0, HttpServerSystem.ResolveItemNamePublic(name.Trim()));
                            if (t <= 0) return UnknownItem(name);
                            only.Add(t);
                        }
                        if (only.Count == 0) return Day2Http.Fail("bad_params", 400, (hasItems ? "items" : "only") + " 是空的");
                    }
                    // 11-28 G5:boss/天界柱刚倒 90 秒内半径放宽到 100(widenAfterBoss)
                    return Game(() => LootSweep.Start(lx, ly, lr, ls, out string why, only, widenAfterBoss: true)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /loot_go_status\",\"status\":" + LootSweep.StatusJson() + "}")
                        : Day2Http.Fail(why, 409));
                }
                // boss 掉落(11-13):{"op":"list"} 宝藏袋在哪、旁边还有什么;{"op":"go"} 去最近那个袋子把袋子和旁边那批捡回来(进度 /loot_go_status)
                if (path == "/boss_loot")
                {
                    string op = Text(obj, "op") ?? "list";
                    int secs = (int)(Number(obj, "seconds") ?? 180);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        if (op == "list") return (200, BossLoot.ListJson(p));
                        if (op != "go") return Day2Http.Fail("bad_op", 400, op);
                        // 12-03 第 6 条:地上没袋子、袋子已经在背包里 → ok + already_held(哪一格),下一步 /open_bags
                        if (BossLoot.AlreadyHeld(p, out string heldJson)) return (200, heldJson);
                        if (!BossLoot.Go(p, secs, out string why, out string note)) return Day2Http.Fail(why, 409);
                        return (200, "{\"ok\":true,\"accepted\":true,\"result\":\"" + HttpServerSystem.JsonEscPublic(note) + "\",\"note\":\"poll /loot_go_status,结束有 task_done(task=loot_go)\"}");
                    });
                }
                if (path == "/loot_go_status") return Game(() => (200, LootSweep.StatusJson()));
                if (path == "/loot_go_stop") return Game(() => { LootSweep.Stop(); return (200, LootSweep.StatusJson()); });

                // 环境改造枪:{"x1":..,"x2":..,"y1"?,"y2"?,"depth":25,"reach":26,"solution":"绿","hallow":false,"seconds":300}
                if (path == "/clentaminate")
                {
                    var cp = Main.LocalPlayer;
                    int pcx = cp != null ? (int)(cp.Center.X / 16f) : 0;
                    int cx1 = (int)(Number(obj, "x1") ?? pcx - 40), cx2 = (int)(Number(obj, "x2") ?? pcx + 40);
                    int? cy1 = (int?)Number(obj, "y1"), cy2 = (int?)Number(obj, "y2");
                    int cdepth = (int)(Number(obj, "depth") ?? 0), creach = (int)(Number(obj, "reach") ?? 0), csec = (int)(Number(obj, "seconds") ?? 0);
                    string csol = Text(obj, "solution") ?? "";
                    int csolId = SolutionId(csol);
                    if (csolId < 0) return Day2Http.Fail("unknown_solution", 400, csol);
                    bool challow = obj.TryGetProperty("hallow", out var hv) && hv.ValueKind == JsonValueKind.True;
                    return Game(() => Clentaminate.Start(cx1, cx2, cy1, cy2, cdepth, creach, csolId, challow, csec, out string why)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /clentaminate_status\",\"status\":" + Clentaminate.StatusJson() + "}")
                        : Day2Http.Fail(why, 409));
                }
                // 照模板盖房:{"x":左上角列,"y"?:左上角行(不给按地面),"template"?:"pylon_house_23x8","pylon":"auto|none|名字","npcs":["渔夫","服装商"],"dry":true 只看计划}
                if (path == "/build_template")
                {
                    var bp = Main.LocalPlayer;
                    int bx = (int)(Number(obj, "x") ?? (bp != null ? (long)(bp.Center.X / 16f) - 11 : 0));
                    int? by = (int?)Number(obj, "y");
                    string btpl = Text(obj, "template") ?? "", bpylon = Text(obj, "pylon") ?? "auto";
                    bool bdry = obj.TryGetProperty("dry", out var dv) && dv.ValueKind == JsonValueKind.True;
                    int bsec = (int)(Number(obj, "seconds") ?? 0);
                    var bnpcs = new System.Collections.Generic.List<string>();
                    if (obj.TryGetProperty("npcs", out var nv))
                    {
                        if (nv.ValueKind == JsonValueKind.Array) foreach (var e in nv.EnumerateArray()) bnpcs.Add(e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText());
                        else if (nv.ValueKind == JsonValueKind.String) bnpcs.AddRange((nv.GetString() ?? "").Split(new[] { ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList());
                    }
                    // long_arm:默认开(和其他样板房一样隔空盖),给 false 走原版手长
                    bool barm = !(obj.TryGetProperty("long_arm", out var lav) && lav.ValueKind == JsonValueKind.False);
                    return Game(() => TemplateBuild.Start(btpl, bx, by, bpylon, bnpcs, bdry, bsec, out string why, barm)
                        ? (200, "{\"ok\":true,\"accepted\":" + (bdry ? "false" : "true") + ",\"note\":\"" + (bdry ? "只看计划,没开工" : "poll /build_template_status") + "\",\"status\":" + TemplateBuild.StatusJson() + "}")
                        : (409, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\",\"plan\":" + (TemplateBuild.PlanJson.Length > 0 ? TemplateBuild.PlanJson : "null") + "}"));
                }
                // 盖一间能设出生点的床房(默认模板 spawn_house_user_10x7),盖完走到床边设出生点:{"x"?,"y"?,"seconds"?,"template"?,"long_arm"?:默认 true},x 给左上角,不给就人左边 5 格
                if (path == "/spawn_house")
                {
                    var sp = Main.LocalPlayer;
                    int sx = (int)(Number(obj, "x") ?? (sp != null ? (long)(sp.Center.X / 16f) - 5 : 0));
                    int? sy = (int?)Number(obj, "y");
                    int ssec = (int)(Number(obj, "seconds") ?? 0);
                    string stpl = Text(obj, "template");
                    bool sarm = !(obj.TryGetProperty("long_arm", out var slv) && slv.ValueKind == JsonValueKind.False);
                    return Game(() => SpawnHouse.Start(sx, sy, ssec, out string why, stpl, sarm)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /spawn_house_status\",\"status\":" + SpawnHouse.StatusJson() + "}")
                        : (409, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\",\"plan\":" + (TemplateBuild.PlanJson.Length > 0 ? TemplateBuild.PlanJson : "null") + "}"));
                }
                if (path == "/spawn_house_status") return Game(() => (200, SpawnHouse.StatusJson()));
                if (path == "/spawn_house_stop") return Game(() => { SpawnHouse.Stop(); return (200, SpawnHouse.StatusJson()); });
                if (path == "/build_template_status") return Game(() => (200, TemplateBuild.StatusJson()));
                if (path == "/build_template_stop") return Game(() => { TemplateBuild.Stop(); return (200, TemplateBuild.StatusJson()); });
                // 右键这一格(祭坛、拉杆、门……):{"x":..,"y":..,"seconds":60}。够不着先走过去。进度 /tile_use_status,停 /tile_use_stop
                if (path == "/tile_use")
                {
                    int? ux = (int?)Number(obj, "x") ?? (int?)Number(obj, "tile_x"), uy = (int?)Number(obj, "y") ?? (int?)Number(obj, "tile_y");
                    if (!ux.HasValue || !uy.HasValue) return Day2Http.Fail("coordinates_required", 400);
                    int usec = (int)(Number(obj, "seconds") ?? 0);
                    return Game(() => TileUse.Start(ux.Value, uy.Value, usec, out string why)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"" + (TileUse.IsBed
                            ? "poll /tile_use_status。右键床=设重生点:结束后看 spawn_result(set=设上了 / already=本来就是 / not_set=没设上,reason 写原因)和 spawn"
                            : "poll /tile_use_status") + "\",\"status\":" + TileUse.StatusJson() + "}")
                        : Day2Http.Fail(why, 409));
                }
                // 定点刷怪:{"mode":"stand"|"patrol","x"?,"y"?,"bx","by"(巡逻的另一头),"leash":6,"radius":40,"dwell":120,"seconds":600,
                //   "items":["圣骑士锤"](地上出现就去捡),"want":[{"item":"灵质","count":20}](背包里攒够就停)}
                if (path == "/farm")
                {
                    string fmode = (Text(obj, "mode") ?? "stand").ToLowerInvariant();
                    int? fax = (int?)Number(obj, "x"), fay = (int?)Number(obj, "y"), fbx = (int?)Number(obj, "bx"), fby = (int?)Number(obj, "by");
                    int fleash = (int)(Number(obj, "leash") ?? 0), fradius = (int)(Number(obj, "radius") ?? 0), fdwell = (int)(Number(obj, "dwell") ?? 0), fsec = (int)(Number(obj, "seconds") ?? 0);
                    var fpick = new System.Collections.Generic.HashSet<int>();
                    if (obj.TryGetProperty("items", out _))
                        foreach (var w in SellWants(obj))
                        {
                            int t = int.TryParse(w.Name, out int tid) ? tid : Math.Max(0, HttpServerSystem.ResolveItemNamePublic(w.Name));
                            if (t <= 0) return UnknownItem(w.Name);
                            fpick.Add(t);
                        }
                    var fwant = new System.Collections.Generic.List<(int, int)>();
                    if (obj.TryGetProperty("want", out var wv) && wv.ValueKind == JsonValueKind.Array)
                        foreach (var e in wv.EnumerateArray())
                        {
                            string wn = e.ValueKind == JsonValueKind.Object ? (e.TryGetProperty("item", out var wi) ? (wi.ValueKind == JsonValueKind.String ? wi.GetString() : wi.GetRawText()) : "") : e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText();
                            int wc = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("count", out var wcv) && wcv.ValueKind == JsonValueKind.Number ? wcv.GetInt32() : 1;
                            int t = int.TryParse(wn, out int tid) ? tid : Math.Max(0, HttpServerSystem.ResolveItemNamePublic(wn));
                            if (t <= 0) return UnknownItem(wn);
                            fwant.Add((t, Math.Max(1, wc)));
                        }
                    // "ground":true/false 贴地(端点落到地面、巡逻期间寻路不飞);不给时巡逻默认开、站桩默认关(11-19 克 bug 5、鱼 bug 7)
                    bool? fground = obj.TryGetProperty("ground", out var fgv) ? fgv.ValueKind == JsonValueKind.True ? true : fgv.ValueKind == JsonValueKind.False ? false : null : null;
                    return Game(() => Farm.Start(fmode == "patrol", fax, fay, fbx, fby, fleash, fradius, fdwell, fsec, fpick, fwant, out string why, fground)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /farm_status\",\"status\":" + Farm.StatusJson() + "}")
                        : Day2Http.Fail(why, 409));
                }
                if (path == "/farm_status") return Game(() => (200, Farm.StatusJson()));
                if (path == "/farm_stop") return Game(() => { Farm.Stop(); return (200, Farm.StatusJson()); });
                // 按背景墙找地方:{"wall":"brick|slab|tile"(地牢三类)或墙 id 或 WallID 英文名的一部分,"x"?,"y"?,"radius":200,"n":8}
                if (path == "/find_walls")
                {
                    string wq = Text(obj, "wall") ?? (Number(obj, "wall") is long wd ? wd.ToString() : "");
                    if (!Farm.ParseWalls(wq, out var wset, out int wkind)) return Day2Http.Fail("unknown_wall", 400, wq + "(给 brick/slab/tile、墙 id 或 WallID 英文名)");
                    int? wx = (int?)Number(obj, "x"), wy = (int?)Number(obj, "y");
                    int wr = (int)(Number(obj, "radius") ?? 200), wn2 = (int)(Number(obj, "n") ?? 8);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active) return Day2Http.Fail("no_player", 409);
                        return (200, Farm.FindWalls(wx ?? (int)(p.Center.X / 16f), wy ?? (int)(p.Center.Y / 16f), wr, wset, wkind, wn2));
                    });
                }
                // 地狱烙印格挡开关:{"on":bool,"all":bool(小怪也挡),"raise_at":帧,"reset":true(清计数)};不带参数只看状态
                if (path == "/parry")
                {
                    return Game(() =>
                    {
                        if (obj.TryGetProperty("on", out var pon) && (pon.ValueKind == JsonValueKind.True || pon.ValueKind == JsonValueKind.False)) ShieldParry.Enabled = pon.GetBoolean();
                        if (obj.TryGetProperty("all", out var pall) && (pall.ValueKind == JsonValueKind.True || pall.ValueKind == JsonValueKind.False)) ShieldParry.AllFights = pall.GetBoolean();
                        if (Number(obj, "raise_at") is long ra) ShieldParry.RaiseAt = (int)System.Math.Clamp(ra, 1, 20);
                        if (obj.TryGetProperty("guard", out var pg) && (pg.ValueKind == JsonValueKind.True || pg.ValueKind == JsonValueKind.False)) ShieldParry.GuardOn = pg.GetBoolean();
                        if (Number(obj, "guard_at") is long ga) ShieldParry.GuardAt = (int)System.Math.Clamp(ga, 1, 20);
                        if (obj.TryGetProperty("reset", out var prs) && prs.ValueKind == JsonValueKind.True)
                        {
                            ShieldParry.Raises = ShieldParry.Parries = ShieldParry.Misses = ShieldParry.HitsWhileRaised = ShieldParry.NotRaised = ShieldParry.GuardRaises = ShieldParry.GuardHits = ShieldParry.CounterSwings = ShieldParry.CounterHits = 0;
                            DashParry.Tries = DashParry.Bounces = DashParry.HitAnyway = 0;
                        }
                        // 克苏鲁之盾格挡(11-17,见 DashParry):{"dash":bool,"dash_all":bool(小怪也冲),"dash_at":帧}
                        if (obj.TryGetProperty("dash", out var pd) && (pd.ValueKind == JsonValueKind.True || pd.ValueKind == JsonValueKind.False)) DashParry.Enabled = pd.GetBoolean();
                        if (obj.TryGetProperty("dash_all", out var pda) && (pda.ValueKind == JsonValueKind.True || pda.ValueKind == JsonValueKind.False)) DashParry.AllFights = pda.GetBoolean();
                        if (Number(obj, "dash_at") is long dat) DashParry.DashAt = (int)System.Math.Clamp(dat, 2, 20);
                        string ps = ShieldParry.StatusJson();
                        return (200, ps.Substring(0, ps.Length - 1) + ",\"dash_parry\":" + DashParry.StatusJson() + "}");
                    });
                }
                // 联机全图同步(MapSync):{"request":true} 再向服务器要一次;只看进度给 {}
                if (path == "/map_sync")
                {
                    bool req = obj.TryGetProperty("request", out var mr2) && mr2.ValueKind == JsonValueKind.True;
                    return Game(() => { if (req) MapSync.Request(); var (ld, tt) = MapSync.Progress(); return (200, $"{{\"ok\":true,\"loaded\":{ld},\"total\":{tt},\"mp\":{(Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient ? "true" : "false")}}}"); });
                }
                if (path == "/debug_mount")
                {
                    int mu = (int)(Number(obj, "up") ?? 60), md = (int)(Number(obj, "down") ?? 90), mdash = (int)(Number(obj, "dash_at") ?? 0);
                    bool mright = obj.TryGetProperty("right", out var mr) && mr.ValueKind == JsonValueKind.True;
                    bool mmount = !(obj.TryGetProperty("mount", out var mm) && mm.ValueKind == JsonValueKind.False);
                    int mtype = (int)(Number(obj, "type") ?? -1);
                    // {"item":4981}:按这个坐骑物品的 mountType 骑(明胶后座 = 羽翼史莱姆)
                    if (Number(obj, "item") is long mitem && Terraria.ID.ContentSamples.ItemsByType.TryGetValue((int)mitem, out var mit)) mtype = mit.mountType;
                    // 测试用 {"equip":4981}:把背包里这个坐骑物品换进坐骑栏(原来的换回那一格),不量物理
                    if (Number(obj, "equip") is long meq)
                        return Game(() =>
                        {
                            var p = Main.LocalPlayer;
                            for (int i = 0; i < 58; i++)
                                if (p.inventory[i].type == (int)meq)
                                {
                                    // 钩爪换进钩爪栏(11-22 地下寻路测试:老角色钩爪栏的钩换成宝石钩)
                                    int ms = p.inventory[i].shoot > 0 && Main.projHook[p.inventory[i].shoot] ? 4 : 3;
                                    string old = p.miscEquips[ms].Name;
                                    (p.miscEquips[ms], p.inventory[i]) = (p.inventory[i], p.miscEquips[ms]);
                                    return (200, "{\"ok\":true,\"" + (ms == 4 ? "hook_slot" : "mount_slot") + "\":\"" + HttpServerSystem.JsonEscPublic(p.miscEquips[ms].Name) + "\",\"old\":\"" + HttpServerSystem.JsonEscPublic(old) + "\",\"swapped_to\":" + i + "}");
                                }
                            return Day2Http.Fail("not_in_inventory", 409);
                        });
                    return Game(() => MountProbe.Start(mu, md, mright, mmount, mdash, mtype, (int)(Number(obj, "hover") ?? 0), obj.TryGetProperty("rejump", out var mrj) && mrj.ValueKind == JsonValueKind.True) ? (200, "{\"ok\":true}") : Day2Http.Fail("no_player", 409));
                }
                if (path == "/tile_use_status") return Game(() => (200, TileUse.StatusJson()));
                if (path == "/tile_use_stop") return Game(() => { TileUse.Stop(); return (200, TileUse.StatusJson()); });
                if (path == "/clentaminate_status") return Game(() => (200, Clentaminate.StatusJson()));
                if (path == "/clentaminate_stop") return Game(() => { Clentaminate.Stop(); return (200, Clentaminate.StatusJson()); });
                if (path == "/recall_stop") return Game(() => { Recall.Stop(); return (200, Recall.StatusJson()); });

                if (path == "/stash_chests")
                {
                    string name = Text(obj, "name");
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        return p == null || !p.active ? Day2Http.Fail("no_player", 409) : (200, StashLedger.Json(p, name));
                    });
                }

                if (path == "/auto_consume")
                {
                    // 不给 on 就只看状态
                    bool? on = null;
                    if (obj.TryGetProperty("on", out var v))
                    {
                        if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("on must be boolean");
                        on = v.GetBoolean();
                    }
                    // {"drink_buffs":true|false|"auto"}:喝不喝增益药水(装了「更好的体验」auto = 不喝,11-13)
                    bool setDb = obj.TryGetProperty("drink_buffs", out var dbv);
                    bool? db = setDb && dbv.ValueKind is JsonValueKind.True or JsonValueKind.False ? dbv.GetBoolean() : null;
                    return Game(() =>
                    {
                        if (on.HasValue) AutoConsume.Enabled = on.Value;
                        if (setDb) AutoConsume.DrinkBuffsSetting = db;
                        return (200, AutoConsume.StatusJson());
                    });
                }

                // 【测试用,等于作弊】。实机测自动捕虫、自动用消耗品时造几只虫、给几样东西,和 /teleport 一个级别。
                // 只认单机:联机客户端自己生成的 NPC 不同步
                if (path is "/debug_spawn" or "/debug_give")
                {
                    bool npc = path == "/debug_spawn";
                    string name = Text(obj, npc ? "npc" : "item");
                    int count = (int)Math.Clamp(Number(obj, "count") ?? 1, 1, npc ? 20 : 9999);
                    int dx = (int)Math.Clamp(Number(obj, "dx") ?? 6, -40, 40);
                    int type = int.TryParse(name, out int id) ? id
                        : npc ? (Terraria.ID.NPCID.Search.TryGetId(name, out id) ? id : 0)
                        : (Terraria.ID.ItemID.Search.TryGetId(name, out id) ? id : 0);
                    // 模组物品:"deepseek/DeepSeekPetDoll"、内部名、显示名都认
                    if (type <= 0 && !npc && !string.IsNullOrWhiteSpace(name)) type = Math.Max(0, HttpServerSystem.ResolveItemNamePublic(name));
                    if (type <= 0) return Day2Http.Fail("unknown_" + (npc ? "npc" : "item"), 400, name);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        // 联机:刷怪归服务器,客户端刷了别人看不见;物品客户端 NewItem 原版会同步给服务器,放开(11-12 测分半建场地要给材料)
                        if (npc && Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) return Day2Http.Fail("singleplayer_only", 409);
                        var source = p.GetSource_Misc("terrablind_debug");
                        if (!npc)
                        {
                            // {"at":[x,y]}:不给到手上,在那一格掉在地上,算怪物掉的(自动拾取只捡怪物掉的),测自动拾取用
                            if (obj.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Array && at.GetArrayLength() == 2)
                            {
                                int tx = at[0].GetInt32(), ty = at[1].GetInt32();
                                int idx = Item.NewItem(new Terraria.DataStructures.EntitySource_Loot(p, "terrablind_debug"), tx * 16, ty * 16, 16, 16, type, count);
                                return Day2Http.Ok(new { ok = true, item = Lang.GetItemNameValue(type), type, count, at = new[] { tx, ty }, index = idx });
                            }
                            // 联机:QuickSpawnItem 是掉在脚下等原版捡,11-13 实测机械魔眼掉了却一直没进背包(召唤报 not_in_inventory)
                            // → 先直接塞进背包空格(主背包 0..49),塞不下才掉地上
                            var probe = new Item(); probe.SetDefaults(type);
                            int left = count, maxStack = Math.Max(1, probe.maxStack);
                            // {"pickup":true}:像从地上捡起来一样先过 ItemLoader.OnPickup(「更好的体验」的药水袋/旗帜盒在这里收走,11-13)。
                            // 返回 false = 被模组收走了;联机客户端 NewItem 掉地上的会凭空没了,测这类功能只能走这条
                            bool viaPickup = obj.TryGetProperty("pickup", out var pkEl) && pkEl.ValueKind == JsonValueKind.True;
                            int absorbed = 0;
                            if (viaPickup)
                            {
                                while (left > 0)
                                {
                                    var it = new Item(); it.SetDefaults(type); it.stack = Math.Min(left, maxStack);
                                    int before = it.stack;
                                    bool keep = Terraria.ModLoader.ItemLoader.OnPickup(it, p);
                                    int took = keep ? before - Math.Max(0, it.IsAir ? 0 : it.stack) : before;
                                    absorbed += took; left -= took;
                                    if (keep && took == 0) break;   // 没人要,剩下的照常进背包
                                }
                            }
                            for (int s = 0; s < 50 && left > 0; s++)
                            {
                                var it = p.inventory[s];
                                if (it.type == type && it.stack < it.maxStack) { int add = Math.Min(left, it.maxStack - it.stack); it.stack += add; left -= add; }
                            }
                            for (int s = 0; s < 50 && left > 0; s++)
                            {
                                if (!p.inventory[s].IsAir) continue;
                                var it = new Item(); it.SetDefaults(type); it.stack = Math.Min(left, maxStack); left -= it.stack;
                                p.inventory[s] = it;
                                if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
                                    NetMessage.SendData(Terraria.ID.MessageID.SyncEquipment, -1, -1, null, p.whoAmI, s);
                            }
                            if (left > 0) p.QuickSpawnItem(source, type, left);
                            return Day2Http.Ok(new { ok = true, item = Lang.GetItemNameValue(type), type, count, absorbed, dropped = left });
                        }
                        // {"at":[x,y]}:刷在指定格(主播 11-10:"离远一点别在脸上刷","80格以外"),dx 只够 ±40
                        if (obj.TryGetProperty("at", out var nat) && nat.ValueKind == JsonValueKind.Array && nat.GetArrayLength() == 2)
                        {
                            int ax = nat[0].GetInt32(), ay = nat[1].GetInt32();
                            for (int i = 0; i < count; i++) NPC.NewNPC(source, (ax + i % 5) * 16 + 8, ay * 16, type);
                            return Day2Http.Ok(new { ok = true, npc = Lang.GetNPCNameValue(type), type, count, at = new[] { ax, ay } });
                        }
                        for (int i = 0; i < count; i++)
                            NPC.NewNPC(source, (int)p.Center.X + (dx + i % 5) * 16, (int)p.Center.Y - 16, type);
                        return Day2Http.Ok(new { ok = true, npc = Lang.GetNPCNameValue(type), type, count });
                    });
                }


                // 放制作台:{"item":"工作台","force":false,"radius":200}。200 格内有同一种就不放(报 station_exists 和位置),
                // 没有就自己找位置走过去放,放完核对;没放成说清楚原因和期间被谁打断
                if (path == "/place_station")
                {
                    string item = Text(obj, "item") ?? "";
                    bool force = obj.TryGetProperty("force", out var fv) && fv.ValueKind == JsonValueKind.True;
                    int radius = (int)(Number(obj, "radius") ?? StationPlace.ExistRadius);
                    if (item.Length == 0) return Day2Http.Fail("bad_params", 400, "要 item");
                    // 11-23:near:[x,y] 以那一格为中心找位置(放到家里);不给就以人为中心,10 格内先找
                    (int x, int y)? near = null;
                    if (obj.TryGetProperty("near", out var nv) && nv.ValueKind == JsonValueKind.Array && nv.GetArrayLength() == 2
                        && nv[0].TryGetInt32(out int nx) && nv[1].TryGetInt32(out int ny)) near = (nx, ny);
                    return Game(() => StationPlace.Start(item, force, radius, out string why, out string json, near)
                        ? (200, "{\"ok\":true,\"accepted\":true," + json + ",\"note\":\"poll /place_station_status\"}")
                        : (200, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"" + (json.Length > 0 ? "," + json : "") + "}"));
                }
                if (path == "/place_station_status") return (200, StationPlace.StatusJson());
                if (path == "/place_station_stop") return Game(() => { StationPlace.Stop(); return (200, StationPlace.StatusJson()); });

                // 世界魔镜:{"world":"世界名或文件名"} 举起世界魔镜换过去;不给 world 就按列表换到下一个。要身上有世界魔镜
                if (path == "/world_switch")
                {
                    string world = Text(obj, "world");
                    return Game(() => WorldSwitch.Start(world, out string why)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /world_switch_status\",\"status\":" + WorldSwitch.StatusJson() + "}")
                        : Day2Http.Fail(why, 409));
                }
                if (path == "/world_switch_status") return (200, WorldSwitch.StatusJson());
                if (path == "/world_list") return Game(() => (200, WorldSwitch.ListJson()));

                // 宠物存钱罐:{"op":"list"|"open"|"close"|"deposit"|"withdraw","item":"名字","count":N,"keep":"留在身上的,逗号分开"}
                // 【items 一次存/取好几样】(11-19 联机第五天 克 bug 18:一次只能存一种,存十样要开十次):
                // {"op":"deposit","items":["蛛网","钛金锭",3]};item 给数组也行,和 items 合起来
                // 11-22 放置类增益物(篝火/心灯/水晶球/巴斯特雕像…)收进存钱罐:{} 看状态,{"on":false} 关自动收
                if (path == "/buff_stations")
                {
                    if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("on", out var bsOn) && bsOn.ValueKind is JsonValueKind.True or JsonValueKind.False) BuffStations.On = bsOn.GetBoolean();
                    return Game(() => (200, BuffStations.StatusJson(Main.LocalPlayer)));
                }
                // 12-05 背包整理:{} 看状态(身上/小鲸鱼的召唤物、哪些过时、哪些武器算淘汰为什么);
                // 改配置 {"on":false} / {"summons":false} / {"weapons":false} / {"hotbar":false} / {"summon_keep":1} / {"class_keep_top":4} / {"offclass_keep":1}
                // / {"always_keep":["永夜刃"]} / {"always_obsolete":[...]} / {"never_obsolete":[...]},改了写回 inv_tidy.json
                if (path == "/inv_tidy")
                    return Game(() => { InvTidy.Set(obj); return (200, InvTidy.StatusJson(Main.LocalPlayer)); });
                if (path == "/pet_bank")
                {
                    string op = Text(obj, "op") ?? "list";
                    var itemNames = NameList(obj, "items");
                    if (obj.TryGetProperty("item", out var itemv) && itemv.ValueKind == JsonValueKind.Array) itemNames.AddRange(NameList(obj, "item"));
                    else if (Text(obj, "item") is { Length: > 0 } one) itemNames.Insert(0, one);
                    string item = string.Join(",", itemNames);
                    string keep = string.Join(",", SellKeep(obj));   // 11-18:keep 数组/字符串都认(以前数组 400)
                    int count = (int)(Number(obj, "count") ?? 0);
                    // 11-25 鱼 六.2:存完一格马上再存报 busy(上一趟抱宠物/开存钱罐要 1.5~5 秒),血月背包满时拾取全丢。
                    // 存/取/打开:上一趟还在跑就在这边等它做完(最多 8 秒,每 100ms 看一次)再接,不回 busy
                    if (op is "open" or "deposit" or "withdraw")
                        for (int w = 0; w < 80 && PetBank.IsRunning; w++) System.Threading.Thread.Sleep(100);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        string why = "";
                        switch (op)
                        {
                            // 小鲸鱼要先抱起来,存钱罐几帧后才开:返回 running,再用 {"op":"list"} 看 outcome/last
                            case "open": case "deposit": case "withdraw":
                                if (!PetBank.Start(op, item, count, keep, out why, agent: true)) return Day2Http.Fail(why, 409);
                                break;
                            case "close": PetBank.Close(p); break;
                            // 身上超过多少就自动存钱:{"op":"auto_coins","on":true,"gold":10},不带 on/gold 只看状态
                            case "auto_coins":
                                if (obj.TryGetProperty("on", out var onv) && onv.ValueKind is JsonValueKind.True or JsonValueKind.False) AutoCoinBank.Enabled = onv.GetBoolean();
                                if (Number(obj, "gold") is long g && g > 0) AutoCoinBank.ThresholdCopper = g * 10000;
                                return (200, AutoCoinBank.StatusJson());
                            case "list": break;
                            default: return Day2Http.Fail("bad_op", 400, op);
                        }
                        return (200, PetBank.ListJson(p));
                    });
                }

                // 虚空袋:{"op":"list"|"open"|"close"|"deposit"|"withdraw"|"auto","item":"名字","count":N,"keep":"留在身上的","on":true}
                // deposit/withdraw 返回 running,做完有 task_done(task=void_bag);再 {"op":"list"} 看 outcome/last
                if (path == "/void_bag")
                {
                    string op = Text(obj, "op") ?? "list";
                    string item = Text(obj, "item") ?? "";
                    string keep = string.Join(",", SellKeep(obj));   // 11-18:keep 数组/字符串都认(以前数组 400)
                    int count = (int)(Number(obj, "count") ?? 0);
                    bool? on = obj.TryGetProperty("on", out var onv) && onv.ValueKind is JsonValueKind.True or JsonValueKind.False ? onv.GetBoolean() : null;
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        string why = "";
                        switch (op)
                        {
                            case "open": case "deposit": case "withdraw":
                                if (!VoidBag.Start(op, item, count, keep, out why)) return Day2Http.Fail(why, 409);
                                break;
                            case "close": VoidBag.Close(p); break;
                            // 原版"背包满了捡的东西自动进袋子":{"op":"auto","on":true}
                            case "auto":
                                if (!VoidBag.Has(p)) return Day2Http.Fail(VoidBag.NoBagWhy, 409);
                                if (on is bool b) VoidBag.SetAuto(p, b);
                                break;
                            case "list": break;
                            default: return Day2Http.Fail("bad_op", 400, op);
                        }
                        return (200, VoidBag.ListJson(p));
                    });
                }

                // 微光转换(11-13):{"item":"名字或id","count":N} 背包里的放进微光(人泡在微光里、站在微光岸边 8 格内(11-16,不用下水)、或快速微光解锁)(照原版 GetShimmered,产物自动捡回背包,90 帧后 shimmer_done 事件);
                // {"op":"check","item":...} 只看能不能转、转成什么;{"op":"status"} 看上次结果和快速微光解锁没有
                if (path == "/shimmer")
                {
                    string op = Text(obj, "op") ?? "go";
                    string name = Text(obj, "item") ?? "";
                    int count = (int)(Number(obj, "count") ?? 0);
                    int slot = (int)(Number(obj, "slot") ?? -1);
                    // 11-19 鱼 bug 5:{"go":true} 不在微光边就先走过去再转
                    // 11-28 G5(第 8 条):go 默认开(原版没有隔空微光,不在湖边就自己走去最近的已知微光,远路坐晶塔);{"go":false} 只报不走
                    bool sgo = !(obj.TryGetProperty("go", out var sgv) && sgv.ValueKind == JsonValueKind.False);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        var qs = ImproveBags.QuickShimmer();
                        var nearest = ShimmerItems.NearestShimmer(p, 250);
                        string head = "{\"ok\":true,\"quick_shimmer\":{\"unlocked\":" + (qs.unlocked ? "true" : "false") + ",\"enabled\":" + (qs.enabled ? "true" : "false")
                            + "},\"in_shimmer\":" + (p.shimmerWet ? "true" : "false") + ",\"near_shimmer\":" + (ShimmerItems.NearShimmer(p, ShimmerItems.ShoreReachX, ShimmerItems.ShoreReachY) ? "true" : "false") + ",\"busy\":" + (ShimmerItems.Busy || ShimmerItems.Going ? "true" : "false")
                            + ",\"nearest_shimmer\":" + (nearest is { } ns ? "[" + ns.x + "," + ns.y + "]" : "null")
                            // 11-28 G5:身边没有时给全图已知最近那处和直线距离(go 默认会走过去)
                            + (nearest == null && ShimmerItems.KnownShimmer(p, out _) is { } ks
                                ? ",\"known_shimmer\":[" + ks.x + "," + ks.y + "],\"known_dist\":" + (int)Math.Round(Math.Sqrt(Math.Pow(ks.x - p.Center.X / 16f, 2) + Math.Pow(ks.y - p.Center.Y / 16f, 2)))
                                : "")
                            + ",\"feet\":[" + (int)(p.Center.X / 16f) + "," + (int)((p.position.Y + p.height) / 16f) + "]"
                            + ",\"last_result\":\"" + HttpServerSystem.JsonEscPublic(ShimmerItems.LastResult) + "\"";
                        if (op == "status") return (200, head + "}");
                        int type = int.TryParse(name, out int id) ? id : Terraria.ID.ItemID.Search.TryGetId(name, out id) ? id : HttpServerSystem.ResolveItemNamePublic(name);
                        if (type <= 0) return UnknownItem(name);
                        if (op == "check")
                        {
                            string pv = ShimmerItems.Preview(type, Math.Max(1, count));
                            return (200, head + ",\"item\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(type)) + "\",\"can_shimmer\":" + (pv.Length > 0 ? "true" : "false")
                                + ",\"becomes\":\"" + HttpServerSystem.JsonEscPublic(pv) + "\"}");
                        }
                        bool ok;
                        string r = sgo ? ShimmerItems.StartGo(p, type, count, slot, out ok) : ShimmerItems.Start(p, type, count, slot, out ok);
                        // 错误码只取冒号前那截(too_far_from_shimmer / no_shimmer_nearby / not_in_inventory…),说明放 detail
                        if (!ok) { int ci = r.IndexOf(':'); return Day2Http.Fail(ci > 0 ? r.Substring(0, ci) : r, 409, r); }
                        return (200, head + ",\"result\":\"" + HttpServerSystem.JsonEscPublic(r) + "\",\"note\":\"产物真进了背包才发 shimmer_done(一般 0.5~2 秒,最多 6 秒;还在地上的会写在 on_ground)。紧接着 /craft 会自己等产物收完再合\"}");
                    });
                }

                // 微光刷词条(11-26 主播):{"item":"永夜刃","want":["神话","传奇"],"max":50}
                //   mode:"recraft"(默认,拆了再合,合成随机词条) / "shimmer"(只扔进去换东西,want 写物品名或词条,count 一次扔几个);
                //   want 不给 = 这件能刷到的最好一档;"top2" = 前两档;slot 指定背包格;go:true 不在微光边先走过去。
                //   开工前查空位/配方/台子离微光多远,不行直接报原因不动手;每轮记词条,/shimmer_reroll_status 看全部轮次,结束发 shimmer_reroll_done
                if (path == "/shimmer_reroll")
                {
                    string item = Text(obj, "item") ?? Text(obj, "name") ?? "";
                    int slot = (int)(Number(obj, "slot") ?? -1);
                    int max = (int)(Number(obj, "max") ?? Number(obj, "max_tries") ?? Number(obj, "rounds") ?? 0);
                    int per = (int)(Number(obj, "count") ?? 0);
                    string mode = Text(obj, "mode") ?? "";
                    // 11-28 G5:和 /shimmer 一致,go 默认开(不在微光边先走过去,远路坐晶塔);{"go":false} 只报不走
                    bool rgo = !(obj.TryGetProperty("go", out var rgv) && rgv.ValueKind == JsonValueKind.False);
                    string want = "";
                    foreach (var key in new[] { "want", "target", "prefix", "accept" })
                        if (obj.TryGetProperty(key, out var wv))
                            want += "|" + (wv.ValueKind == JsonValueKind.Array
                                ? string.Join("|", wv.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText()))
                                : wv.ValueKind == JsonValueKind.String ? wv.GetString() : wv.GetRawText());
                    if (item.Length == 0 && slot < 0) return Day2Http.Fail("bad_params", 400, "要 item(名字或 id)或 slot;例:{\"item\":\"永夜刃\",\"want\":[\"神话\",\"传奇\"],\"max\":50}");
                    return Game(() => ShimmerReroll.Start(item, slot, want, max, mode, per, rgo, out string why, out string json)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"看 /shimmer_reroll_status 或等 shimmer_reroll_done 事件\"," + json + "}")
                        : (200, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"" + (json.Length > 0 ? "," + json : "") + "}"));
                }
                if (path == "/shimmer_reroll_status") return (200, ShimmerReroll.StatusJson());
                if (path == "/shimmer_reroll_stop") return Game(() => { ShimmerReroll.Stop(); return (200, ShimmerReroll.StatusJson()); });

                // 传到队友身边(原版队内传送;「更好的体验」开着无条件队内传送就不用虫洞药水,11-13):{"who":"名字"},不写 = 第一个队友
                if (path == "/tp_mate")
                {
                    // 11-25 克 6:{"name":"Nek"} 以前被忽略(参数名是 who),默认挑了别的队友传过去。name/player/to/mate 都当 who;
                    // 别的不认识的字段直接报错,不再静默挑人
                    string who = new[] { "who", "name", "player", "to", "mate" }.Select(k => Text(obj, k)).FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";
                    if (who.Length == 0 && obj.ValueKind == JsonValueKind.Object)
                        foreach (var prop in obj.EnumerateObject())
                            return Day2Http.Fail("bad_params", 400, $"不认识的参数「{prop.Name}」。要传给谁用 {{\"who\":\"名字\"}}(不给 who 就传到最近的队友)");
                    string tpMsg = null;
                    var sent = Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active) return Day2Http.Fail("no_player", 409);
                        string r = TeleportToMate.Go(p, who, out bool ok);
                        if (!ok) return Day2Http.Fail(r, 409, TeleportToMate.LastWhy);   // 11-28 G5:detail 写具体原因(谁死了几秒复活/不同队/没药)
                        tpMsg = r;
                        return (200, "");
                    });
                    if (tpMsg == null) return sent;
                    // 联机传送由服务器做,等它真落地再回(TeleportToMate.Tick 校验、没动补发一次),最多等约 3 秒;回包的 feet 是传完的位置
                    for (int w = 0; w < 30 && TeleportToMate.Pending; w++) System.Threading.Thread.Sleep(100);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        string v = TeleportToMate.Pending ? "pending" : TeleportToMate.Verify;
                        bool arrived = !TeleportToMate.Pending && TeleportToMate.Arrived;
                        return (200, "{\"ok\":" + (arrived || v == "pending" ? "true" : "false") + ",\"arrived\":" + (arrived ? "true" : "false") + ",\"verify\":\"" + v + "\",\"result\":\"" + HttpServerSystem.JsonEscPublic(tpMsg)
                            + (v == "failed" ? "\",\"why\":\"" + HttpServerSystem.JsonEscPublic(TeleportToMate.LastWhy) : "")   // 11-28 G5:失败原因
                            + "\",\"feet\":[" + (int)(p.Center.X / 16f) + "," + (int)((p.position.Y + p.height) / 16f) + "]}");
                    });
                }

                // 装备建议(11-14,见 Flow/GearAdvice.cs):{"class":"melee|ranged|magic|summoner"?,"stage":"wof"?}
                if (path == "/gear_advice")
                {
                    string gcls = Text(obj, "class"), gst = Text(obj, "stage");
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active) return Day2Http.Fail("no_player", 409);
                        return (200, GearAdvice.Json(p, gcls, gst));
                    });
                }

                // 背包开关习惯(11-14):{"auto_close_s":10}(0 = 不自动关)、{"respawn_open":true|false};{} 只看
                if (path == "/inventory_ui")
                {
                    int? ac = (int?)Number(obj, "auto_close_s");
                    bool? ro = obj.TryGetProperty("respawn_open", out var rov) && rov.ValueKind is JsonValueKind.True or JsonValueKind.False ? rov.GetBoolean() : null;
                    // {"open":true|false}:现在就开/关背包(给观众看一眼装备;开着照样 10 秒没人用自动关)
                    bool? iopen = obj.TryGetProperty("open", out var iov) && iov.ValueKind is JsonValueKind.True or JsonValueKind.False ? iov.GetBoolean() : null;
                    return Game(() =>
                    {
                        if (iopen.HasValue && !Main.gameMenu) Main.playerInventory = iopen.Value;
                        if (ac.HasValue) InventoryUi.AutoCloseSeconds = Math.Clamp(ac.Value, 0, 3600);
                        if (ro.HasValue) InventoryUi.RespawnOpen = ro.Value;
                        return (200, "{\"ok\":true,\"auto_close_s\":" + InventoryUi.AutoCloseSeconds + ",\"respawn_open\":" + (InventoryUi.RespawnOpen ? "true" : "false")
                            + ",\"open\":" + (Main.playerInventory ? "true" : "false") + "}");
                    });
                }

                // 挂钩爪挖穿头顶(11-14,见 Flow/HookDig.cs):{} 人这一列;{"x":列}
                if (path == "/hook_dig_status") return Game(() => (200, HookDig.StatusJson()));
                if (path == "/hook_dig_stop") return Game(() => { HookDig.Stop(); return (200, HookDig.StatusJson()); });
                if (path == "/hook_dig")
                {
                    int? hcol = (int?)Number(obj, "x");
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        int col = hcol ?? (int)(p.Center.X / 16f);
                        if (!HookDig.Survey(p, col, out int b, out int s, out string why)) return Day2Http.Fail("no_ceiling", 409, why);
                        if (!HookDig.Start(col, b, s, out why)) return Day2Http.Fail("cannot_start", 409, why);
                        return (200, HookDig.StatusJson());
                    });
                }

                // 上空岛(11-14,见 Flow/SkyClimb.cs):{"x":列,"y":行} 或 {"find":true};{"plan":true} 只算不走
                if (path == "/sky_climb_status") return Game(() => (200, SkyClimb.StatusJson()));
                if (path == "/sky_climb_stop") return Game(() => { SkyClimb.Stop(); return (200, SkyClimb.StatusJson()); });
                if (path == "/sky_climb")
                {
                    int? sx = (int?)Number(obj, "x"), sy = (int?)Number(obj, "y");
                    bool sfind = obj.TryGetProperty("find", out var sf) && sf.ValueKind == JsonValueKind.True;
                    bool splan = obj.TryGetProperty("plan", out var sp) && sp.ValueKind == JsonValueKind.True;
                    return Game(() =>
                    {
                        if (!SkyClimb.Start(sx, sy, sfind, splan, out string why, out var plan))
                            return (409, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\",\"plan\":" + SkyClimb.PlanJson(plan) + "}");
                        return (200, "{\"ok\":true,\"accepted\":" + (splan ? "false" : "true") + ",\"plan\":" + SkyClimb.PlanJson(plan)
                            + (splan ? "" : ",\"note\":\"poll /sky_climb_status,结束看 task_done(task=sky_climb)\"") + "}");
                    });
                }

                // 跟随/守护(11-14,见 Flow/Guard.cs):{"who":"名字"} 开始;{"stop":true} 或 /guard_stop 停;{} 状态。单机测试 {"npc":"Guide"}
                if (path == "/guard_stop") return Game(() => { Guard.Stop(); return (200, Guard.StatusJson()); });
                if (path == "/guard")
                {
                    bool gstop = obj.TryGetProperty("stop", out var gs) && gs.ValueKind == JsonValueKind.True;
                    string gwho = Text(obj, "who"), gnpc = Text(obj, "npc");
                    return Game(() =>
                    {
                        if (gstop) { Guard.Stop(); return (200, Guard.StatusJson()); }
                        if (string.IsNullOrWhiteSpace(gwho) && string.IsNullOrWhiteSpace(gnpc) && !obj.TryGetProperty("who", out _)) return (200, Guard.StatusJson());
                        return Guard.Start(gwho ?? "", gnpc, out string why) ? (200, Guard.StatusJson()) : Day2Http.Fail(why, 409);
                    });
                }

                // 「更好的体验」的药水袋/旗帜盒(11-13):{"op":"list"} 看;{"op":"auto","what":"potion|banner","on":true} 捡起来自动收纳;
                // {"op":"deposit","what":"potion|banner","min":30} 背包里的放进去(药水默认只放够无尽门槛的,min:0 全放);
                // {"op":"withdraw","item":"名字或id","count":N} 取出来(11-19)
                if (path == "/ig_bags")
                {
                    string op = Text(obj, "op") ?? "list";
                    string what = (Text(obj, "what") ?? "").ToLowerInvariant();
                    int min = (int)(Number(obj, "min") ?? -1);
                    bool? on = obj.TryGetProperty("on", out var onv) && onv.ValueKind is JsonValueKind.True or JsonValueKind.False ? onv.GetBoolean() : null;
                    // 11-19 克 bug 11:{"op":"withdraw","item":"水上漂药水"|id,"count":3}(count 不给 = 这种全取)
                    string witem = Text(obj, "item") ?? "";
                    int wcount = (int)(Number(obj, "count") ?? 0);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409, "人不在世界里(在菜单/死了),等复活再发");
                        if (!ImproveBags.Loaded) return Day2Http.Fail("no_improvegame", 409, "没加载「更好的体验」(ImproveGame)模组,药水袋/旗帜盒这些袋子接口用不了;东西都在背包里,直接用");
                        string note = "";
                        switch (op)
                        {
                            case "list": break;
                            // 11-23:{"op":"share"} 查无尽 buff 共享(主播:直播档 Nek 身上的蛋糕块、向日葵没共享出去)
                            case "share": return (200, ImproveBags.ShareJson(p));
                            case "withdraw":
                            case "take":
                            {
                                if (string.IsNullOrWhiteSpace(witem)) return Day2Http.Fail("bad_params", 400, "withdraw 要写 item(名字或 id)");
                                int wtype = HttpServerSystem.ResolveItemNamePublic(witem);
                                if (wtype <= 0) return UnknownItem(witem);
                                note = ImproveBags.Withdraw(p, what, wtype, wcount, out int wmoved);
                                if (wmoved <= 0) return Day2Http.Fail(note.Split(':')[0], 409, new { result = note, why = IgBagsWhy(note.Split(':')[0], what) });
                                break;
                            }
                            case "auto":
                                // 不写 what:整个自动收纳(定期开袋子的自动收纳 + 把背包里的放进去)开关;写了只切那种袋子的原版自动收纳
                                if (string.IsNullOrEmpty(what)) { ImproveBags.AutoTidy = on ?? true; ImproveBags.SetAuto(p, "", on ?? true, out _); break; }
                                if (!ImproveBags.SetAuto(p, what, on ?? true, out var why)) return Day2Http.Fail(why, 409, IgBagsWhy(why, what));
                                break;
                            case "deposit":
                                note = ImproveBags.Deposit(p, what, min < 0 ? ImproveBags.PotionRequirement() : min, out int moved);
                                if (note == "no_bag") return Day2Http.Fail("no_bag", 409, IgBagsWhy("no_bag", what));
                                break;
                            default: return Day2Http.Fail("bad_op", 400, op);
                        }
                        string js = ImproveBags.ListJson(p);
                        if (note.Length > 0) js = js.TrimEnd('}') + ",\"result\":\"" + HttpServerSystem.JsonEscPublic(note) + "\"}";
                        return (200, js);
                    });
                }

                // 背包快满了:回城 → 背包存进家里的箱子 → 宠物里的东西取出来也存进去。{"keep":"...","radius":40}
                if (path == "/home_stash")
                {
                    // 【keep 数组/字符串都认】(11-18 联机第四天 bug:keep 传 ["石平台","木平台"] 直接 400,只能传逗号字符串)。
                    // 数组里的字符串、数字(id)都收;字符串按逗号/顿号/分号拆。拼成逗号串交给 Stash.SplitKeep
                    string keep = string.Join(",", SellKeep(obj));
                    int radius = (int)(Number(obj, "radius") ?? 40);
                    bool all = obj.TryGetProperty("all", out var allv) && allv.ValueKind == JsonValueKind.True;
                    // 【only / items:只存点名的】(11-19 联机第五天 鱼 bug 3:快捷栏里的近战武器存不回家)。快捷栏里点名的也存,宠物里的不动
                    var onlyNames = NameList(obj, "only");
                    onlyNames.AddRange(NameList(obj, "items"));
                    string only = string.Join(",", onlyNames);
                    // 【11-28 克7:重生点不在家时不用魔镜】mirror:"auto"(默认:重生点在家才用魔镜,不在家就寻路回家)/ "on"|true(一律魔镜)/ "off"|false(一律寻路);
                    // home:[x,y] 或 home_x/home_y 直接指定家(不给按 兴趣点「家」→ 城镇 NPC 最多的一片 → 世界出生点),见 HomeStash
                    string hsMirror = Text(obj, "mirror").Trim().ToLowerInvariant();
                    hsMirror = hsMirror is "on" or "true" or "1" or "yes" ? "on" : hsMirror is "off" or "false" or "0" or "no" ? "off" : "auto";
                    int hsX = (int)(Number(obj, "home_x") ?? -1), hsY = (int)(Number(obj, "home_y") ?? -1);
                    if (obj.TryGetProperty("home", out var hsHome) && hsHome.ValueKind == JsonValueKind.Array && hsHome.GetArrayLength() >= 2
                        && HttpParams.TryInt(hsHome[0], out long hsAx) && HttpParams.TryInt(hsHome[1], out long hsAy)) { hsX = (int)hsAx; hsY = (int)hsAy; }
                    // 11-28:{"sell":false} 存箱前不先卖(以前 /home_stash 不认这个参数,一律先卖)
                    bool hsSell = !(obj.TryGetProperty("sell", out var hsSellV) && hsSellV.ValueKind == JsonValueKind.False);
                    bool hsForce = obj.TryGetProperty("force", out var hsForceV) && hsForceV.ValueKind == JsonValueKind.True;   // 12-05:boss 在场也要存
                    return Game(() => HomeStash.Start(keep, radius, out string why, all, only, hsMirror, hsX, hsY, hsSell, hsForce)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /home_stash_status\",\"status\":" + HomeStash.StatusJson() + "}")
                        : Day2Http.Fail(why, 409));
                }
                if (path == "/home_stash_status") return (200, HomeStash.StatusJson());
                if (path == "/home_stash_stop") return Game(() => { HomeStash.Stop(); return (200, HomeStash.StatusJson()); });

                // 重铸到目标前缀:{"item":"凤凰爆破枪"} 或 {"slot":8};"target":"虚幻" 或 "守护|险恶"(不给 = 这件能刷到的最好一档);
                // "budget_gold":25 或 "budget":铜币;"max_tries":30;"quote":true 只看能刷哪些、多少钱,不走不刷
                if (path == "/reforge")
                {
                    string item = Text(obj, "item");
                    int slot = (int)(Number(obj, "slot") ?? -1);
                    string target = Text(obj, "target");
                    long budget = Number(obj, "budget") ?? (Number(obj, "budget_gold") ?? 0) * 10000;
                    int maxTries = (int)(Number(obj, "max_tries") ?? 0);
                    bool quote = obj.TryGetProperty("quote", out var qv) && qv.ValueKind == JsonValueKind.True;
                    if (item.Length == 0 && slot < 0) return Day2Http.Fail("bad_params", 400, "要 item 或 slot");
                    // accept:"致命|恶魔" 或 ["致命","恶魔"]:次一档也接受,刷到就停(11-20);target 也认 "top2"/"前两档"
                    string accept = obj.TryGetProperty("accept", out var accv) && accv.ValueKind == JsonValueKind.Array
                        ? string.Join("|", accv.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText()))
                        : Text(obj, "accept");
                    return Game(() => ReforgeJob.Start(item, slot, target, budget, maxTries, quote, out string why, out string json, accept)
                        ? (200, "{\"ok\":true," + (quote ? "\"quote\":true," : "\"accepted\":true,\"note\":\"poll /reforge_status\",") + json + "}")
                        : (200, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"" + (json.Length > 0 ? "," + json : "") + "}"));
                }
                // 晶塔:列出全部(能不能用、为什么) / 坐过去 / 放一座 / 哪些 NPC 心情够好会卖晶塔。见 Actions/Pylons.cs
                if (path == "/pylons") return Game(() => (200, Pylons.ListJson()));
                if (path == "/pylon_go")
                {
                    string to = Text(obj, "to");
                    int gx = (int)(Number(obj, "gx") ?? 0), gy = (int)(Number(obj, "gy") ?? 0);
                    return Game(() => PylonTravel.Start(to, gx, gy, out string why)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /pylon_go_status\",\"status\":" + PylonTravel.StatusJson() + "}")
                        // 已经在那座塔旁边:不是失败(11-20 鱼:寻路自动坐塔刚把人传过去,回 error 像误报)
                        : why.StartsWith("already_there:")
                        ? (200, "{\"ok\":true,\"already_there\":true,\"detail\":\"" + HttpServerSystem.JsonEscPublic(why.Substring("already_there:".Length)) + "\"}")
                        : (200, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}"));
                }
                if (path == "/pylon_go_status") return (200, PylonTravel.StatusJson());
                if (path == "/pylon_go_stop") return Game(() => { PylonTravel.Stop(); return (200, PylonTravel.StatusJson()); });
                if (path == "/pylon_place")
                {
                    string item = Text(obj, "item");
                    // x,y:精确放在这一格(晶塔底边中间那格,也就是脚下那行的中间);模板中间的塔位就用这个。不给就找附近能放的地方
                    int px = (int)(Number(obj, "x") ?? 0), py = (int)(Number(obj, "y") ?? 0);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        var type = Pylons.ParseType(item);
                        if (type == null) return Day2Http.Fail("not_a_pylon", 400, item);
                        string name = Pylons.Name(type.Value);
                        if (Pylons.Existing(type.Value) is { } have)
                            return (200, $"{{\"ok\":false,\"error\":\"pylon_exists\",\"note\":\"{name}每个世界只能有一座\",\"at\":[{have.PositionInTiles.X},{have.PositionInTiles.Y}]}}");
                        // 放之前看看这里:环境对不对、附近有家的 NPC 够不够(不够也能放,只是传不过来)
                        var at = px > 0 && py > 0 ? new Terraria.DataStructures.Point16(px, py) : new Terraria.DataStructures.Point16((int)(p.Center.X / 16), (int)(p.Center.Y / 16));
                        bool biomeOk = Pylons.BiomeOk(type.Value, at, out string biomeWhy);
                        bool npcOk = Terraria.GameContent.TeleportPylonsSystem.DoesPositionHaveEnoughNPCs(type.Value == Terraria.GameContent.TeleportPylonType.Victory ? 0 : 2, at);
                        string here = $"\"here\":{{\"biome_ok\":{(biomeOk ? "true" : "false")},\"biome_why\":\"{HttpServerSystem.JsonEscPublic(biomeWhy)}\",\"npcs_ok\":{(npcOk ? "true" : "false")}}}";
                        string itemName = Lang.GetItemNameValue(Pylons.ItemOf(type.Value));
                        if (px > 0 && py > 0)
                            return PlaceAnywhere.Start(itemName, px, py, out string pwhy)
                                ? (200, $"{{\"ok\":true,\"accepted\":true,\"at\":[{px},{py}],{here},\"note\":\"poll /place_status\"}}")
                                : (200, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(pwhy) + "\"," + here + "}");
                        return StationPlace.Start(itemName, true, 0, out string why, out string json)
                            ? (200, "{\"ok\":true,\"accepted\":true," + json + "," + here + ",\"note\":\"poll /place_station_status\"}")
                            : (200, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"," + here + ",\"probe\":" + Pylons.Probe(p, Pylons.ItemOf(type.Value)) + "}");
                    });
                }
                // NPC 换房子:{} 列出全部;{"npc":"服装商","x":房间里一格,"y":..,"bring_home":true} 分房;{"npc":..,"evict":true} 请出去
                if (path == "/npc_homes") return Game(() => Main.gameMenu ? Day2Http.Fail("no_player", 409) : (200, NpcHousing.ListJson()));
                if (path == "/npc_home")
                {
                    string npc = Text(obj, "npc");
                    int hx = (int)(Number(obj, "x") ?? 0), hy = (int)(Number(obj, "y") ?? 0);
                    bool bring = obj.TryGetProperty("bring_home", out var bh) && bh.ValueKind == JsonValueKind.True;
                    bool evict = obj.TryGetProperty("evict", out var ev) && ev.ValueKind == JsonValueKind.True;
                    return Game(() => Main.gameMenu ? Day2Http.Fail("no_player", 409) : NpcHousing.Assign(npc, hx, hy, bring, evict));
                }
                // 导出一块区域的每一格(方块、样式帧、斜坡、墙、液体),存模板用;protect_area 把一块区域标成"盖好的",寻路不挖
                if (path is "/tile_dump" or "/protect_area")
                {
                    int x0 = (int)(Number(obj, "x0") ?? -1), y0 = (int)(Number(obj, "y0") ?? -1), x1 = (int)(Number(obj, "x1") ?? -1), y1 = (int)(Number(obj, "y1") ?? -1);
                    if (x0 < 0 || y0 < 0 || x1 < x0 || y1 < y0 || (x1 - x0 + 1) * (y1 - y0 + 1) > 4000) return Day2Http.Fail("bad_params", 400, "x0,y0,x1,y1,最多 4000 格");
                    if (path == "/protect_area") return Game(() => { Blueprints.Mark(x0, y0, x1, y1); DiagLog.Write($"[template] 保护区 ({x0},{y0})-({x1},{y1})"); return (200, "{\"ok\":true}"); });
                    return Game(() =>
                    {
                        var sb = new System.Text.StringBuilder("{\"ok\":true,\"origin\":[" + x0 + "," + y0 + "],\"size\":[" + (x1 - x0 + 1) + "," + (y1 - y0 + 1) + "],\"tiles\":[");
                        bool first = true;
                        for (int y = y0; y <= y1; y++)
                            for (int x = x0; x <= x1; x++)
                            {
                                var t = Main.tile[x, y];
                                if (!t.HasTile && t.WallType == 0 && t.LiquidAmount == 0) continue;
                                if (!first) sb.Append(',');
                                first = false;
                                sb.Append("{\"x\":").Append(x - x0).Append(",\"y\":").Append(y - y0);
                                if (t.HasTile)
                                    sb.Append(",\"tile\":").Append(t.TileType).Append(",\"name\":\"").Append(Terraria.ID.TileID.Search.TryGetName(t.TileType, out string tn) ? tn : t.TileType.ToString()).Append('"')
                                      .Append(",\"fx\":").Append(t.TileFrameX).Append(",\"fy\":").Append(t.TileFrameY)
                                      .Append(",\"slope\":").Append((int)t.Slope).Append(",\"half\":").Append(t.IsHalfBlock ? "true" : "false");
                                // 漆(11-26):几号漆,和设计稿 key 里 @ 后面那个数、/palette kind=paint 的 id 是同一个;没漆不写
                                if (t.HasTile && t.TileColor > 0) sb.Append(",\"paint\":").Append(t.TileColor);
                                if (t.WallType > 0) sb.Append(",\"wall\":").Append(t.WallType).Append(",\"wall_name\":\"").Append(Terraria.ID.WallID.Search.TryGetName(t.WallType, out string wn) ? wn : t.WallType.ToString()).Append('"');
                                if (t.WallType > 0 && t.WallColor > 0) sb.Append(",\"wall_paint\":").Append(t.WallColor);
                                if (t.LiquidAmount > 0) sb.Append(",\"liquid\":").Append(t.LiquidAmount).Append(",\"liquid_type\":").Append(t.LiquidType);
                                sb.Append('}');
                            }
                        return (200, sb.Append("]}").ToString());
                    });
                }
                // 选点:{"x":..,"y":..} 这一格能放哪些晶塔、哪些还没用、各环境方块数和门槛;不给就看人脚下。还给地牢同侧海边的范围
                if (path == "/pylon_site")
                {
                    int sx = (int)(Number(obj, "x") ?? 0), sy = (int)(Number(obj, "y") ?? 0);
                    return Game(() => { var p = Main.LocalPlayer; if (Main.gameMenu || p == null) return Day2Http.Fail("no_player", 409); var at = sx > 0 && sy > 0 ? new Terraria.DataStructures.Point16(sx, sy) : new Terraria.DataStructures.Point16((int)(p.Center.X / 16), (int)(p.Center.Y / 16)); return (200, Pylons.SiteJson(at)); });
                }
                if (path == "/pylon_shops") return Game(() => Main.gameMenu || Main.LocalPlayer == null ? Day2Http.Fail("no_player", 409) : (200, PylonBuy.ShopsJson()));
                // 买晶塔:{"type":"森林"}。自己挑心情够好、住在这种环境的 NPC,走过去开店买一座
                if (path == "/pylon_buy")
                {
                    string type = Text(obj, "type");
                    return Game(() => PylonBuy.Start(type, out string why)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /pylon_buy_status\",\"status\":" + PylonBuy.StatusJson() + "}")
                        : (200, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}"));
                }
                if (path == "/sell")
                {
                    // 卖东西(11-08)。items 点名卖(可留 N 个),min_price 扫货(单价够的杂物),npc 指定卖给谁,preview 只算不走
                    var wants = SellWants(obj);
                    var keepNames = SellKeep(obj);
                    long minPrice = -1;
                    if (obj.TryGetProperty("min_price", out var mp))
                        minPrice = mp.ValueKind == JsonValueKind.Number ? mp.GetInt64() : SellJob.ParseCoins(mp.GetString());
                    string npc = obj.TryGetProperty("npc", out var nv) && nv.ValueKind == JsonValueKind.String ? nv.GetString() : "";
                    bool preview = obj.TryGetProperty("preview", out var pv) && pv.ValueKind == JsonValueKind.True;
                    // policy:true 按出售策略卖(更好的体验魔杖/宠物/矿车/不能飞的坐骑/时装/淘汰工具护甲,11-15)
                    bool policy = obj.TryGetProperty("policy", out var pol) && pol.ValueKind == JsonValueKind.True;
                    return Game(() =>
                    {
                        var keep = SellJob.KeepTypes(keepNames);
                        if (preview) return (200, SellJob.PreviewJson(wants, minPrice, keep, npc, policy));
                        return SellJob.Start(wants, minPrice, keep, npc, out string why, policy)
                            ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /sell_status\",\"status\":" + SellJob.StatusJson() + "}")
                            : (200, "{\"ok\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}");
                    });
                }
                if (path == "/sell_status") return Game(() => (200, SellJob.StatusJson()));
                if (path == "/sell_stop") return Game(() => { SellJob.Stop(); return (200, SellJob.StatusJson()); });

                if (path == "/pylon_buy_status") return (200, PylonBuy.StatusJson());
                if (path == "/pylon_buy_stop") return Game(() => { PylonBuy.Stop(); return (200, PylonBuy.StatusJson()); });

                if (path == "/reforge_status") return (200, ReforgeJob.StatusJson());
                if (path == "/reforge_stop") return Game(() => { ReforgeJob.Stop(); return (200, ReforgeJob.StatusJson()); });

                // 切出去也继续跑:{"on":true/false} 临时开关(不存盘,存盘的在模组设置里),{} 只看状态。
                // 不走 Game():关掉以后失焦会暂停,主线程那边就排不上了
                if (path == "/background_run")
                {
                    if (obj.TryGetProperty("on", out var bv))
                    {
                        if (bv.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("on must be boolean");
                        BackgroundRun.Enabled = bv.GetBoolean();
                        DiagLog.Write($"[background] /background_run on={BackgroundRun.Enabled}");
                    }
                    return (200, BackgroundRun.StatusJson());
                }

                // 测试用:记下一颗弹幕每帧的轨迹(量重力弹道)。{"ticks":N} 布置,不带就取结果。见 Debug/ShotTrace.cs
                if (path == "/debug_shot_trace")
                {
                    long? ticks = Number(obj, "ticks");
                    return Game(() =>
                    {
                        if (ticks.HasValue) { ShotTrace.Arm((int)Math.Clamp(ticks.Value, 1, 600)); return Day2Http.Ok(new { ok = true, armed = true }); }
                        return (200, ShotTrace.Json());
                    });
                }

                // 测试用,等于作弊:调时间。{"to":"night"|"day"|"dusk"|"dawn"}。NPC 只在夜里、人离得远时搬进新房子,测住房用
                // 调试:追踪地上某种物品的出现/消失(见 Debug/ItemTrace.cs)。{"type":3817} 开,{"type":0} 关
                if (path == "/debug_item_trace")
                {
                    int itype = (int)(Number(obj, "type") ?? 0);
                    return Game(() => { ItemTrace.Set(itype); return Day2Http.Ok(new { ok = true, type = itype }); });
                }
                if (path == "/debug_time")
                {
                    string to = Text(obj, "to");
                    return Game(() =>
                    {
                        // 联机:发给服务器改(DebugTime),服务器广播后这边跟着变
                        if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
                        {
                            if (!DebugTime.Apply(to) ) return Day2Http.Fail("bad_params", 400, "night/midnight/dawn/day/noon/dusk/eclipse/eclipse_off");
                            DebugTime.Send(to);
                            DiagLog.Write($"[debug] 请服务器把时间调到 {to}");
                            return Day2Http.Ok(new { ok = true, sent_to_server = true, to });
                        }
                        if (!DebugTime.Apply(to)) return Day2Http.Fail("bad_params", 400, "night/midnight/dawn/day/noon/dusk/eclipse/eclipse_off");
                        DiagLog.Write($"[debug] 时间调到 {to}");
                        return Day2Http.Ok(new { ok = true, day = Main.dayTime, time = Main.time });
                    });
                }

                // 测试用:当场死一次,测死后自动续
                // 只读:某类怪(type,0=全部敌怪)现在在哪、几血、ai 状态。测试时盯宝箱怪这种跑出 enemies 列表的
                if (path == "/debug_npc")
                {
                    int want = (int)(Number(obj, "type") ?? 0);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        var list = new System.Collections.Generic.List<object>();
                        for (int i = 0; i < Main.maxNPCs; i++)
                        {
                            var n = Main.npc[i];
                            // 指定 type 时小动物(松露虫这类 friendly)也列
                            if (n == null || !n.active || n.townNPC || want <= 0 && n.friendly) continue;
                            if (want > 0 ? n.type != want : n.damage <= 0) continue;
                            list.Add(new { who = i, type = n.type, name = n.FullName, friendly = n.friendly, catch_item = n.catchItem, tile = new[] { (int)(n.Center.X / 16f), (int)(n.Center.Y / 16f) },
                                dist = p != null ? (int)(Microsoft.Xna.Framework.Vector2.Distance(p.Center, n.Center) / 16f) : -1,
                                life = n.life, life_max = n.lifeMax, ai0 = n.ai[0], ai1 = n.ai[1], awake_mimic = Combat.AwakeMimic(n),
                                seen = p != null && Combat.CanSeeTarget(p, n) });
                        }
                        return Day2Http.Ok(new { ok = true, count = list.Count, npcs = list });
                    });
                }

                // 测试用:设风速 {"speed":0}(11-14 测二段跳/飞毯时强风把人吹偏)。只在单机;不给 speed 只查
                if (path == "/debug_wind")
                {
                    double? speed = Number(obj, "speed");
                    // {"sandstorm":true|false}:开/停沙尘暴(原版只在沙尘暴里、身后没背景墙时给强风 buff,IL 核对 Player.Update)
                    bool? storm = obj.TryGetProperty("sandstorm", out var sv) && sv.ValueKind is JsonValueKind.True or JsonValueKind.False ? sv.GetBoolean() : null;
                    return Game(() =>
                    {
                        if (storm.HasValue)
                        {
                            if (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer) return Day2Http.Fail("singleplayer_only", 409);
                            var t = typeof(Terraria.GameContent.Events.Sandstorm);
                            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                            if (storm.Value) t.GetMethod("StartSandstorm", F)?.Invoke(null, null);
                            else t.GetMethod("StopSandstorm", F)?.Invoke(null, null);
                        }
                        if (speed != null)
                        {
                            if (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer) return Day2Http.Fail("singleplayer_only", 409);
                            Main.windSpeedCurrent = Main.windSpeedTarget = (float)speed.Value;
                            Main.windCounter = 99999;   // 别马上被原版改回去
                        }
                        var lp = Main.LocalPlayer;
                        return Day2Http.Ok(new { ok = true, wind = Main.windSpeedCurrent, target = Main.windSpeedTarget,
                            sandstorm = Terraria.GameContent.Events.Sandstorm.Happening,
                            wind_pushed = lp != null && lp.HasBuff(Terraria.ID.BuffID.WindPushed),
                            nav_wind = lp != null ? Nav.Game.NavSnapshot.WindOf(lp) : 0f });
                    });
                }

                // 测试用:改一格的形状 {"x","y","half":true|false,"slope":0..4}(11-09 测"中线脚下是半砖")。只在单机、测试存档用
                if (path == "/debug_tile")
                {
                    int? tx = (int?)Number(obj, "x"), ty = (int?)Number(obj, "y");
                    if (tx == null || ty == null) return Day2Http.Fail("bad_params", 400, "x、y 要给");
                    bool? half = obj.TryGetProperty("half", out var hv) && (hv.ValueKind == JsonValueKind.True || hv.ValueKind == JsonValueKind.False) ? hv.GetBoolean() : null;
                    int? slope = (int?)Number(obj, "slope");
                    // 测试用(11-11 走位避伤人块):"type":48 把这一格直接换成那种方块(空格也放),比如尖刺 48、狱石 58、陨石 37
                    int? setType = (int?)Number(obj, "type");
                    return Game(() =>
                    {
                        if (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer) return Day2Http.Fail("singleplayer_only", 409);
                        if (!Predicates.InBounds(tx.Value, ty.Value)) return Day2Http.Fail("out_of_world", 400);
                        var t = Main.tile[tx.Value, ty.Value];
                        // "clear":true 把这一格清空(11-14 测二段跳时拆平台)
                        if (obj.TryGetProperty("clear", out var cv) && cv.ValueKind == JsonValueKind.True)
                        {
                            t.HasTile = false;
                            Terraria.WorldGen.SquareTileFrame(tx.Value, ty.Value);
                            return Day2Http.Ok(new { ok = true, x = tx.Value, y = ty.Value, cleared = true });
                        }
                        if (setType is int st && st > 0 && st < Terraria.ID.TileID.Count)
                        {
                            t.HasTile = true; t.TileType = (ushort)st; t.IsActuated = false;
                            Terraria.WorldGen.SquareTileFrame(tx.Value, ty.Value);
                        }
                        if (!t.HasTile) return Day2Http.Fail("no_tile", 409);
                        if (half.HasValue) { t.IsHalfBlock = half.Value; if (half.Value) t.Slope = Terraria.ID.SlopeType.Solid; }
                        if (slope.HasValue) { t.Slope = (Terraria.ID.SlopeType)Math.Clamp(slope.Value, 0, 4); if (slope.Value > 0) t.IsHalfBlock = false; }
                        Terraria.WorldGen.SquareTileFrame(tx.Value, ty.Value);
                        return Day2Http.Ok(new { ok = true, x = tx.Value, y = ty.Value, type = (int)t.TileType, half = t.IsHalfBlock, slope = (int)t.Slope });
                    });
                }
                // 测试用:从背包里删掉某种物品 {"item":"4919","count":1}(count 不给 = 全删)。只在测试存档用
                if (path == "/debug_take")
                {
                    string tname = Text(obj, "item");
                    int tid = int.TryParse(tname, out int tn) ? tn : Math.Max(0, HttpServerSystem.ResolveItemNamePublic(tname));
                    int tcount = (int)(Number(obj, "count") ?? int.MaxValue);
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active) return Day2Http.Fail("no_player", 409);
                        int left = tcount, taken = 0;
                        for (int i = 0; i < 58 && left > 0; i++)
                        {
                            var it = p.inventory[i];
                            if (it == null || it.IsAir || it.type != tid) continue;
                            int n = Math.Min(left, it.stack);
                            it.stack -= n; left -= n; taken += n;
                            if (it.stack <= 0) it.TurnToAir();
                        }
                        return Day2Http.Ok(new { ok = true, item = tid, taken });
                    });
                }

                // 注意:杀的是【自己的角色】,不是怪
                if (path == "/debug_kill")
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        p.KillMe(Terraria.DataStructures.PlayerDeathReason.ByOther(0), 9999, 0);
                        return Day2Http.Ok(new { ok = true, dead = p.dead });
                    });

                // 测试用:把自己的血设成 hp(测残血回城找护士,11-18)
                if (path == "/debug_hp")
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        p.statLife = Math.Clamp((int)(Number(obj, "hp") ?? 1), 1, p.statLifeMax2);
                        if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) NetMessage.SendData(Terraria.ID.MessageID.PlayerLifeMana, -1, -1, null, p.whoAmI);
                        return Day2Http.Ok(new { ok = true, hp = p.statLife });
                    });

                if (path == "/combat_log")
                {
                    long since = Number(obj, "since") ?? 0;
                    int limit = (int)Math.Clamp(Number(obj, "limit") ?? 50, 1, 500);
                    return Game(() => (200, CombatLog.Json(since, limit)));
                }
                return Day2Http.Fail("not_found", 404);
            }
            // 11-19 克 bug 12:bad_json 带上坏在哪(见 HttpParams.BadJson)
            catch (JsonException e) { return HttpParams.BadJson(e, payload); }
            catch (ArgumentException e) { return Day2Http.Fail("bad_params", 400, e.Message); }
        }
    }
}
