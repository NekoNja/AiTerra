using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 【镐力不够时用粘性炸弹开路】(11-22 主播:大师新档肉前只有铁镐,挖不动腐化/猩红的黑檀石、猩红石;"走慢点也行")。
    // 寻路规划失败(goal_blocked / no_route / budget)以后,游戏那边(Actions/NavBlast.cs)拿一张快照来问这里:
    // 从人到目标,按身子(2×3)泛洪,空气/平台/挖得动的格算通,【挖不动但炸得动】的格也算通、只是很贵(每格 BombCost)。
    // 找得到路、路上要炸的格 = Bombs(按人走过去的先后排);第一格就是这一轮要炸的。
    // 路上一格都不用炸(只挖/走就到)= 不是镐力的问题,照旧报寻路失败,别乱扔炸弹。
    // 泛洪不管重力(和 OrbBomb.Analyze 一样):只用来挑"炸哪格",真走路还是交给寻路;炸开一格再问一次。
    public static class BlastPlan
    {
        // 进一格要挖的格多算几步,泡水的格多算,要炸的格很贵:一颗炸弹 + 跑开 + 等炸,够走几十格
        public static int DigCost = 2, WetCost = 3, DoorCost = 2;
        public static int BombCost = 40;

        public sealed record Result(bool Reached, IReadOnlyList<TilePos> Path, IReadOnlyList<TilePos> Bombs, int Visited, string Why);

        // 一格是什么:没看过 / 通 / 要挖 / 要炸 / 不通
        enum K : byte { Unseen, Open, Dig, Bomb, Blocked }

        // 这格是不是"挖不动、炸得动":快照只标了 Unbreakable(当前镐挖不动),炸不炸得动按原版 CanExplodeTile 判,
        // 游戏里传 OrbBomb.Explodable,离线测试自己给
        public static bool IsBombCell(in NavCell c) =>
            c.Has(NavCellFlags.Solid) && c.Has(NavCellFlags.Unbreakable) && !c.Has(NavCellFlags.Unknown | NavCellFlags.Furniture | NavCellFlags.Door | NavCellFlags.Built);

        // start/goal:身子左列、脚所在行(和 AnchorPose.OnGround 一样)。
        // reachDx/reachDy:身子离目标列差几格、脚离目标行差几行算到了;exact:精确站位(StandAt),身子左列、脚行要正好是 goal
        public static Result Find(GridView view, NavProfile profile, TilePos start, TilePos goal, Func<int, int, bool> explodable,
            ICollection<TilePos> banned = null, int maxCells = 400000, int reachDx = 1, int reachDy = 2, bool exact = false)
        {
            var world = new GridOverlay(view);
            int cols = Math.Max(1, profile.BodyCols), rows = Math.Max(1, profile.BodyRows);
            int x0 = view.OriginX, y0 = view.OriginY, w = view.Width, h = view.Height;
            var kind = new K[w * h];
            var wet = new bool[w * h];

            K KindOf(int x, int y)
            {
                if (x < x0 || y < y0 || x >= x0 + w || y >= y0 + h) return K.Blocked;
                int i = (x - x0) + (y - y0) * w;
                if (kind[i] != K.Unseen) return kind[i];
                var c = world[x, y];
                var pos = new TilePos(x, y);
                K k;
                if (c.Has(NavCellFlags.Unknown) || c.Has(NavCellFlags.Lava) && !c.Has(NavCellFlags.Wade)) k = K.Blocked;
                else if (c.Has(NavCellFlags.Door)) k = c.Has(NavCellFlags.Unbreakable) ? K.Blocked : K.Open;
                else if (!c.Has(NavCellFlags.Solid))
                {
                    if (c.Has(NavCellFlags.Spike | NavCellFlags.Web)) k = K.Dig;
                    else if (c.Has(NavCellFlags.Hazard)) k = K.Blocked;
                    else k = K.Open;
                }
                else if (TileRules.CanClear(world, pos, profile)) k = K.Dig;
                else if (IsBombCell(c) && (banned == null || !banned.Contains(pos)) && explodable(x, y)) k = K.Bomb;
                else k = K.Blocked;
                kind[i] = k;
                wet[i] = c.Has(NavCellFlags.Water);
                return k;
            }

            // 状态 = 身子左列 sx、脚行 sy;身子占 [sx, sx+cols-1] × [sy-rows+1, sy]
            bool Inside(int sx, int sy) => sx >= x0 && sx + cols - 1 < x0 + w && sy - rows + 1 >= y0 && sy < y0 + h;
            int Idx(int sx, int sy) => (sx - x0) + (sy - y0) * w;
            bool Fits(int sx, int sy, bool allowBomb)
            {
                for (int bx = sx; bx < sx + cols; bx++)
                    for (int by = sy - rows + 1; by <= sy; by++)
                    {
                        var k = KindOf(bx, by);
                        if (k == K.Blocked || k == K.Bomb && !allowBomb) return false;
                    }
                return true;
            }
            bool AtGoal(int sx, int sy)
            {
                if (exact) return sx == goal.X && sy == goal.Y;
                int gap = goal.X < sx ? sx - goal.X : goal.X > sx + cols - 1 ? goal.X - (sx + cols - 1) : 0;
                return gap <= reachDx && Math.Abs(sy - goal.Y) <= reachDy;
            }
            int H(int sx, int sy)
            {
                int gap = goal.X < sx ? sx - goal.X : goal.X > sx + cols - 1 ? goal.X - (sx + cols - 1) : 0;
                return Math.Max(0, gap - reachDx) + Math.Max(0, Math.Abs(sy - goal.Y) - reachDy);
            }

            var cost = new int[w * h];
            var parent = new int[w * h];
            var closed = new bool[w * h];
            Array.Fill(cost, int.MaxValue);
            var open = new PriorityQueue<int, int>();
            // 起点:人身边 ±1 格里身子放得下的位置(站在半砖/斜坡上时按格算的身子会压着脚下那格,见 OrbBomb.Analyze)
            foreach (var (dx, dy) in new[] { (0, 0), (0, -1), (-1, 0), (1, 0), (-1, -1), (1, -1), (0, 1) })
            {
                int sx = start.X + dx, sy = start.Y + dy;
                if (!Inside(sx, sy) || !Fits(sx, sy, allowBomb: false)) continue;
                int si = Idx(sx, sy);
                if (cost[si] == 0) continue;
                cost[si] = 0; parent[si] = -1;
                open.Enqueue(si, H(sx, sy));
            }
            if (open.Count == 0) return new Result(false, Array.Empty<TilePos>(), Array.Empty<TilePos>(), 0, "bad_start");

            int visited = 0, found = -1;
            while (open.Count > 0)
            {
                int ci = open.Dequeue();
                if (closed[ci]) continue;
                closed[ci] = true;
                int cx = x0 + ci % w, cy = y0 + ci / w;
                if (AtGoal(cx, cy)) { found = ci; break; }
                if (++visited >= maxCells) break;
                int cc = cost[ci];
                for (int d = 0; d < 4; d++)
                {
                    int nx = cx + (d == 0 ? 1 : d == 1 ? -1 : 0), ny = cy + (d == 2 ? 1 : d == 3 ? -1 : 0);
                    if (!Inside(nx, ny)) continue;
                    int ni = Idx(nx, ny);
                    if (closed[ni] || !Fits(nx, ny, allowBomb: true)) continue;
                    // 只算新进身子的那几格(一格墙身子滑过去要占好几步,别重复算)
                    int step = 1;
                    for (int bx = nx; bx < nx + cols; bx++)
                        for (int by = ny - rows + 1; by <= ny; by++)
                        {
                            if (bx >= cx && bx < cx + cols && by >= cy - rows + 1 && by <= cy) continue;
                            var k = KindOf(bx, by);
                            if (k == K.Dig) step += DigCost;
                            else if (k == K.Bomb) step += BombCost;
                            else if (k == K.Open && world[bx, by].Has(NavCellFlags.Door)) step += DoorCost;
                            if (wet[(bx - x0) + (by - y0) * w]) step += WetCost;
                        }
                    int nc = cc + step;
                    if (nc >= cost[ni]) continue;
                    cost[ni] = nc; parent[ni] = ci;
                    open.Enqueue(ni, nc + H(nx, ny));
                }
            }
            if (found < 0)
                return new Result(false, Array.Empty<TilePos>(), Array.Empty<TilePos>(), visited, visited >= maxCells ? "budget" : "unreachable");

            var path = new List<TilePos>();
            for (int at = found, guard = 0; at >= 0 && guard < w * h; guard++, at = parent[at])
                path.Add(new TilePos(x0 + at % w, y0 + at / w));
            path.Reverse();
            // 路上要炸的格,按身子第一次碰到的先后
            var bombs = new List<TilePos>();
            var seen = new HashSet<TilePos>();
            foreach (var s in path)
                for (int by = s.Y - rows + 1; by <= s.Y; by++)
                    for (int bx = s.X; bx < s.X + cols; bx++)
                        if (KindOf(bx, by) == K.Bomb && seen.Add(new TilePos(bx, by))) bombs.Add(new TilePos(bx, by));
            return new Result(true, path, bombs, visited, bombs.Count == 0 ? "no_bomb_needed" : "bomb");
        }
    }
}
