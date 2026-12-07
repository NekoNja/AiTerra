using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;

namespace AiTerra
{
	// 【晶塔】(11-06 主播:要水晶传送塔的接口)。规则全按原版(11-06 读 TeleportPylonsSystem 的 IL):
	//   · 传送:人在任一座晶塔 60 格内;目标塔和出发塔附近各要 2 个有家的城镇 NPC(万能晶塔 0 个);附近没有危险(Boss、入侵);
	//     肉山后石巨人前不能传进神庙;两座塔都要满足自己的环境。
	//   · 环境:森林=地表、离世界边 380 格以外、周围没有丛林/雪/沙漠/蘑菇/神圣/腐化/猩红方块;
	//     洞穴=地表以下任何地方(地狱也算);海洋=地表、离世界边 380 格以内;丛林/雪原/沙漠/神圣/蘑菇=周围这种方块够多(地下也算);万能=随便。
	//   · 每种只能放一座。原版没有地狱塔、地牢塔:地狱可以用洞穴晶塔,别的地方要靠能人造的环境(蘑菇、神圣)。
	// 环境检查用自己的 SceneMetrics 扫一遍塔周围(和原版传送时一样的扫法),不动 Main 里玩家当前的环境
	public static class Pylons
	{
		public static readonly (TeleportPylonType Type, int Item, string[] Alias)[] Kinds =
		{
			(TeleportPylonType.SurfacePurity, ItemID.TeleportationPylonPurity, new[] { "森林", "地表", "purity", "forest" }),
			(TeleportPylonType.Jungle, ItemID.TeleportationPylonJungle, new[] { "丛林", "jungle" }),
			(TeleportPylonType.Hallow, ItemID.TeleportationPylonHallow, new[] { "神圣", "hallow" }),
			(TeleportPylonType.Underground, ItemID.TeleportationPylonUnderground, new[] { "洞穴", "地下", "cavern", "underground" }),
			(TeleportPylonType.Beach, ItemID.TeleportationPylonOcean, new[] { "海洋", "海边", "ocean", "beach" }),
			(TeleportPylonType.Desert, ItemID.TeleportationPylonDesert, new[] { "沙漠", "desert" }),
			(TeleportPylonType.Snow, ItemID.TeleportationPylonSnow, new[] { "雪原", "冰雪", "雪", "snow" }),
			(TeleportPylonType.GlowingMushroom, ItemID.TeleportationPylonMushroom, new[] { "蘑菇", "mushroom" }),
			(TeleportPylonType.Victory, ItemID.TeleportationPylonVictory, new[] { "万能", "victory", "universal" }),
		};

		// 12-02 鱼6:模组晶塔(Port145 的地狱/微光晶塔)TypeOfPylon ≥ 9,不在 Kinds 里,以前 Name() 退回成数字 "10",
		// 坐塔提示就写成 /pylon_go {"to":"10"},ParseType 又不认 —— 现在名字取那座 ModPylon 掉的物品名(取不到用类名)
		// 实测 Port145 的晶塔没用 ItemDrop 注册掉落(GetItemDropFromTypeAndStyle 回 0),再按「哪个物品放出来是这种方块」反查,结果缓存
		static readonly Dictionary<int, int> _modItemCache = new();
		static int ModItem(TeleportPylonType t)
		{
			var mp = Terraria.ModLoader.PylonLoader.GetModPylon(t);
			if (mp == null) return 0;
			if (_modItemCache.TryGetValue(mp.Type, out int cached)) return cached;
			int item = Terraria.ModLoader.TileLoader.GetItemDropFromTypeAndStyle(mp.Type, 0);
			if (item <= 0)
				foreach (var kv in ContentSamples.ItemsByType)
					if (kv.Key > 0 && kv.Value != null && kv.Value.createTile == mp.Type) { item = kv.Key; break; }
			_modItemCache[mp.Type] = item;
			return item;
		}
		// /pylons 回包的 type:原版写枚举名,模组晶塔写编号(以前 9 号写成了 "Count")
		public static string TypeText(TeleportPylonType t) => (int)t < (int)TeleportPylonType.Count ? t.ToString() : ((int)t).ToString();
		static IEnumerable<Terraria.ModLoader.ModPylon> ModPylons => Terraria.ModLoader.ModContent.GetContent<Terraria.ModLoader.ModPylon>();

