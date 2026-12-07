using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra.JevariaCombat;

// 走位执行层:把规划器选好的 DodgeIntent 翻成这一帧的按键(左右上下/跳/钩爪)和坐骑操作。
// 分四块:坐骑(鞍)、地形预留、候选动作表、钩爪(瞄准/挂点/射程)。Apply 按固定顺序一步步改按键,顺序本身就是规格
public sealed class GameMovement : IMovementDriver
{
    // ───────────── 坐骑 ─────────────

    // 往上钩爪的门槛:上升已经快过这个速度(px/帧)就不再打向上的钩
    private const float MountEntrySpeed = 4f;
    // 诊断开关:开着时骑鞍的每一帧都记速度,用来核对规划器里的鞍物理
    public static bool MountTrace = false;

    // 竖向大动作(UpLarge 骑鞍起跳 / DownLarge 骑鞍砸地)只认坐骑栏 miscEquips[3](主播 11-10 说有史莱姆坐骑能快速上下)。
    // 鞍在背包里就换进坐骑栏;2 秒查一次,身上没有就 30 秒提醒一次
    private static uint _saddleCheckTick, _saddleWarnTick;

    public static void EnsureVerticalMount(Player player)
    {
        if (player == null) return;
        uint now = Main.GameUpdateCount;
        if (now - _saddleCheckTick < 120) return;
        _saddleCheckTick = now;
        if (player.mount.Active || EquippedVerticalMount(player) != MountID.None) return;

        int slot = FindSaddleSlot(player);
        if (slot >= 0)
        {
            string before = SlotLabel(player.miscEquips[3]);
            Item saddle = player.inventory[slot];
            player.inventory[slot] = player.miscEquips[3];
            player.miscEquips[3] = saddle;
            global::AiTerra.DiagLog.Write($"[dodge] 坐骑栏原来是 {before},把背包第 {slot} 格的 {player.miscEquips[3].Name} 换进坐骑栏(竖向躲避要用)");
            return;
        }
        if (_saddleWarnTick != 0 && now - _saddleWarnTick <= 1800) return;
        _saddleWarnTick = now;
        global::AiTerra.DiagLog.Write($"[dodge] 没有史莱姆坐骑:坐骑栏是 {SlotLabel(player.miscEquips[3])},背包里也没有黏鞍/明胶鞍,竖向大动作只能用翅膀和钩爪");
    }

    private static string SlotLabel(Item item) => item.IsAir ? "空的" : item.Name;

    // 背包前 50 格里第一副黏鞍/明胶鞍
    private static int FindSaddleSlot(Player player)
    {
        int limit = Math.Min(50, player.inventory.Length);
        for (int i = 0; i < limit; i++)
        {
            Item it = player.inventory[i];
            if (it != null && !it.IsAir && SaddleMount(it.type) != MountID.None) return i;
        }
        return -1;
    }

    private static int SaddleMount(int itemType) => itemType switch
    {
        ItemID.SlimySaddle => MountID.Slime,
        ItemID.QueenSlimeMountSaddle => MountID.QueenSlime,
        _ => MountID.None
    };

    public static int EquippedVerticalMount(Player player) => SaddleMount(player.miscEquips[3].type);

    // 坐骑栏或背包(58 格)里带着这件物品没有
    private static bool Carries(Player player, int itemType)
    {
        if (player.miscEquips[3].type == itemType) return true;
        int limit = Math.Min(58, player.inventory.Length);
        for (int i = 0; i < limit; i++)
            if (player.inventory[i]?.type == itemType) return true;
        return false;
    }

    // 上下各挑各的坐骑(11-18):走位直接 SetMount,不要求在坐骑栏。
    // 往上:羽翼史莱姆(明胶后座,骑着还能接着升/悬停/滑落)优先;
    // 往下:羽翼史莱姆按住下就是普通重力快落,跟黏鞍一样快还免摔,所以也优先它,没有才黏鞍
    // (以前只认坐骑栏那一个,双子测试换成明胶后座后没了下砸,挨打 11→20 次)
    public static int UpMountType(Player p) =>
        Carries(p, ItemID.QueenSlimeMountSaddle) ? MountID.QueenSlime : EquippedVerticalMount(p);

    public static int DownMountType(Player p)
    {
        if (Carries(p, ItemID.QueenSlimeMountSaddle)) return MountID.QueenSlime;
        if (Carries(p, ItemID.SlimySaddle)) return MountID.Slime;
        return EquippedVerticalMount(p);
    }

    // ───────────── 地形预留 ─────────────

    // 离墙/顶/地多少格以内就不往那边走。早先是 35/18/4 格,站在三层平台中间四面都算"马上撞",
    // 结果 250 次里 155 次原地 Stay 挨撞(10-28)。人宽 20px:横向留 2 格够转身,上方留 3 格够起跳
    public const int HorizontalReserveCells = 2;
    public const int UpperReserveCells = 3;
    public const int LowerReserveCells = 2;

    private const float EdgeMarginPx = GameSensor.WorldEdgeCells * 16f;

