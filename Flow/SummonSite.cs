using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Game;
using AiTerra.Terrain;

namespace AiTerra
{
	// 【召 boss 先看地方】(11-25/26 大师档直播:克在地下神圣召了史莱姆皇后、在地下雪原召了鹿角怪,两次都在洞里打)。
	// 原版只管群系/时间(IL 核对 1.4.5.8 Player.ItemCheck_CheckCanUse / ItemCheck_UseBossSpawners):
	//   克眼 43、三个机械 544/556/557 要晚上;蠕虫诱饵 70 要腐化;血腥脊椎 1331 要猩红;憎恶之蜂 1133 要丛林;
	//   明胶水晶 4988 要神圣;鹿角怪 5120 要雪原;天界符 3601 要打过石巨人且附近没危险;史莱姆王冠 560、七彩草蛉 4961 哪都行。
	//   地下的神圣/雪原也算 ZoneHallow/ZoneSnow,所以原版放行,就在洞里召出来了。
	// 这里再加一条"人在地表线以上"(主播的人工地表线优先,没画的列用自动找地表 v2,都没有才用原版 worldSurface),
	// 不在就先走过去:优先建好的战斗场地(和 /arena_go 同一个站位),场地不合适就找最近一处合要求的地表。
	// 只有 boss 本来就在地下的(世纪之花球茎、石巨人祭坛、肉山巫毒娃娃、地牢老人、松露虫钓鱼)不在表里,不拦。
	public static class SummonSite
	{
		public sealed class Rule
		{
			public string Boss = "";
			public bool Surface = true;     // 要在地表线以上
			public bool VanillaSurface;     // 还要在原版 worldSurface 以上:南瓜月/霜月/日食的怪原版只给这条线以上的人刷(NPC.SpawnNPC)
			public Biome Need;              // 原版要求的群系(None = 不要求)
			public Biome Prefer;            // 原版不要求,走过去时优先找(女皇:草蛉原版只在神圣刷,放出来哪都能打)
			public bool NearWorldSpawn;     // 12-02 K21:入侵(哥布林/海盗/雪人)只在世界出生点附近刷,要在出生点 SpawnCells 格内召
		}

		// 脚下那格比地表线低几行以内都算地表:人工线是主播手点再插值的,小坑、门口台阶、房子地板差一两行
		public const int Slack = 3;
		// 【入侵要在世界出生点附近召】(12-01 直播 K21:哥布林战旗在战斗平台召,平台离世界出生点 220 格,进度卡 27% 不动)。
		// 原版(tML-1.4.4.9 Main.StartInvasion / UpdateInvasion / NPC.SpawnNPC 核对):入侵中心 invasionX 从世界左/右边出发
		// (火星暴乱从出生点旁),每帧往 Main.spawnTileX 挪一格,到了就停在那;只有人离 invasionX 横向 3000 像素(InvasionCells 格)以内、
		// 且在地表层附近才刷入侵怪。所以召的地方离出生点超过 187 格,入侵走到出生点以后就一只都刷不到。
		// 限在出生点 SpawnCells 格内(留 37 格余量,人打的时候会左右跑)
		public const int SpawnCells = 150, InvasionCells = 187;
		// 建好的场地多远以内优先去(曼哈顿格数);再远就找最近的地表。远路寻路自己会坐晶塔
		// (11-26 副本实测:克在丛林地下 (5158,869),战斗平台1 曼哈顿 2237 格,远路会自动坐晶塔,比从洞里直着往上挖 574 行强)
		const int ArenaMaxCells = 3500;
		// 找"合群系的地表"扫整张图(先用群系网格粗筛,只给通过的列算地表线,很便宜;145 大师档神圣地表离丛林地下 2900 列);
		// 不要群系的只扫身边
		const int PlainSearchCols = 400;
		static int BiomeSearchCols => Main.maxTilesX;

