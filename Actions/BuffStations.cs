using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【放置类增益物品收进小鲸鱼】(11-22 主播:"把更好的体验中的永久放置物 buff 放到药水瓶里来节约 buff,比如篝火、心灯、魔法球、
	// 沙漠出的猫雕";"放在宠物里也行,直播时也会有小鲸鱼")。
	// 「更好的体验」(ImproveGame 1.8.2,反编译核对):药水袋 MeetEntryCriteria 只收 buffType>0 && consumable,放置物放不进;
	// 但 InfiniteBuffModPlayer 每秒从 MyUtils.GetAllInventoryItems 收集增益物品 —— 背包、存钱罐(player.bank)、保险箱、护卫熔炉、
	// 虚空袋都算,配置 NoPlace_BUFFTile(默认开)时物品的 createTile/placeStyle 对上 Lookups.BuffTiles 就给那个 buff,
	// ShareInfBuffs 开着时队友也拿到(联机服务器开着)。小鲸鱼宠物打开的就是存钱罐那 40 格(见 PetBank)。
	// 所以这里:背包里每种放置物挪 1 个进存钱罐(那种已经有了就不挪,多的留在背包随便用),不占背包格子、增益一直在;
	// 存箱子(Stash.Keep)、卖东西(SellPolicy.Why)、从宠物取全部(PetBank withdraw 不点名)都不动它们。
	// 直接改存钱罐数组,不抱小鲸鱼开罐(那要 5~10 秒、占手);ImproveGame 本来也能随处开存钱罐。
	// 蜡烛不收:水蜡烛/暗影蜡烛加刷怪,和平蜡烛减刷怪(狩猎/刷怪场要怪),这几样带在身上(含存钱罐)就一直生效,别捡来乱带。
	// /buff_stations 看状态;{"on":false} 关掉自动收
	public static class BuffStations
	{
		public static bool On = true;
		const int Every = 60;
		const int BankSlots = 40;
		public static string Last = "";

		// ImproveGame Lookups.BuffTiles(1.8.2)里除了三种蜡烛的:(物块, 样式 -1=任意) → 给的 buff
		static readonly (int tile, int style, string name)[] Table =
		{
			(TileID.CatBast, -1, "巴斯特雕像"),           // 506 → 215 巴斯特之盾(+5 防)
			(TileID.Campfire, -1, "篝火"),                // 215 → 87 舒适的火
			(TileID.Fireplace, -1, "壁炉"),               // 405 → 87
			(TileID.HangingLanterns, 9, "心灯"),          // 42 样式 9 → 89 心灯
			(TileID.HangingLanterns, 7, "星星瓶"),        // 42 样式 7 → 158 星星瓶
			(TileID.Sunflower, -1, "向日葵"),             // 27 → 146 开心
			(TileID.AmmoBox, -1, "弹药箱"),               // 287 → 93
			(TileID.BewitchingTable, -1, "施法桌"),       // 354 → 150
			(TileID.WarTable, -1, "战争桌"),              // 464 → 348
			(TileID.CrystalBall, -1, "水晶球"),           // 125 → 29 透视
			(TileID.SliceOfCake, -1, "蛋糕块"),           // 621 → 192
			(TileID.SharpeningStation, -1, "利器站"),     // 377 → 159
		};

		// /buff_table 用(11-24):放置物表本身
		public static IEnumerable<(int tile, int style, string name)> Entries => Table;

		public static bool Is(Item it)
		{
			if (it == null || it.IsAir || it.createTile < 0) return false;
			foreach (var (tile, style, _) in Table)
				if (it.createTile == tile && (style < 0 || it.placeStyle == style)) return true;
			return false;
		}

		static bool InBank(Player p, int type)
		{
			var bank = p.bank?.item;
			if (bank == null) return false;
			for (int i = 0; i < BankSlots && i < bank.Length; i++) if (bank[i] != null && !bank[i].IsAir && bank[i].type == type) return true;
			return false;
		}

		// 存钱罐里已经有这一种了吗(取全部的时候留下这一个,卖/存的时候留下背包里的第一个)
		public static bool Stocked(Player p, int type) => InBank(p, type);

		public static void Tick(Player p)
		{
			if (!On || !ImproveBags.Loaded || p == null || !p.active || p.dead || p.whoAmI != Main.myPlayer) return;
			if (Main.GameUpdateCount % Every != 0) return;
			if (p.chest != -1 || (Main.mouseItem != null && !Main.mouseItem.IsAir) || PetBank.IsRunning) return;
			var bank = p.bank?.item;
			if (bank == null) return;
			for (int s = 0; s < 58 && s < p.inventory.Length; s++)
			{
				var it = p.inventory[s];
				if (!Is(it) || it.favorited || InBank(p, it.type)) continue;
				int free = -1;
				for (int i = 0; i < BankSlots && i < bank.Length; i++) if (bank[i] == null || bank[i].IsAir) { free = i; break; }
				if (free < 0) { Last = "存钱罐满了,放置物留在背包"; return; }
				var one = it.Clone();
				one.stack = 1;
				one.favorited = false;
				bank[free] = one;
				it.stack--;
				if (it.stack <= 0) p.inventory[s] = new Item();
				if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, s);
				Last = $"{one.Name} 收进存钱罐(小鲸鱼)第 {free} 格";
				DiagLog.Write("[buffst] " + Last);
				return;   // 一次挪一样,下一秒再看
			}
		}

		public static string StatusJson(Player p)
		{
			var names = new List<string>();
			var bank = p?.bank?.item;
			if (bank != null)
				for (int i = 0; i < BankSlots && i < bank.Length; i++) if (Is(bank[i])) names.Add(bank[i].Name);
			var inv = p?.inventory?.Where(Is).Select(x => x.Name + "x" + x.stack).ToList() ?? new List<string>();
			string J(IEnumerable<string> xs) => "[" + string.Join(",", xs.Select(x => "\"" + HttpServerSystem.JsonEscPublic(x) + "\"")) + "]";
			return "{\"ok\":true,\"on\":" + (On ? "true" : "false") + ",\"improvegame\":" + (ImproveBags.Loaded ? "true" : "false")
				+ ",\"in_pet\":" + J(names) + ",\"in_inventory\":" + J(inv) + ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}";
		}
	}
}