    // 横向:按刹车距离(|vx|·60·1.2)算,夹在 2~4 格之间。不封顶时常年 12~15 格,
    // 钩爪候选全被判挡住、只剩小步横移,60 秒被打 42 次(10-28)
    private static float HorizontalReserve(int horizontal, Vector2 velocity, float reserveScale)
    {
        float brake = Math.Abs(velocity.X) * 60f * 1.2f;
        return Math.Clamp(brake, HorizontalReserveCells * 16f, 4f * 16f) * reserveScale;
    }

    // 上方:原来另加 5 格,平台层距只有 6 格,往上的候选全没了。现在固定 3 格;
    // 速度项被 3 格封顶吃掉,只有速度是 NaN 时才会把结果带成 NaN(照旧保留)
    private static float UpperReserve(Vector2 velocity, float reserveScale)
    {
        float rise = Math.Max(0f, -velocity.Y) * 60f * 0.6f;
        return (float.IsNaN(rise) ? rise : UpperReserveCells * 16f) * reserveScale;
    }

    private static float LowerReserve(float reserveScale) => LowerReserveCells * 16f * reserveScale;

    // 地图边:下方用不缩放的 (2+40) 格,其余方向是"预留 + 40 格"
    private const float LowerEdgeLimit = (LowerReserveCells + GameSensor.WorldEdgeCells) * 16f;

    public static bool Blocked(int horizontal, int vertical, BoundaryDistances solid,
        BoundaryDistances world, Vector2 velocity, float reserveScale = 1f)
    {
        if (horizontal != 0)
        {
            float need = HorizontalReserve(horizontal, velocity, reserveScale);
            float wall = horizontal < 0 ? solid.Left : solid.Right;
            float edge = horizontal < 0 ? world.Left : world.Right;
            if (wall <= need || edge <= need + EdgeMarginPx) return true;
        }
        if (vertical < 0)
        {
            float need = UpperReserve(velocity, reserveScale);
            return solid.Up <= need || world.Up <= need + EdgeMarginPx;
        }
        if (vertical > 0)
            return solid.Down <= LowerReserve(reserveScale) || world.Down <= LowerEdgeLimit;
        return false;
    }

    // 说清楚是哪一侧、被墙还是被地图边拦的(和 Blocked 同一套数)。只报整格,免得小数抖动刷屏
    public static string BlockedWhy(int horizontal, int vertical, BoundaryDistances solid,
        BoundaryDistances world, Vector2 velocity, float reserveScale = 1f)
    {
        float need, wall, edge;
        if (horizontal != 0)
        {
            need = HorizontalReserve(horizontal, velocity, reserveScale);
            wall = horizontal < 0 ? solid.Left : solid.Right;
            edge = horizontal < 0 ? world.Left : world.Right;
        }
        else if (vertical < 0)
        {
            need = UpperReserve(velocity, reserveScale);
            wall = solid.Up;
            edge = world.Up;
        }
        else
        {
            need = LowerReserve(reserveScale);
            wall = solid.Down;
            edge = world.Down;
        }
        if (wall <= need)
            return $"(墙{(int)(wall / 16f)}格<=留{(int)Math.Ceiling(need / 16f)}格 scale={reserveScale:0.##})";
        float edgeNeed = horizontal == 0 && vertical > 0 ? LowerEdgeLimit : need + EdgeMarginPx;
        return $"(地图边{(int)(edge / 16f)}格<={(int)Math.Ceiling(edgeNeed / 16f)}格)";
    }

    // ───────────── 候选动作表 ─────────────

    // 横 {不动, 左小, 左钩, 右小, 右钩} × 竖 {不动, 上小, 上钩, 上鞍, 下小, 下鞍},外层横、内层竖;
    // 两个都不动的那格由开头的 Idle 代替。表的顺序就是候选顺序,规划器按下标用
    private static readonly (int X, Magnitude Size)[] SideMoves =
    {
        (0, Magnitude.None), (-1, Magnitude.Small), (-1, Magnitude.Medium), (1, Magnitude.Small), (1, Magnitude.Medium)
    };
    private static readonly (int Y, Magnitude Size)[] RiseMoves =
    {
        (0, Magnitude.None), (-1, Magnitude.Small), (-1, Magnitude.Medium), (-1, Magnitude.Large),
        (1, Magnitude.Small), (1, Magnitude.Large)
    };

