using System;
using System.Diagnostics;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
    // Observation only. 11-07:测试存档里人在家附近寻路会间歇被瞬移回出生点,日志只有 [warp]、看不出是谁挪的。
    // 原版的回出生点(魔镜、回忆药水、手机、复活)都走 Player.Spawn,传送装置/晶塔/混沌传送杖走 Player.Teleport。
    // 本地玩家每次调用都记一行调用栈,[warp] 前后对一下就知道是谁。不改任何状态
    public sealed class WarpTrace : ModSystem
    {
        public override void Load()
        {
            On_Player.Spawn += TraceSpawn;
            On_Player.Teleport += TraceTeleport;
        }

        public override void Unload()
        {
            On_Player.Spawn -= TraceSpawn;
            On_Player.Teleport -= TraceTeleport;
        }

        static void TraceSpawn(On_Player.orig_Spawn orig, Player self, PlayerSpawnContext context)
        {
            bool local = self.whoAmI == Main.myPlayer && !Main.gameMenu;
            Vector2 before = self.position;
            orig(self, context);
            if (local) Write($"Spawn({context})", self, before);
        }

        static void TraceTeleport(On_Player.orig_Teleport orig, Player self, Vector2 newPos, int style, int extraInfo)
        {
            bool local = self.whoAmI == Main.myPlayer && !Main.gameMenu;
            Vector2 before = self.position;
            orig(self, newPos, style, extraInfo);
            if (local) Write($"Teleport(style={style},extra={extraInfo})", self, before);
        }

        static void Write(string what, Player p, Vector2 before)
        {
            try
            {
                var frames = new StackTrace(2, false).GetFrames()
                    .Select(f => f.GetMethod())
                    .Where(m => m != null && m.DeclaringType != null)
                    .Select(m => m.DeclaringType.Name + "." + m.Name)
                    .Where(n => !n.StartsWith("DMD<") && !n.Contains("Hook") && !n.StartsWith("Trampoline"))
                    .Take(14);
                DiagLog.Write($"[warptrace] {what} ({(int)(before.X / 16f)},{(int)(before.Y / 16f)})→({(int)(p.position.X / 16f)},{(int)(p.position.Y / 16f)})"
                    + $" item={p.HeldItem?.Name}#{p.selectedItem} anim={p.itemAnimation} 栈: {string.Join(" < ", frames)}");
            }
            catch { }
        }
    }
}
