using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	public static class BugCatch
	{
		const string Owner = "bugcatch";
		const int ScanEvery = 30;
		const int TargetTicks = 60 * 12;
		const int SkipTicks = 60 * 30;
		const int ReplanTicks = 60;
		const float SwingPx = 36f;

		static readonly Dictionary<NPC, uint> Skip = new();
		static NPC _target;
		static TilePos _navTarget;
		static int _navId, _want, _radius, _deadline, _targetAge, _caught, _autoCaught;
		static int _attempts;
		static int _previousSlot = -1, _swingSlot = -1;
		static int _passingPrevious = -1, _passingSlot = -1;
		static Item _passingNet;
		static uint _nextPlan;
		static bool _autoRun;
		static int _autoRadius = 40;
		// 手动 /catch_bait 开抓的那一点,半径从这里量
		static Microsoft.Xna.Framework.Vector2? _anchor;

		public static string Outcome { get; private set; } = "idle";
		public static string Reason { get; private set; } = "";
		public static bool IsRunning => Outcome == "running";
		// 【默认关】(11-07 主播要的)。11-03 起曾默认开,闲时自己去抓虫会抢控制;要抓时 /auto_catch {"on":true}。
		// 以前默认关时开关只写在给人看的手册里、DeepSeek 不知道要开,所以手册 §4.6 写明了怎么开
		public static bool Enabled { get; private set; } = false;

		// 自动抓到身上鱼饵够这么多就停,用掉了再接着抓。每种虫各占一格,不封顶的话一路抓下去把背包塞满。
		// 手动的 /catch_bait 不受这个限制,那是调用方点名要的
		public const int BaitCap = 30;

		public static void Configure(bool? on, int? radius)
		{
			if (radius.HasValue) _autoRadius = radius.Value;
			if (!on.HasValue) return;
			Enabled = on.Value;
			if (!Enabled && _autoRun) Stop("disabled");
			if (!Enabled) EndPassing(Main.LocalPlayer);
		}

		// only:只抓这一种(NPC type),0 = 最近的都抓(主播 11-10:"那个接口是专门抓松露的",/catch_bait {"only":"松露虫"})
		static int _only;

		// 【抓不到时说清楚为什么】(11-28 G5,第 18 条:克在神圣地洞 (2144,511) 蹲了好几次草蛉,一直 no_bait_critter_nearby)。
		// error/reason 还是原来的短码,具体原因放 Detail(/catch_bait 回包的 detail、/catch_bait_status 的 detail)
		public static string Detail { get; private set; } = "";

		static string NoneDetail(Player p, int radius)
		{
			if (_only == NPCID.EmpressButterfly)
			{
				// 原版条件(核对 tML-1.4.4.9 NPC.SpawnNPC,1.4.5.8 一样):困难模式、刷怪格是神圣块(珍珠沙/珍珠石/神圣草/粉冰)、不在水里、
				// 刷怪格不深于岩石层,并且:打过世纪之花、(颠倒世界不限时间,否则)夜里且 Main.time < 16200(19:30 天黑后 4.5 小时 = 0:00 之前)、
				// 刷怪格在地表层(≤ worldSurface)、幸运 1/10、全世界没有别的草蛉
				var miss = new List<string>();
				if (!Main.hardMode) miss.Add("还不是困难模式");
				if (!NPC.downedPlantBoss) miss.Add("还没打过世纪之花(原版打过才刷)");
				if (!Main.remixWorld)
				{
					if (Main.dayTime) miss.Add($"现在是白天 {NightBoss.Clock()}(只在夜里 19:30~0:00 刷)");
					else if (Main.time >= 16200.0) miss.Add($"已经过了半夜 {NightBoss.Clock()}(只在 19:30~0:00 刷,过了 0:00 当晚不再刷,等明晚)");
				}
				if (!p.ZoneHallow) miss.Add("人不在神圣之地(要在神圣地表,刷在珍珠沙/珍珠石/神圣草/粉冰上)");
				if (p.Center.Y / 16f > Main.worldSurface) miss.Add($"人在地下(第 {(int)(p.Center.Y / 16f)} 行,地表线 {(int)Main.worldSurface};只在地表层刷,神圣地洞里不刷)");
				if (NPC.AnyNPCs(NPCID.EmpressButterfly)) miss.Add($"世界里已经有一只(全世界同时只有一只),不在 {radius} 格内");
				return (miss.Count > 0 ? "七彩草蛉刷不出来:" + string.Join(";", miss) : $"条件都满足,只是还没刷出来(每次刷怪尝试 1/10,{radius} 格内没看到;多等一会或巡逻 {{\"patrol\":true}})")
					+ "。原版条件:困难模式、打过世纪之花、夜里 0:00 前、神圣地表、全世界同时一只";
			}
			if (_only > 0) return $"{radius} 格内没看到{Lang.GetNPCNameValue(_only)}(给了 only 只认这一种;可以加 {{\"patrol\":true}} 来回巡逻着找)";
			return $"{radius} 格内没有能抓的小动物(只认能当鱼饵的;要抓指定的用 only)";
		}

		// 【巡逻找小动物】(11-20 day6 B5,主播:"来回走",别站桩。以前 /catch_bait 只看开抓那一刻身边,没有就失败,
		// 抓松露虫只能靠 scratchpad 里的 patrol_truffle.ps1:来回 /nav_recede、每 1.5 秒 /debug_npc、看到再停下抓)。
		// patrol 给几个点就按顺序来回走(到头掉头);给一个数 N 就在开抓那一行左右各 N 格之间来回。
		// 一边走一边每半秒看 radius 格内(从人现在的位置量)有没有能抓的(给了 only 只认那种),看到就停下扑;
		// 扑空、追丢、够不着就把那只记 30 秒不追,接着巡逻。抓够 count 只或到 seconds 秒停
		static List<TilePos> _patrol;
		static int _patrolIdx, _patrolDir = 1, _patrolFails, _patrolLegs;
		static uint _patrolLegStart;
		const int PatrolArriveCells = 4, PatrolLegTicks = 60 * 45, PatrolStepCols = 40, PatrolProgressCells = 8;
		static float _legStartDist;
		public static bool Patrolling => IsRunning && _patrol != null && _target == null;

		public static bool Start(int count, int radius, int seconds, out string why, int only = 0, List<(int x, int y)> patrol = null, int patrolSpan = 0)
		{
			why = "";
			Detail = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (StateSnapshotPlayer.AnyWorkExceptBugCatch()) { why = "busy"; return false; }
			int net = FindNet(p);
			if (net < 0) { why = "no_bug_net"; return false; }

			Stop();
			_only = only;
			Skip.Clear();
			_anchor = p.Center;
			_patrol = null;
			if (patrol is { Count: > 0 } || patrolSpan > 0)
			{
				int fx = (int)(p.Center.X / 16f), fy = (int)((p.Bottom.Y - 1) / 16f);
				_patrol = patrol is { Count: > 0 } ? patrol.Select(t => new TilePos(t.x, t.y)).ToList()
					: new List<TilePos> { new(fx - Math.Clamp(patrolSpan, 10, 300), fy), new(fx + Math.Clamp(patrolSpan, 10, 300), fy) };
				_anchor = null;   // 巡逻时半径从人现在的位置量
				_patrolIdx = 0; _patrolDir = 1; _patrolFails = 0; _patrolLegs = 0; _patrolLegStart = 0;
				var first = Pick(p, net, Math.Clamp(radius, 1, 120), false);
				Begin(first, Math.Clamp(count, 1, 100), Math.Clamp(radius, 1, 120), Math.Clamp(seconds, 10, 900), false);
				DiagLog.Write($"[bug] 巡逻抓{(_only > 0 ? Lang.GetNPCNameValue(_only) : "小动物")}:{string.Join("→", _patrol.Select(t => $"({t.X},{t.Y})"))} 看 {_radius} 格{(first != null ? $",一开始就看到 {first.TypeName}" : "")}");
				return true;
			}
			var target = Pick(p, net, Math.Clamp(radius, 1, 120), false);
			if (target == null)
			{
				Outcome = "failed";
				// 11-20 day6 #3:背包满了装不下也报成"附近没有",克看着 17 格外的松露虫扑空。装不下单独报
				Reason = why = _fullBlocked > 0 ? $"inventory_full: 附近有 {_fullBlocked} 只能抓,但背包装不下(先腾格子)" : "no_bait_critter_nearby";
				Detail = _fullBlocked > 0 ? "" : NoneDetail(p, Math.Clamp(radius, 1, 120));   // 11-28 G5:说清楚为什么没有
				DiagLog.Write($"[bug] 开抓失败 {Reason} {Detail}");
				return false;
			}
			Begin(target, Math.Clamp(count, 1, 100), Math.Clamp(radius, 1, 120), Math.Clamp(seconds, 10, 600), false);
			return true;
		}

		static void Begin(NPC target, int count, int radius, int seconds, bool auto)
		{
			_truffleHookAt = 0;
			_truffleHookTries = 0;
			_autoRun = auto;
			_want = count;
			_radius = radius;
			_deadline = seconds * 60;
			_caught = 0;
			Select(target);
			Outcome = "running";
			Reason = "";
			Detail = "";
			if (target != null) DiagLog.Write($"[bug] {(auto ? "auto" : "task")} {target.TypeName}");
		}

		// 巡逻:往当前巡逻点走,每 ScanEvery 帧看一圈,看到能抓的就停下扑
		static void PatrolTick(Player p, int net)
		{
			if (Main.GameUpdateCount % ScanEvery == 0 && Pick(p, net, _radius, false) is { } seen)
			{
				if (OwnsNavigation) NavRunner.Cancel();
				_navId = 0;
				Select(seen);
				DiagLog.Write($"[bug] 巡逻看到 {seen.TypeName} ({(int)(seen.Center.X / 16f)},{(int)(seen.Center.Y / 16f)}) 离{Vector2.Distance(p.Center, seen.Center) / 16f:0}格,扑");
				return;
			}
			var pt = _patrol[_patrolIdx];
			float d = Vector2.Distance(p.Center, new Vector2(pt.X * 16f + 8f, pt.Y * 16f));
			bool legOver = _patrolLegStart != 0 && !OwnsNavigation;
			if (d <= PatrolArriveCells * 16f || legOver || _patrolLegStart != 0 && Main.GameUpdateCount - _patrolLegStart > PatrolLegTicks)
			{
				// 拆开的一小段走完了、离巡逻点近了 PatrolProgressCells 格以上:接着走下一小段,不换点
				bool nextStep = _patrolLegStart != 0 && d > PatrolArriveCells * 16f + 4 * 16f && _legStartDist - d >= PatrolProgressCells * 16f;
				if (OwnsNavigation) NavRunner.Cancel();
				if (!nextStep)
				{
					if (_patrolLegStart != 0)
					{
						bool reached = d <= PatrolArriveCells * 16f + 4 * 16f;
						_patrolFails = reached ? 0 : _patrolFails + 1;
						if (!reached) DiagLog.Write($"[bug] 巡逻点 ({pt.X},{pt.Y}) 没走到(还差 {d / 16f:0} 格),去下一个");
						if (_patrolFails >= _patrol.Count * 2) { Finish(_caught > 0 ? "done" : "failed", "patrol_unreachable: 巡逻点连着都走不到"); return; }
					}
					if (_patrol.Count > 1)
					{
						if (_patrolIdx + _patrolDir < 0 || _patrolIdx + _patrolDir >= _patrol.Count) _patrolDir = -_patrolDir;
						_patrolIdx += _patrolDir;
					}
					pt = _patrol[_patrolIdx];
				}
				_patrolLegStart = 0;
			}
			if (_patrolLegStart == 0)
			{
				// 不走走廊(走廊有翅膀会巡航,11-20 实测一段 100 列飞到离地 140 格,地上的小动物根本看不见);
				// 远的巡航点拆成 PatrolStepCols 列一小段,贴着地面走
				int px = (int)(p.Center.X / 16f), py = (int)((p.Bottom.Y - 1) / 16f);
				var step = pt;
				if (System.Math.Abs(pt.X - px) > PatrolStepCols)
				{
					int sx = px + System.Math.Sign(pt.X - px) * PatrolStepCols;
					int sy = py + (pt.Y - py) * PatrolStepCols / System.Math.Max(1, System.Math.Abs(pt.X - px));
					step = new TilePos(sx, sy);
				}
				_navId = NavRunner.ReserveId();
				_navTarget = step;
				NavRunner.Go(_navId, new NearestStand(step, 10), noDig: true, corridor: false);
				_patrolLegStart = Main.GameUpdateCount;
				_legStartDist = Vector2.Distance(p.Center, new Vector2(pt.X * 16f + 8f, pt.Y * 16f));
				_patrolLegs++;
			}
		}

		// 巡逻时追的这只丢了/够不着:记下不追,回去巡逻
		static void BackToPatrol(string why)
		{
			if (_target?.active == true) Skip[_target] = Main.GameUpdateCount + SkipTicks;
			DiagLog.Write($"[bug] {(_target != null ? _target.TypeName : "目标")} {why},接着巡逻");
			if (OwnsNavigation) NavRunner.Cancel();
			_navId = 0;
			AxisLock.Release(Owner);
			_target = null;
			_patrolLegStart = 0;
		}

		static void Select(NPC npc)
		{
			_target = npc;
			_targetAge = 0;
			_nextPlan = Main.GameUpdateCount;
			_attempts = 0;
			_stuck = _jumpHold = 0;
		}

		public static void Stop(string why = "requested")
		{
			if (IsRunning) Finish(_caught > 0 ? "done" : "stopped", why);
			EndPassing(Main.LocalPlayer);
		}

		static bool OwnsNavigation => _navId != 0 && NavRunner.IsActive && NavRunner.CurrentId == _navId;

		static void Finish(string outcome, string reason)
		{
			if (OwnsNavigation) NavRunner.Cancel();
			_navId = 0;
			var player = Main.LocalPlayer;
			if (_previousSlot >= 0) RestoreHand(player, _swingSlot, _previousSlot);
			_previousSlot = _swingSlot = -1;
			_target = null;
			_autoRun = false;
			if (_patrol != null) DiagLog.Write($"[bug] 巡逻结束:走了 {_patrolLegs} 段");
			_patrol = null;
			AxisLock.Release(Owner);
			Outcome = outcome;
			Reason = reason;
			DiagLog.Write($"[bug] {outcome} caught={_caught} reason={reason}");
		}

		public static bool Tick()
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead)
			{
				if (IsRunning) Finish("failed", "player_dead");
				return false;
			}
			if (!IsRunning)
			{
				if (!Enabled || Manual.On || InventoryUi.HumanHandling(p) || Main.GameUpdateCount % ScanEvery != 0
					|| StateSnapshotPlayer.AnyWork() || PlayerInput(p) || LootPickup.FoeNear(p) || BaitCount() >= BaitCap) return false;
				foreach (var expired in Skip.Keys.Where(n => !n.active || Main.GameUpdateCount >= Skip[n]).ToArray())
					Skip.Remove(expired);
				int candidateNet = FindNet(p);
				if (candidateNet < 0 || Pick(p, candidateNet, _autoRadius, true) is not { } target) return false;
				Begin(target, 1, _autoRadius, TargetTicks / 60, true);
			}
			if (_caught >= _want) { Finish("done", ""); return false; }

			if ((_autoRun && (Manual.On || InventoryUi.HumanHandling(p) || PlayerInput(p)))
				|| StateSnapshotPlayer.AnyWorkExceptBugCatch(OwnsNavigation))
			{
				Finish("stopped", "yielded");
				return false;
			}
			if (--_deadline <= 0) { Abandon("timeout"); return false; }
			if (LootPickup.FoeNear(p) || Combat.HoldsHand)
			{
				if (_autoRun) Finish("stopped", "combat");
				else
				{
					if (OwnsNavigation) NavRunner.Cancel();
					AxisLock.Release(Owner);
					_patrolLegStart = 0;   // 巡逻:打完重新走这一段,不算没走到
				}
				return false;
			}

			int net = FindNet(p);
			if (net < 0) { Finish("failed", "no_bug_net"); return false; }
			if (Patrolling) { PatrolTick(p, net); return false; }
			// 点名的那只(草蛉全世界同时只有一只)不按 12 秒换目标,一直追到总时限
			if (!Catchable(p, _target, net, _autoRun) || ++_targetAge > TargetTicks && !Named(_target, _autoRun))
			{
				if (OwnsNavigation) { NavRunner.Cancel(); return false; }
				if (_patrol != null && Pick(p, net, _radius, false) is not { } next0) { BackToPatrol(_target?.active == true ? "追了 12 秒没抓到" : "跑没了"); return false; }
				if (_target?.active == true) Skip[_target] = Main.GameUpdateCount + SkipTicks;
				if (_autoRun || Pick(p, net, _radius, false) is not { } next)
				{
					bool full = !_autoRun && _fullBlocked > 0;
					if (!_autoRun && !full) Detail = NoneDetail(p, _radius);   // 11-28 G5
					Finish(_caught > 0 ? "done" : "failed",
						full ? $"inventory_full: 还有 {_fullBlocked} 只,背包装不下" : "no_bait_critter_nearby");
					return false;
				}
				Select(next);
			}

			var npc = _target;
			float dx = npc.Center.X - p.Center.X, dy = npc.Center.Y - p.Center.Y;
			bool visible = Collision.CanHitLine(p.position, p.width, p.height, npc.position, npc.width, npc.height);
			// 蚱蜢一直在跳,网挥到它那几帧它还会往前窜:按它现在的速度往前估一点,瞄和判够不够得着都用估的位置
			float lead = MathF.Min(p.inventory[net].useAnimation * LeadShare, MaxLeadTicks);
			float ax = dx + npc.velocity.X * lead, ay = dy + npc.velocity.Y * lead;
			// 跑远了重新给 3 次。以前 3 次没中就一直不挥,要等导航下次重规划才清零
			if (dx * dx + dy * dy > 4 * SwingPx * SwingPx) _attempts = 0;
			bool close = visible && _attempts < 3
				&& (dx * dx + dy * dy <= SwingPx * SwingPx || ax * ax + ay * ay <= SwingPx * SwingPx);
			bool jump = visible && MathF.Abs(dx) <= 26f && dy < -24f && dy >= -72f
				&& p.velocity.Y == 0f && p.releaseJump && !p.wet && !NavSnapshot.WaterNearBody(p);
			bool chase = !close && !jump && visible && CanChase(p, npc, dx, dy);
			// 松露虫:钩爪钩到它脚下、瞬移过去再挥网(见 TruffleHook)
			if (npc.type == NPCID.TruffleWorm && !close && TruffleHook(p, npc)) return true;

			if (!close && !jump && !chase)
			{
				_stuck = _jumpHold = 0;
				AxisLock.Release(Owner);
				Approach(npc);
				return false;
			}
			if (OwnsNavigation) { NavRunner.Cancel(); return false; }

			if (!AxisLock.Take(Owner, Ax.Move | Ax.Jump | Ax.Use, () => IsRunning)) return false;
			if (jump) p.controlJump = true;
			else Steer(p, ax);
			if (close && p.itemAnimation == 0 && p.itemTime == 0)
			{
				int slot = PlaceAction.HomeSlot(net);
				if (slot < 0) { Finish("failed", "no_bug_net"); return false; }
				if (_previousSlot < 0) _previousSlot = p.selectedItem;
				_swingSlot = slot;
				p.selectedItem = slot;
				if (ax != 0f) p.direction = ax > 0f ? 1 : -1;
				Cursor.AimPx(p.Center.X + ax, p.Center.Y + ay);
				p.controlUseItem = true;
				_attempts++;
			}
			return true;
		}

		// 【近了就自己追,不交给导航】。导航每秒重规划一次,每次都刹车重起步,蚱蜢一跳就白走,
		// 追 12 秒也够不着(1103 实测两只蚱蜢都超时)。同一高度、看得见、中间一路有地没有水时,
		// 直接按左右键贴过去;别的情况(隔着坑、高低差大、贴水)还交给导航
		const float ChasePx = 12 * 16f, ChaseRisePx = 3 * 16f, ChaseDropPx = 3 * 16f;
		const float StopPx = 6f, LeadShare = 0.4f, MaxLeadTicks = 12f;
		const int StuckTicks = 4, JumpHoldTicks = 12;
		static int _stuck, _jumpHold;

		static bool CanChase(Player p, NPC npc, float dx, float dy)
		{
			if (MathF.Abs(dx) > ChasePx || dy < -ChaseRisePx || dy > ChaseDropPx || p.wet) return false;
			int dir = dx >= 0f ? 1 : -1;
			int x0 = (int)(p.Center.X / 16f), x1 = (int)(npc.Center.X / 16f), ground = (int)(p.Bottom.Y / 16f);
			for (int x = x0; x != x1 + dir; x += dir)
			{
				bool floor = false;
				// 上下两格以内有地就走得过去:一格坎原版自己迈,两格跳,往下掉两格不疼
				for (int y = ground - 3; y <= ground + 2; y++)
				{
					if (!Predicates.InBounds(x, y) || Predicates.IsAnyLiquid(x, y)) return false;
					if (y >= ground - 2 && Predicates.IsGround(x, y)) floor = true;
				}
				if (!floor) return false;
			}
			return true;
		}

		// 往估的落点走,到了就松手。按着键却不动就是有坎,跳一下(按住几帧才跳得高,松开才能再跳)
		static void Steer(Player p, float ax)
		{
			if (_jumpHold > 0) { _jumpHold--; p.controlJump = true; }
			if (MathF.Abs(ax) <= StopPx) { _stuck = 0; return; }
			if (ax > 0f) p.controlRight = true; else p.controlLeft = true;
			_stuck = p.velocity.Y == 0f && MathF.Abs(p.velocity.X) < 0.3f ? _stuck + 1 : 0;
			if (_stuck > StuckTicks && _jumpHold == 0 && p.releaseJump)
			{
				_jumpHold = JumpHoldTicks;
				_stuck = 0;
				p.controlJump = true;
			}
		}

		static void Approach(NPC npc)
		{
			var point = new TilePos((int)(npc.Center.X / 16f), (int)((npc.Bottom.Y - 1) / 16f));
			if (Main.GameUpdateCount < _nextPlan) return;
			if (_navId != 0 && point == _navTarget)
			{
				if (!OwnsNavigation) Abandon("unreachable");
				return;
			}
			_nextPlan = Main.GameUpdateCount + ReplanTicks;
			_navTarget = point;
			_attempts = 0;
			_navId = NavRunner.ReserveId();
			NavRunner.Go(_navId, new NearestStand(point, 5), noDig: true);
		}

		// 【松露虫用钩爪抓】(主播 11-10:"抓松露虫可以用钩爪到附近然后快速抓获")。原版 aiStyle 66(IL 核对):
		// 有玩家进到它 160px(10 格)以内就每帧 ai[1]+1,数到 90(1.5 秒)变成 375 钻地跑掉。走过去的路上就进了 10 格,
		// 还没追到它就钻了(11-10 实测追 15 秒报 unreachable)。看得见、在钩爪射程里就把钩子打到它脚下那格地上,
		// 失谐钩爪挂上即瞬移到旁边,接着原来"够得着就挥网"那段。钩子飞着时原地等,最多 HookWaitTicks 帧
		const int HookWaitTicks = 40, HookTriesMax = 4;
		static uint _truffleHookAt;
		static int _truffleHookTries;

		static bool TruffleHook(Player p, NPC npc)
		{
			uint now = Main.GameUpdateCount;
			bool flying = _truffleHookAt != 0 && now - _truffleHookAt < HookWaitTicks;
			if (flying && p.grapCount == 0)
			{
				// 钩子还在飞:别动、别再按
				if (OwnsNavigation) NavRunner.Cancel();
				if (!AxisLock.Take(Owner, Ax.Move | Ax.Jump | Ax.Use, () => IsRunning)) return false;
				return true;
			}
			if (_truffleHookTries >= HookTriesMax) return false;
			float range = JevariaCombat.GameMovement.HookRange(p);
			if (range <= 0f) return false;
			int ax = (int)(npc.Center.X / 16f), ay = (int)((npc.Bottom.Y + 2f) / 16f);
			if (!WorldGen.InWorld(ax, ay, 2)) return false;
			Tile t = Main.tile[ax, ay];
			if (!t.HasTile || t.IsActuated || !Main.tileSolid[t.TileType]) return false;
			var anchor = new Vector2(ax * 16f + 8f, ay * 16f + 2f);
			float dist = Vector2.Distance(p.Center, anchor);
			if (dist <= 3f * 16f || dist > range - 8f) return false;
			if (!Collision.CanHitLine(p.position, p.width, p.height, anchor - new Vector2(1f, 4f), 2, 2)) return false;
			if (OwnsNavigation) NavRunner.Cancel();
			if (!AxisLock.Take(Owner, Ax.Move | Ax.Jump | Ax.Use, () => IsRunning)) return false;
			if (p.grapCount > 0) p.RemoveAllGrapplingHooks();
			Cursor.AimPx(anchor.X, anchor.Y);
			p.releaseHook = true;
			p.controlHook = true;
			_truffleHookAt = now;
			_truffleHookTries++;
			DiagLog.Write($"[bug] 钩爪扑松露虫 挂点({ax},{ay}) 离{dist / 16f:0.0}格 第{_truffleHookTries}次 虫警觉计数{npc.ai[1]:0}/90");
			return true;
		}

		static void Abandon(string reason)
		{
			if (_patrol != null && reason != "timeout") { BackToPatrol(reason == "unreachable" ? "走不过去" : reason); return; }
			if (_target?.active == true) Skip[_target] = Main.GameUpdateCount + SkipTicks;
			Finish(_caught > 0 ? "done" : "failed", reason);
		}

		static bool PlayerInput(Player p) => p.controlLeft || p.controlRight || p.controlUp || p.controlDown
			|| p.controlJump || p.controlUseItem || p.controlUseTile || p.controlHook || p.controlMount;

		// 【网还在挥就不换手】。原版动画没挥完时改 selectedItem,剩下的动画会算到新换上的那件头上:
		// 换回去的是世界魔镜,它就被"举"起来,举到一半存档换世界。11-06 测试世界实测:开商店时捕虫让开,
		// 那一帧把手换回 0 号格的世界魔镜,45 帧后换到了 Deepseek7.1。所以挥着的时候只记下,挥完再换回去
		static int _restoreFrom = -1, _restoreTo = -1;

		static void RestoreHand(Player player, int from, int to)
		{
			if (player == null || to < 0 || player.selectedItem != from) return;
			if (player.itemAnimation > 0) { _restoreFrom = from; _restoreTo = to; return; }
			player.selectedItem = to;
		}

		internal static void BeforeWork(Player player)
		{
			if (_restoreTo >= 0 && player.itemAnimation == 0)
			{
				// 期间别人换过手(打架换武器之类)就不动了
				if (player.selectedItem == _restoreFrom) player.selectedItem = _restoreTo;
				_restoreFrom = _restoreTo = -1;
			}
			if (_passingNet == null) return;
			// The native swing keeps animating without input. Release Use before combat and other work run.
			AxisLock.Release(Owner);
			if (!Enabled || Manual.On || player.dead || player.itemAnimation == 0
				|| player.selectedItem != _passingSlot || LootPickup.FoeNear(player))
				EndPassing(player);
		}

		static void EndPassing(Player player)
		{
			if (_passingNet == null) return;
			if (player != null && ReferenceEquals(player.HeldItem, _passingNet))
				RestoreHand(player, _passingSlot, _passingPrevious);
			_passingNet = null;
			_passingPrevious = _passingSlot = -1;
			AxisLock.Release(Owner);
		}

		internal static void CatchInPassing(Player player)
		{
			if (!Enabled || Manual.On || IsRunning || _passingNet != null || InventoryUi.HumanHandling(player)
				|| Main.GameUpdateCount % 3 != 0 || player.controlUseItem || player.itemAnimation != 0
				|| player.itemTime != 0 || Combat.HoldsHand || LootPickup.FoeNear(player) || BaitCount() >= BaitCap) return;
			int net = FindNet(player);
			if (net < 0 || Pick(player, net, 3, true, passing: true) is not { } target
				|| !AxisLock.Take(Owner, Ax.Use, () => _passingNet != null)) return;

			_passingPrevious = player.selectedItem;
			_passingSlot = PlaceAction.HomeSlot(net);
			_passingNet = player.inventory[_passingSlot];
			player.selectedItem = _passingSlot;
			if (!player.controlLeft && !player.controlRight)
				player.direction = target.Center.X >= player.Center.X ? 1 : -1;
			Cursor.AimPx(target.Center.X, target.Center.Y);
			player.controlUseItem = true;
			DiagLog.Write($"[bug] passing swing {target.TypeName} dx={target.Center.X - player.Center.X:0.0} vx={player.velocity.X:0.0}");
		}

		static int FindNet(Player p)
		{
			int normal = -1;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var item = p.inventory[i];
				if (item == null || item.IsAir || !ItemID.Sets.CatchingTool[item.type]) continue;
				if (ItemID.Sets.LavaproofCatchingTool[item.type]) return i;
				if (normal < 0) normal = i;
			}
			return normal;
		}

		static bool Catchable(Player p, NPC npc, int net, bool auto) => CatchableKind(p, npc, net, auto) is { } item && p.ItemSpace(item).CanTakeItem;

		// 不看背包装不装得下:能抓就返回抓到会得的那件物品
		static Item CatchableKind(Player p, NPC npc, int net, bool auto)
		{
			if (npc == null || !npc.active || npc.catchItem <= 0) return null;
			if (!auto && _only > 0 && npc.type != _only) return null;
			if (ItemID.Sets.IsLavaBait[npc.catchItem] && !ItemID.Sets.LavaproofCatchingTool[p.inventory[net].type]) return null;
			return TargetItem(npc, auto);
		}

		// 最近一次手动 Pick 里"能抓、在圈里,只是背包装不下"的只数
		static int _fullBlocked;

		// 点名 only 的那种不管能不能当鱼饵都抓:七彩草蛉(661,抓到是 4961 召唤光之女皇)鱼饵力是 0,以前被这里滤掉
		static bool Named(NPC npc, bool auto) => !auto && _only > 0 && npc.type == _only;

		static Item TargetItem(NPC npc, bool auto) => npc.catchItem > 0
			&& ContentSamples.ItemsByType.TryGetValue(npc.catchItem, out var item)
			&& (item.bait > 0 || auto && npc.type == NPCID.Stinkbug || Named(npc, auto)) ? item : null;

		static NPC Pick(Player p, int net, int radius, bool auto, bool passing = false)
		{
			NPC best = null;
			float reach = passing ? MathF.Min(SwingPx, _autoRadius * 16f) : radius * 16f;
			// 有开抓点时离人最远可到 2 倍半径(圈的另一头),是否在圈里由上面开抓点那条管
			if (!auto && !passing && _anchor != null) reach *= 2f;
			float bestDist = reach * reach;
			if (!auto && !passing) _fullBlocked = 0;
			foreach (var npc in Main.npc)
			{
				if (Skip.ContainsKey(npc) || CatchableKind(p, npc, net, auto) is not { } kind) continue;
				bool fits = p.ItemSpace(kind).CanTakeItem;
				// 【手动抓饵不跑出圈】(11-13 联机直播:在沙漠中间 radius 90 开抓,一只接一只按人现在的位置挑,最后跑到 2592 列森林)。
				// 半径从开抓那一点量,不是从人现在的位置
				if (!auto && !passing && _anchor is { } a)
				{
					float ax0 = npc.Center.X - a.X, ay0 = npc.Center.Y - a.Y;
					if (ax0 * ax0 + ay0 * ay0 > radius * 16f * radius * 16f) continue;
				}
				if (!fits)
				{
					if (!auto && !passing)
					{
						float fx = npc.Center.X - p.Center.X, fy = npc.Center.Y - p.Center.Y;
						if (fx * fx + fy * fy < reach * reach) _fullBlocked++;
					}
					continue;
				}
				float dx = npc.Center.X - p.Center.X, dy = npc.Center.Y - p.Center.Y;
				if (passing)
				{
					int direction = p.controlLeft ? -1 : p.controlRight ? 1 : p.direction;
					float scan = _autoRadius * 16f;
					if (dx * dx + dy * dy > scan * scan || dx * direction < 0f
						|| !Collision.CanHitLine(p.position, p.width, p.height, npc.position, npc.width, npc.height))
						continue;
					// The net hits during the swing. Aim for where the player and critter will be then.
					float closing = Math.Clamp((p.velocity.X - npc.velocity.X) * direction, 0f, 14f);
					float lead = MathF.Min(p.inventory[net].useAnimation * 0.65f, 20f) * closing;
					dx = MathF.Max(0f, MathF.Abs(dx) - lead);
				}
				float dist = dx * dx + dy * dy;
				if (dist >= bestDist) continue;
				bestDist = dist;
				best = npc;
			}
			return best;
		}

		public static void OnCatch(Player player, NPC npc, Item item, bool failed)
		{
			if (failed || player != Main.LocalPlayer || !ItemID.Sets.CatchingTool[item.type]) return;
			if (_passingNet != null && ReferenceEquals(item, _passingNet) && TargetItem(npc, true) != null)
			{
				_autoCaught++;
				DiagLog.Write($"[bug] caught in passing {npc.TypeName}");
				return;
			}
			if (!IsRunning || !AxisLock.Has(Owner, Ax.Use) || TargetItem(npc, _autoRun) == null) return;
			_caught++;
			if (_autoRun) _autoCaught++;
			DiagLog.Write($"[bug] caught {npc.TypeName}");
		}

		public static int BaitCount()
		{
			var p = Main.LocalPlayer;
			return p == null ? 0 : p.inventory.Take(58).Where(it => it != null && !it.IsAir && it.bait > 0).Sum(it => it.stack);
		}

		public static string StatusJson() => System.Text.Json.JsonSerializer.Serialize(new
		{
			ok = true, on = Enabled, radius = _autoRadius, running = IsRunning,
			outcome = Outcome, done = Outcome == "done", caught = _caught, auto_caught = _autoCaught,
			bait = BaitCount(), bait_cap = BaitCap, reason = Reason, detail = Detail, target = _target?.TypeName, passing = _passingNet != null,
			patrolling = Patrolling, patrol_to = _patrol != null && IsRunning ? new[] { _patrol[_patrolIdx].X, _patrol[_patrolIdx].Y } : null, patrol_legs = _patrol != null ? _patrolLegs : 0
		});
	}

	public sealed class BugCatchWorld : ModSystem
	{
		public override void OnWorldUnload() => BugCatch.Stop("world_unloaded");
	}
}
