namespace AiTerra.JevariaCombat;

// 走位规划器的全部可调参数，单位写在后面。都是起步值，不是测过的原版常数（标"原版"的除外）。
// 实测校准：看 [plan] 窗口行里的"预测@10tick"误差和"余量"那一段，改这里的 Default 即可。
// 玩家地面/跳跃物理不在这里：走 PhysicsSimulator.Step，那套已逐条对过原版；这里只有它没覆盖的翅膀。
public struct PlannerTuning
{
    // ── 风险 ──
    public int SafeEarlyFrames;          // tick，首危在这之前 = tier 2
    public float BaseMargin;             // px，实测误差样本不够时的余量 = BaseMargin + ErrorGrowthPerTick × t
    public float ErrorGrowthPerTick;     // px/tick
    public float MarginQuantile;         // 0..1，用实测误差的这个分位数当余量
    public int MarginMinSamples;         // 一个时段攒够这么多样本才用实测
    public float MarginMin, MarginMax;   // px，实测余量的上下限
    public int MarginRefreshTicks;       // tick，多久重算一次分位数

    // ── utility = WC·C + WP·P + WE·E + WI·I + WPlat·Plat − WB·B − WS·S − WR·R ──
    public float WC, WP, WE, WI, WB, WS, WR;
    // Plat = 30 tick 里站在平台（tileSolidTop）上的帧占比：有落脚点 = 随时能跳/落/走，翅膀耗尽的空中最危险。
    // 只是同等安全时的偏好，tier 和净空在它前面（C 的权重是 4）
    public float WPlat;
    public bool PlatformScoreCountsGround; // true = 实心地面也算落脚点
    // 回平台：最近平台（左右各扫 ReturnScanTiles 格，先找脚下 ±ReturnSameLayerRows 行的同一层，
    // 没有再找 ±ReturnOtherLayerRows 行的上下层），缓存 ReturnCacheTicks tick 或人挪出 ReturnRescanTiles 格才重扫。
    //   utility += WReturn·接近度（30 tick 末离平台的水平距离，越近越接近 1）
    //            + WReturnToward·朝向（只在人此刻不在平台上时：这条候选比起点离平台近了多少 / ReturnGainScalePx，-1..1）
    public float WReturn, WReturnToward;
    // 【竖向快】(主播 11-10:"加一个算法来奖励高速下落以及快速提升高度,来奖励多用坐骑"):
    //   往上:utility += WVert·clamp((VertTicks 帧内升高 − UpFloorPx) / (UpFullPx − UpFloorPx), 0, 1)
    //   往下:utility += WVert·clamp((VertTicks 帧内下降 − DownFloorPx) / (DownFullPx − DownFloorPx), 0, 1)
    // 11-10 实测 30 帧:徒步静止下落 180px、黏鞍 360px(第二次干地碰撞);平地骑鞍起跳约 330px,徒步起跳约 89px 再接翅膀。
    // 徒步拿不到或只拿一点,骑鞍拿大半到满。只在同样安全的候选之间起作用(先比安全档)
    public float WVert, UpFloorPx, UpFullPx, DownFloorPx, DownFullPx;
    public int VertTicks;
    // 【11-10 晚 19:29 之后加的走位改动,开关】主播 11-10 20:3x:"猪鲨的战斗不太行,战斗直接回退到最好的版本"
    // (19:29 那版猪鲨连赢两场)。下面全部默认关 = 回到 19:29 的行为;WVert 默认 0 同理。要单独打开再测
    public bool TeleHookNoSlow;     // 失谐钩爪不按"挂上前就撞"(HookSlow)划掉
    public bool PinnedHookEscape;   // 被站着的敌怪压住、有无敌帧时用传送钩脱困(越过冷却、优先选)
    public bool TeleAnchorInBox;    // 有场地框时挂点在框外的传送钩不要
    public bool FishronZoneLock;    // 猪鲨暴怒范围(地表海洋区)出界的走法降到最差档
    public bool FallSafeNoCliff;    // 有翅膀或免摔落时不按摔落深度划悬崖
    public bool WaterBreaksFall;    // 往下找落点碰到水当接住
    public int ReturnScanTiles, ReturnSameLayerRows, ReturnOtherLayerRows, ReturnCacheTicks, ReturnRescanTiles;
    public float ReturnGainScalePx;

