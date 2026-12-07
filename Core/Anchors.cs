using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 一格里放东西放不放得住(有没有东西可以"挂")。
	// 放方块和放平台的规矩不一样,调用方按手里拿的料选:
	//   方块:这一格贴着背景墙,或者上下左右有实心砖/平台。斜角不算,草和藤蔓这种一碰就碎的也不算。
	//   平台:周围一圈(含斜角和自己这格)只要有任何砖或背景墙就行,草、藤、树干都算。
	// 岩浆里平台一放就烧没,只能放方块,所以 For() 在岩浆格按方块算。
	public static class Anchors
	{
		static readonly (int dx, int dy)[] Sides = { (0, -1), (0, 1), (-1, 0), (1, 0) };

		static bool Off(int x, int y) => (uint)x >= (uint)Main.maxTilesX || (uint)y >= (uint)Main.maxTilesY;

		public static bool Block(int x, int y)
		{
			if (Off(x, y)) return false;
			if (Main.tile[x, y].WallType != WallID.None) return true;
			foreach (var (dx, dy) in Sides)
				if (Props(x + dx, y + dy)) return true;
			return false;
		}

		// 托得住一块方块的邻居:实心砖,或者只有顶面实心的(平台、桌面)
		static bool Props(int x, int y)
		{
			if (Off(x, y)) return false;
			Tile n = Main.tile[x, y];
			if (!n.HasTile) return false;
			ushort kind = n.TileType;
			return Main.tileSolid[kind] || Main.tileSolidTop[kind];
		}

		public static bool Platform(int x, int y)
		{
			for (int dy = -1; dy <= 1; dy++)
				for (int dx = -1; dx <= 1; dx++)
				{
					if (Off(x + dx, y + dy)) continue;
					Tile n = Main.tile[x + dx, y + dy];
					if (n.HasTile || n.WallType != WallID.None) return true;
				}
			return false;
		}

		public static bool For(int x, int y)
		{
			bool lava = !Off(x, y) && Main.tile[x, y].LiquidAmount > 0 && Main.tile[x, y].LiquidType == LiquidID.Lava;
			return lava ? Block(x, y) : Platform(x, y);
		}
	}
}
