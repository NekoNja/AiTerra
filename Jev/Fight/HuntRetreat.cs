using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【狩猎脱战】(12-01 清单 2 下半:11-30 传奇档鱼在雪原地下狩猎半小时倒 8 次,一路追进冰雪蝙蝠 + 亡灵维京海盗的怪群,没有主动脱离)。
	// 触发(每 CheckTicks 查一次):血 < RetreatHp(默认 40%),或者视野里(人周围 ±ViewX × ±ViewY 格、看得见或 12 格内)的敌怪 ≥ RetreatCrowd(默认 6 只)。
	// 撤退:停掉狩猎自己的寻路、不找新怪,往"来路"撤 —— 狩猎开着时每秒记一次人站过的地方(面包屑),挑 5 秒以前走过、离人 20~80 格、
	//   附近怪最少的那一点(走过的路一定走得通);没有合适的面包屑就往怪少的那一边横着撤 45 格。不挖不搭(来路是现成的)。
	//   战斗和走位照常(边撤边打、躲),只是狩猎不再往怪堆里走。
	// 结束:撤满 RetreatSeconds(默认 30 秒)且血回到 ResumeHp(默认 70%)才接着狩猎;血一直回不上来,RetreatMaxSeconds(180 秒)后也接着。
	// agent 发了别的任务(存箱、捡东西……)撤退让开。
	// 参数:/hunt {"retreat_hp":0.4,"retreat_crowd":6,"retreat_seconds":30,"resume_hp":0.7};"retreat":false 关掉(retreat_hp 0 = 不按血撤,retreat_crowd 0 = 不按怪多撤)
	// 回包 hunt.retreat:次数、按血/按怪多各几次、现在撤没撤、撤去哪;每次开始撤推 hunt_retreat 事件
	public static partial class HuntMode
	{
		// 12-01 主播:"脱战撤退不要" —— 默认关,/hunt {"retreat":true} 才开
		public static bool RetreatOn = false;
		public static float RetreatHp = 0.4f, ResumeHp = 0.7f;
		public static int RetreatCrowd = 6, RetreatSeconds = 30;
		const int RetreatMaxSeconds = 180;
		const int ViewX = 50, ViewY = 30, CloseCells = 12;
		const int RtCrumbTicks = 60, RtCrumbKeep = 90, RtCrumbMinAge = 5 * 60;
		const int RetreatMinCells = 20, RetreatMaxCells = 80, RtCrumbCrowdCells = 20, SideCells = 45;
		const int CrowdCooldownTicks = 15 * 60, HpCooldownTicks = 5 * 60;

		static readonly List<(Point at, uint tick)> _rtCrumbs = new();
		static uint _lastCrumb, _retreatCheck, _retreatStart, _retreatEnd;
		static bool _retreating, _retreatNav, _retreatFallbackTried, _retreatSide;
		static Point _retreatGoal;
		static string _retreatWhy = "", _retreatLast = "";
		static int _statRetreats, _statRetreatHp, _statRetreatCrowd;

		static Point PlayerFeet(Player p) => new((int)(p.Center.X / 16f), (int)((p.position.Y + p.height - 1f) / 16f));

		// 视野里的敌怪(蠕虫只算头;隔着墙又不近的不算)
		public static int CrowdCount(Player p, Point? around = null, int rx = ViewX, int ry = ViewY, bool needSight = true)
		{
			var c = around ?? PlayerFeet(p);
			int n = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!Hostile(npc) || npc.realLife >= 0 && npc.realLife != i) continue;
				var f = Feet(npc);
				int dx = System.Math.Abs(f.X - c.X), dy = System.Math.Abs(f.Y - c.Y);
				if (dx > rx || dy > ry) continue;
				if (needSight && dx > CloseCells && dy > CloseCells
					&& !Collision.CanHitLine(p.position, p.width, p.height, npc.position, npc.width, npc.height)) continue;
				n++;
			}
			return n;
		}

		static bool RetreatNavLive() => _retreatNav && RecedingNav.Active && RecedingNav.RequestedWx == _retreatGoal.X && RecedingNav.RequestedWy == _retreatGoal.Y;

		// 每帧(狩猎开着)调。返回 true = 正在撤退,这一帧狩猎别的都不做
		static bool RetreatTick(Player p)
		{
			uint now = Main.GameUpdateCount;
			if (!_retreating && now - _lastCrumb >= RtCrumbTicks && p.velocity.Y == 0f)
			{
				_lastCrumb = now;
				_rtCrumbs.Add((PlayerFeet(p), now));
				if (_rtCrumbs.Count > RtCrumbKeep) _rtCrumbs.RemoveAt(0);
			}
			if (_retreating) return RetreatRunning(p, now);
			if (!RetreatOn || now - _retreatCheck < CheckTicks) return false;
			_retreatCheck = now;
			float hpFrac = p.statLife / (float)System.Math.Max(1, p.statLifeMax2);
			bool lowHp = RetreatHp > 0f && hpFrac < RetreatHp && now - _retreatEnd >= HpCooldownTicks;
			int crowd = RetreatCrowd > 0 ? CrowdCount(p) : 0;
			bool mob = RetreatCrowd > 0 && crowd >= RetreatCrowd && now - _retreatEnd >= CrowdCooldownTicks;
			if (!lowHp && !mob) return false;
			// agent 自己的任务在跑:不抢导航(它要撤自己会停)
			if (NavYield.AgentBusy() != null) return false;
			StartRetreat(p, lowHp, crowd, hpFrac);
			return true;
		}

		static void StartRetreat(Player p, bool lowHp, int crowd, float hpFrac)
		{
			StopOurNav("脱战撤退");
			_target = -1;
			_retreating = true;
			_retreatStart = Main.GameUpdateCount;
			_retreatFallbackTried = false;
			_statRetreats++;
			if (lowHp) _statRetreatHp++; else _statRetreatCrowd++;
			_retreatWhy = lowHp ? $"血只剩 {(int)(hpFrac * 100)}%(< {(int)(RetreatHp * 100)}%)" : $"视野里 {crowd} 只敌怪(≥ {RetreatCrowd})";
			string how = PickRetreat(p, false, out _retreatGoal);
			GoRetreat(p);
			_retreatLast = $"{_retreatWhy},{how}";
			DiagLog.Write($"[hunt] 脱战撤退第 {_statRetreats} 次:{_retreatLast};撤 {RetreatSeconds} 秒、血回到 {(int)(ResumeHp * 100)}% 再接着狩猎");
			EventBus.Emit("hunt_retreat", "{\"count\":" + _statRetreats + ",\"why\":\"" + HttpServerSystem.JsonEscPublic(_retreatWhy) + "\",\"goal\":[" + _retreatGoal.X + "," + _retreatGoal.Y + "]"
				+ ",\"hp\":" + p.statLife + ",\"crowd\":" + crowd
				+ ",\"hint\":\"" + HttpServerSystem.JsonEscPublic($"狩猎自动脱战:{_retreatLast}。不找新怪,撤 {RetreatSeconds} 秒且血回到 {(int)(ResumeHp * 100)}% 自动接着打;要马上接着打发 /hunt {{\"retreat\":false}} 关掉脱战") + "\"}");
		}

		static void GoRetreat(Player p)
		{
			_retreatNav = true;
			// 来路是走过的:不挖不搭。横着撤的那趟(没有合适的面包屑/来路走不通)允许按狩猎的禁挖区挖 20 格(不坐晶塔)
			if (!_retreatSide)
				RecedingNav.Start(_retreatGoal.X, _retreatGoal.Y, RecedingNav.Mode.Near, noMine: true, noBuild: true, corridor: false, noPlace: true, ignoreWater: Wet(p));
			else
				RecedingNav.Start(_retreatGoal.X, _retreatGoal.Y, RecedingNav.Mode.Near, noMine: false, noBuild: true, corridor: false, noPlace: true, ignoreWater: Wet(p),
					digGuard: Nav.Game.DigGuard.ForHunt(p, SideCells + 40), digCap: 20);
		}

		// 挑撤退点:面包屑(来路)里离人 RetreatMinCells~RetreatMaxCells 格、附近怪最少的;side = 只用横着撤
		static string PickRetreat(Player p, bool sideOnly, out Point goal)
		{
			var me = PlayerFeet(p);
			uint now = Main.GameUpdateCount;
			int bestScore = int.MaxValue; Point best = default; bool found = false; int bestCrowd = 0, bestDist = 0;
			if (!sideOnly)
				foreach (var (at, tick) in _rtCrumbs)
				{
					if (now - tick < RtCrumbMinAge) continue;
					int d = System.Math.Max(System.Math.Abs(at.X - me.X), System.Math.Abs(at.Y - me.Y));
					if (d < RetreatMinCells || d > RetreatMaxCells) continue;
					int c = CrowdCount(p, at, RtCrumbCrowdCells, RtCrumbCrowdCells, false);
					int score = c * 40 - System.Math.Min(d, 60);
					if (score < bestScore) { bestScore = score; best = at; found = true; bestCrowd = c; bestDist = d; }
				}
			_retreatSide = !found;
			if (found) { goal = best; return $"往来路撤到 ({best.X},{best.Y})({bestDist} 格外,那附近 {bestCrowd} 只怪)"; }
			// 没有合适的来路:往怪少的那边横着撤
			int left = 0, right = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!Hostile(npc) || npc.realLife >= 0 && npc.realLife != i) continue;
				var f = Feet(npc);
				if (System.Math.Abs(f.X - me.X) > ViewX || System.Math.Abs(f.Y - me.Y) > ViewY) continue;
				if (f.X < me.X) left++; else right++;
			}
			int dir = left <= right ? -1 : 1;
			int gx = System.Math.Clamp(me.X + dir * SideCells, 50, Main.maxTilesX - 50);
			goal = FindStand(gx, me.Y) ?? new Point(gx, me.Y);
			return $"往{(dir < 0 ? "左" : "右")}边(那边 {(dir < 0 ? left : right)} 只、另一边 {(dir < 0 ? right : left)} 只)撤到 ({goal.X},{goal.Y})";
		}

		static bool RetreatRunning(Player p, uint now)
		{
			int secs = (int)((now - _retreatStart) / 60);
			float hpFrac = p.statLife / (float)System.Math.Max(1, p.statLifeMax2);
			string busy = NavYield.AgentBusy();
			if (busy != null) { EndRetreat(p, $"agent 的任务 {busy} 在跑,撤退让开"); return false; }
			if (!RetreatOn) { EndRetreat(p, "脱战关了"); return false; }
			// 死了复活/回城/传送了:离撤退点 200 格以上就不撤了
			var feet = PlayerFeet(p);
			if (System.Math.Abs(feet.X - _retreatGoal.X) + System.Math.Abs(feet.Y - _retreatGoal.Y) > 200) { EndRetreat(p, "人离撤退点 200 格以上(死过/回城/传送了)"); return false; }
			if (_retreatNav && !RetreatNavLive())
			{
				_retreatNav = false;
				string stop = RecedingNav.LastStop ?? "";
				if (RecedingNav.Active) DiagLog.Write($"[hunt] 撤退那趟寻路被别的寻路接过去了,原地等血");
				else if (stop != "done" && stop != "stopped" && !_retreatFallbackTried)
				{
					// 来路走不通:改往怪少的那边横着撤一次
					_retreatFallbackTried = true;
					string how = PickRetreat(p, true, out _retreatGoal);
					DiagLog.Write($"[hunt] 撤退寻路没到({stop} {RecedingNav.LastDetail}),改成{how}");
					_retreatLast = $"{_retreatWhy},{how}";
					GoRetreat(p);
				}
			}
			if (secs >= RetreatSeconds && hpFrac >= ResumeHp) { EndRetreat(p, $"撤了 {secs} 秒,血回到 {(int)(hpFrac * 100)}%"); return false; }
			if (secs >= RetreatMaxSeconds) { EndRetreat(p, $"撤了 {secs} 秒血还只有 {(int)(hpFrac * 100)}%,不等了"); return false; }
			Last = $"retreating ({_retreatWhy}) {secs}s, hp {(int)(hpFrac * 100)}% → wait {RetreatSeconds}s & {(int)(ResumeHp * 100)}%";
			IdleReset(p);
			return true;
		}

		static void EndRetreat(Player p, string why)
		{
			if (RetreatNavLive()) RecedingNav.Stop();
			_retreatNav = false;
			_retreating = false;
			_retreatEnd = Main.GameUpdateCount;
			_rtCrumbs.Clear();   // 撤到的地方当新起点
			_lastCheck = 0;
			IdleReset(p);
			DiagLog.Write($"[hunt] 脱战结束:{why},接着狩猎");
		}

		// 狩猎关掉/重开时清
		static void RetreatReset()
		{
			if (RetreatNavLive()) RecedingNav.Stop();
			_retreating = _retreatNav = false;
			_rtCrumbs.Clear();
			_statRetreats = _statRetreatHp = _statRetreatCrowd = 0;
			_retreatLast = "";
		}

		static string RetreatJson()
		{
			var p = Main.LocalPlayer;
			int crowd = p != null && p.active && !p.dead ? CrowdCount(p) : 0;
			string esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
			string inv(float f) => f.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
			return "{\"on\":" + (RetreatOn ? "true" : "false") + ",\"retreat_hp\":" + inv(RetreatHp) + ",\"retreat_crowd\":" + RetreatCrowd
				+ ",\"retreat_seconds\":" + RetreatSeconds + ",\"resume_hp\":" + inv(ResumeHp)
				+ ",\"count\":" + _statRetreats + ",\"by_hp\":" + _statRetreatHp + ",\"by_crowd\":" + _statRetreatCrowd
				+ ",\"retreating\":" + (_retreating ? "true" : "false")
				+ ",\"seconds\":" + (_retreating ? (int)((Main.GameUpdateCount - _retreatStart) / 60) : 0)
				+ ",\"goal\":" + (_retreating ? "[" + _retreatGoal.X + "," + _retreatGoal.Y + "]" : "null")
				+ ",\"crowd_now\":" + crowd + ",\"last\":\"" + esc(_retreatLast) + "\"}";
		}
	}
}
