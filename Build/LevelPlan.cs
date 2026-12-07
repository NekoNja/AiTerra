using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ID;
using SiteKind = AiTerra.PathVisSystem.SiteKind;

namespace AiTerra
{
	// 平整地面的计划。/level_preview 算一次、画出来(PathVisSystem.SetSite)、把数报回去;
	// 以后真挖也照这一份 -- 画的和挖的必须是同一套判据(同 Predicates.VisualizeBox 的规矩)。
	//   每列地表  窗口 [cy-up, cy+down] 里从上往下第一个实心格(Predicates.IsWall,和 /terrain 的 '#' 同一把尺)
	//   看不见    窗口最上面那格就是实心 = 地表在窗口上面,标 Unknown,不进分位数(加大 up 再扫)
	//   无底      整列没有实心 = 深坑/悬崖,地表记成窗口底,算坑
	//   目标层    base = 已知地表 y 的 pct 分位(y 越大越低)。pct=100 就是"最低地面"那条旧规则:
	//             范围里一个坑就把全场拖到坑底。默认 70:最低的三成列当坑留着,不填
	//   base 以上的实心格要挖(Dig;这把镐挖不动的单列 Hard),树干单列 Tree(要斧子),base 以下的空格是坑(Pit)
	//   人造的不动  【默认关】(protect=false):平整是造家之前的步骤,场地上本来就不该有房子。
	//             打开时:一列里(窗口顶到 base)只要有一格人造方块(IsBuilt:木头/砖/玻璃/平台/门/桌椅床/箱子…),
	//             这一列连同左右 ProtectMargin 列整列不挖、不算坑、不砍树,也不进分位数。
	//             只排除方块本身不够:房子底下的土照挖,房子就悬空了(1029 那次右墙被挖掉、地板破洞)
	public static class LevelPlan
	{
		public const int ProtectMargin = 2;

		public sealed class Result
		{
			public int X0, X1, Cy, Up, Down, Pct, BaseY = -1, PickPower;
			public int Columns, KnownColumns, UnknownColumns, PitColumns, BottomlessColumns, MaxRise, ProtectedColumns;
			public int Trees;
			public readonly List<(int x, int y)> Dig = new(), Hard = new(), TreeCells = new(), Pit = new(), Unknown = new(), Keep = new();
			public readonly HashSet<int> Guarded = new();   // 保护列(含余量),Excavate 穿过它们时不许导航挖/搭
			public int Top => System.Math.Max(1, Cy - Up);
			public int Bottom => System.Math.Min(Main.maxTilesY - 2, Cy + Down);
			public string Why = "";
		}

		// 人造方块:地表世界生成不会自己长出来的【结构】。按类型认,不靠"谁放的"记录(重进世界记录就没了)。
		// 活木(LivingWood)是世界生成的树屋材料,不算;树干另有 IsATreeTrunk。
		// 【火把不算】。照明插在地上的火把一根就锁 5 列(2026-10-29 截图:保护 56/151 列,大半是火把)。
		// 火把不是实心格,本来就不在挖的清单里;脚下那格挖掉它掉成物品,捡回来就是
		static HashSet<int> _built;
		static HashSet<int> BuiltTypes()
		{
			if (_built != null) return _built;
			var s = new HashSet<int>
			{
				TileID.WoodBlock, TileID.Ebonwood, TileID.RichMahogany, TileID.Pearlwood, TileID.Shadewood,
				TileID.BorealWood, TileID.PalmWood, TileID.GrayBrick, TileID.RedBrick, TileID.Glass,
				TileID.ClosedDoor, TileID.OpenDoor, TileID.Tables, TileID.Tables2, TileID.Chairs, TileID.Beds,
				TileID.WorkBenches, TileID.Containers, TileID.Containers2, TileID.Anvils,
				TileID.Furnaces, TileID.Platforms,
			};
			foreach (int t in TileID.Sets.RoomNeeds.CountsAsChair) s.Add(t);
			foreach (int t in TileID.Sets.RoomNeeds.CountsAsTable) s.Add(t);
			foreach (int t in TileID.Sets.RoomNeeds.CountsAsDoor) s.Add(t);
			return _built = s;
		}

