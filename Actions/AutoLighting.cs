using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace AiTerra;

// Runs only on the game thread. HTTP queues switches and reads immutable published JSON.
public sealed class AutoLighting : ModSystem
{
    const string Owner = "lighting";
    const Ax Axes = Ax.Move | Ax.Jump | Ax.Vertical | Ax.Use;
    static LightingController _controller = new();
    static readonly GameHost Host = new();
    static int _enabled = 1, _request;
    static uint _lightTick;
    static bool _haveLight;
    static float? _light, _lightRaw;
    // 【判亮度时扣掉光宠物的光】(11-22 主播:AI 娘白龙光宠物让人一直以为很亮,专家档几乎没插过火把)。画面照常亮,见 PetLight。
    // /lighting {"exclude_pet_light":false} 关掉,回到按实测亮度判
    static int _excludePet = 1;
    public static bool ExcludePetLight => Volatile.Read(ref _excludePet) != 0;
    public static void SetExcludePetLight(bool on) => Volatile.Write(ref _excludePet, on ? 1 : 0);
    static string _status = "{\"enabled\":true,\"state\":\"observing\",\"priority\":[\"lighting\",\"navigation\",\"combat\"]}";
    static string _candidates = "{\"candidates\":[]}";
    public static bool Enabled => Volatile.Read(ref _enabled) != 0;
    public static bool Pending => _controller.Pending;
    // 寻路在边与边之间让不让出一帧给插火把(11-23):排着队、而且现在刹得住(Acquire 要 SafeBrakeFloor)才让。
    // 以前只看 Pending,跑得快刹不住时插火把接不了手,寻路却每格都松一帧键,冲刺速度涨不上去(疾旋鼬地表卡在 4 左右)
    public static bool CanBorrowNow => _controller.Pending && Host.CanBrakeHere();
    public static bool OwnsControls => _controller.OwnsControls;
    public static void SetEnabled(bool on) => Volatile.Write(ref _enabled, on ? 1 : 0);
    public static void Request() => Interlocked.Exchange(ref _request, 1);
    public static string StatusJson() => Volatile.Read(ref _status);
    public static string CandidatesJson() => Volatile.Read(ref _candidates);

    public static void Stop()
    {
        _controller.Stop(Host, "stopped");
        LiquidLighting.Reset();
        Interlocked.Exchange(ref _request, 0);
        Publish();
    }

    public override void OnWorldLoad() => Reset();
    public override void OnWorldUnload() => Reset();
    public override void Unload() => Reset();
    static void Reset()
    {
        Stop();
        _controller = new LightingController();
        Host.Reset(); _haveLight = false; _light = _lightRaw = null;
        PetLight.Reset();
        Volatile.Write(ref _candidates, "{\"candidates\":[]}");
        Publish();
    }

    public static bool Update(Player player)
    {
        try
        {
            bool automatic = Enabled && !Manual.On && AgentNetwork.CanAutomate
                && player.active && !player.dead && !Main.gameMenu && !Main.gamePaused && !InventoryUi.HumanHandling(player)
                && !LiquidLighting.InLiquid(player)
                && !player.noBuilding;   // 撒旦军队的不能建造区里原版放不上火把,别白试
            if (Interlocked.Exchange(ref _request, 0) != 0 && automatic) _controller.Request();
            if (!_haveLight || unchecked(Main.GameUpdateCount - _lightTick) >= LightingController.SampleTicks)
            {
                var sample = LightingPerception.Capture(player, ExcludePetLight);
                _light = sample.Available ? sample.MeanBrightness : null;
                var raw = ExcludePetLight ? LightingPerception.Capture(player) : sample;
                _lightRaw = raw.Available ? raw.MeanBrightness : null;
                _lightTick = Main.GameUpdateCount; _haveLight = true;
            }
            Host.FinishRestore();
            var frame = new LightFrame(Main.GameUpdateCount, automatic, Grounded(player)
                && !player.mount.Active && player.grappling[0] < 0,
                CriticalBusy(), player.itemAnimation == 0 && player.itemTime == 0,
                player.velocity.X, (int)(player.Center.X / 16f), (int)(player.Center.Y / 16f),
                _light, IsTorch(player.HeldItem));
            bool owns = _controller.Tick(frame, Host);
            Publish();
            return owns;
        }
        catch (Exception error)
        {
            Stop();
            DiagLog.Write($"[lighting] {error.GetType().Name}: {error.Message}");
            return false;
        }
    }