		public static Rule For(int item) => item switch
		{
			ItemID.SlimeCrown => new Rule { Boss = "史莱姆王" },
			ItemID.SuspiciousLookingEye => new Rule { Boss = "克苏鲁之眼" },
			ItemID.WormFood => new Rule { Boss = "世界吞噬怪", Need = Biome.Corrupt },
			ItemID.BloodySpine => new Rule { Boss = "克苏鲁之脑", Need = Biome.Crimson },
			ItemID.Abeemination => new Rule { Boss = "蜂王", Need = Biome.Jungle },
			ItemID.DeerThing => new Rule { Boss = "独眼巨鹿", Need = Biome.Snow },
			ItemID.QueenSlimeCrystal => new Rule { Boss = "史莱姆皇后", Need = Biome.Hallow },
			ItemID.EmpressButterfly => new Rule { Boss = "光之女皇", Prefer = Biome.Hallow },
			ItemID.MechanicalEye => new Rule { Boss = "双子魔眼" },
			ItemID.MechanicalWorm => new Rule { Boss = "毁灭者" },
			ItemID.MechanicalSkull => new Rule { Boss = "机械骷髅王" },
			5334 => new Rule { Boss = "美杜莎机械" },   // 奥库瑞姆剃刀(天顶世界三机械一起)
			ItemID.CelestialSigil => new Rule { Boss = "月亮领主" },
			ItemID.PumpkinMoonMedallion => new Rule { Boss = "南瓜月", VanillaSurface = true },
			ItemID.NaughtyPresent => new Rule { Boss = "霜月", VanillaSurface = true },
			ItemID.SolarTablet => new Rule { Boss = "日食", VanillaSurface = true },
			ItemID.GoblinBattleStandard => new Rule { Boss = "哥布林军队", NearWorldSpawn = true },
			ItemID.PirateMap => new Rule { Boss = "海盗入侵", NearWorldSpawn = true },
			ItemID.SnowGlobe => new Rule { Boss = "雪人军团", NearWorldSpawn = true },
			_ => null,
		};

		static string BiomeName(Biome b) => b switch
		{
			Biome.Corrupt => "腐化", Biome.Crimson => "猩红", Biome.Jungle => "丛林", Biome.Snow => "雪原", Biome.Hallow => "神圣", _ => b.ToString(),
		};

		// 人现在算不算在这个群系:用原版 Zone(和召唤物判的是同一个)
		static bool InZone(Player p, Biome b) => b switch
		{
			Biome.Corrupt => p.ZoneCorrupt, Biome.Crimson => p.ZoneCrimson, Biome.Jungle => p.ZoneJungle, Biome.Snow => p.ZoneSnow, Biome.Hallow => p.ZoneHallow, _ => true,
		};

		// ---------- 地表线 ----------
		// 每列地面那一格的行号(人站在它上面)。人工线 > 自动找地表 v2 > 原版 worldSurface。
		// 自动那份按 64 列一块算好缓存(一块 ~28 万格,扫一次几毫秒),一次召唤内地形不怎么变;每次召唤开头 ResetCache
		const int Chunk = 64;
		static readonly Dictionary<int, int[]> _auto = new();
		public static void ResetCache() { _auto.Clear(); AvoidCols.Clear(); }

		public static int LineRow(int col, out string src)
		{
			col = System.Math.Clamp(col, 0, Main.maxTilesX - 1);
			// 颠倒世界(11-29):开阔地是地狱空洞底(出生点那层),不是顶上 300 行那层。空洞底下是岩浆/找不到空洞给 -1
			if (RemixLayers.On) { int fr = RemixLayers.FloorRow(col); src = fr >= 0 ? "remix_floor" : "remix_none"; return fr; }
			if (ManualSurface.TryRow(col, out int mr)) { src = "manual"; return mr; }
			int k = col / Chunk;
			if (!_auto.TryGetValue(k, out var rows))
			{
				int x0 = k * Chunk, x1 = System.Math.Min(Main.maxTilesX - 1, x0 + Chunk - 1);
				try { rows = AutoSurface.Rows(x0, x1, out _); }
				catch (System.Exception e) { DiagLog.Write($"[summon-site] AutoSurface 出错:{e.Message}"); rows = null; }
				_auto[k] = rows;
			}
			int r = rows != null && col - k * Chunk < rows.Length ? rows[col - k * Chunk] : -1;
			if (r >= 0) { src = "auto"; return r; }
			src = "worldSurface";
			return (int)Main.worldSurface;
		}

		static string SrcName(string src) => src == "manual" ? "主播画的人工地表线" : src == "auto" ? "自动地表线(这列没画人工线)"
			: src == "remix_floor" ? "颠倒世界的地狱空洞底(出生点那层)" : src == "remix_none" ? "颠倒世界的地狱空洞底(这列底下是岩浆/水,站不了)"
			: "原版地表层线(这列人工线没画、自动也没算出来)";

