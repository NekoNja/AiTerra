using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【测试用免死钩子】(11-12 主播:"给被击次数和类型上钩子,然后进化")。白天女皇一下 9999 就死,一场只换来一个数据点;
	// 开着时(/combat_tune {"emp_god":true},默认关、不存档)光之女皇在场挨的每一下最多扣 1 血,人不死、照常有无敌帧和击退,
	// 一场能打完白天全部招式;EmpressHits 照样按来源×招式记数,"每分钟受击"就是白天该躲没躲掉的次数
	public class EmpressTestGod : ModPlayer
	{
		public static bool On = false;
		// 11-18 精修战斗测试用:/combat_tune {"test_god":true} 任何 boss 在场时挨打都最多扣 1 血(默认关、不存档)。
		// 双人打双子量"两人秒伤/无输出时间",一死就没法比修改前后
		public static bool AnyBoss = false;

		public override void ModifyHurt(ref Player.HurtModifiers modifiers)
		{
			if (Player.whoAmI != Main.myPlayer) return;
			bool boss = false;
			if (AnyBoss) foreach (var n in Main.npc) if (n.active && n.boss) { boss = true; break; }
			if (!boss && (!On || !NPC.AnyNPCs(NPCID.HallowBoss) && !EmpressHits.Lingering)) return;
			// 11-23 长期判断重构:先记下"本来要掉多少血"再改成 1,对比统计用它(PlanStats 的 hp_lost)
			modifiers.ModifyHurtInfo += (ref Player.HurtInfo info) => { WouldBe = info.Damage; WouldBeTick = Main.GameUpdateCount; info.Damage = 1; };
		}

		// 【1 血也给满无敌帧】(12-01 战斗录像核对:test_god 下挨打后无敌只剩 20 帧,原版对 1 点伤害只给一半;
		// 正常伤害是 40 帧。被小怪围住时 test_god 挨打次数被放大近一倍,和正常模式对不上)。
		// 这一下本来不止 1 血,就按正常伤害补回无敌时间(十字项链 longInvince 翻倍;有专用冷却槽的伤害补那个槽)
		public override void PostHurt(Player.HurtInfo info)
		{
			if (Player.whoAmI != Main.myPlayer || WouldBeTick != Main.GameUpdateCount || WouldBe <= 1) return;
			int want = Player.longInvince ? 80 : 40;
			if (info.CooldownCounter < 0) { if (Player.immune && Player.immuneTime < want) Player.immuneTime = want; }
			else if (info.CooldownCounter < Player.hurtCooldowns.Length && Player.hurtCooldowns[info.CooldownCounter] < want) Player.hurtCooldowns[info.CooldownCounter] = want;
		}

		public static int WouldBe;
		public static ulong WouldBeTick;
		// 这一下按 test_god 改成 1 之前的伤害(同一帧记的才算),没开 test_god 就是原伤害
		public static int RealDamage(int shown) => WouldBeTick == Main.GameUpdateCount && WouldBe > shown ? WouldBe : shown;
	}
}