    // Vy == 0 also occurs at a jump apex. Probe actual collision, including platforms and slopes.
    static bool Grounded(Player player) => player.velocity.Y == 0f && !player.pulley && player.gravDir == 1f
        && Collision.TileCollision(player.position, new Vector2(0, 2), player.width, player.height).Y < 1f;

    static void Publish()
    {
        Volatile.Write(ref _status, JsonSerializer.Serialize(new
        {
            enabled = Enabled, state = _controller.State, reason = _controller.Reason,
            pending = Pending, owns_controls = OwnsControls, outcome = _controller.Outcome,
            light = _light, light_raw = _lightRaw, exclude_pet_light = ExcludePetLight,
            pet_light = new { source = PetLight.Source, recent = PetLight.Recent, decay = PetLight.Decay() },
            cooldown_ticks = LightingController.CooldownTicks,
            before = _controller.Before, after = _controller.After,
            target = _controller.Target, placed = _controller.Placed,
            tick = Main.GameUpdateCount, priority = new[] { "lighting", "navigation", "combat" },
            liquid = JsonSerializer.Deserialize<JsonElement>(LiquidLighting.StatusJson())
        }));
    }

    // Existing atomic actions finish before we borrow the hand. A nav2 edge exposes safe boundaries explicitly.
    static bool CriticalBusy() => ItemUseCoordinator.IsActive || PlaceAction.IsRunning || MineCoordinator.IsActive
        || PillarUp.IsRunning || RopeDown.IsRunning || SkyElevator.IsRunning || RopeLadder.IsRunning || HopUp.IsRunning
        || HellAssist.IsRunning   // 11-12:帮挖直通车的人顺绳上下也别插(井里火把由挖井的 RopeDown 管,一口井一套)
        || DropDown.IsRunning || PlatformDown.IsRunning || PlaceWalls.IsRunning || WalkPlace.IsRunning
        || PlaceAnywhere.IsRunning || BridgeBuilder.IsRunning || SettleAt.IsRunning
        || !Nav.Game.NavRunner.CanYieldForLighting || Combat.HoldsHand || AgentHold.HoldsHand || ItemUseCoordinator.HoldsHand || Recall.IsRunning
        || PetBank.IsRunning   // 11-19 克 bug 18:插火把一挥手,小鲸鱼就放下、存钱罐关上
        // 【模板盖房时不插火把】(主播 11-10:"火把要最后放置,不然就会被挖掉")。盖床房途中自动照明往椅子位置插了一支,
        // 椅子放不上,续做清场又把它挖了。模板自己的火把排在家具后面最后放
        || TemplateBuild.IsRunning || SpawnHouse.IsRunning;

    public static bool IsTorch(Item item) => item != null && !item.IsAir && item.stack > 0
        && item.createTile >= 0 && item.createTile < TileID.Sets.Torch.Length && TileID.Sets.Torch[item.createTile];

    sealed class GameHost : ILightingHost
    {
        readonly Dictionary<(int, int, int), uint> _rejected = new();
        int _previousSlot = -1;
        int _borrowedFrom = -1, _home = -1;
        Item _displaced;
        bool _restore, _wantRestore, _navBorrowed;
        Player P => Main.LocalPlayer;

        public void Reset()
        {
            _rejected.Clear(); _previousSlot = _borrowedFrom = _home = -1;
            _displaced = null; _restore = _wantRestore = _navBorrowed = false;
        }

