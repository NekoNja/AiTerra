using System;
using System.Linq;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
    // 刷怪场 / 战斗平台(Build/Arena.cs)和场地框(Jev/Fight/Dodge.cs SetSite)。见 docs/ARENA.md
    //   /arena_build   {"kind":"arena"|"bigarena"|"farm", "x"?, "y"?(中心), "full"?:false, "seconds"?:3600}  建/接着建
    //   /arena_build 不给坐标:队友正在建的 → 有进度的没建完的(近的先)→ 进度 0% 的旧蓝图最后(11-19);"replace_stale":true 新场地只被 0% 旧蓝图挡着时顶掉它们
    //   /arena_build 的 "ground":"feet"(11-22):不给 y 时默认按地形自动选底边(status.ground_pick 写理由),feet = 照旧脚下那一行;
    //   "walk_clear":false 关掉开工前的"走过去清地形"(status.walk_clear 看进度)
    //   /arena_build 的 "keep_furniture":true/false(12-02):床一律不挖;不给 = 家附近的箱子桌椅门也不挖,true 全留,false 照旧清;回包/预览 kept 列出保留了几件
    //   /arena_build_status, /arena_build_stop
    //   /arena_list    所有场地、每层进度、哪个框开着;每座带 stale(进度 0% 没人建的旧蓝图)、building_by,顶层 stale_sites/stale_note(11-19)
    //   /arena_go      {"name"?}  去中层站位并开 40×30 回中心框(不给 name = 按建好/层数/地表/距离打分选一座,回包 picked_why + others,12-01)。11-18 起框/站位只按已经铺好的层算
    //   /arena_build 的 "layers":2~10 新开工时定高度;接着建时也生效(最上层不动、往下数这么多层定底边)
    //   /arena_leave   关场地框
    //   /arena_remove  {"name"}   只删蓝图(兴趣点跟着没了),不拆东西
    //   /plantera_lure {"site"?, "bulb"?:[x,y] 或 "arena", "recall"?:bool, "seconds"?:600}(出生点在场地旁边就默认敲完回城)  去敲场地外最近的世纪之花球茎("arena" = 场地里那颗),召出来再回场地站位(开场地框)
    //   /plantera_lure_status, /plantera_lure_stop
    internal static class ArenaHttp
    {
        public static bool Handles(string path) =>
            path is "/arena_build" or "/arena_build_status" or "/arena_build_stop" or "/arena_list"
                or "/arena_go" or "/arena_go_status" or "/arena_leave" or "/arena_remove"
                or "/gem_farm" or "/gem_farm_status" or "/gem_farm_stop"
                or "/plantera_lure" or "/plantera_lure_status" or "/plantera_lure_stop";

        static (int Status, string Body) Game(Func<(int Status, string Body)> work) =>
            HttpServerSystem.OnMain(work, out var result, timeoutMs: 2500) ? result : Day2Http.Fail("game_busy", 503);

        // 12-01 克 bug K19:以前只认 JSON 整数,"15" 字符串当没给、15.5 GetInt32 直接抛异常。改用 HttpParams.TryInt(数字、数字字符串、整数值浮点)
        static int? Int(JsonElement o, string k) =>
            o.TryGetProperty(k, out var v) && HttpParams.TryInt(v, out long n) && n >= int.MinValue && n <= int.MaxValue ? (int)n : null;

        static string Str(JsonElement o, string k) =>
            o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

        // 【/arena_go 不给名字选哪座】(12-01 清单 16)。以前只按离人远近,选到地下只铺了一层的「大战斗平台1」,要写 {"name":"战斗平台1"}。
        // 现在打分(越小越好):离人格数 + 没建完 200 + 地下(站位在地表线 8 行以下)600 + 每少铺一层 120(一层都没铺 +2000)
        // + 刷怪场 300 / 撒旦军队平台 400(那是守塔用的)。宝石农场、正在建的那座不选。
        // pickWhy 写选中的理由,others 是其余场地的 JSON(名字、种类、铺好几层、地表/地下、距离、分数)
        static Blueprint PickDefault(Player p, out string pickWhy, out string others)
        {
            pickWhy = ""; others = "";
            int px = Predicates.PillarCol(p), py = ActExecutor.OriginCy(p);
            var scored = new System.Collections.Generic.List<(Blueprint b, int score, int built, bool surface, int dist, string why)>();
            foreach (var b in Arena.Sites())
            {
                if (Arena.Gem(b)) continue;
                int built = Arena.BuiltLayerRows(b).Length;
                int line = SummonSite.LineRow(b.StandX, out _);
                if (line < 0) line = (int)Main.worldSurface;
                bool surface = b.StandY <= line + 8;
                int dist = Math.Abs(b.StandX - px) + Math.Abs(b.StandY - py);
                var bits = new System.Collections.Generic.List<string>();
                int score = dist;
                if (!b.Finished) { score += 200; bits.Add("没建完"); }
                if (!surface) { score += 600; bits.Add("在地下"); } else bits.Add("在地表");
                if (built == 0) { score += 2000; bits.Add("一层都没铺好"); }
                else { score += Math.Max(0, 6 - built) * 120; bits.Add($"铺好 {built}/{b.Size} 层"); }
                if (b.Kind == Blueprints.MobFarm) { score += 300; bits.Add("是刷怪场"); }
                if (b.Kind == Blueprints.Dd2Arena) { score += 400; bits.Add("是撒旦军队平台"); }
                bool building = Arena.IsRunning && ReferenceEquals(Arena.Current, b);
                if (building) { score += 100000; bits.Add("正在建"); }
                bits.Add($"离人 {dist} 格");
                scored.Add((b, score, built, surface, dist, string.Join("、", bits)));
            }
            if (scored.Count == 0) return null;
            scored.Sort((a, c) => a.score.CompareTo(c.score));
            var best = scored[0];
            if (best.score >= 100000) return null;   // 只剩正在建的那座
            pickWhy = $"没给 name,按「建好的、层多的、在地表的、离人近的」打分选了 {Arena.Name(best.b)}({best.why},分 {best.score},越小越好);"
                + (scored.Count > 1 ? "要去别的写 {\"name\":\"...\"},其余见 others" : "只有这一座");
            others = string.Join(",", scored.Skip(1).Select(s => "{\"name\":\"" + Esc(Arena.Name(s.b)) + "\",\"kind\":\"" + Arena.KindKey(s.b) + "\",\"layers_built\":" + s.built
                + ",\"layers_planned\":" + s.b.Size + ",\"finished\":" + (s.b.Finished ? "true" : "false") + ",\"surface\":" + (s.surface ? "true" : "false")
                + ",\"dist\":" + s.dist + ",\"score\":" + s.score + ",\"why\":\"" + Esc(s.why) + "\"}"));
            return best.b;
        }

        public static (int Status, string Body) Dispatch(string path, string payload)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
                var o = doc.RootElement;
                if (o.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_request");

                if (path == "/arena_build")
                {
                    string k = Str(o, "kind") ?? "";
                    string kind = k is "arena" or "战斗平台" ? Blueprints.Arena : k is "bigarena" or "big" or "大战斗平台" ? Blueprints.BigArena
                        : k is "dd2arena" or "dd2" or "撒旦军队平台" or "撒旦平台" or "守塔平台" ? Blueprints.Dd2Arena
                        : k is "farm" or "mobfarm" or "刷怪场" ? Blueprints.MobFarm
                        : k is "gemfarm" or "gem" or "宝石农场" ? Blueprints.GemFarm : "";
                    int? x = Int(o, "x"), y = Int(o, "y");
                    if (x.HasValue != y.HasValue) return Day2Http.Fail("bad_params", 400, "x 和 y 要么都给(场地中心),要么都不给(人脚下当底边中点 / 接着建没建完的)");
                    // 默认整片清空(11-07 主播:场地里除了层平台和中线绳什么都不要);"full":false 只清每层平台上面 3 行
                    bool full = !(o.TryGetProperty("full", out var fv) && fv.ValueKind == JsonValueKind.False);
                    int seconds = Int(o, "seconds") ?? 3600;
                    int? layersIn = Int(o, "layers");   // 这一座几层(11-15 蜂后场地 4 层),不给按种类默认
                    // 封底、两侧围墙(11-18 主播,可选):不给 = 自动(地下开、地表关),见 Arena.SealOn/WallsOn
                    bool? sealIn = o.TryGetProperty("seal", out var sv0) && sv0.ValueKind is JsonValueKind.True or JsonValueKind.False ? sv0.GetBoolean() : null;
                    bool? wallsIn = o.TryGetProperty("walls", out var wv0) && wv0.ValueKind is JsonValueKind.True or JsonValueKind.False ? wv0.GetBoolean() : null;
                    // 层间距(11-18 主播:"困难模式的平台默认间隔都是 20 格,困难模式前默认 10 格"):10 = 战斗平台,20 = 大战斗平台
                    int? gapIn = Int(o, "gap");
                    // 12-01 克 bug K19:主播要 15 回 400,说明被转义截掉看不到。错误码改 bad_gap、顶层带 allowed,给了认不出的值(15.5、"abc")也报这个
                    bool gapGiven = o.TryGetProperty("gap", out var gapRaw) && gapRaw.ValueKind != JsonValueKind.Null;
                    if (gapGiven && (!gapIn.HasValue || gapIn != 10 && gapIn != 20))
                        return (400, "{\"ok\":false,\"accepted\":false,\"error\":\"bad_gap\",\"reason\":\"bad_gap\",\"allowed\":[10,20],\"got\":\"" + Esc(gapRaw.ToString())
                            + "\",\"detail\":\"" + Esc("层距 gap 只能是 10(战斗平台,困难模式前默认)或 20(大战斗平台,困难模式默认);别的间距没有对应的场地种类") + "\"}");
                    if (gapIn.HasValue && (kind == Blueprints.Arena || kind == Blueprints.BigArena || kind.Length == 0)) kind = gapIn == 20 ? Blueprints.BigArena : Blueprints.Arena;
                    // 施工手长加几格(0~2,默认 2 = 比原版高 2 格),只在建场地时生效
                    int armCap = Int(o, "arm") ?? -1;
                    // 联机两个人分着建同一座(11-12):"part":"left"/"right"(左/右),只做每层中线那一边;中线绳归左半放。
                    // 队友先开工、蓝图已同步过来时,不给 kind 和坐标就是加入它那一座
                    string ps = (Str(o, "part") ?? "").Trim().ToLowerInvariant();
                    int part = ps is "left" or "l" or "左" or "左半" or "左边" ? -1 : ps is "right" or "r" or "右" or "右半" or "右边" ? 1 : 0;
                    // "help":帮队友建它那半边(自己那半做完以后),从下往上做,和队友隔一层。"help_left"/"help_right" 指定帮哪半
                    bool help = ps is "help" or "帮忙" or "help_left" or "help_right";
                    if (ps == "help_left") part = -1; else if (ps == "help_right") part = 1;
                    if (ps.Length > 0 && part == 0 && !help && ps is not ("all" or "both" or "全部" or "整座"))
                        return Day2Http.Fail("bad_params", 400, "part 只能是 left(左半)、right(右半)、all(整座) 或 help(帮队友建它那半)");
                    // "replace_stale":true(11-19 克 bug 19):新场地只被进度 0% 的旧蓝图挡着时顶掉那几条记录再开工(见 Arena.Start)
                    bool replaceStale = o.TryGetProperty("replace_stale", out var rsv) && rsv.ValueKind == JsonValueKind.True;
                    // "widen":true(11-19 主播:撒旦平台不够长):把离人最近(或给的坐标那座)的撒旦军队平台原地加宽到 Arena.Dd2Width
                    bool widen = o.TryGetProperty("widen", out var wdv) && wdv.ValueKind == JsonValueKind.True;
                    // 【撒旦守门时不接施工】(11-20 BUGS 第 14 条"施工停掉后又被自己接上"):查了是两个 Claude 会话同时在操控 17892,
                    // 一个刚 /dd2_start,另一个 7 秒后又发了 /arena_build(模组里没有自动重开施工的地方),人被拽去 1900 格外的丛林。
                    // 守门在跑(/dd2_status running)时 /arena_build 回 409 busy_dd2;真要边守边建加 "force":true
                    bool force = o.TryGetProperty("force", out var fcv) && fcv.ValueKind == JsonValueKind.True;
                    bool preview = o.TryGetProperty("preview", out var pvv) && pvv.ValueKind == JsonValueKind.True || o.TryGetProperty("dry", out var drv) && drv.ValueKind == JsonValueKind.True;
                    // 【底边怎么选】(11-22 主播:人站在小山顶,场地被架在山顶高度)。不给 y 时默认 "auto":按场地宽度里的地形挑
                    // (挖的实心格 + 底层悬空格 + 2×泡水格最少,见 Arena.AutoBottom),回包 status.ground_pick 写选了哪行、为什么;
                    // "ground":"feet" = 以前那样脚踩的那一行当底边
                    string groundIn = (Str(o, "ground") ?? "").Trim().ToLowerInvariant() switch { "feet" or "脚下" => "feet", _ => null };
                    // "walk_clear":false 关掉"走过去清地形"(露天场地默认先走一遍,站在原有的地上拆小山、砍树根,见 Arena.GroundStep)
                    // "walk_build":false/true 关/开"边走边干"(走路时顺手挖/铺,见 Arena.PassTick;11-22 默认开,设了一直有效到重开游戏)
                    if (o.TryGetProperty("walk_build", out var wbv) && wbv.ValueKind is JsonValueKind.True or JsonValueKind.False) Arena.PassOn = wbv.GetBoolean();
                    // "solid_base":false 新开的场地最底层照旧铺平台(11-22 起默认两行实心地板 + 火把,原地的地面直接当地板,见 Arena.SolidBase)
                    bool? solidBaseIn = o.TryGetProperty("solid_base", out var sbv) && sbv.ValueKind is JsonValueKind.True or JsonValueKind.False ? sbv.GetBoolean() : null;
                    bool? walkClearIn = o.TryGetProperty("walk_clear", out var wcv) && wcv.ValueKind is JsonValueKind.True or JsonValueKind.False ? wcv.GetBoolean() : null;
                    // "keep_furniture"(12-02,鱼 bug 2):不给 = 床一律不挖、家附近(重生点/出生点/NPC 家 50 格内)的箱子桌椅门不挖;
                    // true = 场地里所有箱子桌椅门都不挖;false = 箱子桌椅门照旧清(床还是不挖)。见 Arena.KeptFurniture
                    bool? keepFurnIn = o.TryGetProperty("keep_furniture", out var kfv) && kfv.ValueKind is JsonValueKind.True or JsonValueKind.False ? kfv.GetBoolean() : null;
                    return Game(() =>
                    {
                        if (Dd2Defense.IsRunning && !force && !preview)
                            return (409, "{\"accepted\":false,\"reason\":\"busy_dd2:撒旦军队守门正在跑(/dd2_status),施工会把人拽走。打完再建,或者先 /dd2_stop;真要同时做加 \\\"force\\\":true\"}");
                        string pickNote = "";
                        // 【不给坐标时接着建哪一座】(11-19 联机第五天 鱼 bug 6:鱼发 part=help,取了"离人最近的没建完的" = 进度 0% 的旧刷怪场1,
                        // 克正在建的撒旦军队平台1 反而没人帮)。现在 Arena.PickResume:队友正在建的 → 有进度的(近的先)→ 0% 的旧蓝图最后。
                        // 给了 kind 没给坐标也按这个顺序挑同种的(以前取同种里最后一座没建完的)。坐标一起带上,Start 认的就是这一座
                        if (!x.HasValue)
                        {
                            var open = Arena.PickResume(Main.LocalPlayer, kind, out pickNote);
                            if (open != null) { kind = open.Kind; x = open.X; y = open.Y; }
                            // 帮忙却一座没建完的都没有:以前会在脚下新开一座(大)战斗平台,不是"帮忙"该干的
                            else if (help) return (409, "{\"accepted\":false,\"reason\":\"no_site_to_help:没有没建完的场地可帮(/arena_list 看看);要在这里新开一座就别带 part:help\"}");
                            // 没给 kind、也没有没建完的:默认建大战斗平台(层距 20 那种,11-12 主播:"默认造那个间距 20 格的战斗平台")
                            // 11-18 主播:困难模式默认层距 20(大战斗平台),困难模式前默认 10(战斗平台)
                            else if (kind.Length == 0) kind = Main.hardMode ? Blueprints.BigArena : Blueprints.Arena;
                        }
                        else if (kind.Length == 0)
                        {
                            // 给了坐标没给 kind:盖着这一格的那座没建完的;没有就按默认种类在那儿新开(和以前一样)
                            var at = Arena.Sites().FirstOrDefault(b => !b.Finished && b.Covers(x.Value, y.Value));
                            kind = at?.Kind ?? (Main.hardMode ? Blueprints.BigArena : Blueprints.Arena);
                        }
                        string helpNote = "";
                        if (help && part == 0)
                        {
                            // 帮哪半:看这座场地上队友在建哪一半
                            var site = Blueprints.Find(kind, x, y);
                            part = site == null ? 0 : TeamStatus.MatePartOn(site.X, site.Y);
                            // 11-15 直播:鱼那半停了(去干别的),我发 help 被拒 no_teammate_half,场地就搁在 97%。
                            // 没人在建 = 没人可让,整座剩下的接着做完(两半都做,中线绳没放好也放)。
                            // 11-19:队友在建、但建的是整座(没分半)时以前也说"队友没在建",现在分开说
                            if (part == 0)
                            {
                                help = false;
                                var who = site == null ? new System.Collections.Generic.List<string>() : TeamStatus.MatesOnSite(site.X, site.Y);
                                helpNote = who.Count > 0
                                    ? $"队友 {string.Join("、", who)} 在建整座 {Arena.Name(site)}(没分左右半),我也按整座接着建(每步看地图,做过的不重做)"
                                    : "队友没在建这座场地,改成整座接着建剩下的";
                            }
                        }
                        if (pickNote.Length > 0) helpNote = helpNote.Length > 0 ? pickNote + ";" + helpNote : pickNote;
                        // 说的是"战斗平台"、没给 gap、困难模式、这里也没有要接着建的战斗平台(10 格那种):按困难模式默认,建 20 格间距的
                        if (kind == Blueprints.Arena && !gapIn.HasValue && Main.hardMode && Blueprints.Find(Blueprints.Arena, x, y) == null) kind = Blueprints.BigArena;
                        // "preview":true(11-23):只算不开工——选哪座/新开在哪、自动底边、要挖多少格、按当前镐子约几分钟、还缺什么。不停手上的活
                        if (preview)
                        {
                            Arena.GroundMode = groundIn; Arena.WantSolidBase = solidBaseIn; Arena.WantKeepFurniture = keepFurnIn;
                            try { string pj = Arena.PreviewJson(kind, x, y, full, layersIn); return (200, helpNote.Length > 0 ? pj.TrimEnd('}') + ",\"note\":\"" + Esc(helpNote) + "\"}" : pj); }
                            finally { Arena.GroundMode = null; Arena.WantSolidBase = null; Arena.WantKeepFurniture = null; }
                        }
                        Arena.WantSeal = sealIn; Arena.WantWalls = wallsIn; Arena.WantKeepFurniture = keepFurnIn;
                        Arena.GroundMode = groundIn; Arena.WantWalkClear = walkClearIn; Arena.WantSolidBase = solidBaseIn;
                        bool ok = Arena.Start(kind, x, y, full, seconds, armCap, out string why, out string warn, part, help, layersIn, replaceStale, widen);
                        Arena.WantSeal = Arena.WantWalls = null;
                        Arena.GroundMode = null; Arena.WantWalkClear = null; Arena.WantSolidBase = null; Arena.WantKeepFurniture = null;
                        if (helpNote.Length > 0) warn = warn.Length > 0 ? helpNote + ";" + warn : helpNote;
                        // 联机:开工时就缺材料(warn 里"缺 平台x298…"),先向队友要(Infra/Supply.cs),边建边等
                        if (ok && warn.Contains("缺")) Supply.AskText(warn, "建场地缺料");
                        return ok
                            ? (200, "{\"accepted\":true,\"note\":\"poll /arena_build_status\",\"warn\":\"" + Esc(warn) + "\",\"status\":" + Arena.StatusJson() + "}")
                            : (409, "{\"accepted\":false,\"reason\":\"" + Esc(why) + "\"}");
                    });
                }
                if (path == "/gem_farm")
                {
                    // 宝石农场(11-08):action = build(建/接着建,进度看 /arena_build_status)| status | plant | harvest(收长成的再补种)
                    string action = Str(o, "action") ?? "status";
                    string name = Str(o, "name"), gem = Str(o, "gem");
                    int? gx = Int(o, "x"), gy = Int(o, "y");
                    int secs = Int(o, "seconds") ?? 3600, arm = Int(o, "arm") ?? -1;
                    if (gx.HasValue != gy.HasValue) return Day2Http.Fail("bad_params", 400, "x 和 y 要么都给(农场中心),要么都不给(人脚下那行当地面、人站的列当中间)");
                    return Game(() =>
                    {
                        // action=preview(11-23):只算不开工,要挖多少格、按当前镐子约几分钟
                        if (action is "preview" or "dry") return (200, Arena.PreviewJson(Blueprints.GemFarm, gx, gy, true, null));
                        if (action == "build")
                        {
                            bool ok = Arena.Start(Blueprints.GemFarm, gx, gy, true, secs, arm, out string why, out string warn);
                            if (ok && Arena.Current != null)
                            {
                                string ww = GemFarm.WallWarn(Arena.Current);
                                if (ww.Length > 0) warn = warn.Length > 0 ? warn + ";" + ww : ww;
                            }
                            return ok
                                ? (200, "{\"accepted\":true,\"note\":\"poll /arena_build_status\",\"warn\":\"" + Esc(warn) + "\",\"status\":" + Arena.StatusJson() + "}")
                                : (409, "{\"accepted\":false,\"reason\":\"" + Esc(why) + "\"}");
                        }
                        var farm = GemFarm.Find(name);
                        if (farm == null) return Day2Http.Fail("no_farm", 404, name != null ? $"没有叫 {name} 的宝石农场" : "还没有宝石农场,先 action=build");
                        if (action == "status") return (200, GemFarm.FarmJson(farm));
                        if (action is "plant" or "harvest")
                            return GemFarm.Start(farm, gem, action == "harvest", out string why)
                                ? (200, "{\"accepted\":true,\"note\":\"poll /gem_farm_status\",\"status\":" + GemFarm.StatusJson() + "}")
                                : (409, "{\"accepted\":false,\"reason\":\"" + Esc(why) + "\"}");
                        return Day2Http.Fail("bad_params", 400, "action 是 build / status / plant / harvest");
                    });
                }
                if (path == "/gem_farm_status") return Game(() => (200, GemFarm.StatusJson()));
                if (path == "/gem_farm_stop") return Game(() => { GemFarm.Stop(); return (200, GemFarm.StatusJson()); });

                if (path == "/arena_build_status") return Game(() => (200, Arena.StatusJson()));
                if (path == "/arena_build_stop") return Game(() => { Arena.Stop(); return (200, Arena.StatusJson()); });
                if (path == "/arena_list") return Game(() => (200, Arena.ListJson(Main.LocalPlayer)));

                if (path == "/arena_go")
                {
                    string name = Str(o, "name");
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        if (p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
                        // 12-01 清单 16:不给名字以前取"离人最近的一座",选到了地下只铺了一层的「大战斗平台1」。现在按 PickDefault 打分
                        string pickWhy = "", others = "";
                        var site = name != null ? Arena.ByName(name) : PickDefault(p, out pickWhy, out others);
                        if (site == null) return Day2Http.Fail("no_site", 404, name != null ? $"没有叫 {name} 的场地,先 /arena_list" : "还没有能打架的场地,先 /arena_build");
                        if (Arena.IsRunning && ReferenceEquals(Arena.Current, site)) return Day2Http.Fail("building", 409, "这座还在建,建完再去(/arena_build_status)");
                        string n = Arena.Name(site);
                        // 框往下延到最底层平台那一行,越靠近越加分(主播 11-07:在平台堆里打,头顶有平台能钩)。
                        // 11-18 联机第四天:最底层、分层、站位都只按【已经铺好的层】算(Arena.OpenBox)。以前按蓝图 6 层,
                        // 战斗平台2 只铺了上面两层,站位落在没建的第 4 层(483 行,封底下面),寻路顺着中线绳把人拉到封底下面
                        var (sx, sy) = Arena.OpenBox(site, out string layerNote);
                        RecedingNav.Start(sx, sy, RecedingNav.Mode.Stand);
                        var (floor, top, _, _, _) = Arena.BoxLayers(site);
                        return (200, "{\"accepted\":true,\"name\":\"" + Esc(n) + "\",\"finished\":" + (site.Finished ? "true" : "false")
                            + ",\"stand\":[" + sx + "," + sy + "],\"floor_row\":" + floor + ",\"top_layer_row\":" + top
                            + ",\"layers_built\":[" + string.Join(",", Arena.BuiltLayerRows(site)) + "],\"layers_planned\":" + site.Size
                            + ",\"layers_note\":\"" + Esc(layerNote) + "\""
                            + (name == null ? ",\"picked_why\":\"" + Esc(pickWhy) + "\",\"others\":[" + others + "]" : "")
                            + ",\"box\":\"中层左右20格、往上15格、往下一直到(铺好的)最底层下面3格,框里加分、框外不扣;第2、3层待着加分,上3层按下往下穿加分(越高越多),最底层按下扣分;刷怪和打 boss 都管\""
                            + ",\"note\":\"poll /arena_go_status 或 /nav_recede_done;/arena_leave 关框\"}");
                    });
                }
                // 引世纪之花(11-09 主播:"挖掉远处的世纪之花,然后跑回来"):不给 bulb = 场地外离站位最近的一颗
                if (path == "/plantera_lure")
                {
                    string site = Str(o, "site");
                    (int, int)? bulb = null;
                    bool arenaBulb = false;
                    if (o.TryGetProperty("bulb", out var bv) && bv.ValueKind == JsonValueKind.Array && bv.GetArrayLength() == 2)
                        bulb = (bv[0].GetInt32(), bv[1].GetInt32());
                    else if (o.TryGetProperty("bulb", out var bs) && bs.ValueKind == JsonValueKind.String && bs.GetString() is "arena" or "场地" or "场地里")
                        arenaBulb = true;
                    int secs = Int(o, "seconds") ?? 600;
                    bool? recall = o.TryGetProperty("recall", out var rv) && rv.ValueKind is JsonValueKind.True or JsonValueKind.False ? rv.GetBoolean() : null;
                    // {"chase":40}:世纪之花出来后先往场地跑,追到 40 格内(且离床 280 格内)再魔镜回城
                    int chase = Int(o, "chase") ?? 0;
                    return Game(() => PlanteraLure.Start(site, bulb, secs, out string why, arenaBulb, recall, chase)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /plantera_lure_status\",\"status\":" + PlanteraLure.StatusJson() + "}")
                        : Day2Http.Fail(why.Split(':')[0], 409, why));
                }
                if (path == "/plantera_lure_status") return Game(() => (200, PlanteraLure.StatusJson()));
                if (path == "/plantera_lure_stop") return Game(() => { PlanteraLure.Stop(); return (200, PlanteraLure.StatusJson()); });
                if (path == "/arena_go_status")
                {
                    return Game(() =>
                    {
                        var p = Main.LocalPlayer;
                        float out_ = Dodge.SiteOutsidePx(p);
                        var (sx, sy) = Dodge.SiteStand;
                        return (200, "{\"box_on\":\"" + Esc(Dodge.SiteName) + "\",\"stand\":[" + sx + "," + sy + "]"
                            + ",\"me\":[" + Predicates.PillarCol(p) + "," + ActExecutor.OriginCy(p) + "]"
                            + ",\"outside_box_cells\":" + (out_ < 0 ? -1 : (int)(out_ / 16f))
                            + ",\"nav_active\":" + (RecedingNav.Active ? "true" : "false") + ",\"nav_last\":\"" + Esc(RecedingNav.LastStop) + "\"}");
                    });
                }
                // 12-03 实测:/arena_leave 以前只关框,掉坑回场地/去场地站位的寻路照走。现在一起停:
                // 掉坑回场地那趟(Dodge 自己发的 nav2)、/arena_go 发的那趟(目标是这座场地的站位)
                if (path == "/arena_leave") return Game(() =>
                {
                    var (sx, sy) = Dodge.SiteStand;
                    bool hadBox = Dodge.SiteName.Length > 0;
                    bool pit = Dodge.CancelPitNav("http /arena_leave");
                    bool go = false;
                    if (hadBox && RecedingNav.Active && Math.Abs(RecedingNav.RequestedWx - sx) <= 2 && Math.Abs(RecedingNav.RequestedWy - sy) <= 3)
                    { RecedingNav.Stop(); go = true; }
                    Dodge.ClearSite("http /arena_leave");
                    return (200, "{\"ok\":true,\"stopped_pit_return\":" + (pit ? "true" : "false") + ",\"stopped_arena_go\":" + (go ? "true" : "false") + "}");
                });
                // 【11-19 联机第五天 克 bug 19:"/arena_remove 删记录被权限拦了"】查过:模组这边没有任何权限检查(AgentPermissions 只管
                // 打怪/走位两个开关,HTTP 层也没有按路径拦的)。拦的是克那边 Claude Code 的自动模式分类器:
                // 2026-11-18 23:40 克用 PowerShell 跑 p.ps1 /arena_remove {"name":"刷怪场1"},被判成 [Destructive or Unwanted Actions] 拒了
                // (会话 b7cc9ddd…jsonl,permissionDecision reject / classifier:auto-mode)。鱼的 DSH 插件里根本没有这个工具。
                // 这里不放开什么,只在回包里补一句删了以后哪些编号往前挪了
                if (path == "/arena_remove")
                {
                    string name = Str(o, "name");
                    if (name == null) return Day2Http.Fail("bad_params", 400, "给 name");
                    return Game(() =>
                    {
                        var site = Arena.ByName(name);
                        if (site == null) return Day2Http.Fail("no_site", 404);
                        if (Dodge.SiteName == name) Dodge.ClearSite("场地删了");
                        string rn = Arena.RenameNote(site);
                        Arena.Forget(site);
                        return (200, "{\"ok\":true,\"removed\":\"" + Esc(name) + "\",\"note\":\"只删了蓝图和兴趣点,平台和绳还在\",\"renamed\":\"" + Esc(rn) + "\"}");
                    });
                }
                return Day2Http.Fail("not_found", 404);
            }
            catch (JsonException) { return Day2Http.Fail("bad_json"); }
            catch (InvalidOperationException e) { return Day2Http.Fail("bad_params", 400, e.Message); }
        }
    }
}
