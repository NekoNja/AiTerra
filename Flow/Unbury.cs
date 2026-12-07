using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 沙子塌下来压进身体里时先把它挖开。埋住头每秒掉 20 血还走不动,
	// 寻路只会报卡住再重规划,人就地窒息(1101 (2983,707) 周围没怪,200 血十秒掉光)。
	// 排在所有控制之前,挖开了才把手交回去
	public static class Unbury
	{
		// 这一 tick 手归这里就返回 true
		public static bool Tick(Player p)
		{
			if (Manual.On || p.dead || !Buried(p, out int x, out int y)) return false;
			int slot = ClearWay.PickSlot(p);
			if (slot < 0) return false;
			if (p.itemTime == 0 && p.itemAnimation == 0) DiagLog.Write($"[unbury] 被埋了,挖 ({x},{y})");
			Cursor.AimTile(x, y);
			p.selectedItem = slot;
			p.controlUseItem = true;
			return true;
		}

		// 方块实际占的那块(半砖只占下半格)和身体框往里缩 InsetPx 像素以后还有重叠,才算压在身上:
		// 真被埋是整格沙子灌进身体,擦边几像素、脚踩着的泥沙半砖都不算。
		// 11-23 寻路校准实跑(MasterTest 题 1 (2609,1357),每次必现):往右上台阶时身体右边压进前面那级台阶几像素,
		// 那级台阶是泥沙半砖 (2611,1357),被当成"压在身上"挖掉了,下一条 Walk 的起点没了脚下,前置不成立、重规划。
		// 站在泥沙/沙子半砖上时脚本来就陷在那格上半部分,以前也会被当成被埋
		const int InsetPx = 4;

		// 从头往下找压在身体里的沙子,头顶的先挖
		static bool Buried(Player p, out int x, out int y)
		{
			float bx0 = p.position.X + InsetPx, bx1 = p.position.X + p.width - InsetPx;
			float by0 = p.position.Y + InsetPx, by1 = p.position.Y + p.height - InsetPx;
			int left = (int)(p.position.X / 16f), right = (int)((p.position.X + p.width - 1) / 16f);
			int top = (int)(p.position.Y / 16f), bottom = (int)((p.position.Y + p.height - 1) / 16f);
			for (y = top; y <= bottom; y++)
				for (x = left; x <= right; x++)
				{
					if (!Predicates.InBounds(x, y)) continue;
					var tile = Main.tile[x, y];
					if (!tile.HasTile || tile.IsActuated || !TileID.Sets.Falling[tile.TileType]) continue;
					// 塌下来压到人的沙子落地都是整块;半砖、斜坡是地形本身(或锤过的),人走斜坡时本来就陷在斜面那格的方框里。
					// 11-23 题 5 (1878,1231)(1879,1230)(1880,1229) 一溜泥沙斜坡台阶:每上一级就当被埋挖掉脚下,跳落点低一行,连着 3 次重规划
					if (tile.IsHalfBlock || tile.Slope != Terraria.ID.SlopeType.Solid) continue;
					float tx0 = x * 16f, tx1 = tx0 + 16f, ty0 = y * 16f, ty1 = ty0 + 16f;
					if (tx0 < bx1 && bx0 < tx1 && ty0 < by1 && by0 < ty1) return true;
				}
			x = y = 0;
			return false;
		}
	}
}
