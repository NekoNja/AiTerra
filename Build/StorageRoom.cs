using System;
using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;

namespace AiTerra
{
	// 储物室只有两层实心地板、工作台、箱子和地插火把；不造屋顶、立柱或背景墙。
	// (x,y) 是地板上层的左端，净空 y-3..y-1，地板 y..y+1，总高 5 格。
	// 两端各留一格插火把，工作台占两格，其余每两格一个箱位：12 宽放 4 箱，16 宽放 6 箱。
	public static class StorageRoom
	{
		enum Ph { Idle, Prepare, Clear, Foundation, Floor, Bench, Chests, Torches, Audit, Done }
		enum Sub { None, Dig, Place, Nav, Settle, Bridge }
		sealed class Fixture
		{
			public int X, Y, W, H;
			public string Kind, Result = "pending";
		}

		public const int DefaultWidth = 12;
		public const int Height = 5;
		public const int MaxChests = 6;
		const int MaxTries = 4;
		const int StepTimeout = 60 * 120;
		const int LimitSeconds = 900;
		static Blueprint _plan;
		static readonly object Gate = new();
		static readonly List<Fixture> _fixtures = new();
		static Ph _ph;
		static Sub _sub;
		static int _x, _y, _w = DefaultWidth, _requested, _capacity, _planned;
		static int _i, _tries, _frames, _skippedSpace, _skippedItems;
		static int _targetX, _targetY, _itemId;
		static bool _bridgeTried, _floorReady, _preservePrev, _preserveSet, _keepContainers;
		static string _lastWhy = "";
		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;
		public static string Outcome = "idle";
		public static string Reason = "";

		public static bool Start(int x, int y, int w, int chestCount, out string why)
		{
			lock (Gate)
			{
				why = "";
				var p = Main.LocalPlayer;
				if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
				if (IsRunning || HouseBuilder.IsRunning || HousePlan.IsRunning || FishFarm.IsRunning
					|| WofArena.IsRunning
					|| Excavate.IsRunning || SkyRoad.IsRunning || BridgeBuilder.IsRunning
					|| RecedingNav.Active || SettleAt.IsRunning
					|| ItemUseCoordinator.IsActive || PlaceAction.IsRunning || PlaceAnywhere.IsRunning
					|| WalkPlace.IsRunning || PlatformDown.IsRunning || PillarUp.IsRunning
					|| HopUp.IsRunning || DropDown.IsRunning || RopeLadder.IsRunning
					|| MineCoordinator.IsActive)
				{ why = "busy"; return false; }
				if (w < 4 || w > 120) { why = "w_must_be_4_to_120"; return false; }
				// 给左右走位和人物头顶留出世界边界余量，先验范围再读任何 tile。
				if (x < 5 || y < 8 || x > Main.maxTilesX - w - 5 || y >= Main.maxTilesY - 5)
				{ why = "out_of_world"; return false; }
				// 接着建旧工地也查:11-15 直播鱼开在井里那座没建完的储物室蓝图 (3368,892) 还留在存档里,
				// 不带参数再发 /storage_room 就会接着建它,把井再截断一次。压到井的旧工地要先 {"forget":true} 放弃
				if (Blueprints.ShaftClash(x, y - 3, x + w - 1, y + 1) is { Length: > 0 } shaft)
				{ why = Blueprints.Find(Blueprints.Storage, x, y) != null ? shaft + ";这座没建完的储物室压在井上,发 /storage_room_stop {\"forget\":true} 放弃它" : shaft; return false; }
				if (Blueprints.Find(Blueprints.Storage, x, y) == null && Blueprints.Overlaps(x, y - 3, x + w - 1, y + 1))
				{ why = "overlaps_blueprint"; return false; }
				_x = x; _y = y; _w = w;
				_requested = Math.Clamp(chestCount, 0, MaxChests);
				_capacity = Math.Min(MaxChests, (w - 4) / 2);
				_planned = Math.Min(_requested, _capacity);
				_skippedSpace = _requested - _planned; _skippedItems = 0;
				_fixtures.Clear();
				_fixtures.Add(new Fixture { X = x + 1, Y = y - 1, W = 2, H = 1, Kind = "bench" });
				for (int k = 0; k < _planned; k++)
					_fixtures.Add(new Fixture { X = x + 3 + k * 2, Y = y - 2, W = 2, H = 2, Kind = "chest" });
				_fixtures.Add(new Fixture { X = x, Y = y - 1, W = 1, H = 1, Kind = "torch" });
				_fixtures.Add(new Fixture { X = x + w - 1, Y = y - 1, W = 1, H = 1, Kind = "torch" });
				_sub = Sub.None; _i = _tries = _frames = 0;
				_bridgeTried = _floorReady = _preserveSet = _keepContainers = false;
				_targetX = _targetY = _itemId = 0;
				_plan = Blueprints.Find(Blueprints.Storage, x, y);
				if (_plan == null)
				{
					_plan = new Blueprint { Kind = Blueprints.Storage, X = x, Y = y, Size = w, Count = _requested, Left = x, Right = x + w - 1, Top = y - 3, Bottom = y + 1 };
					Blueprints.Add(_plan);
				}
				_plan.Finished = false;
				SiteWork.Begin(LimitSeconds);
				// 工地上的树干手够不着,挖和放都隔空。和渔场一样
				Concessions.LongArmBegin();
				_lastWhy = Reason = ""; Outcome = "running"; _ph = Ph.Prepare;
				DiagLog.Write($"[storage] start floor=({x},{y}) w={w} chests={_planned}/{_requested}");
				return true;
			}
		}

