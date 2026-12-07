using System;

namespace AiTerra.Nav.Core
{
    // 【翅膀巡航】(11-07 主播:长途有翅膀就该飞过去,不是在地上走)。
    // 原版长途飞法:一直按住跳 —— 先翅膀飞行到飞行时间用完,接着按住就是滑翔(重力 1/3、下落封顶 maxFall/3),
    // 横向一直按方向,带翅膀时空中能冲到翅膀的水平上限(恶魔之翼 6.25px/帧,比靴子在地上 6 还快)。
    // 一口气能横跨百来格,落地松开跳飞行时间回满,再起飞。
    // 控制规则(仿真和执行用同一份 Next/Keys,执行时按人的真实位置速度闭环,偏差不累积):
    //   Climb:按住跳 + 朝目标按方向;离目标只剩刹车距离时 → Brake
    //   Brake:松开跳 + 反方向刹车,横速掉到 0.3 以下 → Drop
    //   Drop :什么都不按,垂直掉下去落地(有翅膀免摔,主播定)
    // 规划前在快照上逐帧仿真一遍:路上撞墙、撞顶、碰岩浆水刺就不飞;落点要站得住、不在水里。
    // 空中调整(11-07 主播提:要能在空中调整位置):
    //   Rise :起飞先只按跳、不按方向往上升 RiseTicks 帧(起飞点旁边有房子、墙时先升过去)
    //   前视:Climb 时每帧沿当前速度往前探一个刹车距离,前面有挡:
    //        还有飞行时间 → ClimbOver:按住跳、反向收住横速,原地往上爬,前面让开了再回 Climb 往前飞;
    //        飞行时间用完(钩爪也补不上)→ 刹车落在障碍前面,回满飞行时间再起飞。仿真和执行同一条规则
    //   Dip  :前面有挡、头顶又被压着(顶着天花板,往上爬不动):松开跳、收住横速往下沉,前面让开了回 Climb 接着飞。
    //        11-10 主播定的"巡航补翅膀连钩同一格":钩爪挂在天花板上补满翅膀,脱钩后人贴着顶、前面是下垂的石头,
    //        ClimbOver 只会往上顶,原地把 100 帧飞行时间烧光再钩同一格,连着 3 次(直播 #1667 (2322,260) 原地 600 帧;
    //        测试存档同一处被失谐钩爪瞬移进顶上的凹坑,挂了 220 帧掉回地面,比预计少飞 81 列)
    //   Hover:(11-11 悬浮板,主播:"把悬浮板的横移模式加进寻路")会悬停的翅膀,升到前面 HoverLookPx 内、脚下再留 HoverEnterRows 行
    //        都没挡就改按住跳+下+方向平飞:横速上限 10、加速 ×10、高度钉住,飞行时间每帧 −1。前面(留 HoverExitRows 行)挡了回 Climb 往上升;
    //        飞行时间用完回 Climb(就是滑翔);到点刹车也按住跳+下反向刹(加速 ×10,几帧就停)。
    //        以前悬浮板 170 帧飞行时间一直按跳往上冲,40 列一跳就升 70 行,远一点的航点冲出快照顶(72 行)全被判 unknown,
    //        只能 40 列落一次地(11-11 直播 #216:去地牢 2600 列,每跳 280 帧)
    // Edge(11-26 贴墙爬升):往上升时头顶被地板/石头压住,按住跳贴着顶往 EscapeDir 那边横飞,出了遮挡回 Rise 接着升
    public enum CruisePhase : byte { Rise, Climb, ClimbOver, Brake, Drop, Dip, Hover, Edge }

    public sealed class CruisePlan
    {
        public int Dir { get; init; }
        public double TargetX { get; init; }    // 刹车停在这个像素(人中心)
        public int RiseTicks { get; init; }     // 起飞先直升几帧
        public int Refuels { get; init; }       // 仿真里空中用钩爪补了几次翅膀
        public int LandCol { get; init; }
        public int LandRow { get; init; }
        public int ApexRow { get; init; }
        // 降落时按住下穿平台,直到脚到这一行(含)才不穿;-1 = 不穿。执行端照这个按键
        public int ThroughAbove { get; init; } = -1;
        public int Ticks { get; init; }
        public double MaxSpeed { get; init; }   // 仿真里横速最快到多少,日志用
        // 贴墙爬升(11-26):Rise 一直升到脚到这一行(含)以上才转横飞;-1 = 普通巡航(Rise 只升 RiseTicks 帧)
        public int RiseToRow { get; init; } = -1;
        // 贴墙爬升往上顶到地板时往哪边贴着顶横飞找出口(0 = 不找,转横飞朝目标)
        public int EscapeDir { get; init; }
    }

