using System;
using System.Collections.Generic;
using Terraria;

namespace AiTerra
{
	// 背包查询的公用小工具。各个工序都要问"身上有几个""最好的镐在哪格""第一桶水在哪格",
	// 口径统一在这里:只翻 p.inventory 的前 limit 格(默认 58 = 快捷栏 + 主背包 + 钱币 + 弹药),
	// 鼠标上拎着的不算;null、type 0、stack 0 的空格一律跳过(Item.IsAir)。收藏不收藏这里不管,要排除的由调用方在条件里写。
	// 要算鼠标上那件的去用 Predicates.Have。
	public static class Pockets
	{
		public const int Bag = 58;

		static bool Holds(Item it) => it is { IsAir: false };

		// 某种物品一共几个
		public static int Count(Player p, int type) => Sum(p, it => it.type == type);

		// 满足条件的物品一共几个(按 stack 加)
		public static int Sum(Player p, Func<Item, bool> which, int limit = Bag)
		{
			Item[] inv = p.inventory;
			int end = Math.Min(limit, inv.Length), total = 0;
			for (int s = 0; s < end; s++)
				if (Holds(inv[s]) && which(inv[s])) total += inv[s].stack;
			return total;
		}

		// 满足条件的第一格(格号从小到大);没有 = -1
		public static int First(Player p, Func<Item, bool> which, int limit = Bag)
		{
			Item[] inv = p.inventory;
			int end = Math.Min(limit, inv.Length);
			for (int s = 0; s < end; s++)
				if (Holds(inv[s]) && which(inv[s])) return s;
			return -1;
		}

		// 按 power 挑最强的一格:必须严格大于 0,一样强的留格号小的。一件都没有 → (-1, 0)
		public static (int slot, int power) Strongest(Player p, Func<Item, int> power, int limit = Bag)
		{
			Item[] inv = p.inventory;
			int end = Math.Min(limit, inv.Length);
			(int slot, int power) top = (-1, 0);
			for (int s = 0; s < end; s++)
			{
				if (!Holds(inv[s])) continue;
				int v = power(inv[s]);
				if (v > top.power) top = (s, v);
			}
			return top;
		}

		// 满足条件的物品按物品 id 合计;字典按"第一次出现的格号"排序(挑最多的那种时同数先出现的赢)
		public static int Tally(Player p, Func<Item, bool> which, out Dictionary<int, int> byType, int limit = Bag)
		{
			var map = new Dictionary<int, int>();
			int total = 0;
			Item[] inv = p.inventory;
			int end = Math.Min(limit, inv.Length);
			for (int s = 0; s < end; s++)
			{
				Item it = inv[s];
				if (!Holds(it) || !which(it)) continue;
				map.TryGetValue(it.type, out int had);
				map[it.type] = had + it.stack;
				total += it.stack;
			}
			byType = map;
			return total;
		}

		// Tally 出来的表里数量最多的 id(要严格大于 0;同数取先出现的);空表 = -1
		public static int Most(Dictionary<int, int> byType, out int amount)
		{
			int pick = -1;
			amount = 0;
			foreach (var (id, n) in byType)
				if (n > amount) (pick, amount) = (id, n);
			return pick;
		}
	}
}
