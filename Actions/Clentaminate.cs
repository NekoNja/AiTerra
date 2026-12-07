using System.Collections.Generic;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【环境改造枪:按住、扫光标、喷完一片再走】/clentaminate(11-08 直播,主播:"环境改造枪现在有了,但是鱼不会用,效率太低")。
	// 肥鱼以前用 /item_use 对脚下点一下,一轮对话一处。原版(11-08 读 IL):
	//   - 枪 779:useAnimation 30、useTime 5、autoReuse、consumeAmmoOnLastShotOnly —— 一轮 30 帧喷 6 发,只在最后一发扣 1 瓶。
	//     所以"按住 30~40 帧只扣 1~2 瓶"其实一直在喷,不是没喷
	//   - 喷雾弹幕 145~149:tileCollide=false(穿墙)、extraUpdates 2、每次更新 WorldGen.Convert(格, 种类, 2) = 经过处 5×5 都转
	// 这里一条命令干完一片:
	//   - 站着:射程内还没转的腐化/猩红(要的话加神圣)格里挑最近的,光标对准按住喷;那格转了换下一格
	//   - 射程内没了:走到剩下最近那格的地表上方(导航),路上一进射程就停下接着喷
	//   - 有怪(Combat 有目标)就松手让给打怪,走位一直开着;打完接着喷
	//   - 一格对着喷了 60 帧(约 2 瓶)还不变 = 这种格子喷不动,跳过不再瞄
	// 范围:x1..x2 列;不给 y 就按每列地表往上 10 行、往下 depth 行(默认 25)那一条带,给 y1/y2 就是矩形
	public static class Clentaminate
	{
		const string Owner = "clentaminate";
		const string Log = "[clean]";
		const int DefaultReach = 26;
		const int MaxReach = 45;
		const int AimFramesPerTile = 60;
		const int WalkFailLimit = 3;
		const int AboveSurface = 10;
		const int ArriveRadius = 6;

		enum Ph { Idle, Spray, Walk, Done }
		static Ph _ph = Ph.Idle;
		static int _x1, _x2, _y1, _y2, _depth, _reach, _job, _solution, _bottles0, _targets0, _walkFails, _aimFrames, _sprayFrames;
		static bool _rect, _hallow, _holding;
		// 喷完变成哪种地。目标 = 同一族(草/石/沙/冰/砂岩/硬化沙)里还不是这种地的格
		enum Bio { None, Pure, Corrupt, Crimson, Hallow }
		static Bio _result = Bio.Pure;
		static uint _deadline, _t0;
		static int[] _surf = System.Array.Empty<int>();
		static Point _aim = new(-1, -1);
		static ushort _aimType;
		static Point _walkTo = new(-1, -1);
		static Point _walkFor = new(-1, -1);   // 这趟是为了哪一格去的
		static readonly HashSet<long> _skip = new();
		// 同一种格子两次喷不动 = 这种喷雾不转它,整种不瞄了(省得每格再耗 60 帧)
		static readonly Dictionary<ushort, int> _deadHits = new();
		static readonly HashSet<ushort> _deadTypes = new();
		static string _waiting = "";

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Spray or Ph.Walk;
		// 这一帧手归喷枪。Combat/FightCoordinator 看到就不换武器
		public static bool HoldsHand => IsRunning && _holding;

		public static bool IsGun(int type) => type == ItemID.Clentaminator || type == ItemID.Clentaminator2;

		// solution:0 = 原版自己挑(弹药栏优先,开工时锁定成那一种);780 绿 → 纯净、781 蓝 → 神圣、782 紫 → 腐化、784 红 → 猩红。
		// 783 深蓝(蘑菇)只转泥土草,不在这几族里,不做
		public static bool Start(int x1, int x2, int? y1, int? y2, int depth, int reach, int solution, bool hallow, int seconds, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (FindGun(p) < 0) { why = "no_clentaminator(背包里没有环境改造枪)"; return false; }
			if (solution > 0 && CountSolution(p, solution) <= 0) { why = $"no_solution(没有 {Lang.GetItemNameValue(solution)})"; return false; }
			if (solution <= 0 && CountSolution(p, 0) <= 0) { why = "no_solution(背包里没有溶液)"; return false; }
			// 没指定:原版现在会挑哪瓶就锁定哪种,中途用完不换别的(换了目标就变了)
			if (solution <= 0) { var a = p.ChooseAmmo(p.inventory[FindGun(p)]); solution = a != null && !a.IsAir ? a.type : 0; }
			var result = ResultOf(solution);
			if (result == Bio.None) { why = $"unsupported_solution({Lang.GetItemNameValue(solution)}:只做 绿→纯净 蓝→神圣 紫→腐化 红→猩红)"; return false; }
			if (IsRunning) Finish("stopped", "重新开始");

			int pc = (int)(p.Center.X / 16f), pr = (int)(p.Center.Y / 16f);
			_x1 = System.Math.Clamp(System.Math.Min(x1, x2), 10, Main.maxTilesX - 10);
			_x2 = System.Math.Clamp(System.Math.Max(x1, x2), 10, Main.maxTilesX - 10);
			if (_x2 - _x1 > 1200) { why = "range_too_wide(一次最多 1200 列)"; return false; }
			_rect = y1.HasValue && y2.HasValue;
			_depth = System.Math.Clamp(depth <= 0 ? 25 : depth, 3, 120);
			_reach = System.Math.Clamp(reach <= 0 ? DefaultReach : reach, 6, MaxReach);
			_solution = solution;
			_result = result;
			// hallow 只对净化有意义:绿溶液默认不动神圣(主播可能要留着刷神圣怪);其它溶液本来就把别的地都转掉
			_hallow = hallow;
			if (_rect)
			{
				_y1 = System.Math.Clamp(System.Math.Min(y1.Value, y2.Value), 10, Main.maxTilesY - 10);
				_y2 = System.Math.Clamp(System.Math.Max(y1.Value, y2.Value), 10, Main.maxTilesY - 10);
			}
			_surf = new int[_x2 - _x1 + 1];
			int from = System.Math.Max(10, (_rect ? _y1 : pr) - 60);
			for (int x = _x1; x <= _x2; x++) _surf[x - _x1] = SurfaceRow(x, from, from + 220);

			_skip.Clear();
			_deadHits.Clear();
			_deadTypes.Clear();
			_aim = new Point(-1, -1);
			_walkTo = new Point(-1, -1);
			_walkFails = _aimFrames = _sprayFrames = 0;
			_holding = false;
			_waiting = "";
			_bottles0 = CountSolution(p, _solution);
			_t0 = Main.GameUpdateCount;
			_deadline = Main.GameUpdateCount + (uint)(System.Math.Clamp(seconds <= 0 ? 300 : seconds, 20, 1800) * 60);
			_targets0 = CountLeft(out int walls0);
			Outcome = "running";
			Reason = "";
			DiagLog.Write($"{Log} 开始 x{_x1}..{_x2} " + (_rect ? $"y{_y1}..{_y2}" : $"地表带 上{AboveSurface} 下{_depth}") +
				$" 射程{_reach}格 溶液{(_solution > 0 ? Lang.GetItemNameValue(_solution) : "原版挑")} 共{_bottles0}瓶 变成{ResultName(_result)}{(_result == Bio.Pure ? (_hallow ? " 神圣也转" : " 神圣不动") : "")}" +
				$" 要转的方块 {_targets0} 格 墙 {walls0} 格 人在({pc},{pr})");
			if (_targets0 == 0) { _ph = Ph.Spray; Finish("done", "范围里没有要转的方块"); return true; }
			_ph = Ph.Spray;
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
			_job = 0;
			Release();
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			var p = Main.LocalPlayer;
			int used = p != null ? _bottles0 - CountSolution(p, _solution) : 0;
			int left = CountLeft(out int walls);
			DiagLog.Write($"{Log} 结束 {outcome} {reason} 用了{used}瓶 方块 {_targets0}→{left} 跳过{_skip.Count} 墙还剩{walls} 用时{(Main.GameUpdateCount - _t0) / 60}秒");
		}

		static void Release()
		{
			if (_holding)
			{
				var p = Main.LocalPlayer;
				if (p != null) p.controlUseItem = false;
			}
			_holding = false;
			AxisLock.Release(Owner);
		}

		// 每帧在 SetControls 里调,排在 Combat 前面(同 SummonJob)。走路交给导航,这里只管手和光标
		public static void Tick(Player p)
		{
			if (!IsRunning) return;
			if (p == null || !p.active) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			if (Main.GameUpdateCount >= _deadline) { Finish("stopped", "time_up"); return; }

			int gun = FindGun(p);
			if (gun < 0) { Finish("failed", "环境改造枪不见了"); return; }
			if (CountSolution(p, _solution) <= 0) { Finish("done", "溶液用完了"); return; }

			if (_ph == Ph.Walk) { TickWalk(p); return; }

			// —— Spray ——
			if (!PickAim(p))
			{
				Release();
				if (!StartWalk(p)) Finish("done", _skip.Count > 0 ? $"能喷的都喷了,{_skip.Count} 格跳过" : "");
				return;
			}
			Spray(p, gun);
		}

		static void TickWalk(Player p)
		{
			// 路上进了射程:站稳就停下喷(空中别取消,掉下去)
			if (p.velocity.Y == 0f && NearestInReach(p, _reach - 3, out _))
			{
				if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
				_job = 0;
				_ph = Ph.Spray;
				_walkFails = 0;
				return;
			}
			Release();
			if (NavRunner.IsActive && NavRunner.CurrentId == _job) { _waiting = $"走去({_walkTo.X},{_walkTo.Y})"; return; }
			if (NavRunner.IsActive) { Finish("stopped", $"导航被 #{NavRunner.CurrentId} 顶掉(是 {NavYield.NavOwner("clentaminate")},11-18 写清被谁顶掉)"); return; }
			var st = NavRunner.StateOf(_job);
			_job = 0;
			if (st is { State: "cancelled" }) { Finish("stopped", "导航被叫停"); return; }
			if (st is { State: "arrived" })
			{
				_walkFails = 0;
				_ph = Ph.Spray;
				// 到了还是一格都够不着 = 那几格太深。附近几列射程外的一起跳过,别来回走
				if (!NearestInReach(p, _reach, out _))
				{
					SkipAround(p, _walkTo.X, "到了也够不着(太深)");
					// 下洞那种站位和目标不在同一列,上面按列跳不到它:这一格自己也记上,别回头再走一趟
					if (_walkFor.X >= 0) _skip.Add(Key(_walkFor.X, _walkFor.Y));
				}
				return;
			}
			_walkFails++;
			SkipAround(p, _walkTo.X, $"走不到 {st?.State} {st?.Reason}");
			if (_walkFails >= WalkFailLimit) { Finish("failed", $"连续 {_walkFails} 次走不到,最后一次:{st?.State} {st?.Reason}"); return; }
			_ph = Ph.Spray;
		}

		static void Spray(Player p, int gun)
		{
			// 有怪:松手,让 Combat 打。走位本来就开着
			if (Combat.Enabled && AgentPermissions.Attack && !Manual.On && Combat.HasTarget(p))
			{
				if (_holding) DiagLog.Write($"{Log} 有怪,松手让给打怪");
				Release();
				_waiting = "让给打怪";
				return;
			}
			// 手上别的东西还在挥:等它挥完(半路换手原版也是白挥)
			if (p.itemAnimation > 0 && !IsGun(p.HeldItem?.type ?? 0)) { _waiting = "等手上那一下挥完"; Release(); return; }
			if (p.CCed || p.noItems) { _waiting = "被定身或缴械"; Release(); return; }
			if (NavRunner.NeedsHand || Harvest.NeedsHand) { _waiting = "导航/采集在用手"; Release(); return; }

			if (!AxisLock.Has(Owner, Ax.Use))
			{
				string holder = AxisLock.Held(Ax.Use);
				// 只从 Combat 手里拿(它这一帧没目标);别人(挖矿、放置)拿着就等
				if (holder is "combat") AxisLock.Release(holder);
				if (!AxisLock.Take(Owner, Ax.Use, () => IsRunning)) { _waiting = $"手被 {holder} 占着"; Release(); return; }
			}

			int slot = PlaceAction.HomeSlot(gun);
			if (slot < 0) { Finish("failed", "环境改造枪放不上热键栏"); return; }
			ForceSolution(p);
			p.selectedItem = slot;
			Cursor.AimTile(_aim.X, _aim.Y);
			p.controlUseItem = true;
			_holding = true;
			_waiting = "";
			_sprayFrames++;
			if (++_aimFrames >= AimFramesPerTile)
			{
				var t = Main.tile[_aim.X, _aim.Y];
				DiagLog.Write($"{Log} ({_aim.X},{_aim.Y}) type={t.TileType} 对着喷了 {_aimFrames} 帧没变,跳过");
				_skip.Add(Key(_aim.X, _aim.Y));
				_deadHits.TryGetValue(t.TileType, out int dh);
				_deadHits[t.TileType] = ++dh;
				if (dh >= 2 && _deadTypes.Add(t.TileType)) DiagLog.Write($"{Log} type={t.TileType} 两次喷不动,这种格子整种不瞄了");
				_aim = new Point(-1, -1);
			}
		}

		// 当前瞄的格还没转就接着瞄;转了(或跳过了)换射程内最近的一格
		static bool PickAim(Player p)
		{
			if (_aim.X >= 0)
			{
				var t = Main.tile[_aim.X, _aim.Y];
				if (t.HasTile && t.TileType == _aimType && IsTarget(_aim.X, _aim.Y) && InReach(p, _aim.X, _aim.Y, _reach)) return true;
				_aim = new Point(-1, -1);
			}
			if (!NearestInReach(p, _reach, out var best)) return false;
			_aim = best;
			_aimType = Main.tile[best.X, best.Y].TileType;
			_aimFrames = 0;
			return true;
		}

		static bool NearestInReach(Player p, int reach, out Point best)
		{
			best = new Point(-1, -1);
			int pc = (int)(p.Center.X / 16f), pr = (int)(p.Center.Y / 16f);
			int bestD = int.MaxValue;
			for (int x = System.Math.Max(_x1, pc - reach - 1); x <= System.Math.Min(_x2, pc + reach + 1); x++)
			{
				int dx = x - pc;
				for (int y = pr - reach - 1; y <= pr + reach + 1; y++)
				{
					int dy = y - pr, d = dx * dx + dy * dy;
					// 够不够得着和 SkipAround 用同一把尺子(InReach,按人中心的小数位置),不然"到了也够不着"那里一格都跳不掉
					if (d >= bestD || !InReach(p, x, y, reach)) continue;
					if (!InRegion(x, y) || !IsTarget(x, y) || _skip.Contains(Key(x, y))) continue;
					bestD = d;
					best = new Point(x, y);
				}
			}
			return best.X >= 0;
		}

		static bool InReach(Player p, int x, int y, int reach)
		{
			float dx = x + 0.5f - p.Center.X / 16f, dy = y + 0.5f - p.Center.Y / 16f;
			return dx * dx + dy * dy <= reach * reach;
		}

		// 去剩下最近那格的【地表】(那一列地表上方站着)。矩形模式也走地表:喷雾穿墙,不用钻进去
		static bool StartWalk(Player p)
		{
			int pc = (int)(p.Center.X / 16f), pr = (int)(p.Center.Y / 16f);
			Point best = new(-1, -1);
			long bestD = long.MaxValue;
			foreach (var (x, y) in Cells())
			{
				if (!IsTarget(x, y) || _skip.Contains(Key(x, y))) continue;
				long d = (long)(x - pc) * (x - pc) + (long)(y - pr) * (y - pr);
				if (d < bestD) { bestD = d; best = new Point(x, y); }
			}
			if (best.X < 0) return false;
			int s = _surf[best.X - _x1];
			// 那一列找不到地表(全是空的/全是实心):直接去那格附近
			var stand = s > 0 ? new TilePos(best.X, s - 1) : new TilePos(best.X, best.Y);
			// 【下洞喷】(主播 11-10 批的):站在地表够不着(比射程深)就不去地表了,在这格周围找个洞里能站的地方下去喷。
			// 以前一律走到地表上方,深处报"到了也够不着(太深)"整片跳过(家下面 330~530 行近两万格腐化喷不到)
			bool deep = s <= 0 || best.Y - (s - 2) > _reach - 2;
			if (deep && CaveStand(p, best) is { } cave)
			{
				stand = cave;
				DiagLog.Write($"{Log} ({best.X},{best.Y}) 比地表深 {(s > 0 ? best.Y - s : -1)} 行,从地表够不着,下到洞里 ({cave.X},{cave.Y}) 去喷");
			}
			_walkTo = new Point(stand.X, stand.Y);
			_walkFor = best;
			_job = NavRunner.ReserveId();
			NavRunner.Go(_job, new NearestStand(stand, ArriveRadius));
			_ph = Ph.Walk;
			_waiting = $"走去({stand.X},{stand.Y})";
			DiagLog.Write($"{Log} 射程内喷完了,去下一片:最近剩下的 ({best.X},{best.Y}) 站到 ({stand.X},{stand.Y}) 附近");
			return true;
		}

		// 目标格周围(射程留 4 格余量)能站的空地:脚下有地、身体三行两列空着、不泡在液体里。
		// 先挑够得着的目标格最多的那一带里离人近的:按"离目标 ≤ 射程一半"优先,再比离人远近。找不到返回 null(整片实心,照旧去地表)
		static TilePos? CaveStand(Player p, Point target)
		{
			int r = System.Math.Max(4, _reach - 4);
			int pc = (int)(p.Center.X / 16f), pr = (int)(p.Center.Y / 16f);
			TilePos? best = null;
			long bestScore = long.MaxValue;
			for (int x = target.X - r; x <= target.X + r; x++)
				for (int y = target.Y - r; y <= target.Y + r; y++)
				{
					if (!Predicates.InBounds(x, y + 1) || !Predicates.InBounds(x + 1, y - 2)) continue;
					long dt = (long)(x - target.X) * (x - target.X) + (long)(y - target.Y) * (y - target.Y);
					if (dt > (long)r * r) continue;
					if (!Predicates.IsGround(x, y + 1) && !Predicates.IsGround(x + 1, y + 1)) continue;
					bool open = true;
					for (int bx = x; bx <= x + 1 && open; bx++)
						for (int by = y - 2; by <= y && open; by++)
							open = !Predicates.IsWall(bx, by) && Main.tile[bx, by].LiquidAmount == 0;
					if (!open) continue;
					long dp = (long)(x - pc) * (x - pc) + (long)(y - pr) * (y - pr);
					// 离目标超过射程一半的往后排(到了能喷到的少),其余按离人远近
					long score = (dt > (long)r * r / 4 ? 1_000_000_000L : 0) + dp;
					if (score < bestScore) { bestScore = score; best = new TilePos(x, y); }
				}
			return best;
		}

		// 走不到 / 到了也够不着:这一列左右各 2 列里,离人超过射程的都跳过
		static void SkipAround(Player p, int col, string why)
		{
			int n = 0;
			foreach (var (x, y) in Cells())
			{
				if (System.Math.Abs(x - col) > 2 || !IsTarget(x, y) || InReach(p, x, y, _reach)) continue;
				if (_skip.Add(Key(x, y))) n++;
			}
			// 0 格 = 路上已经喷掉了,不是够不着,别写进日志误导人
			if (n > 0) DiagLog.Write($"{Log} 第{col}列附近 {n} 格跳过:{why}");
		}

		static IEnumerable<(int x, int y)> Cells()
		{
			for (int x = _x1; x <= _x2; x++)
			{
				int top, bot;
				if (_rect) { top = _y1; bot = _y2; }
				else
				{
					int s = _surf[x - _x1];
					if (s <= 0) continue;
					top = s - AboveSurface; bot = s + _depth;
				}
				for (int y = System.Math.Max(10, top); y <= System.Math.Min(Main.maxTilesY - 10, bot); y++) yield return (x, y);
			}
		}

		static bool InRegion(int x, int y)
		{
			if (x < _x1 || x > _x2 || y < 10 || y > Main.maxTilesY - 10) return false;
			if (_rect) return y >= _y1 && y <= _y2;
			int s = _surf[x - _x1];
			return s > 0 && y >= s - AboveSurface && y <= s + _depth;
		}

		static bool IsTarget(int x, int y)
		{
			var t = Main.tile[x, y];
			if (!t.HasTile) return false;
			ushort type = t.TileType;
			// 藤蔓喷不动(11-08 测:636 腐化藤蔓对着喷 60 帧不变),上面的草转了它自己会掉
			if (type is TileID.CorruptVines or TileID.CrimsonVines or TileID.HallowedVines || _deadTypes.Contains(type)) return false;
			return Wanted(BiomeOf(type));
		}

		static bool Wanted(Bio b) => b != Bio.None && b != _result && !(b == Bio.Hallow && _result == Bio.Pure && !_hallow);

		static Bio ResultOf(int solution) => solution switch
		{
			ItemID.GreenSolution => Bio.Pure,
			ItemID.BlueSolution => Bio.Hallow,
			ItemID.PurpleSolution => Bio.Corrupt,
			ItemID.RedSolution => Bio.Crimson,
			_ => Bio.None,
		};

		static string ResultName(Bio b) => b switch { Bio.Pure => "纯净", Bio.Hallow => "神圣", Bio.Corrupt => "腐化", Bio.Crimson => "猩红", _ => "?" };

		// 这格属于哪种地。纯净只认会被喷雾转的那几族(草、石、沙、冰、砂岩、硬化沙),土和木头不转
		static Bio BiomeOf(ushort type)
		{
			switch (type)
			{
				case TileID.Grass: case TileID.Stone: case TileID.Sand: case TileID.IceBlock: case TileID.Sandstone: case TileID.HardenedSand:
					return Bio.Pure;
				case TileID.CorruptThorns: return Bio.Corrupt;
				case TileID.CrimsonThorns: return Bio.Crimson;
			}
			if (TileID.Sets.Corrupt[type]) return Bio.Corrupt;
			if (TileID.Sets.Crimson[type]) return Bio.Crimson;
			if (TileID.Sets.Hallow[type]) return Bio.Hallow;
			return Bio.None;
		}

		// 墙只统计邪恶/神圣那几种(纯净墙族太杂,不数)
		static bool IsWallTarget(int x, int y)
		{
			int w = Main.tile[x, y].WallType;
			if (w <= 0) return false;
			Bio b = WallID.Sets.Corrupt[w] ? Bio.Corrupt : WallID.Sets.Crimson[w] ? Bio.Crimson : WallID.Sets.Hallow[w] ? Bio.Hallow : Bio.None;
			return Wanted(b);
		}

		static int CountLeft(out int walls)
		{
			int n = 0;
			walls = 0;
			if (_surf.Length == 0) return 0;
			foreach (var (x, y) in Cells())
			{
				if (IsTarget(x, y)) n++;
				if (IsWallTarget(x, y)) walls++;
			}
			return n;
		}

		// 地表:从 from 往下第一格实心(不算平台、树干)
		static int SurfaceRow(int x, int from, int to)
		{
			for (int y = from; y < System.Math.Min(to, Main.maxTilesY - 10); y++)
			{
				var t = Main.tile[x, y];
				if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !Predicates.IsTreeTrunk(t.TileType)) return y;
			}
			return -1;
		}

		static long Key(int x, int y) => ((long)x << 20) | (uint)y;

		static int FindGun(Player p)
		{
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && IsGun(p.inventory[i].type)) return i;
			return -1;
		}

		// type 0 = 所有溶液
		static int CountSolution(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.ammo != AmmoID.Solution) continue;
				if (type <= 0 || it.type == type) n += it.stack;
			}
			return n;
		}

		// 指定了溶液:原版按 弹药栏 54..57 → 背包 0..53 的顺序挑第一瓶。不是要的那种就和要的那堆换个位置
		static void ForceSolution(Player p)
		{
			if (_solution <= 0) return;
			int first = -1, want = -1;
			for (int k = 0; k < 58; k++)
			{
				int i = k < 4 ? 54 + k : k - 4;
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.stack <= 0 || it.ammo != AmmoID.Solution) continue;
				if (first < 0) first = i;
				if (want < 0 && it.type == _solution) want = i;
			}
			if (first < 0 || want < 0 || first == want || p.inventory[first].type == _solution) return;
			(p.inventory[first], p.inventory[want]) = (p.inventory[want], p.inventory[first]);
			DiagLog.Write($"{Log} 换溶液:{p.inventory[first].Name} 挪到第 {first} 格先用");
		}

		static string SolutionName(Player p)
		{
			int g = FindGun(p);
			if (g < 0) return "";
			var a = p.ChooseAmmo(p.inventory[g]);
			return a != null && !a.IsAir ? a.Name : "";
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			int left = CountLeft(out int walls);
			int used = p != null && _ph != Ph.Idle ? _bottles0 - CountSolution(p, _solution) : 0;
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"x1\":").Append(_x1).Append(",\"x2\":").Append(_x2)
			  .Append(",\"band\":\"").Append(_rect ? $"y{_y1}..{_y2}" : $"地表上{AboveSurface}下{_depth}").Append('"')
			  .Append(",\"reach\":").Append(_reach)
			  .Append(",\"solution\":\"").Append(HttpServerSystem.JsonEscPublic(_solution > 0 ? Lang.GetItemNameValue(_solution) : (p != null ? SolutionName(p) : ""))).Append('"')
			  .Append(",\"turns_into\":\"").Append(ResultName(_result)).Append('"')
			  .Append(",\"bottles_used\":").Append(used)
			  .Append(",\"bottles_left\":").Append(p != null ? CountSolution(p, _solution) : 0)
			  .Append(",\"tiles_start\":").Append(_targets0)
			  .Append(",\"tiles_left\":").Append(left)
			  .Append(",\"skipped\":").Append(_skip.Count)
			  .Append(",\"walls_left\":").Append(walls)
			  .Append(",\"spray_seconds\":").Append(_sprayFrames / 60)
			  .Append(",\"seconds\":").Append(_ph == Ph.Idle ? 0 : (Main.GameUpdateCount - _t0) / 60)
			  .Append(",\"aim\":\"").Append(_aim.X >= 0 ? $"{_aim.X},{_aim.Y}" : "").Append('"')
			  .Append(",\"waiting_on\":\"").Append(HttpServerSystem.JsonEscPublic(_waiting)).Append('"')
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
