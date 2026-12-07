using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 语义放置:调用方只说「放什么、放哪格」。用哪个快捷栏格、何时按、按多久、怎么算放上了,都是身体的事,
	// 不该让调用方填(以前让它自己拿 /act 原语拼,每个要猜的字段都能猜错,20 根绳漏了 19 根)。
	// 原语层还在,当这一层覆盖不到时的后门。
	//
	//   {"item":"绳","at":[0,-1]}                         相对原点格(人自己那格)放一格
	//   {"item":"木平台","at":[0,1],"n":8,"step":[1,0]}    往右连放 8 格
	//
	// 回包只报看到的事实:放了几格、停在哪、停下时观察到的原因(不是预测)。物品按名字或 id 找,调用方不碰槽号。
	public static class PlaceAction
	{
		public struct Cell { public int Wx, Wy; }

		const int BagSlots = 58;      // 快捷栏 0..9 + 背包 + 钱币/弹药格
		const int HotbarSlots = 10;

		// ── 这一趟的计划和进度 ──
		static readonly List<Cell> _plan = new();
		static int _cursor;
		static int _useSlot = -1;
		static string _asked = "";
		static bool _busy;

		// 每格结局分开记:"我们放上的"和"本来就在"是两回事,揉成一个数调用方会按错的那个行动;
		// 逐格坐标还能让人看出瞄错了格,这是任何汇总数都给不了的
		readonly struct CellNote
		{
			public readonly int X, Y, Type;
			public readonly string Result;
			public CellNote(int x, int y, string result, int type) { X = x; Y = y; Result = result; Type = type; }
		}
		static readonly List<CellNote> _notes = new();
		static int _nPlaced, _nAlready, _nFailed;

		// 停下那一格的现场。in_reach 记的是停下那一刻(11-23 克 bug 5:以前读状态时现算,人早走回来了,
		// 回包一边 out_of_reach 一边 in_reach:true);现在的另报 in_reach_now
		static (int x, int y) _stop = (-1, -1);
		static bool _stopReach;
		static string _stopDist = "null";

		public static bool IsRunning => _busy;
		public static string Outcome = "idle";   // idle running done partial blocked no_item stopped
		public static string Reason = "";
		// 11-18 联机第四天:停下那格为什么放不下(谁占着、缺哪格支撑、附近哪能放),取自 ItemUseCoordinator.Detail
		public static string Detail = "";
		public static int PlacedCount => _nPlaced;

		static bool Real(Item it) => it != null && !it.IsAir;

		// ───────── 找物品 ─────────

		// 所有动作共用的物品解析。spec 是数字就按 id(稳定、不受语言和别名影响),否则按显示名(LLM 说的是名字)
		public static int ResolveSlot(string spec)
		{
			if (spec is null or "") return -1;
			StashMouseItem();
			bool byId = int.TryParse(spec, out int id);
			return byId ? FindSlotById(id) : FindSlotByName(spec);
		}

		// 鼠标上拎着的那叠不在 inventory 里,查槽查不到 → 明明有却报 no_item。上次放置/合成结束后东西常悬在手上。
		// 所有放置都过 ResolveSlot,收在这一处就够。能并就并、不然找空位,收不下就留在手上
		// (1.4.5.4 原版有更贴切的 ReturnItemFromSlot,tModLoader 没这个预设)
		public static void StashMouseItem()
		{
			Player me = Main.LocalPlayer;
			Item held = Main.mouseItem;
			if (me is null || !Real(held)) return;
			Item rest = me.GetItem(Main.myPlayer, held, GetItemSettings.InventoryEntityToPlayerInventorySettings);
			Main.mouseItem = rest ?? new Item();
			int left = Main.mouseItem.IsAir ? 0 : Main.mouseItem.stack;
			DiagLog.Write($"[place] 手上拎着的 {held.Name} 收回背包,手上还剩 {left}");
		}

		// 能放 = 造砖或造墙。墙的 createTile 是 -1,只看 createTile 会把墙全藏起来(木墙 95 块照报 no_item)
		static bool MakesSomething(Item it) => it.createTile >= 0 || it.createWall >= 0;

		static int FirstBagSlot(Player p, Func<Item, bool> match)
		{
			int n = Math.Min(BagSlots, p.inventory.Length);
			for (int s = 0; s < n; s++)
				if (Real(p.inventory[s]) && match(p.inventory[s])) return s;
			return -1;
		}

		// 按名字找(快捷栏和背包都找,ItemUseCoordinator 自己会把背包格换上来):先全名相等,再互相包含。
		// -1 = 真没有,调用方能据此说"我没有绳",不是内部错误
		public static int FindSlotByName(string name)
		{
			Player p = Main.LocalPlayer;
			if (p == null || string.IsNullOrEmpty(name)) return -1;
			int hit = FirstBagSlot(p, it => it.Name == name && MakesSomething(it));
			if (hit < 0)
				hit = FirstBagSlot(p, it => MakesSomething(it) && (it.Name.Contains(name) || name.Contains(it.Name)));
			return hit;
		}

		// 按物品 id(item.type)找,不认别名、不管语言
		public static int FindSlotById(int id)
		{
			Player p = Main.LocalPlayer;
			if (p == null || id < 0) return -1;
			return FirstBagSlot(p, it => it.type == id);
		}

		// ───────── 快捷栏安家 ─────────

		// 一件东西要连用很多次时,在快捷栏给它安个固定的家,之后每次都用这一格,不再来回换
		// (每用一次换一次,几次换槽会打架,背包槽号也会过期)。找不到返回 -1
		public static int HomeInHotbar(string spec)
		{
			Player p = Main.LocalPlayer;
			return p == null ? -1 : HomeSlot(ResolveSlot(spec));
		}

		// force=false(11-27 场地技能):快捷栏 10 格全是要留的就不硬挤,返回 -1 让调用方换办法
		public static int HomeSlot(int slot, bool force = true)
		{
			if (slot < 0) return -1;
			if (slot < HotbarSlots) return slot;
			Player p = Main.LocalPlayer;
			int dst = FreeHotbarSlot(p, p.inventory[slot], force);
			if (dst >= 0) (p.inventory[dst], p.inventory[slot]) = (p.inventory[slot], p.inventory[dst]);
			return dst;
		}

		// 背包里的东西换上快捷栏时占哪一格。武器和工具不能随便挤:战斗、挖掘只看快捷栏,
		// 0 号的剑被挤走人就空手挨打,还不会自己恢复(1101_024114 tick 34783 起)
		public static int FreeHotbarSlot(Player p, Item incoming = null, bool force = true)
		{
			int victim = ChooseVictim(p, incoming, force);
			// 11-27 克:被挤回背包的是本职业表里的武器 → 叫武器优先表下次闲下来/打架时重查快捷栏
			// (以前只在捡到本职业武器时才查,被别的活挤走的前几名一直回不来)
			if (victim is >= 0 and < HotbarSlots && Real(p.inventory[victim]) && WeaponPriority.OnClass(p, p.inventory[victim]))
				WeaponPriority.MarkPending();
			return victim;
		}

		// 从右往左第一格满足条件的
		static int RightmostWhere(Func<int, bool> ok)
		{
			for (int i = HotbarSlots - 1; i >= 0; i--)
				if (ok(i)) return i;
			return -1;
		}

		// 让位顺序,一条不行再看下一条:
		//   空格 → 同类里更弱的那件 → 杂物 → 有同类更强替身的 → 不是最好工具的普通东西 → (force) 最不重要的
		static int ChooseVictim(Player p, Item incoming, bool force)
		{
			Item[] bar = p.inventory;
			for (int i = 0; i < HotbarSlots; i++)
				if (!Real(bar[i])) return i;

			// 【同类换掉更弱的】:新镐顶旧镐、新武器顶同类最弱的。以前快捷栏只剩第 9 格是杂物,镐、方块、雷管、武器
			// 全往那格挤,互相踢回背包:1103 地狱铺桥每格 wrong_item;打肉山雷管和村正抢第 9 格,一根没扔出去
			if (Real(incoming))
			{
				int weak = Weaker(p, incoming);
				if (weak >= 0) return weak;
			}

			int pick = RightmostWhere(i => IsClutter(bar[i]));
			// 杂物格全是要留的(魔镜、钩爪、坐骑……):挤"快捷栏里有同类更强替身"的那件
			if (pick < 0) pick = RightmostWhere(i => Dominated(p, i));
			// 11-27 集成(新问题 3):身上最好的镐/斧/锤也不挤(新召唤杖曾把唯一的斧钻挤回背包,寻路挖路、采集都要它)
			if (pick < 0) pick = RightmostWhere(i => !KeepInHotbar(bar[i]) && !Special(bar[i]) && BestToolKind(p, bar[i]) == null);
			if (pick >= 0) return pick;

			// 全是要留的:不硬挤就到此为止(场地技能这类"用不上就换下一把"的)
			return force ? LeastImportant(p, incoming) : -1;
		}

		// 伤害、镐斧锤都没有,也不是回城/钩爪/坐骑/收藏
		static bool IsClutter(Item it) => it.damage <= 0 && it.pick <= 0 && it.axe <= 0 && it.hammer <= 0 && !KeepInHotbar(it);

		// 全是要留的东西时挤"最不重要"的那格(分最低;一样低挤靠右的),日志写清挤了谁、各格什么分
		static int LeastImportant(Player p, Item incoming)
		{
			var ranked = Enumerable.Range(0, HotbarSlots)
				.Select(i => (slot: i, rank: Rank(p, p.inventory[i])))
				.ToList();
			var loser = ranked.OrderBy(r => r.rank.score).ThenByDescending(r => r.slot).First();
			string table = string.Join(" ", ranked.OrderByDescending(r => r.slot)
				.Select(r => $"{r.slot}:{p.inventory[r.slot]?.Name}({r.rank.tag} {r.rank.score})"));
			DiagLog.Write($"[hotbar] 快捷栏 10 格都是要留的,为 {incoming?.Name ?? "新东西"} 让出第 {loser.slot} 格 {p.inventory[loser.slot]?.Name}(分最低)。各格:{table}");
			return loser.slot;
		}

		// 11-27 集成:快捷栏全是要留的时谁先让(分越低越先挤)。收藏的(主播/agent 手标)不挤;
		// 最好的镐(寻路挖路、采集)、回城、钩爪排最后
		static (int score, string tag) Rank(Player p, Item it)
		{
			if (!Real(it)) return (-1, "空");
			if (it.favorited) return (100, "收藏");
			string tool = BestToolKind(p, it);
			if (tool == "镐") return (90, "最好的镐");
			if (SellPolicy.IsTravel(it)) return (80, "回城");
			if (IsHook(it)) return (75, "钩爪");
			if (SpecialUse(it)) return (60, "专用武器");
			if (WeaponPriority.TopOwned(p, it)) return (50, "职业前几名");
			if (tool == "斧") return (45, "最好的斧");
			if (it.mountType >= 0) return (40, "坐骑");
			if (tool == "锤") return (30, "最好的锤");
			return (10, "其他");
		}

		static bool IsTool(Item it) => it.pick > 0 || it.axe > 0 || it.hammer > 0;
		static bool IsHook(Item it) => it.shoot > 0 && it.shoot < Main.projHook.Length && Main.projHook[it.shoot];

		// 11-27 集成:这件是不是身上(快捷栏+背包)镐力/斧力/锤力最高的,是就返回"镐"/"斧"/"锤"
		static string BestToolKind(Player p, Item it)
		{
			if (p == null || !Real(it) || !IsTool(it)) return null;
			int topPick = 0, topAxe = 0, topHammer = 0;
			int n = Math.Min(BagSlots, p.inventory.Length);
			for (int s = 0; s < n; s++)
			{
				Item o = p.inventory[s];
				if (!Real(o)) continue;
				topPick = Math.Max(topPick, o.pick);
				topAxe = Math.Max(topAxe, o.axe);
				topHammer = Math.Max(topHammer, o.hammer);
			}
			if (it.pick > 0 && it.pick >= topPick) return "镐";
			if (it.axe > 0 && it.axe >= topAxe) return "斧";
			if (it.hammer > 0 && it.hammer >= topHammer) return "锤";
			return null;
		}

		// 快捷栏第 slot 格有没有"同类更强"的替身:工具要镐力、斧力、锤力样样不低(钻头这种两样都得被盖住),
		// 普通武器看同伤害类型谁伤害高
		static bool Dominated(Player p, int slot)
		{
			Item mine = p.inventory[slot];
			if (!Real(mine) || Special(mine)) return false;
			for (int j = 0; j < HotbarSlots; j++)
			{
				if (j == slot) continue;
				Item other = p.inventory[j];
				if (!Real(other)) continue;
				bool coversTool = IsTool(mine) && other.pick >= mine.pick && other.axe >= mine.axe && other.hammer >= mine.hammer;
				if (coversTool || Outguns(other, mine)) return true;
			}
			return false;
		}

		// 同伤害类型的普通武器里 a 比 b 伤害高(a 是专门用途的不拿来比)
		static bool Outguns(Item a, Item b) =>
			IsWeapon(b) && IsWeapon(a) && !SpecialUse(a) && a.DamageType == b.DamageType && a.damage > b.damage;

		// 专门用途的:召唤杖、哨兵杖、挂 debuff 的(黄金雨)、雨云魔杖,还有举盾专用的地狱烙印/中士联盾(11-20,12-05)。
		// 不按伤害和别的武器比,也不被别的武器挤掉
		static bool SpecialUse(Item it) =>
			SummonUse.IsSummonTool(it) || DebuffWeapon.Applies(it) || it != null && ShieldParry.IsShieldItem(it.type);

		// 11-27 克:职业武器优先表里身上排前几名的(TopOwned)也不被挤(毒气瓶排第 1 还被新捡的致命球法杖当"同类更弱"挤回背包)。
		// 只管"能不能被挤";比谁强(Outguns 里的 a)仍用 SpecialUse,前几名照样能比下同类更弱的
		static bool Special(Item it) => SpecialUse(it) || WeaponPriority.TopOwned(Main.LocalPlayer, it);

		// 快捷栏里不算杂物的:回城物品(和"一律不卖"同一张表)、钩爪、坐骑召唤物、收藏的
		// (11-19 第一节 #21:雨云魔杖换上快捷栏,把 0 号的魔镜当杂物挤走,/recall 和远路回城用不了)
		static bool KeepInHotbar(Item it) =>
			Real(it) && (it.favorited || SellPolicy.IsTravel(it) || it.mountType >= 0 || IsHook(it));

		// 快捷栏里和 incoming 同一类、比它弱的那格,没有返回 -1。
		// 工具按镐力/斧力/锤力比;召唤杖只和召唤杖比、哨兵杖只和哨兵杖比;普通武器只和同伤害类型、非专门用途的比。
		// 方块、平台、雷管这类消耗品不算武器,永远不会被武器挤掉
		// (11-19 联机第五天 克 bug 16:撒旦军队放哨兵时新买的闪电光环手杖把第 3 格的刃杖当"伤害最低的武器"挤到背包 35 格)
		static int Weaker(Player p, Item incoming)
		{
			Func<Item, int> power = StrengthScale(incoming);
			if (power == null) return -1;
			int victim = -1, floor = power(incoming);
			for (int i = 0; i < HotbarSlots; i++)
			{
				Item it = p.inventory[i];
				int v = Real(it) ? power(it) : 0;
				if (v <= 0 || v >= floor) continue;
				floor = v;
				victim = i;
			}
			return victim;
		}

		// incoming 属于哪一类、这一类拿什么数比强弱;不属于任何可比的类返回 null
		static Func<Item, int> StrengthScale(Item incoming)
		{
			if (incoming.pick > 0) return it => it.pick;
			if (incoming.axe > 0) return it => it.axe;
			if (incoming.hammer > 0) return it => it.hammer;
			if (SummonUse.IsMinionStaff(incoming)) return it => SummonUse.IsMinionStaff(it) ? it.damage : 0;
			if (SummonUse.IsSentryStaff(incoming)) return it => SummonUse.IsSentryStaff(it) ? it.damage : 0;
			if (!IsWeapon(incoming)) return null;
			return it => IsWeapon(it) && !Special(it) && it.DamageType == incoming.DamageType ? it.damage : 0;
		}

		static bool IsWeapon(Item it) =>
			it.damage > 0 && !it.consumable && it.ammo == 0 && !IsTool(it);

		// ───────── 放置流程 ─────────

		// 从 (dx,dy) 起放 n 格,每格挪 step。absolute=true 时 (dx,dy) 就是世界格:
		// 让调用方把已知的格子换算成相对移动原点的偏移,等于交给它一道会算错的减法
		public static bool Start(string itemName, int dx, int dy, int n, int stepDx, int stepDy, bool absolute, out string why)
		{
			why = "";
			Player p = Main.LocalPlayer;
			if (p == null) { why = "no_player"; return false; }

			// 只在开头安一次家,整串都用这一格
			_useSlot = HomeInHotbar(itemName);
			if (_useSlot < 0)
			{
				why = Outcome = "no_item";
				Reason = itemName;
				return false;
			}
			if (Dd2.BlockSecondStand(p.inventory[_useSlot].createTile, out why))
			{
				Outcome = "blocked";
				Reason = why;
				return false;
			}

			var (ox, oy) = absolute ? (0, 0) : (ActExecutor.OriginCx(p), ActExecutor.OriginCy(p));
			int count = Math.Max(n, 1);
			_plan.Clear();
			for (int k = 0; k < count; k++)
				_plan.Add(new Cell { Wx = ox + dx + k * stepDx, Wy = oy + dy + k * stepDy });

			_cursor = 0;
			_nPlaced = _nAlready = _nFailed = 0;
			_notes.Clear();
			_asked = itemName;
			_stop = (-1, -1);
			_stopReach = false;
			_stopDist = "null";
			_busy = true;
			Outcome = "running";
			Reason = Detail = "";
			DiagLog.Write($"[place] {itemName} 槽{_useSlot} 共{count}格 起点({ox + dx},{oy + dy}) 步长({stepDx},{stepDy})");
			Advance();
			return true;
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			_busy = false;
			ItemUseCoordinator.Stop();
		}

		// 手上这件造的是哪种砖 = 这一趟"放上了"指的是什么
		static int MadeTile()
		{
			Player p = Main.LocalPlayer;
			Item it = p != null ? SlotItem(p) : null;
			return Real(it) ? it.createTile : -1;
		}

		// 这格的砖种;空格或界外 -1
		static int TileTypeAt(int col, int row)
		{
			if (!Inside(col, row)) return -1;
			Tile cell = Main.tile[col, row];
			return cell.HasTile ? cell.TileType : -1;
		}

		// 不管有没有砖,只看这格记的砖种(界外 -1);逐格记录沿用这个口径
		static int RawTypeAt(int col, int row) => Inside(col, row) ? Main.tile[col, row].TileType : -1;

		// 从 _cursor 起找下一格去挥。只有格子里【已经是这件造的那种砖】才算没事可做直接跳过;
		// 草、藤、装饰这些别的东西不拦着,照挥,原版允许的放置不能被我们自己拒掉,挥完让地图说结果
		static void Advance()
		{
			int want = MadeTile();
			while (_cursor < _plan.Count)
			{
				Cell c = _plan[_cursor];
				int there = TileTypeAt(c.Wx, c.Wy);
				if (want < 0 || there != want)
				{
					ItemUseCoordinator.Start(new ItemUseRequest
					{ TargetWx = c.Wx, TargetWy = c.Wy, Slot = _useSlot, DurationTicks = 0, Strict = false });
					return;
				}
				_notes.Add(new CellNote(c.Wx, c.Wy, "already_there", there));
				_nAlready++;
				_cursor++;
			}
			// 全部格子都过完。只有每格都是我们放上的才叫 done,其余一律 partial,一眼不会被当成成功
			Outcome = _nPlaced == _plan.Count ? "done" : "partial";
			_busy = false;
		}

		// 一次一格,每格以地图事实收尾(砖出现了,或者观察到的没出现的原因)。
		// 放不上的格让整串停下并报在哪:跳过去接着放,盖出来的就和要的不一样了,而且没人知道
		public static void Tick()
		{
			if (!_busy || ItemUseCoordinator.IsActive) return;

			Cell c = _plan[_cursor];
			string got = ItemUseCoordinator.Outcome;
			if (got == "placed" || got == "already_there")
			{
				_notes.Add(new CellNote(c.Wx, c.Wy, got, RawTypeAt(c.Wx, c.Wy)));
				if (got == "placed") _nPlaced++; else _nAlready++;
				_cursor++;
				Advance();
				return;
			}

			Player me = Main.LocalPlayer;
			Item tool = me != null ? SlotItem(me) : null;
			_stop = (c.Wx, c.Wy);
			_stopReach = me != null && Reach.CanPlaceWith(me, c.Wx, c.Wy, tool);
			_stopDist = me != null ? Reach.PlaceDistJson(me, c.Wx, c.Wy, tool) : "null";
			Reason = ItemUseCoordinator.Reason.Length != 0 ? ItemUseCoordinator.Reason : got;
			Detail = ItemUseCoordinator.Detail ?? "";
			_notes.Add(new CellNote(c.Wx, c.Wy, Reason, -1));
			_nFailed++;
			Outcome = "blocked";
			_busy = false;
			DiagLog.Write($"[place] 停在({c.Wx},{c.Wy}) 已放{_nPlaced} 原本就有{_nAlready} —— {Reason}" + (Detail.Length > 0 ? " | " + Detail : ""));
		}

		static string Bool(bool b) => b ? "true" : "false";

		public static string StatusJson()
		{
			Player p = Main.LocalPlayer;
			var j = new StringBuilder(256);
			j.Append("{\"outcome\":\"").Append(Outcome)
			 .Append("\",\"running\":").Append(Bool(_busy))
			 .Append(",\"item\":\"").Append(Esc(_asked)).Append('"');
			// 11-30 传奇档第 6 条:实际拿去放的是哪件(item 是调用方给的名字,按"包含"匹配可能对上别的东西)
			Item used = p != null ? SlotItem(p) : null;
			if (Real(used))
				j.Append(",\"item_name\":\"").Append(Esc(used.Name)).Append("\",\"item_id\":").Append(used.type);
			j.Append(",\"placed\":").Append(_nPlaced)
			 .Append(",\"already_there\":").Append(_nAlready)
			 .Append(",\"failed\":").Append(_nFailed)
			 .Append(",\"wanted\":").Append(_plan.Count)
			 .Append(",\"reason\":\"").Append(Esc(Reason))
			 .Append("\",\"detail\":\"").Append(Esc(Detail)).Append('"');
			// 碰过的每一格和那里实际发生了什么:瞄错坐标只有这样才看得出来
			j.Append(",\"cells\":[");
			j.AppendJoin(',', _notes.Select(n =>
				$"{{\"at\":[{n.X},{n.Y}],\"result\":\"{Esc(n.Result)}\"" + (n.Type >= 0 ? $",\"type\":{n.Type}" : "") + "}"));
			j.Append(']');
			if (_stop.x >= 0)
			{
				j.Append(",\"stopped_at\":[").Append(_stop.x).Append(',').Append(_stop.y).Append(']');
				if (Inside(_stop.x, _stop.y))
				{
					Tile t = Main.tile[_stop.x, _stop.y];
					Item tool = p != null ? SlotItem(p) : null;
					j.Append(",\"stopped_cell\":{\"has_tile\":").Append(Bool(t.HasTile))
					 .Append(",\"type\":").Append(t.HasTile ? t.TileType : -1)
					 .Append(",\"in_reach\":").Append(Bool(_stopReach))
					 .Append(",\"in_reach_now\":").Append(Bool(p != null && Reach.CanPlaceWith(p, _stop.x, _stop.y, tool)))
					 .Append(",\"dist\":").Append(_stopDist)
					 .Append(",\"dist_now\":").Append(p != null ? Reach.PlaceDistJson(p, _stop.x, _stop.y, tool) : "null")
					 .Append('}');
				}
			}
			if (p != null) j.Append($",\"origin\":[{ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}]");
			return j.Append('}').ToString();
		}

		static Item SlotItem(Player p) => _useSlot >= 0 && _useSlot < p.inventory.Length ? p.inventory[_useSlot] : null;

		static bool Inside(int col, int row) => (uint)col < (uint)Main.maxTilesX && (uint)row < (uint)Main.maxTilesY;

		static string Esc(string s) => s is null or "" ? "" : s.Replace(@"\", @"\\").Replace("\"", "\\\"");
	}
}
