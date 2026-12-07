using System;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 走廊里的一段翅膀巡航(CruiseSim 规划的):按住跳飞起来、滑翔、到点反向刹车、松手落下。
    // 每帧用 CruiseSim.Decide/Keys 按人的真实位置和速度决定按什么,和仿真同一份规则:
    // 前面有挡还有飞行时间就原地往上爬(ClimbOver),飞行时间用完就朝前面打钩爪补满(挂上那帧松跳、下一帧按跳脱钩)。
    // 移动键全归这里;落地(竖直速度连续两帧是 0、没挂着钩爪)就算完,落在哪由 NavRunner 接着走下一段
    public sealed class CruiseFlight
    {
        const int LandTicks = 2;
        // 钩头比仿真多飞这么多帧还没挂上就算没钩到,接着滑
        const int HookGraceTicks = 12;

        readonly CruisePlan _plan;
        readonly NavProfile _profile;
        public readonly int TargetIndex;
        CruisePhase _phase;
        int _ticks, _still, _refuels, _nextTry, _hookStage, _hookDeadline, _refuelsDone;
        int _dir;   // 横飞方向:贴墙爬升升的时候按人和目标的位置变(CruiseSim.ClimbDir),普通巡航就是 Plan.Dir
        bool _armed;
        CruisePhase _lastPhase;
        readonly System.Text.StringBuilder _hoverLog = new();

        public string Why { get; private set; } = "";
        // 进出悬停的帧号和位置(落地日志用,空 = 没悬停过)
        public string HoverLog => _hoverLog.ToString();
        public CruisePlan Plan => _plan;
        public CruisePhase Phase => _phase;
        public int Refuels => _refuelsDone;
        public bool Hooking => _hookStage != 0;
        public bool FiredHook => _refuels > 0;   // 打过补翅膀的钩(挂没挂上都算)

        public CruiseFlight(CruisePlan plan, NavProfile profile, int targetIndex)
        {
            _plan = plan;
            _profile = profile;
            TargetIndex = targetIndex;
            _phase = plan.RiseTicks > 0 || plan.RiseToRow >= 0 ? CruisePhase.Rise : CruisePhase.Climb;
            _dir = plan.Dir;
            _lastPhase = _phase;
        }

        int _dropLog, _mountWait, _mountTries;
        // 还能飞多少帧:翅膀看 wingTime;羽翼史莱姆看坐骑飞行计数(tML 160 每帧 -2 → 折成 80 帧;Port145 开着 80 每帧 -1,见 Port145Compat)
        float WingLeft(Player p) => _profile.Pillion ? Port145Compat.PillionFlyFramesLeft(p) : p.wingTime;

        // 脚下那一行只有平台(没有实心块托着)
        static bool OnPlatformOnly(Player p)
        {
            int feet = NavSnapshot.FeetRowOf(p);
            int l = (int)(p.position.X / 16f), r = (int)((p.position.X + p.width - 1f) / 16f);
            bool plat = false;
            for (int c = l; c <= r; c++)
            {
                if (c < 0 || c >= Main.maxTilesX || feet + 1 >= Main.maxTilesY) continue;
                var t = Main.tile[c, feet + 1];
                if (!t.HasTile) continue;
                if (Terraria.ID.TileID.Sets.Platforms[t.TileType]) plat = true;
                else if (Main.tileSolid[t.TileType]) return false;
            }
            return plat;
        }

        // 0 = 还在飞,1 = 落地了,-1 = 失败(Why 里写原因)
        public int Tick(Player p)
        {
            p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlJump = false;
            p.controlHook = false;
            // 骑羽翼史莱姆飞(11-18):先骑上、站在地上等一下(原版落地才把飞行计数回满),再起飞
            if (_profile.Pillion && !_armed)
            {
                if (!(p.mount.Active && p.mount.Type == Terraria.ID.MountID.QueenSlime))
                {
                    if (p.mount.Active) { Why = $"骑着别的坐骑 {p.mount.Type}"; return -1; }
                    if (_mountWait++ % 4 == 0)
                    {
                        if (++_mountTries > 3) { Why = "pillion_mount 骑不上(头顶有东西?)"; return -1; }
                        if (p.mount.CanMount(Terraria.ID.MountID.QueenSlime, p)) p.mount.SetMount(Terraria.ID.MountID.QueenSlime, p);
                    }
                    return 0;
                }
                if (p.velocity.Y != 0f && _mountWait++ < 30) return 0;
            }
            // 起飞要新按下跳:上一帧要是还按着,先松一帧
            if (!_armed)
            {
                if (!p.releaseJump) return 0;
                _armed = true;
                if (_profile.Pillion) DiagLog.Write($"[nav2] 骑羽翼史莱姆巡航 起飞 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) 飞行计数{p.mount.FlyTime}");
            }
            _ticks++;
            if (_ticks > _plan.Ticks * 2 + 300)
            {
                Why = $"timeout {_ticks}帧 阶段={_phase} 人在({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)})";
                return -1;
            }
            bool hooked = p.grappling[0] >= 0;
            if (p.mount.Active != _profile.Pillion || p.pulley || hooked && _hookStage == 0)
            {
                Why = $"interrupted 坐骑={p.mount.Active} 钩爪={hooked} 绳={p.pulley}";
                return -1;
            }

            // 空中补翅膀:钩头在路上 → 挂上那帧松开跳 → 下一帧新按下跳脱钩,接着按住就又能飞
            if (_hookStage == 1)
            {
                if (hooked) _hookStage = 2;
                else if (_ticks > _hookDeadline) _hookStage = 0;
            }
            if (_hookStage == 2) { _hookStage = 3; return 0; }
            if (_hookStage == 3) { p.controlJump = true; _hookStage = 0; _refuelsDone++; return 0; }

            bool grounded = p.velocity.Y == 0f && !hooked;
            // 【降落被上层平台接住】原版平台只在竖直速度 ≤ 1 时才放按着下的人过去(Collision.TileCollision:fallThrough && Velocity.Y<=1),
            // 刹车后往下落得快,按着下也会被平台接住(Test2 第一趟落在 272 行)。站在目标行上方的平台上就不算落地:
            // 站着速度是 0,按一下下就穿过去,接着落,每层多一两帧
            if (_ticks > 3 && grounded && _plan.ThroughAbove >= 0 && NavSnapshot.FeetRowOf(p) < _plan.ThroughAbove && OnPlatformOnly(p))
            {
                _still = 0;
                FallGuard.Trust();
                p.controlDown = true;
                if (_dropLog < 60) { _dropLog++; DiagLog.Write($"[nav2] 巡航降落 被平台接住 脚行{NavSnapshot.FeetRowOf(p)},按下穿过去"); }
                return 0;
            }
            if (_ticks > 3 && grounded)
            {
                if (++_still >= LandTicks)
                {
                    if (_profile.Pillion && p.mount.Active) p.mount.Dismount(p);
                    return 1;
                }
            }
            else _still = 0;

            _dir = CruiseSim.ClimbDir(_dir, _phase, p.position.X, _profile, _plan.TargetX, _plan.RiseToRow);
            _phase = CruiseSim.Decide(_phase, _ticks, _plan.RiseTicks, p.position.X, p.position.Y, p.velocity.X, p.velocity.Y, WingLeft(p),
                _dir, _plan.TargetX, _profile, NavSnapshot.CellAt, _hookStage == 1, ref _refuels, ref _nextTry, out var fire, _plan.RiseToRow, _plan.EscapeDir);
            if (fire is { } aim)
            {
                Cursor.AimPx((float)aim.X, (float)aim.Y);
                p.releaseHook = true;
                p.controlHook = true;
                _hookStage = 1;
                _hookDeadline = _ticks + aim.Ticks + HookGraceTicks;
                DiagLog.Write($"[nav2] 巡航补翅膀 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) 钩 ({aim.Tile.X},{aim.Tile.Y}) 第{_refuels}次");
            }
            else if (_hookStage == 1) p.controlHook = true;   // 按住不放,重按会收回重打
            var (jump, down, steer) = CruiseSim.Keys(_phase, _dir, p.velocity.X, p.velocity.Y, WingLeft(p), _profile, _plan.EscapeDir);
            // 降落时没到目标行上面两行:松开跳、按住下穿平台,和仿真同一条规则(CruiseSim.PassPlatforms)
            if (CruiseSim.PassPlatforms(_plan.ThroughAbove, _phase, p.velocity.Y, NavSnapshot.FeetRowOf(p))) { jump = false; down = true; }
            p.controlJump = jump;
            p.controlDown = down;   // 悬停(悬浮板):跳+下
            if (_phase != _lastPhase)
            {
                DiagLog.Write($"[nav2] 巡航 t{_ticks} {_lastPhase}→{_phase} 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) vy={p.velocity.Y:0.0} 跳={p.controlJump} 下={p.controlDown} 穿到={_plan.ThroughAbove}");
                if (_phase == CruisePhase.Hover || _lastPhase == CruisePhase.Hover)
                    _hoverLog.Append($" t{_ticks}:{_lastPhase}→{_phase}@({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) 翅{p.wingTime:0}");
                _lastPhase = _phase;
            }
            if (steer > 0) p.controlRight = true;
            else if (steer < 0) p.controlLeft = true;
            return 0;
        }
    }
}
