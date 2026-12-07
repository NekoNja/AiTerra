using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;
using C = AiTerra.BiomeRules.C;

namespace AiTerra
{
	// 【人造群系】/biome_plan、/biome_build(11-18 主播:"地表造蘑菇地、腐化沙漠、腐化/神圣冰雪地,用放方块的办法人为造出指定的组合群系")。
	// 规则见 BiomeRules(全部读 IL 核对过)。思路:
	//   1. 在要站的点数一遍扫描框(和原版同一个框、同一张权重表、同一个抵消公式),算每种群系还差多少(目标 = 阈值 × (1+余量))
	//   2. 先算环境改造枪能补多少:喷雾只转现成的 草/石/沙/冰/沙岩/硬化沙(和 /clentaminate 瞄的同一套),
	//      邪恶↔神圣互转一格算两格(抵消公式)。够了就只喷,不放
	//   3. 不够的放方块:【原地替换】站点两边地表往下几层的天然方块(原版物块替换,要镐),顺便平整——
	//      凹下 ≤4 格的坑先填平、凸起 ≤3 格的削平,地面不抬高、不留缝(11-19 主播:"不改变地形,不能弄个大坑出来或者绊住脚";
	//      以前往地面上堆"地毯"、草种多时立泥柱)。料按"一块顶几种"贪心挑(黑檀沙 = 沙漠+腐化,粉冰 = 雪+神圣);
	//      要喷的话普通沙/冰/石也算(换完会被喷成目标那种)。草种种在平整后地面那一格(换成泥块/土块)上
	//   4. 执行顺序:走到站点 → 先喷现成的 → 按喷完的实际情况重新规划 → 削包 → 填坑、原地替换(够得着直接放,够不着走过去)→ 种草种 → 还要的话再喷一遍 → 回站点读 Zone 验收
	// 规矩:不开长手臂(手长按原版);只动天然方块,房子地板/木头/砖/树和家具底下/房屋墙后面/保护区/熔岩不动;有怪先让给打怪
	public static class BiomeBuild
	{
		const string Log = "[biome]";
		const int EdgeMargin = 10;     // 地毯离扫描框边至少这么多列:人左右挪几步还在框里
		const int MaxCellFails = 3;
		const int BottlePerTiles = 25;   // 11-08 实测 28~66 格一瓶,按保守的算

		public sealed class Opts
		{
			public double Margin = 0.15;
			public int MaxLayers = 4;
			public int MaxWidth = 0;        // 0 = 扫描框宽 - 2×EdgeMargin
			public bool Spray = true;
			public bool Place = true;
		}

		public sealed class Cell
		{
			public int X, Y, Item, Seed, Grass = -1, Layer, Fails, Moves;
			public int Top;            // 这一列平整后的地面那一行
			// 原版不肯直接换(草块换成它自己的底块:泥块换不了丛林草/蘑菇草,土块换不了草地),先挖掉再放
			public bool DigFirst;
			public bool NearFirst;     // 上次动作超时:先走到正上方再试
			public int Old = -1;       // 原来是什么方块(-1 = 空格)
			public CellKind Kind;
			public bool Skip;
			public string Why = "";
			public int Tile => ContentSamples.ItemsByType.TryGetValue(Item, out var it) ? it.createTile : -1;
		}

		public enum CellKind { Swap, Fill, Dig }

		public sealed class SprayStep
		{
			public C Into;
			public int Solution, X1, X2, Tiles, Bottles, Have;
		}

		public sealed class Plan
		{
			public BiomeRules.Target T;
			public int Cx, Cy, Ground;
			public Rectangle Scan;
			public int[] Raw0, Net0, Goal = new int[BiomeRules.N], After;
			public List<SprayStep> Sprays = new();
			public List<Cell> Cells = new();
			public Dictionary<int, int> Use = new();       // 物品 → 要放几个(草种另算)
			public List<Dictionary<string, object>> Missing = new();
			public List<string> Notes = new();
			public bool Enough, HaveAll;
			public int Unplaced;          // 料够但地方不够,放不下的格数
			public string Layout = "";
			public (int fill, int dig, int swap) Counts;
			public bool Hard => Main.hardMode;
		}

		// ———————————— 规划 ————————————

		// 这一列的地面:从 from 往下第一格实心(不算平台、树干)
		public static int Ground(int x, int from, int span = 80)
		{
			for (int y = Math.Max(10, from); y < Math.Min(Main.maxTilesY - 10, from + span); y++)
			{
				var t = Main.tile[x, y];
				if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !Predicates.IsTreeTrunk(t.TileType)) return y;
			}
			return -1;
		}

