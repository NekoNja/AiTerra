using System;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【镐力不够时用粘性炸弹开路】(11-22,见 Actions/NavBlast.cs、Nav/Core/BlastPlan.cs)。
    // 赶路这一趟规划失败、原因可能是镐挖不动时:有粘性炸弹/粘性雷管、泛洪说"炸开几格就到得了",
    // 就像打完特殊怪捡掉落那样把这一趟挂起(id 不变,/nav2/status 报 paused、pause_reason "bomb"),NavBlast 炸完同一个 id 接着规划。
    // /nav_caps {"bomb":false} 关。只管赶路(RecedingNav / tb_nav 发的),别的模块自己的寻路(捡东西、盖房……)不炸
    public static partial class NavRunner
    {
        const string BombPause = "bomb";

        // 这几种失败可能是镐力不够:规划器把挖不动的格当墙,要么搜不到(no_route)、要么绕远搜爆(budget)、要么站位压着挖不动的格(goal_blocked)
        static bool BlastReason(string reason) => reason is "goal_blocked" or "no_route" or "budget" or "map_incomplete";

        static bool TryBlast(string state, string reason, string detail)
        {
            if (state != "failed" || !global::AiTerra.NavBlast.Enabled || !BlastReason(reason)) return false;
            if (_job == null || _phase == Phase.Idle || _suspended != null || !IsTravel(_job.Id) || _job.Guard != null || _job.NoDig || _job.NoMine) return false;
            if (global::AiTerra.OrbBomb.IsRunning || global::AiTerra.NavBlast.IsRunning) return false;
            var p = Main.LocalPlayer;
            if (p == null || !p.active || p.dead) return false;
            // 炸的是到这一趟当前目标的路(走廊在走中间某一段时 _job.Goal 是那一段的航点)。
            // 泛洪"到了"的标准跟寻路目标一样(11-22 实测:精确站位按 ±1 列算到了,站位那几格的黑檀石没炸,接着规划又是 goal_blocked)
            var target = Goal;
            int rdx = 1, rdy = 2; bool exact = false;
            switch (_job.Goal)
            {
                case StandAt when _job.NearRow: rdx = 0; rdy = NearRowReach; break;
                case StandAt: exact = true; break;
                case NearestStand ns: rdx = rdy = Math.Max(1, ns.Radius); break;
                case ReachTile or MineTile: rdx = rdy = 3; break;
            }
            if (!global::AiTerra.NavBlast.Begin(p, _job.Id, target, rdx, rdy, exact, reason, detail, out string why))
            {
                if (why != "no_bombs") DiagLog.Write($"[nav2] #{_job.Id} {reason},不用炸弹开路:{why}");
                return false;
            }
            if (!SuspendForLoot("镐力不够,先用炸弹开路"))
            {
                global::AiTerra.NavBlast.Abort("挂不起这一趟");
                return false;
            }
            _suspendedReport = _suspendedReport with { Pause = BombPause, Reason = "", Detail = $"镐力不够({reason}),用炸弹开路" };
            return true;
        }

        // 这一趟炸过路、后来照样失败了:失败说明里带上炸了几颗
        static string BlastNote(string detail) =>
            _job != null && global::AiTerra.NavBlast.LastJob == _job.Id && global::AiTerra.NavBlast.LastNote.Length > 0
                ? (string.IsNullOrEmpty(detail) ? "" : detail + ";") + global::AiTerra.NavBlast.LastNote : detail;

        // 炸路的进度写进挂起那一趟的状态(/nav2/status?id= 能看到)
        public static void NoteBlast(string note)
        {
            if (_suspendedReport != null && _suspendedReport.Pause == BombPause) _suspendedReport = _suspendedReport with { Detail = note };
        }

        // 炸不成:挂起的这一趟按原来的失败原因报(detail 带上炸路的经过),调用方照旧看到 goal_blocked / no_route
        public static void DropBlast(string reason, string detail)
        {
            var job = _suspended;
            if (job == null) return;
            _dropped = (_suspendedReport ?? new Report(job.Id, "failed", reason, "", null, 0, 0, "", 0f, job.Goal.Requested.X, job.Goal.Requested.Y, _col, _row, _replans, ""))
                with { State = "failed", Reason = reason, Detail = detail ?? "", Pause = null };
            _suspended = null; _suspendedReport = null;
            DiagLog.Write($"[nav2] #{job.Id} 结束 failed {reason} {detail}");
            RecedingNav.Nav2Finished(job.Id, "failed", reason, detail ?? "", job.Goal.Requested.X, job.Goal.Requested.Y);
        }
    }
}
