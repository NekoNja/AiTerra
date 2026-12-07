using System;
using System.Collections.Generic;
using Terraria;

namespace AiTerra
{
	// 让某一格出现方块/平台/家具。调用方只要结果,过程全在这里解决。
	//
	// 放置只有三个硬条件:够得着、那格空着、贴着东西(有锚)。前两条能自己造出来:够不着就挪脚,身子挡着就让开。
	// 没锚就从有锚的地方接一串过去:人站着,脚下必是实处,旁边那格就有锚;放出来的又成了下一格的锚。
	// 所以结构上"放不出来"只剩两种:目标本身是熔岩(放会烧掉的东西),或者一路被熔岩/实心隔断。
	public static class PlaceAnywhere
	{
		enum Stage { Idle, Step, Move, Done }

		// ── 节奏和上限 ──
		const int FrameBudget = 60 * 90;
		const int CellBudget = 150;          // 链上一格最多耗这么多帧,超了换条链
		const int RebuildBudget = 8;
		const int RowGap = 4;                // 行差超过这个,横着走永远够不到,先造站位
		const int LandFrames = 25;           // 一跳大约 20 帧落地;过了还压着就别再等
		const int PulseFrames = 60;
		const int AsideReach = 5;            // 让位最多往外找几列(tileRangeX=5,再远够不着)
		const int AsideRows = 3;             // 上下找几行:半砖/坡地上落脚点未必和目标同高
		const int HeadRoom = 3;              // 人头顶留几行不许砌,跳出去要这点空间
		const int PushedStill = 20;          // 朝目标推了这么多帧还没换列 = 被顶住了
		const int AsideBudget = 4;           // 同一格让位这么多次还压着就换链

		// BFS 往外扩的方向:下、上、左、右(顺序决定等长时选哪条链)
		static readonly int[] StepX = { 0, 0, -1, 1 };
		static readonly int[] StepY = { 1, -1, 0, 0 };

		static Stage _stage = Stage.Idle;
		static string _what = "";
		static (int x, int y) _goal;
		static int _madeTile = -1;           // 这件东西造的砖种;手上没这件了就只能信它

		// 接锚链:_links[0] 贴着锚,最后一格是目标
		static readonly List<(int x, int y)> _links = new();
		static int _next;
		static int _age, _linkAge, _rebuilt;
		static readonly HashSet<(int, int)> _bad = new();   // 反复放不上的格,接链时绕开

		// 推了却没挪窝的检测
		static int _lastCol = int.MinValue;
		static int _pushedStill;

		// 【只认自己发出去的那一下放置的结果】(11-19 联机第五天 克 bug 8:模板盖房 (3161,459) 卡死)。
		// PlaceAction.Outcome 是全局的,别人(那次是克手动 /place)放到一半留下的 blocked/out_of_reach 一直挂着;
		// 这边开新格第一帧读到旧结果,走"报够不着就等下一帧",从此再不发 PlaceAction,干等 151 帧 → 重算链 → 又读到它,
		// 9 次后 STUCK。现在发了才记,读一次就清;没发过就不看 PlaceAction.Outcome
		static bool _mine;

		// 让位:【落脚点要真站得下】。以前只看脚下有地、不压目标、够得着,不看身子那几格空不空
		// (11-19 克 bug 8:人在 (3158..3159,460) 放 (3159,459),链先在右边放了 (3160,460)(3160,459),让位挑了 3161 列,
		// 正好隔着刚放的两块,SettleAt 推 300 帧过不去、超时,回来又挑 3161,46 秒一直"让位中";Move→Step 每次清格计时,
		// 卡格判据永远到不了)。现在:身子那几格要空;横移/寻路去了没站上的落脚点拉黑(_badAside);
		// 同一格让位超过 AsideBudget 次还压着就换条链
		static readonly HashSet<(int, int)> _badAside = new();
		static (int x, int y) _asideAt = (-1, -1);
		static int _asideTries;
		static bool _asideByNav;             // 这次让位起的是寻路(只有这时才看 RecedingNav.LastStop)

		// 每条"什么也没做就 return"的分支都留个名字,同一处待满 PulseFrames 帧报一次。人不动时只能靠它查卡在哪
		static string _spot = "";
		static int _pulse;

		public static bool IsRunning => _stage is Stage.Step or Stage.Move;
		public static string Reason = "";
		public static string Outcome = "idle";   // idle running done stuck no_item stopped

		// ───────── 开工 ─────────

