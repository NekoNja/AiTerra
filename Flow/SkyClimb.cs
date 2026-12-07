using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【上空岛最短路线】(11-14 主播:"最短路线接口:从空岛底部绳子上去再挖进空岛")。
	// 11-13 直播大肥鱼两次上不去西边空岛("山太陡上不去,绳也够不着"),我是手动:map_rect 找一列头顶到岛底都空的,
	// 站在正下方 /rope_ladder 搭 190 根上去,再挖进岛里。这里把这几步串起来:
	//   /sky_climb {"x":列,"y":行}  给空岛上任意一格(大概位置就行);{"find":true} 找离人最近的空岛(云块/日盘块)
	//            {"plan":true} 只算不走,返回选的列、要多少绳、岛底多厚
	//   1. 选列:岛的横向范围里每一列,岛底下到地面整列空(绳那列没方块、左右两列不实心、没液体),
	//      按 绳长 + 3×岛底厚度 + 离人距离/4 打分,取最小
	//   2. 走到那一列的地面上(寻路)
	//   3. RopeLadder 从脚下往上搭,一路挖穿岛底(挖的格数按岛底厚度放宽),绳搭到岛面那一行
	//   4. 从绳顶走上岛面(寻路,短距离)
	// 绳不够直接拒绝并说要多少。/halt、/sky_climb_stop 停
	public static class SkyClimb
	{
		const string Log = "[sky]";
		static readonly int[] RopeItems = { ItemID.Rope, ItemID.SilkRope, ItemID.VineRope, ItemID.WebRope, ItemID.Chain };
		static readonly HashSet<int> IslandTiles = new() { TileID.Cloud, TileID.RainCloud, TileID.SnowCloud, TileID.Sunplate };
		const int MaxRope = 400, MaxThick = 24;

		enum Ph { Idle, Walk, Rope, Shaft, Hook, Top, Done }
		static bool _useHook;
		// 挖井:人挂在绳上是居中的(原版绳上 position.X = 列中心 - 半个身宽),身宽 20px 两边各压进隔壁列 2px,
		// 1 格宽的洞钻不进去(11-14 Test2 实测:RopeLadder 只挖绳那一列,爬到岛底就"头顶挡着")。所以岛底挖 3 格宽
		static bool _digIssued;
		static int _digX, _digY, _digFails, _ropeExt;
		static Ph _ph = Ph.Idle;
		static Plan _plan;
		static uint _t0, _phT0;
		public static string Outcome = "idle", Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Rope or Ph.Shaft or Ph.Hook or Ph.Top;

		// Perched:脚下那块比左右两边的地面高出一大截(站在悬空的一坨/高台上),掉下绳会落到更低的地方,见 Choose
		public record Plan(int Col, int Ground, int Bottom, int Surface, int Thick, int Rope, int IslandX0, int IslandX1, string RopeItem, int RopeHave, bool Perched = false);

		static int Rows => Main.maxTilesY;
		static bool Solid(int x, int y) => WorldGen.InWorld(x, y, 2) && Main.tile[x, y].HasTile && Main.tileSolid[Main.tile[x, y].TileType] && !Main.tile[x, y].IsActuated;
		// 平台(tileSolidTop):Solid 也算它实心,但人从下往上穿得过,绳那一格 RopeLadder 会挖掉(11-18)
		static bool Platform(int x, int y) => Solid(x, y) && Main.tileSolidTop[Main.tile[x, y].TileType];
		// 挂绳往上爬时身子两边那两列过得去:不实心,或者是平台(从下往上穿)、没液体
		static bool BodyPass(int x, int y) => WorldGen.InWorld(x, y, 2) && (!Solid(x, y) || Platform(x, y)) && Main.tile[x, y].LiquidAmount == 0;
		// 真能当地面的实地:实心、不是平台,而且往下 3 行里至少 3 格实心(薄薄一层底下又是空的,是悬空的板子,不算)
		static bool RealGround(int x, int y)
		{
			if (!Solid(x, y) || Platform(x, y)) return false;
			int n = 0;
			for (int yy = y; yy <= y + 3; yy++) if (Solid(x, yy) && !Platform(x, yy)) n++;
			return n >= 3;
		}
		// 这一列从 from 行往下第一块实地(平台、薄板跳过),找不到返回 int.MaxValue
		static int GroundBelow(int x, int from)
		{
			for (int y = from; y < System.Math.Min(Rows - 10, from + MaxRope); y++) if (RealGround(x, y)) return y;
			return int.MaxValue;
		}
		static bool Empty(int x, int y) => WorldGen.InWorld(x, y, 2) && !Main.tile[x, y].HasTile && Main.tile[x, y].LiquidAmount == 0;
		static bool NotSolidDry(int x, int y) => WorldGen.InWorld(x, y, 2) && !Solid(x, y) && Main.tile[x, y].LiquidAmount == 0;
		// 挂绳的人过得去的一行:中间那列放得进绳,左右两列不实心(人在绳上居中,身子压进两边各 2px)
		static bool Clear3(int c, int y) => RopeOk(c, y) && NotSolidDry(c - 1, y) && NotSolidDry(c + 1, y);

		// 绳放得进:空格、草藤(原版放绳时顶掉)、已经有绳;树干、家具这些放不进
		static bool RopeOk(int x, int y)
		{
			if (!WorldGen.InWorld(x, y, 2) || Main.tile[x, y].LiquidAmount > 0) return false;
			var t = Main.tile[x, y];
			return !t.HasTile || Main.tileCut[t.TileType] || Main.tileRope[t.TileType];
		}

		// 离人最近的空岛:地表以上(worldSurface 的 0.7 以内)找云块/日盘块,按列聚成团
		public static (int x0, int x1, int y)? FindIsland(Player p, int nearX = -1, int nearY = -1)
		{
			int px = nearX >= 0 ? nearX : (int)(p.Center.X / 16f);
			int top = 40, bottom = (int)(Main.worldSurface * 0.7);
			int radius = nearX >= 0 ? 120 : 1200;
			var cols = new List<(int x, int y)>();
			for (int x = System.Math.Max(10, px - radius); x <= System.Math.Min(Main.maxTilesX - 10, px + radius); x++)
				for (int y = nearY >= 0 ? System.Math.Max(top, nearY - 40) : top; y <= (nearY >= 0 ? System.Math.Min(bottom, nearY + 40) : bottom); y++)
				{
					var t = Main.tile[x, y];
					if (t.HasTile && IslandTiles.Contains(t.TileType)) { cols.Add((x, y)); break; }
				}
			if (cols.Count == 0) return null;
			// 相邻(隔 ≤6 列、高低差 ≤20 行)的连成一团。11-14 Test2:岛上方飘着一小块云(194 行),只按列连的话
			// 和下面的岛(235 行)并成一团,选列时把岛本身当成了地面
			var groups = new List<List<(int x, int y)>>();
			foreach (var c in cols.OrderBy(c => c.x))
			{
				var host = groups.FirstOrDefault(gr => c.x - gr[^1].x <= 6 && System.Math.Abs(c.y - gr[^1].y) <= 20);
				if (host != null) host.Add(c);
				else groups.Add(new List<(int, int)> { c });
			}
			int py = nearY >= 0 ? nearY : (int)(p.Center.Y / 16f);
			float Dist(List<(int x, int y)> gr) => System.Math.Abs((gr[0].x + gr[^1].x) / 2 - px) + (nearY >= 0 ? System.Math.Abs(gr.Min(c => c.y) - py) : 0);
			// 小团(一小块云)不算岛:优先 15 列以上的
			var g = groups.Where(gr => gr.Count >= 15).OrderBy(Dist).FirstOrDefault()
				?? groups.OrderBy(Dist).First();
			return (g[0].x, g[^1].x, g.Min(c => c.y));
		}

		// 在 [x0,x1] 里选一列。islandTop:岛最高那一行(从这往下找岛底)
		public static Plan Choose(Player p, int x0, int x1, int islandTop, out string why)
		{
			why = "";
			int px = (int)(p.Center.X / 16f);
			Plan best = null; float bestScore = float.MaxValue;
			int tried = 0, slabs = 0;
			for (int c = x0 - 3; c <= x1 + 3; c++)
			{
				if (!WorldGen.InWorld(c, islandTop, 10)) continue;
				// 岛底:从岛顶往下第一段实心之后,再往下的最后一块实心(岛可能有好几层:房子、云)。往下 80 行内找"下面一直空到地面"的那一块
				int b = -1;
				for (int y = islandTop; y < islandTop + 80 && y < Rows - 10; y++)
					if ((Solid(c - 1, y) || Solid(c, y) || Solid(c + 1, y)) && Clear3(c, y + 1) && Clear3(c, y + 2) && Clear3(c, y + 3)) { b = y; break; }
				if (b < 0) continue;
				// 地面:岛底往下第一块实地。
				// 11-18 联机第四天 bug:以前"第一块实心"就当地面,平台、薄板也算。克那次选了 2981 列"地面 374 行",
				// 其实是半空一坨东西的顶(真地面在 427 行),人站上去搭绳,爬到 207 行被鸟妖的羽毛逼着冲刺,甩下绳落到 427,
				// 绳底在 373 够不着,解卡"靠近中"转了 50 秒。现在:平台不算地面(人从下往上穿得过,绳那格 RopeLadder 挖掉),
				// 薄板(下面 3 行里不满 3 格实心)这一列不要;两边地面都比它低一大截的(站在高台/悬空一坨上)记 Perched、打分加重
				int g = -1;
				for (int y = b + 1; y < System.Math.Min(Rows - 10, b + MaxRope + 1); y++)
				{
					// 平台要挖掉才能挂绳;蓝图(场地/房子)里的平台受保护挖不了,这一列不要
					// (11-18 实测:选了 2954 列,478 行是战斗平台1 的底层平台,绳搭到 479 就 occupied,三次重试都停在那)
					if (Platform(c, y)) { if (Blueprints.ProtectsFromNav(c, y)) { g = -2; break; } continue; }
					if (Solid(c, y)) { g = RealGround(c, y) ? y : -3; break; }
					// 绳那一列放得进(空、草藤、已经挂着的绳都行),身子两边过得去(不实心或平台)
					if (!RopeOk(c, y) || !BodyPass(c - 1, y) || !BodyPass(c + 1, y)) { g = -2; break; }
				}
				tried++;
				if (g == -3) slabs++;
				if (g < 0) continue;
				// 地面要是实地:下面 40 行里空格超过一半,就是另一块悬空的东西(下面那层岛、浮空平台),绳从那上面搭也上不来
				int air = 0;
				for (int y = g; y < g + 40 && y < Rows - 10; y++) if (!Solid(c, y)) air++;
				if (air > 20) continue;
				// 站脚:地面那格上面两格要空(人 3 格高,第三格在绳列里已经查过)
				if (!NotSolidDry(c - 1, g - 1) && !NotSolidDry(c + 1, g - 1)) continue;
				// 岛底多厚:从 b 往上数实心,直到上面连着 3 格不实心(岛面上方能站人)
				int s = -1, thick = 0;
				for (int y = b; y > b - MaxThick && y > 10; y--)
				{
					bool Open(int yy) => !Solid(c - 1, yy) && !Solid(c, yy) && !Solid(c + 1, yy);
					if (Open(y) && Open(y - 1) && Open(y - 2)) { s = y; break; }
					thick++;
				}
				if (s < 0) continue;
				// 岛面:s 是空的那一行(人站的脚行 = s,脚下 s+1 是实心)。绳要从地面上一格一直到 s
				int rope = (g - 1) - s + 1;
				// 已经挂着的绳(上次搭了一半)不用再搭:只按缺的算(哪种绳都算:绳/蛛丝绳/藤蔓绳/网绳/链条,Main.tileRope)
				int hung = 0;
				for (int y = s; y <= g - 1; y++) if (Main.tile[c, y].HasTile && Main.tileRope[Main.tile[c, y].TileType]) hung++;
				rope -= hung;
				// 站在高台/悬空一坨上:左右两边(各看 6/10/14 列外)都有地面比这低 12 行以上的,掉下绳就落到够不着绳底的地方(11-18 那次)。
				// 不拒绝(可能整个岛下都是这样,而且已经挂着绳的那列接着爬更省),打分加重;真掉下去了 Tick 里会走回绳底
				bool Lower(int side)
				{
					foreach (int o in new[] { 6, 10, 14 })
						if (GroundBelow(c + side * o, g - 12) > g + 12) return true;
					return false;
				}
				bool perched = Lower(-1) && Lower(1);
				float score = rope + 3f * thick + System.Math.Abs(c - px) / 4f + (perched ? 150f : 0f);
				if (score < bestScore)
				{
					bestScore = score;
					best = new Plan(c, g, b, s, thick, rope, x0, x1, "", 0, perched);
				}
			}
			if (best == null)
			{
				why = tried == 0 ? "no_island_bottom(岛底下面找不到空的列)"
					: "no_clear_column(岛底到地面没有一整列是空的:树、房子、水、场地/房子蓝图里受保护的平台挡着(场地平台不挖)" + (slabs > 0 ? $";{slabs} 列底下是悬空的薄板,站上去掉下来接不回绳" : "") + ")";
				return null;
			}
			// 绳:所有种类加起来(11-18 联机第四天 bug:以前只算最多的那一种,86 根绳 + 54 根蛛丝绳只算 86,报绳不够;
			// 搭的时候一种用完 RopeLadder 换下一种接着搭,见 CurRope)
			var (item, have) = RopeHave(p);
			return best with { RopeItem = item, RopeHave = have };
		}

		// 背包里各种绳加起来多少;item = 数量最多的那种(先用它)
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

		// 现在用哪种绳:上次用的那种还有就接着用,用完了换剩下最多的那种。都没了返回 ""
		static string CurRope(Player p)
		{
			foreach (int t in RopeItems)
				if (Lang.GetItemNameValue(t) == _ropeName && RopeCount(p, t) > 0) return _ropeName;
			int bestType = 0, bestN = 0;
			foreach (int t in RopeItems) { int n = RopeCount(p, t); if (n > bestN) { bestN = n; bestType = t; } }
			string name = bestType > 0 ? Lang.GetItemNameValue(bestType) : "";
			if (name != _ropeName && name.Length > 0) DiagLog.Write($"{Log} {(_ropeName.Length > 0 ? _ropeName + " 用完了," : "")}换 {name}(还有 {bestN})");
			_ropeName = name;
			return name;
		}
		static string _ropeName = "";

		public static bool Start(int? x, int? y, bool find, bool planOnly, out string why, out Plan plan)
		{
			why = ""; plan = null;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			var isl = find || x == null ? FindIsland(p) : FindIsland(p, x.Value, y ?? -1);
			if (isl == null) { why = "no_island(附近没找到云块/日盘块)"; return false; }
			plan = Choose(p, isl.Value.x0, isl.Value.x1, isl.Value.y, out why);
			if (plan == null) return false;
			if (planOnly) { _plan = plan; return true; }
			// 绳不够:岛底离地面在钩爪够得着的高度(站地上 + 钩爪射程)就改用钩爪挂着挖(HookDig)
			float hookPx = Nav.Game.NavSnapshot.ProfileOf(p).HookRangePx;
			_useHook = plan.RopeHave < plan.Rope && hookPx > 0f && (plan.Ground - 4 - (plan.Bottom + 1)) * 16f < hookPx - 24f;
			if (plan.RopeHave < plan.Rope && !_useHook) { why = $"rope_short(要 {plan.Rope} 根绳,背包只有 {plan.RopeHave};岛底离地 {plan.Ground - plan.Bottom} 格,钩爪 {hookPx / 16f:0} 格够不着)"; return false; }
			if (IsRunning) Stop("重新开始");
			_plan = plan; _t0 = Main.GameUpdateCount;
			_ropeExt = 0; _digFails = 0; _digIssued = false; _falls = 0; _fallTicks = 0;
			_ropeName = plan.RopeItem;
			Outcome = "running"; Reason = "";
			DiagLog.Write($"{Log} 开始:空岛 {plan.IslandX0}~{plan.IslandX1} 选第 {plan.Col} 列,地面 {plan.Ground} 行、岛底 {plan.Bottom} 行(厚 {plan.Thick})、岛面脚行 {plan.Surface},要 {plan.Rope} 根绳(各种绳一共有 {plan.RopeHave},先用{plan.RopeItem})"
				+ (plan.Perched ? ";注意:这一列脚下比两边地面高一大截,掉下绳会落到下面,会自己走回来接着爬" : ""));
			GoPhase(Ph.Walk);
			RecedingNav.Start(plan.Col, plan.Ground - 1, RecedingNav.Mode.Stand, resumable: true);
			return true;
		}

		static void GoPhase(Ph ph) { _ph = ph; _phT0 = Main.GameUpdateCount; }

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk || _ph == Ph.Top) RecedingNav.Stop();
			if (_ph == Ph.Rope || _ph == Ph.Shaft) RopeLadder.Stop();
			if (_ph == Ph.Shaft) ItemUseCoordinator.Stop();
			if (_ph == Ph.Hook) HookDig.Stop("上空岛停了");
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done; Outcome = outcome; Reason = reason;
			DiagLog.Write($"{Log} 结束 {outcome} {reason} 用时{(Main.GameUpdateCount - _t0) / 60}秒");
			EventBus.Emit("task_done", "{\"task\":\"sky_climb\",\"outcome\":\"" + outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\"}");
		}

		public static void Tick()
		{
			if (!IsRunning || _plan == null) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) { Stop("死了"); return; }
			uint inPh = Main.GameUpdateCount - _phT0;
			// 【掉下绳了:走回绳底接着爬】(11-18 联机第四天 bug:克爬到 207 行被鸟妖羽毛逼着冲刺,甩下绳落到 427 行(2960 列),
			// RopeLadder 解卡"寻路去 (2981,206) 靠近中"转了 50 秒,最后 agent 叫停、回家拿绳重来)。
			// 搭绳/挖井时人站在地上、又不在绳底那一格(偏开 2 列以上,或比地面行低):停掉手上的,寻路回绳底,
			// 走到了 RopeLadder 从脚下起,已经挂着的绳当"已经有了"爬上去接着搭(所有种类的绳都认)。最多 MaxFalls 次
			if ((_ph == Ph.Rope || _ph == Ph.Shaft) && inPh > 30 && FellOff(p))
			{
				if (++_fallTicks < 30) return;   // 落地站稳半秒再判,刚落地那几帧 RopeLadder 自己可能还抓得回去
				_fallTicks = 0;
				int fx0 = ActExecutor.OriginCx(p), fy0 = ActExecutor.OriginCy(p);
				if (RopeLadder.IsRunning) RopeLadder.Stop();
				if (_ph == Ph.Shaft) ItemUseCoordinator.Stop();
				if (++_falls > MaxFalls) { Finish("failed", $"掉下绳 {_falls} 次(最后落在 ({fx0},{fy0})),不爬了"); return; }
				DiagLog.Write($"{Log} 掉下绳了,落在 ({fx0},{fy0})(绳在第 {_plan.Col} 列,地面 {_plan.Ground} 行),寻路回绳底接着爬(第 {_falls} 次)");
				GoPhase(Ph.Walk);
				RecedingNav.Start(_plan.Col, _plan.Ground - 1, RecedingNav.Mode.Stand, resumable: true);
				return;
			}
			_fallTicks = 0;
			switch (_ph)
			{
				case Ph.Walk:
					if (inPh < 10 || RecedingNav.Active) return;
					int col = ActExecutor.OriginCx(p), feet = ActExecutor.OriginCy(p);
					if (System.Math.Abs(col - _plan.Col) > 1 || System.Math.Abs(feet - (_plan.Ground - 1)) > 2)
					{ Finish("failed", $"没走到第 {_plan.Col} 列地面(人在 ({col},{feet}),寻路 {RecedingNav.LastStop} {RecedingNav.LastDetail})"); return; }
					if (_useHook)
					{
						if (!HookDig.Start(_plan.Col, _plan.Bottom, _plan.Surface, out string hwhy)) { Finish("failed", "钩爪挖不了:" + hwhy); return; }
						GoPhase(Ph.Hook);
						return;
					}
					// 先只搭到岛底下面那一格(绳从人这一格开始往上,钉在选好的那一列),岛底留给挖井阶段挖 3 格宽。
					// 11-18:根数按人【实际站的那一行】算(寻路允许差 2 行),以前按 Ground-1 算,站高了绳顶就戳进岛底、站低了差几根
					// 绳那一列半路的平台(Choose 当成穿得过)要 RopeLadder 挖掉,挖的格数放宽
					int plats = 0;
					for (int y = _plan.Bottom + 1; y < feet; y++) if (Platform(_plan.Col, y)) plats++;
					if (!RopeLadder.Start(CurRope(p), System.Math.Max(1, feet - (_plan.Bottom + 1) + 1), out string why, col: _plan.Col, maxDigs: plats > 0 ? 8 + plats : -1))
					{ Finish("failed", "搭绳没开工:" + why); return; }
					GoPhase(Ph.Rope);
					return;
				case Ph.Rope:
					if (inPh < 10 || RopeLadder.IsRunning) return;
					int top = RopeLadder.TopWy;
					if (top < 0 || top > _plan.Bottom + 1)
					{
						// 11-18:这种绳用完了(86 根绳搭完,包里还有蛛丝绳),换下一种从绳顶接着搭,不算重试次数
						string had = _ropeName, next = CurRope(p);
						if (next.Length > 0 && next != had && top >= 0
							&& RopeLadder.Start(next, System.Math.Max(1, top - (_plan.Bottom + 1)), out _, startWy: top - 1, col: _plan.Col))
						{ DiagLog.Write($"{Log} 绳停在 {top} 行({had} 用完了),换 {next} 接着搭"); GoPhase(Ph.Rope); return; }
						// 半路被原版拒了一下(11-14 实测 251 行 rejected 一次,再搭就过去了):从现有绳顶接着搭,最多 3 次
						// (一根都没挂上时从人脚下那格重起,根数按脚下算;以前 top=-1 也照 top 算,只搭 1 根)
						int from = top >= 0 ? top : ActExecutor.OriginCy(p);
						if (_ropeExt++ < 3 && RopeLadder.Outcome == "blocked" && next.Length > 0
							&& RopeLadder.Start(next, System.Math.Max(1, from - (_plan.Bottom + 1) + 1), out _, startWy: top, col: _plan.Col))
						{ DiagLog.Write($"{Log} 绳停在 {top} 行({RopeLadder.Reason}),接着搭第 {_ropeExt} 次"); GoPhase(Ph.Rope); return; }
						Finish("failed", $"绳只搭到第 {top} 行(岛底 {_plan.Bottom}):{RopeLadder.Outcome} {RopeLadder.Reason}{(next.Length == 0 ? ";包里各种绳都用完了" : "")}"); return;
					}
					_ropeExt = 0; _digFails = 0; _digIssued = false;
					GoPhase(Ph.Shaft);
					return;
				case Ph.Shaft:
					ShaftTick(p);
					return;
				case Ph.Hook:
					if (inPh < 5 || HookDig.IsRunning) return;
					if (HookDig.Outcome == "done") Finish("done", "钩爪挖上了空岛:" + HookDig.Reason);
					else Finish("failed", "钩爪挖岛底没成:" + HookDig.Reason);
					return;
				case Ph.Top:
					if (inPh < 10 || RecedingNav.Active) return;
					int fy = ActExecutor.OriginCy(p), fx = ActExecutor.OriginCx(p);
					bool onTop = fy <= _plan.Surface + 3 && p.velocity.Y == 0f && !p.pulley;
					if (onTop) { Finish("done", $"上到空岛了 ({fx},{fy})"); return; }
					// 没站上去:换井另一边再试一次
					if (_topTries++ < 2)
					{
						var (sx2, sy2) = LandingSpot(_plan.Col, _plan.Surface, _landX < _plan.Col ? 1 : -1);
						_landX = sx2; _landY = sy2;
						DiagLog.Write($"{Log} 没站上岛面(人在 ({fx},{fy})),换 ({sx2},{sy2}) 再试");
						GoPhase(Ph.Top);
						RecedingNav.Start(sx2, sy2, RecedingNav.Mode.Stand);
						return;
					}
					Finish("failed", $"绳搭好了但没走上岛面(人在 ({fx},{fy}),岛面 {_plan.Surface};寻路 {RecedingNav.LastStop} {RecedingNav.LastDetail})");
					return;
			}
		}

		// 挖井:从岛底往上一行一行挖 (列-1, 列, 列+1),够不着了就把绳续进挖好的那几行、爬上去再挖。
		// 挖到岛面下一行(脚踩的那层)也挖开,绳续到岛面那一行,人爬到绳顶,再走上岛面
		static void ShaftTick(Player p)
		{
			if (ItemUseCoordinator.IsActive || RopeLadder.IsRunning || SettleAt.IsRunning) return;
			int c = _plan.Col;
			if (_digIssued)
			{
				_digIssued = false;
				if (NeedsDig(_digX, _digY)) { if (++_digFails > 8) { Finish("failed", $"挖不动 ({_digX},{_digY}) tile{Main.tile[_digX, _digY].TileType}"); return; } }
				else _digFails = 0;
			}
			// 最下面那一行还有要挖的
			int rowY = -1;
			for (int y = _plan.Bottom; y >= _plan.Surface - 2 && rowY < 0; y--)
				for (int x = c - 1; x <= c + 1; x++)
					if (NeedsDig(x, y)) { rowY = y; break; }
			int ropeTop = RopeTopAt(c, _plan.Bottom + 1);
			if (rowY < 0)
			{
				// 井挖通了:绳续到岛面那一行,爬到顶,再走上去
				if (ropeTop > _plan.Surface)
				{
					if (_ropeExt++ > 6) { Finish("failed", $"井挖通了但绳续不上去(绳顶 {ropeTop})"); return; }
					RopeLadder.Start(CurRope(p), ropeTop - _plan.Surface, out _, startWy: ropeTop - 1, col: c);
					return;
				}
				GoPhase(Ph.Top);
				// 站到井口旁边的实地上(Stand:真站上去才算到)。Near 会把"挂在绳上、离岛面差 3 行"当成到了(11-14 实测)
				var (sx, sy) = LandingSpot(c, _plan.Surface);
				_landX = sx; _landY = sy; _topTries = 0;
				RecedingNav.Start(sx, sy, RecedingNav.Mode.Stand);
				return;
			}
			int pick = ClearWay.PickSlot(p);
			if (pick < 0) { Finish("failed", "没有镐"); return; }
			for (int x = c - 1; x <= c + 1; x++)
			{
				if (!NeedsDig(x, rowY)) continue;
				if (!DigTable.MineableWith(x, rowY, p.inventory[pick].pick)) { Finish("failed", $"({x},{rowY}) 镐力不够(tile{Main.tile[x, rowY].TileType})"); return; }
				if (Reach.CanMineWith(p, x, rowY, p.inventory[pick]))
				{
					_digX = x; _digY = rowY; _digIssued = true;
					ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = rowY, Slot = pick, DurationTicks = 0, Strict = true });
					return;
				}
			}
			// 这一行够不着:绳续进下面已经挖好的那几行,爬上去(RopeLadder 搭完会爬到绳顶)
			int want = rowY + 1;   // 挖好的最高一行
			if (ropeTop > want)
			{
				if (_ropeExt++ > 40) { Finish("failed", "续绳次数太多"); return; }
				RopeLadder.Start(CurRope(p), ropeTop - want, out _, startWy: ropeTop - 1, col: c);
				return;
			}
			// 绳已经到了还是够不着:爬到绳顶(搭 1 根"已经有了"就会爬到顶)
			if (_ropeExt++ > 40) { Finish("failed", $"爬到绳顶也够不着 ({c},{rowY})"); return; }
			RopeLadder.Start(CurRope(p), 1, out _, startWy: ropeTop, col: c);
		}

		static int _landX, _landY, _topTries;

		// 掉下绳(11-18):站在地上(不挂绳、不挂钩、竖直速度 0),不在井里(比岛底低 4 行以上),
		// 而且不在绳底那一格(横着偏开 2 列以上,或者比地面行还低 2 行以上)
		const int MaxFalls = 3;
		static int _falls, _fallTicks;
		static bool FellOff(Player p)
		{
			if (p.pulley || p.velocity.Y != 0f || p.grappling[0] >= 0) return false;
			int col = Predicates.PillarCol(p), feet = ActExecutor.OriginCy(p);
			if (feet <= _plan.Bottom + 4) return false;
			return System.Math.Abs(col - _plan.Col) > 2 || feet > _plan.Ground - 1 + 2;
		}

		// 井口旁边能站的一格:离井 2~6 列,脚下实心、身子 3 格不实心,行在岛面上下 3 行内,近的优先
		static (int x, int y) LandingSpot(int c, int s, int side = 0)
		{
			for (int d = 2; d <= 6; d++)
				foreach (int x in side == 0 ? new[] { c - d, c + d } : new[] { c + side * d })
					for (int dy = 0; dy <= 3; dy++)
						foreach (int y in dy == 0 ? new[] { s } : new[] { s - dy, s + dy })
							if (Solid(x, y + 1) && !Solid(x, y) && !Solid(x, y - 1) && !Solid(x, y - 2)) return (x, y);
			return (c, s);
		}

		// 井里要挖的:左右两列实心的;中间那列除了绳和草藤都挖
		static bool NeedsDig(int x, int y)
		{
			if (!WorldGen.InWorld(x, y, 2)) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile) return false;
			if (x == _plan.Col) return !Main.tileRope[t.TileType] && !Main.tileCut[t.TileType];
			return Solid(x, y);
		}

		// 这一列从 from 行往上连着的绳,最高到哪一行
		static int RopeTopAt(int x, int from)
		{
			int y = from;
			while (y - 1 > 10 && Main.tile[x, y - 1].HasTile && Main.tileRope[Main.tile[x, y - 1].TileType]) y--;
			return Main.tile[x, y].HasTile && Main.tileRope[Main.tile[x, y].TileType] ? y : from + 1;
		}

		public static string PlanJson(Plan pl) => pl == null ? "null" :
			$"{{\"col\":{pl.Col},\"ground\":{pl.Ground},\"bottom\":{pl.Bottom},\"surface\":{pl.Surface},\"thick\":{pl.Thick},\"rope\":{pl.Rope},\"island\":[{pl.IslandX0},{pl.IslandX1}],\"rope_item\":\"{HttpServerSystem.JsonEscPublic(pl.RopeItem)}\",\"rope_have\":{pl.RopeHave},\"perched\":{(pl.Perched ? "true" : "false")},\"falls\":{_falls}}}";

		public static string StatusJson() =>
			"{\"ok\":true,\"running\":" + (IsRunning ? "true" : "false") + ",\"phase\":\"" + _ph + "\",\"outcome\":\"" + Outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason) + "\""
			+ ",\"plan\":" + PlanJson(_plan) + ",\"rope_placed\":" + RopeLadder.Placed + ",\"rope_top\":" + RopeLadder.TopWy + "}";
	}
}
