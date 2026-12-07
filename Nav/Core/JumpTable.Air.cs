using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 局部空中连接器(11-09,主播转来的 GPT 建议:"飞行采用短控制段+速度和余翼状态,只在局部搜索")。
    // 规划器要在某个站位搭方块时(EdgeGen.AirLinks),在这里按需跑一次空中搜索:
    //   状态 = 像素位置 + 速度 + 剩余飞行时间 + 是否还在起跳段;控制 = 方向(左/不按/右)× 跳(按/松),每段 SegTicks 帧。
    // 物理和 Trace 逐帧一致(StepAir 飞行横速、起跳段、翅膀、滑翔、重力)。身体碰到挡跳的格这一支就丢掉,
    // 下落穿过一行时脚下有支撑就算落地,这一支到此为止。一次搜索收集多个落点。
    // 每个落点的按键序列再交给 Trace 原样仿真成 JumpPrim(Controls 逐帧按键),再用 Check 复核,
    // 所以落点、扫过格、执行(JumpExec 按 HeldAt/SteerAt)都和表里的飞行原语是同一套。
    // 为什么要它:预计算表一个落点只留几条固定节奏的轨迹,11-09 丛林空洞"先贴低处钻过石柱和蜘蛛网、最后猛升 12 行上台子"
    // 凑不出来,只能铺 23 格桥(主播:"能不搭方块就不搭")
    public sealed partial class JumpTable
    {
        public const byte CtlJump = 1, CtlLeft = 2, CtlRight = 4;

        public static int CtlSteer(byte ctl) => (ctl & CtlLeft) != 0 ? -1 : (ctl & CtlRight) != 0 ? 1 : 0;

        const int SegTicks = 6;
        // 启发加权:空中状态多,按时间铺开 2500 段只够在起点附近转(11-09 桥头 84ms 只找到 2 个落点)
        public static float AirGreed = 3f, AirGreedLow = 1.5f;
        const int AirMaxTicks = 420;
        const int AirMaxDx = 64, AirMinDy = -64, AirMaxDy = 24;

        static readonly byte[] AirControls =
        {
            CtlJump | CtlRight, CtlJump, CtlJump | CtlLeft,
            CtlRight, 0, CtlLeft
        };

        struct AirNode
        {
            public float Left, Bottom, Vx, Vy, Highest;
            public short Wing, T;
            public bool Jumping;
            // 水里起跳(SwimConnect)才用:原版 jump 计数、上一帧 WetCollision 的结果、出过水没有
            public short Jump;
            public bool Wet, Out;
            // 上一帧泡的是蜂蜜(11-19 #20):原版这一帧的重力/最大落速按上一帧的 honeyWet 定
            public bool Honey;
            public int Parent;
            public byte Ctl;
        }

        enum AirStep { Alive, Dead, Landed }

        // 连接器的局部格子:一次读进来,逐帧碰撞、落地查数组,不走 GridOverlay 索引器(11-09:每段 22µs 里大半是读格)
        sealed class AirGrid
        {
            public int X0, Y0, W, H;          // 世界格坐标
            public bool[] Forbid, Support;
            public byte[] Water;   // swim 时才有:水格的液体量(0 = 没水)
            public bool[] Honey;   // swim 时才有:这格的液体是蜂蜜(11-19 #20,物理按蜂蜜算)

            // swim:水里起跳,水格不挡身体,另记液体量给 WetAt 算水面
            public AirGrid(in GridOverlay w, int x0, int y0, int x1, int y1, bool swim = false)
            {
                X0 = x0; Y0 = y0; W = x1 - x0 + 1; H = y1 - y0 + 1;
                Forbid = new bool[W * H]; Support = new bool[W * H];
                if (swim) { Water = new byte[W * H]; Honey = new bool[W * H]; }
                var forbid = swim ? GridOverlay.JumpForbidden & ~NavCellFlags.Water : GridOverlay.JumpForbidden;
                for (int r = 0; r < H; r++)
                    for (int c = 0; c < W; c++)
                    {
                        var cell = w[x0 + c, y0 + r];
                        Forbid[r * W + c] = cell.Has(forbid);
                        Support[r * W + c] = cell.IsSupport;
                        if (cell.Has(NavCellFlags.ThinIce)) (Ice ??= new bool[W * H])[r * W + c] = true;
                        if (swim && cell.Has(NavCellFlags.Water))
                        {
                            Water[r * W + c] = cell.LiquidAmount == 0 ? (byte)255 : cell.LiquidAmount;
                            Honey[r * W + c] = cell.Has(NavCellFlags.Sticky);
                        }
                    }
            }

            public int WaterAt(int wx, int wy)
            {
                int c = wx - X0, r = wy - Y0;
                return Water == null || c < 0 || r < 0 || c >= W || r >= H ? 0 : Water[r * W + c];
            }

            public bool HoneyAt(int wx, int wy)
            {
                int c = wx - X0, r = wy - Y0;
                return Honey != null && c >= 0 && r >= 0 && c < W && r < H && Honey[r * W + c];
            }

            public bool Forbidden(int wx, int wy)
            {
                int c = wx - X0, r = wy - Y0;
                return c < 0 || r < 0 || c >= W || r >= H || Forbid[r * W + c];
            }

            public bool Supports(int wx, int wy)
            {
                int c = wx - X0, r = wy - Y0;
                return c >= 0 && r >= 0 && c < W && r < H && Support[r * W + c];
            }

            // 薄冰(NavCellFlags.ThinIce):落地太快会砸碎,见 Supported
            public bool[] Ice;
            public bool IceAt(int wx, int wy)
            {
                int c = wx - X0, r = wy - Y0;
                return Ice != null && c >= 0 && r >= 0 && c < W && r < H && Ice[r * W + c];
            }
        }

        readonly object _captureGate = new();
        // 水里起跳调试计数(digbench --swimdbg):0 落地 1 落回水底 2 截取前 3 不稳 4 截取不合 5 超时 6 出水再湿 7 出界 8 撞 9 合
        public static long[] SwimDbg = new long[10];
        // 离线调试(digbench --swimdbg):水里起跳抓出来的跳复核没过/抓不出来时回调(prim=null 表示 Capture 没抓到,x/y 是落点)
        public delegate void SwimCheckHook(JumpPrim prim, GridOverlay w, int x, int y);
        public static SwimCheckHook SwimCheckDbg;
        public static long AirGridTicks, AirFieldTicks, AirCaptureTicks, AirCaptures;

        // 从 (x,y) 站位起飞,搜到的落点原语(每个 (Dx,Dy) 留最快的一条),已在 w 上 Check 过。expanded = 展开的段数
        public List<JumpPrim> AirConnect(in GridOverlay w, int x, int y, TilePos? target, int budget, int maxLandings, out int expanded)
        {
            if (!_flight) { expanded = 0; return new List<JumpPrim>(); }
            return AirSearch(w, x, y, target, budget, maxLandings, false, out expanded);
        }

        // swim:从水里起跳(SwimConnect),逐帧按水里物理(FlySwim/CaptureSwim)
        // shore(水里起跳第二轮):启发不看目标,往最近的岸(能落脚、身体不泡水的格)飞
        // fragileOut:水里起跳不稳的落点放这里(不进结果);null 时一个稳的都没有就把不稳的当结果
        List<JumpPrim> AirSearch(in GridOverlay w, int x, int y, TilePos? target, int budget, int maxLandings, bool swim, out int expanded, bool shore = false,
            List<JumpPrim> fragileOut = null, bool dive = false)
        {
            expanded = 0;
            var result = new List<JumpPrim>();
            var nodes = new List<AirNode>(budget * 2 + 8);
            // 两个队列轮流出队(主播转来的 GPT 建议里的多启发思路):一个贪(AirGreed),一个稳(AirGreedLow),共用节点和去重。
            // 只用一个权重的话,丛林空洞要 2 倍才找得到、回归测试的石柱要 3 倍才找得到,换个地形就差一个数量级
            var open = new PriorityQueue<int, float>();
            var openLow = new PriorityQueue<int, float>();
            var closed = new List<bool>(budget * 2 + 8);
            var seen = new HashSet<long>();
            var best = new Dictionary<(int, int), int>();
            var tried = new Dictionary<(int, int, int), int>();
            var fragile = new Dictionary<(int, int), JumpPrim>();
            float alignedLeft = (_profile.BodyCols * NavUnits.TilePx - _profile.WidthPx) / 2f;
            var grid = new AirGrid(w, x - AirMaxDx - 4, y + AirMinDy - _profile.BodyRows - 2, x + AirMaxDx + 4, y + AirMaxDy + 2, swim);
            var start = new AirNode { Left = alignedLeft, Bottom = _startDrop, Wing = (short)(_flight ? _profile.WingTimeMax : 0), Jumping = true, Parent = -1 };
            if (swim) { start.Jumping = false; start.Wet = WetAt(grid, x, y, start.Left, start.Bottom, out start.Honey); }
            nodes.Add(start);
            open.Enqueue(0, 0f);
            openLow.Enqueue(0, 0f);
            closed.Add(false);
            float fastX = MathF.Max(AirTopSpeed, 0.1f);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // 启发:从目标往回在局部格子上 BFS(身体框过得去的格),绕着石柱、蜘蛛网的距离。直线距离会一直把搜索往障碍里引
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            var field = shore ? ShoreField(grid, x, y) : target is { } tg ? DistanceField(grid, x, y, tg, swim) : null;
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            AirGridTicks += t1 - t0; AirFieldTicks += t2 - t1;

            bool greedyTurn = true;
            while ((open.Count > 0 || openLow.Count > 0) && expanded < budget && result.Count < maxLandings)
            {
                var q = greedyTurn && open.Count > 0 || openLow.Count == 0 ? open : openLow;
                greedyTurn = !greedyTurn;
                int idx = q.Dequeue();
                if (closed[idx]) continue;
                closed[idx] = true;
                expanded++;
                var cur = nodes[idx];
                foreach (byte ctl in AirControls)
                {
                    // 第一段必须按着跳,不然根本没起跳
                    if (cur.T == 0 && (ctl & CtlJump) == 0) continue;
                    var next = cur;
                    next.Parent = idx;
                    next.Ctl = ctl;
                    var step = swim ? FlySwim(ref next, ctl, grid, x, y, out int landRow, out int landTick)
                        : Fly(ref next, ctl, grid, x, y, out landRow, out landTick);
                    if (step == AirStep.Dead) continue;
                    if (step == AirStep.Landed)
                    {
                        if (swim) SwimDbg[0]++;
                        // 先粗筛再整条重算:落地那一刻最近的对齐列站不住、或者这一格已经有更快的,就不算了
                        int guess = (int)MathF.Round((next.Left - alignedLeft) / NavUnits.TilePx);
                        if (!w.Standable(x + guess, y + landRow, _profile.BodyCols, _profile.BodyRows)
                            && !w.Standable(x + guess + Math.Sign(next.Vx), y + landRow, _profile.BodyCols, _profile.BodyRows)) continue;
                        // 水里起跳只要落到岸上的(身体格没水);落回水底没用
                        // dive(潜游,见 SwimConnect):水底的落点也要,但得比起点离目标近一截,不然满池底都是落点
                        if (swim && InWater(w, x + guess, y + landRow) && InWater(w, x + guess + Math.Sign(next.Vx), y + landRow)
                            && !Shallow(w, x + guess, y + landRow) && !Shallow(w, x + guess + Math.Sign(next.Vx), y + landRow)
                            && !(dive && DiveGain(x, y, guess, landRow, target))) { SwimDbg[1]++; continue; }
                        if (swim) SwimDbg[2]++;
                        // 水里起跳按落地横速分档:同一格先到的那次常常太快、刹车滑下台子,慢一点的那次才站得住
                        var tk = (guess, landRow, swim ? (int)MathF.Round(next.Vx) : 0);
                        if (tried.TryGetValue(tk, out int bestTick) && bestTick <= landTick) continue;
                        tried[tk] = landTick;
                        long tc = System.Diagnostics.Stopwatch.GetTimestamp();
                        var prim = swim ? CaptureSwim(nodes, idx, ctl, landTick, landRow, grid, x, y) : Capture(nodes, idx, ctl, landTick, landRow);
                        bool fits = prim != null && prim.Check(w, x, y) == JumpFit.Fits;
                        AirCaptureTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tc; AirCaptures++;
                        if (swim && prim != null && !fits) { SwimDbg[4]++; SwimCheckDbg?.Invoke(prim, w, x, y); }
                        if (swim && prim == null) SwimCheckDbg?.Invoke(null, w, x + guess, y + landRow);
                        if (!fits) continue;
                        if (swim) SwimDbg[9]++;
                        if (!w.Standable(x + prim.Dx, y + prim.Dy, _profile.BodyCols, _profile.BodyRows)) continue;
                        if (swim && InWater(w, x + prim.Dx, y + prim.Dy) && !Shallow(w, x + prim.Dx, y + prim.Dy) && !(dive && DiveGain(x, y, prim.Dx, prim.Dy, target))) continue;
                        var k = (prim.Dx, prim.Dy);
                        // 水里起跳落在台子边上的(起跳偏 3px 就站不住)先放一边,一个稳的都没有才用
                        if (swim && !SwimRobust(prim, landTick, landRow, grid, w, x, y))
                        {
                            SwimDbg[3]++;
                            if (!fragile.TryGetValue(k, out var old) || prim.Ticks < old.Ticks) fragile[k] = prim;
                            continue;
                        }
                        if (best.TryGetValue(k, out int at)) { if (prim.Ticks < result[at].Ticks) result[at] = prim; }
                        else { best[k] = result.Count; result.Add(prim); }
                        continue;
                    }
                    if (!seen.Add(StateKey(next))) continue;
                    nodes.Add(next);
                    closed.Add(false);
                    float h = field == null ? 0f : field.At(next.Left, next.Bottom, _profile.WidthPx) * NavUnits.TilePx / fastX;
                    open.Enqueue(nodes.Count - 1, next.T + AirGreed * h);
                    openLow.Enqueue(nodes.Count - 1, next.T + AirGreedLow * h);
                }
            }
            if (fragileOut != null) fragileOut.AddRange(fragile.Values);
            else if (result.Count == 0) result.AddRange(fragile.Values);
            return result;
        }

        // 潜游的水底落点:比起点离目标(横竖相加)近 DiveMinGain 格以上才算
        const int DiveMinGain = 6;
        static bool DiveGain(int x, int y, int dx, int dy, TilePos? target) => target is { } t
            && Math.Abs(x + dx - t.X) + Math.Abs(y + dy - t.Y) <= Math.Abs(x - t.X) + Math.Abs(y - t.Y) - DiveMinGain;

        // 按 ctl 走一段。和 Trace 同一套逐帧物理
        AirStep Fly(ref AirNode n, byte ctl, AirGrid w, int x, int y, out int landRow, out int landTick)
        {
            landRow = 0; landTick = 0;
            bool held = (ctl & CtlJump) != 0;
            int steer = CtlSteer(ctl);
            for (int k = 0; k < SegTicks; k++)
            {
                int t = n.T + 1;
                if (t > AirMaxTicks) return AirStep.Dead;
                n.T = (short)t;
                n.Vx = StepAir(n.Vx, steer);
                bool wasJumping = n.Jumping;
                if (n.Jumping && !(held && t <= _profile.JumpHeightTicks)) n.Jumping = false;
                if (n.Jumping) n.Vy = -_profile.JumpSpeed;
                if (held && !n.Jumping && n.Wing > 0)
                {
                    if (wasJumping) n.Vy = -_profile.JumpSpeed;   // 同 Trace 里 t == holdTicks + 1
                    n.Vy = WingStep(n.Vy);
                    n.Wing--;
                }
                else if (_profile.HasWings && held && !n.Jumping && n.Vy > 0f)   // 滑翔只有翅膀才有(同 Trace),11-23
                    n.Vy = MathF.Min(n.Vy + _profile.Gravity * GlideMult, _profile.MaxFallSpeed * GlideMult);
                else n.Vy = MathF.Min(n.Vy + _profile.Gravity, _profile.MaxFallSpeed);

                float previous = n.Bottom;
                n.Left += n.Vx;
                n.Bottom += n.Vy;
                n.Highest = MathF.Min(n.Highest, n.Bottom);
                if (MathF.Abs(n.Left) > AirMaxDx * NavUnits.TilePx || n.Bottom < AirMinDy * NavUnits.TilePx
                    || n.Bottom > AirMaxDy * NavUnits.TilePx) return AirStep.Dead;

                if (n.Vy > 0f)
                {
                    int firstRow = FloorDiv(previous) + 1, lastRow = FloorDiv(n.Bottom);
                    for (int row = firstRow; row <= lastRow; row++)
                        if (Supported(w, x, y, n.Left, row, n.Vy)) { landRow = row; landTick = t; return AirStep.Landed; }
                }
                if (BodyHits(w, x, y, n.Left, n.Vy < 0f ? MathF.Min(n.Bottom, 0f) : n.Bottom)) return AirStep.Dead;
            }
            return AirStep.Alive;
        }

        // 身体碰到挡跳的格(实心、未知、危险……,同 JumpPrim.Check)
        bool BodyHits(AirGrid w, int x, int y, float left, float bottom)
        {
            var rect = TileRect.Covering(new PxBox(left, bottom - _profile.HeightPx, _profile.WidthPx, _profile.HeightPx));
            for (int cy = rect.MinY; cy <= rect.MaxY; cy++)
                for (int cx = rect.MinX; cx <= rect.MaxX; cx++)
                    if (w.Forbidden(x + cx, y + cy + 1)) return true;
            return false;
        }

        // 脚踩到 row 行下沿时下面有没有东西接住(实心、平台)
        // vy = 落地那帧的真实竖直速度:超过 ThinIceBreakVy(没冰鞋)时薄冰会被砸碎,不算接住(原版 Player.CheckIceBreak)
        bool Supported(AirGrid w, int x, int y, float left, int row, float vy = 0f)
        {
            int first = (int)MathF.Floor(left / NavUnits.TilePx);
            int last = (int)MathF.Ceiling((left + _profile.WidthPx) / NavUnits.TilePx) - 1;
            bool breaks = vy > JumpPrim.ThinIceBreakVy && !_profile.IceSkate && !_profile.WetMotion;
            for (int col = first; col <= last; col++)
                if (w.Supports(x + col, y + row + 1) && !(breaks && w.IceAt(x + col, y + row + 1))) return true;
            return false;
        }

        // 局部距离场:格子 (col,row) 是身体左列、脚所在行(相对起跳站位),值是到目标的 8 邻步数。过不去的格是 -1
        sealed class AirField
        {
            public int X0, Y0, W, H;
            public short[] D;

            // 状态的像素位置换成格子查距离。场外、过不去的格按场里最远再加 16
            public float At(float left, float bottom, int widthPx)
            {
                int col = (int)MathF.Floor((left + widthPx / 2f) / NavUnits.TilePx) - X0;
                int row = (int)MathF.Floor((bottom - 1f) / NavUnits.TilePx) + 1 - Y0;
                if (col < 0 || row < 0 || col >= W || row >= H) return Max + 16;
                short d = D[row * W + col];
                return d < 0 ? Max + 16 : d;
            }
            public int Max;
        }

        // landSeeds(水里起跳用):目标在场外时不钳到边上,改成从场里所有能落脚(且身体不泡水)的格一起出发,
        // 起始值 = 那格到真目标的切比雪夫距离。钳到边上那一点常常是半空:11-09 水坑现场目标在右下 78×47 格外,
        // 钳到 (64,24) 角上是空洞中间,1500 段全朝那儿飞、一直不落地就出界
        AirField DistanceField(AirGrid w, int x, int y, TilePos target, bool landSeeds = false)
        {
            var f = new AirField { X0 = -AirMaxDx, Y0 = AirMinDy, W = AirMaxDx * 2 + 1, H = AirMaxDy - AirMinDy + 1 };
            f.D = new short[f.W * f.H];
            var free = new bool[f.W * f.H];
            int cols = _profile.BodyCols, rows = _profile.BodyRows;
            for (int r = 0; r < f.H; r++)
                for (int c = 0; c < f.W; c++)
                {
                    int wx = x + f.X0 + c - (cols - 1) / 2, wy = y + f.Y0 + r;
                    bool ok = true;
                    for (int by = wy - rows + 1; by <= wy && ok; by++)
                        for (int bx = wx; bx < wx + cols && ok; bx++)
                            if (w.Forbidden(bx, by)) ok = false;
                    free[r * f.W + c] = ok;
                    f.D[r * f.W + c] = -1;
                }
            int rawC = target.X - x - f.X0, rawR = target.Y - y - f.Y0;
            if (landSeeds && (rawC < 0 || rawR < 0 || rawC >= f.W || rawR >= f.H))
            {
                LandSeededField(w, x, y, target, f, free, false);
                return f;
            }
            // 目标在场外就钳到边上;钳完的格过不去就从附近 3 格内过得去的格一起出发
            int tc = Math.Clamp(rawC, 0, f.W - 1), tr = Math.Clamp(rawR, 0, f.H - 1);
            var queue = new Queue<int>();
            for (int dr = -3; dr <= 3; dr++)
                for (int dc = -3; dc <= 3; dc++)
                {
                    int c = tc + dc, r = tr + dr;
                    if (c < 0 || r < 0 || c >= f.W || r >= f.H || !free[r * f.W + c]) continue;
                    if (dr != 0 || dc != 0) { if (free[tr * f.W + tc]) continue; }
                    f.D[r * f.W + c] = (short)Math.Max(Math.Abs(dr), Math.Abs(dc));
                    queue.Enqueue(r * f.W + c);
                }
            while (queue.Count > 0)
            {
                int at = queue.Dequeue(), r = at / f.W, c = at % f.W;
                short d = f.D[at];
                f.Max = Math.Max(f.Max, d);
                for (int dr = -1; dr <= 1; dr++)
                    for (int dc = -1; dc <= 1; dc++)
                    {
                        int nc = c + dc, nr = r + dr;
                        if ((dr | dc) == 0 || nc < 0 || nr < 0 || nc >= f.W || nr >= f.H) continue;
                        int ni = nr * f.W + nc;
                        if (!free[ni] || f.D[ni] >= 0) continue;
                        f.D[ni] = (short)(d + 1);
                        queue.Enqueue(ni);
                    }
            }
            return f;
        }

        // 多起点、起始值不同的 8 邻 BFS(按距离分桶)
        AirField ShoreField(AirGrid w, int x, int y)
        {
            var f = new AirField { X0 = -AirMaxDx, Y0 = AirMinDy, W = AirMaxDx * 2 + 1, H = AirMaxDy - AirMinDy + 1 };
            f.D = new short[f.W * f.H];
            var free = new bool[f.W * f.H];
            int cols = _profile.BodyCols, rows = _profile.BodyRows;
            for (int r = 0; r < f.H; r++)
                for (int c = 0; c < f.W; c++)
                {
                    int wx = x + f.X0 + c - (cols - 1) / 2, wy = y + f.Y0 + r;
                    bool ok = true;
                    for (int by = wy - rows + 1; by <= wy && ok; by++)
                        for (int bx = wx; bx < wx + cols && ok; bx++)
                            if (w.Forbidden(bx, by)) ok = false;
                    free[r * f.W + c] = ok;
                    f.D[r * f.W + c] = -1;
                }
            LandSeededField(w, x, y, default, f, free, true);
            return f;
        }

        // zero:起始值全 0(最近的岸),否则是到 target 的切比雪夫距离
        void LandSeededField(AirGrid w, int x, int y, TilePos target, AirField f, bool[] free, bool zero)
        {
            int cols = _profile.BodyCols, rows = _profile.BodyRows;
            var buckets = new List<List<int>>();
            void Push(int at, int d)
            {
                while (buckets.Count <= d) buckets.Add(null);
                (buckets[d] ??= new List<int>()).Add(at);
            }
            for (int r = 0; r < f.H; r++)
                for (int c = 0; c < f.W; c++)
                {
                    int at = r * f.W + c;
                    if (!free[at]) continue;
                    int wx = x + f.X0 + c - (cols - 1) / 2, wy = y + f.Y0 + r;
                    bool support = false, wet = false;
                    for (int bx = wx; bx < wx + cols; bx++)
                    {
                        if (w.Supports(bx, wy + 1)) support = true;
                        for (int by = wy - rows + 1; by <= wy; by++) if (w.WaterAt(bx, by) > 0) wet = true;
                    }
                    if (!support || wet) continue;
                    int d = zero ? 0 : Math.Max(Math.Abs(target.X - wx), Math.Abs(target.Y - wy));
                    if (d > short.MaxValue / 2) continue;
                    f.D[at] = (short)d;
                    Push(at, d);
                }
            for (int d = 0; d < buckets.Count; d++)
            {
                if (buckets[d] == null) continue;
                foreach (int at in buckets[d])
                {
                    if (f.D[at] != d) continue;
                    f.Max = Math.Max(f.Max, d);
                    int r = at / f.W, c = at % f.W;
                    for (int dr = -1; dr <= 1; dr++)
                        for (int dc = -1; dc <= 1; dc++)
                        {
                            int nc = c + dc, nr = r + dr;
                            if ((dr | dc) == 0 || nc < 0 || nr < 0 || nc >= f.W || nr >= f.H) continue;
                            int ni = nr * f.W + nc;
                            if (!free[ni] || f.D[ni] >= 0 && f.D[ni] <= d + 1) continue;
                            f.D[ni] = (short)(d + 1);
                            Push(ni, d + 1);
                        }
                }
                buckets[d] = null;
            }
        }

        static long StateKey(in AirNode n)
        {
            // 位置 8px、速度 1px/帧、飞行时间 16 帧一档。只用来剪枝,落点原语最后按真实按键重算、Check 复核
            long lx = (long)MathF.Floor(n.Left / 8f) & 0x7FF, by = (long)MathF.Floor(n.Bottom / 8f) & 0x7FF;
            // 水里起跳(Wet/Out 有一个)横速按 0.25 一档:水里加速每帧只有 0.03~0.06,按 1 一档"按跳"和"按跳+往左"开头几段
            // 永远同一个键,往左那支被剪掉(11-23 水坑 (2323,798) 往左上半砖的跳就是这么丢的)。干地起跳不变
            long vx = (long)MathF.Round(n.Wet || n.Out ? n.Vx * 4f : n.Vx) & 0x3F, vy = (long)MathF.Round(n.Vy) & 0x3F;
            long wing = (n.Wing / 16) & 0x3F, jumping = n.Jumping ? 1 : 0;
            long wet = (n.Wet ? 1 : 0) | (n.Out ? 2 : 0);   // 干地起跳恒 0,键和以前一样
            return lx | by << 11 | vx << 22 | vy << 28 | wing << 34 | jumping << 40 | wet << 41;
        }

        // 沿父链拼出逐帧按键(最后一段只到落地那一帧),交给 Trace 原样仿真成原语
        JumpPrim Capture(List<AirNode> nodes, int parent, byte last, int landTick, int landRow)
        {
            var ctl = new byte[landTick];
            int lastStart = nodes[parent].T;
            for (int i = lastStart; i < landTick; i++) ctl[i] = last;
            for (int at = parent; at > 0; at = nodes[at].Parent)
            {
                int end = nodes[at].T, start = nodes[nodes[at].Parent].T;
                for (int i = start; i < end; i++) ctl[i] = nodes[at].Ctl;
            }
            int prefix = 0;
            while (prefix < ctl.Length && (ctl[prefix] & CtlJump) != 0) prefix++;
            // 表是几条规划线程共用的,_ctl/_captured 是临时状态
            lock (_captureGate)
            {
                _ctl = ctl; _captureTick = landTick; _captureRow = landRow; _captured = null; _track = new List<float>(landTick);
                try { Trace(null, prefix, 0, 0, 0, 0f, 0); }
                finally { _ctl = null; _track = null; }
                var prim = _captured;
                _captured = null;
                return prim;
            }
        }
    }
}

