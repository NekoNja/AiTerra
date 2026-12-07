using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Collide = Terraria.Collision;

namespace AiTerra
{
    // 玩家物理的逐帧推演。寻路跳表、战斗走位(DodgePlanner)、摔落保护都拿它预测"按这串键会到哪"。
    // 每帧分几段,先后照原版 Player.Update:选液体参数 → 翅膀状态 → 横向跑/刹 → 跳 → 重力/飞/悬停/羽落
    // → 蜂蜜块粘滞 → 下坡贴地/下台阶/上台阶 → 地块碰撞 → 液体里位移打折 → 斜坡抬升。
    // 每一段里浮点的运算次序都对过 jump-trace(Nav/Core 跳表也照这个次序),改的时候只换结构别换次序。
    public static class PhysicsSimulator
    {
        public const int PlayerW = 20;
        public const int PlayerH = 42;
        public const float MaxRunSpeed = 3.0f;
        // 羽落:不按方向重力 ÷3,按住上 ÷10
        public const float FeatherGravityDiv = 3f, FeatherUpGravityDiv = 10f;

        // ================= PostUpdate 抓的"终值" =================
        // 原版每帧 ResetEffects 把 maxRunSpeed 打回 3、翅膀/ignoreWater/slowFall 清掉,到很靠后才把 moveSpeed 乘进跑速和加速度。
        // 规划挂在 SetControls(清完、还没乘),当场读 p.maxRunSpeed 永远是 3.0 ——
        // 向日葵"开心"(buff 146,实测 3.64/3.0 = +21%)旁边的每个计划都跑不够远。所以在 PostUpdate 抓同一帧乘完的值,两帧内都算新鲜。

        // 横向一套:跑速上限、冲刺上限(accRunSpeed)、加速度、地面减速度
        record struct RunSet(float Max, float Dash, float Accel, float Slow);
        // 起跳一套:按住能续的帧数、每帧速度
        record struct LeapSet(int Ticks, float Speed);

        static RunSet _live;     // 最近一帧(冰面、空中翅膀倍率已除回)
        static RunSet _ground;   // 最近一次站在干地上(不在水里、竖速 0、没骑坐骑)
        static RunSet _swim;     // 最近一次泡在普通水里,只用 Max/Accel
        static LeapSet _leapDry;     // 最近一次不在液体里
        static LeapSet _leapClean;   // 最近一次不在液体里、也没踩蜂蜜块
        static LeapSet _leapWater;   // 最近一次在普通水里(不是人鱼)
        static LeapSet _leapMerman;  // 最近一次以人鱼身份在水里
        static bool _leapBoostOn, _wolfOn, _onHoneyBlock, _broochOn, _waterNoDrag;
        static int _wingTicks, _wingKind;
        static uint _stampTick;

        static bool Fresh => _live.Max > 0f && Main.GameUpdateCount - _stampTick <= 2;

        // 干地的地面减速度(冰面已除回去),执行层自己乘冰面的 ×0.1
        public static float DrySlowdown => _live.Slow > 0f ? _live.Slow : 0.2f;
        public static float DryRunAccel => _live.Accel > 0f ? _live.Accel : 0.08f;

        // 地上真能跑到的横速(含"开心"、跑鞋)。钩跑收尾判落稳要用当下的值:路过向日葵上限从 3.0 变 3.64,
        // 拿出发时记的 3.0 判,240 帧认不出落地,整趟钩跑被关(11-30 传奇档)
        public static float LiveRunCap(Player p) =>
            Fresh ? Math.Max(_live.Max, _live.Dash) : Math.Max(p.maxRunSpeed, p.accRunSpeed);

        // ---------- 羽落 ----------
        // 主播 11-25 要求寻路/战斗适配羽落药水。slowFall 由 UpdateBuffs(buff 8)和 UpdateEquips(精灵诅咒 3770)每帧置上,
        // 可 ResetEffects 先清、SetControls 又排在 UpdateBuffs 前面,规划时读 p.slowFall 总是 false,所以同时认 buff 和饰品。
        // 原版重力链(翅膀没在飞、不是悬停坐骑):不按 → 重力 ÷3、落速封顶 maxFall÷3;按上 → 重力 ÷10,落速过 maxFall/5 钉回 maxFall/10;
        // 按下 = 正常。液体里一样。摔落起点每帧重置,所以按下快落也不摔
        static readonly int[] FeatherCharms = { ItemID.DjinnsCurse };
        static readonly int[] WolfCharms = { ItemID.MoonCharm, ItemID.MoonShell, ItemID.CelestialShell };

        public static bool FeatherFallOf(Player p)
        {
            if (p == null) return false;
            return p.slowFall || p.HasBuff(BuffID.Featherfall) || WearsAny(p, FeatherCharms);
        }

        // 物理上真按羽落减速:身上有羽落 且 羽落开关开(FeatherControl.Slow)。免摔判断另看 FeatherFallOf
        public static bool FeatherSlowOf(Player p) => FeatherControl.Slow && FeatherFallOf(p);

        // 饰品栏 3..9 里有没有这几种
        static bool WearsAny(Player p, int[] kinds)
        {
            int last = Math.Min(10, p.armor.Length);
            for (int slot = 3; slot < last; slot++)
            {
                Item worn = p.armor[slot];
                if (worn != null && !worn.IsAir && Array.IndexOf(kinds, worn.type) >= 0) return true;
            }
            return false;
        }

