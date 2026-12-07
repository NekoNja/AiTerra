using Terraria;
using Terraria.ID;

namespace AiTerra
{
    // Shared by perception_grid and map_rect: feature identity precedes collision.
    internal static class TerrainSymbols
    {
        internal static string Category(Tile tile)
        {
            bool hasTile = tile.HasTile;
            int type = tile.TileType;
            bool active = hasTile && !tile.IsActuated;
            bool platform = active && Main.tileSolidTop[type];
            return hasTile && IsTrapType(type) ? "trap"
                : hasTile && (TileID.Sets.BasicChest[type] || TileID.Sets.BasicChestFake[type]) ? "chest"
                : hasTile && type == TileID.Heart ? "life_crystal"
                : hasTile && TileID.Sets.Ore[type] ? "ore"
                : hasTile && type == TileID.Trees ? "tree"
                : hasTile && DigTable.IsCracked(type) ? "cracked"
                : platform ? "platform"
                : active && Main.tileSolid[type] ? "solid"
                : tile.LiquidAmount != 0 ? LiquidKind(tile.LiquidType)
                : hasTile ? "tile" : tile.WallType != 0 ? "wall" : "air";
        }

        internal static bool IsTrapType(int type)
            => TileID.Sets.BasicChestFake[type] || TileID.Sets.Boulders[type]
               || TileID.Sets.PressurePlate[type] != -1
               || type is TileID.Traps or TileID.GeyserTrap or TileID.Explosives
                   or TileID.LandMine or TileID.Detonator or TileID.Spikes or TileID.WoodenSpikes;

        internal static string LiquidKind(int type) => type switch
        {
            LiquidID.Water => "water", LiquidID.Lava => "lava",
            LiquidID.Honey => "honey", LiquidID.Shimmer => "shimmer", _ => "liquid"
        };

        internal static char Symbol(string category) => category switch
        {
            "air" => '.', "solid" => '#', "wall" => 'w', "tree" => 'T',
            "platform" => '=', "water" => '~', "lava" => 'L', "honey" => 'H',
            "shimmer" => 'S', "tile" => '+', "out_of_world" => '?',
            "ore" => 'O', "trap" => '!', "chest" => 'C', "life_crystal" => 'V',
            "cracked" => 'x',   // 地牢裂砖:看着是砖,踩上去就碎,楼梯尽头的暗门
            _ => '~'
        };
    }
}
