using System.Collections.Generic;
using Terraria;

namespace AiTerra
{
    // "从这里过去大概多费劲":一张以目标为源的代价图(反向 Dijkstra)。
    // 只用来比远近、数要挖几格,不用来走路(走路是 nav2)。用在:
    //   · Poi.FindTile:同种方块好几处,按真实路程挑最快到的一处(隔着厚岩层的会输给有现成洞的)
    //   · /path_cost:走到某格要挖几格、走几格
    // 格子 (x,y) = 人脚那一格(和 ActExecutor.OriginCx/OriginCy 同一口径),身体占 x 列 y-2..y 三行。
    // 代价大致按帧算:走一格几帧,跳/搭/挖按难度加,岩浆不通,挖不动的不通。
    // 在主线程外跑也行(只读 Main.tile),但别每帧调:两百万格要一秒上下。
    public sealed class TravelField
    {
        const int Walk = 4, Fall = 2, Air = 5, Jump = 8, BuildUp = 20, PillarUp = 50, Wet = 6, DigBase = 4, ThroughPlatform = 3;
        const int JumpRows = 6;   // 脚下这么多行内有地面,往上算跳得上去
        const int Unreached = int.MaxValue;

        readonly int _x0, _y0, _w, _h;
        readonly int[] _cost;

        TravelField(int x0, int y0, int w, int h)
        {
            _x0 = x0; _y0 = y0; _w = w; _h = h;
            _cost = new int[w * h];
            System.Array.Fill(_cost, Unreached);
        }

        bool Inside(int x, int y) => x >= _x0 && y >= _y0 && x < _x0 + _w && y < _y0 + _h;
        int Idx(int x, int y) => (y - _y0) * _w + (x - _x0);

        public bool TryGet(int x, int y, out int cost)
        {
            cost = Inside(x, y) ? _cost[Idx(x, y)] : Unreached;
            return cost != Unreached;
        }

        public bool Reaches(int x, int y) => TryGet(x, y, out _);

        // seeds 都算终点(代价 0);范围 [minX,maxX]x[minY,maxY] 外的不算
        public static TravelField Build(IEnumerable<(int x, int y)> seeds, int minX, int maxX, int minY, int maxY)
        {
            minX = System.Math.Max(1, minX); minY = System.Math.Max(3, minY);
            maxX = System.Math.Min(Main.maxTilesX - 2, maxX); maxY = System.Math.Min(Main.maxTilesY - 2, maxY);
            var f = new TravelField(minX, minY, System.Math.Max(1, maxX - minX + 1), System.Math.Max(1, maxY - minY + 1));
            var digCache = new Dictionary<(int, int), int>();
            var open = new PriorityQueue<(int x, int y), int>();
            foreach (var s in seeds)
            {
                if (!f.Inside(s.x, s.y)) continue;
                f._cost[f.Idx(s.x, s.y)] = 0;
                open.Enqueue(s, 0);
            }
            while (open.TryDequeue(out var at, out int d))
            {
                if (d != f._cost[f.Idx(at.x, at.y)]) continue;   // 旧条目
                // 反向:谁能一步走到 at,它的代价 = d + 这一步
                Relax(f, open, digCache, at.x - 1, at.y, at, d);
                Relax(f, open, digCache, at.x + 1, at.y, at, d);
                Relax(f, open, digCache, at.x, at.y - 1, at, d);
                Relax(f, open, digCache, at.x, at.y + 1, at, d);
            }
            return f;
        }

        static void Relax(TravelField f, PriorityQueue<(int x, int y), int> open, Dictionary<(int, int), int> digCache, int fx, int fy, (int x, int y) to, int d)
        {
            if (!f.Inside(fx, fy)) return;
            int step = StepCost(fx, fy, to.x, to.y, digCache);
            if (step == Unreached) return;
            int nd = d + step;
            int i = f.Idx(fx, fy);
            if (nd >= f._cost[i]) return;
            f._cost[i] = nd;
            open.Enqueue((fx, fy), nd);
        }

