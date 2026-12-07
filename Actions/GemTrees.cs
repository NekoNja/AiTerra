using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 找宝石、找野外宝石树(11-22,为 11-23 大师模式新档开荒做宝石钩:要 15 颗同种宝石)。
	// 宝石三个来源:石头里的宝石矿(63~68、566 琥珀)、洞里地上露出的宝石(178,按 frameX 分种类)、宝石树(583~589,1.4.4 起)。
	// 前两种走 /mine_item(MineTable 的手工表),宝石树走这里:找树根、交给 Harvest.StartChopAt 砍倒、捡掉落。
	//
	// 原版事实(反编译 1.4.5.8 WorldGen.KillTile_GetItemDrops / SetGemTreeDrops 核过):
	//   · 宝石树是斧头砍(Main.tileAxe[583..589] = true),不是镐
	//   · 树上每一格(树干、树枝、树根、树冠)碎掉时各自:1/10 掉 1 颗宝石,否则掉 1~2 个石块
	//   · 树冠那格(frameX >= 22 且 frameY >= 198)另外 1/2 掉 1 个对应的宝石果(gemcorn,种宝石树用)
	//   · 生成:世界生成时地下层以下每列 1/5 试着长一棵,七种等概率;树高 7~12(GrowTreeSettings.GemTree_*)
	//   所以一棵树平均只出 1~2 颗宝石,15 颗要砍十来棵;石头里的矿脉一坨常有几颗到十几颗,先挖矿更快
	public static class GemTrees
	{
		public sealed class Gem
		{
			public int Item, Tree, Ore, Exposed, Seed;
			public string Zh;
		}

		// Exposed = 178 号地上宝石的样式(frameX/18);Ore 的掉落 = type - 63 + 177,566 → 999
		public static readonly Gem[] Gems =
		{
			new() { Item = ItemID.Amethyst, Tree = TileID.TreeAmethyst, Ore = TileID.Amethyst, Exposed = 0, Seed = ItemID.GemTreeAmethystSeed, Zh = "紫晶" },
			new() { Item = ItemID.Topaz, Tree = TileID.TreeTopaz, Ore = TileID.Topaz, Exposed = 1, Seed = ItemID.GemTreeTopazSeed, Zh = "黄玉" },
			new() { Item = ItemID.Sapphire, Tree = TileID.TreeSapphire, Ore = TileID.Sapphire, Exposed = 2, Seed = ItemID.GemTreeSapphireSeed, Zh = "蓝玉" },
			new() { Item = ItemID.Emerald, Tree = TileID.TreeEmerald, Ore = TileID.Emerald, Exposed = 3, Seed = ItemID.GemTreeEmeraldSeed, Zh = "翡翠" },
			new() { Item = ItemID.Ruby, Tree = TileID.TreeRuby, Ore = TileID.Ruby, Exposed = 4, Seed = ItemID.GemTreeRubySeed, Zh = "红玉" },
			new() { Item = ItemID.Diamond, Tree = TileID.TreeDiamond, Ore = TileID.Diamond, Exposed = 5, Seed = ItemID.GemTreeDiamondSeed, Zh = "钻石" },
			new() { Item = ItemID.Amber, Tree = TileID.TreeAmber, Ore = TileID.AmberStoneBlock, Exposed = 6, Seed = ItemID.GemTreeAmberSeed, Zh = "琥珀" },
		};

		public static Gem ByItem(int item) => Gems.FirstOrDefault(g => g.Item == item);
		public static Gem ByTree(int tile) => Gems.FirstOrDefault(g => g.Tree == tile);
		public static bool IsGemTree(int tile) => tile >= TileID.TreeTopaz && tile <= TileID.TreeAmber;

		// "钻石" / "182" / "Diamond" / 宝石果名都认;空、"any"、"全部" = 七种都要(返回空表)。认不出返回 null
		public static List<Gem> Parse(string raw, int? id)
		{
			if (id is int n) return ByItem(n) is { } g0 ? new List<Gem> { g0 } : Gems.FirstOrDefault(g => g.Seed == n) is { } g1 ? new List<Gem> { g1 } : null;
			string s = (raw ?? "").Trim();
			if (s.Length == 0 || s is "any" or "all" or "全部" or "任意" or "宝石") return Gems.ToList();
			string low = s.ToLowerInvariant().Replace(" ", "");
			foreach (var g in Gems)
			{
				string key = ItemID.Search.TryGetName(g.Item, out string k) ? k.ToLowerInvariant() : "";
				if (s.Contains(g.Zh) || low == key || Lang.GetItemNameValue(g.Item) == s || (low.Length >= 3 && key.Contains(low)))
					return new List<Gem> { g };
			}
			return null;
		}

		public sealed class TreeInfo
		{
			public int X, Y;          // 树根(砍这一格整棵倒)
			public int Tile, Cells;   // 树的种类、一共几格(每格 1/10 出宝石)
			public bool Top, Wet, Protected;
			public int Dist;
		}

		// 范围里的宝石树。从每列最底下那格(下面不是同一种树)用原版 GetTreeBottom 滑到树根,按树根去重
		public static List<TreeInfo> Find(IEnumerable<Gem> gems, int cx, int cy, int radius, int px, int py)
		{
			var types = new HashSet<int>(gems.Select(g => g.Tree));
			var roots = new HashSet<(int, int)>();
			var list = new List<TreeInfo>();
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = cy - radius; y <= cy + radius; y++)
				{
					if (!Predicates.InBounds(x, y + 1)) continue;
					var t = Main.tile[x, y];
					if (!t.HasTile || !types.Contains(t.TileType)) continue;
					var b = Main.tile[x, y + 1];
					if (b.HasTile && b.TileType == t.TileType) continue;
					if (!ItemUseCoordinator.TryTreeRoot(x, y, out int rx, out int ry) || Main.tile[rx, ry].TileType != t.TileType) continue;
					if (!roots.Add((rx, ry))) continue;
					list.Add(Describe(rx, ry, px, py));
				}
			return list.OrderBy(r => r.Dist).ToList();
		}

		static TreeInfo Describe(int rx, int ry, int px, int py)
		{
			int type = Main.tile[rx, ry].TileType;
			var info = new TreeInfo { X = rx, Y = ry, Tile = type, Dist = Math.Abs(rx - px) + Math.Abs(ry - py) };
			// 同一棵树的格:树根往上、左右各 1 列(树枝、树根边角)连在一起的同种格。宝石树之间原版留 2 格空,不会连到隔壁
			var seen = new HashSet<(int, int)> { (rx, ry) };
			var q = new Queue<(int x, int y)>();
			q.Enqueue((rx, ry));
			while (q.Count > 0 && seen.Count < 64)
			{
				var (x, y) = q.Dequeue();
				var t = Main.tile[x, y];
				if (t.TileFrameX >= 22 && t.TileFrameY >= 198) info.Top = true;
				foreach (var (dx, dy) in new[] { (0, -1), (-1, 0), (1, 0), (0, 1) })
				{
					int nx = x + dx, ny = y + dy;
					if (Math.Abs(nx - rx) > 1 || ny > ry || !Predicates.InBounds(nx, ny)) continue;
					var n = Main.tile[nx, ny];
					if (n.HasTile && n.TileType == type && seen.Add((nx, ny))) q.Enqueue((nx, ny));
				}
			}
			info.Cells = seen.Count;
			info.Wet = Harvest.InWater(rx, ry);
			info.Protected = Blueprints.Protects(rx, ry);
			return info;
		}

		static string TreeJson(TreeInfo r)
		{
			var g = ByTree(r.Tile);
			var sb = new StringBuilder("{\"x\":").Append(r.X).Append(",\"y\":").Append(r.Y).Append(",\"dist\":").Append(r.Dist)
				.Append(",\"gem\":\"").Append(g?.Zh ?? "?").Append("\",\"item\":").Append(g?.Item ?? 0)
				.Append(",\"tile\":").Append(r.Tile).Append(",\"cells\":").Append(r.Cells)
				.Append(",\"top\":").Append(r.Top ? "true" : "false");
			if (r.Wet) sb.Append(",\"wet\":true");
			if (r.Protected) sb.Append(",\"protected\":true");
			return sb.Append('}').ToString();
		}

		static (int px, int py) Me()
		{
			var p = Main.LocalPlayer;
			return p == null ? (0, 0) : ((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f));
		}

		// /gem_trees find_only:按离人远近列出来
		public static string FindJson(List<Gem> gems, int cx, int cy, int radius, int n)
		{
			var (px, py) = Me();
			var trees = Find(gems, cx, cy, radius, px, py);
			var sb = new StringBuilder("{\"ok\":true,\"radius\":").Append(radius).Append(",\"found\":").Append(trees.Count)
				.Append(",\"cells\":").Append(trees.Sum(t => t.Cells))
				.Append(",\"expect_gems\":").Append((trees.Sum(t => t.Cells) / 10.0).ToString("0.0"))
				.Append(",\"trees\":[");
			for (int i = 0; i < trees.Count && i < n; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append(TreeJson(trees[i]));
			}
			return sb.Append("]}").ToString();
		}

		const int NotFoundWideRadius = 1500;
		// 走不到的树 Harvest 会跳过换下一棵:多给几棵候选
		const int ExtraCandidates = 5;

		// /gem_trees 砍:挑最近的 trees 棵(自己盖的、泡水里的排后面),交给 Harvest 砍倒捡掉落。进度看 /harvest_status(kind:"tree")
		public static bool StartChop(List<Gem> gems, int? x, int? y, int radius, int trees, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			var (px, py) = Me();
			int cx = x ?? px, cy = y ?? py;
			var all = Find(gems, cx, cy, radius, px, py);
			var ok = all.Where(t => !t.Protected).OrderBy(t => t.Wet).ThenBy(t => t.Dist).ToList();
			string label = gems.Count == 1 ? gems[0].Zh : "宝石";
			if (ok.Count == 0)
			{
				// 范围里没有:顺手在 1500 格里找最近的一棵报出来,让 agent 决定要不要走那么远
				var far = radius < NotFoundWideRadius ? Find(gems, px, py, NotFoundWideRadius, px, py).FirstOrDefault(t => !t.Protected) : null;
				why = all.Count > 0 ? $"not_found: ({cx},{cy}) 周围 {radius} 格内的{label}树都是自己盖的(宝石农场),用 /gem_farm 收"
					: $"not_found: ({cx},{cy}) 周围 {radius} 格内没有{label}树"
					+ (far != null ? $";{NotFoundWideRadius} 格内最近一棵在 ({far.X},{far.Y}),离人 {far.Dist} 格,{far.Cells} 格高,给 radius 或 x/y 过去砍" : $";{NotFoundWideRadius} 格内也没有");
				return false;
			}
			int want = Math.Max(1, trees);
			var pick = ok.Take(want + ExtraCandidates).Select(t => (t.X, t.Y)).ToList();
			// area 给空:每棵树各按自己周围捡掉落(树倒下的宝石、石块、宝石果),不追远处的东西
			// 宝石和宝石果背包快满也照捡(宝石果能放置,会被当成普通方块拦下)
			var wantItems = new HashSet<int>(gems.SelectMany(g => new[] { g.Item, g.Seed }));
			// dig:宝石树在地下洞里,常和人不在同一个洞,要挖路过去(11-22 实测隔 2 行石头不挖就 no_route)
			if (!Harvest.StartChopAt(pick, Rectangle.Empty, out why, want, wantItems, dig: true)) return false;
			DiagLog.Write($"[gem_trees] 砍{label}树 {want} 棵,候选 {pick.Count} 棵:" + string.Join(" ", ok.Take(pick.Count).Select(t => $"({t.X},{t.Y}){ByTree(t.Tile)?.Zh}{t.Cells}格")));
			return true;
		}

		// /gem_find:七种宝石各有多少,三个来源分开数,挑哪种做钩子
		public static string SummaryJson(int cx, int cy, int radius)
		{
			var (px, py) = Me();
			var ore = new Dictionary<int, (int n, int best, int bx, int by)>();
			var exposed = new Dictionary<int, (int n, int best, int bx, int by)>();
			var oreType = Gems.ToDictionary(g => g.Ore, g => g.Item);
			var exposedStyle = Gems.ToDictionary(g => g.Exposed, g => g.Item);
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = cy - radius; y <= cy + radius; y++)
				{
					if (!Predicates.InBounds(x, y)) continue;
					var t = Main.tile[x, y];
					if (!t.HasTile || t.IsActuated) continue;
					Dictionary<int, (int n, int best, int bx, int by)> d;
					int item;
					if (oreType.TryGetValue(t.TileType, out item)) d = ore;
					else if (t.TileType == TileID.ExposedGems && exposedStyle.TryGetValue(t.TileFrameX / 18, out item)) d = exposed;
					else continue;
					if (Blueprints.Protects(x, y)) continue;
					int dist = Math.Abs(x - px) + Math.Abs(y - py);
					var cur = d.TryGetValue(item, out var c) ? c : (n: 0, best: int.MaxValue, bx: 0, by: 0);
					cur.n++;
					if (dist < cur.best) cur = (cur.n, dist, x, y);
					d[item] = cur;
				}
			var trees = Find(Gems, cx, cy, radius, px, py).Where(t => !t.Protected).ToList();
			var sb = new StringBuilder("{\"ok\":true,\"radius\":").Append(radius).Append(",\"center\":[").Append(cx).Append(',').Append(cy).Append("],\"gems\":[");
			bool first = true;
			foreach (var g in Gems.OrderByDescending(g => Expect(g, ore, exposed, trees)))
			{
				if (!first) sb.Append(',');
				first = false;
				var tr = trees.Where(t => t.Tile == g.Tree).ToList();
				sb.Append("{\"gem\":\"").Append(g.Zh).Append("\",\"item\":").Append(g.Item)
				  .Append(",\"have\":").Append(Main.LocalPlayer?.CountItem(g.Item, 9999) ?? 0)
				  .Append(",\"expect\":").Append(Expect(g, ore, exposed, trees).ToString("0.0"));
				Src(sb, "ore", ore, g.Item);
				Src(sb, "exposed", exposed, g.Item);
				sb.Append(",\"trees\":").Append(tr.Count).Append(",\"tree_cells\":").Append(tr.Sum(t => t.Cells));
				if (tr.Count > 0) sb.Append(",\"nearest_tree\":").Append(TreeJson(tr[0]));
				sb.Append('}');
			}
			return sb.Append("]}").ToString();
		}

		static double Expect(Gem g, Dictionary<int, (int n, int best, int bx, int by)> ore, Dictionary<int, (int n, int best, int bx, int by)> exposed, List<TreeInfo> trees)
			=> (ore.TryGetValue(g.Item, out var o) ? o.n : 0) + (exposed.TryGetValue(g.Item, out var e) ? e.n : 0)
			   + trees.Where(t => t.Tile == g.Tree).Sum(t => t.Cells) / 10.0;

		static void Src(StringBuilder sb, string key, Dictionary<int, (int n, int best, int bx, int by)> d, int item)
		{
			if (!d.TryGetValue(item, out var v)) { sb.Append(",\"").Append(key).Append("\":0"); return; }
			sb.Append(",\"").Append(key).Append("\":").Append(v.n)
			  .Append(",\"nearest_").Append(key).Append("\":{\"x\":").Append(v.bx).Append(",\"y\":").Append(v.by).Append(",\"dist\":").Append(v.best).Append('}');
		}

		// /mine_lookup 查到宝石时附上:身边几棵这种宝石树、最近一棵
		public static string LookupExtra(int item, int radius)
		{
			var g = ByItem(item);
			if (g == null || Main.LocalPlayer == null) return "";
			var (px, py) = Me();
			var tr = Find(new[] { g }, px, py, radius, px, py).Where(t => !t.Protected).ToList();
			var sb = new StringBuilder(",\"gem_trees\":").Append(tr.Count);
			if (tr.Count > 0) sb.Append(",\"nearest_tree\":").Append(TreeJson(tr[0]));
			return sb.ToString();
		}
	}
}