		public static string Name(TeleportPylonType t)
		{
			var k = Kinds.FirstOrDefault(x => x.Type == t);
			if (k.Item > 0) return Lang.GetItemNameValue(k.Item);
			var mp = Terraria.ModLoader.PylonLoader.GetModPylon(t);
			if (mp == null) return t.ToString();
			int item = ModItem(t);
			if (item > 0) return Lang.GetItemNameValue(item);
			string map = Lang.GetMapObjectName(Terraria.Map.MapHelper.TileToLookup(mp.Type, 0));   // 没有物品时用小地图悬停名
			return string.IsNullOrWhiteSpace(map) ? mp.Name : map;
		}

		public static TeleportPylonType? TypeOfItem(int itemType)
		{
			foreach (var k in Kinds) if (k.Item == itemType) return k.Type;
			if (itemType > 0) foreach (var mp in ModPylons) if (ModItem(mp.PylonType) == itemType) return mp.PylonType;
			return null;
		}

		// "丛林" / "丛林晶塔" / "jungle" / 物品 id / 晶塔编号(TypeOfPylon,原版 0~8、模组 ≥9) / 模组晶塔名("地狱晶塔"、"地狱") → 晶塔种类
		public static TeleportPylonType? ParseType(string spec)
		{
			if (string.IsNullOrWhiteSpace(spec)) return null;
			spec = spec.Trim();
			if (int.TryParse(spec, out int id))
			{
				if (TypeOfItem(id) is { } byId) return byId;
				// 编号:晶塔物品 id 都在 4800 以上,和 0~几十的种类编号不撞
				if (id >= 0 && id < (int)TeleportPylonType.Count) return (TeleportPylonType)id;
				if (id >= (int)TeleportPylonType.Count && Terraria.ModLoader.PylonLoader.GetModPylon((TeleportPylonType)id) != null) return (TeleportPylonType)id;
				return null;
			}
			foreach (var k in Kinds)
				if (Lang.GetItemNameValue(k.Item) == spec || k.Alias.Any(a => spec.Contains(a, StringComparison.OrdinalIgnoreCase))) return k.Type;
			foreach (var mp in ModPylons)
			{
				string n = Name(mp.PylonType), core = n.Replace("晶塔", "").Trim();
				if (n == spec || spec.Contains(n, StringComparison.OrdinalIgnoreCase)
					|| core.Length > 0 && spec.Contains(core, StringComparison.OrdinalIgnoreCase)
					|| mp.Name.Equals(spec, StringComparison.OrdinalIgnoreCase) || mp.Name.Contains(spec, StringComparison.OrdinalIgnoreCase) && spec.Length >= 3)
					return mp.PylonType;
			}
			return null;
		}

		public static IReadOnlyList<TeleportPylonInfo> All => Main.PylonSystem.Pylons;

		public static TeleportPylonInfo? Existing(TeleportPylonType t)
		{
			foreach (var p in All) if (p.TypeOfPylon == t) return p;
			return null;
		}

		public static Vector2 World(TeleportPylonInfo p) => p.PositionInTiles.ToWorldCoordinates(8f, 8f);
		public static float TilesBetween(Vector2 a, Vector2 b) => Vector2.Distance(a, b) / 16f;

		// 原版这两个是 private:HowManyNPCsDoesPylonNeed 就是"万能 0 个,其余 2 个";数 NPC 用公开的 DoesPositionHaveEnoughNPCs
		public static int NpcsNeeded(TeleportPylonInfo p) => p.TypeOfPylon == TeleportPylonType.Victory ? 0 : 2;
		public static bool NpcsOk(TeleportPylonInfo p) => TeleportPylonsSystem.DoesPositionHaveEnoughNPCs(NpcsNeeded(p), p.PositionInTiles);

		public static int ItemOf(TeleportPylonType t)
		{
			foreach (var k in Kinds) if (k.Type == t) return k.Item;
			if ((int)t >= (int)TeleportPylonType.Count) return ModItem(t);
			return 0;
		}

		// 附近有几个算数的 NPC(有家、家在塔附近),给人看的
		public static int NpcsAround(TeleportPylonInfo p)
		{
			for (int n = 0; n <= 12; n++) if (!TeleportPylonsSystem.DoesPositionHaveEnoughNPCs(n + 1, p.PositionInTiles)) return n;
			return 13;
		}

