using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;

namespace AiTerra
{
	// 一件东西放不下去时,到底卡在哪一格。
	//
	// 尺寸、原点、锚点一律问原版 TileObjectData,不自己记"桌子 3x2";最终能不能放也让原版 TileObject.CanPlace 拍板,
	// 它是游戏自己的判据,比我们重写一套准。我们只在它说不行之前,按占位逐格找出【第一个】要解决的原因,
	// 好让 Unstick 知道该挖哪格、补哪格。
	public static class PlaceSpot
	{
		// 调用方说缺的地板拿什么补(家具下面缺格时用;让下游自己猜一定猜错)
		public enum Fill { Block, Platform }

		// 原版放置时直接顶掉、不算挡路的两种 tileCut 例外(同原版 TileObject.CanPlace)
		static readonly HashSet<int> CutButSolid = new() { 484, 654 };

		static Item Sample(int itemId)
		{
			var sample = new Item();
			sample.SetDefaults(itemId);
			return sample;
		}

		static bool Refuse(out Blocker why, BlockKind kind, int col, int row, string note)
		{
			why = new Blocker(kind, col, row, note);
			return false;
		}

		static bool Inside(int col, int row) => Predicates.InBounds(col, row);

		// 不给坐标时替调用方挑一格:以原点格为心一圈圈往外找,够得着、放得下的第一格就是。
		// 坐标必须算出来,不能猜:模型报过比自己头顶还高的 y,底下悬空,NoFooting 卡死
		public static bool FindSpot(Player p, int itemId, out int bx, out int by)
		{
			(bx, by) = (0, 0);
			if (p is null) return false;
			int made = Sample(itemId).createTile;
			// 实心方块不挑压着自己身子的格:原版 Collision 判人在里面就不放(11-19 克 bug 8 同类问题)
			bool solidBlock = made >= 0 && Main.tileSolid[made] && !Main.tileSolidTop[made];
			int rings = Player.tileRangeX + p.blockRange + 4;
			foreach (var (gx, gy) in Rings(ActExecutor.OriginCx(p), ActExecutor.OriginCy(p), rings))
			{
				bool usable = Inside(gx, gy) && Reach.CanPlace(p, gx, gy)
					&& !(solidBlock && Predicates.BodyOverlaps(p, gx, gy))
					&& Check(itemId, gx, gy, Fill.Block, out _);
				if (!usable) continue;
				(bx, by) = (gx, gy);
				return true;
			}
			return false;
		}

		// 半径 1..maxR 的方环。每环自上而下逐行,首末两行整行,中间行只有左右两端
		static IEnumerable<(int x, int y)> Rings(int cx, int cy, int maxR)
		{
			for (int ring = 1; ring <= maxR; ring++)
			{
				for (int row = cy - ring; row <= cy + ring; row++)
				{
					bool capRow = System.Math.Abs(row - cy) == ring;
					if (!capRow)
					{
						yield return (cx - ring, row);
						yield return (cx + ring, row);
						continue;
					}
					for (int col = cx - ring; col <= cx + ring; col++) yield return (col, row);
				}
			}
		}