		public static void Forget()
		{
			Stop();
			Blueprints.Forget(Blueprints.Storage);
		}

		public static void Stop()
		{
			lock (Gate)
			{
				if (!IsRunning) return;
				Finish("stopped", "外部叫停");
			}
		}

		// 在所有会提前 return 的原语之前调用，施工超时也包含走位、挥工具的时间。
		public static void Tick()
		{
			lock (Gate)
			{
				if (!IsRunning) return;
				var p = Main.LocalPlayer;
				if (p == null || !p.active || p.dead) { Finish("failed", "no_player"); return; }
				switch (SiteWork.Tick(p, StopSub))
				{
					case SiteWork.Beat.TimeUp: Finish("stopped", "time_up"); return;
					case SiteWork.Beat.Hold: return;
					case SiteWork.Beat.Recheck:
						// 打完从头核对,箱位和地板都看地图,已经放好的不重做
						_sub = Sub.None;
						_bridgeTried = _floorReady = false;
						Advance(Ph.Prepare);
						return;
				}
				if (++_frames > StepTimeout) { Finish("failed", $"timeout_at_{_ph}: {_lastWhy}"); return; }
				if (!PollSub()) return;
				// 不覆盖其他原语刚启动的使用请求。
				if (ItemUseCoordinator.IsActive || RecedingNav.Active || SettleAt.IsRunning || SiteWork.Swinging(p)) return;
				switch (_ph)
				{
					case Ph.Prepare:
						// 不拆既有容器；只有恰好落在本次箱位上的真箱子才保留复用。
						for (int xx = _x; xx < _x + _w; xx++)
							for (int yy = _y - 3; yy <= _y + 1; yy++)
							{
								var t = Main.tile[xx, yy];
								if (t.HasTile && (Main.tileContainer[t.TileType] || HttpServerSystem.IsFakeChestPublic(xx, yy))
									&& !Retained(xx, yy))
								{ Finish("failed", $"existing_container_at_{xx}_{yy}"); return; }
							}
						foreach (var old in _fixtures)
							if (old.Kind == "chest" && Matches(old))
							{
								_keepContainers = true;
								// 换掉承重块会让已装物品的箱子掉落；复用前必须确认两层地板无需拆换。
								for (int xx = old.X; xx < old.X + old.W; xx++)
									for (int yy = _y; yy <= _y + 1; yy++)
										if (!IsFloor(xx, yy)) { Finish("failed", "existing_container_support_needs_replacement"); return; }
							}
						Advance(Ph.Clear); return;
					case Ph.Clear:
						while (_i < _w * 3)
						{
							int xx = _x + _i / 3, yy = _y - 3 + _i % 3;
							if (!Main.tile[xx, yy].HasTile || Retained(xx, yy)) { Next(); continue; }
							Dig(p, xx, yy); return;
						}
						Advance(_floorReady ? Ph.Bench : Ph.Foundation); return;
					case Ph.Foundation:
					case Ph.Floor:
						int row = _ph == Ph.Foundation ? _y + 1 : _y;
						while (_i < _w && IsFloor(_x + _i, row)) Next();
						if (_i == _w)
						{
							if (_ph == Ph.Foundation) Advance(Ph.Floor);
							else { _floorReady = true; Advance(Ph.Clear); }
							return;
						}
						int fx = _x + _i;
						if (Main.tile[fx, row].HasTile) { Dig(p, fx, row); return; }
						int block = FindItem(p, "floor");
						if (block < 0) { Finish("failed", "no_floor_material:需要木材或石块"); return; }
						// 站在上层地板高度时复用铺桥；下层不能用 bridge，它要求脚底恰好在目标行。
						if (_ph == Ph.Floor && !_bridgeTried && ActExecutor.OriginCy(p) == row - 1 && p.velocity.Y == 0f)
						{
							_bridgeTried = true;
							bool compatible = true;
							for (int xx = fx; xx < _x + _w; xx++)
								if (Main.tile[xx, row].HasTile && Main.tile[xx, row].TileType != p.inventory[block].createTile)
									compatible = false;
							if (compatible && BridgeBuilder.Start(p.inventory[block].type.ToString(), "right", _w - _i, fx, row, out _))
							{ _sub = Sub.Bridge; return; }
						}
						Place(p, fx, row, 1, 1, block); return;
					case Ph.Bench:
					case Ph.Chests:
					case Ph.Torches:
						if (_i == _fixtures.Count) { Advance(Ph.Audit); return; }
						var f = _fixtures[_i];
						_ph = f.Kind == "bench" ? Ph.Bench : f.Kind == "chest" ? Ph.Chests : Ph.Torches;
						if (Matches(f))
						{
							if (f.Result == "pending") f.Result = "existing";
							Next(); return;
						}
						int slot = FindItem(p, f.Kind);
						if (slot < 0 && f.Kind != "chest")
						{
							CraftCoordinator.Craft(f.Kind == "bench" ? ItemID.WorkBench : ItemID.Torch, 1);
							slot = FindItem(p, f.Kind);
						}
						if (slot < 0)
						{
							if (f.Kind != "chest") { Finish("failed", $"no_{f.Kind}: {CraftCoordinator.LastStop}"); return; }
							f.Result = "skipped_no_item"; _skippedItems++; Next(); return;
						}
						Place(p, f.X, f.Y, f.W, f.H, slot); return;
					case Ph.Audit:
						for (int xx = _x; xx < _x + _w; xx++)
							for (int yy = _y; yy <= _y + 1; yy++)
								if (!IsFloor(xx, yy)) { Finish("failed", $"missing_floor_at_{xx}_{yy}"); return; }
						foreach (var fixture in _fixtures)
							if (fixture.Result != "skipped_no_item" && !Matches(fixture))
							{ Finish("failed", $"missing_{fixture.Kind}_at_{fixture.X}_{fixture.Y}"); return; }
						for (int xx = _x; xx < _x + _w; xx++)
							for (int yy = _y - 3; yy < _y; yy++)
								if (Main.tile[xx, yy].HasTile && !Retained(xx, yy))
								{ Finish("failed", $"occupied_air_at_{xx}_{yy}"); return; }
						Finish("done", ""); return;
				}
			}
		}