    public static class CruiseSim
    {
        // 横速掉到这么低就松开方向往下掉,剩下的空气阻力几帧就停
        public const double StopVx = 0.3;
        // 刹车距离多留几像素,宁可停早不冲过
        public const double BrakeMargin = 8;
        const int MaxTicks = 1500;

        // 空中按方向的加速度(带翅膀乘 AccRunAccelerationMult)
        static double AirAccel(NavProfile p) => p.RunAcceleration * (p.HasWings && p.WingAccelMult > 0f ? p.WingAccelMult : 1f);
        static double Slow(NavProfile p) => p.RunSlowdown > 0f ? p.RunSlowdown : 0.2;
        // 空中横速上限:带翅膀时原版 WingAirLogicTweaks 把 accRunSpeed 抬到翅膀的值(和靴子取大)
        public static double AirTop(NavProfile p) => Math.Max(Math.Max(p.MaxRunSpeed, p.SprintSpeed), p.HasWings ? p.WingRunSpeed : 0f);

        // 反方向按键刹车每帧掉多少:runSlowdown + runAcceleration(原版 HorizontalMovement 反向分支)
        public static double BrakeDecel(NavProfile p) => Slow(p) + AirAccel(p);

        // 以横速 v(朝目标为正)刹停要滑多远
        public static double BrakeDistance(double v, NavProfile p) => BrakeDistance(v, p, false);

        // hover:按住跳+下刹车(悬停加速 ×HoverAccelMult)
        public static double BrakeDistance(double v, NavProfile p, bool hover)
        {
            if (v <= 0) return 0;
            double d = hover ? Slow(p) + p.RunAcceleration * p.HoverAccelMult : BrakeDecel(p);
            return v * v / (2 * d) + v / 2;
        }

        // ---- 悬停横移(11-11 悬浮板)----
        // 前面看这么远(像素,按悬停速度)都没挡才平飞;离开悬停时只看到刹车距离再多这么点
        const double HoverLookPx = 15 * NavUnits.TilePx;
        // 进悬停要脚下(往前那一路)再空出这么多行,出悬停只要还有这么多行:两档隔开,地面起伏一格不来回切
        public const int HoverEnterRows = 3, HoverExitRows = 1;
        // 刹车按悬停算要还剩这么多飞行时间(刹车几帧就停,留点余量)
        const double HoverBrakeWing = 12;

        static bool UseHoverBrake(NavProfile p, double wingLeft) => p.CanHover && wingLeft >= HoverBrakeWing;

        // 悬停往前:身体框往下多算 rows 行,按悬停速度往前看 HoverLookPx,碰到挡的格就是 true
        public static bool HoverAhead(Func<int, int, NavCell> cell, NavProfile p, double left, double top, int dir, int rows)
        {
            double step = 2 * NavUnits.TilePx / 4.0;   // 半格一探,不漏一格宽的柱子
            double h = p.HeightPx + rows * NavUnits.TilePx;
            for (double d = step; d <= HoverLookPx; d += step)
            {
                double l = left + dir * d;
                int x0 = (int)Math.Floor(l / NavUnits.TilePx), x1 = (int)Math.Floor((l + p.WidthPx - 1e-6) / NavUnits.TilePx);
                int y0 = Row(top), y1 = Row(top + h - 1e-6);
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                        if (Blocks(cell(x, y))) return true;
            }
            return false;
        }

        // 前视最多看这么多帧、每隔几帧探一次
        const int AheadTicks = 30, AheadStep = 2;
        // 刹车距离之外再多看这么远
        const double AheadSlack = 24;

        // 这一格挡不挡飞行:实心、未知、岩浆刺这类(平台从下往上能穿,不算)
        public static bool Blocks(in NavCell c) =>
            c.Has(NavCellFlags.Solid | NavCellFlags.Unknown | NavCellFlags.Lava | NavCellFlags.Hazard | NavCellFlags.Honey);

        // 按当前速度往前探:刹车要滑的距离再多一点之内,身体会不会碰到挡的格。
        // 只按当前高度往前看(下落时把下降算进去):往上飞碰到头顶的东西是贴着天花板横飞,不算前面有挡
        public static bool Ahead(Func<int, int, NavCell> cell, NavProfile p, double left, double top, double vx, double vy)
        {
            vy = Math.Max(vy, 0);
            double speed = Math.Abs(vx);
            if (speed < 0.5) return false;
            int k = (int)Math.Min(AheadTicks, Math.Ceiling((BrakeDistance(speed, p) + AheadSlack) / speed));
            for (int i = AheadStep; i <= k; i += AheadStep)
            {
                double l = left + vx * i, tp = top + vy * i;
                int x0 = (int)Math.Floor(l / NavUnits.TilePx), x1 = (int)Math.Floor((l + p.WidthPx - 1e-6) / NavUnits.TilePx);
                int y0 = Row(tp), y1 = Row(tp + p.HeightPx - 1e-6);
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                        if (Blocks(cell(x, y))) return true;
            }
            return false;
        }

