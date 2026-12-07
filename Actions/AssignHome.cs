using Terraria;

namespace AiTerra
{
	// 把世界里已有的城镇 NPC 指到某间房,不生成也不传送 —— 等于玩家在住房界面点那一下。
	// 原版走 WorldGen.moveRoom:定优先类型、把它标成无家可归、再按房间规则 SpawnTownNPC;
	// 名字带 Spawn,实际走 RelocatedHomeless 那支,只改 homeTileX/Y。
	// 坐标给房间【里面】的一格(盖房时火把那格就行)。
	public static class AssignHome
	{
		public static string LastNote = "";

		public static bool Try(int npcType, int wx, int wy, out string why)
		{
			int slot = NPC.FindFirstNPC(npcType);
			if (slot < 0)
			{
				why = LastNote = $"世界里没有 type={npcType} 这个 NPC";
				DiagLog.Write("[assign] " + why);
				return false;
			}

			NPC who = Main.npc[slot];
			var home0 = (x: who.homeTileX, y: who.homeTileY);
			bool hadNoHome = who.homeless;
			WorldGen.moveRoom(wx, wy, slot);

			// moveRoom 不回话,只能事后对照:有家了,而且家换了(本来无家可归的,坐标没变也算住进去)
			bool settled = !who.homeless && (hadNoHome || home0 != (who.homeTileX, who.homeTileY));
			if (!settled)
			{
				why = LastNote = $"{who.TypeName} 没住进 ({wx},{wy}):{RoomVerdict()}";
				DiagLog.Write($"[assign] 失败 {why} homeless={who.homeless}");
				return false;
			}
			why = "";
			LastNote = $"{who.TypeName} 住进 ({who.homeTileX},{who.homeTileY})";
			DiagLog.Write($"[assign] {LastNote} 目标给的是({wx},{wy})");
			return true;
		}

		// 原版房间检查的结论大多是 private;读得到的只有 canSpawn(房间封没封住)和 hiScore(家具/光源够不够、有没有人住)
		static string RoomVerdict()
		{
			if (WorldGen.canSpawn) return $"家具或光源不齐、或已被占用(hiScore={WorldGen.hiScore})";
			return "房间没封闭(墙有洞/没门)";
		}
	}
}
