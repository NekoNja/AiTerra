using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra.JevariaCombat;

// 走位的眼睛:每帧把 boss/部件/敌方弹幕/四周墙距拍成一张 CombatSnapshot 交给规划器。
// 只量不判,危险不危险是规划器的事
public sealed class GameSensor : ICombatSensor
{
    // 离地图边多少格算到头(走位预留里也用)
    public const int WorldEdgeCells = 40;

    // 四向扫墙/扫平台最多看 100 格,找不到就报 1600px
    private const int ProbeCells = 100;
    private const float Nothing = 1600f;

    // 每只 boss / 部件最近 60 帧的速度样本(格/秒),按 whoAmI 存;只在 Observe 时清过期的
    private readonly Dictionary<int, Queue<(ulong Tick, float Speed)>> _recent = new();

    // 不带 boss 标记、但属于 boss 的那些东西(手、体节、触手、探测器……)
    private static readonly HashSet<int> PartTypes = new()
    {
        NPCID.SkeletronHand,
        NPCID.EaterofWorldsHead, NPCID.EaterofWorldsBody, NPCID.EaterofWorldsTail,
        NPCID.WallofFleshEye, NPCID.TheHungry, NPCID.TheHungryII,
        NPCID.PlanterasTentacle, NPCID.PlanterasHook,
        NPCID.PrimeCannon, NPCID.PrimeSaw, NPCID.PrimeVice, NPCID.PrimeLaser,
        NPCID.TheDestroyerBody, NPCID.TheDestroyerTail, NPCID.Probe,
    };

    private static bool IsPart(int type) => PartTypes.Contains(type);

    // |vx|+|vy| 换成格/秒
    private static float CellsPerSecond(Vector2 v) => (Math.Abs(v.X) + Math.Abs(v.Y)) * 60f / 16f;

    // 每帧记一笔速度;场上有带 boss 标记的就返回 true
    public bool Observe(Player player)
    {
        ulong now = Main.GameUpdateCount;
        bool anyBoss = false;
        foreach (NPC npc in Main.npc)
        {
            if (!npc.active) continue;
            if (npc.boss) anyBoss = true;
            else if (!IsPart(npc.type)) continue;

            if (!_recent.TryGetValue(npc.whoAmI, out var samples))
                _recent.Add(npc.whoAmI, samples = new Queue<(ulong, float)>());
            samples.Enqueue((now, CellsPerSecond(npc.velocity)));
            while (samples.Count > 0 && now - samples.Peek().Tick > 60) samples.Dequeue();
        }
        return anyBoss;
    }

    public CombatSnapshot? Capture(Player player, ulong sequence, DodgeIntent previous, long previousDurationMs)
        => Capture(player, sequence, previous, previousDurationMs, null);

    // focus = 调用方自己认的目标(Dodge 用 IsBossLike 挑的最近一段)。场上一只带 boss 标记的都没有时拿它当主目标:
    // 以前只认 npc.boss,专家世吞各段没标记,这里一直 null,规划器整场没跑过、站着挨打到死(10-29)
    public CombatSnapshot? Capture(Player player, ulong sequence, DodgeIntent previous, long previousDurationMs,
        NPC? focus)
    {
        var lead = new List<NPC>();
        foreach (NPC npc in Main.npc)
            if (npc.active && npc.boss) lead.Add(npc);

        NPC main = MainTarget(player, lead);
        if (main is null && focus is { active: true })
        {
            main = focus;
            lead.Add(focus);
        }
        if (main is null) return null;

        var bodies = new List<CombatEntity>(lead.Count);
        var motion = new List<BossMotion>();
        var leadIds = new HashSet<int>();
        foreach (NPC npc in lead)
        {
            leadIds.Add(npc.whoAmI);
            bodies.Add(Body(npc, DisplayName(npc)));
            motion.Add(MotionOf(npc));
        }

        // 部件:挂在这些 boss 名下(realLife)或者本身是已知部件类型的
        var parts = new List<CombatEntity>();
        foreach (NPC npc in Main.npc)
        {
            if (!npc.active || npc.friendly || leadIds.Contains(npc.whoAmI)) continue;
            if (!leadIds.Contains(npc.realLife) && !IsPart(npc.type)) continue;
            parts.Add(Body(npc, npc.FullName));
            motion.Add(MotionOf(npc));
        }

        return Assemble(player, sequence, previous, previousDurationMs,
            Body(main, DisplayName(main)), bodies, motion, parts, false, 1f);
    }