        // tick = 起飞后第几帧(从 1 数);wingLeft = 剩余飞行时间
        public static CruisePhase Next(CruisePhase phase, int tick, int riseTicks, double left, double top, double vx, double vy, double wingLeft,
            int dir, double targetX, NavProfile p, Func<int, int, NavCell> cell, int riseToRow = -1, int escapeDir = 0)
        {
            // 贴墙爬升:升到 riseToRow 才转横飞;升的时候头顶被压住(在地板/石头底下):有 escapeDir 就贴着顶往那边横飞(Edge),
            // 出了遮挡回 Rise 接着升;没有就转横飞朝目标
            bool climbRise = riseToRow >= 0;
            if (climbRise && phase is CruisePhase.Rise or CruisePhase.Edge)
            {
                bool capped = Capped(cell, p, left, top);
                if (Row(top + p.HeightPx - 1e-6) <= riseToRow) phase = CruisePhase.Climb;
                else if (capped) phase = escapeDir != 0 ? CruisePhase.Edge : CruisePhase.Climb;
                else if (phase == CruisePhase.Edge) phase = CruisePhase.Rise;   // 头顶让开了,接着往上升
            }
            else if (phase == CruisePhase.Rise && tick > riseTicks) phase = CruisePhase.Climb;
            if (phase is CruisePhase.Rise or CruisePhase.Climb or CruisePhase.ClimbOver or CruisePhase.Dip or CruisePhase.Hover or CruisePhase.Edge)
            {
                double cx = left + p.WidthPx / 2.0;
                // 贴墙爬升还在升/贴顶找出口:目标横向可能就在头顶附近,不按横向距离刹车
                if (phase is CruisePhase.Rise or CruisePhase.Edge && climbRise) { }
                else if (dir * (targetX - cx) <= BrakeDistance(vx * dir, p, UseHoverBrake(p, wingLeft) && vy != 0) + BrakeMargin) phase = CruisePhase.Brake;
                else if (phase == CruisePhase.Hover)
                {
                    // 飞行时间用完 = 改滑翔;前面低处有挡 = 回去往上升(Climb 自己会再看要不要 ClimbOver)
                    if (wingLeft <= 0 || HoverAhead(cell, p, left, top, dir, HoverExitRows)) phase = CruisePhase.Climb;
                }
                else if (phase == CruisePhase.Climb && p.CanHover && wingLeft > HoverBrakeWing && tick > riseTicks + p.JumpHeightTicks
                    && vy != 0 && !HoverAhead(cell, p, left, top, dir, HoverEnterRows))
                    phase = CruisePhase.Hover;
                else if (phase == CruisePhase.Climb && Ahead(cell, p, left, top, vx, vy))
                    phase = wingLeft <= 0 ? CruisePhase.Brake : Capped(cell, p, left, top) ? CruisePhase.Dip : CruisePhase.ClimbOver;
                // 贴着顶、横速被墙挡没了:按当前速度探不出前面有挡(太慢不探),按满速再探一次
                else if (phase == CruisePhase.Climb && tick > riseTicks + 10 && Math.Abs(vx) < 0.5 && wingLeft > 0
                    && Capped(cell, p, left, top) && Ahead(cell, p, left, top, dir * AirTop(p), vy))
                    phase = CruisePhase.Dip;
                else if (phase is CruisePhase.ClimbOver or CruisePhase.Dip)
                {
                    // 按满速往前探一次:让开了就接着往前飞;往上爬时头顶被压住就改往下沉;没飞行时间了还挡着就落下
                    double probe = dir * Math.Max(Math.Abs(vx), AirTop(p));
                    if (!Ahead(cell, p, left, top, probe, vy)) phase = CruisePhase.Climb;
                    else if (phase == CruisePhase.ClimbOver && Capped(cell, p, left, top)) phase = CruisePhase.Dip;
                    else if (phase == CruisePhase.ClimbOver && wingLeft <= 0) phase = CruisePhase.Brake;
                }
            }
            if (phase == CruisePhase.Brake && vx * dir <= StopVx) phase = CruisePhase.Drop;
            return phase;
        }

        // vy、wingLeft 只给刹车用:在空中、还有飞行时间的悬浮板按住跳+下反向刹(×10 加速,几帧就停)
        public static (bool Jump, bool Down, int Steer) Keys(CruisePhase phase, int dir, double vx, double vy, double wingLeft, NavProfile p, int escapeDir = 0) => phase switch
        {
            CruisePhase.Rise => (true, false, 0),
            CruisePhase.Edge => (true, false, escapeDir),
            CruisePhase.Climb => (true, false, dir),
            CruisePhase.ClimbOver => (true, false, vx * dir > StopVx ? -dir : 0),
            CruisePhase.Hover => (true, true, dir),
            CruisePhase.Brake => UseHoverBrake(p, wingLeft) && vy != 0 ? (true, true, -dir) : (false, false, -dir),
            // 边落边往前:挡路的是从顶上垂下来的东西,落过它的底就过去了;撞到它侧面横速清零也照样接着落
            CruisePhase.Dip => (false, false, dir),
            _ => (false, false, 0)
        };