		public static bool Start(string itemName, int tx, int ty, out string why)
		{
			var me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;
			_what = itemName;
			_goal = (tx, ty);
			Item first = Carried(me);
			_madeTile = first != null && first.createTile >= 0 ? first.createTile : -1;
			bool dd2Says = Dd2.BlockSecondStand(_madeTile, out why) || Dd2.BlockSecondStand(itemName, out why);
			if (dd2Says) return false;
			ResetRun();

			if (Occupied(tx, ty))
			{
				// 【占着的是不是要放的这个】:以前被占就报 done(11-05 直播 4.6:挑的位置有别的东西,地狱熔炉没放上也报 done)
				if (!SameAsItem(tx, ty))
					return Refuse(out why, "stuck", $"({tx},{ty})已经有别的东西(tile {Main.tile[tx, ty].TileType}),放不了{itemName}");
				(Outcome, _stage) = ("done", Stage.Done);
				DiagLog.Write($"[placeany] ({tx},{ty}) 本来就是{itemName}");
				return true;
			}
			// 【先问有没有货,再谈放哪】:接链只做几何搜索,不知道背包里有没有;手上没料时它会报"接不到有锚的地方",
			// 把调用方指去找更宽敞的地方,真相却是根本没得放(现场:没工作台,报锚点问题,人白跑一趟)
			if (PlaceAction.ResolveSlot(itemName) < 0)
				return Refuse(out why, "no_item", $"背包里没有{itemName}");
			// 岩浆格能放:按下去那帧会先抹掉液体(Concessions.ClearLavaForPlacement)。
			// 只拦【会被烧掉】的:平台放进去当场没了,人以为搭上了其实还在往下掉
			if (LavaEats(tx, ty))
				return Refuse(out why, "stuck", $"({tx},{ty})是熔岩,{_what}放进去会被烧掉");

			// 【多格家具走原版判据,不走单格锚点】:单格锚点(四邻随便有东西)是给方块/平台的,
			// 工作台这种 2x1 要的是每一列正下方都有合格支撑。拿单格尺子量,放不上时报"四周没锚点",
			// 把人指去找宽敞地方,真相往往只是左半边下面空一格(现场:(2001,326) 放工作台,(2001,327) 悬空)
			if (IsMultiCell(out int furn))
				return StartFurniture(furn, out why);

			if (!Build(out string chainWhy))
				return Refuse(out why, "stuck", chainWhy);
			var head = _links[0];
			DiagLog.Write($"[placeany] ({tx},{ty}) 要接{_links.Count}格,从({head.x},{head.y})起");
			_stage = Stage.Step;
			return true;
		}

		static void ResetRun()
		{
			_age = _linkAge = _next = _rebuilt = 0;
			_bad.Clear();
			_lastCol = int.MinValue;
			_pushedStill = 0;
			_asideByNav = false;
			_spot = "";
			_pulse = 0;
			_mine = false;
			_badAside.Clear();
			_asideAt = (-1, -1);
			_asideTries = 0;
			(Outcome, Reason) = ("running", "");
		}

		static bool StartFurniture(int furn, out string why)
		{
			why = "";
			var (gx, gy) = _goal;
			// 能挂墙的(火把)后面有墙就直接放(11-10 直播床房:火把 (2313,780) 后面有石墙,
			// 只看脚下支撑报 NoFooting,unstick 往屋子半空 (2313,781) 补方块,四邻全空补不上,转 3 轮 9 秒)
			if (WallHangOk(furn, gx, gy))
			{
				OnlyGoal();
				DiagLog.Write($"[placeany] ({gx},{gy}) 后面有墙,挂墙直接放");
				return true;
			}
			bool fits = PlaceSpot.Check(furn, gx, gy, PlaceSpot.Fill.Block, out var blocker);
			if (fits)
			{
				OnlyGoal();
				DiagLog.Write($"[placeany] 家具({gx},{gy}) 原版判可放,直接放");
				return true;
			}
			// 交给 unstick:缺支撑补一格、挡着的挖掉、够不着走过去。它接手了就让相位机等,Tick 里每轮重问
			if (!Unstick.Handle("placeany-furn", blocker))
				return Refuse(out why, "stuck", blocker.ToString());
			Outcome = "running";
			OnlyGoal();
			return true;
		}

		// 只放目标这一格(家具/挂墙):链就是它自己
		static void OnlyGoal()
		{
			_links.Clear();
			_links.Add(_goal);
			_stage = Stage.Step;
		}

		// Start 里的失败:不动 _stage(和原来一样),只记结果
		static bool Refuse(out string why, string outcome, string text)
		{
			why = text;
			(Outcome, Reason) = (outcome, text);
			DiagLog.Write($"[placeany] {(outcome == "no_item" ? "NO_ITEM" : "STUCK")} {text}");
			return false;
		}

		public static void Stop()
		{
			if (IsRunning) DiagLog.Write($"[placeany] 停下 目标{_goal} 链{_next}/{_links.Count}");
			Outcome = Outcome == "running" ? "stopped" : Outcome;
			_stage = Stage.Idle;
		}

