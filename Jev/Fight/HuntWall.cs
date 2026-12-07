using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【定点狩猎:站在中心同种背景墙前】(11-26 主播:"按墙优化")。
	// 原版 1.4.5.8 NPC.SpawnNPC(源码核对):洞穴层(rockLayer 以下)每次刷怪 2/3 看【人中心那一格】(player.Center/16)背后是不是蜘蛛墙 62,
	// 是就这次刷蜘蛛(困难模式 90% 黑隐士);另 1/3 看刷怪那格周围 5~15 格有没有蜘蛛墙。地牢怪也按墙分(见 Farm.cs)。
	// 所以人站在哪种墙前,直接决定刷什么。这里不写死蜘蛛:定点时记下中心那一格的背景墙("stand_wall" 可改,"off" 关),然后
	//   - 附近没怪可打、人又不在这种墙前 → 走到软边界里最近的、身子中心在这种墙前的落脚点等(回墙前等,复用换刷怪点那套收尾);
	//   - 换刷怪点:有这种墙前的候选就只在这些里挑;
	//   - 状态里报墙前站了多少秒、回墙前几次。
	// 地牢墙按 Farm.DungeonWallKind 同类算(砖/板/瓦三类各自通用)
	public static partial class HuntMode
	{
		static int _anchorWall;              // 0 = 不按墙
		static string _anchorWallName = "";
		static bool _wallAuto = true;        // 自动取中心那一格的墙
		static long _aOnWallFrames;
		static int _aWallHolds, _aWallHoldFails;
		static uint _wallHoldBanUntil;
		const int WallHoldSearchCells = 60, WallHoldCenterCells = 100;

		static bool WallMatch(int w)
		{
			if (_anchorWall <= 0 || w <= 0) return false;
			if (w == _anchorWall) return true;
			int k = Farm.DungeonWallKind(_anchorWall);
			return k >= 0 && Farm.DungeonWallKind(w) == k;
		}
		// 【脚印】中心范围(back)里人真站过的落脚点(左列、脚行),每 2 秒记一个,相距 6 格以上,最多 CrumbKeep 个;
		// 回程和回墙前先挑这些(走过来过的,多半走得回去;11-26 实测直接回中心那一格常常 no_route)
		static readonly System.Collections.Generic.List<(Point at, bool wall)> _crumbs = new();
		static readonly System.Collections.Generic.HashSet<Point> _retFailedGoals = new();
		static int _aReturnsPartial;
		const int CrumbKeep = 48, CrumbGapCells = 6;

		static void NoteCrumb(Player p)
		{
			if (Main.GameUpdateCount % 120 != 0 || p.velocity.Y != 0f || p.wet) return;
			if (Norm(p.Center / 16f, BackX, BackY) > 1f) return;
			var at = new Point((int)(p.position.X / 16f), (int)((p.position.Y + p.height - 1f) / 16f));
			if (!CanStand(at.X, at.Y)) return;
			foreach (var c in _crumbs) if (System.Math.Abs(c.at.X - at.X) + System.Math.Abs(c.at.Y - at.Y) < CrumbGapCells) return;
			_crumbs.Add((at, PlayerOnWall(p)));
			if (_crumbs.Count > CrumbKeep) _crumbs.RemoveAt(0);
		}

		// 离人最近、没失败过、现在还站得住的脚印;wallOnly = 只要墙前的
		static Point? NearestCrumb(Player p, bool wallOnly)
		{
			Point? best = null; float bd = float.MaxValue;
			var me = p.Center / 16f;
			foreach (var c in _crumbs)
			{
				if (wallOnly && !c.wall || _retFailedGoals.Contains(c.at) || !CanStand(c.at.X, c.at.Y) || Unreachable.SpotBlocked(c.at.X, c.at.Y)) continue;
				if (wallOnly && !SpotOnWall(c.at.X, c.at.Y)) continue;
				float d = Vector2.Distance(me, new Vector2(c.at.X + 1f, c.at.Y - 1f));
				if (d < bd) { bd = d; best = c.at; }
			}
			return best;
		}

		static int WallAt(int x, int y) => Predicates.InBounds(x, y) ? Main.tile[x, y].WallType : 0;
		static bool PlayerOnWall(Player p) => WallMatch(WallAt((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f)));
		// 落脚点(左列 x、脚行 y)站上去以后人中心那一格:x+1 列(人 2 格宽,中心在右边那列的左缘)、y-1 行
		static bool SpotOnWall(int x, int y) => WallMatch(WallAt(x + 1, y - 1)) || WallMatch(WallAt(x, y - 1));

		// 定点时自动取墙:中心那一格,没有就看它上下左右 2 格里最多的那种
		static void PickAnchorWall()
		{
			if (!_wallAuto) return;
			int w = WallAt(_anchor.X, _anchor.Y);
			if (w <= 0)
			{
				var cnt = new System.Collections.Generic.Dictionary<int, int>();
				for (int dx = -2; dx <= 2; dx++)
					for (int dy = -2; dy <= 2; dy++)
					{
						int v = WallAt(_anchor.X + dx, _anchor.Y + dy);
						if (v > 0) { cnt.TryGetValue(v, out int c); cnt[v] = c + 1; }
					}
				int best = 0;
				foreach (var kv in cnt) if (best == 0 || kv.Value > cnt[best]) best = kv.Key;
				w = best;
			}
			SetAnchorWallId(w);
		}

		static void SetAnchorWallId(int w)
		{
			_anchorWall = w > 0 ? w : 0;
			_anchorWallName = _anchorWall > 0 ? (Terraria.ID.WallID.Search.TryGetName(_anchorWall, out string n) ? n : _anchorWall.ToString()) : "";
			_aOnWallFrames = 0; _aWallHolds = _aWallHoldFails = 0; _wallHoldBanUntil = 0;
			DiagLog.Write(_anchorWall > 0 ? $"[hunt] 定点狩猎按墙:中心背景墙 {_anchorWallName}[{_anchorWall}],没怪时回这种墙前等、换刷怪点优先这种墙前" : "[hunt] 定点狩猎不按墙(中心没有背景墙或关了)");
		}

		// "auto"/"off"/墙 id/WallID 英文名(dungeon 三类也认);返回 null = 好了
		public static string SetStandWall(string q)
		{
			q = (q ?? "").Trim();
			string s = q.ToLowerInvariant();
			if (s is "" or "auto") { _wallAuto = true; if (AnchorOn) PickAnchorWall(); return null; }
			if (s is "off" or "none") { _wallAuto = false; SetAnchorWallId(0); return null; }
			if (!Farm.ParseWalls(q, out var walls, out int kind)) return "unknown_wall(" + q + ")";
			int w = walls != null && walls.Count > 0 ? System.Linq.Enumerable.First(walls) : 0;
			if (w <= 0) return "unknown_wall(" + q + ",要给具体的墙 id 或 WallID 名)";
			_wallAuto = false;
			SetAnchorWallId(w);
			return null;
		}

		// 附近没怪可打:人不在这种墙前就走到最近的墙前落脚点。返回 true = 发了寻路
		static bool WallHoldTick(Player p)
		{
			if (!AnchorOn || _anchorWall <= 0 || PlayerOnWall(p)) return false;
			uint now = Main.GameUpdateCount;
			if (now < _wallHoldBanUntil) return false;
			int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height - 1f) / 16f);
			bool ug = Underground(p);
			Point best = default; float bestSc = float.MaxValue; int cand = 0;
			int r = WallHoldSearchCells;
			// 先挑墙前的脚印(站过的,走得到);没有再扫:人周围 60 格 + 中心周围 WallHoldCenterCells 格
			// (11-26 实测:人被怪带到离中心 130 格,蜘蛛墙都在中心附近,只扫人周围 60 格一处也找不到)
			if (NearestCrumb(p, true) is Point crumb) { best = crumb; cand = 1; }
			else
			foreach (var (cx, cy, rr) in new[] { (px, py, r), (_anchor.X, _anchor.Y, System.Math.Min(WallHoldCenterCells, System.Math.Max(SoftX, SoftY))) })
			for (int x = cx - rr; x <= cx + rr; x++)
				for (int y = cy - rr; y <= cy + rr; y++)
				{
					if (!SpotOnWall(x, y) || !CanStand(x, y) || BodyHasTile(x, y) || BodyWet(x, y)) continue;
					if (!SpotInAnchor(x, y) || Unreachable.SpotBlocked(x, y)) continue;
					bool seen = false;
					foreach (var v in _relocVisited) if (System.Math.Abs(v.X - x) + System.Math.Abs(v.Y - y) < 4) { seen = true; break; }
					if (seen) continue;
					cand++;
					float d = System.MathF.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
					float dc = System.MathF.Sqrt((x - _anchor.X) * (x - _anchor.X) + (y - _anchor.Y) * (y - _anchor.Y));
					float sc = d + 0.3f * dc;
					if (sc < bestSc) { bestSc = sc; best = new Point(x, y); }
				}
			if (cand == 0)
			{
				_aWallHoldFails++;
				_wallHoldBanUntil = now + 600;
				DiagLog.Write($"[hunt] 想回 {_anchorWallName} 墙前等:{r} 格内(软边界里)没有能站的墙前落脚点,10 秒后再找");
				return false;
			}
			bool dig = Dig && ug;
			_ourDig = dig; _lastNavDig = dig; _targetDug = 0;
			_target = -1;
			_patrolling = true; _relocating = true; _relocWhy = $"回 {_anchorWallName} 墙前等";
			_patrolGoal = best; _goal = best;
			_navAt = now; _ourNav = true; _ourFly = false;
			_aWallHolds++;
			if (dig) _statDigNavs++;
			DiagLog.Write($"[hunt] 附近没怪、人不在 {_anchorWallName} 墙前:回墙前 ({best.X},{best.Y}) {(int)System.MathF.Sqrt((best.X - px) * (best.X - px) + (best.Y - py) * (best.Y - py))}格(候选 {cand} 处){(dig ? " 挖着去" : " 不挖不搭")}");
			Last = $"back to {_anchorWallName} wall at ({best.X},{best.Y})";
			if (!dig) { RecedingNav.Start(best.X, best.Y, RecedingNav.Mode.Near, noMine: true, noBuild: true, ignoreWater: Wet(p)); return true; }
			var guard = Nav.Game.DigGuard.ForHunt(p, WallHoldSearchCells + 40);
			RecedingNav.Start(best.X, best.Y, RecedingNav.Mode.Near, noMine: false, noBuild: false, corridor: false, noPlace: true, ignoreWater: Wet(p), digGuard: guard, digCap: DigCapCells);
			return true;
		}

		static string WallJson(Player p)
		{
			string esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
			return $"{{\"id\":{_anchorWall},\"name\":\"{esc(_anchorWallName)}\",\"auto\":{(_wallAuto ? "true" : "false")},\"on_wall_now\":{(p != null && p.active && PlayerOnWall(p) ? "true" : "false")}"
				+ $",\"seconds_on_wall\":{(_aOnWallFrames / 60)},\"holds\":{_aWallHolds},\"hold_fails\":{_aWallHoldFails}}}";
		}
	}
}