		static bool PollSub()
		{
			if (_sub == Sub.None) return true;
			if (_sub == Sub.Nav && (RecedingNav.Active || SettleAt.IsRunning)) return false;
			if (_sub == Sub.Settle && SettleAt.IsRunning) return false;
			if (_sub == Sub.Bridge && (BridgeBuilder.IsRunning || RecedingNav.Active || SettleAt.IsRunning || ItemUseCoordinator.IsActive)) return false;
			if ((_sub == Sub.Dig || _sub == Sub.Place) && ItemUseCoordinator.IsActive) return false;
			if (_sub == Sub.Place)
			{
				_lastWhy = ItemUseCoordinator.Outcome + "/" + ItemUseCoordinator.Reason;
				// 原语在同类 tile 出现时就结束，多格家具还要按完整占位验收。
				if (_floorReady && _i < _fixtures.Count && Matches(_fixtures[_i])) _fixtures[_i].Result = "placed";
			}
			else if (_sub == Sub.Dig)
			{
				_lastWhy = ItemUseCoordinator.Outcome + "/" + ItemUseCoordinator.Reason;
				// 挖掉目标是实质进展，接下来补砖应有独立的重试预算。
				// removed 也可能是 tile 类型变了而 HasTile 还没同步，两种都算进展。
				if (!Main.tile[_targetX, _targetY].HasTile || ItemUseCoordinator.Outcome == "removed")
					_tries = _frames = 0;
			}
			else if (_sub == Sub.Nav) _lastWhy = RecedingNav.LastStop ?? "nav_stopped";
			else if (_sub == Sub.Settle) _lastWhy = SettleAt.Outcome;
			else if (_sub == Sub.Bridge) _lastWhy = BridgeBuilder.Outcome + "/" + BridgeBuilder.Reason;
			RestoreTerrain(); _sub = Sub.None;
			return true;
		}