		// 原版 DoesPylonAcceptTeleportation 的环境判断(非 remix 世界),用自己的扫描结果
		public static SceneMetrics Scan(Point16 at)
		{
			var sm = new SceneMetrics();
			sm.ScanAndExportToMain(new SceneMetricsScanSettings { VisualScanArea = null, BiomeScanCenterPositionInWorld = at.ToWorldCoordinates(8f, 8f), ScanOreFinderData = false });
			return sm;
		}

		public static bool BiomeOk(TeleportPylonType type, Point16 at, out string why) => BiomeOk(type, at, Scan(at), out why);

		// 这一格能用哪几种晶塔(扫一遍,挨个判)。万能不算
		public static List<TeleportPylonType> TypesAt(Point16 at)
		{
			var sm = Scan(at);
			return Kinds.Where(k => k.Type != TeleportPylonType.Victory && BiomeOk(k.Type, at, sm, out _)).Select(k => k.Type).ToList();
		}

		public static bool BiomeOk(TeleportPylonType type, Point16 at, SceneMetrics sm, out string why)
		{
			why = "";
			int y = at.Y, x = at.X;
			bool nearEdge = x < 380 || x >= Main.maxTilesX - 380;
			// 【联机:那片地图还没加载】(11-16 联机测试:离 1700 格的丛林晶塔报"周围丛林方块不够",其实是客户端没加载、按空白数的)。
			// 数方块的那几种没法判:先按能用算,原版传送时服务器自己再判,传不成 PylonTravel 会退回走路
			if (Main.netMode == NetmodeID.MultiplayerClient && type is TeleportPylonType.Jungle or TeleportPylonType.Snow or TeleportPylonType.Desert
				or TeleportPylonType.Hallow or TeleportPylonType.GlowingMushroom or TeleportPylonType.SurfacePurity
				&& !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y)))
			{ why = ""; return true; }
			switch (type)
			{
				case TeleportPylonType.SurfacePurity:
					// 颠倒世界(remix)原版改成 rockLayer < y < maxTilesY-350(TeleportPylonsSystem.cs:346):地狱空洞的家放不了森林晶塔
					if (global::AiTerra.Terrain.RemixLayers.On)
					{ if (!(y > Main.rockLayer && y < Main.maxTilesY - 350)) { why = $"颠倒世界:森林晶塔要在 {(int)Main.rockLayer}~{Main.maxTilesY - 350} 行之间(原版规则),地狱空洞那层放不了"; return false; } }
					else if (y > Main.worldSurface) { why = "森林晶塔要在地表"; return false; }
					if (nearEdge) { why = "离世界边 380 格以内算海边，森林晶塔不行"; return false; }
					var bad = new List<string>();
					if (sm.EnoughTilesForJungle) bad.Add("丛林"); if (sm.EnoughTilesForSnow) bad.Add("雪"); if (sm.EnoughTilesForDesert) bad.Add("沙漠");
					if (sm.EnoughTilesForGlowingMushroom) bad.Add("蘑菇"); if (sm.EnoughTilesForHallow) bad.Add("神圣");
					if (sm.EnoughTilesForCrimson) bad.Add("猩红"); if (sm.EnoughTilesForCorruption) bad.Add("腐化");
					if (bad.Count > 0)
					{
						// 11-27 联机第五天(鱼 2/克):只说"周围有蘑菇方块"不知道是哪几格、清多少。规则照原版不改,把每种的格数/门槛/至少清几格/分布/离塔最近几格带上
						var det = new List<string>();
						if (sm.EnoughTilesForJungle) det.Add(BlockerDetail("丛林", BiomeRules.C.Jungle, sm.JungleTileCount, SceneMetrics.JungleTileThreshold, at));
						if (sm.EnoughTilesForSnow) det.Add(BlockerDetail("雪", BiomeRules.C.Snow, sm.SnowTileCount, SceneMetrics.SnowTileThreshold, at));
						if (sm.EnoughTilesForDesert) det.Add(BlockerDetail("沙漠", BiomeRules.C.Desert, sm.SandTileCount, SceneMetrics.DesertTileThreshold, at));
						if (sm.EnoughTilesForGlowingMushroom) det.Add(BlockerDetail("蘑菇", BiomeRules.C.Mushroom, sm.MushroomTileCount, SceneMetrics.MushroomTileThreshold, at));
						if (sm.EnoughTilesForHallow) det.Add(BlockerDetail("神圣", BiomeRules.C.Hallow, sm.HolyTileCount, SceneMetrics.HallowTileThreshold, at));
						if (sm.EnoughTilesForCrimson) det.Add(BlockerDetail("猩红", BiomeRules.C.Crimson, sm.BloodTileCount, SceneMetrics.CrimsonTileThreshold, at));
						if (sm.EnoughTilesForCorruption) det.Add(BlockerDetail("腐化", BiomeRules.C.Corrupt, sm.EvilTileCount, SceneMetrics.CorruptionTileThreshold, at));
						why = "周围有" + string.Join("/", bad) + "方块，不算森林（" + string.Join("；", det) + "）";
						return false;
					}
					return true;
				case TeleportPylonType.Jungle: if (!sm.EnoughTilesForJungle) why = "周围丛林方块不够"; return sm.EnoughTilesForJungle;
				case TeleportPylonType.Snow: if (!sm.EnoughTilesForSnow) why = "周围雪方块不够"; return sm.EnoughTilesForSnow;
				case TeleportPylonType.Desert: if (!sm.EnoughTilesForDesert) why = "周围沙漠方块不够"; return sm.EnoughTilesForDesert;
				case TeleportPylonType.Hallow: if (!sm.EnoughTilesForHallow) why = "周围神圣方块不够"; return sm.EnoughTilesForHallow;
				case TeleportPylonType.GlowingMushroom when global::AiTerra.Terrain.RemixLayers.On && y >= Main.maxTilesY - 200:
					why = $"颠倒世界:蘑菇晶塔不能放在 {Main.maxTilesY - 200} 行以下(原版规则)"; return false;
				case TeleportPylonType.GlowingMushroom: if (!sm.EnoughTilesForGlowingMushroom) why = "周围发光蘑菇方块不够"; return sm.EnoughTilesForGlowingMushroom;
				case TeleportPylonType.Underground: if (y < Main.worldSurface) { why = "洞穴晶塔要在地表以下"; return false; } return true;
				case TeleportPylonType.Beach:
				{
					// 颠倒世界原版放宽:高度另外允许 rockLayer~maxTilesY-350,横向另外允许世界中间 43%~57% 以外
					bool remix = global::AiTerra.Terrain.RemixLayers.On;
					bool hOk = !(y > Main.worldSurface || y <= Main.worldSurface * 0.35) || remix && y > Main.rockLayer && y < Main.maxTilesY - 350;
					bool xOk = nearEdge || remix && (x < Main.maxTilesX * 0.43 || x > Main.maxTilesX * 0.57);
					if (!hOk) { why = remix ? $"颠倒世界:海洋晶塔要在地表那一层或 {(int)Main.rockLayer}~{Main.maxTilesY - 350} 行" : "海洋晶塔要在地表那一层"; return false; }
					if (!xOk) { why = remix ? "颠倒世界:海洋晶塔要在离世界边 380 格以内,或世界中间 43%~57% 以外" : "海洋晶塔要在离世界边 380 格以内"; return false; }
					return true;
				}
				default: return true;
			}
		}

		// 【森林晶塔被哪种方块判掉,具体在哪】(11-27 联机第五天 鱼 2/克:"周围有蘑菇方块，不算森林",主播只能自己去找)。
		// 扫描框和权重照原版:塔那格为中心 buffScanAreaWidth×Height(BiomeRules.ScanRect),每格 × TileID.Sets.XxxBiome 权重,海里的沙子不算。
		// net 用 SceneMetrics 里抵消后的数(神圣/腐化/猩红互相抵消),要降到门槛以下 = 至少清掉 net-门槛+1 个权重(一般 1 格 1 个)
		static string BlockerDetail(string name, BiomeRules.C c, int net, int thr, Point16 at)
		{
			var r = BiomeRules.ScanRect(at.X, at.Y);
			var pts = new List<(int x, int y, long d2)>();
			int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
			for (int x = r.Left; x < r.Right; x++)
				for (int y = r.Top; y < r.Bottom; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile) continue;
					int type = t.TileType;
					if (BiomeRules.W(c, type) <= 0) continue;
					if (TileID.Sets.isDesertBiomeSand[type] && WorldGen.oceanDepths(x, y)) continue;
					long dx = x - at.X, dy = y - at.Y;
					pts.Add((x, y, dx * dx + dy * dy));
					if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
				}
			int need = Math.Max(1, net - thr + 1);
			var sb = new StringBuilder();
			sb.Append(name).Append(' ').Append(net).Append(" 格(门槛 ").Append(thr).Append(")，至少清掉 ").Append(need).Append(" 格这一条就过了");
			sb.Append("；扫描框 x").Append(r.Left).Append('~').Append(r.Right - 1).Append(" y").Append(r.Top).Append('~').Append(r.Bottom - 1);
			if (pts.Count > 0)
			{
				sb.Append("，这种方块 ").Append(pts.Count).Append(" 格分布在 x").Append(minX).Append('~').Append(maxX).Append(" y").Append(minY).Append('~').Append(maxY);
				sb.Append("，离塔最近：").Append(string.Join(" ", pts.OrderBy(p => p.d2).Take(6).Select(p => $"({p.x},{p.y})")));
			}
			return sb.ToString();
		}

		public static bool AnyDanger() => NPC.AnyDanger(false, true);

		// 一座塔现在能不能用(做目标或者出发点);不能用就说为什么
		public static bool Usable(TeleportPylonInfo p, out string why)
		{
			if (!NpcsOk(p)) { why = $"附近有家的 NPC 不够（要 {NpcsNeeded(p)} 个，有 {NpcsAround(p)} 个）"; return false; }
			if (!BiomeOk(p.TypeOfPylon, p.PositionInTiles, out why)) return false;
			if (!NPC.downedPlantBoss && p.PositionInTiles.Y > Main.worldSurface
				&& Framing.GetTileSafely(p.PositionInTiles.X, p.PositionInTiles.Y).WallType == WallID.LihzahrdBrickUnsafe)
			{ why = "打世纪之花之前不能传进神庙"; return false; }
			why = ""; return true;
		}

		// 人够得着的塔(原版用 InInteractionRange + TileReachCheckSettings.Pylons,约 60 格)
		public static bool InReach(Player pl, TeleportPylonInfo p) => pl.InInteractionRange(p.PositionInTiles.X, p.PositionInTiles.Y, TileReachCheckSettings.Pylons);

		// 人身边的塔:原版是身边任意一座能用就能出发,所以优先挑能用的;都不能用就给最近那座(带原因)
		public static TeleportPylonInfo? NearPlayer(Player pl) => NearPlayer(pl, out _, out _);
		public static TeleportPylonInfo? NearPlayer(Player pl, out bool usable, out string why)
		{
			usable = false; why = "";
			TeleportPylonInfo? nearest = null; float bd = float.MaxValue;
			foreach (var p in All)
			{
				if (!InReach(pl, p)) continue;
				if (Usable(p, out _)) { usable = true; return p; }
				float d = TilesBetween(pl.Center, World(p));
				if (d < bd) { bd = d; nearest = p; }
			}
			if (nearest is { } n) Usable(n, out why);
			return nearest;
		}

		// 走过去出发用:最近的能用的塔,没有能用的就退回最近的(到了再报为什么不能用)
		public static TeleportPylonInfo? NearestUsable(Vector2 world, TeleportPylonInfo? except = null)
		{
			TeleportPylonInfo? best = null; float bd = float.MaxValue;
			foreach (var p in All)
			{
				if (except is { } e && e.Equals(p)) continue;
				if (!Usable(p, out _)) continue;
				float d = TilesBetween(world, World(p));
				if (d < bd) { bd = d; best = p; }
			}
			return best ?? Nearest(world, except);
		}

		public static TeleportPylonInfo? Nearest(Vector2 world, TeleportPylonInfo? except = null)
		{
			TeleportPylonInfo? best = null; float bd = float.MaxValue;
			foreach (var p in All)
			{
				if (except is { } e && e.Equals(p)) continue;
				float d = TilesBetween(world, World(p));
				if (d < bd) { bd = d; best = p; }
			}
			return best;
		}

		static string J(string s) => HttpServerSystem.JsonEscPublic(s);

		// 【选点】这一格能放哪些晶塔、哪些这个世界还没放过、各环境方块数和原版门槛、离世界边多远;
		// 以及地牢那一侧的海边在哪(主播 11-06:地牢那个点在地牢同侧的海边放海洋晶塔)
		public static string SiteJson(Point16 at)
		{
			var sm = Scan(at);
			var valid = new List<TeleportPylonType>();
			var whyNot = new List<string>();
			foreach (var k in Kinds)
			{
				if (k.Type == TeleportPylonType.Victory) continue;
				if (BiomeOk(k.Type, at, sm, out string why)) valid.Add(k.Type);
				else whyNot.Add($"\"{J(Name(k.Type))}\":\"{J(why)}\"");
			}
			string layer = at.Y > Main.UnderworldLayer ? "地狱" : at.Y > Main.worldSurface ? "地下" : "地表";
			int edge = Math.Min(at.X, Main.maxTilesX - 1 - at.X);
			string C(int have, int need) => $"{{\"have\":{have},\"need\":{need}}}";
			bool left = Main.dungeonX < Main.maxTilesX / 2;
			var sb = new StringBuilder("{\"ok\":true,\"at\":[").Append(at.X).Append(',').Append(at.Y).Append("],\"layer\":\"").Append(layer)
				.Append("\",\"edge_dist\":").Append(edge)
				.Append(",\"valid\":[").Append(string.Join(",", valid.Select(t => "\"" + J(Name(t)) + "\""))).Append(']')
				.Append(",\"valid_unused\":[").Append(string.Join(",", valid.Where(t => Existing(t) == null).Select(t => "\"" + J(Name(t)) + "\""))).Append(']')
				.Append(",\"why_not\":{").Append(string.Join(",", whyNot)).Append('}')
				.Append(",\"counts\":{\"丛林\":").Append(C(sm.JungleTileCount, SceneMetrics.JungleTileThreshold))
				.Append(",\"雪\":").Append(C(sm.SnowTileCount, SceneMetrics.SnowTileThreshold))
				.Append(",\"沙漠\":").Append(C(sm.SandTileCount, SceneMetrics.DesertTileThreshold))
				.Append(",\"神圣\":").Append(C(sm.HolyTileCount, SceneMetrics.HallowTileThreshold))
				.Append(",\"蘑菇\":").Append(C(sm.MushroomTileCount, SceneMetrics.MushroomTileThreshold))
				.Append(",\"腐化\":").Append(C(sm.EvilTileCount, SceneMetrics.CorruptionTileThreshold))
				.Append(",\"猩红\":").Append(C(sm.BloodTileCount, SceneMetrics.CrimsonTileThreshold)).Append('}')
				.Append(",\"dungeon\":[").Append(Main.dungeonX).Append(',').Append(Main.dungeonY).Append(']')
				.Append(",\"dungeon_side_ocean\":{\"side\":\"").Append(left ? "左" : "右").Append("\",\"x_range\":[")
				.Append(left ? 0 : Main.maxTilesX - 380).Append(',').Append(left ? 379 : Main.maxTilesX - 1).Append("],\"y_range\":[")
				.Append((int)(Main.worldSurface * 0.35) + 1).Append(',').Append((int)Main.worldSurface).Append("],\"note\":\"地牢那个点在这一侧海边的地表放海洋晶塔\"}}");
			return sb.ToString();
		}

		// 放不下时看看附近每个位置被哪条拦住(和 StationPlace.FindSpot 同一个窗口:左右 25、上下 8)
		public static string Probe(Player pl, int itemId)
		{
			int cx = (int)(pl.Center.X / 16), cy = (int)((pl.position.Y + pl.height) / 16) - 1;
			var why = new Dictionary<string, int>();
			int ok = 0;
			for (int dx = -25; dx <= 25; dx++)
				for (int dy = -8; dy <= 8; dy++)
				{
					if (PlaceSpot.Check(itemId, cx + dx, cy + dy, PlaceSpot.Fill.Block, out var b)) { ok++; continue; }
					why[b.Detail] = why.GetValueOrDefault(b.Detail) + 1;
				}
			return "{\"ok_spots\":" + ok + ",\"why\":{" + string.Join(",", why.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"\"{J(kv.Key)}\":{kv.Value}")) + "}}";
		}

		public static string ListJson()
		{
			var pl = Main.LocalPlayer;
			var near = pl != null && pl.active ? NearPlayer(pl) : null;
			var sb = new StringBuilder("{\"ok\":true,\"count\":").Append(All.Count)
				.Append(",\"near\":").Append(near is { } n0 ? "\"" + J(Name(n0.TypeOfPylon)) + "\"" : "null")
				.Append(",\"danger\":").Append(AnyDanger() ? "true" : "false").Append(",\"pylons\":[");
			bool first = true;
			foreach (var p in All.OrderBy(x => x.TypeOfPylon))
			{
				bool ok = Usable(p, out string why);
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"name\":\"").Append(J(Name(p.TypeOfPylon))).Append("\",\"type\":\"").Append(TypeText(p.TypeOfPylon))
					.Append("\",\"at\":[").Append(p.PositionInTiles.X).Append(',').Append(p.PositionInTiles.Y).Append(']')
					.Append(",\"dist\":").Append(pl != null ? (int)TilesBetween(pl.Center, World(p)) : -1)
					.Append(",\"npcs\":").Append(NpcsAround(p)).Append(",\"npcs_needed\":").Append(NpcsNeeded(p))
					.Append(",\"usable\":").Append(ok ? "true" : "false").Append(",\"why\":\"").Append(J(why)).Append("\"}");
			}
			sb.Append("],\"missing\":[").Append(string.Join(",", Kinds.Where(k => Existing(k.Type) == null).Select(k => "\"" + J(Lang.GetItemNameValue(k.Item)) + "\""))).Append("]}");
			return sb.ToString();
		}

		// 【寻路前提醒能不能坐晶塔】走过去要 direct 格;坐塔 = 走到最近的塔 60 格内 + 从离目标最近的塔走过去。
		// 明显省(少一半以上、省 150 格以上;11-28 起按 PylonRoute 的等效格比,不按直线)才提醒;只看 NPC 够不够,环境没扫(扫一遍要几毫秒,寻路这里不等)
		public static string Hint(Player pl, int gx, int gy)
		{
			if (pl == null || All.Count < 2) return null;
			var goal = new Vector2(gx * 16 + 8, gy * 16 + 8);
			float direct = TilesBetween(pl.Center, goal);
			if (direct < 250) return null;
			var from = Nearest(pl.Center);
			if (from is not { } a) return null;
			var to = Nearest(goal, a);
			if (to is not { } b) return null;
			float walkA = Math.Max(0, TilesBetween(pl.Center, World(a)) - 55);
			float walkB = TilesBetween(World(b), goal);
			// 【按路况估,不按直线】(11-28 G3 二次,11-27 克去附魔剑冢:提示"传到丛林晶塔,再走 543 格;直接走要 1694 格",
			// 丛林晶塔 (5344,660) 在地下、克在地表会飞,照提示坐过去要在地下挖着走,反而慢)。
			// 两头都换成 PylonRoute 的等效地表走路格(会飞的地表段打折、地下段 ×地下系数),门槛不变:省一半以上、省 150 等效格以上才提示。
			// 提示里报的格数也是等效格,另附直线格数
			float mul = PylonRoute.BeginEstimate(pl);
			float costDirect = PylonRoute.EstimateLeg(pl.Center, goal, mul);
			float costA = walkA > 0 ? PylonRoute.EstimateLeg(pl.Center, World(a), mul) : 0f;
			float costB = PylonRoute.EstimateLeg(World(b), goal, mul);
			float via = costA + costB;
			if (via > costDirect * 0.5f || costDirect - via < 150) return null;
			if (!NpcsOk(a) || !NpcsOk(b)) return null;
			int depthB = PylonRoute.DepthOf(World(b));
			return $"可以坐晶塔：{(walkA > 0 ? $"先走 {(int)walkA} 格到{Name(a.TypeOfPylon)}，" : $"人就在{Name(a.TypeOfPylon)}旁边，")}传到{Name(b.TypeOfPylon)}{(depthB > 0 ? $"(在地下 {depthB} 行)" : "")}，再走 {(int)walkB} 格；"
				+ $"按路况估坐塔约 {(int)via}、直接走约 {(int)costDirect}(直线 {(int)direct} 格)。用 /pylon_go {{\"to\":\"{Name(b.TypeOfPylon)}\"}}";
		}
	}
}