        static bool InPlainWater(Player p) => p.wet && !p.lavaWet && !p.honeyWet && !p.shimmerWet;

        public static void CaptureBaked(Player p)
        {
            bool riding = p.mount.Active;
            // 骑蜜蜂(寻路骑蜂边)、扫帚/UFO/猪鲨/海盗船(扫帚模式):只盖时间戳,数值保留没骑时的。
            // 不然刚下坐骑那帧规划读到坐骑的跑速 6、起跳 10 帧 4.0,跳表白建一次(11-16 联机一次 561 帧),游速也被记成 2。
            // 骑着时走位自己用 Params.WithHoverMount 填坐骑数值;史莱姆不在此列
            if (riding && (p.mount.Type == MountID.Bee || global::AiTerra.Nav.Game.NavSnapshot.IsBroomType(p.mount.Type)))
            {
                _stampTick = Main.GameUpdateCount;
                return;
            }

            bool standing = p.velocity.Y == 0f;
            var now = new RunSet(p.maxRunSpeed, p.accRunSpeed, p.runAcceleration, p.runSlowdown);
            if (standing && !riding && (p.slippy || p.slippy2)) now = UndoIce(now, p);
            _live = now;

            bool honeyBlock = p.sticky && !riding;
            _onHoneyBlock = honeyBlock;
            _wingTicks = p.wingTimeMax;
            _wingKind = p.wingsLogic;
            _broochOn = p.empressBrooch;
            // 猪鲨翅膀(wingSlot 26)这类 ignoreWater:水里位移不减半(11-22 OrbMP)。同样是先清后设,只能这里抓
            _waterNoDrag = (p.ignoreWater || p.trident) && !p.merman;
            _stampTick = Main.GameUpdateCount;

            // 横向参数分三份存(11-09 测试档:人鱼水里烤出 3.24/0.086,出水实际 3.39/0.09,水坑出来飞 180 帧多走 18px):
            if (!p.wet && standing && !riding)
                _ground = _live;   // 只在站稳时记:空中翅膀/冲刺会把 accRunSpeed 抬高(11-09 进水前一帧抓到 4.02/0.107)
            else if (p.wingsLogic > 0 && !standing && !riding)
                _live = UndoWingAir(_live, p);
            else if (InPlainWater(p))
                _swim = new RunSet(p.maxRunSpeed, 0f, p.runAcceleration, 0f);   // 11-16:只在水里记,别让空中值混进游速

            // 起跳:Player.jumpHeight/jumpSpeed 是静态的,Update 开头按液体重置(水 30/6.01),之后 UpdateJumpHeight 叠气球、狼人、
            // 蛙腿、女皇胸针……规划时读到的是重置后的 15/5.01(11-09 狼人实机 17 帧 -4.81,模型 15 帧 -4.61,长跳落偏一格)
            var leap = new LeapSet(Player.jumpHeight, Player.jumpSpeed);
            if (!p.wet)
            {
                _leapDry = leap;
                _leapBoostOn = p.jumpBoost;
                _wolfOn = p.wereWolf;
                if (!honeyBlock) _leapClean = leap;   // 蜂蜜块上是 ÷10 帧 ÷5 速的值,不当干地档案
            }
            else if (InPlainWater(p) && !honeyBlock)
            {
                if (p.merman) _leapMerman = leap;
                else _leapWater = leap;
            }
        }

        // 站在冰上抓到的是冰面值(11-14 冰面寻路冲过头)。原版:冰冻史莱姆块(slippy2)加速 ×0.6、减速归 0;
        // 普通冰(slippy)加速 ×0.7,没冰鞋减速 ×0.1,有冰鞋加速再 ×3.5、跑速 ×1.25。这里除回干地值,冰面减速由执行层按脚下另算
        static RunSet UndoIce(RunSet r, Player p)
        {
            if (p.slippy2)
                return r with { Accel = r.Accel / 0.6f, Slow = _ground.Slow > 0f ? _ground.Slow : 0.2f };
            if (p.iceSkate)
                return r with { Accel = r.Accel / 0.7f / 3.5f, Max = r.Max / 1.25f };
            return r with { Accel = r.Accel / 0.7f, Slow = r.Slow / 0.1f };
        }

        // 空中原版 WingAirLogicTweaks 把加速度乘翅膀倍率(悬停时 ×DownHoverAccelerationMult,悬浮板是 10)、
        // accRunSpeed 抬到翅膀上限。Step 自己会乘,这里先除回,不然悬停时 ×10 再 ×10,10 帧多走 30px(11-11 悬浮板)
        static RunSet UndoWingAir(RunSet r, Player p)
        {
            var table = ArmorIDs.Wing.Sets.Stats;
            if (p.wingsLogic >= table.Length) return r;
            var ws = table[p.wingsLogic];
            bool hover = ws.HasDownHoverStats && p.controlDown && p.controlJump && p.wingTime > 0f;
            float mult = hover ? ws.DownHoverAccelerationMult : ws.AccRunAccelerationMult;
            if (mult > 0f && mult != 1f) r.Accel /= mult;
            if (_ground.Dash > 0f) r.Dash = _ground.Dash;
            return r;
        }

        // 水里的跑速上限和加速度;没在水里待过就是 0,规划器按陆地算
        public static (float Run, float Accel) SwimRunOf() => (_swim.Max, _swim.Accel);

