using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【定点刷怪】/farm(11-09 直播提的,主播 11-10 定:站桩和来回巡逻都做;捡指定物品;拿到 N 个就停;地牢站位检查;背景墙要能检索)。
	//   stand :站在 a 点不动。打怪交给自动战斗(它只打看得见、打得到的),这里不追出去;被打走、走位离开超过 leash 格就走回 a
	//   patrol:在 a、b 两点之间来回走,到一头停 dwell 帧再往回(直播里"在两个地牢箱子之间来回")
	// 地上出现点名要的东西(radius 格内):交给 LootSweep 指定拾取,捡完回来接着刷。
	// 停:到时间;want 里每样东西背包里都攒够了;外部叫停。不自动回城。
	//
	// 【背景墙】原版刷怪按"刷出来那一格"的墙分(11-10 核对 IL,NPC.SpawnNPC 地牢段):
	//   墙 94/96/98(板墙 Slab)→ 种类 1;95/97/99(瓦墙 Tile)→ 种类 2;其余地牢墙(砖墙 7/8/9)→ 种类 0。
	//   圣骑士 290、骷髅特警 293 只在种类 0;骷髅狙击手 291 只在种类 1;战术骷髅 292 只在种类 2(都要打过世纪之花)。
	//   所以要刷谁,看的是人周围【能刷怪的地面】背后是什么墙,不是人背后那一格。
	// 这里不把"哪种怪要哪种墙"写死:开工和状态里报人周围刷怪范围内各种墙的能站格数(spawn_walls),
	// 另有 /find_walls 按墙 id/名字/组检索哪里多,由调用方自己挑地方
	public static class Farm
	{
		const string Log = "[farm]";
		// 原版刷怪范围(NPC.spawnRangeX/Y、safeRangeX/Y,像素 /16):离人横 62~84 列、竖 35~47 行的环
		const int SpawnX = 84, SpawnY = 47, SafeX = 62, SafeY = 35;

		enum Ph { Idle, Hold, Walk, Loot, Done }
		static Ph _ph = Ph.Idle;
		static bool _patrol, _toB;
		static int _ax, _ay, _bx, _by, _leash, _radius, _dwell, _frames, _legs, _lootRuns, _returns;
		// 站桩自己最近一次发的寻路目标(格),用来认出"别人发的寻路"
		static int _ourNavX = int.MinValue, _ourNavY = int.MinValue;
		static uint _deadline, _t0, _nextLootScan;
		static HashSet<int> _pick = new();
		static List<(int item, int count)> _want = new();
		static Dictionary<int, int> _have0 = new();
		static string _warn = "";

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Hold or Ph.Walk or Ph.Loot;
		// 导航现在是站桩/巡逻自己发的那趟(被顶掉的任务写"被谁顶掉"用,见 NavYield.NavOwner)
		public static bool OwnsNav => _ph == Ph.Walk && RecedingNav.Active && RecedingNav.RequestedWx == _ourNavX && RecedingNav.RequestedWy == _ourNavY;

		// 【贴地巡逻】(11-19 联机第五天 克 bug 5、鱼 bug 7):
		//   - 克在丛林地表巡逻刷巨型陆龟,一直在 y≈220 飞(地面 270~290),陆龟刷了很多全飞过去了;/nav_caps wings:false 以后才掉壳。
		//   - 鱼的巡逻 (4950,275)<->(5100,270):A 点在半空,寻路秒报 air_unreachable,站桩当成"到了"马上掉头,
		//     108 秒"走了 42 趟"全是 B 点原地,看着就是"到端点 Hold 不折返"。
		// 现在:ground 开着(巡逻默认开,站桩默认关)时,两个端点先落到正下方的地面(找不到再往上找几格),
		// 巡逻期间寻路不用翅膀/蜜蜂/羽翼史莱姆(结束时恢复原来的 /nav_caps);
		// 一趟寻路失败(不是被叫停)不当成到了:端点没落过地就落地重试,同一个端点连着失败 FailLimit 次就收工报原因
		static bool _ground, _capsSet, _oldWings, _oldBee, _oldPillion;
		static int _failA, _failB;
		const int FailLimit = 3;
		static string _snapNote = "";

		// 身体左列 x、脚行 y:x..x+1 列、y-2..y 行都不实心,脚下 y+1 行至少一格实心或平台
		static bool CanStand(int x, int y)
		{
			if (!Predicates.InBounds(x, y - 2) || !Predicates.InBounds(x + 1, y + 1)) return false;
			for (int c = x; c <= x + 1; c++)
				for (int r = y - 2; r <= y; r++)
					if (Predicates.IsSolid(c, r)) return false;
			return Predicates.IsSolid(x, y + 1) || Predicates.IsSolid(x + 1, y + 1) || Predicates.IsPlatform(x, y + 1) || Predicates.IsPlatform(x + 1, y + 1);
		}

		// 端点落地:先这一列往下找 DropRows 行,再左右各 3 列往下找,最后往上找 RiseRows 行(点给到了地里)。都没有就原样返回
		const int DropRows = 80, RiseRows = 12;
		static (int x, int y) SnapToGround(int x, int y)
		{
			foreach (int dx in new[] { 0, -1, 1, -2, 2, -3, 3 })
				for (int dy = 0; dy <= DropRows; dy++)
					if (CanStand(x + dx, y + dy)) return (x + dx, y + dy);
			for (int dy = 1; dy <= RiseRows; dy++)
				if (CanStand(x, y - dy)) return (x, y - dy);
			return (x, y);
		}

		static void SnapEnds(string why)
		{
			var (nax, nay) = SnapToGround(_ax, _ay);
			var (nbx, nby) = _patrol ? SnapToGround(_bx, _by) : (_bx, _by);
			if ((nax, nay) == (_ax, _ay) && (nbx, nby) == (_bx, _by)) return;
			string note = $"端点落地({why}):A ({_ax},{_ay})→({nax},{nay})" + (_patrol ? $" B ({_bx},{_by})→({nbx},{nby})" : "");
			DiagLog.Write($"{Log} {note}");
			_snapNote = note;
			_ax = nax; _ay = nay; _bx = nbx; _by = nby;
		}

		static void SetGroundCaps(bool on)
		{
			if (on && !_capsSet)
			{
				_oldWings = Nav.Game.NavSnapshot.UseWings; _oldBee = Nav.Game.NavSnapshot.UseBee; _oldPillion = Nav.Game.NavSnapshot.UsePillion;
				Nav.Game.NavSnapshot.UseWings = Nav.Game.NavSnapshot.UseBee = Nav.Game.NavSnapshot.UsePillion = false;
				_capsSet = true;
				// 扫帚模式(11-20 主播"巡逻用扫帚飞着巡"):扫帚/UFO/猪鲨坐骑不关 —— 骑它巡航离地只 3~7 格、无限飞不往高处爬,
				// 巡逻两头 32 列以上就骑着飞过去(/broom_mode {"on":false} 或 /nav_caps {"broom":false} 关)
				DiagLog.Write($"{Log} 贴地:巡逻期间寻路不飞(翅膀/蜜蜂/羽翼史莱姆),结束恢复{(Nav.Game.NavSnapshot.UseBroom && Nav.Game.NavSnapshot.BroomOf(Main.LocalPlayer) >= 0 ? $";{Nav.Game.NavSnapshot.BroomName(Nav.Game.NavSnapshot.BroomOf(Main.LocalPlayer))}照常骑(低空 3~7 格)" : "")}");
			}
			else if (!on && _capsSet)
			{
				// 只把自己关掉的那几样开回去(期间 agent 自己改过 /nav_caps 的,以 agent 为准:它改成了 true 就还是 true)
				if (_oldWings) Nav.Game.NavSnapshot.UseWings = true;
				if (_oldBee) Nav.Game.NavSnapshot.UseBee = true;
				if (_oldPillion) Nav.Game.NavSnapshot.UsePillion = true;
				_capsSet = false;
			}
		}

		public static bool Start(bool patrol, int? ax, int? ay, int? bx, int? by, int leash, int radius, int dwell, int seconds,
			HashSet<int> pick, List<(int item, int count)> want, out string why, bool? ground = null)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (patrol && (!bx.HasValue || !by.HasValue)) { why = "patrol_needs_b(来回巡逻要给第二个点 bx、by)"; return false; }
			if (IsRunning) Finish("stopped", "重新开始");
			_patrol = patrol;
			_ax = ax ?? Predicates.PillarCol(p); _ay = ay ?? ActExecutor.OriginCy(p);
			_bx = bx ?? _ax; _by = by ?? _ay;
			_ground = ground ?? patrol;
			_failA = _failB = 0; _snapNote = "";
			if (_ground) { SnapEnds("贴地"); SetGroundCaps(true); }
			_leash = System.Math.Clamp(leash <= 0 ? 6 : leash, 2, 60);
			_radius = System.Math.Clamp(radius <= 0 ? 40 : radius, 5, 120);
			_dwell = System.Math.Clamp(dwell <= 0 ? 120 : dwell, 0, 3600);
			_pick = pick ?? new HashSet<int>();
			_want = want ?? new List<(int, int)>();
			foreach (var w in _want) _pick.Add(w.item);   // 要攒的东西自然也要捡
			_have0 = _want.ToDictionary(w => w.item, w => Count(p, w.item));
			_t0 = Main.GameUpdateCount;
			_deadline = _t0 + (uint)(System.Math.Clamp(seconds <= 0 ? 600 : seconds, 30, 7200) * 60);
			_frames = _legs = _lootRuns = _returns = 0; _toB = true; _nextLootScan = 0;
			_ourNavX = _ourNavY = int.MinValue;
			Outcome = "running"; Reason = "";
			_warn = SiteWarning(p);
			_ph = Ph.Hold;
			DiagLog.Write($"{Log} 开始 {(patrol ? $"巡逻 ({_ax},{_ay})<->({_bx},{_by}) 每头停{_dwell}帧" : $"站桩 ({_ax},{_ay}) 离开{_leash}格就回")} 捡{_pick.Count}种 攒{_want.Count}种 {WallsLine(p)}{(_warn.Length > 0 ? " 注意:" + _warn : "")}");
			GoTo(p, _ax, _ay);
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk) RecedingNav.Stop();
			if (_ph == Ph.Loot) LootSweep.Stop("farm 停了");
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			SetGroundCaps(false);
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
			DiagLog.Write($"{Log} 结束 {outcome} {reason} 用时{(Main.GameUpdateCount - _t0) / 60}秒 走了{_legs}趟 回位{_returns}次 捡了{_lootRuns}趟 {GainedText()}");
		}

		static int Count(Player p, int type) => Pockets.Count(p, type);

		static string GainedText()
		{
			var p = Main.LocalPlayer;
			if (p == null || _want.Count == 0) return "";
			return "攒到 " + string.Join(" ", _want.Select(w => $"{Lang.GetItemNameValue(w.item)} {Count(p, w.item)}/{w.count}"));
		}

		static bool WantMet(Player p) => _want.Count > 0 && _want.All(w => Count(p, w.item) >= w.count);

		static bool Near(Player p, int x, int y, int cells) =>
			System.Math.Abs(Predicates.PillarCol(p) - x) <= cells && System.Math.Abs(ActExecutor.OriginCy(p) - y) <= cells;

		static void GoTo(Player p, int x, int y)
		{
			if (Near(p, x, y, 1)) { _ph = Ph.Hold; _frames = 0; return; }
			// 照常寻路(挖得动就挖):地牢里两点之间常隔着砖,不挖不放的话 no_route(11-10 测试两个箱子之间就是)。头一趟开了路,后面来回都走现成的
			_ourNavX = x; _ourNavY = y;
			RecedingNav.Start(x, y, RecedingNav.Mode.Near);
			_ph = Ph.Walk;
		}

		// 每帧调(StateSnapshotPlayer,LootSweep.Tick 旁边)。手和打怪都不碰,只发导航
		public static void Tick()
		{
			if (!IsRunning || Main.LocalPlayer is not { active: true } p) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			if (WantMet(p)) { if (_ph == Ph.Walk) RecedingNav.Stop(); if (_ph == Ph.Loot) LootSweep.Stop("攒够了"); Finish("done", "要的东西攒够了"); return; }
			if (Main.GameUpdateCount >= _deadline) { if (_ph == Ph.Walk) RecedingNav.Stop(); Finish("done", "time_up"); return; }

			if (_ph == Ph.Loot)
			{
				if (LootSweep.IsRunning) return;
				_ourNavX = _ourNavY = int.MinValue;
				_nextLootScan = Main.GameUpdateCount + 120;
				GoTo(p, _patrol && !_toB ? _bx : _ax, _patrol && !_toB ? _by : _ay);
				return;
			}
			// 【agent 发起的任务在跑:先等着】(11-18 联机第四天 bug:agent 发的 loot_go/存箱/交易直接走 NavRunner,
			// 下面"别的寻路接管"只看 RecedingNav 看不见;站桩嫌离远了往回拉、巡逻换边、点名的掉落一出现就 LootSweep.Start
			// ——最后这个会把 agent 那趟 loot_go 当场"重新开始"顶掉)。不在 Loot 阶段时跑着的 LootSweep 不是站桩自己的。
			// 那边做完接着刷;自己那趟寻路还在跑就先停,回到 Hold 等
			string busy = NavYield.AgentBusy();
			if (busy != null)
			{
				if (_ph == Ph.Walk && OwnsNav) RecedingNav.Stop();
				if (_ph == Ph.Walk) { _ph = Ph.Hold; _frames = 0; }
				_ourNavX = _ourNavY = int.MinValue;
				_nextLootScan = Main.GameUpdateCount + 60;
				return;
			}
			// 【boss 在场先不走,只留走位】(11-19 联机第五天 鱼 bug 1,见 FightBreak.BossInPlay):停在原地打,boss 死了/走远了接着巡逻
			if (FightBreak.BossInPlay(p))
			{
				if (_ph == Ph.Walk && OwnsNav) RecedingNav.Stop();
				if (_ph == Ph.Walk) { _ph = Ph.Hold; _frames = 0; }
				_ourNavX = _ourNavY = int.MinValue;
				return;
			}
			// 【别人发了寻路就让开】(11-12 直播:站桩 (2594,381) 还开着,肥鱼 tb_nav 去 33 格外的星旋柱底下,
			// 站桩嫌离开 25 格以上就发寻路往回拉,把肥鱼那趟顶掉,人在两点之间来回飞了好几分钟)。
			// 正在跑的寻路不是站桩自己发的(目标不是我们给的点)就收工,把人交给发寻路的那一方
			// 刚开工那一秒不算:/farm 前一刻发的寻路(走到站位)可能还没收尾
			if (Main.GameUpdateCount - _t0 > 60 && RecedingNav.Active && (RecedingNav.RequestedWx != _ourNavX || RecedingNav.RequestedWy != _ourNavY))
			{
				Finish("stopped", $"别的寻路接管了(去 ({RecedingNav.RequestedWx},{RecedingNav.RequestedWy})),站桩/巡逻收工,要接着刷就再发 /farm");
				return;
			}
			// 点名要的东西掉地上了:去捡(每秒看一次,捡完隔 2 秒再看,免得够不着的那件一直抢)
			if (_pick.Count > 0 && Main.GameUpdateCount >= _nextLootScan)
			{
				_nextLootScan = Main.GameUpdateCount + 60;
				if (DropNear(p))
				{
					if (_ph == Ph.Walk) RecedingNav.Stop();
					if (LootSweep.Start(Predicates.PillarCol(p), ActExecutor.OriginCy(p), _radius, 60, out _, new HashSet<int>(_pick), owner: "farm"))
					{ _ph = Ph.Loot; _lootRuns++; return; }
				}
			}

			if (_ph == Ph.Walk)
			{
				if (RecedingNav.Active) return;
				// 到没到都先停一会儿:走不到(被怪堵着)就原地打,下一轮再走
				_ph = Ph.Hold; _frames = 0;
				// 【寻路失败不当成到了】(11-19 鱼 bug 7,见上面 SetGroundCaps 那段):落地重试;同一端点连着失败 FailLimit 次收工
				string stop = RecedingNav.LastStop ?? "";
				bool toA = _ourNavX == _ax && _ourNavY == _ay, toB = _patrol && _ourNavX == _bx && _ourNavY == _by;
				if (stop == "done" || stop == "stopped" || stop.Length == 0) { if (toA) _failA = 0; if (toB) _failB = 0; return; }
				if (!toA && !toB) return;
				int fails = toA ? ++_failA : ++_failB;
				string end = toA ? $"A ({_ax},{_ay})" : $"B ({_bx},{_by})";
				DiagLog.Write($"{Log} 去端点 {end} 失败({stop} {RecedingNav.LastDetail}),第 {fails} 次");
				if (fails >= FailLimit)
				{
					Finish("failed", $"端点 {end} 连着 {fails} 次去不了:{stop} {RecedingNav.LastDetail}。换一个地面上走得到的点再发 /farm");
					return;
				}
				// 先落地再原路重试(不掉头):A 点在半空就是这样
				SnapEnds("寻路失败");
				_frames = 0;
				if (_patrol) _toB = !_toB;   // Hold 到时会再朝同一个端点走(Hold 里先取目标再翻转)
				else GoTo(p, _ax, _ay);
				return;
			}

			// Hold
			_frames++;
			if (_patrol)
			{
				if (_frames < _dwell) return;
				_legs++;
				int tx = _toB ? _bx : _ax, ty = _toB ? _by : _ay;
				_toB = !_toB;
				GoTo(p, tx, ty);
				return;
			}
			// 站桩:离开太远、站稳了、这会儿没在挨打走位,就走回去
			if (_frames > 30 && !Near(p, _ax, _ay, _leash) && p.velocity.Y == 0f)
			{
				_returns++;
				GoTo(p, _ax, _ay);
			}
		}

		static bool DropNear(Player p)
		{
			float r = _radius * 16f;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				// 够不着、拉黑中的不算(11-19 二·补5 A:以前每 2 秒为同一个封在小坑里的光明之魂重开一趟 LootSweep,
				// 3 分钟 219 次寻路、人原地不动);拉黑期间接着巡逻/站桩打怪
				if (it != null && it.active && it.stack > 0 && _pick.Contains(it.type) && Microsoft.Xna.Framework.Vector2.Distance(it.Center, p.Center) <= r
					&& !Unreachable.ItemBlocked(it)) return true;
			}
			return false;
		}

		// ── 背景墙 ──

		// 0 砖墙类(其它地牢墙)、1 板墙、2 瓦墙、-1 不是地牢墙
		public static int DungeonWallKind(int wall)
		{
			if (wall <= 0 || wall >= Main.wallDungeon.Length || !Main.wallDungeon[wall]) return -1;
			return wall is 94 or 96 or 98 ? 1 : wall is 95 or 97 or 99 ? 2 : 0;
		}

		static readonly string[] KindName = { "砖墙", "板墙", "瓦墙" };

		// 能刷怪的一格的粗筛:这格和上面两格不是实心,脚下是实心(原版还有别的条件,这里只为数墙)
		static bool SpawnCell(int x, int y)
		{
			if (!Predicates.InBounds(x, y + 1) || !Predicates.InBounds(x, y - 2)) return false;
			return !Predicates.IsWall(x, y) && !Predicates.IsWall(x, y - 1) && !Predicates.IsWall(x, y - 2) && Predicates.IsWall(x, y + 1);
		}

		// 人周围刷怪环里(离人 62~84 列或 35~47 行)能站的格,按背后墙分:地牢三类各多少、别的墙各多少(最多的几种)
		public static (int[] dungeon, List<(int wall, int n)> other, int total) SpawnWalls(Player p)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			var dungeon = new int[3];
			var others = new Dictionary<int, int>();
			int total = 0;
			for (int x = cx - SpawnX; x <= cx + SpawnX; x++)
				for (int y = cy - SpawnY; y <= cy + SpawnY; y++)
				{
					if (System.Math.Abs(x - cx) < SafeX && System.Math.Abs(y - cy) < SafeY) continue;
					if (!SpawnCell(x, y)) continue;
					total++;
					int w = Main.tile[x, y].WallType;
					int k = DungeonWallKind(w);
					if (k >= 0) dungeon[k]++;
					else others[w] = others.GetValueOrDefault(w) + 1;
				}
			return (dungeon, others.OrderByDescending(kv => kv.Value).Take(4).Select(kv => (kv.Key, kv.Value)).ToList(), total);
		}

		// 刷怪环里能站的格太少就是这里刷不出来(原版每次刷怪在环里随机挑格,能站的少,大多数次都落空)
		public const int FewSpawnCells = 60;
		static string SpawnVerdict(int total, int[] d, List<(int wall, int n)> other)
		{
			if (total < FewSpawnCells)
				return $"这里刷不出几只怪:刷怪范围(离人 {SafeX}~{SpawnX} 列、{SafeY}~{SpawnY} 行那一圈)里能站的地方只有 {total} 格(少于 {FewSpawnCells})。"
					+ "洞太小或离洞壁太近:换到更开阔的洞里站,或者用 /find_walls 找那种墙多的地方,/farm 换点";
			if (other.Count > 0 && other[0].wall == 0 && other[0].n * 10 >= total * 7 && d[0] + d[1] + d[2] == 0)
				return $"刷怪范围能站 {total} 格,七成以上背后没墙({other[0].n} 格):要特定墙才刷的怪(蜘蛛墙的黑隐士/墙壁蜘蛛、地牢墙的怪)在这里刷不出来";
			return "";
		}

		static string WallName(int w) => w == 0 ? "没墙" : WallID.Search.TryGetName(w, out string n) ? n : w.ToString();

		static string WallsLine(Player p)
		{
			var (d, other, total) = SpawnWalls(p);
			return $"刷怪范围能站 {total} 格:地牢砖墙{d[0]} 板墙{d[1]} 瓦墙{d[2]}" + (other.Count > 0 ? " 其它 " + string.Join(" ", other.Select(o => $"{WallName(o.wall)}{o.n}")) : "");
		}

		// 地牢站位检查:人不在地牢区、或者周围一格地牢墙的刷怪位都没有,提醒一句(不拦)
		static string SiteWarning(Player p)
		{
			var (d, _, _) = SpawnWalls(p);
			int dn = d[0] + d[1] + d[2];
			int back = Main.tile[(int)(p.Center.X / 16f), (int)(p.Center.Y / 16f)].WallType;
			if (dn > 0 && !p.ZoneDungeon)
				return $"周围有地牢墙的刷怪位 {dn} 格,但人现在不算在地牢里(ZoneDungeon=false;背后的墙是 {WallName(back)},要站在地牢墙前面、地表以下),地牢怪不会刷";
			if (p.ZoneDungeon && dn == 0) return "人在地牢里,但刷怪范围里没有地牢墙前的落脚位";
			return "";
		}

		// /find_walls:中心 radius 格内,按 8x8 小块数"背后是这种墙、能站"的格,报最多的几块(中心坐标、格数、块里一处能站的位置)
		// walls 为空 = 只按 kind(地牢墙种类 0/1/2;-1 不限)
		public static string FindWalls(int cx, int cy, int radius, HashSet<int> walls, int kind, int n)
		{
			const int B = 8;
			radius = System.Math.Clamp(radius, 16, 600);
			var blocks = new Dictionary<(int, int), (int n, int sx, int sy, int wall)>();
			int x0 = System.Math.Max(10, cx - radius), x1 = System.Math.Min(Main.maxTilesX - 10, cx + radius);
			int y0 = System.Math.Max(10, cy - radius), y1 = System.Math.Min(Main.maxTilesY - 10, cy + radius);
			int all = 0;
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
				{
					int w = Main.tile[x, y].WallType;
					if (w == 0) continue;
					if (walls != null && walls.Count > 0 ? !walls.Contains(w) : DungeonWallKind(w) != kind) continue;
					if (!SpawnCell(x, y)) continue;
					all++;
					var key = (x / B, y / B);
					var cur = blocks.GetValueOrDefault(key);
					blocks[key] = (cur.n + 1, cur.n == 0 ? x : cur.sx, cur.n == 0 ? y : cur.sy, w);
				}
			var sb = new StringBuilder();
			sb.Append("{\"ok\":true,\"center\":[").Append(cx).Append(',').Append(cy).Append("],\"radius\":").Append(radius)
			  .Append(",\"standable_cells\":").Append(all).Append(",\"areas\":[");
			bool first = true;
			foreach (var kv in blocks.OrderByDescending(b => b.Value.n).ThenBy(b => System.Math.Abs(b.Key.Item1 * B - cx) + System.Math.Abs(b.Key.Item2 * B - cy)).Take(System.Math.Clamp(n, 1, 40)))
			{
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"x\":").Append(kv.Key.Item1 * B + B / 2).Append(",\"y\":").Append(kv.Key.Item2 * B + B / 2)
				  .Append(",\"cells\":").Append(kv.Value.n)
				  .Append(",\"stand\":[").Append(kv.Value.sx).Append(',').Append(kv.Value.sy).Append(']')
				  .Append(",\"wall\":").Append(kv.Value.wall)
				  .Append(",\"wall_name\":\"").Append(HttpServerSystem.JsonEscPublic(WallName(kv.Value.wall))).Append('"')
				  .Append(",\"dungeon_kind\":").Append(DungeonWallKind(kv.Value.wall))
				  .Append(",\"dist\":").Append(System.Math.Abs(kv.Key.Item1 * B + B / 2 - cx) + System.Math.Abs(kv.Key.Item2 * B + B / 2 - cy)).Append('}');
			}
			sb.Append("],\"note\":\"cells = 这个 8x8 小块里背后是这种墙、能站(能刷怪)的格数;原版按刷出来那一格的墙分怪。dungeon_kind 0 砖墙 1 板墙 2 瓦墙 -1 不是地牢墙\"}");
			return sb.ToString();
		}

		// 名字 → 墙 id 集合:数字、WallID 英文名(含子串)、组名 brick/slab/tile(地牢三类,走 kind)
		public static bool ParseWalls(string q, out HashSet<int> walls, out int kind)
		{
			walls = new HashSet<int>(); kind = -2;
			q = (q ?? "").Trim();
			if (q.Length == 0) return false;
			string s = q.ToLowerInvariant();
			if (s is "brick" or "dungeon_brick" or "砖" or "砖墙" or "0") { kind = 0; return true; }
			if (s is "slab" or "dungeon_slab" or "板" or "板墙") { kind = 1; return true; }
			if (s is "tile" or "dungeon_tile" or "瓦" or "瓦墙") { kind = 2; return true; }
			if (int.TryParse(s, out int id) && id > 0) { walls.Add(id); return true; }
			for (int w = 1; w < WallID.Count; w++)
				if (WallID.Search.TryGetName(w, out string name) && name.ToLowerInvariant().Contains(s)) walls.Add(w);
			return walls.Count > 0;
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"mode\":\"").Append(_patrol ? "patrol" : "stand").Append('"')
			  .Append(",\"ground\":").Append(_ground ? "true" : "false")
			  .Append(",\"to\":\"").Append(_patrol ? (_ph == Ph.Walk ? (_toB ? "going A" : "going B") : (_toB ? "next B" : "next A")) : "A").Append('"')
			  .Append(",\"fails\":[").Append(_failA).Append(',').Append(_failB).Append(']')
			  .Append(",\"snap\":\"").Append(HttpServerSystem.JsonEscPublic(_snapNote)).Append('"')
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"a\":[").Append(_ax).Append(',').Append(_ay).Append("],\"b\":[").Append(_bx).Append(',').Append(_by).Append(']')
			  .Append(",\"legs\":").Append(_legs).Append(",\"returns\":").Append(_returns).Append(",\"loot_runs\":").Append(_lootRuns)
			  .Append(",\"seconds\":").Append(_ph == Ph.Idle ? 0 : (Main.GameUpdateCount - _t0) / 60)
			  .Append(",\"want\":[");
			for (int i = 0; i < _want.Count; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append("{\"item\":\"").Append(HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(_want[i].item))).Append("\",\"have\":").Append(p != null ? Count(p, _want[i].item) : 0)
				  .Append(",\"count\":").Append(_want[i].count).Append(",\"had_at_start\":").Append(_have0.GetValueOrDefault(_want[i].item)).Append('}');
			}
			sb.Append(']');
			if (p != null && p.active)
			{
				var (d, other, total) = SpawnWalls(p);
				sb.Append(",\"zone_dungeon\":").Append(p.ZoneDungeon ? "true" : "false")
				  .Append(",\"spawn_walls\":{\"standable\":").Append(total).Append(",\"dungeon_brick\":").Append(d[0]).Append(",\"dungeon_slab\":").Append(d[1]).Append(",\"dungeon_tile\":").Append(d[2])
				  .Append(",\"other\":[").Append(string.Join(",", other.Select(o => "{\"wall\":" + o.wall + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(WallName(o.wall)) + "\",\"cells\":" + o.n + "}"))).Append("]}");
				// 11-25 鱼 七.1 / 十.3:蜘蛛洞站桩怪不来,观众说"鱼挂机了"。spawn_walls 有数,但没有一句结论。按原版刷怪环(离人 62~84 列 / 35~47 行)里能站的格判一句
				string verdict = SpawnVerdict(total, d, other);
				if (verdict.Length > 0) sb.Append(",\"spawn_verdict\":\"").Append(HttpServerSystem.JsonEscPublic(verdict)).Append('"');
			}
			sb.Append(",\"warn\":\"").Append(HttpServerSystem.JsonEscPublic(_warn)).Append('"')
			  // 够不着、拉黑中的掉落(11-19 二·补5 A):主播和 agent 看得见"光明之魂 (2247,792) no_route 还拉黑 95 秒"
			  .Append(",\"unreachable\":").Append(Unreachable.Json(kind: "item"))
			  .Append(",\"unreachable_text\":\"").Append(HttpServerSystem.JsonEscPublic(Unreachable.Summary(kind: "item"))).Append('"')
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
