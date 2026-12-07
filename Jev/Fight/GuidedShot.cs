using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【跟着鼠标走的法术】彩虹魔杖(弹幕 79)、魔法导弹(16)、烈焰火鞭(34):aiStyle 9。11-26 主播:"优化彩虹魔杖的战斗"。
	// 原版行为(1.4.4 起的 AI_009,11-26 在直播档副本里逐帧追踪核对过):按住时最新那发朝鼠标飞(最快 32px/帧,离鼠标 4 格内停在鼠标上);
	// 每次挥动画(彩虹 25 帧)结束、手还按着就自动再放一发,上一发转成"自己追最近的怪"(要视线、寿命压到 300 帧),所以场上常有 2~3 发。
	// 以前的问题:
	//   - 鼠标按"人 → 怪"的子弹提前量瞄(Combat.Lead),被操控的那发停在怪前面的空点上;
	//   - 每 ChannelRepickTicks(90 帧)松手一帧让轮换重挑,断一下重放;
	//   - 每帧伤害按"动画里每隔 useTime 一发、一下"算,穿透 3 次、自动追踪的都没算进去。
	// 现在:
	//   - 鼠标对准"怪下一刻在哪":按被操控那发离怪的距离 / 32 推提前量(最多 20 帧),贴上了只看下一帧;
	//   - 一直按住不松(新 AI 自己会重放);老 AI(飞刀)导弹没了 MissFrames 帧才松一帧重放;
	//   - 鼠标会被原版夹在人周围(Player.LimitPointToPlayerReachableArea),怪在外面就不算打得到;
	//   - 每帧伤害 = 穿透次数 × 伤害 × 八成 / 动画帧数(老 AI 按飞过去 + 本地无敌帧);
	//   - 选目标时离被操控那发近的小怪加分,不掉头飞一大圈(Combat.Pick 小怪那段)。
	// /combat_tune {"guided":false} 回到旧的;{"guided_release":N} 打中 N 下就松手(试过没用,默认 0)
	public static class GuidedShot
	{
		public static bool On = true;
		public const int MissFrames = 4;
		public static int ReleaseAfterHits = 0;   // /combat_tune {"guided_release":N}:0 = 一直按到导弹没了
		public const int MaxLeadFrames = 20;
		public static string Last = "";

		public static bool IsGuided(Item it) =>
			On && it != null && !it.IsAir && it.channel && it.shoot > ProjectileID.None
			&& ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr) && pr.aiStyle == 9;   // ProjAIStyleID.MagicMissile

		// 12-04 #40:按物品 id 判是不是"跟鼠标飞"的武器(魔法导弹 113、烈焰火鞭 218、彩虹魔杖 495 这类),不看 On 开关。
		// 给 /weapon_only 回包加警告用:锁了这类武器,自动战斗只能靠一发导弹追着鼠标打,快的小怪(黄蜂)常打不中
		public static bool IsGuidedType(int itemType) =>
			itemType > 0 && ContentSamples.ItemsByType.TryGetValue(itemType, out var it) && it.channel && it.shoot > ProjectileID.None
			&& ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr) && pr.aiStyle == 9;

		// 原版 AI_009_MagicMissiles(1.4.4)朝鼠标飞的速度
		// 1.4.4 起的 AI_009(11-26 逐帧追踪确认;老版只留给飞刀,见 AI_009_MagicMissiles_Old):操控时 ai[0]/ai[1] = 鼠标坐标、朝鼠标最快 32px/帧;松手(或者下一发接管)后 ai[0] = -1,
		// 自己追最近的怪(要视线),寿命压到 300 帧;按住时每次动画结束自动重放,上一发转成自动追踪。飞刀(491)还是老 AI
		public static bool NewAi(int projType) => projType != ProjectileID.FlyingKnife;
		public static float Speed(int projType) => NewAi(projType) ? 32f : projType switch { ProjectileID.MagicMissile => 15f, ProjectileID.FlyingKnife => 20f, _ => 12f };
		// 这发还在跟鼠标吗:新 AI ai[0] = 鼠标 x(>0)、放飞后 -1/-2;老 AI ai[0] <= 0 跟鼠标、放飞后 1
		static bool Guided(Projectile pr) => NewAi(pr.type) ? pr.ai[0] > 0f : pr.ai[0] <= 0f;

		// 自己还在被按住操控的那发(见 Guided)
		public static Projectile Live(Player p, int projType)
		{
			Projectile best = null;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!pr.active || pr.owner != p.whoAmI || pr.type != projType || !Guided(pr)) continue;
				if (best == null || pr.timeLeft > best.timeLeft) best = pr;
			}
			return best;
		}

		static Projectile _cached; static ulong _cachedTick; static int _cachedType = -1;
		static Projectile LiveCached(Player p, int projType)
		{
			if (_cachedTick != Main.GameUpdateCount || _cachedType != projType) { _cached = Live(p, projType); _cachedTick = Main.GameUpdateCount; _cachedType = projType; }
			return _cached;
		}

		// 鼠标该放哪:有活着的导弹按导弹 → 怪推提前量;没有返回 null(照旧按出膛提前量瞄)
		public static Vector2? Aim(Player p, Item it, NPC npc)
		{
			if (!IsGuided(it) || npc == null) return null;
			var m = LiveCached(p, it.shoot);
			if (m == null) return null;
			float sp = Speed(it.shoot);
			float d = Vector2.Distance(m.Center, npc.Center);
			// 追得上:按"导弹飞到怪那儿要几帧"推;已经贴在怪身上就只看下一帧
			float t = d <= sp * 2f ? 1f : Math.Min(MaxLeadFrames, d / Math.Max(1f, sp - npc.velocity.Length() * 0.5f));
			var aim = npc.Center + npc.velocity * t;
			// 钉在怪身上不动时导弹也停在里面一直吃本地无敌帧,不用晃
			return aim;
		}

		// 导弹够不够得着这只怪:原版把鼠标点夹在人周围那块(屏幕大小)里,怪的碰撞箱要碰得到夹过的点
		public static bool InControl(Player p, NPC npc)
		{
			var pt = npc.Center;
			try { p.LimitPointToPlayerReachableArea(ref pt); } catch { return true; }
			var box = npc.Hitbox; box.Inflate(16, 16);
			return box.Contains((int)pt.X, (int)pt.Y);
		}

		static int _miss;
		static ulong _lastTick;
		static int _released, _holds;

		static int _lastPen = -1;
		// Combat 开火段:挥到一半(itemAnimation>0)、手上是导引法术时问要不要接着按。true = 按住
		public static bool Hold(Player p, Item it)
		{
			ulong now = Main.GameUpdateCount;
			if (now - _lastTick > 2) _miss = 0;
			_lastTick = now;
			var m = LiveCached(p, it.shoot);
			// 测试统计:导弹怎么没的(剩几次穿透时消失:0 = 打满、>0 = 撞墙/飞丢/松手后)、按着时 itemAnimation 多少
			if (m != null) _lastPen = m.penetrate;
			else if (_lastPen >= 0) { global::AiTerra.JevariaCombat.PlanStats.Count("guided_die_pen" + _lastPen); _lastPen = -1; }
			global::AiTerra.JevariaCombat.PlanStats.Count("guided_anim_n");
			global::AiTerra.JevariaCombat.PlanStats.Count("guided_anim_sum", p.itemAnimation);
			if (!p.channel) { _miss = 0; return false; }
			// 12-04 #40:锁定的这把按了好几秒一下没打中,松手让轮换临时换别的(见 LockGaveUp)
			if (LockGaveUp(it)) return false;
			if (m != null)
			{
				_miss = 0;
				// 【打中 ReleaseAfterHits 下就松手】(11-26 试过,见 docs/COMBAT_WHIP_RAINBOW_1126.md):松开的导弹原版沿"朝鼠标"方向直飞,
				// 穿过目标再吃几下,同时这边马上重放一发。0 = 一直按到导弹没了
				int pen0 = ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var s0) ? s0.penetrate : 1;
				if (ReleaseAfterHits > 0 && pen0 > 0 && m.penetrate <= pen0 - ReleaseAfterHits) { _released++; return false; }
				_holds++; return true;
			}
			// 新 AI:按着就会在动画结束时自动重放,不用松手(松了反而断一下)
			if (NewAi(it.shoot)) { _miss = 0; return true; }
			// 老 AI:刚按下去那几帧弹幕还没出来
			if (++_miss < MissFrames) return true;
			_miss = 0; _released++;
			if (_released <= 5 || _released % 50 == 0) DiagLog.Write($"[guided] {it.Name} 导弹没了(打完/撞墙),松手重放(第{_released}次,按住{_holds}帧)");
			return false;
		}

		// 【锁了跟鼠标飞的武器打不出伤害就临时换】(12-04 #40:补毒刺时 /weapon_only 锁魔法导弹,自动战斗基本打不中,被黄蜂叮死)。
		// 只管 /weapon_only 锁的那把(WeaponRotation.OnlyItem):按着它 LockNoHitFrames 帧、它的弹幕一下都没打中任何怪,
		// 就松手、记 LockBackoffFrames 帧的"临时换",这段时间 WeaponRotation.Pick 按平常的轮换挑(锁定本身不动);
		// 到点再用锁的那把,又打不中就再换,等的时间翻倍(最多 4 倍);它打中一下就清零
		public const int LockNoHitFrames = 150, LockBackoffFrames = 300;
		static ulong _lockSince, _lockSeen, _backoffUntil;
		static int _backoffType, _backoffN;
		public static string LockWhy = "";
		static readonly System.Collections.Generic.Dictionary<int, ulong> _lastHit = new();

		// 自己的弹幕打中怪(GuidedHitPlayer 调,只记这类导弹)
		internal static void NoteHit(Projectile proj)
		{
			if (proj == null || proj.aiStyle != 9) return;
			_lastHit[proj.type] = Main.GameUpdateCount;
			if (_backoffN > 0 && WeaponRotation.OnlyItem > 0 && ContentSamples.ItemsByType.TryGetValue(WeaponRotation.OnlyItem, out var oi) && oi.shoot == proj.type) _backoffN = 0;
		}

		// 锁的这把现在是不是在"临时换"期间
		public static bool LockBackedOff => WeaponRotation.OnlyItem > 0 && _backoffType == WeaponRotation.OnlyItem && Main.GameUpdateCount < _backoffUntil;

		// Hold 每帧调:手上是锁定的导引武器、按着。true = 别按了(打不出伤害,让轮换换别的)
		static bool LockGaveUp(Item it)
		{
			if (it == null || it.type != WeaponRotation.OnlyItem) return false;
			if (LockBackedOff) return true;
			ulong now = Main.GameUpdateCount;
			if (now - _lockSeen > 30) _lockSince = now;   // 中间断过(换了武器/没在打),重新计
			_lockSeen = now;
			ulong last = Math.Max(_lockSince, _lastHit.TryGetValue(it.shoot, out ulong h) ? h : 0UL);
			if (now - last < LockNoHitFrames) return false;
			_backoffN = Math.Min(_backoffN + 1, 3);
			int back = LockBackoffFrames << (_backoffN - 1);
			_backoffType = it.type;
			_backoffUntil = now + (ulong)back;
			_lockSince = now;
			LockWhy = $"按了 {LockNoHitFrames / 60f:0.#} 秒一下没打中";
			DiagLog.Write($"[guided] 锁定的 {it.Name} {LockWhy},临时换别的武器 {back / 60f:0} 秒(锁定不变,到点再用它)");
			return true;
		}

		// 每帧伤害按距离打的折扣(12-04 #39):1 = 不吃亏,越远越小
		public static float FarFactor(Player p, Item it, float gapPx)
		{
			if (!IsGuided(it) || !NewAi(it.shoot)) return 1f;
			int anim0 = Math.Max(1, CombinedHooks.TotalAnimationTime(it.useAnimation, p, it));
			return (anim0 + 1) / Math.Max(anim0 + 1, FlyFrames(it.shoot, gapPx));
		}

		// 【离得远,一发要飞好久】(12-04 #39:第七把肉山克 134 秒全用烈焰火鞭,轮换估每帧 2.53 排第一,同格的恶魔之镰没用)。
		// 同一时间只有一发跟着鼠标,下一发在人手里放出来、要飞到怪那儿;动画先结束的话,上一发被放飞、沿原方向直飞过头再慢慢绕回来。
		// 所以出手频率按"飞过去的帧数 + 重放那几帧"和动画取大的。弹速打 FlySpeedFrac 折:出手时从低速加速、跟着鼠标拐弯,平均到不了 32。
		// 标定(12-03 克 jump_trace 的 [fire] 1s,烈焰火鞭打肉山/饿鬼,按中心距离分段的自己打中的秒伤):
		//   0~19 格 约 270/秒、40~49 格 184(0.68 倍)、50~59 格 153(0.57 倍);这个式子在 45 格给 0.65 倍、55 格 0.54 倍,18 格以内不打折
		public const float FlySpeedFrac = 0.75f;
		public const int RecastFrames = 4;
		public static float FlyFrames(int projType, float gapPx) => (gapPx + 24f) / (Speed(projType) * FlySpeedFrac) + RecastFrames;

		// 这一发的每帧伤害(WeaponRotation 用,已经除过帧数):penetrate 次 × 伤害 / (飞过去 + penetrate × 本地无敌帧),
		// 穿透无限的按每发打 6 下、寿命内封顶
		public static float RatePerFrame(Player p, Item it, float gapPx, float damage)
		{
			if (!ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr)) return 0f;
			int hits = pr.penetrate > 0 ? pr.penetrate : 6;
			int cd = pr.usesLocalNPCImmunity && pr.localNPCHitCooldown > 0 ? pr.localNPCHitCooldown : 10;
			int anim0 = Math.Max(1, CombinedHooks.TotalAnimationTime(it.useAnimation, p, it));
			// 一直按着每个动画一发,放飞的自己追;12-04 #39:离得远按飞过去的帧数算(见 FlyFrames)
			if (NewAi(it.shoot)) return damage * hits * 0.8f / Math.Max(anim0 + 1, FlyFrames(it.shoot, gapPx));
			float travel = (gapPx + 24f) / Speed(it.shoot);
			int anim = Math.Max(1, CombinedHooks.TotalAnimationTime(it.useAnimation, p, it));
			float cycle = Math.Max(anim, travel + hits * cd) + MissFrames + 2;
			return damage * hits / cycle;
		}

		// 逐帧追踪(测试用):/combat_tune {"guided_trace":300} 记 300 帧
		public static int TraceFrames;
		public static void TraceLine(Player p, Item it, NPC npc)
		{
			int n = 0; string s = "";
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!pr.active || pr.owner != p.whoAmI || pr.type != it.shoot) continue;
				n++; s += $" [#{i} ai0={pr.ai[0]:0} pen={pr.penetrate} 离怪{Vector2.Distance(pr.Center, npc.Center) / 16f:0.0}格 v={pr.velocity.Length():0.0} left={pr.timeLeft}]";
			}
			DiagLog.Write($"[guided_trace] t={Main.GameUpdateCount} anim={p.itemAnimation}/{p.itemAnimationMax} time={p.itemTime} ch={p.channel} use={p.controlUseItem} rel={p.releaseUseItem} mana={p.statMana} 怪{Vector2.Distance(p.Center, npc.Center) / 16f:0}格 n={n}{s}");
		}

		// 选目标(小怪)时离活着的导弹近的加几格分:导弹在 A 旁边就先打 A,不掉头
		public static float NearMissileBonus(Player p, NPC npc)
		{
			if (!On || p == null || npc == null) return 0f;
			var it = p.HeldItem;
			if (!IsGuided(it) || p.itemAnimation <= 0) return 0f;
			var m = LiveCached(p, it.shoot);
			if (m == null) return 0f;
			float d = Vector2.Distance(m.Center, npc.Center) / 16f;
			return d <= 6f ? 6f : d <= 15f ? 3f : 0f;
		}
	}

	// 12-04 #40:本机自己的导弹打中怪时记一笔(GuidedShot.LockGaveUp 看锁定的那把多久没打中)。只记本机玩家
	public class GuidedHitPlayer : ModPlayer
	{
		public override void OnHitNPCWithProj(Projectile proj, NPC target, NPC.HitInfo hit, int damageDone)
		{
			if (Player.whoAmI == Main.myPlayer) GuidedShot.NoteHit(proj);
		}
	}
}
