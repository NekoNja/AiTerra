using System;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Sim = AiTerra.PhysicsSimulator;

namespace AiTerra.JevariaCombat;

// 候选被划掉的原因。PlanStats 按这个分桶统计
public enum PlanReject : byte
{
    None, Terrain, NoMount, MountHook, NoHook, HookCooldown, HookBusy, Rising, NoAnchor, HookSlow, HookFailed, Refused,
    // 30 tick 末人悬在半空、下面摔得比 CliffRows 还深(走出桥边 / 平台上按"下"穿下去)。摔死比挨一下狠得多
    Cliff,
    // 11-18:人在场地中线绳那一列、脚到了(铺好的)最底层附近或以下,按"下"会抓绳顺着滑到封底下面("钻狗洞")。见 Arena.MidRopeNoDown
    MidRope
}

// 本地走位规划器（简化 MPC），每 tick 跑一次，只执行选中方案的第一帧。Jev 不再逐帧决策，只在安全候选之间给偏好。
// 参数全在 PlannerTuning（Tuning 字段），单位见那边。
//   候选  26 个：横向{无, 左右 Small, 左右 Medium=钩爪} × 纵向{无, 上 Small, 上 Medium=钩爪, 下 Small, 下 Large=坐骑}
//         + 向上 Large（坐骑，没坐骑有翅膀 = 飞）。先过可执行性：地形、坐骑/翅膀、钩爪(在用/冷却/挂点)
//   推演  30 tick。玩家走 PhysicsSimulator.Step（寻路同一套、逐条对过原版），另加翅膀：执行层向上动作一直按着跳，
//         跳完自动接翅膀飞，飞行时间耗尽 = 滑翔；钩爪 飞行→挂住→拉拽→跳脱，挂住回满飞行时间。
//         威胁：焦点 boss 走 BossTracker（冲刺相位估计）→ 匀速 + 正常/提前/延后 三条相位分支；还没见过冲刺的 boss
//         和非焦点 boss 用 匀速 / 有界转向 / 减速反向；小怪和弹幕匀速。转向类分支按【每条候选】自己的预测位置瞄
//   风险  swept AABB，余量 = 实测"相对位置预测误差"的分位数（按预测时距分 6 段；样本不够时退回 8+0.5t）。
//         tier 0 = 30 tick 全安全，1 = 前 SafeEarlyFrames 安全，2 = 之内危险。字典序：先 tier；不安全比 首危(大好)
//         危帧(少好)；安全比 utility = 4C + 2P + E + 0.5I - B - 0.3S - 0.2R
//           C 最小净空  P 比"不按键"多拉开的冲刺法向距离  E 末端净空 + 接续余地  I 偏好(只 tier 0)
//           B 主动移动被地形截断的比例  S 换方案  R 资源(钩爪/坐骑 1，二段跳 0.5，翅膀按烧掉的比例)
//   接续  领先的 tier 0 候选再往后推 8 tick × 9 种后续输入；一种都活不下来 = 死路，降成 tier 1
//   钩爪  挂住之前就会撞上、或 30 tick 内挂不上 = 来不及，整个候选划掉；执行层拒绝时不降级，Reselect 在剩下的里重选
public sealed partial class DodgePlanner
{
    public const int Horizon = 30;
    // 11-11 12→30(主播:"在目前30帧前加一个30帧-60帧的二级预判,来防止被堵角落,以及可以提前拉起速度"):
    // 30 帧末再接 9 种后续动作看到 60 帧,后续里安全的越多分越高、9 种全不安全降一档
    public const int MaxTailTicks = 30;
    // 对比用:>0 时盖掉 Tuning.TailTicks(/combat_tune {"tail_ticks":8})
    public static int TailTicksOverride = -1;
    public const int ProbeTicks = 10;
    const int Stride = Horizon + 1;
    const int TStride = Horizon + MaxTailTicks + 1;
    // 原来 48：专家世吞 16 段 × 3 分支正好塞满，后面的段（和全部弹幕）被静默丢掉（2026-10-29 "#10 不在威胁集" 42 血）。
    // 现在虫子每段 2 条，再加远处剪枝（Evaluate 里的包围盒粗筛），128 条也跑得动
    const int MaxThreats = 192;
    const int MaxFocusBranches = 4;

    public PlannerTuning Tuning = PlannerTuning.Default;
    // 追人分支的速度上限用不用 NpcSpeed 记的最近最快速度(/combat_tune {"topspeed":false} 关,对比用)
    public static bool UseTopSpeed = true;
    public readonly BossTracker Tracker;

    public readonly record struct Preference(DodgeIntent Intent, float Weight, string Source);

    public static readonly DodgeIntent[] Candidates = BuildCandidates();
    static readonly int N = Candidates.Length;

    public readonly PlanReject[] Rejected = new PlanReject[N];
    public readonly int[] Tier = new int[N];
    // 第一次进入危险的时刻（tick，带这一 tick 内的进入比例），> Horizon = 没有
    public readonly float[] FirstDanger = new float[N];
    readonly int[] _firstThreat = new int[N];
    readonly int[] _slimeDescentBoost = new int[N];
    public readonly int[] DangerFrames = new int[N];
    // 【按挨一下的伤害选走位】(11-22 主播,大师模式测试:95% 的挨打发生在走位接管时,大师单下伤害约普通 3 倍)。
    // 每个候选第一下挨的那一下按原版公式估实际伤害(Player.HurtModifiers.GetDamage:NPC 接触 npc.damage、敌方弹幕 proj.damage×2,
    // 减 防御×DefenseEffectiveness(普通 0.5/专家 0.75/大师 1)再 ×(1-endurance))。都躲不开时同档里挑挨得轻的,会被这一下打死的排最后。
    // 难度不用单独判:npc.damage/弹幕伤害已按难度放大,防御效率也按难度,大师自然更看重躲大伤害。/combat_tune {"dmg_aware":false} 关掉对比
    public static bool DamageAware = true;
    public readonly float[] HitDamage = new float[N];
    float _lifeNow, _defense, _defEff, _endure, _fallbackDmg;
    const float DamageTieHp = 10f, DamageTieFrac = 0.25f;
    public readonly int[] LatchTick = new int[N];
    public readonly float[] Utility = new float[N];
    public readonly float[] MinGap = new float[N];
    // 30 tick 末离最近威胁多远，贴身时靠它分出往外跑和原地站
    public readonly float[] EndGap = new float[N];
    // 【猪鲨暴怒范围】(主播 11-10 要的"规划框暴怒状态")。原版 AI_069_DukeFishron(IL 核对)用目标玩家左上角判断,下面任一条成立就暴怒
    // (一直冲锋、双倍伤害和防御、更快更频繁的克苏鲁旋风):position.Y < 800、position.Y > worldSurface×16、
    // 6400 < position.X < maxTilesX×16 − 6400(两边各 400 格的海洋之外)。猪鲨在场时开
    bool _fishronZone;
    // 离暴怒边界的余量:水平留 50 格,竖直留 2 格(主播 11-10:"边界留 50 格余量,2 格太少了","水平方向不是竖直方向")
    const float FishronZoneMarginPx = 50f * 16f;
    const float FishronZoneMarginYPx = 2f * 16f;
    // 硬线(最差档)只留几格预测误差,见 Evaluate
    const float FishronHardMarginPx = 10f * 16f;
    public bool FishronZoneOn => _fishronZone;
    bool _wasOutOfFishronZone;

    // 人中心在 c 时离"不暴怒的范围"差多少像素(在里面且离边界还有余量以上为 0)。margin 是水平余量,竖直余量按比例缩(50 格 → 2 格)
    static float FishronZoneOut(Vector2 c, float margin)
    {
        Vector2 pos = c - PlayerHalf;   // 原版用 position(左上角)
        float marginY = margin > 0f ? FishronZoneMarginYPx * margin / FishronZoneMarginPx : 0f;
        float top = 800f + marginY, bottom = (float)(Main.worldSurface * 16.0) - marginY;
        float oy = pos.Y < top ? top - pos.Y : pos.Y > bottom ? pos.Y - bottom : 0f;
        float left = 6400f - margin, right = Main.maxTilesX * 16f - 6400f + margin;
        float ox = pos.X > left && pos.X < right ? MathF.Min(pos.X - left, right - pos.X) : 0f;
        return MathF.Max(ox, oy);
    }

    // 竖向快的加分(见 PlannerTuning.WVert),日志/统计用
    public readonly float[] VertScore = new float[N];

    // ── 伤人的方块(11-11 主播:"自动战斗模块偶尔会站在火块上,或者陨石,地刺上")──
    // 原版 Collision.HurtTiles 按身子碰撞框(四周多 1 像素,脚下那行也算)碰着的格判:尖刺/木尖刺/荆棘一碰就扣血,
    // 狱石、狱石砖、陨石这类 TileID.Sets.TouchDamageHot 没 fireWalk(黑曜石骷髅类饰品、黑曜石皮 buff)就烧起来。
    // 规划器以前只看怪和弹幕,不看脚下,打完一轮停在狱石/陨石/地刺上不挪。
    // 这 30 tick 里身子碰着伤人格的帧数比例记在 HazardTouch,末端还碰着记 HazardEnd;打分扣 WHazard×比例 + WHazardEnd。
    // 只扣分不降安全档:为了躲开地刺去挨 boss 一下不值
    public readonly float[] HazardTouch = new float[N];
    public readonly bool[] HazardEnd = new bool[N];
    public const float WHazard = 5f, WHazardEnd = 4f;
    bool _fireSafe;

    // 这一格碰着伤人
    bool HurtsTile(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return false;
        var t = Main.tile[x, y];
        if (!t.HasTile || t.IsActuated) return false;
        int type = t.TileType;
        if (type is TileID.Spikes or TileID.WoodenSpikes or TileID.CorruptThorns or TileID.CrimsonThorns
            or TileID.JungleThorns or TileID.PlanteraThorns) return true;
        return !_fireSafe && TileID.Sets.TouchDamageHot[type];
    }

    // 身子中心 c(半尺寸 half)碰着伤人格
    bool TouchesHurt(Vector2 c, Vector2 half)
    {
        int x0 = (int)MathF.Floor((c.X - half.X - 1f) / 16f), x1 = (int)MathF.Floor((c.X + half.X + 1f) / 16f);
        int y0 = (int)MathF.Floor((c.Y - half.Y - 1f) / 16f), y1 = (int)MathF.Floor((c.Y + half.Y + 1f) / 16f);
        for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
                if (HurtsTile(x, y)) return true;
        return false;
    }

    // 候选 i 这 30 tick 碰伤人格的帧数比例和末端。先看整条路径周围有没有伤人格,没有就直接 0(大多数地方)
    void HazardOf(int i, int b, Vector2 mountOffset, Vector2 half, Vector2 pMin, Vector2 pMax)
    {
        HazardTouch[i] = 0f; HazardEnd[i] = false;
        int x0 = (int)MathF.Floor((pMin.X - half.X - 1f) / 16f), x1 = (int)MathF.Floor((pMax.X + half.X + 1f) / 16f);
        int y0 = (int)MathF.Floor((pMin.Y - half.Y - 1f) / 16f), y1 = (int)MathF.Floor((pMax.Y + half.Y + 1f) / 16f);
        bool any = false;
        for (int x = x0; x <= x1 && !any; x++)
            for (int y = y0; y <= y1; y++)
                if (HurtsTile(x, y)) { any = true; break; }
        if (!any) return;
        int hits = 0;
        for (int t = 1; t <= Horizon; t++)
            if (TouchesHurt(_path[b + t] - mountOffset, half)) hits++;
        HazardTouch[i] = hits / (float)Horizon;
        HazardEnd[i] = TouchesHurt(_path[b + Horizon] - mountOffset, half);
    }
    // 钩爪候选挂上两帧以后的首危(没有 = Horizon+1)
    public readonly float[] AfterLatchDanger = new float[N];
    // 【被压住用失谐钩爪传出去】(主播 11-10:"失谐钩爪可以穿梭过伤害技能,可以在被堵住时脱困")。
    // 人跟敌怪碰撞箱重叠、身上还有无敌帧时,原来的首危是 0,所有钩爪都按"挂上前就撞上"(HookSlow)或传送钩冷却划掉,
    // 石巨人那几场人卡在站着的本体里每 40 帧挨一下。无敌帧里撞不疼,钩子在无敌结束前挂上、传过去以后 30 帧内安全,就选它。
    // 值 = 剩余无敌帧,不被压着为 0
    int _pinnedImmune;
    public int PinnedImmune => _pinnedImmune;

    static int PinnedImmuneOf(Player p)
    {
        if (!p.immune || p.immuneTime <= 0) return 0;
        Rectangle box = p.Hitbox;
        box.Inflate(2, 2);
        for (int i = 0; i < Main.maxNPCs; i++)
        {
            NPC n = Main.npc[i];
            // 只认站着不动的(石巨人本体落地那种)。11-10 晚猪鲨第 6、7 场挨打后跟猪鲨/鲨鱼龙/泡泡擦身也算"压住",
            // 一场触发 70 次,越过冷却连着传送,传进克苏鲁旋风里,两场都死
            if (n.active && !n.friendly && n.damage > 0 && n.velocity.LengthSquared() < 0.01f && box.Intersects(n.Hitbox)) return p.immuneTime;
        }
        return 0;
    }

    bool PinnedHookOk(int i) => _pinnedImmune > 0 && _teleHook && Anchor[i].HasValue && Candidates[i].HorizontalSize == Magnitude.Medium &&
        LatchTick[i] + Tuning.HookSafetyLeadTicks < _pinnedImmune && AfterLatchDanger[i] > Horizon;

    // 被压住时可用的传送钩里,末端离威胁最远的那个;没有 -1
    int BestPinnedHook()
    {
        int best = -1;
        for (int i = 0; i < N; i++)
            if (Rejected[i] == PlanReject.None && PinnedHookOk(i) && (best < 0 || EndGap[i] > EndGap[best])) best = i;
        return best;
    }
    // 接续检查：9 种后续里活下来的比例，-1 = 这 tick 没查
    public readonly float[] TailSafe = new float[N];
    // 30 tick 里站在平台上的帧占比（0..1）
    public readonly float[] PlatformScore = new float[N];
    // 回平台项对 utility 的贡献（WReturn·接近度 + WReturnToward·朝向），附近没平台 = 0
    public readonly float[] ReturnScore = new float[N];
    // 最近平台：站上去时玩家中心的位置；null = 扫描范围内没有
    // 战斗区域：中心（px）、半径（px，0 = 不约束）；本 tick 玩家水平离中心多远、在哪一段（0 正常 1 软区 2 出界）
    public Vector2 ArenaCenter { get; private set; }
    public float ArenaRadiusPx { get; private set; }
    public float ArenaDistPx { get; private set; }
    public int ArenaZone { get; private set; }
    // 区域项对 utility 的贡献（≤0 是罚，往回拉时可能为正）
    public readonly float[] ArenaScore = new float[N];
    // 近战贴身（Dodge 每 tick 设：焦点是小怪、手上是近战武器时 = 挥得到的矩形间距 px，否则 0）。
    // > 0 时焦点只在前 MeleeFocusTicks 算危险（之后挥砍的击退会把它打开），不进接续检查、不进末端净空，
    // 并加一项"30 tick 末离挥砍距离还差多少"的罚分。别的小怪和弹幕照旧
    public float MeleeReachPx;
    // 贴身项对 utility 的贡献（≤0）
    public readonly float[] ApproachScore = new float[N];

    public void SetArena(Vector2 center, float radiusPx)
    {
        ArenaCenter = center;
        ArenaRadiusPx = MathF.Max(0f, radiusPx);
        ArenaBox = false;
    }

    public void ClearArena() { ArenaRadiusPx = 0f; ArenaBox = false; }

    // 【框模式】(11-07 刷怪场/战斗平台):中心 = 场地中层站位,框 = 左右 ArenaHalfW、上下 ArenaHalfH(px)。
    // 框里不罚;出了框按"离框多远"(横竖两段合成的直线距离)罚,越远越重。这时 ArenaDistPx = 人此刻离框多远(框里是 0),
    // ArenaRadiusPx 只当"有区域"的标记(取半宽、半高里大的那个)
    public bool ArenaBox { get; private set; }
    public bool RoomLock;
    // 威胁表记下每条来自哪发弹幕(受击诊断"在不在威胁集"、[plan-danger] 用)。原来只在 RoomLock 时记,11-11 改成一直记
    public bool TrackProjectiles = true;
    readonly int[] _fistState = { -1, -1 };
    readonly float[] _fistSpeed = new float[2];
    readonly float[] _releaseDanger = new float[N];
    int _releasedLeft, _releasedRight;
    bool FistReleased => _releasedLeft >= 0 || _releasedRight >= 0;
    readonly float[] _roomEscapeGain = new float[N];
    Vector2? _roomEscapeTurn, _roomEscapeGoal;
    Vector2? RoomEscapeWaypoint => _roomEscapeTurn ?? _roomEscapeGoal;
    int _roomEscapeSide, _roomPressureFrames;
    ulong _roomEscapeProgressAt;
    float _roomEscapeBest;
    const float GolemFistSpeed = 12f;
    // 骑鞍算多少"资源"(钩爪是 1)。鞍没有冷却、随时能用,算便宜点,同样安全的走法里更愿意选它
    const float MountResource = 0.2f;
    // 封闭房间里离左右墙这么近(格)开始扣分,贴墙扣满:进了墙角就没有横向的空间躲拳头(11-10 石巨人第 6 场缩在左下角挨了 16 拳)
    const float RoomCornerCells = 8f;
    public float ArenaHalfW { get; private set; }
    public float ArenaHalfH { get; private set; }

    // 场地最底层:人站在最底层平台上时身子中心的 y(px);0 = 没有(不加底层分、框上下对称)。
    // 有的话框的下沿延到 max(中心+半高, 最底层站位 + FloorMarginCells 格),见 PlannerTuning.WFloor
    // 魔焰眼正在喷火/快要喷火时它的中心(Dodge 每 tick 设,没有 = null):打分里离它远点
    public Vector2? FlameSource;
    // 【够不着 boss 时往它那边靠】(11-18 主播:"离 boss 太远时贴近 boss 的优先级不高";"一人在平台左侧打 boss,另一人在右侧发呆")。
    // Dodge 每 tick 设:够不着(射程外/出了画面上限)时 = boss 中心,否则 null;ReachOverPx = 离"该站进去的那条线"还差多少。
    // 打分:这 30 tick 离 boss 近了 ReachGainPx 拿满 WReach(远了同样扣),差得越多越重(每差 15 格多 1 倍,封顶 3 倍)。
    // 原来只有"射程外往 boss 靠"规则的偏好(WI 0.5 × 1),比场地框中线(2.5×3)、分层(2.5)、站平台(1.6)小一个量级,
    // 人在场地另一头一直被这些分拉着不动。选候选先比安全档再比分,这项只在同样安全的候选之间起作用,不会为了靠近走进算到的危险。
    // 开着场地框时末端出了整座场地的不加分(场地外的地形和窄洞)
    public Vector2? ReachTarget;
    public float ReachOverPx;
    public static float WReach = 5f, ReachGainPx = 10 * 16f, ReachFarStepPx = 15 * 16f;
    public readonly float[] ReachScore = new float[N];
    // 【战术目标】(11-23 长期判断重构第 3 步):战术层(Tactic/TacticBrain)定的"接下来几秒站哪"。30 帧末离它近了 TacticGainPx 拿满 WTactic,
    // 远了同样扣;末端已经在目标区里(同层 ±1 行、横向在区间里)再加半份。只在同一安全档里比,不会为了它挨打
    public Vector2? TacticTarget;
    public int TacticRow, TacticLeft, TacticRight;
    public static float WTactic = 3f, TacticGainPx = 8 * 16f;
    public readonly float[] TacticScore = new float[N];

    public float ArenaFloorY { get; private set; }
    public float ArenaDown { get; private set; }
    // 平台堆:最底层平台那一行、几层、层距(格)、左右边(px)。分层那项只在左右边之内给(LayerOf)
    public int ArenaFloorRow { get; private set; }
    public int ArenaLayers { get; private set; }
    public int ArenaGap { get; private set; } = 10;
    public float ArenaLeft { get; private set; }
    public float ArenaRight { get; private set; }
    // 场地矩形的顶(px,0 = 不知道)。出了场地矩形(左右边、顶、最底层下面 3 格)扣分,见 RectOutside
    public float ArenaTopY { get; private set; }

    public void SetArenaBox(Vector2 center, float halfWPx, float halfHPx, int floorRow = 0, int layers = 0, int gap = 10, float leftPx = 0f, float rightPx = 0f, float topPx = 0f)
    {
        ArenaTopY = topPx;
        ArenaCenter = center;
        ArenaHalfW = MathF.Max(16f, halfWPx);
        ArenaHalfH = MathF.Max(16f, halfHPx);
        ArenaRadiusPx = MathF.Max(ArenaHalfW, ArenaHalfH);
        ArenaFloorRow = floorRow > 0 && layers > 0 ? floorRow : 0;
        ArenaLayers = ArenaFloorRow > 0 ? layers : 0;
        ArenaGap = Math.Max(1, gap);
        // 站在最底层上:脚在 floorRow-1 行,身子中心按 Dodge.SetSite 同一个算法
        ArenaFloorY = ArenaFloorRow > 0 ? (ArenaFloorRow - 2) * 16f + 8f : 0f;
        ArenaLeft = rightPx > leftPx ? leftPx : 0f;
        ArenaRight = rightPx > leftPx ? rightPx : 0f;
        ArenaDown = ArenaFloorY > 0f ? MathF.Max(0f, ArenaFloorY + Tuning.FloorMarginCells * 16f - (center.Y + ArenaHalfH)) : 0f;
        ArenaBox = true;
    }

    // 点 c 离框多远(px),框里是 0。框往下多延 ArenaDown
    public float BoxOutside(Vector2 c) => BoxOutside(c, ArenaCenter, ArenaHalfW, ArenaHalfH, ArenaDown);

    // 传送钩的挂点(人会被传到那里)在不在场地框外:有左右边界的(祭坛房)按左右边和顶,留半个身子;否则按框
    bool AnchorOutsideBox(Vector2 a)
    {
        if (ArenaRight > ArenaLeft)
            return a.X < ArenaLeft + PlayerHalf.X || a.X > ArenaRight - PlayerHalf.X || ArenaTopY > 0f && a.Y < ArenaTopY + PlayerHalf.Y;
        return BoxOutside(a) > 0f;
    }

    public static float BoxOutside(Vector2 c, Vector2 center, float halfW, float halfH, float down)
    {
        float ox = MathF.Max(0f, MathF.Abs(c.X - center.X) - halfW);
        float dy = c.Y - center.Y;
        float oy = dy < 0f ? MathF.Max(0f, -dy - halfH) : MathF.Max(0f, dy - halfH - down);
        return MathF.Sqrt(ox * ox + oy * oy);
    }

    // 横向离框中线左右 ArenaHalfW 以外多少(px)
    public float GoalDist(Vector2 c) => MathF.Max(0f, MathF.Abs(c.X - ArenaCenter.X) - ArenaHalfW);

    // 脚在 feetRow 时在第几层的空间里(0 起,0 = 站在最底层上或在它和第 2 层之间,ArenaLayers-1 = 最上层及以上);
    // -1 = 最底层下面;-2 = 没有层、或出了平台堆左右边(两头各收 2 格:那儿没平台可站、头顶没平台可钩)
    public int LayerOf(float centerX, int feetRow)
    {
        if (ArenaLayers <= 0) return -2;
        if (ArenaRight > ArenaLeft && (centerX < ArenaLeft + 32f || centerX > ArenaRight - 32f)) return -2;
        if (feetRow >= ArenaFloorRow) return -1;
        return Math.Min((ArenaFloorRow - 1 - feetRow) / ArenaGap, ArenaLayers - 1);
    }

    // 人身子中心 → 脚所在行(人高 42px,中心往下 20px 是脚底那格)
    static int FeetRowOf(Vector2 center) => (int)((center.Y + 20f) / 16f);

    // 此刻在第几层(日志用,0 起;-1 底层下面,-2 不在平台堆)
    public int LayerNow => LayerOf(_startCenterX, _startFeetRow);
    float _startCenterX;

    // 分层那项(见 Score 里的说明)。dropFree = 这是平台堆里(不是最底层)按下换层,站平台按满分
    float LayerScore(int i, int b, Vector2 pe, out bool dropFree)
    {
        dropFree = false;
        if (ArenaLayers < 2) return 0f;
        PlannerTuning T = Tuning;
        float s = 0f;
        int l1 = LayerOf(pe.X, FeetRowOf(pe));
        if (l1 == 1 || l1 == 2) s += T.WStay;
        var (_, dy) = GameMovement.Components(Candidates[i].Direction);
        // 带钩爪的(横向 Medium = 横着发钩)不算往下穿:钩住时执行层不按下(GameMovement:controlDown 要 grapCount==0),
        // 人挂在旁边平台上下不去(11-07 第八场主播:"向下穿行后钩爪会抓平台导致下不去";LeftMediumDownSmall/RightMediumDownSmall 选了 329 次)
        if (dy > 0 && !IsHook(i))
        {
            int l0 = LayerOf(_path[b].X, _startFeetRow);
            if (l0 == 0) s -= T.WDropBottom;
            else if (l0 >= 1)
            {
                dropFree = true;
                if (l0 >= 3) s += T.WDropUnit * (l0 - 2);
            }
        }
        return s;
    }

    // 点 c 离场地矩形多远(px,里面是 0;不知道矩形 = 0):左右边、顶、最底层站位下面 3 格
    public float RectOutside(Vector2 c)
    {
        if (ArenaRight <= ArenaLeft) return 0f;
        float ox = c.X < ArenaLeft ? ArenaLeft - c.X : c.X > ArenaRight ? c.X - ArenaRight : 0f;
        float oy = ArenaTopY > 0f && c.Y < ArenaTopY ? ArenaTopY - c.Y
            : ArenaFloorY > 0f && c.Y > ArenaFloorY + 48f ? c.Y - (ArenaFloorY + 48f) : 0f;
        return MathF.Sqrt(ox * ox + oy * oy);
    }

    // 出框 e px 时的罚分(≥0):前 BoxSoftPx 线性涨到 WBoxSoft,再往外每 128px 加 WArenaHard,封顶 3 份。连续、单调
    float BoxPenalty(float e)
    {
        if (e <= 0f) return 0f;
        PlannerTuning T = Tuning;
        float soft = MathF.Max(1f, T.BoxSoftPx);
        return T.WBoxSoft * MathF.Min(1f, e / soft) + T.WArenaHard * MathF.Min(3f, MathF.Max(0f, e - soft) / 128f);
    }

    // 水平离中心 d px 时的区域罚分（≥0）
    float ArenaPenalty(float d)
    {
        PlannerTuning T = Tuning;
        float r = ArenaRadiusPx, inner = T.BattleInnerFrac * r;
        if (r <= 0f || d <= inner) return 0f;
        if (d <= r) return T.WArenaSoft * (d - inner) / MathF.Max(1f, r - inner);
        return T.WArenaSoft + T.WArenaHard * MathF.Min(3f, (d - r) / 128f);
    }

    public Vector2? PlatformTarget { get; private set; }
    public int PlatformDistTiles { get; private set; } = -1;
    public bool OnPlatformNow { get; private set; }
    public readonly Vector2?[] Anchor = new Vector2?[N];
    public Preference Pref { get; private set; }
    public long LastTicks;
    public int ThreatCount => _tCount;
    // 这 tick 参与推演的威胁【个体】数（一个 boss 有 3–4 条分支，只算 1 个）
    public int ThreatBosses { get; private set; }
    public int ThreatMinions { get; private set; }
    public int ThreatProjectiles { get; private set; }
    public int TailDemoted { get; private set; }
    public bool PhaseModel { get; private set; }
    // 这 tick 有史莱姆皇后按原版 AI 现推(日志 "boss皇后")
    public bool QueenModel { get; private set; }

    // 推演结果，按候选摊平：_path[i*Stride + t] = 第 t tick 的玩家中心
    // 多一段(下标 N)给中途变向救援当草稿路径(见 Rescue)
    readonly Vector2[] _path = new Vector2[(N + 1) * Stride];
    readonly Sim.State[] _states = new Sim.State[N * Stride];
    readonly Sim.State[] _end = new Sim.State[N];
    readonly bool[] _noWings = new bool[N];
    readonly bool[] _rolled = new bool[N];
    readonly int[] _rollKey = new int[N];
    readonly int[] _anchorSlot = new int[N];
    readonly int[] _blocked = new int[N];
    readonly int[] _active = new int[N];
    readonly float[] _resource = new float[N];
    readonly float[] _uNoEscape = new float[N];
    readonly bool[] _tailChecked = new bool[N];

    Player _p;
    GameMovement _m;
    int _current;
    Sim.Params _ph, _phNoWing, _phMount;
    // 史莱姆鞍从地面起跳:实测每帧 7.85px、连着 13 帧(原版数据 jumpSpeed 8.25、jumpHeight 12,过 Mount.JumpSpeed 修正后是这个数)
    const float MountJumpSpeed = 7.85f;
    const int MountJumpFrames = 13;
    // 羽翼史莱姆(坐骑 50),11-18 /debug_mount {"item":4981} 实测;寻路那边同一组数在 Nav/Core/PillionCruise.cs
    public const float PillionJumpSpeed = 6.85f, PillionRiseSpeed = 5.44f, PillionFallCap = 3.337f, PillionRunSpeed = 5.6f;
    public const int PillionJumpFrames = 10, PillionFlyFrames = 80;
    public const float PillionHoverSpeed = 5.6f, PillionHoverAccel = 0.2f;
    bool _pillionRide;
    public bool PillionRide => _pillionRide;
    bool _hoverRide;
    public bool HoverRide => _hoverRide;
    float _flySpeed, _wingMax;
    // 【钩爪物理用寻路那套】(11-23 长期判断重构第 1 步,docs/COMBAT_LONGTERM_1123.md):
    // 钩头按 GrappleSim.FlyHook 逐帧飞(10×10 判定框、射程、挂上摆到格中心),拉力按钩爪种类,松钩按 1.4.5 规则(快速拉动中按跳只松钩、速度留着)。
    // 旧模型:钩头直线匀速、挂点 = 瞄准点、拉力一律 11、松钩一律起跳一次。/combat_tune {"hook_model":"old"} 退回;失谐钩爪仍按旧的传送算
    public static bool HookModelNav = false;   // 11-23 统一包前改默认关(主协调):A/B 没跑完,测试里用 {"hook_model":"nav"} 打开
    // 挂上那帧到开始拉之间差几帧(按钩头飞行帧数 + 这个),用 hook_latch 探针的实测偏差校准;{"hook_lag":N}
    public static int HookLatchLag = 1;
    float _pullSpeed = 11f;
    bool _gj145;
    Vector2? _liveHead;
    readonly Vector2[] _flyHead = new Vector2[AnchorSlots];
    readonly int[] _flyTicks = new int[AnchorSlots];
    readonly bool[] _flyOk = new bool[AnchorSlots];
    readonly ulong[] _flyAt = new ulong[AnchorSlots];
    bool _extraJump;
    int _mount, _mountDown;
    int _tailDone;
    ulong _hookBanUntil;
    int _committed = -1;
    ulong _lastSwitchTick;
    float _stayPerpEnd;

    public DodgePlanner()
    {
        Tracker = new BossTracker(Tuning);
        ResetFight();
    }

    // 换一场战斗：相位学习、误差样本都清掉
    public void ResetFight()
    {
        Tracker.Tuning = Tuning;
        Tracker.Reset(-1);
        ClearArena();
        Array.Clear(_errN);
        Array.Clear(_errHead);
        Array.Clear(_recAlive);
        _marginTick = 0;
        RefreshMargins(true);
    }

    static DodgeIntent[] BuildCandidates()
    {
        // 每个轴 5 档:不动、负向小/中、正向小/大。横向正负都是 Small/Medium(Medium=钩爪);
        // 纵向往上的大档是 Medium(上钩),往下的大档是 Large。外层横、内层竖,顺序就是候选下标,别改
        int[] sign = { 0, -1, -1, 1, 1 };
        Magnitude[] across = { Magnitude.None, Magnitude.Small, Magnitude.Medium, Magnitude.Small, Magnitude.Medium };
        Magnitude[] upDown = { Magnitude.None, Magnitude.Small, Magnitude.Medium, Magnitude.Small, Magnitude.Large };
        // 下标 0 必须是 Stay：P 以它（不按键）为基准，Select 兜底也回它
        var list = new System.Collections.Generic.List<DodgeIntent>(32) { DodgeIntent.Idle };
        for (int cell = 1; cell < sign.Length * sign.Length; cell++)
        {
            int hi = cell / sign.Length, vi = cell % sign.Length;
            list.Add(new DodgeIntent(GameMovement.Compose(sign[hi], sign[vi]), across[hi], upDown[vi], false));
        }
        list.Add(new DodgeIntent(DodgeDirection.Up, Magnitude.None, Magnitude.Large, false));
        // 【悬停候选】(11-11 主播:"给悬浮板重新建模,应用其横向加速能力")。Dash 位当"悬停":按住跳+下(+左右),
        // 只在空中、翅膀会悬停(悬浮板)、还有飞行时间时可选(见 Feasible)。横向只用 Small(Medium 是钩爪)
        list.Add(new DodgeIntent(DodgeDirection.Left, Magnitude.Small, Magnitude.None, true));
        list.Add(new DodgeIntent(DodgeDirection.Right, Magnitude.Small, Magnitude.None, true));
        list.Add(new DodgeIntent(DodgeDirection.Down, Magnitude.None, Magnitude.Small, true));
        // 第 27 个:跟宏动作(机动层,DodgePlanner.Macro.cs)。意图本身没有意义(Up/Large/Large/Dash 这组别处不会出现),
        // Feasible/Rollout 按下标 MacroIndex 特判,执行交给 MacroExec
        list.Add(new DodgeIntent(DodgeDirection.Up, Magnitude.Large, Magnitude.Large, true));
        return list.ToArray();
    }

    public static bool IsHook(int i)
    {
        var (x, y) = GameMovement.Components(Candidates[i].Direction);
        return x != 0 && Candidates[i].HorizontalSize == Magnitude.Medium ||
            y < 0 && Candidates[i].VerticalSize == Magnitude.Medium;
    }

