using Terraria;

namespace AiTerra
{
	// 一格(按"人脚站在这格"来看)归哪一类。全项目只认这一份。
	//
	// 当初"能不能站"有四份互相打架的实现:有的不把平台当站位,有的只查两行岩浆,有的查满三行却不查岩浆,
	// 再加上到处散落的平台锚点、落地判定、岩浆上空判定。同一个坑换条路就换个表现,根子在这。
	public enum Cell
	{
		Lava = 0,    // 身子三行或脚下有岩浆:不通,不给价
		Stand = 1,   // 格子空着、脚下踩得住,现在就能站
		Build = 2,   // 格子空着、脚下悬空,但旁边挂得住,补一块就能站
		Pillar = 3,  // 挂不住,只能从下面砌柱子上来。仍然算通,只是最贵
		Solid = 4    // 身子位置被砖占着,得先挖。挖的价看 DigTable,不在这四档通行价里
	}

	public static class CellKind
	{
		// 除了岩浆都能过,只是价钱不同
		public static bool Passable(int x, int y) => Cell.Lava != Of(x, y);

		// 不用造任何东西就能站
		public static bool Stands(int x, int y) => Of(x, y) is Cell.Stand;

		// 造完落脚点能站(包括现在就能站的);岩浆和实心不算
		public static bool CanStandAfterBuild(int x, int y) => Of(x, y) is Cell.Stand or Cell.Build or Cell.Pillar;

		public const int BodyRows = 3;   // 人 42px 高,占 3 行

		// 出界一律当实心
		public static Cell Of(int x, int y) => Predicates.InBounds(x, y) ? Classify(x, y) : Cell.Solid;

		static Cell Classify(int x, int y)
		{
			int head = y - (BodyRows - 1);

			// 岩浆压过一切:碰一下就得重来。身子三行加脚下那行都查,站在岩浆面上和泡在里面一样
			for (int row = y + 1; row >= head; row--)
				if (Predicates.IsLava(x, row)) return Cell.Lava;

			// 身子三行里有任何能踩的砖(实心块,或者平台/桌面这种顶面砖)都算被占:
			// 平台那格人钻不进去(站的是它上面一格)。漏掉这条,叠起来的平台会被当成能站,
			// 人既穿不下去也站不住,平台梯死循环就是这么来的
			for (int row = head; row <= y; row++)
				if (Predicates.IsGround(x, row)) return Cell.Solid;

			// 脚下踩得住就是现成的站位;否则看能不能挂住一块。
			// 能不能挂住要看用什么料:岩浆格只能放方块(平台会烧掉),方块的挂法比平台严,Anchors.For 已按这个分
			bool footing = Predicates.IsGround(x, y + 1);
			if (footing) return Cell.Stand;
			bool anchored = Anchors.For(x, y);
			return anchored ? Cell.Build : Cell.Pillar;
		}
	}
}
