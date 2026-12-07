using System.Collections.Generic;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【天空直通车】(11-30 主播:"需要一个天空直通车,并且要有完善的排液体方案")。颠倒世界(天顶)家在地狱那一层,
	// 要上到顶上的地表/天空:从家往上挖一口直井,中间挂绳。
	//
	// 横截面(主播定,从左到右 7 列,c = 绳那一列):
	//   c-3 排水道(空)  c-2 墙(实心)  c-1 火把列  c 绳  c+1 空  c+2 墙(实心)  c+3 排水道(空)
	// 主井(c-1..c+1)和两条排水道被两道墙隔开。
	//
	// 排液体(主播:"遇到液体优先挖穿排水模块"):
	//   1 排水道永远比主井超前(手够得着的最高处,约 3~4 行):液体包碰到排水道就顺着排水道往下流,墙挡着流不进主井
	//   2 液体包只在主井那三列里、碰不到排水道:在液体最低那一行把墙(连同中间的格)凿开一个口子(Tap),放进排水道;
	//     主井挖过这一行时墙补回去
	//   3 前方(主井上面 4 行、墙以内)还有液体就等它流走(按液体量变化等,不按固定帧);
	//     剩一点点水/蜂蜜不管;剩岩浆/微光:身上有黑曜石皮(或免疫岩浆)才接着挖,否则停下报原因
	//   4 墙那一格不是实心就补方块(原版方块放不进岩浆格,Player.cs:40738 ——墙里是岩浆的先等它流进排水道再补)
	// 液体去哪:两条排水道就是集液坑。底在入口上面一行封死(c±3, 底-3 补实心),液体从底下往上积,一路有墙隔着主井;
	// 排水道的容量 = 已经挖了的高度(几百上千格)。岩浆碰水在排水道里结成黑曜石塞子,塞子上面照样接。
	// 排水道快满到干活的高度(某侧液面离前方不到 FullMargin 行),那一侧不再用;两侧都满就停下报。
	//
	// 入口:人开工时站在井底(c, 底);底下那三行(人身子)两侧墙/排水道不动,从哪边进来就从哪边走。
	// 断了能续:第一次开工把列和底行记成兴趣点"天空直通车",再开工按地图上实际挖到哪儿接着来(先走回井底、顺着绳爬上去)
	public static class SkyElevator
	{
		public const string PoiName = "天空直通车";
		const string PoiKind = "skyelevator";

		enum Ph { Idle, Travel, Climb, Work, Done }
		static Ph _ph = Ph.Idle;
		public static string Outcome = "idle", Reason = "";
		public static bool IsRunning => _ph is Ph.Travel or Ph.Climb or Ph.Work;
		// 挂在绳上干活/爬绳时脚归这里(走位一躲就从绳上掉下去)
		public static bool Hanging => IsRunning && _ph != Ph.Travel;

		static int _col, _base, _goal, _front;      // 绳那一列、井底那一行(人脚)、终点行(-1 = 挖到开阔的天空)、主井挖开的最高一行
		static readonly int[] _drainTop = new int[2];  // 两条排水道挖开的最高一行(0 = 左,1 = 右)
		static readonly bool[] _drainBlocked = new bool[2];
		static readonly bool[] _drainFull = new bool[2];
		static int _frames, _navTries, _stall, _waitFrames, _waitBest, _climbStall, _lastCy;
		static int _lastTorch = int.MaxValue;
		static int _ropeTop;
		static string _waitWhy = "", _ropeWhy = "";
		static readonly Dictionary<(int, int), int> _swings = new();
		static readonly HashSet<(int, int)> _skip = new();
		static readonly HashSet<(int, int)> _taps = new();
		static (int x, int y, string job) _cur = (-1, -1, "");
		static int _mined, _ropes, _walls, _torches, _tapsMade, _underlays;
		static uint _leakLogAt;
		static (int, int) _debrisLog;
		static int _ropeSkips, _entranceMined;
		const int EntranceMax = 400;
		static int _liquidDrained;

		const int MineSwings = 8;
		const int TorchEvery = 10;
		const int LookRows = 6;          // 主井前方看这么多行(11-30:4 行时没看见 1506 那块酥脆蜂蜜,把垫层挖了,岩浆掉进主井)
		const int FullMargin = 6;
		const int SettleFrames = 240;    // 液体量这么久没变少就算流不动了
		const int MinTopRow = 60;        // 顶上即死线 38 行(颠倒世界),留余量
		const int SkyOpenRows = 12;      // 主井上面连着这么多行都是空的、在地表线以上 = 出来了
		const int TinyLiquid = 96;       // 前方剩这么点水/蜂蜜不管(一格满是 255)
		const int TinyLava = 24;
		const int DryFrames = 60;
		static int _dryFrames;

		static int Side(int s) => s == 0 ? -1 : 1;
		static int DrainX(int s) => _col + 3 * Side(s);
		static int WallX(int s) => _col + 2 * Side(s);

		// ===== 开工 =====
		public static bool Start(int col, int goal, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "已经在挖了"; return false; }
			if (ClearWay.PickSlot(p) < 0) { why = "身上没镐"; return false; }
			if (PlaceAction.HomeInHotbar("绳") < 0) { why = "身上没绳"; return false; }
			var s = Poi.Find(PoiName);
			int px = ActExecutor.OriginCx(p), py = ActExecutor.OriginCy(p);
			if (col < 0 && s != null) { col = s.X; _base = s.Y; }
			else if (col < 0)
			{
				col = BestColumn(px, py, out _base, out string sw);
				if (col < 0) { why = "附近找不到能开井的列:" + sw; return false; }
			}
			else if (s != null && System.Math.Abs(s.X - col) <= 1) { col = s.X; _base = s.Y; }
			else
			{
				_base = FloorRow(col, py);
				if (_base < 0) { why = $"{col} 列在人附近({py}±12 行)找不到能站的地面"; return false; }
			}
			_col = col;
			_goal = goal > 0 ? System.Math.Max(goal, MinTopRow) : -1;
			Reset();
			Rescan();
			Poi.Add(PoiName, PoiKind, _col, _base, $"天空直通车 绳在 {_col} 列,井底(人脚)第 {_base} 行;两侧 {_col - 3}/{_col + 3} 列是排水道");
			Outcome = "running"; Reason = "";
			bool atBase = System.Math.Abs(px - _col) <= 1 && System.Math.Abs(py - _base) <= 1;
			bool onRope = OnRope(p);
			_ph = onRope ? Ph.Climb : atBase ? (_ropeTop != int.MaxValue && _ropeTop < _base - 4 ? Ph.Climb : Ph.Work) : Ph.Travel;
			DiagLog.Write($"[skyelev] 开工 列{_col} 井底{_base} 主井挖到{_front} 排水道 左{_drainTop[0]} 右{_drainTop[1]} 终点{(_goal > 0 ? _goal.ToString() : "开阔的天空")} 人({px},{py}) → {_ph}");
			Chatter.Say($"[天空直通车] 开工:{_col} 列,从 {_base} 行往上{(_front < _base - 2 ? $"(已经挖到 {_front} 行,接着来)" : "")}", 120, 220, 255);
			return true;
		}

		public static void Stop()
		{
			if (!IsRunning) return;
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			if (RecedingNav.Active) RecedingNav.Stop();
			_fast = false;
			Finish("stopped", "外部叫停");
		}

		static void Reset()
		{
			_frames = _navTries = _stall = _waitFrames = _climbStall = 0; _waitBest = int.MaxValue; _waitWhy = "";
			_swings.Clear(); _skip.Clear(); _taps.Clear(); _cur = (-1, -1, "");
			_drainBlocked[0] = _drainBlocked[1] = false; _drainFull[0] = _drainFull[1] = false;
			_mined = _ropes = _walls = _torches = _tapsMade = _liquidDrained = _underlays = _ropeSkips = _entranceMined = 0;
			_lastTorch = int.MaxValue; _lastCy = int.MinValue; _dryFrames = DryFrames; _underlayRow = -1; _lastUnderlayRow = -1; _fast = false; _plugDive = (-1, -1); _maint = false; _stillCount = 0; _lastDrainLiquid = -1; _drainSnap = null; _aheadPrev.Clear();
		}

		// 按地图上实际挖到哪儿(续挖不靠记进度):主井三列从井底往上连着不实心的最高一行;排水道同理(从底 -4 行起);绳从底往上连着的最高一根
		static void Rescan()
		{
			_front = _base - 2;
			for (int y = _base - 3; y >= MinTopRow; y--)
			{
				if (Predicates.IsSolid(_col - 1, y) || Predicates.IsSolid(_col, y) || Predicates.IsSolid(_col + 1, y)) break;
				_front = y;
			}
			// 排水道顶:从主井顶下面几行往上找连着不实心的最高一行(排水道里有结块/塞子,从井底往上扫会停在塞子那儿,11-30 左算成 1338、右 1639)
			for (int s = 0; s < 2; s++)
			{
				_drainTop[s] = _base - 3;
				int from = System.Math.Min(_base - 4, _front + 6);
				while (from < _base - 4 && Predicates.IsSolid(DrainX(s), from)) from++;
				for (int y = from; y >= MinTopRow; y--)
				{
					if (Predicates.IsSolid(DrainX(s), y)) break;
					_drainTop[s] = y;
				}
			}
			_ropeTop = int.MaxValue;
			for (int y = _base; y >= _front; y--) { if (IsRope(_col, y)) _ropeTop = y; else if (_ropeTop != int.MaxValue) break; }
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome; Reason = reason;
			_ph = outcome == "done" ? Ph.Done : Ph.Idle;
			DiagLog.Write($"[skyelev] {outcome} {reason} 主井到{_front}行 挖{_mined} 绳{_ropes} 墙{_walls} 火把{_torches} 凿口{_tapsMade}");
			Chatter.Say($"[天空直通车] {(outcome == "done" ? "通了" : outcome)} {reason}", outcome == "done" ? (byte)120 : (byte)255, 220, 120);
		}

		// ===== 每帧 =====
		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) { if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop(); _ph = Ph.Travel; _navTries = 0; return; }
			_frames++;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			switch (_ph)
			{
				case Ph.Travel:
				{
					if (System.Math.Abs(cx - _col) <= 1 && System.Math.Abs(cy - _base) <= 1 && p.velocity.Y == 0f)
					{
						if (RecedingNav.Active) RecedingNav.Stop();
						Rescan();
						_ph = _front < _base - 4 && _ropeTop != int.MaxValue && _ropeTop < _base - 4 ? Ph.Climb : Ph.Work; _climbStall = 0;
						DiagLog.Write($"[skyelev] 到井底了 主井已经到{_front}行 → {_ph}");
						return;
					}
					if (OnRope(p) && System.Math.Abs(cx - _col) <= 1) { _ph = Ph.Climb; return; }
					if (RecedingNav.Active) return;
					if (ItemUseCoordinator.IsActive) return;   // 正在挖入口那一格:等它挖完(11-30 没等,6 次寻路机会一下用光)
					// 到入口附近了:入口那三行(主井三列)被掉下来的块堵了就先挖通(11-30 泥沙把井底堵成一格宽,人进不去)
					// 上面一整根泥沙柱会一格格往下补:一直挖到通,不算寻路次数(最多 EntranceMax 格);通了就直接横着走进主井,不再寻路
					if (System.Math.Abs(cx - _col) <= 7 && System.Math.Abs(cy - _base) <= 3 && !ItemUseCoordinator.IsActive)
					{
						int tp = ClearWay.PickSlot(p);
						bool blocked = false;
						if (tp >= 0)
							for (int ey = _base; ey >= _base - 2; ey--)
								for (int ex = _col - 1; ex <= _col + 1; ex++)
								{
									if (!Predicates.IsWall(ex, ey)) continue;
									blocked = true;
									if (!Reach.CanMineWith(p, ex, ey, p.inventory[tp])) continue;
									if (++_entranceMined > EntranceMax) { Finish("stuck", $"井底入口挖了 {EntranceMax} 格还在往下掉东西"); return; }
									if (_entranceMined % 10 == 1) DiagLog.Write($"[skyelev] 井底入口 ({ex},{ey}) 被堵了(type={Main.tile[ex, ey].TileType}),挖开(第 {_entranceMined} 格)");
									ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = ex, TargetWy = ey, Slot = tp, Strict = true });
									return;
								}
						// 堵着但够不着:往入口那边挪(别交给寻路,它觉得已经到了,一下把次数用光)
						if (blocked && p.velocity.Y == 0f && System.Math.Abs(cx - _col) > 1) { if (cx < _col) p.controlRight = true; else p.controlLeft = true; return; }
						if (!blocked && cy == _base && p.velocity.Y == 0f)
						{
							// 入口通了:横着走进去
							if (cx < _col) p.controlRight = true; else if (cx > _col) p.controlLeft = true;
							return;
						}
					}
					if (++_navTries > 6) { Finish("stuck", $"走不到井底({_col},{_base}):{RecedingNav.LastStop}"); return; }
					// 前两次走井底;不成就走到入口旁边(从人来的那一侧,离绳 5 格),到了再挖进去
					int side = cx >= _col ? 1 : -1;
					int gx = _navTries <= 2 ? _col : _col + side * 5;
					DiagLog.Write($"[skyelev] 走去{(gx == _col ? "井底" : "井底旁边")}({gx},{_base}) 人({cx},{cy}) 第{_navTries}次");
					RecedingNav.Start(gx, _base, RecedingNav.Mode.Stand);
					return;
				}
				case Ph.Climb:
				{
					// 顺着绳爬到头顶贴着主井最高一行
					if (!OnRope(p) && p.velocity.Y == 0f && cy >= _base - 1) { p.controlUp = true; }
					if (cy - 2 <= _front + 1 || cy - 2 <= _ropeTop) { _ph = Ph.Work; return; }
					// 路过的那几行井壳有缺口:停下来补(交给 Work)
					if (ShellNeed(System.Math.Min(_base - 3, cy + 4), System.Math.Max(_front, cy - 6)).Count > 0) { _ph = Ph.Work; DiagLog.Write($"[skyelev] 爬到 {cy} 行,这一段井壳有缺口,先补"); return; }
					if (cy == _lastCy) { if (++_climbStall > 120) { _ph = Ph.Work; DiagLog.Write($"[skyelev] 爬不动了 在{cy}行,就地接着干"); return; } }
					else _climbStall = 0;
					_lastCy = cy;
					Center(p);
					p.controlUp = true;
					return;
				}
				case Ph.Work:
					Work(p, cx, cy);
					return;
			}
		}

		// 挂在绳上:左右别乱飘,对准绳那一列
		static void Center(Player p)
		{
			float want = _col * 16f + 8f;
			if (p.Center.X < want - 3f) p.controlRight = true;
			else if (p.Center.X > want + 3f) p.controlLeft = true;
		}

		// 主井挖开的那段里出现液体 = 漏了:每秒记一次在哪(找漏点用)
		static void LeakWatch()
		{
			if (Main.GameUpdateCount - _leakLogAt < 60) return;
			for (int y = _front; y <= _base - 3; y++)
				for (int x = _col - 1; x <= _col + 1; x++)
				{
					var t = Main.tile[x, y];
					if (t.LiquidAmount == 0 || Predicates.IsSolid(x, y)) continue;
					_leakLogAt = Main.GameUpdateCount;
					var sb = new StringBuilder();
					for (int dx = -4; dx <= 4; dx++) { var n = Main.tile[x + dx, y]; sb.Append(Predicates.IsSolid(x + dx, y) ? '#' : n.LiquidAmount > 0 ? (n.LiquidType == LiquidID.Lava ? 'L' : n.LiquidType == LiquidID.Honey ? 'H' : 'W') : '.'); }
					DiagLog.Write($"[skyelev] 主井里有液体 ({x},{y}) {t.LiquidAmount}{(t.LiquidType == LiquidID.Lava ? "岩浆" : t.LiquidType == LiquidID.Honey ? "蜂蜜" : "水")} 这一行[{sb}] 主井顶 {_front}");
					return;
				}
		}

		// 【排水道下面堵了】(11-30 实测:左排水道中间有个塞子,上面一直积岩浆积到 493 行,从凿口倒灌,一直等):
		// 哪一侧排水道在干活高度附近有液体,就从主井顶往下找这根液柱下面第一个实心格(塞子);人顺着绳往下爬到够得着,挖开它,液体接着往下流
		// 【维护(挖排水道塞子)】(11-30 主播:"只在液体不流动的时候去维护,维护就全部维护,不要挖一下就跑"):
		//   1 两条排水道里的液体总量连着 StillChecks 次(每秒一次)基本不变 = 不流了,才去
		//   2 一趟把两条排水道里"上面积着液体"的塞子从上往下全挖完,路过的主井墙缺口顺手补上,全做完才回去接着往上挖
		static bool _maint;
		static (int s, int y) _plugDive = (-1, -1);
		static uint _plugCheckAt;
		static int _stillCount, _lastDrainLiquid = -1;
		const int StillChecks = 3;
		// 【液体在不在流:逐格比】(11-30 主播:"检测液体流动不太对,蜂蜜流速很慢")。以前比总量:液体在排水道里往下流只是挪格子,
		// 总量几乎不变,流着也当静止;蜂蜜慢更明显。现在记每一格的量,和上次逐格比,差的绝对值加起来
		static byte[] _drainSnap;
		static int DrainLiquid() { int sum = 0; var cur = DrainSnapshot(); foreach (var b in cur) sum += b; return sum; }
		static byte[] DrainSnapshot()
		{
			int n = System.Math.Max(0, _base - 4 - _front + 1);
			var a = new byte[n * 2];
			for (int s = 0; s < 2; s++)
				for (int i = 0; i < n; i++)
				{
					int y = _front + i;
					if (Predicates.InBounds(DrainX(s), y)) a[s * n + i] = Main.tile[DrainX(s), y].LiquidAmount;
				}
			return a;
		}
		static int SnapDiff(byte[] a, byte[] b)
		{
			if (a == null || b == null || a.Length != b.Length) return int.MaxValue;
			int d = 0;
			for (int i = 0; i < a.Length; i++) d += System.Math.Abs(a[i] - b[i]);
			return d;
		}
		// 两条排水道里最上面一个"上面积着液体"的塞子(从 fromY 往下找);没有 (-1,-1)
		static (int s, int y) NextPlug(int fromY)
		{
			(int s, int y) best = (-1, -1);
			for (int s = 0; s < 2; s++)
			{
				int x = DrainX(s);
				for (int y = System.Math.Max(fromY, _front); y <= _base - 4; y++)
				{
					if (!IsPlug(x, y) || _skip.Contains((x, y))) continue;
					if (Main.tile[x, y - 1].LiquidAmount < 64) continue;
					if (best.s < 0 || y < best.y) best = (s, y);
					break;
				}
			}
			return best;
		}
		// 11-30 主播:"走一半又下去排水" —— 只在 ①某条排水道液面积到干活高度附近(挡着往那边放液体)②人在主井顶干活的位置
		// ③上次维护完过了 60 秒、主井又往上挖了 10 行 时才去
		static uint _maintDoneAt;
		static int _maintDoneFront = int.MaxValue;
		static void FindRemotePlug(Player p)
		{
			if (_maint || Main.GameUpdateCount - _plugCheckAt < 120) return;
			_plugCheckAt = Main.GameUpdateCount;
			if (ActExecutor.OriginCy(p) - 2 > _front + 3) { _stillCount = 0; return; }
			if (_maintDoneAt != 0 && (Main.GameUpdateCount - _maintDoneAt < 3600 || _maintDoneFront - _front < 10)) return;
			bool blocking = false;
			for (int s = 0; s < 2 && !blocking; s++)
				for (int y = _front - 2; y <= _front + 6 && !blocking; y++)
					blocking = Predicates.InBounds(DrainX(s), y) && !Predicates.IsSolid(DrainX(s), y) && Main.tile[DrainX(s), y].LiquidAmount >= 128;
			if (!blocking) { _stillCount = 0; return; }
			var snap = DrainSnapshot();
			int liq = 0; foreach (var b in snap) liq += b;
			bool still = SnapDiff(snap, _drainSnap) <= 8;   // 2 秒里几乎每一格都没变
			_drainSnap = snap; _lastDrainLiquid = liq;
			_stillCount = still ? _stillCount + 1 : 0;
			if (_stillCount < StillChecks) return;
			var first = NextPlug(_front);
			if (first.s < 0) return;
			_maint = true; _plugDive = first;
			DiagLog.Write($"[skyelev] 排水道里的液体不流了({liq}),下去维护:先挖 {(first.s == 0 ? "左" : "右")}排水道 ({DrainX(first.s)},{first.y})");
			Chatter.Say("[天空直通车] 排水道堵了,下去维护", 255, 220, 120);
		}
		static bool DivePlug(Player p, int cy)
		{
			if (!_maint) return false;
			_waitFrames = 0; _dryFrames = 0;   // 维护这段时间不算等液体
			if (ItemUseCoordinator.IsActive) return true;
			int pick = ClearWay.PickSlot(p);
			if (pick < 0) { _maint = false; return false; }
			// 路过的主井墙缺口顺手补(岩浆格先不管)
			for (int y = System.Math.Max(_front, cy - 6); y <= System.Math.Min(_base - 3, cy + 4); y++)
				for (int s2 = 0; s2 < 2; s2++)
				{
					int wx = WallX(s2);
					if (Predicates.IsSolid(wx, y) || Predicates.IsLava(wx, y) || _skip.Contains((wx, y))) continue;
					if (SealCell(p, wx, y, "墙")) return true;
				}
			if (_plugDive.s >= 0 && !Predicates.IsSolid(DrainX(_plugDive.s), _plugDive.y))
			{
				DiagLog.Write($"[skyelev] 排水道塞子 ({DrainX(_plugDive.s)},{_plugDive.y}) 挖开了");
				_plugDive = NextPlug(_plugDive.y);
			}
			if (_plugDive.s < 0)
			{
				_maint = false; _stillCount = 0; _maintDoneAt = Main.GameUpdateCount; _maintDoneFront = _front;
				DiagLog.Write("[skyelev] 维护做完了,回去接着挖");
				return false;
			}
			int x = DrainX(_plugDive.s), py = _plugDive.y;
			if (Reach.CanMineWith(p, x, py, p.inventory[pick])) { Job(x, py, pick, "结块"); return true; }
			if (OnRope(p) && cy < py + 3 && IsRope(_col, cy + 1)) { Center(p); p.controlDown = true; p.controlUp = false; return true; }
			DiagLog.Write($"[skyelev] 排水道塞子 ({x},{py}) 够不着(人在 {cy} 行),跳过");
			_skip.Add((x, py));
			_plugDive = NextPlug(py);
			return true;
		}

		// 【接漏】(11-30:一格蜂蜜从主井顶漏进来,顺着绳一路往下掉):主井最上面 3 行里出现液体,立刻在液体下面那一行垫层
		// (主井顶退到垫层下面),液体被接住,之后按"液体在主井顶上面"的规矩凿口放进排水道
		static void CatchLeak()
		{
			if (_underlayRow >= 0) return;
			for (int y = _front + 2; y >= _front; y--)
				for (int x = _col - 1; x <= _col + 1; x++)
				{
					if (!Predicates.InBounds(x, y) || Predicates.IsSolid(x, y) || Main.tile[x, y].LiquidAmount == 0) continue;
					int u = y + 1;
					if (u > _base - 3) return;
					bool lavaRow = false;
					for (int ux = _col - 1; ux <= _col + 1; ux++) lavaRow |= Predicates.IsLava(ux, u);
					if (lavaRow) return;
					_underlayRow = u; _front = u + 1; _dryFrames = 0; _underlays++;
					if (_ropeTop != int.MaxValue && _ropeTop < _front) _ropeTop = _front;
					DiagLog.Write($"[skyelev] 主井顶 ({x},{y}) 漏进来液体 {Main.tile[x, y].LiquidAmount},在 {u} 行垫一层接住");
					return;
				}
		}

		static void Work(Player p, int cx, int cy)
		{
			LeakWatch();
			FindRemotePlug(p);
			if (_cur.x >= 0 && !ItemUseCoordinator.IsActive && !_fast) { ReadJob(); _cur = (-1, -1, ""); }
			if (DivePlug(p, cy)) return;
			CatchLeak();
			// 人不在井边了(死了秒复活在出生点、被传走;11-30 实测秒复活那一帧 p.dead 都看不到):走回井底
			if (!OnRope(p) && p.velocity.Y == 0f && (System.Math.Abs(cx - _col) > 3 || cy > _base + 2))
			{
				if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
				_ph = Ph.Travel; _navTries = 0; _cur = (-1, -1, ""); _fast = false;
				DiagLog.Write($"[skyelev] 人在({cx},{cy}),不在井边,走回井底");
				return;
			}
			if (ItemUseCoordinator.IsActive) { HoldStill(p, cy); return; }
			if (FastTick(p)) { HoldStill(p, cy); return; }
			if (_cur.x >= 0) { ReadJob(); _cur = (-1, -1, ""); }

			// 沾到液体了:主井漏了。岩浆/微光往下躲开(落到井底再说),水/蜂蜜照干
			if (p.lavaWet || p.shimmerWet)
			{
				p.controlDown = true; p.controlUp = false;
				if (_frames % 60 == 0) DiagLog.Write($"[skyelev] 主井里进了{(p.lavaWet ? "岩浆" : "微光")} 人在{cy}行,往下躲");
				_stall = 0;
				return;
			}

			if (Reached()) { Finish("done", $"出来了:主井到 {_front} 行({(_goal > 0 ? $"终点 {_goal}" : "上面是开阔的天空")})"); return; }

			int head = cy - 2;
			// 人离前方太远(掉下去了/被拉下去了):有绳就顺着爬上去;绳还没接到这么高(井底上面本来就是空洞)就交给 NextJob 接绳
			if (head > _front + 2 && head > (_ropeTop == int.MaxValue ? _base : _ropeTop) + 1)
			{
				bool ropeOverhead = IsRope(_col, cy - 3);   // 头顶上面那一格有绳才爬得上去(11-30:绳断在头顶,看人头那一格以为能爬,一直按上不动)   // 头顶真有绳才爬(绳被烧断时先接绳)
				if (OnRope(p) && ropeOverhead && ShellNeed(System.Math.Min(_base - 3, cy + 6), System.Math.Max(_front - 1, cy - 8)).Count == 0) { Center(p); p.controlUp = true; return; }
				bool ropeAbove = IsRope(_col, cy - 3);
				if (ropeAbove && p.velocity.Y == 0f) { Center(p); p.controlUp = true; return; }
				if (p.velocity.Y == 0f && (cy > _base + 1 || System.Math.Abs(cx - _col) > 1)) { _ph = Ph.Travel; _navTries = 0; return; }
			}

			if (NextJob(p, cx, cy)) { _stall = 0; return; }
			HoldStill(p, cy);
			if (++_stall > 60 * 30) { Finish("stuck", $"半分钟没活可干:{_waitWhy}"); }
		}

		static void HoldStill(Player p, int cy)
		{
			if (!OnRope(p)) return;
			Center(p);
			// 绳上不按上下就挂着不动
		}

		// ===== 选下一件事(一次一格,ItemUseCoordinator 做)=====
		static bool NextJob(Player p, int cx, int cy)
		{
			int r = _front - 1;   // 主井下一行
			int pick = ClearWay.PickSlot(p);
			if (pick < 0) { Finish("no_item", "镐不见了"); return true; }

			// 0 井底(第一次):身子那三行主井两侧清开、排水道底封上
			if (_front >= _base - 2)
				for (int y = _base; y >= _base - 2; y--)
					for (int x = _col - 1; x <= _col + 1; x++)
						if (MineIfNeeded(p, x, y, pick, "井底")) return true;
			// 1 墙和管壁(够得着的,能贴上的先放):主井两侧墙、排水道底、排水道外侧(洞里那一段要围成管子)
			if (BuildShell(p, cy)) return true;
			// 1.5 主井里掉进来的块(FTW 挖灰烬塌下来的灰烬球落地变回灰烬块,11-30 实测卡在人头顶,人一直按上爬不动):够得着就挖掉
			for (int y = System.Math.Max(_front, cy - 6); y <= System.Math.Min(_base - 3, cy + 4); y++)
				for (int x = _col - 1; x <= _col + 1; x++)
					if (Predicates.IsWall(x, y) && !IsRope(x, y) && !IsTorch(x, y) && !_skip.Contains((x, y)) && Reach.CanMineWith(p, x, y, p.inventory[pick]))
					{
						if (_frames % 60 == 0 || _debrisLog != (x, y)) DiagLog.Write($"[skyelev] 主井里掉进来一块 ({x},{y}) type={Main.tile[x, y].TileType},挖掉");
						_debrisLog = (x, y);
						return Job(x, y, pick, "井里碎块");
					}
			// 2 绳:接到主井最高一行(人才上得去);下一根够不着就顺着绳爬到绳顶
			if (PlaceRopes(p)) return true;
			if (_ropeTop != int.MaxValue && _ropeTop > _front + 1 && cy - 2 > _ropeTop - 1 && IsRope(_col, cy - 3) && (OnRope(p) || IsRope(_col, cy - 1)))
			{ Center(p); p.controlUp = true; return true; }
			// 3 火把
			if (PlaceTorch(p, cy)) return true;
			// 4 排水道里的结块(蜂蜜块、酥脆蜂蜜、黑曜石、蜂巢块:液体在排水道里相遇结出来的,主播"蜂蜜块等同于岩浆,优先挖掉,然后排液排走"):
			//   够得着就先挖开,上面积着的液体接着往下流。井壳有缺口时不挖(挖开就放液体)
			if (ClearPlug(p, pick)) return true;
			// 5 排水道超前:手够得着就往上挖(两侧都挖)
			for (int s = 0; s < 2; s++)
				if (ExtendDrain(p, s, pick)) return true;
			// 5 前方的液体
			if (LiquidAhead(r, out int liq, out int lava, out int shim, out (int x, int y) low))
			{
				_dryFrames = 0;
				// 5a 只在主井那三列里、流不出去:在液体最低那一行朝排水道凿口子(井壳下面没缺口才凿)
				if (!ShellGap(out var gap) && Tap(p, low, pick)) return true;
				if (ShellGap(out gap) && _waitFrames % 300 == 0) DiagLog.Write($"[skyelev] 井壳 ({gap.x},{gap.y}) 还没补上,先不放液体");
				// 5b 等它流走
				if (_waitFrames == 0) { _waitBest = liq; DiagLog.Write($"[skyelev] 前方({r}行往上 {LookRows} 行)有液体 {liq}(岩浆{lava} 微光{shim}),等它流进排水道"); }
				_waitFrames++;
				if (liq < _waitBest) { _waitBest = liq; _waitFrames = 1; }
				if (AheadStillFlowing()) _waitFrames = 1;   // 格子里的量还在变(蜂蜜流得慢)= 还在流,接着等
				_waitWhy = $"前方液体 {liq}(岩浆{lava} 微光{shim}) 最低在({low.x},{low.y})";
				// 【等的时候先挖上面】(11-30 主播:"等待期间可以继续挖掉上半部分"):r 行(主井三列)还整行实心(没挖或垫层)时,
				// 它挡在主井和上面之间,上面 1~3 行的普通方块挖开了也漏不进主井;上面挖空了液体往排水道流的路也宽。液体源块不碰
				if (AheadDig(p, r, pick)) return true;
				if (_waitFrames < SettleFrames) return true;
				// 5c 流不动了:剩的少又不是岩浆/微光就接着挖;岩浆/微光要有保护
				// 岩浆一点都不能进主井:绳碰岩浆就烧(11-30 实测:测试角色岩浆免疫,"有保护就接着挖"把 128 岩浆放进主井,绳全烧了人掉回井底)。
				// 只放过流不动的一丁点(≤ TinyLava),还得身上有黑曜石皮/岩浆免疫;烧掉的绳 PlaceRopes 会补
				bool protectedFromLava = p.lavaImmune || p.HasBuff(BuffID.ObsidianSkin);
				bool safe = lava == 0 && shim == 0 ? liq <= TinyLiquid * 3
					: shim == 0 && lava <= TinyLava && (protectedFromLava || System.Math.Abs(low.x - _col) > 1);   // 主井三列外的一丁点岩浆流不动也流不过来(11-30 (2596,492) 剩 21)
				if (!safe)
				{
					// 流不走多半是排水道下面堵了:有积着液体的塞子就先下去维护,回来接着放(11-30:蜂蜜池流不下去,超时先到报停了)
					var plug = NextPlug(_front);
					if (plug.s >= 0)
					{
						_maint = true; _plugDive = plug; _waitFrames = 0;
						DiagLog.Write($"[skyelev] 前方液体流不走,排水道 ({DrainX(plug.s)},{plug.y}) 堵着,先下去维护");
						return true;
					}
					string need = lava > 0 && !(p.lavaImmune || p.HasBuff(BuffID.ObsidianSkin)) ? ",身上没有黑曜石皮(喝一瓶黑曜石皮药水再续挖)" : "";
					Finish("liquid_stuck", $"前方液体流不走:{_waitWhy}{need}{DrainNote()}");
					return true;
				}
				DiagLog.Write($"[skyelev] 前方还剩液体 {liq}(岩浆{lava}),流不动了,{(lava > 0 ? "有岩浆保护," : "")}接着挖");
			}
			_waitFrames = 0;
			// 垫层没垫完:先垫完再说(垫层那一行不能当主井挖)
			if (_underlayRow >= 0) return Underlay(p, pick, _underlayRow - 1);
			// 【会掉的块】(沙、泥沙、雪泥…;FTW 里灰烬也塌):主井三列里 r 行往上几行有这种块,趁 r 行还实心,从最下面那块开始挖,
			// 上面的掉下来落在 r 行上,再挖,直到不再掉;r 行最后挖。11-30 实测:挖了 1000 多行,泥沙一路掉到井底把入口堵死
			for (int x = _col - 1; x <= _col + 1; x++)
			{
				if (!Predicates.IsSolid(x, r)) continue;
				for (int y = r - 1; y >= r - 4; y--)
				{
					if (!Predicates.IsSolid(x, y)) continue;
					if (!Falls(x, y)) break;   // 最下面那块不会掉:上面的也掉不下来(有它垫着)
					if (_skip.Contains((x, y)) || !Reach.CanMineWith(p, x, y, p.inventory[pick])) break;
					if (_frames % 30 == 0) DiagLog.Write($"[skyelev] 主井上面 ({x},{y}) 是会掉的块 type={Main.tile[x, y].TileType},趁下面 {r} 行还实心先挖");
					return Job(x, y, pick, "主井");
				}
			}
			if (OpportunisticTap(p, pick)) return true;
			// 液体在流的时候时有时无:前方要连着 DryFrames 帧都没液体才挖(11-30 实测:流着的岩浆有一帧不在窗口里就挖下去了,漏进主井)
			if (++_dryFrames < DryFrames) { _waitWhy = $"前方刚没液体,再看 {DryFrames - _dryFrames} 帧"; return true; }
			// 6 主井下一行
			if (r < MinTopRow) { Finish("done", $"到顶了(第 {MinTopRow} 行以上是即死线)"); return true; }
			// 【凿口回填】挖 r 之前,r 往上 3 行两侧墙上凿过的口子先补回去(11-30 第二口井:口子一直开着,排水道里流下来的岩浆
			// 从口子倒灌进主井正上方,挖开 r 后一滴滴掉进主井,172 条漏液报警)。口子里是岩浆就等它流走
			for (int y = r - 1; y >= r - 3; y--)
				for (int s = 0; s < 2; s++)
				{
					int wx = WallX(s);
					if (Predicates.IsSolid(wx, y) || !Predicates.InBounds(wx, y)) continue;
					if (Predicates.IsLava(wx, y)) { _waitWhy = $"凿口({wx},{y})里是岩浆,等它流走再补"; return true; }
					if (SealCell(p, wx, y, "墙")) return true;
				}
			// 挖 r 之前 r 那一行两侧墙必须是实心:排水道里往下流的液体会从缺口横着漏进主井
			for (int s = 0; s < 2; s++)
				if (!Predicates.IsSolid(WallX(s), r))
				{
					if (SealCell(p, WallX(s), r, "墙")) return true;
					if (_waitWhy.Length == 0 || !_waitWhy.Contains("墙")) _waitWhy = $"主井 {r} 行{(s == 0 ? "左" : "右")}墙({WallX(s)},{r})补不上";
					return false;
				}
			for (int x = _col - 1; x <= _col + 1; x++)
				if (MineIfNeeded(p, x, r, pick, "主井")) return true;
			if (!Predicates.IsSolid(_col - 1, r) && !Predicates.IsSolid(_col, r) && !Predicates.IsSolid(_col + 1, r))
			{
				_front = r;
				if ((_base - _front) % 50 == 0) DiagLog.Write($"[skyelev] 主井到 {_front} 行(挖了 {_base - _front} 行) 排水道 左{_drainTop[0]} 右{_drainTop[1]}");
				return true;
			}
			// 7 够不着:往上爬一点
			if (OnRope(p) && cy - 2 > _front) { Center(p); p.controlUp = true; return true; }
			_waitWhy = $"主井 {r} 行挖不到(人在 {cy} 行)";
			return false;
		}

		static bool Reached()
		{
			if (_goal > 0) return _front <= _goal;
			if (_front > Main.worldSurface) return false;
			for (int y = _front - 1; y >= _front - SkyOpenRows; y--)
				for (int x = _col - 1; x <= _col + 1; x++)
				{
					if (!Predicates.InBounds(x, y)) return true;
					if (Predicates.IsSolid(x, y) || Main.tile[x, y].LiquidAmount > 0) return false;
				}
			return true;
		}

		// 前方:主井三列 + 两道墙,r 往上 LookRows 行(含 r)。挖 r 会放出来的液体:这些格里不实心的液体,和主井 r 行实心格里藏着的
		// 【挖 r 行会放进来的液体】(11-30 主播:"头顶有方块挡住就能挖")。只算真会进主井的:
		//   1 r 行主井三列里的液体源块(酥脆蜂蜜/存着液体的块):液体存在块里不会自己流,挖它本身才放出来 —— 只在要挖它这一行才管
		//   2 能流到 r 行主井格的自由液体:从 r 行主井格(洞里本来就空的)和它们正上方那一格出发,顺着不实心的格往上、往两边找
		//     (框 c±6、r-10..r,不往 r 行以下走);被方块隔开、流不过来的不管(11-30:1501 那摊岩浆隔着几层,以前照样等到超时停下)
		static readonly Dictionary<(int, int), int> _aheadCells = new(), _aheadPrev = new();
		static uint _aheadCmpAt;
		// 前方液体格和上次比(半秒一次):有变化 = 还在流
		static bool AheadStillFlowing()
		{
			if (Main.GameUpdateCount - _aheadCmpAt < 30) return false;
			_aheadCmpAt = Main.GameUpdateCount;
			int d = 0;
			foreach (var kv in _aheadCells) d += System.Math.Abs(kv.Value - (_aheadPrev.TryGetValue(kv.Key, out int v) ? v : 0));
			foreach (var kv in _aheadPrev) if (!_aheadCells.ContainsKey(kv.Key)) d += kv.Value;
			_aheadPrev.Clear(); foreach (var kv in _aheadCells) _aheadPrev[kv.Key] = kv.Value;
			return d > 4;
		}
		static bool LiquidAhead(int r, out int total, out int lava, out int shim, out (int x, int y) lowest)
		{
			total = lava = shim = 0; lowest = (-1, -1);
			_aheadCells.Clear();
			int tl = 0, tv = 0, ts = 0; (int x, int y) lo = (-1, -1);
			void Count(int x, int y, int amt, bool isLava, bool isShim)
			{
				_aheadCells[(x, y)] = amt;
				tl += amt; if (isLava) tv += amt; else if (isShim) ts += amt;
				if (lo.y < y || lo.y == y && System.Math.Abs(x - _col) > System.Math.Abs(lo.x - _col)) lo = (x, y);
			}
			// 源块看 r 行和 r-1 行(11-30:垫层一垫,r 行就是垫层自己,上面 1501 那几块酥脆蜂蜜没看见,直接把垫层挖了,来回 179 次)
			// 挡路的源块:r 行的;r 行刚垫了垫层时垫层正上面那一行的(不然垫层一挖它就到 r 行,又得垫,来回垫了 179 次)。
			// 再往上的不挡路,交给 OpportunisticTap 顺手处理(11-30:r-2 那块算挡路,排水道没挖到那一行,干等到超时)
			bool underlaidR = _lastUnderlayRow == r;
			foreach (int sy in underlaidR ? new[] { r, r - 1 } : new[] { r })
				for (int x = _col - 1; x <= _col + 1; x++)
				{
					if (!Predicates.InBounds(x, sy) || !Predicates.IsSolid(x, sy)) continue;
					var t = Main.tile[x, sy];
					if (IsHoney(x, sy) || t.LiquidAmount > 0)
						Count(x, sy, t.LiquidAmount > 0 ? t.LiquidAmount : 255,
							t.LiquidAmount > 0 ? t.LiquidType == LiquidID.Lava : true, t.LiquidAmount > 0 && t.LiquidType == LiquidID.Shimmer);
				}
			var seen = new HashSet<(int, int)>();
			var q = new Queue<(int x, int y)>();
			// r 行主井格当成已经挖开了(11-30:垫上块就看不见液体、挖掉块又看见,垫层和挖掘来回打了 2667 次)
			for (int x = _col - 1; x <= _col + 1; x++)
				if (Predicates.InBounds(x, r) && seen.Add((x, r))) q.Enqueue((x, r));
			while (q.Count > 0 && seen.Count < 400)
			{
				var (x, y) = q.Dequeue();
				var t = Main.tile[x, y];
				if (t.LiquidAmount > 0) Count(x, y, t.LiquidAmount, t.LiquidType == LiquidID.Lava, t.LiquidType == LiquidID.Shimmer);
				// 反着液体的流向找:液体只会往下、横着流,所以从主井格往回只走上、左、右(11-30:以前也往下走,
				// 等于当液体会往上流,把和 r 行同高、隔着要补的墙的岩浆 (2596,1028) 算成挡路)
				foreach (var (dx, dy) in new[] { (0, -1), (-1, 0), (1, 0) })
				{
					int nx = x + dx, ny = y + dy;
					if (ny > r || ny < r - 10 || nx < _col - 6 || nx > _col + 6 || !Predicates.InBounds(nx, ny)) continue;
					// r 行两侧墙格挖之前一定先补实(墙守卫),不从那儿往外找(11-30:右边洞里 (2596,1028) 的岩浆隔着要补的墙,被算成挡路)
					if (ny == r && System.Math.Abs(nx - _col) >= 2 && !Predicates.IsLava(nx, ny)) continue;
					if (Predicates.IsSolid(nx, ny) || !seen.Add((nx, ny))) continue;
					q.Enqueue((nx, ny));
				}
			}
			total = tl; lava = tv; shim = ts; lowest = lo;
			return total > 0;
		}

		// 液体在主井三列里、旁边是墙:从液体那一格横着朝近的那条排水道凿开(中间的主井格 + 墙),排水道那一侧没满、挖到了那一行才凿
		static bool Tap(Player p, (int x, int y) low, int pick)
		{
			if (low.x < 0 || low.x < _col - 1 || low.x > _col + 1) return false;
			// 【放液体前的硬闸门】(11-30 第二口井:563 行放蜂蜜进右排水道,565 行右墙 (2838,565) 刚好空着,蜂蜜从那儿漏回主井):
			// 放液体那一行往下 20 行,主井两侧墙都得是实心(缺的先补),不然不放
			if (!WallsSealedBelow(p, low.y, out bool sealing)) return sealing;
			// 【液体压在主井顶上】(主播:"蜂蜜块下面垫一层方块,然后左右两侧挖开,让它流走"):液体就在主井最顶那一行正上方,
			// 先把主井最顶那一行垫成实心(绳顶那一格先挖掉绳),液体和主井隔开,下一帧再在液体那一行朝排水道凿口子
			if (_underlayRow >= 0 || low.y >= _front - 1) return Underlay(p, pick, low.y);
			// 液体源是块、下面是空的(浮在洞里)、手够不着:垫层往上挪一行(主井顶上面那一行两侧墙实心、在液体源下面)人就能多爬一行够着
			// (11-30 实测:酥脆蜂蜜洞里浮着一块 (2591,1506),垫层在 1510,人够不着 1506,停了)
			if (Predicates.IsSolid(low.x, low.y) && !Reach.CanMineWith(p, low.x, low.y, p.inventory[pick])
				&& low.y < _front - 1 && Predicates.IsSolid(WallX(0), _front - 1) && Predicates.IsSolid(WallX(1), _front - 1)
				&& !(Predicates.IsSolid(_col - 1, _front - 1) && Predicates.IsSolid(_col, _front - 1) && Predicates.IsSolid(_col + 1, _front - 1)))
				return Underlay(p, pick, low.y, _front - 1);
			int pref = low.x > _col ? 1 : low.x < _col ? 0 : (_drainTop[1] <= _drainTop[0] ? 1 : 0);
			foreach (int s in new[] { pref, 1 - pref })
			{
				if (_drainFull[s] || _drainTop[s] > low.y) continue;
				if (DrainLevel(s) <= low.y + 1) { _drainFull[s] = true; DiagLog.Write($"[skyelev] {(s == 0 ? "左" : "右")}排水道满到 {DrainLevel(s)} 行,不往这边放"); continue; }
				int dir = Side(s);
				bool open = true;
				for (int x = low.x + dir; dir > 0 ? x <= WallX(s) : x >= WallX(s); x += dir)
				{
					if (!Predicates.IsSolid(x, low.y)) continue;
					open = false;
					if (_skip.Contains((x, low.y))) break;
					if (!Reach.CanMineWith(p, x, low.y, p.inventory[pick])) break;
					if (_taps.Add((x, low.y))) { _tapsMade++; DiagLog.Write($"[skyelev] 主井里的液体源({low.x},{low.y})碰不到排水道,朝{(s == 0 ? "左" : "右")}凿口子 ({x},{low.y})"); }
					return Job(x, low.y, pick, "凿口");
				}
				// 口子通了、下面封着:液体源是块(酥脆蜂蜜/存液体的块)就这时候挖它,漏出来的横着流进排水道。
				// 【下面必须有一整行封口】(主井三列 + 两侧墙都实心,在液体源和主井顶之间):11-30 实测没查这个,
				// 先挖了浮在洞里的 (2591,1506),下面三行是空的,岩浆直接掉进主井
				if (open && Predicates.IsSolid(low.x, low.y) && !SealedBelow(low.y)) return Underlay(p, pick, low.y);
				if (open && Predicates.IsSolid(low.x, low.y) && !_skip.Contains(low) && Reach.CanMineWith(p, low.x, low.y, p.inventory[pick]))
				{
					DiagLog.Write($"[skyelev] 液体源块({low.x},{low.y}) type={Main.tile[low.x, low.y].TileType} 下面垫着、旁边通着{(s == 0 ? "左" : "右")}排水道,挖开放液体");
					return Job(low.x, low.y, pick, "液体源");
				}
			}
			return false;
		}

		// 【垫层】先"认账":主井顶立刻退到垫层下面一行(_underlayRow 不再算主井,清碎块那一步就不会把刚垫上的块当成掉进来的挖掉,
		// 11-30 实测两边来回打架),再把那一行的绳/火把挖掉(走 ItemUseCoordinator)、补成实心
		static int _underlayRow = -1, _lastUnderlayRow = -1;
		// 【顺手处理】上面一两行主井三列里的源块:下面已经封口、排水道挖到了那一行、够得着,就凿口挖掉;条件不够就不管(不挡路)
		static bool OpportunisticTap(Player p, int pick)
		{
			int r = _front - 1;
			for (int sy = r - 1; sy >= r - 2; sy--)
				for (int x = _col - 1; x <= _col + 1; x++)
				{
					if (!Predicates.IsSolid(x, sy) || !(IsHoney(x, sy) || Main.tile[x, sy].LiquidAmount > 0) || _skip.Contains((x, sy))) continue;
					if (!SealedBelow(sy) || !Reach.CanMineWith(p, x, sy, p.inventory[pick])) continue;
					if (_drainTop[0] > sy && _drainTop[1] > sy) continue;
					if (ShellGap(out _)) return false;
					if (Tap(p, (x, sy), pick)) return true;
				}
			return false;
		}
		static bool WallsSealedBelow(Player p, int y0, out bool sealing)
		{
			sealing = false;
			for (int y = y0 + 1; y <= System.Math.Min(_base - 3, System.Math.Max(_front, y0) + 20); y++)
				for (int s = 0; s < 2; s++)
				{
					int wx = WallX(s);
					if (Predicates.IsSolid(wx, y)) continue;
					if (!Predicates.IsLava(wx, y) && SealCell(p, wx, y, "墙")) { sealing = true; return false; }
					_waitWhy = $"放液体前墙 ({wx},{y}) 要先补上";
					return false;
				}
			return true;
		}

		// 液体源那一行往下到主井顶之间有没有一整行封口:主井三列和两侧墙都实心
		static bool SealedBelow(int srcY)
		{
			for (int y = srcY + 1; y <= _front; y++)
			{
				bool all = true;
				for (int x = _col - 2; x <= _col + 2 && all; x++) all = Predicates.IsSolid(x, y);
				if (all) return true;
			}
			return false;
		}

		static bool Underlay(Player p, int pick, int srcY, int row = -1)
		{
			if (_underlayRow < 0)
			{
				// 默认垫在主井最顶那一行;主井顶上面那一行本来就有空格(洞)、两侧墙实心、在液体源下面:垫那一行(人能多爬一行)
				int u = row >= 0 ? row : _front;
				if (row < 0 && srcY < _front - 1 && Predicates.IsSolid(WallX(0), _front - 1) && Predicates.IsSolid(WallX(1), _front - 1)
					&& !(Predicates.IsSolid(_col - 1, _front - 1) && Predicates.IsSolid(_col, _front - 1) && Predicates.IsSolid(_col + 1, _front - 1)))
					u = _front - 1;
				_underlayRow = u;
				_front = _underlayRow + 1; _dryFrames = 0;
				if (_ropeTop != int.MaxValue && _ropeTop < _front) _ropeTop = _front;
				_underlays++;
				DiagLog.Write($"[skyelev] 液体源压在主井顶上,垫层定在 {_underlayRow} 行,主井顶退到 {_front} 行");
			}
			int y = _underlayRow;
			// 人身子占着垫层那一行(爬上去了):顺着绳往下退两行再垫(11-30 player_in_the_way)
			int head = (int)(p.position.Y / 16f), feet = ActExecutor.OriginCy(p);
			if (head <= y && feet >= y || feet < y)   // 身子压着垫层那一行,或者整个人在垫层上面
			{
				if (OnRope(p)) { Center(p); p.controlDown = true; p.controlUp = false; }
				_waitWhy = $"人挡着垫层 {y} 行,往下退";
				return true;
			}
			for (int x = _col - 1; x <= _col + 1; x++)
			{
				if (Predicates.IsSolid(x, y)) continue;
				if (IsRope(x, y) || IsTorch(x, y) || Predicates.IsClutter(x, y))
				{
					if (Reach.CanMineWith(p, x, y, p.inventory[pick])) return Job(x, y, pick, "垫层杂物");
					_waitWhy = $"垫层({x},{y})上的绳/火把够不着"; return false;
				}
				if (Predicates.IsLava(x, y)) { _waitWhy = $"垫层({x},{y})已经是岩浆了,放不进方块"; return false; }
				if (SealCell(p, x, y, "垫层")) return true;
				_waitWhy = $"垫层({x},{y})放不上"; return false;
			}
			// 一整行垫上了
			_lastUnderlayRow = y;
			_underlayRow = -1;
			while (_ropeTop != int.MaxValue && _ropeTop <= _base && !IsRope(_col, _ropeTop)) _ropeTop++;
			if (_ropeTop > _base) _ropeTop = int.MaxValue;
			DiagLog.Write($"[skyelev] 垫层({_col - 1}~{_col + 1},{y}) 垫好了,接着朝排水道放液体");
			return true;
		}

		// 这条排水道里液体积到哪一行(从底往上连着有液体的最高一行;没积 = 底下一行)
		static int DrainLevel(int s)
		{
			int x = DrainX(s), lvl = _base - 3;
			for (int y = _base - 4; y >= _drainTop[s]; y--)
			{
				var t = Main.tile[x, y];
				if (Predicates.IsSolid(x, y) || t.LiquidAmount >= 128) lvl = y; else break;
			}
			return lvl;
		}

		static string DrainNote() =>
			$";排水道 左到{_drainTop[0]}行{(_drainBlocked[0] ? "(挖不动了)" : "")}{(_drainFull[0] ? "(满了)" : "")} 液面{DrainLevel(0)},右到{_drainTop[1]}行{(_drainBlocked[1] ? "(挖不动了)" : "")}{(_drainFull[1] ? "(满了)" : "")} 液面{DrainLevel(1)}";

		static bool ExtendDrain(Player p, int s, int pick)
		{
			if (_drainBlocked[s]) return false;
			int x = DrainX(s);
			while (_drainTop[s] > MinTopRow && !Predicates.IsSolid(x, _drainTop[s] - 1)) _drainTop[s]--;   // 洞、液体:本来就通
			int y = _drainTop[s] - 1;
			if (y < MinTopRow || y < _front - LookRows - 1) return false;   // 够超前了
			if (!Reach.CanMineWith(p, x, y, p.inventory[pick])) return false;
			if (NearLiquid(x, y) && ShellGap(out var gap))
			{
				_waitWhy = $"{(s == 0 ? "左" : "右")}排水道({x},{y})挨着液体,井壳 ({gap.x},{gap.y}) 还没补上,先不挖开";
				return false;
			}
			if (!DigTable.BreakableBy(x, y, p.inventory[pick].pick) || _skip.Contains((x, y)))
			{
				if (y < _front) { _drainBlocked[s] = true; DiagLog.Write($"[skyelev] {(s == 0 ? "左" : "右")}排水道 ({x},{y}) 挖不动,这一侧不再往上挖"); }
				return false;
			}
			return Job(x, y, pick, "排水道");
		}

		// 排水道里的结块:液体反应出来的块,还有蜂巢块
		// 排水道里(井底封口那一格以上)只该是空的:任何实心格都是塞子(液体反应结的块、掉进来的沙/泥沙/灰烬…)
		static bool IsPlug(int x, int y) => Predicates.InBounds(x, y) && y <= _base - 4 && Predicates.IsSolid(x, y);
		static bool ClearPlug(Player p, int pick)
		{
			int cy = ActExecutor.OriginCy(p);
			for (int s = 0; s < 2; s++)
			{
				int x = DrainX(s);
				for (int y = System.Math.Min(_base - 4, cy + 6); y >= System.Math.Max(_drainTop[s], cy - 8); y--)
				{
					if (!IsPlug(x, y) || _skip.Contains((x, y))) continue;
					if (!Reach.CanMineWith(p, x, y, p.inventory[pick]) || !DigTable.BreakableBy(x, y, p.inventory[pick].pick)) continue;
					if (ShellGap(out var gap)) { _waitWhy = $"排水道({x},{y})有结块,井壳 ({gap.x},{gap.y}) 还没补上,先不挖"; return false; }
					DiagLog.Write($"[skyelev] {(s == 0 ? "左" : "右")}排水道({x},{y})有结块(type={Main.tile[x, y].TileType}),挖开让液体往下流");
					return Job(x, y, pick, "结块");
				}
			}
			return false;
		}
		static bool IsBadWall(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile
			&& Main.tile[x, y].TileType is TileID.Hive or TileID.CrispyHoneyBlock;
		static bool SafeToSwapWall(int s, int y)
		{
			if (Predicates.IsSolid(WallX(s) - Side(s), y)) return true;   // 主井那一格还实心:开个口漏不进主井
			if (Main.tile[WallX(s), y].LiquidAmount > 0) return false;    // 已挖开的行、墙格自己存着液体:一挖就漏进主井,留着当墙
			for (int dy = -15; dy <= 1; dy++)
				if (Predicates.InBounds(DrainX(s), y + dy) && Main.tile[DrainX(s), y + dy].LiquidAmount > 0) return false;
			int ox = DrainX(s) + Side(s);
			return !Predicates.InBounds(ox, y) || Main.tile[ox, y].LiquidAmount == 0;
		}
		static bool IsHoney(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile
			&& Main.tile[x, y].TileType is TileID.CrispyHoneyBlock or TileID.Hive;   // 液体源块:酥脆蜂蜜、蜂巢块(主播:"蜂巢块应该跟碎块一样处理",里面常存着蜂蜜)
		static bool AheadDig(Player p, int r, int pick)
		{
			for (int x = _col - 1; x <= _col + 1; x++) if (!Predicates.IsSolid(x, r)) return false;
			for (int y = r - 1; y >= r - 3; y--)
				for (int x = _col - 1; x <= _col + 1; x++)
				{
					if (!Predicates.IsWall(x, y) || IsHoney(x, y) || Main.tile[x, y].LiquidAmount > 0 || IsTreeCell(x, y) || _skip.Contains((x, y))) continue;
					if (!Reach.CanMineWith(p, x, y, p.inventory[pick]) || !DigTable.BreakableBy(x, y, p.inventory[pick].pick)) continue;
					return Job(x, y, pick, "主井");
				}
			return false;
		}
		static bool Falls(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile
			&& (TileID.Sets.Falling[Main.tile[x, y].TileType] || Main.getGoodWorld && Main.tile[x, y].TileType == TileID.Ash);
		static bool IsTreeCell(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileAxe[Main.tile[x, y].TileType];
		// 杂物(草、藤、罐子、树):树用斧子,别的用镐;同一格失败多了就停下报,不死循环(11-30 测试 (3092,1657) 灰烬树拿镐挥了 770 次)
		static bool ClearClutter(Player p, int x, int y, string what)
		{
			if (_skip.Contains((x, y))) { Finish("blocked", $"{what}({x},{y}) 清不掉(type={Main.tile[x, y].TileType})"); return true; }
			bool tree = IsTreeCell(x, y);
			int slot = tree ? SiteWork.AxeSlot(p) : ClearWay.PickSlot(p);
			if (slot < 0) { Finish("no_item", tree ? $"{what}({x},{y}) 是树,身上没斧子" : "镐不见了"); return true; }
			if (!Reach.CanMineWith(p, x, y, p.inventory[slot])) return false;
			if (tree) slot = PlaceAction.HomeSlot(slot);
			return Job(x, y, slot, what.EndsWith("杂物") ? what : what + "杂物");
		}

		static bool NearLiquid(int x, int y)
		{
			for (int dy = -1; dy <= 1; dy++)
				for (int dx = -1; dx <= 1; dx++)
					if (Predicates.InBounds(x + dx, y + dy) && Main.tile[x + dx, y + dy].LiquidAmount > 0) return true;
			return false;
		}

		static bool MineIfNeeded(Player p, int x, int y, int pick, string what)
		{
			if (!Predicates.IsSolid(x, y) && !Predicates.IsClutter(x, y)) return false;
			if (IsRope(x, y) || IsTorch(x, y)) return false;
			if (_skip.Contains((x, y))) { Finish("blocked", $"{what}({x},{y}) 挖不掉"); return true; }
			if (IsTreeCell(x, y)) return ClearClutter(p, x, y, what + "上的树");
			if (!Reach.CanMineWith(p, x, y, p.inventory[pick])) return false;
			if (!DigTable.BreakableBy(x, y, p.inventory[pick].pick)) { Finish("blocked", $"{what}({x},{y}) 这把镐挖不动(type={Main.tile[x, y].TileType})"); return true; }
			return Job(x, y, pick, what);
		}

		// 【井壳】:要实心的格 = 主井两侧墙(井底 -3 行到 front-1 行)、两条排水道的底(底 -3 行)、
		// 排水道外侧那一列(底 -3 行到排水道顶;那一格本来不实心才补 —— 穿过洞的那一段围成管子,液体不会撒到洞里/家里)。
		// 只看人够得着的几行;放不上(四周没东西贴)先放旁边能贴的辅助格
		static List<(int x, int y)> ShellNeed(int lo, int hi)
		{
			var need = new List<(int x, int y)>();
			// 入口那三行(人身子)两侧墙那一列叠平台:人能横着穿过去,上面的墙/排水道底有东西贴(洞里没别的东西可贴,11-30 实测)
			if (lo >= _base - 2)
				for (int y = _base; y >= _base - 2; y--)
					for (int s = 0; s < 2; s++)
						if (!Predicates.IsSolid(WallX(s), y) && !_skip.Contains((WallX(s), y))) need.Add((WallX(s), y));
			for (int y = System.Math.Min(lo, _base - 3); y >= hi; y--)
				for (int s = 0; s < 2; s++)
				{
					// 墙是蜂蜜块(粘人)、酥脆蜂蜜(FTW 烫人):挖掉换成普通方块(11-30 主播"墙上的蜂蜜块给挖掉")。
					// 【只在主井还没挖开的行换】(主播:"头顶没有方块挡住时不要挖蜂蜜块"):那一行主井格还是实心,墙上开个口漏不进主井。
					// 11-30 实测:挖了已挖开那一行墙上的酥脆蜂蜜 (2588,1564),旁边的岩浆从口子漏进主井、顺着绳往下烧。
					// 已挖开的行里的蜂蜜块墙照样挡液体,人在中间碰不到,留着;排水道外侧的也不动
					// 11-30 主播:"蜜蜂块和破碎蜂蜜块不能当作墙" —— 蜂巢块(225)、酥脆蜂蜜(230)都换。没挖开的行随时换;
					// 已挖开的行只在旁边排水道上下 15 行都没液体、外侧也没液体时换(墙一开,排水道里往下流的液体会横着漏进主井)
					if (IsBadWall(WallX(s), y) && SafeToSwapWall(s, y)) need.Add((WallX(s), y));
					if (y >= _front - 1 && !Predicates.IsSolid(WallX(s), y)) need.Add((WallX(s), y));
					if (y == _base - 3 && !Predicates.IsSolid(DrainX(s), y)) need.Add((DrainX(s), y));
					int ox = DrainX(s) + Side(s);
					// 外侧有液体的格不补:那是要流进排水道的;只补空的(洞)
					if (y >= _drainTop[s] && !Predicates.IsSolid(ox, y) && Main.tile[ox, y].LiquidAmount == 0) need.Add((ox, y));
				}
			return need;
		}
		// 【井壳缺口】当前前方以下整段(底 -3 行到 front 行)还有要补没补上的格。有缺口时不放液体进排水道(凿口/挖开挨着液体的排水道格):
		// 11-30 实测:续挖时爬绳直接爬过了地狱空洞那一段,洞里的墙/管壁一块没补,第一次凿口放下来的岩浆顺着排水道撒进空洞,烧断了绳
		static int _gapAt = -1;
		static bool ShellGap(out (int x, int y) at)
		{
			at = (-1, -1);
			// 只看主井两侧墙和排水道底:外侧管壁缺口顶多让排水道的液体漏到旁边洞里,进不了主井,不拦(11-30 (2586,1033) 放不上,卡住了放液体)
			var need = ShellNeed(_base - 3, _front).FindAll(c => !IsBadWall(c.x, c.y)
				&& (System.Math.Abs(c.x - _col) == 2 || System.Math.Abs(c.x - _col) == 3 && c.y == _base - 3));
			if (need.Count == 0) return false;
			at = need[0];
			return true;
		}
		static bool BuildShell(Player p, int cy)
		{
			int lo = System.Math.Min(_base, cy + 6), hi = System.Math.Max(_front - 1, cy - 8);
			var need = ShellNeed(lo, hi);
			if (need.Count == 0) return false;
			foreach (var c in need)
				if (IsBadWall(c.x, c.y) && System.Math.Abs(c.x - _col) == 2)
				{
					if (!SafeToSwapWall(c.x < _col ? 0 : 1, c.y)) continue;
					int hp = ClearWay.PickSlot(p);
					if (hp >= 0 && Reach.CanMineWith(p, c.x, c.y, p.inventory[hp]) && !_skip.Contains((c.x, c.y)))
					{ DiagLog.Write($"[skyelev] {CellName(c.x, c.y)}({c.x},{c.y}) 是{(Main.tile[c.x, c.y].TileType == TileID.CrispyHoneyBlock ? "酥脆蜂蜜" : "蜂巢块")},挖掉换普通方块"); return Job(c.x, c.y, hp, "蜂蜜块"); }
				}
				else if (HasAnchor(c.x, c.y) && SealCell(p, c.x, c.y, CellName(c.x, c.y))) return true;
			// 都贴不上:找一个挨着要补的格、自己能贴上的空格先放(不放进主井和排水道里)
			foreach (var c in need)
				foreach (var (dx, dy) in new[] { (0, -1), (0, 1), (-1, 0), (1, 0) })
				{
					int hx = c.x + dx, hy = c.y + dy;
					if (!Predicates.InBounds(hx, hy) || Predicates.IsSolid(hx, hy) || InChannel(hx, hy) || !HasAnchor(hx, hy)) continue;
					if (SealCell(p, hx, hy, "辅助块")) return true;
				}
			return false;
		}
		static string CellName(int x, int y) => y > _base - 3 && System.Math.Abs(x - _col) == 2 ? "入口平台" : System.Math.Abs(x - _col) == 2 ? "墙" : System.Math.Abs(x - _col) == 3 ? "排水道底" : "管壁";
		// 主井三列(底 -2 行以上)和两条排水道(底 -4 行以上)里不放块
		static bool InChannel(int x, int y) =>
			System.Math.Abs(x - _col) <= 1 && y <= _base || (x == DrainX(0) || x == DrainX(1)) && y <= _base - 4
			|| y > _base - 3 && y <= _base && System.Math.Abs(x - _col) <= 5;   // 入口通道不放辅助块
		static bool HasAnchor(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			if (Main.tile[x, y].WallType > 0) return true;
			foreach (var (dx, dy) in new[] { (0, -1), (0, 1), (-1, 0), (1, 0) })
			{
				int nx = x + dx, ny = y + dy;
				if (!Predicates.InBounds(nx, ny)) continue;
				var t = Main.tile[nx, ny];
				if (t.HasTile && (Main.tileSolid[t.TileType] || Main.tileRope[t.TileType])) return true;
			}
			return false;
		}

		// 补实心:岩浆格原版不让放(等它流走);水/蜂蜜/微光格能放
		static bool SealCell(Player p, int x, int y, string what)
		{
			if (!Predicates.InBounds(x, y) || Predicates.IsSolid(x, y) || _skip.Contains((x, y))) return false;
			var t = Main.tile[x, y];
			if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) { _waitWhy = $"{what}({x},{y}) 是岩浆,等它流走再补"; return false; }
			int slot = what == "入口平台" ? PlatformSlot(p) : BlockSlot(p);
			if (slot < 0) { Finish("no_item", what == "入口平台" ? "入口要叠平台,身上没有平台" : $"补{what}没有方块了(土/石/灰烬…)"); return true; }
			if (Predicates.IsClutter(x, y)) return ClearClutter(p, x, y, what + "上的杂物");
			if (!Reach.CanPlaceWith(p, x, y, p.inventory[slot])) return false;
			return Job(x, y, slot, what);
		}

		static bool PlaceRopes(Player p)
		{
			// 绳底:井底那一格(人自己那一格,脚下是地)
			if (_ropeTop == int.MaxValue)
			{
				if (!IsRope(_col, _base)) return PlaceRope(p, _base);
				_ropeTop = _base;
			}
			// 绳顶那根没了(被烧、被挖):往下找到还在的那根
			while (_ropeTop <= _base && !IsRope(_col, _ropeTop)) _ropeTop++;
			if (_ropeTop > _base) { _ropeTop = int.MaxValue; return false; }
			// 绳只接到主井顶下面一格:顶上那一行不放绳,要垫层时不用先挖绳(11-30 绳挖不掉,垫层卡住)
			while (_ropeTop > _front + 1 && IsRope(_col, _ropeTop - 1)) _ropeTop--;
			// 绳断了(被岩浆烧、被怪打掉):够得着的断口先补上
			var pl = Main.LocalPlayer;
			for (int gy = System.Math.Min(_base, ActExecutor.OriginCy(pl) + 5); gy > _ropeTop && gy >= ActExecutor.OriginCy(pl) - 6; gy--)
				if (!IsRope(_col, gy) && !_skip.Contains((_col, gy)) && !Predicates.IsLava(_col, gy)) return PlaceRope(pl, gy);
			if (_ropeTop <= _front + 1) return false;
			int y = _ropeTop - 1;
			if (Main.tile[_col, y].LiquidAmount > 0 && Main.tile[_col, y].LiquidType == LiquidID.Lava) { _waitWhy = $"绳那一格({_col},{y})有岩浆"; return false; }
			if (_skip.Contains((_col, y)))
			{
				if (++_ropeSkips > 3) { Finish("blocked", $"绳({_col},{y}) 接不上:{_ropeWhy}"); return true; }
				_skip.Remove((_col, y));   // 下面的绳可能刚补上,再试
			}
			return PlaceRope(p, y);
		}

		static bool PlaceRope(Player p, int y)
		{
			int slot = PlaceAction.HomeInHotbar("绳");
			if (slot < 0) { Finish("no_item", $"绳用完了(主井到 {_front} 行,绳到 {_ropeTop} 行)"); return true; }
			if (Predicates.IsClutter(_col, y) && !IsRope(_col, y) && !IsTorch(_col, y))
				return ClearClutter(p, _col, y, "绳格上的杂物");
			if (!Reach.CanPlaceWith(p, _col, y, p.inventory[slot])) return false;
			return Job(_col, y, slot, "绳");
		}

		static bool PlaceTorch(Player p, int cy)
		{
			int y = cy - 1;
			if (System.Math.Abs(_lastTorch - y) < TorchEvery || y < _front || y > _base - 3) return false;
			int x = _col - 1;
			for (int ty = y - TorchEvery + 1; ty <= y + TorchEvery - 1; ty++)
				if (IsTorch(x, ty)) { _lastTorch = ty; return false; }
			var t = Main.tile[x, y];
			if (t.HasTile || t.LiquidAmount > 0 || !Predicates.IsSolid(_col - 2, y)) return false;
			int slot = -1;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.stack > 0 && it.createTile == TileID.Torches) { slot = i < 10 ? i : PlaceAction.HomeSlot(i); break; }
			}
			if (slot < 0) { _lastTorch = -100000; return false; }   // 没火把:不插了
			if (!Reach.CanPlaceWith(p, x, y, p.inventory[slot])) return false;
			_lastTorch = y;
			return Job(x, y, slot, "火把");
		}

		static bool Job(int x, int y, int slot, string what)
		{
			_cur = (x, y, what);
			bool mine = what is "主井" or "井底" or "排水道" or "凿口" or "蜂蜜块" or "结块" or "垫层杂物" or "井里碎块" or "液体源" || what.EndsWith("杂物");
			// 【连挖】(11-30 主播:"挖的太慢、一顿一顿"):镐挖格不走 ItemUseCoordinator(一格一单,开单/收单各要十几帧),
			// 自己按住用、光标指着这一格,格一没就下一帧接着指下一格。树/斧子、放东西照旧走 ItemUseCoordinator
			var it = Main.LocalPlayer.inventory[slot];
			// 11-30 实测:连挖在游戏里挖不掉格((2589,1509) 挥了 2400 帧没掉),先关掉,一格一单(约 18 帧一格)
			if (FastMineOn && mine && slot >= 0 && slot < 10 && it != null && it.pick > 0 && !IsTreeCell(x, y) && Predicates.IsSolid(x, y))
			{
				_fast = true; _fastSlot = slot; _fastFrames = 0;
				return true;
			}
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = y, Slot = slot, Strict = mine });
			return true;
		}
		static bool _fast;
		public static bool FastMineOn = false;
		static int _fastSlot, _fastFrames;
		const int FastMaxFrames = 300;
		// 连挖这一帧:格没了 = 成;超时 = 失败(和 ReadJob 一样记数);否则按住用、指着它
		static bool FastTick(Player p)
		{
			if (!_fast) return false;
			var (x, y, _) = _cur;
			bool gone = !Predicates.IsSolid(x, y) && !Predicates.IsClutter(x, y);
			if (gone || ++_fastFrames > FastMaxFrames || !Reach.CanMineWith(p, x, y, p.inventory[_fastSlot]))
			{
				_fast = false;
				p.controlUseItem = p.itemAnimation > 0 && gone;   // 挥到一半的那下让它挥完
				return false;   // 交给 ReadJob 记账,这一帧接着选下一格
			}
			if (p.itemAnimation == 0 || p.selectedItem == _fastSlot) p.selectedItem = _fastSlot;
			Cursor.AimTile(x, y);
			p.controlUseItem = true;
			return true;
		}

		// 地图说了算:格变了没有
		static void ReadJob()
		{
			var (x, y, what) = _cur;
			bool mine = what is "主井" or "井底" or "排水道" or "凿口" or "蜂蜜块" or "结块" || what.EndsWith("杂物");
			bool ok = what == "绳" ? IsRope(x, y) : what == "火把" ? IsTorch(x, y)
				: mine ? !Predicates.IsSolid(x, y) && !(what.EndsWith("杂物") && Predicates.IsClutter(x, y))
				: Predicates.IsSolid(x, y);
			if (ok)
			{
				_swings.Remove((x, y));
				if (what == "绳") { _ropes++; if (y < _ropeTop) _ropeTop = y; }
				else if (what == "火把") _torches++;
				else if (mine) { _mined++; if (what == "排水道") { int s = x < _col ? 0 : 1; if (y < _drainTop[s]) _drainTop[s] = y; } }
				else _walls++;
				return;
			}
			_swings.TryGetValue((x, y), out int n);
			_swings[(x, y)] = ++n;
			string o = ItemUseCoordinator.Outcome, w = ItemUseCoordinator.Reason ?? "";
			bool hard = o == "no_swing" || o == "out_of_reach" || w == "out_of_reach";
			// 放置没挥出去(swings=0、被自动战斗/照明抢了手)不算真失败:补墙/垫层最多试 12 次(11-30:右墙 (2592,575) 手被抢 3 次就永久跳过,墙守卫干等半分钟停了)
			int maxTries = mine ? MineSwings : what is "墙" or "垫层" or "排水道底" or "入口平台" ? 12 : 3;
			if (n >= maxTries || hard && n >= System.Math.Max(3, maxTries / 2))
			{
				_skip.Add((x, y));
				DiagLog.Write($"[skyelev] {what}({x},{y}) 试了 {n} 次没成({o}/{w}),跳过");
				if (what == "排水道") { int s = x < _col ? 0 : 1; _drainBlocked[s] = true; }
				if (what == "火把") _lastTorch = y;
				if (what == "绳") _ropeWhy = $"{o}/{w}";
			}
		}

		// ===== 选列 =====
		// 从人往两边 Scan 列里挑:井底能站(人附近 ±12 行有地面)、往上到地表线这一路 7 列里液体最少、挖不动的格最少
		const int Scan = 120;
		public static int BestColumn(int px, int py, out int baseRow, out string why)
		{
			baseRow = -1; why = "";
			int best = -1; long bestScore = long.MaxValue;
			int top = System.Math.Max(MinTopRow, (int)Main.worldSurface - 40);
			var p = Main.LocalPlayer;
			int pickPow = ClearWay.PickSlot(p) is int ps && ps >= 0 ? p.inventory[ps].pick : 0;
			for (int dx = -Scan; dx <= Scan; dx += 2)
			{
				int c = px + dx;
				if (c < 10 || c > Main.maxTilesX - 10) continue;
				int b = FloorRow(c, py);
				if (b < 0) continue;
				long score = ColumnScore(c, b, top, pickPow) + System.Math.Abs(dx) * 2;
				if (score < bestScore) { bestScore = score; best = c; baseRow = b; }
			}
			if (best < 0) why = $"人附近 ±{Scan} 列都找不到能站的地面";
			else DiagLog.Write($"[skyelev] 选列 {best}(井底 {baseRow} 行) 分 {bestScore}");
			return best;
		}

		public static long ColumnScore(int c, int b, int top, int pickPow)
		{
			long score = 0;
			for (int y = b - 3; y >= top; y--)
				for (int x = c - 4; x <= c + 4; x++)
				{
					if (!Predicates.InBounds(x, y)) continue;
					var t = Main.tile[x, y];
					int ax = System.Math.Abs(x - c);
					if (t.LiquidAmount > 0)
					{
						int w = t.LiquidType == LiquidID.Lava ? 3 : t.LiquidType == LiquidID.Shimmer ? 6 : 1;
						score += ax <= 2 ? w * 10 : 1;   // 主井和墙里的液体最麻烦;排水道外面的会流进排水道,不算麻烦
					}
					if (ax <= 3 && t.HasTile && Main.tileSolid[t.TileType] && !DigTable.BreakableBy(x, y, pickPow)) score += 2000;
					if (ax <= 3 && t.HasTile && (TileID.Sets.BasicChest[t.TileType] || t.TileType == TileID.TNTBarrel)) score += 3000;
				}
			return score;
		}

		// 这一列人附近能站的地面:脚那一行(下面实心、身子三行不实心);没有 -1
		static int FloorRow(int c, int py)
		{
			for (int d = 0; d <= 12; d++)
				foreach (int y in d == 0 ? new[] { py } : new[] { py + d, py - d })
				{
					if (!Predicates.InBounds(c, y + 1)) continue;
					if (Predicates.IsSolid(c, y + 1) && !Predicates.IsSolid(c, y) && !Predicates.IsSolid(c, y - 1) && !Predicates.IsSolid(c, y - 2)) return y;
				}
			return -1;
		}

		// ===== 小工具 =====
		static bool IsRope(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileRope[Main.tile[x, y].TileType];
		static bool IsTorch(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && TileID.Sets.Torch[Main.tile[x, y].TileType];
		static bool OnRope(Player p)
		{
			int cy = ActExecutor.OriginCy(p);
			int l = (int)(p.position.X / 16f), r = (int)((p.position.X + p.width - 1f) / 16f);
			for (int dy = -2; dy <= 1; dy++)
				for (int c = l; c <= r; c++)
					if (IsRope(c, cy + dy)) return true;
			return false;
		}

		static int PlatformSlot(Player p)
		{
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.stack > 0 && it.createTile >= 0 && TileID.Sets.Platforms[it.createTile]) return i < 10 ? i : PlaceAction.HomeSlot(i);
			}
			return -1;
		}

		// 补墙用的方块:实心、不会掉、不烫、不是特殊的;灰烬/土/石/泥/黏土优先,数量多的先
		static int BlockSlot(Player p)
		{
			int best = -1, stock = 0;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.stack <= 0 || it.createTile < 0) continue;
				int ct = it.createTile;
				if (!Main.tileSolid[ct] || Main.tileSolidTop[ct] || Main.tileFrameImportant[ct] || TileID.Sets.Falling[ct] || TileID.Sets.TouchDamageHot[ct]) continue;
				if (ct is TileID.TNTBarrel or TileID.Boulder or TileID.LandMine || TileID.Sets.Ore[ct] && it.stack < 200) continue;
				// FTW 里灰烬会塌(挖旁边的灰烬时下面悬空的一半变成灰烬球掉下来,WorldGen.cs:58514):墙不用灰烬
				if (Main.getGoodWorld && ct == TileID.Ash) continue;
				if (ct is TileID.Hive or TileID.CrispyHoneyBlock or TileID.HoneyBlock) continue;   // 主播:蜂巢块/蜂蜜块不能当墙
				bool common = it.type is ItemID.AshBlock or ItemID.DirtBlock or ItemID.StoneBlock or ItemID.MudBlock or ItemID.ClayBlock;
				int score = it.stack + (common ? 100000 : 0);
				if (score > stock) { stock = score; best = i; }
			}
			return best < 0 ? -1 : best < 10 ? best : PlaceAction.HomeSlot(best);
		}

		// ===== 勘察(/sky_elevator {"survey":true}):不开工,报候选列 =====
		public static string SurveyJson(int px, int py)
		{
			var p = Main.LocalPlayer;
			int pickPow = ClearWay.PickSlot(p) is int ps && ps >= 0 ? p.inventory[ps].pick : 0;
			int top = System.Math.Max(MinTopRow, (int)Main.worldSurface - 40);
			var list = new List<(long score, int c, int b, int lava, int water, int shim, int honey)>();
			for (int dx = -Scan; dx <= Scan; dx += 2)
			{
				int c = px + dx;
				int b = FloorRow(c, py);
				if (b < 0) continue;
				int lava = 0, water = 0, shim = 0, honey = 0;
				for (int y = b - 3; y >= top; y--)
					for (int x = c - 2; x <= c + 2; x++)
					{
						if (!Predicates.InBounds(x, y)) continue;
						var t = Main.tile[x, y];
						if (t.LiquidAmount == 0) continue;
						if (t.LiquidType == LiquidID.Lava) lava++; else if (t.LiquidType == LiquidID.Shimmer) shim++; else if (t.LiquidType == LiquidID.Honey) honey++; else water++;
					}
				list.Add((ColumnScore(c, b, top, pickPow) + System.Math.Abs(dx) * 2, c, b, lava, water, shim, honey));
			}
			list.Sort((a, b) => a.score.CompareTo(b.score));
			var sb = new StringBuilder("{\"ok\":true,\"top_row\":" + top + ",\"candidates\":[");
			for (int i = 0; i < System.Math.Min(8, list.Count); i++)
			{
				var e = list[i];
				sb.Append(i == 0 ? "" : ",").Append($"{{\"col\":{e.c},\"base\":{e.b},\"score\":{e.score},\"lava\":{e.lava},\"water\":{e.water},\"honey\":{e.honey},\"shimmer\":{e.shim}}}");
			}
			return sb.Append("]}").ToString();
		}

		public static string StatusJson()
		{
			var s = Poi.Find(PoiName);
			return "{\"outcome\":\"" + Outcome + "\",\"running\":" + (IsRunning ? "true" : "false") + ",\"phase\":\"" + _ph + "\""
				+ ",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason) + "\",\"waiting\":\"" + HttpServerSystem.JsonEscPublic(_waitWhy) + "\""
				+ $",\"col\":{_col},\"base\":{_base},\"front\":{_front},\"goal\":{_goal},\"rope_top\":{(_ropeTop == int.MaxValue ? -1 : _ropeTop)}"
				+ $",\"drain\":{{\"left\":{_drainTop[0]},\"right\":{_drainTop[1]},\"left_level\":{(_col > 0 ? DrainLevel(0) : -1)},\"right_level\":{(_col > 0 ? DrainLevel(1) : -1)},\"blocked\":[{(_drainBlocked[0] ? "true" : "false")},{(_drainBlocked[1] ? "true" : "false")}],\"full\":[{(_drainFull[0] ? "true" : "false")},{(_drainFull[1] ? "true" : "false")}]}}"
				+ $",\"underlays\":{_underlays},\"mined\":{_mined},\"ropes\":{_ropes},\"walls\":{_walls},\"torches\":{_torches},\"taps\":{_tapsMade}"
				+ (s != null ? $",\"saved\":{{\"col\":{s.X},\"base\":{s.Y}}}" : ",\"saved\":null") + "}";
		}
	}
}