namespace AiTerra.Nav.Core
{
    public sealed partial class JumpTable
    {
        // 按原语的按键逐帧仿真(和 Trace 同一套物理,不查地形),离线对实机轨迹用:返回每帧移动后的 (左缘px, 脚底px, vx, vy),相对起跳站位
        public List<(float Left, float Bottom, float Vx, float Vy, bool Held)> Replay(JumpPrim prim, int ticks)
        {
            var list = new List<(float, float, float, float, bool)>(ticks);
            float left = (_profile.BodyCols * NavUnits.TilePx - _profile.WidthPx) / 2f, bottom = prim.StartDropPx;
            float vx = prim.Steer * prim.StartSpeed, vy = 0f;
            bool jumping = true, wasJumping;
            int wing = _flight ? _profile.WingTimeMax : 0;
            // 二段跳/飞毯:和 Trace 同一套规则(11-14:这里原来没有,没翅膀还走滑翔分支,执行层横向闭环按错的轨迹去追,
            // 飞毯平飘时一直按反方向刹车,落点短了 6 格)
            bool boost = _flight && !_profile.HasWings;
            bool extraAvail = boost && _profile.ExtraJumpTicks > 0, carpetAvail = boost && _profile.HasCarpet;
            int extraLeft = 0, carpetLeft = 0;
            bool prevHeld = false, carpetOn = false;
            bool dashing = false; int dashEnd = 0;
            for (int t = 1; t <= ticks; t++)
            {
                bool held = prim.HeldAt(t);
                if (prim.Bee)
                {
                    // 骑蜂原语按悬停物理重放(同 TraceBee)
                    vx = BeeAir(vx, prim.SteerAt(t));
                    vy = BeeStep(t, held, !held && t > prim.HoldTicks + prim.BeeCoast, vy);
                    left += vx; bottom += vy;
                    list.Add((left, bottom, vx, vy, held));
                    continue;
                }
                vx = StepAir(vx, prim.SteerAt(t), carpetOn);
                if (prim.DashAt > 0) vx = DashStep(t, prim.DashAt, prim.Steer, vx, ref dashing, ref dashEnd, DashRunAir);
                wasJumping = jumping;
                if (jumping && !(held && t <= _profile.JumpHeightTicks)) jumping = false;
                bool carpetNow = false;
                if (jumping) vy = -_profile.JumpSpeed;
                else if (boost)
                {
                    if (!held) extraLeft = 0;
                    if (held && !prevHeld && extraAvail) { vy = -_profile.JumpSpeed; extraLeft = _profile.ExtraJumpTicks; extraAvail = false; }
                    else if (held && extraLeft > 0) { vy = -_profile.JumpSpeed; extraLeft--; }
                    else if (held && !extraAvail && (carpetLeft > 0 || carpetAvail))
                    {
                        if (carpetAvail) { carpetAvail = false; carpetLeft = NavProfile.CarpetTicks; }
                        carpetLeft--;
                        if (vy > -_profile.Gravity) vy = -(_profile.Gravity + 1e-6f);
                        carpetNow = true;
                    }
                }
                prevHeld = held;
                carpetOn = carpetNow;
                if (_flight && _profile.HasWings && held && !jumping && wing > 0) { if (wasJumping) vy = -_profile.JumpSpeed; vy = WingStep(vy); wing--; }
                else if (_flight && _profile.HasWings && held && !jumping && vy > 0f) vy = MathF.Min(vy + _profile.Gravity * GlideMult, _profile.MaxFallSpeed * GlideMult);
                else vy = MathF.Min(vy + _profile.Gravity, _profile.MaxFallSpeed);
                left += vx; bottom += vy;
                list.Add((left, bottom, vx, vy, held));
            }
            return list;
        }
    }
}