		// 能放吗。不能就给出【第一个】要解决的 Blocker
		public static bool Check(int itemId, int wx, int wy, Fill fill, out Blocker why)
		{
			why = default;
			Item sample = Sample(itemId);
			int made = sample.createTile;
			if (made < 0) return Refuse(out why, BlockKind.Hopeless, wx, wy, $"物品{itemId}不放东西");

			TileObjectData shape = TileObjectData.GetTileData(made, sample.placeStyle);
			if (shape is null) return CheckSingle(made, wx, wy, out why);   // 方块/平台:没有对象数据,单格自己判

			int left = wx - shape.Origin.X, top = wy - shape.Origin.Y;

			// ① 占位里不许有【挡得住的】东西(判据同原版 CanPlace,见 Blocks;不能用 HasTile,
			//    不然站在草地上放工作台会被判成占位里有东西,白派 Unstick 去挖草)。逐列、列内自上而下
			for (int col = left; col < left + shape.Width; col++)
				for (int row = top; row < top + shape.Height; row++)
				{
					if (!Inside(col, row)) return Refuse(out why, BlockKind.Hopeless, col, row, "越界");
					if (Blocks(col, row)) return Refuse(out why, BlockKind.Terrain, col, row, "占位里有东西");
				}

			// ② 底下要整齐的支撑;半砖/斜砖撑不住家具,挖掉重放比垫省事。
			//    火把例外(11-19 联机第五天 克 bug 8:模板右间火把 (3176,463) 后面有墙,只看底下就报 NoFooting(3176,464),
			//    unstick 往屋子半空补方块补不上,3 次放弃):原版火把挂墙、贴左右实心块是另外的 alternate,
			//    挂得住就跳过这条,交给 ③ 原版说了算
			bool hangsOnWall = TileID.Sets.Torch[made] && shape.Width == 1 && shape.Height == 1 && TorchHangs(wx, wy);
			var below = shape.AnchorBottom;
			if (!hangsOnWall && below.tileCount > 0)
			{
				int floorRow = top + shape.Height;
				int firstCol = left + below.checkStart;
				for (int col = firstCol; col < firstCol + below.tileCount; col++)
				{
					if (!Inside(col, floorRow)) return Refuse(out why, BlockKind.Hopeless, col, floorRow, "越界");
					Tile prop = Main.tile[col, floorRow];
					if (!prop.HasTile)
						return Refuse(out why, BlockKind.NoFooting, col, floorRow, fill == Fill.Platform ? "缺支撑:补平台" : "缺支撑:补方块");
					// 非默认形状家具坐不上去:挖掉,下一轮当缺支撑补整块
					if (prop.IsHalfBlock || prop.Slope != SlopeType.Solid)
						return Refuse(out why, BlockKind.Terrain, col, floorRow, "支撑是半砖/斜砖,挖掉重放");
				}
			}

			// ③ 前两条都过了,最后一句交给原版
			if (TileObject.CanPlace(wx, wy, made, sample.placeStyle, 1, out _, onlyCheck: true)) return true;
			return Refuse(out why, BlockKind.Hopeless, wx, wy, "vanilla 说放不了");
		}

		// 火把在 (x,y) 不靠底下也挂得住吗:后面有背景墙,或者左/右是整块实心
		public static bool TorchHangs(int x, int y) =>
			Inside(x, y) && (Main.tile[x, y].WallType > 0 || FullSolid(x - 1, y) || FullSolid(x + 1, y));

		// 整块实心:有砖、没被促动器收起、不是半砖斜坡,而且不是平台也不是家具
		public static bool FullSolid(int x, int y)
		{
			if (!Inside(x, y)) return false;
			Tile cell = Main.tile[x, y];
			bool plainShape = cell.HasTile && !cell.IsActuated && !cell.IsHalfBlock && cell.Slope == SlopeType.Solid;
			ushort kind = cell.TileType;
			return plainShape && Main.tileSolid[kind] && !Main.tileSolidTop[kind] && !Main.tileFrameImportant[kind];
		}

		// 这格挡不挡放置。同原版 CanPlace 那一行:有砖,且不是放置时会被顶掉的(tileCut 的草/藤,CutButSolid 两种除外;
		// 以及 BreakableWhenPlacing)
		public static bool Blocks(int x, int y)
		{
			if (!Inside(x, y)) return true;
			Tile cell = Main.tile[x, y];
			if (!cell.HasTile) return false;
			int kind = cell.TileType;
			if (TileID.Sets.BreakableWhenPlacing[kind]) return false;
			return !Main.tileCut[kind] || CutButSolid.Contains(kind);
		}

		// 方块/平台这类单格的:格子空着,而且贴着东西(没锚点就让上游去造一个)
		static bool CheckSingle(int made, int wx, int wy, out Blocker why)
		{
			why = default;
			if (!Inside(wx, wy)) return Refuse(out why, BlockKind.Hopeless, wx, wy, "越界");
			if (Main.tile[wx, wy].HasTile) return Refuse(out why, BlockKind.Terrain, wx, wy, "格子被占");
			return Anchors.Platform(wx, wy) || Refuse(out why, BlockKind.NoFooting, wx, wy, "四周没锚点");
		}

		// 这件东西放出来占几格(日志、规划用)。不放东西的 (0,0),没有对象数据的单格 (1,1)
		public static (int w, int h) Size(int itemId)
		{
			Item sample = Sample(itemId);
			if (sample.createTile < 0) return (0, 0);
			TileObjectData shape = TileObjectData.GetTileData(sample.createTile, sample.placeStyle);
			return shape is null ? (1, 1) : (shape.Width, shape.Height);
		}
	}
}
