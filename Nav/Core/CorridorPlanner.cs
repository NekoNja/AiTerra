using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AiTerra.Nav.Core
{
    // 两级寻路的上层:粗粒度走廊。
    //
    // nav2 一次只看起终点包围盒外 64 列、上 104 行、下 168 行的快照,再往外的洞口等于不存在;
    // 预算用完就退回权重 64 的贪心,出来必然是直线,直线必然挖。1103 直播"直线硬挖不走旁边的路"、
    // 地牢 snapshot_limit / map_incomplete / 分段后 no_route,全是这条链。
    //
    // 这里把世界按 4x4 格合成一个粗格,只记"有多少空气、多少实心、有没有水/岩浆/没同步/挖不动",
    // 在起终点之间(两边各留很宽的余量)跑一次 A*。几十万个粗格几十毫秒就完,出来一串航点,
    // nav2 只在相邻航点之间做精细规划,窗口自然小,预算自然够。挖只在真绕不开的地方才会被选中。
    //
    // 纯逻辑,不碰 Terraria:Game 侧的 CorridorField 负责采样,tests 里可以用 ASCII 喂它。

    // 一个 4x4 粗格里各类 tile 的个数(0..16)。Unmineable 是实心里挖不动的那部分(地牢砖、镐不够硬)。
    // Spot 是这格里"代表性空气格"的行主序下标(0..15),优先选脚下有实心、没沾液体的那一格;NoSpot = 整格没有空气。
    // 航点就落在 Spot 上,nav2 用 NearestStand 在它周围找站位,比落在格中心(可能在石头里)靠谱得多。
    // Stand 是脚下直接有实心(或平台)的空气格个数:0 = 这格悬在空中,人过不去,只能搭桥/垫柱/绳子,或者往下掉。
    // 1104 实测没有这个字段时走廊会从山谷上空直线飞过去,航点落在半空,nav2 要么找不到站位要么搭 31 格的桥
    // Cracked 是空气里地牢裂砖的个数(裂砖在粗格里算空气)。往下掉能穿,往上、横着要一格一格挖,见 StepCost
    // Rope 是这格里竖井绳那一列能挂着爬的行数(0..4):绳在、身体那三列(绳和两侧)不实心、没岩浆/蜂蜜/深水。
    // 只有登记过的长竖井(地狱直通车)才标,见 CorridorField.Capture 的 shafts。一格里有一行爬不了就整格记 0(过不去)。
    // RopeCol 是绳那一列的 tile x(Rope=0 时无意义)
    // RopeTop 是这格里第一行能爬的绳在格里的行偏移(0..3)
    // RopeEnd:整根绳的一头(井口、井底)在这格里。只有这里能不开口就抓绳/松手;中间某格爬不了(积了水)把绳断开,断口不算头
    // Hive 是这格里野生蜂巢(蜂巢块、幼虫、蜂巢墙 HiveUnsafe)的格数。蜂巢块 11-15 起能挖(主播废除禁挖,DigTable.Trouble 记代价),
    // 而蜂巢壳比 4 格薄的地方一个粗格里同时有壳外和壳里的空气,看着是通的(11-08 直播:航点落进丛林蜂巢空腔,每次规划 12 秒)
    // HRows / VCols(11-26):哪几行整行挖不动(bit i = 第 i 行)、哪几列整列挖不动。WallCross 按两格的代表点算中间隔没隔着,
    // 隔着就判死(见 WallCross);没传(0)就只按 Walls 加价,和以前一样
    public readonly record struct CoarseCell(byte Air, byte Solid, byte Water, byte Lava, byte Unknown, byte Unmineable, byte Spot = CoarseCell.NoSpot, byte Stand = 0, byte Cracked = 0, byte Rope = 0, int RopeCol = -1, byte RopeTop = 0, bool RopeEnd = false, byte Hive = 0, byte Walls = 0, byte HRows = 0, byte VCols = 0)
    {
        public static byte HRowsOf(int hard)
        {
            byte m = 0;
            for (int i = 0; i < CoarseGrid.Cell; i++)
            {
                int row = ((1 << CoarseGrid.Cell) - 1) << (i * CoarseGrid.Cell);
                if ((hard & row) == row) m |= (byte)(1 << i);
            }
            return m;
        }
        public static byte VColsOf(int hard)
        {
            byte m = 0;
            for (int i = 0; i < CoarseGrid.Cell; i++)
            {
                int col = 0;
                for (int j = 0; j < CoarseGrid.Cell; j++) col |= 1 << (j * CoarseGrid.Cell + i);
                if ((hard & col) == col) m |= (byte)(1 << i);
            }
            return m;
        }
        public const int Tiles = CoarseGrid.Cell * CoarseGrid.Cell;
        // Walls:格里有一整行挖不动的实心(HWall,竖着穿不过去)、一整列(VWall,横着穿不过去)。
        // 4×4 平均下来一格厚的保护地板、蜂巢壳、地牢砖墙两边都有空气,Air>0 就算能走(11-08 测试存档竖井出口:
        // 蓝图保护的地板一格厚,走廊让人在 519 出井、挖穿地板去 546,局部寻路不许挖,5 次 12 秒全超时)
        public const byte HWall = 1, VWall = 2;
        // hard:4×4 里挖不动的实心,bit = 行*4+列
        public static byte WallsOf(int hard)
        {
            byte w = 0;
            for (int i = 0; i < CoarseGrid.Cell; i++)
            {
                int row = ((1 << CoarseGrid.Cell) - 1) << (i * CoarseGrid.Cell);
                if ((hard & row) == row) w |= HWall;
                int col = 0;
                for (int j = 0; j < CoarseGrid.Cell; j++) col |= 1 << (j * CoarseGrid.Cell + i);
                if ((hard & col) == col) w |= VWall;
            }
            return w;
        }
        public const byte NoSpot = 255;
        // 全空气的格:代表点取底行中间,离下一格的地面最近
        public static readonly CoarseCell AllAir = new(Tiles, 0, 0, 0, 0, 0, (byte)((CoarseGrid.Cell - 1) * CoarseGrid.Cell + CoarseGrid.Cell / 2));
        public static readonly CoarseCell AllSolid = new(0, Tiles, 0, 0, 0, 0);
        public static readonly CoarseCell AllUnknown = new(0, 0, 0, 0, Tiles, 0);
    }

    public sealed class CoarseGrid
    {
        public const int Cell = 4;

        public readonly int X0, Y0;        // 左上角对应的 tile 坐标(Cell 的整数倍)
        public readonly int Cols, Rows;
        public readonly CoarseCell[] Cells;

        // 网格里有没有能挂着爬的竖井绳。有的话启发式要按爬绳的价钱放低(否则不可采纳,A* 看不见竖井)
        public readonly bool HasRope;

        // 每个粗格列的真实地面线(tile 行,-1 = 不知道,按 CorridorOptions.SurfaceRow 那个固定行),见 CorridorField.GroundRows
        public int[] GroundRow { get; init; }
        // 【寻路校准】(11-23,Nav/Game/NavCalib.cs):主播在大地图上画的偏好路线/该挖/禁行框。进这一格的代价 = 原价 × CalibMul + CalibAdd。null = 没有校准
        public float[] CalibMul { get; init; }
        public float[] CalibAdd { get; init; }
        // 地面线往下这么多行以内还算地表(站在地上、地表的浅坑)
        public const int SurfaceSlackRows = 6;

        // 这一格在地下:格子顶边比这一列地面线深 SurfaceSlackRows 行以上(地面线不知道就按 fallbackRow)
        public bool Underground(int cx, int cy, int fallbackRow)
        {
            int top = Y0 + cy * Cell;
            int g = GroundRow != null && cx >= 0 && cx < GroundRow.Length ? GroundRow[cx] : -1;
            return g >= 0 ? top > g + SurfaceSlackRows : top > fallbackRow;
        }

        public CoarseGrid(int x0, int y0, int cols, int rows, CoarseCell[] cells)
        {
            if (cells.Length != cols * rows) throw new ArgumentException("cells 数量和 cols*rows 不符");
            X0 = x0; Y0 = y0; Cols = cols; Rows = rows; Cells = cells;
            foreach (var c in cells) if (c.Rope > 0) { HasRope = true; break; }
        }

        // 这一格挂着绳,上/下那一格也挂着同一根绳:人能顺着绳从这格爬到那格
        public bool RopeLinks(int cx, int cy, int dy)
        {
            if (!Contains(cx, cy) || !Contains(cx, cy + dy)) return false;
            var a = this[cx, cy];
            var b = this[cx, cy + dy];
            return a.Rope > 0 && b.Rope > 0 && a.RopeCol == b.RopeCol;
        }

        // 绳的一头(井口、井底台子):在这里抓绳、松手不用在井壁开口
        public bool RopeEnd(int cx, int cy) => this[cx, cy].Rope > 0 && this[cx, cy].RopeEnd;
        // 这一头是绳顶(往上没绳了)
        public bool RopeTopEnd(int cx, int cy) => RopeEnd(cx, cy) && !RopeLinks(cx, cy, -1);

        // 这一格里能爬的绳第一行、最后一行的 tile 行号
        public int RopeFirstRow(int cx, int cy) => Y0 + cy * Cell + this[cx, cy].RopeTop;
        public int RopeLastRow(int cx, int cy) => RopeFirstRow(cx, cy) + this[cx, cy].Rope - 1;

        public CoarseCell this[int cx, int cy] => Cells[cy * Cols + cx];
        public bool Contains(int cx, int cy) => cx >= 0 && cy >= 0 && cx < Cols && cy < Rows;

        public (int cx, int cy) CellOf(TilePos tile) => ((tile.X - X0) / Cell, (tile.Y - Y0) / Cell);
        public bool Covers(TilePos tile) => tile.X >= X0 && tile.Y >= Y0 && tile.X < X0 + Cols * Cell && tile.Y < Y0 + Rows * Cell;
        // 粗格中心对应的 tile(偏向左上的那个中心格)
        public TilePos Center(int cx, int cy) => new(X0 + cx * Cell + Cell / 2, Y0 + cy * Cell + Cell / 2);
        // 航点落点:格里的代表性空气格;整格实心(要挖穿的格)就退回中心
        public TilePos Spot(int cx, int cy)
        {
            var c = this[cx, cy];
            if (c.Spot == CoarseCell.NoSpot) return Center(cx, cy);
            return new(X0 + cx * Cell + c.Spot % Cell, Y0 + cy * Cell + c.Spot / Cell);
        }
    }

    public sealed record CorridorOptions
    {
        public bool AllowDig { get; init; } = true;
        // 身体不能碰水(nav2 的 1 格间隔,11-05 从 2 格改小)。整格大半是水就绝对不走;沾一点水的贵一些
        public bool AllowWater { get; init; } = false;
        // 人现在岩浆免疫,带岩浆的粗格能走(按游泳算,还要再贵一点)。不免疫时沾一格岩浆的粗格都不走
        public bool AllowLava { get; init; } = false;
        // 带翅膀(11-07):悬空格能飞过去、飞上去。一次飞 30 来列、50 来行;航点本来就不落在悬空格上
        public bool CanFly { get; init; } = false;
        // 【地下比地表慢】(11-16 主播:"家到丛林地下,先前是从地底下走,走地面明显快很多,地下挖掘时间太久了")。
        // 洞里一路跳坎、钻缝、挖几下、被怪打断,同样的格数比地表慢得多;地表还能巡航。比 SurfaceRow 低的粗格代价乘 UndergroundFactor
        public int SurfaceRow { get; init; } = int.MaxValue;
        // 【骑史莱姆浮过水面】(11-16 主播:"寻路对很长的水要搭或者挖,希望改成用坐骑史莱姆从水面上走过去")。
        // 史莱姆在水里浮在水面上,横着每帧 4px(Test2 实测每秒 15 格,比走路快)。开着时水面那一层粗格能横着过,见 FloatCell
        public bool SlimeFloat { get; init; } = false;
        // 【联机:没同步过来的格当能走、但贵】(11-16 联机测试:家→丛林地下,目标那片客户端没加载,走廊报 goal_cell_blocked,
        // 整趟退回 nav2 直线规划 snapshot_limit)。走近了地图同步过来,局部寻路过不去会封格重算
        public bool UnknownPassable { get; init; } = false;
        public float UndergroundFactor { get; init; } = 1f;
        // 相邻航点隔多少 tile。nav2 的快照窗口左右各留 64 列,航点间距比它小就不会再触边;
        // 1104 实测 55 格的一段在台阶地形上 nav2 搜了 14445 个节点撞 12 秒上限,40 格一段搜索深度减半
        public int WaypointSpacingTiles { get; init; } = 40;
        public int MaxExpansions { get; init; } = 2_000_000;
        public float HeuristicWeight { get; init; } = 1.2f;
        // 【开阔天空里往上:旁边有没有能钩的东西】(11-26 贴墙爬升)。钩爪射程折成粗格数;0 = 不管(没钩爪/离线老用例)。
        // 翅膀一口气只升几十行,再往上要钩住东西补满飞行时间。往上走进悬空格、这么多粗格内一块实心都没有,就加 BareSkyUpCost
        public int HookCells { get; init; } = 0;
        // 【起点终点都不在地狱就别借道地狱】(12-05 克 #472:挖精金从 (3008,1550) 去 (2994,1319),走廊往下绕到 1659 行地狱、横穿 140 格到直通车井底再顺绳爬上去,
        // 在地狱被怪打死在 (3167,1656)。地狱本来就平、井底有绳,按格子算比在洞里往上挖便宜)。HellRow = 地狱顶那一行(原版 Main.UnderworldLayer),
        // 起点、终点都在它上面时,碰到地狱行的粗格每进一格加 HellCost(比挖穿一格实心还贵),能在上面挖/绕就不下去。int.MaxValue = 不管(离线老用例)
        public int HellRow { get; init; } = int.MaxValue;
        public float HellCost { get; init; } = 120f;
        public const int HellMarginRows = 16;
    }

    // 登记过的长竖井:Col 那一列从 Top 到 Bottom 一路是绳(地狱直通车)。采样时把这几格标成能挂着爬
    public sealed record ShaftLine(int Col, int Top, int Bottom);

    // 一段挂在竖井绳上的路:从 EntryRow 抓绳,顺着 Col 那一列滑/爬到 ExitRow 松手。
    // ExitSide:松手后往哪边出井(-1 左 / +1 右 / 0 在绳的一头松手,不用开口);EntrySide 同理(0 = 在绳的一头抓)
    public sealed record RopeRun(int Col, int EntryRow, int ExitRow, int EntrySide, int ExitSide);

    public sealed class CorridorResult
    {
        public bool Found;
        public string Reason = "";
        public List<(int cx, int cy)> CellPath = new();
        // 和 CellPath 一一对应:这一格是不是挂在绳上
        public List<bool> OnRope = new();
        // 航点(tile 坐标),最后一个就是目标格本身
        public List<TilePos> Waypoints = new();
        // Waypoints[i] 是一段滑绳的起点(抓绳的地方)时,Rides[i] 是那段滑绳。到了这个航点先滑绳,再走下一个航点
        public Dictionary<int, RopeRun> Rides = new();
        // Waypoints[i] 是一段骑史莱姆过水的进水点时 Floats[i] 是对岸的上岸点(= Waypoints[i+1])
        public Dictionary<int, TilePos> Floats = new();
        // 在没同步的格上、按地表那一层估出来的航点(下标)。同步以后要挪到真实地表上(NavRunner.SnapWaypoint),不能挖进山里的洞去够它
        public HashSet<int> SurfaceHint = new();
        public float Cost;
        public int Expanded;
        public double Ms;
        // 走廊上一共要穿过多少个"实心"粗格(= 必须挖)
        public int DigCells;
    }

    public static class CorridorPlanner
    {
        // 代价单位 ≈ "走一格平地"。按 nav2 的价格表换算:清一格 100 tick ≈ 走 19 格,所以挖穿一个粗格按 60 算
        const float OpenCost = 4f;        // 一个粗格 4 格宽,全是空气,脚下有地
        const float MixedCost = 8f;       // 半空半实:有地形要跳、要绕
        const float TightCost = 30f;      // 只剩一两格空气:多半要挖几下
        const float SolidCost = 80f;      // 全实心:挖穿(身体 3 格高,清一格 100 tick,一个粗格 ≈ 1200 tick)
        const float SkyCost = 32f;        // 悬空的格平着过:搭平台 40 tick 一格 ≈ 走 8 格,一个粗格 4 格
        const float SkyDown = 6f;         // 掉进悬空格:往下掉不花钱,略贵于走平地,让它更愿意顺坡下
        const float FlySkyCost = 6f;      // 带翅膀时悬空格平着过、往上:飞过去,和掉下去一个价
        const float SwimCost = 12f;       // 只在 AllowWater 时:游过大半是水的格
        const float WaterTouchFactor = 3f;   // 沾水的格(1..7 格水)。间隔 2 格时是 6,改 1 格后贴着水边也走得通,惩罚减半
        const float LavaFactor = 3f;         // 只在 AllowLava 时:带岩浆的格。免疫有时限,能绕就绕
        const int WaterBlockTiles = 8;       // 水 ≥ 8 格:整格大半是水,不走
        // 裂砖 ≥ 8 格的粗格:往下掉照常(落上去就塌,FallThroughCracked 挖穿),往上、横着进去按挖穿实心算。
        // 1105 新世界地牢 (547–572, 1029–1070) 一整坨 40 行裂砖,走廊当空气让 nav2 从 (539,1078) 直着往上穿到 (561,1024),
        // nav2 646 次展开 Exhausted,后面 10 个箱子全卡在这一段
        const int CrackedBlockTiles = 8;
        const float UpOpen = 3f, UpTight = 12f;   // 往上走要跳/搭/往上挖,比平走贵
        // 蜂巢格:比挖穿实心还贵,能绕就绕。不判死:目标就在蜂巢里(打蜂王)时还得进得去
        const int HiveTiles = 4;
        const float HiveCost = 100f;
        // 穿过一整行/一整列挖不动的墙:比挖穿实心(80)还贵。不判死,真没别的路还会试,局部寻路过不去再封航点重算
        const float WallCrossCost = 150f;
        // 开阔天空里往上一格、钩爪射程内没东西可钩(11-26 贴墙爬升):翅膀升完了没法补,宁可绕去贴着地形/墙往上的路
        const float BareSkyUpCost = 12f;

        // 【隔着整行挖不动的墙就判死】(11-26 直播档撒旦平台:行人地板 (3426~3766,220) 一整排蓝图保护,底下是洞穴。
        // 以前只加 150,走廊从家里沿洞穴往上把航点放到地板正下面,局部寻路挖不动、12 秒超时后按"离目标最近"走进地板下的死胡同,
        // 之后从洞里 (3598,223) 去平台怎么都规划不出来,守撒旦时整场困在里面看不见怪)。
        // 粗格的节点就是它的代表点(Spot):从 from 的代表点竖着到 to 的代表点,要穿过 from 里代表点另一侧、to 里代表点这一侧的行;
        // 这些行里有一整行挖不动,这条边在格子里就没有路(整行横跨整格,绕不开)。横着同理看整列。
        // 哪边没有代表点(整格实心/裂砖)说不清,照旧加 WallCrossCost
        static float WallCross(in CoarseCell from, in CoarseCell to, int dx, int dy)
        {
            float c = 0f;
            if (dy != 0 && ((from.Walls | to.Walls) & CoarseCell.HWall) != 0)
            {
                if (WallBetween(from.HRows, to.HRows, from.Spot, to.Spot, dy, true)) return float.PositiveInfinity;
                c += WallCrossCost;
            }
            if (dx != 0 && ((from.Walls | to.Walls) & CoarseCell.VWall) != 0)
            {
                if (WallBetween(from.VCols, to.VCols, from.Spot, to.Spot, dx, false)) return float.PositiveInfinity;
                c += WallCrossCost;
            }
            return c;
        }

        static byte InCell(CoarseGrid grid, TilePos p)
        {
            int ox = ((p.X - grid.X0) % CoarseGrid.Cell + CoarseGrid.Cell) % CoarseGrid.Cell;
            int oy = ((p.Y - grid.Y0) % CoarseGrid.Cell + CoarseGrid.Cell) % CoarseGrid.Cell;
            return (byte)(oy * CoarseGrid.Cell + ox);
        }

        // rows:true 看行(竖着走,dir=dy),false 看列(横着走,dir=dx)。from 里代表点往 dir 那边的线、to 里代表点往回那边的线
        static bool WallBetween(byte fromLines, byte toLines, byte fromSpot, byte toSpot, int dir, bool rows)
        {
            if (fromSpot == CoarseCell.NoSpot || toSpot == CoarseCell.NoSpot || (fromLines | toLines) == 0) return false;
            int f = rows ? fromSpot / CoarseGrid.Cell : fromSpot % CoarseGrid.Cell;
            int t = rows ? toSpot / CoarseGrid.Cell : toSpot % CoarseGrid.Cell;
            for (int i = 0; i < CoarseGrid.Cell; i++)
            {
                if ((fromLines & (1 << i)) != 0 && (dir > 0 ? i > f : i < f)) return true;
                if ((toLines & (1 << i)) != 0 && (dir > 0 ? i < t : i > t)) return true;
            }
            return false;
        }
        // 【深水里挖、往深处游】(11-22 OrbMP 炸心:下水模式默认开 → AllowWater,走廊 (1481,475)->(1487,677) 直接下到湖底再往下挖,
        // 局部规划"贴水不挖"(EdgeGen.NoWetDig)不许挖贴水的格、还要憋气,人在湖底来回重规划到氧气保护接手)。
        // 深水粗格 ↔ 实心粗格:中间那层要贴着水挖,挖开水还会灌进来,按比挖穿实心(80)还贵算,能从干地挖就从干地挖。
        // 不判死:目标泡在水里、湖底下的箱子还得能规划。深水里往下游每格另加一点(憋气、上来换气要折回)
        const float WetDigCrossCost = 200f;
        const float SwimDownCost = 8f;

        static bool DeepWater(in CoarseCell c) => c.Water >= WaterBlockTiles;

        static float WetCross(in CoarseCell from, in CoarseCell to, int dy)
        {
            float c = 0f;
            if (DeepWater(from) && to.Air == 0 || from.Air == 0 && DeepWater(to)) c += WetDigCrossCost;
            if (dy > 0 && DeepWater(to)) c += SwimDownCost;
            return c;
        }
        const float DownCost = 1f;
        const float UnknownCost = 10f;   // 没同步的格:按半空半实再贵一点算
        const float UnknownDeepMult = 2.5f;   // 地表以下没同步的格再乘这个(见 Plan)
        const float Diagonal = 1.41f;

        // 悬空:大半是空气,但脚下没有一格能站。山谷上空、悬崖外侧、水面上方都是
        // 骑史莱姆能浮过去的水面格:大半是水(≥4 格),上面那格不是一整格水(在水面那一层,不往深处走)。没岩浆
        const int FloatWaterTiles = 4;
        const float FloatCost = 3f;        // 每秒 15 格,比走平地(4)便宜
        const float FloatEnterCost = 12f;  // 上坐骑、下水、上岸下坐骑
        public static bool FloatCell(CoarseGrid grid, int cx, int cy, CorridorOptions opt) =>
            opt.SlimeFloat && grid[cx, cy].Water >= FloatWaterTiles && grid[cx, cy].Lava == 0 && grid[cx, cy].Unknown == 0
            && (cy == 0 || grid[cx, cy - 1].Water < WaterBlockTiles && grid[cx, cy - 1].Lava == 0);

        public static bool IsSky(in CoarseCell c) => c.Air >= 6 && c.Stand == 0 && c.Water < WaterBlockTiles;

        public static bool Passable(in CoarseCell c, CorridorOptions opt)
        {
            if (c.Unknown > 0) return opt.UnknownPassable && c.Lava == 0;
            if (c.Lava > 0 && !opt.AllowLava) return false;
            if (!opt.AllowWater && c.Water >= WaterBlockTiles) return false;
            if (c.Air == 0 && (!opt.AllowDig || c.Unmineable > 0)) return false;
            return true;
        }

        // 进入 to 这一格的代价(含方向),Infinity = 不能走
        public static float StepCost(in CoarseCell to, int dx, int dy, CorridorOptions opt)
        {
            if (!Passable(to, opt)) return float.PositiveInfinity;
            float cost;
            if (to.Unknown > 0) return UnknownCost * (dx != 0 && dy != 0 ? Diagonal : 1f);   // 只有 UnknownPassable 才进得来(Passable)
            // 能到这里说明 AllowWater / AllowLava
            bool swim = to.Water >= WaterBlockTiles || to.Lava >= WaterBlockTiles;
            bool sky = IsSky(to);
            if (swim) cost = SwimCost;
            else if (to.Air == 0) cost = SolidCost;
            else if (sky) cost = dy > 0 ? SkyDown : opt.CanFly ? FlySkyCost : SkyCost;
            else if (to.Air >= 12) cost = OpenCost;
            else if (to.Air >= 6) cost = MixedCost;
            else cost = TightCost;
            if (to.Cracked >= CrackedBlockTiles && dy <= 0) cost = Math.Max(cost, SolidCost);
            if (to.Air > 0 && to.Unmineable > 0 && to.Air < 12) cost += TightCost;   // 挖不动的东西挤在里面,绕着走
            if (to.Hive >= HiveTiles) cost += HiveCost;
            if (to.Water > 0 && !swim && !opt.AllowWater) cost *= WaterTouchFactor;
            if (to.Lava > 0) cost *= LavaFactor;
            if (dy < 0) cost += (!sky || opt.CanFly) && to.Air >= 12 ? UpOpen : UpTight;   // 悬空往上 = 垫柱/绳子,按贵的算;能飞就按平常
            else if (dy > 0 && !sky) cost += DownCost;
            if (dx != 0 && dy != 0) cost *= Diagonal;
            return cost;
        }

        // ---- 挂在竖井绳上(11-06,地狱直通车)----
        // 状态是 (粗格, 在不在绳上)。人在绳上只能顺着同一根绳上下一格,不在绳上照旧八方向走;
        // 抓绳/松手是原地换状态。直播里竖井的问题:粗格不认绳,往上按"悬空垫柱"算一格 44,往下按"往下掉"算,
        // 航点又放进井里(井里没地方站),nav2 在井里一路挖台阶、搭桥,12 秒规划超时(11-06 新世界 #3626);
        // 井外一圈有岩浆的粗格整格判死,旧世界 3332 那口井从 1579 往上走廊绕到 400 列外(#2940、#2956)。
        // 价钱按 tick 折算:爬绳约 8 px/tick,一格(4 行)约 8 tick;平地走 4 格约 21 tick 记 4,所以一格绳记 1.5
        public const float RopeStep = 1.5f;
        const float GrabCost = 4f;      // 在绳的一头(井口、井底台子)抓绳
        const float ReleaseCost = 2f;   // 在绳的一头松手
        const float CarveCost = 16f;    // 半路进出:在井壁上开个口(挖 3 格),再从口子走/抓

        public static CorridorResult Plan(CoarseGrid grid, TilePos start, TilePos goal, CorridorOptions opt = null, HashSet<(int cx, int cy)> blocked = null, bool startOnRope = false)
        {
            opt ??= new CorridorOptions();
            var result = new CorridorResult();
            var clock = Stopwatch.StartNew();
            if (!grid.Covers(start) || !grid.Covers(goal)) { result.Reason = "outside_grid"; result.Ms = clock.Elapsed.TotalMilliseconds; return result; }
            var (sx, sy) = grid.CellOf(start);
            var (gx, gy) = grid.CellOf(goal);
            if (!Passable(grid[gx, gy], opt) && grid[gx, gy].Rope == 0)
            {
                // 目标格本身是实心(矿脉、箱子埋在土里)很常见:挖进去是 nav2 的事,走廊只要能到旁边
                if (!Neighbors(grid, gx, gy, opt, out gx, out gy)) { result.Reason = "goal_cell_blocked"; result.Ms = clock.Elapsed.TotalMilliseconds; return result; }
            }
            startOnRope &= grid[sx, sy].Rope > 0;
            if (!startOnRope && !Passable(grid[sx, sy], opt) && !FloatCell(grid, sx, sy, opt) && !Neighbors(grid, sx, sy, opt, out sx, out sy))
            { result.Reason = "start_cell_blocked"; result.Ms = clock.Elapsed.TotalMilliseconds; return result; }

            int n = grid.Cols * grid.Rows;
            // 状态下标:格下标 * 2 + (在绳上 ? 1 : 0)
            var g = new float[n * 2];
            var parent = new int[n * 2];
            var closed = new bool[n * 2];
            Array.Fill(g, float.PositiveInfinity);
            Array.Fill(parent, -1);
            int startState = (sy * grid.Cols + sx) * 2 + (startOnRope ? 1 : 0), goalState = (gy * grid.Cols + gx) * 2;
            var open = new PriorityQueue<int, float>();
            g[startState] = 0f;
            open.Enqueue(startState, Heuristic(grid, sx, sy, gx, gy) * opt.HeuristicWeight);

            // 起点、终点所在的格:隔墙判断按人/目标真正在格里的位置,不按代表点(代表点偏好靠下、脚下有地,可能在墙的另一边)
            var (sx0, sy0) = grid.CellOf(start);
            var (gx0, gy0) = grid.CellOf(goal);
            byte startSpot = InCell(grid, start), goalSpot = InCell(grid, goal);
            CoarseCell Real(in CoarseCell c, int x, int y) =>
                x == sx0 && y == sy0 ? c with { Spot = startSpot } : x == gx0 && y == gy0 ? c with { Spot = goalSpot } : c;
            // 这一格钩爪射程(HookCells 粗格)内有没有实心可钩;按格缓存(0 没算、1 有、2 没有)
            // 地狱顶往上 HellMarginRows 行也算:12-05 实测只罚地狱行时,走廊贴着地狱顶(1595~1599 行)走,局部一跳掉进地狱
            int hellEdge = opt.HellRow < int.MaxValue ? opt.HellRow - CorridorOptions.HellMarginRows : int.MaxValue;
            bool avoidHell = hellEdge < int.MaxValue && start.Y < hellEdge && goal.Y < hellEdge;
            byte[] anchorCache = opt.CanFly && opt.HookCells > 0 ? new byte[grid.Cols * grid.Rows] : null;
            bool AnchorNear(int x, int y)
            {
                int i = y * grid.Cols + x;
                if (anchorCache[i] != 0) return anchorCache[i] == 1;
                int r = opt.HookCells;
                bool found = false;
                for (int yy = Math.Max(0, y - r); yy <= Math.Min(grid.Rows - 1, y + r) && !found; yy++)
                    for (int xx = Math.Max(0, x - r); xx <= Math.Min(grid.Cols - 1, x + r); xx++)
                        if ((xx - x) * (xx - x) + (yy - y) * (yy - y) <= r * r && grid[xx, yy].Solid >= 2) { found = true; break; }
                anchorCache[i] = (byte)(found ? 1 : 2);
                return found;
            }

            int expanded = 0;
            bool found = false;
            void Relax(int cur, int next, float step, int nx, int ny)
            {
                if (closed[next] || float.IsPositiveInfinity(step)) return;
                // 别借道地狱(12-05):走、抓绳、顺绳进到地狱(和顶上缓冲带)的另一个粗格都加价
                if (avoidHell && next / 2 != cur / 2 && grid.Y0 + (ny + 1) * CoarseGrid.Cell > hellEdge) step += opt.HellCost;
                float ng = g[cur] + step;
                if (ng >= g[next]) return;
                g[next] = ng;
                parent[next] = cur;
                open.Enqueue(next, ng + Heuristic(grid, nx, ny, gx, gy) * opt.HeuristicWeight);
            }
            while (open.TryDequeue(out int cur, out _))
            {
                if (closed[cur]) continue;
                closed[cur] = true;
                if (cur == goalState) { found = true; break; }
                if (++expanded > opt.MaxExpansions) { result.Reason = "budget"; break; }
                int cell = cur / 2;
                bool onRope = (cur & 1) == 1;
                int cx = cell % grid.Cols, cy = cell / grid.Cols;
                var here = grid[cx, cy];
                if (onRope)
                {
                    // 顺着绳上下一格
                    foreach (int dy in new[] { -1, 1 })
                    {
                        if (!grid.RopeLinks(cx, cy, dy)) continue;
                        int ny = cy + dy;
                        if (blocked != null && blocked.Contains((cx, ny))) continue;
                        Relax(cur, (ny * grid.Cols + cx) * 2 + 1, RopeStep, cx, ny);
                    }
                    // 松手:绳的一头直接松,半路要在井壁开口
                    Relax(cur, cell * 2, grid.RopeEnd(cx, cy) ? ReleaseCost : CarveCost, cx, cy);
                    continue;
                }
                // 抓绳:绳的一头直接抓(站在井口/台子上),半路要从井壁开口进去。
                // 半路进比半路出贵一倍:先要在井外的石头里挖出站的地方,再开口。11-06 实测出生点离井口高 30 行,
                // 一样的价钱时走廊选了从井边 319 行进,不如爬上井口
                if (here.Rope > 0) Relax(cur, cell * 2 + 1, grid.RopeEnd(cx, cy) ? GrabCost : GrabCost + 2 * CarveCost, cx, cy);
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = cx + dx, ny = cy + dy;
                        if (!grid.Contains(nx, ny)) continue;
                        if (blocked != null && blocked.Contains((nx, ny))) continue;
                        // 不挂绳顺着竖井往下掉/往上蹿:一口井几百行,掉下去就摔死(11-06 新世界 255→328 掉了 73 行)
                        if (dx == 0 && grid.RopeLinks(cx, cy, dy)) continue;
                        float step = StepCost(grid[nx, ny], dx, dy, opt);
                        if (float.IsPositiveInfinity(step) && !FloatCell(grid, nx, ny, opt)) continue;
                        if (opt.UndergroundFactor > 1f && grid.Underground(nx, ny, opt.SurfaceRow))
                        {
                            step *= opt.UndergroundFactor;
                            // 没同步的地下格多半是要一路挖穿的实心岩石,地表没同步的格能走能飞:再贵 UnknownDeepMult 倍,
                            // 走廊先上地表横穿、到目标上方再下去(11-17 联机 Deepseek 从地下出生点去丛林地下,沿斜线挖了几百列)
                            if (grid[nx, ny].Unknown > 0) step *= UnknownDeepMult;
                        }
                        // 水面格骑史莱姆横着浮过去:不往水里更深处走(dy>0 只许从岸上下水那一步)
                        if (FloatCell(grid, nx, ny, opt) && (dy <= 0 || !FloatCell(grid, cx, cy, opt)))
                        {
                            float f = (FloatCell(grid, cx, cy, opt) ? FloatCost : FloatEnterCost) * (dx != 0 && dy != 0 ? Diagonal : 1f);
                            if (float.IsPositiveInfinity(step) || f < step) step = f;
                        }
                        if (float.IsPositiveInfinity(step)) continue;
                        step += WallCross(Real(here, cx, cy), Real(grid[nx, ny], nx, ny), dx, dy) + WetCross(here, grid[nx, ny], dy);
                        if (float.IsPositiveInfinity(step)) continue;   // 隔着整行/整列挖不动的墙(11-26)
                        if (dy < 0 && opt.CanFly && opt.HookCells > 0 && IsSky(grid[nx, ny]) && !AnchorNear(nx, ny)) step += BareSkyUpCost;
                        if (grid.CalibMul != null) { int ci = ny * grid.Cols + nx; step = step * grid.CalibMul[ci] + grid.CalibAdd[ci]; }   // 寻路校准(11-23)
                        // 斜着穿过两个实心格的夹缝不算通:至少一边得能走
                        if (dx != 0 && dy != 0 && !Passable(grid[cx + dx, cy], opt) && !Passable(grid[cx, cy + dy], opt)) continue;
                        Relax(cur, (ny * grid.Cols + nx) * 2, step, nx, ny);
                    }
            }
            result.Expanded = expanded;
            result.Ms = clock.Elapsed.TotalMilliseconds;
            if (!found) { if (result.Reason.Length == 0) result.Reason = "no_route"; return result; }

            // 回溯
            var states = new List<int>();
            for (int i = goalState; i != -1; i = parent[i]) states.Add(i);
            states.Reverse();
            foreach (int s in states)
            {
                int c = s / 2;
                result.CellPath.Add((c % grid.Cols, c / grid.Cols));
                result.OnRope.Add((s & 1) == 1);
            }
            result.Cost = g[goalState];
            for (int i = 0; i < result.CellPath.Count; i++)
            {
                var (cx, cy) = result.CellPath[i];
                if (grid[cx, cy].Air == 0 && (i == 0 || result.CellPath[i - 1] != result.CellPath[i])) result.DigCells++;
            }
            var floats = new List<bool>();
            foreach (var (fx, fy) in result.CellPath) floats.Add(FloatCell(grid, fx, fy, opt));
            (result.Waypoints, result.Rides, result.Floats, result.SurfaceHint) = Waypoints(grid, result.CellPath, result.OnRope, floats, start, goal, opt.WaypointSpacingTiles, opt.SurfaceRow);
            result.Found = true;
            return result;
        }

        // 可采纳下界。没绳:每格最少 OpenCost,八叉距离 × OpenCost。
        // 有绳:横着走一格最少 OpenCost(绳只能竖着爬),竖着一格最少 RopeStep;斜着一步同时走掉一格横、一格竖,至少 OpenCost × 1.41
        static float Heuristic(CoarseGrid grid, int x, int y, int gx, int gy)
        {
            int dx = Math.Abs(x - gx), dy = Math.Abs(y - gy);
            if (grid.HasRope) return dx * OpenCost + Math.Max(0, dy - dx) * RopeStep;
            int diag = Math.Min(dx, dy), straight = Math.Max(dx, dy) - diag;
            return (straight + diag * Diagonal) * OpenCost;
        }

        static bool Neighbors(CoarseGrid grid, int cx, int cy, CorridorOptions opt, out int ox, out int oy)
        {
            // 由近到远找最近的能走的格(半径 3 个粗格 = 12 tile)
            for (int r = 1; r <= 3; r++)
                for (int dy = -r; dy <= r; dy++)
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int nx = cx + dx, ny = cy + dy;
                        if (grid.Contains(nx, ny) && Passable(grid[nx, ny], opt)) { ox = nx; oy = ny; return true; }
                    }
            ox = cx; oy = cy;
            return false;
        }

        // 沿粗格路线每隔 spacing 个 tile 放一个航点,拐弯处也放一个;最后一个是目标格本身。
        // 航点只放在脚下有地的格(Spot 是那格里能站的空气格),悬空的格跳过去等下一个有地的:
        // nav2 用 NearestStand 在航点 10 格内找站位,航点悬在山谷上空就找不到(1104 实测连报三次 no_route)
        // 挂绳的那段不放航点(井里没地方站),只在抓绳的地方放一个,记进 rides:到了先滑绳,滑完接着走下一个航点
        static (List<TilePos>, Dictionary<int, RopeRun>, Dictionary<int, TilePos>, HashSet<int>) Waypoints(CoarseGrid grid, List<(int cx, int cy)> path, List<bool> onRope, List<bool> floats, TilePos start, TilePos goal, int spacingTiles, int surfaceRow)
        {
            var points = new List<TilePos>();
            var rides = new Dictionary<int, RopeRun>();
            var floatAt = new Dictionary<int, TilePos>();
            var hint = new HashSet<int>();
            int spacingCells = Math.Max(2, spacingTiles / CoarseGrid.Cell);
            int since = 0;
            for (int i = 0; i < path.Count - 1; i++)
            {
                if (onRope[i])
                {
                    int j = i;
                    while (j + 1 < path.Count && onRope[j + 1]) j++;
                    var run = MakeRun(grid, path, i, j);
                    // 人本来就挂在绳上:从脚下接着滑,不用抓
                    if (i == 0) run = run with { EntrySide = 0, EntryRow = start.Y };
                    points.Add(i == 0 ? start : run.EntrySide == 0 ? new TilePos(run.Col, run.EntryRow) : new TilePos(run.Col + 3 * run.EntrySide, run.EntryRow));
                    rides[points.Count - 1] = run;
                    since = 0;
                    i = j;
                    continue;
                }
                // 骑史莱姆过水:进水前那格放一个航点(进水点),记下对岸第一格能站的地方(上岸点),接着从上岸点往后排
                if (floats[i] && (i == 0 || !floats[i - 1] && !onRope[i - 1]))
                {
                    int j = i;
                    while (j + 1 < path.Count && floats[j + 1]) j++;
                    int k = j + 1;
                    while (k < path.Count && grid[path[k].cx, path[k].cy].Stand == 0 && !onRope[k]) k++;
                    if (k < path.Count && !onRope[k])
                    {
                        var entry = i == 0 ? start : grid.Spot(path[i - 1].cx, path[i - 1].cy);   // 人已经在水里:从脚下起浮
                        var land = grid.Spot(path[k].cx, path[k].cy);
                        if (points.Count == 0 || points[points.Count - 1] != entry) points.Add(entry);
                        floatAt[points.Count - 1] = land;
                        points.Add(land);
                        since = 0;
                        i = k;
                        continue;
                    }
                }
                if (i == 0 || path[i] == path[i - 1]) continue;   // 起点;抓绳/松手那一下格子没变
                since++;
                var (px, py) = path[i - 1];
                var (cx, cy) = path[i];
                var (nx, ny) = path[i + 1];
                bool turn = Math.Sign(cx - px) != Math.Sign(nx - cx) || Math.Sign(cy - py) != Math.Sign(ny - cy);
                // 拐弯只在走了一段之后才记,不然台阶路线每格都是拐弯
                if (since >= spacingCells || (turn && since >= spacingCells / 2))
                {
                    // 没同步的格(联机远处)也放:不放的话整片没同步的区域只剩终点一个航点,A* 沿地表找的路线丢了,拉成一条往地下钻的直线(11-17)
                    bool unknownCell = grid[cx, cy].Unknown > 0;
                    if (grid[cx, cy].Stand == 0 && !unknownCell) continue;   // 悬空/水面/要挖穿的格:等下一个有地的
                    if (onRope[i + 1]) continue;              // 下一步就抓绳:抓绳的地方自己放航点
                    points.Add(unknownCell ? new TilePos(grid.X0 + cx * CoarseGrid.Cell + 1, grid.Y0 + cy * CoarseGrid.Cell + CoarseGrid.Cell - 1) : grid.Spot(cx, cy));
                    if (unknownCell && !grid.Underground(cx, cy, surfaceRow)) hint.Add(points.Count - 1);
                    since = 0;
                }
            }
            // 离目标太近的最后一个航点没意义,目标本身就是最后一段。滑绳的起点不能删
            if (points.Count > 0 && !rides.ContainsKey(points.Count - 1) && !floatAt.ContainsKey(points.Count - 2))
            {
                var last = points[points.Count - 1];
                if (Math.Abs(last.X - goal.X) + Math.Abs(last.Y - goal.Y) < spacingTiles / 2) { points.RemoveAt(points.Count - 1); hint.Remove(points.Count); }
            }
            points.Add(goal);
            return (points, rides, floatAt, hint);
        }

        // path[i..j] 全是挂在绳上的状态:哪一行抓、哪一行松、从哪边进出
        static RopeRun MakeRun(CoarseGrid grid, List<(int cx, int cy)> path, int i, int j)
        {
            var (ex, ey) = path[i];
            var (xx, xy) = path[j];
            int col = grid[ex, ey].RopeCol;
            bool entryEnd = grid.RopeEnd(ex, ey), exitEnd = grid.RopeEnd(xx, xy);
            bool down = xy >= ey;
            // 绳的一头:绳顶那头取第一行,井底那头取最后一行。半路:进的那格最下面一行(从井外的站位开口进来)
            int entryRow = entryEnd ? (grid.RopeTopEnd(ex, ey) ? grid.RopeFirstRow(ex, ey) : grid.RopeLastRow(ex, ey)) : grid.RopeLastRow(ex, ey);
            // 往下滑的停在这格最下面一行(到井底就是绳尾),往上爬的停在最上面一行(到井口就是绳顶)
            int exitRow = down ? grid.RopeLastRow(xx, xy) : grid.RopeFirstRow(xx, xy);
            int entrySide = 0, exitSide = 0;
            if (!entryEnd)
            {
                int k = i - 1;
                while (k >= 0 && path[k] == path[i]) k--;
                entrySide = k >= 0 ? Math.Sign(path[k].cx - ex) : 1;
                if (entrySide == 0) entrySide = 1;
            }
            if (!exitEnd)
            {
                int k = j + 1;
                while (k < path.Count && path[k] == path[j]) k++;
                exitSide = k < path.Count ? Math.Sign(path[k].cx - xx) : 1;
                if (exitSide == 0) exitSide = 1;
            }
            return new RopeRun(col, entryRow, exitRow, entrySide, exitSide);
        }

        // 测试用:一个字符一个粗格。'.' 全空 '#' 全实 '+' 只剩 2 格空气 'X' 实心且挖不动 '~' 大半是水 'w' 沾一点水 'L' 岩浆 '?' 未同步
        // 脚下有没有地按下一行的字符算:下面是实心('#' 'X' '+')的空气格才算能站;最底一行当作有地
        public static CoarseGrid FromAscii(int x0, int y0, params string[] rows)
        {
            int cols = rows[0].Length;
            var cells = new CoarseCell[cols * rows.Length];
            for (int cy = 0; cy < rows.Length; cy++)
            {
                if (rows[cy].Length != cols) throw new ArgumentException("行长不一致");
                for (int cx = 0; cx < cols; cx++)
                {
                    char below = cy + 1 < rows.Length ? rows[cy + 1][cx] : '#';
                    byte floor = below is '#' or 'X' or '+' ? (byte)4 : (byte)0;
                    cells[cy * cols + cx] = rows[cy][cx] switch
                    {
                        '.' => CoarseCell.AllAir with { Stand = floor },
                        '#' => CoarseCell.AllSolid,
                        '+' => new CoarseCell(2, 14, 0, 0, 0, 0, 14, 2),
                        'X' => new CoarseCell(0, 16, 0, 0, 0, 16),
                        '~' => new CoarseCell(16, 0, 16, 0, 0, 0, 14),
                        'w' => new CoarseCell(16, 0, 3, 0, 0, 0, 14, floor),
                        'L' => new CoarseCell(16, 0, 0, 16, 0, 0, 14),
                        'x' => new CoarseCell(16, 0, 0, 0, 0, 0, CoarseCell.NoSpot, 0, 16),   // 一整格地牢裂砖
                        // 竖井挂绳的格:3 列空(绳在中间那列)+ 1 列井壁,四行都能爬。'r' 一样,只是井壁外有岩浆
                        'R' => new CoarseCell(12, 4, 0, 0, 0, 0, 13, 0, 0, 4, x0 + cx * CoarseGrid.Cell + 1),
                        'r' => new CoarseCell(12, 4, 0, 4, 0, 0, 13, 0, 0, 4, x0 + cx * CoarseGrid.Cell + 1),

                        '?' => CoarseCell.AllUnknown,
                        var ch => throw new ArgumentException("未知字符 " + ch)
                    };
                }
            }
            // 绳的两头:上/下那格不是同一根绳
            for (int cy = 0; cy < rows.Length; cy++)
                for (int cx = 0; cx < cols; cx++)
                {
                    var c = cells[cy * cols + cx];
                    if (c.Rope == 0) continue;
                    bool up = cy > 0 && cells[(cy - 1) * cols + cx].Rope > 0;
                    bool dn = cy + 1 < rows.Length && cells[(cy + 1) * cols + cx].Rope > 0;
                    if (!up || !dn) cells[cy * cols + cx] = c with { RopeEnd = true };
                }
            return new CoarseGrid(x0, y0, cols, rows.Length, cells);
        }

        // 调试/测试用:把走廊画成字符图。'.' 有地的空格 ' ' 悬空 '#' 实 '+' 窄缝 '~' 水 'L' 岩浆 '?' 未知 '*' 路线 'S' 起 'G' 终
        public static string Render(CoarseGrid grid, CorridorResult result, TilePos start, TilePos goal)
        {
            var map = new char[grid.Rows, grid.Cols];
            for (int cy = 0; cy < grid.Rows; cy++)
                for (int cx = 0; cx < grid.Cols; cx++)
                {
                    var c = grid[cx, cy];
                    map[cy, cx] = c.Rope > 0 ? '|' : c.Unknown > 0 ? '?' : c.Lava > 0 ? 'L' : c.Water >= WaterBlockTiles ? '~' : c.Air == 0 ? '#' : c.Air < 6 ? '+' : IsSky(c) ? ' ' : '.';
                }
            if (result != null)
                for (int i = 0; i < result.CellPath.Count; i++)
                {
                    var (cx, cy) = result.CellPath[i];
                    map[cy, cx] = i < result.OnRope.Count && result.OnRope[i] ? '$' : '*';
                }
            var (sx, sy) = grid.CellOf(start); var (gx, gy) = grid.CellOf(goal);
            if (grid.Contains(sx, sy)) map[sy, sx] = 'S';
            if (grid.Contains(gx, gy)) map[gy, gx] = 'G';
            var sb = new System.Text.StringBuilder();
            for (int cy = 0; cy < grid.Rows; cy++)
            {
                for (int cx = 0; cx < grid.Cols; cx++) sb.Append(map[cy, cx]);
                sb.Append('\n');
            }
            return sb.ToString();
        }
    }
}
