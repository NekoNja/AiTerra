using System;
using Terraria;

namespace AiTerra
{
	// 翻背包的几样小查询(数个数、找第一格、挑镐力/斧力/锤力最大的那格)。以前 Actions 下十几个文件各抄一份,口径散了容易漏。
	// 统一口径(调用方原来都是这样数的,别改):
	//   · 只看 p.inventory 的前 slots 格;默认 58 = 快捷栏 0~9 + 主背包 10~49 + 钱 50~53 + 弹药 54~57,传 50 就不含钱/弹药格;
	//   · 鼠标上拎着的(inventory[58] / Main.mouseItem)、存钱罐、虚空袋一律不算 —— 要算的地方自己另加;
	//   · null 和 IsAir(type 0 或 stack<=0)当空格;
	//   · 挑"最大"时按格号从小到大,只有严格更大才换,平手留格号小的;力是 0 的不算工具。
	internal static class PackScan
	{
		public const int AllSlots = 58;

		public enum Tool { Pick, Axe, Hammer }

		// 前 slots 格的视图(不分配);人没了给空视图
		static ReadOnlySpan<Item> Bag(Player p, int slots)
		{
			Item[] inv = p?.inventory;
			return inv == null ? ReadOnlySpan<Item>.Empty : inv.AsSpan(0, Math.Min(slots, inv.Length));
		}

		static int Power(Item it, Tool tool) => tool switch
		{
			Tool.Pick => it.pick,
			Tool.Axe => it.axe,
			_ => it.hammer,
		};

		// type 这种东西一共多少个。favorites=false 时收藏格不算
		public static int Count(Player p, int type, int slots = AllSlots, bool favorites = true)
		{
			int total = 0;
			foreach (Item it in Bag(p, slots))
			{
				if (it is null || it.IsAir || it.type != type) continue;
				if (favorites || !it.favorited) total += it.stack;
			}
			return total;
		}

		// 第一格满足 match 的格号,没有 -1(空格不会交给 match)
		public static int Find(Player p, Func<Item, bool> match, int slots = AllSlots)
		{
			ReadOnlySpan<Item> bag = Bag(p, slots);
			for (int s = 0; s < bag.Length; s++)
				if (bag[s] is { IsAir: false } it && match(it)) return s;
			return -1;
		}

		public static int Find(Player p, int type, int slots = AllSlots) => Find(p, it => it.type == type, slots);

		public static bool Has(Player p, Func<Item, bool> match, int slots = AllSlots) => Find(p, match, slots) >= 0;

		// 第一格满足 match 的那件东西本身,没有 null
		public static Item First(Player p, Func<Item, bool> match, int slots = AllSlots)
		{
			int s = Find(p, match, slots);
			return s < 0 ? null : p.inventory[s];
		}

		// 某种力最大的工具在哪一格,没有 -1
		public static int Strongest(Player p, Tool tool, int slots = AllSlots)
		{
			ReadOnlySpan<Item> bag = Bag(p, slots);
			int at = -1, top = 0;
			for (int s = 0; s < bag.Length; s++)
			{
				Item it = bag[s];
				int pw = it is null || it.IsAir ? 0 : Power(it, tool);
				if (pw <= top) continue;
				top = pw;
				at = s;
			}
			return at;
		}

		// 最大的那个力值本身,没有这种工具给 0
		public static int TopPower(Player p, Tool tool, int slots = AllSlots)
		{
			int s = Strongest(p, tool, slots);
			return s < 0 ? 0 : Power(p.inventory[s], tool);
		}
	}
}
