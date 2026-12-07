using System;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
    internal static class Day2Http
    {
        static bool _lastDropInventory;
        public static bool Handles(string path)
        {
#if DAY2_LIVE_TEST
            if (path.StartsWith("/test/day2/", StringComparison.Ordinal)) return true;
#endif
            return path is "/npc_talk" or "/npc_choose" or "/npc_reforge" or "/open_shop" or "/shop_open"
                or "/shop_state" or "/shop_buy" or "/buy" or "/place" or "/place_status" or "/place_stop" or "/drop" or "/drop_item" or "/drop_status" or "/bomb_orb";
        }
        // 12-02 通用 A:默认 JsonSerializer 把中文全转成 \uXXXX,插件再截 240 字原因就没了;和 DesignHttp 一样用 UnsafeRelaxedJsonEscaping
        internal static readonly JsonSerializerOptions JsonOpt = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        public static (int Status, string Body) Ok(object value) => (200, JsonSerializer.Serialize(value, JsonOpt));
        public static (int Status, string Body) Fail(string reason, int status = 400, object detail = null) =>
            (status, JsonSerializer.Serialize(new { ok = false, accepted = false, error = reason, reason, detail }, JsonOpt));
        static (int Status, string Body) Game(Func<(int Status, string Body)> work) =>
            HttpServerSystem.OnMain(work, out var result, timeoutMs: 2500) ? result : Fail("game_busy", 503);
        static int? Number(JsonElement obj, string key, int? fallback = null)
        {
            // 11-18 联机第四天:数字字符串("8")、整数值浮点(8.0)也认,和 Day3Http / HttpParams 一个口径
            if (!obj.TryGetProperty(key, out var n) || n.ValueKind == JsonValueKind.Null) return fallback;
            if (!HttpParams.TryInt(n, out long value) || value < int.MinValue || value > int.MaxValue) throw new ArgumentException(key + " must be an int32 (数字或数字字符串都行)");
            return (int)value;
        }
        static bool Flag(JsonElement obj, string key)
        {
            if (!obj.TryGetProperty(key, out var n)) return false;
            if (n.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException(key + " must be boolean");
            return n.GetBoolean();
        }
        public static (int Status, string Body) Dispatch(string path, string payload)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
                var obj = doc.RootElement;
                if (obj.ValueKind != JsonValueKind.Object) return Fail("bad_request");
#if DAY2_LIVE_TEST
                if (path == "/test/day2/prepare") return Game(() => Ok(Day2LiveFixture.Prepare()));
                if (path == "/test/day2/info") return Game(() => Ok(Day2LiveFixture.Info()));
                if (path == "/test/day2/combat") return Game(() => Ok(Day2LiveFixture.CombatOn()));
                if (path == "/test/day2/water") return Game(() => Ok(Day2LiveFixture.Water()));
                if (path == "/test/day2/bomb") return Game(() => Ok(Day2LiveFixture.Bomb()));
                if (path == "/test/day2/rescues") return Game(() => Ok(Day2LiveFixture.Rescues()));
                if (path == "/test/day2/pause") return Game(() => { Main.autoPause = true; Main.playerInventory = true; return Ok(new { ok = true }); });
                if (path == "/test/day2/resume") { MainThread.Queue(() => { Main.autoPause = false; Main.playerInventory = false; }); return Ok(new { ok = true }); }
                if (path == "/test/day2/quit") { MainThread.Queue(() => Main.instance.Exit()); return Ok(new { ok = true }); }
#endif
                if (path == "/place_status") return Game(() => (200, PlaceCoordinator.StatusJson()));
                if (path == "/place_stop") return Game(() => { PlaceCoordinator.Stop(); return Ok(new { ok = true }); });
                if (path == "/drop_status") return _lastDropInventory ? (200, InventoryDrop.StatusJson()) : Game(() => (200, DropDown.StatusJson()));
                if (path == "/shop_state") return Game(() => Ok(NpcInteraction.ShopState()));
                if (path == "/bomb_orb")
                {
                    int? x = Number(obj, "x"), y = Number(obj, "y");
                    int radius = Number(obj, "radius", 300).Value, bombs = Number(obj, "max_bombs", 30).Value;
                    bool remote = Flag(obj, "remote");
                    if (x.HasValue != y.HasValue || radius < 1 || radius > 512 || bombs < 1 || bombs > 32) return Fail("bad_params");
                    return Game(() => OrbBomb.Start(x, y, radius, out string why, maxBombs: bombs)
                        ? Ok(new { accepted = true, remote, note = "poll /bomb_orb_status" }) : Fail(why, 409));
                }
                if (path == "/place")
                {
                    int? dx = Number(obj, "dx"), dy = Number(obj, "dy"), slot = Number(obj, "slot");
                    int duration = Number(obj, "duration_frames", 120).Value;
                    // 11-24 鱼文第 5 条:{"item":"土块","x":3206,"y":1466} 和 {"item":"土块","wx":..,"wy":..} 都回 bad_params、不说该怎么写,
                    // 想手动补一格井壁都补不上。给了物品 + 世界格(x/y、wx/wy、target_wx/target_wy)= /place_at {"item","world":[x,y]},直接转过去
                    string pItem = obj.TryGetProperty("item", out var piv) ? (piv.ValueKind == JsonValueKind.Number ? piv.GetRawText() : piv.ValueKind == JsonValueKind.String ? piv.GetString() : null) : null;
                    int? pwx = Number(obj, "x") ?? Number(obj, "wx") ?? Number(obj, "target_wx"), pwy = Number(obj, "y") ?? Number(obj, "wy") ?? Number(obj, "target_wy");
                    bool rel = dx.HasValue && dy.HasValue, abs = pwx.HasValue && pwy.HasValue;
                    // 只给了物品 + 世界格(没 slot、没 dx/dy):照旧转 /place_at(它会自己走过去、墙也能放)
                    if (!rel && abs && !slot.HasValue && !string.IsNullOrEmpty(pItem))
                    {
                        var fwd = HttpServerSystem.Dispatch("/place_at", "{\"item\":\"" + HttpServerSystem.JsonEscPublic(pItem) + "\",\"world\":[" + pwx + "," + pwy + "]}");
                        return (fwd.Status, fwd.Body.EndsWith("}") ? fwd.Body.Substring(0, fwd.Body.Length - 1) + ",\"redirected\":\"place_at\",\"hint\":\""
                            + HttpServerSystem.JsonEscPublic("/place 给物品名+世界格(不给 slot、dx/dy)转给 /place_at {\"item\":名字,\"world\":[x,y]},进度看 /place_at_status") + "\"}" : fwd.Body);
                    }
                    // 11-30 传奇档第 6 / 17 条:位置给 dx,dy(相对人)或 x,y(世界格)二选一;东西给 item(名字/id,推荐)或 slot(背包格号),两个都给要对得上
                    const string placeUsage = "POST /place {\"item\":\"铁砧\"(或物品 id 35),\"dx\":2,\"dy\":0} 相对人站的格;或 {\"item\":35,\"x\":3204,\"y\":449} 世界格。"
                        + "slot(背包格号)也认,但捡东西后会变,推荐只给 item;slot 和 item 都给时对不上就不放。duration_frames 可选(默认 120)";
                    if (rel && abs) return Fail("bad_params", 400, "dx,dy 和 x,y 只给一种。" + placeUsage);
                    if ((!rel && !abs) || (!slot.HasValue && string.IsNullOrEmpty(pItem)) || duration < 1 || duration > 600)
                        return Fail("bad_params", 400, placeUsage);
                    var req = new PlaceRequest { Dx = dx ?? 0, Dy = dy ?? 0, Absolute = !rel, X = pwx ?? 0, Y = pwy ?? 0, Slot = slot ?? -1, Item = pItem, RemainingFrames = duration };
                    return Game(() => PlaceCoordinator.TryStart(req, out string why)
                        ? Ok(new { accepted = true, running = true, note = "poll /place_status",
                            placing = $"{PlaceCoordinator.ItemName}(id {PlaceCoordinator.ItemId}) → ({PlaceCoordinator.TargetX},{PlaceCoordinator.TargetY})",
                            item_name = PlaceCoordinator.ItemName, item_id = PlaceCoordinator.ItemId, at = new[] { PlaceCoordinator.TargetX, PlaceCoordinator.TargetY },
                            status = JsonSerializer.Deserialize<JsonElement>(PlaceCoordinator.StatusJson()) })
                        : Fail(why, 409, PlaceCoordinator.LastDetail.Length > 0 ? PlaceCoordinator.LastDetail : null));
                }
                if (path is "/drop" or "/drop_item")
                {
                    // 11-26 P0-2:{"cursor":true} 清鼠标上的东西(先放回背包,放不下扔脚下)。以前鼠标上有东西 /drop 只会报 cursor_occupied
                    if (Flag(obj, "cursor"))
                        return Game(() =>
                        {
                            var cp = Main.LocalPlayer;
                            if (Main.gameMenu || cp == null || !cp.active) return Fail("no_player", 409, InventoryDrop.Explain("no_player"));
                            if (!CursorItem.Holding) return Ok(new { cleared = false, note = "鼠标上本来就没东西" });
                            return Ok(new { cleared = true, result = CursorItem.Clear(cp, "/drop cursor") });
                        });
                    int? slot = Number(obj, "slot"), count = Number(obj, "count");
                    InventoryDrop.AllowNearShimmer = Flag(obj, "near_shimmer");
                    bool allow = Flag(obj, "allow_favorited");
                    bool allowBuild = Flag(obj, "allow_building");   // 土和石头默认不让丢
                    // 按名字丢:{"item":"岩浆石"} 或 {"item":"MagmaStone"} 或 {"item":1323}。
                    // slot 是背包真实格号,不是 /state 里列表的下标,1104 照下标丢错过黑曜石玫瑰和岩浆石
                    string item = obj.TryGetProperty("item", out var iv)
                        ? iv.ValueKind == JsonValueKind.Number ? iv.GetRawText() : iv.ValueKind == JsonValueKind.String ? iv.GetString() : null
                        : null;
                    if (item != null && !slot.HasValue)
                    {
                        if (count is <= 0) return Fail("bad_params", 400, InventoryDrop.Explain("invalid_count"));
                        _lastDropInventory = true;
                        return Game(() =>
                        {
                            var dp = Main.LocalPlayer;
                            if (Main.gameMenu || dp == null || !dp.active || dp.dead) return Fail("no_player", 409, InventoryDrop.Explain("no_player"));
                            int s = InventoryDrop.FindSlot(dp, item, allow);
                            // 12-02 通用 C:收藏的报 favorited(以前说背包里没有),每个短码带一句人话
                            if (s < 0) { string why = InventoryDrop.MissingWhy(dp, item, allow); return Fail(why, 409, new { item, why = InventoryDrop.Explain(why) }); }
                            // 11-19 克 bug 13:给了 count 就跨格丢够数(一种东西常分在好几格);不给 count 照旧只丢找到的那一格
                            return count.HasValue ? InventoryDrop.DropByName(item, count, allow, allowBuild) : InventoryDrop.Drop(s, count, allow, allowBuild);
                        });
                    }
                    if (slot.HasValue || path == "/drop_item" || obj.TryGetProperty("count", out _))
                    {
                        if (!slot.HasValue || count is <= 0) return Fail("bad_params", 400, "POST /drop {\"item\":\"名字或id\",\"count\":N} 推荐;或 {\"slot\":背包格号 0~57,\"count\":N}(count 可省、要 ≥1)。{} 是从平台跳下去,{\"cursor\":true} 清鼠标");
                        _lastDropInventory = true;
                        return Game(() => InventoryDrop.Drop(slot.Value, count, allow, allowBuild));
                    }
                    _lastDropInventory = false;
                    return Game(() => DropDown.Start(out string why) ? Ok(new { accepted = true, action = "drop_through_platform", note = "poll /drop_status" }) : Fail(why, 409));
                }
                if (path is "/shop_buy" or "/buy")
                {
                    // 11-18 联机第四天:item 数字 / 数字字符串 / 名字都认(HttpParams.ItemId),以前给名字直接 "must be an int32"
                    // 12-02 鱼10/K14:物品也认 type/id/item_type,数量也认 count;/buy 是 /shop_buy 的别名;参数错回包带 usage
                    const string buyUsage = "POST /shop_buy(或 /buy) {\"item\":名字或物品id,\"amount\":数量} —— item 也认 item_id/type/id,amount 也认 count(默认 1,最多 9999)。"
                        + "要先 /shop_open {\"name\":\"商人\"} 开着这个 NPC 的商店、人在对话距离内;背包放不下会 409 inventory_full,加 \"force\":true 照买";
                    string itemKey = null; int iid = 0;
                    foreach (var k in new[] { "item", "item_id", "type", "id", "item_type" })
                        if (obj.TryGetProperty(k, out _)) { itemKey = k; iid = HttpParams.ItemId(obj, k); break; }
                    if (iid < 0) return Fail("unknown_item", 400, new { asked = obj.TryGetProperty(itemKey, out var uiv) ? uiv.ToString() : "", usage = buyUsage });
                    int? item = iid > 0 ? iid : null;
                    int amount = (Number(obj, "amount") ?? Number(obj, "count") ?? 1);
                    if (!item.HasValue || item <= 0) return Fail("bad_params", 400, new { why = "没给要买的物品", usage = buyUsage });
                    if (amount < 1 || amount > 9999) return Fail("bad_params", 400, new { why = $"数量 {amount} 不在 1~9999", usage = buyUsage });
                    bool forceBuy = Flag(obj, "force");
                    return Game(() => {
                        // 【买之前先查背包放不放得下】(11-16 联机第三天 bug 12:背包满时买了 stored:0, unsettled:1,
                        // 晶塔挂在鼠标上,/pylon_place 说背包里没有)。放不下直接报,{"force":true} 照买
                        var lp = Main.LocalPlayer;
                        if (!forceBuy && lp != null)
                        {
                            var probe = new Item(); probe.SetDefaults(item.Value);
                            int room = 0, max = Math.Max(1, probe.maxStack);
                            for (int i = 0; i < 50; i++)
                            {
                                var it = lp.inventory[i];
                                if (it == null || it.IsAir) room += max;
                                else if (it.type == item.Value && !it.favorited) room += Math.Max(0, max - it.stack);
                            }
                            if (probe.ammo > 0) for (int i = 54; i < 58; i++) { var it = lp.inventory[i]; if (it == null || it.IsAir) room += max; else if (it.type == item.Value) room += Math.Max(0, max - it.stack); }
                            if (room < amount)
                                return Fail("inventory_full", 409, $"背包只放得下 {room} 个 {probe.Name},要买 {amount} 个;先腾格子(卖掉/存箱/存宠物),或者加 \"force\":true 照买(放不下的挂在鼠标上,要 /shop_settle)");
                        }
                        var bought = BotShop.Buy(item.Value, amount, true);
                        HttpServerSystem.ShopLast = $"bought:{bought.Bought},stored:{bought.Stored},unsettled:{bought.Unsettled},{bought.Why}";
                        return Ok(new { ok = bought.Bought == amount, accepted = bought.Bought > 0, bought = bought.Bought, stored = bought.Stored, unsettled = bought.Unsettled, reason = bought.Why });
                    });
                }
                // 11-19 联机第五天(鱼 bug 8:/npc_talk 对酒馆老板永远 npc_unavailable):也认名字 —— name / npc / npc_name,
                // 或者 npc_id 直接写成名字("酒馆老板"),按名字找最近能对话的;npc_id 给成类型号(550)由 NpcInteraction.Select 兜底
                string npcName = null;
                // 12-02 鱼11:who / type / npc_type 写成名字也认;type 是 npc_type 的别名(类型号,如向导 22)
                foreach (var k in new[] { "name", "npc", "npc_name", "npc_id", "who", "type", "npc_type" })
                    if (obj.TryGetProperty(k, out var nv) && nv.ValueKind == JsonValueKind.String && !HttpParams.TryInt(nv, out _) && !string.IsNullOrWhiteSpace(nv.GetString()))
                    { npcName = nv.GetString().Trim(); break; }
                bool IsName(string k) => obj.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && !HttpParams.TryInt(v, out _);
                int? NumKey(string k) => IsName(k) ? null : Number(obj, k);
                int? who = NumKey("npc_id") ?? NumKey("who"), type = NumKey("npc_type") ?? NumKey("type");
                if (who is < 0 || type is < 0) return Fail("bad_npc_id");
                // 对话中的那个 NPC(npc_choose / npc_reforge 不给参数时);给了名字就按名字找
                NPC Pick() => !who.HasValue && npcName != null ? NpcInteraction.Select(null, type, false, npcName) : NpcInteraction.Select(who ?? Main.LocalPlayer.talkNPC, type, checkAmbiguous: who.HasValue);
                if (path is "/npc_talk" or "/open_shop" or "/shop_open")
                    return Game(() => NpcInteraction.Talk(NpcInteraction.Select(who, type, path != "/npc_talk", npcName), path != "/npc_talk"));
                bool quote = Flag(obj, "quote"); int? maxPrice = Number(obj, "max_price");
                if (maxPrice is < 0) return Fail("bad_price");
                if (path == "/npc_reforge")
                {
                    int? slot = Number(obj, "slot"); if (!slot.HasValue) return Fail("slot_required");
                    return Game(() => NpcInteraction.Reforge(Pick(), slot.Value, quote, maxPrice));
                }
                if (!obj.TryGetProperty("option", out var choice) || choice.ValueKind != JsonValueKind.String) return Fail("option_required");
                string action = choice.GetString();
                return Game(() => NpcInteraction.Choose(Pick(), action, quote, maxPrice));
            }
            catch (JsonException e) { return HttpParams.BadJson(e, payload); }   // 11-19 克 bug 12:带上坏在哪
            catch (ArgumentException e) { return Fail("bad_params", 400, e.Message); }
        }
    }
}