		// ───────── 手上这件 ─────────

		// 要放的这件现在在哪格(顺手把鼠标上拎着的收回背包),没有返回 null
		static Item Carried(Player me)
		{
			int at = PlaceAction.ResolveSlot(_what);
			return at < 0 ? null : me?.inventory[at];
		}

		static Item PlaceableCarried()
		{
			Item it = Carried(Main.LocalPlayer);
			return it is { IsAir: false, createTile: >= 0 } ? it : null;
		}

		// 锚点【跟着料走】:平台按 3x3 含斜角、认背景墙;方块按四邻。判据只认 Anchors 那一份
		// (自己另写过一次 3x3 的,7 格全判反)
		static bool Anchored(int col, int row)
		{
			Item it = PlaceableCarried();
			if (it != null && Main.tileSolidTop[it.createTile]) return Anchors.Platform(col, row);
			return Anchors.Block(col, row);
		}

		// 1x1、贴墙能挂的(火把)。11-11 测试:火把的 AnchorWall 读出来不是 true(原版火把挂墙不走这项),
		// 照样被当缺支撑去垫银矿,所以火把按 Sets.Torch 认
		static bool WallHangOk(int itemId, int col, int row)
		{
			if (itemId <= 0 || !Predicates.InBounds(col, row) || Main.tile[col, row].WallType == 0) return false;
			var sample = new Item();
			sample.SetDefaults(itemId);
			int made = sample.createTile;
			if (made < 0) return false;
			var shape = Terraria.ObjectData.TileObjectData.GetTileData(made, sample.placeStyle);
			bool single = shape != null && shape.Width == 1 && shape.Height == 1;
			return single && (shape.AnchorWall || Terraria.ID.TileID.Sets.Torch[made]);
		}

		// 是不是多格家具(工作台/熔炉/铁砧/桌椅):有原版 TileObjectData 的就是,没有的是方块/平台。
		// 【平台也有 TileObjectData】,可它 1x1、四邻有东西就能贴,该走接链;当家具的话只会对着悬空格一直挥
		// (1104 地狱桥起点 (2563,1640) 挥了 3500 帧 rejected_no_anchor_hint,链 0/1)
		static bool IsMultiCell(out int itemId)
		{
			Item it = PlaceableCarried();
			itemId = it?.type ?? -1;
			if (it == null) return false;
			var shape = Terraria.ObjectData.TileObjectData.GetTileData(it.createTile, it.placeStyle);
			if (shape == null) return false;
			return !(shape.Width == 1 && shape.Height == 1 && Main.tileSolidTop[it.createTile]);
		}

		// 判空跟游戏一致看 HasTile,不看 tileSolid(草/藤/火把不实心但占位,按实心判空会反复选中同一格报 occupied)。
		// 但 tileCut 的草/藤/小花不算占着:放东西时原版直接顶掉(和 PlaceSpot.Check 同一判据;
		// 11-06 测:StationPlace 挑的位置挂着藤蔓 52,按 HasTile 判成有东西,水晶球没放)
		static bool Occupied(int col, int row) =>
			Predicates.InBounds(col, row) && Main.tile[col, row] is { HasTile: true } here && !Main.tileCut[here.TileType];

		// 那格放着的就是这件造的那种砖(手上没这件了就信上次记下的)
		static bool SameAsItem(int col, int row)
		{
			Item it = PlaceableCarried();
			if (it != null) _madeTile = it.createTile;
			return _madeTile < 0 || Main.tile[col, row].TileType == _madeTile;
		}

		static bool LavaEats(int col, int row) => Predicates.IsLava(col, row) && Concessions.BurnsInLava(_what);

		// 链能经过的格:界内、空着、不是会烧掉东西的岩浆、没被拉黑
		static bool Free(int col, int row) =>
			Predicates.InBounds(col, row) && !Occupied(col, row) && !LavaEats(col, row) && !_bad.Contains((col, row));

		// ───────── 接锚链 ─────────

		// 先试绕开身子的链;两侧悬空时人根本让不开(跳上去 2 格,链上更高的格又进了身子,跳→等 151 帧→重算,循环不停),
		// 不行再放宽身体格(人到跟前会让开)。"不许封住头顶"那条永远不放宽:砌完人出不来,A* 也搜不出路
		static bool Build(out string why) => Chain(true, out why) || Chain(false, out why);