        // 普通水里的起跳(帧数, 速度)。没在水里抓到过就从干地推:水里 Update 开头重置 30/6.01,
        // 气球(jumpBoost)直接改成和干地一样,其余加成照叠 → 没气球就是干地 +15 帧 +1.0
        public static (int Ticks, float Speed) WetJumpOf()
        {
            if (_leapWater.Ticks > 0) return (_leapWater.Ticks, _leapWater.Speed);
            if (_leapDry.Ticks <= 0) return (30, 6.01f);
            return _leapBoostOn
                ? (_leapDry.Ticks, _leapDry.Speed)
                : (_leapDry.Ticks + 15, _leapDry.Speed + 1f);
        }

        // 人鱼的起跳:不按水重置;人鱼时原版不给狼人加成,所以去掉狼人的 +2 帧 +0.2
        public static (int Ticks, float Speed) SwimJumpOf()
        {
            if (_leapMerman.Ticks > 0) return (_leapMerman.Ticks, _leapMerman.Speed);
            if (_leapDry.Ticks <= 0) return (15, 5.01f);
            return _wolfOn
                ? (_leapDry.Ticks - 2, _leapDry.Speed - 0.2f)
                : (_leapDry.Ticks, _leapDry.Speed);
        }

        // 翅膀飞行时间上限;SetControls 时被清成 0,用 PostUpdate 抓的。骑坐骑翅膀不生效。0 = 没翅膀
        public static float WingTimeMaxOf(Player p)
        {
            if (p.mount.Active) return 0f;
            return Fresh ? _wingTicks : p.wingTimeMax;
        }

        // 原版 WingMovement 按 wingsLogic 取升力参数
        public static int WingsLogicOf(Player p) => Fresh ? _wingKind : p.wingsLogic;
        // 女皇胸针:飞行时间不减
        public static bool EndlessWingsOf(Player p) => Fresh ? _broochOn : p.empressBrooch;

        public static bool IgnoreWaterOf(Player p)
        {
            if (Fresh) return _waterNoDrag;
            bool gear = p.ignoreWater || p.trident || p.wingsLogic == 26 || p.HasBuff(BuffID.Flipper);
            return gear && !p.merman;
        }

        static float LiveMaxRun(Player p) => Fresh ? _live.Max : p.maxRunSpeed;
        static float LiveDash(Player p) => Fresh ? _live.Dash : p.accRunSpeed;
        static float LiveAccel(Player p) => Fresh ? _live.Accel : p.runAcceleration;

        // ================= 液体表 =================
        // 原版液体只改竖直那几项(重力、起跳、落速、按住帧数),横向参数不动;位移倍率(水 ×0.5、蜂蜜 ×0.25)在 Step 里另乘
        readonly record struct Medium(float Gravity, float JumpSpeed, float MaxFall, int Hold);
        static readonly Medium WaterMedium = new(0.2f, 6.01f, 5f, 30);
        static readonly Medium HoneyMedium = new(0.1f, 5.01f, 3f, 15);   // 蜂蜜不改起跳,慢全靠 ×0.25 位移

        // FromPlayer 时三份都备好:Step 每帧按身子在哪种液体里切换(跳出水面/掉进水里那一帧参数要换)。规划单线程,静态够用
        static Params _dry, _wet, _honey;
        static bool _wetReady;

        public struct Params
        {
            // 横向
            public float MaxRun, AccRunSpeed, AccRun, RunSlowdown;
            // 竖直
            public float Gravity, MaxFall;
            public float JumpSpeed;
            public int JumpHeight;   // 按住跳能续几帧:空中 15、水里 30(对过 jump-trace)
            // 羽落:Gravity/MaxFall 存原值,Step 按这一帧按上/按下再除
            public bool FeatherFall;

            // 翅膀(只给走位规划,调用方用 WithWings 从 PlannerTuning 填;FromPlayer 不填,寻路默认没翅膀)。
            // WingTimeMax 0 = 没翅膀。单位 tick、px/tick、倍率、px/tick²、px/tick、px/tick
            public float WingTimeMax, WingRunSpeed, WingAirAccelScale;
            public float WingAcceleration, WingRiseSpeed, GlideFallSpeed;
            // 原版 WingStats(11-11):空中加速倍率;悬停(悬浮板)的横速上限和加速倍率,0 = 不会悬停
            public float WingAccelMult, HoverRunSpeed, HoverAccelMult;

            // 骑悬停坐骑(11-20 扫帚模式:女巫扫帚 23、UFO 7、猪鲨坐骑 12、海盗船 44;原版 Mount.Hover,和寻路 BeePhysics 一套):
            // 空中没重力,按跳往上加速到 -MountRise,按下往下到 MountFall,都不按往 0 收;横速 MountRun/加速 MountAccel 地上空中一样;
            // 一律穿平台;MountBoost 是身高加成(碰撞箱往上长,Py 照旧按没骑时记)
            public bool MountHover;
            public float MountRun, MountAccel;
            public float MountRise, MountFall;
            public int MountBoost;

            public float HoldVY => -JumpSpeed;

            public Params WithHoverMount(int type)
            {
                var (run, accel, jumpSpeed, jumpTicks, boost) = global::AiTerra.Nav.Game.NavSnapshot.BroomStats(type);
                Params q = this;
                q.MountHover = true;
                q.MountRun = run; q.MaxRun = run; q.AccRunSpeed = run;
                q.MountAccel = accel; q.AccRun = accel;
                q.MountRise = 8f; q.MountFall = 8f;
                q.MountBoost = boost;
                q.JumpSpeed = jumpSpeed; q.JumpHeight = jumpTicks;
                q.WingTimeMax = 0f; q.HoverRunSpeed = 0f;   // 骑着翅膀不生效
                return q;
            }

