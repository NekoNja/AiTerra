using System;

namespace AiTerra.Nav.Core
{
    public static class SnapshotWindow
    {
        public const int MaxRetries = 2;
        public const int MaxCells = 1024 * 1024;
        public static bool TryCreate(TilePos from, TilePos goal, int retry, int worldWidth, int worldHeight, out TileRect bounds)
        {
            bounds = default;
            if (worldWidth <= 0 || worldHeight <= 0 || retry < 0 || retry > MaxRetries
                || from.X < 0 || from.Y < 0 || goal.X < 0 || goal.Y < 0
                || from.X >= worldWidth || goal.X >= worldWidth || from.Y >= worldHeight || goal.Y >= worldHeight) return false;
            int span = Math.Abs(from.X - goal.X) + 1;
            if (span > 1400) return false;
            int scale = 1 << retry;
            int side = Math.Min(64 * scale, (1400 - span) / 2);
            int left = Math.Max(0, Math.Min(from.X, goal.X) - side), right = Math.Min(worldWidth - 1, Math.Max(from.X, goal.X) + side);
            int top = Math.Max(0, Math.Min(from.Y, goal.Y) - 104 * scale), bottom = Math.Min(worldHeight - 1, Math.Max(from.Y, goal.Y) + 168 * scale);
            if ((long)(right - left + 1) * (bottom - top + 1) > MaxCells) return false;
            bounds = new TileRect(left, top, right, bottom);
            return true;
        }
    }
}