		// 这一列、脚在这一行,算不算"地表线以上"。颠倒世界:要群系的 boss 不拦(群系都在地下);其余要站在地狱空洞那层、不低于空洞底
		static bool LineOk(Rule r, int feet, int line)
		{
			if (!r.Surface) return true;
			if (RemixLayers.On) return r.Need != Biome.None || line >= 0 && RemixLayers.InBand(feet) && feet + 1 - line <= Slack;
			return feet + 1 - line <= Slack;
		}

		// 南瓜月/霜月/日食的怪原版刷在哪(NPC.SpawnNPC):普通世界只给 worldSurface 以上的人刷;
		// 颠倒世界南瓜月/霜月任意深度,日食在 worldSurface 以上或 rockLayer 以下(NPC.cs:86798/88791/88895/89007)
		static bool VanillaOk(Rule r, int feet)
		{
			if (!r.VanillaSurface) return true;
			if (RemixLayers.On) return r.Boss != "日食" || feet <= (int)Main.worldSurface || feet > (int)Main.rockLayer;
			return feet < (int)Main.worldSurface;
		}

		// ---------- 判断现在这里行不行 ----------
		public sealed class Verdict
		{
			public bool Ok = true;
			public string Code = "", Detail = "";
			public int Col, Feet, Line = -1;
			public string Src = "";
			public string Json() =>
				"{\"ok\":" + (Ok ? "true" : "false") + ",\"code\":\"" + Code + "\",\"detail\":\"" + HttpServerSystem.JsonEscPublic(Detail)
				+ "\",\"col\":" + Col + ",\"feet_row\":" + Feet + ",\"line_row\":" + Line + ",\"line_src\":\"" + Src + "\"}";
		}

		public static Verdict Here(Player p, int item)
		{
			var v = new Verdict();
			var r = For(item);
			if (r == null || p == null) return v;
			v.Col = (int)(p.Center.X / 16f);
			v.Feet = NavSnapshot.FeetRowOf(p);
			v.Line = LineRow(v.Col, out v.Src);
			int depth = v.Feet + 1 - v.Line;   // 脚下那格比地表线低几行
			if (!LineOk(r, v.Feet, v.Line))
			{
				v.Ok = false; v.Code = "below_surface_line";
				v.Detail = RemixLayers.On
					? (v.Line < 0 ? $"颠倒世界:这一列({v.Col})地狱空洞底下是岩浆/水,站不了;{r.Boss}要在地狱空洞的地面上召(出生点那层),换一列"
						: !RemixLayers.InBand(v.Feet) ? $"颠倒世界:人在 {v.Feet} 行,不在地狱空洞那层({RemixLayers.BandTop} 行以下);开阔地在出生点那层,{r.Boss}别在洞里召"
						: $"颠倒世界:脚下是 {v.Feet + 1} 行,这一列地狱空洞底在 {v.Line} 行,低了 {depth} 行")
					: $"人在地下:脚下是 {v.Feet + 1} 行,这一列{SrcName(v.Src)}在 {v.Line} 行,低了 {depth} 行;{r.Boss}要在地表(线以上)召,不在洞里打";
			}
			else if (!VanillaOk(r, v.Feet))
			{
				v.Ok = false; v.Code = "below_world_surface";
				v.Detail = RemixLayers.On
					? $"颠倒世界:脚在 {v.Feet} 行;日食的怪原版只给 {(int)Main.worldSurface} 行以上或 {(int)Main.rockLayer} 行以下的人刷"
					: $"脚在 {v.Feet} 行,原版地表层线是 {(int)Main.worldSurface} 行;{r.Boss}的怪原版只给这条线以上的人刷";
			}
			else if (r.NearWorldSpawn && System.Math.Abs(v.Col - Main.spawnTileX) > SpawnCells)
			{
				v.Ok = false; v.Code = "far_from_world_spawn";
				v.Detail = $"人在 {v.Col} 列,离世界出生点 ({Main.spawnTileX},{Main.spawnTileY}) 横向 {System.Math.Abs(v.Col - Main.spawnTileX)} 格;"
					+ $"{r.Boss}原版从世界边往出生点走、最后停在出生点,只给离入侵中心横向 {InvasionCells} 格内(还要在地表附近)的人刷怪,"
					+ $"在这里召等它走到出生点就刷不到了(12-01 在战斗平台召哥布林,离出生点 220 格卡在 27%)。去出生点 {SpawnCells} 格内的地表再召";
			}
			else if (r.Need != Biome.None && !InZone(p, r.Need))
			{
				v.Ok = false; v.Code = "wrong_biome";
				v.Detail = $"{r.Boss}原版要在{BiomeName(r.Need)}里才召得出,这里不是{BiomeName(r.Need)}";
			}
			return v;
		}