        // 头顶被压着:身体上面紧挨着的那一行(头顶往上 2 像素以内)有挡的格,按住跳也升不上去
        public static bool Capped(Func<int, int, NavCell> cell, NavProfile p, double left, double top)
        {
            int x0 = (int)Math.Floor(left / NavUnits.TilePx), x1 = (int)Math.Floor((left + p.WidthPx - 1e-6) / NavUnits.TilePx);
            int y = Row(top - 2);
            for (int x = x0; x <= x1; x++)
                if (Blocks(cell(x, y))) return true;
            return false;
        }

        // 原版 HorizontalMovement(空中,带翅膀)。steer 按的方向
        public static double StepX(double vx, int steer, NavProfile p) => StepX(vx, steer, p, false);

        // hover:悬停这一帧(横速上限 HoverRunSpeed、加速 ×HoverAccelMult,PhysicsSimulator 同一套)
        public static double StepX(double vx, int steer, NavProfile p, bool hover)
        {
            double slow = Slow(p), maxRun = p.MaxRunSpeed;
            double acc = hover ? p.RunAcceleration * p.HoverAccelMult : AirAccel(p), top = hover ? p.HoverRunSpeed : AirTop(p);
            double weak = acc * (p.HasWings ? 0.4 : 0.2);
            if (steer != 0)
            {
                double v = vx * steer;
                if (v < maxRun)
                {
                    if (v < -slow) vx += steer * slow;
                    return vx + steer * acc;
                }
                if (v < top) return vx + steer * weak;
            }
            double air = slow * 0.5;
            if (Math.Abs(vx) <= air) return 0;
            return vx - Math.Sign(vx) * air;
        }

        static double WingStep(NavProfile p, double vy)
        {
            vy -= p.WingAscent;
            if (vy > 0) vy -= p.WingFallBrake;
            else if (vy > -p.JumpSpeed * p.WingSlowRiseFrac) vy -= p.WingSlowRise;
            double cap = -p.JumpSpeed * p.WingMaxRiseMult;
            return vy < cap ? cap : vy;
        }

        static int Row(double px) => (int)Math.Floor(px / NavUnits.TilePx);

        // ---- 空中钩爪补翅膀(11-07 主播提)----
        // 原版挂上钩爪那一帧(GrappleMovement 里 RefreshMovementAbilities)飞行时间回满。滑翔(飞行时间用完)时朝前方
        // 打钩爪挂住任何实心或平台,挂上那帧松开跳,下一帧新按下跳脱钩(没正好同高就只是松钩),接着按住就又能飞
        public const int MaxRefuels = 3;
        // 前面没东西可钩:隔这么多帧再看一次(滑近山崖时就钩得到崖壁了)
        public const int RefuelRetryTicks = 8;
        // 离目标不到这么远就不补了,滑过去就行
        const double RefuelMinPx = 20 * NavUnits.TilePx;
        // 试的角度(度,负 = 往上):先平着往前,再斜上、斜下
        static readonly int[] RefuelAngles = { 0, -20, 20, -40, 40, -60, 60 };

