using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// ── 【蜂王的两条规则】(12-01 晚,主播:"如果是人类玩家的话,蜂王在两侧和角色水平位置时候(冲撞姿态),人类就会上坐骑,然后有节奏的跳高";
	// "目前打的时候主要问题是蜂王会狂暴")。规则只给规划器偏好(权重 BeeRuleWeight),躲不开的硬安全还是规划器管
	//   1. 别出丛林(bee_jungle):原版蜂王在人不在丛林时强化(aiStyle 43 的 n725 +1,冲刺 +7、对齐 +3、加速 +0.5)。
	//      蜂王战里一直记"最后一次还在丛林里"的横坐标;人出了丛林就往那边回(钩爪),比别的蜂王规则都先
	//   2. 冲撞姿态骑鞍跳(bee_hop):蜂王在冲刺招(ai0=0)的对齐段(ai1 偶数)、在人左右 BeeHopMinDx 格外、高度差 BeeHopMaxDy 格内
	//      = 马上要横着冲过来(开冲时方向锁定朝人当时的中心,见 DodgePlanner.Bee.cs)。身上有史莱姆鞍(黏鞍/明胶鞍)就骑上往上大跳,
	//      落地后只要还是这个姿态就再跳,冲过来时人已经在冲刺线上面
	// /combat_tune {"bee_jungle":false,"bee_hop":false} 关
	public static partial class Dodge
	{
		public static bool BeeJungleBack = true, BeeHop = true;
		public static float BeeRuleWeight = 3f;
		const float BeeHopMinDx = 6f, BeeHopMaxDy = 10f, BeeBackSlack = 2f;
		static float _beeJungleX = -1f;

		static DodgeAction? QueenBeeRule(Player p, out string why)
		{
			why = "";
			int b = NPC.FindFirstNPC(NPCID.QueenBee);
			if (b < 0) { _beeJungleX = -1f; return null; }
			NPC n = Main.npc[b];
			if (p.ZoneJungle) _beeJungleX = p.Center.X;
			else if (BeeJungleBack && _beeJungleX >= 0f && System.MathF.Abs(p.Center.X - _beeJungleX) > BeeBackSlack * 16f)
			{
				int dir = _beeJungleX > p.Center.X ? 1 : -1;
				why = $"蜂王:人出了丛林它会狂暴,往{(dir > 0 ? "右" : "左")}回丛林 {System.MathF.Abs(p.Center.X - _beeJungleX) / 16f:0}格";
				return RuleAction(dir > 0 ? Dir.Right : Dir.Left, Size.Medium, Size.None);
			}
			if (!BeeHop || n.ai[0] != 0f || ((int)n.ai[1] & 1) != 0) return null;
			float dx = n.Center.X - p.Center.X, dy = n.Center.Y - p.Center.Y;
			if (System.MathF.Abs(dx) < BeeHopMinDx * 16f || System.MathF.Abs(dy) > BeeHopMaxDy * 16f) return null;
			if (JevariaCombat.GameMovement.UpMountType(p) < 0) return null;
			why = $"蜂王在{(dx > 0 ? "右" : "左")}边 {System.MathF.Abs(dx) / 16f:0}格对齐要冲,骑鞍往上跳";
			return RuleAction(Dir.Up, Size.None, Size.Large);
		}
	}
}
