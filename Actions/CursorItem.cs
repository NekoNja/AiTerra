using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【鼠标上卡着东西】(11-26 合并清单 P0-2:撒旦开打前 /dd2_start 去酒馆买弩车魔杖,背包满了魔杖留在鼠标上(selected_slot=58),
	// 自动战斗换不了武器、一直举着魔杖不出手,主播问"你为什么不攻击";/drop 报 cursor_occupied,只有 /act throw 扔得掉)。
	// Clear:先照原版放回背包(BotShop.Settle,GetItem 那一套),放不下就照原版 DropSelectedItem(58) 扔在脚下。
	// 谁发现鼠标上有东西都可以调:买东西失败、战斗要出手、/drop {"cursor":true};另有看门狗,鼠标上同一件东西 3 秒没人动就清
	public static class CursorItem
	{
		public static bool Holding => Main.mouseItem != null && !Main.mouseItem.IsAir;

		// 返回做了什么("" = 鼠标本来就空)。只在主线程调
		public static string Clear(Player p, string who)
		{
			if (!Holding || p == null || !p.active) return "";
			var it = Main.mouseItem;
			string name = ItemNames.Full(it);
			int stack = it.stack;
			var s = BotShop.Settle();
			string r;
			if (s.Remaining == 0)
				r = $"鼠标上的 {name}x{stack} 放回了背包";
			else
			{
				// 放不下的扔脚下。DropSelectedItem 认的是 inventory[58](鼠标的镜像),先对齐成同一件
				int left = Main.mouseItem.stack;
				Main.mouseItem.favorited = false;
				p.inventory[58] = Main.mouseItem;
				p.DropSelectedItem(58, ref p.inventory[58]);
				Main.mouseItem = new Item();
				p.inventory[58] = new Item();
				r = (s.Moved > 0 ? $"鼠标上的 {name} 放回背包 {s.Moved} 个," : $"鼠标上的 {name} ") + $"背包满放不下,{left} 个扔在脚下({(int)(p.Center.X / 16f)},{(int)(p.Bottom.Y / 16f)})"
					+ (ShimmerItems.NearShimmer(p, 6, 6) ? "(旁边就是微光,可能漂进去被转换)" : "");
			}
			if (p.selectedItem == 58) p.selectedItem = 0;
			Recipe.FindRecipes();
			DiagLog.Write($"[cursor] {who}:{r}");
			return r;
		}
	}

	// 看门狗:鼠标上同一件东西拿着 3 秒、没开箱子/商店/重铸栏,就清掉(机器人自己的操作都是几帧内放下的)
	public class CursorItemWatch : ModSystem
	{
		static int _type, _stack, _since;

		public override void PostUpdateEverything()
		{
			// 12-02 主播:真人窗口(Nek)不受限制。12-01 晚 Nek 客户端被它清了十几次(拿着木墙/平台/绳搭建,3 秒就被放回背包)
			if (Main.dedServ || Main.gameMenu || !AgentNetwork.CanAutomate) { _type = 0; return; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead || !CursorItem.Holding) { _type = 0; return; }
			if (Main.mouseItem.type != _type || Main.mouseItem.stack != _stack) { _type = Main.mouseItem.type; _stack = Main.mouseItem.stack; _since = 0; return; }
			// 商店开着不再跳过(11-26 DD2 会话实测:包满在酒馆老板店里买弩车魔杖,东西留鼠标上,/npc_choose close 报 cursor_occupied 关不掉店,
			// 看门狗又因为店开着不动手,两边互等,人一直举着魔杖)。店开着就清完顺手关店;人工接管时不动
			if (Manual.On || p.chest != -1 || Main.InReforgeMenu || p.itemAnimation > 0) { _since = 0; return; }
			if (++_since < 180) return;
			_since = 0;
			bool shop = Main.npcShop > 0 || p.talkNPC >= 0;
			CursorItem.Clear(p, "看门狗(鼠标上拿了 3 秒没放下)" + (shop ? ",商店开着" : ""));
			if (shop && !CursorItem.Holding) BotShop.TryClose(out _);
		}
	}

	// 物品显示名带词条:"恶魔 永夜刃"(11-26 主播:微光拆合刷词条时每次都要看到词条,不要只显示"永夜刃")。
	// 原版 Item.AffixName 对模组前缀(id >= Lang.prefix.Length)只给裸名,这里模组前缀也带上;中文前缀和名字之间留一个空格,照原版
	public static class ItemNames
	{
		public static string Full(Item it)
		{
			if (it == null || it.IsAir) return "";
			string name = Safe(it);
			if (it.prefix <= 0) return name;
			string pre = it.prefix < PrefixID.Count ? Lang.prefix[it.prefix].Value : PrefixLoader.GetPrefix(it.prefix)?.DisplayName?.Value;
			if (string.IsNullOrWhiteSpace(pre)) return it.AffixName();
			return pre.StartsWith("(") ? name + " " + pre : pre + " " + name;
		}

		// 【名字一定不空】(11-30 传奇档 bug 24:玩到后面 /state 里 id 332、182、262 的名字是空的,整件从 items 里消失)。
		// Item.Name = _nameOverride ?? Lang.GetItemNameValue(type):有东西(别的模组/界面)给这件设了空的名字覆盖时就是 ""。
		// 空了按 id 查原版名字,再不行用样本物品的名字,最后给「物品#id」
		public static string Safe(Item it)
		{
			if (it == null || it.type <= 0) return "";
			string n = it.Name;
			if (!string.IsNullOrWhiteSpace(n)) return n;
			try { n = Lang.GetItemNameValue(it.type); } catch { n = null; }
			if (string.IsNullOrWhiteSpace(n) && Terraria.ID.ContentSamples.ItemsByType.TryGetValue(it.type, out var s)) n = s.Name;
			if (string.IsNullOrWhiteSpace(n) && ItemID.Search.TryGetName(it.type, out string en)) n = en;   // 中文名也查不到:给原版内部英文名(如 Robe)
			if (string.IsNullOrWhiteSpace(n)) n = "物品#" + it.type;
			bool first; lock (_blankLogged) first = _blankLogged.Add(it.type);
			if (first) DiagLog.Write($"[item-name] id {it.type} 的 Item.Name 是空的(名字覆盖被设成空?),改用 {n}");
			return n;
		}
		static readonly System.Collections.Generic.HashSet<int> _blankLogged = new();

		public static string PrefixOf(Item it) => it == null || it.IsAir || it.prefix <= 0 ? "" : ReforgeJob.PrefixName(it.prefix);
	}
}