		// ---------- 去哪召 ----------
		public sealed class Target
		{
			public int X, Y;
			public bool Arena;
			public string Name = "";
			public int Dist;
			public string Json() =>
				"{\"kind\":\"" + (Arena ? "arena" : "surface") + "\",\"name\":\"" + HttpServerSystem.JsonEscPublic(Name) + "\",\"at\":[" + X + "," + Y + "],\"dist\":" + Dist + "}";
		}

		// 群系对不对:按群系地图(人 Center 在那格时原版会给哪些 Zone,主播标注优先)。脚行往上 2 行 ≈ Center
		static bool BiomeAt(int x, int feet, Biome b) => b == Biome.None || BiomeMap.Has(x, feet - 2, b);
		static bool MapReady => BiomeMap.Auto != null || BiomeMap.Label != null;

		// 这一列从太空到洞穴层上面,群系地图里有没有这个群系(粗筛,便宜:只查网格)
		static bool ColumnHas(int x, Biome b)
		{
			int y0 = (int)(Main.worldSurface * 0.35), y1 = System.Math.Min(Main.maxTilesY - 1, (int)Main.rockLayer);
			for (int y = y0; y <= y1; y += BiomeMap.Step)
				if (BiomeMap.Has(x, y, b)) return true;
			return false;
		}

		// 地表线那一格(feet+1)要真是地面:实心或平台。11-26 副本实测:自动线在腐化深渊里给了一格空气 (4127,355),
		// 人掉到下面 4 行(360),判"还在线下"没召。脚这一行、头那一行不能有天然背景墙(主播:露天没墙,有墙就是洞里)、不能泡水
		static bool StandOk(int x, int feet)
		{
			if (!WorldGen.InWorld(x, feet - 3, 20) || !WorldGen.InWorld(x, feet + 1, 20)) return false;
			for (int y = feet - 2; y <= feet + 1; y++)
			{
				var t = Main.tile[x, y];
				if (t.LiquidAmount >= 100) return false;   // 湖海上画的是水面
			}
			var g = Main.tile[x, feet + 1];
			if (!(g.HasUnactuatedTile && Main.tileSolid[g.TileType])) return false;
			for (int y = feet - 1; y <= feet; y++)
			{
				var t = Main.tile[x, y];
				if (t.WallType > 0 && !Main.wallHouse[t.WallType]) return false;
				if (t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) return false;
			}
			return true;
		}

		// 走过去还不合格的列(SummonJob 换下一处时加),左右 AvoidCells 格内不再挑。每次召唤开头 ResetCache 清掉
		public static readonly List<int> AvoidCols = new();
		const int AvoidCells = 24;
		static bool Avoided(int c) { foreach (int a in AvoidCols) if (System.Math.Abs(a - c) <= AvoidCells) return true; return false; }