    public static IReadOnlyList<DodgeOption> AvailableActions(Player player,
        BoundaryDistances solid, BoundaryDistances world, bool hasHook, bool hasMount, float reserveScale = 1f)
    {
        var list = new List<DodgeOption> { new(DodgeIntent.Idle, null) };
        // 挂点只和(横符号, 竖符号, 是否贴水平扇形)有关,同一组只找一次
        var anchors = new Vector2?[18];
        var looked = new bool[18];

        foreach (var side in SideMoves)
        {
            foreach (var rise in RiseMoves)
            {
                if ((side.X | rise.Y) == 0) continue;
                if (Blocked(side.X, rise.Y, solid, world, player.velocity, reserveScale)) continue;

                bool sideHook = side.Size == Magnitude.Medium;
                bool upHook = rise.Y < 0 && rise.Size >= Magnitude.Medium;
                bool saddle = rise.Size == Magnitude.Large;
                bool saddleUp = saddle && rise.Y < 0;
                if (saddle && !hasMount) continue;
                if (saddle && rise.Y > 0 && sideHook) continue;

                Vector2? anchor = null;
                if (sideHook || upHook)
                {
                    int hx = sideHook ? side.X : 0, hy = upHook ? rise.Y : 0;
                    bool flat = sideHook && !upHook;
                    int key = (hx + 1) * 6 + (hy + 1) * 2 + (flat ? 1 : 0);
                    if (!looked[key])
                    {
                        looked[key] = true;
                        if (hasHook && TryHookPoint(player, hx, hy, flat, out Vector2 found)) anchors[key] = found;
                    }
                    anchor = anchors[key];
                    // 没挂点:向上鞍还能退成起跳,其它钩爪候选直接不要
                    if (anchor is null && (sideHook || !saddleUp)) continue;
                }

                float? cells = anchor is Vector2 at ? Vector2.Distance(player.Center, at) / 16f : null;
                list.Add(new DodgeOption(new DodgeIntent(Compose(side.X, rise.Y), side.Size, rise.Size, false), cells, anchor));
            }
        }
        return list;
    }

    // ───────────── 钩爪状态 ─────────────

    // 钩爪一轮:发出 → 飞行 → 挂上 → 拉 → 松。挂上后拉到离挂点 3 格内、或拉满 24 帧、或上层不要钩了才跳脱
    // (早先挂上下一帧就跳,只拉 1 帧,规划器没法预测)。DodgePlanner 用同一组常数推演
    public const int HookReleaseCells = 3;
    public const int HookMaxPullTicks = 24;
    public const int HookMissTicks = 45;
    public const int TeleportHookCooldown = 45;

    // 失谐钩爪(打出去的是明胶钩那种传送钩)
    private static bool IsTeleportHook(Player p)
    {
        Item hook = p.miscEquips[4];
        return hook != null && !hook.IsAir && hook.shoot == ProjectileID.QueenSlimeHook;
    }

    private bool _hookOut;          // 自动钩爪这一轮还没结束
    private bool _hookKeyDown;      // 没挂上时隔帧重按,记这一帧按没按
    private ulong _hookRound;       // 打出这一发时的规划序号(同一序号只打一发)
    private ulong _hookFiredAt, _hookGrabbedAt, _hookRestUntil;
    private Vector2 _hookAnchor;

    public bool HookBusy => _hookOut;
    public bool HookLatched => _hookOut && _hookGrabbedAt > 0;
    public Vector2 HookTarget => _hookAnchor;
    public ulong HookIssuedTick => _hookFiredAt;
    public ulong HookLatchedTick => _hookGrabbedAt;
    public bool HookCoolingDown => !_hookOut && Main.GameUpdateCount < _hookRestUntil;
    public bool HookSpent(ulong sequence) => !_hookOut && _hookRound == sequence;

    // 原版按钩爪键是朝鼠标发钩;而 SetControls 里开火层在走位之后跑、每帧把鼠标拉到 boss 预判点,
    // 钩子就全飞 boss 脸上(10-29)。所以按钩爪键的那一帧记下来,开火层看到就不碰鼠标,
    // StateSnapshotPlayer 在开火之后再按这里把鼠标摆回挂点
    private static ulong _aimTick = ulong.MaxValue;
    private static Vector2 _aimAt;

    public static bool HookAimingNow => _aimTick == Main.GameUpdateCount;

    private static void PointMouseAt(Vector2 world)
    {
        Main.mouseX = (int)(world.X - Main.screenPosition.X);
        Main.mouseY = (int)(world.Y - Main.screenPosition.Y);
        Main.SmartCursorWanted_Mouse = false;
    }

    public static void AimHook(Vector2 world)
    {
        PointMouseAt(world);
        _aimTick = Main.GameUpdateCount;
        _aimAt = world;
    }

    public static void ReassertHookAim()
    {
        if (HookAimingNow) PointMouseAt(_aimAt);
    }

    // 不带钩爪的同方向版本:横向 Medium、向上 Medium 都退成 Small(Jev 直驱、PvP 拿到拒绝后用)
    public static DodgeIntent WithoutHook(DodgeIntent intent)
    {
        var (x, y) = Components(intent.Direction);
        DodgeIntent result = intent;
        if (x != 0 && intent.HorizontalSize == Magnitude.Medium) result = result with { HorizontalSize = Magnitude.Small };
        if (y < 0 && intent.VerticalSize == Magnitude.Medium) result = result with { VerticalSize = Magnitude.Small };
        return result;
    }

    // ───────────── 跳 / 鞍 的执行状态 ─────────────

    private bool _jumpHolding;
    private int _jumpHoldFrames;
    private ulong _hopRound;        // 二段跳用掉时的规划序号

