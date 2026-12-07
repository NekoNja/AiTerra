using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 天路:家门口一根绳子直上空岛高度,顶上横着铺平台到两侧最远的空岛,沿途开空岛箱子,再顺着绳子下来(2026-10-29)。
	// 用户定的:只用绳(Rope/SilkRope/VineRope/WebRope 哪种都行)、先做向上这一段(下地狱那段以后再做)、竖井在出生点附近。
	//
	//   1 勘察   扫天空层(y < worldSurface*0.45)里的云/雨云/雪云/日盘块,按 x 间隔 > IslandGap 分成岛;
	//            每个岛取各列第一块实心的中位数当岛面。平台行 = 所有岛面的平均。没岛 = no_islands,不开工
	//   2 竖井   出生点 ±ShaftScan 列里挑:先挑已经有绳子的列(上次没铺完,接着铺),否则挑附近没有人造方块、
	//            一路往上挡路最少的列。走到这列地面上站好
	//   3 爬绳   RopeLadder 从脚下往上放绳+爬,绳顶 = 平台行下面一格。一种绳用完换另一种接着放
	//            (RopeLadder 碰到已有的绳算 already_there,所以重来就是接着往上)。绳全用完 = out_of_material:rope
	//   4 顶台   绳顶上面那格放一块平台(绳子算锚点),HopUp 跳上去站稳
	//   5 铺桥   【一个岛一个岛来,先近后远】:先做最近那个岛所在的一侧,BridgeBuilder 一段一段铺到这个岛的近边,
	//            开完它的箱子回到桥头,再往同一侧下一个岛铺;这一侧做完回竖井顶,再做另一侧。
	//            平台不够先用木头合木平台(1 木 = 2 平台);木头也没了 = out_of_material:platform
	//            (原来直接铺到最远那个岛:122 块平台连最近的岛都到不了,整趟白搭)
	//   6 开箱   铺到一个岛就开这个岛上的箱子(TreasureGrab);开不了的记原因跳过
	//   7 回来   走回竖井顶那块平台;两侧都做完(或没料了)就按住"下"顺着绳子滑回地面
	// 绳梯在哪一列以 RopeLadder 实际钉的那列为准,平台行以绳实际到的最高那格为准(不按开工时估的)
	// 材料没了不硬撑:能开的箱子照开,然后回家,outcome 报 out_of_material:xxx,行为树据此换下一个行为。
	// 绳子和桥都是永久的,下一趟从现成的接着铺。
	//
	// 只编排。例外:第 7 步下绳自己按 controlDown(没有现成的"顺绳下滑"原语)。
	// 打架让路:在桥上/开箱/回程时,Dodge 在打或 Combat 有目标 → 停掉自己起的原语原地等,打完重起这一步。
	// 【挂在绳上的几步不让路】(爬绳、放顶台、跳上去、下绳):这时停手人就挂在半空,走位往左右一挪就从一百多格高处掉下去
	public static class SkyRoad
	{
		enum Ph { Idle, GotoShaft, RopeUp, ClimbExisting, TopPlatform, HopTop, Bridge, Walk, Loot, Rejoin, Return, Descend, Done }

		public struct Island { public int X0, X1, Top; }

		const int IslandGap = 30;       // 两段云之间空这么多列就算两个岛
		const int IslandMinWidth = 6;   // 比这窄的云团不算岛
		const int ShaftScan = 20;       // 竖井在出生点左右多远内挑
		const int BuiltMargin = 2;      // 竖井列左右这么多列内不能有人造方块
		const int BridgeChunk = 12;    // 短段之间给统一照明管理器一个安全接管点
		const int MaxTries = 3;
		const int FellRows = 6;         // 比平台行低这么多 = 从桥上掉下去了
		const int LogMax = 40;

		static readonly int[] RopeIds = { ItemID.Rope, ItemID.SilkRope, ItemID.VineRope, ItemID.WebRope };

		static Ph _ph = Ph.Idle;
		static bool _started, _paused, _doLoot;
		static int _tries, _pauses;
		static readonly List<Island> _islands = new();
		static int _skyLimit, _shaftX = -1, _surfaceY = -1, _row = -1, _ropeTop = -1;
		// 每一侧:方向 + 这一侧的岛(_islands 下标,由近到远)。_k = 这一侧正在铺向第几个岛
		static readonly List<(int dir, List<int> isl)> _sides = new();
		static int _side, _k;
		static readonly int[] _reach = new int[2];          // 两侧各铺到了哪一列(0 右 1 左)
		static readonly List<(int x, int y)> _chests = new();
		static int _chestI;
		static string _material = "", _fail = "", _lastWhy = "";
		static int _ropesPlaced, _platLaid, _looted, _lootFailed;
		// 铺桥进展:这一段从哪列开始、走现成的桥走到哪列、连续几段"没放一块也没挪一步"。
		// 【不用 _tries】:Go() 换相位就清零,铺桥 → 插火把 → 铺桥 一圈下来永远到不了上限(1029_085352 卡死)
		static int _segFrom, _walkTo, _noProgress;
		// 爬绳前:对准竖井那一列(_aligning,SettleAt),顺着现成的绳爬到顶(_climbTop)。
		// _climbFails/_alignTries 跨相位记,别让"爬现成的绳 ↔ 放绳"来回跳成死循环
		static bool _aligning;
		static int _alignTries, _climbTop, _climbFails, _climbStall, _climbLastCy;
		// 竖井那列夹着不是绳的东西(以前寻路垫柱子留下的平台等):够得着就挖掉,RopeLadder 再把那格补成绳。
		// 不挖的话爬到它下面就停,RopeLadder 往那格放绳报 occupied(1029:平台卡在 (2100,237))
		static bool _clearing;
		static int _cleared, _clearFails;
		static int _descendFrames, _descendBudget, _groundedFrames;
		static readonly List<string> _log = new();

		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;
		public static string Outcome = "idle";   // idle running done out_of_material:rope|platform failed no_islands stopped
		public static string Reason = "";

		// shaftX < 0 = 自己挑竖井列
		public static bool Start(int shaftX, bool loot, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { why = "no_player"; return false; }
			StopSub();
			_log.Clear(); _material = ""; _fail = ""; _lastWhy = "";
			_ropesPlaced = _platLaid = _looted = _lootFailed = 0; _pauses = 0; _noProgress = 0;
			_aligning = false; _alignTries = 0; _climbFails = 0;
			_clearing = false; _cleared = 0; _clearFails = 0;
			_doLoot = loot;

			Survey();
			if (_islands.Count == 0)
			{ why = "no_islands"; Outcome = "no_islands"; Reason = "天空层里没扫到空岛"; Note("没扫到空岛,不开工"); return false; }
			long sum = 0;
			foreach (var isl in _islands) sum += isl.Top;
			_row = (int)System.Math.Round(sum / (double)_islands.Count);
			_ropeTop = _row + 1;

			_shaftX = shaftX >= 0 ? shaftX : PickShaft();
			if (_shaftX < 0) { why = $"出生点±{ShaftScan}列里挑不出竖井列"; Outcome = "failed"; Reason = why; return false; }
			_surfaceY = SurfaceY(_shaftX);
			if (_surfaceY < 0) { why = $"竖井列{_shaftX}往下找不到地面"; Outcome = "failed"; Reason = why; return false; }
			if (_row >= _surfaceY - 6) { why = $"岛面平均 y={_row} 不比地面 {_surfaceY} 高"; Outcome = "failed"; Reason = why; return false; }

			// 两侧各自由近到远排岛;最近那个岛离得近的一侧先做。只有一侧有岛就只做那一侧
			_sides.Clear();
			var right = new List<int>(); var left = new List<int>();
			for (int i = 0; i < _islands.Count; i++)
			{
				int c = (_islands[i].X0 + _islands[i].X1) / 2;
				if (c > _shaftX) right.Add(i); else if (c < _shaftX) left.Add(i);
			}
			right.Sort((a, b) => _islands[a].X0.CompareTo(_islands[b].X0));
			left.Sort((a, b) => _islands[b].X1.CompareTo(_islands[a].X1));
			int dr = right.Count > 0 ? _islands[right[0]].X0 - _shaftX : int.MaxValue;
			int dl = left.Count > 0 ? _shaftX - _islands[left[0]].X1 : int.MaxValue;
			if (dr <= dl) { if (right.Count > 0) _sides.Add((1, right)); if (left.Count > 0) _sides.Add((-1, left)); }
			else { if (left.Count > 0) _sides.Add((-1, left)); if (right.Count > 0) _sides.Add((1, right)); }
			_side = 0; _k = 0; _reach[0] = _reach[1] = _shaftX;

			int ropes = RopeStock(), plats = PlatformStock(out _);
			var order = new StringBuilder();
			foreach (var (dir, isl) in _sides)
				foreach (int i in isl) order.Append($" {(dir > 0 ? "右" : "左")}{NearEdge(i, dir)}({System.Math.Abs(NearEdge(i, dir) - _shaftX)}格)");
			Note($"开工 岛{_islands.Count}个 平台行y={_row} 竖井列{_shaftX} 地面y={_surfaceY} 要绳≈{_surfaceY - 1 - _ropeTop + 1} 有绳{ropes} 有平台{plats}"
				+ $" 木头{Count(ItemID.Wood)} 顺序:{order}");
			Outcome = "running"; Reason = "";
			Go(Ph.GotoShaft);
			return true;
		}

		public static void Stop()
		{
			if (!IsRunning) return;
			StopSub();
			_ph = Ph.Idle;
			Outcome = "stopped"; Reason = "外部叫停";
			Note("外部叫停");
		}

		// 每帧在 Dodge/Combat 之后、所有原语之前调
		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { StopSub(); Finish("failed", "人没了"); return; }

			// 让路只在【真贴脸】时:天上鸟妖不断,原来"Combat 有目标(30 格内)就停"等于一直停(1029:10 分钟没进展)。
			// 现在近处有敌怪(NearFoeCells)或敌方射弹(NearShotCells)才停手让 Dodge 躲;远处的让 Combat 边干边打。
			// 挂在绳上的几步、走现成的桥这一步不让路(走路不占手,停了反而原地挨打)
			bool noYield = _ph == Ph.RopeUp || _ph == Ph.ClimbExisting || _ph == Ph.TopPlatform || _ph == Ph.HopTop
				|| _ph == Ph.Descend || _ph == Ph.Walk;
			if (!noYield && Threatened(p))
			{
				if (!_paused) { _paused = true; _pauses++; StopSub(); Note($"让路:贴脸了 ({PhName(_ph)})"); }
				return;
			}
			if (_paused) { _paused = false; Note("打完了,接着来"); }

			switch (_ph)
			{
				case Ph.GotoShaft: GotoShaft(p); break;
				case Ph.RopeUp: RopeUp(p); break;
				case Ph.ClimbExisting: ClimbExisting(p); break;
				case Ph.TopPlatform: TopPlatform(p); break;
				case Ph.HopTop: HopTop(p); break;
				case Ph.Bridge: Bridge(p); break;
				case Ph.Walk: Walk(p); break;
				case Ph.Loot: Loot(p); break;
				case Ph.Rejoin: Rejoin(p); break;
				case Ph.Return: Return(p); break;
				case Ph.Descend: Descend(p); break;
			}
		}

		// ── 各步 ──

		static void GotoShaft(Player p)
		{
			if (!_started)
			{
				if (AtShaftBottom(p) || OnShaftRope(p)) { Go(Ph.RopeUp); return; }
				RecedingNav.Start(_shaftX, _surfaceY - 1, RecedingNav.Mode.Stand);
				_started = true;
				return;
			}
			if (RecedingNav.Active) return;
			_started = false;
			// 到了竖井底附近就行(差一两列 RopeUp 会自己对准)
			if (AtShaftBottom(p) || NearShaftBottom(p)) { Go(Ph.RopeUp); return; }
			if (++_tries > MaxTries) { Abort($"走不到竖井底({_shaftX},{_surfaceY - 1}):{RecedingNav.LastStop}"); Finish("failed", _fail); }
		}

		static void RopeUp(Player p)
		{
			if (!_started)
			{
				if (AtRopeTop(p)) { Go(Ph.TopPlatform); return; }
				int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
				// 1 先对准竖井那一列。寻路按半格算到达,人常压在隔壁列;RopeLadder 钉的是人所在的列,
				// 不对准就在隔壁列另起一根(1029 第二次:站在 2099,踩着上一趟落下的那一根,往上 occupied)
				if (!OnShaftRope(p) && cx != _shaftX)
				{
					if (p.velocity.Y == 0f && System.Math.Abs(cx - _shaftX) <= 3 && _alignTries < MaxTries)
					{
						_alignTries++;
						SettleAt.Start(_shaftX, out _);
						_aligning = true; _started = true;
						return;
					}
					Abort($"对不准竖井列{_shaftX}:人在({cx},{cy})"); Go(Ph.Descend); return;
				}
				// 2 竖井那列从脚下往上已经有现成的绳:一根不放,先顺着爬到它的顶
				int top = ShaftRopeTop(cy);
				if (top >= 0 && cy > top + 2 && _climbFails < MaxTries) { _climbTop = top; Go(Ph.ClimbExisting); return; }
				// 2.5 往上够得着的范围里,竖井那列有不是绳的东西挡着:先用镐挖掉,那格留给 RopeLadder 补绳
				var blk = ShaftBlocker(p, cy);
				if (blk.HasValue && _clearFails < MaxTries)
				{
					int pick = BestPickSlot(p);
					if (pick >= 0)
					{
						Note($"竖井里({blk.Value.x},{blk.Value.y})夹着 tile{Main.tile[blk.Value.x, blk.Value.y].TileType},挖掉再补绳");
						ItemUseCoordinator.Start(new ItemUseRequest
						{ TargetWx = blk.Value.x, TargetWy = blk.Value.y, Slot = pick, DurationTicks = 0, Strict = true });
						_clearing = true; _started = true;
						return;
					}
				}
				// 3 没有现成的绳,或现成的到顶了还不够高:RopeLadder 从这儿接着往上放(碰到已有的绳记 already_there)
				int id = BestRope(out int stock);
				if (id < 0)
				{
					// 绳不够也不白爬:已经铺的留着,下一趟接着铺。人在绳上的话顺着下来
					OutOfMaterial("rope");
					Go(Ph.Descend);
					return;
				}
				int n = System.Math.Max(1, ActExecutor.OriginCy(p) - _ropeTop + 1);
				if (!RopeLadder.Start(id.ToString(), n, out string why))
				{
					if (++_tries > MaxTries) { Abort($"爬绳起不来:{why}"); Go(Ph.Descend); }
					return;
				}
				_started = true;
				return;
			}
			if (_aligning)
			{
				if (SettleAt.IsRunning) return;
				_aligning = false; _started = false;
				return;
			}
			if (_clearing)
			{
				if (ItemUseCoordinator.IsActive) return;
				_clearing = false; _started = false;
				string o = ItemUseCoordinator.Outcome;
				if (o == "removed" || o == "target_gone") _cleared++;
				else { _clearFails++; Note($"挖竖井里的挡路格没成:{o}/{ItemUseCoordinator.Reason}"); }
				return;
			}
			if (RopeLadder.IsRunning) return;
			_started = false;
			_ropesPlaced += RopeLadder.Placed;
			if (AtRopeTop(p)) { Go(Ph.TopPlatform); return; }
			_lastWhy = $"rope {RopeLadder.Outcome}/{RopeLadder.Reason}";
			// 这一种绳用完了 = 正常换料,不算失败;别的原因(头顶挖不动、不在绳上)才计次
			if (RopeLadder.Placed > 0 || BestRope(out _) < 0) return;
			if (++_tries > MaxTries) { Abort($"绳铺不上去:{_lastWhy}"); Go(Ph.Descend); }
		}

		// 顺着竖井里现成的绳往上爬(按住"上",地上站着时这一下就抓住了),爬到它的顶交回 RopeUp:
		// 够高就上桥,不够高 RopeLadder 从那儿接着放。爬不动(头顶被挡)也交回去,由 RopeLadder 处理
		static void ClimbExisting(Player p)
		{
			int cy = ActExecutor.OriginCy(p);
			if (!_started)
			{
				_started = true; _climbStall = 0; _climbLastCy = cy;
				Note($"竖井里已经有绳(顶在{_climbTop}),直接爬上去,不放新的");
			}
			// 到顶 = 脚在绳顶下 3 行以内:绳顶上面压着顶台时头顶着它,脚停在顶下 3 行,再按也上不去(1029:停在 111,顶 108)
			if (cy <= _climbTop + 3) { Go(Ph.RopeUp); return; }
			if (cy != _climbLastCy) { _climbLastCy = cy; _climbStall = 0; }
			else if (++_climbStall > 120)
			{
				_climbFails++;
				Note($"顺现成的绳爬不动:停在({ActExecutor.OriginCx(p)},{cy})");
				Go(Ph.RopeUp);
				return;
			}
			p.controlUp = true;
		}

		// 绳顶上面那一格放平台(绳子算锚点)。人挂在绳顶时头正在那附近,放不进就往上挪一格当平台行
		static void TopPlatform(Player p)
		{
			if (IsPlatformAt(_shaftX, _row)) { Go(Ph.HopTop); return; }
			if (!_started)
			{
				int id = BestPlatform(out _);
				if (id < 0) { OutOfMaterial("platform"); Go(Ph.Descend); return; }
				ItemUseCoordinator.Start(new ItemUseRequest
				{ TargetWx = _shaftX, TargetWy = _row, Slot = PlaceAction.FindSlotById(id), DurationTicks = 0, Strict = false });
				_started = true;
				return;
			}
			if (ItemUseCoordinator.IsActive) return;
			_started = false;
			if (IsPlatformAt(_shaftX, _row)) { Go(Ph.HopTop); return; }
			_lastWhy = $"顶台 {ItemUseCoordinator.Outcome}/{ItemUseCoordinator.Reason}";
			if (++_tries > MaxTries) { Abort($"绳顶放不上平台({_shaftX},{_row}):{_lastWhy}"); Go(Ph.Descend); return; }
			if (_tries == 2) { _row--; Note($"顶台放不进,平台行上移到 {_row}"); }
		}

		static void HopTop(Player p)
		{
			if (!_started) { HopUp.Start(_row, _shaftX, out _); _started = true; return; }
			if (HopUp.IsRunning) return;
			_started = false;
			if (OnBridgeRow(p)) { Note($"站上竖井顶 ({_shaftX},{_row})"); NextSide(first: true); return; }
			if (++_tries > MaxTries) { Abort($"没站上竖井顶平台:人在({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}) hop={HopUp.Outcome}"); Go(Ph.Descend); }
		}

		// 往这一侧第 _k 个岛的近边铺。到了就开这个岛的箱子
		static void Bridge(Player p)
		{
			var (dir, isl) = _sides[_side];
			int si = dir > 0 ? 0 : 1;
			int edge = NearEdge(isl[_k], dir);
			if (!_started)
			{
				if (ActExecutor.OriginCy(p) > _row + FellRows) { Abort("从桥上掉下去了"); Finish("failed", _fail); return; }
				// 打鸟妖时走位常跳起来:半空里的行号不是站的那一行,拿它去起 BridgeBuilder 必然 bad_stand,
				// 连着 3 帧 3 次就把这一侧放弃了(1029:左桥停在 1994、右桥停在 2519,都是"人在103,该站在106")。
				// 先等落地;落地了还不在桥行上(站到别的东西上了)就回桥头
				if (p.velocity.Y != 0f) return;
				if (ActExecutor.OriginCy(p) != _row - 1)
				{
					// 回桥头也算一次"没铺出东西":铺桥 ↔ 回桥头来回跳而一块都没放,几次后放弃这一侧,别再转成死循环
					if (++_noProgress > MaxTries)
					{ Skip($"{SideName(dir)}桥:回不到桥行(人在{ActExecutor.OriginCy(p)},桥行{_row})"); Go(Ph.Return); return; }
					Go(Ph.Rejoin); return;
				}
				int cx = ActExecutor.OriginCx(p);
				int remaining = dir > 0 ? edge - cx : cx - edge;
				if (remaining <= 0) { BeginLoot(p, isl[_k]); return; }
				// 前面已经有现成的桥(上一趟铺的):先走过去。BridgeBuilder 碰到现成的平台只记 already、人不挪,
				// 原地反复"start 120 → done placed=0 already=120/120",每 3 tick 一圈直到游戏卡死(1029_085352)
				int run = ExistingRun(cx, dir, remaining);
				if (run >= 2) { _walkTo = cx + dir * run; Go(Ph.Walk); return; }
				int want = System.Math.Min(remaining, BridgeChunk);
				int id = EnsurePlatforms(want, out int stock);
				if (id < 0) { OutOfMaterial("platform"); Note($"差{remaining}格到{SideName(dir)}边第{_k + 1}个岛(列{edge})"); Go(Ph.Return); return; }
				int n = System.Math.Min(want, stock);
				if (!BridgeBuilder.Start(id.ToString(), dir > 0 ? "right" : "left", n, int.MinValue, _row, out string why))
				{
					_lastWhy = "桥起不来:" + why;
					if (++_tries > MaxTries) { Skip($"{SideName(dir)}桥停在列{cx}:{_lastWhy}"); Go(Ph.Return); }
					return;
				}
				_segFrom = cx;
				_started = true;
				return;
			}
			if (BridgeBuilder.IsRunning) return;
			_started = false;
			_platLaid += BridgeBuilder.Placed;
			int at = ActExecutor.OriginCx(p);
			if (dir > 0 ? at > _reach[si] : at < _reach[si]) _reach[si] = at;
			bool progressed = BridgeBuilder.Placed > 0 || at != _segFrom;
			if (progressed) _noProgress = 0;
			else if (++_noProgress > MaxTries)
			{ Skip($"{SideName(dir)}桥在列{at}原地不动:{BridgeBuilder.Outcome} placed=0"); Go(Ph.Return); return; }
			if (BridgeBuilder.Outcome == "done" || BridgeBuilder.Placed > 0) { Go(Ph.Bridge); return; }   // 照明由统一管理器在两段之间接管
			_lastWhy = $"bridge {BridgeBuilder.Outcome}/{BridgeBuilder.Reason}";
			if (++_tries > MaxTries) { Skip($"{SideName(dir)}桥停在列{at}:{_lastWhy}"); Go(Ph.Return); }
		}

		// 沿着现成的桥走到 _walkTo:【直接按方向键】,不走寻路。桥是平的,按住就到;
		// 原来交给 RecedingNav,每次被鸟妖打断都停掉寻路、打完重起又先建 1~2 秒的场,
		// 天上怪不断,10 分钟一步没挪(1029 实测)。按键走打断了也是原地接着按,不丢进度。
		// 这一步【不为打架停】(见 Tick):走路不占手,Combat 照样边走边打;按住"下"会穿桥,这里压住
		const int WalkStallFrames = 180;
		static int _walkLastX, _walkStall;
		static void Walk(Player p)
		{
			int dir = _sides[_side].dir, si = dir > 0 ? 0 : 1;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			if (!_started) { _started = true; _segFrom = cx; _walkLastX = cx; _walkStall = 0; }
			if (cy > _row + FellRows) { Abort("从桥上掉下去了"); Finish("failed", _fail); return; }
			// 被打得离开了桥行(跳到别的东西上了):落了地还不在桥行上,就先回桥头
			if (p.velocity.Y == 0f && cy != _row - 1) { Go(Ph.Rejoin); return; }
			if (dir > 0 ? cx > _reach[si] : cx < _reach[si]) _reach[si] = cx;
			if (dir > 0 ? cx >= _walkTo : cx <= _walkTo) { _noProgress = 0; Go(Ph.Bridge); return; }
			if (cx != _walkLastX) { _walkLastX = cx; _walkStall = 0; }
			else if (++_walkStall > WalkStallFrames)
			{
				if (++_noProgress > MaxTries)
				{ Skip($"走不过现成的桥:停在列{cx},要到{_walkTo}"); Go(Ph.Return); return; }
				Go(Ph.Bridge);   // 换个办法:BridgeBuilder 会挖开挡路的
				return;
			}
			if (dir > 0) p.controlRight = true; else p.controlLeft = true;
			p.controlDown = false;
		}

		// 从 cx 往 dir 数:桥行上连着几格已经能走(有平台或实心地、上面两格空着),最多数到 max
		static int ExistingRun(int cx, int dir, int max)
		{
			int k = 0;
			while (k < max)
			{
				int x = cx + dir * (k + 1);
				if (!Predicates.IsGround(x, _row) || Predicates.IsWall(x, _row - 1) || Predicates.IsWall(x, _row - 2)) break;
				k++;
			}
			return k;
		}

		// 开完一个岛:同一侧还有下一个岛就回桥头接着铺,没有就回竖井
		static void AfterIsland()
		{
			var (_, isl) = _sides[_side];
			if (_material.Length == 0 && _k + 1 < isl.Count) { _k++; Go(Ph.Rejoin); return; }
			Go(Ph.Return);
		}

		// 回到这一侧桥头(铺到的最远那格上面)站好,好接着往下一个岛铺。人开完箱子可能在岛上,也可能已经站在桥行上
		static void Rejoin(Player p)
		{
			int si = _sides[_side].dir > 0 ? 0 : 1;
			if (!_started)
			{
				if (OnBridgeRow(p)) { Go(Ph.Bridge); return; }
				RecedingNav.Start(_reach[si], _row - 1, RecedingNav.Mode.Stand);
				_started = true;
				return;
			}
			if (RecedingNav.Active) return;
			_started = false;
			if (OnBridgeRow(p)) { Go(Ph.Bridge); return; }
			if (++_tries > MaxTries) { Skip($"回不到桥头({_reach[si]},{_row - 1}):{RecedingNav.LastStop}"); Go(Ph.Return); }
		}

		static void Loot(Player p)
		{
			if (!_doLoot || _chestI >= _chests.Count) { AfterIsland(); return; }
			var c = _chests[_chestI];
			if (!_started)
			{
				if (!TreasureGrab.Start(c.x, c.y, out string why)) { _lootFailed++; Skip($"箱子({c.x},{c.y}) 起不来:{why}"); _chestI++; return; }
				_started = true;
				return;
			}
			if (TreasureGrab.IsRunning) return;
			_started = false;
			if (TreasureGrab.Outcome == "done") { _looted++; Note($"开了箱子({c.x},{c.y}) {TreasureGrab.Reason}"); }
			else { _lootFailed++; Skip($"箱子({c.x},{c.y}) {TreasureGrab.Outcome}/{TreasureGrab.Reason}"); }
			_chestI++;
		}

		static void Return(Player p)
		{
			if (!_started)
			{
				if (AtShaftTop(p)) { NextSide(first: false); return; }
				RecedingNav.Start(_shaftX, _row - 1, RecedingNav.Mode.Stand);
				_started = true;
				return;
			}
			if (RecedingNav.Active) return;
			_started = false;
			if (AtShaftTop(p)) { NextSide(first: false); return; }
			if (++_tries > MaxTries) { Abort($"回不到竖井顶({_shaftX},{_row - 1}):{RecedingNav.LastStop}"); Finish("failed", _fail); }
		}

		// 按住"下":站在顶台上 = 穿过平台,碰到绳子 = 抓住往下滑,一直滑到绳底落地
		static void Descend(Player p)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			if (!_started)
			{
				_started = true; _descendFrames = 0; _groundedFrames = 0;
				_descendBudget = 240 + 8 * System.Math.Max(0, _surfaceY - cy);
				Note($"顺绳下去 从({cx},{cy}) 到地面 y={_surfaceY}");
			}
			// 落地 = 脚下是实心地、没在掉。【不看在不在绳上】:最底那根绳就钉在地面上一格,站在地上也算"在绳上",
			// 原来按"不在绳上"判,人早到地面了还按着下一直等到超时(2026-10-29 实测)
			if (p.velocity.Y == 0f && Predicates.IsWall(cx, cy + 1))
			{
				if (++_groundedFrames >= 10) { FinishFinal(); return; }
			}
			else _groundedFrames = 0;
			if (++_descendFrames > _descendBudget) { Skip($"下绳超时,停在({cx},{cy})"); FinishFinal(); return; }
			p.controlDown = true;
		}

		// ── 步骤之间 ──

		static void NextSide(bool first)
		{
			if (!first) _side++;
			_k = 0; _noProgress = 0;
			if (_material.Length > 0 || _side >= _sides.Count) { Go(Ph.Descend); return; }
			var (dir, isl) = _sides[_side];
			Note($"开始铺{SideName(dir)}桥,先到最近的岛(近边列{NearEdge(isl[0], dir)}),这一侧共{isl.Count}个岛");
			Go(Ph.Bridge);
		}

		// 岛靠竖井那一侧的边:铺到这儿就能走上岛
		static int NearEdge(int i, int dir) => dir > 0 ? _islands[i].X0 : _islands[i].X1;

		// 这个岛上(含边上几列)、天空层里的箱子,按离人远近排
		static void BeginLoot(Player p, int island)
		{
			var isl = _islands[island];
			_chests.Clear(); _chestI = 0;
			for (int i = 0; i < Main.maxChests; i++)
			{
				var ch = Main.chest[i];
				if (ch == null || ch.y >= _skyLimit || ch.x < isl.X0 - 3 || ch.x > isl.X1 + 3) continue;
				_chests.Add((ch.x, ch.y));
			}
			int px = ActExecutor.OriginCx(p);
			_chests.Sort((a, b) => System.Math.Abs(a.x - px).CompareTo(System.Math.Abs(b.x - px)));
			Note($"到了{SideName(_sides[_side].dir)}边第{_k + 1}个岛({isl.X0}..{isl.X1}),箱子{_chests.Count}个{(_doLoot ? "" : "(不开箱)")}");
			Go(Ph.Loot);
		}

		static void Go(Ph ph) { _ph = ph; _started = false; _tries = 0; }

		static void StopSub()
		{
			if (!_started) return;
			switch (_ph)
			{
				case Ph.GotoShaft: case Ph.Return: case Ph.Rejoin: RecedingNav.Stop(); break;
				case Ph.RopeUp: RopeLadder.Stop(); SettleAt.Stop(); ItemUseCoordinator.Stop(); _aligning = false; _clearing = false; break;
				case Ph.TopPlatform: ItemUseCoordinator.Stop(); break;
				case Ph.HopTop: HopUp.Stop(); break;
				case Ph.Bridge: BridgeBuilder.Stop(); break;
				case Ph.Loot: TreasureGrab.Stop(); break;
			}
			_started = false;
		}

		static void OutOfMaterial(string what)
		{
			if (_material.Length == 0) _material = what;
			Note($"没{(what == "rope" ? "绳" : "平台")}了,收工回家");
		}

		static void Abort(string why) { if (_fail.Length == 0) _fail = why; Note("失败:" + why); }
		static void Skip(string why) { Note("跳过:" + why); }

		static void FinishFinal()
		{
			if (_fail.Length > 0) Finish("failed", _fail);
			else if (_material.Length > 0) Finish("out_of_material:" + _material, "下一趟从现成的绳和桥接着铺");
			else Finish("done", "");
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done; _started = false;
			Outcome = outcome; Reason = reason;
			Note($"{outcome} {reason} | 放绳{_ropesPlaced} 挖竖井挡路{_cleared} 铺平台{_platLaid} 开箱{_looted} 没开成{_lootFailed} 让路{_pauses}次");
		}

		// ── 勘察 ──

		static bool IsIslandTile(ushort t) =>
			t == TileID.Cloud || t == TileID.RainCloud || t == TileID.SnowCloud || t == TileID.Sunplate;

		static void Survey()
		{
			_islands.Clear();
			_skyLimit = (int)(Main.worldSurface * 0.45);
			int start = -1, last = -1;
			for (int x = 41; x < Main.maxTilesX - 41; x++)
			{
				bool has = false;
				for (int y = 5; y < _skyLimit && !has; y++)
				{
					var t = Main.tile[x, y];
					if (t.HasTile && IsIslandTile(t.TileType)) has = true;
				}
				if (!has) continue;
				if (start < 0) start = x;
				else if (x - last > IslandGap) { AddIsland(start, last); start = x; }
				last = x;
			}
			if (start >= 0) AddIsland(start, last);
		}

		static void AddIsland(int x0, int x1)
		{
			if (x1 - x0 + 1 < IslandMinWidth) return;
			var tops = new List<int>();
			for (int x = x0; x <= x1; x++)
				for (int y = 5; y < _skyLimit; y++)
					if (Predicates.IsWall(x, y)) { tops.Add(y); break; }
			if (tops.Count == 0) return;
			tops.Sort();
			_islands.Add(new Island { X0 = x0, X1 = x1, Top = tops[tops.Count / 2] });
		}

		// ── 竖井 ──

		// 先挑已经有绳的列(接着上次的铺),再挑附近没有人造方块、往上挡路最少、离出生点最近的列
		static int PickShaft()
		{
			int sx = Main.spawnTileX, best = -1, bestScore = int.MaxValue;
			for (int d = 0; d <= ShaftScan; d++)
				foreach (int s in d == 0 ? new[] { 1 } : new[] { 1, -1 })
				{
					int x = sx + s * d;
					if (x < 41 || x >= Main.maxTilesX - 41) continue;
					int surf = SurfaceY(x);
					if (surf < 0) continue;
					int ropes = 0, blockers = 0;
					for (int y = _row; y < surf; y++)
					{
						var t = Main.tile[x, y];
						if (!t.HasTile) continue;
						if (Main.tileRope[t.TileType]) ropes++; else blockers++;
					}
					// 已经有一整段绳的列(上一趟的天路)直接认,不管旁边;否则才查附近有没有房子
					if (ropes < 20 && BuiltNear(x, surf)) continue;
					int score = blockers * 10 - ropes * 100 + d;
					if (score < bestScore) { bestScore = score; best = x; }
				}
			return best;
		}

		// 附近有房子(人造方块)。【平台不算】:天路自己的顶台/桥就是平台,算进去的话竖井那列连同左右两列全被排除,
		// 换到旁边一列重新放绳(1029_085352:绳在 2100,挑成了 2096)
		static bool BuiltNear(int x, int surf)
		{
			for (int c = x - BuiltMargin; c <= x + BuiltMargin; c++)
				for (int y = _row; y <= surf; y++)
					if (LevelPlan.IsBuilt(c, y) && !IsPlatformAt(c, y)) return true;
			return false;
		}

		// 平台行往下第一块实心 = 这一列的地面(绳/平台不算)
		static int SurfaceY(int x)
		{
			int limit = System.Math.Min(Main.maxTilesY - 2, (int)Main.worldSurface + 80);
			for (int y = System.Math.Max(1, _row + 1); y < limit; y++)
				if (Predicates.IsWall(x, y)) return y;
			return -1;
		}

		// 人挂在一根绳的顶上,而且这根绳到了(或差一格)目标绳顶。
		// 【绳在哪一列、顶在哪一行都以实物为准】:RopeLadder 开工时人可能已经飘了一列,绳就钉在那一列
		// (2026-10-29:挑的是 2099,绳在 2100,按 2099 查判成"铺不上去")。认下来之后竖井列、平台行都跟着改
		static bool AtRopeTop(Player p)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			int col = IsRope(cx, cy) || IsRope(cx, cy + 1) ? cx : RopeLadder.Col;
			int start = IsRope(col, cy) ? cy : IsRope(col, cy + 1) ? cy + 1 : -1;
			if (start < 0) return false;
			int top = start;
			while (IsRope(col, top - 1)) top--;
			if (top > _ropeTop + 1 || cy > top + 3) return false;
			if (col != _shaftX || top != _ropeTop)
				Note($"绳实际在列{col} 顶在{top}(原定列{_shaftX} 顶{_ropeTop}),竖井列/平台行跟着改");
			_shaftX = col; _ropeTop = top; _row = top - 1;
			return true;
		}

		static bool AtShaftBottom(Player p)
			=> ActExecutor.OriginCx(p) == _shaftX && p.velocity.Y == 0f && ActExecutor.OriginCy(p) >= _surfaceY - 2;

		static bool NearShaftBottom(Player p)
			=> System.Math.Abs(ActExecutor.OriginCx(p) - _shaftX) <= 3 && p.velocity.Y == 0f
			   && System.Math.Abs(ActExecutor.OriginCy(p) - (_surfaceY - 1)) <= 1;

		static bool AtShaftTop(Player p) => ActExecutor.OriginCx(p) == _shaftX && OnBridgeRow(p);

		static bool OnBridgeRow(Player p) => ActExecutor.OriginCy(p) == _row - 1 && p.velocity.Y == 0f;

		static bool OnRope(Player p)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			return IsRope(cx, cy) || IsRope(cx, cy + 1);
		}

		const int NearFoeCells = 15, NearShotCells = 10;

		// 近处有会伤人的敌怪,或者敌方射弹已经飞到跟前
		public static bool Threatened(Player p)
		{
			var me = p.Center;
			float foeR = NearFoeCells * 16f, shotR = NearShotCells * 16f;
			bool Within(Microsoft.Xna.Framework.Vector2 at, float r) => Microsoft.Xna.Framework.Vector2.DistanceSquared(at, me) <= r * r;
			for (int k = 0; k < Main.maxNPCs; k++)
			{
				NPC foe = Main.npc[k];
				// 会伤人的敌怪:不算友好 NPC、城镇 NPC、碰了不掉血的
				if (foe is { active: true, friendly: false, townNPC: false } && foe.damage > 0 && Within(foe.Center, foeR)) return true;
			}
			for (int k = 0; k < Main.maxProjectiles; k++)
			{
				Projectile shot = Main.projectile[k];
				if (shot is { active: true, hostile: true } && shot.damage > 0 && Within(shot.Center, shotR)) return true;
			}
			return false;
		}

		// 挂在【竖井那一列】的绳上(别的列的散绳不算)
		static bool OnShaftRope(Player p)
			=> ActExecutor.OriginCx(p) == _shaftX && OnRope(p);

		// 竖井那列从头顶往上(到绳顶目标为止)第一格"有东西但不是绳"的格,而且现在挖得着;没有 = null。
		// 草/藤这类一碰就掉的(tileCut)不算,绳放进去会自己顶掉
		static (int x, int y)? ShaftBlocker(Player p, int cy)
		{
			for (int y = cy - 1; y >= _ropeTop; y--)
			{
				if (!Predicates.InBounds(_shaftX, y)) break;
				var t = Main.tile[_shaftX, y];
				if (!t.HasTile || Main.tileRope[t.TileType] || Main.tileCut[t.TileType]) continue;
				return Reach.CanMine(p, _shaftX, y) ? (_shaftX, y) : null;
			}
			return null;
		}

		// 镐力最高的那把所在格(一样高取格号小的);没镐 = -1
		static int BestPickSlot(Player p) => Pockets.Strongest(p, it => it.pick).slot;

		// 竖井那列:从脚下(cy 或 cy+1)那根绳往上连着到哪一格;脚下没有绳 = -1
		static int ShaftRopeTop(int cy)
		{
			int start = IsRope(_shaftX, cy) ? cy : IsRope(_shaftX, cy + 1) ? cy + 1 : -1;
			if (start < 0) return -1;
			int top = start;
			while (IsRope(_shaftX, top - 1)) top--;
			return top;
		}

		static bool IsRope(int x, int y) => TileAsk.Rope(x, y);

		static bool IsPlatformAt(int x, int y) => TileAsk.Platform(x, y);

		// ── 材料 ──

		static int Count(int id) => Pockets.Count(Main.LocalPlayer, id);

		// 各种绳加起来几根
		static int RopeStock()
		{
			int sum = 0;
			foreach (int kind in RopeIds) sum += Count(kind);
			return sum;
		}

		// 剩得最多的那种绳(同数取 RopeIds 里排前面的);一根都没有 = -1
		static int BestRope(out int stock)
		{
			var have = new Dictionary<int, int>();
			foreach (int kind in RopeIds) have[kind] = Count(kind);
			return Pockets.Most(have, out stock);
		}

		// 能放出任何一种平台的物品(木平台、各色平台都行),按物品 id 合计,返回总数
		static int PlatformStock(out Dictionary<int, int> byType) =>
			Pockets.Tally(Main.LocalPlayer, it => it.createTile >= 0 && TileID.Sets.Platforms[it.createTile], out byType);

		// 要铺 want 格:平台不够先拿木头合木平台(1 木 = 2 平台,徒手就能合),合完再挑剩得最多的那种。
		// 木头也没有、平台一块都没有 = -1
		static int EnsurePlatforms(int want, out int stock)
		{
			int id = BestPlatform(out stock);
			if (stock >= want) return id;
			int wood = Count(ItemID.Wood);
			if (wood > 0)
			{
				int make = System.Math.Min(want - stock, wood * 2);
				int before = PlatformStock(out _);
				CraftCoordinator.Craft(ItemID.WoodPlatform, make);
				int after = PlatformStock(out _);
				Note($"平台剩{before},拿木头合了{after - before}块(要{make}){(after > before ? "" : " 合不出:" + CraftCoordinator.LastStop)}");
				id = BestPlatform(out stock);
			}
			return id;
		}

		static int BestPlatform(out int stock)
		{
			PlatformStock(out var byType);
			return Pockets.Most(byType, out stock);
		}

		// ── 记账 ──

		static void Note(string s)
		{
			DiagLog.Write("[skyroad] " + s);
			_log.Add(s);
			if (_log.Count > LogMax) _log.RemoveAt(0);
		}

		static string SideName(int dir) => dir > 0 ? "右" : "左";

		static string PhName(Ph ph) => ph switch
		{
			Ph.GotoShaft => "去竖井", Ph.RopeUp => "爬绳", Ph.ClimbExisting => "爬现成的绳", Ph.TopPlatform => "放顶台", Ph.HopTop => "跳上顶台",
			Ph.Bridge => "铺桥", Ph.Walk => "走现成的桥", Ph.Loot => "开箱", Ph.Rejoin => "回桥头", Ph.Return => "回竖井", Ph.Descend => "下绳", Ph.Done => "完成", _ => "空闲",
		};

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Esc(Outcome)).Append("\",\"reason\":\"").Append(Esc(Reason)).Append('"');
			sb.Append(",\"running\":").Append(Tf(IsRunning)).Append(",\"phase\":\"").Append(_ph.ToString().ToLowerInvariant()).Append('"')
			  .Append(",\"paused\":").Append(Tf(_paused))
			  .Append(",\"tries\":").Append(_tries)
			  .Append(",\"shaft_x\":").Append(_shaftX).Append(",\"surface_y\":").Append(_surfaceY)
			  .Append(",\"bridge_row\":").Append(_row).Append(",\"rope_top\":").Append(_ropeTop)
			  .Append(",\"ropes_placed\":").Append(_ropesPlaced).Append(",\"platforms_laid\":").Append(_platLaid)
			  .Append(",\"rope_stock\":").Append(Main.LocalPlayer != null ? RopeStock() : 0)
			  .Append(",\"platform_stock\":").Append(Main.LocalPlayer != null ? PlatformStock(out _) : 0)
			  .Append(",\"reach_right\":").Append(_reach[0]).Append(",\"reach_left\":").Append(_reach[1])
			  .Append(",\"wood\":").Append(Main.LocalPlayer != null ? Count(ItemID.Wood) : 0);
			// 正在铺向哪个岛、还差几格(按这一侧铺到的最远那列算)
			if (_side < _sides.Count && _k < _sides[_side].isl.Count)
			{
				var (dir, isl) = _sides[_side];
				int edge = NearEdge(isl[_k], dir), at = _reach[dir > 0 ? 0 : 1];
				sb.Append(",\"next_island\":{\"side\":\"").Append(dir > 0 ? "right" : "left").Append("\",\"index\":").Append(_k)
				  .Append(",\"edge_x\":").Append(edge).Append(",\"platforms_needed\":").Append(System.Math.Max(0, dir > 0 ? edge - at : at - edge)).Append('}');
			}
			sb
			  .Append(",\"chests_looted\":").Append(_looted).Append(",\"chests_failed\":").Append(_lootFailed)
			  .Append(",\"material\":\"").Append(_material).Append('"')
			  .Append(",\"last_why\":\"").Append(Esc(_lastWhy)).Append('"')
			  .Append(",\"islands\":[");
			sb.AppendJoin(',', _islands.Select(isl => $"{{\"x0\":{isl.X0},\"x1\":{isl.X1},\"top\":{isl.Top}}}"));
			sb.Append("],\"log\":[");
			sb.AppendJoin(',', _log.Select(line => "\"" + Esc(line) + "\""));
			return sb.Append("]}").ToString();
		}

		static string Tf(bool b) => b ? "true" : "false";

		// 只转反斜杠和双引号,换行压成空格(日志行偶尔带换行)
		static string Esc(string s)
		{
			var o = new StringBuilder((s ?? "").Length + 8);
			foreach (char ch in s ?? "")
			{
				if (ch == '\\' || ch == '"') o.Append('\\').Append(ch);
				else o.Append(ch == '\n' ? ' ' : ch);
			}
			return o.ToString();
		}
	}
}