		public static bool IsBuilt(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile) return false;
			return BuiltTypes().Contains(t.TileType) || TileID.Sets.Platforms[t.TileType];
		}

		// baseOverride ≥ 0:目标层直接用它,不按分位数算。挖完复查要用开工时那一层,
		// 重新取分位的话地表变了、目标层跟着变,"还剩多少"就对不上了
		public static Result Compute(int x0, int x1, int cy, int up, int down, int pct, int pickPower, int baseOverride = -1, bool protect = false)
		{
			var r = new Result { X0 = System.Math.Min(x0, x1), X1 = System.Math.Max(x0, x1), Cy = cy, Up = up, Down = down,
				Pct = System.Math.Clamp(pct, 0, 100), PickPower = pickPower };
			r.X0 = System.Math.Max(r.X0, 1); r.X1 = System.Math.Min(r.X1, Main.maxTilesX - 2);
			int top = System.Math.Max(1, cy - up), bottom = System.Math.Min(Main.maxTilesY - 2, cy + down);
			r.Columns = r.X1 - r.X0 + 1;

			// 有人造方块的列(加左右余量)整列保护。base 还没定,先扫整个窗口
			var guarded = new HashSet<int>();
			if (protect)
			for (int x = r.X0 - ProtectMargin; x <= r.X1 + ProtectMargin; x++)
			{
				bool built = false;
				for (int y = top; y <= bottom; y++)
					if (IsBuilt(x, y))
					{
						built = true;
						if (x >= r.X0 && x <= r.X1) r.Keep.Add((x, y));
					}
				if (built)
					for (int m = -ProtectMargin; m <= ProtectMargin; m++) guarded.Add(x + m);
			}
			r.Guarded.UnionWith(guarded);

			// 每列地表;-1 = 看不见(在窗口上面)
			var surface = new Dictionary<int, int>();
			var known = new List<int>();
			for (int x = r.X0; x <= r.X1; x++)
			{
				if (guarded.Contains(x)) { r.ProtectedColumns++; continue; }
				if (Predicates.IsWall(x, top)) { r.UnknownColumns++; r.Unknown.Add((x, top)); surface[x] = -1; continue; }
				int s = bottom;
				bool found = false;
				for (int y = top; y <= bottom; y++)
					if (Predicates.IsWall(x, y)) { s = y; found = true; break; }
				if (!found) r.BottomlessColumns++;
				surface[x] = s;
				known.Add(s);
			}
			r.KnownColumns = known.Count;
			if (known.Count == 0) { r.Why = "范围里没有一列看得见地表(全在窗口上面?加大 up)"; return r; }

			known.Sort();
			r.BaseY = baseOverride >= 0 ? baseOverride : known[(int)System.Math.Round(r.Pct / 100.0 * (known.Count - 1))];
			r.MaxRise = r.BaseY - known[0];

			for (int x = r.X0; x <= r.X1; x++)
			{
				if (!surface.TryGetValue(x, out int s)) continue;   // 保护列
				// 树干:窗口顶到地表之间(看不见的列地表在窗口上面,也照扫到 base),每棵树按最底那节数一次
				int treeEnd = s < 0 ? r.BaseY - 1 : s - 1;
				for (int y = top; y <= treeEnd; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || !Predicates.IsTreeTrunk(t.TileType)) continue;
					r.TreeCells.Add((x, y));
					// 一棵树只数主干根部那一格:脚下是地(不是树格)、头顶还是树格。
					// 枝(脚下空气)和根(头顶没树格)都是主干旁边的树格,按"脚下不是树格"数会把每根枝都当成一棵树
					var below = Main.tile[x, y + 1];
					var above = Main.tile[x, y - 1];
					if ((!below.HasTile || !Predicates.IsTreeTrunk(below.TileType)) && Predicates.IsGround(x, y + 1)
						&& above.HasTile && Predicates.IsTreeTrunk(above.TileType)) r.Trees++;
				}
				if (s < 0) continue;
				if (s < r.BaseY)
				{
					for (int y = s; y < r.BaseY; y++)
						if (Predicates.IsWall(x, y))
							(DigTable.MineableWith(x, y, pickPower) ? r.Dig : r.Hard).Add((x, y));
				}
				else if (s > r.BaseY)
				{
					r.PitColumns++;
					for (int y = r.BaseY; y < s; y++)
						if (!Predicates.IsWall(x, y)) r.Pit.Add((x, y));
				}
			}
			return r;
		}

		public static string Label(Result r)
			=> r.BaseY < 0 ? "平整: " + r.Why
			 : $"平整 x{r.X0}..{r.X1} 目标层y={r.BaseY}(p{r.Pct}) 挖{r.Dig.Count} 树{r.Trees} 坑{r.PitColumns}列"
			   + (r.Hard.Count > 0 ? $" 挖不动{r.Hard.Count}" : "") + (r.UnknownColumns > 0 ? $" 看不见{r.UnknownColumns}列" : "")
			   + (r.ProtectedColumns > 0 ? $" 保护{r.ProtectedColumns}列" : "");

		public static void Draw(Result r, int ttlFrames)
		{
			if (r.BaseY < 0) { PathVisSystem.ClearSite(); return; }
			var cells = new List<(int, int, SiteKind)>(r.Dig.Count + r.Hard.Count + r.TreeCells.Count + r.Pit.Count + r.Unknown.Count);
			foreach (var (x, y) in r.Pit) cells.Add((x, y, SiteKind.Pit));
			foreach (var (x, y) in r.Dig) cells.Add((x, y, SiteKind.Dig));
			foreach (var (x, y) in r.Hard) cells.Add((x, y, SiteKind.Hard));
			foreach (var (x, y) in r.TreeCells) cells.Add((x, y, SiteKind.Tree));
			foreach (var (x, y) in r.Unknown) cells.Add((x, y, SiteKind.Unknown));
			foreach (var (x, y) in r.Keep) cells.Add((x, y, SiteKind.Keep));
			PathVisSystem.SetSite(cells, r.BaseY, r.X0, r.X1, Label(r), ttlFrames);
		}

		// withCells=true 时把要挖的格和树干格也列出来(clear_spawn 真挖照这份,不再自己另算)
		public static string Json(Result r, bool withCells)
		{
			var sb = new StringBuilder();
			sb.Append("{\"ok\":").Append(r.BaseY >= 0 ? "true" : "false")
			  .Append(",\"x0\":").Append(r.X0).Append(",\"x1\":").Append(r.X1)
			  .Append(",\"cy\":").Append(r.Cy).Append(",\"up\":").Append(r.Up).Append(",\"down\":").Append(r.Down)
			  .Append(",\"pct\":").Append(r.Pct).Append(",\"base_y\":").Append(r.BaseY)
			  .Append(",\"pick_power\":").Append(r.PickPower)
			  .Append(",\"columns\":").Append(r.Columns).Append(",\"known_columns\":").Append(r.KnownColumns)
			  .Append(",\"unknown_columns\":").Append(r.UnknownColumns).Append(",\"pit_columns\":").Append(r.PitColumns)
			  .Append(",\"bottomless_columns\":").Append(r.BottomlessColumns).Append(",\"max_rise\":").Append(r.MaxRise)
			  .Append(",\"dig\":").Append(r.Dig.Count).Append(",\"hard\":").Append(r.Hard.Count)
			  .Append(",\"trees\":").Append(r.Trees).Append(",\"tree_cells\":").Append(r.TreeCells.Count)
			  .Append(",\"pit_cells\":").Append(r.Pit.Count)
			  .Append(",\"protected_columns\":").Append(r.ProtectedColumns).Append(",\"built_cells\":").Append(r.Keep.Count);
			if (r.Why.Length > 0) sb.Append(",\"why\":\"").Append(r.Why.Replace("\"", "'")).Append('"');
			if (withCells)
			{
				Cells(sb, "dig_cells", r.Dig);
				Cells(sb, "hard_cells", r.Hard);
				Cells(sb, "tree_cells_list", r.TreeCells);
			}
			sb.Append('}');
			return sb.ToString();
		}

		static void Cells(StringBuilder sb, string key, List<(int x, int y)> list)
		{
			sb.Append(",\"").Append(key).Append("\":[");
			for (int i = 0; i < list.Count; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append('[').Append(list[i].x).Append(',').Append(list[i].y).Append(']');
			}
			sb.Append(']');
		}
	}
}