            public Params WithWingStats(float accelMult, float hoverRun, float hoverAccel)
            {
                Params q = this;
                (q.WingAccelMult, q.HoverRunSpeed, q.HoverAccelMult) = (accelMult, hoverRun, hoverAccel);
                return q;
            }

            public Params WithWings(float timeMax, float runSpeed, float airAccelScale, float acceleration,
                float riseSpeed, float glideFall)
            {
                Params q = this;
                (q.WingTimeMax, q.WingRunSpeed, q.WingAirAccelScale) = (timeMax, runSpeed, airAccelScale);
                (q.WingAcceleration, q.WingRiseSpeed, q.GlideFallSpeed) = (acceleration, riseSpeed, glideFall);
                return q;
            }

            // 把另一份参数的翅膀那几项抄过来(液体切换时保住调用方填的翅膀)
            public Params WithWingsOf(in Params other)
            {
                Params q = this;
                q.WingTimeMax = other.WingTimeMax; q.WingRunSpeed = other.WingRunSpeed;
                q.WingAirAccelScale = other.WingAirAccelScale; q.WingAcceleration = other.WingAcceleration;
                q.WingRiseSpeed = other.WingRiseSpeed; q.GlideFallSpeed = other.GlideFallSpeed;
                q.WingAccelMult = other.WingAccelMult; q.HoverRunSpeed = other.HoverRunSpeed;
                q.HoverAccelMult = other.HoverAccelMult;
                return q;
            }

            // 返回人"现在"所在介质的那份;同时把干地/水/蜂蜜三份存给 Step 逐帧切换。
            // 不切的话,跳出水面或落进水里的那段弧线一直用错参数,过了水面就偏
            public static Params FromPlayer(Player p)
            {
                _dry = Dry(p);
                _wet = Liquid(p, WaterMedium);
                _honey = Liquid(p, HoneyMedium);
                _wetReady = true;
                if (p.honeyWet) return _honey;
                bool swimming = p.wet && !p.merman;
                return swimming ? _wet : _dry;
            }

            // 横向那几项取 PostUpdate 的终值(液体从不改它们),竖直取液体表;液体里地面减速一律 0.2
            static Params Liquid(Player p, Medium m) => new Params
            {
                MaxRun = LiveMaxRun(p), AccRunSpeed = LiveDash(p), AccRun = LiveAccel(p), RunSlowdown = 0.2f,
                Gravity = m.Gravity, MaxFall = m.MaxFall, JumpSpeed = m.JumpSpeed, JumpHeight = m.Hold,
                FeatherFall = FeatherSlowOf(p),
            };

            // 干地:竖直几项写死原版值(p.* 在水里读到的是水的值),起跳用抓到的干地档案(没有就 15/5.01)
            static Params Dry(Player p)
            {
                bool haveLeap = _leapDry.Ticks > 0;
                return new Params
                {
                    MaxRun = LiveMaxRun(p), AccRunSpeed = LiveDash(p), AccRun = LiveAccel(p),
                    RunSlowdown = Fresh ? _live.Slow : p.runSlowdown,
                    Gravity = 0.4f, MaxFall = 10f,
                    JumpHeight = haveLeap ? _leapDry.Ticks : 15,
                    JumpSpeed = haveLeap ? _leapDry.Speed : 5.01f,
                    FeatherFall = FeatherSlowOf(p),
                };
            }

            // 不管人在哪都给干地参数,不碰 FromPlayer 的三份缓存(寻路档案用)
            public static Params DryOf(Player p)
            {
                Params q = Dry(p);
                if (!Fresh) return q;
                if (p.wet && _swim.Max > 0f) return WithLandingFromWater(q, p);
                if (_onHoneyBlock) return WithoutHoneyBlock(q);
                return q;
            }

            // 人在水里:出水后的跑速就是水里当场烤的值(上次陆地抓的不能用 —— "开心"这种看位置的加成会变,
            // 11-09 终点旁吃着"开心"抓到 3.87/4.02,出水实际 3.24/3.39)。人鱼夜里出水一两帧就补回狼人:moveSpeed +0.05,
            // 跑速上限和加速度都乘 moveSpeed
            static Params WithLandingFromWater(Params q, Player p)
            {
                float run = _swim.Max, accel = _swim.Accel;
                if (p.merman && !Main.dayTime && WearsAny(p, WolfCharms))
                {
                    float moveSpeed = run / 3f;
                    float ratio = moveSpeed > 0f ? (moveSpeed + 0.05f) / moveSpeed : 1f;
                    run *= ratio;
                    accel *= ratio;
                }
                q.MaxRun = run;
                q.AccRun = accel;
                if (_ground.Dash > 0f) q.AccRunSpeed = _ground.Dash;
                if (_ground.Slow > 0f) q.RunSlowdown = _ground.Slow;
                return q;
            }

