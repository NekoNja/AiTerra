using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 几个工序共用的单格问句(绳、平台、树干、某种液体)。越界一律答"没有",界线用 Predicates.InBounds 那一套
	public static class TileAsk
	{
		// 界内且有方块:把方块种类交出来
		static bool Block(int x, int y, out int type)
		{
			type = -1;
			if (!Predicates.InBounds(x, y)) return false;
			Tile here = Main.tile[x, y];
			if (!here.HasTile) return false;
			type = here.TileType;
			return true;
		}

		public static bool Rope(int x, int y) => Block(x, y, out int k) && Main.tileRope[k];

		// 任何一种平台(TileID.Sets.Platforms;不是 tileSolidTop,桌子柜子不算)
		public static bool Platform(int x, int y) => Block(x, y, out int k) && TileID.Sets.Platforms[k];

		// 树干(含棕榈树,口径见 Predicates.IsTreeTrunk)
		public static bool Trunk(int x, int y) => Block(x, y, out int k) && Predicates.IsTreeTrunk(k);

		// 这格有没有某种液体,一滴也算
		public static bool Liquid(int x, int y, int liquidType)
		{
			if (!Predicates.InBounds(x, y)) return false;
			Tile here = Main.tile[x, y];
			return here.LiquidAmount > 0 && here.LiquidType == liquidType;
		}
	}
}
