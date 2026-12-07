using System;
using System.Collections.Generic;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
    public static class InventoryDrop
    {
        static string _last = "{\"outcome\":\"idle\",\"running\":false}";
        public static string StatusJson() => System.Threading.Volatile.Read(ref _last);
        // 土和石头是建筑材料(垫方块、搭桥、填土吃水),默认不让丢,要丢得明说 allowBuilding(11-05:之前 8000 土丢没了)
        public static bool IsBuildingStaple(int type) => type is ItemID.DirtBlock or ItemID.StoneBlock;

        // 【联机丢东西报 drop_not_observed,而且东西其实丢出去了】(11-19 联机第五天 克 bug 13:/drop {"item":"珍珠沙块","count":768}
        // 连续几样都回 409 drop_not_observed)。IL 核对原版:
        //   - Item.NewItem_Inner 在联机客户端【不挑世界物品槽】,固定用 Main.item[400](Main.maxItems 那一格,数组长 401),
        //     槽位由服务器收到 21 号包后再分配、广播回来;
        //   - Player.DropSelectedItem 把这件放进 Main.item[num](num=400)后【自己就发了 SendData(21, number: 400)】。
        // 以前只在 0~399 里找这件,联机永远找不到 → 报 drop_not_observed 并且【没扣背包】—— 可服务器已经收到 21 号包把东西放到地上了,
        // 等于凭空复制一份(地上一份、背包里还在;克那天 /pet_bank 存进去 珍珠沙块x2304 = 3×768,很可能就是这么来的)。
        // 现在:联机认 400 这一格(本机临时的那件),认到就扣背包、发 SyncEquipment;世界里真正的那件等服务器回包才有,
        // 回包到了(一般几帧)再给它本机的 noGrabDelay 补上,别马上被自己捡回来(服务器那边原版另给了 ownIgnore=自己、ownTime=100)
        public static (int Status, string Body) Drop(int slot, int? requestedCount, bool allowFavorited, bool allowBuilding = false)
        {
            var p = Main.LocalPlayer;
            var r = DropOne(p, slot, requestedCount, allowFavorited, allowBuilding);
            if (r.Why != null) return Fail(r.Why, slot);
            bool mp = Main.netMode == NetmodeID.MultiplayerClient;
            var source = p.inventory[slot];
            string body = JsonSerializer.Serialize(new { ok = true, accepted = true, outcome = "done", running = false,
                slot, item_id = r.Type, item = Lang.GetItemNameValue(r.Type), dropped = r.Count, remaining = source == null || source.IsAir ? 0 : source.stack,
                world_item_id = r.WorldIndex, pickup_delay_ticks = mp ? 100 : 600, no_autopick_seconds = RecentTicks / 60,
                note = mp ? "联机:地上那件由服务器分配槽位,world_item_id=-1;原版服务器给丢的人 100 帧捡不起来,本机等回包后再补 600 帧" : null }, Day2Http.JsonOpt);
            System.Threading.Volatile.Write(ref _last, body);
            return (200, body);
        }

        // 【按名字丢要丢够数】(11-19 克 bug 13 顺带):一种东西分在好几格时,以前只丢找到的第一格(最多一格的量)。
        // 现在一格一格丢,丢够 count(不给 count = 全丢)为止
        public static (int Status, string Body) DropByName(string item, int? requestedCount, bool allowFavorited, bool allowBuilding = false)
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null || !p.active || p.dead) return Fail("no_player", -1);
            int first = FindSlot(p, item, allowFavorited);
            if (first < 0) return Fail(MissingWhy(p, item, allowFavorited), -1, extra: item);
            int type = p.inventory[first].type;
            int want = requestedCount ?? int.MaxValue, done = 0, worldIndex = -1, guard = 0;
            var slots = new List<int>();
            string lastWhy = null;
            while (done < want && guard++ < 58)
            {
                int s = FindSlot(p, type.ToString(), allowFavorited);
                if (s < 0) break;
                var r = DropOne(p, s, Math.Min(want - done, p.inventory[s].stack), allowFavorited, allowBuilding);
                if (r.Why != null) { lastWhy = r.Why; break; }
                done += r.Count; slots.Add(s);
                if (worldIndex < 0) worldIndex = r.WorldIndex;
            }
            if (done <= 0) return Fail(lastWhy ?? "drop_failed", first);
            bool mp = Main.netMode == NetmodeID.MultiplayerClient;
            int left = 0;
            for (int i = 0; i < 58; i++) if (p.inventory[i] is { } it && !it.IsAir && it.type == type) left += it.stack;
            string body = JsonSerializer.Serialize(new { ok = true, accepted = true, outcome = done < want && requestedCount.HasValue ? "partial" : "done", running = false,
                slot = first, slots, item_id = type, item = Lang.GetItemNameValue(type), dropped = done, requested = requestedCount, remaining = left,
                world_item_id = worldIndex, pickup_delay_ticks = mp ? 100 : 600, no_autopick_seconds = RecentTicks / 60, stopped_because = lastWhy,
                note = mp ? "联机:地上那件由服务器分配槽位,world_item_id=-1;原版服务器给丢的人 100 帧捡不起来,本机等回包后再补 600 帧" : null }, Day2Http.JsonOpt);
            System.Threading.Volatile.Write(ref _last, body);
            return (200, body);
        }

        // /drop 带 near_shimmer:true 时 HTTP 那边临时打开
        public static bool AllowNearShimmer;

        struct DropResult { public string Why; public int Count, Type, WorldIndex; }

        static DropResult DropOne(Player p, int slot, int? requestedCount, bool allowFavorited, bool allowBuilding)
        {
            if (Main.gameMenu || p == null || !p.active || p.dead) return new DropResult { Why = "no_player" };
            if (slot < 0 || slot >= 58) return new DropResult { Why = "slot_out_of_range" };
            var source = p.inventory[slot];
            if (source == null || source.IsAir) return new DropResult { Why = "empty_slot" };
            if (requestedCount is <= 0) return new DropResult { Why = "invalid_count" };
            if (source.favorited && !allowFavorited) return new DropResult { Why = "favorited" };
            if (IsBuildingStaple(source.type) && !allowBuilding) return new DropResult { Why = "building_material" };
            // 11-26 P0-2:鼠标上卡着东西先清掉(放回背包/扔脚下),不再直接报 cursor_occupied
            if (CursorItem.Holding) CursorItem.Clear(p, "/drop 之前");
            // 11-26 P0-3:鱼在微光湖边给 Nek 扔「护佑 烈火手套」,漂进微光被拆了。微光 5 格内、这件能被微光转换的,不丢(加 near_shimmer:true 才丢)
            if (!AllowNearShimmer && ShimmerItems.NearShimmer(p, 5, 5) && source.CanShimmer()) return new DropResult { Why = "near_shimmer" };
            if (!Main.mouseItem.IsAir) return new DropResult { Why = "cursor_occupied" };
            bool mp = Main.netMode == NetmodeID.MultiplayerClient;
            // 单人要有空的世界物品槽;联机本机固定用 400 号临时格,槽位满不满是服务器的事
            if (!mp)
            {
                bool free = false;
                for (int i = 0; i < Main.maxItems; i++) if (Main.item[i] == null || !Main.item[i].active) { free = true; break; }
                if (!free) return new DropResult { Why = "world_items_full" };
            }
            int before = source.stack, count = Math.Min(requestedCount ?? before, before), type = source.type;
            HashSet<int> seen = mp ? ActiveOfType(type) : null;
            Item dropped = source.Clone(); dropped.stack = count; dropped.favorited = false;
            Item spawned = dropped;
            p.DropSelectedItem(slot, ref dropped);
            int worldIndex = -1;
            // 联机多看一格:Main.item[400](Main.item 长度是 maxItems+1)
            int last = mp ? Math.Min(Main.maxItems, Main.item.Length - 1) : Main.maxItems - 1;
            for (int i = 0; i <= last; i++)
                if (ReferenceEquals(Main.item[i], spawned) && spawned.active) { worldIndex = i; break; }
            if (worldIndex < 0) return new DropResult { Why = "drop_not_observed" };
            if (mp)
            {
                // 400 是本机临时格,不是世界里的槽位号;真正的那件等服务器广播回来
                worldIndex = -1;
                _mpPending.Add(new Pending { Type = type, Count = count, Before = seen, Until = Main.GameUpdateCount + (uint)MpWatchTicks });
            }
            else spawned.noGrabDelay = 600;
            source.stack -= count;
            if (source.stack <= 0) source.TurnToAir();
            if (mp) NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: slot);
            Recipe.FindRecipes();
            NoteDropped(p, type);
            DiagLog.Write($"[drop] 丢出 {Lang.GetItemNameValue(type)}x{count} (槽{slot}){(mp ? " 联机,等服务器回包" : $" 世界物品#{worldIndex}")}");
            return new DropResult { Count = count, Type = type, WorldIndex = worldIndex };
        }

        // ---- 【刚 /drop 丢掉的别又自动捡回来】(11-20 联机第六天 bug 18:为了腾格子捡女猎人圆盾扔了泥块、腐肉,
        // noGrabDelay(单人 10 秒、联机服务器 100 帧)一过,人还站在旁边,原版路过就吸回来了,只好回家存箱)。
        // 记下丢的种类和地点:RecentTicks 内、离丢的地方 RecentCells 格内的同种东西,自动拾取(LootTag.CanPickup→LootPickup.Blocks)不捡。
        // agent 点名 /loot_go 去捡、交易收东西照常放行(Blocks 里先判那两条)
        sealed class Dropped { public int Type, X, Y; public uint Until; }
        static readonly List<Dropped> _recent = new();
        public const int RecentTicks = 60 * 120, RecentCells = 25;

        static void NoteDropped(Player p, int type)
        {
            _recent.RemoveAll(d => Main.GameUpdateCount >= d.Until);
            _recent.Add(new Dropped { Type = type, X = (int)(p.Center.X / 16f), Y = (int)(p.Center.Y / 16f), Until = Main.GameUpdateCount + RecentTicks });
        }

        // 这件地上的东西是不是刚自己 /drop 丢的(同种、离丢的地方近、还在 2 分钟内)
        public static bool RecentlyDropped(Item item)
        {
            if (_recent.Count == 0 || item == null || item.IsAir) return false;
            uint now = Main.GameUpdateCount;
            int x = (int)(item.Center.X / 16f), y = (int)(item.Center.Y / 16f);
            foreach (var d in _recent)
                if (d.Type == item.type && now < d.Until && Math.Abs(d.X - x) <= RecentCells && Math.Abs(d.Y - y) <= RecentCells) return true;
            return false;
        }

        public static void ForgetDropped() => _recent.Clear();

        // ---- 联机:等服务器把丢出去的那件广播回来,给它补本机的 noGrabDelay ----
        sealed class Pending { public int Type, Count; public HashSet<int> Before; public uint Until; }
        static readonly List<Pending> _mpPending = new();
        const int MpWatchTicks = 120;

        static HashSet<int> ActiveOfType(int type)
        {
            var s = new HashSet<int>();
            for (int i = 0; i < Main.maxItems; i++) if (Main.item[i] is { active: true } it && it.type == type) s.Add(i);
            return s;
        }

        internal static void TickMp()
        {
            if (_mpPending.Count == 0) return;
            var p = Main.LocalPlayer;
            for (int k = _mpPending.Count - 1; k >= 0; k--)
            {
                var w = _mpPending[k];
                if (p == null || Main.GameUpdateCount > w.Until) { _mpPending.RemoveAt(k); continue; }
                for (int i = 0; i < Main.maxItems; i++)
                {
                    var it = Main.item[i];
                    if (it == null || !it.active || it.type != w.Type || w.Before.Contains(i)) continue;
                    if (Math.Abs(it.Center.X - p.Center.X) > 30 * 16 || Math.Abs(it.Center.Y - p.Center.Y) > 30 * 16) continue;
                    it.noGrabDelay = 600;
                    w.Before.Add(i);
                    _mpPending.RemoveAt(k);
                    break;
                }
            }
        }

        // 按物品找背包格:id、内部名(MagmaStone)、显示名(岩浆石)都认。
        // 只找主背包 0~49 加钱币弹药 50~57,不碰身上穿的;收藏的除非明说可以丢
        // 11-19 克 bug 12:名字统一走 HttpServerSystem.ResolveItemName(内部名、当前语言显示名、合成表、模组物品都认),和 /loot_go、/shimmer 一个口径
        public static int FindSlot(Player p, string item, bool allowFavorited)
        {
            if (p == null || string.IsNullOrWhiteSpace(item)) return -1;
            item = item.Trim();
            int type = int.TryParse(item, out int id) ? id : ItemID.Search.TryGetId(item, out id) ? id : Math.Max(0, HttpServerSystem.ResolveItemNamePublic(item));
            for (int i = 0; i < 58; i++)
            {
                var it = p.inventory[i];
                if (it == null || it.IsAir || it.favorited && !allowFavorited) continue;
                if (type > 0 ? it.type == type : string.Equals(it.Name, item, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return -1;
        }

        // 12-02 通用 C:找不到这件时分清「真没有」和「有但收藏了」(以前收藏的也报 item_not_in_inventory,像是背包里没有)
        public static string MissingWhy(Player p, string item, bool allowFavorited) =>
            !allowFavorited && p != null && FindSlot(p, item, true) >= 0 ? "favorited" : "item_not_in_inventory";

        // 12-02 通用 C:每个短码一句人话(插件和 PowerShell 拿到 409 时只看得到 error/reason/detail)
        public static string Explain(string reason) => reason switch
        {
            "no_player" => "人不在世界里(在菜单/死了/没进图),等复活或进世界再丢",
            "slot_out_of_range" => "slot 是背包真实格号 0~57(0~49 背包、50~53 钱币、54~57 弹药),不是 /state 列表的下标;推荐直接给 item(名字或 id)",
            "empty_slot" => "那一格是空的;背包会因为捡东西挪位,推荐直接给 item(名字或 id)",
            "invalid_count" => "count 要 ≥1;不给 count 就丢整格(按名字丢 = 全丢)",
            "favorited" => "这件被收藏(锁)了,默认不丢;确定要丢加 \"allow_favorited\":true",
            "building_material" => "土块和石块是建筑材料(垫方块、搭桥、填水),默认不丢;确定要丢加 \"allow_building\":true",
            "near_shimmer" => "离微光不到 5 格,丢下去会漂进微光被转换(拆成材料或变成别的)。走远几格再丢;真要在这儿丢加 near_shimmer:true",
            "cursor_occupied" => "鼠标上卡着东西放不回背包;先 /drop {\"cursor\":true} 清鼠标再丢",
            "world_items_full" => "世界里地上的掉落物满了(400 件),先捡一些或等它们消失再丢",
            "drop_not_observed" => "按了丢但没看到东西落地,背包没扣;过一两秒重试,联机可能是服务器没回包",
            "item_not_in_inventory" => "背包(含弹药/钱币格)里没有这件;名字要和游戏里一致,也可以给物品 id。药水袋/虚空袋里的要先 /ig_bags withdraw 取出来",
            "drop_failed" => "一件都没丢出去,原因不明;看 /drop_status 或日志 [drop]",
            _ => null,
        };

        static (int Status, string Body) Fail(string reason, int slot, int status = 409, string extra = null)
        {
            string body = JsonSerializer.Serialize(new { ok = false, accepted = false, outcome = "failed", running = false, error = reason, reason, slot,
                item = extra, detail = Explain(reason) }, Day2Http.JsonOpt);
            System.Threading.Volatile.Write(ref _last, body);
            return (status, body);
        }
    }

    // 联机丢东西后等服务器回包(InventoryDrop.TickMp)
    public class InventoryDropSystem : ModSystem
    {
        public override void OnWorldUnload() => InventoryDrop.ForgetDropped();

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || Main.gameMenu || Main.netMode != NetmodeID.MultiplayerClient) return;
            InventoryDrop.TickMp();
        }
    }
}