		public static Target Pick(Player p, int item, out string why)
		{
			why = "";
			var r = For(item);
			if (r == null || p == null) { why = "no_rule"; return null; }
			int px = (int)(p.Center.X / 16f), py = NavSnapshot.FeetRowOf(p);

			// 1) 建好的战斗场地(战斗平台/大战斗平台/撒旦平台),站位在地表线以上、群系对
			Target best = null; int bestScore = int.MaxValue;
			var skipped = new List<string>();
			foreach (var b in Arena.Sites())
			{
				if (!Arena.IsArena(b) || Arena.IsRunning && ReferenceEquals(Arena.Current, b)) continue;
				if (!b.Finished && Arena.BuiltLayerRows(b).Length == 0) continue;
				var (_, _, sy, _, _) = Arena.BoxLayers(b);
				int sx = b.StandX;
				string nm = Arena.Name(b);
				if (Avoided(sx)) { skipped.Add($"{nm} 刚去过不合格"); continue; }
				int line = LineRow(sx, out _);
				if (!LineOk(r, sy, line)) { skipped.Add($"{nm} 在地表线下"); continue; }
				if (!VanillaOk(r, sy)) { skipped.Add($"{nm} 在原版地表层线下"); continue; }
				if (r.Need != Biome.None && !BiomeAt(sx, sy, r.Need)) { skipped.Add($"{nm} 不在{BiomeName(r.Need)}"); continue; }
				if (r.NearWorldSpawn && System.Math.Abs(sx - Main.spawnTileX) > SpawnCells) { skipped.Add($"{nm} 离世界出生点 {System.Math.Abs(sx - Main.spawnTileX)} 格(入侵只在出生点 {InvasionCells} 格内刷)"); continue; }
				int d = System.Math.Abs(sx - px) + System.Math.Abs(sy - py);
				if (d > ArenaMaxCells) { skipped.Add($"{nm} 太远({d} 格)"); continue; }
				int score = d - (r.Prefer != Biome.None && BiomeAt(sx, sy, r.Prefer) ? 100000 : 0);
				if (score < bestScore) { bestScore = score; best = new Target { X = sx, Y = sy, Arena = true, Name = nm, Dist = d }; }
			}
			// 有合格的场地就去场地(平台上打比野地强);"优先神圣"只在几座场地之间挑
			if (best != null) return best;

			// 2) 最近的合要求的地表;只是"优先"的群系找不到就退回随便哪的地表
			Biome want = r.Need != Biome.None ? r.Need : r.Prefer;
			// 入侵:绕着世界出生点找(只找出生点 SpawnCells 格内的),不是绕着人
			if (r.NearWorldSpawn)
			{
				var near = SurfaceSpot(r, Biome.None, px, py, Main.spawnTileX, SpawnCells);
				if (near != null) { near.Name = "世界出生点附近的" + near.Name; return near; }
				why = $"世界出生点 ({Main.spawnTileX},{Main.spawnTileY}) 左右 {SpawnCells} 格内找不到能站的地表(入侵只在出生点附近刷)"
					+ (skipped.Count > 0 ? ";场地:" + string.Join("、", skipped) : ";没有建好的战斗场地");
				return null;
			}
			var spot = SurfaceSpot(r, want, px, py);
			if (spot == null && r.Need == Biome.None && want != Biome.None) spot = SurfaceSpot(r, Biome.None, px, py);
			if (spot != null) return spot;
			why = (RemixLayers.On && r.Need != Biome.None ? $"颠倒世界:{BiomeName(r.Need)}都在地下(或顶上 {(int)Main.worldSurface} 行以上那层,低重力),地狱空洞底没有;自己找一块{BiomeName(r.Need)}里的开阔地再召"
				: r.Need != Biome.None ? $"整张图找不到{BiomeName(r.Need)}的地表" : "身边找不到能站的地表")
				+ (MapReady ? "" : "(群系地图还没算好)")
				+ (skipped.Count > 0 ? ";场地:" + string.Join("、", skipped) : ";没有建好的战斗场地");
			return null;
		}

		// cx/maxR:绕着哪一列找、最多找多远(默认绕着人,K21 入侵绕着世界出生点、限 SpawnCells)
		static Target SurfaceSpot(Rule r, Biome want, int px, int py, int cx = int.MinValue, int maxR = -1)
		{
			bool biome = want != Biome.None;
			int R = biome ? BiomeSearchCols : PlainSearchCols;
			int ox = px;
			if (cx != int.MinValue) { ox = cx; }
			if (maxR >= 0) R = System.Math.Min(R, maxR);
			// 群系地图没算好时按原版当场算(慢),只能稀一点、近一点
			int step = biome && !MapReady ? 32 : 4;
			if (biome && !MapReady) R = System.Math.Min(R, 800);
			int lo = 60, hi = Main.maxTilesX - 60;
			for (int k = 0; k <= R; k += step)
			{
				for (int s = -1; s <= 1; s += 2)
				{
					if (k == 0 && s > 0) continue;
					int c = ox + s * k;
					if (c < lo || c > hi || Avoided(c)) continue;
					if (biome && MapReady && !ColumnHas(c, want)) continue;
					int line = LineRow(c, out string src);
					if (line < 0) continue;   // 颠倒世界这列空洞底下是岩浆
					int feet = line - 1;
					if (!VanillaOk(r, feet)) continue;
					if (!StandOk(c, feet)) continue;
					// 群系边上原版 Zone 时有时无:左右各 8 格(群系网格一格)也要是
					if (biome && !(BiomeAt(c, feet, want) && BiomeAt(c - BiomeMap.Step, feet, want) && BiomeAt(c + BiomeMap.Step, feet, want))) continue;
					return new Target
					{
						X = c, Y = feet, Dist = System.Math.Abs(c - px) + System.Math.Abs(feet - py),
						Name = (biome ? BiomeName(want) + "地表" : "地表") + $"({SrcName(src)})",
					};
				}
			}
			return null;
		}
	}
}
