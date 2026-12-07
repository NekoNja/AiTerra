using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【「更好的体验」(ImproveGame)的药水袋 / 旗帜盒】(11-13 主播联机装了这个模组,要测药水袋、旗帜盒、无尽增益)。
	// 两个都是 ModItem 实现 ImproveGame.UI.ItemContainer.IItemContainer:AutoStorage(捡起来自动收纳,默认关,只能在袋子界面点开)、
	// ItemContainer(List<Item>)、MeetEntryCriteria(Item)、ItemIntoContainer(Item)(会扣原物品的数量)。全用反射,没装这个模组就报 no_improvegame。
	// 原版拾取那一步(GrabAndPickup.OnPickup)只认背包里第一个袋子/盒子,而且要 AutoStorage 开着。
	// 无尽增益:袋子里同种增益药水 ≥ NoConsume_PotionRequirement(默认 30)才算;旗帜 1 面就算(BannerRequirement 默认 1)
	public static class ImproveBags
	{
		const string Log = "[igbags]";

		sealed class Bag
		{
			public int Slot;
			public string Kind = "";
			public ModItem M;
			public Type Iface;
			public bool Auto { get => (bool)Iface.GetProperty("AutoStorage").GetValue(M); set => Iface.GetProperty("AutoStorage").SetValue(M, value); }
			public List<Item> Items => Iface.GetProperty("ItemContainer")?.GetValue(M) as List<Item> ?? new List<Item>();
			public bool Accepts(Item it) => (bool)(M.GetType().GetMethod("MeetEntryCriteria", new[] { typeof(Item) })?.Invoke(M, new object[] { it }) ?? false);
			public void Put(Item it) => M.GetType().GetMethod("ItemIntoContainer", new[] { typeof(Item) }).Invoke(M, new object[] { it });
		}

		public static bool Loaded => ModLoader.HasMod("ImproveGame");

		// 药水袋/旗帜盒这类 ImproveGame 容器(存箱、卖东西别动它们)
		public static bool IsContainer(Item it) =>
			it?.ModItem != null && it.ModItem.Mod?.Name == "ImproveGame" && it.ModItem.GetType().GetInterfaces().Any(i => i.Name == "IItemContainer");

		static List<Bag> Find(Player p)
		{
			var list = new List<Bag>();
			for (int s = 0; s < 58 && s < p.inventory.Length; s++)
			{
				var m = p.inventory[s]?.ModItem;
				if (m == null || m.Mod?.Name != "ImproveGame") continue;
				var iface = m.GetType().GetInterfaces().FirstOrDefault(i => i.Name == "IItemContainer");
				if (iface == null) continue;
				list.Add(new Bag { Slot = s, Kind = m.GetType().Name, M = m, Iface = iface });
			}
			return list;
		}

		// 药水的无尽门槛(服务器配置 NoConsume_PotionRequirement),读不到就 30
		public static int PotionRequirement() => Cfg("NoConsume_PotionRequirement") is int v ? v : 30;
		// 无尽药水开着没有(NoConsume_Potion,默认开)
		public static bool InfinitePotionsOn() => Loaded && (Cfg("NoConsume_Potion") is not bool b || b);
		// 快速微光:这个世界解锁了没有(用过瓶中微光船,QuickShimmerSystem.Unlocked,跟世界存档)、能不能用(再看配置 QuickShimmer)
		public static (bool unlocked, bool enabled) QuickShimmer()
		{
			try
			{
				var t = ModLoader.GetMod("ImproveGame")?.Code?.GetType("ImproveGame.Content.Items.QuickShimmerSystem");
				bool u = t?.GetField("Unlocked", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) is true;
				bool e = t?.GetProperty("Enabled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) is true;
				return (u, e);
			}
			catch { return (false, false); }
		}

		// 无条件队内传送(NoConditionTP,默认开):不用虫洞药水,带了也不扣
		public static bool NoConditionTP() => Loaded && (Cfg("NoConditionTP") is not bool b || b);

		// 【无尽 buff 共享诊断】(11-23 主播:直播档里 Nek 身上的蛋糕块、向日葵没共享;MasterTest 两个 AI 端之间、中途重进都复现不出来)。
		// 「更好的体验」的共享(1.8.2 反编译):每个人本机从背包+存钱罐等收集增益物品(PlayerBuffItems),变了就发 InfiniteBuffPacket,
		// 服务器转给别人;收的一方每帧对「同队(team≠0 且相同)、ShareRange 内」的队友把对方的 PlayerBuffItems 当成自己的再加一遍 buff。
		// 这里把本机看到的每一环列出来:配置、自己和每个玩家的队伍/距离/是否算队友、本机收到的对方物品清单、自己身上现在的 buff。
		// 哪一环是空的就断在哪(对方清单空 = 包没到;不算队友 = 队伍不同;自己清单空 = 对方那边收集不到)
		public static string ShareJson(Player me)
		{
			string J(string s) => "\"" + HttpServerSystem.JsonEscPublic(s ?? "") + "\"";
			string Items(Player pl)
			{
				try
				{
					ModPlayer mp = null;
					foreach (var m in pl.ModPlayers) if (m.GetType().Name == "InfiniteBuffModPlayer") { mp = m; break; }
					if (mp == null) return "null";
					var list = mp.GetType().GetProperty("PlayerBuffItems")?.GetValue(mp) as System.Collections.IEnumerable;
					if (list == null) return "null";
					var names = new List<string>();
					foreach (var o in list) if (o is Item it && !it.IsAir) names.Add(it.Name + "x" + it.stack);
					return "[" + string.Join(",", names.Select(J)) + "]";
				}
				catch (System.Exception e) { return J("err:" + e.GetType().Name); }
			}
			var sb = new System.Text.StringBuilder("{\"ok\":true");
			sb.Append(",\"config\":{\"ShareInfBuffs\":").Append(J(Cfg("ShareInfBuffs")?.ToString())).Append(",\"ShareRange\":").Append(J(Cfg("ShareRange")?.ToString()))
				.Append(",\"NoPlace_BUFFTile\":").Append(J(Cfg("NoPlace_BUFFTile")?.ToString())).Append(",\"TeamAutoJoin\":").Append(J(Cfg("TeamAutoJoin")?.ToString())).Append('}');
			sb.Append(",\"me\":{\"name\":").Append(J(me.name)).Append(",\"team\":").Append(me.team).Append(",\"items\":").Append(Items(me))
				.Append(",\"buffs\":[").Append(string.Join(",", Enumerable.Range(0, Player.MaxBuffs).Where(i => me.buffType[i] > 0)
					.Select(i => J(Lang.GetBuffName(me.buffType[i]) + "#" + me.buffType[i])))).Append("]}");
			sb.Append(",\"players\":[");
			bool first = true;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var o = Main.player[i];
				if (o == null || !o.active || i == me.whoAmI) continue;
				if (!first) sb.Append(',');
				first = false;
				bool mate = o.team != 0 && o.team == me.team;
				sb.Append("{\"name\":").Append(J(o.name)).Append(",\"team\":").Append(o.team).Append(",\"counts_as_teammate\":").Append(mate ? "true" : "false")
					.Append(",\"dist_tiles\":").Append((int)(o.Distance(me.Center) / 16f)).Append(",\"dead\":").Append(o.dead ? "true" : "false")
					.Append(",\"items_seen_here\":").Append(Items(o)).Append('}');
			}
			return sb.Append("]}").ToString();
		}

		internal static object Cfg(string field)
		{
			try
			{
				if (!Loaded) return null;
				var cfgType = ModLoader.GetMod("ImproveGame")?.Code?.GetType("ImproveGame.Common.Configs.ImproveConfigs");
				var inst = cfgType?.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public)?.GetValue(null)
					?? cfgType?.GetField("Instance", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
				return inst != null ? cfgType.GetField(field)?.GetValue(inst) : null;
			}
			catch { return null; }
		}

		static void Sync(Player p, int slot)
		{
			if (Main.netMode == NetmodeID.MultiplayerClient)
				NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, slot);
		}

		// what: "potion" 药水袋 / "banner" 旗帜盒 / "" 都要
		static bool KindWanted(Bag b, string what) =>
			string.IsNullOrEmpty(what) || what == "all"
			|| what.StartsWith("potion") && b.Kind == "PotionBag"
			|| what.StartsWith("banner") && b.Kind == "BannerChest";

		public static bool SetAuto(Player p, string what, bool on, out string why)
		{
			why = "";
			var bags = Find(p).Where(b => KindWanted(b, what)).ToList();
			if (bags.Count == 0) { why = "no_bag"; return false; }
			foreach (var b in bags) { b.Auto = on; Sync(p, b.Slot); }
			DiagLog.Write($"{Log} 自动收纳 {(on ? "开" : "关")}:{string.Join("、", bags.Select(b => b.Kind + "@" + b.Slot))}");
			return true;
		}

		// 背包里能放的放进第一个对应的袋子/盒子。药水只放够无尽门槛的那几堆(不够的放进去既没无尽增益、自动喝药也找不到);
		// minPotion<=0 = 全放。收藏的不动
		// 【自动收纳】(主播 11-13:"让药水自动进入药水袋子,旗帜自动进入旗帜盒"):背包里有袋子/盒子时,每 TidyEvery 帧
		// 把它们的 AutoStorage 打开(以后捡到的原版拾取那步直接收进去),再把背包里已有的增益药水、旗帜放进去(药水不看门槛:
		// 喝药已经关了,两人合计够 30 由 PotionPool 给 buff)。黑曜石皮肤留在背包:熔岩里 RefillObsidianSkin 要现喝。
		// 收藏的不动。/ig_bags {"op":"auto","on":false}(不写 what)关掉
		public static bool AutoTidy = true;
		const int TidyEvery = 120;
		static readonly HashSet<int> KeepOut = new() { ItemID.ObsidianSkinPotion };

		public static void Tick(Player p)
		{
			if (!AutoTidy || !Loaded || p == null || !p.active || p.dead || Main.GameUpdateCount % TidyEvery != 0) return;
			if (Main.mouseItem != null && !Main.mouseItem.IsAir) return;   // 手上拿着东西(主播在整理)别动
			try
			{
				var bags = Find(p);
				foreach (var kind in bags.Select(b => b.Kind).Distinct())
				{
					var first = bags.First(b => b.Kind == kind);   // 原版拾取只认第一个
					if (!first.Auto) { first.Auto = true; Sync(p, first.Slot); DiagLog.Write($"{Log} 自动打开 {kind}@{first.Slot} 的自动收纳"); }
				}
				if (bags.Count > 0) Deposit(p, "", 0, out _, KeepOutNow());
				// 11-26 P1-7:袋子开着自动收纳,捡起来的治疗/魔力药会被原版拾取直接收进袋子。收进去的取回背包(背包满就留着,/use_item 会再取)
				if (bags.Count > 0 && ThrowItems.FreeSlots() > 0)
					foreach (int ht in PotionBagItems(p).Where(i => i != null && !i.IsAir && (i.healLife > 0 || i.healMana > 0)).Select(i => i.type).Distinct().ToList())
					{
						string w = Withdraw(p, "", ht, 0, out int mv);
						if (mv > 0) DiagLog.Write($"{Log} 回血/回蓝药不放袋子里,取回背包:{w}");
					}
			}
			catch (Exception e) { AutoTidy = false; DiagLog.Write($"{Log} 自动收纳出错,关掉:{e.Message}"); }
		}

		// 刚取出来的那几种,这段时间自动收纳别又收回去(不然 2 秒后 Tick 就把取出来的药水塞回袋子)
		static readonly Dictionary<int, uint> _heldOut = new();
		const uint HeldOutTicks = 60 * 60 * 5;
		static HashSet<int> KeepOutNow()
		{
			var s = new HashSet<int>(KeepOut);
			foreach (var kv in _heldOut.ToList())
			{
				if (Main.GameUpdateCount > kv.Value) _heldOut.Remove(kv.Key);
				else s.Add(kv.Key);
			}
			return s;
		}

		// 【从药水袋/旗帜盒取出来】(11-19 联机第五天 克 bug 11:想把药水袋里的 3 瓶水上漂药水拿去微光拆鲨鱼鳍,/ig_bags 只有
		// list/auto/deposit,只能主播手动拖出来)。照 ImproveGame 自己界面的做法(ItemContainerGridLayout:格子里拿走后数量减、
		// 变空的从 List 里 RemoveAt):袋子 ItemContainer 里减数量、空了的删掉,背包这边先并进同种未满的堆、再放空格;
		// 两边都发 SyncEquipment(袋子是背包里的一件物品,PotionBag.NetSend 把整个 List 跟着物品发出去,和 deposit 一样的同步路子)。
		// 取出来的这种 5 分钟内自动收纳不收它(要拿去微光/给队友/卖)。count<=0 = 这种全取
		public static string Withdraw(Player p, string what, int type, int count, out int moved)
		{
			moved = 0;
			var bags = Find(p).Where(b => KindWanted(b, what)).ToList();
			if (bags.Count == 0) return "no_bag";
			if (type <= 0) return "unknown_item";
			int want = count <= 0 ? int.MaxValue : count;
			int stored = bags.Sum(b => Stored(b, type));
			if (stored <= 0) return "not_in_bag: 袋子里没有 " + Lang.GetItemNameValue(type);
			string name = Lang.GetItemNameValue(type);
			bool full = false;
			foreach (var bag in bags)
			{
				var list = bag.Items;
				bool changed = false;
				for (int i = 0; i < list.Count && moved < want && !full; i++)
				{
					var it = list[i];
					if (it == null || it.IsAir || it.type != type) continue;
					int take = Math.Min(it.stack, want - moved);
					int put = AddToInventory(p, it, take, bags);
					if (put < take) full = true;
					if (put <= 0) continue;
					it.stack -= put;
					if (it.stack <= 0) it.TurnToAir();
					moved += put;
					changed = true;
				}
				if (changed)
				{
					list.RemoveAll(x => x == null || x.IsAir);
					Sync(p, bag.Slot);
				}
				if (moved >= want || full) break;
			}
			if (moved > 0)
			{
				_heldOut[type] = Main.GameUpdateCount + HeldOutTicks;
				Recipe.FindRecipes();
				DiagLog.Write($"{Log} 取出:{name}×{moved}" + (full ? "(背包满了,没取完)" : ""));
			}
			// 12-02 K2 顺带:nothing_taken 以前不说为什么
			if (moved <= 0) return full ? "inventory_full: 背包没空格放 " + name
				: $"nothing_taken: 袋子里记着有 {name}×{stored},一个都没取出来(要的数量 {count}、袋子 {string.Join("、", bags.Select(b => b.Kind + "@" + b.Slot))};多半是这几堆在别的袋子里或刚被收纳/喝掉,再发一次)";
			return $"{name}×{moved} → 背包" + (full ? ";背包满了,袋子里还剩 " + (stored - moved) : "") + ";5 分钟内自动收纳不收回这种";
		}

		// 并进背包:先叠同种未满的堆(不碰袋子本身那格),再放空格(先 10~49 再热键栏)。返回放进去的数量;每动一格发 SyncEquipment
		static int AddToInventory(Player p, Item src, int amount, List<Bag> bags)
		{
			int left = amount;
			for (int s = 0; s < 50 && left > 0; s++)
			{
				var it = p.inventory[s];
				if (it == null || it.IsAir || it.type != src.type || it.stack >= it.maxStack || bags.Any(b => b.Slot == s)) continue;
				int add = Math.Min(it.maxStack - it.stack, left);
				it.stack += add; left -= add;
				Sync(p, s);
			}
			foreach (int s in Enumerable.Range(10, 40).Concat(Enumerable.Range(0, 10)))
			{
				if (left <= 0) break;
				if (p.inventory[s] != null && !p.inventory[s].IsAir) continue;
				var copy = src.Clone();
				copy.stack = Math.Min(left, Math.Max(1, copy.maxStack));
				copy.favorited = false;
				p.inventory[s] = copy;
				left -= copy.stack;
				Sync(p, s);
			}
			return amount - left;
		}

		// 药水袋里的东西(PotionPool 数无尽药水用)
		public static IEnumerable<Item> PotionBagItems(Player p)
		{
			if (!Loaded) yield break;
			foreach (var b in Find(p))
				if (b.Kind == "PotionBag")
					foreach (var it in b.Items)
						if (it != null && !it.IsAir) yield return it;
		}

		// 药水袋里这种一共几个
		public static int BagCount(Player p, int type) => PotionBagItems(p).Where(i => i.type == type).Sum(i => i.stack);

		// 【在袋子里当场用一个】(12-02 K2:自动喝增益药从药水袋喝)。找药水袋里这种的第一堆,交给 use(它自己扣数量,如 AutoConsume.Drink),
		// 扣空的从 List 删掉、发 SyncEquipment。背包满了也能喝,不用先取出来
		public static bool UseOneInBag(Player p, int type, Action<Item> use)
		{
			foreach (var b in Find(p))
			{
				if (b.Kind != "PotionBag") continue;
				var list = b.Items;
				var it = list.FirstOrDefault(i => i != null && !i.IsAir && i.type == type && i.stack > 0);
				if (it == null) continue;
				int before = it.stack;
				use(it);
				if (it.stack <= 0) it.TurnToAir();
				list.RemoveAll(x => x == null || x.IsAir);
				Sync(p, b.Slot);
				return it.IsAir || it.stack < before;
			}
			return false;
		}

		public static string Deposit(Player p, string what, int minPotion, out int moved) => Deposit(p, what, minPotion, out moved, null);

		static string Deposit(Player p, string what, int minPotion, out int moved, HashSet<int> keepOut)
		{
			moved = 0;
			var bags = Find(p).Where(b => KindWanted(b, what)).ToList();
			if (bags.Count == 0) return "no_bag";
			var sb = new StringBuilder();
			foreach (var kind in bags.Select(b => b.Kind).Distinct())
			{
				var bag = bags.First(b => b.Kind == kind);
				// 同种药水合计:够门槛才放(背包里分了几堆也算一起)
				var total = new Dictionary<int, int>();
				for (int s = 0; s < 50; s++)
				{
					var it = p.inventory[s];
					if (it == null || it.IsAir || s == bag.Slot) continue;
					total[it.type] = total.GetValueOrDefault(it.type) + it.stack;
				}
				for (int s = 0; s < 50; s++)
				{
					var it = p.inventory[s];
					if (it == null || it.IsAir || it.favorited || s == bag.Slot || it.ModItem?.Mod?.Name == "ImproveGame" && bags.Any(b => b.Slot == s)) continue;
					if (keepOut != null && keepOut.Contains(it.type)) continue;
					if (!bag.Accepts(it)) continue;
					// 11-26 P1-7:回血/回蓝药不收进药水袋(收进去原版快捷回血、自动喝药、/use_item 都找不到,鱼残血喝不到药)
					if (kind == "PotionBag" && (it.healLife > 0 || it.healMana > 0)) continue;
					if (kind == "PotionBag" && minPotion > 0 && total.GetValueOrDefault(it.type) + Stored(bag, it.type) < minPotion) continue;
					int before = it.stack; string name = it.Name;
					bag.Put(it);
					int took = before - (it.IsAir ? 0 : it.stack);
					if (it.stack <= 0) it.TurnToAir();
					if (took <= 0) continue;
					moved += took;
					sb.Append($"{name}×{took} → {(kind == "PotionBag" ? "药水袋" : "旗帜盒")};");
					Sync(p, s);
				}
				Sync(p, bag.Slot);
			}
			if (moved > 0) DiagLog.Write($"{Log} 存进去:{sb}");
			return moved > 0 ? sb.ToString() : "nothing_to_store";
		}

		static int Stored(Bag b, int type) => b.Items.Where(i => i != null && !i.IsAir && i.type == type).Sum(i => i.stack);

		public static string ListJson(Player p)
		{
			if (!Loaded) return "{\"ok\":false,\"error\":\"no_improvegame\"}";
			int req = PotionRequirement();
			var bags = Find(p);
			var qs = QuickShimmer();
			var sb = new StringBuilder("{\"ok\":true,\"auto_tidy\":" + (AutoTidy ? "true" : "false") + ",\"potion_requirement\":" + req
				+ ",\"quick_shimmer\":{\"unlocked\":" + (qs.unlocked ? "true" : "false") + ",\"enabled\":" + (qs.enabled ? "true" : "false") + "}"
				+ ",\"no_condition_tp\":" + (NoConditionTP() ? "true" : "false")
				+ ",\"pooled_buffs\":[" + string.Join(",", PotionPool.LastPooled.Select(t => "\"" + HttpServerSystem.JsonEscPublic(Lang.GetBuffName(t)) + "\"")) + "]"
				+ ",\"bags\":[");
			bool first = true;
			foreach (var b in bags)
			{
				if (!first) sb.Append(','); first = false;
				var items = b.Items.Where(i => i != null && !i.IsAir).ToList();
				sb.Append("{\"slot\":" + b.Slot + ",\"kind\":\"" + (b.Kind == "PotionBag" ? "potion" : b.Kind == "BannerChest" ? "banner" : b.Kind)
					+ "\",\"auto_storage\":" + (b.Auto ? "true" : "false") + ",\"stacks\":" + items.Count + ",\"items\":[");
				sb.Append(string.Join(",", items.Take(60).Select(i =>
					"{\"id\":" + i.type + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(i.Name) + "\",\"stack\":" + i.stack
					+ (b.Kind == "PotionBag" ? ",\"infinite\":" + (Stored(b, i.type) >= req ? "true" : "false") : "") + "}")));
				sb.Append("]}");
			}
			sb.Append("]}");
			return sb.ToString();
		}
	}
}
