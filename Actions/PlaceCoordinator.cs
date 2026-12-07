using System;
using System.Text.Json;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	public class PlaceRequest
	{
		// 相对 Origin(人身子中间那列、脚那一行)的偏移
		public int Dx, Dy;
		// 背包格号;-1 = 没给,按 Item 找
		public int Slot = -1;
		public int RemainingFrames;
		// 11-30 传奇档第 6 条:按物品放。名字或 id("铁砧"/"35");和 Slot 一起给时两边要对得上,对不上不放
		public string Item;
		// 11-30 传奇档第 17 条:给的是世界格(x,y),不是相对人的 dx,dy
		public bool Absolute;
		public int X, Y;
	}

	public class PlaceCoordinator : ModSystem
	{
        const string Owner = "http_place";
        public static PlaceRequest Active;
        static int _x, _y, _type, _item, _slot, _elapsed, _limit;
        static string _outcome = "idle", _reason = "", _detail = "";
        // 开工就被拒(out_of_reach 等)时的说明:人到那格差多少。HTTP 回包带上
        public static string LastDetail = "";
        public static bool IsActive => Active != null;
        public static void Start(PlaceRequest request) => TryStart(request, out _);

        // /place 的 dx,dy 从这一格算:人身子中间那列、脚踩的那一行的上面一行(脚所在那行)
        public static (int x, int y) Origin(Player p) =>
            ((int)MathF.Floor(p.Center.X / 16f), (int)MathF.Ceiling(p.Bottom.Y / 16f) - 1);

        static string Desc(Item it) => it == null || it.IsAir ? "空格" : $"{it.Name}(id {it.type})";

        // 实际放的东西(开工时那一格的物品名/id)和目标格,回包用
        public static string ItemName => _itemName;
        public static int ItemId => _item;
        public static int TargetX => _x;
        public static int TargetY => _y;
        static string _itemName = "";
        static int _dx, _dy;

        // 【11-30 传奇档第 6 条:按槽号放会放错】鱼 /place {"slot":47} 放铁砧,捡了东西以后槽号变了,47 格成了木平台,放出来三次木平台。
        // 现在:给 item(名字或 id)就按物品在背包里找格,不用管槽号;slot 和 item 一起给时两边对不上就报 slot_item_mismatch 不放;
        // 只给 slot 也照放,但回包写清这一格实际是什么(item_name/item_id)。
        // 【第 17 条】报错里附近能放的格以前只给世界坐标,/place 却要 dx/dy,得自己换算:现在两样都给,/place 也直接认 x,y 世界格
        public static bool TryStart(PlaceRequest request, out string why)
        {
            why = ""; LastDetail = "";
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null || !p.active || p.dead) { why = "no_player"; return false; }
            if (IsActive || ItemUseCoordinator.IsActive || PlaceAction.IsRunning)
            { why = "hand_busy"; return false; }
            int slot = request.Slot;
            string spec = (request.Item ?? "").Trim();
            if (spec.Length > 0)
            {
                // 鼠标上拿着的那一叠不在背包里,先放回去再找
                PlaceAction.StashMouseItem();
                int want = HttpServerSystem.ResolveItemNamePublic(spec);
                string wantText = want > 0 ? $"{Lang.GetItemNameValue(want)}(id {want})" : spec;
                if (slot >= 0)
                {
                    if (slot >= 58) { why = "slot_out_of_range"; return false; }
                    var at = p.inventory[slot];
                    bool same = at != null && !at.IsAir && (want > 0 ? at.type == want : at.Name == spec);
                    if (!same)
                    {
                        int real = want > 0 ? PlaceAction.FindSlotById(want) : PlaceAction.FindSlotByName(spec);
                        why = "slot_item_mismatch";
                        LastDetail = $"第 {slot} 格是 {Desc(at)},不是 {wantText},没放。槽号会跟着捡东西变"
                            + (real >= 0 ? $";{wantText} 现在在第 {real} 格" : $";背包里也没有 {wantText}")
                            + "。只给 item 别给 slot,就按物品找格";
                        return false;
                    }
                }
                else
                {
                    slot = want > 0 ? PlaceAction.FindSlotById(want) : PlaceAction.FindSlotByName(spec);
                    if (slot < 0)
                    {
                        why = "item_not_in_inventory";
                        LastDetail = want > 0 ? $"背包和快捷栏里没有 {wantText}" : $"认不出 {spec},背包里也没有名字像它的可放置物品;换个叫法或给物品 id";
                        return false;
                    }
                }
            }
            if (slot < 0) { why = "bad_params"; LastDetail = "要给 item(名字或 id)或 slot(背包格号)"; return false; }
            if (slot >= 58) { why = "slot_out_of_range"; return false; }
            var item = p.inventory[slot];
            if (item == null || item.IsAir) { why = "empty_slot"; LastDetail = $"第 {slot} 格是空的"; return false; }
            if (item.createTile < 0) { why = "item_not_placeable"; LastDetail = $"第 {slot} 格是 {Desc(item)},不是能放的方块/家具" + (item.createWall >= 0 ? "(墙用 /place_at)" : ""); return false; }
            if (Dd2.BlockSecondStand(item.createTile, out why)) return false;
            var o = Origin(p);
            long x = request.Absolute ? request.X : (long)o.x + request.Dx;
            long y = request.Absolute ? request.Y : (long)o.y + request.Dy;
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) { why = "out_of_bounds"; return false; }
            _x = (int)x; _y = (int)y; _type = item.createTile; _item = item.type; _itemName = item.Name ?? "";
            _dx = _x - o.x; _dy = _y - o.y;
            if (!Reach.CanPlaceWith(p, _x, _y, item)) { why = "out_of_reach"; LastDetail = $"要放的是 {Desc(item)};" + Reach.ExplainPlace(p, _x, _y, item); return false; }
            Combat.Stop(); // Releases the hand, without changing Combat.Enabled.
            Dodge.YieldForWork();
            if (!AxisLock.Take(Owner, Ax.Use, () => IsActive)) { why = "hand_busy:" + AxisLock.Held(Ax.Use); return false; }
            Active = request;
            _slot = slot;
            DiagLog.Write($"[place] /place {_itemName}(id {_item}) 第 {_slot} 格 → ({_x},{_y}) 相对 dx={_dx},dy={_dy}");
            // 【下限 100 帧】(11-23 联机第八天 鱼 bug 4:熔炉/铁砧/固化机 31/61/81 帧报 placement_timeout,看不出为什么)。
            // ItemUseCoordinator 放置最多挥 3 下或 90 帧就自己判出 occupied/rejected_no_anchor_hint 和附近能放的位置;
            // 调用方给的帧数比它短,这边先超时,说明就丢了。现在至少等它判完
            _elapsed = 0; _limit = Math.Clamp(request.RemainingFrames, 100, 600);
            _outcome = "running"; _reason = ""; _detail = "";
            ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = _x, TargetWy = _y, Slot = _slot, DurationTicks = _limit });
            return true;
        }

        public static void ApplyControls()
        {
            if (!IsActive) return;
            var p = Main.LocalPlayer;
            if (p == null || !p.active || p.dead) { Finish("failed", "player_unavailable"); return; }
            p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlJump = false;
            p.controlUseItem = false;
            if (++_elapsed > _limit)
            {
                // 超时也当场按原版判一次放不上的原因(哪格被占、缺哪格支撑、附近哪能放),一起回给调用方
                string code = ItemUseCoordinator.DiagnoseNow(p, _x, _y);
                _detail = code + (ItemUseCoordinator.Detail.Length > 0 ? ":" + ItemUseCoordinator.Detail : "");
                Finish("failed", "placement_timeout");
                return;
            }
            if (!ItemUseCoordinator.IsActive)
            {
                string result = ItemUseCoordinator.Outcome;
                bool observed = Main.tile[_x, _y].HasTile && Main.tile[_x, _y].TileType == _type;
                if (!observed) _detail = ItemUseCoordinator.Detail ?? "";
                Finish(observed ? result == "already_there" ? "already_there" : "placed" : "failed",
                    observed ? "" : ItemUseCoordinator.Reason.Length > 0 ? ItemUseCoordinator.Reason : result);
                return;
            }
            ItemUseCoordinator.ApplyControls();
        }

        static void Finish(string outcome, string reason)
        {
            ItemUseCoordinator.Stop();
            _outcome = outcome; _reason = reason; Active = null;
            AxisLock.Release(Owner);
        }
        public static void Stop() { if (IsActive) Finish("stopped", "requested"); }
        public override void OnWorldUnload() => Stop();
        public override void Unload() => Stop();
        // item_name/item_id:实际拿去放的那件(11-30 第 6 条);x,y 世界格,dx,dy 是开工那一刻相对人的格(第 17 条)
        public static string StatusJson() => JsonSerializer.Serialize(new
        {
            outcome = _outcome, running = IsActive, reason = _reason, detail = _detail, x = _x, y = _y, dx = _dx, dy = _dy,
            item_name = _itemName, item_id = _item, expected_tile = _type, source_slot = _slot, elapsed_frames = _elapsed,
            placed = _outcome == "placed", already_there = _outcome == "already_there",
            summary = _itemName.Length == 0 ? "" : _outcome switch
            {
                "placed" => $"放下了 {_itemName}(id {_item}) 在 ({_x},{_y})",
                "already_there" => $"({_x},{_y}) 本来就有 {_itemName}",
                "running" => $"正在放 {_itemName}(id {_item}) 到 ({_x},{_y})",
                _ => $"{_itemName}(id {_item}) 没放到 ({_x},{_y}):{_reason}",
            }
        });
	}
}
