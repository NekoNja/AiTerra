using System;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【寻路进度一句话】(11-19 联机第五天 二·补5 D,主播:往几百行石头下面挖,"克你卡住啦""又不动了")。
    // /team 的 doing 以前只写"寻路→(3000,1075)",挖井 3 分多钟一直是这一句,主播和观众看不出在动。
    // 现在带上:离目标多远/往下(上)到第几行、走廊第几段、规划了几秒。行数取整到 10,免得每半秒都变、一直发包
    public static partial class NavRunner
    {
        // 这一趟还在等落地/规划,人还没按路线动(狩猎据此不在规划中途换目标,11-19 二·补5 A)
        public static bool Planning => _phase is Phase.Planning or Phase.WaitGround;

        // 最近一次规划展开了几个标签。没路(no_route)而且只展开了 1~3 个 = 人自己被关在小空腔里,不是目标够不着(展开 0 个是目标那头就站不了,算目标的)
        // (11-19 测试:狩猎站在 (2214,742),去哪只怪都是"展开 1 个就 Exhausted",不该把这几只怪都加长拉黑)
        public static int LastPlanExpanded;

        public static string ProgressText()
        {
            var job = _job;
            if (_phase == Phase.Idle || job == null) return "";
            var run = _corridor;
            var goal = run?.Final?.Requested ?? job.Goal.Requested;
            int dy = goal.Y - _row, dx = goal.X - _col;
            string where;
            if (Math.Abs(dy) >= 40 && Math.Abs(dy) >= Math.Abs(dx))
                where = $"{(dy > 0 ? "往下" : "往上")} {_row / 10 * 10}/{goal.Y} 行";
            else
                where = $"离目标 {(Math.Abs(dx) + Math.Abs(dy)) / 5 * 5} 格";
            string leg = run != null && run.Waypoints != null && run.Waypoints.Count > 1 ? $" 段{Math.Min(run.Index + 1, run.Waypoints.Count)}/{run.Waypoints.Count}" : "";
            string phase = _phase switch
            {
                Phase.Planning => Main.GameUpdateCount - _planStarted >= 60 ? $" 规划中{(Main.GameUpdateCount - _planStarted) / 60}秒" : "",
                Phase.Cruise => " 飞",
                Phase.Ride => " 滑绳",
                Phase.Float => " 骑史莱姆过水",
                Phase.Paused => " 暂停",
                _ => ""
            };
            return where + leg + phase;
        }
    }
}
