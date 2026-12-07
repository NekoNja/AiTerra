using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 种南瓜、收南瓜(11-22,主播:"种植或许可以接入种树模块")。走路/放置照种树(PlantTrees:NavRunner + PlaceCoordinator),
	// 收照宝石农场(交给 Harvest.StartTile 走过去用镐敲、捡掉落),收完原地重种。
	//
	// 接口:
	//   /pumpkin_sites   {"radius":60,"n":20}            只列能种的地方
	//   /pumpkin_plant   {"count":6,"radius":60}         种 count 个(要南瓜种子 1828,树妖卖,2 银 50 铜一个)
	//   /pumpkin_harvest {"radius":80,"replant":true}    收范围里长成的,收一个原地补种一个(replant 默认 true)
	//                    {"until":50,"wait_minutes":30}  守着:有长成的就收、补种,直到身上南瓜 ≥ until 或等满 wait_minutes
	//   /pumpkin_status  进度 + 记下来的每个南瓜现在第几阶段、种了多久(实测生长时间看这里)
	//   /pumpkin_stop
	//   /pumpkin_debug_grow {"radius":40}                测试用:把范围里的南瓜直接催到长成(调原版 WorldGen.GrowPumpkin)
	//
	// 原版事实(反编译 1.4.5.8 核过):
	//   · 南瓜物块 TileID.Pumpkins(254)是 2×2,原点在左下(TileObjectData Origin=(0,1)):光标那格 = 左下格,占右边一列和上面一行
	//   · 底下两格必须是实心、不斜不半砖的 草(2)/神圣草(109)/高尔夫草(477)/神圣高尔夫草(492);上面 2×2 不能有实心块(草丛这类可切的会被顶掉)
	//   · 只在地表层长:生长写在 WorldGen.UpdateWorld_OvergroundTile(y < worldSurface),地下种了不长;智能光标也只在 worldSurface-2 以上放
	//   · 阶段 = frameX / 36,0~4,4 = 长成。随机格子更新到南瓜的某一格时以 1/((frameX+10)/10) 的概率长一阶(GrowPumpkin):
	//     越往后越慢;每次长都要底下还是草
	//   · tileCut[254] = true:打怪挥武器扫到也会碎(在农场边打架会把没熟的打掉)
	//   · 掉落(WorldGen.KillTile_GetItemDrops,ItemID.Pumpkin 1725):阶段 0~1 什么都不掉;2:1/2 掉 1~2;3:2~5;4(长成):5~10
	public static class PumpkinFarm
	{
		enum Ph { Idle, Next, Walk, Place, Harvest, Wait }

		public const int SeedItem = ItemID.PumpkinSeed;   // 1828
		public const int PumpkinItem = ItemID.Pumpkin;    // 1725
		const int MatureStage = 4;
		const int WalkMaxTicks = 60 * 60;
		const int HarvestMaxTicks = 60 * 120;
		const int ScanEvery = 60;

		static Ph _ph = Ph.Idle;
		static int _wantPlant, _planted, _harvested, _radius, _until, _navId, _phaseTicks, _ticks, _waitMax, _pumpkin0;
		static bool _replant, _harvestMode;
		static (int x, int y) _cur = (-1, -1);
		static PlaceRequest _place;
		static readonly Queue<(int x, int y)> _toPlant = new();
		static readonly HashSet<(int, int)> _skipped = new();
		static readonly List<string> _skipWhy = new();
		static string _outcome = "idle", _reason = "";
		static bool _myHarvest;

		// 记下来的南瓜:种下的时刻、每一阶段第一次看到的时刻(实测生长时间)
		sealed class Rec { public uint Planted; public uint[] StageAt = new uint[MatureStage + 1]; public int Stage; public bool Gone; }
		static readonly Dictionary<(int, int), Rec> _recs = new();
		static int _recWorld = -1;
		static int _scan;

		public static bool IsRunning => _ph != Ph.Idle;
		// LootPickup 背包快满时也照捡南瓜(能放置、白色稀有度,会被当普通方块拦下)
		public static bool WantsItem(int type) => IsRunning && _harvestMode && type == PumpkinItem;

		// ---------- 原版规则 ----------
		static bool IsGrass(int type) => type is TileID.Grass or TileID.HallowedGrass or TileID.GolfGrass or TileID.GolfGrassHallowed;

		// (x,y) = 左下格。能不能在这里种
		public static bool CanPlant(int x, int y, out string why)
		{
			why = "";
			if (!Predicates.InBounds(x, y - 1) || !Predicates.InBounds(x + 1, y + 1)) { why = "out_of_bounds"; return false; }
			if (y > Main.worldSurface - 2) { why = "underground: 只在地表层长"; return false; }
			for (int i = x; i <= x + 1; i++)
			{
				var g = Main.tile[i, y + 1];
				if (!g.HasTile || !IsGrass(g.TileType) || g.IsHalfBlock || g.Slope != SlopeType.Solid || g.IsActuated) { why = "no_grass"; return false; }
				for (int j = y - 1; j <= y; j++)
				{
					var t = Main.tile[i, j];
					if (t.LiquidAmount > 0) { why = "liquid"; return false; }
					if (t.HasTile && (Main.tileSolid[t.TileType] || !Main.tileCut[t.TileType])) { why = "occupied"; return false; }
				}
			}
			if (Blueprints.Protects(x, y) || Blueprints.Protects(x + 1, y)) { why = "protected"; return false; }
			return true;
		}

		public static int StageAt(int x, int y)
		{
			var t = Main.tile[x, y];
			return t.HasTile && t.TileType == TileID.Pumpkins ? t.TileFrameX / 36 : -1;
		}

		// 左下格:frameX 是本阶段的左列(%36==0),frameY 是下面那行(%36==18)
		static bool IsBottomLeft(int x, int y)
		{
			var t = Main.tile[x, y];
			return t.HasTile && t.TileType == TileID.Pumpkins && t.TileFrameX % 36 == 0 && t.TileFrameY % 36 == 18;
		}

		public static List<(int x, int y, int dist)> Sites(int cx, int cy, int radius, int max, HashSet<(int, int)> skip = null)
		{
			var list = new List<(int x, int y, int dist)>();
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = cy - radius; y <= cy + radius; y++)
				{
					if (!Predicates.InBounds(x, y) || (skip != null && skip.Contains((x, y)))) continue;
					if (!CanPlant(x, y, out _)) continue;
					list.Add((x, y, Math.Abs(x - cx) + Math.Abs(y - cy)));
				}
			// 按远近挑,两个南瓜不能叠(同一行左右各占 2 列)
			var taken = new HashSet<(int, int)>();
			var picked = new List<(int x, int y, int dist)>();
			foreach (var s in list.OrderBy(s => s.dist))
			{
				if (taken.Contains((s.x, s.y)) || taken.Contains((s.x + 1, s.y)) || taken.Contains((s.x, s.y - 1)) || taken.Contains((s.x + 1, s.y - 1))) continue;
				for (int i = s.x; i <= s.x + 1; i++) for (int j = s.y - 1; j <= s.y; j++) taken.Add((i, j));
				picked.Add(s);
				if (picked.Count >= max) break;
			}
			return picked;
		}

		public static List<(int x, int y, int stage)> Pumpkins(int cx, int cy, int radius)
		{
			var list = new List<(int x, int y, int stage)>();
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = cy - radius; y <= cy + radius; y++)
					if (Predicates.InBounds(x, y) && IsBottomLeft(x, y)) list.Add((x, y, StageAt(x, y)));
			return list;
		}

		static int SeedSlot(Player p) => Array.FindIndex(p.inventory, 0, 58, i => i != null && !i.IsAir && i.type == SeedItem);
		static int Count(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] is { IsAir: false } it && it.type == type) n += it.stack;
			if (p.bank4?.item != null) foreach (var it in p.bank4.item) if (it != null && !it.IsAir && it.type == type) n += it.stack;
			return n;
		}

		// ---------- 任务 ----------
		static void Begin(int radius)
		{
			Harvest.Stop("换成种南瓜"); RecedingNav.Stop();
			_toPlant.Clear(); _skipped.Clear(); _skipWhy.Clear();
			_planted = _harvested = _ticks = _phaseTicks = _navId = 0;
			_wantPlant = 0; _until = 0; _waitMax = 0; _replant = false; _harvestMode = false;
			_radius = radius; _place = null; _myHarvest = false;
			_known.Clear(); _lost = 0; _waitingRipe = 0;   // _ripeSince 不清:跨单记着"长成多久了",隔 2 分钟再发一次就会收
			_pumpkin0 = Count(Main.LocalPlayer, PumpkinItem);
			_outcome = "running"; _reason = ""; _ph = Ph.Next;
		}

		public static bool StartPlant(int count, int radius, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning || PlaceCoordinator.IsActive || ItemUseCoordinator.IsActive) { why = "hand_busy"; return false; }
			if (SeedSlot(p) < 0) { why = "no_seed: 身上没有南瓜种子(树妖卖)"; return false; }
			var sites = Sites(Col(p), Feet(p), radius, count);
			if (sites.Count == 0) { why = $"no_site: {radius} 格内没有能种的草地(要地表、两格平草地、上面 2×2 空着)"; return false; }
			Begin(radius);
			_wantPlant = Math.Min(count, Count(p, SeedItem));
			foreach (var s in sites) _toPlant.Enqueue((s.x, s.y));
			DiagLog.Write($"[pumpkin] 种 {count} 个(种子 {Count(p, SeedItem)}),找到 {sites.Count} 处");
			return true;
		}

		public static bool StartHarvest(int radius, bool replant, int until, int waitMinutes, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning || PlaceCoordinator.IsActive || ItemUseCoordinator.IsActive) { why = "hand_busy"; return false; }
			if (ClearWay.PickSlot(p) < 0) { why = "no_pickaxe"; return false; }
			var all = Pumpkins(Col(p), Feet(p), radius);
			if (all.Count == 0) { why = $"no_pumpkin: {radius} 格内没有南瓜"; return false; }
			Begin(radius);
			_harvestMode = true; _replant = replant; _until = until; _waitMax = Math.Max(0, waitMinutes) * 3600;
			DiagLog.Write($"[pumpkin] 收 半径 {radius},{all.Count} 个里长成 {all.Count(a => a.stage >= MatureStage)} 个{(replant ? ",收完补种" : "")}{(until > 0 ? $",守到身上 {until} 个" : "")}");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			if (_place != null && ReferenceEquals(PlaceCoordinator.Active, _place)) PlaceCoordinator.Stop();
			if (_navId != 0 && NavRunner.CurrentId == _navId && NavRunner.IsActive) NavRunner.Cancel();
			if (_myHarvest && Harvest.IsRunning) Harvest.Stop(reason);
			_ph = Ph.Idle; _outcome = outcome; _reason = reason; _navId = 0; _place = null; _myHarvest = false;
			var p = Main.LocalPlayer;
			int got = p == null ? 0 : Count(p, PumpkinItem) - _pumpkin0;
			DiagLog.Write($"[pumpkin] 结束 {outcome} {reason} 种了 {_planted} 收了 {_harvested} 南瓜 +{got} 用时 {_ticks / 60} 秒");
			EventBus.Emit("task_done", "{\"task\":\"pumpkin\",\"outcome\":\"" + outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason)
				+ "\",\"planted\":" + _planted + ",\"harvested\":" + _harvested + ",\"pumpkins_gained\":" + got + "}");
		}

		static void Skip(string why)
		{
			_skipped.Add(_cur);
			_skipWhy.Add($"({_cur.x},{_cur.y}){why}");
			DiagLog.Write($"[pumpkin] 跳过 ({_cur.x},{_cur.y}):{why}");
			_ph = Ph.Next; _phaseTicks = 0; _navId = 0;
		}

		public static void Tick()
		{
			ObserveRecs();
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_unavailable"); return; }
			_ticks++; _phaseTicks++;
			switch (_ph)
			{
				case Ph.Next: Next(p); break;
				case Ph.Walk: Walk(p); break;
				case Ph.Place: Placed(); break;
				case Ph.Harvest: Harvested(); break;
				case Ph.Wait:
					if (_phaseTicks % ScanEvery != 0) break;
					if (Ripe(p) != null || _toPlant.Count > 0) { _ph = Ph.Next; _phaseTicks = 0; break; }
					if (_ticks >= _waitMax) Finish(_harvested > 0 ? "done" : "failed", $"等了 {_waitMax / 3600} 分钟,身上南瓜 {Count(p, PumpkinItem)}/{_until}{Tail()}");
					break;
			}
		}

		// 【挥镐会把旁边的南瓜一起扫掉】(11-22 实测:敲 (3300,305) 时 4 格外 (3296,305) 那棵也碎了。原版挥近战/工具时
		// Player.ItemCheck_CutTiles 把挥动范围里 tileCut 的物块全切掉,南瓜 tileCut=true)。
		// 所以旁边 CutNear 格内还有没熟的,这棵先不收,等它们一起长成;补种的也会因此跟着同步
		const int CutNear = 6;
		static bool UnripeNear(List<(int x, int y, int stage)> all, int x, int y) =>
			all.Any(a => a.stage < MatureStage && (a.x, a.y) != (x, y) && a.x >= x - CutNear && a.x <= x + 1 + CutNear && Math.Abs(a.y - y) <= 4);

		static int _waitingRipe;   // 长成了、但旁边有没熟的而先不收的个数
		const uint RipeWaitMax = 60 * 120;
		static readonly Dictionary<(int, int), uint> _ripeSince = new();
		static (int x, int y)? Ripe(Player p)
		{
			var all = Pumpkins(Col(p), Feet(p), _radius);
			foreach (var a in all) if (!_known.ContainsKey((a.x, a.y))) _known[(a.x, a.y)] = a.stage; else _known[(a.x, a.y)] = Math.Max(_known[(a.x, a.y)], a.stage);
			var ripe = all.Where(a => a.stage >= MatureStage && !_skipped.Contains((a.x, a.y))).ToList();
			uint now = Main.GameUpdateCount;
			foreach (var a in ripe) if (!_ripeSince.ContainsKey((a.x, a.y))) _ripeSince[(a.x, a.y)] = now;
			// 最多等 RipeWaitMax:长成的放久了也会没(11-22 实测 3 个长成后半分钟到 1 分钟自己消失,原因没查到),
			// 丢一个没熟的只亏一颗种子,丢一个长成的亏 5~10 个南瓜
			var ok = ripe.Where(a => !UnripeNear(all, a.x, a.y) || now - _ripeSince[(a.x, a.y)] >= RipeWaitMax).ToList();
			_waitingRipe = ripe.Count - ok.Count;
			return ok.OrderBy(a => Math.Abs(a.x - Col(p)) + Math.Abs(a.y - Feet(p))).Select(a => ((int, int)?)(a.x, a.y)).FirstOrDefault();
		}

		// 这一单开始以来见过的南瓜和见过的最高阶段。收完一棵对一遍:被挥镐顺带扫掉的也算(长成的算收获,没熟的算损失),一起补种
		static readonly Dictionary<(int, int), int> _known = new();
		static int _lost;
		static void Reconcile()
		{
			foreach (var pos in _known.Keys.ToList())
			{
				if (IsBottomLeft(pos.Item1, pos.Item2)) continue;
				int st = _known[pos];
				_known.Remove(pos);
				_ripeSince.Remove(pos);
				if (st >= MatureStage) _harvested++; else _lost++;
				if (_recs.TryGetValue(pos, out var rec)) rec.Gone = true;
				DiagLog.Write($"[pumpkin] ({pos.Item1},{pos.Item2}) 没了(之前第 {st} 阶段){(st >= MatureStage ? ",算收获" : ",没熟被扫掉")}");
				if (_replant) _toPlant.Enqueue(pos);
			}
		}

		static void Next(Player p)
		{
			if (_harvestMode)
			{
				if (_until > 0 && Count(p, PumpkinItem) >= _until && _toPlant.Count == 0) { Finish("done", $"身上南瓜 {Count(p, PumpkinItem)} 个,够了{Tail()}"); return; }
				if (Ripe(p) is { } r)
				{
					_cur = r;
					if (!Harvest.StartTile(r.x, r.y, out string why)) { Skip("收不了:" + why); return; }
					_myHarvest = true; _ph = Ph.Harvest; _phaseTicks = 0;
					return;
				}
			}
			// 待种的(种植单的位置、收完补种的位置)
			while (_toPlant.Count > 0)
			{
				if (!_harvestMode && _planted >= _wantPlant) break;
				_cur = _toPlant.Dequeue();
				if (SeedSlot(p) < 0) { Finish(_planted + _harvested > 0 ? "partial" : "failed", "no_seed: 南瓜种子用完了" + Tail()); return; }
				if (!CanPlant(_cur.x, _cur.y, out string why)) { Skip(why); continue; }
				Use(p);
				return;
			}
			if (!_harvestMode)
			{
				if (_planted >= _wantPlant) { Finish("done", $"种了 {_planted} 个{Tail()}"); return; }
				// 位置不够:再找一轮(跳过的不要)
				var more = Sites(Col(p), Feet(p), _radius, _wantPlant - _planted, _skipped);
				if (more.Count == 0) { Finish(_planted > 0 ? "partial" : "failed", $"能种的地方不够,种了 {_planted}/{_wantPlant}{Tail()}"); return; }
				foreach (var s in more) _toPlant.Enqueue((s.x, s.y));
				return;
			}
			// 收的单子:都收完了
			if (_until > 0 && _waitMax > 0 && _ticks < _waitMax) { _ph = Ph.Wait; _phaseTicks = 0; return; }
			string waitNote = _waitingRipe > 0 ? $";还有 {_waitingRipe} 个长成了但旁边 {CutNear} 格内有没熟的,挥镐会把没熟的扫掉,先等它们(长成满 {RipeWaitMax / 3600} 分钟就照收,扫掉的补种;或用 until + wait_minutes 守着)" : "";
			string lostNote = _lost > 0 ? $";{_lost} 个没熟的被挥镐顺带扫掉(已补种)" : "";
			Finish(_harvested > 0 ? "done" : "failed", (_harvested > 0 ? $"收了 {_harvested} 个,补种 {_planted} 个" : "没有能收的南瓜") + waitNote + lostNote + Tail());
		}

		static void Use(Player p)
		{
			int slot = SeedSlot(p);
			int x = _cur.x, y = _cur.y;
			if (!Reach.CanPlaceWith(p, x, y, p.inventory[slot]))
			{
				_navId = NavRunner.ReserveId();
				NavRunner.Go(_navId, new ReachTile(new TilePos(x, y)), rangeBoost: p.inventory[slot].tileBoost - 1, noDig: true);
				_ph = Ph.Walk; _phaseTicks = 0; return;
			}
			var request = new PlaceRequest { Dx = x - (int)MathF.Floor(p.Center.X / 16), Dy = y - ((int)MathF.Ceiling(p.Bottom.Y / 16) - 1), Slot = slot, RemainingFrames = 120 };
			if (!PlaceCoordinator.TryStart(request, out string why)) { Skip(why); return; }
			_place = request; _ph = Ph.Place; _phaseTicks = 0;
		}

		static void Walk(Player p)
		{
			if (NavRunner.CurrentId != _navId) { Finish("stopped", "navigation_superseded"); return; }
			if (_phaseTicks > WalkMaxTicks) { NavRunner.Cancel(); Skip("walk_timeout"); return; }
			if (NavRunner.Busy) return;
			int slot = SeedSlot(p);
			if (slot < 0 || !Reach.CanPlaceWith(p, _cur.x, _cur.y, p.inventory[slot])) { Skip("unreachable_without_building"); return; }
			_navId = 0; Use(p);
		}

		static void Placed()
		{
			if (ReferenceEquals(PlaceCoordinator.Active, _place)) return;
			_place = null;
			if (IsBottomLeft(_cur.x, _cur.y))
			{
				_planted++;
				NoteRec(_cur.x, _cur.y);
				DiagLog.Write($"[pumpkin] 种下 ({_cur.x},{_cur.y}) 第 {_planted} 个");
				_ph = Ph.Next; _phaseTicks = 0;
			}
			else Skip("placement_not_observed");
		}

		static void Harvested()
		{
			if (Harvest.IsRunning)
			{
				if (_phaseTicks <= HarvestMaxTicks) return;
				Harvest.Stop("收南瓜超时");
				Skip($"一个 {HarvestMaxTicks / 60} 秒没收完");
				return;
			}
			_myHarvest = false;
			bool gone = !(Main.tile[_cur.x, _cur.y].HasTile && Main.tile[_cur.x, _cur.y].TileType == TileID.Pumpkins);
			if (!gone)
			{
				Reconcile();
				if (Harvest.Outcome == "stopped" && Harvest.Reason != "收南瓜超时") { Finish("stopped", "采集被叫停:" + Harvest.Reason); return; }
				Skip($"没敲掉:{Harvest.Outcome} {Harvest.Reason}");
				return;
			}
			_known[_cur] = Math.Max(_known.GetValueOrDefault(_cur), MatureStage);
			Reconcile();   // 这一棵和被顺带扫掉的一起记、一起补种
			DiagLog.Write($"[pumpkin] 收了 ({_cur.x},{_cur.y}),一共收 {_harvested} 个,身上南瓜 {Count(Main.LocalPlayer, PumpkinItem)}");
			_ph = Ph.Next; _phaseTicks = 0;
		}

		static string Tail() => _skipWhy.Count == 0 ? "" : $";跳过 {_skipWhy.Count} 处:" + string.Join(";", _skipWhy.Skip(Math.Max(0, _skipWhy.Count - 3)));

		// ---------- 生长记录 ----------
		static void NoteRec(int x, int y)
		{
			if (_recWorld != Main.worldID) { _recs.Clear(); _recWorld = Main.worldID; }
			var r = new Rec { Planted = Main.GameUpdateCount };
			r.StageAt[0] = Main.GameUpdateCount;
			_recs[(x, y)] = r;
		}

		static void ObserveRecs()
		{
			if (_recs.Count == 0 || ++_scan % ScanEvery != 0) return;
			if (_recWorld != Main.worldID) { _recs.Clear(); return; }
			foreach (var kv in _recs)
			{
				var r = kv.Value;
				if (r.Gone) continue;
				var (x, y) = kv.Key;
				int s = IsBottomLeft(x, y) ? StageAt(x, y) : -1;
				if (s < 0)
				{
					r.Gone = true;
					// 11-22 实测一棵长成的没人收就没了(原因没查到:疑似自动战斗/城镇 NPC 的弹幕把 tileCut 的南瓜切了),留个记录
					var me = Main.LocalPlayer;
					DiagLog.Write($"[pumpkin] ({x},{y}) 没了(第 {r.Stage} 阶段,种下后 {(Main.GameUpdateCount - r.Planted) / 60} 秒){(IsRunning ? "" : ",当时没在收")};人在 ({(me == null ? 0 : Col(me))},{(me == null ? 0 : Feet(me))})");
					continue;
				}
				for (int k = r.Stage + 1; k <= s && k <= MatureStage; k++)
					if (r.StageAt[k] == 0)
					{
						r.StageAt[k] = Main.GameUpdateCount;
						DiagLog.Write($"[pumpkin] ({x},{y}) 长到第 {k} 阶段,种下后 {(Main.GameUpdateCount - r.Planted) / 60} 秒");
					}
				r.Stage = Math.Max(r.Stage, s);
			}
		}

		static object RecsJson()
		{
			uint now = Main.GameUpdateCount;
			return _recs.Select(kv => new
			{
				x = kv.Key.Item1, y = kv.Key.Item2, stage = kv.Value.Stage, gone = kv.Value.Gone,
				age_s = (now - kv.Value.Planted) / 60,
				stage_at_s = kv.Value.StageAt.Select(t => t == 0 ? -1 : (int)((t - kv.Value.Planted) / 60)).ToArray(),
			}).ToArray();
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			return JsonSerializer.Serialize(new
			{
				outcome = _outcome, running = IsRunning, phase = _ph.ToString(), reason = _reason,
				planted = _planted, harvested = _harvested, lost_unripe = _lost, waiting_ripe = _waitingRipe, want_plant = _wantPlant, until = _until,
				queue = _toPlant.Count, target = new[] { _cur.x, _cur.y }, seconds = _ticks / 60,
				seeds = p == null ? 0 : Count(p, SeedItem), pumpkins = p == null ? 0 : Count(p, PumpkinItem),
				pumpkins_gained = p == null ? 0 : Count(p, PumpkinItem) - _pumpkin0,
				skipped = _skipWhy.ToArray(), grown = RecsJson(),
			});
		}

		// ---------- HTTP ----------
		static int? N(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : null;
		static bool? B(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

		public static (int Status, string Body) Http(string path, string payload)
		{
			JsonElement o;
			try { using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload); o = doc.RootElement.Clone(); }
			catch { return Day2Http.Fail("bad_json"); }
			if (o.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_params");
			int radius = Math.Clamp(N(o, "radius") ?? (path == "/pumpkin_harvest" ? 80 : 60), 1, 300);
			(int, string) Game(Func<(int, string)> f) => HttpServerSystem.OnMain(f, out var a, 5000) ? a : Day2Http.Fail("game_busy", 503);
			switch (path)
			{
				case "/pumpkin_status": return Game(() => (200, StatusJson()));
				case "/pumpkin_stop": return Game(() => { Stop(); return (200, StatusJson()); });
				case "/pumpkin_sites":
				{
					int n = Math.Clamp(N(o, "n") ?? 20, 1, 200);
					return Game(() =>
					{
						var p = Main.LocalPlayer;
						var s = Sites(Col(p), Feet(p), radius, n);
						var have = Pumpkins(Col(p), Feet(p), radius);
						return Day2Http.Ok(new
						{
							ok = true, radius, seeds = Count(p, SeedItem), found = s.Count,
							sites = s.Select(a => new { x = a.x, y = a.y, dist = a.dist }).ToArray(),
							pumpkins = have.Select(a => new { x = a.x, y = a.y, stage = a.stage, ripe = a.stage >= MatureStage }).ToArray(),
						});
					});
				}
				case "/pumpkin_plant":
				{
					int count = Math.Clamp(N(o, "count") ?? 6, 1, 100);
					return Game(() => StartPlant(count, radius, out string why) ? (200, "{\"ok\":true,\"note\":\"进度 /pumpkin_status,结束推 task_done(task=pumpkin)\"}") : Day2Http.Fail(why, 200));
				}
				case "/pumpkin_harvest":
				{
					bool replant = B(o, "replant") ?? true;
					int until = Math.Max(0, N(o, "until") ?? 0);
					int wait = Math.Clamp(N(o, "wait_minutes") ?? (until > 0 ? 30 : 0), 0, 240);
					return Game(() => StartHarvest(radius, replant, until, wait, out string why) ? (200, "{\"ok\":true,\"note\":\"进度 /pumpkin_status,结束推 task_done(task=pumpkin)\"}") : Day2Http.Fail(why, 200));
				}
				case "/pumpkin_debug_grow":
					return Game(() =>
					{
						var p = Main.LocalPlayer;
						int grown = 0;
						int? gx = N(o, "x"), gy = N(o, "y");   // 给了 x,y 只催这一棵(左下格)
						foreach (var a in Pumpkins(Col(p), Feet(p), radius).Where(a => gx == null || (a.x == gx && a.y == gy)))
							for (int k = a.stage; k < MatureStage; k++) { WorldGen.GrowPumpkin(a.x, a.y, TileID.Pumpkins); grown++; }
						return Day2Http.Ok(new { ok = true, steps = grown });
					});
			}
			return Day2Http.Fail("unknown_path", 404);
		}

		static int Col(Player p) => (int)(p.Center.X / 16f);
		static int Feet(Player p) => (int)((p.position.Y + p.height - 1f) / 16f);
	}
}
