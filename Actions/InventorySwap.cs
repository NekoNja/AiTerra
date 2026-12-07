using System.Text.Json.Nodes;
using Terraria;
using Terraria.ID;

namespace AiTerra;

// 背包两格对调(换武器、借火把都走这里)。联机客户端换完要把两格的装备同步出去,否则服务器和别人看到的还是旧手持
public static class InventorySwap
{
    static JsonObject Describe(Item it)
    {
        var o = new JsonObject();
        o["type"] = it.type;
        o["prefix"] = it.prefix;
        o["stack"] = it.stack;
        o["name"] = it.Name;
        return o;
    }

    static JsonObject Pair(Item[] inv, int a, int b) => new() { ["src"] = Describe(inv[a]), ["dst"] = Describe(inv[b]) };

    public static JsonObject SwapSlots(int src, int dst)
    {
        Player me = Main.LocalPlayer;
        Item[] inv = me.inventory;
        bool InRange(int i) => i >= 0 && i < inv.Length;
        if (src == dst || !InRange(src) || !InRange(dst))
            return new JsonObject { ["error"] = "invalid_inventory_slots" };

        JsonObject before = Pair(inv, src, dst);
        Item moving = inv[src];
        inv[src] = inv[dst];
        inv[dst] = moving;

        if (Main.netMode == NetmodeID.MultiplayerClient)
            foreach (int slot in new[] { src, dst })
                NetMessage.SendData(MessageID.SyncEquipment, number: me.whoAmI, number2: slot);

        var result = new JsonObject();
        result["ok"] = true;
        result["src"] = src;
        result["dst"] = dst;
        result["before"] = before;
        result["after"] = Pair(inv, src, dst);
        return result;
    }
}
