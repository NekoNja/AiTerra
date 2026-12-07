using System;
using System.Collections.Generic;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【寻路兜圈兜底】(12-01,11-30 传奇档收播 #596:克去 (3600,420),在 (3281,500) 规划 72 条边 → 往西下洞走到 (3224,507)
    // → 走路途中改成钩跑朝东 → 一路钩回 (3281,496) 那个死胡同小坑、收尾落 (3281,500) → 又从同一处规划同一条 72 边的路,
    // 每圈 17 秒一直转,状态里 kind 停在第一条边 Fall、replans 一直是 0)。
    // 根因在钩跑那边(NavRunner.HookSprint.cs SprintLooped:落回规划起点按失败算、封起跳点)。这里是不管谁造成的兜圈都管的两层兜底:
    // 1. 同一条掉落边(Fall/Drop,同起点同落点)这一趟已经走完 LoopEdgeMax 次、又要从头走:说明掉下去以后又被带回了上面(掉落是单向的),
    //    拉黑这条边(写进 FailedMoves,走廊换段/重算也补回),这一趟不再巡航/钩跑(多半是它们把人带回去的),从这里换路。
    // 2. 同一段走廊从同一处(LoopStartTiles 格内)重新规划,而且这中间人走开过 LoopAwayTiles 格以上:记一次"回到起点";
    //    满 LoopStartMax 次这一趟不再巡航/钩跑。原地重规划(边失败了重算)不算,那个有 FailedMoves / 重规划计数管。
    // 为什么要单独数:巡航/钩跑每次落地都把重规划计数清零(_replans = 0),"重规划 N/MaxReplans"永远到不了上限。
    // 计数在 /nav2/status 的 loops 里:{"back_to_start":回到起点次数,"sprint_loops":钩跑兜回原处次数,"blocked_falls":拉黑的掉落边数}
    public static partial class NavRunner
    {
        const int LoopEdgeMax = 2;
        const int LoopStartTiles = 2, LoopAwayTiles = 10, LoopStartMax = 2;
        static int _loopJob = -1;
        static int _loopReturns, _sprintLoops, _loopFallBlocks;
        // 这一趟走完过的掉落边和次数
        static readonly Dictionary<(EdgeKind Kind, TilePos From, TilePos To), int> _oneWayDone = new();
        sealed class PlanStartMark { public int Leg; public TilePos At; public bool Away; public int Returns; }
        static readonly List<PlanStartMark> _planStarts = new();
        // 最近一次规划的起点(钩跑兜圈判断用,见 SprintLooped)
        static int _planStartJob = -1;
        static TilePos _planStart;

        static void LoopJobCheck()
        {
            if (_job == null || _loopJob == _job.Id) return;
            _loopJob = _job.Id;
            _oneWayDone.Clear();
            _planStarts.Clear();
            _loopReturns = 0; _sprintLoops = 0; _loopFallBlocks = 0;
        }

        static void LoopNoCruise()
        {
            if (_corridor != null) _corridor.NoCruise = true;
            else _cruiseFailed = true;
        }

        // 人走到 (col,row):离哪个记过的规划起点够远了就标"走开过"
        static void LoopSample(int col, int row)
        {
            foreach (var m in _planStarts)
                if (!m.Away && Math.Max(Math.Abs(col - m.At.X), Math.Abs(row - m.At.Y)) >= LoopAwayTiles) m.Away = true;
        }

        // StartPlanning 开算时调
        static void NotePlanStart(TilePos at)
        {
            LoopJobCheck();
            _planStartJob = _job.Id;
            _planStart = at;
            int leg = _corridor?.Index ?? -1;
            foreach (var m in _planStarts)
            {
                if (m.Leg != leg || Math.Abs(m.At.X - at.X) > LoopStartTiles || Math.Abs(m.At.Y - at.Y) > LoopStartTiles) continue;
                if (!m.Away) return;
                m.Away = false;
                m.Returns++;
                _loopReturns++;
                bool already = _corridor != null ? _corridor.NoCruise : _cruiseFailed;
                bool off = m.Returns >= LoopStartMax && !already;
                if (off) LoopNoCruise();
                DiagLog.Write($"[nav2] #{_job.Id} 回到起点:这一段{(leg >= 0 ? $"(走廊第 {leg + 1} 段)" : "")}第 {m.Returns + 1} 次从 ({at.X},{at.Y}) 附近规划,中间走开过 {LoopAwayTiles} 格以上,在兜圈"
                    + (off ? ",这一趟不再巡航/钩跑,照寻路的路线走" : already ? "(巡航/钩跑已经关了)" : $"(满 {LoopStartMax} 次关巡航/钩跑)"));
                return;
            }
            if (_planStarts.Count >= 24) _planStarts.RemoveAt(0);
            _planStarts.Add(new PlanStartMark { Leg = leg, At = at });
        }

        // EdgeArrived 验收通过时调
        static void NoteLoopEdgeDone(NavEdge edge)
        {
            LoopJobCheck();
            LoopSample(edge.To.Tile.X, edge.To.Tile.Y);
            if (edge.Kind is EdgeKind.Fall or EdgeKind.Drop)
            {
                var key = (edge.Kind, edge.From.Tile, edge.To.Tile);
                _oneWayDone[key] = _oneWayDone.TryGetValue(key, out int n) ? n + 1 : 1;
            }
        }

        // BeginEdge 开工前调。true = 这条掉落边拉黑了,调用方重规划
        static bool LoopEdgeBlocked(NavEdge edge)
        {
            if (edge.Kind is not (EdgeKind.Fall or EdgeKind.Drop)) return false;
            LoopJobCheck();
            var key = (edge.Kind, edge.From.Tile, edge.To.Tile);
            if (!_oneWayDone.TryGetValue(key, out int n) || n < LoopEdgeMax) return false;
            FailedMoves[key] = Math.Max(RepeatFailBlock, FailedMoves.GetValueOrDefault(key));
            BlockedMoves.Add(key);
            _loopFallBlocks++;
            LoopNoCruise();
            DiagLog.Write($"[nav2] #{_job.Id} 掉落边兜圈:{edge.Kind} ({edge.From.Tile.X},{edge.From.Tile.Y})->({edge.To.Tile.X},{edge.To.Tile.Y}) 这一趟已经掉下去 {n} 次又回到上面,这条边拉黑、这一趟不再巡航/钩跑,换路");
            return true;
        }

        static string LoopStatusJson(int id) => id != _loopJob
            ? "{\"back_to_start\":0,\"sprint_loops\":0,\"blocked_falls\":0}"
            : $"{{\"back_to_start\":{_loopReturns},\"sprint_loops\":{_sprintLoops},\"blocked_falls\":{_loopFallBlocks}}}";
    }
}
