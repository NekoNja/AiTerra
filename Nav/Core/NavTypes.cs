using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 导航核心的基础类型。这里不引用 Terraria,规则和搜索才能脱离游戏离线跑,世界和玩家数据由适配层填进来。
    //
    // 【1.4.4待核实】= 数值或规则取自 1.3.5.3 反编译或更早的源码,还没和本机 1.4.4 的函数体对过。
    // 搜这个标记就能列出全部待核实项。

    public static class NavUnits
    {
        public const int TilePx = 16;

        // 用户定的硬上限,不随 extraFall 放宽。游戏自身的伤害阈值是另一回事
        public const int MaxUnprotectedFallTiles = 20;
    }

    public readonly record struct TilePos(int X, int Y)
    {
        public static TilePos FromWorld(WorldPx p) => new(
            (int)MathF.Floor(p.X / NavUnits.TilePx),
            (int)MathF.Floor(p.Y / NavUnits.TilePx));

        public WorldPx TopLeft => new(X * NavUnits.TilePx, Y * NavUnits.TilePx);
        public WorldPx Center => new(
            X * NavUnits.TilePx + NavUnits.TilePx / 2f,
            Y * NavUnits.TilePx + NavUnits.TilePx / 2f);
    }

    public readonly record struct WorldPx(float X, float Y)
    {
        public TilePos ToTile() => TilePos.FromWorld(this);
    }

    // 轴对齐像素框。Right/Bottom 不含边界:贴着格线不算碰到下一格
    public readonly record struct PxBox(float Left, float Top, float Width, float Height)
    {
        public float Right => Left + Width;
        public float Bottom => Top + Height;
    }

    public enum PoseKind : byte { Ground, Rope }

    // 挂绳时碰撞箱在绳的哪一侧。Left/Right 说的是碰撞箱的位置,不是绳的位置
    public enum RopeSide : byte { None, Center, Left, Right }

    // 搜索节点:只表示能稳定停住的姿态,速度留在边内的仿真里,所以这里只有整数格。
    //   Ground:Tile.X = 碰撞箱左列,Tile.Y = 脚所在行。
    //   Rope:  Tile.X = 绳所在列,  Tile.Y = 脚所在行(名义值,实际位置由绳决定)。
    public readonly record struct AnchorPose(TilePos Tile, PoseKind Kind, RopeSide Side)
    {
        // 挂绳时碰撞箱相对绳中心的横向偏移,核对过 tModLoader 2026.8 的 FindPulley
        public const int RopeSideOffsetPx = 6;

        public static AnchorPose OnGround(int leftCol, int feetRow) =>
            new(new TilePos(leftCol, feetRow), PoseKind.Ground, RopeSide.None);

        public static AnchorPose OnRope(int ropeCol, int feetRow, RopeSide side)
        {
            if (side == RopeSide.None)
                throw new ArgumentOutOfRangeException(nameof(side), "挂绳姿态必须指定一侧");
            return new AnchorPose(new TilePos(ropeCol, feetRow), PoseKind.Rope, side);
        }

        // 这个姿态的名义碰撞箱。只对对齐姿态成立,运动中要用真实像素框
        public PxBox BodyBox(NavProfile profile)
        {
            float top = (Tile.Y + 1) * NavUnits.TilePx - profile.HeightPx;
            float left;
            if (Kind == PoseKind.Ground)
            {
                float slack = profile.BodyCols * NavUnits.TilePx - profile.WidthPx;
                left = Tile.X * NavUnits.TilePx + slack / 2f;
            }
            else
            {
                float center = Tile.X * NavUnits.TilePx + NavUnits.TilePx / 2f - profile.WidthPx / 2f;
                left = Side switch
                {
                    RopeSide.Left => center - RopeSideOffsetPx,
                    RopeSide.Right => center + RopeSideOffsetPx,
                    _ => center
                };
            }
            return new PxBox(left, top, profile.WidthPx, profile.HeightPx);
        }
    }

    // 目标。Requested 是调用方的原始坐标,整次任务不可替换,解析出的落点另外记录和返回。
    public abstract record NavGoal(TilePos Requested);

    // 站到这格:Requested 是脚所在行,不做任何吸附
    public sealed record StandAt(TilePos Requested) : NavGoal(Requested);

    // 站到能操作这格的位置就算到,如开箱子
    public sealed record ReachTile(TilePos Requested, bool Interaction = false) : NavGoal(Requested);

    // 这格被挖空才算到,人不必站上去
    public sealed record MineTile(TilePos Requested) : NavGoal(Requested);

    // 找半径内最近的站位。必须显式请求,半径有限,搜索不穿实心块
    public sealed record NearestStand(TilePos Requested, int Radius) : NavGoal(Requested)
    {
        public int Radius { get; init; } = Radius > 0
            ? Radius
            : throw new ArgumentOutOfRangeException(nameof(Radius), "半径必须大于 0");
    }

    public enum HookChainKind : byte { Drop, Swap, Both }

    // 规划用的玩家能力快照,由适配层从真实 Player 读取。默认值只供离线测试。
    public sealed record NavProfile
    {
        // 【1.4.4待核实】默认 20×42。坐骑等状态可能改变尺寸
        public int WidthPx { get; init; } = 20;
        public int HeightPx { get; init; } = 42;

        // 【1.4.4待核实】物理默认值取自 1.3.5.3,实际值会受装备和状态影响
        public float Gravity { get; init; } = 0.4f;
        public float MaxFallSpeed { get; init; } = 10f;
        public float MaxRunSpeed { get; init; } = 3f;
        public float SprintSpeed { get; init; }
        public float RunSlowdown { get; init; } = 0.2f;
        public float GroundSpeed => MathF.Max(MaxRunSpeed, SprintSpeed);
        public float RunAcceleration { get; init; } = 0.08f;
        public int JumpHeightTicks { get; init; } = 15;
        public float JumpSpeed { get; init; } = 5.01f;

        // 【1.4.4待核实】范围不是固定值。物品自身的 tileBoost 由放置规则另算
        public int TileRangeX { get; init; } = 5;
        public int TileRangeY { get; init; } = 4;
        public int BlockRange { get; init; }

        public int PickPower { get; init; }
        public int AxePower { get; init; }

        // 玩家盖的东西也能挖。只有不挖就出不去时才开
        public bool DigBuilt { get; init; }
        // 贴水的格也能挖(TileRules.NoWetDig 的例外)。只有人已经泡在水坑里、不挖就一步都出不去时才开(11-23,见 RoutePlanner.Plan)
        public bool WetDig { get; init; }

        // 【一条路最多挖几格】(11-19 地下狩猎:每只怪挖穿的格数有上限,主播建议 40)。0 = 不限(平时都是 0)。
        // 搜索时标签累计挖掉的格数超过它的边直接不要(LabelSearch.Expand),不是搜完再判;不参与跳表缓存(不是运动参数)
        public int DigCap { get; init; }
        // 挖着过去和走现成的路按耗时一起比,不先"光走"(RoutePlanner.Route 的 needsTools)。只有地下狩猎开(11-19)
        public bool PreferDig { get; init; }

        // NoFallDmg 是装备即豁免。有翅膀也算豁免(11-07 主播定:有翅膀就摔不疼,下落不进判定)
        public bool NoFallDmg { get; init; }
        public bool HasWings => WingTimeMax > 0;
        // 【羽落】(11-25,羽落药水 buff / 精灵诅咒,见 PhysicsSimulator.FeatherFallOf)。原版每帧重置摔落起点 = 摔不疼;
        // 不按下时重力 ÷3、下落封顶 ÷3:适配层(NavSnapshot.Calm)已经把 Gravity/MaxFallSpeed 除好了,跳表照常用这两个数。
        // 所以羽落时翅膀滑翔不再另乘 1/3(原版羽落分支排在滑翔前面,两者一样是 ÷3,不叠),水里/蜂蜜的常数要乘 FallMult
        public bool FeatherFall { get; init; }
        public float FallMult => FeatherFall ? 1f / 3f : 1f;
        public float GlideMult => FeatherFall ? 1f : 1f / 3f;
        // 【二段跳/飞毯破摔】(11-14 主播:"这些物品在一定程度上我希望可以防止坠落伤害")。原版竖直速度 ≤0 的帧重置摔落起点,
        // 飞毯生效的帧也重置:落地前几行按跳(二段跳或飞毯)就摔不疼,执行在 FallGuard.BreakFall。规划时当免摔
        public bool FallBreaker => ExtraJumps || HasCarpet;
        public bool FallImmune => NoFallDmg || HasWings || FallBreaker || FeatherFall;

        // 翅膀(原版 Player.WingMovement / WingAirLogicTweaks,0 = 没翅膀)。
        // 按住跳超过 JumpHeightTicks 后进入飞行:不加重力,每帧 vy -= WingAscent;下落中再减 WingFallBrake,
        // 上升慢于 JumpSpeed*WingSlowRiseFrac 时再减 WingSlowRise,升速封顶 JumpSpeed*WingMaxRiseMult;每帧烧 1 点飞行时间
        public int WingTimeMax { get; init; }
        public float WingAscent { get; init; } = 0.1f;
        public float WingFallBrake { get; init; } = 0.5f;
        public float WingMaxRiseMult { get; init; } = 1.5f;
        public float WingSlowRiseFrac { get; init; } = 0.5f;
        public float WingSlowRise { get; init; } = 0.1f;
        // 空中水平:带翅膀时弱加速段不要求着地,上限取翅膀的 AccRunSpeedOverride 和装备的较大者,加速度乘倍率
        public float WingRunSpeed { get; init; }
        public float WingAccelMult { get; init; } = 1f;
        // 悬停(11-11 悬浮板,原版 WingStats.HasDownHoverStats):空中按住跳+下、还有飞行时间 → 横速上限 HoverRunSpeed、
        // 加速度 ×HoverAccelMult,纵向钉住不升不降;飞行时间按着左右每帧 −1、不按 −0.5。0 = 这对翅膀不会悬停
        public float HoverRunSpeed { get; init; }
        public float HoverAccelMult { get; init; }
        public bool CanHover => HasWings && HoverRunSpeed > 0f;
        // 有能用的二段跳(云朵瓶之类)。空中再按跳会先触发二段跳,不是续飞,飞行表不生成复飞原语
        public bool ExtraJumps { get; init; }
        // 二段跳按住能维持上升的帧数(原版 ExtraJumpLoader.PerformJump:jump = (int)(jumpHeight × 时长倍率),云朵瓶 0.75)。0 = 没有
        public int ExtraJumpTicks { get; init; }
        // 二段跳生效期间(还按着、jump 计数没到 0)原版 ExtraJump.UpdateHorizontalSpeeds 给的跑速上限/加速度倍率(11-22 核对源码):
        // 沙暴瓶 ×2/×1.5、暴雪瓶 ×1.5/×3、放屁罐 ×1.75/×3、海啸瓶 ×1.25/×1.5、云朵瓶 不变。钩跑(HookSprint)用
        public float ExtraJumpRunMult { get; init; } = 1f;
        public float ExtraJumpAccMult { get; init; } = 1f;
        // 从钩爪上按跳(GrappleMovement):tML 原样 = 拉力竖直分量恰好 0 才跳半跳;Port145 rework-gear-move-grapplejump 开着 = 1.4.5 规则
        // (原速度 <2 才跳满跳、钩在地上要按上)。两种在快速拉动中按跳都只是松钩(vy+0.01),钩跑只在快速拉动时松,两种都不会白跳
        public bool GrappleJump145 { get; init; }
        // 钩跑能用这只钩爪:普通"拉过去"的钩(不是失谐传送、静止钩、反重力钩、松鼠钩这些不拉人的)
        public bool HookPulls { get; init; } = true;
        // 魔法飞毯(原版 Player.CarpetMovement,11-14 IL 核对):空中、跳跃计数 0、二段跳用完、翅膀时间 0 时按住跳,
        // 每帧把竖直速度抵到 -(重力+1e-6),加重力后几乎不动;共 CarpetTicks 帧(300),落地才回满;
        // 生效时横向加速 ×1.25、跑速上限 ×1.5,空中也能自动迈一格台阶(StepUp);每帧重置摔落起点
        public bool HasCarpet { get; init; }
        // 骑着史莱姆(NavSnapshot.SlimeMounted 设)。规划给它的跳落打折,见 Search.MoveBonus
        public bool OnSlime { get; init; }
        public const int CarpetTicks = 300;

        // 【冲刺】(11-16,克苏鲁之盾这类;原版 Player.DashMovement IL 核对)。起冲那帧横速 = ±DashSpeed(地上、空中都行,竖直不变);
        // 之后每帧:|vx| > DashCap 就 ×DashDecay,否则 > max(加速靴速, 跑速) 就 ×DashDecay2,再不然冲刺结束:横速钉到 ±max(加速靴速, 跑速),
        // 冷却 DashCooldown 帧。克苏鲁之盾 14.5/12/0.985/0.94/30;忍者装备 16.9/12/0.992/0.96/20。0 = 没有冲刺
        public float DashSpeed { get; init; }
        public float DashCap { get; init; } = 12f;
        public float DashDecay { get; init; } = 0.985f;
        public float DashDecay2 { get; init; } = 0.94f;
        public int DashCooldown { get; init; } = 30;
        public bool HasDash => DashSpeed > 0f;

        // 【蜜蜂坐骑】(11-16,涂蜜护目镜;原版 Mount.Hover IL 核对 + Test2 逐帧实测)。坐骑栏里是它、没骑着时,飞行表里多一类"骑蜂飞"原语:
        // 站着骑上 → 按跳起飞 → 松开悬停 → 按下降落 → 落地下坐骑。骑着在空中是悬停物理,和翅膀完全不同:
        //   起跳那帧 vy=-BeeJumpSpeed 再加重力,之后 BeeJumpTicks 帧 vy=-BeeJumpSpeed 再减 BeeAccel;
        //   在空中(不加重力)按跳 vy -= BeeAccel,上限 -BeeRiseCap;按下 vy += BeeAccel,上限 BeeFallCap;
        //   什么都不按,vy 每帧往 0 收 BeeAccel(悬停,不会往下掉)。空中横速上限 BeeRun、加速 BeeAccel。
        //   飞行时间 BeeFlyTicks(320,落地松开跳才回满),用完以后越飞越累,模型只用飞行时间内的
        public int BeeFlyTicks { get; init; }
        public float BeeAccel { get; init; } = 0.16f;
        public float BeeRiseCap { get; init; } = 8f;
        public float BeeFallCap { get; init; } = 8f;
        public float BeeRun { get; init; } = 6f;
        public float BeeJumpSpeed { get; init; } = 4f;
        public int BeeJumpTicks { get; init; } = 10;
        public int BeeHeightPx { get; init; } = 58;
        // 疲劳(飞行时间用完后每帧涨 BeeFatigueRate,到 BeeFatigueMax 累满):原版 Mount.Hover 每帧涨 max(0.25, 重力/0.4),
        // 羽落再 ÷3。累满前还能飞(越来越慢、越难升),一共能飞约 10 秒,羽落能更久
        public float BeeFatigueRate { get; init; } = 1f;
        public int BeeFatigueMax { get; init; } = 320;
        public bool HasBee => BeeFlyTicks > 0;
        // 【无限飞的悬停坐骑:女巫扫帚/宇宙车钥匙(UFO)/虾松露(猪鲨)/黑斑(海盗船)】(11-20 主播"女巫扫帚模式")。
        // 原版和蜜蜂是同一个 Mount.Hover(usesHover),但 DoesHoverIgnoresFatigue 里有 7/12/23/44:飞行时间、疲劳都不扣,一直飞;
        // 碰撞时 Player.Update 对这几只一律 fallThrough(上下都穿平台,站不到平台上)。
        // 巡航时把 Bee* 那套参数换成这只坐骑的(NavSnapshot.BroomProfile),BeeCruiseSim/BeeCruiseFlight 共用:
        // BeeMount = 骑哪只坐骑;BeeTireless = 不扣飞行时间不累;BeePlatThrough = 一律穿平台。
        // HasBroom = 身上有这类坐骑、/broom_mode 开着(跳跃表不受影响,只有巡航用)
        public int BeeMount { get; init; } = 5;
        public bool BeeTireless { get; init; }
        public bool BeePlatThrough { get; init; }
        public int BroomMount { get; init; } = -1;
        public bool HasBroom => BroomMount >= 0;
        // 【羽翼史莱姆(明胶后座,坐骑 50)】(11-18 主播:"加入到寻路和战斗当中")。HasPillion = 身上有明胶后座;
        // Pillion = 这份档案是"骑着它飞"的那份(NavSnapshot.PillionProfile):身高、起跳、上升 5.44、飞 80 帧、下落 3.34 都按坐骑填,翅膀巡航那套仿真和执行直接用
        public bool HasPillion { get; init; }
        public bool Pillion { get; init; }

        // 强风(windPushed buff,11-14 IL 核对 Player.HorizontalMovement):基础推力 w = sign(风速)×0.06,|风速|>0.5 再 ×1.37;
        // 空中 ×1.5;按着方向键 ×0.8 并限 ±0.072。横向加减速算完以后:速度在 w 的"逆风那边"就 +w,但不推过 w
        // (所以顺风没加成,逆风时空中加速只剩 0.08-0.072)。0 = 没风。只取 5 个离散值,跳表不会每帧重建
        public float Wind { get; init; }

        // 水里(11-09 IL 核对 Player.Update / JumpMovement / WaterCollision / Collision.WetCollision,见 JumpTable.Swim.cs)。
        // 普通水:重力 0.2、下落封顶 5.01、起跳 30 帧 6.01(有气球是 20/6.51,其余加成照叠),每帧只走速度的一半;翅膀照常飞。
        // 人鱼(戴海神/月亮/天界贝壳进水就变,Merman):重力 0.3、下落封顶 7.01、起跳参数不按水重置、也没有狼人加成,全速移动;
        // 按住跳 jump 计数不减,一直以起跳速度往上游;翅膀飞不起来(jump 到不了 0)。出水那一帧 jump 截到 jumpHeight/5
        public bool Merman { get; init; }
        public int WetJumpTicks { get; init; }      // 0 = 按干地推:没气球 +15 帧、+1.0
        public float WetJumpSpeed { get; init; }
        public int SwimJumpTicks { get; init; }     // 人鱼;0 = 同干地
        public float SwimJumpSpeed { get; init; }
        // 水里的跑速上限和加速度(PostUpdate 在水里时烘焙的;0 = 同陆地)。11-09 人鱼水里 3.24/0.086,陆地 3.39/0.09。
        // 人鱼形态原版不走 WingAirLogicTweaks(Player.Update 判了 !merman),水里横速不会冲过跑速上限
        public float SwimRunSpeed { get; init; }
        public float SwimRunAccel { get; init; }

        // 【憋气】(11-22 游过深水)。原版 Player.CheckDrowning(1.4.5.8 核对):头(Collision.DrownCollision:头顶往上 2px 起 10×12 的框)
        // 泡在水里时 breathCD 每帧 +1,到 breathCDMax(7;拿着呼吸芦苇 ×2、潜水头盔 ×6)掉 1 点气;头一出水每帧回 3 点。
        // breathMax 200 → 满气能憋 200×7 = 1400 帧(约 23 秒)。BreathTicks = 满气能憋几帧,0 = 不用换气(鱼鳃、人鱼);
        // BreathLeftTicks = 规划开始时还剩几帧,-1 = 满。规划只让一条路在水下连续待 SwimBreathShare 以内(LabelSearch)
        public int BreathTicks { get; init; } = 1400;
        public int BreathLeftTicks { get; init; } = -1;
        // 这份档案是"水下跳跃表"用的缩放物理(JumpTable.WetProfile 生成):水里每帧只走速度的一半,
        // 等价于重力、跳速、跑速、加减速都减半的干地物理。表里的原语标 JumpPrim.Underwater,只在整条轨迹都泡在水里时成立
        public bool WetMotion { get; init; }
        // 水里位移不减半(原版 ignoreWater / trident:猪鲨翅膀、脚蹼药水、三叉戟,走 DryCollision)。重力 0.2、落速 5.01、
        // 起跳 30 帧 6.01 照旧是水里的,只是 position += velocity 全量。11-22 OrbMP 猪鲨翅膀的人按减半建的水下跳每次飞过头 4 格
        public bool WaterFullMove { get; init; }
        // 冰鞋(冰鞋/霜花靴/泰拉闪耀靴,原版 iceSkate):落到薄冰上不砸碎(Player.CheckIceBreak 只在 !iceSkate 时跑),见 NavCellFlags.ThinIce
        public bool IceSkate { get; init; }

        // 钩爪(原版 Projectile AI_007 / Player.GetGrapplingForces)。HookRangePx 0 = 没钩爪。
        // 钩头从人中心朝鼠标以 HookShootSpeed 飞,碰到第一格实心(平台也算)就挂住;挂住后人中心以 HookPullSpeed 直线拉向钩点
        public float HookRangePx { get; init; }
        public float HookShootSpeed { get; init; } = 12f;
        public float HookPullSpeed { get; init; } = 11f;
        // 钩头碰撞框边长(像素)。宝石钩 18;别的钩爪从游戏里读弹幕尺寸(11-07 测试存档:按 18 算挂点比实际低 2 格)
        public float HookSizePx { get; init; } = 18f;
        // 失谐钩爪(弹幕 935):钩头一挂上就把人传送过去。原版 Player.DoQueenSlimeHookTeleport(11-10 核对 IL):
        // 从人现在的位置朝钩头中心每步 12 像素、过物块碰撞地走 150 步,走到哪传到哪 —— 等于把"拉过去"一帧做完
        public bool HookTeleports { get; init; }
        // 挂着再打一钩(连钩)时旧钩怎么办,原版三类(11-16 核对 QuickGrapple / AI_007 IL):
        //   Drop:单钩类(ProjectileID.Sets.SingleGrappleHook:钩爪、宝石钩这些)出手那一帧旧钩就收掉,人在新钩飞的时候往下掉
        //   Swap:双钩(弹幕 73/74)出手时旧钩不收、人还挂着;新钩挂上时把别的挂住的钩收掉,只往新钩拉
        //   Both:其余多钩类(蛛丝钩、常春藤……)旧钩不收,两钩都挂着,往挂住的钩头中心的平均拉
        public HookChainKind HookChain { get; init; } = HookChainKind.Drop;
        public bool HookSingle => HookChain == HookChainKind.Drop;
        public bool HasHook => HookRangePx > 0f;

        // 只记录,不放宽 MaxUnprotectedFallTiles
        public int ExtraFallTiles { get; init; }

        // 碰烫的方块不怕:有 fireWalk(黑曜石骷髅这类饰品、黑曜石皮 buff),或者身上带着黑曜石皮药水
        // (碰着了 AutoConsume 会喝)。false 时规划器绕开贴着烫方块的落脚点
        public bool FireSafe { get; init; } = true;

        // 对齐姿态占的列数和行数。默认 2×3,其他像素偏移下可能多跨一列或一行
        public int BodyCols => (WidthPx + NavUnits.TilePx - 1) / NavUnits.TilePx;
        public int BodyRows => (HeightPx + NavUnits.TilePx - 1) / NavUnits.TilePx;
    }

    // 按 itemType 计数的不可变库存。类型升序排列且不存 0,相同内容必然得到相同的数组。
    public sealed class ResourceVector : IEquatable<ResourceVector>
    {
        public static readonly ResourceVector Empty = new(Array.Empty<int>(), Array.Empty<int>());

        readonly int[] _types;
        readonly int[] _counts;

        ResourceVector(int[] types, int[] counts)
        {
            _types = types;
            _counts = counts;
        }

        // 同一 itemType 可以出现多次(背包里的多堆),这里会合并
        public static ResourceVector From(IEnumerable<KeyValuePair<int, int>> stacks)
        {
            var sum = new SortedDictionary<int, int>();
            foreach (var (itemType, count) in stacks)
            {
                if (count < 0)
                    throw new ArgumentOutOfRangeException(nameof(stacks), $"itemType {itemType} 数量为负");
                if (count == 0) continue;
                sum.TryGetValue(itemType, out int have);
                sum[itemType] = checked(have + count);
            }
            if (sum.Count == 0) return Empty;

            var types = new int[sum.Count];
            var counts = new int[sum.Count];
            sum.Keys.CopyTo(types, 0);
            sum.Values.CopyTo(counts, 0);
            return new ResourceVector(types, counts);
        }

        public int KindCount => _types.Length;

        public int this[int itemType]
        {
            get
            {
                int i = Array.BinarySearch(_types, itemType);
                return i >= 0 ? _counts[i] : 0;
            }
        }

        public IEnumerable<KeyValuePair<int, int>> Items
        {
            get
            {
                for (int i = 0; i < _types.Length; i++)
                    yield return new KeyValuePair<int, int>(_types[i], _counts[i]);
            }
        }

        // 每种物品都不少于 need。支配比较也用它
        public bool Covers(ResourceVector need)
        {
            int i = 0;
            for (int j = 0; j < need._types.Length; j++)
            {
                while (i < _types.Length && _types[i] < need._types[j]) i++;
                if (i == _types.Length || _types[i] != need._types[j] || _counts[i] < need._counts[j])
                    return false;
            }
            return true;
        }

        // 支配比较用:每种物品按 min(数量, plenty) 比。两边都还有 plenty 个以上就当一样多。
        // 1105 地牢大空屋里垫方块往上爬,土有 2530 块,"剩 2525 便宜点"和"剩 2520 贵一点"互不支配,
        // 每个站位上的标签按放了几块排成一长串,40 万次展开都搜不到屋顶
        public bool CoversSaturated(ResourceVector need, int plenty)
        {
            int i = 0;
            for (int j = 0; j < need._types.Length; j++)
            {
                int want = Math.Min(need._counts[j], plenty);
                if (want <= 0) continue;
                while (i < _types.Length && _types[i] < need._types[j]) i++;
                if (i == _types.Length || _types[i] != need._types[j] || Math.Min(_counts[i], plenty) < want)
                    return false;
            }
            return true;
        }

        // 库存不足时返回 false,rest 保持为当前库存
        public bool TryTake(ResourceVector need, out ResourceVector rest)
        {
            rest = this;
            if (!Covers(need)) return false;
            if (need.KindCount == 0) return true;

            var types = new List<int>(_types.Length);
            var counts = new List<int>(_types.Length);
            int j = 0;
            for (int i = 0; i < _types.Length; i++)
            {
                int left = _counts[i];
                if (j < need._types.Length && need._types[j] == _types[i]) left -= need._counts[j++];
                if (left == 0) continue;
                types.Add(_types[i]);
                counts.Add(left);
            }
            rest = types.Count == 0 ? Empty : new ResourceVector(types.ToArray(), counts.ToArray());
            return true;
        }

        public bool Equals(ResourceVector other) =>
            other is not null
            && _types.AsSpan().SequenceEqual(other._types)
            && _counts.AsSpan().SequenceEqual(other._counts);

        public override bool Equals(object obj) => obj is ResourceVector other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            for (int i = 0; i < _types.Length; i++)
                hash = unchecked(hash * 31 + _types[i] * 397 + _counts[i]);
            return hash;
        }
    }

    // 允许活动的行范围。Top 是最高一行,Y 向下增大,所以 Top <= Bottom。
    // 绑定任务的原始起终点,重规划时不重算。
    public readonly struct NavEnvelope
    {
        public readonly int Top;
        public readonly int Bottom;

        public NavEnvelope(int top, int bottom)
        {
            if (top > bottom)
                throw new ArgumentOutOfRangeException(nameof(top), "Top 不能低于 Bottom");
            Top = top;
            Bottom = bottom;
        }

        public bool Contains(int minY, int maxY) => minY >= Top && maxY <= Bottom;

        public int Excursion(int y) => y > Bottom ? y - Bottom : y < Top ? Top - y : 0;

        // 带内的边都行。人已在带外(击退、战斗)时,只允许不增加越界量的边,否则永远回不来
        public bool AllowsEdge(int fromY, int minY, int maxY) =>
            Contains(minY, maxY) || Math.Max(Excursion(minY), Excursion(maxY)) <= Excursion(fromY);
    }

    public enum SearchStatus : byte
    {
        Complete,           // 找到了到达目标的完整路线
        BudgetExceeded,     // 超预算,不代表不可达
        Exhausted,          // 当前边界和动作模型内已穷尽,也只在这个范围内成立
        MapIncomplete,      // 碰到未知格,无法下结论
        ExecutionMismatch,  // 执行和模型不符,先修模型或重新观察
        Cancelled
    }

    public enum DominanceMode : byte
    {
        ExactEdits,   // 地形修改相同才比较。V1 默认
        IgnoreEdits   // 近似模式,可能丢可行路线,搜索耗尽不能当不可达证明
    }

    public enum CostEventKind : byte
    {
        Ticks,        // Amount = 实际预计耗时
        ActionStart,  // 一次真实发生的动作启动,Amount = 1
        ItemUse,      // 消耗物品,ItemType 必填,Amount = 数量
        TileCleared,  // 清掉一格,Amount = 这一格的耗时
        FallLanding,  // 一次完整下落的落地,Amount = 总下落行数
        HazardCleared,// 清掉一格刺,Amount = 格数。价格表里默认不额外加价,挖刺和挖普通砖一样
        BlockPlaced,  // 放下一块方块或平台(垫柱子、铺桥、垫脚跳),Amount = 块数。和 ItemUse 分开:那是材料钱,这是"动了世界"的罚
        RopeLine,     // 新放一根绳(不管多长),Amount = 1。续在已有绳上、一格没新放的不算
        WetBlockPlaced // 放进水里、或者紧贴水面上方的方块/平台(水面铺桥、水底垫柱子),Amount = 块数。和 BlockPlaced 同时记,另外加价(11-22:能游就不搭)
    }

    // 费用按真实发生的原子事件算:同一段物理过程换一种宏边分组,总价不能变
    public readonly record struct CostEvent(CostEventKind Kind, int Amount, int ItemType = 0);

    // 跨重规划累计的状态都放这里,重规划时不能清零
    public readonly record struct CostContext(
        ResourceVector StockAtJobStart,
        ResourceVector StockBefore,
        int TilesClearedBefore);

    public interface ICostModel
    {
        string Name { get; }

        // 返回值单位是 tick,必须有限且不小于 0
        float Score(ReadOnlySpan<CostEvent> events, in CostContext context);
    }

    public interface IEnvelopePolicy
    {
        string Name { get; }

        // 只在任务开始时调用一次
        NavEnvelope Create(TilePos requestedStart, TilePos requestedGoal);

        // 带内软惩罚,单位 tick。feetRows 是边内部依次经过的行,不能只给首尾
        float PenaltyTicks(ReadOnlySpan<int> feetRows, in NavEnvelope envelope, int goalY);

        // 只有 Exhausted 才能放宽。放宽后的搜索必须拿到完整路线,半成品不执行
        bool TryWiden(in NavEnvelope current, SearchStatus status, out NavEnvelope wider);
    }

    public sealed record NavPolicy(ICostModel Cost, IEnvelopePolicy Envelope, DominanceMode Dominance);
}
