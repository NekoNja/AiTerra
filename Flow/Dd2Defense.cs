using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;

namespace AiTerra
{
	// 【撒旦军队一条龙】/dd2_start(docs/DD2_PLAN.md 3.7)。
	//   Buy(缺座子/水晶就找酒馆老板买)→ Place(没放过座子就放)→ Go(站到座子旁)→ Click(右键开打)
	//   → Defend(人站水晶上方,场地框;选目标见 Dd2Target)⇄ 波间(捡水晶身上的奖章、条件够就右键跳过 30 秒)
	//   → 死了:复活后回去(最多 MaxReturns 次)→ 输赢(原版公告/水晶动画,联机也认得,见 UpdateVerdict):等原版放完 10 秒动画结束事件
	//   → 等胜利奖章落地 → 水晶周围 40 格点名捡护卫奖章 → 捡怪掉的 → Done
	// 主播 11-09:用打机械三王的那座战斗平台,人站中间第 3 层。座子放底层(原版行人只认实心地,放平台层上开不了)
	// 判据都看世界事实:水晶 NPC 出来了且身上水晶少了一个、剩余休息帧变成 ≤60、Ongoing 变 false
	public static class Dd2Defense
	{
		enum Ph { Idle, Buy, Place, Go, Click, Mana, Sentry, Grab, Defend, Loot, Back, Dead, Return, Ending, EndMedals, EndLoot, Done }
		enum ClickFor { Start, Skip }

		public sealed class Options
		{
			public string Site;
			public int? X, Y;            // 座子中间列、最底行(也是右键点的那格)
			public int Crystals = 1;     // 身上没水晶时买几个
			public bool SkipWaits = true;
			public int MaxReturns = 2;
			public bool Force;
			public bool Buy = true;
			// 弩车(主播 11-09:"购买弩车炮,弩车守卫一侧,人物守卫另一侧")。身上有撒旦军队的哨兵就放;没有、奖章够就买一代弩车
			public bool Sentry = true;
			public int SentrySide;       // -1 左 / 1 右 / 0 自动(右边)
			public int SentryItem;       // 指定放哪个哨兵(物品 id);0 = 弩车优先
			public bool FlyerPost = true;  // 11-20:有飞的那几波远程站位离水晶最多 36 格(false = 照旧堵门口,对照用)
			public bool HuntMage = true;   // 11-20:最后一波只剩黑暗法师(或波次快满)时去它那边杀它
		}

		static Ph _ph = Ph.Idle;
		static Options _o = new();
		static Blueprint _site;
		static Point _click, _post, _clickStand;
		static ClickFor _clickFor;
		static int _frames, _subFrames, _tries, _deathsBase, _returns, _crystalsBefore, _buyItem, _buyCount, _buyWalks;
		static bool _huntWas, _boxOurs, _skipGaveUp, _medalSweepDone, _abandoned;
		static int _manaSweeps;   // 这次波间捡了几趟魔力(只用来记第一趟的日志)
		// 波间扫魔力的半径:两个门里离水晶远的那个 + 5 格(整条路);门还没出来按 60
		static float SweepCells() => _havePortals
			? System.Math.Max(System.Math.Abs(_portalL.X - _crystalCol), System.Math.Abs(_portalR.X - _crystalCol)) + 5f : 60f;
		static string _boxName = "";
		static Vector2 _lastCrystal;

		// 每波的账
		static int _wave, _waveStartTick, _crystalMin, _crystalHits, _lastCrystalLife, _hurtN, _hurtHp, _deaths;
		static uint _lastHurtTick;
		static int _lastPlayerLife;
		static readonly HashSet<int> _touched = new();
		static bool _warn50, _warn25;
		static int _runCrystalMin = int.MaxValue, _runHurtN, _runHurtHp, _medalsAtStart;
		static readonly List<string> _log = new();
		static readonly List<string> _waveLog = new();

		// ── 这场捡到了什么(11-20 BUGS 24:地狱烙印两次被自动拾取捡进背包,克只看了地上,报成"没掉")──
		// 开打那一刻记一份背包(主背包 0~57 + 虚空袋)每种东西的数量,结束时比一遍,多出来的就是这场捡到的
		// (以太魔力、护卫奖章、埃特尼亚水晶、钱另算,不列)。结果写进 task_done 的 reason 和 /dd2_status 的 picked_up
		static Dictionary<int, int> _bagAtStart;
		static string _pickedText = "";
		static readonly List<(int Type, int N)> _picked = new();

		static Dictionary<int, int> BagCounts(Player p)
		{
			var d = new Dictionary<int, int>();
			void Add(Item it) { if (it != null && !it.IsAir) d[it.type] = (d.TryGetValue(it.type, out int n) ? n : 0) + it.stack; }
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Add(p.inventory[i]);
			if (p.bank4?.item != null) foreach (var it in p.bank4.item) Add(it);
			return d;
		}

		static void SnapshotBag(Player p)
		{
			_bagAtStart = BagCounts(p);
			_picked.Clear(); _pickedText = "";
		}

		static void TallyPicked(Player p)
		{
			_picked.Clear(); _pickedText = "";
			if (_bagAtStart == null || p == null) return;
			foreach (var (type, n) in BagCounts(p))
			{
				if (type == Dd2.Mana || type == Dd2.Medal || type == Dd2.CrystalItem || type is >= Terraria.ID.ItemID.CopperCoin and <= Terraria.ID.ItemID.PlatinumCoin) continue;
				int gained = n - (_bagAtStart.TryGetValue(type, out int was) ? was : 0);
				if (gained > 0) _picked.Add((type, gained));
			}
			// 稀有的在前(原版 rare 高的先列),同档按数量
			_picked.Sort((a, b) =>
			{
				int ra = Terraria.ID.ContentSamples.ItemsByType.TryGetValue(a.Type, out var ia) ? ia.rare : 0;
				int rb = Terraria.ID.ContentSamples.ItemsByType.TryGetValue(b.Type, out var ib) ? ib.rare : 0;
				return ra != rb ? rb.CompareTo(ra) : b.N.CompareTo(a.N);
			});
			// 11-27 第五天 克 P0-1:以前写"地狱之剑×1",task_done 原因被 Supply.Parse 当成"缺 地狱之剑×1"跟队友要,
			// 鱼把刚捡的地狱之剑送了过来。改成"地狱之剑(1个)",不再长得像缺货清单(Supply 那边也改成只认"缺"后面那段,双保险)
			_pickedText = _picked.Count == 0 ? "没捡到东西(奖章、以太魔力另算)"
				: string.Join("、", _picked.Take(12).Select(x => $"{Lang.GetItemNameValue(x.Type)}({x.N}个)")) + (_picked.Count > 12 ? $" 等{_picked.Count}种" : "");
		}

		static List<(int Type, int N)> PickedNow(Player p)
		{
			if (IsRunning && p != null) TallyPicked(p);
			return _picked;
		}

		public static string Outcome = "idle";   // idle running won lost unknown stopped failed
		public static string Reason = "";
		public static bool IsRunning => _ph is not (Ph.Idle or Ph.Done);

		// ── 输赢和奖章的账(11-19 联机第五天 克 bug 1) ──
		// 第二场 T2 打赢了,结算报 lost、"奖章+0":联机客户端读不到 WonThisRun/LostThisRun(服务器变量),
		// 胜利动画放完原版把水晶清掉,以前看到"事件没了"就按输算;胜利的 15 枚和第 4、5 波的奖章都躺在水晶旁边没捡。
		// 现在:开打以后每帧按 Dd2Watch 记下的原版信号判(公告 > 原版标记 > 水晶第一次进哪种动画),判出来就不再守;
		// 结束后(不管输赢)去水晶周围 EndSweepCells 格捡护卫奖章;"奖章+N"按背包里真实多出来的数(买东西阶段不算)
		static uint _runStartTick;
		static bool _sawOngoing;
		static int _verdict;              // 1 赢 / -1 输 / 0 还不知道
		static string _verdictBy = "";
		static int _medalsPicked, _lastMedalCount, _endWaitFrames;
		static bool _downedAtStart;
		const int EndSweepCells = 40, EndMedalWaitTicks = 60 * 4, EndLoseWaitTicks = 40;
		// 还在守:原版事件在打、水晶还在,而且没判出输赢
		static bool Live => Dd2.Active && _verdict == 0;
		static bool DownedTier(int tier) => tier switch
		{
			1 => Terraria.GameContent.Events.DD2Event.DownedInvasionT1,
			2 => Terraria.GameContent.Events.DD2Event.DownedInvasionT2,
			3 => Terraria.GameContent.Events.DD2Event.DownedInvasionT3,
			_ => false,
		};

		// 每帧(人活着时):记水晶位置、数真实捡到的奖章、更新输赢判断
		static void Observe(Player p)
		{
			if (Dd2.CrystalNpc is NPC c) _lastCrystal = c.Center;
			if (Dd2.Ongoing) _sawOngoing = true;
			// 只数开打以后背包里奖章变多的那几帧;买东西阶段(酒馆老板送的 10 枚、买弩车花的 5 枚)不算捡到的
			int mc = Dd2.Count(p, Dd2.Medal);
			if (mc > _lastMedalCount && _ph != Ph.Buy && _sawOngoing) _medalsPicked += mc - _lastMedalCount;
			_lastMedalCount = mc;
			UpdateVerdict();
		}

		// 判输赢。信号都只认这一场开始(_runStartTick)以后的
		static void UpdateVerdict()
		{
			// 开打前不判:单机的 WonThisRun/LostThisRun 是上一场留下的,原版 StartInvasion 才清
			if (!_sawOngoing) return;
			uint t0 = System.Math.Max(1u, _runStartTick);
			int v = 0; string by = "";
			// 1) 原版公告最权威:服务器广播,人死着、离得远都收得到
			if (Dd2Watch.WinAnnounceTick >= t0) { v = 1; by = "原版胜利公告"; }
			else if (Dd2Watch.LoseAnnounceTick >= t0) { v = -1; by = "原版失败公告"; }
			// 2) 单机(以及将来跑在服务器上)原版自己的标记
			else if (Terraria.GameContent.Events.DD2Event.WonThisRun) { v = 1; by = "原版 WonThisRun"; }
			else if (Terraria.GameContent.Events.DD2Event.LostThisRun) { v = -1; by = "原版 LostThisRun"; }
			else
			{
				// 3) 水晶第一次进哪种动画(服务器同步的 ai[1]);两个都看到过按先出现的算
				//    (胜利动画放完那一帧联机客户端本地 checkDead 会把 ai[1] 从 2 改成 1)
				uint w = Dd2Watch.CrystalWinTick >= t0 ? Dd2Watch.CrystalWinTick : 0u;
				uint l = Dd2Watch.CrystalLoseTick >= t0 ? Dd2Watch.CrystalLoseTick : 0u;
				if (w > 0 && (l == 0 || w <= l)) { v = 1; by = "水晶放胜利动画(ai[1]=2)"; }
				else if (l > 0) { v = -1; by = "水晶碎裂动画(ai[1]=1)"; }
				// 4) 动画开始在这一场之前(动画放到一半才 /dd2_start 接上):看水晶现在的样子(事件还在打时 ai[1] 不会被本地改)
				else if (Dd2.Ongoing && Dd2.CrystalState == 2) { v = 1; by = "水晶正在放胜利动画(ai[1]=2)"; }
				else if (Dd2.Ongoing && Dd2.CrystalState == 1) { v = -1; by = "水晶正在碎裂(ai[1]=1)"; }
			}
			if (v == 0 || v == _verdict) return;
			bool first = _verdict == 0;
			Log(first ? $"判出{(v > 0 ? "赢" : "输")}了:{by}" : $"输赢改判 {(_verdict > 0 ? "赢" : "输")}→{(v > 0 ? "赢" : "输")}:{by}(原来按 {_verdictBy})");
			_verdict = v; _verdictBy = by;
			if (first) Emit("result", ",\"outcome\":\"" + (v > 0 ? "won" : "lost") + "\",\"by\":\"" + J(by) + "\",\"note\":\""
				+ (v > 0 ? $"打赢了,等原版放完动画掉胜利奖章(T{DD2EventTier()} {Dd2.WinMedals(DD2EventTier())} 枚)再去捡" : "水晶碎了,等原版结束事件再去捡地上的奖章") + "\"");
		}
		// 右键座子那几帧:Combat 不换手、不瞄(写法同 SummonJob.HoldsHand)
		public static bool HoldsHand => _ph is Ph.Click or Ph.Sentry;

		// ── 弩车 ──
		// 原版:撒旦军队的哨兵在事件里放一次扣 10 个以太魔力(GetRequiredDD2CrystalsToUse),事件外免费;
		// 开打时 StartInvasion → ClearAllTowersInGame 把场上的哨兵全清掉,所以只能开打以后放。
		// 开局水晶掉以太魔力(DropStarterCrystals),先捡再放。放的位置:光标离人横向 960px、竖向 600px 内(LimitPointToPlayerReachableArea),
		// 往下落到地面(FindSentryRestingSpot)。弩车射程 900px、箭穿透
		public static readonly int[] SentryItems = { 3818, 3819, 3820, 3824, 3825, 3826, 3829, 3830, 3831, 3832, 3833, 3834 };
		const int BallistaT1 = Terraria.ID.ItemID.DD2BallistraTowerT1Popper;   // 3824,5 枚奖章
		const int BallistaT1Medals = 5;
		const int SentryCells = 10;
		const int SentryMana = 10;
		static int _sentrySide, _sentryItem, _sentryBefore;
		static Point _sentrySpot;
		static bool _sentryTried;

		static int SentrySlot(Player p)
		{
			// 弩车优先(主播点名),其次别的哨兵,同种挑代数高的。
			// 11-09 bug:bestRank 以前从 -1 起,场上放了一个以后分数是负的(-50×已放个数),永远挑不出来 → 第 7 场起每场只放了开局那一个
			int best = -1, bestRank = int.MinValue;
			for (int i = 0; i < 50; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || System.Array.IndexOf(SentryItems, it.type) < 0) continue;
				// 场上已经放得多的那种往后排(轮着放);指定了 sentry_item 就只按它
				int rank = (_o.SentryItem > 0 ? (it.type == _o.SentryItem ? 1000 : 0) : -50 * PlacedCount(p, it.shoot))
					+ (it.type is >= 3824 and <= 3826 ? 10 : 0) + it.type % 3;
				if (rank > bestRank) { bestRank = rank; best = i; }
			}
			return best;
		}

		// 要不要去买一代弩车:开了弩车、身上没任何撒旦军队的哨兵、奖章够 5 枚(或者还没领过酒馆老板送的 10 枚)
		static bool NeedBallista(Player p) => _o.Sentry && _o.Buy && SentrySlot(p) < 0
			&& (Dd2.Count(p, Dd2.Medal) >= BallistaT1Medals || p.bartenderQuestLog == 0);

		// 原版:跟酒馆老板说话点"帮助"(Main.GUIChatDrawInner → Lang.BartenderHelpText),
		// 这个角色第一次点(bartenderQuestLog == 0)送 10 枚奖章(主播 11-09 提醒),之后不再送
		// 11-19:改成和 /npc_choose {"option":"help"} 共用 NpcInteraction.BartenderHelp(先开对话再点 —— 原版 Pre/OnChatButtonClicked
		// 按 Main.LocalPlayer.TalkNPC 找 NPC,没开对话时是 null)
		static void TakeBartenderGift(Player p, NPC n)
		{
			if (p.bartenderQuestLog != 0) return;
			var r = NpcInteraction.BartenderHelp(n, openTalk: true);
			Log(r.Why.Length > 0 ? $"酒馆老板的帮助没点成:{r.Why}" : $"点了酒馆老板的帮助:奖章 {r.Before} → {r.After}{(r.Gave && r.After - r.Before < 10 ? "(背包放不下的掉在脚下)" : "")}");
		}

		static int PlacedCount(Player p, int projType)
		{
			int n = 0;
			for (int i = 0; i < Main.maxProjectiles; i++)
				if (Main.projectile[i].active && Main.projectile[i].owner == p.whoAmI && Main.projectile[i].sentry && Main.projectile[i].type == projType) n++;
			return n;
		}

		// 【哨兵好了就用】(主播 11-09:"弩车不是好了就用"、"你不要管上限,上限不会在天国里面有限制的")。
		// 原版核对:Projectile.TurretShouldPersist 对撒旦军队的哨兵(663/665/667、677~679、688~693)返回 DD2Event.Ongoing,
		// WipableTurret 就是 false,Player.UpdateMaxTurrets 不清它们 —— 事件里不受 maxTurrets 限制,魔力够就能一直放。
		// 守的时候每 2 秒看一次:以太魔力够 10、身上有哨兵 → 再放一个(场上少的那种先放)。
		// 都放在弩车那一边:第 k 个离水晶 10 + 6·(k mod 6) 格(10~40 格,满了从头往里插)
		// 11-09 第八场:魔力攒到 32 一个没放 —— 以前只在 Defend 阶段、帧号整 120 那一帧看,主动捡魔力每秒把人切进 Grab,
		// 那一帧总落在 Grab 里。现在自己计时、每秒看一次,Defend/Grab/Loot/Back 都看,比捡魔力优先(停下手上的去放)
		static uint _nextSentryCheck;
		static void KeepSentries(Player p)
		{
			if (!_o.Sentry || Main.GameUpdateCount < _nextSentryCheck) return;
			_nextSentryCheck = Main.GameUpdateCount + 60;
			if (Dd2.Count(p, Dd2.Mana) < SentryMana) return;
			int from = SentrySlot(p);
			if (from < 0) return;
			if (IsAura(p.inventory[from].type) && AuraSpot(p) == null) return;   // 光环要人够得着门口
			// 弩车这类:先找好一个原版放得下、人够得着的位置,没有就不进放哨兵(11-20 主播#2:以前不找位置硬放,卡手)
			if (!IsAura(p.inventory[from].type) && BallistaSpot(p, p.inventory[from].type) == null) { NoSpot("弩车那边没有空位(原版不让哨兵叠着放)或人够不着"); return; }
			// 水晶危急:先打,等会儿再放(放一个只要十几帧,身边有怪照放;真贴脸了 TickSentry 里会让手)
			if (Dd2Target.InCrisis) { _nextSentryCheck = Main.GameUpdateCount + 120; return; }
			if (_ph == Ph.Grab && RecedingNav.Active) RecedingNav.Stop();
			if (_ph == Ph.Loot && LootSweep.IsRunning) LootSweep.Stop("先放哨兵");
			if (_ph == Ph.Back && RecedingNav.Active) RecedingNav.Stop();
			BeginSentry(p, OwnSentries(p));
		}

