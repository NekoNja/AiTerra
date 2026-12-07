using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【天顶/FTW 额外的威胁】(11-30,docs/ZENITH_ADAPT_20261129.md 第 4 期)。走位和反弹拦截共用的几条判定
	public static class ZenithThreats
	{
		// 罐子(WorldGen.SpawnThingsFromPot,FTW 1/6)、摇树(WorldGen.ShakeTree,FTW 1/17,砍树没砍断那一下)掉出来的炸弹:
		// 弹幕 28,友方、不 hostile,原版 BombsHurtPlayers 照样炸人(128×128,100 伤害,引信 timeLeft 到 1 才炸)。
		// 自己寻路开路用的是粘性炸弹(235),不算这里
		public static bool LooseBomb(Projectile pr) =>
			Main.getGoodWorld && pr.active && pr.type == ProjectileID.Bomb && !pr.hostile;

		// 走位要躲的弹幕:原版敌对且有伤害,或者 FTW 的散落炸弹
		public static bool Threat(Projectile pr) =>
			pr != null && pr.active && (pr.hostile && pr.damage > 0 || LooseBomb(pr));

		// 月总的月亮巨石(弹幕 1021,只有天顶 = FTW 且颠倒世界才喷,NPC.cs:38692):每次死光打完从头中心喷 30 颗,
		// extraUpdates 1、每次更新重力 0.06、最大落速 16,落地弹(这里不推弹跳)
		public const int MoonBoulder = 1021;
		public const float MoonBoulderGravity = 0.06f, MoonBoulderMaxFall = 16f;

		// 世纪之花触手(264):FTW 下每帧 1/10 概率反弹(NPC.cs:32977,每帧重抽)。子弹飞过去要好几帧,当成一直反弹
		public static bool AlwaysReflects(NPC n) =>
			Main.getGoodWorld && n.type == NPCID.PlanterasTentacle;
	}
}
