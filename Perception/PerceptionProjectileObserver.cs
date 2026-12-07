using System.Collections.Generic;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace AiTerra
{
    // Passive telemetry only. A surviving friendly projectile is not proof of firing now.
    public class PerceptionProjectileObserver : GlobalProjectile
    {
        sealed record Spawn(int PlayerId, int ItemType, uint Tick);
        static readonly Queue<Spawn> Spawns = new();

        public override void OnSpawn(Projectile projectile, IEntitySource source)
        {
            if (Main.dedServ || source is not IEntitySource_WithStatsFromItem itemSource
                || source is EntitySource_ItemUse_OnHurt) return;
            var player = itemSource.Player;
            if (player == null || player.whoAmI != Main.myPlayer || player.dead
                || itemSource.Item == null || itemSource.Item.IsAir
                || player.HeldItem == null || player.HeldItem.type != itemSource.Item.type) return;
            Spawns.Enqueue(new Spawn(player.whoAmI, itemSource.Item.type, Main.GameUpdateCount));
            Prune(Main.GameUpdateCount, 12);
        }

        static void Prune(uint tick, uint window)
        {
            while (Spawns.Count > 0 && unchecked(tick - Spawns.Peek().Tick) >= window)
                Spawns.Dequeue();
        }

        public static (int Count, uint? LastTick, int? LastItemType) Recent(int playerId, uint tick, int window)
        {
            Prune(tick, (uint)window);
            int count = 0;
            uint? lastTick = null;
            int? lastItemType = null;
            foreach (var spawn in Spawns)
            {
                if (spawn.PlayerId != playerId) continue;
                count++; lastTick = spawn.Tick; lastItemType = spawn.ItemType;
            }
            return (count, lastTick, lastItemType);
        }

        public static void Reset() => Spawns.Clear();
    }
}