    private bool _saddleOn;         // 当前坐骑是走位自己骑上的
    private int _saddleType = MountID.None;
    private bool _saddleDown;       // 这次是往下砸
    private bool _sawRise, _sawFall;
    private ulong _saddleSince;
    private ulong _saddleUpRound;   // 起跳骑鞍用掉时的规划序号

    private ulong SinceSaddle => Main.GameUpdateCount - _saddleSince;

    // 一帧执行的中间量:方向/幅度会被地形、坐骑、钩爪状态一步步改掉
    private struct Frame
    {
        public int H, V;
        public Magnitude HSize, VSize;
        public string Why;
        public int Mount;
        public bool SaddleUp, SaddleDown;
        public bool SideHook, UpHook;
        public bool WantHook => !SaddleDown && (SideHook || UpHook);
    }

    public ActionResult Apply(Player player, DodgeIntent intent, CombatSnapshot snapshot) => Apply(player, intent, snapshot, null);

    internal ActionResult Apply(Player player, DodgeIntent intent, CombatSnapshot snapshot, Vector2? fistHookTarget)
    {
        if (!intent.Valid) return new ActionResult(intent, DodgeIntent.Idle, "invalid intent");

        Vector2? planned = fistHookTarget ?? PlannedAnchor(snapshot, intent);
        var f = new Frame { HSize = intent.HorizontalSize, VSize = intent.VerticalSize, Why = "" };
        (f.H, f.V) = Components(intent.Direction);

        DropBlockedAxes(player, snapshot.MovementReserveScale, ref f);
        ChooseSaddle(player, ref f);
        MaybeDismount(player, ref f);

        if (f.H == 0) f.HSize = Magnitude.None;
        if (f.V == 0) f.VSize = Magnitude.None;
        f.SideHook = f.H != 0 && f.HSize == Magnitude.Medium;
        if (f.SideHook && _saddleOn)
        {
            f.HSize = Magnitude.Small;
            f.SideHook = false;
            f.Why = "hook deferred while mounted";
        }
        // 有鞍时向上大动作只走"起跳→骑鞍",向上钩爪留给没鞍的时候(主播 11-10:横向钩爪已经很够用)
        f.UpHook = f.V < 0 && f.VSize >= Magnitude.Medium && !f.SaddleUp && !_saddleOn
            && (_hookOut || player.velocity.Y > -MountEntrySpeed);

        ulong now = Main.GameUpdateCount;
        bool wantHook = f.WantHook;
        bool grabbed = _hookOut && _hookGrabbedAt > 0;
        bool jumpOff = grabbed && player.grapCount > 0 && now > _hookGrabbedAt
            && (!wantHook || Vector2.Distance(player.Center, _hookAnchor) <= HookReleaseCells * 16f
                || now - _hookGrabbedAt >= HookMaxPullTicks);
        bool hookDone = grabbed && player.grapCount == 0;

        if (_hookOut && _hookGrabbedAt == 0 && player.grapCount > 0)
        {
            _hookGrabbedAt = now;
            _jumpHolding = false;
            f.Why = "grapple latched";
        }
        if (hookDone)
            EndHookRound();
        else if (_hookOut && _hookGrabbedAt == 0 && (!wantHook || now - _hookFiredAt >= HookMissTicks))
        {
            Release(player);
            f.Why = "grapple missed";
        }
        if (!_hookOut && player.grapCount > 0) return new ActionResult(intent, DodgeIntent.Idle, "manual grapple");

        bool mayFire = fistHookTarget.HasValue || now >= _hookRestUntil;
        if (wantHook && !_hookOut && !hookDone && player.grapCount == 0 && mayFire && _hookRound != snapshot.Sequence)
        {
            ActionResult? refused = FireHook(player, intent, snapshot, planned, fistHookTarget, ref f);
            if (refused.HasValue) return refused.Value;
        }
        else if (_hookOut && player.grapCount == 0)
        {
            // 钩头还没挂上:隔一帧重按一次(原版重按 = 收回旧钩、朝鼠标再发),每次按下鼠标都要在挂点
            f.Why = "grapple";
            _hookKeyDown = !_hookKeyDown;
            player.controlHook = _hookKeyDown;
            if (_hookKeyDown) AimHook(_hookAnchor);
        }
        else player.controlHook = false;

        if (jumpOff)
        {
            player.controlHook = false;
            player.releaseJump = true;
            f.Why = "grapple jump cancel";
        }
        // 要钩却没打出去:不降级成 Small,原样退回让上层换候选
        if (wantHook && !_hookOut && !hookDone)
        {
            bool spent = _hookRound == snapshot.Sequence;
            bool resting = Main.GameUpdateCount < _hookRestUntil;
            string why = spent ? "grapple completed" : resting ? "grapple cooling down" : "grapple target lost";
            return new ActionResult(intent, DodgeIntent.Idle, why,
                spent || resting ? ApplyResult.Cooldown : ApplyResult.InvalidAnchor);
        }

        PressMovementKeys(player, intent, snapshot, jumpOff, ref f);
        UseSaddle(player, snapshot, ref f);

        if (MountTrace && player.mount.Active)
            global::AiTerra.DiagLog.Write($"[mount] {(_saddleDown ? "下" : "上")} t={Main.GameUpdateCount - _saddleSince} vy={player.velocity.Y:0.00} vx={player.velocity.X:0.00} y={player.position.Y:0.0} 跳={player.controlJump} 下={player.controlDown} jump={player.jump} maxFall={player.maxFallSpeed:0.0} grav={player.gravity:0.00}");
        if (_saddleOn)
        {
            float vy = player.velocity.Y;
            if (_saddleDown) { if (vy > 0.1f) _sawFall = true; }
            else if (vy < -0.1f) _sawRise = true;
        }
        return new ActionResult(intent, new DodgeIntent(Compose(f.H, f.V), f.HSize, f.VSize, false), f.Why);
    }

