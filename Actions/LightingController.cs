using System;

namespace AiTerra;

// No Terraria dependency: the same state machine drives the game and the offline scenarios.
public readonly record struct TorchSpot(int X, int Y, int ItemId, int Slot, float Cost);
public readonly record struct LightFrame(uint Tick, bool Automatic, bool Grounded, bool Busy,
    bool HandReady, float Vx, int X, int Y, float? Light, bool HoldingTorch);

public interface ILightingHost
{
    bool Choose(out TorchSpot spot, out string reason);
    bool Acquire();
    bool CanPlace(TorchSpot spot);
    bool IsPlaced(TorchSpot spot);
    void Hold(TorchSpot spot, bool use);
    void RestoreHand();
    void Release();
    void Reject(TorchSpot spot, uint tick);
}

public sealed class LightingController
{
    // CooldownTicks:每次插完(或放弃)之后至少 3 秒才借下一次手(11-22 主播:防占手,要 3 秒 cd;原来 2 秒)
    public const int SampleTicks = 12, DarkTicks = 24, CooldownTicks = 180;
    public const float Dark = 35, Bright = 50;
    const int BrakeLimit = 45, PlaceLimit = 90, VerifyTicks = 24;
    enum Phase { Observe, Brake, Place, Verify }
    Phase _phase;
    bool _haveTick, _haveSample, _haveCooldown, _need;
    uint _lastTick, _sampleTick, _phaseTick, _cooldownTick;
    int _darkTicks, _stable;
    float? _before;
    int _startX, _startY, _suppressX, _suppressY;
    bool _suppress;
    TorchSpot _spot;

    public bool Pending => _need;
    public bool OwnsControls => _phase != Phase.Observe;
    public string State => _phase == Phase.Observe ? (_need ? "waiting" : "observing") : _phase.ToString().ToLowerInvariant();
    public string Reason { get; private set; } = "";
    public string Outcome { get; private set; } = "idle";
    public float? Before => _before;
    public float? After { get; private set; }
    public int Placed { get; private set; }
    public TorchSpot? Target => OwnsControls ? _spot : null;

    public void Request() { _need = true; _suppress = false; } // still obeys manual mode, cooldown and feasibility

    public void Stop(ILightingHost host, string reason)
    {
        if (OwnsControls) host.Release();
        _phase = Phase.Observe;
        _need = false;
        _darkTicks = 0;
        _haveSample = false;
        Reason = reason;
    }

    // true means lower-priority navigation/combat must not write inputs this tick.
    public bool Tick(in LightFrame f, ILightingHost host)
    {
        if (_haveTick && f.Tick == _lastTick) return OwnsControls;
        _haveTick = true;
        _lastTick = f.Tick;
        if (!f.Automatic) { Stop(host, "disabled_or_manual"); return false; }

        if (OwnsControls)
        {
            if (!f.Grounded || f.Busy)
            {
                End(host, f, "interrupted", true);
                return false; // a displaced player immediately resumes the airborne/safety executor
            }
            switch (_phase)
            {
                case Phase.Brake:
                    if (Age(f.Tick, _phaseTick) > BrakeLimit) return End(host, f, "brake_timeout", true);
                    _stable = Math.Abs(f.Vx) < 0.1f && f.HandReady ? _stable + 1 : 0;
                    if (_stable >= 3)
                    {
                        if (!host.CanPlace(_spot)) return End(host, f, "target_changed", true);
                        _phase = Phase.Place;
                        _phaseTick = f.Tick;
                    }
                    host.Hold(_spot, false);
                    return true;
                case Phase.Place:
                    if (host.IsPlaced(_spot))
                    {
                        Placed++;
                        Outcome = "placed";
                        host.RestoreHand();
                        _phase = Phase.Verify;
                        _phaseTick = f.Tick;
                    }
                    else
                    {
                        if (Age(f.Tick, _phaseTick) >= PlaceLimit) return End(host, f, "not_placed", true);
                        if (!host.CanPlace(_spot)) return End(host, f, "target_changed", true);
                        host.Hold(_spot, f.HandReady);
                        return true;
                    }
                    break;
                case Phase.Verify:
                    if (Age(f.Tick, _phaseTick) >= VerifyTicks)
                    {
                        After = f.Light;
                        bool comparable = _before.HasValue && After.HasValue && !f.HoldingTorch
                            && Math.Abs(f.X - _startX) + Math.Abs(f.Y - _startY) <= 1;
                        string result = !comparable ? "placed_effect_unknown"
                            : After.Value >= Bright || After.Value - _before.Value >= 5 ? "placed_lit" : "placed_low_gain";
                        // No repeated torch carpet when lighting is delayed, occluded or has no useful gain.
                        _suppress = result != "placed_lit";
                        _suppressX = f.X; _suppressY = f.Y;
                        return End(host, f, result, false);
                    }
                    break;
            }
            host.Hold(_spot, false);
            return true;
        }

        if (_haveCooldown && Age(f.Tick, _cooldownTick) < CooldownTicks) return false;
        if (_suppress
            && Math.Abs(f.X - _suppressX) + Math.Abs(f.Y - _suppressY) < 6)
        { Reason = "local_low_gain_backoff"; return false; }
        if (!f.Light.HasValue || !float.IsFinite(f.Light.Value))
        { _darkTicks = 0; _haveSample = false; Reason = "light_unavailable"; return false; }
        if (!_haveSample || Age(f.Tick, _sampleTick) >= SampleTicks)
        {
            int elapsed = _haveSample ? Math.Min(SampleTicks, (int)Age(f.Tick, _sampleTick)) : 0;
            _sampleTick = f.Tick; _haveSample = true;
            if (f.Light.Value < Dark) _darkTicks += elapsed;
            else _darkTicks = 0;
            if (f.Light.Value >= Bright) _need = false;
            if (_darkTicks >= DarkTicks) _need = true;
        }
        if (!_need) { Reason = "bright_enough"; return false; }
        if (!f.Grounded || f.Busy) { Reason = "waiting_safe_point"; return false; }
        if (!host.Choose(out var spot, out var reason))
        {
            Reason = reason; _cooldownTick = f.Tick; _haveCooldown = true;
            _need = false; _darkTicks = 0; _haveSample = false;
            return false;
        }
        if (!host.Acquire()) { Reason = "waiting_control_owner"; return false; }
        _spot = spot; _before = f.HoldingTorch ? null : f.Light; After = null;
        _startX = f.X; _startY = f.Y;
        _phase = Phase.Brake; _phaseTick = f.Tick; _stable = 0;
        Outcome = "running"; Reason = "";
        host.Hold(_spot, false);
        return true;
    }

    bool End(ILightingHost host, in LightFrame f, string result, bool rejected)
    {
        if (rejected) host.Reject(_spot, f.Tick);
        if (f.Grounded && !f.Busy) host.Hold(_spot, false);
        host.Release();
        _phase = Phase.Observe; _need = false; _darkTicks = 0; _haveSample = false;
        _cooldownTick = f.Tick; _haveCooldown = true;
        Outcome = result; Reason = result;
        return true; // reserve the release frame; no combat item swap during the final placement animation
    }

    static uint Age(uint now, uint then) => unchecked(now - then);
}