        public bool Choose(out TorchSpot spot, out string reason)
        {
            spot = default;
            var items = Enumerable.Range(0, Math.Min(50, P.inventory.Length))
                .Where(i => IsTorch(P.inventory[i])).OrderByDescending(i => P.inventory[i].stack).ToArray();
            if (items.Length == 0) { reason = "no_torches"; PublishCandidates(Array.Empty<TorchSpot>()); return false; }
            var found = new List<TorchSpot>();
            int cx = (int)(P.Center.X / 16f), cy = (int)(P.Center.Y / 16f);
            for (int y = Math.Max(1, cy - 20); y <= Math.Min(Main.maxTilesY - 2, cy + 20); y++)
                for (int x = Math.Max(1, cx - 20); x <= Math.Min(Main.maxTilesX - 2, cx + 20); x++)
                {
                    foreach (int slot in items)
                    {
                        var item = P.inventory[slot];
                        if (_rejected.TryGetValue((x, y, item.type), out uint at)
                            && unchecked(Main.GameUpdateCount - at) < 600) continue;
                        var candidate = new TorchSpot(x, y, item.type, slot, Math.Abs(x - cx) + Math.Abs(y - cy));
                        if (!CanPlace(candidate)) continue;
                        found.Add(candidate with { Cost = candidate.Cost + SpacingPenalty(x, y) });
                        break;
                    }
                }
            found.Sort((a, b) => a.Cost.CompareTo(b.Cost));
            PublishCandidates(found);
            if (found.Count == 0) { reason = "no_reachable_spot"; return false; }
            spot = found[0]; reason = ""; return true;
        }

        static void PublishCandidates(IEnumerable<TorchSpot> spots) => Volatile.Write(ref _candidates,
            JsonSerializer.Serialize(new { tick = Main.GameUpdateCount, candidates = spots.Take(32).ToArray() }));

        // Nearby lamps are a preference only: a lamp behind a wall must not veto useful lighting.
        static float SpacingPenalty(int x, int y)
        {
            for (int dx = -6; dx <= 6; dx++)
                for (int dy = -4; dy <= 4; dy++)
                {
                    if (!Predicates.InBounds(x + dx, y + dy)) continue;
                    var t = Main.tile[x + dx, y + dy];
                    if (t.HasTile && TileID.Sets.Torch[t.TileType]
                        && Collision.CanHitLine(new Vector2(x * 16 + 8, y * 16 + 8), 1, 1,
                            new Vector2((x + dx) * 16 + 8, (y + dy) * 16 + 8), 1, 1)) return 3f;
                }
            return 0;
        }

        public bool CanPlace(TorchSpot spot)
        {
            if (!Predicates.InBounds(spot.X, spot.Y)) return false;
            var item = P.inventory.FirstOrDefault(i => IsTorch(i) && i.type == spot.ItemId);
            if (item == null || !Reach.CanPlaceWith(P, spot.X, spot.Y, item)) return false;
            var tile = Main.tile[spot.X, spot.Y];
            // V1 selects empty cells; it never mines furniture, trees, or cuts a navigation rope.
            if (tile.HasTile || tile.LiquidAmount > 0 || ReservedForRope(spot.X, spot.Y) || Blueprints.Protects(spot.X, spot.Y)
                || TemplateBuild.InSite(spot.X, spot.Y)) return false;
            if (P.Hitbox.Intersects(new Rectangle(spot.X * 16, spot.Y * 16, 16, 16))) return false;
            var data = TileObjectData.GetTileData(item.createTile, item.placeStyle);
            if (data == null) return false; // unknown placement semantics are not advertised as legal
            return TileObject.CanPlace(spot.X, spot.Y, item.createTile, item.placeStyle, P.direction, out _, onlyCheck: true)
                && TileLoader.CanPlace(spot.X, spot.Y, item.createTile);
        }

        static bool ReservedForRope(int x, int y)
        {
            if (Nav.Game.NavRunner.ReservesForLighting(x, y)) return true;
            // Keep existing rope shafts extendable, including the unfilled gap just beyond a rope end.
            for (int dy = -6; dy <= 6; dy++)
            {
                if (!Predicates.InBounds(x, y + dy)) continue;
                var tile = Main.tile[x, y + dy];
                if (tile.HasTile && Main.tileRope[tile.TileType]) return true;
            }
            return false;
        }

