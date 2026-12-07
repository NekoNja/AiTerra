using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra;

public static class LiquidLighting
{
    // 【默认关】(11-15 主播:水下强制手持荧光棒取消)。关着时走"不在水里"那条路,借过的格子照常还回去。/liquid_light {"on":true} 打开
    public static bool Enabled = false;
    static LiquidLightPolicy _policy = new();
    static readonly HashSet<int> Types = new()
    {
        ProjectileID.Glowstick, ProjectileID.StickyGlowstick, ProjectileID.BouncyGlowstick,
        ProjectileID.SpelunkerGlowstick, ProjectileID.FairyGlowstick
    };
    static readonly HashSet<int> Before = new();
    static int _pendingType = -1;
    static int _previous = -1, _home = -1, _from = -1;
    static Item _displaced;
    static bool _leased;
    static uint _sampleTick;
    static float? _light;
    static bool _haveLight;
    static string _status = "{\"state\":\"dry\"}";
    public static string StatusJson() => Volatile.Read(ref _status);

    public static bool InLiquid(Player player)
    {
        if (player.wet) return true;
        int x0 = Math.Max(0, (int)(player.position.X / 16f));
        int x1 = Math.Min(Main.maxTilesX - 1, (int)((player.position.X + player.width - 1) / 16f));
        int y0 = Math.Max(0, (int)(player.position.Y / 16f));
        int y1 = Math.Min(Main.maxTilesY - 1, (int)((player.position.Y + player.height - 1) / 16f));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                var tile = Main.tile[x, y];
                if (tile.LiquidAmount == 0) continue;
                float surface = (y + 1) * 16f - tile.LiquidAmount * (16f / 255f);
                if (player.Bottom.Y > surface) return true;
            }
        return false;
    }

    static bool IsGlowstick(Item item) => item != null && !item.IsAir && item.stack > 0
        && item.type < ItemID.Sets.Glowsticks.Length && ItemID.Sets.Glowsticks[item.type];

    // Return the borrowed hotbar item BEFORE higher-priority tools/weapons resolve their inventory slots.
    public static void BeforeWork(Player player)
    {
        if (!_leased || player.itemAnimation != 0 || player.itemTime != 0) return;
        bool stillSelected = player.selectedItem == _home;
        if (_from >= 0 && ReferenceEquals(player.inventory[_from], _displaced)) InventorySwap.SwapSlots(_from, _home);
        if (stillSelected && _previous >= 0) player.selectedItem = _previous;
        _leased = false;
    }

    // Runs after the SetControls chain, including all early returns. It NEVER takes movement or interrupts a hand task.
    public static void AfterWork(Player player)
    {
        if (player != Main.LocalPlayer || !AgentNetwork.CanAutomate || Main.gameMenu) return;
        bool automatic = Enabled && AutoLighting.Enabled && !Manual.On && player.active && !player.dead
            && !Main.gamePaused && !InventoryUi.HumanHandling(player);
        bool inLiquid = InLiquid(player);
        if (!automatic || !inLiquid)
        {
            _policy.Tick(new LiquidLightFrame(Main.GameUpdateCount, automatic, inLiquid, false, false, false, null, false, false));
            _haveLight = false;
            Publish(inLiquid, false);
            return;
        }
        int slot = -1;
        for (int i = 0; i < Math.Min(50, player.inventory.Length); i++)
        {
            if (!IsGlowstick(player.inventory[i])) continue;
            Types.Add(player.inventory[i].shoot);
            if (slot < 0 || player.inventory[i].stack > player.inventory[slot].stack) slot = i;
        }
        bool near = false, spawned = false;
        for (int i = 0; i < Main.maxProjectiles; i++)
        {
            var projectile = Main.projectile[i];
            if (projectile == null || !projectile.active) continue;
            if (projectile.owner == player.whoAmI && projectile.type == _pendingType && !Before.Contains(projectile.identity)) spawned = true;
            if (Types.Contains(projectile.type) && Vector2.DistanceSquared(projectile.Center, player.Center) < 128f * 128f
                && Collision.CanHitLine(player.Center, 1, 1, projectile.Center, 1, 1)) near = true;
        }
        bool busy = player.controlUseItem || player.controlUseTile || player.controlHook || AutoLighting.OwnsControls
            || ItemUseCoordinator.IsActive || PlaceAction.IsRunning || MineCoordinator.IsActive || PlaceAnywhere.IsRunning
            || PillarUp.IsRunning || PlatformDown.IsRunning || PlaceWalls.IsRunning || WalkPlace.IsRunning
            || BridgeBuilder.IsRunning || RopeDown.IsRunning || SkyElevator.IsRunning || RopeLadder.IsRunning
            || Nav.Game.NavRunner.NeedsHand || AxisLock.Held(Ax.Use).Length > 0;
        if (!_haveLight || unchecked(Main.GameUpdateCount - _sampleTick) >= LightingController.SampleTicks)
        {
            var lighting = LightingPerception.Capture(player);
            _light = lighting.Available ? lighting.MeanBrightness : null;
            _sampleTick = Main.GameUpdateCount; _haveLight = true;
        }
        var frame = new LiquidLightFrame(Main.GameUpdateCount, automatic, inLiquid, busy,
            player.itemAnimation == 0 && player.itemTime == 0, slot >= 0,
            _light, near, spawned);
        var action = _policy.Tick(frame);
        if (action != LiquidLightAction.None && slot >= 0 && Lease(player, slot))
        {
            if (action == LiquidLightAction.Throw)
            {
                _pendingType = player.HeldItem.shoot;
                Before.Clear();
                for (int i = 0; i < Main.maxProjectiles; i++)
                {
                    var projectile = Main.projectile[i];
                    if (projectile != null && projectile.active && projectile.owner == player.whoAmI
                        && projectile.type == _pendingType) Before.Add(projectile.identity);
                }
                Cursor.AimPx(player.Center.X + player.direction * 32, player.Center.Y + 16);
                player.releaseUseItem = true;
                player.controlUseItem = true;
                _policy.Attempt(Main.GameUpdateCount);
            }
        }
        Publish(inLiquid, busy);
    }

    static void Publish(bool inLiquid, bool busy)
    {
        Volatile.Write(ref _status, JsonSerializer.Serialize(new
        {
            state = _policy.Reason, outcome = _policy.Outcome, thrown = _policy.Thrown,
            in_liquid = inLiquid, hand_busy = busy, holding = _leased, pending = _policy.Pending,
            tick = Main.GameUpdateCount, priority = "hand_work_before_liquid_light"
        }));
    }

    static bool Lease(Player player, int slot)
    {
        if (_leased) return player.selectedItem == _home && IsGlowstick(player.HeldItem);
        _previous = player.selectedItem; _from = -1; _displaced = null;
        _home = slot;
        if (slot >= 10)
        {
            _home = 9;
            for (int i = 0; i < 10; i++) if (player.inventory[i].IsAir) { _home = i; break; }
            _from = slot; _displaced = player.inventory[_home];
            InventorySwap.SwapSlots(slot, _home);
        }
        player.selectedItem = _home; _leased = true;
        return true;
    }

    public static void Reset()
    {
        if (Main.LocalPlayer != null) BeforeWork(Main.LocalPlayer);
        _policy = new LiquidLightPolicy(); Before.Clear(); _pendingType = -1;
        _haveLight = false; _light = null;
        _leased = false; _previous = _home = _from = -1; _displaced = null;
        Volatile.Write(ref _status, "{\"state\":\"dry\"}");
    }
}
