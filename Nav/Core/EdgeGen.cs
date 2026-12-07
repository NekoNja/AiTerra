using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AiTerra.Nav.Core
{
    // 动作边生成。硬约束的写法是“这条边不生成”:超 20 格、库存不够、越出边界的动作根本不进图,
    // 不靠高代价劝退。每条边自带前置条件和后置条件,执行时对照真实世界重新验收。

    public enum EdgeKind : byte
    {
        Walk, StepUp, Jump, Fall, Drop,
        RopeGrab, RopeClimb, RopeExit, RopeDown, RopeUp,
        Bridge, PlaceJump, PillarUp,
        MineForward, MineStairUp, MineDown, MineTarget, MineUp,
        Grapple   // 钩爪上台子,见 GrappleSim。放最后,前面的值不变
    }

    public readonly record struct CellExpect(TilePos Tile, NavCellFlags MustHaveAny, NavCellFlags MustNotHave)
    {
        public bool Holds(in GridOverlay world)
        {
            var cell = world[Tile.X, Tile.Y];
            return (MustHaveAny == NavCellFlags.None || cell.Has(MustHaveAny)) && !cell.Has(MustNotHave);
        }
    }

    public enum EditKind : byte
    {
        Place,       // 用物品放置,要过放置规则
        ExtendRope,  // 接在已有绳上。对着绳点,原版只往下端接,不受手长限制;往上接要够得着,执行时边爬边放
        Clear        // 挖掉或砍掉
    }

    // 一步施工。Stance 是做这一步时的碰撞箱,执行前要用它重新验证
    public readonly record struct TileEdit(
        TilePos Tile,
        NavCell Cell,
        EditKind Kind = EditKind.Place,
        PlaceKind Place = PlaceKind.Platform,
        PxBox Stance = default);

    // 边内身体竖直经过的一段。Col 在地面时是碰撞箱左列,在绳上时是绳所在列。
    // Falling 是自由下落:半路有能落脚的地方,人就停在那里,到不了 ToFeet
    public readonly record struct BodySweep(int Col, int FromFeet, int ToFeet, bool OnRope = false, bool Falling = false)
    {
        public bool IsClear(in GridOverlay world, int cols, int rows)
        {
            int step = FromFeet <= ToFeet ? 1 : -1;
            for (int feet = FromFeet; ; feet += step)
            {
                if (!RowClear(world, feet, cols, rows)) return false;
                if (feet == ToFeet) return true;
                if (Falling && world.CanStand(Col, feet, cols, rows)) return false;
            }
        }

        // 挂绳时身体在绳左边或右边都行,有一边过得去就算
        bool RowClear(in GridOverlay world, int feet, int cols, int rows)
        {
            if (!OnRope) return (world.BodyFlags(Col, feet, cols, rows) & GridOverlay.PathForbidden) == 0;
            return (world.BodyFlags(Col - cols + 1, feet, cols, rows) & GridOverlay.RopeBlocking) == 0
                || (world.BodyFlags(Col, feet, cols, rows) & GridOverlay.RopeBlocking) == 0;
        }
    }

    // 什么能清掉,规划和执行前验证用同一份
    public static class TileRules
    {
        const NavCellFlags NoMining = NavCellFlags.Unknown | NavCellFlags.Unbreakable | NavCellFlags.Door
            | NavCellFlags.Furniture | NavCellFlags.Hazard | NavCellFlags.Lava;

        // CanClear 为什么不行(只给日志,NavEdge.WhyNot 用;口径和 CanClear 一行一行对应)
        public static string WhyNotClear(in GridOverlay world, TilePos tile, NavProfile profile)
        {
            var cell = world[tile.X, tile.Y];
            if (!cell.Has(NavCellFlags.Occupied | NavCellFlags.Solid)) return "空格没东西可清";
            var forbid = cell.Has(NavCellFlags.Spike | NavCellFlags.Web) ? NoMining & ~NavCellFlags.Hazard : NoMining;
            if (cell.Has(forbid)) return $"不许挖的格({cell.Flags & forbid})";
            if (NextToLava(world, tile)) return "挨着岩浆";
            if (NoWetDig && !profile.WetDig && WetOrNextToWater(world, tile)) return "贴着水";
            if (cell.Has(NavCellFlags.Built) && !profile.DigBuilt) return "玩家盖的";
            if (cell.Has(NavCellFlags.Axe)) return profile.AxePower > 0 ? "" : "要斧头";
            return cell.Has(NavCellFlags.Cut) || profile.PickPower > 0 ? "" : "没镐";
        }

        public static bool CanClear(in GridOverlay world, TilePos tile, NavProfile profile)
        {
            var cell = world[tile.X, tile.Y];
            if (!cell.Has(NavCellFlags.Occupied | NavCellFlags.Solid)) return false;   // 空格没东西可清
            // 刺照挖:绕不开就挖穿(1104 地牢刺坑、刺地板全是 no_route)。蜘蛛网一镐就没,也照挖。地雷、压力板还是不碰
            var forbid = cell.Has(NavCellFlags.Spike | NavCellFlags.Web) ? NoMining & ~NavCellFlags.Hazard : NoMining;
            if (cell.Has(forbid) || NextToLava(world, tile)) return false;
            if (NoWetDig && !profile.WetDig && WetOrNextToWater(world, tile)) return false;
            if (cell.Has(NavCellFlags.Built) && !profile.DigBuilt) return false;
            if (cell.Has(NavCellFlags.Axe)) return profile.AxePower > 0;
            return cell.Has(NavCellFlags.Cut) || profile.PickPower > 0;
        }

        // 【水里、贴着水的格不挖】(11-22 主播:"路线上的水只要不涉及到水里挖掘的部分,大部分情况不会淹死,就可以无视")。
        // 下水模式默认开以后,路线可以贴水走、穿过水,但挖水里的格人就泡在水里干活、挖贴着水的格会把水放进隧道,都不做。
        // 格子本身有水(实心格里藏着的水也算)或者上下左右紧挨着水。只管寻路规划/执行要清的格;排水、直通车这些自己的挖法不走这里
        public static bool NoWetDig = true;
        // 一两格的小水洼不算(挖开漏一点水不碍事,老回归"蜂蜜:贴着一格水的墙照挖"):周围 5x5 里水不少于 4 格才算
        static bool WetOrNextToWater(in GridOverlay w, TilePos t)
        {
            bool touch = w[t.X, t.Y].Has(NavCellFlags.Water) || w[t.X - 1, t.Y].Has(NavCellFlags.Water) || w[t.X + 1, t.Y].Has(NavCellFlags.Water)
                || w[t.X, t.Y - 1].Has(NavCellFlags.Water) || w[t.X, t.Y + 1].Has(NavCellFlags.Water);
            if (!touch) return false;
            int n = 0;
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                    if (w[t.X + dx, t.Y + dy].Has(NavCellFlags.Water) && ++n >= 4) return true;
            return false;
        }

        // 挖开后岩浆会流过来。V1 只做干地,紧贴岩浆的格不动。
        // 免疫时岩浆格是 Wade 不是 Lava,流过来也烫不着,照挖
        static bool NextToLava(in GridOverlay w, TilePos t) =>
            w[t.X - 1, t.Y].Has(NavCellFlags.Lava) || w[t.X + 1, t.Y].Has(NavCellFlags.Lava)
            || w[t.X, t.Y - 1].Has(NavCellFlags.Lava) || w[t.X, t.Y + 1].Has(NavCellFlags.Lava);

        // 绳放不进岩浆,免疫也一样
        const NavCellFlags AnyLava = NavCellFlags.Lava | NavCellFlags.Wade;

        public static bool CanExtendRope(in GridOverlay world, TilePos tile)
        {
            if (world[tile.X, tile.Y].Has(NavCellFlags.Occupied | NavCellFlags.Unknown | AnyLava)) return false;
            return !world[tile.X, tile.Y + 1].Has(AnyLava);
        }
    }

    public sealed record Postcondition(AnchorPose Pose, CellExpect[] Tiles)
    {
        public bool TilesHold(in GridOverlay world)
        {
            foreach (var expect in Tiles)
                if (!expect.Holds(world)) return false;
            return true;
        }
    }

    public sealed class NavEdge
    {
        static readonly IPlacementRules DefaultRules = new ProvisionalPlacementRules();

        public EdgeKind Kind { get; init; }
        public AnchorPose From { get; init; }
        public AnchorPose To { get; init; }
        public int Ticks { get; init; }                  // 总耗时,含挖掘
        public ResourceVector Consumption { get; init; }
        public CostEvent[] Events { get; init; }
        public TileEdit[] Edits { get; init; }           // 按施工顺序
        public int PlaceItem { get; init; }              // 施工用的物品,一条边只用一种
        public int[] FeetRows { get; init; }             // 边内依次经过的行,给绕行惩罚用
        public int MinY { get; init; }
        public int MaxY { get; init; }
        public int TilesCleared { get; init; }
        public JumpPrim Jump { get; init; }              // 非跳跃边为 null
        public GrapplePlan Grapple { get; init; }        // 钩爪边的按键和落点,别的边为 null
        public int JumpCol { get; init; }                // 跳跃轨迹的原点列,从绳上起跳时和 From 不同
        public CellExpect[] Require { get; init; }       // 施工前世界要满足的条件
        public BodySweep[] Sweeps { get; init; } = Array.Empty<BodySweep>();  // 施工后身体要经过的路
        public Postcondition Post { get; init; }
        public AnchorPose? Fallback { get; init; }       // 失败时能回到的安全姿态
        public int BodyCols { get; init; }
        public int BodyRows { get; init; }

        public GridOverlay Apply(in GridOverlay world)
        {
            var after = world;
            foreach (var edit in Edits)
                after = after.With(edit.Tile.X, edit.Tile.Y, edit.Cell);
            return after;
        }

        // 判定成立时给出这次判定读过的所有格。判定是确定性的,这些格都没变结果就不会变,
        // 所以依赖集是跑出来的,不是列出来的,放置规则换成实测版本也不用跟着改。
        // 集合和世界绑定:其中一格变了要重判一次,成立就换用新的集合。不成立时返回空,这条边该重规划了
        public bool PreconditionsHold(in GridOverlay world, ResourceVector remaining, out TilePos[] readSet,
            NavProfile profile = null, IPlacementRules rules = null)
        {
            var reads = new HashSet<TilePos>();
            if (!PreconditionsHold(world.Recording(reads), remaining, profile, rules))
            {
                readSet = Array.Empty<TilePos>();
                return false;
            }
            readSet = new TilePos[reads.Count];
            reads.CopyTo(readSet);
            return true;
        }

        // 执行前对照真实世界再判一次。施工按顺序逐步验证,每一步都看前一步之后的世界,
        // 不能先把结果写进去再检查,否则挖不动的格和放不下的格都能“变”出来
        public bool PreconditionsHold(in GridOverlay world, ResourceVector remaining,
            NavProfile profile = null, IPlacementRules rules = null)
        {
            profile ??= new NavProfile();
            rules ??= DefaultRules;

            if (!remaining.Covers(Consumption) || !PoseHolds(world, From, profile)) return false;
            foreach (var expect in Require)
                if (!expect.Holds(world)) return false;

            var step = world;
            foreach (var edit in Edits)
            {
                if (!EditAllowed(edit, step, profile, rules) && !AlreadyCleared(edit, step)) return false;
                step = step.With(edit.Tile.X, edit.Tile.Y, edit.Cell);
            }

            if (Jump != null && !Jump.Fits(step, JumpCol, From.Tile.Y)) return false;
            if (Grapple != null && !GrappleSim.Replays(world, Grapple, step)) return false;   // 挂着挖的边:挖之前的地图上钩和拉,挖完的地图上接着拉和松手
            if (Jump != null && From.Kind == PoseKind.Ground
                && Jump.StartDropPx != JumpTable.DropAt(step, From.Tile.X, From.Tile.Y, BodyCols)) return false;
            foreach (var sweep in Sweeps)
                if (!sweep.IsClear(step, BodyCols, BodyRows)) return false;
            if (To.Kind != PoseKind.Ground) return PoseHolds(step, To, profile);
            return EndHolds(step);
        }

        // 贴地走过去的边:终点身子里的水上漂液面不挡(和 EdgeGen.StandableWading 生成时一致,11-28 G3)
        bool WadesToEnd => Kind is EdgeKind.StepUp or EdgeKind.MineStairUp or EdgeKind.MineForward;

        bool EndHolds(in GridOverlay step) =>
            Kind == EdgeKind.Walk ? step.Walkable(To.Tile.X, To.Tile.Y, BodyCols, BodyRows)
            : WadesToEnd ? step.StandableWading(To.Tile.X, To.Tile.Y, BodyCols, BodyRows)
            : step.Standable(To.Tile.X, To.Tile.Y, BodyCols, BodyRows);

        // 【要挖的格已经空了 = 这一步已经做完】(11-23 寻路校准实跑,MasterTest 题 1 (2529,1362) 每次必现):
        // 规划时 (2531..2532,1361) 是一个跨两格的物件(碎石堆这类),规划当两格各挖一次;前一条 MineForward 挖了 2531 那半,
        // 整个物件碎掉,2532 也空了。下一条 MineStairUp 复核时 CanClear 见"空格没东西可清"返回 false,前置不成立、重规划。
        // 执行端本来就把已空的格当挖完(EdgeExec.Finished),这里跟它一致:Clear 的格已经没有东西就放行
        // 只认"纯空气"(除了背景墙什么都没有):变成水/岩浆/未知/危险的格照旧判失败,规划器碰到它们也不会出这条边
        // (闭环测试"前置不比生成宽松");MineTarget 挖的就是目标那格,目标没了不算做完
        bool AlreadyCleared(in TileEdit edit, in GridOverlay world) =>
            edit.Kind == EditKind.Clear && Kind != EdgeKind.MineTarget
            && (world[edit.Tile.X, edit.Tile.Y].Flags & ~NavCellFlags.Wall) == NavCellFlags.None;

        // 【前置不成立到底是哪一项】(11-23 寻路校准实跑:MasterTest 题 1 每次都在同一级挖楼梯报"前置不成立",日志看不出原因)。
        // 照 PreconditionsHold 的顺序再走一遍,返回第一项没过的检查和相关格子;只给日志用,不影响判断
        public string WhyNot(in GridOverlay world, ResourceVector remaining, NavProfile profile = null, IPlacementRules rules = null)
        {
            profile ??= new NavProfile();
            rules ??= DefaultRules;
            if (!remaining.Covers(Consumption)) return "材料不够";
            if (!PoseHolds(world, From, profile)) return $"起点站不住 From=({From.Tile.X},{From.Tile.Y}) {BodyCells(world, From.Tile)}";
            foreach (var expect in Require)
                if (!expect.Holds(world)) return $"要求({expect.Tile.X},{expect.Tile.Y})有{expect.MustHaveAny}没{expect.MustNotHave},实际 {world[expect.Tile.X, expect.Tile.Y].Flags}";
            var step = world;
            foreach (var edit in Edits)
            {
                if (!EditAllowed(edit, step, profile, rules) && !AlreadyCleared(edit, step))
                {
                    var c = step[edit.Tile.X, edit.Tile.Y];
                    string why = edit.Kind == EditKind.Clear
                        ? (!TileRules.CanClear(step, edit.Tile, profile) ? "挖不了:" + TileRules.WhyNotClear(step, edit.Tile, profile) : $"够不着(站位 {edit.Stance})")
                        : "放不下";
                    return $"施工 {edit.Kind}({edit.Tile.X},{edit.Tile.Y}) {why},格子 {c.Flags}";
                }
                step = step.With(edit.Tile.X, edit.Tile.Y, edit.Cell);
            }
            if (Jump != null && !Jump.Fits(step, JumpCol, From.Tile.Y)) return "跳跃轨迹撞了";
            if (Grapple != null && !GrappleSim.Replays(world, Grapple, step)) return "钩爪仿真对不上";
            if (Jump != null && From.Kind == PoseKind.Ground && Jump.StartDropPx != JumpTable.DropAt(step, From.Tile.X, From.Tile.Y, BodyCols))
                return $"起跳脚下半砖/斜坡变了 计划{Jump.StartDropPx} 现在{JumpTable.DropAt(step, From.Tile.X, From.Tile.Y, BodyCols)}";
            foreach (var sweep in Sweeps)
                if (!sweep.IsClear(step, BodyCols, BodyRows)) return $"身体扫过的地方不空 {sweep}";
            if (To.Kind != PoseKind.Ground) return PoseHolds(step, To, profile) ? "" : $"终点挂不住 To=({To.Tile.X},{To.Tile.Y})";
            return EndHolds(step) ? "" : $"施工后终点站不住 To=({To.Tile.X},{To.Tile.Y}) {BodyCells(step, To.Tile)}";
        }

        // 站位那一圈格子(身体 + 脚下一行),给日志看
        string BodyCells(in GridOverlay w, TilePos t)
        {
            var sb = new System.Text.StringBuilder();
            for (int y = t.Y - BodyRows + 1; y <= t.Y + 1; y++)
            {
                sb.Append('[');
                for (int x = t.X; x < t.X + BodyCols; x++) sb.Append(x > t.X ? "|" : "").Append(w[x, y].Flags);
                sb.Append(']');
            }
            return sb.ToString();
        }

        bool PoseHolds(in GridOverlay world, AnchorPose pose, NavProfile profile) => pose.Kind == PoseKind.Ground
            ? world.CanOccupy(pose.Tile.X, pose.Tile.Y, BodyCols, BodyRows)
            : world[pose.Tile.X, pose.Tile.Y - BodyRows].Has(NavCellFlags.Rope)
                && (world.FlagsIn(pose.BodyBox(profile)) & GridOverlay.RopeBlocking) == 0;

        static bool EditAllowed(in TileEdit edit, in GridOverlay world, NavProfile profile, IPlacementRules rules) => edit.Kind switch
        {
            EditKind.Clear => TileRules.CanClear(world, edit.Tile, profile)
                && TileReach.InRange(edit.Stance, edit.Tile, profile.TileRangeX, profile.TileRangeY),
            EditKind.ExtendRope => TileRules.CanExtendRope(world, edit.Tile),
            _ => rules.Check(new PlacementQuery(edit.Place, edit.Tile, edit.Stance), world, profile) == PlacementVerdict.Ready
        };

    }

    public enum PlaceKind : byte { Platform, SolidBlock, Rope }

    public enum PlacementVerdict : byte
    {
        Ready,
        AlreadySatisfied,
        NeedClear,
        NeedSupport,
        NeedReposition,
        NeedWait,
        Forbidden,
        Unknown
    }

    public readonly record struct PlacementQuery(PlaceKind Kind, TilePos Target, PxBox Stance, int TileBoost = 0);

    public interface IPlacementRules
    {
        PlacementVerdict Check(in PlacementQuery query, in GridOverlay world, NavProfile profile);
    }

    // 寻路不许放块的区域。Game 侧设(地狱直通车的井,11-05 主播要求"竖井保护":寻路别往井里放块,
    // 井里多一块就挡住绳、续挖时人也挪不到绳上)。规划器每放一块都问,所以只做矩形比较,不碰世界
    public static class NoPlaceZones
    {
        public static int Left = int.MaxValue, Right = int.MinValue, Top = int.MaxValue;

        public static void Set(int left, int right, int top) { Left = left; Right = right; Top = top; }
        public static void Clear() { Left = int.MaxValue; Right = int.MinValue; Top = int.MaxValue; }

        public static bool Contains(int x, int y) => x >= Left && x <= Right && y >= Top;
    }

    public static class TileReach
    {
        // 公式同 Core/Reach.cs 的 Box。rangeX/rangeY 已含 tileBoost 和 blockRange
        public static bool InRange(in PxBox body, TilePos tile, int rangeX, int rangeY) =>
            body.Left / NavUnits.TilePx - rangeX <= tile.X
            && body.Right / NavUnits.TilePx + rangeX - 1f >= tile.X
            && body.Top / NavUnits.TilePx - rangeY <= tile.Y
            && body.Bottom / NavUnits.TilePx + rangeY - 2f >= tile.Y;

        public static bool CanInteract(in PxBox body, TilePos tile, int rangeX, int rangeY)
        {
            int centerX = (int)((body.Left + body.Width * 0.5) / NavUnits.TilePx);
            int centerY = (int)((body.Top + body.Height * 0.5) / NavUnits.TilePx);
            return centerX >= tile.X - rangeX && centerX <= tile.X + rangeX + 1
                && centerY >= tile.Y - rangeY && centerY <= tile.Y + rangeY + 1;
        }
    }

    // 暂行放置规则。1.3.5.3 看四邻的墙,本机 MazeWand 看本格的墙,平台又是 3×3 邻域,三处互相矛盾。
    // 在实测矩阵跑完之前取它们的交集:宁可少放,不把放不下的格判成能放。
    // 【1.4.4待核实】整个类都要按实测结果替换
    public sealed class ProvisionalPlacementRules : IPlacementRules
    {
        public PlacementVerdict Check(in PlacementQuery query, in GridOverlay world, NavProfile profile)
        {
            int x = query.Target.X, y = query.Target.Y;
            if (NoPlaceZones.Contains(x, y)) return PlacementVerdict.Forbidden;   // 地狱直通车的井里不放块
            var cell = world[x, y];
            if (cell.Has(NavCellFlags.Unknown)) return PlacementVerdict.Unknown;

            int boost = query.TileBoost + profile.BlockRange;
            if (!TileReach.InRange(query.Stance, query.Target, profile.TileRangeX + boost, profile.TileRangeY + boost))
                return PlacementVerdict.NeedReposition;

            // 【薄冰换实心块】(11-23 主播:"希望角色能够去放置或者替换方块来防止从薄冰上掉下去")。原版换块(Player.TileReplacementEnabled,
            // 建造开关默认开):拿着实心块对着实心、非多格物件的方块用,直接换掉(WorldGen.WouldTileReplacementWork);薄冰 162 符合,任何镐都挖得动。
            // 换完那格不再是薄冰,落上去不会砸碎(Player.CheckIceBreak 只认 162)。见 EdgeGen.IceSwapJumps
            if (query.Kind == PlaceKind.SolidBlock && cell.Has(NavCellFlags.ThinIce) && cell.Has(NavCellFlags.Solid))
                return PlacementVerdict.Ready;

            bool wanted = query.Kind == PlaceKind.Rope
                ? cell.Has(NavCellFlags.Rope)
                : cell.IsSupport;
            if (wanted) return PlacementVerdict.AlreadySatisfied;
            // 免疫只管人不烫,原版照样不让往岩浆格里放实心块(CheckLavaBlocking)
            if (cell.Has(NavCellFlags.Lava | NavCellFlags.Wade)) return PlacementVerdict.Forbidden;

            if (cell.Has(NavCellFlags.Occupied))
            {
                if (cell.Has(NavCellFlags.Hazard | NavCellFlags.Door | NavCellFlags.Furniture | NavCellFlags.Unbreakable))
                    return PlacementVerdict.Forbidden;
                if (cell.Has(NavCellFlags.Cut)) return PlacementVerdict.NeedClear;
                if (cell.Has(NavCellFlags.Axe))
                    return profile.AxePower > 0 ? PlacementVerdict.NeedClear : PlacementVerdict.Forbidden;
                return PlacementVerdict.Forbidden;
            }

            if (!HasAnchor(world, x, y)) return PlacementVerdict.NeedSupport;

            // 绳可以进身体所在的格,方块和平台不行
            // 【1.4.4待核实】平台能否和玩家重叠,1.3.5.3 里不能
            if (query.Kind != PlaceKind.Rope && Overlaps(query.Stance, x, y))
                return PlacementVerdict.NeedReposition;
            return PlacementVerdict.Ready;
        }

        static bool HasAnchor(in GridOverlay world, int x, int y)
        {
            bool neighbourWall = false;
            foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
            {
                var near = world[nx, ny];
                if (near.Has(NavCellFlags.Solid | NavCellFlags.PlatTop | NavCellFlags.Rope)) return true;
                neighbourWall |= near.Has(NavCellFlags.Wall);
            }
            return neighbourWall && world[x, y].Has(NavCellFlags.Wall);
        }

        static bool Overlaps(in PxBox box, int x, int y)
        {
            float left = x * NavUnits.TilePx, top = y * NavUnits.TilePx;
            return box.Left < left + NavUnits.TilePx && box.Right > left
                && box.Top < top + NavUnits.TilePx && box.Bottom > top;
        }
    }

    // 允许用来施工的物品白名单
    public sealed record NavMaterials
    {
        // 【1.4.4待核实】ItemID:木平台 94,绳 965,土 2,石 3
        public int PlatformItem { get; init; } = 94;
        public int RopeItem { get; init; } = 965;
        public int[] SolidItems { get; init; } = { 2, 3 };

        // 应急库存,规划时不许动用
        public ResourceVector Reserve { get; init; } = ResourceVector.Empty;
    }

    public sealed record EdgeGenContext
    {
        public required NavProfile Profile { get; init; }
        public required JumpTable Jumps { get; init; }
        public required NavEnvelope Envelope { get; init; }
        public NavMaterials Materials { get; init; } = new();
        public IPlacementRules Placement { get; init; } = new ProvisionalPlacementRules();

        // 设了就只生成朝这个位置前进的施工边,为空时生成全部。
        // 地形修改不同的标签互不支配,施工边一多,状态数按组合爆炸
        public TilePos? BuildToward { get; init; }

        // 这次搜索的目标(Search 填)。飞行边按离它远近挑:洞里能落脚的地方太多,一次展开几百条飞行边,分支数爆炸(11-07 洞穴 12 秒超时)
        public TilePos? Target { get; init; }
        public int StairDirection { get; init; } = 1;

        // MineTile 的目标格。站在够得着的地方就能挖,不必是身体要过的路
        public TilePos? MineTarget { get; init; }
    }

    // 一个实例只给一次搜索用,内部有复用的缓冲区,不是线程安全的
    public sealed class EdgeGen
    {
        // 【1.4.4待核实】以下耗时是规划初值,上线后用实测校准
        const int StepUpTicks = 7;
        const int GrabTicks = 8;
        const int ExitTicks = 8;
        const int DropExtraTicks = 4;
        const int PlaceTicks = 10;
        const int RopePlaceTicks = 8;
        const int RopeBuildClimbTicks = 5;
        // 11-15 主播:"为什么不用绳子"——去 336 行高的空岛,200 行的上限出不了绳边,只能垫 138 格柱子。放绳每行约 5 帧,垫柱子约 56 帧
        const int MaxRopeRows = 400;
        const int PillarJumpTicks = 56;
        const int PlacedMineTicks = 30;
        // 【按 11-08 直播实测校准】Bridge 计划 13t、实际 24~25t(铺一格要停下来挥、等平台出现);
        // MineForward 计划 21t、实际 38t(挖一列三格要来回瞄)。低估一倍时规划总觉得架桥、挖隧道便宜,
        // 有翅膀也在湖上铺 72~86 格平台、从水坑底下挖过去(#1390/#1394/#496)
        const int BridgeOverheadTicks = 11;
        const int MineForwardOverheadTicks = 17;

        // 头顶的沙子超过这么多行就不从下面掏了,塌下来人会被埋
        const int MaxCollapseRows = 40;

        // 核对过 Player.WaterCollision:水里每帧只走速度的一半
        const int WaterSlowdown = 2;

        // 爬绳加速度,核对过 tModLoader 2026.8 的 Player.Update:上行 0.2 到 3、0.02 到 8;
        // 下行 0.2 到 3、0.1 到 maxFallSpeed
        const float RopeUpMaxSpeed = 8f;
        const float RopeDownMaxSpeed = 10f;

        const NavCellFlags BodyAvoid = GridOverlay.PathForbidden;

        const NavCellFlags KeptWhenCleared = NavCellFlags.Wall | NavCellFlags.Water | NavCellFlags.Lava | NavCellFlags.Wade | NavCellFlags.Honey;

        readonly EdgeGenContext _ctx;
        readonly NavProfile _profile;
        readonly int _cols;
        readonly int _rows;
        readonly int _walkTicks;
        readonly Dictionary<long, ResourceVector> _consumption = new();
        readonly Draft _draft = new();
        readonly CostEvent[] _walkEvents;
        readonly CostEvent[] _stepEvents;
        readonly CostEvent[] _wetWalkEvents;
        readonly CostEvent[] _wetStepEvents;
        readonly CostEvent[] _grabEvents;
        static readonly CellExpect[] NoExpect = Array.Empty<CellExpect>();
        static readonly TileEdit[] NoEdits = Array.Empty<TileEdit>();

        // 有合法的施工边因为 BuildToward 被跳过。这时搜索穷尽不能当不可达证明
        public bool SkippedBuildEdges { get; private set; }

        // 有边因为越出边界没生成。没碰到边界时,放宽边界再搜也是同样的结果
        public bool HitEnvelope { get; private set; }

        // 有动作走到未知格才停下。这时搜索穷尽只说明已知部分走不通,不能当不可达证明
        public bool SawUnknown { get; private set; }

        public EdgeGen(EdgeGenContext context)
        {
            _ctx = context ?? throw new ArgumentNullException(nameof(context));
            _profile = context.Profile;
            _cols = _profile.BodyCols;
            _rows = _profile.BodyRows;
            // 【四舍五入,不往上取整】(11-14 主播:平路上"跳过头再回头走回来再往前跳")。跑速 3.9 时 16/3.9=4.1,
            // 往上取整成 5,一格多算两成:平路走 38 格估 190 帧,实际约 156 帧;带往回助跑的平地跳估 173 帧(实际 189)反而更便宜,
            // 规划器每 40 列一个走廊段都选"往回助跑 4 格再跳 38 格",落地冲过航点再倒回来。实测走路每格 4~5 帧
            _walkTicks = Math.Max(1, (int)MathF.Round(NavUnits.TilePx / _profile.GroundSpeed));
            _walkEvents = new[] { new CostEvent(CostEventKind.Ticks, _walkTicks) };
            _stepEvents = new[] { new CostEvent(CostEventKind.Ticks, StepUpTicks) };
            _wetWalkEvents = new[] { new CostEvent(CostEventKind.Ticks, _walkTicks * WaterSlowdown) };
            _wetStepEvents = new[] { new CostEvent(CostEventKind.Ticks, StepUpTicks * WaterSlowdown) };
            _grabEvents = new[] { new CostEvent(CostEventKind.Ticks, GrabTicks), new CostEvent(CostEventKind.ActionStart, 1) };
        }

        // 修改到这么多格以上才建局部缓存:少的时候布隆过滤器基本一次就判"没改过",直接读底图
        public static int PatchMinEdits = 8;
        // 缓存范围(相对站位左列、脚行):跳跃表横向 ±12 列再加助跑 4 列和身宽,纵向最高点到落点下面一行
        const int PatchLeft = 20, PatchRight = 21, PatchUp = 16, PatchDown = 14;

        public void Expand(AnchorPose pose, in GridOverlay world, ResourceVector remaining, List<NavEdge> output)
        {
            var w = world.Edits.Count >= PatchMinEdits
                ? world.Patched(pose.Tile.X - PatchLeft, pose.Tile.Y - PatchUp, PatchLeft + PatchRight + 1, PatchUp + PatchDown + 1)
                : world;
            if (pose.Kind == PoseKind.Ground) ExpandGround(pose, w, remaining, output);
            else
            {
                long t = NavProfiler.Stamp();
                ExpandRope(pose, w, output);
                NavProfiler.Lap(NavProfiler.Rope, ref t);
            }
        }

        void ExpandGround(AnchorPose from, in GridOverlay w, ResourceVector stock, List<NavEdge> output)
        {
            int x = from.Tile.X, y = from.Tile.Y;
            int first = output.Count;
            long t = NavProfiler.Stamp();
            foreach (int dir in new[] { -1, 1 })
            {
                Walk(from, w, x, y, dir, output); NavProfiler.Lap(NavProfiler.Walk, ref t);
                GapWalk(from, w, x, y, dir, output); NavProfiler.Lap(NavProfiler.Walk, ref t);
                StepUp(from, w, x, y, dir, output); NavProfiler.Lap(NavProfiler.StepUp, ref t);
                FallOff(from, w, x, y, dir, output); NavProfiler.Lap(NavProfiler.FallOff, ref t);
                Bridge(from, w, stock, x, y, dir, output); NavProfiler.Lap(NavProfiler.Bridge, ref t);
                MineForward(from, w, x, y, dir, output); NavProfiler.Lap(NavProfiler.MineForward, ref t);
                MineStairUp(from, w, x, y, dir, output); NavProfiler.Lap(NavProfiler.MineStairUp, ref t);
                RopeDown(from, w, stock, x, y, dir, output); NavProfiler.Lap(NavProfiler.RopeDown, ref t);
            }
            Jumps(from, w, x, y, output);
            // 带速起跳(11-23):搜索估出来人跑到这里横速够,就再查一张"带着这个速度起跳"的表,只要往跑的方向的轨迹。
            // 脚陷在半砖/斜坡上不查(带速表没有低起跳那份)
            if (MathF.Abs(CarryVx) > 0f && _ctx.Jumps.CarryFor(MathF.Abs(CarryVx) - JumpTable.CarryPlanSlack) is { } carry && JumpTable.DropAt(w, x, y, _cols) == 0)
                Jumps(from, w, x, y, output, carry, Math.Sign(CarryVx));
            // 泡在水里:水下跳跃表(水里物理,整条轨迹在水里)。普通跳跃表把水格当墙,水底除了走只能垫柱子
            if (SwimOn && !_profile.Merman && (w.BodyFlags(x, y, _cols, _rows) & NavCellFlags.Water) != 0) Jumps(from, w, x, y, output, WetTable);
            MineJumpUp(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Jumps, ref t);
            // 钩爪只在这条分支还没挖没搭时生成:钩爪在洞里候选多,有修改时逐格读,挖掘规划一轮 12 秒全耗在上面
            // (11-07 测试存档地牢外金箱,展开 0 就超时)。
            // 飞行 11-09 起有修改也生成:改动外框以外照样位图快查(JumpPrim.ClearOnPatched、GridOverlay.StandableFast)。
            // 以前先挖出窄道的分支整条都不能飞,只能铺桥(主播:"能不搭方块就不搭方块")。改动太多、外框太大时还是不生成,免得逐格读拖慢
            if (FlightsAllowed(w) && (w.Edits.Count == 0 || HeadRoom(w, x, y))) { Flights(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Flights, ref t); }
            if (FlightsAllowed(w)) { MineFly(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Flights, ref t); }
            // 泡在水里:按水里物理游/跳出水面再飞到岸上(JumpTable.SwimConnect)。普通跳跃表把水格当墙,水底一条跳的边都没有
            // 有改动也跑(11-23 地下狩猎雪原湖底小坑:要先在水里挖开两格才游得出去,以前一有改动连接器就不跑,挖完了出不了水,40 趟 Exhausted)。
            // 连接器照旧在底图上模拟(结果按站位缓存),有改动时每条再在改动后的地图上复核一遍(SwimLinks 里)
            if ((_profile.HasWings || _profile.Merman || SwimOn && NearSurface(w, x, y))) { SwimLinks(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Flights, ref t); }
            if (w.Edits.Count == 0) { Grapples(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Grapples, ref t); }
            else if (EditedGrappleOk(w, y)) { Grapples(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Grapples, ref t); }
            // 挂着往墙里挖口子:有改动的分支也生成(一路挖着往上爬,11-23)
            GrappleMines(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Grapples, ref t);
            PlaceJumps(from, w, stock, x, y, output); NavProfiler.Lap(NavProfiler.PlaceJumps, ref t);
            IceSwapJumps(from, w, stock, x, y, output); NavProfiler.Lap(NavProfiler.PlaceJumps, ref t);
            DigJumps(from, w, x, y, output); NavProfiler.Lap(NavProfiler.PlaceJumps, ref t);
            PillarUp(from, w, stock, x, y, output); NavProfiler.Lap(NavProfiler.PillarUp, ref t);
            Drop(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Drop, ref t);
            MineDown(from, w, x, y, output); NavProfiler.Lap(NavProfiler.MineDown, ref t);
            RopeGrab(from, w, x, y, output); NavProfiler.Lap(NavProfiler.RopeGrab, ref t);
            // 这一格要搭方块/平台/绳才走得下去:有翅膀就跑一次局部空中连接器(主播:"只要出现了搭方块才能到的地方,意味着有优化空间")
            if (_profile.HasWings && UsesMaterial(output, first) && HeadRoom(w, x, y)) { AirLinks(from, w, x, y, output); NavProfiler.Lap(NavProfiler.Flights, ref t); }
            RopeDropIn(from, w, x, y, output); NavProfiler.Lap(NavProfiler.RopeDropIn, ref t);
            RopeUp(from, w, stock, x, y, output); NavProfiler.Lap(NavProfiler.RopeUp, ref t);
            RopeDigUp(from, w, stock, x, y, output); NavProfiler.Lap(NavProfiler.RopeUp, ref t);
            MineTarget(from, w, x, y, output); NavProfiler.Lap(NavProfiler.MineTarget, ref t);
        }

        // 挖 MineTile 的目标格。路上顺手挖掉了也算,这里只管站着够得到的情况
        void MineTarget(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            if (_ctx.MineTarget is not { } target) return;
            var cell = w[target.X, target.Y];
            if (cell.Has(NavCellFlags.Unknown)) { SawUnknown = true; return; }
            if (!cell.Has(NavCellFlags.Occupied | NavCellFlags.Solid)) return;

            _draft.Begin(EdgeKind.MineTarget, from, from, w);
            if (!TryClear(target, StanceBox(from, w)) || !Standable(_draft.World, x, y)) return;
            Emit(output);
        }

        // 脚下只有裂砖(没有一列踩着真地面)。掉落时落到这种地方就挖穿接着掉,见 FallThroughCracked。
        // 走路、起跳落点不限:踩塌了掉进陷阱有清陷阱模块兜底(11-05 主播定,取消"不在裂砖上走、不跳上裂砖")
        bool OnCrackedOnly(in GridOverlay w, int x, int y)
        {
            bool cracked = false;
            for (int col = 0; col < _cols; col++)
            {
                var below = w[x + col, y + 1];
                if (below.Has(NavCellFlags.Cracked)) cracked = true;
                else if (below.IsSupport) return false;
            }
            return cracked;
        }

        void Walk(AnchorPose from, in GridOverlay w, int x, int y, int dir, List<NavEdge> output)
        {
            if (!w.Walkable(x + dir, y, _cols, _rows)) return;
            bool wet = Wet(w, x + dir, y);
            EmitSimple(EdgeKind.Walk, from, AnchorPose.OnGround(x + dir, y), wet ? _walkTicks * WaterSlowdown : _walkTicks,
                wet ? _wetWalkEvents : _walkEvents, y, y, output);
        }

        // 免疫时的岩浆和水一样慢:原版岩浆里也走 wet 那套,每帧只走速度的一半
        bool Wet(in GridOverlay w, int x, int y) => (w.BodyFlags(x, y, _cols, _rows) & (NavCellFlags.Water | NavCellFlags.Wade)) != 0;

        // 【头顶低的时候横着走过两格宽的缺口】(11-23 狩猎冰台:左边浅台 (2333,795) 和冰台 (2336,795) 之间隔两格水,
        // 冰台头顶 (2336,791~792) 悬着一根石柱,离站着的头只有 6 像素,干地最低一跳也要升 30 像素,所有跳都撞柱子)。
        // 原版:人 20 像素宽、缺口 32 像素,脚下悬空只走 12 像素,从站着起步也只往下掉十来像素,
        // 前沿顶到对面那格实心时 Collision.StepUp(下落中、台阶不超过 16 像素、头顶三格空)把人抬上去,跟走路一样。
        // 只在跳不过去时出(头顶两行内有实心),免得到处替代跳跃;中间掉下去也得落得住(水里、或不超过摔落上限),
        // 真掉下去执行层 OffRoute 判偏离、重规划。执行就是 WalkExec,连着后面的 Walk 一口气跑过去
        void GapWalk(AnchorPose from, in GridOverlay w, int x, int y, int dir, List<NavEdge> output)
        {
            float overhang = _cols * NavUnits.TilePx - _profile.WidthPx;   // 两边都踩不到的那段路
            if (overhang <= 0f || overhang > 12f) return;
            int mid = x + dir, to = x + 2 * dir;
            if (w.HasSupport(mid, y, _cols) || !w.Walkable(to, y, _cols, _rows)) return;
            if (!w.BodyClear(mid, y, _cols, _rows) || !w.BodyClear(mid, y + 1, _cols, _rows)) return;
            int lead = dir > 0 ? to + _cols - 1 : to;
            var step = w[lead, y + 1];
            if (!step.Has(NavCellFlags.Solid) || step.Has(NavCellFlags.PlatTop) || step.Shape != TileShape.Full) return;
            int c0 = Math.Min(x, to), c1 = Math.Max(x, to) + _cols - 1;
            bool low = false;
            for (int c = c0; c <= c1 && !low; c++)
                for (int r = y - _rows - 1; r <= y - _rows; r++)
                    if (w[c, r].Has(NavCellFlags.Solid) && !w[c, r].Has(NavCellFlags.PlatTop)) { low = true; break; }
            if (!low) return;
            if (!TryScanLanding(w, mid, y, y, stopAtFirstSupport: false, out _)) return;   // 万一掉下去也得落得住
            bool wet = Wet(w, mid, y + 1);
            EmitSimple(EdgeKind.Walk, from, AnchorPose.OnGround(to, y), (wet ? _walkTicks * WaterSlowdown : _walkTicks) * 2 + 6,
                wet ? _wetWalkEvents : _walkEvents, y, y + 1, output,
                new[] { new BodySweep(mid, y, y + 1) });
        }

        // 游戏会自动迈上一格实心台阶。平台没有这个效果,要走 Jump
        void StepUp(AnchorPose from, in GridOverlay w, int x, int y, int dir, List<NavEdge> output)
        {
            if (!CanStepUp(w, x, y, dir)) return;
            int lead = dir > 0 ? x + _cols : x - 1;
            bool wet = Wet(w, x, y);
            EmitSimple(EdgeKind.StepUp, from, AnchorPose.OnGround(x + dir, y - 1), wet ? StepUpTicks * WaterSlowdown : StepUpTicks,
                wet ? _wetStepEvents : _stepEvents, y - 1, y, output,
                new[] { new BodySweep(x, y - 1, y - 1) },
                new[] { new CellExpect(new TilePos(lead, y), NavCellFlags.Solid, NavCellFlags.None) });
        }

        bool CanStepUp(in GridOverlay w, int x, int y, int dir)
        {
            int lead = dir > 0 ? x + _cols : x - 1;
            return StandableWading(w, x + dir, y - 1) && w.BodyClear(x, y - 1, _cols, _rows) && w[lead, y].Has(NavCellFlags.Solid)
                && !SunkInHalfBlock(w, x, y, lead);
        }

        // 站在半砖上脚低半格,整格台阶实际要迈一格半,游戏迈不上去,人贴着墙原地走(1101 卡在 3347,563)
        // 12-01 加地面斜块(◣◢):人站在斜块低的那半边,脚比整格地面低到 12px,往前迈整格台阶也要抬 16px 以上
        // (无刷怪实测 (3113,615) 脚下右边是 ◢ (3114,616)、左边悬空,往右上挖台阶 MineStairUp stuck、再规划 StepUp stepup_blocked)。
        // 前面那级本身是斜块(连着的斜坡)照旧能顺着走上去,不拦
        bool SunkInHalfBlock(in GridOverlay w, int x, int y, int lead)
        {
            var leadCell = w[lead, y];
            if (leadCell.Shape == TileShape.HalfBlock || leadCell.Shape is TileShape.SlopeDownLeft or TileShape.SlopeDownRight) return false;
            bool sunk = false;
            for (int col = 0; col < _cols; col++)
            {
                var below = w[x + col, y + 1];
                bool soft = below.Shape is TileShape.HalfBlock or TileShape.SlopeDownLeft or TileShape.SlopeDownRight;
                if (below.Has(NavCellFlags.Solid) && !soft) return false;
                sunk |= below.Has(NavCellFlags.Solid) && soft;
            }
            return sunk;
        }

        // 走出边缘往下掉。一次下落就是一条边,落地才结束,没法拆成两段绕过上限
        void FallOff(AnchorPose from, in GridOverlay w, int x, int y, int dir, List<NavEdge> output)
        {
            int nx = x + dir;
            if ((w.BodyFlags(nx, y, _cols, _rows) & BodyAvoid) != 0) return;
            // 前面有地面(裂砖也算)就是走路,不是掉。前面悬空:掉下去,落到裂砖上就挖穿接着掉
            if (w.HasSupport(nx, y, _cols)) return;
            FallThroughCracked(from, w, nx, y, output);
        }

        // 一条边最多挖穿几层裂砖。再厚就是裂砖竖井,让 MineDown 一格一格挖
        const int MaxCrackedDigThrough = 24;

        // 走出边缘往下掉,落到真地面为止。路上落到的、垫在脚下的裂砖都算挖掉:裂砖带着速度一踩就塌,
        // 落在上面站不住(1105 跳上悬着的裂砖,塌了掉 54 格)。执行就是 FallExec:落到裂砖上对着脚下挥镐,
        // 塌了接着掉(11-05 主播定:裂砖先挖穿再走)。前面本来就是裂砖地面时,也是从这里走出去挖穿
        void FallThroughCracked(AnchorPose from, in GridOverlay w, int nx, int y, List<NavEdge> output)
        {
            var world = w;
            var dug = new List<(TilePos Tile, NavCell Cell, int Ticks, PxBox Stance)>();
            int land = -1;
            // 【掉进水里】(11-22):原版泡在水里每帧重置摔落起点(Player.Update:wet → fallStart),摔落从最后一行湿的算;
            // 以前一律从起跳行算,深水池/水下竖井(蘑菇湖下面金箱 25 行深)超 20 行就不让掉,只能放绳、垫柱子
            int fallFrom = y, firstWet = -1, lastWet = -1;
            for (int row = y; land < 0; row++)
            {
                if (row > y)
                {
                    if (!FallAllowed(row - fallFrom, world, nx, fallFrom)) return;
                    var body = world.BodyFlags(nx, row, _cols, _rows);
                    if ((body & NavCellFlags.Unknown) != 0) SawUnknown = true;
                    if ((body & BodyAvoid) != 0) return;
                    if (SwimOn && MidWet(world, nx, row)) { fallFrom = row; lastWet = row; if (firstWet < 0) firstWet = row; }
                }
                if (!world.HasSupport(nx, row, _cols)) continue;
                if (!OnCrackedOnly(world, nx, row))
                {
                    // 脚下只有薄冰、落差够砸碎:落不住(见 TryScanLanding)
                    if (OnThinIceOnly(world, nx, row) && _ctx.Jumps.BreaksIceFalling(row - fallFrom, IceWaterDepthPx(world, nx, row))) return;
                    if (!Standable(world, nx, row)) return;
                    land = row;
                    break;
                }
                // 脚下这一层只有裂砖:挖掉,接着往下
                var stance = AnchorPose.OnGround(nx, row).BodyBox(_profile);
                for (int col = 0; col < _cols; col++)
                {
                    var t = new TilePos(nx + col, row + 1);
                    var c = world[t.X, t.Y];
                    if (!c.Has(NavCellFlags.Cracked)) continue;
                    if (!TileRules.CanClear(world, t, _profile)) return;
                    var cleared = new NavCell(c.Flags & KeptWhenCleared, 0, c.LiquidAmount);
                    dug.Add((t, cleared, Math.Max(1, (int)c.MineTicks), stance));
                    world = world.With(t.X, t.Y, cleared);
                }
                if (dug.Count > MaxCrackedDigThrough) return;
            }

            _draft.Begin(EdgeKind.Fall, from, AnchorPose.OnGround(nx, land), w);
            foreach (var d in dug)
            {
                _draft.AddEdit(new TileEdit(d.Tile, d.Cell, EditKind.Clear, Stance: d.Stance));
                _draft.ClearTicks += d.Ticks;
                _draft.Cleared++;
                _draft.Event(new CostEvent(CostEventKind.TileCleared, d.Ticks));
                _draft.Post.Add(new CellExpect(d.Tile, NavCellFlags.None, NavCellFlags.Solid | NavCellFlags.PlatTop));
            }
            _draft.Ticks = _walkTicks + FallTicksThroughWater(y, land, firstWet, lastWet);
            _draft.Feet(land);
            _draft.Sweep(new BodySweep(nx, y, land, Falling: true));
            FallEvent(land - fallFrom);
            Emit(output);
        }

        // 身体中间那行有水:原版 WetCollision 看身体中间 10×(高/2) 的框,对齐站位时主要落在脚上面一行
        bool MidWet(in GridOverlay w, int x, int feet)
        {
            int mid = feet - _rows / 2;
            for (int c = x; c < x + _cols; c++)
            {
                var cell = w[c, mid];
                if (cell.Has(NavCellFlags.Water) && !cell.Has(NavCellFlags.Solid)) return true;
            }
            return false;
        }

        // 下落耗时:水面以上按干地,水里按水里(落速封顶 5.01、每帧只走一半,一行约 6.4 帧),出水以后再按干地
        int FallTicksThroughWater(int y, int land, int firstWet, int lastWet)
        {
            if (firstWet < 0) return _ctx.Jumps.FallTicks(land - y);
            int wetRows = lastWet - firstWet + 1;
            float fallPx = _profile.WaterFullMove ? JumpTable.WaterFallPx * 2f : JumpTable.WaterFallPx;   // ignoreWater 全速落
            return _ctx.Jumps.FallTicks(firstWet - y) + (int)MathF.Ceiling(wetRows * NavUnits.TilePx / fallPx)
                + (land > lastWet ? _ctx.Jumps.FallTicks(land - lastWet) : 0);
        }

        // 按 Down 穿过脚下的平台。脚下只要有一格实心就穿不过去
        void Drop(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            bool onPlatform = false;
            for (int col = 0; col < _cols; col++)
            {
                var below = w[x + col, y + 1];
                if (below.Has(NavCellFlags.Solid)) return;
                onPlatform |= below.Has(NavCellFlags.PlatTop);
            }
            if (!onPlatform) return;
            if (!TryScanLanding(w, x, y, y, stopAtFirstSupport: false, out int land)) return;

            _draft.Begin(EdgeKind.Drop, from, AnchorPose.OnGround(x, land), w);
            _draft.Ticks = DropExtraTicks + _ctx.Jumps.FallTicks(land - y);
            _draft.Feet(land);
            _draft.Sweep(new BodySweep(x, y + 1, land, Falling: true));
            FallEvent(land - y);
            for (int col = 0; col < _cols; col++)
                _draft.Require.Add(new CellExpect(new TilePos(x + col, y + 1), NavCellFlags.None, NavCellFlags.Solid));
            Emit(output);
        }

        // 从 startY 往下找落点。fallFromY 是摔落的起算行。超过上限就不算落点
        bool TryScanLanding(in GridOverlay w, int x, int startY, int fallFromY, bool stopAtFirstSupport, out int land)
        {
            land = 0;
            for (int row = startY + 1; ; row++)
            {
                if (!FallAllowed(row - fallFromY, w, x, fallFromY)) return false;
                var body = w.BodyFlags(x, row, _cols, _rows);
                if ((body & NavCellFlags.Unknown) != 0) SawUnknown = true;
                if ((body & BodyAvoid) != 0) return false;
                if (SwimOn && MidWet(w, x, row)) fallFromY = row;   // 泡在水里重置摔落起点,同 FallThroughCracked
                if (!w.HasSupport(x, row, _cols)) continue;
                // 脚下只有薄冰、落差够砸碎(原版 CheckIceBreak,落地 vy>7):落不住,这条掉落不要
                if (OnThinIceOnly(w, x, row) && _ctx.Jumps.BreaksIceFalling(row - fallFromY, IceWaterDepthPx(w, x, row))) return false;
                if (Standable(w, x, row)) { land = row; return true; }
                if (stopAtFirstSupport) return false;

                // Drop 时按住 Down 继续穿平台,碰到实心就停在一个站不住的位置,不算落点
                for (int col = 0; col < _cols; col++)
                    if (w[x + col, row + 1].Has(NavCellFlags.Solid)) return false;
            }
        }

        // 站位 (x,feet) 冰面上那层水有多深(像素,冰面到水面),身体每一列都取,取最浅的(水浅湿得晚,偏保守)。
        // 脚那行没水就是 0。水面那格按原版 WetCollision 的水量算:顶上空 (256-液量)/16 像素。蜂蜜不算(粘人,另说)
        float IceWaterDepthPx(in GridOverlay w, int x, int feet)
        {
            float depth = float.MaxValue;
            for (int c = x; c < x + _cols; c++)
            {
                var cell = w[c, feet];
                if (!cell.Has(NavCellFlags.Water) || cell.Has(NavCellFlags.Solid) || cell.Has(NavCellFlags.Honey)) return 0f;
                int top = feet;
                while (top > feet - _rows - 2 && w[c, top - 1].Has(NavCellFlags.Water) && !w[c, top - 1].Has(NavCellFlags.Solid)) top--;
                int liquid = w[c, top].LiquidAmount == 0 ? 255 : w[c, top].LiquidAmount;
                depth = MathF.Min(depth, (feet + 1 - top) * NavUnits.TilePx - (256 - liquid) / 16f);
            }
            return depth == float.MaxValue ? 0f : MathF.Max(0f, depth);
        }

        // 脚下踩得住的格全是薄冰(NavCellFlags.ThinIce)
        bool OnThinIceOnly(in GridOverlay w, int x, int y)
        {
            bool ice = false;
            for (int col = 0; col < _cols; col++)
            {
                var below = w[x + col, y + 1];
                if (!below.IsSupport) continue;
                if (!below.Has(NavCellFlags.ThinIce)) return false;
                ice = true;
            }
            return ice;
        }

        // 有翅膀就当摔不疼(11-07 主播定):不限下落高度,也不算摔落代价。液体落点、羽落还是不放宽
        bool FallAllowed(int rows) => _profile.FallImmune || rows <= NavUnits.MaxUnprotectedFallTiles;

        // 【甩钩刹车下落】(11-22 主播:洞里/崖边/树顶下落超过 20 行时寻路宁可挖竖井、绕一大圈,"加")。
        // 执行在 FallGuard.HookBrake:往下掉了 BrakeAfterRows 行、照这样落地会摔伤时,朝射程内最近的能挂的格甩钩,挂上就松(原版挂钩重置摔落起点)。
        // 这里只在刹车那一刻(起跳行往下 BrakeAfterRows+1 行)射程内真有能挂的格、刹车后剩下的落差不超过上限时放行
        public static bool HookBrakeFalls = true;
        public const int BrakeAfterRows = 12;
        readonly Dictionary<(int, int), bool> _brakeCache = new();

        bool FallAllowed(int rows, in GridOverlay w, int x, int fromY)
        {
            if (FallAllowed(rows)) return true;
            if (!HookBrakeFalls || !_profile.HasHook || _profile.HookTeleports) return false;
            if (rows - BrakeAfterRows - 2 > NavUnits.MaxUnprotectedFallTiles) return false;
            int brakeFeet = fromY + BrakeAfterRows + 1;
            if (_brakeCache.TryGetValue((x, brakeFeet), out bool ok)) return ok;
            ok = BrakeSpot(w, x, brakeFeet);
            _brakeCache[(x, brakeFeet)] = ok;
            return ok;
        }

        // 身体左列 x、脚在 feetRow 时,钩爪射程(打八五折)内有没有能挂的格。身体正下方 4 行内的不算(那是落地点)
        bool BrakeSpot(in GridOverlay w, int x, int feetRow)
        {
            double cx = (x + _cols / 2.0) * NavUnits.TilePx, cy = (feetRow + 1) * NavUnits.TilePx - _profile.HeightPx / 2.0;
            double range = _profile.HookRangePx * 0.85;
            int rc = (int)(range / NavUnits.TilePx), c0 = (int)(cx / NavUnits.TilePx), r0 = (int)(cy / NavUnits.TilePx);
            for (int dr = -rc; dr <= rc; dr++)
                for (int dc = -rc; dc <= rc; dc++)
                {
                    if (dr > 0 && dr <= 4 && Math.Abs(dc) <= 1) continue;
                    var cell = w[c0 + dc, r0 + dr];
                    if (cell.Has(NavCellFlags.Unknown) || !GrappleSim.Latchable(cell)) continue;
                    double tx = (c0 + dc) * NavUnits.TilePx + 8, ty = (r0 + dr) * NavUnits.TilePx + 8;
                    double d = (tx - cx) * (tx - cx) + (ty - cy) * (ty - cy);
                    if (d <= range * range && d >= 24 * 24) return true;
                }
            return false;
        }

        void FallEvent(int rows)
        {
            if (rows > 0 && !_profile.FallImmune) _draft.Event(new CostEvent(CostEventKind.FallLanding, rows));
        }

        // 【跳跃边跨轮复用】(11-11 主播:"接着提速")。一次规划要跑十几轮搜索(光走、只搭、挖、全动作,每轮还放宽包络重搜),
        // 同一个站位在每一轮都重新逐条核跳跃轨迹(直播超时现场里跳跃占 40%+,一次 20us、一次规划 9 万次)。
        // 没挖没搭的底图上,同一张快照、同一张跳跃表,哪些跳法落得下是定的:按 (快照, 跳跃表, 站位) 记下来,下一轮直接拿。
        // 只记几何(落点站得住 + 轨迹不碰);摔落限制、包络这些每轮自己的规矩照常在发边时查。
        // 每个落点只核到第一条能用的为止(和原来一样早停),发边时那几条都被包络拒了,再从停下的地方接着现核
        public static bool CacheJumpFits = true;
        // 带速起跳(11-23):LabelSearch 展开前填上这个站位的横速估计(带符号);0 = 停着或不知道,不查带速表
        public float CarryVx;
        public static long JumpHit, JumpMiss, JumpEdited;
        sealed record JumpFit1(int Dx, int Dy, JumpPrim[] Fits, int Resume);
        sealed record JumpFits(JumpFit1[] Keys, bool Unknown);
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GridView, System.Collections.Concurrent.ConcurrentDictionary<(JumpTable, long), JumpFits>> _jumpFits = new();

        JumpFits ComputeJumpFits(JumpTable jumps, in GridOverlay w, int x, int y)
        {
            var keys = new List<JumpFit1>();
            bool unknown = false;
            var view = w.View;
            int rows = _rows, cols = _cols;
            bool mayUnknown(int lx, int ly) => view.HasUnknown || !view.Contains(lx, ly - rows + 1) || !view.Contains(lx + cols - 1, ly + 1);
            foreach (var (dx, dy) in jumps.Keys)
            {
                if (dy == 0 && Math.Abs(dx) <= 1) continue;
                bool landing = w.StandableFast(x + dx, y + dy, _cols, _rows);
                if (!landing && !mayUnknown(x + dx, y + dy)) continue;
                var prims = jumps.Get(dx, dy);
                List<JumpPrim> fits = null;
                int resume = -1;
                for (int i = 0; i < prims.Count; i++)
                {
                    var prim = prims[i];
                    var fit = prim.Check(w, x, y);
                    if (fit == JumpFit.Unknown) unknown = true;
                    if (!landing || fit != JumpFit.Fits) continue;
                    (fits ??= new()).Add(prim);
                    if (FallAllowed(prim.FallRows)) { resume = i + 1 < prims.Count ? i + 1 : -1; break; }
                }
                if (fits != null) keys.Add(new JumpFit1(dx, dy, fits.ToArray(), resume));
            }
            return new JumpFits(keys.ToArray(), unknown);
        }

        // 【游泳总开关】(11-22,/nav_caps {"swim":false} 关)。关掉 = 回到 11-22 以前:水下不跳、普通人不跑水里连接器、掉进水里照样算摔、
        // 不算憋气不查回程、水里放方块不另加价、先走的几步不管下不下水(LabelSearch / RoutePlanner.QuickLead 也看它)。直播上出问题一句话关掉
        public static volatile bool SwimOn = true;

        // 水下跳跃表(JumpTable.WetFor),第一次用时取
        JumpTable _wetTable;
        JumpTable WetTable => _wetTable ??= JumpTable.WetFor(_profile);

        // 【普通人出水】(11-22):没翅膀、不是人鱼时,只在头顶水深 SwimExitRows 行以内(一跳能露头)的水底站位跑水里连接器,
        // 深水底下跑了也跳不出去,白花额度。水里横着走、上下台阶交给水下跳跃表
        const int SwimExitRows = 9;
        bool NearSurface(in GridOverlay w, int x, int y)
        {
            if ((w.BodyFlags(x, y, _cols, _rows) & NavCellFlags.Water) == 0) return false;
            for (int k = 0; k <= SwimExitRows; k++)
            {
                int row = y - _rows + 1 - k;
                bool water = false, open = true;
                for (int c = x; c < x + _cols; c++)
                {
                    var cell = w[c, row];
                    if (cell.Has(NavCellFlags.Water)) water = true;
                    if (cell.Has(NavCellFlags.Solid | NavCellFlags.Unknown)) open = false;
                }
                if (!water) return open && ShoreNear(w, x, y);
                if (!open) return false;
            }
            return false;
        }

        // 旁边一跳够得着的范围里有岸(站得住、身子不泡水)。没有的话湖中间的水底站位也会跑,额度在入水那头就用光了,
        // 对岸出水口轮不上(离线"深湖"回归:出水时改放了一根绳)
        const int ShoreCols = 7, ShoreRows = 11;
        bool ShoreNear(in GridOverlay w, int x, int y)
        {
            for (int dy = -ShoreRows; dy <= 1; dy++)
                for (int dx = -ShoreCols; dx <= ShoreCols; dx++)
                {
                    int sx = x + dx, sy = y + dy;
                    // 只有脚那一行泡水、头露在外面的浅水站位也算岸(11-23 冰盖水塘:唯一的落脚处是水面那层浅水下的薄冰,见 JumpTable.Shallow)
                    if ((w.BodyFlags(sx, sy, _cols, _rows) & NavCellFlags.Water) != 0
                        && (w.BodyFlags(sx, sy - 1, _cols, _rows - 1) & NavCellFlags.Water) != 0) continue;
                    if (w.StandableFast(sx, sy, _cols, _rows)) return true;
                }
            return false;
        }

        void Jumps(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output, JumpTable table = null, int onlySteer = 0)
        {
            var jumps = (table ?? _ctx.Jumps).FromStance(w, x, y, _cols);
            if (CacheJumpFits && w.Edits.Count == 0 && w.View != null)
            {
                var map = _jumpFits.GetValue(w.View, _ => new());
                var key = (jumps, ((long)x << 32) | (uint)y);
                if (map.TryGetValue(key, out var cached)) JumpHit++;
                else { JumpMiss++; cached = ComputeJumpFits(jumps, w, x, y); map[key] = cached; }
                if (cached.Unknown) SawUnknown = true;
                foreach (var k in cached.Keys)
                {
                    bool done = false;
                    foreach (var prim in k.Fits)
                    {
                        if (!FallAllowed(prim.FallRows) || onlySteer != 0 && prim.Steer != onlySteer) continue;
                        _draft.Begin(EdgeKind.Jump, from, AnchorPose.OnGround(x + k.Dx, y + k.Dy), w);
                        AddJump(prim);
                        if (Emit(output)) { done = true; break; }
                    }
                    if (done || k.Resume < 0) continue;
                    var prims = jumps.Get(k.Dx, k.Dy);
                    for (int i = k.Resume; i < prims.Count; i++)
                    {
                        var prim = prims[i];
                        if (onlySteer != 0 && prim.Steer != onlySteer || prim.Check(w, x, y) != JumpFit.Fits || !FallAllowed(prim.FallRows)) continue;
                        _draft.Begin(EdgeKind.Jump, from, AnchorPose.OnGround(x + k.Dx, y + k.Dy), w);
                        AddJump(prim);
                        if (Emit(output)) break;
                    }
                }
                return;
            }
            JumpEdited++;
            foreach (var (dx, dy) in jumps.Keys)
            {
                if (dy == 0 && Math.Abs(dx) <= 1 || onlySteer != 0 && Math.Sign(dx) != onlySteer) continue;   // 走路就能到;带速表只要往跑的方向的

                bool landing = w.StandableFast(x + dx, y + dy, _cols, _rows);
                if (!landing && !MayTouchUnknown(w, x + dx, y + dy)) continue;
                foreach (var prim in jumps.Get(dx, dy))
                {
                    var fit = prim.Check(w, x, y);
                    if (fit == JumpFit.Unknown) SawUnknown = true;
                    if (!landing || fit != JumpFit.Fits || !FallAllowed(prim.FallRows) || onlySteer != 0 && prim.Steer != onlySteer) continue;
                    _draft.Begin(EdgeKind.Jump, from, AnchorPose.OnGround(x + dx, y + dy), w);
                    AddJump(prim);
                    if (Emit(output)) break;
                }
            }
        }

        // 一次展开最多出几条钩爪边、最多仿真几个钩点。钩点按离人远近排,近的先试
        const int MaxGrappleEdges = 6;
        // 有翅膀时飞行边已经管了大部分往上的路,钩爪少试几个(洞里候选多,一次展开仿真十几个太贵)
        int MaxGrappleTries => _profile.HasWings ? 6 : 12;
        // 同一站位、同一钩点的仿真结果(只在没修改的底图上算,同一次搜索里可以复用)
        readonly Dictionary<(int X, int Y, int Sx, int Sy, int Side), GrapplePlan> _grappleCache = new();
        HookSpots _hookSpots;
        readonly HashSet<TilePos> _landed = new();

        // 【挖过/搭过的分支也钩】(12-01 主播:"地下复杂环境多用脱钩跳…尽可能减少垫方块")。以前只在没改动的分支出钩爪边:
        // 地下一挖(MineForward/挖台阶)整条分支就只剩垫柱子、挖台阶往上(11-30 传奇档 #251 从 (3125,629) 去 26 行上的 (3097,603),
        // 挖的几轮搜不到,最后垫 88 块)。改动不多(≤MaxFlightEdits)、目标在上面(往上爬才要钩)时也生成,结果不进缓存(地形变了),
        // 连钩照旧只在没改动的分支(太贵);一次搜索最多 MaxEditedGrappleNodes 个站位。/nav_caps {"grapple_edited":false} 关
        public static bool GrappleAfterEdits = true;
        public static int MaxEditedGrappleNodes = 150;
        int _editedGrappleNodes;
        bool EditedGrappleOk(in GridOverlay w, int y) =>
            GrappleAfterEdits && _profile.HasHook && w.Edits.Count <= MaxFlightEdits
            && _ctx.Target is { } tg && tg.Y <= y - GrappleSim.MinRise + 1 && ++_editedGrappleNodes <= MaxEditedGrappleNodes;

        // 钩爪上台子(GrappleSim):朝高处台子边沿或头顶平台打钩爪,拉过去按跳翻上去。
        // 同一个落点已经有跳/飞的边就不再用钩爪
        void Grapples(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            if (!_profile.HasHook) return;
            // 【站在斜坡上不钩】(11-23 校准会话 MasterTest 题 4 (3472,1298):人陷在脚下的斜坡里,比模型站位低 6px,
            // 挂上钩那一帧原版把人从斜块里往左上挤出 8px,贴到旁边石头上拉不动,每趟 landed_row 1294→1297)。
            // 模型从整块地面的站位算钩头和拉的路线,斜坡上对不上。半砖是平的(StanceBox 已经按下沉 8px 算),照常
            if (from.Kind == PoseKind.Ground && OnFloorSlope(w, x, y)) return;
            _hookSpots ??= new HookSpots(w.View);
            var start = StanceBox(from, w);
            float cx = start.Left + _profile.WidthPx / 2f, cy = start.Top + _profile.HeightPx / 2f;
            float range = _profile.HookRangePx - GrappleSim.RangeMargin;
            int reach = (int)(range / NavUnits.TilePx) + 1;
            int ccol = (int)MathF.Floor(cx / NavUnits.TilePx), crow = (int)MathF.Floor(cy / NavUnits.TilePx);

            _landed.Clear();
            foreach (var e in output) if (e.Kind == EdgeKind.Jump) _landed.Add(e.To.Tile);
            List<(TilePos Tile, sbyte Side, bool Platform, float D)> picks = null;
            foreach (var s in _hookSpots.In(ccol - reach, crow - reach, ccol + reach, y - GrappleSim.MinRise + 1))
            {
                float hx = s.Tile.X * NavUnits.TilePx + 8f, hy = s.Tile.Y * NavUnits.TilePx + 8f;
                float d = MathF.Sqrt((hx - cx) * (hx - cx) + (hy - cy) * (hy - cy));
                if (d > range) continue;
                // 得从挂的那一侧过去:台子边沿要人在那一侧,平台要人在它下面
                if (s.Platform ? hy >= cy : s.Side < 0 ? cx >= hx - 8f : cx <= hx + 8f) continue;
                if (_landed.Contains(new TilePos(s.Tile.X, s.Tile.Y - 1)) || _landed.Contains(new TilePos(s.Tile.X - 1, s.Tile.Y - 1))) continue;
                (picks ??= new()).Add((s.Tile, s.Side, s.Platform, d));
            }
            if (picks == null)
            {
                // 射程里一个台子都没有,正是起跳出钩要管的
                if (JumpHooks && from.Kind == PoseKind.Ground) JumpHookEdges(from, w, x, y, start, cx, cy, range, output);
                return;
            }
            // 有目标时离目标近的钩点先试(洞里候选多,只试前几个);没有目标按离人远近
            if (_ctx.Target is { } tg) picks.Sort((a, b) => (Math.Abs(a.Tile.X - tg.X) + Math.Abs(a.Tile.Y - tg.Y)).CompareTo(Math.Abs(b.Tile.X - tg.X) + Math.Abs(b.Tile.Y - tg.Y)));
            else picks.Sort((a, b) => a.D.CompareTo(b.D));

            int emitted = 0, tried = 0;
            foreach (var s in picks)
            {
                if (emitted >= MaxGrappleEdges || ++tried > MaxGrappleTries) break;
                if (w.Edits.Count > 0 && !HookSpots.StillSpot(w, s.Tile, s.Side, s.Platform)) continue;
                var key = (x, y, s.Tile.X, s.Tile.Y, (int)s.Side);
                bool edited = w.Edits.Count > 0;
                if (edited || !_grappleCache.TryGetValue(key, out var plan))
                {
                    bool unknown = false;
                    plan = GrappleSim.TryPlan(w, _profile, start, s.Tile, s.Side, s.Platform, ref unknown);
                    if (unknown) SawUnknown = true;
                    if (!edited) _grappleCache[key] = plan;
                }
                if (plan == null) continue;
                var to = new TilePos(plan.LandCol, plan.LandRow);
                int fall = plan.LandRow - plan.ApexRow;
                if (!FallAllowed(fall) || !_landed.Add(to)) continue;

                if (EmitGrapple(from, w, plan, fall, output)) emitted++;
            }
            if (ChainGrapples && emitted < MaxGrappleEdges && w.Edits.Count == 0) Chains(from, w, x, y, start, cx, cy, range, output);
            if (JumpHooks && from.Kind == PoseKind.Ground) JumpHookEdges(from, w, x, y, start, cx, cy, range, output);
        }

        // 【起跳空中出钩】(11-23 主播:"钩爪接跳跃+二段跳空中钩爪"):站着钩差一点够不着的台子(射程外、射程 1.8 倍以内,比站位高),
        // 原地起跳到顶再出钩(GrappleSim.TryJumpHook)。地下狩猎 1123_070238 竖洞:能站的地方离上层缝口 300~315px,射程 290。
        // /nav_caps {"jump_hook":false} 关
        public static bool JumpHooks = true;
        const int MaxJumpHookTries = 3, MaxJumpHookEdges = 2;
        public static int MaxJumpHookSims = 60;
        int _jumpHookSims;
        readonly Dictionary<(int X, int Y, int Sx, int Sy, int Side), GrapplePlan> _jumpHookCache = new();

        void JumpHookEdges(AnchorPose from, in GridOverlay w, int x, int y, in PxBox start, float cx, float cy, float range, List<NavEdge> output)
        {
            int reach = (int)(range * 1.8f / NavUnits.TilePx) + 1;
            int ccol = (int)MathF.Floor(cx / NavUnits.TilePx), crow = (int)MathF.Floor(cy / NavUnits.TilePx);
            var tg = _ctx.Target;
            int here = tg is { } t0 ? Math.Abs(x - t0.X) + Math.Abs(y - t0.Y) : int.MaxValue;
            List<(TilePos Tile, sbyte Side, bool Platform, float D)> picks = null;
            foreach (var s in _hookSpots.In(ccol - reach, crow - reach, ccol + reach, y - GrappleSim.MinRise - 2))
            {
                float hx = s.Tile.X * NavUnits.TilePx + 8f, hy = s.Tile.Y * NavUnits.TilePx + 8f;
                float d = MathF.Sqrt((hx - cx) * (hx - cx) + (hy - cy) * (hy - cy));
                if (d > range * 1.8f) continue;
                if (d <= range && _grappleCache.TryGetValue((x, y, s.Tile.X, s.Tile.Y, (int)s.Side), out var direct) && direct != null) continue;
                if (_landed.Contains(new TilePos(s.Tile.X, s.Tile.Y - 1)) || _landed.Contains(new TilePos(s.Tile.X - 1, s.Tile.Y - 1))) continue;
                // 离目标更近,或者高度上更接近目标(竖洞往上爬:洞在目标旁边,台子按格数算反而远,1123_070238)
                if (tg is { } t1 && Math.Abs(s.Tile.X - t1.X) + Math.Abs(s.Tile.Y - t1.Y) >= here && Math.Abs(s.Tile.Y - 1 - t1.Y) >= Math.Abs(y - t1.Y)) continue;
                (picks ??= new()).Add((s.Tile, s.Side, s.Platform, d));
            }
            if (picks == null) return;
            // 高度上离目标近的先试,同高按格数
            if (tg is { } t2) picks.Sort((a, b) =>
            {
                int c = Math.Abs(a.Tile.Y - t2.Y).CompareTo(Math.Abs(b.Tile.Y - t2.Y));
                return c != 0 ? c : (Math.Abs(a.Tile.X - t2.X) + Math.Abs(a.Tile.Y - t2.Y)).CompareTo(Math.Abs(b.Tile.X - t2.X) + Math.Abs(b.Tile.Y - t2.Y));
            });
            else picks.Sort((a, b) => b.D.CompareTo(a.D));
            int emitted = 0, tried = 0;
            foreach (var s in picks)
            {
                if (emitted >= MaxJumpHookEdges || ++tried > MaxJumpHookTries) break;
                if (w.Edits.Count > 0 && !HookSpots.StillSpot(w, s.Tile, s.Side, s.Platform)) continue;
                var key = (x, y, s.Tile.X, s.Tile.Y, (int)s.Side);
                if (w.Edits.Count > 0 || !_jumpHookCache.TryGetValue(key, out var plan))
                {
                    if (_jumpHookSims >= MaxJumpHookSims) break;
                    _jumpHookSims++;
                    bool unknown = false;
                    plan = GrappleSim.TryJumpHook(w, _profile, start, s.Tile, s.Side, s.Platform, ref unknown);
                    if (unknown) SawUnknown = true;
                    if (w.Edits.Count == 0) _jumpHookCache[key] = plan;
                }
                if (plan == null) continue;
                var to = new TilePos(plan.LandCol, plan.LandRow);
                int fall = plan.LandRow - plan.ApexRow;
                if (!FallAllowed(fall) || !_landed.Add(to)) continue;
                if (EmitGrapple(from, w, plan, fall, output)) { emitted++; JumpHookEmitted++; }
            }
        }
        public static int JumpHookEmitted;

        bool EmitGrapple(AnchorPose from, in GridOverlay w, GrapplePlan plan, int fall, List<NavEdge> output)
        {
            _draft.Begin(EdgeKind.Grapple, from, AnchorPose.OnGround(plan.LandCol, plan.LandRow), w);
            _draft.Grapple = plan;
            _draft.Starts = plan.Chained ? 3 : 2;   // 打钩爪、(再打一钩、)按跳
            _draft.Ticks = plan.Ticks;
            if (plan.Lead is { } lead)
            {
                _draft.Feet(FeetRowOf(lead.HangTop));
                _draft.Feet(FeetRowOf(plan.LatchTop));
            }
            _draft.Feet(FeetRowOf(plan.HangTop));
            _draft.Feet(plan.ApexRow);
            _draft.Feet(plan.LandRow);
            FallEvent(fall);
            return Emit(output);
        }

        int FeetRowOf(float top) => (int)Math.Floor(((double)top + _profile.HeightPx - 1e-6) / NavUnits.TilePx);

        // 【钩爪+挖掘:挂着往墙里挖口子】(11-23 主播批 hook-dig-proposal-1123 第 1、2 种)。
        // 没方块没绳、要往上爬的地方(地下狩猎 1123_070238 洞底 41 行竖井、(2307,743) 那片 climb_no_blocks):
        // 朝上半圈几个方向打钩,拉到贴墙停住(GrappleSim.Hang),挂着把墙里一个身子大的口子挖开(和挂点同高或高一行),松手翻进去。
        // 规矩:不放任何东西;挖的格要挂点手够得着(原版距离,TryClear 按挂着的碰撞箱查);挖格额度/禁挖区照常(CanClear、搜索里的 DigCap)。
        // 有改动的分支也生成(一路挖着往上爬),挂点缓存只在没改动时用。/nav_caps {"hookdig":false} 关
        public static bool HookDig = true;   // 11-23 A(斜坡拉)+B(窄井现算口子)实机验证后主播定默认开;/nav_caps {"hookdig":false} 关
        const int HookDigAims = 10, MaxHookDigEdges = 4;
        // 一次搜索最多对这么多个站位试挂着挖(每个站位要扫射程里的墙、仿真十来次钩,不封顶的话展开速度掉到几十分之一,11-23 离线实测)
        public static int MaxHookDigNodes = 120;
        int _hookDigNodes;
        public static int HookDigHangs, HookDigNoSide, HookDigCellBad, HookDigEmpty, HookDigNoFloor, HookDigReplay, HookDigNoLand, HookDigEmitted;   // 调试计数(digbench --edges)
        readonly Dictionary<(int X, int Y), List<GrappleSim.HangSpot>> _hangCache = new();

        void GrappleMines(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            if (!HookDig || !_profile.HasHook || _profile.HookTeleports || _profile.PickPower <= 0) return;
            if (from.Kind != PoseKind.Ground || OnFloorSlope(w, x, y)) return;
            // 只为往上爬:目标比这里高 4 行以上才试(横着走、往下走用不上)
            if (_ctx.Target is not { } tg || tg.Y > y - 4) return;
            if (++_hookDigNodes > MaxHookDigNodes) return;
            var start = StanceBox(from, w);
            float cx = start.Left + _profile.WidthPx / 2f, cy = start.Top + _profile.HeightPx / 2f;
            float range = _profile.HookRangePx - GrappleSim.RangeMargin;
            bool trace = Environment.GetEnvironmentVariable("HOOKDIG_TRACE") == "1";
            bool cacheable = w.Edits.Count == 0;
            if (!cacheable || !_hangCache.TryGetValue((x, y), out var hangs))
            {
                hangs = new List<GrappleSim.HangSpot>();
                bool unknown = false;
                // 钩点:射程里比人高 3 行以上、朝人这一侧或下面露着的整块实心格,瞄它露着那一面的中间。高的先试,最多 HookDigAims 个。
                // (只按固定方向打不行:人贴着墙时往上打的钩全挂在身边那格上,11-23 洞底现场 13 个方向 4 个挂上、全是同一格)
                var aims = new List<(double X, double Y, int Row)>();
                int reachTiles = (int)(range / NavUnits.TilePx);
                int ccol = (int)Math.Floor(cx / NavUnits.TilePx), crow = (int)Math.Floor(cy / NavUnits.TilePx);
                for (int ty = crow - reachTiles; ty <= crow - 3; ty++)
                    for (int tx = ccol - reachTiles; tx <= ccol + reachTiles; tx++)
                    {
                        double hx = tx * NavUnits.TilePx + 8, hy = ty * NavUnits.TilePx + 8;
                        if ((hx - cx) * (hx - cx) + (hy - cy) * (hy - cy) > range * range) continue;
                        var c = w[tx, ty];
                        if (!GrappleSim.Latchable(c) || c.Shape != TileShape.Full || !c.Has(NavCellFlags.Solid)) continue;
                        int face = tx < ccol ? 1 : tx > ccol ? -1 : 0;
                        bool sideOpen = face != 0 && !w[tx + face, ty].Has(NavCellFlags.Solid | NavCellFlags.Unknown);
                        if (sideOpen) aims.Add((hx + face * 7, hy, ty));   // 只瞄朝人那一面:瞄底面拉到的是钩点正下方,到不了同高
                    }
                aims.Sort((a, b) => a.Row.CompareTo(b.Row));
                int tried = 0;
                foreach (var (ax, ay, _) in aims)
                {
                    if (++tried > HookDigAims) break;
                    var hh = GrappleSim.Hang(w, _profile, start, ax, ay, ref unknown, loose: true);
                    if (trace) Console.WriteLine($"    瞄({ax / 16:0.0},{ay / 16:0.0}) -> {(hh is { } q ? $"挂 钩({q.Hook.X},{q.Hook.Y}) 停({q.Left:0},{q.Top:0}) 同高={q.Level}" : "不成 " + GrappleSim.DebugFly(w, _profile, start, ax, ay))}");
                    if (hh is not { } h)
                    {
                        if (!SpreadOk(w, start, ax, ay, y, ref unknown, out h)) continue;
                        HookDigSpreads++;
                    }
                    HookDigHangs++;
                    if (FeetRowOf((float)h.Top) > y - 2) continue;   // 挂得不比站着高两行,挖口子不如直接挖台阶
                    bool dup = false;
                    foreach (var o in hangs) if (o.Hook == h.Hook && Math.Abs(o.Left - h.Left) < 1 && Math.Abs(o.Top - h.Top) < 1) { dup = true; break; }
                    if (!dup) hangs.Add(h);
                }
                if (unknown) SawUnknown = true;
                if (cacheable) _hangCache[(x, y)] = hangs;
            }
            int emitted = 0;
            foreach (var h in hangs)
            {
                if (emitted >= MaxHookDigEdges) break;
                if (HangDigFrom(from, w, start, h, output)) emitted++;
            }
        }

        // 【挂点不稳也规划】(11-23 B):两格宽竖井里判定框差几像素挂点就差几行(GrappleSim.HangSpread)。
        // 标准、大框、小框三种挂法都要各自算得出口子、落点比站位高,才按标准那种出边;执行时 GrappleExec.Adapt 按真实挂点现算。
        // /nav_caps {"hookdig_spread":false} 关(回到挂点不稳就不用)
        public static bool HookDigSpread = true;
        public static int HookDigSpreads;
        const int MaxSpreadRows = 6;

        bool SpreadOk(in GridOverlay w, in PxBox start, double ax, double ay, int y, ref bool unknown, out GrappleSim.HangSpot nominal)
        {
            nominal = default;
            if (!HookDigSpread) return false;
            var s = GrappleSim.HangSpread(w, _profile, start, ax, ay, MaxSpreadRows, ref unknown);
            if (s == null) return false;
            var box = new StrongBox<bool>();
            foreach (var v in s)
            {
                if (FeetRowOf((float)v.Top) > y - 2) return false;
                bool any = false;
                foreach (var k in HangDigPicks(w, _profile, start, v, box))
                    if (k.Plan.LandRow < y) { any = true; break; }
                if (!any) { if (box.Value) unknown = true; return false; }
            }
            if (box.Value) unknown = true;
            nominal = s[0];
            return true;
        }

        // 挂着挖的一种做法:挖哪几格(前 FirstCount 格按 FirstBox 挂着挖,其余按 RestBox)、松手怎么翻、落在哪
        public sealed class HangDigPick
        {
            public List<TilePos> Cells;
            public int FirstCount;
            public PxBox FirstBox, RestBox;
            public GrapplePlan Plan;
        }

        // 从挂点 h 找挂着挖的做法,好的先出。规划时 h 是 GrappleSim.Hang 算的挂点;
        // 执行时 h 是人真实停住的地方(11-23 B:两格宽竖井里钩头贴井壁竖直飞,模型和真实挂点差 4~5 行,口子要按真实挂点现算,见 GrappleExec)。
        // unknown.Value 置位 = 碰到了未知格
        public static IEnumerable<HangDigPick> HangDigPicks(GridOverlay w, NavProfile p, PxBox start, GrappleSim.HangSpot h, StrongBox<bool> unknown, bool trace = false, bool allowOpen = false)
        {
            if (h.Level)
            {
                foreach (var k in NichePicks(w, p, start, h, h, new List<TilePos>(), unknown, allowOpen)) yield return k;
                yield break;
            }
            // 顶住(钩在头顶石头上,被挡在下面):把身子和钩点之间挡着的实心格(钩着的那格除外)挖掉,在挖完的地图上接着拉。
            // 拉到同高就松手翻上去;翻不上去再在新挂点旁挖口子
            var hangBox = new PxBox((float)h.Left, (float)h.Top, p.WidthPx, p.HeightPx);
            double bcx = h.Left + p.WidthPx / 2;
            // 钩点在正上方:拉力竖直往上,人永远到不了钩点侧面同高的位置(钩着的那格自己挡着),挖也没用
            if (Math.Abs(h.Hx - bcx) < p.WidthPx / 2 + 8) { HookDigNoSide++; yield break; }
            int side = Math.Sign(h.Hx - bcx);
            // 目标:贴着钩着那格朝人这一侧、和钩点同高。从现在停住的地方到目标,身子扫过的外框里实心的都挖掉(钩着的那格除外)
            double tLeft = side > 0 ? h.Hook.X * NavUnits.TilePx - p.WidthPx : (h.Hook.X + 1) * NavUnits.TilePx;
            double tTop = h.Hy - p.HeightPx / 2;
            int c0 = (int)Math.Floor(Math.Min(h.Left, tLeft) / NavUnits.TilePx), c1 = (int)Math.Floor((Math.Max(h.Left, tLeft) + p.WidthPx - 1e-6) / NavUnits.TilePx);
            int r0 = (int)Math.Floor(Math.Min(h.Top, tTop) / NavUnits.TilePx), r1 = (int)Math.Floor((Math.Max(h.Top, tTop) + p.HeightPx - 1e-6) / NavUnits.TilePx);
            var cells = new List<TilePos>();
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    var cell = w[c, r];
                    if (cell.Has(NavCellFlags.Unknown)) { unknown.Value = true; yield break; }
                    if (!cell.Has(NavCellFlags.Solid)) continue;
                    var t = new TilePos(c, r);
                    if (t == h.Hook) continue;
                    if (!TileRules.CanClear(w, t, p) || !TileReach.InRange(hangBox, t, p.TileRangeX, p.TileRangeY)) { HookDigCellBad++; yield break; }
                    cells.Add(t);
                }
            if (cells.Count == 0 || cells.Count > MaxHangDigCells) { HookDigEmpty++; yield break; }
            var dug = Dug(w, cells);
            bool u = false;
            var finQ = GrappleSim.PullOn(dug, p, h, ref u);
            if (trace) Console.WriteLine($"    顶住 钩({h.Hook.X},{h.Hook.Y}) 停({h.Left:0},{h.Top:0}) 挖[{string.Join(" ", cells.ConvertAll(c => $"{c.X},{c.Y}"))}] 接着拉 {(finQ is { } fq ? $"停({fq.Left:0},{fq.Top:0}) 同高={fq.Level}" : "拉不动")}");
            if (finQ is not { Level: true } fin) { if (u) unknown.Value = true; HookDigReplay++; yield break; }
            var plan = GrappleSim.ReleaseFrom(dug, p, start, h, fin, side, 2, ref u);
            if (u) unknown.Value = true;
            if (plan != null && HangFallAllowed(p, plan.LandRow - plan.ApexRow))
                yield return new HangDigPick { Cells = cells, FirstCount = cells.Count, FirstBox = hangBox, RestBox = hangBox, Plan = plan };
            foreach (var k in NichePicks(w, p, start, h, fin, cells, unknown, allowOpen)) yield return k;
        }

        // 同高挂着(pre 挖之前停住的地方,fin 拉到的同高位置):往钩点那一侧的墙里挖一个身子大的口子(同高或高几行),松手翻进去。
        // before = 之前已经要挖的格(顶住时挖开头顶的那些)
        static IEnumerable<HangDigPick> NichePicks(GridOverlay w, NavProfile p, PxBox start, GrappleSim.HangSpot pre, GrappleSim.HangSpot fin, List<TilePos> before, StrongBox<bool> unknown, bool allowOpen)
        {
            int cols = p.BodyCols, rows = p.BodyRows;
            int side = Math.Sign(fin.Hx - (fin.Left + p.WidthPx / 2));
            if (side == 0) { HookDigNoSide++; yield break; }
            var hangBox = new PxBox((float)fin.Left, (float)fin.Top, p.WidthPx, p.HeightPx);
            var preBox = new PxBox((float)pre.Left, (float)pre.Top, p.WidthPx, p.HeightPx);
            int cL = (int)Math.Floor(fin.Left / NavUnits.TilePx), cR = (int)Math.Floor((fin.Left + p.WidthPx - 1e-6) / NavUnits.TilePx);
            int feet = (int)Math.Floor((fin.Top + p.HeightPx - 1e-6) / NavUnits.TilePx);
            int nx = side > 0 ? cR + 1 : cL - cols;
            var baseDug = Dug(w, before);
            foreach (int ny in new[] { feet, feet - 1, feet - 2, feet - 3 })   // 同高、高一行;钩在相邻那列墙上时同高的口子包着钩着的格,再试钩点上面(跳上去拐进去)
            {
                var cells = new List<TilePos>(before);
                bool bad = false;
                for (int c = nx; c < nx + cols && !bad; c++)
                    for (int r = ny - rows + 1; r <= ny && !bad; r++)
                    {
                        var cell = baseDug[c, r];
                        if (cell.Has(NavCellFlags.Unknown)) { unknown.Value = true; bad = true; break; }
                        if (!cell.Has(NavCellFlags.Solid)) continue;
                        var t = new TilePos(c, r);
                        // 挖口子时人挂在 fin;挖头顶那些格时人在 pre。两处都够得着才稳(执行时按顺序挖,先挖头顶)
                        if (t == fin.Hook || !TileRules.CanClear(baseDug, t, p) || !TileReach.InRange(hangBox, t, p.TileRangeX, p.TileRangeY)) { HookDigCellBad++; bad = true; break; }
                        cells.Add(t);
                    }
                if (bad) continue;
                if (cells.Count == before.Count && !allowOpen) { HookDigEmpty++; continue; }   // 口子本来就是空的:普通钩爪边管(执行时现算 allowOpen:前一条边挖过的口子正好在旁边,直接翻进去)
                bool support = false;
                for (int c = nx; c < nx + cols; c++) if (baseDug[c, ny + 1].Has(NavCellFlags.Solid | NavCellFlags.PlatTop)) support = true;
                if (!support) { HookDigNoFloor++; continue; }
                var dug = Dug(w, cells);
                bool u = false;
                // 挖口子不能改变挂点(挖完接着拉,停的地方要和 fin 一样)
                if (GrappleSim.PullOn(dug, p, pre, ref u) is not { Level: true } fin2
                    || Math.Abs(fin2.Left - fin.Left) > 0.05 || Math.Abs(fin2.Top - fin.Top) > 0.05) { if (u) unknown.Value = true; HookDigReplay++; continue; }
                var plan = GrappleSim.ReleaseFrom(dug, p, start, pre, fin2, side, 2, ref u);
                if (u) unknown.Value = true;
                if (plan == null || !HangFallAllowed(p, plan.LandRow - plan.ApexRow)) { HookDigNoLand++; continue; }
                // 头顶那些格按 pre 的碰撞箱查够不够得着,口子的格按 fin 的
                yield return new HangDigPick { Cells = cells, FirstCount = before.Count, FirstBox = preBox, RestBox = hangBox, Plan = plan };
            }
        }

        static bool HangFallAllowed(NavProfile p, int rows) => p.FallImmune || rows <= NavUnits.MaxUnprotectedFallTiles;

        // 规划用:从挂点 h 出一条挂着挖的边(好的做法先试,发不出去换下一种)
        bool HangDigFrom(AnchorPose from, in GridOverlay w, in PxBox start, in GrappleSim.HangSpot h, List<NavEdge> output)
        {
            var unknown = new StrongBox<bool>();
            bool ok = false;
            foreach (var k in HangDigPicks(w, _profile, start, h, unknown, Environment.GetEnvironmentVariable("HOOKDIG_TRACE") == "1"))
                if (EmitHangDig(from, w, k.Plan, k.Cells, k.FirstCount, k.FirstBox, k.RestBox, output)) { ok = true; break; }
            if (unknown.Value) SawUnknown = true;
            return ok;
        }

        const int MaxHangDigCells = 8;

        static GridOverlay Dug(in GridOverlay w, List<TilePos> cells)
        {
            var dug = w;
            foreach (var t in cells) { var cell = w[t.X, t.Y]; dug = dug.With(t.X, t.Y, new NavCell(cell.Flags & KeptWhenCleared, 0, cell.LiquidAmount)); }
            return dug;
        }

        bool EmitHangDig(AnchorPose from, in GridOverlay w, GrapplePlan plan, List<TilePos> cells, in PxBox hangBox, List<NavEdge> output) =>
            EmitHangDig(from, w, plan, cells, cells.Count, hangBox, hangBox, output);

        bool EmitHangDig(AnchorPose from, in GridOverlay w, GrapplePlan plan, List<TilePos> cells, int firstCount, in PxBox firstBox, in PxBox restBox, List<NavEdge> output)
        {
            _draft.Begin(EdgeKind.Grapple, from, AnchorPose.OnGround(plan.LandCol, plan.LandRow), w);
            for (int i = 0; i < cells.Count; i++)
                if (!TryClear(cells[i], i < firstCount ? firstBox : restBox)) { HookDigCellBad++; return false; }
            _draft.Grapple = plan;
            _draft.Starts = 2;   // 打钩爪、按跳
            _draft.Ticks = plan.Ticks;
            _draft.Feet(FeetRowOf(plan.HangTop));
            _draft.Feet(FeetRowOf(plan.DigHangTop));
            _draft.Feet(plan.ApexRow);
            _draft.Feet(plan.LandRow);
            FallEvent(plan.LandRow - plan.ApexRow);
            if (!Emit(output)) return false;
            HookDigEmitted++;
            return true;
        }

        // 【连钩】:站位一钩够不着(或打不到)的台子边沿,先往别处钩一下挂到半空,再钩它(GrappleSim.TryChain)。
        // 只找比单钩更远的台子(射程两倍以内),有目标时只找离目标比站位近的,离目标近的先试,最多试几个
        public static bool ChainGrapples = true;
        const int MaxChainTries = 3, MaxChainEdges = 2;
        // 一次搜索里最多现算这么多次连钩(缓存命中不算)。洞里候选台子多,不封顶的话钩爪占规划四成、展开速度慢好几倍(11-16 联机 Deepseek 现场)
        public static int MaxChainSims = 60;
        int _chainSims;
        readonly Dictionary<(int X, int Y, int Sx, int Sy, int Side), GrapplePlan> _chainCache = new();

        void Chains(AnchorPose from, in GridOverlay w, int x, int y, in PxBox start, float cx, float cy, float range, List<NavEdge> output)
        {
            int reach = (int)(range * 2 / NavUnits.TilePx) + 1;
            int ccol = (int)MathF.Floor(cx / NavUnits.TilePx), crow = (int)MathF.Floor(cy / NavUnits.TilePx);
            var tg = _ctx.Target;
            int here = tg is { } t0 ? Math.Abs(x - t0.X) + Math.Abs(y - t0.Y) : int.MaxValue;
            List<(TilePos Tile, sbyte Side, bool Platform, float D)> picks = null;
            foreach (var s in _hookSpots.In(ccol - reach, crow - reach, ccol + reach, y - GrappleSim.MinRise + 1))
            {
                float hx = s.Tile.X * NavUnits.TilePx + 8f, hy = s.Tile.Y * NavUnits.TilePx + 8f;
                float d = MathF.Sqrt((hx - cx) * (hx - cx) + (hy - cy) * (hy - cy));
                if (d > range * 2f) continue;
                // 单钩已经算过而且成了的不再连钩
                if (d <= range && _grappleCache.TryGetValue((x, y, s.Tile.X, s.Tile.Y, (int)s.Side), out var direct) && direct != null) continue;
                if (_landed.Contains(new TilePos(s.Tile.X, s.Tile.Y - 1)) || _landed.Contains(new TilePos(s.Tile.X - 1, s.Tile.Y - 1))) continue;
                if (tg is { } t1 && Math.Abs(s.Tile.X - t1.X) + Math.Abs(s.Tile.Y - t1.Y) >= here) continue;
                (picks ??= new()).Add((s.Tile, s.Side, s.Platform, d));
            }
            if (picks == null) return;
            if (tg is { } t2) picks.Sort((a, b) => (Math.Abs(a.Tile.X - t2.X) + Math.Abs(a.Tile.Y - t2.Y)).CompareTo(Math.Abs(b.Tile.X - t2.X) + Math.Abs(b.Tile.Y - t2.Y)));
            else picks.Sort((a, b) => b.D.CompareTo(a.D));

            int emitted = 0, tried = 0;
            List<GrappleSim.ChainAnchor> anchors = null;
            foreach (var s in picks)
            {
                if (emitted >= MaxChainEdges || ++tried > MaxChainTries) break;
                if (w.Edits.Count > 0 && !HookSpots.StillSpot(w, s.Tile, s.Side, s.Platform)) continue;
                var key = (x, y, s.Tile.X, s.Tile.Y, (int)s.Side);
                if (!_chainCache.TryGetValue(key, out var plan))
                {
                    if (_chainSims >= MaxChainSims) break;
                    _chainSims++;
                    bool unknown = false;
                    anchors ??= GrappleSim.Anchors(w, _profile, start);
                    plan = GrappleSim.TryChain(w, _profile, start, s.Tile, s.Side, s.Platform, ref unknown, anchors);
                    if (unknown) SawUnknown = true;
                    _chainCache[key] = plan;
                }
                if (plan == null) continue;
                var to = new TilePos(plan.LandCol, plan.LandRow);
                int fall = plan.LandRow - plan.ApexRow;
                if (!FallAllowed(fall) || !_landed.Add(to)) continue;
                if (EmitGrapple(from, w, plan, fall, output)) emitted++;
            }
        }

        const int MaxFlightEdges = 24, MaxFlightChecksEdited = 48;
        readonly List<(int Dx, int Dy, int Score)> _flightCand = new();

        // 带翅膀:按住跳飞一段再落下(JumpTable.Flight)。普通跳够得着的落点不再查,那边更准也更便宜。
        // 边照常是 Jump,执行层按 HoldTicks 按住跳,过了 JumpHeightTicks 原版自己接上翅膀
        const int MaxFlightEdits = 40, MaxFlightEditBox = 400;
        // 有修改的分支也生成飞行(11-09)。关掉就是以前的行为,离线对比用(digbench --noflyedit)
        public static bool FlightsAfterEdits = true;
        // 有修改的节点头顶这么多行全空才算飞行:挖出来的隧道、窄道里头顶就是石头,飞不起来,几千个候选落点白查
        // (11-09 离线回放:放开之后挖矿搜索里飞行占 51%,每个节点慢 3~6 倍)
        const int FlightHeadRoomRows = 3;
        bool HeadRoom(in GridOverlay w, int x, int y)
        {
            for (int row = y - _rows; row > y - _rows - FlightHeadRoomRows; row--)
                for (int col = x; col < x + _cols; col++)
                    if (w[col, row].Has(GridOverlay.BodyBlocking)) return false;
            return true;
        }
        static bool FlightsAllowed(in GridOverlay w) =>
            w.Edits.Count == 0 || FlightsAfterEdits && w.Edits.Count <= MaxFlightEdits && w.Edits.BoxArea <= MaxFlightEditBox;

        void Flights(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            var jumps = _ctx.Jumps.FromStance(w, x, y, _cols);
            var flights = jumps.Flight;
            if (flights == null) return;
            var cand = _flightCand;
            cand.Clear();
            long tq = NavProfiler.Stamp(); bool edited = w.Edits.Count > 0;
            if (edited) FlEditCalls++; else FlPlainCalls++;
            FlightLandings(w, jumps, flights, x, y, cand);
            // 离目标近的先查,凑够 MaxFlightEdges 条就停
            if (_ctx.Target != null) cand.Sort((a, b) => a.Score.CompareTo(b.Score));
            FlLand += cand.Count; if (NavProfiler.Enabled) FlLandTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tq;
            int emitted = 0, checks = 0;
            // 挖过/搭过的分支只查比现在离目标近的落点,最多查 MaxFlightChecksEdited 条轨迹。不限的话这类分支查轨迹
            // 是没修改的 10 倍(224639 回放 537 万次 vs 50 万),每次展开慢 1.7 倍。主播要的是少搭方块,挖开以后往目标飞就够了
            bool capped = edited && _ctx.Target != null;
            int here = capped ? LandScore(x, y) : 0;
            foreach (var (dx, dy, score) in cand)
            {
                if (emitted >= MaxFlightEdges) break;
                if (capped && (score >= here || checks >= MaxFlightChecksEdited)) break;
                foreach (var prim in flights.Get(dx, dy))
                {
                    FlChecks++; checks++;
                    var fit = prim.Check(w, x, y);
                    if (fit == JumpFit.Unknown) SawUnknown = true;
                    if (fit != JumpFit.Fits || !FallAllowed(prim.FallRows)) continue;
                    _draft.Begin(EdgeKind.Jump, from, AnchorPose.OnGround(x + dx, y + dy), w);
                    AddJump(prim);
                    if (Emit(output)) { emitted++; FlEmit++; break; }
                }
            }
        }
        public static long FlKeys, FlLand, FlChecks, FlEmit, FlLandTicks, FlEditCalls, FlPlainCalls;

        // 飞行落点。飞行表一个位置有几千个键,逐个查落脚 11-09 回放 224639 占 3.2 秒/12 秒(有修改也生成飞行后,挖过的分支
        // 几乎每格都要展开)。改成按行取能落脚位图的 2*FlightMaxDx+1 列(FlightWords 个字),和"这一行哪些 dx 有飞行键、
        // 没有普通跳"的掩码相与;有修改时落点框碰到修改外框的那几列逐格查。记录读格时(IsRecording)照旧逐键查,读到的格要记下来
        const int FlightWords = (2 * JumpTable.FlightMaxDx + 1 + 63) / 64;
        readonly ulong[] _flightRow = new ulong[FlightWords];

        void FlightLandings(in GridOverlay w, JumpTable jumps, JumpTable flights, int x, int y, List<(int Dx, int Dy, int Score)> cand)
        {
            if (w.IsRecording) { ScanLandings(w, jumps, flights, x, y, cand); return; }
            var v = w.View;
            var masks = FlightMasks(jumps, flights);
            var row = _flightRow;
            int lx0 = 0, lx1 = -1, ly0 = 0, ly1 = -1;
            if (w.Edits.Count > 0)
            {
                var e = w.Edits;
                lx0 = e.MinX - _cols + 1; lx1 = e.MaxX; ly0 = e.MinY - 1; ly1 = e.MaxY + _rows - 1;
            }
            int baseX = x - JumpTable.FlightMaxDx, lastX = x + JumpTable.FlightMaxDx;
            for (int r = 0; r < masks.Length / FlightWords; r++)
            {
                int dy = r + JumpTable.FlightMinDy, ly = y + dy;
                bool any = false;
                for (int k = 0; k < FlightWords; k++)
                {
                    ulong m = masks[r * FlightWords + k];
                    row[k] = m != 0 ? v.StandWord(baseX + 64 * k, ly, _cols, _rows) & m : 0;
                    any |= m != 0;
                }
                if (!any) continue;
                if (ly >= ly0 && ly <= ly1)
                    for (int lx = Math.Max(lx0, baseX), c1 = Math.Min(lx1, lastX); lx <= c1; lx++)
                    {
                        int i = lx - baseX;
                        ulong bit = 1UL << (i & 63);
                        if ((masks[r * FlightWords + (i >> 6)] & bit) == 0) continue;
                        row[i >> 6] &= ~bit;
                        if (w.StandableFast(lx, ly, _cols, _rows)) cand.Add((lx - x, dy, LandScore(lx, ly)));
                    }
                for (int k = 0; k < FlightWords; k++)
                    for (ulong b = row[k]; b != 0; b &= b - 1)
                    {
                        int i = 64 * k + System.Numerics.BitOperations.TrailingZeroCount(b);
                        cand.Add((i - JumpTable.FlightMaxDx, dy, LandScore(baseX + i, ly)));
                    }
            }
        }

        // 每行(dy)FlightWords 个字的掩码:第 i 位是 dx = i - FlightMaxDx。置位 = 有飞行键而普通跳没有这个键
        readonly Dictionary<JumpTable, ulong[]> _flightMasks = new();

        ulong[] FlightMasks(JumpTable jumps, JumpTable flights)
        {
            if (_flightMasks.TryGetValue(jumps, out var m)) return m;
            int rows = JumpTable.FlightMaxDy - JumpTable.FlightMinDy + 1;
            m = new ulong[rows * FlightWords];
            for (int r = 0; r < rows; r++)
                for (int dx = -JumpTable.FlightMaxDx; dx <= JumpTable.FlightMaxDx; dx++)
                {
                    int dy = r + JumpTable.FlightMinDy;
                    if (flights.Get(dx, dy).Count == 0 || jumps.Get(dx, dy).Count > 0) continue;
                    int i = dx + JumpTable.FlightMaxDx;
                    m[r * FlightWords + (i >> 6)] |= 1UL << (i & 63);
                }
            _flightMasks[jumps] = m;
            return m;
        }

        void ScanLandings(in GridOverlay w, JumpTable jumps, JumpTable flights, int x, int y, List<(int Dx, int Dy, int Score)> cand)
        {
            foreach (var (dx, dy) in flights.Keys)
            {
                FlKeys++;
                if (jumps.Get(dx, dy).Count > 0) continue;
                // 只看真能落脚的地方。窗口外的落点不查(普通跳那边会把"可能碰到未知格"记下来),否则每次展开都白查上千条
                if (!w.StandableFast(x + dx, y + dy, _cols, _rows)) continue;
                cand.Add((dx, dy, LandScore(x + dx, y + dy)));
            }
        }


        int LandScore(int lx, int ly) => _ctx.Target is { } t ? Math.Abs(lx - t.X) + Math.Abs(ly - t.Y) : 0;

        static bool UsesMaterial(List<NavEdge> output, int first)
        {
            for (int i = first; i < output.Count; i++) if (output[i].Consumption.KindCount > 0) return true;
            return false;
        }

        // 局部空中连接器(JumpTable.AirConnect)。只在原始视图上算、按站位缓存,每次规划最多现算 MaxAirRuns 个站位。
        // 每次 600 段、每段 6 帧,约 2~5ms;头顶 3 行不空(窄道)的站位不跑
        const int AirSpacing = 3;

        // 【同一次规划共用连接器】RoutePlanner 一次规划要跑好几轮 LabelSearch(不同权重、平滑跳跃……),每轮新建 EdgeGen。
        // 以前缓存和额度都按 EdgeGen 算,同一个站位每轮重算、额度每轮重给:11-09 测试存档地表水塘旁一次规划水里连接器跑了 124 次,
        // 12 秒预算耗光。改成按快照底图(同一次规划的几轮共用一个 GridView)共用缓存、跑过的站位和额度
        // 按(底图, 跳跃表)分:同一张图换了角色参数(测试里同一个水坑分别用翅膀/人鱼规划)额度各算各的
        sealed class LinkShare
        {
            public readonly Dictionary<long, List<JumpPrim>> Air = new(), Swim = new();
            public readonly Dictionary<long, List<JumpPrim>> SwimIce = new();   // 换冰用:薄冰当普通实心块搜出来的水里起跳(IceSwapJumps)
            public int SwimIceRuns;
            public readonly Dictionary<(long, long), List<JumpPrim>> SwimDig = new();   // 先挖再跳(DigJumps)水里起跳:在挖开的地形上搜
            public int SwimDigRuns;
            public readonly List<(int X, int Y)> AirSites = new(), SwimSites = new();
            public int AirRuns, SwimRuns;
        }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GridView, Dictionary<JumpTable, LinkShare>> _shares = new();
        LinkShare Share(in GridOverlay w, JumpTable table)
        {
            var byTable = _shares.GetValue(w.View, _ => new Dictionary<JumpTable, LinkShare>());
            lock (byTable)
            {
                if (!byTable.TryGetValue(table, out var share)) byTable[table] = share = new LinkShare();
                return share;
            }
        }
        const int MaxAirRuns = 120, AirBudget = 600, AirLandings = 24, MaxAirEdges = 8;
        public static long AirCalls, AirRunsTotal, AirFound, AirEmitted;
        public static List<(int X, int Y, int Found)> AirRunAt;   // 离线调试用

        void AirLinks(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            var jumps = _ctx.Jumps.FromStance(w, x, y, _cols);
            var flights = jumps.Flight;
            if (flights == null) return;
            AirCalls++;
            var share = Share(w, flights);
            long key = (long)x * 65536 + y;
            List<JumpPrim> prims;
            lock (share)
            if (!share.Air.TryGetValue(key, out prims))
            {
                if (share.AirRuns >= MaxAirRuns) return;
                // 离跑过的站位 AirSpacing 格以内不再跑:起点附近一片格子都能垫柱子,挨个跑会把额度在那儿用光
                // (11-09 回放 120 次全在起点 20 格内,桥头一次没轮到)。相邻站位飞得到的地方差不多,走过去就行
                // 只看找到过往目标靠近的落点的站位:没找到的旁边一格可能就飞得过去(11-09 丛林 1830 不行、1831 行)
                foreach (var (sx, sy) in share.AirSites)
                    if (Math.Abs(sx - x) <= AirSpacing && Math.Abs(sy - y) <= AirSpacing) return;
                share.AirRuns++; AirRunsTotal++;
                prims = flights.AirConnect(new GridOverlay(w.View), x, y, _ctx.Target, AirBudget, AirLandings, out _);
                AirFound += prims.Count;
                int here = LandScore(x, y);
                if (_ctx.Target == null || prims.Exists(q => LandScore(x + q.Dx, y + q.Dy) < here)) share.AirSites.Add((x, y));
                AirRunAt?.Add((x, y, prims.Count));
                share.Air[key] = prims;
            }
            if (prims.Count == 0) return;
            var order = new List<JumpPrim>(prims);
            if (_ctx.Target != null) order.Sort((a, b) => LandScore(x + a.Dx, y + a.Dy).CompareTo(LandScore(x + b.Dx, y + b.Dy)));
            int emitted = 0;
            foreach (var prim in order)
            {
                if (emitted >= MaxAirEdges) break;
                // 结果是在原始视图上搜的:这条分支挖过/搭过的格在轨迹上就重新复核(搭的块可能挡住;挖开的新路这里不找)
                if ((w.Edits.Count > 0 || prim.BreaksIce) && prim.Check(w, x, y) != JumpFit.Fits) continue;   // 落地砸冰的再查落点(薄冰不算)
                if (!FallAllowed(prim.FallRows) || !w.Standable(x + prim.Dx, y + prim.Dy, _cols, _rows)) continue;
                _draft.Begin(EdgeKind.Jump, from, AnchorPose.OnGround(x + prim.Dx, y + prim.Dy), w);
                AddJump(prim);
                if (Emit(output)) { emitted++; AirEmitted++; }
            }
        }

        // 水里起跳(11-09 主播:"在水中规划和陆地不一样,不会直接起飞")。以前人站在水底只剩放绳、垫柱子
        // (测试存档 (1852,748) 水坑:6 根绳 + 2 块柱子)。只在没修改的分支、身体格有水的站位跑,按站位缓存,每次规划最多 MaxSwimRuns 个站位
        // 每次规划最多 MaxSwimRuns 个站位、跑过的站位 SwimSpacing 格内不再跑(不管找没找到)。
        // 11-09 测试存档地表终点旁一片水塘:规划在水塘里展开一堆泡水的站位,每个都跑,一轮 124 次 × 60ms,12 秒预算耗光
        // 普通人(没翅膀、不是人鱼)多给几次:只在出水口附近跑(NearSurface/ShoreNear),湖两岸各要几次
        const int MaxWalkerSwimRuns = 10;
        const int MaxSwimRuns = 6, SwimBudget = 1500, SwimLandings = 24, MaxSwimEdges = 8, SwimSpacing = 3;
        public static long SwimRunsTotal, SwimFound, SwimEmitted;

        void SwimLinks(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            // 人鱼站在岸上、紧挨着水:也跑(只有潜游那一轮,跳进水里往目标游,见 JumpTable.SwimConnect 的 dive)
            bool wet = (w.BodyFlags(x, y, _cols, _rows) & NavCellFlags.Water) != 0;
            if (!wet && !(_profile.Merman && _ctx.Target != null
                && (w.FlagsIn(new TileRect(x - 2, y - _rows + 1, x + _cols + 1, y + 3)) & NavCellFlags.Water) != 0)) return;
            // 连接器在底图上模拟:这个站位是挖出来才有的(底图上身子塞不进去),在这里跑只会白跑、还按间距把旁边真能跑的站位挡掉
            if (w.Edits.Count > 0 && !new GridOverlay(w.View).CanOccupy(x, y, _cols, _rows)) return;
            var jumps = _ctx.Jumps.FromStance(w, x, y, _cols);
            // 只有冲刺没翅膀/二段跳时飞行表里只有冲刺原语,游泳连接器照旧用普通表
            var table = _profile.HasWings || JumpTable.Boosted(_profile) ? jumps.Flight ?? jumps : jumps;
            var share = Share(w, table);
            long key = (long)x * 65536 + y;
            List<JumpPrim> prims;
            lock (share)
            if (!share.Swim.TryGetValue(key, out prims))
            {
                if (share.SwimRuns >= (_profile.HasWings || _profile.Merman ? MaxSwimRuns : MaxWalkerSwimRuns)) return;
                // 水底挨着的几格跳得出去的地方差不多:离跑过的站位 SwimSpacing 格内不再跑(11-09 水坑现场 14 次、每次 20ms)
                foreach (var (sx, sy) in share.SwimSites)
                    if (Math.Abs(sx - x) <= SwimSpacing && Math.Abs(sy - y) <= SwimSpacing) return;
                share.SwimRuns++; SwimRunsTotal++;
                // 【蜂蜜里给 3 倍额度】(11-19 #20):蜂蜜里每帧位移 ×0.25,同样的段数还在池子里打转;测试存档 (4923,807) 9 行深蜂蜜池,
                // 1500 段一个落点都没有(规划退回垫 8 根柱子,12 秒),3000 段就有 9 个、包括实机飞出去的那条(190 帧)
                bool honey = (w.BodyFlags(x, y, _cols, _rows) & NavCellFlags.Sticky) != 0;
                prims = table.SwimConnect(new GridOverlay(w.View), x, y, _ctx.Target, honey ? SwimBudget * 3 : SwimBudget, SwimLandings, out _, dive: _profile.Merman);
                SwimFound += prims.Count;
                share.SwimSites.Add((x, y));
                share.Swim[key] = prims;
            }
            if (prims.Count == 0) return;
            var order = new List<JumpPrim>(prims);
            if (_ctx.Target != null) order.Sort((a, b) => LandScore(x + a.Dx, y + a.Dy).CompareTo(LandScore(x + b.Dx, y + b.Dy)));
            int emitted = 0;
            foreach (var prim in order)
            {
                if (emitted >= MaxSwimEdges) break;
                if (!FallAllowed(prim.FallRows) || !w.Standable(x + prim.Dx, y + prim.Dy, _cols, _rows)) continue;
                // 连接器是在底图上模拟的:这条分支挖过/搭过的话,轨迹在改动后的地图上再查一遍(挖开只会更通,搭的方块可能挡住)
                if ((w.Edits.Count > 0 || prim.BreaksIce) && prim.Check(w, x, y) != JumpFit.Fits) continue;   // 落地砸冰的再查落点(薄冰不算)
                _draft.Begin(EdgeKind.Jump, from, AnchorPose.OnGround(x + prim.Dx, y + prim.Dy), w);
                AddJump(prim);
                if (Emit(output)) { emitted++; SwimEmitted++; }
            }
        }

        // 头顶 1~MineFlyRows 行有挖得动的块、再往上 FlightHeadRoomRows 行是空的:站着把头顶挖开直接飞出去
        // (执行同 MineJumpUp,PlaceThenGoExec 先挖后跳)。11-09 测试"挖穿顶板再飞":以前只能 MineUp 垫一块平台上一格,
        // 站在平台上再飞;主播要的是能不搭就不搭
        const int MineFlyRows = 3, MaxMineFlyEdges = 8;

        void MineFly(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            if (_profile.PickPower <= 0 || !_profile.HasWings && !JumpTable.Boosted(_profile)) return;
            var jumps = _ctx.Jumps.FromStance(w, x, y, _cols);
            var flights = jumps.Flight;
            if (flights == null) return;
            int head = y - _rows, k = 0;
            while (k < MineFlyRows && RowHas(w, x, head - k, NavCellFlags.Solid)) k++;
            if (k == 0) return;   // 头顶本来就空,Flights 管
            for (int row = head - k; row > head - k - FlightHeadRoomRows; row--)
                for (int col = x; col < x + _cols; col++)
                    if (w[col, row].Has(GridOverlay.BodyBlocking)) return;
            if (!BuildAllowed(AboveUs(y))) return;
            var stance = StanceBox(from, w);
            _draft.Begin(EdgeKind.PlaceJump, from, from, w);
            if (!DigOverhead(x, head, k, stance) || _draft.Cleared == 0) return;
            var dug = _draft.World;
            if (!FlightsAllowed(dug)) return;
            var cand = _flightCand;
            cand.Clear();
            FlightLandings(dug, jumps, flights, x, y, cand);
            if (_ctx.Target != null) cand.Sort((a, b) => a.Score.CompareTo(b.Score));
            int here = LandScore(x, y), emitted = 0, checks = 0, roofTop = head - k;
            foreach (var (dx, dy, score) in cand)
            {
                if (emitted >= MaxMineFlyEdges) break;
                if (_ctx.Target != null && (score >= here || checks >= MaxFlightChecksEdited)) break;
                if (y + dy > roofTop) continue;   // 落在顶板下面的不用挖,普通飞行已经有了
                foreach (var prim in flights.Get(dx, dy))
                {
                    checks++;
                    var fit = prim.Check(dug, x, y);
                    if (fit == JumpFit.Unknown) SawUnknown = true;
                    if (fit != JumpFit.Fits || !FallAllowed(prim.FallRows)) continue;
                    _draft.Begin(EdgeKind.PlaceJump, from, AnchorPose.OnGround(x + dx, y + dy), w);
                    if (!DigOverhead(x, head, k, stance)) return;
                    AddJump(prim);
                    if (Emit(output)) { emitted++; break; }
                }
            }
        }

        bool RowHas(in GridOverlay w, int x, int row, NavCellFlags flag)
        {
            for (int col = x; col < x + _cols; col++) if (w[col, row].Has(flag)) return true;
            return false;
        }

        // 从紧挨头顶那行往上挖 k 行
        bool DigOverhead(int x, int head, int k, PxBox stance)
        {
            for (int row = head; row > head - k; row--)
                for (int col = x; col < x + _cols; col++)
                    if (_draft.World[col, row].Has(NavCellFlags.Solid) && !TryClearForMining(col, row, stance)) return false;
            return true;
        }

        // 往正上方跳,落点有支撑、但身体那几格里有挖得动的块:站着先把它们挖开再跳(执行走 PlaceThenGoExec,先挖后跳)。
        // 1105 新世界地牢 (509,1082):人在一排平台底下,平台上面隔一行是之前自己搭桥铺的一排土。跳穿平台站上去
        // 头要进那排土;MineUp 只挖紧挨头顶的两行(那两行是平台和空气,没东西挖),普通跳不挖,11 次展开就穷尽,
        // 人在那儿一直规划不动
        void MineJumpUp(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            if (_profile.PickPower <= 0) return;
            var jumps = _ctx.Jumps.FromStance(w, x, y, _cols);
            PxBox stance = default;
            bool haveStance = false;
            foreach (var (dx, dy) in jumps.Keys)
            {
                if (dx != 0 || dy > -2) continue;
                int ny = y + dy;
                if (!w.HasSupport(x, ny, _cols) || Standable(w, x, ny)) continue;   // 站得住的是普通跳
                if (!haveStance) { stance = StanceBox(from, w); haveStance = true; }
                foreach (var prim in jumps.Get(dx, dy))
                {
                    if (!FallAllowed(prim.FallRows)) continue;
                    _draft.Begin(EdgeKind.PlaceJump, from, AnchorPose.OnGround(x, ny), w);
                    bool clear = true;
                    for (int row = ny - _rows + 1; row <= ny && clear; row++)
                        for (int col = x; col < x + _cols && clear; col++)
                            if (_draft.World[col, row].Has(NavCellFlags.Solid)) clear = TryClearForMining(col, row, stance);
                    if (!clear || _draft.Cleared == 0 || !Standable(_draft.World, x, ny)) break;
                    var fit = prim.Check(_draft.World, x, y);
                    if (fit == JumpFit.Unknown) SawUnknown = true;
                    if (fit != JumpFit.Fits) continue;
                    if (!BuildAllowed(AboveUs(y))) return;
                    AddJump(prim);
                    if (Emit(output)) break;
                }
            }
        }

        // 落点周围可能有未知格。已经记过未知格,或者落点完全在已知窗口内时不用再查
        bool MayTouchUnknown(in GridOverlay w, int x, int y)
        {
            if (SawUnknown) return false;
            return w.View.HasUnknown
                || !w.View.Contains(x, y - _rows + 1) || !w.View.Contains(x + _cols - 1, y + 1);
        }

        void AddJump(JumpPrim prim)
        {
            _draft.Jump = prim;
            if (_draft.Kind != EdgeKind.RopeExit) _draft.JumpCol = _draft.From.Tile.X;
            if (_draft.HasEdits) _draft.Starts++;   // 放块和起跳是两次动作,和拆成两条边时一样计
            _draft.Ticks += prim.Ticks;
            // 落在冰上:滑停 + 走回比干地多的帧(12-01 主播"冰太滑",见 JumpPrim.IceExtraTicks)。算进耗时,规划就不爱在冰上带速落地
            if (JumpPrim.CheckIce && prim.HasIce && !prim.Swim && _draft.From.Kind == PoseKind.Ground
                && JumpPrim.FloorOf(_draft.World, _draft.From.Tile.X + prim.LandCenterCol, _draft.From.Tile.Y + prim.Dy + 1).Has(NavCellFlags.Slippery))
                _draft.Ticks += prim.IceExtraTicks;
            _draft.Feet(_draft.From.Tile.Y + prim.ApexRow);
            _draft.Feet(_draft.To.Tile.Y);
            FallEvent(prim.FallRows);
        }

        void RopeGrab(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            // 抓绳看碰撞箱中心列、(Y-8)/16 那一格有没有绳,要按着上或下,不能按着跳跃键。核对过 FindPulley
            int grabRow = y - _rows;
            for (int col = x; col < x + _cols; col++)
            {
                if (!w[col, grabRow].Has(NavCellFlags.Rope) || !TryRopeSide(w, col, y, out var side)) continue;
                var to = AnchorPose.OnRope(col, y, side);
                _draft.Begin(EdgeKind.RopeGrab, from, to, w);
                _draft.Ticks = GrabTicks;
                _draft.Require.Add(new CellExpect(new TilePos(col, grabRow), NavCellFlags.Rope, NavCellFlags.None));
                EmitWithEvents(_grabEvents, output);
            }
        }

        // 绳顶紧贴脚下平台时站着抓不到:抓绳看头顶上方那格。按住 Down 穿过平台,身子落到抓绳行就挂上。
        // 绳顶离平台再远 FallGuard 就会撤掉这个 Down。抓绳这时已经腾空,没有回收点,
        // 好在绳是一长条,按着 Down 落过去每一格都能抓
        void RopeDropIn(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            bool onPlatform = false;
            for (int col = x; col < x + _cols; col++)
            {
                var below = w[col, y + 1];
                if (below.Has(NavCellFlags.Solid)) return;
                onPlatform |= below.Has(NavCellFlags.PlatTop);
            }
            if (!onPlatform) return;

            int top = y + 2, feet = top + _rows;
            for (int col = x; col < x + _cols; col++)
            {
                if (!w[col, top].Has(NavCellFlags.Rope) || !TryRopeSide(w, col, feet, out var side)) continue;
                _draft.Begin(EdgeKind.RopeGrab, from, AnchorPose.OnRope(col, feet, side), w);
                _draft.Ticks = GrabTicks + _ctx.Jumps.FallTicks(feet - y);
                _draft.Feet(feet);
                _draft.Sweep(new BodySweep(col, y + 1, feet, OnRope: true));
                _draft.Require.Add(new CellExpect(new TilePos(col, top), NavCellFlags.Rope, NavCellFlags.None));
                for (int c = x; c < x + _cols; c++)
                    _draft.Require.Add(new CellExpect(new TilePos(c, y + 1), NavCellFlags.None, NavCellFlags.Solid));
                EmitWithEvents(_grabEvents, output);
            }
        }

        bool TryRopeSide(in GridOverlay w, int col, int feet, out RopeSide side)
        {
            foreach (var candidate in new[] { RopeSide.Center, RopeSide.Right, RopeSide.Left })
            {
                var box = AnchorPose.OnRope(col, feet, candidate).BodyBox(_profile);
                var flags = w.FlagsIn(box);
                if ((flags & NavCellFlags.Unknown) != 0) SawUnknown = true;
                if ((flags & GridOverlay.RopeBlocking) != 0) continue;
                side = candidate;
                return true;
            }
            side = RopeSide.None;
            return false;
        }

        void ExpandRope(AnchorPose from, in GridOverlay w, List<NavEdge> output)
        {
            int col = from.Tile.X, feet = from.Tile.Y;
            int anchor = feet - _rows;
            if (!w[col, anchor].Has(NavCellFlags.Rope)) return;

            int top = anchor, bottom = anchor;
            while (w[col, top - 1].Has(NavCellFlags.Rope)) top--;
            while (w[col, bottom + 1].Has(NavCellFlags.Rope)) bottom++;
            if (w[col, top - 1].Has(NavCellFlags.Unknown) || w[col, bottom + 1].Has(NavCellFlags.Unknown)) SawUnknown = true;

            RopeExits(from, w, col, feet, output);
            if (feet == bottom + _rows) RopeRelease(from, w, col, feet, output);
            if (feet == top + _rows || feet == bottom + _rows) RopeJumps(from, w, col, feet, output);

            // 长绳不逐格展开,只生成到“能下绳的行”和绳两端的边
            for (int dir = -1; dir <= 1; dir += 2)
            {
                int limit = dir < 0 ? top + _rows : bottom + _rows;
                for (int row = feet + dir; dir < 0 ? row >= limit : row <= limit; row += dir)
                {
                    if (!TryRopeSide(w, col, row, out var side)) break;
                    if (row != limit && !CanLeaveRope(w, col, row)) continue;
                    RopeClimb(from, w, col, row, side, output);
                }
            }
        }

        void RopeClimb(AnchorPose from, in GridOverlay w, int col, int row, RopeSide side, List<NavEdge> output)
        {
            int feet = from.Tile.Y, rows = Math.Abs(row - feet);
            _draft.Begin(EdgeKind.RopeClimb, from, AnchorPose.OnRope(col, row, side), w);
            _draft.Ticks = RopeTicks(rows, row < feet);
            for (int r = Math.Min(row, feet); r <= Math.Max(row, feet); r++)
                _draft.Require.Add(new CellExpect(new TilePos(col, r - _rows), NavCellFlags.Rope, NavCellFlags.None));
            _draft.Sweep(new BodySweep(col, feet, row, OnRope: true));
            Emit(output);
        }

        bool CanLeaveRope(in GridOverlay w, int col, int row)
        {
            for (int x = col - _cols; x <= col + 1; x++)
                if (Standable(w, x, row)) return true;
            return false;
        }

        void RopeExits(AnchorPose from, in GridOverlay w, int col, int row, List<NavEdge> output)
        {
            for (int x = col - _cols; x <= col + 1; x++)
            {
                if (!Standable(w, x, row)) continue;
                _draft.Begin(EdgeKind.RopeExit, from, AnchorPose.OnGround(x, row), w);
                _draft.Ticks = ExitTicks;
                Emit(output);
            }
        }

        // 绳底按 Down 滑出绳尾就脱手。挂绳时 fallStart 每帧重置,所以摔落从绳底算。实测 3 行落差不掉血
        void RopeRelease(AnchorPose from, in GridOverlay w, int col, int feet, List<NavEdge> output)
        {
            for (int x = col - _cols + 1; x <= col; x++)
            {
                if ((w.BodyFlags(x, feet, _cols, _rows) & BodyAvoid) != 0) continue;
                if (w.HasSupport(x, feet, _cols)) continue;
                if (!TryScanLanding(w, x, feet, feet, stopAtFirstSupport: true, out int land)) continue;

                _draft.Begin(EdgeKind.RopeExit, from, AnchorPose.OnGround(x, land), w);
                _draft.Ticks = ExitTicks + _ctx.Jumps.FallTicks(land - feet);
                _draft.Feet(land);
                _draft.Sweep(new BodySweep(x, feet, land, Falling: true));
                FallEvent(land - feet);
                _draft.Require.Add(new CellExpect(new TilePos(col, feet - _rows + 1), NavCellFlags.None, NavCellFlags.Rope));
                Emit(output);
            }
        }

        // 绳在崖边就断了的话,人到不了崖面高度,只能从绳端起跳。跳跃键当场脱手,给完整的一跳,
        // 实测从绳顶跳穿平台能到。挂绳时碰撞箱没对齐到格,轨迹按最近的对齐列近似
        void RopeJumps(AnchorPose from, in GridOverlay w, int col, int feet, List<NavEdge> output)
        {
            int origin = from.Side == RopeSide.Right ? col : col - 1;
            foreach (var (dx, dy) in _ctx.Jumps.Keys)
            {
                if (dy >= 0) continue;
                bool landing = Standable(w, origin + dx, feet + dy);
                if (!landing && !MayTouchUnknown(w, origin + dx, feet + dy)) continue;
                foreach (var prim in _ctx.Jumps.Get(dx, dy))
                {
                    if (prim.RunUpTiles != 0 || prim.StartSpeed != 0f) continue;
                    var fit = prim.Check(w, origin, feet);
                    if (fit == JumpFit.Unknown) SawUnknown = true;
                    if (!landing || fit != JumpFit.Fits || !FallAllowed(prim.FallRows)) continue;
                    _draft.Begin(EdgeKind.RopeExit, from, AnchorPose.OnGround(origin + dx, feet + dy), w);
                    _draft.JumpCol = origin;
                    AddJump(prim);
                    if (Emit(output)) break;
                }
            }
        }

        // 站在崖边铺绳再爬下去。绳铺到比崖面高 4 行才抓得到,绳底比落点高 4 行时脚正好到地。
        // 绳不够就让绳底高一些,松手再落,这段落差同样要过 20 格上限。
        // 这组几何实测通过:21 行高的柱顶铺 22 根绳,抓住爬到底,不掉血
        void RopeDown(AnchorPose from, in GridOverlay w, ResourceVector stock, int x, int y, int dir, List<NavEdge> output)
        {
            int rope = _ctx.Materials.RopeItem;
            int spare = stock[rope] - _ctx.Materials.Reserve[rope];
            int lip = y + 1;
            int col = dir > 0 ? x + _cols : x - 1;
            if (spare <= 0 || w[col, lip].Has(NavCellFlags.Occupied | NavCellFlags.Unknown)) return;
            if (!w[col - dir, lip].Has(NavCellFlags.Solid)) return;
            if (!TryRopeLanding(w, col, y, out int landX, out int land)) return;

            int top = lip - _rows - 1;
            int need = land - y + 1;
            int tip = top + Math.Min(spare, need) - 1;
            if (tip <= lip) return;

            int ropeEnd = tip + _rows;
            int drop = Math.Max(0, land - ropeEnd);
            if (!FallAllowed(drop)) return;

            var stance = StanceBox(from, w);
            _draft.Begin(EdgeKind.RopeDown, from, AnchorPose.OnGround(landX, land), w);
            _draft.Require.Add(new CellExpect(new TilePos(col - dir, lip), NavCellFlags.Solid, NavCellFlags.None));
            for (int row = lip; row >= top; row--)
                if (!TryPlaceRope(new TilePos(col, row), stance)) return;
            for (int row = lip + 1; row <= tip; row++)
                if (!TryExtendRope(new TilePos(col, row))) return;
            if (!BuildAllowed(_ctx.BuildToward is not { } goal || goal.Y > y)) return;

            // 抓绳是站在崖边抓的,抓不住人还在原地,不会掉下去
            _draft.Fallback = from;
            _draft.Starts = 2;
            int climbEnd = Math.Min(land, ropeEnd);
            _draft.Sweep(new BodySweep(col, y, climbEnd, OnRope: true));
            if (drop > 0) _draft.Sweep(new BodySweep(landX, ropeEnd, land, Falling: true));
            _draft.Ticks += GrabTicks + ExitTicks + RopeTicks(climbEnd - y, false) + _ctx.Jumps.FallTicks(drop);
            _draft.Event(new CostEvent(CostEventKind.RopeLine, 1));
            FallEvent(drop);
            Emit(output);
        }

        // 往下找绳够到的落点,一路上身体都要过得去
        bool TryRopeLanding(in GridOverlay w, int col, int y, out int landX, out int land)
        {
            landX = land = 0;
            for (int row = y + 1; row < y + MaxRopeRows; row++)
            {
                if (!TryRopeSide(w, col, row, out _)) return false;
                for (int x = col - _cols + 1; x <= col; x++)
                {
                    if (!Standable(w, x, row)) continue;
                    landX = x;
                    land = row;
                    return true;
                }
            }
            return false;
        }

        // 从脚下往上铺绳,边铺边爬。第一处能下绳的高度一定出一条边;目标更高时接着找,
        // 不然半路一个小台阶就把这根绳截断了。路上已有的绳接着用,不花新绳
        void RopeUp(AnchorPose from, in GridOverlay w, ResourceVector stock, int x, int y, List<NavEdge> output)
        {
            int rope = _ctx.Materials.RopeItem;
            int spare = stock[rope] - _ctx.Materials.Reserve[rope];
            if (spare <= _rows) return;

            for (int col = x; col < x + _cols; col++)
            {
                if (!w[col, y + 1].Has(NavCellFlags.Solid)) continue;

                bool emitted = false;
                int count = w[col, y].Has(NavCellFlags.Rope) ? 0 : 1;
                for (int r = y - 1; r >= y - _rows; r--)
                    if (!w[col, r].Has(NavCellFlags.Rope)) count++;

                for (int row = y - 1; ; row--)
                {
                    int top = row - _rows;
                    var cell = w[col, top];
                    if (!cell.Has(NavCellFlags.Rope)) count++;
                    if (count > spare || y - top + 1 > MaxRopeRows) break;
                    if (cell.Has(NavCellFlags.Unknown)) SawUnknown = true;
                    if (cell.Has(NavCellFlags.Unknown | NavCellFlags.Lava | NavCellFlags.Wade)
                        || (cell.Has(NavCellFlags.Occupied) && !cell.Has(NavCellFlags.Rope))) break;
                    if (!TryRopeSide(w, col, row, out _)) break;
                    if (_ctx.BuildToward is { } limit && row < limit.Y) break;

                    if (!TryRopeExit(w, col, row, out int exitX)) continue;
                    if (_ctx.BuildToward is not { } goal)
                    {
                        EmitRopeUp(from, w, col, y, row, top, exitX, output);
                        return;
                    }
                    if (!emitted || row == goal.Y) EmitRopeUp(from, w, col, y, row, top, exitX, output);
                    emitted = true;
                    if (row == goal.Y) break;
                }
            }
        }

        void EmitRopeUp(AnchorPose from, in GridOverlay w, int col, int y, int row, int top, int exitX, List<NavEdge> output)
        {
            var stance = StanceBox(from, w);
            _draft.Begin(EdgeKind.RopeUp, from, AnchorPose.OnGround(exitX, row), w);
            _draft.Require.Add(new CellExpect(new TilePos(col, y + 1), NavCellFlags.Solid, NavCellFlags.None));
            for (int r = y; r >= top; r--)
            {
                var cell = new TilePos(col, r);
                if (_draft.World[col, r].Has(NavCellFlags.Rope))
                    _draft.Require.Add(new CellExpect(cell, NavCellFlags.Rope, NavCellFlags.None));
                else if (r == y ? !TryPlaceRope(cell, stance) : !TryExtendRope(cell)) return;
            }
            if (!_draft.HasEdits) return;
            if (!BuildAllowed(AboveUs(y) && !RoadAhead(w, from.Tile.X, y))) return;

            _draft.Fallback = from;
            _draft.Starts = 2;
            _draft.Sweep(new BodySweep(col, y, row, OnRope: true));
            _draft.Ticks += GrabTicks + ExitTicks + (y - row) * RopeBuildClimbTicks;
            _draft.Event(new CostEvent(CostEventKind.RopeLine, 1));
            Emit(output);
        }

        // 【挂绳往上挖】(12-01 主播:"垂直向上挖的功能...垂直移动优先用机动饰品+钩爪,不可到达就用绳子,没绳子才垫方块")。
        // 头顶是岩石、目标在上面时,以前往上只有挖台阶(斜着走)和 MineUp(挖开头顶两行 + 脚下垫一块,一行一块)。
        // 这里:站在实地上,挑一列当绳列 c,井筒两格宽 = 绳列 + 背向出口那一侧的一列(c-d)。挂绳时原版人居中、挡着就往能去的一侧挪 6px
        // (Player.cs pulley 段 controlUp 的 SolidCollision 分支,FakeBody.ShiftSide 同一规则),两格宽爬得上去。
        // 一行行往上挖开、绳往上接一格、爬上去再挖下一行;上面有能站的地方(洞口/台子)就下绳,到目标那一行就朝出口方向 d 挖一个口子:
        // 口子那一列 c+d 挖开身高 + 头顶一行,脚下 (c+d,行+1) 原来的实心不动当落脚,站位压着绳列,下绳时只用横挪几像素。
        // 液体:井筒、旁边一列、头顶有水/岩浆/蜂蜜就不挖(挖开会灌井);贴岩浆、禁挖格 TryClearForMining 本来就不挖;
        // 沙子塌方照 ClearFallingAbove 记耗时,执行层补挖。边类型 RopeUp(执行 RopeUpExec:能挖就挖、够不着就往上爬)。
        // 花一根绳(RopeLine)而不是一行一块:Refine 的罚里绳一根 300、方块一块 900。/nav_caps {"rope_dig":false} 关
        public static bool RopeDig = true;
        const int RopeDigMaxRows = 48, RopeDigMaxCells = 110, MaxRopeDigEdges = 2;
        public static int RopeDigEmitted;
        const int NoRow = int.MinValue;

        void RopeDigUp(AnchorPose from, in GridOverlay w, ResourceVector stock, int x, int y, List<NavEdge> output)
        {
            if (!RopeDig || _profile.PickPower <= 0 || from.Kind != PoseKind.Ground) return;
            if (_ctx.Target is not { } tg || tg.Y > y - 3) return;   // 只为往上爬
            int rope = _ctx.Materials.RopeItem;
            int spare = stock[rope] - _ctx.Materials.Reserve[rope];
            if (spare <= _rows + 1) return;
            int emitted = 0;
            int want = tg.X >= x + _cols ? 1 : tg.X < x ? -1 : 1;
            foreach (int d in new[] { want, -want })
            {
                if (emitted >= MaxRopeDigEdges) break;
                // 绳列取站位朝出口那一边的列:井筒另一列就是站位的另一列,站着那几行本来就空
                int col = d > 0 ? x + _cols - 1 : x;
                if (!w[col, y + 1].Has(NavCellFlags.Solid)) continue;
                if (!RopeDigBuild(from, w, y, col, d, NoRow, false, out int naturalRow, out int notchRow, spare)) continue;
                if (naturalRow != NoRow && RopeDigBuild(from, w, y, col, d, naturalRow, false, out _, out _, spare) && RopeDigEmit(from, col, y, naturalRow, 0, output)) emitted++;
                if (notchRow != NoRow && notchRow != naturalRow && emitted < MaxRopeDigEdges
                    && RopeDigBuild(from, w, y, col, d, notchRow, true, out _, out _, spare) && RopeDigEmit(from, col, y, notchRow, d, output)) emitted++;
            }
            RopeDigEmitted += emitted;
        }

        // 井筒那一格能挖:本格、左右、头顶都没液体
        bool RopeShaftDry(int c, int r)
        {
            var world = _draft.World;
            return !world[c, r].Has(AnyLiquidFlags) && !world[c - 1, r].Has(AnyLiquidFlags) && !world[c + 1, r].Has(AnyLiquidFlags) && !world[c, r - 1].Has(AnyLiquidFlags);
        }
        const NavCellFlags AnyLiquidFlags = NavCellFlags.Water | NavCellFlags.Lava | NavCellFlags.Honey | NavCellFlags.Wade;

        bool ShaftClear(int c, int r, in PxBox stance)
        {
            var cell = _draft.World[c, r];
            if (cell.Has(NavCellFlags.Unknown)) { SawUnknown = true; return false; }
            if (!cell.Has(NavCellFlags.Solid | NavCellFlags.Occupied) || cell.Has(NavCellFlags.Rope)) return true;
            return RopeShaftDry(c, r) && TryClearForMining(c, r, stance);
        }

        // 在草稿里铺出整条挖井+绳(井筒 = col 和 col-d 两列)。exitRow = NoRow 时是"探路":一直挖到挖不动/越过目标,
        // out 出第一处自然出口行和目标那一行;否则挖到人能爬到 exitRow 为止(绳顶在头上一格,同 EmitRopeUp),notch 时再朝 d 挖口子
        bool RopeDigBuild(AnchorPose from, in GridOverlay w, int y, int col, int d, int exitRow, bool notch, out int naturalRow, out int notchRow, int spare)
        {
            naturalRow = notchRow = NoRow;
            var tg = _ctx.Target.Value;
            var ground = StanceBox(from, w);
            int side = col - d;
            _draft.Begin(EdgeKind.RopeUp, from, from, w);
            bool Found(int nat, int nr) => exitRow == NoRow && (nat != NoRow || nr != NoRow);
            // 站着那几行(井筒两列里不是站位的格)先挖开
            for (int r = y; r > y - _rows; r--)
                foreach (int c in new[] { col, side })
                    if (!ShaftClear(c, r, ground)) return false;
            if (!TryPlaceRope(new TilePos(col, y), ground)) return false;
            for (int r = y - 1; r > y - _rows; r--) if (!TryExtendRope(new TilePos(col, r))) return false;
            int used = _rows;
            for (int k = y - _rows; k >= y - _rows - RopeDigMaxRows; k--)
            {
                int feet = k + _rows;   // 绳顶接到 k 行时,人最高爬到脚在这一行
                if (exitRow == NoRow)
                {
                    if (feet <= y - 2 && naturalRow == NoRow && _draft.Cleared > 0 && TryRopeExit(_draft.World, col, feet, out _)) naturalRow = feet;
                    if (feet <= y - 2 && Math.Abs(feet - tg.Y) <= 1 && notchRow == NoRow) notchRow = feet;
                    if (naturalRow != NoRow && notchRow != NoRow || feet < tg.Y - 1) return Found(naturalRow, notchRow);
                }
                if (_ctx.BuildToward is { } limit && feet < limit.Y) return Found(naturalRow, notchRow);
                var hang = AnchorPose.OnRope(col, feet, d > 0 ? RopeSide.Left : RopeSide.Right).BodyBox(_profile);
                foreach (int c in new[] { col, side })
                    if (!ShaftClear(c, k, hang)) return Found(naturalRow, notchRow);
                if (_draft.Cleared > RopeDigMaxCells || ++used > spare) return Found(naturalRow, notchRow);
                if (_draft.World[col, k].Has(NavCellFlags.Rope)) _draft.Require.Add(new CellExpect(new TilePos(col, k), NavCellFlags.Rope, NavCellFlags.None));
                else if (!TryExtendRope(new TilePos(col, k))) return Found(naturalRow, notchRow);
                if (feet == exitRow) break;
            }
            if (exitRow == NoRow) return Found(naturalRow, notchRow);
            if (!notch) return true;
            // 口子:出口那一列 c+d 挖开身高那几行再加头顶一行(下绳是边小跳边横挪,压着头挪不动);脚下那格原来的实心当落脚
            int outer = col + d;
            if (!_draft.World[outer, exitRow + 1].Has(NavCellFlags.Solid)) return false;
            var at = AnchorPose.OnRope(col, exitRow, d > 0 ? RopeSide.Left : RopeSide.Right).BodyBox(_profile);
            for (int r = exitRow; r >= exitRow - _rows; r--)
                if (!ShaftClear(outer, r, at)) return false;
            return true;
        }

        bool RopeDigEmit(AnchorPose from, int col, int y, int row, int notchDir, List<NavEdge> output)
        {
            if (_draft.Cleared == 0) return false;   // 不用挖的是普通 RopeUp
            int exitX;
            if (notchDir > 0) exitX = col;
            else if (notchDir < 0) exitX = col - _cols + 1;
            else if (!TryRopeExit(_draft.World, col, row, out exitX)) return false;
            if (!Standable(_draft.World, exitX, row)) return false;
            if (!BuildAllowed(AboveUs(y))) return false;
            _draft.To = AnchorPose.OnGround(exitX, row);
            _draft.Feet(row);
            _draft.Require.Add(new CellExpect(new TilePos(col, y + 1), NavCellFlags.Solid, NavCellFlags.None));
            _draft.Fallback = from;
            _draft.Starts = 2;
            _draft.Sweep(new BodySweep(col, y, row, OnRope: true));
            _draft.Ticks += GrabTicks + ExitTicks + (y - row) * RopeBuildClimbTicks + (notchDir != 0 ? MineForwardOverheadTicks : 0);
            _draft.Event(new CostEvent(CostEventKind.RopeLine, 1));
            return Emit(output);
        }

        bool TryRopeExit(in GridOverlay w, int col, int row, out int exitX)
        {
            for (exitX = col - _cols; exitX <= col + 1; exitX++)
                if (Standable(w, exitX, row)) return true;
            return false;
        }

        bool TryPlaceRope(TilePos target, in PxBox stance)
        {
            var verdict = _ctx.Placement.Check(new PlacementQuery(PlaceKind.Rope, target, stance), _draft.World, _profile);
            if (verdict == PlacementVerdict.Unknown) SawUnknown = true;
            if (verdict != PlacementVerdict.Ready) return false;
            AddRope(target, EditKind.Place, stance);
            return true;
        }

        // 接在已有绳上不受手长限制:游戏会自动续到绳端
        bool TryExtendRope(TilePos target)
        {
            if (_draft.World[target.X, target.Y].Has(NavCellFlags.Unknown)
                || _draft.World[target.X, target.Y + 1].Has(NavCellFlags.Unknown)) SawUnknown = true;
            if (!TileRules.CanExtendRope(_draft.World, target)) return false;
            AddRope(target, EditKind.ExtendRope, default);
            return true;
        }

        void AddRope(TilePos target, EditKind kind, in PxBox stance)
        {
            var old = _draft.World[target.X, target.Y];
            var cell = new NavCell((old.Flags & KeptWhenCleared) | PlacedFlags(PlaceKind.Rope), PlacedMineTicks, old.LiquidAmount);
            _draft.AddEdit(new TileEdit(target, cell, kind, PlaceKind.Rope, stance));
            _draft.Ticks += RopePlaceTicks;
            _draft.UseItem(_ctx.Materials.RopeItem);
            _draft.Post.Add(new CellExpect(target, NavCellFlags.Rope, NavCellFlags.None));
        }

        static int RopeTicks(int rows, bool up)
        {
            float distance = rows * NavUnits.TilePx, moved = 0f, speed = 0f;
            float max = up ? RopeUpMaxSpeed : RopeDownMaxSpeed;
            float late = up ? 0.02f : 0.1f;
            int ticks = 0;
            while (moved < distance)
            {
                speed = MathF.Min(max, speed + (speed < 3f ? 0.2f : late));
                moved += speed;
                ticks++;
            }
            return ticks;
        }

        void Bridge(AnchorPose from, in GridOverlay w, ResourceVector stock, int x, int y, int dir, List<NavEdge> output)
        {
            int nx = x + dir;
            if (w.HasSupport(nx, y, _cols) || (w.BodyFlags(nx, y, _cols, _rows) & BodyAvoid) != 0) return;

            int near = dir > 0 ? x + 1 : x;
            int far = dir > 0 ? x + _cols : x - 1;
            var to = AnchorPose.OnGround(nx, y);
            var stance = StanceBox(from, w);
            foreach (var (kind, item) in Materials(stock))
            {
                foreach (int col in new[] { near, far })
                {
                    _draft.Begin(EdgeKind.Bridge, from, to, w);
                    _draft.Ticks = _walkTicks;
                    if (!TryPlace(kind, item, new TilePos(col, y + 1), stance)) continue;
                    if (!Standable(_draft.World, nx, y)) continue;
                    if (!BuildAllowed(TowardCol(x, dir))) return;
                    _draft.Ticks += BridgeOverheadTicks;
                    if (Emit(output)) return;
                }
            }
        }

        // 放块跳横向最远几列。默认不另外限制,按手长(TileRangeX + BlockRange)。
        // 11-05 试过限到 4 列(省搜索),提速几乎没有,还把横穿地狱直通车竖井要的那一跳砍了:
        // 井 3 格宽,桥头身体占两列,对面落点要横跳 5 列。退回手长,digbench --pjdx N 还能离线比
        public static int PlaceJumpMaxDx = 99;

        // 先在够得着的地方放一块,再跳上去。贴崖壁或靠背景墙时,一块平台能换好几行高度
        void PlaceJumps(AnchorPose from, in GridOverlay w, ResourceVector stock, int x, int y, List<NavEdge> output)
        {
            var stance = StanceBox(from, w);
            var materials = Materials(stock);
            if (materials.Count == 0) return;

            int rangeX = Math.Min(_profile.TileRangeX + _profile.BlockRange, PlaceJumpMaxDx);
            var jumps = _ctx.Jumps.FromStance(w, x, y, _cols);
            for (int dy = JumpTable.MinDy; dy <= -2; dy++)
            {
                for (int dx = -rangeX; dx <= rangeX; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    var prims = jumps.Get(dx, dy);
                    if (prims.Count == 0 || w.HasSupport(nx, ny, _cols)) continue;
                    if ((w.BodyFlags(nx, ny, _cols, _rows) & (BodyAvoid | NavCellFlags.PlatTop)) != 0) continue;
                    TryPlaceJump(from, w, x, y, dx, dy, prims, stance, materials, output);
                }
            }
        }

        void TryPlaceJump(AnchorPose from, in GridOverlay w, int x, int y, int dx, int dy,
            IReadOnlyList<JumpPrim> prims, in PxBox stance, List<(PlaceKind Kind, int Item)> materials, List<NavEdge> output)
        {
            int nx = x + dx, ny = y + dy;
            var to = AnchorPose.OnGround(nx, ny);
            foreach (var (kind, item) in materials)
            {
                for (int col = nx; col < nx + _cols; col++)
                {
                    bool placedOnce = false;
                    foreach (var prim in prims)
                    {
                        if (!FallAllowed(prim.FallRows)) continue;
                        // 第一跳照常放块(放不下就 break、未知格记 SawUnknown 都和以前一样),后面几跳先在原地形里看弧线:
                        // 确定会被挡的就不必再生成一份放了块的地形
                        if (placedOnce && prim.SurelyBlocked(w, x, y, nx, nx + _cols - 1, ny + 1)) continue;
                        _draft.Begin(EdgeKind.PlaceJump, from, to, w);
                        if (!TryPlace(kind, item, new TilePos(col, ny + 1), stance)) break;
                        placedOnce = true;
                        if (!Standable(_draft.World, nx, ny)) break;   // 站不站得住只看放的这块,和哪一跳无关
                        var fit = prim.Check(_draft.World, x, y);
                        if (fit == JumpFit.Unknown) SawUnknown = true;
                        if (fit != JumpFit.Fits) continue;
                        if (!BuildAllowed(AboveUs(y) && NotAwayFromCol(x, dx) && !RoadAhead(w, x, y))) return;
                        AddJump(prim);
                        if (Emit(output)) return;
                    }
                }
            }
        }

        // 【薄冰换实心块再跳】(11-23 主播:"希望角色能够去放置或者替换方块来防止从薄冰上掉下去")。
        // 落点脚下有薄冰、这一跳落地 vy>7 会把冰砸碎(JumpPrim.BreaksIce,普通 Jumps/Flights/SwimLinks 都不要这种跳)时:
        // 站在起跳位把落点那几格薄冰换成身上的实心块(原版换块,放置规则见 ProvisionalPlacementRules.Check),再跳。边是 PlaceJump,执行同"先放块再跳"。
        // 普通跳表、飞行表直接用(原语和地形无关,只是 Check 不收);水里起跳连接器在"薄冰当普通实心块"的地形副本上另搜一份(按站位缓存)。
        // 只在附近有薄冰、身上有实心块时跑;手长照原版(TileReach),够不着就不出这条边,退回"不当落点"。
        // 掉落(FallOff/Drop)不做:落差 4 行起才会砸冰,站在上面原版手长往下只够 3 行左右
        const int MaxIceSwapEdges = 8;
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GridView, GridView> _iceFree = new();
        public static System.Action<string> IceDbg;

        void IceSwapJumps(AnchorPose from, in GridOverlay w, ResourceVector stock, int x, int y, List<NavEdge> output)
        {
            if (_profile.IceSkate) return;
            // 手长范围(同 TileReach.InRange)里没有薄冰就不用看了:换冰都是站在起跳位换
            int rx = _profile.TileRangeX + _profile.BlockRange, ry = _profile.TileRangeY + _profile.BlockRange;
            var stance = StanceBox(from, w);
            var reachRect = new TileRect((int)(stance.Left / NavUnits.TilePx) - rx, (int)(stance.Top / NavUnits.TilePx) - ry,
                (int)(stance.Right / NavUnits.TilePx) + rx - 1, (int)(stance.Bottom / NavUnits.TilePx) + ry - 2);
            if ((w.FlagsIn(reachRect) & NavCellFlags.ThinIce) == 0) return;
            int item = -1;
            foreach (var (kind, it) in Materials(stock))
                if (kind == PlaceKind.SolidBlock) { item = it; break; }
            if (item < 0) return;
            int emitted = 0;
            IceDbg?.Invoke($"ice@({x},{y}) item{item}");

            var jumps = _ctx.Jumps.FromStance(w, x, y, _cols);
            foreach (var table in new[] { jumps, jumps.Flight })
            {
                if (table == null) continue;
                for (int dy = JumpTable.MinDy; dy <= JumpTable.MaxDy && emitted < MaxIceSwapEdges; dy++)
                    for (int dx = -JumpTable.MaxDx; dx <= JumpTable.MaxDx && emitted < MaxIceSwapEdges; dx++)
                    {
                        if (!IceUnder(w, x + dx, y + dy, stance)) continue;
                        foreach (var prim in table.Get(dx, dy))
                        {
                            if (!prim.BreaksIce || !FallAllowed(prim.FallRows)) continue;
                            if (TrySwapIceJump(from, w, x, y, prim, item, stance, output)) { emitted++; break; }
                        }
                    }
            }

            // 泡在水里:水里起跳连接器在薄冰当普通实心块的地形上搜(否则砸冰的落点在搜索里就被丢了),出边前换冰
            if (emitted >= MaxIceSwapEdges || !SwimOn || (w.BodyFlags(x, y, _cols, _rows) & NavCellFlags.Water) == 0) return;
            if (!(_profile.HasWings || _profile.Merman || NearSurface(w, x, y))) return;
            if (w.Edits.Count > 0 && !new GridOverlay(w.View).CanOccupy(x, y, _cols, _rows)) return;
            var swimTable = _profile.HasWings || JumpTable.Boosted(_profile) ? jumps.Flight ?? jumps : jumps;
            var share = Share(w, swimTable);
            long key = (long)x * 65536 + y;
            List<JumpPrim> prims;
            lock (share)
            if (!share.SwimIce.TryGetValue(key, out prims))
            {
                if (share.SwimIceRuns >= MaxWalkerSwimRuns) return;
                share.SwimIceRuns++;
                var iceFree = _iceFree.GetValue(w.View, IceFree);
                prims = swimTable.SwimConnect(new GridOverlay(iceFree), x, y, _ctx.Target, SwimBudget, SwimLandings, out _, dive: _profile.Merman);
                share.SwimIce[key] = prims;
            }
            foreach (var prim in prims)
            {
                if (emitted >= MaxIceSwapEdges) break;
                if (!prim.BreaksIce || !IceUnder(w, x + prim.Dx, y + prim.Dy, stance) || !FallAllowed(prim.FallRows)) continue;
                if (TrySwapIceJump(from, w, x, y, prim, item, stance, output)) emitted++;
            }
        }

        // 站位 (x,y) 脚下有薄冰,而且站在起跳位够得着(同放置规则的手长)。够不着的落点不必再扫原语
        bool IceUnder(in GridOverlay w, int x, int y, in PxBox stance)
        {
            int reach = _profile.BlockRange;
            for (int col = x; col < x + _cols; col++)
                if (w[col, y + 1].Has(NavCellFlags.ThinIce)
                    && TileReach.InRange(stance, new TilePos(col, y + 1), _profile.TileRangeX + reach, _profile.TileRangeY + reach)) return true;
            return false;
        }

        // 把落地那一刻踩着的薄冰格换成实心块,在换过的地形上复核这一跳
        bool TrySwapIceJump(AnchorPose from, in GridOverlay w, int x, int y, JumpPrim prim, int item, in PxBox stance, List<NavEdge> output)
        {
            var to = AnchorPose.OnGround(x + prim.Dx, y + prim.Dy);
            _draft.Begin(EdgeKind.PlaceJump, from, to, w);
            bool any = false;
            for (int col = prim.LandMinCol; col <= prim.LandMaxCol; col++)
            {
                var t = new TilePos(x + col, y + prim.Dy + 1);
                if (!_draft.World[t.X, t.Y].Has(NavCellFlags.ThinIce)) continue;
                if (!TryPlace(PlaceKind.SolidBlock, item, t, stance)) { IceDbg?.Invoke($"  place fail ({t.X},{t.Y}) dx{prim.Dx} dy{prim.Dy}"); return false; }
                any = true;
            }
            if (!any || prim.Check(_draft.World, x, y) != JumpFit.Fits || !Standable(_draft.World, x + prim.Dx, y + prim.Dy)) { IceDbg?.Invoke($"  reject dx{prim.Dx} dy{prim.Dy} any{any} fit{prim.Check(_draft.World, x, y)}"); return false; }
            IceDbg?.Invoke($"  emit dx{prim.Dx} dy{prim.Dy}");
            AddJump(prim);
            return Emit(output);
        }

        // 【先挖掉落点头顶的檐口再跳过去】(11-23 狩猎复测 P145Combat 14:38,snaps/dig_jump_1123.json):人在水坑 (2323,798),
        // 坑口 4 格宽,左边进房间的口子 (2320~2321,793) 檐口压到离地板 2 行,人 2.6 格高站不进 (2321,795);
        // 从水里推墙上台阶也要头顶三格空,不挖就没有任何走法。挖格的边(MineForward 这些)只挖"往前走那一步"身体要占的格,
        // 隔着坑跳过去的落点没人管,12 秒展开 3391 个点往右边山上绕。
        // 这里:人泡在水里(浅水站位也算),落点脚下站得住、身体只被 1~2 格挖得动的实心压着时,站在起跳位(手长够得着)
        // 先挖掉它们和落点头顶那一行(总共不超过 MaxDigJumpCells),在挖过的地形上跑水里起跳连接器复核这一跳。
        // 边是 PlaceJump(只有 Clear),执行同"先改地形再跳"(PlaceThenGoExec 站着挖完再跳)。只朝目标那边出
        const int MaxDigJumpCells = 4, MaxDigJumpEdges = 4;

        void DigJumps(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            // 只做泡在水里(浅水站位也算)的:干地跳碰水就作废,只能走水里起跳连接器,见 SwimDigJumps。
            // 干地上也试过同一招(挖落点身上 1~2 格再跳),只有镐的爬坡/竖井场景搜索分叉太多、3 条老回归变差,撤了
            if (_profile.PickPower <= 0 || !SwimOn || (w.BodyFlags(x, y, _cols, _rows) & NavCellFlags.Water) == 0) return;
            SwimDigJumps(from, w, x, y, StanceBox(from, w), output);
        }

        // 落点 (x,y) 脚下站得住,身体格里只有 1~2 格挖得动、手长够得着的实心(别的都空着)
        bool LandingNeedsDig(in GridOverlay w, int x, int y, in PxBox stance)
        {
            if (!w.HasSupport(x, y, _cols)) return false;
            int solid = 0;
            for (int r = y - _rows + 1; r <= y; r++)
                for (int c = x; c < x + _cols; c++)
                {
                    var cell = w[c, r];
                    if (cell.Has(NavCellFlags.Unknown)) return false;
                    if (!cell.Has(NavCellFlags.Solid)) { if ((cell.Flags & BodyAvoid) != 0) return false; continue; }
                    if (++solid > 2 || !TileRules.CanClear(w, new TilePos(c, r), _profile)
                        || !TileReach.InRange(stance, new TilePos(c, r), _profile.TileRangeX, _profile.TileRangeY)) return false;
                }
            return solid > 0;
        }

        // 水里(浅水)站位的先挖再跳:落点身上的实心、加上落点头顶那一行(挖得动、够得着的)先挖掉,
        // 在挖过的地形上跑水里起跳连接器(目标就是这个落点),搜到正好落在那儿的跳才出边。按 (站位,落点) 缓存、每次规划限次数。
        // 头顶那行也挖:落点头顶紧贴实心时只有 6 像素的余量(人 42 像素高),连接器几乎搜不到,实机也不稳
        void SwimDigJumps(AnchorPose from, in GridOverlay w, int x, int y, in PxBox stance, List<NavEdge> output)
        {
            if (!(_profile.HasWings || _profile.Merman || NearSurface(w, x, y))) return;
            if (w.Edits.Count > 0) return;   // 缓存按原始地形,前面改过地形的不做
            var jumps = _ctx.Jumps.FromStance(w, x, y, _cols);
            var swimTable = _profile.HasWings || JumpTable.Boosted(_profile) ? jumps.Flight ?? jumps : jumps;
            var share = Share(w, swimTable);
            int emitted = 0;
            for (int dy = -4; dy <= 1 && emitted < MaxDigJumpEdges; dy++)
                for (int dx = -4; dx <= 4 && emitted < MaxDigJumpEdges; dx++)
                {
                    if (dx == 0 || !NotAwayFromCol(x, Math.Sign(dx))) continue;
                    int tx = x + dx, ty = y + dy;
                    if (!LandingNeedsDig(w, tx, ty, stance)) continue;
                    var dig = new List<TilePos>();
                    for (int r = ty - _rows; r <= ty; r++)
                        for (int c = tx; c < tx + _cols; c++)
                        {
                            var cell = w[c, r];
                            if (!cell.Has(NavCellFlags.Solid)) continue;
                            var t = new TilePos(c, r);
                            bool body = r > ty - _rows;
                            if (TileRules.CanClear(w, t, _profile) && TileReach.InRange(stance, t, _profile.TileRangeX, _profile.TileRangeY)) dig.Add(t);
                            else if (body) { dig = null; break; }
                        }
                    if (dig == null || dig.Count == 0 || dig.Count > MaxDigJumpCells) continue;
                    var key = ((long)x * 65536 + y, (long)tx * 65536 + ty);
                    List<JumpPrim> prims;
                    lock (share)
                    if (!share.SwimDig.TryGetValue(key, out prims))
                    {
                        if (share.SwimDigRuns >= MaxWalkerSwimRuns) return;
                        share.SwimDigRuns++;
                        var dug = new GridOverlay(w.View);
                        foreach (var t in dig) dug = dug.With(t.X, t.Y, new NavCell(dug[t.X, t.Y].Flags & KeptWhenCleared, 0, dug[t.X, t.Y].LiquidAmount));
                        prims = new List<JumpPrim>();
                        foreach (var p in swimTable.SwimConnect(dug, x, y, new TilePos(tx, ty), SwimBudget, SwimLandings, out _, dive: _profile.Merman))
                            if (p.Dx == dx && p.Dy == dy) prims.Add(p);
                        share.SwimDig[key] = prims;
                    }
                    foreach (var prim in prims)
                    {
                        if (!FallAllowed(prim.FallRows)) continue;
                        _draft.Begin(EdgeKind.PlaceJump, from, AnchorPose.OnGround(tx, ty), w);
                        bool ok = true;
                        foreach (var t in dig) if (!TryClear(t, stance)) { ok = false; break; }
                        if (!ok || prim.Check(_draft.World, x, y) != JumpFit.Fits || !Standable(_draft.World, tx, ty)) continue;
                        AddJump(prim);
                        if (Emit(output)) { emitted++; break; }
                    }
                }
        }

        // 薄冰位去掉的地形副本(当普通实心块),给连接器搜换冰的跳用
        static GridView IceFree(GridView v)
        {
            var cells = new NavCell[v.Width * v.Height];
            for (int yy = 0; yy < v.Height; yy++)
                for (int xx = 0; xx < v.Width; xx++)
                {
                    var c = v[v.OriginX + xx, v.OriginY + yy];
                    cells[yy * v.Width + xx] = c.Has(NavCellFlags.ThinIce) ? c with { Flags = c.Flags & ~NavCellFlags.ThinIce } : c;
                }
            return new GridView(v.OriginX, v.OriginY, v.Width, v.Height, cells, v.Version);
        }

        // 跳起来,脚越过目标格后放在脚下,落上去。失败时落回原来的支撑面。
        // 头顶被挡住时就是 MineUp:站着先把身体要升过的两行挖开,其余一样
        void PillarUp(AnchorPose from, in GridOverlay w, ResourceVector stock, int x, int y, List<NavEdge> output)
        {
            bool open = (w.BodyFlags(x, y - 1, _cols, _rows) & BodyAvoid) == 0
                && (w.BodyFlags(x, y - 2, _cols, _rows) & BodyAvoid) == 0;

            var to = AnchorPose.OnGround(x, y - 1);
            var ground = StanceBox(from, w);
            var stance = AnchorPose.OnGround(x, y - 2).BodyBox(_profile);
            foreach (var (kind, item) in Materials(stock))
            {
                for (int col = x; col < x + _cols; col++)
                {
                    if (!w[col, y + 1].IsSupport) continue;
                    _draft.Begin(open ? EdgeKind.PillarUp : EdgeKind.MineUp, from, to, w);
                    _draft.Ticks = PillarJumpTicks;
                    _draft.Fallback = from;
                    _draft.Feet(y - 2);
                    _draft.Feet(y - 1);
                    _draft.Sweep(new BodySweep(x, y - 2, y - 1));
                    _draft.Require.Add(new CellExpect(new TilePos(col, y + 1), NavCellFlags.Solid | NavCellFlags.PlatTop, NavCellFlags.None));
                    if (!open && !DigHeadroom(x, y, ground)) return;
                    if (!TryPlace(kind, item, new TilePos(col, y), stance)) continue;
                    if (!Standable(_draft.World, x, y - 1)) continue;
                    if (!BuildAllowed(AboveUs(y) && !RoadAhead(w, x, y))) return;
                    if (Emit(output)) break;
                }
            }
        }

        // 跳的时候脚要升到 y-2 行,头顶要空到身高再往上一行
        bool DigHeadroom(int x, int y, in PxBox stance)
        {
            for (int row = y - _rows; row >= y - _rows - 1; row--)
                for (int col = x; col < x + _cols; col++)
                    if (!TryClearForMining(col, row, stance)) return false;
            return _draft.Cleared > 0
                && ((_draft.World.BodyFlags(x, y - 1, _cols, _rows) | _draft.World.BodyFlags(x, y - 2, _cols, _rows)) & BodyAvoid) == 0;
        }

        void MineForward(AnchorPose from, in GridOverlay w, int x, int y, int dir, List<NavEdge> output)
        {
            int nx = x + dir;
            int lead = dir > 0 ? x + _cols : x - 1;
            var stance = StanceBox(from, w);
            _draft.Begin(EdgeKind.MineForward, from, AnchorPose.OnGround(nx, y), w);
            _draft.Ticks = _walkTicks;
            for (int row = y; row > y - _rows; row--)
                if (!TryClearForMining(lead, row, stance)) return;
            if (_draft.Cleared == 0 || !StandableWading(_draft.World, nx, y)) return;
            _draft.Ticks += MineForwardOverheadTicks;

            // 还要往上时只挖台阶,到了目标高度才横挖。先横后上和先上后横的挖法地形不同,
            // 互不支配,不定顺序的话 10 格宽高就有十几万种组合
            if (BuildAllowed(TowardCol(x, dir) && !NeedsToRise(y))) Emit(output);
        }

        // 挖出下一级台阶要清的是身体抬高一行的通道,不是只挖头顶一格
        void MineStairUp(AnchorPose from, in GridOverlay w, int x, int y, int dir, List<NavEdge> output)
        {
            int nx = x + dir;
            var stance = StanceBox(from, w);
            _draft.Begin(EdgeKind.MineStairUp, from, AnchorPose.OnGround(nx, y - 1), w);
            _draft.Ticks = StepUpTicks;
            _draft.Feet(y - 1);
            _draft.Sweep(new BodySweep(x, y - 1, y - 1));
            int first = Math.Min(x, nx), last = Math.Max(x, nx) + _cols - 1;
            for (int col = first; col <= last; col++)
                for (int row = y - _rows; row <= y - 1; row++)
                    if (!TryClearForMining(col, row, stance)) return;
            if (_draft.Cleared == 0 || !StandableWading(_draft.World, nx, y - 1)) return;
            if ((_draft.World.BodyFlags(x, y - 1, _cols, _rows) & BodyAvoid) != 0) return;
            // 和 StepUp 一样,台阶那格得是实心的。平台游戏不会自动迈上去,人走到位了还站在原地
            int lead = dir > 0 ? x + _cols : x - 1;
            if (!_draft.World[lead, y].Has(NavCellFlags.Solid)) return;
            // 脚陷在半砖里(同 CanStepUp):整格台阶实际要迈 24 像素,原版 StepUp 只认 16,人贴着台阶原地走
            // (11-23 水坑 (2322,796) 站在半砖 (2322,797) 上往左挖台阶,离线出了这条边,实机迈不上去)
            if (SunkInHalfBlock(_draft.World, x, y, lead)) return;
            _draft.Require.Add(new CellExpect(new TilePos(lead, y), NavCellFlags.Solid, NavCellFlags.None));

            // 台阶只朝一个方向挖,越过目标列也继续,到目标高度再走回来。
            // 不能回折:上一段挖出的空腔把下一级的落脚点也挖掉了,回折处要跳 3 行 3 列,
            // 那种跳法头顶要清到手够不着的高度。所以爬 N 行至少要 N 列岩体
            // 这些限制只属于“朝目标”这一轮,放开限制时两个方向都要生成
            if (_ctx.BuildToward is not { } goal) { Emit(output); return; }
            bool pastGoal = (goal.X - x) * _ctx.StairDirection < 0;
            if (BuildAllowed(goal.Y < y && dir == _ctx.StairDirection && (pastGoal || !RoadAhead(w, x, y))))
                Emit(output);
        }

        void MineDown(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            var stance = StanceBox(from, w);
            _draft.Begin(EdgeKind.MineDown, from, AnchorPose.OnGround(x, y + 1), w);
            _draft.Ticks = _ctx.Jumps.FallTicks(1);
            _draft.Feet(y + 1);
            for (int col = x; col < x + _cols; col++)
                if (!TryClearForMining(col, y + 1, stance)) return;
            if (_draft.Cleared == 0) return;
            if (!Standable(_draft.World, x, y + 1)) { MineDropIn(from, w, x, y, output); return; }
            if (BuildAllowed(_ctx.BuildToward is not { } goal || goal.Y > y)) Emit(output);
        }

        // 【挖开脚下掉下去】MineDown 要求挖完还站得住,脚下一层地板、下面是空洞的就一条边都没有:
        // 11-08 测试存档竖井出口 (3313,519) 脚下一层石头,下面一条竖道通到 546,目标就在下面 27 行,
        // 12 秒展开 2 万个节点(头顶那片大空洞里飞来飞去)也搜不出来,5 次走廊重算全失败。
        // 这里挖掉脚下那一层,往下找第一个落点,出一条带挖格的 Fall 边;执行是 FallExec:站着对脚下那格挥镐,挖开就掉。
        // 写法照 FallThroughCracked
        void MineDropIn(AnchorPose from, in GridOverlay w, int x, int y, List<NavEdge> output)
        {
            if (from.Kind != PoseKind.Ground) return;
            var stance = StanceBox(from, w);
            var world = w;
            var dug = new List<(TilePos Tile, NavCell Cell, int Ticks)>();
            for (int col = x; col < x + _cols; col++)
            {
                var t = new TilePos(col, y + 1);
                var c = world[t.X, t.Y];
                if (!c.Has(NavCellFlags.Solid | NavCellFlags.PlatTop)) continue;
                if (!TileRules.CanClear(world, t, _profile)) return;
                var cleared = new NavCell(c.Flags & KeptWhenCleared, 0, c.LiquidAmount);
                dug.Add((t, cleared, Math.Max(1, (int)c.MineTicks)));
                world = world.With(t.X, t.Y, cleared);
            }
            if (dug.Count == 0 || world.HasSupport(x, y, _cols)) return;
            if (!TryScanLanding(world, x, y, y, stopAtFirstSupport: true, out int land)) return;
            if (!BuildAllowed(_ctx.BuildToward is not { } goal || goal.Y > y)) return;

            _draft.Begin(EdgeKind.Fall, from, AnchorPose.OnGround(x, land), w);
            foreach (var d in dug)
            {
                _draft.AddEdit(new TileEdit(d.Tile, d.Cell, EditKind.Clear, Stance: stance));
                _draft.ClearTicks += d.Ticks;
                _draft.Cleared++;
                _draft.Event(new CostEvent(CostEventKind.TileCleared, d.Ticks));
                _draft.Post.Add(new CellExpect(d.Tile, NavCellFlags.None, NavCellFlags.Solid | NavCellFlags.PlatTop));
            }
            _draft.Ticks = _ctx.Jumps.FallTicks(land - y);
            _draft.Feet(land);
            _draft.Sweep(new BodySweep(x, y, land, Falling: true));
            FallEvent(land - y);
            Emit(output);
        }

        bool BuildAllowed(bool helps)
        {
            if (helps) return true;
            SkippedBuildEdges = true;
            return false;
        }

        bool TowardCol(int x, int dir) => _ctx.BuildToward is not { } goal || dir * (goal.X - x) > 0;

        bool AboveUs(int y) => _ctx.BuildToward is not { } goal || goal.Y < y;

        bool NeedsToRise(int y) => _ctx.BuildToward is { } goal && goal.Y < y;

        // 朝目标的路还走得通就不施工。只有被挡住时才在这里垫高或挖,
        // 否则每一列都能开工,地形不同的标签互不支配,状态数按组合爆炸
        bool RoadAhead(in GridOverlay w, int x, int y)
        {
            if (_ctx.BuildToward is not { } goal || (goal.X >= x && goal.X < x + _cols)) return false;
            int dir = goal.X > x ? 1 : -1;
            return w.Walkable(x + dir, y, _cols, _rows) || CanStepUp(w, x, y, dir);
        }

        // 目标在哪边就只往哪边施工,已经对准目标列时两边都行。这条砍掉了左右交替的组合
        bool NotAwayFromCol(int x, int dir) => _ctx.BuildToward is not { } goal || dir * (goal.X - x) >= 0;

        bool Standable(in GridOverlay w, int x, int y) => w.Standable(x, y, _cols, _rows);
        // 贴地走的边(StepUp/MineForward/MineStairUp)的终点:身子里的水上漂液面不挡,见 GridOverlay.StandableWading。
        // 前置复核(NavEdge.PreconditionsHold/WhyNot)按 NavEdge.WadesToEnd 用同一个判定
        bool StandableWading(in GridOverlay w, int x, int y) => w.StandableWading(x, y, _cols, _rows);

        // 施工时的碰撞箱。脚陷在半砖或斜坡上时比站位低,脚下这一行放方块会压着身体
        // 身体脚那一行或脚下那一行(身体横跨的几列)有地面斜块(◣ ◢)
        bool OnFloorSlope(in GridOverlay w, int x, int y)
        {
            for (int c = x; c < x + _cols; c++)
                for (int r = y; r <= y + 1; r++)
                {
                    var cell = w[c, r];
                    if (cell.Has(NavCellFlags.Solid) && cell.Shape is TileShape.SlopeDownLeft or TileShape.SlopeDownRight) return true;
                }
            return false;
        }

        PxBox StanceBox(AnchorPose from, in GridOverlay w)
        {
            var box = from.BodyBox(_profile);
            if (from.Kind != PoseKind.Ground) return box;
            return box with { Top = box.Top + JumpTable.DropAt(w, from.Tile.X, from.Tile.Y, _cols) };
        }

        // 可用的施工材料,平台优先:从下面能穿过去,还能当回程的路
        List<(PlaceKind Kind, int Item)> Materials(ResourceVector stock)
        {
            var materials = new List<(PlaceKind, int)>(2);
            var whitelist = _ctx.Materials;
            if (HasSpare(stock, whitelist.PlatformItem))
                materials.Add((PlaceKind.Platform, whitelist.PlatformItem));
            foreach (int item in whitelist.SolidItems)
            {
                if (!HasSpare(stock, item)) continue;
                materials.Add((PlaceKind.SolidBlock, item));
                break;
            }
            return materials;
        }

        bool HasSpare(ResourceVector stock, int item) =>
            stock[item] - _ctx.Materials.Reserve[item] >= 1;

        bool TryPlace(PlaceKind kind, int item, TilePos target, in PxBox stance)
        {
            var query = new PlacementQuery(kind, target, stance);
            var verdict = _ctx.Placement.Check(query, _draft.World, _profile);
            if (verdict == PlacementVerdict.NeedClear)
            {
                if (!TryClear(target, stance)) return false;
                verdict = _ctx.Placement.Check(query, _draft.World, _profile);
            }
            if (verdict == PlacementVerdict.Unknown) SawUnknown = true;
            if (verdict != PlacementVerdict.Ready) return false;

            var old = _draft.World[target.X, target.Y];
            var cell = new NavCell(
                (old.Flags & KeptWhenCleared & ~NavCellFlags.Lava) | PlacedFlags(kind),
                PlacedMineTicks,
                old.LiquidAmount);
            _draft.AddEdit(new TileEdit(target, cell, EditKind.Place, kind, stance));
            _draft.Ticks += PlaceTicks;
            _draft.UseItem(item);
            // 不加进 Ticks:Ticks 是真实耗时,执行层的超时和 SmoothJumps 的比较都用它
            _draft.Event(new CostEvent(CostEventKind.BlockPlaced, 1));
            // 放进水里、或者正下方两格内是水(水面上铺桥、水底垫柱子):另记一笔,价格表 PerWetBlockPlaced 加价。
            // 一两格的小水洼不算(WaterClearance.SmallWaterCells 那种,踩过去就行)
            if (SwimOn && WetPlacement(_draft.World, target)) _draft.Event(new CostEvent(CostEventKind.WetBlockPlaced, 1));
            _draft.Post.Add(new CellExpect(target, PlacedFlags(kind) & ~NavCellFlags.Occupied, NavCellFlags.None));
            return true;
        }

        static bool WetPlacement(in GridOverlay w, TilePos t)
        {
            int at = -1;
            for (int k = 0; k <= 2; k++)
                if (w[t.X, t.Y + k].Has(NavCellFlags.Water)) { at = t.Y + k; break; }
            if (at < 0) return false;
            // 周围 5×5(以碰到的那格水为中心)里水不少于 6 格才算一片水,同 TileRules.WetOrNextToWater 的意思
            int n = 0;
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                    if (w[t.X + dx, at + dy].Has(NavCellFlags.Water) && ++n >= 6) return true;
            return false;
        }

        static NavCellFlags PlacedFlags(PlaceKind kind) => kind switch
        {
            PlaceKind.Platform => NavCellFlags.PlatTop | NavCellFlags.Occupied,
            PlaceKind.SolidBlock => NavCellFlags.Solid | NavCellFlags.Occupied,
            _ => NavCellFlags.Rope | NavCellFlags.Occupied
        };

        // 空格直接算通过。Cleared 只数真正清掉的格
        bool TryClearForMining(int x, int y, in PxBox stance)
        {
            var cell = _draft.World[x, y];
            if (cell.Has(NavCellFlags.Unknown)) { SawUnknown = true; return false; }
            if (!cell.Has(NavCellFlags.Occupied | NavCellFlags.Solid)) return true;
            // 【不实心的家具不用清,身子穿得过去】(11-23 地下狩猎 (2306,743):左边一个 1×2 的罐子/钟乳石(Furniture),
            // 往前挖、挖台阶都要求先清掉它,可家具 CanClear=false,边整条作废;人站在湖上的小凹里只剩左右走两条边,8.6 万节点搜不出去)。
            // 走路本来就能穿过这些格(PathForbidden 不含它们),挖的时候也一样:不算改动,执行层也不去挖。只放宽不实心的家具;平台/门/绳/草/树照旧
            if (cell.Has(NavCellFlags.Furniture) && !cell.Has(NavCellFlags.Solid | NavCellFlags.PlatTop | NavCellFlags.Door | NavCellFlags.Rope | NavCellFlags.Cut | NavCellFlags.Axe)
                && (cell.Flags & GridOverlay.PathForbidden) == 0) return ClearFallingAbove(x, y, stance);
            return ClearFallingAbove(x, y, stance) && TryClear(new TilePos(x, y), stance);
        }

        // 沙子下面一空就塌,把刚挖开的格又填上,人一直过不去(1101 (3034,665) 同一格跑了 7 趟)。
        // 从顶上往下挖就不塌。堆得比手够得着还高时清不到顶,只能挖开让它塌,塌多少挖多少,
        // 执行层补挖。这样慢,所以整根都算进耗时,搜索会优先往下挖穿了再横走
        bool ClearFallingAbove(int x, int y, in PxBox stance)
        {
            int top = y;
            while (_draft.World[x, top - 1].Has(NavCellFlags.Falling)) top--;
            if (top == y) return true;
            if (TileReach.InRange(stance, new TilePos(x, top), _profile.TileRangeX, _profile.TileRangeY))
            {
                for (int row = top; row < y; row++)
                    if (!TryClear(new TilePos(x, row), stance)) return false;
                return true;
            }
            if (y - top > MaxCollapseRows) return false;
            for (int row = top; row < y; row++)
            {
                int ticks = Math.Max(1, (int)_draft.World[x, row].MineTicks);
                _draft.ClearTicks += ticks;
                _draft.Event(new CostEvent(CostEventKind.TileCleared, ticks));
            }
            return true;
        }

        bool TryClear(TilePos tile, in PxBox stance)
        {
            var cell = _draft.World[tile.X, tile.Y];
            if (!TileRules.CanClear(_draft.World, tile, _profile)) return false;

            // 【1.4.4待核实】挖掘范围还要算工具自身的 tileBoost,这里按 0
            if (!TileReach.InRange(stance, tile, _profile.TileRangeX, _profile.TileRangeY)) return false;

            int ticks = Math.Max(1, (int)cell.MineTicks);
            _draft.AddEdit(new TileEdit(tile, new NavCell(cell.Flags & KeptWhenCleared, 0, cell.LiquidAmount),
                EditKind.Clear, Stance: stance));
            _draft.ClearTicks += ticks;
            _draft.Cleared++;
            _draft.Event(new CostEvent(CostEventKind.TileCleared, ticks));
            if (cell.Has(NavCellFlags.Spike)) _draft.Event(new CostEvent(CostEventKind.HazardCleared, 1));
            _draft.Post.Add(new CellExpect(tile, NavCellFlags.None, NavCellFlags.Solid | NavCellFlags.PlatTop));
            return true;
        }

        void EmitSimple(EdgeKind kind, AnchorPose from, AnchorPose to, int ticks, CostEvent[] events,
            int minY, int maxY, List<NavEdge> output, BodySweep[] sweeps = null, CellExpect[] require = null)
        {
            if (!InsideEnvelope(from.Tile.Y, minY, maxY)) return;
            output.Add(new NavEdge
            {
                Kind = kind,
                From = from,
                To = to,
                Ticks = ticks,
                Consumption = ResourceVector.Empty,
                Events = events,
                Edits = NoEdits,
                FeetRows = new[] { from.Tile.Y, to.Tile.Y },
                MinY = minY,
                MaxY = maxY,
                Require = require ?? NoExpect,
                Sweeps = sweeps ?? Array.Empty<BodySweep>(),
                Post = new Postcondition(to, NoExpect),
                BodyCols = _cols,
                BodyRows = _rows
            });
        }

        void EmitWithEvents(CostEvent[] events, List<NavEdge> output)
        {
            if (Admissible()) output.Add(_draft.Build(events, Consumption(), _cols, _rows));
        }

        bool Emit(List<NavEdge> output)
        {
            if (!Admissible()) return false;
            output.Add(_draft.Build(_draft.BuildEvents(), Consumption(), _cols, _rows));
            return true;
        }

        bool Admissible() => InsideEnvelope(_draft.From.Tile.Y, _draft.MinY, _draft.MaxY);

        bool InsideEnvelope(int fromY, int minY, int maxY)
        {
            bool inside = _ctx.Envelope.AllowsEdge(fromY, minY, maxY);
            HitEnvelope |= !inside;
            return inside;
        }

        ResourceVector Consumption()
        {
            if (_draft.Item < 0) return ResourceVector.Empty;
            long key = (long)_draft.Item << 32 | (uint)_draft.ItemCount;
            if (!_consumption.TryGetValue(key, out var used))
            {
                used = ResourceVector.From(new[] { new KeyValuePair<int, int>(_draft.Item, _draft.ItemCount) });
                _consumption[key] = used;
            }
            return used;
        }

        // 正在拼装的边。TryPlace、TryClear 往里累加,失败就整条丢弃
        sealed class Draft
        {
            public readonly List<CellExpect> Require = new();
            public readonly List<CellExpect> Post = new();
            readonly List<TileEdit> _edits = new();
            readonly List<CostEvent> _events = new();
            readonly List<BodySweep> _sweeps = new();
            readonly List<int> _rows = new(4);

            public EdgeKind Kind;
            public AnchorPose From;
            public AnchorPose To;
            public GridOverlay World;
            public JumpPrim Jump;
            public GrapplePlan Grapple;
            public int JumpCol;
            public AnchorPose? Fallback;
            public int Ticks;
            public int ClearTicks;
            public int Cleared;
            public int Item;
            public int ItemCount;
            public int Starts;    // 这条边里真实发生的动作启动次数
            public int MinY;
            public int MaxY;

            public bool HasEdits => _edits.Count > 0;

            public void Begin(EdgeKind kind, AnchorPose from, AnchorPose to, in GridOverlay world)
            {
                Require.Clear();
                Post.Clear();
                _edits.Clear();
                _events.Clear();
                _sweeps.Clear();
                _rows.Clear();
                Starts = 1;
                Kind = kind;
                From = from;
                To = to;
                World = world;
                Jump = null;
                Grapple = null;
                Fallback = null;
                Ticks = 0;
                ClearTicks = 0;
                Cleared = 0;
                Item = -1;
                ItemCount = 0;
                MinY =Math.Min(from.Tile.Y, to.Tile.Y);
                MaxY = Math.Max(from.Tile.Y, to.Tile.Y);
                _rows.Add(from.Tile.Y);
            }

            public void Feet(int row)
            {
                MinY = Math.Min(MinY, row);
                MaxY = Math.Max(MaxY, row);
                if (_rows[_rows.Count - 1] != row) _rows.Add(row);
            }

            public void Event(in CostEvent e) => _events.Add(e);

            public void Sweep(in BodySweep sweep) => _sweeps.Add(sweep);

            public void AddEdit(in TileEdit edit)
            {
                World = World.With(edit.Tile.X, edit.Tile.Y, edit.Cell);
                _edits.Add(edit);
            }

            // 一条边只用一种物品,铺绳时会连续用多根
            public void UseItem(int item)
            {
                Item = item;
                ItemCount++;
                _events.Add(new CostEvent(CostEventKind.ItemUse, 1, item));
            }

            // Ticks 事件不含挖掘时间,挖掘已经按格记在 TileCleared 里,不能算两遍
            public CostEvent[] BuildEvents()
            {
                var events = new CostEvent[_events.Count + 2];
                events[0] = new CostEvent(CostEventKind.Ticks, Ticks);
                events[1] = new CostEvent(CostEventKind.ActionStart, Starts);
                _events.CopyTo(events, 2);
                return events;
            }

            public NavEdge Build(CostEvent[] events, ResourceVector consumption, int cols, int rows)
            {
                Feet(To.Tile.Y);
                return new NavEdge
                {
                    Kind = Kind,
                    From = From,
                    To = To,
                    Ticks = Ticks + ClearTicks,
                    Consumption = consumption,
                    Events = events,
                    Edits = _edits.Count == 0 ? NoEdits : _edits.ToArray(),
                    PlaceItem = Item,
                    FeetRows = _rows.ToArray(),
                    MinY = MinY,
                    MaxY = MaxY,
                    TilesCleared = Cleared,
                    Jump = Jump,
                    Grapple = Grapple,
                    JumpCol = JumpCol,
                    Require = Require.Count == 0 ? NoExpect : Require.ToArray(),
                    Sweeps = _sweeps.ToArray(),
                    Post = new Postcondition(To, Post.Count == 0 ? NoExpect : Post.ToArray()),
                    Fallback = Fallback,
                    BodyCols = cols,
                    BodyRows = rows
                };
            }
        }
    }
}