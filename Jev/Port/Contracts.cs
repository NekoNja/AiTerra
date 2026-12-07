using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using ProbabilityTable = System.Collections.Generic.IReadOnlyDictionary<string,
    System.Collections.Generic.IReadOnlyDictionary<string, float>>;

namespace AiTerra.JevariaCombat;

// 走位这一层各部分之间传的数据。成员名、类型、顺序、默认值都被调用方按名字用着
// (with 表达式、日志里的枚举名、PlanStats 按枚举序号计数),只能换写法不能改形状。
// 记录都写成"构造函数 + init 属性 + Deconstruct",属性声明顺序就是构造参数顺序(ToString/相等比较按它走)

// ───────── 枚举(数值写死:GameMovement 按方向序号查表,幅度之间有 >= 比较) ─────────

public enum DodgeDirection
{
    Up = 0,
    UpRight = 1,
    Right = 2,
    DownRight = 3,
    Down = 4,
    DownLeft = 5,
    Left = 6,
    UpLeft = 7,
    Stay = 8,
}

// 横向:Small=走、Medium=钩爪;竖向:Small=跳、Medium=钩爪/翅膀、Large=骑鞍
public enum Magnitude
{
    None = 0,
    Small = 1,
    Medium = 2,
    Large = 3,
}

// ───────── 意图 ─────────

// 一次走位意图。Dash 位在执行层表示"空中悬停"
public readonly record struct DodgeIntent
{
    public DodgeIntent(DodgeDirection direction, Magnitude horizontalSize, Magnitude verticalSize, bool dash) =>
        (Direction, HorizontalSize, VerticalSize, Dash) = (direction, horizontalSize, verticalSize, dash);

    public DodgeDirection Direction { get; init; }
    public Magnitude HorizontalSize { get; init; }
    public Magnitude VerticalSize { get; init; }
    public bool Dash { get; init; }

    public void Deconstruct(out DodgeDirection direction, out Magnitude horizontalSize, out Magnitude verticalSize, out bool dash) =>
        (direction, horizontalSize, verticalSize, dash) = (Direction, HorizontalSize, VerticalSize, Dash);

    // 原地不动:两维都是 None
    public static DodgeIntent Idle => default(DodgeIntent) with { Direction = DodgeDirection.Stay };

    // 方向和幅度要对得上:有横分量就得有横向幅度(只能是走或钩),有竖分量就得有竖向幅度,没有的那一维必须是 None
    public bool Valid
    {
        get
        {
            // 越界的枚举值按斜向(两维都要有幅度)算
            var (x, y) = Direction >= DodgeDirection.Up && Direction <= DodgeDirection.Stay
                ? GameMovement.Components(Direction) : (1, 1);
            bool sideOk = x == 0
                ? HorizontalSize == Magnitude.None
                : HorizontalSize == Magnitude.Small || HorizontalSize == Magnitude.Medium;
            bool riseOk = y == 0
                ? VerticalSize == Magnitude.None
                : VerticalSize != Magnitude.None;
            return sideOk && riseOk;
        }
    }
}

// 规划器给的单个候选:意图 + 挂点离人几格 + 钩爪挂点(不用钩爪就是 null)
public readonly record struct DodgeOption
{
    public DodgeOption(DodgeIntent intent, float? hookDistanceCells, Vector2? hookTarget = null) =>
        (Intent, HookDistanceCells, HookTarget) = (intent, hookDistanceCells, hookTarget);

    public DodgeIntent Intent { get; init; }
    public float? HookDistanceCells { get; init; }
    public Vector2? HookTarget { get; init; }

    public void Deconstruct(out DodgeIntent intent, out float? hookDistanceCells, out Vector2? hookTarget) =>
        (intent, hookDistanceCells, hookTarget) = (Intent, HookDistanceCells, HookTarget);
}

// ───────── 回执 ─────────

// 执行层收下没有。钩爪打不出去不再偷偷降成 Small,而是带原因退回,上层在剩下的候选里重选
public enum ApplyResult
{
    Accepted = 0,
    Cooldown = 1,
    InvalidAnchor = 2,
    OutOfRange = 3,
}

// Requested = 上层要的,Applied = 这一帧实际按下去的
public readonly record struct ActionResult
{
    public ActionResult(DodgeIntent requested, DodgeIntent applied, string reason, ApplyResult status = ApplyResult.Accepted) =>
        (Requested, Applied, Reason, Status) = (requested, applied, reason, status);

    public DodgeIntent Requested { get; init; }
    public DodgeIntent Applied { get; init; }
    public string Reason { get; init; }
    public ApplyResult Status { get; init; }

    public void Deconstruct(out DodgeIntent requested, out DodgeIntent applied, out string reason, out ApplyResult status) =>
        (requested, applied, reason, status) = (Requested, Applied, Reason, Status);
}