    // 规划器给这个意图配好的挂点(候选表里第一条同样的意图)
    private static Vector2? PlannedAnchor(CombatSnapshot snapshot, DodgeIntent intent)
    {
        foreach (DodgeOption option in snapshot.AvailableActions)
            if (option.Intent == intent) return option.HookTarget;
        return null;
    }

    // 太贴墙/顶/地/地图边的那一维直接作废,原因记下来(竖向的覆盖横向的)
    private static void DropBlockedAxes(Player player, float scale, ref Frame f)
    {
        Rectangle box = player.Hitbox;
        BoundaryDistances solid = GameSensor.ScanSolids(box);
        BoundaryDistances world = GameSensor.WorldGap(box);
        if (f.H != 0 && Blocked(f.H, 0, solid, world, player.velocity, scale))
        {
            f.Why = (f.H < 0 ? "left blocked " : "right blocked ") + BlockedWhy(f.H, 0, solid, world, player.velocity, scale);
            f.H = 0;
        }
        if (f.V != 0 && Blocked(0, f.V, solid, world, player.velocity, scale))
        {
            f.Why = (f.V < 0 ? "upper boundary " : "lower boundary ") + BlockedWhy(0, f.V, solid, world, player.velocity, scale);
            f.V = 0;
        }
    }

    // 竖向 Large 用哪只坐骑;没坐骑就退成翅膀(按住跳)或向上钩爪
    private static void ChooseSaddle(Player player, ref Frame f)
    {
        bool slam = f.V > 0 && f.VSize == Magnitude.Large;
        int mount = slam ? DownMountType(player) : UpMountType(player);
        // 地狱烙印要举盾时不骑:骑着原版不让举盾
        if (global::AiTerra.ShieldParry.Busy) mount = MountID.None;
        if (f.VSize == Magnitude.Large && mount == MountID.None)
        {
            bool wings = f.V < 0 && PhysicsSimulator.WingTimeMaxOf(player) > 0f;
            f.VSize = wings || f.V >= 0 ? Magnitude.Small : Magnitude.Medium;
            f.Why = wings ? "wing flight" : "vertical mount unavailable";
        }
        f.Mount = mount;
        bool big = mount != MountID.None && f.VSize == Magnitude.Large;
        f.SaddleUp = big && f.V < 0;
        f.SaddleDown = big && f.V > 0;
        if (f.SaddleDown && f.HSize == Magnitude.Medium)
        {
            f.HSize = Magnitude.Small;
            f.Why = "horizontal grapple unavailable while mounted";
        }
    }

    // 自己骑上的鞍该不该下
    private void MaybeDismount(Player player, ref Frame f)
    {
        if (_saddleOn && (!player.mount.Active || player.mount.Type != _saddleType || f.Mount != _saddleType))
            DismountAuto(player);
        if (!_saddleOn || KeepPillion(player, f)) return;

        bool finished;
        if (!f.SaddleUp && !f.SaddleDown) finished = true;
        else if (f.SaddleUp == _saddleDown) finished = true;   // 方向反了
        else if (_saddleDown) finished = _sawFall && player.velocity.Y <= 0f;
        else finished = _sawRise ? player.velocity.Y >= 0f : SinceSaddle > 6;
        if (!finished) return;
        DismountAuto(player);
        f.Why = "vertical mount dismount";
    }

    // 羽翼史莱姆骑上往上跳以后一直骑着(11-18:按住跳升、跳+下悬停、按下快落,规划器按它的物理挑动作);
    // 只有落地、要横向钩爪、要往下砸时才下
    private bool KeepPillion(Player player, in Frame f) =>
        _saddleOn && !_saddleDown && _saddleType == MountID.QueenSlime
        && player.mount.Active && player.mount.Type == MountID.QueenSlime
        && !f.SaddleDown
        && !(f.H != 0 && f.HSize == Magnitude.Medium)
        && !(player.velocity.Y == 0f && SinceSaddle > 6);

