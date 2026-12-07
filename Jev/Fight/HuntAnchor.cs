using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【定点狩猎 / 锚点模式】(11-26 主播:"优化定点狩猎模式,改成地下狩猎刷怪模式+定点模式,例如刷蜘蛛洞里的蜘蛛套:
	// 指定一个点为中心点,人物不会离开这个点200格范围外,到达150格时尝试返回,但是允许额外追出50格子,来防止狩猎把人拉的很远")。
	// /hunt {"mode":"anchor","center":"here"|[x,y]|{"x":..,"y":..},"soft":150,"chase":50,"target_npcs":["黑隐士"],"until_item":{"name":"蜘蛛牙","count":30}}
	// 地下狩猎(挖、刷怪框、导航、换刷怪点)全部照旧,只在上面加一圈"绳子":
	//   - 距离:人的中心(格)到中心点那一格的中心。默认欧氏距离;soft_x/soft_y、chase_x/chase_y 分开给时是椭圆(横竖各自的半轴);
	//     "metric":"box" 改成横竖分开比(|dx|≤软边界横、|dy|≤软边界竖,矩形)。
	//   - 软边界内:正常找怪打怪。选新目标只挑【怪本身在软边界内】的(刷怪框里、软边界外的怪不当目标)。
	//   - 出了软边界:不再挑新目标。手上正在追/正在打的那只(怪还在硬边界内)可以接着追、接着打;没在打就往回走(软回程),
	//     路上有怪打上身(看得见、25 格内或贴身)照样先打,打完接着回。
	//   - 碰到硬边界(软边界 + 追击余量,默认 200 格;为了不越线,提前 HardGuardCells 格、并按速度预判 HardLookFrames 帧):
	//     放弃这只怪(拉黑 GiveUpTicks),立刻发回中心的寻路(硬回程)。硬回程每帧都管:不为弹幕停、不为"怪贴过来"停(FightBreak 放行,
	//     Combat 照样边走边开火),走位、躲弹幕、被击退推出去的也一样拉回来。
	//   - 回程(软/硬)走到"回到中心范围"(默认软边界的一半,"back" 可改)才算回来,中间不挑新目标。
	//   - 只打指定的怪(target_npcs:中文名/英文内部名/id;名字一样的墙上形态一起算,比如黑隐士 163/238、墙壁爬虫 164/165);
	//     攒够某样东西就停(until_item,和 /farm 的 want 一样按身上数量算,另加虚空袋),停了发 hunt_done 事件。
	// 不管的情况(文档里写了):boss 在场(狩猎整个让给走位)、agent 自己的任务在跑(NavYield.AgentBusy)、氧气保护接管、战斗关着。
	public static partial class HuntMode
	{
		public static bool AnchorOn;
		static Point _anchor;
		public static int SoftX = 150, SoftY = 150, ChaseX = 50, ChaseY = 50;
		// 回到中心范围(格,0 = 软边界的一半)
		public static int BackCells = 0;
		public static bool AnchorBoxMetric;
		public static int HardX => SoftX + ChaseX;
		public static int HardY => SoftY + ChaseY;
		const int HardGuardCells = 4, HardLookFrames = 12;
		// 追着的那只最远让它在硬边界里面 KeepInsideCells 格(人一般站在怪旁边,怪贴着硬边界时人已经碰线了)
		const int KeepInsideCells = 8;
		// 换刷怪点、巡逻点:离软边界还有 SpotInsideCells 格以上
		const int SpotInsideCells = 20;
		const int GiveUpTicks = 60 * 15;
		const int ReturnDigCap = 80;
		const int ReturnStuckTicks = 600;
		static int _leash;                   // 0 = 不在回程;1 = 软回程;2 = 硬回程
		static bool _anchorNav;              // 现在这趟 _ourNav 是回中心的
		static Point _anchorGoal;
		static uint _anchorNavAt, _leashSince;
		static int _returnTries;
		static float _retStartDist;
		static int _aReturnOutward;
		static Vector2 _retIdleAt;
		static uint _retIdleSince;
		static int _retIdleDug;
		static HashSet<int> _onlyTypes;
		static string _onlyLabel = "";
		static int _untilItem, _untilCount, _untilHave0;
		static string _untilLabel = "";
		public static string AnchorDone = "";
		// 统计(每帧采样):离中心的最大值、分段时长、各种回程次数
		static float _aMax;
		static string _aMaxAt = "";
		static readonly long[] _aHist = new long[6];
		static readonly int[] HistEdges = { 50, 100, 150, 175, 200 };
		static long _aFrames, _aOverSoftFrames, _aOverHardFrames;
		static int _aSoftReturns, _aHardReturns, _aGaveUp, _aReturnFails, _aReturnStucks, _aReturnsDone, _aSkipOutside;
		static uint _aSince;

		// 给别的模块(走位、战斗)问的只读接口:定点狩猎开着、这个点(px)在不在硬边界(减提前量)里
		public static bool LeashOn => On && AnchorOn;
		public static bool LeashAllows(Vector2 worldPx) => !LeashOn || Norm(worldPx / 16f, HardX - HardGuardCells, HardY - HardGuardCells) <= 1f;
		// 定点狩猎开着、人在中心范围里、不在回程:站着等刷怪是正常的(挂机看门狗 AfkWatch 用,别报 hunt_stuck)
		public static bool AnchorHolding => LeashOn && Main.LocalPlayer is Player lp && lp.active && (_respawnHold || _leash == 0 && !PlayerOutsideSoft(lp));

		// 【死在中心这片:复活后先缓一缓,连死两次就停】(11-27 联机第五天 克:地牢里被魔教徒狱火烧死,复活后定点狩猎马上把人拉回中心,
		// 在同一处又被烧死一次)。死的那一刻(狩猎开着、定点模式、人在硬边界里)记一笔:
		//   复活后不回中心,等血回到 RespawnHpFrac(复活只有半血)、至少 RespawnHoldMinTicks,最多等 RespawnHoldMaxTicks,再回;
		//   DeathWindowTicks 内在这片死了 DeathsToStop 次 → 狩猎关掉,发 hunt_done(why=died_twice),原因里写死在哪、怎么死的、附近有什么怪
		const float RespawnHpFrac = 0.9f;
		const int RespawnHoldMinTicks = 60 * 5, RespawnHoldMaxTicks = 60 * 120, DeathWindowTicks = 60 * 60 * 10, DeathsToStop = 2;
		static readonly List<uint> _anchorDeaths = new();
		static string _lastDeath = "";
		static bool _respawnHold;
		static uint _respawnAt;

		// StateSnapshotPlayer.Kill 调(本机玩家死的那一刻,人还在死的地方)
		public static void OnDeath(Player p, Terraria.DataStructures.PlayerDeathReason src)
		{
			if (!On || !AnchorOn || p == null) return;
			uint now = Main.GameUpdateCount;
			var me = p.Center / 16f;
			float d = Vector2.Distance(me, AnchorTile);
			string by = "";
			try { by = src?.GetDeathText(p.name)?.ToString() ?? ""; } catch { }
			var foes = new List<(float d, string n)>();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!Hostile(n)) continue;
				float nd = Vector2.Distance(p.Center, n.Center) / 16f;
				if (nd <= 50f) foes.Add((nd, $"{n.TypeName}{(int)nd}格"));
			}
			string near = string.Join("、", foes.OrderBy(f => f.d).Take(3).Select(f => f.n));
			_lastDeath = $"死在 ({(int)me.X},{(int)me.Y}) 离中心 {d:0} 格{(by.Length > 0 ? "," + by : "")}{(near.Length > 0 ? ",附近:" + near : "")}";
			if (Norm(me, HardX, HardY) > 1f) { DiagLog.Write($"[hunt] 定点狩猎:{_lastDeath}(在硬边界外,不算死在这片)"); return; }
			_anchorDeaths.RemoveAll(t => now - t > DeathWindowTicks);
			_anchorDeaths.Add(now);
			if (_anchorDeaths.Count >= DeathsToStop)
			{
				AnchorDone = $"died_twice: {DeathWindowTicks / 3600} 分钟内在定点狩猎这片死了 {_anchorDeaths.Count} 次,狩猎停了(最后一次{_lastDeath})。换个中心、或先把那只怪处理掉/穿好防具再开";
				DiagLog.Write($"[hunt] 定点狩猎:{AnchorDone}");
				EventBus.Emit("hunt_done", "{\"why\":\"died_twice\",\"deaths\":" + _anchorDeaths.Count + ",\"hint\":\"" + HttpServerSystem.JsonEscPublic(AnchorDone) + "\"}");
				_anchorDeaths.Clear();
				_respawnHold = false;
				SetOn(false);
				Last = "stopped: " + AnchorDone;
				return;
			}
			_respawnHold = true; _respawnAt = 0;
			DiagLog.Write($"[hunt] 定点狩猎:{_lastDeath}(这片 {DeathWindowTicks / 3600} 分钟内第 {_anchorDeaths.Count} 次);复活后等血回到 {RespawnHpFrac:P0} 再回中心,再死一次就停");
		}

		// 复活冷却中:true = 这一帧不回中心、不找怪
		static bool RespawnHoldTick(Player p)
		{
			if (!_respawnHold) return false;
			uint now = Main.GameUpdateCount;
			if (_respawnAt == 0) { _respawnAt = now; if (_ourNav) StopOurNav("刚复活,先不回中心"); _target = -1; _leash = 0; _anchorNav = false; }
			uint since = now - _respawnAt;
			bool hpOk = p.statLife >= p.statLifeMax2 * RespawnHpFrac;
			if (since < RespawnHoldMinTicks || !hpOk && since < RespawnHoldMaxTicks)
			{
				Last = $"anchor respawn cooldown: hp {p.statLife}/{p.statLifeMax2}, back to center at {RespawnHpFrac:P0} (waited {since / 60}s, max {RespawnHoldMaxTicks / 60}s); last death: {_lastDeath}";
				return true;
			}
			_respawnHold = false;
			DiagLog.Write($"[hunt] 复活冷却结束(等了 {since / 60} 秒,血 {p.statLife}/{p.statLifeMax2}{(hpOk ? "" : ",没回满但到了上限")}),回中心;上次{_lastDeath}");
			return false;
		}
		// 硬回程在跑:FightBreak 不停下打
		public static bool LeashRushing => On && AnchorOn && _leash == 2 && _anchorNav && _ourNav;

		static Vector2 AnchorTile => new(_anchor.X + 0.5f, _anchor.Y + 0.5f);
		static float Norm(Vector2 tiles, float rx, float ry)
		{
			float dx = (tiles.X - _anchor.X - 0.5f) / System.MathF.Max(1f, rx), dy = (tiles.Y - _anchor.Y - 0.5f) / System.MathF.Max(1f, ry);
			return AnchorBoxMetric ? System.MathF.Max(System.MathF.Abs(dx), System.MathF.Abs(dy)) : System.MathF.Sqrt(dx * dx + dy * dy);
		}
		static int BackX => BackCells > 0 ? System.Math.Min(BackCells, SoftX) : System.Math.Max(10, SoftX / 2);
		static int BackY => BackCells > 0 ? System.Math.Min(BackCells, SoftY) : System.Math.Max(10, SoftY / 2);
		static bool TypeOk(NPC n) => _onlyTypes == null || _onlyTypes.Contains(n.type);

		// 选新目标:怪在软边界里、是要打的那种
		static bool AnchorPick(NPC n)
		{
			if (!TypeOk(n)) return false;
			// 12-01 清场:硬边界(默认 200 格)里的都挑,不只软边界
			if (Norm(n.Center / 16f, ClearOn ? HardX : SoftX, ClearOn ? HardY : SoftY) > 1f) { _aSkipOutside++; return false; }
			// 有优先表时,顺手清场的(不在表里的)只打中心范围(back)里的:清掉占刷怪名额的就够了,别被它们一路带离墙前
			// (11-26 实测按墙那轮:追丛林蝙蝠/黄蜂到离中心 130 格,蜘蛛墙都在中心附近)
			if (PriorityOn && PriorityLevel(n) == 0 && (Norm(n.Center / 16f, BackX, BackY) > 1f || !CleanupNear(n))) { _aSkipOutside++; return false; }
			return true;
		}
		// 选目标加分(越大越靠后):怪离中心超过"回来范围"的部分 × AnchorScoreK,同样近的先打靠中心的,少往边上跑
		const float AnchorScoreK = 0.4f;
		static float AnchorScore(NPC n) => System.MathF.Max(0f, Vector2.Distance(n.Center / 16f, AnchorTile) - System.MathF.Max(BackX, BackY)) * AnchorScoreK;
		// 接着追的那只:还在硬边界里面 KeepInsideCells 格
		static bool AnchorKeep(NPC n) => TypeOk(n) && Norm(n.Center / 16f, ClearOn ? HardX : HardX - KeepInsideCells, ClearOn ? HardY : HardY - KeepInsideCells) <= 1f;
		// 换刷怪点/巡逻的落点:软边界里面 SpotInsideCells 格
		static bool SpotInAnchor(int x, int y) => Norm(new Vector2(x + 1f, y - 0.5f), System.Math.Max(10, SoftX - SpotInsideCells), System.Math.Max(10, SoftY - SpotInsideCells)) <= 1f;
		static bool PlayerOutsideSoft(Player p) => Norm(p.Center / 16f, SoftX, SoftY) > 1f;

		// 12-02 鱼1:回包写清楚这次实际用的中心、从哪来("here" = 人现在的位置,"given" = 请求给的坐标)、换之前是哪
		public static Point AnchorCenter => _anchor;
		public static string CenterFrom = "";
		public static Point? CenterPrev;

		public static void SetAnchor(Player p, int? x, int? y)
		{
			CenterPrev = AnchorOn ? _anchor : null;
			_anchor = x.HasValue && y.HasValue ? new Point(x.Value, y.Value) : new Point((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f));
			CenterFrom = x.HasValue && y.HasValue ? "given" : "here";
			// 【换中心:旧的回中心寻路/追怪一起停】(12-01 直播鱼 1:发 {"center":"here"} 后人还往 3123 格外的旧中心走,
			// 被一路拽回海边;回包也还是旧的 "anchor hard return to (6044,1670)")。以前只改了 _anchor,
			// 正在跑的那趟寻路(目标是旧中心/旧中心附近的怪)照走,Last 也要等下一帧才变
			if (_ourNav) StopOurNav(CenterPrev is Point cp && cp != _anchor ? $"定点狩猎换中心 ({cp.X},{cp.Y})→({_anchor.X},{_anchor.Y})" : "定点狩猎重设中心");
			_anchorNav = false; _anchorNavAt = 0; _leashSince = 0; _retIdleSince = 0; _retStartDist = 0f;
			_target = -1; _noNewTargets = false;
			AnchorOn = true;
			_leash = 0; _returnTries = 0; AnchorDone = "";
			Last = $"anchor center set to ({_anchor.X},{_anchor.Y}) ({(CenterFrom == "here" ? "player position" : "given")}){(CenterPrev is Point pv && pv != _anchor ? $", was ({pv.X},{pv.Y})" : "")}, {Vector2.Distance(p.Center / 16f, AnchorTile):0} from center";
			_anchorDeaths.Clear(); _respawnHold = false; _lastDeath = "";   // 11-27:换了中心,死亡记录重算
			_relocVisited.Clear(); _crumbs.Clear(); _retFailedGoals.Clear();
			ResetAnchorStats();
			PickAnchorWall();   // 记下中心的背景墙(HuntWall.cs)
			_untilHave0 = _untilItem > 0 ? CountHave(p, _untilItem) : 0;
			DiagLog.Write($"[hunt] 定点狩猎 中心 ({_anchor.X},{_anchor.Y}){(x.HasValue ? "" : "(人现在的位置)")} 软边界 {SoftX}{(SoftY != SoftX ? "×" + SoftY : "")} 格、追击余量 {ChaseX}{(ChaseY != ChaseX ? "×" + ChaseY : "")}、硬边界 {HardX}{(HardY != HardX ? "×" + HardY : "")}、回到 {BackX} 格算回来,{(AnchorBoxMetric ? "横竖分开比" : "欧氏距离")}"
				+ $"{(_onlyTypes != null ? ",只打 " + _onlyLabel : "")}{(_untilItem > 0 ? $",攒够 {_untilLabel} {_untilCount} 个停(现有 {_untilHave0})" : "")};人离中心 {Vector2.Distance(p.Center / 16f, AnchorTile):0} 格");
		}

		public static void ClearAnchor(string why)
		{
			if (!AnchorOn) return;
			if (_anchorNav && _ourNav) StopOurNav("定点狩猎关了");
			// 12-02 鱼18:关了以后状态里别还挂着 "anchor hard return to …"(Last 要等下一次 Tick 才变,狩猎关着就一直不变)
			_target = -1;
			AnchorOn = false; _leash = 0; _anchorNav = false; _anchorNavAt = 0; _respawnHold = false; _anchorDeaths.Clear(); _noNewTargets = false;
			Last = On ? $"anchor off ({why}), hunting goes on around the player" : "off";
			CenterFrom = ""; CenterPrev = null;
			DiagLog.Write($"[hunt] 定点狩猎 关:{why}(最远离中心 {_aMax:0} 格)");
		}

		// null = 设好了;否则是错误说明。空表 / "off" = 不限
		public static string SetOnly(IList<string> names)
		{
			if (names == null || names.Count == 0 || names.Count == 1 && names[0].Trim().ToLowerInvariant() is "" or "off" or "all" or "不限")
			{ _onlyTypes = null; _onlyLabel = ""; return null; }
			var set = new HashSet<int>();
			var labels = new List<string>();
			int count = Terraria.ModLoader.NPCLoader.NPCCount;
			foreach (var raw in names)
			{
				string q = (raw ?? "").Trim();
				if (q.Length == 0) continue;
				var hit = new List<int>();
				if (int.TryParse(q, out int id)) { if (id > 0 && id < count) hit.Add(id); }
				else
				{
					// 先找名字完全一样的(中文显示名或英文内部名),没有再找包含的
					for (int t = 1; t < count; t++)
					{
						string zh = Lang.GetNPCNameValue(t) ?? "";
						string en = Terraria.ID.NPCID.Search.TryGetName(t, out string e) ? e : "";
						if (zh == q || string.Equals(en, q, System.StringComparison.OrdinalIgnoreCase)) hit.Add(t);
					}
					if (hit.Count == 0)
						for (int t = 1; t < count; t++)
						{
							string zh = Lang.GetNPCNameValue(t) ?? "";
							string en = Terraria.ID.NPCID.Search.TryGetName(t, out string e) ? e : "";
							if (zh.Length > 0 && zh.Contains(q) || en.Length > 0 && en.IndexOf(q, System.StringComparison.OrdinalIgnoreCase) >= 0) hit.Add(t);
						}
				}
				if (hit.Count == 0) return "unknown_npc(" + q + ")";
				foreach (int t in hit) set.Add(t);
				labels.Add(q + "[" + string.Join(",", hit) + "]");
			}
			_onlyTypes = set; _onlyLabel = string.Join(" ", labels);
			DiagLog.Write($"[hunt] 只打 {_onlyLabel}");
			return null;
		}

		public static void SetUntil(Player p, int item, int count)
		{
			_untilItem = item > 0 ? item : 0;
			_untilCount = System.Math.Max(1, count);
			_untilLabel = item > 0 ? Lang.GetItemNameValue(item) : "";
			_untilHave0 = item > 0 && p != null && p.active ? CountHave(p, item) : 0;
			AnchorDone = "";
			if (item > 0) DiagLog.Write($"[hunt] 攒够 {_untilLabel} {_untilCount} 个就停(现有 {_untilHave0})");
		}

		// 身上(58 格)+ 虚空袋
		static int CountHave(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) n += p.inventory[i].stack;
			if (p.bank4?.item != null) foreach (var it in p.bank4.item) if (it != null && !it.IsAir && it.type == type) n += it.stack;
			return n;
		}

		static void ResetAnchorStats()
		{
			_aMax = 0f; _aMaxAt = "";
			for (int i = 0; i < _aHist.Length; i++) _aHist[i] = 0;
			_aFrames = _aOverSoftFrames = _aOverHardFrames = 0;
			_aSoftReturns = _aHardReturns = _aGaveUp = _aReturnFails = _aReturnStucks = _aReturnsDone = _aSkipOutside = _aReturnOutward = _aReturnsPartial = 0;
			_aSince = Main.GameUpdateCount;
		}

		static void Sample(Player p, Vector2 me, float dCells)
		{
			_aFrames++;
			if (_anchorWall > 0 && PlayerOnWall(p)) _aOnWallFrames++;
			NoteCrumb(p);
			if (dCells > _aMax) { _aMax = dCells; _aMaxAt = $"({(int)me.X},{(int)me.Y}) 帧{Main.GameUpdateCount} {(_leash == 2 ? "硬回程" : _leash == 1 ? "软回程" : "")}"; }
			int b = 0;
			while (b < HistEdges.Length && dCells >= HistEdges[b]) b++;
			_aHist[b]++;
			if (Norm(me, SoftX, SoftY) > 1f) _aOverSoftFrames++;
			if (Norm(me, HardX, HardY) > 1f)
			{
				if (_aOverHardFrames == 0) DiagLog.Write($"[hunt] 定点狩猎:人出了硬边界!离中心 {dCells:0} 格 在 ({(int)me.X},{(int)me.Y}) 速度 ({p.velocity.X:0.0},{p.velocity.Y:0.0}) 回程状态 {_leash}");
				_aOverHardFrames++;
			}
		}

		// 返回 true = 这一帧定点狩猎接管了(回程中),Tick 后面不再找怪
		static bool AnchorTick(Player p)
		{
			// 11-27:刚在这片死过,复活后先等血回上来再回中心(也不进统计:人在出生点,离中心远是正常的)
			if (RespawnHoldTick(p)) return true;
			uint now = Main.GameUpdateCount;
			var me = p.Center / 16f;
			float dCells = Vector2.Distance(me, AnchorTile);
			Sample(p, me, dCells);

			// 回中心那趟结束了
			if (_anchorNav && _ourNav && !OurNavLive())
			{
				_ourNav = false; _anchorNav = false;
				if (_ourDig) { _statDug += Nav.Game.NavRunner.DugCells; _ourDig = false; }
				string stop = RecedingNav.LastStop ?? "";
				if (RecedingNav.Active) DiagLog.Write($"[hunt] 回中心那趟被别的寻路(去 ({RecedingNav.RequestedWx},{RecedingNav.RequestedWy}))接过去");
				else if (stop != "done" && stop != "stopped")
				{
					_aReturnFails++; _returnTries++;
					HuntNavLog.Record(p, $"定点狩猎回中心({(_leash == 2 ? "硬" : "软")}回程)", _anchorGoal, stop, RecedingNav.LastDetail, _lastNavDig, ReturnDigCap, 0, Nav.Game.NavRunner.LastPlanExpanded, null);
					DiagLog.Write($"[hunt] 回中心 ({_anchorGoal.X},{_anchorGoal.Y}) 失败:{stop} {RecedingNav.LastDetail}(第 {_returnTries} 次{(_lastNavDig ? ",挖着去的" : ",不挖")})");
					_retFailedGoals.Add(_anchorGoal);
					// 软回程失败、人已经在软边界里:不再硬往中心挤,接着在这里打(11-26 实测:(5500,1540) 那片回中心连败 30 次,10 分钟只打了 33 只)
					if (_leash == 1 && !PlayerOutsideSoft(p))
					{
						DiagLog.Write($"[hunt] 软回程走不通,但人已经在软边界里(离中心 {dCells:0} 格),不回了,接着打");
						_leash = 0; _returnTries = 0; _aReturnsPartial++;
						IdleReset(p);
					}
				}
				else if (stop == "done") _returnTries = 0;
			}
			if (_anchorNav && !_ourNav) _anchorNav = false;

			// 攒够了就停
			if (_untilItem > 0 && now % CheckTicks == 0)
			{
				int have = CountHave(p, _untilItem);
				if (have >= _untilCount)
				{
					AnchorDone = $"攒够 {_untilLabel} {have}/{_untilCount}(这次多了 {have - _untilHave0})";
					DiagLog.Write($"[hunt] 定点狩猎完成:{AnchorDone},狩猎关掉");
					EventBus.Emit("hunt_done", "{\"why\":\"until_item\",\"item\":" + _untilItem + ",\"have\":" + have + ",\"count\":" + _untilCount + ",\"hint\":\"" + HttpServerSystem.JsonEscPublic(AnchorDone + ";定点狩猎已停") + "\"}");
					SetOn(false);
					Last = "done: " + AnchorDone;
					return true;
				}
			}

			// 回到中心范围了
			if (_leash != 0 && Norm(me, BackX, BackY) <= 1f)
			{
				if (_anchorNav && _ourNav) StopOurNav("回到中心范围");
				_anchorNav = false;
				DiagLog.Write($"[hunt] 回到中心范围(离中心 {dCells:0} 格 ≤ {BackX}),{(_leash == 2 ? "硬" : "软")}回程用了 {(now - _leashSince) / 60} 秒");
				_leash = 0; _returnTries = 0; _aReturnsDone++;
				IdleReset(p);
			}

			// 碰到硬边界(提前量 + 速度预判)
			float hx = HardX - HardGuardCells, hy = HardY - HardGuardCells;
			bool hardHit = Norm(me, hx, hy) > 1f || Norm(me + p.velocity * (HardLookFrames / 16f), hx, hy) > 1f;
			if (hardHit && _leash != 2)
			{
				string gave = "";
				// 12-01 清场:不拉黑,记一次失败(下次去硬边界里看得见它的站位打)
				if (_target >= 0) { if (ClearOn) NoteClearFail(_target, "追到硬边界"); else _blacklist[_target] = now + GiveUpTicks; _aGaveUp++; gave = NameOf(_target); }
				int ct = Combat.Target;
				if (ct >= 0 && ct != _target && Hostile(Main.npc[ct])) { if (ClearOn) NoteClearFail(ct, "追到硬边界"); else _blacklist[ct] = now + GiveUpTicks; gave += (gave.Length > 0 ? "、" : "") + Main.npc[ct].TypeName; }
				_target = -1;
				if (_ourNav && !_anchorNav) StopOurNav("碰到硬边界");
				_leash = 2; _aHardReturns++; _leashSince = now; _returnTries = 0; _anchorNavAt = 0; _retFailedGoals.Clear();
				DiagLog.Write($"[hunt] 定点狩猎碰到硬边界:离中心 {dCells:0} 格(硬边界 {HardX},提前 {HardGuardCells} 格){(gave.Length > 0 ? $",放弃 {gave}({(ClearOn ? "不拉黑,下次换站位" : $"拉黑 {GiveUpTicks / 60} 秒")})" : "")},马上回中心");
			}
			if (_leash == 2) { EnsureReturn(p, dCells); return true; }

			if (PlayerOutsideSoft(p))
			{
				// 正在打/正在追的那只还在硬边界里:让它接着追、接着打
				if (_leash == 0 && Engaged(p, true)) { _noNewTargets = true; return false; }
				// 12-01 清场:硬边界里还有能追的怪,不软回程,接着打(ClearScan 每半秒数一次)
				if (_leash == 0 && ClearOn && _clearPending > 0) { _noNewTargets = false; return false; }
				if (_leash == 0)
				{
					_leash = 1; _aSoftReturns++; _leashSince = now; _returnTries = 0; _anchorNavAt = 0; _retFailedGoals.Clear();
					if (_ourNav && !_anchorNav) StopOurNav("出了软边界");
					_target = -1;
					DiagLog.Write($"[hunt] 定点狩猎出了软边界:离中心 {dCells:0} 格 > {SoftX},没在打,往回走");
				}
			}
			if (_leash == 1)
			{
				// 软回程路上只为贴身的怪停(Tick 后面"已经在打"那条停下寻路交给走位),打完接着回;
				// 远一点看得见的 Combat 边走边打就行(11-26 实测:25 格内看得见就停,怪多的地方一趟回程被打断 4 次,半天回不去)
				if (Dodge.FoeClose(p) && Engaged(p, false)) { _noNewTargets = true; return false; }
				EnsureReturn(p, dCells);
				return true;
			}
			_noNewTargets = false;
			return false;
		}
		static bool _noNewTargets;

		// 在打:和 Tick 里"已经在打"同一个判断(战斗目标看得见、25 格内,或贴身),怪还在硬边界里;
		// allowChase:狩猎自己正在追的那只(还在硬边界里)也算
		static bool Engaged(Player p, bool allowChase)
		{
			int t = Combat.Target;
			if (t >= 0 && Hostile(Main.npc[t]) && AnchorKeep(Main.npc[t])
				&& (Dodge.FoeClose(p) || Combat.CanSeeTarget(p, Main.npc[t]) && Vector2.Distance(p.Center, Main.npc[t].Center) <= EngageCells * 16f)) return true;
			return allowChase && _ourNav && !_anchorNav && !_patrolling && _target >= 0 && Hostile(Main.npc[_target]) && AnchorKeep(Main.npc[_target]);
		}

		static void EnsureReturn(Player p, float dCells)
		{
			uint now = Main.GameUpdateCount;
			string kind = _leash == 2 ? "hard" : "soft";
			string busy = NavYield.AgentBusy();
			if (busy != null) { Last = $"anchor {kind} return waiting: agent task {busy} ({dCells:0} from center)"; return; }
			if (_ourNav && _anchorNav && OurNavLive())
			{
				// 【回程往外带】(11-26 实测:软回程不挖时走廊绕了 58 个航点的远路,先往外走,人从 160 格被带到 186 格)。
				// 回程路线先往外绕一点是常事(洞是弯的),只要不出硬边界就让它走;到了硬边界(提前一半提前量)还在往外,就停掉,换另一种(挖/不挖)
				float g2 = HardGuardCells / 2f;
				bool atHard = Norm(p.Center / 16f, HardX - g2, HardY - g2) > 1f;
				if (atHard && dCells > _retStartDist + 1f)
				{
					_aReturnOutward++; _returnTries++;
					DiagLog.Write($"[hunt] 回中心那趟把人往外带了(开始 {_retStartDist:0} 格 → 现在 {dCells:0} 格{(atHard ? ",到硬边界了" : "")}),停掉换{(_lastNavDig ? "不挖" : "挖着")}去");
					StopOurNav("回程往外带");
					_anchorNav = false; _anchorNavAt = 0; _retIdleSince = 0;
					return;
				}
				// 回程卡住:ReturnStuckTicks 没挪 3 格、不在规划、没在挖 → 停掉换一种(挖/不挖)重来
				int dug = Nav.Game.NavRunner.DugCells;
				// 停下打怪(FightBreak 暂停,只有软回程会)不算卡住
				bool progress = Vector2.Distance(p.Center, _retIdleAt) > 3f * 16f || dug != _retIdleDug || Nav.Game.NavRunner.Planning || Nav.Game.NavRunner.FightPaused || p.itemAnimation > 0 && p.HeldItem.pick > 0;
				if (progress || _retIdleSince == 0) { _retIdleAt = p.Center; _retIdleSince = now; _retIdleDug = dug; }
				else if (now - _retIdleSince > ReturnStuckTicks)
				{
					_aReturnStucks++; _returnTries++;
					HuntNavLog.Record(p, $"定点狩猎回中心 {ReturnStuckTicks / 60} 秒没挪动", _anchorGoal, "stuck", RecedingNav.LastDetail, _lastNavDig, ReturnDigCap, 0, Nav.Game.NavRunner.LastPlanExpanded, null);
					StopOurNav($"回中心 {ReturnStuckTicks / 60} 秒没挪动");
					_anchorNav = false; _anchorNavAt = 0; _retIdleSince = 0;
					return;
				}
				Last = $"anchor {kind} return to ({_anchorGoal.X},{_anchorGoal.Y}), {dCells:0} from center{(Nav.Game.NavRunner.Planning ? " (planning)" : "")}";
				return;
			}
			// 别人(捡掉落、直通车……)在寻路:等它
			if (!_ourNav && (RecedingNav.Active || Nav.Game.NavRunner.Busy)) { Last = $"anchor {kind} return waiting: someone else navigating ({dCells:0} from center)"; return; }
			// 失败了隔一会儿再试(1、2、3…5 秒)
			uint wait = (uint)System.Math.Min(300, 30 + _returnTries * 60);
			if (_anchorNavAt > 0 && now - _anchorNavAt < wait) { Last = $"anchor {kind} return retry in {(wait - (now - _anchorNavAt)) / 60 + 1}s ({dCells:0} from center)"; return; }
			if (_ourNav) StopOurNav("改回中心");
			// 回程目标:先挑最近的"脚印"(中心范围里真站过的落脚点,走过来过的多半走得回去),失败的换下一个;都不行再去中心
			var goal = NearestCrumb(p, false) ?? FindStand(_anchor.X, _anchor.Y + 1) ?? FindStand(_anchor.X, _anchor.Y) ?? new Point(_anchor.X, _anchor.Y);
			// 地下:头一趟挖着去(按粗走廊分段,直线近,不绕远路;11-26 实测不挖的走廊先往外绕);失败/往外带一次换只走现成的路,再失败换回来。
			// 地表(或 dig 关着)一直只走现成的路
			bool dig = Dig && Underground(p) && _returnTries % 2 == 0;
			_target = -1; _patrolling = false; _relocating = false;
			_goal = goal; _anchorGoal = goal;
			_ourNav = true; _anchorNav = true; _ourFly = false;
			_navAt = _anchorNavAt = now;
			_ourDig = dig; _lastNavDig = dig; _targetDug = 0;
			_retIdleAt = p.Center; _retIdleSince = now; _retIdleDug = 0;
			_retStartDist = dCells;
			_statNavs++;
			if (dig) _statDigNavs++;
			DiagLog.Write($"[hunt] {(_leash == 2 ? "硬" : "软")}回程:回中心 ({goal.X},{goal.Y}) 离中心 {dCells:0} 格{(dig ? $" 挖着去(最多 {ReturnDigCap} 格)" : " 只走现成的路")}(第 {_returnTries + 1} 趟)");
			Last = $"anchor {kind} return to ({goal.X},{goal.Y}), {dCells:0} from center";
			if (!dig) { RecedingNav.Start(goal.X, goal.Y, RecedingNav.Mode.Near, noMine: true, noBuild: true, ignoreWater: Wet(p)); return; }
			var guard = Nav.Game.DigGuard.ForHunt(p, (int)dCells + 40);
			// 近的一次规划到底;远的(> 60 格)按粗走廊分段,不然一次规划 4 秒常常算不完
			RecedingNav.Start(goal.X, goal.Y, RecedingNav.Mode.Near, noMine: false, noBuild: false, corridor: dCells > 60f, noPlace: true, ignoreWater: Wet(p), digGuard: guard, digCap: ReturnDigCap);
		}

		static string F(float v, string fmt = "0.0") => v.ToString(fmt, CultureInfo.InvariantCulture);

		static string AnchorJson()
		{
			var p = Main.LocalPlayer;
			string esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
			string head = $"{{\"on\":{(AnchorOn ? "true" : "false")},\"center\":[{_anchor.X},{_anchor.Y}],\"soft\":[{SoftX},{SoftY}],\"chase\":[{ChaseX},{ChaseY}],\"hard\":[{HardX},{HardY}],\"back\":[{BackX},{BackY}]"
				+ $",\"metric\":\"{(AnchorBoxMetric ? "box" : "euclid")}\",\"only\":\"{esc(_onlyLabel)}\",\"until\":" + (_untilItem > 0 ? $"{{\"item\":{_untilItem},\"name\":\"{esc(_untilLabel)}\",\"count\":{_untilCount},\"have\":{(p != null && p.active ? CountHave(p, _untilItem) : 0)},\"have_at_start\":{_untilHave0}}}" : "null")
				+ $",\"done\":\"{esc(AnchorDone)}\",\"recent_deaths\":{_anchorDeaths.Count},\"respawn_hold\":{(_respawnHold ? "true" : "false")},\"last_death\":\"{esc(_lastDeath)}\",\"wall\":" + WallJson(p);
			if (!AnchorOn) return head + "}";
			string now = "";
			if (p != null && p.active)
			{
				var me = p.Center / 16f;
				float dx = me.X - AnchorTile.X, dy = me.Y - AnchorTile.Y;
				string zone = Norm(me, HardX, HardY) > 1f ? "outside_hard" : Norm(me, SoftX, SoftY) > 1f ? "chase_band" : "inside";
				now = $",\"dist\":{F(Vector2.Distance(me, AnchorTile))},\"dx\":{F(dx)},\"dy\":{F(dy)},\"zone\":\"{zone}\"";
			}
			float min = System.MathF.Max(1f / 60f, (Main.GameUpdateCount - _aSince) / 3600f);
			string hist = string.Join(",", new[] { "0-50", "50-100", "100-150", "150-175", "175-200", "200+" }.Select((k, i) => $"\"{k}\":{F(_aHist[i] / 60f, "0")}"));
			return head + now + $",\"returning\":\"{(_leash == 2 ? "hard" : _leash == 1 ? "soft" : "none")}\",\"return_nav\":{(_anchorNav && _ourNav ? "true" : "false")}"
				+ $",\"stats\":{{\"minutes\":{F(min)},\"max_dist\":{F(_aMax)},\"max_at\":\"{esc(_aMaxAt)}\",\"seconds_by_dist\":{{{hist}}},\"seconds_outside_soft\":{F(_aOverSoftFrames / 60f, "0")},\"frames_outside_hard\":{_aOverHardFrames}"
				+ $",\"soft_returns\":{_aSoftReturns},\"hard_returns\":{_aHardReturns},\"returns_done\":{_aReturnsDone},\"gave_up\":{_aGaveUp},\"return_fails\":{_aReturnFails},\"return_stucks\":{_aReturnStucks},\"return_outward\":{_aReturnOutward},\"returns_partial\":{_aReturnsPartial},\"crumbs\":{_crumbs.Count},\"skipped_outside_soft\":{_aSkipOutside}}}}}";
		}
	}
}
