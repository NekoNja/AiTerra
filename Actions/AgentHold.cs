using Terraria;

namespace AiTerra
{
	// 【/hold 拿上手的东西,一会儿之内别人别换】(11-15 大肥鱼汇报:tb_hold 拿上炸弹/药水,几乎立刻被自动战斗换成迷你鲨、
	// 被自动照明换成荧光棒;扔炸弹三次炸到自己、药喝不上,都是拿不稳)。
	// 拿的是消耗品(炸弹、药水、荧光棒)、工具(镐斧锤)或者不是武器的东西:HoldFrames 帧内 Combat/FightCoordinator/
	// 自动照明/自动吃药都不动手,走位照常躲。东西用完了、人换了别的、或者到时间,就不再占。
	// 拿的是普通武器就不占:武器本来就该让战斗拿去打
	public static class AgentHold
	{
		public const int HoldFrames = 15 * 60;
		static int _type = -1;
		static uint _until;

		public static bool Locks(Item it) =>
			it != null && !it.IsAir && (it.consumable || it.damage <= 0 || it.pick > 0 || it.axe > 0 || it.hammer > 0);

		public static void Set(Item it)
		{
			if (!Locks(it)) { _type = -1; return; }
			_type = it.type;
			_until = Main.GameUpdateCount + HoldFrames;
			DiagLog.Write($"[hold] {it.Name} 拿在手上,{HoldFrames / 60} 秒内战斗/照明不换手");
		}

		// /control 按使用时续上(扔完一个接着扔下一个)
		public static void Touch() { if (_type >= 0) _until = Main.GameUpdateCount + HoldFrames; }

		public static void Clear() => _type = -1;

		public static bool HoldsHand
		{
			get
			{
				if (_type < 0) return false;
				var p = Main.LocalPlayer;
				if (p == null || p.dead || Main.GameUpdateCount > _until) { _type = -1; return false; }
				var it = p.inventory[p.selectedItem];
				if (it == null || it.IsAir || it.type != _type)
				{
					// 正在挥最后一个(扔出去那一下)等它挥完;挥完手上换了别的就放手
					if (p.itemAnimation > 0) return true;
					_type = -1;
					return false;
				}
				return true;
			}
		}
	}
}