		static bool Chain(bool avoidBody, out string why)
		{
			why = "";
			_links.Clear();
			Player who = Main.LocalPlayer;

			// 身子那几格:脚所在行往上 3 行
			int bodyL = 0, bodyR = -1, feetRow = 0;
			if (avoidBody && who != null)
			{
				(bodyL, bodyR) = Predicates.BodyCols(who);
				feetRow = ActExecutor.OriginCy(who);
			}
			bool inBody(int col, int row) => avoidBody && col >= bodyL && col <= bodyR && row <= feetRow && row >= feetRow - 2;
			// 【绝不把自己封在里面】:链是最短路,不知道人站哪,砌完头顶就出不去。只管人头顶那一列上方 HeadRoom 行
			bool overHead(int col, int row)
			{
				if (who == null) return false;
				var cols = Predicates.BodyCols(who);
				if (col < cols.left || col > cols.right) return false;
				int crown = Predicates.BodyRows(who).top;
				return row < crown && crown - row <= HeadRoom;
			}

			// 目标自己被拉黑 = 它反复放不上,再找路也是绕回它
			if (_bad.Contains(_goal)) { why = $"({_goal.x},{_goal.y})自己就放不上"; return false; }

			// 从目标往外广搜,第一个有锚的格就是链头;沿来路指针走回目标
			var cameFrom = new Dictionary<(int, int), (int, int)> { [_goal] = _goal };
			var open = new Queue<(int x, int y)>();
			open.Enqueue(_goal);
			while (open.Count > 0)
			{
				var (ox, oy) = open.Dequeue();
				if (Anchored(ox, oy))
				{
					(int, int) walk = (ox, oy);
					_links.Add(walk);
					while (walk != _goal)
					{
						walk = cameFrom[walk];
						_links.Add(walk);
					}
					return true;
				}
				for (int k = 0; k < StepX.Length; k++)
				{
					int nx = ox + StepX[k], ny = oy + StepY[k];
					if (cameFrom.ContainsKey((nx, ny))) continue;
					if (!Free(nx, ny) || inBody(nx, ny) || overHead(nx, ny)) continue;
					cameFrom[(nx, ny)] = (ox, oy);
					open.Enqueue((nx, ny));
				}
			}
			// 别一律说"被熔岩隔断":头顶那几行是我们自己不许砌的,那是人站错了地方,挪一步就有路
			why = $"({_goal.x},{_goal.y})接不到任何有锚的地方(要么被熔岩/实心隔断,要么绕不开人头顶那{HeadRoom}行)";
			return false;
		}

		// ───────── 站位 ─────────

		// 身子压着没:原版矩形相交,不拿 OriginCy±2 估(半砖上身子跨 4 行,估会错)。让位和 Tick 共用这一个
		static bool Overlaps(Player me, int col, int row) => Predicates.BodyOverlaps(me, col, row);

		// 够不着时往哪列走;没有落脚列就原地(调用方据此判"要造一个")
		static int ColumnToward(Player me, int col, int row)
		{
			int best = FindStand(me, col, row).col;
			return best >= 0 ? best : ActExecutor.OriginCx(me);
		}

		// 【站哪才能放 (col,row)】:脚下有地、站上去一格都不压它、身子那几格站得进、没被拉黑、站上去够得着。
		// 由近到远(离目标 身宽+1..AsideReach 列,先左后右,行从上到下),取离人最近的;没有返回 (-1,-1) 让调用方交栈。
		// 全按真碰撞箱算:近似会把"其实压着"判成"没压着",放不出来又不知道为什么
		static (int col, int row) FindStand(Player me, int col, int row)
		{
			int nowCol = ActExecutor.OriginCx(me);
			var body = Predicates.BodyCols(me);
			(int col, int row) pick = (-1, -1);
			int pickCost = int.MaxValue;
			for (int off = body.right - body.left + 1; off <= AsideReach; off++)
			{
				for (int side = -1; side <= 1; side += 2)
				{
					int sc = col + side * off;
					if (sc < 1 || sc > Main.maxTilesX - 2) continue;
					for (int sr = row - AsideRows; sr <= row + AsideRows; sr++)
					{
						bool good = Predicates.IsSolid(sc, sr + 1)
							&& !BoxCovers(me, sc, sr, col, row)
							&& BoxClear(me, sc, sr)                  // 11-19 克 bug 8
							&& !_badAside.Contains((sc, sr))         // 去过、没站上的
							&& ReachFromStand(me, sc, sr, col, row);
						if (!good) continue;
						int cost = Math.Abs(sc - nowCol) + Math.Abs(sr - row);
						if (cost >= pickCost) continue;
						pickCost = cost;
						pick = (sc, sr);
					}
				}
			}
			return pick;
		}

		// 人中心在 standCol 列、脚踩 standRow+1 行时碰撞箱的左上角(像素)
		static (float left, float top) BoxAt(Player me, int standCol, int standRow)
		{
			float left = standCol * 16f + 8f - me.width / 2f;
			float top = (standRow + 1) * 16f - me.height;
			return (left, top);
		}

