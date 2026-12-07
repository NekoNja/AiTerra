using System;
using Terraria;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 地狱直通车:从地表到地狱一条 3 格宽的直井,中间那列一路挂绳。挖井、接绳、顺着绳往下都是 RopeDown 做的。
	// 这里管【打断了能续上】(11-05 主播要求):第一次开工把井的列和井口那一行记成兴趣点"地狱直通车"(存进世界存档),
	// 之后再开工:
	//   人挂在这口井的绳上(挖到一半被停)    → RopeDown 挂在绳上续挖,不用对准井口
	//   人站在井口                          → RopeDown 从井口开工,顺着现成的绳走到绳底再接着挖
	//   人在别处(死了在出生点、重开了游戏)  → 先导航回井口,到了再开工
	// 想在别处另挖一口:{"col":N} 给新的列(和记下的不一样就换掉),人要站在新井口上
	public static class Hellevator
	{
		public const string PoiName = "地狱直通车";
		const string PoiKind = "hellevator";
		const int MouthSlackCols = 3;   // 人离井口这么近(同一行)就算站在井口,对准交给 RopeDown
		// 11-24 克文第 9 条:/hellevator {} 时记下的井口比这还远,就问(new / resume),不直接走回去
		public const int FarCols = 400;
		const int MaxNavRetries = 4;     // 走回井口的寻路被别的顶掉:最多重走这么多次
		const int DigBusyWaitTicks = 180; // RopeDown 报 busy(手上那一下还没挥完):最多等 3 秒再开,不直接失败
		static int _navRetries, _digWait;
		static bool _digOnRope;

		// WaitWater(12-02 鱼 7):RopeDown 报"需要水桶"停了 → 原地挂在绳上等水桶(队友送/agent 自己 /give),
		// 每 WaterPollTicks 帧数一次桶,有新的就续挖;等满 WaterWaitTicks 还没有才报 need_water_bucket
		enum Ph { Idle, Travel, Dig, WaitWater, Done }
		static Ph _ph = Ph.Idle;
		static int _col, _mouthRow, _goal, _navId, _arriveLoops;
		public static string Outcome = "idle";   // idle travel digging waiting_water done failed stopped need_water_bucket
		public static string Reason = "";

		public static bool IsRunning => _ph == Ph.Travel || _ph == Ph.Dig || _ph == Ph.WaitWater;
		// 挂在绳上等水桶:走位别把人从绳上拽走(AutomationPriority.HoldsFooting)
		public static bool HoldsRope => _ph == Ph.WaitWater;

		const int WaterWaitTicks = 180 * 60;
		const int WaterPollTicks = 60;
		const int WaterReaskTicks = 60 * 60;
		static int _waterWait;
		static (int full, int empty, bool bottomless) _water0;
		static string _waterWhy = "";
		// 12-02 克 K6:掉出绳、人在井下离井不远 → 先寻路回绳上(_ropeNav),到了直接续挖;试过一次不成就照旧回井口
		static bool _ropeNav, _ropeNavTried;
		static int _ropeNavStage;   // 0 没走 1 正走到井旁 2 正去绳上
		const int RopeNavCols = 40;
		const int RideSideCols = 6;   // 同 NavRunner.TryRopeTarget:人离绳这么近才"挖开井壁抓绳"
		// 开工前查桶:一个桶都没有就提前向队友要(鱼 7),回包里带上
		public static string PreAsk = "";

		// 11-24 主播:帮挖和正常挖一样。HellAssist 开工时带 asHelper 跑这一整套;这一趟是帮挖就为 true,
		// 直到下一次正常开工才清(TaskWatcher 的 hellevator 那一行看到它就不报,结果由 hell_help 报,免得一件事报两次)
		public static bool Helper;
		public static int GoalRow => _goal;

		// 默认终点:地狱层(UnderworldLayer 到世界底)的中段(11-06 主播)。以前是地狱层往下 20 行,
		// 停在地狱顶上那层灰烬里,下去还得再找路。小世界 1100、中世界 1700、大世界 2300
		public static int DefaultGoalRow => Main.UnderworldLayer + (Main.maxTilesY - Main.UnderworldLayer) / 2;

		// 竖井保护:井那三列从井口往下,寻路一律不许放块(NoPlaceZones)。读档、开工、换井口时刷新
		public static void RefreshZone()
		{
			var saved = Poi.Find(PoiName);
			if (saved == null) NoPlaceZones.Clear();
			else NoPlaceZones.Set(saved.X - 1, saved.X + 1, saved.Y);
		}

		// keepPoi:走另一口井但不改记下的"地狱直通车"(11-17:肉山平台在家右边 3368 那口老井下面,
		// 记下的是西海边 309 那口,两口都要留着)
		public static bool Start(int col, int goalRow, out string info, bool keepPoi = false, bool asHelper = false)
		{
			info = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { info = "no_player"; return false; }
			if (IsRunning || RopeDown.IsRunning) { info = "busy"; return false; }

			int here = RopeMouthAlign.CenterCol(p), feet = ActExecutor.OriginCy(p);
			var saved = Poi.Find(PoiName);
			if (keepPoi && col >= 0 && (saved == null || saved.X != col))
			{
				int mouth = SurfaceMouth(col);
				if (mouth < 0) { info = "no_surface_at_col"; return false; }
				_col = col; _mouthRow = mouth;
			}
			else if (col >= 0 && (saved == null || saved.X != col))
			{
				// 指定了列:人就在那一列旁边站着,井口就是脚下这一行;人在别处,井口按地图找(那一列最上面的绳,或者地面)
				bool atCol = Math.Abs(here - col) <= MouthSlackCols && p.velocity.Y == 0f;
				int mouth = atCol ? feet : SurfaceMouth(col);
				if (mouth < 0) { info = "no_surface_at_col"; return false; }
				_col = col; _mouthRow = mouth;
				Poi.Add(PoiName, PoiKind, _col, _mouthRow, "直井井口,中间那列挂绳"); RefreshZone();
			}
			else if (saved != null) { _col = saved.X; _mouthRow = saved.Y; }
			else
			{
				if (p.velocity.Y != 0f) { info = "not_standing"; return false; }
				_col = here; _mouthRow = feet;
				Poi.Add(PoiName, PoiKind, _col, _mouthRow, "直井井口,中间那列挂绳"); RefreshZone();
			}
			RefreshZone();
			_goal = goalRow > 0 ? goalRow : DefaultGoalRow;
			// 这口井下面是肉山平台:终点就是平台上面那一行(站在平台上),别往岩浆里接绳
			int wof = WofArena.GoalRowAt(_col);
			if (wof > 0 && wof < _goal) _goal = wof;
			// 12-03:井下面已经有桥/平台(通到地狱了):终点截到桥面上一行,绝不往下挖穿
			if (ShaftThrough(_col, _mouthRow, out _, out int tFloor, out string tWhat) && tFloor > 0 && tFloor - 1 < _goal)
			{
				DiagLog.Write($"[hellevator] 井已通到地狱:{tWhat},终点从 {_goal} 截到 {tFloor - 1}");
				_goal = tFloor - 1;
			}
			Outcome = "travel"; Reason = ""; _arriveLoops = 0; _navRetries = 0; _digWait = 0;
			_ropeNav = _ropeNavTried = false; _ropeNavStage = 0; _waterWait = 0; _waterWhy = "";
			Helper = asHelper;
			// 【开工前查桶】(12-02 鱼 7):挖到岩浆才发现没桶,要了也没人送,只能干等。一个桶(水桶/空桶/无底水桶)都没有就现在先要
			var wb = RopeDown.Buckets(p);
			bool noBucket = wb.full == 0 && wb.empty == 0 && !wb.bottomless;
			PreAsk = noBucket ? RopeDown.AskBuckets("直通车开工前身上一个桶都没有,下面碰到岩浆要浇水") : "";
			info = $"\"col\":{_col},\"mouth_row\":{_mouthRow},\"goal_row\":{_goal}"
				+ $",\"water\":{{\"full\":{wb.full},\"empty\":{wb.empty},\"bottomless\":{(wb.bottomless ? "true" : "false")}"
				+ (PreAsk.Length > 0 ? ",\"asked\":\"" + HttpServerSystem.JsonEscPublic(PreAsk) + "\"" : "")
				+ (noBucket ? ",\"note\":\"" + HttpServerSystem.JsonEscPublic("身上没桶:挖到岩浆会挂在绳上等水桶(最多 180 秒),有了自动续挖") + "\"" : "") + "}";
			DiagLog.Write($"[hellevator] 开工{(asHelper ? "(帮挖)" : "")} 井口 ({_col},{_mouthRow}) 目标 {_goal} 人在 ({here},{feet})");
			_ph = Ph.Travel;
			Begin(p);
			return true;
		}

		// 这一列从天上往下第一根绳(已经开挖的井口,人站在井口时绳在自己那格)或第一块实心地面上面那一行。没有返回 -1
		static int SurfaceMouth(int col)
		{
			if (col < 1 || col >= Main.maxTilesX - 1) return -1;
			for (int y = 40; y < Main.maxTilesY - 2; y++)
			{
				var t = Main.tile[col, y];
				if (t.HasTile && Main.tileRope[t.TileType]) return y;
				var below = Main.tile[col, y + 1];
				if (below.HasUnactuatedTile && Main.tileSolid[below.TileType] && !Main.tileSolidTop[below.TileType]) return y;
			}
			return -1;
		}

		static bool RopeAt(int x, int y) => x >= 0 && x < Main.maxTilesX && y >= 0 && y < Main.maxTilesY
			&& Main.tile[x, y].HasTile && Main.tileRope[Main.tile[x, y].TileType];

		// 绳底:从井口往下数,跨 1~2 格断口(井口盖着平台时绳从下面几行才开始)。没有绳返回 mouth
		public static int RopeBottomFrom(int col, int mouth)
		{
			int y = mouth;
			while (!RopeAt(col, y) && y < mouth + 4) y++;
			if (!RopeAt(col, y)) return mouth;
			// 井里横着的平台(上回的井底台子、肉山平台)也是绳链的一节(RopeDown/HellAssist 都这么数):12-02 实测 3164 列 1654 行一排平台,
			// 以前数到 1653 就停,need 多算
			bool Plat(int yy) => yy >= 0 && yy < Main.maxTilesY && Main.tile[col, yy].HasTile && Terraria.ID.TileID.Sets.Platforms[Main.tile[col, yy].TileType];
			bool Link(int yy) => RopeAt(col, yy) || Plat(yy);
			bool Open(int yy) => !Predicates.IsSolid(col, yy) || Plat(yy);
			while (true)
			{
				if (Link(y + 1)) { y++; continue; }
				if (Link(y + 2) && Open(y + 1)) { y += 2; continue; }
				if (Link(y + 3) && Open(y + 1) && Open(y + 2)) { y += 3; continue; }
				return y;
			}
		}

		// 【井已经通到地狱】(12-03 直播前实测:3164 列的井绳挂到 1609 行,下面空着,1660 行是 /bridge 铺的 820 格石桥。
		// 记录还当它没挖完,/situation、/jobs 列成待办,/hellevator {} 按默认终点 1700 往下挖会穿过桥)。
		// 绳底到了地狱层附近,并且:下面是肉山平台 / 下面有人造的桥(WofArena.BridgeBelow,中间不隔石头)/ 绳底下面空着 10 行以上(开阔的地狱)
		// → 算通了。floor = 下面第一块能站的那一行(桥面、平台或地狱地面),没找到为 -1
		public static bool ShaftThrough(int col, int mouth, out int bottom, out int floor, out string what)
		{
			bottom = RopeBottomFrom(col, mouth); floor = -1; what = "";
			if (bottom <= mouth || bottom < Main.UnderworldLayer - 80) return false;
			// 联机:绳底下面那段地图还没同步过来,看到的"空"不算数
			if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient && !Main.sectionManager.TileLoaded(col, Math.Min(Main.maxTilesY - 1, bottom + 12))) return false;
			int wof = WofArena.GoalRowAt(col);
			if (wof > 0 && bottom >= wof - 120 && WofArena.BridgeBelow(col, bottom, wof + 2 - bottom, true, out int wr, out _, out _) && wr == wof + 1)
			{ floor = wof + 1; what = $"肉山平台({floor} 行)"; return true; }
			if (WofArena.BridgeBelow(col, bottom, 200, true, out int br, out int bx0, out int bx1))
			{ floor = br; what = $"{bx0}~{bx1} 列的桥({br} 行)"; return true; }
			if (bottom < Main.UnderworldLayer) return false;
			int open = 0;
			for (int y = bottom + 1; y < Main.maxTilesY - 2 && open < 10; y++, open++)
				if (Predicates.IsGround(col, y) || Predicates.IsLava(col, y)) break;
			if (open < 10) return false;
			for (int y = bottom + 1; y < Math.Min(Main.maxTilesY - 2, bottom + 250); y++)
				if (Predicates.IsGround(col, y) || Predicates.IsGround(col - 1, y) || Predicates.IsGround(col + 1, y)) { floor = y; break; }
			what = floor > 0 ? $"地狱开阔地(下面 {floor} 行是地)" : "地狱开阔地";
			return true;
		}

		// 记下的直通车通没通(给 /situation、/jobs 用)。没记下返回 false
		public static bool SavedThrough(out int bottom, out int floor, out string what)
		{
			bottom = floor = -1; what = "";
			var s = Poi.Find(PoiName);
			return s != null && ShaftThrough(s.X, s.Y, out bottom, out floor, out what);
		}

		// 看人在哪,决定是直接挖还是先走回井口
		static void Begin(Player p)
		{
			int here = RopeMouthAlign.CenterCol(p), feet = ActExecutor.OriginCy(p);
			// 已经在井底了(挖到目标行,人在井那一列、脚到了目标行附近,比如从绳尾松手落到地狱):直接算完成,别走回井口
			// 站在井底的台子(或者地)上才算:挂在绳尾还没台子的,走续挖把台子搭了
			var under = Main.tile[Math.Clamp(here, 0, Main.maxTilesX - 1), Math.Clamp(feet + 1, 0, Main.maxTilesY - 1)];
			bool standing = p.velocity.Y == 0f && under.HasUnactuatedTile && Main.tileSolid[under.TileType];
			if (Math.Abs(here - _col) <= MouthSlackCols && feet >= _goal && standing)
			{
				Outcome = "done"; Reason = "already_at_goal"; _ph = Ph.Done;
				DiagLog.Write($"[hellevator] 已经在井底 ({here},{feet}),目标 {_goal},算完成");
				return;
			}
			// 在井里:身体离绳那一列不超过两格(井 3 格宽,站在井沿外的台阶上差两格),旁边几行有绳(挂着,或被缺氧救援拉上来站在井壁台阶上)。
			// 1105 (4244,708) 救援停下后人站在井壁的砖上没压着绳,判成"在别处",要爬回 220 行上面的井口
			bool onShaftRope = Math.Abs(here - _col) <= 2 && feet > _mouthRow && (RopeDown.TouchesRope(p) || RopeDown.RopeNear(_col, feet));
			if (onShaftRope)
			{
				DiagLog.Write($"[hellevator] 人挂在井里的绳上 ({here},{feet}),接着往下");
				Dig(p, onRope: true);
				return;
			}
			// 【井口站在半砖上脚行读低一行】(11-15 联机测试:井口 414 是半砖,ActExecutor.OriginCy 读 415、寻路读 414,
			// 寻路一帧就报到了,这里又判没到,再派寻路……一秒几十次,人站在井口 2 分多钟不动)。行差一格也算到;
			// 寻路连着两次一到就被判没到,也直接从这儿开挖(续挖自己会横着挪到绳正中再抓)
			bool atMouth = Math.Abs(feet - _mouthRow) <= 1 && Math.Abs(here - _col) <= MouthSlackCols + 1;
			if (atMouth && p.velocity.Y == 0f || _arriveLoops >= 2 && Math.Abs(here - _col) <= MouthSlackCols + 2)
			{
				_arriveLoops = 0;
				// 井口已经挂着绳(挖过了):站在井口旁边,走续挖那条路,横着挪到绳正中、往下掉时按 Down 抓住,顺着现成的绳下去
				// 12-02 克 K5:井口盖着平台/上回的台子时,绳从脚下 2~4 行才开始,只查 feet-2..feet+1 看不到 → 走了"新井口对准"那条,
				// 站在石平台上报 align_no_flat_center_support。多看 3 行
				Dig(p, onRope: RopeDown.RopeNear(_col, feet) || RopeDown.RopeNear(_col, feet + 3));
				return;
			}
			// 【掉出绳、人在井下:寻路回绳上,别爬回井口】(12-01 克 K6:779/673/1431 行三次 not_on_rope 掉出绳外,
			// 重发后 travel 先往上爬 1000 多行回井口再顺绳下来,1431 那次还卡在规划中。用 /nav_recede 直接去绳底一次就挂上了)。
			// 这一列有绳、人在井口下面、离井列 RopeNavCols 列以内:目标=绳上离人最近的那格(人比绳底低就去绳底),按附近行寻路,
			// 到了 Begin 再看,挂上了就走上面"在井里"那条续挖。只试一次,不成照旧回井口
			// 两段走:nav2 给"目标在绳上"只在人离绳 ≤ RideSideCols 列时才挖开井壁抓绳(NavRunner.TryRopeTarget),再远就先去井口
			// (12-02 实测:人在 (3172,1369) 离绳 8 列,寻路顺绳爬到 451 行井口再滑下来)。所以离得远先走到井旁 3 列那一行,到了再给绳格
			// 离井 NearGrabCols 列以内、身边这几行井里有绳、站稳了:不派寻路,直接交给 RopeDown 续挖 ——
			// 中间隔着墙它会挖回去(TunnelCells),通了横着挪过去抓绳(12-02 实测:nav2 的"挖开井壁抓绳"在 (3167,1371) 报 grab_failed)
			if (feet > _mouthRow + 3 && Math.Abs(here - _col) <= RopeDown.NearGrabCols && p.velocity.Y == 0f
				&& (RopeDown.RopeNear(_col, feet) || RopeDown.RopeNear(_col, feet + 3)))
			{
				DiagLog.Write($"[hellevator] 人在井旁 ({here},{feet}),离绳 {Math.Abs(here - _col)} 列:直接续挖(隔墙先挖回去,再横着挪过去抓绳),不回井口");
				Dig(p, onRope: true);
				return;
			}
			if (!_ropeNavTried && feet > _mouthRow + 3 && Math.Abs(here - _col) <= RopeNavCols)
			{
				int bottom = RopeBottomFrom(_col, _mouthRow);
				if (bottom > _mouthRow + 3)
				{
					int ty = Math.Clamp(feet, _mouthRow + 4, bottom);
					while (ty < bottom && !RopeAt(_col, ty)) ty++;   // 人那一行是断口:往下找到绳
					int dx = here - _col;
					bool approach = Math.Abs(dx) > RopeDown.NearGrabCols && _ropeNavStage == 0;
					var goal = approach ? new TilePos(_col + 3 * Math.Sign(dx), ty) : new TilePos(_col, ty);
					_ropeNav = true;
					_ropeNavStage = approach ? 1 : 2;
					if (!approach) _ropeNavTried = true;
					_navId = NavRunner.ReserveId();
					DiagLog.Write($"[hellevator] 人在井下 ({here},{feet}),离井 {Math.Abs(dx)} 列,绳到 {bottom} 行:"
						+ (approach ? $"先走到井旁 ({goal.X},{goal.Y}),再抓绳续挖,不回井口" : $"寻路回绳上 ({goal.X},{goal.Y}) 直接续挖,不回井口"));
					NavRunner.Go(_navId, new StandAt(goal), nearRow: true);
					_ph = Ph.Travel;
					return;
				}
			}
			// 11-24 帮挖实测:人在井口旁边 8 列 (231,1574),派寻路去井口旁边站好报 budget,整单失败。
			// 离绳不远、高度和井口差不多、井口已经挂着绳:不派寻路,交给 RopeDown 横着挪过去抓绳(主挖续挖也一样)
			if (NearMouth(p))
			{
				DiagLog.Write($"[hellevator] 人在井口旁边 ({here},{feet}),离绳 {Math.Abs(here - _col)} 列,直接走过去抓绳续挖");
				Dig(p, onRope: true);
				return;
			}
			// 走回井口:站到绳那一列上(两种站法身体中心离那列中心都只差 4~12px,对准最多挪 24px)。
			// 以前给的是左边一格,导航挑了左列 4243 的站法,中心差 28px,对准报 align_too_far
			// 挖开以后井口那一格底下是空井和绳,站不住,"站到井口"永远到不了(竖井保护又不许往井里垫块),
			// 1105 从出生点回去搜了 15200 个节点报 budget。改成站到井口旁边(离绳 2 格、脚下是地的那边,两边都行挑近的),
			// 到了再从旁边抓绳。还没挖开的新井口照旧站到井口那一格
			int standCol = _col;
			if (RopeDown.RopeNear(_col, _mouthRow))
			{
				bool left = Standable(_col - 2, _mouthRow), right = Standable(_col + 2, _mouthRow);
				if (left && right) standCol = Math.Abs(here - (_col - 2)) <= Math.Abs(here - (_col + 2)) ? _col - 2 : _col + 2;
				else if (left) standCol = _col - 2;
				else if (right) standCol = _col + 2;
			}
			_navId = NavRunner.ReserveId();
			DiagLog.Write($"[hellevator] 人在 ({here},{feet}),先走回井口 ({_col},{_mouthRow}),站到 ({standCol},{_mouthRow})");
			NavRunner.Go(_navId, new StandAt(new TilePos(standCol, _mouthRow)));
			_ph = Ph.Travel;
		}

		static bool NearMouth(Player p)
		{
			int here = RopeMouthAlign.CenterCol(p), feet = ActExecutor.OriginCy(p);
			return p.velocity.Y == 0f && Math.Abs(here - _col) <= RopeDown.NearGrabCols && Math.Abs(feet - _mouthRow) <= 3
				&& (RopeDown.RopeNear(_col, feet) || RopeDown.RopeNear(_col, feet + 3) || RopeDown.RopeNear(_col, _mouthRow));
		}

		// 这一格能站人:自己和头上一格不实心,脚下一格是实地或平台
		static bool Standable(int x, int feet)
		{
			if (x < 1 || x >= Main.maxTilesX - 1 || feet < 2 || feet >= Main.maxTilesY - 1) return false;
			bool Solid(int cx, int cy) { var t = Main.tile[cx, cy]; return t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]; }
			var below = Main.tile[x, feet + 1];
			bool floor = below.HasUnactuatedTile && Main.tileSolid[below.TileType];
			return floor && !Solid(x, feet) && !Solid(x, feet - 1) && !Solid(x, feet - 2);
		}

		static void Dig(Player p, bool onRope)
		{
			RopeDown.HangOnStop = true;   // 停了原地挂着,续挖从绳上接着来
			RopeDown.BuildLanding = true; // 到了井底先搭落脚台,站上去才算到
			RopeDown.StopAboveLava = true; // 下面是岩浆湖就停在湖上方(11-17 主播),台子用石平台
			if (!RopeDown.Start("绳", _goal, 0, _col, out string why, onRope))
			{
				RopeDown.HangOnStop = false; RopeDown.BuildLanding = false; RopeDown.StopAboveLava = false;
				// 11-24 鱼文第 2 条:rope_down_busy 多半是手上还在挥(自动战斗/没停的 item_use)。等几秒再开,别整单结束
				if (why == "busy" && _digWait < DigBusyWaitTicks)
				{
					if (_digWait == 0) DiagLog.Write("[hellevator] 直通车开工时手上还在挥别的(busy),等一下再开");
					_digOnRope = onRope;
					_ph = Ph.Dig;
					Outcome = "digging";
					_digWait++;
					return;
				}
				Finish("failed", "rope_down_" + why + (why == "busy" ? ":手上一直在挥别的(自动战斗/别的挖掘),3 秒没空出来" : ""));
				return;
			}
			_digWait = 0;
			Outcome = "digging";
			_ph = Ph.Dig;
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) { Finish("stopped", "player_dead"); return; }   // 井口记着,复活后再开工就续上

			if (_ph == Ph.Travel)
			{
				var st = NavRunner.StateOf(_navId);
				// 11-24 鱼文第 2 条:回井口的寻路被别的(走位、汇合、队友的请求)顶掉 → 以前直接 nav_superseded 结束。
				// 重走几次,一直被顶掉才放弃
				bool superseded = st == null || st.Value.State == "cancelled" && (st.Value.Reason ?? "").Contains("superseded");
				if (superseded)
				{
					if (++_navRetries > MaxNavRetries) { Finish("stopped", $"nav_superseded:回井口的寻路被别的寻路顶掉了 {_navRetries - 1} 次"); return; }
					if (NavRunner.Busy || RecedingNav.Active) return;   // 等接手的那趟走完再重走
					DiagLog.Write($"[hellevator] 回井口的寻路被顶掉了,重走 第{_navRetries}次");
					Begin(p);
					return;
				}
				var (state, reason) = st.Value;
				if (_ropeNav && state is "arrived" or "failed" or "cancelled")
				{
					// 回绳上的那趟结束了:挂上了 Begin 走续挖;没挂上/没走到,Begin 照旧回井口(_ropeNavTried 已置)。
					// 走到井旁那一段没走到:不再试,回井口
					_ropeNav = false;
					if (_ropeNavStage == 1 && state != "arrived") _ropeNavTried = true;
					DiagLog.Write($"[hellevator] 回绳上的寻路 {state}{(string.IsNullOrEmpty(reason) ? "" : $"({reason})")},人在 ({RopeMouthAlign.CenterCol(p)},{ActExecutor.OriginCy(p)})");
					Begin(p);
					return;
				}
				if (state == "arrived") { _arriveLoops++; Begin(p); }
				else if (state is "failed" or "cancelled")
				{
					// 寻路没找到站法,但人已经走到井口附近了:直接抓绳续挖,别整单失败
					if (NearMouth(p)) { DiagLog.Write($"[hellevator] 回井口的寻路 {state}({reason}),人已在井口旁边,直接抓绳"); Dig(p, onRope: true); return; }
					Finish("failed", $"回井口没走到:{state} {reason}");
				}
				return;
			}

			if (_ph == Ph.WaitWater) { TickWaitWater(p); return; }

			if (_ph == Ph.Dig && _digWait > 0 && !RopeDown.IsRunning)
			{
				Dig(p, _digOnRope);
				return;
			}

			if (_ph == Ph.Dig && !RopeDown.IsRunning)
			{
				if (RopeDown.Outcome == "done") Finish("done", RopeDown.Reason ?? "");
				else if ((RopeDown.Reason ?? "").Contains("需要水桶")) BeginWaitWater(p);
				else Finish(RopeDown.Outcome == "lava" ? "lava" : "stopped", RopeDown.Outcome + ":" + RopeDown.Reason);
			}
		}

		static void BeginWaitWater(Player p)
		{
			_water0 = RopeDown.Buckets(p);
			_waterWait = 0;
			_waterWhy = RopeDown.Outcome + ":" + RopeDown.Reason;
			_ph = Ph.WaitWater;
			Outcome = "waiting_water";
			Reason = $"挂在绳上等水桶(最多 {WaterWaitTicks / 60} 秒),有了自动续挖;" + _waterWhy;
			string asked = RopeDown.AskBuckets("直通车挂在绳上等水桶,下面是岩浆");
			DiagLog.Write($"[hellevator] 要水桶:挂在绳上等(人在 {ActExecutor.OriginCy(p)} 行,水桶 {_water0.full} 空桶 {_water0.empty} 无底 {_water0.bottomless}){(asked.Length > 0 ? " 已向队友要 " + asked : "")}");
			EventBus.Emit("hellevator_wait_water", "{\"row\":" + ActExecutor.OriginCy(p) + ",\"seconds\":" + WaterWaitTicks / 60
				+ ",\"asked\":\"" + HttpServerSystem.JsonEscPublic(asked) + "\",\"detail\":\""
				+ HttpServerSystem.JsonEscPublic("直通车下面是岩浆、身上没水桶:挂在绳上等,给我水桶/空桶(/give)就自动续挖;" + _waterWhy) + "\"}");
		}

		static void TickWaitWater(Player p)
		{
			// 挂着等的时候岩浆漫上来:顺着绳往上爬
			if (p.lavaWet) p.controlUp = true;
			_waterWait++;
			if (_waterWait % WaterPollTicks != 0) return;
			var now = RopeDown.Buckets(p);
			// 只认【新到的】:空桶本来就有、上去舀不到水才停的(lava_no_water_found),拿旧空桶续挖会原样再停一次
			bool got = now.full > _water0.full || now.empty > _water0.empty || now.bottomless && !_water0.bottomless;
			if (got)
			{
				DiagLog.Write($"[hellevator] 等了 {_waterWait / 60} 秒,桶来了(水桶 {_water0.full}→{now.full} 空桶 {_water0.empty}→{now.empty} 无底 {now.bottomless}),续挖");
				_ph = Ph.Travel; Outcome = "travel"; Reason = "";
				_ropeNavTried = false; _ropeNavStage = 0; _arriveLoops = 0;
				Begin(p);
				return;
			}
			if (_waterWait % WaterReaskTicks == 0) RopeDown.AskBuckets("直通车挂在绳上等水桶,下面是岩浆");
			if (_waterWait >= WaterWaitTicks)
				Finish("need_water_bucket", $"等了 {WaterWaitTicks / 60} 秒没等到水桶(人还挂在绳上,带上水桶/空桶再发 /hellevator 续挖);" + _waterWhy);
			else Reason = $"挂在绳上等水桶 {_waterWait / 60}/{WaterWaitTicks / 60} 秒,有了自动续挖;" + _waterWhy;
		}

		public static void Stop()
		{
			if (_ph == Ph.Travel && NavRunner.CurrentId == _navId) NavRunner.Cancel();
			if (_ph == Ph.Dig && RopeDown.IsRunning) RopeDown.Stop();
			if (IsRunning) Finish("stopped", "requested");
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome;
			Reason = reason;
			_ph = outcome == "done" ? Ph.Done : Ph.Idle;
			DiagLog.Write($"[hellevator] {outcome} {reason} 井口 ({_col},{_mouthRow})");
		}

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		// POST /hellevator(不带 help)。12-02 克 K7 从 HttpServerSystem 挪过来,整段在主线程跑(以前在 HTTP 线程读 Main.tile、调 Start):
		//   {"preview":true}:算完要挂多少根绳直接回 200(preview:true + 井列/井口/绳底/要几根/身上几根/桶),不开工
		//   记下的井口很远又没说 new/resume:以前 409,插件只留正文前几百字、看不到原因 → 改 200 ok:false,原因和怎么选放最前面
		public static (int Status, string Body) HttpAnswer(string payload)
		{
			var rb = (payload ?? "").Replace("\n", "").Replace("\r", "").Replace("\t", "");
			var gM = System.Text.RegularExpressions.Regex.Match(rb, "\"goal_row\"\\s*:\\s*(-?\\d+)");
			var cM = System.Text.RegularExpressions.Regex.Match(rb, "\"col\"\\s*:\\s*(-?\\d+)");
			int goal = gM.Success ? int.Parse(gM.Groups[1].Value) : DefaultGoalRow;
			int col = cM.Success ? int.Parse(cM.Groups[1].Value) : -1;
			bool preview = System.Text.RegularExpressions.Regex.IsMatch(rb, "\"preview\"\\s*:\\s*true");
			var hp = Main.LocalPlayer;
			if (hp == null || !hp.active) return (200, "{\"ok\":false,\"accepted\":false,\"reason\":\"no_player\"}");
			int ropes = 0;
			foreach (var it in hp.inventory)
				if (it != null && it.type == Terraria.ID.ItemID.Rope) ropes += it.stack;
			// 还要挂多少根:从井口往下数已经挂好的,续挖只算剩下的
			var shaft = Poi.Find(PoiName);
			// 11-24 克文第 9 条:{"new":true} = 在脚下开新井(等于给自己这一列)
			bool hNew = System.Text.RegularExpressions.Regex.IsMatch(rb, "\"new\"\\s*:\\s*true");
			bool hResume = System.Text.RegularExpressions.Regex.IsMatch(rb, "\"resume\"\\s*:\\s*true");
			if (hNew && col < 0) col = RopeMouthAlign.CenterCol(hp);
			int hHere = RopeMouthAlign.CenterCol(hp);
			// 11-24 鱼文第 2 条/克文第 10 条:队友正在挖这口井,两个人抢绳尾(rope_down_busy / nav_superseded,一次 5~15 格)。
			// 改成当帮手(HellAssist 挂在绳底、清下面几行)
			bool mateOnShaft = false;
			if (shaft != null && (col < 0 || Math.Abs(col - shaft.X) <= 2) && !hNew)
				foreach (var (_, mx, _) in TeamStatus.MatesDoingAt("hellevator"))
					if (Math.Abs(mx - shaft.X) <= 6) mateOnShaft = true;
			if (mateOnShaft && !preview)
			{
				string mwhy = HellAssist.Start(out string w, gM.Success ? goal : -1) ? "" : w;
				return (200, mwhy == ""
					? "{\"accepted\":true,\"help\":true,\"switched_to_help\":true,\"note\":\"" + Esc("队友正在挖这口井,改成帮挖:和正常挖一样挂绳续挖(接绳、浇岩浆、插火把、补井壁),结束推 task_done task=hell_help。要另开一口加 \"new\":true") + "\",\"status\":" + HellAssist.StatusJson() + "}"
					: "{\"accepted\":false,\"reason\":\"" + Esc("队友正在挖这口井,转帮挖失败:" + mwhy) + "\"}");
			}
			// 【12-03:记下的井已经通到地狱】不给 goal_row 就不开工(以前按默认终点 1700 接着挖,会挖穿 1660 行的桥)。
			// 回 ok:true + already_through,说清绳到哪、下面是什么、怎么下去;真要往下挖得自己给 goal_row(也截到桥面上)
			if (shaft != null && !hNew && (col < 0 || Math.Abs(col - shaft.X) <= 1) && !gM.Success
				&& ShaftThrough(shaft.X, shaft.Y, out int tBottom, out int tFloor, out string tWhat))
			{
				int standRow = tFloor > 0 ? tFloor - 1 : tBottom;
				return (200, "{\"ok\":true,\"accepted\":false,\"already_through\":true" + (preview ? ",\"preview\":true" : "")
					+ ",\"col\":" + shaft.X + ",\"mouth_row\":" + shaft.Y + ",\"rope_bottom\":" + tBottom + ",\"floor_row\":" + tFloor + ",\"need\":0,\"ropes\":" + ropes
					+ ",\"note\":\"" + Esc($"这口直通车已经通到地狱了:绳挂到 {tBottom} 行,下面是{tWhat},不用再挖。"
						+ $"下地狱:/nav_recede {{\"gx\":{shaft.X},\"gy\":{standRow}}}(顺绳下去);肉山平台 /wof_arena {{\"go\":true}};另开新井发 {{\"new\":true}}") + "\"}");
			}
			// 11-24 克文第 9 条:不给 col、记下的井口又很远 → 以前直接走回 3000 格外的旧井。不猜:说清旧井在哪、怎么选
			bool far =col < 0 && !hResume && shaft != null && Math.Abs(hHere - shaft.X) > FarCols;
			if (far && !preview)
			{
				int dist = Math.Abs(hHere - shaft.X);
				return (200, "{\"ok\":false,\"accepted\":false,\"reason\":\"far_from_saved_shaft\",\"detail\":\"" + Esc($"没开工:记下的直通车井口在 ({shaft.X},{shaft.Y}),离你 {dist} 列,不知道你要哪口。"
					+ "在脚下开新井发 {\"new\":true};走回去接着挖那口发 {\"resume\":true}(或 {\"col\":" + shaft.X + "});只想看要多少绳加 \"preview\":true") + "\""
					+ ",\"saved_col\":" + shaft.X + ",\"saved_mouth_row\":" + shaft.Y + ",\"distance\":" + dist + ",\"here_col\":" + hHere + "}");
			}
			int shaftCol = col >= 0 ? col : shaft?.X ?? hHere;
			int mouth = col < 0 && shaft != null ? shaft.Y : col >= 0 && shaft != null && shaft.X == col ? shaft.Y : ActExecutor.OriginCy(hp);
			// 绳底:跨 1~2 格断口接着数(11-12:3332 列 297 断一格,以前数到 296 就停,要的绳多算了 400 多根);
			// 井口盖着平台时绳从下面 2~4 行才开始(12-02 实测:站在石平台上 rope_bottom 算成井口、need 多算 1200 根)
			int bottom = RopeBottomFrom(shaftCol, mouth);
			// 这口井下面是肉山平台:终点按 Start 一样截到平台
			int wof = WofArena.GoalRowAt(shaftCol);
			if (wof > 0 && wof < goal) goal = wof;
			int need = Math.Max(0, goal - bottom);
			// 【联机:绳底下面那段地图还没同步过来】(11-15 测试:续挖时客户端只看得见绳到 749,真绳到 1287,按 749 算要 951 根,
			// 报 not_enough_rope 还找队友要 357 根)。看不见的那段不算缺,先开工:滑下去地图到了 RopeDown 自己接着数,真不够它会停下报
			bool unseen = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient && bottom + 1 < Main.maxTilesY
				&& !Main.sectionManager.TileLoaded(shaftCol, bottom + 1);
			if (preview)
			{
				var wb = RopeDown.Buckets(hp);
				string would = mateOnShaft ? "队友正在挖这口井,发 {} 会改成帮挖"
					: far ? $"记下的井口离你 {Math.Abs(hHere - shaft.X)} 列,发 {{}} 会先问你(new/resume)"
					: col >= 0 && (shaft == null || shaft.X != col) ? $"在 {shaftCol} 列开新井(井口 {mouth} 行)"
					: shaft != null ? (Math.Abs(hHere - shaft.X) <= MouthSlackCols ? "就在井口/井里,接着往下挖" : "先走回井口再接着挖")
					: "在脚下开新井";
				return (200, "{\"ok\":true,\"preview\":true,\"accepted\":false,\"col\":" + shaftCol + ",\"mouth_row\":" + mouth + ",\"rope_bottom\":" + bottom
					+ ",\"goal_row\":" + goal + ",\"need\":" + need + ",\"ropes\":" + ropes + ",\"enough\":" + (ropes >= need || unseen ? "true" : "false")
					+ (unseen ? ",\"unseen_below\":true" : "")
					+ ",\"water\":{\"full\":" + wb.full + ",\"empty\":" + wb.empty + ",\"bottomless\":" + (wb.bottomless ? "true" : "false") + "}"
					+ (shaft != null ? ",\"saved_col\":" + shaft.X + ",\"saved_mouth_row\":" + shaft.Y : "")
					+ ",\"here\":[" + hHere + "," + ActExecutor.OriginCy(hp) + "]"
					+ ",\"note\":\"" + Esc($"只是预览,没开工。{would};要挂 {need} 根绳,身上 {ropes} 根" + (ropes < need && !unseen ? $",差 {need - ropes} 根" : "")
						+ (wb.full == 0 && wb.empty == 0 && !wb.bottomless ? ";身上没有水桶/空桶,碰到岩浆要等桶" : "")) + "\"}");
			}
			if (ropes < need && !unseen)
			{
				// 联机:绳不够,自动向队友要差的那些(Infra/Supply.cs)
				int lack = need - ropes;
				string asked = Supply.Ask(new System.Collections.Generic.List<(int, int)> { (Terraria.ID.ItemID.Rope, lack) }, "直通车绳不够");
				return (200, $"{{\"accepted\":false,\"reason\":\"not_enough_rope\",\"ropes\":{ropes},\"need\":{need},\"rope_bottom\":{bottom},\"goal_row\":{goal}" + (!string.IsNullOrEmpty(asked) ? $",\"asked_teammates\":\"{Esc(asked)}\"" : "") + "}");
			}
			bool ok = Start(col, goal, out string info);
			return (200, ok ? $"{{\"accepted\":true,{info},\"rope_bottom\":{bottom},\"ropes\":{ropes},\"need\":{need},\"note\":\"poll /hellevator_status\"}}"
					  : "{\"accepted\":false,\"reason\":\"" + Esc(info) + "\"}");
		}

		public static string StatusJson()
		{
			var saved = Poi.Find(PoiName);
			return "{\"outcome\":\"" + Outcome + "\",\"running\":" + (IsRunning ? "true" : "false")
				+ ",\"phase\":\"" + _ph + "\",\"reason\":\"" + Reason.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
				+ (saved != null ? $",\"col\":{saved.X},\"mouth_row\":{saved.Y}" : "")
				+ $",\"goal_row\":{_goal}"
				+ ",\"rope_down\":" + RopeDown.StatusJson() + "}";
		}
	}
}