    // 主目标:双子里的魔焰眼优先(有几只取最后一只),否则取最近的
    private static NPC MainTarget(Player player, List<NPC> lead)
    {
        for (int i = lead.Count - 1; i >= 0; i--)
            if (lead[i].type == NPCID.Spazmatism) return lead[i];
        NPC nearest = null;
        float best = float.MaxValue;
        foreach (NPC npc in lead)
        {
            float d = Vector2.DistanceSquared(player.Center, npc.Center);
            if (d >= best) continue;
            best = d;
            nearest = npc;
        }
        return nearest;
    }

    // PvP:对手当成唯一的"boss",弹幕看对方阵营的友方弹幕
    public CombatSnapshot CapturePlayer(Player player, Player target, ulong sequence, DodgeIntent previous, long durationMs)
    {
        var rival = new CombatEntity(target.whoAmI, target.name, target.Center, target.velocity,
            new Vector2(target.width, target.height), target.HeldItem.damage);
        return Assemble(player, sequence, previous, durationMs, rival,
            new[] { rival }, Array.Empty<BossMotion>(), Array.Empty<CombatEntity>(), true, .075f);
    }

    private static CombatSnapshot Assemble(Player player, ulong sequence, DodgeIntent previous, long previousDurationMs,
        CombatEntity target, IReadOnlyList<CombatEntity> targets, IReadOnlyList<BossMotion> motion,
        IReadOnlyList<CombatEntity> parts, bool pvp, float reserveScale)
    {
        List<CombatEntity> shots = IncomingShots(player, pvp);
        Rectangle box = player.Hitbox;
        BoundaryDistances world = WorldGap(box);
        BoundaryDistances solid = ScanSolids(box);
        int mount = GameMovement.EquippedVerticalMount(player);
        bool hasMount = mount != MountID.None;
        bool hasHook = CarriesHook(player);
        (float shotSpeed, int shotType) = HeldShot(player);
        var self = new CombatEntity(player.whoAmI, player.name, player.Center, player.velocity,
            new Vector2(player.width, player.height), 0);

        return new CombatSnapshot(
            sequence: sequence,
            tick: Main.GameUpdateCount,
            player: self,
            health: player.statLife,
            maxHealth: player.statLifeMax2,
            losingHealthOverTime: player.lifeRegen < 0,
            boss: target,
            bosses: targets,
            bossMotion: motion,
            parts: parts,
            projectiles: shots,
            solidDistances: solid,
            worldDistances: world,
            platformDistanceBelow: PlatformBelow(box),
            canDash: player.dashType > 0 && player.dashDelay == 0,
            canDoubleJump: player.AnyExtraJumpUsable(),
            canFly: player.wingTime > 0f,
            hasHook: hasHook,
            hasMount: hasMount,
            shotSpeed: shotSpeed,
            shotProjectileType: shotType,
            weaponName: player.HeldItem.Name,
            availableActions: GameMovement.AvailableActions(player, solid, world, hasHook, hasMount, reserveScale),
            previousIntent: previous,
            previousDurationMs: previousDurationMs)
        {
            MountType = mount,
            MovementReserveScale = reserveScale
        };
    }

    // 会打到我的弹幕:敌对弹幕;PvP 时再加上敌对玩家(开了 PvP、不同队或我没队)的友方弹幕。
    // 速度按实际每帧位移报(一帧走 extraUpdates+1 次)
    private static List<CombatEntity> IncomingShots(Player player, bool pvp)
    {
        var list = new List<CombatEntity>();
        foreach (Projectile shot in Main.projectile)
        {
            if (!shot.active || shot.damage <= 0) continue;
            if (!shot.hostile && !(pvp && FromRival(player, shot))) continue;
            list.Add(new CombatEntity(shot.whoAmI, shot.Name, shot.Center,
                shot.velocity * (shot.extraUpdates + 1), new Vector2(shot.width, shot.height), shot.damage));
        }
        return list;
    }

    private static bool FromRival(Player me, Projectile shot)
    {
        if (!shot.friendly || shot.owner == me.whoAmI) return false;
        if (shot.owner < 0 || shot.owner >= Main.maxPlayers) return false;
        Player owner = Main.player[shot.owner];
        return owner.active && owner.hostile && (me.team == 0 || me.team != owner.team);
    }

    private static bool CarriesHook(Player player)
    {
        int equipped = player.miscEquips[4].shoot;
        if (equipped != ProjectileID.None && Main.projHook[equipped]) return true;
        for (int slot = 0; slot < 58; slot++)
        {
            int shoot = player.inventory[slot].shoot;
            if (shoot > 0 && Main.projHook[shoot]) return true;
        }
        return false;
    }