		// 站在那里时碰撞箱盖不盖住 (col,row)。和 Collision.EmptyTile 同一把尺子:矩形严格相交
		static bool BoxCovers(Player me, int standCol, int standRow, int col, int row)
		{
			var (left, top) = BoxAt(me, standCol, standRow);
			float cellL = col * 16f, cellT = row * 16f;
			return left < cellL + 16f && cellL < left + me.width
				&& top < cellT + 16f && cellT < top + me.height;
		}

		// 站在那里够不够得着 (col,row):把人临时挪过去问原版判据,问完挪回
		static bool ReachFromStand(Player me, int standCol, int standRow, int col, int row)
		{
			var saved = me.position;
			var (left, top) = BoxAt(me, standCol, standRow);
			me.position.X = left;
			me.position.Y = top;
			bool ok = Reachable(me, col, row);
			me.position = saved;
			return ok;
		}

		// 挡身子的格:实心、不是平台、没被促动器收起(和原版碰撞一样,平台、草、火把都穿得过)
		static bool Walls(int col, int row)
		{
			if (!Predicates.InBounds(col, row)) return true;
			Tile cell = Main.tile[col, row];
			if (!cell.HasTile || cell.IsActuated) return false;
			ushort kind = cell.TileType;
			return Main.tileSolid[kind] && !Main.tileSolidTop[kind];
		}

		// 站在那里时碰撞箱压到的格全都不挡
		static bool BoxClear(Player me, int standCol, int standRow)
		{
			var (left, top) = BoxAt(me, standCol, standRow);
			int c0 = (int)(left / 16f), c1 = (int)((left + me.width - 1f) / 16f);
			int r0 = (int)(top / 16f), r1 = (int)((top + me.height - 1f) / 16f);
			for (int c = c0; c <= c1; c++)
				for (int r = r0; r <= r1; r++)
					if (Walls(c, r)) return false;
			return true;
		}

		// 【按要放的那件量射程】(11-19):以前用手上拿的那件(Reach.CanPlace),真挥时 ItemUseCoordinator 按要放的那件量,
		// 手上是镐/武器时两边差一格,这边说够得着、那边报 out_of_reach
		static bool Reachable(Player me, int col, int row)
		{
			Item it = Carried(me);
			if (it == null || it.IsAir) return Reach.CanPlace(me, col, row);
			return Reach.CanPlaceWith(me, col, row, it);
		}

		// 目标格在身子里 → 挪到放得出来的地方。返回 true = 已经起步(进 Move);
		// false 且 why 空 = 不用让(不在身子里,或交给了 Unstick);false 且 why 非空 = 让不开
		static bool StepAside(Player me, int col, int row, out string why)
		{
			why = "";
			if (!Overlaps(me, col, row)) return false;
			var body = Predicates.BodyCols(me);
			int feet = ActExecutor.OriginCy(me);

			var stand = FindStand(me, col, row);
			if (stand.col < 0)
			{
				// 谁站着都放不出来,再试也没用:交栈去挖/搭
				DiagLog.Write($"[placeany] ({col},{row}) 在身子里(列{body.left}..{body.right}),{AsideReach} 列内没有能放它的落脚点,交栈");
				var needFloor = new Blocker(BlockKind.NoFooting, col, row + 1, "让不开:没有能放这格的落脚点");
				bool taken = Unstick.Handle("placeany", needFloor);
				if (!taken) why = $"({col},{row})在身子里,周围没有能站的地方";
				return false;
			}

			// 同一格让了这么多次还压着(落脚点都去过、都没站上)= 这条链站不开(11-19 克 bug 8)
			_asideTries++;
			if (_asideTries > AsideBudget)
			{
				why = $"让位 {AsideBudget} 次还压着({col},{row})";
				return false;
			}
			_asideAt = stand;

			// 同一行、就在身边两列内、一路有地不挡:SettleAt 横移就够,不值得起寻路(它要建 110 万格的场)
			int edge = stand.col > body.right ? body.right : body.left;
			bool sideStep = stand.row == feet && Math.Abs(stand.col - edge) <= 2 && WalkableTo(me, stand.col, feet);
			if (sideStep)
			{
				DiagLog.Write($"[placeany] ({col},{row}) 在身子里(列{body.left}..{body.right} 脚{feet}),横移到列{stand.col}");
				return SettleAt.Start(stand.col, out why);
			}

			// 要换行、要绕、要爬:精确到一格的寻路(Mode.Stand 会跳会搭会挖,到不了报 unreachable,不会跳一下落回原地无限循环)
			DiagLog.Write($"[placeany] ({col},{row}) 在身子里(列{body.left}..{body.right} 脚{feet}),寻路去{stand}站住");
			RecedingNav.Start(stand.col, stand.row, RecedingNav.Mode.Stand);
			_asideByNav = true;
			return true;
		}