public interface IMovementDriver
{
    // 松开所有键、收钩、下自己骑的鞍
    void Release(Player player);

    ActionResult Apply(Player player, DodgeIntent intent,
        CombatSnapshot snapshot);
}

// ───────── 感知 ─────────

// 碰撞箱四边到最近障碍(或地图边)的 px 距离
public readonly record struct BoundaryDistances
{
    public BoundaryDistances(float left, float right, float up, float down) =>
        (Left, Right, Up, Down) = (left, right, up, down);

    public float Left { get; init; }
    public float Right { get; init; }
    public float Up { get; init; }
    public float Down { get; init; }

    public void Deconstruct(out float left, out float right, out float up, out float down) =>
        (left, right, up, down) = (Left, Right, Up, Down);
}

// 场上一个会动的东西(玩家/boss/部件/弹幕)。Size 是宽高 px,弹幕的 Velocity 已乘过 extraUpdates+1
public readonly record struct CombatEntity
{
    public CombatEntity(int id, string name, Vector2 center, Vector2 velocity, Vector2 size, int damage) =>
        (Id, Name, Center, Velocity, Size, Damage) = (id, name, center, velocity, size, damage);

    public int Id { get; init; }
    public string Name { get; init; }
    public Vector2 Center { get; init; }
    public Vector2 Velocity { get; init; }
    public Vector2 Size { get; init; }
    public int Damage { get; init; }

    public void Deconstruct(out int id, out string name, out Vector2 center, out Vector2 velocity, out Vector2 size, out int damage) =>
        (id, name, center, velocity, size, damage) = (Id, Name, Center, Velocity, Size, Damage);
}

// boss / 部件的速度(格/秒):当前值和近一秒最快值,外加血量
public readonly record struct BossMotion
{
    public BossMotion(int id, float bossSpeedCellsPerSecond, float bossFastestInTheLastSecond, int health, int maxHealth) =>
        (Id, BossSpeedCellsPerSecond, BossFastestInTheLastSecond, Health, MaxHealth) =
        (id, bossSpeedCellsPerSecond, bossFastestInTheLastSecond, health, maxHealth);

    public int Id { get; init; }
    public float BossSpeedCellsPerSecond { get; init; }
    public float BossFastestInTheLastSecond { get; init; }
    public int Health { get; init; }
    public int MaxHealth { get; init; }

    public void Deconstruct(out int id, out float bossSpeedCellsPerSecond, out float bossFastestInTheLastSecond, out int health, out int maxHealth) =>
        (id, bossSpeedCellsPerSecond, bossFastestInTheLastSecond, health, maxHealth) =
        (Id, BossSpeedCellsPerSecond, BossFastestInTheLastSecond, Health, MaxHealth);
}

// 一帧的全部感知(GameSensor 拍、DodgePlanner 读)
public sealed record CombatSnapshot
{
    public CombatSnapshot(ulong sequence, ulong tick, CombatEntity player, int health, int maxHealth,
        bool losingHealthOverTime, CombatEntity boss, IReadOnlyList<CombatEntity> bosses,
        IReadOnlyList<BossMotion> bossMotion, IReadOnlyList<CombatEntity> parts, IReadOnlyList<CombatEntity> projectiles,
        BoundaryDistances solidDistances, BoundaryDistances worldDistances, float platformDistanceBelow,
        bool canDash, bool canDoubleJump, bool canFly, bool hasHook, bool hasMount,
        float shotSpeed, int shotProjectileType, string weaponName,
        IReadOnlyList<DodgeOption> availableActions, DodgeIntent previousIntent, long previousDurationMs)
    {
        (Sequence, Tick, Player, Health, MaxHealth, LosingHealthOverTime) =
            (sequence, tick, player, health, maxHealth, losingHealthOverTime);
        (Boss, Bosses, BossMotion, Parts, Projectiles) = (boss, bosses, bossMotion, parts, projectiles);
        (SolidDistances, WorldDistances, PlatformDistanceBelow) = (solidDistances, worldDistances, platformDistanceBelow);
        (CanDash, CanDoubleJump, CanFly, HasHook, HasMount) = (canDash, canDoubleJump, canFly, hasHook, hasMount);
        (ShotSpeed, ShotProjectileType, WeaponName) = (shotSpeed, shotProjectileType, weaponName);
        (AvailableActions, PreviousIntent, PreviousDurationMs) = (availableActions, previousIntent, previousDurationMs);
    }

