using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【羽落开关】(11-25 主播:"羽落药水有三个档位的重力,我希望能有个开关……默认为正常重力";"计算量太大的话,有一个开关可以关闭羽落药水效果即可")。
	// 原版三档:按下 = 正常重力,不按 = 1/3,按上 = 1/10(PhysicsSimulator.FeatherFallOf 的注释)。
	// 关(默认):AI 控制时这一帧的 slowFall 在 PostUpdateRunSpeeds(UpdateBuffs 之后、重力之前)临时清掉 → 不管按不按上下都是正常重力、不穿平台;
	//   PostUpdate 再放回去:原版摔伤判定在下一帧 ResetEffects 之前,读的是上一帧留下的 slowFall,所以照样免摔。
	// 开:按羽落减缓走,战斗仿真(按上/按下三档)和寻路跳表都按 ÷3 算(FeatherSlowOf)。
	// 转人工(Manual.On)或不是 AI 在控制时不碰,玩家手动玩照原版。/nav_caps {"feather":true|false}
	// 【11-25 晚临时默认开】"关"那条(清 slowFall)还没进游戏测过,直播先用测过的"按羽落减缓建模";下播测完再改回默认关
	public class FeatherControl : ModPlayer
	{
		public static bool Slow = true;
		bool _cleared;

		static bool Ours(Player p) => p == Main.LocalPlayer && AgentNetwork.CanAutomate && !Manual.On;

		public override void PostUpdateRunSpeeds()
		{
			_cleared = false;
			if (Slow || !Player.slowFall || !Ours(Player)) return;
			Player.slowFall = false;
			_cleared = true;
		}

		public override void PostUpdate()
		{
			if (_cleared) Player.slowFall = true;
			_cleared = false;
		}
	}
}