    // ── 战斗区域（防拉脱：世吞跑出腐化之地就脱战）──
    // 中心 = 战斗开始时玩家所在位置（BattleCenterTileX/Y ≥ 0 时用它覆盖）；只看【水平】离中心多远。
    // 半径：离不开群系的 boss（世吞、克脑）用 BattleRadiusCells，其它（克眼这种三层平台大场地）用 BattleRadiusCellsOpen。
    //   < BattleInnerFrac·R  不管
    //   BattleInnerFrac·R..R  utility −WArenaSoft·(进入软区的比例 0..1)
    //   > R                   −WArenaSoft − WArenaHard·min(3, 出界格数/8)，并且 +WArenaReturn·(这条候选往回拉了多少 / ReturnGainScalePx)
    //                         Dodge.Rule 也接管成"朝中心走"的偏好，回到 BattleInnerFrac·R 以内才放手
    // 全是 utility 项：只在同样安全的候选之间起作用，往回走会撞就照样先躲
    public int BattleRadiusCells, BattleRadiusCellsOpen;
    public int BattleCenterTileX, BattleCenterTileY;   // -1 = 取战斗起点
    public float BattleInnerFrac;
    public float WArenaSoft, WArenaHard, WArenaReturn;
    // ── 场地框（11-07 刷怪场/战斗平台，/arena_go 开）──
    // 中心 = 场地中层站位；框 = 左右 BoxHalfWCells、上下 BoxHalfHCells 格（整个 40×30）。
    // 【框里加分、框外不扣】（主播 11-07）：30 tick 末在框里 utility +WBoxSoft，出框后 BoxSoftPx 内线性降到 0，再往外 0。
    // 出框超过 BoxSoftPx、而且身边 10 格内没怪 8 格内没弹幕时 Dodge.Rule 接管"往中心走"，回到框里放手；打完人在框外走回中层。
    // 狩猎模式开着时只找框外再放宽 15 格以内的怪（Dodge.InSiteHuntArea）
    // 小怪也用（刷怪就是打小怪）；离中心 BoxArmCells 格以外不生效（人去别处了不往回拽）
    public int BoxHalfWCells, BoxHalfHCells, BoxArmCells;
    public float BoxSoftPx, WBoxSoft;
    // 翅膀留底:30 tick 末还在半空、飞行时间剩不到 WingReserveFrac 的候选 −WWingReserve·(差多少/WingReserveFrac)(11-07 毁灭者:翅膀飞空后在半空挨激光)
    public float WingReserveFrac, WWingReserve;
    // 场地框开着时站平台那一项乘 BoxPlatMul
    public float BoxPlatMul;
    // 【分层】(主播 11-07 骷髅王:"保持人物在平台 2-3 之间打架,有最大的钩爪空间"。层从下往上数,第 1 层 = 最底层;见 DodgePlanner.LayerScore):
    //   30 tick 末在第 2、3 层 +WStay;按下往下穿:最底层 −WDropBottom,第 2、3 层 0,第 4 层起每高一层多 +WDropUnit;
    //   平台堆里(不是最底层)按下换层,站平台那项按满分。原版平台 tileSolid,钩爪挂得上;顶层上面是空的,往上钩不到东西(第三场就死在顶层)。
    // 框往下一直延到最底层下面 FloorMarginCells 格(原来以中层为中心上下 15 格,最底层在框外)
    public float WStay, WDropUnit, WDropBottom, FloorMarginCells;
    // 往框中线走(只管横向):30 tick 里横向离框近了 GoalGainScalePx 满分 +WGoal,远了同样扣(DodgePlanner.GoalDist)
    public float WGoal, GoalGainScalePx;
    // 离喷火的魔焰眼远点(DodgePlanner.FlameSource):30 tick 里远了 FlameGainPx 满分 +WFlameAway;末端在 FlameSafePx 内 −WFlameNear×(1−距离/FlameSafePx)
    public float WFlameAway, FlameGainPx, WFlameNear, FlameSafePx;

    // ── 近战贴身（焦点是小怪、手上是近战武器；DodgePlanner.MeleeReachPx > 0 时生效）──
    //   utility −= WApproach·clamp((30 tick 末矩形间距 − 挥砍距离) / ApproachScalePx, 0, 1)
    //   焦点的净空 C 改用 MeleeClearanceScale 归一（64px 的话人会停在 4 格外挥空气）
    //   焦点只在前 MeleeFocusTicks 算危险：再往后挥砍的击退会把它打开，算它会撞 = 永远不敢靠近
    public float WApproach, ApproachScalePx, MeleeClearanceScale;
    public int MeleeFocusTicks;
    // ── 摔落 ──
    // 30 tick 末悬空、往下要掉的行数 > CliffRows(且比"不动"深 3 行以上)的候选直接划掉(PlanReject.Cliff)。
    // 原版不带护符摔 25 格起扣血,取 20 留余量;往下最多找 CliffScan 行落地点,找不到按 CliffScan 算
    public int CliffRows, CliffScan;
    // 【没开场地框时别掉出脚下这片地】(11-18 联机第四天:神圣地战斗平台2 打史莱姆皇后,没开场地框,两人都有翅膀 ——
    // FallSafeNoCliff 让"摔多深都不算悬崖",躲闪一路把人带出平台东边、掉进地下洞里,观众叫"钻狗洞")。
    // 人最近 EdgeMemoryTicks 内站过一片 ≥ EdgeSurfaceMinCells 格宽的地面/平台(行 = 那片地的行):候选 30 tick 末往下的落脚点
    // 比那片地深 EdgeDropRows 行以上(走出边缘、或从地上穿下去,下面是深洞)→ utility −WEdgeDrop×(0.5..1,越深越多,再深 20 行扣满)。
    // 只在同样安全的候选之间起作用(先比安全档),不会为它走进算到的危险。开着场地框时不用(框自己有最底层/出场地扣分)
    public int EdgeDropRows, EdgeSurfaceMinCells, EdgeMemoryTicks;
    public float WEdgeDrop;
    public float ClearanceScale;       // px，C = 最小净空 / 它
    public float PerpGainScale;          // px，P = 冲刺法向增益 / 它
    public float EndGapScale;            // px，E 的末端净空归一化
    public int HoldTicks;                // tick，换动作后至少维持这么久（两个都安全时）
    public float HoldMargin;             // utility 差不到这个就不换

