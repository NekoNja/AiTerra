using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【我方弹幕打中了什么】(11-12 主播问"子弹打空的问题解决了吗"):BossFire 每秒那行的"掉血"只量当前目标、换目标就清零,
	// 看不出到底打空了多少。这里数自己弹幕每次命中:打在 boss(含部件)上 / 打在别的怪上,伤害多少。BossFire 每秒取走清零
	public class HitStats : GlobalNPC
	{
		public static int BossHits, BossDamage, OtherHits, OtherDamage;

		public override void OnHitByProjectile(NPC npc, Projectile projectile, NPC.HitInfo hit, int damageDone)
		{
			if (projectile.owner != Main.myPlayer || Main.netMode == NetmodeID.Server) return;
			WhipSwap.OnMinionHit(projectile, damageDone);   // 11-26 切鞭按召唤物实测每秒命中算标记收益
			if (npc.boss || Combat.BossPart(npc.type)) { BossHits++; BossDamage += damageDone; }
			else { OtherHits++; OtherDamage += damageDone; }
		}

		// boss 被打死(不是离场)时记一行,好和"离场"分开(11-12 白天女皇:战斗小结只写"击败或离场")
		public override void OnKill(NPC npc)
		{
			if (!npc.boss || Main.netMode == NetmodeID.Server) return;
			if (npc.type == NPCID.HallowBoss) EmpressHits.OnKill();
			DiagLog.Write($"[kill] {npc.TypeName}({npc.type}) 被打死 ai3={npc.ai[3]:0} 白天={Main.dayTime} 人血{Main.LocalPlayer?.statLife}");
		}

		public static string TakeLine()
		{
			string s = $"命中boss{BossHits}次{BossDamage}血 别的{OtherHits}次{OtherDamage}血";
			BossHits = BossDamage = OtherHits = OtherDamage = 0;
			return s;
		}

		// 月总所有部件(头、手、核心、真克眼)现有血量之和;没有月总 = -1
		public static int MoonLordHp()
		{
			int sum = 0; bool any = false;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.type is not (NPCID.MoonLordHead or NPCID.MoonLordHand or NPCID.MoonLordCore)) continue;
				sum += n.life; any = true;
			}
			return any ? sum : -1;
		}
	}
}
