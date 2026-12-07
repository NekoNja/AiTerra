using Terraria;

namespace AiTerra
{
	// /fight:自动战斗关着时的"就近打一下"。每帧挑视线里最近的敌人,对准它按住攻击。
	// 常开:没目标不倒计时(以前 6 秒没敌人就自己关,挖矿时怪来了没人打,人被打死),
	// 要关只能 POST /fight {"active":false}。Start/Stop 从 HTTP 线程调,所以开关字段是 volatile
	public static class FightCoordinator
	{
		private const int Lease = 360;           // 帧;Tick 每帧续满,只有 Stop 能让它归零
		private static volatile bool _on;
		private static volatile int _lease;
		private static float _rangeTiles = 20f;

		public static bool IsActive => _on && _lease > 0;

		public static void Start(float maxDistTiles)
		{
			_rangeTiles = maxDistTiles;
			_lease = Lease;
			_on = true;
		}

		public static void Stop()
		{
			_on = false;
			_lease = 0;
		}

		public static void Tick(Player p)
		{
			if (!IsActive) { _on = false; return; }
			if (Yields()) return;
			_lease = Lease;
			var foe = Pick(p);
			if (foe == null) return;
			int slot = Combat.WeaponSlot(p, false);
			if (slot < 0) return;
			Cursor.AimPx(foe.position.X + foe.width / 2f, foe.position.Y + foe.height / 2f);
			p.selectedItem = slot;
			p.controlUseItem = true;
		}

		// 别人管着手的时候不碰 selectedItem 和攻击键。
		// Combat 在跑:它排在前面,这里一写就把它选的武器盖掉(1101_031045:热键 0 墓碑、1 铜镐,全程拿镐打怪)。
		// 回城/召唤/环境改造/换世界/agent 占手/物品使用/存钱罐(11-19 克 bug 18)/暗处守卫:关了战斗魔镜照样被换下来(1103)就是这里
		private static bool Yields()
		{
			if (Combat.Enabled && AgentPermissions.Attack && !Manual.On) return true;
			return Recall.HoldsHand || SummonJob.HoldsHand || Clentaminate.HoldsHand || WorldSwitch.HoldsHand
				|| AgentHold.HoldsHand || ItemUseCoordinator.HoldsHand || PetBank.HoldsHand || DarkGuard.HoldsHand;
		}

		// 范围内(按中心距离)、看得见的最近一只。城镇 NPC、友方、地牢机关、5 血以下又不伤人的(蝴蝶这类)跳过
		private static NPC Pick(Player p)
		{
			var me = p.position + new Microsoft.Xna.Framework.Vector2(p.width / 2f, p.height / 2f);
			float limit = _rangeTiles * 16f;
			NPC pick = null;
			float pickD2 = float.MaxValue;
			// 只看 0..maxNPCs-1,第 200 格是原版的临时位
			for (int k = 0; k < Main.maxNPCs; k++)
			{
				var n = Main.npc[k];
				if (n is not { active: true } || n.townNPC || n.friendly) continue;
				if (Combat.IsDungeonTrap(n.type) || (n.damage == 0 && n.lifeMax <= 5)) continue;
				float ox = n.position.X + n.width / 2f - me.X, oy = n.position.Y + n.height / 2f - me.Y;
				float d2 = ox * ox + oy * oy;
				if (d2 >= pickD2 || System.MathF.Sqrt(d2) > limit || !Combat.CanSeeTarget(p, n)) continue;
				pickD2 = d2;
				pick = n;
			}
			return pick;
		}
	}
}
