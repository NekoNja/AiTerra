using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 只读世界快照和分支地形修改。主线程把 Main.tile 转成 NavCell,之后后台搜索只碰这里。

    [Flags]
    public enum NavCellFlags : uint
    {
        None = 0,
        Solid = 1 << 0,         // 四面都挡。半砖和斜坡也算,具体形状看 Shape
        PlatTop = 1 << 1,       // 只从上方支撑。【1.4.4待核实】放置时平台是否算实心锚点
        Rope = 1 << 2,          // 可攀爬。适配层按 Main.tileRope 填
        Cut = 1 << 3,           // 挥一下就清掉(草、藤、罐子)。【1.4.4待核实】对应 Main.tileCut 和 BreakableWhenPlacing
        Axe = 1 << 4,           // 要用斧。【1.4.4待核实】对应 Main.tileAxe
        Unbreakable = 1 << 5,   // 当前工具挖不动
        Hazard = 1 << 6,        // 碰到有危险(尖刺等)。【1.4.4待核实】微光液体先归这里
        Wall = 1 << 7,          // 有背景墙。【1.4.4待核实】放置看本格的墙还是四邻的墙
        Water = 1 << 8,
        Lava = 1 << 9,
        Honey = 1 << 10,
        Door = 1 << 11,         // 关着的门。V1 不开门,按阻挡处理
        Furniture = 1 << 12,    // 多格对象。是否挡路由 Solid/PlatTop 决定
        Occupied = 1 << 13,     // 有瓦片。虚化方块只置这一位,不置 Solid
        Unknown = 1 << 14,      // 没有数据,不能当空气
        Falling = 1 << 15,      // 沙子这类,下面一空就往下塌
        Built = 1 << 16,        // 玩家盖的。平时不挖,不挖就出不去时才动
        Cracked = 1 << 17,      // 地牢裂砖:能站(算支撑)、不算实心(规划能穿过去掉下去);站着不塌,走一下才塌。FallExec 落在上面会晃几帧
        Wade = 1 << 18,         // 岩浆,但人现在岩浆免疫(黑曜石皮、熔岩靴):物理按水算,能进能站水底,不像水那样要隔 2 格躲。
                                // 快照按免疫剩多久决定岩浆格给 Lava 还是 Wade,见 LavaWade
        Spike = 1 << 19,        // 尖刺(总和 Hazard 一起置)。站上去、挨着都挨扎,但能挖:规划器可以安排挖掉它再走(11-05 定:刺一律挖)
        Hot = 1 << 20,          // 烫的方块(狱炎石、狱炎石砖、陨石,TileID.Sets.TouchDamageHot):没 fireWalk 碰着就 Burning 一直掉血。
                                // 照常是实心、照常能挖;只是没防火时贴着走要加价,见 LabelSearch.HotPenalty
        Thorn = 1 << 21,        // 荆棘(腐化、猩红、丛林地上长的):不实心,碰着扎一下,挥一下就断(tileCut)。
                                // 以前和刺、地雷一起算 Hazard:身子不能碰、也不让清,只能绕,腐化地里一路被堵(11-05 直播 9.3,主播 11-06:惩罚太高)。
                                // 现在不算 Hazard:能清掉再走(Cut),不挖的寻路也能硬穿,按碰着几次加价,见 LabelSearch.ThornTicks
        Web = 1 << 22,          // 蜘蛛网(总和 Hazard 一起置)。身子碰着会被粘住半天(原版 20~100 tick 才挣开,模型没算),所以身子照旧绕开;
                                // 但一镐就没,挖的那几轮能清掉再走(11-07 测试存档地下木屋里的金箱子隔着网,网不让碰也不让清,规划搜满 12 秒)
        // 【蜂蜜】(11-19 主播 #20:"各种寻路对蜂巢挖出来的蜂蜜貌似有问题,会卡住")。两种格都置这一位:
        //   液体格:蜂蜜(总和 Water 一起置,水那一套照旧管它——离 1 格、泡进去了往外走、水底起跳),只是物理按蜂蜜算(JumpTable.Swim),
        //           而且永远不算"小水洼"(WaterClearance.SmallWaterMask):挖开贴着蜂蜜的格会放出蜂蜜、几格薄蜂蜜也能把人粘住;
        //   实心格:蜂蜜块(229),站在上面原版 sticky:跑速/加速 ×0.25、跳 帧数÷10 速度÷5(Player.UpdateJumpHeight IL 核对),
        //           没翅膀从上面根本跳不起来。见 LabelSearch 的 StickyFactor / 蜂蜜块上不起跳
        // 只用 Water/Solid 的老代码看不见这一位,行为和以前一样
        Sticky = 1 << 23,
        // 薄冰(162 BreakableIce,冰雪地下水面上那层)。照常实心、能站、能挖;但原版 Player.CheckIceBreak:落地那帧 vy>7(没冰鞋)
        // 就把脚下的薄冰砸碎,人接着往下掉(11-23 湖底:水下起跳出水、从最高点落回薄冰上砸穿,人掉回水底一路下沉,46 帧判 stuck)。
        // 规划:跳/掉的落点只有薄冰时,落地速度够砸冰就不算落点,见 JumpPrim.BreaksIce、EdgeGen.TryScanLanding
        ThinIce = 1 << 24,
        // 【冰面】(12-01 主播:"主要遇到的问题是冰太滑,没有对人物横纵坐标移动有良好建模")。原版 Player.FloorVisuals 按人中心正下方那格:
        // TileID.Sets.IceSkateSlippery(161 冰、162 薄冰、127 魔法冰、163 紫冰、164 粉冰、200 红冰、659)→ slippy:
        // runAcceleration ×0.7、runSlowdown ×0.1(没冰鞋);197 → slippy2:runAcceleration ×0.6、runSlowdown = 0(Player.cs 25460~25480)。
        // 两种都置这一位(197 另按 Slippery2 区分)。规划时落地刹车按冰算,见 JumpPrim.IceStop / GrappleSim.Release
        Slippery = 1 << 25,
        Slippery2 = 1 << 26
    }

    // 【1.4.4待核实】前五个值按 SlopeType 的顺序排列,适配层映射时要对一遍
    public enum TileShape : byte
    {
        Full,
        SlopeDownLeft,
        SlopeDownRight,
        SlopeUpLeft,
        SlopeUpRight,
        HalfBlock
    }

    public readonly record struct NavCell(
        NavCellFlags Flags,
        ushort MineTicks = 0,
        byte LiquidAmount = 0,
        TileShape Shape = TileShape.Full)
    {
        public static readonly NavCell Air = default;
        public static readonly NavCell Unknown = new(NavCellFlags.Unknown);

        public bool Has(NavCellFlags any) => (Flags & any) != 0;

        public bool IsSupport => Has(NavCellFlags.Solid | NavCellFlags.PlatTop | NavCellFlags.Cracked);

        // 耗时超过 ushort 时饱和,不能回绕成很小的值。
        // 【1.4.4待核实】耗时要用本机的 pickaxe 伤害公式算,不要照搬 1.3.5.3
        public static ushort ClampMineTicks(int ticks) =>
            (ushort)Math.Clamp(ticks, 0, ushort.MaxValue);
    }

    // 含边界的格子矩形。MaxX < MinX 或 MaxY < MinY 时为空
    public readonly record struct TileRect(int MinX, int MinY, int MaxX, int MaxY)
    {
        // 像素框实际压到的所有格。贴着格线不算压到
        public static TileRect Covering(in PxBox box) => new(
            (int)MathF.Floor(box.Left / NavUnits.TilePx),
            (int)MathF.Floor(box.Top / NavUnits.TilePx),
            (int)MathF.Ceiling(box.Right / NavUnits.TilePx) - 1,
            (int)MathF.Ceiling(box.Bottom / NavUnits.TilePx) - 1);
    }

    public sealed class GridView
    {
        readonly NavCell[] _cells;

        public int OriginX { get; }
        public int OriginY { get; }
        public int Width { get; }
        public int Height { get; }
        public int Version { get; }

        // 窗口内有未知格。为 false 时只有窗口外才可能未知
        public bool HasUnknown { get; }

        // 窗口内有玩家盖的东西
        public bool HasBuilt { get; }

        // cells 按行存放,长度必须是 width * height。这里拷贝一份,外面再改也影响不到搜索
        public GridView(int originX, int originY, int width, int height, NavCell[] cells, int version = 0)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (cells == null) throw new ArgumentNullException(nameof(cells));
            if (cells.Length != width * height)
                throw new ArgumentException("cells 长度必须等于 width * height", nameof(cells));

            OriginX = originX;
            OriginY = originY;
            Width = width;
            Height = height;
            Version = version;
            _cells = (NavCell[])cells.Clone();
            HasUnknown = Array.Exists(_cells, c => c.Has(NavCellFlags.Unknown));
            HasBuilt = Array.Exists(_cells, c => c.Has(NavCellFlags.Built));
        }

        public bool Contains(int x, int y) =>
            x >= OriginX && x < OriginX + Width && y >= OriginY && y < OriginY + Height;

        // 裁出 [x0..x1]×[y0..y1](和本窗口取交集)。窗口外照旧是 Unknown
        public GridView Crop(int x0, int y0, int x1, int y1)
        {
            x0 = Math.Max(x0, OriginX); y0 = Math.Max(y0, OriginY);
            x1 = Math.Min(x1, OriginX + Width - 1); y1 = Math.Min(y1, OriginY + Height - 1);
            if (x1 < x0 || y1 < y0) return this;
            int w = x1 - x0 + 1, h = y1 - y0 + 1;
            var cells = new NavCell[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    cells[y * w + x] = _cells[(y0 + y - OriginY) * Width + (x0 + x - OriginX)];
            return new GridView(x0, y0, w, h, cells, Version);
        }

        // 窗口外返回 Unknown,不当空气
        public NavCell this[int x, int y] =>
            Contains(x, y) ? _cells[(y - OriginY) * Width + (x - OriginX)] : NavCell.Unknown;

        // 跳跃轨迹快查用的位图(第一次用时建,之后只读)。_jumpBits 置位 = 这格挡跳(GridOverlay.JumpForbidden,含未知);
        // _platBits 置位 = 平台或未知(往下落会被接住)。一行 _words 个 ulong。11-07 加飞行表后一次展开要查几百条长轨迹,逐格读撑不住
        ulong[] _jumpBits, _platBits;
        int _words;

        void EnsureBits()
        {
            if (_jumpBits != null) return;
            int words = (Width + 63) >> 6;
            var jump = new ulong[words * Height];
            var plat = new ulong[words * Height];
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    var c = _cells[y * Width + x];
                    ulong bit = 1UL << (x & 63);
                    if (c.Has(GridOverlay.JumpForbidden)) jump[y * words + (x >> 6)] |= bit;
                    if (c.Has(NavCellFlags.PlatTop | NavCellFlags.Unknown)) plat[y * words + (x >> 6)] |= bit;
                }
            _words = words;
            _platBits = plat;
            System.Threading.Volatile.Write(ref _jumpBits, jump);   // 最后发布:别的线程看到它就看得到前两个
        }

        // 第 y 行 [x0,x1] 里有没有挡跳的格(platforms=true 时看平台)。有一格在窗口外也算有(窗口外是未知)
        public bool AnyBlocked(bool platforms, int y, int x0, int x1)
        {
            if (y < OriginY || y >= OriginY + Height || x0 < OriginX || x1 >= OriginX + Width) return true;
            EnsureBits();
            var bits = platforms ? _platBits : _jumpBits;
            int lx0 = x0 - OriginX, lx1 = x1 - OriginX, row = (y - OriginY) * _words;
            int w0 = lx0 >> 6, w1 = lx1 >> 6;
            for (int w = w0; w <= w1; w++)
            {
                ulong mask = ulong.MaxValue;
                if (w == w0) mask &= ulong.MaxValue << (lx0 & 63);
                if (w == w1) mask &= ulong.MaxValue >> (63 - (lx1 & 63));
                if ((bits[row + w] & mask) != 0) return true;
            }
            return false;
        }

        // 能当落点的位图(GridOverlay.Standable 的结果,按身体尺寸各算一张,第一次用时建)。
        // 飞行表一次展开要看几千个落点,每个都读七八格太慢(11-07 洞穴规划 12 秒超时);没修改的分支查一位就行
        ulong[] _standBits;
        int _standCols, _standRows;

        public bool StandableBit(int x, int y, int cols, int rows)
        {
            if (!Contains(x, y)) return new GridOverlay(this).Standable(x, y, cols, rows);
            var bits = StandBits(cols, rows);
            int lx = x - OriginX, ly = y - OriginY, wd = (Width + 63) >> 6;
            return (bits[ly * wd + (lx >> 6)] & (1UL << (lx & 63))) != 0;
        }

        // 第 y 行从 x0 起 64 列的能落脚位(第 i 位 = x0+i 列)。窗口外是 0:身体压到未知格就站不住,和 StandableBit 一样
        public ulong StandWord(int x0, int y, int cols, int rows)
        {
            if (y < OriginY || y >= OriginY + Height) return 0;
            var bits = StandBits(cols, rows);
            int wd = (Width + 63) >> 6, row = (y - OriginY) * wd, lx = x0 - OriginX;
            int w0 = lx >> 6, sh = lx & 63;
            ulong a = w0 >= 0 && w0 < wd ? bits[row + w0] : 0;
            if (sh == 0) return a;
            ulong b = w0 + 1 >= 0 && w0 + 1 < wd ? bits[row + w0 + 1] : 0;
            return (a >> sh) | (b << (64 - sh));
        }

        ulong[] StandBits(int cols, int rows)
        {
            var bits = _standBits;
            if (bits == null || _standCols != cols || _standRows != rows)
            {
                int words = (Width + 63) >> 6;
                var built = new ulong[words * Height];
                var w = new GridOverlay(this);
                for (int yy = 0; yy < Height; yy++)
                    for (int xx = 0; xx < Width; xx++)
                        if (w.Standable(OriginX + xx, OriginY + yy, cols, rows)) built[yy * words + (xx >> 6)] |= 1UL << (xx & 63);
                _standCols = cols; _standRows = rows;
                System.Threading.Volatile.Write(ref _standBits, built);
                bits = built;
            }
            return bits;
        }

        // 拷一份,把几格换掉(窗口外的忽略)。起步站在刺柱上时把脚下的刺当实心块规划用,见 NavRunner.SpikeColumnStart
        public GridView WithCells(IEnumerable<(int X, int Y, NavCell Cell)> changes)
        {
            var cells = (NavCell[])_cells.Clone();
            foreach (var (x, y, cell) in changes)
                if (Contains(x, y)) cells[(y - OriginY) * Width + (x - OriginX)] = cell;
            return new GridView(OriginX, OriginY, Width, Height, cells, Version);
        }
    }

    // 一条搜索分支的地形修改,持久链表。Bloom 只用来快速判断“肯定没改过”,
    // ContentHash 只用来快速判断“肯定不同”,两者都不能证明相等。
    // 读格子:先沿链走到最近的索引节点(最多 IndexEvery 步),路上没碰到就查那张索引。
    // 索引只在链上每 IndexEvery 个节点建一张,从上一张拷过来再把中间这几条盖上去。
    // 以前是深度过 12 之后每个新节点第一次读就从头建一张索引(O(深度)):规划器拼一条边时每挖/放一格都生成新节点,
    // 挖得多的地方一次展开要建几十张、每张上百条(1104 digbench:4230 次展开建了 17 万张索引、1560 万条)
    public sealed class Delta
    {
        const int IndexEvery = 16;

        public static readonly Delta Empty = new();

        // 诊断计数:建了多少张索引、索引里总共多少条、新建了多少节点。只在基准里看,不参与逻辑
        public static long StatNodes, StatIndexBuilds, StatIndexEntries;
        public static void ResetStats() => StatNodes = StatIndexBuilds = StatIndexEntries = 0;
        public static string StatsLine() => $"节点 {StatNodes} 索引 {StatIndexBuilds} 索引条目 {StatIndexEntries}";

        readonly Delta _prev;
        readonly int _x;
        readonly int _y;
        readonly NavCell _cell;
        readonly ulong _bloom;
        readonly int _depth;
        // 最近的带索引的节点,可能就是自己;链上还没有索引时为 null
        readonly Delta _anchor;
        // 到 _anchor 要走几步;没有索引时就是到链头的步数
        readonly int _hops;
        Dictionary<ulong, NavCell> _index;

        // 和底图不同的格数,修改后又改回原样的不算
        public int Count { get; }

        // 改过的格的外框(改回原样的也算在内,偏大不偏小)。外框以外的格和底图一样,飞行检查可以照样用位图快查
        // (11-09:有改动的分支以前整个不生成飞行边,挖出窄道之后只能铺桥)
        public int MinX { get; } = int.MaxValue;
        public int MinY { get; } = int.MaxValue;
        public int MaxX { get; } = int.MinValue;
        public int MaxY { get; } = int.MinValue;
        public int BoxArea => Count == 0 || MaxX < MinX ? 0 : (MaxX - MinX + 1) * (MaxY - MinY + 1);

        // 只取决于最终内容,和修改顺序无关
        public ulong ContentHash { get; }

        Delta() { }

        Delta(Delta prev, int x, int y, in NavCell cell, int count, ulong contentHash)
        {
            _prev = prev;
            _x = x;
            _y = y;
            _cell = cell;
            _bloom = prev._bloom | BloomBit(x, y);
            _depth = prev._depth + 1;
            int hops = prev._hops + 1;
            if (hops >= IndexEvery) { _anchor = this; _hops = 0; }
            else { _anchor = prev._anchor; _hops = hops; }
            StatNodes++;
            Count = count;
            ContentHash = contentHash;
            MinX = Math.Min(prev.MinX, x); MaxX = Math.Max(prev.MaxX, x);
            MinY = Math.Min(prev.MinY, y); MaxY = Math.Max(prev.MaxY, y);
        }

        public bool TryGet(int x, int y, out NavCell cell)
        {
            if ((_bloom & BloomBit(x, y)) != 0)
            {
                var d = this;
                for (int i = 0; i < _hops; i++, d = d._prev)
                {
                    if (d._x != x || d._y != y) continue;
                    cell = d._cell;
                    return true;
                }
                // 走到了索引节点;没有索引时走到的是链头,链头没有修改
                if (d._prev != null) return d.Index.TryGetValue(PositionKey(x, y), out cell);
            }
            cell = default;
            return false;
        }

        // 只看 stop 之后新加的修改(从自己往回走到 stop 为止)。找到返回 true;
        // 没找到时 reached 说明是否真走到了 stop(走不到 stop 或超过 maxSteps 时 reached = false,调用方要退回 TryGet)
        internal bool TryGetNewer(int x, int y, Delta stop, int maxSteps, out NavCell cell, out bool reached)
        {
            var d = this;
            for (int i = 0; i <= maxSteps && d != null; i++, d = d._prev)
            {
                if (ReferenceEquals(d, stop)) { reached = true; cell = default; return false; }
                if (d._x == x && d._y == y && d._prev != null) { reached = true; cell = d._cell; return true; }
            }
            reached = false;
            cell = default;
            return false;
        }

        Dictionary<ulong, NavCell> Index => _index ??= BuildIndex();

        // 只有索引节点会建。上一张索引拷一份,再把它之后到自己的这几条按从旧到新盖上去,同一格留最新的
        Dictionary<ulong, NavCell> BuildIndex()
        {
            var older = _prev._anchor;
            var index = older == null ? new Dictionary<ulong, NavCell>(_depth) : new Dictionary<ulong, NavCell>(older.Index);
            int n = _prev._hops + 1;
            var pending = new Delta[n];
            var d = this;
            for (int i = 0; i < n; i++, d = d._prev) pending[i] = d;
            for (int i = n - 1; i >= 0; i--) index[PositionKey(pending[i]._x, pending[i]._y)] = pending[i]._cell;
            StatIndexBuilds++;
            StatIndexEntries += index.Count;
            return index;
        }

        internal Delta With(int x, int y, in NavCell cell, in NavCell baseCell)
        {
            NavCell prior = TryGet(x, y, out var edited) ? edited : baseCell;
            if (prior == cell) return this;

            int count = Count;
            ulong hash = ContentHash;
            if (prior != baseCell) { count--; hash ^= EntryHash(x, y, prior); }
            if (cell != baseCell) { count++; hash ^= EntryHash(x, y, cell); }
            return new Delta(this, x, y, cell, count, hash);
        }

        // 这里的每处有效修改,other 里都有相同的一份。只在 Count 和 ContentHash 都相同之后才会调用
        internal bool IsSubsetOf(Delta other, GridView view)
        {
            for (var d = this; d._prev != null; d = d._prev)
            {
                TryGet(d._x, d._y, out var mine);
                if (mine == view[d._x, d._y]) continue;
                if (!other.TryGet(d._x, d._y, out var theirs) || theirs != mine) return false;
            }
            return true;
        }

        static ulong BloomBit(int x, int y) => 1UL << (int)(PositionKey(x, y) * 0x9E3779B97F4A7C15UL >> 58);

        static ulong PositionKey(int x, int y) => (uint)x | (ulong)(uint)y << 32;

        // 不用 HashCode:它每次进程启动都换种子,日志和回放就不可复现了
        static ulong EntryHash(int x, int y, in NavCell cell)
        {
            ulong packed = (ulong)cell.Flags
                | (ulong)cell.MineTicks << 32
                | (ulong)cell.LiquidAmount << 48
                | (ulong)cell.Shape << 56;
            return Mix(PositionKey(x, y)) ^ Mix(packed + 0x9E3779B97F4A7C15UL);
        }

        static ulong Mix(ulong z)
        {
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    // 底图加一条分支的修改,搜索读格子都走这里。
    // 碰撞查询有两档:像素框用于运动中的真实位置,2×3 只用于对齐的稳定姿态。
    public readonly struct GridOverlay
    {
        public const int DefaultBodyCols = 2;
        public const int DefaultBodyRows = 3;

        // 身体进不去的格。Unknown 也挡,不能假设窗口外是空气
        public const NavCellFlags BodyBlocking = NavCellFlags.Solid | NavCellFlags.Unknown;

        // 进得去但不能待的格
        public const NavCellFlags BodyUnsafe = NavCellFlags.Lava | NavCellFlags.Hazard;

        // 挂绳时身体不能压到的格。绳可以穿过水和平台
        public const NavCellFlags RopeBlocking = BodyBlocking | BodyUnsafe;

        // 路径上不能经过的格。水不挡人,只是慢,走路和下落都能进;蜂蜜的物理还没做
        public const NavCellFlags PathForbidden = BodyBlocking | BodyUnsafe | NavCellFlags.Honey;

        // 跳跃弧线不能碰的格。跳跃表是干地算的,水里重力减半、每帧只走速度的一半,弧线不成立。
        // 岩浆里原版走的是同一套 wet 物理
        public const NavCellFlags JumpForbidden = PathForbidden | NavCellFlags.Water | NavCellFlags.Wade;

        // 落脚时身体不能和平台重叠,沿用 CellKind 的结论:摞起来的平台站不住,落下来会先停在上面那层
        const NavCellFlags StandBlocking = BodyBlocking | BodyUnsafe | NavCellFlags.PlatTop;

        public readonly GridView View;
        public readonly Delta Edits;
        readonly HashSet<TilePos> _reads;

        // 读格在记账(PreconditionsHold 收集依赖集):这时不能走位图快查,否则依赖集漏格
        public bool IsRecording => _reads != null;
        // 没有修改也不在记账:读格就是读底图,可以用 GridView 的位图快查
        public bool PlainView => _reads == null && Edits.Count == 0;

        // 这块矩形碰不碰改过的格的外框。碰不着的地方读格就是读底图,可以用位图快查
        public bool TouchesEdits(int x0, int y0, int x1, int y1) =>
            Edits.Count > 0 && x1 >= Edits.MinX && x0 <= Edits.MaxX && y1 >= Edits.MinY && y0 <= Edits.MaxY;

        // 站得住吗,能用位图就用位图(没在记账、身体和脚下那行都在改动外框以外)
        public bool StandableFast(int x, int y, int cols, int rows) =>
            _reads == null && !TouchesEdits(x, y - rows + 1, x + cols - 1, y + 1)
                ? View.StandableBit(x, y, cols, rows)
                : HasSupport(x, y, cols) && Standable(x, y, cols, rows);
        // 局部平铺缓存,见 Patched。_patchBase 是建缓存时的修改链;之后 With 加的修改比缓存新,读的时候先看它们
        readonly NavCell[] _patch;
        readonly Delta _patchBase;
        readonly int _px, _py, _pw, _ph;

        public GridOverlay(GridView view) : this(view, Delta.Empty, null) { }

        GridOverlay(GridView view, Delta edits, HashSet<TilePos> reads)
        {
            View = view ?? throw new ArgumentNullException(nameof(view));
            Edits = edits;
            _reads = reads;
            _patch = null;
            _patchBase = null;
            _px = _py = _pw = _ph = 0;
        }

        GridOverlay(in GridOverlay from, Delta edits, HashSet<TilePos> reads)
        {
            View = from.View;
            Edits = edits;
            _reads = reads;
            _patch = from._patch;
            _patchBase = from._patchBase;
            _px = from._px; _py = from._py; _pw = from._pw; _ph = from._ph;
        }

        GridOverlay(in GridOverlay from, NavCell[] patch, int px, int py, int pw, int ph)
        {
            View = from.View;
            Edits = from.Edits;
            _reads = from._reads;
            _patch = patch;
            _patchBase = from.Edits;
            _px = px; _py = py; _pw = pw; _ph = ph;
        }

        // 缓存之后最多再叠这么多条修改还走缓存;再多(很少见)就退回整条链查
        const int PatchNewerSteps = 64;

        public NavCell this[int x, int y]
        {
            get
            {
                _reads?.Add(new TilePos(x, y));
                if (_patch != null)
                {
                    uint lx = (uint)(x - _px), ly = (uint)(y - _py);
                    if (lx < (uint)_pw && ly < (uint)_ph)
                    {
                        if (Edits.TryGetNewer(x, y, _patchBase, PatchNewerSteps, out var newer, out bool reached)) return newer;
                        if (reached) return _patch[ly * (uint)_pw + lx];
                    }
                }
                return Edits.TryGet(x, y, out var cell) ? cell : View[x, y];
            }
        }

        // 修改多的分支读一格要沿修改链走、查索引(布隆过滤器早就满了),跳跃检查一次展开要读上万格。
        // 展开一个站位前把它周围这块一次读出来平铺好,后面生成边的时候按下标取。内容和不缓存时逐格读完全一样
        public GridOverlay Patched(int x0, int y0, int width, int height)
        {
            if (_patch != null || width <= 0 || height <= 0) return this;
            var cells = new NavCell[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    cells[y * width + x] = Edits.TryGet(x0 + x, y0 + y, out var cell) ? cell : View[x0 + x, y0 + y];
            return new GridOverlay(this, cells, x0, y0, width, height);
        }

        // 同样的内容,但把读过的格记进 reads。With 出来的分支记到同一份里
        public GridOverlay Recording(HashSet<TilePos> reads) => new(this, Edits, reads);

        // 只能改窗口内的格,窗口外的内容未知,没有基准可比
        public GridOverlay With(int x, int y, in NavCell cell)
        {
            if (!View.Contains(x, y))
                throw new ArgumentOutOfRangeException(nameof(x), $"({x},{y}) 在快照窗口外");
            return new GridOverlay(this, Edits.With(x, y, cell, View[x, y]), _reads);
        }

        // 地形内容是否完全相同,ExactEdits 支配用。哈希相同后还要逐格比较
        public bool SameContent(in GridOverlay other)
        {
            if (!ReferenceEquals(View, other.View)) return false;
            if (ReferenceEquals(Edits, other.Edits)) return true;
            if (Edits.Count != other.Edits.Count || Edits.ContentHash != other.Edits.ContentHash) return false;
            return Edits.IsSubsetOf(other.Edits, View);
        }

        // 矩形内所有格的标记并集
        public NavCellFlags FlagsIn(in TileRect rect)
        {
            var flags = NavCellFlags.None;
            for (int y = rect.MinY; y <= rect.MaxY; y++)
                for (int x = rect.MinX; x <= rect.MaxX; x++)
                    flags |= this[x, y].Flags;
            return flags;
        }

        public NavCellFlags FlagsIn(in PxBox box) => FlagsIn(TileRect.Covering(box));

        public bool AnyIn(in PxBox box, NavCellFlags mask) => (FlagsIn(box) & mask) != 0;

        public bool BoxClear(in PxBox box) => !AnyIn(box, BodyBlocking);

        // x 是碰撞箱左列,y 是脚所在行
        public NavCellFlags BodyFlags(int x, int y, int cols = DefaultBodyCols, int rows = DefaultBodyRows) =>
            FlagsIn(new TileRect(x, y - rows + 1, x + cols - 1, y));

        public bool BodyClear(int x, int y, int cols = DefaultBodyCols, int rows = DefaultBodyRows) =>
            (BodyFlags(x, y, cols, rows) & BodyBlocking) == 0;

        // 脚下至少一列有支撑,且任何一列都不能是危险或未知
        public bool HasSupport(int x, int y, int cols = DefaultBodyCols)
        {
            bool supported = false;
            for (int i = 0; i < cols; i++)
            {
                var below = this[x + i, y + 1];
                if (below.Has(BodyUnsafe | NavCellFlags.Unknown)) return false;
                supported |= below.IsSupport;
            }
            return supported;
        }

        // 半砖和斜坡按支撑行计,脚的真实高度由到达判定处理
        public bool CanStand(int x, int y, int cols = DefaultBodyCols, int rows = DefaultBodyRows) =>
            (BodyFlags(x, y, cols, rows) & StandBlocking) == 0 && HasSupport(x, y, cols);

        // 能当落点。水底站得住,蜂蜜先不进
        public bool Standable(int x, int y, int cols = DefaultBodyCols, int rows = DefaultBodyRows) =>
            CanStand(x, y, cols, rows) && (BodyFlags(x, y, cols, rows) & NavCellFlags.Honey) == 0;

        // 人待得住,但不一定落得到。平台和桌面只接从上面落下来的,横着走能穿过去,
        // 身体压着它们站在地板上是常事(实测 (2095,299) 压着一排工作台)。这个姿态只能走到,不能当落点
        public bool CanOccupy(int x, int y, int cols = DefaultBodyCols, int rows = DefaultBodyRows) =>
            (BodyFlags(x, y, cols, rows) & (BodyBlocking | BodyUnsafe)) == 0 && HasSupport(x, y, cols);

        public bool Walkable(int x, int y, int cols = DefaultBodyCols, int rows = DefaultBodyRows) =>
            CanOccupy(x, y, cols, rows) && (BodyFlags(x, y, cols, rows) & NavCellFlags.Honey) == 0;

        // 【贴地走过去的终点:身子里的水上漂液面不挡】(11-28 G3,11-27 鱼 #256/#257 (1920~1931,394~398) 连 12 次「施工后终点站不住」,
        // 两趟都报 execution_mismatch)。人泡在水坑底下往右挖台阶,有无尽水上漂时快照把液面那格(上面一格没水)记成 PlatTop
        // (NavSnapshot.CellAt);挖开的格放进了水,水位跟着变,液面那行落进了下一级台阶的身子里,Standable 见身子压着 PlatTop 就不认。
        // 平台不让压身子,是怕"从上面落下来先停在平台上";原版水上漂的液面也只托"上一帧脚还在液面以上"的人(Collision.WaterCollision),
        // 人从液面下面迈台阶/挖着往前走,脚一直在液面以下,液面碰不着人。所以只给 StepUp/MineStairUp/MineForward 这类贴地走的边用:
        // 身子里的 PlatTop 都是"没方块(没 Occupied)的液面"就照常能站;真平台(有方块)、蜂蜜、危险照旧不行
        public bool StandableWading(int x, int y, int cols = DefaultBodyCols, int rows = DefaultBodyRows)
        {
            var f = BodyFlags(x, y, cols, rows);
            if ((f & (BodyBlocking | BodyUnsafe | NavCellFlags.Honey)) != 0) return false;
            if ((f & NavCellFlags.PlatTop) != 0)
                for (int r = y - rows + 1; r <= y; r++)
                    for (int c = x; c < x + cols; c++)
                    {
                        var cell = this[c, r];
                        if (cell.Has(NavCellFlags.PlatTop) && (cell.Has(NavCellFlags.Occupied) || !cell.Has(NavCellFlags.Water | NavCellFlags.Wade))) return false;
                    }
            return HasSupport(x, y, cols);
        }
    }
}