		static bool Free(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			if (t.HasTile && !Main.tileCut[t.TileType]) return false;
			if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) return false;
			if (t.WallType > 0 && Main.wallHouse[t.WallType]) return false;     // 房子里不铺
			if (Blueprints.Protects(x, y)) return false;
			return true;
		}

		static int InvCount(Player p, int type) => PackScan.Count(p, type);

		static bool HasGun(Player p)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && Clentaminate.IsGun(p.inventory[i].type)) return true;
			return false;
		}

		static bool IsBlockItem(Item it) => it != null && !it.IsAir && it.createTile >= 0 && it.createTile < Main.tileSolid.Length
			&& Main.tileSolid[it.createTile] && !Main.tileSolidTop[it.createTile] && !Main.tileFrameImportant[it.createTile]
			// 草种的 createTile 就是草(实心),要种在土/泥上,不能当方块往空格里放
			&& !TileID.Sets.Conversion.Grass[it.createTile] && !TileID.Sets.Conversion.JungleGrass[it.createTile] && !TileID.Sets.Conversion.MushroomGrass[it.createTile]
			&& !TileID.Sets.Conversion.GolfGrass[it.createTile] && it.createTile != TileID.AshGrass;

		// —— 平整 ——
		const int MaxFill = 4;   // 坑深 ≤ 这么多才填(更深的是原有的沟,不动)
		const int MaxBump = 3;   // 凸起 ≤ 这么多才削

		public sealed class Col { public int X, S, T; }

		// 每列地表 S 和平整后的目标地面 T(左右各 3 列地表的中位数):凹下去 ≤MaxFill 的坑填到 T,凸起 ≤MaxBump 的削到 T。
		// 只动天然方块(土/草/石/沙/泥/雪/冰…),房子地板、木头、砖、树底下、家具底下、保护区都不碰。顺序:中间往两边
		static List<Col> Profile(int lo, int hi, int cx, int g, Rectangle scan, HashSet<long> avoid)
		{
			var s = new Dictionary<int, int>();
			for (int x = lo - 3; x <= hi + 3; x++)
			{
				int sg = Ground(x, g - 40, 80);
				if (sg < 0 || sg < scan.Top + 6 || sg > scan.Bottom - 8) continue;
				s[x] = sg;
			}
			var res = new List<Col>();
			for (int d = 0; d <= Math.Max(cx - lo, hi - cx); d++)
				foreach (int x in d == 0 ? new[] { cx } : new[] { cx - d, cx + d })
				{
					if (x < lo || x > hi || !s.TryGetValue(x, out int sg)) continue;
					var top = Main.tile[x, sg];
					if (!BiomeRules.Natural(top.TileType) || Blueprints.Protects(x, sg)) continue;
					var above = Main.tile[x, sg - 1];
					if (above.HasTile && !Main.tileCut[above.TileType]) continue;            // 树、家具、箱子底下不动
					if (above.WallType > 0 && Main.wallHouse[above.WallType]) continue;      // 房子里不动
					var win = new List<int>();
					for (int k = -3; k <= 3; k++) if (s.TryGetValue(x + k, out int v)) win.Add(v);
					win.Sort();
					int med = win[win.Count / 2], T = sg;
					if (med < sg && sg - med <= MaxFill)
					{
						bool ok = true;
						for (int yy = med; yy < sg && ok; yy++) ok = Free(x, yy) && (avoid == null || !avoid.Contains(Key(x, yy)));
						if (ok) T = med;
					}
					else if (med > sg && med - sg <= MaxBump)
					{
						bool ok = true;
						for (int yy = sg; yy < med && ok; yy++)
						{
							var tt = Main.tile[x, yy];
							ok = tt.HasTile && BiomeRules.Natural(tt.TileType) && !Blueprints.Protects(x, yy);
						}
						if (ok) T = med;
					}
					res.Add(new Col { X = x, S = sg, T = T });
				}
			return res;
		}

		// 背包里最好的镐(原版物块替换、削包都要)
		static int BestPickSlot(Player p) => PackScan.Strongest(p, PackScan.Tool.Pick);

		// 起点:x 列,y = 地面那一行附近(不给就按人脚下)
		public static Plan Make(BiomeRules.Target t, int x, int? y, Opts o, out string why, HashSet<long> avoid = null)
		{
			why = "";
			var p = Main.LocalPlayer;
			int from = y.HasValue ? y.Value - 3 : (int)((p.position.Y + p.height) / 16f) - 3;
			int g = Ground(x, from, 60);
			if (g < 0) { why = $"({x},{from}) 往下 60 格找不到地面"; return null; }
			var pl = new Plan { T = t, Ground = g, Cx = x, Cy = BiomeRules.CenterRowForGround(g) };
			pl.Scan = BiomeRules.ScanRect(pl.Cx, pl.Cy);
			pl.Raw0 = BiomeRules.RawAt(pl.Cx, pl.Cy);
			pl.Net0 = BiomeRules.NetOf(pl.Raw0);
			foreach (var c in t.Need)
				pl.Goal[(int)c] = (int)Math.Ceiling(BiomeRules.Threshold(c) * (1 + Math.Max(0, o.Margin)));
			// 【人挪几格还算】(11-18 神圣雪地:站点那行 120/125,人站在地毯上高 2 格是 134——框底边进出几排红冰)。
			// 左右 ±6、上 4 下 3 各数一遍,哪个位置比站点差,差多少就把目标加多少
			{
				var sn0 = BiomeRules.SignedNet(pl.Raw0);
				var slack = new int[BiomeRules.N];
				foreach (var (dx, dy) in new[] { (-6, 0), (6, 0), (0, -4), (0, 3) })
				{
					var sn = BiomeRules.SignedNet(BiomeRules.RawAt(pl.Cx + dx, pl.Cy + dy));
					foreach (var c in t.Need) slack[(int)c] = Math.Max(slack[(int)c], sn0[(int)c] - sn[(int)c]);
				}
				foreach (var c in t.Need)
					if (slack[(int)c] > 0)
					{
						pl.Goal[(int)c] += slack[(int)c];
						pl.Notes.Add($"{BiomeRules.Names[(int)c]}:人在站点附近挪几格最多少 {slack[(int)c]} 格,目标加到 {pl.Goal[(int)c]}");
					}
			}

			if (t.Surface && pl.Cy >= Main.worldSurface)
				pl.Notes.Add($"这个点在地表线(worldSurface={(int)Main.worldSurface})以下,不算地表");
			if (t.UgDesert)
			{
				int w = Main.tile[pl.Cx, pl.Cy].WallType;
				pl.Notes.Add(BiomeRules.UgDesertWall(w)
					? "站点背后是沙岩/硬化沙墙,沙漠够了就是地下沙漠"
					: $"地下沙漠还要人 Center 那格背后是沙岩墙/硬化沙墙(现在背后墙 {w})。合成的「沙岩墙」(3273)、「硬化沙墙」(3340)和它们的黑檀/猩红/珍珠版(3341~3346)都算,光滑沙岩墙不算;在站点地面往上第 2 格(人身中间那格)放一块墙就行");
			}

			var raw = (int[])pl.Raw0.Clone();
			int[] Need(int[] r)
			{
				var n = BiomeRules.SignedNet(r);
				var d = new int[BiomeRules.N];
				foreach (var c in t.Need) d[(int)c] = Math.Max(0, pl.Goal[(int)c] - n[(int)c]);
				return d;
			}

			// —— 地面:每列地表 + 平整后的目标地面(11-19 主播:"不改变地形,顺便把地面平整了,不能弄个大坑出来或者绊住脚")——
			int maxW = o.MaxWidth > 0 ? o.MaxWidth : pl.Scan.Width - 2 * EdgeMargin;
			int lo = Math.Max(pl.Scan.Left + EdgeMargin, pl.Cx - maxW / 2), hi = Math.Min(pl.Scan.Right - 1 - EdgeMargin, pl.Cx + maxW / 2);
			var cols = Profile(lo, hi, pl.Cx, g, pl.Scan, avoid);

			// —— 1. 喷现成的 ——
			var sprayInto = new List<C>();
			bool gun = HasGun(p);
			// 没有枪就不排喷雾,全靠放方块(结尾提示有枪能省多少)
			bool wantSpray = o.Spray && t.Need.Any(c => c is C.Corrupt or C.Crimson or C.Hallow);
			if (wantSpray && gun)
				foreach (var c in t.Need)
					if (c is C.Corrupt or C.Crimson or C.Hallow) sprayInto.Add(c);
			var needNow = Need(raw);
			var sprayCovers = new HashSet<C>();
			foreach (var into in sprayInto)
			{
				if (needNow[(int)into] <= 0) continue;
				int sol = BiomeRules.SolutionFor(into);
				int have = InvCount(p, sol);
				// 每列(地表上 10、下 25 那条带,和 /clentaminate 默认一样)喷完的增量
				int half = pl.Scan.Width / 2 - 4;
				var colDelta = new Dictionary<int, int[]>();
				var colTiles = new Dictionary<int, int>();
				for (int cx = pl.Cx - half; cx <= pl.Cx + half; cx++)
				{
					if (cx < pl.Scan.Left || cx >= pl.Scan.Right) continue;
					int cg = Ground(cx, pl.Cy - 60, 220);
					if (cg < 0) continue;
					var dv = new int[BiomeRules.N];
					int n = 0;
					for (int yy = Math.Max(pl.Scan.Top, cg - 10); yy <= Math.Min(pl.Scan.Bottom - 1, cg + 25); yy++)
					{
						var tt = Main.tile[cx, yy];
						if (!tt.HasTile || !BiomeRules.SprayAims(tt.TileType, into)) continue;
						int to = BiomeRules.Converted(tt.TileType, into);
						BiomeRules.AddTile(dv, cx, yy, tt.TileType, -1);
						BiomeRules.AddTile(dv, cx, yy, to, 1);
						n++;
					}
					colDelta[cx] = dv; colTiles[cx] = n;
				}
				var acc = (int[])raw.Clone();
				int tiles = 0, w = -1;
				for (int d = 0; d <= half; d++)
				{
					foreach (int cx in d == 0 ? new[] { pl.Cx } : new[] { pl.Cx - d, pl.Cx + d })
						if (colDelta.TryGetValue(cx, out var dv)) { for (int i = 0; i < BiomeRules.N; i++) acc[i] += dv[i]; tiles += colTiles[cx]; }
					if (d >= 8 && Need(acc)[(int)into] <= 0) { w = d; break; }
				}
				bool full = w < 0;
				if (full) w = half;
				var st = new SprayStep { Into = into, Solution = sol, X1 = pl.Cx - w, X2 = pl.Cx + w, Tiles = tiles, Have = have };
				pl.Sprays.Add(st);
				raw = acc;
				// 现成的不够:地毯也放在这片里,铺完一起喷
				if (full) sprayCovers.Add(into);
			}

			// —— 2. 原地替换地表 + 平整(11-19 改:以前往地面上堆"地毯"、草种多时立泥柱,留缝绊脚)——
			// 平整后的目标地面 T 以下 depth 层:坑里的空格先填(从下往上),凸起 ≤3 格的削掉,其余实心的天然方块原地替换
			// (原版物块替换:手上的方块对着实心方块用,背包里最好的镐按镐力打够 100 就换掉,草种不能这么换)。地面一格都不抬高
			needNow = Need(raw);
			int[] EffW(int tile)
			{
				var v = new int[BiomeRules.N];
				if (tile < 0) return v;
				int tt = tile;
				foreach (var into in sprayCovers) { int cv = BiomeRules.Converted(tt, into); if (cv >= 0) tt = cv; }
				for (int i = 0; i < BiomeRules.N; i++) v[i] = BiomeRules.W((C)i, tt);
				return v;
			}
			// 会带来目标里没有的邪恶/神圣的料不用:珍珠沙补沙漠会把腐化抵消掉,黑檀沙补"纯沙漠"会顺带造出腐化
			bool SideEvil(int[] wv) => new[] { C.Corrupt, C.Crimson, C.Hallow }.Any(c => !t.Need.Contains(c) && wv[(int)c] > 0);
			bool pick = BestPickSlot(p) >= 0;
			int depth = Math.Clamp(o.MaxLayers, 1, 5);
			if (!pick) pl.Notes.Add("背包里没有镐:换不了原有方块(原版物块替换要镐),只能填坑");

			var cand = new List<(int item, int seed, int tile)>();
			var avail = new Dictionary<int, int>();
			var seen = new HashSet<int>();
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (!IsBlockItem(it) || !seen.Add(it.type)) continue;
				var wv = EffW(it.createTile);
				if (t.Need.Any(c => wv[(int)c] > 0) && !SideEvil(wv)) cand.Add((it.type, 0, it.createTile));
				avail[it.type] = InvCount(p, it.type);
			}
			foreach (var (seed, baseItem, grass) in BiomeRules.Seeds)
			{
				var wv = EffW(grass);
				if (!t.Need.Any(c => wv[(int)c] > 0) || SideEvil(wv)) continue;
				cand.Add((baseItem, seed, grass));
				avail[seed] = InvCount(p, seed);
				avail[baseItem] = InvCount(p, baseItem);
			}
			int Avail(int id) => avail.TryGetValue(id, out int v) ? v : 0;
			// 填坑的垫料:背包里最多的、不带邪恶神圣的普通方块(土/石/泥/沙…)
			int filler = seen.Where(id => !SideEvil(EffW(ContentSamples.ItemsByType[id].createTile)))
				.Where(id => BiomeRules.Natural(ContentSamples.ItemsByType[id].createTile) && !TileID.Sets.Falling[ContentSamples.ItemsByType[id].createTile])
				.OrderByDescending(Avail).FirstOrDefault();
			var remain = (int[])needNow.Clone();

			// 这一格放哪种料:对还缺的群系有正贡献、不让任何要的群系变少、不带多余邪恶神圣;会掉的沙子要下面有托
			(int item, int seed, int tile) Choose(int oldTile, bool top, bool supported)
			{
				var ow = EffW(oldTile);
				(int item, int seed, int tile) best = (0, 0, -1);
				long bestScore = 0;
				foreach (var cd in cand)
				{
					if (cd.seed > 0 && (!top || Avail(cd.seed) <= 0)) continue;
					if (Avail(cd.item) <= 0) continue;
					if (cd.seed == 0 && TileID.Sets.Falling[cd.tile] && !supported) continue;
					if (cd.tile == oldTile) continue;
					var nw = EffW(cd.tile);
					long sc = 0; bool hurt = false;
					foreach (var c in t.Need)
					{
						int gain = nw[(int)c] - ow[(int)c];
						if (gain < 0) hurt = true;
						if (remain[(int)c] > 0 && gain > 0) sc += Math.Min(gain, remain[(int)c]);
					}
					if (hurt || sc <= 0) continue;
					long score = sc * 1_000_000 + Math.Min(Avail(cd.item), 999_999);
					if (score > bestScore) { bestScore = score; best = cd; }
				}
				return best;
			}
			void Take(Cell cell, int oldTile, (int item, int seed, int tile) cd)
			{
				cell.Item = cd.item; cell.Seed = cd.seed; cell.Grass = cd.seed > 0 ? cd.tile : -1; cell.Old = oldTile;
				avail[cd.item] = Avail(cd.item) - 1;
				if (cd.seed > 0) avail[cd.seed] = Avail(cd.seed) - 1;
				var nw = EffW(cd.tile); var ow = EffW(oldTile);
				for (int i = 0; i < BiomeRules.N; i++) remain[i] = Math.Max(0, remain[i] - (nw[i] - ow[i]));
			}
			int nFill = 0, nDig = 0, nSwap = 0, dropped = 0;
			if (o.Place)
			{
				// a. 填坑:每个坑整列一起定料,定不齐就这一列不平整(别填一半留个台阶)
				foreach (var col in cols.Where(c => c.T < c.S))
				{
					var tmp = new List<Cell>();
					for (int yy = col.S - 1; yy >= col.T; yy--)
					{
						var cell = new Cell { X = col.X, Y = yy, Top = col.T, Layer = yy - col.T, Kind = CellKind.Fill };
						var cd = Choose(-1, yy == col.T, true);
						if (cd.item == 0 && filler > 0 && Avail(filler) > 0) cd = (filler, 0, ContentSamples.ItemsByType[filler].createTile);
						if (cd.item == 0) { tmp.Add(null); break; }
						Take(cell, -1, cd);
						tmp.Add(cell);
					}
					if (tmp.Contains(null))
					{
						// 退料
						foreach (var cell in tmp.Where(c => c != null))
						{
							avail[cell.Item] = Avail(cell.Item) + 1;
							if (cell.Seed > 0) avail[cell.Seed] = Avail(cell.Seed) + 1;
							var nw = EffW(cell.Seed > 0 ? cell.Grass : cell.Tile);
							for (int i = 0; i < BiomeRules.N; i++) remain[i] += nw[i];
						}
						col.T = col.S; dropped++;
						continue;
					}
					pl.Cells.AddRange(tmp);
					nFill += tmp.Count;
				}
				// b. 削包:凸起那几格挖掉(要镐)
				foreach (var col in cols.Where(c => c.T > c.S))
				{
					if (!pick) { col.T = col.S; continue; }
					for (int yy = col.S; yy < col.T; yy++)
					{
						int old = Main.tile[col.X, yy].TileType;
						pl.Cells.Add(new Cell { X = col.X, Y = yy, Top = col.T, Layer = yy - col.T, Kind = CellKind.Dig, Old = old });
						var ow = EffW(old);
						foreach (var c in t.Need) remain[(int)c] += Math.Max(0, ow[(int)c]);   // 挖掉的原来算数的格要补回来
						nDig++;
					}
				}
				// c. 原地替换:目标地面往下 depth 层,一层换完再换下一层,同一层中间往两边
				var stop = new HashSet<int>();
				for (int L = 0; L < depth && pick; L++)
				{
					if (!t.Need.Any(c => remain[(int)c] > 0)) break;
					foreach (var col in cols)
					{
						if (!t.Need.Any(c => remain[(int)c] > 0)) break;
						if (stop.Contains(col.X)) continue;
						int yy = col.T + L;
						if (yy < col.S) continue;   // 坑里那几格上面已经填了
						var tl = Main.tile[col.X, yy];
						if (!tl.HasTile || !BiomeRules.Natural(tl.TileType) || (avoid != null && avoid.Contains(Key(col.X, yy))) || Blueprints.Protects(col.X, yy))
						{ stop.Add(col.X); continue; }
						var below = Main.tile[col.X, yy + 1];
						bool sup = below.HasTile && Main.tileSolid[below.TileType] && !Main.tileSolidTop[below.TileType];
						var cd = Choose(tl.TileType, yy == col.T, sup);
						if (cd.item == 0)
						{
							// 已经是要的那种泥/土、只差种草:不用换,直接种
							var sd = yy == col.T ? cand.FirstOrDefault(c => c.seed > 0 && Avail(c.seed) > 0 && ContentSamples.ItemsByType[c.item].createTile == tl.TileType) : default;
							if (sd.seed > 0)
							{
								var gw = EffW(sd.tile); var ow = EffW(tl.TileType);
								if (t.Need.Any(c => remain[(int)c] > 0 && gw[(int)c] > ow[(int)c]))
								{
									var cell0 = new Cell { X = col.X, Y = yy, Top = col.T, Layer = L, Kind = CellKind.Swap };
									Take(cell0, tl.TileType, sd);
									avail[sd.item] = Avail(sd.item) + 1;   // 底块不用放
									pl.Cells.Add(cell0);
								}
							}
							continue;
						}
						var cell = new Cell { X = col.X, Y = yy, Top = col.T, Layer = L, Kind = CellKind.Swap };
						cell.DigFirst = BiomeRules.GrassBase(tl.TileType) == ContentSamples.ItemsByType[cd.item].createTile;
						Take(cell, tl.TileType, cd);
						pl.Cells.Add(cell);
						nSwap++;
					}
				}
			}
			int unplaced = t.Need.Sum(c => remain[(int)c]);
			pl.Unplaced = unplaced;
			if (unplaced > 0 && o.Place)
				pl.Notes.Add($"框里能换的地方不够(能动的 {cols.Count} 列、往下 {depth} 层),还差 " +
					string.Join(" ", t.Need.Where(c => remain[(int)c] > 0).Select(c => $"{BiomeRules.Names[(int)c]}{remain[(int)c]}")) +
					"。加 max_layers(最多 5)、换平一点的地方,或者 search:true 找现成群系旁边的点");
			if (dropped > 0) pl.Notes.Add($"{dropped} 个坑没有垫料填(要土块/石块之类),那几列不平整");

			// 缺料:按"一块顶最多种"挑推荐的料(只在地方够、料不够时)
			var missRemain = (int[])remain.Clone();
			if (o.Place && t.Need.Any(c => missRemain[(int)c] > 0))
			{
				var options = BiomeRules.KnownBlocks.Select(id => (id, seed: 0, tile: ContentSamples.ItemsByType[id].createTile))
					.Concat(BiomeRules.Seeds.Select(s => (id: s.baseItem, seed: s.seed, tile: s.grass)));
				foreach (var c in t.Need.Where(c => missRemain[(int)c] > 0).ToList())
				{
					if (missRemain[(int)c] <= 0) continue;
					var pk = options.Select(op => (op, w: EffW(op.tile)))
						.Where(x => x.w[(int)c] > 0 && !SideEvil(x.w))
						.OrderByDescending(x => t.Need.Count(cc => missRemain[(int)cc] > 0 && x.w[(int)cc] > 0))
						.ThenBy(x => x.op.seed)
						.FirstOrDefault();
					if (pk.w == null) { pl.Notes.Add($"{BiomeRules.Names[(int)c]} 没有能放的方块(表里没有权重 > 0 的)"); continue; }
					int cnt = (missRemain[(int)c] + pk.w[(int)c] - 1) / pk.w[(int)c];
					for (int i = 0; i < BiomeRules.N; i++) missRemain[i] = Math.Max(0, missRemain[i] - pk.w[i] * cnt);
					void Miss(int id, int n)
					{
						pl.Missing.Add(new Dictionary<string, object>
						{
							["item"] = id, ["name"] = BiomeRules.ItemName(id), ["short"] = n, ["have"] = InvCount(p, id),
							["in_chests"] = StashLedger.CountInChests(p, id), ["for"] = BiomeRules.Names[(int)c], ["source"] = BiomeRules.Source(id),
						});
					}
					Miss(pk.op.id, cnt);
					if (pk.op.seed > 0) Miss(pk.op.seed, cnt);
				}
			}

			// 格子算进去(EffW 已经按喷完算了):换的 = 新 - 旧,填的 = 新,挖的 = -旧
			foreach (var cell in pl.Cells)
			{
				var nw = cell.Kind == CellKind.Dig ? new int[BiomeRules.N] : EffW(cell.Seed > 0 ? cell.Grass : cell.Tile);
				var ow = EffW(cell.Old);
				for (int i = 0; i < BiomeRules.N; i++) raw[i] += nw[i] - ow[i];
				if (cell.Kind == CellKind.Dig) continue;
				bool needBase = cell.Kind == CellKind.Fill || cell.Old != cell.Tile;
				if (needBase) pl.Use[cell.Item] = (pl.Use.TryGetValue(cell.Item, out int u) ? u : 0) + 1;
				if (cell.Seed > 0) pl.Use[cell.Seed] = (pl.Use.TryGetValue(cell.Seed, out int s2) ? s2 : 0) + 1;
			}
			pl.Counts = (nFill, nDig, pl.Cells.Count(c => c.Kind == CellKind.Swap));
			// 喷雾要扫到换过的地方:超出喷的范围就加宽
			if (pl.Cells.Count > 0)
				foreach (var st in pl.Sprays.Where(s => sprayCovers.Contains(s.Into)))
				{
					st.X1 = Math.Min(st.X1, pl.Cells.Min(c => c.X) - 2);
					st.X2 = Math.Max(st.X2, pl.Cells.Max(c => c.X) + 2);
					st.Tiles += pl.Cells.Count(c => c.Kind != CellKind.Dig && BiomeRules.Converted(c.Seed > 0 ? c.Grass : c.Tile, st.Into) >= 0);
				}
			foreach (var st in pl.Sprays)
			{
				st.Bottles = st.Tiles / BottlePerTiles + 1;
				if (st.Have < st.Bottles)
					pl.Missing.Add(new Dictionary<string, object> { ["item"] = st.Solution, ["name"] = BiomeRules.ItemName(st.Solution), ["short"] = st.Bottles - st.Have, ["have"] = st.Have, ["in_chests"] = StashLedger.CountInChests(p, st.Solution), ["for"] = BiomeRules.Names[(int)st.Into], ["source"] = BiomeRules.Source(st.Solution) });
			}
			if (wantSpray && !gun)
			{
				// 估一下有枪能省多少:框里能被喷成目标的现成方块
				int could = 0;
				var into0 = t.Need.First(c => c is C.Corrupt or C.Crimson or C.Hallow);
				for (int xx = pl.Scan.Left; xx < pl.Scan.Right; xx++)
					for (int yy = pl.Scan.Top; yy < pl.Scan.Bottom; yy++)
						if (Main.tile[xx, yy].HasTile && BiomeRules.SprayAims(Main.tile[xx, yy].TileType, into0)) could++;
				pl.Notes.Add($"背包里没有环境改造枪,这次全按放方块算。框里有 {could} 格现成方块能被{BiomeRules.ItemName(BiomeRules.SolutionFor(into0))}喷成{BiomeRules.Names[(int)into0]}——有枪({BiomeRules.Source(ItemID.Clentaminator)})+溶液能少放很多");
			}

			pl.After = BiomeRules.NetOf(raw);
			pl.Enough = t.Need.All(c => pl.After[(int)c] >= BiomeRules.Threshold(c));
			pl.HaveAll = pl.Missing.Count == 0;
			pl.Layout = pl.Cells.Count == 0 ? "不用放方块" :
				$"原地替换 x{pl.Cells.Min(c => c.X)}..{pl.Cells.Max(c => c.X)}:换 {pl.Counts.swap} 格(地面往下最多 {pl.Cells.Where(c => c.Kind == CellKind.Swap).Select(c => c.Layer + 1).DefaultIfEmpty(0).Max()} 层)、填坑 {pl.Counts.fill} 格、削包 {pl.Counts.dig} 格。地面不抬高,做完比原来平";

			// 扩散
			if (Main.hardMode && t.Need.Any(c => c is C.Corrupt or C.Crimson or C.Hallow))
				pl.Notes.Add(WorldGen.AllowedToSpreadInfections
					? $"困难模式会传染:每块邪恶/神圣方块随机往 ±3 格内的可传染方块(草/石/沙/冰…)扩散{(NPC.downedPlantBoss ? "(打完世纪之花减半)" : "")}。不想扩散就在两头各留 3 格宽隔离带(挖空或换木头/砖),或者定期用绿溶液喷外面"
					: "这个世界关了群系扩散(WorldGen.AllowedToSpreadInfections=false),不会传染");
			if (t.Need.Contains(C.Mushroom))
				pl.Notes.Add("蘑菇草只长在泥块上、至少一面挨着空气;地表蘑菇地白天也算发光蘑菇群系。草种用掉 1 个种 1 格");
			return pl;
		}

		// ———————————— 找点:看附近哪里最省 ————————————
		// 扫描框按原版大小,候选站点每 4 列一个(站在地面上),用前缀和数框里的群系方块;
		// 能喷的按"框里能被喷的格数"折算。分数 = 还要放几块 + 离人多远/20
		public static List<Dictionary<string, object>> Search(BiomeRules.Target t, int px, int py, int radius, Opts o)
		{
			var p = Main.LocalPlayer;
			int W = Main.buffScanAreaWidth, H = Main.buffScanAreaHeight;
			radius = Math.Clamp(radius, 50, 1500);
			int x0 = Math.Max(50, px - radius), x1 = Math.Min(Main.maxTilesX - 50, px + radius);
			var cands = new List<(int x, int g)>();
			for (int x = x0; x <= x1; x += 4)
			{
				int g = Ground(x, Math.Max(40, py - 150), 300);
				if (g < 0) continue;
				if (Main.tile[x, g - 1].LiquidAmount > 0 || Main.tile[x, g - 2].LiquidAmount > 0) continue;
				if (t.Surface && g - 2 >= Main.worldSurface) continue;
				cands.Add((x, g));
			}
			if (cands.Count == 0) return new();
			int left = Math.Max(1, x0 - W / 2 - 1), right = Math.Min(Main.maxTilesX - 2, x1 + W / 2 + 1);
			int top = Math.Max(1, cands.Min(c => c.g) - 2 - H / 2 - 1), bottom = Math.Min(Main.maxTilesY - 2, cands.Max(c => c.g) - 2 + H / 2 + 1);
			if (bottom - top > 700) { bottom = top + 700; cands = cands.Where(c => c.g - 2 + H / 2 < bottom).ToList(); }
			int cw = right - left + 1, ch = bottom - top + 1;
			int nc = BiomeRules.N;
			var spr = new List<C>();
			if (o.Spray && HasGun(p))
				foreach (var c in t.Need) if (c is C.Corrupt or C.Crimson or C.Hallow) spr.Add(c);
			int layers = nc + spr.Count;
			var pre = new int[layers][];
			for (int k = 0; k < layers; k++) pre[k] = new int[(cw + 1) * (ch + 1)];
			int Idx(int xx, int yy) => yy * (cw + 1) + xx;
			var cell = new int[layers];
			for (int yy = 0; yy < ch; yy++)
				for (int xx = 0; xx < cw; xx++)
				{
					Array.Clear(cell);
					var tl = Main.tile[left + xx, top + yy];
					if (tl.HasTile)
					{
						int ty = tl.TileType;
						if (!(TileID.Sets.isDesertBiomeSand[ty] && WorldGen.oceanDepths(left + xx, top + yy)))
							for (int k = 0; k < nc; k++) cell[k] = BiomeRules.W((C)k, ty);
						for (int s = 0; s < spr.Count; s++) cell[nc + s] = BiomeRules.SprayAims(ty, spr[s]) ? 1 : 0;
					}
					for (int k = 0; k < layers; k++)
						pre[k][Idx(xx + 1, yy + 1)] = cell[k] + pre[k][Idx(xx, yy + 1)] + pre[k][Idx(xx + 1, yy)] - pre[k][Idx(xx, yy)];
				}
			int Sum(int k, Rectangle r)
			{
				int ax = Math.Clamp(r.Left - left, 0, cw), bx = Math.Clamp(r.Right - left, 0, cw);
				int ay = Math.Clamp(r.Top - top, 0, ch), by = Math.Clamp(r.Bottom - top, 0, ch);
				return pre[k][Idx(bx, by)] - pre[k][Idx(ax, by)] - pre[k][Idx(bx, ay)] + pre[k][Idx(ax, ay)];
			}
			var scored = new List<(int x, int g, double score, int place, int[] net)>();
			foreach (var (x, g) in cands)
			{
				var r = BiomeRules.ScanRect(x, g - 2);
				var raw = new int[nc];
				for (int k = 0; k < nc; k++) raw[k] = Sum(k, r);
				var net = BiomeRules.NetOf(raw);
				var sn = BiomeRules.SignedNet(raw);
				var need = new int[nc];
				foreach (var c in t.Need) need[(int)c] = Math.Max(0, (int)Math.Ceiling(BiomeRules.Threshold(c) * (1 + o.Margin)) - sn[(int)c]);
				for (int s = 0; s < spr.Count; s++) need[(int)spr[s]] = Math.Max(0, need[(int)spr[s]] - Sum(nc + s, r));
				// 一块能同时顶 邪恶/神圣 + 沙漠/雪(黑檀沙、粉冰):两样取大;别的加起来
				int evil = t.Need.Where(c => c is C.Corrupt or C.Crimson or C.Hallow).Sum(c => need[(int)c]);
				int body = t.Need.Where(c => c is C.Desert or C.Snow).Sum(c => need[(int)c]);
				int other = t.Need.Where(c => c is C.Jungle or C.Mushroom).Sum(c => need[(int)c]);
				int place = (body > 0 ? Math.Max(evil, body) : evil) + other;
				// 同样要放的块数,框里余量大的(人挪几步不掉出群系)排前面
				double depth = t.Need.Min(c => Math.Min(3.0, net[(int)c] / (double)Math.Max(1, BiomeRules.Threshold(c))));
				scored.Add((x, g, place + Math.Abs(x - px) / 20.0 - depth * 10, place, net));
			}
			var res = new List<Dictionary<string, object>>();
			foreach (var s in scored.OrderBy(s => s.score))
			{
				if (res.Count >= 5) break;
				if (res.Any(r => Math.Abs((int)r["x"] - s.x) < 40)) continue;
				res.Add(new Dictionary<string, object>
				{
					["x"] = s.x, ["y"] = s.g - 1, ["ground"] = s.g, ["place_estimate"] = s.place, ["dist"] = Math.Abs(s.x - px),
					["now"] = t.Need.ToDictionary(c => BiomeRules.Keys[(int)c], c => s.net[(int)c]),
				});
			}
			return res;
		}

		public static Dictionary<string, object> PlanDict(Plan pl, bool cells = false)
		{
			var t = pl.T;
			var d = new Dictionary<string, object>
			{
				["target"] = t.Key, ["label"] = t.Label,
				["stand"] = new { x = pl.Cx, ground = pl.Ground, center_row = pl.Cy },
				["scan"] = new { x1 = pl.Scan.Left, x2 = pl.Scan.Right - 1, y1 = pl.Scan.Top, y2 = pl.Scan.Bottom - 1 },
				["comps"] = t.Need.Select(c => new Dictionary<string, object>
				{
					["biome"] = BiomeRules.Names[(int)c], ["key"] = BiomeRules.Keys[(int)c], ["threshold"] = BiomeRules.Threshold(c),
					["goal"] = pl.Goal[(int)c], ["now"] = pl.Net0[(int)c], ["after"] = pl.After[(int)c],
					["ok_after"] = pl.After[(int)c] >= BiomeRules.Threshold(c),
				}).ToList(),
				["raw_now"] = Enumerable.Range(0, BiomeRules.N).Where(i => pl.Raw0[i] != 0).ToDictionary(i => BiomeRules.Keys[i], i => pl.Raw0[i]),
				["enough"] = pl.Enough,
				["have_all"] = pl.HaveAll,
				["sprays"] = pl.Sprays.Select(s => new Dictionary<string, object>
				{
					["into"] = BiomeRules.Names[(int)s.Into], ["solution"] = BiomeRules.ItemName(s.Solution), ["solution_id"] = s.Solution,
					["x1"] = s.X1, ["x2"] = s.X2, ["tiles"] = s.Tiles, ["bottles_est"] = s.Bottles, ["bottles_have"] = s.Have,
				}).ToList(),
				["place"] = pl.Use.Select(kv => new Dictionary<string, object> { ["item"] = kv.Key, ["name"] = BiomeRules.ItemName(kv.Key), ["count"] = kv.Value }).ToList(),
				["layout"] = pl.Layout,
				["leveling"] = new { fill = pl.Counts.fill, dig = pl.Counts.dig, swap = pl.Counts.swap },
				["unplaced"] = pl.Unplaced,
				["missing"] = pl.Missing,
				["notes"] = pl.Notes,
			};
			if (cells) d["cells"] = pl.Cells.Select(c => new[] { c.X, c.Y, c.Item, c.Seed }).ToList();
			return d;
		}

		// ———————————— 执行 ————————————
		enum Ph { Idle, Walk, Place, Seed, Spray, Verify, Done }
		static Ph _ph = Ph.Idle;
		static Plan _pl;
		static Opts _opts;
		static bool _replanned;
		static int _placeRounds;
		static readonly HashSet<long> _bad = new();   // 放不上跳过的格,补位重规划时避开
		static long Key(int x, int y) => ((long)x << 20) | (uint)y;
		static int _job, _sprayIdx, _verifyFrames, _waitLog, _t0Frames;
		static uint _deadline, _t0;
		static Cell _cur;
		static string _curKind = "";      // use / any / walk
		static string _waiting = "";
		static bool[] _zones;
		static int[] _liveNet, _calcNet;
		static bool _ugWall;
		static int _sprayStopped;
		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is not (Ph.Idle or Ph.Done);

		public static bool Start(Plan pl, Opts o, bool partial, int seconds, out string why)
		{
			why = "";
			_opts = o;
			// 【原版方块替换开关】(建造开关第 10 项,0 = 开)。铺地狱桥(HellDeck)会把它关掉、存档记着,11-19 实测换地表全报 occupied。
			// 开工时临时打开,结束还原
			var lp = Main.LocalPlayer;
			_swapPrev = lp.builderAccStatus[10];
			lp.builderAccStatus[10] = 0;
			if (IsRunning) Stop("重新开始");
			bool canSpray = pl.Sprays.Count > 0 && pl.Sprays.All(s => s.Have > 0);
			if (!partial && !pl.HaveAll && !canSpray) { why = "缺料(见 missing),先备齐;只想做能做的部分加 partial:true"; return false; }
			// 有喷雾的不拦:喷雾实际转的比估的多,喷完会按实际情况重新规划
			if (!partial && !pl.Enough && pl.Sprays.Count == 0) { why = "按规划做完也不达标(见 comps.after / notes),换地方(search:true)或加料;硬做加 partial:true"; return false; }
			_pl = pl;
			_ph = Ph.Walk;
			_job = 0; _sprayIdx = 0; _verifyFrames = 0; _cur = null; _curKind = ""; _waiting = ""; _sprayStopped = 0; _replanned = false; _placeRounds = 0; _bad.Clear();
			_zones = null; _liveNet = null; _calcNet = null;
			_t0 = Main.GameUpdateCount;
			_deadline = Main.GameUpdateCount + (uint)(Math.Clamp(seconds <= 0 ? 900 : seconds, 60, 3600) * 60);
			Outcome = "running"; Reason = "";
			DiagLog.Write($"{Log} 开始 {pl.T.Label} 站点({pl.Cx},{pl.Ground}) 地毯{pl.Cells.Count}格 喷{pl.Sprays.Count}次 现在 " +
				string.Join(" ", pl.T.Need.Select(c => $"{BiomeRules.Names[(int)c]}{pl.Net0[(int)c]}/{BiomeRules.Threshold(c)}")));
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why);
		}

		static int _swapPrev = -1;
		static bool _curDig;
		static int _digType0, _useFrames;
		const int UseTimeout = 240;

		static void Finish(string outcome, string reason)
		{
			if (_swapPrev >= 0 && Main.LocalPlayer != null) { Main.LocalPlayer.builderAccStatus[10] = _swapPrev; _swapPrev = -1; }
			CancelSub();
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
			DiagLog.Write($"{Log} 结束 {outcome} {reason} 用时{(Main.GameUpdateCount - _t0) / 60}秒 " +
				(_pl != null ? $"地毯 {_pl.Cells.Count(c => Filled(c))}/{_pl.Cells.Count} 跳过 {_pl.Cells.Count(c => c.Skip)}" : ""));
		}

		static void CancelSub()
		{
			if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
			_job = 0;
			if (_curKind == "any" && PlaceAnywhere.IsRunning) PlaceAnywhere.Stop();
			if (_curKind == "use" && ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			if (_ph == Ph.Spray && Clentaminate.IsRunning) Clentaminate.Stop("群系建造停了");
			_cur = null; _curKind = "";
		}

		static bool Filled(Cell c)
		{
			var t = Main.tile[c.X, c.Y];
			if (c.Kind == CellKind.Dig) return !t.HasTile || Main.tileCut[t.TileType];
			if (!t.HasTile) return false;
			int ty = t.TileType, want = c.Tile;
			// 底块对、只是上面长了别的草(11-19:刚填的泥块被旁边的猩红丛林草长过去)也算放好了;要种草的到种草那步先敲回泥块
			if (BiomeRules.GrassBase(ty) == want) return true;
			if (c.Seed > 0) return ty == want || ty == c.Grass;
			// 喷过以后变成了转化后的那种也算
			return ty == want || ty == BiomeRules.Converted(want, C.Corrupt) || ty == BiomeRules.Converted(want, C.Crimson) || ty == BiomeRules.Converted(want, C.Hallow);
		}

		static bool Seeded(Cell c) => Main.tile[c.X, c.Y].HasTile && Main.tile[c.X, c.Y].TileType == c.Grass;

		// 20 格内有会追人的怪,或者 2 秒内挨过打
		const int ThreatRange = 20;
		static bool Threat(Player p)
		{
			if (p.immune && p.immuneTime > 0 && p.statLife < p.statLifeMax2) return true;
			float r2 = ThreatRange * 16f * ThreatRange * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || n.townNPC || n.lifeMax <= 5 || n.dontTakeDamage) continue;
				if (Vector2.DistanceSquared(n.Center, p.Center) <= r2) return true;
			}
			return false;
		}

		static bool InBody(Player p, int x, int y)
		{
			int x0 = (int)(p.position.X / 16f), x1 = (int)((p.position.X + p.width - 1) / 16f);
			int y0 = (int)(p.position.Y / 16f), y1 = (int)((p.position.Y + p.height - 1) / 16f);
			return x >= x0 && x <= x1 && y >= y0 && y <= y1;
		}

		static bool Exposed(int x, int y)
		{
			foreach (var (dx, dy) in new[] { (0, -1), (-1, 0), (1, 0), (0, 1) })
			{
				var t = Main.tile[x + dx, y + dy];
				if (!t.HasTile || Main.tileCut[t.TileType] || !Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) return true;
			}
			return false;
		}

		static bool Supported(Cell c)
		{
			var b = Main.tile[c.X, c.Y + 1];
			return b.HasTile && Main.tileSolid[b.TileType];
		}

		static void GoNear(int x, int y, int radius)
		{
			_job = NavRunner.ReserveId();
			NavRunner.Go(_job, new NearestStand(new TilePos(x, y), radius));
			_curKind = "walk";
		}

		// 编排:只发原语(导航、ItemUseCoordinator、PlaceAnywhere、Clentaminate),自己不写控制
		static uint _lastTick;
		public static void Tick()
		{
			if (!IsRunning) return;
			_lastTick = Main.GameUpdateCount;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			if (Main.GameUpdateCount >= _deadline) { Finish("stopped", "time_up"); return; }

			// 子动作还在跑:等它
			if (_curKind == "walk")
			{
				if (NavRunner.IsActive && NavRunner.CurrentId == _job) { _waiting = "走路"; return; }
				if (NavRunner.IsActive) { Finish("stopped", $"导航被 #{NavRunner.CurrentId} 顶掉"); return; }
				var st = NavRunner.StateOf(_job);
				_job = 0; _curKind = "";
				if (st is { State: "cancelled" }) { Finish("stopped", "导航被叫停"); return; }
				if (st is not { State: "arrived" } && _cur != null) { _cur.Fails++; _cur.Why = $"走不过去 {st?.State} {st?.Reason}"; }
				if (_ph == Ph.Walk && st is not { State: "arrived" }) DiagLog.Write($"{Log} 走到站点没到:{st?.State} {st?.Reason},就地开始");
				if (_ph == Ph.Walk) { _ph = Ph.Spray; return; }
				if (_ph == Ph.Verify) _verifyFrames = 0;
				_cur = null;
				return;
			}
			if (_curKind == "use")
			{
				if (ItemUseCoordinator.IsActive)
				{
					_waiting = $"{(_curDig ? "挖" : "放")} ({_cur?.X},{_cur?.Y})";
					// 【兜底】一个动作 4 秒还没结果(11-19:敲 (3747,381) 原版那几下没打中,协调器按理论伤害一直啃,卡了 10 分钟)
					if (++_useFrames < UseTimeout) return;
					ItemUseCoordinator.Stop();
					DiagLog.Write($"{Log} ({_cur?.X},{_cur?.Y}) {_waiting} {UseTimeout} 帧没结果,停掉,下回先走近");
					if (_cur != null) { _cur.Fails++; _cur.Why = "动作超时"; _cur.NearFirst = true; }
					_cur = null; _curKind = ""; _curDig = false;
					return;
				}
				// 挖:原版镐子第一下打草块是把草打回底块(猩红丛林草→泥块),格子还在但类型变了 = 有进展,不算失败;
				// 要先挖再放的格,打成了要的底块(泥块)就直接算放好了
				var ct = _cur != null ? Main.tile[_cur.X, _cur.Y] : default;
				// 挖/敲只认"格子真的变了"(11-19:敲没打中,却因为"底块对就算放好"被判成功,同一格敲了 5 分钟)
				bool ok = _cur != null && (_curDig ? !ct.HasTile || Main.tileCut[ct.TileType] || ct.TileType != _digType0
					: _ph == Ph.Seed ? Seeded(_cur) : Filled(_cur));
				if (!ok && _cur != null)
				{
					_cur.Fails++;
					_cur.Why = _curDig ? $"挖了没挖掉:{ItemUseCoordinator.Outcome} {ItemUseCoordinator.Reason}" : $"挥了没放上:{ItemUseCoordinator.Outcome} {ItemUseCoordinator.Reason}";
					if (_curDig) _cur.NearFirst = true;   // 没打中多半是站位/手长,下回先走到它正上方
					// 原版不肯直接换(一下都没挥):下次先挖掉再放
					if (!_curDig && _ph == Ph.Place && _cur.Kind == CellKind.Swap && !_cur.DigFirst && Main.tile[_cur.X, _cur.Y].HasTile)
					{ _cur.DigFirst = true; DiagLog.Write($"{Log} ({_cur.X},{_cur.Y}) tile {Main.tile[_cur.X, _cur.Y].TileType} 原版不肯直接换,改成先挖再放"); }
				}
				_curDig = false;
				_cur = null; _curKind = "";
			}
			else if (_curKind == "any")
			{
				if (PlaceAnywhere.IsRunning) { _waiting = $"PlaceAnywhere ({_cur?.X},{_cur?.Y})"; return; }
				bool ok = _cur != null && Filled(_cur);
				if (!ok && _cur != null) { _cur.Fails++; _cur.Why = $"PlaceAnywhere {PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}"; }
				_cur = null; _curKind = "";
			}
			foreach (var c in _pl.Cells) if (!c.Skip && c.Fails >= MaxCellFails) { c.Skip = true; DiagLog.Write($"{Log} ({c.X},{c.Y}) 跳过:{c.Why}"); }

			// 有怪:不起新动作(走位/打怪照常)
			// 只为近处的怪让手(11-19:单人自动战斗不限距离,夜里猩红地 50~60 格外打不着的怪一直算"有目标",种草 300 秒只种了 5 格)
			if (_ph is Ph.Place or Ph.Seed && Combat.Enabled && Combat.HasTarget(p) && Threat(p)) { _waiting = "让给打怪"; return; }
			if (_ph is Ph.Place or Ph.Seed && (ItemUseCoordinator.IsActive || PlaceAnywhere.IsRunning || MineCoordinator.IsActive)) { _waiting = "手被别的动作占着"; return; }

			switch (_ph)
			{
				case Ph.Walk:
				{
					int px = (int)(p.Center.X / 16f);
					if (Math.Abs(px - _pl.Cx) <= 25) { _ph = Ph.Spray; return; }
					GoNear(_pl.Cx, _pl.Ground - 1, 6);
					return;
				}
				case Ph.Place: TickCells(p, false); return;
				case Ph.Seed: TickCells(p, true); return;
				case Ph.Spray: TickSpray(p); return;
				case Ph.Verify: TickVerify(p); return;
			}
		}

		static void TickCells(Player p, bool seed)
		{
			var pending = _pl.Cells.Where(c => !c.Skip && (seed ? c.Seed > 0 && Filled(c) && !Seeded(c) : !Filled(c))).ToList();
			if (pending.Count == 0)
			{
				if (!seed) { _ph = Ph.Seed; return; }
				// 【补位】有格子放不上被跳过、现在还没到目标:避开那些格再规划一轮(最多 2 轮)
				var netNow = BiomeRules.SignedNet(BiomeRules.RawAt(_pl.Cx, _pl.Cy));
				if (_placeRounds < 2 && _pl.Cells.Any(c => c.Skip || c.Kind != CellKind.Dig && !Filled(c)) && _pl.T.Need.Any(c => netNow[(int)c] < _pl.Goal[(int)c]))
				{
					_placeRounds++;
					foreach (var c in _pl.Cells.Where(c => c.Skip)) _bad.Add(Key(c.X, c.Y));
					var np = Make(_pl.T, _pl.Cx, _pl.Ground, _opts ?? new Opts(), out string why3, _bad);
					if (np != null && np.Cells.Count > 0)
					{
						DiagLog.Write($"{Log} 补位第{_placeRounds}轮:跳过了 {_bad.Count} 格,还差 " + string.Join(" ", _pl.T.Need.Select(c => $"{BiomeRules.Names[(int)c]}{netNow[(int)c]}/{_pl.Goal[(int)c]}")) + $",再铺 {np.Cells.Count} 格");
						_pl = np; _sprayIdx = 0;
						_ph = Ph.Place;
						return;
					}
				}
				_ph = Ph.Spray;
				return;
			}
			int item = 0;
			Cell pick = null;
			// 【先削包】凸起那几格从上往下挖(要镐),挖完再填、再换
			if (!seed && pending.Any(c => c.Kind == CellKind.Dig))
			{
				var digs = pending.Where(c => c.Kind == CellKind.Dig).ToList();
				var dg = digs.Where(c => Reach.CanMine(p, c.X, c.Y)).OrderBy(c => c.Y).ThenBy(c => Math.Abs(c.X - p.Center.X / 16f)).FirstOrDefault();
				if (dg != null)
				{
					int ps = BestPickSlot(p);
					if (ps < 0) { foreach (var c in digs) { c.Skip = true; c.Why = "没有镐"; } return; }
					ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = dg.X, TargetWy = dg.Y, Slot = PlaceAction.HomeSlot(ps), Strict = true });
					_digType0 = Main.tile[dg.X, dg.Y].TileType;
					_cur = dg; _curKind = "use"; _curDig = true; _useFrames = 0;
					return;
				}
				var dn = digs.OrderBy(c => Math.Abs(c.X - p.Center.X / 16f) + Math.Abs(c.Y - p.Center.Y / 16f)).First();
				if (++dn.Moves > 5) { dn.Skip = true; dn.Why = $"走了 {dn.Moves - 1} 趟还是够不着"; return; }
				_cur = dn;
				GoNear(dn.X, dn.Y - 1, 2);
				return;
			}
			// 够得着、下面有托(填的格,会掉的沙子)、不在身子里的,上层优先、近的优先
			foreach (var c in pending.OrderBy(c => c.Layer).ThenBy(c => Math.Abs(c.X - p.Center.X / 16f)))
			{
				if (!seed && NeedsSupport(c) && !Supported(c)) continue;
				if (seed && !Exposed(c.X, c.Y)) { c.Skip = true; c.Why = "四面都被盖住了,种了也会退回泥/土"; continue; }
				if (c.NearFirst) continue;
				// 要先挖(或敲回泥块)的按挖掘手长量,放的按放置手长量(放多一项 blockRange)
				if (InBody(p, c.X, c.Y) || !(NeedsHit(c, seed) ? Reach.CanMine(p, c.X, c.Y) : Reach.CanPlace(p, c.X, c.Y))) continue;
				pick = c; break;
			}
			if (pick != null)
			{
				// 种草的格被别的草占了(底块是对的):镐子敲一下,原版第一下把草敲回泥块/土块,再种
				var pt = Main.tile[pick.X, pick.Y];
				if (seed && pt.HasTile && pt.TileType != pick.Tile && pt.TileType != pick.Grass && BiomeRules.GrassBase(pt.TileType) == pick.Tile)
				{
					int ps = BestPickSlot(p);
					if (ps < 0) { pick.Skip = true; pick.Why = "长了别的草,要镐敲回泥块,但没有镐"; return; }
					ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = pick.X, TargetWy = pick.Y, Slot = PlaceAction.HomeSlot(ps), Strict = true });
					_digType0 = pt.TileType;
					_cur = pick; _curKind = "use"; _curDig = true; _useFrames = 0;
					return;
				}
				// 要先挖的:那格还在就先用镐挖掉,下一轮再放
				if (!seed && pick.DigFirst && Main.tile[pick.X, pick.Y].HasTile && !Main.tileCut[Main.tile[pick.X, pick.Y].TileType])
				{
					int ps = BestPickSlot(p);
					if (ps < 0) { pick.Skip = true; pick.Why = "要先挖掉,但没有镐"; return; }
					ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = pick.X, TargetWy = pick.Y, Slot = PlaceAction.HomeSlot(ps), Strict = true });
					_digType0 = Main.tile[pick.X, pick.Y].TileType;
					_cur = pick; _curKind = "use"; _curDig = true; _useFrames = 0;
					return;
				}
				item = seed ? pick.Seed : pick.Item;
				int slot = PlaceAction.FindSlotById(item);
				if (slot < 0)
				{
					foreach (var c in pending.Where(c => (seed ? c.Seed : c.Item) == item)) { c.Skip = true; c.Why = $"{BiomeRules.ItemName(item)}用完了"; }
					DiagLog.Write($"{Log} {BiomeRules.ItemName(item)} 用完了,剩下这种的格跳过");
					return;
				}
				slot = PlaceAction.HomeSlot(slot);
				// Strict 是给挖矿的(目标格空了就报 target_gone);放置/草种不吸附,用默认
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = pick.X, TargetWy = pick.Y, Slot = slot, Strict = false });
				_cur = pick; _curKind = "use"; _useFrames = 0;
				return;
			}
			// 够不着:去最近那格(底下有托的)旁边
			var near = pending.Where(c => seed || !NeedsSupport(c) || Supported(c)).OrderBy(c => c.Layer).ThenBy(c => Math.Abs(c.X - p.Center.X / 16f) + Math.Abs(c.Y - p.Center.Y / 16f)).FirstOrDefault();
			if (near == null)
			{
				// 剩下的都悬空(下一层没铺上)= 跳过
				foreach (var c in pending) { c.Skip = true; c.Why = "下面那格没铺上"; }
				return;
			}
			// 为同一格走了 5 趟还放不上 = 跳过
			if (++near.Moves > 5) { near.Skip = true; near.Why = $"走了 {near.Moves - 1} 趟还是够不着"; return; }
			_cur = near;
			if (near.NearFirst)
			{
				// 上次动作超时:走到这一列正上方(站在它上面那格),再从头试
				near.NearFirst = false;
				GoNear(near.X, Math.Min(near.Y, near.Top) - 1, 1);
				return;
			}
			// 不用 PlaceAnywhere:每格要么原地替换(本来就是实心)、要么下面有托,不用接锚点链(11-18 实测它在梳子缝里让位让不开,还去搭平台梯)。
			// 格子压在身子里:往旁边走 3 列(两边轮流试)再放;别的够不着:走到那格上方
			if (InBody(p, near.X, near.Y))
			{
				int dir = ((near.Moves + near.X) & 1) == 0 ? 1 : -1;
				int sx = near.X + 3 * dir;
				int sg = Ground(sx, Math.Min(near.Y, near.Top) - 8, 20);
				GoNear(sx, sg > 0 ? sg - 1 : near.Y - 1, 1);
				near.Why = "格子在身子里,让开";
				return;
			}
			GoNear(near.X, Math.Min(near.Y, near.Top) - 1, 2);
		}

		// 这一格下一步是用镐(先挖掉 / 种草前把别的草敲回底块),不是放
		static bool NeedsHit(Cell c, bool seed)
		{
			var t = Main.tile[c.X, c.Y];
			if (!t.HasTile || Main.tileCut[t.TileType]) return false;
			if (seed) return t.TileType != c.Tile && t.TileType != c.Grass && BiomeRules.GrassBase(t.TileType) == c.Tile;
			return c.DigFirst;
		}

		// 要下面有托:填空格的,和换成会掉的沙子的(原版沙子下面空就掉下去)
		static bool NeedsSupport(Cell c)
		{
			if (c.Kind == CellKind.Fill || !Main.tile[c.X, c.Y].HasTile) return true;
			int tl = c.Tile;
			return tl >= 0 && TileID.Sets.Falling[tl];
		}

		static void TickSpray(Player p)
		{
			if (Clentaminate.IsRunning)
			{
				_waiting = "喷溶液";
				if (++_waitLog % 60 == 0)
				{
					var st = _pl.Sprays[_sprayIdx];
					var net = BiomeRules.NetOf(BiomeRules.RawAt(_pl.Cx, _pl.Cy));
					if (_pl.T.Need.All(c => net[(int)c] >= _pl.Goal[(int)c]))
					{
						DiagLog.Write($"{Log} 喷到 {BiomeRules.Names[(int)st.Into]} {net[(int)st.Into]}/{_pl.Goal[(int)st.Into]} 够了,停喷");
						Clentaminate.Stop("群系够了");
						_sprayStopped++;
					}
				}
				return;
			}
			if (_sprayIdx < _pl.Sprays.Count && _curKind == "spraying")
			{
				DiagLog.Write($"{Log} 喷完第{_sprayIdx + 1}次:{Clentaminate.Outcome} {Clentaminate.Reason}");
				_sprayIdx++;
				_curKind = "";
			}
			// 全部都够了就不再喷下一种
			var now = BiomeRules.NetOf(BiomeRules.RawAt(_pl.Cx, _pl.Cy));
			while (_sprayIdx < _pl.Sprays.Count && now[(int)_pl.Sprays[_sprayIdx].Into] >= _pl.Goal[(int)_pl.Sprays[_sprayIdx].Into]) _sprayIdx++;
			if (_sprayIdx >= _pl.Sprays.Count)
			{
				_curKind = "";
				if (!_replanned)
				{
					_replanned = true;
					// 第一遍喷完:按喷完的实际情况重新规划地毯。喷雾穿墙、5×5 地转,实际转的比按地表带估的多得多
					// (11-18 腐化沙漠估 442 格,1 秒转了 2000+),常常就不用放那么多了
					var np = Make(_pl.T, _pl.Cx, _pl.Ground, _opts ?? new Opts(), out string why2);
					if (np != null)
					{
						DiagLog.Write($"{Log} 喷完重新规划:地毯 {_pl.Cells.Count}→{np.Cells.Count} 格 喷 {np.Sprays.Count} 次 现在 " +
							string.Join(" ", np.T.Need.Select(c => $"{BiomeRules.Names[(int)c]}{np.Net0[(int)c]}/{np.Goal[(int)c]}")));
						_pl = np; _sprayIdx = 0;
					}
					else DiagLog.Write($"{Log} 重新规划失败:{why2},照原来的铺");
					if (_pl.Cells.Count > 0) { _ph = Ph.Place; return; }
				}
				_ph = Ph.Verify; _verifyFrames = 0;
				return;
			}
			var s = _pl.Sprays[_sprayIdx];
			// 先站到站点附近:/clentaminate 的地表带按开工时人所在那行往上 60 格找地面
			int px = (int)(p.Center.X / 16f);
			if (Math.Abs(px - _pl.Cx) > 30) { GoNear(_pl.Cx, _pl.Ground - 1, 6); return; }
			if (!Clentaminate.Start(s.X1, s.X2, null, null, 25, 0, s.Solution, false, 600, out string why))
			{
				DiagLog.Write($"{Log} 喷{BiomeRules.Names[(int)s.Into]}开不了:{why}");
				_pl.Notes.Add($"喷{BiomeRules.Names[(int)s.Into]}没开成:{why}");
				_sprayIdx++;
				return;
			}
			_curKind = "spraying";
			_waitLog = 0;
		}

		static void TickVerify(Player p)
		{
			int px = (int)(p.Center.X / 16f);
			if (_verifyFrames == 0 && Math.Abs(px - _pl.Cx) > 3)
			{
				int g = Ground(_pl.Cx, _pl.Ground - 12, 30);
				if (g > 0) { _verifyFrames = 1; GoNear(_pl.Cx, g - 1, 2); return; }
			}
			_waiting = "站着等群系刷新";
			if (++_verifyFrames < 150) return;
			_zones = BiomeRules.LiveZones(p);
			_liveNet = BiomeRules.LiveNet();
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			_calcNet = BiomeRules.NetOf(BiomeRules.RawAt(cx, cy));
			_ugWall = BiomeRules.UgDesertWall(Main.tile[cx, cy].WallType);
			bool ok = _pl.T.Need.All(c => _zones[(int)c]) && (!_pl.T.UgDesert || p.ZoneUndergroundDesert);
			string zs = string.Join(" ", _pl.T.Need.Select(c => $"{BiomeRules.ZoneNames[(int)c]}={_zones[(int)c]}({_liveNet[(int)c]}/{BiomeRules.Threshold(c)})"));
			Finish(ok ? "done" : "partial", (ok ? "达标:" : "没达标:") + zs + (_pl.T.UgDesert ? $" ZoneUndergroundDesert={p.ZoneUndergroundDesert}" : "") + $" 人在({cx},{cy})"
				+ (ok ? "" : ShortfallText(p)));
		}

		// 【partial 收尾讲清楚还缺什么】(11-20 联机第六天 鱼 C:"partial(没达标:ZoneGlowshroom=False(0/100))",不知道下一步干嘛)。
		// 每个没达标的群系还差几格、开工前就缺的料(身上/箱子里各几个、从哪来)、跳过的格子为什么、喷枪没开成的原因
		static string ShortfallText(Player p)
		{
			var parts = new List<string>();
			foreach (var c in _pl.T.Need)
			{
				if (_zones[(int)c]) continue;
				int have = _liveNet[(int)c], need = BiomeRules.Threshold(c);
				parts.Add($"{BiomeRules.Names[(int)c]}还差 {System.Math.Max(0, need - have)} 格(现在 {have}/{need})");
			}
			if (_pl.T.UgDesert && !p.ZoneUndergroundDesert) parts.Add("地下沙漠没成立(背后要沙漠墙/沙岩墙,人要在地下层)");
			foreach (var m in _pl.Missing.Take(4))
				parts.Add($"缺 {m.GetValueOrDefault("name")} {m.GetValueOrDefault("short")} 个(身上 {m.GetValueOrDefault("have")},箱子里 {m.GetValueOrDefault("in_chests")};{m.GetValueOrDefault("source")})");
			int skipped = _pl.Cells.Count(c => c.Skip);
			if (skipped > 0)
				parts.Add($"跳过 {skipped} 格:" + string.Join("、", _pl.Cells.Where(c => c.Skip).GroupBy(c => c.Why).Select(g => $"{g.Count()}格{g.Key}").Take(3)));
			int notFilled = _pl.Cells.Count(c => !c.Skip && !Filled(c));
			if (notFilled > 0) parts.Add($"{notFilled} 格没铺上");
			foreach (var n in _pl.Notes.Where(n => n.Contains("没开成")).Take(2)) parts.Add(n);
			if (parts.Count == 0) parts.Add("料和格子都做完了还是不够:框里原有的别的群系方块抵消太多,换地方(/biome_plan search:true)或扩大");
			return "。还缺:" + string.Join(";", parts) + "。补齐后再发一次 /biome_build(会按现在的样子重新规划)";
		}

		public static Dictionary<string, object> StatusDict()
		{
			var p = Main.LocalPlayer;
			var d = new Dictionary<string, object>
			{
				["outcome"] = Outcome, ["running"] = IsRunning, ["done"] = Outcome == "done", ["phase"] = _ph.ToString(),
				["reason"] = Reason, ["waiting_on"] = _waiting,
				// 诊断:离上次 Tick 几帧(Tick 链前面有分支提前 return 时这里会一直涨)、协调器在不在跑
				["tick_age"] = IsRunning ? (long)(Main.GameUpdateCount - _lastTick) : -1,
				["item_use_active"] = ItemUseCoordinator.IsActive, ["cur_kind"] = _curKind,
				["seconds"] = _ph == Ph.Idle ? 0 : (Main.GameUpdateCount - _t0) / 60,
			};
			if (_pl != null)
			{
				d["target"] = _pl.T.Key;
				d["stand"] = new[] { _pl.Cx, _pl.Ground };
				d["cells_total"] = _pl.Cells.Count;
				d["cells_done"] = _pl.Cells.Count(c => Filled(c));
				d["cells_skipped"] = _pl.Cells.Count(c => c.Skip);
				d["seeds_done"] = _pl.Cells.Count(c => c.Seed > 0 && Seeded(c));
				d["spray_step"] = $"{Math.Min(_sprayIdx, _pl.Sprays.Count)}/{_pl.Sprays.Count}";
				d["skipped_why"] = _pl.Cells.Where(c => c.Skip).GroupBy(c => c.Why).Select(gr => $"{gr.Count()}格:{gr.Key}").Take(5).ToList();
				var net = BiomeRules.NetOf(BiomeRules.RawAt(_pl.Cx, _pl.Cy));
				d["at_stand_now"] = _pl.T.Need.ToDictionary(c => BiomeRules.Keys[(int)c], c => $"{net[(int)c]}/{BiomeRules.Threshold(c)}");
			}
			if (_zones != null)
			{
				d["verify"] = _pl.T.Need.ToDictionary(c => BiomeRules.ZoneNames[(int)c], c => (object)new { zone = _zones[(int)c], game = _liveNet[(int)c], calc = _calcNet[(int)c], threshold = BiomeRules.Threshold(c) });
				if (_pl.T.UgDesert) d["ug_desert_wall"] = _ugWall;
			}
			return d;
		}
	}
}
