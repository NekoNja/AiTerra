using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 渔夫任务鱼该去哪钓(11-15 主播要渔夫任务跑通)。
	// 规则照抄原版 Projectile.FishingCheck_RollItemDrop(1.4.4 IL 导出核对):
	//   · 任务鱼只在"罕见(uncommon)"那一档出,并且前面的地形分支没先给别的东西
	//   · 地形看人站的地方(Player.ZoneXxx,原版 SceneMetrics 数人周围 buffScanArea 里的方块),高度看浮标那一行:
	//     0 天空(< 地表*0.5) 1 地表 2 地下(< rockLayer) 3 洞穴(< 底-300) 4 地狱
	//   · 先后:蜂蜜 > 地牢(地牢里地形分支全跳过) > 腐化/猩红 > 神圣(带沙漠一半走沙漠) > 发光蘑菇(只给 2475) > 雪 > 丛林 > 海洋 > 沙漠 > 普通
	//   · 腐化/猩红/神圣/雪/丛林/沙漠 罕见档一定给自己的东西,所以"普通"那批任务鱼要在这些地形之外钓;海洋条件成立时也会先给海洋的
	// 联机客户端只有身边的地图,所以找水池在服务器上做(服务器有整张图),单机直接在本地做
	public static class AnglerSpots
	{
		public enum Need { Honey, Corrupt, Crimson, Hallow, Mushroom, Snow, Jungle, Ocean, Desert, Pure }

		public readonly record struct Rule(Need need, int minH, int maxH);

		// 地狱(4)太危险,规则允许到 4 的一律只找到 3
		static readonly Dictionary<int, Rule> Rules = new()
		{
			[2451] = new(Need.Honey, 0, 3),
			[2454] = new(Need.Corrupt, 0, 3), [2485] = new(Need.Corrupt, 0, 3), [2457] = new(Need.Corrupt, 0, 3),
			[2477] = new(Need.Crimson, 0, 3), [2463] = new(Need.Crimson, 0, 3),
			[2465] = new(Need.Hallow, 2, 3), [2468] = new(Need.Hallow, 0, 1), [2471] = new(Need.Hallow, 0, 3),
			[2475] = new(Need.Mushroom, 0, 3),
			[2467] = new(Need.Snow, 0, 1), [2470] = new(Need.Snow, 1, 1), [2484] = new(Need.Snow, 2, 3), [2466] = new(Need.Snow, 2, 3),
			[2452] = new(Need.Jungle, 1, 1), [2483] = new(Need.Jungle, 1, 1), [2488] = new(Need.Jungle, 1, 1), [2486] = new(Need.Jungle, 1, 3),
			[2480] = new(Need.Ocean, 0, 1), [2481] = new(Need.Ocean, 0, 1),
			[4393] = new(Need.Desert, 0, 3), [4394] = new(Need.Desert, 0, 3),
			[2461] = new(Need.Pure, 0, 1), [2453] = new(Need.Pure, 0, 0), [2473] = new(Need.Pure, 0, 0), [2476] = new(Need.Pure, 0, 0),
			[2458] = new(Need.Pure, 0, 1), [2459] = new(Need.Pure, 0, 1), [2455] = new(Need.Pure, 1, 2),
			[2479] = new(Need.Pure, 1, 1), [2456] = new(Need.Pure, 1, 1), [2474] = new(Need.Pure, 1, 1), [2487] = new(Need.Pure, 1, 1),
			[2478] = new(Need.Pure, 2, 3), [2450] = new(Need.Pure, 2, 3), [2464] = new(Need.Pure, 2, 3), [2469] = new(Need.Pure, 2, 3),
			[2462] = new(Need.Pure, 3, 3), [2482] = new(Need.Pure, 3, 3), [2472] = new(Need.Pure, 3, 3), [2460] = new(Need.Pure, 3, 3),
		};

		public static Rule? RuleFor(int fish) => Rules.TryGetValue(fish, out var r) ? r : null;

		static readonly string[] HeightName = { "天空", "地表", "地下", "洞穴", "地狱" };
		static readonly Dictionary<Need, string> NeedName = new()
		{
			[Need.Honey] = "蜂蜜", [Need.Corrupt] = "腐化", [Need.Crimson] = "猩红", [Need.Hallow] = "神圣", [Need.Mushroom] = "发光蘑菇",
			[Need.Snow] = "雪原", [Need.Jungle] = "丛林", [Need.Ocean] = "海洋", [Need.Desert] = "沙漠", [Need.Pure] = "普通地形(森林,不在腐化/猩红/神圣/雪/丛林/沙漠/海边)",
		};

		public static string Describe(Rule r)
		{
			string h = r.minH == r.maxH ? HeightName[r.minH] : HeightName[r.minH] + "~" + HeightName[r.maxH];
			return NeedName[r.need] + (r.need == Need.Ocean ? "(世界两边 380 格内、水 1000 格以上)" : "") + " " + h;
		}

		public static int Height(int y)
		{
			// 颠倒世界(remix)原版重排(Projectile.cs:19698):worldSurface~rockLayer 算 3(洞穴)、rockLayer~maxTilesY-300 算 2(地下,一半几率按 1 算)
			if (global::AiTerra.Terrain.RemixLayers.On)
			{
				if (y < Main.worldSurface * 0.5) return 0;
				if (y < Main.worldSurface) return 1;
				if (y < Main.rockLayer) return 3;
				return y < Main.maxTilesY - 300 ? 2 : 4;
			}
			if (y < Main.worldSurface * 0.5) return 0;
			if (y < Main.worldSurface) return 1;
			if (y < Main.rockLayer) return 2;
			return y < Main.maxTilesY - 300 ? 3 : 4;
		}

		public struct Zones
		{
			public bool Corrupt, Crimson, Hallow, Snow, Jungle, Desert, Mushroom, Dungeon;
			public override string ToString()
			{
				var parts = new List<string>();
				if (Corrupt) parts.Add("腐化"); if (Crimson) parts.Add("猩红"); if (Hallow) parts.Add("神圣"); if (Snow) parts.Add("雪");
				if (Jungle) parts.Add("丛林"); if (Desert) parts.Add("沙漠"); if (Mushroom) parts.Add("蘑菇"); if (Dungeon) parts.Add("地牢");
				return parts.Count == 0 ? "普通" : string.Join("+", parts);
			}
		}

		public static Zones Of(Player p) => new()
		{
			Corrupt = p.ZoneCorrupt, Crimson = p.ZoneCrimson, Hallow = p.ZoneHallow, Snow = p.ZoneSnow, Jungle = p.ZoneJungle,
			Desert = p.ZoneDesert, Mushroom = p.ZoneGlowshroom, Dungeon = p.ZoneDungeon,
		};

		// 照原版 SceneMetrics + Player.UpdateBiomes 数:人站在 (cx,cy) 时会是什么地形
		public static Zones At(int cx, int cy)
		{
			int w = Main.buffScanAreaWidth > 0 ? Main.buffScanAreaWidth : 169, h = Main.buffScanAreaHeight > 0 ? Main.buffScanAreaHeight : 124;
			int x0 = System.Math.Max(0, cx - w / 2), y0 = System.Math.Max(0, cy - h / 2);
			int x1 = System.Math.Min(Main.maxTilesX - 1, x0 + w), y1 = System.Math.Min(Main.maxTilesY - 1, y0 + h);
			long holy = 0, evil = 0, blood = 0, snow = 0, jungle = 0, sand = 0, shroom = 0, dungeon = 0;
			var S = TileID.Sets.HallowBiome; var C = TileID.Sets.CorruptBiome; var R = TileID.Sets.CrimsonBiome; var N = TileID.Sets.SnowBiome;
			var J = TileID.Sets.JungleBiome; var D = TileID.Sets.SandBiome; var M = TileID.Sets.MushroomBiome; var G = TileID.Sets.DungeonBiome;
			for (int x = x0; x < x1; x++)
				for (int y = y0; y < y1; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile) continue;
					int ty = t.TileType;
					if (ty >= S.Length) continue;
					holy += S[ty]; evil += C[ty]; blood += R[ty]; snow += N[ty]; jungle += J[ty]; sand += D[ty]; shroom += M[ty]; dungeon += G[ty];
				}
			long holy0 = holy;
			holy = System.Math.Max(0, holy - evil - blood);
			evil = System.Math.Max(0, evil - holy0);
			blood = System.Math.Max(0, blood - holy0);
			var z = new Zones
			{
				Corrupt = evil >= SceneMetrics.CorruptionTileThreshold,
				Crimson = blood >= SceneMetrics.CrimsonTileThreshold,
				Hallow = holy >= SceneMetrics.HallowTileThreshold,
				Snow = snow >= SceneMetrics.SnowTileThreshold,
				Jungle = jungle >= SceneMetrics.JungleTileThreshold && cy < Main.UnderworldLayer,
				Desert = sand >= SceneMetrics.DesertTileThreshold,
				Mushroom = shroom >= SceneMetrics.MushroomTileThreshold,
			};
			z.Dungeon = dungeon >= 250 && cy > Main.worldSurface && Predicates.InBounds(cx, cy) && Main.wallDungeon[Main.tile[cx, cy].WallType];
			return z;
		}

		// 这个地形 + 这片水在这里能不能出这条任务鱼。不能就返回原因
		public static string Fits(Rule r, Zones z, int x, int surfaceY, int size, bool honey)
		{
			int h = Height(surfaceY);
			if (h < r.minH || h > r.maxH) return $"高度是{HeightName[h]}";
			if (r.need == Need.Honey) return honey ? null : "不是蜂蜜";
			if (honey) return "是蜂蜜";
			bool dungeon = z.Dungeon;
			bool evil = !dungeon && (z.Corrupt || z.Crimson);
			bool ocean = h <= 1 && (x < 380 || x > Main.maxTilesX - 380) && size > 1000;
			switch (r.need)
			{
				case Need.Corrupt: return !dungeon && z.Corrupt && !z.Crimson ? null : $"地形是{z}";
				case Need.Crimson: return !dungeon && z.Crimson && !z.Corrupt ? null : $"地形是{z}";
				case Need.Hallow: return !dungeon && z.Hallow && !evil && !z.Desert ? null : $"地形是{z}";
				case Need.Mushroom: return !dungeon && z.Mushroom && !evil && !z.Hallow ? null : $"地形是{z}";
				case Need.Snow: return !dungeon && z.Snow && !z.Jungle && !evil && !z.Hallow ? null : $"地形是{z}";
				case Need.Jungle: return !dungeon && z.Jungle && !z.Snow && !evil && !z.Hallow ? null : $"地形是{z}";
				case Need.Ocean:
					if (!ocean) return size <= 1000 ? $"水只有 {size} 格" : "不在世界两边";
					return dungeon || !(evil || z.Hallow || z.Snow || z.Jungle) ? null : $"地形是{z}";
				case Need.Desert:
					if (ocean) return "算海洋";
					return z.Desert && (dungeon || !(evil || z.Hallow || z.Snow || z.Jungle)) ? null : $"地形是{z}";
				default:
					if (ocean) return "算海洋";
					return dungeon || !(evil || z.Hallow || z.Snow || z.Jungle || z.Desert) ? null : $"地形是{z}";
			}
		}

		static readonly MethodInfo PondState = typeof(Projectile).GetMethod("GetFishingPondState", BindingFlags.NonPublic | BindingFlags.Static);

		public static (bool lava, bool honey, int size) Pond(int x, int y)
		{
			var args = new object[] { x, y, false, false, 0, 0 };
			PondState.Invoke(null, args);
			return ((bool)args[2], (bool)args[3], (int)args[4]);
		}

		static bool Blocks(Tile t) => t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];

		static bool Surface(int x, int y, int liquid)
		{
			if (!Predicates.InBounds(x, y) || !Predicates.InBounds(x, y - 1)) return false;
			var w = Main.tile[x, y];
			if (w.LiquidAmount == 0 || w.LiquidType != liquid || Blocks(w)) return false;
			var a = Main.tile[x, y - 1];
			return a.LiquidAmount == 0 && !Blocks(a);
		}


		// 【附近要有能站着看到水面的岸】(11-15 全任务测试:(3416,521) 是被石头封在洞里的小水坑,人站在上面的洞里
		// 隔着 3 行石头看不到水面,僵尸鱼、兔兔鱼两次都"走到水边了但看不到水面")。照 Fishing.ShoreSpot 的规矩:
		// 水面附近一格干的、脚下实地或平台、身子两格宽三格高都空、和某格水面之间视线通
		static bool HasShore(int px, int py, int liquid)
		{
			var surf = new List<(int x, int y)>();
			for (int x = px - 16; x <= px + 16; x++)
				for (int y = py - 6; y <= py + 6; y++)
					if (Surface(x, y, liquid)) surf.Add((x, y));
			if (surf.Count == 0) return false;
			for (int x = px - 14; x <= px + 14; x++)
				for (int y = py - 10; y <= py + 3; y++)
				{
					if (!Predicates.InBounds(x, y + 1) || !Predicates.InBounds(x + 1, y - 2)) continue;
					var floor = Main.tile[x, y + 1];
					if (!floor.HasTile || !(Main.tileSolid[floor.TileType] || Main.tileSolidTop[floor.TileType])) continue;
					bool ok = true;
					for (int dx = 0; dx <= 1 && ok; dx++)
						for (int dy = 0; dy <= 2 && ok; dy++)
						{
							var t = Main.tile[x + dx, y - dy];
							if (Blocks(t) || t.LiquidAmount > 0) ok = false;
						}
					if (!ok) continue;
					var eye = new Microsoft.Xna.Framework.Vector2(x * 16f + 16f, (y - 1) * 16f + 8f);
					foreach (var s in surf)
					{
						int d = (s.x - x) * (s.x - x) + (s.y - y) * (s.y - y);
						if (d > 16 * 16) continue;
						if (Collision.CanHitLine(eye, 1, 1, new Microsoft.Xna.Framework.Vector2(s.x * 16f + 8f, (s.y - 1) * 16f + 8f), 1, 1)) return true;
					}
				}
			return false;
		}

		public readonly record struct Spot(int x, int y, int size, string desc);

		// 11-15 血腥战神:猩红那片离家远,400 处没轮到就报"全图没找到"。提到 2000,地形按 40×40 格子缓存(同一块只数一次)
		const int MaxEval = 2000;
		static Zones ZoneCached(Dictionary<(int, int), Zones> cache, int x, int y)
		{
			var k = (x / 40, y / 40);
			if (!cache.TryGetValue(k, out var z)) cache[k] = z = At(x, y);
			return z;
		}

		// 全图找能钓这条鱼的水,离 (fx,fy) 近的优先(竖直距离算两倍,挖下去慢)。exclude 里的点 30 格内不要
		public static List<Spot> Find(int fish, int fx, int fy, List<(int x, int y)> exclude, int want, out string why)
		{
			var list = new List<Spot>();
			why = "";
			if (RuleFor(fish) is not { } r) { why = "不认识这条任务鱼"; return list; }
			int liquid = r.need == Need.Honey ? LiquidID.Honey : LiquidID.Water;
			var seen = new HashSet<(int, int)>();
			var cand = new List<(int x, int y, long d)>();
			for (int col = 20; col < Main.maxTilesX - 20; col += 6)
				for (int row = 20; row < Main.maxTilesY - 20; row += 3)
				{
					var t = Main.tile[col, row];
					if (t.LiquidAmount == 0 || t.LiquidType != liquid) continue;
					int top = row;
					while (top > 1 && Main.tile[col, top - 1].LiquidAmount > 0 && Main.tile[col, top - 1].LiquidType == liquid) top--;
					if (!Surface(col, top, liquid) || !seen.Add((col / 12, top / 6))) continue;
					int h = Height(top);
					if (h < r.minH || h > r.maxH) continue;
					// 离分界线太近的不要(浮标落点上下差一两格就换了档)
					if (h >= 1 && top - (h == 1 ? Main.worldSurface * 0.5 : h == 2 ? Main.worldSurface : Main.rockLayer) < 3) continue;
					if (h <= 2 && (h == 0 ? Main.worldSurface * 0.5 : h == 1 ? Main.worldSurface : Main.rockLayer) - top < 3) continue;
					if (exclude != null && exclude.Any(e => System.Math.Abs(e.x - col) < 30 && System.Math.Abs(e.y - top) < 30)) continue;
					long dx = col - fx, dy = top - fy;
					cand.Add((col, top, dx * dx + 4 * dy * dy));
				}
			// 【先看自己建的渔场】(11-15 主播:"每个晶塔附近有个渔场,这样就串联起来了")。渔场是蓝图(Blueprints.Farm,服务器也有),
			// 水面在平台那一行(b.Y),人站平台上钓,没有"走不到水边/看不到水面"的问题。地形、高度对得上的按距离打四折排最前面
			var zcache = new Dictionary<(int, int), Zones>();
			var farms = new List<(int x, int y, long d)>();
			foreach (var b in Blueprints.Of(Blueprints.Farm))
			{
				if (!b.Finished) continue;
				int wx = b.X + 9;
				int wy = -1;
				for (int y = b.Y - 1; y <= b.Y + 3 && wy < 0; y++) if (Predicates.InBounds(wx, y) && Main.tile[wx, y].LiquidAmount > 0 && Main.tile[wx, y].LiquidType == liquid) wy = y;
				if (wy < 0) continue;
				if (exclude != null && exclude.Any(e => System.Math.Abs(e.x - wx) < 30 && System.Math.Abs(e.y - wy) < 30)) continue;
				long dx = wx - fx, dy = wy - fy;
				farms.Add((wx, wy, (dx * dx + 4 * dy * dy) / 16));
			}
			foreach (var c in farms.OrderBy(c => c.d))
			{
				if (list.Count >= want) break;
				var (lava, honey, size) = Pond(c.x, c.y);
				if (lava || size < 75 || honey != (r.need == Need.Honey)) continue;
				var z = ZoneCached(zcache, c.x, c.y - 2);
				if (Fits(r, z, c.x, c.y, size, honey) != null) continue;
				list.Add(new Spot(c.x, c.y, size, $"渔场 {z} {HeightName[Height(c.y)]}"));
			}
			int evals = 0, small = 0;
			var fails = new Dictionary<string, int>();
			foreach (var c in cand.OrderBy(c => c.d))
			{
				if (list.Count >= want || evals >= MaxEval) break;
				var (lava, honey, size) = Pond(c.x, c.y);
				if (lava || size < 75 || honey != (r.need == Need.Honey)) { small++; continue; }
				evals++;
				var z = ZoneCached(zcache, c.x, c.y - 2);
				string no = Fits(r, z, c.x, c.y, size, honey);
				if (no != null) { fails[no] = fails.GetValueOrDefault(no) + 1; continue; }
				if (list.Any(s => System.Math.Abs(s.x - c.x) < 30 && System.Math.Abs(s.y - c.y) < 30)) continue;
				if (!HasShore(c.x, c.y, liquid)) { fails["没有能站着看到水面的岸"] = fails.GetValueOrDefault("没有能站着看到水面的岸") + 1; continue; }
				list.Add(new Spot(c.x, c.y, size, $"{z} {HeightName[Height(c.y)]} {(honey ? "蜂蜜" : "水")} {size} 格"));
			}
			if (list.Count == 0)
				why = $"全图没找到能钓的水({Describe(r)}):看了 {cand.Count} 处水面,{small} 处太小/有岩浆,"
					+ string.Join(",", fails.OrderByDescending(kv => kv.Value).Take(4).Select(kv => $"{kv.Key}x{kv.Value}"));
			return list;
		}

		// 等睡着的渔夫刷出来站哪(原版 NPC.SpawnNPC:没救过渔夫时,在世界两边 beachDistance 内的地表沙子上或海面上刷 376)。
		// 刷怪点离人 60~85 格,所以站在海岸线往陆地走一点的沙滩上,两边都有沙/海。离 (fx,fy) 近的那一边优先
		public static Spot? Beach(int fx, int fy)
		{
			int bd = WorldGen.beachDistance;
			var sides = fx < Main.maxTilesX / 2 ? new[] { -1, 1 } : new[] { 1, -1 };
			foreach (int side in sides)
			{
				int start = side < 0 ? 40 : Main.maxTilesX - 40;
				int shore = -1;
				for (int i = 0; i < bd - 40; i++)
				{
					int x = start - side * i;   // 左边从世界边往里(x 增大),右边往里(x 减小)
					int y = SurfaceRow(x);
					if (y < 0) continue;
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0) continue;
					if (t.HasTile && Main.tileSand[t.TileType]) { shore = x; break; }
				}
				if (shore < 0) continue;
				for (int k = 8; k < 40; k++)
				{
					int x = shore - side * k;
					int y = SurfaceRow(x);
					if (y < 2) continue;
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0 || !t.HasTile || !Main.tileSolid[t.TileType]) continue;
					if (Main.tile[x, y - 1].LiquidAmount > 0 || Main.tile[x, y - 2].LiquidAmount > 0) continue;
					return new Spot(x, y - 1, 0, (side < 0 ? "左" : "右") + $"边海滩(海岸线 x={shore})");
				}
			}
			return null;
		}

		// 联机远路(11-15):客户端没同步过的地方走廊当成墙(goal_cell_blocked),一趟 2900 列的路直接 snapshot_limit。
		// 服务器有整张图,沿地表每 LegCols 列给一个能站的点,客户端一段一段走(每段都在同步范围附近)。最后一个点是目标
		public const int LegCols = 150;
		public static List<(int x, int y)> Route(int fx, int fy, int tx, int ty)
		{
			var pts = new List<(int x, int y)>();
			int dir = System.Math.Sign(tx - fx);
			if (dir != 0)
				for (int x = fx + dir * LegCols; dir * (tx - x) > 60; x += dir * LegCols)
					if (StandOnSurface(x) is { } s) pts.Add(s);
			pts.Add((tx, ty));
			return pts;
		}

		// x 附近(左右 20 列内)地表一格干的、能站的(脚下实心,头上三格空、没水)。
		// 【挑最高的那块】(11-15 实测:离 x 最近的第一块落在腐化深坑底 (5672,405),寻路下了坑爬不上来)。
		// 坑、峡谷只有几格宽,20 列里最高的那块一定是坑边的地面;同样高的离 x 近的优先
		static (int x, int y)? StandOnSurface(int x0)
		{
			(int x, int y)? best = null;
			for (int k = 0; k <= 20; k++)
				foreach (int x in new[] { x0 + k, x0 - k })
					if (StandAt(x) is { } s && (best == null || s.y < best.Value.y)) best = s;
			return best;
		}

		static (int x, int y)? StandAt(int x)
		{
			int y = SurfaceRow(x);
			if (y < 4) return null;
			var t = Main.tile[x, y];
			if (t.LiquidAmount > 0 || !t.HasTile || !Main.tileSolid[t.TileType]) return null;
			for (int dy = 1; dy <= 3; dy++) { var a = Main.tile[x, y - dy]; if (a.LiquidAmount > 0 || a.HasTile && Main.tileSolid[a.TileType]) return null; }
			return (x, y - 1);
		}

		// 从天上往下第一格实心或有液体的(地表)
		static int SurfaceRow(int x)
		{
			if (x < 1 || x >= Main.maxTilesX - 1) return -1;
			// 【跳过空岛】(11-15 实测:从 y=40 往下第一格实心落在空岛上 (4249,69)/(4702,124),寻路为了上去一段搭 19~47 块)。
			// 找到实心后看下面:底下有一段 ≥10 格的悬空(不实心、没液体)就是空岛/浮块,从悬空下面接着找
			for (int y = 40; y < Main.worldSurface + 20 && y < Main.maxTilesY - 1; y++)
			{
				var t = Main.tile[x, y];
				if (!(t.LiquidAmount > 0 || t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])) continue;
				int air = 0, y2 = y + 1;
				for (; y2 < y + 60 && y2 < Main.maxTilesY - 1; y2++)
				{
					var b = Main.tile[x, y2];
					bool open = b.LiquidAmount == 0 && !(b.HasTile && Main.tileSolid[b.TileType]);
					if (open) { if (++air >= 10) break; }
					else air = 0;
				}
				if (air >= 10) { y = y2; continue; }
				// 天空层(地表线一半以上)里的实心只会是空岛,原版的山长不到那么高(11-15 实测 (5602,153) 是空岛)
				if (y < Main.worldSurface * 0.5) continue;
				return y;
			}
			return -1;
		}

		public static string SpotsJson(List<Spot> spots)
		{
			var sb = new StringBuilder("[");
			for (int i = 0; i < spots.Count; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append("{\"x\":").Append(spots[i].x).Append(",\"y\":").Append(spots[i].y).Append(",\"size\":").Append(spots[i].size)
				  .Append(",\"desc\":\"").Append(HttpServerSystem.JsonEscPublic(spots[i].desc)).Append("\"}");
			}
			return sb.Append(']').ToString();
		}
	}
}
