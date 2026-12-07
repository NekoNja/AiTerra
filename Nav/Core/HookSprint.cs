using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 【钩跑】(11-22 主播:"人物要往右侧走,跳至半空中钩爪向右侧地面勾会有一个加速度,获得这个加速度后,使用云中瓶子或沙暴瓶
    // 来获得向上的推力,但是人物继承了钩爪的速度,即可快速前行")。没翅膀、有钩爪、有二段跳时,走廊/地表巡航用它代替走路。
    //
    // 原版物理(tML 1.4.4.9 反编译 Player.cs,11-22 逐段核对):
    //  · Player.Update 里整段移动(HorizontalMovement / JumpMovement / 重力)包在 `grappling[0] == -1` 里:挂着钩时不加重力、不按跑步加减速。
    //  · GrappleMovement:每帧 velocity = (钩头中心 - 人中心) 截到拉力 speed(普通 11;蝙蝠钩 315 是 14;487/935 12;月钩 646~649 16;
    //    Port145 双钩 12.5)。= wiki 的"牵引速度 56 mph"(mph ≈ 5.09 × 像素/帧)。挂着每帧 RefreshMovementAbilities:二段跳、翅膀时间回满,fallStart 重置。
    //  · 挂着按跳(新按下):tML 原样拉力竖直分量恰好 0 才给半跳,否则只 vy += 0.01 并收掉所有钩;Port145 1.4.5 规则 = 原速度 <2 才跳满跳。
    //    快速拉动中按跳 = 只松钩,速度原样保留(这就是"继承钩爪的速度"),而且二段跳是满的。
    //  · 松钩后 HorizontalMovement:横速超过跑速上限(且超过加速靴速)时,按着方向也不再加速,地上每帧 -runSlowdown(0.2)、
    //    空中每帧 -runSlowdown×0.5(0.1)。只这一处减速,没有硬上限钉回跑速:11 像素/帧松钩,空中 80 帧才掉到 3。
    //    有加速靴(accRunSpeed 6)时空中横速在 3~6 之间按着方向不衰减(那个分支在空中什么都不做)。
    //  · 二段跳(ExtraJumpLoader.PerformJump):只改竖直:vy = -jumpSpeed、jump = jumpHeight×时长倍率(云 0.75、沙暴 3、暴雪 1.5、放屁 2、海啸 1.25),
    //    横速一点不动。生效期间(按住、jump>0)UpdateHorizontalSpeeds 改跑速上限:沙暴 ×2(→6)、暴雪/坐骑 ×1.5、放屁 ×1.75、海啸 ×1.25;
    //    上限变高只影响"横速低于上限时按方向加速",高于上限照样每帧 -0.1。
    //  · 钩头:QuickGrapple 在移动之后、碰撞之前从人中心出手(速度 = 瞄准方向 × shootSpeed,不叠人的速度),
    //    弹幕 AI 每帧先看离人中心超没超射程、再看中心 10×10 压到的格(见 GrappleSim.FlyHook),挂上后下一帧人才开始被拉。
    //  · 摔伤:fallStart 在挂钩、jump>0、落地时重置;落地掉了 >25+extraFall 行才疼。这里按 20 行(NavUnits.MaxUnprotectedFallTiles)算。
    //
    // 一个"循环"(SprintCycle):第 0 帧松开跳 → 第 1..Hold 帧按住跳(地上=普通跳、空中=二段跳;Hold 0 = 不跳)→ 第 FireAt 帧朝 Aim 甩钩
    // → 挂上被拉 → 离钩点横向不到 ReleaseDist(或拉够 MaxPull 帧)按跳松钩 → 下一帧开始下一个循环。挂上那一下二段跳又回满了,
    // 所以空中能一直"钩、松、二段跳、再钩"不落地。每个循环开始时从当前状态把几十种按法各仿真一遍,挑单位时间前进最多、
    // 而且随后刹车落地也安全的那种(滚动时域,执行端每个循环拿真实状态重选一次)。
    // Jump2At/Hold2(11-22 主播:"先跳然后出勾,然后云朵瓶子到达最佳位置,钩爪勾到地面把人往前拽"):出手以后、钩头还在飞时第 Jump2At 帧起再按 Hold2 帧跳
    // (地上起步 = 普通跳之后接二段跳;空中 Hold 0 = 先出钩再二段跳),挂上时人正好在高处。0 = 不按
    // JumpDelay < 0 = 落地就跳(11-22 主播:"一旦人物接触到了地面后,速度就由斜下变为正右,这时候起跳可以完美继承速度"):不按跳,落地那一帧起按 Hold 帧
    // (落地那帧 vy 被地面清零、横速还在;地面起跳只多付一帧摩擦 0.2,二段跳也刚回满)。
    // JumpDelay:开头的跳晚这么多帧再按(11-22 主播:"钩爪向下后会立马跳跃,导致两个向量冲突……松掉钩爪后先让人物跑一下然后再起跳")。
    // 原版二段跳只把 vy 设成 -jumpSpeed、横速不动,所以"冲突"在竖直方向:往下拽出来的下落速度被一下抹掉。晚几帧跳 = 先顺着下拽的方向下去(或落地跑几步)再跳
    // BackTicks:前几帧往反方向按(11-22 主播:"当规划不出来的时候(比如上坡),人物可以往反方向跳跃然后向右上方出勾来获得速度")
    // BreakFall:滑翔时二段跳留着,往下掉了 10 行以上、离地不到 6 行时按一下(jump>0 那帧原版重置摔落起点,落地不疼)。
    // 11-22 主播:"当人物在很高处时,其实仍然可以继续往右走,而不是非得回头走半山腰的坐标";之前山顶往右滑会掉 30 多行超摔伤线,只能收尾走下坡
    // EndAt>0 = 滑翔循环:不出钩,只按跳(二段跳托着)飞到第 EndAt 帧就结束(11-22 主播:"偶尔会有钩爪尝试勾下坡路段,这是主要阻碍"——先飞过下坡再钩远处)
    public readonly record struct SprintCycle(int Dir, int Hold, int FireAt, double AimX, double AimY, TilePos AimTile, double ReleaseDist, int MaxPull, int Jump2At = 0, int Hold2 = 0, int EndAt = 0, int JumpDelay = 0, bool BreakFall = false, int BackTicks = 0, int DashAt = 0);

    // 收尾:空中按什么(Steer = -Dir 刹车、0 不按、Dir 接着往前),要不要用二段跳拖一下;落地后反向刹到跑速以下就交回寻路
    public readonly record struct SprintFinish(int Dir, int Steer, bool Extra, bool BreakFall = false, int DropTo = 0);

    // 人的状态(和原版字段一一对应)。仿真和执行用同一份
    public struct SprintState
    {
        public double L, T, Vx, Vy;
        public int Jump;            // player.jump
        public bool RelJump;        // player.releaseJump
        public bool ExtraAvail;     // AnyExtraJumpUsable
        public bool ExtraActive;    // 二段跳生效中(跑速倍率)
        public bool Hooked;
        public double Hx, Hy;       // 挂住的钩头中心
        public int PullTicks;
        public bool HookFly;        // 钩头在飞
        public double Fx, Fy, Fvx, Fvy;
        public int FlyTicks;
        public int FallStartRow;
        public bool Wet;            // 这一帧开头身体在水里
        public int DashDelay;       // player.dashDelay:<0 冲刺中,>0 冷却,0 能冲(原版挂着钩时整个冲刺逻辑不跑,冷却也不走)
        public bool Grounded => !Hooked && Vy == 0;
    }

    // 一个循环里跟踪按到哪了(执行端和仿真同一份)
    public struct CycleRun
    {
        public int Off;
        public bool ForceRelease;   // 拉到贴住不动:按跳(1.4.5 规则下速度 <2 给一次完整的钩爪跳)
        public double LatchRem;     // 挂上那一帧离钩点的横向距离(ReleaseDist < 0 = 拉到一半松)
        public int LandOff;   // 落地就跳(JumpDelay < 0):落地后那一帧的序号
        public bool Fired, Latched, Released;
    }

    public sealed class HookSprintPlan
    {
        public int Dir { get; init; }
        public double TargetX { get; init; }
        public int TargetRow { get; init; } = -1;   // 目标脚行(收尾按住下穿平台掉到这一行),-1 不管
        public int Ticks { get; init; }
        public int Cycles { get; init; }
        public int LandCol { get; init; }
        public int LandRow { get; init; }
        public int ApexRow { get; init; }
        public double MaxSpeed { get; init; }
        public double AvgSpeed { get; init; }
        public List<(double X, double Y, double Vx, double Vy)> Track { get; init; }
        public List<SprintCycle> Plan { get; init; }
        // 执行端每一下也按这条线挑(NavRunner 设)
        public Func<int, int, bool> RowLimit { get; set; }
    }

    public static class HookSprintSim
    {
        // /nav_caps {"hooksprint":false} 关
        public static bool Enabled = true;
        // 只许空中版(出手后不许落地滑,= 主播描述的"甩钩→松钩→二段跳"),对比用。/nav_caps {"hooksprint_air":true}
        // 默认开:离线三段地形空中版 平地慢 4%、起伏快 10%、带沟快 4%;贴地滑靠的是"挂着不迈台阶",真实地表的小坎、斜坡、地上的怪都会挡
        public static bool AirOnly = true;
        // 站地上不跳直接钩远处被拽着走(主播:"勾到能勾到的最远距离,过一会儿收钩……不需要跳跃"),挂着贴地最多这么多帧;碰到小坎仿真里会被挡停,自己否掉
        const int MaxHookedSlide = 20;
        // 【钩着过水】(11-22 主播:"人物遇水卡住了,你能尝试用钩爪强行过水吗"):允许身体进普通水(岩浆、蜂蜜照旧不行),水里按原版水物理算;
        // 泡水/蜂蜜的帧按站地上扣分(主播:"水只要不涉及水里挖掘,大部分情况不会淹死,可以无视,但水里会慢一点")。/nav_caps {"hooksprint_water":false} 关
        public static bool WaterCross = true;
        static bool InWater(in GridOverlay w, NavProfile p, in SprintState s) =>
            (w.FlagsIn(new TileRect(Col(s.L), Row(s.T), Col(s.L + p.WidthPx - 1e-6), Row(s.T + p.HeightPx - 1e-6))) & NavCellFlags.Water) != 0;
        // 液体蜂蜜在格子里记成 Water|Sticky(蜂蜜块是实心+Sticky,身体进不去)
        static bool InHoney(in GridOverlay w, NavProfile p, in SprintState s)
        {
            for (int x = Col(s.L); x <= Col(s.L + p.WidthPx - 1e-6); x++)
                for (int y = Row(s.T); y <= Row(s.T + p.HeightPx - 1e-6); y++)
                    if (w[x, y].Has(NavCellFlags.Water) && w[x, y].Has(NavCellFlags.Sticky)) return true;
            return false;
        }
        public static Action<string> Debug;

        // 【空中滞留】(11-22 主播:"尽量让人物少落地,尽可能在空中滞留……可能需要沙暴瓶辅助,以及更好的钩子,例如宝石钩,人物可能不会比现在快,但是会非常稳定的飞行")。
        // 打分在"单位时间前进"上扣:这一下里站地上的帧占比、结束时离地太近(<4 行)、结束时往下掉得太快(>6);两步前瞻按两步分数的时间加权平均。
        // /nav_caps {"hooksprint_float":true}
        public static bool Float = true;
        // FloatBelowW:结束时脚比前方 20 列内最高的地面低多少行,每行扣 0.1(11-22 主播截图:两座山之间的小谷,该在左坡上保持高度横飞到右边台子,
        // 它却顺着坡下到谷底再爬上来;下去以后还得爬回来,单看这一下看不出来)
        const double FloatGroundW = 4, FloatLowW = 0.4, FloatFallW = 0.3, FloatBelowW = 0.1;
        static double FloatPenalty(in GridOverlay w, NavProfile p, in SprintState end, int ground, int ticks, int dir) =>
            FloatGroundW * ground / Math.Max(1, ticks) + (end.Grounded ? 0 : FloatLowW * Math.Max(0, 4 - Clearance(w, p, end))) + FloatFallW * Math.Max(0, end.Vy - 6)
            + FloatBelowW * BelowAhead(w, p, end, dir);

        // 脚比前方 1~20 列里最高的地面低几行(不低给 0)
        static int BelowAhead(in GridOverlay w, NavProfile p, in SprintState s, int dir)
        {
            int ccol = Col(s.L + p.WidthPx / 2.0), crow = Row(s.T + p.HeightPx / 2.0), feet = Row(s.T + p.HeightPx - 0.001);
            int top = int.MaxValue;
            for (int d = 1; d <= 20; d++)
            {
                int r = SurfaceAt(w, ccol + dir * d, crow);
                if (r >= 0) top = Math.Min(top, r);
            }
            return top == int.MaxValue ? 0 : Math.Max(0, feet + 1 - top);
        }

        // 同上,格子从 cell 读(执行端读实时地图)
        public static int Clearance(Func<int, int, NavCell> cell, NavProfile p, in SprintState s)
        {
            int feet = Row(s.T + p.HeightPx - 0.001);
            int c0 = Col(s.L), c1 = Col(s.L + p.WidthPx - 1e-6);
            for (int k = 1; k <= 30; k++)
                for (int c = c0; c <= c1; c++)
                    if (cell(c, feet + k).Has(NavCellFlags.Solid | NavCellFlags.PlatTop | NavCellFlags.Unknown)) return k - 1;
            return 30;
        }

        // 脚下到第一层能站的(实心或平台)有几行,最多看 30 行
        public static int Clearance(in GridOverlay w, NavProfile p, in SprintState s)
        {
            int feet = Row(s.T + p.HeightPx - 0.001);
            int c0 = Col(s.L), c1 = Col(s.L + p.WidthPx - 1e-6);
            for (int k = 1; k <= 30; k++)
                for (int c = c0; c <= c1; c++)
                    if (w[c, feet + k].Has(NavCellFlags.Solid | NavCellFlags.PlatTop | NavCellFlags.Unknown)) return k - 1;
            return 30;
        }
        // 至少比走路快这么多才用
        // 走路那头按平地估(WalkTicks),上坡、跳台阶真实要慢得多(11-22 测试世界山脚 10 列走了 314 帧,估 ~60),所以不再加余量
        // 11-22 下午:主播要"默认用钩跑,实在不行再走";走路改用寻路路线的边耗时估,钩跑预计慢 10% 以内也用
        public const double MinGain = 0.9;
        // 带云朵瓶/沙暴瓶这类二段跳时更偏向钩跑(11-22 主播:"可以把钩爪+云朵瓶/沙暴的寻路调整成比走路高很多吗"):预计比走路慢 60% 以内也用
        public const double MinGainExtraJump = 0.6;
        public static double GainFor(NavProfile p) => p.ExtraJumps && p.ExtraJumpTicks > 0 ? MinGainExtraJump : MinGain;
        const int MaxCycles = 120, MaxTicks = 4000, MaxCycleTicks = 140, FinishTicks = 220;
        // 钩头出手后这么多帧还没挂上就算没钩到
        public const int MaxHookFly = 45;
        // 30 以后(11-22 主播:"在某个点位人物可以直接飞出去,而不是非得沿着山脊下去……在空中向下勾然后接云朵瓶来抵御摔落"):
        // 先带着速度从山顶飞出去,落到谷底进了射程再往下钩,挂上那下重置摔落起点、二段跳回满
        static readonly int[] FireOffsets = { 1, 4, 8, 12, 17, 23 };
        // 晚出手:23 帧以后人在往下掉时每 3 帧试一次(谷底刚进射程、又得赶在落地前挂上,窗口只有几帧),只试最远的 4 个挂点
        const int LateFireMax = 74;
        // (-1, _) = 拉到一半松(11-22 主播:"勾一个稍远的地方然后把人拽过去,角色不跳跃,钩爪收到一半左右收钩,然后进行下一个")
        static readonly (double, int)[] Releases = { (16, 60), (48, 60), (96, 60), (-1, 60), (0, 1), (0, 3) };
        // 滞留模式多两种"挂上只拉几帧就松":拿到横速就走,不被拉向地面(下山时一路贴着坡被拽下去是最慢最险的)
        static readonly (double, int)[] FloatReleases = { (48, 60), (96, 60), (0, 1), (0, 3), (0, 8), (-1, 60) };
        // 出手后第几帧按二段跳(-1 = 不按)
        static readonly int[] Jump2Delays = { -1, 2, 7, 13 }, NoJump2 = { -1 };
        static readonly int[] LateJump2 = { -1, 2 };
        static readonly int[] GlideEnds = { 12, 24, 36, LandEnd };
        static readonly (double, int)[] LateReleases = { (48, 60) }, FloatLateReleases = { (48, 60), (0, 6) };
        public static bool NoSecondJump = Environment.GetEnvironmentVariable("HS_NOJ2") == "1";
        // 3、4 列:山顶往下时谷底常在射程外,只能先钩坡边(11-22 测试世界两座 40 行的山)
        static readonly int[] AimCols = { 3, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 25, 28 };
        // 人在水里:再加前方 1~2 列(贴着岸边时钩崖顶边角,拉上去按跳出水)
        static readonly int[] NearAimCols = { 1, 2, 3, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 25, 28 };

        public static bool Usable(NavProfile p) =>
            // 二段跳不再是必需(11-22 主播:"希望在没有云朵瓶的情况用钩爪提速"):没有就只用普通跳(落地就跳)和空中直接接下一钩
            Enabled && p.HasHook && p.HookPulls && !p.HookTeleports
            && !p.HasWings && !p.Merman && p.Wind == 0f && p.HookShootSpeed > 1f;

        static int Row(double px) => (int)Math.Floor(px / NavUnits.TilePx);
        static int Col(double px) => (int)Math.Floor(px / NavUnits.TilePx);
        static double Slow(NavProfile p) => p.RunSlowdown > 0 ? p.RunSlowdown : 0.2;

        // 原版 HorizontalMovement(按方向 steer,地上看上一帧 vy==0)
        // ice:站在冰上(NavCellFlags.Slippery,12-01 主播"冰太滑"):原版 runAcceleration ×0.7、runSlowdown ×0.1;197 加速 ×0.6、减速 0
        public static double Horizontal(NavProfile p, double vx, int steer, bool ground, bool extra, NavCell floor = default)
        {
            bool ice = ground && JumpPrim.CheckIce && floor.Has(NavCellFlags.Slippery), ice2 = ice && floor.Has(NavCellFlags.Slippery2);
            double maxRun = p.MaxRunSpeed * (extra ? p.ExtraJumpRunMult : 1f);
            double acc = p.RunAcceleration * (extra ? p.ExtraJumpAccMult : 1f) * (ice2 ? 0.6 : ice ? 0.7 : 1.0);
            double accRun = Math.Max(p.SprintSpeed, p.MaxRunSpeed);
            double slow = ice2 ? 0 : Slow(p) * (ice ? 0.1 : 1.0);
            if (steer != 0 && vx * steer < maxRun)
            {
                if (vx * steer < -slow) vx += steer * slow;
                return vx + steer * acc;
            }
            if (steer != 0 && vx * steer < accRun)
            {
                if (ground)
                {
                    if (vx * steer < -slow) vx += steer * slow;
                    vx += steer * acc * 0.2;
                }
                return vx;
            }
            double a = ground ? slow : slow * 0.5;
            return Math.Abs(vx) > a ? vx - Math.Sign(vx) * a : 0;
        }

        // 一帧。keys:方向、跳、这帧出手(朝 ax,ay)。返回 false = 碰了不能碰的(岩浆/刺/水/荆棘/未知/怪)、摔伤
        public static bool Step(in GridOverlay w, NavProfile p, ref SprintState s, int steer, bool jump, bool fire, double ax, double ay,
            ref bool unknown, Func<double, double, bool> danger, out bool landed, int dash = 0, bool down = false)
        {
            landed = false;
            // 水里(原版 Player.Update:普通水 重力 0.2、下落上限 5、跳 30 帧 6.01;WaterCollision 每帧只走速度的一半,撞上的那一轴按撞后的值)
            bool wet = WaterCross && InWater(w, p, s);
            // 蜂蜜(11-22 主播:"蜂蜜可以碰,蜂蜜只是更粘稠的水"):原版 重力 0.1、下落上限 3、HoneyCollision 每帧只走速度的四分之一,跳跃参数同干地
            bool honey = wet && InHoney(w, p, s);
            s.Wet = wet;
            double js = honey ? p.JumpSpeed : wet ? (p.WetJumpSpeed > 0 ? p.WetJumpSpeed : p.JumpSpeed + 1.0) : p.JumpSpeed;
            int jh = honey ? p.JumpHeightTicks : wet ? (p.WetJumpTicks > 0 ? p.WetJumpTicks : p.JumpHeightTicks + 15) : p.JumpHeightTicks;
            int xh = honey ? p.ExtraJumpTicks : wet ? (int)(jh * (p.ExtraJumpTicks / (double)Math.Max(1, p.JumpHeightTicks))) : p.ExtraJumpTicks;
            if (!s.Hooked)
            {
                bool ground = s.Vy == 0;
                if (ground) s.ExtraAvail = p.ExtraJumps;
                s.Vx = Horizontal(p, s.Vx, steer, ground, s.ExtraActive, ground ? JumpPrim.FloorOf(w, Col(s.L + p.WidthPx / 2.0), Row(s.T + p.HeightPx + 0.001)) : default);
                if (jump)
                {
                    if (s.Jump > 0)
                    {
                        if (s.Vy == 0) s.Jump = 0;
                        else { s.Vy = -js; s.Jump--; }
                    }
                    else if ((ground || s.ExtraAvail) && s.RelJump)
                    {
                        s.Vy = -js;
                        if (ground) { s.Jump = jh; s.ExtraAvail = p.ExtraJumps; }
                        else { s.Jump = xh; s.ExtraAvail = false; s.ExtraActive = true; }
                    }
                    s.RelJump = false;
                }
                else { s.Jump = 0; s.RelJump = true; }
                if (s.Jump == 0) s.ExtraActive = false;
                // 冲刺(原版 DashMovement,在 JumpMovement 之后,只在没挂钩时跑):冷却倒数;冲刺中 >DashCap ×DashDecay、>跑速 ×DashDecay2,
                // 降到跑速冲刺结束、横速钉到跑速、冷却 DashCooldown;能冲且这帧要冲 = 横速设成 ±DashSpeed(撞墙减半没建模)
                if (p.HasDash)
                {
                    if (s.DashDelay > 0) s.DashDelay--;
                    else if (s.DashDelay < 0)
                    {
                        double a = Math.Abs(s.Vx), run = Math.Max(p.MaxRunSpeed, p.SprintSpeed);
                        if (a > p.DashCap) s.Vx *= p.DashDecay;
                        else if (a > run) s.Vx *= p.DashDecay2;
                        else { s.DashDelay = p.DashCooldown; s.Vx = s.Vx < 0 ? -run : s.Vx > 0 ? run : 0; }
                    }
                    else if (dash != 0) { s.Vx = dash * p.DashSpeed; s.DashDelay = -1; }
                }
                s.Vy = honey ? Math.Min(s.Vy + 0.1 * p.FallMult, 3.01 * p.FallMult) : wet ? Math.Min(s.Vy + 0.2 * p.FallMult, 5.01 * p.FallMult) : Math.Min(s.Vy + p.Gravity, p.MaxFallSpeed);   // 羽落水里也 ÷3
            }
            double cx = s.L + p.WidthPx / 2.0, cy = s.T + p.HeightPx / 2.0;
            if (fire)
            {
                double dx = ax - cx, dy = ay - cy, len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1) { StepFail = "瞄点太近"; return false; }
                s.HookFly = true; s.Fx = cx; s.Fy = cy; s.FlyTicks = 0;
                s.Fvx = dx / len * p.HookShootSpeed; s.Fvy = dy / len * p.HookShootSpeed;
                // 单钩类出手就收旧钩(这帧不拉,速度是上一帧的拉力)
                if (s.Hooked && p.HookSingle) s.Hooked = false;
            }
            if (s.Hooked)
            {
                double bvx = s.Vx, bvy = s.Vy;
                double dx = s.Hx - cx, dy = s.Hy - cy, d = Math.Sqrt(dx * dx + dy * dy);
                double k = d > p.HookPullSpeed ? p.HookPullSpeed / d : 1;
                s.Vx = dx * k; s.Vy = dy * k;
                s.ExtraAvail = p.ExtraJumps;
                s.FallStartRow = Row(s.T);
                s.PullTicks++;
                if (jump)
                {
                    if (s.RelJump)
                    {
                        bool full = p.GrappleJump145 ? Math.Sqrt(bvx * bvx + bvy * bvy) < 2 && !(s.Vy > 0 && bvy == 0) : s.Vy == 0;
                        if (full) { s.Vy = -p.JumpSpeed; s.Jump = p.GrappleJump145 ? p.JumpHeightTicks : p.JumpHeightTicks / 2; }
                        else s.Vy += 0.01;
                        s.RelJump = false;
                        s.Hooked = false;
                        s.ExtraAvail = p.ExtraJumps;
                    }
                }
                else s.RelJump = true;
            }
            bool floor;
            bool shaped = false;
            if (wet)
            {
                double k = honey ? 0.25 : 0.5;
                double hvx = s.Vx * k, hvy = s.Vy * k, ovx = hvx, ovy = hvy;
                if (!GrappleSim.Move(w, p, ref s.L, ref s.T, ref hvx, ref hvy, out floor, ref unknown, ref shaped, down, true, SlopeCollision)) { StepFail = "水里碰禁格"; return false; }
                if (hvx != ovx) s.Vx = 0;
                if (hvy != ovy) s.Vy = 0;
                s.FallStartRow = Row(s.T);   // 进水摔落起点重置
            }
            else if (!GrappleSim.Move(w, p, ref s.L, ref s.T, ref s.Vx, ref s.Vy, out floor, ref unknown, ref shaped, down, WaterCross, SlopeCollision)) { StepFail = "碰禁格"; return false; }
            var box = new TileRect(Col(s.L), Row(s.T), Col(s.L + p.WidthPx - 1e-6), Row(s.T + p.HeightPx - 1e-6));
            if ((w.FlagsIn(box) & NavCellFlags.Thorn) != 0) { StepFail = "荆棘"; return false; }
            if (danger != null && danger(s.L, s.T)) { StepFail = "碰怪"; return false; }
            if (s.Jump > 0 || s.Hooked) s.FallStartRow = Row(s.T);
            if (floor && !s.Hooked)
            {
                landed = true;
                if (!p.NoFallDmg && !p.FeatherFall && Row(s.T) - s.FallStartRow > NavUnits.MaxUnprotectedFallTiles) { StepFail = "摔伤"; return false; }
                s.FallStartRow = Row(s.T);
            }
            // 钩头 AI(人动完以后):超射程收回 → 看压着的格 → 往前飞
            if (s.HookFly)
            {
                double pcx = s.L + p.WidthPx / 2.0, pcy = s.T + p.HeightPx / 2.0;
                double range = p.HookRangePx - GrappleSim.RangeMargin;
                if ((s.Fx - pcx) * (s.Fx - pcx) + (s.Fy - pcy) * (s.Fy - pcy) > range * range) s.HookFly = false;
                else
                {
                    var t = Latch(w, s.Fx, s.Fy, ref unknown);
                    if (t is { } tile)
                    {
                        s.HookFly = false; s.Hooked = true; s.PullTicks = 0;
                        s.Hx = tile.X * NavUnits.TilePx + 8; s.Hy = GrappleSim.HookCenterY(w[tile.X, tile.Y], tile.Y);
                    }
                    else
                    {
                        s.Fx += s.Fvx; s.Fy += s.Fvy;
                        if (++s.FlyTicks > MaxHookFly) s.HookFly = false;
                    }
                }
            }
            return true;
        }

        static TilePos? Latch(in GridOverlay w, double hx, double hy, ref bool unknown)
        {
            const double box = 10;
            double l = hx - box / 2, tp = hy - box / 2;
            int x0 = Col(l), x1 = Col(l + box - 0.001), y0 = Row(tp), y1 = Row(tp + box - 0.001);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                {
                    var c = w[x, y];
                    if (c.Has(NavCellFlags.Unknown)) { unknown = true; return null; }
                    if (GrappleSim.Latchable(c)) return new TilePos(x, y);
                }
            return null;
        }

        // 不出钩的循环到头了没有:EndAt 帧到了;EndAt >= LandEnd = 飞到落地为止(落地后下一下就是地面起跳,11-22 主播:"打钩不是唯一选择,比如这里可以落地后往前跳")
        public const int LandEnd = 999;
        public static bool CycleOver(in SprintCycle c, in CycleRun r, in SprintState s) =>
            c.EndAt > 0 && (r.Off >= c.EndAt || c.EndAt >= LandEnd && r.Off > 3 && s.Grounded);

        // 每帧 Keys 之前调:落地就跳的循环记下落地那一帧(执行端和仿真共用)
        public static void Track(in SprintCycle c, ref CycleRun r, in SprintState s)
        {
            if (c.JumpDelay < 0 && r.LandOff == 0 && r.Off > 0 && s.Grounded) r.LandOff = r.Off;
        }

        // 这一帧按什么(执行端和仿真共用)。release = 这帧按跳松钩
        public static (int Steer, bool Jump, bool Fire, bool Release) Keys(in SprintCycle c, in CycleRun r, in SprintState s, NavProfile p, int clearance = 99)
        {
            // 破摔:按一帧二段跳就够(那帧 jump>0,摔落起点重置)
            if (c.BreakFall && !s.Grounded && !s.Hooked && s.ExtraAvail && s.RelJump && s.Vy > 1 && clearance <= 6 && Row(s.T) - s.FallStartRow >= 10)
                return (c.Dir, true, false, false);
            bool fire = !r.Fired && r.Off == c.FireAt;
            if (r.Latched && s.Hooked)
            {
                double rem = c.Dir * (s.Hx - (s.L + p.WidthPx / 2.0));
                bool rel = s.RelJump && (rem <= (c.ReleaseDist < 0 ? Math.Max(r.LatchRem / 2, 6) : Math.Max(c.ReleaseDist, 6)) || s.PullTicks >= c.MaxPull || r.ForceRelease);
                return (c.Dir, rel, false, rel);
            }
            bool jump = !r.Latched && (c.JumpDelay >= 0 && r.Off >= 1 + c.JumpDelay && r.Off <= c.Hold + c.JumpDelay || c.JumpDelay < 0 && r.LandOff > 0 && r.Off >= r.LandOff && r.Off < r.LandOff + c.Hold || c.Jump2At > 0 && r.Off >= c.Jump2At && r.Off < c.Jump2At + c.Hold2);
            return (!r.Latched && r.Off < c.BackTicks ? -c.Dir : c.Dir, jump, fire, false);
        }

        // 这一帧起冲(DashAt 从 1 数)。11-22 主播:"克苏鲁盾牌是可以和钩爪一起用加速前进的"
        public static int DashNow(in SprintCycle c, in CycleRun r) => c.DashAt > 0 && !r.Latched && r.Off == c.DashAt - 1 ? c.Dir : 0;

        // 跑一个循环。成功返回结束时状态(下一个循环的第 0 帧之前)和帧数
        static bool RunCycle(in GridOverlay w, NavProfile p, SprintState s, in SprintCycle c, ref bool unknown, Func<double, double, bool> danger,
            out SprintState end, out int ticks, List<(double, double, double, double)> track = null) => RunCycle(w, p, s, c, ref unknown, danger, out end, out ticks, out _, track);

        // ground = 这一下里站在地上的帧数(滞留模式按它扣分)
        static bool RunCycle(in GridOverlay w, NavProfile p, SprintState s, in SprintCycle c, ref bool unknown, Func<double, double, bool> danger,
            out SprintState end, out int ticks, out int ground, List<(double, double, double, double)> track = null)
        {
            var r = new CycleRun();
            end = s; ticks = 0; ground = 0;
            int slide = 0;
            bool groundStart = s.Grounded;   // 只有"站地上不跳直接出钩"这种允许短暂挂着贴地
            for (int t = 0; t < MaxCycleTicks; t++)
            {
                Track(c, ref r, s);
                var (steer, jump, fire, release) = Keys(c, r, s, p, c.BreakFall ? Clearance(w, p, s) : 99);
                double lastStillL = s.L, lastStillT = s.T;
                if (!Step(w, p, ref s, steer, jump, fire, c.AimX, c.AimY, ref unknown, danger, out _, DashNow(c, r))) { CycleFail = StepFail; return false; }
                track?.Add((s.L + p.WidthPx / 2.0, s.T + p.HeightPx / 2.0, s.Vx, s.Vy));
                if (fire) r.Fired = true;
                if (s.Hooked && !r.Latched) r.LatchRem = c.Dir * (s.Hx - (s.L + p.WidthPx / 2.0));
                if (s.Hooked) r.Latched = true;
                if (s.Grounded && (!groundStart || r.Latched)) ground++;   // 站着起步时,挂上之前站地上等钩头飞的帧不算落地
                if (CycleOver(c, r, s)) { end = s; return true; }
                r.Off++;
                ticks = t + 1;
                // 只许空中:挂着钩时不许贴地滑(原版挂钩时不迈台阶,真实地表的小坎、斜坡、地上的怪都会挡);钩头在飞时落地照常(走路物理)
                // 挂着钩贴地:短的(≤8 帧)可以,长距离贴地拖行不行(11-22 主播:"平地勾到能勾到的最远距离,过一会儿收钩或直接收钩,会有极大的加速度……一个要跳跃一个不需要")
                // 挂着贴地被拽时撞上小坎(离钩点还远、横速被挡到 1 以下):挂钩时原版不迈台阶,实际就是"卡一下",这个按法不要(11-22 主播:"平地抓钩最大的问题就是地面不平会很卡")
                if (s.Hooked && s.Vy == 0 && !s.Wet && Math.Abs(s.Vx) < 1 && c.Dir * (s.Hx - (s.L + p.WidthPx / 2.0)) > 16 && Supported(w, p, s)) { CycleFail = "挂着撞坎"; return false; }
                if (AirOnly && s.Hooked && s.Vy == 0 && !s.Wet && Supported(w, p, s) && ++slide > (groundStart && c.Hold == 0 && c.Jump2At == 0 ? MaxHookedSlide : 0)) { CycleFail = "挂着贴地"; return false; }
                if (s.Wet) ground++;   // 泡水的帧按站地上扣分(滞留模式),能不下水就不下
                if (release) { end = s; return true; }
                if (r.Fired && !r.Latched && !s.HookFly) { CycleFail = "没钩到"; return false; }   // 没钩到/超射程收回
                // 拉不动了(被挡住):松钩那下原版可能给一跳(速度 <2),不建模,这个按法不要
                // 1.4.5 规则(Port145 默认开):速度 <2 时按跳是一次完整的钩爪跳(水里 30 帧 6.01),湖底钩住岸边崖顶、贴上去按跳就能出水(11-22 主播问"湖里沉底出不来")
                if (r.Latched && s.Hooked && s.PullTicks > 1 && Math.Abs(s.L - lastStillL) + Math.Abs(s.T - lastStillT) < 1.0)
                {
                    if (p.GrappleJump145 && !r.ForceRelease) r.ForceRelease = true;
                    else { CycleFail = "拉不动"; return false; }
                }
            }
            CycleFail = "超时";
            return false;
        }
        [ThreadStatic] public static string StepFail, CycleFail;

        // 执行端用后台预算的按法前,拿当下的地图和怪位置再跑一遍这一下
        public static bool Verify(in GridOverlay w, NavProfile p, in SprintState s, in SprintCycle c, Func<double, double, bool> danger)
        {
            bool unk = false;
            return RunCycle(w, p, s, c, ref unk, danger, out _, out _);
        }

        // 能挂的落点:前方各列从上往下第一格能挂、上面一格不实心的(地表/台子顶/崖顶),瞄那格上沿
        static IEnumerable<(double X, double Y, TilePos Tile)> Aims(GridOverlay w, NavProfile p, double cx, double cy, int dir, bool near = false)
        {
            double range = p.HookRangePx - GrappleSim.RangeMargin - 4;
            int ccol = Col(cx), crow = Row(cy), feet = Row(cy + p.HeightPx / 2.0 - 0.001);
            foreach (int d in near ? NearAimCols : AimCols)
            {
                int col = ccol + dir * d;
                int r = SurfaceAt(w, col, crow);
                if (r < 0) continue;
                // 下坡坡面中段不钩(11-22 主播看直播:"偶尔会有钩爪尝试勾下坡路段,这是主要阻碍"):这列比靠人那列低、往前一列还更低,
                // 而且在脚下 2 行以下。钩上去人被斜着往坡面拽,贴着坡一级级下去;只钩坡底、对面的上坡、更远的平地,下坡用滑翔飞过去
                if (NoSlopeHooks && !_allowSlope && r > feet + 2)
                {
                    int back = SurfaceAt(w, col - dir, crow), fwd = SurfaceAt(w, col + dir, crow);
                    if (back >= 0 && fwd >= 0 && r > back && fwd > r) continue;
                }
                double ax = col * NavUnits.TilePx + 8, ay = r * NavUnits.TilePx + 3;
                if ((ax - cx) * (ax - cx) + (ay - cy) * (ay - cy) <= range * range) yield return (ax, ay, new TilePos(col, r));
            }
            if (!CeilAims) yield break;
            // 只在头顶 24 行内有顶(地下/洞里)时加,露天地表不加(省仿真:开工那次仿真在主线程跑)
            bool roof = false;
            for (int k = 2; k <= 24 && !roof; k++) roof = w[ccol, crow - k].Has(NavCellFlags.Solid);
            if (!roof) yield break;
            // 天花板和前面的墙(11-22 主播看鱼与克猩红斜隧道:"角色应当可以勾前面的墙")。只找地面顶的话,
            // 往下斜的隧道里前方地面全在脚下坡面上被过滤,一个钩点都没有,只能一级级跳下去
            foreach (int d in CeilAimCols)
            {
                int col = ccol + dir * d;
                for (int k = 2; k <= 24; k++)
                {
                    int r = crow - k;
                    var cell = w[col, r];
                    if (cell.Has(NavCellFlags.Unknown)) break;
                    if (!cell.Has(NavCellFlags.Solid)) continue;
                    if (w[col, r + 1].Has(NavCellFlags.Solid)) break;   // 下面一格也实心 = 这列人头顶被挡,不是悬着的天花板
                    double ax = col * NavUnits.TilePx + 8, ay = (r + 1) * NavUnits.TilePx - 3;
                    if ((ax - cx) * (ax - cx) + (ay - cy) * (ay - cy) <= range * range) yield return (ax, ay, new TilePos(col, r));
                    break;
                }
            }
            foreach (int dr in WallAimRows)
            {
                int r = crow + dr;
                for (int d = 2; d <= 28; d++)
                {
                    int col = ccol + dir * d;
                    var cell = w[col, r];
                    if (cell.Has(NavCellFlags.Unknown)) break;
                    if (!cell.Has(NavCellFlags.Solid)) continue;
                    if (w[col - dir, r].Has(NavCellFlags.Solid)) break;
                    double ax = (dir > 0 ? col * NavUnits.TilePx : (col + 1) * NavUnits.TilePx) + 3 * dir, ay = r * NavUnits.TilePx + 8;
                    if ((ax - cx) * (ax - cx) + (ay - cy) * (ay - cy) <= range * range) yield return (ax, ay, new TilePos(col, r));
                    break;
                }
            }
        }

        // 钩跑里用冲刺(克苏鲁之盾这类);HS_NODASH=1 关掉对比
        public static bool Dash = Environment.GetEnvironmentVariable("HS_NODASH") != "1";
        static readonly int[] DashEnds = { 16, 32 };
        // 出钩的那几下开头也冲(钩→跳松→冲),默认开;HS_DASHREL=0 关。离线 300 列:不冲 609/883/681/1012/841,两种都用 606/823/680/950/790(平地/起伏/带沟/大山/湖)
        public static bool DashRelease = Environment.GetEnvironmentVariable("HS_DASHREL") != "0";
        public static bool CeilAims = Environment.GetEnvironmentVariable("HS_NOCEIL") != "1";
        static readonly int[] WallAimRows = { -6, 0 };
        // 天花板钩点只取这几列(每列都取的话地下候选翻几倍,11-22 洞穴路线开工仿真 2~11 秒)
        static readonly int[] CeilAimCols = { 3, 6, 10, 15, 21, 28 };

        // 前面在上坡:2~8 列内的地面比脚高 2 行以上
        static bool UpAhead(in GridOverlay w, NavProfile p, in SprintState s, int dir)
        {
            int ccol = Col(s.L + p.WidthPx / 2.0), crow = Row(s.T + p.HeightPx / 2.0), feet = Row(s.T + p.HeightPx - 0.001);
            for (int d = 2; d <= 8; d++)
            {
                int r = SurfaceAt(w, ccol + dir * d, crow);
                if (r >= 0 && r < feet - 1) return true;
            }
            return false;
        }

        static bool SteepUp(in GridOverlay w, NavProfile p, in SprintState s, int dir)
        {
            int ccol = Col(s.L + p.WidthPx / 2.0), crow = Row(s.T + p.HeightPx / 2.0), feet = Row(s.T + p.HeightPx - 0.001);
            for (int d = 2; d <= 8; d++)
            {
                int r = SurfaceAt(w, ccol + dir * d, crow);
                if (r >= 0 && r < feet - 5) return true;
            }
            return false;
        }

        static bool DownAhead(in GridOverlay w, NavProfile p, in SprintState s, int dir)
        {
            int ccol = Col(s.L + p.WidthPx / 2.0), crow = Row(s.T + p.HeightPx / 2.0), feet = Row(s.T + p.HeightPx - 0.001);
            for (int d = 2; d <= 6; d++)
            {
                int r = SurfaceAt(w, ccol + dir * d, crow);
                if (r < 0 || r > feet + 4) return true;
            }
            return false;
        }

        // 不钩坡面时一种按法都挑不出(抓钩射程 300、云朵瓶托不住,谷底够不着):这一下才允许钩坡面,总比停在半山腰走下去强
        [ThreadStatic] static bool _allowSlope;
        // 现算时间上限(Stopwatch 时间戳,0 = 不限):执行端后台预算没命中、在主线程现算时用,超时就用已经算出的候选(11-22 地下一次现算 0.8 秒卡画面)
        [ThreadStatic] public static long Deadline;
        [ThreadStatic] static int _chainDepth;
        [ThreadStatic] static bool _allowBack;

        public static bool NoSlopeHooks = Environment.GetEnvironmentVariable("HS_SLOPE") != "1";

        // 这列从上往下第一格能挂、上面一格不实心的行(地表/台子顶/崖顶);在山体里面或者没有返回 -1
        static int SurfaceAt(in GridOverlay w, int col, int crow)
        {
            for (int r = crow - 20; r <= crow + 22; r++)
            {
                var c = w[col, r];
                if (c.Has(NavCellFlags.Unknown)) return -1;
                if (!GrappleSim.Latchable(c)) continue;
                return w[col, r - 1].Has(NavCellFlags.Solid) ? -1 : r;
            }
            return -1;
        }

        static bool TooDeep(NavProfile p, in SprintState s, Func<int, int, bool> rowLimit) =>
            rowLimit != null && !rowLimit(Col(s.L + p.WidthPx / 2.0), Row(s.T + p.HeightPx - 0.001));

        public sealed class Choice
        {
            public SprintCycle Cycle;
            public SprintState End;
            public int Ticks;
            public double Score;
            public double Gain;
            public bool SlopeFallback;   // 是兜底放开坡面才挑出来的
            public bool BackJump;        // 是"先往反方向跳"挑出来的
        }

        // 斜块按三角形碰撞(GrappleSim.Move slopes),11-22;环境变量 HS_NOSLOPE=1 关掉对比
        public static bool SlopeCollision = Environment.GetEnvironmentVariable("HS_NOSLOPE") != "1";

        // 两步前瞻:分最高的 LookTop 个按法各再挑一次下一步,按两步合起来的平均速度选。
        // 只看一步的贪心会在山顶边沿前随便松钩,横速 6.9 起跳、空中每帧掉 0.1 到 3,飞不出去只能顺着坡往下钩(11-22 大山离线探针)
        public static bool Lookahead = true;
        const int LookTop = 4;

        // 从循环起点状态挑一个按法。null = 没有能用的(该收尾了)。sims 记仿真了多少种
        public static Choice Choose(in GridOverlay w, NavProfile p, in SprintState s0, int dir, double targetX, ref bool unknown,
            Func<double, double, bool> danger, out int sims, Func<int, int, bool> rowLimit = null) => Choose(w, p, s0, dir, targetX, ref unknown, danger, out sims, Lookahead, rowLimit);

        public static Choice Choose(in GridOverlay w, NavProfile p, in SprintState s0, int dir, double targetX, ref bool unknown,
            Func<double, double, bool> danger, out int sims, bool look, Func<int, int, bool> rowLimit = null)
        {
            var picked = ChooseInner(w, p, s0, dir, targetX, ref unknown, danger, out sims, look, rowLimit);
            if (picked != null || _allowSlope || _allowBack) return picked;
            if (NoSlopeHooks)
            {
                _allowSlope = true;
                try { picked = ChooseInner(w, p, s0, dir, targetX, ref unknown, danger, out int more, look, rowLimit); sims += more; }
                finally { _allowSlope = false; }
                if (picked != null) { picked.SlopeFallback = true; return picked; }
            }
            // 还挑不出、人站在地上:试"先往反方向跳、再朝前上方出钩"
            if (!s0.Grounded) return null;
            _allowBack = true;
            try { picked = ChooseInner(w, p, s0, dir, targetX, ref unknown, danger, out int more2, look, rowLimit); sims += more2; }
            finally { _allowBack = false; }
            if (picked != null) picked.BackJump = true;
            return picked;
        }

        // rowLimit(列, 脚行) = 这个位置深度合不合格(NavRunner 给:不低于深度线,或者落下去往前是开阔的路)
        // rowLimit(列) = 脚最多到哪一行(走廊航线往下 8 行),这一下结束时更低的不要(11-22 长测:钩跑一路往下掉进洞,寻路往上挖 40 行台阶)
        static Choice ChooseInner(in GridOverlay w, NavProfile p, in SprintState s0, int dir, double targetX, ref bool unknown,
            Func<double, double, bool> danger, out int sims, bool look, Func<int, int, bool> rowLimit = null)
        {
            sims = 0;
            var cands = new List<Choice>();
            var fails = new Dictionary<string, int>();
            var okBy = new int[FireOffsets.Length + 1]; var bestBy = new double[FireOffsets.Length + 1];
            double cx0 = s0.L + p.WidthPx / 2.0;
            // 前面在下坡(2~6 列内的地面比脚低 4 行以上):才提供滑翔、晚起跳这两种(平地上它们单看一步分数不差,但用掉二段跳、人变低,下一下被动,离线全面变慢)
            bool downhill = DownAhead(w, p, s0, dir);
            var holds = new List<(int Hold, int Delay)>();
            if (s0.Grounded) { holds.Add((p.JumpHeightTicks, 0)); holds.Add((0, 0)); }
            else
            {
                holds.Add((0, 0));
                if (s0.ExtraAvail)
                {
                    holds.Add((Math.Min(8, p.ExtraJumpTicks), 0));
                    if (p.ExtraJumpTicks > 8) holds.Add((Math.Min(p.ExtraJumpTicks, 20), 0));
                    // 沙暴瓶这类长二段跳按满(45 帧):滞留模式靠它在空中托住
                    if (p.ExtraJumpTicks > 20) holds.Add((p.ExtraJumpTicks, 0));
                    // 下坡上往下掉着:晚 8 帧再二段跳(先顺着下拽的方向下去)
                    if (downhill && s0.Vy > 1) holds.Add((Math.Min(p.ExtraJumpTicks, 20), 8));
                }
                // 往下掉着:落地那一帧再起跳(横速完整带进普通跳,二段跳留着)
                if (s0.Vy > 1) holds.Add((p.JumpHeightTicks, -1));
            }
            // 地上起步:普通跳接着二段跳,两段都用完、到顶点附近再朝前方高处出钩(11-22 主播截图:"跳跃+云朵瓶跳到绿框位置,然后打钩")
            bool apexVariant = s0.Grounded && p.ExtraJumps && p.ExtraJumpTicks > 0 && s0.ExtraAvail;
            var fireHolds = new List<(int Hold, int Delay, int J2, int Back, int Dash)>();
            if (_allowBack)
            {
                fireHolds.Add((p.JumpHeightTicks, 0, 0, 8, 0));
                fireHolds.Add((p.JumpHeightTicks, 0, 0, 14, 0));
            }
            else
            {
                foreach (var (h, dl) in holds) fireHolds.Add((h, dl, 0, 0, 0));
                if (apexVariant) fireHolds.Add((p.JumpHeightTicks, 0, p.JumpHeightTicks + 2, 0, 0));
                // 站在陡坡脚下(前面 2~8 列地面比脚高 5 行以上):反跳也和普通按法一起比分,不只在挑不出时才试
                // (11-22 主播:雪山右侧陡坡"钩爪使用过少,角色没有尝试反跳+勾的行为,而是选择了走路")
                if (s0.Grounded && SteepUp(w, p, s0, dir)) fireHolds.Add((p.JumpHeightTicks, 0, 0, 8, 0));
                // "钩→按跳松钩→冲刺"(11-22 主播):这一下开头(上一下刚松钩)先冲,再出钩
                if (DashRelease && p.HasDash && s0.DashDelay == 0) fireHolds.Add((s0.Grounded ? p.JumpHeightTicks : 0, 0, 0, 0, 1));
                // 克苏鲁之盾这类冲刺(11-22 主播:"克苏鲁盾牌是可以和钩爪一起用加速前进的"):能冲、站在地上、往前横速还不到 4(起步)时,第 1 帧冲出去(0 → 14.5)。空中松钩后再冲不划算:冲刺状态会拖到下一次松钩以后,每帧 ×0.94 把 11 压回跑速(离线平地 609→774 帧),
                // 趁速度还在 12 以上出钩。地上:冲着跳 / 冲了不跳直钩;空中:冲了再钩。挂上以后原版不跑冲刺逻辑,松钩后冲刺接着减速,仿真照算
            }
            foreach (var (hold, delay, preJ2, back, dashAt) in fireHolds)
            {
                // 出手前那几帧共用:按 hold 跳着,到每个出手帧把状态拿出来枚举瞄准点
                var s = s0;
                var pre = new CycleRun();
                var probe = new SprintCycle(dir, hold, int.MaxValue, 0, 0, default, 0, 0, preJ2, preJ2 > 0 ? p.ExtraJumpTicks : 0, JumpDelay: delay, BackTicks: back, DashAt: dashAt);
                for (int off = 0; off <= LateFireMax; off++)
                {
                    bool late = off > FireOffsets[^1];
                    if (late && s.Grounded) break;
                    if (!late && Array.IndexOf(FireOffsets, off) >= 0 || late && off % 3 == 2 && (s.Vy > 1 || preJ2 > 0 && s.Vy > -2))
                    {
                        double cx = s.L + p.WidthPx / 2.0, cy = s.T + p.HeightPx / 2.0;
                        // 出手后还能再跳一次:地上起步(普通跳之后二段跳还在)、空中没先用二段跳
                        bool second = p.ExtraJumps && p.ExtraJumpTicks > 0 && preJ2 == 0 && delay >= 0 && (s0.Grounded && hold > 0 || !s0.Grounded && hold == 0 && s0.ExtraAvail);   // 站地不跳直钩不配二段跳(省一半仿真)
                        var aims = new List<(double X, double Y, TilePos Tile)>(Aims(w, p, cx, cy, dir, WaterCross && InWater(w, p, s)));
                        if (late && aims.Count > 4) aims.RemoveRange(0, aims.Count - 4);
                        foreach (var (ax, ay, tile) in aims)
                            foreach (var (rel, maxPull) in late ? (Float ? FloatLateReleases : LateReleases) : (Float ? FloatReleases : Releases))
                            foreach (int j2d in second && !NoSecondJump ? (late ? LateJump2 : Jump2Delays) : NoJump2)
                            {
                                int j2 = preJ2 > 0 ? preJ2 : j2d < 0 ? 0 : Math.Max(off + j2d, hold + Math.Max(0, delay) + 2);
                                var c = new SprintCycle(dir, hold, off, ax, ay, tile, rel, maxPull, j2, j2 > 0 ? p.ExtraJumpTicks : 0, 0, delay, BackTicks: back, DashAt: dashAt);
                                if (Deadline != 0 && (sims & 15) == 0 && System.Diagnostics.Stopwatch.GetTimestamp() > Deadline) goto overBudget;
                                sims++;
                                bool unk = false;
                                if (!RunCycle(w, p, s0, c, ref unk, danger, out var end, out int ticks, out int ground)) { unknown |= unk; if (Debug != null) { fails.TryGetValue(CycleFail ?? "?", out int fc); fails[CycleFail ?? "?"] = fc + 1; } continue; }
                                double cxe = end.L + p.WidthPx / 2.0;
                                double gain = dir * (cxe - cx0);
                                // 在水里贴着岸壁时,往上钩崖顶、钩爪跳出水这一下横向不前进:升了一格以上或已经出水也算有进展(11-22 湖底出不来)
                                if (gain <= 0 && !(s0.Wet && gain > -NavUnits.TilePx && (!end.Wet || end.T < s0.T - NavUnits.TilePx / 2 || end.Vy < -1))) continue;
                                if (gain <= 0) gain = 1;
                                if (dir * (cxe - targetX) > 0) continue;   // 冲过目标的不要
                                double ve = Math.Max(0, dir * end.Vx);
                                double score = (gain + 10 * ve) / (ticks + 10);
                                if (Float) score -= FloatPenalty(w, p, end, ground, ticks, dir);
                                if (TooDeep(p, end, rowLimit)) continue;
                                cands.Add(new Choice { Cycle = c, End = end, Ticks = ticks, Gain = gain, Score = score });
                                if (Debug != null) { int fi = late ? FireOffsets.Length : Array.IndexOf(FireOffsets, off); okBy[fi]++; bestBy[fi] = Math.Max(bestBy[fi], cands[^1].Score); }
                            }
                    }
                    Track(probe, ref pre, s);
                    var (st, jp, _, _) = Keys(probe, pre, s, p);
                    bool unk2 = false;
                    if (!Step(w, p, ref s, st, jp, false, 0, 0, ref unk2, danger, out _, DashNow(probe, pre))) break;
                    pre.Off++;
                }
            }
            overBudget:
            // 只跳不钩的循环:跳 hold 帧(地上起步可再接二段跳)后飞到第 end 帧或落地。前面是上坡、下坡,或者一种钩法都挑不出时才提供
            // (平地上单看一步分数不差,但用掉二段跳、人变低,下一下被动,离线全面变慢)
            bool hookless = cands.Count == 0;
            if (Environment.GetEnvironmentVariable("HS_NOGLIDE") != "1" && (downhill || hookless || UpAhead(w, p, s0, dir)))
            {
                var jumps = new List<(int Hold, int Delay, int J2, int H2)>();
                foreach (var (hold, delay) in holds)
                    if (hold > 0 || !s0.Grounded) jumps.Add((hold, delay, 0, 0));
                if (s0.Grounded && p.ExtraJumps && p.ExtraJumpTicks > 0) jumps.Add((p.JumpHeightTicks, 0, p.JumpHeightTicks + 2, p.ExtraJumpTicks));
                foreach (var (hold, delay, j2, h2) in jumps)
                    foreach (int endAt in GlideEnds)
                    {
                        if (endAt <= hold + Math.Max(0, delay) + h2) continue;
                        var c = new SprintCycle(dir, hold, -1, 0, 0, default, 0, 0, j2, h2, endAt, delay, true);
                        sims++;
                        bool unk = false;
                        if (!RunCycle(w, p, s0, c, ref unk, danger, out var end, out int ticks, out int ground)) { unknown |= unk; continue; }
                        double gain = dir * (end.L + p.WidthPx / 2.0 - cx0);
                        if (gain <= 0 || dir * (end.L + p.WidthPx / 2.0 - targetX) > 0) continue;
                        double score = (gain + 10 * Math.Max(0, dir * end.Vx)) / (ticks + 10);
                        if (Float) score -= FloatPenalty(w, p, end, ground, ticks, dir);
                        if (TooDeep(p, end, rowLimit)) continue;
                        cands.Add(new Choice { Cycle = c, End = end, Ticks = ticks, Gain = gain, Score = score });
                    }
            }
            // 冲刺循环(克苏鲁之盾这类,11-22 主播:"克苏鲁盾牌是可以和钩爪一起用加速前进的"):第 1 帧冲出去(→14.5)、不出钩,
            // 顺着冲刺飞 16 / 32 帧(冲刺约 31 帧自然结束,平均 9.7px/帧,比平地钩跑 7.9 快),下一下再钩。
            // 不在出钩的那几下里冲:原版挂着钩时冲刺逻辑不跑,冲刺状态拖到松钩以后,每帧 ×0.94 把钩出来的 11 压回跑速(离线平地 609→774 帧)
            if (Dash && p.HasDash && s0.DashDelay == 0 && dir * s0.Vx < 9)
                foreach (int hold in s0.Grounded ? new[] { p.JumpHeightTicks, 0 } : new[] { 0 })
                    foreach (int endAt in DashEnds)
                    {
                        var c = new SprintCycle(dir, hold, -1, 0, 0, default, 0, 0, 0, 0, endAt, 0, true, DashAt: 1);
                        sims++;
                        bool unk = false;
                        if (!RunCycle(w, p, s0, c, ref unk, danger, out var end, out int ticks, out int ground)) { unknown |= unk; continue; }
                        double gain = dir * (end.L + p.WidthPx / 2.0 - cx0);
                        if (gain <= 0 || dir * (end.L + p.WidthPx / 2.0 - targetX) > 0) continue;
                        double score = (gain + 10 * Math.Max(0, dir * end.Vx)) / (ticks + 10);
                        if (Float) score -= FloatPenalty(w, p, end, ground, ticks, dir);
                        if (TooDeep(p, end, rowLimit)) continue;
                        cands.Add(new Choice { Cycle = c, End = end, Ticks = ticks, Gain = gain, Score = score });
                    }
            if (Debug != null) { var sb = new System.Text.StringBuilder($"  探 人({(int)(cx0 / 16)},{Row(s0.T + p.HeightPx - 0.001)}) v=({s0.Vx:0.0},{s0.Vy:0.0}) 仿真{sims} 成{cands.Count}:"); for (int i = 0; i < FireOffsets.Length; i++) if (okBy[i] > 0) sb.Append($" :{okBy[i]}/{bestBy[i]:0.00}"); sb.Append(" 失败:" + string.Join(" ", System.Linq.Enumerable.Select(fails, kv => kv.Key + kv.Value))); Debug(sb.ToString()); }
            cands.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (Debug != null) { int k = 0; foreach (var cc in cands) { if (k++ >= 6) break; Debug($"    候选 跳{cc.Cycle.Hold} 出手{cc.Cycle.FireAt} 瞄({cc.Cycle.AimTile.X},{cc.Cycle.AimTile.Y}) 松{cc.Cycle.ReleaseDist}/{cc.Cycle.MaxPull} 分{cc.Score:0.00} 前进{cc.Gain:0} {cc.Ticks}帧 末速{cc.End.Vx:0.0}"); } var g0 = cands.Find(cc => cc.Cycle.Hold == 0 && cc.Cycle.EndAt == 0); Debug(g0 == null ? "    不跳直钩:没有成的" : $"    不跳直钩最好 出手{g0.Cycle.FireAt} 瞄({g0.Cycle.AimTile.X},{g0.Cycle.AimTile.Y}) 松{g0.Cycle.ReleaseDist}/{g0.Cycle.MaxPull} 分{g0.Score:0.00} 前进{g0.Gain:0} {g0.Ticks}帧 末速{g0.End.Vx:0.0}"); }
            // 分最高的里面挑一个"随后能安全收尾"的(落点站得住、不摔伤、不进岩浆)
            int checks = 0;
            var viable = new List<Choice>();
            int chainChecks = 0;
            foreach (var c in cands)
            {
                if (++checks > 12 || viable.Count >= (look ? LookTop : 1)) break;
                bool unk = false;
                if (BestFinish(w, p, c.End, dir, targetX, ref unk, danger, out _, out _, out _, rowLimit) != null) viable.Add(c);
                // 没有二段跳:一下结束人常在沟/坑上方,不出钩直接落会摔,但下一钩接上就行。落不下来时看看还能不能接一个能安全收尾的下一钩(只看一层、前 4 名)
                else if (!(p.ExtraJumps && p.ExtraJumpTicks > 0) && _chainDepth == 0 && chainChecks++ < 4)
                {
                    _chainDepth++;
                    try { if (ChooseInner(w, p, c.End, dir, targetX, ref unk, danger, out _, false, rowLimit) != null) viable.Add(c); }
                    finally { _chainDepth--; }
                }
            }
            if (viable.Count <= 1) return viable.Count == 1 ? viable[0] : null;
            Choice best = null;
            double bestTotal = double.MinValue;
            foreach (var c in viable)
            {
                bool unk = false;
                var next = Choose(w, p, c.End, dir, targetX, ref unk, danger, out int n, false, rowLimit);
                sims += n;
                double total = next == null ? c.Score * 0.8
                    : Float ? (c.Score * c.Ticks + next.Score * next.Ticks) / (c.Ticks + next.Ticks)
                    : (c.Gain + next.Gain + 10 * Math.Max(0, dir * next.End.Vx)) / (c.Ticks + next.Ticks + 10);
                if (total > bestTotal) { bestTotal = total; best = c; }
            }
            return best;
        }

        // 收尾仿真:空中按 f.Steer(刹车的到横速 0.3 以下就松),要的话第 1 帧起按住二段跳;落地后反向刹到跑速以下。
        // 返回落点(左列、脚行)、帧数;落不到能站的地方 null
        public static (int Col, int Row, int Ticks)? RunFinish(in GridOverlay w, NavProfile p, SprintState s, in SprintFinish f, ref bool unknown,
            Func<double, double, bool> danger, List<(double, double, double, double)> track = null) => RunFinish(w, p, s, f, ref unknown, danger, out _, track);

        // landed = 落地停稳那一刻的状态(整段仿真落地后接着从地上起跳用)
        public static (int Col, int Row, int Ticks)? RunFinish(in GridOverlay w, NavProfile p, SprintState s, in SprintFinish f, ref bool unknown,
            Func<double, double, bool> danger, out SprintState landed, List<(double, double, double, double)> track = null)
        {
            landed = s;
            int still = 0;
            for (int t = 0; t < FinishTicks; t++)
            {
                var (steer, jump) = FinishKeys(f, t, s, p, f.BreakFall ? Clearance(w, p, s) : 99);
                if (!Step(w, p, ref s, steer, jump, false, 0, 0, ref unknown, danger, out _, 0, FinishDown(f, s, p))) return null;
                track?.Add((s.L + p.WidthPx / 2.0, s.T + p.HeightPx / 2.0, s.Vx, s.Vy));
                if (s.Grounded && Math.Abs(s.Vx) <= p.MaxRunSpeed + 0.01)
                {
                    if (++still < 2) continue;
                    int row = Row(s.T + p.HeightPx - 0.001);
                    double slack = p.BodyCols * NavUnits.TilePx - p.WidthPx;
                    int col = (int)Math.Round((s.L - slack / 2) / NavUnits.TilePx, MidpointRounding.AwayFromZero);
                    foreach (int cc in new[] { col, col - 1, col + 1 })
                        if (w.Standable(cc, row, p.BodyCols, p.BodyRows)) { landed = s; return (cc, row, t + 1); }
                    return null;
                }
                else still = 0;
            }
            return null;
        }

        // 收尾按住下:脚还在目标行上面 2 行以上就一直按(原版按住下:站在平台上会掉下去、往下落时穿过平台),到了松开落在那一层。
        // 11-22 主播:"当前寻路对战斗平台区域的适配性很差"——终点在底层,钩跑落点总在上层平台上,终点段要求差 3 行以内,每次都被拒
        public static bool FinishDown(in SprintFinish f, in SprintState s, NavProfile p) => f.DropTo > 0 && !s.Hooked && Row(s.T + p.HeightPx - 0.001) < f.DropTo - 1;

        public static (int Steer, bool Jump) FinishKeys(in SprintFinish f, int t, in SprintState s, NavProfile p, int clearance = 99)
        {
            bool jump = f.Extra && t >= 1 && t <= p.ExtraJumpTicks && !s.Grounded
                || f.BreakFall && !s.Grounded && s.ExtraAvail && s.RelJump && s.Vy > 1 && clearance <= 6 && Row(s.T) - s.FallStartRow >= 10;
            // 落地后:往前收尾的接着按方向顺着滑(地面摩擦自己降到跑速,不刹车,11-22 主播:"我希望人物能一直往右走");刹车收尾的反向刹
            if (s.Grounded)
                return (f.Steer == f.Dir ? f.Dir : f.Dir * s.Vx > p.MaxRunSpeed ? -f.Dir : 0, false);
            int steer = f.Steer;
            if (steer == -f.Dir && f.Dir * s.Vx <= 0.3) steer = 0;
            return (steer, jump);
        }

        // 几种收尾里落点离目标最近、不冲过目标 2 格以上的
        public static SprintFinish? BestFinish(in GridOverlay w, NavProfile p, in SprintState s, int dir, double targetX, ref bool unknown,
            Func<double, double, bool> danger, out int col, out int row, out int ticks, Func<int, int, bool> rowLimit = null, int targetRow = -1)
        {
            col = row = ticks = 0;
            SprintFinish? best = null;
            double bestErr = double.MaxValue;
            // 目标在脚下 3 行以上:多试一组"按住下穿平台、掉到目标那一行"的收尾(战斗平台这种多层平台,11-22)
            int feetNow = Row(s.T + p.HeightPx - 0.001);
            var drops = targetRow > 0 && targetRow - feetNow >= 3 ? new[] { 0, targetRow } : new[] { 0 };
            foreach (int drop in drops)
            foreach (int steer in new[] { -dir, 0, dir })
                foreach (int ex in s.ExtraAvail && !s.Grounded ? new[] { 0, 1, 2 } : new[] { 0 })
                {
                    // ex 2 = 破摔:往前飞、快落地时按云朵瓶接住(之前往前飞常掉 20 行以上被否,只剩刹车,收尾就减速)
                    var f = new SprintFinish(dir, steer, ex == 1, ex == 2, drop);
                    var land = RunFinish(w, p, s, f, ref unknown, danger);
                    if (land is not { } l) continue;
                    double lx = l.Col * NavUnits.TilePx + p.BodyCols * NavUnits.TilePx / 2.0;
                    double over = dir * (lx - targetX);
                    if (over > 2 * NavUnits.TilePx) continue;
                    if (rowLimit != null && !rowLimit(l.Col, l.Row)) continue;   // 收尾落点也要满足深度线(11-22 长测 4638 列:每一下都按线挑了,最后收尾掉进 381 行的低洼,整段被拒)
                    double err = Math.Abs(lx - targetX) + l.Ticks * 0.5 + (targetRow > 0 ? Math.Abs(l.Row - targetRow) * 8 : 0);
                    if (err < bestErr) { bestErr = err; best = f; col = l.Col; row = l.Row; ticks = l.Ticks; }
                }
            return best;
        }

        public static SprintState StartState(double left, double top, double vx, NavProfile p) => new()
        {
            L = left, T = top, Vx = vx, Vy = 0, RelJump = true, ExtraAvail = p.ExtraJumps, FallStartRow = Row(top)
        };

        // 整段仿真(规划时判能不能、多快):站着起步,一个个循环挑下去,离目标近了(或挑不出)就收尾落地
        public static HookSprintPlan Plan(in GridOverlay w, NavProfile p, double left, double top, double vx, int dir, double targetX,
            ref bool sawUnknown, out string why, bool keepTrack = false, Func<int, int, bool> rowLimit = null, int targetRow = -1)
        {
            why = "";
            if (!Usable(p)) { why = "没有钩爪/二段跳"; return null; }
            var s = StartState(left, top, vx, p);
            if (!w.Standable(Col(left), Row(top + p.HeightPx - 0.001), p.BodyCols, p.BodyRows) && !Supported(w, p, s)) { why = "起点没站稳"; return null; }
            int ticks = 0, cycles = 0, sims = 0, restarts = 0;
            double restartFrom = left;
            double maxV = 0, minTop = top;
            var track = keepTrack ? new List<(double, double, double, double)>() : null;
            var hist = new List<(SprintState S, int Ticks, int PlanCount)>();
            var plan = new List<SprintCycle>();
            while (cycles < MaxCycles && ticks < MaxTicks)
            {
                bool unk = false;
                // 整段规划用不带前瞻的(快 5 倍,预计帧数略保守);执行端每一下用带前瞻的
                var ch = Choose(w, p, s, dir, targetX, ref unk, null, out int n, false, rowLimit);
                sims += n;
                if (ch == null)
                {
                    sawUnknown |= unk;
                    // 挑不出就落地;离目标还远、这一轮往前走了 2 格以上:从地上接着起跳(没有二段跳时空中常挑不出下一钩,11-22)
                    if (cycles == 0 || restarts >= 15 || dir * (targetX - (s.L + p.WidthPx / 2.0)) < 6 * NavUnits.TilePx) break;
                    bool ur = false;
                    var rf = BestFinish(w, p, s, dir, targetX, ref ur, null, out _, out _, out int rt, rowLimit, targetRow);
                    if (rf is not { } rff) break;
                    if (RunFinish(w, p, s, rff, ref ur, null, out var landedS, track) is null) break;
                    if (dir * (landedS.L - restartFrom) < 2 * NavUnits.TilePx) break;
                    s = landedS; restartFrom = s.L; ticks += rt; restarts++;
                    continue;
                }
                if (track != null) RunCycle(w, p, s, ch.Cycle, ref unk, null, out _, out _, track);
                hist.Add((s, ticks, plan.Count));
                plan.Add(ch.Cycle);
                s = ch.End;
                ticks += ch.Ticks;
                cycles++;
                maxV = Math.Max(maxV, Math.Abs(s.Vx));
                minTop = Math.Min(minTop, s.T);
            }
            if (cycles == 0) { why = $"第一下就挑不出能用的钩法(仿真{sims}种{(sawUnknown ? ",碰到未知格" : "")})"; return null; }
            bool u2 = false;
            var fin = BestFinish(w, p, s, dir, targetX, ref u2, null, out int col, out int row, out int ft, rowLimit, targetRow);
            // 最后一下之后落不到合格的地方:往回退一下、两下,从更早的位置收尾(保住前面那段钩跑,不整段作废)
            for (int back = 0; fin == null && back < 8 && hist.Count > 0; back++)
            {
                var h = hist[^1];
                hist.RemoveAt(hist.Count - 1);
                s = h.S; ticks = h.Ticks; plan.RemoveRange(h.PlanCount, plan.Count - h.PlanCount); cycles = Math.Max(1, plan.Count);
                fin = BestFinish(w, p, s, dir, targetX, ref u2, null, out col, out row, out ft, rowLimit, targetRow);
            }
            if (fin is not { } f) { why = "收尾落不下来"; return null; }
            if (track != null) RunFinish(w, p, s, f, ref u2, null, track);
            ticks += ft;
            double dist = Math.Abs(col * NavUnits.TilePx + p.BodyCols * 8 - (left + p.WidthPx / 2.0));
            if (track != null) foreach (var q in track) { maxV = Math.Max(maxV, Math.Abs(q.Item3)); minTop = Math.Min(minTop, q.Item2 - p.HeightPx / 2.0); }
            return new HookSprintPlan
            {
                Dir = dir, TargetX = targetX, TargetRow = targetRow, Ticks = ticks, Cycles = cycles, LandCol = col, LandRow = row,
                ApexRow = Row(minTop + p.HeightPx - 0.001), MaxSpeed = maxV, AvgSpeed = ticks > 0 ? dist / ticks : 0,
                Track = track, Plan = plan
            };
        }

        static bool Supported(in GridOverlay w, NavProfile p, in SprintState s)
        {
            int row = Row(s.T + p.HeightPx + 0.001);
            for (int c = Col(s.L); c <= Col(s.L + p.WidthPx - 1e-6); c++)
                if (w[c, row].Has(NavCellFlags.Solid | NavCellFlags.PlatTop)) return true;
            return false;
        }

        // 走路对照:同一段平地按跑速走要多少帧(加速段按原版从 0 加到上限)
        public static int WalkTicks(NavProfile p, double distPx)
        {
            double top = Math.Max(p.MaxRunSpeed, p.SprintSpeed), v = 0, x = 0;
            int t = 0;
            while (x < distPx && t < 100000)
            {
                v = v < p.MaxRunSpeed ? Math.Min(v + p.RunAcceleration, p.MaxRunSpeed) : Math.Min(v + p.RunAcceleration * 0.2, top);
                x += v; t++;
            }
            return t;
        }
    }
}
