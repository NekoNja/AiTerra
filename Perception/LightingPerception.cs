using System;
using System.Globalization;
using System.Collections.Generic;
using Terraria;

namespace AiTerra
{
    public sealed record GridLighting(int Radius, int Width, int Height, int OriginX, int OriginY,
        int Threshold, string Metric, bool Available, float? MeanBrightness,
        float? MinBrightness, float? MaxBrightness, float? CenterBrightness,
        int SampleCount, int ExpectedSampleCount, int DarkCellCount, bool? NeedsLight,
        string AgentPrompt, IReadOnlyList<string> RecommendedItems, float?[][] Samples);

    public static class LightingPerception
    {
        public const int Radius = 3;
        public const int Size = Radius * 2 + 1;
        public const int Threshold = 40;

        // excludePets:扣掉光宠物(AI 娘白龙等)那份光,见 PetLight。自动插火把用,画面不变
        public static GridLighting Capture(Player player, bool excludePets = false)
        {
            int cx = (int)MathF.Floor(player.Center.X / PerceptionGridSystem.TileSize);
            int cy = (int)MathF.Floor(player.Center.Y / PerceptionGridSystem.TileSize);
            return Sample(cx, cy, Main.maxTilesX, Main.maxTilesY,
                Main.dedServ ? (_, _) => float.NaN : excludePets ? PetLight.BrightnessReader(cx, cy) : ReadGameBrightness);
        }

        static float ReadGameBrightness(int x, int y)
        {
            // Lighting is client-side and may not be initialized during a world transition.
            try { return Lighting.Brightness(x, y); }
            catch (Exception error) when (error is NullReferenceException or IndexOutOfRangeException
                or InvalidOperationException or TypeInitializationException) { return float.NaN; }
        }

        // A raw light of 1 is 100. HDR/global-brightness values above 1 saturate at 100.
        // Out-of-world and unavailable values remain null rather than fabricated darkness.
        public static GridLighting Sample(int cx, int cy, int worldWidth, int worldHeight,
            Func<int, int, float> brightnessReader)
        {
            var samples = new float?[Size][];
            int count = 0, expected = 0, dark = 0;
            double total = 0;
            float min = 100, max = 0;
            for (int row = 0; row < Size; row++)
            {
                samples[row] = new float?[Size];
                int y = cy - Radius + row;
                for (int col = 0; col < Size; col++)
                {
                    int x = cx - Radius + col;
                    if (x < 0 || y < 0 || x >= worldWidth || y >= worldHeight) continue;
                    expected++;
                    float raw = brightnessReader(x, y);
                    if (!float.IsFinite(raw)) continue;
                    float value = Math.Clamp(raw, 0f, 1f) * 100f;
                    samples[row][col] = value;
                    count++; total += value; min = Math.Min(min, value); max = Math.Max(max, value);
                    if (value < Threshold) dark++;
                }
            }
            bool available = count > 0 && count == expected;
            float? mean = count > 0 ? (float)(total / count) : null;
            bool? needsLight = available ? mean.Value < Threshold : null;
            string prompt = needsLight == true
                ? "周围7×7格平均亮度为" + mean.Value.ToString("0.##", CultureInfo.InvariantCulture)
                    + "/100，低于40，需要照明物（火把或荧光棒）。"
                : "";
            return new GridLighting(Radius, Size, Size, cx - Radius, cy - Radius, Threshold,
                "mean_7x7", available, mean, count > 0 ? min : null, count > 0 ? max : null,
                samples[Radius][Radius], count, expected, dark, needsLight, prompt,
                needsLight == true ? new[] { "火把", "荧光棒" } : Array.Empty<string>(), samples);
        }
    }
}