    // ── 8 帧接续检查 ──
    public int TailTicks;                // tick，30 tick 末再往后看多少（≤ DodgePlanner.MaxTailTicks）
    public int TailChecks;               // 每 tick 最多对几个领先候选做接续检查

    // ── 翅膀（wiki 1.4.4：水平 32–36mph ≈ 6.25–7px/tick，上升 31mph ≈ 6px/tick）──
    public float WingRunSpeed;           // px/tick，空中带翅膀的水平速度上限（取它和装备 accRunSpeed 的大者）
    public float WingAirAccelScale;      // 空中带翅膀时弱加速段的倍率（地面是 0.2）
    public float WingAcceleration;       // px/tick²，飞行时朝 −WingRiseSpeed 逼近的速度（已含重力）
    public float WingRiseSpeed;          // px/tick，上升速度上限
    public float GlideFallSpeed;         // px/tick，飞行时间耗尽后按住跳的下落速度上限
    public bool HookRestoresWingTime;    // 钩爪挂住时飞行时间回满

    // ── 钩爪 ──
    public float HookPullSpeed;          // px/tick，原版普通钩爪 11
    public float DefaultHookFlySpeed;    // px/tick，读不到钩爪物品射速时用
    public int HookSafetyLeadTicks;      // tick，首危 ≤ 挂住 tick + 它 = 来不及，整条剔除
    public int HookCacheTicks;           // tick，挂点缓存寿命
    public int HookFailBanTicks;         // tick，执行层拒绝后禁用钩爪类候选
    public float RisingSpeed;            // px/tick，上升比这快时执行层不打向上钩爪（= GameMovement.MountEntrySpeed）

    // ── 威胁 ──
    public float NpcRangePx, ProjectileRangePx;
    public float ChargeSpeedPx;          // px/tick，boss 比这快并朝我来 = 冲刺通道（P 项）
    public float HomingTurnRate;         // rad/tick，非焦点 boss 的有界转向分支
    // 小怪（克苏鲁之仆、地上的僵尸…）除了匀速，再加一条"追人"分支：每 tick 朝【这条候选】的玩家位置加速
    public float ChaseRangePx;           // px，这么近的非 boss 敌怪才加追人分支
    public float ChaseAccel;             // px/tick²，飞行怪二维追
    public float ChaseMinSpeed;          // px/tick，飞行怪追人速度上限 = max(当前速度, 它)
    public float ChaseGroundAccel;       // px/tick²，地面怪只在水平方向追
    public float ChaseGroundSpeed;       // px/tick，地面怪水平速度上限 = max(当前水平速度, 它)

    // ── BossTracker：冲刺相位估计 ──
    public float InitialDashSpeed;       // px/tick，没观测到冲刺前的冲刺速度先验
    public int InitialDashTicks;         // tick，冲刺时长先验（按血量三档分别学习）
    public int BossTurnTicks, BossIdleTicks; // tick，转向/空闲时长先验
    public float BossTurnSpeed;          // px/tick，转向段速度先验（观测到后用实测均值）
    public float BossIdleSpeed;          // px/tick
    public float BossTurnAcceleration;   // px/tick²
    public float BossMaxTurnRate;        // rad/tick
    public float DashEnterSpeedFraction; // 速度 ≥ 学到的冲刺速度 × 它 才算冲刺证据
    public float DashExitSpeedFraction;  // 冲刺中速度掉到最近冲刺速度 × 它 = 冲刺结束证据
    public float DashHeadingThreshold;   // rad/tick，冲刺要求朝向基本不变
    public float TurnHeadingThreshold;   // rad/tick，超过 = 在转向
    public float DashSpeedChangeThreshold; // px/tick²
    public int DashConfirmTicks, TurnConfirmTicks;
    public int BranchShiftTicks;         // tick，提前/延后分支相对正常分支的相位偏移（3 或 4）