		// 从身子边缘那列横走到 toCol:沿途每列脚下都得有地(中间缺口会掉下去;日志:750、753 踩得住,751/752 空,掉了 39 行),
		// 起点以外每列身子那三行也得空(11-19 克 bug 8:中间隔着链刚放的两块,横移推 300 帧过不去)
		static bool WalkableTo(Player me, int toCol, int feet)
		{
			var body = Predicates.BodyCols(me);
			int start = toCol > body.right ? body.right : body.left;
			int dir = toCol > start ? 1 : -1;
			for (int c = start; ; c += dir)
			{
				if (!Predicates.IsSolid(c, feet + 1)) return false;
				bool bodyHits = c != start && (Walls(c, feet) || Walls(c, feet - 1) || Walls(c, feet - 2));
				if (bodyHits) return false;
				if (c == toCol) return true;
			}
		}

		// ───────── 每帧 ─────────

		static void Mark(string label)
		{
			if (label != _spot)
			{
				(_spot, _pulse) = (label, 0);
				return;
			}
			_pulse++;
			if (_pulse % PulseFrames != 0) return;
			var me = Main.LocalPlayer;
			string link = _next < _links.Count ? _links[_next].ToString() : "(-1, -1)";
			string body = me is null ? "?" : $"({ActExecutor.OriginCx(me)},{ActExecutor.OriginCy(me)})";
			DiagLog.Write($"[placeany] 心跳:已有 {_pulse} 帧停在\"{label}\" 目标{_goal} 链{_next}/{_links.Count}={link} 人{body} 顶住={_pushedStill} 本格={_linkAge}");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var me = Main.LocalPlayer;
			if (me is not { active: true }) { Fail("no_player"); return; }
			_age++;
			if (_age > FrameBudget) { Fail($"超时 接到第{_next}/{_links.Count}格"); return; }

			if (_stage == Stage.Move) { TickMove(); return; }

			var (gx, gy) = _goal;
			if (Occupied(gx, gy))
			{
				if (SameAsItem(gx, gy))
				{
					(Outcome, _stage) = ("done", Stage.Done);
					DiagLog.Write($"[placeany] 完成 {_goal},接了{_next}格");
				}
				else Fail($"({gx},{gy})被别的东西占了(tile {Main.tile[gx, gy].TileType})");
				return;
			}
			// 边放边可能用光(接链最费料):用光就立刻说没货,别耗到超时再报几何原因
			if (PlaceAction.ResolveSlot(_what) < 0)
			{
				Outcome = "no_item";
				Reason = $"{_what}用完了,接到第{_next}/{_links.Count}格";
				_stage = Stage.Idle;
				DiagLog.Write($"[placeany] 半路用完 {_what}");
				return;
			}
			if (IsMultiCell(out int furn)) TickFurniture(me, furn);
			else TickChain(me);
		}

		// 让位途中:等横移/寻路走完,再看站没站上
		static void TickMove()
		{
			// 【寻路也要等】:原来只等 SettleAt,改走寻路后一帧就当让完了,人还在半路,又判在身子里、又发寻路,永远走不完
			bool stillGoing = SettleAt.IsRunning || RecedingNav.Active;
			if (stillGoing) { Mark("让位中"); return; }
			if (!_asideByNav)
			{
				// 横移超时(被墙顶住)或到了还压着:这个落脚点拉黑,FindStand 不再挑它
				if (SettleAt.Outcome != "done" && _asideAt.x >= 0)
				{
					DiagLog.Write($"[placeany] 横移到列{_asideAt.x} 没站上({SettleAt.Outcome}),这个落脚点不再用");
					_badAside.Add(_asideAt);
				}
			}
			else
			{
				// 只在这次真的起了寻路时才看 LastStop(横移那条读到的是上一趟寻路的旧值)
				_asideByNav = false;
				string end = RecedingNav.LastStop;
				if (!(end is null || end == "done"))
				{
					_badAside.Add(_asideAt);
					Retry($"让位寻路没到({end}),换条链");
					return;
				}
			}
			_stage = Stage.Step;
			_linkAge = 0;
		}

