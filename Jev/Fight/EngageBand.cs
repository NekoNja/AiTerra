using System;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【按手上的武器定交战距离】(11-26 主播:"切鞭涉及到很大的一个战斗部分的重构,即:不是无脑躲避,而是根据拥有的武器来选择攻击范围。
	// 目前鱼用鞭子很大的一个问题就是不会贴怪物太近")。
	// 以前走位的距离带只看 BossBook(双子 25~50 格、世纪之花 35~45、克眼 20~30 格,都是给远程定的),"射程外往 boss 靠"按热键栏最远那把
	// (鱼的恶魔之镰、爬藤法杖)算;Dodge.OutOfReach 里还有一条"最远的武器都打不到 KeepMin+3 格就不硬冲"。鞭子射程 19~22 格,
	// 双子 KeepMin 25 → 鱼永远站在鞭子外面,直播日志 [3]迪朗达尔:TooFarFor 一晚上上千条。
	// 现在召唤师手上有鞭子时(残血、没鞭子时照旧):
	//   - 射程按"接下来要抽的那把鞭子"(切鞭时是标记要补的那把,短鞭就更贴),站在鞭梢够得着 − MarginCells 格(射程内偏外侧);
	//   - "太近"线降到 SafeFloorCells:BossBook 的 KeepMin × KeepFrac,冲刺型、接触伤害高、跑得快的再加几格,至少留 MinBandCells 宽的带;
	//   - 冲刺规则、躲弹幕、战斗区、"弹幕近了距离带让给躲"这些都在 Dodge.Rule 里排在距离带前面,不动。
	// 近战(挥砍够得着、刀长)本来就有贴身那套(Combat.MeleeReachPx / 规划器 MeleeReachPx),远程/法术照旧按本职业最远那把,
	// 召唤物/哨兵只负责安全(没有鞭子 = 不改)。/combat_tune {"engage":false} 回到旧的距离带
	public static class EngageBand
	{
		public static bool On = true;
		public static float MarginCells = 1.5f;     // 站在鞭梢够得着往里这么多格
		public static float KeepFrac = 0.4f;        // BossBook KeepMin 打几折当"太近"线
		public static int MinFloorCells = 4;        // 最近也要隔这么多格(碰撞箱边缘水平间距)
		public static int MinBandCells = 4;         // 距离带至少这么宽
		public static float RetreatHp = 0.35f;      // 血低于这个比例且喝不了药:退回原来的远距离带

		public static string Last = "";

		// 【挨打多了先退开】(11-26 联机测:Nek 拉着双子跑,鱼贴着激光眼抽,魔焰眼的火和冲撞 90 秒打了 9 下 937 血,大师档要死两次)。
		// 近 HurtWindow 帧挨了 BackoffHits 下、或者这段伤害到了血上限的 BackoffDmgFrac:BackoffTicks 帧里退回原来的远距离带,躲完再回来
		public static int BackoffHits = 2, HurtWindow = 300, BackoffTicks = 240;
		public static float BackoffDmgFrac = 0.25f, LowHp = 0.5f;
		static readonly System.Collections.Generic.Queue<(ulong Tick, int Dmg)> _hurt = new();
		static ulong _backoffUntil;
		public static int Backoffs;
		public static void OnHurt(int dmg)
		{
			var p = Main.LocalPlayer;
			ulong now = Main.GameUpdateCount;
			_hurt.Enqueue((now, dmg));
			int n = 0, sum = 0;
			foreach (var h in _hurt) if (now - h.Tick <= (ulong)HurtWindow) { n++; sum += h.Dmg; }
			while (_hurt.Count > 0 && now - _hurt.Peek().Tick > (ulong)HurtWindow) _hurt.Dequeue();
			if (p == null || !WeaponRotation.IsWhip(p.HeldItem)) return;
			if (n >= BackoffHits || p.statLifeMax2 > 0 && sum >= p.statLifeMax2 * BackoffDmgFrac)
			{
				if (now >= _backoffUntil) { Backoffs++; DiagLog.Write($"[engage] 近 {HurtWindow / 60} 秒挨了 {n} 下 {sum} 血,{BackoffTicks / 60} 秒内退回远距离带(第{Backoffs}次)"); global::AiTerra.JevariaCombat.PlanStats.Count("whip_backoff"); }
				_backoffUntil = now + (ulong)BackoffTicks;
			}
		}

		// 召唤师(或者没登记职业、本职业武器只有鞭子)现在该不该按鞭子站位;whip = 要抽的那把(热键栏格),reachPx = 它碰撞箱之间最远够得着多少
		public static bool WhipMode(Player p, NPC target, out int whip, out float reachPx, bool ignoreOn = false)
		{
			whip = -1; reachPx = 0f;
			if (!(On || ignoreOn) || p == null || p.dead) return false;
			string cls = WeaponPriority.Active(p) ? WeaponPriority.MyClass : "";
			if (cls != "" && cls != "summon") return false;
			if (p.statLifeMax2 > 0 && p.statLife < p.statLifeMax2 * RetreatHp && p.potionDelay > 0) { Last = "残血喝不了药,退回远距离"; return false; }
			if (p.statLifeMax2 > 0 && p.statLife < p.statLifeMax2 * LowHp) { Last = "血不到一半,退回远距离"; return false; }
			if (!ignoreOn && Main.GameUpdateCount < _backoffUntil) { Last = "刚挨了几下,先退开"; return false; }
			whip = WhipSwap.Want(p, target);
			if (whip < 0) whip = BestWhip(p, cls == "summon");
			if (whip < 0) return false;
			reachPx = WeaponRotation.WhipReachPx(p, p.inventory[whip]);
			return true;
		}

		// 热键栏里能用的鞭子里每帧伤害最高的(没登记召唤职业时:热键栏里能打的只有鞭子才算)
		static int BestWhip(Player p, bool summoner)
		{
			int best = -1; float bestDmg = 0f; bool other = false;
			for (int i = 0; i < 10; i++)
			{
				if (!Combat.Usable(p, i)) continue;
				var it = p.inventory[i];
				if (it.consumable || DebuffWeapon.Applies(it)) continue;
				if (!WeaponRotation.IsWhip(it)) { if (!Combat.SupplementOnly(it)) other = true; continue; }
				float d = p.GetWeaponDamage(it) / (float)Math.Max(1, it.useAnimation);
				if (d > bestDmg) { bestDmg = d; best = i; }
			}
			if (!summoner && other) return -1;
			return best;
		}

		// 【测试统计】每个 boss 战 tick 调一次(Dodge),记进 plan_stats 的 extra(开关关着也记,好做 A/B):
		//   whip_n 拿鞭子打的帧数、whip_in 离 boss 碰撞箱在那把鞭子射程以内的帧数、whip_gap_sum 间距之和(格)、
		//   whip_close 比安全线还近的帧数、whip_bin_<k> 按 4 格一档的直方图;
		//   guided_n 手上是导引法术的帧数、guided_live 导弹活着的帧数
		public static void Sample(Player p, NPC boss)
		{
			if (p == null || boss == null) return;
			var held = p.HeldItem;
			if (held != null && WeaponRotation.IsWhip(held))
			{
				float gap = WeaponRotation.Gap(p, boss);
				float reach = WeaponRotation.WhipReachPx(p, held);
				global::AiTerra.JevariaCombat.PlanStats.Count("whip_n");
				if (gap <= reach) global::AiTerra.JevariaCombat.PlanStats.Count("whip_in");
				global::AiTerra.JevariaCombat.PlanStats.Count("whip_gap_sum", gap / 16f);
				int floor = SafeFloorCells(p, boss, BossBook.Of(boss.type).KeepMin);
				if (gap / 16f < floor) global::AiTerra.JevariaCombat.PlanStats.Count("whip_close");
				global::AiTerra.JevariaCombat.PlanStats.Count("whip_bin_" + Math.Min(15, (int)(gap / 64f)));
			}
			if (held != null && GuidedShot.IsGuided(held))
			{
				global::AiTerra.JevariaCombat.PlanStats.Count("guided_n");
				if (GuidedShot.Live(p, held.shoot) != null) global::AiTerra.JevariaCombat.PlanStats.Count("guided_live");
if (GuidedShot.TraceFrames > 0) { GuidedShot.TraceFrames--; GuidedShot.TraceLine(p, held, boss); }
			}
		}

		// 双子"先打魔焰眼"那条锁要不要让开:拿鞭子、魔焰眼在鞭子射程(+4 格)外、激光眼在里面 → 先抽激光眼
		// 12-05:集火目标不一定是魔焰眼(见 Combat.TwinFocus),按传进来的那只算
		public static bool SkipTwinLock(Player p, int focusType = NPCID.Spazmatism)
		{
			if (!WhipMode(p, null, out _, out float reach)) return false;
			float focus = float.MaxValue, other = float.MaxValue, slack = 4f * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.type != NPCID.Spazmatism && n.type != NPCID.Retinazer) continue;
				if (n.type == focusType) focus = Math.Min(focus, WeaponRotation.Gap(p, n));
				else other = Math.Min(other, WeaponRotation.Gap(p, n));
			}
			return focus > reach + slack && other <= reach + slack;
		}

		// "太近"线(格,碰撞箱边缘水平间距)
		public static int SafeFloorCells(Player p, NPC boss, int keepMin)
		{
			var info = BossBook.Of(boss.type);
			float f = Math.Max(MinFloorCells, keepMin * KeepFrac);
			if (info.Charges) f += 2f;
			// 接触伤害高:原版 npc.damage 已经按难度放大过
			if (p.statLifeMax2 > 0)
			{
				float frac = boss.damage / (float)p.statLifeMax2;
				if (frac >= 0.4f) f += 4f; else if (frac >= 0.25f) f += 2f;
			}
			if (boss.velocity.Length() >= 8f) f += 2f;
			return (int)MathF.Ceiling(f);
		}

		// 给 Dodge.Rule 的距离带:bandMin/bandMax(格,边缘水平间距);只在 WhipMode 时改,返回改了没有
		public static bool Apply(Player p, NPC boss, int keepMin, ref int bandMin, ref int bandMax)
		{
			if (!WhipMode(p, boss, out int whip, out float reachPx)) return false;
			int max = Math.Max(MinFloorCells + MinBandCells, (int)MathF.Floor(reachPx / 16f - MarginCells));
			// 下限:Dodge 给的 keepMin 已经按仇恨折过(仇恨在我身上 = BossBook 原值,不在 = 一半);再不低于安全线,最多压到"射程 − 带宽"。
			// (11-26 单人双子:一律压到安全线时 boss 追着人贴得更近,挨打 7~13 → 11~16 次,秒伤不变 —— 仇恨在自己身上时 boss 自己会过来)
			int min = Math.Min(Math.Max(keepMin, SafeFloorCells(p, boss, keepMin)), max - MinBandCells);
			if (bandMax <= 0 || bandMax > max) bandMax = max;
			if (bandMin > min) bandMin = min;
			if (bandMin > bandMax - MinBandCells) bandMin = Math.Max(0, bandMax - MinBandCells);
			Last = $"{p.inventory[whip].Name} 射程{reachPx / 16f:0.0}格 → 带 {bandMin}~{bandMax}格";
			return true;
		}
	}
}
