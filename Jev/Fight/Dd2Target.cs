using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【守水晶选目标】只在撒旦军队在打、水晶活着时由 Combat.Worst 调(见 docs/DD2_PLAN.md 3.2)。
	// 原版怪只在"离它 12.5 格内的玩家"和水晶里挑近的:人站在水晶上方,大多数怪奔的是水晶,
	// 所以按【离水晶】排,不按离人排。顺序:
	//   1 离人 6 格内看得见的先打(和 Combat 小怪规则一样,保人)
	//   2 分 = -离水晶格数 + 正冲着水晶 10 + 门槛怪(食人魔/黑暗法师/Betsy)30 + 当前目标 1.5
	//   3 危急(水晶血 <40%,或有怪离水晶 4 格内):只在离水晶 12 格内的挑,一只都没有才退回 2
	// 射程按直线 60 格(Combat 平时按横+竖 45):人在水晶上方 20 格时,横+竖只剩 25 格能打,怪走到水晶脚下才进射程。
	// 11-09 第一场:站 40 多格外只够得着巨兽鲨,每秒杀 1 只、两个门每秒出 1.3 只,第 2 波水晶碎了
	public static class Dd2Target
	{
		public const float RangeCells = 60f;
		// 上一次挑中的(Combat.Tick 用它判断这个目标是不是按守水晶的射程挑的)
		public static int LastPicked = -1;
		const float CloseGuardCells = 6f;
		const float HiddenMeleeCells = 5f;
		const float CrystalTargetBonus = 10f;
		const float GateBonus = 30f;
		const float StickCells = 1.5f;
		const float CrisisLifeFrac = 0.4f;
		const float CrisisNearCells = 4f;
		const float CrisisPickCells = 12f;

		static int _target = -1;
		static bool _crisis;
		// 堵门打(Dd2Defense.GateGuard):按离人近的打,不按离水晶近的打(不然站在门口会去点 50 格外水晶那边的怪)
		public static bool Gate;

		// p 身边 r(px)内撒旦军队的怪有几只(WeaponRotation 判"扎堆了用穿透的")
		public static int FoesNear(Vector2 at, float rPx)
		{
			int k = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Dd2.IsFoe(Main.npc[i]) && Vector2.Distance(Main.npc[i].Center, at) <= rPx) k++;
			return k;
		}
		public static string LastWhy = "";
		public static bool InCrisis => _crisis;

		// 水晶危急:血低于 40%,或有撒旦军队的怪贴着水晶(4 格内)
		static bool Crisis(NPC c)
		{
			if (c.lifeMax > 0 && c.life < c.lifeMax * CrisisLifeFrac) return true;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (Dd2.IsFoe(n) && Vector2.Distance(n.Center, c.Center) <= CrisisNearCells * 16f) return true;
			}
			return false;
		}

		// 【守塔优先级 11-20】(主播#3"守塔优先级"、#4"以及飞行怪")。第六天两场 T2 的日志:水晶掉的血几乎都是天国飞龙打的 ——
		// 两人都在门口堵,堵门按"离人近"挑,地上的哥布林永远比头顶飞过去的飞龙近,飞龙越过人直扑水晶,
		// 等"回防水晶:右边 天国飞龙 99%"时人还要 5 秒才跑得回去,一只飞龙绕着水晶撞 4~6 下、每下 130~150。
		// 原版(DD2 各怪 AI):哥布林/标枪/投弹手/德拉克龙/食人魔走地面,200px 内有人就打人,所以人堵门挡得住;
		// 飞龙、以太闪电虫、Betsy 飞,不管地形直奔水晶(人挡不住);小妖魔滑翔怪从高处滑下来、小妖魔走到跟前自爆(水晶旁炸最疼)。
		// 加分(都在原来的"离人近/离水晶近"上加):
		//   飞的 +FlyerBonus;已经越过人(和人同一边、离水晶比人近)+LeakBonus —— 地上的越过人也加(人没挡住它);
		//   小妖魔(走的/滑翔的)离水晶 KoboldNearCells 格内 +KoboldBonus;
		//   两人分工时对面那边、离水晶还远的(不在 CrisisPickCells 内)-MateSidePenalty(归队友,射程够也先打自己这边的)
		const float FlyerBonus = 20f, LeakBonus = 15f, KoboldBonus = 10f, KoboldNearCells = 15f, MateSidePenalty = 10f;
		static int _taggedLogged = -1;

		public static bool IsFlyer(NPC n) => n != null && n.type is Terraria.ID.NPCID.DD2WyvernT1 or Terraria.ID.NPCID.DD2WyvernT2 or Terraria.ID.NPCID.DD2WyvernT3
			or Terraria.ID.NPCID.DD2KoboldFlyerT2 or Terraria.ID.NPCID.DD2KoboldFlyerT3 or Terraria.ID.NPCID.DD2LightningBugT3 or Terraria.ID.NPCID.DD2Betsy;
		static bool IsKobold(int t) => t is Terraria.ID.NPCID.DD2KoboldWalkerT2 or Terraria.ID.NPCID.DD2KoboldWalkerT3
			or Terraria.ID.NPCID.DD2KoboldFlyerT2 or Terraria.ID.NPCID.DD2KoboldFlyerT3;

		// 越过人了:和人在水晶同一边,离水晶(横向)比人近 2 格以上
		static bool Passed(Player p, NPC n, NPC c)
		{
			float dn = n.Center.X - c.Center.X, dp = p.Center.X - c.Center.X;
			return System.Math.Sign(dn) == System.Math.Sign(dp) && System.Math.Abs(dn) < System.Math.Abs(dp) - 32f;
		}

		static bool MateSide(NPC n, NPC c)
		{
			int pair = Dd2Defense.PairNow;
			return pair != 0 && System.Math.Sign(n.Center.X - c.Center.X) != pair;
		}

		static float Threat(Player p, NPC n, NPC c, float gapC)
		{
			float s = 0f;
			if (IsFlyer(n)) s += FlyerBonus;
			if (Gate && Passed(p, n, c)) s += LeakBonus;
			if (IsKobold(n.type) && gapC <= KoboldNearCells) s += KoboldBonus;
			if (Gate && MateSide(n, c) && gapC > CrisisPickCells) s -= MateSidePenalty;
			return s;
		}

		static string ThreatTag(Player p, NPC n, NPC c)
		{
			float gapC = Vector2.Distance(c.Center, n.Center) / 16f;
			var tags = new System.Collections.Generic.List<string>();
			if (IsFlyer(n)) tags.Add("飞的");
			if (Gate && Passed(p, n, c)) tags.Add("越过人了");
			if (IsKobold(n.type) && gapC <= KoboldNearCells) tags.Add("小妖魔快到水晶会炸");
			return string.Join("、", tags);
		}

		public static int Pick(Player p, out int cx, out int cy, out int dist)
		{
			cx = cy = dist = 0;
			var c = Dd2.CrystalNpc;
			if (c == null || p == null || !p.active || p.dead) return -1;
			bool crisis = Crisis(c);
			if (crisis != _crisis)
			{
				_crisis = crisis;
				DiagLog.Write($"[dd2] 选目标:{(crisis ? "水晶危急,只打水晶 12 格内的" : "水晶不危急了,按离水晶远近打")} 水晶血{c.life}/{c.lifeMax}");
			}
			bool melee = WeaponRotation.HasMelee(p);
			int near = -1, best = -1, any = -1;
			float nearGap = float.MaxValue, bestScore = float.MinValue, anyScore = float.MinValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!Dd2.IsFoe(n) || n.dontTakeDamage) continue;
				float gapP = Vector2.Distance(p.Center, n.Center) / 16f;
				if (gapP > RangeCells || !Combat.InView(p, n)) continue;   // 画面上限(11-13)
				bool seen = Combat.CanSeeTarget(p, n);
				if (!seen && !(melee && gapP <= HiddenMeleeCells)) continue;
				if (gapP <= CloseGuardCells && gapP < nearGap) { nearGap = gapP; near = i; }
				float gapC = Vector2.Distance(c.Center, n.Center) / 16f;
				float score = (Gate ? -gapP : -gapC + (Dd2.TargetsCrystal(n) ? CrystalTargetBonus : 0f)) + (Dd2.GateFoe(n.type) ? GateBonus : 0f)
					+ (i == _target ? StickCells : 0f) + Threat(p, n, c, gapC);
				if (score > anyScore) { anyScore = score; any = i; }
				if (crisis && gapC > CrisisPickCells) continue;
				if (score > bestScore) { bestScore = score; best = i; }
			}
			int pick = near >= 0 ? near : best >= 0 ? best : any;
			LastPicked = pick;
			if (pick < 0) { _target = -1; return -1; }
			LastWhy = pick == near ? "贴身先打" : pick == best ? (crisis ? "水晶危急,离水晶近" : Gate ? "堵门,离人近" : "离水晶近") : "危急但水晶旁没怪";
			if (pick != near && ThreatTag(p, Main.npc[pick], c) is string tag && tag.Length > 0)
			{
				LastWhy += "(" + tag + ")";
				// 换了目标、而且是因为飞的/越过人/小妖魔才挑它:记一行(同一只不重复记)
				if (pick != _taggedLogged) { _taggedLogged = pick; DiagLog.Write($"[dd2] 选目标 {Main.npc[pick].TypeName}:{LastWhy} 离人{Vector2.Distance(p.Center, Main.npc[pick].Center) / 16f:0}格 离水晶{Vector2.Distance(c.Center, Main.npc[pick].Center) / 16f:0}格"); }
			}
			_target = pick;
			var t = Main.npc[pick];
			cx = (int)(t.Center.X / 16f); cy = (int)(t.Center.Y / 16f);
			dist = (int)(Vector2.Distance(p.Center, t.Center) / 16f);
			return pick;
		}
	}
}
