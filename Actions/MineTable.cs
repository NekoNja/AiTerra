using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace AiTerra
{
	// 挖掘查询表:物品 id → 挖哪种格能掉它。/mine_lookup 用名字查出物品 id,/mine_item 拿 id 反过来找格子挖。
	// 表现场从游戏数据建:能放置的物品(createTile)放下去是哪种格,挖掉就掉回它。
	// 放不下去、只能挖出来的,以及同一个 TileID 按样式掉不同东西的,照原版 WorldGen.KillTile_GetItemDrops 手工补(IL 核过)
	public static class MineTable
	{
		public sealed class Source
		{
			public int Item, Type;
			public int Style = -1;                                    // TileObjectData 样式,-1 = 不分样式
			public int FxMin = int.MinValue, FxMax = int.MaxValue;   // frameX 区间 [min, max)
			public bool Verified;                                     // 手工核过的原版掉落

			public bool Matches(Tile t)
			{
				if (!t.HasTile || t.TileType != Type || t.TileFrameX < FxMin || t.TileFrameX >= FxMax) return false;
				return Style < 0 || TileObjectData.GetTileStyle(t) == Style;
			}
		}

		// 原版 KillTile_GetItemDrops 里核过的(11-08):
		// 129 Crystals:frameX >= 324 掉 4988 明胶水晶,其余掉 502 水晶碎块,同一种格靠样式分
		// 624 AbigailsFlower 掉 5114 阿比盖尔的花;51 Cobweb 掉 150 蛛网
		static readonly Source[] Hand =
		{
			new() { Item = ItemID.QueenSlimeCrystal, Type = TileID.Crystals, FxMin = 324, Verified = true },
			new() { Item = ItemID.CrystalShard, Type = TileID.Crystals, FxMax = 324, Verified = true },
			new() { Item = ItemID.AbigailsFlower, Type = TileID.AbigailsFlower, Verified = true },
			new() { Item = ItemID.Cobweb, Type = TileID.Cobweb, Verified = true },
			// 蜂巢块(11-16 联机第三天 bug 12:按物品 1124 报"不在表里")。蜂巢块原版不能直接放,是蜂巢魔杖的弹药,反查 createTile 查不到;挖 225 号蜂巢格掉它
			new() { Item = ItemID.Hive, Type = TileID.Hive },
			// 发光蘑菇 183(11-09 直播核过 KillTile_GetItemDrops):71 小蘑菇每碎一格 1/40 掉蘑菇草种子、否则 1/2 掉发光蘑菇;
			// 528 蘑菇藤 1/2 掉。72 大蘑菇也掉,但那是树,要斧子,走 /chop。
			// 它的 createTile 是 190 蘑菇块,以前只认那个:范围里没人放过蘑菇块就报没有,有的话挖的是盖的东西(见下面 OnlyHand)
			new() { Item = ItemID.GlowingMushroom, Type = 71, Verified = true },
			new() { Item = ItemID.GlowingMushroom, Type = 528, Verified = true },
			// 石头里的宝石矿(11-08 宝石树研究时补):宝石的 createTile 是放置出来的 178 号,只认那个找不到矿
			// 63~68 掉 type-63+177(KillTile_GetItemDrops,11-22 核过),566 掉 999 琥珀
			new() { Item = ItemID.Sapphire, Type = TileID.Sapphire, Verified = true },
			new() { Item = ItemID.Ruby, Type = TileID.Ruby, Verified = true },
			new() { Item = ItemID.Emerald, Type = TileID.Emerald, Verified = true },
			new() { Item = ItemID.Topaz, Type = TileID.Topaz, Verified = true },
			new() { Item = ItemID.Amethyst, Type = TileID.Amethyst, Verified = true },
			new() { Item = ItemID.Diamond, Type = TileID.Diamond, Verified = true },
			new() { Item = ItemID.Amber, Type = TileID.AmberStoneBlock, Verified = true },
			// 洞里地上露出的宝石 178 ExposedGems(11-22):以前从宝石的 createTile 自动建,不分样式,查钻石找到的全是紫晶。
			// 原版 KillTile_GetItemDrops case 178 按 frameX/18:0 紫晶、1 黄玉、2 蓝玉、3 翡翠、4 红玉、5 钻石、6 琥珀(1.4.5.8 反编译核过)。
			// 进了手工表,178 就不再按 createTile 自动建(handTypes)
			new() { Item = ItemID.Amethyst, Type = TileID.ExposedGems, FxMin = 0, FxMax = 18, Verified = true },
			new() { Item = ItemID.Topaz, Type = TileID.ExposedGems, FxMin = 18, FxMax = 36, Verified = true },
			new() { Item = ItemID.Sapphire, Type = TileID.ExposedGems, FxMin = 36, FxMax = 54, Verified = true },
			new() { Item = ItemID.Emerald, Type = TileID.ExposedGems, FxMin = 54, FxMax = 72, Verified = true },
			new() { Item = ItemID.Ruby, Type = TileID.ExposedGems, FxMin = 72, FxMax = 90, Verified = true },
			new() { Item = ItemID.Diamond, Type = TileID.ExposedGems, FxMin = 90, FxMax = 108, Verified = true },
			new() { Item = ItemID.Amber, Type = TileID.ExposedGems, FxMin = 108, FxMax = 126, Verified = true },
			// 【挖植物得到的】(11-19 联机第五天 克 bug 12:/mine_item {"item":1291} 生命果回 not_in_table,只能 /find_tiles LifeFruit + /mine_tile)。
			// 这些东西本身放不下去(没有 createTile)或者放下去的是另一种格(草药种子→82 未成熟草药),反查查不到。IL 核过(tML 2026.8):
			//   · 236 LifeFruit:WorldGen.CheckJunglePlant 里 type==236 → NewItem 1291 生命果(2×2,挖哪格都整个掉)
			//   · 83 MatureHerbs / 84 BloomingHerbs:KillTile_GetItemDrops 按 frameX/18 = 样式 → 313+样式(太阳花…火焰花),样式 6 → 2358 寒颤棘
			//   · 61 JunglePlants:frameX==144 → 331 丛林孢子(2~3 个);frameX==162 → 223 大自然的恩赐
			// 世纪之花球茎(238)主播说不要加:按物品挖会顺手把球茎敲了,引出世纪之花
			new() { Item = ItemID.LifeFruit, Type = TileID.LifeFruit, Verified = true },
			new() { Item = ItemID.JungleSpores, Type = TileID.JunglePlants, FxMin = 144, FxMax = 162, Verified = true },
			new() { Item = ItemID.NaturesGift, Type = TileID.JunglePlants, FxMin = 162, FxMax = 180, Verified = true },
			new() { Item = ItemID.Daybloom, Type = TileID.MatureHerbs, FxMax = 18, Verified = true },
			new() { Item = ItemID.Daybloom, Type = TileID.BloomingHerbs, FxMax = 18, Verified = true },
			new() { Item = ItemID.Moonglow, Type = TileID.MatureHerbs, FxMin = 18, FxMax = 36, Verified = true },
			new() { Item = ItemID.Moonglow, Type = TileID.BloomingHerbs, FxMin = 18, FxMax = 36, Verified = true },
			new() { Item = ItemID.Blinkroot, Type = TileID.MatureHerbs, FxMin = 36, FxMax = 54, Verified = true },
			new() { Item = ItemID.Blinkroot, Type = TileID.BloomingHerbs, FxMin = 36, FxMax = 54, Verified = true },
			new() { Item = ItemID.Deathweed, Type = TileID.MatureHerbs, FxMin = 54, FxMax = 72, Verified = true },
			new() { Item = ItemID.Deathweed, Type = TileID.BloomingHerbs, FxMin = 54, FxMax = 72, Verified = true },
			new() { Item = ItemID.Waterleaf, Type = TileID.MatureHerbs, FxMin = 72, FxMax = 90, Verified = true },
			new() { Item = ItemID.Waterleaf, Type = TileID.BloomingHerbs, FxMin = 72, FxMax = 90, Verified = true },
			new() { Item = ItemID.Fireblossom, Type = TileID.MatureHerbs, FxMin = 90, FxMax = 108, Verified = true },
			new() { Item = ItemID.Fireblossom, Type = TileID.BloomingHerbs, FxMin = 90, FxMax = 108, Verified = true },
			new() { Item = ItemID.Shiverthorn, Type = TileID.MatureHerbs, FxMin = 108, FxMax = 126, Verified = true },
			new() { Item = ItemID.Shiverthorn, Type = TileID.BloomingHerbs, FxMin = 108, FxMax = 126, Verified = true },
			// 地牢书架上的书 50(11-22):frameX == 90 掉 165 水矢,其余掉 149 书(KillTile_GetItemDrops case 50,tML 1.4.4.9 核过)。
			// 水矢不能放置,反查查不到;按物品挖 165 会转给 /water_bolt(先查骷髅王、全图找),见 Actions/WaterBolt.cs
			new() { Item = ItemID.WaterBolt, Type = TileID.Books, FxMin = 90, FxMax = 108, Verified = true },
			new() { Item = ItemID.Book, Type = TileID.Books, FxMax = 90, Verified = true },
			new() { Item = ItemID.Book, Type = TileID.Books, FxMin = 108, Verified = true },
			// 【生命水晶 / 魔力水晶】(11-23 大师档第一天 克 bug 14:/mine_item {"item":29} 报 not_in_table,要 {"tile":12} 才行)。
			// 这两个物品是吃的、放不下去(没有 createTile),反查查不到。原版 WorldGen.Check2x2(1.4.5.8 反编译核过):
			// 12 Heart 碎了 NewItem 29 生命水晶;639 ManaCrystal 碎了 NewItem 109 魔力水晶。665 生命水晶巨石是机关,不进表
			new() { Item = ItemID.LifeCrystal, Type = TileID.Heart, Verified = true },
			new() { Item = ItemID.ManaCrystal, Type = 639, Verified = true },
		};

		// 放下去的格和挖掉掉的东西对不上的,不进表:种子(草种子挖掉草掉土)、树苗、未成熟的草药
		static readonly HashSet<int> NotReverse = new() { TileID.Saplings, TileID.ImmatureHerbs };

		// 只按手工表找的物品:放下去的那种格是人盖出来的(蘑菇块),野外要找的是长出来的那种
		static readonly HashSet<int> OnlyHand = new() { ItemID.GlowingMushroom };

		static Dictionary<int, List<Source>> _byItem;

		static Dictionary<int, List<Source>> Table()
		{
			if (_byItem != null) return _byItem;
			var t = new Dictionary<int, List<Source>>();
			var handTypes = new HashSet<int>(Hand.Select(h => h.Type));
			foreach (var h in Hand) if (h.Type < TileLoader.TileCount) Add(t, h);
			for (int id = 1; id < ItemLoader.ItemCount; id++)
			{
				if (!ContentSamples.ItemsByType.TryGetValue(id, out var it) || it.createTile < 0) continue;
				// 手工补过的格按手工的来:水晶碎块的 createTile 也是 129,照它认会把明胶水晶一起挖
				if (handTypes.Contains(it.createTile) || NotReverse.Contains(it.createTile) || OnlyHand.Contains(id)) continue;
				if (it.tileWand >= 0 || ItemID.Sets.GrassSeeds[id]) continue;
				int style = TileObjectData.GetTileData(it.createTile, it.placeStyle) != null ? it.placeStyle : -1;
				Add(t, new Source { Item = id, Type = it.createTile, Style = style });
			}
			return _byItem = t;
		}

		static void Add(Dictionary<int, List<Source>> t, Source s)
		{
			if (!t.TryGetValue(s.Item, out var l)) t[s.Item] = l = new List<Source>();
			l.Add(s);
		}

		public static List<Source> ForItem(int item) => Table().TryGetValue(item, out var l) ? l : new List<Source>();

		public static Source ForTile(int type) => new() { Item = 0, Type = type };

		public static string ItemName(int id) => id > 0 && id < ItemLoader.ItemCount ? Lang.GetItemNameValue(id) : "";

		public static string ItemKey(int id)
		{
			if (id < ItemID.Count) return ItemID.Search.TryGetName(id, out string n) ? n : "";
			return ItemLoader.GetItem(id)?.Name ?? "";
		}

		public static string TileName(int type) => TileID.Search.TryGetName(type, out string n) ? n : TileLoader.GetTile(type)?.Name ?? type.ToString();

		static string Norm(string s) => (s ?? "").Replace(" ", "").Replace("'", "").Replace("’", "").Replace("_", "").ToLowerInvariant();

		// 3 一模一样;2 名字里有查的字;1 查的字里有这个名字(查"蜘蛛网"能对上"蛛网")
		static int Level(string name, string q)
		{
			string n = Norm(name);
			if (n.Length == 0 || q.Length == 0) return 0;
			if (n == q) return 3;
			if (n.Contains(q)) return 2;
			if (n.Length >= 2 && q.Contains(n)) return 1;
			return 0;
		}

		public static List<(int item, int level)> MatchItems(string query)
		{
			string q = Norm(query);
			var hits = new List<(int item, int level)>();
			foreach (int id in Table().Keys)
			{
				int lv = Math.Max(Level(ItemName(id), q), Level(ItemKey(id), q));
				// 宝石的常用中文名(11-22:这个游戏里 178 显示"鲁比"、177 显示"萨菲",查"红玉""蓝玉"对不上)
				if (GemTrees.ByItem(id) is { } gem) lv = Math.Max(lv, Level(gem.Zh, q));
				if (lv > 0) hits.Add((id, lv));
			}
			return hits;
		}

		public static List<(int type, int level)> MatchTiles(string query)
		{
			string q = Norm(query);
			var hits = new List<(int type, int level)>();
			for (int type = 0; type < TileLoader.TileCount; type++)
			{
				int lv = Level(TileName(type), q);
				if (lv > 0) hits.Add((type, lv));
			}
			return hits;
		}

		// 范围内能掉这个东西的格。多格的东西(箱子、家具)只留左上角一格,挖哪格都是整个掉
		public static List<(int x, int y)> Scan(IReadOnlyList<Source> sources, int cx, int cy, int radius)
		{
			var found = new List<(int x, int y)>();
			var seen = new HashSet<(int, int)>();
			var types = new HashSet<int>(sources.Select(s => s.Type));
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = cy - radius; y <= cy + radius; y++)
				{
					if (!Predicates.InBounds(x, y)) continue;
					var t = Main.tile[x, y];
					if (!t.HasTile || !types.Contains(t.TileType) || t.IsActuated) continue;
					bool hit = false;
					foreach (var s in sources) if (s.Matches(t)) { hit = true; break; }
					if (!hit) continue;
					var cell = (x, y);
					if (TileObjectData.GetTileData(t) != null)
					{
						var a = TileObjectData.TopLeft(x, y);
						cell = (a.X, a.Y);
					}
					if (seen.Add(cell)) found.Add(cell);
				}
			return found;
		}

		static bool InHive(int x, int y)
		{
			for (int dx = -2; dx <= 2; dx++)
				for (int dy = -2; dy <= 2; dy++)
				{
					int ax = x + dx, ay = y + dy;
					if (Predicates.InBounds(ax, ay) && Main.tile[ax, ay].HasTile && Main.tile[ax, ay].TileType == TileID.Hive) return true;
				}
			return false;
		}

		// Diggable 的两种"不可破坏墙"原因(也是 DiggableIn 里 no 表的键)
		public const string WallHere = "unbreakable_wall";
		public const string WallBehind = "behind_unbreakable_wall";

		// 开工回包:因为不可破坏墙跳过了几处(no 表里那两个键),没有就空串
		static string WallJson(Dictionary<string, int> no)
		{
			if (no == null) return "";
			int here = no.GetValueOrDefault(WallHere), behind = no.GetValueOrDefault(WallBehind);
			if (here + behind == 0) return "";
			return ",\"unbreakable_wall_skipped\":" + (here + behind) + ",\"unbreakable_wall_note\":\"" + HttpServerSystem.JsonEscPublic(WallNote(here, behind)) + "\"";
		}

		// cannot_dig 报错后面接的一句(都挖不了时)
		static string WallCannotNote(Dictionary<string, int> no)
		{
			int here = no?.GetValueOrDefault(WallHere) ?? 0, behind = no?.GetValueOrDefault(WallBehind) ?? 0;
			return here + behind == 0 ? "" : "。" + WallNote(here, behind);
		}

		static string WallNote(int here, int behind) =>
			$"跳过 {here + behind} 处:{(here > 0 ? $"{here} 处本身在{UnbreakableWall.Name}前面" : "")}{(here > 0 && behind > 0 ? "、" : "")}{(behind > 0 ? $"{behind} 处和人隔着{UnbreakableWall.Name}(封锁圈里外)" : "")}。"
			+ $"这是 1.4.5 双地牢种子的封锁墙,挖不动、炸不掉,打倒对应 boss(按档:世吞/克脑、蜂王、骷髅王/肉山、任一新三王/史莱姆皇后)后才解封";

		// 挖得动、不在自己的建筑和蜂巢里。锤类(暗影珠、祭坛)按锤子算,别的按镐算
		public static bool Diggable(int x, int y, out string why)
		{
			why = "";
			var t = Main.tile[x, y];
			if (Blueprints.ProtectsFromNav(x, y)) { why = "protected"; return false; }
			// 要挖的就是蜂巢块本身(11-16 bug 12:按 tile 225 报"找到 436 处 Hive,都挖不了")不拦;别的东西挨着蜂巢才不挖(里面有蜂蜜、幼虫)
			if (t.TileType != TileID.Hive && InHive(x, y)) { why = "hive"; return false; }
			// 12-02 bug 8:1.4.5 不可破坏墙(双地牢封锁墙)。格子本身在墙前面:什么镐/锤都挖不动;
			// 人和这格一个在封锁圈里一个在外面:挖不过去,走过去也是在墙上硬挖(克 (2672,1106) 那次),跳过
			if (UnbreakableWall.At(x, y)) { why = WallHere; return false; }
			if (UnbreakableWall.BehindFromPlayer(x, y)) { why = WallBehind; return false; }
			if (Main.tileHammer[t.TileType]) return true;
			if (DigTable.CostFrames(x, y) >= DigTable.Unmineable)
			{
				why = !WorldGen.CanKillTile(x, y) ? "blocked" : PickNeed.MinPick(x, y) > 0 ? $"pickaxe_too_weak(要镐力 {PickNeed.MinPick(x, y)})" : "pickaxe_too_weak";
				return false;
			}
			return true;
		}

		static int Dist(int x, int y, int cx, int cy) => Math.Abs(x - cx) + Math.Abs(y - cy);

		// /mine_lookup:名字 → 物品 id,附上挖哪种格、身边 radius 格内有几处、最近一处在哪
		public static string LookupJson(string query, int radius)
		{
			var p = Main.LocalPlayer;
			int cx = p == null ? 0 : (int)(p.Center.X / 16f), cy = p == null ? 0 : (int)(p.Center.Y / 16f);
			var items = MatchItems(query);
			int best = items.Count == 0 ? 0 : items.Max(h => h.level);
			// 有一模一样的就只报一模一样的,不然"水晶"会带出一大串
			var shown = items.Where(h => h.level == best).Select(h => h.item).ToList();
			var rows = new List<(int item, int near, (int x, int y)? nearest)>();
			foreach (int id in shown)
			{
				var cells = p == null ? new List<(int x, int y)>() : Scan(ForItem(id), cx, cy, radius);
				(int x, int y)? nearest = cells.Count == 0 ? null : cells.OrderBy(c => Dist(c.x, c.y, cx, cy)).First();
				rows.Add((id, cells.Count, nearest));
			}
			rows = rows.OrderByDescending(r => r.near > 0).ThenBy(r => ItemName(r.item).Length).Take(12).ToList();

			var sb = new StringBuilder("{\"ok\":true,\"q\":\"").Append(HttpServerSystem.JsonEscPublic(query)).Append("\",\"radius\":").Append(radius).Append(",\"items\":[");
			for (int i = 0; i < rows.Count; i++)
			{
				var (id, near, nearest) = rows[i];
				if (i > 0) sb.Append(',');
				var srcs = ForItem(id);
				sb.Append("{\"item\":").Append(id)
				  .Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(ItemName(id))).Append('"')
				  .Append(",\"key\":\"").Append(HttpServerSystem.JsonEscPublic(ItemKey(id))).Append('"')
				  .Append(",\"tile\":").Append(srcs[0].Type)
				  .Append(",\"tile_name\":\"").Append(HttpServerSystem.JsonEscPublic(TileName(srcs[0].Type))).Append('"')
				  .Append(",\"verified\":").Append(srcs[0].Verified ? "true" : "false")
				  .Append(",\"near\":").Append(near);
				if (nearest is { } n) sb.Append(",\"nearest\":{\"x\":").Append(n.x).Append(",\"y\":").Append(n.y).Append(",\"dist\":").Append(Dist(n.x, n.y, cx, cy)).Append('}');
				// 宝石(11-22):再报身边几棵这种宝石树、最近一棵。砍树走 /gem_trees
				sb.Append(GemTrees.LookupExtra(id, radius));
				sb.Append('}');
			}
			sb.Append(']');
			if (items.Count > rows.Count) sb.Append(",\"more\":").Append(items.Count - rows.Count);
			// 物品表里查不到时,再按原版方块英文名找,给 /mine_item 的 tile 用
			if (rows.Count == 0)
			{
				var tiles = MatchTiles(query);
				int tb = tiles.Count == 0 ? 0 : tiles.Max(h => h.level);
				sb.Append(",\"tiles\":[");
				bool first = true;
				foreach (var (type, _) in tiles.Where(h => h.level == tb).Take(8))
				{
					if (!first) sb.Append(',');
					first = false;
					sb.Append("{\"tile\":").Append(type).Append(",\"tile_name\":\"").Append(HttpServerSystem.JsonEscPublic(TileName(type))).Append("\"}");
				}
				sb.Append(']');
			}
			return sb.Append('}').ToString();
		}

		// item 给物品 id(从 /mine_lookup 查);没有对应物品的格用 tile 直接给 TileID
		public static bool Resolve(int? item, int? tile, out List<Source> sources, out string label, out string why)
		{
			sources = null;
			label = "";
			why = "";
			if (item is int id)
			{
				if (id <= 0 || id >= ItemLoader.ItemCount) { why = "unknown_item"; return false; }
				sources = ForItem(id);
				label = ItemName(id);
				if (sources.Count == 0)
				{
					why = $"not_in_table: {label}({id}) 表里没有,不是挖格子得来的。原版方块可以用 tile 直接给 TileID";
					// 12-04 #46:有怪掉它就指到 /hunt want_items(HTTP 回包另带 hint / droppers,见 HttpServerSystem /mine_item)
					if (ItemDropHint.ForItem(id) is { } dh) why += "。" + dh.hint;
					return false;
				}
				return true;
			}
			if (tile is int tt)
			{
				if (tt < 0 || tt >= TileLoader.TileCount) { why = "unknown_tile"; return false; }
				sources = new List<Source> { ForTile(tt) };
				label = TileName(tt);
				return true;
			}
			why = "bad_params: 要给 item 或 tile";
			return false;
		}

		// /mine_item 的选项(11-19 联机第五天 克 bug 7 / 鱼 bug 4 / 鱼想要的"矿进虚空袋" / 克想要第 5 条"挖够就熔")
		public sealed class MineOpts
		{
			// 半径内没有(或者都挖完、都走不到)时自动放宽搜索半径,一直放宽到 MaxRadius。只在给了 count 时放宽:
			// count 不给的意思是"把这片范围里的全挖完",不该越挖越远
			// 11-30 传奇档 bug 1:调用方给了 radius,HTTP 那边默认 Expand=false(radius 当硬上限),要放宽另给 expand:true / max_radius
			public bool Expand = true;
			public int MaxRadius = 1000;
			public bool RadiusGiven;   // 调用方给没给 radius(只用来写回包说明)
			// 背包快满时把挖到的(和别的该存的)存进虚空袋;null = 身上有虚空袋就开
			public bool? ToVoid;
			// 挖完把矿熔成锭(找这种矿的熔炼配方,不在熔炉旁就走去 250 格内最近的熔炉)
			public bool Smelt;
			// 危险群系(11-23):默认按进度和装备排除/往后排,allow_biomes 放行。见 MineDanger
			public MineDanger.Ctx Danger;
		}

		// 上一次 /mine_item 开工的说明(候选格和群系、危险群系去掉了多少),HTTP 回包接在 {"ok":true 后面。只在主线程读写
		public static string LastStartJson = "";

		// 开工回包:候选里按"距离 + 危险加分"最先挑的几格,各在哪个群系
		// 11-30 传奇档 bug 1:回包写清实际用的半径、能不能再放宽(radius 实际在用的,radius_asked 调用方给的/默认 40,max_radius 最远放宽到哪)
		static string StartJson(List<(int x, int y)> ok, int cx, int cy, int r, MineDanger.Ctx d, int asked = -1, int maxR = -1, MineOpts opt = null)
		{
			var p = Main.LocalPlayer;
			int px = p == null ? cx : (int)(p.Center.X / 16f), py = p == null ? cy : (int)(p.Center.Y / 16f);
			var sb = new StringBuilder(",\"radius\":").Append(r);
			if (asked >= 0)
			{
				sb.Append(",\"radius_asked\":").Append(asked).Append(",\"max_radius\":").Append(System.Math.Max(r, maxR))
				  .Append(",\"expand\":").Append(maxR > asked ? "true" : "false");
				string note = maxR <= asked && opt != null && opt.Expand
					? $"没给 count:只挖 ({cx},{cy}) 周围 {r} 格内的,不往外放宽(要放宽得给 count)"
					: maxR <= asked
					? $"只在 ({cx},{cy}) 周围 {r} 格内挑(radius 是硬上限,不会往外跑);要往外找发 expand:true(放宽到 1000 格)或 max_radius:N"
					: opt != null && !opt.RadiusGiven
						? $"没给 radius:从 {asked} 格起找,这次用到 {r} 格,不够还会放宽到 {maxR} 格;要限死范围给 radius"
						: $"给了 expand/max_radius:从 {asked} 格起,这次用到 {r} 格,不够还会放宽到 {maxR} 格";
				sb.Append(",\"radius_note\":\"").Append(HttpServerSystem.JsonEscPublic(note)).Append('"');
			}
			sb.Append(",\"candidates\":").Append(ok.Count).Append(",\"first\":[");
			int i = 0;
			foreach (var c in ok.OrderBy(c => Dist(c.x, c.y, px, py) + (d?.Penalty(c.x, c.y) ?? 0)).Take(6))
			{
				if (i++ > 0) sb.Append(',');
				sb.Append("{\"x\":").Append(c.x).Append(",\"y\":").Append(c.y).Append(",\"dist\":").Append(Dist(c.x, c.y, px, py));
				if (d != null) sb.Append(d.CellJson(c.x, c.y));
				sb.Append('}');
			}
			sb.Append(']');
			if (d != null)
			{
				if (d.Excluded.Count > 0) sb.Append(",\"danger_excluded\":").Append(d.ExcludedJson())
					.Append(",\"danger_note\":\"").Append(HttpServerSystem.JsonEscPublic(d.ExcludedNote())).Append('"');
				if (d.AllowAll || d.Allow.Count > 0) sb.Append(",\"allow_biomes\":[").Append(d.AllowAll ? "\"all\"" : string.Join(",", d.Allow.Select(a => "\"" + a + "\""))).Append(']');
				if (d.BadAllow.Count > 0) sb.Append(",\"allow_biomes_unknown\":\"").Append(HttpServerSystem.JsonEscPublic(string.Join("、", d.BadAllow))).Append('"');
				// 11-30:挨着岩浆/机关跳过了几条矿脉
				if (d.HazardCells > 0) sb.Append(",\"hazard_skipped\":").Append(d.HazardJson())
					.Append(",\"hazard_note\":\"").Append(HttpServerSystem.JsonEscPublic(d.HazardNote())).Append('"');
			}
			return sb.ToString();
		}

		// 放宽搜索半径的台阶:40 → 150 → 300 → 600 → 1000(再大按两倍)
		public static int NextRadius(int r) => r < 150 ? 150 : r < 300 ? 300 : r < 600 ? 600 : r < 1000 ? 1000 : r * 2;

		// 范围里挖得动的格(自己盖的、蜂巢里的、镐挖不动的不要)。no 记下每种挖不了的原因有几格
		// danger 给了:危险群系里的默认去掉(记在 danger.Excluded 里,也算进 no 的"危险群系")
		static List<(int x, int y)> DiggableIn(List<Source> sources, int cx, int cy, int radius, out int found, Dictionary<string, int> no = null, MineDanger.Ctx danger = null)
		{
			var all = Scan(sources, cx, cy, radius);
			found = all.Count;
			danger?.Excluded.Clear();
			danger?.ExcludedAt.Clear();
			danger?.HazardReset();
			var ok = new List<(int x, int y)>();
			foreach (var c in all)
				if (!Diggable(c.x, c.y, out string w)) { if (no != null) no[w] = no.GetValueOrDefault(w) + 1; }
				else if (danger != null && danger.Excludes(c.x, c.y)) { if (no != null) no["危险群系"] = no.GetValueOrDefault("危险群系") + 1; }
				// 11-30 传奇档 bug 1:挨着一大片岩浆、机关(压力板/炸药/巨石)的格默认不挖
				else if (danger != null && danger.HazardExcludes(c.x, c.y)) { if (no != null) no["挨着岩浆/机关"] = no.GetValueOrDefault("挨着岩浆/机关") + 1; }
				else ok.Add(c);
			// 【12-01 实测】整条矿脉一起跳:(2990,603) 那条铂金离岩浆湖 11 格的格被排除了,同一条西头 (2986,603) 离 13 格又被挑上,
			// 人走过去挖到东头照样打通岩浆。跟危险格连成一条(和 CountVeins 一样隔两格也算连着)的格一并去掉
			if (danger != null && danger.HazardList.Count > 0 && ok.Count > 0)
			{
				var okSet = new HashSet<(int, int)>(ok);
				var q = new Queue<(int x, int y)>(danger.HazardList);
				var seen = new HashSet<(int, int)>(danger.HazardList);
				int before = okSet.Count;
				while (q.Count > 0)
				{
					var (x, y) = q.Dequeue();
					for (int dx = -2; dx <= 2; dx++)
						for (int dy = -2; dy <= 2; dy++)
						{
							var n = (x + dx, y + dy);
							if (!seen.Add(n) || !okSet.Remove(n)) continue;
							danger.HazardCells++;
							danger.HazardList.Add(n);
							q.Enqueue(n);
						}
				}
				if (okSet.Count != before) { ok.RemoveAll(c => !okSet.Contains(c)); if (no != null) no["挨着岩浆/机关"] = no.GetValueOrDefault("挨着岩浆/机关") + (before - okSet.Count); }
			}
			if (danger != null && danger.HazardList.Count > 0) danger.HazardVeins = CountVeins(danger.HazardList);
			return ok;
		}

		// 几格连成几条(斜着挨、隔一格也算一条,和挑矿脉时的"一条"差不多)
		static int CountVeins(List<(int x, int y)> cells)
		{
			var left = new HashSet<(int, int)>(cells);
			int n = 0;
			var q = new Queue<(int x, int y)>();
			foreach (var c in cells)
			{
				if (!left.Remove(c)) continue;
				n++;
				q.Enqueue(c);
				while (q.Count > 0)
				{
					var (x, y) = q.Dequeue();
					for (int dx = -2; dx <= 2; dx++)
						for (int dy = -2; dy <= 2; dy++)
							if (left.Remove((x + dx, y + dy))) q.Enqueue((x + dx, y + dy));
				}
			}
			return n;
		}

		public static bool StartDig(int? item, int? tile, int? x, int? y, int radius, int count, out string why, MineOpts opt = null)
		{
			opt ??= new MineOpts();
			LastStartJson = "";
			// 水矢(11-22):转给 /water_bolt,先查骷髅王(没打进地牢刷守卫)、全图找地牢书,不受半径限制
			if (item == ItemID.WaterBolt && x == null && y == null)
				return WaterBolt.Start(new WaterBolt.Opts { Count = count > 0 ? count : 1 }, out why);
			if (!Resolve(item, tile, out var sources, out string label, out why)) return false;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			// 11-22:以前一律说"用 tb_chop 砍",可 /chop 只找树,仙人掌那条路走不通。仙人掌有自己的 /cactus
			if (sources.Any(s => s.Type == TileID.Cactus)) { why = "cactus: 仙人掌用斧子砍,发 /cactus {\"cactus\":个数} 或 {\"set\":\"armor\"}(75 个,盔甲三件)/{\"set\":\"full\"}(100 个,加剑和镐),也可以 /chop {\"cactus\":个数}"; return false; }
			if (sources.Any(s => Main.tileAxe[s.Type])) { why = "tree: 树用 /chop(tb_chop)砍,宝石树用 /gem_trees"; return false; }
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			int cx = x ?? px, cy = y ?? py;
			var want = item is int wid ? new HashSet<int> { wid } : null;
			// 【radius:0 + x,y = 只挖给的这一格】(11-18 联机第四天 bug:{tile:213,x,y,radius:0,count:1} 要挖那格绳,
			// radius 被钳成 1,3×3 里三格绳按离人远近挑了上面平台那一行的一格,该挖的那格没动)。
			// 这一格是什么就核对什么:对不上、空的、挖不了都报错,一格也不乱挖
			if (radius <= 0 && x != null && y != null)
				return StartExact(sources, label, cx, cy, want, out why);
			// 【半径内没有就放宽】(11-19 联机第五天 克 bug 7:挖钛金 radius 300,矿在 600 格外直接 not_found,得先自己寻路过去)。
			// 给了 count 才放宽(要挖够数);count 不给 = 只挖这片范围里的
			int maxR = opt.Expand && count > 0 ? System.Math.Max(radius, opt.MaxRadius) : radius;
			var no = new Dictionary<string, int>();
			int r = radius;
			var danger = opt.Danger ?? MineDanger.Ctx.From(null);
			LastStartJson = "";
			var ok = DiggableIn(sources, cx, cy, r, out int found, no, danger);
			while (ok.Count == 0 && r < maxR)
			{
				// 上次挖下来、背包满没捡上的还在地上:先过去只捡不挖,不急着往远处找
				if (r == radius && found == 0 && want != null && LooseNear(want, cx, cy, radius) is { } loose0)
				{
					DiagLog.Write($"[mine_item] 没有{label}格了,地上还有一件在 ({loose0.x},{loose0.y}),去捡");
					return Harvest.StartLoose(loose0.x, loose0.y, out why);
				}
				r = System.Math.Min(NextRadius(r), maxR);
				no.Clear();
				ok = DiggableIn(sources, cx, cy, r, out found, no, danger);
				DiagLog.Write($"[mine_item] {label}:放宽到 {r} 格,找到 {found} 处,挖得动 {ok.Count} 处{(danger.Excluded.Count > 0 ? $"({danger.ExcludedNote()})" : "")}");
			}
			if (found == 0)
			{
				// 上次挖下来、背包满没捡上的还在地上:过去只捡不挖
				if (want != null && LooseNear(want, cx, cy, radius) is { } loose)
				{
					DiagLog.Write($"[mine_item] 没有{label}格了,地上还有一件在 ({loose.x},{loose.y}),去捡");
					return Harvest.StartLoose(loose.x, loose.y, out why);
				}
				why = $"not_found: ({cx},{cy}) 周围 {r} 格内没有{label}"
					+ (r > radius ? $"(从 {radius} 格放宽到 {r} 格都没有)"
						: count <= 0 ? "。给 count + expand:true(或 max_radius:N)才会往外放宽去找"
						: "。radius 是硬上限没往外找;要往外找发 expand:true(放宽到 1000 格)或 max_radius:N")
					+ (item is int gi && GemTrees.ByItem(gi) != null ? "。宝石也能砍宝石树拿:/gem_trees 找树、/gem_find 看七种宝石各有多少" : "");
				return false;
			}
			if (ok.Count == 0)
			{
				why = $"cannot_dig: {r} 格内找到 {found} 处{label},都挖不了({string.Join("、", no.Select(kv => $"{kv.Key} {kv.Value}"))})"
					+ (danger.Excluded.Count > 0 ? "。" + danger.ExcludedNote() : "")
					+ (danger.HazardCells > 0 ? "。" + danger.HazardNote() : "")
					+ WallCannotNote(no)
					+ (maxR <= radius ? "。radius 是硬上限没往外找;要往外找发 expand:true 或 max_radius:N" : "");
				return false;
			}
			bool hammer = sources.All(s => Main.tileHammer[s.Type]);
			var srcs = sources;
			// 【走得到的最近矿脉循环】(11-19 联机第五天 克 bug 7 + 鱼 bug 4):以前一次把半径里 300 格全交给 Harvest、捡掉落的范围是这 300 格的外框
			// (半径 300 就是 600×600),一直在 GatherWalk 追远处的钱币药水、追水里够不着的,3 分钟挖 0 个;鱼两次 411/571 秒不动。
			// 现在 Harvest 每次挑一条"走得到 + 近"的矿脉整条挖完再挑下一条,30 秒没进展拉黑换下一条;半径里的挖完再往外放宽
			var vo = opt;
			bool toVoid = vo.ToVoid ?? VoidBag.Has(p);
			string startJson = StartJson(ok, cx, cy, r, danger, radius, maxR, opt) + WallJson(no);
			if (!Harvest.StartKinds(ok, t => srcs.Any(s => s.Matches(t)), count, label, hammer, want, out why,
				rescan: rr => DiggableIn(srcs, cx, cy, rr, out _, null, danger), scanR: r, maxR: maxR, toVoid: toVoid, smelt: vo.Smelt, danger: danger)) return false;
			LastStartJson = startJson;
			if (no.Count > 0) DiagLog.Write($"[mine_item] 跳过挖不了的 {string.Join("、", no.Select(kv => $"{kv.Key} {kv.Value}"))}"
				+ (danger.Excluded.Count > 0 ? $";{danger.ExcludedNote()}" : "") + (danger.HazardCells > 0 ? $";{danger.HazardNote()}" : ""));
			return true;
		}

		// 【几种一起挖】(11-26 主播:"挖掘两种矿,比如叶绿+生命果,或者精金+钛金,前期就是生命果+其他")。
		// targets = [(物品 id, 要几个)],0 = 不限(顺手挖)。几种的格合成一个候选池,Harvest 每次挑走得到的最近一条矿脉(哪个近挖哪个),
		// 某样够数了就不再挑它的格;给了数的都够了收工。保护照旧:危险群系(Danger)、水下换气、背包满、129 号按 frameX 分(来源表里的 FxMin/FxMax)
		public static bool StartDigMulti(List<(int item, int count)> targets, int? x, int? y, int radius, out string why, MineOpts opt = null)
		{
			opt ??= new MineOpts();
			LastStartJson = "";
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (targets == null || targets.Count == 0) { why = "bad_params: targets 是空的"; return false; }
			var sources = new List<Source>();
			var labels = new List<string>();
			var want = new HashSet<int>();
			foreach (var (it, c) in targets)
			{
				if (!Resolve(it, null, out var s, out string lb, out string w)) { why = w; return false; }
				if (s.Any(q => q.Type == TileID.Cactus || Main.tileAxe[q.Type])) { why = $"tree: {lb} 要用斧子(/chop、/gem_trees、/cactus),不能和矿一起挖"; return false; }
				sources.AddRange(s);
				want.Add(it);
				labels.Add(lb + (c > 0 ? $"×{c}" : ""));
			}
			bool hammer = sources.All(s => Main.tileHammer[s.Type]);
			if (!hammer && sources.Any(s => Main.tileHammer[s.Type])) { why = "mixed_tools: 有的要锤子、有的要镐子,分开发"; return false; }
			string label = string.Join("+", labels);
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			int cx = x ?? px, cy = y ?? py;
			bool anyCount = targets.Any(t => t.count > 0);
			int maxR = opt.Expand && anyCount ? System.Math.Max(radius, opt.MaxRadius) : radius;
			var danger = opt.Danger ?? MineDanger.Ctx.From(null);
			var no = new Dictionary<string, int>();
			int r = radius;
			var ok = DiggableIn(sources, cx, cy, r, out int found, no, danger);
			while (ok.Count == 0 && r < maxR)
			{
				if (r == radius && found == 0 && LooseNear(want, cx, cy, radius) is { } loose0)
				{
					DiagLog.Write($"[mine_item] 没有{label}格了,地上还有一件在 ({loose0.x},{loose0.y}),去捡");
					return Harvest.StartLoose(loose0.x, loose0.y, out why);
				}
				r = System.Math.Min(NextRadius(r), maxR);
				no.Clear();
				ok = DiggableIn(sources, cx, cy, r, out found, no, danger);
				DiagLog.Write($"[mine_item] {label}:放宽到 {r} 格,找到 {found} 处,挖得动 {ok.Count} 处");
			}
			string capHint = maxR <= radius ? "。radius 是硬上限没往外找;要往外找发 expand:true(放宽到 1000 格)或 max_radius:N" : "";
			if (found == 0) { why = $"not_found: ({cx},{cy}) 周围 {r} 格内 {label} 一样都没有" + capHint; return false; }
			if (ok.Count == 0)
			{
				why = $"cannot_dig: {r} 格内找到 {found} 处{label},都挖不了({string.Join("、", no.Select(kv => $"{kv.Key} {kv.Value}"))})"
					+ (danger.Excluded.Count > 0 ? "。" + danger.ExcludedNote() : "")
					+ (danger.HazardCells > 0 ? "。" + danger.HazardNote() : "") + WallCannotNote(no) + capHint;
				return false;
			}
			var srcs = sources;
			int ItemOf(Tile t) { foreach (var s in srcs) if (s.Matches(t)) return s.Item; return 0; }
			bool toVoid = opt.ToVoid ?? VoidBag.Has(p);
			string startJson = StartJson(ok, cx, cy, r, danger, radius, maxR, opt) + WallJson(no);
			// 每样各有几处(开工回包里给 agent 看)
			var per = targets.Select(t => (t.item, n: ok.Count(c => ItemOf(Main.tile[c.x, c.y]) == t.item))).ToList();
			if (!Harvest.StartKinds(ok, t => srcs.Any(s => s.Matches(t)), targets.Sum(t => System.Math.Max(0, t.count)), label, hammer, want, out why,
				rescan: rr => DiggableIn(srcs, cx, cy, rr, out _, null, danger), scanR: r, maxR: maxR, toVoid: toVoid, smelt: opt.Smelt, danger: danger,
				goals: targets, itemOf: ItemOf)) return false;
			LastStartJson = startJson + ",\"per_target\":[" + string.Join(",", per.Select(q => "{\"item\":" + q.item + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(ItemName(q.item)) + "\",\"cells\":" + q.n + "}")) + "]";
			DiagLog.Write($"[mine_item] 几种一起挖 {label}:{string.Join("、", per.Select(q => $"{ItemName(q.item)} {q.n} 处"))}(半径 {r})");
			return true;
		}

		// 只挖 (x,y) 这一格(radius:0)。多格的东西(箱子、家具)给哪一格都行,挖的是整个
		static bool StartExact(List<Source> sources, string label, int x, int y, HashSet<int> want, out string why)
		{
			why = "";
			if (!Predicates.InBounds(x, y)) { why = $"out_of_bounds: ({x},{y}) 在地图外"; return false; }
			var t = Main.tile[x, y];
			string wantTiles = string.Join("/", sources.Select(s => s.Type).Distinct().Select(tt => $"{TileName(tt)}(tile {tt})"));
			if (!t.HasTile)
			{
				why = $"no_tile: ({x},{y}) 是空的,没有{label}。radius:0 只挖给的这一格;要在附近找就给 radius>0";
				return false;
			}
			if (!sources.Any(s => s.Matches(t)))
			{
				why = $"tile_mismatch: ({x},{y}) 是 {TileName(t.TileType)}(tile {t.TileType}),不是要挖的 {wantTiles}。"
					+ "radius:0 只挖给的这一格,对不上就不挖;坐标可能差一行,用 /tiles_dump 看一下,或者给 radius>0 在附近找";
				return false;
			}
			var cell = (x, y);
			if (TileObjectData.GetTileData(t) != null)
			{
				var a = TileObjectData.TopLeft(x, y);
				cell = (a.X, a.Y);
			}
			if (!Diggable(cell.Item1, cell.Item2, out string w))
			{
				why = $"cannot_dig: ({x},{y}) 的{label}挖不了({w})"
					+ (w == WallHere ? "。" + WallNote(1, 0) : w == WallBehind ? "。" + WallNote(0, 1) : "");
				return false;
			}
			bool hammer = sources.All(s => Main.tileHammer[s.Type]);
			var srcs = sources;
			if (!Harvest.StartKinds(new List<(int x, int y)> { cell }, tt => srcs.Any(s => s.Matches(tt)), 1, label, hammer, want, out why)) return false;
			DiagLog.Write($"[mine_item] 只挖这一格 ({x},{y}) {TileName(t.TileType)}(tile {t.TileType})");
			return true;
		}

		static (int x, int y)? LooseNear(HashSet<int> want, int cx, int cy, int radius)
		{
			(int x, int y)? best = null;
			int bestD = int.MaxValue;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it == null || !it.active || !want.Contains(it.type)) continue;
				int x = (int)(it.Center.X / 16f), y = (int)(it.Center.Y / 16f), d = Dist(x, y, cx, cy);
				if (Math.Abs(x - cx) <= radius && Math.Abs(y - cy) <= radius && d < bestD) { bestD = d; best = (x, y); }
			}
			return best;
		}

		// /mine_item 只找不挖:范围内会掉这个东西的格,按离人远近排
		// 11-23:每格带上在哪个群系(biome)、危险群系的判法(danger exclude/penalty + danger_why),按挖的时候挑的顺序(距离 + 危险加分)排,
		// 默认会排除的也列出来(标 exclude),外加 safe = 不排除的有几处、danger_rules = 现在每类群系怎么判
		public static string FindJson(IReadOnlyList<Source> sources, string label, int cx, int cy, int radius, int n, MineDanger.Ctx danger = null)
		{
			var p = Main.LocalPlayer;
			int px = p == null ? cx : (int)(p.Center.X / 16f), py = p == null ? cy : (int)(p.Center.Y / 16f);
			danger ??= MineDanger.Ctx.From(null);
			var cells = Scan(sources, cx, cy, radius).OrderBy(c => Dist(c.x, c.y, px, py) + danger.Penalty(c.x, c.y)).ToList();
			// 11-30:挨着岩浆/机关默认不挖的也不算 safe(每格看 hazard 字段)
			int safe = cells.Count(c => !danger.Judge(c.x, c.y).exclude && !danger.Hazard(c.x, c.y).exclude);
			var sb = new StringBuilder("{\"ok\":true,\"label\":\"").Append(HttpServerSystem.JsonEscPublic(label)).Append("\",\"found\":").Append(cells.Count)
				.Append(",\"safe\":").Append(safe).Append(",\"danger_rules\":").Append(MineDanger.RulesJson()).Append(",\"tiles\":[");
			for (int i = 0; i < cells.Count && i < n; i++)
			{
				var (x, y) = cells[i];
				if (i > 0) sb.Append(',');
				bool ok = Diggable(x, y, out string why);
				sb.Append("{\"x\":").Append(x).Append(",\"y\":").Append(y).Append(",\"dist\":").Append(Dist(x, y, px, py));
				// 是哪种格(11-22:同一种物品有几种来源,比如宝石 = 石头里的矿 + 地上露出的 178,178 再按 fx 分种类)
				sb.Append(",\"tile\":").Append(Main.tile[x, y].TileType);
				if (Main.tile[x, y].TileType == TileID.ExposedGems) sb.Append(",\"fx\":").Append(Main.tile[x, y].TileFrameX);
				if (!ok) sb.Append(",\"no_dig\":\"").Append(why).Append('"');
				// 挨着水(11-19 克 bug 7:最近的几处在水里,普通寻路停在岸上)。自己循环 find_only + mine_tile 时先挑不带 wet 的
				if (Harvest.InWater(x, y)) sb.Append(",\"wet\":true");
				sb.Append(danger.CellJson(x, y));
				sb.Append('}');
			}
			return sb.Append("]}").ToString();
		}
	}
}
