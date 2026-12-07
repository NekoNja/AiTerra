using System;
using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
    // Observation only. Never writes controls, velocity, position, or tiles.
    public sealed class RopeEntryTrace : ModPlayer
    {
        private static bool _active;
        private static int _col, _floorRow;
        private static ulong _intentTick;
        private static int _intentCount;
        private static readonly Dictionary<string, ulong> LastLogged = new();
        private static bool _guardSeen, _guardDown;
        private static ulong _guardTick;
        private static bool _lastPulley;

        public static void ResetTrace()
        {
            _active = false;
            _intentCount = 0;
            _guardSeen = false;
            _lastPulley = false;
            LastLogged.Clear();
        }

        // Call AFTER RopeDown writes controlDown, on each mouth-entry attempt.
        public static void Intent(Player p, int col, int floorRow)
        {
            if (!_active)
            {
                ResetTrace();
                _active = true;
                _col = col;
                _floorRow = floorRow;
            }
            _intentTick = Main.GameUpdateCount;
            _intentCount++;
            Sample("intent", p);
        }

        public static void BeforeGuard(Player p)
        {
            if (!ForPlayer(p)) return;
            _guardSeen = true;
            _guardTick = Main.GameUpdateCount;
            _guardDown = p.controlDown;
            Sample("guard-in", p);
        }

        public static void AfterGuard(Player p)
        {
            if (!ForPlayer(p)) return;
            if (_guardSeen && _guardTick == Main.GameUpdateCount && _guardDown != p.controlDown)
                Sample("guard-changed-down", p, force: true);
            Sample("guard-out", p);
        }

        public static void DryCollisionSample(string stage, Player p, bool fallThrough, bool ignorePlats)
            => Sample($"{stage}(fallThrough={fallThrough},ignorePlats={ignorePlats})", p);

        public override void PostUpdate()
        {
            if (!ForPlayer(Player)) return;
            bool attachedNow = Player.pulley && !_lastPulley;
            Sample(attachedNow ? "attached" : "post", Player, force: attachedNow);
            _lastPulley = Player.pulley;
        }

        public override void OnEnterWorld() => ResetTrace();

        public static void End(Player p, string outcome, string reason)
        {
            if (ForPlayer(p))
            {
                Sample("end", p, force: true);
                DiagLog.Write($"[rope-entry] result={outcome} reason={reason}");
            }
            ResetTrace();
        }

        private static bool ForPlayer(Player p)
            => _active && p != null && p.active && p == Main.LocalPlayer;

        private static void Sample(string stage, Player p, bool force = false)
        {
            if (!ForPlayer(p)) return;
            ulong tick = Main.GameUpdateCount;
            if (!force && LastLogged.TryGetValue(stage, out ulong previous) && tick - previous < 30)
                return;
            LastLogged[stage] = tick;

            float left = p.position.X, right = left + p.width;
            float bottom = p.position.Y + p.height;
            int l = (int)MathF.Floor(left / 16f);
            int r = (int)MathF.Floor((right - 0.001f) / 16f);
            bool solidFooting = false, flatSupport = false;
            var feetTiles = new StringBuilder();
            bool atMouthPlane = MathF.Abs(bottom - _floorRow * 16f) <= 0.25f;
            for (int x = l; x <= r; x++)
            {
                if (!InBounds(x, _floorRow)) continue;
                Tile t = Main.tile[x, _floorRow];
                bool live = t.HasUnactuatedTile;
                bool solid = live && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
                bool platform = live && TileID.Sets.Platforms[t.TileType];
                float overlap = MathF.Max(0f, MathF.Min(right, (x + 1) * 16f) - MathF.Max(left, x * 16f));
                bool flat = !t.IsHalfBlock && t.Slope == SlopeType.Solid
                    && (solid || (platform && t.TileFrameY == 0));
                solidFooting |= atMouthPlane && solid && overlap > 0f;
                flatSupport |= atMouthPlane && live && flat && overlap > 0f;
                if (feetTiles.Length != 0) feetTiles.Append(';');
                feetTiles.Append(FormattableString.Invariant(
                    $"x={x},type={(t.HasTile ? t.TileType : -1)},live={live},solid={solid},plat={platform},overlap={overlap:0.###},half={t.IsHalfBlock},slope={t.Slope}"));
            }

            DiagLog.Write(
                F($"[rope-entry] stage={stage} tick={tick} intent_this_tick={_intentTick == tick} attempts={_intentCount} col={_col} floor={_floorRow} ") +
                F($"origin=({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}) pos=({left:0.###},{p.position.Y:0.###}) size=({p.width},{p.height}) ") +
                F($"bottomY={bottom:0.###} floorDelta={bottom - _floorRow * 16f:0.###} centerX={p.Center.X:0.###} vel=({p.velocity.X:0.###},{p.velocity.Y:0.###}) ") +
                F($"pulley={p.pulley} pulleyDir={p.pulleyDir} on_ground_vy={p.velocity.Y == 0f} flat_support={flatSupport} solid_footing={solidFooting} ") +
                F($"down={p.controlDown} up={p.controlUp} jump={p.controlJump} left={p.controlLeft} right={p.controlRight} releaseDown={p.releaseDown} ") +
                F($"gravDir={p.gravDir} mounted={p.mount.Active} grappling={p.grappling[0]} ropeCount={p.ropeCount} frozen={p.frozen} webbed={p.webbed} stoned={p.stoned} wet={p.wet} ") +
                F($"mouthTile=[{TileAt(_col, _floorRow)}] ropeTopTile=[{TileAt(_col, _floorRow + 1)}] feet=[{feetTiles}]"));
        }

        private static string F(FormattableString value) => FormattableString.Invariant(value);

        private static string TileAt(int x, int y)
        {
            if (!InBounds(x, y)) return "out_of_world";
            Tile t = Main.tile[x, y];
            return $"{x},{y},type={(t.HasTile ? t.TileType : -1)},live={t.HasUnactuatedTile},frameY={t.TileFrameY},half={t.IsHalfBlock},slope={t.Slope}";
        }

        private static bool InBounds(int x, int y)
            => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;
    }

    // Vanilla caches controlDown before PreUpdateMovement. Observe the actual
    // collision arguments as well; changing the field later is not conclusive.
    public sealed class RopeEntryCollisionTrace : ModSystem
    {
        public override void Load() => On_Player.DryCollision += TraceDryCollision;

        public override void Unload()
        {
            On_Player.DryCollision -= TraceDryCollision;
            RopeEntryTrace.ResetTrace();
        }

        private static void TraceDryCollision(On_Player.orig_DryCollision original, Player p,
            bool fallThrough, bool ignorePlats)
        {
            RopeEntryTrace.DryCollisionSample("dry-in", p, fallThrough, ignorePlats);
            try { original(p, fallThrough, ignorePlats); }
            finally { RopeEntryTrace.DryCollisionSample("dry-out", p, fallThrough, ignorePlats); }
        }
    }
}
