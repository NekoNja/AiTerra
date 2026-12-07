using Terraria;

namespace AiTerra
{
	// 一件事办不成的【结构化原因】。原语失败时交出这个:reason 字符串是给人看的,代码不能拿它分支,
	// 否则每个失败点都会各写一套补救。
	//
	// 把十几个动作类的失败原因归拢完只剩下面几类,而且它们会互相递归:
	// 缺料 → 去合成 → 缺材料(还是缺料)+ 缺工作台(还是够不着)。补救链不是几百条,是这几条。
	public enum BlockKind
	{
		Terrain = 0,      // 目标格被砖占着 → 挖
		SelfInWay = 1,    // 人自己压着要动的格子 → 挪开
		OutOfReach = 2,   // 手够不着 → 走过去;走不过去先造落脚点
		// 【手够得着,可脚没站上去】。和 OutOfReach 分开是因为救法不一样:那个用 Mode.Reach(够着就算到),
		// 这个得 Mode.Stand(脚真踩在那格)。ReachBoost=8 让手隔 3 行也够得着,拿 Reach 去救"回桥面"
		// 会每帧都报"到了"却一步不动,deck 就这样连转了三圈
		NotStanding = 3,
		// 【脚下有一列挖不动,得换个站位】。往下挖要身子压着的每一列(20px 的身子跨 2~3 列)都挖空才掉得下去,
		// 只要一列是黑曜石(铜镐 35 < 55)就不成立;往旁边挪一格,两列可能都是普通石头。
		// 现场:(1102,742) 左脚下 (1101,743) 是黑曜石,西边一整片都是、东边 1103 起都能挖,
		// 它却没往东挪,往西跑了 8 格再往上砌柱子
		FootColUnmineable = 4,
		NoFooting = 5,    // 没地方站 → 造平台/柱子/桥
		NoItem = 6,       // 背包里没料 → 合成(递归:材料 + 工作台)
		NoTool = 7,       // 没镐/没斧 → 合成工具(递归)
		// 真的无解(出界、材料的材料也弄不到)才允许失败。【岩浆不算无解】:它只让某种做法不成立
		// (平台会烧),换方块或砌柱子照样过得去,那种情况报 NoFooting
		Hopeless = 8
	}

	public struct Blocker
	{
		public BlockKind Kind;
		// 卡在哪一格:挡路时是挡着的格,够不着时是想够的格
		public int Wx;
		public int Wy;
		// NoItem/NoTool:缺的是哪样东西、还缺几个
		public int ItemId, Count;
		// 只写日志,决策不看它
		public string Detail;

		public Blocker(BlockKind kind, int col, int row, string note = "")
		{
			this = default;
			(Kind, Wx, Wy) = (kind, col, row);
			Detail = note ?? "";
		}

		// 缺料/缺工具不对应某一格,坐标留 0
		public static Blocker Item(int id, int amount, string note = "")
			=> new Blocker(BlockKind.NoItem, 0, 0, note) { ItemId = id, Count = amount };

		public static Blocker Tool(int id, string note = "")
			=> new Blocker(BlockKind.NoTool, 0, 0, note) { ItemId = id, Count = 1 };

		public override string ToString()
		{
			string at = ItemId == 0 ? $"({Wx},{Wy})" : $"物品{ItemId}x{Count}";
			string tail = string.IsNullOrEmpty(Detail) ? "" : " " + Detail;
			return Kind + at + tail;
		}
	}
}
