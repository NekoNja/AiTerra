using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 跟 NPC 商店打交道:钱怎么数、怎么写成人话、东西怎么卖。
	// 售价一律问原版(GetItemExpectedPrice),不自己维护价格表。
	public static class Shop
	{
		// 四种硬币,从大到小。原版 100 进制
		static readonly (long worth, char unit)[] Denoms = { (1_000_000L, '铂'), (10_000L, '金'), (100L, '银'), (1L, '铜') };

		// 一枚硬币值多少铜;不是硬币 = 0
		static long CoinWorth(int type) => type switch
		{
			ItemID.PlatinumCoin => 1_000_000L,
			ItemID.GoldCoin => 10_000L,
			ItemID.SilverCoin => 100L,
			ItemID.CopperCoin => 1L,
			_ => 0L,
		};

		static bool IsCoin(int type) => CoinWorth(type) > 0;

		// 铜数写成 "1金5银5铜" 这种,为零的那档不写
		public static string Coins(long copper)
		{
			if (copper <= 0) return "0铜";
			var text = new System.Text.StringBuilder();
			long rest = copper;
			foreach (var (worth, unit) in Denoms)
			{
				long count = rest / worth;
				rest -= count * worth;
				if (count != 0) text.Append(count).Append(unit);
			}
			return text.ToString();
		}

		// 能花的钱(铜)。原版买东西会从背包、存钱罐、保险箱、护卫熔炉、虚空袋一起扣,这里也全算上。
		// 只数背包的话,钱被自动存进宠物以后会一直显示没钱(11-05 直播:存钱罐 78 金显示 0)
		public static long Money(Player p)
		{
			long total = Pocket(p);
			foreach (var store in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
				total += CoinsIn(store.item);
			return total;
		}

		// 只算身上(背包 + 钱币栏)
		public static long Pocket(Player p) => CoinsIn(p.inventory);

		static long CoinsIn(Item[] items)
		{
			long sum = 0;
			foreach (var it in items)
				if (it is { IsAir: false }) sum += it.stack * CoinWorth(it.type);
			return sum;
		}

		// 卖【一件】能拿多少铜:原版是期望售价 / 5,不足 1 记 1。
		// item.value 是买价,直接拿来当卖价会高估五倍
		public static long SellUnit(Player p, Item it)
		{
			if (it is not { IsAir: false }) return 0;
			p.GetItemExpectedPrice(it, out long calcForSelling, out _);
			if (calcForSelling <= 0) return 0;
			return System.Math.Max(1L, calcForSelling / 5);
		}

		// 卖格子前的检查:格子号合法、格子里有东西。没问题返回 null
		static string SlotProblem(Player p, int slot, out Item it)
		{
			it = null;
			if (slot < 0 || slot >= p.inventory.Length) return "slot_out_of_range";
			it = p.inventory[slot];
			return it is { IsAir: false } ? null : "empty";
		}

		// 商店开着没有、货架拿得到没有。没问题返回 null
		static string ShelfProblem(Player p, out Chest shelf)
		{
			shelf = null;
			if (p.talkNPC < 0 || Main.npcShop <= 0) return "shop_not_open";
			shelf = Main.instance.shop[Main.npcShop];
			return shelf == null ? "no_shop_chest" : null;
		}

		// 卖成之后的收尾:声音、日志、头顶标签。0 价的东西原版也收(白送),声音换成"拿走"那个
		static void AfterSale(bool paid, long got, int type, int n, string name, string logLine)
		{
			Terraria.Audio.SoundEngine.PlaySound(paid ? SoundID.Coins : SoundID.Grab);
			DiagLog.Write(logLine + Coins(paid ? got : 0));
			ActionTags.Count("出售", type, n, name);   // 头顶显示(11-18 主播要的)
			if (paid) ActionTags.Money("得", got);
		}

		// 整格卖掉。走的是原版右键卖东西那条路:收钱 + 东西摆上货架(能原价买回来)+ 原版的清格方式 TurnToAir。
		// 只调 SellItem 的话钱进了包,货架上却没有这件,反悔都买不回来。
		// 0 价物品原版照收不给钱,不算失败;SellItem 失败又不是 0 价 = 钱塞不下(原版已回滚背包)
		public static bool Sell(Player p, int slot, out string why)
		{
			Chest shelf = null;
			why = SlotProblem(p, slot, out var it) ?? ShelfProblem(p, out shelf) ?? "";
			if (why.Length > 0) return false;

			// 清格以后名字就读不到了,先记下来
			string name = it.Name;
			int type = it.type, n = it.stack;
			long got = SellUnit(p, it) * n;
			bool paid = p.SellItem(it);
			if (!paid && it.value != 0) { why = "no_room_for_coins"; return false; }

			shelf.AddItemToShop(it);
			it.TurnToAir();
			AfterSale(paid, got, type, n, name, $"[shop] 卖 {name} 得 ");
			return true;
		}

		// 只卖一格里的 count 个,其余留下(11-08 tb_sell 的"留 N 个")。count 够整格就按整格卖。
		// 原版 SellItem(item, stack) 只按 stack 算钱往包里塞,不碰物品本身,所以这里自己:
		// 拷一份 count 个的摆上货架,原格子扣掉 count
		public static bool SellSome(Player p, int slot, int count, out string why)
		{
			why = SlotProblem(p, slot, out var it) ?? "";
			if (why.Length > 0) return false;
			if (count >= it.stack) return Sell(p, slot, out why);
			if (count <= 0) { why = "bad_count"; return false; }
			why = ShelfProblem(p, out var shelf) ?? "";
			if (why.Length > 0) return false;

			var part = it.Clone();
			part.stack = count;
			long got = SellUnit(p, part) * count;
			bool paid = p.SellItem(part, count);
			if (!paid && part.value != 0) { why = "no_room_for_coins"; return false; }

			shelf.AddItemToShop(part);
			it.stack -= count;
			AfterSale(paid, got, part.type, count, part.Name, $"[shop] 卖 {part.Name}x{count}(留 {it.stack})得 ");
			return true;
		}

		// 钱不够时卖一件凑钱。【每次只卖一格】:卖东西会改背包和货架,一帧连卖一串的话
		// 中间哪件失败,前面卖掉的已经回不去了。返回 true = 这次卖掉了一件,调用方下一帧再看够不够。
		//
		// 挑选规矩(用户定的):
		//   * 单价不到 50 银的不卖,零碎凑不出钱还把背包翻乱
		//   * 先卖单价 1~10 金那一档,从贵到便宜;这档没了才轮到 10 金以上和 50 银~1 金
		//   * 收藏的不卖;生命水晶不卖(那是血上限)
		public const long SellFloor = 50 * 100;        // 50 银
		public const long BandLo = 1 * 10000;          // 1 金
		public const long BandHi = 10 * 10000;         // 10 金

		// keep:调用方指定绝不能卖的物品 id。买雷管时要把雷管传进来,
		// 否则刚买到手又被卖掉换钱,钱和货来回倒,永远凑不齐
		public static bool SellOneFor(Player p, long needCopper, out string note, params int[] keep)
		{
			note = "";
			if (p == null || Money(p) >= needCopper) return false;

			bool Sellable(Item it) => it is { IsAir: false } && it.stack > 0 && !it.favorited
				&& it.type != ItemID.LifeCrystal
				&& !IsCoin(it.type)   // 硬币不是货,卖它是拿钱换钱
				&& (keep == null || System.Array.IndexOf(keep, it.type) < 0);

			int pick = -1;
			(int band, long unit) top = (-1, 0);
			int scan = System.Math.Min(50, p.inventory.Length);
			for (int slot = 0; slot < scan; slot++)
			{
				var it = p.inventory[slot];
				if (!Sellable(it)) continue;
				long unit = SellUnit(p, it);
				if (unit < SellFloor) continue;
				// 1 = 优先档(1~10 金);0 = 其它。先比档,同档谁贵先卖谁,一样贵取靠前的格
				var key = (band: unit >= BandLo && unit <= BandHi ? 1 : 0, unit);
				if (key.CompareTo(top) > 0) { top = key; pick = slot; }
			}

			string have = Coins(Money(p)), need = Coins(needCopper);
			if (pick < 0)
			{
				note = $"没有能卖的(要单价≥{Coins(SellFloor)},收藏和生命水晶不卖) 现有{have}/需要{need}";
				return false;
			}
			var chosen = p.inventory[pick];
			string label = chosen.Name;
			int amount = chosen.stack;
			if (!Sell(p, pick, out string failWhy))
			{
				note = $"卖{label}失败:{failWhy}";
				return false;
			}
			note = $"卖了{label}x{amount} 单价{Coins(top.unit)} 现有{Coins(Money(p))}/需要{need}";
			DiagLog.Write("[shop] " + note);
			return true;
		}
	}
}
