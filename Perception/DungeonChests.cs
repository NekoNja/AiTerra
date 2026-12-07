using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
    // 地牢金箱普查:地牢里有几个金箱、各在哪、站哪一格能开。
    //
    // 只认 Containers 的金箱样式(1 = 开过的金箱,2 = 上锁金箱),而且箱子背后得是地牢墙。
    // 地下小屋的金箱、地牢外的上锁箱都不算(1104 旧世界 (480,419) 那个就在地牢外)。
    // 不读箱子里的东西:开锁前读内容算作弊(11-05 主播定)。
    //
    // 金箱的主战利品 8 件一轮(村正……手枪),至少 8 个才保证每件都有,所以回包带 enough。
    internal static class DungeonChests
    {
        const int GoldStyle = 1, LockedGoldStyle = 2;
        public const int FullCycle = 8;

        // 站位在箱子周围这么大的框里找。交互距离是横 5 竖 4(Player.tileRangeX/Y),框给宽一点
        const int SearchX = 7, SearchY = 6;

        internal sealed record Chest(int X, int Y, bool Locked, int[] Stand, int Stands, bool SpikeNear, double Dist);

        // Main-thread only
        internal static (int Status, string Body) Capture()
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null) return (503, "{\"ok\":false,\"error\":\"no_world\"}");
            var chests = Census(p);
            int locked = chests.Count(c => c.Locked);
            return (200, JsonSerializer.Serialize(new
            {
                ok = true,
                count = chests.Count,
                locked,
                opened = chests.Count - locked,
                enough = chests.Count >= FullCycle,
                need = FullCycle,
                no_stand = chests.Count(c => c.Stand == null),
                chests
            }, MapSearch.JsonOptions));
        }

        internal static List<Chest> Census(Player p)
        {
            var profile = NavSnapshot.ProfileOf(p);
            var list = new List<Chest>();
            for (int i = 0; i < Main.maxChests; i++)
            {
                var c = Main.chest[i];
                if (c == null || !Predicates.InBounds(c.x, c.y)) continue;
                var tile = Main.tile[c.x, c.y];
                if (!tile.HasTile || tile.TileType != TileID.Containers) continue;
                int style = TileObjectData.GetTileStyle(tile);
                if (style != GoldStyle && style != LockedGoldStyle) continue;
                if (!DungeonWallBehind(c.x, c.y)) continue;

                var (stand, stands, spike) = BestStand(c.x, c.y, profile);
                double dist = Math.Round(Math.Sqrt(Sq(c.x - p.Center.X / 16f) + Sq(c.y - p.Center.Y / 16f)), 1);
                list.Add(new Chest(c.x, c.y, style == LockedGoldStyle, stand, stands, spike, dist));
            }
            list.Sort((a, b) => a.Dist.CompareTo(b.Dist));
            return list;
        }

        static double Sq(double v) => v * v;

        // 箱子 2×2 的四格里有一格背后是地牢墙就算
        static bool DungeonWallBehind(int x, int y)
        {
            for (int dx = 0; dx < 2; dx++)
                for (int dy = 0; dy < 2; dy++)
                    if (Predicates.InBounds(x + dx, y + dy) && Main.wallDungeon[Main.tile[x + dx, y + dy].WallType]) return true;
            return false;
        }

        // 能开这个箱子的站位:nav2 认可能站(不站刺上、身子不碰刺和岩浆),并且在原版交互距离内。
        // 不贴着刺的优先,同档里离箱子近的优先。返回 [左列, 脚所在行],和寻路的落点同一个约定
        static (int[] Stand, int Count, bool SpikeNear) BestStand(int ax, int ay, NavProfile profile)
        {
            var view = new GridOverlay(NavSnapshot.Capture(ax - SearchX - 2, ay - SearchY - 4, ax + SearchX + 3, ay + SearchY + 2));
            var chestTile = new TilePos(ax, ay);
            int[] best = null;
            int count = 0;
            double bestScore = double.MaxValue;
            bool bestSpike = false;
            for (int y = ay - SearchY; y <= ay + SearchY; y++)
                for (int x = ax - SearchX; x <= ax + SearchX; x++)
                {
                    if (!view.CanStand(x, y)) continue;
                    var box = new AnchorPose(new TilePos(x, y), PoseKind.Ground, RopeSide.None).BodyBox(profile);
                    if (!TileReach.CanInteract(box, chestTile, Player.tileRangeX, Player.tileRangeY)) continue;
                    count++;
                    bool spike = SpikeAround(view, x, y);
                    double score = (spike ? 1000 : 0) + Math.Abs(x + 1 - (ax + 1)) + Math.Abs(y - (ay + 1));
                    if (score < bestScore) { bestScore = score; best = new[] { x, y }; bestSpike = spike; }
                }
            return (best, count, bestSpike);
        }

        // 身子两列三行外扩一格里有没有刺:贴着刺的侧面也扎
        static bool SpikeAround(in GridOverlay view, int x, int y)
        {
            for (int cx = x - 1; cx <= x + GridOverlay.DefaultBodyCols; cx++)
                for (int cy = y - GridOverlay.DefaultBodyRows; cy <= y + 1; cy++)
                    if (view[cx, cy].Has(NavCellFlags.Spike)) return true;
            return false;
        }
    }
}