    // 一 tick 的完整规划：收威胁 → 每个候选过滤/推演/打分 → 字典序选（领先者做接续检查）。
    // current = 上一 tick 执行的候选（-1 = 没有）
    public int Plan(Player p, NPC focus, GameMovement m, Func<NPC, bool> bossLike, Preference pref, int current)
    {
        long t0 = Stopwatch.GetTimestamp();
        _p = p; _m = m; _current = current; Pref = pref;
        _lifeNow = p.statLife; _defense = p.statDefense; _defEff = p.DefenseEffectiveness.Value; _endure = p.endurance;
        _fallbackDmg = focus != null && focus.active && focus.damage > 0 ? focus.damage : 40f;
        _knockPx = focus != null && focus.type is NPCID.SkeletronHead or NPCID.SkeletronHand ? SkelKnockCells * 16f : ZoneKnockPx;
        Tracker.Tuning = Tuning;
        PlannerTuning T = Tuning;
        _wingMax = Sim.WingTimeMaxOf(p);
        // 碰烫的方块不怕:fireWalk(饰品)或黑曜石皮 buff(同 AutoConsume.RefillObsidianSkin)
        _fireSafe = p.fireWalk || p.HasBuff(BuffID.ObsidianSkin);
        // 横速上限、空中加速倍率、悬停按这对翅膀的原版 WingStats(11-11 悬浮板:6.5 / ×1,悬停 10 / ×10;恶魔之翼 6.25 / ×1)
        int wl = Sim.WingsLogicOf(p);
        var wstats = Terraria.ID.ArmorIDs.Wing.Sets.Stats;
        var ws = wl > 0 && wl < wstats.Length ? wstats[wl] : default;
        float wingRun = ws.AccRunSpeedOverride > 0f ? ws.AccRunSpeedOverride : T.WingRunSpeed;
        _ph = Sim.Params.FromPlayer(p).WithWings(_wingMax, wingRun, T.WingAirAccelScale,
            T.WingAcceleration, T.WingRiseSpeed, T.GlideFallSpeed)
            .WithWingStats(ws.AccRunAccelerationMult > 0f ? ws.AccRunAccelerationMult : 1f,
                ws.HasDownHoverStats && ws.DownHoverSpeedOverride > 0f ? ws.DownHoverSpeedOverride : 0f,
                ws.HasDownHoverStats ? ws.DownHoverAccelerationMult : 0f);
        _canHover = _wingMax > 0f && _ph.HoverRunSpeed > 0f;
        _phNoWing = _ph.WithWings(0f, 0f, 0f, 0f, 0f, 0f);
        _phMount = _phNoWing;
        if (_mount == MountID.Slime) { _phMount.JumpSpeed = MountJumpSpeed; _phMount.JumpHeight = MountJumpFrames; }
        // 【羽翼史莱姆(明胶后座,坐骑 50)】(11-18 主播:"把羽翼史莱姆加入到寻路和战斗当中")。/debug_mount 实测:起跳 -6.85 连 10 帧,
        // 接着按住跳以 -5.44 匀速升、飞行计数 160 每帧扣 2(80 帧,约 27 格);用完了按住跳滑落(重力 0.133、封顶 3.34),不按跳是普通重力快落(封顶 10,免摔)。
        // 以前只按起跳 10 帧算,往上躲的大动作低估了一大截;现在把那 80 帧当成"翅膀"(上升 5.44、滑翔下落 3.34)给仿真
        else if (_mount == MountID.QueenSlime)
        {
            _phMount.JumpSpeed = PillionJumpSpeed; _phMount.JumpHeight = PillionJumpFrames;
            _phMount = _phMount.WithWings(PillionFlyFrames, PillionRunSpeed, T.WingAirAccelScale, T.WingAcceleration, PillionRiseSpeed, PillionFallCap);
            // 跳+下悬停(实测横速 5.6、加速 0.2、竖直每帧 ×0.9 收到 0,和悬浮板那套一样)
            _phMount = _phMount.WithWingStats(1f, PillionHoverSpeed, PillionHoverAccel / System.MathF.Max(0.01f, _phMount.AccRun));
        }
        // 【已经骑着羽翼史莱姆】(执行层骑上往上跳以后一直留着,见 GameMovement.pillionStay):所有候选都按它的物理仿真,
        // 飞行时间看坐骑计数(160 每帧 -2 → 折成 80 帧),有飞行时间就能悬停(跳+下)
        _pillionRide = p.mount.Active && p.mount.Type == MountID.QueenSlime;
        if (_pillionRide)
        {
            _ph = _phMount;
            _wingMax = PillionFlyFrames;
            _canHover = true;
        }
        else if (_mount != MountID.None && _mount < Mount.mounts.Length && Mount.mounts[_mount] != null)
        { _phMount.JumpSpeed = Mount.mounts[_mount].jumpSpeed; _phMount.JumpHeight = Mount.mounts[_mount].jumpHeight; }
        // 【骑着扫帚这类悬停坐骑】(11-20 主播:"combat 也要适配女巫扫帚、虾松露、宇宙车钥匙"):走位骑上就一直骑着(BroomRide),
        // 所有候选按 Mount.Hover 推演:空中不掉、上/下/不按 = 升/降/悬停,横速 7.75~9,穿平台,不摔。没有翅膀和单独的悬停候选
        _hoverRide = p.mount.Active && global::AiTerra.Nav.Game.NavSnapshot.IsBroomType(p.mount.Type);
        if (_hoverRide)
        {
            _ph = _phNoWing.WithHoverMount(p.mount.Type);
            _phMount = _ph; _phNoWing = _ph;
            _wingMax = 0f;
            _canHover = false;
        }
        _flySpeed = HookFlySpeed(p, T.DefaultHookFlySpeed);
        _teleHook = HookTeleports(p);
        HookProbeTick(p, m, current);
        if (HookModelNav)
        {
            _pullSpeed = NavHookAdapter.PullSpeed(p);
            _gj145 = NavHookAdapter.GrappleJump145(p);
            _liveHead = m.HookLatched ? LatchedHookHead(p) : null;
        }
        else { _pullSpeed = T.HookPullSpeed; _liveHead = null; }
        _fallSafe = Tuning.FallSafeNoCliff && (_wingMax > 0f || p.noFallDmg || _hoverRide || Sim.FeatherFallOf(p));   // 羽落也摔不疼(11-25)
        // 11-18 "钻狗洞":中线绳这一列到了最底层附近,往下的候选全划掉(执行层 GameMovement 也会把"下"松掉)
        _midRopeNoDown = global::AiTerra.Arena.MidRopeNoDown(p, out _);
        UpdateSurface(p);
        UpdateFightZone(p, focus, focus != null && focus.active && (focus.boss || bossLike != null && bossLike(focus)));
        bool zoneWas = _fishronZone;
        _fishronZone = Tuning.FishronZoneLock && NPC.AnyNPCs(NPCID.DukeFishron);
        _empressOnly = NPC.AnyNPCs(NPCID.HallowBoss);
        _empressLock = _empressOnly || NPC.AnyNPCs(NPCID.MoonLordCore);
        if (_empressLock) BoltProbeTick(p);
        if (NPC.AnyNPCs(NPCID.MoonLordCore)) MLEyeProbeTick(p);
        if (_fishronZone && !zoneWas)
            DiagLog.Write($"[fishron-zone] 开 不暴怒:左 x<{6400 / 16} 或 右 x>{Main.maxTilesX - 400},y {800 / 16}..{(int)Main.worldSurface};" +
                $"留{FishronZoneMarginPx / 16:0}格后 左 x<{(6400 - FishronZoneMarginPx) / 16:0} 或 右 x>{(Main.maxTilesX * 16 - 6400 + FishronZoneMarginPx) / 16:0},y {(800 + FishronZoneMarginYPx) / 16:0}..{Main.worldSurface - FishronZoneMarginYPx / 16:0};人({p.Center.X / 16f:0.0},{p.Center.Y / 16f:0.0})");
        if (_fishronZone)
        {
            bool outNow = FishronZoneOut(p.Center, 0f) > 0f;
            if (outNow != _wasOutOfFishronZone)
                DiagLog.Write(outNow ? $"[fishron-zone] 出了海洋区,猪鲨暴怒 人({p.Center.X / 16f:0.0},{p.Center.Y / 16f:0.0}) 差{FishronZoneOut(p.Center, 0f) / 16f:0.0}格"
                    : $"[fishron-zone] 回到海洋区 人({p.Center.X / 16f:0.0},{p.Center.Y / 16f:0.0})");
            _wasOutOfFishronZone = outNow;
        }
        else _wasOutOfFishronZone = false;
        int wasPinned = _pinnedImmune;
        // 骷髅王的头:无敌帧里撞上不掉血,这几帧的接触不算(见 Evaluate 里 ThreatKind.Skel)。留 2 帧余量
        _immuneLeft = p.immune ? Math.Max(0, p.immuneTime - 2) : 0;
        _pinnedImmune = _teleHook && Tuning.PinnedHookEscape ? PinnedImmuneOf(p) : 0;
        if (_pinnedImmune > 0 && wasPinned == 0)
            DiagLog.Write($"[pin-hook] 被压住 无敌{_pinnedImmune}帧 人({p.Center.X / 16f:0.0},{p.Center.Y / 16f:0.0})");
        _extraJump = p.AnyExtraJumpUsable();
        GameMovement.EnsureVerticalMount(p);
        // 上下的大动作都优先羽翼史莱姆(往上能接着升、悬停;往下按住下和黏鞍一样快),没有才用黏鞍/坐骑栏的(11-18)
        _mount = GameMovement.UpMountType(p);
        _mountDown = GameMovement.DownMountType(p);
        RefreshMargins(false);
        GatherThreats(p, focus, bossLike);
        UpdateRoomEscape(p, focus);
        RefreshAnchorCache(p);
        RefreshPlatformTarget(p);
        if (ArenaBox)
        {
            ArenaDistPx = BoxOutside(p.Center);
            ArenaZone = ArenaDistPx <= 0f ? 0 : ArenaDistPx <= Tuning.BoxSoftPx ? 1 : 2;
        }
        else
        {
            ArenaDistPx = ArenaRadiusPx > 0f ? MathF.Abs(p.Center.X - ArenaCenter.X) : 0f;
            ArenaZone = ArenaRadiusPx <= 0f ? 0 : ArenaDistPx > ArenaRadiusPx ? 2
                : ArenaDistPx > Tuning.BattleInnerFrac * ArenaRadiusPx ? 1 : 0;
        }
        var now = new Sim.State { Px = p.position.X, Py = RolloutY(p), Vy = p.velocity.Y, Grounded = p.velocity.Y == 0f };
        OnPlatformNow = Standing(now);
        // 摔落基准:这一 tick 脚下那行;人本来就悬在半空的话,"不动"也要掉这么多行,候选只跟它比
        _startFeetRow = (int)((p.position.Y + p.height - 1f) / 16f);
        _startCenterX = p.Center.X;
        _startFall = Math.Max(0, FallRows(now, false));
        _startLava = LavaBelow(now, false);
        Rectangle box = p.Hitbox;
        BoundaryDistances solid = GameSensor.ScanSolids(box);
        BoundaryDistances world = new(box.Left, Main.maxTilesX * 16f - box.Right,
            box.Top, Main.maxTilesY * 16f - box.Bottom);
        // 骑扫帚这类不打钩爪(原版挂上会把人从坐骑上拽下来;扫帚 9 速、无限飞,用不着)
        bool hasHook = !_hoverRide && GameMovement.HookRange(p) > 0f;
        Array.Clear(_rolled);
        Array.Fill(_firstThreat, -1);
        if (FistReleased) Array.Fill(_releaseDanger, Horizon + 1f);
        Array.Clear(_tailChecked);
        _tailDone = 0;
        TailDemoted = 0;
        for (int i = 0; i < N; i++)
        {
            TailSafe[i] = -1f;
            Rejected[i] = Feasible(i, p, solid, world, hasHook);
            if (Rejected[i] != PlanReject.None) continue;
            Rollout(i);
            if (Cliff(i)) { Rejected[i] = PlanReject.Cliff; continue; }
            Evaluate(i);
            OffZone[i] = OffZoneOf(i);
            // 挂住之前就撞上 / 30 tick 内挂不上：这个挂点来不及救人，不是"差一点"，直接划掉
            bool continuing = m.HookBusy && i == current;
            int deadline = LatchTick[i] + T.HookSafetyLeadTicks;
            bool pinnedOk = PinnedHookOk(i);
            // 失谐钩爪挂上那帧人是瞬移过去的(主播 11-10:"挂上前就被撞,这一条对于目前钩爪不生效"):钩子飞的那几帧人在原地,
            // 跟"不动"一样,首危照常记进它的安全档里比;只有 30 帧内根本挂不上才划掉
            if (Anchor[i].HasValue && !continuing && !pinnedOk && (deadline >= Horizon || !(_teleHook && T.TeleHookNoSlow) && FirstDanger[i] <= deadline))
                Rejected[i] = PlanReject.HookSlow;
            else if (Anchor[i].HasValue && m.HookCoolingDown && !FistHookCandidate(i) && !pinnedOk)
                Rejected[i] = PlanReject.HookCooldown;
        }
        int pick = Select();
        RescuedFrom = -1;
        if (Tier[pick] != 0 && RescueOn && Rescue()) pick = Select();
        if (_pinnedImmune > 0)
        {
            int ok = 0;
            for (int i = 0; i < N; i++) if (Rejected[i] == PlanReject.None && PinnedHookOk(i)) ok++;
            if (ok > 0 || Main.GameUpdateCount % 10 == 0)
                DiagLog.Write($"[pin-hook] 无敌{_pinnedImmune} 可用传送钩{ok} 选{Candidates[pick].Direction}/{Candidates[pick].HorizontalSize}{(PinnedHookOk(pick) ? $" 挂上{LatchTick[pick]}帧 末端净空{EndGap[pick]:0}" : "")} 冷却{m.HookCoolingDown}");
        }
        if (FistReleased)
        {
            int hooks = 0;
            for (int i = 0; i < N; i++) if (FistHookTarget(i).HasValue) hooks++;
            DiagLog.Write($"[fist-hook] release stay={_releaseDanger[0]:0.00} choices={hooks} pick={pick} eta={LatchTick[pick]} cooldown={m.HookCoolingDown} busy={m.HookBusy}");
        }
        LastTicks = Stopwatch.GetTimestamp() - t0;
        return pick;
    }

    // 执行层拒绝了 failed（钩爪冷却/挂点失效/超射程）：划掉它，钩爪类一起禁一阵，在剩下的候选里重选
    public int Reselect(int failed)
    {
        long t0 = Stopwatch.GetTimestamp();
        Rejected[failed] = PlanReject.Refused;
        if (Anchor[failed].HasValue)
        {
            _hookBanUntil = Main.GameUpdateCount + (ulong)Tuning.HookFailBanTicks;
            for (int i = 0; i < N; i++)
                if (Anchor[i].HasValue && Rejected[i] == PlanReject.None) Rejected[i] = PlanReject.HookFailed;
        }
        if (_current == failed) _current = -1;
        int pick = Select();
        LastTicks += Stopwatch.GetTimestamp() - t0;
        return pick;
    }

    // 执行层接受了 pick：记换动作的时刻，HoldTicks 从这里算
    public void Commit(int pick)
    {
        if (pick != _committed) _lastSwitchTick = Main.GameUpdateCount;
        _committed = pick;
    }

    // 领先的 tier 0 候选没做过接续检查就先查（可能被降级/改分），直到领先者查过或额度用完
    int Select()
    {
        // 被压住、有传送钩来得及:直接选它(别的候选首危都是 0,按安全档比不出来)
        int pinned = BestPinnedHook();
        if (pinned >= 0) return pinned;
        int best;
        while (true)
        {
            best = Best();
            if (best < 0) return 0;
            if (Tier[best] != 0 || _tailChecked[best] || _tailDone >= Tuning.TailChecks) break;
            TailCheck(best);
        }
        if (FistHookTarget(best).HasValue) return best;
        int c = _current;
        if (c < 0 || c == best || Rejected[c] != PlanReject.None) return best;
        // 战斗区:当前动作比最好的那个更出区就不保持(11-23 复测:"都躲不开时认准一个方向跑"留着往外跑的那个,人被带出平台)
        if (OffZone[c] > OffZone[best]) return best;
        // 宏动作已经开始执行:安全档不比最好的差就做完(11-23 第 4 步冒烟:开始第 1~4 帧就被 UpSmall 换掉,钩还没出)
        if (c == MacroIndex && Macro != null && Macro.Start > 0 && Tier[c] <= Tier[best]) return c;
        // 【钩爪飞出去了就等它挂上】(11-08 双子:一场出钩 70 次左右,"没挂上"37~60 次 —— 全是钩还在飞、规划器就换成了小步动作,
        // 执行层把钩收了,两头都没做成)。钩在飞、还没挂上时,当前这个钩爪动作没被划掉就接着用;别的动作安全档明显更好才换
        // 【失谐钩爪】打出去就一定等它挂上(挂上那帧人就传过去了,前后才十来帧):11-10 石巨人一场 114 秒出钩后
        // 没挂上就被换掉 38 次,白打
        // 11-11 女皇:失谐钩爪等挂上时被长戟、彩虹打中 —— 钩爪这一路自己已经 T2、别的更安全就不等了
        if (IsHook(c) && _m.HookBusy && !_m.HookLatched && (_teleHook ? Tier[c] < 2 || Tier[best] >= Tier[c] : Tier[best] >= Tier[c])) return c;
        if (RoomEscapeWaypoint.HasValue && _roomEscapeGain[best] > _roomEscapeGain[c] + 16f) return best;
        ulong held = Main.GameUpdateCount - _lastSwitchTick;
        if (Tier[c] == 0 && Tier[best] == 0 && held < (ulong)Tuning.HoldTicks && Utility[c] >= Utility[best] - Tuning.HoldMargin)
            best = c;
        // 都躲不开时认准一个方向跑。原来每几帧换一次左右(1101 史莱姆王 245304 起),起步都没跑起来,等于原地挨打
        else if (Tier[c] != 0 && Tier[best] != 0 && held < EscapeHoldTicks && EndGap[c] >= EndGap[best] - EscapeGapSlack)
            best = c;
        return best;
    }

    const ulong EscapeHoldTicks = 18;
    const float EscapeGapSlack = 32f;
    // 首危、危帧差这么点不算数,不然噪声就决定了方向
    const float DangerTieTicks = 3f;
    const int DangerFramesTie = 3;

    int Best()
    {
        int best = -1;
        for (int i = 0; i < N; i++)
            if (Rejected[i] == PlanReject.None && (best < 0 || Better(i, best))) best = i;
        return best;
    }

    // 威胁 k 打到我一下的实际伤害估计(见 HitDamage)。k<0 = 地形伤害(尖刺/岩浆等,HazardOf 记的)或认不出,按焦点 boss 接触伤害保守算
    float HitDamageOf(int k)
    {
        float raw;
        int npc = k >= 0 ? _tNpc[k] : -1;
        (int Slot, int Type) pr = k >= 0 ? _tProjectile[k] : (-1, 0);
        if (npc >= 0 && npc < Main.maxNPCs && Main.npc[npc].active) raw = Main.npc[npc].damage;
        else if (pr.Slot >= 0 && pr.Slot < Main.maxProjectiles && Main.projectile[pr.Slot].active && Main.projectile[pr.Slot].type == pr.Type)
        {
            // 敌方弹幕:Projectile.Damage 里 ×2,打中时 tML 再乘难度倍率(CombinedHooks.ModifyHitByProjectile,EnemyDamageMultiplier:
            // 普通 1/专家 2/大师 3;Port145 g-hostile-scaling 在标准难度下同值)。proj.damage 本身没乘难度 —— 第一版漏了这一步,
            // 大师鹿角怪的冰雪尖刺估 6 实际 52~70,规划器以为弹幕比撞 boss 轻
            var proj = Main.projectile[pr.Slot];
            raw = proj.damage * 2f;
            if (!ProjectileID.Sets.PlayerHurtDamageIgnoresDifficultyScaling[proj.type]) raw *= Main.GameModeInfo.EnemyDamageMultiplier;
        }
        else raw = _fallbackDmg;
        if (raw <= 0f) return 0f;   // 没伤害的(无敌的身体段、友方)撞上也不掉血
        return MathF.Max(raw - _defense * _defEff, 1f) * (1f - MathF.Min(_endure, 1f));
    }

    bool Lethal(int i) => HitDamage[i] >= _lifeNow;

    bool Better(int a, int b)
    {
        // 【战斗区】一个出区一个不出区:不出区那个不会被这一下打死就选它(宁可吃一下也别往外退,见 FightZone)
        // 三档:0 在区里、1 离边近还要挨打(会被击退出去)、2 出区。低一档的不会被这一下打死就选它 —— 人到了边上时,往里走挨一下(1)照样赢过往外退(2)
        if (OffZone[a] != OffZone[b])
        {
            int inside = OffZone[a] < OffZone[b] ? a : b;
            if (Tier[inside] == 0 || !Lethal(inside)) return inside == a;
        }
        // 都要挨打时:会被这一下打死的排到最后(哪怕它挨得晚,晚挨的大伤害下一帧未必还躲得开)
        if (DamageAware && Tier[a] != 0 && Tier[b] != 0 && Tier[a] <= 2 && Tier[b] <= 2 && Lethal(a) != Lethal(b)) return Lethal(b);
        if (Tier[a] != Tier[b]) return Tier[a] < Tier[b];
        if (FistReleased)
        {
            bool hookA = FistHookCandidate(a), hookB = FistHookCandidate(b);
            if (hookA != hookB) return hookA;
        }
        if (Tier[a] != 0)
        {
            // 同档都躲不开:伤害差得明显(>10 血且 >25%)就挑轻的,差不多再按原来的"晚挨好、少挨好"
            if (DamageAware)
            {
                float da = HitDamage[a], db = HitDamage[b];
                if (MathF.Abs(da - db) > MathF.Max(DamageTieHp, DamageTieFrac * MathF.Max(da, db))) return da < db;
            }
            if (MathF.Abs(FirstDanger[a] - FirstDanger[b]) > DangerTieTicks) return FirstDanger[a] > FirstDanger[b];
            if (Math.Abs(DangerFrames[a] - DangerFrames[b]) > DangerFramesTie) return DangerFrames[a] < DangerFrames[b];
        }
        if (RoomEscapeWaypoint.HasValue && MathF.Abs(_roomEscapeGain[a] - _roomEscapeGain[b]) > 16f)
            return _roomEscapeGain[a] > _roomEscapeGain[b];
        // 大块头贴在身上时 30 tick 跑不出去，危险程度相近就看谁跑得最开。
        if (Tier[a] != 0 && MathF.Abs(EndGap[a] - EndGap[b]) > 1f) return EndGap[a] > EndGap[b];
        return Utility[a] > Utility[b];
    }

    // 看到蓄力转出拳的第一帧：原地惯性路线会中拳时，给能及时挂上、避开拳路的横钩优先权。
    bool FistHookCandidate(int i) => FistReleased && !_m.HookBusy && _releaseDanger[0] <= Horizon &&
        Candidates[i].HorizontalSize == Magnitude.Medium && Anchor[i].HasValue && Tier[i] <= 1 &&
        _releaseDanger[i] > Horizon && LatchTick[i] + Tuning.HookSafetyLeadTicks < _releaseDanger[0];

    // 执行层拿到挂点就越过钩爪冷却直接打:拳头横钩和被压住的传送钩都走这条
    internal Vector2? FistHookTarget(int i) => Rejected[i] == PlanReject.None && (FistHookCandidate(i) || PinnedHookOk(i)) ? Anchor[i] : null;

    // 祭坛房被压到边上时，保留一个跨多次规划的绕行目标。先到本体上/下方的通道，再横穿到开阔的一侧。
    // 通道这里只按地形和当前本体的尺寸选，逐帧选动作时仍由原来的威胁推演决定安全档。
    void UpdateRoomEscape(Player p, NPC focus)
    {
        if (!RoomLock || !ArenaBox || ArenaRight <= ArenaLeft || focus?.type != NPCID.Golem)
        {
            _roomEscapeTurn = _roomEscapeGoal = null;
            _roomPressureFrames = 0;
            return;
        }

        Vector2 center = p.Center;
        ulong now = Main.GameUpdateCount;
        int side = center.X >= ArenaCenter.X ? 1 : -1;
        if (_roomEscapeGoal is Vector2 goal)
        {
            side = _roomEscapeSide;
            if (side * (center.X - goal.X) <= 24f)
            {
                DiagLog.Write($"[room-escape] reached x={center.X / 16f:0.0} goal={goal.X / 16f:0.0}");
                _roomEscapeTurn = _roomEscapeGoal = null;
                _roomPressureFrames = 0;
                return;
            }
            if (_roomEscapeTurn is Vector2 turn && MathF.Abs(center.Y - turn.Y) <= 16f)
            {
                _roomEscapeTurn = null;
                _roomEscapeBest = float.MaxValue;
                DiagLog.Write($"[room-escape] cross x={center.X / 16f:0.0} y={center.Y / 16f:0.0} toward={goal.X / 16f:0.0}");
            }
            float distance = Vector2.Distance(center, RoomEscapeWaypoint.Value);
            if (distance + 8f < _roomEscapeBest)
            {
                _roomEscapeBest = distance;
                _roomEscapeProgressAt = now;
            }
            if (now - _roomEscapeProgressAt < 45) return;
            _roomEscapeTurn = _roomEscapeGoal = null;
            DiagLog.Write($"[room-escape] stalled x={center.X / 16f:0.0} y={center.Y / 16f:0.0}");
        }
        else
        {
            float wall = side > 0 ? ArenaRight - center.X : center.X - ArenaLeft;
            float toBody = side * (center.X - focus.Center.X);
            if (wall > RoomCornerCells * 16f || toBody < -focus.width * 0.5f || toBody > 24f * 16f)
            {
                _roomPressureFrames = 0;
                return;
            }
            if (++_roomPressureFrames < 12) return;
        }

        _roomPressureFrames = 0;
        float goalX = ArenaCenter.X - side * MathF.Min(12f * 16f, ArenaHalfW * 0.5f);
        float turnX = Math.Clamp(center.X, ArenaLeft + 16f, ArenaRight - 16f);
        float above = focus.Top.Y - PlayerHalf.Y - 16f;
        float below = focus.Bottom.Y + PlayerHalf.Y + 16f;
        // 已经离开本体所在的高度时，保留现在的高度横穿，不额外向天花板或地板靠。
        if (center.Y <= above) above = center.Y;
        if (center.Y >= below) below = center.Y;
        bool useAbove = ClearRoomEscapeRoute(center, turnX, goalX, above, focus);
        bool useBelow = ClearRoomEscapeRoute(center, turnX, goalX, below, focus);
        if (!useAbove && !useBelow) return;
        float climbCost = MathF.Abs(above - center.Y);
        if (above < center.Y && p.velocity.Y != 0f && p.wingTime < 12f) climbCost += 80f;
        bool over = useAbove && (!useBelow || climbCost <= MathF.Abs(below - center.Y));
        float row = over ? above : below;
        _roomEscapeSide = side;
        _roomEscapeGoal = new Vector2(goalX, row);
        _roomEscapeTurn = MathF.Abs(center.Y - row) > 16f ? new Vector2(turnX, row) : null;
        _roomEscapeBest = Vector2.Distance(center, RoomEscapeWaypoint.Value);
        _roomEscapeProgressAt = now;
        DiagLog.Write($"[room-escape] start {(side > 0 ? "right" : "left")} from=({center.X / 16f:0.0},{center.Y / 16f:0.0}) via={(over ? "above" : "below")} y={row / 16f:0.0} goal={goalX / 16f:0.0}");
    }

    bool ClearRoomEscapeRoute(Vector2 center, float turnX, float goalX, float y, NPC body)
    {
        if (y < ArenaTopY + PlayerHalf.Y || y > ArenaCenter.Y + ArenaHalfH - PlayerHalf.Y) return false;
        // 身子已经跟本体横向重叠时，先沿远离本体中心的方向离开，避免先穿过整个本体去找另一条通道。
        if (MathF.Abs(turnX - body.Center.X) < body.width * 0.5f + PlayerHalf.X &&
            (center.Y - body.Center.Y) * (y - center.Y) < 0f) return false;
        Vector2 turn = new(turnX, y), goal = new(goalX, y);
        return ClearRoomEscapeLeg(center, turn) && ClearRoomEscapeLeg(turn, goal);
    }