        // 这一帧该干什么(仿真和执行共用):先按 Next 定阶段;正在往前飞或刚要因为前面有挡而刹车、飞行时间又用完了,
        // 就试打钩爪补翅膀(fire 给出瞄准点),补得上就不刹车、改成原地往上爬。hookPending = 钩头已经打出去还没挂上
        public static CruisePhase Decide(CruisePhase phase, int tick, int riseTicks, double left, double top, double vx, double vy, double wingLeft,
            int dir, double targetX, NavProfile p, Func<int, int, NavCell> cell, bool hookPending, ref int refuels, ref int nextTry,
            out (double X, double Y, TilePos Tile, int Ticks)? fire, int riseToRow = -1, int escapeDir = 0)
        {
            fire = null;
            var prev = phase;
            phase = Next(phase, tick, riseTicks, left, top, vx, vy, wingLeft, dir, targetX, p, cell, riseToRow, escapeDir);
            double cx = left + p.WidthPx / 2.0;
            // 【贴墙爬升补翅膀】(11-26 主播:"沿着左侧的石头平台一路飞,翅膀不能飞时用钩爪重置,然后继续往上飞")。
            // 还在往上升、飞行时间用完:朝头顶、斜上方(两边都试)打钩挂住石壁,挂上那帧原版回满飞行时间,脱钩接着按住跳往上飞
            if (riseToRow >= 0 && phase is CruisePhase.Rise or CruisePhase.Edge)
            {
                if (hookPending) return phase;
                if (tick >= nextTry && wingLeft <= 0 && p.HasHook && refuels < MaxRiseRefuels)
                {
                    var aim = RiseAim(cell, p, cx, top + p.HeightPx / 2.0, phase == CruisePhase.Edge ? escapeDir : dir);
                    if (aim != null) { fire = aim; refuels++; }
                    else nextTry = tick + RefuelRetryTicks;
                }
                return phase;
            }
            bool far = dir * (targetX - cx) > RefuelMinPx;
            // 钩头在路上:别刹车落下,等挂上补满翅膀
            if (hookPending) return phase is CruisePhase.Brake or CruisePhase.Drop && far ? CruisePhase.ClimbOver : phase;
            bool climbing = phase is CruisePhase.Climb or CruisePhase.ClimbOver
                || phase == CruisePhase.Brake && prev is CruisePhase.Climb or CruisePhase.ClimbOver;
            // 离脚下的地不到几行就不补了:马上落地,钩头还没挂上人就站住了,挂上后反把人拽起来(11-07 测试存档 4701 列)
            if (climbing && far && vy > 1 && NearGround(cell, p, left, top)) climbing = false;   // 往下落、快到地了
            if (climbing && far && tick >= nextTry && wingLeft <= 0 && p.HasHook && refuels < (riseToRow >= 0 ? MaxRiseRefuels : MaxRefuels))
            {
                var aim = RefuelAim(cell, p, cx, top + p.HeightPx / 2.0, dir);
                if (aim != null)
                {
                    fire = aim;
                    refuels++;
                    if (phase == CruisePhase.Brake) phase = CruisePhase.ClimbOver;
                }
                else nextTry = tick + RefuelRetryTicks;
            }
            return phase;
        }

        const int RefuelGroundRows = 6;

        static bool NearGround(Func<int, int, NavCell> cell, NavProfile p, double left, double top)
        {
            int feet = Row(top + p.HeightPx - 1e-6);
            int x0 = (int)Math.Floor(left / NavUnits.TilePx), x1 = (int)Math.Floor((left + p.WidthPx - 1e-6) / NavUnits.TilePx);
            for (int y = feet + 1; y <= feet + RefuelGroundRows; y++)
                for (int x = x0; x <= x1; x++)
                    if (cell(x, y).IsSupport) return true;
            return false;
        }

        // 朝前方几个角度试打钩爪(钩头飞行同 GrappleSim.FlyHook),挑挂点最高的(往上拽,不往墙里拽),同高挑钩头飞得快的。
        // 挂点不能比脚低:钩脚下前方的地面会把人往下拽,补完翅膀马上就撞地(离线仿真实测落得比不钩还早)
        public static (double X, double Y, TilePos Tile, int Ticks)? RefuelAim(Func<int, int, NavCell> cell, NavProfile p, double cx, double cy, int dir)
        {
            int feet = Row(cy + p.HeightPx / 2.0 - 1e-6);
            double range = p.HookRangePx - GrappleSim.RangeMargin;
            (double X, double Y, TilePos Tile, int Ticks)? best = null;
            foreach (int deg in RefuelAngles)
            {
                double a = deg * Math.PI / 180;
                double ax = cx + dir * Math.Cos(a) * range, ay = cy + Math.Sin(a) * range;
                bool unk = false;
                var tile = GrappleSim.FlyHook(cell, p, cx, cy, ax, ay, out int ticks, ref unk);
                if (tile is not { } t || unk || t.Y > feet) continue;
                // 失谐钩爪一挂上人就被传到钩点:挑最靠前的(白赚一段路),不挑最高的(那是顶上的凹坑,传进去还得钻出来)
                if (p.HookTeleports)
                {
                    if (best is not { } tb || dir * (t.X - tb.Tile.X) > 0 || t.X == tb.Tile.X && ticks < tb.Ticks) best = (ax, ay, t, ticks);
                    continue;
                }
                if (best is not { } b || t.Y < b.Tile.Y || t.Y == b.Tile.Y && ticks < b.Ticks) best = (ax, ay, t, ticks);
            }
            return best;
        }

