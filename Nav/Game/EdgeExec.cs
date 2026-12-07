using System;
using System.Collections.Generic;
using System.Linq;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 边的执行逻辑。这里只回答“这一 tick 该按什么键”,不碰 Terraria,所以能离线测。
    // 读真实玩家、写控制键是 NavRunner 的事。
    // 模型不保证和游戏分毫不差,所以每条边都按真实状态验收,对不上就交回去重规划。

    public enum ExecStatus : byte { Running, Done, Failed, NotSupported }

    public struct ExecKeys
    {
        public bool Left, Right, Jump, Down, Up;

        // 这一 tick 要把 PlaceItem 放到哪格。拿着绳对着已有的绳点,原版会接到这条绳的下端
        public TilePos? Place;
        public int PlaceItem;

        // 这一 tick 要挖哪格。树要用斧子,别的用镐
        public TilePos? Mine;
        public bool MineWithAxe;

        // 钩爪键和这一 tick 的瞄准点(世界像素)。只有钩爪边会按
        public bool Hook;
        public float HookX, HookY;

        // 这一 tick 往哪边冲刺(克苏鲁之盾这类,1 右 -1 左,0 不冲)。NavRunner 交给 DashGuard.Request 替原版"双击"
        public int Dash;

        // 这一 tick 上/下坐骑栏的坐骑(原版 QuickMount,骑着就下来)。只有骑蜂边用
        public bool Mount;

        public void Press(int dir)
        {
            if (dir > 0) Right = true;
            else if (dir < 0) Left = true;
        }
    }

    // 玩家这一 tick 的真实状态。Left、Bottom 是碰撞箱的像素边界,FeetRow 已经把半砖和斜坡折算成支撑行。
    // 挂绳时 Grounded 是 false,FeetRow 按抓绳那一行推算:脚的像素位置在绳上不成整行。
    // Windy 是沙尘暴里的 WindPushed:风一直推人。Hooked = 钩爪挂着(挂着时 Grounded 是 false)
    public readonly record struct BodyState(float Left, float Bottom, float Vx, float Vy, bool Grounded, bool CanJump, int FeetRow,
        bool OnRope = false, bool Windy = false, bool Hooked = false, TilePos? HookTile = null,   // HookTile:挂着时钩头中心所在格(实际挂住的格)
        bool HalfMove = false,   // 泡在水里、不是人鱼:原版每帧只走速度的一半(WaterCollision)
        float IceSlowdown = 0f,   // 站在冰上时这一刻的地面减速度(原版冰面 ×0.1);0 = 不在冰上,用 NavProfile 的
        int HookCount = 0,        // 挂住的钩头数(原版 grapCount)。多钩类连钩看它到 2 才算第二钩挂上
        bool DashReady = true,    // 冲刺冷却好了、能马上冲(DashGuard.Ready)。冲刺原语起跳前等它
        bool BeeMounted = false,  // 骑着蜜蜂坐骑
        int MountFly = -1);       // 坐骑剩余飞行时间(原版 Mount.FlyTime),没骑 -1

    // 执行时要看的世界。放成没放成以地图为准
    public interface IExecWorld
    {
        NavCell CellAt(int x, int y);
    }

    public interface IEdgeExec
    {
        // next 是路线上的下一条边,终点时为空。要不要停稳取决于它
        void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null);
        ExecStatus Tick(in BodyState body, ref ExecKeys keys);
        void Abort();

        // 0 到 1,只增不减。卡住判定就看它
        float Progress { get; }
        string Why { get; }

        // 在返工,进度涨不了但不是卡住
        bool Reworking { get; }
    }

    public static class EdgeExecs
    {
        // Walk one continuous corridor; only the end of that corridor needs a full stop.
        // 【斜坡把人抬高/压低一行】(12-01 地下寻路:家门口 (3232~3235,448) 工作台旁接着一段斜坡平台楼梯,
        // 跑过斜坡那一格人被斜面抬高一行,中途 Walk 边"脚在 448 行"的完成条件一直不成立,跑过头 26px 才判,
        // 验收没过重规划;直播 #66/#123/#124 同一处各 2~6 次,无刷怪测试稳定复现)。
        // 脚行差 1、人站着、身子底下那两行有斜块:当作在这一行(只给中途连着跑的走路边用,终点照旧严格)
        public static bool SlopeLifted(IExecWorld world, in BodyState body, int row, float widthPx)
        {
            if (world == null || !body.Grounded || Math.Abs(body.FeetRow - row) != 1) return false;
            int c0 = (int)MathF.Floor(body.Left / NavUnits.TilePx), c1 = (int)MathF.Floor((body.Left + widthPx - 0.01f) / NavUnits.TilePx);
            for (int c = c0; c <= c1; c++)
                for (int r = body.FeetRow; r <= body.FeetRow + 1; r++)
                    if (world.CellAt(c, r).Shape is TileShape.SlopeDownLeft or TileShape.SlopeDownRight) return true;
            return false;
        }

        public static TilePos? RunEnd(IReadOnlyList<NavEdge> path, int index)
        {
            var first=path[index];
            if(first.Kind is not (EdgeKind.Walk or EdgeKind.StepUp)) return null;
            int dir=Math.Sign(first.To.Tile.X-first.From.Tile.X), end=index;
            while(end+1<path.Count)
            {
                var next=path[end+1];
                if(next.Kind is not (EdgeKind.Walk or EdgeKind.StepUp)||Math.Sign(next.To.Tile.X-next.From.Tile.X)!=dir||next.From!=path[end].To)break;
                end++;
            }
            if(end+1<path.Count&&path[end+1].Kind==EdgeKind.Fall&&Math.Sign(path[end+1].To.Tile.X-path[end+1].From.Tile.X)==dir)return null;
            // 跑到头接着同方向带速起跳:不停,一路跑过去(够不够快由 WalkExec 边跑边判,见 CarryAfter)
            if(end+1<path.Count&&ExecBase.IsCarryStart(path[end+1],dir)&&path[end+1].From==path[end].To)return null;
            return path[end].To.Tile;
        }

        // 这一段连续走路的尽头接的带速起跳边(JumpPrim.Carry),没有就是 null
        public static NavEdge CarryAfter(IReadOnlyList<NavEdge> path, int index)
        {
            var first=path[index];
            if(first.Kind is not (EdgeKind.Walk or EdgeKind.StepUp)) return null;
            int dir=Math.Sign(first.To.Tile.X-first.From.Tile.X), end=index;
            while(end+1<path.Count)
            {
                var next=path[end+1];
                if(next.Kind is not (EdgeKind.Walk or EdgeKind.StepUp)||Math.Sign(next.To.Tile.X-next.From.Tile.X)!=dir||next.From!=path[end].To)break;
                end++;
            }
            return end+1<path.Count&&ExecBase.IsCarryStart(path[end+1],dir)&&path[end+1].From==path[end].To?path[end+1]:null;
        }
        // 能进路线的动作。StepUp 就是走路,游戏自己迈上去
        public static readonly IReadOnlySet<EdgeKind> Supported = new HashSet<EdgeKind>
        {
            EdgeKind.Walk, EdgeKind.StepUp, EdgeKind.Jump, EdgeKind.Fall, EdgeKind.Drop,
            EdgeKind.RopeGrab, EdgeKind.RopeClimb, EdgeKind.RopeExit, EdgeKind.RopeDown, EdgeKind.RopeUp,
            EdgeKind.Bridge, EdgeKind.PlaceJump, EdgeKind.PillarUp,
            EdgeKind.MineForward, EdgeKind.MineStairUp, EdgeKind.MineDown, EdgeKind.MineTarget, EdgeKind.MineUp,
            EdgeKind.Grapple
        };

        // 不动工具的动作。满地都是草,放开挖掘边的话每一格草都能生成一条“挖”,不花钱的那轮规划会爆炸
        public static readonly IReadOnlySet<EdgeKind> NoTools = new HashSet<EdgeKind>(
            Supported.Where(kind => kind is not (EdgeKind.MineForward or EdgeKind.MineStairUp or EdgeKind.MineDown or EdgeKind.MineTarget or EdgeKind.MineUp)));

        public static IEdgeExec For(NavEdge edge) => edge.Kind switch
        {
            EdgeKind.Walk or EdgeKind.StepUp => new WalkExec(),
            EdgeKind.Jump => new JumpExec(),
            EdgeKind.Fall => new FallExec(),
            EdgeKind.Drop => new DropExec(),
            EdgeKind.RopeGrab => edge.To.Tile.Y > edge.From.Tile.Y ? new RopeDropInExec() : new RopeGrabExec(),
            EdgeKind.RopeClimb => new RopeClimbExec(),
            EdgeKind.RopeExit => edge.Jump != null ? new JumpExec() : new RopeExitExec(),
            EdgeKind.RopeDown => new RopeDownExec(),
            EdgeKind.RopeUp => new RopeUpExec(),
            EdgeKind.Bridge or EdgeKind.PlaceJump => new PlaceThenGoExec(),
            EdgeKind.PillarUp or EdgeKind.MineUp => new PillarUpExec(),
            EdgeKind.MineForward or EdgeKind.MineStairUp or EdgeKind.MineDown or EdgeKind.MineTarget => new MineExec(),
            EdgeKind.Grapple => new GrappleExec(),
            _ => new UnsupportedExec()
        };
    }

    // 一条边的一次执行:在执行器外面加超时和卡住判定
    public sealed class EdgeStep
    {
        const int StuckTicks = 45;
        const float MinGain = 0.005f;

        // 规划耗时是从静止满速算的,真实起步和对位都更慢
        const int TimeoutFactor = 4;
        const int TimeoutSlack = 120;

        readonly IEdgeExec _exec;
        int _limit;
        float _best;
        int _idle;

        public NavEdge Edge { get; }
        public int Ticks { get; private set; }
        public string Why { get; private set; } = "";
        public float Progress => _exec.Progress;
        // 冲刺跳冲过头(JumpExec.Overshot),寻路层从这里重算
        public bool Overshot => _exec is JumpExec { Overshot: true };

        // 挂着挖按真实挂点现算过口子,落点和计划不同(GrappleExec.Adapt),寻路层从这里重算、不算失败
        public bool HangAdapted => _exec is GrappleExec { Adapted: true };

        // slowFactor:人泡在蜂蜜里/站在蜂蜜块上时调用方给 4(11-19 #20,蜂蜜里位移 ×0.25),超时跟着放宽
        public EdgeStep(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null, TilePos? runEnd = null, int slowFactor = 1, NavEdge carryAfter = null)
        {
            Edge = edge;
            _limit = edge.Ticks * TimeoutFactor * Math.Max(1, slowFactor) + TimeoutSlack;
            _exec = EdgeExecs.For(edge);
            if(_exec is WalkExec walk){walk.SetRunEnd(runEnd);walk.SetCarryAfter(carryAfter);}
            _exec.Begin(edge, next, body, profile, world);
        }

        public ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            var status = _exec.Tick(body, ref keys);
            if (status != ExecStatus.Running)
            {
                Why = _exec.Why;
                return status;
            }

            Ticks++;
            // 【冰上还在减速】(12-01 主播"冰太滑"):站在冰上横速还 > 0.3,不管哪种边(对位、落地刹车、走回)都是在滑,
            // 原版反向刹车每帧只减 0.08,横速 2 要 25 帧才停。这几帧不算卡住、也不算超时(无刷怪实测床边冰面钩爪对位 46 帧判 stuck)
            bool iceSliding = body.Grounded && body.IceSlowdown > 0f && MathF.Abs(body.Vx) > 0.3f;
            if (iceSliding) _limit++;
            if (Ticks > _limit) return Stop($"timeout ticks={Ticks} limit={_limit}");
            if (_exec.Progress >= _best + MinGain)
            {
                _best = _exec.Progress;
                _idle = 0;
            }
            else if (_exec.Reworking || iceSliding) _idle = 0;
            else if (++_idle > StuckTicks) return Stop($"stuck progress={_exec.Progress:0.00} idle={_idle}");
            return ExecStatus.Running;
        }

        public void Abort() => _exec.Abort();

        ExecStatus Stop(string why)
        {
            Why = Edge.Kind == EdgeKind.StepUp ? $"stepup_blocked: {why}" : why;
            _exec.Abort();
            return ExecStatus.Failed;
        }
    }

    // 对位用的 bang-off 控制,判据同 Actions/SettleAt:松手能滑到就松手,会冲过头才反向刹
    static class Steering
    {
        public const float Tolerance = 1.5f;

        // 【2026-11-04 改成读人身上的值】移速装备会把 runSlowdown 一起放大(实测 0.35),写死 0.2 时模型以为松手能滑很远,
        // 实际滑一半就停,对位反复过头。ExecBase.Begin 每条边开始时从 NavProfile 刷一次,空中减半(同 JumpTable)。
        // 冰面等地面摩擦不同的情况仍没算
        static float GroundSlowdown = 0.2f;
        static float AirSlowdown = 0.1f;
        public static void UseProfile(NavProfile profile)
        {
            GroundSlowdown = profile != null && profile.RunSlowdown > 0f ? profile.RunSlowdown : 0.2f;
            GroundAccel = profile != null && profile.RunAcceleration > 0f ? profile.RunAcceleration : 0.08f;
            AirSlowdown = GroundSlowdown * 0.5f;
        }
        const float StoppedVx = 0.05f;
        // 沙尘暴的风一直推人,速度归不了零,松手也停不在 1.5px 以内。风里不放宽就一直等,被判卡住
        const float WindTolerance = 5f;
        const float WindStoppedVx = 0.4f;

        static float CoastDistance(float speed,float slowdown)
        {
            int ticks=(int)MathF.Floor(speed/slowdown);
            return ticks*speed-slowdown*ticks*(ticks+1)/2f;
        }

        public static void RunToward(float target,in BodyState body,NavProfile profile,ref ExecKeys keys)
        {
            float err=target-body.Left;
            if(MathF.Abs(err)<=Tolerance&&MathF.Abs(body.Vx)<=StoppedVx)return;
            int dir=Math.Sign(err);
            if(dir==0)return;
            if(MathF.Abs(body.Vx)<=StoppedVx&&MathF.Abs(err)>Tolerance){keys.Press(dir);return;}
            if(body.Vx*dir<0){keys.Press(dir);return;}
            // 【冰上反向刹车】(11-14 主播:冰面跑过头再走回来)。冰上松手要滑 15 格(3.15px/帧、减速 0.02),
            // 只松手太早太慢;反向按的减速是 减速+加速(原版 HorizontalMovement),约 4 格停住。到刹车距离就反向按,慢下来再松手
            if(body.Grounded&&body.IceSlowdown>0f)
            {
                float iceSpeed=MathF.Abs(body.Vx);
                float brake=body.IceSlowdown+profile.RunAcceleration*0.7f;
                float stop=iceSpeed*iceSpeed/(2f*brake);
                if(MathF.Abs(err)>stop+iceSpeed+Tolerance)keys.Press(dir);
                else if(iceSpeed>IceReleaseVx)keys.Press(-dir);
                return;
            }
            float slow=MathF.Max(0.01f,profile.RunSlowdown);
            float speed=MathF.Abs(body.Vx);
            float next=speed<profile.MaxRunSpeed?speed+profile.RunAcceleration
                :speed<profile.GroundSpeed?speed+profile.RunAcceleration*0.1f:MathF.Max(0,speed-slow);
            // Leave the keys released while braking; a reverse input unnecessarily turns the sprite around.
            if(MathF.Abs(err)>next+CoastDistance(next,slow)+Tolerance)keys.Press(dir);
        }

        // 冰上反向刹到这么慢就松手,剩下的滑行不到 2px
        const float IceReleaseVx = 0.25f;
        static float GroundAccel = 0.08f;

        public static void Toward(float target, in BodyState body, ref ExecKeys keys)
        {
            float err = target - body.Left;
            bool ice = body.Grounded && body.IceSlowdown > 0f;
            float slide = body.Vx * body.Vx / (2f * (body.Grounded ? (ice ? body.IceSlowdown : GroundSlowdown) : AirSlowdown));
            if (MathF.Sign(body.Vx) == MathF.Sign(err) && slide >= MathF.Abs(err))
            {
                // 冰上:松手滑过头了,但反向刹(减速+加速)停得住的话,等到刹车距离再反向按,别太早刹停在半路
                if (ice)
                {
                    float brake = body.Vx * body.Vx / (2f * (body.IceSlowdown + GroundAccel * 0.7f));
                    if (brake >= MathF.Abs(err) - Tolerance && MathF.Abs(body.Vx) > IceReleaseVx) keys.Press(-MathF.Sign(body.Vx));
                    return;
                }
                if (slide - MathF.Abs(err) > Tolerance) keys.Press(-MathF.Sign(body.Vx));
                return;
            }
            if (MathF.Abs(err) > Tolerance) keys.Press(MathF.Sign(err));
        }

        public static bool Settled(float target, in BodyState body) =>
            body.Grounded && MathF.Abs(target - body.Left) <= (body.Windy ? WindTolerance : Tolerance)
            && MathF.Abs(body.Vx) <= (body.Windy ? WindStoppedVx : StoppedVx);

        // 绳上竖直方向同一个判据。松手后速度每 tick 乘 0.7,滑行约 2.33v,绝对值小于 0.1 归零
        const float RopeGlide = 0.7f / 0.3f;
        const float RopeStoppedVy = 0.1f;

        public static void AlongRope(float bottom, in BodyState body, ref ExecKeys keys)
        {
            float err = bottom - body.Bottom;
            if (MathF.Sign(body.Vy) == MathF.Sign(err) && MathF.Abs(body.Vy) * RopeGlide >= MathF.Abs(err)) return;
            if (MathF.Abs(err) <= Tolerance) return;
            if (err > 0f) keys.Down = true;
            else keys.Up = true;
        }

        public static bool HangingAt(float bottom, in BodyState body) =>
            body.OnRope && MathF.Abs(bottom - body.Bottom) <= Tolerance && MathF.Abs(body.Vy) <= RopeStoppedVy;
    }

    abstract class ExecBase : IEdgeExec
    {
        // 不停的时候过了这条线就算到,下一条边接手时人还在跑
        protected const float PassMargin = 4f;

        // 中途落地后交接的偏差上限,要比 NavRunner 的验收线严
        protected const float PassSlack = 12f;

        // 走到斜坡边角最低处时 Vy 也是 0,下一 tick 接着往下掉。连续停这么多 tick 才算真落错行
        const int LandedTicks = 4;

        int _offRow;

        // 悬停时脚底比这一行的格底高这么多,脱手后正好踩上同一行的地。
        // 绳尾只有 4px 余量:抓绳行滑出最后一根绳就脱手了
        const float RopeHoverPx = 2f;

        const int HopAfterTicks = 8;
        const float StoppedVx = 0.05f;
        int _standing;

        protected NavEdge Edge;
        protected NavEdge Next;
        protected NavProfile Profile;
        protected IExecWorld World;

        public float Progress { get; private set; }
        public string Why { get; private set; } = "";

        public virtual void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            Edge = edge;
            Next = next;
            Profile = profile;
            World = world;
            Steering.UseProfile(profile);   // 刹车距离按人身上的 runSlowdown 算,见 Steering
        }

        public abstract ExecStatus Tick(in BodyState body, ref ExecKeys keys);

        public virtual void Abort() { }

        protected TilePos From => Edge.From.Tile;
        protected TilePos To => Edge.To.Tile;

        // 对齐姿态的碰撞箱左边像素,和 AnchorPose.BodyBox 同一个定义
        protected float AlignedLeft(int col) =>
            col * NavUnits.TilePx + (Profile.BodyCols * NavUnits.TilePx - Profile.WidthPx) / 2f;

        protected void Advance(float progress) => Progress = MathF.Max(Progress, Math.Clamp(progress, 0f, 1f));

        public virtual bool Reworking => false;

        // 碰撞箱中心对准这一列时的左边像素。抓绳只看中心在哪一列,抓住以后游戏自己吸到绳的某一侧
        protected float HangLeft(int col) => col * NavUnits.TilePx + (NavUnits.TilePx - Profile.WidthPx) / 2f;

        protected bool CenterIn(int col, in BodyState body) => (int)(body.Left + Profile.WidthPx / 2) / NavUnits.TilePx == col;

        protected static float HoverBottom(int row) => (row + 1) * NavUnits.TilePx - RopeHoverPx;

        // 按着上键把中心挪进绳那一列。站在半砖或斜坡上时脚压进支撑格,抓绳按方块算碰撞,
        // 绳两侧都算撞墙,在地上抓不住,按了这么久还没抓住就小跳一下,在空中抓
        protected void ReachForRope(int col, in BodyState body, ref ExecKeys keys)
        {
            if (body.Grounded && MathF.Abs(body.Vx) <= StoppedVx && ++_standing > HopAfterTicks && body.CanJump)
            {
                _standing = 0;
                keys.Jump = true;
                return;
            }

            keys.Up = true;
            if (!CenterIn(col, body)) Steering.Toward(HangLeft(col), body, ref keys);
        }

        protected ExecStatus Fail(string why)
        {
            Why = why;
            return ExecStatus.Failed;
        }

        // 完成时带上的观测值,进日志用来校准
        protected void Note(string note) => Why = note;

        protected bool StaysOffRow(bool off)
        {
            _offRow = off ? _offRow + 1 : 0;
            return _offRow > LandedTicks;
        }

        // 落地后行不对时要不要放弃。只差一行、离目标不到 NearOffPx:多半是刹车滑上了旁边的半砖/斜坡/台阶(或滑下一格),
        // 先走回目标那格,最多 NearOffTicks 帧;别的照旧 LandedTicks 帧判 landed_row(11-09 测试存档丛林,主播:"几次回头")
        const float NearOffPx = 24f;
        const int NearOffTicks = 40;
        int _nearOff;
        protected bool GiveUpOffRow(in BodyState body, float target)
        {
            bool near = body.Grounded && Math.Abs(body.FeetRow - To.Y) == 1 && MathF.Abs(body.Left - target) <= NearOffPx;
            return near ? ++_nearOff > NearOffTicks : StaysOffRow(body.Grounded);
        }

        // 落到目标行之后能不能交出去:终点要停稳,中途离目标够近就行
        protected bool CanHandOver(float target, in BodyState body) =>
            Next == null ? Steering.Settled(target, body) : MathF.Abs(target - body.Left) <= PassSlack;

        // 下一条是同方向、不助跑、前 3 帧就冲刺的冲刺跳:冲刺那帧横速直接设成冲刺速度,起跳时带不带速度、往前偏一点都不影响,
        // 这条边落地不用刹停对位,往前 DashLeadPx 以内就交出去(11-22 主播:"冲锋完人物会回头直到速度归零到目标点位后再次往前走")
        public const float DashLeadPx = NavUnits.TilePx * 1.5f;
        public static bool IsMovingDashStart(NavEdge e, int dir) =>
            e != null && e.Kind == EdgeKind.Jump && e.Jump is { DashAt: > 0 and <= 3, RunUpTiles: 0 } j && j.Steer == dir && e.From.Kind != PoseKind.Rope;
        protected bool NextIsDash(int dir) => dir != 0 && IsMovingDashStart(Next, dir);

        // 【带速起跳】(11-23,JumpPrim.Carry):往 dir 跑着、过起跳点直接起跳的边
        public static bool IsCarryStart(NavEdge e, int dir) =>
            dir != 0 && e != null && e.Kind == EdgeKind.Jump && e.Jump is { Carry: true } j && j.Steer == dir && e.From.Kind == PoseKind.Ground;

        // 到起跳点比模型的起跳横速慢这么多以内还算够(空中按着方向横速不变,差 0.1 飞 30 帧少 3px,在落点余量 LandMarginPx 里)
        public const float CarryExecSlack = 0.1f;

        // 从现在按着 dir 一路跑到 carry 的起跳点,到点横速够不够(按原版地上加速推,JumpTable.RunSpeedAfter)
        protected bool CarryReachable(NavEdge carry, in BodyState body, int dir)
        {
            float dist = MathF.Max(0f, (AlignedLeft(carry.From.Tile.X) - body.Left) * dir);
            return JumpTable.RunSpeedAfter(Profile, MathF.Max(0f, body.Vx * dir), dist) >= carry.Jump.StartSpeed - CarryExecSlack;
        }

        // 下一条是同方向的带速起跳、而且跑过去够快:这条边不停,接着跑
        protected bool NextIsCarry(int dir, in BodyState body) => IsCarryStart(Next, dir) && body.Grounded && CarryReachable(Next, body, dir);

        // 下一条边接着往同方向走,这条边就不用停,否则每一格都要刹车再起步
        protected bool RunsOn(int dir) =>
            dir != 0 && Next != null
            && Next.Kind is EdgeKind.Walk or EdgeKind.StepUp or EdgeKind.Fall
            && Math.Sign(Next.To.Tile.X - Next.From.Tile.X) == dir;

        protected bool OffRoute(in BodyState body) =>
            body.Grounded && (body.FeetRow > Math.Max(From.Y, To.Y) + 1 || body.FeetRow < Math.Min(From.Y, To.Y) - 1);
    }

    // Walk 和 StepUp。迈台阶是游戏在贴墙时自动做的,这里只管按方向
    sealed class WalkExec : ExecBase
    {
        float _target, _span;
        TilePos? _runEnd;
        public void SetRunEnd(TilePos? end)=>_runEnd=end;
        // 这段走路跑到头接的带速起跳边(EdgeExecs.CarryAfter)。边跑边判到起跳点够不够快,不够就改成在起跳点停下(交给 JumpExec 判失败重规划)
        NavEdge _carryAfter;
        public void SetCarryAfter(NavEdge carry)=>_carryAfter=carry;
        int _dir;
        bool _runOn;
        bool _stepUp;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _target = AlignedLeft(To.X);
            _span = MathF.Max(1f, MathF.Abs(_target - body.Left));
            _dir = Math.Sign(To.X - From.X);
            _runOn = RunsOn(_dir);
            _stepUp = edge.Kind == EdgeKind.StepUp;
            if (_carryAfter != null && Math.Sign(_carryAfter.Jump.Steer) != _dir) _carryAfter = null;
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (OffRoute(body)) return Fail($"off_route row={body.FeetRow}");
            Advance(1f - MathF.Abs(_target - body.Left) / _span);

            // 带速起跳:照现在的速度一路跑到起跳点也不够快(被打断过、斜坡上慢了),趁还刹得住改成停在起跳点
            if (_carryAfter != null && body.Grounded && !CarryReachable(_carryAfter, body, _dir))
            {
                _runEnd = _carryAfter.From.Tile;
                _carryAfter = null;
            }
            bool runOn = _runOn || _carryAfter != null && Next == _carryAfter;

            // Vanilla needs sustained input into the ledge before it can step up.
            // Braking for the target's X while still below it can stop against the wall.
            if (_stepUp && body.FeetRow == From.Y)
            {
                keys.Press(_dir);
                return ExecStatus.Running;
            }

            if (runOn)
            {
                float margin = _stepUp ? Steering.Tolerance : PassMargin;
                if ((body.Left - _target) * _dir >= -margin && (body.FeetRow == To.Y || !_stepUp && EdgeExecs.SlopeLifted(World, body, To.Y, Profile.WidthPx)) && (!_stepUp || body.Grounded))
                    return ExecStatus.Done;
                if (_stepUp && body.FeetRow == To.Y && (body.Left - _target) * _dir < -margin)
                {
                    keys.Press(_dir);
                    return ExecStatus.Running;
                }
                if(_runEnd is {} end)Steering.RunToward(AlignedLeft(end.X),body,Profile,ref keys);
                else keys.Press(_dir);
                return ExecStatus.Running;
            }

            if (body.FeetRow == To.Y && (!_stepUp || body.Grounded) && Steering.Settled(_target, body))
                return ExecStatus.Done;
            if(_runEnd.HasValue)Steering.RunToward(_target,body,Profile,ref keys);
            else Steering.Toward(_target, body, ref keys);
            return ExecStatus.Running;
        }
    }

    // 跳跃按原语回放:先停到起跳位,然后逐 tick 按 JumpPrim 记录的键。
    // 空中不做闭环修正:贴墙跳靠的就是先直上再转向,半路改方向反而撞墙。落地后再对位。
    // 从绳上起跳不用对位,挂着就是起跳位,按跳跃键当场脱手,给的是完整的一跳
    sealed class JumpExec : ExecBase
    {
        enum Phase { Align, MountUp, RunUp, Flight, Land }

        // 这么多 tick 还在地上,就是跳跃没触发
        const int LiftoffTicks = 3;
        const float AlignShare = 0.1f;
        // 骑蜂边:骑上以后等飞行时间回满(原版落地、松着跳才 ResetFlightTime),最多等这么久;上坐骑这么多帧没骑上就重发
        const int BeeReadyWait = 8, MountRetry = 10;

        JumpPrim _prim;
        Phase _phase;
        public bool Overshot { get; private set; }
        bool _iceSlide;
        public override bool Reworking => _iceSlide;
        int _tick, _origin, _capReleases, _trackFixes;
        int _mountWait, _mountTries;
        bool _dismountSent, _platformLanding;
        float[] _track;
        float _trackWorst;
        float _launchLeft, _startLeft, _alignSpan, _target;

        // 【不再压速】(11-23)。以前跳跃表按「助跑最快到 MaxRunSpeed、空中过了跑速就按空气阻力减」算,
        // 执行层为了贴模型,穿靴子/带翅膀时速度一到跑速就松一帧(SteerCapped,日志"限速3.0(靴9.0)"),冲刺速度用不上,
        // 地表骑疾旋鼬 430 格比走路还慢(docs/CHILLET_EGG_1123.md 第六节)。现在模型照原版算(JumpTable.StepAirCalm 的
        // accRunSpeed 分支、RunUpSpeed 过跑速接着加),执行层一直按着方向;靴子/翅膀/带速起跳这类横速不止跑速的,空中按模型轨迹横向闭环
        bool FastProfile => Profile.SprintSpeed > Profile.MaxRunSpeed + 0.01f
            || Profile.HasWings && Profile.WingRunSpeed > Profile.MaxRunSpeed + 0.01f;
        float _launchVx, _launchAhead;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _capReleases = 0; _trackFixes = 0; _trackWorst = 0f; Overshot = false; _launchVx = float.NaN; _launchAhead = 0f;
            _prim = edge.Jump;
            // 横向闭环:连接器轨迹自带每帧位置;飞行表原语(FastAir)按模型现算一份。
            // 普通跳:人只能跑到跑速时不跟(短,误差小);靴子/翅膀/带速起跳(11-23 起不压速)也跟:到点横速和模型差一点,空中按轨迹刹回来。
            // 冲刺原语不跟:TrackSteer 往前推演不含冲刺减速,冲刺那十几帧会被它当成"超前"一直松键(冲刺原语短,开环够准)
            // 骑蜂原语也不跟(悬停物理和翅膀不同,TrackSteer 推演不对)
            bool follow = (_prim.FastAir || _prim.Carry || FastProfile && !_prim.Swim && !_prim.Underwater) && _prim.DashAt == 0 && !_prim.Bee;
            _track = _prim.TrackLeft ?? (follow ? JumpTable.TrackFor(profile, _prim, _prim.Ticks + 30) : null);
            _mountWait = 0; _mountTries = 0; _dismountSent = false;
            // 骑蜂落点脚下没有实心块(只有平台):降落时要提前松开下键
            _platformLanding = false;
            if (_prim.Bee && world != null)
            {
                _platformLanding = true;
                for (int c = To.X; c < To.X + profile.BodyCols; c++)
                    if (world.CellAt(c, To.Y + 1).Has(NavCellFlags.Solid)) { _platformLanding = false; break; }
            }
            bool fromRope = edge.From.Kind == PoseKind.Rope;
            _origin = fromRope ? edge.JumpCol : From.X;
            _launchLeft = AlignedLeft(_origin);
            _startLeft = AlignedLeft(_origin - _prim.Steer * _prim.RunUpTiles);
            _alignSpan = MathF.Max(1f, MathF.Abs(_startLeft - body.Left));
            _target = AlignedLeft(To.X);
            _phase = fromRope ? Phase.Flight : Phase.Align;
            _tick = 0;
        }

        // 这一帧按哪个方向(连接器轨迹横向闭环)。这一帧按模型的方向/松开/反向三种都试,之后 TrackAhead 帧照模型的按键走,
        // 按原版空中横向规则(同 JumpTable.StepAir)推到那一帧,选离模型那一帧左缘最近的;一样近照模型按。
        // 只看下一帧会出两种错(11-09 水坑):超前 0.2px 就松键,过了跑速每帧只加 0.035,松一下掉 0.1 再也追不回来,落后 20px;
        // 反向按键原版先减 runSlowdown 再减加速度,估小了就一直不肯反向,模型刹车时冲过台子
        const int TrackAhead = 12;
        int TrackSteer(int steer, in BodyState body)
        {
            float o = _origin * NavUnits.TilePx;
            var track = _track;
            float prev = _tick >= 2 ? o + track[_tick - 2] : _launchLeft;
            _trackWorst = MathF.Max(_trackWorst, MathF.Abs(prev - body.Left));
            int last = Math.Min(track.Length, _tick + TrackAhead - 1);
            float goal = o + track[last - 1];
            float k = body.HalfMove ? 0.5f : 1f;
            bool wet = body.HalfMove;
            float left = body.Left, vx = body.Vx;
            float Miss(int c)
            {
                float v = AirStep(vx, c, wet), x = left + k * v;
                for (int t = _tick + 1; t <= last; t++) { v = AirStep(v, _prim.SteerAt(t), wet); x += k * v; }
                return MathF.Abs(x - goal);
            }
            int best = steer;
            float bestMiss = Miss(steer);
            foreach (int c in new[] { 0, -1, 1 })
            {
                if (c == steer) continue;
                float m = Miss(c);
                if (m < bestMiss - 0.5f) { best = c; bestMiss = m; }
            }
            if (best != steer) _trackFixes++;
            return best;
        }

        // 原版空中横向一帧(同 JumpTable.StepAir 的飞行表那一支)。
        // 人在水里(wet):跑速上限和加速度用水里烘焙的那份(同 JumpTable.StepSwim)。11-23 地下狩猎水下坑 (2363,961) 跳上石檐:
        // 以前水里也按干地推演,推出来总是"超前",按键左右乱换,横向比模型少走 14px,两次都没落上石檐掉回水里、边被拉黑
        float AirStep(float vx, int steer, bool wet = false)
        {
            float slow = Profile.RunSlowdown > 0f ? Profile.RunSlowdown : 0.2f;
            float run = wet && Profile.SwimRunSpeed > 0f ? Profile.SwimRunSpeed : Profile.MaxRunSpeed;
            float accel = (wet && Profile.SwimRunAccel > 0f ? Profile.SwimRunAccel : Profile.RunAcceleration) * (Profile.HasWings && Profile.WingAccelMult > 0f ? Profile.WingAccelMult : 1f);
            float top = MathF.Max(run, MathF.Max(Profile.SprintSpeed, Profile.WingRunSpeed));
            if (steer != 0 && vx * steer < run)
            {
                if (vx * steer < -slow) vx += steer * slow;
                return vx + steer * accel;
            }
            // accRunSpeed 分支:有翅膀接着加,没翅膀空中横速原样保持(同 JumpTable.StepAirCalm,11-23 源码核对)
            if (steer != 0 && vx * steer < top) return Profile.HasWings ? vx + steer * accel * 0.4f : vx;
            if (MathF.Abs(vx) <= slow * 0.5f) return 0f;
            return vx - MathF.Sign(vx) * slow * 0.5f;
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            // 【带速起跳】(11-23,JumpPrim.Carry):不停下对位,按着方向跑,过起跳点(这一帧离起跳点最近)就起跳。
            // 照现在的速度跑到起跳点不够模型的起跳横速:刹在起跳点,停住了交回重规划(从停着算起不会再选带速起跳)
            if (_phase == Phase.Align && _prim.Carry && Edge.From.Kind == PoseKind.Ground)
            {
                int d = _prim.Steer;
                float ahead = (body.Left - _launchLeft) * d, v = body.Vx * d;
                if (body.Grounded && !CarryReachable(Edge, body, d))
                {
                    if (MathF.Abs(body.Vx) <= 0.3f) return Fail($"carry_slow v={v:0.00} need={_prim.StartSpeed:0.00}");
                    Steering.Toward(_launchLeft, body, ref keys);
                    return ExecStatus.Running;
                }
                if (!body.Grounded || ahead + v * 0.5f < 0f)
                {
                    Advance(AlignShare * Math.Clamp(1f + ahead / (NavUnits.TilePx * 4f), 0f, 1f));
                    keys.Press(d);
                    return ExecStatus.Running;
                }
                if (!body.CanJump) return Fail($"carry_nojump v={v:0.00}");
                _launchVx = v; _launchAhead = ahead;
                _phase = Phase.Flight;
            }

            if (_phase == Phase.Align)
            {
                // 冲刺跳(前 3 帧就冲、不助跑):站在起跳点往前 DashLeadPx 以内、没往回滑、能跳、冷却好了就直接起跳,不用先停稳(见 DashLeadPx)
                if (_prim.DashAt is > 0 and <= 3 && _prim.RunUpTiles == 0 && _prim.Controls == null && !_prim.Bee && Edge.From.Kind != PoseKind.Rope
                    && body.Grounded && body.CanJump && body.DashReady && body.Vx * _prim.Steer >= -0.5f)
                {
                    float lead = (body.Left - _startLeft) * _prim.Steer;
                    if (lead >= -PassMargin && lead <= DashLeadPx) { _origin += (int)MathF.Round(lead / NavUnits.TilePx) * _prim.Steer; _phase = Phase.Flight; }
                }
                // 跳跃键要先松开过一帧才能再触发。
                // 连接器的逐帧按键轨迹(Controls)要等横速完全停下:起跳带着 0.04 的横速,按住方向加速的一百多帧里一直多走,
                // 11-09 水坑游出去飞 180 帧落地偏了 7px,落在石包边上滑了下去
                // 冲刺原语:冷却没好就站着等(原语耗时里已经算了这段等待)
                if (!Steering.Settled(_startLeft, body) || !body.CanJump || _prim.Controls != null && MathF.Abs(body.Vx) > 0.005f
                    || _prim.DashAt > 0 && !body.DashReady)
                {
                    Advance(AlignShare * (1f - MathF.Abs(_startLeft - body.Left) / _alignSpan));
                    Steering.Toward(_startLeft, body, ref keys);
                    return ExecStatus.Running;
                }
                _phase = _prim.Bee ? Phase.MountUp : _prim.RunUpTiles > 0 ? Phase.RunUp : Phase.Flight;
            }

            // 骑蜂边:站好以后骑上蜜蜂,松着跳等一两帧让飞行时间回满,再起飞
            if (_phase == Phase.MountUp)
            {
                if (!body.BeeMounted)
                {
                    if (_mountWait++ % MountRetry == 0)
                    {
                        if (++_mountTries > 3) return Fail("bee_mount");
                        keys.Mount = true;
                    }
                    return ExecStatus.Running;
                }
                if (body.MountFly < Profile.BeeFlyTicks - 2 && _mountWait++ < MountRetry + BeeReadyWait) return ExecStatus.Running;
                _phase = Phase.Flight;
            }

            if (_phase == Phase.RunUp)
            {
                if ((body.Left + body.Vx - _launchLeft) * _prim.Steer < 0f)
                {
                    Advance(AlignShare + 0.1f * (1f - MathF.Abs(_launchLeft - body.Left) / (_prim.RunUpTiles * NavUnits.TilePx)));
                    keys.Press(_prim.Steer);
                    return ExecStatus.Running;
                }
                _phase = Phase.Flight;
            }

            if (_phase == Phase.Flight)
            {
                // 【骑蜂按位置判落地】(11-16 主播:"骑蜂落到平台上多飘再走回来"):落到平台上原版要晚 1~2 帧才把竖直速度清零
                // (实测脚底已经贴在平台上,vy 还是 5.92 → 0.28 → 0),这两帧还按着方向、横速 6,多飘 6~12px 才开始刹,
                // 刹完再走回来要 20~40 帧。降落阶段脚底一碰到目标那一行的地面线就算落地,当场下坐骑、开始刹车
                bool beeTouched = _prim.Bee && _tick >= LiftoffTicks && _tick > _prim.HoldTicks + _prim.BeeCoast
                    && body.Vy >= 0f && body.Bottom >= (To.Y + 1) * NavUnits.TilePx - 0.5f;
                if ((_tick < LiftoffTicks || !body.Grounded) && !beeTouched)
                {
                    _tick++;
                    keys.Jump = _prim.HeldAt(_tick);
                    if (_prim.DashAt > 0 && _tick == _prim.DashAt) keys.Dash = _prim.Steer;
                    if (_prim.Bee && !keys.Jump && _tick > _prim.HoldTicks + _prim.BeeCoast)
                    {
                        // 降落按着下;目标脚下全是平台时,快落到那一行就松开,免得快速下落穿过去。
                        // 脚下有实心块就一直按到底:松开会让最后几帧降得慢、多飘出去(11-16 联机多飘 11px,落地刹车加走回 44 帧)
                        float gap = To.Y * NavUnits.TilePx + NavUnits.TilePx - body.Bottom;
                        keys.Down = !(_platformLanding && body.Vy > 0f && gap <= body.Vy * 2f + 2f);
                    }
                    // 一直按着方向(11-23 起不再到跑速就松一帧,模型按原版 accRunSpeed 分支算);横速不止跑速的按模型轨迹闭环(_track)
                    int steer = _prim.SteerAt(_tick);
                    // 连接器轨迹按模型每帧的左缘位置横向闭环(11-09 水坑:出水后实际跑速和快照不一样,飞 180 帧横向差 18~60px 没落住)
                    if (_track != null && _tick <= _track.Length) steer = TrackSteer(steer, body);
                    if (steer != 0) keys.Press(steer);
                    Advance(0.2f + 0.8f * _tick / _prim.Ticks);
                    return ExecStatus.Running;
                }
                if (_tick == LiftoffTicks) return Fail("no_liftoff");
                _phase = Phase.Land;
                if (_prim.Bee && body.BeeMounted && !_dismountSent) { keys.Mount = true; _dismountSent = true; }
                Note((_prim.Bee ? $"骑蜂 按跳{_prim.HoldTicks} 悬停{_prim.BeeCoast} 飞{_tick}帧 " : "") + $"落地误差 {body.Left - (_origin * NavUnits.TilePx + _prim.LandLeft):0.0}px hold={_prim.HoldTicks}{(_prim.ReflapAt > 0 ? $" 复飞@{_prim.ReflapAt}+{_prim.ReflapHold}" : "")}{(_prim.Controls != null ? $" 连接器{_prim.Controls.Length}帧" : "")}{(_prim.DashAt > 0 ? $" 冲刺@{_prim.DashAt}" : "")} run={_prim.RunUpTiles} 起跳低{_prim.StartDropPx}px"
                    + (_prim.Carry ? $" 带速起跳 模型{_prim.StartSpeed:0.00} 实际{_launchVx:0.00} 起跳偏{_launchAhead:0.0}px" : "")
                    + (FastProfile ? $" 跑速{Profile.MaxRunSpeed:0.0} 冲刺{Profile.SprintSpeed:0.0} 落地横速{body.Vx:0.00}(模型{_prim.LandVx:0.00})" : "")
                    + (_track != null ? $" 横向跟踪改键{_trackFixes}次 最大偏{_trackWorst:0.0}px" : ""));
            }

            // 【冰上落地】(12-01 主播"冰太滑"):反向刹车每帧只减 0.08,横速 3 要滑 4 格才停、再慢慢走回。
            // 滑的这段进度不涨,以前 46 帧判 stuck 重规划(无刷怪实测床边冰面 (3610,786)->(3619,786) 每趟都这样)。
            // 站在冰上还在滑(横速 > 0.3)就不算卡住(超时照常管着),按离目标多近推进度
            _iceSlide = body.Grounded && body.IceSlowdown > 0f && MathF.Abs(body.Vx) > 0.3f;
            if (body.Grounded && body.IceSlowdown > 0f) Advance(0.85f + 0.15f * (1f - MathF.Min(1f, MathF.Abs(body.Left - _target) / 96f)));
            // 骑蜂落地时横速常有 6,刹停再走回要几十帧:按离目标多近推进度,免得 45 帧没进展被判卡住
            if (_prim.Bee) Advance(0.9f + 0.1f * (1f - MathF.Min(1f, MathF.Abs(body.Left - _target) / 48f)));
            if (body.FeetRow != To.Y)
            {
                // 只差一行、离目标不到 NearOffPx:多半是刹车滑上了旁边的半砖/斜坡/台阶(或滑下一格),走回目标那格就站对了。
                // 以前 4 帧就判 landed_row 重规划,人往回绕(11-09 测试存档丛林,主播:"几次回头")
                if (GiveUpOffRow(body, _target)) return Fail($"landed_row want={To.Y} got={body.FeetRow}");
                Steering.Toward(_target, body, ref keys);
                return ExecStatus.Running;
            }

            // 原语本来就落在 LandDx 再滑到 Dx,落地不等于到位。接着跑时也要跑到位再交接
            int dir = Math.Sign(To.X - _origin);
            // 冲刺跳冲过头(11-22 主播:"克苏鲁盾牌每次冲锋完人物不会继续往右走,人物会回头直到速度归零到目标点位后再次往前走"):
            // 后面还有路、落在对的那一行、往前超过 1.5 格,就不刹不走回,直接交出去,寻路层从这里重算后面的路(见 NavRunner.EdgeArrived)
            if (_prim.DashAt > 0 && Next != null && body.Grounded && (body.Left - _target) * dir > NavUnits.TilePx * 1.5f)
            {
                Overshot = true;
                return ExecStatus.Done;
            }
            // 下一条是同方向的带速起跳、跑过去够快:不刹,接着跑(往前冲过起跳点 DashLeadPx 以内照样交出去,空中按轨迹刹回来)
            bool carryNext = NextIsCarry(dir, body);
            if (RunsOn(dir) || NextIsDash(dir) || carryNext)
            {
                float ahead = (body.Left - _target) * dir;
                // 往前冲出 DashLeadPx 以内都交出去(11-23:落地冲过落点十几 px 再走回来就是"回头",下一条接着往前走就不用回;NavRunner.EdgeArrived 同样放宽)
                if (ahead >= -PassMargin && ahead <= DashLeadPx) return ExecStatus.Done;
                if (ahead < -PassMargin)
                {
                    keys.Press(dir);
                    return ExecStatus.Running;
                }
            }
            else if (Steering.Settled(_target, body)) return ExecStatus.Done;

            Steering.Toward(_target, body, ref keys);
            return ExecStatus.Running;
        }
    }

    // 钩爪上台子(GrappleSim 规划的):停到起跳位 → 朝钩点按一下钩爪键(按住不放,不重按:重按会收回钩头重打)
    // → 挂上后等拉到停 → 新按下跳 + 按计划的方向翻上去 → 落地对位。挂着时 NavSnapshot 报的 Grounded 是 false
    sealed class GrappleExec : ExecBase
    {
        enum Phase { Align, JumpLead, LeadFire, LeadPull, Fire, Pull, Dig, Release, Land }

        const int ExtraLatchTicks = 20;
        const int ExtraPullTicks = 30;
        const int ExtraAirTicks = 60;
        // 停住的位置和模型差多少像素以内算挂对了
        const float HangSlackPx = 4f;
        const int StillTicks = 3;

        GrapplePlan _plan;
        Phase _phase;
        int _tick, _still, _digIndex = -1, _digTicks, _settleTicks;
        float _start, _target, _lastLeft, _lastBottom, _span;
        TilePos? _latched;   // 真实挂住的格(日志对照模型用)
        TilePos? _leadLatched;   // 连钩:先打那一钩真实挂住的格
        bool _leadReleased;      // 连钩:第二钩出手后旧钩收掉了(Hooked 断过一次)
        List<TilePos> _digCells; // 挂着挖要挖的格(按顺序)。规划时的 Edge.Edits;挂点对不上时按真实挂点现算(Adapt)
        int _landRow;            // 落地行。现算过口子时和 To.Y 不同,落地后下一条边"人不在起点"交回重规划
        bool _adapted;
        // 两格宽竖井里挂点和模型差几行时按真实挂点现算口子(11-23 B)。/nav_caps {"hookdig_adapt":false} 关,回到直接报 dig_hang_off
        public static bool AdaptHangDig = true;
        // 测试用:挂着挖的边打钩时瞄准点往下挪这么多像素,故意挂偏,验证 Adapt(/nav_caps {"hookdig_jitter":40},默认 0)
        public static float DebugDigAimJitterY = 0f;
        // 挂着挖的时候一格一格挥镐,进度慢是正常的(卡不卡由 dig_stuck 管)
        public override bool Reworking => _phase == Phase.Dig;
        public bool Adapted => _adapted;
        int _jumpTick;
        const int FireLatencyNote = 2;   // 出钩后第几帧对一下位置(模型钩头在 JumpFireAt + GrappleSim.FireLatency 出手)
        bool JumpKey() => _plan.JumpExtraAt <= 0 || _jumpTick != _plan.JumpExtraAt - 1;

        bool CapAir => Profile.SprintSpeed > Profile.MaxRunSpeed + 0.01f
            || Profile.HasWings && Profile.WingRunSpeed > Profile.MaxRunSpeed + 0.01f;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _plan = edge.Grapple;
            _start = AlignedLeft(From.X);
            _target = AlignedLeft(To.X);
            _span = MathF.Max(1f, MathF.Abs(_start - body.Left));
            _phase = Phase.Align;
            _tick = 0;
            _digIndex = -1; _digTicks = 0; _settleTicks = 0;
            _landRow = To.Y;
            _jumpTick = 0;
            _adapted = false;
            _digCells = new List<TilePos>();
            if (edge.Edits != null)
                foreach (var e in edge.Edits) if (e.Kind == EditKind.Clear) _digCells.Add(e.Tile);
        }

        // 挂点和模型对不上(两格宽竖井里钩头贴井壁竖直飞,判定框差几像素挂点就差几行):按人真实停住的地方和真实地形现算
        // 挖哪几格、怎么松手(EdgeGen.HangDigPicks,和规划同一套)。算得出就换掉计划,返回空;算不出返回原因
        string Adapt(in BodyState body)
        {
            if (!AdaptHangDig) return "现算关着";
            if (World == null) return "没有世界";
            if (body.HookTile is not { } hook) return "不知道挂在哪格";
            const int R = 24;
            int bx = (int)MathF.Floor(body.Left / NavUnits.TilePx), by = (int)MathF.Floor(body.Bottom / NavUnits.TilePx);
            int x0 = bx - R, y0 = by - R, n = 2 * R + 1;
            var cells = new NavCell[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++) cells[y * n + x] = World.CellAt(x0 + x, y0 + y);
            var w = new GridOverlay(new GridView(x0, y0, n, n, cells));
            var hc = w[hook.X, hook.Y];
            double hx = hook.X * NavUnits.TilePx + 8, hy = GrappleSim.HookCenterY(hc, hook.Y);
            bool platform = hc.Has(NavCellFlags.PlatTop) && !hc.Has(NavCellFlags.Solid);
            var real = new GrappleSim.HangSpot(hook, hc.Shape == TileShape.HalfBlock, platform, _plan.FlyTicks, _tick,
                body.Left, body.Bottom - Profile.HeightPx, hx, hy, _plan.AimX, _plan.AimY, false);
            // 真实停的地方离模型的停点可能差零点几像素:从真实位置在现在的地形上再拉一下,取模型自己的停点(同高判定才准)
            bool u = false;
            var h = GrappleSim.PullOn(w, Profile, real, ref u) is { } settled
                && MathF.Abs((float)settled.Left - body.Left) <= HangSlackPx && MathF.Abs((float)settled.Top - (body.Bottom - Profile.HeightPx)) <= HangSlackPx
                ? settled : real;
            var start = new PxBox(_plan.StartLeft, _plan.StartTop, Profile.WidthPx, Profile.HeightPx);
            var unknown = new System.Runtime.CompilerServices.StrongBox<bool>();
            foreach (var k in EdgeGen.HangDigPicks(w, Profile, start, h, unknown, allowOpen: true))
            {
                if (k.Plan.LandRow >= From.Y) continue;   // 现算的落点不比起点高,白挖
                Note($"挂点和模型差 ({body.Left - _plan.HangLeft:0},{body.Bottom - _plan.HangTop - Profile.HeightPx:0})px,按真实挂点 钩({hook.X},{hook.Y}) 现算:"
                    + $"挖[{string.Join(" ", k.Cells.ConvertAll(c => $"{c.X},{c.Y}"))}] 落 ({k.Plan.LandCol},{k.Plan.LandRow}) 原计划 ({To.X},{To.Y})");
                _plan = k.Plan;
                _digCells = k.Cells;
                _target = AlignedLeft(k.Plan.LandCol);
                _landRow = k.Plan.LandRow;
                _adapted = true;
                return null;
            }
            return unknown.Value ? "碰到未知格" : "没有能挖的口子";
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (_plan == null) return Fail("no_grapple_plan");
            if (_phase == Phase.Align)
            {
                if (!Steering.Settled(_start, body) || !body.CanJump)
                {
                    Advance(0.05f * (1f - MathF.Abs(_start - body.Left) / _span));
                    Steering.Toward(_start, body, ref keys);
                    return ExecStatus.Running;
                }
                _phase = _plan.Lead != null ? Phase.LeadFire : _plan.JumpLead ? Phase.JumpLead : Phase.Fire;
                _tick = 0;
            }

            // 连钩第一钩:和单钩一样按住钩爪键到挂上,拉到停住(不按跳),然后松开钩爪键进 Fire 打第二钩
            if (_phase == Phase.LeadFire)
            {
                var lead = _plan.Lead;
                if (!body.Hooked)
                {
                    if (++_tick > lead.FlyTicks + GrappleSim.FireLatency + ExtraLatchTicks)
                        return Fail($"lead_miss 第一钩=({lead.Hook.X},{lead.Hook.Y}) {_tick}帧没挂上");
                    keys.Hook = true;
                    keys.HookX = lead.AimX;
                    keys.HookY = lead.AimY;
                    Advance(0.05f + 0.1f * _tick / (lead.FlyTicks + GrappleSim.FireLatency + 1f));
                    return ExecStatus.Running;
                }
                _phase = Phase.LeadPull;
                _tick = 0; _still = 0;
                _lastLeft = body.Left; _lastBottom = body.Bottom;
                _leadLatched = body.HookTile;
                if (body.HookTile is { } real && real != lead.Hook)
                    Note($"第一钩实际挂在 ({real.X},{real.Y}),模型算的 ({lead.Hook.X},{lead.Hook.Y})");
            }

            if (_phase == Phase.LeadPull)
            {
                var lead = _plan.Lead;
                if (!body.Hooked) return Fail($"lead_lost 拉到 ({body.Left:0},{body.Bottom:0}) 第一钩没了");
                _tick++;
                bool moved = MathF.Abs(body.Left - _lastLeft) + MathF.Abs(body.Bottom - _lastBottom) > 0.05f;
                _still = moved ? 0 : _still + 1;
                _lastLeft = body.Left; _lastBottom = body.Bottom;
                float hangBottom = lead.HangTop + Profile.HeightPx;
                bool near = MathF.Abs(body.Left - lead.HangLeft) <= HangSlackPx && MathF.Abs(body.Bottom - hangBottom) <= HangSlackPx;
                Advance(0.15f + 0.1f * MathF.Min(1f, _tick / (lead.PullTicks + 1f)));
                if (_still < StillTicks && !(near && _tick >= lead.PullTicks + 4))
                {
                    if (_tick > lead.PullTicks + ExtraPullTicks)
                        return Fail($"lead_pull_stuck 停在 ({body.Left:0.0},{body.Bottom:0.0}) 模型 ({lead.HangLeft:0.0},{hangBottom:0.0})");
                    return ExecStatus.Running;
                }
                // 第二钩是从模型算的挂点瞄的,停的地方差太多瞄出去会钩到别处:交回重规划(人还挂着,下一次从空中规划不了,
                // 但挂着时 Grounded 是 false,nav2 会等它松手落地再算)
                if (!near) return Fail($"lead_hang_off 挂的位置和模型差 ({body.Left - lead.HangLeft:0},{body.Bottom - hangBottom:0})px");
                _phase = Phase.Fire;
                _tick = 0;
                _leadReleased = false;
            }

            // 【起跳空中出钩】(GrapplePlan.JumpLead,11-23):原地竖直起跳一直按住跳(JumpExtraAt>0 时前一帧松开、那一帧新按下出二段跳),
            // 第 JumpFireAt 帧起按钩爪键(进 Fire),跳键一直按到挂上为止(模型的起跳轨迹按一路按住算);挂上以后不再按跳(Release 第 0 帧新按下才翻)
            if (_phase == Phase.JumpLead)
            {
                if (_jumpTick > 3 && body.Grounded) return Fail($"jump_lead_landed 第 {_jumpTick} 帧就落地了,还没出钩");
                if (_jumpTick < _plan.JumpFireAt)
                {
                    keys.Jump = JumpKey();
                    _jumpTick++;
                    Advance(0.02f + 0.1f * _jumpTick / (_plan.JumpFireAt + 1f));
                    return ExecStatus.Running;
                }
                _phase = Phase.Fire;
                _tick = 0;
            }
            if (_phase == Phase.Fire && _plan.JumpLead && !body.Hooked)
            {
                if (_jumpTick > 3 && body.Grounded) return Fail($"jump_lead_landed 第 {_jumpTick} 帧落地,钩没挂上");
                keys.Jump = JumpKey();
                if (_tick == FireLatencyNote)
                {
                    float dy = body.Bottom - (_plan.FireTop + Profile.HeightPx), dx = body.Left - _plan.FireLeft;
                    if (MathF.Abs(dx) > 6f || MathF.Abs(dy) > 12f) Note($"出钩时位置和模型差 ({dx:0},{dy:0})px");
                }
                _jumpTick++;
            }

            if (_phase == Phase.Fire)
            {
                // 连钩第二钩:单钩类出手那一帧旧钩收掉(Hooked 断一下),之后再挂上的才是新钩;
                // 多钩类旧钩不收,挂住的钩头数到 2 才算
                bool latched = _plan.Lead == null ? body.Hooked
                    : _plan.BothHooks ? body.HookCount >= 2
                    : body.Hooked && (_leadReleased || body.HookTile is { } ht && ht != _leadLatched);
                if (_plan.Lead != null && !body.Hooked) _leadReleased = true;
                if (!latched)
                {
                    if (++_tick > _plan.FlyTicks + GrappleSim.FireLatency + ExtraLatchTicks)
                        return Fail($"hook_miss 钩点=({_plan.Hook.X},{_plan.Hook.Y}) {_tick}帧没挂上");
                    keys.Hook = true;
                    keys.HookX = _plan.AimX;
                    keys.HookY = _plan.AimY + (_plan.DigWhileHanging ? DebugDigAimJitterY : 0f);
                    Advance(0.05f + 0.15f * _tick / (_plan.FlyTicks + GrappleSim.FireLatency + 1f));
                    return ExecStatus.Running;
                }
                _phase = Phase.Pull;
                _tick = 0;
                _still = 0;
                _lastLeft = body.Left;
                _lastBottom = body.Bottom;
                _latched = body.HookTile;
                if (body.HookTile is { } real && real != _plan.Hook)
                    Note($"实际挂在 ({real.X},{real.Y}),模型算的 ({_plan.Hook.X},{_plan.Hook.Y})");
            }

            if (_phase == Phase.Pull)
            {
                if (!body.Hooked) return Fail($"hook_lost 拉到 ({body.Left:0},{body.Bottom:0}) 钩子没了");
                _tick++;
                bool moved = MathF.Abs(body.Left - _lastLeft) + MathF.Abs(body.Bottom - _lastBottom) > 0.05f;
                _still = moved ? 0 : _still + 1;
                _lastLeft = body.Left;
                _lastBottom = body.Bottom;
                float hangBottom = _plan.HangTop + Profile.HeightPx;
                bool near = MathF.Abs(body.Left - _plan.HangLeft) <= HangSlackPx && MathF.Abs(body.Bottom - hangBottom) <= HangSlackPx;
                Advance(0.2f + 0.3f * MathF.Min(1f, _tick / (_plan.PullTicks + 1f)));
                // 停住了就松手翻上去,不管和模型差多少:钩头实际挂的格可能和模型差一两格(钩头大小、平台、半砖),
                // 以前判 pull_stuck 收钩重规划,下次规划出同一种钩法,原地反复钩(11-07 测试存档地狱、地牢各好几次)。
                // 停的地方高了翻上去更容易;落点不对 Land 那段会发现,交回重规划
                // 已经到了模型算的挂点、只是在原地微微抖(11-10 神庙 (1531,1177):位置和模型差 0.4px,每帧竖着晃 0.66px,
                // 一直凑不够"停住"的帧数,31 帧后报 pull_stuck 重规划):到位几帧就当停住
                if (_still < StillTicks && !(near && _tick >= _plan.PullTicks + 4))
                {
                    if (_tick > _plan.PullTicks + ExtraPullTicks)
                        return Fail($"pull_stuck 停在 ({body.Left:0.0},{body.Bottom:0.0}) 模型 ({_plan.HangLeft:0.0},{hangBottom:0.0}) 钩 计划({_plan.Hook.X},{_plan.Hook.Y}) 实挂{(_latched is { } at ? $"({at.X},{at.Y})" : "?")}");
                    return ExecStatus.Running;
                }
                // 挂着挖(GrapplePlan.DigWhileHanging):挂的位置对不上,要挖的格可能够不着、松手也翻不进口子,交回重规划
                // 11-23 B:先按真实挂点现算一次口子,算不出再交回
                if (_plan.DigWhileHanging && !near)
                {
                    float offX = body.Left - _plan.HangLeft, offY = body.Bottom - hangBottom;
                    if (Adapt(body) is { } why) return Fail($"dig_hang_off 挂的位置和模型差 ({offX:0},{offY:0})px,按真实挂点现算也不行:{why}");
                }
                if (!near) Note($"挂的位置和模型差 ({body.Left - _plan.HangLeft:0},{body.Bottom - hangBottom:0})px,照样松手翻");
                _phase = _plan.DigWhileHanging ? Phase.Dig : Phase.Release;
                _tick = 0;
            }

            // 【挂着挖】(11-23 钩爪+挖掘):一直挂着(不按钩爪键,按了会收钩重打),把这条边要挖的格一格格挖掉,挖完才松手。
            // 钩子断了交回重规划;一格挥了预计时间的 3 倍(至少 60 帧)还在,也交回去
            if (_phase == Phase.Dig)
            {
                if (World == null) return Fail("dig_no_world");
                if (!body.Hooked) return Fail($"dig_hook_lost 挂着挖的时候钩子没了 人({body.Left:0},{body.Bottom:0})");
                int next = -1;
                for (int i = 0; i < _digCells.Count; i++)
                {
                    var t = _digCells[i];
                    if (World.CellAt(t.X, t.Y).Has(NavCellFlags.Solid | NavCellFlags.Occupied)) { next = i; break; }
                }
                if (next >= 0)
                {
                    var tile = _digCells[next];
                    var cell = World.CellAt(tile.X, tile.Y);
                    if (next != _digIndex) { _digIndex = next; _digTicks = 0; }
                    if (++_digTicks > Math.Max(60, cell.MineTicks * 3)) return Fail($"dig_stuck ({tile.X},{tile.Y}) 挂着挖了 {_digTicks} 帧还在");
                    keys.Mine = tile;
                    keys.MineWithAxe = cell.Has(NavCellFlags.Axe);
                    // 进度跟着这一格挥了多久涨:一格石头 35 镐要挥 40 多帧,只按挖完几格算的话卡住判定(46 帧不涨)先把边判死(11-23 实机)
                    Advance(0.5f + 0.2f * (next + MathF.Min(0.95f, _digTicks / (float)Math.Max(60, cell.MineTicks * 3))) / Math.Max(1, _digCells.Count));
                    return ExecStatus.Running;
                }
                // 挖完了:头顶挡着的格挖开以后原版会接着往钩点拉,等人停到挖完的挂点(DigHangLeft/Top,同高)再松手。
                // 一直停不到那儿(挖的格和模型不一样、被怪顶开)交回重规划
                float digBottom = _plan.DigHangTop + Profile.HeightPx;
                bool settled = MathF.Abs(body.Left - _plan.DigHangLeft) <= HangSlackPx && MathF.Abs(body.Bottom - digBottom) <= HangSlackPx;
                if (!settled)
                {
                    Advance(0.7f + 0.05f * MathF.Min(1f, _settleTicks / (ExtraPullTicks + 30f)));
                    if (++_settleTicks > ExtraPullTicks + 30)
                        return Fail($"dig_settle_off 挖完拉到 ({body.Left:0.0},{body.Bottom:0.0}) 模型 ({_plan.DigHangLeft:0.0},{digBottom:0.0})");
                    return ExecStatus.Running;
                }
                Note($"挂着挖完 {_digCells.Count} 格,停在 ({body.Left:0.0},{body.Bottom:0.0}) 松手");
                _phase = Phase.Release;
                _tick = 0;
            }

            if (_phase == Phase.Release)
            {
                // 第 0 帧新按下跳:挂着时原版在 GrappleMovement 里松钩、给一跳
                if (_tick < 3 || !body.Grounded)
                {
                    if (_tick > _plan.AirTicks + ExtraAirTicks) return Fail($"release_air {_tick}帧没落地");
                    keys.Jump = _tick < _plan.ReleaseHold;
                    // 脱钩跳接二段跳:ReleaseExtraAt 那一帧新按下(前一帧已松开,ReleaseHold < ReleaseExtraAt),按住到二段跳用完
                    if (_plan.ReleaseExtraAt > 0 && _tick >= _plan.ReleaseExtraAt && _tick <= _plan.ReleaseExtraAt + Profile.ExtraJumpTicks) keys.Jump = true;
                    if (_tick >= _plan.SteerDelay && _tick < _plan.SteerDelay + _plan.SteerTicks)
                    {
                        int dir = _plan.Steer;
                        if (dir != 0 && !(CapAir && body.Vx * dir >= Profile.MaxRunSpeed)) keys.Press(dir);
                    }
                    _tick++;
                    Advance(0.5f + 0.4f * MathF.Min(1f, _tick / (_plan.AirTicks + 1f)));
                    return ExecStatus.Running;
                }
                _phase = Phase.Land;
                Note($"钩爪 ({_plan.Hook.X},{_plan.Hook.Y}){(_latched is { } at && at != _plan.Hook ? $" 实挂({at.X},{at.Y})" : " 挂点对")} 落地误差 {body.Left - _target:0.0}px 行 {body.FeetRow}/{_landRow}{(_adapted ? " (现算过口子)" : "")}");
            }

            if (body.FeetRow != _landRow)
            {
                if (GiveUpOffRow(body, _target)) return Fail($"landed_row want={_landRow} got={body.FeetRow}");
                Steering.Toward(_target, body, ref keys);
                return ExecStatus.Running;
            }
            if (CanHandOver(_target, body)) return ExecStatus.Done;
            Advance(0.95f);
            Steering.Toward(_target, body, ref keys);
            return ExecStatus.Running;
        }
    }

    // 走出边缘往下掉。地面和空中都朝模型里的那一列停:带着速度冲过窄缝时,人只下沉几像素
    // 就被对面的自动迈台阶抬回去,根本掉不下去。落在别的行就交回去重规划
    sealed class FallExec : ExecBase
    {
        float _target, _span;
        int _swing;
        // 落在裂砖上最多挥镐这么久。原版裂砖站着不塌、原地左右晃也不塌,一镐碰到就连锁塌一片(1104 实测),
        // 所以落在它上面就对着脚下那格挥镐,塌了接着掉
        const int MaxSwingTicks = 150;
        // 顺着跑下的台阶最多这么高(再高的照旧对准落点:空中时间长,按着方向会冲过好几格)
        const int RunDropRows = 4;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _target = AlignedLeft(To.X);
            _span = MathF.Max(1f, MathF.Abs(_target - body.Left));
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            float fallen = (body.FeetRow - From.Y) / (float)Math.Max(1, To.Y - From.Y);
            Advance(0.2f * (1f - MathF.Abs(_target - body.Left) / _span) + 0.8f * fallen);

            if (body.Grounded && body.FeetRow == To.Y && CanHandOver(_target, body)) return ExecStatus.Done;
            // 【顺着跑下小台阶】(11-23 主播:"地势不平的地面还是有回头"):下一条接着往同方向走时不对准落点那一列刹车
            // (跑得快时 Steering.Toward 在空中就反向按,落地再走回来),按着方向过了落点就松手滑,往前 DashLeadPx 以内都算到
            int fdir = Math.Sign(To.X - From.X);
            if (fdir != 0 && To.Y - From.Y <= RunDropRows && (RunsOn(fdir) || NextIsCarry(fdir, body)) && FloorAhead(fdir))
            {
                float ahead = (body.Left - _target) * fdir;
                if (body.Grounded && body.FeetRow == To.Y && ahead >= -PassMargin && ahead <= DashLeadPx) return ExecStatus.Done;
                if (!(body.Grounded && body.FeetRow == To.Y && ahead > DashLeadPx))
                {
                    if (StaysOffRow(body.Grounded && body.FeetRow != From.Y && body.FeetRow != To.Y))
                        return Fail($"landed_row want={To.Y} got={body.FeetRow}");
                    // 没过落点按着方向;过了就瞄落点往前 PassSlack 刹(松手滑太远会冲下窄台阶)
                    if (ahead < 0f) keys.Press(fdir);
                    else Steering.Toward(_target + fdir * PassSlack, body, ref keys);
                    return ExecStatus.Running;
                }
            }
            if (body.Grounded && body.FeetRow != To.Y && OnCracked(body) is { } brick)
            {
                // 站在裂砖上:对着脚下那格挥镐,塌了接着掉。进度慢慢涨,免得被当成卡住;挥太久还不塌才算落错行
                if (++_swing > MaxSwingTicks) return Fail($"cracked_stuck row={body.FeetRow}");
                keys.Mine = brick;
                keys.MineWithAxe = false;
                Advance(MathF.Min(0.99f, 0.2f + 0.8f * fallen + _swing * 0.002f));
                return ExecStatus.Running;
            }
            if (StaysOffRow(body.Grounded && body.FeetRow != From.Y && body.FeetRow != To.Y))
                return Fail($"landed_row want={To.Y} got={body.FeetRow}");

            Steering.Toward(_target, body, ref keys);
            return ExecStatus.Running;
        }

        // 落点往前那一列脚下有地(顺着跑下台阶时会往前冲出一点,那里悬空就照旧对准落点)。没有世界信息就当没有
        bool FloorAhead(int dir)
        {
            if (World == null) return false;
            int col = dir > 0 ? To.X + Profile.BodyCols : To.X - 1;
            return World.CellAt(col, To.Y + 1).IsSupport && !World.CellAt(col, To.Y).Has(NavCellFlags.Solid);
        }

        // 脚下有裂砖就返回那一格
        TilePos? OnCracked(in BodyState body)
        {
            if (World == null) return null;
            int row = body.FeetRow + 1;
            int x0 = (int)(body.Left / NavUnits.TilePx), x1 = (int)((body.Left + Profile.WidthPx - 1f) / NavUnits.TilePx);
            for (int x = x0; x <= x1; x++)
            {
                var c = World.CellAt(x, row);
                if (c.Has(NavCellFlags.Cracked)) return new TilePos(x, row);
                // 挖开脚下掉下去(EdgeGen.MineDropIn):脚下是这条边要挖的格,也对着挥镐
                if (c.Has(NavCellFlags.Solid | NavCellFlags.PlatTop) && ClearsHere(x, row)) return new TilePos(x, row);
            }
            return null;
        }

        bool ClearsHere(int x, int y)
        {
            if (Edge.Edits == null) return false;
            foreach (var e in Edge.Edits)
                if (e.Kind == EditKind.Clear && e.Tile.X == x && e.Tile.Y == y) return true;
            return false;
        }
    }

    // 按 Down 穿平台,穿过最后一层要穿的就松开:落点也可能是平台,按着会一路穿下去;
    // 路上有绳的话,按着 Down 经过绳那一列就被抓住挂在半空。
    // 叠着的平台(爬柱留下的一竖条)要连着穿,中途松开就被下一层接住,一次只下一行
    sealed class DropExec : ExecBase
    {
        float _target, _landTop;
        int _lastLayer;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _target = AlignedLeft(To.X);
            _landTop = (To.Y + 1) * NavUnits.TilePx;
            _lastLayer = From.Y;
            if (world == null) return;
            for (int row = From.Y + 1; row < To.Y; row++)
                for (int col = 0; col < profile.BodyCols; col++)
                    if (world.CellAt(To.X + col, row + 1).Has(NavCellFlags.PlatTop)) _lastLayer = row;
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            Advance((body.FeetRow - From.Y) / (float)Math.Max(1, To.Y - From.Y));
            if (body.Grounded && body.FeetRow == To.Y && CanHandOver(_target, body)) return ExecStatus.Done;
            if (StaysOffRow(body.Grounded && body.FeetRow != From.Y && body.FeetRow != To.Y))
                return Fail($"landed_row want={To.Y} got={body.FeetRow}");

            keys.Down = body.FeetRow <= _lastLayer && body.Bottom + body.Vy + Profile.Gravity + 1f < _landTop;
            if (!body.Grounded || body.FeetRow == To.Y) Steering.Toward(_target, body, ref keys);
            return ExecStatus.Running;
        }
    }

    // 抓绳只要碰撞箱中心进了绳那一列、按着上或下。上键一路按着,走到位的同一 tick 就抓住,
    // 站在崖边时中心一过列就抓,不用真走到绳上方。下键不行:站在平台上按下会穿下去
    sealed class RopeGrabExec : ExecBase
    {
        float _target, _span;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _target = HangLeft(To.X);
            _span = MathF.Max(1f, MathF.Abs(_target - body.Left));
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (body.OnRope) return ExecStatus.Done;
            Advance(1f - MathF.Abs(_target - body.Left) / _span);
            ReachForRope(To.X, body, ref keys);
            return ExecStatus.Running;
        }
    }

    // 站在平台上,绳顶就贴在平台下面。先把碰撞箱中心挪进绳那一列,再按住 Down 穿下去,
    // 抓绳行碰到绳就挂上。两边都挪 2px 就够:身体还压着原来那两列,不会碰到旁边的实心块
    sealed class RopeDropInExec : ExecBase
    {
        const float NudgePx = 2f;

        float _target, _span;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _target = AlignedLeft(From.X) + (To.X == From.X ? -NudgePx : NudgePx);
            _span = MathF.Max(1f, MathF.Abs(_target - body.Left));
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (body.OnRope) return ExecStatus.Done;
            if (StaysOffRow(body.Grounded && body.FeetRow != From.Y)) return Fail($"missed_rope row={body.FeetRow}");

            float fallen = (body.FeetRow - From.Y) / (float)Math.Max(1, To.Y - From.Y);
            Advance(0.2f * (1f - MathF.Abs(_target - body.Left) / _span) + 0.8f * fallen);

            if (body.Grounded && body.FeetRow == From.Y && !Steering.Settled(_target, body))
            {
                Steering.Toward(_target, body, ref keys);
                return ExecStatus.Running;
            }
            keys.Down = true;
            return ExecStatus.Running;
        }
    }

    // 爬到这一行悬停。绳不够长、被弹下来都算失败,人在哪由重规划接手
    sealed class RopeClimbExec : ExecBase
    {
        float _target, _span;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _target = HoverBottom(To.Y);
            _span = MathF.Max(1f, MathF.Abs(_target - body.Bottom));
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (!body.OnRope) return Fail($"off_rope row={body.FeetRow}");
            Advance(1f - MathF.Abs(_target - body.Bottom) / _span);
            if (Steering.HangingAt(_target, body)) return ExecStatus.Done;
            Steering.AlongRope(_target, body, ref keys);
            return ExecStatus.Running;
        }
    }

    // 下绳。落点更低时按下滑出绳尾,否则小跳一下脱手再走过去:
    // 左右键要松开再按才脱手,还要先转到那一侧,跳跃键当场生效,而且挂着时身体已经压住两边的格
    sealed class RopeExitExec : ExecBase
    {
        float _target, _span;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _target = AlignedLeft(To.X);
            _span = MathF.Max(1f, MathF.Abs(_target - body.Left));
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (body.OnRope)
            {
                if (To.Y > From.Y) keys.Down = true;
                else keys.Jump = true;
                return ExecStatus.Running;
            }

            float fallen = (body.FeetRow - From.Y) / (float)Math.Max(1, To.Y - From.Y);
            Advance(0.1f + 0.3f * (1f - MathF.Abs(_target - body.Left) / _span) + 0.6f * fallen);

            if (body.Grounded && body.FeetRow == To.Y && CanHandOver(_target, body)) return ExecStatus.Done;
            if (StaysOffRow(body.Grounded && body.FeetRow != To.Y)) return Fail($"landed_row want={To.Y} got={body.FeetRow}");

            Steering.Toward(_target, body, ref keys);
            return ExecStatus.Running;
        }
    }

    // 施工边是几段现成动作接起来的:先放东西,再走、跳、爬。放成没放成只看地图
    abstract class BuildExec : ExecBase
    {
        // 放置占的进度。爬几十行时每一行的进度都很小,要留够份额,否则卡住判定会误报
        protected const float PlaceShare = 0.4f;

        const int MinSwingTicks = 30;

        // 塌下来的格最多补挖这么多次,再多就交回去重规划
        const int MaxRedigs = 120;

        readonly List<NavEdge> _legs = new();
        IEdgeExec _leg;
        int _index, _next, _digging = -1, _swingTicks, _redigs;
        bool _reworking;

        public override bool Reworking => _reworking;

        protected TileEdit[] Edits => Edge.Edits;

        protected int NextIndex => _next;

        // 还没做完的下一格,全做完返回空
        protected TileEdit? NextEdit()
        {
            while (_next < Edits.Length && Finished(_next)) _next++;
            Advance(PlaceShare * _next / Edits.Length);
            return _next < Edits.Length ? Edits[_next] : null;
        }

        // 规划没算到的沙子塌下来,把挖开的格又填上了。塌多少挖多少,挖通才走
        protected TileEdit? Refilled()
        {
            for (int i = 0; i < Edits.Length; i++)
            {
                if (Edits[i].Kind != EditKind.Clear || Finished(i) || PlacedLater(i)) continue;
                if (!_reworking && ++_redigs > MaxRedigs) break;
                _reworking = true;
                _next = i;
                return Edits[i];
            }
            _reworking = false;
            return null;
        }

        // 这格挖完以后同一条边又往里放了东西(挂绳往上挖:井筒绳列先挖后接绳)。放上的东西不是"塌下来填上的"
        bool PlacedLater(int index)
        {
            var tile = Edits[index].Tile;
            for (int j = index + 1; j < Edits.Length; j++)
                if (Edits[j].Tile == tile && Edits[j].Kind != EditKind.Clear) return true;
            return false;
        }

        bool Finished(int index)
        {
            var edit = Edits[index];
            var cell = World.CellAt(edit.Tile.X, edit.Tile.Y);
            // 换薄冰(EdgeGen.IceSwapJumps):薄冰本来就能站,换成实心块以前不算放完
            if (edit.Kind != EditKind.Clear && cell.Has(NavCellFlags.ThinIce) && !edit.Cell.Has(NavCellFlags.ThinIce)) return false;
            if (edit.Kind != EditKind.Clear) return edit.Cell.Has(NavCellFlags.Rope) ? cell.Has(NavCellFlags.Rope) : cell.IsSupport;

            // 紧接着要往这格放东西时,草、藤这类(Cut)不用单独清,放下去原版就把它顶掉了;
            // 树(Axe)不行:原版不会把平台放进树干里,得先砍掉。1104 实测 (1505,308) 一格树干,规划是"砍+放",
            // 执行跳过了砍直接放,放不进去,一条 Bridge 边卡 12 次,整趟去地牢的路就断在一棵树上
            if (index + 1 < Edits.Length && Edits[index + 1].Tile == edit.Tile
                && cell.Has(NavCellFlags.Cut) && !cell.Has(NavCellFlags.Axe)) return true;
            return !cell.Has(NavCellFlags.Occupied | NavCellFlags.Solid);
        }

        protected void Use(TilePos tile, ref ExecKeys keys)
        {
            keys.Place = tile;
            keys.PlaceItem = Edge.PlaceItem;
        }

        // 一格要挥好几下,放进度要跟着时间走,否则硬方块会被当成卡住;
        // 挥了预计时间的两倍还没挖掉,进度不再涨,就是真卡住了
        protected void Dig(TileEdit edit, in BodyState body, ref ExecKeys keys)
        {
            var cell = World.CellAt(edit.Tile.X, edit.Tile.Y);
            if (_digging != NextIndex)
            {
                _digging = NextIndex;
                _swingTicks = 0;
            }
            float patience = MathF.Max(MinSwingTicks, cell.MineTicks * 2f);
            DigFresh = _swingTicks < patience;
            Advance(PlaceShare * (NextIndex + MathF.Min(1f, ++_swingTicks / patience)) / Edits.Length);

            keys.Mine = edit.Tile;
            keys.MineWithAxe = cell.Has(NavCellFlags.Axe);
            Steering.Toward(AlignedLeft(From.X), body, ref keys);
        }

        // 这一帧在挖、还没超过这一格的预计时间(挂绳往上挖一条边上百格,挖一格涨的进度不到卡住判定的门槛,见 RopeUpExec)
        protected bool DigFresh;

        protected void AddLeg(NavEdge leg) => _legs.Add(leg);

        protected void AddLeg(EdgeKind kind, AnchorPose from, AnchorPose to) =>
            AddLeg(new NavEdge { Kind = kind, From = from, To = to });

        protected AnchorPose Hang(int col, int row) => AnchorPose.OnRope(col, row, RopeSide.Center);

        protected ExecStatus RunLegs(in BodyState body, ref ExecKeys keys)
        {
            while (_index < _legs.Count)
            {
                if (_leg == null)
                {
                    _leg = EdgeExecs.For(_legs[_index]);
                    _leg.Begin(_legs[_index], _index + 1 < _legs.Count ? _legs[_index + 1] : Next, body, Profile, World);
                }

                var status = _leg.Tick(body, ref keys);
                Advance(PlaceShare + (1f - PlaceShare) * (_index + _leg.Progress) / _legs.Count);
                if (status == ExecStatus.Running) return status;
                if (status != ExecStatus.Done) return Fail(_leg.Why);
                _leg = null;
                _index++;
            }
            return ExecStatus.Done;
        }

        public override void Abort() => _leg?.Abort();
    }

    // 站在崖边铺绳再爬下去。人不动:先把绳铺到头顶够得着抓的高度,再对着绳点,原版一根根接到下端
    sealed class RopeDownExec : BuildExec
    {
        bool _built;

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (!_built)
            {
                if (NextEdit() is { } edit)
                {
                    Use(edit.Kind == EditKind.ExtendRope ? Edits[0].Tile : edit.Tile, ref keys);
                    return ExecStatus.Running;
                }

                _built = true;
                int col = Edits[0].Tile.X, end = Edge.Sweeps[0].ToFeet;
                AddLeg(EdgeKind.RopeGrab, Edge.From, Hang(col, From.Y));
                AddLeg(EdgeKind.RopeClimb, Hang(col, From.Y), Hang(col, end));
                AddLeg(EdgeKind.RopeExit, Hang(col, end), Edge.To);
            }
            return RunLegs(body, ref keys);
        }
    }

    // 从脚下往上铺绳。原版只往下接,往上每一根都要够得着,所以铺到手够不着就爬,爬够了再铺
    sealed class RopeUpExec : BuildExec
    {
        bool _built, _digNow;

        // 挂绳往上挖:正在挖的那一格还在预计时间内就不算卡住
        public override bool Reworking => base.Reworking || _digNow;

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            _digNow = false;
            if (!_built)
            {
                int col = Edits[0].Tile.X;
                if (NextEdit() is { } edit)
                {
                    if (InReach(edit.Tile, body))
                    {
                        // 挂绳往上挖(EdgeGen.RopeDigUp):井筒的格是 Clear,挂在绳上挖(不按左右,免得从绳上下来)
                        if (edit.Kind == EditKind.Clear) DigHere(edit, body, ref keys);
                        else Use(edit.Tile, ref keys);
                        return ExecStatus.Running;
                    }
                    if (body.OnRope) keys.Up = true;
                    else ReachForRope(col, body, ref keys);
                    return ExecStatus.Running;
                }

                _built = true;
                if (!body.OnRope) AddLeg(EdgeKind.RopeGrab, Edge.From, Hang(col, From.Y));
                AddLeg(EdgeKind.RopeClimb, Hang(col, body.FeetRow), Hang(col, To.Y));
                AddLeg(EdgeKind.RopeExit, Hang(col, To.Y), Edge.To);
            }
            // 挖过的井筒被塌下来的沙子填上:够得着就补挖,够不着照常爬(爬的时候到跟前再挖)
            if (Edge.TilesCleared > 0 && Refilled() is { } again && InReach(again.Tile, body))
            {
                DigHere(again, body, ref keys);
                return ExecStatus.Running;
            }
            return RunLegs(body, ref keys);
        }

        void DigHere(TileEdit edit, in BodyState body, ref ExecKeys keys)
        {
            Dig(edit, body, ref keys);
            _digNow = DigFresh;
            if (body.OnRope) { keys.Left = false; keys.Right = false; }
        }

        bool InReach(TilePos tile, in BodyState body)
        {
            var box = new PxBox(body.Left, body.Bottom - Profile.HeightPx, Profile.WidthPx, Profile.HeightPx);
            return TileReach.InRange(box, tile, Profile.TileRangeX + Profile.BlockRange, Profile.TileRangeY + Profile.BlockRange);
        }
    }

    // Bridge 和 PlaceJump:站在起点把落脚的那格放好,再走或跳过去。放的时候人不能溜走,脚下可能就是缺口
    sealed class PlaceThenGoExec : BuildExec
    {
        bool _built;

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (!_built)
            {
                if (NextEdit() is { } edit)
                {
                    // 落点是树干时规划给的是"砍+放"两步,砍那步要真挥斧子(以前这里只会放,树砍不掉就一直卡)
                    if (edit.Kind == EditKind.Clear) { Dig(edit, body, ref keys); return ExecStatus.Running; }
                    Use(edit.Tile, ref keys);
                    Steering.Toward(AlignedLeft(From.X), body, ref keys);
                    return ExecStatus.Running;
                }

                _built = true;
                AddLeg(new NavEdge
                {
                    Kind = Edge.Jump != null ? EdgeKind.Jump : EdgeKind.Walk,
                    From = Edge.From,
                    To = Edge.To,
                    Jump = Edge.Jump,
                    JumpCol = Edge.JumpCol
                });
            }
            return RunLegs(body, ref keys);
        }
    }

    // 跳起来,脚越过目标格就往脚下放,落上去。方块不能和身体重叠,所以要等脚过了格顶。
    // 放之前一直按着跳,升得越高放得越从容;这一跳没放成就落回原地再跳。
    // MineUp 先站着把头顶挖开,后面一样
    sealed class PillarUpExec : BuildExec
    {
        // 水里跳得高、落得慢,放好之后还要飘一阵。这段也要涨进度,否则会被当成卡住
        const float LandingTicks = 200f;

        float _target;
        int _landing;

        public override void Begin(NavEdge edge, NavEdge next, in BodyState body, NavProfile profile, IExecWorld world = null)
        {
            base.Begin(edge, next, body, profile, world);
            _target = AlignedLeft(From.X);
        }

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            var edit = NextEdit();
            if (edit is { Kind: EditKind.Clear } dig)
            {
                Dig(dig, body, ref keys);
                return ExecStatus.Running;
            }

            if (!body.Grounded)
            {
                keys.Jump = edit != null;
                if (edit is { } next)
                {
                    if (body.Bottom <= next.Tile.Y * NavUnits.TilePx) Use(next.Tile, ref keys);
                }
                else Advance(PlaceShare + (1f - PlaceShare) * MathF.Min(1f, ++_landing / LandingTicks));
                return ExecStatus.Running;
            }

            if (edit == null && body.FeetRow == To.Y)
            {
                if (CanHandOver(_target, body)) return ExecStatus.Done;
                Steering.Toward(_target, body, ref keys);
                return ExecStatus.Running;
            }

            if (edit != null && Steering.Settled(_target, body) && body.CanJump) keys.Jump = true;
            else Steering.Toward(_target, body, ref keys);
            return ExecStatus.Running;
        }
    }

    // 站在起点把挡路的格一格格挖掉,再走过去。挖开脚下人自己就掉下去了
    sealed class MineExec : BuildExec
    {
        bool _built;

        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys)
        {
            if (!_built)
            {
                if (NextEdit() is { } edit)
                {
                    Dig(edit, body, ref keys);
                    return ExecStatus.Running;
                }

                _built = true;
                if (Edge.Kind != EdgeKind.MineTarget)
                    AddLeg(Edge.Kind switch
                    {
                        EdgeKind.MineStairUp => EdgeKind.StepUp,
                        EdgeKind.MineDown => EdgeKind.Fall,
                        _ => EdgeKind.Walk
                    }, Edge.From, Edge.To);
            }
            if (Edge.Kind != EdgeKind.MineDown && Refilled() is { } again)
            {
                Dig(again, body, ref keys);
                return ExecStatus.Running;
            }
            return RunLegs(body, ref keys);
        }
    }

    // 新加的边种还没有执行器时走这里:不动,让上层换别的办法
    sealed class UnsupportedExec : ExecBase
    {
        public override ExecStatus Tick(in BodyState body, ref ExecKeys keys) => ExecStatus.NotSupported;
    }
}
