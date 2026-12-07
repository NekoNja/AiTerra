using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【床边重生点看门狗】(11-24 联机第九天 克文第 15 条:/set_spawn 在战斗平台1 (3612,219)、战斗平台2 (1048,392) 的床都回 ok,
	// 之后死了却复活在家 (3199,318))。查日志:23:52 那次确实复活在平台1 的床 (3609,217);换到平台2 的床以后每次都回家。
	// 测试档里看:平台2(和平台1)的床已经不在了 —— 床是设完重生点以后被打掉/拆掉的。复活时 Player.Spawn → FindSpawn → CheckSpawn
	// (床还在、床头 3x3 没实心块、StartRoomCheck 房间检查;装了「更好的体验」实测会放宽)不过就悄悄回世界出生点。
	// 这里每 5 秒看一次存下的重生点,一失效就发 spawn_invalid 事件 + 记日志,别等下次死了才发现。/spawn_status 随时查
	public class SpawnWatch : ModPlayer
	{
		static bool _warned;
		public static string Last = "";

		public override void OnEnterWorld() { _warned = false; Last = ""; }

		public override void PostUpdate()
		{
			if (Player.whoAmI != Main.myPlayer || Main.netMode == NetmodeID.Server || Main.GameUpdateCount % 300 != 0) return;
			var p = Player;
			if (p.SpawnX < 0 || p.SpawnY < 0) { _warned = false; return; }
			string why = Why(p.SpawnX, p.SpawnY);
			if (why.Length == 0) { if (_warned) DiagLog.Write($"[spawn] 床边重生点 ({p.SpawnX},{p.SpawnY}) 又合法了"); _warned = false; Last = ""; return; }
			if (_warned) return;
			_warned = true;
			Last = $"床边重生点 ({p.SpawnX},{p.SpawnY}) 失效了:{why}。现在死了会回世界出生点 ({Main.spawnTileX},{Main.spawnTileY});修好床再 /set_spawn";
			DiagLog.Write("[spawn] " + Last);
			EventBus.Emit("spawn_invalid", "{\"spawn\":[" + p.SpawnX + "," + p.SpawnY + "],\"detail\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}");
		}

		// "" = 合法;不然说 CheckSpawn 卡在哪(同样的格:(x, y-1) 是床,x-1..x+1、y-3..y-1 不能有实心块)
		public static string Why(int x, int y)
		{
			if (Player.CheckSpawn(x, y)) return "";
			if (x < 10 || y < 10 || x >= Main.maxTilesX - 10 || y >= Main.maxTilesY - 10) return "坐标出界";
			var bed = Main.tile[x, y - 1];
			if (!bed.HasTile || !TileID.Sets.IsValidSpawnPoint[bed.TileType]) return $"({x},{y - 1}) 那格的床没了(现在是 {(bed.HasTile ? "tile " + bed.TileType : "空")})";
			var blocks = new System.Collections.Generic.List<string>();
			for (int i = x - 1; i <= x + 1; i++)
				for (int j = y - 3; j < y; j++)
				{
					var t = Main.tile[i, j];
					if (t.HasUnactuatedTile && (Main.tileSolid[t.TileType] || t.TileType == TileID.Bubble) && !Main.tileSolidTop[t.TileType]) blocks.Add($"({i},{j})tile{t.TileType}");
				}
			return blocks.Count > 0 ? "床上方被实心块挡住:" + string.Join(" ", blocks) : "游戏的 CheckSpawn 不认(多半是床所在的房间不合法:要封闭、大小合适)";
		}
	}
}
