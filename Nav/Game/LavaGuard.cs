using System;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【岩浆护栏】(11-07 测试存档:飞行跳起点踩在斜坡上低了 5.6px,往左上飞时头撞到突出的岩石,升力断了,
    // 执行器还照计划往左按,人从岩浆湖上方掉下去烧死)。寻路的空中阶段(执行边、等落地、巡航)每帧看一眼:
    // 身体正下方先碰到岩浆而不是能站的地,就接管按键 —— 按住跳(有飞行时间就飞、没有就滑翔减速),
    // 朝最近的安全落脚列横着挪。人现在岩浆免疫(LavaWade 允许下岩浆)时不管
    public static class LavaGuard
    {
        // 往下看几行
        const int LookRows = 20;   // 满速下落 10px/帧,翅膀每帧刹 0.6,刹停要 5~6 行,多看一些
        // 左右找安全落脚列找多远
        const int SearchCols = 30;
        // 安全列:往下这么多行内先碰到能站的地(不是岩浆)
        const int SafeRows = 20;

        static uint _lastLog;

        // 人在空中、身子正下方先是岩浆:接管按键,返回 true。调用方这一 tick 不再写移动键。
        // offPlanRow:正在按计划跳/飞时给计划的落点行 —— 只有人在往下掉、而且已经掉过了那一行(肯定落不到计划的地方)才管;
        // 正常跳过岩浆池、在岸边落地那几帧下面也是岩浆,不能打断。没有计划(等落地、规划中)给 null,下面是岩浆就管
        public static bool Apply(Player p, string where, int? offPlanRow = null)
        {
            if (p == null || p.dead || p.velocity.Y == 0f || p.pulley || p.grappling[0] >= 0) return false;
            if (LavaWade.AllowForPlan(p)) return false;
            int l = (int)(p.position.X / NavUnits.TilePx), r = (int)((p.position.X + p.width - 1) / NavUnits.TilePx);
            int feet = (int)((p.position.Y + p.height - 1) / NavUnits.TilePx);
            if (offPlanRow is { } planned && (p.velocity.Y <= 0f || feet <= planned)) return false;
            if (!LavaFirst(l, r, feet, LookRows)) return false;

            // 找最近的安全列(左右都看),朝它挪
            int cx = (int)(p.Center.X / NavUnits.TilePx), steer = 0;
            for (int d = 1; d <= SearchCols && steer == 0; d++)
            {
                bool leftSafe = Safe(cx - d, feet), rightSafe = Safe(cx + d, feet);
                if (leftSafe && rightSafe) steer = p.velocity.X < 0 ? -1 : 1;
                else if (leftSafe) steer = -1;
                else if (rightSafe) steer = 1;
            }
            p.controlLeft = steer < 0;
            p.controlRight = steer > 0;
            p.controlDown = false;
            p.controlUp = false;
            p.controlJump = true;
            if (Main.GameUpdateCount - _lastLog > 30)
            {
                _lastLog = Main.GameUpdateCount;
                DiagLog.Write($"[lavaguard] {where} 人({cx},{feet}) 下面是岩浆:按住跳{(steer < 0 ? "往左" : steer > 0 ? "往右" : "(两边都没找到安全地)")} 飞行时间{p.wingTime:0}");
            }
            return true;
        }

        // 这几列往下,先碰到岩浆(不是能站的东西)
        static bool LavaFirst(int l, int r, int feet, int rows)
        {
            for (int y = feet + 1; y <= feet + rows; y++)
            {
                bool lava = false, support = false;
                for (int x = l; x <= r; x++)
                {
                    var c = NavSnapshot.CellAt(x, y);
                    lava |= c.Has(NavCellFlags.Lava);
                    support |= c.Has(NavCellFlags.Solid | NavCellFlags.PlatTop) && !c.Has(NavCellFlags.Lava);
                }
                if (support) return false;
                if (lava) return true;
            }
            return false;
        }

        static bool Safe(int x, int feet)
        {
            for (int y = feet - 2; y <= feet + SafeRows; y++)
            {
                var c = NavSnapshot.CellAt(x, y);
                if (c.Has(NavCellFlags.Lava)) return false;
                if (y > feet && c.Has(NavCellFlags.Solid | NavCellFlags.PlatTop)) return true;
            }
            return false;
        }
    }
}