        // 从 (fx,fy) 走一步到 (tx,ty) 的价
        static int StepCost(int fx, int fy, int tx, int ty, Dictionary<(int, int), int> digCache)
        {
            var kind = CellKind.Of(tx, ty);
            if (kind == Cell.Lava) return Unreached;
            int extra = BodyWet(tx, ty) ? Wet : 0;
            if (kind == Cell.Solid)
            {
                int dig = DigBody(tx, ty, digCache);
                return dig == Unreached ? Unreached : DigBase + dig + extra;
            }
            if (ty > fy) return Fall + extra;
            if (ty < fy)
            {
                if (GroundWithin(tx, ty, JumpRows)) return Jump + extra;
                return (kind == Cell.Pillar ? PillarUp : BuildUp) + extra;
            }
            return (kind == Cell.Stand ? Walk : Air) + extra;
        }

        // 身体三行里要挖掉的格子的挖掘帧数之和。平台不用挖(跳上去、按下穿过去)
        static int DigBody(int x, int y, Dictionary<(int, int), int> cache)
        {
            int sum = 0;
            for (int r = 0; r < CellKind.BodyRows; r++)
            {
                int yy = y - r;
                if (Predicates.IsPlatform(x, yy)) { sum += ThroughPlatform; continue; }
                if (!Predicates.IsWall(x, yy)) continue;
                if (!cache.TryGetValue((x, yy), out int c))
                {
                    c = DigTable.CostFrames(x, yy);
                    if (c >= DigTable.Unmineable) c = Unreached;
                    cache[(x, yy)] = c;
                }
                if (c == Unreached) return Unreached;
                sum += c;
            }
            return sum;
        }

        static bool GroundWithin(int x, int y, int rows)
        {
            for (int k = 1; k <= rows; k++)
                if (Predicates.IsGround(x, y + k)) return true;
            return false;
        }

        static bool BodyWet(int x, int y)
        {
            for (int r = 0; r < CellKind.BodyRows; r++)
            {
                if (!Predicates.InBounds(x, y - r)) continue;
                var t = Main.tile[x, y - r];
                if (t.LiquidAmount > 0 && t.LiquidType != Terraria.ID.LiquidID.Lava) return true;
            }
            return false;
        }

        // 从 (x,y) 顺着代价下降走,最多 maxSteps 步。返回停下的格子,顺便数一路挖了几格、走了几格
        public (int x, int y) Follow(int x, int y, int maxSteps, out int dig, out int walk)
        {
            dig = walk = 0;
            if (!TryGet(x, y, out int here)) return (x, y);
            for (int s = 0; s < maxSteps && here > 0; s++)
            {
                int bx = x, by = y, best = here;
                Try(x + 1, y); Try(x - 1, y); Try(x, y + 1); Try(x, y - 1);
                if (bx == x && by == y) break;
                if (CellKind.Of(bx, by) == Cell.Solid) dig++; else walk++;
                x = bx; y = by; here = best;

                void Try(int nx, int ny)
                {
                    if (TryGet(nx, ny, out int c) && c < best) { best = c; bx = nx; by = ny; }
                }
            }
            return (x, y);
        }

        // 人现在走到 (tx,ty) 旁边要挖几格走几格。目标多半是实心(箱子、矿),人站不进去,
        // 所以拿它周围 8 格里不实心的当终点:要的是"够得着",不是"站进去"。
        // 范围是人和目标的包围盒外扩 pad 格。到不了返回 false
        public static bool CostTo(Player p, int tx, int ty, out int dig, out int walk, int pad = 120)
        {
            dig = walk = 0;
            if (p == null) return false;
            int sx = ActExecutor.OriginCx(p), sy = ActExecutor.OriginCy(p);
            var ends = new List<(int x, int y)>();
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if ((dx != 0 || dy != 0) && !Predicates.IsSolid(tx + dx, ty + dy)) ends.Add((tx + dx, ty + dy));
            if (ends.Count == 0) ends.Add((tx, ty));
            var f = Build(ends, System.Math.Min(tx, sx) - pad, System.Math.Max(tx, sx) + pad, System.Math.Min(ty, sy) - pad, System.Math.Max(ty, sy) + pad);
            if (!f.Reaches(sx, sy)) return false;
            f.Follow(sx, sy, 4000, out dig, out walk);
            return true;
        }
    }
}
