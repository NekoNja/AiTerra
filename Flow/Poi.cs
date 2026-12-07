using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AiTerra
{
	// 兴趣点跟着世界存,换一个世界就是另一份
	public class PoiSave : ModSystem
	{
		public override void SaveWorldData(TagCompound tag) => Poi.Save(tag);
		public override void LoadWorldData(TagCompound tag) => Poi.Load(tag);
		public override void ClearWorld() => Poi.Load(new TagCompound());
	}

	// (X,Y) 是人要站的格,直接能填给寻路
	public sealed record PoiPoint(string Name, string Kind, int X, int Y, string Note, bool Auto);

	// 找到的那一处。Routed=false 是这张场里走不到,只是直线最近
	public sealed record PoiFound(int X, int Y, int TileX, int TileY, int Dig, int Walk, int Compared, bool Routed);

	// 【兴趣点】录入的点存进世界。出生点、地牢、微光、蓝图这些现算,所以永远是准的;
	// 录一个同名的就盖掉自动的那个
	public static class Poi
	{
		// 只换不改:HTTP 线程读写,主线程存档
		static List<PoiPoint> _saved = new();

		// 全图找方块时,只拿直线最近的这么多处比真实路程。场的大小由它们框出来
		const int MaxCompared = 8;
		// 超过这个距离的不比:直线距离是最近那处两倍还多,路再顺也赢不了,却要把场撑大几倍
		const int CompareSlack = 150;
		const int FieldPad = 80;
		// 一百万格约 1.5 秒
		const int MaxFieldCells = 2000000;
		// 多格方块(祭坛 3x2)算一处
		const int ClusterCells = 4;
		const int SeedReach = 2;
		const int FollowSteps = 20000;

		// 微光湖离岸多远以内找落脚处
		const int ShoreCols = 16, ShoreRows = 8;

		public static readonly Dictionary<string, string> TileNames = new()
		{
			["祭坛"] = "DemonAltar", ["恶魔祭坛"] = "DemonAltar", ["猩红祭坛"] = "DemonAltar", ["altar"] = "DemonAltar",
			["暗影珠"] = "ShadowOrbs", ["猩红之心"] = "ShadowOrbs", ["orb"] = "ShadowOrbs",
			["生命水晶"] = "Heart", ["地狱熔炉"] = "Hellforge", ["蜂王幼虫"] = "Larva",
			["世纪之花"] = "PlanteraBulb", ["世纪之花球茎"] = "PlanteraBulb", ["神庙"] = "LihzahrdAltar", ["神庙祭坛"] = "LihzahrdAltar",
		};

		public static readonly Dictionary<string, string> BiomeNames = new()
		{
			["丛林"] = "jungle", ["雪原"] = "snow", ["雪地"] = "snow", ["沙漠"] = "desert",
			["腐化"] = "corruption", ["猩红"] = "crimson", ["神圣"] = "hallow",
			["jungle"] = "jungle", ["snow"] = "snow", ["desert"] = "desert",
			["corruption"] = "corruption", ["crimson"] = "crimson", ["hallow"] = "hallow",
		};

		// 同名就是改这个点。返回 true 表示盖掉了旧的
		public static bool Add(string name, string kind, int x, int y, string note)
		{
			bool replaced = _saved.Any(a => Same(a.Name, name));
			_saved = _saved.Where(a => !Same(a.Name, name)).Append(new PoiPoint(name, kind ?? "", x, y, note ?? "", false)).ToList();
			return replaced;
		}

		// 按名字找存下的点(不含内置的出生点、地牢这些),没有返回 null
		public static PoiPoint Find(string name) => _saved.FirstOrDefault(a => Same(a.Name, name));

		public static bool Remove(string name)
		{
			var left = _saved.Where(a => !Same(a.Name, name)).ToList();
			bool hit = left.Count != _saved.Count;
			_saved = left;
			return hit;
		}

		static bool Same(string a, string b) => string.Equals(a, b, System.StringComparison.OrdinalIgnoreCase);

		public static List<PoiPoint> All()
		{
			var saved = _saved;
			return Builtin().Where(a => !saved.Any(s => Same(s.Name, a.Name))).Concat(saved).ToList();
		}

		// 全名优先。没有全名就算包含这几个字的和这一类的,比如"渔场"就是离人最近的那座
		public static PoiPoint Resolve(string name, Player p, out int matched)
		{
			var all = All();
			var hits = all.Where(a => Same(a.Name, name)).ToList();
			if (hits.Count == 0)
				hits = all.Where(a => Same(a.Kind, name) || a.Name.Contains(name, System.StringComparison.OrdinalIgnoreCase)).ToList();
			matched = hits.Count;
			int col = (int)(p.position.X / 16f), row = Nav.Game.NavSnapshot.FeetRowOf(p);
			return hits.OrderBy(a => Dist(a.X, a.Y, col, row)).FirstOrDefault();
		}

		static int Dist(int x, int y, int col, int row) => System.Math.Abs(x - col) + System.Math.Abs(y - row);

		static IEnumerable<PoiPoint> Builtin()
		{
			yield return new PoiPoint("出生点", "spawn", Main.spawnTileX, Main.spawnTileY - 1, "", true);
			var p = Main.LocalPlayer;
			if (p != null && p.SpawnX >= 0) yield return new PoiPoint("床", "spawn", p.SpawnX, p.SpawnY - 1, "", true);
			if (Main.dungeonX > 0) yield return new PoiPoint("地牢", "dungeon", Main.dungeonX, Main.dungeonY - 1, "", true);
			if (Shimmer() is { } lake) yield return new PoiPoint("微光", "shimmer", lake.x, lake.y, "站在湖边,别下水", true);

			int farms = 0, houses = 0, rooms = 0;
			foreach (var b in Blueprints.Of(Blueprints.Farm))
				yield return new PoiPoint("渔场" + ++farms, "farm", b.StandX, b.StandY,
					b.Finished ? $"门外。钓鱼用 tb_fish 给 ({(b.Left + b.Right) / 2}, {b.Y})" : "没建完,tb_fish_farm 接着做", true);
			foreach (var b in Blueprints.Of(Blueprints.House).Concat(Blueprints.Of(Blueprints.Built)))
				yield return b.Kind == Blueprints.Built
					? new PoiPoint("房屋" + ++houses, "house", (b.Left + b.Right) / 2, b.Bottom + 1, "老流程盖的,门外", true)
					: new PoiPoint("房屋" + ++houses, "house", b.StandX, b.StandY, b.Finished ? "门外" : "没盖完,tb_build_house 接着做", true);
			foreach (var b in Blueprints.Of(Blueprints.Storage))
				yield return new PoiPoint("储物室" + ++rooms, "storage", b.X + b.Size / 2, b.Y, b.Finished ? "" : "没盖完,tb_storage_room 接着做", true);
			// 刷怪场/战斗平台:点是中层站位,中心坐标写在备注里
			foreach (var b in Arena.Sites())
				yield return Arena.Gem(b)
					? new PoiPoint(Arena.Name(b), "gemfarm", b.StandX, b.StandY,
						$"中心({b.X},{b.Y}) 地面行 {b.Bottom}。{(b.Finished ? "tb_gem_farm 看状态、种、收" : "没建完,tb_gem_farm build 接着建")}", true)
					: new PoiPoint(Arena.Name(b), Arena.IsArena(b) ? "arena" : "mobfarm", b.StandX, b.StandY,
						$"中心({b.X},{b.Y}) 中层站位。{(b.Finished ? "去这里刷怪/打 boss 用 /arena_go(开 40×30 回中心框)" : "没建完,/arena_build 接着建")}", true);
		}

		static (int x, int y)? _lake;
		static bool _lakeRead;

		// 世界生成完 GenVars 里的微光位置就没了,只能扫液体。一个世界扫一次
		static (int x, int y)? Shimmer()
		{
			// 11-28 G5:联机客户端刚进服时远处区块还没同步(MapSync),第一次扫不到就记成"没有"一直不再扫了;没扫到的最多每分钟重扫一次
			if (!_lakeRead || _lake == null && Main.GameUpdateCount - _lakeAt > 3600)
			{
				_lake = ScanShimmer();
				_lakeRead = true;
				_lakeAt = Main.GameUpdateCount;
			}
			return _lake;
		}
		static uint _lakeAt;

		static (int x, int y)? ScanShimmer()
		{
			for (int y = 0; y < Main.maxTilesY; y++)
				for (int x = 0; x < Main.maxTilesX; x++)
				{
					var t = Main.tile[x, y];
					if (t.LiquidAmount == 0 || t.LiquidType != LiquidID.Shimmer) continue;
					int right = x;
					while (right + 1 < Main.maxTilesX && Main.tile[right + 1, y].LiquidAmount > 0) right++;
					return Shore(x, right, y) ?? (x, y - 1);
				}
			return null;
		}

		// 湖面最上面一行两头往外找能站的干地
		static (int x, int y)? Shore(int left, int right, int surface)
		{
			for (int reach = 1; reach <= ShoreCols; reach++)
				foreach (int x in new[] { left - reach, right + reach })
					for (int y = surface - ShoreRows; y <= surface + ShoreRows; y++)
						if (CellKind.Of(x, y) == Cell.Stand && Predicates.InBounds(x, y) && Main.tile[x, y].LiquidAmount == 0)
							return (x, y);
			return null;
		}

		// 全图找这种方块,按真实路程取最快到的一处。挖几格走几格都算在里面,
		// 所以直线近但隔着厚岩层的会输给远一点但有现成洞的。没有这种方块返回 null
		public static PoiFound FindTile(int type, Player p)
		{
			int px = ActExecutor.OriginCx(p), py = ActExecutor.OriginCy(p);
			var cells = new List<(int x, int y)>();
			for (int x = 0; x < Main.maxTilesX; x++)
				for (int y = 0; y < Main.maxTilesY; y++)
				{
					var t = Main.tile[x, y];
					if (t.HasTile && t.TileType == type) cells.Add((x, y));
				}
			if (cells.Count == 0) return null;

			var near = new List<(int x, int y)>();
			foreach (var c in cells.OrderBy(c => Dist(c.x, c.y, px, py)))
			{
				if (near.Count > 0 && Dist(c.x, c.y, px, py) > Dist(near[0].x, near[0].y, px, py) * 2 + CompareSlack) break;
				if (near.Any(n => System.Math.Abs(n.x - c.x) <= ClusterCells && System.Math.Abs(n.y - c.y) <= ClusterCells)) continue;
				near.Add(c);
				if (near.Count == MaxCompared) break;
			}
			while (near.Count > 1 && Window(near, px, py).Cells > MaxFieldCells) near.RemoveAt(near.Count - 1);

			var w = Window(near, px, py);
			var clock = System.Diagnostics.Stopwatch.StartNew();
			var field = TravelField.Build(near.SelectMany(Seeds).Distinct(), w.Left, w.Right, w.Top, w.Bottom);
			DiagLog.Write($"[poi] 比了 {near.Count} 处,场 {w.Cells} 格,{clock.ElapsedMilliseconds}ms");
			if (!field.Reaches(px, py))
				return new PoiFound(near[0].x, near[0].y, near[0].x, near[0].y, 0, 0, near.Count, false);

			var end = field.Follow(px, py, FollowSteps, out int dig, out int walk);
			var tile = near.OrderBy(n => Dist(n.x, n.y, end.x, end.y)).First();
			return new PoiFound(end.x, end.y, tile.x, tile.y, dig, walk, near.Count, true);
		}

		static (int Left, int Right, int Top, int Bottom, long Cells) Window(List<(int x, int y)> near, int px, int py)
		{
			int left = System.Math.Max(0, System.Math.Min(near.Min(n => n.x), px) - FieldPad);
			int right = System.Math.Min(Main.maxTilesX - 1, System.Math.Max(near.Max(n => n.x), px) + FieldPad);
			int top = System.Math.Max(0, System.Math.Min(near.Min(n => n.y), py) - FieldPad);
			int bottom = System.Math.Min(Main.maxTilesY - 1, System.Math.Max(near.Max(n => n.y), py) + FieldPad);
			return (left, right, top, bottom, (long)(right - left + 1) * (bottom - top + 1));
		}

		// 能站的格优先。埋在石头里的矿四周没有空地,就以它自己为终点,场会按挖过去算
		static IEnumerable<(int x, int y)> Seeds((int x, int y) c)
		{
			var open = new List<(int x, int y)>();
			for (int dx = -SeedReach; dx <= SeedReach; dx++)
				for (int dy = -SeedReach; dy <= SeedReach; dy++)
					if (Predicates.InBounds(c.x + dx, c.y + dy) && !Predicates.IsSolid(c.x + dx, c.y + dy)) open.Add((c.x + dx, c.y + dy));
			var stand = open.Where(s => CellKind.Of(s.x, s.y) == Cell.Stand).ToList();
			return stand.Count > 0 ? stand : open.Count > 0 ? open : new List<(int x, int y)> { c };
		}

		public static string ListJson(string kind, Player p) =>
			"{\"points\":[" + string.Join(",", All().Where(a => string.IsNullOrEmpty(kind) || Same(a.Kind, kind)).Select(a => Json(a, p))) + "]}";

		public static string Json(PoiPoint a, Player p)
		{
			int col = (int)(p.position.X / 16f), row = Nav.Game.NavSnapshot.FeetRowOf(p);
			return new StringBuilder("{\"name\":\"").Append(HttpServerSystem.JsonEscPublic(a.Name))
				.Append("\",\"kind\":\"").Append(HttpServerSystem.JsonEscPublic(a.Kind))
				.Append("\",\"x\":").Append(a.X).Append(",\"y\":").Append(a.Y)
				.Append(",\"dist\":").Append(Dist(a.X, a.Y, col, row))
				.Append(",\"note\":\"").Append(HttpServerSystem.JsonEscPublic(a.Note))
				.Append("\",\"auto\":").Append(a.Auto ? "true" : "false").Append('}').ToString();
		}

		// 联机同步用(Infra/WorldSync.cs):录入的点变了没有
		public static string Sig() => string.Join(";", _saved.Select(a => $"{a.Name},{a.Kind},{a.X},{a.Y},{a.Note}"));

		public static void Save(TagCompound tag)
		{
			tag["poi"] = _saved.Select(a => new TagCompound
			{
				["name"] = a.Name, ["kind"] = a.Kind, ["x"] = a.X, ["y"] = a.Y, ["note"] = a.Note
			}).ToList();
		}

		public static void Load(TagCompound tag)
		{
			_saved = tag.GetList<TagCompound>("poi")
				.Select(t => new PoiPoint(t.GetString("name"), t.GetString("kind"), t.GetInt("x"), t.GetInt("y"), t.GetString("note"), false))
				.ToList();
			_lakeRead = false;
			Hellevator.RefreshZone();   // 竖井保护跟着存档里的井口走
		}
	}
}