		// 家具:每轮都重问原版(Start 交给 unstick 补支撑后回到这里,支撑下一帧才补上;不重查就拿没补好的现场去挥,挥空一轮又一轮)
		static void TickFurniture(Player me, int furn)
		{
			var (gx, gy) = _goal;
			// 挂墙判据要和 Start 一致(11-19 联机第五天 克 bug 8:模板右间火把 (3176,463),Start 认了"挂墙直接放",
			// 这里每帧又只问底下支撑 → NoFooting(3176,464) → unstick 往半空补方块补不上 → 3 轮放弃)
			if (!WallHangOk(furn, gx, gy) && !PlaceSpot.Check(furn, gx, gy, PlaceSpot.Fill.Block, out var blocker))
			{
				bool taken = Unstick.Handle("placeany-furn", blocker);
				if (taken) Mark("等家具的坑填好");
				else Fail($"家具放不下:{blocker}");
				return;
			}
			// 合格了:人别压着、够得着就挥
			if (Overlaps(me, gx, gy))
			{
				bool moving = StepAside(me, gx, gy, out string cant);
				if (moving) _stage = Stage.Move;
				else if (cant != "") Fail($"家具位({gx},{gy})在身子里,{cant}");
				return;
			}
			if (!Reachable(me, gx, gy))
			{
				var tooFar = new Blocker(BlockKind.OutOfReach, gx, gy, "放家具够不着");
				if (Unstick.Handle("placeany-furn", tooFar)) Mark("靠近家具位");
				else Fail($"够不着({gx},{gy})");
				return;
			}
			if (!ItemUseCoordinator.IsActive)
			{
				int slot = PlaceAction.ResolveSlot(_what);
				ItemUseCoordinator.Start(new ItemUseRequest { Slot = slot, TargetWx = gx, TargetWy = gy, Strict = false, DurationTicks = 0 });
			}
			Mark("放家具");
		}

		// 推着走却没换列:把前面那面墙挖开(手隔墙够得着时下面"够不着"那支不进,永远不会挖)。
		// 判据是"推了没挪窝",见方块就挖会把路两侧刨空。返回 true = 这帧挖了
		static bool DigIfPinned(Player me, int linkCol)
		{
			int col = ActExecutor.OriginCx(me);
			if (col != _lastCol) { _lastCol = col; _pushedStill = 0; }
			else if (col != linkCol && Math.Abs(me.velocity.X) < 0.1f) _pushedStill++;
			if (_pushedStill < PushedStill) return false;

			int dir = linkCol > col ? 1 : -1;
			if (ClearWay.Forward(me, dir, "挡着放置的路", stuck: true))
			{
				DiagLog.Write($"[placeany] 在列{col}顶了{_pushedStill}帧,挖开{(dir > 0 ? "右" : "左")}边的墙");
				_pushedStill = 0;
				return true;
			}
			if (_pushedStill > PushedStill * 3)
			{
				string ahead = Predicates.IsWall(col + dir, ActExecutor.OriginCy(me)) ? "墙" : "空";
				DiagLog.Write($"[placeany] 在列{col}顶了{_pushedStill}帧却挖不开,前面是{ahead}");
				_pushedStill = 0;
			}
			return false;
		}

		// 链上这格了结,往下一格
		static void NextLink()
		{
			_next++;
			_linkAge = 0;
			_mine = false;
			_asideTries = 0;
		}

		static void TickChain(Player me)
		{
			// 交栈之后让路:Unstick 派的柱子/平台梯自己按方向键,这边同帧也推的话两套控制打架,谁也走不成
			bool builderBusy = PillarUp.IsRunning || PlatformDown.IsRunning;
			if (builderBusy) { Mark("等落脚点造好"); return; }
			if (_next >= _links.Count) { Fail($"链铺完了({_links.Count}格)目标还是空的"); return; }

			var (lc, lr) = _links[_next];
			if (Occupied(lc, lr)) { NextLink(); return; }
			_linkAge++;
			if (_linkAge > CellBudget) { Retry($"({lc},{lr})卡了{_linkAge}帧"); return; }
			if (DigIfPinned(me, lc)) return;

			// 人挡着就让开:碰撞箱里什么都放不了
			if (StepAside(me, lc, lr, out string cant)) { _stage = Stage.Move; return; }
			if (cant != "") { Retry($"让不开({lc},{lr}):{cant}"); return; }
			// 交栈后还压着:栈那边在挖/搭,等它;落地了还没让开就换条绕开的链,别干等满 CellBudget
			// (每次白等 151 帧,就是"每爬 2 格停几秒"的来源)
			if (Overlaps(me, lc, lr))
			{
				bool landed = me.velocity.Y == 0f;
				if (landed && _linkAge > LandFrames) Retry($"({lc},{lr})让位没让开,换条绕开的链");
				return;
			}
			if (_bad.Contains((lc, lr))) { Retry($"({lc},{lr})让不开,绕路"); return; }

			if (!Reachable(me, lc, lr)) { WalkIntoReach(me, lc, lr); return; }

			if (PlaceAction.IsRunning) { Mark("挥手放置中"); return; }
			if (_mine && PlaceAction.Outcome == "blocked")
			{
				_mine = false;
				string said = PlaceAction.Reason;
				DiagLog.Write($"[placeany] ({lc},{lr}) 放不上:{said}");
				// out_of_reach 是人站错了,不是这格不行:拉黑会把好格一个个丢掉,链越算越远(日志里连丢 8 格)。
				// 只等下一帧让上面的走位解决;量着够得着的话下一帧直接再挥(以前这里永远不再发,干等到卡格)
				if (said?.Contains("out_of_reach") == true) { Mark("放置报够不着"); return; }
				_bad.Add((lc, lr));
				Retry($"({lc},{lr}){said}");
				return;
			}
			_mine |= PlaceAction.Start(_what, lc, lr, 1, 0, 0, true, out _);
		}