		// 【哨兵放不上就别卡手】(11-20 联机第六天 主播#2:"撒旦军团要修,哨兵卡手问题")。
		// 现场:鱼的弩车位置按"第 k 个离水晶 10+6·(k mod 6) 格"轮,放满 6 个以后第 7 个又回到 10 格那格 —— 那里已经有自己的弩车,
		// 原版 ItemCheck_CheckCanUse 里 WouldSpotOverlapWithSentry(IL 核对)不让哨兵叠着放,于是"弩车放了3次没放上(以太魔力16)",
		// 每次占手 6 秒(3×120 帧)、放弃后下一秒又来,一整波基本没出手。克的闪电光环也一样:光环位置只躲自己的哨兵,鱼的弩车在 3478,
		// 克要放 3476,连着 18 次放不上。
		// 原版规则(IL):光标点 → LimitPointToPlayerReachableArea(横 960px、竖 600px)→ FindSentryRestingSpot 从那格往下找到
		// x-1..x+1 有 SolidTile2 的第一行(worldY = 那一行顶)→ WouldSpotOverlapWithSentry(worldX, worldY, 光环?):
		// 拿 (worldX, worldY-8)、(worldX±16, worldY-8) 三个点看场上任何人的哨兵 hitbox(放光环时用整个 hitbox,放别的时把每个 hitbox 收成中间 30px 宽)。
		// 另外光环那三格 SolidTiles(x,x,y-2,y)、别的 SolidTile(x,y) 不能是实心;以太魔力 CountItem(3822) 要够 10。
		// 现在:放之前用同一套算一遍,放不下的位置不选;真按了还没放上,那格拉黑 30 秒、10 秒后再看,不连着重试
		const int SentryBusyCells = 6, SentryReachPxX = 940, SentryReachPxY = 580;
		const int SentryTryTicks = 50, SentryTries = 2, SentryRetryTicks = 600, BadSpotTicks = 60 * 30;
		static readonly Dictionary<int, uint> _badSpots = new();
		static string _noSpotNoted = "";
		static void NoSpot(string why)
		{
			_nextSentryCheck = Main.GameUpdateCount + 300;
			if (why != _noSpotNoted) { _noSpotNoted = why; Log($"先不放哨兵:{why},5 秒后再看"); }
		}

		static bool BadSpot(int x) => _badSpots.TryGetValue(x, out uint until) && Main.GameUpdateCount < until;

		// 哨兵在这格(光标放在 x,y-2)原版放不放得下。只看地形和场上的哨兵,不看人够不够得着
		static bool SentryFits(Player p, int itemType, int x, int y)
		{
			var sample = Terraria.ID.ContentSamples.ItemsByType.TryGetValue(itemType, out var it) ? it : null;
			if (sample == null || sample.shoot <= 0) return false;
			int cy = y - 2;
			if (!Predicates.InBounds(x - 1, cy) || !Predicates.InBounds(x + 1, cy)) return false;
			int gy = cy;
			while (gy < Main.maxTilesY - 10 && !WorldGen.SolidTile2(x, gy) && !WorldGen.SolidTile2(x - 1, gy) && !WorldGen.SolidTile2(x + 1, gy)) gy++;
			int worldX = x * 16 + 8, worldY = gy * 16;
			bool aura = sample.shoot is 688 or 689 or 690;
			if (Player.WouldSpotOverlapWithSentry(worldX, worldY, aura)) return false;
			int ty = worldY / 16 - 1;
			if (aura ? Collision.SolidTiles(x, x, ty - 2, ty) : WorldGen.SolidTile(x, ty, false)) return false;
			return true;
		}

		static bool SentryReach(Player p, int x, int y)
			=> System.Math.Abs(x * 16 + 8 - p.Center.X) <= SentryReachPxX && System.Math.Abs((y - 2) * 16 + 8 - p.Center.Y) <= SentryReachPxY;

		// 弩车放哪边:给了 sentry_side 按它;联机有队友在线就放自己守的那边(水晶旁第二道防线,人不再为弩车换边,BUGS 15);单人右边
		static int DefaultSentrySide(Player p)
		{
			if (_o.SentrySide != 0) return System.Math.Sign(_o.SentrySide);
			int m = MateOnlineSide(p);
			return m != 0 ? m : 1;
		}

