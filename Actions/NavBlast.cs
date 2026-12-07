using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【寻路镐力不够时用粘性炸弹开路】(11-22 主播:大师新档肉前只有铁镐,黑檀石/猩红石要镐力 65;"走慢点也行")。
	// 赶路(RecedingNav / tb_nav 发的那种)规划失败(goal_blocked / no_route / budget / map_incomplete)时 NavRunner.TryBlast 调 Begin:
	//   1. 从人到目标按身子泛洪(Nav/Core/BlastPlan.cs:挖不动但炸得动的格算通、很贵),路上一格都不用炸 = 不是镐力的问题,不接手;
	//   2. 接手:这一趟寻路挂起(id 不变,/nav2/status 报 paused、pause_reason "bomb");
	//   3. 一轮一轮:泛洪 → 路上第一格要炸的当"墙" → 走到看得见它的站位(OrbBomb.PickStand) → 模拟各角度落点(OrbBomb.Aim)
	//      → 扔粘性炸弹(用完了用粘性雷管)→ 顺着来时的路跑开(OrbBomb.PickRetreat/FallbackRetreat,跑不开也照扔,主播 11-22 炸心时定的)
	//      → 炸完看周围挖不动的格有没有变少;
	//   4. 泛洪说路上不用再炸了 → 接着这一趟寻路(同一个 id 从人现在的位置重新规划)。规划又失败就再来一轮,一趟最多 MaxBombsPerJob 颗。
	// 只用粘性的(普通炸弹会滚走,炸心实测 11 颗一颗没落在墙上)。/nav_caps {"bomb":false} 关;没有炸弹时照旧报镐力不够。
	// 炸心(OrbBomb)在跑时不接手:它自己会一层层炸。
	public static class NavBlast
	{
		public static bool Enabled = true;

		enum Ph { Idle, Plan, Walk, Throw, Run, Wait, Resume }
		const string Owner = "navblast";
		const int MaxBombsPerJob = 40;
		const int MaxWallFails = 8;      // 连着这么多格墙炸不成才认输,炸开一格就从头数
		const int MaxMisses = 2;         // 同一格墙连着这么多颗没炸开就换一格
		const int NavCapTicks = 25 * 60; // 跑开的寻路最多等这么久
		const int WalkCapTicks = 60 * 60; // 去站位最多等这么久(站位常在土里,挖过去本来就慢;路上看得见墙就提前停,见 Walked)
		const int ThrowTimeoutTicks = 600, WaitTicks = 300, SettleTicks = 30, ResumeWaitTicks = 300;
		const int SafeExtra = 5;
		// 泛洪框:人和目标围起来再往外这么多格;框太大(远路)就不炸,交给走廊分段(走廊失败时目标是那一段的航点)
		const int Margin = 30, MaxBoxW = 900, MaxBoxH = 600;
		const float ThrowMaxCells = 13f;

		static Ph _ph = Ph.Idle;
		static int _jobId, _subId;
		static TilePos _goal;
		static int _reachDx = 1, _reachDy = 2;   // 泛洪"到了"的标准,按寻路目标的种类(见 NavRunner.TryBlast)
		static bool _exact;
		static string _reason = "", _detail = "";
		static (int x, int y) _wall, _stand;
		static int _wallFails, _misses, _standTries, _frames, _navTicks, _before, _projBefore, _hardBefore, _bombIdx, _prevSlot = -1, _heldFrames, _heldTotal, _hpBefore, _waitHp;
		static int _roundThrown;          // 这一轮(从挂起到接着走)扔了几颗
		static BombThrow _throw;
		static TilePos _retreat;
		static bool _retreatNear;
		static readonly HashSet<TilePos> _banned = new();
		static readonly HashSet<(int, int)> _badStands = new();
		static readonly List<(int x, int y)> _crumbs = new();
		// 按趟记:同一趟寻路(id)一共扔了几颗、是不是已经认输(认输以后这一趟再失败就照旧报失败)
		static int _lastJob, _jobBombs, _selfDamage;
		static bool _jobGaveUp;
		public static string LastNote = "";

		public static bool IsRunning => _ph != Ph.Idle;
		public static int JobBombs => _jobBombs;
		public static int LastJob => _lastJob;

		// NavRunner.TryBlast 调。返回 true = 接手(调用方把这一趟挂起);false 时 why 说为什么不炸
		public static bool Begin(Player p, int jobId, TilePos goal, int reachDx, int reachDy, bool exact, string reason, string detail, out string why)
		{
			why = "";
			if (IsRunning) { why = "already_running"; return false; }
			if (jobId != _lastJob) { _lastJob = jobId; _jobBombs = 0; _selfDamage = 0; _jobGaveUp = false; _banned.Clear(); LastNote = ""; }
			if (_jobGaveUp) { why = "这一趟已经炸过、认输了"; return false; }
			if (_jobBombs >= MaxBombsPerJob) { why = $"这一趟已经扔了 {_jobBombs} 颗"; return false; }
			if (OrbBomb.BombIndex(p) < 0) { why = "no_bombs"; return false; }
			_reachDx = reachDx; _reachDy = reachDy; _exact = exact;
			var r = Flood(p, goal);
			if (!r.Reached) { why = $"泛洪到不了目标({r.Why},看了 {r.Visited} 格)"; return false; }
			if (r.Bombs.Count == 0) { why = "不炸也挖得过去:不是镐力的问题"; return false; }
			_jobId = jobId; _goal = goal; _reason = reason; _detail = detail ?? "";
			_roundThrown = _wallFails = _misses = 0;
			_badStands.Clear();
			_crumbs.Clear();
			_crumbs.Add(((int)(p.position.X / 16f), NavSnapshot.FeetRowOf(p)));
			_prevSlot = -1;
			_ph = Ph.Plan;
			DiagLog.Write($"[navblast] #{jobId} 寻路 {reason}({Short(detail)}),泛洪 {r.Visited} 格找到要炸 {r.Bombs.Count} 格的路,"
				+ $"先炸 ({r.Bombs[0].X},{r.Bombs[0].Y}) {WallName(r.Bombs[0].X, r.Bombs[0].Y)};身上 {Lang.GetItemNameValue(OrbBomb.Bombs[OrbBomb.BombIndex(p)].item)} {p.CountItem(OrbBomb.Bombs[OrbBomb.BombIndex(p)].item)} 颗");
			return true;
		}

		// 外面叫停(NavRunner.CancelFromOutside / Halt)
		public static void Abort(string why)
		{
			if (!IsRunning) return;
			DiagLog.Write($"[navblast] #{_jobId} 不炸了:{why}(这一轮扔了 {_roundThrown} 颗)");
			AxisLock.Release(Owner);
			RestoreHand(Main.LocalPlayer, force: true);
			_ph = Ph.Idle;
		}

		public static void Tick()
		{
			if (!IsRunning || Main.LocalPlayer is not { active: true } p) return;
			if (p.dead) { End("died", "人死了"); return; }
			// 挂起的那一趟没了(外面叫停、被别的导航顶掉作废)
			if (NavRunner.SuspendedId != _jobId) { Abort("挂起的那一趟寻路没了"); return; }
			// 外面又发了新寻路(不是自己去站位/跑开的那趟):挂起的作废,让给新的
			if (NavRunner.IsActive && NavRunner.CurrentId != _subId) { Abort($"来了新的寻路 #{NavRunner.CurrentId}"); NavRunner.DropSuspended("cancelled", "superseded"); return; }
			// 氧气保护在接管:等它换完气
			if (OxygenRescue.Active) return;
			// 人一下子到了很远的地方:死了在出生点复活(死着的那几秒这里可能轮不到)、魔镜、传送。原来那条路不算数了,按原来的失败报
			// (11-22 实测:去站位路上被噬魂怪打死,复活后还让人从出生点往 1260 格外的站位走,60 秒后才认输)
			if (_crumbs.Count > 0)
			{
				var last = _crumbs[_crumbs.Count - 1];
				int col = (int)(p.position.X / 16f), feet = NavSnapshot.FeetRowOf(p);
				if (System.Math.Abs(col - last.x) + System.Math.Abs(feet - last.y) > 60) { End(_reason, $"人被挪到 ({col},{feet}) 了(死了复活/魔镜/传送),不炸了"); return; }
			}
			Crumb(p);
			switch (_ph)
			{
				case Ph.Plan: Plan(p); return;
				case Ph.Walk: Walked(p); return;
				case Ph.Throw: Throw(p); return;
				case Ph.Run: Ran(p); return;
				case Ph.Wait:
					if (OrbBomb.BombInAir() && _frames < WaitTicks) { _frames++; return; }
					if (++_frames < SettleTicks) return;
					Exploded(p);
					return;
				case Ph.Resume:
					// 自己最后那趟寻路(跑开)还没停:等它停再接着走,不然 ResumeSuspended 当成被顶掉
					if (NavRunner.IsActive && ++_frames < ResumeWaitTicks) return;
					if (NavRunner.IsActive && NavRunner.CurrentId == _subId) NavRunner.Cancel();
					if (NavRunner.IsActive) return;
					_ph = Ph.Idle;
					NavRunner.ResumeSuspended($"炸了 {_roundThrown} 颗开路");
					return;
			}
		}

		// ============ 每一轮 ============
		static void Plan(Player p)
		{
			var r = Flood(p, _goal);
			if (!r.Reached) { GiveUp($"泛洪到不了目标了({r.Why})"); return; }
			if (r.Bombs.Count == 0) { Resume("路上不用再炸了"); return; }
			if (_jobBombs >= MaxBombsPerJob) { GiveUp($"这一趟扔了 {_jobBombs} 颗还没开出路"); return; }
			_bombIdx = OrbBomb.BombIndex(p);
			if (_bombIdx < 0) { GiveUp($"炸弹用完了(扔了 {_jobBombs} 颗)"); return; }
			_wall = (r.Bombs[0].X, r.Bombs[0].Y);
			_standTries = 0;
			GoWall(p, r);
		}

		static void GoWall(Player p, BlastPlan.Result r = null)
		{
			// 人已经站着、看得见那格墙:不用走,原地扔(炸开第一颗以后常常这样)
			if (p.velocity.Y == 0f && SeesWall(p) && Vector2.Distance(p.Center, CellCenter(_wall)) / 16f <= 8f) { PrepareThrow(p); return; }
			var stand = OrbBomb.PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 3, dryOnly: true, bad: _badStands)
				?? OrbBomb.PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 5, dryOnly: true, bad: _badStands)
				?? OrbBomb.PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 8, dryOnly: true, bad: _badStands)
				?? OrbBomb.PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 11, dryOnly: true, bad: _badStands)   // 墙在水里:站岸上隔水扔(11-22 实测峡谷西墙,站位全在水里,规划去水里连着超预算,人泡着等到氧气保护全停)
				?? OrbBomb.PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 5, bad: _badStands);
			if (stand == null) { WallFailed($"({_wall.x},{_wall.y}) 旁边没有看得见它、能站的地方"); return; }
			_stand = stand.Value;
			_navTicks = 0;
			_ph = Ph.Walk;
			DiagLog.Write($"[navblast] #{_jobId} 去炸 ({_wall.x},{_wall.y}) {WallName(_wall.x, _wall.y)},站 ({_stand.x},{_stand.y}) 人在 ({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)})"
				+ (r != null ? $" 泛洪路 {r.Path.Count} 步、还要炸 {r.Bombs.Count} 格" : ""));
			_subId = NavRunner.ReserveId();
			NavRunner.Go(_subId, new StandAt(new TilePos(_stand.x, _stand.y)), corridor: false);
		}

		static bool SubLive()
		{
			var st = NavRunner.StateOf(_subId);
			return st != null && st.Value.State is "queued" or "waiting" or "planning" or "running" or "paused";
		}

		static void Walked(Player p)
		{
			if (SubLive())
			{
				// 边走边看:站稳了、看得见那格墙、离得不远就不用走到站位,停下来扔
				// (11-22 实测:站位在土里,挖过去 30 多秒,人早就看得见墙了还在挖)
				if (++_navTicks % 10 == 0 && p.velocity.Y == 0f && SeesWall(p) && Vector2.Distance(p.Center, CellCenter(_wall)) / 16f <= 10f)
				{
					NavRunner.Cancel();
					DiagLog.Write($"[navblast] #{_jobId} 路上就看得见 ({_wall.x},{_wall.y}) 了,停下来扔(走了 {_navTicks / 60} 秒)");
					_navTicks = 0;
					PrepareThrow(p);
					return;
				}
				if (_navTicks <= WalkCapTicks) return;
				NavRunner.Cancel();
				DiagLog.Write($"[navblast] #{_jobId} 去站位走了 {WalkCapTicks / 60} 秒没到");
			}
			_navTicks = 0;
			if (!SeesWall(p))
			{
				_badStands.Add(_stand);
				var st = NavRunner.StateOf(_subId);
				if (++_standTries < 2) { DiagLog.Write($"[navblast] #{_jobId} 站位 ({_stand.x},{_stand.y}) 没走到/看不见墙({st?.State} {st?.Reason}),换一个"); GoWall(p); return; }
				WallFailed($"走不到看得见 ({_wall.x},{_wall.y}) 的地方:{st?.State} {st?.Reason}");
				return;
			}
			PrepareThrow(p);
		}

		static void PrepareThrow(Player p)
		{
			_bombIdx = OrbBomb.BombIndex(p);
			if (_bombIdx < 0) { GiveUp("炸弹用完了"); return; }
			int slot = PlaceAction.FindSlotById(OrbBomb.Bombs[_bombIdx].item);
			_throw = OrbBomb.Aim(p, slot, (_wall.x, _wall.y));
			if (_throw == null) { WallFailed($"站 ({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}) 扔不出落在 ({_wall.x},{_wall.y}) 旁边的弧线"); return; }
			int safe = Safe;
			// 退路要不挖就走得到、炸之前跑得到(11-22 实测:来时的路上那格要往下挖 6 格,每格 40 帧,没跑到就炸了,掉 95 血)。
			// 先挑来时路上不挖 2.5 秒内走得到的;没有就让 OrbBomb 在左右找(同样不挖、2 秒内);再没有就跑向来时路上最远那格,照扔
			var retreat = QuickRetreat(p, safe) ?? OrbBomb.PickRetreat(p, _throw, new List<(int x, int y)>(), safe);
			_retreatNear = retreat == null;
			_retreat = retreat ?? OrbBomb.FallbackRetreat(p, _throw, _crumbs, safe);
			if (_retreatNear) DiagLog.Write($"[navblast] #{_jobId} 没找到离落点 {safe} 格以上的稳妥退路,照扔,跑去 ({_retreat.X},{_retreat.Y})");
			_frames = _heldFrames = _heldTotal = _waitHp = 0;
			_before = p.CountItem(OrbBomb.Bombs[_bombIdx].item);
			_hardBefore = OrbBomb.HardAround(p, _wall, OrbBomb.Bombs[_bombIdx].radius + 1);
			_projBefore = OrbBomb.OwnBombs();
			_ph = Ph.Throw;
		}

		static int Safe => OrbBomb.Bombs[_bombIdx].radius + SafeExtra;

		// 粘性炸弹 3 秒炸,跑开的路(不挖)要在这么多帧内走完
		const int RetreatTicks = 150;
		static TilePos? QuickRetreat(Player p, int safe)
		{
			int col = (int)(p.position.X / 16f), row = NavSnapshot.FeetRowOf(p);
			var view = NavSnapshot.Capture(col - 30, row - 30, col + 30, row + 30);
			var world = new GridOverlay(view);
			var profile = NavSnapshot.ProfileOf(p);
			if (!NavSnapshot.TryPoseOf(p, world, profile, out var start)) return null;
			var hit = new Vector2(_throw.HitX, _throw.HitY);
			var seen = new HashSet<(int, int)>();
			int tried = 0;
			for (int i = _crumbs.Count - 1; i >= 0 && tried < 5; i--)
			{
				var c = _crumbs[i];
				if (!seen.Add(c) || Vector2.Distance(new Vector2(c.x, c.y), hit) < safe) continue;
				if (System.Math.Abs(c.x - col) > 26 || System.Math.Abs(c.y - row) > 26) continue;
				tried++;
				var plan = RoutePlanner.Plan(view, profile, start, new StandAt(new TilePos(c.x, c.y)), ResourceVector.Empty, noDig: true);
				if (!plan.Ready) continue;
				int ticks = 0; foreach (var e in plan.Result.Path) ticks += e.Ticks;
				if (ticks <= RetreatTicks) return new TilePos(c.x, c.y);
			}
			return null;
		}

		static void Throw(Player p)
		{
			// 退路不稳妥又残血(大师新档 100 血,自己的炸弹炸一下几十血):先站着回点血,最多 20 秒
			if (_retreatNear && p.statLife < p.statLifeMax2 * 0.6f && _waitHp < 1200)
			{
				if (_waitHp++ == 0) DiagLog.Write($"[navblast] #{_jobId} 跑不开、血只有 {p.statLife}/{p.statLifeMax2},等回点血再扔");
				return;
			}
			if (Combat.HoldsHand || !AxisLock.Take(Owner, Ax.Use, () => _ph == Ph.Throw))
			{
				if (++_heldTotal > 3600) { GiveUp("被怪缠住:战斗占着手累计 60 秒,一直扔不出炸弹"); return; }
				if (++_heldFrames > 90) { _heldFrames = 0; DiagLog.Write($"[navblast] #{_jobId} 手被战斗占着,打完再重新走位瞄"); _ph = Ph.Plan; }
				return;
			}
			_heldFrames = 0;
			if (++_frames > ThrowTimeoutTicks) { AxisLock.Release(Owner); GiveUp("throw_timeout: 10 秒没扔出去"); return; }
			int item = OrbBomb.Bombs[_bombIdx].item;
			if (p.CountItem(item) < _before || OrbBomb.OwnBombs() > _projBefore)
			{
				_roundThrown++; _jobBombs++;
				_hpBefore = p.statLife;
				AxisLock.Release(Owner);
				DiagLog.Write($"[navblast] #{_jobId} 第 {_jobBombs} 颗 {Lang.GetItemNameValue(item)} 站 ({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}) 瞄 ({_wall.x},{_wall.y}) 预计落 ({_throw.HitX},{_throw.HitY}) 跑去 ({_retreat.X},{_retreat.Y})");
				NavRunner.NoteBlast($"镐力不够,用炸弹开路:第 {_jobBombs} 颗炸 ({_wall.x},{_wall.y})");
				_subId = NavRunner.ReserveId();
				NavRunner.Go(_subId, new StandAt(_retreat), nearRow: _retreatNear, ignoreWater: true, noDig: !_retreatNear, corridor: false);   // 验过不挖走得到的退路就别挖
				_navTicks = 0;
				_ph = Ph.Run;
				return;
			}
			if (!SeesWall(p)) { AxisLock.Release(Owner); DiagLog.Write($"[navblast] #{_jobId} 扔之前看不见要炸的墙了,重新走位"); _ph = Ph.Plan; return; }
			if (p.CountItem(item) == 0) { AxisLock.Release(Owner); _ph = Ph.Plan; return; }
			int slot = PlaceAction.HomeInHotbar(item.ToString());
			if (slot < 0) { AxisLock.Release(Owner); GiveUp("炸弹拿不到手上"); return; }
			Cursor.AimPx(_throw.AimX, _throw.AimY);
			if (p.selectedItem != slot && _prevSlot < 0) _prevSlot = p.selectedItem;
			p.selectedItem = slot;
			if (p.itemTime == 0 && p.itemAnimation == 0) p.controlUseItem = true;
		}

		static void Ran(Player p)
		{
			RestoreHand(p);
			// 跑开的寻路还在走、炸弹还没炸:接着跑;炸了就不用再跑
			if (SubLive() && OrbBomb.BombInAir() && ++_navTicks <= NavCapTicks) return;
			if (SubLive()) NavRunner.Cancel();
			float off = Vector2.Distance(p.Center / 16f, new Vector2(_throw.HitX + 0.5f, _throw.HitY + 0.5f));
			if (off < OrbBomb.Bombs[_bombIdx].radius + 1) DiagLog.Write($"[navblast] #{_jobId} 没跑开:离落点只有 {off:0.0} 格");
			_ph = Ph.Wait;
			_frames = 0;
		}

		static void Exploded(Player p)
		{
			RestoreHand(p, force: true);
			int lost = _hpBefore - p.statLife;
			if (lost > 0) { _selfDamage += lost; DiagLog.Write($"[navblast] #{_jobId} 炸完掉了 {lost} 血(可能是炸到自己)"); }
			int hard = OrbBomb.HardAround(p, _wall, OrbBomb.Bombs[_bombIdx].radius + 1);
			bool opened = !Main.tile[_wall.x, _wall.y].HasTile || !Predicates.IsSolid(_wall.x, _wall.y) || hard < _hardBefore;
			DiagLog.Write($"[navblast] #{_jobId} 第 {_jobBombs} 颗炸完,({_wall.x},{_wall.y}) {(opened ? $"开了(周围挖不动的 {_hardBefore}→{hard})" : $"没炸开(第 {_misses + 1} 次)")}");
			if (opened) { _misses = _wallFails = 0; _badStands.Clear(); _banned.Clear(); }
			else if (++_misses >= MaxMisses) { _misses = 0; WallFailed($"({_wall.x},{_wall.y}) 连着 {MaxMisses} 颗没炸开"); return; }
			_ph = Ph.Plan;
		}

		static void WallFailed(string why)
		{
			_banned.Add(new TilePos(_wall.x, _wall.y));
			DiagLog.Write($"[navblast] #{_jobId} 换一格墙:{why}");
			if (++_wallFails >= MaxWallFails) { GiveUp($"连着 {_wallFails} 格墙都炸不成,最后一格:{why}"); return; }
			_ph = Ph.Plan;
		}

		// ============ 收尾 ============
		// 路开了(或者这一轮扔过炸弹):接着这一趟寻路
		static void Resume(string why)
		{
			LastNote = $"炸了 {_jobBombs} 颗开路" + (_selfDamage > 0 ? $"(炸到自己共 {_selfDamage} 血)" : "");
			DiagLog.Write($"[navblast] #{_jobId} {why},这一轮扔了 {_roundThrown} 颗,接着寻路");
			_frames = 0;
			_ph = Ph.Resume;
		}

		// 炸不下去了:这一轮扔过炸弹就再让寻路试一次(地形变了),再失败照旧报失败;一颗没扔就直接报原来的失败
		static void GiveUp(string why)
		{
			_jobGaveUp = true;
			LastNote = $"用炸弹开路没成:{why}(扔了 {_jobBombs} 颗)";
			DiagLog.Write($"[navblast] #{_jobId} 认输:{why}");
			AxisLock.Release(Owner);
			if (_roundThrown > 0) { Resume("炸不下去了,让寻路再试一次"); return; }
			End(_reason, why);
		}

		static void End(string reason, string why)
		{
			_ph = Ph.Idle;
			AxisLock.Release(Owner);
			RestoreHand(Main.LocalPlayer, force: true);
			NavRunner.DropBlast(reason, Join(_detail, LastNote.Length > 0 ? LastNote : why));
		}

		// ============ 小工具 ============
		static BlastPlan.Result Flood(Player p, TilePos goal)
		{
			int col = (int)(p.position.X / 16f), feet = NavSnapshot.FeetRowOf(p);
			int minX = System.Math.Min(col, goal.X) - Margin, maxX = System.Math.Max(col + 1, goal.X) + Margin;
			int minY = System.Math.Min(feet, goal.Y) - 3 - Margin, maxY = System.Math.Max(feet, goal.Y) + Margin;
			if (maxX - minX > MaxBoxW || maxY - minY > MaxBoxH)
				return new BlastPlan.Result(false, System.Array.Empty<TilePos>(), System.Array.Empty<TilePos>(), 0, $"too_far {maxX - minX}x{maxY - minY}");
			var view = NavSnapshot.Capture(minX, minY, maxX, maxY);
			var profile = NavSnapshot.ProfileOf(p);
			return BlastPlan.Find(view, profile, new TilePos(col, feet), goal, Explodable, _banned, reachDx: _reachDx, reachDy: _reachDy, exact: _exact);
		}

		// 12-02 bug 8:1.4.5 不可破坏墙(双地牢封锁墙)前面的方块炸不掉(原版 Projectile.CanExplodeTile 遇墙 350 返回 false)。
		// OrbBomb.Explodable 里写死的 wall==350 在 tML 里不对(Port145 的模组墙编号是动态的),这里按 UnbreakableWall 再挡一道
		static bool Explodable(int x, int y) => !UnbreakableWall.At(x, y) && OrbBomb.Explodable(x, y) && !Blueprints.ProtectsFromNav(x, y);

		static bool SeesWall(Player p) =>
			Vector2.Distance(p.Center, CellCenter(_wall)) / 16f <= ThrowMaxCells
			&& OrbBomb.ClearLine(p.Center.X, p.Center.Y, CellCenter(_wall).X, CellCenter(_wall).Y, (_wall.x, _wall.y, _wall.x, _wall.y));

		static Vector2 CellCenter((int x, int y) c) => new(c.x * 16f + 8f, c.y * 16f + 8f);

		static void Crumb(Player p)
		{
			if (p.velocity.Y != 0f || _ph is Ph.Run or Ph.Wait) return;
			var here = ((int)(p.position.X / 16f), NavSnapshot.FeetRowOf(p));
			if (_crumbs.Count == 0 || _crumbs[_crumbs.Count - 1] != here) _crumbs.Add(here);
			if (_crumbs.Count > 600) _crumbs.RemoveRange(1, 100);
		}

		// 扔完换回原来的武器/工具(手上留着炸弹,在游戏窗口点一下就又扔一颗;炸心 11-22 实测炸到自己 64 血)。挥到一半别换(会触发魔镜)
		static void RestoreHand(Player p, bool force = false)
		{
			if (p == null || _prevSlot < 0 || p.itemAnimation > 0 || p.itemTime > 0) { if (force) _prevSlot = -1; return; }
			var prev = _prevSlot < p.inventory.Length ? p.inventory[_prevSlot] : null;
			var held = p.inventory[p.selectedItem];
			bool holdingBomb = false;
			foreach (var b in OrbBomb.Bombs) if (held != null && held.type == b.item) holdingBomb = true;
			if (holdingBomb && prev != null && !prev.IsAir && (prev.damage > 0 || prev.pick > 0 || prev.axe > 0 || prev.hammer > 0) && prev.useStyle != Terraria.ID.ItemUseStyleID.HoldUp)
				p.selectedItem = _prevSlot;
			_prevSlot = -1;
		}

		static string WallName(int x, int y)
		{
			int type = Main.tile[x, y].TileType;
			return type switch
			{
				Terraria.ID.TileID.Crimstone => "猩红石",
				Terraria.ID.TileID.Ebonstone => "黑檀石",
				Terraria.ID.TileID.Crimtane => "猩红矿",
				Terraria.ID.TileID.Demonite => "魔矿",
				Terraria.ID.TileID.Pearlstone => "珍珠石",
				_ => Terraria.ID.TileID.Search.TryGetName(type, out string n) ? n : $"方块{type}",
			};
		}

		static string Short(string s) => string.IsNullOrEmpty(s) ? "" : s.Length > 80 ? s.Substring(0, 80) + "…" : s;
		static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : string.IsNullOrEmpty(b) ? a : a + ";" + b;

		public static string StatusJson() =>
			"{\"running\":" + (IsRunning ? "true" : "false") + ",\"phase\":\"" + _ph + "\",\"job\":" + _jobId + ",\"bombs\":" + _jobBombs
			+ ",\"wall\":[" + _wall.x + "," + _wall.y + "],\"enabled\":" + (Enabled ? "true" : "false")
			+ ",\"note\":\"" + HttpServerSystem.JsonEscPublic(LastNote) + "\"}";
	}
}
