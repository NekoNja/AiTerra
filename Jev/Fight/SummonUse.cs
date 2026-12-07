using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【召唤物和哨兵】(11-12 主播:"自动战斗中也加入哨兵的使用,以及在没有召唤物的情况,使用召唤杖直到上限")。
	// 只挑东西、记状态;按键、瞄准、抢手都在 Combat.Tick 里(和黄金雨/雨云魔杖"先放一下"同一条路)。
	//   召唤物:场上一个自己的召唤物都没有(slotsMinions == 0,比如刚复活、刚换世界)→ 用伤害最高的召唤杖一下一下召,
	//          直到 slotsMinions + 这根杖占的格数 > maxMinions。有没有怪都召,只要手闲着。召了 3 下格数没涨就停 60 秒
	//          11-23 起有召唤物但有空格(新做了杖、穿了加上限的甲)也补:每秒查一次,放得下一根能用的杖就补满(补空格失败停 5 分钟)
	//   哨兵:有看得见的怪(40 格内),场上自己的哨兵少于 maxTurrets(或者旧的都在 40 格外了)→ 放一个在身前朝怪那边。
	//         放了 1 秒没多出来记一次失败,3 次停 30 秒
	// 判断"是召唤杖":shoot 的弹幕 minion = true 且 buffType > 0;"是哨兵杖":item.sentry
	public static class SummonUse
	{
		public static bool Minions = true;
		public static bool Sentries = true;
		public static string Last = "";

		const int SettleTicks = 12;        // 挥完等这么久,slotsMinions 才更新
		const int MaxFails = 3;
		const int MinionCooldown = 60 * 60, SentryCooldown = 30 * 60;
		const int SentryRangeCells = 40, SentryStaleCells = 40;
		const int SentryWaitTicks = 60;

		public static bool IsMinionStaff(Item it) =>
			it != null && !it.IsAir && it.shoot > 0 && it.buffType > 0 && !it.sentry
			&& ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr) && pr.minion;

		public static bool IsSentryStaff(Item it) => it != null && !it.IsAir && it.sentry && it.shoot > 0;

		public static bool IsSummonTool(Item it) => IsMinionStaff(it) || IsSentryStaff(it);

		// 召唤杖/哨兵杖的分(和 Best 挑杖同一套:召唤表名次优先,没排的按伤害×出手频率)。InvTidy 判淘汰的杖用
		public static float StaffValue(Item it) => it == null || it.IsAir ? 0f : WeaponPriority.StaffScore(it, it.damage * RateFactor(it.type));

		static float SlotsOf(Item it) =>
			ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr) && pr.minionSlots > 0f ? pr.minionSlots : 1f;

		// 背包 0~49 里这类东西最好、现在能用(蓝够)的那格。
		// 【复活后召回的是小鬼不是刃杖】(11-19 联机第五天 克 bug 15):以前只比面板伤害,小鬼法杖 21 > 刃杖 8,
		// 可刃杖的飞刀一秒砍好几下(原版 Smolstar,局部无敌帧),实际输出高得多;主播只好让克把小鬼法杖存掉。
		// 现在比"面板伤害 × 出手频率系数"。不按快捷栏优先:直播时刃杖正是被买东西挤进了背包 35 格(克 bug 16),
		// 11-18 存档实测也是小鬼法杖在快捷栏、刃杖在 36 格
		static int Best(Player p, System.Func<Item, bool> kind)
		{
			int best = -1;
			float score = -1f;
			for (int i = 0; i < 50; i++)
			{
				var it = p.inventory[i];
				if (!kind(it) || !Combat.UsableAny(p, i)) continue;
				if (Port145Weapons.SingleAlreadyOut(p, it)) continue;   // 11-22:火绒狐/捣蛋猫同时只能一只,在场了再按不加格子
				float s = WeaponPriority.StaffScore(it, it.damage * RateFactor(it.type));   // 召唤表里排前的先召(11-19)
				if (s > score) { score = s; best = i; }
			}
			return best;
		}

		// 面板伤害低、出手快的召唤物(原版 AI 一秒打好几下)按这个倍数算
		static float RateFactor(int type) => type switch
		{
			ItemID.Smolstar => 4f,       // 刃杖:飞刀连砍
			ItemID.FlinxStaff => 2f,     // 小雪怪法杖:扑咬很快
			ItemID.VampireFrogStaff => 1.5f,
			_ => 1f,
		};

		// ───── 召唤物 ─────
		static bool _filling;
		static int _minionFails, _settle;
		static float _slotsBefore;
		static uint _minionCoolUntil;
		static bool _minionSwung;

		// 这一帧要不要用召唤杖。返回背包格(可能在 10~49,Combat 负责搬到热键栏)和瞄准点
		public static int PickMinion(Player p, out Vector2 aim)
		{
			aim = p.Center + new Vector2(p.direction * 32f, -48f);
			if (!Minions) { _filling = false; return -1; }
			if (!_filling)
			{
				if (Main.GameUpdateCount < _minionCoolUntil) return -1;
				bool empty = p.slotsMinions <= 0f && p.numMinions <= 0;
				// 【有空格也补】(11-23 大师第一天 bug 2:鱼有阿比盖尔占 1 格、穿了小雪怪外套上限 2,小雪怪法杖在包里躺了一个多小时没召,
				// 观众刷了十几遍;以前只在一只都没有时才召)。有召唤物时每秒看一次:空出来的格数放得下一根能用的杖就开始补
				if (!empty)
				{
					if (Main.GameUpdateCount < _nextTopUpCheck) return -1;
					_nextTopUpCheck = Main.GameUpdateCount + TopUpCheckTicks;
					if (BestFitting(p) < 0) return -1;
				}
				else if (Best(p, IsMinionStaff) < 0) return -1;
				_filling = true; _minionFails = 0; _settle = 0; _minionSwung = false; _topUp = !empty;
				Note(empty ? $"没有召唤物,开始召到上限 {p.maxMinions}" : $"召唤物有空格 {p.slotsMinions:0.#}/{p.maxMinions},补满");
			}
			// 挥完一下:等格数更新再看涨没涨
			if (_minionSwung)
			{
				if (p.itemAnimation > 0 || ++_settle < SettleTicks) return p.itemAnimation > 0 && IsMinionStaff(p.HeldItem) ? p.selectedItem : -1;
				_minionSwung = false; _settle = 0;
				if (p.slotsMinions <= _slotsBefore + 0.01f && ++_minionFails >= MaxFails)
				{
					// 补空格时失败(比如某根杖召出来不占格)停 5 分钟,别每分钟白挥 3 下
					_filling = false; _minionCoolUntil = (uint)(Main.GameUpdateCount + (_topUp ? TopUpFailCooldown : MinionCooldown));
					Note($"召了 {MaxFails} 下召唤物格数没涨({p.slotsMinions:0.#}/{p.maxMinions}),停 {(_topUp ? 300 : 60)} 秒");
					return -1;
				}
			}
			// 放得下的里面最好的(最好的那根占 2 格、只剩 1 格时用占 1 格的补)
			int slot = BestFitting(p);
			if (slot < 0)
			{
				_filling = false;
				if (Best(p, IsMinionStaff) < 0) Note("召唤杖用不了(没蓝/没了),先停");
				else Note($"召唤物满了 {p.slotsMinions:0.#}/{p.maxMinions}");
				return -1;
			}
			return slot;
		}

		static bool _topUp;
		static uint _nextTopUpCheck;
		const int TopUpCheckTicks = 60, TopUpFailCooldown = 300 * 60;

		static int BestFitting(Player p) => Best(p, it => IsMinionStaff(it) && p.slotsMinions + SlotsOf(it) <= p.maxMinions + 0.01f);

		// Combat 按下去的那一帧调
		public static void MinionFired(Player p)
		{
			_slotsBefore = p.slotsMinions;
			_minionSwung = true; _settle = 0;
		}

		public static bool Filling => _filling;

		// ───── 哨兵 ─────
		static int _sentryFails, _sentryWait, _sentryBefore = -1;
		static uint _sentryCoolUntil;
		public static Vector2 SentryAim;

		static int OwnSentries(Player p, out int nearMe)
		{
			int n = 0; nearMe = 0;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr == null || !pr.active || pr.owner != p.whoAmI || !pr.sentry || !pr.WipableTurret) continue;
				n++;
				if (Vector2.Distance(pr.Center, p.Center) <= SentryStaleCells * 16f) nearMe++;
			}
			return n;
		}

		// 有怪的时候要不要先放个哨兵
		public static int PickSentry(Player p, NPC target)
		{
			if (!Sentries || target == null) return -1;
			int n = OwnSentries(p, out int near);
			// 上一个放下去以后等它出来
			if (_sentryBefore >= 0)
			{
				if (n > _sentryBefore) { _sentryBefore = -1; _sentryFails = 0; Note($"放好哨兵,场上 {n}/{p.maxTurrets}"); }
				else if (++_sentryWait > SentryWaitTicks)
				{
					_sentryBefore = -1;
					if (++_sentryFails >= MaxFails) { _sentryCoolUntil = Main.GameUpdateCount + SentryCooldown; _sentryFails = 0; Note($"哨兵放了 {MaxFails} 次没出来,停 30 秒"); }
				}
				else return -1;
			}
			if (Main.GameUpdateCount < _sentryCoolUntil) return -1;
			if (Vector2.Distance(p.Center, target.Center) > SentryRangeCells * 16f) return -1;
			// 满了:身边还有哨兵就不放;都在 40 格外(人走远了)就放新的,原版会把最老的那个收掉
			if (n >= p.maxTurrets && near > 0) return -1;
			// 撒旦军队在打时不放撒旦军队的哨兵(弩车/光环/爆炸烈焰塔/爆炸陷阱):11-20 联机第六天两人各被这里抢手 12、18 次("用 弩车手杖 先放哨兵")。
			// 事件里它们每放一个扣 10 个以太魔力,也不受 maxTurrets 限制(WipableTurret=false,上面 OwnSentries 数不到),
			// 这里会一直往身前乱放,把 Dd2Defense 按门口/水晶旁排好的魔力花掉、还占手。事件里由 Dd2Defense 放
			int slot = Best(p, it => IsSentryStaff(it) && !(Terraria.GameContent.Events.DD2Event.Ongoing && System.Array.IndexOf(Dd2Defense.SentryItems, it.type) >= 0));
			if (slot < 0) return -1;
			// 放在身前 3 格、朝怪那边;那里是实心的就放头顶
			int dir = target.Center.X >= p.Center.X ? 1 : -1;
			var spot = p.Center + new Vector2(dir * 48f, -16f);
			Point c = spot.ToTileCoordinates();
			if (WorldGen.InWorld(c.X, c.Y) && WorldGen.SolidTile(c.X, c.Y)) spot = p.Center + new Vector2(0f, -40f);
			SentryAim = spot;
			return slot;
		}

		public static void SentryFired(Player p)
		{
			_sentryBefore = OwnSentries(p, out _);
			_sentryWait = 0;
		}

		static void Note(string s)
		{
			if (s == Last) return;
			Last = s;
			DiagLog.Write("[summon] " + s);
		}

		public static string StatusJson(Player p)
		{
			int n = p != null ? OwnSentries(p, out _) : 0;
			return "{\"minions\":" + (Minions ? "true" : "false") + ",\"sentries\":" + (Sentries ? "true" : "false")
				+ ",\"minion_slots\":[" + (p?.slotsMinions ?? 0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "," + (p?.maxMinions ?? 0) + "]"
				+ ",\"sentry_count\":[" + n + "," + (p?.maxTurrets ?? 0) + "],\"filling\":" + (_filling ? "true" : "false")
				+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}";
		}
	}
}
