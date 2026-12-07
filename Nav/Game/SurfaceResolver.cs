using System;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    public static class SurfaceResolver
    {
        public const int LegColumns = 240;
        public static TilePos? Resolve(int x, NavProfile profile, bool avoidWater = true)
        {
            if (x < 1 || x >= Main.maxTilesX - 1) return null;
            int left = Math.Max(0, x - 96), right = Math.Min(Main.maxTilesX - 1, x + 96);
            int bottom = Math.Min(Main.maxTilesY - 1, (int)Main.worldSurface + 120);
            if ((long)(right - left + 1) * (bottom + 1) > 262144) return null;
            var view = NavSnapshot.Capture(left, 0, right, bottom);
            return MainlandSurface.Stand(view, x, profile, avoidWater: avoidWater, wideFromY: (int)Main.worldSurface / 2);
        }

        // 自动贴地最多往下挪这么多行。地表起伏、给个大概的 gy 都在这个范围里;
        // 再深多半是"大陆"被房子/竖井/挖空的地方隔断,解析器落到了下一层地层(11-06 直播:家里 316 行被改到 526 行)
        public const int MaxSnapRows = 60;

        public static bool AutoSurface(Player p, int gx, int gy)
        {
            if (Math.Abs(gx - (int)(p.Center.X / 16)) < 64 || gy > Main.worldSurface + 8 || NavSnapshot.FeetRowOf(p) > Main.worldSurface + 8) return false;
            if (Main.tile[gx, gy].HasTile && Main.tileSolid[Main.tile[gx, gy].TileType]) return false;
            // 目标格本身就站得住(房子地板、屋顶、平台、砧子旁边):调用方给的就是要去的地方,不改写。
            // 11-06 S8 六次出事里五次是这种:秘银砧旁 (3232,316)、熔炉旁 (3203,309)、商人旁 (3222,318)、屋顶 (3262,235)
            // 旁边几格就有地板也一样(商人旁 (3226,316) 那格压着家具,3227 才站得住):交给普通寻路找最近的站位
            if (StandNear(gx, gy, 3)) return false;
            var profile = NavSnapshot.ProfileOf(p);
            int feet = NavSnapshot.FeetRowOf(p);
            var here = Resolve((int)(p.Center.X / 16), profile, false);
            if (!here.HasValue || feet > here.Value.Y + 4 || here.Value.Y - feet > MaxSnapRows) return false;
            var there = Resolve(gx, profile, false);
            return there.HasValue && gy <= there.Value.Y + 4 && there.Value.Y - gy <= MaxSnapRows;
        }

        static bool StandNear(int gx, int gy, int r)
        {
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                    if (Predicates.CanStand(gx + dx, gy + dy)) return true;
            return false;
        }
    }
}
