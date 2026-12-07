using System;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
    internal sealed record MapRectRequest(int X0, int Y0, int W, int H, int Step)
    {
        internal const int MaxOutputCells = 4096;
        internal const int MaxCoveredTiles = 512 * 512;
        internal int OutW => (W - 1) / Step + 1;
        internal int OutH => (H - 1) / Step + 1;

        internal static bool TryParse(string payload, out MapRectRequest request, out string error,
            bool checkOutputLimit = true)
        {
            request = null;
            error = "";
            try
            {
                using var doc = JsonDocument.Parse(payload ?? "{}");
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !Integer(root, "x0", null, out int x0)
                    || !Integer(root, "y0", null, out int y0)
                    || !Integer(root, "w", 64, out int w)
                    || !Integer(root, "h", 64, out int h)
                    || !Integer(root, "step", 1, out int step)
                    || w <= 0 || h <= 0 || step <= 0)
                {
                    error = JsonSerializer.Serialize(new { ok = false, error = "bad_request",
                        detail = "x0,y0 must be int32 tile coordinates; w,h,step must be positive int32 integers (defaults: 64,64,1)." });
                    return false;
                }
                // 9.9(11-05 直播):以前不认 x1/y1,给了也总是 64×64。给了就按 [x0,x1]×[y0,y1](含两端)算 w/h
                if (Integer(root, "x1", int.MinValue, out int x1) && x1 != int.MinValue) w = x1 - x0 + 1;
                if (Integer(root, "y1", int.MinValue, out int y1) && y1 != int.MinValue) h = y1 - y0 + 1;
                if (w <= 0 || h <= 0)
                {
                    error = JsonSerializer.Serialize(new { ok = false, error = "bad_request", detail = "x1/y1 must be >= x0/y0." });
                    return false;
                }
                request = new MapRectRequest(x0, y0, w, h, step);
                if ((long)w * h > MaxCoveredTiles)
                {
                    error = JsonSerializer.Serialize(new { ok = false, error = "coverage_too_large",
                        max_covered_tiles = MaxCoveredTiles, covered_tiles = (long)w * h,
                        detail = "Split the rectangle into requests covering at most 262144 tiles each; increasing step does not reduce tile scanning." });
                    return false;
                }
                if (checkOutputLimit && (long)request.OutW * request.OutH > MaxOutputCells)
                {
                    int lo = 1, hi = Math.Max(w, h);
                    while (lo < hi)
                    {
                        int mid = lo + (hi - lo) / 2;
                        if ((long)((w - 1) / mid + 1) * ((h - 1) / mid + 1) <= MaxOutputCells) hi = mid;
                        else lo = mid + 1;
                    }
                    error = JsonSerializer.Serialize(new { ok = false, error = "output_too_large",
                        max_cells = MaxOutputCells, out_w = request.OutW, out_h = request.OutH,
                        required_step = lo, detail = "Increase step to required_step or reduce w/h." });
                    return false;
                }
                return true;
            }
            catch (JsonException)
            {
                error = "{\"ok\":false,\"error\":\"bad_json\"}";
                return false;
            }
        }

        internal static bool Integer(JsonElement root, string name, int? fallback, out int value)
        {
            value = fallback ?? 0;
            if (!root.TryGetProperty(name, out var item)) return fallback.HasValue;
            return item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out value);
        }
    }

    internal static class MapRect
    {
        const int HighestRank = 13;
        // Must run on the game thread. No player coordinates, writes, or exploration flags.
        internal static (int Status, string Body) Capture(MapRectRequest request)
        {
            if (Main.gameMenu)
                return (503, "{\"ok\":false,\"error\":\"no_world\"}");
            string[] rows = new string[request.OutH];
            for (int row = 0; row < rows.Length; row++)
            {
                var chars = new char[request.OutW];
                int dy = row * request.Step;
                int blockH = Math.Min(request.Step, request.H - dy);
                for (int col = 0; col < chars.Length; col++)
                {
                    int dx = col * request.Step;
                    int blockW = Math.Min(request.Step, request.W - dx);
                    char best = '?';
                    int rank = 0;
                    for (int by = 0; by < blockH && rank < HighestRank; by++)
                    {
                        long y = (long)request.Y0 + dy + by;
                        for (int bx = 0; bx < blockW; bx++)
                        {
                            long x = (long)request.X0 + dx + bx;
                            char symbol = x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY
                                ? '?' : TerrainSymbols.Symbol(TerrainSymbols.Category(Main.tile[(int)x, (int)y]));
                            int candidate = Rank(symbol);
                            if (candidate > rank) { best = symbol; rank = candidate; }
                            // Only the highest priority symbol permits an early exit.
                            // Stopping at ordinary stone would hide ore later in this block.
                            if (rank == HighestRank) break;
                        }
                    }
                    chars[col] = best;
                }
                rows[row] = new string(chars);
            }
            return (200, JsonSerializer.Serialize(new { ok = true, x0 = request.X0, y0 = request.Y0,
                w = request.W, h = request.H, step = request.Step,
                out_w = request.OutW, out_h = request.OutH, rows, ores = OreSummary(request) }));
        }

        // 5.2(11-05 直播):图上的 O 不分矿种,第一坨"狱石"挖出来是银矿。字母不改(别处还在认 O),
        // 另给一份清单:矩形里每种矿多少格、名字、几个样本坐标(相隔 5 格以上算另一坨),挖之前先对一下
        internal static object[] OreSummary(MapRectRequest r)
        {
            var byType = new System.Collections.Generic.Dictionary<int, (int count, System.Collections.Generic.List<(int x, int y)> spots)>();
            int x1 = Math.Min(Main.maxTilesX - 1, r.X0 + r.W - 1), y1 = Math.Min(Main.maxTilesY - 1, r.Y0 + r.H - 1);
            for (int y = Math.Max(0, r.Y0); y <= y1; y++)
                for (int x = Math.Max(0, r.X0); x <= x1; x++)
                {
                    var t = Main.tile[x, y];
                    if (!t.HasTile || !Terraria.ID.TileID.Sets.Ore[t.TileType]) continue;
                    int type = t.TileType;
                    if (!byType.TryGetValue(type, out var e)) e = (0, new System.Collections.Generic.List<(int, int)>());
                    e.count++;
                    if (e.spots.Count < 5)
                    {
                        bool near = false;
                        foreach (var s in e.spots) if (Math.Abs(s.x - x) <= 5 && Math.Abs(s.y - y) <= 5) { near = true; break; }
                        if (!near) e.spots.Add((x, y));
                    }
                    byType[type] = e;
                }
            var order = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, (int count, System.Collections.Generic.List<(int x, int y)> spots)>>(byType);
            order.Sort((a, b) => b.Value.count.CompareTo(a.Value.count));
            var list = new System.Collections.Generic.List<object>();
            foreach (var kv in order)
            {
                string name;
                try { name = Lang.GetMapObjectName(Terraria.Map.MapHelper.TileToLookup(kv.Key, 0)); } catch { name = ""; }
                string id = Terraria.ID.TileID.Search.TryGetName(kv.Key, out var n) ? n : kv.Key.ToString();
                var spots = new int[kv.Value.spots.Count][];
                for (int i = 0; i < spots.Length; i++) spots[i] = new[] { kv.Value.spots[i].x, kv.Value.spots[i].y };
                list.Add(new { type = kv.Key, id, name, count = kv.Value.count, spots });
            }
            return list.ToArray();
        }

        // Keep danger, chests, life crystals and ore visible in mixed stone blocks.
        internal static int Rank(char symbol) => symbol switch
        {
            '!' => 13, 'C' => 12, 'V' => 11, 'O' => 10, 'x' => 10, '#' => 9, '=' => 8,
            'L' => 7, 'S' => 6, 'H' => 5, '~' => 4,
            'T' => 3, '+' => 3, 'w' => 2, '.' => 1, _ => 0
        };
    }
}