            // 踩在蜂蜜块上(11-19 #20):原版 sticky 跑速/加速 ×0.25、减速 ×2,起跳帧 ÷10 速 ÷5。
            // 寻路档案按干地算(除回去、起跳用上次没踩蜂蜜块的),蜂蜜块本身规划器按格另算;
            // 不然测试档蜂巢池底站一下,整趟按跑速 0.94、跳 1 帧 1.0 建表
            static Params WithoutHoneyBlock(Params q)
            {
                q.MaxRun /= 0.25f;
                q.AccRun /= 0.25f;
                q.RunSlowdown /= 2f;
                bool known = _leapClean.Ticks > 0;
                q.JumpHeight = known ? _leapClean.Ticks : 15;
                q.JumpSpeed = known ? _leapClean.Speed : 5.01f;
                return q;
            }

            public static readonly Params Default = new Params
            {
                MaxRun = MaxRunSpeed, AccRunSpeed = MaxRunSpeed, AccRun = 0.08f, RunSlowdown = 0.2f,
                Gravity = 0.4f, MaxFall = 10f, JumpSpeed = 5.01f,
            };
        }

        public struct State
        {
            public float Px, Py;          // 左上角(像素),Py 按没骑坐骑时的身高
            public float Vx, Vy;
            // Grounded:这一帧往下走被地挡住;WasWet:这一帧结束时在不在液体里(下一帧认水面)
            public bool Grounded, WasWet;
            // 剩余续跳帧;起跳那一刻所在介质的续跳上限(水 30、空中 15),0 = 这次还没起跳
            public int JumpFramesLeft, JumpHStart;
            public float WingTime;        // 剩余飞行时间(tick),Params.WingTimeMax > 0 才有意义
        }

        public struct ControlInput
        {
            public bool Left, Right;
            public bool Jump, Down;
            public float Px, Py;          // 这一帧之后的位置(左上角)
            public float Vx, Vy;          // 这一帧之后的速度(计划和执行对不上时排查用)
            public bool Up;               // 只在羽落时影响物理(慢落);走位"往上"的候选执行层会按着上
            public bool Place;            // 这一帧放平台(只给执行层,Step 不看)
            public int PlaceCx, PlaceCy;
        }

        public struct SimResult
        {
            public bool Landed, Failed;
            public State EndState;
            public List<ControlInput> Frames;
            public int Cx, Cy;
            public float MinPy;
            // 上升中(vy<0)横向被挡 / 竖直被挡的帧数
            public int WallContactFrames, CeilingContactFrames;
        }

        // ================= 单帧推演 =================

        // 这一帧翅膀/悬停的判定和横向加速参数,帧首一次算好
        readonly record struct WingMode(bool Air, bool Hover, bool Fly, bool Glide, float Cap, float Strong, float Weak);

        enum Push { RightHard, RightSoft, LeftHard, LeftSoft, Coast }

