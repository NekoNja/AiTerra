using System.Collections.Generic;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 砸暗影珠/猩红之心的整套流程(11-22 重写,主播:"炸猩红/腐化的代码问题太多")。/smash_orb 和 /bomb_orb 都走这里。
	//
	// 每一轮先看【只挖得动的方块能不能挖到贴着心的地方】(从人开始泛洪,空气、平台、身上镐挖得动的格算通):
	//   能 → 走到心旁边一个不隔墙的站位(寻路自己挖土),站好了再换锤子砸,掉落捡回来。
	//        不隔墙砸(主播 11-22:"优先让人物走到心脏处,别隔墙砸心脏,会导致部分时候掉落物捡不到");
	//   不能 → 心被挖不动的猩红石/黑檀石包着。泛洪碰到的挖不动的格里挑离心最近的那一格当"墙",
	//          走到手够得着它的地方把炸弹贴上去,顺着来时的路跑到炸不到的地方,炸完再看一轮。
	// 挖得过去时用锤子砸(不费炸弹),所以开工前查锤子。炸到心旁边时爆炸也会把心炸掉,
	// 和锤子砸一样算数、掉东西(11-22 实测;以前说"12 颗贴着炸不掉"是炸弹根本没落到心旁边),那样就直接去捡掉落。
	//
	// 以前的毛病(11-13/11-14 直播日志):
	//  1. 砸心不会自己改用炸弹,心被包着时寻路每格规划 100 帧报 map_incomplete,4 格轮着试完才失败;
	//  2. 炸心只在现成的空地里找站位(不挖土),人离得远时站位在 40 多格外 → no_throw_solution「珠子42格外」;
	//  3. "够得着"按直线 5 格算,隔着挖不动的墙也算,报「墙开了,扔了0颗」转去砸,然后砸不到;
	//  4. 没锤子炸到最后才说;只认粘性炸弹;手被战斗占着 2 秒就报 throw_timeout。
	public static class OrbBomb
	{
		enum Ph { Idle, Plan, Travel, Hop, Settle, Approach, Walk, Throw, Run, Wait, DropWait, Smash, Pad, Done }

		const string Owner = "orbbomb";
		const int MaxBombs = 30;   // 11-22:被一大片黑檀石包着时要一路炸过去,12 颗不够
		// 泛洪范围:人和心围起来的框再往外这么多格
		const int BoxMargin = 40;
		const int MaxFloodCells = 300000;
		// 心旁边的站位最多试几个
		const int MaxStandTries = 3;   // 一个站位规划超时就是 12 秒,同一个洞里的站位多半一样走不到
		static readonly HashSet<(int, int)> _badStands = new();
		static (int x, int y) _stand;
		static int _standTries, _wallStands;
		// 炸不成的墙格(站不过去/扔不到),下一轮换离心第二近的
		static readonly HashSet<(int, int)> _badWalls = new();
		const int MaxBadWalls = 8;   // 连着这么多格墙炸不成(站不过去/扔不到)才认输;炸开一格就从头数
		static int _wallFails;
		// 按原版手长走到要炸的那格旁边再扔(11-22 实测"手长减 2"规划 12 秒超时,按原版手长 2 帧就出来;弧线照样算,5 格内粘得上)
		const float ThrowMaxCells = 13f;
		// 炸弹爆炸半径 + 这么多格才算跑开
		const int SafeExtra = 5;
		const int WaitTicks = 300;
		const int SettleTicks = 30;
		// 手被战斗占着就一直等,最多 10 秒(以前 2 秒就报 throw_timeout)
		const int ThrowTimeoutTicks = 600;
		// 同一格墙连着炸几次没开就认输
		const int MaxMisses = 2;   // 同一格墙连着这么多颗没炸开就换一格
		const int MaxSmashFails = 2;

		// 只用粘性炸弹(主播 11-22:"我希望还是用粘性炸弹吧")。普通炸弹实测会弹会滚,顺着坡滚到下面洞里,11 颗一颗没落在墙上;
		// 炸药半径 7 也会弹。表留着是为了以后要加别的粘性的(半径不同,跑开的距离跟着变)
		// internal:寻路炸路(NavBlast,11-22)也用这一套工具函数(Bombs/BombIndex/PickStand/Aim/PickRetreat/FallbackRetreat/HardAround/OwnBombs/BombInAir/Explodable/ClearLine)
		internal static readonly (int item, int proj, int radius)[] Bombs =
		{
			(ItemID.StickyBomb, ProjectileID.StickyBomb, 4),
			// 粘性雷管也用(主播 11-22),半径 7,跑开要 12 格。粘性炸弹先用,用完了才用雷管
			(ItemID.StickyDynamite, ProjectileID.StickyDynamite, 7),
		};

		static Ph _ph = Ph.Idle;
		static (int x, int y) _orb;                 // 心的左上角
		static bool _heart;
		static (int x, int y) _wall;                // 这一轮要炸的格
		static int _walkWait;
		static int _thrown, _frames, _before, _misses, _smashFails, _walkTries, _bombIdx, _hpBefore, _selfDamage, _hurtBombs;
		static int _maxBombs = MaxBombs;
		static int _orbsBefore = -1;                // 单机:砸之前这个世界已经砸了几颗(第 3 颗出 boss)。联机客户端拿不到
		static bool _forceBomb, _smashStarted, _bombKilled, _paused;
		static BombThrow _throw;
		static Nav.Core.TilePos? _retreat;
		static readonly List<(int x, int y)> _crumbs = new();
		static string _note = "", _roomNote = "";

		public static string Outcome = "idle";
		public static string Reason = "";
		// /bomb_orb 那条事件通道:只有 /bomb_orb 发的单才动它(/smash_orb 发的单走 harvest 通道)
		public static string BombOutcome = "idle";
		public static string BombReason = "";
		// 这一单是 /smash_orb 发的:/harvest_status 和 harvest 事件报这里的结果。别的采集单开工(Harvest.Begin)就清掉
		public static bool ViaSmash;
		// 正在从这里调 Harvest.StartOrb(Begin 别清 ViaSmash)
		public static bool InnerStart;
		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;

		public static bool Start(int? x, int? y, int radius, out string why, bool viaSmash = false, int maxBombs = MaxBombs)
		{
			if (IsRunning) { why = "already_running"; return false; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (Harvest.HammerSlotOf(p) < 0)
			{
				why = "no_hammer: 背包里没有锤子。暗影珠/猩红之心只能用锤子砸(镐和炸弹都砸不掉);木锤 = 8 个木头在工作台做";
				return false;
			}
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			var seed = x.HasValue && y.HasValue ? Harvest.NearestOrb(x.Value, y.Value, 2) : Harvest.NearestOrb(cx, cy, radius);
			// 联机客户端只知道附近加载过的地图,远处给了坐标的心看不见:先接单走过去,到了再认(_orbUnknown,见 Plan)
			bool unknown = false;
			if (seed == null && x.HasValue && y.HasValue && Main.netMode == NetmodeID.MultiplayerClient
				&& System.Math.Max(System.Math.Abs(cx - x.Value), System.Math.Abs(cy - y.Value)) > TravelCells)
			{ seed = (x.Value, y.Value); unknown = true; }
			if (seed == null)
			{
				why = x.HasValue ? $"no_orb_nearby: ({x},{y}) 附近 2 格没有暗影珠/猩红之心" : $"no_orb_nearby: {radius} 格内没有暗影珠/猩红之心,用 /find kind=orb 找";
				return false;
			}
			var orb = unknown ? seed.Value : TopLeft(seed.Value);
			// 心被包着又没炸弹:开工前就说,别走一大圈再报
			(int x, int y)? wall = null; int flood = 0;
			bool farAway = unknown || System.Math.Max(System.Math.Abs(cx - orb.x), System.Math.Abs(cy - orb.y)) > TravelCells;
			bool reach = farAway || Analyze(p, orb, out wall, out flood);
			if (!reach && BombIndex(p) < 0)
			{
				why = $"no_bombs: {Name(orb)}({orb.x},{orb.y})被挖不动的{WallName(wall)}包着(身上最好的镐力 {BestPick(p)},黑檀石/猩红石要 65),"
					+ $"得用粘性炸弹或粘性雷管开墙,身上都没有。{(p.CountItem(ItemID.Bomb) > 0 ? $"身上有 {p.CountItem(ItemID.Bomb)} 颗普通炸弹,普通炸弹会弹会滚不用;" : "")}炸弹+凝胶在工作台做粘性炸弹,爆破专家卖炸弹";
				return false;
			}

			RecedingNav.Stop();
			Harvest.Stop();
			_orb = orb;
			_heart = Main.tile[orb.x, orb.y].TileFrameX >= 36;
			_orbUnknown = unknown;
			_thrown = _misses = _smashFails = _walkTries = _selfDamage = _hurtBombs = 0;
			_maxBombs = System.Math.Clamp(maxBombs, 1, 32);
			_throw = null; _retreat = null; _forceBomb = false; _smashStarted = false; _bombKilled = false; _traveled = false; _paused = false; _travelTries = 0; _prevSlot = -1; _wallFails = 0; _sealedRetries = 0; _unstick = _unsticks = 0; _travels = _heldFrames = _heldTotal = 0; _wetBombTried = false; _tunnelNoted = false; _breath = false; _breaths = _farBreaths = 0; _unknownTries = 0; _avoidWet = false; _hops = _hopFails = 0; _hopAhead = HopAhead; _noHop = false; _note = ""; _roomNote = "";
			_orbsBefore = Main.netMode == NetmodeID.SinglePlayer ? WorldGen.shadowOrbCount : -1;
			_padTries = 0; _floating = false; _padCells.Clear(); _padNote = ""; _padPlacing = false;
			_badStands.Clear();
			_badWalls.Clear();
			_standTries = 0;
			_crumbs.Clear();
			_crumbs.Add(((int)(p.position.X / 16f), NavSnapshot.FeetRowOf(p)));
			ViaSmash = viaSmash;
			Outcome = "running";
			Reason = "";
			if (!viaSmash) { BombOutcome = "running"; BombReason = ""; }
			DiagLog.Write($"[orbbomb] 开工 {Name(orb)}({orb.x},{orb.y}) 从({cx},{cy}) {(reach ? "挖得过去" : $"被{WallName(wall)}包着,要炸")} 泛洪{flood}格"
				+ $"{(viaSmash ? " (smash_orb 发的)" : "")}{(_orbsBefore >= 0 ? $" 本世界已砸{_orbsBefore}颗{(_orbsBefore == 2 ? ",这颗砸了出 boss" : "")}" : "")}");
			_ph = Ph.Plan;
			why = "";
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			// 氧气保护接管(水下快没气,它上浮换气再 Halt.All):和寻路一样只暂停,换完气重新看一轮接着干。
			// 11-22 换存档实测:炸开的坑灌满水,站在水里扔,憋不住气被全停,这一单就算失败了
			if (OxygenRescue.Active && !Manual.On)
			{
				if (_ph == Ph.Smash) Harvest.Stop(why);
				AxisLock.Release(Owner);
				// 离心 80 格以外被救的是赶路时寻路自己掉进水里(11-22 联机实测:西边大湖,救了 6 次人还在 199 格外),不算"心那边有水",单独计
				var lp = Main.LocalPlayer;
				int farNow = lp == null ? 0 : System.Math.Max(System.Math.Abs((int)(lp.Center.X / 16f) - _orb.x), System.Math.Abs((int)(lp.Center.Y / 16f) - _orb.y));
				if (farNow > TravelCells) { if (++_farBreaths > 15) { Finish("failed", "赶路时一直掉进水里(氧气保护救了 15 次),走不到心附近"); return; } }
				else if (++_breaths > 6) { Finish("failed", "水下憋不住气被氧气保护叫停了 6 次:心那边泡在水里,人下不去"); return; }
				else _avoidWet = true;   // 心附近救过一次以后这一单不再主动下水
				_breath = true;
				DiagLog.Write("[orbbomb] 氧气保护在上浮换气,炸心先暂停,换完气接着干");
				return;
			}
			if (_ph is Ph.Walk or Ph.Run or Ph.Approach or Ph.Travel or Ph.Hop or Ph.Pad) RecedingNav.Stop();
			if (_ph == Ph.Pad && PlaceAction.IsRunning) PlaceAction.Stop();
			if (_ph == Ph.Smash) Harvest.Stop(why);
			Finish("stopped", why);
		}

		static bool _breath, _orbUnknown, _avoidWet;
		static int _unknownTries;
		static int _breaths, _farBreaths;

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome;
			Reason = reason;
			if (!ViaSmash) { BombOutcome = outcome; BombReason = reason; }
			_ph = Ph.Done;
			AxisLock.Release(Owner);
			DiagLog.Write($"[orbbomb] 结束 {outcome} {reason} 扔了{_thrown}颗{(_selfDamage > 0 ? $" 炸到自己{_hurtBombs}次共{_selfDamage}血" : "")}");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			// 氧气保护在接管:等它换完气(人可能被魔镜传回家,那样就重新赶路)
			if (_breath) { if (OxygenRescue.Active) return; _breath = false; _traveled = false; _travels = FarFromOrb(p) > 400 ? 0 : 99;   // 赶路掉进水里被救过:别再让寻路走那条长路(11-22 实测同一条游深水的路循环 6 次),改分段走;被魔镜送回家(400 格外)才重新赶路
				 DiagLog.Write("[orbbomb] 换完气了,接着干"); _ph = Ph.Plan; return; }
			Crumb(p);
			// 正在挪(起不了步时往外挪几步、跳一下),挪完重新看一轮
			if (_unstick > 0)
			{
				// 移动键要先拿 AxisLock(直接写 controlLeft 会被后面的人盖掉,11-22 实测挪了 4 次人没动)
				_unstick--;
				if (AxisLock.Take(Owner, Ax.Move | Ax.Jump, () => _unstick > 0))
				{
					p.controlLeft = _unstickDir < 0;
					p.controlRight = _unstickDir > 0;
					p.controlJump = _unstick > 14;
				}
				if (_unstick == 0)
				{
					AxisLock.Release(Owner);
					DiagLog.Write($"[orbbomb] 挪完 脚在({(int)(p.position.X / 16f)},{NavSnapshot.FeetRowOf(p)})");
					_traveled = false; _ph = Ph.Plan;
				}
				return;
			}
			// 打完特殊怪捡掉落(FightLoot/LootSweep)、boss 在场时原地等,别另发寻路跟它抢(11-22 实测:砸第 3 颗召出世界吞噬者,
			// 打死后捡掉落下水,这边同时又发去炸墙的寻路,两边来回抢)。炸弹已经扔出去(Run/Wait)照常跑开、等炸
			if (_ph is not (Ph.Run or Ph.Wait or Ph.Smash) && (FightLoot.Active || LootSweep.IsRunning || FightBreak.BossInPlay(p)))
			{
				if (_ph is Ph.Walk or Ph.Approach or Ph.Travel or Ph.Hop or Ph.Pad && !RecedingNav.Active && !_paused) { _paused = true; DiagLog.Write("[orbbomb] boss 在场/在捡掉落,等一等"); }
				return;
			}
			if (_paused)
			{
				_paused = false;
				// 等的时候寻路被打怪那边接管/作废了:重新看一轮
				if (_ph is Ph.Walk or Ph.Approach or Ph.Travel or Ph.Hop && !RecedingNav.Active) { _ph = Ph.Plan; return; }
			}

			switch (_ph)
			{
				case Ph.Plan: Plan(p); return;
				case Ph.Settle: if (--_walkWait <= 0) _ph = Ph.Plan; return;
				case Ph.Hop: Hopped(p); return;
				case Ph.DropWait: DropWaited(p); return;
				case Ph.Travel:
					// 赶路按距离限时(至少 90 秒,每格 0.25 秒;11-22 实测一次赶路重算了十几分钟),到点就改沿泛洪的路分段走
					if (RecedingNav.Active) { if (++_navTicks <= _travelCap) return; RecedingNav.Stop(); DiagLog.Write($"[orbbomb] 赶路 {_travelCap / 60} 秒还没到,改沿泛洪的路分段走"); }
					_navTicks = 0;
					if (_walkWait > 0) { if (--_walkWait == 0) RecedingNav.Start(_orb.x, _orb.y, RecedingNav.Mode.Reach, 0, resumable: true); return; }
					// 起不了步(bad_start):挪一挪再走(见 TryUnstick)
					if (BadStart() && TryUnstick(p)) return;
					_ph = Ph.Plan;
					return;
				case Ph.Walk: Walked(p); return;
				case Ph.Throw: Throw(p); return;
				case Ph.Run:
					RestoreHand(p);
					if (RecedingNav.Active) return;
					float off = Vector2.Distance(p.Center / 16f, new Vector2(_throw.HitX + 0.5f, _throw.HitY + 0.5f));
					if (off < Bombs[_bombIdx].radius + 1) DiagLog.Write($"[orbbomb] 没跑开:离落点只有 {off:0.0} 格 {RecedingNav.LastStop}");
					_ph = Ph.Wait;
					_frames = 0;
					return;
				case Ph.Wait:
					if (BombInAir() && _frames < WaitTicks) { _frames++; return; }
					if (++_frames < SettleTicks) return;
					Exploded(p);
					return;
				case Ph.Approach: Approached(p); return;
				case Ph.Smash: Smashed(p); return;
				case Ph.Pad: Padded(p); return;
			}
		}

		// ============ 每一轮:看挖不挖得过去 ============
		// 离心这么远就先走到附近再判断:泛洪一次只看人和心围起来的框,几百上千格外看不到心旁边,挑出来的"墙"在人身边,炸了没用
		// (11-22 实测:人在 563 列、心在 5684 列,连换 5 格 739 列的猩红石报失败)
		const int TravelCells = 80;
		static bool _traveled; static int _travels, _heldFrames, _heldTotal, _travelCap = 90 * 60; static bool _wetBombTried, _tunnelNoted, _reachMode, _reachTried;
		static int _travelTries, _prevSlot = -1, _sealedRetries;

		// 【起不了步时挪一挪】(11-22 换存档实测:打完世界吞噬者人站在斜坡黑檀石边上,身子框压着那格斜坡一点点,
		// 原版允许这样站,寻路不认,bad_start 一步都规划不出来;以前"等一会再走"人不动,再走还是一样,连着 4 颗都报失败)。
		// 身子压着哪边的实心格就往另一边走几步、跳一下;两边都压着/都没压着就朝心那边,下一次换个方向。最多 4 次
		static int _unstick, _unstickDir, _unsticks;
		static bool BadStart() => (RecedingNav.LastStop ?? "").Contains("bad_start") || (RecedingNav.LastDetail ?? "").Contains("bad_start");
		static bool TryUnstick(Player p)
		{
			if (_unsticks >= 4) return false;
			_unsticks++;
			int c0 = (int)(p.position.X / 16f), c1 = (int)((p.position.X + p.width - 1f) / 16f);
			int r0 = (int)(p.position.Y / 16f), r1 = (int)((p.position.Y + p.height - 1f) / 16f);
			bool left = false, right = false;
			for (int y = r0; y <= r1; y++) { if (Predicates.IsSolid(c0, y)) left = true; if (Predicates.IsSolid(c1, y)) right = true; }
			_unstickDir = left && !right ? 1 : right && !left ? -1 : (_orb.x * 16f + 16f > p.Center.X ? 1 : -1);
			if (_unsticks % 2 == 0) _unstickDir = -_unstickDir;
			_unstick = 24;
			RecedingNav.Stop();
			DiagLog.Write($"[orbbomb] 起不了步(bad_start),往{(_unstickDir > 0 ? "右" : "左")}挪一挪再走(第{_unsticks}次)");
			return true;
		}

		static void Plan(Player p)
		{
			int far = System.Math.Max(System.Math.Abs((int)(p.Center.X / 16f) - _orb.x), System.Math.Abs((int)(p.Center.Y / 16f) - _orb.y));
			// 联机开工时看不见的心:走到附近(地图加载了)再认
			if (_orbUnknown && far <= TravelCells)
			{
				var s = Harvest.NearestOrb(_orb.x, _orb.y, 3);
				if (s == null) { Finish("failed", $"no_orb_nearby: 走到 ({_orb.x},{_orb.y}) 附近了,那里没有暗影珠/猩红之心"); return; }
				_orb = TopLeft(s.Value);
				_heart = Main.tile[_orb.x, _orb.y].TileFrameX >= 36;
				_orbUnknown = false;
				DiagLog.Write($"[orbbomb] 到附近了,认出{OrbName}({_orb.x},{_orb.y})");
			}
			if (!_orbUnknown && !OrbPresent()) { Finish("done", "珠子没了(别人砸了?)"); return; }
			// 赶路(11-22 换存档实测:规划超时/没路就报失败,140 格外被黑檀石包着的心走不过去)。
			// 试 3 次还到不了就不报失败,从这里按泛洪一层一层往心那边炸
			// 赶路先试 1 次(400 格以外多试),走不到就交给泛洪找路、分段走(TryHop)
			if (far > TravelCells && (_travels < 1 || far > 400 && _travels < 3))
			{
				_travels++;
				_traveled = true;
				_ph = Ph.Travel;
				_travelCap = System.Math.Max(90 * 60, far * 15); _navTicks = 0;
				DiagLog.Write($"[orbbomb] {OrbName}在 {far} 格外,先走过去(第{_travels}次,最多 {_travelCap / 60} 秒)");
				RecedingNav.Start(_orb.x, _orb.y, RecedingNav.Mode.Reach, 0, resumable: true);
				return;
			}
			if (far > TravelCells && !_tunnelNoted) { _tunnelNoted = true; DiagLog.Write($"[orbbomb] 赶路没走到{OrbName}附近(还有 {far} 格 {RecedingNav.LastStop}),改沿泛洪的路分段走/一层一层炸过去"); }
			bool reach = Analyze(p, _orb, out var wall, out int flood);
			if (TryHop(p)) return;
			// 联机里心还没看见(离得远、地图没加载):只赶路/分段走,别对着看不见的地方挑站位、炸墙
			if (_orbUnknown)
			{
				if (++_unknownTries <= 3) { _noHop = false; _hopFails = 0; _travels = 0; DiagLog.Write($"[orbbomb] 还看不见{OrbName}(离 {far} 格),再赶一次路(第{_unknownTries}次)"); _ph = Ph.Plan; return; }
				Finish("failed", $"走不到心附近:离 ({_orb.x},{_orb.y}) 还有 {far} 格,赶路、分段走都过不去(路上多半是深水) {RecedingNav.LastStop}"); return;
			}
			if (reach && !_forceBomb) { Approach(p); return; }
			// 为了不下水才改成炸的,炸不成就还是下水走过去
			bool wetFallback = reach && _forceBomb && _wetBombTried && (wall == null || Dist(wall.Value, OrbCenterCell) > 8);
			if (wetFallback) { _forceBomb = false; DiagLog.Write("[orbbomb] 心旁边没有能炸的墙,还是下水走过去"); Approach(p); return; }
			if (wall == null)
			{
				// 泛洪只走了几格:人多半还在半空/刚落地,等半秒再看(最多 2 次)
				if (flood < 20 && _sealedRetries < 2) { _sealedRetries++; _walkWait = 30; _ph = Ph.Settle; return; }
				Finish("failed", reach ? "走不到够得着的地方,旁边也没有能炸的墙:" + _note : $"sealed: 泛洪 {flood} 格没找到能炸开的墙(心周围是炸不动的东西?)");
				return;
			}
			// 【12-02 bug 12:悬空的珠子白扔 6 颗粘性炸弹】珠子悬在大空洞中间,缺的是"能站的地方"不是"开墙":
			// 炸离它几格外的墙既造不出落脚点,也炸不到珠子。这时只有墙在爆炸半径内(爆炸能顺带把珠子炸掉)才扔
			if (_forceBomb && _floating)
			{
				int bi = BombIndex(p);
				int rad = bi >= 0 ? Bombs[bi].radius : Bombs[0].radius;
				float od = OrbDist(wall.Value);
				if (od > rad)
				{
					Finish("failed", $"{OrbName}悬在半空、旁边没地方站({_note});离它最近能炸的{WallName(wall)}在 ({wall.Value.x},{wall.Value.y}),"
						+ $"离珠子 {od:0.0} 格,炸弹爆炸半径 {rad} 格炸不到珠子,也炸不出落脚点,没扔炸弹(扔了 {_thrown} 颗)。"
						+ "带平台(木平台)再来,会先在珠子旁边垫一排平台站上去砸;或者用钩爪/绳子挂到珠子旁边手动砸");
					return;
				}
			}
			if (_forceBomb && Dist(wall.Value, OrbCenterCell) > 8)
			{
				Finish("failed", "走不到够得着的地方,挖不动的墙离心太远,炸了也没用:" + _note);
				return;
			}
			_bombIdx = BombIndex(p);
			if (_bombIdx < 0) { Finish("failed", $"no_bombs: 炸弹用完了,扔了{_thrown}颗,{Name(_orb)}还被{WallName(wall)}包着"); return; }
			if (_thrown >= _maxBombs) { Finish("failed", $"bomb_budget: 扔了{_thrown}颗,还没开到够得着{Name(_orb)}"); return; }
			_wall = wall.Value;
			_walkTries = _walkWait = _wallStands = 0;
			_reachTried = false;
			GoWall(p);
		}

		// 去炸墙也要站到【看得见那格墙】的地方(隔 1~3 格,中间不隔方块)。
		// 11-22 实测用 Reach 模式:寻路隔着 4 格土就算够得着,停在自己挖的通道尽头,炸弹只能粘在土上 → no_throw_solution
		static void GoWall(Player p)
		{
			// 可以贴着站(墙常常就是脚下那层地面,隔一格就得隔着地面看它;11-22 实测连换 5 格墙失败)
			// 先找不泡水的站位(3、5、8 格内),都没有才下水(11-22 换存档实测:墙在水池底下,3 格内的站位全在水里,寻路下水规划超时)
			var stand = _reachTried ? null : PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 3, dryOnly: true)
				?? PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 5, dryOnly: true)
				?? PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 8, dryOnly: true)
				?? PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 11, dryOnly: true)   // 坑里灌满水时站在水面上往下扔,别下水(11-22 实测下水憋不住气被防溺水全停)
				?? (_avoidWet ? null : PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 3))
				?? (_avoidWet ? null : PickStand(p, _wall.x, _wall.y, _wall.x, _wall.y, 0, 5));
			_reachMode = false;
			if (stand == null)
			{
				// 竖井侧壁上没有能踩的地方(11-22 换存档实测:墙在裂缝侧壁上,挑悬空站位人直接掉下去卡进斜坡缝)。
				// 交给寻路 Reach 模式去够这格墙(会放绳挂着),到了再看是不是真看得见它,看得见就挂在绳上扔
				if (_reachTried) { WallFailed($"({_wall.x},{_wall.y}) 旁边没有看得见它、能站的地方,挂绳也够不着"); return; }
				_reachTried = true;
				_reachMode = true;
				_ph = Ph.Walk;
				DiagLog.Write($"[orbbomb] 去炸 ({_wall.x},{_wall.y}) {WallName(_wall)} 离心 {Dist(_wall, OrbCenterCell):0.0} 格,旁边没有能踩的地方,让寻路去够它(可能挂绳)");
				RecedingNav.Start(_wall.x, _wall.y, RecedingNav.Mode.Reach, 0);
				return;
			}
			_stand = stand.Value;
			_ph = Ph.Walk;
			DiagLog.Write($"[orbbomb] 去炸 ({_wall.x},{_wall.y}) {WallName(_wall)} 离心 {Dist(_wall, OrbCenterCell):0.0} 格,站({_stand.x},{_stand.y}) 人在({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}) 路 {_path.Count} 步");
			RecedingNav.Start(_stand.x, _stand.y, RecedingNav.Mode.Stand, ignoreWater: NearWet(p));
		}

		// 这格墙炸不成(站不过去/扔不到):拉黑,下一轮挑离心第二近的
		static void WallFailed(string why)
		{
			_badWalls.Add(_wall);
			_unsticks = 0;   // 每格墙各有 4 次挪一挪
			DiagLog.Write($"[orbbomb] 换一格墙:{why}");
			if (++_wallFails >= MaxBadWalls) { Finish("failed", $"连着 {_wallFails} 格墙都炸不成,最后一格:{why}"); return; }
			_ph = Ph.Plan;
		}

		static bool SeesWall(Player p) =>
			Vector2.Distance(p.Center, CellCenter(_wall)) / 16f <= ThrowMaxCells
			&& ClearLine(p.Center.X, p.Center.Y, CellCenter(_wall).X, CellCenter(_wall).Y, (_wall.x, _wall.y, _wall.x, _wall.y));

		// 去站位的寻路最多等 25 秒(11-22 实测远处的站位一次寻路磨 80 多秒才报 budget)
		const int NavCapTicks = 25 * 60;
		static int _navTicks;

		static void Walked(Player p)
		{
			if (RecedingNav.Active) { if (++_navTicks <= NavCapTicks) return; RecedingNav.Stop(); DiagLog.Write("[orbbomb] 去站位走了 25 秒没到,换个站位"); }
			_navTicks = 0;
			if (_walkWait > 0) { if (--_walkWait == 0) RecedingNav.Start(_stand.x, _stand.y, RecedingNav.Mode.Stand, ignoreWater: NearWet(p)); return; }
			if (!SeesWall(p))
			{
				// 起不了步(bad_start):挪一挪再走
				if (BadStart() && TryUnstick(p)) return;
				_badStands.Add(_stand);
				if (_reachMode) { WallFailed($"挂绳够过去也看不见 ({_wall.x},{_wall.y}):{RecedingNav.LastStop}"); return; }
				if (++_wallStands < 2) { GoWall(p); return; }
				WallFailed($"走不到看得见 ({_wall.x},{_wall.y}) 的地方:{RecedingNav.LastStop} {RecedingNav.LastDetail}");
				return;
			}
			_bombIdx = BombIndex(p);
			if (_bombIdx < 0) { Finish("failed", "no_bombs: 炸弹用完了"); return; }
			int slot = PlaceAction.FindSlotById(Bombs[_bombIdx].item);
			_throw = Aim(p, slot);
			if (_throw == null) { WallFailed($"站({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)})扔不出落在 ({_wall.x},{_wall.y}) 旁边的弧线"); return; }
			// 跑不开也照扔(主播 11-22:"现在机动性很好不用担心跑不开,之前直播就是人物没法跑开时就不扔"):
			// 找不到稳妥的退路就跑向来时路上离落点最远的那格,再没有就往背离落点的方向跑
			_retreat = PickRetreat(p);
			_retreatNear = false;
			if (_retreat == null)
			{
				_retreat = FallbackRetreat(p);
				_retreatNear = true;
				DiagLog.Write($"[orbbomb] 没找到离落点 {Safe} 格以上的稳妥退路,照扔,跑去({_retreat.Value.X},{_retreat.Value.Y})");
			}
			_ph = Ph.Throw;
			_frames = 0;
			_before = p.CountItem(Bombs[_bombIdx].item);
			_hardBefore = HardAround(p, _wall, Bombs[_bombIdx].radius + 1);
			_projBefore = OwnBombs();
		}

		// 各个角度都扔一遍(粘性炸弹干空气模型,和 BombAim 一样:实际投速、10 帧后重力 0.2),第一下撞到的格离要炸的格 1.5 格以内才要。
		// 以前用 BombAim.Solve 只认"直线上第一格",人在自己挖的通道里时那一格常是通道顶的土
		// target:要炸的格,不给就是这一轮的 _wall
		internal static BombThrow Aim(Player p, int slot, (int x, int y)? target = null)
		{
			if (slot < 0) return null;
			var aimAt = target ?? _wall;
			float speed = p.inventory[slot].shootSpeed;
			if (!(speed > 0)) return null;
			float sx = p.Center.X, sy = p.Center.Y;
			BombThrow best = null; float bestScore = float.MaxValue;
			for (int degrees = -180; degrees < 180; degrees += 2)
			{
				float angle = degrees * MathHelper.Pi / 180f;
				float vx = (float)System.Math.Cos(angle) * speed, vy = (float)System.Math.Sin(angle) * speed;
				float x = sx, y = sy;
				for (int tick = 0; tick < 180; tick++)
				{
					if (tick >= 10) vy = System.Math.Min(16f, vy + 0.2f);
					x += vx; y += vy;
					int hx = 0, hy = 0; bool hit = false;
					for (int dy = -6; dy <= 6 && !hit; dy += 6)
						for (int dx = -6; dx <= 6; dx += 6)
						{
							hx = (int)System.Math.Floor((x + dx) / 16f); hy = (int)System.Math.Floor((y + dy) / 16f);
							if (Predicates.IsSolid(hx, hy)) { hit = true; break; }
						}
					if (!hit) continue;
					float d = Dist((hx, hy), aimAt);
					float away = Vector2.Distance(new Vector2(x, y), new Vector2(sx, sy));
					float score = d * 100f + tick;
					if (d <= 1.5f && away >= 12f && score < bestScore)
					{
						bestScore = score;
						best = new BombThrow(sx + (float)System.Math.Cos(angle) * 400f, sy + (float)System.Math.Sin(angle) * 400f, hx, hy, tick + 1);
					}
					break;
				}
			}
			return best;
		}

		static int Safe => Bombs[_bombIdx].radius + SafeExtra;

		static bool _retreatNear;
		// 兜底退路:来时路上离落点最远的那格(够不够远都去);没走过路就往背离落点的方向跑
		static Nav.Core.TilePos FallbackRetreat(Player p) => FallbackRetreat(p, _throw, _crumbs, Safe);
		internal static Nav.Core.TilePos FallbackRetreat(Player p, BombThrow thrown, List<(int x, int y)> crumbs, int safe)
		{
			var hit = (thrown.HitX, thrown.HitY);
			(int x, int y)? best = null; float bestD = -1;
			foreach (var c in crumbs)
			{
				float d = Dist(c, hit);
				if (d > bestD) { bestD = d; best = c; }
			}
			int col = (int)(p.position.X / 16f), row = NavSnapshot.FeetRowOf(p);
			if (best != null && bestD > Dist((col, row), hit) + 1f) return new Nav.Core.TilePos(best.Value.x, best.Value.y);
			int away = p.Center.X >= thrown.HitX * 16f + 8f ? 1 : -1;
			return new Nav.Core.TilePos(col + away * (safe + 3), row);
		}

		static int _hardBefore;
		// (c) 周围 r 格内挖不动的实心方块有几格
		internal static int HardAround(Player p, (int x, int y) c, int r)
		{
			int pick = BestPick(p), n = 0;
			for (int x = c.x - r; x <= c.x + r; x++)
				for (int y = c.y - r; y <= c.y + r; y++)
					if (Predicates.InBounds(x, y) && Predicates.IsSolid(x, y) && !Main.tileSolidTop[Main.tile[x, y].TileType] && !DigTable.MineableWith(x, y, pick)) n++;
			return n;
		}

		// 扔完别一直攥着炸弹(11-22 测试:手上留着粘性炸弹,在游戏窗口里点一下就又扔出一颗,炸到自己 64 血)。
		// 等出手动作做完再换(挥到一半换手会触发魔镜),只换回武器/工具
		static void RestoreHand(Player p)
		{
			if (_prevSlot < 0 || p.itemAnimation > 0 || p.itemTime > 0) return;
			var prev = _prevSlot < p.inventory.Length ? p.inventory[_prevSlot] : null;
			var held = p.inventory[p.selectedItem];
			bool holdingBomb = false;
			foreach (var b in Bombs) if (held != null && held.type == b.item) holdingBomb = true;
			if (holdingBomb && prev != null && !prev.IsAir && (prev.damage > 0 || prev.pick > 0 || prev.axe > 0 || prev.hammer > 0) && prev.useStyle != ItemUseStyleID.HoldUp)
				p.selectedItem = _prevSlot;
			_prevSlot = -1;
		}

		// 跑到哪:来时的路上(从最近的往回找)第一个离落点够远的格;没有就左右找一格走得到的
		static Nav.Core.TilePos? PickRetreat(Player p) => PickRetreat(p, _throw, _crumbs, Safe);
		internal static Nav.Core.TilePos? PickRetreat(Player p, BombThrow thrown, List<(int x, int y)> crumbs, int safe)
		{
			var hit = (thrown.HitX, thrown.HitY);
			for (int i = crumbs.Count - 1; i >= 0; i--)
				if (Dist(crumbs[i], hit) >= safe) return new Nav.Core.TilePos(crumbs[i].x, crumbs[i].y);
			return FindRetreat(p, thrown, safe);
		}

		static void Throw(Player p)
		{
			// 珠子已经没了(炸弹/别人砸掉了):不用再扔
			if (!_orbUnknown && !OrbPresent()) { AxisLock.Release(Owner); _bombKilled = _thrown > 0; Pickup(); return; }
			// 【手被战斗占着】(11-22 换存档实测:腐化里一直有噬魂怪,战斗占手 10 秒,以前整单报 throw_timeout)。
			// 拿不到手一秒半就回去重新走位、重新瞄(人多半被打怪拉走了);被怪缠住累计 60 秒才认输
			if (Combat.HoldsHand || !AxisLock.Take(Owner, Ax.Use, () => _ph == Ph.Throw))
			{
				_heldTotal++;
				if (_heldTotal > 3600) { Finish("failed", "被怪缠住:战斗占着手累计 60 秒,一直扔不出炸弹"); return; }
				if (++_heldFrames > 90) { _heldFrames = 0; DiagLog.Write("[orbbomb] 手被战斗占着,打完再重新走位瞄"); _ph = Ph.Plan; }
				return;
			}
			_heldFrames = 0;
			if (++_frames > ThrowTimeoutTicks) { Finish("failed", "throw_timeout: 手是空的,10 秒原版都没消耗炸弹"); return; }

			int item = Bombs[_bombIdx].item;
			// 先认"扔出去了"(11-22 实测:最后一颗粘性炸弹扔出去的下一帧先看到"剩 0 颗",报"炸弹用完了",那一颗没记上,身上的粘性雷管也没轮到)
			// 认"扔出去了":背包少了一颗,或者场上自己的炸弹弹幕多了一颗(11-22 换存档实测:人被自己的粘性炸弹连炸 4 次,背包数却没减,原地一直扔)
			if (p.CountItem(item) < _before || OwnBombs() > _projBefore)
			{
				_thrown++;
				_hpBefore = p.statLife;
				DiagLog.Write($"[orbbomb] 第{_thrown}颗 {Lang.GetItemNameValue(item)} 站({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}) 瞄({_wall.x},{_wall.y}) 预计落({_throw.HitX},{_throw.HitY}) 跑去({_retreat.Value.X},{_retreat.Value.Y})");
				AxisLock.Release(Owner);
				_ph = Ph.Run;
				RecedingNav.Start(_retreat.Value.X, _retreat.Value.Y, _retreatNear ? RecedingNav.Mode.Near : RecedingNav.Mode.Stand, ignoreWater: !_avoidWet);
				return;
			}
			// 扔之前再确认看得见那格墙(11-22 实测:氧气保护用魔镜把人送回家,恢复后没看位置,在出生点扔了一颗)
			if (!SeesWall(p)) { AxisLock.Release(Owner); DiagLog.Write("[orbbomb] 扔之前看不见要炸的墙了(人被挪走了?),重新走位"); _ph = Ph.Plan; return; }
			// 这种用完了:回去重新挑一种(粘性炸弹没了换粘性雷管)
			if (p.CountItem(item) == 0)
			{
				AxisLock.Release(Owner);
				if (BombIndex(p) < 0) Finish("failed", $"no_bombs: 粘性炸弹和粘性雷管都用完了,扔了{_thrown}颗");
				else _ph = Ph.Plan;
				return;
			}
			int slot = PlaceAction.HomeInHotbar(item.ToString());
			if (slot < 0) { Finish("failed", "炸弹拿不到手上"); return; }
			Cursor.AimPx(_throw.AimX, _throw.AimY);
			if (p.selectedItem != slot && _prevSlot < 0) _prevSlot = p.selectedItem;
			p.selectedItem = slot;
			if (p.itemTime == 0 && p.itemAnimation == 0) p.controlUseItem = true;
		}

		static void Exploded(Player p)
		{
			int lost = _hpBefore - p.statLife;
			if (lost > 0) { _selfDamage += lost; _hurtBombs++; DiagLog.Write($"[orbbomb] 炸完掉了 {lost} 血(可能是炸到自己,也可能是怪)"); }
			// 炸开没有:瞄的那格开了,或者它周围挖不动的方块少了(普通炸弹会弹会滚,常常炸开的是旁边几格。
			// 11-22 实测只看瞄的那格,普通炸弹连着 3 颗"没开"就报失败)
			int hard = HardAround(p, _wall, Bombs[_bombIdx].radius + 1);
			bool opened = !Main.tile[_wall.x, _wall.y].HasTile || !Predicates.IsSolid(_wall.x, _wall.y) || hard < _hardBefore;
			_forceBomb = false;
			DiagLog.Write($"[orbbomb] 第{_thrown}颗炸完,({_wall.x},{_wall.y}){(opened ? $"开了(周围挖不动的 {_hardBefore}→{hard})" : $"周围没炸开(第{_misses + 1}次)")}");
			// 炸开一格地形就变了:之前站不过去/扔不到的墙和站位重新算
			if (opened) { _misses = _wallFails = _unsticks = 0; _badWalls.Clear(); _badStands.Clear(); }
			else if (++_misses >= MaxMisses) { _misses = 0; WallFailed($"({_wall.x},{_wall.y}) 连着 {MaxMisses} 颗没炸开(炸弹弹走了/没贴上)"); if (_ph == Ph.Done) return; }
			// 爆炸半径里的心也会被炸掉,和锤子砸一样算数、掉东西(11-22 实测:第 4 颗落在心旁边 2 格,心没了,shadowOrbCount 0→1)。去捡掉落
			if (!_orbUnknown && !OrbPresent()) { _bombKilled = true; DiagLog.Write($"[orbbomb] 炸弹把{OrbName}炸掉了,去捡掉落"); Pickup(); return; }
			_ph = Ph.Plan;
		}

		// 心没了以后等掉落出现再去捡:联机里掉落是服务器生成、发过来的,心消失那一帧还看不到(11-22 联机实测直接报 no_tile)。最多等 1 秒
		const int DropWaitTicks = 60;
		static void Pickup()
		{
			_ph = Ph.DropWait;
			_frames = 0;
		}

		static void DropWaited(Player p)
		{
			bool any = false;
			var c = new Vector2((_orb.x + 1) * 16f, (_orb.y + 1) * 16f);
			for (int i = 0; i < Main.maxItems && !any; i++)
				if (Main.item[i] is { active: true } it && Vector2.Distance(it.Center, c) <= 8 * 16f && !InventoryDrop.RecentlyDropped(it)) any = true;
			if (!any && ++_frames < DropWaitTicks) return;
			_note = "";
			MakeRoom(p);
			_roomNote = _note;
			_ph = Ph.Smash;
			InnerStart = true;
			bool ok;
			string why;
			try { ok = Harvest.StartLoose(_orb.x, _orb.y, out why); if (ok) Harvest.AllowWater(); }
			finally { InnerStart = false; }
			_smashStarted = ok;   // 没东西可捡时别报上一单的"获得"
			if (!ok) Finish("done", DoneNote());
		}

		static string DoneNote()
		{
			string how = _bombKilled ? $"炸弹把{OrbName}炸掉了" : "";
			string boss = _orbsBefore == 2 ? "这是本世界第 3 颗,boss 要来了" : _orbsBefore >= 0 ? $"本世界砸了 {_orbsBefore + 1} 颗" : "";
			string lost = LostDrops();
			string left = lost.Length > 0 ? $"{lost} 没捡上(背包满或走不过去),在 ({_orb.x},{_orb.y}) 附近地上" : "";
			return Join(Join(Join(how, _smashStarted ? Harvest.Reason : ""), Join(boss, left)), _roomNote);
		}

		static string OrbName => _heart ? "猩红之心" : "暗影珠";

		// 心旁边 8 格内还躺在地上的值钱东西(不算方块、钱、心/星、刚为腾格子丢的)
		static string LostDrops()
		{
			var names = new List<string>();
			var c = new Vector2((_orb.x + 1) * 16f, (_orb.y + 1) * 16f);
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it == null || !it.active || it.IsAir || Vector2.Distance(it.Center, c) > 8 * 16f) continue;
				if (it.IsACoin || it.createTile >= 0 && it.rare <= 0 || it.type is ItemID.Heart or ItemID.Star or ItemID.CandyApple or ItemID.CandyCane or ItemID.SoulCake or ItemID.SugarPlum) continue;
				if (InventoryDrop.RecentlyDropped(it)) continue;
				names.Add(it.stack > 1 ? $"{it.Name}x{it.stack}" : it.Name);
			}
			return string.Join("、", names);
		}

		// ============ 砸 ============
		// 砸之前背包留 2 格给心的掉落(11-22 实测:一路挖下来的黑檀石/猩红石塞满背包,掉出来的暗影珠、腐叉没捡上)。
		// 丢杂方块走 /drop 那套:丢掉的 2 分钟内、25 格内不自动捡回来。土块石块(搭路要用)、绳、平台、火把、收藏的不丢
		const int KeepFree = 2;
		// 只丢这些挖路挖出来的杂方块(11-22 实测第一版按"能放的方块"挑,把木材、铅矿也丢了)
		static readonly HashSet<int> JunkTiles = new()
		{
			TileID.Ebonstone, TileID.Crimstone, TileID.Pearlstone, TileID.Ebonsand, TileID.Crimsand, TileID.Pearlsand, TileID.Sand,
			TileID.HardenedSand, TileID.CorruptHardenedSand, TileID.CrimsonHardenedSand, TileID.Sandstone, TileID.CorruptSandstone, TileID.CrimsonSandstone,
			TileID.Mud, TileID.Silt, TileID.Slush, TileID.Ash, TileID.ClayBlock, TileID.SnowBlock, TileID.IceBlock, TileID.CorruptIce, TileID.FleshIce,
			TileID.Granite, TileID.Marble,
		};
		static void MakeRoom(Player p)
		{
			int free = ThrowItems.FreeSlots();
			if (free >= KeepFree) return;
			var junk = new List<(int slot, int stack)>();
			for (int i = 10; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.favorited || it.rare > 0 || !JunkTiles.Contains(it.createTile)) continue;
				junk.Add((i, it.stack));
			}
			junk.Sort((a, b) => b.stack.CompareTo(a.stack));
			var dropped = new List<string>();
			foreach (var (slot, _) in junk)
			{
				if (ThrowItems.FreeSlots() >= KeepFree) break;
				string name = p.inventory[slot].Name; int n = p.inventory[slot].stack;
				var r = InventoryDrop.Drop(slot, null, allowFavorited: false);
				if (r.Status == 200) dropped.Add($"{name}x{n}");
			}
			if (dropped.Count > 0) _note = $"背包满了,丢掉 {string.Join("、", dropped)} 腾格子(在 ({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}) 地上)";
			DiagLog.Write($"[orbbomb] 砸之前背包只剩 {free} 格:{(dropped.Count > 0 ? _note : "没有能丢的杂方块")}");
		}

		static void Smash()
		{
			var p0 = Main.LocalPlayer;
			_note = "";
			if (p0 != null) MakeRoom(p0);
			_roomNote = _note;
			DiagLog.Write($"[orbbomb] 走到{Name(_orb)}旁边了(扔了{_thrown}颗),换锤子砸");
			_ph = Ph.Smash;
			_smashStarted = true;
			InnerStart = true;
			bool ok;
			string why;
			try { ok = Harvest.StartOrb(_orb.x, _orb.y, 0, out why); }
			finally { InnerStart = false; }
			if (!ok) Finish("failed", why == "no_hammer" ? "背包里没有锤子(开工时还有,被卖了/扔了?)" : why);
		}

		static void Smashed(Player p)
		{
			if (Harvest.IsRunning) return;
			if (Harvest.Outcome == "stopped") { Finish("stopped", "砸的时候被叫停:" + Harvest.Reason); return; }
			if (Harvest.Outcome == "done" || !OrbPresent())
			{
				Finish("done", DoneNote());
				return;
			}
			_note = "砸没成:" + Harvest.Reason;
			ApproachFailed(p);
		}

		// ============ 泛洪 ============
		// 从人身子中间那格往外泛洪,空气/平台/挖得动的格算通。返回有没有一格离心够近;wall = 碰到的挖不动、炸得动的格里离心最近的
		static bool Analyze(Player p, (int x, int y) orb, out (int x, int y)? wall, out int visited)
		{
			wall = null; visited = 0;
			int pick = BestPick(p);
			int sx = (int)(p.Center.X / 16f), sy = (int)(p.Center.Y / 16f);
			int x0 = System.Math.Max(1, System.Math.Min(sx, orb.x) - BoxMargin), x1 = System.Math.Min(Main.maxTilesX - 2, System.Math.Max(sx, orb.x + 1) + BoxMargin);
			int y0 = System.Math.Max(1, System.Math.Min(sy, orb.y) - BoxMargin), y1 = System.Math.Min(Main.maxTilesY - 2, System.Math.Max(sy, orb.y + 1) + BoxMargin);
			int w = x1 - x0 + 1, h = y1 - y0 + 1;
			// 每格:0 没看过,1 通(空气/平台/挖得动),2 不通
			var cell = new byte[w * h];
			bool Open(int x, int y)
			{
				if (x < x0 || x > x1 || y < y0 || y > y1) return false;
				int i = (x - x0) + (y - y0) * w;
				if (cell[i] == 0)
				{
					var t = Main.tile[x, y];
					// 心/珠子格人能穿过去(11-22 联机实测:人站在另一颗珠子里,珠子格当挡路,泛洪 1 格报 sealed)
					cell[i] = (byte)(t.HasTile && t.TileType == TileID.ShadowOrbs ? 1 : Passable(x, y, pick, altarOk: true) ? 1 : 2);
				}
				return cell[i] == 1;
			}
			// 【按身子泛洪】(11-22 实测):一格一格泛洪时,炸开的地方和心的小洞之间只通一格宽的缝也算通,
			// 人 2 格宽钻不过去,4 个站位寻路都 12 秒超时。现在状态是身子左上角,身子 2×3 都通才算站得进去
			int bx0 = (int)(p.position.X / 16f), by0 = (int)(p.position.Y / 16f);
			var seen = new bool[w * h];
			// 走到这一格要几步。选墙时也算进去:离心差不多近的墙,先炸人身边那格,不去绕一大圈才到的洞底
			// (11-22 实测:心正上方的地面不选,选了洞底一格,站位绕远、挨着祭坛,寻路连着 12 秒超时,卡了两分多钟)
			var steps = new int[w * h];
			// 每个状态从哪来,泛洪完把"人 → 目标"那条路倒推出来(_path),路长就分段走(见 Hop)
			var parent = new int[w * h];
			int reachNode = -1, wallFrom = -1;
			// 【挖土比走空地贵】(11-22 联机实测:按步数算的路笔直穿过岩石,从地下 120 格竖着往上挖,寻路挖不上去,分段走卡住)。
			// 改成按代价泛洪:进一格,身子要挖开的格每格多算 2 步,路会顺着洞穴、地面走,只在最后挖一小段
			System.Array.Fill(steps, int.MaxValue);
			var queue = new PriorityQueue<(int x, int y), int>();
			// 起点:人身边 ±1 格里身子放得下的位置。站在半砖/斜坡上时按坐标算的身子框会压着脚下那格,
			// 从那里一步都走不出去(11-22 实测"泛洪 1 格没找到能炸开的墙")
			foreach (var (sdx, sdy) in new[] { (0, 0), (0, -1), (-1, 0), (1, 0), (-1, -1), (1, -1), (0, 1) })
			{
				int sx2 = bx0 + sdx, sy2 = by0 + sdy;
				if (sx2 < x0 || sx2 + 1 > x1 || sy2 < y0 || sy2 + 2 > y1) continue;
				bool ok = true;
				for (int bx = sx2; bx <= sx2 + 1 && ok; bx++)
					for (int by = sy2; by <= sy2 + 2; by++) if (!Open(bx, by)) { ok = false; break; }
				if (!ok) continue;
				int si = (sx2 - x0) + (sy2 - y0) * w;
				queue.Enqueue((sx2, sy2), 0); steps[si] = 0; parent[si] = -1;
			}
			if (queue.Count == 0 && bx0 >= x0 && bx0 <= x1 && by0 >= y0 && by0 <= y1) { int si = (bx0 - x0) + (by0 - y0) * w; queue.Enqueue((bx0, by0), 0); steps[si] = 0; parent[si] = -1; }
			float ocx = orb.x + 1f, ocy = orb.y + 1f;
			float bestWall = float.MaxValue;
			bool reach = false;
			while (queue.Count > 0 && visited < MaxFloodCells)
			{
				var c = queue.Dequeue();
				int ci = (c.x - x0) + (c.y - y0) * w;
				if (seen[ci]) continue;   // 已经按更小的代价处理过
				seen[ci] = true;
				visited++;
				int cs = steps[ci];
				if (CanReach(c, orb)) { if (!reach) reachNode = ci; reach = true; }
				foreach (var n in new[] { (c.x + 1, c.y), (c.x - 1, c.y), (c.x, c.y + 1), (c.x, c.y - 1) })
				{
					if (n.Item1 < x0 || n.Item1 + 1 > x1 || n.Item2 < y0 || n.Item2 + 2 > y1) continue;
					int idx = (n.Item1 - x0) + (n.Item2 - y0) * w;
					if (seen[idx]) continue;
					bool fits = true;
					int dig = 0, wet = 0;
					for (int bx = n.Item1; bx <= n.Item1 + 1; bx++)
						for (int by = n.Item2; by <= n.Item2 + 2; by++)
						{
							if (Open(bx, by)) { var ot = Main.tile[bx, by]; if (ot.HasTile && Main.tileSolid[ot.TileType] && !Main.tileSolidTop[ot.TileType]) dig++; if (ot.LiquidAmount > 0) wet++; continue; }
							fits = false;
							// 挡住身子的挖不动的格 = 能炸的墙候选
							var t = Main.tile[bx, by];
							if (t.HasTile && t.TileType == TileID.ShadowOrbs) continue;
							if (!Explodable(bx, by) || _badWalls.Contains((bx, by))) continue;
							float dx = bx + 0.5f - ocx, dy = by + 0.5f - ocy;
							float d = (float)System.Math.Sqrt(dx * dx + dy * dy) + WallStepCost * (1 + 2 * _wallFails) * cs;   // 炸不成的墙越多,越看重离人近(11-22:竖井上半截要甩钩才上得去,钩落点卡进斜坡缝)
							if (d < bestWall) { bestWall = d; wall = (bx, by); wallFrom = ci; }
						}
					if (!fits) continue;
					int nd = cs + 1 + 2 * dig + 3 * wet;   // 泡水的格多算,比挖土还贵(11-22:路顺着湖往下游,寻路游深水憋不住气)
					if (nd >= steps[idx]) continue;
					steps[idx] = nd;
					parent[idx] = ci;
					queue.Enqueue(n, nd);
				}
			}
			// 倒推"人 → 目标"的路(挖得到心旁边就是到心旁边那一格,不然是挨着那格墙的那一格)
			_path.Clear();
			int at = reach ? reachNode : wallFrom;
			for (int guard = 0; at >= 0 && guard < 20000; guard++)
			{
				_path.Add((x0 + at % w, y0 + at / w));
				at = parent[at];
			}
			_path.Reverse();
			return reach;
		}

		// ============ 沿泛洪的路分段走 ============
		// (11-22 换存档实测:心在地下 190 格深,寻路一次规划这么远的路 12 秒超时,赶路 3 次都停在 195 格外;
		// 泛洪其实找到了穿洞穴、挖土过去的路)。路长于 HopSteps 就先走到路上 HopAhead 步的点,到了重新泛洪再走下一段;
		// 一段走不过去就缩短一半再试,连着 3 次没靠近就不分段了,按原来的走法
		static readonly List<(int x, int y)> _path = new();
		const int HopSteps = 25, HopAhead = 18;
		static int _hopAhead = HopAhead, _hopFails, _hops, _hopStartLen;
		static bool _noHop;

		static bool TryHop(Player p)
		{
			if (_noHop || _path.Count <= HopSteps || _hops >= 40) return false;
			// 目标点挑不泡水的(11-22 联机实测:点落在湖里,寻路不下水,一段都走不动)
			int hi = System.Math.Min(_hopAhead, _path.Count - 1);
			while (hi > 3 && Wet(_path[hi].x, _path[hi].y + 2)) hi--;
			var node = _path[hi];
			_hopStartLen = _path.Count;
			_hops++;
			_ph = Ph.Hop;
			DiagLog.Write($"[orbbomb] 路有 {_path.Count} 步,先走到路上第 {hi} 步 ({node.x},{node.y + 2})");
			// 用 Reach 够路上那一格(挖过去):Near 会把目标行换成附近能站的行,常常是头顶的地面,报"到了"人没动(11-22 实测)
			RecedingNav.Start(node.x, node.y + 1, RecedingNav.Mode.Reach, 0);
			return true;
		}

		static void Hopped(Player p)
		{
			if (RecedingNav.Active) return;
			// 看这一段有没有走近:重新泛洪,路短了 5 步以上算走近
			Analyze(p, _orb, out _, out _);
			if (_path.Count > 0 && _path.Count <= _hopStartLen - 5) { _hopFails = 0; _hopAhead = HopAhead; }
			else
			{
				if (BadStart() && TryUnstick(p)) return;
				_hopAhead = System.Math.Max(6, _hopAhead / 2);
				if (++_hopFails >= 3) { _noHop = true; DiagLog.Write($"[orbbomb] 分段走连着 3 段没走近({RecedingNav.LastStop}),不分段了"); }
			}
			_ph = Ph.Plan;
		}

		// 身子(左上角 c,2×3)贴着心:和心 2×2 之间最多隔一格。
		// 以前按锤子手长(4×3)算,隔着一层墙也算够得着,人站在洞外隔墙砸,掉落掉进洞里捡不到(11-22 主播:"优先让人物走到心脏处,别隔墙砸")
		static bool CanReach((int x, int y) c, (int x, int y) orb) =>
			Gap(c.x, c.x + 1, orb.x, orb.x + 1) <= 1 && Gap(c.y, c.y + 2, orb.y, orb.y + 1) <= 1;

		// ============ 走到心旁边 ============
		// 心旁边找一个站位:身子 2×3 那几格是空的或挖得动(寻路会挖),脚下有东西踩,身子和心之间最多隔一格,
		// 中间那条线上没有身子以外的实心格(不隔墙)。现成空着的优先,再按离人远近
		// 目标是 (ax0,ay0)-(ax1,ay1) 这一块(心 2×2 或要炸的一格墙),身子和它隔 minGap~maxGap 格
		// bad:不要的站位,不给就是这一单的 _badStands
		internal static (int x, int y)? PickStand(Player p, int ax0, int ay0, int ax1, int ay1, int minGap, int maxGap, bool dryOnly = false, bool needFloor = true, HashSet<(int, int)> bad = null)
		{
			bad ??= _badStands;
			int pick = BestPick(p);
			int pcol = (int)(p.position.X / 16f), prow = NavSnapshot.FeetRowOf(p);
			float tx = (ax0 + ax1 + 1) * 8f, ty = (ay0 + ay1 + 1) * 8f;
			(int x, int y)? best = null; int bestScore = int.MaxValue;
			for (int X = ax0 - 2 - maxGap; X <= ax1 + 1 + maxGap; X++)
				for (int Y = ay0 - maxGap; Y <= ay1 + 3 + maxGap; Y++)
				{
					if (bad.Contains((X, Y)) || !Predicates.InBounds(X, Y - 2) || !Predicates.InBounds(X + 1, Y + 1)) continue;
					int g = System.Math.Max(Gap(X, X + 1, ax0, ax1), Gap(Y - 2, Y, ay0, ay1));
					if (g > maxGap || g < minGap) continue;
					if (dryOnly && Wet(X, Y)) continue;
					bool ok = true, open = true;
					for (int bx = X; bx <= X + 1 && ok; bx++)
						for (int by = Y - 2; by <= Y; by++)
						{
							var t = Main.tile[bx, by];
							if (t.HasTile && t.TileType == TileID.ShadowOrbs) { ok = false; break; }
							if (!Passable(bx, by, pick)) { ok = false; break; }
							if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) open = false;
						}
					if (!ok) continue;
					bool floor = false;
					for (int bx = X; bx <= X + 1; bx++)
					{
						var t = Main.tile[bx, Y + 1];
						if (t.HasTile && Main.tileSolid[t.TileType] && t.TileType != TileID.ShadowOrbs) floor = true;
					}
					if ((needFloor && !floor) || !ClearLine((X + 1) * 16f, (Y - 1) * 16f + 8f, tx, ty, (ax0, ay0, ax1, ay1), X, Y)) continue;
					int score = (open ? 0 : 1000) + (Wet(X, Y) ? 300 : 0) + System.Math.Abs(X - pcol) + System.Math.Abs(Y - prow);
					if (score < bestScore) { bestScore = score; best = (X, Y); }
				}
			return best;
		}

		static int Gap(int a0, int a1, int b0, int b1) => a1 < b0 ? b0 - a1 - 1 : b1 < a0 ? a0 - b1 - 1 : 0;

		// 站位身子那几格有水
		static bool Wet(int X, int Y)
		{
			for (int bx = X; bx <= X + 1; bx++)
				for (int by = Y - 2; by <= Y; by++)
					if (Predicates.InBounds(bx, by) && Main.tile[bx, by].LiquidAmount > 0) return true;
			return false;
		}

		// 去炸墙的站位离人 12 格内才许下水(联机实测炸开的坑常灌水,站位在水里寻路不去;远处深水不下,11-22 钻深水憋不住触发防溺水全停)
		static bool NearWet(Player p) =>
			!_avoidWet && Wet(_stand.x, _stand.y) && System.Math.Max(System.Math.Abs(_stand.x - (int)(p.Center.X / 16f)), System.Math.Abs(_stand.y - (int)(p.Center.Y / 16f))) <= 12;

		// 从 (px,py) 到 (gx,gy) 那条线上有没有实心格(目标那一块、心、站位身子那几格不算:身子那几格寻路会挖开)
		internal static bool ClearLine(float px, float py, float gx, float gy, (int x0, int y0, int x1, int y1) target, int standX = int.MinValue, int standY = int.MinValue)
		{
			float len = Vector2.Distance(new Vector2(px, py), new Vector2(gx, gy));
			for (float d = 0; d <= len; d += 4f)
			{
				int cx = (int)((px + (gx - px) * d / System.Math.Max(len, 1f)) / 16f), cy = (int)((py + (gy - py) * d / System.Math.Max(len, 1f)) / 16f);
				var t = Main.tile[cx, cy];
				if (!t.HasTile || t.TileType == TileID.ShadowOrbs || !Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) continue;
				if (cx >= standX && cx <= standX + 1 && cy >= standY - 2 && cy <= standY) continue;
				if (cx >= target.x0 && cx <= target.x1 && cy >= target.y0 && cy <= target.y1) continue;
				return false;
			}
			return true;
		}

		// 人已经贴着心、中间不隔墙
		static bool AtOrb(Player p)
		{
			int c0 = (int)(p.position.X / 16f), c1 = (int)((p.position.X + p.width - 1f) / 16f);
			int r0 = (int)(p.position.Y / 16f), r1 = (int)((p.position.Y + p.height - 1f) / 16f);
			return Gap(c0, c1, _orb.x, _orb.x + 1) <= 1 && Gap(r0, r1, _orb.y, _orb.y + 1) <= 1
				&& ClearLine(p.Center.X, p.Center.Y, (_orb.x + 1) * 16f, (_orb.y + 1) * 16f, (_orb.x, _orb.y, _orb.x + 1, _orb.y + 1));
		}

		static void Approach(Player p)
		{
			if (AtOrb(p)) { Smash(); return; }
			var stand = _standTries < MaxStandTries ? PickStand(p, _orb.x, _orb.y, _orb.x + 1, _orb.y + 1, 0, 1) : null;
			if (stand == null)
			{
				// 【12-02 bug 12:珠子悬在大空洞中间】旁边一个脚下有东西的站位都没有(不算拉黑的):先在珠子旁边垫一排平台,站上去砸
				bool floating = PickStand(p, _orb.x, _orb.y, _orb.x + 1, _orb.y + 1, 0, 1, bad: new HashSet<(int, int)>()) == null;
				if (floating) _floating = true;
				if (floating && _padTries < MaxPadTries && TryPad(p)) return;
				_note = _standTries > 0 ? $"试了 {_standTries} 个站位都没走到{OrbName}旁边"
					: $"{OrbName}旁边没有能站、不隔墙的地方" + (_padNote.Length > 0 ? ";" + _padNote : "");
				ApproachFailed(p);
				return;
			}
			// 心旁边能站的地方泡在水里、身上有炸弹:不下水,在岸上把心旁边的墙连心一起炸掉(11-22 换存档实测:炸开的坑灌满水,
			// 游进去憋不住气触发防溺水全停)。炸掉也算成功
			if (Wet(stand.Value.x, stand.Value.y) && BombIndex(p) >= 0 && !_wetBombTried)
			{
				_wetBombTried = true;
				DiagLog.Write($"[orbbomb] {OrbName}旁边的站位泡在水里,不下水,在岸上炸掉它");
				_forceBomb = true;
				_ph = Ph.Plan;
				return;
			}
			_stand = stand.Value;
			_standTries++;
			_ph = Ph.Approach;
			DiagLog.Write($"[orbbomb] 走到{OrbName}旁边 站({_stand.x},{_stand.y}) 第{_standTries}个站位");
			RecedingNav.Start(_stand.x, _stand.y, RecedingNav.Mode.Stand, ignoreWater: true);
		}

		static void Approached(Player p)
		{
			if (RecedingNav.Active) { if (++_navTicks <= NavCapTicks) return; RecedingNav.Stop(); DiagLog.Write("[orbbomb] 去心旁边走了 25 秒没到,换个站位"); }
			_navTicks = 0;
			if (AtOrb(p)) { Smash(); return; }
			if (BadStart() && TryUnstick(p)) return;   // 起不了步:挪一挪再走
			DiagLog.Write($"[orbbomb] 站位({_stand.x},{_stand.y})没走到/还隔着墙:{RecedingNav.LastStop} {RecedingNav.LastDetail}");
			_badStands.Add(_stand);
			Approach(p);
		}

		// 泛洪说挖得到心旁边、寻路却走不过去:有炸弹就炸心旁边最近的墙再试,没有就报失败
		static void ApproachFailed(Player p)
		{
			if (++_smashFails >= MaxSmashFails || BombIndex(p) < 0)
			{
				Finish("failed", $"走不到{OrbName}旁边:{_note}");
				return;
			}
			DiagLog.Write($"[orbbomb] {_note},炸开心旁边的墙再试");
			_forceBomb = true;
			_standTries = 0;
			_ph = Ph.Plan;
		}

		// ============ 悬空的珠子:旁边垫一排平台 ============
		// 【12-02 bug 12】(2199,919)、(1172,872) 两颗暗影珠悬在大空洞中间,四周没方块:第一次报"旁边没有能站、不隔墙的地方"就停了,
		// 第二次去炸几格外的墙,白扔 6 颗粘性炸弹。现在:珠子左右(紧贴,中间不隔墙)找一个身子 2×3 空着的位置,
		// 在它脚下那一行铺平台(没平台用方块);原版放东西要贴着东西(四邻实心块/横梁/绳/背景墙,或本格有背景墙),
		// 所以那一行往左右最多延长 PadReach 格找一格贴得住的起点,从起点一格一格铺到脚下(平台贴着平台放得住)。
		// 按原版手长放(主播不要长手臂):够不着就让寻路 Reach 模式去够那一格(可能挂绳/垫柱子),再放。铺好了回 Plan,Approach 就挑得到这个站位
		const int MaxPadTries = 2, PadNavTries = 4, PadCellFails = 4, PadTicks = 90 * 60, PadReach = 8;
		static readonly List<(int x, int y)> _padCells = new();
		static (int x, int y) _padStand;
		static int _padTries, _padIdx, _padItem, _padNavs, _padFails, _padTicks;
		static bool _floating, _padPlacing;
		static string _padNote = "";

		// 垫脚用的:平台优先,没有就用方块(自动挑最多的那种)
		static int PadSlot(Player p)
		{
			int s = SiteWork.Slot(p, SiteWork.IsPlatformItem);
			return s >= 0 ? s : SiteWork.BlockItem(p);
		}

		// 原版 Player.PlaceThing_Tiles 默认分支:四邻有实心块/横梁/绳/矿车轨道,或四邻/本格有背景墙,才放得上
		static bool Anchored(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			return Main.tile[x, y].WallType > 0
				|| Holds(x + 1, y) || Holds(x - 1, y) || Holds(x, y + 1) || Holds(x, y - 1);

			// 邻格能不能托住:有背景墙,或者是实心块/横梁/绳/矿车轨道。出界的邻格不算
			static bool Holds(int a, int b)
			{
				if (!Predicates.InBounds(a, b)) return false;
				Tile n = Main.tile[a, b];
				if (n.WallType > 0) return true;
				if (!n.HasTile) return false;
				ushort k = n.TileType;
				return k == TileID.MinecartTrack || Main.tileSolid[k] || Main.tileRope[k] || TileID.Sets.IsBeam[k];
			}
		}

		// 这一格能放垫脚的:空着,或者只有一碰就掉的草/藤
		static bool PadEmpty(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return !t.HasTile || Main.tileCut[t.TileType];
		}

		static bool TryPad(Player p)
		{
			_padTries++;
			int slot = PadSlot(p);
			if (slot < 0) { _padNote = $"{OrbName}悬在半空,旁边没有能踩的地方,身上也没有平台/方块垫脚(带一组木平台再来)"; return false; }
			if (!PlanPad(p, out var stand, _padCells, out string why)) { _padNote = why; return false; }
			_padStand = stand;
			_padItem = p.inventory[slot].type;
			_padIdx = _padNavs = _padFails = _padTicks = 0;
			_padPlacing = false;
			_ph = Ph.Pad;
			DiagLog.Write($"[orbbomb] {OrbName}悬在半空,旁边没有能踩的地方:在 ({_padCells[0].x}..{_padCells[^1].x},{_padCells[0].y}) 垫 {_padCells.Count} 格{Lang.GetItemNameValue(_padItem)},"
				+ $"站({stand.x},{stand.y})砸(第{_padTries}次)");
			return true;
		}

		// 挑站位 + 要铺的格(按放的先后排好)。站位紧贴珠子左边或右边(身子和珠子之间不隔格),脚那一行试 珠子底行/上一行/下一行
		static bool PlanPad(Player p, out (int x, int y) stand, List<(int x, int y)> cells, out string why)
		{
			stand = default; why = ""; cells.Clear();
			int pcol = (int)(p.Center.X / 16f), prow = NavSnapshot.FeetRowOf(p);
			float ocx = (_orb.x + 1) * 16f, ocy = (_orb.y + 1) * 16f;
			int bestScore = int.MaxValue;
			List<(int x, int y)> bestCells = null;
			bool anyBody = false;
			foreach (int side in pcol <= _orb.x ? new[] { -1, 1 } : new[] { 1, -1 })
				foreach (int fy in new[] { _orb.y + 1, _orb.y, _orb.y + 2 })
				{
					int sx = side < 0 ? _orb.x - 2 : _orb.x + 2;
					// 身子 2×3 要空着(半空里寻路挖不了)、不泡水、和珠子之间不隔墙
					bool ok = true;
					for (int bx = sx; bx <= sx + 1 && ok; bx++)
						for (int by = fy - 2; by <= fy; by++)
						{
							if (!Predicates.InBounds(bx, by)) { ok = false; break; }
							var t = Main.tile[bx, by];
							if (t.HasTile && !Main.tileCut[t.TileType] && (t.TileType == TileID.ShadowOrbs || Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])) { ok = false; break; }
						}
					if (!ok || Wet(sx, fy) || !ClearLine((sx + 1) * 16f, (fy - 1) * 16f + 8f, ocx, ocy, (_orb.x, _orb.y, _orb.x + 1, _orb.y + 1), sx, fy)) continue;
					anyBody = true;
					int r = fy + 1;
					// 脚下两格:能踩的不用放,空的要放,别的东西占着就不要这个站位
					bool coreOk = true;
					for (int x = sx; x <= sx + 1; x++) if (!Predicates.IsGround(x, r) && !PadEmpty(x, r)) coreOk = false;
					if (!coreOk) continue;
					// 往左右延长找起点:[a..b] 包住脚下两格、中间都是空格或能踩的格、里面有一格空格贴得住(能踩的格本身就让旁边贴得住)
					List<(int x, int y)> line = null;
					for (int ext = 0; ext <= PadReach * 2 && line == null; ext++)
						for (int le = 0; le <= ext && line == null; le++)
						{
							int a = sx - le, b = sx + 1 + (ext - le);
							bool clean = true, anchor = false;
							for (int x = a; x <= b && clean; x++)
							{
								if (Predicates.IsGround(x, r)) { anchor = true; continue; }
								if (!PadEmpty(x, r)) { clean = false; break; }
								if (Anchored(x, r)) anchor = true;
							}
							if (!clean || !anchor) continue;
							line = PadOrder(a, b, r);
						}
					if (line == null) continue;
					int score = line.Count * 3 + System.Math.Abs(sx - pcol) + System.Math.Abs(fy - prow);
					if (line.Count > 0 && score < bestScore) { bestScore = score; bestCells = line; stand = (sx, fy); }
				}
			if (bestCells == null)
			{
				why = anyBody ? $"{OrbName}悬在半空:旁边能站的地方脚下那一行左右 {PadReach} 格内都没有方块、背景墙可以贴,平台放不上(原版放东西要贴着东西)"
					: $"{OrbName}悬在半空:左右紧贴它的地方没有 2×3 空着、不泡水、不隔墙的位置,没法垫平台站过去";
				return false;
			}
			cells.AddRange(bestCells);
			return true;
		}

		// [a..b] 这一行里要放的空格,按放得上的先后排:先放贴得住的,再一格挨一格往外铺
		static List<(int x, int y)> PadOrder(int a, int b, int r)
		{
			var left = new List<int>();
			for (int x = a; x <= b; x++) if (!Predicates.IsGround(x, r)) left.Add(x);
			var done = new HashSet<int>();
			var order = new List<(int x, int y)>();
			bool Floor(int x) => done.Contains(x) || Predicates.IsGround(x, r);
			while (left.Count > 0)
			{
				int pick = left.FindIndex(x => Anchored(x, r) || Floor(x - 1) || Floor(x + 1));
				if (pick < 0) return null;
				int c = left[pick];
				left.RemoveAt(pick);
				done.Add(c);
				order.Add((c, r));
			}
			return order;
		}

		static void PadFail(string why)
		{
			_padNote = "垫平台没成:" + why;
			_padPlacing = false;
			if (RecedingNav.ActiveSelf) RecedingNav.Stop();
			if (PlaceAction.IsRunning) PlaceAction.Stop();
			DiagLog.Write("[orbbomb] " + _padNote);
			_ph = Ph.Plan;   // Plan → Approach:还没地方站就再试一次垫(最多 MaxPadTries),不行报失败;不会去白扔炸弹(见 Plan 的 _floating)
		}

		static void Padded(Player p)
		{
			if (++_padTicks > PadTicks) { PadFail($"{PadTicks / 60} 秒没垫好(垫了 {_padIdx}/{_padCells.Count} 格)"); return; }
			if (_padPlacing)
			{
				if (PlaceAction.IsRunning || ItemUseCoordinator.IsActive || SiteWork.Swinging(p)) return;
				_padPlacing = false;
				var pc = _padCells[_padIdx];
				if (Predicates.IsGround(pc.x, pc.y)) { _padIdx++; _padFails = 0; }
				else if (++_padFails >= PadCellFails) { PadFail($"({pc.x},{pc.y}) 放了 {_padFails} 次没放上:{PlaceAction.Outcome} {PlaceAction.Reason}"); return; }
			}
			while (_padIdx < _padCells.Count && Predicates.IsGround(_padCells[_padIdx].x, _padCells[_padIdx].y)) _padIdx++;
			if (_padIdx >= _padCells.Count)
			{
				if (RecedingNav.ActiveSelf) RecedingNav.Stop();
				DiagLog.Write($"[orbbomb] 平台垫好了({_padCells.Count} 格),去站({_padStand.x},{_padStand.y})砸");
				_badStands.Remove(_padStand);
				_standTries = 0;
				_ph = Ph.Plan;
				return;
			}
			var cell = _padCells[_padIdx];
			int slot = PlaceAction.FindSlotById(_padItem);
			if (slot < 0)
			{
				slot = PadSlot(p);
				if (slot < 0) { PadFail($"平台/方块用完了(垫了 {_padIdx}/{_padCells.Count} 格)"); return; }
				_padItem = p.inventory[slot].type;
			}
			if (!Reach.CanPlaceWith(p, cell.x, cell.y, p.inventory[slot]))
			{
				if (RecedingNav.Active) return;
				if (++_padNavs > PadNavTries) { PadFail($"走不到够得着 ({cell.x},{cell.y}) 的地方:{RecedingNav.LastStop} {RecedingNav.LastDetail}"); return; }
				RecedingNav.Start(cell.x, cell.y, RecedingNav.Mode.Reach, 0, ignoreWater: !_avoidWet);
				return;
			}
			if (RecedingNav.ActiveSelf) RecedingNav.Stop();
			if (PlaceAction.IsRunning || ItemUseCoordinator.IsActive || SiteWork.Swinging(p)) return;
			if (!PlaceAction.Start(_padItem.ToString(), cell.x, cell.y, 1, 0, 0, true, out string pw)) { PadFail($"放不了 ({cell.x},{cell.y}):{pw}"); return; }
			_padPlacing = true;
		}

		// 某格到珠子 2×2 里最近一格的距离
		static float OrbDist((int x, int y) c)
		{
			float best = float.MaxValue;
			for (int x = _orb.x; x <= _orb.x + 1; x++)
				for (int y = _orb.y; y <= _orb.y + 1; y++)
					best = System.Math.Min(best, Dist(c, (x, y)));
			return best;
		}

		// 每走一步算多远一格墙(离心近 1 格 ≈ 少走 7 步)
		const float WallStepCost = 0.15f;

		static bool Passable(int x, int y, int pick, bool altarOk = false)
		{
			var t = Main.tile[x, y];
			if (!t.HasTile) return true;
			// 恶魔/猩红祭坛这种挖不动的家具:原版人能穿过去,可寻路不认它是能站、能走的地方。
			// 以前当空地,站位挑在祭坛上,寻路一个个 12 秒超时(11-22 主播:"目前貌似没法正确识别恶魔祭坛")
			// 火把、绳、罐子这些寻路自己会处理,别当挡路(11-22 联机实测:第一版把"挖不动的家具类"都算挡路,人站在自己插的火把旁边泛洪 1 格就报 sealed)
			// 泛洪时祭坛照样能穿过去(altarOk,原版人能穿过;11-22 实测人站在祭坛里,泛洪 1 格报 sealed),只有挑站位时避开
			if (t.TileType == TileID.DemonAltar) return altarOk;
			if (!Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) return true;
			return DigTable.MineableWith(x, y, pick);
		}

		// 原版 Projectile.CanExplodeTile 的规矩(困难模式前):地牢砖、箱子、祭坛、神庙砖、陨石、狱石等炸不动
		internal static bool Explodable(int x, int y)
		{
			var t = Main.tile[x, y];
			if (!t.HasTile || !Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) return false;
			int type = t.TileType;
			// 12-03:1.4.5 的不可破坏墙在 tML 下是 Port145 的模组墙(id 动态,不是写死的 350),原版 CanExplodeTile 遇到它炸不动
			if (Main.tileDungeon[type] || TileID.Sets.BasicChest[type] || UnbreakableWall.At(x, y)) return false;
			switch (type)
			{
				case 26: case 88: case 121: case 122: case 150: case 211: case 226: case 237: case 248: case 249: case 250:
				case 346: case 470: case 475: case 504: case 685: case 686:
				case 107: case 108: case 111: case 221: case 222: case 223:
					return false;
				case 37: case 58:
					return Main.hardMode;
			}
			return WorldGen.CanKillTile(x, y);
		}

		// ============ 小工具 ============
		static (int x, int y) TopLeft((int x, int y) c)
		{
			var t = Main.tile[c.x, c.y];
			return (c.x - (t.TileFrameX % 36) / 18, c.y - (t.TileFrameY % 36) / 18);
		}

		static int FarFromOrb(Player p) => System.Math.Max(System.Math.Abs((int)(p.Center.X / 16f) - _orb.x), System.Math.Abs((int)(p.Center.Y / 16f) - _orb.y));

		static bool OrbPresent()
		{
			for (int x = _orb.x; x <= _orb.x + 1; x++)
				for (int y = _orb.y; y <= _orb.y + 1; y++)
					if (Main.tile[x, y].HasTile && Main.tile[x, y].TileType == TileID.ShadowOrbs) return true;
			return false;
		}

		static (int x, int y) OrbCenterCell => (_orb.x, _orb.y);
		static Vector2 CellCenter((int x, int y) c) => new(c.x * 16f + 8f, c.y * 16f + 8f);
		static float Dist((int x, int y) a, (int x, int y) b) => Vector2.Distance(new Vector2(a.x, a.y), new Vector2(b.x, b.y));
		static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : string.IsNullOrEmpty(b) ? a : a + ";" + b;

		static string Name((int x, int y) orb) => Main.tile[orb.x, orb.y].TileFrameX >= 36 ? "猩红之心" : "暗影珠";

		static string WallName((int x, int y)? c)
		{
			if (c == null) return "方块";
			int type = Main.tile[c.Value.x, c.Value.y].TileType;
			return type switch
			{
				TileID.Crimstone => "猩红石",
				TileID.Ebonstone => "黑檀石",
				TileID.Crimtane => "猩红矿",
				TileID.Demonite => "魔矿",
				_ => TileID.Search.TryGetName(type, out string n) ? n : $"方块{type}",
			};
		}

		// 身上最高的镐力(没镐 0),拿来和包着心/珠的方块要的镐力比
		static int BestPick(Player p) => PackScan.TopPower(p, PackScan.Tool.Pick);

		internal static int BombIndex(Player p)
		{
			for (int i = 0; i < Bombs.Length; i++)
				if (p.CountItem(Bombs[i].item) > 0) return i;
			return -1;
		}

		// 走过的路留着,跑开时原路返回,不用现搜一条
		static void Crumb(Player p)
		{
			if (p.velocity.Y != 0f || _ph is Ph.Run or Ph.Wait) return;
			var here = ((int)(p.position.X / 16f), NavSnapshot.FeetRowOf(p));
			if (_crumbs.Count == 0 || _crumbs[_crumbs.Count - 1] != here) _crumbs.Add(here);
			if (_crumbs.Count > 600) _crumbs.RemoveRange(1, 100);   // 第一格是出发点,留着
		}

		static int _projBefore;
		internal static int OwnBombs()
		{
			int n = 0;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var proj = Main.projectile[i];
				if (!proj.active || proj.owner != Main.myPlayer) continue;
				foreach (var b in Bombs) if (proj.type == b.proj) n++;
			}
			return n;
		}

		internal static bool BombInAir()
		{
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var proj = Main.projectile[i];
				if (!proj.active || proj.owner != Main.myPlayer) continue;
				foreach (var b in Bombs) if (proj.type == b.proj) return true;
			}
			return false;
		}

		static Nav.Core.TilePos? FindRetreat(Player p, BombThrow thrown, int safe)
		{
			int col = (int)(p.position.X / 16), row = NavSnapshot.FeetRowOf(p);
			var view = NavSnapshot.Capture(col - 30, row - 30, col + 30, row + 30);
			var world = new Nav.Core.GridOverlay(view); var profile = NavSnapshot.ProfileOf(p);
			if (!NavSnapshot.TryPoseOf(p, world, profile, out var start)) return null;
			int away = p.Center.X >= thrown.HitX * 16 ? 1 : -1;
			int run = safe + 3;
			foreach (int dir in new[] { away, -away })
			{
				var wanted = new Nav.Core.TilePos(col + dir * run, row);
				int? stand = RoutePlanner.NearestStandRow(world, wanted, profile, 12);
				if (!stand.HasValue) continue;
				var goal = new Nav.Core.TilePos(wanted.X, stand.Value);
				if (Dist((goal.X, goal.Y), (thrown.HitX, thrown.HitY)) < safe) continue;
				var plan = RoutePlanner.Plan(view, profile, start, new Nav.Core.StandAt(goal), Nav.Core.ResourceVector.Empty, noDig: true);
				int ticks = 0; foreach (var edge in plan.Result.Path) ticks += edge.Ticks;
				if (plan.Ready && ticks < 120) return goal;
			}
			return null;
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"kind\":\"").Append(_heart ? "crimson_heart" : "shadow_orb").Append('"')
			  .Append(",\"orb\":[").Append(_orb.x).Append(',').Append(_orb.y).Append(']')
			  .Append(",\"thrown\":").Append(_thrown)
			  .Append(",\"max_bombs\":").Append(_maxBombs)
			  .Append(",\"wall\":").Append(_ph is Ph.Walk or Ph.Throw or Ph.Run or Ph.Wait ? $"[{_wall.x},{_wall.y}]" : "null")
			  .Append(",\"impact\":").Append(_throw == null ? "null" : $"[{_throw.HitX},{_throw.HitY}]")
			  .Append(",\"self_damage\":").Append(_selfDamage)
			  .Append(",\"world_orbs_smashed\":").Append(Main.netMode == NetmodeID.SinglePlayer ? WorldGen.shadowOrbCount : -1)
			  .Append(",\"via_smash\":").Append(ViaSmash ? "true" : "false")
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}

		// /smash_orb 发的单:/harvest_status 按 Harvest 的字段报(dsh 的 tb_smash_orb 读 finished/left/drops_left/gained)
		public static string HarvestStatusJson()
		{
			bool present = Outcome != "done" && OrbPresent();
			var sb = new StringBuilder();
			sb.Append("{\"kind\":\"orb\"")
			  .Append(",\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"finished\":").Append(Outcome == "done" ? 1 : 0)
			  .Append(",\"left\":").Append(present ? 1 : 0)
			  .Append(",\"skipped\":0,\"nav_banned\":0")
			  .Append(",\"drops_left\":").Append(_smashStarted ? Harvest.DropsLeft : 0)
			  .Append(",\"target\":[").Append(_orb.x).Append(',').Append(_orb.y).Append(']')
			  .Append(",\"thrown\":").Append(_thrown)
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason + (_thrown > 0 ? $"(扔了{_thrown}颗炸弹)" : ""))).Append('"')
			  .Append(",\"gained\":").Append(_smashStarted ? Harvest.GainedNow : "{}");
			return sb.Append('}').ToString();
		}
	}
}