    // 规划帧序号、游戏帧
    public ulong Sequence { get; init; }
    public ulong Tick { get; init; }

    // 自己:实体、血量、是否在持续掉血
    public CombatEntity Player { get; init; }
    public int Health { get; init; }
    public int MaxHealth { get; init; }
    public bool LosingHealthOverTime { get; init; }

    // 主目标、全部 boss、各自速度、部件、敌方弹幕
    public CombatEntity Boss { get; init; }
    public IReadOnlyList<CombatEntity> Bosses { get; init; }
    public IReadOnlyList<BossMotion> BossMotion { get; init; }
    public IReadOnlyList<CombatEntity> Parts { get; init; }
    public IReadOnlyList<CombatEntity> Projectiles { get; init; }

    // 地形:四向墙距、四向地图边距、脚下平台
    public BoundaryDistances SolidDistances { get; init; }
    public BoundaryDistances WorldDistances { get; init; }
    public float PlatformDistanceBelow { get; init; }

    // 机动能力
    public bool CanDash { get; init; }
    public bool CanDoubleJump { get; init; }
    public bool CanFly { get; init; }
    public bool HasHook { get; init; }
    public bool HasMount { get; init; }

    // 手上武器
    public float ShotSpeed { get; init; }
    public int ShotProjectileType { get; init; }
    public string WeaponName { get; init; }

    // 候选动作表、上一个意图和它持续了多久
    public IReadOnlyList<DodgeOption> AvailableActions { get; init; }
    public DodgeIntent PreviousIntent { get; init; }
    public long PreviousDurationMs { get; init; }

    // 坐骑栏里的竖向坐骑(没有就是 MountID.None = -1)
    public int MountType { get; init; } = MountID.None;
    // 地形预留倍率,PvP 时缩小
    public float MovementReserveScale { get; init; } = 1.0f;

    public void Deconstruct(out ulong sequence, out ulong tick, out CombatEntity player, out int health, out int maxHealth,
        out bool losingHealthOverTime, out CombatEntity boss, out IReadOnlyList<CombatEntity> bosses,
        out IReadOnlyList<BossMotion> bossMotion, out IReadOnlyList<CombatEntity> parts, out IReadOnlyList<CombatEntity> projectiles,
        out BoundaryDistances solidDistances, out BoundaryDistances worldDistances, out float platformDistanceBelow,
        out bool canDash, out bool canDoubleJump, out bool canFly, out bool hasHook, out bool hasMount,
        out float shotSpeed, out int shotProjectileType, out string weaponName,
        out IReadOnlyList<DodgeOption> availableActions, out DodgeIntent previousIntent, out long previousDurationMs)
    {
        (sequence, tick, player, health, maxHealth, losingHealthOverTime) =
            (Sequence, Tick, Player, Health, MaxHealth, LosingHealthOverTime);
        (boss, bosses, bossMotion, parts, projectiles) = (Boss, Bosses, BossMotion, Parts, Projectiles);
        (solidDistances, worldDistances, platformDistanceBelow) = (SolidDistances, WorldDistances, PlatformDistanceBelow);
        (canDash, canDoubleJump, canFly, hasHook, hasMount) = (CanDash, CanDoubleJump, CanFly, HasHook, HasMount);
        (shotSpeed, shotProjectileType, weaponName) = (ShotSpeed, ShotProjectileType, WeaponName);
        (availableActions, previousIntent, previousDurationMs) = (AvailableActions, PreviousIntent, PreviousDurationMs);
    }
}

public interface ICombatSensor
{
    // 拍一张快照;没有目标返回 null
    CombatSnapshot? Capture(Player player, ulong sequence,
        DodgeIntent previous, long previousDurationMs);

    // 每帧调用,记 boss 速度;场上有 boss 返回 true
    bool Observe(Player player);
}

// ───────── 决策(给可插拔的大脑/攻击层用) ─────────

// 大脑给的决定:选中的意图、各维度的概率表、置信度、耗时、对应哪一帧快照
public sealed record DodgeDecision(DodgeIntent Intent, ProbabilityTable Probabilities,
    float Confidence, long LatencyMs, ulong Sequence);

public interface IDodgeBrain
{
    Task<DodgeDecision> DecideAsync(CombatSnapshot snapshot,
        CancellationToken cancellationToken);
}

public interface IAttackDriver
{
    void Release(Player player);

    int? SelectFirstWeapon(Player player);

    void RestoreWeapon(Player player);

    bool TryAttack(Player player, CombatSnapshot snapshot,
        out Vector2 target);
}
