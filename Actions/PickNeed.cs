using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【镐力不够要说清楚差多少】(11-20 联机第六天 鱼 C:神庙砖 /mine_tile 只回 pickaxe_too_weak,不说要 210、不说身上最好的镐几)。
	// 门槛照原版 Player.GetPickaxeDamage(11-20 IL 核对):神庙砖/祭坛/神庙陷阱 210、叶绿矿 200、精金钛金 150、秘银山铜 110、
	// 钴钯 100、地牢砖(地表以下、不在世界中间)100、黑檀石猩红石珍珠石狱石地狱熔炉 65、魔矿猩红矿黑曜石 55、陨石 50;模组方块看 ModTile.MinPick
	public static class PickNeed
	{
		public static int MinPick(int x, int y)
		{
			if (!WorldGen.InWorld(x, y)) return 0;
			var t = Main.tile[x, y];
			if (!t.HasTile) return 0;
			int type = t.TileType;
			if (type >= TileID.Count) return TileLoader.GetTile(type)?.MinPick ?? 0;
			if (Main.tileDungeon[type] && y > Main.worldSurface && (x < Main.maxTilesX * 0.35 || x > Main.maxTilesX * 0.65)) return 100;
			return type switch
			{
				TileID.LihzahrdBrick or TileID.LihzahrdAltar => 210,
				TileID.Traps when t.TileFrameY >= 18 => 210,
				TileID.Chlorophyte => 200,
				TileID.Adamantite or TileID.Titanium => 150,
				TileID.Mythril or TileID.Orichalcum => 110,
				TileID.Cobalt or TileID.Palladium => 100,
				TileID.Ebonstone or TileID.Crimstone or TileID.Pearlstone or TileID.Hellstone or TileID.Hellforge => 65,
				TileID.Demonite or TileID.Crimtane or TileID.Obsidian => 55,
				TileID.Meteorite => 50,
				_ => 0,
			};
		}

		public static string PickName(int need) => need switch
		{
			>= 210 => "锯刃镐/锯刃镐斧之类(石巨人掉)",
			>= 200 => "叶绿镐/镐斧或更好",
			>= 150 => "精金镐/钛金镐或更好",
			>= 110 => "秘银镐/山铜镐或更好",
			>= 100 => "钴镐/钯金镐或更好(或魔矿/猩红镐+)",
			>= 65 => "魔矿镐/猩红镐或更好",
			>= 55 => "金镐/铂金镐或更好",
			_ => "",
		};

		// "这格是什么、要镐力几、身上最好的镐是哪把几" 一句话
		public static string Explain(Player p, int x, int y)
		{
			int need = MinPick(x, y);
			var t = Main.tile[x, y];
			string tile = t.HasTile ? (TileID.Search.ContainsId(t.TileType) ? TileID.Search.GetName(t.TileType) : t.TileType.ToString()) : "空";
			int slot = p != null ? ClearWay.PickSlot(p) : -1;
			var pick = slot >= 0 ? p.inventory[slot] : null;
			string have = pick != null ? $"身上最好的镐是{pick.Name}(镐力 {pick.pick})" : "身上没有镐";
			// 12-02 克 K4:祭坛/暗影珠不是镐力问题,镐挥多少下都没用,以前落到下面"原版另有条件"那句
			if (t.HasTile && t.TileType == TileID.DemonAltar)
				return $"({x},{y}) 是恶魔祭坛/猩红祭坛,镐挖不掉" + (Main.hardMode ? "(困难模式用锤子砸,砸了会生新矿、刷怪)" : "(肉山前什么工具都打不掉)") + ",绕开它/换一列";
			if (t.HasTile && t.TileType == TileID.ShadowOrbs)
				return $"({x},{y}) 是暗影珠/猩红之心,镐挖不掉(锤子才砸得碎;砸碎会招陨石/哥布林军队,砸满 3 个召唤世界吞噬怪/克苏鲁之脑),要砸用 /smash_orb,不砸就绕开";
			if (need <= 0) return $"({x},{y}) 是 {tile},{have};挖不动(原版另有条件,比如上面压着东西)";
			string extra = t.TileType is TileID.LihzahrdBrick or TileID.LihzahrdAltar or TileID.Traps
				? "。神庙砖打败石巨人前挖不开,进神庙走门(神庙钥匙开门)" : "";
			return $"({x},{y}) 是 {tile},要镐力 {need}({PickName(need)}),{have}{extra}";
		}
	}
}
