using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 房屋蓝图。形状和 HouseBuilder 一样:每间 5 格宽,加最右边一根柱子,实心地板,平台立柱和屋顶,平台能穿过去就当门。
	//
	//   (x,y) 是地板最左格,地板行和地面齐平。内部行 y-8..y-1,屋顶行 y-9
	//   每间一张椅子、一张桌子(最后一间是工作台)、一个火把,背景墙铺满
	//
	// 不爬柱子,人站在房子外面开长手臂隔空盖,一个站位够到所有格。蓝图、打断、替换都和渔场共用(Blueprints.cs):
	// 不记进度,打完从头核对,地基下面是沙子也换掉。
	// HouseBuilder 留给全流程和肉山桥,那两处房子悬在半空,要靠爬。/build_house 传 legacy 也走它
	public static class HousePlan
	{
		enum Ph { Idle, Clear, Floor, Frame, Bench, Stock, Walls, Furnish, Torches, Done }

		public const int MaxRooms = 4;
		const int RoomW = HouseBuilder.RoomWidth;
		const int InnerH = 8;
		// 人和最近的墙隔这么多列
		const int StandGap = 3;
		// 火把离地板多高
		const int TorchRows = 4;
		const int BenchWood = 10, ChairWood = 4, TableWood = 8, WallsPerWood = 4;
		const int MaxWalks = 6;
		// 原版离工作台这么近才算在旁边
		const int BenchCols = 3, BenchRows = 2;

		static Ph _ph = Ph.Idle;
		// 这一趟走到过的最远一步。打怪核对(Recheck)会退回 Clear 再一步步 Advance 回来,
		// 以前每次 Advance 都清重试计数,地板补不上时永远不报失败、一直空转(11-08 直播 (2604,306) 转了 36 秒)。
		// 只有往前走到新的一步才清
		static Ph _maxPh = Ph.Idle;
		static Blueprint _plan;
		static int _x, _y, _rooms, _walks, _wallsLeft;
		static (int x, int y) _stand;
		// 这次请求的地板角 x(靠人这一头;没给 x 时是脚边 +3)。SiteProblem 的"往哪挪"按它报(11-18)
		static int _nearX;
		static bool _returning, _walking;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;
		public static bool Used => Outcome != "idle";

		static int Cols => RoomW * _rooms + 1;
		static int RightCol => _x + Cols - 1;
		static int RoofRow => _y - InnerH - 1;
		static int RoomCol(int room) => _x + RoomW * room;
		static int BenchRoom => _rooms - 1;

		// 不给坐标时有没做完的蓝图就接着做,没有才在脚边新开一个。给的坐标是靠人这一头的地板角
		public static bool Start(int? x, int? y, int rooms, int dir, int seconds, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			Stop();

			var plan = Blueprints.Find(Blueprints.House, x, y);
			bool resume = plan != null;
			if (!resume)
			{
				int n = System.Math.Clamp(rooms, 1, MaxRooms), d = dir >= 0 ? 1 : -1;
				int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
				int near = x ?? cx + d * StandGap, row = y ?? cy + 1;
				int left = d > 0 ? near : near - (RoomW * n + 1) + 1;
				_nearX = near;   // 11-18:选址失败时回包里"地板角 x 改成多少"按这个换算
				plan = new Blueprint
				{
					Kind = Blueprints.House, X = left, Y = row, Size = n,
					StandX = x.HasValue ? near - d * StandGap : cx, StandY = y.HasValue ? row - 1 : cy,
					Left = left, Right = left + RoomW * n, Top = row - InnerH - 1, Bottom = row
				};
			}

			_x = plan.X; _y = plan.Y; _rooms = plan.Size;
			_stand = (plan.StandX, plan.StandY);
			if (!Predicates.InBounds(_x - 2, RoofRow - 2) || !Predicates.InBounds(RightCol + 2, _y + 2)) { why = "out_of_world"; return false; }

			why = (resume ? null : SiteProblem()) ?? Missing(p);
			if (why.Length > 0) return false;

			if (!resume) Blueprints.Add(plan);
			plan.Finished = false;
			_plan = plan;
			_walks = 0;
			_returning = _walking = false;
			_wallsLeft = int.MaxValue;
			SiteWork.Begin(seconds);
			Concessions.LongArmBegin();
			Outcome = "running";
			Reason = "";
			_ph = Ph.Clear;
			_maxPh = Ph.Clear;
			DiagLog.Write($"[plan-house] {(resume ? "接着盖" : "开工")} ({_x},{_y}) {_rooms}间 站在{_stand}");
			GoBack(p);
			return true;
		}

		static void GoBack(Player p)
		{
			_returning = SiteWork.Away(p, _stand.x, _stand.y);
			if (_returning) RecedingNav.Start(_stand.x, _stand.y, RecedingNav.Mode.Stand);
		}

		public static void Stop(string why = "外部叫停")
		{
			if (IsRunning) Finish("stopped", why);
		}

		public static void Forget()
		{
			Stop();
			Blueprints.Forget(Blueprints.House);
		}

		static void DropTools()
		{
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			if (PlaceAction.IsRunning) PlaceAction.Stop();
			if (PlaceWalls.IsRunning) PlaceWalls.Stop();
			if (RecedingNav.Active) RecedingNav.Stop();
		}

		static void Finish(string outcome, string reason)
		{
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			if (PlaceAction.IsRunning) PlaceAction.Stop();
			if (PlaceWalls.IsRunning) PlaceWalls.Stop();
			Concessions.LongArmEnd();
			if (_plan != null && outcome == "done") _plan.Finished = true;
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			DiagLog.Write($"[plan-house] 结束 {outcome} {reason}");
		}

		// 人站在房子外面,一个站位够到所有格。箱子不拆,让调用方换地方
		static string SiteProblem()
		{
			if (_stand.x >= _x - 1 && _stand.x <= RightCol + 1 && _stand.y >= RoofRow && _stand.y <= _y) return "stand_outside_site";
			int far = System.Math.Max(System.Math.Abs(_stand.x - _x), System.Math.Abs(_stand.x - RightCol));
			if (far > SiteWork.ArmCells) return "too_far_from_site";
			if (Blueprints.ShaftClash(_x, RoofRow, RightCol, _y) is { Length: > 0 } shaft) return shaft;
			// 11-18 联机第四天(鱼报"试了 4 个点都 overlaps_blueprint"):回包带上压着哪个蓝图、范围,和地板角 x 改成多少能避开。
			// 核对过判定本身:就是房子矩形(地板角..右柱 × 屋顶行..地板行)和蓝图矩形相交,没外扩,删掉的蓝图不在表里;鱼那几次
			// x=3100(战斗平台1 2852..3151,419..478 盖到 478 行)是真压着;无坐标(人在 3229 家里)、x=3180(家)多半压着家里的房子/储物室;
			// x=3300 压的是哪个从日志看不出来(没打),这次起回包里会写
			string ov = Blueprints.OverlapWhy(_x, RoofRow, RightCol, _y, _nearX, "地板角 x");
			if (ov.Length > 0) return ov;
			// 地板那一行至少要有一格本来就是实心的,或者贴着实心块,不然方块一格都放不上(原版不让悬空放)。
			// 11-08 直播三次:站在土柱顶上开房(地板整排悬空)、沙滩高低不平(地板比沙面高两格)、天桥平台旁边,
			// 都是 10 次 rejected_no_anchor_hint 后报"补不上"。开工前就说清楚,让调用方换地方或给 x,y
			// 11-18:鱼给 (3400,479) 报了 floor_floating 说"那里其实是平地"。判定核对过:草/草地(实心)、半砖、斜坡都算实心(IsSolid 只看 tileSolid),
			// 花草(不实心)在地面上面一行、地板行要是指到花草那行,下面那行的草地也算"贴着";平台不算(补地板的 Replace 只贴实心块,平台上贴不住)。
			// 那一带往东是直通车井口(3368,488),同一天寻路航点 (3323,486)(3366,488) 说明地面在 486~489 行 —— 多半是平地、但比给的 479 低好几行
			// (没进存档核实)。回包里把每列的地面在第几行打出来,让调用方自己改 y
			if (!FloorCells().Any(c => SiteWork.Sound(c.x, c.y) || FloorAnchor(c.x, c.y)))
				return $"floor_floating:地板行 {_y}({_x}..{RightCol})整排悬空、旁边没有能贴的实心块。{GroundHint()}站到平地上再盖,或者给 x,y 指到地面那一行";
			for (int x = _x; x <= RightCol; x++)
				for (int y = RoofRow; y <= _y; y++)
				{
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0 && t.LiquidType != LiquidID.Water) return $"liquid_in_site_{x}_{y}";
					if (t.HasTile && Main.tileContainer[t.TileType]) return $"chest_in_site_{x}_{y}";
				}
			return null;
		}

		// 还缺什么一次报全。平台和工作台手搓就行,先搓;椅子桌子墙盖到工作台放好再合,这里只看木材够不够
		static string Missing(Player p)
		{
			var lack = new List<string>();
			if (ClearWay.PickSlot(p) < 0) lack.Add("镐");
			if (SiteWork.TreeIn(_x, RoofRow, RightCol, _y) != null && SiteWork.AxeSlot(p) < 0) lack.Add("斧子");

			int platforms = FrameCells().Count(c => !Predicates.IsPlatform(c.x, c.y)) - SiteWork.Count(p, SiteWork.IsPlatformItem);
			if (platforms > 0) CraftCoordinator.CraftFromWood(SiteWork.IsPlatformItem, platforms);
			platforms = FrameCells().Count(c => !Predicates.IsPlatform(c.x, c.y));
			if (SiteWork.Count(p, SiteWork.IsPlatformItem) < platforms) lack.Add($"平台x{platforms}");

			int floor = FloorCells().Count(c => !SiteWork.Sound(c.x, c.y));
			if (SiteWork.Count(p, SiteWork.IsBlock) < floor) lack.Add($"方块x{floor}");

			int torches = Enumerable.Range(0, _rooms).Count(k => !RoomHas(k, TileID.Torches));
			if (SiteWork.Count(p, IsTorch) < torches) lack.Add($"火把x{torches}");

			int wood = (HasBench() || SiteWork.Slot(p, IsBench) >= 0 ? 0 : BenchWood)
				+ ChairsShort(p) * ChairWood + TablesShort(p) * TableWood + (WallsShort(p) + WallsPerWood - 1) / WallsPerWood;
			// 哪种木头都行,乌木、红木、针叶木合出来的家具原版一样认
			if (SiteWork.Count(p, it => CraftCoordinator.IsWood(it.type)) < wood) lack.Add($"木材x{wood}");

			if (ThrowItems.FreeSlots() < SiteWork.MinFreeSlots) lack.Add($"背包空格x{SiteWork.MinFreeSlots}(先 tb_stash)");
			return lack.Count == 0 ? "" : "缺 " + string.Join("、", lack);
		}

		static bool FloorAnchor(int x, int y) => Predicates.IsWall(x - 1, y) || Predicates.IsWall(x + 1, y) || Predicates.IsWall(x, y + 1) || Predicates.IsWall(x, y - 1);

		// floor_floating 回包里的提示(11-18):地板那几列往下(最多 30 行)第一块实心在第几行,按行归并,
		// 比如 "这几列的地面:3400..3407 在行 486、3408..3410 在行 487;y 给 486 试试(最多那一行)。"。往下 30 行都没地的列也报出来
		static string GroundHint()
		{
			var runs = new List<(int x0, int x1, int row)>();
			var count = new Dictionary<int, int>();
			for (int x = _x; x <= RightCol; x++)
			{
				int g = -1;
				for (int y = _y; y <= _y + 30 && g < 0; y++)
					if (Predicates.InBounds(x, y) && Predicates.IsWall(x, y)) g = y;
				int li = runs.Count - 1;
				if (li >= 0 && runs[li].row == g && runs[li].x1 == x - 1) runs[li] = (runs[li].x0, x, g);
				else runs.Add((x, x, g));
				if (g >= 0) count[g] = count.TryGetValue(g, out int c) ? c + 1 : 1;
			}
			string parts = string.Join("、", runs.Select(r => (r.x0 == r.x1 ? $"{r.x0}" : $"{r.x0}..{r.x1}") + (r.row < 0 ? " 往下 30 行没地" : $" 在行 {r.row}")));
			if (count.Count == 0) return $"这几列往下 30 行都没有实心地面({parts})。";
			int best = count.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
			return $"这几列的地面:{parts};地板行要和地面齐平,y 给 {best} 试试(最多那一行)。";
		}

		static bool IsBench(Item it) => it.createTile == TileID.WorkBenches;
		static bool IsChair(Item it) => it.createTile == TileID.Chairs;
		static bool IsTable(Item it) => it.createTile == TileID.Tables;
		static bool IsTorch(Item it) => it.createTile >= 0 && TileID.Sets.Torch[it.createTile];
		static bool IsWallItem(Item it) => it.createWall > 0 && Main.wallHouse[it.createWall];

		static IEnumerable<(int x, int y)> FloorCells() => Enumerable.Range(_x, Cols).Select(c => (c, _y));

		// 柱子从下往上,屋顶从左往右:每一格都贴着上一格,放得下
		static IEnumerable<(int x, int y)> FrameCells()
		{
			for (int room = 0; room <= _rooms; room++)
				for (int y = _y - 1; y > RoofRow; y--)
					yield return (RoomCol(room), y);
			for (int x = _x; x <= RightCol; x++) yield return (x, RoofRow);
		}

		// 一间的内部,从下往上:墙要贴着地板或别的墙才放得下
		static IEnumerable<(int x, int y)> RoomCells(int room)
		{
			for (int y = _y - 1; y > RoofRow; y--)
				for (int x = RoomCol(room) + 1; x < RoomCol(room + 1); x++)
					yield return (x, y);
		}

		static IEnumerable<(int x, int y)> Interior() => Enumerable.Range(0, _rooms).SelectMany(RoomCells);

		static bool RoomHas(int room, int tile) => RoomCells(room).Any(c => Main.tile[c.x, c.y].HasTile && Main.tile[c.x, c.y].TileType == tile);

		static bool HasBench() => RoomHas(BenchRoom, TileID.WorkBenches);

		static int ChairsShort(Player p) => System.Math.Max(0, Enumerable.Range(0, _rooms).Count(k => !RoomHas(k, TileID.Chairs)) - SiteWork.Count(p, IsChair));

		// 最后一间用工作台当桌子
		static int TablesShort(Player p) => System.Math.Max(0, Enumerable.Range(0, BenchRoom).Count(k => !RoomHas(k, TileID.Tables)) - SiteWork.Count(p, IsTable));

		static int WallsShort(Player p) => System.Math.Max(0, Interior().Count(c => Main.tile[c.x, c.y].WallType == 0) - SiteWork.Count(p, IsWallItem));

		// 里面该有的东西,别的都清掉
		static bool Expected(int x, int y) => Main.tile[x, y].TileType is TileID.Chairs or TileID.Tables or TileID.WorkBenches or TileID.Torches;

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }

			switch (SiteWork.Tick(p, DropTools))
			{
				case SiteWork.Beat.TimeUp: Finish("stopped", "time_up"); return;
				case SiteWork.Beat.Hold: return;
				case SiteWork.Beat.Recheck:
					_ph = Ph.Clear;
					_walking = false;
					GoBack(p);
					return;
			}

			if (RecedingNav.Active || ItemUseCoordinator.IsActive || PlaceAction.IsRunning || PlaceWalls.IsRunning || SiteWork.Swinging(p)) return;
			if (_returning)
			{
				_returning = false;
				if (SiteWork.Away(p, _stand.x, _stand.y) && !SiteWork.InArm(p, _x, RoofRow, RightCol, _y)) { Finish("failed", $"回不到原位 {RecedingNav.LastStop}"); return; }
			}

			switch (_ph)
			{
				case Ph.Clear: Step(Clear(p), Ph.Floor); break;
				case Ph.Floor: Step(SiteWork.Replace(p, FloorCells()), Ph.Frame); break;
				case Ph.Frame: Step(SiteWork.Lay(p, FrameCells()), Ph.Bench); break;
				case Ph.Bench: Step(Bench(p), Ph.Stock); break;
				case Ph.Stock: Step(Stock(p), Ph.Walls); break;
				case Ph.Walls: Step(Walls(p), Ph.Furnish); break;
				case Ph.Furnish: Step(Furnish(p), Ph.Torches); break;
				case Ph.Torches: Step(Torches(p), Ph.Done); break;
			}
		}

		static void Step(string step, Ph next)
		{
			if (step == null) Advance(next);
			else if (step.Length > 0) Finish("failed", step);
		}

		static void Advance(Ph next)
		{
			DiagLog.Write($"[plan-house] → {next}");
			if (next > _maxPh) { SiteWork.ClearTries(); _maxPh = next; }
			if (next == Ph.Done) { Check(); return; }
			_ph = next;
		}

		static string Clear(Player p)
		{
			string chop = SiteWork.Chop(p, _x, RoofRow, RightCol, _y);
			if (chop != null) return chop;
			foreach (var c in Interior().OrderBy(c => c.y))
				if (Main.tile[c.x, c.y].HasTile && !Expected(c.x, c.y)) return SiteWork.Dig(p, c.x, c.y);
			return null;
		}

		static string Bench(Player p)
		{
			if (HasBench()) return null;
			int slot = SiteWork.Slot(p, IsBench);
			if (slot < 0)
			{
				CraftCoordinator.CraftFromWood(IsBench, 1);
				slot = SiteWork.Slot(p, IsBench);
			}
			if (slot < 0) return $"合不出工作台 {CraftCoordinator.LastStop}";
			// 工作台 2 格宽,两格里有别的东西(火把这类,清场时当房子本来就该有的留着了)先挖掉,房间的火把后面那步会再插。
			// 11-08 测试乌木工作台合出来了,自动照明先在 (3136,305) 插了支火把,放了 5 次都 occupied 失败
			int bx = RoomCol(BenchRoom) + 3, by = _y - 1;
			for (int dx = 0; dx <= 1; dx++)
			{
				var t = Main.tile[bx + dx, by];
				if (t.HasTile && t.TileType != TileID.WorkBenches) return SiteWork.Dig(p, bx + dx, by);
			}
			return SiteWork.Place(p, slot, bx, by);
		}

		// 椅子桌子墙要在工作台旁边才合得出来。走进去合完再回站位
		static string Stock(Player p)
		{
			int chairs = ChairsShort(p), tables = TablesShort(p), walls = WallsShort(p);
			if (chairs + tables + walls == 0)
			{
				if (_walking) { _walking = false; GoBack(p); return ""; }
				return null;
			}
			int bench = RoomCol(BenchRoom) + 3;
			if (System.Math.Abs(ActExecutor.OriginCx(p) - bench) > BenchCols || System.Math.Abs(ActExecutor.OriginCy(p) - (_y - 1)) > BenchRows)
			{
				if (++_walks > MaxWalks) return $"走不到工作台 {RecedingNav.LastStop}";
				_walking = true;
				RecedingNav.Start(bench - 2, _y - 1, RecedingNav.Mode.Stand);
				return "";
			}
			_walking = true;
			if (chairs > 0) CraftCoordinator.CraftFromWood(IsChair, chairs);
			if (tables > 0) CraftCoordinator.CraftFromWood(IsTable, tables);
			if (walls > 0) CraftCoordinator.CraftFromWood(IsWallItem, walls);
			return ChairsShort(p) + TablesShort(p) + WallsShort(p) == 0 ? "" : $"合不够 椅子缺{ChairsShort(p)} 桌子缺{TablesShort(p)} 墙缺{WallsShort(p)} {CraftCoordinator.LastStop}";
		}

		static string Walls(Player p)
		{
			var cells = Interior().Where(c => Main.tile[c.x, c.y].WallType == 0).ToList();
			if (cells.Count == 0) return null;
			if (cells.Count >= _wallsLeft && SiteWork.TooMany(cells[0])) return $"墙铺不上 ({cells[0].x},{cells[0].y}) 还缺{cells.Count}";
			_wallsLeft = cells.Count;
			int slot = SiteWork.Slot(p, IsWallItem);
			if (slot < 0) return "墙用完了";
			return PlaceWalls.Start(p.inventory[slot].type.ToString(), cells, out string why) ? "" : why;
		}

		static string Furnish(Player p)
		{
			for (int k = 0; k < _rooms; k++)
			{
				if (!RoomHas(k, TileID.Chairs))
				{
					int chair = SiteWork.Slot(p, IsChair);
					return chair < 0 ? "椅子用完了" : SiteWork.Place(p, chair, RoomCol(k) + 1, _y - 1);
				}
				if (k != BenchRoom && !RoomHas(k, TileID.Tables))
				{
					int table = SiteWork.Slot(p, IsTable);
					return table < 0 ? "桌子用完了" : SiteWork.Place(p, table, RoomCol(k) + 3, _y - 1);
				}
			}
			return null;
		}

		static string Torches(Player p)
		{
			for (int k = 0; k < _rooms; k++)
			{
				if (RoomHas(k, TileID.Torches)) continue;
				int torch = SiteWork.Slot(p, IsTorch);
				return torch < 0 ? "火把用完了" : SiteWork.Place(p, torch, RoomCol(k) + 2, _y - TorchRows);
			}
			return null;
		}

		// 合不合格问原版,每间都问一遍
		static void Check()
		{
			for (int k = 0; k < _rooms; k++)
				if (!Predicates.RoomLegal(RoomCol(k) + 2, _y - 2, out string why))
				{
					Finish("failed", $"第{k + 1}间原版不认 {why}");
					return;
				}
			Finish("done", "");
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"paused\":").Append(SiteWork.Paused ? "true" : "false")
			  .Append(",\"x\":").Append(_x).Append(",\"floor_row\":").Append(_y)
			  .Append(",\"rooms\":").Append(_rooms)
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
