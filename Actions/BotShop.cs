using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

public static class BotShop
{
    public readonly record struct SettleResult(int Moved, int Remaining, string Why);
    public readonly record struct BuyResult(int Bought, int Stored, int Unsettled, string Why);

    // Matches the rectangle used by Player.Update to keep NPC chat open.
    public static bool InTalkRange(Player player, NPC npc)
    {
        int rx = Player.tileRangeX * 16, ry = Player.tileRangeY * 16;
        var range = new Rectangle(
            (int)(player.position.X + player.width / 2 - rx),
            (int)(player.position.Y + player.height / 2 - ry),
            rx * 2, ry * 2);
        return range.Intersects(npc.Hitbox);
    }

    // A snapshot only: NPC movement or another UI action can invalidate it later.
    public static string Why = "";
    public static bool IsOpen(int expectedNpcWho = -1)
    {
        Why = "";
        if (Main.gameMenu) { Why = "game_menu"; return false; }
        if (Main.dedServ) { Why = "server"; return false; }
        if (Main.instance == null) { Why = "no_instance"; return false; }
        if (!Main.playerInventory) { Why = "inventory_closed"; return false; }
        if (Main.npcShop <= 0) { Why = "npc_shop_index_" + Main.npcShop; return false; }
        if (Main.npcShop >= Main.instance.shop.Length) { Why = "shop_index_oob"; return false; }
        if (Main.instance.shop[Main.npcShop] == null) { Why = "shop_null"; return false; }

        Player p = Main.LocalPlayer;
        if (!p.active) { Why = "player_inactive"; return false; }
        if (p.dead) { Why = "player_dead"; return false; }
        if (p.chest != -1) { Why = "chest_open"; return false; }
        if (p.tileEntityAnchor.InUse) { Why = "anchor_in_use"; return false; }
        if ((uint)p.talkNPC >= (uint)Main.maxNPCs) { Why = "talk_npc_" + p.talkNPC; return false; }
        if (expectedNpcWho >= 0 && p.talkNPC != expectedNpcWho) { Why = "wrong_npc_" + p.talkNPC; return false; }

        NPC npc = Main.npc[p.talkNPC];
        if (!npc.active) { Why = "npc_inactive"; return false; }
        if (!InTalkRange(p, npc)) { Why = "out_of_range"; return false; }
        return true;
    }

