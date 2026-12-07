using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【小鲸鱼存钱罐一打开就关】(11-22 大师档直播 克 bug 8:/pet_bank deposit 每次「存钱罐开了」下一帧就「被关上了(离宠物太远/别的箱子)」,
	// 测试联机 MasterTest 复现:关上那一帧 chest=-1、背包开着、没挥东西没钩爪,piggyBankProjTracker 还指着小鲸鱼没清)。
	// 原因:Port145 的 g-interact-range 接管了 Player.HandleBeingInChestRange(1.4.5 的存钱罐保持打开距离),
	// 照 tML 的写法只认飞猪存钱罐和切斯特,别的弹幕一律关存钱罐,而且不再往下调原函数 ——
	// deepseek 模组自己挂在同一个函数上的 KeepPetBankInRange(小鲸鱼被抱着时保持打开)就轮不到了,人手右键小鲸鱼也一样打不开。
	// 主播定 Port145 不改,这里补:Port145 那个开关开着、存钱罐是本机玩家抱着的 deepseek 宠物开的、背包开着,
	// 就照 deepseek 那段做(存钱罐位置跟着宠物),不往里调。放下宠物/关背包/挥东西照旧由 deepseek 的 PostUpdate 管。
	// AiTerra 在 Port145、deepseek 之后加载(build.txt 的 sortAfter;改名前靠 TerraBlind 按字母排在后面),这个钩子最后挂上、最先跑
	public class Port145PetBankFix : ModSystem
	{
		public override void Load() => On_Player.HandleBeingInChestRange += Keep;
		public override void Unload() => On_Player.HandleBeingInChestRange -= Keep;

		static void Keep(On_Player.orig_HandleBeingInChestRange orig, Player self)
		{
			if (self.whoAmI == Main.myPlayer && self.chest == -2 && Main.playerInventory && Port145Compat.SwitchOn("g-interact-range"))
			{
				int idx = self.piggyBankProjTracker.ProjectileLocalIndex;
				if (idx >= 0 && idx < Main.maxProjectiles)
				{
					var pr = Main.projectile[idx];
					if (pr.active && pr.owner == self.whoAmI && PetBank.IsDeepSeekPet(pr))
					{
						var t = pr.Center.ToTileCoordinates();
						self.chestX = t.X;
						self.chestY = t.Y;
						return;
					}
				}
			}
			orig(self);
		}
	}
}
