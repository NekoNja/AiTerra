using System;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【骑史莱姆浮过水面】(11-16 主播:"寻路对很长的水要搭或者挖,希望改成用坐骑史莱姆从水面上走过去")。
    // 走廊里一段过水(CorridorResult.Floats):人走到进水点,这里接手:
    //   Mount  站稳了上史莱姆(鞍在坐骑栏或背包里都行,原版 QuickMount 自己找)
    //   Cross  按住朝对岸的方向。史莱姆在水里浮在水面上,横着每帧约 4px(Test2 实测);
    //          贴岸被台阶挡住(横速≈0 好几帧)就按一下跳;出了水、站稳、到了上岸点附近就算到
    //   下坐骑(是这里骑上的才下),交回 nav2 接着走后面的航点
    // 失败(骑不上、卡住、超时、沾了岩浆)报原因,NavRunner 这一趟不再用史莱姆、重算走廊
    public sealed class SlimeFloat
    {
        enum Ph { Mount, Cross, Done }
        readonly TilePos _land;
        readonly int _dir;
        Ph _ph = Ph.Mount;
        int _ticks, _phaseTicks, _stuck, _jumpHold;
        bool _weMounted;
        float _lastX;
        public string Why { get; private set; } = "";
        public int Ticks => _ticks;
        public TilePos Land => _land;

        const int MountTicks = 90;
        const int StuckTicks = 40;      // 横着几乎没动这么多帧:按跳
        const int StuckGiveUp = 300;    // 跳了还是不动:放弃

        public SlimeFloat(Player p, TilePos land)
        {
            _land = land;
            int px = (int)(p.Center.X / 16f);
            _dir = Math.Sign(land.X - px);
            if (_dir == 0) _dir = 1;
            _lastX = p.position.X;
            if (p.mount.Active && p.mount.Type == MountID.Slime)
            {
                _ph = Ph.Cross;
                // 泡在水里已经骑着(防溺水骑上的):到岸也下来
                if (p.wet) _weMounted = true;
            }
            DiagLog.Write($"[nav2] 史莱姆过水 开始 人 ({px},{NavSnapshot.FeetRowOf(p)}) → 对岸 ({land.X},{land.Y}) 往{(_dir > 0 ? "右" : "左")} 先{_ph}");
        }

        public static bool HasSaddle(Player p)
        {
            if (NavSnapshot.HasSlimeSaddle(p)) return true;
            for (int i = 0; i < 58 && i < p.inventory.Length; i++)
                if (p.inventory[i] is { IsAir: false } it && it.type == ItemID.SlimySaddle) return true;
            return false;
        }

        // 1 = 到了;-1 = 失败(Why);0 = 还在干
        public int Tick(Player p)
        {
            _ticks++; _phaseTicks++;
            p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlJump = false;
            if (p.lavaWet) return Fail("lava");
            int limit = 600 + Math.Abs(_land.X - (int)(p.Center.X / 16f)) * 8;
            if (_ticks > limit) return Fail($"timeout {_ph} 人在 ({(int)(p.Center.X / 16f)},{NavSnapshot.FeetRowOf(p)})");
            switch (_ph)
            {
                case Ph.Mount:
                    if (p.mount.Active && p.mount.Type == MountID.Slime) { Next(Ph.Cross); return 0; }
                    if (p.mount.Active) { p.QuickMount(); return 0; }   // 骑着别的先下来
                    if (_phaseTicks > MountTicks) return Fail("mount_failed 骑不上史莱姆");
                    if ((p.velocity.Y == 0f || p.wet) && _phaseTicks % 15 == 1 && p.mount.CanMount(MountID.Slime, p))
                    {
                        p.QuickMount();
                        if (p.mount.Active && p.mount.Type == MountID.Slime) { _weMounted = true; DiagLog.Write("[nav2] 史莱姆过水 骑上了"); }
                    }
                    return 0;
                case Ph.Cross:
                    return TickCross(p);
                default:
                    return 1;
            }
        }

        int TickCross(Player p)
        {
            if (!p.mount.Active || p.mount.Type != MountID.Slime)
            {
                // 被打下来了:重新骑
                if (_phaseTicks > 30) { Next(Ph.Mount); return 0; }
            }
            float cx = p.Center.X / 16f;
            bool past = _dir * (cx - (_land.X + 0.5f)) >= -1.5f;
            bool grounded = p.velocity.Y == 0f && !p.wet;
            if (past && grounded)
            {
                Finish(p);
                return 1;
            }
            // 冲过了头还没落地:往回按一点
            int dir = _dir * (cx - (_land.X + 0.5f)) > 3f ? -_dir : _dir;
            if (dir > 0) p.controlRight = true; else p.controlLeft = true;
            // 横着没动:贴岸被台阶挡住,按一下跳(史莱姆跳得高)
            float moved = Math.Abs(p.position.X - _lastX);
            _lastX = p.position.X;
            if (moved < 0.5f) _stuck++; else _stuck = 0;
            if (_stuck > StuckTicks && _jumpHold == 0 && p.releaseJump) _jumpHold = 14;
            if (_jumpHold > 0) { p.controlJump = true; _jumpHold--; }
            if (_stuck > StuckGiveUp) return Fail($"stuck 人在 ({(int)cx},{NavSnapshot.FeetRowOf(p)})");
            FallGuard.Trust();
            return 0;
        }

        void Next(Ph ph)
        {
            DiagLog.Write($"[nav2] 史莱姆过水 {_ph} → {ph} 用了 {_phaseTicks}t");
            _ph = ph; _phaseTicks = 0; _stuck = 0;
        }

        void Finish(Player p)
        {
            DiagLog.Write($"[nav2] 史莱姆过水 到了对岸 ({(int)(p.Center.X / 16f)},{NavSnapshot.FeetRowOf(p)}),用了 {_ticks}t");
            Dismount(p);
            _ph = Ph.Done;
        }

        public void Dismount(Player p)
        {
            if (_weMounted && p.mount.Active && p.mount.Type == MountID.Slime) p.QuickMount();
            _weMounted = false;
        }

        int Fail(string why)
        {
            Why = why;
            DiagLog.Write($"[nav2] 史莱姆过水 失败 {why}");
            Dismount(Main.LocalPlayer);
            return -1;
        }
    }
}