    // 打出一发钩爪;挂点没了返回拒绝回执
    private ActionResult? FireHook(Player player, DodgeIntent intent, CombatSnapshot snapshot,
        Vector2? planned, Vector2? fist, ref Frame f)
    {
        _hookRound = snapshot.Sequence;
        // 横钩带竖向小分量时把竖向符号也传下去,挂点在哪半扇要和规划器一致
        int hx = f.SideHook ? f.H : 0;
        int hy = f.UpHook ? f.V : f.SideHook ? Math.Sign(f.V) : 0;
        Vector2 anchor = fist.GetValueOrDefault();
        bool ok = snapshot.HasHook && (fist.HasValue
            ? ValidHookPoint(player, anchor, hx, hy)
            : TrySelectedHookPoint(player, planned, hx, hy, f.SideHook && !f.UpHook, out anchor));
        if (!ok)
        {
            float reach = HookRange(player);
            bool tooFar = reach <= 0f || planned is Vector2 p && Vector2.Distance(player.Center, p) > reach;
            return new ActionResult(intent, DodgeIntent.Idle, "grapple target lost",
                tooFar ? ApplyResult.OutOfRange : ApplyResult.InvalidAnchor);
        }

        _hookOut = true;
        _hookFiredAt = Main.GameUpdateCount;
        _hookGrabbedAt = 0;
        _hookAnchor = anchor;
        AimHook(anchor);
        player.releaseHook = true;
        player.controlHook = true;
        _hookKeyDown = true;
        f.Why = "grapple";
        if (fist.HasValue)
            DiagLog.Write($"[fist-hook] fired anchor=({anchor.X / 16f:0.0},{anchor.Y / 16f:0.0}) cooldown={Main.GameUpdateCount < _hookRestUntil}");
        return null;
    }

    // 方向键 + 跳 + 悬停 + 中线绳兜底
    private void PressMovementKeys(Player player, DodgeIntent intent, CombatSnapshot snapshot, bool jumpOff, ref Frame f)
    {
        bool free = !_hookOut || player.grapCount == 0;
        bool hanging = player.grapCount != 0;
        player.controlLeft = f.H < 0;
        player.controlRight = f.H > 0;
        player.controlUp = !hanging && f.V < 0;
        player.controlDown = !hanging && f.V > 0;
        bool rise = free && f.V < 0;
        bool hop = rise && snapshot.CanDoubleJump && _hopRound != snapshot.Sequence;
        player.controlJump = jumpOff || HoldJump(player, rise, hop, snapshot.Sequence);

        // 悬停(11-11 悬浮板):Dash 位 = 空中按住跳+下。骑羽翼史莱姆时看坐骑飞行计数(11-18 主播:按住下+空格一样能悬停)
        if (intent.Dash && player.grapCount == 0 && player.velocity.Y != 0f && CanHover(player))
        {
            player.controlDown = true;
            player.controlJump = true;
            player.controlUp = false;
            f.Why = "hover";
        }
        // 场地中线绳那一列、脚到最底层附近就不按下(11-18"钻狗洞":按下会抓绳滑过封底)。规划器已划掉,这里兜底
        if (player.controlDown && global::AiTerra.Arena.MidRopeNoDown(player, out int floorRow))
        {
            player.controlDown = false;
            f.Why = $"mid rope floor {floorRow}";
        }
    }

    private static bool CanHover(Player player)
    {
        bool pillion = player.mount.Active && player.mount.Type == MountID.QueenSlime;
        return pillion ? player.mount.FlyTime > 0 : player.wingTime > 0f;
    }

    // 鞍只在地上骑(11-10 实测:黏鞍地面起跳 7.85px/帧×13 帧、升 22 格;半空再骑一点不多升还关了翅膀)。
    // 往上:站地上、没钩爪时骑上起跳;人在半空就照常用翅膀。往下:骑上砸
    private void UseSaddle(Player player, CombatSnapshot snapshot, ref Frame f)
    {
        if (f.SaddleUp && !_saddleOn)
        {
            bool grounded = _saddleUpRound != snapshot.Sequence && player.velocity.Y == 0f && !_hookOut && player.grapCount == 0;
            if (grounded)
            {
                if (MountAuto(player, f.Mount, false))
                {
                    _saddleUpRound = snapshot.Sequence;
                    f.Why = "vertical mount jump";
                }
                else
                {
                    f.VSize = Magnitude.Small;
                    f.Why = "vertical mount unavailable";
                }
            }
            else if (!_hookOut && f.Why.Length == 0)
                f.Why = "airborne, wings instead of mount";
        }
        if (f.SaddleDown && !_saddleOn && !_hookOut && player.grapCount == 0)
        {
            if (MountAuto(player, f.Mount, true)) f.Why = "vertical mount descent";
            else
            {
                f.VSize = Magnitude.Small;
                f.Why = "vertical mount unavailable";
            }
        }
    }

