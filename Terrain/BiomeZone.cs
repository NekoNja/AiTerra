using System;
using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra.Terrain
{
	// 【地形种类 = 生态群系,按原版判定】(11-22 主播:"我希望能让 ai 正确识别地形种类";分法定为生态群系,
	// 标准 = "站在这里原版会判成什么",一格可以同时属于几个群系,高度层也要)。
	//
	// 全部照 tML 1.4.4.9 的 IL 抄(Cecil 导出,读法见记忆 reading-tml-internals),和人站在那里时 Player.UpdateBiomes 给的 Zone 一致:
	//   扫描框   SceneMetrics.ScanAndExportToMain:以 Center 所在格为中心,左上 = (cx - buffScanAreaWidth/2, cy - buffScanAreaHeight/2),
	//            宽高 = buffScanAreaWidth × buffScanAreaHeight(跟窗口大小走,1080p 约 169×124),和世界取交集。
	//            有方块的格按种类数(isDesertBiomeSand 的沙子在 WorldGen.oceanDepths 里不数);没方块的格只数液体(微光 = 液体 3)
	//   计数     TileLoader.RecountTiles:个数 × TileID.Sets.{Corrupt,Crimson,Hallow,Snow,Sand,Jungle,Mushroom,Dungeon}Biome(见 Actions/BiomeRules.cs)
	//            陨石 = 方块 37 个数;墓地 = 墓碑 85 个数 - 向日葵 27 个数 / 2;神圣/腐化/猩红互相抵消(BiomeRules.NetOf)
	//   Zone     腐化/猩红/神圣/雪/沙漠/蘑菇/陨石/墓地/微光 = 计数 ≥ 阈值(SceneMetrics 的静态阈值,运行时读);
	//            丛林还要 position.Y/16 < UnderworldLayer;微光还要屏幕顶 > worldSurface+50 且 < maxTilesY-430(按人居中估);
	//            地牢 = 地牢计数 ≥ 250 且 Center.Y > worldSurface*16 且 Center 那格是地牢墙;神庙 = Center 那格墙 87;
	//            背景墙(墙 > 0)时:地下沙漠 = 沙漠 && 沙岩/硬化沙墙(Center.Y 像素 > worldSurface 格,几乎总成立);
	//            花岗岩墙 184/180、大理石墙 183/178、蜂巢墙 108/86、宝石洞墙 48~53;
	//            海洋 = WorldGen.oceanDepths(cx, cy);地狱 = cy > UnderworldLayer;洞穴 = rockLayer < cy ≤ UnderworldLayer;
	//            地下 = worldSurface < cy ≤ rockLayer;地表 = worldSurface*0.35 < cy ≤ worldSurface;太空 = cy ≤ worldSurface*0.35
	//   纯净     Player.InZonePurity:不在 海洋/腐化/猩红/沙漠/地牢/宝石洞/蘑菇/花岗岩/墓地/神圣/蜂巢/丛林/神庙/大理石/陨石/雪/地狱 里(模组群系没算);
	//            森林 = 纯净 && 地表层(Player.ZoneForest)
	[Flags]
	public enum Biome : uint
	{
		None = 0,
		Forest = 1u << 0, Snow = 1u << 1, Desert = 1u << 2, Jungle = 1u << 3, Ocean = 1u << 4, Mushroom = 1u << 5,
		Corrupt = 1u << 6, Crimson = 1u << 7, Hallow = 1u << 8,
		Dungeon = 1u << 9, Temple = 1u << 10, Hive = 1u << 11, UgDesert = 1u << 12, Marble = 1u << 13, Granite = 1u << 14,
		Shimmer = 1u << 15, Underworld = 1u << 16,
		// 下面这些不标注,只给纯净判断和查询用
		Meteor = 1u << 17, Graveyard = 1u << 18, GemCave = 1u << 19, Purity = 1u << 20,
		// 高度层(按行算,不标注)
		Sky = 1u << 21, Surface = 1u << 22, Dirt = 1u << 23, Rock = 1u << 24,
	}

	public static class BiomeZone
	{
		// 主播标注/打分的 17 类(高度层直接从世界层线算,不用画)
		public const int LabelCount = 17;
		public const uint LabelMask = (1u << LabelCount) - 1;
		public const uint LayerMask = (uint)(Biome.Sky | Biome.Surface | Biome.Dirt | Biome.Rock);

		public static readonly string[] Keys =
		{
			"forest", "snow", "desert", "jungle", "ocean", "mushroom", "corrupt", "crimson", "hallow",
			"dungeon", "temple", "hive", "ugdesert", "marble", "granite", "shimmer", "underworld",
			"meteor", "graveyard", "gemcave", "purity", "sky", "surface", "dirt", "rock",
		};
		public static readonly string[] Names =
		{
			"森林", "雪原", "沙漠", "丛林", "海洋", "发光蘑菇", "腐化", "猩红", "神圣",
			"地牢", "神庙", "蜂巢", "地下沙漠", "大理石", "花岗岩", "微光", "地狱",
			"陨石", "墓地", "宝石洞", "纯净", "太空", "地表", "地下", "洞穴",
		};

		public static int Bit(Biome b) { uint v = (uint)b; int i = 0; while (v > 1) { v >>= 1; i++; } return i; }

		// "jungle" / "丛林" / 序号 → 位;认不出返回 -1
		public static int ParseBit(string s)
		{
			if (string.IsNullOrWhiteSpace(s)) return -1;
			s = s.Trim();
			for (int i = 0; i < Keys.Length; i++)
				if (string.Equals(Keys[i], s, StringComparison.OrdinalIgnoreCase) || Names[i] == s) return i;
			// 常见别名
			switch (s.ToLowerInvariant())
			{
				case "beach": case "海": case "海边": return Bit(Biome.Ocean);
				case "glowshroom": case "蘑菇": return Bit(Biome.Mushroom);
				case "lihzahrd": case "丛林神庙": return Bit(Biome.Temple);
				case "hell": case "地狱层": return Bit(Biome.Underworld);
				case "雪地": case "雪": case "冰雪": return Bit(Biome.Snow);
				case "腐化之地": return Bit(Biome.Corrupt);
				case "猩红之地": return Bit(Biome.Crimson);
				case "神圣之地": return Bit(Biome.Hallow);
				case "undergrounddesert": return Bit(Biome.UgDesert);
				case "overworld": return Bit(Biome.Surface);
				case "space": return Bit(Biome.Sky);
				case "cavern": return Bit(Biome.Rock);
				case "underground": return Bit(Biome.Dirt);
			}
			return int.TryParse(s, out int n) && n >= 0 && n < Keys.Length ? n : -1;
		}

		public static string NamesOf(uint bits, string sep = "、")
		{
			var parts = new List<string>();
			for (int i = 0; i < Names.Length; i++) if ((bits & (1u << i)) != 0) parts.Add(Names[i]);
			return parts.Count == 0 ? "无" : string.Join(sep, parts);
		}

		public static List<string> KeysOf(uint bits)
		{
			var parts = new List<string>();
			for (int i = 0; i < Keys.Length; i++) if ((bits & (1u << i)) != 0) parts.Add(Keys[i]);
			return parts;
		}

		// ---------- 计数 ----------
		// 0..6 = BiomeRules.C(腐化 猩红 神圣 雪 沙 丛林 蘑菇)的原始计数,7 地牢,8 陨石(37),9 墓碑(85),10 向日葵(27),11 微光液体
		public const int K = 12;
		const int KShimmer = 11;

		static (int k, int w)[][] _wt;
		static int _wtTypes;

		static (int k, int w)[][] Weights()
		{
			int n = TileLoader.TileCount;
			if (_wt != null && _wtTypes == n && _wtRemix == Main.remixWorld) return _wt;
			var wt = new (int, int)[n][];
			var tmp = new List<(int, int)>();
			for (int t = 0; t < n; t++)
			{
				tmp.Clear();
				for (int c = 0; c < BiomeRules.N; c++) { int w = BiomeRules.W((BiomeRules.C)c, t); if (w != 0) tmp.Add((c, w)); }
				int dw = t < TileID.Sets.DungeonBiome.Length ? TileID.Sets.DungeonBiome[t] : 0;
				if (dw != 0) tmp.Add((7, dw));
				if (t == TileID.Meteorite) tmp.Add((8, 1));
				if (t == TileID.Tombstones) tmp.Add((9, 1));
				if (t == TileID.Sunflower) tmp.Add((10, 1));
				wt[t] = tmp.ToArray();
			}
			_wt = wt; _wtTypes = n; _wtRemix = Main.remixWorld;
			return wt;
		}
		static bool? _wtRemix;

		// 一格计入 cnt(和 ScanAndExportToMain 一样)
		static void CountTile((int k, int w)[][] wt, int x, int y, int[] cnt, int off)
		{
			var t = Main.tile[x, y];
			if (!t.HasTile)
			{
				if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Shimmer) cnt[off + KShimmer]++;
				return;
			}
			int type = t.TileType;
			if (type >= wt.Length) return;
			var ws = wt[type];
			if (ws.Length == 0) return;
			if (TileID.Sets.isDesertBiomeSand[type] && WorldGen.oceanDepths(x, y)) return;
			for (int i = 0; i < ws.Length; i++) cnt[off + ws[i].k] += ws[i].w;
		}

		// 人 Center 在 (cx, cy) 这格时原版给的群系 + 高度层。扫一遍 ~2 万格,任何线程都能调
		public static uint Exact(int cx, int cy)
		{
			if (Main.maxTilesX <= 0) return 0;
			cx = Math.Clamp(cx, 0, Main.maxTilesX - 1); cy = Math.Clamp(cy, 0, Main.maxTilesY - 1);
			var wt = Weights();
			var cnt = new int[K];
			var r = BiomeRules.ScanRect(cx, cy);
			for (int x = r.Left; x < r.Right; x++)
				for (int y = r.Top; y < r.Bottom; y++)
					CountTile(wt, x, y, cnt, 0);
			return Decide(cnt, 0, cx, cy);
		}

		public static uint Layers(int cy)
		{
			double ws = Main.worldSurface, rock = Main.rockLayer;
			int uw = Main.UnderworldLayer;
			uint b = 0;
			if (cy > uw) b |= (uint)Biome.Underworld;
			else if (cy > rock) b |= (uint)Biome.Rock;
			else if (cy > ws) b |= (uint)Biome.Dirt;
			else if (cy > ws * 0.35) b |= (uint)Biome.Surface;
			else b |= (uint)Biome.Sky;
			return b;
		}

		// 只看人所在格背景墙的几类,和 Decide 里墙的条件一致(数量那一半另看)
		public static bool WallBased(int c) => c == Bit(Biome.Dungeon) || c == Bit(Biome.Temple) || c == Bit(Biome.Hive)
			|| c == Bit(Biome.UgDesert) || c == Bit(Biome.Marble) || c == Bit(Biome.Granite);

		public static bool WallOk(int c, int wall)
		{
			if (c == Bit(Biome.Dungeon)) return wall < Main.wallDungeon.Length && Main.wallDungeon[wall];
			if (c == Bit(Biome.Temple)) return wall == WallID.LihzahrdBrickUnsafe;
			if (c == Bit(Biome.Hive)) return wall == 108 || wall == 86;
			if (c == Bit(Biome.Marble)) return wall == 183 || wall == 178;
			if (c == Bit(Biome.Granite)) return wall == 184 || wall == 180;
			if (c == Bit(Biome.UgDesert))
				return Port145Biomes ? (BiomeRules.UgDesertWall(wall) || wall == 223) && !(wall < Main.wallHouse.Length && Main.wallHouse[wall])
					: BiomeRules.UgDesertWall(wall);
			return true;
		}

		// Port145 的 1.4.5 群系判定开着没有(主线程每帧更新,后台算图直接读)
		public static volatile bool Port145Biomes;
		internal static void RefreshSwitches() =>
			Port145Biomes = Port145Compat.SwitchOn("g-world-events") && Port145Compat.SwitchOn("g-world-events:biomes");

		// 计数 → 各 Zone(UpdateBiomes 的顺序和条件)
		static uint Decide(int[] c, int off, int cx, int cy)
		{
			var raw = new int[BiomeRules.N];
			Array.Copy(c, off, raw, 0, BiomeRules.N);
			var net = BiomeRules.NetOf(raw);
			bool Enough(BiomeRules.C k) => net[(int)k] >= BiomeRules.Threshold(k);
			uint b = Layers(cy);
			float centerY = cy * 16f + 8f;   // 像素
			int uw = Main.UnderworldLayer;
			var tile = Main.tile[cx, cy];
			int wall = tile.WallType;

			bool corrupt = Enough(BiomeRules.C.Corrupt), crimson = Enough(BiomeRules.C.Crimson), hallow = Enough(BiomeRules.C.Hallow);
			bool snow = Enough(BiomeRules.C.Snow), desert = Enough(BiomeRules.C.Desert), mushroom = Enough(BiomeRules.C.Mushroom);
			// ZoneJungle:position.Y/16 < UnderworldLayer,position.Y = Center.Y - 21
			bool jungle = Enough(BiomeRules.C.Jungle) && (centerY - 21f) / 16f < uw;
			bool dungeon = c[off + 7] >= 250 /* UpdateBiomes 里写死 250 */ && centerY > Main.worldSurface * 16.0
				&& wall < Main.wallDungeon.Length && Main.wallDungeon[wall];
			bool temple = wall == WallID.LihzahrdBrickUnsafe;
			bool behind = wall > 0;
			bool ugDesert = behind && desert && centerY > Main.worldSurface && BiomeRules.UgDesertWall(wall);
			bool granite = behind && (wall == 184 || wall == 180);
			bool marble = behind && (wall == 183 || wall == 178);
			bool hive = behind && (wall == 108 || wall == 86);
			bool gem = behind && wall >= 48 && wall <= 53;
			// 微光:原版看 Main.screenPosition(屏幕顶);按人在屏幕正中估
			float screenTop = (centerY - Main.screenHeight / 2f) / 16f;
			bool shimmer = c[off + KShimmer] >= SceneMetrics.ShimmerTileThreshold
				&& screenTop > Main.worldSurface + 50.0 && screenTop < Main.maxTilesY - 330 - 100;
			bool meteor = c[off + 8] >= SceneMetrics.MeteorTileThreshold;
			bool grave = c[off + 9] - c[off + 10] / 2 >= SceneMetrics.GraveyardTileThreshold;
			bool ocean = WorldGen.oceanDepths(cx, cy);
			bool hell = cy > uw;
			// 纯净在 tML 的 UpdateBiomes 里按上面这些(改之前的)标记算好存下(ZonePurity),Port145 后改的不影响它
			bool impure = ocean || corrupt || crimson || desert || dungeon || gem || mushroom || granite || grave || hallow || hive
				|| jungle || temple || marble || meteor || snow || hell;

			// Port145 g-world-events:biomes(1.4.5 的群系判定,On_Player.UpdateBiomes 后置重算,见 Port145/Content/g-world-events/GWorldEventsBiomes.cs):
			//   醉酒世界地牢线 = max(地表, dungeonY + 40);地下沙漠多认墙 223、玩家墙不算、人所在格在地表下;
			//   微光 = 人所在格在地表下 84 格到底部 396 格之间且不在地牢里(不再看屏幕位置)
			if (Port145Biomes)
			{
				if (Main.drunkWorld)
				{
					double line = Math.Max(Main.worldSurface, Main.dungeonY + 40);
					dungeon = c[off + 7] >= 250 && cy > line && wall < Main.wallDungeon.Length && Main.wallDungeon[wall];
				}
				ugDesert = desert && cy > Main.worldSurface
					&& (BiomeRules.UgDesertWall(wall) || wall == 223) && !(wall < Main.wallHouse.Length && Main.wallHouse[wall]);
				shimmer = c[off + KShimmer] >= SceneMetrics.ShimmerTileThreshold
					&& cy > Main.worldSurface + 84.0 && cy < Main.maxTilesY - 396 && !dungeon;
			}

			if (corrupt) b |= (uint)Biome.Corrupt;
			if (crimson) b |= (uint)Biome.Crimson;
			if (hallow) b |= (uint)Biome.Hallow;
			if (snow) b |= (uint)Biome.Snow;
			if (desert) b |= (uint)Biome.Desert;
			if (mushroom) b |= (uint)Biome.Mushroom;
			if (jungle) b |= (uint)Biome.Jungle;
			if (dungeon) b |= (uint)Biome.Dungeon;
			if (temple) b |= (uint)Biome.Temple;
			if (ugDesert) b |= (uint)Biome.UgDesert;
			if (granite) b |= (uint)Biome.Granite;
			if (marble) b |= (uint)Biome.Marble;
			if (hive) b |= (uint)Biome.Hive;
			if (gem) b |= (uint)Biome.GemCave;
			if (shimmer) b |= (uint)Biome.Shimmer;
			if (meteor) b |= (uint)Biome.Meteor;
			if (grave) b |= (uint)Biome.Graveyard;
			if (ocean) b |= (uint)Biome.Ocean;
			if (hell) b |= (uint)Biome.Underworld;
			if (!impure)
			{
				b |= (uint)Biome.Purity;
				if ((b & (uint)Biome.Surface) != 0) b |= (uint)Biome.Forest;
			}
			return b;
		}

		// 人(本地玩家)现在身上的 Zone,换成同一套位
		public static uint FromPlayer(Player p)
		{
			uint b = 0;
			void S(bool on, Biome x) { if (on) b |= (uint)x; }
			S(p.ZoneForest, Biome.Forest); S(p.ZoneSnow, Biome.Snow); S(p.ZoneDesert, Biome.Desert); S(p.ZoneJungle, Biome.Jungle);
			S(p.ZoneBeach, Biome.Ocean); S(p.ZoneGlowshroom, Biome.Mushroom); S(p.ZoneCorrupt, Biome.Corrupt); S(p.ZoneCrimson, Biome.Crimson);
			S(p.ZoneHallow, Biome.Hallow); S(p.ZoneDungeon, Biome.Dungeon); S(p.ZoneLihzhardTemple, Biome.Temple); S(p.ZoneHive, Biome.Hive);
			S(p.ZoneUndergroundDesert, Biome.UgDesert); S(p.ZoneMarble, Biome.Marble); S(p.ZoneGranite, Biome.Granite); S(p.ZoneShimmer, Biome.Shimmer);
			S(p.ZoneUnderworldHeight, Biome.Underworld); S(p.ZoneMeteor, Biome.Meteor); S(p.ZoneGraveyard, Biome.Graveyard); S(p.ZoneGemCave, Biome.GemCave);
			S(p.ZonePurity, Biome.Purity); S(p.ZoneSkyHeight, Biome.Sky); S(p.ZoneOverworldHeight, Biome.Surface);
			S(p.ZoneDirtLayerHeight, Biome.Dirt); S(p.ZoneRockLayerHeight, Biome.Rock);
			return b;
		}

		// ---------- 整张图 ----------
		// 每 step 格取一个样点(格 (gx*step + step/2, gy*step + step/2) 当 Center),算出和 Exact 逐点一致的结果。
		// 做法:每列从上往下累计各计数,只在各样点扫描框的上下边记快照 → 每列每个样点行一个竖条计数;
		// 再沿列累加,环形缓冲留最近 W+1 列的累计值,样点 = 右边累计 - 左边累计。整张大世界约 2000 万格读一遍
		public static uint[] Grid(int step, out int gw, out int gh, Func<bool> cancelled = null)
		{
			int mx = Main.maxTilesX, my = Main.maxTilesY;
			gw = (mx + step - 1) / step; gh = (my + step - 1) / step;
			int W = Main.buffScanAreaWidth, H = Main.buffScanAreaHeight;
			var wt = Weights();
			int lgh = gh;

			// 各样点行的扫描框上下边(和世界取交集),去重排序成快照行
			var y0 = new int[gh]; var y1 = new int[gh];
			var bset = new SortedSet<int>();
			for (int gy = 0; gy < gh; gy++)
			{
				int cy = Math.Min(gy * step + step / 2, my - 1);
				int top = cy - H / 2;
				y0[gy] = Math.Clamp(top, 0, my); y1[gy] = Math.Clamp(top + H, 0, my);
				bset.Add(y0[gy]); bset.Add(y1[gy]);
			}
			var bounds = new int[bset.Count]; bset.CopyTo(bounds);
			var bidx = new Dictionary<int, int>();
			for (int i = 0; i < bounds.Length; i++) bidx[bounds[i]] = i;
			var i0 = new int[gh]; var i1 = new int[gh];
			for (int gy = 0; gy < gh; gy++) { i0[gy] = bidx[y0[gy]]; i1[gy] = bidx[y1[gy]]; }

			var snap = new int[bounds.Length * K];
			var run = new int[K];
			int R = W + 1;
			var cum = new int[gh * K];
			var ring = new int[R * gh * K];
			var cells = new uint[gw * gh];
			var tmp = new int[K];
			int next = 0;
			int Right(int gx) { int cx = Math.Min(gx * step + step / 2, mx - 1); return Math.Min(cx - W / 2 + W - 1, mx - 1); }
			int Left(int gx) { int cx = Math.Min(gx * step + step / 2, mx - 1); return Math.Max(cx - W / 2, 0); }

			for (int x = 0; x < mx; x++)
			{
				if ((x & 63) == 0 && cancelled != null && cancelled()) return null;
				Array.Clear(run);
				int bi = 0;
				for (int y = 0; y < my; y++)
				{
					while (bi < bounds.Length && bounds[bi] == y) { Array.Copy(run, 0, snap, bi * K, K); bi++; }
					CountTile(wt, x, y, run, 0);
				}
				while (bi < bounds.Length) { Array.Copy(run, 0, snap, bi * K, K); bi++; }
				for (int gy = 0; gy < lgh; gy++)
				{
					int a = i0[gy] * K, z = i1[gy] * K, o = gy * K;
					for (int k = 0; k < K; k++) cum[o + k] += snap[z + k] - snap[a + k];
				}
				Array.Copy(cum, 0, ring, (x % R) * gh * K, gh * K);
				while (next < gw && Right(next) == x)
				{
					int l = Left(next) - 1;
					int lo = l >= 0 ? (l % R) * gh * K : -1;
					int cx = Math.Min(next * step + step / 2, mx - 1);
					for (int gy = 0; gy < gh; gy++)
					{
						int o = gy * K;
						for (int k = 0; k < K; k++) tmp[k] = cum[o + k] - (lo >= 0 ? ring[lo + o + k] : 0);
						int cy = Math.Min(gy * step + step / 2, my - 1);
						cells[gy * gw + next] = Decide(tmp, 0, cx, cy);
					}
					next++;
				}
			}
			return cells;
		}
	}
}
