using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 记下哪些掉落物是怪物掉的。Item 对象 NewItem 时才新建,用引用认就行。
	// 玩家扔的、挖出来的都不算:ThrowItems 扔掉的东西不能又被捡回来
	// 【12-02 修 12-01 克 K1:联机客户端上怪物掉落永远 loot:false】OnSpawn 带 EntitySource_Loot 只在生成它的那一端触发,
	// 联机里怪物掉落都是服务器生成的,客户端的 Loot 一直是空的:/state 全是 loot:false,自动拾取、/loot_go(不点名)都说"范围里没有怪物掉的东西"。
	// 现在服务器把"是不是怪物掉的"写进 SyncItem 包里(GlobalItem.NetSend:tML 在 21/90/145/148 号包末尾带上,ItemLoader.OnSpawn 在广播之前),
	// 客户端 NetReceive 收到时记标/去标。同一格被服务器换成别的东西时也会再发一次 SyncItem,标记跟着更新,不会串到新东西上。
	// 兜底(LootTagSystem):本机没收到过服务器标记的地上物品,出现时 1.5 秒内、5 格内刚死了一只怪,且不是自己刚扔/刚给出去的,也算怪物掉的
	public class LootTag : GlobalItem
	{
		public static readonly HashSet<Item> Loot = new();
		// 联机客户端:这些地上物品收到过服务器带来的标记(true/false 都算),兜底只猜没收到过的
		internal static readonly HashSet<Item> Answered = new();
		public static int Guessed;   // 兜底猜中的件数(日志/排查用)

		// 地上这件是不是怪物掉的(单机/服务器:OnSpawn 记的;联机客户端:服务器同步来的标记,或兜底猜的)。各处都用这个,别直接读 Loot
		public static bool IsLoot(Item item) => item != null && Loot.Contains(item);

		public override void OnSpawn(Item item, IEntitySource source)
		{
			if (source is EntitySource_Loot) Loot.Add(item);
		}

		// 服务器:这件是不是怪物掉的,跟着 SyncItem 发出去。客户端发给服务器的(捡起后剩下的、扔出去的)一律 false,服务器也不认
		public override void NetSend(Item item, BinaryWriter writer) => writer.Write(Main.netMode == NetmodeID.Server && Loot.Contains(item));

		public override void NetReceive(Item item, BinaryReader reader)
		{
			bool loot = reader.ReadBoolean();
			if (Main.netMode != NetmodeID.MultiplayerClient) return;
			// 只认世界里的地上物品(背包同步、箱子同步也会走 NetSend/NetReceive,那些不管)。收 SyncItem 时这个对象就是 Main.item[那一格]
			if (!InWorld(item)) return;
			Answered.Add(item);
			if (loot) Loot.Add(item); else Loot.Remove(item);
		}

		static bool InWorld(Item item)
		{
			if (item.whoAmI >= 0 && item.whoAmI < Main.maxItems && ReferenceEquals(Main.item[item.whoAmI], item)) return true;
			for (int i = 0; i < Main.maxItems; i++) if (ReferenceEquals(Main.item[i], item)) return true;
			return false;
		}

		// 原版捡起来那一下:这件已经进包了,标记去掉(原版把地上那一格换成新对象、旧对象原样塞进背包;
		// 以前标记留到 Prune 才清,这期间再把它 /drop 出去,地上那件还被当成怪物掉的)
		public override bool OnPickup(Item item, Player player)
		{
			Loot.Remove(item);
			Answered.Remove(item);
			return true;
		}

		// 原版走近就吸进包(Player.GrabItems)前问一句:/loot 的 only/skip、背包留格规则不让捡的就不捡(11-19 克 bug 10,见 LootPickup.Blocks)。
		// 联机里怪物掉落/挖出来的东西都是服务器生成的,客户端的 LootTag 记不到,背包被泥块塞满全是原版路过吸进来的,只有这里拦得住
		public override bool CanPickup(Item item, Player player) => !LootPickup.Blocks(player, item, out _);
	}

	// LootTag 的整理和兜底:
	//   · 不在地上的标记定期清掉(服务器以前从不清,一晚上攒几千个死对象)
	//   · 联机客户端兜底:没收到服务器标记的地上物品,出现前后 GuessTicks 内、GuessCells 格内刚死了一只敌怪,当怪物掉的
	public class LootTagSystem : ModSystem
	{
		const int GuessTicks = 90, GuessCells = 5, PruneEvery = 300;
		struct Death { public Vector2 At; public uint Tick; }
		static readonly List<Death> _deaths = new();
		static readonly bool[] _alive = new bool[Main.maxNPCs + 1];
		static readonly Vector2[] _pos = new Vector2[Main.maxNPCs + 1];
		static readonly HashSet<Item> _checked = new();

		public override void OnWorldUnload() { LootTag.Loot.Clear(); LootTag.Answered.Clear(); _deaths.Clear(); _checked.Clear(); System.Array.Clear(_alive); LootTag.Guessed = 0; }

		public override void PostUpdateNPCs()
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return;
			uint now = Main.GameUpdateCount;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				bool alive = n != null && n.active && n.life > 0 && !n.friendly && !n.townNPC && n.lifeMax > 5;
				if (_alive[i] && !alive && n != null && (!n.active || n.life <= 0)) _deaths.Add(new Death { At = n.active ? n.Center : _pos[i], Tick = now });
				_alive[i] = alive;
				if (alive) _pos[i] = n.Center;
			}
			if (_deaths.Count > 0) _deaths.RemoveAll(d => now - d.Tick > GuessTicks * 2);
		}

		public override void PostUpdateItems()
		{
			uint now = Main.GameUpdateCount;
			if (now % PruneEvery == 0)
			{
				LootTag.Loot.RemoveWhere(it => !LootPickup.OnGround(it));
				LootTag.Answered.RemoveWhere(it => !LootPickup.OnGround(it));
				_checked.RemoveWhere(it => !LootPickup.OnGround(it));
			}
			if (Main.netMode != NetmodeID.MultiplayerClient || now % 10 != 0) return;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it == null || !it.active || it.IsAir || it.whoAmI != i) continue;
				if (LootTag.Answered.Contains(it) || LootTag.Loot.Contains(it) || !_checked.Add(it)) continue;
				if (_deaths.Count == 0 || InventoryDrop.RecentlyDropped(it) || GiveJob.RecentlyGiven(it)) continue;
				bool near = false;
				foreach (var d in _deaths)
					if (now - d.Tick <= GuessTicks && Vector2.Distance(d.At, it.Center) <= GuessCells * 16f) { near = true; break; }
				if (!near) continue;
				LootTag.Loot.Add(it);
				LootTag.Guessed++;
				DiagLog.Write($"[loot] 兜底:{it.Name}x{it.stack} ({(int)(it.Center.X / 16f)},{(int)(it.Center.Y / 16f)}) 没收到服务器标记,旁边刚死了怪,当怪物掉的");
			}
		}
	}

	// 人闲着时把附近怪物掉的金币和东西捡了。只走现成的路,不挖不放,够不到就算了。
	// 有活干、有怪在附近时不动;调用方一发导航,这趟就被顶掉
	//
	// 【同一件东西反复去捡】(11-05 直播,主播 11-06 提):日志里同一颗心追了 29 次,一堆铜币 no_route 了每 30 秒又去一次(20 次),
	// 一堆尖球走到跟前 5 次都没进包。现在:
	//   满血不追心、魔力满不追星(原版这时候捡不起来,走过去碰一下就回来,看着像"捡过了又去捡");
	//   走到了先等它吸过来(PullTicks),还在就贴到它那一格再走一次(Close);
	//   同一件东西 MaxStrikes 次没捡到就放弃,在它消失之前不再去
	public static class LootPickup
	{
		// 【默认关】(11-07 主播要的):闲时自己发寻路去捡,人手动玩时会抢控制。要捡时 /loot {"on":true}
		// 【11-30 传奇档 bug 4:关了一整晚没人发现】查下来没有任何流程会把它改成 false(只有 /loot 和这里的初值),
		// 是每次开游戏(进程重启)都回到初值 false,agent 不知道要开。11-07 怕的「抢人手」现在已经有 Manual.On 和
		// AgentNetwork.CanAutomate(主播窗口 AiClient=false 不走这里)挡着,所以初值改由配置 AutoLoot 决定(默认开,Config.OnChanged 写进来);
		// /loot {"on":false} 只管这次游戏,可带 "minutes" 到点自己开回来;关着时 /state、/situation、闲下来事件都写一句
		public static bool Enabled = true;
		public static long OffSinceMs;        // 什么时候关的(EventBus.NowMs);0 = 开着或一开游戏就是关的
		public static string OffBy = "";      // 谁/为什么关的(/loot 带的 "why",没带写「/loot 接口」)
		static long _reopenAtMs;              // >0:到点自动开回来

		// /loot 设开关。minutes>0 只关这么久
		public static void SetEnabled(bool on, string by = "", int minutes = 0)
		{
			Enabled = on;
			if (on) { OffSinceMs = 0; OffBy = ""; _reopenAtMs = 0; }
			else
			{
				OffSinceMs = EventBus.NowMs();
				OffBy = string.IsNullOrWhiteSpace(by) ? "/loot 接口" : by;
				_reopenAtMs = minutes > 0 ? OffSinceMs + minutes * 60_000L : 0;
			}
			DiagLog.Write($"{Log} 自动拾取{(on ? "开" : "关")}" + (on ? "" : $"({OffBy}" + (minutes > 0 ? $",{minutes} 分钟后自动开回来" : ",不会自己开回来") + ")"));
		}

		// 关着时给人看的一句(/state、/situation、idle 事件用);开着返回 ""
		public static string OffText()
		{
			if (Enabled) return "";
			string s = "自动拾取关着,打下来的东西不会自己去捡";
			if (OffSinceMs > 0) s += $"(已经关了 {(EventBus.NowMs() - OffSinceMs) / 60000} 分钟,{OffBy} 关的";
			else s += "(这次开游戏就是关的,配置 AutoLoot=false";
			if (_reopenAtMs > 0) s += $",{System.Math.Max(0, (_reopenAtMs - EventBus.NowMs()) / 60000)} 分钟后自动开回来";
			return s + ")。要捡就 /loot {\"on\":true}";
		}
		// 正在去捡一件东西(StationPlace 看谁打断了它)
		public static bool Busy => _job != 0;

		const string Log = "[loot]";
		const int ScanEvery = 30;
		const int ScanCells = 40;
		const int TooFarCells = ScanCells * 3;   // 12-05:去捡的路上人离东西超过这么远(传送走了)就不捡了
		const int ArriveCells = 2;
		const int FoeCells = 16;
		// 走不到的掉落物这么久不再试(第一次没捡到)
		const int SkipTicks = 60 * 30;
		// 两次都没捡到:这么久不再试(差不多就是到它消失)
		const int GiveUpTicks = 60 * 60 * 10;
		const int MaxStrikes = 2;
		// 走到了等它吸过来:原版拾取范围 42px 内的会往人身上飞,水里飞得慢
		const int PullTicks = 45;

		static readonly Dictionary<Item, uint> _skip = new();
		static readonly Dictionary<Item, int> _strikes = new();
		static Item _target;
		static int _job;
		static int _settle;
		static bool _close;

		// 打完 boss,战利品掉在 boss 死的地方,常常在平时 40 格的圈外(1104 肉山死时离人 59 格,
		// 神锤和徽章没人捡,人死后就再没回去)。这段时间里以那个点为中心再圈一块
		const int FocusCells = 40;
		static Vector2 _focus;
		static uint _focusUntil;

		public static void Focus(Vector2 at, int ticks)
		{
			_focus = at;
			_focusUntil = Main.GameUpdateCount + (uint)ticks;
			DiagLog.Write($"{Log} 战利品圈 ({(int)(at.X / 16f)},{(int)(at.Y / 16f)}) 半径{FocusCells}格 {ticks / 60}秒");
		}

		// 【还躺在地上】:是 Main.item 里那一格的同一个对象,而且 active。
		// 只看 active 不够:原版捡东西(Player.PickupItem)是把世界那一格换成一个新的空 Item,旧对象原样塞进背包,
		// 旧对象 active 还是 true、位置停在原地。LootTag 记的是旧对象,捡完它就成了"幽灵掉落",
		// 自动拾取一遍遍走回原地去捡(11-05 直播 尖球 x180 (3169,309) 走到跟前 5 次;11-06 测试存档复现:
		// 尖球进了包 180 个,拾取还报"走到了没吸过来")
		public static bool OnGround(Item item) =>
			item != null && item.active && item.whoAmI >= 0 && item.whoAmI < Main.maxItems && ReferenceEquals(Main.item[item.whoAmI], item);

		// 这件东西现在值得去捡:还在、包里放得下、不是满血时的心/满魔力时的星、/loot 的 only/skip/留格规则让捡(见 Blocks)
		public static bool Wanted(Player p, Item item, out string why)
		{
			why = "";
			if (!OnGround(item) || item.stack <= 0) { why = "没了"; return false; }
			if (IsLifePickup(item.type) && p.statLife >= p.statLifeMax2) { why = "满血,心捡不起来"; return false; }
			if (IsManaPickup(item.type) && p.statMana >= p.statManaMax2) { why = "魔力满,星捡不起来"; return false; }
			if (!p.ItemSpace(item).CanTakeItem) { why = "背包放不下"; return false; }
			if (Blocks(p, item, out string bw)) { why = bw; return false; }
			return true;
		}

		// ───── 拾取白名单/黑名单 + 背包留格 ─────
		// 【11-19 联机第五天 克 bug 10】挖叶绿、刷陆龟时背包被泥块 1179 个、大理石、蛛网、钴矿、铁矿、种子塞满,生命果掉了没捡上,宝藏袋两次没捡上。
		// 联机里这些都是原版路过自动吸进包的(怪掉的、挖出来的都是服务器生成,LootTag 记不到),所以规则挂在 LootTag.CanPickup(原版吸之前问)
		// 和 Wanted(自动拾取/挖矿收尾/打完怪捡东西去不去走)两处:
		//   · Skip(黑名单):这些不捡;Only(白名单):只捡这些。名字/id 都认,/loot {"only":[...]} / {"skip":[...]},给 [] 清掉
		//   · 背包只剩 ReserveSlots 格(默认 3)时,普通方块类(能放置的、白色稀有度、不是箱子)要占新格子的不捡,给宝藏袋/生命果这类留位置;
		//     背包里已经有一堆、叠得进去的照捡。/loot {"reserve":0} 关
		//   · 永远照捡:钱、心、星、宝藏袋/宝匣/礼物袋、生命水晶/生命果/魔力水晶、魂/钥匙/boss 召唤物(KeepList.Category)
		//   · 放行:/loot_go 在跑时它要捡的那些、交易收的那一种/队友扔在脚边的、挖矿(/mine_item)要挖的那几样;人手动玩(Manual)、不是 AI 客户端时不管
		//   · 刚 /drop 的、刚 /give 扔出去的:只有明确点名(/loot_go items、交易收的那种)才捡,别的一律不捡(12-02 鱼3)
		public static HashSet<int> Only, Skip;
		public static int ReserveSlots = 3;
		static uint _dropLogAt;

		public static bool Blocks(Player p, Item item, out string why)
		{
			why = "";
			if (item == null || item.IsAir || p == null || p.whoAmI != Main.myPlayer || Main.netMode == NetmodeID.Server) return false;
			if (!AgentNetwork.CanAutomate || Manual.On) return false;
			// 【12-02 修 12-01 鱼3/鱼19:扔掉的又捡回来】以前只要有任何 LootSweep 在跑(boss_loot、打完怪顺手捡、站桩……)就整体放行,
			// 刚 /drop 的防雪大衣、铁镐、镣铐被 /boss_loot(把袋子 30 格内所有种类都点名)和路过的原版拾取一遍遍吸回来,背包整场 0~5 格。
			// 现在只有"明确点名要这一种"才压过"刚扔的/刚给出去的":agent 的 /loot_go items、/farm 点名、交易正在收的那一种、队友扔在脚边的那一种。
			// LootSweep.Start 先把 Outcome 设成 running 再挑候选,那一下 IsRunning 还是 false(NamesExplicitly/Targets 都认 running)
			if (LootSweep.NamesExplicitly(item.type) || GiveJob.RecvType == item.type || GiveJob.DropWatchType == item.type) return false;
			// 11-20 day6 bug 18:刚 /drop 丢掉的(腾格子),2 分钟内、丢的地方 25 格内不自动捡回来(/loot_go 点名照捡,上面已放行)
			if (InventoryDrop.RecentlyDropped(item))
			{
				why = "刚 /drop 丢掉的,2 分钟内不自动捡回来(要捡用 /loot_go 点名 items)";
				if (Main.GameUpdateCount - _dropLogAt > 300) { _dropLogAt = Main.GameUpdateCount; DiagLog.Write($"[loot] 不捡 {item.Name}x{item.stack}:{why}"); }
				return true;
			}
			// 11-27 day12 克 bug 6:刚 /give 扔给队友的(真人不会自己来接),30 秒内、扔的地方 8 格内不自己捡回来(见 GiveJob.RecentlyGiven)
			if (GiveJob.RecentlyGiven(item))
			{
				why = "刚 /give 扔给队友的,30 秒内不自己捡回来(要捡用 /loot_go)";
				if (Main.GameUpdateCount - _dropLogAt > 300) { _dropLogAt = Main.GameUpdateCount; DiagLog.Write($"[loot] 不捡 {item.Name}x{item.stack}:{why}"); }
				return true;
			}
			// 捡东西这一趟要捡的(没点名 = 怪物掉的;点名 = 那几种):/loot 的 only/skip/留格规则对它放行(以前整个放行,路上路过的杂物也一起吸)
			if (LootSweep.Targets(item)) return false;
			if (Only == null && Skip == null && ReserveSlots <= 0) return false;
			if (AlwaysWanted(item)) return false;
			if (HarvestWants(item.type)) return false;
			// 合成腾格子时自己扔出去、等着捡回来的(ThrowItems)
			foreach (var m in ThrowItems.Thrown) if (m.Who == item.whoAmI && m.Type == item.type) return false;
			if (Skip != null && Skip.Contains(item.type)) { why = "在 /loot skip 里,不捡"; return true; }
			if (Only != null && !Only.Contains(item.type)) { why = "不在 /loot only 里,不捡"; return true; }
			if (ReserveSlots > 0 && JunkBlock(item) && !StacksIn(p, item) && ThrowItems.FreeSlots() <= ReserveSlots)
			{ why = $"背包只剩 {ReserveSlots} 格以内,普通方块不占新格(留给宝藏袋/生命果)"; return true; }
			return false;
		}

		internal static bool AlwaysWanted(Item it) =>
			it.IsACoin || ItemID.Sets.IsAPickup[it.type] || ItemID.Sets.BossBag[it.type] || ItemID.Sets.OpenableBag[it.type] || ItemID.Sets.IsFishingCrate[it.type]
			|| it.type is ItemID.LifeCrystal or ItemID.LifeFruit or ItemID.ManaCrystal
			|| KeepList.Category(it) != null;

		// 普通方块类:能放置、白色(含灰色)稀有度、不是箱子这类容器
		static bool JunkBlock(Item it) =>
			it.createTile >= 0 && it.rare <= 0 && !(it.createTile < Main.tileContainer.Length && Main.tileContainer[it.createTile]);

		// 背包(含钱币/弹药格)里已经有没叠满的同种:捡起来不占新格
		static bool StacksIn(Player p, Item it)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var x = p.inventory[i];
				if (x != null && !x.IsAir && x.type == it.type && x.stack < x.maxStack) return true;
			}
			return false;
		}

		// /mine_item 在挖的那几样
		// 11-22:砍仙人掌/收南瓜时仙人掌、南瓜也照捡(仙人掌能放置、白色稀有度,背包剩 3 格时被当普通方块拦在地上,实测砍倒 8 棵一个没进包)
		static bool HarvestWants(int type) => Harvest.WantsItem(type) || CactusJob.WantsItem(type) || PumpkinFarm.WantsItem(type);

		// /loot 的 only/skip/reserve。names 为 null = 没给这一项(不改);给了空数组 = 清掉。返回认不出的名字
		public static List<string> Configure(List<string> only, List<string> skip, int? reserve)
		{
			var bad = new List<string>();
			HashSet<int> Resolve(List<string> names)
			{
				if (names.Count == 0) return null;
				var set = new HashSet<int>();
				foreach (var n in names)
				{
					int t = HttpServerSystem.ResolveItemNamePublic(n.Trim());
					if (t > 0) set.Add(t); else bad.Add(n);
				}
				return set.Count > 0 ? set : null;
			}
			if (only != null) Only = Resolve(only);
			if (skip != null) Skip = Resolve(skip);
			if (reserve is int r) ReserveSlots = System.Math.Clamp(r, 0, 40);
			DiagLog.Write($"{Log} 规则 only={Names(Only)} skip={Names(Skip)} 留格={ReserveSlots}" + (bad.Count > 0 ? $" 认不出:{string.Join("、", bad)}" : ""));
			return bad;
		}

		static string Names(HashSet<int> set) => set == null ? "-" : string.Join("、", System.Linq.Enumerable.Select(set, t => Lang.GetItemNameValue(t) + "(" + t + ")"));

		static string Arr(HashSet<int> set) => set == null ? "[]"
			: "[" + string.Join(",", System.Linq.Enumerable.Select(set, t => "{\"id\":" + t + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(t)) + "\"}")) + "]";

		public static string RulesJson(List<string> bad = null) =>
			"{\"ok\":true,\"on\":" + (Enabled ? "true" : "false") + (Enabled ? "" : ",\"note\":\"" + HttpServerSystem.JsonEscPublic(OffText()) + "\"") + ",\"only\":" + Arr(Only) + ",\"skip\":" + Arr(Skip) + ",\"reserve\":" + ReserveSlots
			+ (bad != null && bad.Count > 0 ? ",\"unknown\":[" + string.Join(",", System.Linq.Enumerable.Select(bad, b => "\"" + HttpServerSystem.JsonEscPublic(b) + "\"")) + "]" : "") + "}";

		static bool IsLifePickup(int type) => type is ItemID.Heart or ItemID.CandyApple or ItemID.CandyCane;
		static bool IsManaPickup(int type) => type is ItemID.Star or ItemID.SoulCake or ItemID.SugarPlum;

		static string Name(Item item) => $"{item.Name} x{item.stack} ({(int)(item.Center.X / 16f)},{(int)(item.Center.Y / 16f)})";

		public static void Tick()
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { _target = null; _job = 0; return; }
			// /loot_go 在跑:那边自己一件件捡,这里别同时发导航抢
			if (LootSweep.IsRunning) { if (_job != 0) Clear(); return; }

			if (_job != 0)
			{
				// 【只管自己那一趟】。tb_nav 发来的新导航会顶掉捡东西这趟,NavRunner 还在跑但已经不是我们的了。
				// 以前照样 Cancel,怪一靠近就把调用方的导航停掉,tb_nav 报 stopped 且 detail 为空
				// (1103_144014 #101:捡钱 #100 被顶掉,怪过来时 #101 cancelled requested)
				if (NavRunner.IsActive && NavRunner.CurrentId != _job)
				{
					DiagLog.Write($"{Log} #{_job} 被 #{NavRunner.CurrentId} 顶掉,不再管");
					_target = null;
					_job = 0;
					return;
				}
				if (NavRunner.IsActive)
				{
					// 【人被传走了就不捡了】(12-05 bug 5:12-04 23:21 克在神圣刷怪点 (864,1214),自动拾取发"去捡 银币 (904,1214)",
					// 12 帧后 agent 坐晶塔回家(一帧传了 2376 格),这趟拾取没人叫停,从家按原目标规划了 114 段 3000 格的长路,
					// 停了救人/挖矿/寻路才停下)。东西离人超过扫描半径 3 倍(120 格)就叫停,下次扫描按新位置重新挑
					if (Vector2.DistanceSquared(p.Center, _target.Center) > TooFarCells * 16f * (TooFarCells * 16f))
					{
						DiagLog.Write($"{Log} #{_job} 人离 {Name(_target)} 已经 {(int)(Vector2.Distance(p.Center, _target.Center) / 16f)} 格(多半是传送走了),不捡了");
						_skip[_target] = Main.GameUpdateCount + SkipTicks;
						NavRunner.Cancel();
						return;
					}
					// 路上就吸走了,或者不值得捡了(比如路上回满了血):不用走到
					if (FoeNear(p) || !Wanted(p, _target, out _)) NavRunner.Cancel();
					return;
				}
				var st = NavRunner.StateOf(_job);
				if (!OnGround(_target))
				{
					DiagLog.Write($"{Log} 捡到了 {_target.Name}");
					_strikes.Remove(_target);
					Clear();
					return;
				}
				if (st is { State: "arrived" })
				{
					// 到了:等它吸过来
					if (_settle == 0) _settle = PullTicks;
					if (--_settle > 0) return;
					Miss(p, "走到了没吸过来", retryClose: !_close);
					return;
				}
				// 自己叫停的(怪来了、路上回满了血)、被别的导航顶掉的:不算没捡到
				if (st == null || st.Value.State == "cancelled") { Clear(); return; }
				Miss(p, $"走不到 {st.Value.State} {st.Value.Reason}", retryClose: false);
				return;
			}

			// /loot {"on":false,"minutes":N} 到点开回来
			if (!Enabled && _reopenAtMs > 0 && EventBus.NowMs() >= _reopenAtMs) SetEnabled(true, "到点自动开回来");
			if (!Enabled || Manual.On || Main.GameUpdateCount % ScanEvery != 0) return;
			Prune();
			// 11-18:agent 发的任务在跑(交易、存箱开箱那几秒、爬空岛……导航正好空着)也不出去捡,见 NavYield
			if (LootTag.Loot.Count == 0 || StateSnapshotPlayer.AnyWork() || NavYield.AgentBusy() != null || FoeNear(p)) return;
			if (Nearest(p) is not { } item) return;
			Go(item, close: false);
		}

		static void Go(Item item, bool close)
		{
			int x = (int)(item.Center.X / 16f), y = (int)(item.Center.Y / 16f);
			_target = item;
			_close = close;
			_settle = 0;
			_chainLast = Main.GameUpdateCount;   // 11-28 G5:这一串拾取还在进行(钱币只认起点附近的)
			_job = NavRunner.ReserveId();
			DiagLog.Write($"{Log} 去捡 {Name(item)}{(close ? " 贴到那一格" : "")}");
			// 第一次走到附近 2 格;没吸过来再贴到它那一格站(行号按附近能站的行)
			if (close) NavRunner.Go(_job, new StandAt(new TilePos(x, y)), nearRow: true, noDig: true);
			else NavRunner.Go(_job, new NearestStand(new TilePos(x, y), ArriveCells), noDig: true);
		}

		// 这一趟没捡到。第一次:走到了没吸过来就马上贴近再试,走不到的歇 SkipTicks;第二次就放弃
		static void Miss(Player p, string why, bool retryClose)
		{
			var item = _target;
			_strikes.TryGetValue(item, out int n);
			_strikes[item] = ++n;
			if (n >= MaxStrikes)
			{
				_skip[item] = Main.GameUpdateCount + GiveUpTicks;
				DiagLog.Write($"{Log} 不捡了 {Name(item)}:{why},第 {n} 次没捡到");
				Clear();
				return;
			}
			if (retryClose)
			{
				DiagLog.Write($"{Log} {Name(item)} {why},贴近再试一次");
				Clear();
				Go(item, close: true);
				return;
			}
			_skip[item] = Main.GameUpdateCount + SkipTicks;
			DiagLog.Write($"{Log} {Name(item)} {why},{SkipTicks / 60} 秒后再说");
			Clear();
		}

		static void Clear()
		{
			if (_job != 0) _chainLast = Main.GameUpdateCount;
			_target = null;
			_job = 0;
			_settle = 0;
			_close = false;
		}

		static void Prune()
		{
			LootTag.Loot.RemoveWhere(item => !OnGround(item));
			if (_strikes.Count > 0)
			{
				var gone = new List<Item>();
				foreach (var item in _strikes.Keys) if (!OnGround(item)) gone.Add(item);
				foreach (var item in gone) _strikes.Remove(item);
			}
			if (_skip.Count == 0) return;
			var over = new List<Item>();
			foreach (var (item, until) in _skip)
				if (!OnGround(item) || Main.GameUpdateCount >= until) over.Add(item);
			foreach (var item in over) _skip.Remove(item);
		}

		// 【钱币最后捡、不链着追】(11-28 G5,第 9 条:克去捡火星飞碟掉的波涌之刃,被钱币一路拉到东边 3506 列)。
		// 以前按"离人最近"挑,一串散开的钱币每捡一堆人就往前挪一段,下一堆又在 40 格内,越追越远。现在:
		//   非钱币先(稀有度高的先,同稀有度近的先),范围里没有非钱币才捡钱;
		//   钱币只认离这一串拾取的起点(_chainAnchor:闲了 10 秒以后第一次出去捡的位置)ScanCells 格内的
		static Vector2 _chainAnchor;
		static uint _chainLast;
		const int ChainIdleTicks = 600;

		static Item Nearest(Player p)
		{
			Item best = null;
			float near = (ScanCells * 16f) * (ScanCells * 16f);
			float focusR = (FocusCells * 16f) * (FocusCells * 16f);
			bool focus = Main.GameUpdateCount < _focusUntil;
			if (Main.GameUpdateCount - _chainLast > ChainIdleTicks) _chainAnchor = p.Center;
			(int coin, int rare, float d) bestKey = (int.MaxValue, 0, float.MaxValue);
			foreach (var item in LootTag.Loot)
			{
				if (_skip.ContainsKey(item) || !Wanted(p, item, out _)) continue;
				float d = Vector2.DistanceSquared(p.Center, item.Center);
				bool inFocus = focus && Vector2.DistanceSquared(_focus, item.Center) < focusR;
				bool inRange = d < near || inFocus;
				if (!inRange) continue;
				bool coin = item.IsACoin;
				if (coin && !inFocus && Vector2.DistanceSquared(_chainAnchor, item.Center) > near) continue;
				var key = (coin ? 1 : 0, -System.Math.Max(item.rare, 0), d);
				if (key.CompareTo(bestKey) < 0) { bestKey = key; best = item; }
			}
			return best;
		}

		// 挖矿/砍树收尾时顺手捡的:身边 cells 格内怪物掉的、值得捡的(11-05 直播 2.2:挖丛林植物时打下来的毒刺没人捡)
		public static IEnumerable<Item> LootNear(Player p, int cells)
		{
			float r = cells * 16f;
			foreach (var item in LootTag.Loot)
				if (!_skip.ContainsKey(item) && Vector2.Distance(p.Center, item.Center) <= r && Wanted(p, item, out _))
					yield return item;
		}

		public static bool FoeNear(Player p)
		{
			float reach = FoeCells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (npc == null || !npc.active || npc.friendly || npc.life <= 0 || npc.damage <= 0) continue;
				// Boss 战里捡东西会把走位让出去,打完再说
				if (npc.boss) return true;
				if (Vector2.Distance(npc.Center, p.Center) > reach) continue;
				if (Collision.CanHitLine(p.position, p.width, p.height, npc.position, npc.width, npc.height)) return true;
			}
			return false;
		}
	}
}