		static void Dig(Player p, int x, int y)
		{
			// 上面压着树或仙人掌时这格挖不动,先砍上面的
			if (SiteWork.UnderTree(x, y)) y--;
			_targetX = x; _targetY = y;
			var tile = Main.tile[x, y];
			if (Main.tileContainer[tile.TileType] || HttpServerSystem.IsFakeChestPublic(x, y))
			{ Finish("failed", $"container_blocks_site_at_{x}_{y}"); return; }
			if (!Reach.CanMine(p, x, y)) { Approach(p, x, y, 1, 1, false); return; }
			int slot = -1, best = 0;
			for (int k = 0; k < 58 && k < p.inventory.Length; k++)
			{
				var it = p.inventory[k];
				if (it == null || it.IsAir) continue;
				int power = Main.tileAxe[tile.TileType] ? it.axe : Main.tileHammer[tile.TileType] ? it.hammer : it.pick;
				if (power > best) { slot = k; best = power; }
			}
			if (slot < 0) { Finish("failed", $"no_tool_at_{x}_{y}"); return; }
			if (!Attempt()) return;
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = y, Slot = PlaceAction.HomeSlot(slot), Strict = true });
			_sub = Sub.Dig;
		}

		static void Place(Player p, int x, int y, int w, int h, int slot)
		{
			var it = p.inventory[slot];
			var data = TileObjectData.GetTileData(it.createTile, it.placeStyle);
			// 箱子瞄左下格(Origin=0,1)，工作台瞄左格；状态给容器操作保留左上角。
			int tx = x + (data?.Origin.X ?? 0), ty = y + (data?.Origin.Y ?? 0);
			_targetX = tx; _targetY = ty; _itemId = it.type;
			bool overlap = p.position.X < (x + w) * 16f && p.position.X + p.width > x * 16f
				&& p.position.Y < (y + h) * 16f && p.position.Y + p.height > y * 16f;
			if (overlap || !Reach.CanPlace(p, tx, ty) || p.velocity.Y != 0f || Math.Abs(p.velocity.X) > SettleAt.VxDead)
			{ Approach(p, x, y, w, h, overlap); return; }
			if (!Attempt()) return;
			// Strict 专供挖掘：空格会报 target_gone。放置固定坐标本来就不吸附，必须传 false。
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = tx, TargetWy = ty, Slot = PlaceAction.HomeSlot(slot), Strict = false });
			_sub = Sub.Place;
		}

		static void Approach(Player p, int x, int y, int w, int h, bool overlap)
		{
			if (!Attempt()) return;
			int cy = ActExecutor.OriginCy(p);
			int stand = p.Center.X < (x + w / 2f) * 16f ? x - 2 : x + w + 1;
			if (_floorReady) stand = Math.Clamp(stand, _x + 1, _x + _w - 2);
			// 边上的箱位可能把“较近一边”挤没了，改站另一边，身体至少离开目标一整列。
			if (overlap && stand >= x - 1 && stand <= x + w)
				stand = x - 2 >= _x ? x - 2 : x + w + 1;
			if (p.velocity.Y == 0f && Predicates.IsGround(stand, cy + 1)
				&& Math.Abs(y + h - 1 - cy) <= 2 && SettleAt.Start(stand, out _))
			{ _sub = Sub.Settle; return; }
			_preservePrev = NavRules.PreserveTerrain; _preserveSet = true;
			// 地板成形后导航只走、不挖不搭，免得走位又破坏刚造好的储物室。
			NavRules.PreserveTerrain = _floorReady || _keepContainers || _preservePrev;
			if (_floorReady || overlap) RecedingNav.Start(stand, _y - 1, RecedingNav.Mode.Stand);
			else RecedingNav.Start(_targetX, _targetY, RecedingNav.Mode.Reach);
			_sub = Sub.Nav;
		}

		static bool Attempt()
		{
			if (++_tries <= MaxTries) return true;
			Finish("failed", $"blocked_at_{_targetX}_{_targetY}: {_lastWhy}"); return false;
		}
		static void Next() { _i++; _tries = _frames = 0; _lastWhy = ""; }
		static void Advance(Ph ph) { _ph = ph; _i = _tries = _frames = 0; _lastWhy = ""; }
		static bool IsFloor(int x, int y)
		{
			var t = Main.tile[x, y];
			return t.HasTile && !t.IsActuated && !t.IsHalfBlock && t.Slope == SlopeType.Solid
				&& (t.TileType == TileID.WoodBlock || t.TileType == TileID.Stone);
		}
		static bool IsKind(int type, string kind) => kind == "chest" ? type == TileID.Containers || type == TileID.Containers2
			: kind == "bench" ? type == TileID.WorkBenches : type == TileID.Torches;
		static int FindItem(Player p, string kind)
		{
			for (int k = 0; k < 58 && k < p.inventory.Length; k++)
			{
				var it = p.inventory[k];
				if (it == null || it.IsAir || it.stack <= 0) continue;
				if (kind == "floor") { if (it.type == ItemID.Wood || it.type == ItemID.StoneBlock) return k; continue; }
				if (!IsKind(it.createTile, kind)) continue;
				var data = TileObjectData.GetTileData(it.createTile, it.placeStyle);
				if (data != null && data.Width == (kind == "torch" ? 1 : 2) && data.Height == (kind == "chest" ? 2 : 1)) return k;
			}
			return -1;
		}
		static bool Matches(Fixture f)
		{
			for (int xx = f.X; xx < f.X + f.W; xx++)
				for (int yy = f.Y; yy < f.Y + f.H; yy++)
				{
					var t = Main.tile[xx, yy];
					if (!t.HasTile || t.IsActuated || !IsKind(t.TileType, f.Kind)) return false;
					var origin = TileObjectData.TopLeft(xx, yy);
					if (origin.X != f.X || origin.Y != f.Y) return false;
				}
			// 与 ContainerOps 一样，真箱子必须有可读取的 Chest 记录，不能只看四块贴图。
			if (f.Kind != "chest") return true;
			int idx = Chest.FindChest(f.X, f.Y);
			return idx >= 0 && idx < Main.chest.Length && Main.chest[idx] != null;
		}
		static bool Retained(int x, int y)
		{
			foreach (var f in _fixtures)
				if (x >= f.X && x < f.X + f.W && y >= f.Y && y < f.Y + f.H && Matches(f)) return true;
			return false;
		}
		static void RestoreTerrain()
		{
			if (!_preserveSet) return;
			NavRules.PreserveTerrain = _preservePrev; _preserveSet = false;
		}
		static void Finish(string outcome, string reason)
		{
			StopSub();
			Concessions.LongArmEnd();
			if (outcome == "done") _plan.Finished = true;
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
			DiagLog.Write($"[storage] {outcome}: {reason} skip_space={_skippedSpace} skip_no_item={_skippedItems}");
		}

		static void StopSub()
		{
			// 只叫停自己启动的子动作，空闲时的 Stop 不会打断别的建造或导航。
			if (_sub == Sub.Bridge) BridgeBuilder.Stop();
			if (_sub == Sub.Nav || _sub == Sub.Bridge)
			{
				// 铺桥的 Unstick 和导航也可能派发挖掘、站稳等子动作，一起收尾才会真停手。
				RecedingNav.LastStop = "stopped"; RecedingNav.Stop();
				MineCoordinator.Stop(); SkillExecutor.Stop();
				ItemUseCoordinator.Stop(); SettleAt.Stop();
			}
			if (_sub == Sub.Settle) SettleAt.Stop();
			if (_sub == Sub.Dig || _sub == Sub.Place) ItemUseCoordinator.Stop();
			RestoreTerrain(); _sub = Sub.None;
		}

		public static string StatusJson()
		{
			lock (Gate)
			{
				int placed = 0, existing = 0;
				foreach (var f in _fixtures)
					if (f.Kind == "chest") { if (f.Result == "placed") placed++; else if (f.Result == "existing") existing++; }
				var sb = new StringBuilder("{\"outcome\":\"").Append(Outcome)
					.Append("\",\"running\":").Append(IsRunning ? "true" : "false")
					.Append(",\"phase\":\"").Append(_ph.ToString().ToLowerInvariant())
					.Append("\",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"')
					.Append(",\"x\":").Append(_x).Append(",\"y\":").Append(_y).Append(",\"w\":").Append(_w)
					.Append(",\"height\":").Append(Height).Append(",\"floor_thickness\":2,\"chests_requested\":").Append(_requested)
					.Append(",\"chest_capacity\":").Append(_capacity).Append(",\"chests_planned\":").Append(_planned)
					.Append(",\"chests_placed\":").Append(placed).Append(",\"chests_existing\":").Append(existing)
					.Append(",\"chests_skipped_space\":").Append(_skippedSpace).Append(",\"chests_skipped_no_item\":").Append(_skippedItems)
					.Append(",\"target\":[").Append(_targetX).Append(',').Append(_targetY).Append("],\"item_id\":").Append(_itemId)
					.Append(",\"fixtures\":[");
				for (int k = 0; k < _fixtures.Count; k++)
				{
					if (k > 0) sb.Append(',');
					var f = _fixtures[k];
					sb.Append("{\"kind\":\"").Append(f.Kind).Append("\",\"x\":").Append(f.X).Append(",\"y\":").Append(f.Y)
						.Append(",\"result\":\"").Append(f.Result).Append("\"}");
				}
				return sb.Append("]}").ToString();
			}
		}
	}
}
