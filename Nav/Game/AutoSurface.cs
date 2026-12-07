using System;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【自动找地表 v2 的游戏这一侧】:从 Main.tile 取格子标志,交给 Nav/Core/SurfaceRule 算每列地面行。主线程调。
    // 用在走廊地面线(CorridorField.GroundRows)和大地图对照蓝线(ManualSurfaceMap)。/surface_line {"op":"rule","v2":false} 切回旧做法对比
    public static class AutoSurface
    {
        public static bool UseV2 = true;
        public static SurfaceRule.Options Opt = new();
        // 左右多采这么多列:连天、通道、深坑要看两边
        const int Margin = 150;

        public static byte Flag(Tile t)
        {
            byte f = 0;
            if (t.HasTile)
            {
                if (!t.IsActuated && Main.tileSolid[t.TileType]) f |= Main.tileSolidTop[t.TileType] ? SurfaceRule.Top : SurfaceRule.Solid;
                if (t.TileType is TileID.LivingWood or TileID.LeafBlock or TileID.LivingMahogany or TileID.LivingMahoganyLeaves) f |= SurfaceRule.Living;
                if (t.TileType is TileID.LeafBlock or TileID.LivingMahoganyLeaves) f |= SurfaceRule.Leaf;
            }
            if (t.LiquidAmount > 0) f |= t.LiquidType == LiquidID.Lava ? SurfaceRule.Lava : SurfaceRule.Water;
            if (t.WallType > 0) f |= Main.wallHouse[t.WallType] ? SurfaceRule.HouseWall : SurfaceRule.NaturalWall;
            return f;
        }

        public static int Bottom => Math.Min(Main.maxTilesY, (int)Main.rockLayer + 61);

        // [x0,x1] 每一列的地面行(-1 = 没算出来,用旧做法)。联机时这一列从天顶到地面行有没同步的格就给 -1
        public static int[] Rows(int x0, int x1, out long ms)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int a = Math.Max(0, x0 - Margin), b = Math.Min(Main.maxTilesX - 1, x1 + Margin);
            int w = b - a + 1, h = Bottom;
            var flags = new byte[w * h];
            bool mp = Main.netMode == NetmodeID.MultiplayerClient;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    flags[y * w + x] = Flag(Main.tile[a + x, y]);
            var g = SurfaceRule.Compute(flags, w, h, Opt);
            var r = new int[x1 - x0 + 1];
            for (int x = x0; x <= x1; x++)
            {
                int row = x >= a && x <= b ? g[x - a] : -1;
                if (row >= 0 && mp)
                    for (int y = 0; y <= row; y += 100)
                        if (!Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y))) { row = -1; break; }
                r[x - x0] = row;
            }
            ms = clock.ElapsedMilliseconds;
            return r;
        }
    }
}
