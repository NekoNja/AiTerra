using System;
using System.Globalization;
using System.Text;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// /bridge:沿【开工时定死的一行】横着铺 N 格(平台或方块)。
	//
	// 手和脚不轮流:同一帧里手只要空着就对准边缘那格挥,脚在空档往前挪;铺上一格边缘就往外推一格,
	// 两边互相追,谁也不等谁(以前"站着铺满手长→走到头→再铺",走路那半程手是闲的)。
	// 瓶颈是手(放一块要 useTime 帧),所以脚让着手:边缘近到"再迈就会在手放完之前走过头"就停步,
	// 这个余量按当下的 useTime/tileSpeed/跑速现算,穿鞋、泡水都自动跟着变,不调常数。
	// 每一步都以看得见的事实收尾(那格真有方块、人真换了列),跟移动速度无关。
	public static class BridgeBuilder
	{
		// 成员名就是 /bridge_status 里 phase 的小写,别改名
		private enum Stage { Idle, Raise, Grip, Lay, Done }
		private static Stage _stage = Stage.Idle;

		// idle running done no_item blocked stuck bad_stand off_row no_anchor stopped
		public static string Outcome = "idle";
		public static string Reason = "";

		// _slot:整趟都用这个快捷栏格(开工时安一次家);_dir:+1 往右,-1 往左
		private static int _slot = -1, _dir = 1;
		private static string _item = "";
		private static int _goal, _placed, _skipped;
		private static int _row;                 // 桥面那一行;人该站在 _row-1
		private static int _edge;                // 下一格要铺的列
		private static int _fromX = int.MinValue; // 调用方指定的起点列(没给是 MinValue)
		private static bool _swingIssued;
		private static bool _propTried;          // 起点没锚点时垫过一格没有(只垫一次)
		private static int _offRowFrames;

		public static int Dir => _dir;
		public static int Placed => _placed;
		public static int NextWx => _edge;       // 停在哪一格没铺,换料续铺从这儿接
		public static int RowWy => _row;
		public static bool IsRunning => _stage is Stage.Raise or Stage.Grip or Stage.Lay;

		// 帧数上限。Dig:挖了 20 秒还过不去算真过不去
		private const int WalkStallLimit = 120, ReachStallLimit = 240, OffRowLimit = 45;
		private const int DigStallLimit = 20 * 60, MaxFrames = 120 * 60, NoProgressLimit = 15 * 60, GripLimit = 8 * 60;

		// 卡死计数。人来回蹭两列会把"没挪列"那几个清零,所以另有总帧数和"距上次铺成"两笔兜底,
		// 不然一格不铺也永远不超时
		private sealed class Watch
		{
			public int Total, Idle, LastCount, Col, Feet, Arm, Dig;
			public void Rearm(int col) { Total = Idle = LastCount = 0; Feet = Arm = Dig = 0; Col = col; }
		}
		private static readonly Watch _w = new();

		private static int Count => _placed + _skipped;

		// ───────── 铺在地面上(主播 11-10 定)─────────
		// 平地上桥面那行本来就是地,每格都算"已铺"。on_ground:先在身前隔一列垫一格同样的料、站上去,
		// 再沿新的脚下那一行照常铺,等于在地上叠一层;前面比这层高的地照旧算铺好了
		private sealed class Shim { public string Item, DirName; public int N, X, Row, Step, Age; }
		private static Shim _shim;

		public static bool StartOnGround(string itemName, string dir, int n, out string why)
		{
			why = "";
			int slot = PlaceAction.HomeInHotbar(itemName);
			if (slot < 0) return NoItem(itemName, out why);
			if (Main.LocalPlayer is not { } p) { why = "no_player"; return false; }
			_slot = slot;
			int d = dir == "left" ? -1 : 1;
			var (left, right) = Predicates.BodyCols(p);
			// 紧贴身体那列放不下(方块不能压着人),隔一列;那格已经是地就再往外找,最多 12 列
			var s = new Shim { Item = itemName, DirName = dir, N = n, Row = ActExecutor.OriginCy(p), X = d > 0 ? right + 2 : left - 2 };
			for (; Predicates.IsGround(s.X, s.Row) && Math.Abs(s.X - left) < 12; s.X += d) { }
			_shim = s;
			_stage = Stage.Raise; Outcome = "running"; Reason = "";
			DiagLog.Write($"[bridge] on_ground:垫 {itemName} 于 ({s.X},{s.Row}),站上去后往{dir}铺 {n} 格");
			return true;
		}

		private static bool NoItem(string itemName, out string why)
		{
			why = "no_item"; Outcome = "no_item"; Reason = itemName;
			return false;
		}

		public static bool Start(string itemName, string dir, int n, out string why)
			=> Start(itemName, dir, n, int.MinValue, int.MinValue, out why);

		// startWx/startWy:铺哪儿由调用方说了算,人自己走过去够;不传(MinValue)才按"从我脚下往外铺"
		public static bool Start(string itemName, string dir, int n, int startWx, int startWy, out string why)
		{
			if (Main.LocalPlayer is not { } p) { why = "no_player"; return false; }
			// 先查到料再改 _slot(12-05):正在铺的时候再叫一次、背包里又没料,以前 _slot 先被改成 -1,
			// 没停下的那一趟下一帧拿 -1 取背包格越界
			int slot = PlaceAction.HomeInHotbar(itemName);
			if (slot < 0) return NoItem(itemName, out why);
			_slot = slot;
			why = "";
			_item = itemName;
			_dir = dir == "left" ? -1 : 1;

			// 桥铺在人脚下那一行、人站在它上面一行 —— 这是前提:人不在那行就只会左右走、永远够不着边缘,
			// 调用方每帧又让路给它,两边一起僵住(现场人 1043、桥面 1046,600 帧没动)
			int feet = ActExecutor.OriginCy(p);
			int row = startWy == int.MinValue ? feet + 1 : startWy;
			// 挂在绳上开工(11-18 联机第四天:克挂在 2981 列绳上 110 行要往右铺,走位一躲掉下去,
			// 162 行被抓回绳上才开铺,按当时高度铺到了 166 行):桥面行此刻定死,先抓稳、爬/滑到桥面上一行再铺。
			// 绳够不到那一行才报 bad_stand
			int rope = RopeColNear(p);
			bool mustGrip = feet != row - 1 || (rope >= 0 && (p.pulley || p.velocity.Y != 0f));
			if (mustGrip && (rope < 0 || !RopeSpans(rope, feet - 1, row - 2)))
			{
				why = $"人在{feet},该站在{row - 1}才能沿{row}行铺";
				if (rope >= 0) why += $"(身边 {rope} 列的绳够不到 {row - 1} 行)";
				Outcome = "bad_stand"; Reason = why;
				return false;
			}

			_goal = Math.Max(1, n);
			_placed = _skipped = 0;
			_row = row;
			_fromX = startWx;
			_swingIssued = _propTried = false;
			_offRowFrames = 0;
			_w.Rearm(ActExecutor.OriginCx(p));
			Outcome = "running"; Reason = "";

			if (mustGrip)
			{
				_stage = Stage.Grip;
				_gripCol = rope; _gripAge = 0; _gripCalm = 0;
				_edge = startWx != int.MinValue ? startWx : rope + _dir;
				DiagLog.Write($"[bridge] 开工 {itemName} {dir} x{_goal} 槽{_slot} 桥面{row}:脚在 {feet} 行挂着 {rope} 列的绳,先稳到 {row - 1} 行");
				return true;
			}
			_stage = Stage.Lay;
			_edge = startWx != int.MinValue ? startWx : FirstGap(p, row);
			DiagLog.Write($"[bridge] 开工 {itemName} {dir} x{_goal} 槽{_slot} 桥面{row} 起点{_edge}");
			return true;
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			_stage = Stage.Idle;
			ItemUseCoordinator.Stop();
		}

		// 挂绳铺桥这段走位别动脚(AutomationPriority.HoldsFooting 看它):11-18 就是一躲把人从绳上带了下去
		public static bool OnRope
		{
			get
			{
				var lp = Main.LocalPlayer;
				if (lp == null) return false;
				return _stage == Stage.Grip || (_stage == Stage.Lay && lp.pulley);
			}
		}

		// ───────── 每帧 ─────────
		public static void Tick()
		{
			if (_stage == Stage.Raise) { ShimTick(); return; }
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p is not { active: true }) { Reason = "no_player"; End("stuck"); return; }
			if (_stage == Stage.Grip) GripTick(p);
			else LayTick(p);
		}

		private static void ShimTick()
		{
			var p = Main.LocalPlayer;
			if (p == null) return;
			var s = _shim;
			if (++s.Age > 600) { Abandon("垫第一格没成(10 秒没站上去)"); return; }
			switch (s.Step)
			{
				case 0:
					// 那格本来就有东西垫着就不用放
					if (!Predicates.IsGround(s.X, s.Row))
						ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = s.X, TargetWy = s.Row, Slot = _slot, Strict = false });
					s.Step = 1;
					return;
				case 1:
					if (ItemUseCoordinator.IsActive) return;
					if (!Predicates.IsGround(s.X, s.Row))
					{
						Abandon($"垫第一格没放上 ({s.X},{s.Row}):{ItemUseCoordinator.Outcome} {ItemUseCoordinator.Reason}");
						return;
					}
					s.Step = 2;
					break;
			}
			// 一格高原版自己迈得上去:走到垫的那格上、落稳了再正式开工
			var (left, right) = Predicates.BodyCols(p);
			bool onIt = left <= s.X && s.X <= right && p.velocity.Y == 0f && ActExecutor.OriginCy(p) + 1 == s.Row;
			if (!onIt) { Press(p, s.DirName == "left" ? -1 : 1); return; }
			if (Start(s.Item, s.DirName, s.N, out string why)) return;
			_stage = Stage.Done;
			DiagLog.Write("[bridge] 垫好一格后开工失败:" + why);
		}

		private static void Abandon(string why)
		{
			_stage = Stage.Done;
			Outcome = "blocked"; Reason = why;
			DiagLog.Write("[bridge] " + why);
		}

		// ───────── 挂绳开铺(11-18)─────────
		private static int _gripCol = -1, _gripAge, _gripCalm;

		// 不在绳上:横着对准那列按上抓;在绳上:爬/滑到桥面上一行;到了、停稳 10 帧才开铺
		private static void GripTick(Player p)
		{
			int want = _row - 1, feet = ActExecutor.OriginCy(p);
			if (++_gripAge > GripLimit)
			{
				string hold = p.pulley ? "在绳上" : "没抓住绳";
				Reason = $"挂在 {_gripCol} 列绳上 {GripLimit / 60} 秒没稳住到 {want} 行(脚在 {feet} 行,{hold})";
				End("bad_stand");
				return;
			}
			if (p.pulley)
			{
				if (feet != want)
				{
					if (feet > want) p.controlUp = true; else p.controlDown = true;
					_gripCalm = 0;
					return;
				}
				if (Math.Abs(p.velocity.Y) <= 0.1f && ++_gripCalm >= 10) EnterLay(p);
				return;
			}
			// 绳底就是地、人正好站在那一行也行
			if (feet == want && p.velocity.Y == 0f) { EnterLay(p); return; }
			int mid = Predicates.PillarCol(p);
			if (mid != _gripCol) Press(p, mid < _gripCol ? 1 : -1);
			p.controlUp = true;
			_gripCalm = 0;
		}

		private static void EnterLay(Player p)
		{
			_stage = Stage.Lay;
			_edge = _fromX != int.MinValue ? _fromX : FirstGap(p, _row);
			_w.Rearm(ActExecutor.OriginCx(p));
			_offRowFrames = 0;
			DiagLog.Write($"[bridge] 绳上稳住(脚 {ActExecutor.OriginCy(p)} 行,{_gripAge} 帧),沿 {_row} 行从 {_edge} 开铺");
		}

		// 身子那几列(中线、左、右)里,脚上两行到脚下一行之间有绳的那一列;没有 -1
		private static int RopeColNear(Player p)
		{
			var (left, right) = Predicates.BodyCols(p);
			int feet = ActExecutor.OriginCy(p);
			int[] cols = { Predicates.PillarCol(p), left, right };
			foreach (int c in cols)
				for (int dy = -2; dy <= 1; dy++)
					if (IsRope(c, feet + dy)) return c;
			return -1;
		}

		// x 列从 a 到 b 是不是一整段绳(人能顺着过去)。a 是身子中间那行,它上下各 1 行不强求(可能挂在绳头/绳尾)
		private static bool RopeSpans(int x, int a, int b)
		{
			for (int y = Math.Min(a, b), end = Math.Max(a, b); y <= end; y++)
				if (Math.Abs(y - a) > 1 && !IsRope(x, y)) return false;
			return true;
		}

		private static bool IsRope(int x, int y) => Occupied(x, y, out ushort k) && Main.tileRope[k];

		// 界内且有前景块,顺便给出块类型(没块时 type 无意义)
		private static bool Occupied(int x, int y, out ushort type)
		{
			type = 0;
			if (!InBounds(x, y)) return false;
			Tile here = Main.tile[x, y];
			type = here.TileType;
			return here.HasTile;
		}

		// ───────── 铺 ─────────
		private static void LayTick(Player p)
		{
			if (Watchdog()) return;
			if (!CollectSwing()) return;

			// 边缘那格已经是我们的料,或本来就踩得住(实心块/别的平台)→ 算铺好跳过。
			// 11-05 直播 3.3:以前那格是别的东西就报 blocked occupied 停下;桥是拿来走的,能走就行
			while (Count < _goal && (IsWanted(_edge, _row) || Predicates.IsGround(_edge, _row)))
			{
				_skipped++;
				_edge += _dir;
			}
			if (Count >= _goal) { End("done"); return; }

			// 离开桥面那行就停(3.3)、桥面格是绳/树先清掉(3.3、11-08)、身前凸起先挖(3.1)
			if (OffRow(p) || ClearDeckCell(p) || ClearAhead(p)) return;

			bool reach = Reach.CanPlace(p, _edge, _row);
			if (reach && !_swingIssued && !ItemUseCoordinator.IsActive)
			{
				if (!Anchored(_edge, _row)) { PropOrGiveUp(p); return; }
				Use(_edge, _row, _slot, false);
				_swingIssued = true;
			}

			// 手在挥脚照样走,省的就是这段。但【绝不迈进空里】:够不着最常见的原因正是前面那格还没铺,
			// 以前够不着就放行,人一步跨出边缘掉下去(桥面 1051,人掉到 1073)。踩不住就站着等手
			bool step = NextStepStandable(p) && (!reach || ShouldAdvance(p));
			if (step) Press(p, _dir);
			CheckStall(p, step, reach);
		}

		// 返回 true = 这一帧已经收工/交给 Unstick 了
		private static bool Watchdog()
		{
			// 判据只看"有没有真铺出格子",人在不在原地无所谓
			if (++_w.Total > MaxFrames)
			{
				Reason = $"超时 铺了{Count}/{_goal}";
				Stuck(new Blocker(BlockKind.OutOfReach, _edge, _row, "超时"));
				return true;
			}
			if (Count != _w.LastCount) { _w.LastCount = Count; _w.Idle = 0; return false; }
			if (++_w.Idle <= NoProgressLimit) return false;
			Reason = $"{_w.Idle}帧没铺出一格,停在({_edge},{_row})";
			Stuck(Diagnose());
			return true;
		}

		// 收上一下挥手的结果。地图说了算:那格有我们的料就算成,边缘外推一格。
		// 够不着不算失败,是该往前走了。返回 false = 还在挥,或者已经判了 blocked
		private static bool CollectSwing()
		{
			if (!_swingIssued || ItemUseCoordinator.IsActive) return !_swingIssued;
			_swingIssued = false;
			string res = ItemUseCoordinator.Outcome, why = ItemUseCoordinator.Reason;
			if (IsWanted(_edge, _row))
			{
				if (res == "already_there") _skipped++; else _placed++;
				_edge += _dir;
				_propTried = false;
				return true;
			}
			if (res == "no_swing" && why == "out_of_reach") return true;
			Reason = string.IsNullOrEmpty(why) ? res : why;
			End("blocked");
			return false;
		}

		// 3.2(11-05 直播):起点悬空,第一格四周没东西可贴,原版不让放。先在它后面一格垫一块
		// (那格多半贴着人站的地),垫不上就当场说清楚,别让调用方猜
		private static void PropOrGiveUp(Player p)
		{
			int sx = _edge - _dir;
			bool canProp = !_propTried && InBounds(sx, _row) && !Main.tile[sx, _row].HasTile
				&& Anchored(sx, _row) && Reach.CanPlace(p, sx, _row);
			if (canProp)
			{
				_propTried = true;
				Use(sx, _row, _slot, false);
				DiagLog.Write($"[bridge] ({_edge},{_row}) 没处贴,先在 ({sx},{_row}) 垫一块");
				return;
			}
			Reason = $"({_edge},{_row}) 四周没有能贴的方块也没背景墙,原版不让放。站到实心地上起头,或先在这格旁边放一块";
			End("no_anchor");
		}

		// 脚往前一列,脚下那行或再下一行有地(平台也算,桥面会上下错一格)
		private static bool NextStepStandable(Player p)
		{
			int col = FrontCol(p), below = ActExecutor.OriginCy(p) + 1;
			return Predicates.IsGround(col, below) || Predicates.IsGround(col, below + 1);
		}

		// 边缘离人中心还远过"手放完这块的工夫脚能走的距离 + 半格"才迈步
		private static bool ShouldAdvance(Player p)
		{
			float dist = Math.Abs(_edge * 16f + 8f - (p.position.X + p.width / 2f));
			var held = _slot >= 0 && _slot < p.inventory.Length ? p.inventory[_slot] : null;
			float useFrames = held == null || held.IsAir ? 15f : held.useTime * Math.Max(0.1f, p.tileSpeed);
			float budget = useFrames * Math.Max(0.5f, p.maxRunSpeed) + 8f;
			return dist > budget;
		}

		// 真卡住 = 人没换列。手够不着、脚又挪不动才算
		private static void CheckStall(Player p, bool step, bool reach)
		{
			int cx = ActExecutor.OriginCx(p);
			if (cx != _w.Col) { _w.Col = cx; _w.Feet = _w.Arm = _w.Dig = 0; return; }

			int front = FrontCol(p), feet = ActExecutor.OriginCy(p);
			// 前面一格高的台阶跳上去 —— 但只在跳上去还落在桥面上一行时。桥面下沉那段,身前同行的是
			// 旁边的地形(房子柱子侧面),看着也像台阶,跳上去就回不来了
			if (feet == _row && Predicates.IsGround(front, feet) && !Predicates.IsWall(front, feet - 1))
			{
				p.controlJump = true;
				Press(p, _dir);
				return;
			}
			// 挖也不能无限续命:挖不穿的话 Feet 永远不涨,所以 Dig 单独计
			if (++_w.Dig < DigStallLimit && ClearWay.Forward(p, _dir)) return;
			if (step && ++_w.Feet >= WalkStallLimit)
			{
				Reason = "walk_blocked";
				Stuck(new Blocker(BlockKind.Terrain, front, feet, "走不过去"));
				return;
			}
			if (!reach && ++_w.Arm >= ReachStallLimit)
			{
				Reason = "cant_reach_edge";
				Stuck(new Blocker(BlockKind.OutOfReach, _edge, _row, "够不着边缘"));
			}
		}

		// 停滞归哪类,只在这儿判:格被砖占=地形;人身子压着=让开;否则=够不着
		private static Blocker Diagnose()
		{
			BlockKind kind = BlockKind.OutOfReach;
			string note = "没进展";
			if (Predicates.IsWall(_edge, _row)) { kind = BlockKind.Terrain; note = "目标格被占"; }
			else if (Main.LocalPlayer is { } p)
			{
				var (left, right) = Predicates.BodyCols(p);
				int feet = ActExecutor.OriginCy(p);
				if (left <= _edge && _edge <= right && feet - 2 <= _row && _row <= feet) { kind = BlockKind.SelfInWay; note = "人压着目标格"; }
			}
			return new Blocker(kind, _edge, _row, note);
		}

		// 所有 stuck 都从这儿走,必须交出卡在哪格、哪一类:Unstick 救得了就清计数接着铺
		private static void Stuck(Blocker b)
		{
			if (!Unstick.Handle("bridge", b)) { End("stuck"); return; }
			_w.Total = _w.Idle = 0;
			_w.Feet = _w.Arm = _w.Dig = 0;
		}

		private static void End(string outcome)
		{
			Outcome = outcome;
			_stage = Stage.Done;
			DiagLog.Write($"[bridge] {outcome} 铺{_placed} 现成{_skipped}/{_goal} {Reason}");
		}

		// 人站稳了却不在桥面上一行:掉下去了或被抬高了。跳一下不算,稳住 45 帧还这样才报。
		// 只比桥面低一行的交给台阶逻辑(跳回去)。3.3(11-05 直播):挖掉绳后人顺绳滑下 8 格,
		// 调用方从新高度重起,在 1046 行又铺了 10 格 —— 行是定死的,离开就如实报
		private static bool OffRow(Player p)
		{
			int feet = ActExecutor.OriginCy(p);
			bool off = p.velocity.Y == 0f && (feet > _row || feet < _row - 1);
			if (!off) { _offRowFrames = 0; return false; }
			if (++_offRowFrames < OffRowLimit) return false;
			Reason = feet > _row
				? $"人掉下桥面了:脚在 {feet} 行,桥面是 {_row} 行。回到 {_row - 1} 行再 continue,别从这个高度重铺"
				: $"人被抬高了:脚在 {feet} 行,应该在 {_row - 1} 行(脚下有东西没挖掉)";
			DiagLog.Write("[bridge] off_row " + Reason);
			End("off_row");
			return true;
		}

		// 桥面那格是树 → 交给砍树;是绳 → 拿镐挖掉再放(人自己挂在那根绳上就不挖,不然顺着掉下去)。
		// 草这类 tileCut 原版放的时候自己清;别的占着的交给挥手那步报 occupied
		private static bool ClearDeckCell(Player p)
		{
			int x = _edge, y = _row;
			if (!Occupied(x, y, out ushort kind)) return false;
			if (Main.tileAxe[kind] && !Blueprints.Protects(x, y)) return ChopDeckTree(p, x, y);
			if (!Main.tileRope[kind]) return false;
			var (left, right) = Predicates.BodyCols(p);
			if ((x >= left && x <= right) || Blueprints.Protects(x, y)) return false;
			if (ItemUseCoordinator.IsActive) return true;
			if (!Reach.CanMine(p, x, y)) return false;
			int pick = ClearWay.PickSlot(p);
			if (pick < 0) return false;
			Use(x, y, pick, true);
			DiagLog.Write($"[bridge] 桥面 ({x},{y}) 有绳 type={kind},挖掉");
			return true;
		}

		// 桥面上有树(棕榈、普通树、仙人掌)就用斧子砍(11-08 直播海边 (281,307) 一棵棕榈挡了两次,主播:"/bridge 不会砍树")。
		// 根够得着砍根整棵倒,够不着就精确砍这一节。斧子比放平台的手短(铜斧 tileBoost -1):
		// 够不着先往树那边走,这帧别放平台,不然对着树干放一下就报 occupied 了(11-08 测试档 (281,308),人在 286)
		private static bool ChopDeckTree(Player p, int x, int y)
		{
			if (ItemUseCoordinator.IsActive) return true;
			int axe = SiteWork.AxeSlot(p);
			if (axe < 0)
			{
				Reason = $"tree_in_way 桥面({x},{y})有树,身上没斧子";
				Stuck(new Blocker(BlockKind.Terrain, x, y, "树挡住桥面,没斧子"));
				return true;
			}
			var tool = p.inventory[axe];
			if (!Reach.CanMineWith(p, x, y, tool))
			{
				if (NextStepStandable(p)) Press(p, _dir);
				return true;
			}
			int rx = x, ry = y;
			bool rootOk = ItemUseCoordinator.TrySnapTree(ref rx, ref ry) && Reach.CanMineWith(p, rx, ry, tool);
			Use(x, y, PlaceAction.HomeSlot(axe), !rootOk);
			DiagLog.Write($"[bridge] 桥面 ({x},{y}) 有树 type={Main.tile[x, y].TileType},砍{(rootOk ? "树根" : "这一节")}");
			return true;
		}

		// 身前一列、桥面以上人要占的三行:实心的挖掉(上面长树的先砍树,原版不让挖 —— 11-30 天顶测试档
		// 海里小岛 (2115,1658) 顶着灰烬树,walk_blocked 三次);脚那一行的平台也挖(原版会把人顺上去)。
		// 蓝图保护的格不动。人不在桥面上时"身前"对不上桥面,不管
		private static bool ClearAhead(Player p)
		{
			if (ActExecutor.OriginCy(p) != _row - 1) return false;
			int col = FrontCol(p);
			for (int y = _row - 1; y >= _row - 3; y--)
			{
				if (!InBounds(col, y) || Blueprints.Protects(col, y)) continue;
				if (Predicates.IsWall(col, y))
				{
					if (TreeOn(col, y - 1)) return ChopDeckTree(p, col, y - 1);
					if (ClearWay.Dig(p, col, y, "桥面上的凸起")) return true;
					continue;
				}
				if (y != _row - 1 || !Predicates.IsPlatform(col, y)) continue;
				if (ItemUseCoordinator.IsActive) return true;
				int pick = Reach.CanMine(p, col, y) ? ClearWay.PickSlot(p) : -1;
				if (pick < 0) continue;
				Use(col, y, pick, true);
				DiagLog.Write($"[bridge] 身前 ({col},{y}) 是平台,会把人顺上去,挖掉");
				return true;
			}
			return false;
		}

		private static bool TreeOn(int x, int y) => Occupied(x, y, out ushort k) && Main.tileAxe[k] && !Blueprints.Protects(x, y);

		// ───────── 小工具 ─────────
		private static void Use(int x, int y, int slot, bool strict)
			=> ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = y, Slot = slot, DurationTicks = 0, Strict = strict });

		private static void Press(Player p, int d)
		{
			if (d > 0) p.controlRight = true;
			else p.controlLeft = true;
		}

		private static int FrontCol(Player p)
		{
			var (left, right) = Predicates.BodyCols(p);
			return _dir > 0 ? right + 1 : left - 1;
		}

		// 那格是不是我们这件料放出来的东西
		private static bool IsWanted(int x, int y)
		{
			var p = Main.LocalPlayer;
			if (p == null || _slot < 0 || _slot >= p.inventory.Length || !Occupied(x, y, out ushort k)) return false;
			var held = p.inventory[_slot];
			return held != null && !held.IsAir && held.createTile >= 0 && held.createTile == k;
		}

		private static bool InBounds(int x, int y) => (uint)x < (uint)Main.maxTilesX && (uint)y < (uint)Main.maxTilesY;

		// 第一格:从身子后沿往 dir 扫,先越过悬空的列,再越过脚下有地的列(最多 8),落在第一个脚下没地的列。
		// 以前用 OriginCx+dir,人跨两列只踩一列时那格可能和地隔着一列(3.2 悬空的一种)。
		// 身下一格地都没有(挂绳/半空)就身前一格
		private static int FirstGap(Player p, int row)
		{
			var (left, right) = Predicates.BodyCols(p);
			int x = _dir > 0 ? left : right, lead = _dir > 0 ? right : left;
			while (x != lead && !Predicates.IsGround(x, row)) x += _dir;
			int solid = 0;
			for (; solid < 8 && Predicates.IsGround(x, row); solid++) x += _dir;
			return solid > 0 ? x : ActExecutor.OriginCx(p) + _dir;
		}

		// 原版放块要四邻有东西贴(tileCut 那种草不算)或背后有墙。只作预判,宁松勿严,真不行让原版拒
		private static bool Anchored(int x, int y)
		{
			if (!InBounds(x, y)) return false;
			if (Main.tile[x, y].WallType != 0) return true;
			return Solidish(x, y - 1) || Solidish(x, y + 1) || Solidish(x - 1, y) || Solidish(x + 1, y);
		}

		private static bool Solidish(int x, int y) => Occupied(x, y, out ushort k) && !Main.tileCut[k];

		// ───────── 状态 ─────────
		public static string StatusJson()
		{
			var sb = new StringBuilder("{", 384);
			void Field(string key, string raw)
			{
				sb.Append(sb.Length == 1 ? "\"" : ",\"").Append(key).Append("\":").Append(raw);
			}
			string Q(string s) => "\"" + s + "\"";
			string B(bool b) => b ? "true" : "false";

			Field("outcome", Q(Outcome));
			Field("running", B(IsRunning));
			Field("phase", Q(_stage.ToString().ToLowerInvariant()));
			Field("item", Q(_item));
			Field("dir", _dir.ToString());
			Field("placed", _placed.ToString());
			Field("already_there", _skipped.ToString());
			Field("wanted", _goal.ToString());
			Field("reason", Q(Reason));
			Field("target_cell", "[" + _edge + "," + _row + "]");
			Field("row", _row.ToString());
			Field("next_x", _edge.ToString());
			// 停下来了就告诉调用方怎么续:站回桥面,continue 沿原行从停下那格接着铺
			bool resumable = !IsRunning && _row > 0 && Outcome is not ("done" or "idle" or "no_item");
			if (resumable)
				Field("continue_hint", Q("站回 " + (_row - 1) + " 行(桥面上)后 /bridge {continue:true} 从 " + _edge + " 接着铺"));
			if (Main.LocalPlayer is { } p)
			{
				Field("origin", "[" + ActExecutor.OriginCx(p) + "," + ActExecutor.OriginCy(p) + "]");
				Field("on_ground", B(p.velocity.Y == 0f));
				Field("vel_x", p.velocity.X.ToString("0.##", CultureInfo.InvariantCulture));
			}
			return sb.Append('}').ToString();
		}
	}
}
