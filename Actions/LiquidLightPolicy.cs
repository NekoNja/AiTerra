using System;

namespace AiTerra;

public enum LiquidLightAction { None, Hold, Throw }
public readonly record struct LiquidLightFrame(uint Tick, bool Automatic, bool InLiquid, bool HandBusy,
    bool HandReady, bool HasGlowsticks, float? Light, bool NearbyGlowstick, bool SpawnConfirmed);

// Underwater light yields to ALL hand work, including combat. Throw requests wait for a genuinely free hand.
public sealed class LiquidLightPolicy
{
    bool _inside, _darkWater, _wantThrow, _pending, _haveCooldown;
    uint _entered, _attempt, _cooldown;
    public string Reason { get; private set; } = "dry";
    public string Outcome { get; private set; } = "idle";
    public int Thrown { get; private set; }
    public bool Pending => _pending;

    public LiquidLightAction Tick(in LiquidLightFrame f)
    {
        if (!f.Automatic || !f.InLiquid)
        {
            _inside = _darkWater = _wantThrow = _pending = false;
            Reason = f.Automatic ? "dry" : "disabled_or_manual";
            return LiquidLightAction.None;
        }
        if (!_inside) { _inside = true; _entered = f.Tick; }
        if (!_darkWater && f.Light is { } light && float.IsFinite(light) && light < LightingController.Dark)
        { _darkWater = true; _wantThrow = true; }
        if (_pending)
        {
            if (f.SpawnConfirmed)
            {
                Thrown++; _pending = false; _wantThrow = false;
                _cooldown = f.Tick; _haveCooldown = true; Outcome = "thrown";
            }
            else if (unchecked(f.Tick - _attempt) >= 60)
            {
                _pending = false; _wantThrow = false;
                _cooldown = f.Tick; _haveCooldown = true; Outcome = "throw_unconfirmed";
            }
            else { Reason = "verifying_projectile"; return LiquidLightAction.None; }
        }
        if (f.HandBusy)
        {
            if (_darkWater && !f.NearbyGlowstick) _wantThrow = true;
            Reason = "yielding_to_hand_work";
            return LiquidLightAction.None;
        }
        if (!f.HasGlowsticks) { Reason = "no_glowsticks"; return LiquidLightAction.None; }
        if (!f.HandReady) { Reason = "waiting_item_animation"; return LiquidLightAction.None; }
        bool cooldown = _haveCooldown && unchecked(f.Tick - _cooldown) < 600;
        if (_wantThrow && !f.NearbyGlowstick && !cooldown && unchecked(f.Tick - _entered) >= 24)
        { Reason = "throw_at_free_hand_gap"; return LiquidLightAction.Throw; }
        Reason = f.NearbyGlowstick ? "holding_near_existing_glowstick" : "holding_glowstick";
        return LiquidLightAction.Hold;
    }

    public void Attempt(uint tick)
    {
        _pending = true; _attempt = tick; Outcome = "throw_started";
    }
}