    // Run on the game thread. npcWho is Main.npc's index, not an NPC type.
    // shopName is the registered short name; most shops use "Shop".
    public static bool Open(int npcWho, string shopName = "Shop")
    {
        if (Main.gameMenu || Main.dedServ || (uint)npcWho >= (uint)Main.maxNPCs)
            return false;

        Player p = Main.LocalPlayer;
        NPC npc = Main.npc[npcWho];
        if (!p.active || p.dead || !npc.active || !InTalkRange(p, npc))
            return false;

        string fullName = NPCShopDatabase.GetShopName(npc.type, shopName);
        if (!NPCShopDatabase.TryGetNPCShop(fullName, out _))
            return false;

        Main.CancelHairWindow();
        Main.InGuideCraftMenu = Main.InReforgeMenu = false;
        p.chest = -1;
        p.sign = -1;
        p.tileEntityAnchor.Clear();
        p.SetTalkNPC(npcWho); // Also computes currentShoppingSettings.
        if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) NetMessage.SendData(Terraria.ID.MessageID.SyncTalkNPC, number:p.whoAmI);
        Main.npcChatText = "";
        Main.npcChatCornerItem = 0;
        AiTerra.InventoryUi.Open();
        Main.recBigList = false;
        Main.stackSplit = 9999;
        Main.SetNPCShopIndex(1);
        Main.instance.shop[1].SetupShop(fullName, npc);
        return IsOpen(npcWho);
    }

    // One normal-click purchase, delivered to the cursor like vanilla.
    public static bool BuyOne(int itemType) => BuyOne(itemType, out _);

    public static bool BuyOne(int itemType, out string why)
    {
        why = "shop_closed_or_out_of_range";
        if (!IsOpen())
            return false;

        Player p = Main.LocalPlayer;
        NPC npc = p.TalkNPC;
        Item[] shop = Main.instance.shop[Main.npcShop].item;
        Item offer = Array.Find(shop, i => i != null && !i.IsAir && i.type == itemType);
        why = "item_not_sold";
        if (offer == null)
            return false;
        why = "buy_hook_rejected";
        if (!PlayerLoader.CanBuyItem(p, npc, shop, offer))
            return false;

        Item mouse = Main.mouseItem;
        why = "cursor_incompatible_or_full";
        if (!mouse.IsAir && (mouse.type != offer.type || mouse.netID != offer.netID ||
            !ItemLoader.CanStack(mouse, offer) || mouse.stack >= mouse.maxStack))
            return false;

        p.GetItemExpectedPrice(offer, out _, out long price);
        bool payCoins = offer.shopSpecialCurrency == -1;
        why = "payment_failed";
        if (!p.BuyItem(price, offer.shopSpecialCurrency))
            return false;

        Item bought = offer.Clone();
        bought.stack = 1;
        bought.buyOnce = bought.isAShopItem = false;
        if (bought.shopSpecialCurrency != -1) {
            bought.shopSpecialCurrency = -1;
            bought.shopCustomPrice = null;
        }
        bought.OnCreated(new BuyItemCreationContext(mouse, npc));
        if (mouse.IsAir)
            Main.mouseItem = bought;
        else
            ItemLoader.StackItems(mouse, offer, out _, infiniteSource: true, numToTransfer: 1);

        if (!offer.buyOnce)
            Main.shopSellbackHelper.Add(offer);
        else if (--offer.stack <= 0)
            offer.TurnToAir();

        PlayerLoader.PostBuyItem(p, npc, shop, Main.mouseItem);
        // 头顶显示(11-18 主播):连买几个合成一行,带合计花了多少
        AiTerra.ActionTags.Count("购买", bought.type, 1, bought.Name);
        if (payCoins) AiTerra.ActionTags.Money("花", price);
        why = "bought";
        return true;
    }

    // Explicitly settles WHATEVER is currently held, even if no shop is open.
    // Call this as one uninterrupted action on the game thread.
    public static SettleResult Settle()
    {
        int before = Main.mouseItem.IsAir ? 0 : Main.mouseItem.stack;
        if (Main.gameMenu || Main.dedServ)
            return new SettleResult(0, before, "not_in_game");

        Player p = Main.LocalPlayer;
        if (!p.active || p.dead)
            return new SettleResult(0, before, "player_unavailable");

        if (before == 0)
            return new SettleResult(0, 0, "settled");

        // GetItem can store the actual input instance in the inventory.
        // Do NOT TurnToAir() the old mouse item after this call.
        Main.mouseItem = p.GetItem(p.whoAmI, Main.mouseItem,
            GetItemSettings.InventoryEntityToPlayerInventorySettings);
        p.inventory[58] = Main.mouseItem.Clone(); // Vanilla's cursor mirror is a clone.

        int remaining = Main.mouseItem.IsAir ? 0 : Main.mouseItem.stack;
        if (remaining > 0)
            Main.playerInventory = true; // Avoid a closed-inventory drop on the next update.
        return new SettleResult(before - remaining, remaining,
            remaining == 0 ? "settled" : "bag_remainder");
    }

    // Agent endpoint: pass toBag:true by default in the HTTP handler.
    // The existing two-argument Buy below keeps its original cursor behavior.
    public static BuyResult Buy(int itemType, int count, bool toBag)
    {
        if (count <= 0)
            return new BuyResult(0, 0, 0, "invalid_count");
        if (!IsOpen())
            return new BuyResult(0, 0, 0, "shop_closed_or_out_of_range");
        if (toBag && !Main.mouseItem.IsAir)
            return new BuyResult(0, 0, 0, "cursor_occupied");

        int bought = 0, stored = 0, unsettled = 0;
        string why = "bought";
        while (bought < count) {
            if (!BuyOne(itemType, out why))
                break;

            bought++;
            if (!toBag) {
                unsettled++;
                continue;
            }

            SettleResult result = Settle();
            stored += result.Moved;
            unsettled = result.Remaining;
            if (unsettled > 0 || result.Why != "settled") {
                why = result.Why;
                break;
            }
        }

        return new BuyResult(bought, stored, unsettled, why);
    }

    // Route agent-controlled shop/inventory closing through this method.
    // This does not intercept a human pressing Escape or other mods closing UI.
    public static bool TryClose(out SettleResult settlement)
    {
        settlement = Settle();
        if (settlement.Why != "settled")
            return false;

        Main.SetNPCShopIndex(0);
        Main.LocalPlayer.SetTalkNPC(-1);
        if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) NetMessage.SendData(Terraria.ID.MessageID.SyncTalkNPC, number:Main.myPlayer);
        Main.npcChatText = "";
        Main.npcChatCornerItem = 0;
        AiTerra.InventoryUi.Close();
        return true;
    }

    // Partial completion is intentional: funds, stock and cursor capacity can stop it.
    public static int Buy(int itemType, int count)
    {
        int bought = 0;
        while (bought < count && BuyOne(itemType))
            bought++;
        return bought;
    }
}
