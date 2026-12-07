using System;
using System.Diagnostics;
using System.Text;

namespace AiTerra.Nav.Core
{
    // 规划器的分段计时。平时关着,只多一次 bool 判断;基准(digbench)打开后按生成器/阶段累计耗时和次数
    public static class NavProfiler
    {
        public static bool Enabled;

        public const int Walk = 0, StepUp = 1, FallOff = 2, Bridge = 3, MineForward = 4, MineStairUp = 5, RopeDown = 6,
            Jumps = 7, PlaceJumps = 8, PillarUp = 9, Drop = 10, MineDown = 11, RopeGrab = 12, RopeDropIn = 13, RopeUp = 14,
            MineTarget = 15, Rope = 16, Apply = 17, Insert = 18, Pop = 19, Flights = 20, Grapples = 21, Slots = 22;

        static readonly string[] Names =
        {
            "Walk", "StepUp", "FallOff", "Bridge", "MineForward", "MineStairUp", "RopeDown", "Jumps", "PlaceJumps", "PillarUp",
            "Drop", "MineDown", "RopeGrab", "RopeDropIn", "RopeUp", "MineTarget", "Rope", "Apply", "Insert", "Pop", "Flights", "Grapples"
        };

        public static readonly long[] Ticks = new long[Slots];
        public static readonly long[] Calls = new long[Slots];

        public static void Reset()
        {
            Array.Clear(Ticks);
            Array.Clear(Calls);
        }

        public static long Stamp() => Enabled ? Stopwatch.GetTimestamp() : 0;

        // 把从 t 到现在的时间记到 slot 上,再把 t 拨到现在
        public static void Lap(int slot, ref long t)
        {
            if (!Enabled) return;
            long now = Stopwatch.GetTimestamp();
            Ticks[slot] += now - t;
            Calls[slot]++;
            t = now;
        }

        public static string Report()
        {
            long total = 0;
            foreach (long t in Ticks) total += t;
            if (total == 0) return "(无数据)";
            var sb = new StringBuilder();
            for (int i = 0; i < Slots; i++)
            {
                if (Ticks[i] == 0) continue;
                double ms = Ticks[i] * 1000.0 / Stopwatch.Frequency;
                sb.Append($"{Names[i]} {100.0 * Ticks[i] / total:0}% {ms:0}ms ");
            }
            return sb.ToString();
        }
    }
}
