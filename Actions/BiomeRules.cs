using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【群系判定规则】(11-18 主播:"放物块人为造指定生物群系",先核对原版,别凭印象)。
	// 全部照 1.4.4 / tML 的 IL 抄(读法见记忆 reading-tml-internals),每条都标了出处:
	//   扫描框   SceneMetrics.ScanAndExportToMain:以玩家 Center 所在格为中心,宽 Main.buffScanAreaWidth、高 buffScanAreaHeight
	//            (运行时读,1080p 下约 169×124 格),ClampToWorld。只数 HasTile 的格;空格只数液体
	//            isDesertBiomeSand 的沙子在 WorldGen.oceanDepths(海里)不算
	//   权重     TileLoader.RecountTiles:每种方块的个数 × TileID.Sets.{Hallow,Snow,Mushroom,Sand,Dungeon,Corrupt,Crimson,Jungle}Biome[type]
	//            (int 表,运行时读;remix 世界换 Remix* 三张)
	//   抵消     ExportTileCountsToMain:先各自 <0 归 0,然后
	//              神圣 = 神圣 - 腐化 - 猩红,腐化 = 腐化 - 神圣(原值),猩红 = 猩红 - 神圣(原值),再 <0 归 0
	//            腐化和猩红【不】互相抵消,只各自被神圣抵消
	//   阈值     SceneMetrics..cctor:腐化 300、猩红 300、神圣 125、丛林 140、雪 1500、沙漠 1500、蘑菇 100、微光液体 300、陨石 75
	//            判定都是 count >= 阈值(get_EnoughTilesForX:!(count < thr))
	//   Zone     Player.UpdateBiomes:ZoneCorrupt/Crimson/Hallow/Snow/Desert/Glowshroom = 上面的 Enough;ZoneJungle 还要在地狱层以上;
	//            ZoneUndergroundDesert = ZoneDesert && 人 Center 那格有背景墙 && 墙在 WallID.Sets.Conversion.Sandstone 或 HardenedSand
	//            && Center.Y(像素)> worldSurface(格)—— 原版拿像素比格数,几乎总成立,所以地表站在沙岩墙前也算地下沙漠
	//   扩散     WorldGen.hardUpdateWorld → SpreadInfectionToNearbyTile(x, y, 1, 3):困难模式随机挑 ±3 格内一格,TileID.Sets.Infectable 才传;
	//            附近有叶绿矿不传;打完世纪之花减半;WorldGen.AllowedToSpreadInfections=false 不传。隔离带 = 3 格不可传染的东西(空气/木头/砖)
	//   溶液     WorldGen.Convert:紫(1)/红(4) 转 石/丛林草/草/冰/沙/硬化沙/沙岩/荆棘;蓝(2) 转 石/高尔夫草/草/冰/沙/硬化沙/沙岩/荆棘(不转丛林草);
	//            深蓝(3) 只转丛林草 60 → 蘑菇草 70(和对应的墙)
	public static class BiomeRules
	{
		public enum C { Corrupt, Crimson, Hallow, Snow, Desert, Jungle, Mushroom }
		public const int N = 7;
		public static readonly string[] Names = { "腐化", "猩红", "神圣", "雪地", "沙漠", "丛林", "发光蘑菇" };
		public static readonly string[] Keys = { "corrupt", "crimson", "hallow", "snow", "desert", "jungle", "mushroom" };
		public static readonly string[] ZoneNames = { "ZoneCorrupt", "ZoneCrimson", "ZoneHallow", "ZoneSnow", "ZoneDesert", "ZoneJungle", "ZoneGlowshroom" };

		public static int Threshold(C c) => c switch
		{
			C.Corrupt => SceneMetrics.CorruptionTileThreshold,
			C.Crimson => SceneMetrics.CrimsonTileThreshold,
			C.Hallow => SceneMetrics.HallowTileThreshold,
			C.Snow => SceneMetrics.SnowTileThreshold,
			C.Desert => SceneMetrics.DesertTileThreshold,
			C.Jungle => SceneMetrics.JungleTileThreshold,
			_ => SceneMetrics.MushroomTileThreshold,
		};

		public static int[] Weights(C c) => c switch
		{
			C.Corrupt => Main.remixWorld ? TileID.Sets.RemixCorruptBiome : TileID.Sets.CorruptBiome,
			C.Crimson => Main.remixWorld ? TileID.Sets.RemixCrimsonBiome : TileID.Sets.CrimsonBiome,
			C.Hallow => TileID.Sets.HallowBiome,
			C.Snow => TileID.Sets.SnowBiome,
			C.Desert => TileID.Sets.SandBiome,
			C.Jungle => Main.remixWorld ? TileID.Sets.RemixJungleBiome : TileID.Sets.JungleBiome,
			_ => TileID.Sets.MushroomBiome,
		};

		public static int W(C c, int type)
		{
			var a = Weights(c);
			return type >= 0 && type < a.Length ? a[type] : 0;
		}

		// 天然地面方块(土/草/石/沙/泥/雪/冰/黏土/泥沙/雪泥/灰烬和它们的邪恶神圣版):人造群系只换这些,
		// 房子地板、木头、砖、矿石、平台、家具一律不碰
		public static bool Natural(int type)
		{
			if (type < 0 || type >= TileID.Count) return false;
			var cv = TileID.Sets.Conversion.Grass;
			if (TileID.Sets.Conversion.Grass[type] || TileID.Sets.Conversion.Stone[type] || TileID.Sets.Conversion.Sand[type]
				|| TileID.Sets.Conversion.Ice[type] || TileID.Sets.Conversion.Sandstone[type] || TileID.Sets.Conversion.HardenedSand[type]
				|| TileID.Sets.Conversion.JungleGrass[type] || TileID.Sets.Conversion.MushroomGrass[type] || TileID.Sets.Conversion.Dirt[type]
				|| TileID.Sets.Conversion.Snow[type] || TileID.Sets.Conversion.GolfGrass[type] || TileID.Sets.Conversion.Moss[type])
				return true;
			return type is TileID.Mud or TileID.ClayBlock or TileID.Silt or TileID.Slush or TileID.Ash or TileID.AshGrass;
		}

		// 草块底下是什么方块(挖草块掉的就是它)。原版物块替换不让把草换成它自己的底块(11-19 实测:泥块换不了猩红丛林草,一下都不挥)
		public static int GrassBase(int type)
		{
			if (type < 0 || type >= TileID.Count) return -1;
			if (TileID.Sets.Conversion.JungleGrass[type] || TileID.Sets.Conversion.MushroomGrass[type]) return TileID.Mud;
			if (TileID.Sets.Conversion.Grass[type] || TileID.Sets.Conversion.GolfGrass[type]) return TileID.Dirt;
			if (type == TileID.AshGrass) return TileID.Ash;
			return -1;
		}

		public static bool Counts(int type)
		{
			for (int i = 0; i < N; i++) if (W((C)i, type) != 0) return true;
			return false;
		}

		public static Rectangle ScanRect(int cx, int cy)
		{
			int w = Main.buffScanAreaWidth, h = Main.buffScanAreaHeight;
			return Terraria.WorldBuilding.WorldUtils.ClampToWorld(new Rectangle(cx - w / 2, cy - h / 2, w, h));
		}

		// 一格对各群系的原始计数(海里的沙子不算)
		public static void AddTile(int[] raw, int x, int y, int type, int sign = 1)
		{
			if (type < 0) return;
			if (TileID.Sets.isDesertBiomeSand[type] && WorldGen.oceanDepths(x, y)) return;
			for (int i = 0; i < N; i++) raw[i] += sign * W((C)i, type);
		}

		public static int[] RawAt(int cx, int cy)
		{
			var raw = new int[N];
			var r = ScanRect(cx, cy);
			for (int x = r.Left; x < r.Right; x++)
				for (int y = r.Top; y < r.Bottom; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile) continue;
					AddTile(raw, x, y, t.TileType);
				}
			return raw;
		}

		// ExportTileCountsToMain 的抵消
		public static int[] NetOf(int[] raw)
		{
			var n = new int[N];
			for (int i = 0; i < N; i++) n[i] = Math.Max(0, raw[i]);
			int h = n[(int)C.Hallow], e = n[(int)C.Corrupt], b = n[(int)C.Crimson];
			n[(int)C.Hallow] = Math.Max(0, h - e - b);
			n[(int)C.Corrupt] = Math.Max(0, e - h);
			n[(int)C.Crimson] = Math.Max(0, b - h);
			return n;
		}

		// 算缺口用:和 NetOf 一样抵消,但【不归 0】。神圣 -400 说明要先顶掉 400 格邪恶,归 0 以后就看不出来了
		public static int[] SignedNet(int[] raw)
		{
			var n = new int[N];
			for (int i = 0; i < N; i++) n[i] = Math.Max(0, raw[i]);
			int h = n[(int)C.Hallow], e = n[(int)C.Corrupt], b = n[(int)C.Crimson];
			n[(int)C.Hallow] = h - e - b;
			n[(int)C.Corrupt] = e - h;
			n[(int)C.Crimson] = b - h;
			return n;
		}

		// 人站在这里时 Center 所在格。站在地表 s 行上(脚踩 s 行):人占 s-3..s-1,Center 在 s-2 行
		public static int CenterRowForGround(int s) => s - 2;

		// 实际游戏里的数(只对 LocalPlayer 当前位置有意义)
		public static int[] LiveNet()
		{
			var m = Main.SceneMetrics;
			return new[] { m.EvilTileCount, m.BloodTileCount, m.HolyTileCount, m.SnowTileCount, m.SandTileCount, m.JungleTileCount, m.MushroomTileCount };
		}

		public static bool[] LiveZones(Player p) => new[] { p.ZoneCorrupt, p.ZoneCrimson, p.ZoneHallow, p.ZoneSnow, p.ZoneDesert, p.ZoneJungle, p.ZoneGlowshroom };

		public static bool UgDesertWall(int wall) => wall > 0 && wall < WallID.Sets.Conversion.Sandstone.Length
			&& (WallID.Sets.Conversion.Sandstone[wall] || WallID.Sets.Conversion.HardenedSand[wall]);

		// —— 环境改造枪喷完变成什么(照 WorldGen.Convert 的族)——
		// into:Corrupt/Crimson/Hallow。返回 -1 = 这种喷雾不转它
		public static int Converted(int type, C into)
		{
			if (type < 0) return -1;
			var cv = TileID.Sets.Conversion.Grass;
			int k = into == C.Corrupt ? 0 : into == C.Crimson ? 1 : into == C.Hallow ? 2 : -1;
			if (k < 0) return -1;
			int Pick(int a, int b, int c) => k == 0 ? a : k == 1 ? b : c;
			int r = -1;
			if (TileID.Sets.Conversion.Grass[type]) r = Pick(TileID.CorruptGrass, TileID.CrimsonGrass, TileID.HallowedGrass);
			else if (TileID.Sets.Conversion.Stone[type]) r = Pick(TileID.Ebonstone, TileID.Crimstone, TileID.Pearlstone);
			else if (TileID.Sets.Conversion.Sand[type]) r = Pick(TileID.Ebonsand, TileID.Crimsand, TileID.Pearlsand);
			else if (TileID.Sets.Conversion.Ice[type]) r = Pick(TileID.CorruptIce, TileID.FleshIce, TileID.HallowedIce);
			else if (TileID.Sets.Conversion.Sandstone[type]) r = Pick(TileID.CorruptSandstone, TileID.CrimsonSandstone, TileID.HallowSandstone);
			else if (TileID.Sets.Conversion.HardenedSand[type]) r = Pick(TileID.CorruptHardenedSand, TileID.CrimsonHardenedSand, TileID.HallowHardenedSand);
			else if (TileID.Sets.Conversion.JungleGrass[type] && into != C.Hallow) r = Pick(TileID.CorruptJungleGrass, TileID.CrimsonJungleGrass, -1);
			return r == type ? -1 : r;
		}

		// /clentaminate 自己会去瞄的格(和 Clentaminate.IsTarget 同一套:纯净只认 草/石/沙/冰/沙岩/硬化沙 那 6 种,邪恶神圣按 Sets)。
		// 只按这个估"喷了能转多少",丛林草这种它不瞄的不算(实际会被 5×5 顺带转一些,是白赚)
		public static bool SprayAims(int type, C into)
		{
			if (type is TileID.CorruptVines or TileID.CrimsonVines or TileID.HallowedVines) return false;
			bool pure = type is TileID.Grass or TileID.Stone or TileID.Sand or TileID.IceBlock or TileID.Sandstone or TileID.HardenedSand;
			bool cor = TileID.Sets.Corrupt[type] || type == TileID.CorruptThorns, cri = TileID.Sets.Crimson[type] || type == TileID.CrimsonThorns, hal = TileID.Sets.Hallow[type];
			if (!(pure || cor || cri || hal)) return false;
			if (into == C.Corrupt && cor) return false;
			if (into == C.Crimson && cri) return false;
			if (into == C.Hallow && hal) return false;
			return Converted(type, into) >= 0;
		}

		public static int SolutionFor(C into) => into switch
		{
			C.Corrupt => ItemID.PurpleSolution,
			C.Crimson => ItemID.RedSolution,
			C.Hallow => ItemID.BlueSolution,
			_ => 0,
		};

		// —— 目标 ——
		public sealed class Target
		{
			public string Key = "";
			public List<C> Need = new();
			public bool Surface;      // 要求站在地表(worldSurface 以上)
			public bool UgDesert;     // 地下沙漠:还要站在沙岩/硬化沙背景墙前
			public string Label => string.Join("+", Need.Select(c => Names[(int)c])) + (UgDesert ? "(地下沙漠:站在沙岩墙前)" : "") + (Surface ? "(地表)" : "");
		}

		static readonly (string[] keys, C c)[] Alias =
		{
			(new[] { "mushroom", "glowshroom", "蘑菇" }, C.Mushroom),
			(new[] { "corrupt", "ebon", "腐化", "腐" }, C.Corrupt),
			(new[] { "crimson", "猩红" }, C.Crimson),
			(new[] { "hallow", "holy", "pearl", "神圣" }, C.Hallow),
			(new[] { "snow", "ice", "tundra", "雪", "冰" }, C.Snow),
			(new[] { "desert", "sand", "沙漠", "沙" }, C.Desert),
			(new[] { "jungle", "丛林" }, C.Jungle),
		};

		public static Target Parse(string s, out string why)
		{
			why = "";
			var t = new Target { Key = (s ?? "").Trim() };
			string k = t.Key.ToLowerInvariant();
			if (k.Length == 0) { why = "target 不能空:mushroom_surface|corrupt_desert|hallow_snow|corrupt_snow|crimson_desert|hallow_desert|jungle|underground_desert|..."; return null; }
			if (k.Contains("underground_desert") || k.Contains("ug_desert") || k.Contains("地下沙漠")) { t.UgDesert = true; k = k.Replace("underground_desert", "desert").Replace("ug_desert", "desert"); }
			if (k.Contains("surface") || k.Contains("地表")) t.Surface = true;
			foreach (var (keys, c) in Alias)
				if (keys.Any(a => k.Contains(a)) && !t.Need.Contains(c)) t.Need.Add(c);
			if (t.Need.Count == 0) { why = $"认不出 target '{s}'。可用:mushroom/corrupt/crimson/hallow/snow/desert/jungle 用 _ 组合,如 corrupt_desert、hallow_snow;mushroom_surface;underground_desert"; return null; }
			if (t.Need.Contains(C.Hallow) && (t.Need.Contains(C.Corrupt) || t.Need.Contains(C.Crimson)))
			{ why = "神圣和腐化/猩红互相抵消(神圣 = 神圣-腐化-猩红,腐化 = 腐化-神圣),不能同时达标"; return null; }
			t.Need.Sort();
			return t;
		}

		// —— 物品 → 方块(和反查)——
		static Dictionary<int, int> _itemForTile;
		public static int ItemForTile(int tile)
		{
			if (_itemForTile == null)
			{
				_itemForTile = new Dictionary<int, int>();
				for (int i = 1; i < ItemID.Count; i++)
				{
					if (!ContentSamples.ItemsByType.TryGetValue(i, out var it) || it.createTile < 0) continue;
					// 种子(草种)不算这格的"物品"
					if (it.createTile is TileID.Grass or TileID.CorruptGrass or TileID.CrimsonGrass or TileID.HallowedGrass or TileID.JungleGrass or TileID.MushroomGrass) continue;
					if (!_itemForTile.ContainsKey(it.createTile)) _itemForTile[it.createTile] = i;
				}
			}
			return _itemForTile.TryGetValue(tile, out int id) ? id : -1;
		}

		public static string ItemName(int id) => id > 0 ? Lang.GetItemNameValue(id) : "";
		public static string TileName(int tile)
		{
			int it = ItemForTile(tile);
			return it > 0 ? ItemName(it) : TileID.Search.GetName(tile);
		}

		// 种子:种在什么上、长成什么(原版 PlaceThing_Tiles:草种对着土块/泥块用)
		public static readonly (int seed, int baseItem, int grass)[] Seeds =
		{
			(ItemID.MushroomGrassSeeds, ItemID.MudBlock, TileID.MushroomGrass),
			(ItemID.JungleGrassSeeds, ItemID.MudBlock, TileID.JungleGrass),
			(ItemID.HallowedSeeds, ItemID.DirtBlock, TileID.HallowedGrass),
			(ItemID.CorruptSeeds, ItemID.DirtBlock, TileID.CorruptGrass),
			(ItemID.CrimsonSeeds, ItemID.DirtBlock, TileID.CrimsonGrass),
		};

		// 去哪弄(商店条件 11-18 读 tML NPCShopDatabase.RegisterX 的 IL)
		public static string Source(int item)
		{
			switch (item)
			{
				case ItemID.MushroomGrassSeeds: return "树妖卖,条件:买的人站在发光蘑菇地里、不在地狱(InGlowshroom+NotInUnderworld)。要么带树妖去地下蘑菇地开店,要么先用深蓝溶液把丛林草喷成蘑菇草";
				case ItemID.JungleGrassSeeds: return "没有 NPC 卖(11-18 查过 tML 全部商店表);一般靠割丛林草叶掉(没在游戏里验证)。也可以把泥块放在丛林草旁边等它自己长过去";
				case ItemID.HallowedSeeds: return "树妖卖(困难模式)";
				case ItemID.CorruptSeeds: return "树妖卖:血月+腐化世界,或困难模式+墓地+猩红世界";
				case ItemID.CrimsonSeeds: return "树妖卖:血月+猩红世界,或困难模式+墓地+腐化世界";
				case ItemID.PurpleSolution: return "蒸汽朋克人卖:日食或血月 + 腐化世界(醉酒世界看当前 WorldGen.crimson)";
				case ItemID.RedSolution: return "蒸汽朋克人卖:日食或血月 + 猩红世界";
				case ItemID.BlueSolution: return "蒸汽朋克人卖:非日食非血月 + 买的人在神圣里";
				case ItemID.GreenSolution: return "蒸汽朋克人卖:非日食非血月 + 不在神圣里";
				case ItemID.DarkBlueSolution: return "松露人卖(无条件)";
				case ItemID.Clentaminator: return "蒸汽朋克人卖";
				case ItemID.SandBlock: return "沙漠/海滩挖";
				case ItemID.EbonsandBlock: return "腐化沙漠挖;或放普通沙块再喷紫色溶液";
				case ItemID.CrimsandBlock: return "猩红沙漠挖;或放普通沙块再喷红色溶液";
				case ItemID.PearlsandBlock: return "神圣沙漠挖;或放普通沙块再喷蓝色溶液";
				case ItemID.SnowBlock: return "雪地地表挖(雪块喷溶液不变色,神圣/腐化雪地的邪恶部分靠冰块或别的方块补)";
				case ItemID.IceBlock: return "雪地地下挖冰块";
				case ItemID.PurpleIceBlock: return "腐化雪地挖;或冰块喷紫色溶液";
				case ItemID.RedIceBlock: return "猩红雪地挖;或冰块喷红色溶液";
				case ItemID.PinkIceBlock: return "神圣雪地挖;或冰块喷蓝色溶液";
				case ItemID.EbonstoneBlock: return "腐化地挖;或石块喷紫色溶液";
				case ItemID.CrimstoneBlock: return "猩红地挖;或石块喷红色溶液";
				case ItemID.PearlstoneBlock: return "神圣地挖;或石块喷蓝色溶液";
				case ItemID.MudBlock: return "丛林/地下挖泥块";
				case ItemID.DirtBlock: return "到处挖";
				case ItemID.StoneBlock: return "到处挖";
			}
			return "";
		}

		// 可以放的方块里,哪些对群系有用(写进 /biome_rules,规划缺料时也按这个推荐)
		public static readonly int[] KnownBlocks =
		{
			ItemID.SandBlock, ItemID.EbonsandBlock, ItemID.CrimsandBlock, ItemID.PearlsandBlock,
			ItemID.SnowBlock, ItemID.IceBlock, ItemID.PurpleIceBlock, ItemID.RedIceBlock, ItemID.PinkIceBlock,
			ItemID.EbonstoneBlock, ItemID.CrimstoneBlock, ItemID.PearlstoneBlock, ItemID.MudBlock, ItemID.StoneBlock, ItemID.DirtBlock,
		};
	}
}
