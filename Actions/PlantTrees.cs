using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
    public sealed class PlantTrees : ModSystem
    {
        enum Phase { Idle, Next, Walking, Placing }
        static Phase _phase;
        static readonly Queue<TreeSite> _queue = new();
        static readonly List<object> _placed = new(), _skipped = new();
        static TreeSite _site;
        static PlaceRequest _place;
        static int _wanted, _spacing, _headroom, _ticks, _phaseTicks, _navId;
        static string _outcome = "idle", _reason = "";
        public static string OutcomeNow => _outcome;   // 11-24 给 TaskWatcher 报 task_done
        public static string ReasonNow => _reason;
        public static bool IsRunning => _phase != Phase.Idle;
        public static string StatusJson() => JsonSerializer.Serialize(new { outcome = _outcome, running = IsRunning, reason = _reason, planted = _placed.Count, wanted = _wanted, remaining = _queue.Count, phase = _phase.ToString(), sites = _placed.ToArray(), skipped = _skipped.ToArray() });
        static int AcornSlot() => Array.FindIndex(Main.LocalPlayer.inventory, 0, 58, i => i != null && !i.IsAir && i.type == ItemID.Acorn);

        public static bool Start(List<TreeSite> sites, int count, int spacing, int headroom, out string why)
        {
            why = "";
            if (IsRunning || PlaceCoordinator.IsActive || ItemUseCoordinator.IsActive) { why = "hand_busy"; return false; }
            if (AcornSlot() < 0) { why = "no_acorn"; return false; }
            var accepted = sites.Where(s => s.plantable && s.growth_clear).ToList();
            if (accepted.Count == 0) { why = "no_plantable_grass"; return false; }
            Harvest.Stop(); RecedingNav.Stop();
            _queue.Clear(); foreach (var s in accepted) _queue.Enqueue(s);
            _placed.Clear(); _skipped.Clear(); _wanted = count; _spacing = spacing; _headroom = headroom;
            _ticks = _phaseTicks = _navId = 0; _place = null; _outcome = "running"; _reason = ""; _phase = Phase.Next;
            return true;
        }
        static void Finish(string outcome, string reason)
        {
            if (_place != null && ReferenceEquals(PlaceCoordinator.Active, _place)) PlaceCoordinator.Stop();
            if (_navId != 0 && NavRunner.CurrentId == _navId && NavRunner.IsActive) NavRunner.Cancel();
            _phase = Phase.Idle; _outcome = outcome; _reason = reason; _navId = 0; _place = null;
        }
        public static void Stop() { if (IsRunning) Finish("stopped", "requested"); }
        public override void OnWorldUnload() => Stop();
        public override void Unload() => Stop();
        static void Skip(string why) { _skipped.Add(new { x = _site.x, soil_y = _site.soil_y, reason = why }); _phase = Phase.Next; _phaseTicks = 0; _navId = 0; }
        static void Use()
        {
            var p = Main.LocalPlayer; int slot = AcornSlot();
            if (slot < 0) { Finish(_placed.Count > 0 ? "partial" : "failed", "no_acorn"); return; }
            var fresh = TreeSites.Check(_site.x, _site.soil_y, _spacing, _headroom);
            if (!fresh.plantable || !fresh.growth_clear) { Skip(fresh.reason.Length > 0 ? fresh.reason : fresh.growth_reason); return; }
            int x = _site.x, y = _site.target_y;
            if (!Reach.CanPlaceWith(p, x, y, p.inventory[slot]))
            {
                _navId = NavRunner.ReserveId();
                NavRunner.Go(_navId, new ReachTile(new TilePos(x, y)), rangeBoost: p.inventory[slot].tileBoost - 1, noDig: true);
                _phase = Phase.Walking; _phaseTicks = 0; return;
            }
            var request = new PlaceRequest { Dx = x - (int)MathF.Floor(p.Center.X / 16), Dy = y - ((int)MathF.Ceiling(p.Bottom.Y / 16) - 1), Slot = slot, RemainingFrames = 120 };
            if (!PlaceCoordinator.TryStart(request, out string why)) { Skip(why); return; }
            _place = request; _phase = Phase.Placing; _phaseTicks = 0;
        }
        public static void Tick()
        {
            if (!IsRunning) return;
            var p = Main.LocalPlayer;
            if (p == null || !p.active || p.dead) { Finish("failed", "player_unavailable"); return; }
            if (++_ticks > 18000) { Finish(_placed.Count > 0 ? "partial" : "failed", "script_timeout"); return; }
            _phaseTicks++;
            if (_phase == Phase.Next)
            {
                if (_placed.Count >= _wanted) { Finish("done", ""); return; }
                if (_queue.Count == 0) { Finish(_placed.Count > 0 ? "partial" : "failed", "sites_exhausted"); return; }
                _site = _queue.Dequeue(); Use(); return;
            }
            if (_phase == Phase.Walking)
            {
                if (NavRunner.CurrentId != _navId) { Finish("stopped", "navigation_superseded"); return; }
                if (_phaseTicks > 1800) { NavRunner.Cancel(); Skip("walk_timeout"); return; }
                if (NavRunner.Busy) return;
                if (!Reach.CanPlaceWith(p, _site.x, _site.target_y, p.inventory[Math.Max(0, AcornSlot())])) { Skip("unreachable_without_building"); return; }
                _navId = 0; Use(); return;
            }
            if (_phase == Phase.Placing)
            {
                if (ReferenceEquals(PlaceCoordinator.Active, _place)) return;
                var tile = Main.tile[_site.x, _site.target_y];
                if (tile.HasTile && tile.TileType == TileID.Saplings)
                { _placed.Add(new { x = _site.x, soil_y = _site.soil_y, target_y = _site.target_y }); _phase = Phase.Next; _phaseTicks = 0; _place = null; }
                else Skip("placement_not_observed");
            }
        }
    }
}