    // ── Jev 偏好 ──
    public int IntentTtlTicks;           // tick，超过这个年龄权重 = 0
    public float IntentDecayTicks;       // tick，权重 = exp(−age / 它)

    public static PlannerTuning Default => new()
    {
        SafeEarlyFrames = 12,
        BaseMargin = 8f, ErrorGrowthPerTick = 0.5f,
        MarginQuantile = 0.9f, MarginMinSamples = 40, MarginMin = 4f, MarginMax = 48f, MarginRefreshTicks = 30,

        WC = 4f, WP = 2f, WE = 1f, WI = 0.5f, WB = 1f, WS = 0.3f, WR = 0.2f,
        WPlat = 0.8f, PlatformScoreCountsGround = false,
        WReturn = 0.5f, WReturnToward = 1f,
        // 悬崖两条是主播点名要的规则修正(11-10 晚回退后柱子顶上又只会上下),默认开;其余回退项默认关
        FallSafeNoCliff = true, WaterBreaksFall = true,
        // 猪鲨暴怒范围 11-20 重新默认开(BUGS 2 猪鲨漂出海洋狂暴):余量带改成扣分,不再整带划最差档,见 DodgePlanner
        FishronZoneLock = true,
        WVert = 0f, UpFloorPx = 120f, UpFullPx = 300f, DownFloorPx = 200f, DownFullPx = 420f, VertTicks = 30,
        ReturnScanTiles = 40, ReturnSameLayerRows = 3, ReturnOtherLayerRows = 15,
        ReturnCacheTicks = 15, ReturnRescanTiles = 5, ReturnGainScalePx = 128f,
        BattleRadiusCells = 60, BattleRadiusCellsOpen = 150,
        BattleCenterTileX = -1, BattleCenterTileY = -1,
        BattleInnerFrac = 0.7f, WArenaSoft = 1f, WArenaHard = 1f, WArenaReturn = 1.5f,
        BoxHalfWCells = 20, BoxHalfHCells = 15, BoxArmCells = 120, BoxSoftPx = 4 * 16f, WBoxSoft = 1.5f, BoxPlatMul = 2f,
        WingReserveFrac = 0.35f, WWingReserve = 1.5f,
        WStay = 2.5f, WDropUnit = 1f, WDropBottom = 3f, FloorMarginCells = 3f, WGoal = 2.5f, GoalGainScalePx = 10 * 16f,
        WFlameAway = 4f, FlameGainPx = 10 * 16f, WFlameNear = 3f, FlameSafePx = 26 * 16f,
        WApproach = 3f, ApproachScalePx = 20 * 16f, MeleeClearanceScale = 16f, MeleeFocusTicks = 10,
        CliffRows = 20, CliffScan = 60,
        EdgeDropRows = 10, EdgeSurfaceMinCells = 8, EdgeMemoryTicks = 600, WEdgeDrop = 3f,
        ClearanceScale = 64f, PerpGainScale = 64f, EndGapScale = 128f,
        HoldTicks = 6, HoldMargin = 0.25f,

        TailTicks = 30, TailChecks = 6,

        WingRunSpeed = 6.25f, WingAirAccelScale = 0.4f,
        WingAcceleration = 0.65f, WingRiseSpeed = 6f, GlideFallSpeed = 1f,
        HookRestoresWingTime = true,

        HookPullSpeed = 11f, DefaultHookFlySpeed = 12f, HookSafetyLeadTicks = 1,
        HookCacheTicks = 6, HookFailBanTicks = 10, RisingSpeed = 4f,

        NpcRangePx = 60 * 16f, ProjectileRangePx = 50 * 16f,
        ChargeSpeedPx = 4f, HomingTurnRate = 0.05f,
        ChaseRangePx = 40 * 16f, ChaseAccel = 0.2f, ChaseMinSpeed = 4f,
        ChaseGroundAccel = 0.1f, ChaseGroundSpeed = 2f,

        InitialDashSpeed = 6.8f, InitialDashTicks = 30,
        BossTurnTicks = 12, BossIdleTicks = 12,
        BossTurnSpeed = 2.3f, BossIdleSpeed = 1.5f,
        BossTurnAcceleration = 0.35f, BossMaxTurnRate = 0.10f,
        DashEnterSpeedFraction = 0.75f, DashExitSpeedFraction = 0.80f,
        DashHeadingThreshold = 0.05f, TurnHeadingThreshold = 0.10f,
        DashSpeedChangeThreshold = 0.35f,
        DashConfirmTicks = 2, TurnConfirmTicks = 2, BranchShiftTicks = 4,

        IntentTtlTicks = 45, IntentDecayTicks = 30f,
    };
}
