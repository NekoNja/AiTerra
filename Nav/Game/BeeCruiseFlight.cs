using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 走廊里的一段骑蜂巡航(BeeCruiseSim 规划的):骑上蜜蜂 → 等飞行时间回满 → 按 BeeCruiseSim.Next/Keys 闭环飞
    // (离地保持几行平飞、前面有挡就升、到点刹车、按下落地)→ 落地下坐骑。移动键全归这里
    public sealed class BeeCruiseFlight
    {
        const int LandTicks = 2, MountWait = 12;

        readonly CruisePlan _plan;
        readonly NavProfile _bee;   // 骑着的身高
        public readonly int TargetIndex;
        BeePhase _phase = BeePhase.Climb, _lastPhase = BeePhase.Climb;
        int _ticks, _still, _wait, _mountTries;
        bool _flying;

        public string Why { get; private set; } = "";
        // 日志里叫什么:骑蜂 / 骑女巫扫帚 / 骑UFO ……(11-20 扫帚模式共用这一套)
        public string Label => _bee.BeeTireless ? "骑" + NavSnapshot.BroomName(_bee.BeeMount) : "骑蜂";
        public CruisePlan Plan => _plan;
        public int FlyTicks => _ticks;

        public BeeCruiseFlight(CruisePlan plan, NavProfile profile, int targetIndex)
        {
            _plan = plan;
            _bee = profile with { HeightPx = profile.BeeHeightPx };
            TargetIndex = targetIndex;
        }

        // 0 = 还在飞,1 = 落地下了坐骑,-1 = 失败(Why;人可能还骑着在空中,NavRunner 等待时会按下降落再下)
        public int Tick(Player p)
        {
            p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlJump = false;
            if (!_flying)
            {
                // 骑上、站在地上松着跳等一两帧(原版落地松开跳才把飞行时间回满)
                if (!(p.mount.Active && p.mount.Type == _bee.BeeMount))
                {
                    if (p.mount.Active) { Why = $"骑着别的坐骑 {p.mount.Type}"; return -1; }
                    if (_wait++ % 4 == 0)
                    {
                        if (++_mountTries > 3) { Why = $"{Label} 骑不上"; return -1; }
                        if (p.mount.CanMount(_bee.BeeMount, p)) p.mount.SetMount(_bee.BeeMount, p);
                    }
                    return 0;
                }
                if (!_bee.BeeTireless && p.velocity.Y == 0f && p.mount.FlyTime < _bee.BeeFlyTicks - 2 && _wait++ < MountWait) return 0;
                _flying = true;
                DiagLog.Write($"[nav2] {Label}巡航 起飞 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) 飞行时间{p.mount.FlyTime}");
            }
            _ticks++;
            if (_ticks > _plan.Ticks * 2 + 200)
            {
                Why = $"timeout {_ticks}帧 阶段={_phase} 人在({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)})";
                return -1;
            }
            if (p.pulley || p.grappling[0] >= 0 || !p.mount.Active)
            {
                Why = $"interrupted 骑着={p.mount.Active} 钩爪={p.grappling[0] >= 0} 绳={p.pulley}";
                return -1;
            }
            bool grounded = p.velocity.Y == 0f;
            if (_ticks > 3 && grounded && _phase is BeePhase.Brake or BeePhase.Drop)
            {
                if (++_still >= LandTicks)
                {
                    p.mount.Dismount(p);
                    return 1;
                }
                return 0;
            }
            _still = 0;
            // 扫帚这类穿平台:降落时脚下紧挨着平台就在空中下坐骑,人落在平台上(仿真 BeeCruiseSim.Plan 同一条)
            if (_phase == BeePhase.Drop && BeeCruiseSim.PlatLand(NavSnapshot.CellAt, _bee, p.position.X, p.position.Y, p.velocity.Y))
            {
                DiagLog.Write($"[nav2] {Label}巡航 t{_ticks} 脚下是平台,下坐骑落上去 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) vy={p.velocity.Y:0.00}");
                p.mount.Dismount(p);
                return 1;
            }
            _phase = _ticks == 1 ? BeePhase.Climb : BeeCruiseSim.Next(_phase, p.position.X, p.position.Y, p.velocity.X, p.velocity.Y, _plan.Dir, _plan.TargetX, _bee, NavSnapshot.CellAt);
            // 比预计多飞了 90 帧还没到(实际比仿真慢,快累了):就地刹车降落,交回 NavRunner 从落地处接着走(累满了按跳升不动、往下沉)
            if (_ticks > _plan.Ticks + 90 && _phase is BeePhase.Climb or BeePhase.Level)
            {
                _phase = BeePhase.Brake;
                DiagLog.Write($"[nav2] {Label}巡航 t{_ticks} 比预计({_plan.Ticks})慢太多,就地降落 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) 飞行时间{p.mount.FlyTime}");
            }
            var (jump, down, steer) = BeeCruiseSim.Keys(_phase, p.position.X, p.position.Y, p.velocity.X, p.velocity.Y, _plan.Dir, _bee, NavSnapshot.CellAt);
            if (_ticks == 1) jump = true;
            // 平飞中碰了地:松开一帧,下一帧新按下重新起飞(一直按着原版不会再跳,骑着蜜蜂在地上 2 像素/帧地走,11-16 走了 200 帧)
            else if (BeeCruiseSim.TouchedDown(grounded, _phase)) jump = false;
            p.controlJump = jump;
            p.controlDown = down;
            if (steer > 0) p.controlRight = true;
            else if (steer < 0) p.controlLeft = true;
            if (_phase != _lastPhase)
            {
                DiagLog.Write($"[nav2] {Label}巡航 t{_ticks} {_lastPhase}→{_phase} 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) vx={p.velocity.X:0.0} vy={p.velocity.Y:0.0} 飞行时间{p.mount.FlyTime}");
                _lastPhase = _phase;
            }
            return 0;
        }
    }
}
