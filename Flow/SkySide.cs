using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace AiTerra
{
	// 【从空岛侧面放绳上岛、开箱】/sky_side(11-22 主播:"空岛我是希望能直接到其中一个空岛两侧,然后用绳子快速上去然后拿宝箱")。
	// 以前的 /sky_climb(Flow/SkyClimb.cs)是走到岛正下方、搭绳挖穿岛底;这里不挖:
	//   1. 找岛:全图扫云块/雨云/雪云/日盘块,按列聚团(≥15 列),算出岛的左右边(那几行里有实心的最外一列)、岛面落脚点。
	//      默认挑【有没开过的箱子】的岛里综合最省的(绳数 + 离人横距/4);{"x","y"} 指定岛;{"any":true} 不看箱子
	//   2. 选边:岛左边/右边外侧 2~12 列里,从岛面落脚行往上 3 行一直到地面整列空(绳那列放得进,左右两列不实心、没液体),
	//      地面要是实地。绳顶 = 落脚行 - 3(人爬到绳顶脚比岛面高一行,横着一跳就上去)
	//   3. 走过去:标准寻路 RecedingNav(远路晶塔、钩跑、钩爪都在里面)
	//   4. 地面到岛边落脚点竖直距离在钩爪射程内:先让寻路直接钩上去;不行或太高就 RopeLadder 搭到绳顶,爬上去
	//   5. 从绳顶走上岛(寻路,短距离)
	//   6. 开岛上所有没开过的箱子(TreasureGrab:开、全拿、照规矩挖走箱子;{"keep_chest":true} 不挖)
	//   7. 下来:{"down":"recall"} 魔镜/回忆药水回城(有就默认这个)、{"down":"rope"} 寻路回绳底、{"down":"none"} 留在岛上
	// 统计(/sky_side_status 的 stats,/sky_climb 跑着时也记,方便对比):各段用时、绳用了几根、出钩几次/挂钩帧、钩跑帧、巡航帧、
	// 挨打几次(摔伤几次、多少血)、最低血、死没死
	public static class SkySide
	{
		const string Log = "[skyside]";
		static readonly int[] RopeItems = { ItemID.Rope, ItemID.SilkRope, ItemID.VineRope, ItemID.WebRope, ItemID.Chain };
		static readonly HashSet<int> IslandTiles = new() { TileID.Cloud, TileID.RainCloud, TileID.SnowCloud, TileID.Sunplate };
		const int MaxRope = 420;
		// 绳顶比岛面落脚行高几行(人爬到绳顶时脚大约在绳顶 +2 行,见 Player 绳子那段:头顶 8px 那格还是绳才能往上爬)
		const int TopAbove = 3;
		// 岛外侧选绳列:离岛边 2~SideScan 列
		const int SideScan = 12;

		public record Island(int X0, int X1, int Top, int Bottom, int E0, int E1, List<(int x, int y)> Chests, int Unopened);
		public record Plan(Island Isl, int Side, int Col, int Ground, int RopeTop, int LandX, int LandY, int Rope, int RopeHave, string RopeItem, bool Perched, bool HookFirst, float Score);

		enum Ph { Idle, Walk, HookUp, Rope, Hop, Top, Chest, Down, Done }
		static Ph _ph = Ph.Idle;
		static Plan _plan;
		static uint _t0, _phT0;
		static int _ropeExt, _topTries, _falls, _fallTicks, _chestIdx, _landX, _landY;
		static bool _keepChest, _hookTried;
		static string _down = "auto", _ropeName = "";
		static readonly List<string> _chestLog = new();
		public static string Outcome = "idle", Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.HookUp or Ph.Rope or Ph.Hop or Ph.Top or Ph.Chest or Ph.Down;

		static int Rows => Main.maxTilesY;
		static bool Solid(int x, int y) => WorldGen.InWorld(x, y, 2) && Main.tile[x, y].HasTile && Main.tileSolid[Main.tile[x, y].TileType] && !Main.tile[x, y].IsActuated;
		static bool Platform(int x, int y) => Solid(x, y) && Main.tileSolidTop[Main.tile[x, y].TileType];
		static bool NotSolidDry(int x, int y) => WorldGen.InWorld(x, y, 2) && !Solid(x, y) && Main.tile[x, y].LiquidAmount == 0;
		static bool RopeOk(int x, int y)
		{
			if (!WorldGen.InWorld(x, y, 2) || Main.tile[x, y].LiquidAmount > 0) return false;
			var t = Main.tile[x, y];
			return !t.HasTile || Main.tileCut[t.TileType] || Main.tileRope[t.TileType];
		}
		static bool RealGround(int x, int y)
		{
			if (!Solid(x, y) || Platform(x, y)) return false;
			int n = 0;
			for (int yy = y; yy <= y + 3; yy++) if (Solid(x, yy) && !Platform(x, yy)) n++;
			return n >= 3;
		}
		static int GroundBelow(int x, int from)
		{
			for (int y = from; y < System.Math.Min(Rows - 10, from + MaxRope); y++) if (RealGround(x, y)) return y;
			return int.MaxValue;
		}
		static bool AnySolid(int x, int y0, int y1)
		{
			for (int y = y0; y <= y1; y++) if (Solid(x, y)) return true;
			return false;
		}

		// ───── 找岛 ─────
		// 全图:每列从 40 行往下到 worldSurface×0.7,第一块云/日盘块;相邻(隔 ≤6 列、高低差 ≤20 行)连成一团,≥15 列算岛
		public static List<Island> FindIslands()
		{
			int top = 40, bottom = (int)(Main.worldSurface * 0.7);
			var cols = new List<(int x, int y)>();
			for (int x = 20; x < Main.maxTilesX - 20; x++)
				for (int y = top; y <= bottom; y++)
				{
					var t = Main.tile[x, y];
					if (t.HasTile && IslandTiles.Contains(t.TileType)) { cols.Add((x, y)); break; }
				}
			var groups = new List<List<(int x, int y)>>();
			foreach (var c in cols)
			{
				var host = groups.Count > 0 && c.x - groups[^1][^1].x <= 6 && System.Math.Abs(c.y - groups[^1][^1].y) <= 20 ? groups[^1] : null;
				if (host != null) host.Add(c); else groups.Add(new List<(int, int)> { c });
			}
			// 每团先算 列范围/顶/底,再把横向挨着(≤3 列)且上下范围重叠的并成一个岛
			// (11-22 SkySide 世界:房顶日盘块、湖岛两半和主体高低差超过 20 行,一个岛被切成两三段,选边时把旁边那段当成了"地面")
			var raw = new List<(int x0, int x1, int ty, int by, int n)>();
			foreach (var g in groups)
			{
				int ty = g.Min(c => c.y), by = ty;
				foreach (var (cx, cy) in g)
				{
					int y = cy;
					while (y + 1 < cy + 60 && Solid(cx, y + 1)) y++;
					if (y > by) by = y;
				}
				raw.Add((g[0].x, g[^1].x, ty, by, g.Count));
			}
			raw.Sort((a, b) => a.x0.CompareTo(b.x0));
			var merged = new List<(int x0, int x1, int ty, int by, int n)>();
			foreach (var r in raw)
			{
				int hit = merged.FindIndex(m => r.x0 <= m.x1 + 3 && r.x1 >= m.x0 - 3 && r.ty - 30 <= m.by && m.ty - 30 <= r.by);
				if (hit < 0) { merged.Add(r); continue; }
				var m = merged[hit];
				merged[hit] = (System.Math.Min(m.x0, r.x0), System.Math.Max(m.x1, r.x1), System.Math.Min(m.ty, r.ty), System.Math.Max(m.by, r.by), m.n + r.n);
			}
			var list = new List<Island>();
			foreach (var (x0, x1, ty, by, n) in merged.Where(m => m.n >= 15))
			{
				// 房子、草皮在云上面:岛的范围往上放 30 行
				int boxTop = System.Math.Max(10, ty - 30);
				// 左右边:那几行里还有实心的最外一列(连着 2 列都空就停)
				int e0 = x0, e1 = x1;
				for (int x = x0 - 1, gap = 0; x > x0 - 20 && gap < 2; x--) { if (AnySolid(x, boxTop, by)) { e0 = x; gap = 0; } else gap++; }
				for (int x = x1 + 1, gap = 0; x < x1 + 20 && gap < 2; x++) { if (AnySolid(x, boxTop, by)) { e1 = x; gap = 0; } else gap++; }
				var chests = new List<(int, int)>();
				int unopened = 0;
				for (int x = e0; x <= e1; x++)
					for (int y = boxTop; y <= by + 2; y++)
					{
						var t = Main.tile[x, y];
						if (!t.HasTile || t.TileType >= Main.tileContainer.Length || !Main.tileContainer[t.TileType]) continue;
						var a = TileObjectData.TopLeft(x, y);
						if (a.X != x || a.Y != y) continue;
						chests.Add((x, y));
						if (ChestSeen.Who(x, y) == null) unopened++;
					}
				list.Add(new Island(x0, x1, ty, by, e0, e1, chests, unopened));
			}
			return list;
		}

		// 岛面落脚点:从岛边往里 0~24 列,每列从岛范围顶往下第一块实心,上面 3 格空、脚下实心 → (列, 脚行)。side=-1 从左边往里找
		static (int x, int y)? Landing(Island isl, int side, int skip = 0)
		{
			int boxTop = System.Math.Max(10, isl.Top - 30);
			int start = side < 0 ? isl.E0 : isl.E1;
			int found = 0;
			for (int k = 0; k <= 24; k++)
			{
				int x = start - side * k;
				int y = boxTop;
				while (y <= isl.Bottom && !Solid(x, y)) y++;
				if (y > isl.Bottom) continue;
				// 脚行 y-1,身子 3 格(y-1..y-3)不实心、没液体
				if (!NotSolidDry(x, y - 1) || !NotSolidDry(x, y - 2) || !NotSolidDry(x, y - 3)) continue;
				// 落脚那块别是树(活树的树干 Solid=false,这里已经跳过);草藤之类不碍事
				if (found++ < skip) continue;
				return (x, y - 1);
			}
			return null;
		}

		// 一个岛的一侧:选绳列。返回 null = 这一侧不行(why 说原因)
		static Plan PlanSide(Player p, Island isl, int side, out string why)
		{
			why = "";
			var land = Landing(isl, side);
			if (land == null) { why = "岛面这边找不到落脚处"; return null; }
			var (lx, ly) = land.Value;
			int edge = side < 0 ? isl.E0 : isl.E1;
			int rt = ly - TopAbove;
			int px = (int)(p.Center.X / 16f);
			float hookPx = Nav.Game.NavSnapshot.ProfileOf(p).HookRangePx;
			Plan best = null;
			int blocked = 0, slabs = 0, offSurface = 0;
			// 【地面以地表线为准】(11-22 主播:"你没有使用今天做的那个准确识别地面的模块吗"):人工地表线(ManualSurface)优先,
			// 没画的列用自动找地表 v2(AutoSurface / SurfaceRule:浮空岛、悬空土石、树冠、深坑都跳过,按主播的人工线校准)。
			// 绳底第一块实心和地表行差 3 行以上(悬空的一坨、房顶、别的岛)不要这一列。联机没同步算不出(-1)的列才退回老判断
			int sx0 = System.Math.Min(edge + side * 2, edge + side * SideScan), sx1 = System.Math.Max(edge + side * 2, edge + side * SideScan);
			int[] surf = null;
			try { surf = Nav.Game.AutoSurface.Rows(sx0, sx1, out _); } catch (System.Exception e) { DiagLog.Write($"{Log} AutoSurface 出错,退回老判断:{e.Message}"); }
			int SurfaceAt(int x)
			{
				if (Nav.Game.ManualSurface.TryRow(x, out int mr)) return mr;
				return surf != null && x >= sx0 && x <= sx1 ? surf[x - sx0] : -1;
			}
			for (int k = 2; k <= SideScan; k++)
			{
				int c = edge + side * k;
				if (!WorldGen.InWorld(c, rt, 20)) continue;
				// 绳顶往上 2 行(头)也要空
				if (!NotSolidDry(c, rt - 1) || !NotSolidDry(c, rt - 2)) { blocked++; continue; }
				int g = -1;
				for (int y = rt; y < System.Math.Min(Rows - 10, rt + MaxRope); y++)
				{
					if (Solid(c, y) && !Platform(c, y)) { g = RealGround(c, y) ? y : -3; break; }
					if (Platform(c, y) || !RopeOk(c, y) || !NotSolidDry(c - 1, y) || !NotSolidDry(c + 1, y)) { g = -2; break; }
				}
				if (g == -3) slabs++;
				if (g < 0) { blocked++; continue; }
				// 地面得在岛底下面、不是别的岛的云/日盘块(旁边一个更低的岛不算地面)
				if (g <= isl.Bottom || IslandTiles.Contains(Main.tile[c, g].TileType)) { slabs++; continue; }
				int sr = SurfaceAt(c);
				if (sr >= 0)
				{
					if (System.Math.Abs(g - sr) > 3) { offSurface++; continue; }
				}
				else
				{
					// 算不出地表线(联机没同步):老判断,下面 40 行里空的过半 = 另一块悬空的东西
					int air = 0;
					for (int y = g; y < g + 40 && y < Rows - 10; y++) if (!Solid(c, y)) air++;
					if (air > 20) { slabs++; continue; }
				}
				int rope = (g - 1) - rt + 1;
				int hung = 0;
				for (int y = rt; y <= g - 1; y++) if (Main.tile[c, y].HasTile && Main.tileRope[Main.tile[c, y].TileType]) hung++;
				rope -= hung;
				bool Lower(int s)
				{
					foreach (int o in new[] { 6, 10, 14 })
						if (GroundBelow(c + s * o, g - 12) > g + 12) return true;
					return false;
				}
				bool perched = Lower(-1) && Lower(1);
				// 钩爪够得着:地上站着(脚 g-1)到岛面落脚点的距离在钩爪射程里,先让寻路自己钩上去
				float dx = (lx - c) * 16f, dy = ((g - 1) - ly) * 16f;
				bool hookFirst = hookPx > 0f && System.MathF.Sqrt(dx * dx + dy * dy) < hookPx - 24f;
				// 绳列离岛边越远,从绳顶到岛上越难(11-22 第一趟:绳在岛边外 10 列,寻路从绳顶跳不过去,顺绳下去垫了 18 块又上来):每远一列算 2 根绳
				float score = rope + System.Math.Abs(c - px) / 4f + (perched ? 150f : 0f) + (k - 2) * 2f;
				if (best == null || score < best.Score)
					best = new Plan(isl, side, c, g, rt, lx, ly, System.Math.Max(0, rope), 0, "", perched, hookFirst, score);
			}
			if (best == null) why = $"岛{(side < 0 ? "左" : "右")}边外 2~{SideScan} 列从岛面到地面没有一整列是空的(挡着 {blocked} 列"
				+ (slabs > 0 ? $",{slabs} 列底下是悬空的" : "") + (offSurface > 0 ? $",{offSurface} 列绳底不在地表线上(悬空/树/房顶)" : "") + ")";
			return best;
		}

		public static Plan Choose(Player p, int? x, int? y, bool any, int side, out string why, out List<string> notes)
		{
			why = ""; notes = new List<string>();
			var isl = FindIslands();
			if (isl.Count == 0) { why = "no_island(全图没找到 15 列以上的云块/日盘块)"; return null; }
			int px = x ?? (int)(p.Center.X / 16f), py = y ?? (int)(p.Center.Y / 16f);
			IEnumerable<Island> pool = isl;
			if (x.HasValue)
				pool = isl.OrderBy(i => System.Math.Max(0, System.Math.Max(i.E0 - px, px - i.E1)) + (y.HasValue ? System.Math.Abs(i.Top - py) / 2 : 0)).Take(1);
			else if (!any)
			{
				var withChest = isl.Where(i => i.Unopened > 0).ToList();
				if (withChest.Count == 0) notes.Add($"全图 {isl.Count} 个岛都没有没开过的箱子,照样挑最省的");
				else pool = withChest;
			}
			Plan best = null;
			foreach (var i in pool)
				foreach (int s in side == 0 ? new[] { -1, 1 } : new[] { side })
				{
					var pl = PlanSide(p, i, s, out string w);
					if (pl == null) { notes.Add($"岛 {i.E0}~{i.E1}:{w}"); continue; }
					if (best == null || pl.Score < best.Score) best = pl;
				}
			if (best == null) { why = "no_side_column(" + string.Join(";", notes.Take(4)) + ")"; return null; }
			var (item, have) = RopeHave(p);
			return best with { RopeItem = item, RopeHave = have };
		}

		static (string name, int have) RopeHave(Player p)
		{
			int bestType = 0, bestN = 0, total = 0;
			foreach (int t in RopeItems)
			{
				int n = RopeCount(p, t);
				total += n;
				if (n > bestN) { bestN = n; bestType = t; }
			}
			return (bestType > 0 ? Lang.GetItemNameValue(bestType) : "", total);
		}
		static int RopeCount(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58; i++) if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) n += p.inventory[i].stack;
			return n;
		}
		public static int RopeTotal(Player p) { int n = 0; foreach (int t in RopeItems) n += RopeCount(p, t); return n; }
		static string CurRope(Player p)
		{
			foreach (int t in RopeItems)
				if (Lang.GetItemNameValue(t) == _ropeName && RopeCount(p, t) > 0) return _ropeName;
			int bestType = 0, bestN = 0;
			foreach (int t in RopeItems) { int n = RopeCount(p, t); if (n > bestN) { bestN = n; bestType = t; } }
			_ropeName = bestType > 0 ? Lang.GetItemNameValue(bestType) : "";
			return _ropeName;
		}

		// ───── 开工 ─────
		public static bool Start(int? x, int? y, bool any, int side, bool planOnly, bool keepChest, string down, out string why, out Plan plan, out List<string> notes)
		{
			why = ""; plan = null; notes = null;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			plan = Choose(p, x, y, any, side, out why, out notes);
			if (plan == null) return false;
			if (planOnly) { _plan = plan; return true; }
			if (plan.RopeHave < plan.Rope && !plan.HookFirst)
			{ why = $"rope_short(要 {plan.Rope} 根绳,背包各种绳一共 {plan.RopeHave};地面 {plan.Ground} 行到岛面 {plan.LandY} 行)"; return false; }
			if (IsRunning) Stop("重新开始");
			if (SkyClimb.IsRunning) SkyClimb.Stop("改用 /sky_side");
			_plan = plan; _t0 = Main.GameUpdateCount;
			_ropeExt = 0; _topTries = 0; _falls = 0; _fallTicks = 0; _chestIdx = 0; _hookTried = false;
			_landX = plan.LandX; _landY = plan.LandY;
			_keepChest = keepChest; _down = string.IsNullOrEmpty(down) ? "auto" : down;
			_ropeName = plan.RopeItem;
			_chestLog.Clear();
			Outcome = "running"; Reason = "";
			SkyStats.Begin("sky_side", p);
			DiagLog.Write($"{Log} 开始:空岛 {plan.Isl.E0}~{plan.Isl.E1}(顶 {plan.Isl.Top} 底 {plan.Isl.Bottom},箱子 {plan.Isl.Chests.Count} 个没开过 {plan.Isl.Unopened})"
				+ $" 从{(plan.Side < 0 ? "左" : "右")}边上:绳列 {plan.Col},地面 {plan.Ground},绳顶 {plan.RopeTop},落脚 ({plan.LandX},{plan.LandY}),要 {plan.Rope} 根绳(有 {plan.RopeHave}){(plan.HookFirst ? ",钩爪够得着先试钩" : "")}{(plan.Perched ? ",脚下是高台" : "")}");
			GoPhase(Ph.Walk);
			RecedingNav.Start(plan.Col, plan.Ground - 1, RecedingNav.Mode.Stand, resumable: true);
			return true;
		}

		static void GoPhase(Ph ph)
		{
			SkyStats.Phase(_ph.ToString(), ph.ToString());
			_ph = ph; _phT0 = Main.GameUpdateCount;
			HoldDodge(ph is Ph.Rope or Ph.Hop);
		}

		// 【搭绳/绳顶甩钩时不让战斗走位接管移动】(11-22 腐化地实测:噬魂怪一直来,走位在 RopeLadder 放绳那几帧(没按键)接管,
		// 把人横着拽下绳,4 次掉绳放弃)。这两段把 AgentPermissions.Dodge 关掉(打怪照常),离开这两段/结束时放回原值
		static bool _dodgeHeld, _dodgeWas;
		static void HoldDodge(bool hold)
		{
			if (hold && !_dodgeHeld) { _dodgeWas = AgentPermissions.Dodge; AgentPermissions.Dodge = false; _dodgeHeld = true; DiagLog.Write($"{Log} 爬绳这段先不让走位接管"); }
			else if (!hold && _dodgeHeld) { if (!AgentPermissions.Dodge) AgentPermissions.Dodge = _dodgeWas; _dodgeHeld = false; }
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph is Ph.Walk or Ph.HookUp or Ph.Top or Ph.Down) RecedingNav.Stop();
			if (_ph == Ph.Rope) RopeLadder.Stop();
			if (_ph == Ph.Chest && TreasureGrab.IsRunning) TreasureGrab.Stop();
			if (_ph == Ph.Down && Recall.IsRunning) Recall.Stop("上空岛停了");
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			SkyStats.Phase(_ph.ToString(), "Done");
			HoldDodge(false);
			_ph = Ph.Done; Outcome = outcome; Reason = reason;
			SkyStats.End(outcome);
			DiagLog.Write($"{Log} 结束 {outcome} {reason} 用时{(Main.GameUpdateCount - _t0) / 60f:0.0}秒 {SkyStats.Brief()}");
			EventBus.Emit("task_done", "{\"task\":\"sky_side\",\"outcome\":\"" + outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\"}");
		}

		static bool OnIsland(Player p)
		{
			if (p.pulley || p.velocity.Y != 0f || p.grapCount > 0) return false;
			int fx = ActExecutor.OriginCx(p), fy = ActExecutor.OriginCy(p);
			return fx >= _plan.Isl.E0 - 1 && fx <= _plan.Isl.E1 + 1 && fy <= _plan.Isl.Bottom && fy >= _plan.Isl.Top - 32;
		}

		public static void Tick()
		{
			var p = Main.LocalPlayer;
			SkyStats.Watch(p);
			if (!IsRunning || _plan == null) return;
			if (p == null || !p.active) return;
			if (p.dead) { Stop("死了"); return; }
			uint inPh = Main.GameUpdateCount - _phT0;
			if (Main.GameUpdateCount - _t0 > 60 * 900) { Stop("总时长超过 15 分钟"); return; }
			// 搭绳时掉下来了(被鸟妖打下来、冲刺甩下):走回绳底接着爬(同 SkyClimb 11-18 的修法)
			if (_ph == Ph.Rope && inPh > 30 && FellOff(p))
			{
				if (++_fallTicks < 30) return;
				_fallTicks = 0;
				if (RopeLadder.IsRunning) RopeLadder.Stop();
				int fx0 = ActExecutor.OriginCx(p), fy0 = ActExecutor.OriginCy(p);
				if (++_falls > 3) { Finish("failed", $"掉下绳 {_falls} 次(最后落在 ({fx0},{fy0})),不爬了"); return; }
				DiagLog.Write($"{Log} 掉下绳了,落在 ({fx0},{fy0}),寻路回绳底 ({_plan.Col},{_plan.Ground - 1}) 接着爬(第 {_falls} 次)");
				GoPhase(Ph.Walk);
				RecedingNav.Start(_plan.Col, _plan.Ground - 1, RecedingNav.Mode.Stand, resumable: true);
				return;
			}
			_fallTicks = 0;
			switch (_ph)
			{
				case Ph.Walk:
				{
					if (inPh < 10 || RecedingNav.Active) return;
					int col = ActExecutor.OriginCx(p), feet = ActExecutor.OriginCy(p);
					// 路上已经上了岛(寻路顺手钩上去了):直接去开箱
					if (OnIsland(p)) { DiagLog.Write($"{Log} 寻路直接上岛了 ({col},{feet})"); BeginChests(p); return; }
					if (System.Math.Abs(col - _plan.Col) > 1 || System.Math.Abs(feet - (_plan.Ground - 1)) > 2)
					{ Finish("failed", $"没走到绳底 ({_plan.Col},{_plan.Ground - 1})(人在 ({col},{feet}),寻路 {RecedingNav.LastStop} {RecedingNav.LastDetail})"); return; }
					if (_plan.HookFirst && !_hookTried)
					{
						_hookTried = true;
						DiagLog.Write($"{Log} 岛面落脚点在钩爪射程内,先让寻路钩上去 ({_landX},{_landY})");
						GoPhase(Ph.HookUp);
						RecedingNav.Start(_landX, _landY, RecedingNav.Mode.Stand, noMine: true, noBuild: true);
						return;
					}
					BeginRope(p, feet);
					return;
				}
				case Ph.HookUp:
				{
					if (inPh < 10 || RecedingNav.Active) return;
					if (OnIsland(p)) { DiagLog.Write($"{Log} 钩上岛了 ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}),用 {inPh / 60f:0.0} 秒"); BeginChests(p); return; }
					DiagLog.Write($"{Log} 钩没上去(寻路 {RecedingNav.LastStop} {RecedingNav.LastDetail}),改搭绳");
					if (_plan.RopeHave < _plan.Rope) { Finish("failed", $"钩爪没上去,绳又不够(要 {_plan.Rope},有 {_plan.RopeHave})"); return; }
					GoPhase(Ph.Walk);
					RecedingNav.Start(_plan.Col, _plan.Ground - 1, RecedingNav.Mode.Stand, resumable: true);
					return;
				}
				case Ph.Rope:
				{
					if (inPh < 10 || RopeLadder.IsRunning) return;
					int top = RopeLadder.TopWy;
					if (top < 0 || top > _plan.RopeTop)
					{
						string had = _ropeName, next = CurRope(p);
						int from = top >= 0 ? top : ActExecutor.OriginCy(p);
						if (next.Length > 0 && (next != had && top >= 0 || _ropeExt++ < 3 && RopeLadder.Outcome == "blocked")
							&& RopeLadder.Start(next, System.Math.Max(1, from - _plan.RopeTop + (top >= 0 ? 0 : 1)), out _, startWy: top >= 0 ? top - 1 : -1, col: _plan.Col))
						{ DiagLog.Write($"{Log} 绳停在 {top} 行({RopeLadder.Outcome} {RopeLadder.Reason}),用 {next} 接着搭"); GoPhase(Ph.Rope); return; }
						Finish("failed", $"绳只搭到第 {top} 行(要到 {_plan.RopeTop}):{RopeLadder.Outcome} {RopeLadder.Reason}{(next.Length == 0 ? ";各种绳都用完了" : "")}");
						return;
					}
					_topTries = 0;
					// 绳列离落脚点 3 列以上、有钩爪:从绳顶甩钩钩岛边(寻路从绳上跳不过去时会顺绳下去垫方块再上来,11-22 第一趟白花 16 秒)
					if (System.Math.Abs(_landX - _plan.Col) > 2 && Nav.Game.NavSnapshot.ProfileOf(p).HookRangePx > 0f)
					{
						_hopTries = 0; _badHook.Clear(); _hopPick = false;
						GoPhase(Ph.Hop);
						return;
					}
					GoPhase(Ph.Top);
					RecedingNav.Start(_landX, _landY, RecedingNav.Mode.Stand);
					return;
				}
				case Ph.Hop:
					HopTick(p, inPh);
					return;
				case Ph.Top:
				{
					if (inPh < 10 || RecedingNav.Active) return;
					if (OnIsland(p)) { DiagLog.Write($"{Log} 上岛了 ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})"); BeginChests(p); return; }
					if (_topTries++ < 2)
					{
						var l2 = Landing(_plan.Isl, _plan.Side, skip: _topTries * 2);
						if (l2 != null) { _landX = l2.Value.x; _landY = l2.Value.y; }
						DiagLog.Write($"{Log} 没站上岛(人在 ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}),寻路 {RecedingNav.LastStop} {RecedingNav.LastDetail}),换 ({_landX},{_landY}) 再试");
						GoPhase(Ph.Top);
						RecedingNav.Start(_landX, _landY, RecedingNav.Mode.Stand);
						return;
					}
					Finish("failed", $"绳搭好了但没走上岛(人在 ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}),寻路 {RecedingNav.LastStop} {RecedingNav.LastDetail})");
					return;
				}
				case Ph.Chest:
				{
					if (inPh < 5 || TreasureGrab.IsRunning) return;
					if (_chestIdx > 0 && _chestIdx <= _chests.Count)
						_chestLog.Add($"({_chests[_chestIdx - 1].x},{_chests[_chestIdx - 1].y}) {TreasureGrab.Outcome} {TreasureGrab.Reason}");
					NextChest(p);
					return;
				}
				case Ph.Down:
				{
					if (inPh < 10 || RecedingNav.Active || Recall.IsRunning) return;
					Finish("done", ChestSummary() + $";下来:{(_down == "recall" ? "回城 " + Recall.Outcome + " " + Recall.Reason : "寻路回绳底 " + RecedingNav.LastStop)}");
					return;
				}
			}
		}

		// ───── 绳顶甩钩上岛 ─────
		// 每帧在 SetControls 里跑(SkySidePlayer):瞄岛边落脚点附近露在外面的一块,按钩;钩住了等拉过去停下,按跳松钩,再寻路站到落脚点。
		// 一个钩点 45 帧没钩住换下一个,换 4 个还不行就交给寻路
		static int _hopTries, _hopStage, _hx, _hy;
		static uint _hopT;
		static bool _hopPick, _hopHeld;
		static readonly HashSet<(int, int)> _badHook = new();

		static bool PickHop(Player p)
		{
			float range = Nav.Game.NavSnapshot.ProfileOf(p).HookRangePx - 12f;
			int side = _plan.Side, best = int.MaxValue;
			_hx = _hy = -1;
			for (int x = _landX - side * 4; x != _landX + side * 2; x += side)
				for (int y = _landY + 1; y <= _landY + 5; y++)
				{
					if (!Solid(x, y) || _badHook.Contains((x, y))) continue;
					if (Solid(x + side, y) && Solid(x, y - 1)) continue;   // 朝绳那面和上面都被挡着,钩头打不到
					var c = new Vector2(x * 16f + 8f, y * 16f + 8f);
					if (Vector2.Distance(c, p.Center) > range) continue;
					int score = System.Math.Abs(y - (_landY + 1)) * 3 + System.Math.Abs(x - _landX);
					if (score < best) { best = score; _hx = x; _hy = y; }
				}
			return _hx >= 0;
		}

		static void HopTick(Player p, uint inPh)
		{
			if (!_hopPick)
			{
				_hopPick = true; _hopStage = 0; _hopT = Main.GameUpdateCount; _hopHeld = false;
				if (_hopTries++ >= 4 || !PickHop(p))
				{
					DiagLog.Write($"{Log} 绳顶甩钩{(_hopTries > 4 ? "试了 4 个钩点都没钩住" : "够不着岛边能钩的方块")},交给寻路");
					p.controlHook = false;
					GoPhase(Ph.Top);
					RecedingNav.Start(_landX, _landY, RecedingNav.Mode.Stand);
					return;
				}
				DiagLog.Write($"{Log} 绳顶甩钩 ({_hx},{_hy}) 第 {_hopTries} 次,人在 ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})");
			}
			uint t = Main.GameUpdateCount - _hopT;
			switch (_hopStage)
			{
				case 0:
					Cursor.AimTile(_hx, _hy);
					if (!_hopHeld) p.releaseHook = true;
					p.controlHook = true; _hopHeld = true;
					if (p.grapCount > 0 && p.grappling[0] >= 0) { p.controlHook = false; _hopStage = 1; _hopT = Main.GameUpdateCount; return; }
					if (t > 45) { p.controlHook = false; _badHook.Add((_hx, _hy)); _hopPick = false; }
					return;
				case 1:
					// 拉过去:速度降下来(到了钩点)或者 60 帧
					if (p.grapCount == 0 && t > 5) { _hopStage = 2; _hopT = Main.GameUpdateCount; return; }
					if (p.velocity.Length() > 0.5f && t < 60) return;
					p.controlJump = true; p.releaseJump = true;   // 按跳松钩
					_hopStage = 2; _hopT = Main.GameUpdateCount;
					return;
				case 2:
					if (t < 20 && p.velocity.Y != 0f) return;
					DiagLog.Write($"{Log} 甩钩上去了,人在 ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}),寻路站到落脚点 ({_landX},{_landY})");
					GoPhase(Ph.Top);
					RecedingNav.Start(_landX, _landY, RecedingNav.Mode.Stand);
					return;
			}
		}

		static void BeginRope(Player p, int feet)
		{
			string rope = CurRope(p);
			if (rope.Length == 0) { Finish("failed", "没有绳"); return; }
			int n = System.Math.Max(1, feet - _plan.RopeTop + 1);
			if (!RopeLadder.Start(rope, n, out string why, col: _plan.Col)) { Finish("failed", "搭绳没开工:" + why); return; }
			DiagLog.Write($"{Log} 搭绳 {n} 根({rope}) 从 {feet} 行到 {_plan.RopeTop} 行");
			GoPhase(Ph.Rope);
		}

		static List<(int x, int y)> _chests = new();
		static void BeginChests(Player p)
		{
			// 箱子按离人近的先开;开过的(ChestSeen 记了谁开的)跳过
			_chests = _plan.Isl.Chests.Where(c => ChestSeen.Who(c.x, c.y) == null && Main.tile[c.x, c.y].HasTile)
				.OrderBy(c => System.Math.Abs(c.x - ActExecutor.OriginCx(p)) + System.Math.Abs(c.y - ActExecutor.OriginCy(p))).ToList();
			_chestIdx = 0;
			DiagLog.Write($"{Log} 岛上 {_chests.Count} 个没开过的箱子:{string.Join(" ", _chests.Select(c => $"({c.x},{c.y})"))}");
			GoPhase(Ph.Chest);
			NextChest(p);
		}

		static void NextChest(Player p)
		{
			while (_chestIdx < _chests.Count)
			{
				var (cx, cy) = _chests[_chestIdx++];
				if (!Main.tile[cx, cy].HasTile) continue;
				TreasureGrab.KeepChest = _keepChest;
				if (TreasureGrab.Start(cx, cy, out string why)) return;
				_chestLog.Add($"({cx},{cy}) 没开工:{why}");
			}
			// 箱子都开完了:下来
			string down = _down;
			if (down == "auto") down = Recall.HasTool(p) ? "recall" : "none";
			_down = down;
			if (down == "recall")
			{
				if (Recall.Start(3, out string rwhy, halt: false)) { GoPhase(Ph.Down); return; }
				Finish("done", ChestSummary() + ";回城没开工:" + rwhy);
				return;
			}
			if (down == "rope")
			{
				GoPhase(Ph.Down);
				RecedingNav.Start(_plan.Col, _plan.Ground - 1, RecedingNav.Mode.Stand, resumable: true);
				return;
			}
			Finish("done", ChestSummary() + ";留在岛上");
		}

		static string ChestSummary() => _chests.Count == 0 && _chestLog.Count == 0 ? "上岛了,岛上没有没开过的箱子" : $"开箱 {_chestLog.Count}/{_chests.Count}:" + string.Join(";", _chestLog);

		static bool FellOff(Player p)
		{
			if (p.pulley || p.velocity.Y != 0f || p.grappling[0] >= 0) return false;
			int col = Predicates.PillarCol(p), feet = ActExecutor.OriginCy(p);
			if (OnIsland(p)) return false;
			return System.Math.Abs(col - _plan.Col) > 2 || feet > _plan.Ground - 1 + 2;
		}

		// ───── JSON ─────
		public static string PlanJson(Plan pl) => pl == null ? "null" :
			$"{{\"island\":[{pl.Isl.E0},{pl.Isl.E1}],\"island_top\":{pl.Isl.Top},\"island_bottom\":{pl.Isl.Bottom},\"chests\":{pl.Isl.Chests.Count},\"unopened\":{pl.Isl.Unopened},"
			+ $"\"side\":\"{(pl.Side < 0 ? "left" : "right")}\",\"col\":{pl.Col},\"ground\":{pl.Ground},\"rope_top\":{pl.RopeTop},\"land\":[{pl.LandX},{pl.LandY}],"
			+ $"\"rope\":{pl.Rope},\"rope_have\":{pl.RopeHave},\"rope_item\":\"{HttpServerSystem.JsonEscPublic(pl.RopeItem)}\",\"hook_first\":{(pl.HookFirst ? "true" : "false")},\"perched\":{(pl.Perched ? "true" : "false")}}}";

		public static string IslandsJson(Player p)
		{
			var sb = new StringBuilder("{\"ok\":true,\"islands\":[");
			int px = (int)(p.Center.X / 16f);
			bool first = true;
			foreach (var i in FindIslands().OrderBy(i => System.Math.Abs((i.E0 + i.E1) / 2 - px)))
			{
				if (!first) sb.Append(',');
				first = false;
				sb.Append($"{{\"x0\":{i.E0},\"x1\":{i.E1},\"top\":{i.Top},\"bottom\":{i.Bottom},\"dist\":{System.Math.Abs((i.E0 + i.E1) / 2 - px)},\"chests\":[")
				  .Append(string.Join(",", i.Chests.Select(c => $"[{c.x},{c.y}]"))).Append($"],\"unopened\":{i.Unopened}}}");
			}
			return sb.Append("]}").ToString();
		}

		public static string StatusJson() =>
			"{\"ok\":true,\"running\":" + (IsRunning ? "true" : "false") + ",\"phase\":\"" + _ph + "\",\"outcome\":\"" + Outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason) + "\""
			+ ",\"plan\":" + PlanJson(_plan) + ",\"falls\":" + _falls + ",\"rope_placed\":" + RopeLadder.Placed + ",\"chests\":[" + string.Join(",", _chestLog.Select(c => "\"" + HttpServerSystem.JsonEscPublic(c) + "\"")) + "]"
			+ ",\"stats\":" + SkyStats.Json() + "}";
	}

	// 上空岛的统计:/sky_side 和 /sky_climb 跑着时都记(对比用)。各段用时、绳、钩爪、钩跑、挨打/摔伤、最低血
	public static class SkyStats
	{
		static string _task = "";
		static bool _on;
		static uint _t0, _phT0, _tEnd;
		static int _rope0, _ropeEnd, _hookThrows, _hookTicks, _sprintTicks, _sprintSegs, _cruiseTicks, _hits, _hitDmg, _falls, _fallDmg, _minLife, _deaths, _lifeMax;
		static bool _wasSprint;
		static float _dist;
		static Vector2 _last;
		static readonly HashSet<int> _hookIds = new();
		static readonly List<string> _phases = new();
		static string _climbPh = "";
		public static string Task => _task;
		static System.Reflection.FieldInfo _hsField;

		public static void Begin(string task, Player p)
		{
			_task = task; _on = true;
			_t0 = _phT0 = Main.GameUpdateCount; _tEnd = 0;
			_rope0 = SkySide.RopeTotal(p); _ropeEnd = -1;
			_hookThrows = _hookTicks = _sprintTicks = _sprintSegs = _cruiseTicks = _hits = _hitDmg = _falls = _fallDmg = _deaths = 0;
			_minLife = p.statLife; _lifeMax = p.statLifeMax2;
			_dist = 0f; _last = p.Center; _wasSprint = false;
			_hookIds.Clear(); _phases.Clear(); _climbPh = "";
		}

		public static void Phase(string from, string to)
		{
			if (!_on) return;
			uint now = Main.GameUpdateCount;
			if (from != "Idle" && from != "Done") _phases.Add($"{from} {F((now - _phT0) / 60f)}秒");
			_phT0 = now;
		}

		public static void End(string outcome)
		{
			if (!_on) return;
			_on = false; _tEnd = Main.GameUpdateCount;
			var p = Main.LocalPlayer;
			if (p != null) _ropeEnd = SkySide.RopeTotal(p);
		}

		static bool HookSprinting()
		{
			try
			{
				_hsField ??= typeof(Nav.Game.NavRunner).GetField("_hookSprint", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
				return _hsField?.GetValue(null) != null;
			}
			catch { return false; }
		}

		public static void Watch(Player p)
		{
			// /sky_climb 也记:它开始/结束时自己接上
			if (!_on && SkyClimb.IsRunning && p != null && !SkySide.IsRunning) { Begin("sky_climb", p); }
			if (_on && _task == "sky_climb")
			{
				string ph = SkyClimbPhase();
				if (ph != _climbPh) { Phase(_climbPh.Length == 0 ? "Idle" : _climbPh, ph); _climbPh = ph; }
				if (!SkyClimb.IsRunning) { Phase(_climbPh, "Done"); End(SkyClimb.Outcome); DiagLog.Write("[skyside] /sky_climb 统计 " + Brief()); }
			}
			if (!_on || p == null || !p.active) return;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr == null || !pr.active || pr.owner != p.whoAmI || !Main.projHook[pr.type]) continue;
				if (_hookIds.Add(pr.identity)) _hookThrows++;
			}
			if (_hookIds.Count > 64) _hookIds.RemoveWhere(id => !Main.projectile.Any(q => q != null && q.active && q.identity == id));
			if (p.grapCount > 0) _hookTicks++;
			bool hs = HookSprinting();
			if (hs) _sprintTicks++;
			if (hs && !_wasSprint) _sprintSegs++;
			_wasSprint = hs;
			if (Nav.Game.NavRunner.PlannedAirborne) _cruiseTicks++;
			if (p.statLife < _minLife) _minLife = p.statLife;
			if (!p.dead) { _dist += Vector2.Distance(_last, p.Center) / 16f; }
			_last = p.Center;
		}

		static System.Reflection.FieldInfo _climbField;
		static string SkyClimbPhase()
		{
			try
			{
				_climbField ??= typeof(SkyClimb).GetField("_ph", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
				return _climbField?.GetValue(null)?.ToString() ?? "?";
			}
			catch { return "?"; }
		}

		public static void NoteHurt(Player.HurtInfo info)
		{
			if (!_on) return;
			_hits++; _hitDmg += info.Damage;
			// 摔落:原版 PlayerDeathReason.ByOther(0)
			if (info.DamageSource != null && info.DamageSource.SourceOtherIndex == 0) { _falls++; _fallDmg += info.Damage; }
		}
		public static void NoteDeath() { if (_on) _deaths++; }

		static string F(float v) => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

		public static string Brief() =>
			$"{_task} 用时 {((_on ? Main.GameUpdateCount : _tEnd) - _t0) / 60f:0.0}秒 [{string.Join(",", _phases)}] 绳 {Used()} 根 出钩 {_hookThrows} 次 挂钩 {_hookTicks} 帧 钩跑 {_sprintSegs} 段/{_sprintTicks} 帧 巡航 {_cruiseTicks} 帧 "
			+ $"挨打 {_hits} 次 {_hitDmg} 血(摔 {_falls} 次 {_fallDmg} 血) 最低血 {_minLife}/{_lifeMax} 死 {_deaths} 走了 {_dist:0} 格";

		static int Used()
		{
			int now = _ropeEnd >= 0 && !_on ? _ropeEnd : Main.LocalPlayer is { } p ? SkySide.RopeTotal(p) : _rope0;
			return _rope0 - now;
		}

		public static string Json() =>
			$"{{\"task\":\"{_task}\",\"running\":{(_on ? "true" : "false")},\"seconds\":{F(((_on ? Main.GameUpdateCount : _tEnd) - _t0) / 60f)},\"phases\":[{string.Join(",", _phases.Select(s => "\"" + s + "\""))}],"
			+ $"\"rope_used\":{Used()},\"hook_throws\":{_hookThrows},\"hooked_ticks\":{_hookTicks},\"hooksprint_segments\":{_sprintSegs},\"hooksprint_ticks\":{_sprintTicks},\"cruise_ticks\":{_cruiseTicks},"
			+ $"\"hits\":{_hits},\"hit_damage\":{_hitDmg},\"fall_hits\":{_falls},\"fall_damage\":{_fallDmg},\"min_life\":{_minLife},\"life_max\":{_lifeMax},\"deaths\":{_deaths},\"moved_cells\":{(int)_dist}}}";
	}

	public class SkySideSystem : ModSystem
	{
		public override void PostUpdateEverything()
		{
			if (Main.dedServ) return;
			// SkySide.Tick 在 SkySidePlayer.SetControls 里跑(绳顶甩钩要按键,和 HookDig 一样)
			try { StarPickup.Tick(); }
			catch (System.Exception e) { DiagLog.Write("[stars] tick: " + e); }
		}

		public override void ModifyTimeRate(ref double timeRate, ref double tileUpdateRate, ref double eventUpdateRate)
		{
			// 测试用:/stars {"debug_rate":N} 让夜里过得快 N 倍(落星按事件更新次数掉,一夜总数不变)
			if (StarPickup.DebugRate > 1 && Main.netMode == NetmodeID.SinglePlayer) { timeRate *= StarPickup.DebugRate; eventUpdateRate *= StarPickup.DebugRate; }
		}
	}

	public class SkySidePlayer : ModPlayer
	{
		public override void SetControls()
		{
			if (Player.whoAmI != Main.myPlayer || Main.dedServ) return;
			try { SkySide.Tick(); }
			catch (System.Exception e) { DiagLog.Write("[skyside] tick: " + e); }
		}

		public override void OnHurt(Player.HurtInfo info)
		{
			if (Player.whoAmI != Main.myPlayer) return;
			SkyStats.NoteHurt(info);
			StarPickup.NoteHurt(info);
		}

		public override void Kill(double damage, int hitDirection, bool pvp, Terraria.DataStructures.PlayerDeathReason damageSource)
		{
			if (Player.whoAmI == Main.myPlayer) SkyStats.NoteDeath();
		}
	}
}
