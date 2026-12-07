using System.Collections.Generic;
using Terraria.ID;

namespace AiTerra
{
	// 合成链断了(缺某样材料)时,Unstick 来这里问"这东西去哪弄"。
	// 一个物品可以挂多条来源,按登记顺序逐条试;每条来源自己的前置(买要钱、砍要斧)再递归压回 Unstick 的栈。
	// 目前只登记了必需的;以后从 wiki 查到的来源用 Add 往里加,执行端不用改。
	public enum SourceKind
	{
		Tile = 0,    // 砍/挖某种方块,如 木头<-树
		Chest = 1,   // 翻箱子
		Npc = 2,     // 找 NPC 买
		Enemy = 3,   // 打怪掉落(占位,执行端还没做)
	}

	public struct Source
	{
		public Source(SourceKind k, int id, string note = "")
		{
			(Kind, Id, Note) = (k, id, note ?? string.Empty);
		}

		public string Note;    // 给人看的说明
		public SourceKind Kind;
		public int Id;         // Tile 填 TileID;Npc/Enemy 填 NPCID;Chest 填 0 = 哪个箱子都行

		public override string ToString()
		{
			string tail = string.IsNullOrEmpty(Note) ? "" : " " + Note;
			return Kind + "(" + Id + ")" + tail;
		}
	}

	public static class ItemSource
	{
		// 钱不算物品,单独一个假 id:附近有商人且身上有值钱货就去卖,不然翻箱子
		public const int MoneyPseudoItem = -1;

		static readonly Dictionary<int, List<Source>> _known = Seed();

		static Dictionary<int, List<Source>> Seed()
		{
			var map = new Dictionary<int, List<Source>>();
			void Put(int item, SourceKind kind, int id, string note) => Append(map, item, new Source(kind, id, note));
			Put(ItemID.Wood, SourceKind.Tile, TileID.Trees, "砍树");
			return map;
		}

		static void Append(Dictionary<int, List<Source>> map, int item, Source s)
		{
			if (!map.TryGetValue(item, out var list)) map[item] = list = new List<Source>();
			list.Add(s);
		}

		// 没登记过返回 null(调用方据此判断"不知道去哪弄")
		public static List<Source> For(int itemId) => _known.GetValueOrDefault(itemId);

		public static void Add(int itemId, Source s) => Append(_known, itemId, s);
	}
}
