using System;
using System.Linq;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
    internal sealed record FindRequest(int Radius, string Kind, int Limit, int Offset, int? Cx, int? Cy)
    {
        internal const int MaxRadius = 255; // (2r+1)^2 <= 262144 raw tiles.
        internal static bool TryParse(string payload, out FindRequest request, out string error)
        {
            request = null;
            error = "{\"ok\":false,\"error\":\"bad_request\",\"detail\":\"radius must be 0..255 (default 200); kind all/chest/life_crystal/tombstone/orb; limit 1..64 (default 32); offset >=0; optional cx/cy must be supplied together as int32 tile coordinates.\"}";
            try
            {
                using var doc = JsonDocument.Parse(payload ?? "{}");
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                string kind = "all";
                if (root.TryGetProperty("kind", out var item))
                    kind = item.ValueKind == JsonValueKind.String ? item.GetString().Trim().ToLowerInvariant() : "";
                bool hasCx = root.TryGetProperty("cx", out _), hasCy = root.TryGetProperty("cy", out _);
                if (kind is not ("all" or "chest" or "life_crystal" or "tombstone" or "orb") || hasCx != hasCy
                    || !MapRectRequest.Integer(root, "radius", 200, out int radius) || radius < 0
                    || !MapRectRequest.Integer(root, "limit", 32, out int limit) || limit < 1 || limit > 64
                    || !MapRectRequest.Integer(root, "offset", 0, out int offset) || offset < 0
                    || !MapRectRequest.Integer(root, "cx", 0, out int cx)
                    || !MapRectRequest.Integer(root, "cy", 0, out int cy)) return false;
                if (radius > MaxRadius)
                {
                    error = JsonSerializer.Serialize(new { ok = false, error = "coverage_too_large",
                        max_radius = MaxRadius, max_covered_tiles = MapRectRequest.MaxCoveredTiles,
                        detail = "Reduce radius or search several centers; radius 200 scans at most 401x401 tiles." });
                    return false;
                }
                request = new FindRequest(radius, kind, limit, offset, hasCx ? cx : null, hasCy ? cy : null);
                return true;
            }
            catch (JsonException)
            {
                error = "{\"ok\":false,\"error\":\"bad_json\"}";
                return false;
            }
        }
    }

    internal static class FindTreasures
    {
        // All world/player reads and object normalization happen on the game thread.
        internal static (int Status, string Body) Capture(FindRequest request)
        {
            if (Main.gameMenu) return (503, "{\"ok\":false,\"error\":\"no_world\"}");
            var player = Main.LocalPlayer;
            if (!request.Cx.HasValue && (player == null || !player.active))
                return (503, "{\"ok\":false,\"error\":\"no_player\"}");
            int cx = request.Cx ?? (int)MathF.Floor(player.Center.X / 16);
            int cy = request.Cy ?? (int)MathF.Floor(player.Center.Y / 16);
            if (cx < 0 || cy < 0 || cx >= Main.maxTilesX || cy >= Main.maxTilesY)
                return (400, "{\"ok\":false,\"error\":\"bad_center\"}");
            int r = request.Radius;
            var rect = new MapRectRequest(cx - r, cy - r, 2 * r + 1, 2 * r + 1, 1);
            var found = MapSearch.Collect(rect, request.Kind)
                .Where(hit => (long)(hit.X - cx) * (hit.X - cx) + (long)(hit.Y - cy) * (hit.Y - cy) <= (long)r * r)
                .Select(hit => WithDirection(hit, cx, cy))
                .OrderBy(hit => hit.Dist).ThenBy(hit => hit.Y).ThenBy(hit => hit.X).ToList();
            var results = found.Skip(request.Offset).Take(request.Limit)
                .Select(hit => hit with { Dist = Math.Round(hit.Dist.Value, 2) }).ToArray();
            return (200, JsonSerializer.Serialize(new
            {
                ok = true, center = new { x = cx, y = cy }, radius = r, kind = request.Kind,
                limit = request.Limit, offset = request.Offset, count = results.Length, total = found.Count,
                has_more = (long)request.Offset + results.Length < found.Count,
                tick = Main.GameUpdateCount, results
            }, MapSearch.JsonOptions));
        }

        internal static MapSearchHit WithDirection(MapSearchHit hit, int cx, int cy)
        {
            int dx = hit.X - cx, dy = hit.Y - cy;
            string code = "here", text = "当前位置";
            if (dx != 0 || dy != 0)
            {
                int sector = ((int)Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) + 8) % 8;
                code = new[] { "E", "SE", "S", "SW", "W", "NW", "N", "NE" }[sector];
                text = new[] { "右方", "右下方", "下方", "左下方", "左方", "左上方", "上方", "右上方" }[sector];
            }
            return hit with { Dist = Math.Sqrt((long)dx * dx + (long)dy * dy), Dx = dx, Dy = dy,
                Direction = code, DirectionText = text };
        }
    }
}
