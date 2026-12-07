using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AiTerra.Nav.Core
{
    // 一次规划的完整输入(快照、起点、目标、库存、参数)加结果摘要,写成 JSON,离线用 digbench --snap 原样复现。
    // 超预算/超时的规划才存(RoutePlanner.SlowPlanSink)。格子按 8 字节打包(flags | mine<<32 | liquid<<48 | shape<<56)
    // 再 base64,一个 184x235 的窗口约 450KB
    public sealed class PlanDump
    {
        public int Version { get; set; } = 1;
        public int OriginX { get; set; }
        public int OriginY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int ViewVersion { get; set; }
        public string Cells { get; set; }
        public NavProfile Profile { get; set; }
        public int StartX { get; set; }
        public int StartY { get; set; }
        public int StartKind { get; set; }
        public int StartSide { get; set; }
        public string GoalType { get; set; }
        public int GoalX { get; set; }
        public int GoalY { get; set; }
        public int GoalRadius { get; set; }
        public bool GoalInteraction { get; set; }
        public int[][] Stock { get; set; } = Array.Empty<int[]>();
        public bool IgnoreWater { get; set; }
        public bool NoDig { get; set; }
        public bool NoMine { get; set; }
        public int[][] Blocked { get; set; } = Array.Empty<int[]>();
        public string Status { get; set; }
        public int Expanded { get; set; }
        public double ElapsedMs { get; set; }
        public bool TimedOut { get; set; }
        public string Profiler { get; set; }

        public PlanDump() { }

        public PlanDump(GridView view, NavProfile profile, AnchorPose start, NavGoal goal, ResourceVector stock,
            bool ignoreWater, bool noDig, bool noMine, IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blocked,
            string status, int expanded, double elapsedMs, bool timedOut, string profiler)
        {
            OriginX = view.OriginX;
            OriginY = view.OriginY;
            Width = view.Width;
            Height = view.Height;
            ViewVersion = view.Version;
            var bytes = new byte[view.Width * view.Height * 8];
            int at = 0;
            for (int y = 0; y < view.Height; y++)
                for (int x = 0; x < view.Width; x++, at += 8)
                    BitConverter.TryWriteBytes(bytes.AsSpan(at, 8), Pack(view[view.OriginX + x, view.OriginY + y]));
            Cells = Convert.ToBase64String(bytes);
            Profile = profile;
            StartX = start.Tile.X;
            StartY = start.Tile.Y;
            StartKind = (int)start.Kind;
            StartSide = (int)start.Side;
            GoalType = goal.GetType().Name;
            GoalX = goal.Requested.X;
            GoalY = goal.Requested.Y;
            GoalRadius = goal is NearestStand near ? near.Radius : 0;
            GoalInteraction = goal is ReachTile reach && reach.Interaction;
            Stock = stock.Items.Select(kv => new[] { kv.Key, kv.Value }).ToArray();
            IgnoreWater = ignoreWater;
            NoDig = noDig;
            NoMine = noMine;
            Blocked = blocked == null
                ? Array.Empty<int[]>()
                : blocked.Select(b => new[] { (int)b.Kind, b.From.X, b.From.Y, b.To.X, b.To.Y }).ToArray();
            Status = status;
            Expanded = expanded;
            ElapsedMs = elapsedMs;
            TimedOut = timedOut;
            Profiler = profiler;
        }

        static ulong Pack(in NavCell c) =>
            (ulong)(uint)c.Flags | (ulong)c.MineTicks << 32 | (ulong)c.LiquidAmount << 48 | (ulong)(byte)c.Shape << 56;

        static NavCell Unpack(ulong v) =>
            new((NavCellFlags)(uint)v, (ushort)(v >> 32), (byte)(v >> 48), (TileShape)(byte)(v >> 56));

        public GridView View()
        {
            var bytes = Convert.FromBase64String(Cells);
            var cells = new NavCell[Width * Height];
            for (int i = 0; i < cells.Length; i++)
                cells[i] = Unpack(BitConverter.ToUInt64(bytes, i * 8));
            return new GridView(OriginX, OriginY, Width, Height, cells, ViewVersion);
        }

        public AnchorPose Start => new(new TilePos(StartX, StartY), (PoseKind)StartKind, (RopeSide)StartSide);

        public NavGoal Goal()
        {
            var at = new TilePos(GoalX, GoalY);
            return GoalType switch
            {
                nameof(StandAt) => new StandAt(at),
                nameof(NearestStand) => new NearestStand(at, Math.Max(1, GoalRadius)),
                nameof(ReachTile) => new ReachTile(at, GoalInteraction),
                nameof(MineTile) => new MineTile(at),
                _ => throw new InvalidDataException($"不认识的目标类型 {GoalType}")
            };
        }

        public ResourceVector StockVector() =>
            ResourceVector.From(Stock.Select(p => new KeyValuePair<int, int>(p[0], p[1])));

        public HashSet<(EdgeKind Kind, TilePos From, TilePos To)> BlockedMoves() =>
            Blocked.Length == 0
                ? null
                : new HashSet<(EdgeKind, TilePos, TilePos)>(Blocked.Select(b => ((EdgeKind)b[0], new TilePos(b[1], b[2]), new TilePos(b[3], b[4]))));

        static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

        public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, Json));

        public static PlanDump Load(string path) => JsonSerializer.Deserialize<PlanDump>(File.ReadAllText(path), Json);
    }
}