        public static State Step(State s, ControlInput input, Params ph, out bool vxClipped, out bool vyClipped,
            int slimeDescentHeightBoost = 0)
        {
            // 史莱姆下骑/悬停坐骑:碰撞箱往脚底上方长,Py 照旧按没骑时的身高
            int lift = ph.MountHover ? ph.MountBoost : 0;
            int tall = PlayerH + slimeDescentHeightBoost + lift;
            float top = s.Py - slimeDescentHeightBoost - lift;

            // 1. 介质:这一帧身子在哪就用哪份参数
            bool wet = s.WasWet, honey = false;
            int hold = s.JumpFramesLeft;
            if (_wetReady)
            {
                wet = Collide.WetCollision(new Vector2(s.Px, top), PlayerW, tall);
                honey = wet && Collide.honey;   // WetCollision 顺手设的
                // 悬停坐骑在水里竖直照样是 Mount.Hover,参数不换,只留水里位移 ×0.5
                if (!ph.MountHover) ph = (honey ? _honey : wet ? _wet : _dry).WithWingsOf(ph);
                // 按着跳冲出水面:剩余续跳直接压到空中上限的 1/5(原版不管已经用了几帧)
                int surfaceCap = ph.JumpHeight / 5;
                if (s.WasWet && !wet && hold > surfaceCap) hold = surfaceCap;
            }

            // 2. 翅膀状态(帧首判,和原版"jump==0 才接翅膀"一致)
            float wingTime = s.WingTime;
            WingMode mode = ReadWings(ph, input, s.Vy, hold, ref wingTime);

            // 3. 横向
            float vx = RunStep(s.Vx, s.Vy, input, ph, mode);

            // 4. 跳。原版 JumpMovement(设 -jumpSpeed)和重力是两步,重力每帧都加(续跳帧也加,裸人净 -4.61),分开写好让各介质各管各的
            float vy = s.Vy;
            int launchCap = s.JumpHStart;
            JumpStep(input, ph, ref vy, ref hold, ref launchCap);

            // 5. 重力 / 飞 / 悬停 / 羽落
            vy = VerticalStep(vy, s.Vy, input, ph, mode, ref wingTime, out float grav);

            // 6. 蜂蜜块粘滞(原版 StickyMovement,重力之后、移动之前):蜂蜜地板上只能爬 ≤1px/帧。
            //    蛛网不建模:蛛网反射一下就打掉,规划当可通过
            if (TouchesHoneyBlock(s.Px, top, tall)) Stick(ref vx, ref vy);

            // 7. 碰撞,原版顺序:下坡贴地 → 下台阶 → 上台阶 → TileCollision。按下(或骑扫帚)穿平台
            bool dropThrough = input.Down || ph.MountHover;
            var pos = new Vector2(s.Px, top);
            var vel = new Vector2(vx, vy);
            Vector4 hug = Collide.WalkDownSlope(pos, vel, PlayerW, tall, grav);
            pos = new Vector2(hug.X, hug.Y);
            vel = new Vector2(hug.Z, hug.W);
            float stepSpeed = 0f, gfxOffY = 0f;
            // 下台阶:原版条件就是 velocity.Y == gravity,不看蹲
            if (vel.Y == grav) Collide.StepDown(ref pos, ref vel, PlayerW, tall, ref stepSpeed, ref gfxOffY);
            // 上台阶:velocity.Y >= gravity 且没按下(按下要穿平台,上台阶会把人抬回去)
            if (vel.Y >= grav && !dropThrough) Collide.StepUp(ref pos, ref vel, PlayerW, tall, ref stepSpeed, ref gfxOffY);
            Vector2 moved = Collide.TileCollision(pos, vel, PlayerW, tall, dropThrough, dropThrough, 1);

            // 上升中撞头:续跳结束
            if (vy < 0f && Clipped(moved.Y, vel.Y)) hold = 0;

            // 8. 液体里位移打折(原版 WetCollision):没被挡的轴 ×0.5(蜂蜜 ×0.25),被挡的轴照全速;速度本身不打折,
            //    所以出水立刻恢复全速(以前把速度也压了,出水后要 18 帧才爬回 maxRun)
            float dx = moved.X, dy = moved.Y;
            if (wet)
            {
                float drag = honey ? 0.25f : 0.5f;
                if (Unclipped(moved.X, vel.X)) dx = moved.X * drag;
                if (Unclipped(moved.Y, vel.Y)) dy = moved.Y * drag;
            }
            float nx = pos.X + dx;
            float ny = pos.Y + dy;

            // 9. 原版 SlopingCollision 在挪完之后:斜坡/半砖把人往上抬。不做的话会"穿过"半砖,头顶有天花板时实际卡住
            Vector4 ramp = Collide.SlopeCollision(new Vector2(nx, ny), moved, PlayerW, tall, grav, dropThrough);
            nx = ramp.X;
            ny = ramp.Y;
            moved = new Vector2(ramp.Z, ramp.W);

            // 干地上竖速非零的史莱姆坐骑,原版再走一次只有纵向的 DryCollision(只给战斗的向下骑乘候选)
            if (slimeDescentHeightBoost > 0 && !wet && !s.WasWet && moved.Y > 0f)
            {
                Vector2 extra = Collide.TileCollision(new Vector2(nx, ny), new Vector2(0f, moved.Y), PlayerW, tall, dropThrough, dropThrough);
                ny += extra.Y;
                moved.Y = extra.Y;
            }

            vxClipped = Clipped(moved.X, vel.X);
            vyClipped = Clipped(moved.Y, vel.Y);

            // 落地那帧保留被挡下来的残余竖速(原版就是这样),这里清零会早一帧落地、每条缝漂 0.1px;下一帧重力再把它挡成 ~0
            return new State
            {
                Px = nx,
                Py = ny + slimeDescentHeightBoost + lift,
                Vx = moved.X,
                Vy = moved.Y,
                Grounded = vel.Y > 0f && vyClipped,
                JumpFramesLeft = hold,
                JumpHStart = hold > 0 ? launchCap : 0,
                WasWet = wet,
                WingTime = wingTime,
            };
        }

        static bool Clipped(float got, float wanted) => Math.Abs(got - wanted) > 0.01f;
        static bool Unclipped(float got, float wanted) => Math.Abs(got - wanted) <= 0.01f;

        // 翅膀:站地上(帧首 vy==0)飞行时间回满;空中装着翅膀时,弱加速段不再要求着地、上限抬到翅膀水平速度
        // (原版 HorizontalMovement 的 `velocity.Y==0 || wingsLogic>0`)。按住跳、本次续跳用完、在空中:有时间就飞,没有就滑翔。
        // 悬停(11-11,悬浮板这类 HasDownHoverStats,IL 核过):空中按住跳+下、还有时间 → 横速上限换成悬停速度、加速 ×悬停倍率
        static WingMode ReadWings(in Params ph, in ControlInput k, float vy0, int hold, ref float wingTime)
        {
            bool hasWings = ph.WingTimeMax > 0f;
            if (hasWings && vy0 == 0f) wingTime = ph.WingTimeMax;
            bool air = hasWings && vy0 != 0f;
            bool hover = air && ph.HoverRunSpeed > 0f && k.Jump && k.Down && wingTime > 0f;

            float cap = hover ? ph.HoverRunSpeed
                : air ? Math.Max(ph.AccRunSpeed, ph.WingRunSpeed)
                : ph.AccRunSpeed;
            float boost = hover ? ph.HoverAccelMult
                : air && ph.WingAccelMult > 0f ? ph.WingAccelMult
                : 1f;
            float strong = ph.AccRun * boost;
            float weak = strong * (air ? ph.WingAirAccelScale : 0.2f);

            bool wingHeld = air && k.Jump && hold == 0;
            return new WingMode(air, hover, wingHeld && wingTime > 0f, wingHeld && wingTime <= 0f, cap, strong, weak);
        }