    static bool ClearRoomEscapeLeg(Vector2 from, Vector2 to)
    {
        int steps = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(from, to) / 8f));
        for (int i = 1; i <= steps; i++)
            if (Collision.SolidCollision(Vector2.Lerp(from, to, (float)i / steps) - PlayerHalf, Sim.PlayerW, Sim.PlayerH))
                return false;
        return true;
    }

    public void Count(out int safe, out int feasible)
    {
        safe = feasible = 0;
        for (int i = 0; i < N; i++)
        {
            if (Rejected[i] != PlanReject.None) continue;
            feasible++;
            if (Tier[i] == 0) safe++;
        }
    }

    // 偏好只看方向，不看幅度：Jev 说 Medium 不强制用钩爪，说 Small 也不禁止紧急时用钩爪
    public float PrefMatch(int i)
    {
        var (px, py) = GameMovement.Components(Pref.Intent.Direction);
        var (cx, cy) = GameMovement.Components(Candidates[i].Direction);
        if (px == cx && py == cy) return 1f;
        if (px != 0 && px == cx) return 0.5f;
        if (py != 0 && py == cy) return 0.3f;
        return 0f;
    }

    // ── 可执行性 ──────────────────────────────────────────────────────────
    PlanReject Feasible(int i, Player p, in BoundaryDistances solid, in BoundaryDistances world, bool hasHook)
    {
        Anchor[i] = null;
        LatchTick[i] = 0;
        _anchorSlot[i] = 0;
        if (i == MacroIndex) return MacroFeasible(p);
        DodgeIntent it = Candidates[i];
        if (it.Direction == DodgeDirection.Stay) return PlanReject.None;
        // 悬停一直按着"下"(见 GameMovement 悬停),中线绳旁同样会抓绳往下滑(11-18)
        if (it.Dash && _midRopeNoDown) return PlanReject.MidRope;
        if (it.Dash) return _canHover && p.velocity.Y != 0f && (_pillionRide ? p.mount.FlyTime > 0 : p.wingTime > 0f && !p.mount.Active) && p.grapCount == 0
            ? (GameMovement.Blocked(GameMovement.Components(it.Direction).Item1, 0, solid, world, p.velocity) ? PlanReject.Terrain : PlanReject.None)
            : PlanReject.Refused;
        var (x, y) = GameMovement.Components(it.Direction);
        if (GameMovement.Blocked(x, y, solid, world, p.velocity)) return PlanReject.Terrain;
        // 11-18:场地中线绳上/绳旁、脚到了最底层附近:按"下"会抓绳滑到封底下面,带钩爪的也一样(钩子松开后还按着下)
        if (y > 0 && _midRopeNoDown) return PlanReject.MidRope;
        bool hHook = x != 0 && it.HorizontalSize == Magnitude.Medium;
        bool vHook = y < 0 && it.VerticalSize == Magnitude.Medium;
        bool upLarge = y < 0 && it.VerticalSize == Magnitude.Large;
        bool downMount = y > 0 && it.VerticalSize == Magnitude.Large;
        // 向上 Large：坐骑起跳，没坐骑有翅膀 = 飞。向下 Large 只能是坐骑下砸，翅膀帮不上
        if (upLarge && _mount == MountID.None && _wingMax <= 0f) return PlanReject.NoMount;
        // 往下砸用 GameMovement.DownMountType(羽翼史莱姆优先,没有用黏鞍;按住下两者一样快)
        if (downMount && _mountDown == MountID.None) return PlanReject.NoMount;
        if (downMount && RoomLock && _mountDown == MountID.Slime && !p.mount.Active && !p.mount.CanMount(_mountDown, p))
            return PlanReject.NoMount;
        if (downMount && hHook) return PlanReject.MountHook;
        // 刚冲刺完不甩钩(11-13 主播:钩子挂在身后把人往回拽)
        if ((hHook || vHook) && global::AiTerra.DashGuard.JustDashed) return PlanReject.Refused;
        // 战斗骑着疾旋鼬(11-23,Jev/Fight/ChilletRide.cs):钩爪一挂上、换史莱姆起跳/下砸都会把它弄下来,骑着时不出这几种;
        // 骑着 10 秒内挨两下 ChilletRide 会自己下来、15 秒内放开
        if ((hHook || vHook || upLarge || downMount) && global::AiTerra.ChilletRide.NoHooks(p)) return PlanReject.Refused;
        // 有鞍时竖向不用钩爪(中等的向上动作不出候选):上下交给鞍,钩爪留给横向
        if (vHook && !hHook && _mount != MountID.None) return PlanReject.MountHook;
        if (!hHook && !vHook) return PlanReject.None;
        if (!hasHook) return PlanReject.NoHook;
        if (_m.HookBusy)
        {
            // 钩爪在飞/在拉：只有当前这个动作能接着用，别的钩爪方向执行层也打不出第二发
            if (i != _current) return PlanReject.HookBusy;
            Anchor[i] = _m.HookTarget;
            _anchorSlot[i] = HookBusySlot;
            return PlanReject.None;
        }
        if (Main.GameUpdateCount < _hookBanUntil) return PlanReject.HookFailed;
        if (_m.HookCoolingDown && !(FistReleased && _releaseDanger[0] <= Horizon && hHook) && !(_pinnedImmune > 0 && hHook)) return PlanReject.HookCooldown;
        if (vHook && p.velocity.Y <= -Tuning.RisingSpeed) return PlanReject.Rising;
        // 横钩也传竖向符号:钩+上/钩+下各在自己那半扇找挂点(GameMovement.TryHookPoint)
        int hy = vHook ? y : hHook ? Math.Sign(y) : 0;
        int slot = AnchorKey(hHook ? x : 0, hy, hHook && !vHook);
        Vector2? a = CachedAnchor(p, slot, hHook ? x : 0, hy, hHook && !vHook);
        if (a == null) return PlanReject.NoAnchor;
        // 失谐钩爪一挂上人就瞬移到挂点:有场地框时挂点在框外的不要。原来的出框降档只看 30 帧末端,
        // 11-10 晚石巨人一钩从 (1672,1239) 传到房外 (1662,1250),之后在左边神庙通道里越传越远,卡在两格高的缝里不动
        if (Tuning.TeleAnchorInBox && _teleHook && ArenaBox && AnchorOutsideBox(a.Value)) return PlanReject.NoAnchor;
        // 新模型:钩头按原版逐帧飞一遍,飞出射程挂不上的不要(挂到别的格照样用,拉向实际挂住那格)
        if (HookModelNav && !_teleHook && !FlyFor(slot, a.Value, out _, out _)) return PlanReject.NoAnchor;
        Anchor[i] = a;
        _anchorSlot[i] = slot + 1;
        return PlanReject.None;
    }

    // 这一 tick 从人中心朝 aim 打钩:挂在哪(钩头摆到的格中心)、飞几帧。按挂点槽缓存一 tick
    bool FlyFor(int slot, Vector2 aim, out Vector2 head, out int ticks)
    {
        if (_flyAt[slot] != Main.GameUpdateCount + 1)
        {
            _flyAt[slot] = Main.GameUpdateCount + 1;
            var r = NavHookAdapter.Fly(_p, _p.Center, aim, _flySpeed, GameMovement.HookRange(_p));
            _flyOk[slot] = r.HasValue;
            if (r is { } f) { _flyHead[slot] = f.Head; _flyTicks[slot] = f.Ticks; }
        }
        head = _flyHead[slot]; ticks = _flyTicks[slot];
        return _flyOk[slot];
    }

    // 挂住的钩头中心(原版 AI_007:ai[0]==2 = 挂上了),人就是朝它拉的
    static Vector2? LatchedHookHead(Player p)
    {
        for (int k = 0; k < Main.maxProjectiles; k++)
        {
            var pr = Main.projectile[k];
            if (pr.active && pr.owner == p.whoAmI && pr.aiStyle == 7 && pr.ai[0] == 2f) return pr.Center;
        }
        return null;
    }

    // 【钩爪预测探针】出钩那一 tick 记下当时选中候选的推演(挂上帧、10/20 帧后的位置),之后和实际比;
    // 中途换了动作就作废(那是行为变了,不是模型误差)。结果进整场统计 extra:hook_n / hook_latch_abs / hook_latch_signed / hook_pos10 / hook_pos20
    int _hpCand = -1, _hpLatch;
    ulong _hpIssue, _hpFire;
    bool _hpLatchSeen;
    readonly Vector2[] _hpPath = new Vector2[Stride];
    void HookProbeTick(Player p, GameMovement m, int current)
    {
        ulong now = Main.GameUpdateCount;
        if (_hpCand >= 0)
        {
            int k = (int)(now - _hpFire);
            if (current != _hpCand || m.HookIssuedTick != _hpIssue || k > Horizon) _hpCand = -1;
            else
            {
                if (!_hpLatchSeen && m.HookLatched)
                {
                    _hpLatchSeen = true;
                    int act = (int)(m.HookLatchedTick - m.HookIssuedTick);
                    PlanStats.Count("hook_latch_n");
                    PlanStats.Count("hook_latch_abs", Math.Abs(act - _hpLatch));
                    PlanStats.Count("hook_latch_signed", act - _hpLatch);
                }
                if (k == 10 || k == 20)
                {
                    PlanStats.Count("hook_pos" + k + "_n");
                    PlanStats.Count("hook_pos" + k, Vector2.Distance(p.Center, _hpPath[k]));
                }
            }
        }
        // 上一 tick 出的钩:_path 里还是上一 tick 的推演(这一 tick 还没重推)
        if (_hpCand < 0 && current >= 0 && current < N && IsHook(current) && !_teleHook && m.HookBusy && m.HookIssuedTick + 1 == now
            && m.HookIssuedTick != _hpIssue && _rolled[current])
        {
            _hpCand = current; _hpIssue = m.HookIssuedTick; _hpFire = m.HookIssuedTick; _hpLatch = LatchTick[current]; _hpLatchSeen = false;
            Array.Copy(_path, current * Stride, _hpPath, 0, Stride);
            PlanStats.Count("hook_n");
        }
    }

    // 挂点缓存：同一方向几 tick 内、人没挪出 1 格就复用，TryHookPoint 一次要扫几百步
    readonly Vector2?[] _anchorCache = new Vector2?[AnchorSlots];
    readonly bool[] _anchorKnown = new bool[AnchorSlots];
    ulong _anchorTick;
    Vector2 _anchorFrom;

    // (x, y, near) 各取 -1/0/1、0/1:0..17 不撞;HookBusySlot 是"沿用正在飞/在拉的那一钩",推演缓存键里 _anchorSlot 占 0..31
    const int AnchorSlots = 18, HookBusySlot = 30;
    static int AnchorKey(int x, int y, bool near) => (x + 1) * 6 + (y + 1) * 2 + (near ? 1 : 0);

    void RefreshAnchorCache(Player p)
    {
        if (Main.GameUpdateCount - _anchorTick < (ulong)Tuning.HookCacheTicks &&
            Vector2.DistanceSquared(p.Center, _anchorFrom) < 16f * 16f) return;
        Array.Clear(_anchorKnown);
        _anchorTick = Main.GameUpdateCount;
        _anchorFrom = p.Center;
    }

    Vector2? CachedAnchor(Player p, int slot, int x, int y, bool near)
    {
        if (!_anchorKnown[slot])
        {
            _anchorCache[slot] = GameMovement.TryHookPoint(p, x, y, near, out Vector2 t) ? t : null;
            _anchorKnown[slot] = true;
        }
        return _anchorCache[slot];
    }

    // 身上的钩爪是失谐钩爪(弹幕 935):钩头一挂上人就被传到钩点(原版 DoQueenSlimeHookTeleport,见 NavProfile.HookTeleports)
    internal static bool HookTeleports(Player p)
    {
        Item item = p.miscEquips[4];
        if (item == null || item.shoot <= 0 || !Main.projHook[item.shoot])
        {
            item = null;
            for (int s = 0; s < 58; s++)
            {
                Item it = p.inventory[s];
                if (it.shoot > 0 && Main.projHook[it.shoot]) { item = it; break; }
            }
        }
        return item != null && item.shoot == ProjectileID.QueenSlimeHook;
    }
    bool _teleHook;

    // 给 Dodge.DeathrayRule 用:钩头飞行速度(px/帧)、传送钩挂点在不在场地框外
    internal static float HookFlySpeedOf(Player p) => HookFlySpeed(p, PlannerTuning.Default.DefaultHookFlySpeed);
    internal bool TeleAnchorOutside(Vector2 a) => ArenaBox && AnchorOutsideBox(a);

    static float HookFlySpeed(Player p, float fallback)
    {
        Item item = p.miscEquips[4];
        if (item == null || item.shoot <= 0 || !Main.projHook[item.shoot])
        {
            item = null;
            for (int s = 0; s < 58; s++)
            {
                Item it = p.inventory[s];
                if (it.shoot > 0 && Main.projHook[it.shoot]) { item = it; break; }
            }
        }
        if (item == null || item.shootSpeed <= 0f) return fallback;
        int extra = ContentSamples.ProjectilesByType.TryGetValue(item.shoot, out Projectile proj) ? proj.extraUpdates : 0;
        return item.shootSpeed * (extra + 1);
    }

    // ── 玩家推演 ──────────────────────────────────────────────────────────
    static Vector2 Center(in Sim.State s) => new(s.Px + Sim.PlayerW * 0.5f, s.Py + Sim.PlayerH * 0.5f);
    float RolloutY(Player p) => RoomLock && p.mount.Active && p.mount.Type == MountID.Slime || _hoverRide
        ? p.Bottom.Y - Sim.PlayerH : p.position.Y;

    void Rollout(int i)
    {
        if (i == MacroIndex) { RolloutMacro(i); return; }
        DodgeIntent it = Candidates[i];
        var (x, y) = GameMovement.Components(it.Direction);
        bool up = y < 0, down = y > 0;
        // 悬停候选:不往上、一直按下,空中按住跳(见 Sim.Step 的 hovering)
        bool hover = it.Dash;
        if (hover) { up = false; down = true; }
        bool mountLarge = !hover && it.VerticalSize == Magnitude.Large && (down ? _mountDown : _mount) != MountID.None;
        bool mountDown = mountLarge && down;
        int slimeBoost = !_hoverRide && RoomLock && mountDown && _mountDown == MountID.Slime ? Mount.mounts[_mountDown].heightBoost : 0;
        _slimeDescentBoost[i] = slimeBoost;
        // 输入完全相同的候选只推一次（DownSmall/DownLarge 没坐骑时、UpLarge 靠翅膀时和 UpSmall 一样）。
        // 当前动作不复用：它的二段跳/钩爪状态跟新动作不一样
        int vmode = hover ? 5 : slimeBoost > 0 ? 4 : up ? (mountLarge && _p.velocity.Y == 0f ? 3 : 1) : down ? 2 : 0;
        int key = ((x + 1) * 6 + vmode) * 32 + _anchorSlot[i];
        _rollKey[i] = key;
        if (i != _current)
            for (int j = 0; j < i; j++)
                if (_rolled[j] && j != _current && _rollKey[j] == key) { CopyRollout(j, i); return; }

        // 【鞍的推演】(11-10 实测):只有站在地上往上的大动作才骑鞍 —— 起跳 MountJumpSpeed 连着 MountJumpFrames 帧、没有翅膀,
        // 升到顶(竖直速度转正)下鞍,之后按有翅膀的普通物理接着算。人在半空的向上大动作不骑鞍,和普通向上一样(有翅膀就飞)。
        // 祭坛房向下骑黏鞍：重力和速度封顶照旧，干地第二次纵向碰撞让实际下降位移翻倍。
        bool mountJump = mountLarge && up && _p.velocity.Y == 0f;
        Sim.Params ph = mountJump ? _phMount : mountDown ? _phNoWing : _ph;
        _noWings[i] = mountDown;
        bool dismounted = false;
        var s = new Sim.State
        {
            Px = _p.position.X, Py = RolloutY(_p), Vx = _p.velocity.X, Vy = _p.velocity.Y,
            JumpFramesLeft = _p.jump, JumpHStart = _p.jump > 0 ? ph.JumpHeight : 0,
            WasWet = _p.wet, Grounded = _p.velocity.Y == 0f, WingTime = _pillionRide ? Port145Compat.PillionFlyFramesLeft(_p) : _p.wingTime
        };
        bool hook = Anchor[i].HasValue;
        Vector2 anchor = Anchor[i] ?? default;
        bool continuing = hook && _m.HookBusy && i == _current;
        int latch = int.MaxValue, pulled = 0;
        if (hook)
        {
            float d0 = Vector2.Distance(_p.Center, anchor);
            if (continuing && _m.HookLatched)
            {
                latch = 1;
                pulled = (int)(Main.GameUpdateCount - _m.HookLatchedTick);
                if (HookModelNav && _liveHead is Vector2 lh) anchor = lh;
            }
            else if (HookModelNav && !_teleHook && !continuing && _anchorSlot[i] > 0 && FlyFor(_anchorSlot[i] - 1, anchor, out Vector2 fh, out int ft))
            {
                anchor = fh;
                latch = Math.Max(1, ft + HookLatchLag);
            }
            else
            {
                float flown = continuing ? (Main.GameUpdateCount - _m.HookIssuedTick) * _flySpeed : 0f;
                latch = Math.Max(1, (int)MathF.Ceiling((d0 - flown) / _flySpeed));
            }
        }
        LatchTick[i] = hook ? latch : 0;

        // 跳：执行层 ApplyJump 对向上动作一直按着跳（落地松一帧再按）。所以空中按住 = 续跳，跳用完了有翅膀就飞，
        // 飞行时间耗尽就滑翔。新动作人在空中、有二段跳 → 先松一帧，第 2 tick 起跳
        bool airHop = up && _p.velocity.Y != 0f && _extraJump && i != _current;
        int relaunchAt = _p.velocity.Y == 0f ? 1 : int.MaxValue;
        bool pulling = false, released = false, usedHop = false;
        int blocked = 0, active = 0, onPlatform = 0;
        float wingUsed = 0f;
        int b = i * Stride;
        _path[b] = Center(s);
        _states[b] = s;
        for (int t = 1; t <= Horizon; t++)
        {
            if (hook && !pulling && !released && t >= latch)
            {
                pulling = true;
                if (Tuning.HookRestoresWingTime && _wingMax > 0f && !mountLarge) s.WingTime = _wingMax;
                // 【失谐钩爪】挂上这一帧就被传过去:朝钩点每步 12 像素、过碰撞走到撞住(最多 150 步),不是一帧帧慢慢拉。
                // 以前按慢慢拉推演,实际人一下子到了墙角/顶上的凹处再挂着(11-10 石巨人三场都卡在祭坛房右上角挨拳头)
                if (_teleHook)
                {
                    for (int k = 0; k < 150; k++)
                    {
                        Vector2 tc = Center(s), tto = anchor - tc;
                        float td = tto.Length();
                        if (td <= 0.5f) break;
                        Vector2 tv = tto * (MathF.Min(12f, td) / td);
                        Vector2 tr = Terraria.Collision.TileCollision(new Vector2(s.Px, s.Py), tv, Sim.PlayerW, Sim.PlayerH, true, true);
                        if (MathF.Abs(tr.X) + MathF.Abs(tr.Y) < 0.01f) break;
                        s.Px += tr.X; s.Py += tr.Y;
                    }
                    s.Vx = 0f; s.Vy = 0f; s.Grounded = false;
                }
            }
            bool jump = false;
            if (pulling)
            {
                Vector2 c = Center(s);
                Vector2 to = anchor - c;
                float d = to.Length();
                if (d > GameMovement.HookReleaseCells * 16f && pulled < GameMovement.HookMaxPullTicks)
                {
                    // 拉拽：原版钩爪每 tick 把速度设成指向挂点，不受重力；拉拽路径照样过地形碰撞
                    Vector2 v = to * (MathF.Min(_pullSpeed, d) / d);
                    Vector2 r = Terraria.Collision.TileCollision(new Vector2(s.Px, s.Py), v, Sim.PlayerW, Sim.PlayerH);
                    if (MathF.Abs(r.X - v.X) > 0.01f || MathF.Abs(r.Y - v.Y) > 0.01f) blocked++;
                    active++;
                    s.Px += r.X; s.Py += r.Y; s.Vx = r.X; s.Vy = r.Y;
                    s.JumpFramesLeft = 0; s.JumpHStart = 0; s.Grounded = false;
                    pulled++;
                    _path[b + t] = Center(s);
                    continue;
                }
                // 跳脱 = 一次起跳（执行层 hookJump），之后带着拉拽的惯性走普通物理
                pulling = false; released = true;
                if (HookModelNav && !_teleHook)
                {
                    // 原版挂着按跳(HookSprintSim.Step 同一条):这一帧速度先设成拉力;1.4.5 规则上一帧速度 <2 才满跳,
                    // 否则只松钩、拉力速度原样带走(竖直 +0.01)。执行层在离钩点 3 格内/拉满 24 帧松,这时多半还在全速拉 → 不跳
                    Vector2 pv = d > 0.001f ? to * (MathF.Min(_pullSpeed, d) / d) : Vector2.Zero;
                    bool full = _gj145 ? new Vector2(s.Vx, s.Vy).Length() < 2f && !(pv.Y > 0f && s.Vy == 0f) : pv.Y == 0f;
                    s.Vx = pv.X;
                    if (full) { s.Vy = -ph.JumpSpeed; s.JumpFramesLeft = _gj145 ? ph.JumpHeight : ph.JumpHeight / 2; s.JumpHStart = 0; jump = true; }
                    else { s.Vy = pv.Y + 0.01f; s.JumpFramesLeft = 0; s.JumpHStart = 0; jump = false; }
                }
                else
                {
                    s.JumpFramesLeft = ph.JumpHeight; s.JumpHStart = 0;
                    jump = true;
                }
            }
            else if (hover) jump = s.Vy != 0f;
            else if (up)
            {
                if (airHop && !usedHop && t <= 2)
                {
                    if (t == 2) { s.JumpFramesLeft = ph.JumpHeight; s.JumpHStart = 0; jump = true; usedHop = true; }
                }
                else if (s.Vy != 0f) jump = true;
                else if (t >= relaunchAt) { s.JumpFramesLeft = ph.JumpHeight; s.JumpHStart = 0; jump = true; }
            }
            bool wasAir = s.Vy != 0f;
            float wingBefore = s.WingTime;
            var input = new Sim.ControlInput { Left = x < 0, Right = x > 0, Jump = jump, Down = down, Up = up };
            s = Sim.Step(s, input, ph, out bool clipX, out _, slimeBoost);
            // 羽翼史莱姆骑上不下(执行层 pillionStay),只有黏鞍到顶下鞍接翅膀
            if (mountJump && !dismounted && t > 2 && s.Vy >= 0f && _mount != MountID.QueenSlime) { dismounted = true; ph = _ph; }
            if (s.WingTime < wingBefore) wingUsed += wingBefore - s.WingTime;
            // B 只算"想主动移动但被挡"，站在平台上的重力截断不算
            if (x != 0) { active++; if (clipX) blocked++; }
            if (up && wasAir && s.Grounded) relaunchAt = t + 2;
            if (Standing(s)) onPlatform++;
            _path[b + t] = Center(s);
            _states[b + t] = s;
        }
        _end[i] = s;
        PlatformScore[i] = (float)onPlatform / Horizon;
        _blocked[i] = blocked;
        _active[i] = active;
        float wingCost = _wingMax > 0f ? MathF.Min(1f, wingUsed / _wingMax) : 0f;
        _resource[i] = (hook ? 1f : mountLarge ? MountResource : 0f) + (usedHop ? 0.5f : 0f) + 0.5f * wingCost;
        _rolled[i] = true;
    }

    // ── 最近平台 ──────────────────────────────────────────────────────────
    ulong _platTick;
    Vector2 _platFrom;
    bool _platValid;

    void RefreshPlatformTarget(Player p)
    {
        PlannerTuning T = Tuning;
        Vector2 c = p.Center;
        float rescan = T.ReturnRescanTiles * 16f;
        if (_platValid && Main.GameUpdateCount - _platTick < (ulong)T.ReturnCacheTicks &&
            MathF.Abs(c.X - _platFrom.X) < rescan && MathF.Abs(c.Y - _platFrom.Y) < rescan) return;
        _platValid = true;
        _platTick = Main.GameUpdateCount;
        _platFrom = c;
        int cx = (int)(c.X / 16f), footY = (int)((p.position.Y + p.height + 1f) / 16f);
        if (NearestPlatform(cx, footY, T.ReturnScanTiles, T.ReturnSameLayerRows, T.ReturnOtherLayerRows, out int tx, out int ty))
        {
            PlatformTarget = new Vector2(tx * 16f + 8f, ty * 16f - Sim.PlayerH * 0.5f);
            PlatformDistTiles = Math.Abs(tx - cx);
        }
        else
        {
            PlatformTarget = null;
            PlatformDistTiles = -1;
        }
    }

    // 从 (cx, footY) 往左右各扫 scan 列，按水平距离由近到远；先只看同一层（|dy| ≤ sameRows），
    // 一列都没有再看上下层（sameRows < |dy| ≤ otherRows）。平台 = tileSolidTop 且上面两格不是实心（站得上去）
    internal static bool NearestPlatform(int cx, int footY, int scan, int sameRows, int otherRows, out int tx, out int ty)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            int lo = pass == 0 ? 0 : sameRows + 1, hi = pass == 0 ? sameRows : otherRows;
            for (int dx = 0; dx <= scan; dx++)
            for (int side = -1; side <= 1; side += 2)
            {
                if (dx == 0 && side > 0) continue;
                int x = cx + side * dx;
                if (x < 1 || x >= Main.maxTilesX - 1) continue;
                for (int ady = lo; ady <= hi; ady++)
                for (int sgn = -1; sgn <= 1; sgn += 2)
                {
                    if (ady == 0 && sgn > 0) continue;
                    int y = footY + sgn * ady;
                    if (y < 3 || y >= Main.maxTilesY - 1) continue;
                    if (!IsPlatform(x, y) || BlocksBody(x, y - 1) || BlocksBody(x, y - 2)) continue;
                    tx = x; ty = y;
                    return true;
                }
            }
        }
        tx = ty = 0;
        return false;
    }

    // 人此刻站在平台上（竖直速度 0、脚下一排有 tileSolidTop）。战斗结束时判断要不要导航回平台用
    public static bool OnPlatform(Player p)
    {
        if (p.velocity.Y != 0f) return false;
        int y = (int)((p.position.Y + p.height + 1f) / 16f);
        int x0 = (int)(p.position.X / 16f), x1 = (int)((p.position.X + p.width - 1f) / 16f);
        for (int x = Math.Max(1, x0); x <= x1 && x < Main.maxTilesX - 1; x++)
            if (y > 0 && y < Main.maxTilesY && IsPlatform(x, y)) return true;
        return false;
    }

    // 【摔下去】。原来只把"被打到"算危险,天桥上往外走一步、在平台上按"下"穿下去都算 tier 0 安全,
    // 2026-10-29 天路上打鸟妖:一次 RightSmallDownSmall 穿桥掉下去,一次近战贴身走出桥头,摔了 1290 血。
    // 30 tick 末:站住了 = 摔了多深就是脚下降了多少行;还悬在半空 = 往下找落地点(按"下"的候选平台接不住人)。
    // 比 CliffRows 深、而且比"不动"那条深出 3 行以上 → 划掉。人本来就在往下掉时大家一样深,不划
    bool Cliff(int i)
    {
        bool down = GameMovement.Components(Candidates[i].Direction).Item2 > 0;
        // 【平台堆里按下换层】(11-07 骷髅王第六~七场:分层加分加上了,人照样一直在最上层):
        // 按"下"一律当"平台接不住",从最上层往下找落点把下面 5 层全穿过去量到地面,深过 CliffRows 就划掉 ——
        // 往下的候选一个都没进比较。场地里不是最底层、30 tick 末也还没穿出最底层的,放开下键下一层就接住,按接得住算。
        // 最底层往下穿、单层天桥上按下(10-29 摔 1290 血那种)照旧按接不住算
        bool through = down && !InStackDrop(i);
        // 【场地里穿出最底层】(11-08 史莱姆皇后 战斗平台2:右半边最底层下面是一池丛林积水,躲不开(T2)时按下穿下去,
        // 泡在水里跑不动,最后 13 秒在水里挨了 2 下冲击波、5 下本体死掉)。最底层就是地板,往下穿出平台堆一律划掉;
        // 人已经在最底层下面时不管(让它爬回去)
        // 带钩爪的也算(第三场:RightMediumDownSmall 在最底层,钩子松开后按下穿下去 0.6 秒)
        // 11-18:只铺好一层的场地(/arena_go 按铺好的层开框,ArenaLayers = 1)也管
        if (down && ArenaBox && ArenaLayers >= 1 && LayerOf(_startCenterX, _startFeetRow) == 0)
        {
            Sim.State e = _end[i];
            if (LayerOf(e.Px + Sim.PlayerW * 0.5f, (int)((e.Py + Sim.PlayerH - 1f) / 16f)) == -1) return true;
        }
        // 12-01 传奇克眼:不按"下"也会掉出最底层(横着走出最底层的边、甩钩钩到底下的地),一样划掉。
        // 人在平台堆里(第 0 层及以上)、30 tick 末脚到了最底层下面 → 划掉;已经在底下的不管(让它爬回去)
        if (FloorGuard && ArenaBox && ArenaLayers >= 2 && LayerOf(_startCenterX, _startFeetRow) >= 0)
        {
            Sim.State e = _end[i];
            if (LayerOf(e.Px + Sim.PlayerW * 0.5f, (int)((e.Py + Sim.PlayerH - 1f) / 16f)) == -1) return true;
        }
        // 有翅膀(随时扇/滑翔接住)或免摔落(幸运马蹄这类,原版 noFallDmg)时摔多深都不算悬崖(主播 11-10)。岩浆照旧
        int rows = _fallSafe ? 0 : FallRows(_end[i], through);
        if (rows > Tuning.CliffRows && rows > _startFall + 3) return true;
        // 【掉岩浆】:地狱桥上往桥外挪两格、掉五行就进岩浆,不到 CliffRows 原来算安全(2026-11-03 铺桥被打下桥)。
        // "不动"本来就要掉进岩浆时大家一样,不划
        return !_startLava && LavaBelow(_end[i], through);
    }

    // 这条候选是"平台堆里、不是最底层"往下换层,30 tick 末也还在最底层或以上
    bool InStackDrop(int i)
    {
        if (!ArenaBox || ArenaLayers < 2 || IsHook(i)) return false;
        if (LayerOf(_startCenterX, _startFeetRow) < 1) return false;
        Sim.State e = _end[i];
        return LayerOf(e.Px + Sim.PlayerW * 0.5f, (int)((e.Py + Sim.PlayerH - 1f) / 16f)) >= 0;
    }

    int _startFeetRow, _startFall;
    bool _startLava;
    // 11-18:人在场地中线绳那一列、脚到了最底层附近(Arena.MidRopeNoDown),这一 tick 往下的候选全划掉
    bool _midRopeNoDown;

    // ── 【没开场地框时别掉出脚下这片地】(11-18 联机第四天"钻狗洞",见 PlannerTuning.EdgeDropRows) ──
    // 史莱姆皇后那几场没开场地框(框按 6 层算会把人往没建的层拉,开打前关了),两人都有翅膀,FallSafeNoCliff 下摔多深都不划,
    // 规则"射程外往 boss 靠 → RightSmallDownSmall"、躲弹力凝胶的 DownSmall 一路把人带出 474 层东头,掉进 520 多行的洞里(鱼 1510876~1511164)。
    // 记住最近站过的那片地(行、左右边),候选 30 tick 末往下的落脚点比它深 EdgeDropRows 行以上就扣分
    int _surfRow = -1, _surfL, _surfR, _surfDropRows;
    ulong _surfTick;
    int _surfScanX = int.MinValue, _surfScanRow = int.MinValue;
    ulong _surfScanTick;
    public int SurfaceRow => _surfRow;
    public (int left, int right) SurfaceSpanCols => (_surfL, _surfR);
    public readonly float[] EdgeScore = new float[N];

    void UpdateSurface(Player p)
    {
        PlannerTuning T = Tuning;
        ulong now = Main.GameUpdateCount;
        if (_surfRow >= 0 && now - _surfTick > (ulong)Math.Max(1, T.EdgeMemoryTicks)) _surfRow = -1;
        if (p.velocity.Y != 0f || p.pulley || p.grapCount > 0) return;
        int row = (int)((p.position.Y + p.height + 1f) / 16f);
        int cx = (int)(p.Center.X / 16f);
        // 站着不动时别每帧扫:同一行、挪了不到 2 格、30 帧内只扫一次
        if (row == _surfScanRow && Math.Abs(cx - _surfScanX) < 2 && now - _surfScanTick < 30)
        {
            if (_surfRow == row) _surfTick = now;
            return;
        }
        _surfScanX = cx; _surfScanRow = row; _surfScanTick = now;
        if (!SurfaceSpan(cx, row, out int l, out int r) || r - l + 1 < T.EdgeSurfaceMinCells) return;
        _surfRow = row; _surfL = l; _surfR = r; _surfTick = now;
        // 站在场地平台堆里时,往下一层(层间距)不算掉洞:大战斗平台层距 20,掉一层是正常换层
        _surfDropRows = T.EdgeDropRows;
        var site = global::AiTerra.Arena.Sites().Find(b => b.Covers(cx, row));
        if (site != null) _surfDropRows = Math.Max(_surfDropRows, global::AiTerra.Arena.GapOf(site));
    }

    // 脚下这片地往左右各走多远(格):每一列在上一列的行 ±1 里找能站的(实心/平台),最多容 2 格的缺口(中线绳那格、半截台阶)
    static bool SurfaceSpan(int cx, int row, out int left, out int right)
    {
        left = right = cx;
        if (!Footing(cx, row)) { int r0 = row; if (!FootNear(cx, ref r0)) return false; row = r0; }
        for (int dir = -1; dir <= 1; dir += 2)
        {
            int r = row, gap = 0, x = cx, last = cx;
            for (int k = 1; k <= 200; k++)
            {
                x = cx + dir * k;
                if (x < 2 || x >= Main.maxTilesX - 2) break;
                int rr = r;
                if (FootNear(x, ref rr)) { r = rr; gap = 0; last = x; }
                else if (++gap > 2) break;
            }
            if (dir < 0) left = last; else right = last;
        }
        return true;
    }

    static bool FootNear(int x, ref int row)
    {
        if (Footing(x, row)) return true;
        if (Footing(x, row - 1)) { row--; return true; }
        if (Footing(x, row + 1)) { row++; return true; }
        return false;
    }

    static bool Footing(int x, int y)
    {
        if (x < 1 || y < 3 || x >= Main.maxTilesX - 1 || y >= Main.maxTilesY - 1) return false;
        Tile t = Main.tile[x, y];
        return t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) && !BlocksBody(x, y - 1);
    }

    // s 这一身往下第一块接得住人的格(平台也算:30 tick 后松开下键平台就接住);站着就是脚下那行。找到 _startFeetRow + CliffScan 为止
    int LandRow(in Sim.State s)
    {
        int feet = (int)((s.Py + Sim.PlayerH - 1f) / 16f);
        if (s.Grounded || MathF.Abs(s.Vy) <= 0.01f && Standing(s)) return feet + 1;
        int x0 = Math.Max(1, (int)(s.Px / 16f)), x1 = Math.Min(Main.maxTilesX - 2, (int)((s.Px + Sim.PlayerW - 1f) / 16f));
        int stop = Math.Min(Main.maxTilesY - 2, Math.Max(_startFeetRow, feet) + Tuning.CliffScan);
        for (int y = feet + 1; y <= stop; y++)
            for (int x = x0; x <= x1; x++)
            {
                Tile t = Main.tile[x, y];
                if (t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType])) return y;
            }
        return stop + 1;
    }

    // 掉出这片地的扣分(≤0)。没开场地框、记着一片地时才算
    float EdgeDropPenalty(int i)
    {
        if (ArenaBox || _surfRow < 0 || Tuning.WEdgeDrop <= 0f) return 0f;
        int deep = LandRow(_end[i]) - _surfRow;
        if (deep <= _surfDropRows) return 0f;
        return -Tuning.WEdgeDrop * MathF.Min(1f, 0.5f + (deep - _surfDropRows) / 40f);
    }
    // 摔不疼:身上有翅膀,或者免摔落(幸运马蹄及合成品等,Player.noFallDmg)
    bool _fallSafe;

    // ── 【战斗区:到头宁可吃一下也别往外退】(11-23 大师第一天:史王/克眼每轮都有"退到平台外 → 掉下去/掉水里 → 被追死";
    // 观众:"走位到头宁可吃一下反向跑,也别继续往水里钻";主播:"战斗模型确实要更新") ──
    // 以前出平台、掉下去只扣分(EdgeDropPenalty),选候选先比安全档:往外退一步躲开这一下(T0)永远赢过原地挨一下(T1),一路退到平台外。
    // 现在 boss 战里没开场地框时,开打那一刻站的那片平台 + 上下 ZoneScanRows 行里叠着的平台层 = 战斗区(左右边、最底层)。
    // 候选 30 帧末 出了战斗区左右边 / 往下落的落点比最底层还低 ZoneDropRows 行 / 身子泡在水里(水、蜂蜜、微光;岩浆另有 Cliff)= 出区。
    // Better 里:一个出区一个不出区,不出区那个不会被这一下打死就选它(出区的只在"不出就死"时才选)。人已经在区外时,回区的候选同样优先。
    // 开了场地框(自己建的战斗平台)只管水,左右/层由框那套管。/combat_tune {"fight_zone":false} 关
    public static bool FightZone = true;
    const int ZoneScanRows = 30, ZoneDropRows = 3, ZoneEdgeSlackPx = 8;
    public readonly int[] OffZone = new int[N];
    bool _zoneOn;
    int _zoneL, _zoneR, _zoneFloor, _zoneFocus = -1;
    ulong _zoneTick;
    public string ZoneNote { get; private set; } = "";

    // boss 没了(Dodge.FightEnd):下一场重新量
    public void ClearZone() { _zoneOn = false; _zoneFocus = -1; }
    // 战斗区左右边(px),没开框、量好了才有。给 Dodge "太近就退"那条看往外还剩多少地方
    public (float left, float right)? ZoneSpanPx => FightZone && _zoneOn && !ArenaBox ? (_zoneL * 16f, (_zoneR + 1) * 16f) : null;
    // 战术层(Jev/Tactic/TacticBrain)读:战斗区左右列、最底层行、各层平台所在行(含开打时脚下那行)
    public bool ZoneOn => _zoneOn;
    public int ZoneLeft => _zoneL;
    public int ZoneRight => _zoneR;
    public int ZoneFloor => _zoneFloor;
    public readonly System.Collections.Generic.List<int> ZoneLayerRows = new();

    void UpdateFightZone(Player p, NPC focus, bool bossFight)
    {
        ulong now = Main.GameUpdateCount;
        if (!FightZone || !bossFight || focus == null) { if (_zoneOn && now - _zoneTick > 600) _zoneOn = false; return; }
        // 超过 10 秒没在打 boss = 新的一场,重新量(11-23 复测:新召的 boss 占了同一个编号,沿用了上一场的区)。
        // 不在 ResetFight 里清:走位中途收手又开打(掉下去以后)会在池底重量出一个错的区
        if (_zoneOn && now - _zoneTick > 600) _zoneOn = false;
        _zoneTick = now;
        int cx = (int)(p.Center.X / 16f), row = (int)((p.position.Y + p.height + 1f) / 16f);
        // 换了个 boss、或者人离战斗区 80 格外(传送/魔镜回家又传回来):站稳了就重新量
        bool far = _zoneOn && (cx < _zoneL - 80 || cx > _zoneR + 80 || Math.Abs(row - _zoneFloor) > 80);
        // 同一场里换目标(克苏鲁之仆)不重量:11-23 复测换到仆从那一下按人当时站的池底量出一个错的区。新的一场靠 Dodge.FightEnd 调 ClearZone
        if (_zoneOn && !far) return;
        if (p.velocity.Y != 0f || p.grapCount > 0) { if (far) _zoneOn = false; return; }
        if (!SurfaceSpan(cx, row, out int l, out int r) || r - l + 1 < Tuning.EdgeSurfaceMinCells) { _zoneOn = false; return; }
        int floor = row, minL = l, maxR = r, layers = 1;
        ZoneLayerRows.Clear();
        ZoneLayerRows.Add(row);
        // 上下叠着的平台层(三层天桥):这一行在开打那片的左右范围里有一半以上是平台块,算一层;左右边取各层并起来(各层往外最多再伸 15 格)
        for (int y = Math.Max(5, row - ZoneScanRows); y <= Math.Min(Main.maxTilesY - 5, row + ZoneScanRows); y++)
        {
            if (Math.Abs(y - row) <= 2) continue;
            int plat = 0;
            for (int x = l; x <= r; x++)
            {
                Tile t = Main.tile[x, y];
                if (t.HasTile && !t.IsActuated && TileID.Sets.Platforms[t.TileType]) plat++;   // 原版平台 tileSolid 也是 true,要按 Sets.Platforms 认
            }
            if (plat * 2 < r - l + 1) continue;
            layers++;
            ZoneLayerRows.Add(y);
            if (y > floor) floor = y;
            int mid = (l + r) / 2, ll = mid, rr = mid;
            for (int x = mid; x >= l - 15 && x > 1; x--) { Tile t = Main.tile[x, y]; if (t.HasTile && Main.tileSolidTop[t.TileType]) ll = x; else if (x < l) break; }
            for (int x = mid; x <= r + 15 && x < Main.maxTilesX - 2; x++) { Tile t = Main.tile[x, y]; if (t.HasTile && Main.tileSolidTop[t.TileType]) rr = x; else if (x > r) break; }
            minL = Math.Min(minL, ll); maxR = Math.Max(maxR, rr);
        }
        _zoneOn = true; _zoneFocus = focus.whoAmI; _zoneL = minL; _zoneR = maxR; _zoneFloor = floor;
        ZoneNote = $"战斗区 x {minL}~{maxR} 最底层 {floor} 行 {layers} 层";
        DiagLog.Write($"[fight-zone] {ZoneNote} 打 {focus.TypeName} 人({cx},{row})");
    }

    // 这条候选 30 帧末出没出战斗区
    // 要挨打(Tier≠0)的候选末端离战斗区左右边不到 ZoneKnockPx 也算出区:挨一下会被击退好几格(11-23 复测:克眼连撞两下把人从
    // 平台右边推出 3 格,没翅膀回不来,掉进水里)。宁可在离边远的地方挨这一下
    const float ZoneKnockPx = 4f * 16f, ZoneSoftPx = 6f * 16f, ZoneSoftW = 2f;
    int OffZoneOf(int i)
    {
        if (OffZoneState(_end[i])) return 2;
        if (Tier[i] == 0 || !FightZone || !ZoneBounds(out float lPx, out float rPx, out _)) return 0;
        float cx = _end[i].Px + Sim.PlayerW * 0.5f;
        return cx < lPx + _knockPx || cx > rPx - _knockPx ? 1 : 0;
    }
    // 【骷髅王离边多留几格】(12-01 战斗录像:笔记本几场每次第一次出平台都在左边界 3270 列,是被头撞飞出去的,平台下面是坑)。
    // 要挨打的候选末端离战斗区左右边不到这么多格就算出区。骷髅王(头和手)SkelKnockCells,别的 boss 照旧 ZoneKnockPx(4 格)
    public static float SkelKnockCells = 8f;
    float _knockPx = ZoneKnockPx;

    bool OffZoneState(in Sim.State e)
    {
        if (!FightZone) return false;
        // 泡水:开没开框都管(11-08 史莱姆皇后也是掉进平台底下的水里)
        if (Terraria.Collision.WetCollision(new Vector2(e.Px, e.Py), Sim.PlayerW, Sim.PlayerH)) return true;
        if (!ZoneBounds(out float lPx, out float rPx, out int floor)) return false;
        float cx = e.Px + Sim.PlayerW * 0.5f;
        if (cx < lPx - ZoneEdgeSlackPx || cx > rPx + ZoneEdgeSlackPx) return true;
        return LandRow(e) > floor + ZoneDropRows;
    }

    // 【开了场地框也按"战斗区"硬管左右边和最底层】(12-01 战斗录像:骷髅王在战斗平台1 开了框反而更容易出平台——
    // 新组 20~58% 的时间在平台外、掉到平台下 100 行,没开框的旧组 2~7%。原因是开了框以后战斗区这条"出区的候选只在不出就死时才选"
    // 整个关掉,框只剩扣分,安全档永远压过扣分,人一路往外退、掉下去,"出了场地框"规则只会往上跳、身边有危险还让位,爬不回来)。
    // 开着框:左右 = 框的左右边(Dodge.SetSiteBox 给,骷髅王/女皇/月总是整座场地宽)、最底层 = 框底那一层;没开框照旧用开打时量的战斗区。
    // /combat_tune {"box_zone":false} 回到开了框就不管
    public static bool BoxZone = true;
    bool ZoneBounds(out float leftPx, out float rightPx, out int floorRow)
    {
        if (ArenaBox)
        {
            leftPx = ArenaCenter.X - ArenaHalfW; rightPx = ArenaCenter.X + ArenaHalfW; floorRow = ArenaFloorRow;
            return BoxZone && ArenaFloorRow > 0;
        }
        leftPx = _zoneL * 16f; rightPx = (_zoneR + 1) * 16f; floorRow = _zoneFloor;
        return _zoneOn;
    }

    // s 这一身(30 tick 末)泡在岩浆里,或者悬空、往下到落地之前要穿过岩浆
    bool LavaBelow(in Sim.State s, bool throughPlatforms)
    {
        int top = (int)(s.Py / 16f), feet = (int)((s.Py + Sim.PlayerH - 1f) / 16f);
        int x0 = Math.Max(1, (int)(s.Px / 16f)), x1 = Math.Min(Main.maxTilesX - 2, (int)((s.Px + Sim.PlayerW - 1f) / 16f));
        bool standing = s.Grounded || _hoverRide || MathF.Abs(s.Vy) <= 0.01f && Standing(s);
        int bottom = standing ? feet : Math.Min(_startFeetRow + Tuning.CliffScan, Main.maxTilesY - 2);
        for (int y = Math.Max(1, top); y <= bottom; y++)
        {
            bool landed = false;
            for (int x = x0; x <= x1; x++)
            {
                Tile t = Main.tile[x, y];
                if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) return true;
                if (y > feet && t.HasTile && !t.IsActuated && (BlocksBody(x, y) || !throughPlatforms && Main.tileSolidTop[t.TileType])) landed = true;
            }
            if (landed) return false;
        }
        return false;
    }

    // 从 s 往下还要掉几行(以这一 tick 开始时脚下那行为基准);一直找到 CliffScan 行都没地 = CliffScan
    int FallRows(in Sim.State s, bool throughPlatforms)
    {
        int feet = (int)((s.Py + Sim.PlayerH - 1f) / 16f);
        // 骑悬停坐骑:不往下掉、摔不疼,按"站着"算
        if (s.Grounded || _hoverRide || MathF.Abs(s.Vy) <= 0.01f && Standing(s)) return feet - _startFeetRow;
        int x0 = (int)(s.Px / 16f), x1 = (int)((s.Px + Sim.PlayerW - 1f) / 16f);
        // 找到同一条绝对底线(开头脚下 + CliffScan)为止:"不动"和各候选量到一样深,深渊上空大家都按 CliffScan 算,不互相划掉
        for (int y = feet + 1; y <= _startFeetRow + Tuning.CliffScan && y < Main.maxTilesY - 1; y++)
            for (int x = Math.Max(1, x0); x <= x1 && x < Main.maxTilesX - 1; x++)
            {
                Tile t = Main.tile[x, y];
                // 掉进水里不摔(原版入水清掉下落伤害)。11-10 晚钓出猪鲨时人站在海底搭上来的 43 格柱子顶上,
                // 左右走全按"摔 40 多格"划成悬崖,整场只剩原地和往上,离战斗中心最远 1 格。岩浆不算(另有 LavaBelow)
                if (Tuning.WaterBreaksFall && t.LiquidAmount > 64 && t.LiquidType != LiquidID.Lava) return y - 1 - _startFeetRow;
                if (!t.HasTile || t.IsActuated) continue;
                if (BlocksBody(x, y) || !throughPlatforms && Main.tileSolidTop[t.TileType]) return y - 1 - _startFeetRow;
            }
        return Tuning.CliffScan;
    }

    static bool IsPlatform(int x, int y)
    {
        Tile tile = Main.tile[x, y];
        return tile.HasTile && !tile.IsActuated && Main.tileSolidTop[tile.TileType];
    }

    static bool BlocksBody(int x, int y)
    {
        Tile tile = Main.tile[x, y];
        return tile.HasTile && !tile.IsActuated && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];
    }

    // 站在落脚点上：竖直速度≈0，脚下一排格子里有平台（tileSolidTop）；PlatformScoreCountsGround 时实心地面也算
    bool Standing(in Sim.State s)
    {
        if (!s.Grounded && MathF.Abs(s.Vy) > 0.01f) return false;
        int y = (int)((s.Py + Sim.PlayerH + 1f) / 16f);
        int x0 = (int)(s.Px / 16f), x1 = (int)((s.Px + Sim.PlayerW - 1f) / 16f);
        if (y < 0 || y >= Main.maxTilesY) return false;
        bool ground = Tuning.PlatformScoreCountsGround;
        for (int x = Math.Max(0, x0); x <= x1 && x < Main.maxTilesX; x++)
        {
            Tile tile = Main.tile[x, y];
            if (!tile.HasTile || tile.IsActuated) continue;
            if (Main.tileSolidTop[tile.TileType] || ground && Main.tileSolid[tile.TileType]) return true;
        }
        return false;
    }

    // ── 【中途变向救援】(11-12 月总:挨打时多数是"安全 0/16",幻影眼/幻影矢/幻影球从几个方向一起来,
    // 30 帧一直按同一个方向的候选全会挨;但"先往 A 走几帧、再转 B"可能躲得开,规划器以前不试) ──
    // 没有安全候选时:挑首危最晚的 RescueFirst 条(不带钩爪、不骑鞍),在第 4/8/14 帧(要早于它原本挨打那帧)接 11 种第二段
    // (左/不动/右 × 上/不动/下,再加左右悬停),按同一套威胁检查(追人的弹幕按新路径重推)。哪条能整段躲开,就把这条候选提成安全:
    // 这一帧照常只执行第一段,下一帧重新规划(到时候转向本身就是一条安全候选)
    public static bool RescueOn = true;
    const int RescueFirst = 8;
    static readonly int[] RescueSwitch = { 4, 8, 14 };
    readonly int[] _rescueOrder = new int[N];
    public int RescuedFrom = -1, RescueSwitchAt, RescueH, RescueV;
    public bool RescueHover;
    public int RescueTries, RescueHits;

    bool Rescue()
    {
        RescuedFrom = -1;
        int n = 0;
        for (int i = 0; i < N; i++)
        {
            if (Rejected[i] != PlanReject.None || Anchor[i].HasValue || !_rolled[i]) continue;
            if (Candidates[i].VerticalSize == Magnitude.Large || _slimeDescentBoost[i] != 0) continue;
            _rescueOrder[n++] = i;
        }
        if (n == 0) return false;
        // 首危晚的先试(插入排序,N 很小)
        for (int x = 1; x < n; x++)
        {
            int v0 = _rescueOrder[x], y = x - 1;
            while (y >= 0 && FirstDanger[_rescueOrder[y]] < FirstDanger[v0]) { _rescueOrder[y + 1] = _rescueOrder[y]; y--; }
            _rescueOrder[y + 1] = v0;
        }
        n = Math.Min(n, RescueFirst);
        RescueTries++;
        uint now = Main.GameUpdateCount;
        // 【接着上一帧的救援】(11-12 白天女皇长戟墙:上一帧找到"第 4 帧转向",这一帧要第 3 帧转才行,
        // 转向点只有 4/8/14 → 找不到,整条路线作废,下一帧 0 安全被长戟秒)。上一帧救下来的同一条候选,先试转向点 −1、同一种第二段
        if (RescueCarryOn && _lastRescueTick == now - 1 && _lastRescueSw > 1 && _lastRescueFrom >= 0)
        {
            int a = _lastRescueFrom;
            for (int q = 0; q < n; q++)
                if (_rescueOrder[q] == a && _lastRescueSw - 1 < FirstDanger[a] && TryRescue(a, _lastRescueSw - 1, _lastRescueCombo, now)) return true;
        }
        for (int q = 0; q < n; q++)
        {
            int a = _rescueOrder[q];
            foreach (int sw in RescueSwitch)
            {
                if (sw >= FirstDanger[a]) break;
                for (int combo = 0; combo < 11; combo++)
                    if (TryRescue(a, sw, combo, now)) return true;
            }
        }
        return false;
    }

    int _lastRescueFrom = -1, _lastRescueSw, _lastRescueCombo;
    uint _lastRescueTick;
    public int RescueCarried;
    // 通用改动,只在白天女皇测过且没见效,默认关(11-12)
    public static bool RescueCarryOn = false;

    bool TryRescue(int a, int sw, int combo, uint now)
    {
        int pb = N * Stride;
        int ab = a * Stride;
        Sim.Params ph = _ph;
        int h = combo < 9 ? combo % 3 - 1 : combo == 9 ? -1 : 1;
        int v = combo < 9 ? combo / 3 - 1 : 0;
        bool hover = combo >= 9;
        if (hover && !_canHover) return false;
        Array.Copy(_path, ab, _path, pb, sw + 1);
        Sim.State s = _states[ab + sw];
        if (hover && (s.Vy == 0f || s.WingTime <= 0f)) return false;
        for (int t = sw + 1; t <= Horizon; t++)
        {
            bool jump = false, down = v > 0;
            if (hover) { jump = s.Vy != 0f; down = true; }
            else if (v < 0)
            {
                if (s.Vy == 0f && s.JumpFramesLeft == 0) { s.JumpFramesLeft = ph.JumpHeight; s.JumpHStart = 0; }
                jump = true;
            }
            s = Sim.Step(s, new Sim.ControlInput { Left = h < 0, Right = h > 0, Jump = jump, Down = down, Up = !hover && v < 0 }, ph);
            _path[pb + t] = Center(s);
        }
        if (PathFirstHit(pb) <= Horizon) return false;
        // 救援路线把人带出战斗区(原来在区里)不算救下来(11-23,见 FightZone)
        int off = OffZoneState(s) ? 2 : 0;
        if (off > OffZone[a]) return false;
        OffZone[a] = off;
        // 救下来了
        Tier[a] = 0;
        FirstDanger[a] = Horizon + 1;
        DangerFrames[a] = 0;
        _tailChecked[a] = true;
        Utility[a] -= 0.5f;
        if (_lastRescueTick == now - 1 && _lastRescueFrom == a && sw == _lastRescueSw - 1) RescueCarried++;
        RescuedFrom = a; RescueSwitchAt = sw; RescueH = h; RescueV = v; RescueHover = hover;
        _lastRescueFrom = a; _lastRescueSw = sw; _lastRescueCombo = combo; _lastRescueTick = now;
        RescueHits++;
        return true;
    }

    // 草稿路径(pb 起 Stride 个点)第一次碰到威胁在第几帧(> Horizon = 没碰到)。同 Evaluate 的碰撞判法,不算伤人方块/场地框
    float PathFirstHit(int pb)
    {
        float first = Horizon + 1;
        for (int k = 0; k < _tCount; k++)
        {
            Vector2[] src = _tPos;
            int tb = k * TStride;
            if (_tKind[k] != ThreatKind.Linear) { DynamicFill(k, pb, _scratch, 0, Stride); src = _scratch; tb = 0; }
            Vector2 half = _tHalf[k] + PlayerHalf;
            Vector2 prev = src[tb] - _path[pb];
            int last = Math.Min(Horizon, _tLife[k]);
            int birth = _tBirth[k];
            for (int t = 1; t <= last && t < first; t++)
            {
                Vector2 r = src[tb + t] - _path[pb + t];
                if (t < birth) { prev = r; continue; }
                float margin = ThreatMargin(k, t);
                if (SweptAabb(prev, r, half + new Vector2(margin, margin), out float entry)) { first = MathF.Min(first, t - 1 + entry); break; }
                prev = r;
            }
            if (first <= 1f) break;
        }
        return first;
    }

    void CopyRollout(int from, int to)
    {
        Array.Copy(_path, from * Stride, _path, to * Stride, Stride);
        Array.Copy(_states, from * Stride, _states, to * Stride, Stride);
        _end[to] = _end[from];
        PlatformScore[to] = PlatformScore[from];
        _noWings[to] = _noWings[from];
        _blocked[to] = _blocked[from];
        _active[to] = _active[from];
        _resource[to] = _resource[from];
        LatchTick[to] = LatchTick[from];
        _rolled[to] = true;
    }

    // ── 打分 ──────────────────────────────────────────────────────────────
    static readonly Vector2 PlayerHalf = new(Sim.PlayerW * 0.5f, Sim.PlayerH * 0.5f);

    void Evaluate(int i)
    {
        PlannerTuning T = Tuning;
        int b = i * Stride;
        float first = Horizon + 1;
        // 钩爪候选:挂上(失谐钩爪就是传送)两帧以后的首危。被压住时用它判"传过去以后安不安全"(见 PinnedHook)
        float firstAfter = Horizon + 1;
        float afterCut = Anchor[i].HasValue ? LatchTick[i] + 2 : -1f;
        int worst = 0;
        float minGap = float.MaxValue, endGap = float.MaxValue, focusGap = float.MaxValue;
        bool melee = MeleeMode;
        int meleeTicks = Math.Clamp(T.MeleeFocusTicks, 1, Horizon);
        // 粗筛：候选 30 tick 路径的包围盒 vs 威胁轨迹包围盒，隔得比"最大余量、末端净空归一化尺度 + 32"还远就整条跳过。
        // 跳过的威胁真实间距只会更大，不改首危/危帧，也不改 C（64px 封顶）和 E 的末端净空（128px 封顶）
        Vector2 pMin = _path[b], pMax = pMin;
        for (int t = 1; t <= Horizon; t++) { pMin = Vector2.Min(pMin, _path[b + t]); pMax = Vector2.Max(pMax, _path[b + t]); }
        // 骑乘增高往脚底上方长，碰撞框中心上移相同的一半。
        Vector2 mountOffset = new(0f, _slimeDescentBoost[i] * 0.5f);
        Vector2 playerHalf = PlayerHalf + mountOffset;
        pMin -= mountOffset;
        pMax -= mountOffset;
        HazardOf(i, b, mountOffset, playerHalf, pMin, pMax);
        float inflate = MathF.Max(T.EndGapScale, MathF.Max(T.ClearanceScale,
            MathF.Max(T.MarginMax, T.BaseMargin + T.ErrorGrowthPerTick * Horizon))) + 32f;
        for (int k = 0; k < _tCount; k++)
        {
            if (_tBoxed[k])
            {
                Vector2 h = _tHalf[k] + playerHalf;
                float sepX = MathF.Max(_tMin[k].X - pMax.X, pMin.X - _tMax[k].X) - h.X;
                float sepY = MathF.Max(_tMin[k].Y - pMax.Y, pMin.Y - _tMax[k].Y) - h.Y;
                if (MathF.Max(sepX, sepY) > inflate) continue;
            }
            Vector2[] src = _tPos;
            int tb = k * TStride;
            if (_tKind[k] != ThreatKind.Linear) { DynamicFill(k, b, _scratch, 0, Stride); src = _scratch; tb = 0; }
            Vector2 half = _tHalf[k] + playerHalf;
            Vector2 prev = src[tb] - _path[b] + mountOffset;
            int count = 0;
            bool meleeFocus = melee && IsFocusThreat(k);
            int last = Math.Min(meleeFocus ? meleeTicks : Horizon, _tLife[k]);
            int birth = _tBirth[k];
            for (int t = 1; t <= last; t++)
            {
                Vector2 r = src[tb + t] - _path[b + t] + mountOffset;
                // 还没射出来(预测的激光):这之前不算
                if (t < birth) { prev = r; continue; }
                // 【骷髅王的头,无敌帧里穿过去】(11-17):挨了一下以后还有 40 帧无敌,头贴着人时所有走法都是 T2,
                // 规划器挑"原地/往墙里",人被压在墙根每 40 帧再挨一下。无敌帧内的接触不算危险,穿过它往空的一边跑就是安全的
                bool skelImmune = _tKind[k] == ThreatKind.Skel && t < _immuneLeft;
                float margin = ThreatMargin(k, t);
                if (!skelImmune && SweptAabb(prev, r, half + new Vector2(margin, margin), out float entry))
                {
                    count++;
                    float hit = t - 1 + entry;
                    if (hit < first) _firstThreat[i] = k;
                    first = MathF.Min(first, hit);
                    if (hit > afterCut) firstAfter = MathF.Min(firstAfter, hit);
                    if (k == _releasedLeft || k == _releasedRight) _releaseDanger[i] = MathF.Min(_releaseDanger[i], hit);
                }
                // 区间净空下界：首尾两个矩形距离取小，再扣掉这一 tick 的相对位移一半
                float gap = MathF.Min(BoxGap(prev, half), BoxGap(r, half)) - 0.5f * (r - prev).Length();
                if (meleeFocus) { if (gap < focusGap) focusGap = gap; }
                else if (gap < minGap) minGap = gap;
                if (t == Horizon) endGap = MathF.Min(endGap, BoxGap(r, half));
                prev = r;
            }
            if (count > worst) worst = count;
        }
        FirstDanger[i] = first;
        HitDamage[i] = first <= Horizon ? HitDamageOf(_firstThreat[i]) : 0f;
        AfterLatchDanger[i] = firstAfter;
        DangerFrames[i] = worst;
        EndGap[i] = endGap;
        MinGap[i] = MathF.Min(minGap, focusGap);
        Tier[i] = first > Horizon ? 0 : first >= T.SafeEarlyFrames ? 1 : 2;
        // 【封闭的房间不许出去】(RoomLock,神庙祭坛房):人在房间矩形里、这个候选 30 tick 末出了矩形,安全档直接降到最差。
        // 出矩形平时只是扣分,安全档优先,被拳头追着时照样从房顶的洞飞出去,卡在外面回不来(11-10 石巨人 4 场里 3 场)
        if (RoomLock && ArenaBox && RectOutside(_path[b]) <= 0f && RectOutside(_path[b + Horizon]) > 0f) Tier[i] = 3;
        // 【光之女皇不许横着跑出场地】(11-11 第三场:躲太阳舞一路往左跑出场地 49 格,翅膀耗光、下面没平台,连挨 3 下)。
        // 人在场地左右边之内、这个候选 30 tick 末离边不到 2 格或出去了 → 最差档。只管横向,往上飞不管
        if (_empressLock && ArenaBox && ArenaRight > ArenaLeft)
        {
            float x0 = _path[b].X, x1 = _path[b + Horizon].X;
            if (x0 >= ArenaLeft && x0 <= ArenaRight && (x1 < ArenaLeft + 32f || x1 > ArenaRight - 32f)) Tier[i] = 3;
        }
        // 【猪鲨暴怒范围】:人在地表海洋区里、这个候选 30 tick 里有一帧会出去(留 FishronZoneMarginPx 余量),安全档降到最差
        // 11-20 改:硬线只认"真会出界"(留 FishronHardMarginPx 几格预测误差;人已经在这几格里就按 0 余量),
        // 50 格余量带改到下面 utility 里扣分。以前余量带也按最差档:人一进带(离边 50 格内),连站着不动在内所有候选都是最差档,
        // 安全档全失效、挨打变多 —— 11-10 晚这个开关被当成"猪鲨变差"的改动之一回退了
        if (_fishronZone && FishronZoneOut(_path[b], 0f) <= 0f)
        {
            float hm = FishronZoneOut(_path[b], FishronHardMarginPx) <= 0f ? FishronHardMarginPx : 0f;
            for (int t = 1; t <= Horizon; t++)
                if (FishronZoneOut(_path[b + t], hm) > 0f) { Tier[i] = 3; break; }
        }

        // 近战时焦点的净空按小尺度归一：贴到挥砍距离不该被 C 罚回 4 格外
        float C = Math.Clamp(minGap / T.ClearanceScale, 0f, 1f);
        if (focusGap < float.MaxValue) C = MathF.Min(C, Math.Clamp(focusGap / T.MeleeClearanceScale, 0f, 1f));
        Vector2 pe = _path[b + Horizon];
        if (RoomEscapeWaypoint is Vector2 waypoint)
            _roomEscapeGain[i] = Vector2.Distance(_path[b], waypoint) - Vector2.Distance(pe, waypoint);
        // 贴身：30 tick 末（焦点按匀速外推）两个矩形的间距比挥砍距离多出多少
        float approach = 0f;
        if (melee)
        {
            Vector2 fe = _tPos[_focusFirst * TStride + Horizon];
            float over = BoxGap(fe - pe, _tHalf[_focusFirst] + PlayerHalf) - MeleeReachPx;
            approach = -T.WApproach * Math.Clamp(over / T.ApproachScalePx, 0f, 1f);
        }
        ApproachScore[i] = approach;
        // P：冲刺来了，比"不按键"（候选 0 = Stay，最先算）多离开冲刺线多少
        float P = 0f;
        if (_charging)
        {
            float perpE = MathF.Abs(Cross(_laneDir, pe - _laneOrigin));
            if (i == 0) _stayPerpEnd = perpE;
            P = Math.Clamp((perpE - _stayPerpEnd) / T.PerpGainScale, -1f, 1f);
        }
        // E：末端离威胁多远 + 余地。余地先用"左右 3 格有没有路"顶着，领先候选做完接续检查后换成活下来的比例
        Vector2 endTopLeft = pe - PlayerHalf;
        float free = (Terraria.Collision.SolidCollision(endTopLeft + new Vector2(-48f, 0f), Sim.PlayerW, Sim.PlayerH) ? 0f : 0.5f)
            + (Terraria.Collision.SolidCollision(endTopLeft + new Vector2(48f, 0f), Sim.PlayerW, Sim.PlayerH) ? 0f : 0.5f);
        float endPart = 0.5f * Math.Clamp(endGap / T.EndGapScale, 0f, 1f);
        float I = Tier[i] == 0 ? PrefMatch(i) * Pref.Weight : 0f;
        float B = _active[i] > 0 ? (float)_blocked[i] / _active[i] : 0f;
        // S：换方案。反方向 1，其它换法 0.5
        float S = 0f;
        if (_current >= 0 && i != _current)
        {
            var (cx, cy) = GameMovement.Components(Candidates[_current].Direction);
            var (x, y) = GameMovement.Components(Candidates[i].Direction);
            S = cx != 0 && x == -cx || cy != 0 && y == -cy ? 1f : 0.5f;
        }
        float R = _resource[i];
        // 回平台：末端离最近平台越近越好；人此刻不在平台上时，往平台靠的候选再加分（离开平台的扣分）
        float ret = 0f;
        if (PlatformTarget is Vector2 target)
        {
            float prox = 1f - Math.Clamp(MathF.Abs(pe.X - target.X) / (T.ReturnScanTiles * 16f), 0f, 1f);
            float toward = OnPlatformNow ? 0f : Math.Clamp((Vector2.Distance(_path[b], target) -
                Vector2.Distance(pe, target)) / T.ReturnGainScalePx, -1f, 1f);
            ret = T.WReturn * prox + T.WReturnToward * toward;
        }
        ReturnScore[i] = ret;
        // 战斗区域：末端离中心越远罚得越重；人已经出界时，往回拉的候选额外加分
        float arena = 0f;
        bool dropFree = false;
        if (ArenaBox)
        {
            // 框模式【框里加分,框外不扣】(主播 11-07:"改为在规定范围内加分而不是圈外扣分"):
            // 末端在框里 +WBoxSoft,出框后 BoxSoftPx 内线性降到 0,再往外 0。不罚、不往回拽 ——
            // 毁灭者那场框外越远罚越重,人被逼出框时还被往回拉进激光和身子里。回框交给"安全时才接管"的规则和打完走回中层
            float e1 = BoxOutside(pe);
            arena = T.WBoxSoft * Math.Clamp(1f - e1 / MathF.Max(1f, T.BoxSoftPx), 0f, 1f);
            // 【分层】(主播 11-07:"保持人物在平台 2-3 之间打架,有最大的钩爪空间"。层从下往上数,第 1 层 = 最底层):
            //   待着:30 tick 末在第 2、3 层(站在上面,或在它上方那段空里)+WStay;最底层待着不加(落下去了也想跳回第 2 层)
            //   按下往下穿:最底层 −WDropBottom(掉出平台堆);第 2、3 层不扣不加;第 4 层起往上每高一层多 +WDropUnit
            //   (6 层的战斗平台:第 4 层 +1、第 5 层 +2、最上层 +3)。
            //   按下穿的候选"站平台"那项按满分算 —— 以前这 30 tick 都在半空,站平台分先掉 1.6,往下穿永远亏,人一直在顶层(第三~五场)
            arena += LayerScore(i, b, pe, out dropFree);
            // 【出了场地矩形扣分】(11-09 主播:"人物跑到了平台外面导致死亡"——大战斗平台2 打世纪之花,被追着往上飞出场地顶 50 多行,
            // 框外不扣、出去 40 格框还撤了,没东西往回拉,死在顶上的洞里)。框外照旧不扣(11-07 毁灭者那场往回拽进激光),
            // 只有出了整座场地(外面是没挖开的地形和窄洞)才扣,形状同 BoxPenalty。选候选先比安全档再比分,不会为这项走进算到的危险
            arena -= BoxPenalty(RectOutside(pe));
            if (RoomLock && ArenaRight > ArenaLeft)
            {
                float wall = MathF.Min(pe.X - ArenaLeft, ArenaRight - pe.X) / 16f;
                if (wall < RoomCornerCells) arena -= T.WBoxSoft * (1f - MathF.Max(0f, wall) / RoomCornerCells);
            }
            // 【往框中线走】(主播 11-07 第四场:"人物也没有尝试到中间框的位置"):只管横向。
            // 框外不扣分,回框规则又要身边没怪才接管,手臂一直贴着就从不接管。加一项"这 30 tick 横向离框近了多少"
            // (同"回平台"那项的做法,看走了多少不看到了没有),近了 GoalGainScalePx 满分 +WGoal,远了同样扣。
            // 选候选先比安全档(Tier)再比分,这项只在同样安全的候选之间起作用,不会把人拉进算到的危险里
            // 离得越远这项越重(11-08 史莱姆皇后二阶段:它在头上追着飞,人一路往一边躲,漂出框 85 格掉进平台底下的水里):
            // 起点离框中线左右边每远 20 格多 1 倍,封顶 3 倍
            if (ArenaLayers > 0)
            {
                float g0 = GoalDist(_path[b]);
                float far = 1f + MathF.Min(2f, g0 / (20f * 16f));
                arena += far * T.WGoal * Math.Clamp((g0 - GoalDist(pe)) / MathF.Max(16f, T.GoalGainScalePx), -1f, 1f);
            }
        }
        else if (ArenaRadiusPx > 0f)
        {
            float d1 = MathF.Abs(pe.X - ArenaCenter.X);
            arena = -ArenaPenalty(d1);
            if (ArenaDistPx > ArenaRadiusPx)
                arena += T.WArenaReturn * Math.Clamp((ArenaDistPx - d1) / T.ReturnGainScalePx, -1f, 1f);
        }
        // 【离喷火的魔焰眼远点】(主播 11-07:"喷火以及喷火之前快点拉开"):这 30 tick 离它远了 FlameGainPx 满分 +WFlameAway,近了同样扣;
        // 30 tick 末还在 FlameSafePx 以内再扣(越近扣越多)。魔眼烈火最远约 22 格,火压上来以后全是 T2,要在之前就选往外走的
        if (FlameSource is Vector2 fs)
        {
            float d0 = Vector2.Distance(_path[b], fs), d1 = Vector2.Distance(pe, fs);
            arena += T.WFlameAway * Math.Clamp((d1 - d0) / MathF.Max(16f, T.FlameGainPx), -1f, 1f);
            if (d1 < T.FlameSafePx) arena -= T.WFlameNear * (1f - d1 / T.FlameSafePx);
        }
        // 已经出了猪鲨的海洋区:往回走得越多分越高(走 ReturnGainScalePx 拿满 WArenaReturn,走远同样扣)
        if (_fishronZone)
        {
            float o0 = FishronZoneOut(_path[b], 0f);
            if (o0 > 0f) arena += T.WArenaReturn * 2f * Math.Clamp((o0 - FishronZoneOut(pe, 0f)) / T.ReturnGainScalePx, -1f, 1f);
            // 余量带(离暴怒边 50 格内):30 帧末越深扣越多;起点就在带里的,往外走(离边远了)加分、往里走同样扣
            else
            {
                float m0 = FishronZoneOut(_path[b], FishronZoneMarginPx), m1 = FishronZoneOut(pe, FishronZoneMarginPx);
                arena -= T.WArenaHard * 3f * Math.Clamp(m1 / FishronZoneMarginPx, 0f, 1f);
                if (m0 > 0f) arena += T.WArenaReturn * Math.Clamp((m0 - m1) / T.ReturnGainScalePx, -1f, 1f);
            }
        }
        float reachSc = 0f;
        if (ReachTarget is Vector2 rt)
        {
            float d0 = Vector2.Distance(_path[b], rt), d1 = Vector2.Distance(pe, rt);
            float gain = Math.Clamp((d0 - d1) / ReachGainPx, -1f, 1f);
            if (gain > 0f && ArenaBox && RectOutside(pe) > RectOutside(_path[b]) + 8f) gain = 0f;
            float farMul = 1f + MathF.Min(2f, MathF.Max(0f, ReachOverPx) / ReachFarStepPx);
            reachSc = WReach * farMul * gain;
        }
        ReachScore[i] = reachSc;
        arena += reachSc;
        float tacSc = 0f;
        if (TacticTarget is Vector2 tt)
        {
            float d0 = Vector2.Distance(_path[b], tt), d1 = Vector2.Distance(pe, tt);
            tacSc = WTactic * Math.Clamp((d0 - d1) / TacticGainPx, -1f, 1f);
            int feetEnd = (int)((_end[i].Py + Sim.PlayerH + 1f) / 16f), cxEnd = (int)(pe.X / 16f);
            if (Math.Abs(feetEnd - TacticRow) <= 1 && cxEnd >= TacticLeft && cxEnd <= TacticRight) tacSc += WTactic * 0.5f;
        }
        // 跟宏动作:它走的是去目标层的路,30 帧末未必离目标点更近(先要往上),同档里额外加分(第 4 步)
        if (i == MacroIndex) tacSc += WMacro;
        TacticScore[i] = tacSc;
        arena += tacSc;
        ArenaScore[i] = arena;
        // 翅膀留底(11-07 毁灭者第四场:15 下死亡激光里多数挨打时飞行时间是 0、人飘在平台上方 40~70 格,
        // 往哪挪都躲不开):30 tick 末还在半空、剩的飞行时间不到 WingReserveFrac 的候选扣分,剩得越少扣越多 ——
        // 翅膀用完之前先落到平台上(落地回满)。没翅膀的不管
        float wingRes = 0f;
        if (_wingMax > 0f && !Standing(_end[i]))
        {
            float frac = Math.Clamp(_end[i].WingTime / _wingMax, 0f, 1f);
            if (frac < T.WingReserveFrac) wingRes = -T.WWingReserve * (T.WingReserveFrac - frac) / MathF.Max(0.01f, T.WingReserveFrac);
        }
        // 场地里(框模式)站平台更值钱:战斗平台每 10 行一层,站在上面能全速跑、二段跳,比挂在半空好躲
        float wPlat = ArenaBox ? T.WPlat * T.BoxPlatMul : T.WPlat;
        // 在平台堆里按下换层(不是最底层):站平台按满分,不让"这 30 tick 在半空"把往下穿压下去
        float plat = dropFree ? 1f : PlatformScore[i];
        // 竖向快:前 VertTicks 帧上下走得越远分越高,奖励骑鞍快速下落/起跳(见 PlannerTuning.WVert)
        int vt = Math.Clamp(T.VertTicks, 1, Horizon);
        float dyFast = _path[b + vt].Y - _path[b].Y;
        float vert = T.WVert * (dyFast < 0f
            ? Math.Clamp((-dyFast - T.UpFloorPx) / MathF.Max(1f, T.UpFullPx - T.UpFloorPx), 0f, 1f)
            : Math.Clamp((dyFast - T.DownFloorPx) / MathF.Max(1f, T.DownFullPx - T.DownFloorPx), 0f, 1f));
        VertScore[i] = vert;
        // 没开场地框时掉出脚下这片地、下面是深洞的扣分(11-18 "钻狗洞",见 EdgeDropPenalty)
        float edge = EdgeDropPenalty(i);
        // 战斗区边缘软扣分(11-23 直播档天桥复测:风筝着退到桥头,被冲撞击退下去):末端离左右边不到 ZoneSoftPx 越近扣越多
        if (FightZone && _zoneOn && !ArenaBox)
        {
            float dEdge = MathF.Min(pe.X - _zoneL * 16f, (_zoneR + 1) * 16f - pe.X);
            if (dEdge < ZoneSoftPx) edge -= ZoneSoftW * (1f - MathF.Max(0f, dEdge) / ZoneSoftPx);
        }
        EdgeScore[i] = edge;
        _uNoEscape[i] = T.WC * C + T.WP * P + T.WE * endPart + T.WI * I + wPlat * plat + ret + arena
            + approach + wingRes + vert + edge - T.WB * B - T.WS * S - T.WR * R
            - WHazard * HazardTouch[i] - (HazardEnd[i] ? WHazardEnd : 0f);
        Utility[i] = _uNoEscape[i] + T.WE * 0.5f * free;
    }

    // 玩家一 tick 最多挪多远（翅膀水平 6.25–7、下落封顶 10），接续检查粗筛用，取宽一点
    const float TailReachPerTick = 12f;
    readonly int[] _tailLive = new int[MaxThreats];

    // 接续检查：30 tick 末的状态再推 TailTicks，9 种后续输入（左/不动/右 × 跳/不动/下），对所有威胁做扫掠。
    // 一种都活不下来 = 死路，降成 tier 1（首危记在 Horizon）；否则 E 的余地半边换成活下来的比例
    void TailCheck(int i)
    {
        _tailChecked[i] = true;
        _tailDone++;
        int tail = Math.Clamp(TailTicksOverride > 0 ? TailTicksOverride : _empressOnly && EmpressTailTicks > 0 ? EmpressTailTicks : Tuning.TailTicks, 1, MaxTailTicks);
        int b = i * Stride;
        // 粗筛：玩家接下来 tail tick 最多走 TailReachPerTick·tail；威胁在 [Horizon, Horizon+tail] 的轨迹盒子离这个范围
        // 比 (半尺寸 + 余量) 还远，这条威胁对 9 种后续都不可能撞，整条跳过
        Vector2 endC = Center(_end[i]);
        float reach = TailReachPerTick * tail + _margin[Math.Min(TStride - 1, Horizon + tail)];
        int live = 0;
        bool melee = MeleeMode;
        for (int k = 0; k < _tCount; k++)
        {
            // 近战焦点：30 tick 之后的接触归挥砍击退管，接续检查不看它
            if (melee && IsFocusThreat(k)) continue;
            // 30 tick 内就消失的弹幕(寿命到了),接续检查不看它
            if (_tLife[k] <= Horizon) continue;
            Vector2[] src = _tPos;
            if (_tKind[k] != ThreatKind.Linear)
            {
                DynamicFill(k, b, _tDyn, k * TStride, Horizon + tail + 1);
                src = _tDyn;
            }
            int tb = k * TStride;
            Vector2 lo = src[tb + Horizon], hi = lo;
            for (int t = Horizon + 1; t <= Horizon + tail; t++) { lo = Vector2.Min(lo, src[tb + t]); hi = Vector2.Max(hi, src[tb + t]); }
            Vector2 h = _tHalf[k] + PlayerHalf;
            float sepX = MathF.Max(lo.X - endC.X, endC.X - hi.X) - h.X;
            float sepY = MathF.Max(lo.Y - endC.Y, endC.Y - hi.Y) - h.Y;
            if (MathF.Max(sepX, sepY) <= reach) _tailLive[live++] = k;
        }
        Sim.Params ph = _noWings[i] ? _phNoWing : _ph;
        int safe = 0;
        // 跟宏动作:接续就是它自己脚本的下一段(还挂在钩上被拉,接 9 种普通按键必然判成死路,11-23 第 4 步冒烟 6 次全被这样降档)
        if (i == MacroIndex && Macro != null) safe = MacroTailOk(tail, live) ? 9 : 0;
        else
        for (int h = -1; h <= 1; h++)
        for (int v = -1; v <= 1; v++)
        {
            Sim.State s = _end[i];
            Vector2 prev = Center(s);
            bool ok = true;
            for (int j = 1; j <= tail && ok; j++)
            {
                bool jump = false;
                if (v < 0)
                {
                    if (s.Vy == 0f && s.JumpFramesLeft == 0) { s.JumpFramesLeft = ph.JumpHeight; s.JumpHStart = 0; }
                    jump = true;
                }
                s = Sim.Step(s, new Sim.ControlInput { Left = h < 0, Right = h > 0, Jump = jump, Down = v > 0, Up = v < 0 }, ph);
                Vector2 cur = Center(s);
                int t = Horizon + j;
                float margin = _margin[t];
                for (int q = 0; q < live; q++)
                {
                    int k = _tailLive[q];
                    if (t > _tLife[k] || t < _tBirth[k]) continue;
                    Vector2[] src = _tKind[k] == ThreatKind.Linear ? _tPos : _tDyn;
                    int tb = k * TStride;
                    float mk = (_tExact[k] ? MathF.Min(margin, ExactMargin(t)) : margin) + ExtraMargin(k, t);
                    Vector2 half = _tHalf[k] + PlayerHalf + new Vector2(mk, mk);
                    if (SweptAabb(src[tb + t - 1] - prev, src[tb + t] - cur, half, out _)) { ok = false; break; }
                }
                prev = cur;
            }
            if (ok) safe++;
        }
        TailSafe[i] = safe / 9f;
        Utility[i] = _uNoEscape[i] + Tuning.WE * 0.5f * TailSafe[i];
        if (safe == 0)
        {
            Tier[i] = 1;
            FirstDanger[i] = Horizon;
            TailDemoted++;
        }
    }

    static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    // r0/r1 = 威胁中心 - 玩家中心（第 t-1 / t tick），half = 双方半尺寸之和 + 余量。
    // 相对运动线段扫过扩张后的矩形 = 这一 tick 内两个身体有接触，不会因为一 tick 走太远而"穿过去"
    static bool ClipAxis(float start, float delta, float half, ref float lo, ref float hi)
    {
        if (MathF.Abs(delta) < 1e-6f) return MathF.Abs(start) <= half;
        float a = (-half - start) / delta, b = (half - start) / delta;
        if (a > b) (a, b) = (b, a);
        lo = MathF.Max(lo, a);
        hi = MathF.Min(hi, b);
        return lo <= hi;
    }

    internal static bool SweptAabb(Vector2 r0, Vector2 r1, Vector2 half, out float entry)
    {
        float lo = 0f, hi = 1f;
        Vector2 d = r1 - r0;
        bool hit = ClipAxis(r0.X, d.X, half.X, ref lo, ref hi) && ClipAxis(r0.Y, d.Y, half.Y, ref lo, ref hi);
        entry = lo;
        return hit;
    }

    // 带符号的矩形距离：正 = 分开多远，负 = 重叠多深
    internal static float BoxGap(Vector2 rel, Vector2 half)
    {
        float qx = MathF.Abs(rel.X) - half.X, qy = MathF.Abs(rel.Y) - half.Y;
        float ox = MathF.Max(qx, 0f), oy = MathF.Max(qy, 0f);
        return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(qx, qy), 0f);
    }

    // ── 威胁 ──────────────────────────────────────────────────────────────
    enum ThreatKind : byte { Linear, Homing, Phase, Chase, Arm, Twin, Laser, Queen, Golem, Bolt, Empress, MLEye, MLBolt, MLSphere, Skel, Eye, King, Bee }

    // ── 【骷髅王的头】(11-17 主播:"优化算法,打赢骷髅王")。联机直播 5 场全输,死法一样:头转圈时追上人,
    // 无敌帧一过(40 帧)就再撞一下,60~86 血一下,5~6 下死;规划日志里头一直是 Linear.0、人在 LeftSmall/RightSmall 之间来回晃。
    // 原版 NPC.VanillaAI_Inner aiStyle 11(IL 核对):
    //   ai[1]=0 悬停:ai[2] 每帧 +1,到 800 转圈(TargetClosest 重新挑最近的玩家)。纵向:头顶(position.Y)比 玩家顶−250 低就往上
    //     (先 ×0.98 再 −accY),高就往下;横向:中心在玩家右边就往左(×0.98 再 −accX)。专家 accY 0.03/封顶 4、accX 0.07/封顶 9.5
    //     (普通 0.02/2、0.05/8;for the worthy 再 +0.01/+1、+0.05/+2)
    //   ai[1]=1 转圈:ai[2] 每帧 +1,到 400 回悬停。速度每帧直接设成"朝目标玩家中心 × s"(瞬间转向):
    //     普通 s=1.5;专家 s=3.5,离人 >150px ×1.05,>200、250 … 600px 每过一档 ×1.1(最远约 8.7),手剩 0 只 ×1.1、剩 1 只 ×1.05;
    //     for the worthy 再 ×1.3。伤害 ×1.3
    //   ai[1]=2 白天狂暴(速度 8,伤害 9999)、3 走人:不在这里推
    // 头盯的是队友时按队友现在的位置推(我的候选怎么走都不改变它往哪飞)
    public static bool SkelModel = true;
    int _immuneLeft;
    readonly Vector2[] _tAim = new Vector2[MaxThreats];
    readonly bool[] _tAimFixed = new bool[MaxThreats];

    internal static float SkelSpinSpeed(float dist, int hands)
    {
        float s = 1.5f;
        if (Main.expertMode)
        {
            s = 3.5f;
            if (dist > 150f) s *= 1.05f;
            for (float th = 200f; th <= 600f; th += 50f) if (dist > th) s *= 1.1f;
            if (hands == 0) s *= 1.1f;
            else if (hands == 1) s *= 1.05f;
        }
        if (Main.getGoodWorld) s *= 1.3f;
        return s;
    }

    internal static int SkelHands(NPC head)
    {
        int n = 0;
        for (int i = 0; i < Main.maxNPCs; i++)
        {
            var h = Main.npc[i];
            if (h != null && h.active && h.type == NPCID.SkeletronHand && (int)h.ai[1] == head.whoAmI) n++;
        }
        return n;
    }

    void AddSkel(NPC npc, Player p, Vector2 vel, Vector2 half)
    {
        if (_tCount >= MaxThreats) return;
        int k = _tCount;
        _tBoxed[k] = false;
        _tKind[k] = ThreatKind.Skel;
        _tC0[k] = npc.Center;
        _tV0[k] = vel;
        _tAuxI[k] = (int)npc.ai[1];
        _tAuxF[k] = npc.ai[2];
        _tAuxJ[k] = SkelHands(npc);
        // 盯谁:转圈开始那一帧原版 TargetClosest;Horizon 内要开转就按"那时谁离头近"(按现在近似)
        Player tgt = npc.target >= 0 && npc.target < Main.maxPlayers ? Main.player[npc.target] : null;
        bool startsSoon = npc.ai[1] == 0f && 800f - npc.ai[2] <= Horizon;
        if (startsSoon || tgt == null || !tgt.active || tgt.dead)
        {
            tgt = p;
            float best = Vector2.DistanceSquared(p.Center, npc.Center);
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                var o = Main.player[i];
                if (o == null || !o.active || o.dead || i == p.whoAmI) continue;
                float d = Vector2.DistanceSquared(o.Center, npc.Center);
                if (d < best) { best = d; tgt = o; }
            }
        }
        _tAimFixed[k] = tgt.whoAmI != p.whoAmI;
        _tAim[k] = tgt.Center;
        _tHalf[_tCount++] = half;
    }

    void FillSkel(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        Vector2 c = _tC0[k], v = _tV0[k], half = _tHalf[k];
        int phase = _tAuxI[k], hands = _tAuxJ[k];
        float timer = _tAuxF[k];
        bool fixedAim = _tAimFixed[k];
        bool expert = Main.expertMode, ftw = Main.getGoodWorld;
        float accY = expert ? 0.03f : 0.02f, maxY = expert ? 4f : 2f, accX = expert ? 0.07f : 0.05f, maxX = expert ? 9.5f : 8f;
        if (ftw) { accY += 0.01f; maxY += 1f; accX += 0.05f; maxX += 2f; }
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            Vector2 pl = fixedAim ? _tAim[k] : _path[pathBase + Math.Min(t - 1, Horizon)];
            if (phase == 1)
            {
                timer += 1f;
                if (timer >= 400f) { timer = 0f; phase = 0; }
                Vector2 d = pl - c;
                float dist = d.Length();
                v = dist > 0.01f ? d * (SkelSpinSpeed(dist, hands) / dist) : Vector2.Zero;
            }
            else
            {
                timer += 1f;
                bool start = timer >= 800f;
                if (start) timer = 0f;
                float headTop = c.Y - half.Y, want = pl.Y - PlayerHalf.Y - 250f;
                if (headTop > want) { if (v.Y > 0f) v.Y *= 0.98f; v.Y -= accY; if (v.Y > maxY) v.Y = maxY; }
                else if (headTop < want) { if (v.Y < 0f) v.Y *= 0.98f; v.Y += accY; if (v.Y < -maxY) v.Y = -maxY; }
                if (c.X > pl.X) { if (v.X > 0f) v.X *= 0.98f; v.X -= accX; if (v.X > maxX) v.X = maxX; }
                if (c.X < pl.X) { if (v.X < 0f) v.X *= 0.98f; v.X += accX; if (v.X < -maxX) v.X = -maxX; }
                if (start) phase = 1;
            }
            c += v;
            dst[off + t] = c;
        }
    }

    readonly Vector2[] _tPos = new Vector2[MaxThreats * TStride];
    // 威胁来自哪个 NPC（弹幕 = -1），受击归因用
    readonly int[] _tNpc = new int[MaxThreats];
    readonly (int Slot, int Type)[] _tProjectile = new (int, int)[MaxThreats];
    readonly bool[] _tFly = new bool[MaxThreats];
    readonly Vector2[] _tDyn = new Vector2[MaxThreats * TStride];
    readonly Vector2[] _tHalf = new Vector2[MaxThreats];
    readonly ThreatKind[] _tKind = new ThreatKind[MaxThreats];
    readonly Vector2[] _tC0 = new Vector2[MaxThreats];
    readonly Vector2[] _tV0 = new Vector2[MaxThreats];
    readonly BossPrediction[] _tStart = new BossPrediction[MaxThreats];
    readonly Vector2[] _scratch = new Vector2[TStride];
    int _tCount, _focusFirst = -1, _focusBranches;
    bool _charging;
    Vector2 _laneDir, _laneOrigin;

    void GatherThreats(Player p, NPC focus, Func<NPC, bool> bossLike)
    {
        PlannerTuning T = Tuning;
        _tCount = 0;
        _releasedLeft = _releasedRight = -1;
        Array.Fill(_tLife, int.MaxValue);
        Array.Clear(_tBirth);
        Array.Clear(_tExact);
        Array.Clear(_tExtra);
        Array.Clear(_tExtraGrow);
        if (TrackProjectiles) Array.Fill(_tProjectile, (-1, 0));
        _focusFirst = -1;
        _focusBranches = 0;
        _charging = false;
        PhaseModel = false;
        QueenModel = false;
        ThreatBosses = ThreatMinions = ThreatProjectiles = 0;
        bool focusWorm = focus != null && focus.active && IsWormSegment(focus);
        if (focus != null && focus.active)
            Tracker.Update(focus.whoAmI, ObservedVelocity(focus), focus.life, focus.lifeMax, Main.GameUpdateCount);
        Vector2 pc = p.Center;
        float bestEta = float.MaxValue;
        for (int n = 0; n < Main.maxNPCs; n++)
        {
            NPC npc = Main.npc[n];
            if (!npc.active || npc.friendly || npc.damage <= 0) continue;
            if (Vector2.DistanceSquared(npc.Center, pc) > T.NpcRangePx * T.NpcRangePx) continue;
            bool isFocus = focus != null && npc.whoAmI == focus.whoAmI;
            bool boss = isFocus || bossLike(npc);
            bool worm = IsWormSegment(npc);
            Vector2 vel = ObservedVelocity(npc);
            // 虫子身体：顺着前面的段走（链式）；虫头：匀速 + 有界转向。不跑冲刺相位、不跑反向
            int ahead = worm ? AheadSegment(npc) : -1;
            // 机械骷髅王的手臂 / 双子(核过的阶段):按原版 AI 现推(AddArm/AddTwin),不走 boss 的通用假设和冲刺相位
            NPC armHead = PrimeArmHead(npc);
            bool arm = armHead != null || TwinModeled(npc);
            // 史莱姆皇后:按原版 AI 现推(AddQueen),一阶段等下一招快到点时多一条"接着蹦"
            bool queen = QueenModeled(npc);
            QueenStart qs = queen ? QueenFrom(npc) : default;
            bool queenHop = queen && QueenHopBranch(qs);
            bool golem = RoomLock && npc.type == NPCID.Golem && !npc.wet;
            // 光之女皇:按原版 AI_120 的悬停点/冲刺现推(AddEmpress),不走通用"随时掉头冲过来"(11-11 基线安全 0/N 占 86%)
            bool empress = npc.type == NPCID.HallowBoss;
            // 拜月教徒本体:悬停 + 瞬移,很少拿身子撞人。通用"随时掉头冲过来"分支让规划一直判躲不开(11-11),只按当前速度推
            bool cultist = npc.type is NPCID.CultistBoss or NPCID.CultistBossClone;
            // 月总的真克眼(400):按招式表推放球那招第 105 帧的冲刺(AddTrueEyeDash),不走通用分支
            bool trueEye = npc.type == NPCID.MoonLordFreeEye;
            // 骷髅王的头:按原版 aiStyle 11 现推(AddSkel),悬停/转圈都是"每帧朝目标玩家",通用匀速/有界转向推不对
            bool skel = SkelModel && npc.type == NPCID.SkeletronHead && (npc.ai[1] == 0f || npc.ai[1] == 1f);
            // 12-01 克眼/史王按原版 AI 现推(DodgePlanner.Legend.cs),不走匀速/相位/转向反向
            bool eye = EyeModel && npc.type == NPCID.EyeofCthulhu;
            bool king = KingModel && npc.type == NPCID.KingSlime;
            // 12-01 蜂王按原版 AI 现推(DodgePlanner.Bee.cs)
            bool bee = BeeModel && npc.type == NPCID.QueenBee;
            // 焦点 boss 见过完整冲刺（或正在冲刺）→ 相位分支；否则转向/反向这两条通用假设
            bool phase = isFocus && !focusWorm && !arm && !queen && !golem && !empress && !cultist && !trueEye && !skel && !eye && !king && !bee && (Tracker.DashesSeen > 0 || Tracker.Phase == BossPhase.Dash);
            // 石巨人的拳头不追人(11-10 实测:打出去以后速度不变、直线飞;蓄力和收回时贴在石巨人身上)。以前它算"近处的小怪",
            // 多加一条"朝人追过来"的分支,于是不管往哪走推演里都被追上——被拳头打中的那些时刻规划日志全是"安全 0/N"
            bool fist = npc.type == NPCID.GolemFistLeft || npc.type == NPCID.GolemFistRight;
            bool chase = !boss && !worm && !arm && !queen && !fist && !trueEye && Vector2.DistanceSquared(npc.Center, pc) <= T.ChaseRangePx * T.ChaseRangePx;
            // 转圈时不留匀速直线:它每帧重新朝人瞄,直线外推只会把"往外跑"也判成撞上
            bool skelSpin = skel && npc.ai[1] == 1f;
            int need = eye || king || bee ? 2 : skel ? (skelSpin ? 1 : 2) : trueEye ? 2 : cultist ? 1 : arm || golem || empress ? 2 : queen ? (queenHop ? 3 : 2) : worm ? 2 : !boss ? (chase ? 2 : 1) : phase ? 4 : 3;
            if (_tCount + need > MaxThreats) continue;
            Vector2 half = new(npc.width * 0.5f, npc.height * 0.5f);
            if (isFocus) { _focusFirst = _tCount; _focusBranches = need; PhaseModel = phase; }
            int from = _tCount;
            if (!skelSpin && !eye && !king && !bee) AddLinear(npc.Center, vel, half);
            if (bee) { AddBee(npc, p, half, 1f); AddBee(npc, p, half, BeeEarlyAlign); }
            if (eye) { AddEye(npc, p, half, 0); AddEye(npc, p, half, EyeEarlyShift); }
            else if (king) { AddKing(npc, half, 0); AddKing(npc, half, KingEarlyShift); }
            else if (bee) { }
            else if (skel) AddSkel(npc, p, vel, half);
            else if (golem) AddGolem(npc, p, half);
            else if (empress) AddEmpress(npc, half);
            else if (armHead != null) AddArm(npc, armHead, vel, half);
            else if (arm) AddTwin(npc, vel, half);
            else if (queen)
            {
                QueenModel = true;
                AddQueen(qs, half, false);
                if (queenHop) AddQueen(qs, half, true);
            }
            else if (worm)
            {
                if (ahead >= 0) AddChain(npc, vel, half);
                else AddHoming(npc.Center, vel, half);
            }
            else if (trueEye) AddTrueEyeDash(npc, vel, half);
            else if (cultist) { }
            else if (chase) AddChase(npc.Center, vel, half, npc.noGravity);
            else if (boss)
            {
                if (phase)
                    for (int br = 0; br < 3; br++)
                        AddPhase(Tracker.Start(npc.Center, vel, br), half);
                else
                {
                    AddHoming(npc.Center, vel, half);
                    AddReverse(npc.Center, vel, half);
                }
            }
            // 【石巨人的拳头蓄力】(11-10 测试 4 场,每场被拳头打中 12~14 次)。原版 AI_047_GolemFist(IL 核对):
            // ai[0]==1 是蓄力,ai[1] 数到 30 那一帧朝玩家当时的位置直线打出来(基础速度 12,石巨人血少了更快)。
            // 蓄力时拳头不动,按现在的速度外推看不出危险,打出来只剩几帧。这里多加一条"还没打出来"的直线:
            // 到点以后从拳头的位置朝人现在的位置飞
            // 诊断:拳头换状态时记一行(状态、计时、速度、离人多远),对照被打中的时刻看模型哪里不对
            if (npc.type == NPCID.GolemFistLeft || npc.type == NPCID.GolemFistRight)
            {
                int fi = npc.type == NPCID.GolemFistLeft ? 0 : 1;
                // 打出去时的速度记下来(基础 12,石巨人血少了实测到 20),下一拳的预判按它算
                if (npc.ai[0] == 2f) _fistSpeed[fi] = MathF.Max(_fistSpeed[fi], npc.velocity.Length());
                if (_fistState[fi] != (int)npc.ai[0])
                {
                    if (RoomLock && _teleHook && _fistState[fi] == 1 && npc.ai[0] == 2f)
                    {
                        if (fi == 0) _releasedLeft = from;
                        else _releasedRight = from;
                    }
                    _fistState[fi] = (int)npc.ai[0];
                    global::AiTerra.DiagLog.Write($"[fist] {(fi == 0 ? "左" : "右")}拳 ai0={npc.ai[0]:0} ai1={npc.ai[1]:0} v=({npc.velocity.X:0.0},{npc.velocity.Y:0.0}) 实测v=({vel.X:0.0},{vel.Y:0.0}) 离人{Vector2.Distance(npc.Center, pc) / 16f:0.0}格 拳({npc.Center.X / 16f:0},{npc.Center.Y / 16f:0}) 人({pc.X / 16f:0},{pc.Y / 16f:0}) 威胁数{_tCount}");
                }
            }
            if ((npc.type == NPCID.GolemFistLeft || npc.type == NPCID.GolemFistRight) && npc.ai[0] == 1f && _tCount < MaxThreats)
            {
                int fire = Math.Max(1, 30 - (int)npc.ai[1]);
                Vector2 to = pc - npc.Center;
                float tl = to.Length();
                if (fire <= Horizon && tl > 1f)
                {
                    int fj = npc.type == NPCID.GolemFistLeft ? 0 : 1;
                    Vector2 fv = to / tl * MathF.Max(GolemFistSpeed, _fistSpeed[fj]);
                    int fb = _tCount * TStride;
                    _tKind[_tCount] = ThreatKind.Linear;
                    _tBirth[_tCount] = fire;
                    _tHalf[_tCount++] = half;
                    for (int t = 0; t < TStride; t++) _tPos[fb + t] = npc.Center + fv * Math.Max(0, t - fire);
                    Bound(_tCount - 1);
                }
            }
            for (int k = from; k < _tCount; k++) _tNpc[k] = npc.whoAmI;
            // 砸下来落地的冲击波(还没出来):按人不动推落地 tick,不算焦点分支
            if (queen) AddQueenSmashPrediction(qs, pc);
            if (boss) ThreatBosses++; else ThreatMinions++;
            if (!boss) continue;
            float speed = vel.Length();
            Vector2 d = pc - npc.Center;
            float len = d.Length();
            if (speed >= T.ChargeSpeedPx && len > 1f && Vector2.Dot(vel, d) > 0.5f * speed * len &&
                len / speed < bestEta)
            {
                bestEta = len / speed;
                _charging = true;
                _laneDir = vel / speed;
                _laneOrigin = npc.Center;
            }
        }
        for (int j = 0; j < Main.maxProjectiles && _tCount < MaxThreats; j++)
        {
            Projectile pr = Main.projectile[j];
            if (!ZenithThreats.Threat(pr)) continue;
            // 女皇的七彩矢(最后 30px/帧)和长戟(40px/帧,900~1260px 外生成)50 格外 30 帧内就能到,放宽到 100 格(11-12 白天女皇)
            float range = LanceFarView && pr.type is ProjectileID.HallowBossRainbowStreak or ProjectileID.FairyQueenLance ? 1600f : T.ProjectileRangePx;
            if (Vector2.DistanceSquared(pr.Center, pc) > range * range) continue;
            int from = _tCount;
            Vector2 pv = pr.velocity * (pr.extraUpdates + 1);
            // 算伤害用的碰撞框(原版 Projectile.Damage_GetHitbox 会放大几种,IL 核过):魔眼烈火 101 四边各 +30(6×6 → 66×66),
            // 188 +20、aiStyle 29 +4、967 +10。11-07 双子第二场:按 6×6 推,火都贴脸了还判"净空 5px、没危险",二阶段喷火 5 秒挨 7 下
            float grow = DamageHitboxGrow(pr);
            Vector2 ph = new(pr.width * 0.5f + grow, pr.height * 0.5f + grow);
            if (pr.type == ProjectileID.BombSkeletronPrime)
            {
                Vector2? acc = ObservedAccel(j, pr);
                AddBomb(pr.Center, pv, acc ?? Vector2.Zero, new Vector2(MathF.Max(ph.X, BombBlastHalf), MathF.Max(ph.Y, BombBlastHalf)));
            }
            // 【FTW 罐子/树掉的炸弹】(11-30):引信到了才炸,炸开 128×128。只在快炸的那几帧算威胁(提前 3 帧),平时不挡路
            else if (ZenithThreats.LooseBomb(pr))
            {
                Vector2? acc = ObservedAccel(j, pr);
                AddBomb(pr.Center, pv, acc ?? Vector2.Zero, new Vector2(BombBlastHalf, BombBlastHalf));
                int fuse = pr.timeLeft / (pr.extraUpdates + 1);
                _tBirth[_tCount - 1] = Math.Max(1, fuse - 3);
                EndThreatAt(_tCount - 1, Math.Max(1, Math.Min(TStride - 1, fuse + 2)));
            }
            // 【月总的月亮巨石】(11-30 天顶):按原版重力一次更新一次地推,不按观测
            else if (pr.type == ZenithThreats.MoonBoulder)
            {
                int b = _tCount * TStride;
                _tKind[_tCount] = ThreatKind.Linear;
                _tHalf[_tCount++] = ph;
                Vector2 pos = pr.Center, v = pr.velocity;
                for (int t = 0; t < TStride; t++)
                {
                    _tPos[b + t] = pos;
                    for (int u = 0; u <= pr.extraUpdates; u++)
                    {
                        v.Y = MathF.Min(ZenithThreats.MoonBoulderMaxFall, v.Y + ZenithThreats.MoonBoulderGravity);
                        pos += v;
                    }
                }
                Bound(_tCount - 1);
            }
            // 史莱姆皇后砸地冲击波(922):中心不动、9 tick 内从 80 涨到 480 见方。按现在的 ai0 分段,别按当前这一帧的小框推
            else if (pr.type == 922)
            {
                AddSmashStages(pr.Center, 1 - (int)pr.ai[0]);
                if (RoomLock)
                    for (int k = from; k < _tCount; k++) _tProjectile[k] = (j, pr.type);
                continue;
            }
            // 【猪鲨的旋风柱】鲨鱼旋风 384、克苏鲁旋风 386(aiStyle 64,IL 核对):每一节原地不飞,只左右摆。
            // ai[0]>0 时每帧 −1、不摆;之后每帧 position.X −= off(ai0)、ai0−−、position.X += off(ai0),
            // off(a) = (cos(0.10471976·(−a)) − 0.5)·振幅·(−direction),振幅 = width/5(386 再 ×2),60 帧一个来回。
            // 以前按当前速度直线外推,摆到一边的速度被推成一路飞出去,人在柱子里时往哪走都判 30 帧全危险,来回换方向出不去(11-10 晚猪鲨)
            else if (pr.type == ProjectileID.Sharknado || pr.type == ProjectileID.Cthulunado)
            {
                int b = _tCount * TStride;
                _tKind[_tCount] = ThreatKind.Linear;
                _tHalf[_tCount++] = ph;
                float amp = pr.width / 5f * (pr.type == ProjectileID.Cthulunado ? 2f : 1f);
                float dirSign = -pr.direction;
                float Off(float a) => a > 0f ? 0f : ((MathF.Cos(0.10471976f * -a) - 0.5f) - (MathF.Cos(0f) - 0.5f)) * amp * dirSign;
                float a0 = pr.ai[0];
                float baseX = pr.Center.X - Off(a0);
                for (int t = 0; t < TStride; t++)
                    _tPos[b + t] = new Vector2(baseX + Off(a0 - t) + pv.X * t, pr.Center.Y + pv.Y * t);
                Bound(_tCount - 1);
                int life = pr.timeLeft / (pr.extraUpdates + 1);
                if (life < TStride - 1) EndThreatAt(_tCount - 1, Math.Max(1, life));
            }
            // 月总的幻影球还挂在手边没发射:按手的招式计时推发射(见 AddMLSphere)
            else if (pr.type == ProjectileID.PhantasmalSphere && (int)pr.ai[0] != -1 && AddMLSphere(pr, ph))
            {
                int k = _tCount - 1;
                _tNpc[k] = -1;
                _tExact[k] = true;
                if (TrackProjectiles) _tProjectile[k] = (j, pr.type);
                ThreatProjectiles++;
                continue;
            }
            // 光之女皇的长戟/太阳舞/永恒彩虹/七彩矢:各按原版 AI 推(见 AddEmpressShot),一发可能拆成几条威胁
            else if (pr.type is ProjectileID.FairyQueenLance or ProjectileID.FairyQueenSunDance
                or ProjectileID.HallowBossLastingRainbow or ProjectileID.HallowBossRainbowStreak or ProjectileID.PhantasmalDeathray
                or ProjectileID.PhantasmalEye)
            {
                AddEmpressShot(j, pr, pc, ph);
                continue;
            }
            // 皇后的凝胶(926)、粉弹球(921)带重力:按观测到的加速度往下坠(不在格子上停,会弹)
            // 【没被"手的发射模型"接管的幻影球】(11-12 诊断:真克眼 400 的球发射前跟着眼睛动、速度一路涨 3.8→7.1,
            // 按当前速度直线推严重低估):按实测加速度外推,速度封顶 12/帧
            else if (pr.type == ProjectileID.PhantasmalSphere)
            {
                Vector2 acc = ObservedAccel(j, pr) ?? Vector2.Zero;
                float vmax = 12f * (1 + pr.extraUpdates);
                int b = _tCount * TStride;
                _tKind[_tCount] = ThreatKind.Linear;
                _tHalf[_tCount++] = ph;
                Vector2 pos = pr.Center, v = pv;
                for (int t = 0; t < TStride; t++)
                {
                    _tPos[b + t] = pos;
                    v += acc;
                    if (v.LengthSquared() > vmax * vmax) v = Vector2.Normalize(v) * vmax;
                    pos += v;
                }
                Bound(_tCount - 1);
            }
            else if (pr.type == 926 || pr.type == 921)
            {
                Vector2 acc = ObservedAccel(j, pr) ?? Vector2.Zero;
                int b = _tCount * TStride;
                _tKind[_tCount] = ThreatKind.Linear;
                _tHalf[_tCount++] = ph;
                Vector2 pos = pr.Center, v = pv;
                for (int t = 0; t < TStride; t++)
                {
                    _tPos[b + t] = pos;
                    v += acc;
                    if (v.Y > BombMaxFall) v.Y = BombMaxFall;
                    pos += v;
                }
                Bound(_tCount - 1);
                int life = pr.timeLeft / (pr.extraUpdates + 1);
                if (life < TStride - 1) EndThreatAt(_tCount - 1, Math.Max(1, life));
            }
            else
            {
                AddLinear(pr.Center, pv, ph);
                // 【弹幕寿命】(11-07 双子:魔眼烈火 extraUpdates 3、喷火 AI 把 timeLeft 压到 60 次更新 = 只活 15 帧、最远约 360px,
                // 以前按匀速飞满 30 帧以上推成 720px 的火线,人周围全被盖住,二阶段喷火时全是 T2)。
                // timeLeft 按更新次数减,换成帧 = timeLeft / (extraUpdates+1);寿命到了之后挪到很远(不再算威胁)
                int life = pr.timeLeft / (pr.extraUpdates + 1);
                if (life < TStride - 1) EndThreatAt(_tCount - 1, Math.Max(1, life));
            }
            _tNpc[_tCount - 1] = -1;
            if (TrackProjectiles) _tProjectile[_tCount - 1] = (j, pr.type);
            ThreatProjectiles++;
        }
        AddRetiLasers(p);
        AddMLBoltPredictions(pc);
    }

    // ── 【激光眼二阶段:还没射出来的死亡激光】(11-07 双子第五场:最后 16 秒挨 8 下死亡激光,一半是"T0 首危无"——
    // 规划器只看已经射出来的弹幕,死亡激光 25~27 px/tick 从 300px 外 10 来帧就到,射出来再躲来不及,站着或来回翻就挨) ──
    // 原版(IL 核过,aiStyle 30 ai[0]=3):看得见玩家(Collision.CanHit)时,localAI[1] 每 tick 涨(动作 0 基础 +1、血越少涨得越快),
    // 动作 0 超过 180、动作 1 超过 60 就清零开一发,瞄准玩家那一刻的中心,不带提前量。死亡激光(100)4×4、extraUpdates 2:
    // 动作 0 8.5×3 = 25.5、动作 1 9×3 = 27 px/tick。
    // 这里按 localAI[1] 上一 tick 到这一 tick 涨了多少推出下一发(和再下一发)在第几 tick,每条候选按"那一 tick 人在哪"瞄(FillLaser)
    // 一阶段魔眼激光(83,IL 核过):激光眼在玩家上方、悬停中(ai[1]=0)时 ai[3] 每 tick +1,到 60 开一发;
    // 朝玩家 9 px/次更新、每轴再加 ±3.2 随机、出生点在中心往前 15 次更新(135px),extraUpdates 2 → 27 px/tick。
    // 随机那部分推不了,框放大到半边 6px 兜一点
    struct LaserStart
    {
        public Vector2 Origin, OriginV;
        public float Speed, Lead;
        public int Fire;
    }
    readonly LaserStart[] _tLaser = new LaserStart[MaxThreats];
    readonly int[] _tBirth = new int[MaxThreats];
    readonly float[] _laiPrev = new float[Main.maxNPCs];
    readonly float[] _laiInc = new float[Main.maxNPCs];
    readonly ulong[] _laiTick = new ulong[Main.maxNPCs];
    const int LaserLookahead = 2;
    public static bool PredictEyeLasers = false;

    void AddRetiLasers(Player p)
    {
        ulong now = Main.GameUpdateCount;
        for (int n = 0; n < Main.maxNPCs; n++)
        {
            NPC r = Main.npc[n];
            if (!r.active || r.type != NPCID.Retinazer) continue;
            // 一阶段魔眼激光每轴带 ±3.2 随机(方向能偏 ±26°),按标准方向预测反而把好多候选判成会中、真激光来了没处躲
            // (11-08 双子:开了以后一场挨 12 下,之前 2~5 下)。默认关
            if (r.ai[0] == 0f) { if (PredictEyeLasers) AddEyeLaser(p, r, n, now); continue; }
            if (r.ai[0] != 3f) continue;
            float cur = r.localAI[1];
            if (_laiTick[n] != now)
            {
                float inc = cur - _laiPrev[n];
                if (_laiTick[n] + 1 == now && inc > 0.01f && inc < 10f) _laiInc[n] = inc;
                else if (_laiInc[n] <= 0f) _laiInc[n] = 3f;
                _laiPrev[n] = cur; _laiTick[n] = now;
            }
            if (Vector2.DistanceSquared(r.Center, p.Center) > Tuning.NpcRangePx * Tuning.NpcRangePx) continue;
            if (!Collision.CanHit(r.position, r.width, r.height, p.position, p.width, p.height)) continue;
            bool barrage = r.ai[1] != 0f;
            float thr = barrage ? 60f : 180f;
            float step = MathF.Max(0.25f, _laiInc[n]);
            int fire = (int)MathF.Floor(MathF.Max(0f, thr - cur) / step) + 1;
            int every = (int)MathF.Floor(thr / step) + 1;
            Vector2 rv = ObservedVelocity(r);
            for (int s = 0; s < LaserLookahead && fire <= Horizon && _tCount < MaxThreats; s++, fire += every)
            {
                _tBoxed[_tCount] = false;
                _tKind[_tCount] = ThreatKind.Laser;
                // 出生点在中心往前 15 次更新(IL 核过:spawn = 中心 + 速度×15):动作 0 8.5×15、动作 1 9×15
                _tLaser[_tCount] = new LaserStart { Origin = r.Center, OriginV = rv, Speed = barrage ? 27f : 25.5f, Lead = barrage ? 135f : 127.5f, Fire = fire };
                _tBirth[_tCount] = fire;
                _tHalf[_tCount] = new Vector2(2f, 2f);
                _tNpc[_tCount++] = -1;
                ThreatProjectiles++;
            }
        }
    }

    // 一阶段:悬停中、在玩家上方才计数开火(ai[3] 到 60);ai[3] 每 tick 涨多少按观测(普通模式 +1)
    readonly float[] _eyePrev = new float[Main.maxNPCs];
    readonly ulong[] _eyeTick = new ulong[Main.maxNPCs];
    readonly float[] _eyeInc = new float[Main.maxNPCs];

    void AddEyeLaser(Player p, NPC r, int n, ulong now)
    {
        float cur = r.ai[3];
        if (_eyeTick[n] != now)
        {
            float inc = cur - _eyePrev[n];
            if (_eyeTick[n] + 1 == now && inc > 0.01f && inc < 5f) _eyeInc[n] = inc;
            else if (_eyeInc[n] <= 0f) _eyeInc[n] = 1f;
            _eyePrev[n] = cur; _eyeTick[n] = now;
        }
        if (r.ai[1] != 0f || r.position.Y + r.height >= p.position.Y) return;
        if (Vector2.DistanceSquared(r.Center, p.Center) > Tuning.NpcRangePx * Tuning.NpcRangePx || _tCount >= MaxThreats) return;
        float step = MathF.Max(0.25f, _eyeInc[n]);
        int fire = (int)MathF.Floor(MathF.Max(0f, 60f - cur) / step) + 1;
        if (fire > Horizon) return;
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Laser;
        _tLaser[_tCount] = new LaserStart { Origin = r.Center, OriginV = ObservedVelocity(r), Speed = 27f, Lead = 135f, Fire = fire };
        _tBirth[_tCount] = fire;
        _tHalf[_tCount] = new Vector2(6f, 6f);
        _tNpc[_tCount++] = -1;
        ThreatProjectiles++;
    }

    // 还没射出来的激光:fire tick 之前待在激光眼那儿(不算威胁,见 _tBirth),之后从出生点朝"fire tick 时人在哪"直线飞
    void FillLaser(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        LaserStart a = _tLaser[k];
        Vector2 o = a.Origin + a.OriginV * a.Fire;
        Vector2 aim = _path[pathBase + Math.Min(a.Fire, Horizon)] - o;
        float d = aim.Length();
        Vector2 dir = d > 1f ? aim / d : Vector2.UnitY;
        Vector2 spawn = o + dir * a.Lead;
        for (int t = 0; t < len; t++)
            dst[off + t] = t < a.Fire ? spawn : spawn + dir * (a.Speed * (t - a.Fire + 1));
    }

    // 【机械骷髅王的炸弹】(11-07 第三场:受击 15 次里 4 次是炸弹,最后两颗 62+74 炸死;挨炸那一刻规划器还是"首危无 净空151px")。
    // 原版(IL 核过,Projectile.AI_016 type 102):中心一进平台格(TileID.Sets.Platforms)就 Kill 爆;落地(速度 Y=0)把碰撞箱扩成 128×128 再炸;
    // 下落速度封顶 10。以前当 22×22 匀速直线推,不往下坠、不算爆炸范围。
    // 现在:按上一 tick 观测到的加速度往下坠(新出现的头一 tick 没历史就当直线),中心进平台或实心格就停在那儿(爆炸),碰撞半尺寸至少 BombBlastHalf
    const float BombBlastHalf = 64f;
    const float BombMaxFall = 10f;
    readonly Vector2[] _prjVel = new Vector2[Main.maxProjectiles];
    readonly Vector2[] _prjPrevVel = new Vector2[Main.maxProjectiles];
    readonly int[] _prjIdent = new int[Main.maxProjectiles];
    readonly ulong[] _prjTick = new ulong[Main.maxProjectiles];
    readonly bool[] _prjHasPrev = new bool[Main.maxProjectiles];

    Vector2? ObservedAccel(int j, Projectile pr)
    {
        ulong now = Main.GameUpdateCount;
        if (_prjTick[j] != now)
        {
            _prjHasPrev[j] = _prjIdent[j] == pr.identity && _prjTick[j] + 1 == now;
            _prjPrevVel[j] = _prjVel[j];
            _prjVel[j] = pr.velocity;
            _prjIdent[j] = pr.identity;
            _prjTick[j] = now;
        }
        if (!_prjHasPrev[j]) return null;
        Vector2 a = (pr.velocity - _prjPrevVel[j]) * (pr.extraUpdates + 1);
        // 只认往下的重力;横向不外推(弹到墙、刚落地的那一下会乱跳)
        return new Vector2(0f, Math.Clamp(a.Y, 0f, 1f));
    }

    void AddBomb(Vector2 c, Vector2 v, Vector2 a, Vector2 half)
    {
        int b = _tCount * TStride;
        _tKind[_tCount] = ThreatKind.Linear;
        _tHalf[_tCount++] = half;
        Vector2 pos = c;
        bool boom = false;
        for (int t = 0; t < TStride; t++)
        {
            _tPos[b + t] = pos;
            if (boom) continue;
            v += a;
            if (v.Y > BombMaxFall) v.Y = BombMaxFall;
            pos += v;
            int x = (int)(pos.X / 16f), y = (int)(pos.Y / 16f);
            if (!WorldGen.InWorld(x, y, 1)) continue;
            Tile tile = Main.tile[x, y];
            if (tile.HasTile && !tile.IsActuated && (Main.tileSolid[tile.TileType] || TileID.Sets.Platforms[tile.TileType])) boom = true;
        }
        Bound(_tCount - 1);
    }

    // 近战贴身是否生效：设了挥砍距离，且焦点进了威胁集
    bool MeleeMode => MeleeReachPx > 0f && _focusFirst >= 0;
    bool IsFocusThreat(int k) => _focusFirst >= 0 && k >= _focusFirst && k < _focusFirst + _focusBranches;

    // 这 tick 的威胁集里有没有这个 NPC（受击归因：没在里面 = 根本没躲它）
    public bool TracksNpc(int who)
    {
        for (int k = 0; k < _tCount; k++) if (_tNpc[k] == who) return true;
        return false;
    }

    internal bool TracksProjectile(int slot, int type)
    {
        for (int k = 0; k < _tCount; k++)
            if (_tProjectile[k] == (slot, type)) return true;
        return false;
    }

    // 第 i 个候选最先撞上的威胁是不是"推测出来的"(boss 通用的掉头/反向/相位分支、追人分支、转向导弹):
    // 这些是"可能会这样",不是"一定会来"。11-11 拜月教徒一场:本体通用分支让 65 次"躲不开"举盾全白举(主播:"为什么在无节制的格挡")
    internal bool FirstThreatSpeculative(int i)
    {
        int k = _firstThreat[i];
        if (k < 0) return false;
        if (_tKind[k] is ThreatKind.Homing or ThreatKind.Chase or ThreatKind.Phase) return true;
        return _focusFirst >= 0 && k > _focusFirst && k < _focusFirst + _focusBranches;
    }

    internal string DescribeDanger(int i)
    {
        int k = _firstThreat[i];
        string result = Rejected[i] != PlanReject.None ? Rejected[i].ToString() : $"T{Tier[i]}";
        if (Rejected[i] == PlanReject.None && Tier[i] == 3) result += "/出房间";
        if (TailSafe[i] == 0f) result += "/接续0/9";
        if (k < 0) return result;

        int npc = _tNpc[k];
        var projectile = _tProjectile[k];
        string source;
        if (npc >= 0)
        {
            int branch = k;
            while (branch > 0 && _tNpc[branch - 1] == npc) branch--;
            NPC n = Main.npc[npc];
            source = $"NPC:{n.TypeName}({n.type}#{npc})/{_tKind[k]}.{k - branch}";
        }
        else if (projectile.Slot >= 0)
            source = $"弹幕:{Lang.GetProjectileName(projectile.Type).Value}({projectile.Type}#{projectile.Slot})";
        else source = $"预判弹幕:{_tKind[k]}";
        if (_tBirth[k] > 0) source += $"/出生{_tBirth[k]}";
        return $"{result};{source}@{FirstDanger[i]:0.00}/伤{HitDamage[i]:0}";
    }

    // 追人分支：只记起点，按每条候选现推（见 DynamicFill）
    void AddChase(Vector2 c, Vector2 v, Vector2 half, bool fly)
    {
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Chase;
        _tC0[_tCount] = c;
        _tV0[_tCount] = v;
        _tFly[_tCount] = fly;
        _tHalf[_tCount++] = half;
    }

    // 实际速度 = 上一 tick 的位移（SetControls 在 NPC 更新之前，position - oldPosition 正是上一 tick 走的）。
    // 原版虫子身体段每 tick 直接改 position、velocity 留 0：拿 npc.velocity 推就是"身体不动"，
    // 专家世吞 tier0、预测净空 119px 照样被身体段撞 26 血。刚生成/传送（位移 > 64px）退回 velocity
    internal static Vector2 ObservedVelocity(NPC npc)
    {
        Vector2 d = npc.position - npc.oldPosition;
        if (d.LengthSquared() > 64f * 64f) return npc.velocity;
        return (npc.velocity - d).LengthSquared() > 0.25f ? d : npc.velocity;
    }

    // 原版虫子 AI（世吞/骨蛇/挖掘怪 aiStyle 6，毁灭者 37）
    internal static bool IsWormSegment(NPC npc) => npc.aiStyle == 6 || npc.aiStyle == 37;

    // 前一段（更靠近头）：虫子 AI 里 ai[1] 指向前一段、ai[0] 指向后一段。要求互相指着、都还活着、挨得近，
    // 防止虫头的 ai[1] 碰巧指到别的 NPC。返回 -1 = 自己就是头（或链断了）
    internal static int AheadSegment(NPC npc)
    {
        int a = (int)npc.ai[1];
        if (a < 0 || a >= Main.maxNPCs || a == npc.whoAmI) return -1;
        NPC ahead = Main.npc[a];
        if (!ahead.active || !IsWormSegment(ahead) || (int)ahead.ai[0] != npc.whoAmI) return -1;
        float link = 4f * MathF.Max(MathF.Max(ahead.width, ahead.height), MathF.Max(npc.width, npc.height)) + 16f;
        return Vector2.DistanceSquared(ahead.Center, npc.Center) <= link * link ? a : -1;
    }

    // 【真克眼 400】(IL:ai1 每帧 +1,招式表 NPC.MoonLordAttacksArray2[0=招式/1=时长, 第几招] 共 10 招,ai0 = 当前招式)。
    // 放球那招(ai0 == 2)第 105~119 帧:自己速度 = (ai2 − π/2) 方向 × 24,球同方向 × 12 一起放出去;120 帧以后每帧 ×0.92。
    // 11-12 核心阶段的"克苏鲁真眼"撞人和真克眼的球多半是这一下
    internal static bool TrueEyeElapsed(NPC n, out int elapsed, out int len)
    {
        elapsed = len = 0;
        var tbl = NPC.MoonLordAttacksArray2;
        if (tbl == null || n.type != NPCID.MoonLordFreeEye) return false;
        float a = n.ai[1];
        int sum = 0, idx = 0, cnt = tbl.GetLength(1);
        for (; idx < cnt; idx++)
        {
            len = tbl[1, idx];
            if (len + sum > a) break;
            sum += len;
        }
        if (idx >= cnt) return false;
        elapsed = (int)a - sum;
        return true;
    }

    internal static int TrueEyeLaunchIn(NPC n, out Vector2 dir)
    {
        dir = (n.ai[2] - MathHelper.PiOver2).ToRotationVector2();
        if ((int)n.ai[0] != 2 || !TrueEyeElapsed(n, out int e, out _)) return -1;
        int k = 105 - e;
        return k >= 1 ? k : -1;
    }

    void AddTrueEyeDash(NPC npc, Vector2 vel, Vector2 half)
    {
        int k = TrueEyeLaunchIn(npc, out Vector2 dir);
        if (k < 1 || k > Horizon || _tCount >= MaxThreats) return;
        int b = _tCount * TStride;
        _tKind[_tCount] = ThreatKind.Linear;
        _tHalf[_tCount++] = half;
        Vector2 pos = npc.Center, v = vel;
        for (int t = 0; t < TStride; t++)
        {
            _tPos[b + t] = pos;
            int e = t + 1 - k;            // 第 t+1 帧是冲刺的第几帧(0 起)
            if (e >= 0 && e < 15) v = dir * 24f;
            else if (e >= 15) v *= 0.92f;
            pos += v;
        }
        Bound(_tCount - 1);
    }

    void AddLinear(Vector2 c, Vector2 v, Vector2 half)
    {
        int b = _tCount * TStride;
        _tKind[_tCount] = ThreatKind.Linear;
        _tHalf[_tCount++] = half;
        for (int t = 0; t < TStride; t++) _tPos[b + t] = c + v * t;
        Bound(_tCount - 1);
    }

    // 链式：身体段以自己的速率沿"自己 → 前一段 → … → 头"的折线走，过了头之后沿头的速度方向直走。
    // 虫子身体就是踩着前面的段走过的路，比匀速外推准得多（拐弯、钻地都跟得上）
    readonly Vector2[] _chainPts = new Vector2[66];

    void AddChain(NPC npc, Vector2 vel, Vector2 half)
    {
        int n = 0;
        _chainPts[n++] = npc.Center;
        NPC cur = npc;
        Vector2 headVel = vel;
        for (int step = 0; step < 64; step++)
        {
            int a = AheadSegment(cur);
            if (a < 0) break;
            cur = Main.npc[a];
            _chainPts[n++] = cur.Center;
            headVel = ObservedVelocity(cur);
        }
        float speed = vel.Length();
        Vector2 headDir = headVel.LengthSquared() > 0.0001f ? Vector2.Normalize(headVel) : Vector2.Zero;
        int b = _tCount * TStride;
        _tKind[_tCount] = ThreatKind.Linear;
        _tHalf[_tCount++] = half;
        int seg = 0;
        float segStart = 0f;
        for (int t = 0; t < TStride; t++)
        {
            float dist = speed * t;
            while (seg < n - 1)
            {
                float len = Vector2.Distance(_chainPts[seg], _chainPts[seg + 1]);
                if (dist <= segStart + len) break;
                segStart += len;
                seg++;
            }
            if (seg < n - 1)
            {
                float len = Vector2.Distance(_chainPts[seg], _chainPts[seg + 1]);
                float f = len > 0.001f ? (dist - segStart) / len : 1f;
                _tPos[b + t] = Vector2.Lerp(_chainPts[seg], _chainPts[seg + 1], f);
            }
            else _tPos[b + t] = _chainPts[n - 1] + headDir * (dist - segStart);
        }
        Bound(_tCount - 1);
    }

    // 预先算好的轨迹（匀速/反向/链式）记 0..Horizon 的包围盒，Evaluate 拿它粗筛；依赖候选的分支（转向/相位/追人）不筛
    readonly Vector2[] _tMin = new Vector2[MaxThreats];
    readonly Vector2[] _tMax = new Vector2[MaxThreats];
    readonly bool[] _tBoxed = new bool[MaxThreats];

    void Bound(int k) => Bound(k, Horizon);

    void Bound(int k, int last)
    {
        int b = k * TStride;
        Vector2 lo = _tPos[b], hi = lo;
        for (int t = 1; t <= last; t++) { lo = Vector2.Min(lo, _tPos[b + t]); hi = Vector2.Max(hi, _tPos[b + t]); }
        _tMin[k] = lo; _tMax[k] = hi; _tBoxed[k] = true;
    }

    static float DamageHitboxGrow(Projectile pr) =>
        pr.type == ProjectileID.EyeFire ? 30f
        : pr.type == 188 ? 20f
        : pr.type == 967 ? 10f
        : pr.aiStyle == 29 ? 4f : 0f;

    // 威胁在第 life tick 之后消失(弹幕寿命到了):逐 tick 检查、接续检查都只查到 life;包围盒只算活着的那段。
    // 位置不挪 —— 碰撞按相邻两 tick 连线扫(SweptAabb),挪到远处那一跳会扫出一条假线
    readonly int[] _tLife = new int[MaxThreats];

    void EndThreatAt(int k, int life)
    {
        _tLife[k] = life;
        Bound(k, Math.Min(life, Horizon));
    }

    // 测试/诊断：第 k 条威胁第 t tick 的预测中心（只对预先算好的那几种有意义）、来自哪个 NPC
    internal Vector2 ThreatAt(int k, int t) => _tPos[k * TStride + Math.Clamp(t, 0, TStride - 1)];    internal int ThreatNpc(int k) => _tNpc[k];

    // 有界转向分支：轨迹依赖玩家走哪条路，所以只记起点，Evaluate 时按每条候选的预测位置现推
    void AddHoming(Vector2 c, Vector2 v, Vector2 half)
    {
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Homing;
        _tC0[_tCount] = c;
        _tV0[_tCount] = v;
        _tHalf[_tCount++] = half;
    }

    // ── 【机械骷髅王的手臂】(11-07 主播:"有部分近战没有正确躲避""往反方向挂钩爪即可,并不会被撞") ──
    // 原来手臂当 boss 推:匀速 + "当前速度、每 tick 最多转 0.05 弧度"追人 + 掉头。锯冲刺时 22 px/tick,
    // 追人那条就是一枚 22 px/tick 的追踪导弹,往哪跑都撞 → 骷髅王一场里挨近战时几乎都是 T2(安全 0/10)、首危还有 10~20 tick。
    // 原版(IL 核过,NPC.VanillaAI_Inner aiStyle 33 锯 / 34 钳;ai[0] 左右、ai[1] 头、ai[2] 阶段、ai[3] 计时/计数):
    //   阶段 0、3 待机:贴在头附近的固定点(锯:头中心左右 200px、头顶下 230px)跟着头走;头在转(head.ai[1]≠0)时改成追人(下面)
    //   阶段 1 蓄力:锯 横速 ×0.95、竖速 −0.1(封顶 −8);钳 横速往头的横速靠(×5/6)、竖速 −0.5(封顶 −9)。
    //     升到头顶上方 锯 200 / 钳 280 px 时,瞄准玩家那一刻的中心,锯 22 / 钳 20 px/tick 直线冲 → 阶段 2
    //   阶段 2 冲刺:速度不变;越过玩家(手臂顶 > 玩家顶)或开始往上 → 锯回阶段 3;钳计数 +1,不到 4 次回阶段 1 再刺(连刺 4 下)
    //   锯阶段 4 / 头在转时的待机:朝玩家想要 7 px/tick,每轴每 tick 只改 0.05,反向时先 ×0.97(追得很慢)
    //   钳阶段 4、5:第二套连刺,横着拉开到离头 500px 后 17 px/tick 冲向玩家,连 4 下(见 FillArm)
    // 别的(回位 99、锯阶段 5、炮、激光):跟着头走,自己的相对速度每 tick ×0.96。
    // 手臂冲刺瞄的是"那一刻玩家在哪",所以按每条候选的路线现推(DynamicFill)。另留一条匀速直线兜底(GatherThreats)
    struct ArmStart
    {
        public int Style, Phase, Stabs;
        public Vector2 Head, HeadV;
        public float HeadTop;       // 头顶相对头中心(负数)
        public bool HeadSpin;
    }
    readonly ArmStart[] _tArm = new ArmStart[MaxThreats];

    // 是骷髅王的手臂就返回它的头,不是返回 null
    static NPC PrimeArmHead(NPC npc)
    {
        if (npc.aiStyle < 33 || npc.aiStyle > 36) return null;
        int h = (int)npc.ai[1];
        if (h < 0 || h >= Main.maxNPCs) return null;
        NPC head = Main.npc[h];
        return head.active && head.aiStyle == 32 ? head : null;
    }

    void AddArm(NPC npc, NPC head, Vector2 v, Vector2 half)
    {
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Arm;
        _tC0[_tCount] = npc.Center;
        _tV0[_tCount] = v;
        _tArm[_tCount] = new ArmStart
        {
            Style = npc.aiStyle, Phase = (int)npc.ai[2], Stabs = (int)npc.ai[3],
            Head = head.Center, HeadV = ObservedVelocity(head), HeadTop = -head.height * 0.5f, HeadSpin = head.ai[1] != 0f,
        };
        _tHalf[_tCount++] = half;
    }

    // 原版手臂"朝玩家加速":想要的速度 = 朝玩家 speed;每轴比它大就(同向先 ×damp)−acc,比它小就 +acc
    static void ArmAccelHome(ref Vector2 v, Vector2 to, float speed, float acc, float damp)
    {
        float d = to.Length();
        if (d < 1f) return;
        Vector2 want = to * (speed / d);
        if (v.X > want.X) { if (v.X > 0f) v.X *= damp; v.X -= acc; }
        if (v.X < want.X) { if (v.X < 0f) v.X *= damp; v.X += acc; }
        if (v.Y > want.Y) { if (v.Y > 0f) v.Y *= damp; v.Y -= acc; }
        if (v.Y < want.Y) { if (v.Y < 0f) v.Y *= damp; v.Y += acc; }
    }

    void FillArm(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        ArmStart a = _tArm[k];
        Vector2 c = _tC0[k], v = _tV0[k], h = a.Head;
        Vector2 rel = c - h, relV = v - a.HeadV;
        int phase = a.Phase, stabs = a.Stabs;
        float halfH = _tHalf[k].Y;
        bool melee = a.Style == 33 || a.Style == 34;
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            Vector2 p = _path[pathBase + Math.Min(t - 1, Horizon)];
            h += a.HeadV;
            bool idle = phase == 0 || phase == 3;
            if (melee && (idle && a.HeadSpin || a.Style == 33 && phase == 4))
            {
                ArmAccelHome(ref v, p - c, 7f, 0.05f, 0.97f);
                c += v;
                rel = c - h; relV = v - a.HeadV;
            }
            else if (melee && phase == 1)
            {
                if (a.Style == 33) { v.X *= 0.95f; v.Y = MathF.Max(v.Y - 0.1f, -8f); }
                else { v.X = (v.X * 5f + a.HeadV.X) / 6f; v.Y = MathF.Max(v.Y - 0.5f, -9f); }
                c += v;
                if (c.Y - halfH < h.Y + a.HeadTop - (a.Style == 33 ? 200f : 280f))
                {
                    Vector2 to = p - c;
                    float d = to.Length();
                    if (d > 1f) v = to * ((a.Style == 33 ? 22f : 20f) / d);
                    phase = 2;
                }
                rel = c - h; relV = v - a.HeadV;
            }
            else if (melee && phase == 2)
            {
                c += v;
                if (c.Y - halfH > p.Y - Sim.PlayerH * 0.5f || v.Y < 0f)
                    phase = a.Style == 34 && ++stabs < 4 ? 1 : 3;
                rel = c - h; relV = v - a.HeadV;
            }
            // 钳的第二套连刺(第十一场两下 17 px/tick 就是它):阶段 4 竖速往头靠(×5/6)、横速 +0.5(封顶 12)横着拉开,
            // 离头中心超过 500px 瞄准玩家 17 px/tick 冲 → 阶段 5;冲过玩家 100px 计数 +1,不到 4 次回阶段 4
            else if (a.Style == 34 && phase == 4)
            {
                v.Y = (v.Y * 5f + a.HeadV.Y) / 6f;
                v.X = MathF.Min(v.X + 0.5f, 12f);
                c += v;
                if (MathF.Abs(c.X - h.X) > 500f)
                {
                    Vector2 to = p - c;
                    float d = to.Length();
                    if (d > 1f) v = to * (17f / d);
                    phase = 5;
                }
                rel = c - h; relV = v - a.HeadV;
            }
            else if (a.Style == 34 && phase == 5)
            {
                c += v;
                if (c.X < p.X - 100f) phase = ++stabs < 4 ? 4 : 0;
                rel = c - h; relV = v - a.HeadV;
            }
            else
            {
                relV *= 0.96f;
                rel += relV;
                c = h + rel;
            }
            dst[off + t] = c;
        }
    }

    // ── 【双子魔眼】(11-07 主播:"打双子魔眼吧";摸底一场 53 秒死,魔焰眼 4 秒撞 6 下、二阶段喷火 5 秒 6 下,挨打时全是 T2) ──
    // 原版(IL 核过,NPC.VanillaAI_Inner aiStyle 30 激光眼 / 31 魔焰眼,普通模式;ai[0] 大阶段、ai[1] 动作、ai[2] 计时、ai[3] 冲刺次数):
    //   悬停(ai[1]=0):朝目标点按原版"每轴加 acc、反向时加两倍"加速,想要的速度 = 朝目标点 speed。
    //     魔焰眼一阶段 目标 = 玩家旁边 400px 同高、12/0.4;激光眼一阶段 目标 = 玩家旁边 300px、上方 300px、7/0.1;
    //     魔焰眼二阶段(喷火)目标 = 玩家旁边 180px 同高、4/0.1。"旁边"= 它在玩家哪一侧就待哪一侧。一阶段悬停 600 帧后起冲
    //   起冲(ai[1]=1):瞄准玩家那一刻的中心,魔焰眼一阶段 13 / 激光眼 12 / 魔焰眼二阶段 14 px/tick
    //   冲刺(ai[1]=2):魔焰眼一阶段 8 帧后每帧 ×0.9、42 帧重新起冲、连冲 10 次;激光眼 25 帧后 ×0.96、70 帧、4 次;
    //     魔焰眼二阶段 50 帧后 ×0.93、80 帧、6 次。冲满回悬停
    // 冲刺瞄的是"那一刻玩家在哪",按每条候选的路线现推。激光眼二阶段、变身阶段没核过,还走通用假设
    struct TwinStart
    {
        public bool Spaz;
        public int Phase, Mode, Timer, Count;
    }
    readonly TwinStart[] _tTwin = new TwinStart[MaxThreats];

    // 机械魔美杜莎(天顶,11-29)时双子绕着机械骷髅王悬停(NPC.cs:26983),不跟玩家走,这套模型推错:交给通用外推
    static bool TwinModeled(NPC npc) =>
        (npc.type == NPCID.Spazmatism || npc.type == NPCID.Retinazer) && (npc.ai[0] == 0f || npc.ai[0] == 3f) && !NPC.IsMechQueenUp;

    // FTW(天顶也算)双子悬停速度、加速度 ×1.15,冲刺 +2(NPC.cs:27012/27164/27310/27448)
    static float TwinFtw => Main.getGoodWorld ? 1.15f : 1f;

    void AddTwin(NPC npc, Vector2 v, Vector2 half)
    {
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Twin;
        _tC0[_tCount] = npc.Center;
        _tV0[_tCount] = v;
        _tTwin[_tCount] = new TwinStart
        {
            Spaz = npc.type == NPCID.Spazmatism, Phase = (int)npc.ai[0], Mode = (int)npc.ai[1],
            Timer = (int)npc.ai[2], Count = (int)npc.ai[3],
        };
        _tHalf[_tCount++] = half;
    }

    // 原版双子悬停的加速:想要的速度 = 朝目标点 speed;每轴比它小就 +acc(还在反方向就再 +acc),大就 −acc
    static void TwinAccelToward(ref Vector2 v, Vector2 to, float speed, float acc)
    {
        float d = to.Length();
        if (d < 1f) return;
        Vector2 want = to * (speed / d);
        if (v.X < want.X) { v.X += acc; if (v.X < 0f && want.X > 0f) v.X += acc; }
        else if (v.X > want.X) { v.X -= acc; if (v.X > 0f && want.X < 0f) v.X -= acc; }
        if (v.Y < want.Y) { v.Y += acc; if (v.Y < 0f && want.Y > 0f) v.Y += acc; }
        else if (v.Y > want.Y) { v.Y -= acc; if (v.Y > 0f && want.Y < 0f) v.Y -= acc; }
    }

    void FillTwin(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        TwinStart a = _tTwin[k];
        Vector2 c = _tC0[k], v = _tV0[k];
        int mode = a.Mode, timer = a.Timer, count = a.Count;
        bool p2 = a.Phase == 3;
        // 激光眼二阶段不冲刺(IL 核过):动作 0 悬停在玩家正上方 300px、8/0.15,300 帧后进动作 1;
        // 动作 1(连射)悬停在玩家旁边 340px 同高、8/0.2,180 帧后回动作 0。开火另算(AddLasers)
        if (p2 && !a.Spaz)
        {
            dst[off] = c;
            for (int t = 1; t < len; t++)
            {
                Vector2 p = _path[pathBase + Math.Min(t - 1, Horizon)];
                float side = c.X < p.X + Sim.PlayerW * 0.5f ? -1f : 1f;
                if (mode == 0)
                {
                    TwinAccelToward(ref v, p + new Vector2(0f, -300f) - c, 8f * TwinFtw, 0.15f * TwinFtw);
                    if (++timer >= 300) { mode = 1; timer = 0; }
                }
                else
                {
                    TwinAccelToward(ref v, p + new Vector2(side * 340f, 0f) - c, 8f * TwinFtw, 0.2f * TwinFtw);
                    if (++timer >= 180) { mode = 0; timer = 0; }
                }
                c += v;
                dst[off + t] = c;
            }
            return;
        }
        float dashSpeed = (p2 ? 14f : a.Spaz ? 13f : 12f) + (Main.getGoodWorld ? 2f : 0f);
        int decelAt = p2 ? 50 : a.Spaz ? 8 : 25, cycle = p2 ? 80 : a.Spaz ? 42 : 70, dashes = p2 ? 6 : a.Spaz ? 10 : 4;
        float decel = p2 ? 0.93f : a.Spaz ? 0.9f : 0.96f;
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            Vector2 p = _path[pathBase + Math.Min(t - 1, Horizon)];
            if (mode == 0)
            {
                // 它在玩家左边(中心 < 玩家右沿)就待左边
                float side = c.X < p.X + Sim.PlayerW * 0.5f ? -1f : 1f;
                Vector2 target = p2 ? p + new Vector2(side * 180f, 0f)
                    : a.Spaz ? p + new Vector2(side * 400f, 0f) : p + new Vector2(side * 300f, -300f);
                TwinAccelToward(ref v, target - c, (p2 ? 4f : a.Spaz ? 12f : 7f) * TwinFtw, (p2 ? 0.1f : a.Spaz ? 0.4f : 0.1f) * TwinFtw);
                if (!p2 && ++timer >= 600) { mode = 1; timer = 0; count = 0; }
            }
            else if (mode == 1)
            {
                Vector2 to = p - c;
                float d = to.Length();
                if (d > 1f) v = to * (dashSpeed / d);
                mode = 2; timer = 0;
            }
            else if (mode == 2)
            {
                timer++;
                if (timer >= decelAt) v *= decel;
                if (timer >= cycle)
                {
                    timer = 0;
                    if (++count >= dashes) { mode = 0; count = 0; } else mode = 1;
                }
            }
            c += v;
            dst[off + t] = c;
        }
    }

    // ── 【史莱姆皇后】(11-08 主播:"测试一下能不能打过";摸底一场 36 秒死在一阶段,本体撞 6 下 271、砸地冲击波 3 下 196) ──
    // 以前按通用 boss 推:匀速直线 + 转向 + 反向。它在地上蹦、从天上砸下来,直线推全错;落地那一下的冲击波规划器根本不知道。
    // 原版(IL 核过,NPC.AI_121_QueenSlime,普通模式;ai[0] 状态、ai[1] 计时、ai[2] 子步骤;二阶段 = 血 ≤ 一半):
    //   【物理】AI 跑完原版再加重力 0.3、下落封顶 10(UpdateNPC_Inner:AI → 重力 → 碰撞),所以砸地 AI 写的 14 实际也只有 10。
    //     玩家在它脚底下面(玩家顶 > 它底)它就穿平台往下掉(Collision_DecideFallThroughPlatforms 657)
    //   【状态 0】一阶段:在地上 vx×0.8,计时 +1,过 60 随机选 3 蹦 / 4 砸 / 5 喷。二阶段:飞(FlyMovement,
    //     目标 = 玩家头上 250,速度 12、加速度 0.085,过 120 随机选 4 / 5,4 直接从下落开始)
    //   【状态 3 蹦】在地上 vx×0.8,计时每 tick +4(血 < 66% 再 +4),≥ 0 起跳,朝玩家:第 1、2 下 vy −8 vx +4,第 3 下 −6/+4.5,
    //     第 4 下大跳 −13/+3.5 然后回状态 0;小跳之后计时置 −40。空中朝玩家那边加 0.2,横速到 3 就不加了
    //   【状态 4 砸】子步骤 0:不碰撞不受重力,计时到 30 那一下朝"玩家头上 384"发射 20 px/tick,之后 vy 每 tick ×0.95、vx 不变,
    //     到 60 转子步骤 1、vy = −3。子步骤 1:vx 每 tick ×0.8;计时 < 30(二阶段 10)时 vy×0.8 悬着,之后每 tick +1;
    //     落地(vy = 0)那一下在它脚底中心放冲击波 922
    //   【冲击波 922】(aiStyle 135)中心不动,边长 16×Lerp(5, 30, ai0/9) = 80 → 480 px 的正方形,9 tick 长满就没了;伤害 40
    //   【状态 5】一阶段原地不动 60 tick 后喷 6 团凝胶(926,上半圈);二阶段边飞边喷 10 团
    // 模型:本体按每条候选现推(起跳方向、穿不穿平台、二阶段飞向哪都看人在哪);冲击波按"人不动"推出落地 tick 和落点,
    // 分三段(半边 107 / 173 / 240)按出生、消失 tick 放进威胁集。随机选下一招推不了:状态 0 快到点时多一条"接着蹦"的分支
    struct QueenStart
    {
        public Vector2 C, V, Half;
        public int State, Ai1, Ai2;
        public bool P2, NoGravity;
        public float HopInc;
    }
    readonly QueenStart[] _tQueen = new QueenStart[MaxThreats];
    const float QueenGravity = 0.3f, QueenMaxFall = 10f;
    // 蹦跳在空中横向速度上限:FTW 7(原版 3)
    static float QueenAirCap => Main.getGoodWorld ? 7f : 3f;

    static bool QueenModeled(NPC npc) => npc.type == NPCID.QueenSlimeBoss;

    static QueenStart QueenFrom(NPC npc)
    {
        float frac = npc.lifeMax > 0 ? (float)npc.life / npc.lifeMax : 1f;
        return new QueenStart
        {
            C = npc.Center, V = npc.velocity, Half = new Vector2(npc.width * 0.5f, npc.height * 0.5f),
            State = (int)npc.ai[0], Ai1 = (int)npc.ai[1], Ai2 = (int)npc.ai[2],
            P2 = npc.life <= npc.lifeMax / 2, NoGravity = npc.noGravity,
            HopInc = 4f + (frac < 0.66f ? 4f : 0f) + (frac < 0.33f ? 4f : 0f),
        };
    }

    // 一阶段在地上等下一招、快到点了:多一条"下一招是蹦"的分支(随机三选一,砸要 60 tick 以后才落地,喷原地不动)
    static bool QueenHopBranch(in QueenStart q) =>
        !q.P2 && q.State == 0 && q.V.Y == 0f && q.Ai1 > 60 - Horizon;

    void AddQueen(in QueenStart q, Vector2 half, bool hop)
    {
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Queen;
        _tQueen[_tCount] = q;
        _tQueenHop[_tCount] = hop;
        _tHalf[_tCount++] = half;
    }

    // 底边从 b0 落到 b1 这一下有没有踩到东西;踩到给出落脚的 y(格子顶)。实心块都挡,平台只在不穿平台时挡
    static bool QueenGround(float left, float right, float b0, float b1, bool fallThrough, out float groundY)
    {
        groundY = 0f;
        int x0 = (int)(left / 16f), x1 = (int)((right - 0.01f) / 16f);
        int r0 = (int)MathF.Ceiling(b0 / 16f), r1 = (int)(b1 / 16f);
        for (int r = r0; r <= r1; r++)
            for (int x = x0; x <= x1; x++)
            {
                if (!WorldGen.InWorld(x, r, 1)) continue;
                Tile t = Main.tile[x, r];
                if (!t.HasTile || t.IsActuated) continue;
                bool plat = TileID.Sets.Platforms[t.TileType] || Main.tileSolidTop[t.TileType];
                if (plat ? fallThrough : !Main.tileSolid[t.TileType]) continue;
                groundY = r * 16f;
                return true;
            }
        return false;
    }

    // 原版 NPC.SimpleFlyMovement:每轴比想要的小就 +acc(还在反方向再 +acc),大就 −acc
    static void QueenFlyAccel(ref Vector2 v, Vector2 want, float acc)
    {
        if (v.X < want.X) { v.X += acc; if (v.X < 0f && want.X > 0f) v.X += acc; }
        else if (v.X > want.X) { v.X -= acc; if (v.X > 0f && want.X < 0f) v.X -= acc; }
        if (v.Y < want.Y) { v.Y += acc; if (v.Y < 0f && want.Y > 0f) v.Y += acc; }
        else if (v.Y > want.Y) { v.Y -= acc; if (v.Y > 0f && want.Y < 0f) v.Y -= acc; }
    }

    // 往前推一 tick(AI → 重力 → 碰撞)。player = 玩家中心。砸地落地那一 tick 返回 true(冲击波下一 tick 出来)
    static bool QueenStep(ref QueenStart q, Vector2 player, bool hopNext)
    {
        int dir = player.X < q.C.X ? -1 : 1;
        bool grounded = q.V.Y == 0f && !q.NoGravity;
        bool collide = true, gravity = true, slamFall = false;
        switch (q.State)
        {
            case 0:
                if (q.P2) { QueenFly(ref q, player); collide = gravity = false; }
                else
                {
                    if (grounded)
                    {
                        q.V.X *= 0.8f; if (MathF.Abs(q.V.X) < 0.1f) q.V.X = 0f;
                        if (++q.Ai1 > 60 && hopNext) { q.State = 3; q.Ai1 = 0; q.Ai2 = 0; }
                    }
                }
                break;
            case 3:
                if (grounded)
                {
                    q.V.X *= 0.8f; if (MathF.Abs(q.V.X) < 0.1f) q.V.X = 0f;
                    q.Ai1 += (int)q.HopInc;
                    if (q.Ai1 >= 0)
                    {
                        if (q.Ai2 == 3) { q.V.Y = -13f; q.V.X += 3.5f * dir; q.Ai1 = 0; q.Ai2 = 0; q.State = 0; }
                        else if (q.Ai2 == 2) { q.V.Y = -6f; q.V.X += 4.5f * dir; q.Ai1 = -40; q.Ai2++; }
                        else { q.V.Y = -8f; q.V.X += 4f * dir; q.Ai1 = -40; q.Ai2++; }
                    }
                }
                else if (dir == 1 ? q.V.X < QueenAirCap : q.V.X > -QueenAirCap)
                {
                    if (dir == -1 ? q.V.X < 0.1f : q.V.X > -0.1f) q.V.X += 0.2f * dir;
                    else q.V.X *= 0.93f;
                }
                break;
            case 4:
                if (q.Ai2 == 0)
                {
                    collide = gravity = false;
                    q.Ai1++;
                    if (q.Ai1 >= 30)
                    {
                        if (q.Ai1 >= 60) { q.Ai1 = 0; q.Ai2 = 1; q.V.Y = -3f; }
                        Vector2 target = player - new Vector2(0f, 384f);
                        if (q.V.Y == 0f)
                        {
                            Vector2 d = target - q.C;
                            float l = d.Length();
                            q.V = l > 0.01f ? d * (20f / l) : Vector2.Zero;
                        }
                        else q.V.Y *= 0.95f;
                    }
                }
                else
                {
                    slamFall = true;
                    int hang = Main.getGoodWorld ? 0 : q.P2 ? 10 : 30;   // FTW 不停顿直接砸(NPC.cs AI_121 case 4)
                    q.V.X *= 0.8f;
                    if (++q.Ai1 >= hang)
                    {
                        q.V.Y += Main.getGoodWorld ? 2f : 1f;
                        float slamCap = Main.getGoodWorld ? 15.99f : 14f;
                        if (q.V.Y == 0f) q.V.Y = 0.01f;
                        if (q.V.Y >= slamCap) q.V.Y = slamCap;
                    }
                    else q.V.Y *= 0.8f;
                }
                break;
            case 5:
                collide = gravity = false;
                if (q.P2) QueenFly(ref q, player);
                break;
            default:
                // 1(瞬移落地)、2(瞬移):原地
                collide = gravity = false;
                q.V = Vector2.Zero;
                break;
        }
        q.NoGravity = !gravity;
        if (gravity) { q.V.Y += QueenGravity; if (q.V.Y > QueenMaxFall) q.V.Y = QueenMaxFall; }
        float b0 = q.C.Y + q.Half.Y;
        q.C += q.V;
        if (collide && q.V.Y > 0f)
        {
            // 玩家头顶比它脚底还低:穿平台
            bool fall = player.Y - Sim.PlayerH * 0.5f > b0;
            if (QueenGround(q.C.X - q.Half.X, q.C.X + q.Half.X, b0, b0 + q.V.Y, fall, out float gy))
            {
                q.C.Y = gy - q.Half.Y;
                q.V.Y = 0f;
                if (slamFall) { q.State = 0; q.Ai1 = 0; q.Ai2 = 0; return true; }
            }
        }
        return false;
    }

    // 原版 AI_121_QueenSlime_FlyMovement(假设看得见玩家):目标 = 玩家头上 250
    static void QueenFly(ref QueenStart q, Vector2 player)
    {
        Vector2 to = player + new Vector2(0f, -250f) - q.C;
        float dist = to.Length();
        if (MathF.Abs(to.X) < 40f) to.X = q.V.X;
        float acc = 0.085f;
        if (dist > 100f && ((q.V.X < -10f && to.X > 0f) || (q.V.X > 10f && to.X < 0f))) acc *= 2f;
        Vector2 want = q.V;
        if (dist >= 40f)
        {
            float l = to.Length();
            Vector2 n = l > 0.01f ? to / l : Vector2.Zero;
            want = n * (dist < 80f ? 12f * 0.65f : 12f);
        }
        QueenFlyAccel(ref q.V, want, acc);
    }

    void FillQueen(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        QueenStart q = _tQueen[k];
        bool hop = _tQueenHop[k];
        dst[off] = q.C;
        for (int t = 1; t < len; t++)
        {
            QueenStep(ref q, _path[pathBase + Math.Min(t - 1, Horizon)], hop);
            dst[off + t] = q.C;
        }
    }
    readonly bool[] _tQueenHop = new bool[MaxThreats];

    // 冲击波:按人不动推出落地 tick,分三段放进威胁集
    void AddQueenSmashPrediction(in QueenStart start, Vector2 player)
    {
        if (start.State != 4) return;
        QueenStart q = start;
        for (int t = 1; t <= TStride - 1; t++)
        {
            if (QueenStep(ref q, player, false))
            {
                // 落地后下一 tick 放出来,出来那一 tick ai0 = 1
                AddSmashStages(new Vector2(q.C.X, q.C.Y + q.Half.Y), t + 1);
                return;
            }
        }
    }

    // t1 = 冲击波 ai0 等于 1 的那一 tick(已经在场上的:1 − 现在的 ai0)。半边 = 8×Lerp(5, 30, ai0/9),按三段取段内最大
    void AddSmashStages(Vector2 center, int t1)
    {
        for (int s = 0; s < 3; s++)
        {
            int a0 = 1 + s * 3, a1 = a0 + 2;
            int from = t1 + a0 - 1, to = t1 + a1 - 1;
            if (to < 1 || from > TStride - 1 || _tCount >= MaxThreats) continue;
            float half = 8f * (5f + 25f * a1 / 9f);
            int b = _tCount * TStride;
            _tKind[_tCount] = ThreatKind.Linear;
            _tHalf[_tCount] = new Vector2(half, half);
            for (int t = 0; t < TStride; t++) _tPos[b + t] = center;
            _tBirth[_tCount] = Math.Max(1, from);
            _tNpc[_tCount] = -1;
            _tCount++;
            EndThreatAt(_tCount - 1, Math.Max(1, to));
            ThreatProjectiles++;
        }
    }

    // AI_045_Golem：地上数到 300 后蹲 19 帧，再朝玩家起跳；空中横向加速或在玩家上方减速下砸。
    // 祭坛房实测时通用冲刺分支经常单独判死所有走法。保留匀速兜底，其余改按实际的跳跃阶段推。
    struct GolemStart
    {
        public Vector2 C, V;
        public float Timer, WaitRate, JumpY, AirCap, DiveAccel, Gravity, MaxFall;
        public bool Airborne, NoTileCollide;
    }

    readonly GolemStart[] _tGolem = new GolemStart[MaxThreats];

    void AddGolem(NPC npc, Player p, Vector2 half)
    {
        float scale = npc.GetMyBalance() + (Main.getGoodWorld ? 2f : 0f);
        if ((!p.ZoneLihzhardTemple && !p.ZoneJungle) || p.Center.Y < Main.worldSurface * 16) scale *= 2f;
        bool hurt = npc.life < npc.lifeMax;
        bool halfHp = npc.life < npc.lifeMax / 2;
        float wait = 1f + (hurt ? 1f : 0f) + (halfHp ? 4f : 0f) + (npc.life < npc.lifeMax / 3 ? 8f : 0f);
        if (!NPC.AnyNPCs(NPCID.GolemHead)) wait += 2f;
        if (!NPC.AnyNPCs(NPCID.GolemFistLeft)) wait += 2f;
        if (!NPC.AnyNPCs(NPCID.GolemFistRight)) wait += 2f;
        _tGolem[_tCount] = new GolemStart
        {
            C = npc.Center, V = npc.velocity, Timer = npc.ai[1], Airborne = npc.ai[0] == 1f,
            NoTileCollide = npc.noTileCollide, Gravity = npc.noGravity ? 0f : npc.gravity, MaxFall = npc.maxFallSpeed,
            WaitRate = wait * scale + (Main.getGoodWorld ? 100f : 0f),
            JumpY = hurt ? MathF.Max(-19.1f, -12.1f * (scale + 9f) / 10f) : -12.1f,
            AirCap = (3f + (hurt ? 1f : 0f) + (halfHp ? 1f : 0f) + (npc.life < npc.lifeMax / 4 ? 1f : 0f)) * (scale + 1f) * 0.5f,
            DiveAccel = 0.1f * (scale + 1f),
        };
        _tKind[_tCount] = ThreatKind.Golem;
        _tBoxed[_tCount] = false;
        _tHalf[_tCount++] = half;
    }

    void FillGolem(int k, int pathBase, Vector2[] dst, int offset, int len)
    {
        GolemStart g = _tGolem[k];
        Vector2 half = _tHalf[k];
        int width = (int)(2f * half.X), height = (int)(2f * half.Y);
        float playerHalfW = _p.width * 0.5f, playerHalfH = _p.height * 0.5f;
        // TileCollision 会写两个全局碰撞标志，推演结束后还给原版。
        bool up = Collision.up, down = Collision.down;
        dst[offset] = g.C;
        for (int t = 1; t < len; t++)
        {
            Vector2 player = _path[pathBase + Math.Min(t, Horizon)];
            float playerTop = player.Y - playerHalfH;
            bool playerBelow = playerTop > g.C.Y + half.Y;
            Vector2 pos = g.C - half;
            if (g.NoTileCollide && (g.V.Y > 0f && !playerBelow ||
                Collision.CanHit(pos, width, height, player, 1, 1) && !Collision.SolidTiles(pos, width, height)))
                g.NoTileCollide = false;

            int dir = player.X < g.C.X ? -1 : 1;
            if (g.V.Y == 0f)
            {
                if (g.Airborne) g.Airborne = false;
                else
                {
                    g.V.X *= 0.8f;
                    g.Timer += g.Timer > 0f ? g.WaitRate : 1f;
                    if (g.Timer >= 300f) g.Timer = -20f;
                    else if (g.Timer == -1f)
                    {
                        g.NoTileCollide = g.Airborne = true;
                        g.V = new Vector2(4f * dir, g.JumpY);
                        g.Timer = 0f;
                    }
                }
            }
            else if (g.Airborne)
            {
                if (MathF.Abs(player.X - g.C.X) + playerHalfW < half.X)
                {
                    g.V.X *= 0.9f;
                    if (playerBelow) g.V.Y += g.DiveAccel;
                }
                else g.V.X = Math.Clamp(g.V.X + 0.2f * dir, -g.AirCap, g.AirCap);
            }

            g.V.Y = MathF.Min(g.MaxFall, g.V.Y + g.Gravity);
            if (!g.NoTileCollide)
                g.V = Collision.TileCollision(pos, g.V, width, height, playerBelow, playerBelow);
            g.C += g.V;
            dst[offset + t] = g.C;
            if (!g.NoTileCollide && Collision.up) g.V.Y = 0.01f;
        }
        Collision.up = up;
        Collision.down = down;
    }

    void AddPhase(in BossPrediction start, Vector2 half)
    {
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Phase;
        _tStart[_tCount] = start;
        _tHalf[_tCount++] = half;
    }

    // 反向：30 tick 内线性减速到反向同速（冲刺到头折返），之后保持反向同速
    void AddReverse(Vector2 c, Vector2 v0, Vector2 half)
    {
        int b = _tCount * TStride;
        _tKind[_tCount] = ThreatKind.Linear;
        _tHalf[_tCount++] = half;
        _tPos[b] = c;
        for (int t = 1; t < TStride; t++)
        {
            c += v0 * MathF.Max(-1f, 1f - 2f * t / Horizon);
            _tPos[b + t] = c;
        }
        Bound(_tCount - 1);
    }

    // ── 【光之女皇的弹幕】(11-11 基线:35 秒死,七彩矢 4、太阳舞 3、彩虹 2、长戟 1;都是按当前速度直线外推推错的) ──
    // 原版 IL 核对(Projectile.AI_171/173/179/180、Colliding、Damage;四种都没有 extraUpdates、不撞墙):
    //   长戟 919:localAI0 每帧 +1,≥60 起速度 = ai0 方向 ×40,≤60 不造成伤害(Damage 里挡),360 消失。
    //     碰撞是中心 ±40px、宽 8 的线段 → 拆成 ±20 两段,各按旋转矩形的包围盒
    //   太阳舞 923:中心每帧贴到女皇(ai1 是 NPC 号)中心,不动;localAI0 ≤60 不伤人,180 消失。
    //     scale = Lerp01(0,20,l)·Lerp01(180,120,l),朝向 = ai0 + Lerp01(50,180,l)·20°(130 帧只转 20°)。
    //     碰撞三段线:0~510·s 宽 70·s、0~660·s 宽 42·s、0~800·s 宽 7·s → 沿线每 48px 一点
    //   永恒彩虹 872:每帧速度转 ai0 弧度(ai0 每帧 +0.5°/30 直到 0.5°),碰撞是 oldPos 里隔一个取一个的 40 个 30×30 框
    //     → 现在的拖尾点原地不动、第 j 个还剩 79−j 帧;头往后飞过的点从飞到那帧起算危险
    //   七彩矢 873:30×30,timeLeft 200;>140 速度 ×0.98 再按位置摆一个小角度;30~140 追人:
    //     速度 SmoothStep 到"朝玩家 30px/帧",比例 Lerp(0.05,0.1,Lerp01(140,30,timeLeft));≤30 直飞
    const float EmpressNearPx = 320f;
    // 对照开关(/combat_tune {"lance_far":false}):长戟看 60 帧 + 七彩矢/长戟纳入 100 格
    public static bool LanceFarView = true;
    // 女皇战的接续检查帧数(11-12 白天+免死进化选出 15;别的 boss 照旧 Tuning.TailTicks 30)
    public static int EmpressTailTicks = 15;
    bool _empressOnly;
    bool _empressLock;
    bool _canHover;

    // 【照原版公式推的弹幕用小余量】(11-11 女皇:七彩矢被打中时 13 个候选全判会中)。余量 _margin 是拿焦点 boss 的
    // 预测误差(90% 分位,上限 48px)统一加给所有威胁的;女皇本体飞得乱,误差顶满,每发七彩矢的危险框半边变成 15+10+48,
    // 二十发一叠把人周围全盖住。长戟/太阳舞/彩虹/七彩矢按 IL 现推,只剩人自己的模拟误差 → 4px 起、每帧 +0.25
    readonly bool[] _tExact = new bool[MaxThreats];
    static float ExactMargin(int t) => 4f + 0.25f * t;
    // 12-01:克眼/史王的传奇余量(ExtraMargin,见 DodgePlanner.Legend.cs)加在上面
    float ThreatMargin(int k, int t) => (_tExact[k] ? MathF.Min(_margin[t], ExactMargin(t)) : _margin[t]) + ExtraMargin(k, t);
    readonly int[] _tAuxI = new int[MaxThreats];
    readonly float[] _tAuxF = new float[MaxThreats];

    void AddEmpressShot(int j, Projectile pr, Vector2 pc, Vector2 ph)
    {
        int from = _tCount;
        switch (pr.type)
        {
            case ProjectileID.FairyQueenLance: AddLance(pr, pc); break;
            case ProjectileID.FairyQueenSunDance: AddSunDance(pr, pc); break;
            case ProjectileID.HallowBossLastingRainbow: AddRainbow(pr, pc); break;
            case ProjectileID.PhantasmalDeathray: AddDeathray(pr, pc); break;
            case ProjectileID.PhantasmalEye: AddMLEye(pr, ph); break;
            default: AddBolt(pr, ph); break;
        }
        for (int k = from; k < _tCount; k++)
        {
            _tNpc[k] = -1;
            _tExact[k] = true;
            if (TrackProjectiles) _tProjectile[k] = (j, pr.type);
        }
        if (_tCount > from) ThreatProjectiles++;
    }

    // 旋转矩形(沿 dir 半长 a、半宽 b)的包围盒半尺寸
    static Vector2 RotHalf(Vector2 dir, float a, float b)
        => new(a * MathF.Abs(dir.X) + b * MathF.Abs(dir.Y), a * MathF.Abs(dir.Y) + b * MathF.Abs(dir.X));

    // 预先算好的一条轨迹:birth 之前不算危险,life 之后消失
    void AddTrack(Vector2 half, int birth, int life, Func<int, Vector2> at)
    {
        if (_tCount >= MaxThreats) return;
        int b = _tCount * TStride;
        _tKind[_tCount] = ThreatKind.Linear;
        _tHalf[_tCount] = half;
        _tBirth[_tCount] = Math.Max(0, birth);
        for (int t = 0; t < TStride; t++) _tPos[b + t] = at(Math.Max(t, birth));
        _tCount++;
        if (life < TStride - 1) EndThreatAt(_tCount - 1, Math.Max(1, life));
        else Bound(_tCount - 1);
    }

    void AddLance(Projectile pr, Vector2 pc)
    {
        float l0 = pr.localAI[0];
        Vector2 dir = pr.ai[0].ToRotationVector2();
        int wait = Math.Max(0, 59 - (int)l0);        // 再过几帧开始动(动的那帧 localAI 到 60)
        int birth = Math.Max(0, 61 - (int)l0);       // localAI > 60 才伤人
        int life = 359 - (int)l0;
        Vector2 c0 = pr.Center;
        Vector2 At(int t) => c0 + dir * (40f * Math.Max(0, t - wait));
        // 整条路径离人都远就不要。看满 60 帧(含接续检查那 30 帧),半径随帧数放大(人最快 ~10px/帧):
        // 11-12 白天长戟墙(招式 7)每轮 19 根从 900px 外等 60 帧再 40px/帧扇形扎向人,原来只看 30 帧 → 起飞前一直被丢掉,
        // 真看见时只剩十来帧,而且只能横着扇面的法向躲;第 1 场 32 根长戟里被困死
        bool near = false;
        for (int t = birth; t <= Math.Min(LanceFarView ? TStride - 1 : Horizon, life) && !near; t++)
        {
            float r = EmpressNearPx + 60f + (LanceFarView ? 10f * t : 0f);
            near = Vector2.DistanceSquared(At(t), pc) <= r * r;
        }
        if (!near) return;
        Vector2 half = RotHalf(dir, 20f, 4f);
        AddTrack(half, birth, life, t => At(t) - dir * 20f);
        AddTrack(half, birth, life, t => At(t) + dir * 20f);
    }

    void AddSunDance(Projectile pr, Vector2 pc)
    {
        float l0 = pr.localAI[0];
        int ni = (int)pr.ai[1];
        Vector2 bc = pr.Center, bv = Vector2.Zero;
        if (ni >= 0 && ni < Main.maxNPCs && Main.npc[ni].active && Main.npc[ni].type == NPCID.HallowBoss)
        {
            bc = Main.npc[ni].Center;
            bv = ObservedVelocity(Main.npc[ni]);
            if (bv.Length() > 6f) bv = Vector2.Normalize(bv) * 6f;
        }
        int birth = Math.Max(0, 61 - (int)l0);
        int life = 179 - (int)l0;
        if (life <= birth) return;
        static float Lerp01(float a, float b, float v) => Math.Clamp((v - a) / (b - a), 0f, 1f);
        float Scale(int t) { float l = l0 + t; return Lerp01(0f, 20f, l) * Lerp01(180f, 120f, l); }
        Vector2 Dir(int t) => (pr.ai[0] + Lerp01(50f, 180f, l0 + t) * 0.34906587f).ToRotationVector2();
        Vector2 d0 = Dir(birth);
        for (float r = 24f; r < 800f; r += 48f)
        {
            float rr = r;
            float w = rr <= 510f ? 35f : rr <= 660f ? 21f : 3.5f;
            Vector2 At(int t) { float s = Scale(t); return bc + bv * t + Dir(t) * (rr * s); }
            // 光束随 scale 伸缩,这一点在 scale 太小时不在光束上:按出生后整段看离人远近
            if (Vector2.Distance(bc + d0 * rr, pc) > EmpressNearPx + 40f) continue;
            // 缩短那 60 帧:scale·800 < r 这一点就不在了
            int end = life;
            for (int t = birth; t <= Math.Min(life, Horizon + MaxTailTicks); t++)
                if (Scale(t) * 800f < rr) { end = t; break; }
            if (end <= birth) continue;
            AddTrack(RotHalf(d0, 24f, w), birth, end, At);
        }
    }

    void AddRainbow(Projectile pr, Vector2 pc)
    {
        Vector2 off = new(pr.width * 0.5f, pr.height * 0.5f);
        float speed = pr.velocity.Length();
        int step = Math.Clamp((int)(24f / MathF.Max(speed, 1f)), 1, 4);
        Vector2 trailHalf = new(15f + speed * 1.5f, 15f + speed * 1.5f);
        // 现在的拖尾:原地不动,第 i 个还剩 79-i 帧(每 4 个取一个,框放大盖住中间)
        for (int i = 0; i < pr.oldPos.Length && i < 80; i += 4)
        {
            Vector2 op = pr.oldPos[i];
            if (op == Vector2.Zero) continue;
            Vector2 c = op + off;
            if (Vector2.Distance(c, pc) > EmpressNearPx) continue;
            AddTrack(trailHalf, 0, 79 - i, _ => c);
        }
        // 头往后飞过的地方:飞到那帧起就是拖尾,一直留到看的窗口末尾
        Vector2 hp = pr.Center, hv = pr.velocity;
        float a = pr.ai[0];
        const float MaxA = 0.008726646f;
        for (int t = 1; t <= Horizon; t++)
        {
            hv = hv.RotatedBy(a);
            if (a < MaxA) a += MaxA / 30f;
            hp += hv;
            if (t % step != 0 || Vector2.Distance(hp, pc) > EmpressNearPx) continue;
            Vector2 c = hp;
            AddTrack(trailHalf, t, int.MaxValue, _ => c);
        }
    }

    // 【月亮领主的幻影死光 455】(11-11,IL 核对 Projectile.VanillaAI aiStyle 84 / Colliding):中心每帧贴到头(ai1 是 NPC 396)的眼睛;
    // 朝向每帧 += ai0;localAI0 每帧 +1,到 180 消失;scale = min(sin(localAI0·π/180)·10, 1);
    // 碰撞是中心沿朝向 localAI1 长(LaserScan 最长 2400px)、宽 36·scale 的线段 → 沿线每 32px 一点、绕中心按 ai0 转
    void AddDeathray(Projectile pr, Vector2 pc)
    {
        float l0 = pr.localAI[0];
        int life = 179 - (int)l0;
        if (life <= 0) return;
        float len = pr.localAI[1] > 16f ? pr.localAI[1] : 2400f;
        Vector2 c0 = pr.Center, bv = Vector2.Zero;
        int ni = (int)pr.ai[1];
        if (ni >= 0 && ni < Main.maxNPCs && Main.npc[ni].active && Main.npc[ni].type == NPCID.MoonLordHead)
        {
            bv = ObservedVelocity(Main.npc[ni]);
            if (bv.Length() > 16f) bv = Vector2.Normalize(bv) * 16f;
        }
        float a0 = pr.velocity.ToRotation(), w = pr.ai[0];
        Vector2 half = new(26f, 26f);
        for (float r = 16f; r < len; r += 32f)
        {
            float rr = r;
            Vector2 At(int t) => c0 + bv * t + (a0 + w * t).ToRotationVector2() * rr;
            bool near = false;
            for (int t = 0; t <= Horizon && !near; t += 3)
                if (Vector2.DistanceSquared(At(t), pc) < (EmpressNearPx + 40f) * (EmpressNearPx + 40f)) near = true;
            if (!near) continue;
            AddTrack(half, 0, life, At);
        }
    }

    // 【月亮领主的幻影眼 452】(11-11 基线 7 下,IL 核对 Projectile.VanillaAI aiStyle 82):
    //   ai0=0:localAI0 数到 45 → ai0=1、ai1 取反;ai0=1:数到 90 → ai0=2 追人。前两段:横速 = 速度转 ai1 后的 X、夹在 ±6,
    //   竖速 −0.08(往下时再 −0.2),最快往上 7。ai0=2:离人 <30px 消失;目标 = Lerp(速度, 朝人×14, 0.6),目标竖速至少 +6(只往下扑),
    //   每轴每帧最多改 0.4(反向时 0.8,同 SimpleFlyMovement)。14×14,没有 extraUpdates
    void AddMLEye(Projectile pr, Vector2 ph)
    {
        if (_tCount >= MaxThreats) return;
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.MLEye;
        // 11-11 夜 [mleye-err] 实测 10 帧误差 0.0px:按精确模型给余量(4+0.25t)。原来跟着"boss 通用"实测误差走,
        // 月总那几块推得不准,余量涨到 48px,盖到所有幻影眼上,16% 的帧一个安全候选都没有
        _tExact[_tCount] = true;
        _tC0[_tCount] = pr.Center;
        _tV0[_tCount] = pr.velocity;
        _tAuxI[_tCount] = (int)pr.ai[0];
        _tAuxF[_tCount] = pr.ai[1];
        _tAuxJ[_tCount] = (int)pr.localAI[0];
        _tHalf[_tCount] = ph;
        _tCount++;
    }

    void FillMLEye(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        Vector2 c = _tC0[k], v = _tV0[k];
        int st = _tAuxI[k], l = _tAuxJ[k];
        float a1 = _tAuxF[k];
        bool gone = false;
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            // 原版人先动、弹幕后动:第 t 帧弹幕追的是这一帧动完的人(_path[t]);11-11 夜以前用的是 _path[t−1],慢一帧
            MLEyeStep(ref c, ref v, ref st, ref l, ref a1, ref gone, _path[pathBase + Math.Min(t - MLEyeLag, Horizon)]);
            dst[off + t] = c;
        }
    }

    internal static int MLEyeLag = 0;

    // 幻影眼一帧(aiStyle 82)。碰到人(<30px)原版就消失;位置停在原地(挪到远处那一跳会被连线扫出假碰撞)
    static void MLEyeStep(ref Vector2 c, ref Vector2 v, ref int st, ref int l, ref float a1, ref bool gone, Vector2 player)
    {
        if (gone) return;
        if (st < 2)
        {
            l++;
            if (st == 0 && l >= 45) { l = 0; st = 1; a1 = -a1; }
            // 转进追人那一帧 ai1 换成玩家下标(单机 0),这一帧仍按前两段更新、转角 0
            else if (st == 1 && l >= 90) { l = 0; st = 2; a1 = 0f; }
            v.X = MathHelper.Clamp(v.RotatedBy(a1).X, -6f, 6f);
            v.Y -= 0.08f;
            if (v.Y > 0f) v.Y -= 0.2f;
            if (v.Y < -7f) v.Y = -7f;
        }
        else
        {
            Vector2 to = player - c;
            float d = to.Length();
            if (d < 30f) { gone = true; return; }
            Vector2 w = Vector2.Lerp(v, to / d * 14f, 0.6f);
            if (w.Y < 6f) w.Y = 6f;
            v = SimpleFly(v, w, 0.4f);
        }
        c += v;
    }

    // 诊断(11-11 夜):每 20 帧挑最近的一颗幻影眼,10 帧后拿实际位置比两种跟人写法(当帧 / 上一帧)
    struct EyeProbe { public int Slot, Ident, St, L; public float A1; public Vector2 C, V; public uint Tick; }
    EyeProbe _eyeProbe; bool _eyeProbeOn;
    readonly Vector2[] _eyeProbePlayer = new Vector2[12];

    internal void MLEyeProbeTick(Player p)
    {
        uint now = Main.GameUpdateCount;
        if (_eyeProbeOn)
        {
            int dt = (int)(now - _eyeProbe.Tick);
            if (dt >= 0 && dt <= 11) _eyeProbePlayer[dt] = p.Center;
            var pr = Main.projectile[_eyeProbe.Slot];
            if (!pr.active || pr.identity != _eyeProbe.Ident || pr.type != ProjectileID.PhantasmalEye) { _eyeProbeOn = false; return; }
            if (dt < 10) return;
            // _eyeProbePlayer[t] = 第 t 帧规划时的人 = 第 t−1 帧动完的人;第 t 步(第 t−1 帧的弹幕更新)追的是它
            float err0 = 0f, err1 = 0f;
            for (int lag = 0; lag <= 1; lag++)
            {
                Vector2 c = _eyeProbe.C, v = _eyeProbe.V; int st = _eyeProbe.St, l = _eyeProbe.L; float a1 = _eyeProbe.A1; bool gone = false;
                for (int t = 1; t <= 10; t++) MLEyeStep(ref c, ref v, ref st, ref l, ref a1, ref gone, _eyeProbePlayer[t - lag]);
                if (lag == 0) err0 = (c - pr.Center).Length(); else err1 = (c - pr.Center).Length();
            }
            global::AiTerra.DiagLog.Write($"[mleye-err] 10帧 段{_eyeProbe.St}→{(int)pr.ai[0]} 当帧跟人{err0:0.0}px 慢一帧{err1:0.0}px 直线外推{(_eyeProbe.C + _eyeProbe.V * 10f - pr.Center).Length():0.0}px 离人{(pr.Center - p.Center).Length() / 16f:0}格");
            _eyeProbeOn = false;
            return;
        }
        if (now % 20 != 0) return;
        float best = float.MaxValue; int bi = -1;
        for (int j = 0; j < Main.maxProjectiles; j++)
        {
            var pr = Main.projectile[j];
            if (!pr.active || pr.type != ProjectileID.PhantasmalEye) continue;
            float d = Vector2.DistanceSquared(pr.Center, p.Center);
            if (d < best) { best = d; bi = j; }
        }
        if (bi < 0) return;
        var b = Main.projectile[bi];
        _eyeProbe = new EyeProbe { Slot = bi, Ident = b.identity, St = (int)b.ai[0], L = (int)b.localAI[0], A1 = b.ai[1], C = b.Center, V = b.velocity, Tick = now };
        _eyeProbePlayer[0] = p.Center;
        _eyeProbeOn = true;
    }

    // ── 【月亮领主幻影矢 462:还没射出来的第 2、3 发】(11-11 月总每场挨 7~10 下,最多的一项) ──
    // 原版(IL 核对 NPC.VanillaAI_Inner 手/头的发射处):一组 3 发、隔 7 帧(招式末尾前 14/7/0 帧),从瞳孔(中心 + 椭圆偏移)射出,
    // 方向 = 归一化(人中心 + 人速度×20 − 发射者中心)×8,extraUpdates 3 → 32px/帧直线。aiStyle 1、8×8。
    // 第一发的时刻跟月总的招式表走,这里不推;看到一组里的一发,就把同一个发射者后面还没出的(+7、+14 帧)按候选路线现推:
    // 到发射那一帧,瞄"那时的人 + 那时的速度×20",之后直线 32px/帧(FillMLBolt)
    // 11-11 夜(IL 再核):一组只有 2 发。射击判断是"招式内第 len−14 / len−7 / len 帧",但招式内计时 = ai1 − 前几招总长,
    // 数到 len 那一帧查表已经切到下一招,第 len 帧永远到不了;头另有一段 76/83/90 三连发在 V_1766==4 分支里,V_1766 恒为 0,是死代码。
    // 【按招式状态预判】(像激光眼按 localAI1 推):手(397)/头(396)的 ai0 = 当前招式,3 = 幻影矢;招式表 NPC.MoonLordAttacksArray
    // [核心 ai2, 手 ai2≠0 ? 1 : 0(头 2), 0=招式/1=时长, 第几招],ai1 每帧 +1。照原版的循环算出这一招已经过了几帧,
    // 两发分别在 len−14、len−7 帧射出,不用等第一发出来。瞄准(原版):人中心 + 人速度×20 − 发射者中心;出生点 = 中心 + 瞳孔椭圆偏移
    // (手 30×66、头 27×59,× localAI1)。真克眼(400)用另一张表,仍按"看到第 1 发推第 2 发"
    const int MLBoltGap = 7, MLBoltSpeedPx = 32, MLBoltPerVolley = 2;
    readonly System.Collections.Generic.Dictionary<int, (uint Tick, int Count, Vector2 Offset)> _mlVolley = new();
    readonly System.Collections.Generic.HashSet<int> _mlBoltSeen = new();
    readonly System.Collections.Generic.HashSet<int> _mlStateCovered = new();
    // 诊断:状态预判的发射帧和实际看到的对一对
    readonly System.Collections.Generic.Dictionary<int, uint> _mlPredShot = new();

    // ── 【月亮领主幻影球 454:还挂在手边、没发射的】(11-12 一场挨 6 下,全是"所有候选 0~0.25 帧后就中":
    // 发射前速度≈0,按直线外推看不出来,一发射 12px/帧 就到了) ──
    // 原版(IL 核对手的 ai0 == 2 招式):招式内第 292 帧,这只手的所有球(ai1 == 手的 whoAmI、ai0 ≠ −1)一起改成同一个速度:
    // 归一化(人中心 − (手中心 − 350·UnitY)) × 12,ai0 = −1,之后直飞。这里:发射前按现在的速度漂,发射那帧照"那时人在哪"瞄
    readonly Vector2[] _tOrig = new Vector2[MaxThreats];
    static float _sphereSpeed = -1f;

    // 诊断:幻影球模型为什么没接上(每只手每 60 帧最多一行)
    readonly System.Collections.Generic.Dictionary<int, uint> _sphereDiagAt = new();
    void SphereDiag(Projectile pr, int hand, string why)
    {
        uint now = Main.GameUpdateCount;
        if (_sphereDiagAt.TryGetValue(hand, out uint at) && now - at < 60) return;
        _sphereDiagAt[hand] = now;
        global::AiTerra.DiagLog.Write($"[mlsphere] 球#{pr.identity} ai0={pr.ai[0]:0} ai1={pr.ai[1]:0} 手#{hand} {why} 速度{pr.velocity.Length():0.0}");
    }

    bool AddMLSphere(Projectile pr, Vector2 ph)
    {
        if (_tCount >= MaxThreats) return false;
        int hi = (int)pr.ai[1];
        if (hi < 0 || hi >= Main.maxNPCs) { SphereDiag(pr, -1, "ai1不是NPC"); return false; }
        var hand = Main.npc[hi];
        // 真克眼的球:第 105 帧沿 (ai2 − π/2) 固定方向放出(不瞄人),见 AddTrueEyeDash
        if (hand.active && hand.type == NPCID.MoonLordFreeEye)
        {
            int ke = TrueEyeLaunchIn(hand, out Vector2 ed);
            if (ke == 1 || ke == Horizon) SphereDiag(pr, hi, $"真克眼还有{ke}帧发射 方向{MathHelper.ToDegrees(ed.ToRotation()):0}°");
            if (ke < 1 || ke > Horizon) return false;
            if (_sphereSpeed < 0f)
                _sphereSpeed = 12f * (1 + (ContentSamples.ProjectilesByType.TryGetValue(ProjectileID.PhantasmalSphere, out var sp0) ? sp0.extraUpdates : 0));
            int te = _tCount;
            _tBoxed[te] = false;
            _tKind[te] = ThreatKind.MLSphere;
            _tC0[te] = pr.Center;
            _tV0[te] = pr.velocity * (1 + pr.extraUpdates);
            _tBirth[te] = 0;
            _tAuxI[te] = ke;
            _tAuxJ[te] = 1;
            _tOrig[te] = ed;
            _tHalf[te] = ph;
            _tCount++;
            return true;
        }
        if (!hand.active || hand.type != NPCID.MoonLordHand) { SphereDiag(pr, hi, $"ai1指向{hand.type}"); return false; }
        if ((int)hand.ai[0] != 2) { SphereDiag(pr, hi, $"手招式{(int)hand.ai[0]}"); return false; }
        if (!MLAttackElapsed(hand, out int e, out int len) || len <= 292) { SphereDiag(pr, hi, $"查表失败/招式长{len}"); return false; }
        int k = 292 - e;
        if (k == 1 || k == Horizon) SphereDiag(pr, hi, $"还有{k}帧发射(招式{e}/{len})");
        if (k < 1 || k > Horizon) return false;
        if (_sphereSpeed < 0f)
            _sphereSpeed = 12f * (1 + (ContentSamples.ProjectilesByType.TryGetValue(ProjectileID.PhantasmalSphere, out var sp) ? sp.extraUpdates : 0));
        int t = _tCount;
        _tBoxed[t] = false;
        _tKind[t] = ThreatKind.MLSphere;
        _tC0[t] = pr.Center;
        _tV0[t] = pr.velocity * (1 + pr.extraUpdates);
        _tBirth[t] = 0;
        _tAuxI[t] = k;
        _tOrig[t] = hand.Center + hand.velocity * (k - 1) - new Vector2(0f, 350f);
        _tAuxJ[t] = 0;
        _tHalf[t] = ph;
        _tCount++;
        return true;
    }

    void FillMLSphere(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        Vector2 c = _tC0[k], v = _tV0[k];
        int tf = _tAuxI[k];
        Vector2 launch = c + v * tf;
        Vector2 at = _path[pathBase + Math.Min(tf, Horizon)];
        Vector2 dir = _tAuxJ[k] == 1 ? _tOrig[k] : at - _tOrig[k];   // 1 = 真克眼的球:固定方向
        dir =dir.LengthSquared() > 1f ? Vector2.Normalize(dir) : Vector2.UnitY;
        for (int t = 0; t < len; t++)
            dst[off + t] = t < tf ? c + v * t : launch + dir * (_sphereSpeed * (t - tf + 1));
    }

    // 手/头当前招式(ai0)这一招过了几帧、总长几帧;查不到 = false。照原版 NPC.VanillaAI_Inner 的查表循环
    internal static bool MLAttackElapsed(NPC n, out int elapsed, out int len)
    {
        elapsed = len = 0;
        if (n.type is not (NPCID.MoonLordHand or NPCID.MoonLordHead)) return false;
        var tbl = NPC.MoonLordAttacksArray;
        int ci = (int)n.ai[3];
        if (tbl == null || ci < 0 || ci >= Main.maxNPCs || !Main.npc[ci].active || Main.npc[ci].type != NPCID.MoonLordCore) return false;
        int phase = (int)Main.npc[ci].ai[2];
        int side = n.type == NPCID.MoonLordHead ? 2 : n.ai[2] != 0f ? 1 : 0;
        if (phase < 0 || phase >= tbl.GetLength(0) || side >= tbl.GetLength(1)) return false;
        float a = n.ai[1];
        int sum = 0, idx = 0;
        for (; idx < 5; idx++)
        {
            len = tbl[phase, side, 1, idx];
            if (len + sum > a) break;
            sum += len;
        }
        if (idx >= 5) return false;
        elapsed = (int)a - sum;
        return true;
    }

    // 【头的死光还有几帧射】(IL:头 ai0 == 1 是死光招式,招式内第 180 帧 NewProjectile 455)。-1 = 不在死光招式或已经射了
    internal static int MLDeathrayIn(NPC head)
    {
        if (head == null || !head.active || head.type != NPCID.MoonLordHead || (int)head.ai[0] != 1) return -1;
        if (!MLAttackElapsed(head, out int e, out int len) || len <= 180) return -1;
        int k = 180 - e;
        return k >= 1 ? k : -1;
    }

    // 手/头这一招里还有几帧射下一发(-1 = 不是幻影矢招式或已经射完)
    internal static int MLBoltShotsIn(NPC n, out int second)
    {
        second = -1;
        if (n.type is not (NPCID.MoonLordHand or NPCID.MoonLordHead) || (int)n.ai[0] != 3) return -1;
        if (!MLAttackElapsed(n, out int e, out int len)) return -1;
        int k1 = len - 14 - e, k2 = len - 7 - e;
        if (k1 >= 1) { second = k2; return k1; }
        if (k2 >= 1) return k2;
        return -1;
    }

    void AddMLBoltPredictions(Vector2 pc)
    {
        uint now = Main.GameUpdateCount;
        bool any = false;
        _mlStateCovered.Clear();
        for (int i = 0; i < Main.maxNPCs; i++)
        {
            var n = Main.npc[i];
            if (!n.active || n.type is not (NPCID.MoonLordHand or NPCID.MoonLordHead)) continue;
            int k1 = MLBoltShotsIn(n, out int k2);
            if ((int)n.ai[0] == 3) _mlStateCovered.Add(i);
            if (k1 < 0) continue;
            if (!_mlPredShot.ContainsKey(i) || _mlPredShot[i] < now) _mlPredShot[i] = now + (uint)k1;
            Vector2 ell = n.type == NPCID.MoonLordHead ? new Vector2(27f, 59f) : new Vector2(30f, 66f);
            float l1 = n.localAI[1];
            for (int s = 0; s < 2; s++)
            {
                int tf = s == 0 ? k1 : k2;
                if (tf < 1 || tf > Horizon || _tCount >= MaxThreats) continue;
                int k = _tCount;
                _tBoxed[k] = false;
                _tKind[k] = ThreatKind.MLBolt;
                _tC0[k] = n.Center + n.velocity * (tf - 1);
                _tV0[k] = ell * MathF.Min(1f, l1 + 0.05f * tf);
                _tAuxI[k] = 1;   // 1 = 出生点按瞳孔椭圆现算;0 = _tC0 就是出生点
                _tBirth[k] = tf;
                _tHalf[k] = new Vector2(4f, 4f);
                _tNpc[k] = -1;
                _tExact[k] = true;
                _tCount++;
            }
        }
        for (int j = 0; j < Main.maxProjectiles; j++)
        {
            var pr = Main.projectile[j];
            if (!pr.active || pr.type != ProjectileID.PhantasmalBolt) continue;
            any = true;
            // 第一次见到的才算一发新的(规划每帧都跑,见到时就是刚射出来;462 没设 timeLeft,不能拿它算岁数)。同一颗只记一次
            if (!_mlBoltSeen.Add(pr.identity)) continue;
            int age = 0;
            Vector2 origin = pr.Center - pr.velocity * 4f;
            int src = -1; float bd = 200f * 200f;
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                var n = Main.npc[i];
                if (!n.active || n.type is not (NPCID.MoonLordHand or NPCID.MoonLordHead or NPCID.MoonLordFreeEye)) continue;
                float d = Vector2.DistanceSquared(n.Center, origin);
                if (d < bd) { bd = d; src = i; }
            }
            if (src < 0) continue;
            uint shot = now - (uint)age;
            _mlVolley.TryGetValue(src, out var v);
            int count = v.Count > 0 && shot - v.Tick >= MLBoltGap - 2 && shot - v.Tick <= MLBoltGap + 2 ? v.Count + 1 : 1;
            string pred = _mlStateCovered.Contains(src) ? _mlPredShot.TryGetValue(src, out uint ps) ? $" 状态预判差{(long)now - (long)ps}帧" : " 状态预判无" : "";
            global::AiTerra.DiagLog.Write($"[mlbolt] {Main.npc[src].TypeName}#{src} 第{count}发{(count > 1 ? $" 隔{shot - v.Tick}帧" : "")}{pred} 方向{MathHelper.ToDegrees(pr.velocity.ToRotation()):0}° 离人{Vector2.Distance(origin, pc) / 16f:0}格");
            _mlVolley[src] = (shot, count, origin - Main.npc[src].Center);
        }
        if (!any) { _mlBoltSeen.Clear(); _mlVolley.Clear(); return; }
        foreach (var kv in _mlVolley)
        {
            var (tick, count, offset) = kv.Value;
            var n = Main.npc[kv.Key];
            // 手/头已经按招式状态推过了,这里只给真克眼(和查不到招式表的情况)补第 2 发
            if (!n.active || count >= MLBoltPerVolley || _mlStateCovered.Contains(kv.Key)) continue;
            for (int m = 1; m <= MLBoltPerVolley - count; m++)
            {
                long tf = (long)tick + MLBoltGap * m - now;
                if (tf < 1 || tf > Horizon || _tCount >= MaxThreats) continue;
                int k = _tCount;
                _tBoxed[k] = false;
                _tKind[k] = ThreatKind.MLBolt;
                _tC0[k] = n.Center + offset + n.velocity * tf;
                _tAuxI[k] = 0;
                _tBirth[k] = (int)tf;
                _tHalf[k] = new Vector2(4f, 4f);
                _tNpc[k] = -1;
                _tExact[k] = true;
                _tCount++;
            }
        }
    }

    void FillMLBolt(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        Vector2 o = _tC0[k];
        int tf = _tBirth[k];
        Vector2 at = _path[pathBase + Math.Min(tf, Horizon)];
        Vector2 vel = at - _path[pathBase + Math.Max(0, Math.Min(tf, Horizon) - 1)];
        // 原版从发射者中心瞄(状态预判时 _tC0 是中心),出生点再加瞳孔偏移;"看到一发推下一发"那条 _tC0 已经是出生点
        Vector2 aim = at + vel * 20f - o;
        Vector2 dir = aim.LengthSquared() > 1f ? Vector2.Normalize(aim) : Vector2.UnitY;
        if (_tAuxI[k] == 1) o += Terraria.Utils.Vector2FromElipse(dir, _tV0[k]);
        // 发射那帧弹幕自己也更新(extraUpdates 3 = 4 步 × 8px),帧末已经飞出 32px
        for (int t = 0; t < len; t++)
            dst[off + t] = o + dir * (MLBoltSpeedPx * Math.Max(0, t - tf + 1));
    }

    void AddBolt(Projectile pr, Vector2 ph)
    {
        if (_tCount >= MaxThreats) return;
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Bolt;
        _tC0[_tCount] = pr.Center;
        _tV0[_tCount] = pr.velocity;
        _tAuxI[_tCount] = pr.timeLeft;
        _tAuxF[_tCount] = pr.whoAmI % 6 / 6f;
        _tHalf[_tCount] = ph;
        _tCount++;
        if (pr.timeLeft < TStride - 1) _tLife[_tCount - 1] = Math.Max(1, pr.timeLeft);
    }

    void FillBolt(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        Vector2 c = _tC0[k], v = _tV0[k], half = _tHalf[k];
        int tl = _tAuxI[k];
        float phase = _tAuxF[k];
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            BoltStep(ref c, ref v, ref tl, phase, half, _path[pathBase + Math.Min(t - 1, Horizon)]);
            dst[off + t] = c;
        }
    }

    internal static void BoltStep(ref Vector2 c, ref Vector2 v, ref int tl, float phase, Vector2 half, Vector2 player)
    {
        if (tl > 140)
        {
            Vector2 tlPos = c - half;
            float cs = MathF.Cos(phase + tlPos.X / 320f + tlPos.Y / 160f);
            v *= 0.98f;
            v = v.RotatedBy(cs * MathHelper.TwoPi * 0.125f / 30f);
        }
        else if (tl > 30)
        {
            Vector2 to = player - c;
            float d = to.Length();
            Vector2 want = d > 0.001f ? to / d * 30f : v;
            float amt = MathHelper.Lerp(0.05f, 0.1f, Math.Clamp((tl - 140f) / (30f - 140f), 0f, 1f));
            v = Vector2.SmoothStep(v, want, amt);
        }
        c += v;
        tl--;
    }

    // 诊断:每 20 帧挑一发离人最近的七彩矢记下状态,10 帧后用这 10 帧里人的实际位置回放 BoltStep,
    // 和它真实的位置比,打 [bolt-err]。看模型准不准、小余量站不站得住
    struct BoltProbe { public int Slot, Ident, Tl; public Vector2 C, V, P0; public float Phase; public uint Tick; }
    BoltProbe _probe;
    bool _probeOn;
    readonly Vector2[] _probePlayer = new Vector2[16];

    internal void BoltProbeTick(Player p)
    {
        uint now = Main.GameUpdateCount;
        if (_probeOn)
        {
            int dt = (int)(now - _probe.Tick);
            if (dt >= 1 && dt <= 10) _probePlayer[dt - 1] = p.Center;
            var pr = Main.projectile[_probe.Slot];
            if (!pr.active || pr.identity != _probe.Ident || pr.type != ProjectileID.HallowBossRainbowStreak) { _probeOn = false; return; }
            if (dt < 10) return;
            Vector2 c = _probe.C, v = _probe.V;
            int tl = _probe.Tl;
            Vector2 lin = _probe.C + _probe.V * 10f;
            for (int t = 0; t < 10; t++) BoltStep(ref c, ref v, ref tl, _probe.Phase, new Vector2(15f, 15f), t == 0 ? _probe.P0 : _probePlayer[t - 1]);
            global::AiTerra.DiagLog.Write($"[bolt-err] 10帧 模型误差{(c - pr.Center).Length():0.0}px 直线外推误差{(lin - pr.Center).Length():0.0}px timeLeft{_probe.Tl} 速度{_probe.V.Length():0.0}");
            _probeOn = false;
            return;
        }
        if (now % 20 != 0) return;
        float best = float.MaxValue; int bi = -1;
        for (int j = 0; j < Main.maxProjectiles; j++)
        {
            var pr = Main.projectile[j];
            if (!pr.active || pr.type != ProjectileID.HallowBossRainbowStreak) continue;
            float d = Vector2.DistanceSquared(pr.Center, p.Center);
            if (d < best) { best = d; bi = j; }
        }
        if (bi < 0) return;
        var b = Main.projectile[bi];
        _probe = new BoltProbe { Slot = bi, Ident = b.identity, Tl = b.timeLeft, C = b.Center, V = b.velocity, P0 = p.Center, Phase = b.whoAmI % 6 / 6f, Tick = now };
        _probeOn = true;
    }

    // ── 【光之女皇本体】原版 AI_120_HallowBoss(IL 核对):ai0 是招式,ai1 是招式里的帧数 ──
    //   悬停招式:离"人中心 + 偏移"超过 40px 就 SimpleFlyMovement(朝那点 12px/帧,每帧每轴加减 0.5)。
    //     2:(−150,−250) 3:(150,−250) 4、11:(0,−350) 5、7:(0,−350) 6:(−80,−500) 且速度 ×0.3、加速 ×0.7
    //   冲刺 8(往左)/9(往右),dir = 8 ? −1 : 1:
    //     ai1 ≤ 40 飞到"人中心 + (−550·dir, 0)"(12px/帧、加速 1),第 40 帧速度 ×0.3;
    //     41~90 速度 Lerp 到 (50·dir, 0)、比例 0.05,第 90 帧 ×0.7;之后每帧 ×0.92,到 90+20−(二阶段15+专家5) 回 ai0=1
    //   别的招式(1 选招、10 换阶段、12、0 出场):按速度 ×0.95 慢下来近似
    readonly int[] _tAuxJ = new int[MaxThreats];

    void AddEmpress(NPC npc, Vector2 half)
    {
        if (_tCount >= MaxThreats) return;
        _tBoxed[_tCount] = false;
        _tKind[_tCount] = ThreatKind.Empress;
        _tC0[_tCount] = npc.Center;
        _tV0[_tCount] = npc.velocity;
        _tAuxI[_tCount] = (int)npc.ai[0];
        _tAuxF[_tCount] = npc.ai[1];
        bool phase2 = npc.ai[3] == 1f || npc.ai[3] == 3f;
        // 白天(ShouldEmpressBeEnraged)原版把"专家"那个局部变量强制成 true(IL V_16),冲刺收尾也按专家少 5 帧
        _tAuxJ[_tCount] = 90 + 20 - ((phase2 ? 15 : 0) + (Main.expertMode || NPC.ShouldEmpressBeEnraged() ? 5 : 0));
        _tHalf[_tCount++] = half;
    }

    static Vector2 SimpleFly(Vector2 v, Vector2 want, float acc)
    {
        if (v.X < want.X) { v.X += acc; if (v.X < 0f && want.X > 0f) v.X += acc; }
        else if (v.X > want.X) { v.X -= acc; if (v.X > 0f && want.X < 0f) v.X -= acc; }
        if (v.Y < want.Y) { v.Y += acc; if (v.Y < 0f && want.Y > 0f) v.Y += acc; }
        else if (v.Y > want.Y) { v.Y -= acc; if (v.Y > 0f && want.Y < 0f) v.Y -= acc; }
        return v;
    }

    static bool EmpressHover(int st, out Vector2 o)
    {
        switch (st)
        {
            case 2: o = new Vector2(-150f, -250f); return true;
            case 3: o = new Vector2(150f, -250f); return true;
            case 4: case 5: case 7: case 11: o = new Vector2(0f, -350f); return true;
            case 6: o = new Vector2(-80f, -500f); return true;
            default: o = Vector2.Zero; return false;
        }
    }

    void FillEmpress(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        Vector2 c = _tC0[k], v = _tV0[k];
        int st = _tAuxI[k], dashEnd = _tAuxJ[k];
        float a1 = _tAuxF[k];
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            Vector2 pl = _path[pathBase + Math.Min(t - 1, Horizon)];
            if (st == 8 || st == 9)
            {
                float dir = st == 8 ? -1f : 1f;
                if (a1 <= 40f)
                {
                    Vector2 to = pl + new Vector2(-550f * dir, 0f) - c;
                    float d = to.Length();
                    v = SimpleFly(v, d > 0.001f ? to / d * 12f : Vector2.Zero, 1f);
                    if (a1 == 40f) v *= 0.3f;
                }
                else if (a1 <= 90f)
                {
                    v = Vector2.Lerp(v, new Vector2(50f * dir, 0f), 0.05f);
                    if (a1 == 90f) v *= 0.7f;
                }
                else v *= 0.92f;
                a1 += 1f;
                if (a1 >= dashEnd) { st = 1; a1 = 0f; }
            }
            else if (EmpressHover(st, out Vector2 o))
            {
                Vector2 to = pl + o - c;
                float d = to.Length();
                if (d > 40f)
                    v = st == 6 ? SimpleFly(v, to / d * 12f * 0.3f, 0.5f * 0.7f) : SimpleFly(v, to / d * 12f, 0.5f);
            }
            else v *= 0.95f;
            c += v;
            dst[off + t] = c;
        }
    }

    // 按候选路径现推一条依赖玩家位置的威胁（瞄准第 t-1 tick 的玩家；超出 30 tick 瞄末端位置）
    void DynamicFill(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        if (_tKind[k] == ThreatKind.Arm) { FillArm(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Twin) { FillTwin(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Laser) { FillLaser(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Queen) { FillQueen(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Golem) { FillGolem(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Bolt) { FillBolt(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Empress) { FillEmpress(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.MLEye) { FillMLEye(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.MLBolt) { FillMLBolt(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.MLSphere) { FillMLSphere(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Skel) { FillSkel(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Eye) { FillEye(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.King) { FillKing(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Bee) { FillBee(k, pathBase, dst, off, len); return; }
        if (_tKind[k] == ThreatKind.Phase)
        {
            BossPrediction s = _tStart[k];
            dst[off] = s.Center;
            for (int t = 1; t < len; t++)
            {
                s = BossTracker.Step(s, _path[pathBase + Math.Min(t - 1, Horizon)], Tuning);
                dst[off + t] = s.Center;
            }
            return;
        }
        if (_tKind[k] == ThreatKind.Chase)
        {
            // 飞行怪：二维朝玩家加速，速度封顶 max(当前, ChaseMinSpeed)。地面怪：只水平追，高度不变（跳跃交给匀速分支）
            PlannerTuning T = Tuning;
            Vector2 cc = _tC0[k], vv = _tV0[k];
            bool fly = _tFly[k];
            // 封顶再和它最近跑过的最快速度比(NpcSpeed):转身、落地那几帧速度低,按当前速度算会以为追不上
            float top = UseTopSpeed ? (fly ? NpcSpeed.Fly(_tNpc[k]) : NpcSpeed.Ground(_tNpc[k])) : 0f;
            float cap = fly ? MathF.Max(MathF.Max(vv.Length(), T.ChaseMinSpeed), top)
                : MathF.Max(MathF.Max(MathF.Abs(vv.X), T.ChaseGroundSpeed), top);
            if (!fly) vv.Y = 0f;
            dst[off] = cc;
            for (int t = 1; t < len; t++)
            {
                Vector2 to = _path[pathBase + Math.Min(t - 1, Horizon)] - cc;
                if (fly)
                {
                    float d = to.Length();
                    if (d > 1f) vv += to * (T.ChaseAccel / d);
                    float sp = vv.Length();
                    if (sp > cap) vv *= cap / sp;
                }
                else
                {
                    vv.X += MathF.Sign(to.X) * T.ChaseGroundAccel;
                    vv.X = Math.Clamp(vv.X, -cap, cap);
                }
                cc += vv;
                dst[off + t] = cc;
            }
            return;
        }
        Vector2 c = _tC0[k], v = _tV0[k];
        float rate = Tuning.HomingTurnRate;
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            Vector2 to = _path[pathBase + Math.Min(t - 1, Horizon)] - c;
            if (v.LengthSquared() > 0.01f && to.LengthSquared() > 1f)
            {
                float turn = MathHelper.Clamp(MathHelper.WrapAngle(MathF.Atan2(to.Y, to.X) - MathF.Atan2(v.Y, v.X)),
                    -rate, rate);
                float cs = MathF.Cos(turn), sn = MathF.Sin(turn);
                v = new Vector2(v.X * cs - v.Y * sn, v.X * sn + v.Y * cs);
            }
            c += v;
            dst[off + t] = c;
        }
    }

    // ── 预测误差 → 余量 ───────────────────────────────────────────────────
    // 每 tick 给选中的动作开一条记录（玩家路径 + 焦点 boss 各分支），动作没换就每 tick 拿实际位置对账：
    //   相对位置误差 = min over 分支 |(预测boss - 预测玩家) - (实际boss - 实际玩家)|∞，按时距 1-5/6-10/…/26-30 分桶。
    //   余量 = 桶内 MarginQuantile 分位数（夹在 MarginMin..MarginMax），样本不够退回 BaseMargin + ErrorGrowthPerTick·t。
    //   时距 10 的样本顺便报给 PlanStats 的"预测@10tick"（玩家、boss 匀速、boss 最近分支）
    const int RecSlots = Horizon;
    const int ErrBuckets = 6;
    const int ErrCap = 256;
    readonly Vector2[] _recPlayer = new Vector2[RecSlots * Stride];
    readonly Vector2[] _recBoss = new Vector2[RecSlots * MaxFocusBranches * Stride];
    readonly int[] _recCand = new int[RecSlots];
    readonly int[] _recBranches = new int[RecSlots];
    readonly int[] _recNpc = new int[RecSlots];
    readonly ulong[] _recTick = new ulong[RecSlots];
    readonly bool[] _recAlive = new bool[RecSlots];
    int _recNext;
    readonly float[] _err = new float[ErrBuckets * ErrCap];
    readonly int[] _errN = new int[ErrBuckets];
    readonly int[] _errHead = new int[ErrBuckets];
    readonly float[] _errSort = new float[ErrCap];
    readonly float[] _margin = new float[TStride];
    readonly bool[] _marginMeasured = new bool[ErrBuckets];
    ulong _marginTick;

    public float MarginAt(int t) => _margin[Math.Clamp(t, 0, TStride - 1)];
    // 候选 i 第 t tick 的预测玩家中心（这 tick 推演过才有意义）
    public Vector2 PathAt(int i, int t) => _path[i * Stride + Math.Clamp(t, 0, Horizon)];

    public void TrackPrediction(Player p, NPC focus, int chosen)
    {
        ulong now = Main.GameUpdateCount;
        bool bossOk = focus != null && focus.active;
        Vector2 actualRel = bossOk ? focus.Center - p.Center : default;
        for (int slot = 0; slot < RecSlots; slot++)
        {
            if (!_recAlive[slot]) continue;
            ulong age = now - _recTick[slot];
            if (age >= 1 && age <= Horizon)
            {
                int k = (int)age;
                Vector2 predP = _recPlayer[slot * Stride + k];
                float errP = Vector2.Distance(p.Center, predP);
                float errB = -1f, errBest = -1f;
                if (bossOk && focus.whoAmI == _recNpc[slot] && _recBranches[slot] > 0)
                {
                    float rel = float.MaxValue;
                    errBest = float.MaxValue;
                    for (int br = 0; br < _recBranches[slot]; br++)
                    {
                        Vector2 predB = _recBoss[(slot * MaxFocusBranches + br) * Stride + k];
                        Vector2 e = predB - predP - actualRel;
                        rel = MathF.Min(rel, MathF.Max(MathF.Abs(e.X), MathF.Abs(e.Y)));
                        float d = Vector2.Distance(focus.Center, predB);
                        if (br == 0) errB = d;
                        errBest = MathF.Min(errBest, d);
                    }
                    AddError((k - 1) / 5, rel);
                }
                if (k == ProbeTicks) PlanStats.Prediction(errP, errB, errBest);
            }
            // 这条记录假设动作一直不变：现在换了，之后的时距就不算数了
            if (age >= Horizon || _recCand[slot] != chosen) _recAlive[slot] = false;
        }
        if (!_rolled[chosen]) return;
        int s = _recNext;
        _recNext = (_recNext + 1) % RecSlots;
        Array.Copy(_path, chosen * Stride, _recPlayer, s * Stride, Stride);
        int branches = _focusFirst >= 0 ? _focusBranches : 0;
        for (int br = 0; br < branches; br++)
        {
            int k = _focusFirst + br, off = (s * MaxFocusBranches + br) * Stride;
            if (_tKind[k] != ThreatKind.Linear) DynamicFill(k, chosen * Stride, _recBoss, off, Stride);
            else Array.Copy(_tPos, k * TStride, _recBoss, off, Stride);
        }
        _recBranches[s] = branches;
        _recNpc[s] = focus?.whoAmI ?? -1;
        _recTick[s] = now;
        _recCand[s] = chosen;
        _recAlive[s] = true;
    }

    void AddError(int bucket, float err)
    {
        if (bucket < 0 || bucket >= ErrBuckets) return;
        int b = bucket * ErrCap;
        _err[b + _errHead[bucket]] = err;
        _errHead[bucket] = (_errHead[bucket] + 1) % ErrCap;
        if (_errN[bucket] < ErrCap) _errN[bucket]++;
    }

    void RefreshMargins(bool force)
    {
        PlannerTuning T = Tuning;
        ulong now = Main.GameUpdateCount;
        if (!force && now - _marginTick < (ulong)Math.Max(1, T.MarginRefreshTicks)) return;
        _marginTick = now;
        Span<float> q = stackalloc float[ErrBuckets];
        for (int bk = 0; bk < ErrBuckets; bk++)
        {
            int n = _errN[bk];
            _marginMeasured[bk] = n >= T.MarginMinSamples;
            if (!_marginMeasured[bk]) continue;
            Array.Copy(_err, bk * ErrCap, _errSort, 0, n);
            Array.Sort(_errSort, 0, n);
            q[bk] = Math.Clamp(_errSort[Math.Min(n - 1, (int)(T.MarginQuantile * (n - 1) + 0.5f))], T.MarginMin, T.MarginMax);
        }
        for (int t = 0; t < TStride; t++)
        {
            int bk = Math.Clamp((t - 1) / 5, 0, ErrBuckets - 1);
            _margin[t] = _marginMeasured[bk]
                ? q[bk] + MathF.Max(0, t - Horizon) * T.ErrorGrowthPerTick
                : T.BaseMargin + T.ErrorGrowthPerTick * t;
        }
        var sb = new System.Text.StringBuilder("余量(px,实测/公式)");
        for (int bk = 0; bk < ErrBuckets; bk++)
            sb.Append($" {bk * 5 + 1}-{bk * 5 + 5}:{_margin[bk * 5 + 3]:0.0}{(_marginMeasured[bk] ? "实" : "式")}n{_errN[bk]}");
        PlanStats.MarginText = sb.ToString();
    }
}
