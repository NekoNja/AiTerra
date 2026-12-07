using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 跳跃原语表。把 hold×steer×起跳速度 在空地上离线仿真一遍,记下每条轨迹经过的格子,
    // 搜索时只查格子,不再逐边跑物理。旧规划器的 Expand 一格要 0.82ms,展开上万格撑不住。
    // 轨迹是空地上算的,实际能不能走由 JumpPrim.Fits 对照地形判断。

    public readonly record struct TileOffset(short X, short Y);

    // Unknown 表示轨迹走到未知格之前都没被挡住,这条跳跃行不行不知道,不能算走不通
    public enum JumpFit : byte { Fits, Blocked, Unknown }

    // 从站立姿态 (x,y) 起跳、落地、刹车、对齐到 (x+Dx, y+Dy) 的一条完整动作
    public sealed class JumpPrim
    {
        public int Dx { get; init; }
        public int Dy { get; init; }
        public int LandDx { get; init; }      // 落地瞬间最近的对齐列,LandDx..Dx 是刹车滑过的列
        public int StartDropPx { get; init; } // 起跳时脚比起跳行下沿低多少,见 JumpTable.DropAt
        public float LandLeft { get; init; }  // 落地瞬间碰撞箱左缘,相对起跳列的左边线
        public int LandMinCol { get; init; }  // 落地瞬间踩得实的列,见 JumpTable.FirmPx
        public int LandMaxCol { get; init; }
        // 落地瞬间横速(像素/帧),和左右各偏 LandMarginPx 时踩得实的列(飞行原语的落点余量,见 Check)
        public float LandVx { get; init; }
        public int LandMinColL { get; init; }
        public int LandMaxColL { get; init; }
        public int LandMinColR { get; init; }
        public int LandMaxColR { get; init; }
        public int BodyCols { get; init; }
        public int BodyRows { get; init; }
        // 【刹车滑到最远那一刻踩得实的列】(12-01 无刷怪实测 (3113,615) 跳上 (3111,611):落点是一格宽孤柱 (3112,612),
        // 落地横速 -2.37,刹车滑过对齐位 12px,身子整个离开柱子掉下去卡住,Jump stuck 重规划)。以前只按整列查 LandDx..Dx 有没有地,
        // 滑到半列的位置看不出来。SlideMinCol > SlideMaxCol(默认 0/-1)= 没记,不查
        public int SlideMinCol { get; init; }
        public int SlideMaxCol { get; init; } = -1;
        public bool HasSlide => SlideMinCol <= SlideMaxCol;
        // 【落在冰上】(12-01 主播"冰太滑")。落地瞬间人中心正下方那格(LandCenterCol,相对起跳列)是冰(NavCellFlags.Slippery)时,
        // 原版刹车每帧只减 runSlowdown×0.1 + runAcceleration×0.7(反向按键,Player.HorizontalMovement),是干地的 1/3.6,
        // 横速 3 能滑 3~4 格。IceDx = 按冰刹车滑停时最近的对齐列,IceMinCol..IceMaxCol = 滑停那一刻(往滑的方向再多 SlideMarginPx)踩得实的列。
        // Check:落在冰上时 LandDx..IceDx 每列都要有地、滑停处踩得实,滑出台子的这条不用;停下以后执行层(Steering 冰上反向刹车)再走回 Dx
        public int LandCenterCol { get; init; }
        public int IceDx { get; init; }
        public int IceMinCol { get; init; }
        public int IceMaxCol { get; init; } = -1;
        public bool HasIce => IceMinCol <= IceMaxCol;
        // 落在冰上比干地多花的帧:冰上滑停 + 冰上(加速 ×0.7)走回对齐位,减去干地的刹车+对齐。EdgeGen.AddJump 落点是冰时加到边的耗时上
        public int IceExtraTicks { get; init; }

        public int HoldTicks { get; init; }
        // 复飞(11-09):第 ReflapAt 帧之后再按住跳 ReflapHold 帧(0 = 不复飞)。原版空中再按跳只要还有飞行时间就续飞,
        // 不要求先松开过(Player.Update 飞行条件 wingsLogic>0 && controlJump && wingTime>0 && jump==0 && vy≠0,IL 核对)
        public int ReflapAt { get; init; }
        public int ReflapHold { get; init; }
        // 复飞那段按节奏点按:按 FlapOn 帧、松 FlapOff 帧轮流(FlapOff 0 = 一直按着)。低顶洞里贴着洞顶飞远靠这个
        public int FlapOn { get; init; }
        public int FlapOff { get; init; }
        // 点按到这一帧为止,之后一直按着(贴低处飞过去、最后猛升上台子)。0 = 整段点按
        public int FlapUntil { get; init; }
        // 飞行表的原语:空中横速按原版加到翅膀/靴子上限(JumpTable.StepAir),执行层按方向不压速
        public bool FastAir { get; init; }
        public int Steer { get; init; }       // -1 左,1 右,0 不按方向
        public int SteerDelay { get; init; }  // 起跳后等多少 tick 才按方向,贴墙起跳要先升过墙头
        public int SteerTicks { get; init; }  // 按住方向多少 tick
        public float StartSpeed { get; init; }
        public int RunUpTiles { get; init; }  // 要先往回走多少格助跑
        // 【带速起跳】(11-23):不停下对位、不往回助跑,跑着过起跳点时带着 StartSpeed(冲刺/坐骑速度)直接起跳。
        // 原版没翅膀时空中横速在跑速和 accRunSpeed 之间按着方向不衰减(HorizontalMovement 那个分支在空中什么都不做),
        // 靴子/疾旋鼬的冲刺速度能整段带进空中。只出在 JumpTable.CarryFor 那几张表里;
        // 规划时要估得到人到起跳点有这么快(LabelSearch 按前面几条边推),执行层到点不够快就不跳(JumpExec)
        public bool Carry { get; init; }

        public int Ticks { get; init; }       // 含助跑、飞行、刹车、对齐
        public int ApexRow { get; init; }     // 最高点时脚所在行,相对起跳行

        public TileOffset[] Swept { get; init; }      // 身体扫过的格,按时间先后,被挡时能尽早退出
        public TileOffset[] PassFloor { get; init; }  // 下落时脚穿过的格,有平台就会被接住
        // 水里起跳撞头/撞墙贴住的那几格(JumpTable.Swim Bump,11-23):轨迹靠它们挡着才成立,复核时必须还是实心。
        // 前面的边把它们挖了,实机就不撞了、飞得更高更远(11-23 DiveAir 实测落错行)
        public TileOffset[] Bumps { get; init; }

        // 摔落从最高点算,不从起跳点算
        public int FallRows => Bee || Underwater ? 0 : Math.Max(0, Dy - ApexRow);   // 骑蜂是按下降落,不是摔;水里每帧重置摔落起点

        // 【水下跳】(11-22,JumpTable.WetFor):水下跳跃表的原语,按水里物理算的。整条轨迹身体都要泡在水里才成立(Check 要求扫过的格全是水),
        // 出了水物理就变了;出水上岸的跳走 SwimConnect。Swim 同时为 true(执行层当水里起跳对待)
        public bool Underwater { get; init; }
        // 落地那帧 vy 超过 ThinIceBreakVy、又没冰鞋:落到薄冰上会把冰砸碎(原版 Player.CheckIceBreak),Check 里薄冰不算支撑
        public bool BreaksIce { get; init; }
        public const float ThinIceBreakVy = 7f;

        // 起跳后第 t 帧(从 1 数)按不按跳。执行层和建表仿真用同一个判断
        public bool HeldAt(int t) => Controls != null
            ? t >= 1 && t <= Controls.Length && (Controls[t - 1] & JumpTable.CtlJump) != 0
            : JumpTable.Held(t, HoldTicks, ReflapAt, ReflapHold, FlapOn, FlapOff, FlapUntil);

        // 起跳后第 t 帧按的方向
        public int SteerAt(int t) => Controls != null
            ? t >= 1 && t <= Controls.Length ? JumpTable.CtlSteer(Controls[t - 1]) : 0
            : t > SteerDelay && t <= SteerDelay + SteerTicks ? Steer : 0;

        // 局部空中连接器(JumpTable.AirConnect)搜出来的逐帧按键,第 t 帧是 Controls[t-1]。null = 按上面的参数
        public byte[] Controls { get; init; }

        // 从水里起跳(JumpTable.SwimConnect,11-09):轨迹前段在水里,按水里物理算的。Check 不把水格当挡
        public bool Swim { get; init; }
        // 连接器轨迹每帧移完的碰撞箱左缘(相对起跳列左边线),第 t 帧是 TrackLeft[t-1]。执行层按它横向闭环(JumpExec.TrackSteer)
        public float[] TrackLeft { get; init; }
        // 冲刺(11-16,克苏鲁之盾这类):起跳后第 DashAt 帧往 Steer 方向冲(0 = 不冲)。DashEnd = 冲刺减速结束那帧(之后冷却 DashCooldown 帧)。
        // Ticks 已经算上"到下一次能冲"的等待,执行层起跳前要等冷却好
        public int DashAt { get; init; }
        public int DashEnd { get; init; }
        // 骑蜂飞(11-16,NavProfile.HasBee):起跳前骑上蜜蜂、落地后下来。HoldTicks = 按住跳多少帧,之后 BeeCoast 帧什么都不按(悬停减速),
        // 再一直按下直到落地(下降途中平台照样接人,PassFloor 照常记)。Swept 按骑着的身高算
        public bool Bee { get; init; }
        public int BeeCoast { get; init; }
        // 起跳前骑上坐骑、等飞行时间回满花的帧数(算在 Ticks 里)
        public const int BeeMountTicks = 4;
        const NavCellFlags SwimForbidden = GridOverlay.JumpForbidden & ~NavCellFlags.Water;

        public bool Fits(in GridOverlay world, int x, int y) => Check(world, x, y) == JumpFit.Fits;

        static bool AllWater(in GridOverlay world, int x0, int y0, int x1, int y1)
        {
            for (int yy = y0; yy <= y1; yy++)
                for (int xx = x0; xx <= x1; xx++)
                {
                    var c = world[xx, yy];
                    if (!c.Has(NavCellFlags.Water) || c.Has(NavCellFlags.Sticky)) return false;
                }
            return true;
        }

        // 放块跳的预检查:在没放块的地形里,确定这一跳会被挡(Check 一定返回 Blocked)才返回 true。
        // 放块只会多挡格,所以原地形里弧线撞上的那格只要不是放块的那一行 (skipMinX..skipMaxX, skipY),放了块照样撞上。
        // 助跑不顺、碰到未知格、挡住的正是放块格时一律返回 false,交给 Check 去判,结论和以前完全一样
        public bool SurelyBlocked(in GridOverlay world, int x, int y, int skipMinX, int skipMaxX, int skipY)
        {
            for (int i = 1; i <= RunUpTiles; i++)
            {
                int runX = x - Steer * i;
                var around = world.BodyFlags(runX, y, BodyCols, BodyRows)
                    | world.FlagsIn(new TileRect(runX, y + 1, runX + BodyCols - 1, y + 1));
                if ((around & NavCellFlags.Unknown) != 0 || !world.CanOccupy(runX, y, BodyCols, BodyRows)) return false;
            }
            foreach (var o in Swept)
            {
                int cx = x + o.X, cy = y + o.Y;
                var cell = world[cx, cy];
                if (cell.Has(NavCellFlags.Unknown)) return false;
                if (cell.Has(GridOverlay.JumpForbidden)) return !(cy == skipY && cx >= skipMinX && cx <= skipMaxX);
            }
            foreach (var o in PassFloor)
            {
                int cx = x + o.X, cy = y + o.Y;
                var cell = world[cx, cy];
                if (cell.Has(NavCellFlags.Unknown)) return false;
                if (cell.Has(NavCellFlags.PlatTop)) return !(cy == skipY && cx >= skipMinX && cx <= skipMaxX);
            }
            return false;
        }

        // Swept / PassFloor 按行压成连续段 (行, 起列, 止列),给位图快查用。第一次用时算
        (short Dy, short X0, short X1)[] _sweptRuns, _floorRuns;
        // Swept + PassFloor 的外框(相对起跳位)。整条轨迹都在窗口里、窗口又没有未知格时,位图说不通就是真不通
        int _minX = int.MaxValue, _maxX, _minY, _maxY;

        void Bounds()
        {
            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            foreach (var o in Swept) { minX = Math.Min(minX, o.X); maxX = Math.Max(maxX, o.X); minY = Math.Min(minY, o.Y); maxY = Math.Max(maxY, o.Y); }
            foreach (var o in PassFloor) { minX = Math.Min(minX, o.X); maxX = Math.Max(maxX, o.X); minY = Math.Min(minY, o.Y); maxY = Math.Max(maxY, o.Y); }
            _maxX = maxX; _minY = minY; _maxY = maxY; _minX = minX;
        }

        static (short, short, short)[] Runs(TileOffset[] cells)
        {
            var sorted = (TileOffset[])cells.Clone();
            Array.Sort(sorted, (a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
            var runs = new List<(short, short, short)>();
            for (int i = 0; i < sorted.Length; )
            {
                int j = i;
                while (j + 1 < sorted.Length && sorted[j + 1].Y == sorted[i].Y && sorted[j + 1].X == sorted[j].X + 1) j++;
                runs.Add((sorted[i].Y, sorted[i].X, sorted[j].X));
                i = j + 1;
            }
            return runs.ToArray();
        }

        // 没修改的底图上整条轨迹畅通(一段一段用位图查)。畅通时逐格检查的结论一定也是畅通,省掉几百次读格;
        // 有一段不通就返回 false,交回逐格检查按先后顺序分出是挡住还是未知
        bool ClearOnPlainView(GridView view, int x, int y)
        {
            _sweptRuns ??= Runs(Swept);
            _floorRuns ??= Runs(PassFloor);
            foreach (var r in _sweptRuns)
                if (view.AnyBlocked(false, y + r.Dy, x + r.X0, x + r.X1)) return false;
            foreach (var r in _floorRuns)
                if (view.AnyBlocked(true, y + r.Dy, x + r.X0, x + r.X1)) return false;
            return true;
        }

        // 有修改的分支:每一段在改动外框以外的部分查底图位图(那里和底图一样),落进外框的几格逐格读。
        // 结论和逐格检查一样(畅通就是畅通),只是快。11-09 以前有修改的分支干脆不生成飞行边
        bool ClearOnPatched(in GridOverlay world, int x, int y)
        {
            _sweptRuns ??= Runs(Swept);
            _floorRuns ??= Runs(PassFloor);
            foreach (var r in _sweptRuns)
                if (!SegmentClear(world, false, y + r.Dy, x + r.X0, x + r.X1)) return false;
            foreach (var r in _floorRuns)
                if (!SegmentClear(world, true, y + r.Dy, x + r.X0, x + r.X1)) return false;
            return true;
        }

        static bool SegmentClear(in GridOverlay world, bool platforms, int row, int c0, int c1)
        {
            var e = world.Edits;
            var v = world.View;
            if (!world.TouchesEdits(c0, row, c1, row)) return !v.AnyBlocked(platforms, row, c0, c1);
            int m0 = Math.Max(c0, e.MinX), m1 = Math.Min(c1, e.MaxX);
            if (c0 < m0 && v.AnyBlocked(platforms, row, c0, m0 - 1)) return false;
            if (m1 < c1 && v.AnyBlocked(platforms, row, m1 + 1, c1)) return false;
            var stop = platforms ? NavCellFlags.PlatTop | NavCellFlags.Unknown : GridOverlay.JumpForbidden;
            for (int c = m0; c <= m1; c++)
                if (world[c, row].Has(stop)) return false;
            return true;
        }

        // 按动作发生的先后检查。先碰到实心就是走不通,后面的未知格到不了,不影响结论
        public JumpFit Check(in GridOverlay world, int x, int y)
        {
            for (int i = 1; i <= RunUpTiles; i++)
            {
                int runX = x - Steer * i;
                var around = world.BodyFlags(runX, y, BodyCols, BodyRows)
                    | world.FlagsIn(new TileRect(runX, y + 1, runX + BodyCols - 1, y + 1));
                if ((around & NavCellFlags.Unknown) != 0) return JumpFit.Unknown;
                if (!world.CanOccupy(runX, y, BodyCols, BodyRows)) return JumpFit.Blocked;
                if (Underwater && !AllWater(world, runX, y - BodyRows + 1, runX + BodyCols - 1, y)) return JumpFit.Blocked;
            }

            bool fast = false;
            // 水里起跳的轨迹(Swim)本来就穿过水:位图把水当挡,快查和"挡住就是挡住"都不能用,逐格查
            if (Swim) { }
            else if (world.PlainView)
            {
                if (ClearOnPlainView(world.View, x, y)) fast = true;
                else
                {
                    // 洞里大多数飞行轨迹都撞石头:窗口没有未知格、整条轨迹在窗口里,就不用逐格分"撞了还是未知"(11-07 洞穴规划 12 秒)
                    if (_minX == int.MaxValue) Bounds();
                    var v = world.View;
                    if (!v.HasUnknown && v.Contains(x + _minX, y + _minY) && v.Contains(x + _maxX, y + _maxY)) return JumpFit.Blocked;
                }
            }
            else if (!world.IsRecording)
            {
                if (ClearOnPatched(world, x, y)) fast = true;
                else
                {
                    // 同上:窗口没有未知格、整条轨迹在窗口里,挡住就是挡住(外框里改过的格读的是改后的样子)
                    if (_minX == int.MaxValue) Bounds();
                    var v = world.View;
                    if (!v.HasUnknown && v.Contains(x + _minX, y + _minY) && v.Contains(x + _maxX, y + _maxY)) return JumpFit.Blocked;
                }
            }
            if (!fast)
            {
                foreach (var o in Swept)
                {
                    var cell = world[x + o.X, y + o.Y];
                    if (cell.Has(NavCellFlags.Unknown)) return JumpFit.Unknown;
                    if (cell.Has(Swim ? SwimForbidden : GridOverlay.JumpForbidden)) return JumpFit.Blocked;
                    // 水下跳:扫过的格都得是水(不是蜂蜜),身子出了水物理就不是这一套了
                    if (Underwater && (!cell.Has(NavCellFlags.Water) || cell.Has(NavCellFlags.Sticky))) return JumpFit.Blocked;
                }
                foreach (var o in PassFloor)
                {
                    var cell = world[x + o.X, y + o.Y];
                    if (cell.Has(NavCellFlags.Unknown)) return JumpFit.Unknown;
                    if (cell.Has(NavCellFlags.PlatTop)) return JumpFit.Blocked;
                }
                if (Bumps != null)
                    foreach (var o in Bumps)
                    {
                        var cell = world[x + o.X, y + o.Y];
                        if (cell.Has(NavCellFlags.Unknown)) return JumpFit.Unknown;
                        if (!cell.Has(NavCellFlags.Solid) || cell.Has(NavCellFlags.PlatTop)) return JumpFit.Blocked;
                    }
            }

            bool supported = false;
            for (int col = LandMinCol; col <= LandMaxCol; col++)
            {
                var below = world[x + col, y + Dy + 1];
                if (below.Has(NavCellFlags.Unknown)) return JumpFit.Unknown;
                supported |= below.IsSupport && !(BreaksIce && below.Has(NavCellFlags.ThinIce));
            }
            if (!supported) return JumpFit.Blocked;

            int step = Math.Sign(Dx - LandDx);
            for (int col = LandDx; col != Dx; col += step)
                if (!world.HasSupport(x + col, y + Dy, BodyCols)) return JumpFit.Blocked;
            if (UseMargin && (FastAir || Carry) && !Swim && !MarginOk(world, x, y)) return JumpFit.Blocked;
            if (CheckSlide && HasSlide && !AnySupport(world, x, y, SlideMinCol, SlideMaxCol)) return JumpFit.Blocked;
            if (CheckIce && HasIce && !Swim)
            {
                var floor = FloorOf(world, x + LandCenterCol, y + Dy + 1);
                if (floor.Has(NavCellFlags.Slippery))
                {
                    // 197(slippy2)减速为 0,带着横速落上去就停不住
                    if (floor.Has(NavCellFlags.Slippery2) && MathF.Abs(LandVx) > 0.5f) return JumpFit.Blocked;
                    if (!AnySupport(world, x, y, IceMinCol, IceMaxCol)) return JumpFit.Blocked;
                    int iceStep = Math.Sign(IceDx - LandDx);
                    if (iceStep != 0)
                        for (int col = LandDx; col != IceDx + iceStep; col += iceStep)
                            if (!world.HasSupport(x + col, y + Dy, BodyCols)) return JumpFit.Blocked;
                }
            }
            return JumpFit.Fits;
        }

        // 【飞行落点余量】(11-09 测试存档丛林往上 500 行,4 次落错行重规划、主播看着人回头):
        //   落点那格是半砖/斜坡时人多掉 8px、晚两帧落地多飘几 px;落地带着 3~4 的横速,刹车多滑 6~10px 就压进下一列:
        //   下一列是矮台阶(半砖、斜坡、一格高)原版自动迈上去,落错行;下一列悬空就滑下台子。窄台子(只一列有地)偏几 px 就踩空。
        // 飞行原语(长、开环部分多)要求:落地那一刻左右各偏 LandMarginPx 都还踩得实;落地横速 ≥ SlideRiskVx 时,
        // 刹车方向的下一列在脚那行不能是矮台阶、也不能悬空。不满足的这条不用,同一落点还有慢一点、低一点的别的轨迹
        public const float LandMarginPx = 4f, SlideRiskVx = 3f;
        public static bool UseMargin = true;   // digbench --nomargin 对比用
        public const float SlideMarginPx = 6f;
        public static bool CheckSlide = true;
        public static bool CheckIce = true;    // 冰上落地按冰刹车查(见 IceDx);/nav_caps {"ice":false}、digbench --noice2 对比用  // 刹车最远点踩不踩得实(见 SlideMinCol);digbench --noslide 对比用

        bool MarginOk(in GridOverlay world, int x, int y)
        {
            if (!AnySupport(world, x, y, LandMinColL, LandMaxColL) || !AnySupport(world, x, y, LandMinColR, LandMaxColR)) return false;
            if (MathF.Abs(LandVx) < SlideRiskVx) return true;
            int dir = Math.Sign(LandVx);
            int col = x + (dir > 0 ? Dx + BodyCols : Dx - 1), feet = y + Dy;
            var at = world[col, feet];
            if (at.Has(NavCellFlags.Unknown)) return true;
            bool step = at.Has(NavCellFlags.Solid) && !world[col, feet - 1].Has(GridOverlay.BodyBlocking);
            bool drop = !at.Has(NavCellFlags.Solid) && !world[col, feet + 1].IsSupport && !world[col, feet + 1].Has(NavCellFlags.Unknown);
            return !step && !drop;
        }

        // 原版 Player.GetFloorTile:人中心那列、左一列、右一列,第一个实心格决定脚下是什么(冰、蜂蜜块……)
        public static NavCell FloorOf(in GridOverlay world, int centerCol, int row)
        {
            foreach (int c in new[] { centerCol, centerCol - 1, centerCol + 1 })
            {
                var cell = world[c, row];
                if (cell.Has(NavCellFlags.Solid)) return cell;
            }
            return NavCell.Air;
        }

        bool AnySupport(in GridOverlay world, int x, int y, int first, int last)
        {
            for (int col = first; col <= last; col++)
            {
                var below = world[x + col, y + Dy + 1];
                if (below.IsSupport || below.Has(NavCellFlags.Unknown)) return true;
            }
            return false;
        }
    }

    public sealed partial class JumpTable
    {
        public const int MaxDx = 12;
        // 带速起跳表(11-23):冲刺 6 起跳、空中横速不减,飞 40 帧加落地刹车能到 20 格出头
        public const int CarryMaxDx = 28;
        public const int MinDy = -7;
        public const int MaxDy = 8;   // 更深的落差走 Fall 边
        // 羽落时普通表的横向范围(11-25):原地起跳到同一行落地要 110 帧上下,跑速 3 就飘 20 格
        public const int FeatherMaxDx = 24;
        // 按满跳最高能升几行(含 1 行余量):按住 JumpHeightTicks 帧每帧净升 JumpSpeed-重力,松手后 v²/2g
        public static int RiseRows(NavProfile p)
        {
            float g = MathF.Max(0.01f, p.Gravity), v = MathF.Max(0f, p.JumpSpeed - g);
            float rise = p.JumpHeightTicks * v + v * v / (2f * g);
            return (int)MathF.Ceiling(rise / NavUnits.TilePx) + 1;
        }

        // 翅膀飞行表(Flight)的落点范围。恶魔之翼满飞 100 帧约升 50 行;空中横速只按到 MaxRunSpeed,
        // 飞满再落回来一共一百多帧,横着最远 30 来列
        public const int FlightMaxDx = 48;
        public const int FlightMinDy = -64;
        public const int FlightMaxDy = 8;

        // 碰撞箱压住一格至少这么宽才算踩实。起跳对齐有 1.5px 容差,落点跟着差这么多,压得更窄的格子可能踩空
        public const float FirmPx = 2f;

        // 站在半砖上脚比这一行的下沿低 8px。斜坡随身体位置变,对齐站位时在 6 到 10px 之间,按半砖算
        public const int HalfDropPx = 8;

        const int MaxFlightTicks = 240;
        const int MaxPrimsPerKey = 3;
        // 建表时每个落点先留这么多条最快的候选,最后再挑形状不同的 MaxPrimsPerKey 条。飞行表轨迹多,全留着内存撑不住
        const int CandidatesPerKey = 8;
        const int FallTableRows = 512;
        // 飞行表:松开跳之后最多再仿真这么久(从 7.5px/帧的升速减到 0 再落回起跳行下面 8 行)
        const int FlightTailTicks = 220;
        // 飞行时间封顶(女皇胸针之类飞不完的按这么多算)
        const int MaxWingTicks = 200;

        readonly int _maxDx, _minDy, _maxDy, _keyCols, _keyRows;
        readonly bool _flight;
        JumpPrim[] _lowest;   // 建表时用,见 Land
        // 按逐帧按键仿真(AirConnect 用):_ctl 不为空时 Trace 照它按键,到 _captureTick 帧落在 _captureRow 行时把原语存进 _captured
        byte[] _ctl;
        int _captureTick, _captureRow;
        bool _captureSwim;
        List<float> _track;   // 截取模式下每帧移完的左缘
        List<TileOffset> _bumps;   // 截取模式下(水里起跳)撞头/撞墙贴住的格,见 JumpPrim.Bumps
        JumpPrim _captured;

        // 原版 runSlowdown,空中减半。【按人身上的实测值,不写死 0.2】:移速装备把它一起放大,
        // 写死的话模型以为松手能滑很远,实际滑一半就停。1103 地牢 (5983,740) 往左上跳一格宽的台子,
        // 按 12 帧松手,实机空中每帧减 0.176(模型按 0.1),横向差 10px 够不着,连掉 5 次
        float GroundSlowdown => _profile.RunSlowdown > 0f ? _profile.RunSlowdown : 0.2f;
        float AirSlowdown => GroundSlowdown * 0.5f;

        // 空中按方向的加速度。带翅膀时原版 WingAirLogicTweaks 在空中把 runAcceleration 乘上翅膀的 AccRunAccelerationMult,
        // 普通跳也一样(只要装着翅膀、人在空中)
        float AirAccel => _profile.RunAcceleration * ((_profile.HasWings || _profile.WetMotion) && _profile.WingAccelMult > 0f ? _profile.WingAccelMult : 1f);

        // 带翅膀在空中的横速上限:原版 WingAirLogicTweaks 把 accRunSpeed 抬到翅膀的 AccRunSpeedOverride(取大),
        // HorizontalMovement 的 accRunSpeed 分支在 vy≠0 且有翅膀时也走(IL 核对 11-09)
        float AirTopSpeed => MathF.Max(_profile.MaxRunSpeed, MathF.Max(_profile.SprintSpeed, _profile.WingRunSpeed));

        // 滑翔(11-09 IL 核对):翅膀时间用完、还按着跳、在往下落时,每帧 vy += 重力×1/3,下落封顶 maxFallSpeed×1/3
        // (原版翅膀 ItemLoader.WingGlidingSpeeds 默认都是 1/3)
        // 羽落时 Gravity/MaxFallSpeed 已经 ÷3,滑翔不再乘(NavProfile.GlideMult,11-25)
        float GlideMult => _profile.GlideMult;
        // 滑翔原语最长仿真这么多帧(按住到落地那种)
        const int MaxGlideSimTicks = 600;

        static readonly int[] HoldChoices = { 1, 3, 5, 7, 9, 11, 13, 15 };
        // 水下跳:水里起跳能按 30 帧(原版 wet 时 jumpHeight 30),按满升 8 行多
        static readonly int[] WetHoldChoices = { 1, 3, 6, 9, 13, 18, 24, 30 };

        // 【水下跳跃表】(11-22 主播:"为啥不直接走而是搭方块",深水湖只会铺桥)。原版普通水里(1.4.5.8 Player.Update / WaterCollision):
        // 重力 0.2、最大落速 5.01、起跳 30 帧 6.01(气球 20/6.51,其余加成照叠,快照的 WetJumpTicks/WetJumpSpeed),
        // 跑速/加速度用水里烘焙的那份(SwimRunSpeed/SwimRunAccel),然后每帧 position += velocity × 0.5。
        // 速度照常累加、位移减半,等价于"速度 u = v/2"的干地物理:重力、最大落速、跳速、跑速、加速度、减速全减半,时间不变。
        // 所以拿缩放后的档案建一张普通跳跃表,就是水底起跳、在水里划一段弧落到水里另一处的原语(整条都泡在水里才成立)。
        // 没脚蹼时水里只能站着起跳(JumpMovement:velocity.Y == 0),表里也只有这一种。人鱼(物理不同)、蜂蜜(×0.25)不用这张表
        public static NavProfile WetProfile(NavProfile p)
        {
            float top = p.SwimRunSpeed > 0f ? p.SwimRunSpeed : p.MaxRunSpeed;
            float accel = p.SwimRunAccel > 0f ? p.SwimRunAccel : p.RunAcceleration;
            float slow = p.RunSlowdown > 0f ? p.RunSlowdown : 0.2f;
            int jumpTicks = p.WetJumpTicks > 0 ? p.WetJumpTicks : p.JumpHeightTicks + 15;
            float jumpSpeed = p.WetJumpTicks > 0 ? p.WetJumpSpeed : p.JumpSpeed + 1f;
            // 猪鲨翅膀/脚蹼药水/三叉戟(ignoreWater):位移不减半,参数照水里的但不缩放(11-22 OrbMP 实况 dx=vx、dy=vy)
            float k = p.WaterFullMove ? 1f : 0.5f;
            return new NavProfile
            {
                WidthPx = p.WidthPx, HeightPx = p.HeightPx,
                Gravity = WaterGravity * k * p.FallMult, MaxFallSpeed = WaterMaxFall * k * p.FallMult, FeatherFall = p.FeatherFall,   // 羽落水里也 ÷3(11-25)
                MaxRunSpeed = top * k, RunAcceleration = accel * k, RunSlowdown = slow * k,
                JumpHeightTicks = jumpTicks, JumpSpeed = jumpSpeed * k,
                // 装着翅膀时空中加速度照乘翅膀倍数(原版 WingAirLogicTweaks 水里也走;实况空中每帧 +0.174 = 0.087×2)。
                // HasWings 不带过来(否则会建飞行表),AirAccel 认 WetMotion
                WingAccelMult = p.HasWings && p.WingAccelMult > 0f ? p.WingAccelMult : 1f,
                TileRangeX = p.TileRangeX, TileRangeY = p.TileRangeY,
                NoFallDmg = true, WetMotion = true, WaterFullMove = p.WaterFullMove, BreathTicks = p.BreathTicks
            };
        }

        public static JumpTable WetFor(NavProfile profile) => For(WetProfile(profile));
        static readonly int[] SteerChoices = { 4, 8, 12, 16, 20, 24, 28, MaxFlightTicks };
        static readonly int[] RunUpChoices = { 0, 1, 4 };   // 0=原地起跳,4 格约为满速
        static readonly int[] SteerDelays = { 6, 12, 18, 24, 30 };

        // 飞行表:按住跳超过 JumpHeightTicks 的那几帧是飞行。f = 飞多少帧
        static readonly int[] FlyChoices = { 4, 8, 12, 18, 25, 33, 42, 52, 64, 78, 95, 115, 140, 170, 200 };
        // 起跳就按方向:按多久(最后一项 = 一直按到落地),配原地起跳和 4 格助跑
        static readonly int[] FlySteerTicks = { 6, 12, 20, 30, 45, 1000 };
        // 先直着往上飞一段再按方向(贴着崖壁升过崖顶再横过去),一直按到落地
        static readonly int[] FlySteerDelays = { 10, 20, 30, 45, 60, 80, 100, 125, 150, 180 };
        // 先往上飞一段再按一小会儿方向(落到窄台子上,不能一直冲)
        static readonly int[] FlyNudgeDelays = { 15, 30, 50, 75 };
        static readonly int[] FlyNudgeTicks = { 12, 24 };
        // 飞满以后接着按住滑翔多少帧(最后一项 = 按到落地)
        static readonly int[] GlideChoices = { 20, 45, 80, 140, MaxGlideSimTicks };
        static readonly int[] GlideSteerDelays = { 20, 45, 80 };
        // 点按维持高度:先飞 f1 帧(0 = 跳完就松),之后按 on 帧、松 off 帧轮流,直到翅膀用完(或接着点按滑翔)
        static readonly int[] HoverFirst = { 0, 6, 15, 30 };
        static readonly (int On, int Off)[] HoverPatterns = { (3, 6), (4, 8), (5, 6), (6, 10), (8, 8), (10, 12) };

        public static bool Held(int t, int hold, int reflapAt, int reflapHold, int flapOn, int flapOff, int flapUntil = 0) =>
            t <= hold || reflapAt > 0 && t > reflapAt && t <= reflapAt + reflapHold
                && (flapOff <= 0 || flapUntil > 0 && t > flapUntil || (t - reflapAt - 1) % (flapOn + flapOff) < flapOn);
        // 点按多久以后改成一直按着(0 = 点按到翅膀用完)
        static readonly int[] HoverSpans = { 0, 30, 60, 90 };

        // 复飞一次(11-09 主播:"复飞 1 次即可"):先飞 f1 帧 → 松开 gap 帧 → 再按。低顶洞里先贴着飞过去、到了开阔处再升
        static readonly int[] ReflapFirst = { 6, 12, 20, 30, 45, 60 };
        static readonly int[] ReflapGaps = { 8, 16, 28, 45 };

        static readonly object CacheGate = new();

        readonly NavProfile _profile;
        readonly int _startDrop;
        readonly JumpPrim[][] _byKey;
        readonly List<(int Dx, int Dy)> _keys = new();
        readonly int[] _fallTicks = new int[FallTableRows + 1];

        public int PrimCount { get; private set; }

        // 只靠跳跃时每上升一行至少要多少 tick,给启发函数当下界。有飞行表时也算上飞行
        public float MinTicksPerRowUp { get; private set; } = float.MaxValue;

        // 不为空的 (Dx,Dy),搜索按它遍历
        public IReadOnlyList<(int Dx, int Dy)> Keys => _keys;

        // 脚陷在半砖或斜坡上时用的表。同样的按键起点低了,够得到的落点和蹭到的格子都不一样
        public JumpTable LowStart { get; }

        // 带翅膀时的飞行表(按住跳超过 JumpHeightTicks,飞一段再松手落下)。没翅膀时为 null。
        // 原语和普通跳一样是 JumpPrim,HoldTicks 比 JumpHeightTicks 大;执行层照常按住跳 HoldTicks 帧,原版自己接上翅膀
        public JumpTable Flight { get; private set; }
        public bool IsFlight => _flight;

        // 同一组运动参数共用一张表。挖掘力、库存之类变了不用重建。
        // 【留最近 8 张】(11-11):以前只留一张,人物参数在两组之间来回变(冲刺/跑速、液体里外)每次规划都整张重建,
        // 一张带飞行的表约半秒;"先走几步"的小搜索和整条规划同时开,还被锁在后面干等
        const int CacheSize = 8;
        static readonly List<JumpTable> _cache = new();
        // 上一次重建的原因(和缓存里最近那张差在哪),给日志用
        public static string LastRebuild { get; private set; } = "";
        public static int Rebuilds { get; private set; }

        public static JumpTable For(NavProfile profile)
        {
            lock (CacheGate)
            {
                for (int i = 0; i < _cache.Count; i++)
                    if (SameMotion(_cache[i]._profile, profile))
                    {
                        var hit = _cache[i];
                        if (i > 0) { _cache.RemoveAt(i); _cache.Insert(0, hit); }
                        return hit;
                    }
                LastRebuild = _cache.Count == 0 ? "首次" : MotionDiff(_cache[0]._profile, profile);
                Rebuilds++;
                var built = new JumpTable(profile);
                _cache.Insert(0, built);
                if (_cache.Count > CacheSize) _cache.RemoveAt(_cache.Count - 1);
                return built;
            }
        }

        // 这组运动参数的表已经在缓存里
        public static bool Cached(NavProfile profile)
        {
            lock (CacheGate)
                foreach (var t in _cache) if (SameMotion(t._profile, profile)) return true;
            return false;
        }

        static string MotionDiff(NavProfile a, NavProfile b)
        {
            var sb = new System.Text.StringBuilder();
            void D(string n, object x, object y) { if (!Equals(x, y)) sb.Append(n).Append(' ').Append(x).Append("->").Append(y).Append(' '); }
            D("宽", a.WidthPx, b.WidthPx); D("高", a.HeightPx, b.HeightPx); D("重力", a.Gravity, b.Gravity); D("最大落速", a.MaxFallSpeed, b.MaxFallSpeed);
            D("跑速", a.MaxRunSpeed, b.MaxRunSpeed); D("加速", a.RunAcceleration, b.RunAcceleration); D("减速", a.RunSlowdown, b.RunSlowdown);
            D("跳帧", a.JumpHeightTicks, b.JumpHeightTicks); D("跳速", a.JumpSpeed, b.JumpSpeed); D("飞行时间", a.WingTimeMax, b.WingTimeMax);
            D("翅加速", a.WingAccelMult, b.WingAccelMult); D("翅升", a.WingAscent, b.WingAscent); D("冲刺", a.SprintSpeed, b.SprintSpeed);
            D("翅跑速", a.WingRunSpeed, b.WingRunSpeed); D("多段跳", a.ExtraJumps, b.ExtraJumps); D("人鱼", a.Merman, b.Merman);
            D("二段跳帧", a.ExtraJumpTicks, b.ExtraJumpTicks); D("飞毯", a.HasCarpet, b.HasCarpet); D("风", a.Wind, b.Wind);
            D("水跳", a.WetJumpTicks, b.WetJumpTicks); D("游速", a.SwimRunSpeed, b.SwimRunSpeed); D("盾冲", a.DashSpeed, b.DashSpeed); D("蜜蜂", a.BeeFlyTicks, b.BeeFlyTicks);
            return sb.Length == 0 ? "其他翅膀/游泳参数" : sb.ToString().Trim();
        }

        // 脚下有支撑但没有一列是整块时,人陷在这一行里
        public static int DropAt(in GridOverlay world, int x, int y, int cols)
        {
            bool shaped = false;
            for (int col = x; col < x + cols; col++)
            {
                var below = world[col, y + 1];
                if (!below.IsSupport) continue;
                if (below.Shape == TileShape.Full) return 0;
                shaped = true;
            }
            return shaped ? HalfDropPx : 0;
        }

        public JumpTable FromStance(in GridOverlay world, int x, int y, int cols) =>
            DropAt(world, x, y, cols) == 0 ? this : LowStart;

        public JumpTable(NavProfile profile) : this(profile, 0, false)
        {
            LowStart = new JumpTable(profile, HalfDropPx, false);
            // 没翅膀但有二段跳/飞毯(肉前,11-14 主播:"肉前的寻路更重要")也建这张大表,里面是二段跳和飞毯的轨迹(BuildBoosts)
            if (profile.HasWings || Boosted(profile) || profile.HasDash || profile.HasBee)
            {
                Flight = new JumpTable(profile, 0, true);
                LowStart.Flight = new JumpTable(profile, HalfDropPx, true);
            }
            var levels = CarryLevels(profile);
            if (levels.Length > 0)
            {
                var carry = new JumpTable[levels.Length];
                for (int i = 0; i < levels.Length; i++) carry[i] = new JumpTable(profile, 0, false, levels[i]);
                _carry = carry;
            }
        }

        // 【带速起跳表】(11-23,JumpPrim.Carry)。冲刺速度(靴子 accRunSpeed、坐骑 dashSpeed)比跑速高出 MinCarryGain 以上才建:
        // 起跳横速分几档(跑速、两个中间档、冲刺满速),每档一张普通跳跃表,所有带方向的轨迹都从这个横速起跳、不助跑。
        // 规划按估出来的到点速度挑不超过它的最高一档(CarryFor),执行层到点更快就在空中按模型轨迹刹(JumpExec.TrackSteer)。
        // 最高档不是冲刺速度本身:地上满速时原版一过 accRunSpeed 就减 runSlowdown 再慢慢加回来,横速在 [冲刺−减速, 冲刺) 之间来回,
        // 保得住的只有 冲刺−减速(SprintFloor);再让出规划余量 CarryPlanSlack(斜坡、半砖、落地误差)
        public const float MinCarryGain = 0.3f, CarryPlanSlack = 0.3f;
        public static float SprintFloor(NavProfile p) => MathF.Max(p.MaxRunSpeed, p.GroundSpeed - (p.RunSlowdown > 0f ? p.RunSlowdown : 0.2f));
        public static float[] CarryLevels(NavProfile p)
        {
            if (p.WetMotion) return Array.Empty<float>();
            float m = p.MaxRunSpeed, top = SprintFloor(p) - CarryPlanSlack;
            if (top < m + MinCarryGain) return Array.Empty<float>();
            return new[] { m, m + (top - m) / 3f, m + (top - m) * 2f / 3f, top };
        }

        JumpTable[] _carry;
        public float CarrySpeed { get; }

        // 到点横速至少 speed 时能用的带速起跳表:不超过 speed 的最高一档。没有冲刺速度、或 speed 连最低档都不到,返回 null
        public JumpTable CarryFor(float speed)
        {
            if (_carry == null) return null;
            JumpTable best = null;
            foreach (var t in _carry) if (t.CarrySpeed <= speed + 1e-4f) best = t;
            return best;
        }

        public IReadOnlyList<JumpTable> CarryTables => _carry ?? Array.Empty<JumpTable>();

        // 【跑一段以后的横速】(11-23)。原版 HorizontalMovement 地上按着方向:没到跑速每帧 +runAcceleration;
        // 跑速到 accRunSpeed(靴子/坐骑冲刺速度)之间每帧 +0.2×runAcceleration;超过 accRunSpeed 每帧 −runSlowdown 掉回来。
        // 从 v0 起跑 px 像素以后保得住的横速(都按正方向):跑进满速那段来回以后按下沿 SprintFloor 算。
        // 规划估到点速度、执行层判"到起跳点够不够快"都用它
        public static float RunSpeedAfter(NavProfile p, float v0, float px)
        {
            float m = p.MaxRunSpeed, g = p.GroundSpeed, a = MathF.Max(0.004f, p.RunAcceleration), slow = p.RunSlowdown > 0f ? p.RunSlowdown : 0.2f;
            float v = MathF.Max(0f, v0), x = 0f, floor = SprintFloor(p);
            bool banded = v >= floor && g > m;
            for (int t = 0; t < 600 && x < px; t++)
            {
                if (v < m) v += a;
                else if (v < g) v += a * 0.2f;
                else v -= slow;
                if (v >= floor && g > m) banded = true;
                x += v;
            }
            return banded ? MathF.Min(v, floor) : v;
        }

        // 按着方向跑 px 像素要多少帧(11-23,LabelSearch 给走路边按真实起步算代价)。v0 是顺着这个方向的横速,负的 = 正往反方向跑,
        // 先刹停(反向按键每帧减 减速+加速)再起步
        public static float RunTicks(NavProfile p, float v0, float px)
        {
            float m = p.MaxRunSpeed, g = p.GroundSpeed, a = MathF.Max(0.004f, p.RunAcceleration), slow = p.RunSlowdown > 0f ? p.RunSlowdown : 0.2f;
            float t = 0f, v = v0;
            if (v < 0f) { t += -v / (slow + a); v = 0f; }
            float x = 0f;
            for (int i = 0; i < 600 && x < px; i++)
            {
                if (v < m) v += a;
                else if (v < g) v += a * 0.2f;
                else v -= slow;
                x += v;
                t++;
            }
            return t;
        }

        JumpTable(NavProfile profile, int startDrop, bool flight, float carry = 0f)
        {
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            _startDrop = startDrop;
            _flight = flight;
            CarrySpeed = carry;
            // 羽落(11-25):重力 ÷3,一跳升约 10 行、空中多飘一倍多,普通表的 -7 行/12 列装不下,按物理放宽
            _maxDx = flight ? FlightMaxDx : carry > 0f ? CarryMaxDx : profile.FeatherFall ? FeatherMaxDx : MaxDx;
            _minDy = flight ? FlightMinDy : profile.FeatherFall ? Math.Min(MinDy, -RiseRows(profile)) : MinDy;
            _maxDy = flight ? FlightMaxDy : MaxDy;
            _keyCols = _maxDx * 2 + 1;
            _keyRows = _maxDy - _minDy + 1;
            _byKey = new JumpPrim[_keyCols * _keyRows][];
            BuildFallTicks();

            var found = new List<JumpPrim>[_keyCols * _keyRows];
            _lowest = flight ? new JumpPrim[_keyCols * _keyRows] : null;
            if (flight)
            {
                if (profile.HasWings) BuildFlights(found);
                else if (Boosted(profile)) BuildBoosts(found);
                if (profile.HasDash) BuildDashes(found);
                if (profile.HasBee) BuildBee(found);
            }
            else if (carry > 0f)
                // 带速起跳表:只有带方向的轨迹,都从 carry 起跳、不助跑;按方向多久照普通表的几档(短的是落到窄台子上要早松手)
                foreach (int hold in HoldChoices)
                    foreach (int steer in new[] { -1, 1 })
                        foreach (int steerTicks in SteerChoices)
                            Trace(found, hold, steer, 0, steerTicks, carry, 0);
            else
                foreach (int hold in profile.WetMotion ? WetHoldChoices : HoldChoices)
                {
                    Trace(found, hold, 0, 0, 0, 0f, 0);
                    foreach (int steer in new[] { -1, 1 })
                    {
                        foreach (int steerTicks in SteerChoices)
                            foreach (int runUp in RunUpChoices)
                                Trace(found, hold, steer, 0, steerTicks, RunUpSpeed(runUp, steer), runUp);
                        foreach (int delay in SteerDelays)
                            Trace(found, hold, steer, delay, MaxFlightTicks, 0f, 0);
                    }
                }
            Keep(found);
            _lowest = null;
        }

        // 飞行原语:按住跳 JumpHeightTicks + f 帧(后 f 帧是翅膀飞行),再松手落下。f 不超过飞行时间
        void BuildFlights(List<JumpPrim>[] found)
        {
            int wing = Math.Min(_profile.WingTimeMax, MaxWingTicks);
            var flies = new List<int>();
            foreach (int f in FlyChoices) if (f < wing) flies.Add(f);
            flies.Add(wing);
            int jump = _profile.JumpHeightTicks;
            foreach (int f in flies)
            {
                int hold = jump + f;
                Trace(found, hold, 0, 0, 0, 0f, 0);
                foreach (int steer in new[] { -1, 1 })
                {
                    foreach (int steerTicks in FlySteerTicks)
                        foreach (int runUp in new[] { 0, 4 })
                            Trace(found, hold, steer, 0, steerTicks, RunUpSpeed(runUp, steer), runUp);
                    foreach (int delay in FlySteerDelays)
                        if (delay <= hold + 20) Trace(found, hold, steer, delay, MaxFlightTicks + FlightTailTicks, 0f, 0);
                    foreach (int delay in FlyNudgeDelays)
                        if (delay <= hold + 10)
                            foreach (int ticks in FlyNudgeTicks)
                                Trace(found, hold, steer, delay, ticks, 0f, 0);
                }
            }

            // 滑翔:飞满以后接着按住 g 帧。11-09 丛林空洞横 38 格、高 12 格的台子,一口气飞满再松手够不着,只能铺 23 格桥
            foreach (int g in GlideChoices)
            {
                int hold = jump + wing + g;
                foreach (int steer in new[] { -1, 1 })
                {
                    foreach (int runUp in new[] { 0, 4 })
                        Trace(found, hold, steer, 0, FullSteer, RunUpSpeed(runUp, steer), runUp);
                    foreach (int delay in GlideSteerDelays)
                        Trace(found, hold, steer, delay, FullSteer, 0f, 0);
                }
            }

            // 复飞一次:按 jump+f1 → 松 gap 帧 → 再按 second 帧(剩下的飞行时间一半/用完/用完再滑翔)。
            // 有二段跳时空中再按跳先触发二段跳,不是续飞,模型对不上,不生成
            if (_profile.ExtraJumps) return;
            foreach (int f1 in HoverFirst)
            {
                if (f1 >= wing) continue;
                foreach (var (on, off) in HoverPatterns)
                {
                    int window = (wing - f1) * (on + off) / on + on;
                    int start = jump + f1 + off;
                    foreach (int hover in HoverSpans)
                    {
                        // hover 帧以后一直按着:剩下的飞行时间一口气用掉,再接滑翔
                        if (hover > 0 && hover >= window) continue;
                        int until = hover > 0 ? start + hover : 0;
                        foreach (int span in hover > 0 ? new[] { window + MaxGlideSimTicks } : new[] { window, window + MaxGlideSimTicks })
                            foreach (int steer in new[] { -1, 1 })
                                foreach (int runUp in new[] { 0, 4 })
                                    Trace(found, jump + f1, steer, 0, FullSteer, RunUpSpeed(runUp, steer), runUp, start, span, on, off, until);
                    }
                }
            }
            foreach (int f1 in ReflapFirst)
            {
                if (f1 >= wing) continue;
                int rest = wing - f1;
                foreach (int gap in ReflapGaps)
                    foreach (int second in new[] { Math.Max(4, rest / 2), rest, rest + 45, rest + MaxGlideSimTicks })
                        foreach (int steer in new[] { -1, 1 })
                            foreach (int runUp in new[] { 0, 4 })
                                Trace(found, jump + f1, steer, 0, FullSteer, RunUpSpeed(runUp, steer), runUp, jump + f1 + gap, second);
            }
        }

        // 一直按方向到落地
        const int FullSteer = 100000;

        // 【二段跳 / 魔法飞毯】(11-14,肉前寻路)。没翅膀时的"飞行表"放这两种:
        //   二段跳(云朵瓶等):第一跳按 h1 帧 → 松 g 帧 → 再按(新按下触发二段跳)h2 帧,编码成复飞 ReflapAt/ReflapHold,
        //     执行层 JumpPrim.HeldAt 照样出键;h2 超过二段跳帧数的部分(二段跳用完还按着)就是飞毯
        //   飞毯:没有二段跳时第一跳一直按着,跳完接着飞毯 c 帧;或者跳完先松开落一段、再按住飞毯
        public static bool Boosted(NavProfile p) => !p.HasWings && (p.ExtraJumpTicks > 0 || p.HasCarpet);
        static readonly int[] BoostFirstHolds = { 4, 8, 15 };
        static readonly int[] BoostGaps = { 1, 4, 8, 14, 22, 32 };
        static readonly int[] CarpetChoices = { 10, 20, 35, 55, 80, 110, 150, 200 };
        static readonly int[] CarpetLateGaps = { 6, 15, 30 };
        static readonly int[] BoostSteerDelays = { 10, 20, 30 };

        void BuildBoosts(List<JumpPrim>[] found)
        {
            int jump = _profile.JumpHeightTicks, extra = _profile.ExtraJumpTicks;
            var carpets = new List<int> { 0 };
            if (_profile.HasCarpet) carpets.AddRange(CarpetChoices);
            var dirs = new[] { -1, 1 };
            if (extra > 0)
            {
                foreach (int h1 in BoostFirstHolds)
                {
                    int first = Math.Min(h1, jump);
                    foreach (int g in BoostGaps)
                        foreach (int h2 in new[] { (extra + 1) / 2, extra + 1 })
                            foreach (int c in carpets)
                            {
                                if (c > 0 && h2 < extra + 1) continue;   // 飞毯接在二段跳用完之后
                                int at = first + g, hold2 = h2 + c;
                                Trace(found, first, 0, 0, 0, 0f, 0, at, hold2);
                                foreach (int steer in dirs)
                                {
                                    foreach (int runUp in new[] { 0, 4 })
                                        Trace(found, first, steer, 0, FullSteer, RunUpSpeed(runUp, steer), runUp, at, hold2);
                                    // 先直着往上、过了台子边再按方向(贴着柱子/崖壁跳上去,一开始就斜着会撞墙)
                                    foreach (int delay in BoostSteerDelays)
                                        Trace(found, first, steer, delay, FullSteer, 0f, 0, at, hold2);
                                }
                            }
                }
                return;
            }
            // 只有飞毯
            foreach (int c in CarpetChoices)
                foreach (int steer in dirs)
                    foreach (int runUp in new[] { 0, 4 })
                    {
                        Trace(found, jump + c, steer, 0, FullSteer, RunUpSpeed(runUp, steer), runUp);
                        foreach (int g in CarpetLateGaps)
                            Trace(found, jump, steer, 0, FullSteer, RunUpSpeed(runUp, steer), runUp, jump + g, c);
                        if (runUp == 0)
                            foreach (int delay in BoostSteerDelays)
                                Trace(found, jump + c, steer, delay, FullSteer, 0f, 0);
                    }
        }

        // 只按 (Dx,Dy) 取,按耗时从小到大。范围外返回空数组
        public IReadOnlyList<JumpPrim> Get(int dx, int dy)
        {
            int key = KeyOf(dx, dy);
            return key < 0 || _byKey[key] == null ? Array.Empty<JumpPrim>() : _byKey[key];
        }

        // 从静止下落 rows 行的耗时
        public int FallTicks(int rows)
        {
            if (rows <= 0) return 0;
            if (rows <= FallTableRows) return _fallTicks[rows];
            float perRow = NavUnits.TilePx / _profile.MaxFallSpeed;
            return _fallTicks[FallTableRows] + (int)MathF.Ceiling((rows - FallTableRows) * perRow);
        }

        // 从静止下落 rows 行落地那帧的 vy(像素/帧),和建表同一套重力/封顶。薄冰判断用,见 NavCellFlags.ThinIce
        public float FallImpactVy(int rows)
        {
            if (rows <= 0) return 0f;
            float v = 0f, d = 0f, drop = rows * NavUnits.TilePx;
            while (d < drop)
            {
                v = MathF.Min(v + _profile.Gravity, _profile.MaxFallSpeed);
                d += v;
                if (v >= _profile.MaxFallSpeed) break;
            }
            return v;
        }

        // waterDepthPx:冰面上那层水有多深(像素,从冰面量到水面)。原版 Player.Update 先算重力、再判湿
        // (WetCollision 只看身体中间半高的框,框底比脚高 h/4)、刚入水 vy 减半并封顶 3,之后才 CheckIceBreak。
        // 所以冰上有一格满水时,从静止掉 4 行(落地那帧 vy 7.2)在落地前一帧就湿了、不砸;5 行(湿之前已 7.6)照砸。
        // 11-23 狩猎冰台:柱子顶上往下挖、掉 4 行进冰上的水,被旧规则(不看水)拦掉,整片 Exhausted
        public bool BreaksIceFalling(int rows, float waterDepthPx = 0f)
        {
            if (_profile.IceSkate || _profile.WetMotion || rows <= 0) return false;
            float drop = rows * NavUnits.TilePx, wetAt = drop - waterDepthPx + _profile.HeightPx / 4f;
            float v = 0f, d = 0f;
            while (true)
            {
                v = MathF.Min(v + _profile.Gravity, _profile.MaxFallSpeed);
                if (waterDepthPx > 0f && d > wetAt) return false;              // 这帧刚湿:vy 减半封顶 3,再也到不了 7
                if (v > JumpPrim.ThinIceBreakVy && d >= drop - 17f) return true;   // CheckIceBreak 看脚下 1~2 行
                d += v;
                if (d >= drop) return false;
            }
        }

        static bool SameMotion(NavProfile a, NavProfile b) =>
            a.WidthPx == b.WidthPx && a.HeightPx == b.HeightPx && a.WetMotion == b.WetMotion
            && a.Gravity == b.Gravity && a.MaxFallSpeed == b.MaxFallSpeed && a.FeatherFall == b.FeatherFall
            && a.MaxRunSpeed == b.MaxRunSpeed && a.RunAcceleration == b.RunAcceleration && a.RunSlowdown == b.RunSlowdown
            && a.JumpHeightTicks == b.JumpHeightTicks && a.JumpSpeed == b.JumpSpeed
            && a.WingTimeMax == b.WingTimeMax && a.WingAccelMult == b.WingAccelMult
            && a.WingAscent == b.WingAscent && a.WingFallBrake == b.WingFallBrake && a.WingMaxRiseMult == b.WingMaxRiseMult
            && a.WingSlowRiseFrac == b.WingSlowRiseFrac && a.WingSlowRise == b.WingSlowRise
            && a.SprintSpeed == b.SprintSpeed && a.WingRunSpeed == b.WingRunSpeed && a.ExtraJumps == b.ExtraJumps
            && a.ExtraJumpTicks == b.ExtraJumpTicks && a.HasCarpet == b.HasCarpet && a.Wind == b.Wind
            && a.Merman == b.Merman && a.IceSkate == b.IceSkate && a.WetJumpTicks == b.WetJumpTicks && a.WetJumpSpeed == b.WetJumpSpeed
            && a.SwimJumpTicks == b.SwimJumpTicks && a.SwimJumpSpeed == b.SwimJumpSpeed
            && a.SwimRunSpeed == b.SwimRunSpeed && a.SwimRunAccel == b.SwimRunAccel
            && a.DashSpeed == b.DashSpeed && a.DashCap == b.DashCap && a.DashDecay == b.DashDecay && a.DashDecay2 == b.DashDecay2 && a.DashCooldown == b.DashCooldown
            && a.BeeFlyTicks == b.BeeFlyTicks && a.BeeAccel == b.BeeAccel && a.BeeRiseCap == b.BeeRiseCap && a.BeeFallCap == b.BeeFallCap
            && a.BeeRun == b.BeeRun && a.BeeJumpSpeed == b.BeeJumpSpeed && a.BeeJumpTicks == b.BeeJumpTicks && a.BeeHeightPx == b.BeeHeightPx;

        int KeyOf(int dx, int dy)
        {
            if (dx < -_maxDx || dx > _maxDx || dy < _minDy || dy > _maxDy) return -1;
            return (dy - _minDy) * _keyCols + dx + _maxDx;
        }

        // 原版 Player.WingMovement 的竖直部分(gravDir=1,没按上下悬停):飞行这帧不加重力
        float WingStep(float vy)
        {
            var p = _profile;
            vy -= p.WingAscent;
            if (vy > 0f) vy -= p.WingFallBrake;
            else if (vy > -p.JumpSpeed * p.WingSlowRiseFrac) vy -= p.WingSlowRise;
            float cap = -p.JumpSpeed * p.WingMaxRiseMult;
            return vy < cap ? cap : vy;
        }

        // 逆风助跑(11-14 Test2 沙尘暴实测):按着方向键时风每帧推回 min(0.072, 0.8|w|),地上加速 0.084 只剩 0.018,
        // 4 格助跑起跳 1.5px/帧,模型按无风算的 3,跳坑掉下去。顺风没加成(原版只推到 w 为止)
        // 【过了跑速接着加】(11-23):有冲刺速度(靴子/坐骑)时原版地上过了跑速还按 0.2×加速度加到 accRunSpeed,
        // 执行层助跑不再压在跑速(以前 JumpExec.SteerCapped 到跑速就松一帧),模型照实算:先按加速度到跑速,剩下的路按 0.2 倍加
        float RunUpSpeed(int tiles, int steer = 0)
        {
            float a = RunAccelToward(steer), m = _profile.MaxRunSpeed, d = NavUnits.TilePx * tiles;
            float v = MathF.Min(m, MathF.Sqrt(2f * a * d));
            float a2 = SprintAccelToward(steer), d1 = m * m / (2f * a);
            if (v < m || a2 <= 0f || _profile.GroundSpeed <= m || d <= d1) return v;
            return MathF.Min(_profile.GroundSpeed, MathF.Sqrt(m * m + 2f * a2 * (d - d1)));
        }

        float RunAccelToward(int steer)
        {
            float a = _profile.RunAcceleration;
            if (_profile.Wind != 0f && steer != 0 && MathF.Sign(_profile.Wind) == -steer)
                a -= MathF.Min(0.072f, MathF.Abs(_profile.Wind) * 0.8f);
            return MathF.Max(0.004f, a);
        }

        // 跑速以上(accRunSpeed 分支)的加速度,逆风照扣;扣完不剩就是加不上去
        float SprintAccelToward(int steer)
        {
            float a = _profile.RunAcceleration * 0.2f;
            if (_profile.Wind != 0f && steer != 0 && MathF.Sign(_profile.Wind) == -steer)
                a -= MathF.Min(0.072f, MathF.Abs(_profile.Wind) * 0.8f);
            return a;
        }

        // 助跑要先走回去,再加速冲回起跳点
        int RunUpTicks(int tiles, float speed, int steer = 0)
        {
            if (tiles == 0) return 0;
            float back = tiles * NavUnits.TilePx / _profile.MaxRunSpeed, m = _profile.MaxRunSpeed;
            if (speed <= m + 1e-4f) return (int)MathF.Ceiling(back + speed / RunAccelToward(steer));
            return (int)MathF.Ceiling(back + m / RunAccelToward(steer) + (speed - m) / MathF.Max(1e-3f, SprintAccelToward(steer)));
        }

        void BuildFallTicks()
        {
            float y = 0f, v = 0f;
            int t = 0;
            for (int rows = 1; rows <= FallTableRows; rows++)
            {
                while (y < rows * NavUnits.TilePx)
                {
                    v = MathF.Min(v + _profile.Gravity, _profile.MaxFallSpeed);
                    y += v;
                    t++;
                }
                _fallTicks[rows] = t;
            }
        }

        // 一条轨迹上每条向下穿过的格线都是一个可能的落点
        void Trace(List<JumpPrim>[] found, int hold, int steer, int steerDelay, int steerTicks, float startSpeed, int runUp,
            int reflapAt = 0, int reflapHold = 0, int flapOn = 0, int flapOff = 0, int flapUntil = 0, int dashAt = 0)
        {
            _dashAt = steer != 0 ? dashAt : 0; _dashing = false; _dashEnd = 0;
            var body = new BodyTrace(_profile);
            float left = body.AlignedLeft, bottom = _startDrop;
            float vx = steer * startSpeed, vy = 0f;
            float highest = 0f;
            int holdTicks = Math.Min(hold, _profile.JumpHeightTicks);
            // 飞行表:JumpHeightTicks 之后还按着跳、还有飞行时间的帧是翅膀飞行(原版要 jump==0、按着跳、vy≠0、还有飞行时间);
            // 飞行时间用完还按着、在往下落就滑翔。松手期间飞行时间不扣,再按接着飞(复飞)
            int wingLeft = _flight ? _profile.WingTimeMax : 0;
            int lastHeld = Math.Max(hold, reflapAt > 0 ? reflapAt + reflapHold : 0);
            int maxTicks = _flight ? Math.Min(lastHeld + FlightTailTicks, MaxGlideSimTicks + _profile.WingTimeMax + FlightTailTicks) : MaxFlightTicks;
            if (_ctl != null) maxTicks = _captureTick;
            var passFloor = new List<TileOffset>();
            body.Add(left, MathF.Min(bottom, 0f));   // 脚陷着的那格本来就站得住,不算扫过

            // 二段跳/飞毯(没翅膀的飞行表,见 BuildBoosts)。原版 JumpMovement:二段跳要新按下(上一帧没按)、跳跃计数 0,
            // 按下那帧 vy=-jumpSpeed、计数=二段跳帧数,之后按着每帧 vy=-jumpSpeed、计数减一,松手清零。
            // CarpetMovement:计数 0、二段跳用完、在空中、按着跳 → 第一次给 300 帧,每帧 vy>-重力 时 vy=-(重力+1e-6)(随后加重力几乎为 0);
            // 生效后下一帧起横向加速 ×1.25、跑速上限 ×1.5
            bool boost = _flight && !_profile.HasWings;
            bool extraAvail = boost && _profile.ExtraJumpTicks > 0, carpetAvail = boost && _profile.HasCarpet;
            int extraLeft = 0, carpetLeft = 0;
            bool prevHeld = false, carpetOn = false;

            for (int t = 1; t <= maxTicks; t++)
            {
                bool scripted = _ctl != null && t <= _ctl.Length;
                vx = StepAir(vx, scripted ? CtlSteer(_ctl[t - 1]) : _ctl != null ? 0 : t > steerDelay && t <= steerDelay + steerTicks ? steer : 0, carpetOn);
                if (_dashAt > 0)
                {
                    // 起冲那帧原版查身前 2px 的头、腰两格,是实心就只冲一半速度:把碰撞箱往前挪 2px 记进扫过的格,有东西就当挡
                    if (t == _dashAt) body.Add(left + 2f * steer, vy < 0f ? MathF.Min(bottom, 0f) : bottom);
                    vx = DashStep(t, _dashAt, steer, vx, ref _dashing, ref _dashEnd, DashRunAir);
                }
                bool held = _ctl != null ? scripted && (_ctl[t - 1] & CtlJump) != 0 : Held(t, hold, reflapAt, reflapHold, flapOn, flapOff, flapUntil);
                bool carpetNow = false;

                // 原版每帧的顺序是写跳跃速度、加重力、移动,重力在按住跳的帧也算,所以上升净速度是
                // JumpSpeed - Gravity。顺序和 Perception/PhysicsSimulator.Step 一致,那份对过 jump-trace
                if (t <= holdTicks) vy = -_profile.JumpSpeed;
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
                // 飞行帧原版跳过整段重力(Player.Update 里 wingsLogic 飞行分支直接跳到下落封顶)。
                // 第一帧飞行时跳跃计数还剩最后 1:JumpMovement 先把 vy 写成 -jumpSpeed、计数减到 0,同一帧接上翅膀
                // (11-07 测试存档逐帧实测:第 16 帧 vy 从 -4.61 变 -5.11,之后每帧 -0.1)。复飞那一按跳跃计数已是 0,直接接翅膀
                if (_flight && held && t > holdTicks && wingLeft > 0)
                {
                    if (t == holdTicks + 1) vy = -_profile.JumpSpeed;
                    vy = WingStep(vy);
                    wingLeft--;
                }
                else if (_flight && _profile.HasWings && held && t > holdTicks && vy > 0f)
                    vy = MathF.Min(vy + _profile.Gravity * GlideMult, _profile.MaxFallSpeed * GlideMult);
                else vy = MathF.Min(vy + _profile.Gravity, _profile.MaxFallSpeed);

                float previous = bottom;
                left += vx;
                _track?.Add(left);
                // 【横向先判】:挪到新列的那一下脚还在上一帧的高度。只查两轴都移完的位置,
                // 擦着台子角上去的弧线会被当成畅通(1103 地牢那一跳离 (5980,736) 的角只差 1.8px,
                // 模拟里横着撞停;实机是起跳点偏右 1.5px 才侥幸过去)
                body.Add(left, vy < 0f ? MathF.Min(previous, 0f) : previous);
                bottom += vy;
                highest = MathF.Min(highest, bottom);

                if (vy > 0f)
                {
                    int firstRow = FloorDiv(previous) + 1;
                    int lastRow = FloorDiv(bottom);
                    for (int row = firstRow; row <= lastRow; row++)
                    {
                        if (_ctl == null && row > _maxDy) return;
                        if (_ctl != null || row >= _minDy)
                            Land(found, body, passFloor, left, row, vx, t, highest, hold, steer, steerDelay, steerTicks, startSpeed, runUp, reflapAt, reflapHold, flapOn, flapOff, flapUntil, vy);
                        foreach (int col in body.ColsAt(left))
                            passFloor.Add(new TileOffset((short)col, (short)(row + 1)));
                    }
                }
                body.Add(left, vy < 0f ? MathF.Min(bottom, 0f) : bottom);
            }
        }

        // 【骑蜂飞】(11-16,NavProfile.HasBee)。原版 Mount.Hover(usesHover 坐骑,蜜蜂 5 号)每帧:
        //   在空中(第 2 帧起)不加重力;按跳:上限 up=-BeeRiseCap,vy -= a;按下:vy += a,下限 dn=BeeFallCap;否则 up=dn=-0.001;
        //   再往 [up,dn] 收:vy<up 就 +a(差不到 a 直接等于 up),vy>dn 就 -a。起跳那帧还在地上:JumpMovement 写 -jumpSpeed 再加重力;
        //   跳跃计数 BeeJumpTicks 帧内按着跳每帧先写 -jumpSpeed。Test2 实测:-3.64、-4.16×10、之后每帧 -0.16 到 -7.5(有点累)
        float BeeStep(int t, bool held, bool down, float vy)
        {
            var p = _profile;
            float a = p.BeeAccel;
            if (held && t <= p.BeeJumpTicks + 1) vy = -p.BeeJumpSpeed;
            if (t <= 1) return MathF.Min(vy + p.Gravity, p.MaxFallSpeed);
            float up = -0.001f, dn = -0.001f;
            if (held) { up = -p.BeeRiseCap; vy -= a; }
            else if (down) { vy += a; dn = p.BeeFallCap; }
            if (vy < up) vy = up - vy < a ? up : vy + a;
            else if (vy > dn) vy = vy - dn < a ? dn : vy - a;
            return vy;
        }

        // 骑蜂空中横向:跑速上限 BeeRun(原版飞着 runSpeed+4),加速 BeeAccel,过了上限按空气阻力减
        float BeeAir(float vx, int steer)
        {
            float a = _profile.BeeAccel, top = _profile.BeeRun;
            if (steer != 0 && vx * steer < top)
            {
                if (vx * steer < -GroundSlowdown) vx += steer * GroundSlowdown;
                return vx + steer * a;
            }
            if (MathF.Abs(vx) <= AirSlowdown) return 0f;
            return vx - MathF.Sign(vx) * AirSlowdown;
        }

        bool _beeTrace;
        int _beeCoast;
        static readonly int[] BeeHolds = { 6, 12, 20, 30, 42, 56, 72, 90, 115, 145, 180 };
        static readonly int[] BeeCoasts = { 0, 15, 35, 60 };
        static readonly int[] BeeSteerDelays = { 0, 25, 60 };
        static readonly int[] BeeNudges = { 15, 30, 60 };

        void BuildBee(List<JumpPrim>[] found)
        {
            foreach (int hold in BeeHolds)
                foreach (int coast in BeeCoasts)
                {
                    TraceBee(found, hold, coast, 0, 0, 0);
                    foreach (int steer in new[] { -1, 1 })
                    {
                        foreach (int delay in BeeSteerDelays) TraceBee(found, hold, coast, steer, delay, FullSteer);
                        foreach (int nudge in BeeNudges) TraceBee(found, hold, coast, steer, 0, nudge);
                    }
                }
        }

        // 按住跳 hold 帧 → 什么都不按 coast 帧 → 一直按下到落地。只用飞行时间以内的(之后越飞越累,模型不算)
        void TraceBee(List<JumpPrim>[] found, int hold, int coast, int steer, int steerDelay, int steerTicks)
        {
            _dashAt = 0; _dashing = false; _dashEnd = 0;
            _beeTrace = true; _beeCoast = coast;
            try
            {
                var body = new BodyTrace(_profile with { HeightPx = _profile.BeeHeightPx });
                float left = body.AlignedLeft, bottom = _startDrop;
                float vx = 0f, vy = 0f, highest = 0f;
                int maxTicks = Math.Min(_profile.BeeFlyTicks - 10, 300);
                // 按着下也会被平台接住(11-16 联机刷怪场实测:原版要下落快于 1 才穿平台,骑蜂刚开始降那几帧慢),和普通下落一样记 PassFloor
                var passFloor = new List<TileOffset>();
                body.Add(left, MathF.Min(bottom, 0f));
                for (int t = 1; t <= maxTicks; t++)
                {
                    vx = BeeAir(vx, t > steerDelay && t <= steerDelay + steerTicks ? steer : 0);
                    bool held = t <= hold, down = t > hold + coast;
                    vy = BeeStep(t, held, down, vy);
                    float previous = bottom;
                    left += vx;
                    body.Add(left, vy < 0f ? MathF.Min(previous, 0f) : previous);
                    bottom += vy;
                    highest = MathF.Min(highest, bottom);
                    if (vy > 0f)
                    {
                        int firstRow = FloorDiv(previous) + 1, lastRow = FloorDiv(bottom);
                        for (int row = firstRow; row <= lastRow; row++)
                        {
                            if (row > _maxDy) return;
                            if (row >= _minDy)
                                Land(found, body, passFloor, left, row, vx, t, highest, hold, steer, steerDelay, steerTicks, 0f, 0);
                            foreach (int col in body.ColsAt(left))
                                passFloor.Add(new TileOffset((short)col, (short)(row + 1)));
                        }
                    }
                    body.Add(left, vy < 0f ? MathF.Min(bottom, 0f) : bottom);
                }
            }
            finally { _beeTrace = false; _beeCoast = 0; }
        }

        void Land(List<JumpPrim>[] found, BodyTrace flight, List<TileOffset> passFloor, float left, int row, float vx,
            int ticks, float highest, int hold, int steer, int steerDelay, int steerTicks, float startSpeed, int runUp,
            int reflapAt = 0, int reflapHold = 0, int flapOn = 0, int flapOff = 0, int flapUntil = 0, float landVy = 0f)
        {
            float landBottom = row * NavUnits.TilePx;
            // 落地那帧 vy(真实速度;水下表是缩放过的位移,本来也到不了 7)够砸薄冰
            bool breaksIce = !_profile.IceSkate && !_profile.WetMotion && landVy > JumpPrim.ThinIceBreakVy;
            // 落地后反向按键刹车。少了这段,高速经过一格和停在一格就分不开了
            var tail = new List<float>(16) { left };
            float x = left, v = vx;
            int braking = 0;
            // 落地时还在冲刺:原版冲刺减速照常每帧乘,降到跑速时冲刺结束、横速钉回跑速再刹
            bool dashing = _dashing;
            int dashEnd = _dashEnd;
            while (MathF.Abs(v) > 0.01f || dashing)
            {
                v = StepBrake(v);
                if (dashing)
                {
                    int end = 0;
                    v = DashStep(int.MaxValue, 0, 0, v, ref dashing, ref end, DashRunGround);
                    if (!dashing) dashEnd = ticks + braking + 1;
                }
                x += v;
                braking++;
                tail.Add(x);
            }

            int dx = RoundToCol(x, flight.AlignedLeft);
            if (_ctl != null && (ticks != _captureTick || row != _captureRow)) return;
            int key = _ctl != null ? -1 : KeyOf(dx, row);
            if (_ctl == null && key < 0 || (dx == 0 && row == 0)) return;

            float aligned = flight.AlignedLeft + dx * NavUnits.TilePx;
            tail.Add(aligned);
            int alignTicks = (int)MathF.Ceiling(MathF.Abs(aligned - x) / _profile.MaxRunSpeed);
            int total = RunUpTicks(runUp, startSpeed, steer) + ticks + braking + alignTicks;
            // 冲刺原语:算到冷却好(下一条冲刺边起跳前执行层会等),免得规划连着冲刺、实际冲不出来
            if (_dashAt > 0 && _ctl == null) total = Math.Max(total, RunUpTicks(runUp, startSpeed, steer) + dashEnd + _profile.DashCooldown);
            if (_beeTrace) total += JumpPrim.BeeMountTicks;

            if (_ctl != null)
            {
                var (fc, lc) = flight.FirmColsAt(left);
                var (fcl, lcl) = flight.FirmColsAt(left - JumpPrim.LandMarginPx);
                var (fcr, lcr) = flight.FirmColsAt(left + JumpPrim.LandMarginPx);
                _captured = new JumpPrim
                {
                    Dx = dx, Dy = row, LandDx = RoundToCol(left, flight.AlignedLeft), StartDropPx = _startDrop, LandLeft = left,
                    LandMinCol = fc, LandMaxCol = lc, BodyCols = _profile.BodyCols, BodyRows = _profile.BodyRows,
                    LandVx = vx, LandMinColL = fcl, LandMaxColL = lcl, LandMinColR = fcr, LandMaxColR = lcr,
                    HoldTicks = hold, FastAir = true, Steer = Math.Sign(dx), Controls = _ctl, Swim = _captureSwim, TrackLeft = _track?.ToArray(), BreaksIce = breaksIce,
                    Ticks = ticks + braking + alignTicks, ApexRow = (int)MathF.Ceiling(highest / NavUnits.TilePx),
                    Swept = flight.WithTail(tail, landBottom), PassFloor = passFloor.ToArray(),
                    Bumps = _bumps is { Count: > 0 } ? _bumps.ToArray() : null
                };
                return;
            }
            // 这个落点已经攒够更快的候选,这条用不上,不必拷轨迹
            var list = found[key] ??= new List<JumpPrim>();
            int cap = _flight ? CandidatesPerKey : int.MaxValue;   // 普通表照旧全留,结果和以前一样
            int apex = (int)MathF.Ceiling(highest / NavUnits.TilePx);
            // 飞行表另外给每个落点留一条升得最低的(同样低取快的):最快的几条都是高弧线,洞顶低时全被挡(11-09 丛林空洞)
            var low = _flight ? _lowest[key] : null;
            bool lowest = _flight && (low == null || apex > low.ApexRow || apex == low.ApexRow && total < low.Ticks);
            if (!lowest && list.Count >= cap && list[list.Count - 1].Ticks <= total) return;

            var (firstCol, lastCol) = flight.FirmColsAt(left);
            // 往滑的方向多留 SlideMarginPx:执行时起跳/松键差一两帧,落地位置和横速差 5px、0.2(12-01 孤柱实测)
            var (slideFirst, slideLast) = flight.FirmColsAt(x + MathF.Sign(vx) * JumpPrim.SlideMarginPx);
            // 冰上刹车(见 JumpPrim.IceDx):每帧减 runSlowdown×0.1 + runAcceleration×0.7
            float iceX = left, iceV = vx, iceBrake = GroundSlowdown * 0.1f + _profile.RunAcceleration * 0.7f;
            int iceTicks = 0;
            while (MathF.Abs(iceV) > 0.01f) { iceV = MathF.Abs(iceV) <= iceBrake ? 0f : iceV - MathF.Sign(iceV) * iceBrake; iceX += iceV; iceTicks++; }
            // 走回对齐位:冰上起步加速 ×0.7、停下又要反向刹,按跑速一半估
            float iceAligned = flight.AlignedLeft + RoundToCol(iceX, flight.AlignedLeft) * NavUnits.TilePx;
            int iceExtra = Math.Max(0, iceTicks + (int)MathF.Ceiling(MathF.Abs(iceAligned - iceX) / MathF.Max(0.5f, _profile.MaxRunSpeed * 0.5f)) - braking - alignTicks);
            var (iceFirst, iceLast) = flight.FirmColsAt(iceX + MathF.Sign(vx) * JumpPrim.SlideMarginPx);
            var (firstL, lastL) = flight.FirmColsAt(left - JumpPrim.LandMarginPx);
            var (firstR, lastR) = flight.FirmColsAt(left + JumpPrim.LandMarginPx);
            var prim = new JumpPrim
            {
                LandVx = vx,
                LandMinColL = firstL,
                LandMaxColL = lastL,
                LandMinColR = firstR,
                LandMaxColR = lastR,
                Dx = dx,
                Dy = row,
                LandDx = RoundToCol(left, flight.AlignedLeft),
                StartDropPx = _startDrop,
                LandLeft = left,
                LandMinCol = firstCol,
                LandMaxCol = lastCol,
                SlideMinCol = slideFirst,
                SlideMaxCol = slideLast,
                LandCenterCol = (int)MathF.Floor((left + _profile.WidthPx / 2f) / NavUnits.TilePx),
                IceDx = RoundToCol(iceX, flight.AlignedLeft),
                IceMinCol = iceFirst,
                IceMaxCol = iceLast,
                IceExtraTicks = iceExtra,
                BodyCols = _profile.BodyCols,
                BodyRows = _profile.BodyRows,
                HoldTicks = hold,
                ReflapAt = reflapAt,
                ReflapHold = reflapHold,
                FlapOn = flapOn,
                FlapOff = flapOff,
                FlapUntil = flapUntil,
                FastAir = _flight,
                Underwater = _profile.WetMotion,
                BreaksIce = breaksIce,
                Swim = _profile.WetMotion,
                DashAt = _dashAt,
                DashEnd = dashEnd,
                Bee = _beeTrace,
                BeeCoast = _beeCoast,
                Steer = steer,
                SteerDelay = steerDelay,
                SteerTicks = Math.Min(steerTicks, ticks),
                StartSpeed = startSpeed,
                RunUpTiles = runUp,
                Carry = CarrySpeed > 0f,
                Ticks = total,
                ApexRow = apex,
                Swept = flight.WithTail(tail, landBottom),
                PassFloor = passFloor.ToArray()
            };

            if (lowest) _lowest[key] = prim;
            if (list.Count >= cap && list[list.Count - 1].Ticks <= total) return;
            // 按耗时(同耗时按扫过格数)有序插入,只留最快的 CandidatesPerKey 条
            int at = list.Count;
            while (at > 0 && Faster(prim, list[at - 1])) at--;
            list.Insert(at, prim);
            if (list.Count > cap) list.RemoveAt(list.Count - 1);
        }

        static bool Faster(JumpPrim a, JumpPrim b) =>
            a.Ticks != b.Ticks ? a.Ticks < b.Ticks : a.Swept.Length < b.Swept.Length;

        // 每个 (Dx,Dy) 留耗时最短、扫过格子各不相同的几条:最快那条被挡时还有别的弧线可选
        void Keep(List<JumpPrim>[] found)
        {
            for (int key = 0; key < found.Length; key++)
            {
                if (found[key] == null || found[key].Count == 0) continue;

                var kept = new List<JumpPrim>(MaxPrimsPerKey);
                var shapes = new List<(long Hash, HashSet<TileOffset> Set)>(MaxPrimsPerKey);
                foreach (var prim in found[key])
                {
                    // 先比不看顺序的哈希,撞上了才逐格比
                    long hash = ShapeHash(prim.Swept);
                    bool same = false;
                    foreach (var s in shapes)
                        if (s.Hash == hash && s.Set.Count == prim.Swept.Length && s.Set.SetEquals(prim.Swept)) { same = true; break; }
                    if (same) continue;
                    kept.Add(prim);
                    shapes.Add((hash, new HashSet<TileOffset>(prim.Swept)));
                    if (kept.Count == MaxPrimsPerKey) break;
                }
                if (_flight && _lowest[key] is { } lowPrim && !kept.Contains(lowPrim) && kept.TrueForAll(k => k.ApexRow < lowPrim.ApexRow))
                    kept.Add(lowPrim);
                _byKey[key] = kept.ToArray();
                _keys.Add((kept[0].Dx, kept[0].Dy));
                PrimCount += kept.Count;
                if (kept[0].Dy < 0)
                    MinTicksPerRowUp = MathF.Min(MinTicksPerRowUp, kept[0].Ticks / (float)-kept[0].Dy);
            }
        }

        static long ShapeHash(TileOffset[] cells)
        {
            long sum = cells.Length;
            foreach (var c in cells) sum += (c.X * 73856093L) ^ (c.Y * 19349663L);
            return sum;
        }

        // 原版是一条 else-if 链:按着键且没到上限才加速,到了上限就走空气阻力,所以巡航在上限附近锯齿,不是钳死。
        // 过了跑速、没到 accRunSpeed 时按着方向走 accRunSpeed 分支(下面);执行层 11-23 起不再到跑速就松键(以前 JumpExec.SteerCapped)
        // carpet:飞毯生效中(原版 carpetFrame≠-1 时 runAcceleration ×1.25、maxRunSpeed ×1.5)
        float StepAir(float vx, int steer, bool carpet = false) => AirWind(StepAirCalm(vx, steer, carpet), steer);

        float StepAirCalm(float vx, int steer, bool carpet)
        {
            float maxRun = carpet ? _profile.MaxRunSpeed * 1.5f : _profile.MaxRunSpeed;
            float accel = carpet ? AirAccel * 1.25f : AirAccel;
            if (steer != 0 && vx * steer < maxRun)
            {
                if (vx * steer < -GroundSlowdown) vx += steer * GroundSlowdown;
                return vx + steer * accel;
            }
            // 过了跑速、没到 accRunSpeed、按着方向:走原版 accRunSpeed 分支(1.4.5.8 Player.HorizontalMovement 源码核对 11-23)。
            //   有翅膀(11-09 飞行表起):每帧 0.2 倍加速度再加 0.2 倍,到 AirTopSpeed(翅膀把 accRunSpeed 抬过)。
            //   没翅膀:分支里要 velocity.Y==0 才加速,空中什么都不做 —— 横速原样保持,不走下面的空气阻力。
            //   靴子/疾旋鼬冲刺速度起跳、一直按着方向,整段空中都是这个速度(11-23 前模型按空气阻力算,执行层只好把速度压在跑速)
            if (steer != 0 && vx * steer < AccRunTop)
                return _profile.HasWings ? vx + steer * AirAccel * 0.4f : vx;
            if (MathF.Abs(vx) <= AirSlowdown) return 0f;
            return vx - MathF.Sign(vx) * AirSlowdown;
        }

        // 原版 accRunSpeed:靴子/坐骑冲刺速度和跑速取大;带翅膀时 WingAirLogicTweaks 再和翅膀的值取大
        float AccRunTop => _profile.HasWings ? AirTopSpeed : MathF.Max(_profile.MaxRunSpeed, _profile.SprintSpeed);

        // 强风推一帧(空中)。原版 HorizontalMovement 末尾(IL 核对),见 NavProfile.Wind
        float AirWind(float vx, int steer) => ApplyWind(vx, _profile.Wind, airborne: true, pressing: steer != 0);

        public static float ApplyWind(float vx, float wind, bool airborne, bool pressing)
        {
            if (wind == 0f) return vx;
            float w = airborne ? wind * 1.5f : wind;
            if (pressing) w = Math.Clamp(w * 0.8f, -0.072f, 0.072f);
            if (w < 0f && vx > w) { vx += w; if (vx < w) vx = w; }
            else if (w > 0f && vx < w) { vx += w; if (vx > w) vx = w; }
            return vx;
        }

        // 【冲刺一帧】(原版 DashMovement,在 HorizontalMovement 之后)。t == dashAt 起冲;之后按 NavProfile 的两段减速,
        // 降到 run 以下冲刺结束,横速钉到 ±run(原版取 max(accRunSpeed, maxRunSpeed),空中有翅膀时 accRunSpeed 已被翅膀抬过)
        float DashStep(int t, int dashAt, int dir, float vx, ref bool dashing, ref int dashEnd, float run)
        {
            if (dashAt > 0 && t == dashAt) { dashing = true; return dir * _profile.DashSpeed; }
            if (!dashing) return vx;
            float a = MathF.Abs(vx);
            if (a > _profile.DashCap) return vx * _profile.DashDecay;
            if (a > run) return vx * _profile.DashDecay2;
            dashing = false; dashEnd = t;
            return vx > 0f ? run : vx < 0f ? -run : 0f;
        }
        float DashRunAir => _profile.HasWings ? AirTopSpeed : MathF.Max(_profile.MaxRunSpeed, _profile.SprintSpeed);
        float DashRunGround => MathF.Max(_profile.MaxRunSpeed, _profile.SprintSpeed);
        int _dashAt, _dashEnd;
        bool _dashing;

        // 冲刺原语(11-16 主播:"克苏鲁盾冲刺做成寻路的一种边,空中也能冲")。放在飞行表里(普通跳够不着的远落点才查,见 EdgeGen.Flights):
        // 跳 h 帧、一直按方向,第 at 帧冲刺;按到落地,或冲刺那帧之后就松方向。助跑 0/4 格
        static readonly int[] DashHolds = { 1, 5, 9, 15 };
        static readonly int[] DashAts = { 1, 3, 6, 10, 15, 20, 28 };

        void BuildDashes(List<JumpPrim>[] found)
        {
            var holds = new SortedSet<int>();
            foreach (int h in DashHolds) holds.Add(Math.Min(h, _profile.JumpHeightTicks));
            foreach (int hold in holds)
                foreach (int steer in new[] { -1, 1 })
                    foreach (int runUp in new[] { 0, 4 })
                        foreach (int at in DashAts)
                        {
                            Trace(found, hold, steer, 0, FullSteer, RunUpSpeed(runUp, steer), runUp, dashAt: at);
                            Trace(found, hold, steer, 0, at, RunUpSpeed(runUp, steer), runUp, dashAt: at);
                        }
        }

        float StepBrake(float vx)
        {
            float slow = GroundSlowdown + _profile.RunAcceleration;
            return MathF.Abs(vx) <= slow ? 0f : vx - MathF.Sign(vx) * slow;
        }

        static int FloorDiv(float px) => (int)MathF.Floor(px / NavUnits.TilePx);

        static int RoundToCol(float left, float alignedLeft) =>
            (int)MathF.Round((left - alignedLeft) / NavUnits.TilePx, MidpointRounding.AwayFromZero);

        // 轨迹经过的身体格,去重并保持时间顺序。坐标以起跳姿态的左列、脚所在行为原点
        sealed class BodyTrace
        {
            readonly NavProfile _profile;
            readonly List<TileOffset> _cells;
            readonly HashSet<TileOffset> _seen;

            public float AlignedLeft { get; }

            public BodyTrace(NavProfile profile) : this(profile, new List<TileOffset>(), new HashSet<TileOffset>()) { }

            BodyTrace(NavProfile profile, List<TileOffset> cells, HashSet<TileOffset> seen)
            {
                _profile = profile;
                _cells = cells;
                _seen = seen;
                AlignedLeft = (profile.BodyCols * NavUnits.TilePx - profile.WidthPx) / 2f;
            }

            // bottom = 0 表示脚踩在起跳行下沿。起跳行的格占 [-16,0) 像素,所以行号要减一格换算
            public void Add(float left, float bottom)
            {
                var rect = TileRect.Covering(new PxBox(left, bottom - _profile.HeightPx, _profile.WidthPx, _profile.HeightPx));
                for (int y = rect.MinY; y <= rect.MaxY; y++)
                    for (int x = rect.MinX; x <= rect.MaxX; x++)
                    {
                        var cell = new TileOffset((short)x, (short)(y + 1));
                        if (_seen.Add(cell)) _cells.Add(cell);
                    }
            }

            // 到此为止的轨迹再接上落地那一行的几个位置(落地、刹车、对齐),去重后按时间顺序给出。
            // 不改这条轨迹本身:后面更低的落点还要接着用。以前每个落点整份拷一遍哈希集,飞行表几百条长轨迹拷不起
            public TileOffset[] WithTail(List<float> lefts, float bottom)
            {
                var cells = new List<TileOffset>(_cells.Count + 8);
                cells.AddRange(_cells);
                HashSet<TileOffset> extra = null;
                foreach (float left in lefts)
                {
                    var rect = TileRect.Covering(new PxBox(left, bottom - _profile.HeightPx, _profile.WidthPx, _profile.HeightPx));
                    for (int y = rect.MinY; y <= rect.MaxY; y++)
                        for (int x = rect.MinX; x <= rect.MaxX; x++)
                        {
                            var cell = new TileOffset((short)x, (short)(y + 1));
                            if (_seen.Contains(cell)) continue;
                            if ((extra ??= new HashSet<TileOffset>()).Add(cell)) cells.Add(cell);
                        }
                }
                return cells.ToArray();
            }

            public int[] ColsAt(float left)
            {
                int first = (int)MathF.Floor(left / NavUnits.TilePx);
                int last = (int)MathF.Ceiling((left + _profile.WidthPx) / NavUnits.TilePx) - 1;
                var cols = new int[last - first + 1];
                for (int i = 0; i < cols.Length; i++) cols[i] = first + i;
                return cols;
            }

            public (int First, int Last) FirmColsAt(float left) => (
                (int)MathF.Floor((left + FirmPx) / NavUnits.TilePx),
                (int)MathF.Ceiling((left + _profile.WidthPx - FirmPx) / NavUnits.TilePx) - 1);

            public TileOffset[] ToArray() => _cells.ToArray();
        }
    }
}
