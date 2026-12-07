using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 爬柱子盖房的老流程(/build_house 带 legacy:true、肉山桥起点那间)。按蓝图在地上盖的是 HousePlan;
	// 这份管"房子悬在半空、得自己搭平台爬上去"的情形。
	//
	// 一栋 = rooms 间,每间 RoomWidth 列,再加收尾一根主柱,共 5*rooms+1 列(4 间 21 宽是地表那座,1 间 6 宽是地狱桥起点)。
	// 顺序:清房址 → 搭平台爬到左下角 → 往外铺地板 → 末端砌主柱 → 爬上柱顶 → 往回铺屋顶 → 横挪两格掉下来
	//      → 每间一根支柱 → 工作台 → 合家具和墙 → 摆家具 → 每间背景墙+火把 → 验收、缺啥补啥 → 捡回扔掉的东西
	//      →(单间)把爆破专家指进来。
	// 单间的"第二根柱子"就是第 0 间的支柱,所以只有一套按间数走的流程。
	// 这里只编排:每步交给现成的原语,等它报完再走下一步。坐标也只在这一份里推 ——
	// 以前 python 和 C# 各推一遍,柱子歪一格、屋顶铺在半空、柱顶算错,反复出现。
	public static class HouseBuilder
	{
		// 每间宽 5;主柱 9 格(最上面一块实心在地板行往上第 9 行);支柱 8 格,只顶到屋顶下面一行,砌 9 格就和屋顶撞在同一行
		public const int RoomWidth = 5, PillarH = 9, SupportH = 8;

		// running / done / stuck / stopped / idle;stuck 时 Reason 说卡在哪
		public static string Outcome = "idle", Reason = "";

		public static bool IsRunning => _ph is not (Ph.Idle or Ph.Done);
		public static int Width => _f.Rooms * RoomWidth;   // 地板/屋顶铺几格(python 那边叫 H_LEN)

		// 火把那格在房间里面,给 NPC 指派住房正好用它(moveRoom 要房间内部的坐标)
		public static int TorchWx => _torch.x;
		public static int TorchWy => _torch.y;
		// 晚上 NPC 坐在椅子上,要捅他下去就得挖【椅子这一列】的地板
		public static int ChairWx => ChairCol(0);
		public static int ChairWy => _f.FloorRow;
		// 房间靠桥那头最里面一格:捅向导时站这儿,离他近,脚下也不是他压着的那列
		public static int FarWx => _f.Col(RoomWidth);
		public static int FarWy => _f.FloorRow - 1;

		// ───────── 几何 ─────────

		// 局部列从 1 数:1 是左下角那列,Cols 是主柱那列,Dir 决定往哪边长。
		// 所有摆放位置都用局部列说话,不另起一套世界坐标的算法。
		struct Frame
		{
			public int X0, Ay, Dir, Rooms;
			public int FloorRow;   // 地板上面那行(人站的行)。开工时 = Ay,砌完支柱回到地板上再按人实际站的行校一次
			public int RoofRow;    // 屋顶那行 = 站在柱顶时脚下那行;没上过柱顶是 0

			public readonly int Cols => Rooms * RoomWidth + 1;
			public readonly int Col(int local) => X0 + (local - 1) * Dir;
			public readonly int MainCol => Col(Cols);
			public readonly int BenchCol => Col(Cols - 2);
			// 砌 PillarH 格后最上面那块实心在这一行;HopUp 要的是要踩上去的那个面
			public readonly int PillarTopRow => FloorRow - PillarH;
			// 第 room 间的第 off 列(0 = 那间左边的支柱列)
			public readonly int RoomCol(int room, int off) => Col(1 + room * RoomWidth + off);
		}

		static Frame _f = new() { Rooms = 1, Dir = 1 };

		// 每间内腔的背景墙按这个顺序铺(原版墙的拼接看放置先后):左边一竖往下、底下一横、右边一竖往上、
		// 顶上一横回来,最后中间隔格补四块。两位数字 = 屋顶往下第几行 + 第几个局部列(2..5)
		static readonly (int down, int col)[] WallOrder = "12 22 32 42 52 62 63 64 65 55 45 35 25 15 14 13 23 34 43 54"
			.Split(' ')
			.Select(s => (s[0] - '0', s[1] - '0'))
			.ToArray();

		static IEnumerable<(int, int)> RoomWallCells(int room)
			=> WallOrder.Select(w => (_f.RoomCol(room, w.col - 1), _f.RoofRow + w.down));

		// 家具:大房子 3 桌 4 椅,单间 1 工作台 1 椅子(主播定的数,不是算出来的)
		static int WantTables => _f.Rooms >= 4 ? 3 : 0;
		static int WantChairs => _f.Rooms >= 4 ? 4 : 1;
		static int WantWalls => _f.Rooms * 24;
		// 每间一个火把。火把要凝胶,不刷怪就只能开箱砸罐,所以是进屋前就得备好的料
		static int WantTorches => _f.Rooms;

		// 第 i 张桌子:从第三间往回数,每间第 4 列(局部列 14/9/4)
		static int TableCol(int i) => _f.RoomCol(2 - i, 3);

		// 第 i 张椅子在哪列,摆和验收用同一个答案。多间是每间第 2 列。
		// 单间只有工作台加一把椅子:工作台占两列、往哪边展开看当时地形,写死一列迟早撞上(日志 reason=occupied 挥半天放不上)。
		// 所以现场扫局部列 2..5:先认已经摆着椅子的那列(验收要找回同一列),再找地板那行和上面一行都没砖的列,都不行退回第 2 列。
		// 只看有没有砖:Vacant 还要求没背景墙,而验椅子时墙早铺完了,会四列全判不空。
		static int ChairCol(int i)
		{
			if (_f.Rooms != 1) return _f.RoomCol(i, 1);
			int row = _f.FloorRow;
			int[] cand = { _f.Col(2), _f.Col(3), _f.Col(4), _f.Col(5) };
			foreach (int x in cand)
				if (HasType(x, row, TileID.Chairs)) return x;
			foreach (int x in cand)
				if (!Main.tile[x, row].HasTile && !Main.tile[x, row - 1].HasTile) return x;
			return cand[0];
		}

		// ───────── 用料 ─────────

		// 物品 id。默认普通木头一套;开工时按背包换成存量最多那种木头的一套(两百块乌木却报 no_item 的教训)。
		// 都用数字 id:按名字找会去比本地化名(中文),内部名永远对不上
		struct Kit { public int Platform, Block, Bench, Table, Chair, Wall; }

		static readonly Kit PlainWood = new()
		{
			Platform = ItemID.WoodPlatform,
			Block = ItemID.Wood,
			Bench = ItemID.WorkBench,
			Table = ItemID.WoodenTable,
			Chair = ItemID.WoodenChair,
			Wall = ItemID.WoodWall,
		};

		static Kit _kit = PlainWood;

		static bool IsPlatformItem(Item it) => it.createTile >= 0 && TileID.Sets.Platforms[it.createTile];

		// 火把不挑种类:原版房间要的光源看 RoomNeeds.CountsAsTorch,各色火把放下去都是 tile 4
		static bool IsTorch(Item it)
			=> it is { IsAir: false } && it.type < ItemID.Sets.Torches.Length && ItemID.Sets.Torches[it.type];

		// 快捷栏+主背包(前 58 格)
		static IEnumerable<Item> Pack(Player p) => p.inventory.Take(58);

		// 一堆物品里堆叠最大的那件,一样大取靠前的
		static Item Biggest(IEnumerable<Item> items)
		{
			Item top = null;
			foreach (Item it in items)
				if (top == null || it.stack > top.stack) top = it;
			return top;
		}

		static int TorchCount(Player p) => p == null ? 0 : Pack(p).Where(IsTorch).Sum(it => it.stack);

		// 手头最多的那种火把;一支都没有就报普通火把,交给合成那步去补
		static int TorchItem(Player p)
			=> p != null && Biggest(Pack(p).Where(IsTorch)) is { } t ? t.type : ItemID.Torch;

		// 补结构用的普通方块:不收藏的、不是家具/门(frameImportant)、实心且不是平台,取存量最多那摞
		static int PickBlock(Player p)
		{
			if (p == null) return -1;
			var ok = Pack(p).Where(it => it is { IsAir: false, favorited: false } && it.createTile >= 0 && it.stack > 0
				&& !Main.tileFrameImportant[it.createTile]
				&& Main.tileSolid[it.createTile] && !Main.tileSolidTop[it.createTile]);
			return Biggest(ok)?.type ?? -1;
		}

		// 地基木头不够时顶上的实心块:整个背包里最多的一摞,平台和会往下掉的沙子类不要
		static Item BiggestSolid(Player p)
		{
			var falling = TileID.Sets.Falling;
			return Biggest(p.inventory.Where(it =>
			{
				if (it is not { IsAir: false } || it.createTile < 0) return false;
				int t = it.createTile;
				if (t >= Main.tileSolid.Length || !Main.tileSolid[t] || TileID.Sets.Platforms[t]) return false;
				return falling == null || t >= falling.Length || !falling[t];
			}));
		}

		// 某类物品里合计最多的那种。一样多时取先凑够这个数的那种(按格子顺序边数边比得出的就是它)
		static int MostCommon(Player p, Func<Item, bool> kind)
		{
			var sum = new Dictionary<int, int>();
			var lastSlot = new Dictionary<int, int>();
			int slot = 0;
			foreach (Item it in Pack(p))
			{
				if (it is { IsAir: false } && kind(it))
				{
					sum[it.type] = sum.GetValueOrDefault(it.type) + it.stack;
					lastSlot[it.type] = slot;
				}
				slot++;
			}
			if (sum.Count == 0) return -1;
			return sum.Keys.OrderByDescending(t => sum[t]).ThenBy(t => lastSlot[t]).First();
		}

		static Kit PickKit(Player p)
		{
			Kit k = PlainWood;
			int wood = CraftCoordinator.MostWood(p);
			if (wood > 0)
			{
				int SameWood(Func<Item, bool> kind, int fallback)
				{
					int v = CraftCoordinator.WoodVariant(wood, kind);
					return v > 0 ? v : fallback;
				}
				k.Block = wood;
				k.Chair = SameWood(it => it.createTile == TileID.Chairs, k.Chair);
				k.Table = SameWood(it => it.createTile == TileID.Tables, k.Table);
				k.Bench = SameWood(it => it.createTile == TileID.WorkBenches, k.Bench);
				k.Wall = SameWood(it => it.createWall > 0 && Main.wallHouse[it.createWall], k.Wall);
				k.Platform = SameWood(IsPlatformItem, k.Platform);
			}
			// 平台不讲究配套,身上哪种最多用哪种
			int plat = MostCommon(p, IsPlatformItem);
			if (plat > 0) k.Platform = plat;
			int need = _f.Cols;
			if (Predicates.Have(k.Block) < need && BiggestSolid(p) is { } alt && alt.stack >= need)
				k.Block = alt.type;
			DiagLog.Write($"[house] 用料 地基{k.Block} 平台{k.Platform} 椅{k.Chair} 桌{k.Table} 工作台{k.Bench} 墙{k.Wall}");
			return k;
		}

		// ───────── 进度 ─────────

		// 名字会小写后出现在 /build_house_status 的 phase 里,别改名
		enum Ph
		{
			Idle,
			Clear, Lift, LiftStep,
			Floor, MainPillar,
			SettleBelow, HopTop, SettleTop, Roof,
			MoveOver, Drop,
			SupportSettle, Support,
			BenchSettle, Bench, Craft, Tables, Chairs,
			WallSettle, WallHop, Walls, Torch,
			FixStruct, FixCraft, Fix,
			Reclaim, Done,
		}

		static Ph _ph = Ph.Idle;
		static int _roomIdx;               // 正在弄第几间(支柱从 0 往后,墙从最后一间往回)
		static (int x, int y) _torch;      // 最近放的那个火把

		// 一栋楼的计数器,开工时整个换新
		sealed class Tally
		{
			public int Waited;             // 这一步等了几帧
			public int HopTries, LiftTries, LiftFrom;
			public int Dig;                // 同一格挖/拆了几帧
			public Ph RetryAt = Ph.Idle;
			public int RetryN;
			public int FixRounds, FixStall, LastLack = int.MaxValue;
			public int Reclaim;
		}

		static Tally _t = new();

		const int StepTimeout = 120 * 60;  // 一步最多等两分钟
		const int MaxLift = 40, MaxHopTries = 12;
		const int MaxRetry = 3;            // 同一步原语失败后最多重来几次
		const int MaxDigTries = 10 * 60;   // 一格挖 10 秒还不掉就是挖不动
		// 补缺最多 12 轮;连着两轮一处都没少 = 真卡住了;捡东西最多跑 6 趟
		const int FixRoundsMax = 12, FixStallMax = 2, MaxReclaim = 6;

		static readonly List<(int x, int y)> _clearList = new();               // 开工前要清的格
		static readonly List<(int wx, int wy, int item)> _fixList = new();      // 验收缺的家具:放哪、放什么
		static readonly List<(int x, int y)> _fixTiles = new();                // 缺的地板/屋顶/柱子格,交 PlaceAnywhere
		static readonly List<(int x, int y)> _fixWalls = new();                // 缺的背景墙,交 PlaceWalls
		static readonly List<(int x, int y)> _fixDig = new();                  // 内腔里堵着的块,要挖掉
		static int _fixTileIdx;

		// ───────── 开工/停工 ─────────

		// (ax,ay) = 左下角 = 地板第一格。它是放出来的不是走上去的:站旁边搭平台爬上去踩着,再往外铺
		public static bool Start(int rooms, int dir, int ax, int ay, out string why)
		{
			why = "";
			Player p = Main.LocalPlayer;
			if (p == null) { why = "no_player"; return false; }

			_f = new Frame { X0 = ax, Ay = ay, Dir = dir < 0 ? -1 : 1, Rooms = Math.Max(1, rooms), FloorRow = ay, RoofRow = 0 };
			_t = new Tally();
			_roomIdx = 0;
			_paused = _returning = false;
			// 【换新房状态清零】(12-06)以前这几样开新房不清:上一栋打怪停工累计满 MaxPauseTicks 后,
			// 之后每一栋都不再为怪停工;TorchWx/TorchWy 还指着上一栋的火把
			_quiet = _pauseTicks = 0;
			_pausedAt = default;
			_torch = default;
			ThrowItems.Forget();
			Unstick.Reset();
			_kit = PickKit(p);
			// 后面几步都要用这几样;别的动作腾快捷栏时别把它们挤走
			WalkPlace.Protected.Clear();
			WalkPlace.Protected.AddRange(new[] { _kit.Chair, _kit.Table, _kit.Wall, _kit.Bench });
			Outcome = "running";
			Reason = "";
			DiagLog.Write($"[house] start rooms={_f.Rooms} dir={_f.Dir} corner=({ax},{ay}) width={Width} 现在({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})");
			_ph = Ph.Clear;
			ScanSite();
			return true;
		}

		// 从人现在站的位置开工(测试用):人站在左下角往回两列、低一行的地上
		public static bool StartHere(int rooms, int dir, out string why)
		{
			Player p = Main.LocalPlayer;
			if (p == null) { why = "no_player"; return false; }
			int d = dir < 0 ? -1 : 1;
			int cornerX = ActExecutor.OriginCx(p) + 2 * d;
			int cornerY = ActExecutor.OriginCy(p) - 1;
			return Start(rooms, d, cornerX, cornerY, out why);
		}

		// 梯子和房子共用左下角那一列:人在下面的地上一路往上搭平台,最上面那格就是左下角。寻路也用这一份
		public static int StandCol(int ax, int ay, int dir) => ax;

		// 梯脚 = 左下角那列往下第一块地的上面一格;够不着地给 int.MinValue
		public static int LadderFootRow(int ax, int ay)
		{
			int len = Predicates.LadderLen(ax, ay);
			if (len < 0) return int.MinValue;
			return ay + len;
		}

		// 原语一律停(不管跑没跑);盖到一半的状态记成 stopped
		public static void Stop()
		{
			Outcome = Outcome == "running" ? "stopped" : Outcome;
			_ph = Ph.Idle;
			foreach (var prim in Primitives)
				if (prim.onHalt) prim.stop();
		}

		// 房子用到的所有原语。onHalt 的几个在 Stop 时无条件停;打怪暂停时只停正在跑的
		static readonly (Func<bool> busy, Action stop, bool onHalt)[] Primitives =
		{
			(() => BridgeBuilder.IsRunning, () => BridgeBuilder.Stop(), true),
			(() => PillarUp.IsRunning, () => PillarUp.Stop(), true),
			(() => HopUp.IsRunning, () => HopUp.Stop(), true),
			(() => DropDown.IsRunning, () => DropDown.Stop(), true),
			(() => SettleAt.IsRunning, () => SettleAt.Stop(), true),
			(() => PlaceAction.IsRunning, () => PlaceAction.Stop(), true),
			(() => PlaceWalls.IsRunning, () => PlaceWalls.Stop(), true),
			(() => WalkPlace.IsRunning, () => WalkPlace.Stop(), true),
			(() => PlaceAnywhere.IsRunning, () => PlaceAnywhere.Stop(), false),
			(() => ItemUseCoordinator.IsActive, () => ItemUseCoordinator.Stop(), false),
			(() => RecedingNav.Active, () => RecedingNav.Stop(), false),
		};

		// ───────── 怪来了先停工 ─────────
		// 怪贴上来时原语和走位抢方向键,谁也干不成,拖到超时整栋报废。所以先把手上的原语全停,
		// 让 Dodge/Combat 打完,回到停工的地方按 Resume 表从合适的一步重来;已经放好的格子都算数。
		// 隔着墙打不着人的怪不算。

		const int FoeCells = 14;
		const int DodgeCells = 10;
		const int QuietTicks = 45;          // 安静这么久才算打完
		const int MaxPauseTicks = 60 * 90;  // 停够这么久就不再为怪停工
		const int ReturnSlackCells = 3;

		static bool _paused, _returning;
		static int _quiet, _pauseTicks;     // 停工时、开新房时(Start)清零
		static (int x, int y) _pausedAt;

		public static void Guard()
		{
			if (!IsRunning) return;
			Player p = Main.LocalPlayer;
			if (p is not { active: true, dead: false }) return;

			bool foe = _pauseTicks < MaxPauseTicks && FoeNear(p);
			if (_paused) { WaitOutFight(p, foe); return; }
			// 清场那一步不为怪停工(一直如此);正在走回停工点时也不重复停
			if (!foe || _ph == Ph.Clear || _returning) return;

			_paused = true;
			_quiet = 0;
			_pauseTicks = 0;
			_pausedAt = (ActExecutor.OriginCx(p), ActExecutor.OriginCy(p));
			foreach (var prim in Primitives)
				if (prim.busy()) prim.stop();
			DiagLog.Write($"[house] 怪来了,停工打怪 相位={_ph} 位置{_pausedAt}");
		}

		static void WaitOutFight(Player p, bool foe)
		{
			_pauseTicks++;
			_quiet = foe ? 0 : _quiet + 1;
			if (_quiet < QuietTicks && _pauseTicks < MaxPauseTicks) return;

			_paused = false;
			var here = (x: ActExecutor.OriginCx(p), y: ActExecutor.OriginCy(p));
			bool drifted = Math.Abs(here.x - _pausedAt.x) > ReturnSlackCells || Math.Abs(here.y - _pausedAt.y) > ReturnSlackCells;
			DiagLog.Write($"[house] 打完了,接着盖 停了{_pauseTicks}帧" + (drifted ? $" 先回{_pausedAt}" : ""));
			if (!drifted) { Resume(p); return; }
			_returning = true;
			RecedingNav.Start(_pausedAt.x, _pausedAt.y, RecedingNav.Mode.Near);
		}

		static bool FoeNear(Player p)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Threatens(Main.npc[i], p)) return true;
			return false;
		}

		static bool Threatens(NPC n, Player p)
		{
			if (n is not { active: true } || n.friendly || n.life <= 0 || n.damage <= 0) return false;
			float d = Vector2.Distance(n.Center, p.Center);
			// 10 格内隔着地板也算:这么近 Dodge 照样会接管方向键,爬升原语一起步就失败
			if (d <= DodgeCells * 16f) return true;
			return d <= FoeCells * 16f && Collision.CanHitLine(p.position, p.width, p.height, n.position, n.width, n.height);
		}

		// 原语不会接着上次的进度干,被打断的步骤要退回发起它的那一步
		static void Resume(Player p)
		{
			Ph was = _ph;
			_ph = was switch
			{
				Ph.Floor or Ph.LiftStep => Ph.Lift,
				Ph.MainPillar => Ph.Floor,
				Ph.Roof => Ph.SettleTop,
				Ph.Drop when ActExecutor.OriginCy(p) < _f.FloorRow - 2 => Ph.MoveOver,   // 还在高处:重新横挪再掉
				Ph.Support => Ph.SupportSettle,
				Ph.Bench => Ph.BenchSettle,
				Ph.Chairs or Ph.Tables => Ph.Craft,
				Ph.Torch => Ph.Walls,
				_ => was,
			};
			if (was == Ph.Walls) StartWalls(_roomIdx);
			_t.Waited = 0;
			Unstick.Reset();
		}

		// ───────── 每帧 ─────────

		// 每一步 = 等哪些原语停下 + 停下之后做什么
		readonly record struct Step(Func<bool> Busy, Action<Player> Then);

		static readonly Func<bool> Never = () => false;

		static readonly Dictionary<Ph, Step> Steps = new()
		{
			[Ph.Clear] = new(() => ItemUseCoordinator.IsActive || SettleAt.IsRunning || RecedingNav.Active, ClearSite),
			[Ph.Lift] = new(() => SettleAt.IsRunning || HopUp.IsRunning || DropDown.IsRunning, ClimbToCorner),
			[Ph.LiftStep] = new(() => SkillExecutor.IsActive, AfterClimb),
			[Ph.Floor] = new(() => BridgeBuilder.IsRunning, AfterFloor),
			[Ph.MainPillar] = new(() => PillarUp.IsRunning, AfterMainPillar),
			[Ph.SettleBelow] = new(() => SettleAt.IsRunning, me => { Advance(Ph.HopTop); HopUp.Start(_f.PillarTopRow, _f.MainCol, out _); }),
			[Ph.HopTop] = new(() => HopUp.IsRunning, me => { Advance(Ph.SettleTop); SettleAt.Start(_f.MainCol, out _); }),
			[Ph.SettleTop] = new(() => SettleAt.IsRunning, OnPillarTop),
			[Ph.Roof] = new(() => BridgeBuilder.IsRunning, AfterRoof),
			[Ph.MoveOver] = new(() => SettleAt.IsRunning, me => { Advance(Ph.Drop); Need(DropDown.Start(out string w), "掉下来", w); }),
			[Ph.Drop] = new(() => DropDown.IsRunning, AfterDrop),
			[Ph.SupportSettle] = new(() => SettleAt.IsRunning, BuildSupport),
			[Ph.Support] = new(() => PillarUp.IsRunning, AfterSupport),
			[Ph.BenchSettle] = new(() => SettleAt.IsRunning, PlaceBench),
			[Ph.Bench] = new(() => PlaceAction.IsRunning, AfterBench),
			[Ph.Craft] = new(Never, CraftAndFurnish),
			[Ph.Tables] = new(() => WalkPlace.IsRunning, AfterTables),
			[Ph.Chairs] = new(() => PlaceAction.IsRunning || WalkPlace.IsRunning, AfterChairs),
			[Ph.WallSettle] = new(() => SettleAt.IsRunning, AtRoomForWalls),
			[Ph.WallHop] = new(() => HopUp.IsRunning, me => { Advance(Ph.Walls); StartWalls(_roomIdx); }),
			[Ph.Walls] = new(() => PlaceWalls.IsRunning, PlaceTorch),
			[Ph.Torch] = new(() => PlaceAction.IsRunning, AfterTorch),
			[Ph.FixStruct] = new(() => PlaceAnywhere.IsRunning || PlaceWalls.IsRunning || ItemUseCoordinator.IsActive, FixStructure),
			[Ph.FixCraft] = new(() => SettleAt.IsRunning || ItemUseCoordinator.IsActive || RecedingNav.Active, FixFurniture),
			[Ph.Fix] = new(() => WalkPlace.IsRunning, Recheck),
			[Ph.Reclaim] = new(() => RecedingNav.Active, PickUpThrown),
		};

		public static void Tick()
		{
			if (!IsRunning) return;
			Player p = Main.LocalPlayer;
			if (p is not { active: true }) { Fail("no_player"); return; }
			if (_paused) return;
			if (_returning)
			{
				if (RecedingNav.Active) return;
				_returning = false;
				Resume(p);
			}
			// 补家具那一步自己给了 4 倍时限(FixFurniture);以前这里一律两分钟先超时,报个 timeout_at_FixCraft,
			// 那边带 Unstick 求救链的"补料超时"永远走不到(12-06)
			if (++_t.Waited > (_ph == Ph.FixCraft ? StepTimeout * 4 : StepTimeout)) { TimedOut(); return; }
			if (!Steps.TryGetValue(_ph, out Step step) || step.Busy()) return;
			step.Then(p);
		}

		// 捡东西超时不算失败:房子已经成了,东西在地上也丢不了
		static void TimedOut()
		{
			if (_ph == Ph.FixCraft) { Fail($"补料超时:{Unstick.FailChain}"); return; }
			if (_ph != Ph.Reclaim) { Fail($"timeout_at_{_ph}"); return; }
			DiagLog.Write("[house] 捡回超时,东西留在地上");
			ThrowItems.Forget();
			Done();
		}

		// ── 清场:绿框(VisualizeBox 画的那个矩形)里的实心块和平台全挖掉 ──

		// 和 VisualizeBox(左下角, Cols 宽, PillarH+1 高, Dir) 完全同一个矩形;以前少扫一行、列也不跟 Dir 走,把地表实地挖了。
		// 平台是重点:platdown 往下搭梯子会在地板/屋顶那几行留平台,铺桥只会当它"已经铺好",结构里就混进别人的平台。
		// 左下角那一格不清:人要踩着它开工(Lift 要求站在它正上方),地板从下一列才开始铺,挖了不会补回来。上方照清
		static void ScanSite()
		{
			_clearList.Clear();
			_t.Dig = 0;
			int rows = PillarH + 1;
			for (int c = 0; c < _f.Cols; c++)
			{
				int x = _f.Col(c + 1);
				for (int up = c == 0 ? 1 : 0; up < rows; up++)
				{
					int y = _f.Ay - up;
					if (Predicates.IsWall(x, y) || Predicates.IsPlatform(x, y)) _clearList.Add((x, y));
				}
			}
			DiagLog.Write($"[house] 清场扫描 角({_f.X0},{_f.Ay}) {_f.Cols}x{rows} dir={_f.Dir} → {_clearList.Count} 格要清");
		}

		// 从清单尾巴上拿下一格还要处理的:已经没了的扔掉;同一格磨了 MaxDigTries 帧还在,记一笔跳过
		static bool NextCell(List<(int x, int y)> todo, Func<int, int, bool> pending, string giveUp, out (int x, int y) cell)
		{
			while (todo.Count > 0)
			{
				cell = todo[^1];
				if (pending(cell.x, cell.y))
				{
					if (++_t.Dig <= MaxDigTries) return true;
					DiagLog.Write(string.Format(giveUp, cell.x, cell.y));
				}
				DropCell(todo);
			}
			cell = default;
			return false;
		}

		static void DropCell(List<(int x, int y)> todo)
		{
			todo.RemoveAt(todo.Count - 1);
			_t.Dig = 0;
		}

		static void ClearSite(Player p)
		{
			while (NextCell(_clearList, (x, y) => Predicates.IsWall(x, y) || Predicates.IsPlatform(x, y), "[house] 清场({0},{1})弄不掉,跳过", out var c))
			{
				// 按【挖】的射程量;CanPlace 多算了 blockRange,会在挖不到的地方放行。
				// 够不着交给 Unstick:同高横挪两格,差得远走 RecedingNav(能挖能搭,上下都去得了)。
				// 光用 SettleAt 只会横移,框有 10 行高,顶上几格横挪到同列还是够不着,会死循环
				var far = new Blocker(BlockKind.OutOfReach, c.x, c.y, "清房址够不着");
				if (!Reach.CanMine(p, c.x, c.y))
				{
					if (Unstick.Handle("house-clear", far)) return;
					DiagLog.Write($"[house] 清场({c.x},{c.y})够不着且靠不过去,跳过");
					DropCell(_clearList);
					continue;
				}
				Unstick.Done("house-clear", far);
				if (Predicates.IsPlatform(c.x, c.y))
				{
					// 平台平时穿过去就行,ClearWay 不管它,这里单独拆
					int pick = ClearWay.PickSlot(p);
					if (pick < 0) { DropCell(_clearList); continue; }
					ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = c.x, TargetWy = c.y, Slot = pick, Strict = true });
					return;
				}
				if (ClearWay.Dig(p, c.x, c.y, "清房址")) return;
				DropCell(_clearList);
			}
			_ph = Ph.Lift;
			_t.Waited = 0;
		}

		// ── 爬到左下角:先站到能起跳的位置,再搭平台往上爬,最上面那格就是左下角 ──

		static void ClimbToCorner(Player p)
		{
			int col = Predicates.PillarCol(p), row = ActExecutor.OriginCy(p);
			int standRow = _f.Ay - 1;
			if (col == _f.X0 && row == standRow)
			{
				_t.LiftTries = 0;
				Advance(Ph.Floor);
				Need(BridgeBuilder.Start(_kit.Block.ToString(), Outward(true), Width, _f.X0 + _f.Dir, _f.Ay, out string w), "铺地板", w);
				return;
			}
			if (++_t.LiftTries > MaxLift) { Fail($"上不到左下角 ({_f.X0},{_f.Ay}),现在({col},{row})"); return; }

			// 先横后竖:地面上横走安全,爬高了再横走就是悬空,走不过去还会掉下来
			if (col != _f.X0) { SettleAt.Start(_f.X0, out _); _t.Waited = 0; return; }
			// 爬过头了只降回到位,别一路掉到底重爬
			if (row < standRow) { DropDown.Start(standRow, out _); _t.Waited = 0; return; }

			// 只看站上去后身体占的 3 行;再往下就把脚下的梯子和左下角自己算成障碍了
			float want = StandPx(_f.X0, standRow, _f.Ay - 3);
			if (float.IsNaN(want))
			{
				// 地形挡着不算失败,挖开就是:选址躲不开的(墙、矿脉)只能清出来
				for (int x = _f.X0 - 1; x <= _f.X0 + 1; x++)
					for (int y = standRow; y >= _f.Ay - 3; y--)
						if (ClearWay.Dig(p, x, y, "房址被挡")) { _t.Waited = 0; return; }
				string cols = string.Join(" ", new[] { _f.X0 - 1, _f.X0, _f.X0 + 1 }.Select(x => ColumnPicture(x, standRow, _f.Ay - 3)));
				Fail($"({_f.X0}) 那一列爬不上去:{standRow}→{_f.Ay - 3} 头顶有方块 {cols}{(ClearWay.HasPick(p) ? "(够不着)" : "(没镐)")}");
				return;
			}
			float center = p.position.X + p.width / 2f;
			if (Math.Abs(center - want) > 3f) { SettleAt.StartPx(_f.X0, want, 3f, out _); _t.Waited = 0; return; }

			_t.LiftFrom = row;
			Advance(Ph.LiftStep);
			SkillExecutor.StartPillarJump(_f.Dir > 0, _f.Ay, false);
		}

		// 人 20px 宽、跨两列,爬升那几行两列头顶都得空。挑干净的半边站,离列边留 3px:
		// 贴着列边界站,几 px 误差就把 PillarCol 甩到隔壁列
		static float StandPx(int col, int lowRow, int highRow)
		{
			if (!ColumnOpen(col, lowRow, highRow)) return float.NaN;
			if (ColumnOpen(col - 1, lowRow, highRow)) return col * 16f + 3f;
			if (ColumnOpen(col + 1, lowRow, highRow)) return col * 16f + 13f;
			return float.NaN;
		}

		static bool ColumnOpen(int col, int lowRow, int highRow)
		{
			for (int y = highRow; y <= lowRow; y++)
				if (Predicates.IsSolid(col, y)) return false;
			return true;
		}

		static string ColumnPicture(int col, int lowRow, int highRow)
		{
			var chars = new List<char>();
			for (int y = highRow; y <= lowRow; y++) chars.Add(Predicates.IsSolid(col, y) ? '#' : '.');
			return $"{col}:" + new string(chars.ToArray());
		}

		static void AfterClimb(Player p)
		{
			int row = ActExecutor.OriginCy(p);
			// 一点没升高就别回去重启,不然 start/done 空转到 MaxLift,还把人蹭下平台
			if (row >= _t.LiftFrom)
			{
				if (!Retry(Ph.Lift, "爬升", $"还在 {row},要到 {_f.Ay - 1}"))
					Fail($"爬不动:还在 {row},要到 {_f.Ay - 1}");
				return;
			}
			_ph = Ph.Lift;
			_t.Waited = 0;
		}

		// ── 骨架:地板 → 主柱 → 柱顶 → 屋顶 → 掉下 → 支柱 ──

		// 地板往外铺,屋顶往回铺
		static string Outward(bool outward) => (_f.Dir > 0) == outward ? "right" : "left";

		static void AfterFloor(Player p)
		{
			if (!PrimitiveOk(BridgeBuilder.Outcome, BridgeBuilder.Reason, Ph.Lift, "地板")) return;
			// 指定了列的 PillarUp 不会自己让开,所以这时候不能站到主柱那列上
			Advance(Ph.MainPillar);
			Need(PillarUp.Start(_kit.Platform.ToString(), PillarH, _f.MainCol, out string w), "砌主柱", w);
		}

		static void AfterMainPillar(Player p)
		{
			if (!PrimitiveOk(PillarUp.Outcome, PillarUp.Reason, Ph.Floor, "主柱")) return;
			Advance(Ph.SettleBelow);
			SettleAt.Start(_f.MainCol, out _);
		}

		static void OnPillarTop(Player p)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			// 上没上去:人在柱列上,而且脚在柱顶那一面上方
			if (cx != _f.MainCol || cy > _f.PillarTopRow - 1)
			{
				if (++_t.HopTries > MaxHopTries) { Fail($"没上到柱顶:({cx},{cy})"); return; }
				_ph = Ph.HopTop;
				_t.Waited = 0;
				HopUp.Start(_f.PillarTopRow, _f.MainCol, out _);
				return;
			}
			_t.HopTries = 0;
			// 屋顶就是此刻脚下那一行。别换成 PillarTopRow 推:曾经那么改过,整间房矮一格,人还站在屋顶那行上,屋顶铺不出来
			_f.RoofRow = cy + 1;
			Advance(Ph.Roof);
			Need(BridgeBuilder.Start(_kit.Platform.ToString(), Outward(false), Width, out string w), "铺屋顶", w);
		}

		static void AfterRoof(Player p)
		{
			if (!PrimitiveOk(BridgeBuilder.Outcome, BridgeBuilder.Reason, Ph.SettleTop, "屋顶")) return;
			// 横挪两格再掉:落点挨着支柱,又不会站进要砌的那格
			Advance(Ph.MoveOver);
			SettleAt.Start(ActExecutor.OriginCx(p) - 2 * _f.Dir, out _);
		}

		// 支柱站在旁边砌,不站在它上面
		static void AfterDrop(Player p)
		{
			_roomIdx = 0;
			Advance(Ph.SupportSettle);
			SettleAt.Start(_f.RoomCol(0, 2), out _);
		}

		static void BuildSupport(Player p)
		{
			Advance(Ph.Support);
			Need(PillarUp.Start(_kit.Platform.ToString(), SupportH, _f.RoomCol(_roomIdx, 0), out string w), "砌支柱", w);
		}

		static void AfterSupport(Player p)
		{
			if (!PrimitiveOk(PillarUp.Outcome, PillarUp.Reason, Ph.SupportSettle, $"支柱{_roomIdx}")) return;
			_roomIdx++;
			if (_roomIdx < _f.Rooms)
			{
				Advance(Ph.SupportSettle);
				SettleAt.Start(_f.RoomCol(_roomIdx, 2), out _);
				return;
			}
			Advance(Ph.BenchSettle);
			SettleAt.Start(_f.BenchCol, out _);
		}

		// ── 家具 ──

		static void PlaceBench(Player p)
		{
			// 人回到地板上了,按实际站的行校正地板行
			_f.FloorRow = ActExecutor.OriginCy(p);
			// 先合再放。椅子和墙要工作台才有配方,工作台自己只要木头、徒手能合;
			// 以前直接去放,背包里没有,一帧就"失败"
			if (Predicates.Have(_kit.Bench) < 1) CraftCoordinator.Craft(_kit.Bench, 1);
			if (Predicates.Have(_kit.Bench) < 1) { Fail($"合不出工作台({CraftCoordinator.LastStop})"); return; }
			// 人已经站在那儿了,原地放(python 那边也是 place_at,不是 walk_place)
			Advance(Ph.Bench);
			Need(PlaceAction.Start(_kit.Bench.ToString(), _f.BenchCol, _f.FloorRow, 1, 0, 0, true, out string w), "放工作台", w);
		}

		static void AfterBench(Player p)
		{
			if (Main.tile[_f.BenchCol, _f.FloorRow].HasTile) { Advance(Ph.Craft); return; }
			Fail($"工作台没放上 ({_f.BenchCol},{_f.FloorRow}):{PlaceAction.Outcome}");
		}

		static bool RecipeListed(int itemId)
		{
			for (int k = 0; k < Main.numAvailableRecipes; k++)
				if (Main.recipe[Main.availableRecipe[k]].createItem.type == itemId) return true;
			return false;
		}

		// 不够 want 就合差的那些;tag 非空时记一笔(合成报成功却少几件的事出过)
		static void TopUp(int item, int want, string tag)
		{
			int lack = want - Predicates.Have(item);
			if (lack <= 0) return;
			CraftCoordinator.Craft(item, lack);
			if (tag != null)
				DiagLog.Write($"[house] craft {tag} +{CraftCoordinator.LastCrafted} overflow={CraftCoordinator.LastOverflow} stop={CraftCoordinator.LastStop} 现有={Predicates.Have(item)}");
		}

		static void CraftAndFurnish(Player p)
		{
			// 背包得开着:原版只在开背包时扫身边的工作台(AdjTiles),不开的话要工作台的配方永远不出来
			Main.playerInventory = true;
			// 等【自己真要合的】那样出现在配方里;单间不做桌子,等桌子会等到超时(超时由 StepTimeout 兜)
			if (!RecipeListed(WantTables > 0 ? _kit.Table : _kit.Chair)) return;

			// 椅子先合:桌子排第一时老是只出 2 张,换了顺序才好
			TopUp(_kit.Chair, WantChairs, "chair");
			if (WantTables > 0) TopUp(_kit.Table, WantTables, "table");
			TopUp(_kit.Wall, WantWalls, null);

			if (ItemUseCoordinator.IsActive || RecedingNav.Active || SettleAt.IsRunning || PlaceAction.IsRunning) return;
			// 合不够不算失败,交给 Unstick 查来源表去采、去开箱
			foreach (var (item, want) in new[] { (_kit.Table, WantTables), (_kit.Chair, WantChairs), (_kit.Wall, WantWalls) })
			{
				if (want <= 0 || Predicates.Have(item) >= want) continue;
				if (!Unstick.Handle("house", Blocker.Item(item, want, "盖房缺料")))
					Fail($"弄不到 物品{item} {Predicates.Have(item)}/{want}:{Unstick.FailChain}");
				return;
			}
			// 火把例外:要凝胶,这时候弄不到,直接说清楚
			if (TorchCount(p) < WantTorches) { Fail($"火把只有 {TorchCount(p)}/{WantTorches},进屋前得先攒够(开箱砸罐)"); return; }

			if (WantTables > 0)
			{
				// 桌子摆在第 3/2/1 间,边摆边走到第 1 间
				var spots = Enumerable.Range(0, WantTables).Select(i => (TableCol(i), _f.FloorRow, _kit.Table.ToString())).ToList();
				DiagLog.Write($"[house] 摆桌前 背包桌子={Predicates.Have(_kit.Table)} 目标{spots.Count}个 mouseItem={MouseItemText()} 分布={Whereabouts(_kit.Table)}");
				Advance(Ph.Tables);
				Need(WalkPlace.Start(_f.RoomCol(0, 2), spots, out string w), "摆桌子", w);
				return;
			}
			Advance(Ph.Chairs);
			// 两三间没桌子,椅子分在各间,得走着摆;单间的椅子就在工作台旁边,人站在这儿原地放
			if (_f.Rooms > 1) Need(StartChairs(out string wm), "摆椅子", wm);
			else Need(PlaceAction.Start(_kit.Chair.ToString(), ChairCol(0), _f.FloorRow, 1, 0, 0, true, out string ws), "放椅子", ws);
		}

		static void AfterTables(Player p)
		{
			DiagLog.Write($"[house] tables → {WalkPlace.Outcome}/{WalkPlace.Reason} placed={WalkPlace.PlacedCount}");
			if (WalkPlace.Outcome != "done") { Fail($"桌子只摆了 {WalkPlace.PlacedCount}/{WantTables}:{WalkPlace.Outcome}"); return; }
			Advance(Ph.Chairs);
			Need(StartChairs(out string w), "摆椅子", w);
		}

		// 椅子在每间第 2 列,走到工作台那头为止。终点按 HopTries 奇偶换一头:同一方向重走一遍,够不着的还是够不着
		static bool StartChairs(out string why)
		{
			var spots = Enumerable.Range(0, WantChairs).Select(i => (ChairCol(i), _f.FloorRow, _kit.Chair.ToString())).ToList();
			int dest = _t.HopTries % 2 == 0 ? _f.BenchCol : _f.Col(2);
			DiagLog.Write($"[house] 摆椅前 背包椅子={Predicates.Have(_kit.Chair)} 目标{spots.Count}个 mouseItem={MouseItemText()} 分布={Whereabouts(_kit.Chair)}");
			return WalkPlace.Start(dest, spots, out why);
		}

		// 墙从最后一间往回铺:摆完椅子人就在那头,顺手就砌,不用先跑回第一间
		static void AfterChairs(Player p)
		{
			DiagLog.Write($"[house] chairs → 背包椅子={Predicates.Have(_kit.Chair)}");
			_roomIdx = _f.Rooms - 1;
			// 单间人就站在地板上,直接砌;PlaceWalls 够不着的格子自己会跳着去
			if (_f.Rooms == 1) { Advance(Ph.Walls); StartWalls(0); return; }
			GoToRoom(_roomIdx);
		}

		static void GoToRoom(int room)
		{
			Advance(Ph.WallSettle);
			SettleAt.Start(_f.RoomCol(room, 3), out _);
		}

		// ── 每间背景墙 + 火把 ──

		static void AtRoomForWalls(Player p)
		{
			// 房子盖在实地上时人本来就在地板层,没有更高的面可跳,硬跳 300 帧也到不了
			if (ActExecutor.OriginCy(p) <= _f.FloorRow && p.velocity.Y == 0f) { Advance(Ph.Walls); StartWalls(_roomIdx); return; }
			Advance(Ph.WallHop);
			HopUp.Start(_f.FloorRow, _f.RoomCol(_roomIdx, 3), out _);
		}

		static void StartWalls(int room)
			=> Need(PlaceWalls.Start(_kit.Wall.ToString(), RoomWallCells(room).ToList(), out string w), "铺墙", w);

		// 每间铺完墙紧接着放一个火把:这间第 3 列、屋顶往下第 2 行
		static void PlaceTorch(Player p)
		{
			_torch = (_f.RoomCol(_roomIdx, 2), _f.RoofRow + 2);
			Advance(Ph.Torch);
			PlaceAction.Start(TorchItem(p).ToString(), _torch.x, _torch.y, 1, 0, 0, true, out _);
		}

		static void AfterTorch(Player p)
		{
			// NPC 要光源才肯住,少一个火把这间就不算数
			if (!Main.tile[_torch.x, _torch.y].HasTile) { Fail($"第{_roomIdx + 1}间火把没放上 ({_torch.x},{_torch.y}):{PlaceAction.Outcome}"); return; }
			_roomIdx--;
			if (_roomIdx >= 0) { GoToRoom(_roomIdx); return; }
			Inspect();
		}

		// ── 验收与补缺 ──

		// 缺东西先自己补:少一张椅子就整栋报废太亏,缺什么、缺在哪验收时都知道了。
		// 一轮不够(合料/走位/放置每轮都可能失手一次),所以【缺的还在变少就接着补】,连着几轮不动才认输
		static void Inspect()
		{
			string missing = AuditHouse();
			if (missing == null) { Done(); return; }

			int structural = _fixTiles.Count + _fixWalls.Count + _fixDig.Count;
			int lack = _fixList.Count + structural;
			if (lack < _t.LastLack) { _t.LastLack = lack; _t.FixStall = 0; }
			else if (++_t.FixStall > FixStallMax) { Fail($"补了{_t.FixRounds}轮没进展,还缺:{missing}"); return; }
			if (++_t.FixRounds > FixRoundsMax) { Fail($"补{FixRoundsMax}轮还缺:{missing}"); return; }

			// 结构先补:地板/屋顶/柱子缺一格,原版就不认这间房
			if (structural > 0)
			{
				_t.Dig = _fixTileIdx = 0;
				DiagLog.Write($"[house] 第{_t.FixRounds}轮补缺,先补结构:方块{_fixTiles.Count} 墙{_fixWalls.Count} 挖{_fixDig.Count};缺 {missing}");
				Advance(Ph.FixStruct);
			}
			else if (_fixList.Count > 0)
			{
				DiagLog.Write($"[house] 第{_t.FixRounds}轮补缺,补家具 {_fixList.Count} 件;缺 {missing}");
				Advance(Ph.FixCraft);
			}
			else Fail($"验收不合格:{missing}");
		}

		// 补结构:先挖通内腔,再一格格补方块(PlaceAnywhere,和铺桥面同一套:够不着自己走、没锚自己造),再补墙
		static void FixStructure(Player p)
		{
			// 内腔堵着石头时墙铺了也白铺,原版 CheckRoom 照样不认
			if (NextCell(_fixDig, Predicates.IsWall, "[house] ({0},{1})挖不掉,跳过", out var d))
			{
				if (ClearWay.Dig(p, d.x, d.y, "房内堵着")) return;
				// 够不着就往那边挪;房子就这么宽,挪几步总能够着
				if (ActExecutor.OriginCx(p) < d.x) p.controlRight = true;
				else p.controlLeft = true;
				return;
			}

			while (_fixTileIdx < _fixTiles.Count)
			{
				var (x, y) = _fixTiles[_fixTileIdx];
				if (Predicates.IsGround(x, y)) { _fixTileIdx++; continue; }
				int block = PickBlock(Main.LocalPlayer);
				if (block < 0) { DiagLog.Write("[house] 没方块补结构了"); break; }
				_fixTileIdx++;
				if (PlaceAnywhere.Start(block.ToString(), x, y, out _)) return;
			}

			if (_fixWalls.Count > 0)
			{
				var cells = _fixWalls.ToList();
				_fixWalls.Clear();
				if (Predicates.Have(_kit.Wall) < cells.Count) CraftCoordinator.Craft(_kit.Wall, cells.Count);
				if (PlaceWalls.Start(_kit.Wall.ToString(), cells, out _)) return;
			}
			// 结构补过了,家具还缺就接着补家具,否则回去重验
			Advance(_fixList.Count > 0 ? Ph.FixCraft : Ph.Fix);
		}

		// 补家具:缺料整个交给 Unstick(走回工作台、开背包、合成、材料不够再往下递归),这里只等它跑完。
		// 必须在工作台旁边合:验收时人在房子另一头,原地合只会 no_recipe
		static void FixFurniture(Player p)
		{
			// 这一步自己再记一次等待(加上 Tick 里那次,实际是双倍速)
			if (++_t.Waited > StepTimeout * 4) { Fail($"补料超时:{Unstick.FailChain}"); return; }
			foreach (var (_, _, item) in _fixList)
			{
				if (Predicates.Have(item) >= 1) continue;
				if (!Unstick.Handle("house", Blocker.Item(item, 1, "补家具缺料")))
					Fail($"补料弄不到 {item}:{Unstick.FailChain}");
				return;
			}
			var spots = _fixList.Select(f => (f.wx, f.wy, f.item.ToString())).ToList();
			Advance(Ph.Fix);
			Need(WalkPlace.Start(_f.BenchCol, spots, out string w), "补家具", w);
		}

		// 补完回去重验;缺不缺、有没有进展统一由 Inspect 判
		static void Recheck(Player p)
		{
			if (AuditHouse() == null) { Advance(Ph.Reclaim); return; }
			_ph = Ph.Torch;
			_t.Waited = 0;
		}

		// 腾位置时扔在地上的东西走过去捡回来。捡不回也不算失败:房子成了,东西还在地上,下次路过照样捡
		static void PickUpThrown(Player p)
		{
			bool left = ThrowItems.AnyOnGround(out int gx, out int gy);
			if (left && ++_t.Reclaim <= MaxReclaim)
			{
				DiagLog.Write($"[house] 第{_t.Reclaim}趟去捡回扔掉的东西 ({gx},{gy})");
				RecedingNav.Start(gx, gy, RecedingNav.Mode.Reach);
				_t.Waited = 0;
				return;
			}
			if (left) DiagLog.Write($"[house] 跑了{MaxReclaim}趟还剩{ThrowItems.Thrown.Count}件在地上,不捡了");
			ThrowItems.Forget();
			Done();
		}

		// 家具占好几格,原版只在原点那格记类型,所以按类型查,不按 HasTile
		static bool HasType(int x, int y, int type)
		{
			if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return false;
			Tile t = Main.tile[x, y];
			return t.HasTile && t.TileType == type;
		}

		// 原点可能落在旁边一格(放置的对齐点不一定是我指的那格),周围 3x3 都算
		static bool HasTypeNear(int x, int y, int type)
		{
			for (int dx = -1; dx <= 1; dx++)
				for (int dy = -1; dy <= 1; dy++)
					if (HasType(x + dx, y + dy, type)) return true;
			return false;
		}

		// 完工验收:每一格实地看。"placed=4" 只说明挥了四下,不说明四张椅子落了地。
		// 返回 null = 合格;否则是缺什么、在哪(每类最多列 3 处)。补缺清单同时填进 _fix* 几张表。
		// 火把不在这儿验:每间放完当场查过(AfterTorch),事后按公式反推会算到另一格,把齐全的房子报成缺火把
		static string AuditHouse()
		{
			var bad = new List<string>();
			_fixList.Clear(); _fixTiles.Clear(); _fixWalls.Clear(); _fixDig.Clear();
			_fixTileIdx = 0;
			int row = _f.FloorRow;

			for (int i = 0; i < WantChairs; i++)
			{
				int x = ChairCol(i);
				if (HasTypeNear(x, row, TileID.Chairs)) continue;
				bad.Add($"椅({x},{row})");
				_fixList.Add((x, row, _kit.Chair));
			}
			for (int i = 0; i < WantTables; i++)
			{
				int x = TableCol(i);
				if (HasTypeNear(x, row, TileID.Tables)) continue;
				bad.Add($"桌({x},{row})");
				_fixList.Add((x, row, _kit.Table));
			}
			for (int r = 0; r < _f.Rooms; r++) AuditInterior(r, bad);

			// 结构:地板、屋顶是横线,主柱、支柱是竖线,每格都得能踩
			AuditLine(bad, "地板", _f.Col(1), row + 1, _f.Dir, 0, _f.Cols);
			if (_f.RoofRow > 0) AuditLine(bad, "屋顶", _f.Col(1), _f.RoofRow, _f.Dir, 0, _f.Cols);
			AuditLine(bad, "主柱", _f.MainCol, row, 0, -1, PillarH);
			for (int r = 0; r < _f.Rooms; r++)
				AuditLine(bad, $"支柱{r + 1}", _f.RoomCol(r, 0), row, 0, -1, SupportH);

			if (bad.Count == 0) return null;
			string all = string.Join(" ", bad);
			DiagLog.Write($"[house] AUDIT 缺 {bad.Count} 处: {all}");
			// 只缺结构时给全文(要去补的就是这些);合不合格最终还是原版 moveRoom 说了算
			bool onlyStructure = _fixList.Count == 0 && _fixTiles.Count + _fixWalls.Count + _fixDig.Count > 0;
			if (onlyStructure || bad.Count <= 6) return all;
			return $"缺{bad.Count}处 {string.Join(" ", bad.Take(6))}…";
		}

		// 一间的内腔:墙清单就是铺墙的那张(放置的权威顺序),报告和结构件一样限流,一间缺 20 格不刷 20 行
		static void AuditInterior(int room, List<string> bad)
		{
			int noWall = 0, blocked = 0;
			foreach (var (x, y) in RoomWallCells(room))
			{
				Tile t = Main.tile[x, y];
				// 内腔里【不该有】的也要查:原版 StartRoomCheck 从这儿洪泛,起点实心直接判死,中间有块把空间切碎。
				// 家具(frameImportant)不算堵,平台也不挡,所以只认 IsWall
				if (Predicates.IsWall(x, y) && !Main.tileFrameImportant[t.TileType])
				{
					if (++blocked <= 3) bad.Add($"堵({x},{y})");
					_fixDig.Add((x, y));
				}
				// 野生墙也有 WallType,原版不认,要换成房屋墙
				if (!Main.wallHouse[t.WallType])
				{
					if (++noWall <= 3) bad.Add($"墙({x},{y})");
					_fixWalls.Add((x, y));
				}
			}
			if (noWall > 3) bad.Add($"第{room + 1}间墙还缺{noWall - 3}处");
			if (blocked > 3) bad.Add($"第{room + 1}间还堵{blocked - 3}处");
		}

		// 一条线段上每一格都得能踩(实心或平台);缺的记进 _fixTiles 交给 PlaceAnywhere
		static void AuditLine(List<string> bad, string name, int x, int y, int stepX, int stepY, int len)
		{
			int miss = 0;
			for (int k = 0; k < len; k++, x += stepX, y += stepY)
			{
				if (Predicates.IsGround(x, y)) continue;
				if (++miss <= 3) bad.Add($"{name}({x},{y})");
				_fixTiles.Add((x, y));
			}
			if (miss > 3) bad.Add($"{name}还缺{miss - 3}处");
		}

		// ───────── 收尾 ─────────

		static void Done()
		{
			Outcome = "done";
			_ph = Ph.Done;
			DiagLog.Write($"[house] done rooms={_f.Rooms} x0={_f.X0} floor_row={_f.FloorRow}");
			// 多间的登记成蓝图,寻路不许挖;单间是肉山桥起点,捅向导还得挖它的地板,不登记
			if (_f.Rooms > 1)
			{
				int a = _f.Col(1), b = _f.MainCol;
				Blueprints.Mark(Math.Min(a, b), _f.RoofRow, Math.Max(a, b), _f.FloorRow + 1);
			}
			Chatter.Say($"[AiTerra] 房子盖好了 ({_f.X0},{_f.FloorRow}) {_f.Rooms}间", 120, 255, 120);
			if (_f.Rooms == 1) SingleRoomExtras();
		}

		static void SingleRoomExtras()
		{
			// 椅子那列底下得是岩浆:晚上 NPC 坐椅子上,捅他就是挖这一列的地板。不合格不算失败,但当场说,免得最后一步才发现白忙
			bool lava = Predicates.LavaBelow(ChairWx, ChairWy + 1);
			DiagLog.Write($"[house] 椅子({ChairWx},{ChairWy}) 底下是岩浆={lava}");
			if (!lava) Chatter.Say($"[AiTerra] 注意:椅子({ChairWx},{ChairWy})底下不是岩浆,捅不下去", 255, 200, 120);

			// 盖完把爆破专家指进来;房子合不合格让原版判,失败信息说明差什么
			if (AssignHome.Try(NPCID.Demolitionist, _torch.x, _torch.y, out string why))
				Chatter.Say($"[AiTerra] {AssignHome.LastNote}", 120, 255, 120);
			else
				Chatter.Say($"[AiTerra] 指派住房失败:{why}", 255, 200, 120);
		}

		// 原语 Start 失败不会置 IsRunning;不看返回值就会当成"这步跑完了",真原因(没东西/够不着)全丢
		static bool Need(bool started, string what, string why)
		{
			if (!started) Fail($"{what} 启动失败:{why}");
			return started;
		}

		// 原语没做成不等于房子失败:它内部已经走过 Unstick 栈,栈放弃才回到这儿,而世界已经被栈改过
		// (补了料/挖开了/让了位),同一步再来一次往往就成。重来几次还不行才判失败
		static bool PrimitiveOk(string outcome, string reason, Ph redoFrom, string what)
		{
			if (outcome == "done") return true;
			string detail = $"{outcome}/{reason}";
			if (!Retry(redoFrom, what, detail)) Fail($"{what}:{detail}");
			return false;
		}

		static bool Retry(Ph from, string what, string detail)
		{
			if (_t.RetryAt != from) { _t.RetryAt = from; _t.RetryN = 0; }
			_t.RetryN++;
			if (_t.RetryN > MaxRetry) return false;
			DiagLog.Write($"[house] {what} 第{_t.RetryN}/{MaxRetry}次重来:{detail}");
			_ph = from;
			_t.Waited = 0;
			return true;
		}

		static void Advance(Ph next)
		{
			_ph = next;
			_t.Waited = 0;
			DiagLog.Write($"[house] → {next}" + (_f.Rooms > 1 ? $" room={_roomIdx}" : ""));
			// 椅子少过一把:只可能丢在某两步之间,所以换步时清点一次(每帧打会刷屏)
			if (next is Ph.Bench or Ph.Craft or Ph.Tables or Ph.Chairs)
				DiagLog.Write($"[house] 清点椅子@{next} {Whereabouts(_kit.Chair)}");
		}

		// 卡死:记下原因、停在 Done(不再 Tick),聊天里红字说一声
		static void Fail(string why)
		{
			(Outcome, Reason, _ph) = ("stuck", why, Ph.Done);
			DiagLog.Write("[house] FAIL " + why);
			Chatter.Say("[AiTerra] 盖房失败: " + why, 255, 120, 120);
		}

		static string MouseItemText()
			=> Main.mouseItem is { IsAir: false } m ? $"{m.type}x{m.stack}" : "空";

		// 数量对不上时要看的是"在哪",不是"有几个":各背包格、鼠标上拎着的(换槽/丢东西都经过它)、地上的(扔了没捡回)
		static string Whereabouts(int id)
		{
			Player p = Main.LocalPlayer;
			if (p == null) return "?";
			var parts = new List<string>();
			int held = 0;
			for (int s = 0; s < p.inventory.Length; s++)
			{
				Item it = p.inventory[s];
				if (it is not { IsAir: false } || it.type != id) continue;
				parts.Add($"[{s}]x{it.stack}");
				held += it.stack;
			}
			if (Main.mouseItem is { IsAir: false } m && m.type == id) { parts.Add($"[鼠标]x{m.stack}"); held += m.stack; }
			int ground = Main.item.Where(g => g != null && g.active && g.type == id).Sum(g => g.stack);
			if (ground > 0) parts.Add($"[地上]x{ground}");
			return (parts.Count > 0 ? string.Join(" ", parts) : "无") + $" 共{held}(+地{ground})";
		}

		public static string StatusJson()
		{
			static string Str(string s) => "\"" + s + "\"";
			var fields = new (string key, string val)[]
			{
				("outcome", Str(Outcome)),
				("running", IsRunning ? "true" : "false"),
				("phase", Str(_ph.ToString().ToLowerInvariant())),
				("reason", Str((Reason ?? "").Replace("\\", "\\\\").Replace("\"", "\\\""))),
				("rooms", _f.Rooms.ToString()),
				("room_idx", _roomIdx.ToString()),
				("x0", _f.X0.ToString()),
				("floor_row", _f.FloorRow.ToString()),
				("width", Width.ToString()),
				("dir", _f.Dir.ToString()),
			};
			return "{" + string.Join(",", fields.Select(f => $"\"{f.key}\":{f.val}")) + "}";
		}
	}
}