        // 贴墙爬升还在升/贴顶找出口时,横飞方向按人和目标的相对位置定:贴着地板底从地板头绕出去以后,目标往往已经在身后
        // (11-26 实测:往右绕出地板东头升到 217 行,目标 (3748,219) 在左边 6 列,方向还是起飞时的"右",一转横飞就判到点刹车,落到地板外面摔回地面)。
        // 转横飞(Climb)以后不再变。仿真和执行(CruiseFlight)同一条规则
        public static int ClimbDir(int dir, CruisePhase phase, double left, NavProfile p, double targetX, int riseToRow)
        {
            if (riseToRow < 0 || phase is not (CruisePhase.Rise or CruisePhase.Edge)) return dir;
            double d = targetX - (left + p.WidthPx / 2.0);
            return Math.Abs(d) < 8 ? dir : Math.Sign(d);
        }

        // 贴墙爬升一次最多补几次翅膀(每次回满,一次翅膀升几十行)
        public const int MaxRiseRefuels = 8;
        // 往上补翅膀试的角度(度,从水平量,负 = 往上):先正上方,再陡、再斜,dir 那边先试
        static readonly int[] RiseAngles = { -90, -75, -60, -45, -30 };

        // 往上补翅膀的钩点:挂点要比头顶高(钩旁边、脚下的会把人往下拽),挑最高的,同高挑钩头飞得快的
        public static (double X, double Y, TilePos Tile, int Ticks)? RiseAim(Func<int, int, NavCell> cell, NavProfile p, double cx, double cy, int dir)
        {
            int head = Row(cy - p.HeightPx / 2.0);
            double range = p.HookRangePx - GrappleSim.RangeMargin;
            int first = dir == 0 ? 1 : dir;
            (double X, double Y, TilePos Tile, int Ticks)? best = null;
            foreach (int deg in RiseAngles)
                foreach (int s in new[] { first, -first })
                {
                    double a = deg * Math.PI / 180;
                    double ax = cx + s * Math.Cos(a) * range, ay = cy + Math.Sin(a) * range;
                    bool unk = false;
                    var tile = GrappleSim.FlyHook(cell, p, cx, cy, ax, ay, out int ticks, ref unk);
                    if (tile is not { } t || unk || t.Y >= head) continue;
                    if (best is not { } b || t.Y < b.Tile.Y || t.Y == b.Tile.Y && ticks < b.Ticks) best = (ax, ay, t, ticks);
                    if (deg == -90) break;   // 正上方两边一样
                }
            return best;
        }

        // 从站着的这个碰撞箱(left/top 像素,横速 vx)朝 dir 巡航,刹停在 targetX(人中心像素)上方再落下。
        // 成了返回计划(落点站位);路上碰东西、落点站不住、超时返回 null
        public static CruisePlan Plan(in GridOverlay w, NavProfile p, double left, double top, double vx, int dir, double targetX, ref bool sawUnknown, int riseTicks = 0)
            => Plan(w, p, left, top, vx, dir, targetX, ref sawUnknown, out _, riseTicks);

        // why:没飞成的原因(撞墙/撞顶在哪、落点站不住、超时),日志用
        // 【降落穿平台】(11-14 主播:"战斗平台没有实体,理论上不会卡头"):往上飞平台本来就不挡,但降落时一直落在第一层平台上,
        // Test2 出生点→渔场每次都"落(3326,272)不合适"(目标在 345 行,头顶几层战斗平台),只好一段段走。
        // 给了 targetRow 时:没按跳、往下落、脚还在 targetRow-2 行以上,就按住下穿过平台(原版下落按住下不被平台接住)
        // 刹车/降落阶段、往下落、脚还在目标行上方:这一帧要穿平台 —— 松开跳(按着跳是悬停/滑翔,原版不穿平台;
        // 补过翅膀后刹车用"跳+下"悬停刹车,Test2 第一趟就这样落在了 272 行平台上),只按下。仿真和执行共用
        public static bool PassPlatforms(int throughAbove, CruisePhase phase, double vy, int feetRow) =>
            throughAbove >= 0 && phase is CruisePhase.Brake or CruisePhase.Drop && vy > 0 && feetRow < throughAbove;