        // 原版的加速/摩擦是一条 else-if 链,不是夹到上限:按着方向键但已经 ≥ maxRun 会落到摩擦那支,
        // 巡航速度在 maxRun 附近锯齿(均值 = maxRun)。直接夹住会和执行慢慢漂开
        static float RunStep(float vx, float vy0, in ControlInput k, in Params ph, in WingMode w)
        {
            Push push =
                k.Right && vx < ph.MaxRun ? Push.RightHard :
                k.Right && vx < w.Cap ? Push.RightSoft :
                k.Left && vx > -ph.MaxRun ? Push.LeftHard :
                k.Left && vx > -w.Cap ? Push.LeftSoft :
                Push.Coast;
            // 弱加速段原版要求 velocity.Y==0(帧首、加重力前的值),有翅膀在空中也行
            bool softOk = vy0 == 0f || w.Air;
            float slow = ph.RunSlowdown;
            return push switch
            {
                Push.RightHard => Toward(vx, slow, w.Strong, +1),
                Push.RightSoft => softOk ? Toward(vx, slow, w.Weak, +1) : vx,
                Push.LeftHard => Toward(vx, slow, w.Strong, -1),
                Push.LeftSoft => softOk ? Toward(vx, slow, w.Weak, -1) : vx,
                // 摩擦:地上(帧首 vy==0)全额,空中一半
                _ => Brake(vx, vy0 == 0f ? slow : slow * 0.5f),
            };
        }

        // 往 dir 方向加速;反着跑时先多刹一下
        static float Toward(float v, float slow, float acc, int dir)
        {
            if (dir > 0)
            {
                if (v < -slow) v += slow;
                return v + acc;
            }
            if (v > slow) v -= slow;
            return v - acc;
        }

        static float Brake(float v, float f) => v > f ? v - f : v < -f ? v + f : 0f;

        // 原版 JumpMovement 两种情况:起跳(velocity.Y==0 时点火)和续跳(已经在空中、jump>0)。
        // 原版 `if(velocity.Y==0) jump=0` 是续跳中落地结束,不能在起跳帧触发(起跳帧本来就 vy==0);
        // 用 launchCap 区分:0 = 还没起跳(这一帧是起跳帧),>0 = 续跳中
        static void JumpStep(in ControlInput k, in Params ph, ref float vy, ref int hold, ref int launchCap)
        {
            if (!k.Jump)
            {
                hold = 0;
                return;
            }
            if (hold <= 0) return;
            if (launchCap == 0)
            {
                // 起跳:续跳帧数按起跳介质封顶(水下规划最多给 30)
                launchCap = ph.JumpHeight;
                if (hold > ph.JumpHeight) hold = ph.JumpHeight;
                vy = -ph.JumpSpeed;
                hold--;
            }
            else if (vy == 0f)
            {
                hold = 0;   // 续跳中落地
            }
            else
            {
                vy = -ph.JumpSpeed;
                hold--;
            }
        }

        // 竖直速度这一帧的变化,grav 给出这一帧"有效重力"(羽落时是除过的,后面台阶/斜坡比较也用它)
        static float VerticalStep(float vy, float vy0, in ControlInput k, in Params ph, in WingMode w, ref float wingTime, out float grav)
        {
            grav = ph.Gravity;
            if (ph.MountHover)
            {
                vy = MountHoverVy(vy, vy0, k, ph);
            }
            else if (w.Hover)
            {
                // 原版末尾 ×0.9、落在 (−2,1) 就钉到 1e-5(停在空中,但仍算"在空中");
                // 飞行时间不按左右每帧 −0.5,按着 −1
                vy *= 0.9f;
                if (vy > -2f && vy < 1f) vy = 1e-5f;
                wingTime = Math.Max(0f, wingTime - (k.Left || k.Right ? 1f : 0.5f));
            }
            else if (w.Fly)
            {
                // 翅膀升力(净加速度,已含重力),往 -WingRiseSpeed 靠;每 tick 烧 1
                vy = vy > -ph.WingRiseSpeed
                    ? Math.Max(vy - ph.WingAcceleration, -ph.WingRiseSpeed)
                    : Math.Min(vy + ph.WingAcceleration, -ph.WingRiseSpeed);
                wingTime = Math.Max(0f, wingTime - 1f);
            }
            else if (ph.FeatherFall && !k.Down)
            {
                // 原版 `slowFall && !TryingToHoverDown` 排在翅膀滑翔前面,所以羽落时不再叠滑翔
                grav = ph.Gravity / (k.Up ? FeatherUpGravityDiv : FeatherGravityDiv);
                vy = Math.Min(vy + grav, ph.MaxFall);
            }
            else
            {
                vy = Math.Min(vy + ph.Gravity, ph.MaxFall);
                if (w.Glide && vy > ph.GlideFallSpeed) vy = ph.GlideFallSpeed;
            }

            // 羽落落速封顶在整段重力之后(原版除了蜜蜂坐骑都管)
            if (ph.FeatherFall && !ph.MountHover)
            {
                if (!k.Down && vy > ph.MaxFall / FeatherGravityDiv) vy = ph.MaxFall / FeatherGravityDiv;
                if (k.Up && vy > ph.MaxFall / 5f) vy = ph.MaxFall / 10f;
            }
            return vy;
        }

