using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 背包满了把东西收进箱子。一条指令走到最近的箱子,存不下就换下一个。
	// 留在身上的看 Keep:路上要用的工具、吃的、建材;其余都存。热键栏不动,收藏的不动。
	// 11-19:魂、钥匙、boss 召唤物默认留身上(all 也不收);only 点名时只存点名的,快捷栏里点名的也存(见 Start)。
	// 11-28:本职业武器优先表前 10 名(KeepList.ClassTableWeapon)、四柱碎片/夜明矿/夜明锭(KeepList.LunarMaterials)默认也留身上;
	// 排好的箱子存满了接着找没开过的、再往外找家里的箱子(Refill),真没有了报附近几个箱子、最近有空位的在哪(FullReport)。
	// 要用时 StartTake 按名字找到箱子取回来。走路归 nav2
	// 【11-12 主播】到了箱子先按原版"快速堆叠至附近的宝箱"(Player.QuickStackAllChests,联机由服务器做),
	// 再像存宠物那样真的打开箱子、一格一格存(有声音,开 2~8 秒),存完关上。all=true 时除了收藏的、虚空袋、钱币,背包 10~49 全存。
	// 以前是直接改 Main.chest[..].item,联机下服务器不知道;现在开箱走 TreasureGrab.OpenAt(联机 RequestChestOpen),
	// 每动一格发 SyncChestItem
	public static class Stash
	{
		enum Ph { Idle, Sell, Walk, Open, Work, Done }

		const int MaxTrips = 12;
		const int HotbarEnd = 10, InvEnd = 50, ChestSlots = 40;
		// 走到比开箱距离再近两格才停,nav2 停稳后有偏差
		const int ReachMargin = 2;

		static Ph _ph = Ph.Idle;
		static int _sellTicks;
		const int SellTimeoutTicks = 60 * 45;
		static bool _taking;
		static readonly Queue<(int x, int y)> _chests = new();
		static (int x, int y) _chest;
		static string[] _keep = System.Array.Empty<string>();
		static string _want = "";
		static int _count, _stored, _taken, _used, _trips;
		static readonly Dictionary<string, int> _moved = new();

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Sell or Ph.Walk or Ph.Open or Ph.Work;
		// 在跑的是取箱(/stash_take、按条件取)。StashGuard 报"在跑什么"用
		public static bool IsTaking => IsRunning && _taking;
		// 12-02 鱼12:StashGuard 409 / /team doing 报阶段用(Idle/Sell/Walk/Open/Work/Done)
		public static string PhaseName => _ph.ToString();
		// 开始时给调用方的提醒(11-30 bug 3:取箱背包放不下几个),HTTP 回包带上;没有是 ""
		public static string StartNote = "";
		static int _radius = 80;
		static string _sellNote = "";

		// all:不按"留在身上"的规则,背包 10~49 全存(收藏的、虚空袋、钱币除外)
		static bool _all, _quickStacked;
		static int _idx = -1, _ticks, _openTicks, _stepTicks, _step;
		static readonly List<int> _work = new();
		const int OpenWaitTicks = 120, MinOpenTicks = 60 * 2, MaxOpenTicks = 60 * 8, MinStepTicks = 4, MaxStepTicks = 20;

		// keep:这次要留在身上的东西,名字包含 / 内部名 / id 都算,逗号、顿号、分号、空格分开(HTTP 那边数组也会拼成这个)
		// sellFirst:存之前先按出售策略(SellPolicy)把该卖的卖给 radius 格内的 NPC,卖完再存(11-15 主播"存箱前先卖")
		// only:【只存点名的这几样】(11-19 联机第五天 鱼 bug 2:/stash here 把旁边的钛金锭、致胜炮、妖精尘一起塞进了放宝箱怪的箱子;
		//   鱼 bug 3:快捷栏里的近战武器存不回家,回 nothing_to_store)。给了 only:
		//   · 只存 only 里对上的(名字先落到一种物品上,见 PickType;id、类别名 souls/keys/summons/ammo 也认),别的一概不动、也不先卖;
		//   · 快捷栏 0~9 里点名的也存(没点名时快捷栏照旧不动);收藏的、钱币、keep 里写了的不存;
		//   · 快速堆叠也只堆点名的(QuickStackStorable 按 ToStore 挑格)
		public static bool Start(int radius, string keep, out string why, bool all = false, bool sellFirst = true, string only = "")
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			Stop();
			StartNote = "";
			_keep = SplitKeep(keep);
			_all = all;
			_radius = radius;
			_sellNote = "";
			// only 不按空格拆(英文名 "Night Key" 中间有空格)
			_onlyNames = (only ?? "").Split(new[] { ',', '，', '、', ';', '；', '|', '\n', '\r', '\t' }, System.StringSplitOptions.RemoveEmptyEntries)
				.Select(k => k.Trim()).Where(k => k.Length > 0).ToArray();
			_only = OnlyMatchers(p, _onlyNames, out string onlyNote);
			if (_onlyNames.Length > 0)
			{
				DiagLog.Write($"[stash] 只存点名的:{string.Join("|", _onlyNames)}{(onlyNote.Length > 0 ? ";" + onlyNote : "")}");
				// 点名只存这几样,别的东西也不卖
				sellFirst = false;
				_sellNote = "点名 only,不先卖";
				if (!ToStore(p).Any())
				{
					why = "nothing_to_store: only 点名的背包里都没有(或在 keep 里/收藏了)" + (onlyNote.Length > 0 ? ";" + onlyNote : "");
					return false;
				}
			}
			string sw = "";
			// 【keep 也管先卖那一步】(11-18 联机第四天 bug:keep 只在存箱时看,存箱前先卖的出售策略不看 keep)
			if (sellFirst && SellJob.StartPolicyNear(radius, out sw, KeepTypesIn(p, _keep)))
			{
				Begin(false);
				_all = all;
				_ph = Ph.Sell;
				_sellTicks = 0;
				DiagLog.Write("[stash] 存箱前先卖出售策略里的东西");
				return true;
			}
			if (sellFirst) _sellNote = "没先卖:" + sw;
			return BeginStore(p, out why);
		}

		static bool BeginStore(Player p, out string why, bool reachOnly = false)
		{
			why = "";
			if (!ToStore(p).Any()) { why = "nothing_to_store"; if (_ph == Ph.Sell) Finish("done", "卖完没东西要存"); return false; }
			bool selling = _ph == Ph.Sell;
			if (!selling) Begin(false);
			int radius = _radius;
			// 11-21 D2:以前箱子都满了也报 no_chest_nearby(家里明明有箱子),分开报:半径内没箱子 / 有箱子但都满了
			// reachOnly(BagRoom 腾格子用):只用站着就够得着的箱子,不走路
			_reachOnly = reachOnly;
			var near = Nearby(p, radius).Where(c => !reachOnly || Reach.CanInteract(p, c.x, c.y)).ToList();
			foreach (var c in near.Where(c => Free(c) > 0)) _chests.Enqueue((c.x, c.y));
			// 11-28 鱼8:半径里的都满了,或者半径里一个箱子都没有(单人实测 radius:10 直接回 no_chest_nearby),
			// 都先往外找家里的箱子(Refill 只认 HomeStash.HomeTile 定的家附近的,不往野外宝箱里塞)
			if (_chests.Count == 0 && !reachOnly) Refill(p);
			// 12-03 第 7 条:放大了半径才找到的,回包 warn 里说清楚(要走多远)
			if (_chests.Count > 0 && _widenedTo > 0)
			{
				var first = _chests.Peek();
				int cx0 = (int)(p.Center.X / 16f), cy0 = (int)(p.Center.Y / 16f);
				int d0 = System.Math.Max(System.Math.Abs(first.x - cx0), System.Math.Abs(first.y - cy0));
				StartNote = (StartNote.Length > 0 ? StartNote + ";" : "") + $"{radius} 格内没有能存的箱子,自动放大到 {_widenedTo} 格,走去家里的箱子 ({first.x},{first.y}),离你 {d0} 格";
			}
			if (_chests.Count == 0)
			{
				why = near.Count == 0
					? (reachOnly ? "no_chest_nearby: 站着够得着的地方没有箱子" : $"no_chest_nearby: {radius} 格内没有能用的箱子(上锁的、陷阱箱不算),放大到 {System.Math.Max(radius, WidenMax)} 格也没找到家里有空位的箱子。{NearestChestText(p)}{FullReport(p)}")
					: $"chests_full: 附近 {near.Count} 个箱子都满了,要放新箱子或先清箱子。{FullReport(p)}。{FullChestsText(near)}";
				_ph = Ph.Done; Outcome = "failed"; Reason = why; return false;
			}
			DiagLog.Write($"[stash] 存箱 {ToStore(p).Count()} 格 附近箱子{_chests.Count}个");
			TidyNote(p);
			Next(p);
			return true;
		}

		// 11-21 D1:腾格子(BagRoom)用:只存背包 10~49 里这几格(按物品对象认,存的途中挪了格也认得),
		// 不先卖、快捷栏不碰、只用站着够得着的箱子(不走路)
		public static bool StartSlots(int radius, IEnumerable<int> slots, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			Stop();
			var items = new HashSet<Item>(ReferenceEqualityComparer.Instance);
			foreach (int i in slots ?? Enumerable.Empty<int>())
				if (i >= HotbarEnd && i < InvEnd && p.inventory[i] is { IsAir: false } it && !it.favorited) items.Add(it);
			if (items.Count == 0) { why = "nothing_to_store"; return false; }
			_keep = System.Array.Empty<string>();
			_all = false;
			_radius = radius;
			_sellNote = "腾格子,不先卖";
			_onlyNames = items.Select(it => it.Name).Distinct().ToArray();
			_only = new() { it => it != null && items.Contains(it) };
			return BeginStore(p, out why, reachOnly: true);
		}

		public static bool StartTake(string name, int count, int radius, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : string.IsNullOrWhiteSpace(name) ? "no_name" : "";
			if (why.Length > 0) return false;

			Begin(true);
			ClearOnly();
			_want = name.Trim();
			_count = count <= 0 ? int.MaxValue : count;
			// 【先把名字落到一种物品上】(11-18 联机第四天 bug:/stash_take {name:"石块"} 按"名字包含"取,取成了猩红石块,只能传 id "3")。
			// 一模一样的名字优先;只有包含的,对上一种就是它、好几种挑名字最短的那个,最短的也并列就报歧义列出候选
			int wt = PickType(AllChestItems(), _want, out string amb);
			if (wt < 0) { why = amb; _ph = Ph.Done; Outcome = "failed"; Reason = why; return false; }
			_wantType = wt;
			if (wt > 0 && amb.Length > 0) DiagLog.Write($"[stash] 取 {_want}:{amb}");
			// 【背包放得下几个先算好】(11-30 传奇档 bug 3,克:背包只剩 1~2 格时 /stash_take 回 {"ok":true},东西没拿出来,
			// 腾出格子再发才成)。一个都放不下:当场报失败,不走过去;放不下要的那么多:照取,回包 note 先说只能拿几个
			_takeHave0 = wt > 0 ? CountOnBody(p, wt) : 0;
			if (wt > 0)
			{
				int room = RoomFor(p, wt);
				string nm = Lang.GetItemNameValue(wt);
				if (room <= 0)
				{
					why = $"bag_full: 背包 0~49 没空格,也没有没叠满的 {nm},一个都放不下,没去取。先腾格子(/stash 存东西、/sell、扔掉没用的)再 /stash_take";
					_ph = Ph.Done; Outcome = "failed"; Reason = why; return false;
				}
				if (count > 0 && room < count) StartNote = $"背包只放得下 {room} 个 {nm}(要 {count} 个),会只取 {room} 个,剩下的留在箱子里;要全拿先腾格子";
			}
			string wantKey = wt > 0 ? wt.ToString() : _want;
			foreach (var c in Nearby(p, radius).Where(c => Has(c, wantKey))) _chests.Enqueue((c.x, c.y));
			if (_chests.Count == 0)
			{
				// 附近没有不代表没存过。账上远处的箱子有就说在哪,调用方加大 radius 再取
				why = StashLedger.Find(p, wantKey) is { } far
					? $"not_in_chests_nearby: {_want} 在 ({far.x},{far.y}) 的箱子里,离人 {far.dist} 格,radius 给到 {far.dist + 5} 再取"
					: "not_in_chests";
				_ph = Ph.Done; Outcome = "failed"; Reason = why; return false;
			}
			DiagLog.Write($"[stash] 取 {_want}{(wt > 0 ? $"→{Lang.GetItemNameValue(wt)}({wt})" : "")} x{count} 有{_chests.Count}个箱子");
			Next(p);
			return true;
		}

		// 按条件取(11-15 主播"把家里箱子的垃圾卖掉",ChestPurge 用):箱子里 pick 为真的格都取,背包满了就停。
		// 联机客户端没打开过的箱子里是空的(内容要开箱时服务器才发),所以联机把附近箱子都排上,开了再挑
		static System.Func<Player, Item, bool> _pick;
		public static int Taken => _taken;
		public static bool StartTakeWhere(System.Func<Player, Item, bool> pick, string label, int radius, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (ThrowItems.FreeSlots() <= 0) { why = "背包满了"; return false; }
			Begin(true);
			ClearOnly();
			_pick = pick;
			_want = label;
			_count = int.MaxValue;
			bool mp = Main.netMode == NetmodeID.MultiplayerClient;
			foreach (var c in Nearby(p, radius))
				if (mp || Main.chest[c.idx].item.Any(it => it != null && !it.IsAir && pick(p, it))) _chests.Enqueue((c.x, c.y));
			if (_chests.Count == 0) { why = "附近箱子里没有" + label; _ph = Ph.Done; Outcome = "done"; Reason = why; return false; }
			DiagLog.Write($"[stash] 按条件取 {label},排了 {_chests.Count} 个箱子");
			Next(p);
			return true;
		}

		static bool Want(Player p, Item it) => _pick != null ? _pick(p, it) : _wantType > 0 ? it.type == _wantType : Matches(it, _want);

		// ───── 11-30 bug 3:取箱如实报 ─────
		// 开始取时身上这种东西有几个(背包 0~57);取的途中有一格因为背包满只拿了一部分/一个没拿到
		static int _takeHave0;
		static bool _takeFull;
		// 去箱子的寻路:这一个箱子是不是自己发了寻路、被换/被停后重发了几次、被谁换的(报原因用)
		static bool _navStarted, _hijackedThis;
		static int _navRetry;
		static string _navHijack = "";
		const int MaxNavRetry = 2;

		static int CountOnBody(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false } it && it.type == type) n += it.stack;
			return n;
		}

		// 背包 0~49 还能放多少个这种东西(和 ContainerOps.TakeSlot 放的范围一样):空格按一整叠,同种没叠满的算剩下的
		static int RoomFor(Player p, int type)
		{
			var probe = new Item(); probe.SetDefaults(type);
			long room = 0;
			for (int i = 0; i < InvEnd && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir) room += probe.maxStack;
				else if (it.type == type) room += System.Math.Max(0, it.maxStack - it.stack);
			}
			return (int)System.Math.Min(room, int.MaxValue);
		}

		// 取箱结束时的实账:取到几个、还差几个、背包现在多了几个(对不上就说)
		static string TakeLedger(Player p)
		{
			string nm = _wantType > 0 ? Lang.GetItemNameValue(_wantType) : _want;
			var sb = new StringBuilder();
			sb.Append($"取到 {nm} x{_taken}");
			if (_count != int.MaxValue) sb.Append($"(要 {_count} 个{(_taken < _count ? $",还差 {_count - _taken} 个" : "")})");
			if (_takeFull) sb.Append($";背包满了放不下(背包 0~49 空格 {ThrowItems.FreeSlots()}),剩下的还在箱子里,先腾格子再 /stash_take");
			if (_wantType > 0 && p != null)
			{
				int gain = CountOnBody(p, _wantType) - _takeHave0;
				if (gain != _taken) sb.Append($";注意:背包里 {nm} 实际{(gain >= 0 ? $"多了 {gain} 个" : $"少了 {-gain} 个")},和取到的数对不上(可能被自动存进宠物/虚空袋、用掉了或掉在地上)");
			}
			return sb.ToString();
		}
		// StartTake 落定的那种物品(0 = 没落定,照旧按名字包含)
		static int _wantType;

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Sell) SellJob.Stop(why);
			RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Begin(bool taking)
		{
			Stop();
			_taking = taking;
			_pick = null;
			_wantType = 0;
			_chests.Clear();
			_moved.Clear();
			_stored = _taken = _used = _trips = 0;
			_quickStacked = false; _idx = -1; _qsBefore = null; LastQuickStack = ""; LastTidy = "";
			_tried.Clear(); _reachOnly = false; _widened = false; _widenedTo = 0; _reopen = 0;
			_takeFull = false; _takeHave0 = 0; StartNote = ""; _navRetry = 0; _navHijack = ""; _navStarted = false;
			Outcome = "running";
			Reason = "";
		}

		static void Finish(string outcome, string reason)
		{
			if (_idx >= 0 && Main.LocalPlayer is { } lp && lp.chest == _idx) TreasureGrab.CloseChest();
			_idx = -1;
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			DiagLog.Write($"[stash] 结束 {outcome} {reason} 存{_stored}格 取{_taken} 用了{_used}个箱子");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (_ph == Ph.Sell)
			{
				// 【卖东西阶段超时】(11-22 大师档 克 bug 9:一直往派对女孩那走、两分钟没进展,得改 sell:false 才存进去)。
				// 先卖最多等 SellTimeoutTicks,到了就停掉卖、直接存
				if (SellJob.IsRunning && ++_sellTicks < SellTimeoutTicks) return;
				if (SellJob.IsRunning) { SellJob.Stop("stash_sell_timeout"); _sellNote = $"先卖超过 {SellTimeoutTicks / 60} 秒没卖完,跳过卖直接存"; }
				else _sellNote = $"先卖了:{SellJob.Outcome} {SellJob.Reason}".TrimEnd();
				DiagLog.Write($"[stash] {_sellNote},接着存箱");
				if (!BeginStore(p, out string sw) && _ph == Ph.Sell) Finish("failed", sw);
				return;
			}
			if (_ph == Ph.Walk)
			{
				// 【去箱子的寻路被换了/被停了】(11-30 bug 3):HTTP 来的导航类请求存箱期间已经被 StashGuard 拒了(带 force 的除外),
				// 游戏里别的东西(打怪走位等)也可能临时换目标。不直接放弃这个箱子:记下是谁、等它走完,再发一次去这个箱子(最多 MaxNavRetry 次)
				if (_navStarted && RecedingNav.Active && (RecedingNav.RequestedWx != _chest.x || RecedingNav.RequestedWy != _chest.y))
				{
					if (_navHijack.Length == 0 || !_navHijack.Contains($"({RecedingNav.RequestedWx},{RecedingNav.RequestedWy})"))
					{
						string who = StashGuard.RecentNav();
						_navHijack = $"去箱子 ({_chest.x},{_chest.y}) 的寻路被换成去 ({RecedingNav.RequestedWx},{RecedingNav.RequestedWy}){(who.Length > 0 ? "(" + who + ")" : "")}";
						DiagLog.Write("[stash] " + _navHijack + ",等它走完再接着去箱子");
					}
					_hijackedThis = true;
					return;
				}
				if (RecedingNav.Active) return;
				if (_navStarted && !Reach.CanInteract(p, _chest.x, _chest.y) && (RecedingNav.LastStop == "stopped" || _hijackedThis) && _navRetry < MaxNavRetry)
				{
					_navRetry++; _hijackedThis = false;
					string who = StashGuard.RecentNav();
					if (RecedingNav.LastStop == "stopped" && _navHijack.Length == 0) _navHijack = $"去箱子 ({_chest.x},{_chest.y}) 的寻路被停掉过{(who.Length > 0 ? "(" + who + ")" : "")}";
					DiagLog.Write($"[stash] 去箱子({_chest.x},{_chest.y})的寻路没走完({RecedingNav.LastStop}),再发一次(第{_navRetry}次)");
					RecedingNav.Start(_chest.x, _chest.y, RecedingNav.Mode.Reach, -ReachMargin);
					return;
				}
				if (Chest.FindChest(_chest.x, _chest.y) < 0 || !Reach.CanInteract(p, _chest.x, _chest.y))
				{
					DiagLog.Write($"[stash] 箱子({_chest.x},{_chest.y})够不着:{RecedingNav.LastStop}");
					Next(p);
					return;
				}
				// 先快速堆叠(原版按钮):背包里和附近箱子同种的东西先叠进去
				// 原版只堆人物中心 600px(37.5 格)内的箱子:换到离上次堆叠点 QuickStackAgainCells 格以外的箱子时再堆一次(以前一趟只在第一个箱子前堆一次)
				if (_quickStacked && Vector2.Distance(p.Center, _qsPos) > QuickStackAgainCells * 16f) _quickStacked = false;
				if (!_taking && !_quickStacked)
				{
					_quickStacked = true;
					_qsPos = p.Center;
					_qsBefore = BagCounts(p);
					_qsHeld = QuickStackStorable(p);
					_qsAt = Main.GameUpdateCount;
					Recipe.FindRecipes();
					// 单人原版当场就堆完;联机是逐格发包 85 让服务器堆,服务器回包(包 5)才把格子解锁(Player.inventoryChestStack)
					if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient) NoteQuickStack(p);
				}
				// 【联机等服务器堆完再开箱】(11-20 主7):以前发完包 85 马上开箱逐格存,服务器的回包和存箱抢同一格。等 IsStackingItems 变 false(最多 3 秒)
				if (_qsBefore != null)
				{
					if (p.IsStackingItems() && Main.GameUpdateCount - _qsAt < QuickStackWaitTicks) return;
					NoteQuickStack(p);
				}
				int idx = TreasureGrab.OpenAt(_chest.x, _chest.y, out string why);
				if (idx >= 0) { BeginWork(p, idx); return; }
				if (why == "pending") { _ph = Ph.Open; _ticks = 0; return; }
				DiagLog.Write($"[stash] 箱子({_chest.x},{_chest.y})打不开:{why}");
				Next(p);
				return;
			}
			if (_ph == Ph.Open)
			{
				int want = Chest.FindChest(_chest.x, _chest.y);
				if (want >= 0 && p.chest == want) { BeginWork(p, want); return; }
				if (++_ticks > OpenWaitTicks) { DiagLog.Write($"[stash] 箱子({_chest.x},{_chest.y})等了 2 秒没打开(别人在用?)"); Next(p); }
				return;
			}
			// Work:箱子开着,一格一格存/取
			if (p.chest != _idx)
			{
				DiagLog.Write("[stash] 箱子被关上了(被打断)");
				// 11-28 鱼8:存到一半箱子被关上(战斗换手/切鞭),以前就去下一个,队列空了就报 chests_full(其实这个箱子还有空位)。
				// 还有没存的、箱子还有空位:把它排回队首再开一次,最多 MaxReopen 次
				if (!_taking && _step < _work.Count && _reopen < MaxReopen && _idx >= 0 && _idx < Main.chest.Length && Main.chest[_idx] != null
					&& Free((Main.chest[_idx].x, Main.chest[_idx].y, _idx)) > 0)
				{
					_reopen++;
					var rest = _chests.ToList();
					_chests.Clear();
					_chests.Enqueue(_chest);
					foreach (var c in rest) _chests.Enqueue(c);
					DiagLog.Write($"[stash] 箱子({_chest.x},{_chest.y})还有空位,排回去再开(第{_reopen}次)");
				}
				EndWork(p);
				return;
			}
			_openTicks++;
			if (_step < _work.Count && (++_stepTicks >= StepEvery() || _openTicks >= MaxOpenTicks))
			{
				_stepTicks = 0;
				do { DoOne(p, _work[_step++]); } while (_openTicks >= MaxOpenTicks && _step < _work.Count);
				if (_taking && _taken >= _count) _step = _work.Count;
			}
			if (_step >= _work.Count && _openTicks >= (_taking ? 30 : MinOpenTicks)) EndWork(p);
		}

		static int StepEvery() => System.Math.Clamp((MaxOpenTicks - 60) / System.Math.Max(1, _work.Count), MinStepTicks, MaxStepTicks);

		static void BeginWork(Player p, int idx)
		{
			_idx = idx; _ph = Ph.Work; _openTicks = 0; _stepTicks = 0; _step = 0; _work.Clear();
			_used++;
			var ch = Main.chest[idx];
			if (_taking)
			{
				for (int i = 0; i < ChestSlots && i < ch.item.Length; i++)
					if (ch.item[i] != null && !ch.item[i].IsAir && Want(p, ch.item[i])) _work.Add(i);
			}
			else _work.AddRange(ToStore(p).ToList());
			DiagLog.Write($"[stash] 打开箱子({_chest.x},{_chest.y}),{(_taking ? "取" : "存")} {_work.Count} 格");
		}

		static void DoOne(Player p, int slot)
		{
			var ch = Main.chest[_idx];
			var before = Snapshot(ch);
			if (_taking)
			{
				var it = ch.item[slot];
				// 肥鱼 11-13:取迷你鲨"打开箱子,取 1 格"后拿到 0 个,报"箱子走不到或背包满了",看不出是哪种。取不到的原因记下来
				if (it == null || it.IsAir) { DiagLog.Write($"[stash] 箱子第{slot}格打开时有 {_want},现在空了(被别人拿走/联机没同步?)"); return; }
				if (_taken >= _count) return;
				string name = it.Name;
				int takenType = it.type;
				int asked = System.Math.Min(_count - _taken, it.stack);
				int got = ContainerOps.TakeSlot(p, ch, slot, _count - _taken);
				// 11-30 bug 3:这一格没拿全 = 背包放不下了(TakeSlot 只在没空格、同种也叠满时少拿)
				if (got < asked) _takeFull = true;
				if (got > 0) ActionTags.Count("获取", takenType, got, name);   // 头顶显示(11-18 主播)
				if (got <= 0) DiagLog.Write($"[stash] 第{slot}格 {name}x{it.stack} 取到 0 个,背包空格 {ThrowItems.FreeSlots()}");
				_taken += got;
				if (got > 0) { _moved[name] = _moved.GetValueOrDefault(name) + got; Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab); }
				// 背包满了:这一箱剩下的格不用再试了(点名取的才停;按条件取的 Next 里自己看背包满)
				if (_takeFull && _pick == null) _step = _work.Count;
			}
			else
			{
				var it = p.inventory[slot];
				if (it == null || it.IsAir) return;
				string name = it.Name;
				int moved = ContainerOps.PutSlot(p, ch, slot);
				if (moved <= 0) return;
				_stored++;
				_moved[name] = _moved.GetValueOrDefault(name) + moved;
				Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab);
			}
			SyncChanged(ch, before);
		}

		static (int type, int stack, int prefix)[] Snapshot(Chest ch)
		{
			var a = new (int, int, int)[ChestSlots];
			for (int i = 0; i < ChestSlots && i < ch.item.Length; i++)
				a[i] = ch.item[i] == null || ch.item[i].IsAir ? (0, 0, 0) : (ch.item[i].type, ch.item[i].stack, (int)ch.item[i].prefix);
			return a;
		}

		// 联机:动过的箱子格告诉服务器(原版在箱子界面里点一下也是发这个)
		static void SyncChanged(Chest ch, (int type, int stack, int prefix)[] before)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return;
			for (int i = 0; i < ChestSlots && i < ch.item.Length; i++)
			{
				var it = ch.item[i];
				var now = it == null || it.IsAir ? (0, 0, 0) : (it.type, it.stack, (int)it.prefix);
				if (now != before[i]) NetMessage.SendData(MessageID.SyncChestItem, -1, -1, null, _idx, i);
			}
		}

		static void EndWork(Player p)
		{
			if (_idx >= 0 && _idx < Main.chest.Length && Main.chest[_idx] != null) StashLedger.Note(Main.chest[_idx]);
			if (p.chest == _idx) TreasureGrab.CloseChest();
			_idx = -1;
			Recipe.FindRecipes();
			Next(p);
		}

		static void Next(Player p)
		{
			// 11-30 bug 3:点名取的结束原因写实账(取到几个、还差几个、背包满没满);背包满了就不再去下一个箱子
			bool named = _taking && _pick == null;
			if (_taking ? _taken >= _count : !ToStore(p).Any()) { Finish("done", named ? TakeLedger(p) : ""); return; }
			if (named && _takeFull) { Finish(_taken > 0 ? "partial" : "failed", TakeLedger(p)); return; }
			if (_taking && _pick != null && ThrowItems.FreeSlots() <= 0) { Finish("done", "背包满了"); return; }
			// 按条件取一个都没有不算失败(箱子里本来就没有)
			if (_taking && _pick != null && (_chests.Count == 0 || _trips >= MaxTrips)) { Finish("done", _taken > 0 ? "" : "箱子里没有" + _want); return; }
			// 【存满一个接着找下一个】(11-28 鱼8:tb_stash 回 "chests_full: 开了 1 个箱子都存满了,还剩 1 格没存",家里其实还有别的箱子)。
			// 开头排的队只有当时看着有空位的;队列空了再找一遍这次没开过、看着有空位的箱子,先半径内,再往外找家里的(见 Refill)
			if (!_taking && _chests.Count == 0 && _trips < MaxTrips) Refill(p);
			if (_chests.Count == 0 || ++_trips > MaxTrips)
			{
				if (_taking) Finish(_taken > 0 ? (named && _count != int.MaxValue && _taken < _count ? "partial" : "done") : "failed", _taken > 0
					? (named ? TakeLedger(p) + (_count != int.MaxValue && _taken < _count ? ";附近箱子里只有这么多" : "") : "")
					: (_used > 0
						? $"打开了 {_used} 个箱子但没取到 {_want}(箱子里那格变空了?背包空格 {ThrowItems.FreeSlots()}),再 /stash_list 看看"
						: $"箱子走不到(背包空格 {ThrowItems.FreeSlots()}){(_navHijack.Length > 0 ? ";" + _navHijack : "")}"));
				// 11-21 D2:分开说是箱子存满了还是一个都没打开(走不到/打不开)
				else Finish(_stored > 0 ? "done" : "failed", _used > 0
					? $"chests_full: 开了 {_used} 个箱子都存满了,还剩 {ToStore(p).Count()} 格没存。{FullReport(p)}"
					: $"chests_unreachable: 附近的箱子都走不到/打不开,还剩 {ToStore(p).Count()} 格没存。{(_navHijack.Length > 0 ? _navHijack + "。" : "")}{FullReport(p)}");
				return;
			}
			_chest = _chests.Dequeue();
			_tried.Add(_chest);
			_ph = Ph.Walk;
			_navRetry = 0; _hijackedThis = false;
			_navStarted = !Reach.CanInteract(p, _chest.x, _chest.y);
			if (_navStarted)
				RecedingNav.Start(_chest.x, _chest.y, RecedingNav.Mode.Reach, -ReachMargin);
		}

		// 纯数字当 id 比(11-18:以前 "3" 还会按名字包含去比);其余按显示名包含、内部名相等
		internal static bool Matches(Item it, string want)
		{
			want = (want ?? "").Trim();
			if (want.Length == 0) return false;
			if (int.TryParse(want, out int id)) return it.type == id;
			return it.Name.Contains(want, System.StringComparison.OrdinalIgnoreCase)
				|| string.Equals(InternalName(it.type), want, System.StringComparison.OrdinalIgnoreCase);
		}

		static string InternalName(int type) =>
			type < ItemID.Count ? (ItemID.Search.TryGetName(type, out string n) ? n : "") : Terraria.ModLoader.ItemLoader.GetItem(type)?.Name ?? "";

		static string Norm(string s) => (s ?? "").Replace(" ", "").Replace("　", "").ToLowerInvariant();

		// 【名字 → 唯一一种物品】(11-18 联机第四天 bug:/stash_take {name:"石块"} 取成猩红石块)。pool = 在哪些东西里挑(箱子/宠物/背包)。
		// 返回:>0 落定的物品 id;0 = pool 里一个都对不上,也不是认得的名字(调用方照旧按名字包含,结果多半是"没有");
		// -1 = 歧义,why 列出候选。落定但有别的候选时 why 写"另有 xx",调用方记日志
		//   1. 纯数字 = id
		//   2. pool 里显示名/内部名一模一样的(去空格、不分大小写)
		//   3. 全物品表里一模一样的名字(HttpServerSystem.ResolveItemName:内部名、配方产物名、显示名、模组物品)
		//   4. pool 里名字包含的:一种就是它;好几种挑名字最短的,最短的并列就报歧义
		public static int PickType(IEnumerable<Item> pool, string want, out string why)
		{
			why = "";
			string q = Norm(want);
			if (q.Length == 0) return 0;
			if (int.TryParse(q, out int id)) return id;
			var types = new HashSet<int>();
			foreach (var it in pool) if (it != null && !it.IsAir && it.type > 0) types.Add(it.type);
			var exact = types.Where(t => Norm(Lang.GetItemNameValue(t)) == q || Norm(InternalName(t)) == q).ToList();
			if (exact.Count > 0) return exact[0];
			int global = HttpServerSystem.ResolveItemNamePublic(want.Trim());
			if (global > 0) return global;
			var part = types.Where(t => Norm(Lang.GetItemNameValue(t)).Contains(q) || Norm(InternalName(t)).Contains(q))
				.OrderBy(t => Lang.GetItemNameValue(t).Length).ToList();
			if (part.Count == 0) return 0;
			if (part.Count == 1) return part[0];
			string names = string.Join("、", part.Take(8).Select(t => Lang.GetItemNameValue(t) + "(" + t + ")"));
			if (Lang.GetItemNameValue(part[0]).Length < Lang.GetItemNameValue(part[1]).Length)
			{
				why = $"名字只是包含,对上 {part.Count} 种,挑了最短的 {Lang.GetItemNameValue(part[0])};候选:{names}";
				return part[0];
			}
			why = $"ambiguous: \"{want.Trim()}\" 对上好几种:{names},写全名或用 id";
			return -1;
		}

		// 按 PickType 落定后的判定:落定了按 id 比,歧义一个都不认,0 照旧按名字包含
		public static System.Func<Item, bool> Matcher(IEnumerable<Item> pool, string want)
		{
			int t = PickType(pool, want, out _);
			if (t > 0) return it => it != null && !it.IsAir && it.type == t;
			if (t < 0) return _ => false;
			return it => it != null && !it.IsAir && Matches(it, want);
		}

		// 世界里(客户端知道的)所有箱子里的东西,给 PickType 当候选。联机没开过的箱子是空的,靠第 3 步全物品表兜底
		static IEnumerable<Item> AllChestItems()
		{
			for (int i = 0; i < Main.chest.Length; i++)
			{
				var ch = Main.chest[i];
				if (ch?.item == null) continue;
				foreach (var it in ch.item.Take(ChestSlots)) if (it != null && !it.IsAir) yield return it;
			}
		}

		static bool Has((int x, int y, int idx) c, string want) =>
			Main.chest[c.idx].item.Any(it => it != null && !it.IsAir && Matches(it, want));

		// 11-25 鱼 六.3:箱子满了只说"要放新箱子或先清箱子",不说哪个存了什么。列近的 6 个:在哪、装得最多的几样、
		// 有几格是能卖的(KeepList 不留、值钱的),好决定清哪个
		static string FullChestsText(List<(int x, int y, int idx)> near)
		{
			var parts = new List<string>();
			foreach (var c in near.Take(6))
			{
				var items = Main.chest[c.idx].item.Take(ChestSlots).Where(it => it != null && !it.IsAir).ToList();
				string top = string.Join("、", items.GroupBy(it => it.type).OrderByDescending(g => g.Count()).Take(3)
					.Select(g => $"{Lang.GetItemNameValue(g.Key)}{(g.Count() > 1 ? $"占{g.Count()}格" : $"×{g.Sum(i => i.stack)}")}"));
				int kinds = items.Select(it => it.type).Distinct().Count();
				parts.Add($"({c.x},{c.y}) {items.Count}格 {kinds}种:{top}");
			}
			return parts.Count == 0 ? "" : "各箱子:" + string.Join(";", parts) + "。同种占好几格的先合并(/stash 会自动叠),或者把杂物卖掉/放进新箱子(/place_station {\"item\":\"箱子\"})";
		}

		static int Free((int x, int y, int idx) c) =>
			Main.chest[c.idx].item.Take(ChestSlots).Count(it => it == null || it.IsAir);

		// ───── 11-28 鱼8:存满一个箱子接着找下一个 ─────
		// 这一趟开过(排过队)的箱子;BagRoom 的 reachOnly(只用够得着的,不走路);往外找过一次没有
		static readonly HashSet<(int x, int y)> _tried = new();
		static bool _reachOnly, _widened;
		static int _reopen, _widenedTo;
		// 12-03 第 7 条:WidenMax 200 → 400(家里箱子离出生点 332 格)
		const int MaxReopen = 2, WidenExtra = 80, WidenMax = 400;

		static int ChebDist(Player p, (int x, int y, int idx) c)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			return System.Math.Max(System.Math.Abs(c.x - cx), System.Math.Abs(c.y - cy));
		}

		// 家里的箱子:在 HomeStash.HomeTile 定的家(兴趣点「家」→ 城镇 NPC 最多的一片 → 世界出生点)左右 HomeChestCols、上下 HomeChestRows 以内。
		// 往外扩大半径时只认这些,野外的宝箱、地牢箱不往里塞。
		// 11-28 单人实测返工:以前用 ChestFinder 的锚点(出生点/床/有家的 NPC/晶塔)和 StashLedger,丛林晶塔旁的箱子 (5324,650)
		// 也被当成"家里的";重生点床、存过一次的海边箱子同理。现在只认家这一片
		const int HomeChestCols = 100, HomeChestRows = 60;
		static (int x, int y) HomeOf(Player p) => HomeStash.HomeTile(p, out _);
		static bool HomeChest((int x, int y, int idx) c, (int x, int y) home) =>
			System.Math.Abs(c.x - home.x) <= HomeChestCols && System.Math.Abs(c.y - home.y) <= HomeChestRows;

		// 队列空了再排一遍:先半径内这次没开过、看着有空位的;没有就把半径放大到 max(2×, +80)(最多 200)找家里的箱子。
		// 联机客户端没开过的箱子内容是空的(服务器开箱时才发),看着有 40 格空位,到了才知道满没满:到了满了就再排下一个。
		// 返回排进去几个
		static int Refill(Player p)
		{
			if (_taking || _reachOnly || p == null) return 0;
			int added = 0;
			foreach (var c in Nearby(p, _radius))
				if (!_tried.Contains((c.x, c.y)) && !_chests.Contains((c.x, c.y)) && Free(c) > 0) { _chests.Enqueue((c.x, c.y)); added++; }
			if (added > 0) { DiagLog.Write($"[stash] 排好的箱子都存完了,{_radius} 格内还有 {added} 个没开过、看着有空位的,接着存"); return added; }
			if (_widened) return 0;
			_widened = true;
			// 12-03 第 7 条(tb_stash 在出生点报 no_chest_nearby,家里箱子 (3198,438) 离出生点 332 格):以前最多放大到 200 格。
			// 现在一圈圈往外放(max(2×, +80) → 每次翻倍),直到那一圈里有家里有空位的箱子,最远 WidenMax=400 格,找到就走过去存
			var home = HomeOf(p);
			int wide = System.Math.Max(_radius * 2, _radius + WidenExtra);
			int used = _radius;
			while (used < WidenMax)
			{
				used = System.Math.Min(WidenMax, wide);
				foreach (var c in Nearby(p, used))
					if (!_tried.Contains((c.x, c.y)) && !_chests.Contains((c.x, c.y)) && Free(c) > 0 && HomeChest(c, home)) { _chests.Enqueue((c.x, c.y)); added++; }
				if (added > 0) break;
				wide = used * 2;
			}
			if (used <= _radius) return 0;
			_widenedTo = added > 0 ? used : 0;
			DiagLog.Write(added > 0 ? $"[stash] {_radius} 格内没有能存的箱子,放大到 {used} 格找到 {added} 个家里有空位的箱子,走过去存" : $"[stash] {_radius} 格内没有能存的箱子,放大到 {used} 格也没有家里有空位的箱子");
			return added;
		}

		// 【HomeStash 取宠物东西前估一下家里箱子还剩几格】(11-28 单人实测返工:家里 17 个箱子全满,还从宠物倒出 69 件,存不进去全留在背包)。
		// 和存箱同一套能去的箱子:半径内的 + 放大半径(Refill 那个)里家附近的,数客户端知道的空格。
		// 联机下没开过的箱子看着是全空的,会估多;同种东西叠进箱子里现有的堆不占新格,这里不算(估少),两头抵一点
		public static int ChestRoomNear(Player p, int radius)
		{
			if (p == null) return 0;
			int wide = System.Math.Min(WidenMax, System.Math.Max(radius * 2, radius + WidenExtra));
			var home = HomeOf(p);
			int n = 0;
			foreach (var c in Nearby(p, System.Math.Max(radius, wide)))
				if (ChebDist(p, c) <= radius || HomeChest(c, home)) n += Free(c);
			return n;
		}

		// 12-03 第 7 条:半径内一个箱子都没有时,先说最近的箱子(不管满不满、家里还是野外)在哪、离多远、家在哪,下一步怎么办
		static string NearestChestText(Player p)
		{
			if (p == null) return "";
			var home = HomeOf(p);
			var all = Nearby(p, 100000);
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			int homeDist = System.Math.Max(System.Math.Abs(home.x - cx), System.Math.Abs(home.y - cy));
			string mp = Main.netMode == NetmodeID.MultiplayerClient ? "(联机:没去过的地方的箱子这边不知道)" : "";
			if (all.Count == 0) return $"客户端知道的箱子一个都没有{mp};家在 ({home.x},{home.y}) 离你 {homeDist} 格,用 /home_stash 回家存。";
			var c = all[0];
			var h = all.FirstOrDefault(x => HomeChest(x, home));
			string s = $"最近的箱子在 ({c.x},{c.y}),离你 {ChebDist(p, c)} 格{(HomeChest(c, home) ? "(家里的)" : "(野外的)")}、空 {Free(c)} 格";
			if (!HomeChest(c, home) && HomeChest(h, home) && all.Any(x => HomeChest(x, home)))
				s += $";最近的家里箱子在 ({h.x},{h.y}),离你 {ChebDist(p, h)} 格、空 {Free(h)} 格";
			return s + $";家在 ({home.x},{home.y}) 离你 {homeDist} 格,远的用 /home_stash 回家存,或 radius 给大再发{mp}。";
		}

		// 存不下了给 agent 的说明:附近一共几个箱子、几个满的、这次开过几个,最近还有空位的箱子/空箱子在哪多远(不限距离,只看客户端知道的箱子)
		static string FullReport(Player p)
		{
			if (p == null) return "";
			var near = Nearby(p, _radius);
			int full = near.Count(c => Free(c) == 0);
			var all = Nearby(p, 100000);
			var free = all.Where(c => !_tried.Contains((c.x, c.y)) && Free(c) > 0).ToList();
			var empty = free.Where(c => Free(c) >= ChestSlots).ToList();
			var home = HomeOf(p);
			string Loc((int x, int y, int idx) c) => $"({c.x},{c.y}) 离你 {ChebDist(p, c)} 格{(HomeChest(c, home) ? "(家里的)" : "(野外的)")}";
			var sb = new StringBuilder($"{_radius} 格内 {near.Count} 个箱子,满的 {full} 个,这次开过 {_tried.Count} 个");
			if (free.Count > 0)
			{
				// 家里的优先报(野外的宝箱别往里塞),家里没有才报最近的野外箱子
				var f = free.FirstOrDefault(c => HomeChest(c, home));
				if (!HomeChest(f, home)) f = free[0];
				sb.Append($";最近还有空位的箱子在 {Loc(f)}、空 {Free(f)} 格,要用就 radius 给到 {ChebDist(p, f) + 5} 再发");
			}
			// empty 是 free 的子集:最近的空箱子和最近有空位的不是同一个才另报
			if (empty.Count > 0 && empty[0] != free[0]) sb.Append($";最近的空箱子在 {Loc(empty[0])}");
			if (free.Count == 0) sb.Append(";客户端知道的箱子里没有别的有空位的了,要放新箱子(/place_station {\"item\":\"箱子\"})或先清箱子(/chest_purge)");
			if (Main.netMode == NetmodeID.MultiplayerClient) sb.Append("(联机:没开过的箱子这边看着是空的,到了才知道满没满)");
			return sb.ToString();
		}

		// 能用的箱子,近的在前。上锁的、陷阱箱不碰
		static List<(int x, int y, int idx)> Nearby(Player p, int radius)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			var found = new List<(int x, int y, int idx)>();
			for (int i = 0; i < Main.chest.Length; i++)
			{
				var ch = Main.chest[i];
				if (ch == null || ch.item == null || !Predicates.InBounds(ch.x, ch.y)) continue;
				if (System.Math.Abs(ch.x - cx) > radius || System.Math.Abs(ch.y - cy) > radius) continue;
				if (!Main.tile[ch.x, ch.y].HasTile || !Main.tileContainer[Main.tile[ch.x, ch.y].TileType]) continue;
				if (Chest.IsLocked(ch.x, ch.y) || HttpServerSystem.IsFakeChestPublic(ch.x, ch.y)) continue;
				found.Add((ch.x, ch.y, i));
			}
			return found.OrderBy(c => (c.x - cx) * (c.x - cx) + (c.y - cy) * (c.y - cy)).ToList();
		}

		static IEnumerable<int> ToStore(Player p) => ToStore(p, _all, _keep, _only);

		// 只看背包 10~49 格,热键栏 0~9 永远不动(11-18 主播:快捷栏的东西不要挪位置)。
		// 例外:only 点名的(11-19 鱼 bug 3)快捷栏里的也存,见 Start
		static IEnumerable<int> ToStore(Player p, bool all, string[] keep, List<System.Func<Item, bool>> only = null)
		{
			bool named = only != null && only.Count > 0;
			for (int i = 0; i < InvEnd && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir) continue;
				if (named)
				{
					// 点名的才存:收藏的、钱币、keep 里写了的照样不动
					if (it.favorited || it.IsACoin || KeepListed(p, it, keep)) continue;
					if (only.Any(m => m(it))) yield return i;
					continue;
				}
				// 【快捷栏只收淘汰武器和过时召唤物】(12-05 主播:淘汰武器不再带在身上、过时的召唤物不带)。别的照旧不动(11-18 主播:快捷栏的东西不要挪位置)。
				// 收藏的、keep 写了的、手上拿着的、原版锁了快捷栏的不动;/inv_tidy {"hotbar":false} 关掉这条,见 InvTidy
				if (i < HotbarEnd)
				{
					if (it.favorited || KeepListed(p, it, keep) || !InvTidy.IncludeHotbar || p.hbLocked || i == p.selectedItem) continue;
					if (InvTidy.ObsoleteWeapon(p, i) || InvTidy.ObsoleteSummon(it)) yield return i;
					continue;
				}
				// 「更好的体验」的药水袋/旗帜盒:得在背包里才给无尽增益,存走了 buff 就没了(11-13)
				if (ImproveBags.IsContainer(it)) continue;
				// 【keep 里写了的一定不存】(11-18 联机第四天 bug:石平台、木平台、羽毛、精金锭写在 keep 里也被存走)。
				// 全存(all)、从宠物取出来要整格存的(ForceSlots)也不例外
				if (KeepListed(p, it, keep)) continue;
				// 【魂、钥匙、boss 召唤物留身上】(11-19 克 bug 9,见 KeepList.Category):默认规则、all、宠物里取出来的(ForceSlots)都不收,点名 only 才收
				// 12-05:过时的召唤物(肉后的肉前 boss 召唤物、打过且进了下一时代的)不留,存进箱子,见 InvTidy.ObsoleteSummon;事件召唤物永远留
				if (InvTidy.ObsoleteSummon(it)) { if (!it.favorited) yield return i; continue; }
				if (KeepList.Category(it) != null) continue;
				// 【四柱碎片/夜明矿/夜明锭留身上】(11-28 克1:日耀碎片×52 被存进箱子)。默认、all、宠物里取出来的都不收,点名 only 才收
				if (KeepList.IsLunarMaterial(it)) continue;
				// 【饥荒/天顶世界吃的留身上】(11-29):饿了要当场吃(Hunger),存进家里箱子人在外面就饿死。默认、all、宠物取出来的都不收,点名 only 才收
				if (Hunger.Applies && (Hunger.IsFood(it) || it.type == ItemID.Mushroom)) continue;
				// 11-27 day12 克 bug 17:宠物里取出来的虚空袋(以前能被存进宠物)、钥匙也留身上,不跟着整格存进家里箱子
				// 12-05:宠物里取出来的武器没淘汰就留身上(测试时最好的召唤杖蜘蛛法杖在小鲸鱼里,回家整格存进了箱子),淘汰的照存
				if (ForceSlots.Contains(i)) { if (!BodyOnly(it) && !WeaponStays(p, i)) yield return i; continue; }
				// 【刚合成出来的不收】(11-18 鱼报:炼好的钛金锭回家就被收进箱子,做盔甲时找不到)
				if (CraftCoordinator.RecentlyCrafted(it.type)) continue;
				// 【淘汰武器存走】(12-05 主播:角色身上带着很多以前淘汰的武器)。按武器优先表判,见 InvTidy.ObsoleteWeapon;
				// 收藏的、在用的、场地技能/穿墙/举盾的不算。默认规则和 all 都按这条
				if (InvTidy.ObsoleteWeapon(p, i)) { yield return i; continue; }
				// 全存:收藏的、虚空袋(得在背包里才用得上)、钱币以外都存。
				// 【在用的武器和它的弹药 all 也不收】(11-19 克 bug 9:/stash all 不写 keep 存走了火枪子弹、步枪,每次都得写一长串 keep):
				// 各伤害类型最强那把(自动战斗会把它换上热键栏)、最好的镐、热键栏武器和这些武器用的弹药,见 KeepList.InUseWeapon/InUseAmmo
				// 【all 也留战斗消耗品】(11-20 联机第六天 bug 19:/home_stash all 把强效治疗药水存进箱子,打花前身上 0 瓶):
				// 回血/回魔药水、鱼饵也不收(召唤物上面 Category 已经留了)。真要存它们用 only 点名
				if (all)
				{
					// 11-28 克1:本职业武器优先表前几名(KeepList.ClassTableWeapon)all 也不收
					if (!it.favorited && !BodyOnly(it) && !it.IsACoin && !KeepList.InUseWeapon(p, it) && !KeepList.InUseAmmo(p, it)
						&& !KeepList.ClassTableWeapon(p, it) && !AllKeeps(it)) yield return i;
					continue;
				}
				if (!Keep(p, i)) yield return i;
			}
		}

		// 【只有带在身上才有用的】(11-25 鱼 六.1 / 克:虚空袋被 tb_stash 存进家里箱子,/void_bag 只报 no_void_bag;暗影钥匙也被 all 存走,开暗影箱时找不到)。
		// 虚空袋(开/关两种)、暗影钥匙、金钥匙:all 也不存
		// 11-30 传奇档第 22 条:鲸尾结(Ai娘皮肤的钓鱼饵,不消耗)也是。它的 bait 在小鲸鱼被抱去开存钱罐时会变 0,"鱼饵留身上"那条认不出它
		public static bool BodyOnly(Item it) => it != null && !it.IsAir && it.type is ItemID.VoidLens or ItemID.ClosedVoidBag or ItemID.ShadowKey or ItemID.GoldenKey
			|| TailFish.IsKnot(it);

		// all 模式也留身上的战斗消耗品:回血药(healLife,含治疗药水/蘑菇这类能吃回血的)、回魔药、鱼饵
		public static bool AllKeeps(Item it) => it != null && !it.IsAir && (it.healLife > 0 || it.healMana > 0 || it.bait > 0);

		// only 点名(名字/id/类别名)→ 每个名字一个判定。名字先落到一种物品上(见 PickType,pool = 身上的东西);
		// 歧义的、全物品表里也认不出的记进 note,那个名字不存任何东西
		static string[] _onlyNames = System.Array.Empty<string>();
		static List<System.Func<Item, bool>> _only = new();

		static void ClearOnly() { _onlyNames = System.Array.Empty<string>(); _only = new(); }

		static List<System.Func<Item, bool>> OnlyMatchers(Player p, string[] names, out string note)
		{
			note = "";
			var list = new List<System.Func<Item, bool>>();
			if (names == null || names.Length == 0) return list;
			var pool = p.inventory.Take(58).Where(it => it != null && !it.IsAir).ToList();
			var bad = new List<string>();
			foreach (var n in names)
			{
				if (KeepList.CategoryToken(n) is { } tok) { list.Add(it => KeepList.CategoryMatch(p, it, tok)); continue; }
				int t = PickType(pool, n, out string why);
				if (t < 0) { bad.Add(why); list.Add(_ => false); continue; }
				if (t == 0) bad.Add($"{n} 认不出");
				list.Add(Matcher(pool, n));
			}
			note = string.Join(";", bad);
			return list;
		}

		// keep 名单拆开:逗号、中文逗号、顿号、分号、竖线、空格、换行都算分隔(11-18:鱼写"石平台、木平台、羽毛"顿号分开,整串当一个名字没对上)
		public static string[] SplitKeep(string keep) =>
			(keep ?? "").Split(new[] { ',', '，', '、', ';', '；', '|', ' ', '\n', '\r', '\t' }, System.StringSplitOptions.RemoveEmptyEntries)
				.Select(k => k.Trim()).Where(k => k.Length > 0).ToArray();

		// keep 名单里有这件:id 相等、显示名包含、内部名相等,哪个对上都算(留多了不怕,存错了才麻烦)。
		// 【类别名】(11-19 克 bug 9):souls/魂、keys/钥匙、summons/召唤物、ammo/弹药(在用武器的弹药),见 KeepList.CategoryToken
		public static bool KeepListed(Item it, string[] keep) => KeepListed(Main.LocalPlayer, it, keep);

		public static bool KeepListed(Player p, Item it, string[] keep) =>
			it != null && !it.IsAir && keep != null
			&& keep.Any(k => KeepList.CategoryToken(k) is { } tok ? KeepList.CategoryMatch(p, it, tok) : Matches(it, k));

		// keep 名单对上的背包物品种类(给"存箱前先卖"用,别把要留的卖了)
		static HashSet<int> KeepTypesIn(Player p, string[] keep)
		{
			var set = new HashSet<int>();
			if (keep == null || keep.Length == 0) return set;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (KeepListed(p, p.inventory[i], keep)) set.Add(p.inventory[i].type);
			return set;
		}

		// 【快速堆叠只堆该存的格】(11-18 联机第四天 bug:原版 QuickStackAllChests 只跳过收藏的和钱币,keep 名单、刚合成的锭、
		// 留身上的规则它都不看 —— 箱子里有石平台/钛金锭,背包里同种的就整堆被堆走了;日志里"存 0 格"但东西没了就是它)。
		// 原版对背包 10~49 格和开着的虚空袋只认 favorited:不该存的格临时标上收藏,堆完原样还回去(联机也是客户端先按 favorited 挑格再发给服务器)。
		// 返回临时标了几格
		// 【快速堆叠记实账】(11-20 主7:主播看到 tb_stash 没有原版"快速堆叠"那种东西飞进箱子的效果,以前的日志不管堆没堆都写一句"快速堆叠至附近的宝箱",
		// 不能当证据)。堆前记一份背包(10~49 格 + 开着的虚空袋)每种的数量,堆完比一遍,写真正堆走了什么;一件没堆走也说清楚
		static Dictionary<int, int> _qsBefore;
		static int _qsHeld;
		static uint _qsAt;
		const int QuickStackWaitTicks = 180, QuickStackAgainCells = 25;
		static Vector2 _qsPos;
		public static string LastQuickStack = "";

		// 12-05:这一趟要存的里面,哪些是按 InvTidy 存的(淘汰武器、过时召唤物),回包 tidy 和日志里写清楚
		public static string LastTidy = "";
		static void TidyNote(Player p)
		{
			var parts = new List<string>();
			foreach (int i in ToStore(p))
			{
				var it = p.inventory[i];
				if (InvTidy.ObsoleteSummon(it, out string sw)) parts.Add($"过时召唤物 {it.Name}×{it.stack}({sw})");
				else if (InvTidy.ObsoleteWeapon(p, i, out string ww)) parts.Add($"淘汰武器 {it.Name}({ww})");
			}
			if (parts.Count == 0) return;
			string s = string.Join(";", parts);
			LastTidy = LastTidy.Length > 0 ? LastTidy + ";" + s : s;
			DiagLog.Write("[stash] 背包整理要存:" + s);
		}

		static Dictionary<int, int> BagCounts(Player p)
		{
			var d = new Dictionary<int, int>();
			void Add(Item it) { if (it != null && !it.IsAir) d[it.type] = (d.TryGetValue(it.type, out int n) ? n : 0) + it.stack; }
			for (int i = HotbarEnd; i < InvEnd && i < p.inventory.Length; i++) Add(p.inventory[i]);
			if (p.useVoidBag() && p.bank4?.item != null) foreach (var it in p.bank4.item) Add(it);
			return d;
		}

		static void NoteQuickStack(Player p)
		{
			if (_qsBefore == null) return;
			var after = BagCounts(p);
			var moved = new List<string>();
			int total = 0;
			foreach (var (type, was) in _qsBefore)
			{
				int now = after.TryGetValue(type, out int n) ? n : 0;
				if (now < was) { moved.Add($"{Lang.GetItemNameValue(type)}×{was - now}"); total += was - now; }
			}
			bool stillLocked = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient && p.IsStackingItems();
			string here = moved.Count > 0 ? $"堆走 {moved.Count} 种 {total} 个:{string.Join("、", moved.Take(12))}{(moved.Count > 12 ? " 等" : "")}"
				: "一件没堆走(附近 37 格内的箱子里没有同种东西、满了,或箱子被别人开着/锁着)";
			LastQuickStack = LastQuickStack.Length > 0 ? LastQuickStack + ";又在这边:" + here : here;
			DiagLog.Write($"[stash] 快速堆叠至附近的宝箱:{here}(要留的 {_qsHeld} 格临时标收藏不让它堆"
				+ (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient ? $",联机等服务器回包 {(Main.GameUpdateCount - _qsAt)} 帧{(stillLocked ? ",还有格子没回包" : "")}" : "") + ")");
			_qsBefore = null;
		}

		static int QuickStackStorable(Player p)
		{
			var allow = new HashSet<int>(ToStore(p));
			var marked = new List<Item>();
			for (int i = HotbarEnd; i < InvEnd && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.favorited || allow.Contains(i)) continue;
				it.favorited = true;
				marked.Add(it);
			}
			if (p.useVoidBag())
				foreach (var it in p.bank4.item)
				{
					if (it == null || it.IsAir || it.favorited) continue;
					// 虚空袋里的:keep 写了的、刚合成的、魂/钥匙/召唤物(11-19 克 bug 9)不堆;点名 only 时没点到的一概不堆(11-19 鱼 bug 2)
					bool hold = _only.Count > 0 ? !_only.Any(m => m(it))
						: KeepListed(p, it, _keep) || CraftCoordinator.RecentlyCrafted(it.type) || KeepList.Category(it) != null && !InvTidy.ObsoleteSummon(it)
							|| KeepList.IsLunarMaterial(it);   // 11-28 克1:虚空袋里的四柱碎片/夜明锭也别被快速堆叠堆走
					if (!hold) continue;
					it.favorited = true;
					marked.Add(it);
				}
			try { p.QuickStackAllChests(); }
			finally { foreach (var it in marked) it.favorited = false; }
			return marked.Count;
		}

		// 这几格不管"留在身上"的规则一律存(HomeStash:从宠物里取出来的,要整格放进家里的箱子,药水、弹药也一样)。
		// keep 名单里写了的除外。用完由调用方清掉
		public static readonly HashSet<int> ForceSlots = new();

		// 按 /stash 的规则现在该存的格(PetBank 存进宠物用同一套)。
		// 11-18:以前这里会改掉 _keep(PetBank/AutoCoinBank 在存箱途中一调,存箱的 keep 名单就被清空),现在只用局部的
		// 11-19:魂、钥匙、召唤物也按这里留身上(PetBank deposit 不写 item 时把夜光钥匙存进小鲸鱼,克 bug 9)
		// 11-20 day6(鱼报):宝藏袋(boss 袋)不进宠物/虚空袋,留身上等 /open_bags 开(/pet_bank deposit 不写 item 时把袋子一起存了,要开时找不到)。
		// 点名 item/items 照存;回家存箱子(/stash、/home_stash)不走这里,袋子照旧能存进家里箱子
		public static IEnumerable<int> Storable(Player p, string keep) =>
			ToStore(p, false, SplitKeep(keep)).Where(i => !ItemID.Sets.BossBag[p.inventory[i].type]);

		// 背包整理开着时,这一格是没淘汰的武器(InvTidy):宠物里取出来的也留身上
		public static bool WeaponStays(Player p, int slot) =>
			InvTidy.On && InvTidy.WeaponsOn && slot >= 0 && slot < InvEnd && InvTidy.IsWeapon(p.inventory[slot]) && !InvTidy.ObsoleteWeapon(p, slot);

		// 回家存时从宠物取出来的这一格还要不要存进箱子(HomeStash 用):keep 写了的、魂/钥匙/召唤物(11-19 克 bug 9)留在背包
		public static bool StaysOnBody(Player p, Item it, string[] keep) =>
			it != null && !it.IsAir && (KeepListed(p, it, keep) || KeepList.Category(it) != null && !InvTidy.ObsoleteSummon(it) || KeepList.IsLunarMaterial(it));

		// 留在身上的。没列出来的都存:矿、锭、材料、家具、多余的工具和装备
		static bool Keep(Player p, int slot)
		{
			var it = p.inventory[slot];
			if (it.favorited) return true;
			if (BodyOnly(it)) return true;
			// 旗子归 BannerHang 挂起来
			if (it.createTile == TileID.Banners) return true;
			// 篝火/心灯/水晶球等放置类增益物:存钱罐(小鲸鱼)里还没有这一种就留身上,等 BuffStations 收进去(11-22)
			if (BuffStations.Is(it) && !BuffStations.Stocked(p, it.type)) return true;
			if (it.pick > 0) return it.pick >= Best(p, x => x.pick);
			if (it.axe > 0) return it.axe >= Best(p, x => x.axe);
			if (it.hammer > 0) return it.hammer >= Best(p, x => x.hammer);
			if (it.fishingPole > 0) return it.fishingPole >= Best(p, x => x.fishingPole);
			if (it.bait > 0 || ItemID.Sets.CatchingTool[it.type]) return true;
			// 武器:近战/远程/魔法/召唤各留最强的一把,挂 debuff 的(黄金雨)和穿墙的也留。
			// 以前只留伤害最高的一把,凤凰爆破枪(33)、黄金雨(30)比永夜刃(40)低,被存进箱子/宠物(11-05 直播 4.8,11-06 测试存档复现)
			// 【按每秒伤害比,不按面板】(11-13 联机直播:迷你鲨面板 6、射速 8 帧,比面板 11 的弓强得多,却被当成弱武器存进箱子,
			// 背包还空着 28 格)。DPS ≈ 面板 × 60 / useTime
			// 【武器优先表里登记的也留】(11-28 克1:法表第 2、3 名被快捷栏挤回背包后,按这条只留每秒伤害最高的一把,利刃台风/泡泡枪/夜光被存走),
			// 见 KeepList.ClassTableWeapon
			// 12-05:背包整理开着时武器只看 InvTidy(淘汰的上面 ToStore 已经存了,剩下的都留),和 /inv_tidy 报的一致。
			// 以前这条"每类只留每秒伤害最高的一把"把盾也算进近战,测试时武士刀被当弱的存走了
			if (InvTidy.On && InvTidy.WeaponsOn && InvTidy.IsWeapon(it)) return !InvTidy.ObsoleteWeapon(p, slot);
			if (it.damage > 0 && it.ammo == 0)
				return Combat.ThroughWall(it) || DebuffWeapon.Applies(it) || KeepList.ClassTableWeapon(p, it)
					|| Dps(p, it) >= Best(p, x => x.DamageType == it.DamageType && x.ammo == 0 && x.damage > 0 ? Dps(p, x) : 0);
			if (it.type == Terraria.ModLoader.ModContent.ItemType<WorldMirror>()) return true;
			if (it.ammo > 0 || it.healLife > 0 || it.healMana > 0 || it.potion || it.buffType > 0) return true;
			if (it.mountType >= 0 || Main.projHook[it.shoot]) return true;
			if (ItemID.Sets.Torches[it.type] || ItemID.Sets.SortingPriorityBossSpawns[it.type] >= 0) return true;
			// 召唤 boss 的材料(肥鱼 11-13:晶状体被存进箱子,要做可疑眼球时身上没有)。卖东西那边也不动它们
			if (it.type is ItemID.Lens or ItemID.RottenChunk or ItemID.Vertebrae or ItemID.VilePowder or ItemID.ViciousPowder
				or ItemID.ViciousMushroom or ItemID.VileMushroom) return true;
			if (it.type is ItemID.RecallPotion or ItemID.MagicMirror or ItemID.IceMirror or ItemID.CellPhone
				or ItemID.LifeCrystal or ItemID.ManaCrystal or ItemID.LifeFruit
				or ItemID.GoldenKey or ItemID.ShadowKey
				or ItemID.StickyBomb or ItemID.Bomb or ItemID.Dynamite or ItemID.Rope or ItemID.RopeCoil
				// 寻路垫路只用土块和石块(NavMaterials.SolidItems)
				or ItemID.DirtBlock or ItemID.StoneBlock)
				return true;
			// 盖房哪种木头都用得上,乌木存进箱子的话 tb_build_house 就报缺木材
			if (CraftCoordinator.IsWood(it.type)) return true;
			return it.createTile >= 0 && TileID.Sets.Platforms[it.createTile];
		}

		// 用弹药的加上背包里最好的那种弹药(11-15 大肥鱼:迷你鲨面板 6、8 帧一发,火枪面板 31、36 帧一发,
		// 只比面板火枪 51 > 迷你鲨 45,迷你鲨被存走;带上火枪子弹 7 是 97 对 63)
		internal static int Dps(Player p, Item it)
		{
			int d = it.damage;
			if (it.useAmmo > 0)
			{
				int ammo = 0;
				for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				{
					var a = p.inventory[i];
					if (a != null && !a.IsAir && a.ammo == it.useAmmo) ammo = System.Math.Max(ammo, a.damage);
				}
				d += ammo;
			}
			return d * 60 / System.Math.Max(1, it.useTime);
		}

		static int Best(Player p, System.Func<Item, int> value)
		{
			int best = 0;
			for (int i = 0; i < InvEnd && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir) best = System.Math.Max(best, value(p.inventory[i]));
			return best;
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"stored\":").Append(_stored)
			  .Append(",\"quick_stack\":\"").Append(HttpServerSystem.JsonEscPublic(LastQuickStack)).Append('"')
			  .Append(",\"tidy\":\"").Append(HttpServerSystem.JsonEscPublic(LastTidy)).Append('"')
			  .Append(",\"taken\":").Append(_taken)
			  .Append(",\"chests\":").Append(_used)
			  // 11-28 鱼8:这一趟排过队/开过的箱子数,往外放大过半径没有
			  .Append(",\"chests_tried\":").Append(_tried.Count)
			  .Append(",\"widened\":").Append(_widened ? "true" : "false")
			  .Append(",\"widened_to\":").Append(_widenedTo)
			  .Append(",\"free\":").Append(ThrowItems.FreeSlots())
			  // 11-30 bug 3:在取还是在存;取箱要几个(0 = 全取);去箱子的寻路被谁换过
			  .Append(",\"taking\":").Append(_taking ? "true" : "false")
			  .Append(",\"want_count\":").Append(_taking && _count != int.MaxValue ? _count : 0)
			  .Append(",\"bag_full\":").Append(_takeFull ? "true" : "false")
			  .Append(",\"nav_note\":\"").Append(HttpServerSystem.JsonEscPublic(_navHijack)).Append('"')
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"')
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"sell_first\":\"").Append(HttpServerSystem.JsonEscPublic(_sellNote)).Append('"')
			  // 点名只存的那几样(11-19 鱼 bug 2),没给是 []
			  .Append(",\"only\":[").Append(string.Join(",", _onlyNames.Select(k => "\"" + HttpServerSystem.JsonEscPublic(k) + "\""))).Append(']')
			  .Append(",\"moved\":{");
			sb.Append(string.Join(",", _moved.Select(kv => "\"" + HttpServerSystem.JsonEscPublic(kv.Key) + "\":" + kv.Value)));
			return sb.Append("}}").ToString();
		}

		// 附近箱子里都有什么。只读,不走路
		public static string ListJson(int radius)
		{
			var p = Main.LocalPlayer;
			if (p == null) return "{\"chests\":[]}";
			var parts = Nearby(p, radius).Select(c =>
			{
				var totals = new Dictionary<string, int>();
				foreach (var it in Main.chest[c.idx].item.Take(ChestSlots))
					if (it != null && !it.IsAir) totals[it.Name] = totals.GetValueOrDefault(it.Name) + it.stack;
				string items = string.Join(",", totals.Select(kv => "\"" + HttpServerSystem.JsonEscPublic(kv.Key) + "\":" + kv.Value));
				return $"{{\"x\":{c.x},\"y\":{c.y},\"free\":{Free(c)},\"items\":{{{items}}}}}";
			});
			return "{\"chests\":[" + string.Join(",", parts) + "]}";
		}
	}
}
