using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【清场:不拉黑,想办法全刷了】(12-01 主播:"200 格以内的怪不要拉黑,想办法也得给我全刷了"(200 格 = 定点狩猎中心周围的硬边界);
	// "普通狩猎也不要拉黑,因为你拉黑了以后刷怪上限一直卡住" —— 拉黑的怪不死,一直占着原版刷怪名额,新怪刷不出来)。
	// 清场开着(默认,/hunt {"clear":false} 回到旧的拉黑)时,普通狩猎和定点狩猎都:
	//   - 定点狩猎选目标的范围 = 中心硬边界(默认 150+50 = 200 格)里的所有怪,不再只看人周围的刷怪框、也不只看软边界;
	//     普通狩猎范围不变(刷怪框外扩 margin);
	//   - 范围里的怪一律不拉黑(寻路失败、卡住、碰硬边界都不拉黑),改成记"这只失败了几次",下次换更狠的办法去,
	//     同时选目标时每失败一次往后排 ClearFailPenaltyCells 格(先打别的,轮回来再试):
	//       第 0 次:原样(人在地下才挖,最多 dig_cap 格,不放方块)
	//       第 1 次:地表也挖、最多 ClearCap1 格、可以下水
	//       第 2 次:最多 ClearCap2 格,允许放方块/绳子搭过去
	//       第 3、5、7… 次:不去怪身上,去一个"看得见它、打得到"的站位(LosSpot,在硬边界里面),交给战斗远程打
	//       第 4、6… 次:同第 2 次
	//   - 水里的怪、直线挖太远/头顶爬不上去的怪不再跳过,直接从第 1/2 级开始;
	//   - 人出了软边界但硬边界里还有能打的怪:不软回程,接着打。
	// /hunt 状态里的 "clear" 列出范围里每只怪:离中心多远、失败几次、在范围里待了多久、为什么现在不追(空 = 能追)。
	public static partial class HuntMode
	{
		public static bool ClearOn = true;
		public static bool ClearMode => ClearOn;
		// 定点狩猎 + 清场:范围按中心硬边界算
		public static bool AnchorClear => AnchorOn && ClearOn;
		public static int ClearCap1 = 120, ClearCap2 = 200;
		const float ClearFailPenaltyCells = 30f;
		const int LosMinCells = 4, LosMaxCells = 28;
		static readonly Dictionary<int, (int type, int fails, string last)> _clearFails = new();
		static readonly Dictionary<int, (int type, uint since)> _clearSeen = new();
		static int _clearPending, _clearInDomain;
		static int _statClearFails, _statLosNavs, _statPlaceNavs;
		static uint _clearScanAt, _blindSince;
		static int _blindWho = -1;
		const int SpotBlindTicks = 120;

		static void ClearReset()
		{
			_clearFails.Clear(); _clearSeen.Clear();
			_clearPending = _clearInDomain = 0;
			_statClearFails = _statLosNavs = _statPlaceNavs = 0;
			_failStreak = 0; _streakWho.Clear(); _clearCool.Clear(); _stuckHoldUntil = 0; _stuckEmitAt = 0;
			_lastFail = ""; _lastFailAt = 0; _statStuckEvents = 0;
		}

		// 【连续寻路失败 → hunt_stuck】(12-01 直播 K11:地狱废墟井底,nav2 一直 failed no_route Exhausted,狩猎状态一直 "going to 地狱蝙蝠",
		// 人站着好几分钟不动、没有任何提示。清场模式失败不拉黑、不发事件,每半秒对同一只怪重发一趟必失败的寻路;
		// 规划中又把 IdleCheck 的计时清零,换刷怪点永远轮不到;挂机看门狗 AfkWatch 因为战斗一直有目标(蝙蝠在 60 格内飞)也不报)。
		// 现在:狩猎发的追怪寻路每失败一次记一笔(到达、打死一只、人挪了 StuckMoveCells 格以上清零),
		//   连续 StuckStreak 次,或者同一只清场失败到 StuckSameTarget 次且人没挪 → 发 hunt_stuck(要紧事件)、这几只冷却 30/60 秒不追、
		//   换刷怪点(StartRelocate),StuckHoldTicks 内不再挑新目标(让换位那趟走);
		//   规划只展开 1~3 个就没路(人被关在小空腔里,Unreachable.BoxedIn)不怪怪,连着 2 次就按"人被困"报
		const int StuckStreak = 5, StuckSameTarget = 4, StuckMoveCells = 8, StuckBoxedStreak = 2;
		const int StuckCoolTicks = 60 * 30, StuckCoolTicks2 = 60 * 60, StuckHoldTicks = 60 * 8, StuckEmitGapTicks = 60 * 30;
		static int _failStreak, _failStreakKills, _statStuckEvents;
		static Vector2 _failStreakAt;
		static readonly HashSet<int> _streakWho = new();
		static readonly Dictionary<int, (int type, uint until, int times)> _clearCool = new();
		static uint _stuckHoldUntil, _stuckEmitAt, _lastFailAt;
		static string _lastFail = "";

		// 冷却中的还剩几帧(0 = 不在冷却)
		static uint CoolLeft(NPC n)
		{
			if (!_clearCool.TryGetValue(n.whoAmI, out var c)) return 0;
			if (c.type != n.type || !n.active) { _clearCool.Remove(n.whoAmI); return 0; }
			return Main.GameUpdateCount < c.until ? c.until - Main.GameUpdateCount : 0;
		}

		static void NoteNavArrived() { _failStreak = 0; _streakWho.Clear(); }

		// 追怪那趟失败了(清场/拉黑两条分支都调)
		static void NoteNavFail(Player p, int who, string stop, string detail, bool boxedIn)
		{
			uint now = Main.GameUpdateCount;
			_lastFail = $"{NameOf(who)}: {stop}{(string.IsNullOrEmpty(detail) ? "" : " " + detail)}{(boxedIn ? "(规划只展开 " + Nav.Game.NavRunner.LastPlanExpanded + " 个,人像被困)" : "")}";
			_lastFailAt = now;
			if (_failStreak > 0 && (Vector2.Distance(p.Center, _failStreakAt) > StuckMoveCells * 16f || _statKills != _failStreakKills)) { _failStreak = 0; _streakWho.Clear(); }
			if (_failStreak == 0) { _failStreakAt = p.Center; _failStreakKills = _statKills; }
			_failStreak++;
			if (who >= 0) _streakWho.Add(who);
			int same = who >= 0 && ClearMode ? ClearFails(who) : 0;
			bool stuck = boxedIn ? _failStreak >= StuckBoxedStreak : _failStreak >= StuckStreak || same >= StuckSameTarget;
			if (stuck) HuntStuck(p, who, boxedIn, same);
		}

		// IdleCheck 想换刷怪点但没地方换
		static void NoteIdleFail(Player p, string why)
		{
			_lastFail = $"idle: {why}, nowhere new to relocate";
			_lastFailAt = Main.GameUpdateCount;
		}

		static void HuntStuck(Player p, int who, bool boxedIn, int same)
		{
			uint now = Main.GameUpdateCount;
			int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height - 1f) / 16f);
			string name = NameOf(who);
			// 这一串失败里的怪都冷却(人被困不怪怪,不冷却)
			var cooled = new List<string>();
			int coolS = 0;
			if (!boxedIn)
				foreach (int w in _streakWho)
				{
					if (w < 0 || w >= Main.maxNPCs || !Main.npc[w].active) continue;
					int times = _clearCool.TryGetValue(w, out var c0) && c0.type == Main.npc[w].type ? c0.times + 1 : 1;
					uint cd = (uint)(times >= 2 ? StuckCoolTicks2 : StuckCoolTicks);
					_clearCool[w] = (Main.npc[w].type, now + cd, times);
					if (!ClearMode) _blacklist[w] = System.Math.Max(_blacklist.TryGetValue(w, out uint b0) ? b0 : 0u, now + cd);
					coolS = System.Math.Max(coolS, (int)(cd / 60));
					cooled.Add(Main.npc[w].TypeName);
				}
			string why = boxedIn ? "boxed_in" : same >= StuckSameTarget ? "same_target" : "streak";
			int streak = _failStreak;
			string coolTxt = cooled.Count > 0 ? $"{string.Join("、", cooled.Distinct())} 冷却 {coolS} 秒不追" : "";
			if (_ourNav) StopOurNav("连续寻路失败");
			IdleReset(p);
			bool reloc = StartRelocate(p, boxedIn ? "人像被困" : "连续寻路失败");
			string where = reloc ? (_relocating && _ourNav ? $"已换刷怪点去 ({_patrolGoal.X},{_patrolGoal.Y})" : "定点狩猎:先回中心") : "附近也没有能换的刷怪点";
			string hint = boxedIn
				? $"人在 ({px},{py}) 像被关在小空腔里:连着 {streak} 次寻路规划只展开 {Nav.Game.NavRunner.LastPlanExpanded} 个就没路(去哪只怪都一样,最后一次:{_lastFail})。{where};还出不去就自己挖出来/放绳子/钩爪,或者回城再开狩猎"
				: $"连着 {streak} 次寻路没成功、人在 ({px},{py}) 没挪窝(最后一次:{_lastFail}{(same > 0 ? $";{name} 已失败 {same} 次" : "")})。{coolTxt}{(coolTxt.Length > 0 ? ";" : "")}{where}。还这样就换个地方狩猎,或者 /hunt {{\"on\":false}} 关掉做别的";
			Last = $"stuck ({why}): {streak} nav fails in a row, last {_lastFail}; {(reloc ? "relocating" : "nowhere to relocate, waiting")}";
			_stuckHoldUntil = now + StuckHoldTicks;
			DiagLog.Write($"[hunt] 狩猎卡住({why}):{hint}");
			if (_stuckEmitAt == 0 || now - _stuckEmitAt >= StuckEmitGapTicks)
			{
				_stuckEmitAt = now; _statStuckEvents++;
				EventBus.Emit("hunt_stuck", "{\"why\":\"" + why + "\",\"streak\":" + streak + ",\"target\":\"" + HttpServerSystem.JsonEscPublic(name) + "\",\"target_fails\":" + same
					+ ",\"pos\":[" + px + "," + py + "],\"last_fail\":\"" + HttpServerSystem.JsonEscPublic(_lastFail) + "\",\"cooled\":[" + string.Join(",", cooled.Distinct().Select(c => "\"" + HttpServerSystem.JsonEscPublic(c) + "\"")) + "],\"cool_s\":" + coolS
					+ ",\"relocating\":" + (reloc ? "true" : "false") + ",\"anchor\":" + (AnchorOn ? "true" : "false") + ",\"hint\":\"" + HttpServerSystem.JsonEscPublic(hint) + "\"}");
			}
			_failStreak = 0; _streakWho.Clear(); _failStreakAt = p.Center;
		}

		// 卡住后 StuckHoldTicks 内:换位那趟在走就接着走,没在走就原地等(状态写清楚),不挑新目标。贴身的怪前面"已经在打"那条照样管
		static bool StuckHold(Player p)
		{
			if (_stuckHoldUntil == 0) return false;
			uint now = Main.GameUpdateCount;
			if (now >= _stuckHoldUntil) { _stuckHoldUntil = 0; return false; }
			if (_ourNav && _relocating) Last = $"relocating to ({_patrolGoal.X},{_patrolGoal.Y}) after nav fails ({(_stuckHoldUntil - now) / 60 + 1}s hold); last fail {_lastFail}";
			else if (!_ourNav && !Last.StartsWith("stuck")) Last = $"stuck, holding {(_stuckHoldUntil - now) / 60 + 1}s; last fail {_lastFail}";
			return true;
		}

		static int ClearFails(int who)
		{
			if (who < 0 || who >= Main.maxNPCs) return 0;
			return _clearFails.TryGetValue(who, out var f) && f.type == Main.npc[who].type ? f.fails : 0;
		}

		// 清场模式下代替拉黑:记一次失败,下次换更狠的办法
		static void NoteClearFail(int who, string why)
		{
			if (who < 0 || who >= Main.maxNPCs) return;
			int type = Main.npc[who].type;
			int c = (_clearFails.TryGetValue(who, out var f) && f.type == type ? f.fails : 0) + 1;
			_clearFails[who] = (type, c, why);
			_statClearFails++;
			DiagLog.Write($"[hunt] 清场:{Main.npc[who].TypeName} 第 {c} 次没打成({why}),不拉黑,下次用「{LevelLabel(c)}」");
		}

		static string LevelLabel(int lv) => lv <= 0 ? "照常" : lv == 1 ? $"地表也挖、最多 {ClearCap1} 格、可下水" : lv % 2 == 1 ? "去看得见它的站位远程打" : $"最多挖 {ClearCap2} 格、放方块/绳子搭过去";

		// 这只怪在不在清场范围里:定点狩猎 = 中心硬边界;普通狩猎 = 狩猎范围(刷怪框外扩)
		static bool InClearDomain(Player p, NPC n) => AnchorClear ? Norm(n.Center / 16f, HardX, HardY) <= 1f : InRange(p, n);

		// 这只怪现在为什么不追(null = 能追)。Nearest 和状态里的表共用
		static string SkipWhy(Player p, NPC n)
		{
			if (!Hostile(n)) return "不算敌怪";
			if (n.dontTakeDamage && n.type != Terraria.ID.NPCID.PirateShip) return "无敌";
			if (!ClearMode && _blacklist.TryGetValue(n.whoAmI, out uint until) && Main.GameUpdateCount < until) return $"拉黑中({(until - Main.GameUpdateCount) / 60 + 1} 秒)";
			// 12-02 K11:连续寻路失败那几只冷却一会儿(清场照样不拉黑,冷却完接着追)
			if (ClearMode && CoolLeft(n) is uint cl && cl > 0) return $"连着去不了,冷却中({cl / 60 + 1} 秒)";
			if (!InRange(p, n)) return "不在范围";
			if (!ClearMode && InWater(n) && !Nav.Game.NavSnapshot.WaterMode) return "在水里";
			if (n.type == Terraria.ID.NPCID.Antlion) return "蚁狮埋在沙里(走近了战斗会打)";
			if (Dig && InRock(n)) return "身子在实心块里(等它出来)";
			if (!ClearMode && DigHere(p) && TooFarToDig(p, n)) return "挖不过去:" + _lastSkip;
			if (EventTooDeep(p, n)) return "地表事件中,太深";
			if (!Dodge.InSiteHuntArea(p, n)) return "不在场地框";
			if (RegionOn && !NpcInRegion(n)) return "不在指定墙上";
			if (AnchorOn && !AnchorPick(n)) return !TypeOk(n) ? "不是指定的怪" : "不在定点范围";
			return null;
		}

		// 清场模式:这只怪从第几级办法起步(水里的至少 1 级,直线挖太远/头顶爬不上去的至少 2 级)
		static int ClearLevel(Player p, NPC n)
		{
			int lv = ClearFails(n.whoAmI);
			if (InWater(n) && !Nav.Game.NavSnapshot.WaterMode) lv = System.Math.Max(lv, 1);
			if (lv < 2 && Dig && TooFarToDig(p, n)) lv = 2;
			return lv;
		}

		// 每 CheckTicks 扫一遍:范围里有几只、几只能追,记每只进范围的时间
		static void ClearScan(Player p)
		{
			if (!ClearMode) { _clearPending = _clearInDomain = 0; return; }
			uint now = Main.GameUpdateCount;
			if (now - _clearScanAt < CheckTicks) return;
			_clearScanAt = now;
			int pend = 0, dom = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!Hostile(n) || n.realLife >= 0 && n.realLife != i || !InClearDomain(p, n))
				{
					_clearSeen.Remove(i);
					if (!n.active || _clearFails.TryGetValue(i, out var f) && f.type != n.type) _clearFails.Remove(i);
					continue;
				}
				dom++;
				if (!_clearSeen.TryGetValue(i, out var s) || s.type != n.type) _clearSeen[i] = (n.type, now);
				if (SkipWhy(p, n) == null) pend++;
			}
			_clearPending = pend; _clearInDomain = dom;
		}

		// 看得见这只怪、打得到的站位:怪周围 LosMinCells~LosMaxCells 格里能站、身子不泡水、到怪直线没挡、在硬边界里面;
		// 挑离人近的(同样近的挑离怪近的)
		static Point? LosSpot(Player p, NPC n)
		{
			var at = Feet(n);
			int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height - 1f) / 16f);
			Point? best = null; float bestSc = float.MaxValue;
			float hx = HardX - HardGuardCells - 3, hy = HardY - HardGuardCells - 3;
			for (int dx = -LosMaxCells; dx <= LosMaxCells; dx++)
				for (int dy = -LosMaxCells; dy <= LosMaxCells; dy++)
				{
					int d2 = dx * dx + dy * dy;
					if (d2 < LosMinCells * LosMinCells || d2 > LosMaxCells * LosMaxCells) continue;
					int x = at.X + dx, y = at.Y + dy;
					if (!CanStand(x, y) || BodyWet(x, y)) continue;
					if (AnchorOn && Norm(new Vector2(x + 1f, y - 0.5f), hx, hy) > 1f) continue;
					var body = new Vector2(x * 16f, (y - 2) * 16f);
					if (!Collision.CanHitLine(body, 20, 42, n.position, n.width, n.height)) continue;
					float sc = System.MathF.Sqrt((x - px) * (x - px) + (y - py) * (y - py)) + 0.5f * System.MathF.Sqrt(d2);
					if (sc < bestSc) { bestSc = sc; best = new Point(x, y); }
				}
			return best;
		}

		// 清场模式的 Go:按这只的失败次数挑办法。返回 true = 已发寻路(或已在站位上)
		static bool ClearGo(Player p, NPC n, string why)
		{
			int lv = ClearLevel(p, n);
			bool los = lv >= 3 && lv % 2 == 1;
			Point goal = _goal;
			if (los)
			{
				var spot = LosSpot(p, n);
				if (spot is Point sp) { goal = sp; _statLosNavs++; }
				else los = false;
			}
			// 站位在硬边界外(怪贴着边):改去硬边界里看得见它的地方
			else if (AnchorOn && Norm(new Vector2(goal.X + 1f, goal.Y - 0.5f), HardX - HardGuardCells - 3, HardY - HardGuardCells - 3) > 1f && LosSpot(p, n) is Point inner)
			{ goal = inner; los = true; _statLosNavs++; }
			_goal = goal;
			var feet = new Point((int)(p.Center.X / 16f), (int)((p.position.Y + p.height - 1f) / 16f));
			if (System.Math.Abs(_goal.X - feet.X) + System.Math.Abs(_goal.Y - feet.Y) <= 3)
			{
				StopOurNav("已经在站位上");
				Last = $"in range of {n.TypeName}, waiting for a clear look";
				// 站在站位上 SpotBlindTicks 还看不见它:算一次失败,下次换办法(飞的怪一会儿就飞过来,别半秒升一级)
				if (Combat.CanSeeTarget(p, n) || _blindWho != n.whoAmI) { _blindWho = n.whoAmI; _blindSince = Main.GameUpdateCount; }
				else if (Main.GameUpdateCount - _blindSince >= SpotBlindTicks)
				{
					NoteClearFail(n.whoAmI, $"站位上 {SpotBlindTicks / 60} 秒看不见");
					_blindSince = Main.GameUpdateCount;
					// 12-02 K11:站在站位上一直看不见(怪被墙/实心块包着)也算一次"没打成",人不挪就会攒到 hunt_stuck
					NoteNavFail(p, n.whoAmI, "no_line_of_sight", $"站位上 {SpotBlindTicks / 60} 秒看不见", false);
					if (_stuckHoldUntil > Main.GameUpdateCount) return true;
				}
				return true;
			}
			bool dig = Dig && (lv == 0 ? DigHere(p) : !EventHold(p, out _) && HasPick());   // 12-05:没镐清场也不按挖算
			int capAll = lv == 0 ? DigCapCells : lv == 1 ? ClearCap1 : ClearCap2;
			int cap = capAll - _targetDug;
			if (cap < 10) { _targetDug = 0; cap = capAll; }   // 这只额度用完了:清场不放弃,重给一份
			bool place = lv >= 2;
			bool water = lv >= 1 || Wet(p);
			int dist = (int)(Vector2.Distance(p.Center, n.Center) / 16f);
			_navAt = Main.GameUpdateCount;
			_ourNav = true;
			_statNavs++;
			_lastNavDig = dig;
			string how = $"清场第 {lv} 级({LevelLabel(lv)}){(los ? " 去看得见它的站位" : "")}";
			// 12-02 K11:状态里带上这只上次为什么没打成(以前一直只写 "going to 地狱蝙蝠",看不出在反复失败)
			string lastWhy = _clearFails.TryGetValue(n.whoAmI, out var lf) && lf.type == n.type && lf.fails > 0 ? $", failed {lf.fails}x, last: {lf.last}" : "";
			if (!dig)
			{
				_ourDig = false;
				DiagLog.Write($"[hunt] {why}:去打 {n.TypeName} {dist}格 怪在({_tgtAt.X},{_tgtAt.Y}) 站到({_goal.X},{_goal.Y}) {how},不挖({NoDigWhy(p)})");
				Last = $"going to {n.TypeName} {dist} (clear L{lv}{lastWhy})";
				RecedingNav.Start(_goal.X, _goal.Y, RecedingNav.Mode.Near, noMine: true, noBuild: !place, ignoreWater: water);
				return true;
			}
			var guard = Nav.Game.DigGuard.ForHunt(p, System.Math.Max(RadiusCells, dist) + 40);
			_ourDig = true;
			_statDigNavs++;
			if (place) _statPlaceNavs++;
			DiagLog.Write($"[hunt] {why}:去打 {n.TypeName} {dist}格 怪在({_tgtAt.X},{_tgtAt.Y}) 站到({_goal.X},{_goal.Y}) {how}:能挖 {cap} 格{(place ? "、能放方块" : "")};禁挖区 {guard.Summary}");
			Last = $"digging to {n.TypeName} {dist} (clear L{lv}{lastWhy})";
			RecedingNav.Start(_goal.X, _goal.Y, RecedingNav.Mode.Near, noMine: false, noBuild: false, corridor: dist > 60, noPlace: !place, ignoreWater: water, digGuard: guard, digCap: cap);
			return true;
		}

		static string ClearJson(Player p)
		{
			string esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
			var sb = new StringBuilder();
			sb.Append("{\"on\":").Append(ClearMode ? "true" : "false").Append(",\"enabled\":").Append(ClearOn ? "true" : "false")
				.Append(",\"in_domain\":").Append(_clearInDomain).Append(",\"pending\":").Append(_clearPending)
				.Append(",\"fails\":").Append(_statClearFails).Append(",\"los_navs\":").Append(_statLosNavs).Append(",\"place_navs\":").Append(_statPlaceNavs)
				.Append(",\"caps\":[").Append(DigCapCells).Append(',').Append(ClearCap1).Append(',').Append(ClearCap2).Append(']');
			// 12-02 K11:连续失败计数、上次失败原因(几秒前)、hunt_stuck 发过几次、卡住后还要等几秒
			uint nowT = Main.GameUpdateCount;
			sb.Append(",\"fail_streak\":").Append(_failStreak).Append(",\"last_fail\":\"").Append(esc(_lastFail)).Append('"')
			  .Append(",\"last_fail_s_ago\":").Append(_lastFailAt > 0 && nowT >= _lastFailAt ? (int)((nowT - _lastFailAt) / 60) : -1)
			  .Append(",\"stuck_events\":").Append(_statStuckEvents)
			  .Append(",\"stuck_hold_s\":").Append(_stuckHoldUntil > nowT ? (int)((_stuckHoldUntil - nowT) / 60) + 1 : 0)
			  .Append(",\"cooling\":").Append(_clearCool.Count(kv => kv.Key >= 0 && kv.Key < Main.maxNPCs && Main.npc[kv.Key].active && Main.npc[kv.Key].type == kv.Value.type && kv.Value.until > nowT));
			if (ClearMode && p != null && p.active)
			{
				uint now = Main.GameUpdateCount;
				var rows = new List<(float d, string json)>();
				int oldest = 0;
				for (int i = 0; i < Main.maxNPCs; i++)
				{
					var n = Main.npc[i];
					if (!Hostile(n) || n.realLife >= 0 && n.realLife != i || !InClearDomain(p, n)) continue;
					float dc = AnchorOn ? Vector2.Distance(n.Center / 16f, AnchorTile) : 0f, dp = Vector2.Distance(n.Center, p.Center) / 16f;
					int age = _clearSeen.TryGetValue(i, out var s) && s.type == n.type ? (int)((now - s.since) / 60) : 0;
					oldest = System.Math.Max(oldest, age);
					var f = Feet(n);
					string skip = SkipWhy(p, n) ?? "";
					string lastFail = _clearFails.TryGetValue(i, out var cf) && cf.type == n.type ? cf.last : "";
					rows.Add((dp, $"{{\"who\":{i},\"name\":\"{esc(n.TypeName)}\",\"at\":[{f.X},{f.Y}],\"from_center\":{(int)dc},\"from_me\":{(int)dp},\"age_s\":{age},\"fails\":{ClearFails(i)},\"last_fail\":\"{esc(lastFail)}\",\"target\":{(i == _target ? "true" : "false")},\"skip\":\"{esc(skip)}\"}}"));
				}
				sb.Append(",\"oldest_s\":").Append(oldest).Append(",\"list\":[").Append(string.Join(",", rows.OrderBy(r => r.d).Take(30).Select(r => r.json))).Append(']');
			}
			return sb.Append('}').ToString();
		}
	}
}
