using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【神庙模式】(11-20 主播:"从进入神庙开始后,把路上所有的刺全部挖掉。一路到石巨人房间";
	// "从神庙开始挖掉所有的刺和踏板,然后如果有够不到的刺就用脚手架挖完后把脚手架也挖了")。
	//
	// 做法:
	//  1. 从人脚下沿神庙通道(背景墙是神庙砖墙 87 的空格,刺/压力板/门当能过)洪泛,找出整座神庙连通的空间、里面所有的刺和压力板、
	//     和石巨人祭坛(237)。人在门口外面也行:起点 16 格内不要求有神庙墙。
	//  2. 排挖的顺序:按洪泛树先序(深度优先)走,通往祭坛的那一支放最后 —— 先把岔路清完回来,最后顺着去祭坛的路清到石巨人房间。
	//  3. 一批 6 格交给 Harvest.StartTrapList(走过去挖;够不着时寻路自己会搭柱子/垫方块上去)。一批挖完再下一批。
	//  4. 全部过一遍后,还在的刺(第一轮够不着)一格一格再试一次(scaffold=true 时寻路允许搭)。
	//  5. 拆脚手架:开工时记下神庙范围里哪些格有方块,收尾时多出来的、不是刺/压力板/神庙砖的方块(人搭的柱子、平台)全挖掉。
	//  6. 走到祭坛旁边(go_altar,默认开)。
	// 进度 /temple_mode_status;/temple_mode_stop 或 tb_halt 停。
	public static class TempleMode
	{
		enum Ph { Idle, Clear, Chest, Retry, Tower, Teardown, GoAltar, Farm, Done }
		static Ph _ph = Ph.Idle;
		public static bool IsRunning => _ph is not (Ph.Idle or Ph.Done);
		public static string Outcome = "idle", Reason = "";

		// 【神庙模式手长 +2】(11-20 主播:"为什么人物到了但不拆除"——刺就在 4~5 格外,原版手长差一点,叫寻路挪一两步,
		// 神庙里一次规划等满 12 秒,人站在旁边干等)。照建场地的规矩(11-07 主播:"和正常高2格就行了",只在那次活里生效):
		// 跑着的时候每帧 ResetEffects 后加 Arm,停了下一帧原版就打回去。开着长手臂(Concessions.LongArmOn)时不叠加。/temple_mode {"arm":0~5}
		// 11-20 主播:「我提议直接加5格手长,在拆陷阱模式中」→ 默认 +5
		public static int Arm = 5;
		// 【围栏】(11-20 主播:"当前寻路为啥走到神庙外了"):去箱子的路规划超时,寻路照最近的半截路走,出了入口门到外面丛林通道绕。
		// 神庙模式在跑、人在神庙里时,寻路把"背景墙不是神庙砖墙、不是门、离入口门 6 格以外"的格当成挖不动的实心。
		// 人在神庙外(死了在出生点复活、开工前在门外)时不生效,不然回不来。每帧在 ArmKeep 里更新开关
		public static bool Fence = true;
		static bool _fenceOn;
		public static bool FenceBlocks(int x, int y)
		{
			if (!_fenceOn) return false;
			var t = Main.tile[x, y];
			if (t.WallType == TempleWall) return false;
			if (t.HasTile && t.TileType is TileID.ClosedDoor or TileID.OpenDoor) return false;
			if (_entrance is { } e && Math.Abs(x - e.x) <= 6 && Math.Abs(y - e.y) <= 6) return false;
			// 11-27(bug 3,现场 20261126_220640/220642):神庙里有的刺格背后没有神庙砖墙,刺挖掉后那格空了、又没墙,围栏把它当挖不动的实心,
			// 人站在旁边身子压着它:寻路"卡在方块中间,先挖(5285,1130)"对着空格挖 8 次,之后一直 waiting(克 60 格去不了、鱼 80 秒没动一步)。
			// 人身边的格不围(不然人把自己关起来);左右或上下 4 格内都是神庙墙的没墙格是神庙里面的洞,也不围
			if (NearMe(x, y)) return false;
			if (EnclosedByTemple(x, y)) return false;
			return true;
		}

		// 神庙里:压力板左右相邻的空格当危险格(跳落有一格误差,擦到板子就放陷阱;主播 11-20 定的三条之二)。
		// 11-27(bug 3):以前只在神庙模式跑着时算,克停掉模式直接寻路去祭坛,三个人在 (5392,1194) 一带被尖球和陷阱团灭。
		// 现在模式没开也算,只限神庙里的格(背景墙是神庙砖墙,或神庙里没墙的洞),神庙外(地牢等)照旧。
		// 板子本身原版就算 Hazard(NavSnapshot.IsHazard,TileID.Sets.PressurePlate),刺是 Hazard|Spike,这里只补左右缓冲格。
		// 人身边 2 格内不算:不然人站在板子旁边时起点就"身子压着危险格",寻路报 bad_start
		public static bool PlateBuffer(int x, int y)
		{
			if (!(IsPlate(x - 1, y) || IsPlate(x + 1, y))) return false;
			if (NearMe(x, y)) return false;
			if (_fenceOn) return true;
			// 模式没开时只在头顶还有 3 行空(4 格高以上的通道,跳得过板子 + 两边缓冲)才加缓冲:矮通道里板子本身已经得跳过去,
			// 再加宽两格就跳不过、整段走不通(主播:别把整座神庙变成走不通)
			if (!TempleCell(x, y)) return false;
			for (int k = 1; k <= 3; k++)
				if (!Predicates.InBounds(x, y - k) || Main.tile[x, y - k].HasTile && !Main.tile[x, y - k].IsActuated && Main.tileSolid[Main.tile[x, y - k].TileType] && !Main.tileSolidTop[Main.tile[x, y - k].TileType]) return false;
			return true;
		}

		// 这一格算不算神庙里面:背景墙是神庙砖墙,或者是神庙里没墙的洞
		static bool TempleCell(int x, int y) => Predicates.InBounds(x, y) && (Main.tile[x, y].WallType == TempleWall || EnclosedByTemple(x, y));

		// 11-27:往 (dx,dy) 方向 4 格内有神庙砖墙
		static bool TempleWallAlong(int x, int y, int dx, int dy)
		{
			for (int k = 1; k <= 4; k++)
			{
				int xx = x + dx * k, yy = y + dy * k;
				if (!Predicates.InBounds(xx, yy)) return false;
				if (Main.tile[xx, yy].WallType == TempleWall) return true;
			}
			return false;
		}

		// 11-27:没有神庙墙、但左右两边(或上下两边)4 格内都有神庙墙的格 = 神庙里面的洞(刺格背后常常没墙)。神庙外紧贴外墙的丛林格只有一边是神庙墙
		static bool EnclosedByTemple(int x, int y) =>
			TempleWallAlong(x, y, -1, 0) && TempleWallAlong(x, y, 1, 0) || TempleWallAlong(x, y, 0, -1) && TempleWallAlong(x, y, 0, 1);

		// 11-27:人身子周围(左右各 2 列、头顶 2 行到脚下 1 行)。每帧在 ArmKeep 里记人的位置(NavSnapshot.CellAt 在主线程逐格调,不在这里读玩家)
		static int _meL = -100, _meR = -100, _meTop = -100, _meFeet = -100;
		static bool NearMe(int x, int y) => x >= _meL - 2 && x <= _meR + 2 && y >= _meTop - 2 && y <= _meFeet + 1;

		public static void ArmKeep()
		{
			var lp = Main.LocalPlayer;
			if (lp != null && lp.active && !lp.dead)
			{
				_meL = (int)(lp.position.X / 16f); _meR = (int)((lp.position.X + lp.width - 1f) / 16f);
				_meTop = (int)(lp.position.Y / 16f); _meFeet = (int)((lp.position.Y + lp.height - 1f) / 16f);
			}
			else { _meL = _meR = _meTop = _meFeet = -100; }
			_fenceOn = Fence && IsRunning && lp != null && !lp.dead && InTemple(lp);
			if (!IsRunning || Arm <= 0 || Concessions.LongArmOn) return;
			Player.tileRangeX += Arm;
			Player.tileRangeY += Arm;
		}

		const int BatchSize = 6;
		const int MaxCells = 250_000;
		const int OutsideStartRadius = 16;
		const int TempleWall = WallID.LihzahrdBrickUnsafe;

		static List<(int x, int y)> _order = new();       // 要挖的陷阱,按顺序
		static List<int> _orderPre = new();
		static readonly HashSet<int> _done = new();
		static readonly Dictionary<(int x, int y), int> _batchIdx = new();
		static bool _batchInterrupted;   // 第一轮已经发过的(_order 下标)                 // 每个陷阱在路线先序里的位置
		static List<(int x, int y, int pre)> _chests = new(); // 探索模式:箱子(左上角),按路线先序
		static int _chestNext, _chestStep, _chestNav, _chestsLooted, _chestsMined, _chestsSkipped;
		static uint _chestStepAt;
		static bool _chestBanked;
		// 11-21(C1):联机客户端没开过的箱子 Main.chest 里是空的(内容开箱时服务器才发),当空箱去挖服务器不让(9/16 个"挖了没掉")。
		// 记下这一趟真打开过的箱子(人开着它 = 服务器发过内容),"空不空"只信这些;挖了零伤害当没拿空,回去开一次
		static readonly HashSet<(int x, int y)> _chestSeen = new();
		static int _chestOpenTries;
		static bool _chestReopened;
		static bool _explore = true;
		static readonly List<string> _chestNotes = new();
		static int _next;                                  // 下一批从这里开始
		static List<(int x, int y)> _batch = new();
		static List<(int x, int y)> _retryList = new();
		static int _retryNext;
		static (int x, int y)? _altar, _entrance, _lastExploreStart;
		static int _x0, _y0, _w, _h;                       // 方块快照的范围
		static bool[] _hadTile;
		static bool _scaffold = true, _goAltar = true;
		static int _total, _cleared, _skipped, _scaffoldRemoved, _scaffoldLeft, _navId, _batches;
		static uint _started, _phStarted;
		static readonly List<(int x, int y)> _skippedList = new();
		static string _note = "";

		// 【跳过的陷阱记原因】(11-27 bug 3:要说清跳过了几处、为什么)。分类:pick 陷阱本身挖不动 / buried 埋在神庙砖里镐力不够 /
		// nav 寻路走不到 / scaffold 钩爪、脚手架没成 / route 路线上够不着(只清石巨人房)/ other。/temple_mode_status 的 skipped_by、skipped_detail
		const int LihzahrdPick = 210;   // 神庙砖、神庙陷阱要的镐力(DigTable 照原版 226/137)
		static readonly Dictionary<string, int> _skipBy = new();
		static readonly List<(int x, int y, string why)> _skipDetail = new();
		static string _towerSkipWhy = "";
		static readonly HashSet<(int x, int y)> _talliedSkip = new();   // 刚在 Tally 里记过跳过的(脚手架收尾别再记一次)
		static void NoteSkip((int x, int y) t, string cat, string why)
		{
			_skipped++;
			if (_skippedList.Count < 40) _skippedList.Add(t);
			_skipBy[cat] = _skipBy.GetValueOrDefault(cat) + 1;
			if (_skipDetail.Count < 40) _skipDetail.Add((t.x, t.y, why));
		}
		static readonly Dictionary<string, string> SkipCatName = new() { ["pick"] = "陷阱本身挖不动", ["buried"] = "埋在神庙砖里镐力不够", ["nav"] = "寻路走不到", ["scaffold"] = "钩爪/脚手架没成", ["route"] = "路线上够不着(只清石巨人房)", ["other"] = "没挖掉" };
		static string SkipByText() => _skipBy.Count == 0 ? "无" : string.Join("、", _skipBy.OrderByDescending(kv => kv.Value).Select(kv => $"{SkipCatName.GetValueOrDefault(kv.Key, kv.Key)} {kv.Value}"));

		// 身上(背包 + 热键栏)最好的镐力
		static int BestPick(Player p)
		{
			int best = 0;
			if (p == null) return 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) { var it = p.inventory[i]; if (it != null && !it.IsAir && it.pick > best) best = it.pick; }
			return best;
		}

		// 这格陷阱现在挖不挖得动(按身上最好的镐,DigTable 照原版)。挖得动返回 null;没镐返回 null(交给 StartTrapList 报 no_pickaxe 收工)
		static string DigBlock((int x, int y) t, int bestPick)
		{
			if (bestPick <= 0 || !Harvest.IsTrapAt(t.x, t.y)) return null;
			if (DigTable.CostFrames(t.x, t.y) < DigTable.Unmineable) return null;
			if (DigTable.PickTooWeak(t.x, t.y, bestPick)) return $"镐力不够(身上最好的镐力 {bestPick})";
			return "原版现在不让挖(上面压着东西/连着别的物块)";
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (Harvest.IsRunning) Harvest.Stop(why);
			if (PillarUp.IsRunning) PillarUp.Stop();
			PillarUp.CeilingRow = -1;
			if (_ph == Ph.Tower && NavBusy(_towerNav)) Nav.Game.NavRunner.CancelFromOutside(why);
			if (_ph == Ph.Chest && NavBusy(_chestNav)) Nav.Game.NavRunner.CancelFromOutside(why);
			if (_ph == Ph.Farm && NavBusy(_farmNav)) Nav.Game.NavRunner.CancelFromOutside(why);
			if (_ph == Ph.GoAltar && _navId > 0 && Nav.Game.NavRunner.CurrentId == _navId) Nav.Game.NavRunner.CancelFromOutside(why);
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome; Reason = reason;
			_ph = Ph.Done;
			DiagLog.Write($"[temple] 结束 {outcome} {reason} | 陷阱共{_total} 挖掉{_cleared} 够不着{_skipped} 脚手架拆{_scaffoldRemoved} 剩{_scaffoldLeft} 用时{(Main.GameUpdateCount - _started) / 60}秒");
		}

		static bool IsPlate(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile
			&& (Main.tile[x, y].TileType == TileID.PressurePlates || TileID.Sets.PressurePlate[Main.tile[x, y].TileType] != -1);

		// 【吃到陷阱弹幕先躲】(11-20 测试:寻路中走位让给寻路,7 秒吃 5 个尖球 74~114 血,死了)。神庙的陷阱方块要镐力 210 挖不掉,
		// 只能躲:被陷阱弹幕打到就停下挖刺和寻路(走位就接管了),8 格内还有陷阱弹幕就一直等,没了再接着干
		static readonly HashSet<int> TrapShots = new() { ProjectileID.SpikyBallTrap, ProjectileID.PoisonDartTrap, ProjectileID.SpearTrap, ProjectileID.FlamesTrap, ProjectileID.FlamethrowerTrap };
		static int _lastLife = -1, _dangerHolds;
		static uint _holdUntil, _holdStart;
		static bool TrapShotNear(Player p, float tiles)
		{
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr.active && pr.hostile && TrapShots.Contains(pr.type) && Microsoft.Xna.Framework.Vector2.Distance(pr.Center, p.Center) < tiles * 16f) return true;
			}
			return false;
		}
		// 挨打的地方:60 秒内这片 10 格内的刺先不挖;安全点:周围 12 格没有陷阱弹幕、血在六成以上时每 2 秒记一次
		static readonly List<(int x, int y, uint at)> _dangerZones = new();
		static (int x, int y)? _safePos;
		static readonly List<(int x, int y)> _safeHist = new();
		static bool _retreatFull;
		static uint _holdStart2;
		public static bool InDanger((int x, int y) t) => _dangerZones.Any(z => Main.GameUpdateCount - z.at < 3600 && Math.Abs(z.x - t.x) <= 10 && Math.Abs(z.y - t.y) <= 10);
		static bool DangerHold(Player p)
		{
			bool hurt = _lastLife >= 0 && p.statLife < _lastLife;
			_lastLife = p.statLife;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			bool shotsNear = TrapShotNear(p, 12);
			if (!shotsNear && p.statLife >= p.statLifeMax2 * 0.6f && p.velocity.Y == 0f && Main.GameUpdateCount % 120 == 0 && InTemple(p)) { _safePos = (cx, cy); _safeHist.Add((cx, cy)); if (_safeHist.Count > 120) _safeHist.RemoveAt(0); }
			if (hurt && TrapShotNear(p, 6))
			{
				_dangerZones.Add((cx, cy, Main.GameUpdateCount));
				if (Main.GameUpdateCount >= _holdUntil)
				{
					_dangerHolds++; _holdStart = Main.GameUpdateCount;
					DiagLog.Write($"[temple] 吃到陷阱弹幕(血 {p.statLife}/{p.statLifeMax2}),这片 10 格先不挖,退到 {(_safePos is { } sp0 ? $"({sp0.x},{sp0.y})" : "原地")} 等血回到六成");
					if (Harvest.IsRunning) { _batchInterrupted = true; Harvest.Stop("神庙:躲陷阱弹幕"); }
					if (PillarUp.IsRunning) PillarUp.Stop();
					if (Nav.Game.NavRunner.IsActive) Nav.Game.NavRunner.CancelFromOutside("神庙:躲陷阱弹幕");
					if (_ph == Ph.Tower) _towerStep = _towerCol > 0 ? 5 : 0;
					// 【低血撤远】(主播 11-20 定的三条之三):血低于一半又有药水病,退回 30 格外最近一次记下的安全点,血回到九成再回来
					_retreatFull = p.statLife < p.statLifeMax2 * 0.5f && p.potionDelay > 0;
					if (_retreatFull)
					{
						var far = _safeHist.AsEnumerable().Reverse().FirstOrDefault(q => Math.Abs(q.x - cx) + Math.Abs(q.y - cy) >= 30);
						if (far != default) { _safePos = far; DiagLog.Write($"[temple] 血低又有药水病,撤到 30 格外的 ({far.x},{far.y}) 等血回到九成"); }
					}
					if (_safePos is { } sp && (Math.Abs(sp.x - cx) > 4 || Math.Abs(sp.y - cy) > 4))
						Nav.Game.NavRunner.Go(Nav.Game.NavRunner.ReserveId(), new Nav.Core.NearestStand(new Nav.Core.TilePos(sp.x, sp.y), 3));
				}
				_holdUntil = Main.GameUpdateCount + 90;
			}
			if (_holdUntil > 0 && Main.GameUpdateCount - _holdStart <= (_retreatFull ? 5400u : 1800u))
			{
				// 血回到六成(撤远的回到九成)、身边 8 格没有陷阱弹幕、退的路走完了才接着干;一次最多等 30 秒(撤远的 90 秒)
				bool ok = Main.GameUpdateCount >= _holdUntil && p.statLife >= p.statLifeMax2 * (_retreatFull ? 0.9f : 0.6f) && !TrapShotNear(p, 8) && !Nav.Game.NavRunner.IsActive;
				if (!ok) return true;
				_holdUntil = 0;
				DiagLog.Write($"[temple] 躲完了(血 {p.statLife}/{p.statLifeMax2}),接着干");
			}
			else _holdUntil = 0;
			return false;
		}

		// 【躲陷阱弹幕】(主播 11-20 定的三条之一):走位要先锁定一只怪才接管,陷阱打出来的尖球/毒镖/长矛/火焰没有发射它的怪,走位不管。
		// 这里自己躲:20 帧内要打到人就停下手上的活(挖刺、搭柱子、寻路),按跳(有翅膀就飞)、往弹幕反方向挪,躲开再接着干
		static uint _evadeUntil;
		static int _evadeDir, _evades;
		static bool Evade(Player p)
		{
			int soonest = int.MaxValue; Projectile hit = null;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!pr.active || !pr.hostile || !TrapShots.Contains(pr.type)) continue;
				int f = ThreatScan.FramesToReach(p, pr);
				if (f >= 0 && f <= 20 && f < soonest) { soonest = f; hit = pr; }
			}
			if (hit != null)
			{
				if (Main.GameUpdateCount >= _evadeUntil)
				{
					_evades++;
					if (Harvest.IsRunning) { _batchInterrupted = true; Harvest.Stop("神庙:躲陷阱弹幕"); }
					if (PillarUp.IsRunning) PillarUp.Stop();
					if (Nav.Game.NavRunner.IsActive) Nav.Game.NavRunner.CancelFromOutside("神庙:躲陷阱弹幕");
					if (_ph == Ph.Tower && _towerStep is 1 or 2 or 3) _towerStep = _towerCol > 0 ? 5 : 0;
					_evadeDir = hit.Center.X < p.Center.X ? 1 : -1;
					if (Math.Abs(hit.velocity.X) > 1f) _evadeDir = hit.velocity.X > 0 ? 1 : -1;   // 横着飞来的(毒镖):顺着它的方向躲不开,往上跳
				}
				_evadeUntil = Main.GameUpdateCount + 15;
			}
			if (Main.GameUpdateCount >= _evadeUntil) return false;
			p.controlJump = true;
			p.controlLeft = _evadeDir < 0; p.controlRight = _evadeDir > 0;
			p.controlUseItem = false;
			return true;
		}

		static bool InTemple(Player p)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			if (!Predicates.InBounds(cx, cy)) return false;
			if (TempleCell(cx, cy)) return true;   // 11-27:站在神庙里没墙的洞里(挖掉的刺格)也算在神庙里
			return _entrance is { } e && Math.Abs(cx - e.x) <= 6 && Math.Abs(cy - e.y) <= 6;
		}

		static bool Passable(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile || t.IsActuated) return true;
			int type = t.TileType;
			// 锁着的丛林蜥蜴门(第 11 种)不算能过:没用神庙钥匙前门外那段不归这座神庙
			if (type == TileID.ClosedDoor && t.TileFrameY / 54 == 11) return false;
			return !Main.tileSolid[type] || Main.tileSolidTop[type] || Harvest.IsTrapTile(type) || type == TileID.ClosedDoor;
		}

		// 开工。返回 false 时 why 是原因
		public static bool Start(string mode, bool scaffold, bool goAltar, out string why, out string summary, (int x, int y)? entrance = null, bool clearAll = false)
		{
			summary = "";
			bool explore = mode == "explore", farm = mode == "farm";
			if (!explore && !farm && mode != "traps") { why = "bad_mode"; summary = "mode 只认 explore(探索:清陷阱+拿空挖掉箱子+到祭坛)/ farm(刷怪:入口和石巨人房间之间来回走,只打神庙怪)/ traps(只清陷阱)"; return false; }
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			Stop("重新开工");
			int sx = (int)(p.Center.X / 16f), sy = (int)((p.position.Y + p.height - 8f) / 16f);

			// 1. 洪泛
			var parent = new Dictionary<int, int>();
			var queue = new Queue<(int x, int y)>();
			int W = Main.maxTilesX;
			int Key(int x, int y) => y * W + x;
			if (!Passable(sx, sy)) { for (int dy = -1; dy >= -3 && !Passable(sx, sy); dy--) sy += -1; }
			if (!Passable(sx, sy)) { why = "start_blocked"; return false; }
			parent[Key(sx, sy)] = -1;
			queue.Enqueue((sx, sy));
			var traps = new HashSet<(int x, int y)>();
			List<int> routeChain = null;
			var chestSet = new HashSet<(int x, int y)>();
			var doors = new List<(int x, int y)>();
			var leaks = new List<(int x, int y)>();   // 神庙墙到头、外面还能走的格(入口通道通向丛林)
			(int x, int y)? altarCell = null;
			int minX = sx, maxX = sx, minY = sy, maxY = sy;
			bool sawTemple = false;
			var dirs = new (int dx, int dy)[] { (0, 1), (-1, 0), (1, 0), (0, -1) };
			while (queue.Count > 0 && parent.Count < MaxCells)
			{
				var (x, y) = queue.Dequeue();
				var t = Main.tile[x, y];
				if (t.HasTile && Harvest.IsTrapAt(x, y)) traps.Add((x, y));
				if (t.HasTile && t.TileType == TileID.LihzahrdAltar && altarCell == null) altarCell = (x, y);
				if (t.HasTile && t.TileType is TileID.ClosedDoor or TileID.OpenDoor && !doors.Any(d => Math.Abs(d.x - x) <= 2 && Math.Abs(d.y - y) <= 3)) doors.Add((x, y));
				if (t.HasTile && t.TileType is TileID.Containers or TileID.Containers2)
					chestSet.Add((x - t.TileFrameX % 36 / 18, y - t.TileFrameY % 36 / 18));
				if (t.WallType == TempleWall) sawTemple = true;
				minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
				foreach (var (dx, dy) in dirs)
				{
					int nx = x + dx, ny = y + dy;
					if (!Predicates.InBounds(nx, ny) || parent.ContainsKey(Key(nx, ny)) || !Passable(nx, ny)) continue;
					// 11-27:神庙里没墙的洞(刺格背后常没墙)也算神庙里,不然那几格刺漏清、还被当成"外面"的入口
					bool inTemple = Main.tile[nx, ny].WallType == TempleWall || EnclosedByTemple(nx, ny);
					bool nearStart = Math.Abs(nx - sx) <= OutsideStartRadius && Math.Abs(ny - sy) <= OutsideStartRadius;
					// 门格本身常常没有神庙墙(入口门嵌在外墙上),也算进来,不然认不出入口门
					bool isDoor = Main.tile[nx, ny].HasTile && Main.tile[nx, ny].TileType is TileID.ClosedDoor or TileID.OpenDoor;
					if (!inTemple && !nearStart && !isDoor) { if (leaks.Count < 200) leaks.Add((nx, ny)); continue; }
					parent[Key(nx, ny)] = Key(x, y);
					queue.Enqueue((nx, ny));
				}
			}
			if (!sawTemple) { why = "not_in_temple"; summary = $"脚下 ({sx},{sy}) 附近 {OutsideStartRadius} 格内没有连着的神庙通道(背景墙不是神庙砖墙)"; return false; }

			// 2. 排顺序:深度优先先序,通往祭坛那一支最后走
			var onRoute = new HashSet<int>();
			if (altarCell is { } ac)
				for (int k = Key(ac.x, ac.y); k != -1; k = parent[k]) onRoute.Add(k);
			var children = new Dictionary<int, List<int>>();
			foreach (var kv in parent)
			{
				if (kv.Value == -1) continue;
				if (!children.TryGetValue(kv.Value, out var l)) children[kv.Value] = l = new List<int>();
				l.Add(kv.Key);
			}
			var preorder = new Dictionary<int, int>();
			var stack = new Stack<int>();
			stack.Push(Key(sx, sy));
			while (stack.Count > 0)
			{
				int k = stack.Pop();
				preorder[k] = preorder.Count;
				if (!children.TryGetValue(k, out var ch)) continue;
				// 先压通往祭坛的那一支(最后才弹出来),其余按离得近的后压先走
				foreach (var c in ch.OrderByDescending(c => onRoute.Contains(c) ? 1 : 0)) stack.Push(c);
			}
			int Pre(int x, int y) { int best = int.MaxValue; for (int dx = 0; dx < 2; dx++) for (int dy = 0; dy < 2; dy++) if (preorder.TryGetValue(Key(x + dx, y + dy), out int i)) best = Math.Min(best, i); return best; }
			_towerList.Clear(); _towerNext = 0; _towerStep = 0; _towersBuilt = 0; _badFloors.Clear(); _hooksUsed = 0; _spikeAborts = 0; _teardownTried.Clear(); _dangerZones.Clear(); _safePos = null; _safeHist.Clear(); _retreatFull = false; _evades = 0; _holdUntil = 0; _dangerHolds = 0; _releaseHook = false; _hookTried = (-1, -1);
			// 压力板全清(主播:"所有的压力板都可以挖掉,这样就不会遇到被陷阱打死的问题了"),但不单独先跑一遍整座神庙(11-20 测试:一块块满神庙走,来回走回头路):
			// 和刺一起按路线顺序走,挑下一格时 25 格内有压力板就先挖它,见 TickClear
			var sorted = traps.OrderBy(t => Pre(t.x, t.y)).ToList();
			// 【挖不到的先分出来,不派】(11-27 bug 3:要清的木尖刺 (5223,1132)、压力板埋在神庙砖下面,斧钻 200 挖不动神庙砖(要 210),
			// 一直重选同一处、寻路一直 waiting)。开工时按三条分:
			//   ① 陷阱本身挖不动(镐力不够/原版不让挖)→ 跳过,记原因;
			//   ② 站位要连得上:身边那片站位得和人在的神庙通道连通(洪泛里的格),隔着砖的另一个小空腔不算;
			//   ③ 周围 4 格连一格连通的空格都没有 = 埋在神庙砖里:镐力 < 210 跳过,记"埋在砖里";有锯刃镐(210)就照常派,寻路会挖进去
			int bestPick = BestPick(p);
			bool strongPick = bestPick >= LihzahrdPick;
			bool Conn(int x, int y) => Predicates.InBounds(x, y) && parent.ContainsKey(Key(x, y));
			bool StandConn((int x, int y) t)
			{
				for (int y = t.y - 4 - Arm; y <= t.y + 6 + Arm; y++)
					for (int x = t.x - 6 - Arm; x <= t.x + 5 + Arm; x++)
						if (Conn(x, y) && Standable(x, y)) return true;
				return false;
			}
			bool AirConn((int x, int y) t)
			{
				for (int y = t.y - 4; y <= t.y + 4; y++)
					for (int x = t.x - 4; x <= t.x + 4; x++)
						if (Conn(x, y) && BodyClear(x, y)) return true;
				return false;
			}
			var unreach = new List<(int x, int y, string cat, string why)>();
			var reachable = new List<(int x, int y)>();
			var orderSet = new HashSet<(int x, int y)>();
			foreach (var t in sorted)
			{
				string dw = DigBlock(t, bestPick);
				if (dw != null) { unreach.Add((t.x, t.y, "pick", dw)); continue; }
				bool standConn = StandConn(t);
				bool airConn = standConn || AirConn(t);
				if (!strongPick && !airConn) { unreach.Add((t.x, t.y, "buried", $"埋在神庙砖里(周围 4 格没有连通的空格),要镐力 {LihzahrdPick} 才挖得进去,身上最好的镐力 {bestPick}")); continue; }
				reachable.Add(t);
				if (standConn || strongPick && (StandReach(t) || !airConn)) orderSet.Add(t);
			}
			_order = reachable.Where(orderSet.Contains).ToList();
			_towerList.AddRange(reachable.Where(t => !orderSet.Contains(t)));
			_orderPre = _order.Select(t => Pre(t.x, t.y)).ToList();
			_chests = explore ? chestSet.Where(c => Chest.FindChest(c.x, c.y) >= 0).Select(c => (c.x, c.y, Pre(c.x, c.y))).OrderBy(c => c.Item3).ToList() : new();

			// 刷怪模式的巡逻路线:入口 → 祭坛那条洪泛路径,每 18 格取一个航点
			// 入口门:门旁边 4 格内有不是神庙砖墙的空格(外面的丛林通道)。神庙里面的门两边都是神庙墙
			_entrance = null;
			// 入口:洪泛碰到"外面"(能走、背景墙不是神庙墙)的地方。离它最近的门(40 格内)算入口门,没有门就用那一格
			if (leaks.Count > 0)
			{
				var lk = leaks[0];
				int bd = int.MaxValue;
				foreach (var d in doors) { int dd = leaks.Min(l => Math.Abs(l.x - d.x) + Math.Abs(l.y - d.y)); if (dd < bd) { bd = dd; _entrance = d; } }
				if (bd > 40) _entrance = lk;
			}
			// 原版神庙只有一扇门,就是入口门(外面常常是实心的丛林泥,洪泛碰不到"外面")
			if (_entrance == null && doors.Count == 1) _entrance = doors[0];
			if (entrance is { } ge) _entrance = ge;
			// 还认不出:用上一次探索模式开工的位置(主播的用法是从入口进来先探索)
			if (_entrance == null && _lastExploreStart is { } ls) _entrance = ls;
			if (explore) _lastExploreStart = (sx, sy);
			_route.Clear();
			if (altarCell is { } ra)
			{
				var chain = new List<int>();
				// 巡逻路线从入口门里侧开始(主播:"从开头到石巨人房间来回走");找不到入口门就从人现在的位置
				int from = -1;
				if (_entrance is { } en)
				{
					int bestD = int.MaxValue;
					for (int x = en.x - 8; x <= en.x + 8; x++)
						for (int y = en.y - 6; y <= en.y + 3; y++)
							if (parent.ContainsKey(Key(x, y)) && Main.tile[x, y].WallType == TempleWall && !(Main.tile[x, y].HasTile && Main.tile[x, y].TileType is TileID.ClosedDoor or TileID.OpenDoor))
							{ int dd = Math.Abs(x - en.x) + Math.Abs(y - en.y); if (dd < bestD) { bestD = dd; from = Key(x, y); } }
				}
				if (from >= 0)
				{
					var par2 = new Dictionary<int, int> { [from] = -1 };
					var q2 = new Queue<int>(); q2.Enqueue(from);
					int goal = Key(ra.x, ra.y);
					while (q2.Count > 0 && !par2.ContainsKey(goal))
					{
						int k = q2.Dequeue(); int x = k % W, y = k / W;
						foreach (var (dx, dy) in dirs)
						{
							int nk = Key(x + dx, y + dy);
							if (!parent.ContainsKey(nk) || par2.ContainsKey(nk)) continue;
							par2[nk] = k; q2.Enqueue(nk);
						}
					}
					if (par2.ContainsKey(goal)) for (int k = goal; k != -1; k = par2[k]) chain.Add(k);
				}
				if (chain.Count == 0) for (int k = Key(ra.x, ra.y); k != -1; k = parent[k]) chain.Add(k);
				chain.Reverse();
				routeChain = chain;
				// 航点贴到脚下的地板上:洪泛走的是空格,大房间里链上的格常在半空(11-20 实测比地板高 8 行,
				// NearestStand 半径 6 找不到站位,巡逻在原地每秒失败一次)
				for (int i = 0; i < chain.Count; i += 18)
				{
					var w = SnapFloor(chain[i] % W, chain[i] / W);
					if (_route.Count == 0 || _route[^1] != w) _route.Add(w);
				}
				_route.Add((ra.x - 3, ra.y + 1));
			}
			if (farm && _route.Count < 2) { why = "no_altar"; summary = "洪泛没连到石巨人祭坛,刷怪模式没有路线(先用 explore 把路清开,或站到神庙通道里再开)"; return false; }
			_templeMinX = minX; _templeMaxX = maxX; _templeMinY = minY; _templeMaxY = maxY;

			// 【只清路线上的】(11-20 主播:"不在路径上的刺就不清了,当然 boss 房还要清干净"):
			// 入口门 → 祭坛那条洪泛路径 3 格内(顺着能走的格数,不隔墙)的刺和压力板 + 石巨人房间(祭坛左右 45、上 35 下 8)里的全部。
			// {"clear":"all"} 照旧全清。箱子不管在不在路上都拿
			_clearAll = clearAll || altarCell == null || routeChain == null;
			int offRoute = 0;
			if (!_clearAll)
			{
				var near = new HashSet<int>(routeChain);
				var frontier = new List<int>(routeChain);
				for (int d = 0; d < 3; d++)
				{
					var nextF = new List<int>();
					foreach (int k in frontier)
					{
						int x = k % W, y = k / W;
						foreach (var (dx, dy) in dirs)
						{
							int nk = Key(x + dx, y + dy);
							if (parent.ContainsKey(nk) && near.Add(nk)) nextF.Add(nk);
						}
					}
					frontier = nextF;
				}
				var a = altarCell.Value;
				// 压力板一律清(11-20 测试:走到路线外踩了没清的板,尖球陷阱放出一堆尖球,被打死);刺只清路线上的
				bool Keep((int x, int y) t) => IsPlate(t.x, t.y) || near.Contains(Key(t.x, t.y))
					|| Math.Abs(t.x - a.x) <= 45 && t.y >= a.y - 35 && t.y <= a.y + 8;
				offRoute = _order.Count(q => !Keep(q)) + _towerList.Count(q => !Keep(q)) + unreach.Count(u => !Keep((u.x, u.y)));
				unreach.RemoveAll(u => !Keep((u.x, u.y)));   // 11-27:路线外本来就不清的,不算"挖不到跳过"
				var keepIdx = Enumerable.Range(0, _order.Count).Where(i => Keep(_order[i])).ToList();
				_order = keepIdx.Select(i => _order[i]).ToList();
				_orderPre = keepIdx.Select(i => _orderPre[i]).ToList();
				var tk = _towerList.Where(Keep).ToList();
				_towerList.Clear(); _towerList.AddRange(tk);
			}
			_offRoute = offRoute; _routeLeft = 0;

			// 3. 方块快照(脚手架收尾用)
			_x0 = Math.Max(1, minX - 6); _y0 = Math.Max(1, minY - 6);
			_w = Math.Min(Main.maxTilesX - 2, maxX + 6) - _x0 + 1; _h = Math.Min(Main.maxTilesY - 2, maxY + 6) - _y0 + 1;
			_hadTile = new bool[_w * _h];
			for (int y = 0; y < _h; y++)
				for (int x = 0; x < _w; x++)
					_hadTile[y * _w + x] = Main.tile[_x0 + x, _y0 + y].HasTile;

			_altar = altarCell;
			_scaffold = scaffold; _goAltar = goAltar && altarCell != null; _explore = explore;
			_chestNext = _chestStep = _chestsLooted = _chestsMined = _chestsSkipped = 0; _chestNav = 0; _chestNotes.Clear(); _chestSeen.Clear();
			_next = 0; _done.Clear(); _batch.Clear(); _retryList.Clear(); _retryNext = 0; _skippedList.Clear();
			_total = _order.Count + _towerList.Count + unreach.Count; _cleared = _skipped = _scaffoldRemoved = _scaffoldLeft = _navId = _batches = 0;
			_skipBy.Clear(); _skipDetail.Clear(); _towerSkipWhy = "";
			foreach (var u in unreach) NoteSkip((u.x, u.y), u.cat, u.why);
			if (unreach.Count > 0) DiagLog.Write($"[temple] 开工就挖不到的 {unreach.Count} 格先跳过(不派、不反复选):{SkipByText()};头几格 {string.Join(" ", unreach.Take(6).Select(u => $"({u.x},{u.y}){u.why}"))}");
			_note = "";
			_started = Main.GameUpdateCount;
			Outcome = "running"; Reason = "";
			_farm = farm; _routeIdx = 0; _routeDir = 1; _laps = 0; _chased = 0; _farmNav = 0; _chaseNpc = -1; _patrolPending = true;
			_farmBan.Clear(); _lastFarmGo = 0; _fightSince = 0; _lostSince = 0; _fightHp = 0; _farmKills = 0; _patrolFails = 0; _lastPatrolFailed = false; _sameSpotFails = 0; _unstickUntil = 0; _unsticks = 0; _lastFailPos = (-1, -1);
			_stuckBatches = 0; _stuckRescues = 0; _rescueMode = 0; _stuckItems.Clear(); _stuckNote = ""; _progressAt = Main.GameUpdateCount; _progressPos = (ActExecutor.OriginCx(p), ActExecutor.OriginCy(p)); _progressKey = -1;
			if (farm && _route.Count > 0)
			{
				// 从离人最近的航点开始巡逻,别先跑回入口
				var me = p.Bottom / 16f; int bi = 0; float bdd = float.MaxValue;
				for (int i = 0; i < _route.Count; i++) { float dd = Math.Abs(_route[i].x - me.X) + Math.Abs(_route[i].y - me.Y); if (dd < bdd) { bdd = dd; bi = i; } }
				_routeIdx = bi;
			}
			SetPh(farm ? Ph.Farm : Ph.Clear);
			int blocks = BlockStock(p);
			if (farm) { summary = $"刷怪模式:{(_entrance is { } fe ? $"入口门 ({fe.x},{fe.y})" : "(没认出入口门,从脚下)")}和石巨人祭坛之间 {_route.Count} 个航点来回走,看到神庙里的怪先打(神庙外的丛林怪不追);神庙里还有 {_order.Count} 格刺和压力板没清"; DiagLog.Write($"[temple] 开工 {summary}"); return true; }
			summary = $"{(explore ? "探索模式" : "清陷阱模式")}:神庙连通 {parent.Count} 格(范围 {minX}~{maxX} × {minY}~{maxY}),刺和压力板 {_total} 格要清{(_clearAll ? "(全清)" : $"(只清入口到祭坛路线 3 格内和石巨人房间;路线外 {_offRoute} 格不清)")}(其中 {_towerList.Count} 格站着够不着,钩爪/搭平台挖{(unreach.Count > 0 ? $";{unreach.Count} 格挖不到先跳过:{SkipByText()}" : "")}){(explore ? $",箱子 {_chests.Count} 个(拿空再挖掉)" : "")};"
				+ (altarCell is { } a2 ? $"石巨人祭坛在 ({a2.x},{a2.y}),最后清去祭坛那条路" : "没找到祭坛(洪泛没连到),只清陷阱")
				+ (_entrance is { } e2 ? $";入口门 ({e2.x},{e2.y})" : ";没认出入口门(门两边都是神庙墙)") + (doors.Count > 0 ? $";门 {string.Join(" ", doors.Take(6).Select(d => $"({d.x},{d.y})"))}" : "")
				+ (scaffold && blocks < 20 ? $";身上能垫的方块只有 {blocks} 个,够不着的高处可能搭不上去" : "");
			DiagLog.Write($"[temple] 开工 {summary}");
			return true;
		}

		static int BlockStock(Player p)
		{
			int n = 0;
			for (int i = 0; i < 50; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.createTile >= 0 && (Main.tileSolid[it.createTile] || TileID.Sets.Platforms[it.createTile])) n += it.stack;
			}
			return n;
		}

		static void SetPh(Ph ph) { _ph = ph; _phStarted = Main.GameUpdateCount; }

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { Finish("stopped", "no_player"); return; }
			// 11-21(C1):箱子开着(Stash 开的也算)就记下来:联机这时服务器已经把内容发过来了
			if (p.chest >= 0 && p.chest < Main.chest.Length && Main.chest[p.chest] is { } oc) _chestSeen.Add((oc.x, oc.y));
			if (p.dead) { PillarUp.CeilingRow = -1; return; }   // 死了等复活再接着(复活后要从出生点走回来,寻路会处理)
			bool touching = _ph == Ph.Tower && _towerStep is 2 or 3 or 10 or 11 && TouchingTrap(p);
			_spikeTouchTicks = touching ? _spikeTouchTicks + 1 : 0;
			// 擦一下刺(25 血)不撤:贴着刺超过 1.5 秒或血掉到六成以下才撤(11-20 主播:"为什么在反复拆除放置好的脚手架"——贴着刺墙搭的柱子一擦就拆,旁边那格又搭又拆)
			if (touching && (_spikeTouchTicks > 90 || p.statLife < p.statLifeMax2 * 0.6f))
			{
				// 【碰到刺立刻收手】:停柱子、松钩、取消寻路,拆掉这根脚手架,这格先跳过
				if (PillarUp.IsRunning) PillarUp.Stop();
				if (NavBusy(_towerNav)) Nav.Game.NavRunner.CancelFromOutside("神庙:碰到刺了");
				_spikeAborts++;
				TowerSkip($"碰到刺了(血 {p.statLife}/{p.statLifeMax}),先撤");
				_releaseHook = true;
				return;
			}
			if (Main.GameUpdateCount < _evadeUntil) return;   // 正在躲陷阱弹幕:别发新的活(寻路/挖刺的按键会盖掉躲的按键)
			if (DangerHold(p)) return;
			if (RescueTick(p)) return;   // 11-27 集成:卡在零出路起点时脱困 / 收工
			// 【柱子放不上就放弃】PillarUp 放不上时会叫寻路"走到够得着",寻路一看已经在了就报到了,来回循环、人站着不动(11-20 主播:"咋又卡住啦")。
			// 4 秒一格都没放上就停掉,这格跳过
			if (_ph == Ph.Tower && _towerStep == 2 && PillarUp.IsRunning)
			{
				if (PillarUp.Placed != _pillarPlaced) { _pillarPlaced = PillarUp.Placed; _pillarProgressAt = Main.GameUpdateCount; }
				else if (Main.GameUpdateCount - _pillarProgressAt > 240)
				{
					PillarUp.Stop();
					TowerSkip($"柱子第 {PillarUp.Placed + 1} 格放不上(4 秒没进展)");
					return;
				}
			}
			if (Harvest.IsRunning || Stash.IsRunning || PillarUp.IsRunning || PetBank.IsRunning) return;
			switch (_ph)
			{
				case Ph.Clear: TickClear(p); break;
				case Ph.Chest: TickChest(p); break;
				case Ph.Retry: TickRetry(p); break;
				case Ph.Tower: TickTower(p); break;
				case Ph.Teardown: TickTeardown(p); break;
				case Ph.GoAltar: TickGo(p); break;
				case Ph.Farm: TickFarm(p); break;
			}
		}

		static void Tally()
		{
			int bestPick = BestPick(Main.LocalPlayer);
			if (_batch.Count > 0) _talliedSkip.Clear();   // 脚手架第 5 步每帧都调 Tally(批是空的),别把刚记的清掉
			foreach (var t in _batch)
			{
				if (_ph != Ph.Clear && Harvest.IsTrapAt(t.x, t.y)) _talliedSkip.Add(t);
				if (!Harvest.IsTrapAt(t.x, t.y)) _cleared++;
				else if (_ph == Ph.Clear && _batchInterrupted && _batchIdx.TryGetValue(t, out int bi)) _done.Remove(bi);   // 被躲弹幕打断的:放回第一轮重排,不算够不着
				// 11-27(bug 3):挖不动的不进第二轮(搭脚手架上去也挖不动),直接记跳过
				else if (DigBlock(t, bestPick) is { } dw) NoteSkip(t, "pick", dw);
				else if (_ph == Ph.Clear) _towerList.Add(t);
				else if (Harvest.NavBanned(t.x, t.y)) NoteSkip(t, "nav", "寻路走不到(规划失败已拉黑)");
				else NoteSkip(t, "other", "这一轮没挖掉:" + (Harvest.Reason ?? ""));
			}
			_batch.Clear();
			_batchIdx.Clear();
			_batchInterrupted = false;
		}

		static void TickClear(Player p)
		{
			if (StuckCheck(p)) return;
			Tally();
			while (_next < _order.Count || _chestNext < _chests.Count)
			{
				// 路线上先到箱子就先开箱
				if (_chestNext < _chests.Count && (_next >= _order.Count || _chests[_chestNext].pre <= _orderPre[_next])) { BeginChest(p); return; }
				int stopPre = _chestNext < _chests.Count ? _chests[_chestNext].pre : int.MaxValue;
				// 【按路线顺序的前 30 格里挑离人最近的】(11-20 主播:"卡住啦"——严格按顺序时,没挖成剩下的散在各处,轮到就横穿半座神庙,
				// 人一直站着"规划中")。挑最近的一格,再带上它 8 格内的,一批最多 6 格;大方向照旧顺着路线往祭坛走
				var window = new List<int>();
				int dangerSkipped = 0;
				for (int i = _next; i < _order.Count && window.Count < 30 && _orderPre[i] < stopPre; i++)
				{
					if (_done.Contains(i)) continue;
					if (!Harvest.IsTrapAt(_order[i].x, _order[i].y)) { _done.Add(i); _cleared++; }
					else if (!InDanger(_order[i])) window.Add(i);
					else dangerSkipped++;
				}
				while (_next < _order.Count && _done.Contains(_next)) _next++;
				if (window.Count == 0)
				{
					// 剩下的都在刚挨过打的那片:先等(60 秒后那片解除),别在这里死循环
					if (dangerSkipped > 0) return;
					if (_next < _order.Count && _orderPre[_next] < stopPre) continue;
					if (_chestNext < _chests.Count) { BeginChest(p); return; }
					break;
				}
				int pcx = ActExecutor.OriginCx(p), pcy = ActExecutor.OriginCy(p);
				// 挑下一格:25 格内有压力板先挖板子(去掉附近陷阱的开关);其余按"远近 + 在路线上排得靠前"挑,不往回挑
				int Dist(int i) => Math.Abs(_order[i].x - pcx) + 2 * Math.Abs(_order[i].y - pcy);
				var platesNear = window.Where(i => IsPlate(_order[i].x, _order[i].y) && Dist(i) <= 25).ToList();
				int i0 = platesNear.Count > 0 ? platesNear.OrderBy(Dist).First()
					: window.Select((i, rank) => (i, rank)).OrderBy(q => Dist(q.i) + 3 * q.rank).First().i;
				var c0 = _order[i0];
				var pick = window.Where(i => Math.Abs(_order[i].x - c0.x) <= 8 && Math.Abs(_order[i].y - c0.y) <= 8)
					.OrderBy(i => Math.Abs(_order[i].x - c0.x) + Math.Abs(_order[i].y - c0.y)).Take(BatchSize).ToList();
				foreach (int i in pick) _done.Add(i);
				while (_next < _order.Count && _done.Contains(_next)) _next++;
				var cand = pick.Select(i => _order[i]).ToList();
				// 11-27(bug 3):派之前再看一眼挖不挖得动(开工后换了镐、上面压了东西):挖不动的记跳过,不派给采集走过去白挥
				int bp = BestPick(p);
				foreach (var c in cand.ToList()) if (DigBlock(c, bp) is { } dw) { NoteSkip(c, "pick", dw); cand.Remove(c); }
				if (cand.Count == 0) continue;
				_batchIdx.Clear(); foreach (int i in pick) _batchIdx[_order[i]] = i;
				if (Harvest.StartTrapList(cand, $"神庙第{++_batches}批", out string why, _started)) { _batch = cand; MarkBatch(p); return; }
				if (why == "no_pickaxe") { Finish("failed", "no_pickaxe"); return; }
				// 11-21(B1):这批全在规划连着失败的那片:不走了,照"站着够不着"记进第二轮(路线模式下石巨人房外的直接跳过)
				if (why.StartsWith("nav_cluster")) { _batch = cand; Tally(); }
			}
			// 第一轮完了:没挖掉的按顺序一格一格再试
			var left = _towerList.Where(t => Harvest.IsTrapAt(t.x, t.y)).ToList();
			// 【第二轮只清石巨人房】(11-20 主播:"只清石巨人房"):路线模式下,路线上站着够不着的(多半在天花板、角落,走路碰不到)记下来跳过,
			// 不再跑回去搭脚手架;石巨人房间里的照样钩爪/搭平台清干净。{"clear":"all"} 照旧全清
			if (!_clearAll && _altar is { } ba)
			{
				var outside = left.Where(t => !InBossRoom(t, ba)).ToList();
				_routeLeft = outside.Count;
				foreach (var t in outside) NoteSkip(t, "route", "路线上站着够不着(只清石巨人房,不搭脚手架回去挖)");
				left = left.Where(t => InBossRoom(t, ba)).ToList();
				if (outside.Count > 0) DiagLog.Write($"[temple] 路线上站着够不着的 {outside.Count} 格不跑回去挖(只清石巨人房)");
			}
			_towerList.Clear(); _towerList.AddRange(left); _towerNext = 0; _towerStep = 0;
			DiagLog.Write($"[temple] 第一轮完:挖掉 {_cleared},还剩 {_towerList.Count} 格站着够不着,搭脚手架挖");
			SetPh(_scaffold && _towerList.Count > 0 ? Ph.Tower : Ph.Teardown);
			_teardownTries = 0;
		}

		static void TickRetry(Player p)
		{
			if (StuckCheck(p)) return;
			Tally();
			while (_retryNext < _retryList.Count)
			{
				var t = _retryList[_retryNext++];
				if (!Harvest.IsTrapAt(t.x, t.y)) { _cleared++; continue; }
				var one = new List<(int x, int y)> { t };
				if (Harvest.StartTrapList(one, $"神庙补挖({t.x},{t.y})", out string rwhy, _started)) { _batch = one; MarkBatch(p); return; }
				if (rwhy.StartsWith("nav_cluster")) NoteSkip(t, "nav", "走不过去的那片(连着规划失败)");   // 11-21:走不过去的那片,记够不着
			}
			SetPh(Ph.Teardown);
			_teardownTries = 0;
		}

		static int _teardownTries;

		// ───── 搭脚手架挖够不着的刺(主播 11-20:"够不到的刺就用脚手架挖完后把脚手架也挖了") ─────
		// 一格一格:找刺正下方(左右 3 列内)的地板 → 走过去 → 身边往上铺一列平台(没有平台用方块,PillarUp)
		// → 飞/跳上平台顶(ControlTick 按键)→ 挖手够得着的刺 → 从上往下把这一列拆掉。收尾的 Teardown 再兜底拆漏下的
		static readonly List<(int x, int y)> _towerList = new();
		static int _towerNext, _towerStep, _towerNav, _towerCol, _towerBase, _towerTop, _towerTile, _towersBuilt, _climbTicks;
		static (int x, int y) _towerTrap, _towerFloor;
		static readonly List<(int x, int y)> _badFloors = new();
		static uint _towerAt;
		static bool _climbJump, _climbManual;
		const int TowerMaxRows = 45;
		// 主播 11-20:「用完就拆脚手架」。每根挖完刺当场从上往下拆(人就站在柱子上,不用再走过去);收尾 Teardown 只兜底拆寻路垫的、架桥的
		static bool _teardownEach = true, _hookFirst, _clearAll;
		static int _offRoute, _routeLeft;
		static bool InBossRoom((int x, int y) t, (int x, int y) a) => Math.Abs(t.x - a.x) <= 45 && t.y >= a.y - 35 && t.y <= a.y + 8;
		static int _pillarPlaced = -1; static uint _pillarProgressAt;
		static void StartFloorWalk(Player p) { _hookFirst = false; _towerStep = 21; TickTower(p); }
		static int _towerCeil = -1, _spikeAborts, _spikeTouchTicks;

		// 这几列从脚往上,第一格刺/压力板的行(不超过 trapY);没有就返回 trapY
		static int CeilingAbove(int x0, int x1, int feet, int trapY)
		{
			for (int y = feet - 1; y >= trapY; y--)
				for (int x = x0; x <= x1; x++)
					if (Harvest.IsTrapAt(x, y)) return y;
			return trapY;
		}

		// 身子外扩 2 像素碰到刺(和原版扎人的判定差不多宽)
		static bool TouchingTrap(Player p)
		{
			int x0 = (int)((p.position.X - 2f) / 16f), x1 = (int)((p.position.X + p.width + 2f) / 16f);
			int y0 = (int)((p.position.Y - 2f) / 16f), y1 = (int)((p.position.Y + p.height + 2f) / 16f);
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
					if (Harvest.IsTrapAt(x, y) && Main.tile[x, y].TileType != TileID.PressurePlates && TileID.Sets.PressurePlate[Main.tile[x, y].TileType] == -1) return true;
			return false;
		}
		static int _hx, _hy, _hooksUsed;
		static bool _hookHeld, _releaseHook;
		static (int x, int y) _hookTried = (-1, -1);

		static bool SolidBrick(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && !Main.tile[x, y].IsActuated
			&& Main.tileSolid[Main.tile[x, y].TileType] && !Main.tileSolidTop[Main.tile[x, y].TileType] && !Harvest.IsTrapTile(Main.tile[x, y].TileType);

		// 钩点:刺周围 3 格内的实心砖(不是刺),朝人这边有空面(钩头打得到),在钩爪射程里;离刺近的优先
		static bool PickHook(Player p, (int x, int y) t, out int hx, out int hy)
		{
			hx = hy = -1;
			float range = (Nav.Game.NavSnapshot.ProfileOf(p) is var pr && pr.HookRangePx > 0f ? pr.HookRangePx : 0f) - 12f;
			if (range <= 0f) return false;
			int best = int.MaxValue;
			for (int x = t.x - 3; x <= t.x + 3; x++)
				for (int y = t.y - 3; y <= t.y + 1; y++)
				{
					if (!SolidBrick(x, y)) continue;
					int side = p.Center.X < x * 16f ? x - 1 : x + 1;
					// 钩头要从空格那面打进来:下面一格空就从下面,不然朝人那一侧空也行
					(int x, int y) face = Passable(x, y + 1) && !Harvest.IsTrapAt(x, y + 1) ? (x, y + 1) : Passable(side, y) && !Harvest.IsTrapAt(side, y) ? (side, y) : (-1, -1);
					if (face.x < 0) continue;
					var c = new Microsoft.Xna.Framework.Vector2(x * 16f + 8f, y * 16f + 8f);
					if (Microsoft.Xna.Framework.Vector2.Distance(c, p.Center) > range) continue;
					if (!Collision.CanHitLine(p.Center - new Microsoft.Xna.Framework.Vector2(1, 1), 2, 2, new Microsoft.Xna.Framework.Vector2(face.x * 16f + 7f, face.y * 16f + 7f), 2, 2)) continue;
					int score = Math.Abs(x - t.x) + Math.Abs(y - t.y);
					if (score < best) { best = score; hx = x; hy = y; }
				}
			return hx >= 0;
		}

		// 有钩头挂住了(原版钩头 ai[0]==2 = 挂住)。钩到的不一定是瞄的那块砖(旁边的刺也能挂),挂住就能吊着挖
		static bool Latched(Player p)
		{
			for (int i = 0; i < p.grapCount && i < p.grappling.Length; i++)
			{
				int k = p.grappling[i];
				if (k >= 0 && k < Main.maxProjectiles && Main.projectile[k].active && Main.projectile[k].ai[0] == 2f) return true;
			}
			return false;
		}
		static int _hookPressed;

		static bool HookedNear(Player p, int hx, int hy)
		{
			var at = new Microsoft.Xna.Framework.Vector2(hx * 16f + 8f, hy * 16f + 8f);
			for (int i = 0; i < p.grapCount && i < p.grappling.Length; i++)
			{
				int k = p.grappling[i];
				if (k >= 0 && k < Main.maxProjectiles && Main.projectile[k].active && Microsoft.Xna.Framework.Vector2.Distance(Main.projectile[k].Center, at) < 30f) return true;
			}
			return false;
		}

		// 这格刺附近有没有站着就够得着的站位(原版手长:横 5、竖 4,按身子 2×3 算)。没有就直接排进搭脚手架
		static bool StandReach((int x, int y) t)
		{
			for (int y = t.y - 4 - Arm; y <= t.y + 6 + Arm; y++)
				for (int x = t.x - 6 - Arm; x <= t.x + 5 + Arm; x++)
					if (Standable(x, y)) return true;
			return false;
		}

		static bool BodyClear(int x, int y)
		{
			for (int c = x; c <= x + 1; c++)
				for (int r = y - 2; r <= y; r++)
					if (!Passable(c, r) || Main.tile[c, r].HasTile && Harvest.IsTrapTile(Main.tile[c, r].TileType)) return false;
			return true;
		}

		static bool Floor(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) && !Harvest.IsTrapTile(t.TileType);
		}

		static bool Standable(int x, int y) => BodyClear(x, y) && (Floor(x, y + 1) || Floor(x + 1, y + 1));

		static int TowerItem(Player p, out int tile)
		{
			tile = -1;
			int solid = -1, solidTile = -1;
			for (int i = 0; i < 50; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.createTile < 0 || it.stack < 1) continue;
				if (TileID.Sets.Platforms[it.createTile]) { tile = it.createTile; return it.type; }
				if (solid < 0 && Main.tileSolid[it.createTile] && !Main.tileFrameImportant[it.createTile] && !TileID.Sets.Falling[it.createTile] && !Harvest.IsTrapTile(it.createTile))
				{ solid = it.type; solidTile = it.createTile; }
			}
			tile = solidTile;
			return solid;
		}

		static void TowerSkip(string why)
		{
			var t = _towerTrap;
			_towerSkipWhy = why;
			if (_towerCol <= 0) NoteSkip(t, "scaffold", why);   // 搭了的,拆完(第 5 步)再数
			DiagLog.Write($"[temple] 脚手架挖 ({t.x},{t.y}) 没成:{why}");
			_towerStep = _towerCol > 0 ? 5 : 0;   // 已经搭了就先拆
		}

		static void TickTower(Player p)
		{
			switch (_towerStep)
			{
				case 0:
				{
					// 挑离人最近的(第一轮挖完人常在祭坛那头,按路线顺序会让人来回横穿神庙)
					int gone = _towerList.RemoveAll(q => !Harvest.IsTrapAt(q.x, q.y));
					_cleared += gone; _towerNext += gone;
					if (_towerList.Count == 0) { SetPh(Ph.Teardown); _teardownTries = 0; return; }
					int pcx = ActExecutor.OriginCx(p), pcy = ActExecutor.OriginCy(p);
					_towerTrap = _towerList.OrderBy(q => (InDanger(q) ? 100000 : 0) + Math.Abs(q.x - pcx) + 2 * Math.Abs(q.y - pcy)).First();
					_towerList.Remove(_towerTrap);
					_towerNext++;
					_towerCol = 0;
					_towerSkipWhy = "";
					var t0 = _towerTrap;
					// 11-27(bug 3):挖不动的不去搭脚手架/钩(上去也挖不动),记跳过换下一格
					if (DigBlock(t0, BestPick(p)) is { } tdw) { NoteSkip(t0, "pick", tdw); DiagLog.Write($"[temple] ({t0.x},{t0.y}) 挖不动,跳过:{tdw}"); return; }
					// 【先钩爪、后走路】钩爪 31 格,从人现在的位置就钩得着刺旁边的砖就直接钩,不先走到刺下面的地板(神庙里走路规划很慢,第二轮大多耗在这)
					if (PickHook(p, t0, out _hx, out _hy) && Microsoft.Xna.Framework.Vector2.Distance(new Microsoft.Xna.Framework.Vector2(_hx * 16f + 8f, _hy * 16f + 8f), p.Center) <= 25 * 16f)
					{
						_hookFirst = true; _hookTried = t0; _hookHeld = false; _hooksUsed++; _hookPressed = 0;
						_towerAt = Main.GameUpdateCount;
						_towerStep = 10;
						DiagLog.Write($"[temple] 从这里直接钩 ({_hx},{_hy}) 吊着挖 ({t0.x},{t0.y})");
						return;
					}
					StartFloorWalk(p);
					return;
				}
				case 20:
					StartFloorWalk(p);
					return;
				case 21:
				{
					var t = _towerTrap;
					// 刺正下方(左右 3 列)的地板
					(int x, int y)? spot = null;
					foreach (int dx in new[] { 0, -1, 1, -2, 2, -3, 3 })
					{
						int c = t.x + dx;
						for (int y = t.y + 1; y <= t.y + TowerMaxRows; y++)
						{
							if (Main.tile[c, y].HasTile && Harvest.IsTrapTile(Main.tile[c, y].TileType)) continue;
							if (!Passable(c, y)) { if (Floor(c, y) && BodyClear(c, y - 1)) spot = (c, y - 1); break; }
							// 刺常是贴墙一竖条:跳过接着往下找(以前碰到刺就停,88 格报"没有地板")
						}
						if (spot != null) break;
					}
					// 刺坑底的刺(刺下面是砖,上面没地板可站):站到刺上方,让寻路在刺上面架一排平台过去(横着架桥比竖着搭快),收尾时一起拆
					if (spot == null && Passable(t.x, t.y - 1) && BodyClear(t.x, t.y - 1)) { spot = (t.x, t.y - 1); DiagLog.Write($"[temple] ({t.x},{t.y}) 是坑底的刺,站到它上面一格(寻路会架平台)"); }
					if (spot is not { } sp) { TowerSkip($"下面 {TowerMaxRows} 行内没有能站的地板"); return; }
					if (_badFloors.Any(b => Math.Abs(b.x - sp.x) <= 3 && Math.Abs(b.y - sp.y) <= 2)) { TowerSkip($"下面的地板 ({sp.x},{sp.y}) 刚才走不到"); return; }
					_towerFloor = sp;
					_towerNav = Nav.Game.NavRunner.ReserveId();
					Nav.Game.NavRunner.Go(_towerNav, Floor(sp.x, sp.y + 1) || Floor(sp.x + 1, sp.y + 1) ? new Nav.Core.NearestStand(new Nav.Core.TilePos(sp.x, sp.y), 4) : new Nav.Core.StandAt(new Nav.Core.TilePos(sp.x, sp.y)));
					_towerAt = Main.GameUpdateCount;
					_towerStep = 1;
					DiagLog.Write($"[temple] 搭脚手架挖 ({t.x},{t.y}):先去下面的地板 ({sp.x},{sp.y})");
					return;
				}
				case 1:
				{
					if (NavBusy(_towerNav)) { if (Main.GameUpdateCount - _towerAt > 60 * 60) { Nav.Game.NavRunner.CancelFromOutside("脚手架:去地板超时"); _badFloors.Add(_towerFloor); TowerSkip("走不到下面的地板(60 秒)"); } return; }
					var st = Nav.Game.NavRunner.StateOf(_towerNav);
					if (st is { } s1 && s1.State != "arrived") { _badFloors.Add(_towerFloor); TowerSkip($"走不到下面的地板:{s1.State} {s1.Reason}"); return; }
					var t = _towerTrap;
					int feet = ActExecutor.OriginCy(p);
					var (bl, br) = Predicates.BodyCols(p);
					// 平台顶离上面最低那根刺隔一行:人站上去头顶还有一格空(以前顶在 t.y+4,头贴着刺,一碰就扣血)
					int ceil = CeilingAbove(bl - 1, br + 2, feet, t.y);
					int top = Math.Max(t.y + 4, ceil + 5);
					// 站在地板上就够得着:直接挖
					if (feet - 6 <= t.y) { _towerStep = 4; return; }
					// 【先试钩爪】(主播 11-20:"可以用钩爪钩在刺附近的墙面,然后挖掉"):刺旁边 3 格内找一块砖钩上去,吊着挖,挖完按跳松钩。
					// 钩不上再搭平台
					if (_hookTried != t && PickHook(p, t, out _hx, out _hy))
					{
						_hookTried = t; _hookHeld = false; _hooksUsed++; _hookPressed = 0;
						_towerAt = Main.GameUpdateCount;
						_towerStep = 10;
						DiagLog.Write($"[temple] 钩 ({_hx},{_hy}) 吊着挖 ({t.x},{t.y})");
						return;
					}
					if (_hookTried != t) { _hookTried = t; DiagLog.Write($"[temple] ({t.x},{t.y}) 旁边 3 格内没有钩得着的砖(钩爪 {Nav.Game.NavSnapshot.ProfileOf(p).HookRangePx / 16f:0} 格),搭平台"); }
					int n = feet - top + 1;
					if (n > TowerMaxRows) { TowerSkip($"要搭 {n} 格,太高"); return; }
					int col = -1;
					foreach (int c in new[] { br + 1, bl - 1, br + 2, bl - 2 })
					{
						bool clear = true;
						if (!Floor(c, feet + 1) && !(Main.tile[c, feet].HasTile && TileID.Sets.Platforms[Main.tile[c, feet].TileType])) clear = false;   // 第一块平台要有东西托着,不然放不上(11-20 卡在 (2086,1316) 死循环)
						for (int y = top; y <= feet && clear; y++) if (!Passable(c, y) || Main.tile[c, y].HasTile && !TileID.Sets.Platforms[Main.tile[c, y].TileType]) clear = false;
						if (clear) { col = c; break; }
					}
					if (col < 0) { TowerSkip("身子两边那一列不空,搭不了"); return; }
					int item = TowerItem(p, out int tileType);
					if (item < 0) { TowerSkip("身上没有平台也没有能垫的方块"); return; }
					PillarUp.CeilingRow = ceil;
					if (!PillarUp.Start(item.ToString(), n, col, out string why)) { TowerSkip("搭柱子没开成:" + why); return; }
					_pillarPlaced = -1; _pillarProgressAt = Main.GameUpdateCount;
					_towerCol = col; _towerBase = feet; _towerTop = top; _towerTile = tileType; _towerCeil = ceil;
					_towersBuilt++;
					_towerAt = Main.GameUpdateCount;
					_towerStep = 2;
					DiagLog.Write($"[temple] 在 {col} 列搭 {n} 格({Lang.GetItemNameValue(item)}),顶在 {top} 行");
					return;
				}
				case 10:
					if (HookedNear(p, _hx, _hy) || Latched(p)) { _towerStep = 11; _towerAt = Main.GameUpdateCount; return; }
					if (Main.GameUpdateCount - _towerAt > 45) { DiagLog.Write($"[temple] 钩不上 ({_hx},{_hy}),改搭平台(grapCount={p.grapCount} 按过钩={_hookPressed} 钩爪栏={p.miscEquips[4]?.Name})"); _towerStep = _hookFirst ? 20 : 1; _hookFirst = false; }
					return;
				case 11:
					if (p.grappling[0] < 0 && Main.GameUpdateCount - _towerAt > 5) { DiagLog.Write("[temple] 钩子掉了,改搭平台"); _towerStep = _hookFirst ? 20 : 1; _hookFirst = false; return; }
					// 刚挂上那几帧人还没被拉动(速度也是 0),至少等 12 帧再看停没停
					if (Main.GameUpdateCount - _towerAt < 12 || p.velocity.Length() > 0.3f && Main.GameUpdateCount - _towerAt < 90) return;
					_towerStep = 4;
					return;
				case 2:
					if (PillarUp.Outcome != "done") { TowerSkip("搭柱子没搭完:" + PillarUp.Outcome + " " + PillarUp.Reason); return; }
					_climbTicks = 0; _climbJump = false; _climbManual = false;
					// 爬上去先交给寻路(旁边一列、十几行高的平台顶,一跳/一飞就到);寻路没到再按键兜底(ControlTick)
					_towerNav = Nav.Game.NavRunner.ReserveId();
					Nav.Game.NavRunner.Go(_towerNav, new Nav.Core.StandAt(new Nav.Core.TilePos(_towerCol, _towerTop - 1)));
					_towerAt = Main.GameUpdateCount;
					_towerStep = 3;
					return;
				case 3:
				{
					if (!_climbManual)
					{
						if (NavBusy(_towerNav) && Main.GameUpdateCount - _towerAt < 60 * 20) return;
						var cst = Nav.Game.NavRunner.StateOf(_towerNav);
						if (NavBusy(_towerNav)) Nav.Game.NavRunner.CancelFromOutside("脚手架:爬顶超时");
						if (cst is { State: "arrived" }) { _towerStep = 4; return; }
						DiagLog.Write($"[temple] 寻路没爬上脚手架顶({cst?.State} {cst?.Reason}),改按键爬");
						_climbManual = true; _climbTicks = 0;
					}
					var (bl, br) = Predicates.BodyCols(p);
					bool on = p.velocity.Y == 0f && ActExecutor.OriginCy(p) == _towerTop - 1 && bl <= _towerCol && br >= _towerCol;
					if (on || ++_climbTicks > 60 * 10) { _towerStep = 4; if (!on) DiagLog.Write("[temple] 10 秒没爬上脚手架顶,就地试着挖"); }
					return;
				}
				case 4:
				{
					int slot = ClearWay.PickSlot(p);
					var tool = slot >= 0 ? p.inventory[slot] : null;
					var t = _towerTrap;
					var list = new List<(int x, int y)>();
					for (int x = t.x - 8; x <= t.x + 8; x++)
						for (int y = t.y - 6; y <= t.y + 6; y++)
							if (Harvest.IsTrapAt(x, y) && tool != null && Reach.CanMineWith(p, x, y, tool)) list.Add((x, y));
					_towerStep = 5;
					if (list.Count > 0 && Harvest.StartTrapList(list, $"脚手架上挖({t.x},{t.y})", out _)) { _batch = list; return; }
					if (Harvest.IsTrapAt(t.x, t.y)) { _towerSkipWhy = "钩上/站上脚手架还是够不着"; DiagLog.Write($"[temple] 脚手架上还是够不着 ({t.x},{t.y})"); }
					return;
				}
				case 5:
				{
					Tally();
					if (p.grappling[0] >= 0) { _releaseHook = true; return; }   // 吊在钩上:先按跳松钩(ControlTick)
					_releaseHook = false;
					if (_towerCol <= 0) { _towerStep = 0; return; }
					// _teardownEach=false 时留到收尾统一拆(神庙墙上的平台都算我们搭的)
					if (!_teardownEach) { PillarUp.CeilingRow = -1; if (Harvest.IsTrapAt(_towerTrap.x, _towerTrap.y) && !_talliedSkip.Contains(_towerTrap)) NoteSkip(_towerTrap, "scaffold", _towerSkipWhy.Length > 0 ? _towerSkipWhy : "钩爪/脚手架挖完还在"); _towerCol = 0; _towerStep = 0; return; }
					// 从上往下拆这一列
					for (int y = _towerTop; y <= _towerBase; y++)
					{
						var tl = Main.tile[_towerCol, y];
						if (!tl.HasTile || tl.TileType != _towerTile) continue;
						if (Harvest.StartTile(_towerCol, y, out _, force: true)) return;
						break;
					}
					PillarUp.CeilingRow = -1;
					if (Harvest.IsTrapAt(_towerTrap.x, _towerTrap.y) && !_talliedSkip.Contains(_towerTrap)) NoteSkip(_towerTrap, "scaffold", _towerSkipWhy.Length > 0 ? _towerSkipWhy : "钩爪/脚手架挖完还在");
					_towerCol = 0;
					_towerStep = 0;
					return;
				}
			}
		}

		// 爬脚手架的按键(StateSnapshotPlayer 每帧调,排在 Harvest.Tick 后)。低于顶就一直按跳(有翅膀就飞),落在中间的平台上松一帧再按;
		// 脚高过顶了才横着挪到柱子上方,松开跳落上去
		public static void ControlTick(Player p)
		{
			if (p == null || p.dead) return;
			if (IsRunning && Evade(p)) return;
			if (IsRunning && _rescueMode > 0 && Main.GameUpdateCount < _unstickUntil)
			{
				RescueControl(p);
				return;
			}
			if (_ph == Ph.Farm && Main.GameUpdateCount < _unstickUntil)
			{
				// 刷怪脱困:往开阔那边走,前几帧跳一下(11-20 巡航落在墙上 2 格高凹槽的砖角上,寻路 bad_start 连失败 6 分钟)
				p.controlLeft = _unstickDir < 0; p.controlRight = _unstickDir > 0;
				p.controlJump = _unstickUntil - Main.GameUpdateCount > 20;
				return;
			}
			if (_ph != Ph.Tower) return;
			if (_towerStep == 10)
			{
				Cursor.AimTile(_hx, _hy);
				if (!_hookHeld) p.releaseHook = true;
				p.controlHook = true; _hookHeld = true; _hookPressed++;
				return;
			}
			if (_releaseHook && p.grappling[0] >= 0) { p.controlJump = true; p.releaseJump = true; return; }
			if (_towerStep != 3 || !_climbManual) return;
			int feet = ActExecutor.OriginCy(p);
			var (bl, br) = Predicates.BodyCols(p);
			bool over = bl <= _towerCol && br >= _towerCol;
			if (feet > _towerTop - 2 && !(over && feet == _towerTop - 1 && p.velocity.Y == 0f))
			{
				if (p.velocity.Y == 0f) { _climbJump = !_climbJump; p.controlJump = _climbJump; }
				else p.controlJump = true;
				if ((int)(p.position.Y / 16f) <= _towerCeil + 2) p.controlJump = false;   // 头快到刺了就松开
				return;
			}
			if (!over)
			{
				p.controlJump = feet > _towerTop - 3;
				if (br < _towerCol) p.controlRight = true; else if (bl > _towerCol) p.controlLeft = true;
			}
		}


		// 开工时没有、现在有的方块:人(寻路/挖刺时)搭上去的。神庙砖、刺、压力板、门、家具不算
		static List<(int x, int y)> NewBlocks()
		{
			var list = new List<(int x, int y)>();
			if (_hadTile == null) return list;
			for (int y = 0; y < _h; y++)
				for (int x = 0; x < _w; x++)
				{
					int tx = _x0 + x, ty = _y0 + y;
					var t = Main.tile[tx, ty];
					// 神庙里原本没有平台:神庙墙上的平台一律是人搭的(含上一次开工、中途重启前留下的)
					if (t.HasTile && TileID.Sets.Platforms[t.TileType] && t.WallType == TempleWall) { list.Add((tx, ty)); continue; }
					if (_hadTile[y * _w + x]) continue;
					if (!t.HasTile) continue;
					int type = t.TileType;
					if (Harvest.IsTrapTile(type) || type is TileID.LihzahrdBrick or TileID.LihzahrdAltar or TileID.Traps or TileID.ClosedDoor or TileID.OpenDoor or TileID.Torches) continue;
					if (!(Main.tileSolid[type] || TileID.Sets.Platforms[type]) || Main.tileFrameImportant[type] && !TileID.Sets.Platforms[type]) continue;
					list.Add((tx, ty));
				}
			return list;
		}

		static void TickTeardown(Player p)
		{
			var blocks = NewBlocks();
			// 一块一块拆(11-20:"按物品挖"一次要满地图走,规划超时、还顺路捡钱币星星,最后 12 块桥板没拆掉):
			// 每次挑最近的、没试过的一块,不捡掉落;每块只试一次
			var todo = blocks.Where(b => !_teardownTried.Contains(b)).ToList();
			if (todo.Count > 0 && _scaffold)
			{
				int pcx = ActExecutor.OriginCx(p), pcy = ActExecutor.OriginCy(p);
				var b0 = todo.OrderBy(b => Math.Abs(b.x - pcx) + Math.Abs(b.y - pcy)).First();
				_teardownTried.Add(b0);
				if (Harvest.StartTile(b0.x, b0.y, out _, force: true, noGather: true)) { _scaffoldRemoved++; return; }
				return;
			}
			if (blocks.Count == 0 || true)
			{
				_scaffoldLeft = blocks.Count;
				if (blocks.Count > 0) _note = $"还剩 {blocks.Count} 块脚手架没拆掉,第一块在 ({blocks[0].x},{blocks[0].y})";
				if (_goAltar && _altar is { } a)
				{
					_navId = Nav.Game.NavRunner.Go(a.x - 3, a.y + 1);
					Nav.Game.NavRunner.MarkTravel(_navId);
					DiagLog.Write($"[temple] 去祭坛 ({a.x},{a.y}) 旁边,寻路 #{_navId}");
					SetPh(Ph.GoAltar);
					return;
				}
				Finish("done", Summary());
				return;
			}
			_teardownTries++;
			var counted = new HashSet<(int, int)>(blocks);
			bool ok = Harvest.StartKinds(blocks, t => t.HasTile, 0, "拆神庙脚手架", false, null, out string why);
			DiagLog.Write($"[temple] 拆脚手架 {blocks.Count} 块 第{_teardownTries}次{(ok ? "" : " 没开成:" + why)}");
			_lastTeardown = blocks.Count;
			if (!ok) _teardownTries = 3;
		}

		static int _lastTeardown;
		static readonly HashSet<(int x, int y)> _teardownTried = new();

		// ───── 探索模式:箱子 ─────
		// 走到箱子跟前 → 拿空(Stash 按条件取,半径 3 只开这一个)→ 挖掉。背包满了拿不空就不挖,记一笔接着走
		static void BeginChest(Player p)
		{
			var c = _chests[_chestNext];
			if (Chest.FindChest(c.x, c.y) < 0) { _chestNext++; return; }
			_chestNav = Nav.Game.NavRunner.ReserveId();
			Nav.Game.NavRunner.Go(_chestNav, new Nav.Core.ReachTile(new Nav.Core.TilePos(c.x, c.y), true));
			_chestStep = 0; _chestBanked = false; _chestOpenTries = 0; _chestReopened = false;
			_chestStepAt = Main.GameUpdateCount;
			DiagLog.Write($"[temple] 去箱子 ({c.x},{c.y}) 第 {_chestNext + 1}/{_chests.Count} 个,寻路 #{_chestNav}");
			SetPh(Ph.Chest);
		}

		static void ChestDone(bool ok, string note)
		{
			var c = _chests[_chestNext];
			if (!ok) { _chestsSkipped++; _chestNotes.Add($"({c.x},{c.y}) {note}"); DiagLog.Write($"[temple] 箱子 ({c.x},{c.y}) 没弄完:{note}"); }
			else DiagLog.Write($"[temple] 箱子 ({c.x},{c.y}) 拿空挖掉了");
			_chestNext++;
			SetPh(Ph.Clear);
		}

		static void TickChest(Player p)
		{
			var c = _chests[_chestNext];
			int idx = Chest.FindChest(c.x, c.y);
			switch (_chestStep)
			{
				case 0:
					var st = Nav.Game.NavRunner.StateOf(_chestNav);
					if (st == null || st.Value.State is "running" or "planning" or "paused" or "queued" or "waiting")
					{
						if (Main.GameUpdateCount - _chestStepAt > 60 * 90) { Nav.Game.NavRunner.CancelFromOutside("神庙箱子寻路超时"); ChestDone(false, "走不到(90 秒)"); }
						return;
					}
					if (st.Value.State != "arrived") { ChestDone(false, $"走不到:{st.Value.State} {st.Value.Reason}"); return; }
					_chestStep = 1;
					return;
				case 1:
					if (idx < 0) { _chestsMined++; ChestDone(true, ""); return; }
					if (Chest.IsLocked(c.x, c.y))
					{
						// 神庙里锁着的是丛林蜥蜴箱:原版打完世纪之花点一下就开(不要钥匙)。别的锁箱要钥匙,跳过
						if (NPC.downedPlantBoss && Main.tile[c.x, c.y].WallType == TempleWall && Chest.Unlock(c.x, c.y))
						{
							if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.LockAndUnlock, -1, -1, null, p.whoAmI, 1f, c.x, c.y);
							DiagLog.Write($"[temple] 丛林蜥蜴箱 ({c.x},{c.y}) 解锁");
							return;
						}
						ChestDone(false, NPC.downedPlantBoss ? "锁着的箱子(要对应的钥匙),没开也没挖" : "锁着的丛林蜥蜴箱:要先打世纪之花才开得了");
						return;
					}
					// 11-21(C1):联机只信这一趟真打开过的箱子;没开过的先开(挖零伤害回来的也再开一次)
					bool mp = Main.netMode == NetmodeID.MultiplayerClient;
					bool known = (!mp || _chestSeen.Contains((c.x, c.y))) && !_chestReopened;
					if (known && Main.chest[idx].item.All(it => it == null || it.IsAir)) { _chestStep = 3; return; }
					if (ThrowItems.FreeSlots() < 3 && !_chestBanked && PetBank.HasPet(p)) { _chestBanked = true; if (PetBank.Start("deposit", "", 0, "", out _)) return; }
					if (ThrowItems.FreeSlots() < 1) { ChestDone(false, "背包满了(小鲸鱼也存不下),没拿也没挖"); return; }
					_chestOpenTries++;
					if (!Stash.StartTakeWhere((pl, it) => true, "神庙箱子里的东西", 6, out string twhy)) { ChestDone(false, $"开箱没开成(人在 ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})):" + twhy); return; }
					_chestStep = 2;
					return;
				case 2:
					// 11-21(C1):联机 Stash 没真打开这个箱子(服务器没回/别人开着):再开一次,还不行就不挖(挖了服务器也不让,白挥)
					if (Main.netMode == NetmodeID.MultiplayerClient && !_chestSeen.Contains((c.x, c.y)))
					{
						if (_chestOpenTries < 2) { DiagLog.Write($"[temple] 箱子 ({c.x},{c.y}) 没打开({Stash.Reason}),再开一次"); _chestStep = 1; return; }
						ChestDone(false, $"联机开了 {_chestOpenTries} 次没打开(服务器没发内容),不知道空不空,没挖:{Stash.Reason}");
						return;
					}
					if (idx >= 0 && Main.chest[idx].item.Any(it => it != null && !it.IsAir)) { ChestDone(false, "没拿空(背包满了?),不挖"); return; }
					_chestsLooted++;
					_chestStep = 3;
					return;
				case 3:
					if (idx < 0) { _chestsMined++; ChestDone(true, ""); return; }
					if (!Harvest.StartTile(c.x, c.y, out string mwhy, force: true, noGather: false)) { ChestDone(false, "挖不了:" + mwhy); return; }
					_chestStep = 4;
					return;
				case 4:
					if (idx < 0 || !Main.tile[c.x, c.y].HasTile || !Main.tileContainer[Main.tile[c.x, c.y].TileType]) { _chestsMined++; ChestDone(true, ""); }
					// 11-21(C1):挖箱子零伤害 = 服务器那边箱子里还有东西(客户端看着是空的):当没拿空,回去开箱拿完再挖,只回去一次
					else if (Main.netMode == NetmodeID.MultiplayerClient && !_chestReopened && (Harvest.Reason ?? "") is var hr && (hr.Contains("no_damage") || hr.Contains("no_progress")))
					{
						DiagLog.Write($"[temple] 箱子 ({c.x},{c.y}) 挖了零伤害({hr}),多半里面还有东西,回去开箱");
						_chestReopened = true;
						_chestSeen.Remove((c.x, c.y));
						_chestOpenTries = 0;
						_chestStep = 1;
					}
					else ChestDone(false, "挖了没掉:" + Harvest.Reason);
					return;
			}
		}

		// ───── 刷怪模式 ─────
		// 入口 → 祭坛的航点来回走(到头掉头)。神庙里的怪(怪身上那格背景墙是神庙砖墙)40 格内:看得见、24 格内的停下打(战斗自己开火),
		// 看不见或远的走过去;神庙外的丛林怪不追。一直跑到 /temple_mode_stop
		static readonly List<(int x, int y)> _route = new();
		static int _routeIdx, _routeDir = 1, _laps, _chased, _farmNav, _chaseNpc = -1;
		static int _templeMinX, _templeMaxX, _templeMinY, _templeMaxY;
		static bool _farm;
		static string _farmTarget = "";
		const int FarmSight = 40;

		static bool TempleNpc(NPC n) =>
			n.active && !n.friendly && !n.townNPC && n.lifeMax > 5 && !n.dontTakeDamage && n.type != NPCID.TargetDummy
			&& Predicates.InBounds((int)(n.Center.X / 16f), (int)(n.Center.Y / 16f))
			&& Main.tile[(int)(n.Center.X / 16f), (int)(n.Center.Y / 16f)].WallType == TempleWall;

		static bool NavBusy(int id)
		{
			var st = id > 0 ? Nav.Game.NavRunner.StateOf(id) : null;
			return st != null && st.Value.State is "running" or "planning" or "paused" or "queued" or "waiting";
		}

		// 11-20 实测:原来隔墙的怪也追,怪在头顶 40 行的墙后面,神庙里规划又慢,每帧换一只追、新寻路把旧的取代掉,
		// 7 分钟追了 866 次一步没动。现在:巡逻为主,只追看得见的;盯住一只直到它死/看不见 3 秒;
		// 追不到(寻路没到)或站着打 12 秒它没掉血就拉黑 30 秒;寻路最多 1 秒发一次
		static readonly Dictionary<int, uint> _farmBan = new();
		static uint _lastFarmGo, _fightSince, _lostSince;
		static int _fightHp, _farmKills;
		const int FightNear = 24;

		static bool FarmBanned(int i) => _farmBan.TryGetValue(i, out var until) && Main.GameUpdateCount < until;
		static void FarmBan(int i, string why)
		{
			_farmBan[i] = Main.GameUpdateCount + 60 * 30;
			DiagLog.Write($"[temple] 刷怪:{Main.npc[i].TypeName}#{i} 先不管 30 秒({why})");
		}

		static void FarmGo(Nav.Core.TilePos goal)
		{
			_lastFarmGo = Main.GameUpdateCount;
			_farmNav = Nav.Game.NavRunner.ReserveId();
			Nav.Game.NavRunner.Go(_farmNav, new Nav.Core.NearestStand(goal, 10));
		}

		// 从 (x,y) 往下找第一块能踩的(实心或平台),返回站在它上面那一行;40 行内没有就原样返回
		static (int x, int y) SnapFloor(int x, int y)
		{
			for (int yy = y; yy < y + 40 && Predicates.InBounds(x, yy + 1); yy++)
			{
				var below = Main.tile[x, yy + 1];
				if (below.HasTile && !below.IsActuated && (Main.tileSolid[below.TileType] || Main.tileSolidTop[below.TileType]))
					return (x, yy);
			}
			return (x, y);
		}

		static bool Seen(Player p, NPC n) => Collision.CanHitLine(p.position, p.width, p.height, n.position, n.width, n.height);

		static void TickFarm(Player p)
		{
			uint now = Main.GameUpdateCount;
			if (now < _unstickUntil) return;
			bool navBusy = NavBusy(_farmNav);
			bool canGo = now - _lastFarmGo >= 60;

			// 正在盯的那只
			if (_chaseNpc >= 0)
			{
				var c = Main.npc[_chaseNpc];
				if (!TempleNpc(c) || FarmBanned(_chaseNpc))
				{
					if (!c.active) _farmKills++;
					DropChase(navBusy, c.active ? "怪走出神庙/拉黑" : "怪死了");
					navBusy = false;
				}
				else
				{
					bool seen = Seen(p, c);
					float d = Microsoft.Xna.Framework.Vector2.Distance(c.Center, p.Center) / 16f;
					if (seen) _lostSince = 0; else if (_lostSince == 0) _lostSince = now;
					_farmTarget = $"{c.TypeName}#{_chaseNpc}{(seen ? " 看得见" : " 隔着墙")} {d:0}格";
					if (!seen && now - _lostSince > 180) { DropChase(navBusy, "看不见 3 秒"); navBusy = false; }
					else if (seen && d < FightNear)
					{
						// 站着打(战斗自己开火);12 秒没掉血就不管它
						if (navBusy) { Nav.Game.NavRunner.CancelFromOutside("神庙刷怪:停下打 " + c.TypeName); _farmNav = 0; }
						if (_fightSince == 0 || c.life < _fightHp) { _fightSince = now; _fightHp = c.life; }
						else if (now - _fightSince > 60 * 12) { FarmBan(_chaseNpc, "站着打 12 秒没掉血"); DropChase(false, "打不着"); }
						return;
					}
					else
					{
						_fightSince = 0;
						if (navBusy) return;
						// 上一次追它的寻路结束了还没到跟前:到不了
						if (_farmNav > 0 && Nav.Game.NavRunner.StateOf(_farmNav) is { } st && st.State != "arrived") { FarmBan(_chaseNpc, "寻路 " + st.State); DropChase(false, "追不到"); }
						else if (canGo) FarmGo(new Nav.Core.TilePos((int)(c.Center.X / 16f), (int)(c.Bottom.Y / 16f) - 1));
						return;
					}
				}
			}

			// 找新目标:只要看得见的
			int best = -1; float bd = float.MaxValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!TempleNpc(n) || FarmBanned(i)) continue;
				float d = Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center) / 16f;
				if (d > FarmSight || d >= bd || !Seen(p, n)) continue;
				bd = d; best = i;
			}
			if (best >= 0)
			{
				_chaseNpc = best; _chased++; _fightSince = 0; _lostSince = 0;
				if (bd >= FightNear && canGo)
				{
					if (navBusy) Nav.Game.NavRunner.CancelFromOutside("神庙刷怪:去打 " + Main.npc[best].TypeName);
					var n = Main.npc[best];
					FarmGo(new Nav.Core.TilePos((int)(n.Center.X / 16f), (int)(n.Bottom.Y / 16f) - 1));
				}
				else if (navBusy) { Nav.Game.NavRunner.CancelFromOutside("神庙刷怪:停下打 " + Main.npc[best].TypeName); _farmNav = 0; }
				return;
			}
			_farmTarget = "";
			if (navBusy || !canGo) return;
			if (_patrolPending)
			{
				// 打完怪/开工:从离人最近的航点接着往原方向走
				var me = p.Bottom / 16f; float bdd = float.MaxValue;
				for (int i = 0; i < _route.Count; i++) { float dd = Math.Abs(_route[i].x - me.X) + Math.Abs(_route[i].y - me.Y); if (dd < bdd) { bdd = dd; _routeIdx = i; } }
			}
			else if (_farmNav > 0)
			{
				var st = Nav.Game.NavRunner.StateOf(_farmNav);
				bool ok = st != null && st.Value.State == "arrived";
				_lastPatrolFailed = !ok;
				if (!ok)
				{
					_patrolFails++;
					// 不回头找最近的(11-20:最近的是前一个,往前一格又是没到的那个,原地撞了 5 分钟),下面直接越过它一个一个走
					DiagLog.Write($"[temple] 刷怪巡逻航点 {_routeIdx} {_route[_routeIdx]} 没到:{st?.State} {st?.Reason},越过它一个一个走");
					// 连着失败、人没挪窝(或者起点就站不住):手动往开阔那边走半秒再规划
					var here = ((int)(p.Center.X / 16f), (int)(p.Bottom.Y / 16f));
					_sameSpotFails = Math.Abs(here.Item1 - _lastFailPos.x) + Math.Abs(here.Item2 - _lastFailPos.y) <= 2 ? _sameSpotFails + 1 : 1;
					_lastFailPos = here;
					if (st?.Reason == "bad_start" || _sameSpotFails >= 3)
					{
						_unstickDir = OpenSide(p);
						_unstickUntil = now + (uint)(30 + 15 * Math.Min(_sameSpotFails, 4));
						_unsticks++;
						DiagLog.Write($"[temple] 刷怪脱困:在 {here} 连失败 {_sameSpotFails} 次,往{(_unstickDir < 0 ? "左" : "右")}走");
					}
				}
				else _sameSpotFails = 0;
				// 脱困期间别发寻路;_farmNav 清零,下次直接从越过的那个航点往前走
				if (now < _unstickUntil) { _farmNav = 0; return; }
				if (_routeIdx == (_routeDir > 0 ? _route.Count - 1 : 0))
				{
					_routeDir = -_routeDir;
					_laps++;
					DiagLog.Write($"[temple] 刷怪巡逻到头,掉头(第 {_laps} 趟,杀了 {_farmKills} 只)");
				}
			}
			_patrolPending = false;
			// 一次跳 4 个航点(约 70 格),少规划几次;失败过就一个一个走
			int step = _patrolFails > 0 && _lastPatrolFailed ? 1 : 4;
			_routeIdx = Math.Clamp(_routeIdx + step * _routeDir, 0, _route.Count - 1);
			var wp = _route[_routeIdx];
			FarmGo(new Nav.Core.TilePos(wp.x, wp.y));
		}
		static bool _patrolPending, _lastPatrolFailed;
		static int _patrolFails, _sameSpotFails, _unstickDir = 1, _unsticks;
		static uint _unstickUntil;
		static (int x, int y) _lastFailPos = (-1, -1);

		// 脚下这一行往左/往右各数 12 列,身子(脚行和往上 2 行)能过去的格多的那边;一样多往路线下一个航点那边
		static int OpenSide(Player p)
		{
			int fx = (int)(p.Center.X / 16f), fy = (int)(p.Bottom.Y / 16f) - 1;
			int Count(int dir)
			{
				int n = 0;
				for (int i = 1; i <= 12; i++)
				{
					int x = fx + dir * i;
					bool free = true;
					for (int y = fy - 2; y <= fy && free; y++)
						free = Predicates.InBounds(x, y) && !(Main.tile[x, y].HasTile && Main.tileSolid[Main.tile[x, y].TileType] && !Main.tileSolidTop[Main.tile[x, y].TileType]);
					if (!free) break;
					n++;
				}
				return n;
			}
			int l = Count(-1), r = Count(1);
			if (l != r) return l > r ? -1 : 1;
			if (_route.Count == 0) return p.direction >= 0 ? 1 : -1;   // 探索模式没有巡逻航点(11-27 集成:脱困也用这个)
			var wp = _route[Math.Clamp(_routeIdx, 0, _route.Count - 1)];
			return wp.x < fx ? -1 : 1;
		}

		// ───── 11-27 集成(新问题 1):卡在「零出路」的起点 ─────
		// 现场(Fix1127 单人,斧钻 200):钩爪上到 (5225,1179) 砖缝小台,从那里规划都是「展开=1 边=0」,每批几十帧 no_route 就失败、
		// 马上派下一批,4 分多钟 130 多批,清除数不涨、不收工,剩下的陷阱一批批被当成"站着够不着"甩进第二轮。
		// 现在:一批结束时人没挪窝(≤3 格)、这批一格都没挖掉 = 起点的问题。连 StuckBatches 批就先脱困(这几批放回第一轮重排),
		// 脱困按次加码:1 松钩往开阔那边走下去(按着下,穿平台)/ 2 反方向起跳(有翅膀会飞)/ 3 往之前站稳过、离这里 6 格以上的地方飞;
		// 脱困 MaxRescues 次还卡就收工报原因。另有看门狗:清陷阱阶段 WatchdogSec 秒没挪窝、这批也没少一格,同样脱困(兜 waiting 不动那种)
		const int StuckBatches = 3, MaxRescues = 3, WatchdogSec = 90;
		static int _stuckBatches, _stuckRescues, _rescueMode, _progressKey = -1;
		static readonly List<((int x, int y) t, int idx)> _stuckItems = new();
		static (int x, int y) _batchFrom, _rescueFrom, _progressPos, _rescueTarget = (-1, -1);
		static uint _rescueSettleUntil, _progressAt;
		static string _stuckNote = "";
		static (int x, int y) FeetOf(Player p) => (ActExecutor.OriginCx(p), ActExecutor.OriginCy(p));
		static int Manhattan((int x, int y) a, (int x, int y) b) => Math.Abs(a.x - b.x) + Math.Abs(a.y - b.y);

		static void MarkBatch(Player p) => _batchFrom = FeetOf(p);

		// TickClear/TickRetry 开头(Tally 之前)调:上一批是不是"起点出不去"
		static bool StuckCheck(Player p)
		{
			if (_batch.Count == 0) return false;
			bool progress = _batch.Any(t => !Harvest.IsTrapAt(t.x, t.y));
			bool moved = Manhattan(FeetOf(p), _batchFrom) > 3;
			if (progress || moved || _batchInterrupted)
			{
				_stuckBatches = 0; _stuckItems.Clear();
				if (progress) _stuckRescues = 0;   // 真挖掉了才算脱困成功,下次再卡重新给 MaxRescues 次
				return false;
			}
			_stuckBatches++;
			foreach (var t in _batch) if (_batchIdx.TryGetValue(t, out int bi)) _stuckItems.Add((t, bi));
			if (_stuckBatches < StuckBatches) return false;
			string hv = Harvest.Reason ?? "";
			if (hv.Length > 80) hv = hv.Substring(0, 80) + "…";
			string why = $"连续 {_stuckBatches} 批一格都没挖到、人没挪窝(采集:{hv})";
			// 第一次脱困:这几批是起点的问题,不是陷阱够不着,放回第一轮重排;再卡还是这片的,就照常进第二轮
			if (_ph == Ph.Clear && _stuckRescues == 0)
			{
				_batchInterrupted = true;
				Tally();
				int minIdx = int.MaxValue;
				foreach (var (t, bi) in _stuckItems) { _towerList.Remove(t); _done.Remove(bi); minIdx = Math.Min(minIdx, bi); }
				if (minIdx < _next) _next = minIdx;
			}
			else Tally();
			_stuckBatches = 0; _stuckItems.Clear();
			BeginRescue(p, why);
			return true;
		}

		static void BeginRescue(Player p, string why)
		{
			var here = FeetOf(p);
			_stuckNote = $"卡在 ({here.x},{here.y}):{why}";
			if (_stuckRescues >= MaxRescues)
			{
				if (Harvest.IsRunning) Harvest.Stop("神庙:卡住收工");
				Finish("failed", $"stuck: 卡在 ({here.x},{here.y}) 出不去,{why};脱困试了 {_stuckRescues} 次(松钩往下走、反方向跳、往之前站稳过的地方飞)都没用。"
					+ $"已清 {_cleared}/{_total} 格、跳过 {_skipped} 格。可以 /tp_mate 到队友身边或手动挪开后再发 /temple_mode");
				return;
			}
			_stuckRescues++; _unsticks++;
			if (Harvest.IsRunning) Harvest.Stop("神庙:脱困");
			if (Nav.Game.NavRunner.IsActive) Nav.Game.NavRunner.CancelFromOutside("神庙:脱困");
			_rescueMode = _stuckRescues;
			_rescueFrom = here;
			_rescueTarget = (-1, -1);
			if (_rescueMode == 1) _unstickDir = OpenSide(p);
			else if (_rescueMode == 2) _unstickDir = -_unstickDir;
			else
			{
				// 之前站稳过、离这里 6 格以上里最近的一处
				var far = _safeHist.Where(s => Manhattan(s, here) >= 6).OrderBy(s => Manhattan(s, here)).ToList();
				if (far.Count > 0) { _rescueTarget = far[0]; _unstickDir = far[0].x < here.x ? -1 : 1; }
				else _unstickDir = OpenSide(p);
			}
			uint now = Main.GameUpdateCount;
			_unstickUntil = now + (uint)(_rescueMode == 3 ? 75 : 45);
			_rescueSettleUntil = _unstickUntil + 150;
			string how = _rescueMode == 1 ? "松钩,往开阔那边走下去" : _rescueMode == 2 ? "反方向起跳" : _rescueTarget.x >= 0 ? $"往之前站稳过的 ({_rescueTarget.x},{_rescueTarget.y}) 飞" : "往开阔那边飞";
			DiagLog.Write($"[temple] 脱困第 {_stuckRescues}/{MaxRescues} 次:{_stuckNote};{how}(往{(_unstickDir < 0 ? "左" : "右")})");
		}

		// 每帧(StateSnapshotPlayer → ControlTick)按脱困的按法按键
		static void RescueControl(Player p)
		{
			uint left = _unstickUntil - Main.GameUpdateCount;
			if (p.grappling[0] >= 0) { p.controlJump = true; p.releaseJump = true; return; }   // 吊在钩上:先按跳松钩
			if (_rescueMode == 3 && _rescueTarget.x >= 0)
			{
				int cx = ActExecutor.OriginCx(p);
				_unstickDir = _rescueTarget.x < cx ? -1 : _rescueTarget.x > cx ? 1 : 0;
			}
			p.controlLeft = _unstickDir < 0; p.controlRight = _unstickDir > 0;
			if (_rescueMode == 1) { p.controlDown = true; p.controlJump = false; }
			else if (_rescueMode == 2) p.controlJump = left > 20;
			else p.controlJump = _rescueTarget.y < 0 || ActExecutor.OriginCy(p) > _rescueTarget.y - 1 ? left > 15 : false;
		}

		// Tick 里调:脱困进行中就不发新活;不在脱困时当看门狗
		static bool RescueTick(Player p)
		{
			uint now = Main.GameUpdateCount;
			var here = FeetOf(p);
			if (_rescueMode > 0)
			{
				if (now < _unstickUntil) return true;
				bool settled = p.velocity.Y == 0f && p.grappling[0] < 0;
				if (!settled && now < _rescueSettleUntil) return true;
				DiagLog.Write($"[temple] 脱困第 {_stuckRescues} 次做完:({_rescueFrom.x},{_rescueFrom.y}) → ({here.x},{here.y}),挪了 {Manhattan(here, _rescueFrom)} 格,接着清");
				_rescueMode = 0; _progressAt = now; _progressPos = here; _progressKey = -1;
				return false;
			}
			if (_ph is not (Ph.Clear or Ph.Retry)) { _progressAt = now; _progressPos = here; return false; }
			int key = _cleared * 16 + _batch.Count(t => Harvest.IsTrapAt(t.x, t.y));
			if (Manhattan(here, _progressPos) > 3 || key != _progressKey) { _progressAt = now; _progressPos = here; _progressKey = key; return false; }
			if (now - _progressAt < WatchdogSec * 60) return false;
			_progressAt = now;
			if (Harvest.IsRunning) { _batchInterrupted = false; Harvest.Stop("神庙:看门狗"); }
			BeginRescue(p, $"{WatchdogSec} 秒没挪窝、也没清掉一格(阶段 {_ph},采集 {Harvest.Outcome})");
			return true;
		}

		static void DropChase(bool navBusy, string why)
		{
			if (navBusy) Nav.Game.NavRunner.CancelFromOutside("神庙刷怪:" + why + ",接着巡逻");
			_chaseNpc = -1; _farmNav = 0; _fightSince = 0; _lostSince = 0; _patrolPending = true;
		}

		static void TickGo(Player p)
		{
			// 拆脚手架的计数:进 GoAltar 前最后一次 NewBlocks 之前拆掉的
			var st = Nav.Game.NavRunner.StateOf(_navId);
			if (st == null || st.Value.State is "running" or "planning" or "paused" or "queued" or "waiting")
			{
				if (Main.GameUpdateCount - _phStarted > 60 * 240) { Nav.Game.NavRunner.CancelFromOutside("神庙模式去祭坛超时"); Finish("done", Summary() + ";去祭坛 240 秒没到"); }
				return;
			}
			Finish("done", Summary() + (st.Value.State == "arrived" ? ";已到石巨人祭坛旁" : $";去祭坛没成:{st.Value.State} {st.Value.Reason}"));
		}

		static string Summary() => $"刺和压力板 {_total} 格,挖掉 {_cleared},够不着 {_skipped}" + (_skipped > 0 ? $"({SkipByText()})" : "") +(_explore ? $";箱子 {_chests.Count} 个,拿空 {_chestsLooted},挖掉 {_chestsMined},没弄完 {_chestsSkipped}" : "") + (_note.Length > 0 ? ";" + _note : "");

		public static string StatusJson()
		{
			var sb = new StringBuilder("{");
			sb.Append($"\"running\":{(IsRunning ? "true" : "false")},\"phase\":\"{_ph}\",\"outcome\":\"{Outcome}\",\"reason\":\"{Esc(Reason)}\"");
			sb.Append($",\"traps_total\":{_total},\"cleared\":{_cleared},\"skipped\":{_skipped},\"next\":{_next},\"retry_left\":{Math.Max(0, _retryList.Count - _retryNext)}");
			sb.Append($",\"scaffold_now\":{(IsRunning || _hadTile != null ? NewBlocks().Count : 0)},\"scaffold_left\":{_scaffoldLeft}");
			if (_altar is { } a) sb.Append($",\"altar\":[{a.x},{a.y}]");
			if (_entrance is { } en) sb.Append($",\"entrance\":[{en.x},{en.y}]");
			sb.Append($",\"mode\":\"{(_farm ? "farm" : _explore ? "explore" : "traps")}\",\"laps\":{_laps},\"route_points\":{_route.Count},\"route_idx\":{_routeIdx},\"chased\":{_chased},\"kills\":{_farmKills},\"patrol_fails\":{_patrolFails},\"unsticks\":{_unsticks},\"stuck_rescues\":{_stuckRescues},\"stuck_batches\":{_stuckBatches},\"stuck_note\":\"{Esc(_stuckNote)}\",\"banned\":{_farmBan.Count(kv => Main.GameUpdateCount < kv.Value)},\"farm_target\":\"{Esc(_farmTarget)}\",\"chests_total\":{_chests.Count},\"chests_looted\":{_chestsLooted},\"chests_mined\":{_chestsMined},\"chests_skipped\":{_chestsSkipped},\"chest_notes\":[{string.Join(",", _chestNotes.Take(10).Select(n => "\"" + Esc(n) + "\""))}]");
			sb.Append($",\"clear\":\"{(_clearAll ? "all" : "route")}\",\"off_route\":{_offRoute},\"route_unreached\":{_routeLeft}");
			sb.Append($",\"tower_left\":{_towerList.Count},\"tower_next\":{_towerNext},\"towers_built\":{_towersBuilt},\"hooks_used\":{_hooksUsed},\"spike_aborts\":{_spikeAborts},\"danger_holds\":{_dangerHolds},\"evades\":{_evades}");
			sb.Append($",\"skipped_cells\":[{string.Join(",", _skippedList.Take(20).Select(t => $"[{t.x},{t.y}]"))}]");
			// 11-27(bug 3):跳过的按原因分几类、每格为什么
			sb.Append($",\"skipped_by\":{{{string.Join(",", _skipBy.Select(kv => $"\"{kv.Key}\":{kv.Value}"))}}},\"skipped_text\":\"{Esc(SkipByText())}\"");
			sb.Append($",\"skipped_detail\":[{string.Join(",", _skipDetail.Take(20).Select(d => $"{{\"at\":[{d.x},{d.y}],\"why\":\"{Esc(d.why)}\"}}"))}]");
			sb.Append($",\"seconds\":{(_started == 0 ? 0 : (Main.GameUpdateCount - _started) / 60)},\"harvest\":\"{Esc(Harvest.Outcome)}\"");
			return sb.Append('}').ToString();
		}

		static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
	}

	public class TempleModeSystem : ModSystem
	{
		public override void PostUpdateEverything()
		{
			if (Main.dedServ || Main.gameMenu) return;
			TempleMode.Tick();
		}
	}
}
