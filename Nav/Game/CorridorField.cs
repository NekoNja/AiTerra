using System;
using System.Diagnostics;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 走廊规划器的眼睛:从 Main.tile 采 4x4 粗格。主线程调,采完的网格只读,规划可以在别的线程做。
    //
    // 采样范围 = 起终点包围盒两边各留 MarginX 列、上下各留 MarginY 行,再按粗格数封顶。
    // 6400 宽的世界从出生点到地牢 2600 列、留足余量约 3000x500 格 = 150 万 tile,实测几十毫秒,
    // 一趟只采一次,不像 nav2 每段都要拍快照。
    public static class CorridorField
    {
        public const int MarginX = 200;
        public const int MarginY = 150;
        // 粗格上限:超过就把余量往回缩。40 万粗格 = 640 万 tile,A* 也就几十毫秒
        public const int MaxCells = 400_000;

        // widen:余量放大几倍。起终点包围盒外的路要绕很远时用(1105 新世界地牢:入口在地牢顶上,
        // 进地牢的楼梯往西绕到 x<340,箱子 (586,947) 留 200 列余量的走廊采不到那段,报 no_route)
        // shafts:登记过的竖井(地狱直通车)。范围扩到把整口井包进来,井那一列能挂着爬的格标上 Rope
        public static CoarseGrid Capture(TilePos a, TilePos b, int pickPower, out string note, int widen = 1, System.Collections.Generic.IReadOnlyList<ShaftLine> shafts = null, bool? calib = null)
        {
            var clock = Stopwatch.StartNew();
            int cell = CoarseGrid.Cell;
            int marginX = MarginX * widen, marginY = MarginY * widen;
            int boxX0 = Math.Min(a.X, b.X), boxX1 = Math.Max(a.X, b.X), boxY0 = Math.Min(a.Y, b.Y), boxY1 = Math.Max(a.Y, b.Y);
            // 【只包离这趟不远的竖井】(12-05 bug 6:12-04 21:16 鱼在地狱 (1887,1662) 往上去 30 列外的 (1860,1591),
            // 1300 列外的直通车 (3164 列 448~1658) 也被包进来,采样范围 (1660,184)-(3372,1799)、17 万粗格,每次走廊开工采样 2.9 秒,
            // 主播看着"规划中"不动)。竖井那一列离起终点包围盒超过"余量 + 这趟本身的跨度"就不包:绕那么远去坐井不会比直接走近
            int span = Math.Max(boxX1 - boxX0, boxY1 - boxY0), reach = marginX + span;
            int nearX0 = boxX0 - reach, nearX1 = boxX1 + reach;
            if (shafts != null)
                foreach (var s in shafts)
                {
                    if (s.Col < nearX0 || s.Col > nearX1) continue;
                    boxX0 = Math.Min(boxX0, s.Col - 8); boxX1 = Math.Max(boxX1, s.Col + 8);
                    boxY0 = Math.Min(boxY0, s.Top - 8); boxY1 = Math.Max(boxY1, s.Bottom + 8);
                }
            // 【长距离横穿把地表那层也采进来】(11-16 主播:家→丛林地下一路在地底下走。联机第三天 #802 走廊范围上边 328 行,
            // 丛林地表在 280~300 行,比起点高,被"起终点往上 150 行"裁掉了,走廊只能从洞里走)。横向 200 列以上,上边至少到地表上方
            if (boxX1 - boxX0 >= 200 && Main.worldSurface > 0)
                boxY0 = Math.Min(boxY0, Math.Max(0, (int)(Main.worldSurface * 0.35)) + marginY);
            // 【人工地表线画在采样范围上面】(11-22):线从山顶/悬空土石顶上过,范围上边要够到线上方十几行,不然走廊看不见那条路
            if (ManualSurface.MinRow(boxX0 - marginX, boxX1 + marginX, out int manualTop))
                boxY0 = Math.Min(boxY0, Math.Max(0, manualTop - 16) + marginY);
            int minX, minY, maxX, maxY, cols, rows;
            for (int shrink = 0; ; shrink++)
            {
                minX = Math.Max(0, boxX0 - marginX) / cell * cell;
                minY = Math.Max(0, boxY0 - marginY) / cell * cell;
                maxX = Math.Min(Main.maxTilesX - 1, boxX1 + marginX);
                maxY = Math.Min(Main.maxTilesY - 1, boxY1 + marginY);
                cols = (maxX - minX) / cell + 1;
                rows = (maxY - minY) / cell + 1;
                if ((long)cols * rows <= MaxCells || shrink >= 4) break;
                marginX = Math.Max(48, marginX * 2 / 3);
                marginY = Math.Max(40, marginY * 2 / 3);
            }

            var cells = new CoarseCell[cols * rows];
            bool mp = Main.netMode == NetmodeID.MultiplayerClient;
            for (int cy = 0; cy < rows; cy++)
                for (int cx = 0; cx < cols; cx++)
                {
                    int air = 0, solid = 0, water = 0, lava = 0, unknown = 0, unmineable = 0, stand = 0, cracked = 0, hive = 0, hard = 0;
                    int spot = CoarseCell.NoSpot, spotRank = -1;
                    int tx0 = minX + cx * cell, ty0 = minY + cy * cell;
                    for (int ty = ty0; ty < ty0 + cell; ty++)
                        for (int tx = tx0; tx < tx0 + cell; tx++)
                        {
                            int bit = 1 << ((ty - ty0) * cell + (tx - tx0));
                            if (!InBounds(tx, ty)) { solid++; hard |= bit; continue; }   // 世界边缘当墙
                            if (mp && !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(tx), Netplay.GetSectionY(ty))) { unknown++; continue; }
                            var tile = Main.tile[tx, ty];
                            if (tile.HasTile && tile.TileType is TileID.Hive or TileID.Larva || tile.WallType == WallID.HiveUnsafe) hive++;
                            bool wet = tile.LiquidAmount > 0;
                            if (wet)
                            {
                                if (tile.LiquidType == LiquidID.Lava) lava++;
                                else water++;   // 水和蜜都按水算:身体不能碰
                            }
                            if (SolidAt(tile))
                            {
                                solid++;
                                if (!DigTable.MineableWith(tx, ty, pickPower)) { unmineable++; hard |= bit; }
                                continue;
                            }
                            air++;
                            // 裂砖算空气是为了让走廊能从裂砖竖井里穿过去,但它不是能站人的空格:
                            // 航点落进裂砖,nav2 看那格是实心,NearestStand 只往空格里找,一格都找不出去,
                            // 一次不展开就报 Exhausted(1105 地牢 (379,551) 往西的箱子全挂在走廊第 1 段,
                            // 航点 (380,574)(376,583) 都在一整根裂砖竖井里)。不当代表点、不算能站,整格裂砖就被航点跳过
                            if (tile.HasTile && !tile.IsActuated && DigTable.IsCracked(tile.TileType)) { cracked++; continue; }
                            // 代表点:干的、脚下有地的空气格优先;同级里取靠下的
                            bool footing = InBounds(tx, ty + 1) && FootingAt(Main.tile[tx, ty + 1]);
                            if (footing && !wet) stand++;
                            int rank = (wet ? 0 : 4) + (footing ? 2 : 0) + (ty - ty0 >= cell / 2 ? 1 : 0);
                            if (rank > spotRank) { spotRank = rank; spot = (ty - ty0) * cell + (tx - tx0); }
                        }
                    cells[cy * cols + cx] = new CoarseCell((byte)air, (byte)solid, (byte)water, (byte)lava, (byte)unknown, (byte)unmineable, (byte)spot, (byte)stand, (byte)cracked, Hive: (byte)hive, Walls: CoarseCell.WallsOf(hard), HRows: CoarseCell.HRowsOf(hard), VCols: CoarseCell.VColsOf(hard));
                }
            string ropeNote = "";
            if (shafts != null)
                foreach (var s in shafts) ropeNote += MarkShaft(cells, cols, rows, minX, minY, s);
            var ground = GroundRows(minX, cols, cell, maxY, out int known, out int manual);
            note = $"粗格 {cols}x{rows}={cols * rows} 范围 ({minX},{minY})-({maxX},{maxY}) 地面线 {known}/{cols} 列{(LastV2Cols > 0 ? $"(v2 {LastV2Cols} 列 {LastV2Ms}ms)" : "")}{(manual > 0 ? $"(人工 {manual} 列)" : "")}(固定地表行 {(int)Main.worldSurface}) 采样 {clock.ElapsedMilliseconds}ms{ropeNote}";
            // 寻路校准(11-23,NavCalib.cs):calib = null 按 NavCalib.Enabled;校准前后对比时显式给 false/true
            NavCalib.Build(minX, minY, cols, rows, cells, calib, out var calibMul, out var calibAdd, out int calibCells);
            if (calibCells > 0) note += $" 校准 {calibCells} 格";
            return new CoarseGrid(minX, minY, cols, rows, cells) { GroundRow = ground, CalibMul = calibMul, CalibAdd = calibAdd };
        }

        // 纯自动的地面线(不看人工线):从 x0 起每 step 列取一列(取每段中间那列),给大地图画线时对照、给人工线打分用。主线程调
        public static int[] AutoGroundLine(int x0, int cols, int step) =>
            GroundRows(x0, cols, step, (int)Main.rockLayer, out _, out _, useManual: false);

        // 【每一列真实的地面线】(11-17 主播:"寻路为什么不优先走地表;生命树的地下弯弯绕绕,肯定不如先走到地表再下去快")。
        // 以前地表/地下按原版一个固定行 Main.worldSurface 分:生命树的根洞、山里的洞在那一行上面就算"地表"(便宜),走廊钻进去绕。
        // 现在每个粗格列取中间那一列,从上往下找第一块实心(生命树的木头/树叶、平台不算地面);
        // 底下 FloatGapRows 行内又出现一大段空(浮空岛、悬着的东西)就接着往下找。没同步的列给 -1,按原来的固定行算
        const int FloatGapRows = 15, FloatProbeRows = 40;
        // 上一次 GroundRows 里 v2 管了多少列、花了多久(写进走廊日志)
        public static int LastV2Cols;
        public static long LastV2Ms;
        static int[] GroundRows(int minX, int cols, int cell, int maxY, out int known, out int manual, bool useManual = true)
        {
            var g = new int[cols];
            known = 0;
            manual = 0;
            int top = Math.Max(5, (int)(Main.worldSurface * 0.15));
            int bottom = Math.Min(Main.maxTilesY - 2, Math.Max(maxY, (int)Main.rockLayer));
            for (int cx = 0; cx < cols; cx++)
            {
                int x = minX + cx * cell + cell / 2;
                g[cx] = -1;
                if (x < 1 || x >= Main.maxTilesX - 1) continue;
                bool mp = Main.netMode == NetmodeID.MultiplayerClient;
                for (int y = top; y < bottom; y++)
                {
                    if (mp && !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y))) continue;   // 没同步的跳过(联机头顶天空常没同步),往下找同步了的地面
                    var t = Main.tile[x, y];
                    if (!GroundTile(t)) continue;
                    // 浮空的:下面不远处又是一大段空,接着往下找
                    int air = 0, best = 0;
                    for (int k = 1; k <= FloatProbeRows && y + k < bottom; k++)
                    {
                        if (mp && !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y + k))) break;   // 下面没同步:不当空
                        if (GroundTile(Main.tile[x, y + k])) { best = Math.Max(best, air); air = 0; }
                        else air++;
                    }
                    if (Math.Max(best, air) >= FloatGapRows) continue;
                    g[cx] = y;
                    known++;
                    break;
                }
            }
            // 【自动找地表 v2】(11-22,Nav/Core/SurfaceRule.cs,按主播人工线校准):算得出来的列用它,算不出(联机没同步)的列留旧做法
            LastV2Cols = 0; LastV2Ms = 0;
            if (AutoSurface.UseV2 && cols > 0)
            {
                int x0 = Math.Max(0, minX + cell / 2), x1 = Math.Min(Main.maxTilesX - 1, minX + (cols - 1) * cell + cell / 2);
                var v2 = AutoSurface.Rows(x0, x1, out LastV2Ms);
                for (int cx = 0; cx < cols; cx++)
                {
                    int x = minX + cx * cell + cell / 2;
                    if (x < x0 || x > x1 || v2[x - x0] < 0) continue;
                    if (g[cx] < 0) known++;
                    g[cx] = v2[x - x0];
                    LastV2Cols++;
                }
            }
            // 没同步的列:用最近的已知列的地面线顶上(11-17 联机:这个世界原版固定地表行是 529,实际地面在 380~410,
            // 没同步的那一大片按 529 算,从 404 行斜着降到 529 行都当成"地表",走廊照样斜着往地下钻)
            if (known > 0 && known < cols)
            {
                var fill = (int[])g.Clone();
                for (int cx = 0; cx < cols; cx++)
                {
                    if (g[cx] >= 0) continue;
                    for (int d = 1; d < cols; d++)
                    {
                        if (cx - d >= 0 && g[cx - d] >= 0) { fill[cx] = g[cx - d]; break; }
                        if (cx + d < cols && g[cx + d] >= 0) { fill[cx] = g[cx + d]; break; }
                    }
                }
                g = fill;
            }
            // 【人工地表线优先】(11-22 主播:自动判断片面,前期人工画一条,走廊按它)。线覆盖到的列直接用线上的行
            // (ManualSurface 的行和这里同一个口径 = 地面那一格),"地表以下加价"就按人工线算
            for (int cx = 0; cx < cols; cx++)
                if (useManual && ManualSurface.TryRow(minX + cx * cell + cell / 2, out int row))
                {
                    if (g[cx] < 0) known++;
                    g[cx] = row;
                    manual++;
                }
            return g;
        }

        static bool GroundTile(Tile t)
        {
            if (!t.HasTile || t.IsActuated || !Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) return false;
            return t.TileType is not (TileID.LivingWood or TileID.LeafBlock or TileID.LivingMahogany or TileID.LivingMahoganyLeaves);
        }

        // 竖井那一列:每一行绳在、绳那格没岩浆/蜂蜜,两侧至少有一侧不实心、没岩浆/蜂蜜才算能爬
        // (挂绳时人贴在绳的一侧,只占绳和那一侧两列;11-06 实测 (3333,897~900) 一侧挖不动的实心,人照样爬过去,
        // 原来要求两侧都空,把井在这里断开,走廊让人在 904 行出井再进井,白开了一个口子)。
        // 一个粗格里只要有一行爬不了,整格记 0,绳在这里断开(走廊不会让人滑过去)。两头那两格记 RopeEnd
        static string MarkShaft(CoarseCell[] cells, int cols, int rows, int minX, int minY, ShaftLine s)
        {
            int cell = CoarseGrid.Cell;
            int cx = (s.Col - minX) / cell;
            if (s.Col < minX || cx >= cols) return "";
            int bad = 0, firstBad = -1;
            for (int cy = Math.Max(0, (s.Top - minY) / cell); cy < rows && minY + cy * cell <= s.Bottom; cy++)
            {
                int y0 = minY + cy * cell;
                int from = Math.Max(y0, s.Top), to = Math.Min(y0 + cell - 1, s.Bottom);
                if (from > to) continue;
                bool ok = true;
                bool Clear(int x, int y)
                {
                    if (!InBounds(x, y)) return false;
                    var t = Main.tile[x, y];
                    return !SolidAt(t) && !(t.LiquidAmount > 0 && (t.LiquidType == LiquidID.Lava || t.LiquidType == LiquidID.Honey));
                }
                for (int y = from; y <= to && ok; y++)
                {
                    if (!InBounds(s.Col, y) || !Main.tile[s.Col, y].HasTile || !Main.tileRope[Main.tile[s.Col, y].TileType]) { ok = false; break; }
                    if (!Clear(s.Col, y) || !Clear(s.Col - 1, y) && !Clear(s.Col + 1, y)) ok = false;
                }
                if (!ok) { bad++; if (firstBad < 0) firstBad = from; continue; }
                int i = cy * cols + cx;
                cells[i] = cells[i] with { Rope = (byte)(to - from + 1), RopeCol = s.Col, RopeTop = (byte)(from - y0), RopeEnd = from == s.Top || to == s.Bottom };
            }
            return $" 竖井 {s.Col} 列 {s.Top}~{s.Bottom}" + (bad > 0 ? $"(有 {bad} 格爬不了,第一处 {firstBad} 行)" : "");
        }

        static bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;

        // 能站在上面的:实心块,或者平台/桌面这类只有顶面挡人的。
        // 裂砖不算:粗格里它当空气(走廊能穿),但航点不能落在它上面——nav2 把它当"一镐就开的实心",
        // 航点落在砖里 NearestStand 当场 Exhausted(1104 (788,378))。不算落脚点,全是裂砖的格 Stand=0 就不放航点
        // 刺也不算:nav2 不认站在刺上的姿态。1105 新世界地牢 (418–448, 1290–1333) 刺壁深坑,航点落在刺壁那一列
        // (447,1327)(447,1315)(447,1303),NearestStand 一个站位都找不出来,0 展开 Exhausted,三次重算用完报 no_route;
        // 第三次换到 (416,1277) 就顺着绳子垫方块爬出去了
        static bool FootingAt(Tile tile)
        {
            if (!tile.HasTile || tile.IsActuated) return false;
            int type = tile.TileType;
            if (DigTable.IsCracked(type) || NavSnapshot.IsSpike(type)) return false;
            return Main.tileSolid[type] || Main.tileSolidTop[type];
        }

        // 身体穿不过去的才算实心。平台、桌子这类只有顶面挡人的,人能从下面钻上去,算空气;
        // 地牢裂砖走上去就塌,算空气(FootingAt 里它仍算能站)
        static bool SolidAt(Tile tile)
        {
            if (!tile.HasTile || tile.IsActuated) return false;
            int type = tile.TileType;
            if (DigTable.IsCracked(type)) return false;
            return Main.tileSolid[type] && !Main.tileSolidTop[type];
        }
    }
}