        // 原版 Mount.Hover:这一帧开始时站在地上 → 普通重力(起跳帧就是 -jumpSpeed + 重力);
        // 空中不加重力:按跳往上推到 -MountRise、按下往下推到 MountFall、都不按往 -0.001 收,超出区间每帧收回 a(差不到 a 就直接等于边界)
        static float MountHoverVy(float vy, float vy0, in ControlInput k, in Params ph)
        {
            if (vy0 == 0f) return Math.Min(vy + ph.Gravity, ph.MaxFall);
            float a = ph.MountAccel;
            float lo = -0.001f, hi = -0.001f;
            if (k.Jump)
            {
                lo = -ph.MountRise;
                vy -= a;
            }
            else if (k.Down)
            {
                vy += a;
                hi = ph.MountFall;
            }
            if (vy < lo) return lo - vy < a ? lo : vy + a;
            if (vy > hi) return vy - hi < a ? hi : vy - a;
            return vy;
        }

        // 蜂蜜块粘滞:横速夹到 ±1 再 ×0.85(|vx|>0.75)/ ×0.6;竖速夹到 [-5, 1],往上 ×0.96、往下 ×0.3
        static void Stick(ref float vx, ref float vy)
        {
            vx = Math.Clamp(vx, -1f, 1f);
            vx *= vx > 0.75f || vx < -0.75f ? 0.85f : 0.6f;
            vy = Math.Clamp(vy, -5f, 1f);
            vy *= vy < 0f ? 0.96f : 0.3f;
        }

        // 原版 Collision.StickyTiles 的蜂蜜块判定:没切斜的蜂蜜块(半砖算),块的框左右各放宽 1px,
        // 人的框往上挪 0.01,正好站在块上也算碰到
        static bool TouchesHoneyBlock(float px, float py, int height)
        {
            float y = py - 0.01f;
            int colFrom = Math.Max(0, (int)(px / 16f) - 1);
            int colTo = Math.Min(Main.maxTilesX - 1, (int)((px + PlayerW) / 16f) + 1);
            int rowFrom = Math.Max(0, (int)(y / 16f) - 1);
            int rowTo = Math.Min(Main.maxTilesY - 1, (int)((y + height) / 16f) + 1);
            for (int i = colFrom; i <= colTo; i++)
            {
                float left = i * 16f;
                if (!(px + PlayerW > left - 1f && px < left + 17f)) continue;
                for (int j = rowFrom; j <= rowTo; j++)
                {
                    Tile t = Main.tile[i, j];
                    if (!t.HasTile || t.TileType != TileID.HoneyBlock || t.Slope != SlopeType.Solid) continue;
                    float blockTop = j * 16f, blockH = 16.01f;
                    if (t.IsHalfBlock)
                    {
                        blockTop += 8f;
                        blockH -= 8f;
                    }
                    if (y + height > blockTop && y < blockTop + blockH) return true;
                }
            }
            return false;
        }

        public static State Step(State s, ControlInput input, Params ph) => Step(s, input, ph, out _, out _);

        public static State Step(State s, ControlInput input) => Step(s, input, Params.Default);

        // ================= 整段推演 =================

        public static SimResult SimulateJump(State start, int dirSign, int holdFrames, Params ph, int maxFrames = 120)
            => Roll(start, dirSign, holdFrames, true, ph, maxFrames);

        public static SimResult SimulateJump(State start, int dirSign, int holdFrames, int maxFrames = 120)
            => SimulateJump(start, dirSign, holdFrames, Params.Default, maxFrames);

        public static SimResult SimulateFall(State start, int dirSign, Params ph, int maxFrames = 120)
            => Roll(start, dirSign, 0, false, ph, maxFrames);

        public static SimResult SimulateFall(State start, int dirSign, int maxFrames = 120)
            => SimulateFall(start, dirSign, Params.Default, maxFrames);

        // 一直按着 dirSign 方向,前 hold 帧按跳,直到 hold 帧之后落地或帧数用完。
        // 跳(trackJump)额外记每帧位置、最高点、上升中撞墙/撞头的帧数;落(只按方向)这些都不记
        static SimResult Roll(State s, int dirSign, int hold, bool trackJump, Params ph, int maxFrames)
        {
            var frames = new List<ControlInput>();
            float highest = s.Py;
            int wallHits = 0, ceilingHits = 0;
            if (trackJump) s.JumpFramesLeft = hold;

            for (int f = 0; f < maxFrames; f++)
            {
                var keys = new ControlInput { Right = dirSign > 0, Left = dirSign < 0, Jump = f < hold };
                bool rising = s.Vy < 0f;
                s = Step(s, keys, ph, out bool hitSide, out bool hitHead);
                if (trackJump)
                {
                    keys.Px = s.Px;
                    keys.Py = s.Py;
                    if (s.Py < highest) highest = s.Py;
                    if (rising && hitSide) wallHits++;
                    if (rising && hitHead) ceilingHits++;
                }
                frames.Add(keys);
                if (f > hold && s.Grounded)
                {
                    var landed = Outcome(s, frames, trackJump, highest, wallHits, ceilingHits);
                    landed.Landed = true;
                    landed.Cx = (int)((s.Px + PlayerW * 0.5f) / 16f);
                    landed.Cy = (int)((s.Py + PlayerH) / 16f) - 1;
                    return landed;
                }
            }
            var failed = Outcome(s, frames, trackJump, highest, wallHits, ceilingHits);
            failed.Failed = true;
            return failed;
        }

        static SimResult Outcome(State end, List<ControlInput> frames, bool trackJump, float highest, int walls, int ceilings)
        {
            var r = new SimResult { EndState = end, Frames = frames };
            if (trackJump)
            {
                r.MinPy = highest;
                r.WallContactFrames = walls;
                r.CeilingContactFrames = ceilings;
            }
            return r;
        }
    }
}
