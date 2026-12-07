using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // Only natural solid terrain connected to the bottom of this surface window belongs to the mainland.
    // Trees, roofs, ropes, platforms and disconnected sky islands cannot become surface navigation goals.
    public static class MainlandSurface
    {
        public const double WideFraction = 0.4;
        static bool Ground(NavCell cell) => cell.Has(NavCellFlags.Solid) && !cell.Has(NavCellFlags.Unknown | NavCellFlags.Built | NavCellFlags.Furniture | NavCellFlags.Axe | NavCellFlags.Rope | NavCellFlags.Hazard);
        public static int[] Trace(GridView view, int? wideFromY = null)
        {
            int width = view.Width, height = view.Height;
            var top = new int[width]; Array.Fill(top, int.MaxValue);
            var seen = new bool[width * height]; var queue = new Queue<int>();
            void Add(int x, int y)
            {
                if (x < 0 || y < 0 || x >= width || y >= height) return;
                int i = y * width + x;
                if (seen[i] || !Ground(view[view.OriginX + x, view.OriginY + y])) return;
                seen[i] = true; queue.Enqueue(i);
            }
            for (int x = 0; x < width; x++) Add(x, height - 1);
            while (queue.Count > 0)
            {
                int i = queue.Dequeue(), x = i % width, y = i / width;
                top[x] = Math.Min(top[x], y + view.OriginY);
                Add(x - 1, y); Add(x + 1, y); Add(x, y - 1); Add(x, y + 1);
            }
            // A very broad cave can separate the surface layer from the bottom inside this bounded window.
            // Keep broad strata below the sky cutoff; ordinary floating islands remain isolated.
            // "Broad" used to mean edge to edge. On 11-06 the old world's home surface (rows 305~317) was cut into
            // pieces by the 3332 hellevator, corruption chasms and dug shafts, no piece reached both window edges,
            // and every column from 3100 to 3400 resolved to the stratum at rows 500~560. A piece covering
            // WideFraction of the window is land, not an island.
            if (wideFromY.HasValue)
                for (int row = Math.Max(0, wideFromY.Value - view.OriginY); row < height; row++) for (int col = 0; col < width; col++)
                    {
                        int begin = row * width + col;
                        if (seen[begin] || !Ground(view[view.OriginX + col, view.OriginY + row])) continue;
                        var component = new List<int>(); Add(col, row);
                        int left = width, right = -1;
                        while (queue.Count > 0)
                        {
                            int i = queue.Dequeue(), x = i % width, y = i / width;
                            component.Add(i); left = Math.Min(left, x); right = Math.Max(right, x);
                            Add(x - 1, y); Add(x + 1, y); Add(x, y - 1); Add(x, y + 1);
                        }
                        if (left == 0 && right == width - 1 || right - left + 1 >= width * WideFraction)
                            foreach (int i in component) { int x = i % width, y = i / width; top[x] = Math.Min(top[x], y + view.OriginY); }
                    }
            return top;
        }

        // A column whose surface sits this far below the highest surface within the radius is a pit or a shaft:
        // on 11-06 x=3332 (the hellevator) resolved to row 587 while its neighbours were at ~305.
        public const int PitDepth = 12;

        public static TilePos? Stand(GridView view, int column, NavProfile profile, int radius = 8, bool avoidWater = true, int? wideFromY = null)
        {
            var top = Trace(view, wideFromY); var world = new GridOverlay(view);
            int highest = int.MaxValue;
            for (int x = column - radius; x <= column + radius; x++)
            {
                int local = x - view.OriginX;
                if (local >= 0 && local < top.Length) highest = Math.Min(highest, top[local]);
            }
            // First pass skips pits and shafts; only if nothing near the high ground is standable take any column
            foreach (bool skipPits in new[] { true, false })
                for (int distance = 0; distance <= radius; distance++)
                    foreach (int x in new[] { column - distance, column + distance })
                    {
                        int local = x - view.OriginX;
                        if (local < 0 || local >= top.Length || top[local] == int.MaxValue) continue;
                        if (skipPits && top[local] > highest + PitDepth) continue;
                        int feet = top[local] - 1;
                        for (int left = x - profile.BodyCols + 1; left <= x; left++)
                            if (world.Standable(left, feet, profile.BodyCols, profile.BodyRows)
                                && (!avoidWater || !WaterClearance.Near(world, left, feet, profile.BodyCols, profile.BodyRows)))
                                return new TilePos(left, feet);
                    }
            return null;
        }
    }
}