		// 两人里谁离水晶近(横向):队友更近 = true;一样近按编号小的算近
		const int CrystalZoneCells = 8;
		static bool MateCloserToCrystal(Player p, float pxCrystal)
		{
			float mine = System.Math.Abs(p.Center.X - pxCrystal);
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.dead || m.whoAmI == p.whoAmI || p.team == 0 || m.team != p.team) continue;
				float d = System.Math.Abs(m.Center.X - pxCrystal);
				if (d < mine - 16f || System.Math.Abs(d - mine) <= 16f && m.whoAmI < p.whoAmI) return true;
			}
			return false;
		}

		// 在守撒旦的队友是不是都比我离水晶(横向)远出 cells 格以上(没有这样的队友 = false)
		const int MateFarCells = 25;
		static bool MateFarther(Player p, float pxCrystal, int cells)
		{
			float mine = System.Math.Abs(p.Center.X - pxCrystal);
			bool any = false;
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.dead || m.whoAmI == p.whoAmI || p.team == 0 || m.team != p.team || !MateInDd2(m)) continue;
				any = true;
				if (System.Math.Abs(m.Center.X - pxCrystal) <= mine + cells * 16f) return false;
			}
			return any;
		}

		// 【有飞的那几波,远程站位往里收】(11-20 主播#3/#4 守塔优先级、飞行怪)。第六天 6 场 T2 的日志:第 4~7 波水晶掉的血
		// 几乎都是天国飞龙撞的(第四场第 5 波 47 下 6000→1986、第六场第 7 波 26 下 →379)。飞龙不走地面、不理门口的人,
		// 克站在门口(离水晶 88 格,叶绿连弩够 37 格)只能看着它飞过去,"回防水晶:左边 天国飞龙 100%…人要7.1秒",
		// 跑回去打完又"往门口推",42 秒来回 10 趟。现在:这一波见过飞的、我又是远程(按 weapon_priority 的职业;没登记按手上最强的武器),
		// 门口站位离水晶最多 FlyerOutCells 格 —— 飞过头顶的在射程里、水晶也在射程里,回防只要 2 秒;近战照旧堵门
		const int FlyerOutCells = 36;
		static bool _flyerWave;
		static string _flyerName = "";
		static bool RangedMe(Player p)
		{
			string cls = WeaponPriority.ClassOf(p);
			if (cls is "ranged" or "magic" or "summon") return true;
			if (cls is "melee" or "yoyo") return false;
			Item best = null;
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.damage <= 0 || it.consumable || it.ammo > 0 || it.pick > 0 || it.axe > 0 || it.hammer > 0) continue;
				if (best == null || it.damage > best.damage) best = it;
			}
			return best != null && (best.DamageType.CountsAsClass(Terraria.ModLoader.DamageClass.Ranged) || best.DamageType.CountsAsClass(Terraria.ModLoader.DamageClass.Magic));
		}
		static bool FlyerPost(Player p) => _flyerWave && _o.FlyerPost && RangedMe(p);

		// 弩车(非光环)的位置:弩车那一边离水晶 SentryCells~40 格,每 3 格一个候选(两台弩车按原版收窄的 30px 判,隔 3 格放得下),
		// 挑原版放得下、人够得着、没拉黑的里离水晶最近的
		static Point? BallistaSpot(Player p, int itemType)
		{
			if (_crystalCol == 0 && Dd2.CrystalNpc is NPC c) _crystalCol = (int)(c.Center.X / 16f);
			if (_crystalCol == 0) return null;
			int side = _sentrySide != 0 ? _sentrySide : DefaultSentrySide(p);
			for (int d = SentryCells; d <= 46; d += 3)
			{
				int x = _crystalCol + side * d;
				if (BadSpot(x) || !SentryReach(p, x, _click.Y) || !SentryFits(p, itemType, x, _click.Y)) continue;
				return new Point(x, _click.Y);
			}
			return null;
		}

		// 【主动捡以太魔力】(主播 11-09:"没有去主动拾取天国魔力"、"在天国里是天国魔力优先")。守的时候每秒看一次:
		// 身上不到 ManaCap、GrabCells 格内地上有魔力、没在回防、水晶不危急、人血 ≥ 一半 → 走过去捡(寻路时 Combat 照样开火),
		// 最多 GrabTicks 帧,捡完回守。身边有怪也去(魔力优先)
		const int ManaCap = 100, GrabCells = 20, GrabTicks = 240;
		static void TryGrabMana(Player p)
		{
			if (Main.GameUpdateCount % 60 != 0 || _home || _rushNav || Dd2Target.InCrisis || Dd2.Count(p, Dd2.Mana) >= ManaCap) return;
			// 另一边有怪过了 35%(快要转边了)先不捡,别跑远
			if ((_side < 0 ? _maxR : _maxL) >= 0.35f) return;
			if (p.statLife < p.statLifeMax2 / 2) return;
			GrabLaneMana(p, GrabCells);
		}

		// 去捡离人最近的、路上的一个以太魔力(两个门之间、离桥面 LaneRows 行内;桥下谷底的不管)。maxCells 格内没有 = false
		// 11-09 第十六场:波间用 LootSweep 扫整条路,它先去捡桥下谷底 (3744,349) 的怪物肉,一走 1000 多帧到下一波,魔力 64 个一个没捡
		const int LaneRows = 8;
		static bool OnLane(Item it) => _havePortals && System.Math.Abs(it.Center.Y / 16f - _click.Y) <= LaneRows
			&& it.Center.X / 16f >= System.Math.Min(_portalL.X, _portalR.X) - 3 && it.Center.X / 16f <= System.Math.Max(_portalL.X, _portalR.X) + 3;

		static int LaneMana()
		{
			int n = 0;
			for (int i = 0; i < Main.maxItems; i++)
				if (Main.item[i].active && Main.item[i].type == Dd2.Mana && OnLane(Main.item[i])) n += Main.item[i].stack;
			return n;
		}

		// sweep=false:去离人最近的那个(打的时候顺手捡)。
		// sweep=true(波间):沿路扫 —— 先去离人近的那一头最靠边的魔力,路过的原版自己吸;到了再去另一头。
		// 11-09 第十七场:波间一个一个走,30 秒只捡十来个,路上的魔力 19 → 75 越积越多
		static int _grabLimit = GrabTicks;
		static bool GrabLaneMana(Player p, float maxCells, bool sweep = false)
		{
			Item near = null, lo = null, hi = null; float nd = float.MaxValue;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (!it.active || it.type != Dd2.Mana || !OnLane(it)) continue;
				float d = Vector2.Distance(it.Center, p.Center);
				if (d < nd && d < maxCells * 16f) { nd = d; near = it; }
				if (lo == null || it.Center.X < lo.Center.X) lo = it;
				if (hi == null || it.Center.X > hi.Center.X) hi = it;
			}
			if (near == null) return false;
			var target = near;
			if (sweep && lo != null && hi != null)
				target = System.Math.Abs(p.Center.X - lo.Center.X) <= System.Math.Abs(p.Center.X - hi.Center.X) ? lo : hi;
			_ph = Ph.Grab; _subFrames = 0; _grabLimit = sweep ? SweepGrabTicks : GrabTicks;
			RecedingNav.Start((int)(target.Center.X / 16f), (int)(target.Center.Y / 16f), RecedingNav.Mode.Pickup);
			return true;
		}
		const int SweepGrabTicks = 60 * 15;

		static void TickGrab(Player p)
		{
			if (!Live) { if (RecedingNav.Active) RecedingNav.Stop(); BeginEnding(); return; }
			if (++_subFrames < _grabLimit && RecedingNav.Active) return;
			if (RecedingNav.Active) RecedingNav.Stop();
			_ph = Ph.Defend;
		}

		static int OwnSentries(Player p)
		{
			int n = 0;
			for (int i = 0; i < Main.maxProjectiles; i++)
				if (Main.projectile[i].active && Main.projectile[i].owner == p.whoAmI && Main.projectile[i].sentry) n++;
			return n;
		}

		const int ClickTicks = 120, ClickTries = 3;
		const int BuyWalks = 4;
		const int EndWaitTicks = 60 * 25;
		const float SkipHpFrac = 0.7f;

		static void Log(string s)
		{
			DiagLog.Write("[dd2] " + s);
			_log.Add($"{Main.GameUpdateCount}: {s}");
			if (_log.Count > 40) _log.RemoveAt(0);
		}

		static void Emit(string kind, string extra = "")
		{
			var c = Dd2.CrystalNpc;
			EventBus.Emit("dd2", "{\"kind\":\"" + kind + "\",\"wave\":" + Dd2.Wave
				+ ",\"crystal\":" + (c != null ? c.life : 0) + ",\"crystal_max\":" + (c != null ? c.lifeMax : 0) + extra + "}");
		}

		// ── 选址:场地 + 座子点哪格 + 人站哪 ──

		// 给 x,y:那就是座子中间列、最底行。不给:按名字找场地,没名字找最近一座打架用的场地;
		// 场地里已经有座子就用它,没有就放在底层、中线右边 6~10 列(中线 ±5、±15 是火把位,绳在中线)
		public static bool Resolve(string site, int? x, int? y, out Blueprint b, out Point click, out string why)
		{
			why = ""; b = null; click = default;
			var p = Main.LocalPlayer;
			if (x.HasValue && y.HasValue)
			{
				click = new Point(x.Value, y.Value);
				var cc = click;
				// 场地矩形里,或者场地正下方 40 行内(悬空的场地,座子只能放在底下的天然地面上)
				b = SiteOf(cc);
				if (Dd2.StandAt(click.X, click.Y, out var tl0)) click = Dd2.ClickCell(tl0);
				return true;
			}
			// 不给名字:先挑战斗平台(主播 11-09:用打机械三王那座),再挑大战斗平台,同种按远近
			b = site != null ? Arena.ByName(site)
				: Arena.Sites().Where(Arena.IsArena).OrderBy(s => s.Kind == Blueprints.Dd2Arena ? 0 : s.Kind == Blueprints.Arena ? 1 : 2)
					.ThenBy(s => System.Math.Abs(s.StandX - (int)(p.Center.X / 16f)) + System.Math.Abs(s.StandY - (int)(p.Center.Y / 16f))).FirstOrDefault();
			if (b == null) { why = site != null ? $"没有叫 {site} 的场地(/arena_list)" : "没有战斗平台,给 x、y 指定座子位置"; return false; }
			foreach (var tl in Dd2.StandsNear(b.X, (b.Top + b.Bottom) / 2 + 20, System.Math.Max(b.Right - b.X, b.Bottom - b.Top) + 22))
				if (tl.X >= b.Left && tl.X <= b.Right && tl.Y >= b.Top && tl.Y <= b.Bottom + 40) { click = Dd2.ClickCell(tl); return true; }
			click = DefaultClick(b);
			return true;
		}

		// 座子属于哪座打架场地:在场地矩形里,或者在场地正下方 40 行内(悬空的场地,座子只能放在底下的天然地面上)
		public static Blueprint SiteOf(Point c) => Arena.Sites().FirstOrDefault(s => Arena.IsArena(s)
			&& (s.Covers(c.X, c.Y) || c.X >= s.Left && c.X <= s.Right && c.Y > s.Bottom && c.Y <= s.Bottom + 40));

		// 人守在哪:场地里 = 座子那一列、离底层约 20 格的那层(战斗平台第 3 层;大战斗平台层距 20,第 2 层)
		// 座子在场地平台底下的天然地面上(悬空的场地,原版行人不认平台):站离座子 10 格以上的最低那层
		public static Point PostOf(Blueprint b, Point click)
		{
			if (b == null || click.X < b.Left || click.X > b.Right) return new Point(click.X + 4, click.Y);
			if (click.Y >= b.Bottom - 1 + 2)
			{
				for (int k = 0; k < b.Size; k++)
					if (click.Y - Arena.LayerRow(b, k) >= 10) return new Point(click.X, Arena.LayerRow(b, k) - 1);
				return new Point(click.X, Arena.LayerRow(b, b.Size - 1) - 1);
			}
			int gap = Arena.GapOf(b);
			int kk = System.Math.Clamp(20 / System.Math.Max(1, gap), 1, System.Math.Max(1, b.Size - 1));
			return new Point(click.X, Arena.LayerRow(b, kk) - 1);
		}

		// 座子放哪:场地里已有的座子 > 场地矩形里(含底下 40 行)原版行人检查能过、短的那边走得最远的地面 > 底层中线右边 6~10 列
		static Point DefaultClick(Blueprint b)
		{
			// 撒旦军队平台(11-18):座子就放在底层地板上、中线右边 8 格(避开中线绳和 ±5、±15 的火把列),左边 88 格、右边 72 格,两边都过 60
			if (b.Kind == Blueprints.Dd2Arena) return new Point(b.X + 8, b.Bottom - 1);
			var spots = Dd2.Scan(b.Left + 3, b.Right - 3, b.Bottom - 1, b.Bottom + 40, 2);
			var ok = spots.Where(s => s.Report.Ok).ToList();
			if (ok.Count > 0)
			{
				// 都过的里面:先挑短的那边 ≥ 80 格的,再挑离中线近的(人在平台中间守,框和钩爪空间最大)
				var pick = ok.Where(s => System.Math.Min(s.Report.Left, s.Report.Right) >= 80).OrderBy(s => System.Math.Abs(s.X - b.X)).FirstOrDefault() ?? ok[0];
				return new Point(pick.X, pick.Y);
			}
			return new Point(b.X + 8, b.Bottom - 1);
		}

		// ── 开始 / 停 ──

		public static bool Start(Options o, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "已经在打(/dd2_status),要换先 /dd2_stop"; return false; }
			_o = o ?? new Options();
			ResetRun(p);

			// 事件已经在打(手动开的、重开模组):找到水晶和它的座子,直接守
			if (Dd2.Ongoing)
			{
				if (Dd2.CrystalNpc == null) { why = "原版说在打,场上却没有水晶(马上会自己结束)"; return false; }
				Outcome = "running";
				StopOthers();
				JoinOngoing(p, "接上已经在打的事件");
				return true;
			}

			if (Main.pumpkinMoon || Main.snowMoon) { why = "南瓜月/霜月里原版不让开撒旦军队"; return false; }
			if (!_o.Force && (Main.invasionType > 0 || Main.bloodMoon || Main.eclipse))
			{ why = $"现在有别的事件({(Main.invasionType > 0 ? "入侵" : Main.bloodMoon ? "血月" : "日食")}),混在一起太乱;要开给 force:true"; return false; }
			if (!Resolve(_o.Site, _o.X, _o.Y, out _site, out _click, out why)) return false;
			// 世界里别处已经有座子:不买不放第二个,报出位置(11-11 主播定)。排在场地检查前面,先告诉人座子在哪
			if (!Dd2.StandAt(_click.X, _click.Y, out _) && Dd2.ExistingStandNote(out _) is string existing) { why = existing; return false; }
			var rep = Dd2.Check(_click.X, _click.Y);
			if (!rep.Ok) { why = rep.Why + $"(座子点 {_click.X},{_click.Y})"; return false; }
			_post = PostOf(_site, _click);

			bool standHere = Dd2.StandAt(_click.X, _click.Y, out _);
			bool needStand = !standHere && Dd2.Count(p, Dd2.StandItem) <= 0;
			bool needCrystal = Dd2.Count(p, Dd2.CrystalItem) <= 0;
			if ((needStand || needCrystal) && !_o.Buy) { why = $"身上没有{(needStand ? "埃特尼亚水晶座" : "埃特尼亚水晶")},又不让买(buy:false)"; return false; }
			if ((needStand || needCrystal) && Dd2.BartenderNpc() == null)
			{ why = NPC.savedBartender ? "酒馆老板现在不在(死了还没回来?)" : "世界里还没有酒馆老板:打过世吞/克脑后在野外找到昏迷的他救醒"; return false; }

			Outcome = "running";
			StopOthers();
			Log($"开始:T{Dd2.TierNow} {Dd2.Waves(Dd2.TierNow)}波,场地{(_site != null ? Arena.Name(_site) : "无")},座子点({_click.X},{_click.Y}){(standHere ? "(已放)" : "")}"
				+ $",站位({_post.X},{_post.Y}),行人左{rep.Left}右{rep.Right}格,预计门({rep.PortalL},{rep.PortalLRow})/({rep.PortalR},{rep.PortalRRow})");
			// 弹药提醒(11-09 第六、七场巨兽鲨子弹打光):七波很费子弹,少于 1000 发记一行、推一条事件
			foreach (var (gun, left) in Dd2.AmmoReport(p))
				if (left < 1000) { Log($"注意:{gun} 只剩 {left} 发弹药,七波不够用"); Emit("ammo", ",\"gun\":\"" + J(gun) + "\",\"left\":" + left); }
			if (needStand) { BeginBuy(Dd2.StandItem, 1); return true; }
			if (needCrystal) { BeginBuy(Dd2.CrystalItem, System.Math.Clamp(_o.Crystals, 1, 20)); return true; }
			if (NeedBallista(p)) { BeginBuy(BallistaT1, 1); return true; }
			if (!standHere) { BeginPlace(); return true; }
			BeginGo(ClickFor.Start);
			return true;
		}

		// 事件已经开了(自己 /dd2_start 时就在打,或者开打前队友先开了):按场上水晶找座子和站位,直接守
		static void JoinOngoing(Player p, string how)
		{
			var c = Dd2.CrystalNpc;
			if (c == null) return;
			int ccx = (int)(c.Center.X / 16f), ccy = (int)(c.Bottom.Y / 16f);
			var stands = Dd2.StandsNear(ccx, ccy, 8);
			_click = stands.Count > 0 ? Dd2.ClickCell(stands[0]) : new Point(ccx, ccy - 1);
			_site = SiteOf(_click);
			_post = PostOf(_site, _click);
			SnapshotBag(p);
			Log($"{how}:第{Dd2.Wave}波,水晶({ccx},{ccy})血{c.life}/{c.lifeMax},座子点({_click.X},{_click.Y}),站位({_post.X},{_post.Y})");
			BeginDefend(p);
		}

		// 【开打前队友先开打了】(11-26 第四天 P1:鱼报"座子不见了"、克跑回家买座子,鱼先在别处放好开打,克一直在家)。
		// 买/放座子/走去座子的路上看到事件开了、场上有水晶 → 买的、放的、走的全停,直接去守。返回 true = 已经接上
		static bool MateStarted(Player p)
		{
			bool before = _ph is Ph.Buy or Ph.Place || (_ph is Ph.Go or Ph.Click && _clickFor == ClickFor.Start);
			if (!before || !Dd2.Ongoing || Dd2.CrystalNpc is not NPC c) return false;
			// 右键阶段事件开了、水晶就在自己的座子上 = 自己点开的,交给 TickClick
			if (_ph == Ph.Click && System.Math.Abs(c.Center.X / 16f - _click.X) <= 8) return false;
			StopSubJobs();
			if (CursorItem.Holding) CursorItem.Clear(p, "撒旦队友先开打");
			Emit("joined", ",\"was\":\"" + PhaseCn(_ph) + "\"");
			JoinOngoing(p, $"{PhaseCn(_ph)}的时候事件已经开了(队友先开打),不买不放,接上去守");
			return true;
		}

		// 【座子不见了】(11-26 第四天:鱼 /dd2_start 时 (3520,219) 有座子,走过去右键时被人拿走了,报"开不了:座子不见了"收工)。
		// 世界里别处还有座子 → 换到那个(原版行人检查要过);身上有座子 → 原地再放;都没有 → 去买。最多换 StandRetries 次
		const int StandRetries = 2;
		static int _standRetries;
		static bool RecoverStand(Player p)
		{
			if (_clickFor != ClickFor.Start || _standRetries >= StandRetries) return false;
			_standRetries++;
			var old = _click;
			if (Dd2.ExistingStandNote(out var other) != null && other != old && Dd2.Check(other.X, other.Y) is { Ok: true } rep)
			{
				_click = other; _site = SiteOf(_click); _post = PostOf(_site, _click);
				Log($"座子({old.X},{old.Y})不见了,世界里还有一个在({other.X},{other.Y})(行人左{rep.Left}右{rep.Right}),换到那里开打");
				BeginGo(ClickFor.Start);
				return true;
			}
			if (Dd2.Count(p, Dd2.StandItem) > 0) { Log($"座子({old.X},{old.Y})不见了,身上还有一个,原地再放"); BeginPlace(); return true; }
			if (_o.Buy && Dd2.BartenderNpc() != null) { Log($"座子({old.X},{old.Y})不见了,身上也没有,去酒馆老板那里再买"); BeginBuy(Dd2.StandItem, 1); return true; }
			return false;
		}

		// 联机里有没有同队、活着的队友也在水晶 PairCells 格内;有就按玩家编号分边(小的 -1 左、大的 1 右),没有 0
		const int PairCells = 150;
		static int _pairSide;
		static uint _pairHoldNoted;
		const int PairHomeCells = 20;
		// 同队活着的队友是不是在水晶旁(横向 PairHomeCells 格内):是的话对面漏的怪交给它回防
		static bool MateNearCrystal(Player p)
		{
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.dead || m.whoAmI == p.whoAmI || p.team == 0 || m.team != p.team) continue;
				if (System.Math.Abs(m.Center.X / 16f - _crystalCol) <= PairHomeCells) return true;
			}
			return false;
		}

		// 联机里有同队、活着的队友在线(不管多远):按编号我该守哪边(-1 左 / 1 右);单人或没有队友 0。
		// 只用来定开局那一边、关掉"按炮台转边"(BUGS 15),真正的两人分工还是看 PairSide(队友到了水晶 PairCells 格内)
		static int MateOnlineSide(Player p)
		{
			if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient || p.team == 0) return 0;
			foreach (var m in Main.player)
			{
				// 死着的也算(它会复活回来;死的那几秒"过半必须去"照样让我去帮另一边,不按炮台来回换)
				if (m == null || !m.active || m.whoAmI == p.whoAmI || m.team != p.team) continue;
				return p.whoAmI < m.whoAmI ? -1 : 1;
			}
			return 0;
		}
		// Dd2Target 用:现在两人分工守哪边(0 = 没分工)
		public static int PairNow => IsRunning ? _pairSide : 0;
		public static int CrystalCol => _crystalCol;

		// 【队友真的在守才分工】(11-20 克日志 150780~154051:鱼在 57 格外打双子魔眼、根本没开 /dd2_start,克只因为它在水晶 150 格内
		// 就判"联机分工:队友也在守,我守左门",右边漏过来的 16 只一直"归队友回防(队友不在水晶旁)",第 1 波 55 秒水晶碎了)。
		// 现在要队友(TeamStatus 20 秒内报来的 doing)里带着 dd2 才算它在守;没报过的(不是 AI、没装模组)也不算 —— 宁可两边都管
		static bool MateInDd2(Player m) => TeamStatus.MateDoing(m.whoAmI).Contains("dd2");

		static int PairSide(Player p)
		{
			if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient || _crystalCol <= 0) return 0;
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.dead || m.whoAmI == p.whoAmI || p.team == 0 || m.team != p.team) continue;
				if (System.Math.Abs(m.Center.X / 16f - _crystalCol) > PairCells) continue;
				if (!MateInDd2(m)) continue;
				return p.whoAmI < m.whoAmI ? -1 : 1;
			}
			return 0;
		}

		static void ResetRun(Player p)
		{
			_pairSide = 0; _standRetries = 0;
			_frames = _subFrames = _tries = _returns = _buyWalks = 0;
			_deaths = 0; _deathsBase = p.numberOfDeathsPVE;
			_skipGaveUp = _medalSweepDone = _abandoned = false;
			_crystalCol = 0; _side = 0; _havePortals = false; _home = false; _nextSentryCheck = 0;
			_sentrySide = 0; _sentryTried = false; _sentryFails = 0; _badSpots.Clear(); _noSpotNoted = "";
			_bagAtStart = null; _picked.Clear(); _pickedText = "";
			_huntMage = false; _lastSideLogged = 0; _flyerWave = false; _flyerName = ""; _homeN = _switchN = 0;
			_warn50 = _warn25 = false;
			_runCrystalMin = int.MaxValue; _runHurtN = _runHurtHp = 0;
			_medalsAtStart = Dd2.Count(p, Dd2.Medal);
			_lastMedalCount = _medalsAtStart; _medalsPicked = _medalsAtEnd = _endWaitFrames = 0;
			_runStartTick = System.Math.Max(1u, Main.GameUpdateCount);
			_sawOngoing = false; _verdict = 0; _verdictBy = "";
			_downedAtStart = DownedTier(Dd2.Ongoing ? DD2EventTier() : Dd2.TierNow);
			_lastCrystal = Dd2.CrystalNpc is NPC c0 ? c0.Center : Vector2.Zero;
			_wave = 0; _touched.Clear(); _log.Clear(); _waveLog.Clear();
			_lastHurtTick = Dodge.LastHurtTick; _lastPlayerLife = p.statLife;
			Reason = "";
		}

		// 【开打前停掉别的活】(11-20 BUGS 14:撒旦开局时施工 arena_build 还挂着(另一个会话发的),/team 报"dd2,arena_build(右半)",
		// 人被施工的寻路拽向 1885 格外的丛林)。/dd2_start 时 TaskWatcher 里还有别的在跑就全停(Halt.All 不碰 dd2 自己)
		static void StopOthers()
		{
			var others = TaskWatcher.Running().Where(t => t != "dd2").ToList();
			if (others.Count == 0 && !Arena.IsRunning) return;
			string was = Halt.All();
			Log($"开打前先停掉别的活({string.Join(",", others)}):{was}");
		}

		// 守的时候又有施工挂上来(别的会话/队友叫的):施工要的寻路和守门抢,事件里水晶旁 50 格也不能建造,停掉并说明
		static void GuardOthers()
		{
			if (Main.GameUpdateCount % 60 != 0 || !Arena.IsRunning) return;
			Arena.Stop("撒旦军队在守,施工先停(事件进行中水晶和门周围不能建造);打完再 /arena_build 接着建");
			Log("撒旦军队在守,有施工挂上来了,已停掉(打完再接着建)");
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why + (Dd2.Ongoing ? "(原版事件停不掉,水晶照样挨打;选目标和框跟着事件走)" : ""));
		}

		static void Finish(string outcome, string reason)
		{
			StopSubJobs();
			RestoreDefend();
			_ph = Ph.Done; Outcome = outcome;
			// 奖章+N = 这一场真实捡进背包的(11-19:以前按"背包现在-开始时",酒馆老板送的、买弩车花的都混进去);地上还剩的另报
			int left = _lastCrystal != Vector2.Zero ? Dd2.MedalsOnGround(_lastCrystal, EndSweepCells) : 0;
			TallyPicked(Main.LocalPlayer);
			// 事件结束后原版把 waveNumber 清零,用自己记的波号
			// 没开打就收工(买/放/右键失败):不写波号(11-26 鱼:"开不了:座子不见了;到第2波" —— 第 2 波是上一场留下的 invasionProgressWave)
			bool fought = _sawOngoing || _wave > 0;
			Reason = (fought ? $"{reason};到第{System.Math.Max(_wave, System.Math.Min(Dd2.Wave, Dd2.Waves(DD2EventTier())))}波,奖章+{_medalsPicked}" : $"{reason};还没开打")
				+ (left > 0 ? $"(水晶旁地上还剩{left}枚没捡到)" : "")
				+ $",水晶最低{(_runCrystalMin == int.MaxValue ? "-" : _runCrystalMin.ToString())},人挨打{_runHurtN}次{_runHurtHp}血,死{_deaths}次"
				+ (_bagAtStart != null ? $";这场捡到:{_pickedText}" : "")
				+ (_sentryFails > 0 ? $";哨兵放不上{_sentryFails}次(每次拉黑那格、隔 10 秒再放)" : "")
				+ (_verdictBy.Length > 0 ? $";输赢依据:{_verdictBy}" : "");
			Log($"结束 {outcome}:{Reason}");
		}

		static void StopSubJobs()
		{
			if (BotShop.IsOpen()) BotShop.TryClose(out _);
			if (_ph is Ph.Buy or Ph.Go or Ph.Back or Ph.Return or Ph.EndMedals && RecedingNav.Active) RecedingNav.Stop();
			if (_ph is Ph.Loot or Ph.EndMedals or Ph.EndLoot && LootSweep.IsRunning) LootSweep.Stop("dd2 停了");
			if (_ph == Ph.Place && PlaceAnywhere.IsRunning) PlaceAnywhere.Stop();
			if (_ph == Ph.Return && PylonTravel.IsRunning) PylonTravel.Stop("dd2 停了");
			// 11-27 bug 16:买东西途中为了换起点发的回城/坐塔
			if (_ph == Ph.Buy && _buyHop.Length > 0)
			{
				if (Recall.IsRunning) Recall.Stop("dd2 停了");
				if (PylonTravel.IsRunning) PylonTravel.Stop("dd2 停了");
				_buyHop = "";
			}
			var p = Main.LocalPlayer;
			if (p != null) p.controlUseTile = false;
			if (p != null && _ph == Ph.Sentry) p.controlUseItem = false;
			if (_ph == Ph.Mana && LootSweep.IsRunning) LootSweep.Stop("dd2 停了");
			if (_ph is Ph.Mana or Ph.Grab && RecedingNav.Active) RecedingNav.Stop();
		}

		// ── 买 ──

		static void BeginBuy(int item, int count)
		{
			var p0 = Main.LocalPlayer;
			bool stacks = item == Dd2.CrystalItem && Dd2.Count(p0, item) > 0;
			if (!stacks && FreeBagSlots(p0) < 1)
			{
				// 弩车可有可无:包满就不买,接着开打(11-26 以前整个 /dd2_start 失败,队友开打了人还在家)
				if (item == BallistaT1) { _buyItem = item; SkipBallista("开买前背包就满了"); _ph = Ph.Buy; return; }
				Finish("failed", $"背包满了,买不了 {Lang.GetItemNameValue(item)}:先腾一格(tb_stash)"); return;
			}
			_buyItem = item; _buyCount = count; _buyWalks = 0; _subFrames = 0; _buyDone = false;
			_buyHop = ""; _buyRecallDone = _buyPylonDone = _buyPylonFailed = false; _buyTried.Clear();
			_ph = Ph.Buy;
			Log($"去酒馆老板那里买 {Lang.GetItemNameValue(item)}×{count}(身上钱 {Shop.Coins(Shop.Money(Main.LocalPlayer))})");
		}

		static bool _buyDone;

		// 【走不到酒馆老板:先换个起点再走】(11-27 第五天 克 bug 16:开播第一次 /dd2_start 从战斗平台 (3589,199) 去家里的老板 (3131,319),
		// 走廊第一段走到 (3382,133) 就 no_route,后面三次换偏移都从同一个点算、各 20 帧失败,整单报"走不到酒馆老板身边(no_route)"收工;
		// 后来人在家里老板旁边才开成)。现在走 BuyWalks 次都不行,按顺序各试一次再走:
		//   1) 出生点离老板比现在近(20 格以上)→ 回城(Recall,不停别的活)
		//   2) 老板附近有晶塔、比现在近 → 坐晶塔(PylonTravel,目标给老板的格)
		//   3) 坐塔没成(多半是走不到出发的塔)且还没回过城 → 回城后再坐一次塔
		// 都不行才失败,原因写清楚:寻路停在哪、人和老板各在哪、试过什么、建议怎么办
		static string _buyHop = "";   // 正在等的那一跳:"recall" / "pylon" / ""
		static bool _buyRecallDone, _buyPylonDone, _buyPylonFailed;
		static readonly List<string> _buyTried = new();

		static bool TryBuyHop(Player p, NPC n)
		{
			int bx = (int)(n.Center.X / 16f), by = (int)(n.Bottom.Y / 16f);
			int px = (int)(p.Center.X / 16f), py = (int)(p.Bottom.Y / 16f);
			int far = System.Math.Abs(px - bx) + System.Math.Abs(py - by);
			int hx = p.SpawnX >= 0 ? p.SpawnX : Main.spawnTileX, hy = p.SpawnY >= 0 ? p.SpawnY : Main.spawnTileY;
			int homeFar = System.Math.Abs(hx - bx) + System.Math.Abs(hy - by);
			for (int round = 0; round < 2; round++)
			{
				if (!_buyRecallDone && (homeFar + 20 < far || _buyPylonFailed))
				{
					_buyRecallDone = true;
					if (Recall.Start(3, out string rwhy, halt: false))
					{
						_buyHop = "recall"; _buyWalks = 0;
						if (_buyPylonFailed) _buyPylonDone = false;   // 回城后再坐一次塔
						Log($"走不到酒馆老板(寻路 {RecedingNav.LastStop}),人在({px},{py})离老板({bx},{by}){far}格,先回城(出生点离老板{homeFar}格)再走");
						return true;
					}
					_buyTried.Add($"回城没成({rwhy})");
				}
				if (!_buyPylonDone)
				{
					_buyPylonDone = true;
					int pd = Dd2.NearestPylon(bx, by, out Point pat);
					if (pd >= 0 && pd + 20 < far)
					{
						if (PylonTravel.Start(null, bx, by, out string pwhy))
						{
							_buyHop = "pylon"; _buyWalks = 0;
							Log($"走不到酒馆老板(寻路 {RecedingNav.LastStop}),人在({px},{py})离老板({bx},{by}){far}格,先坐晶塔到({pat.X},{pat.Y})(离老板{pd}格)再走");
							return true;
						}
						_buyPylonFailed = true;
						_buyTried.Add($"坐晶塔没成({pwhy})");
					}
					else _buyTried.Add(pd < 0 ? "世界里没有晶塔" : $"没坐晶塔(离老板最近的塔({pat.X},{pat.Y})有{pd}格,不比现在近)");
				}
			}
			return false;
		}

		static string BuyWalkFailText(Player p, NPC n)
		{
			int bx = (int)(n.Center.X / 16f), by = (int)(n.Bottom.Y / 16f);
			int px = (int)(p.Center.X / 16f), py = (int)(p.Bottom.Y / 16f);
			string tried = _buyTried.Count > 0 ? string.Join("、", _buyTried) : "没有能换的起点(出生点、晶塔都不比现在近)";
			return $"走不到酒馆老板身边:寻路停在 {RecedingNav.LastStop ?? "?"},人在({px},{py}),老板在({bx},{by}),相距{System.Math.Abs(px - bx) + System.Math.Abs(py - by)}格;"
				+ $"试过:{tried}。建议:先 tb_nav 走到老板旁边(或回城/坐塔到家)再 /dd2_start;或者先在身上备好埃特尼亚水晶"
				+ (Dd2.StandsInWorld().Count == 0 ? "和水晶座" : "") + ",就不用去买";
		}

		// 不买弩车、直接往下走(座子/开打)。原因写进日志和 /dd2_status 的 log
		static void SkipBallista(string why)
		{
			_o.Sentry = false; _buyDone = true; _subFrames = 60;
			if (BotShop.IsOpen()) BotShop.TryClose(out _);
			if (CursorItem.Holding) CursorItem.Clear(Main.LocalPlayer, "撒旦不买弩车");
			Log($"弩车魔杖不买了:背包满({why}),这场不放弩车,接着开打;要放先腾一格(tb_stash)");
			Emit("skip_ballista", ",\"why\":\"" + J("背包满:" + why) + "\"");
		}

		// 奖章被"背包满存小鲸鱼"收进宠物里了(11-26 鱼:整场 "身上奖章0",其实 25 枚在小鲸鱼里,商店不认宠物里的)
		static int MedalsInPet(Player p)
		{
			int n = 0;
			foreach (var it in p.bank.item) if (it != null && !it.IsAir && it.type == Dd2.Medal) n += it.stack;
			return n;
		}
		static string MedalsInPetNote(Player p) => MedalsInPet(p) is int n && n > 0 ? $"(小鲸鱼里还有 {n} 枚,买东西只认背包里的,要先 /pet_bank 取出)" : "";

		// 主背包(0~49 格)空格数。买的东西要一格(水晶能叠,已有一叠就不用)
		static int FreeBagSlots(Player p)
		{
			int n = 0;
			for (int i = 0; i < 50; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) n++;
			return n;
		}

		static void TickBuy(Player p)
		{
			// 买完:背包满了的话东西留在鼠标上(11-09 测试:买座子时背包满,座子卡在鼠标上,主播手动放进包)。
			// 等它进包、店关上再看下一步缺什么,最多 60 帧;还在鼠标上就报背包满
			if (_buyDone)
			{
				if (!Main.mouseItem.IsAir) BotShop.Settle();
				if (BotShop.IsOpen()) BotShop.TryClose(out _);
				if ((!Main.mouseItem.IsAir || BotShop.IsOpen()) && ++_subFrames < 60) return;
				// 11-26 P0-2:以前东西就留在鼠标上收工,自动战斗举着它一直不出手。现在放回背包,放不下扔脚下,再报失败
				if (!Main.mouseItem.IsAir)
				{
					string c = CursorItem.Clear(p, "撒旦买东西");
					Finish("failed", $"买的 {Lang.GetItemNameValue(_buyItem)} 放不进背包:背包满了。{c};先腾一格(tb_stash)再 /dd2_start");
					return;
				}
				_buyDone = false;
				// 买完看下一步缺什么
				bool standHere = Dd2.StandAt(_click.X, _click.Y, out _);
				if (!standHere && Dd2.Count(p, Dd2.StandItem) <= 0) { BeginBuy(Dd2.StandItem, 1); return; }
				if (Dd2.Count(p, Dd2.CrystalItem) <= 0) { BeginBuy(Dd2.CrystalItem, System.Math.Clamp(_o.Crystals, 1, 20)); return; }
				if (_buyItem != BallistaT1 && NeedBallista(p)) { BeginBuy(BallistaT1, 1); return; }
				if (!standHere) BeginPlace(); else BeginGo(ClickFor.Start);
				return;
			}
			var n = Dd2.BartenderNpc();
			if (n == null) { Finish("failed", "酒馆老板不见了"); return; }
			if (BotShop.IsOpen())
			{
				if (++_subFrames < 10) return;   // 等货架填好
				var r = BotShop.Buy(_buyItem, _buyCount, true);
				if (r.Bought < 1) { BotShop.TryClose(out _); Finish("failed", $"买不了 {Lang.GetItemNameValue(_buyItem)}:{r.Why}(身上钱 {Shop.Coins(Shop.Money(p))})"); return; }
				Log($"买了 {Lang.GetItemNameValue(_buyItem)}×{r.Bought}(进包 {r.Stored},鼠标上 {r.Unsettled})");
				_buyDone = true; _subFrames = 0;
				return;
			}
			if (RecedingNav.Active) return;
			// 11-27 bug 16:回城/坐塔那一跳在跑就等;跳完记一笔,接着从新起点走(_buyWalks 已清零)
			if (Recall.IsRunning || PylonTravel.IsRunning) return;
			if (_buyHop.Length > 0)
			{
				bool ok = _buyHop == "recall" ? Recall.Outcome == "done" : PylonTravel.Outcome == "done";
				string r = _buyHop == "recall" ? $"回城 {Recall.Outcome}{(Recall.Reason.Length > 0 ? " " + Recall.Reason : "")}"
					: $"坐晶塔 {PylonTravel.Outcome}{(PylonTravel.Reason.Length > 0 ? " " + PylonTravel.Reason : "")}{(PylonTravel.Last.Length > 0 ? " " + PylonTravel.Last : "")}";
				if (_buyHop == "pylon" && !ok) _buyPylonFailed = true;
				_buyTried.Add(r);
				Log($"{r},{(ok ? "接着走去酒馆老板那里" : "没换成起点,看还有没有别的办法")}");
				_buyHop = "";
				if (!ok) _buyWalks = BuyWalks;   // 没跳成:人没挪,不用再从原地重走,直接看下一招
			}
			if (BotShop.InTalkRange(p, n))
			{
				if (_buyItem == BallistaT1) TakeBartenderGift(p, n);
				if (_buyItem == BallistaT1 && Dd2.Count(p, Dd2.Medal) < BallistaT1Medals)
				{ Log($"奖章只有{Dd2.Count(p, Dd2.Medal)}枚,买不了弩车(要{BallistaT1Medals}){MedalsInPetNote(p)},不放了"); _o.Sentry = false; _buyDone = true; _subFrames = 60; return; }
				// 【酒馆老板送的奖章占了最后一格】(11-26 第四天 P0-2 根因:BeginBuy 时还有 1 格空,TakeBartenderGift 送 10 枚奖章正好占掉,
				// 买来的弩车魔杖就留在鼠标上,自动战斗一直举着它不出手)。弩车是锦上添花的:包满就不买,接着开打
				if (_buyItem == BallistaT1 && FreeBagSlots(p) < 1)
				{ SkipBallista("酒馆老板送的奖章占了最后一格"); return; }
				if (!BotShop.Open(n.whoAmI)) { Finish("failed", "酒馆老板的店打不开:" + BotShop.Why); return; }
				_subFrames = 0;
				return;
			}
			if (_buyWalks >= BuyWalks)
			{
				if (TryBuyHop(p, n)) return;
				Finish("failed", BuyWalkFailText(p, n)); return;
			}
			int[] offs = { 0, -2, 2, -4 };
			RecedingNav.Start((int)(n.Center.X / 16) + offs[_buyWalks % offs.Length], (int)(n.Bottom.Y / 16) - 1, RecedingNav.Mode.Near);
			_buyWalks++;
		}

		// ── 放座子 ──

		static void BeginPlace()
		{
			if (!PlaceAnywhere.Start(Dd2.StandItem.ToString(), _click.X, _click.Y, out string why))
			{ Finish("failed", $"座子放不上({_click.X},{_click.Y}):{why}"); return; }
			_ph = Ph.Place; _subFrames = 0;
			Log($"放座子到({_click.X},{_click.Y})");
		}

		static void TickPlace(Player p)
		{
			if (PlaceAnywhere.IsRunning) return;
			if (!Dd2.StandAt(_click.X, _click.Y, out var tl)) { Finish("failed", $"座子没放上:{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}"); return; }
			_click = Dd2.ClickCell(tl);
			Log($"座子放好了,左上角({tl.X},{tl.Y}),点({_click.X},{_click.Y})");
			BeginGo(ClickFor.Start);
		}

		// ── 站到座子旁边、右键 ──

		static int _navTries;

		// fresh:新的一次右键(清点击次数);右键没成重走时不清
		static void BeginGo(ClickFor f, bool fresh = true)
		{
			_clickFor = f; _navTries = 0; _subFrames = 0;
			if (fresh) _tries = 0;
			var p = Main.LocalPlayer;
			bool below0 = (int)((p.position.Y + p.height - 1) / 16f) > _click.Y + 1;   // 人在座子地面下面(洞里)不算到了,见 TickGo
			if (!below0 && p.IsInTileInteractionRange(_click.X, _click.Y, TileReachCheckSettings.Simple)) { BeginClick(); return; }
			// 座子右边站着(中线在左边),站不进去换左边
			_clickStand = ClickStandSpot(0);
			RecedingNav.Start(_clickStand.X, _clickStand.Y, RecedingNav.Mode.Stand);
			_ph = Ph.Go;
		}

		// 【右键站位要脚下有地】(11-26 直播档副本实测:座子 (3596,219) 右边紧挨着一根绳子竖井,以前固定站"座子右边 1 格",
		// 人掉进井里 (3598,223),守门的寻路 16 秒规划不出来,井里看不见怪,战斗 50 秒 "no visible enemies" 一下没打,水晶 9000 → 碎;
		// 主播看着说"你卡在下面了")。现在在座子两边 1~3 格里挑脚下是实心块/平台、身子两格是空的格子;k 是第几次换位(单数先左边)
		static Point ClickStandSpot(int k)
		{
			int half = Dd2.StandW / 2, y = _click.Y;
			int first = k % 2 == 1 ? -1 : 1;
			foreach (int side in new[] { first, -first })
				for (int d = 1; d <= 3; d++)
				{
					int x = _click.X + side * (half + d);
					if (!Predicates.InBounds(x, y + 1) || !Predicates.InBounds(x, y - 2)) continue;
					var below = Main.tile[x, y + 1];
					bool floor = below.HasTile && !below.IsActuated && (Main.tileSolid[below.TileType] || Main.tileSolidTop[below.TileType]);
					if (!floor || WorldGen.SolidTile(x, y) || WorldGen.SolidTile(x, y - 1) || WorldGen.SolidTile(x, y - 2)) continue;
					return new Point(x, y);
				}
			return new Point(_click.X + first * (half + 1), y);
		}

		static void TickGo(Player p)
		{
			// 去跳过休息的路上下一波来了:不跳了,回站位
			if (_clickFor == ClickFor.Skip && (!Live || Dd2.BreakLeft <= 60 || Dd2.FoeCount() > 0))
			{ if (RecedingNav.Active) RecedingNav.Stop(); BeginBack(); return; }
			if (RecedingNav.Active) return;
			// 够得着还要人在座子地面这一层(脚不低于座子底行):11-26 实测寻路 budget 失败停在座子底下的洞里 (3598,223),
			// 离座子 4 行"够得着"就开打了,结果整场困在洞里看不见怪。在下面就当没到,换个站位再走;三次不行报失败(带人在哪)
			int feet = (int)((p.position.Y + p.height - 1) / 16f);
			bool below = feet > _click.Y + 1;
			if (!below && p.IsInTileInteractionRange(_click.X, _click.Y, TileReachCheckSettings.Simple)) { BeginClick(); return; }
			if (++_navTries >= 3) { FailClick($"走不到座子旁边({RecedingNav.LastStop})" + (below ? $",人停在座子地面下面({(int)(p.Center.X / 16f)},{feet}),在那里开打会困在洞里看不见怪" : "")); return; }
			_clickStand = ClickStandSpot(_navTries);
			RecedingNav.Start(_clickStand.X, _clickStand.Y, RecedingNav.Mode.Stand);
		}

		static void BeginClick()
		{
			_ph = Ph.Click; _subFrames = 0; _tries++;
			_crystalsBefore = Dd2.Count(Main.LocalPlayer, Dd2.CrystalItem);
			Log($"右键座子({_click.X},{_click.Y}) {(_clickFor == ClickFor.Start ? "开打" : $"跳过休息(还剩{Dd2.BreakLeft / 60}秒)")}");
		}

		static void TickClick(Player p)
		{
			// 【联机:水晶由服务器生成、扣物品也走服务器】(11-18 联机实测:克右键后事件其实开了、水晶出来了,背包里的水晶数客户端没变,
			// 判成"按了没反应"连按三次放弃,人站在座子旁不动)。联机只看事件开了、场上有水晶
			// 单机也不再要求"水晶少了一个"(11-26 直播档副本实测:事件开了、水晶 9000 血出来了,背包里的埃特尼亚水晶没扣(还是 1 个),
			// 判成"按了没反应"连按三次报失败,人站在座子旁)。走到右键这一步时事件一定还没开(开着的走 JoinOngoing/MateStarted),开了就是点成了
			bool done = _clickFor == ClickFor.Start
				? Dd2.Ongoing && Dd2.CrystalIndex() >= 0
				: Dd2.BreakLeft <= 60;
			if (done)
			{
				p.controlUseTile = false;
				if (_clickFor == ClickFor.Start)
				{
					var c = Dd2.CrystalNpc;
					SnapshotBag(p);
					Log($"开打了:T{DD2EventTier()} 水晶血{c.life}/{c.lifeMax}");
					if (_o.Sentry && SentrySlot(p) >= 0 && OwnSentries(p) == 0) BeginMana();
					else BeginDefend(p);
				}
				else { Log("跳过了这次休息"); BeginBack(); }
				return;
			}
			if (_clickFor == ClickFor.Skip && (Dd2.BreakLeft <= 0 || !Live)) { BeginBack(); return; }
			if (++_subFrames > ClickTicks)
			{
				p.controlUseTile = false;
				string why = !p.IsInTileInteractionRange(_click.X, _click.Y, TileReachCheckSettings.Simple) ? "人不在右键范围里"
					: _clickFor == ClickFor.Start && Dd2.Count(p, Dd2.CrystalItem) <= 0 ? "身上没有埃特尼亚水晶"
					: _clickFor == ClickFor.Start && DD2EventWouldFail() ? "原版场地检查不过(弹了酒馆老板警告)"
					: "按了没反应";
				if (_tries >= ClickTries) { FailClick(why); return; }
				Log($"第{_tries}次右键没成:{why},再试");
				BeginGo(_clickFor, fresh: false);
				return;
			}
			if (!Dd2.StandAt(_click.X, _click.Y, out _)) { if (!RecoverStand(p)) FailClick("座子不见了" + (_standRetries >= StandRetries ? $"(已经换过 {_standRetries} 次)" : "")); return; }
			Cursor.AimTile(_click.X, _click.Y);
			Main.SmartCursorWanted_Mouse = false;
			// 原版要 releaseUseTile(上一帧没按)才认新的一次,隔帧按
			p.controlUseTile = _subFrames % 2 == 1;
		}

		// 联机客户端拿不到 OngoingDifficulty(实测 T0),按进度推
		static int DD2EventTier() => Terraria.GameContent.Events.DD2Event.OngoingDifficulty is int d && d > 0 ? d : Dd2.TierNow;
		static bool DD2EventWouldFail() => Terraria.GameContent.Events.DD2Event.WouldFailSpawningHere(_click.X, _click.Y);

		static void FailClick(string why)
		{
			if (_clickFor == ClickFor.Start) { Finish("failed", "开不了:" + why); return; }
			_skipGaveUp = true;
			Log($"跳过休息没成:{why},这次不跳了");
			BeginBack();
		}

		// ── 守 ──

		static void BeginDefend(Player p)
		{
			_ph = Ph.Defend;
			if (_wave == 0) { _wave = Dd2.Wave; StartWaveBook(); }
			// 狩猎原来的开关只在第一次进守的时候记(死了回来再进,那时狩猎已经是我们关的)
			if (!_boxOurs)
			{
				_huntWas = HuntMode.On;
				if (HuntMode.On) { HuntMode.SetOn(false); Log("狩猎先关(怪自己会来,出框追怪水晶没人管)"); }
			}
			_boxName = "撒旦军队" + (_site != null ? "·" + Arena.Name(_site) : "");
			if (_crystalCol == 0 && Dd2.CrystalNpc is NPC c1) _crystalCol = (int)(c1.Center.X / 16f);
			// 框按地面站位开,不用战斗平台的分层框(主播 11-09:"算法是否被之前的战斗场地所影响",人飞太高)
			if (_post.Y < _click.Y - 2) _post = HomeOf(1);
			if (Dodge.SiteName != _boxName) Dodge.SetSite(_boxName, _post.X, _post.Y);
			_boxOurs = true;
			var c = Dd2.CrystalNpc;
			if (c != null) _lastCrystal = c.Center;
			if (Vector2.Distance(p.Center, PostPx) > 3 * 16f) RecedingNav.Start(_post.X, _post.Y, RecedingNav.Mode.Stand);
		}

		static Vector2 PostPx => new(_post.X * 16f + 8f, (_post.Y - 1) * 16f + 8f);

		static void SetBox()
		{
			if (_site != null)
				Dodge.SetSite(_boxName, _post.X, _post.Y, _site.Bottom, Arena.TopLayerRow(_site), _site.Left, _site.Right, _site.Top);
			else
				Dodge.SetSite(_boxName, _post.X, _post.Y);
		}

		// 【堵门打】(主播 11-09:"正常玩家是堵门打的,开局堵门打,直到另一侧走到 50%,就回去把另一侧推到传送门处,如此反复";
		// 站太高巨兽鲨的子弹浪费打到地上)。前两场站水晶上方 19 格,怪卡在 40 多格外只够得着巨兽鲨,两场都输在第 2 波。
		//   - 开局去离水晶近的那个门(路短的那边先堵),站门往水晶方向 CampCells 格的地面上(和怪同一层)
		//   - 另一边有怪走过 SwitchFrac(按 门→水晶 那段横向算)就转去另一边:寻路过去,路上 Combat/FightBreak 边走边打,推回门口
		//   - 转了边 SwitchHoldTicks 内不再转(飞的怪一下进一下出会来回拉扯)
		//   - 堵门时选目标按离人近的打(Dd2Target.Gate),水晶危急照旧先打水晶旁的
		// 11-09 第三场:门口 6 格,怪一出门就压在人身上(主播:"为什么这里距离这么近");改 12 格,镰刀(13.5 格)刚好够到门口。
		// 同一场两边都有怪漏到水晶跟前,"另一边过半就转"每 3.5 秒触发一次,人在相距 175 格的两个门之间来回跑,一只没杀成:
		// 现在只有自己这边控住了(这边最远的没过半)才转;两边都有过了 HomeFrac 的,先回水晶旁打,清掉再接着堵
		const int CampCells = 12;
		const float SwitchFrac = 0.5f, SwitchMargin = 0.1f, HomeFrac = 0.7f, HomeClearFrac = 0.6f;
		const int SwitchHoldTicks = 180;
		const int PlatformReachRows = 10;
		static bool _home;
		static int _crystalCol, _side;
		static uint _sideSince;
		static bool _havePortals;
		static Point _portalL, _portalR;

		static void ReadPortals()
		{
			var ps = Dd2.Portals();
			if (ps.Count < 2) return;
			var l = ps.OrderBy(n => n.Center.X).First();
			var r = ps.OrderBy(n => n.Center.X).Last();
			_portalL = new Point((int)(l.Center.X / 16f), (int)(l.Bottom.Y / 16f) - 1);
			_portalR = new Point((int)(r.Center.X / 16f), (int)(r.Bottom.Y / 16f) - 1);
			_havePortals = true;
			Log($"门:左({_portalL.X},{_portalL.Y}) 右({_portalR.X},{_portalR.Y}),水晶列{_crystalCol}");
		}

		// 堵门站位:门往里 CampCells 格,但离水晶不超过这一边路程的 MaxOutFrac(主播 11-09:"我希望人物不要超过 75% 的整个路段",
		// 人离水晶近一点,回防来得及;门口那 25% 交给光环)
		const float MaxOutFrac = 0.75f;
		static Point CampOf(int side)
		{
			var g = side < 0 ? _portalL : _portalR;
			int dir = System.Math.Sign(_crystalCol - g.X);
			int lane = System.Math.Abs(g.X - _crystalCol);
			int fromCrystal = System.Math.Min(lane - CampCells, (int)(lane * MaxOutFrac));
			if (Main.LocalPlayer is Player me && FlyerPost(me)) fromCrystal = System.Math.Min(fromCrystal, FlyerOutCells);
			return OnPlatformIfNear(new Point(_crystalCol - dir * fromCrystal, g.Y));
		}

		// 回防:水晶旁边(座子外侧 3 格)
		static Point HomeOf(int side) => OnPlatformIfNear(new Point(_crystalCol + (side < 0 ? -1 : 1) * (Dd2.StandW / 2 + 3), _click.Y));

		// 地面站位正上方 PlatformReachRows 行内有平台,就站平台上(地面怪跳不上来,子弹斜着往下打不至于全钉在地上)
		static Point OnPlatformIfNear(Point ground)
		{
			for (int y = ground.Y - 3; y >= ground.Y - PlatformReachRows; y--)
				if (Predicates.InBounds(ground.X, y) && Main.tile[ground.X, y].HasTile && Terraria.ID.TileID.Sets.Platforms[Main.tile[ground.X, y].TileType])
					return new Point(ground.X, y - 1);
			return ground;
		}

		// 这只怪在它那一边走了几成(门 0,水晶 1)
		static float Progress(NPC n)
		{
			var g = n.Center.X / 16f < _crystalCol ? _portalL : _portalR;
			float lane = System.Math.Abs(g.X - _crystalCol);
			return lane <= 0f ? 1f : System.Math.Clamp(System.Math.Abs(n.Center.X / 16f - g.X) / lane, 0f, 1f);
		}

		// ── 开局捡以太魔力、放弩车 ──

		// 开局魔力:原版 DropStarterCrystals 在水晶身上 NewItem 5 次、每次 2 个(共 10,正好放一个哨兵)。
		// 11-09 第四场:开打那一帧东西还没掉稳,LootSweep 又只捡"怪掉的",判成 0 件跳过,弩车没放。
		// 现在:走到水晶脚下等原版吸(最多 3 秒),地上还有就一件件走过去(最多 5 趟)
		static int _manaWalks;

		static void BeginMana()
		{
			_ph = Ph.Mana; _subFrames = 0; _manaWalks = 0;
			RecedingNav.Start(_crystalColOrClick, _click.Y, RecedingNav.Mode.Pickup);
			Log("去水晶脚下捡开局的以太魔力(放弩车要 10 个)");
		}

		static int _crystalColOrClick => _crystalCol != 0 ? _crystalCol : _click.X;

		static void TickMana(Player p)
		{
			if (!Live) { BeginEnding(); return; }
			int mana = Dd2.Count(p, Dd2.Mana);
			if (mana >= SentryMana) { if (RecedingNav.Active) RecedingNav.Stop(); BeginSentry(p); return; }
			_subFrames++;
			if (RecedingNav.Active && _subFrames < 60 * 10) return;
			if (_subFrames < 180) return;   // 到了等原版吸
			// 地上最近的一件以太魔力
			Item near = null; float nd = float.MaxValue;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (!it.active || it.type != Dd2.Mana) continue;
				float d = Vector2.Distance(it.Center, p.Center);
				if (d < nd && d < 30 * 16f) { nd = d; near = it; }
			}
			if (near == null || _manaWalks >= 5)
			{ Log($"以太魔力只有{mana}个,放不了弩车(要{SentryMana}),先守"); BeginDefend(p); return; }
			_manaWalks++; _subFrames = 0;
			RecedingNav.Start((int)(near.Center.X / 16f), (int)(near.Center.Y / 16f), RecedingNav.Mode.Pickup);
		}

		// 闪电光环(3829~3831)。主播 11-09:"你用闪电光环魔杖吧";"闪电光环魔杖最好放在出怪口而不是基地,因为他有 aoe,
		// 但这个 aoe 不能叠加所以需要分开放置,大概半径是 6 格"。
		// 放法:人够得着的那个门(光标离人横向最多 60 格,留余量按 ReachCells),沿 门→水晶 从门口 AuraFirstCells 格起
		// 每隔 AuraGapCells 格一个(两个半径不重叠),AuraFreeCells 格内已有哨兵的位置跳过,不超过这段路的八成。
		// 放光环时人不固定守一边(人照旧堵门 + 往外推 + 回防)
		static bool IsAura(int itemType) => itemType is >= 3829 and <= 3831;
		// 第一个离门 7 格(主播:"效果最好,不要直接放在传送门上"):门 78px 宽、中心往两边约 2.5 格,
		// 7 格离开门身,光环半径 6 格还罩得住刚出门的怪,也在门口 10% 那段路以内
		const int AuraFirstCells = 7, AuraGapCells = 12, AuraFreeCells = 10, ReachCells = 55, AuraRelaxMana = 20;

		static Point? AuraSpot(Player p)
		{
			if (!_havePortals) return null;
			int px = (int)(p.Center.X / 16f);
			// 两边都从门口往里挨个看:人够得着的空位里挑离门口最近的(11-09 第九场:以前每边只看"门口往里第一个空位",
			// 够不着就整边跳过,魔力攒到 42 只放了一个)
			// 两边都够得着时先补炮台少的那边(11-09 第十五场:人在左边,光环左 4 右 2,越放越偏):比较键 = 炮台数 × 1000 + 离门格数
			Point? best = null; int bestD = int.MaxValue;
			foreach (int side in new[] { -1, 1 })
			{
				var g = side < 0 ? _portalL : _portalR;
				int dir = System.Math.Sign(_crystalCol - g.X), lane = System.Math.Abs(g.X - _crystalCol);
				int load = Towers(p, side) * 1000;
				// 主播 11-09:"第一个闪电最好往传送门 100-90% 的地方放置" —— 这一边门口那 10% 的路上还没有哨兵,
				// 就只认门口那个位置,人够不着这边先不放(不往路中间放);门口有了才往里排
				int firstX = g.X + dir * AuraFirstCells;
				bool gateCovered = SentryNear(p, firstX, System.Math.Max(AuraFreeCells, (int)(lane * 0.1f)));
				// 魔力攒到 AuraRelaxMana 以上还放不出去(两个门口都够不着):不等门口了,放人够得着的最靠门口的空位
				if (!gateCovered && Dd2.Count(p, Dd2.Mana) >= AuraRelaxMana) gateCovered = true;
				if (!gateCovered)
				{
					if (System.Math.Abs(firstX - px) <= ReachCells && AuraOk(p, firstX, g.Y) && load + AuraFirstCells < bestD) { bestD = load + AuraFirstCells; best = new Point(firstX, g.Y); }
					continue;
				}
				for (int d = SentryNear(p, firstX, AuraFreeCells) ? AuraFirstCells + AuraGapCells : AuraFirstCells; d <= lane * 0.8f; d += AuraGapCells)
				{
					int x = g.X + dir * d;
					if (System.Math.Abs(x - px) > ReachCells || SentryNear(p, x, AuraFreeCells) || !AuraOk(p, x, g.Y)) continue;
					if (load + d < bestD) { bestD = load + d; best = new Point(x, g.Y); }
					break;
				}
			}
			return best;
		}

		// 这一边(门到水晶那段的前 80%,光环放的范围)有几个自己的哨兵
		static int Towers(Player p, int side)
		{
			if (!_havePortals) return 0;
			var g = side < 0 ? _portalL : _portalR;
			int lane = System.Math.Abs(g.X - _crystalCol);
			int n = 0;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!pr.active || pr.owner != p.whoAmI || !pr.sentry) continue;
				float fromGate = System.Math.Abs(pr.Center.X / 16f - g.X);
				if (System.Math.Sign(pr.Center.X / 16f - _crystalCol) == System.Math.Sign(g.X - _crystalCol) && fromGate <= lane * 0.8f + 2) n++;
			}
			return n;
		}

		// 这一列 cells 格内有没有哨兵。11-20 起队友的也算(联机两人的光环/弩车会互相挡位置,门口有队友的光环也算罩住了)
		static bool SentryNear(Player p, int x, int cells)
		{
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr.active && pr.sentry && (pr.owner == p.whoAmI || SameTeam(p, pr.owner)) && System.Math.Abs(pr.Center.X / 16f - x) < cells) return true;
			}
			return false;
		}

		static bool SameTeam(Player p, int who)
		{
			if (who < 0 || who >= Main.maxPlayers || who == p.whoAmI) return false;
			var m = Main.player[who];
			return m != null && m.active && (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient || p.team == 0 || m.team == p.team);
		}

		// 光环放这格:没拉黑、人竖着也够得着、原版放得下
		static bool AuraOk(Player p, int x, int y) => !BadSpot(x) && SentryReach(p, x, y) && SentryFits(p, Terraria.ID.ItemID.DD2LightningAuraT1Popper, x, y);

		static void BeginSentry(Player p, int k = 0)
		{
			if (_crystalCol == 0 && Dd2.CrystalNpc is NPC c) _crystalCol = (int)(c.Center.X / 16f);
			_sentryBefore = OwnSentries(p);
			int from = SentrySlot(p);
			if (from < 0) { Log("身上没有哨兵了"); BeginDefend(p); return; }
			_sentryItem = p.inventory[from].type;
			if (IsAura(_sentryItem))
			{
				if (AuraSpot(p) is not Point spot)
				{
					if (_ph != Ph.Defend) Log("光环等门出来、人走到门边再放(放出怪口,不放水晶上)");
					if (_ph != Ph.Defend) BeginDefend(p);
					return;
				}
				_sentrySpot = spot;
			}
			else
			{
				if (BallistaSpot(p, _sentryItem) is not Point bs)
				{
					NoSpot("弩车那边没有空位(原版不让哨兵叠着放)或人够不着");
					if (_ph != Ph.Defend) BeginDefend(p);
					return;
				}
				if (_sentrySide == 0) _sentrySide = DefaultSentrySide(p);
				_sentrySpot = bs;
			}
			_noSpotNoted = "";
			_ph = Ph.Sentry; _subFrames = 0; _tries = 0;
			Log(IsAura(_sentryItem) ? $"放{Lang.GetItemNameValue(_sentryItem)}到出怪口这边({_sentrySpot.X},{_sentrySpot.Y})"
				: $"放{Lang.GetItemNameValue(_sentryItem)}到{(_sentrySide < 0 ? "左" : "右")}边({_sentrySpot.X},{_sentrySpot.Y}),人守另一边");
		}

		static void TickSentry(Player p)
		{
			if (!Live) { p.controlUseItem = false; BeginEnding(); return; }
			if (OwnSentries(p) > _sentryBefore)
			{
				p.controlUseItem = false;
				Log($"{Lang.GetItemNameValue(_sentryItem)}放好了(场上 {OwnSentries(p)} 个,以太魔力剩{Dd2.Count(p, Dd2.Mana)})");
				_sentryTried = true;
				BeginDefend(p);
				return;
			}
			if (++_subFrames > SentryTryTicks)
			{
				p.controlUseItem = false;
				if (++_tries >= SentryTries) { SentryGiveUp(p, "按了没放上"); return; }
				_subFrames = 0;
				return;
			}
			// 放之前那格被别人(队友)的哨兵占了、或者人走出了够得着的范围:不按了,换地方
			if (p.itemAnimation == 0 && (!SentryFits(p, _sentryItem, _sentrySpot.X, _sentrySpot.Y) || !SentryReach(p, _sentrySpot.X, _sentrySpot.Y)))
			{ SentryGiveUp(p, !SentryReach(p, _sentrySpot.X, _sentrySpot.Y) ? "人走远了够不着那格" : "那格被哨兵占了"); return; }
			// 按了一阵还没放上、怪又贴脸了:先打(2 秒后再看,不拉黑这格)
			if (p.itemAnimation == 0 && (_subFrames > 20 || _tries > 0) && NearFoe(p, SentryBusyCells))
			{
				p.controlUseItem = false;
				_nextSentryCheck = Main.GameUpdateCount + 120;
				BeginDefend(p);
				return;
			}
			if (p.itemAnimation > 0 && p.HeldItem?.type != _sentryItem) return;   // 手上别的还在挥
			int from = -1;
			for (int i = 0; i < 50; i++) if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == _sentryItem) { from = i; break; }
			if (from < 0) { Log("哨兵不在背包里了"); if (OwnSentries(p) == 0) _sentrySide = 0; BeginDefend(p); return; }
			p.selectedItem = PlaceAction.HomeSlot(from);
			// 原版 FindSentryRestingSpot 从光标那格往下落到地面
			Cursor.AimTile(_sentrySpot.X, _sentrySpot.Y - 2);
			Main.SmartCursorWanted_Mouse = false;
			p.controlUseItem = _subFrames % 2 == 1 && p.itemAnimation == 0;
		}

		// 这格放不上:拉黑 30 秒,10 秒内不再进放哨兵,回去守(手马上还给 Combat)
		static int _sentryFails;
		static void SentryGiveUp(Player p, string why)
		{
			p.controlUseItem = false;
			_badSpots[_sentrySpot.X] = Main.GameUpdateCount + BadSpotTicks;
			_nextSentryCheck = Main.GameUpdateCount + SentryRetryTicks;
			_sentryFails++;
			Log($"{Lang.GetItemNameValue(_sentryItem)}放不上({_sentrySpot.X},{_sentrySpot.Y}):{why}(以太魔力{Dd2.Count(p, Dd2.Mana)}),这格拉黑 30 秒,先去打怪,10 秒后换个位置再放");
			_sentryTried = true;
			if (OwnSentries(p) == 0) _sentrySide = 0;
			BeginDefend(p);
		}

		static void GateGuard(Player p)
		{
			if (Main.GameUpdateCount % 30 != 0) return;
			if (!_havePortals) { ReadPortals(); if (!_havePortals) return; }
			if (Dd2.CrystalNpc is NPC c) _crystalCol = (int)(c.Center.X / 16f);
			float maxL = 0f, maxR = 0f;
			string farL = "", farR = "";
			// 【早点回去】(主播 11-09:"不要等水晶掉血再回去防守啊,早点回去")。按谁先到水晶算:怪按它的横速(慢于 MinFoePx 按 MinFoePx)
			// 还要几帧到水晶;人按 PlayerPx 跑回水晶要几帧 + RushMarginTicks。有怪比人先到、人又不在它和水晶之间 → 现在就回
			string late = "";
			float pxCrystal = _crystalCol * 16f + 8f, playerToCrystal = System.Math.Abs(p.Center.X - pxCrystal);
			int playerEta = (int)(playerToCrystal / PlayerPx) + RushMarginTicks;
			// 【联机别两人一起回防】(11-19 主播:"撒旦军队别两人都回防")。以前我守右门时,左边漏过来的怪在我这儿也算"比人先到水晶"
			// (我不在它和水晶之间),两人同时往回跑、两个门口都空了。现在两人分工时只看自己这边的怪;
			// 对面那边的怪走到水晶跟前、队友又不在水晶旁(PairHomeCells 格外,死了/卡住了)才去帮
			int pairNow = PairSide(p);
			// 【水晶身边的怪归离水晶近的那个人】(11-20 主播#4 飞行怪:天国飞龙飞过门口的人直扑水晶,绕着水晶左右飘,
			// 两人按"自己那边"轮流以为归自己/归队友 —— 日志里"右边漏到水晶跟前了,归队友回防"和"回防水晶:左边 天国飞龙 99%"交替刷)。
			// 两人分工时,水晶 CrystalZoneCells 格内的怪不分左右:离水晶近的那个人管(一样近按编号小的),另一个人不为它回防
			bool mateCloser = pairNow != 0 && MateCloserToCrystal(p, pxCrystal);
			bool zoneMine = false;
			string zoneFoe = "";
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!Dd2.IsFoe(n)) continue;
				if (!_flyerWave && Dd2Target.IsFlyer(n))
				{
					_flyerWave = true; _flyerName = n.TypeName;
					if (FlyerPost(p)) Log($"这一波有飞的({n.TypeName}),我是远程:站位收到离水晶 {FlyerOutCells} 格内(飞过头顶的在射程里,回防 2 秒)");
				}
				if (pairNow != 0 && System.Math.Abs(n.Center.X - pxCrystal) <= CrystalZoneCells * 16f)
				{
					if (mateCloser) continue;   // 队友更近,它管
					if (!zoneMine) { zoneMine = true; zoneFoe = n.TypeName; }
				}
				float pr = Progress(n);
				if (n.Center.X / 16f < _crystalCol) { if (pr > maxL) { maxL = pr; farL = n.TypeName; } }
				else if (pr > maxR) { maxR = pr; farR = n.TypeName; }
				float foeToCrystal = System.Math.Abs(n.Center.X - pxCrystal);
				bool covered = System.Math.Sign(n.Center.X - pxCrystal) == System.Math.Sign(p.Center.X - pxCrystal) && playerToCrystal < foeToCrystal;
				int foeEta = (int)(foeToCrystal / System.Math.Max(MinFoePx, System.Math.Abs(n.velocity.X)));
				bool mateSide = pairNow != 0 && System.Math.Sign(n.Center.X - pxCrystal) != pairNow;
				if (!covered && !mateSide && foeEta < playerEta && late.Length == 0) late = $"{n.TypeName} 约{foeEta / 60f:0.0}秒到水晶,人要{playerEta / 60f:0.0}秒";
			}
			// 【有炮台的那边交给炮台,人守另一边】(主播 11-09:"第一波,假如你左侧放置了炮台,人物就应该去右侧防守")。
			// 门口那 25% 路段里有自己的哨兵 = 这边有炮台;只有一边有时,另一边就是人该守的(prefer)
			// 11-09 第十五场第四波:两边都有炮台(左 4 右 2)后没了偏好,人一直待在左边 → 改成比个数,人守炮台少的那边
			int towerL = Towers(p, -1), towerR = Towers(p, 1);
			int prefer = towerL == towerR ? 0 : towerL > towerR ? 1 : -1;
			// 【联机别横跳】(11-20 BUGS 15:克"先堵左门(路短的那边)"→ 放了左门光环"炮台 左1 右0,人去守少的右边"→ 鱼走进 150 格
			// "联机分工:我守左门",21:24 来回跑了三趟,主播"claude卡了"、弹幕"反复横跳")。联机里有同队队友在线(多远都算,它多半在赶来),
			// 开局就按编号选边(和 PairSide 一致:编号小守左、大守右),也不按炮台转边 —— 队友到了分工不变,队友一直不来时"过半必须去"照样转
			int mateOn = MateOnlineSide(p);
			if (_side == 0)
			{
				_side = mateOn != 0 ? mateOn : prefer != 0 ? prefer : System.Math.Abs(_portalL.X - _crystalCol) <= System.Math.Abs(_portalR.X - _crystalCol) ? -1 : 1;
				_sideSince = Main.GameUpdateCount;
				Log($"先堵{(_side < 0 ? "左" : "右")}门({(mateOn != 0 ? "联机有队友,按编号分边" : prefer != 0 ? "另一边有炮台" : "路短的那边")})");
			}
			_maxL = maxL; _maxR = maxR;
			bool urgent = false;   // 这一下决定了回防或转边:要"赶过去"
			float other = _side < 0 ? maxR : maxL, mine = _side < 0 ? maxL : maxR;
			// 回防:任何一边有怪到了水晶跟前(AtCrystalFrac),人回水晶旁(11-09 第四场:只有一边漏过来时"两边都过 70%"不触发,
			// 主播:"怪物走到了水晶不去管")。有弩车时弩车那边过 HomeFrac 也回。两边都退到 HomeClearFrac 以下再出去
			float sent = _sentrySide < 0 ? maxL : _sentrySide > 0 ? maxR : 0f;
			bool atL = maxL >= AtCrystalFrac, atR = maxR >= AtCrystalFrac;
			bool mateCovers = pairNow != 0 && (MateNearCrystal(p) || !MateFarther(p, pxCrystal, MateFarCells));
			if (pairNow != 0)
			{
				// 两人分工:自己这边到了水晶跟前照常回;对面那边漏的归队友回防(那是它自己这边,它会回),我守门。
				// 队友死了/离水晶 PairCells 格外时 PairSide 是 0,走上面的单人规则,两边都管
				// 11-20:队友不在水晶旁、离水晶又比我远出 MateFarCells 格(卡住了/在别处打)时我也回;差不多远的照旧归它(主播 11-19:"别两人都回防")
				if (!_home && (pairNow < 0 ? maxR : maxL) >= AtCrystalFrac && Main.GameUpdateCount - _pairHoldNoted > 300)
				{ _pairHoldNoted = Main.GameUpdateCount; Log(mateCovers ? $"{(pairNow < 0 ? "右" : "左")}边漏到水晶跟前了,归队友回防(队友{(MateNearCrystal(p) ? "已在水晶旁" : "离水晶比我近")}),我守{(pairNow < 0 ? "左" : "右")}门"
					: $"{(pairNow < 0 ? "右" : "左")}边漏到水晶跟前了,队友离水晶比我远,我也回防"); }
				if (mateCovers) { if (pairNow < 0) atR = false; else atL = false; }
			}
			if (!_home && (atL || atR || zoneMine || late.Length > 0 || _sentrySide != 0 && sent >= HomeFrac))
			{
				_home = true; urgent = true;
				Log($"回防水晶:左边 {farL} {maxL * 100:0}%、右边 {farR} {maxR * 100:0}%{(late.Length > 0 ? ";" + late : "")}{(zoneMine && !atL && !atR ? $";{zoneFoe} 在水晶身边,我离水晶比队友近,我管" : "")}{(pairNow != 0 ? "(两人分工,只看自己这边或队友顾不上的)" : "")}");
			}
			// 两人分工时只看自己这边清没清干净(对面的归队友);水晶身边归我管的那只也要清掉
			else if (_home && (mateCovers && pairNow < 0 || maxR < HomeClearFrac) && (mateCovers && pairNow > 0 || maxL < HomeClearFrac) && late.Length == 0 && !zoneMine)
			{
				_home = false;
				if (_sentrySide == 0 && mateOn == 0) { _side = maxL >= maxR ? -1 : 1; _sideSince = Main.GameUpdateCount; }
				Log($"水晶旁清干净了,往{(_side < 0 ? "左" : "右")}门推");
			}
			// 【联机两人各守一边】(11-18 主播:"撒旦军团对多人守塔的区别,都要考虑")。原版多一个人每种怪同屏上限 ×1.3(IL:
			// Difficulty_N_SpawnMonsterFromGate 按 ActivePlayersCount 连乘),波次要的击杀数不变,奖章每人各掉一份。
			// 两人以前各自按单人规则选边、转边,常挤在同一边。现在队友也在水晶附近时按玩家编号分:小的守左门、大的守右门,不转边;回防照旧
			int pair = PairSide(p);
			if (pair != _pairSide)
			{
				_pairSide = pair;
				Log(pair != 0 ? $"联机分工:队友也在守,我守{(pair < 0 ? "左" : "右")}门" : "联机分工取消(队友不在水晶附近、死了或没在守撒旦),两边都管");
			}
			if (pair != 0) { if (_side != pair) { _side = pair; _sideSince = Main.GameUpdateCount; urgent = true; } }
			// 弩车守一边、人守另一边(主播 11-09):人不转边。联机有队友在线时弩车放自己那边当第二道防线,人不按弩车选边(BUGS 15)
			else if (_sentrySide != 0 && mateOn == 0) _side = -_sentrySide;
			// 主播 11-09:"当任何一边怪物走过一半后,必须去守另一侧" —— 另一边过半就转,不看这边;
			// 两边都过半时去走得更远的那边,要比这边远出 SwitchMargin 才换(第三场两边都到 98%,每 3.5 秒来回跑)
			else if (!_home && other >= SwitchFrac && (mine < SwitchFrac || other > mine + SwitchMargin) && Main.GameUpdateCount - _sideSince > SwitchHoldTicks)
			{
				_side = -_side; _sideSince = Main.GameUpdateCount; urgent = true;
				Log($"转去{(_side < 0 ? "左" : "右")}边:那边的 {(_side < 0 ? farL : farR)} 走到了 {other * 100:0}%(这边最远 {mine * 100:0}%)");
			}
			// 这边门口有炮台、那边没有,这边的怪又没过半:去没炮台的那边守("过半必须去"优先,在上面)。联机有队友在线时不按炮台转(BUGS 15)
			else if (!_home && mateOn == 0 && prefer != 0 && _side != prefer && mine < SwitchFrac && Main.GameUpdateCount - _sideSince > SwitchHoldTicks)
			{
				_side = prefer; _sideSince = Main.GameUpdateCount; urgent = true;
				Log($"炮台 左{towerL} 右{towerR},人去守少的{(_side < 0 ? "左" : "右")}边");
			}
			// 【最后一波去杀黑暗法师】(11-18 联机 T1 第 5 波 139/140 卡住输了:这一波要杀黑暗法师,它在门口附近飘着不过来,两人都在水晶旁回防,
			// 没人去杀)。最后一波、黑暗法师活着,而且别的怪都清了或波次进度到了 90%:去它那边,站在它往水晶方向 MageGapCells 格;
			// 两人分工时只有它在我这边、或者队友顾不上(离水晶远/不在守)才去
			int others = 0;
			NPC mage = _o.HuntMage ? LastWaveMage(p, out others) : null;
			float waveFrac = Main.invasionProgressMax > 0 ? (float)Main.invasionProgress / Main.invasionProgressMax : 0f;
			bool hunt = mage != null && (others == 0 || waveFrac >= 0.9f)
				&& (pairNow == 0 || System.Math.Sign(mage.Center.X - pxCrystal) == pairNow || !mateCovers);
			if (hunt != _huntMage)
			{
				_huntMage = hunt;
				if (hunt) { _home = false; urgent = true; Log($"最后一波只差{mage.TypeName}了(波次进度{waveFrac * 100:0}%、别的怪{others}只),去它那边杀它 ({(int)(mage.Center.X / 16f)},{(int)(mage.Center.Y / 16f)})"); }
				else Log("不用追黑暗法师了,回去守");
			}
			if (urgent && !hunt && (_home || _side != _lastSideLogged)) { if (_home) _homeN++; else _switchN++; }
			_lastSideLogged = _side;
			// 回防时站在怪先到的那一边(有弩车就站弩车那边);不回防就一路往门口推(PushPost)
			var want = hunt ? MagePost(mage) : _home ? HomeOf(_sentrySide != 0 && sent >= HomeFrac ? _sentrySide : maxL >= maxR ? -1 : 1) : PushPost(_side);
			bool moved = false;
			if (System.Math.Abs(want.X - _post.X) >= 4 || want.Y != _post.Y)
			{
				_post = want; moved = true;
				Dodge.SetSite(_boxName, _post.X, _post.Y);
			}
			// 【回防、转边是"赶过去"】(主播 11-09:"问题还是在一侧待的时间过长,我需要能及时回防")。第十一场:1200 帧决定去右边,
			// 路上被"赶路遇怪先打"拦停两次、又在捡魔力,9.5 秒后右边的怪到了 87%。现在:丢下捡魔力/捡奖章/回站位,
			// 直接寻路过去,不受下面"身边有怪不寻路"的限制,路上 FightBreak 不拦(Combat 照样边走边开火),离站位 8 格内才算到
			if (urgent || _rushNav && moved)
			{
				if (_ph == Ph.Loot && LootSweep.IsRunning) LootSweep.Stop("赶去回防/转边");
				if (_ph is Ph.Grab or Ph.Back or Ph.Loot) _ph = Ph.Defend;
				if (Vector2.Distance(p.Center, PostPx) > RushArriveCells * 16f)
				{
					RecedingNav.Start(_post.X, _post.Y, RecedingNav.Mode.Stand);
					_navOurs = true; _rushNav = true; _rushSince = Main.GameUpdateCount;
				}
				return;
			}
			if (_rushNav)
			{
				// 到了,或者寻路停了(被挡、超时)、赶了太久:恢复平时的规则
				if (Vector2.Distance(p.Center, PostPx) <= RushArriveCells * 16f || !RecedingNav.Active || Main.GameUpdateCount - _rushSince > 60 * 20)
					_rushNav = false;
				else return;
			}
			// 平时往外推的小挪动:远的用寻路(不巡航,见 NavRunner.CanCruise),近的交给走位的框。
			// 11-09 第五场第 4 波人死了:30 秒挨 11 下,几乎都是"走位没管 寻路中"(寻路时走位让路,标枪、炸弹全吃)。
			// 身边 NavSafeCells 格内有撒旦军队的怪、或者有弹幕要到,不发寻路(正在走的也停),只挪框让走位边躲边靠过去
			// 捡魔力/捡奖章/回站位时只管紧急的(上面),普通的回站位寻路不发 —— 11-09 第十五场:它把波间捡魔力顶掉,两次都"捡到 0 件"
			if (_ph != Ph.Defend) return;
			bool danger = !_home && (Dodge.IncomingShot(p) || NearFoe(p, NavSafeCells));
			if (danger) { if (RecedingNav.Active && _navOurs) { RecedingNav.Stop(); _navOurs = false; } return; }
			if (!RecedingNav.Active && Vector2.Distance(p.Center, PostPx) > NavCells * 16f)
			{ RecedingNav.Start(_post.X, _post.Y, RecedingNav.Mode.Stand); _navOurs = true; }
		}

		static bool _huntMage;
		static int _lastSideLogged;
		const int MageGapCells = 8;

		// 最后一波还活着的黑暗法师(离我最近的那只);others = 场上别的撒旦军队的怪
		static NPC LastWaveMage(Player p, out int others)
		{
			others = 0;
			if (Dd2.Wave < Dd2.Waves(Dd2.Tier)) return null;
			NPC best = null; float bd = float.MaxValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!Dd2.IsFoe(n)) continue;
				if (n.type is Terraria.ID.NPCID.DD2DarkMageT1 or Terraria.ID.NPCID.DD2DarkMageT3)
				{
					float d = Vector2.Distance(n.Center, p.Center);
					if (d < bd) { bd = d; best = n; }
				}
				else others++;
			}
			return best;
		}

		// 站在黑暗法师往水晶那边 MageGapCells 格(不越过水晶、不出门)
		static Point MagePost(NPC mage)
		{
			int side = mage.Center.X / 16f < _crystalCol ? -1 : 1;
			var g = side < 0 ? _portalL : _portalR;
			int x = (int)(mage.Center.X / 16f) - side * MageGapCells;
			x = side > 0 ? System.Math.Clamp(x, _crystalCol, g.X) : System.Math.Clamp(x, g.X, _crystalCol);
			return OnPlatformIfNear(new Point(x, _click.Y));
		}

		// 正在赶去回防/转边(FightBreak 看到就不在路上停下打)
		static bool _rushNav;
		static uint _rushSince;
		const int RushArriveCells = 8;
		public static bool Rushing => IsRunning && _rushNav && RecedingNav.Active;
		static float _maxL, _maxR;

		const int NavSafeCells = 15;
		static bool _navOurs;
		static bool NearFoe(Player p, int cells)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Dd2.IsFoe(Main.npc[i]) && Vector2.Distance(Main.npc[i].Center, p.Center) < cells * 16f) return true;
			return false;
		}

		// 【往门口推】(主播 11-09:"堵右门的前提是从中线到右侧没怪了才能去堵")。这一边水晶到门之间还有怪:
		// 站在离水晶最近的那只往水晶方向 PushGapCells 格(打它,它死了站位就往外挪一截);这一段清空了才站到门口 CampCells 格
		const int PushGapCells = 10, NavCells = 15;
		// 回防兜底:任何一边到 70%(原来 85% 是到了水晶跟前,水晶已经在掉血)
		const float AtCrystalFrac = 0.7f;
		// 谁先到水晶:人翼飞按 5px/帧(实测巡航横速最快 6.3),怪最慢按 1.2px/帧,人另留 2 秒反应
		const float PlayerPx = 5f, MinFoePx = 1.2f;
		const int RushMarginTicks = 120;
		static Point PushPost(int side)
		{
			var camp = CampOf(side);
			var g = side < 0 ? _portalL : _portalR;
			int outDir = System.Math.Sign(g.X - _crystalCol);
			NPC front = null; float fp = -1f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!Dd2.IsFoe(n) || System.Math.Sign(n.Center.X / 16f - _crystalCol) != outDir) continue;
				float pr = Progress(n);
				if (pr > fp) { fp = pr; front = n; }
			}
			float campPr = 1f - (float)System.Math.Abs(camp.X - _crystalCol) / System.Math.Max(1, System.Math.Abs(g.X - _crystalCol));
			if (front == null || fp <= campPr) return camp;
			int x = (int)(front.Center.X / 16f) - outDir * PushGapCells;
			// 不越过水晶、不越过门口站位
			x = outDir > 0 ? System.Math.Clamp(x, _crystalCol, camp.X) : System.Math.Clamp(x, camp.X, _crystalCol);
			return OnPlatformIfNear(new Point(x, _click.Y));
		}

		static void RestoreDefend()
		{
			Dd2Target.Gate = false;
			if (_boxOurs && Dodge.SiteName == _boxName) Dodge.ClearSite("撒旦军队结束");
			_boxOurs = false;
			if (_huntWas && !HuntMode.On) HuntMode.SetOn(true);
			_huntWas = false;
		}

		static void StartWaveBook()
		{
			_waveStartTick = (int)Main.GameUpdateCount;
			var c = Dd2.CrystalNpc;
			_crystalMin = _lastCrystalLife = c != null ? c.life : 0;
			_crystalHits = 0; _hurtN = 0; _hurtHp = 0; _touched.Clear();
			_flyerWave = false; _flyerName = ""; _homeN = 0; _switchN = 0;
		}
		static int _homeN, _switchN;   // 这一波回防几趟、转边几次(看横跳)

		static void CloseWaveBook(string how)
		{
			int sec = ((int)Main.GameUpdateCount - _waveStartTick) / 60;
			var c = Dd2.CrystalNpc;
			string kinds = string.Join("、", _touched.GroupBy(k => k % 100000).Select(g => $"{Lang.GetNPCNameValue(g.Key)}{g.Count()}"));
			string line = $"第{_wave}波{how}:用时{sec}秒,水晶最低{_crystalMin}/{(c != null ? c.lifeMax : 0)}、挨碰{_crystalHits}下、摸到水晶的怪{_touched.Count}只{(kinds.Length > 0 ? $"({kinds})" : "")},人挨打{_hurtN}次{_hurtHp}血,回防{_homeN}趟、转边{_switchN}次{(_flyerWave ? $",有飞的({_flyerName})" : "")}";
			_waveLog.Add(line);
			Log(line);
		}

		// 每帧记账:水晶血、人挨打、摸到水晶的怪、波号变化
		static void Book(Player p)
		{
			var c = Dd2.CrystalNpc;
			if (c != null)
			{
				_lastCrystal = c.Center;
				if (c.life < _lastCrystalLife) _crystalHits++;
				_lastCrystalLife = c.life;
				if (c.life < _crystalMin) _crystalMin = c.life;
				if (c.life < _runCrystalMin) _runCrystalMin = c.life;
				if (!_warn50 && c.life < c.lifeMax / 2) { _warn50 = true; Emit("crystal", ",\"note\":\"水晶血不到一半\""); Log($"水晶血不到一半 {c.life}/{c.lifeMax}"); }
				if (!_warn25 && c.life < c.lifeMax / 4) { _warn25 = true; Emit("crystal", ",\"note\":\"水晶血不到四分之一\""); Log($"水晶血不到四分之一 {c.life}/{c.lifeMax}"); }
				for (int i = 0; i < Main.maxNPCs; i++)
				{
					var n = Main.npc[i];
					if (Dd2.IsFoe(n) && n.Hitbox.Intersects(c.Hitbox)) _touched.Add(i * 100000 + n.type);
				}
			}
			if (Dodge.LastHurtTick != _lastHurtTick)
			{
				_lastHurtTick = Dodge.LastHurtTick;
				_hurtN++; _runHurtN++;
				int lost = System.Math.Max(0, _lastPlayerLife - p.statLife);
				_hurtHp += lost; _runHurtHp += lost;
			}
			_lastPlayerLife = p.statLife;
			if (Dd2.Wave != _wave && Live)
			{
				if (_wave > 0) CloseWaveBook("打完");   // 开局捡魔力那几帧 _wave 还是 0,不算一波
				Emit("wave", ",\"note\":\"第" + Dd2.Wave + "波要开始了\"");
				_wave = Dd2.Wave; StartWaveBook();
				_skipGaveUp = false; _medalSweepDone = false; _manaSweeps = 0;
			}
		}

		static void TickDefend(Player p)
		{
			if (!Live) { BeginEnding(); return; }
			Dd2Target.Gate = true;
			GateGuard(p);
			TryGrabMana(p);
			if (_ph != Ph.Defend) return;
			// 波间:场上没怪了,先捡水晶身上的奖章,再看要不要跳过
			if (Dd2.BreakLeft > 0 && Dd2.FoeCount() == 0)
			{
				var c = Dd2.CrystalNpc;
				// 【波间奖章点名捡】(11-19 联机第五天 bug 1:第 4、5 波掉的奖章 LootSweep 回"范围里没有怪物掉的东西",一枚没捡)。
				// 奖章是 DD2Event.DropMedals → NPC.DropItemInstanced 掉的(联机服务器给每人发一份 90 号包),不是怪掉的,
				// 默认的 LootSweep 只捡 LootTag(怪物掉落)。改成 only 奖章;落点会滚到座子两边,半径放宽到 MedalSweepCells
				if (!_medalSweepDone && c != null && Dd2.MedalsOnGround(c.Center, MedalSweepCells) > 0)
				{
					_medalSweepDone = true;
					int n = Dd2.MedalsOnGround(c.Center, MedalSweepCells);
					if (LootSweep.Start((int)(c.Center.X / 16f), (int)(c.Center.Y / 16f), (int)MedalSweepCells, 25, out string why, MedalOnly))
					{ _ph = Ph.Loot; Emit("medal", ",\"on_ground\":" + n); Log($"水晶身上掉了{n}枚奖章,去捡"); return; }
					Log($"奖章没去捡:{why}");
				}
				// 以太魔力(主播 11-09:"天国魔力有办法去拾取吗"、"我希望每次能够先捡完天国魔力后再开启下一波"):
				// 波间捡整条路上的(两个门之间、桥面上);路上还有魔力就不跳过休息
				// 只捡路上的魔力,一个一个走过去捡(离人最近的先),捡完或休息快结束为止
				float sweep = SweepCells();
				if (c != null && Dd2.BreakLeft > 60)
				{
					int n = LaneMana();
					if (n > 0 && GrabLaneMana(p, sweep * 2f, sweep: true))
					{
						if (++_manaSweeps == 1) Log($"波间捡路上的以太魔力:{n}个(身上{Dd2.Count(p, Dd2.Mana)})");
						return;
					}
				}
				if (_o.SkipWaits && !_skipGaveUp && Dd2.BreakLeft > 120 && p.statLife >= p.statLifeMax2 * SkipHpFrac
					&& (c == null || Dd2.MedalsOnGround(c.Center, MedalSweepCells) == 0 && LaneMana() == 0))
				{ BeginGo(ClickFor.Skip); return; }
			}
		}

		const float MedalSweepCells = 20f;
		static readonly HashSet<int> MedalOnly = new() { Dd2.Medal };

		static void TickLoot(Player p)
		{
			if (!Live) { BeginEnding(); return; }
			if (LootSweep.IsRunning)
			{
				if (Dd2.BreakLeft <= 0 && Dd2.FoeCount() > 0) { LootSweep.Stop("下一波来了"); BeginBack(); }
				return;
			}
			Log($"捡完了({LootSweep.Outcome} {LootSweep.Reason}),身上奖章{Dd2.Count(p, Dd2.Medal)}");
			BeginBack();
		}

		// 回站位
		static void BeginBack()
		{
			_ph = Ph.Back;
			RecedingNav.Start(_post.X, _post.Y, RecedingNav.Mode.Stand);
		}

		static void TickBack(Player p)
		{
			if (!Live) { BeginEnding(); return; }
			if (RecedingNav.Active) return;
			_ph = Ph.Defend;
		}

		// ── 死了 ──

		static void TickDead(Player p)
		{
			if (!Live) { BeginEnding(); return; }
			if (_abandoned) return;
			if (_returns >= _o.MaxReturns)
			{
				_abandoned = true;
				Log($"死了{_deaths}次,回去{_returns}次用完了,不回了,等事件自己结束");
				return;
			}
			_returns++;
			var c = Dd2.CrystalNpc;
			float far = c != null ? Vector2.Distance(p.Center, c.Center) / 16f : 0f;
			Point pat = default;
			int pd = c != null ? Dd2.NearestPylon((int)(c.Center.X / 16f), (int)(c.Center.Y / 16f), out pat) : -1;
			_ph = Ph.Return;
			if (far > 200f && pd >= 0 && pd <= 120 && PylonTravel.Start(null, (int)(c.Center.X / 16f), (int)(c.Center.Y / 16f), out string pwhy))
			{ Log($"第{_returns}次回去:离水晶{far:0}格,先坐晶塔({pat.X},{pat.Y})"); return; }
			Log($"第{_returns}次回去:离水晶{far:0}格,寻路回站位({_post.X},{_post.Y})");
			RecedingNav.Start(_post.X, _post.Y, RecedingNav.Mode.Stand);
		}

		static void TickReturn(Player p)
		{
			if (!Live) { BeginEnding(); return; }
			if (PylonTravel.IsRunning) return;
			if (RecedingNav.Active) return;
			if (Vector2.Distance(p.Center, PostPx) > 6 * 16f && _subFrames++ < 3)
			{ RecedingNav.Start(_post.X, _post.Y, RecedingNav.Mode.Stand); return; }
			_subFrames = 0;
			Emit("return", ",\"returns\":" + _returns);
			Log($"回到站位附近({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)})");
			BeginDefend(p);
		}

		// ── 结束 ──

		static void BeginEnding()
		{
			if (_ph is Ph.Loot && LootSweep.IsRunning) LootSweep.Stop("事件结束了");
			if (RecedingNav.Active && _ph is Ph.Back or Ph.Return or Ph.Grab or Ph.Go) RecedingNav.Stop();
			var p0 = Main.LocalPlayer;
			if (p0 != null && _ph == Ph.Sentry) p0.controlUseItem = false;
			CloseWaveBook(_verdict > 0 ? "打赢" : _verdict < 0 ? "水晶碎了" : "结束");
			_ph = Ph.Ending; _subFrames = 0; _endWaitFrames = 0; _medalsAtEnd = _medalsPicked;
			Log(_verdict > 0 ? $"打赢了({_verdictBy}),等原版放完胜利动画掉奖章" : _verdict < 0 ? $"水晶碎了({_verdictBy}),等原版结束事件"
				: "事件没了,还没判出输赢,等原版公告和奖章");
		}

		// 等原版放完 10 秒动画、事件结束(Ongoing=false)→ 等胜利奖章落地/公告到 → 先点名捡奖章(水晶周围 EndSweepCells 格)→ 再捡怪掉的
		static void TickEnding(Player p)
		{
			if (Dd2.Ongoing && ++_subFrames < EndWaitTicks) return;
			if (_endWaitFrames++ == 0) RestoreDefend();
			int tier = DD2EventTier();
			// 胜利奖章:从判出输赢(BeginEnding)起多捡到的 + 水晶周围地上的
			int got = _medalsPicked - _medalsAtEnd + Dd2.MedalsOnGround(_lastCrystal, EndSweepCells);
			// 赢了:服务器在胜利动画放完那一刻 DropMedals(联机走 90 号包,客户端可能晚几帧到),等到够数再去;
			// 还没判出来:等公告(赢的公告和奖章同一刻发,输的公告比事件结束早 9 秒多);输了:稍等一下就去捡波间漏下的
			bool wait = _verdict > 0 ? got < Dd2.WinMedals(tier) : true;
			int limit = _verdict < 0 ? EndLoseWaitTicks : EndMedalWaitTicks;
			if (wait && _endWaitFrames < limit) return;
			if (_verdict == 0) GuessVerdict(tier, got);
			int cx = (int)(_lastCrystal.X / 16f), cy = (int)(_lastCrystal.Y / 16f);
			int n = Dd2.MedalsOnGround(_lastCrystal, EndSweepCells);
			_ph = Ph.EndMedals; _endMedalTries = _endMedalWait = 0;
			if (LootSweep.Start(cx, cy, EndSweepCells, 60, out string why, MedalOnly))
				Log($"去水晶最后的位置({cx},{cy})周围 {EndSweepCells} 格捡护卫奖章(地上 {n} 枚)");
			else Log($"结束后没去捡奖章:{why}");
		}

		static int _medalsAtEnd;

		// 事件结束了还没有任何信号(人死着错过了水晶动画、公告也没收到):看结束后水晶旁出现的奖章够不够胜利那一份,
		// 再看这一档"打赢过"的世界标记(WorldData 同步)是不是这一场从 false 变成了 true
		static void GuessVerdict(int tier, int medalsAfterEnd)
		{
			int need = Dd2.WinMedals(tier);
			if (need > 0 && medalsAfterEnd >= need) { _verdict = 1; _verdictBy = $"结束后水晶旁出现 {medalsAfterEnd} 枚奖章(T{tier} 胜利奖励 {need} 枚)"; }
			else if (!_downedAtStart && DownedTier(tier)) { _verdict = 1; _verdictBy = $"世界的 T{tier} 撒旦军队通关标记这一场变成了 true"; }
			else { Log("没收到原版公告、没看到水晶动画、结束后也没出现胜利奖章:判不出输赢"); return; }
			Log($"按结束后的迹象判赢:{_verdictBy}");
		}

		// 【地上还有奖章就隔一秒再去】(11-19 MPTest 实测:胜利那一刻克悬在守门站位上,寻路起点不合法连着 3 次 no_route,
		// LootSweep 12 帧内就把"回头再试"用完、记"不捡了",15 枚留在水晶旁)。落地/挪开以后再开一次,最多 EndMedalRetries 次
		const int EndMedalRetries = 8, EndMedalRetryGap = 60;
		static int _endMedalTries, _endMedalWait;

		// 【奖章卡在座子格里】(11-26 第四天 P1:鱼的 15 枚胜利奖章在 (3596,216) = 座子 5×4 格的顶行,第一次寻路起点不合法 no_route,
		// Unreachable 拉黑 30 秒;后面 8 次"再去捡"隔 1 秒一次,全撞在拉黑上,一步没走就收工)。
		// 现在每次重试先清掉奖章的拉黑;第 2 次起不按奖章位置找路,直接走到座子正中那格地面(座子不挡人,奖章在拾取半径里自己吸过来)
		static bool _endMedalWalk;
		static void ClearMedalBlocks()
		{
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it.active && it.type == Dd2.Medal && Vector2.Distance(it.Center, _lastCrystal) <= EndSweepCells * 16f)
					Unreachable.ClearItem(it.type, (int)(it.Center.X / 16f), (int)(it.Center.Y / 16f));
			}
		}

		static void TickEndMedals(Player p)
		{
			if (LootSweep.IsRunning) return;
			if (_endMedalWalk)
			{
				if (RecedingNav.Active) return;
				if (++_endMedalWait < 30) return;   // 站定半秒让奖章吸过来
				_endMedalWalk = false;
			}
			int left = Dd2.MedalsOnGround(_lastCrystal, EndSweepCells);
			if (left > 0 && _endMedalTries < EndMedalRetries)
			{
				if (++_endMedalWait < EndMedalRetryGap) return;
				_endMedalWait = 0; _endMedalTries++;
				ClearMedalBlocks();
				// 偶数次:走到座子正中地面(座子还在就用座子点,没了用水晶最后的位置往下找地面)
				if (_endMedalTries % 2 == 0)
				{
					Point at = _click != Point.Zero ? _click : new Point((int)(_lastCrystal.X / 16f), (int)(_lastCrystal.Y / 16f) + 2);
					RecedingNav.Start(at.X, at.Y, RecedingNav.Mode.Stand);
					_endMedalWalk = true;
					Log($"水晶旁地上还有 {left} 枚奖章,第 {_endMedalTries} 次:直接走到座子正中({at.X},{at.Y})站一下(奖章多半卡在座子格里)");
					return;
				}
				int rx = (int)(_lastCrystal.X / 16f), ry = (int)(_lastCrystal.Y / 16f);
				if (LootSweep.Start(rx, ry, EndSweepCells, 60, out string rwhy, MedalOnly))
				{ Log($"水晶旁地上还有 {left} 枚奖章({LootSweep.Reason}),第 {_endMedalTries} 次再去捡(已清掉拉黑)"); return; }
				Log($"再去捡奖章没开成:{rwhy}");
			}
			if (left > 0) Emit("medals_left", ",\"on_ground\":" + left + ",\"x\":" + (int)(_lastCrystal.X / 16f) + ",\"y\":" + (int)(_lastCrystal.Y / 16f));
			_endMedalTries = _endMedalWait = 0; _endMedalWalk = false;
			Log($"奖章捡完了({LootSweep.Outcome} {LootSweep.Reason}),这场捡到 {_medalsPicked} 枚,身上 {Dd2.Count(p, Dd2.Medal)} 枚{(MedalsInPet(p) is int pm && pm > 0 ? $"、小鲸鱼里 {pm} 枚(背包满时捡的进了宠物)" : "")}");
			// 再捡怪掉的东西(食人魔、Betsy 的掉落);15 格内,原来的结束捡东西
			int cx = (int)(_lastCrystal.X / 16f), cy = (int)(_lastCrystal.Y / 16f);
			_ph = Ph.EndLoot;
			if (!LootSweep.Start(cx, cy, 15, 40, out string why)) Log($"结束后没去捡怪掉的:{why}");
		}

		static void TickEndLoot(Player p)
		{
			if (LootSweep.IsRunning) return;
			if (_verdict > 0) Finish("won", "打赢了");
			else if (_verdict < 0) Finish("lost", _abandoned ? "人死太多次没回去,水晶碎了" : "水晶碎了");
			else Finish("unknown", "事件结束了,但没判出输赢(没收到原版公告、没看到水晶动画,水晶旁也没有胜利奖章)");
		}

		// ── 每帧(SetControls 里、Combat 前面) ──

		public static void Tick(Player p)
		{
			if (!IsRunning) return;
			if (p == null || !p.active) return;
			_frames++;
			Observe(p);
			if (_ph is Ph.Defend or Ph.Loot or Ph.Back or Ph.Return or Ph.Dead or Ph.Grab or Ph.Sentry or Ph.Mana || (_ph is Ph.Go or Ph.Click) && _clickFor == ClickFor.Skip) Book(p);

			// 死了:原版不判输。SetControls 在人死着的时候不跑,复活后第一帧这里看到死亡次数变了
			if (p.numberOfDeathsPVE != _deathsBase + _deaths && _ph is not (Ph.Ending or Ph.EndMedals or Ph.EndLoot))
			{
				_deaths = p.numberOfDeathsPVE - _deathsBase;
				StopSubJobs();
				Emit("dead", ",\"deaths\":" + _deaths);
				Log($"人死了(第{_deaths}次),水晶{(Dd2.CrystalNpc is NPC c0 ? $"{c0.life}/{c0.lifeMax}" : "没了")}");
				if (_ph is Ph.Buy or Ph.Place || (_ph is Ph.Go or Ph.Click) && _clickFor == ClickFor.Start)
				{ Finish("failed", "开打前人死了"); return; }
				_ph = Ph.Dead;
			}
			if (p.dead) return;
			if (MateStarted(p)) return;
			if (Live && _ph is Ph.Defend or Ph.Grab or Ph.Loot or Ph.Back or Ph.Sentry or Ph.Mana or Ph.Return) GuardOthers();
			// 补哨兵比捡魔力、捡奖章、回站位都优先
			if (_ph is Ph.Defend or Ph.Grab or Ph.Loot or Ph.Back && Live) KeepSentries(p);
			// 捡魔力/捡奖章/回站位时也盯着两边,要回防或转边就丢下手上的赶过去(Defend 阶段在 TickDefend 里看)
			if (_ph is Ph.Grab or Ph.Loot or Ph.Back && Live) GateGuard(p);

			switch (_ph)
			{
				case Ph.Buy: TickBuy(p); break;
				case Ph.Place: TickPlace(p); break;
				case Ph.Go: TickGo(p); break;
				case Ph.Click: TickClick(p); break;
				case Ph.Mana: TickMana(p); break;
				case Ph.Sentry: TickSentry(p); break;
				case Ph.Grab: TickGrab(p); break;
				case Ph.Defend: TickDefend(p); break;
				case Ph.Loot: TickLoot(p); break;
				case Ph.Back: TickBack(p); break;
				case Ph.Dead: TickDead(p); break;
				case Ph.Return: TickReturn(p); break;
				case Ph.Ending: TickEnding(p); break;
				case Ph.EndMedals: TickEndMedals(p); break;
				case Ph.EndLoot: TickEndLoot(p); break;
			}
		}

		// ── 状态 ──

		static string J(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		static string PhaseCn(Ph ph) => ph switch
		{
			Ph.Buy => "找酒馆老板买东西", Ph.Place => "放水晶座", Ph.Go => "走到水晶座旁", Ph.Click => "右键水晶座",
			Ph.Mana => "捡开局的以太魔力", Ph.Sentry => "放哨兵", Ph.Grab => "捡以太魔力", Ph.Defend => _home ? "回防水晶" : "守门",
			Ph.Loot => "捡奖章和魔力", Ph.Back => "回站位", Ph.Dead => "等复活", Ph.Return => "复活后回去",
			Ph.Ending => _verdict > 0 ? "打赢了,等原版放完胜利动画掉奖章" : _verdict < 0 ? "水晶碎了,等原版结束事件" : "等原版结束事件",
			Ph.EndMedals => "打完捡护卫奖章", Ph.EndLoot => "打完捡东西", Ph.Done => "结束", _ => "空闲",
		};

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var c = Dd2.CrystalNpc;
			var sb = new StringBuilder("{");
			// progress_pct / phase_cn 给 DSH 的 tb_wait 报进度、判卡没卡用(它读 /<任务>_status)
			// 联机客户端 OngoingDifficulty 拿不到(0),Waves(0) 当 7 波:T1 显示成"第1/7波"(11-26 鱼)。按 DD2EventTier 推
			int tierNow = Dd2.Ongoing ? DD2EventTier() : Dd2.TierNow;
			int waves = Dd2.Waves(tierNow), w = System.Math.Clamp(Dd2.Wave, 0, waves);
			float waveFrac = Main.invasionProgressMax > 0 ? System.Math.Clamp((float)Main.invasionProgress / Main.invasionProgressMax, 0f, 1f) : 0f;
			int pct = Dd2.Ongoing && w > 0 ? (int)((w - 1 + waveFrac) / waves * 100f) : Outcome == "won" ? 100 : 0;
			// 【不是我开的场也照原版报】(11-27 第五天 鱼 1 / 克 P0-2:克开的第六场在打第 3~6 波,鱼的 status 一直回"没在跑(上一场 won…)",
			// 主播问第几波答不上来,鱼两次说要重开)。原版这些在联机客户端上本来就同步(反编译 1.4.5.8 核对):
			//   DD2Event.Ongoing ← 世界数据包 7(bitsByte[4]);波次/进度 ← 包 78 广播给所有人(invasionProgressWave);
			//   波间休息 ← 包 116(TimeLeftBetweenWaves);水晶 548 netAlways,血量/ai 离多远都同步。不用加包。
			// 本机没在自动守、原版事件在打:running 照样给 true(老插件按它选"进行中"那行),mine_running=false、owner 说是谁开的;
			// 站位/日志/死亡/这场捡到这些只属于"我这一场"的字段留空或清零,上一场的结果挪到 my_last
			bool mine = IsRunning;
			bool other = !mine && Dd2.Ongoing;
			// 队友 20 秒内报来的 doing 里带 dd2(TeamStatus,原有的包 200,不新加)
			var mates = mine ? new List<string>() : TeamStatus.MatesDoing("dd2");
			string owner = mine ? "me" : other ? (mates.Count > 0 ? "teammate" : "unknown") : "none";
			string otherNote = !other ? (!mine && mates.Count > 0 ? $"{string.Join("、", mates)} 在准备撒旦(买东西/放座子/走去座子),原版事件还没开打" : "")
				: (mates.Count > 0 ? $"{string.Join("、", mates)} 开的场在打,不是我开的,我没在自动守" : "原版事件在打,但不是我在自动守(可能是主播手动开的,或我 /dd2_stop 停了)")
				+ ";要一起守发 /dd2_start(会接上已经在打的事件,不买不放座子)";
			sb.Append("\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(mine || other ? "true" : "false")
			  .Append(",\"mine_running\":").Append(mine ? "true" : "false")
			  .Append(",\"owner\":\"").Append(owner).Append('"')
			  .Append(",\"owner_note\":\"").Append(J(otherNote)).Append('"')
			  .Append(",\"my_last\":{\"outcome\":\"").Append(J(Outcome)).Append("\",\"reason\":\"").Append(J(Reason)).Append("\"}")
			  .Append(",\"phase\":\"").Append(other ? "NotMine" : _ph.ToString()).Append('"')
			  .Append(",\"phase_cn\":\"").Append(J(other ? otherNote : PhaseCn(_ph))).Append('"')
			  .Append(",\"progress_pct\":").Append(pct)
			  .Append(",\"reason\":\"").Append(J(other ? otherNote : Reason)).Append('"')
			  .Append(",\"ongoing\":").Append(Dd2.Ongoing ? "true" : "false")
			  .Append(",\"tier\":").Append(tierNow)
			  .Append(",\"wave\":").Append(Dd2.Ongoing ? Dd2.Wave : 0).Append(",\"waves\":").Append(waves)
			  .Append(",\"progress\":[").Append(Main.invasionProgress).Append(',').Append(Main.invasionProgressMax).Append(']')
			  .Append(",\"break_left_s\":").Append(Dd2.BreakLeft / 60)
			  .Append(",\"crystal\":").Append(c != null ? $"[{c.life},{c.lifeMax}]" : "null")
			  .Append(",\"crystal_at\":").Append(c != null ? $"[{(int)(c.Center.X / 16f)},{(int)(c.Center.Y / 16f)}]" : "null")
			  .Append(",\"crisis\":").Append(Dd2Target.InCrisis ? "true" : "false")
			  .Append(",\"foes\":").Append(Dd2.FoeCount())
			  .Append(",\"portals\":[").Append(string.Join(",", Dd2.Portals().Select(n => $"[{(int)(n.Center.X / 16f)},{(int)(n.Bottom.Y / 16f)}]"))).Append(']')
			  // 下面站位到 log 这些是"我这一场"的账;不是我开的场(other)时清零/留空,别把上一场的当成这一场(11-27)
			  .Append(",\"stand_click\":").Append(other ? "null" : $"[{_click.X},{_click.Y}]")
			  .Append(",\"post\":").Append(other ? "null" : $"[{_post.X},{_post.Y}]")
			  .Append(",\"site\":\"").Append(J(!other && _site != null ? Arena.Name(_site) : "")).Append('"')
			  .Append(",\"sentries\":[").Append(p != null ? OwnSentries(p) : 0).Append(',').Append(p != null ? p.maxTurrets : 0).Append(']')
			  .Append(",\"mana\":").Append(p != null ? Dd2.Count(p, Dd2.Mana) : 0)
			  .Append(",\"medals\":").Append(p != null ? Dd2.Count(p, Dd2.Medal) : 0)
			  // medals_gained:这一场真实捡到的(11-19 起;买东西阶段的进出不算);medals_net:背包现在 - 开始时(含酒馆老板送的、买弩车花的)
			  .Append(",\"medals_gained\":").Append(other ? 0 : _medalsPicked)
			  .Append(",\"medals_net\":").Append(p != null && !other ? Dd2.Count(p, Dd2.Medal) - _medalsAtStart : 0)
			  // picked_up:这一场(从开打起)背包里多出来的东西,不含奖章/以太魔力/水晶/钱;结束时定格,跑着时是到现在为止
			  .Append(",\"picked_up\":{").Append(other ? "" : string.Join(",", PickedNow(p).Select(x => $"\"{J(Lang.GetItemNameValue(x.Type))}\":{x.N}"))).Append('}')
			  .Append(",\"sentry_fails\":").Append(other ? 0 : _sentryFails)
			  // 11-26:鱼整场看不到弩车放了几台、为什么不放、放在哪边(14 台全在右边)。sentry_side -1 左 / 1 右 / 0 还没定
			  .Append(",\"sentry_side\":").Append(other ? 0 : _sentrySide)
			  .Append(",\"sentry_note\":\"").Append(J(other ? "" : _noSpotNoted)).Append('"')
			  .Append(",\"medals_in_pet\":").Append(p != null ? MedalsInPet(p) : 0)
			  // 11-20:两人分工守哪边(0 = 没分工,两边都管)、这一波是不是有飞的且我按远程往里收、在不在追黑暗法师
			  .Append(",\"pair_side\":").Append(PairNow)
			  .Append(",\"flyer_post\":").Append(p != null && IsRunning && FlyerPost(p) ? "true" : "false")
			  .Append(",\"hunting_mage\":").Append(!other && _huntMage ? "true" : "false")
			  .Append(",\"medals_on_ground\":").Append(other ? (c != null ? Dd2.MedalsOnGround(c.Center, EndSweepCells) : 0)
					: _lastCrystal != Vector2.Zero ? Dd2.MedalsOnGround(_lastCrystal, EndSweepCells) : 0)
			  // verdict:won / lost / ""(还没判出来);verdict_by:依据(原版公告 / 原版标记 / 水晶动画 / 结束后的奖章)
			  // 不是我开的场:看水晶动画现判(原版 ai[1] 同步,见 Dd2.Won/Lost),上一场的结论不报
			  .Append(",\"verdict\":\"").Append(other ? (Dd2.Won ? "won" : Dd2.Lost ? "lost" : "") : _verdict > 0 ? "won" : _verdict < 0 ? "lost" : "").Append('"')
			  .Append(",\"verdict_by\":\"").Append(J(other ? (Dd2.Won || Dd2.Lost ? "水晶动画(ai[1])" : "") : _verdictBy)).Append('"')
			  .Append(",\"deaths\":").Append(other ? 0 : _deaths).Append(",\"returns\":").Append(other ? 0 : _returns)
			  .Append(",\"hurt\":[").Append(other ? 0 : _runHurtN).Append(',').Append(other ? 0 : _runHurtHp).Append(']')
			  .Append(",\"crystal_min\":").Append(other || _runCrystalMin == int.MaxValue ? -1 : _runCrystalMin)
			  .Append(",\"zone\":").Append(Dd2.ZoneOn ? $"[{Dd2.ZoneTiles.X},{Dd2.ZoneTiles.Y},{Dd2.ZoneTiles.Width},{Dd2.ZoneTiles.Height}]" : "null")
			  .Append(",\"me\":").Append(p != null ? $"[{(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}]" : "null")
			  .Append(",\"pick\":\"").Append(J(Dd2Target.LastWhy)).Append('"')
			  // 11-26:守塔时战斗这一帧在干什么(查"站着不出手"用):Combat.Last、目标、手上拿的、鼠标上有没有东西
			  .Append(",\"combat_last\":\"").Append(J(Combat.Last)).Append('"').Append(",\"combat_target\":").Append(Combat.Target)
			  .Append(",\"held\":\"").Append(J(p?.HeldItem?.Name ?? "")).Append("\",\"cursor\":\"").Append(J(CursorItem.Holding ? Main.mouseItem.Name : "")).Append('"')
			  .Append(",\"waves_log\":[").Append(other ? "" : string.Join(",", _waveLog.Select(s => "\"" + J(s) + "\""))).Append(']')
			  .Append(",\"log\":[").Append(other ? "" : string.Join(",", _log.TakeLast(15).Select(s => "\"" + J(s) + "\""))).Append(']')
			  .Append('}');
			return sb.ToString();
		}

		// 手动跳过这一次波间等待
		public static bool Skip(out string why)
		{
			why = "";
			if (!Live) { why = "事件没在打"; return false; }
			if (Dd2.BreakLeft <= 60) { why = "现在不在波间休息"; return false; }
			if (_ph != Ph.Defend) { why = $"现在在{_ph},等回到守的阶段"; return false; }
			_skipGaveUp = false;
			BeginGo(ClickFor.Skip);
			return true;
		}
	}
}
