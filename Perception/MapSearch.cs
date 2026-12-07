using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;

namespace AiTerra
{
    internal sealed record MapSearchRequest(MapRectRequest Rect, string Kind, int Limit, int Offset)
    {
        internal static bool TryParse(string payload, out MapSearchRequest request, out string error)
        {
            request = null;
            // Search scans raw tiles and returns coordinates, so map character count is irrelevant.
            if (!MapRectRequest.TryParse(payload, out var rect, out error, checkOutputLimit: false))
                return false;
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            string kind = "all";
            if (root.TryGetProperty("kind", out var item))
                kind = item.ValueKind == JsonValueKind.String ? item.GetString().Trim().ToLowerInvariant() : "";
            if (kind is not ("all" or "chest" or "life_crystal" or "tombstone" or "orb")
                || !MapRectRequest.Integer(root, "limit", 32, out int limit) || limit < 1 || limit > 64
                || !MapRectRequest.Integer(root, "offset", 0, out int offset) || offset < 0
                || root.TryGetProperty("step", out _))
            {
                error = "{\"ok\":false,\"error\":\"bad_request\",\"detail\":\"kind must be all/chest/life_crystal/tombstone/orb; limit must be 1..64 (default 32); offset must be >=0 (default 0). Search reads every tile; omit step.\"}";
                return false;
            }
            request = new MapSearchRequest(rect, kind, limit, offset);
            return true;
        }
    }

    internal sealed record MapSearchHit(string Kind, int X, int Y, int TileId,
        int Width, int Height, bool Actuated, bool? Locked, bool? Trapped,
        string Name, string ChestType, int? Style,
        double? Dist = null, int? Dx = null, int? Dy = null,
        string Direction = null, string DirectionText = null);

    internal static class MapSearch
    {
        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        // Main-thread only. An object intersecting the rectangle is returned once at its anchor,
        // even when its top-left corner lies just outside the requested region.
        internal static (int Status, string Body) Capture(MapSearchRequest request)
        {
            if (Main.gameMenu) return (503, "{\"ok\":false,\"error\":\"no_world\"}");
            var all = Collect(request.Rect, request.Kind);
            var results = all.Skip(request.Offset).Take(request.Limit).ToArray();
            var rect = request.Rect;
            return (200, JsonSerializer.Serialize(new
            {
                ok = true, x0 = rect.X0, y0 = rect.Y0, w = rect.W, h = rect.H,
                kind = request.Kind, limit = request.Limit, offset = request.Offset,
                count = results.Length, total = all.Count,
                has_more = (long)request.Offset + results.Length < all.Count,
                tick = Main.GameUpdateCount, results
            }, JsonOptions));
        }

        internal static List<MapSearchHit> Collect(MapRectRequest rect, string filter)
        {
            int left = (int)Math.Clamp((long)rect.X0, 0, Main.maxTilesX);
            int top = (int)Math.Clamp((long)rect.Y0, 0, Main.maxTilesY);
            int right = (int)Math.Clamp((long)rect.X0 + rect.W, 0, Main.maxTilesX);
            int bottom = (int)Math.Clamp((long)rect.Y0 + rect.H, 0, Main.maxTilesY);
            var seen = new HashSet<(int X, int Y)>();
            var results = new List<MapSearchHit>();
            int width = right - left;
            for (long cell = 0, cells = (long)width * Math.Max(0, bottom - top); width > 0 && cell < cells; cell++)
                {
                    int x = left + (int)(cell % width), y = top + (int)(cell / width);
                    var tile = Main.tile[x, y];
                    if (!tile.HasTile) continue;
                    int type = tile.TileType;
                    bool trapped = TileID.Sets.BasicChestFake[type];
                    bool chest = trapped || TileID.Sets.BasicChest[type];
                    string kind = type switch
                    {
                        _ when chest => "chest",
                        TileID.Heart => "life_crystal",
                        TileID.Tombstones => "tombstone",
                        TileID.ShadowOrbs => "orb",
                        _ => null,
                    };
                    if (kind == null || (filter != "all" && kind != filter)) continue;
                    var anchor = TileObjectData.TopLeft(x, y);
                    int ax = anchor.X >= 0 ? anchor.X : x, ay = anchor.Y >= 0 ? anchor.Y : y;
                    if (!seen.Add((ax, ay))) continue;
                    var data = TileObjectData.GetTileData(tile);
                    int style = TileObjectData.GetTileStyle(tile);
                    int[] drops = type is TileID.Containers or TileID.FakeContainers ? Chest.chestItemSpawn
                        : type is TileID.Containers2 or TileID.FakeContainers2 ? Chest.chestItemSpawn2 : null;
                    int item = drops != null && style >= 0 && style < drops.Length ? drops[style] : 0;
                    string chestType = !chest ? null : item == ItemID.GoldChest ? "gold"
                        : item == ItemID.Chest ? "wood" : "other";
                    string name = kind == "tombstone" ? Lang.GetItemNameValue(ItemID.Tombstone)
                        : kind == "orb" ? (WorldGen.crimson ? "猩红之心" : "暗影珠")
                        : !chest ? Lang.GetItemNameValue(ItemID.LifeCrystal)
                        : item > 0 ? Lang.GetItemNameValue(item) : "Chest";
                    results.Add(new MapSearchHit(kind, ax, ay, type, data?.Width ?? 2, data?.Height ?? 2,
                        tile.IsActuated, chest ? !trapped && Chest.IsLocked(ax, ay) : null,
                        chest ? trapped : null, name, chestType, chest || kind == "tombstone" ? style : null));
                }
            return results;
        }
    }
}
