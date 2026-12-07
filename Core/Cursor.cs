using Terraria;

namespace AiTerra
{
	// 全模组唯一的"把鼠标指到世界某点"入口。
	// 以前各处自己算 Main.mouseX,有一批忘了关智能光标,结果放置/挖掘被它挪到隔壁格;
	// 收成一处后,关智能光标、倒重力翻转这些细节就不会再漏。
	public static class Cursor
	{
		// 最近一次由机器人接管光标的帧号(存的是帧号+1,0 表示从未接管)。
		// SprayGuard 拿它区分人放的还是机器人放的;自己直接改 Main.mouseX 的旧代码要补一次 Mark()
		public static uint LastAimFrame;

		public static void Mark() => LastAimFrame = Main.GameUpdateCount + 1;

		public static bool AimedLately(uint frames)
		{
			if (LastAimFrame == 0) return false;
			uint age = Main.GameUpdateCount + 1 - LastAimFrame;
			return age <= frames;
		}

		// 世界像素坐标。其余几个都转成这个
		public static void AimPx(float worldX, float worldY)
		{
			Mark();
			int sx = (int)(worldX - Main.screenPosition.X);
			int sy = (int)(worldY - Main.screenPosition.Y);
			// 倒重力(重力药水、FTW 克脑)下原版按 screenHeight - mouseY 反推世界 Y,这里先镜像回去,否则上下瞄反
			var me = Main.LocalPlayer;
			bool flipped = me != null && me.gravDir == -1f;
			Main.mouseX = sx;
			Main.mouseY = flipped ? Main.screenHeight - sy : sy;
			// 我们总是点名要某一格,不许智能光标替我们改目标
			Main.SmartCursorWanted_Mouse = false;
		}

		// 格坐标:指向格子正中
		public static void AimTile(int wx, int wy)
		{
			const float half = 8f;
			AimPx(wx * 16f + half, wy * 16f + half);
		}

		// 以玩家中心为原点、按格数偏移(投掷物朝某方向甩)
		public static void AimOffset(Player p, float dxTiles, float dyTiles)
		{
			var c = p.Center;
			AimPx(c.X + 16f * dxTiles, c.Y + 16f * dyTiles);
		}
	}
}
