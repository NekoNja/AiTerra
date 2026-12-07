using System;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 卡住自救,全项目只此一份,而且会递归。
	//
	// 原来每个原语失败前各想各的办法(或者不想),同一种阻挡在这个原语里会挖开、在那个里直接失败。
	// 把 17 个动作类的失败原因归拢下来只剩几类(见 BlockKind),它们互相递归:
	//   缺椅子 → 合椅子 → 缺工作台(够不着/没有)+ 缺木头 → 砍树 → 缺斧头 → 合斧头 …
	//
	// 用法:原语卡住时调 Handle(who, blocker) 而不是直接收工。返回 true = 这里接手了,
	// 原语这一轮别往下走、下一轮重试;false = 真没办法,失败时 FailChain 带着整条链上报。
	public static class Unstick
	{
		public const int HopelessAt = 3;   // 同一个坎救这么多次还在 = 真无解
		public const int MaxDepth = 8;     // 递归深度上限,到底了还没解决就认输

		sealed class Frame
		{
			public readonly string Who;
			public readonly Blocker B;
			public int Tries = 1;
			public Frame(string who, Blocker b) { Who = who; B = b; }
			public bool Is(string who, Blocker b)
				=> Who == who && B.Kind == b.Kind && B.Wx == b.Wx && B.Wy == b.Wy && B.ItemId == b.ItemId;
			public override string ToString() => $"{Who}:{B}";
		}

		// 求救栈:底下是最早来求救的原语,上面是为了救它又递归出来的子问题
		static readonly List<Frame> _chain = new List<Frame>();

		// 这一刻还在调用栈上、正被 Solve 着的坎(12-05):解它的路上又绕回它自己 = 环,当场认输。
		// 以前只有【上一个解法没在跑】时才给重试记次数,在跑时(Working())同一个坎绕回来就再 Solve 一遍,
		// GetItem → Gather → GatherTile → Ask(同一把工具) → GetItem … 一直递归到栈溢出,进程直接没了、不留崩溃日志
		static readonly List<Frame> _solving = new List<Frame>();

		// 失败时的整条链,给日志和上报用
		public static string FailChain = "";
		// 最近一次派出去的解法(给 /sky_star 之类状态回包看)
		public static string LastAction = "";

		public static int Depth => _chain.Count;
		public static bool Busy => Depth != 0;

		public static void Reset()
		{
			FailChain = LastAction = "";
			_chain.Clear();
			_solving.Clear();
		}

		// 总开关(2026-10-30 用户要求)。人手动玩时该关(不然残留导航会抢控制权);
		// AI 玩时必须开 —— 卡住没人救是最大的效率损失。现在主要是 AI 在玩,默认开
		public static bool Enabled = true;

		public static bool Handle(string who, Blocker b)
		{
			if (!Enabled) return false;
			var seen = _chain.Find(f => f.Is(who, b));
			string giveUp = null;
			if (seen == null)
			{
				if (b.Kind == BlockKind.Hopeless) giveUp = "真无解";
				else if (_chain.Count >= MaxDepth) giveUp = $"递归深到{MaxDepth}层";
				else _chain.Add(new Frame(who, b));
			}
			// 同一个坎又回来了 = 上次的解法没起作用,记一次。
			// 但上次派出去的解法还在跑就不算:调用方是每帧来问的,按帧数会在寻路刚起步 3 帧时就判死
			// ((2431,1045):RecedingNav 手上 37 条候选、走一步就能把 H 从 181 降到 82,却被"靠近中"×2 后放弃)。
			// 不管算不算重试,都照 Solve 的真实结果回答:解法自己认输了就得如实报 false ——
			// 以前一律回 true,恰好在跑的是来求救的 platdown 自己,1104 地狱 (3447,1650) 刷了两万行人一步不动
			else if (_solving.Contains(seen)) giveUp = "解它的路上又绕回它自己";
			else if (!Working() && ++seen.Tries > HopelessAt) giveUp = $"救了{HopelessAt}次还卡着";

			if (giveUp != null) { Give(who, b, giveUp); return false; }
			var frame = seen ?? _chain[_chain.Count - 1];
			_solving.Add(frame);
			try { return Solve(who, b); }
			finally { _solving.Remove(frame); }
		}

		// 上一次派出去的解法还在执行吗。这些原语都自带终止条件,跑完自然停
		static bool Working()
			=> ItemUseCoordinator.IsActive || MineCoordinator.IsActive || PlaceAction.IsRunning
			   || SettleAt.IsRunning || RecedingNav.Active
			   || PillarUp.IsRunning || PlatformDown.IsRunning || BridgeBuilder.IsRunning;

		// 这一层解决了,弹掉(从栈顶往下找第一个对得上的)
		public static void Done(string who, Blocker b)
		{
			int at = _chain.FindLastIndex(f => f.Is(who, b));
			if (at >= 0) _chain.RemoveAt(at);
		}

		static void Give(string who, Blocker b, string why)
		{
			var links = _chain.Select(f => f.ToString()).Append($"{who}:{b}");
			FailChain = string.Join(" <- ", links);
			_chain.Clear();
			DiagLog.Write($"[unstick] 放弃({why}) 链条: {FailChain}");
		}

		// 按种类派解法。解法返回 false = 这一类没招了,整条链认输
		static bool Solve(string who, Blocker b)
		{
			Player pl = Main.LocalPlayer;
			bool ok = pl is not null && b.Kind switch
			{
				BlockKind.Terrain => Dig(pl, b),
				BlockKind.SelfInWay => StepAside(pl, b),
				BlockKind.OutOfReach or BlockKind.NotStanding => Approach(pl, b, stand: b.Kind == BlockKind.NotStanding),
				BlockKind.FootColUnmineable => ShiftOffUnmineable(pl, b),
				BlockKind.NoFooting => MakeFooting(pl, b),
				BlockKind.NoItem or BlockKind.NoTool => GetItem(pl, b),
				_ => false,
			};
			if (pl is null) return false;
			string said = ok ? LastAction : "没招了";
			DiagLog.Write($"[unstick] 深{Depth} {who} {b} -> {said}");
			if (!ok) Give(who, b, "这一类没解法了");
			return ok;
		}

		// 递归求救的简写:解法自己卡在下一层时,以 "unstick" 的名义压栈
		static bool Ask(Blocker bk) => Handle("unstick", bk);

		static bool Did(string what)
		{
			LastAction = what;
			return true;
		}

		// ───────── 地形 / 站位 ─────────

		// 目标格被占:挖掉。挖不了就如实分清是哪种挖不了,各自往下递归
		static bool Dig(Player pl, Blocker bk)
		{
			int x = bk.Wx, y = bk.Wy;
			if (ClearWay.Dig(pl, x, y, "unstick")) return Did($"挖({x},{y})");
			// 这把镐挖不动(地狱熔炉/祭坛/神庙砖)要明说,不然下面两条会误诊成"够不着""没镐"去做无用功
			if (Predicates.IsWall(x, y) && DigTable.CostFrames(x, y) >= DigTable.Unmineable)
				return Ask(new Blocker(BlockKind.Hopeless, x, y, $"tile{Main.tile[x, y].TileType}这把镐挖不动,得绕"));
			if (!Reach.CanMine(pl, x, y))
				return Ask(new Blocker(BlockKind.OutOfReach, x, y, "要挖但够不着"));
			int pick = ClearWay.PickSlot(pl);
			if (pick < 0)
				return Ask(Blocker.Tool(ItemID.CopperPickaxe, "挖需要镐"));
			// 平台平时穿过去就行所以 ClearWay 不管;卡在身体里时就得拆
			if (Predicates.IsPlatform(x, y) && !ItemUseCoordinator.IsActive)
			{
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = y, Slot = pick, Strict = true });
				return Did($"拆平台({x},{y})");
			}
			return false;
		}

		// 人自己压着要动的格:往离它远的那边让一个身位
		static bool StepAside(Player pl, Blocker bk)
		{
			if (SettleAt.IsRunning) return Did("让位中");
			int mx = ActExecutor.OriginCx(pl);
			var (left, right) = Predicates.BodyCols(pl);
			int to = mx + (mx <= bk.Wx ? -1 : 1) * (right - left + 1);
			return SettleAt.Start(to, out _) && Did($"让到{to}列");
		}

		// 走过去。stand=false 手够到就算到(放置/挖掘);stand=true 脚得真踩在那格(回桥面/爬上去)。
		// 两者绝不能混:ReachBoost=8 让手隔 3 行就够得着,拿"够到"去救"站上去"会每帧"到了"→停→调用方
		// 一看没站上又交栈,人一步不动,三轮耗尽 STUCK
		static bool Approach(Player pl, Blocker bk, bool stand)
		{
			if (SettleAt.IsRunning || RecedingNav.Active) return Did("靠近中");
			int mx = ActExecutor.OriginCx(pl), my = ActExecutor.OriginCy(pl);
			// 同高差几列才横挪。"站上去"不能走这条:SettleAt 只改列不改行,低一行照样横移到位还是没站上
			if (!stand && Math.Abs(bk.Wy - my) <= 1)
			{
				int beside = bk.Wx + (mx <= bk.Wx ? -2 : 2);
				if (SettleAt.Start(beside, out _)) return Did($"靠到{beside}列");
			}
			// 远了交给寻路,它自己会挖会搭
			RecedingNav.Start(bk.Wx, bk.Wy, stand ? RecedingNav.Mode.Stand : RecedingNav.Mode.Reach);
			return Did($"寻路去({bk.Wx},{bk.Wy}) {(stand ? "站上" : "够到")}");
		}

		// 脚下那一列挖不动 → 换个站位:左右交替由近到远,找一处身体压的每一列脚下都挖得动、又站得住的地方。
		// 再远就不是"挪一下"而是重新规划了,交回给上层
		const int ShiftScan = 12;

		static bool ShiftOffUnmineable(Player pl, Blocker bk)
		{
			int my = ActExecutor.OriginCy(pl);
			int slot = ClearWay.PickSlot(pl);
			int pick = slot >= 0 ? pl.inventory[slot].pick : 0;
			foreach (var (mx, dist) in Alternating(bk.Wx, ShiftScan))
			{
				if (!DiggableFooting(mx, my, pick) || !CellKind.Stands(mx, my)) continue;
				DiagLog.Write($"[unstick] 脚下({bk.Wx})挖不动,挪到({mx},{my}) 距{dist}");
				RecedingNav.Start(mx, my, RecedingNav.Mode.Stand);
				return Did($"换站位({mx},{my})");
			}
			DiagLog.Write($"[unstick] ({bk.Wx},{bk.Wy})左右{ShiftScan}格内没有脚下挖得动的站位");
			return false;
		}

		// x+1, x-1, x+2, x-2 …:不预设方向,哪边近先走哪边
		static IEnumerable<(int x, int dist)> Alternating(int x, int maxDist)
		{
			for (int d = 1; d <= maxDist; d++)
			{
				yield return (x + d, d);
				yield return (x - d, d);
			}
		}

		// 人站在 mx 时身体压的每一列(2 或 3 列)脚下都挖得动吗。少一列那列就还撑着人,掉不下去
		static bool DiggableFooting(int mx, int my, int pick)
		{
			int w = Main.LocalPlayer.width;
			var (lc, rc) = Predicates.TouchCols(mx * 16f + 8f - w / 2f, w);
			for (int c = lc; c <= rc; c++)
				if (!DigTable.MineableWith(c, my + 1, pick)) return false;
			return true;
		}

		// ───────── 落脚点 ─────────

		const int FootWaitTicks = 300;
		static (int x, int y) _waitCell = (int.MinValue, int.MinValue);
		static int _waitTicks;

		// 没地方站:造一个。先看是不是就差这一格(家具下面缺块支撑之类),补一格就完事,用不着搭桥搭柱子
		static bool MakeFooting(Player pl, Blocker bk)
		{
			if (PillarUp.IsRunning || PlatformDown.IsRunning || BridgeBuilder.IsRunning || PlaceAction.IsRunning)
			{
				// 等的可能正是来求救的那个:platdown 报"岩浆上留不住平台",这里看它在跑就叫它等,
				// 它下一帧又来求救,互等到天荒地老(1103 地狱桥尾 (2962,1657) 铺桥 3000 多帧没轮到)。
				// 同一格等太久就认账,让调用方按失败处理
				if (_waitCell != (bk.Wx, bk.Wy)) { _waitCell = (bk.Wx, bk.Wy); _waitTicks = 0; }
				if (++_waitTicks <= FootWaitTicks) return Did("造落脚点中");
				LastAction = $"等落脚点({bk.Wx},{bk.Wy}){FootWaitTicks}帧没进展,不等了";
				DiagLog.Write($"[unstick] {LastAction}");
				ClearWait();
				return false;
			}
			ClearWait();

			if (!Main.tile[bk.Wx, bk.Wy].HasTile && Reach.CanPlace(pl, bk.Wx, bk.Wy) && PatchOne(pl, bk, out bool patched))
				return patched;

			// 补不了一格:用平台造路 —— 目标在头顶以上就砌柱子,在脚下以下就平台梯降,同高就搭桥
			int platId = PlatformItem(pl);
			if (platId == -1) return Ask(Blocker.Item(ItemID.WoodPlatform, 20, "造落脚点没平台"));
			string spec = platId.ToString();
			int mx = ActExecutor.OriginCx(pl), my = ActExecutor.OriginCy(pl);
			int rise = my - bk.Wy;
			if (rise > 1 && PillarUp.Start(spec, rise, mx, out _)) return Did($"pillar升{rise}");
			if (rise < -1 && PlatformDown.Start(spec, bk.Wy, out _)) return Did($"平台梯降到{bk.Wy}");
			int span = Math.Abs(bk.Wx - mx);
			if (span == 0) return false;
			string side = bk.Wx > mx ? "right" : "left";
			return BridgeBuilder.Start(spec, side, span, out _) && Did($"搭桥{span}格");
		}

		static void ClearWait()
		{
			_waitCell = (int.MinValue, int.MinValue);
			_waitTicks = 0;
		}

		// 就地补一格。返回 true 表示已经有了答案(写在 result 里);false 表示补不成,接着试搭柱子/降/搭桥
		static bool PatchOne(Player pl, Blocker bk, out bool result)
		{
			bool wantPlat = bk.Detail.Contains("平台");
			int fill = wantPlat ? PlatformItem(pl) : BlockItem(pl);
			result = true;
			if (fill < 0) { result = Ask(Blocker.Item(wantPlat ? ItemID.WoodPlatform : ItemID.DirtBlock, 20, "补支撑没料")); return true; }
			if (!Anchors.Platform(bk.Wx, bk.Wy)) { result = Ask(new Blocker(BlockKind.NoFooting, bk.Wx, bk.Wy + 1, "补这格前得先有锚点")); return true; }
			if (PlaceAction.Start(fill.ToString(), bk.Wx, bk.Wy, 1, 0, 0, true, out _)) { result = Did($"补一格({bk.Wx},{bk.Wy})"); return true; }
			return false;
		}

		// ───────── 缺料 / 缺工具 ─────────

		// 先合;合不出按原因分:要工作台 → 找台子;根本不能合(木头/石头)→ 去采;缺材料 → 递归补材料
		static bool GetItem(Player pl, Blocker bk)
		{
			int id = bk.ItemId;
			if (id < 1) return false;
			int want = Math.Max(1, bk.Count);
			int short1 = want - Predicates.Have(id);
			if (short1 <= 0) return Did("已经有了");

			CraftCoordinator.Craft(id, short1);
			int now = Predicates.Have(id);
			if (now >= want) return Did($"合出物品{id}");

			string stop = CraftCoordinator.LastStop;
			DiagLog.Write($"[unstick] 合物品{id} 没成:{stop} 现有{now}/{want}");
			return stop switch
			{
				"no_recipe" => StationFor(id) >= 0 ? NeedStation(pl, bk) : Gather(pl, bk),
				"no_more_materials" or "" => NeedMaterials(pl, bk),
				_ => Gather(pl, bk),
			};
		}

		// 去弄:按来源表顺序一个个试,前一个不成换下一个
		static bool Gather(Player pl, Blocker bk)
		{
			var sources = ItemSource.For(bk.ItemId);
			if (sources == null)
			{
				DiagLog.Write($"[unstick] 物品{bk.ItemId} 不在来源表里,不知道从哪弄");
				return false;
			}
			return sources.Any(s => TrySource(pl, bk, s));
		}

		static bool TrySource(Player pl, Blocker bk, Source s)
		{
			switch (s.Kind)
			{
				case SourceKind.Tile: return GatherTile(pl, s);
				case SourceKind.Chest: return LootChest(pl);
				case SourceKind.Npc:
					// 找 NPC 买(钱不够先卖东西)还没做
					DiagLog.Write($"[unstick] 向 NPC {s.Id} 买 物品{bk.ItemId}: 还没实现");
					return false;
				default:
					DiagLog.Write($"[unstick] 来源 {s} 还没实现");
					return false;
			}
		}

		// 砍/挖某种方块。够不着先靠过去,没工具先弄工具
		static bool GatherTile(Player pl, Source s)
		{
			if (ItemUseCoordinator.IsActive) return Did("采集中");
			var spot = NearestTile(pl, s.Id, 80);
			if (spot == null)
			{
				DiagLog.Write($"[unstick] 80格内没找到 tile {s.Id}");
				return false;
			}
			var (tx, ty) = spot.Value;
			if (!Reach.CanMine(pl, tx, ty))
				return Ask(new Blocker(BlockKind.OutOfReach, tx, ty, $"要采 tile {s.Id}"));
			bool tree = IsTree(s.Id);
			int slot = BestSlot(pl, 10, it => tree ? it.axe : it.pick);
			if (slot < 0)
				return Ask(Blocker.Tool(tree ? ItemID.CopperAxe : ItemID.CopperPickaxe, $"采 tile {s.Id} 要工具"));
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = tx, TargetWy = ty, Slot = slot, Strict = false });
			return Did($"采({tx},{ty}) tile{s.Id}");
		}

		static bool IsTree(int tileId) => tileId == TileID.Trees || tileId == TileID.PalmTree;

		// 开最近一个没开过的箱子
		static readonly HashSet<(int, int)> _looted = new();

		static bool LootChest(Player pl)
		{
			var spot = NearestChest(pl, 80);
			if (spot == null)
			{
				DiagLog.Write("[unstick] 附近没有没开过的箱子");
				return false;
			}
			var (x, y) = spot.Value;
			// 开箱用交互那把尺子(只有 tileRangeX,不含 blockRange)。用挖的那把更宽,会判够得着却开不了
			if (!Reach.CanInteract(pl, x, y))
				return Ask(new Blocker(BlockKind.OutOfReach, x, y, "要开箱子"));
			_looted.Add((x, y));
			// 开箱到掏空走 TreasureGrab 那一份:以前只开不拿,东西一件没到手,而来这儿就是为了拿料。
			// 它会归一锚点、腾格子、掏空、验收箱子真空了
			if (!TreasureGrab.Start(x, y, out string why))
			{
				DiagLog.Write($"[unstick] 开箱起不来:{why}");
				return false;
			}
			return Did($"开箱({x},{y})");
		}

		// 配方要工作台身边没有:附近有就走过去;没有但背包里有就就地放一台;都没有就去合一台
		static bool NeedStation(Player pl, Blocker bk)
		{
			int station = StationFor(bk.ItemId);
			if (station == -1) return false;
			if (NearestTile(pl, station, 60) is (int sx, int sy))
				return Ask(new Blocker(BlockKind.OutOfReach, sx, sy, $"要用{station}号工作台"));
			int maker = ItemsThatPlace(station).DefaultIfEmpty(-1).First();
			if (maker < 1) return false;
			if (Predicates.Have(maker) < 1) return Ask(Blocker.Item(maker, 1, "合成要工作台"));
			// 背包里有台子没摆:摆在身子旁边那一格
			(int left, int right) = Predicates.BodyCols(pl);
			int feet = ActExecutor.OriginCy(pl);
			int at = ActExecutor.OriginCx(pl) <= left ? right + 1 : left - 1;
			return PlaceAction.Start(maker.ToString(), at, feet, n: 1, stepDx: 0, stepDy: 0, absolute: true, out string _)
				&& Did($"放工作台在({at},{feet})");
		}

		// 材料不够:挑第一样缺的往下递归
		static bool NeedMaterials(Player pl, Blocker bk)
		{
			var lacking = RecipesFor(bk.ItemId)
				.SelectMany(r => r.requiredItem)
				.FirstOrDefault(ing => ing != null && ing.type > 0 && Predicates.Have(ing.type) < ing.stack);
			return lacking != null && Ask(Blocker.Item(lacking.type, lacking.stack, $"合物品{bk.ItemId}要的料"));
		}

		static IEnumerable<Recipe> RecipesFor(int itemId)
			=> Main.recipe.Where(r => r != null && r.createItem != null && r.createItem.type == itemId);

		// 做这东西要的第一个工作台(按配方表顺序),不要台子返回 -1
		static int StationFor(int itemId)
			=> RecipesFor(itemId).SelectMany(r => r.requiredTile).Where(t => t >= 0).DefaultIfEmpty(-1).First();

		// ───────── 搜索 ─────────

		// 以人为中心一圈圈往外(第 r 圈 = 切比雪夫距离 r 的方框),同一圈里按列从左到右、列内从上到下
		static IEnumerable<(int x, int y)> Rings(Player pl, int radius)
		{
			int ox = ActExecutor.OriginCx(pl), oy = ActExecutor.OriginCy(pl);
			for (int ring = 1; ring <= radius; ring++)
				for (int x = ox - ring; x <= ox + ring; x++)
				{
					// 左右两条边整列都要;中间各列只要上下两个端点
					int step = x == ox - ring || x == ox + ring ? 1 : 2 * ring;
					for (int y = oy - ring; y <= oy + ring; y += step)
						if (Predicates.InBounds(x, y)) yield return (x, y);
				}
		}

		static (int x, int y)? NearestTile(Player pl, int tileId, int radius)
		{
			foreach (var (x, y) in Rings(pl, radius))
			{
				Tile here = Main.tile[x, y];
				if (here.HasTile && here.TileType == tileId) return (x, y);
			}
			return null;
		}

		// 箱子左上角那格、没开过、没上锁
		static (int x, int y)? NearestChest(Player pl, int radius)
		{
			foreach (var spot in Rings(pl, radius))
			{
				Tile here = Main.tile[spot.x, spot.y];
				bool box = here.HasTile && (here.TileType == TileID.Containers || here.TileType == TileID.Containers2);
				bool corner = here.TileFrameX % 36 == 0 && here.TileFrameY % 36 == 0;
				if (box && corner && !_looted.Contains(spot) && !Chest.IsLocked(spot.x, spot.y)) return spot;
			}
			return null;
		}

		// ───────── 背包小工具(别处也用) ─────────

		static IEnumerable<Item> Bag(Player pl)
			=> pl.inventory.Take(58).Where(it => it != null && !it.IsAir);

		// 前 limit 格里 power 最大(>0)的那格,平手取靠前的;没有 -1
		internal static int BestSlot(Player pl, int limit, Func<Item, int> power)
		{
			int best = -1, bestPow = 0;
			for (int s = 0, end = Math.Min(limit, pl.inventory.Length); s < end; s++)
			{
				Item it = pl.inventory[s];
				if (it is null || it.IsAir) continue;
				int pw = power(it);
				if (pw > bestPow) { best = s; bestPow = pw; }
			}
			return best;
		}

		// 背包里第一样能放出"顶面可站"方块(平台一类)的物品 id,没有 -1
		public static int PlatformItem(Player pl)
			=> Bag(pl).Where(it => it.createTile >= 0 && Main.tileSolidTop[it.createTile] && it.stack > 0)
					 .Select(it => it.type).DefaultIfEmpty(-1).First();

		// 先用这些不值钱的垫(11-11 测试:补支撑拿了银矿,清施工垫又挖下来掉一地)
		static readonly int[] CheapFill =
		{
			ItemID.DirtBlock, ItemID.StoneBlock, ItemID.MudBlock, ItemID.AshBlock, ItemID.ClayBlock,
			ItemID.EbonstoneBlock, ItemID.CrimstoneBlock, ItemID.PearlstoneBlock,
		};

		// 背包里能当实心方块垫脚的物品 id,没有 -1。岩浆自救也用这一份(方块不怕烧,平台怕)
		public static int BlockItem(Player pl)
		{
			if (pl?.inventory == null) return -1;
			var have = Bag(pl).Where(it => it.stack > 0).ToList();
			foreach (int cheap in CheapFill)
				if (have.Any(it => it.type == cheap)) return cheap;
			foreach (var it in have)
			{
				int t = it.createTile;
				if (t < 0) continue;
				if (TileID.Sets.Ore[t] || Main.tileSpelunker[t]) continue;   // 矿和宝石不拿来垫
				// 会掉的(沙、泥沙、雪泥…)不算:11-10 直播床房补了沙块,沙一掉/被当不合格方块清掉,续做时地板放不回去
				if (Main.tileSolid[t] && !Main.tileSolidTop[t] && !TileID.Sets.Falling[t] && !Main.tileFrameImportant[t])
					return it.type;
			}
			return -1;
		}

		// 能放出某种方块的所有物品(砧、炉常有好几种材质),让调用方按缺口挑。
		// 五千多个物品逐个 SetDefaults 很贵,每种方块只查一次
		static readonly Dictionary<int, List<int>> _placers = new();

		public static List<int> ItemsThatPlace(int tileId)
		{
			if (_placers.TryGetValue(tileId, out var known)) return known;
			var found = new List<int>();
			for (int id = 0; id < ItemID.Count; id++)
			{
				var probe = new Item();   // 每个都用新的:复用同一个实例,模组物品的 GlobalItem 数据会串
				probe.SetDefaults(id);
				if (probe.createTile == tileId) found.Add(id);
			}
			_placers[tileId] = found;
			return found;
		}
	}
}
