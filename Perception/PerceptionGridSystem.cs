using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
    public sealed record GridLiquid(int Type, string Kind, byte Amount);

    public sealed record GridCell(int X, int Y, int? TileId, string TileName,
        string Category, bool Solid, bool Platform, int Wall, GridLiquid Liquid,
        [property: JsonPropertyName("has_wall")] bool HasWall,
        bool HasTile, bool Actuated, bool InWorld, int Slope, bool HalfBlock,
        bool IsOre, bool IsTrap, bool IsChest);

    // X/Y are NPC center coordinates in pixels; tile and grid coordinates are also supplied.
    public sealed record GridNpc(int Id, int Type, string TypeName, bool Boss,
        float X, float Y, int TileX, int TileY, float GridX, float GridY,
        int Life, int LifeMax, int Width, int Height);

    public sealed record GridBody(float X, float Y, float Width, float Height,
        float WidthTiles, float HeightTiles);

    public sealed record GridHeldItem(int Slot, int Type, string Name, int Prefix, int Stack,
        bool IsAir, bool IsWeapon, bool IsTool, int Damage, int Pick, int Axe, int Hammer,
        int UseStyle, int UseTime, int UseAnimation, int Shoot, int UseAmmo,
        int Mana, int CreateTile, int CreateWall);

    public sealed record GridActivity(string Kind, bool IsUsingItem, bool IsSwinging,
        bool IsUsingWeapon, bool IsUsingTool, bool IsFiringProjectile,
        bool UseItemPressed, bool Channeling, int ItemAnimation, int ItemAnimationMax,
        int ItemTime, int RecentProjectileSpawns, int ProjectileWindowTicks,
        uint? LastProjectileSpawnTick, int? LastProjectileSourceItemType);

    public sealed record GridPlayer(int Id, float X, float Y, int TileX, int TileY,
        int GridX, int GridY, bool Dead, GridHeldItem HeldItem, GridActivity Activity,
        GridBody Hitbox, GridBody Model, float VelocityX, float VelocityY, int Direction);

    public sealed record GridProjectile(int Id, int Identity, int Type, string Name,
        string Faction, int Owner, bool Hostile, bool Friendly, bool NpcProjectile,
        float X, float Y, int TileX, int TileY, float GridX, float GridY,
        int Width, int Height, float VelocityX, float VelocityY,
        float StepVelocityX, float StepVelocityY, int ExtraUpdates, int Damage,
        int TimeLeft, bool TileCollide, bool Minion, bool Sentry, float Rotation);

    // 【2026-10-30 用户要求】让观察里能看到「角色在干什么」：哪个动作在跑、还活着没、最后一句原因。
    // kind: nav / mine / place / fight / manual / idle
    public sealed record GridAction(string Kind, bool Running, string Detail);

    public sealed record PerceptionGridSnapshot(int SchemaVersion, bool Ok, int Radius,
        int Width, int Height, int TileSize, int OriginX, int OriginY,
        uint Tick, long CapturedAtUnixMs, GridPlayer Player,
        GridCell[][] Cells, string[] Grid, IReadOnlyList<GridNpc> Npcs, GridAction Action,
        IReadOnlyList<GridProjectile> Projectiles, GridLighting Lighting);

    /// <summary>
    /// Read-only perception. World access happens on the game thread; HTTP only reads a
    /// complete JSON string published atomically. No combat, movement, or drawing hooks.
    /// </summary>
    public class PerceptionGridSystem : ModSystem
    {
        public const int Radius = 20;
        public const int Size = Radius * 2 + 1;
        public const int TileSize = 16;
        public const float ModelWidthTiles = 1.8f;
        public const float ModelHeightTiles = 3f;
        const int SampleIntervalTicks = 12;
        static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        static string latestJson;
        static long demandUntil;
        static uint lastSampleTick;
        static long lastSampleUnixMs;
        static volatile bool worldLoaded;

        // Called by the HTTP thread. Reading keeps a short sampling lease alive.
        public static (int Status, string Body) ReadJson()
        {
            Interlocked.Exchange(ref demandUntil, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2);
            if (!worldLoaded) return (503, "{\"ok\":false,\"error\":\"no_world\"}");
            string json = Volatile.Read(ref latestJson);
            if (json == null)
                return (503, "{\"ok\":false,\"error\":\"snapshot_pending\",\"retry_after_ms\":200}");

            // 【2026-10-30 用户要求：每次读都拿 250ms 内的世界】
            // 采样是"HTTP 请求起 2 秒租约、游戏线程每 12 帧采一帧"，租约过期就停采。
            // 于是隔很久才读一次时，latestJson 可能是几十秒前的旧帧（实测 cold read 43s）。
            // 这里如果帧太旧，就等一帧新的（≤250ms）：等不到（游戏暂停/被遮挡）就照样返回旧的，
            // 由客户端的 freshness.ageMs 判 stale。
            long age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Interlocked.Read(ref lastSampleUnixMs);
            if (lastSampleUnixMs > 0 && age > 200)
            {
                long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;   // 250ms
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    Thread.Sleep(8);
                    string newer = Volatile.Read(ref latestJson);
                    if (newer != null && !ReferenceEquals(newer, json)) { json = newer; break; }
                }
            }
            return (200, json);
        }

        public override void OnWorldLoad()
        {
            Reset();
            worldLoaded = true;
        }

        public override void OnWorldUnload() => Reset();
        public override void Unload() => Reset();

        static void Reset()
        {
            worldLoaded = false;
            Volatile.Write(ref latestJson, null);
            Interlocked.Exchange(ref demandUntil, 0);
            lastSampleTick = 0;
            PerceptionProjectileObserver.Reset();
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || Main.gameMenu || !worldLoaded) return;
            if (Stopwatch.GetTimestamp() > Interlocked.Read(ref demandUntil)) return;
            var player = Main.LocalPlayer;
            if (player == null || !player.active)
            {
                Volatile.Write(ref latestJson, null);
                return;
            }
            uint tick = Main.GameUpdateCount;
            if (Volatile.Read(ref latestJson) != null && unchecked(tick - lastSampleTick) < SampleIntervalTicks) return;
            var snapshot = Capture(player);
            Volatile.Write(ref latestJson, JsonSerializer.Serialize(snapshot, JsonOptions));
            lastSampleTick = tick;
            Interlocked.Exchange(ref lastSampleUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        // This method must only be called on the game thread (or in an isolated test world).
        public static PerceptionGridSnapshot Capture(Player player)
        {
            int cx = (int)MathF.Floor(player.Center.X / TileSize);
            int cy = (int)MathF.Floor(player.Center.Y / TileSize);
            int ox = cx - Radius, oy = cy - Radius;
            var cells = new GridCell[Size][];
            var grid = new string[Size];
            for (int row = 0; row < Size; row++)
            {
                cells[row] = new GridCell[Size];
                var chars = new char[Size];
                for (int col = 0; col < Size; col++)
                {
                    var cell = ReadCell(ox + col, oy + row);
                    cells[row][col] = cell;
                    chars[col] = TerrainSymbols.Symbol(cell.Category);
                }
                grid[row] = new string(chars);
            }

            var npcs = new List<GridNpc>();
            float left = ox * TileSize, top = oy * TileSize;
            float right = (ox + Size) * TileSize, bottom = (oy + Size) * TileSize;
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                var npc = Main.npc[i];
                if (npc == null || !npc.active || npc.friendly || npc.townNPC || npc.life <= 0) continue;
                if (npc.lifeMax <= 5 && npc.damage == 0) continue;
                // Include large enemies whose hitboxes overlap the 41x41 square.
                if (npc.position.X >= right || npc.position.Y >= bottom
                    || npc.position.X + npc.width <= left || npc.position.Y + npc.height <= top) continue;
                var center = npc.Center;
                npcs.Add(new GridNpc(npc.whoAmI, npc.type, npc.TypeName ?? "",
                    npc.boss, center.X, center.Y,
                    (int)MathF.Floor(center.X / TileSize), (int)MathF.Floor(center.Y / TileSize),
                    center.X / TileSize - ox, center.Y / TileSize - oy,
                    npc.life, npc.lifeMax, npc.width, npc.height));
            }
            string kind = "idle", detail = "";
            bool running = false;
            if (AutoLighting.OwnsControls) { kind = "lighting"; running = true; detail = AutoLighting.StatusJson(); }
            else if (Nav.Game.NavRunner.IsActive) { kind = "nav"; running = true; detail = Nav.Game.NavRunner.StatusJson(); }
            else if (RecedingNav.Active) { kind = "nav"; running = true; detail = RecedingNav.LastStop ?? ""; }
            else if (MineCoordinator.IsActive) { kind = "mine"; running = true; detail = MineCoordinator.Outcome + (string.IsNullOrEmpty(MineCoordinator.Reason) ? "" : ":" + MineCoordinator.Reason); }
            else if (PlaceAction.IsRunning) { kind = "place"; running = true; }
            else if (FightCoordinator.IsActive) { kind = "fight"; running = true; }
            else if (Manual.On) { kind = "manual"; }
            var action = new GridAction(kind, running, detail);

            var projectiles = new List<GridProjectile>();
            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                var projectile = Main.projectile[i];
                if (projectile == null || !projectile.active || (!projectile.hostile && !projectile.friendly)) continue;
                if (projectile.position.X >= right || projectile.position.Y >= bottom
                    || projectile.position.X + projectile.width <= left
                    || projectile.position.Y + projectile.height <= top) continue;
                var center = projectile.Center;
                string faction = ProjectileFaction(projectile, player);
                float updates = projectile.extraUpdates + 1;
                projectiles.Add(new GridProjectile(projectile.whoAmI, projectile.identity,
                    projectile.type, projectile.Name ?? "", faction, projectile.owner,
                    projectile.hostile, projectile.friendly, projectile.npcProj,
                    center.X, center.Y, (int)MathF.Floor(center.X / TileSize),
                    (int)MathF.Floor(center.Y / TileSize),
                    center.X / TileSize - ox, center.Y / TileSize - oy,
                    projectile.width, projectile.height, projectile.velocity.X, projectile.velocity.Y,
                    projectile.velocity.X * updates, projectile.velocity.Y * updates,
                    projectile.extraUpdates, projectile.damage, projectile.timeLeft,
                    projectile.tileCollide, projectile.minion, projectile.sentry, projectile.rotation));
            }

            var held = ReadHeldItem(player);
            bool usingItem = !player.dead && !held.IsAir && (player.itemAnimation > 0
                || player.itemTime > 0 || (player.channel && player.HeldItem.channel));
            var recent = PerceptionProjectileObserver.Recent(player.whoAmI, Main.GameUpdateCount, SampleIntervalTicks);
            bool firing = !player.dead && recent.Count > 0;
            string activityKind = player.dead ? "dead" : firing ? "firing_projectile"
                : !usingItem ? "idle" : held.IsTool ? "using_tool"
                : held.IsWeapon ? "using_weapon" : "using_item";
            var activity = new GridActivity(activityKind, usingItem,
                !player.dead && player.itemAnimation > 0 && held.UseStyle == ItemUseStyleID.Swing,
                usingItem && held.IsWeapon, usingItem && held.IsTool, firing,
                player.controlUseItem, player.channel, player.itemAnimation,
                player.itemAnimationMax, player.itemTime, recent.Count, SampleIntervalTicks,
                recent.LastTick, recent.LastItemType);
            var hitbox = new GridBody(player.position.X, player.position.Y, player.width,
                player.height, player.width / (float)TileSize, player.height / (float)TileSize);
            // The requested observation model shares the real character's feet, not its collision dimensions.
            var model = new GridBody(player.Center.X - ModelWidthTiles * TileSize / 2,
                player.position.Y + player.height - ModelHeightTiles * TileSize,
                ModelWidthTiles * TileSize, ModelHeightTiles * TileSize, ModelWidthTiles, ModelHeightTiles);

            return new PerceptionGridSnapshot(1, true, Radius, Size, Size, TileSize,
                ox, oy, Main.GameUpdateCount, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new GridPlayer(player.whoAmI, player.Center.X, player.Center.Y,
                    cx, cy, Radius, Radius, player.dead, held, activity, hitbox, model,
                    player.velocity.X, player.velocity.Y, player.direction),
                cells, grid, npcs, action, projectiles, LightingPerception.Capture(player));
        }

        static GridHeldItem ReadHeldItem(Player player)
        {
            var item = player.HeldItem;
            bool air = item == null || item.IsAir;
            bool tool = !air && (item.pick > 0 || item.axe > 0 || item.hammer > 0 || item.fishingPole > 0);
            bool weapon = !air && !tool && item.damage > 0 && item.ammo == AmmoID.None
                && item.useStyle != ItemUseStyleID.None;
            return new GridHeldItem(player.selectedItem, air ? ItemID.None : item.type,
                air ? "" : item.Name ?? "", air ? 0 : item.prefix, air ? 0 : item.stack,
                air, weapon, tool, air ? 0 : item.damage, air ? 0 : item.pick,
                air ? 0 : item.axe, air ? 0 : item.hammer, air ? ItemUseStyleID.None : item.useStyle,
                air ? 0 : item.useTime, air ? 0 : item.useAnimation,
                air ? ProjectileID.None : item.shoot, air ? AmmoID.None : item.useAmmo,
                air ? 0 : item.mana, air ? -1 : item.createTile, air ? -1 : item.createWall);
        }

        static string ProjectileFaction(Projectile projectile, Player self)
        {
            // Single-player hostile projectiles can also have owner == Main.myPlayer.
            if (projectile.hostile) return "hostile";
            if (projectile.owner == self.whoAmI && !projectile.npcProj) return "self";
            if (!projectile.npcProj && projectile.owner != self.whoAmI
                && projectile.owner >= 0 && projectile.owner < Main.maxPlayers)
            {
                var other = Main.player[projectile.owner];
                if (other != null && other.active && self.hostile && other.hostile
                    && (self.team == 0 || self.team != other.team)) return "hostile_player";
            }
            return "friendly";
        }

        static GridCell ReadCell(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY)
                return new GridCell(x, y, null, "", "out_of_world", false, false,
                    0, null, false, false, false, false, 0, false, false, false, false);
            var tile = Main.tile[x, y];
            bool hasTile = tile.HasTile;
            int type = tile.TileType;
            bool active = hasTile && !tile.IsActuated;
            bool platform = active && Main.tileSolidTop[type];
            bool solid = active && Main.tileSolid[type] && !platform;
            bool ore = hasTile && TileID.Sets.Ore[type];
            bool chest = hasTile && (TileID.Sets.BasicChest[type] || TileID.Sets.BasicChestFake[type]);
            bool trap = hasTile && TerrainSymbols.IsTrapType(type);
            GridLiquid liquid = tile.LiquidAmount == 0 ? null
                : new GridLiquid(tile.LiquidType, TerrainSymbols.LiquidKind(tile.LiquidType), tile.LiquidAmount);
            // Feature identity is independent of collision, wall, liquid and actuator state.
            // Fake chests keep both flags, but danger has priority in the summary grid.
            string category = TerrainSymbols.Category(tile);
            string name = !hasTile ? "" : TileLoader.GetTile(type)?.FullName
                ?? (TileID.Search.ContainsId(type) ? TileID.Search.GetName(type) : "Tile_" + type);
            return new GridCell(x, y, hasTile ? type : null, name, category,
                solid, platform, tile.WallType, liquid, tile.WallType != 0,
                hasTile, hasTile && tile.IsActuated, true, (int)tile.Slope, tile.IsHalfBlock,
                ore, trap, chest);
        }

    }
}
