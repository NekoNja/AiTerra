using System;
using System.Linq;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【查"走路时被晶塔传走"】(11-06 实测:走过森林晶塔旁边,人被传到森林塔、又被传到地狱万能塔,PylonTravel 根本没发请求)。
	// 记两件事:谁调了 RequestTeleportation(调用栈),全屏地图什么时候被谁打开(当时鼠标/光标格/左右键)
	public class PylonWatch : ModSystem
	{
		static bool _map;

		public override void Load()
		{
			if (Main.dedServ) return;
			Terraria.GameContent.On_TeleportPylonsSystem.RequestTeleportation += (orig, self, info, player) =>
			{
				string stack = string.Join(" < ", Environment.StackTrace.Split('\n').Select(l => l.Trim())
					.Where(l => l.StartsWith("at ") && !l.Contains("System.Environment") && !l.Contains("PylonWatch"))
					.Select(l => l.Substring(3).Split('(')[0]).Take(6));
				DiagLog.Write($"[pylon-watch] 请求传送到 {Pylons.Name(info.TypeOfPylon)} ({info.PositionInTiles.X},{info.PositionInTiles.Y}) 地图开着={Main.mapFullscreen} 左键={Main.mouseLeft} 来源:{stack}");
				orig(self, info, player);
			};
		}

		public override void PostUpdateEverything()
		{
			if (Main.mapFullscreen == _map) return;
			_map = Main.mapFullscreen;
			var p = Main.LocalPlayer;
			if (p == null) return;
			var t = Framing.GetTileSafely(Player.tileTargetX, Player.tileTargetY);
			DiagLog.Write($"[pylon-watch] 全屏地图{(_map ? "打开" : "关上")} 人({(int)(p.Center.X / 16)},{(int)(p.Center.Y / 16)}) 光标格({Player.tileTargetX},{Player.tileTargetY}) tile={(t.HasTile ? t.TileType : -1)} useTile={p.controlUseTile} useItem={p.controlUseItem} 左键={Main.mouseLeft} 右键={Main.mouseRight} 窗口前台={BackgroundRun.RealFocus}");
		}
	}
}
