using System;

namespace AiTerra
{
    public sealed record BombThrow(float AimX, float AimY, int HitX, int HitY, int FlightTicks);
    // Sticky-bomb dry-air model: actual item shootSpeed, gravity 0.2 after 10 ticks.
    // Predict only the first impact; success remains an observed explosion/world change.
    public static class BombAim
    {
        public static BombThrow Solve(float startX, float startY, float goalX, float goalY, float speed, Func<int, int, bool> solid)
        {
            if (!(speed > 0) || !float.IsFinite(speed)) return null;
            float rayX = goalX - startX, rayY = goalY - startY;
            float length = MathF.Sqrt(rayX * rayX + rayY * rayY);
            if (!float.IsFinite(length) || length <= 0 || length > 32000) return null;
            float wallX = goalX, wallY = goalY;
            bool wall = false;
            for (float d = 4; d <= length; d += 4)
            {
                float x = startX + rayX * d / length, y = startY + rayY * d / length;
                if (!solid((int)MathF.Floor(x / 16), (int)MathF.Floor(y / 16))) continue;
                wallX = MathF.Floor(x / 16) * 16 + 8; wallY = MathF.Floor(y / 16) * 16 + 8; wall = true; break;
            }
            if (!wall) return null;
            BombThrow best = null; float bestScore = float.PositiveInfinity;
            for (int degrees = -180; degrees < 180; degrees += 2)
            {
                float angle = degrees * MathF.PI / 180;
                float vx = MathF.Cos(angle) * speed, vy = MathF.Sin(angle) * speed;
                float x = startX, y = startY;
                for (int tick = 0; tick < 180; tick++)
                {
                    if (tick >= 10) vy = MathF.Min(16, vy + 0.2f);
                    x += vx; y += vy;
                    bool hit = false; int hx = 0, hy = 0;
                    for (int dy = -6; dy <= 6 && !hit; dy += 6)
                        for (int dx = -6; dx <= 6; dx += 6)
                        {
                            hx = (int)MathF.Floor((x + dx) / 16); hy = (int)MathF.Floor((y + dy) / 16);
                            if (solid(hx, hy)) { hit = true; break; }
                        }
                    if (!hit) continue;
                    float ex = hx * 16 + 8 - wallX, ey = hy * 16 + 8 - wallY;
                    float error = ex * ex + ey * ey;
                    float awayX = x - startX, awayY = y - startY;
                    if (error <= 32 * 32 && awayX * awayX + awayY * awayY >= 32 * 32 && error + tick < bestScore)
                    {
                        bestScore = error + tick;
                        best = new BombThrow(startX + MathF.Cos(angle) * 400, startY + MathF.Sin(angle) * 400, hx, hy, tick + 1);
                    }
                    break;
                }
            }
            return best;
        }
    }
}
