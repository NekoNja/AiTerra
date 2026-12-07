using System;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace AiTerra
{
    public sealed record TreeSite(int x, int soil_y, int target_y, bool plantable, bool growth_clear, string reason, string growth_reason, int soil_type);
    public static class TreeSites
    {
        public static bool Grass(int type) => type is TileID.Grass or TileID.CorruptGrass or TileID.CrimsonGrass or TileID.HallowedGrass or TileID.JungleGrass;
        public static TreeSite Check(int x, int soil, int spacing = 4, int headroom = 16)
        {
            TreeSite No(string why, int type = -1) => new(x, soil, soil - 1, false, false, why, "", type);
            if (x < spacing + 2 || soil < headroom + 2 || x >= Main.maxTilesX - spacing - 2 || soil >= Main.maxTilesY - 1) return No("out_of_bounds");
            if (Main.netMode == NetmodeID.MultiplayerClient && !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(soil))) return No("map_incomplete");
            var ground = Main.tile[x, soil];
            if (!ground.HasTile || !Grass(ground.TileType)) return No("not_grass", ground.HasTile ? ground.TileType : -1);
            if (ground.IsActuated || ground.IsHalfBlock || ground.Slope != SlopeType.Solid) return No("soil_not_flat", ground.TileType);
            var data = TileObjectData.GetTileData(TileID.Saplings, 0);
            int width = data?.Width ?? 1, height = data?.Height ?? 2, ox = data?.Origin.X ?? 0, oy = data?.Origin.Y ?? 1;
            int target = soil - 1;
            for (int dx = 0; dx < width; dx++) for (int dy = 0; dy < height; dy++)
                {
                    var t = Main.tile[x - ox + dx, target - oy + dy];
                    if (t.HasTile && !Main.tileCut[t.TileType]) return No(t.TileType == TileID.Saplings ? "already_planted" : "occupied", ground.TileType);
                    if (t.LiquidAmount > 0) return No("liquid", ground.TileType);
                }
            if (!TileLoader.CanPlace(x, target, TileID.Saplings)) return No("tile_hook_rejected", ground.TileType);
            if (data != null && !TileObject.CanPlace(x, target, TileID.Saplings, 0, Main.LocalPlayer.direction, out _, true)) return No("native_placement_rejected", ground.TileType);
            string growth = "";
            for (int dx = -spacing; dx <= spacing && growth.Length == 0; dx++) for (int dy = -4; dy <= 1; dy++)
                {
                    var t = Main.tile[x + dx, soil + dy];
                    if (t.HasTile && (t.TileType == TileID.Saplings || Main.tileAxe[t.TileType])) { growth = "tree_too_close"; break; }
                }
            for (int dx = -1; dx <= 1 && growth.Length == 0; dx++) for (int dy = 1; dy <= headroom; dy++)
                {
                    var t = Main.tile[x + dx, soil - dy];
                    if (t.HasTile && !Main.tileCut[t.TileType]) { growth = "growth_space_blocked"; break; }
                    if (!WorldGen.DefaultTreeWallTest(t.WallType)) { growth = "growth_wall_blocked"; break; }
                }
            return new(x, soil, target, true, growth.Length == 0, "", growth, ground.TileType);
        }

        public static List<TreeSite> Scan(int x0, int y0, int w, int h, int spacing, int headroom)
        {
            var sites = new List<TreeSite>();
            int left = Math.Max(0, x0), right = (int)Math.Min(Main.maxTilesX, (long)x0 + w), top = Math.Max(0, y0), bottom = (int)Math.Min(Main.maxTilesY, (long)y0 + h);
            for (int x = left; x < right; x++) for (int y = top; y < bottom; y++)
                { var tile = Main.tile[x, y]; if (tile.HasTile && Grass(tile.TileType)) sites.Add(Check(x, y, spacing, headroom)); }
            var p = Main.LocalPlayer;
            return sites.OrderBy(s => (long)(s.x - p.Center.X / 16) * (s.x - p.Center.X / 16) + (long)(s.soil_y - p.Bottom.Y / 16) * (s.soil_y - p.Bottom.Y / 16)).ToList();
        }
    }
}