        public bool Acquire()
        {
            if (!SafeBrakeFloor()) return false;
            // Do not cancel navigation goals. Abort only the safe current executor; resume with a fresh plan.
            AutomationPriority.YieldCombat();
            Nav.Game.NavRunner.PauseForLighting();
            _navBorrowed = Nav.Game.NavRunner.IsActive;
            if (!AxisLock.Take(Owner, Axes, () => OwnsControls))
            { if (_navBorrowed) Nav.Game.NavRunner.ResumeAfterLighting(); _navBorrowed = false; return false; }
            _previousSlot = P.selectedItem;
            _borrowedFrom = _home = -1; _displaced = null;
            _restore = _wantRestore = false;
            return true;
        }

        public bool IsPlaced(TorchSpot spot)
        {
            var tile = Main.tile[spot.X, spot.Y];
            return tile.HasTile && TileID.Sets.Torch[tile.TileType];
        }

        public void Hold(TorchSpot spot, bool use)
        {
            P.controlLeft = P.controlRight = P.controlJump = P.controlDown = P.controlUp = false;
            P.controlUseItem = P.controlUseTile = P.controlHook = false;
            if (_wantRestore) RestoreHand();
            // Brake without reversing towards a cliff: ground friction is bounded by the controller deadline.
            if (!use || P.itemAnimation != 0 || P.itemTime != 0) return;
            int slot = -1;
            for (int i = 0; i < Math.Min(50, P.inventory.Length); i++)
                if (IsTorch(P.inventory[i]) && P.inventory[i].type == spot.ItemId) { slot = i; break; }
            if (slot < 0) return;
            if (slot >= 10)
            {
                _home = 0;
                for (int i = 0; i < 10; i++) if (P.inventory[i].IsAir) { _home = i; break; }
                _borrowedFrom = slot; _displaced = P.inventory[_home];
                InventorySwap.SwapSlots(slot, _home);
                slot = _home;
            }
            _home = slot;
            P.selectedItem = slot;
            Cursor.AimTile(spot.X, spot.Y);
            P.releaseUseItem = true;
            P.controlUseItem = true;
        }

        public void RestoreHand()
        {
            _wantRestore = true;
            if (_restore || _previousSlot < 0 || P.itemAnimation != 0 || P.itemTime != 0) return;
            bool stillSelected = _home < 0 || P.selectedItem == _home;
            if (_borrowedFrom >= 0 && ReferenceEquals(P.inventory[_borrowedFrom], _displaced))
                InventorySwap.SwapSlots(_borrowedFrom, _home);
            if (stillSelected) P.selectedItem = _previousSlot;
            _restore = true;
        }

        public void FinishRestore()
        {
            if (_wantRestore && !_restore) RestoreHand();
        }

        public bool CanBrakeHere() => P != null && SafeBrakeFloor();
        bool SafeBrakeFloor()
        {
            // Do not coast over an edge while borrowing controls from a walking route.
            // 站稳不动就没有"滑出去"的问题(11-30 天顶:传送/贴墙后人身子压进墙 2 像素,SolidCollision 一直真,
            // 黑处站着永远 waiting_control_owner 插不上火把,DarkGuard 只能 4 秒举一次火把循环)
            if (Math.Abs(P.velocity.X) < 0.1f && P.velocity.Y == 0f) return true;
            float distance = P.velocity.X * P.velocity.X / (2f * Math.Max(0.02f, P.runSlowdown)) + 16f;
            if (distance > 160f) return false;
            int dir = Math.Sign(P.velocity.X);
            for (float dx = 0; dx <= distance; dx += 4)
            {
                var position = P.position + new Vector2(dx * dir, 0);
                if (Collision.SolidCollision(position, P.width, P.height)
                    || Collision.TileCollision(position, new Vector2(0, 2), P.width, P.height).Y >= 1f) return false;
            }
            return true;
        }

        public void Release()
        {
            RestoreHand();
            AxisLock.Release(Owner);
            if (_navBorrowed) Nav.Game.NavRunner.ResumeAfterLighting();
            _navBorrowed = false;
        }
        public void Reject(TorchSpot spot, uint tick)
        {
            if (_rejected.Count > 256) _rejected.Clear();
            _rejected[(spot.X, spot.Y, spot.ItemId)] = tick;
        }
    }
}