    // 手上武器打出去的弹幕种类和每帧实际速度;要弹药却没弹药时速度报 0
    private static (float Speed, int Type) HeldShot(Player player)
    {
        Item held = player.HeldItem;
        float speed = held.shootSpeed;
        int type = held.shoot;
        if (held.useAmmo != AmmoID.None && !player.PickAmmo(held, out type, out speed, out _, out _, out _, true))
            speed = 0f;
        if (ContentSamples.ProjectilesByType.TryGetValue(type, out Projectile? sample) && sample is not null)
            speed *= sample.extraUpdates + 1;
        return (speed, type);
    }

    private BossMotion MotionOf(NPC npc)
    {
        float speed = CellsPerSecond(npc.velocity);
        float peak = speed;
        if (_recent.TryGetValue(npc.whoAmI, out var samples))
            foreach (var s in samples) peak = Math.Max(peak, s.Speed);
        return new BossMotion(npc.whoAmI, speed, peak, npc.life, npc.lifeMax);
    }

    private static CombatEntity Body(NPC npc, string name) =>
        new(npc.whoAmI, name, npc.Center, npc.velocity, new Vector2(npc.width, npc.height), npc.damage);

    // 双子的 FullName 一样,拆成两个名字规划器才分得开
    private static string DisplayName(NPC npc)
    {
        if (npc.type == NPCID.Spazmatism) return "Spazmatism";
        if (npc.type == NPCID.Retinazer) return "Retinazer";
        return npc.FullName;
    }

    // 碰撞箱四边到地图边的距离(px)
    internal static BoundaryDistances WorldGap(Rectangle box) =>
        new(box.Left, Main.maxTilesX * 16f - box.Right, box.Top, Main.maxTilesY * 16f - box.Bottom);

    // 四个方向各自最近的整块实心墙(不算平台、斜坡、半砖)离碰撞箱几 px
    public static BoundaryDistances ScanSolids(Rectangle box)
    {
        int c0 = Math.Max(0, box.Left / 16);
        int c1 = Math.Min(Main.maxTilesX - 1, (box.Right - 1) / 16);
        int r0 = Math.Max(0, box.Top / 16);
        int r1 = Math.Min(Main.maxTilesY - 1, (box.Bottom - 1) / 16);

        float left = Nothing, right = Nothing, up = Nothing, down = Nothing;
        for (int k = 1; k <= ProbeCells && left == Nothing && c0 - k >= 0; k++)
            if (WallColumn(c0 - k, r0, r1)) left = box.Left - (c0 - k + 1) * 16f;
        for (int k = 1; k <= ProbeCells && right == Nothing && c1 + k < Main.maxTilesX; k++)
            if (WallColumn(c1 + k, r0, r1)) right = (c1 + k) * 16f - box.Right;
        for (int k = 1; k <= ProbeCells && up == Nothing && r0 - k >= 0; k++)
            if (WallRow(r0 - k, c0, c1)) up = box.Top - (r0 - k + 1) * 16f;
        for (int k = 1; k <= ProbeCells && down == Nothing && r1 + k < Main.maxTilesY; k++)
            if (WallRow(r1 + k, c0, c1)) down = (r1 + k) * 16f - box.Bottom;
        return new BoundaryDistances(left, right, up, down);
    }

    private static bool WallColumn(int col, int top, int bottom)
    {
        for (int row = top; row <= bottom; row++)
            if (FullBlock(col, row)) return true;
        return false;
    }

    private static bool WallRow(int row, int from, int to)
    {
        for (int col = from; col <= to; col++)
            if (FullBlock(col, row)) return true;
        return false;
    }

    // 整块实心:有砖、没被促动、实心但不是平台类、没削角也不是半砖
    private static bool FullBlock(int x, int y)
    {
        Tile t = Main.tile[x, y];
        if (!t.HasTile || t.IsActuated || t.IsHalfBlock || t.Slope != 0) return false;
        ushort type = t.TileType;
        return Main.tileSolid[type] && !Main.tileSolidTop[type];
    }

    // 脚下 100 格内最近的平台类(tileSolidTop)顶面离脚底几 px
    private static float PlatformBelow(Rectangle box)
    {
        int c0 = Math.Max(0, box.Left / 16);
        int c1 = Math.Min(Main.maxTilesX - 1, (box.Right - 1) / 16);
        int feet = (box.Bottom - 1) / 16;
        for (int row = feet + 1; row <= feet + ProbeCells && row < Main.maxTilesY; row++)
        {
            for (int col = c0; col <= c1; col++)
            {
                Tile t = Main.tile[col, row];
                if (t.HasTile && !t.IsActuated && Main.tileSolidTop[t.TileType]) return row * 16f - box.Bottom;
            }
        }
        return Nothing;
    }
}
