using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 砍仙人掌攒材料(11-22,主播:"前期的仙人掌套装很重要",11-23 大师新档开荒用)。
	// 一棵一棵来:找附近的仙人掌根(最下面那段)→ 交给 Harvest.StartTile 走过去用斧子砍、捡掉落 → 数身上的仙人掌,
	// 不够就找下一棵;半径里没有了就报全图最近的仙人掌和最近的沙漠地表在哪(不自己跑远路,远路让调用方 /nav 过去再发)。
	// 只编排,不写控制帧;走路、挥斧子、捡东西都是 Harvest 那一套(不改 Harvest.cs)。
	//
	// 原版事实(反编译 1.4.5.8 核过,1.4.4 一样):
	//   · 仙人掌 TileID.Cactus(80)是斧头砍(Main.tileAxe[80] = true),镐挖不动;玩家放的仙人掌块是 188(CactusBlock,镐挖),不在这里砍
	//   · 每段碎掉掉 1 个仙人掌(ItemID.Cactus 276)。砍断某一段,上面的段和两边的枝失去支撑一起碎(WorldGen.CheckCactus),
	//     所以砍最下面那段 = 整棵拿到。主干最下面那段必须站在沙子上(53 沙/112 黑檀沙/116 珍珠沙/234 猩红沙)
	//   · 碰仙人掌不掉血:Collision.CanTileHurt 只在"饥荒联动"世界(dontStarveWorld)让仙人掌扎人,砍的时候扎人也只在那种世界(Player.ItemCheck_UseMiningTools)
	//   · 小仙人掌就是还没长高的同一种物块(1~2 段),一样砍
	public static class CactusJob
	{
		enum Ph { Idle, Next, Chop, Done }

		public const int CactusItem = ItemID.Cactus;   // 276
		const int MaxRadius = 600;
		const int ChopMaxTicks = 60 * 150;      // 一棵最多 150 秒(Harvest 自己走路 120 秒超时,再加砍和捡)
		const int NoGainMaxTicks = 60 * 300;    // 5 分钟一个都没多就收工
		const int MaxFailsInRow = 5;

		static Ph _ph = Ph.Idle;
		static int _want, _radius, _have0, _chopped, _failsInRow, _ticks, _chopTicks, _noGain, _lastHave;
		static int _hits, _damage, _cactusHits, _lastLife;
		static (int x, int y) _target = (-1, -1);
		static readonly HashSet<(int, int)> _skipped = new();
		static readonly List<string> _skipWhy = new();
		static string _outcome = "idle", _reason = "", _far = "";
		static bool _mine;   // Harvest 那一单是这里发的

		public static bool IsRunning => _ph is Ph.Next or Ph.Chop;
		// LootPickup 的"背包剩 3 格普通方块不占新格"对它放行(仙人掌能放置、白色稀有度,11-22 实测被拦在地上)
		public static bool WantsItem(int type) => IsRunning && type == CactusItem;
		static int _dropsLeft;   // 砍倒了、掉落没捡上的件数(Harvest.DropsLeft 累加)

		// 仙人掌套 + 仙人掌剑/镐要多少(配方在游戏里 /recipe 核过,见 docs/CACTUS_PUMPKIN_1122.md)
		public static int Preset(string set) => (set ?? "").Trim().ToLowerInvariant() switch
		{
			"armor" or "套装" or "盔甲" or "仙人掌套" => 75,
			"full" or "all" or "全套" or "全部" => 100,
			_ => -1,
		};

		public static int Have(Player p)
		{
			if (p == null) return 0;
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.type == CactusItem) n += it.stack;
			}
			if (p.bank4?.item != null)
				foreach (var it in p.bank4.item)
					if (it != null && !it.IsAir && it.type == CactusItem) n += it.stack;
			return n;
		}

		// want = 身上(背包 + 虚空袋)一共攒到这么多个就停
		public static bool Start(int want, int radius, out string why)
		{
			var p = Main.LocalPlayer;
			why = "";
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (!HasAxe(p)) { why = "no_axe: 仙人掌要用斧子砍(镐挖不动)"; return false; }
			int have = Have(p);
			if (want <= have) { why = $"already_have: 身上已经有 {have} 个仙人掌(要 {want})"; return false; }
			if (ThrowItems.FreeSlots() == 0 && have == 0) { why = "inventory_full: 背包没空格,仙人掌放不进去"; return false; }
			if (Harvest.IsRunning) Harvest.Stop("换成砍仙人掌");
			_want = want;
			_radius = Math.Clamp(radius, 10, MaxRadius);
			_have0 = _lastHave = have;
			_chopped = _failsInRow = _ticks = _chopTicks = _noGain = 0;
			_hits = _damage = _cactusHits = _dropsLeft = 0;
			_lastLife = p.statLife;
			_target = (-1, -1);
			_skipped.Clear();
			_skipWhy.Clear();
			_far = "";
			_mine = false;
			_outcome = "running";
			_reason = "";
			_ph = Ph.Next;
			DiagLog.Write($"[cactus] 开始 要 {want} 个(身上 {have}) 半径 {_radius}");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_mine && Harvest.IsRunning) Harvest.Stop(why);
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done;
			_outcome = outcome;
			_reason = reason;
			_mine = false;
			var p = Main.LocalPlayer;
			int have = Have(p);
			DiagLog.Write($"[cactus] 结束 {outcome} {reason} 身上 {have}/{_want} 砍了 {_chopped} 棵 用时 {_ticks / 60} 秒 挨打 {_hits} 次 {_damage} 血(碰着仙人掌时 {_cactusHits} 次)");
			EventBus.Emit("task_done", "{\"task\":\"cactus\",\"outcome\":\"" + outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason)
				+ "\",\"have\":" + have + ",\"want\":" + _want + "}");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { Finish("failed", "no_player"); return; }
			if (p.dead) { if (_mine && Harvest.IsRunning) Harvest.Stop("player_dead"); Finish("failed", "player_dead"); return; }
			_ticks++;
			TrackHurt(p);
			int have = Have(p);
			if (have > _lastHave) { _lastHave = have; _noGain = 0; }
			else if (++_noGain >= NoGainMaxTicks) { StopHarvest(); Finish(have > _have0 ? "partial" : "failed", $"{NoGainMaxTicks / 3600} 分钟一个仙人掌都没多,收工{SkipTail()}"); return; }

			switch (_ph)
			{
				case Ph.Next: Next(p, have); break;
				case Ph.Chop: Chop(p); break;
			}
		}

		static void Next(Player p, int have)
		{
			if (have >= _want) { Finish("done", $"攒够了:身上 {have} 个(这次多了 {have - _have0},砍了 {_chopped} 棵)"); return; }
			if (_failsInRow >= MaxFailsInRow) { Finish(have > _have0 ? "partial" : "failed", $"连着 {_failsInRow} 棵砍不到{SkipTail()}"); return; }
			if (ThrowItems.FreeSlots() == 0 && have == 0) { Finish("failed", "inventory_full: 背包满了"); return; }
			int px = Col(p), py = Feet(p);
			var roots = FindRoots(px, py, _radius, _skipped);
			if (roots.Count == 0)
			{
				_far = FarHint(px, py, _radius);
				Finish(have > _have0 ? "partial" : "failed", $"{_radius} 格内没有{(_skipped.Count > 0 ? "砍得到的" : "")}仙人掌了(身上 {have}/{_want});{_far}{SkipTail()}");
				return;
			}
			var r = roots[0];
			_target = (r.x, r.y);
			if (!Harvest.StartTile(r.x, r.y, out string why))
			{
				Skip(why);
				return;
			}
			_mine = true;
			_chopTicks = 0;
			_ph = Ph.Chop;
			DiagLog.Write($"[cactus] 去砍 ({r.x},{r.y}) {r.cells} 段,离人 {r.dist} 格(身上 {have}/{_want})");
		}

		static void Chop(Player p)
		{
			if (Harvest.IsRunning)
			{
				if (++_chopTicks <= ChopMaxTicks) return;
				Harvest.Stop("砍仙人掌超时");
				Skip($"一棵 {ChopMaxTicks / 60} 秒没砍完");
				return;
			}
			_mine = false;
			string oc = Harvest.Outcome, why = Harvest.Reason;
			bool gone = !IsCactus(_target.x, _target.y);
			if (oc == "stopped" && !gone && why != "砍仙人掌超时")
			{
				// 别人(/halt、新的采集单、氧气保护)把这一单停了:不接着砍
				Finish("stopped", "采集被叫停:" + why);
				return;
			}
			if (gone)
			{
				_chopped++;
				_failsInRow = 0;
				_ph = Ph.Next;
				if (Harvest.DropsLeft > 0) { _dropsLeft += Harvest.DropsLeft; DiagLog.Write($"[cactus] ({_target.x},{_target.y}) 砍倒了,{Harvest.DropsLeft} 件掉落没捡上"); }
				if (oc != "done" && why.Length > 0) DiagLog.Write($"[cactus] ({_target.x},{_target.y}) 砍倒了,Harvest 报 {oc} {why}");
				return;
			}
			Skip($"{oc} {why}".Trim());
		}

		static void Skip(string why)
		{
			_skipped.Add(_target);
			_failsInRow++;
			_skipWhy.Add($"({_target.x},{_target.y}){why}");
			DiagLog.Write($"[cactus] 跳过 ({_target.x},{_target.y}):{why}");
			_ph = Ph.Next;
		}

		static void StopHarvest() { if (_mine && Harvest.IsRunning) Harvest.Stop("砍仙人掌收工"); _mine = false; }

		static string SkipTail() => _skipWhy.Count == 0 ? "" : $";跳过 {_skipWhy.Count} 棵:" + string.Join(";", _skipWhy.Skip(Math.Max(0, _skipWhy.Count - 3)));

		// 记挨打:血少了就算一次;那时身子碰着仙人掌另记一次(正常世界应该是 0,饥荒联动世界才扎人)
		static void TrackHurt(Player p)
		{
			if (p.statLife < _lastLife)
			{
				_hits++;
				_damage += _lastLife - p.statLife;
				if (TouchingCactus(p)) _cactusHits++;
			}
			_lastLife = p.statLife;
		}

		static bool TouchingCactus(Player p)
		{
			int x0 = (int)((p.position.X - 1f) / 16f), x1 = (int)((p.position.X + p.width + 1f) / 16f);
			int y0 = (int)((p.position.Y - 1f) / 16f), y1 = (int)((p.position.Y + p.height + 1f) / 16f);
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
					if (IsCactus(x, y)) return true;
			return false;
		}

		// ---- 找仙人掌 ----

		public static bool IsCactus(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == TileID.Cactus;

		static bool IsSand(int type) => type is TileID.Sand or TileID.Ebonsand or TileID.Pearlsand or TileID.Crimsand || TileID.Sets.Conversion.Sand[type];

		// 根 = 主干最下面那段:自己是仙人掌、下面是沙子。两边的枝下面是空的,不算
		public static bool IsRoot(int x, int y)
		{
			if (!IsCactus(x, y) || !Predicates.InBounds(x, y + 1)) return false;
			var b = Main.tile[x, y + 1];
			return b.HasTile && IsSand(b.TileType);
		}

		// 这一棵一共几段:根往上的主干 + 主干两边连着的枝
		static int Cells(int rx, int ry)
		{
			var seen = new HashSet<(int, int)> { (rx, ry) };
			var q = new Queue<(int x, int y)>();
			q.Enqueue((rx, ry));
			while (q.Count > 0 && seen.Count < 64)
			{
				var (x, y) = q.Dequeue();
				foreach (var (dx, dy) in new[] { (0, -1), (-1, 0), (1, 0), (0, 1) })
				{
					int nx = x + dx, ny = y + dy;
					if (ny > ry || Math.Abs(nx - rx) > 2 || !IsCactus(nx, ny)) continue;
					if (seen.Add((nx, ny))) q.Enqueue((nx, ny));
				}
			}
			return seen.Count;
		}

		public static List<(int x, int y, int cells, int dist)> FindRoots(int cx, int cy, int radius, HashSet<(int, int)> skip = null)
		{
			var list = new List<(int x, int y, int cells, int dist)>();
			int y0 = Math.Max(1, cy - radius), y1 = Math.Min(Main.maxTilesY - 2, cy + radius);
			for (int x = Math.Max(1, cx - radius); x <= Math.Min(Main.maxTilesX - 2, cx + radius); x++)
				for (int y = y0; y <= y1; y++)
				{
					if (!IsRoot(x, y) || (skip != null && skip.Contains((x, y)))) continue;
					if (Blueprints.Protects(x, y)) continue;
					// 往上比往下贵一半(爬坡慢),和 Harvest 挑矿脉一样
					int dy = y - cy;
					int d = Math.Abs(x - cx) + (dy < 0 ? -dy * 3 / 2 : dy);
					list.Add((x, y, Cells(x, y), d));
				}
			return list.OrderBy(r => r.dist).ToList();
		}

		// 半径里没有了:全图最近的仙人掌、最近的沙漠地表(表层连着 20 列以上是沙子)
		public static string FarHint(int px, int py, int radius)
		{
			var sb = new StringBuilder();
			(int x, int y, int d)? best = null;
			int yTop = 40, yBot = Math.Min(Main.maxTilesY - 2, (int)Main.rockLayer + 50);
			for (int x = 1; x < Main.maxTilesX - 1; x++)
				for (int y = yTop; y < yBot; y++)
				{
					if (!IsRoot(x, y)) continue;
					int d = Math.Abs(x - px) + Math.Abs(y - py);
					if (d > radius && (best == null || d < best.Value.d)) best = (x, y, d);
				}
			if (best is { } b)
				sb.Append($"全图最近的仙人掌在 ({b.x},{b.y}),离人 {b.d} 格({(b.x < px ? "西" : "东")}边 {Math.Abs(b.x - px)} 列),先 /nav 过去再发 /cactus");
			else sb.Append("全图地表一棵仙人掌都没有了(仙人掌会在沙子上慢慢长回来)");
			if (NearestDesert(px) is { } ds)
				sb.Append($";最近的沙漠地表 x={ds.x0}~{ds.x1}(地面约 y={ds.y}),{(ds.x0 > px ? "东" : ds.x1 < px ? "西" : "就在脚下这片")}");
			return sb.ToString();
		}

		static (int x0, int x1, int y)? NearestDesert(int px)
		{
			const int MinRun = 20;
			var runs = new List<(int x0, int x1, int y)>();
			int start = -1, ySum = 0;
			int yTop = 40, yBot = (int)Main.worldSurface + 20;
			for (int x = 1; x < Main.maxTilesX - 1; x++)
			{
				int sy = -1;
				for (int y = yTop; y < yBot; y++)
				{
					var t = Main.tile[x, y];
					if (t.HasTile && (Main.tileSolid[t.TileType] || t.TileType == TileID.Cactus)) { sy = y; break; }
				}
				// 表层第一块是仙人掌就往下找沙
				while (sy > 0 && sy < yBot && Main.tile[x, sy].TileType == TileID.Cactus) sy++;
				bool sand = sy > 0 && Main.tile[x, sy].HasTile && IsSand(Main.tile[x, sy].TileType);
				if (sand) { if (start < 0) { start = x; ySum = 0; } ySum += sy; }
				if ((!sand || x == Main.maxTilesX - 2) && start >= 0)
				{
					int end = sand ? x : x - 1;
					if (end - start + 1 >= MinRun) runs.Add((start, end, ySum / (end - start + 1)));
					start = -1;
				}
			}
			if (runs.Count == 0) return null;
			return runs.OrderBy(r => px >= r.x0 && px <= r.x1 ? 0 : Math.Min(Math.Abs(px - r.x0), Math.Abs(px - r.x1))).First();
		}

		// 不砍,只列出来
		public static string FindJson(int cx, int cy, int radius, int n)
		{
			var p = Main.LocalPlayer;
			var roots = FindRoots(cx, cy, radius);
			var sb = new StringBuilder("{\"ok\":true,\"radius\":").Append(radius).Append(",\"found\":").Append(roots.Count)
				.Append(",\"cells\":").Append(roots.Sum(r => r.cells))
				.Append(",\"have\":").Append(Have(p)).Append(",\"cactus\":[");
			for (int i = 0; i < roots.Count && i < n; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append("{\"x\":").Append(roots[i].x).Append(",\"y\":").Append(roots[i].y)
					.Append(",\"cells\":").Append(roots[i].cells).Append(",\"dist\":").Append(roots[i].dist).Append('}');
			}
			sb.Append(']');
			if (roots.Sum(r => r.cells) < 100)
				sb.Append(",\"far\":\"").Append(HttpServerSystem.JsonEscPublic(FarHint(Col(p), Feet(p), radius))).Append('"');
			return sb.Append('}').ToString();
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			int have = Have(p);
			return new StringBuilder("{\"outcome\":\"").Append(_outcome).Append('"')
				.Append(",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"done\":").Append(_outcome == "done" ? "true" : "false")
				.Append(",\"phase\":\"").Append(_ph).Append('"')
				.Append(",\"have\":").Append(have).Append(",\"want\":").Append(_want)
				.Append(",\"gained\":").Append(have - _have0)
				.Append(",\"chopped\":").Append(_chopped)
				.Append(",\"skipped\":").Append(_skipped.Count)
				.Append(",\"drops_left\":").Append(_dropsLeft)
				.Append(",\"target\":[").Append(_target.x).Append(',').Append(_target.y).Append(']')
				.Append(",\"seconds\":").Append(_ticks / 60)
				.Append(",\"hits\":").Append(_hits).Append(",\"damage\":").Append(_damage).Append(",\"cactus_hits\":").Append(_cactusHits)
				.Append(",\"harvest\":").Append(_ph == Ph.Chop ? Harvest.StatusJson() : "null")
				.Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(_reason)).Append("\"}").ToString();
		}

		static bool HasAxe(Player p)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false } it && it.axe > 0) return true;
			return false;
		}

		static int Col(Player p) => (int)(p.Center.X / 16f);
		static int Feet(Player p) => (int)((p.position.Y + p.height - 1f) / 16f);
	}
}