        public static CruisePlan Plan(in GridOverlay w, NavProfile p, double left, double top, double vx, int dir, double targetX, ref bool sawUnknown, out string why, int riseTicks = 0,
            Action<string> trace = null, int targetRow = -1, int riseToRow = -1, int escapeDir = 0)
        {
            int throughAbove = targetRow > 0 ? targetRow - 2 : -1;
            var grid = w;
            NavCell Cell(int x, int y) => grid[x, y];
            why = "";
            if (!p.HasWings || dir == 0) { why = "no_wings"; return null; }
            double vy = 0, maxSpeed = Math.Abs(vx), minTop = top, startTop = top;
            double wing = p.WingTimeMax;
            int jh = p.JumpHeightTicks;
            int jumpLeft = 0;
            var phase = riseTicks > 0 || riseToRow >= 0 ? CruisePhase.Rise : CruisePhase.Climb;
            int refuels = 0, hookStage = 0, hookWait = 0, refuelsDone = 0, nextTry = 0;
            double hookX = 0, hookY = 0;
            int curDir = dir;
            for (int t = 1; t <= MaxTicks; t++)
            {
                curDir = ClimbDir(curDir, phase, left, p, targetX, riseToRow);
                if (hookStage <= 1)
                {
                    phase = Decide(phase, t, riseTicks, left, top, vx, vy, wing, curDir, targetX, p, Cell, hookStage == 1, ref refuels, ref nextTry, out var fire, riseToRow, escapeDir);
                    if (fire is { } a)
                    {
                        trace?.Invoke($"t={t} 补翅膀 人{At(left, top, p)} 钩 ({a.Tile.X},{a.Tile.Y}) {a.Ticks}帧");
                        hookStage = 1; hookWait = a.Ticks; hookX = a.Tile.X * NavUnits.TilePx + 8; hookY = GrappleSim.HookCenterY(Cell(a.Tile.X, a.Tile.Y), a.Tile.Y);
                    }
                }
                if (hookStage == 1 && --hookWait <= 0) hookStage = 2;
                if (hookStage == 2 && p.HookTeleports)
                {
                    // 失谐钩爪:挂上这一帧人就被传到钩点跟前(朝钩点每步 12 像素走到撞住为止),不是只被拉两帧
                    for (int k = 0; k < GrappleSim.TeleportSteps; k++)
                    {
                        double tdx = hookX - (left + p.WidthPx / 2.0), tdy = hookY - (top + p.HeightPx / 2.0);
                        double td = Math.Sqrt(tdx * tdx + tdy * tdy);
                        if (td <= 0.01) break;
                        double ts = td > 12 ? 12 / td : 1, tvx = tdx * ts, tvy = tdy * ts, ol = left, ot = top;
                        if (!GrappleSim.Move(w, p, ref left, ref top, ref tvx, ref tvy, out _, ref sawUnknown)) { why = $"hook_hazard t={t} {At(left, top, p)}"; return null; }
                        if (Math.Abs(left - ol) + Math.Abs(top - ot) < 0.01) break;
                    }
                    trace?.Invoke($"t={t} 传送到 {At(left, top, p)}");
                }
                if (hookStage >= 2)
                {
                    // 挂着:横移、跳跃、重力都不走,速度就是拉力;飞行时间回满。第二帧按跳脱钩(vy 不正好是 0,只加 0.01)
                    wing = p.WingTimeMax;
                    double hdx = hookX - (left + p.WidthPx / 2.0), hdy = hookY - (top + p.HeightPx / 2.0);
                    double hd = Math.Sqrt(hdx * hdx + hdy * hdy);
                    double hs = hd > p.HookPullSpeed ? p.HookPullSpeed / hd : 1;
                    vx = hdx * hs; vy = hdy * hs;
                    if (hookStage == 3) vy += 0.01;
                    if (!GrappleSim.Move(w, p, ref left, ref top, ref vx, ref vy, out _, ref sawUnknown)) { why = $"hook_hazard t={t} {At(left, top, p)}"; return null; }
                    if (hookStage == 3) refuelsDone++;
                    hookStage = hookStage == 2 ? 3 : 0;
                    jumpLeft = 0;
                    minTop = Math.Min(minTop, top);
                    continue;
                }
                var (hold, down, steer) = Keys(phase, curDir, vx, vy, wing, p, escapeDir);
                bool through = PassPlatforms(throughAbove, phase, vy, Row(top + p.HeightPx - 1e-6));
                if (through) { hold = false; down = true; }
                // 悬停:空中(帧首 vy≠0)按住跳+下、还有飞行时间(PhysicsSimulator.Step 的 hovering,IL 核过)
                bool hov = hold && down && p.CanHover && wing > 0 && vy != 0;
                vx = StepX(vx, steer, p, hov);

                // 竖直:和 JumpTable 同一套顺序。第 1 帧起跳(地上新按下),之后按住的帧写 -jumpSpeed;
                // 跳跃计数用完那帧接上翅膀;飞行时间用完还按着、在往下落就是滑翔
                if (hov)
                {
                    // 悬停顶替重力那一步:×0.9,在 (−2,1) 里就钉住;飞行时间按着左右 −1、不按 −0.5
                    if (jumpLeft > 0) { vy = -p.JumpSpeed; jumpLeft--; }
                    vy *= 0.9;
                    if (vy > -2 && vy < 1) vy = 1e-5;
                    wing = Math.Max(0, wing - (steer != 0 ? 1 : 0.5));
                }
                else if (hold)
                {
                    if (t == 1) { vy = -p.JumpSpeed; jumpLeft = jh; }
                    else if (jumpLeft > 0) { vy = -p.JumpSpeed; jumpLeft--; }
                    bool flying = jumpLeft == 0 && t > 1 && wing > 0 && vy != 0;
                    if (flying) { vy = WingStep(p, vy); wing -= 1; }
                    // 羽翼史莱姆(11-18 实测):飞行计数用完、还往上冲时也已经按 1/3 重力减速(-5.04 到 +3.34 用了 63 帧,每帧 0.133),翅膀只有往下落时才算滑翔
                    else if (jumpLeft == 0 && t > 1 && wing <= 0 && (vy > 0 || p.Pillion)) vy = Math.Min(vy + p.Gravity * p.GlideMult, p.MaxFallSpeed * p.GlideMult);   // 羽落时已 ÷3 不再乘
                    else vy = Math.Min(vy + p.Gravity, p.MaxFallSpeed);
                }
                else
                {
                    jumpLeft = 0;
                    vy = Math.Min(vy + p.Gravity, p.MaxFallSpeed);
                }

                double vx0 = vx, vy0 = vy;
                if (!GrappleSim.Move(w, p, ref left, ref top, ref vx, ref vy, out bool floor, ref sawUnknown, through)) { why = $"{(sawUnknown ? "unknown" : "hazard")} t={t} {At(left, top, p)}"; return null; }
                maxSpeed = Math.Max(maxSpeed, Math.Abs(vx));
                minTop = Math.Min(minTop, top);
                bool hitX = vx0 != 0 && vx == 0, hitCeiling = vy0 < 0 && vy == 0;
                // 顶着天花板飞没关系(主播 11-07):原版撞顶 vy 清零、跳跃计数清零,横着照样往前,出了遮挡再往上
                if (hitCeiling) jumpLeft = 0;
                // 贴着墙往上爬、刚起飞直升、刹车时擦到墙没关系(原版横着那一轴停住,竖直照走);全速往前飞撞墙才算没看准
                if (hitX && phase is CruisePhase.Climb or CruisePhase.Hover or CruisePhase.Edge && !floor) { why = $"wall t={t} {phase} {At(left, top, p)}"; return null; }
                // 贴墙爬升:还在升/贴顶却已经掉回起飞高度以下两格(钩不到东西、翅膀用完往下滑),这次升不上去,早点收工(省主线程仿真时间)
                if (riseToRow >= 0 && phase is CruisePhase.Rise or CruisePhase.Edge && top > startTop + 2 * NavUnits.TilePx) { why = $"升不上去 最高脚行{Row(minTop + p.HeightPx - 1e-6)} 补{refuelsDone}"; return null; }
                if (trace != null && t % 10 == 0) trace($"t={t} {phase} 人{At(left, top, p)} v=({vx:0.00},{vy:0.00}) 翅膀{wing}");
                if (!floor || t < 3) continue;

                // 落地:地上刹车,对到最近的整列
                int row = Row(top + p.HeightPx - 1e-6);
                int brake = 0;
                double v = vx;
                double slow = Slow(p) + p.RunAcceleration;
                while (Math.Abs(v) > 0.01 && brake < 120)
                {
                    v = Math.Abs(v) <= slow ? 0 : v - Math.Sign(v) * slow;
                    double vv = v, vz = 0;
                    if (!GrappleSim.Move(w, p, ref left, ref top, ref vv, ref vz, out _, ref sawUnknown)) { why = "brake_hazard"; return null; }
                    if (vv == 0) v = 0;
                    brake++;
                }
                double slack = p.BodyCols * NavUnits.TilePx - p.WidthPx;
                int col = (int)Math.Round((left - slack / 2) / NavUnits.TilePx, MidpointRounding.AwayFromZero);
                if (!w.Standable(col, row, p.BodyCols, p.BodyRows)) { why = $"land_unstandable ({col},{row})"; return null; }
                if ((w.BodyFlags(col, row, p.BodyCols, p.BodyRows) & (NavCellFlags.Water | NavCellFlags.Wade | NavCellFlags.Lava)) != 0) { why = $"land_wet ({col},{row})"; return null; }
                int align = (int)Math.Ceiling(Math.Abs(col * NavUnits.TilePx + slack / 2 - left) / Math.Max(0.5, p.MaxRunSpeed));
                return new CruisePlan
                {
                    Dir = dir, TargetX = targetX, RiseTicks = riseTicks, Refuels = refuelsDone, LandCol = col, LandRow = row,
                    ApexRow = Row(minTop + p.HeightPx - 1e-6), Ticks = t + brake + align, MaxSpeed = maxSpeed, ThroughAbove = throughAbove,
                    RiseToRow = riseToRow, EscapeDir = escapeDir
                };
            }
            why = "timeout";
            return null;
        }

        static string At(double left, double top, NavProfile p) => $"({(int)Math.Floor((left + p.WidthPx / 2.0) / NavUnits.TilePx)},{Row(top + p.HeightPx - 1e-6)})";
    }
}
