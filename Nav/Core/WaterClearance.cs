using System;

namespace AiTerra.Nav.Core
{
    // One full tile cell between the occupied body cells and any water cell (was two until 11-05;
    // the streamer asked for 1 so more routes are allowed).
    // The square margin also protects diagonal approaches and water behind a thin wall.
    public static class WaterClearance
    {
        public const int RequiredGap = 1;

        // 【小水洼不算水】(主播 11-08 定"浅水能走",11-09 测试存档丛林里为了绕开 (1861,566) 一格的小水洼垫柱子架了 8 格桥)。
        // 连通的水格不超过 SmallWaterCells、每列不超过 SmallWaterDepth 行深的,离水间隔不管它(贴着走、走过去、飞过去都行)。
        // 碰到窗口边的不算小(大湖只露出一角)
        public const int SmallWaterCells = 12, SmallWaterDepth = 2;

        // 窗口里每格:是不是小水洼的水格
        public static bool[] SmallWaterMask(GridView view)
        {
            int w = view.Width, h = view.Height;
            bool[] mask = null, seen = null;
            var queue = new System.Collections.Generic.Queue<int>();
            var cells = new System.Collections.Generic.List<int>();
            for (int i = 0; i < w * h; i++)
            {
                if (seen != null && seen[i] || !view[view.OriginX + i % w, view.OriginY + i / w].Has(NavCellFlags.Water)) continue;
                seen ??= new bool[w * h];
                cells.Clear(); queue.Clear();
                seen[i] = true; queue.Enqueue(i);
                bool edge = false;
                while (queue.Count > 0)
                {
                    int at = queue.Dequeue(), x = at % w, y = at / w;
                    cells.Add(at);
                    if (x == 0 || y == 0 || x == w - 1 || y == h - 1) edge = true;
                    // 【蜂蜜永远不算小水洼】(11-19 #20):几格薄蜂蜜照样把人粘住(横着 ×0.25、跳不出来),
                    // 而且蜂巢里的小蜂蜜包正是"挖开就流出来"的那种,贴着它的格不能挖。当成大片水:离 1 格、不挖贴着它的格
                    if (view[view.OriginX + x, view.OriginY + y].Has(NavCellFlags.Sticky)) edge = true;
                    foreach (int n in new[] { at - 1, at + 1, at - w, at + w })
                    {
                        if (n < 0 || n >= w * h || seen[n]) continue;
                        if ((n == at - 1 || n == at + 1) && n / w != y) continue;
                        if (!view[view.OriginX + n % w, view.OriginY + n / w].Has(NavCellFlags.Water)) continue;
                        seen[n] = true; queue.Enqueue(n);
                    }
                }
                if (edge || cells.Count > SmallWaterCells) continue;
                var depth = new System.Collections.Generic.Dictionary<int, int>();
                foreach (int c in cells) { depth.TryGetValue(c % w, out int d); depth[c % w] = d + 1; }
                bool shallow = true;
                foreach (var d in depth.Values) if (d > SmallWaterDepth) shallow = false;
                if (!shallow) continue;
                mask ??= new bool[w * h];
                foreach (int c in cells) mask[c] = true;
            }
            return mask;
        }
        public static bool Near(in GridOverlay world, in TileRect body, int gap = RequiredGap) =>
            (world.FlagsIn(new TileRect(body.MinX - gap, body.MinY - gap, body.MaxX + gap, body.MaxY + gap)) & NavCellFlags.Water) != 0;
        public static bool Near(in GridOverlay world, int x, int feet, int cols, int rows, int gap = RequiredGap) =>
            Near(world, new TileRect(x, feet - rows + 1, x + cols - 1, feet), gap);
        public static bool Near(in GridOverlay world, in PxBox body, int gap = RequiredGap) => Near(world, TileRect.Covering(body), gap);

        // 执行前复核(NavRunner),和规划器(LabelSearch.WaterCells/NearWaterMap)同一套规矩:小水洼不算水,跳/飞只看落点
        // (11-09 测试:规划器改了这里没改,开工前一直判"下一段不能保持间隔",原地重规划 30 次)
        public static bool EdgeNear(in GridOverlay world, NavEdge edge, NavProfile profile)
        {
            var small = world.View != null ? SmallWaterMask(world.View) : null;
            var to = edge.To.Tile;
            if (NearReal(world, new TileRect(to.X, to.Y - profile.BodyRows + 1, to.X + profile.BodyCols - 1, to.Y), small)) return true;
            foreach (var sweep in edge.Sweeps)
            {
                int low = Math.Min(sweep.FromFeet, sweep.ToFeet), high = Math.Max(sweep.FromFeet, sweep.ToFeet);
                if (NearReal(world, new TileRect(sweep.Col, low - profile.BodyRows + 1, sweep.Col + profile.BodyCols - 1, high), small)) return true;
            }
            foreach (var edit in edge.Edits)
                if (edit.Kind == EditKind.Clear && NearReal(world, new TileRect(edit.Tile.X, edit.Tile.Y, edit.Tile.X, edit.Tile.Y), small)) return true;
            return false;
        }

        // body 外扩 gap 格里有没有"真的"水(小水洼的水格不算)
        static bool NearReal(in GridOverlay world, in TileRect body, bool[] small, int gap = RequiredGap)
        {
            var r = new TileRect(body.MinX - gap, body.MinY - gap, body.MaxX + gap, body.MaxY + gap);
            if ((world.FlagsIn(r) & NavCellFlags.Water) == 0) return false;
            if (small == null) return true;
            var v = world.View;
            for (int y = r.MinY; y <= r.MaxY; y++)
                for (int x = r.MinX; x <= r.MaxX; x++)
                {
                    if (!world[x, y].Has(NavCellFlags.Water)) continue;
                    int lx = x - v.OriginX, ly = y - v.OriginY;
                    bool inside = lx >= 0 && ly >= 0 && lx < v.Width && ly < v.Height;
                    if (!inside || !small[ly * v.Width + lx]) return true;
                }
            return false;
        }
    }
}
