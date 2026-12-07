using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Terraria;

namespace AiTerra
{
	// 只把狩猎优先级那套掉落表反查(Jev/Fight/HuntPriority.cs 的 HuntMode.DroppersOf,Main.ItemDropsDB,和图鉴同一份)开给别处用,不改它
	public static partial class HuntMode
	{
		public static List<(int npc, float rate)> DroppersOfPublic(int item) => DroppersOf(item);
	}

	// 【挖不出来的东西指到打怪】(12-04 #46:毒刺 209 是打丛林怪(黄蜂)掉的,/mine_item 只回 not_in_table,不说该怎么弄)。
	// /mine_item 认得物品、但挖格表里没有(MineTable.ForItem 为空)时:掉落表里有怪掉它,就回 hint「这东西靠打怪掉,用 /hunt want_items」+ 掉它的怪(按掉率排,最多 8 个)
	public static class ItemDropHint
	{
		const int MaxNpcs = 8;

		// 没有怪掉返回 null
		public static (string hint, string droppersJson)? ForItem(int item)
		{
			if (item <= 0) return null;
			List<(int npc, float rate)> by;
			try { by = HuntMode.DroppersOfPublic(item); }
			catch (System.Exception e) { DiagLog.Write("[mine] 掉落表反查失败:" + e.Message); return null; }
			if (by == null || by.Count == 0) return null;
			// 同名的怪(各种颜色的同一种)合并,取最大掉率
			var top = by.GroupBy(b => Lang.GetNPCNameValue(b.npc) ?? b.npc.ToString())
				.Select(g => (name: g.Key, npc: g.OrderByDescending(b => b.rate).First().npc, rate: g.Max(b => b.rate)))
				.OrderByDescending(x => x.rate).Take(MaxNpcs).ToList();
			string itemName = Lang.GetItemNameValue(item);
			string list = string.Join("、", top.Select(t => $"{t.name}({(t.rate * 100f).ToString("0.##", CultureInfo.InvariantCulture)}%)"));
			string hint = $"{itemName} 不是挖出来的,靠打怪掉,用 /hunt {{\"want_items\":[\"{itemName}\"]}}(会先打掉它的怪)。掉它的怪:{list}";
			string json = "[" + string.Join(",", top.Select(t => "{\"npc\":\"" + HttpServerSystem.JsonEscPublic(t.name) + "\",\"type\":" + t.npc
				+ ",\"rate\":" + t.rate.ToString("0.####", CultureInfo.InvariantCulture) + "}")) + "]";
			return (hint, json);
		}
	}
}
