using System.Text;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// ROPE DOWN, the mirror of RopeLadder: hang a rope column DOWNWARD from where the player stands and climb down it,
	// until the feet reach goalRow. Rope is the cheapest safe way down (merchant sells it, climbing never fall-damages),
	// and the column stays behind as the way back up (nav2 climbs existing ropes on its own).
	//
	// Geometry. The rope goes in the column under the player's CENTER (vanilla grabs a rope by the center column and,
	// once climbing, snaps the 20px body centered on it, 2px into each neighbour column). So per row the shaft needs
	// three cells clear: the rope cell itself and both neighbours. Neighbours are dug only for rows the body will pass.
	//
	// Anchoring. A rope needs a tile or rope above or below it. The first rope goes into the player's own cell, standing
	// on the floor (same trick as RopeLadder); every later one hangs from the rope above it, so the column extends
	// through rock (dug first) and through open cave air alike.
	//
	// Safety. The body never outruns the rope: Down is held only while the rope reaches at least two rows below the
	// feet; near the end the body just hangs (no input on a rope = hold still) while more rope goes in. If support
	// vanishes while the body is off the rope, Up is pressed so it grabs instead of free-falling.
	//
	// Every step ends on a map fact (the cell is clear / a rope is there / the origin row changed), never a frame count.
	public static class RopeDown
	{
		private enum Ph { Idle, Align, Work, Swing, Extend, Exit, Done }
		private static Ph _ph = Ph.Idle;

		private enum Job { None, MineRope, PlaceRope, MineSide, Drain, PlaceTorch, LineWall, Pour, QuenchMine, ClearWall }
		private static Job _job = Job.None;
		private static int _jobX, _jobY;

		private static string _item = "";
		private static int _ropeSlot = -1;
		private static int _col;              // rope column, fixed at start
		private static int _goalRow;          // feet row to reach
		private static int _want, _placed;
		private static int _ropeBottom = -1;  // lowest rope cell of this column so far
		// 绳上 1~2 格的断口(当成连着的往下数,路过补上),见 NextJob
		private const int MaxGap = 2;
		private static readonly System.Collections.Generic.HashSet<int> _gaps = new();
		private static int _recoverTries;   // 掉下绳走回去重新抓的次数,见 Tick
		private static int _recoverFrames;  // 这一次走回绳边的寻路跑了多少帧(11-15:寻路走不到时一直等,卡了 3 分钟不报)
		const int RecoverNavFrames = 60 * 20;
		const int TunnelCells = 8;          // 离井这么多列以内掉出来:直接挖回去
		private static int _tunnelFrames;
		private static bool _tunnelGiveUp;
		private static (int x, int y) _tunnelLog;
		// 挖井的人在自己的井里(走位让出来用,见 AutomationPriority.HoldsFooting)。不要求正抓着绳:
		// 11-15 测试 787 行被小雪怪打了一下,击退把人打离绳、正往下落,这一帧不算"挂着",走位接管甩钩爪往左躲,
		// 把人拽出井掉进旁边的洞(792→811),直通车报 not_on_rope 停了
		public static bool Hanging
		{
			get
			{
				if (!IsRunning) return false;
				var p = Main.LocalPlayer;
				return p != null && p.active && !p.dead && System.Math.Abs(RopeMouthAlign.CenterCol(p) - _col) <= 1;
			}
		}

		// 这一列在 cy 附近(上面 4 行到下面 1 行)有没有绳:人掉在绳尾旁边时能走回去抓
		private static bool RopeNear(int cy)
		{
			for (int y = cy - 4; y <= cy + 1; y++)
				if (InBounds(_col, y) && IsRope(_col, y)) return true;
			return false;
		}
		private static int _lastCy, _stall, _fails, _frames;
		private static int _maxDrop;          // rows, biggest single free fall seen (should stay ~0)
		private static int _fallFrom = int.MinValue;

		private const int Ahead = 5;          // keep the rope at most this many rows below the feet (reach is the real cap)
		private const int StallLimit = 300;   // frames with no row change and nothing left to do
		private const int NoProgressLimit = 120 * 60;   // 绳底这么多帧没往下长就算卡住(排水/浇岩浆再慢也不该两分钟一格不动)
		private static int _progBottom = -1, _noProg;
		private const int MaxFails = 1;       // 放绳/挖格第一次失败就整个停:绝不边失败边往下走
		private const int MaxFrames = 60 * 240;
		// 时限按要下的行数放大:一行要挖 3 格 + 放 1 根绳,熔岩镐约 100 帧,留到 150。
		// 地狱直通车从地表下到地狱一千多到两千行,原来写死的 4 分钟走不完
		private const int FramesPerRow = 150;
		private static int _maxFrames = MaxFrames;

		public static bool IsRunning => _ph == Ph.Align || _ph == Ph.Work || _ph == Ph.Swing || _ph == Ph.Extend || _ph == Ph.Exit;

		// 【像人一样一口气放到底】。原版:拿着绳对着已有的绳点一下,新的一根接在这条绳的【最下端】,不管那一端离人多远
		// (Player.PlaceThing 对绳有专门的"顺着绳往下找第一个空格"处理)。所以人站在井口不动,一直点上面那根绳,
		// 绳就一路长到底,然后按 S 穿平台挂上去。以前每根都瞄自己够得着的格,只够放 2 根,人一步没动就判卡死
		private static int _ropeTop = -1;      // 这条绳最上面那一根(平台正下方/脚下那格)
		private static int _extendAim;         // 正在点的那根绳(够得着的最低一根)
		private static int _extendStall;
		private static bool _noExtend;         // 点了 ExtendStallLimit 帧绳没变长:原版不接这种,退回逐格放
		private const int ExtendStallLimit = 40;
		public static string Outcome = "idle";   // idle running done no_item blocked stuck lava stopped
		public static string Reason = "";

		private static int _mouthFloorRow, _alignStable;
		private static bool _mouthSnapped;

		public static bool Start(string itemName, int goalRow, int n, out string why) => Start(itemName, goalRow, n, -1, out why);

		// onRope:续挖(地狱直通车被打断后接着往下)。人已经挂在这条井的绳上,不用对准井口,直接从绳底接着铺
		public static bool Start(string itemName, int goalRow, int n, int col, out string why, bool onRope = false)
		{
			why = "";
			// agent 手动 /item_use 剩下的(倒完水没停):直通车开工就停掉它(11-16 bug 16:报 rope_down_busy 不开工)
			if (!IsRunning && ItemUseCoordinator.FromAgent) { DiagLog.Write("[rope_down] 开工前停掉 agent 的 item_use"); ItemUseCoordinator.Stop(); }
			if (IsRunning || ItemUseCoordinator.IsActive) { why = "busy"; return false; }
			RopeEntryTrace.ResetTrace();
			var p = Main.LocalPlayer;
			if (p == null) { why = "no_player"; return false; }
			// 【死了/腾空不开工】。1030_020334:挖开脚下掉 50 格摔死后,Python 照样发了 /rope_down,
			// 开工时读到的是尸体的位置 (2086,292);复活在出生点 (2103,242),之后每一根都 out_of_reach
			if (p.dead) { why = "player_dead"; return false; }
			if (onRope)
			{
				int cy0 = ActExecutor.OriginCy(p);
				// 离绳 3 列以内都行:站在井口旁边(导航停在离绳 3 列,1105 从出生点回来报 not_on_shaft_rope),抓绳那一步会横着走过去
				// 11-24 帮挖实测:人在井口旁边 4~8 列(井口平台/黑曜石上),回井口的寻路报 budget。离绳 NearGrabCols 列以内、
				// 绳顶在脚下 3 行以内都交给这里横着挪过去抓(见 _resumeGrab)
				if (col < 0 || System.Math.Abs(RopeMouthAlign.CenterCol(p) - col) > NearGrabCols || !(OnRope(p) || RopeNear(col, cy0) || RopeNear(col, cy0 + 3)))
				{ why = "not_on_shaft_rope"; return false; }
			}
			else if (p.velocity.Y != 0f) { why = "not_standing"; return false; }
			_ropeSlot = PlaceAction.HomeInHotbar(itemName);
			if (_ropeSlot < 0) { why = "no_item"; Outcome = "no_item"; Reason = itemName; return false; }
			if (ClearWay.PickSlot(p) < 0) { why = "no_pickaxe"; Outcome = "blocked"; Reason = "no_pickaxe"; return false; }
			_item = itemName;
			_col = col >= 0 ? col : RopeMouthAlign.CenterCol(p);
			int cy = ActExecutor.OriginCy(p);
			_mouthFloorRow = cy + 1;
			_mouthSnapped = false; _alignStable = 0;
			_goalRow = goalRow > cy ? goalRow : cy + 1;
			_want = n < 1 ? _goalRow - cy + 1 : n;
			_maxFrames = System.Math.Max(MaxFrames, (_goalRow - cy) * FramesPerRow);
			_placed = 0; _ropeBottom = -1; _fails = 0; _frames = 0; _stall = 0; _lastCy = cy; _gaps.Clear(); _recoverTries = 0; _sumpCells.Clear(); _tunnelFrames = 0; _tunnelGiveUp = false; _recoverFrames = 0;
			_maxDrop = 0; _fallFrom = int.MinValue;
			_job = Job.None;
			_swings.Clear();
			_skipSide.Clear();
			_drainPlan = null; _drains.Clear(); _badDrain.Clear(); _drainWait = 0; _drainBusy = false; _skipLine.Clear(); _lineSkippedCave.Clear(); _liningWait = 0; _skipPour.Clear(); _skipBreak.Clear(); _poursOn.Clear(); _quenchCool = 0; _reactWait = 0; _quenchWhy = ""; _pours = 0; _bucket = null; _refill = false; _skipScoop.Clear();
			_breathUp = false; _breathFrames = 0; _dive = false; _lavaUp = false; _landingBuilt = false;
			_reachRetries = 0; _lavaBlocked = null; _exposeWhy = ""; _exposedN.Clear(); _progBottom = -1; _noProg = 0; _landingTries.Clear(); _hangWhy = "";
			// 12-02 克 K5:line_why 是上一趟留下的(上回"身上没土没石头"),这一趟的状态里还写着,误导;K4 侧边挖不动的说明同样清掉
			_lineWhy = ""; _sideUnbreak = "";
			_climbOut = false;
			_lastTorchRow = int.MinValue / 2;
			_dropLogged = false;
			_ropeTop = -1; _noExtend = false; _extendStall = 0;
			_lakeFloor = -1; _landingPlatform = false; _lakeCheckAt = 0;
			Outcome = "running"; Reason = "";
			_ph = Ph.Align;
			if (onRope)
			{
				// 绳顶按现成的绳往上找到头。_ropeTop 有了,开工前那道"井口对准"的复核就不拦了
				int top = cy;
				while (InBounds(_col, top - 1) && IsRope(_col, top - 1)) top--;
				while (top <= cy + 3 && !IsRope(_col, top)) top++;
				_ropeTop = top;
				// 绳底顺着现成的绳往下找。以前留 -1 等站定了再找,人要是正往下掉(传送到井里、被打下来),
				// Steer 见 -1 什么都不按,一路掉过绳尾(1105 1388 开工,掉了 14 格 1402→1416)
				int bot = System.Math.Max(cy, top);
				while (InBounds(_col, bot + 1) && IsRope(_col, bot + 1)) bot++;
				// 挂在绳上开工时绳底也跨过 1~2 格的断口往下找(断口记下来路过补)
				for (bool more = true; more;)
				{
					more = false;
					for (int k = 1; k <= MaxGap && !more; k++)
						if (InBounds(_col, bot + 1 + k) && IsRope(_col, bot + 1 + k) && !IsRope(_col, bot + 1) && !Solid(_col, bot + 1) && !IsPlatform(_col, bot + 1))
						{
							for (int g = bot + 1; g < bot + 1 + k; g++) _gaps.Add(g);
							bot += k + 1;
							while (InBounds(_col, bot + 1) && IsRope(_col, bot + 1)) bot++;
							more = true;
						}
				}
				if (IsRope(_col, bot)) _ropeBottom = bot;
				_ph = Ph.Work;
				// 没压着绳(站在井壁台阶上):先横着挪过去抓住再干活,见 Tick
				// 12-02 克 K6:人和井之间隔着墙(掉出绳落进旁边的洞,续挖从洞里开工):不横着挪(推着墙 240 帧报 resume_grab_failed),
				// 交给 Tick 里"离井不远、中间隔着墙:直接挖回去"那条(TunnelCells 列内),挖通了它自己转成横着挪过去抓绳
				_resumeGrab = !OnRope(p) && !WallToShaft(p, cy);
				_grabFrames = 0;
			}
			else _resumeGrab = false;
			DiagLog.Write($"[ropedown] start {itemName} col={_col} from row {cy} to {_goalRow} n={_want}{(onRope ? " 挂在绳上续挖" : "")}");
			return true;
		}

		public static void Stop()
		{
			RopeEntryTrace.End(Main.LocalPlayer, "stopped", Reason);
			if (Outcome == "running") Outcome = "stopped";
			_ph = Ph.Idle;
			HangOnStop = false; BuildLanding = false; StopAboveLava = false;
			ItemUseCoordinator.Stop();
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			Player p = Main.LocalPlayer;
			if (p is not { active: true }) { Reason = "no_player"; Finish("stuck"); return; }
			if (p.dead) { Reason = "player_dead"; Finish("stuck"); return; }
			if (++_frames > _maxFrames) { Reason = "frame_cap"; Finish("stuck"); return; }

			// Complete alignment before steering, mining, or placing the first rope.
			if (_ph == Ph.Align)
			{
				RopeMouthAlign.ReleaseMovement(p);
				p.controlUseItem = p.controlUseTile = false;
				if (!_mouthSnapped)
				{
					if (!RopeMouthAlign.TrySnap(p, _col, _mouthFloorRow, out string why))
					{ Reason = RopeMouthAlign.Explain(p, _col, _mouthFloorRow, why); FinishNow("blocked"); return; }
					_mouthSnapped = true;
					return; // Let vanilla run before observing the corrected position.
				}
				if (!RopeMouthAlign.IsReady(p, _col, _mouthFloorRow, out string drift))
				{ Reason = RopeMouthAlign.Explain(p, _col, _mouthFloorRow, drift); FinishNow("blocked"); return; }
				if (++_alignStable >= 3)
				{
					_ph = Ph.Work;
					DiagLog.Write($"[ropedown] aligned col={_col} centerX={p.Center.X:0.###} vx={p.velocity.X:0.###} floor={_mouthFloorRow}");
				}
				return;
			}

			// The platform branch can set _ropeBottom before any rope exists.
			// Therefore guard first placement with _ropeTop/_placed, not _ropeBottom.
			if (_ph != Ph.Exit && _ropeTop < 0 && _placed == 0)
			{
				RopeMouthAlign.ReleaseMovement(p);
				if (!RopeMouthAlign.IsReady(p, _col, _mouthFloorRow, out string drift))
				{
					ItemUseCoordinator.Stop();
					Reason = RopeMouthAlign.Explain(p, _col, _mouthFloorRow, drift); FinishNow("blocked"); return;
				}
			}

			int cy = ActExecutor.OriginCy(p);
			bool onRope = OnRope(p);
			CapAtLake(cy);
			// 【被打下绳、掉进溶洞走开了:走回绳边重新抓】(11-12 联机测直通车:井打穿一个大溶洞,绳接到洞底,
			// 人在洞底被走位带出去 19 列,这里只会等,300 帧后报 not_on_rope_at_443 停了)。
			// 已经挂过绳(_ropeTop 有了)、站稳、离绳那列 2 列以上、身边这几行还有绳:寻路走到绳旁边,到了交给 _resumeGrab 对准抓绳。最多 4 次
			// 掉到绳底下面去了(井旁边的洞里,11-15 测试 788→811)身边没有绳,以前这里不管,300 帧后报 not_on_rope 停;
			// 也走回去:目标行取绳底(见下面 ty)
			if (!onRope && !_resumeGrab && _ropeTop >= 0 && _ph == Ph.Work && (RopeNear(cy) || (_ropeBottom >= 0 && cy > _ropeBottom + 1)))
			{
				int pc = RopeMouthAlign.CenterCol(p);
				// 掉到绳底下面 2 行以外、人还在绳那几列(11-15 测试:井打穿 1288 行大溶洞,被蝙蝠撞下绳,从 1290 掉到洞底 1305,
				// 正好在绳那一列,以前只认"离绳 2 列以上"才走回去,一次没试就报 not_on_rope):也寻路回绳底
				bool belowEnd = _ropeBottom >= 0 && cy > _ropeBottom + 2;
				if ((System.Math.Abs(pc - _col) > 1 || belowEnd) && p.velocity.Y == 0f)
				{
					// 【离井不远、中间隔着墙:直接挖回去】(11-15 测试:被传到井左边集水坑 (3429,783),和井隔一格石头。
					// 寻路的目标是挂绳的半空,规划 12 秒 BudgetExceeded 一条路都没有,4 次用完报停)。
					// 人那一行往上 3 行、人到井壁之间的实心格一格一格挖开,够不着就往井那边走一步;挖通了交给 _resumeGrab
					// 横着挪到绳正中、往下掉时按住抓绳。挖不动/挨着岩浆/10 秒没挖通才退回寻路
					if (!RecedingNav.Active && !_tunnelGiveUp && System.Math.Abs(pc - _col) > 1 && System.Math.Abs(pc - _col) <= TunnelCells)
					{
						int dir = pc < _col ? 1 : -1;
						(int x, int y)? cell = null;
						for (int x = pc + dir; System.Math.Abs(x - _col) > 1 && cell == null; x += dir)
							for (int y = cy - 2; y <= cy; y++)
								if (Solid(x, y)) { cell = (x, y); break; }
						if (cell == null)
						{
							_resumeGrab = true; _grabFrames = 0; _tunnelFrames = 0;
							DiagLog.Write($"[ropedown] 人({pc},{cy})到井之间通了,横着挪过去抓绳");
							return;
						}
						var c = cell.Value;
						bool bad = LavaRisk(c.x, c.y) || !DigTable.BreakableBy(c.x, c.y, ClearWay.PickSlot(p) >= 0 ? p.inventory[ClearWay.PickSlot(p)].pick : 0);
						if (!bad && ++_tunnelFrames < 600)
						{
							_stall = 0;
							if (CanMineWithPick(p, c.x, c.y))
							{
								if (_tunnelFrames < 3 || _tunnelLog != c) { _tunnelLog = c; DiagLog.Write($"[ropedown] 掉出绳外(人在 {pc},{cy}),挖开回井的路 ({c.x},{c.y})"); }
								Swing(Job.ClearWall, c.x, c.y, ClearWay.PickSlot(p));
								return;
							}
							p.controlLeft = dir < 0; p.controlRight = dir > 0;   // 够不着:往挖开的那边走一步
							return;
						}
						_tunnelGiveUp = true;
						DiagLog.Write($"[ropedown] 挖回井的路没成({(bad ? $"({c.x},{c.y}) 挖不动或挨着岩浆" : "10 秒没挖通")}),改用寻路");
					}
					// 回绳边的寻路 20 秒还没到就算这次没成(11-15 测试:人被走位从绳上带跳到井口外的坡底,
					// 目标定在人那一行 = 井底下面的实心石头里,寻路要搭平台、身上没有,一直等,卡计时每帧清零,3 分钟不报)
					if (RecedingNav.Active)
					{
						if (++_recoverFrames < RecoverNavFrames) { _stall = 0; return; }
						DiagLog.Write($"[ropedown] 走回绳边 {RecoverNavFrames / 60} 秒没走到({RecedingNav.LastStop}),这次算没成");
						RecedingNav.Stop();
					}
					// 上一次寻路刚结束(一帧就报失败那种)先缓一秒再试,别一帧烧掉一次(11-15 测试 4 秒用完 4 次)
					else if (_recoverTries > 0 && ++_recoverFrames < 60) { _stall = 0; return; }
					// 11-24 鱼文第 4 条/克文第 11 条:井通进大洞,人掉到绳尾下面的洞底,寻路回半空的绳格一直失败。
					// 从洞底够得着绳尾就点它:原版会把绳一路接到洞底,再照常续挖时抓绳
					if (belowEnd && System.Math.Abs(pc - _col) <= 2 && !_noExtend && RopeSlot(p) >= 0 && ReachableRope(p) is int aimUp and >= 0)
					{
						DiagLog.Write($"[ropedown] 掉进洞底 ({pc},{cy}),绳底 {_ropeBottom} 够得着:点绳让它接到洞底再抓");
						BeginExtend(aimUp);
						_stall = 0;
						return;
					}
					if (_recoverTries < 4)
					{
						_recoverTries++;
						_recoverFrames = 0;
						// 目标行不比绳底深:绳底下面还没挖,人那一行可能在井底下面的石头里,走不进去。
						// 目标列给【绳那一列】:寻路认得绳,会挖开隔着的墙走过去抓上(帮手 HellAssist 这么走成了);
						// 以前给旁边一列,那是井里的半空,寻路当场报 air_unreachable
						int ty = _ropeBottom >= 0 ? System.Math.Min(cy, _ropeBottom) : cy;
						DiagLog.Write($"[ropedown] 不在绳上(人在 {pc},{cy},绳在 {_col} 列,绳底 {_ropeBottom}),走回绳上 ({_col},{ty}) 重新抓 第{_recoverTries}次");
						// 12-02 克 K6:以前是 Start(_col, ty) = Snap 模式,绳格在半空,被吸到下面洞底的地上,走回去根本挂不上绳。
						// 按附近行站到绳那一格(直播里 /nav_recede 去绳底一次就挂上了,走的就是这个)
						RecedingNav.Start(_col, ty, RecedingNav.Mode.Near);
						_stall = 0;
						return;
					}
					Reason = $"not_on_rope_at_{cy}:掉出绳外走不回去(试了 4 次)" + (belowEnd
						? $";人在洞底 ({pc},{cy}),绳底悬在 ({_col},{_ropeBottom}),差 {cy - _ropeBottom} 行够不着。搭一根柱子/用钩爪回到绳上再发 /hellevator 续挖"
						: $";人在 ({pc},{cy}),绳在 {_col} 列");
					Finish("stuck");
					return;
				}
				else if (_recoverTries > 0 && System.Math.Abs(pc - _col) <= 1 && !belowEnd)
				{
					if (RecedingNav.Active) RecedingNav.Stop();
					_resumeGrab = true; _grabFrames = 0;
					DiagLog.Write($"[ropedown] 回到绳边了 ({pc},{cy}),对准抓绳");
				}
			}
			if (_resumeGrab)
			{
				// 挪到绳那一列【正中】才算:只蹭到绳、脚还踩着台阶时按 Down 抓不住(1105 (4244,708) 挂着不动 300 帧判 climb_stalled)。
				// 正中脚下是空井,人会往下掉,掉的时候压着绳按 Down 就抓住
				float dx = RopeMouthAlign.TargetCenter(_col) - p.Center.X;
				if (onRope && System.Math.Abs(dx) <= 3f)
				{
					_resumeGrab = false; _tunnelFrames = 0; _tunnelGiveUp = false; _recoverTries = 0;   // 回到绳上:下次再被打下去从头算
					DiagLog.Write($"[ropedown] 续挖:挪到绳正中了 ({RopeMouthAlign.CenterCol(p)},{cy})");
				}
				else
				{
					if (++_grabFrames > ResumeGrabFrames) { Reason = $"resume_grab_failed_at_{cy}"; Finish("stuck"); return; }
					p.controlUseItem = p.controlUseTile = false;
					// 差得不多(和井口对准一样最多 24px)、身子挪过去不撞实心:直接把横坐标挪到绳正中,
					// 脚下是空井人就往下落,落的时候按 Down 抓绳。1105 (4243,707) 站在井边石头上按右键 2 秒人一动不动
					var at = new Microsoft.Xna.Framework.Vector2(RopeMouthAlign.TargetCenter(_col) - p.width * 0.5f, p.position.Y);
					if (System.Math.Abs(dx) > 3f && System.Math.Abs(dx) <= RopeMouthAlign.MaxCorrectionPx && !Collision.SolidCollision(at, p.width, p.height))
					{
						p.position.X = at.X;
						p.velocity.X = 0f;
						DiagLog.Write($"[ropedown] 续挖:横着挪 {dx:0.0}px 到绳正中");
						return;
					}
					p.controlLeft = dx < -2f;
					p.controlRight = dx > 2f;
					p.controlDown = p.velocity.Y > 0f;   // 走出台阶往下掉:按着 Down,压到绳就抓住
					// 12-02 克 K5:井口盖着平台(石平台/上回的台子),人对准了绳列站在平台上,脚下不空、不会往下掉,
					// 只在下落时按 Down 就永远抓不上(实测 resume_grab_failed_at_446)。站在平台上就按 Down 穿下去,落的时候压到绳抓住
					if (System.Math.Abs(dx) <= 3f && p.velocity.Y == 0f && IsPlatform(RopeMouthAlign.CenterCol(p), cy + 1)) p.controlDown = true;
					return;
				}
			}
			// 【沾了岩浆往上爬】:手上的活立刻停,顺着绳往上,爬到能流过来的岩浆离脚 3 行以外。
			// 生存反射在绳上不再按跳/垫块(那一跳松了绳,1105 1919 行掉进岩浆湖烧死),逃命归这里
			if (onRope && p.lavaWet && !_lavaUp)
			{
				_lavaUp = true; _bucket = null;
				if (_ph == Ph.Swing) { ItemUseCoordinator.Stop(); _ph = Ph.Work; }
				DiagLog.Write($"[ropedown] 沾到岩浆了 在 {cy} 行,顺着绳往上爬");
			}
			if (_lavaUp)
			{
				p.controlUseItem = p.controlUseTile = false; p.controlDown = false;
				if (!p.lavaWet && !LavaAtBody(cy) && !LavaBelow(cy, 3)) { _lavaUp = false; DiagLog.Write($"[ropedown] 离岩浆够远了 在 {cy} 行"); }
				else { p.controlUp = onRope; return; }
			}
			// 【憋气保险】(11-05 主播的办法):真泡进水里憋上气了(水从上面流下来、排水没放干净),停下手里的活,
			// 顺着绳往上爬出水,换满气再接着干。气低于 20% 才上(主播:3/4、3/5 太严,一口气挖不了几格)。
			// 挂在绳上时另一个 mod 的缺氧救援让给这里管(ManagesBreath),气掉到 10% 它才接手
			if (!_breathUp && onRope && !p.gills && !p.merman && p.breath < p.breathMax / 5)
			{
				_breathUp = true; _breathFrames = 0;
				if (_ph == Ph.Swing) { ItemUseCoordinator.Stop(); _ph = Ph.Work; }
				DiagLog.Write($"[ropedown] 憋气了 {p.breath}/{p.breathMax} 在 {cy} 行,先往上爬出水换满气");
			}
			if (_breathUp)
			{
				p.controlUseItem = p.controlUseTile = false;
				if (p.breath >= p.breathMax && !p.wet) { _breathUp = false; DiagLog.Write($"[ropedown] 气换满了 在 {cy} 行,接着干"); }
				else
				{
					if (++_breathFrames > BreathFrames) { Reason = $"cannot_breathe_at_{cy}"; Finish("stuck"); return; }
					p.controlUp = onRope && (p.wet || WaterBelow(cy, 1));
					return;
				}
			}
			TrackFall(p, cy, onRope);
			Steer(p, cy, onRope);

			if (_ph == Ph.Swing)
			{
				if (ItemUseCoordinator.IsActive) return;
				ReadSwing();
				// ReadSwing 可能已经 Finish 了。以前这里无条件改回 Work,失败永远停不下来,每 2 帧重挥一次(日志刷屏几十条 no_swing)
				if (_ph == Ph.Swing) _ph = Ph.Work;
				return;
			}
			if (_ph == Ph.Extend) { TickExtend(p); return; }
			if (_ph == Ph.Exit) { TickExit(p, cy, onRope); return; }

			// arrived: feet on the goal row (or below), standing or hanging still.
			// 【掉下来的不算到】:落到目标行但途中自由落体过 = 绳没起作用,报 fell,别报 done(1030_041956 掉 40 格报了 done)
			// 绳已经接到目标行、人挂在绳最下端也算到(挂在最后一根上脚在目标行上面一行,1105 2219 等不到 2220 判 climb_stalled)
			bool atRopeEnd = _ropeBottom >= _goalRow && cy >= _goalRow - 1 && onRope && !BuildLanding;
			// 搭台子的(地狱直通车):脚真踩在台子上才算到。挂在绳尾不动也是 velocity.Y == 0,以前这样就报了 done
			if ((cy >= _goalRow || atRopeEnd) && p.velocity.Y == 0f && (!BuildLanding || _landingBuilt && StandingOnSolid(p, cy)))
			{
				if (_maxDrop > 3) { Reason = $"fell_{_maxDrop}_rows"; FinishNow("fell"); }
				else { if (_lineSkippedCave.Count > 0) Reason = CaveWallNote(); Finish("done"); }
				return;
			}

			if (cy != _lastCy) { _lastCy = cy; _stall = 0; }
			// 【来回晃也算卡住】(11-15 测试:人在 1222/1223 上下抽,每换一行 _stall 清零,看门狗永远不响,干耗 4 分钟)。
			// 绳底 NoProgressLimit 帧没往下长、也不是在上去舀水:报卡住,原因照 climb_stalled 那样写全
			if (_ropeBottom > _progBottom || _refill) { _progBottom = System.Math.Max(_progBottom, _ropeBottom); _noProg = 0; }
			else if (++_noProg >= NoProgressLimit)
			{
				Reason = $"no_progress_at_{cy}:绳底 {_ropeBottom} 停了 {NoProgressLimit / 60} 秒";
				if (_hangWhy.Length > 0) Reason += ";" + _hangWhy;
				if (_lavaBlocked is { } nb) Reason += $";({nb.X},{nb.Y}) 挨着岩浆不敢挖:{(_exposeWhy.Length > 0 ? _exposeWhy : _lavaBlockedWhy)}";
				if (_quenchWhy.Length > 0) Reason += ";" + _quenchWhy;
				if (_lineWhy.Length > 0) Reason += ";井壁没补:" + _lineWhy;
				if (_sideUnbreak.Length > 0) Reason += ";" + _sideUnbreak;
				Finish("stuck");
				return;
			}

			// 【站定才动手】:脚踩实地或挂在绳上不动(两种都是 velocity.Y == 0)。下落/攀爬中不放也不挖,
			// 节奏是 站定 → 放一根 → 爬下一格 → 站定 → 再放。Steer 已经在让人抓绳/停住
			if (p.velocity.Y != 0f) { _stall = 0; return; }

			_lavaBlocked = null;
			if (NextJob(p, cy)) return;

			// nothing to do this frame: we are waiting for the body to climb down. It must actually move
			++_stall;
			// 【挨着岩浆的格挖不了,又没地方浇水】:等一秒还是没事干,就看那片岩浆有多少,少的挖开马上浇(见 ExposeLava)
			// 每 LavaExposeAfter 帧试一次(以前只在第 60 帧试一次;不成的原因写进 _lavaBlockedWhy,下一帧 NoteLavaBlocked 又把它冲掉,
			// 卡住时 reason 里看不到为什么没挖开,11-15 测试 1224 行)
			if (_stall % LavaExposeAfter == 0 && _lavaBlocked is { } lb)
			{
				if (ExposeLava(p, cy, lb.X, lb.Y)) { _stall = 0; _exposeWhy = ""; return; }
				_exposeWhy = _lavaBlockedWhy;
			}
			if (_stall >= StallLimit)
			{
				Reason = onRope ? $"climb_stalled_at_{cy}" : $"not_on_rope_at_{cy}";
				string why = _hangWhy;
				if (_lavaBlocked is { } b) why += (why.Length > 0 ? ";" : "") + $"({b.X},{b.Y}) 挨着岩浆不敢挖:{(_exposeWhy.Length > 0 ? _exposeWhy : _lavaBlockedWhy)}";
				if (_quenchWhy.Length > 0) why += (why.Length > 0 ? ";" : "") + _quenchWhy;
				if (_lineWhy.Length > 0) why += ";井壁没补:" + _lineWhy;
				if (_sideUnbreak.Length > 0) why += ";" + _sideUnbreak;
				if (why.Length > 0) Reason += ":" + why;
				Finish("stuck");
			}
		}

		// Down only while there is rope well below the feet; near the end hang still; off the rope and falling, grab.
		// 这一帧 Steer 为什么让人挂着不动。卡住(climb_stalled)时写进 reason:
		// 11-05 直播 1579/1586/1587 行连着卡了五次,日志只有一句 climb_stalled,看不出是在等水、等岩浆还是等补墙
		private static string _hangWhy = "";

		private static void Steer(Player p, int cy, bool onRope)
		{
			_hangWhy = "";
			if (_ropeBottom < 0 || _ph == Ph.Extend) return;   // 还在往下接绳:人站着别动
			// 【台子是平台时绝不按 Down】(11-17):按着 Down 落到平台上会穿过去,下面就是岩浆。
			// 台子搭好、人到了绳尾附近:挂在绳上就按跳松手,掉一两行落到台子上站住;离了绳什么都不按
			// 【离了绳就别再按 Down 抓回去】:以前只管离台子 3 行内,松手一跳超出 3 行,往下掉时下面那条"掉了就按 Down 抓绳"
			// 又抓回去、滑下来、再松手,11-17 测试在 1633 来回 27 秒
			// 【OnRope 是按格子算的,跳起来半空里也算"在绳上"】:不能拿它判松没松手。最后 8 行里一律不按 Down:
			// 挂稳了(vy=0)就按跳松手,还在动(往上弹/往下落)什么都不按,落到台子上就站住了(11-17 1633/1634 来回 55 秒)
			if (_landingPlatform && _landingBuilt && cy >= _goalRow - 8)
			{
				if (p.velocity.Y == 0f && onRope && _ph != Ph.Swing && !StandingOnSolid(p, cy)) { p.controlJump = true; _hangWhy = "松手落到石平台上"; }
				else _hangWhy = "松手了,落到石平台上";
				return;
			}
			// 【挥着的时候不滑】。1030 第八轮:站在井口开挖 (2088,243),Steer 照按 Down,人滑下去 25 格,
			// 这一镐 out_of_reach(挥了 0 下)→ 一次失败就停 → 人挂在半截绳上。挥的时候只管"掉了就抓"
			if (_ph == Ph.Swing)
			{
				if (!onRope && p.velocity.Y > 0f) p.controlDown = true;
				return;
			}
			if (onRope)
			{
				// 【不往水里下】(11-05):身上泡着水就顺着绳往上爬到出水;脚下一两行有水就挂着别动,
				// 等 Drain 开口子把水放走。1105 地狱直通车 723 行挖穿一小片水,水跟着往下流,
				// 人一直在水里挖,憋气用完被缺氧救援全停
				// 带缓冲:一沾水就往上爬,爬到脚下第一行没水才停,停住了 Drain 才轮得到(只在站定时挖放)。
				// 不带缓冲时人在水面一沾一离上下晃,一直没停住(1105 (4245,747) 晃了 300 帧判 climb_stalled)
				bool smallWater = SmallWaterOnly(cy);
				// 沾了岩浆:什么都别管,往上爬
				if (p.lavaWet) { p.controlUp = true; return; }
				// 上去找水:够得着有水就停下来舀(NextJob 站定才动手),没有就接着往上爬
				if (_refill) { if (!SteerRefill(p, cy)) return; }
				if (p.wet && !p.lavaWet && !smallWater && !_dive) _climbOut = true;
				if (_climbOut)
				{
					if ((p.wet || WaterBelow(cy, 1)) && !smallWater) { p.controlUp = true; return; }
					_climbOut = false;
				}
				// 脚下一两行有水,或者正在开排水口/等水流走:挂着别动。口子是按现在的位置量的手长,人一挪就够不着了
				if (_drainBusy) { _hangWhy = "在开排水口/等水流走"; return; }
				if (WaterBelow(cy, 2) && !smallWater && !_dive) { _hangWhy = "脚下两行有水,等排水"; return; }
				// 能流过来的岩浆到了脚下一行以内(身子旁边的也算):往上爬;3 行以内:挂着别往下,等 Quench 浇成黑曜石
				if (LavaAtBody(cy)) { p.controlUp = true; _hangWhy = "岩浆贴着身子,往上躲"; return; }
				// 挂在岩浆顶上方 2 行(以前 3 行):镐和桶只够到脚下 2 行,隔 3 行时岩浆里有东西要先敲、要挖开藏岩浆的格都够不着,
				// 11-15 测试 1235 行卡住。贴着身子(脚下一行)的仍由上面 LavaAtBody 往上躲
				if (LavaBelow(cy, 2)) { _hangWhy = "脚下 2 行内有岩浆,等浇成黑曜石"; return; }
				// 【井壁补好了再往下】:下面两行的井壁还空着(穿大洞时),先挂住等 LineWalls 补。以前一口气滑过整个洞,
				// 洞里一格墙没补,到洞底再补四周全空、没地方靠,全报 no_anchor(1105 1915~1919)。从上往下一格挨一格补就靠得住
				// 11-24 鱼文第 4 条:井通进大洞,那里的井壁格没有东西可依附/够不着((3206,1438) 跳过过、(3202,1446) 够不着),
				// 人在这儿一直挂着等补墙 → climb_stalled_at_1440,整口井停了。
				// 最多等 LineWalls 补 LiningWaitMax 帧,补不上的跳过接着往下(收工时报出来)
				if (LiningPending(cy))
				{
					if (++_liningWait < LiningWaitMax) { _hangWhy = "脚下两行的井壁还没补"; return; }
					int n = SkipPendingLining(cy);
					_liningWait = 0;
					DiagLog.Write($"[ropedown] 脚下两行的井壁等了 {LiningWaitMax / 60} 秒补不上({_lineWhy.Trim()}),跳过 {n} 格接着往下");
				}
				else _liningWait = 0;
				// 台子还没搭好:在井底上面挂住,别滑到绳尾松了手掉进地狱。
				// 挂在目标行上面一行(以前是上面两行):台子在目标行下面一行,离脚 2 行才稳稳够得着。
				// 1105 直播 (3332,1620):人挂在 1617~1618,台子那一行 1621 离脚 3~4 行,按手长算正好在边上,
				// 11 格全判够不着、被永久跳过,报"实心 0/11 格,搭好了",人从绳尾掉进地狱
				if (BuildLanding && !_landingBuilt && _ropeBottom >= _goalRow && cy >= _goalRow - 1) { _hangWhy = "等井底台子搭好"; return; }
				// 绳已经到目标行、或者绳尾下面就是地/岩石(接不下去了):一路爬到底;否则离绳尾留两格,边挂着边接着铺
				bool ropeDone = _ropeBottom >= _goalRow || ChainEndsOnGround();
				if (cy < _goalRow && (ropeDone || _ropeBottom - cy >= 2)) p.controlDown = true;
			}
			// 离了绳在往下掉:按 Down 抓(按 Down 落到绳上同样能抓住)。【绝不按 Up】:
			// 以前这里按 Up,OnRope 只看中心那一列,下滑时中心一偏就判"不在绳上"→按 Up 往上爬一下→又在绳上→按 Down,
			// 上下来回抽,49 格滑了 800 帧(1030_024639)
			else if (p.velocity.Y > 0f)
				p.controlDown = true;
			// 站在井口平台上、平台正下方已经挂着绳:按 Down 穿过平台,按着 Down 落到绳上就是抓住往下爬。
			// 以前只在"已经在绳上"时才按 Down,人站在平台上一直等,判 not_on_rope(1030 第六轮:243 停住,绳在 245~246)。
			// 绳要先挂够几根再穿,不然一落就到绳尾。FallGuard 把"平台正下方是绳"算安全,不会撤这个 Down
			// 穿平台的时机:绳已经接到底(到目标行/下面是地/绳用完),或者原版不接、逐格放也已经有 5 根以上
			// 【绳没接到底绝不穿】。以前"原版不接、逐格放也有 5 根"就穿下去,下滑比放绳快,滑出绳尾掉 40 格
			// (1030_041956:5 根绳、252→292)。接不下去就停在平台上,交上层判失败,不赌
			else if (p.velocity.Y == 0f && cy < _goalRow && IsPlatform(_col, cy + 1) && IsRope(_col, cy + 2)
					 && (_ropeBottom >= _goalRow || ChainEndsOnGround() || _placed >= _want))
			{
				p.controlDown = true;
				RopeEntryTrace.Intent(p, _col, cy + 1);
				if (!_dropLogged) { _dropLogged = true; DiagLog.Write($"[ropedown] 穿平台上绳 col={_col} 平台行={cy + 1} 绳到 {_ropeBottom}"); }
			}
		}

		private static bool _dropLogged;

		private static void TrackFall(Player p, int cy, bool onRope)
		{
			if (p.velocity.Y > 0f && !onRope)
			{
				if (_fallFrom == int.MinValue) _fallFrom = cy;
			}
			else if (_fallFrom != int.MinValue)
			{
				int d = cy - _fallFrom;
				if (d > _maxDrop) _maxDrop = d;
				if (d > 3) DiagLog.Write($"[ropedown] 掉了 {d} 格 ({_fallFrom}→{cy}) 没抓住绳");
				_fallFrom = int.MinValue;
			}
		}

		// one job per call, in priority order. Returns true if a swing was issued.
		private static bool NextJob(Player p, int cy)
		{
			// 1. Alignment already proved the body is centered on the FIXED requested column.
			if (_ropeBottom < 0)
			{
				if (IsRope(_col, cy)) { _ropeBottom = cy; return false; }
				// 自己那格就是平台(井里上回留下的台子;11-12 联机测:991 行横着一排平台,人站在上面续挖,
				// 往平台格里放绳报 occupied 停了):平台本身就是绳链的一节,下面接着往下数
				if (IsPlatform(_col, cy)) { _ropeBottom = cy; return false; }
				// 站在盖着井口的平台上:脚下就是空井,自己那格没有实地托着。把平台当成绳链的一节,
				// 绳从平台底下挂下去(平台是绳的锚)。人按 Down 穿过平台、正好落在绳上抓住
				if (IsPlatform(_col, cy + 1)) { _ropeBottom = cy; return false; }
				if (!Reach.CanPlace(p, _col, cy)) { Reason = $"own_cell_out_of_reach({_col},{cy})"; Finish("blocked"); return true; }
				return Swing(Job.PlaceRope, _col, cy, RopeSlot(p));
			}

			// 0. 正在用桶(倒水/舀水):按住直到桶的数目变了
			if (_bucket != null) return TickBucket(p);

			// 0.5 绳到了目标行、人到了井底附近:先搭落脚台
			if (BuildLanding && !_landingBuilt && _ropeBottom >= _goalRow && cy >= _goalRow - 3 && LandingStep(p)) return true;

			// 1.4 防水层:井两侧外面那一列补成实心(见 LineWalls)。排在排水前面:先把漏水的洞封上,再放井里剩下的水
			if (LineWalls(p, cy)) return true;

			// 1.5 井里有水:往旁边开排水口(通到附近的洞,或者挖个集水坑),等水流走再往下。见 Drain
			// 1.45 井里有岩浆:水桶浇成黑曜石(见 Quench)
			if (Quench(p, cy)) return true;

			if (Drain(p, cy)) return true;

			// 1.6 每往下 TorchEvery 行在井侧边插一个火把(挖井占着手,自动插火把这时不动手,1105 整条井黑着)
			if (PlaceTorch(p, cy)) return true;

			// 1.9 路过的断口顺手补上(见下面"断口"):够得着、格子空着就放一根
			foreach (int gy in _gaps)
				if (!IsRope(_col, gy) && !IsPlatform(_col, gy) && !Occupied(_col, gy) && !Solid(_col, gy) && Reach.CanPlace(p, _col, gy))
					return Swing(Job.PlaceRope, _col, gy, RopeSlot(p));

			// 2. extend the rope downward
			int r = _ropeBottom + 1;
			// 【断口】(11-12 联机测直通车:3332 列 297 行断了一格,下面 298~599 都是绳)。以前数到 296 就当绳底,要在 297 接绳,
			// 人够不着往下爬、穿过断口掉到下面那段上,再回头够 297 爬不上去,climb_stalled。
			// 空着的 1~2 格、下面接着是绳:当成连着的继续往下数,断口记下来,人路过够得着时补(上面 1.9)
			// 【平台不算断口】(11-12:948、991 行横着上回的井底台子,被当成断口记下来,路过补断口往平台格里放绳 occupied,整个停了)。
			// 平台本来就是绳链的一节,交给下面"平台:绳穿不过去也不用穿"那一条
			if (r <= _goalRow && !IsRope(_col, r) && !IsPlatform(_col, r) && !Solid(_col, r) && !Occupied(_col, r))
				for (int k = 1; k <= MaxGap; k++)
					if (IsRope(_col, r + k))
					{
						for (int g = r; g < r + k; g++) _gaps.Add(g);
						DiagLog.Write($"[ropedown] 绳在 ({_col},{r}..{r + k - 1}) 断了 {k} 格,下面接着是绳:接着往下数,路过补上");
						_ropeBottom = r + k;
						return false;
					}
			if (r <= _goalRow && _placed < _want)
			{
				// 岩浆格不接绳(绳碰岩浆就烧),交给 Quench 浇成黑曜石;身上没水才停
				if (LavaCell(_col, r) && WaterSlot(p) < 0 && EmptyBuckets(p) == 0) { NoWater(p, _col, r, "lava_at"); return true; }
			}
			// 岩浆格整段跳过(以前只跳过了下一句,接着点绳往岩浆里接,"接绳停:下面是岩浆"来回 11794 次)
			if (r <= _goalRow && _placed < _want && !LavaCell(_col, r))
			{
				if (IsRope(_col, r)) { _ropeBottom = r; if (_ropeTop < 0) _ropeTop = r; return false; }
				// 【联机:下面那段地图还没加载就别接绳】(11-15 联机测试:续挖时客户端只看得到绳到 749,再往下那片服务器还没发过来,
				// 看着是空气。一口气往下接绳在空白里连点 45 秒、扣了 552 根绳,真绳早到 1000 了,下面是没挖的石头)。
				// 先什么都不做,顺着已有的绳往下爬,爬近了地图来了再判断这一格
				if (Unloaded(_col, r)) return false;
				// 平台:绳穿不过去也不用穿,它本身就是下一根绳的锚,人按 Down 穿过它
				if (IsPlatform(_col, r)) { _ropeBottom = r; return false; }
				// 【挖不动的东西挡在绳那一列:挥之前就认出来】(12-01 克 K4:6097 列 1124 行是恶魔祭坛,拿镐挥 6 下只报
				// no_progress/tool_weak,不知道是祭坛、该换列)。祭坛/暗影珠/蜥蜴祭坛、镐力不够的实心块:直接报 unbreakable + 建议换哪列
				if ((Occupied(_col, r) || Solid(_col, r)) && Unbreakable(p, _col, r, out string ubCode, out string ubWhat))
				{
					ReportUnbreakable(p, cy, _col, r, ubCode, ubWhat);
					return true;
				}
				// 火把/藤蔓/草这种【不实心但占着格】的:原版不往有东西的格里接绳,一口气接绳会在这儿停住。
				// 够得着就先挖掉(1030_041956 绳接到 249 停了 40 帧,多半就是这个)
				if (Occupied(_col, r))
				{
					// 树干挡在绳那一列:镐砍不动树,换斧头(11-05 主播:有树挡路可以砍掉)。两边的树不实心,人穿得过去,不用管
					if (IsTree(_col, r))
					{
						int axe = AxeSlot(p);
						if (axe >= 0 && Reach.CanMineWith(p, _col, r, p.inventory[axe])) return Swing(Job.MineRope, _col, r, axe);
					}
					else if (CanMineWithPick(p, _col, r)) return Swing(Job.MineRope, _col, r, ClearWay.PickSlot(p));
					// 够不着:不在这儿结束这一帧,往下接着挖两侧,人下去了自然够得着。
					// 1105 907 行:绳接到 913 进了水坑,914 那格有东西够不着,这里每帧 return false,两侧一格不挖,人卡 300 帧判 climb_stalled
				}
				else if (Solid(_col, r))
				{
					// 岩石只能人到跟前挖,挖完再接
					if (r - cy <= Ahead && CanMineWithPick(p, _col, r))
					{
						if (!LavaRisk(_col, r)) return Swing(Job.MineRope, _col, r, ClearWay.PickSlot(p));
						NoteLavaBlocked(_col, r);
					}
				}
				else
				{
					// 草/花占着的格:原版"接到最下端"不往有 tile 的格里接,够得着就直接放(放的时候原版会割掉它)
					if (CutOnGround(_col, r) || (InBounds(_col, r) && Main.tile[_col, r].HasTile))
					{
						if (Reach.CanPlace(p, _col, r)) return Swing(Job.PlaceRope, _col, r, RopeSlot(p));
						// 够不着同上:往下挖两侧
					}
					else
					{
					// 空气:够得着就直接放;够不着而上面已经有绳,就点那根绳让原版接到最下端,一口气接到底
					int aim = _noExtend || _ropeTop < 0 ? -1 : ReachableRope(p);
					if (aim >= 0) { BeginExtend(aim); return true; }
					if (Reach.CanPlace(p, _col, r)) return Swing(Job.PlaceRope, _col, r, RopeSlot(p));
					}
				}
			}

			// 3. clear both neighbour columns for the rows the body will pass (head row down to the rope bottom)
			// 11-24 帮挖跑的也是这一套(HellAssist):两个人在同一口井里,帮手从下往上、先右后左,和挖井的人错开,不总挖同一格
			int lo = System.Math.Min(_ropeBottom, _goalRow);
			bool helper = Hellevator.Helper && Hellevator.IsRunning;
			int[] sides = helper ? new[] { _col + 1, _col - 1 } : new[] { _col - 1, _col + 1 };
			for (int i = 0, n = lo - (cy - 2); i <= n; i++)
				foreach (int sx in sides)
				{
					int y = helper ? lo - i : cy - 2 + i;
					if (!Solid(sx, y) || _skipSide.Contains((sx, y))) continue;
					// 还站着(没上绳)时不挖脚下那一行及以下:那是人站着的地/井沿。1030_041956 挖了 (2085,243),
					// 人脚下一空就掉了。上了绳再清下面的
					if (y > cy && !OnRope(p)) continue;
					if (LavaRisk(sx, y)) { NoteLavaBlocked(sx, y); continue; }   // 挖开会把岩浆放进来:等 Quench 浇成黑曜石
					// 12-02 克 K4:侧边挖不动(祭坛三格宽会压到侧列、镐力不够的砖):不挥,跳过并记下,卡住时写进原因
					if (Unbreakable(p, sx, y, out string sbCode, out string sbWhat))
					{
						_skipSide.Add((sx, y));
						_sideUnbreak = $"侧边 {sbCode}:{sbWhat}";
						DiagLog.Write($"[ropedown] 侧边 ({sx},{y}) 挖不动,跳过:{sbWhat}");
						continue;
					}
					if (CanMineWithPick(p, sx, y)) return Swing(Job.MineSide, sx, y, ClearWay.PickSlot(p));
				}
			return false;
		}

		// ===== 挖不动的格(12-02 克 K4)=====
		// 祭坛(26)/暗影珠·猩红之心(31)/蜥蜴祭坛(237) 不是实心块,以前走"占着格"那条拿镐挥 6 下报 tool_weak;
		// 神庙砖这类实心块镐力不够也只报 tool_weak。挥之前按地图判:是这些就直接报,不挥
		private static string _sideUnbreak = "";

		private static bool Unbreakable(Player p, int x, int y, out string code, out string what)
		{
			code = what = "";
			if (!InBounds(x, y) || !Main.tile[x, y].HasTile) return false;
			int type = Main.tile[x, y].TileType;
			int slot = ClearWay.PickSlot(p);
			int pick = slot >= 0 ? p.inventory[slot].pick : 0;
			if (type == Terraria.ID.TileID.DemonAltar)
				what = $"({x},{y}) 是恶魔祭坛/猩红祭坛" + (Main.hardMode ? ",镐挖不掉(困难模式只能用锤子砸,砸了会生新矿、刷怪)" : ",肉山前什么工具都打不掉");
			else if (type == Terraria.ID.TileID.ShadowOrbs)
				what = $"({x},{y}) 是暗影珠/猩红之心,镐挖不掉(锤子才砸得碎,砸碎会招陨石/哥布林、砸满 3 个召唤世界吞噬怪/克苏鲁之脑,挖井别碰)";
			else if (type == Terraria.ID.TileID.LihzahrdAltar)
				what = $"({x},{y}) 是丛林蜥蜴祭坛,打不掉";
			else if (Main.tileSolid[type] && !Main.tileSolidTop[type] && pick > 0 && DigTable.PickTooWeak(x, y, pick))
				what = PickNeed.Explain(p, x, y);
			else return false;
			code = $"unbreakable_{type}_at_{x},{y}";
			return true;
		}

		// 旁边哪一列整条井(左中右 3 列、从人这一行到下面 12 行)都挖得动。找不到返回 -1
		private static int SuggestCol(Player p, int fromRow, int r)
		{
			for (int d = 2; d <= 20; d++)
				foreach (int c in new[] { _col - d, _col + d })
				{
					bool ok = c > 2 && c < Main.maxTilesX - 3;
					for (int x = c - 1; x <= c + 1 && ok; x++)
						for (int y = fromRow - 2; y <= r + 12 && ok; y++)
							if (Unbreakable(p, x, y, out _, out _)) ok = false;
					if (ok) return c;
				}
			return -1;
		}

		private static void ReportUnbreakable(Player p, int cy, int x, int y, string code, string what)
		{
			int sc = SuggestCol(p, cy, y);
			string tip = sc < 0 ? "左右 20 列内没找到整条挖得动的列,换个地方另开一口"
				: $"建议换到 {sc} 列(那一列井的 3 列从 {cy - 2} 到 {y + 12} 行都挖得动):横着挖过去站稳,发 /hellevator {{\"col\":{sc}}} 从脚下续挖";
			Reason = $"{code}:挡路的不是镐力问题能挥开的 —— {what}。这一列往下挖不过去;{tip}";
			DiagLog.Write($"[ropedown] 绳那一列 ({x},{y}) 挖不动,停:{what};{tip}");
			Finish("blocked");
		}

		// 挖格按镐子的手长算。Reach.CanMine 按手上那件算:刚放完绳手上还是绳,绳的 tileBoost 比镐大,判成够得着,
		// 换成镐一挥 out_of_reach,一次失败就整个停(1105 地狱直通车挖到 (4245,491) 停,人还在井口)
		private static bool CanMineWithPick(Player p, int x, int y)
		{
			int slot = ClearWay.PickSlot(p);
			return slot >= 0 && Reach.CanMineWith(p, x, y, p.inventory[slot]);
		}

		private static bool IsTree(int x, int y) =>
			InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileAxe[Main.tile[x, y].TileType];

		// 最好的斧头,在背包里就搬上热键栏
		private static int AxeSlot(Player p)
		{
			int slot = SiteWork.AxeSlot(p);
			return slot < 10 ? slot : PlaceAction.HomeSlot(slot);
		}

		// 联机客户端:这一格所在那段地图服务器还没发过来(看到的空气/没绳都不算数)
		private static bool Unloaded(int x, int y) =>
			Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient && InBounds(x, y) && !Main.sectionManager.TileLoaded(x, y);

		// 这条绳从 _ropeBottom 往下数,原版已经接上去的都算(接绳是一次长一根,可能一帧内看见好几根)
		private static int ChainBottom()
		{
			int y = _ropeBottom;
			while (IsRope(_col, y + 1)) y++;
			return y;
		}

		// 绳尾下面就是地(实心/平台):接不下去了,该爬下去了
		private static bool ChainEndsOnGround() => _ropeTop >= 0 && (Solid(_col, _ropeBottom + 1) || CutOnGround(_col, _ropeBottom + 1));

		// 够得着的绳里最低的那根(点它,原版把新绳接在整条绳的最下端)
		private static int ReachableRope(Player p)
		{
			for (int y = _ropeBottom; y >= _ropeTop && y >= 0; y--)
				if (IsRope(_col, y) && Reach.CanPlace(p, _col, y)) return y;
			return -1;
		}

		private static void BeginExtend(int aim)
		{
			_extendAim = aim; _extendStall = 0;
			_ph = Ph.Extend;
			DiagLog.Write($"[ropedown] 一口气往下接绳:点 ({_col},{aim}),绳现在到 {_ropeBottom},目标 {_goalRow}");
		}

		// 站在原地一直点上面那根绳。每多一根就是原版接到了最下端;接到地/目标行/绳用完就停。
		// 点了 ExtendStallLimit 帧一根没长 = 原版不接,记下来退回逐格放(不算失败)
		private static void TickExtend(Player p)
		{
			int nb = ChainBottom();
			if (nb > _ropeBottom) { _placed += nb - _ropeBottom; _ropeBottom = nb; _extendStall = 0; }
			RopeSlot(p);
			var held = _ropeSlot >= 0 ? p.inventory[_ropeSlot] : null;
			bool outOfRope = held == null || held.IsAir || held.stack <= 0 || !Main.tileRope[System.Math.Max(0, held.createTile)];
			string stop = _ropeBottom >= _goalRow ? "到目标行"
				: Unloaded(_col, _ropeBottom + 1) ? "下面那段地图还没从服务器加载过来,先爬下去看"
				: Solid(_col, _ropeBottom + 1) ? "下面是地/岩石"
				: CutOnGround(_col, _ropeBottom + 1) ? "下面是长在地上的草/花,当洞底"
				: InBounds(_col, _ropeBottom + 1) && Predicates.IsLava(_col, _ropeBottom + 1) ? "下面是岩浆"
				: Occupied(_col, _ropeBottom + 1) ? $"下面那格有东西挡着(tile {Main.tile[_col, _ropeBottom + 1].TileType}),先挖"
				: _placed >= _want ? "放够了" : outOfRope ? "绳用完了" : null;
			if (stop != null)
			{
				DiagLog.Write($"[ropedown] 接绳停:{stop} 绳到 {_ropeBottom} 共 {_placed} 根");
				_ph = Ph.Work; return;
			}
			if (p.velocity.Y != 0f) return;   // 站定才点
			if (!Reach.CanPlace(p, _col, _extendAim))
			{
				int a = ReachableRope(p);
				if (a < 0) { _ph = Ph.Work; return; }
				_extendAim = a;
			}
			if (++_extendStall > ExtendStallLimit)
			{
				_noExtend = true;
				DiagLog.Write($"[ropedown] 点了 {ExtendStallLimit} 帧绳没变长,原版不接这种接法,改成逐格放 绳到 {_ropeBottom}");
				_ph = Ph.Work; return;
			}
			Cursor.AimTile(_col, _extendAim);
			p.selectedItem = _ropeSlot;
			if (p.itemTime == 0) p.controlUseItem = true;
		}

		// 【热键栏里的绳被挤掉】:火把、土、桶都往热键栏搬,搬的时候可能把绳挤回背包,_ropeSlot 那格就成了别的东西
		// (接绳时拿着火把点,"绳用完了"停掉)。每次用绳前看一眼那格还是不是绳,不是就重新搬上来
		private static int RopeSlot(Player p)
		{
			var it = _ropeSlot >= 0 && _ropeSlot < p.inventory.Length ? p.inventory[_ropeSlot] : null;
			bool rope = it != null && !it.IsAir && it.stack > 0 && it.createTile >= 0 && Main.tileRope[it.createTile];
			if (!rope)
			{
				int again = PlaceAction.HomeInHotbar(_item);
				if (again < 0) return -1;   // 身上没绳了:Swing 报 no_rope_left
				if (again != _ropeSlot) DiagLog.Write($"[ropedown] 热键栏第 {_ropeSlot} 格的绳被挤掉了,重新搬到第 {again} 格");
				_ropeSlot = again;
			}
			return _ropeSlot;
		}

		private static bool Swing(Job job, int x, int y, int slot)
		{
			if (slot < 0) { Reason = job == Job.PlaceRope ? "no_rope_left" : "no_pickaxe"; Finish(job == Job.PlaceRope ? "no_item" : "blocked"); return true; }
			_job = job; _jobX = x; _jobY = y;
			ItemUseCoordinator.Start(new ItemUseRequest
			{ TargetWx = x, TargetWy = y, Slot = slot, DurationTicks = job == Job.Pour ? 8 : 0, Strict = job is Job.MineRope or Job.MineSide or Job.Drain or Job.QuenchMine or Job.ClearWall });   // 精确模式只给挖:插火把是往空格里放,精确模式会报 target_gone
			_ph = Ph.Swing;
			return true;
		}

		// THE MAP IS THE VERDICT, whatever the coordinator concluded
		private static void ReadSwing()
		{
			// 绳那一列要【整格清空】(火把/藤蔓也得没了才接得上绳);两侧只要不实心就行
			// 火把:插没插上都接着干,不算失败
			if (_job == Job.PlaceTorch)
			{
				if (!(Main.tile[_jobX, _jobY].HasTile && Main.tile[_jobX, _jobY].TileType == Terraria.ID.TileID.Torches))
					DiagLog.Write($"[ropedown] 火把 ({_jobX},{_jobY}) 没插上({ItemUseCoordinator.Outcome}/{ItemUseCoordinator.Reason})");
				return;
			}
			// 排水口:挖空了就下一格;挖不动/够不着这个口子就不要了,换别的(Drain 下一帧重新找)
			// 补墙:没补上(没地方靠/放不进)就跳过这格,不算失败
			// 清井壁那一列的钟乳石/罐子:挖掉了下一帧补土;挖不动就跳过
			if (_job == Job.ClearWall)
			{
				if (!Main.tile[_jobX, _jobY].HasTile) { _swings.Remove((_jobX, _jobY)); return; }
				_swings.TryGetValue((_jobX, _jobY), out int cw);
				_swings[(_jobX, _jobY)] = ++cw;
				if (cw >= MineSwings) { _skipLine.Add((_jobX, _jobY)); DiagLog.Write($"[ropedown] 井壁 ({_jobX},{_jobY}) 上的东西挖不掉,跳过"); }
				return;
			}
			if (_job == Job.QuenchMine)
			{
				if (!Main.tile[_jobX, _jobY].HasTile) { _swings.Remove((_jobX, _jobY)); return; }
				_swings.TryGetValue((_jobX, _jobY), out int qn);
				_swings[(_jobX, _jobY)] = ++qn;
				string qo = ItemUseCoordinator.Outcome, qw = ItemUseCoordinator.Reason ?? "";
				if (qn >= MineSwings || qo == "no_progress" && qw == "blocked")
				{
					_skipPour.Add((_jobX, _jobY - 1)); _skipBreak.Add((_jobX, _jobY));
					DiagLog.Write($"[ropedown] 岩浆里的 ({_jobX},{_jobY}) 敲不掉({qo}/{qw}),跳过");
				}
				return;
			}
			if (_job == Job.LineWall)
			{
				if (!Solid(_jobX, _jobY))
				{
					// 台子那一行:没放上的格再试几次(旁边那格刚搭上,这格下一次就有地方靠了)
					if (BuildLanding && _jobY == _goalRow + 1)
					{
						_landingTries.TryGetValue((_jobX, _jobY), out int lt);
						_landingTries[(_jobX, _jobY)] = ++lt;
						DiagLog.Write($"[ropedown] 台子 ({_jobX},{_jobY}) 没放上({ItemUseCoordinator.Outcome}/{ItemUseCoordinator.Reason}),第 {lt}/{LandingTriesMax} 次");
						if (lt >= LandingTriesMax) _skipLine.Add((_jobX, _jobY));
						return;
					}
					_skipLine.Add((_jobX, _jobY));
					DiagLog.Write($"[ropedown] 井壁 ({_jobX},{_jobY}) 没补上({ItemUseCoordinator.Outcome}/{ItemUseCoordinator.Reason}),跳过");
				}
				return;
			}
			if (_job == Job.Drain)
			{
				if (!Solid(_jobX, _jobY)) { _swings.Remove((_jobX, _jobY)); return; }
				string oc = ItemUseCoordinator.Outcome, wy = ItemUseCoordinator.Reason ?? "";
				_swings.TryGetValue((_jobX, _jobY), out int n);
				_swings[(_jobX, _jobY)] = ++n;
				if (oc == "no_swing" || oc == "out_of_reach" || wy == "out_of_reach" || n >= MineSwings)
					AbandonDrain($"({_jobX},{_jobY}) 挖不了({oc}/{wy})");
				return;
			}
			bool ok = _job == Job.PlaceRope ? IsRope(_jobX, _jobY)
				: _job == Job.MineRope ? !Solid(_jobX, _jobY) && !Occupied(_jobX, _jobY)
				: !Solid(_jobX, _jobY);
			if (ok)
			{
				_fails = 0; _swings.Remove((_jobX, _jobY));
				if (_job == Job.MineRope) _reachRetries = 0;
				// 补断口那一根在绳底上面:绳底不往回拉(不然要从断口重新一格格往下数)
				if (_job == Job.PlaceRope) { _placed++; if (_jobY > _ropeBottom) _ropeBottom = _jobY; if (_ropeTop < 0) _ropeTop = _jobY; if (_gaps.Remove(_jobY)) DiagLog.Write($"[ropedown] 补上断口 ({_jobX},{_jobY})"); }
				return;
			}
			// 【挖一下没挖穿 ≠ 失败】。草块第一镐只把草刮掉变成土(1030 实测 MineSide(2088,243) 报 removed,格子还是实心),
			// 硬方块也要好几镐。挖格子只在真失败(够不着/没挥出去)或同一格挥满 MineSwings 下还在时才停;放绳仍是一次失败就停
			string o = ItemUseCoordinator.Outcome, why = ItemUseCoordinator.Reason ?? "";
			bool mining = _job != Job.PlaceRope;
			bool hardFail = o == "no_swing" || why == "out_of_reach" || o == "out_of_reach";
			int swings = 0;
			// 两侧让位只是"给身子腾地方",不是必须的:挖不动/够不着就记下来跳过,别为它把整根绳停掉。
			// 真挡着身子的话,爬的时候会卡住,由爬绳的停滞计时去判
			if (_job == Job.MineSide)
			{
				_swings.TryGetValue((_jobX, _jobY), out swings);
				_swings[(_jobX, _jobY)] = ++swings;
				if (hardFail || swings >= MineSwings)
				{
					_skipSide.Add((_jobX, _jobY));
					DiagLog.Write($"[ropedown] 侧边 ({_jobX},{_jobY}) 挖不了({o}/{why}),跳过它接着往下");
				}
				return;
			}
			if (mining && !hardFail)
			{
				// 按格计数:两格交替挥时也会各自数满,不会无限挥下去
				_swings.TryGetValue((_jobX, _jobY), out swings);
				_swings[(_jobX, _jobY)] = ++swings;
				if (swings < MineSwings) return;   // 再挥一下:NextJob 下一帧会再选中它
			}
			// 【挖绳下那格时人被挪开】(1105 直播 (3332,1591):挥的时候打怪的按了跳/上,人从 1586 被挪到 1581,
			// 一次 out_of_reach 就整个停)。够不着不是挖不动:NextJob 只在够得着时才会再选它,人回到位置接着挖。
			// 连着 ReachRetries 次都够不着才停
			if (_job == Job.MineRope && (o == "out_of_reach" || why == "out_of_reach") && ++_reachRetries <= ReachRetries)
			{
				DiagLog.Write($"[ropedown] 挖绳下那格 ({_jobX},{_jobY}) 够不着(人在 {ActExecutor.OriginCy(Main.LocalPlayer)} 行),第 {_reachRetries}/{ReachRetries} 次,回到位置再挖");
				return;
			}
			if (++_fails >= MaxFails)
			{
				Reason = $"{_job}({_jobX},{_jobY}):{o}/{why}{(mining ? $" 挥了{swings}下还是实心" : "")}";
				// 12-02 克 K4:协调器算好的说明(镐力多少、要多少、哪格被什么占着)以前没带上,只剩 tool_weak 一个词
				string det = ItemUseCoordinator.Detail ?? "";
				if (det.Length > 0) Reason += ";" + det;
				else if (mining && InBounds(_jobX, _jobY) && Main.tile[_jobX, _jobY].HasTile) Reason += ";" + PickNeed.Explain(Main.LocalPlayer, _jobX, _jobY);
				Finish("blocked");
			}
		}

		private static readonly System.Collections.Generic.Dictionary<(int, int), int> _swings = new();
		private static readonly System.Collections.Generic.HashSet<(int, int)> _skipSide = new();
		private const int MineSwings = 6;
		private static int _reachRetries;
		private const int ReachRetries = 5;

		private static void Finish(string outcome)
		{
			var p = Main.LocalPlayer;
			// 【不把人扔在半截绳上】。没成功又还挂在绳上:先下到绳底(绳底踩着地)或爬回井口平台,站稳了再收工。
			// 1030 第八轮:停在 268 挂着,后面的导航从绳上出发,一跳就松手了
			// 地狱直通车(HangOnStop):停了就原地挂在绳上,续挖从绳上接着来。1105 碰到岩浆停,顺着绳往井口爬了 600 帧、上去 235 行
			if (outcome != "done" && _ph != Ph.Exit && !HangOnStop && p != null && p.active && !p.dead && OnRope(p))
			{
				_exitOutcome = outcome; _exitFrames = 0;
				_exitDown = ChainEndsOnGround();
				_ph = Ph.Exit;
				ItemUseCoordinator.Stop();
				DiagLog.Write($"[ropedown] {outcome}({Reason}),人还挂在绳上 → 先{(_exitDown ? "滑到绳底" : "爬回井口")}站稳再收工");
				return;
			}
			FinishNow(outcome);
		}

		private static void FinishNow(string outcome)
		{
			var p = Main.LocalPlayer;
			RopeEntryTrace.End(p, outcome, Reason);
			HangOnStop = false; BuildLanding = false; StopAboveLava = false;
			Outcome = outcome;
			_ph = Ph.Done;
			DiagLog.Write($"[ropedown] {outcome} placed={_placed} bottom={_ropeBottom} at={(p != null ? ActExecutor.OriginCy(p) : -1)} goal={_goalRow} max_drop={_maxDrop} reason={Reason}");
		}

		// 调用方要求停了也别爬走(地狱直通车)。只管下一次收工,收工后自动复位
		public static bool HangOnStop;

		private static string _exitOutcome = "";
		private static int _exitFrames;
		private static bool _exitDown;

		// 下到绳底 / 爬回井口。站在实地或平台上(不在绳上)、速度为 0 才算站稳
		private static void TickExit(Player p, int cy, bool onRope)
		{
			bool standing = p.velocity.Y == 0f && !onRope && Predicates.IsGround(ActExecutor.OriginCx(p), cy + 1);
			bool standingOnRopeEnd = p.velocity.Y == 0f && Solid((int)(p.Center.X / 16f), cy + 1);
			if (standing || standingOnRopeEnd || ++_exitFrames > 600)
			{
				if (_exitFrames > 600) Reason += " (下绳超时,人可能还挂着)";
				FinishNow(_exitOutcome);
				return;
			}
			if (_exitDown) p.controlDown = true; else p.controlUp = true;
		}

		// 单格判断都从这取砖种:出界或没砖 = false
		private static bool BlockKind(int x, int y, out ushort kind)
		{
			kind = 0;
			if (!InBounds(x, y)) return false;
			Tile cell = Main.tile[x, y];
			kind = cell.TileType;
			return cell.HasTile;
		}

		// 挡人的实心块(平台顶面能站但不算)
		private static bool FullBlock(ushort k) => Main.tileSolid[k] && !Main.tileSolidTop[k];

		private static bool Solid(int x, int y) => BlockKind(x, y, out ushort k) && FullBlock(k);

		private static bool IsRope(int x, int y) => BlockKind(x, y, out ushort k) && Main.tileRope[k];

		private static bool IsPlatform(int x, int y) => BlockKind(x, y, out ushort k) && Terraria.ID.TileID.Sets.Platforms[k];

		// 有东西占着却不是绳、平台、实心块:多半是挂件/家具,绳接不下去。
		// 草/花这类 tileCut 不算挡:人能穿过去,放东西时原版会顺手割掉
		private static bool Occupied(int x, int y)
		{
			if (!BlockKind(x, y, out ushort k)) return false;
			bool passThrough = Main.tileRope[k] || Terraria.ID.TileID.Sets.Platforms[k] || Main.tileCut[k];
			return !passThrough && !FullBlock(k);
		}

		// 草/花(tileCut)长在实地上 = 已经到洞底的地面。1030_042614:绳接到 468,(3383,469) 是一棵草、470 是草块,
		// 当时把草当成"有东西挡着"停住了
		private static bool CutOnGround(int x, int y) => BlockKind(x, y, out ushort k) && Main.tileCut[k] && Solid(x, y + 1);

		// 身体压到的每一列 + 绳那一列,脚到头这几行里有绳就算在绳上。只看中心一列会在下滑时一偏就丢
		// 这格有【能淹人的】水:空格(绳、平台这种不实心的也算)、水量不算太薄、不是岩浆(岩浆另有一套直接停)。
		// 实心块里也会存着水(1.4.4 往水里放块水不删,存在块里,挖开原样回来),那种挖开之前碰不到人,不算
		private const int MinWater = 24;
		private static bool Water(int x, int y)
		{
			if (!InBounds(x, y) || Solid(x, y)) return false;
			var t = Main.tile[x, y];
			return t.LiquidAmount >= MinWater && t.LiquidType != Terraria.ID.LiquidID.Lava;
		}

		// 井里能流的水加起来不超过三格:3 格宽的井里最多一行深,淹不到头(头在脚上面两行),不用停下来放水,跟着人往下就是。
		// 1105 752 行绳那一列挖出一个一格的小坑,落进去 255 水,旁边没地方放,整个直通车停了
		// 1105 917~923 行:人站在剩下那一两格水里,身边的水也算进去超过两格,每行都停下挖个小集水坑再等 600 帧
		private const int SmallWater = 3 * 255;
		private static int FreeWaterVolume(int y0, int y1)
		{
			int v = 0;
			for (int y = y0; y <= y1; y++)
				for (int x = _col - 1; x <= _col + 1; x++)
					if (Water(x, y)) v += Main.tile[x, y].LiquidAmount;
			return v;
		}
		private static bool SmallWaterOnly(int cy) => FreeWaterVolume(cy - 2, cy + DrainScan) <= SmallWater;

		// 脚下 1..rows 行、井那三列里有水
		private static bool WaterBelow(int cy, int rows)
		{
			for (int y = cy + 1; y <= cy + rows; y++)
				for (int x = _col - 1; x <= _col + 1; x++)
					if (Water(x, y)) return true;
			return false;
		}

		private static bool _climbOut;   // 沾过水,正往上爬出水面
		private static bool _breathUp;   // 憋上气了,正往上爬换气
		private static bool _lavaUp;     // 沾了岩浆,正往上爬
		private static int _breathFrames;
		private const int BreathFrames = 1200;

		private const int TorchEvery = 12;
		private static int _lastTorchRow;
		private static bool _torchWetLogged;

		// 挂在绳上、离上一个火把够远了:在头那一行的井侧边插一个,贴着井壁(侧边外面那格是实心)。插不了就隔一行再试
		private static bool PlaceTorch(Player p, int cy)
		{
			if (cy - _lastTorchRow < TorchEvery || !OnRope(p)) return false;
			int y = cy - 1;
			// 【井里原来就有火把的不再插】(11-12 主播:"为什么会有这么多的火把"。_lastTorchRow 每趟开工清零,
			// 同一口井下了十来趟,每趟都按 12 行一个再插一遍、位置还错开,井边一两行一个,火把用掉 180 多根)。
			// 绳左右各 2 列、上下 TorchEvery-1 行里已经有火把:当它是上一个,这一行不插
			for (int ty = y - TorchEvery + 1; ty <= y + TorchEvery - 1; ty++)
				for (int tx = _col - 2; tx <= _col + 2; tx++)
					if (InBounds(tx, ty) && Main.tile[tx, ty].HasTile && Terraria.ID.TileID.Sets.Torch[Main.tile[tx, ty].TileType])
					{
						_lastTorchRow = System.Math.Max(_lastTorchRow, System.Math.Min(ty + 1, cy));
						return false;
					}
			var why = new System.Text.StringBuilder();
			foreach (int side in new[] { -1, 1 })
			{
				int x = _col + side;
				if (!InBounds(x, y) || !InBounds(x + side, y)) continue;
				var t = Main.tile[x, y];
				if (t.HasTile) { why.Append($" ({x},{y})有块{t.TileType}"); continue; }
				if (t.LiquidAmount > 0) { why.Append($" ({x},{y})有水"); continue; }
				if (!Solid(x + side, y)) { why.Append($" ({x + side},{y})不是墙"); continue; }
				int slot = TorchSlot(p);
				if (slot < 0) { _lastTorchRow = int.MaxValue / 2; DiagLog.Write("[ropedown] 身上没火把,井里不插了"); return false; }
				if (!Reach.CanPlaceWith(p, x, y, p.inventory[slot])) { why.Append($" ({x},{y})够不着"); continue; }
				_lastTorchRow = cy;
				DiagLog.Write($"[ropedown] 井里插火把 ({x},{y})");
				return Swing(Job.PlaceTorch, x, y, slot);
			}
			// 这一行插不了,下一行再试。全是因为有水的话,水里每一行都插不了,隔 4 行再试、日志只记一次(11-12:有水那段每行刷一条)
			string ws = why.ToString();
			int entries = ws.Split(" (").Length - 1, wet = ws.Split("有水").Length - 1;
			bool wetOnly = wet > 0 && wet == entries;
			_lastTorchRow = cy - TorchEvery + (wetOnly ? 4 : 1);
			if (!wetOnly || !_torchWetLogged) DiagLog.Write($"[ropedown] 火把 {cy} 行插不了:{why}{(wetOnly ? "(水里先不插,出了水再插)" : "")}");
			_torchWetLogged = wetOnly;
			return false;
		}

		private static int TorchSlot(Player p)
		{
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.stack > 0 && it.createTile == Terraria.ID.TileID.Torches) return i < 10 ? i : PlaceAction.HomeSlot(i);
			}
			return -1;
		}
		// ===== 防水层(11-05 主播:井横截面做成 土/石 空 绳 空 土/石)=====
		// 井两侧外面那一列(离绳 2 格)不是实心就补一块土(没土用石头):洞和水坑漏不进井,插火把也总有墙靠。
		// 在挖两侧之前补:外面那格先封上,再挖里面那格,洞里的水就进不来。排水口打穿的那几格不补;井口以上不补
		private static readonly System.Collections.Generic.HashSet<(int, int)> _skipLine = new();

		private static string _lineWhy = "";
		private static bool LineWalls(Player p, int cy)
		{
			_lineWhy = "";
			if (_ropeTop < 0) { _lineWhy = "绳顶未知"; return false; }
			// 补到脚下 3 行(够得着的):岩浆/水在绳下面也先把井壁封上
			int lo = System.Math.Min(System.Math.Max(_ropeBottom, cy + 3), _goalRow);
			int slot = -1;
			for (int y = System.Math.Max(cy - 2, _ropeTop + 1); y <= lo; y++)
				foreach (int x in new[] { _col - 2, _col + 2 })
				{
					if (!InBounds(x, y) || Solid(x, y)) continue;
					if (_skipLine.Contains((x, y))) { _lineWhy += $" ({x},{y})跳过过"; continue; }
					if (IsDrainCell(x, y)) { _lineWhy += $" ({x},{y})排水口"; continue; }
					if (IsLandingDoor(y)) continue;
					var t = Main.tile[x, y];
					// 占着格、又不是一碰就掉的草藤:钟乳石、罐子这种能挖的先挖掉再补(1105 (4243,1589) 泡在岩浆里的钟乳石,
					// 以前直接跳过,井壁没封上,旁边的岩浆一直挨着井);箱子这种装东西的不动
					if (t.HasTile && !Main.tileCut[t.TileType])
					{
						// 不先问 DigTable.MineableWith:它对钟乳石这种不实心的算出 0 伤害,(4243,1589) 被悄悄跳过,井卡死。
						// 直接挖,真挖不动协调器会报 no_progress,挥满 MineSwings 下跳过
						bool container = Main.tileContainer[t.TileType] || Terraria.ID.TileID.Sets.BasicChest[t.TileType];
						if (!container && CanMineWithPick(p, x, y)) return Swing(Job.ClearWall, x, y, ClearWay.PickSlot(p));
						if (container) { _skipLine.Add((x, y)); DiagLog.Write($"[ropedown] 井壁 ({x},{y}) 是装东西的(tile {t.TileType}),不动它,跳过"); }
						continue;
					}
					if (slot < 0) { slot = WallSlot(p); if (slot < 0) { _lineWhy = "身上没土没石头"; return false; } }
					if (!Reach.CanPlaceWith(p, x, y, p.inventory[slot])) { _lineWhy += $" ({x},{y})够不着"; continue; }
					return Swing(Job.LineWall, x, y, slot);
				}
			return false;
		}

		// ===== 井底落脚台(11-05 主播:到了底部还得搭一个平台,不然悬空着没法扩展和探索)=====
		// 绳到了目标行:在目标行下面一行搭一排实心块(石头优先,地狱边上不用木平台,平台碰岩浆就烧),绳左右各 LandingHalf 格。
		// 先搭井壁正下方那两格(挂在井壁上),再往里补井那三列、往外一格挨一格接出去;挡着的(多出来的绳、草)先挖掉。
		// 搭好之前人挂在绳尾不松手,搭好了顺着绳下到台子上站住,才算到
		public static bool BuildLanding;   // 地狱直通车开工时置上,收工复位
		private const int LandingHalf = 5;
		private static bool _landingBuilt;

		// ===== 停在岩浆湖上方(11-17 主播)=====
		// StopAboveLava:地狱直通车开工时置上。往下看到开阔的岩浆湖(LavaLake),终点改到湖面上方,
		// 台子改用石平台(主播:只用石平台,岩浆史莱姆死了留的岩浆会从平台漏下去;木平台会被烧)。
		// 井那一列压着肉山平台(WofArena)的,终点就是平台上面那一行,台子就是平台本身
		public static bool StopAboveLava;
		private static bool _landingPlatform;
		private static int _lakeFloor = -1;      // 台子那一行;再往下的岩浆不管(见 ScanLava)
		private static int _lakeCheckAt;
		public static bool LandingPlatform => _landingPlatform;

		// 每秒看一次:往下有没有湖。有就把终点收到湖面上方
		private static void CapAtLake(int cy)
		{
			if (!StopAboveLava || _lakeFloor > 0) return;
			if (_frames - _lakeCheckAt < 60 && _lakeCheckAt != 0) return;
			_lakeCheckAt = _frames;
			int from = System.Math.Max(cy, _ropeBottom);
			int stop = WofArena.GoalRowAt(_col);
			string src = "肉山平台";
			if (stop < 0) { stop = LavaLake.StopRow(_col, from); src = "岩浆湖"; }
			if (stop < 0 || stop > _goalRow + 40) return;
			// 已经比湖面上方还低(人挂在下面)就不改:别把人往上拽
			if (stop < cy - 2) { DiagLog.Write($"[ropedown] 下面是{src},该停在 {stop} 行,人已经在 {cy} 行,不改终点"); _lakeFloor = _goalRow + 1; return; }
			_goalRow = stop;
			_lakeFloor = stop + 1;
			_landingPlatform = true;
			_want = System.Math.Max(_want, _goalRow - cy + 1);
			DiagLog.Write($"[ropedown] 下面是{src}(湖面 {LavaLake.Surface(_col, from)}),终点改成 {stop} 行,台子在 {stop + 1} 行用石平台");
		}

		// 台子那一格好了没:平模式下平台也算(人站得住)
		private static bool LandSolid(int x, int y) => Solid(x, y) || _landingPlatform && IsPlatform(x, y);

		private static System.Collections.Generic.IEnumerable<int> LandingOrder()
		{
			yield return _col - 2; yield return _col + 2;
			yield return _col - 1; yield return _col + 1; yield return _col;
			for (int k = 3; k <= LandingHalf; k++) { yield return _col - k; yield return _col + k; }
		}

		private static bool LandingDone()
		{
			int fy = _goalRow + 1;
			foreach (int x in LandingOrder())
				if (InBounds(x, fy) && !LandSolid(x, fy) && !_skipLine.Contains((x, fy))) return false;
			return true;
		}

		// 搭台子的一步。返回 true = 挥了一下(挖挡着的或者放一块),或者收工了
		// 【这会儿放不了 ≠ 不要了】(1105 直播 (3332,1621) 实心 0/11 也报搭好了,人掉进地狱):
		//   够不着的(人还没挂到最低)、旁边还没东西靠的(井壁在门那三行不补,地狱里台子两头悬空)先留着,
		//   先搭挨着绳/井壁/已搭好的那几格,一格一格往外接;人挂到最低处等了 LandingWaitFrames 帧还放不了的才跳过。
		//   放了没成的,一格最多试 LandingTriesMax 次。
		//   最后中间三格(人站的地方)至少两格是实心才算搭好;不然报 blocked,人挂在绳上不动,不往下滑
		private static readonly System.Collections.Generic.Dictionary<(int, int), int> _landingTries = new();
		private const int LandingTriesMax = 3;
		private const int LandingWaitFrames = 60;
		private static int _landingWait;

		private static bool LandingStep(Player p)
		{
			int fy = _goalRow + 1;
			int slot = -1;
			var waiting = new System.Collections.Generic.List<(int X, string Why)>();
			foreach (int x in LandingOrder())
			{
				if (!InBounds(x, fy) || LandSolid(x, fy) || _skipLine.Contains((x, fy))) continue;
				var t = Main.tile[x, fy];
				if (t.HasTile && !Main.tileCut[t.TileType])
				{
					// 多出来的绳、钟乳石:先挖掉。装东西的不动
					bool container = Main.tileContainer[t.TileType] || Terraria.ID.TileID.Sets.BasicChest[t.TileType];
					if (container) { _skipLine.Add((x, fy)); DiagLog.Write($"[ropedown] 台子那格 ({x},{fy}) 是装东西的(tile {t.TileType}),不动它"); continue; }
					if (CanMineWithPick(p, x, fy)) return Swing(Job.ClearWall, x, fy, ClearWay.PickSlot(p));
					waiting.Add((x, $"有块{t.TileType}够不着挖")); continue;
				}
				if (slot < 0)
				{
					slot = LandingSlot(p);
					if (slot < 0)
					{
						Reason = "landing_no_blocks";
						DiagLog.Write("[ropedown] 身上没石头也没土,井底的台子搭不了。人挂在绳上不往下滑,带上土/石头再续");
						Finish("no_item");
						return true;
					}
				}
				if (!Reach.CanPlaceWith(p, x, fy, p.inventory[slot])) { waiting.Add((x, "够不着")); continue; }
				if (!ItemUseCoordinator.HasAnchor(x, fy) && Main.tile[x, fy].WallType == 0) { waiting.Add((x, "旁边没东西靠")); continue; }
				_landingWait = 0;
				return Swing(Job.LineWall, x, fy, slot);
			}
			if (waiting.Count > 0)
			{
				// 人还没挂到最低处:等 Steer 把人放下来再说
				if (ActExecutor.OriginCy(p) < _goalRow - 1 || ++_landingWait < LandingWaitFrames) return false;
				foreach (var (x, why) in waiting) _skipLine.Add((x, fy));
				DiagLog.Write($"[ropedown] 台子这几格等了 {LandingWaitFrames} 帧还是放不了,跳过:{string.Join(" ", waiting.ConvertAll(w => $"({w.X},{fy}){w.Why}"))}");
				_landingWait = 0;
				return false;
			}
			// 台子搭好了,井底两侧开门:井壁在台子上面那三行(人那么高)挖开,外面是空的才开(底下是岩石就不开)。
			// 不开的话井底被井壁围着,台子露在外面的部分走不过去(1105 2221 台子搭好了,两边还隔着 4243/4247 的墙)
			foreach (int sd in new[] { -1, 1 })
			{
				int wx = _col + 2 * sd, ox = _col + 3 * sd;
				if (!InBounds(ox, _goalRow) || Solid(ox, _goalRow) || Solid(ox, _goalRow - 1)) continue;
				for (int y = _goalRow - 2; y <= _goalRow; y++)
					if (Solid(wx, y) && !_skipLine.Contains((wx, y)) && CanMineWithPick(p, wx, y)) return Swing(Job.ClearWall, wx, y, ClearWay.PickSlot(p));
			}
			int center = (LandSolid(_col - 1, fy) ? 1 : 0) + (LandSolid(_col, fy) ? 1 : 0) + (LandSolid(_col + 1, fy) ? 1 : 0);
			if (center < 2)
			{
				int n = 0;
				foreach (int x in LandingOrder()) if (LandSolid(x, fy)) n++;
				Reason = $"landing_not_built_{n}_of_{2 * LandingHalf + 1}";
				DiagLog.Write($"[ropedown] 井底台子没搭成:第 {fy} 行实心 {n}/{2 * LandingHalf + 1} 格,人站的中间三格只有 {center} 格。人挂在绳上不往下滑");
				Finish("blocked");
				return true;
			}
			MarkLandingBuilt();
			return false;
		}

		// 脚下(身体压着的几列)有实心块:站在台子/地上,不是挂在绳尾
		private static bool StandingOnSolid(Player p, int cy)
		{
			int l = (int)(p.position.X / 16f), r = (int)((p.position.X + p.width - 1f) / 16f);
			for (int c = l; c <= r; c++) if (LandSolid(c, cy + 1)) return true;
			return false;
		}

		// 井底门那三行(台子上面)不补墙:地狱直通车搭台子时那里是门
		private static bool IsLandingDoor(int y) => BuildLanding && y >= _goalRow - 2 && y <= _goalRow;

		private static void MarkLandingBuilt()
		{
			if (_landingBuilt) return;
			_landingBuilt = true;
			int fy = _goalRow + 1, n = 0;
			foreach (int x in LandingOrder()) if (LandSolid(x, fy)) n++;
			DiagLog.Write($"[ropedown] 井底台子搭好了{(_landingPlatform ? "(石平台)" : "")}:第 {fy} 行 {_col - LandingHalf}~{_col + LandingHalf},实心 {n}/{2 * LandingHalf + 1} 格,下去站上去");
		}

		// 搭台子的料:石头优先(地狱边上),再土。在背包里就搬上热键栏
		private static int LandingSlot(Player p)
		{
			// 岩浆湖上方:只用石平台,不够就拿石块现合(1 石块 → 2 石平台)
			if (_landingPlatform)
			{
				int sp = WofArena.PlatformSlot(p, 2 * LandingHalf + 1);
				return sp;
			}
			foreach (int type in new[] { Terraria.ID.ItemID.StoneBlock, Terraria.ID.ItemID.DirtBlock })
				for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				{
					var it = p.inventory[i];
					if (it != null && !it.IsAir && it.type == type && it.stack > 0) return i < 10 ? i : PlaceAction.HomeSlot(i);
				}
			return -1;
		}

		private static int _liningWait;
		private const int LiningWaitMax = 60 * 4;

		// 脚下两行 LineWalls 补不上的井壁格:记成跳过,返回几格
		private static int SkipPendingLining(int cy)
		{
			int n = 0;
			for (int y = cy + 1; y <= cy + 2; y++)
				foreach (int x in new[] { _col - 2, _col + 2 })
				{
					if (y <= _ropeTop || !InBounds(x, y) || Solid(x, y) || _skipLine.Contains((x, y))) continue;
					_skipLine.Add((x, y));
					_lineSkippedCave.Add((x, y));
					n++;
				}
			return n;
		}
		// 穿大洞时补不上、跳过的井壁格;井挖完时报出来
		private static readonly System.Collections.Generic.List<(int x, int y)> _lineSkippedCave = new();
		public static string CaveWallNote() => _lineSkippedCave.Count == 0 ? ""
			: $"井壁有 {_lineSkippedCave.Count} 格穿大洞时补不上、跳过了(" + string.Join(" ", _lineSkippedCave.GetRange(System.Math.Max(0, _lineSkippedCave.Count - 6), System.Math.Min(6, _lineSkippedCave.Count)).ConvertAll(c => $"({c.x},{c.y})")) + "),洞里的怪/液体可能进井";

		// 脚下两行的井壁(离绳 2 格那一列)还有没补上、也没跳过的格
		private static bool LiningPending(int cy)
		{
			if (_ropeTop < 0) return false;
			var me = Main.LocalPlayer;
			if (CountItem(me, Terraria.ID.ItemID.DirtBlock) + CountItem(me, Terraria.ID.ItemID.StoneBlock) == 0) return false;   // 没料补不了,不挂着等
			for (int y = cy + 1; y <= cy + 2; y++)
				foreach (int x in new[] { _col - 2, _col + 2 })
				{
					if (y <= _ropeTop || !InBounds(x, y) || Solid(x, y) || _skipLine.Contains((x, y)) || IsDrainCell(x, y) || IsLandingDoor(y)) continue;
					var t = Main.tile[x, y];
					if (t.HasTile && (Main.tileContainer[t.TileType] || Terraria.ID.TileID.Sets.BasicChest[t.TileType])) continue;
					return true;
				}
			return false;
		}

		private static bool IsDrainCell(int x, int y)
		{
			if (_drainPlan != null && (_drainPlan.Path.Contains((x, y)) || _drainPlan.Dig.Contains((x, y)))) return true;
			foreach (var d in _drains) if (d.Path.Contains((x, y))) return true;
			return false;
		}

		// 补墙用的土(没土用石头),在背包里就搬上热键栏
		private static int WallSlot(Player p)
		{
			foreach (int type in new[] { Terraria.ID.ItemID.DirtBlock, Terraria.ID.ItemID.StoneBlock })
				for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				{
					var it = p.inventory[i];
					if (it != null && !it.IsAir && it.type == type && it.stack > 0) return i < 10 ? i : PlaceAction.HomeSlot(i);
				}
			return -1;
		}

		// ===== 岩浆:水桶浇成黑曜石(11-05 主播定)=====
		// 井里的岩浆不能下去憋气挖(着火),原版也不让往岩浆里放块。像玩家一样:往岩浆正上方那格倒一桶水,
		// 水落到岩浆上,那格岩浆变黑曜石(熔岩镐挖得动),挖掉再浇下一层。实心块里藏着岩浆的(矿里藏的,挖开才放出来):
		// 先在它上面倒水,再挖它,放出来的岩浆碰水就成黑曜石。人始终离岩浆 3 行(Steer 挂住),
		// 挨着岩浆的格不挖(LavaRisk),绳不往岩浆格里接(绳碰岩浆就烧)。没水了就停(lava_no_water)
		private const int QuenchCooldown = 40;   // 倒完等水落下去、和岩浆反应
		private static int _quenchCool, _pours, _pourStackBefore;
		private static readonly System.Collections.Generic.HashSet<(int, int)> _skipPour = new();
		private static readonly System.Collections.Generic.HashSet<(int, int)> _skipBreak = new();
		private static readonly System.Collections.Generic.Dictionary<(int, int), int> _poursOn = new();

		private static bool LavaCell(int x, int y) =>
			InBounds(x, y) && Main.tile[x, y].LiquidAmount > 0 && Main.tile[x, y].LiquidType == Terraria.ID.LiquidID.Lava;
		private static bool FreeLava(int x, int y) => LavaCell(x, y) && !Solid(x, y);
		private static bool WaterAt(int x, int y) =>
			InBounds(x, y) && Main.tile[x, y].LiquidAmount > 0 && Main.tile[x, y].LiquidType == Terraria.ID.LiquidID.Water;
		// 挖这格会把岩浆放进来:它自己藏着岩浆,或者左右上挨着流动的岩浆(下面的岩浆不往上流,不算)
		private static bool LavaRisk(int x, int y) => LavaCell(x, y) || FreeLava(x - 1, y) || FreeLava(x + 1, y) || FreeLava(x, y - 1);

		// ===== 挨着岩浆、又浇不到水的格(11-05 直播 1579/1586/1587 行卡了五次)=====
		// 井要挖的格(绳那一列、两侧)LavaRisk 不让挖;可那片岩浆要是被实心块隔在井外面(ScanLava 只从井里的空格往外漫,看不到),
		// 或者藏在块里、上面浇了两桶还在,Quench 就什么都不做 → 什么都不干 → 300 帧判 climb_stalled。
		// 现在:没别的事干等了 LavaExposeAfter 帧,量一下挖开会放出来多少岩浆,不多(≤ ExposeMaxLava)就挖开,
		// 岩浆流进井里变成 ScanLava 看得见的流动岩浆,Quench 下一帧就往它上面浇。多的不碰,卡住时 reason 里写清楚
		private static (int X, int Y)? _lavaBlocked;
		private static string _lavaBlockedWhy = "", _exposeWhy = "";
		private const int LavaExposeAfter = 60;
		private const int ExposeMaxLava = 3 * 255;
		private static readonly System.Collections.Generic.Dictionary<(int, int), int> _exposedN = new();
		private const int ExposeMaxPerCell = 4;

		private static void NoteLavaBlocked(int x, int y)
		{
			if (_lavaBlocked != null) return;   // 记第一个(最上面/最近的)
			_lavaBlocked = (x, y);
			_lavaBlockedWhy = LavaCell(x, y) ? "这格自己藏着岩浆" : "旁边/上面有流动的岩浆";
		}

		// 挖开 (x,y) 会放出来的岩浆:这格藏着的 + 左右上流得进来的,顺着连在一起的岩浆格量(封顶,够判断多不多就行)
		private static int ExposedLavaVolume(int x, int y)
		{
			var seen = new System.Collections.Generic.HashSet<(int, int)>();
			var q = new System.Collections.Generic.Queue<(int X, int Y)>();
			if (LavaCell(x, y) && seen.Add((x, y))) q.Enqueue((x, y));
			foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1) })
				if (FreeLava(nx, ny) && seen.Add((nx, ny))) q.Enqueue((nx, ny));
			int v = 0;
			while (q.Count > 0 && v <= ExposeMaxLava * 4 && seen.Count < 400)
			{
				var (cx, cy) = q.Dequeue();
				v += Main.tile[cx, cy].LiquidAmount;
				foreach (var (nx, ny) in new[] { (cx - 1, cy), (cx + 1, cy), (cx, cy - 1), (cx, cy + 1) })
					if (FreeLava(nx, ny) && seen.Add((nx, ny))) q.Enqueue((nx, ny));
			}
			return v;
		}

		// 返回 true = 挥了一下(挖开)或者去找水了
		private static bool ExposeLava(Player p, int cy, int x, int y)
		{
			// 同一格最多挖开 ExposeMaxPerCell 次(11-15:对着一整片岩浆湖,浇成黑曜石、挖开、湖里又流进来,要来回几轮才往下推;
			// 以前一格只许一次,"挖开过一次又回来了"就停)
			_exposedN.TryGetValue((x, y), out int n);
			if (n >= ExposeMaxPerCell) { _lavaBlockedWhy += $",这格挖开浇过 {n} 次还回来"; return false; }
			// 至少隔一行:岩浆不往上流,放出来也只在脚下
			if (y - cy < 2) { _lavaBlockedWhy += $",离脚只有 {y - cy} 行,不挖"; return false; }
			if (!CanMineWithPick(p, x, y)) { _lavaBlockedWhy += ",够不着"; return false; }
			int vol = ExposedLavaVolume(x, y);
			bool hasWater = WaterBuckets(p) >= 2 || HasBottomless();
			// 【大片岩浆湖也往下推】(11-15 直播 1224 行:第一桶浇成黑曜石盖住了湖,水留在盖子上面;Quench 只看最上面那一行岩浆,
			// 头上是黑曜石就跳过等"正常挖井挖掉它",挖井又因为挨着岩浆不敢挖,这里量出整片湖太多也不敢,三方都不动,
			// 手里 7 桶水只用了 1 桶就 climb_stalled)。井那三列、离脚两行以上、身上有水:照样挖开一格马上浇——
			// 岩浆不往上流,流进来也在脚下两行外;没水有空桶先去舀
			bool shaftCell = System.Math.Abs(x - _col) <= 1;
			if (vol > ExposeMaxLava && !(shaftCell && (hasWater || EmptyBuckets(p) > 0)))
			{ _lavaBlockedWhy += $",挖开会放出约 {vol} 岩浆,太多不敢挖"; return false; }
			if (WaterSlot(p) < 0 && !HasBottomless() || vol > ExposeMaxLava && !hasWater)
			{
				if (EmptyBuckets(p) > 0) { StartRefill(cy, $"({x},{y}) 挨着岩浆(约 {vol}),要挖开浇水,水桶不够"); return true; }
				_lavaBlockedWhy += ",身上没水也没空桶";
				return false;
			}
			_exposedN[(x, y)] = n + 1;
			DiagLog.Write($"[ropedown] ({x},{y}) {_lavaBlockedWhy},等了 {LavaExposeAfter} 帧没别的办法:岩浆约 {vol}{(vol > ExposeMaxLava ? "(大片,井里一格一格推)" : "")},挖开让它流进井里再浇 第{n + 1}次,水桶 {WaterBuckets(p)}");
			return Swing(Job.QuenchMine, x, y, ClearWay.PickSlot(p));
		}

		// 【能流进井的岩浆都算】(1105 1919 行被烧死):井穿过一个大洞,洞底一片岩浆湖紧贴着井,以前只看井那三列,
		// 井里那格浇成黑曜石挖开以后,湖里的岩浆从旁边流进来,人就在上面一行。
		// 现在从井里的空格往外反着漫:只往左、右、上走(岩浆只往下和两边流,上面和旁边的才流得进来,下面的流不上来),
		// 只走不实心的格,左右 5 列、上 4 行到下 DrainScan 行。漫得到的流动岩浆、
		// 加上井那三列实心块里藏着的岩浆,都是要管的岩浆。每帧最多算一次
		private static readonly System.Collections.Generic.List<(int X, int Y)> _threat = new();
		private static uint _threatTick = uint.MaxValue;
		private static int _threatCy = int.MinValue;
		private const int ThreatCols = 5, ThreatCells = 1500;

		private static void ScanLava(int cy)
		{
			if (_threatTick == Main.GameUpdateCount && _threatCy == cy) return;
			_threatTick = Main.GameUpdateCount; _threatCy = cy;
			_threat.Clear();
			int x0 = _col - ThreatCols, x1 = _col + ThreatCols, y0 = cy - 4, y1 = cy + DrainScan;
			var seen = new System.Collections.Generic.HashSet<(int, int)>();
			var q = new System.Collections.Generic.Queue<(int X, int Y)>();
			// 井那三列里实心格藏着的岩浆:挖井会挖到,照旧算
			for (int y = cy - 2; y <= y1; y++)
				for (int x = _col - 1; x <= _col + 1; x++)
					if (InBounds(x, y) && Solid(x, y) && LavaCell(x, y)) _threat.Add((x, y));
			// 【只算和人连着的】(11-15 联机 1224 行岩浆湖):以前井那三列往下 10 行里每个不实心的格都当起点,
			// 被黑曜石/土封在下面、跟人一格都不连的湖也算"脚下 3 行内有岩浆",人挂在 1221 不往下,镐又够不到 1224,
			// 手里 5 桶水一桶没用就 climb_stalled。现在从人身子那几格往四面(含往下)漫,连不过来的岩浆不算:
			// 它流不过来;等挖井把它挖通了,下一帧它就连上了,那时再挂住浇水(挖格之前 LavaRisk 照样管左右上的流动岩浆)
			for (int y = cy - 2; y <= cy; y++)
				for (int x = _col - 1; x <= _col + 1; x++)
					if (InBounds(x, y) && !Solid(x, y) && seen.Add((x, y))) q.Enqueue((x, y));
			while (q.Count > 0 && seen.Count < ThreatCells)
			{
				var (x, y) = q.Dequeue();
				// 进了岩浆就不再往外漫:只算紧挨着人这片空间的那一层岩浆(浇掉一层,下一层自然挨上来)。
				// 顺着岩浆漫会从井底那格绕到湖底、再从补好的井壁外面冒上来,把墙外的湖面也算成"贴着身子"/"脚下 3 行",
				// 人在 1222/1223 上下抽了 4 分钟、又在 1227 挂住等墙外那格(11-15 测试)
				if (FreeLava(x, y)) { _threat.Add((x, y)); continue; }
				foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
				{
					if (nx < x0 || nx > x1 || ny < y0 || ny > y1 || !InBounds(nx, ny) || Solid(nx, ny)) continue;
					if (seen.Add((nx, ny))) q.Enqueue((nx, ny));
				}
			}
			// 停在岩浆湖上方时(11-17):台子那一行往下的岩浆不归直通车管 —— 台子压在上面,人不往下挖,
			// 不该挂着等浇水(3368 那口井 1639 行起井里灌满岩浆,台子搭在 1638)
			if (_lakeFloor > 0) _threat.RemoveAll(t => t.Y > _lakeFloor);
		}

		// 要管的岩浆里有没有在脚下 rows 行以内的(身子旁边的也算)
		private static bool LavaBelow(int cy, int rows)
		{
			ScanLava(cy);
			foreach (var (_, y) in _threat) if (y >= cy - 2 && y <= cy + rows) return true;   // 头顶上面的不算
			return false;
		}

		// 能流过来的岩浆就在身子这几行(头到脚下一行):往上爬才躲得开。在头顶上面的不算(往上爬是迎上去)
		private static bool LavaAtBody(int cy)
		{
			ScanLava(cy);
			foreach (var (_, y) in _threat) if (y >= cy - 2 && y <= cy + 1) return true;
			return false;
		}

		// 脚下要管的岩浆最上面那一行
		private static bool LavaTop(int cy, out int top)
		{
			ScanLava(cy);
			top = int.MaxValue;
			foreach (var (_, y) in _threat) if (y > cy && y < top) top = y;
			return top != int.MaxValue;
		}

		// 倒水用的:无底水桶优先(倒不完),再普通水桶。在背包里就搬上热键栏
		private static int WaterSlot(Player p)
		{
			foreach (int type in new[] { Terraria.ID.ItemID.BottomlessBucket, Terraria.ID.ItemID.WaterBucket })
				for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				{
					var it = p.inventory[i];
					if (it != null && !it.IsAir && it.type == type && it.stack > 0) return i < 10 ? i : PlaceAction.HomeSlot(i);
				}
			return -1;
		}

		private static int WaterBuckets(Player p)
		{
			int n = 0;
			for (int i = 0; p != null && i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.type == Terraria.ID.ItemID.WaterBucket) n += it.stack;
			}
			return n;
		}

		private static bool Quench(Player p, int cy)
		{
			if (_refill) return RefillStep(p, cy);
			if (!LavaTop(cy, out int top)) { _quenchCool = 0; _reactWait = 0; _quenchWhy = ""; return false; }
			if (_quenchCool > 0) { _quenchCool--; return true; }   // 刚倒了水:等它落下去变黑曜石
			int slot = -1;
			// 【浇不了为什么】(11-15 直播 1224 行:浇了 1 桶,手里还 7 桶,300 帧后 climb_stalled,日志看不出 Quench 为什么不浇了)。
			// 每格跳过的原因记下来,卡住时写进 reason
			var why = new System.Text.StringBuilder();
			bool waiting = false;
			var row = new System.Collections.Generic.List<int>();
			foreach (var (tx, ty) in _threat) if (ty == top && !row.Contains(tx)) row.Add(tx);
			row.Sort((a, b) => System.Math.Abs(a - _col).CompareTo(System.Math.Abs(b - _col)));
			foreach (int x in row)
			{
				if (!LavaCell(x, top)) continue;
				// 岩浆格里有不实心的东西(陷阱、生命水晶、箱子、罐子、钟乳石):那格被占着,水浇上去变不成黑曜石
				// (1105 (4245,1708) 2 格宽的陷阱,一连浇了 5 桶都没变)。先用镐敲掉它:岩浆本来就在那格里流着,敲掉不会多放出来。
				// 炸药、地雷一敲就炸,不碰,停
				var lt = Main.tile[x, top];
				if (lt.HasTile && !Solid(x, top) && !IsRope(x, top))
				{
					if (lt.TileType == Terraria.ID.TileID.Explosives || lt.TileType == Terraria.ID.TileID.LandMine)
					{
						Reason = $"lava_explosive_{lt.TileType}_at_{x},{top}";
						DiagLog.Write($"[ropedown] ({x},{top}) 是泡在岩浆里的炸药/地雷(tile {lt.TileType}),敲了会炸,停");
						Finish("lava");
						return true;
					}
					if (_skipBreak.Contains((x, top)))
					{
						Reason = $"lava_object_unbreakable_{lt.TileType}_at_{x},{top}";
						DiagLog.Write($"[ropedown] ({x},{top}) 泡在岩浆里的东西(tile {lt.TileType})敲不掉(装了东西的箱子原版不让敲),浇水也变不成黑曜石,停");
						Finish("lava");
						return true;
					}
					if (CanMineWithPick(p, x, top))
					{
						DiagLog.Write($"[ropedown] ({x},{top}) 岩浆里有东西(tile {lt.TileType}),先敲掉再浇水");
						return Swing(Job.QuenchMine, x, top, ClearWay.PickSlot(p));
					}
					why.Append($" {x}:岩浆里有东西(tile {lt.TileType})够不着"); continue;
				}
				// 同一格浇了两桶还是岩浆:不再往它上面浇,别把水全倒没了
				_poursOn.TryGetValue((x, top), out int already);
				if (already >= 2) { why.Append($" {x}:浇过{already}桶"); continue; }
				int ay = top - 1;
				// 贴着脚了(Steer 离 3 行挂住,本不该发生)。以前直接跳过,11-16 联机直播 1443 行:岩浆贴着身子、往上躲没躲开,
				// 身上两桶水一桶不浇,报 climb_stalled_at_1443(Claude 手动往 (308,1444) 倒一桶才通)。
				// 倒水那格在人身子那三行里也照样倒(原版桶能往人站的格里倒),只有比头还高(岩浆漫过头顶)才跳过
				if (ay < cy - 2) { why.Append($" {x}:岩浆漫过头顶"); continue; }
				if (ay <= cy) DiagLog.Write($"[ropedown] 岩浆贴脚 ({x},{top}),往身子那格 ({x},{ay}) 倒水");
				bool stored = Solid(x, top);
				if (WaterAt(x, ay))
				{
					// 上面已经有水:藏在块里的就挖开它,放出来碰水成黑曜石;流动的岩浆等它自己反应
					if (stored && CanMineWithPick(p, x, top)) return Swing(Job.QuenchMine, x, top, ClearWay.PickSlot(p));
					why.Append($" {x}:上面有水等反应"); waiting = true;
					continue;
				}
				if (_skipPour.Contains((x, ay))) { why.Append($" {x}:倒水格倒不进"); continue; }
				if (Solid(x, ay))
				{
					// 上面压着一层:井那三列里、离脚两行以上、它自己左右上没有流动岩浆,就挖开它再浇
					// (下面的岩浆不往上流,挖开不放岩浆出来;以前一律等"正常挖井挖掉它",可挖井那边看到下面挨着岩浆、Steer 又挂着不往下,谁都不动)
					if (System.Math.Abs(x - _col) <= 1 && ay - cy >= 2 && !LavaRisk(x, ay) && !_skipBreak.Contains((x, ay)) && CanMineWithPick(p, x, ay))
					{
						DiagLog.Write($"[ropedown] 浇岩浆:({x},{top}) 上面 ({x},{ay}) 压着一层,先挖开再浇");
						return Swing(Job.QuenchMine, x, ay, ClearWay.PickSlot(p));
					}
					why.Append($" {x}:上面压着块"); continue;
				}
				// 倒水那格里有别的液体(一点残留岩浆、蜂蜜):原版不让桶往里倒,按了 40 帧白按(11-05 直播 (3333,1581))
				if (Main.tile[x, ay].LiquidAmount > 0 && Main.tile[x, ay].LiquidType != Terraria.ID.LiquidID.Water) { _skipPour.Add((x, ay)); continue; }
				if (slot < 0) slot = WaterSlot(p);
				if (slot < 0)
				{
					// 水桶用完了:有空桶就顺着绳往上找水(离井近的先舀),装满了再下来浇
					if (EmptyBuckets(p) > 0) { StartRefill(cy, $"({x},{top}) 是岩浆,水桶用完了(倒了 {_pours} 桶)"); return true; }
					DiagLog.Write($"[ropedown] ({x},{top}) 是岩浆,身上没水也没空桶(倒了 {_pours} 桶),停");
					NoWater(p, x, top, "lava_no_water_at");
					return true;
				}
				if (!Reach.CanMineWith(p, x, ay, p.inventory[slot])) { why.Append($" {x}:倒水够不着"); continue; }
				_poursOn[(x, top)] = already + 1;
				_reactWait = 0;
				DiagLog.Write($"[ropedown] 浇水 ({x},{ay}),下面 ({x},{top}) 是岩浆{(stored ? "(藏在块里)" : "")},第 {++_pours} 桶,还剩水桶 {WaterBuckets(p)}");
				return StartBucket(p, false, x, ay, slot);
			}
			_quenchWhy = $"岩浆顶在 {top} 行,浇不了:" + (why.Length > 0 ? why.ToString() : " 那一行没有岩浆格");
			// 水已经压在流动的岩浆上:等它反应(最多 ReactWaitMax 帧),这段时间算在干活,不让 climb_stalled 计时
			if (waiting && _reactWait < ReactWaitMax) { _reactWait++; return true; }
			return false;
		}
		private static int _reactWait;
		private const int ReactWaitMax = 240;
		private static string _quenchWhy = "";

		// ===== 用桶:倒水 / 舀水 =====
		// 自己按键,不走 ItemUseCoordinator:桶既不挖也不放,协调器看不到结果,给 8 帧还没换上手就结束了(1105 第一桶没倒出去)。
		// 像接绳那样:选中桶、瞄准、按住,桶的数目变了就算成;40 帧不变算没成,这格不再试
		private sealed class BucketJob { public bool Scoop; public int X, Y, Slot, Before, Frames; }
		private static BucketJob _bucket;
		private static readonly System.Collections.Generic.HashSet<(int, int)> _skipScoop = new();
		private const int BucketFrames = 40;

		private static int CountItem(Player p, int type) => PackScan.Count(p, type);

		private static int EmptyBuckets(Player p) => CountItem(p, Terraria.ID.ItemID.EmptyBucket);

		// 第一格空桶;在主背包里就先搬到快捷栏(HomeSlot),返回能直接选中的格号
		private static int EmptySlot(Player p)
		{
			int s = PackScan.Find(p, Terraria.ID.ItemID.EmptyBucket);
			if (s < 0) return -1;
			return s >= 10 ? PlaceAction.HomeSlot(s) : s;
		}

		private static bool StartBucket(Player p, bool scoop, int x, int y, int slot)
		{
			_bucket = new BucketJob { Scoop = scoop, X = x, Y = y, Slot = slot, Before = WaterBuckets(p) };
			return true;
		}

		private static bool TickBucket(Player p)
		{
			var b = _bucket;
			int now = WaterBuckets(p);
			bool done = b.Scoop ? now > b.Before : (HasBottomless() ? b.Frames >= 12 : now < b.Before);
			if (done)
			{
				_bucket = null;
				if (!b.Scoop) _quenchCool = QuenchCooldown;
				DiagLog.Write(b.Scoop ? $"[ropedown] 舀到水 ({b.X},{b.Y}),水桶 {now},空桶 {EmptyBuckets(p)}"
					: $"[ropedown] 倒出去了 ({b.X},{b.Y}),还剩水桶 {now}");
				return true;
			}
			if (++b.Frames > BucketFrames)
			{
				_bucket = null;
				(b.Scoop ? _skipScoop : _skipPour).Add((b.X, b.Y));
				DiagLog.Write($"[ropedown] {(b.Scoop ? "舀水" : "倒水")} ({b.X},{b.Y}) {BucketFrames} 帧没成,这格不再试");
				return true;
			}
			// 热键栏第 9 格土、火把、桶轮流抢:每帧确认手上拿的是要用的那种桶,被换走了就重新搬上来
			var held = b.Slot >= 0 && b.Slot < p.inventory.Length ? p.inventory[b.Slot] : null;
			bool right = held != null && !held.IsAir && (b.Scoop ? held.type == Terraria.ID.ItemID.EmptyBucket
				: held.type == Terraria.ID.ItemID.WaterBucket || held.type == Terraria.ID.ItemID.BottomlessBucket);
			if (!right)
			{
				b.Slot = b.Scoop ? EmptySlot(p) : WaterSlot(p);
				if (b.Slot < 0) { _bucket = null; return true; }
			}
			p.selectedItem = b.Slot;
			Cursor.AimTile(b.X, b.Y);
			if (p.itemTime == 0) p.controlUseItem = true;
			return true;
		}

		// ===== 上去找水(11-05 主播:5 桶不够就上去找水,紧贴竖井的优先)=====
		// 水桶倒完、身上还有空桶:顺着绳往上爬,一路看够得着的地方有没有水,离井那一列最近的先舀,
		// 空桶都装满(或者整根绳旁边都没水)再下来接着浇。
		// 【不限行数】(1105 直播:井底 1579 往上找到 1179 就放弃,最近的水在 1085,主播手动爬上去舀的)。
		// 开始找水时先把整根绳两侧扫一遍,知道最近的水在哪一行再爬;整根绳旁边都没水就当场停,不白爬
		private static bool _refill, _refillGiveUp;
		private static int _refillFrom, _refillRow;
		private const int ScoopCols = 5;   // 挂在绳正中,镐的手长左右各 5 列

		private static void StartRefill(int cy, string why)
		{
			if (_refill) return;
			_refill = true; _refillGiveUp = false; _refillFrom = cy;
			int top = _ropeTop >= 0 ? _ropeTop : cy;
			_refillRow = NearestWaterUp(cy + 4, top);
			if (_refillRow == int.MinValue)
			{
				_refillGiveUp = true;
				DiagLog.Write($"[ropedown] {why},整根绳({top}~{cy} 行)两侧 {ScoopCols} 列内都没有能舀的水");
				return;
			}
			DiagLog.Write($"[ropedown] {why},最近的水在 {_refillRow} 行(往上 {cy - _refillRow} 行),顺着绳爬上去舀,空桶装满了再下来");
		}

		// 从 from 行往上到绳顶,井两侧 ScoopCols 列内第一行有能舀的水(不实心、至少半格、没试过不成的)
		private static int NearestWaterUp(int from, int top)
		{
			for (int y = from; y >= top - 6; y--)
				for (int x = _col - ScoopCols; x <= _col + ScoopCols; x++)
					if (InBounds(x, y) && WaterAt(x, y) && !Solid(x, y) && Main.tile[x, y].LiquidAmount >= 128 && !_skipScoop.Contains((x, y))) return y;
			return int.MinValue;
		}

		// 够得着的水格:不实心、水量至少半格。离井那一列近的优先,一样近的离人近的优先
		private static bool FindScoop(Player p, int cy, out int fx, out int fy)
		{
			fx = fy = 0;
			int best = int.MaxValue;
			for (int y = cy - 6; y <= cy + 4; y++)
				for (int x = _col - 8; x <= _col + 8; x++)
				{
					if (!WaterAt(x, y) || Solid(x, y) || Main.tile[x, y].LiquidAmount < 128 || _skipScoop.Contains((x, y))) continue;
					int score = System.Math.Abs(x - _col) * 100 + System.Math.Abs(y - cy);
					if (score >= best || !Reach.CanMineWith(p, x, y, null)) continue;
					best = score; fx = x; fy = y;
				}
			return best != int.MaxValue;
		}

		// Steer 调:返回 true = 找水这事完了,照常 Steer;false = 这一帧 Steer 到此为止
		private static bool SteerRefill(Player p, int cy)
		{
			if (EmptyBuckets(p) == 0 || _refillGiveUp) return false;   // 挂着,等 RefillStep 站定了收尾
			if (FindScoop(p, cy, out _, out _)) return false;          // 够得着水:挂着,NextJob 来舀
			// 爬过了扫到的那片水还是舀不着(隔着墙够不着之类):从这里接着往上扫下一片
			if (cy < _refillRow - 8)
			{
				int top = _ropeTop >= 0 ? _ropeTop : cy;
				int next = NearestWaterUp(cy + 4, top);
				DiagLog.Write($"[ropedown] {_refillRow} 行的水爬过了还舀不着,{(next == int.MinValue ? "再往上没有水了" : $"下一片在 {next} 行")}");
				if (next == int.MinValue) { _refillGiveUp = true; return false; }
				_refillRow = next;
			}
			// 往上爬到头了(上面没绳):不找了
			if (!IsRope(_col, cy - 3)) { _refillGiveUp = true; return false; }
			p.controlUp = true;
			return false;
		}

		// 【没水:直说要水桶,并向队友要】(11-24 鱼文第 3 条/克文第 11 条:两口井都在 1290 行左右停了,回 "lava_no_water_at_285,1292",
		// AI 只看到 lava,不知道带水桶就能接着挖)。Reason 开头保留原来的代码(lava_no_water/lava_at),认这些字的调用方照样对得上
		private static void NoWater(Player p, int x, int y, string tag)
		{
			string asked = AskBuckets("直通车下面是岩浆,要水桶浇成黑曜石");
			Reason =$"{tag}_{x},{y}:需要水桶 —— ({x},{y}) 是岩浆,身上没有水桶也没有空桶。带 2~3 桶水(或空桶,会自己上去舀)再发一次 /hellevator 续挖,"
				+ "会自动浇成黑曜石接着挖" + (string.IsNullOrEmpty(asked) ? "" : $";已向队友要水桶:{asked}");
			Finish("lava");
		}

		// 身上的桶:装满的水桶、空桶、有没有无底水桶(12-02 鱼 7:Hellevator 开工前查、等水桶时数)
		public static (int full, int empty, bool bottomless) Buckets(Player p)
		{
			if (p == null) return (0, 0, false);
			bool bl = false;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == Terraria.ID.ItemID.BottomlessBucket) bl = true;
			return (WaterBuckets(p), EmptyBuckets(p), bl);
		}

		// 【向队友要桶,不只要满水桶】(12-02 鱼 7:以前只要 水桶x3,队友身上只有空桶/无底水桶就一样都不送)。
		// 满水桶、空桶(会自己上去舀)、无底水桶都列上,队友有哪样送哪样
		public static string AskBuckets(string why)
		{
			try
			{
				return Supply.Ask(new System.Collections.Generic.List<(int, int)>
				{
					(Terraria.ID.ItemID.WaterBucket, 3), (Terraria.ID.ItemID.EmptyBucket, 2), (Terraria.ID.ItemID.BottomlessBucket, 1),
				}, why) ?? "";
			}
			catch { return ""; }
		}

		private static bool RefillStep(Player p, int cy)
		{
			int empties = EmptyBuckets(p), full = WaterBuckets(p);
			if (empties == 0 || _refillGiveUp)
			{
				_refill = false;
				if (full == 0 && !HasBottomless())
				{
					Reason = "lava_no_water_found:需要水桶 —— 井下面是岩浆,水桶用完了,往上顺着绳也没找到够得着的水。带满水的水桶再发 /hellevator 续挖";
					DiagLog.Write($"[ropedown] 往上 {_refillFrom - cy} 行没找到够得着的水(整根绳两侧 {ScoopCols} 列),水桶 0,停");
					Finish("lava");
					return true;
				}
				DiagLog.Write($"[ropedown] {(empties == 0 ? "空桶都装满了" : $"往上 {_refillFrom - cy} 行再没够得着的水")},水桶 {full},下去接着浇 ({cy} 行)");
				return true;
			}
			if (FindScoop(p, cy, out int x, out int y))
			{
				int slot = EmptySlot(p);
				if (slot < 0) { _refillGiveUp = true; return true; }
				return StartBucket(p, true, x, y, slot);
			}
			return true;   // 这里够不着水:Steer 接着往上爬
		}

		private static bool HasBottomless()
		{
			var p = Main.LocalPlayer;
			for (int i = 0; p != null && i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && p.inventory[i].type == Terraria.ID.ItemID.BottomlessBucket) return true;
			return false;
		}

		// ===== 排水(11-05)=====
		// 填土吃不掉水:1.4.4 往水格里放块,水不删,存在那块里,块挖掉原样回来。实测 (4244,747) 填了挖、挖了填 365 次,
		// 每次挖开都是 137;(4246,748) 填上 15000 帧后挖开,水还在。人身子 20px 比一格宽,井两侧的土非挖不可,填进去的水总会回来。
		// 所以像人一样放水:在够得着的最低那行有水的地方,往旁边打穿墙通到附近有空的洞里,水自己流走,不回来。
		// 附近没洞就在井边挖个集水坑(和井隔一堵墙,坑在开口下面,水存在坑里流不回井)
		private const int DrainScan = 10;        // 脚下看这么多行
		private const int MaxDrainWall = 4;      // 开口最多打穿这么厚的墙
		private const int DrainWaitFrames = 240; // (旧)固定等待;11-12 起改成按水量变化等,见 DrainStallFrames / DrainMaxFrames
		private const int DrainStallFrames = 180;      // 水量连续这么久没变少才放弃排水
		private const int DrainMaxFrames = 60 * 25;    // 一直在变少也最多等这么久
		private static int _drainVolLast, _drainProgFrame;
		private const int RegionCap = 4000;      // 量洞有多大最多看这么多格
		private const int SumpDepth = 6, SumpReach = 6;

		private sealed class DrainPlan
		{
			public int Row, Side, Volume, PlanCy, DigCount0;
			public bool Sump;
			public readonly System.Collections.Generic.List<(int X, int Y)> Dig = new();    // 还要挖的,按顺序
			public readonly System.Collections.Generic.List<(int X, int Y)> Path = new();   // 井到洞的那几格(判口子还通不通)
			public readonly System.Collections.Generic.List<(int X, int Y)> Cells = new();  // 集水坑占的格(坑身、门、隔墙),后面的坑要和它隔开
		}

		// 这口井挖过的集水坑占的格。新坑不能贴着它们(上下左右斜角都不行),中间至少隔一格实心
		private static readonly System.Collections.Generic.HashSet<(int, int)> _sumpCells = new();

		private static bool NearOldSump(int x, int y)
		{
			for (int dx = -1; dx <= 1; dx++)
				for (int dy = -1; dy <= 1; dy++)
					if (_sumpCells.Contains((x + dx, y + dy))) return true;
			return false;
		}

		// 井外(离绳 2 列以上)的邻格有水,而且不是这个新坑自己要占的格:挖开这格就把外面的水放进来
		private static bool WetOutside(int x, int y, System.Collections.Generic.HashSet<(int, int)> mine)
		{
			foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
			{
				if (!InBounds(nx, ny) || System.Math.Abs(nx - _col) <= 1) continue;
				if (mine != null && mine.Contains((nx, ny))) continue;
				var t = Main.tile[nx, ny];
				if (t.LiquidAmount > 0 && t.LiquidType == Terraria.ID.LiquidID.Water && !Solid(nx, ny)) return true;
			}
			return false;
		}
		private static DrainPlan _drainPlan;
		private static readonly System.Collections.Generic.List<DrainPlan> _drains = new();
		private static readonly System.Collections.Generic.HashSet<(int, int, bool)> _badDrain = new();
		private static int _drainWait;
		private static bool _drainBusy;   // 上一帧 Drain 在干活/等水:Steer 挂着别动

		private static bool Drain(Player p, int cy)
		{
			bool busy = DrainStep(p, cy);
			_drainBusy = busy && IsRunning;
			return busy;
		}

		private static bool DrainStep(Player p, int cy)
		{
			// 正在挖的口子:一格一格挖,挖完记下来,等水流
			if (_drainPlan != null)
			{
				var d = _drainPlan;
				while (d.Dig.Count > 0 && !Solid(d.Dig[0].X, d.Dig[0].Y)) d.Dig.RemoveAt(0);
				if (d.Dig.Count > 0)
				{
					var (x, y) = d.Dig[0];
					if (!CanMineWithPick(p, x, y))
				{
					// 人比规划时挪了(往下爬、被水推):重新规划,别把这一行这一边永久拉黑(11-12 联机测:
					// 892 行往左的集水坑有一格够不着,整个作废,最后只能憋气下水挖)。人没挪还够不着才算这条路不行
					if (System.Math.Abs(cy - d.PlanCy) > 1)
				{
					DiagLog.Write($"[ropedown] ({x},{y}) 现在够不着(规划时人在 {d.PlanCy} 行,现在 {cy}),重新规划排水");
					// 一格都还没挖的坑,别占着记录挡后面的方案
					if (d.Dig.Count == d.DigCount0) foreach (var c in d.Cells) _sumpCells.Remove(c);
					_drainPlan = null; return true;
				}
					AbandonDrain($"({x},{y}) 够不着");
					return true;
				}
					return Swing(Job.Drain, x, y, ClearWay.PickSlot(p));
				}
				DiagLog.Write($"[ropedown] 排水口通了 {d.Row} 行往{(d.Side > 0 ? "右" : "左")}{(d.Sump ? "(集水坑)" : "")},等水流走");
				_drains.Add(d); _drainPlan = null; _drainWait = 0;
				return true;
			}

			// 有岩浆时井里的水是浇岩浆用的,不放。可 Steer 见脚下两行有水就挂着等排水,两边互相等,
			// 5 秒判 climb_stalled(1105 直播 1586、1579 行:浇岩浆剩下的水积在井底,人挂在水面上两行不动)。
			// 这时候的水是自己倒的、下面就是岩浆,不怕:照常下水干活(憋气保险照样管着)
			if (LavaBelow(cy, DrainScan))
			{
				if (WaterBelow(cy, 2) && !SmallWaterOnly(cy)) StartDive($"井里 {cy} 行下面有水,再下面是岩浆,水留着浇岩浆不放");
				return false;
			}
			if (!WaterRows(cy, out int wTop, out int wBot) || SmallWaterOnly(cy))
			{
				_drainWait = 0;
				if (_dive) { _dive = false; DiagLog.Write($"[ropedown] 井里没什么水了,不憋气下水了 ({cy} 行)"); }
				return false;
			}
			int open = OpenDrainRow();          // 还通着的口子里最低那一行
			bool covered = wTop <= open;        // 有水在通着的口子上面:它会自己流走
			if (wBot > open)
			{
				// 口子下面还有水:在更低的、够得着的行再开一个。最低的优先(一次放干净),同一行挑要挖的格少的那边
				int lo = System.Math.Max(wTop, open + 1);
				int vol = ShaftWaterVolume(wTop, cy + DrainScan);
				for (int r = wBot; r >= lo; r--)
				{
					DrainPlan best = null;
					foreach (int s in new[] { 1, -1 })
					{
						if (_badDrain.Contains((r, s, false))) continue;
						var plan = PlanDrain(p, r, s, vol);
						if (plan != null && (best == null || plan.Dig.Count < best.Dig.Count)) best = plan;
					}
					if (best != null) return StartDrain(best);
				}
				if (WaterBelow(cy, 2))
				{
					// 人已经挂在水面上了、手边没有洞:挖集水坑
					_sumpWhy = "";
					for (int r = wBot; r >= lo; r--)
						foreach (int s in new[] { 1, -1 })
						{
							if (_badDrain.Contains((r, s, true))) continue;
							var plan = PlanSump(p, r, s, vol);
							if (plan != null) return StartDrain(plan);
						}
					if (!covered) { StartDive($"井里 {wTop}~{wBot} 行有水 {vol},够得着的地方开不了排水口也挖不了集水坑。人脚 {cy} 集水坑:{_sumpWhy}"); return false; }
				}
				else if (!covered) return false;   // 水还在几行下面:照常往下(挖两侧、爬绳),挨近了再量
			}
			// 水都在通着的口子上面:等它流走。【按水量变化等】(11-12 联机测:固定等 240 帧,1529 的水 4 秒流不完就放弃排水改成下水挖;
			// 联机时水由服务器算、慢慢同步过来,更等不到)。水还在变少就一直等(最多 DrainMaxFrames),连续 DrainStallFrames 没变少才放弃
			int volNow = ShaftWaterVolume(wTop, cy + DrainScan);
			if (_drainWait == 0 || volNow < _drainVolLast - 64) { _drainVolLast = volNow; _drainProgFrame = _drainWait; }
			_drainWait++;
			if (_drainWait - _drainProgFrame <= DrainStallFrames && _drainWait <= DrainMaxFrames) return true;
			if (WaterBelow(cy, 2)) StartDive($"排水口通了 {_drainWait} 帧,{wTop}~{wBot} 行还有水 {volNow},{_drainWait - _drainProgFrame} 帧没变少");
			return false;
		}

		private static bool StartDrain(DrainPlan d)
		{
			_drainPlan = d;
			d.PlanCy = ActExecutor.OriginCy(Main.LocalPlayer);
			d.DigCount0 = d.Dig.Count;
			foreach (var c in d.Cells) _sumpCells.Add(c);   // 一开挖就记上,之后规划的坑都躲开它
			DiagLog.Write($"[ropedown] 井里有水 {d.Volume},在 {d.Row} 行往{(d.Side > 0 ? "右" : "左")}{(d.Sump ? "挖集水坑" : "开排水口")},要挖 {d.Dig.Count} 格: {string.Join(" ", d.Dig)}");
			return true;
		}

		// 【憋气下水挖】(11-05 主播的办法,放不了水时的兜底):人照常下到水里干活,气低于 3/5 停手爬出水换满气再下。
		// 人在水里位置低,手够得着的地方多,每一步照样重新找排水口/集水坑,找到了就放
		private static bool _dive;
		private static void StartDive(string why)
		{
			if (_dive) return;
			_dive = true; _climbOut = false;
			DiagLog.Write($"[ropedown] {why} → 改成憋气下水挖(气低于 3/5 上来换气)");
		}

		private static void AbandonDrain(string why)
		{
			if (_drainPlan == null) return;
			if (_drainPlan.Dig.Count == _drainPlan.DigCount0) foreach (var c in _drainPlan.Cells) _sumpCells.Remove(c);
			_badDrain.Add((_drainPlan.Row, _drainPlan.Side, _drainPlan.Sump));
			DiagLog.Write($"[ropedown] {_drainPlan.Row} 行往{(_drainPlan.Side > 0 ? "右" : "左")}的{(_drainPlan.Sump ? "集水坑" : "排水口")}不挖了:{why}");
			_drainPlan = null;
		}

		// 脚下 1..DrainScan 行、井那三列里能淹人的水,最上和最下那一行
		private static bool WaterRows(int cy, out int top, out int bottom)
		{
			top = int.MaxValue; bottom = int.MinValue;
			for (int y = cy + 1; y <= cy + DrainScan; y++)
				for (int x = _col - 1; x <= _col + 1; x++)
					if (Water(x, y)) { if (y < top) top = y; bottom = y; }
			return bottom != int.MinValue;
		}

		// 井那三列这几行的总水量,实心块里存着的也算(之后挖开会放出来,一样要地方装)
		private static int ShaftWaterVolume(int y0, int y1)
		{
			int v = 0;
			for (int y = y0; y <= y1; y++)
				for (int x = _col - 1; x <= _col + 1; x++)
					if (InBounds(x, y) && Main.tile[x, y].LiquidType != Terraria.ID.LiquidID.Lava) v += Main.tile[x, y].LiquidAmount;
			return v;
		}

		private static int OpenDrainRow()
		{
			int best = int.MinValue;
			foreach (var d in _drains)
			{
				bool open = true;
				foreach (var (x, y) in d.Path) if (Solid(x, y)) { open = false; break; }
				if (open && d.Row > best) best = d.Row;
			}
			return best;
		}

		private static int PickPower(Player p)
		{
			int slot = ClearWay.PickSlot(p);
			return slot >= 0 ? p.inventory[slot].pick : 0;
		}

		// 能挖、够得着、四周没岩浆(挖开不能把岩浆放进井)
		private static bool DigOk(Player p, int x, int y, int pick)
		{
			if (!InBounds(x, y) || !CanMineWithPick(p, x, y) || !DigTable.MineableWith(x, y, pick)) return false;
			return !LavaAround(x, y);
		}

		private static bool LavaAround(int x, int y) =>
			(InBounds(x, y) && Predicates.IsLava(x, y)) || (InBounds(x - 1, y) && Predicates.IsLava(x - 1, y)) || (InBounds(x + 1, y) && Predicates.IsLava(x + 1, y))
			|| (InBounds(x, y - 1) && Predicates.IsLava(x, y - 1)) || (InBounds(x, y + 1) && Predicates.IsLava(x, y + 1));

		// 第 r 行往 s 那边:井侧边那格(实心就挖)、再往外最多 MaxDrainWall 格墙,打穿到一个空格,那边的洞得装得下
		private static DrainPlan PlanDrain(Player p, int r, int s, int vol)
		{
			int pick = PickPower(p);
			var d = new DrainPlan { Row = r, Side = s, Volume = vol };
			int side = _col + s;
			if (!InBounds(side, r) || Predicates.IsLava(side, r)) return null;
			if (Solid(side, r)) { if (!DigOk(p, side, r, pick)) return null; }
			d.Path.Add((side, r));
			int mouth = int.MinValue;
			for (int k = 2; k <= 2 + MaxDrainWall; k++)
			{
				int x = _col + s * k;
				if (!InBounds(x, r) || Predicates.IsLava(x, r)) return null;
				// 排水口也不能打到上一个集水坑边上(11-12:1041 行往右的排水口第一格 (3800,1041) 就贴着 1040 行的坑)
				if (NearOldSump(x, r)) return null;
				if (!Solid(x, r)) { mouth = x; break; }
				if (k == 2 + MaxDrainWall || !DigOk(p, x, r, pick)) return null;
				d.Path.Add((x, r));
			}
			if (mouth == int.MinValue) return null;
			if (!RegionHolds(mouth, r, vol)) return null;
			// 从外往里挖,井侧边那格最后挖(挖通的那一下水才开始流)
			for (int i = d.Path.Count - 1; i >= 0; i--)
				if (Solid(d.Path[i].X, d.Path[i].Y)) d.Dig.Add(d.Path[i]);
			if (d.Dig.Count == 0) return null;   // 本来就通着,水没流走 = 那边装不下,不算
			return d;
		}

		// 从口子那格往洞里量:开口那一行以下还空着多少(水只往下、往两边流)。
		// 不要:洞里有岩浆/蜂蜜/微光;水会落在贴着井的地方(井往下挖到那里又漏回来)
		private static bool RegionHolds(int mx, int r, int vol)
		{
			long need = vol * 3L / 2 + 255;
			long cap = 0;
			var seen = new System.Collections.Generic.HashSet<(int, int)> { (mx, r) };
			var q = new System.Collections.Generic.Queue<(int X, int Y)>();
			q.Enqueue((mx, r));
			while (q.Count > 0 && seen.Count < RegionCap && cap < need * 2)
			{
				var (x, y) = q.Dequeue();
				var t = Main.tile[x, y];
				if (t.LiquidAmount > 0 && t.LiquidType != Terraria.ID.LiquidID.Water) return false;
				if (y > r)
				{
					if (System.Math.Abs(x - _col) <= 2) return false;   // 水会积在井边上
					cap += 255 - t.LiquidAmount;
				}
				foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y + 1), (x, y - 1) })
				{
					if (ny < r || !InBounds(nx, ny) || seen.Contains((nx, ny)) || Solid(nx, ny)) continue;
					if (System.Math.Abs(nx - _col) <= 1) { if (ny > r) return false; continue; }   // 洞从下面连回井里
					seen.Add((nx, ny));
					q.Enqueue((nx, ny));
				}
			}
			return cap >= need;
		}

		// 集水坑:第 r 行打穿井壁两格(井侧边、隔墙那一列),坑挖在外面那几列、开口那一行下面,
		// 隔墙那一列(离绳 2 格)在开口下面一律留着,这样井往下挖时坑里的水漏不回来
		private static string _sumpWhy = "";
		private static DrainPlan PlanSump(Player p, int r, int s, int vol)
		{
			var d0 = PlanSumpCore(p, r, s, vol, out string why);
			if (d0 == null) _sumpWhy += $" [{r}行{(s > 0 ? "右" : "左")}:{why}]";
			return d0;
		}

		private static DrainPlan PlanSumpCore(Player p, int r, int s, int vol, out string why)
		{
			why = "";
			int pick = PickPower(p);
			var d = new DrainPlan { Row = r, Side = s, Volume = vol, Sump = true };
			// 集水坑挖不了太大(手长),装得下全部最好,装不下全部也要至少 4 格:先放掉一部分,剩下的往下再放
			long need = vol + 255, enough = System.Math.Min(need, 4 * 255);
			int side = _col + s, wall = _col + 2 * s, door = _col + 3 * s;
			foreach (int x in new[] { side, wall, door })
			{
				if (!InBounds(x, r) || Predicates.IsLava(x, r)) { why = $"({x},{r}) 出界/岩浆"; return null; }
				if (Solid(x, r) && !DigOk(p, x, r, pick)) { why = $"({x},{r}) 挖不了/够不着"; return null; }
				// 【别挖到上一个坑】(11-12 主播:两个坑一起时,挖下一个会把上一个坑的水放回井里。实测 1023 行右边的坑底在 (3800,1025),
				// 1026 行右边的新坑第一格就挖 (3800,1026),正在旧坑底下)。开口的隔墙和门那两格:贴着旧坑(含斜角)或者井外邻格有水,这一边就不行
				if (x != side && (NearOldSump(x, r) || WetOutside(x, r, null))) { why = $"({x},{r}) 贴着上一个集水坑/坑外的水,挖开会把水放回井里"; return null; }
				d.Path.Add((x, r));
			}
			// 坑:离绳 3..SumpReach 列、开口下面 1..SumpDepth 行,一列一列往外,和已经选上的格挨着才要
			var body = new System.Collections.Generic.List<(int X, int Y)>();
			var chosen = new System.Collections.Generic.HashSet<(int, int)> { (door, r) };
			long cap = 0;
			for (int k = 3; k <= SumpReach && cap < need; k++)
			{
				int x = _col + s * k;
				for (int y = r + 1; y <= r + SumpDepth && cap < need; y++)
				{
					if (!InBounds(x, y)) continue;
					if (!chosen.Contains((x, y - 1)) && !chosen.Contains((x - s, y))) continue;
					if (k == 3 && !Solid(wall, y)) { why = $"隔墙 ({wall},{y}) 是空的"; return null; }   // 隔墙这一行是空的:坑会和井侧边连上
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0 && t.LiquidType != Terraria.ID.LiquidID.Water) { why = $"({x},{y}) 有别的液体"; return null; }
					// 旧坑附近的格不要(贴着就会连通,中间至少留一格实心);已经是空的、里面有水的格是旧坑本身,不算容量
					if (NearOldSump(x, y)) continue;
					if (!Solid(x, y) && t.LiquidAmount > 0) continue;
					if (Solid(x, y)) { if (!DigOk(p, x, y, pick) || WetOutside(x, y, chosen)) continue; body.Add((x, y)); }
					chosen.Add((x, y));
					cap += 255 - t.LiquidAmount;
				}
			}
			if (cap < enough) { why = $"只挖得出 {cap}/{need}(够得着的 {body.Count} 格)"; return null; }
			// 记下这个坑占的格(坑身 + 门 + 隔墙),之后的坑和它隔开
			d.Cells.AddRange(chosen);
			d.Cells.Add((wall, r));
			// 先挖坑(还是干的),再从外往里打开口,井侧边最后
			d.Dig.AddRange(body);
			for (int i = d.Path.Count - 1; i >= 0; i--)
				if (Solid(d.Path[i].X, d.Path[i].Y)) d.Dig.Add(d.Path[i]);
			return d;
		}

		// 挂在绳上挖井时换气归这里管(憋气保险)。TerrariaBotMod 的缺氧救援反射读它,为 true 时气不到 10% 不接手
		public static bool ManagesBreath()
		{
			var p = Main.LocalPlayer;
			return IsRunning && p != null && p.active && !p.dead && OnRope(p);
		}

		// 身体压着绳(挂着或贴着都算)。Hellevator 判"人在不在井里的绳上"用
		public static bool TouchesRope(Player p) => OnRope(p);

		// 这一列脚下附近(头顶到脚下一行)有绳:人就在井里,只是没压着绳
		// 人(身体那几行:脚往上 3 行)到井(绳列左右各 1 列以外)之间有没有实心格(12-02 克 K6)
		private static bool WallToShaft(Player p, int cy)
		{
			int pc = RopeMouthAlign.CenterCol(p);
			if (System.Math.Abs(pc - _col) <= 1) return false;
			int dir = pc < _col ? 1 : -1;
			for (int x = pc + dir; System.Math.Abs(x - _col) > 1; x += dir)
				for (int y = cy - 2; y <= cy; y++)
					if (Solid(x, y)) return true;
			return false;
		}

		public static bool RopeNear(int col, int feet)
		{
			for (int y = feet - 2; y <= feet + 1; y++)
				if (InBounds(col, y) && IsRope(col, y)) return true;
			return false;
		}

		// 续挖时人没压着绳:横着挪向绳那一列,压到了再开工。走出台阶会往下掉,掉的时候按 Down,压到绳就抓住
		private static bool _resumeGrab;
		private static int _grabFrames;
		private const int ResumeGrabFrames = 240;   // 11-24:离绳最多 NearGrabCols 列走过去,2 秒不够
		public const int NearGrabCols = 8;

		private static bool OnRope(Player p)
		{
			int cy = ActExecutor.OriginCy(p);
			int l = (int)(p.position.X / 16f), r = (int)((p.position.X + p.width - 1f) / 16f);
			for (int dy = -2; dy <= 1; dy++)
				for (int c = l; c <= r; c++)
					if (IsRope(c, cy + dy)) return true;
			return false;
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder("{");
			// 每个字段:前面补逗号(第一个不补)、键名、值。字段顺序就是回包顺序,别挪
			StringBuilder Key(string k) => (sb.Length > 1 ? sb.Append(',') : sb).Append('"').Append(k).Append("\":");
			void Text(string k, string v) => Key(k).Append('"').Append(v).Append('"');
			void Int(string k, int v) => Key(k).Append(v);
			void Bool(string k, bool v) => Key(k).Append(v ? "true" : "false");
			static string Flat(string s) => s.Replace("\"", "'");   // 调试说明里的双引号换成单引号,省得转义
			static string Px(float v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

			Text("outcome", Outcome);
			Bool("running", IsRunning);
			Text("item", _item);
			Int("col", _col);
			Text("phase", _ph.ToString());
			Int("mouth_floor_row", _mouthFloorRow);
			Int("goal_row", _goalRow);
			Int("rope_bottom", _ropeBottom);
			Int("placed", _placed);
			Int("wanted", _want);
			Int("max_drop", _maxDrop);
			Int("rope_top", _ropeTop);
			Bool("extending", _ph == Ph.Extend);
			Bool("no_extend", _noExtend);
			Text("reason", HttpServerSystem.JsonEscPublic(Reason ?? ""));
			// 调试(11-15):卡住之前就能看出挂着在等什么
			Int("stall", _stall);
			Text("hang_why", Flat(_hangWhy));
			Text("quench_why", Flat(_quenchWhy));
			Text("line_why", Flat(_lineWhy));
			string lava = "";
			if (_lavaBlocked is { } lb)
				lava = Flat($"{lb.X},{lb.Y} {_lavaBlockedWhy}" + (_exposeWhy.Length > 0 ? " / " + _exposeWhy : ""));
			Text("lava_blocked", lava);
			Bool("climb_out", _climbOut);
			Bool("dive", _dive);
			Bool("refill", _refill);

			if (Main.LocalPlayer is { } me)
			{
				Key("origin").Append('[').Append(ActExecutor.OriginCx(me)).Append(',').Append(ActExecutor.OriginCy(me)).Append(']');
				Bool("on_rope", OnRope(me));
				Bool("pulley", me.pulley);
				Int("center_col", RopeMouthAlign.CenterCol(me));
				Key("align_error_px").Append(Px(me.Center.X - RopeMouthAlign.TargetCenter(_col)));
				Key("vel_x").Append(Px(me.velocity.X));
			}
			return sb.Append('}').ToString();
		}

		// 这里按整张图 0..max-1 算(不是 Predicates 那个去掉最外一圈的口径)。负数转无符号会变很大,一并挡掉
		private static bool InBounds(int x, int y) => (uint)x < (uint)Main.maxTilesX && (uint)y < (uint)Main.maxTilesY;
	}
}