		// 够不着链上这格时怎么走。横走只能改列:让位时人可能掉下去十几行(日志:人 1061 目标 1051),那样走一辈子也够不着
		static void WalkIntoReach(Player me, int col, int row)
		{
			int myCol = ActExecutor.OriginCx(me), myRow = ActExecutor.OriginCy(me);
			int rows = Math.Abs(myRow - row);
			if (rows > RowGap)
			{
				// 先改行(柱子/平台梯),交栈。目标在上方时站位选下方 4 行:再高目标进身子,再低射程够不到
				// (现场:桥起点悬空在头顶 6 行,以前这里直接整趟 STUCK)
				int standRow = row < myRow ? row + 4 : row - 1;
				var needStand = new Blocker(BlockKind.NoFooting, col, standRow, $"差{rows}行,先造能放的站位");
				if (!Unstick.Handle("placeany", needStand))
					Fail($"人({myCol},{myRow})和({col},{row})差{rows}行,造站位也没辙");
				return;
			}
			if (_linkAge % 60 == 1) DiagLog.Write($"[placeany] 够不着({col},{row}),人在({myCol},{myRow})");

			// 【朝落脚列走,别朝目标走】:走到目标头上 StepAside 又把人赶开,两边互相推翻
			// (日志:settle 到 3508 → 这里推回 3511 → 让开 → 再推回,190 帧全是 out_of_reach)
			int goCol = ColumnToward(me, col, row);
			if (goCol == myCol)
			{
				// 没有落脚列 = 要造一个,不是再算一遍链:悬空处这是死结(放砖要先走近,走近要有地站,有地要先放砖),
				// 重算 9 次只会转回同一个结论
				DiagLog.Write($"[placeany] 够不着({col},{row}) 人({myCol},{myRow}) {AsideReach} 列内没有落脚列,交栈造一个");
				var noStand = new Blocker(BlockKind.NoFooting, col, row + 1, "够不着又没有落脚列");
				if (!Unstick.Handle("placeany", noStand))
					Retry($"够不着({col},{row})但没有能站的落脚列,交栈也没辙");
				return;
			}
			bool right = goCol > myCol;
			// 地形挡着就挖,不然横走一辈子也过不去(卡满 CellBudget 才报错)
			if (ClearWay.Forward(me, right ? 1 : -1)) { Mark("挖挡路"); return; }
			me.controlRight |= right;
			me.controlLeft |= !right;
		}

		// 换条链再来。地形和站位一直在变,所以重算,不在原链上打转
		static void Retry(string note)
		{
			_rebuilt++;
			if (_rebuilt > RebuildBudget) { Fail($"重算{_rebuilt}次仍失败,最后:{note}"); return; }
			// 卡满一格的帧数却一条分支日志都没有 = 每帧走到底什么也没做。把当时的判据全打出来
			var me = Main.LocalPlayer;
			if (me != null)
			{
				var (lc, lr) = _next < _links.Count ? _links[_next] : _goal;
				DiagLog.Write($"[placeany] 卡住现场 目标({lc},{lr}) 人({ActExecutor.OriginCx(me)},{ActExecutor.OriginCy(me)})"
					+ $" 在身子里={Overlaps(me, lc, lr)} 够得着={Reachable(me, lc, lr)} 落脚列={ColumnToward(me, lc, lr)}"
					+ $" 放置中={PlaceAction.IsRunning} 放置结果={PlaceAction.Outcome}/{PlaceAction.Reason}(自己发的={_mine})"
					+ $" vy={me.velocity.Y:0.##} 拉黑格={_bad.Count} 拉黑落脚点={_badAside.Count}");
			}
			DiagLog.Write($"[placeany] 重算链({_rebuilt}/{RebuildBudget}),因为 {note}");
			if (!Build(out string chainWhy)) { Fail(chainWhy); return; }
			_next = _linkAge = 0;
			_mine = false;
			_asideTries = 0;
		}

		static void Fail(string reason)
		{
			(Outcome, Reason, _stage) = ("stuck", reason, Stage.Idle);
			DiagLog.Write($"[placeany] STUCK {reason}");
		}
	}
}