    // 方向枚举 ↔ (横, 竖) 符号。按枚举顺序 Up, UpRight, Right, DownRight, Down, DownLeft, Left, UpLeft, Stay
    private static readonly sbyte[] DirX = { 0, 1, 1, 1, 0, -1, -1, -1, 0 };
    private static readonly sbyte[] DirY = { -1, -1, 0, 1, 1, 1, 0, -1, 0 };
    // 按 (竖+1)*3 + (横+1) 排
    private static readonly DodgeDirection[] DirOf =
    {
        DodgeDirection.UpLeft, DodgeDirection.Up, DodgeDirection.UpRight,
        DodgeDirection.Left, DodgeDirection.Stay, DodgeDirection.Right,
        DodgeDirection.DownLeft, DodgeDirection.Down, DodgeDirection.DownRight
    };

    internal static (int Horizontal, int Vertical) Components(DodgeDirection direction)
    {
        int i = (int)direction;
        return i >= 0 && i < DirX.Length ? (DirX[i], DirY[i]) : (0, 0);
    }

    internal static DodgeDirection Compose(int horizontal, int vertical)
    {
        if (horizontal < -1 || horizontal > 1 || vertical < -1 || vertical > 1) return DodgeDirection.Stay;
        return DirOf[(vertical + 1) * 3 + horizontal + 1];
    }

    public void Release(Player player)
    {
        _jumpHolding = false;
        _jumpHoldFrames = 0;
        DismountAuto(player);
        if (!_hookOut) return;
        bool hanging = _hookGrabbedAt > 0 && player.grapCount > 0;
        if (hanging)
        {
            // 挂着就跳脱,没挂上就把钩收回
            player.releaseJump = true;
            player.controlJump = true;
        }
        else player.RemoveAllGrapplingHooks();
        EndHookRound();
    }

    private void EndHookRound()
    {
        _hookOut = false;
        _hookKeyDown = false;
        _hookGrabbedAt = 0;
        // 失谐钩爪一挂上就是二十来格的传送,11-10 石巨人 114 秒传了 114 次、多半落在墙边顶下。
        // 传送钩用完歇 45 帧,普通钩爪 2 帧
        uint rest = IsTeleportHook(Main.LocalPlayer) ? (uint)TeleportHookCooldown : 2u;
        _hookRestUntil = Main.GameUpdateCount + rest;
    }

    // 骑上指定坐骑;已经骑着别的、骑不了、或者骑完类型不对都算失败
    private bool MountAuto(Player player, int mountType, bool down)
    {
        Mount seat = player.mount;
        bool free = !seat.Active && seat.CanMount(mountType, player);
        if (!free) return false;
        float vyBefore = player.velocity.Y;
        seat.SetMount(mountType, player);
        bool riding = seat.Active && seat.Type == mountType;
        if (!riding) return false;
        _saddleOn = true;
        _saddleType = mountType;
        _saddleDown = down;
        _sawRise = _sawFall = false;
        _saddleSince = Main.GameUpdateCount;
        global::AiTerra.DiagLog.Write(
            $"vertical mount: type={mountType}; tick={Main.GameUpdateCount}; direction={(down ? "down" : "up")}; " +
            $"velocity_before={vyBefore:0.00}; velocity_after={player.velocity.Y:0.00}");
        return true;
    }

    private void DismountAuto(Player player)
    {
        if (!_saddleOn) return;
        if (player.mount.Active && player.mount.Type == _saddleType) player.mount.Dismount(player);
        _saddleOn = false;
        _saddleType = MountID.None;
        _saddleDown = false;
        _sawRise = _sawFall = false;
    }

    // 跳键:rise = 想往上(按住直到落地或不再往上),hop = 用一次二段跳(先松一帧再按)
    private bool HoldJump(Player player, bool rise, bool hop, ulong sequence)
    {
        if (!_jumpHolding)
        {
            if (!rise && !hop) return false;
            if (hop) _hopRound = sequence;
            _jumpHolding = true;
            _jumpHoldFrames = 0;
            return true;
        }
        if (hop)
        {
            _jumpHolding = false;
            return false;
        }
        _jumpHoldFrames++;
        float vy = player.velocity.Y;
        bool landed = vy == 0f && _jumpHoldFrames > 2;
        bool keep = !landed && (rise || vy < 0f && _jumpHoldFrames < 30);
        if (!keep) _jumpHolding = false;
        return keep;
    }

    // ───────────── 钩爪挂点 / 射程 ─────────────

    // 每 4px 走一步找第一块能钩的。横钩在那一侧的扇形里找(tan 0.35/0.7/1.2,约 ±50°,主播 11-07 骷髅王:
    // 反方向要扫扇形不是一条线);带竖向小分量的只扫那半扇。角度小的先试,拉得更横
    private static readonly float[] StraightOnly = { 0f };
    private static readonly float[] WholeFan = { 0f, -0.35f, 0.35f, -0.7f, 0.7f, -1.2f, 1.2f };
    private static readonly float[] UpperFan = { -0.35f, -0.7f, -1.2f };
    private static readonly float[] LowerFan = { 0.35f, 0.7f, 1.2f };

    // 能挂:有砖、没被促动器关掉、实心或矿车轨道
    private static bool Hookable(int x, int y)
    {
        Tile t = Main.tile[x, y];
        if (!t.HasTile || t.IsActuated) return false;
        return Main.tileSolid[t.TileType] || t.TileType == TileID.MinecartTrack;
    }

