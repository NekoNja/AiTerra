using Terraria;

namespace AiTerra.Terrain
{
	// 【颠倒世界(remix,天顶也算)的分层】(11-29 天顶第 2 期,docs/ZENITH_ADAPT_20261129.md 二)。
	// 11-29 天顶档(中号)实测全图缩略:0~260 天空、260~420 顶上一层"地表"(森林/丛林/邪恶,两头是海,自动地表线 264~393 落在这)、
	// 420~1440 地下(沙漠/地牢/雪/猩红/蜂巢,岩浆 550~1050)、1440~1600 丛林泥、1600~1660 横贯全图的地狱空洞,
	// 出生点 (3200,1656) 就站在空洞底的灰烬上;中段 x 2500~4000 是实心灰烬地,两边地面以下是岩浆海。
	// 所以颠倒世界里"家门口的开阔地"是地狱空洞底,不是原版 worldSurface 以上那层。原版自己也按这个改了一堆规则:
	//   Main.IsItDay() 恒假(夜间 boss 不跑不狂暴);南瓜月/霜月/入侵任意深度刷,日食刷在 worldSurface 以上或 rockLayer 以下(NPC.cs:86457/86798/89007);
	//   女皇只要在 worldSurface 以上一次就锁定狂暴(NPC.ShouldEmpressBeEnraged);魂不限深度(Conditions.cs:1616);
	//   森林晶塔要 rockLayer < y < maxTilesY-350(TeleportPylonsSystem.cs:346);钓鱼高度 2/3 对调(Projectile.cs:19698)
	public static class RemixLayers
	{
		public static bool On => Main.remixWorld;

		// 地狱空洞从这一行往下找(UnderworldLayer 往上 60 行,天顶档 1540;空洞顶约 1600)
		public static int BandTop => Main.UnderworldLayer - 60;
		// 至少这么多行空气才算"空洞",再往下第一块地才算空洞底
		const int MinAirRows = 6;

		// 这一列地狱空洞底那一格(人站在它上面,和地表线同一个口径);空洞底下是岩浆/水面、或者这列找不到空洞 → -1
		public static int FloorRow(int x)
		{
			if (x < 1 || x >= Main.maxTilesX - 1) return -1;
			int air = 0;
			for (int y = System.Math.Max(1, BandTop); y < Main.maxTilesY - 5; y++)
			{
				var t = Main.tile[x, y];
				bool solid = t.HasUnactuatedTile && Main.tileSolid[t.TileType];
				if (solid)
				{
					if (air >= MinAirRows) return y;
					air = 0;
					continue;
				}
				if (t.LiquidAmount >= 128) { if (air >= MinAirRows) return -1; air = 0; continue; }
				air++;
			}
			return -1;
		}

		// 寻路"地下贵 UndergroundFactor 倍"(偏好走地表)只在目标本身在顶上那层地表时才有意义:
		// 颠倒世界里家、地狱空洞全在 worldSurface 以下,照原样算会把人往 1200 行上面的顶上地表拉
		public static float UndergroundFactor(float factor, int goalRow) => On && goalRow > Main.worldSurface ? 1f : factor;

		// 人在不在地狱空洞那一层(脚的行)
		public static bool InBand(int feetRow) => feetRow >= BandTop;
	}
}
