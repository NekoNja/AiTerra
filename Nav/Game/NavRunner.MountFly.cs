using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【飞行坐骑模式接进 nav2】(11-20,见 MountFly.cs):/broom_mode {"on":true} 开着、身上有扫帚/UFO/猪鲨坐骑/海盗船、人不在水里:
    // 每趟寻路一开工(WaitGround)先在格子上规划"骑着飞 + 过不去就挖",成了就整趟骑着飞(Phase.MountFly);
    // 规划不出 / 执行失败 / 重算 3 次还卡:这一趟交回普通 nav2(TickWait 会先降落下坐骑)
    public static partial class NavRunner
    {
        static MountFly _mf;
        static int _mfJob = -1, _mfReplans;
        static bool _mfFailed;
        const int MountFlyReplans = 3;

        // TickWait 开头调。true = 进了飞行坐骑阶段
        static bool TryBeginMountFly(Player player)
        {
            if (!NavSnapshot.UseBroom || _job == null) return false;
            if (_mfJob != _job.Id) { _mfJob = _job.Id; _mfFailed = false; _mfReplans = 0; }
            if (_mfFailed) return false;
            int mt = NavSnapshot.BroomOf(player);
            if (mt < 0 || player.wet && !player.lavaWet || player.pulley || player.grappling[0] >= 0) return false;
            if (player.mount.Active && player.mount.Type != mt && !NavSnapshot.IsBroomType(player.mount.Type)) return false;
            int radius = _job.Goal is NearestStand ns ? ns.Radius : 1;
            bool allowDig = !_job.NoDig && !_job.NoMine;
            var mf = MountFly.Plan(player, mt, Goal, radius, out string why, allowDig, _job.Guard);
            if (mf == null)
            {
                _mfFailed = true;
                DiagLog.Write($"[nav2] #{_job.Id} 骑{NavSnapshot.BroomName(mt)}飞不到 ({Goal.X},{Goal.Y}):{why},这一趟走普通寻路");
                return false;
            }
            _mf = mf;
            _phase = Phase.MountFly;
            DiagLog.Write($"[nav2] #{_job.Id} 骑{NavSnapshot.BroomName(mt)}飞过去 ({_col},{_row})->({Goal.X},{Goal.Y}) {mf.Path.Count} 格 要挖 {mf.Digs} 格 展开 {mf.Expanded} 规划 {mf.PlanMs}ms{(_mfReplans > 0 ? $" 第{_mfReplans}次重算" : "")}{(mf.Partial ? $"({why})" : "")}");
            Publish("running");
            return true;
        }

        static bool TickMountFly(Player player)
        {
            AxisLock.Take(Owner, Axes, () => IsActive);
            int st = _mf.Tick(player, out var dig);
            if (dig is { } d)
            {
                // 挖:和普通挖格一样(UseHand),只在挖的那几帧拿手,挖完还给战斗
                int slot = NavSnapshot.CellAt(d.X, d.Y).Has(NavCellFlags.Axe) ? AxeSlot(player) : ClearWay.PickSlot(player);
                if (slot >= 0 && AxisLock.Take(Owner, Axes | Ax.Use, () => IsActive))
                {
                    Cursor.AimTile(d.X, d.Y);
                    player.selectedItem = slot;
                    if (player.itemTime == 0) player.controlUseItem = true;
                }
            }
            else if (AxisLock.Has(Owner, Ax.Use)) { AxisLock.Release(Owner); AxisLock.Take(Owner, Axes, () => IsActive); }
            if (st == 0) { Publish("running"); return true; }
            var mf = _mf;
            _mf = null;
            if (AxisLock.Has(Owner, Ax.Use)) { AxisLock.Release(Owner); AxisLock.Take(Owner, Axes, () => IsActive); }
            string name = NavSnapshot.BroomName(mf.Mount);
            if (st == 1 && mf.Partial)
            {
                // 飞到了能飞到的最近处(水边):剩下的交给普通寻路(TickWait 先降落下坐骑)
                _mfFailed = true;
                DiagLog.Write($"[nav2] #{_job.Id} 骑{name}飞到最近处 ({_col},{_row}),{mf.Ticks} 帧,挖 {mf.Digs} 格;剩下的走普通寻路");
                _phase = Phase.WaitGround;
                Publish("waiting");
                return true;
            }
            if (st == 1)
            {
                // 模式开着一直骑:记成 BroomRide 的,Finish 不降落
                global::AiTerra.BroomRide.Adopt(player);
                Finish("arrived", "", $"骑{name}飞到 ({_col},{_row}),{mf.Ticks} 帧,挖 {mf.Digs} 格");
                return true;
            }
            if (st == 2 && ++_mfReplans <= MountFlyReplans)
            {
                DiagLog.Write($"[nav2] #{_job.Id} 骑{name}飞 {mf.Why},从这里重算");
                _phase = Phase.WaitGround;
                Publish("waiting");
                return true;
            }
            _mfFailed = true;
            DiagLog.Write($"[nav2] #{_job.Id} 骑{name}飞失败:{mf.Why},这一趟交回普通寻路");
            _phase = Phase.WaitGround;
            Publish("waiting");
            return true;
        }
    }
}