    internal static bool TryHookPoint(Player player, int horizontal,
        int vertical, bool nearHorizontal, out Vector2 target)
    {
        target = default;
        float range = HookRange(player);
        if (range <= 0f) return false;
        float[] fan = !nearHorizontal ? StraightOnly : vertical switch
        {
            < 0 => UpperFan,
            > 0 => LowerFan,
            _ => WholeFan
        };
        Vector2 origin = player.Center;
        foreach (float slope in fan)
        {
            Vector2 stride = Vector2.Normalize(new Vector2(horizontal, nearHorizontal ? slope : vertical)) * 4f;
            if (Cast(origin, stride, range, out target)) return true;
        }
        target = default;
        return false;
    }

    // 沿一条射线找挂点。太近(2 格内)的跳过接着找:平台上 boss 贴脸时能钩的往往只有脚下 1~2 格,
    // 早先 6 格内一律停,钩爪候选永远进不了表(10-28)
    private static bool Cast(Vector2 origin, Vector2 stride, float range, out Vector2 hit)
    {
        const float TooCloseSq = 2f * 16f * 2f * 16f;
        Vector2 at = origin;
        for (float walked = 0f; walked <= range; walked += 4f, at += stride)
        {
            int cx = (int)(at.X / 16f), cy = (int)(at.Y / 16f);
            if (!WorldGen.InWorld(cx, cy, 2)) break;
            if (!Hookable(cx, cy)) continue;
            var center = new Vector2(cx * 16f + 8f, cy * 16f + 8f);
            if (Vector2.DistanceSquared(origin, center) <= TooCloseSq) continue;
            hit = center;
            return true;
        }
        hit = default;
        return false;
    }

    private static bool TrySelectedHookPoint(Player player, Vector2? planned,
        int horizontal, int vertical, bool nearHorizontal, out Vector2 target)
    {
        if (planned.HasValue && ValidHookPoint(player, planned.Value, horizontal, vertical))
        {
            target = planned.Value;
            return true;
        }
        return TryHookPoint(player, horizontal, vertical, nearHorizontal, out target);
    }

    // 规划器给的挂点还能不能用:距离在 [近限, 射程] 内、在要去的那一侧、格子还能钩。
    // 近限普通钩 6 格;传送钩挂上就到不用拉,放到 3 格(11-12 月总死光:平台层距 6 格,32 个方向全被拒)
    private static bool ValidHookPoint(Player player, Vector2 target, int horizontal, int vertical)
    {
        Vector2 offset = target - player.Center;
        float length = offset.Length();
        float minLength = (IsTeleportHook(player) ? 3f : 6f) * 16f;
        if (length <= minLength || length > HookRange(player)) return false;
        if (horizontal != 0 && offset.X * horizontal <= 0f) return false;
        if (vertical != 0 && offset.Y * vertical <= 0f) return false;
        int cx = (int)(target.X / 16f), cy = (int)(target.Y / 16f);
        return WorldGen.InWorld(cx, cy, 2) && Hookable(cx, cy);
    }

    // 原版钩爪射程(px),按钩爪弹幕 id 查;没列出的原版钩给 2500。模组钩爪问它自己的 GrappleRange
    private static readonly Dictionary<int, float> VanillaReach = BuildReachTable();

    private static Dictionary<int, float> BuildReachTable()
    {
        var table = new Dictionary<int, float>();
        void Put(float px, params int[] ids)
        {
            foreach (int id in ids) table[id] = px;
        }
        Put(300f, 13, 396, 865);
        Put(350f, 256);
        Put(375f, 165);
        Put(400f, 32, 331, 372);
        Put(420f, 753);
        Put(440f, 73, 74);
        Put(480f, 486, 487, 488, 489);
        Put(500f, 315, 446, 935);
        Put(550f, 322, 332, 646, 647, 648, 649);
        Put(600f, 652);
        // 宝石钩 230~235:300 起每级 +30
        for (int k = 0; k <= 5; k++) table[230 + k] = 300f + k * 30f;
        return table;
    }

    // 身上用的是哪种钩爪:钩爪栏优先,不是钩就翻背包 58 格找第一个
    private static int HookProjectile(Player player)
    {
        int shot = player.miscEquips[4].shoot;
        if (shot > 0 && Main.projHook[shot]) return shot;
        for (int slot = 0; slot < 58; slot++)
        {
            int candidate = player.inventory[slot].shoot;
            if (candidate > 0 && Main.projHook[candidate]) return candidate;
        }
        return 0;
    }

    internal static float HookRange(Player player)
    {
        int type = HookProjectile(player);
        if (type == 0) return 0f;
        if (type >= ProjectileID.Count)
            return Terraria.ModLoader.ProjectileLoader.GetProjectile(type)?.GrappleRange() ?? 0f;
        return VanillaReach.TryGetValue(type, out float px) ? px : 2500f;
    }
}
