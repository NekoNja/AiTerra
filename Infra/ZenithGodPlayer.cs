using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 测试用无敌(/zenith_probe {"god":true}):本地玩家不吃伤害(岩浆也挡,但寻路照常怕岩浆)。默认关,不存档,只给实测跳过送死用
	public sealed class ZenithGodPlayer : ModPlayer
	{
		public static bool On;
		public override void PostUpdateEquips()
		{
			if (!On || Player.whoAmI != Main.myPlayer) return;
			// 不开 lavaImmune:寻路按它算"能游岩浆",会直接走进岩浆海(11-30 实测)。岩浆伤害走 Hurt,FreeDodge 一样挡掉
			// 不开 fireWalk:寻路按它算"烫块免疫",开了测不出烫块的绕路
			Player.buffImmune[Terraria.ID.BuffID.OnFire] = Player.buffImmune[Terraria.ID.BuffID.Burning] = true;
		}
		public override bool FreeDodge(Player.HurtInfo info) => On && Player.whoAmI == Main.myPlayer;
	}
}
