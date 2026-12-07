using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent;

namespace AiTerra
{
	// 【远路先坐晶塔】(11-11 主播:"我希望在远距离寻路中能正确使用晶塔,比如寻路到微光就走晶塔")。
	// 【11-16 统一远路规划】(联机第三天 bug 14,主播:"tb 工具应该接入魔镜和晶塔寻路,不能傻傻走回去;
	// 所有寻路都要考虑队友位置、魔镜、晶塔传送门")。以前只有 resumable 的(tb_nav)才比,/sky_climb、/guard、交易、补给、
	// 建造自己调的寻路都直接走,/tp_mate 完全没进规划。现在 RecedingNav.Start 的每一趟(PylonTravel/Recall 自己走去塔那段除外)开头都比一比,
	// 候选路线逐个算成本(格数),取最短:
	//   1. 直接走 = 人到目标的直线格数
	//   2. 魔镜回城 = 家到目标 + MirrorOverheadTiles(举镜子 90 帧 + 落地)
	//   3. 坐晶塔 = 人到最近能用的塔 + 目标最近的能用的塔到目标 + PylonOverheadTiles(原版不许身边有怪)
	//   4. 传到队友身边 = 队友到目标 + MateOverheadTiles(联机、同队、无条件队内传送或有虫洞药水;队友残血/在打 boss 不传)
	// 目标在 MinTiles 格以外、最短的那条不到直接走的 Ratio 倍才换。传过去以后照原参数接着寻路(从新位置还能再比,同一种不重复用)。
	// 换路期间 RecedingNav.Active 照样是 true、RequestedWx/Wy 报原目标,调用方(守护、交易、爬天)不会当成寻路结束;
	// RecedingNav.Stop() 连这一段一起停。坐不成(走不到塔、原版拒绝)就从人现在的位置直接寻路,不报失败
	public static class PylonRoute
	{
		const float MinTiles = 250f, Ratio = 0.7f, PylonOverheadTiles = 40f;
		const float UndergroundRows = 20f;
		// 【估路程按路况算】(11-28 G3,11-27 直播克去附魔剑冢 (4876,384)):克在家门口(地表、会飞),传到队友算的是"鱼到剑冢的直线 542 格",
		// 可鱼在丛林地下 (5336,650)/(5229,722),丛林晶塔也在地下 (5344,660);传过去以后在地下挖着走,两次都比从家沿地表飞过去慢得多,
		// 克只好关掉 mate/pylon 骑猪鲨飞过去。以前每条候选只算直线格数(只有"人自己在地下时直接走 ×1.6"),瞬移那头在地下的路况没算。
		// 现在每一段(人→目标、家→目标、队友→目标、人→塔、塔→目标)都换成"等效地表走路格",见 LegCost:
		//   两头都在地表:直线 × SurfaceMul(会飞的快:扫帚类坐骑 BroomSurfaceMul、翅膀 WingSurfaceMul、只能走 1)
		//   有一头在地下(比那一列地面线低 UndergroundRows 行以上):min(先爬到地表再横着走 = 横向×SurfaceMul + 两头深度×地下系数,
		//                                                          直接在地下走 = 直线×地下系数)
		// 地下系数用走廊的 NavRunner.UndergroundFactor(默认 2.5,/nav_caps {"underground":x} 能调),和走廊估代价一个口径
		public static float BroomSurfaceMul = 0.5f, WingSurfaceMul = 0.65f;
		// 魔镜回城(11-15 主播:"从地图左侧往右侧走,加入魔镜回城来缩短路程,跟晶塔一个道理")。
		const float MirrorOverheadTiles = 30f;
		const float MateOverheadTiles = 10f;
		const uint MateSettleTicks = 180;
		public static bool MirrorEnabled = true;
		public static bool MateEnabled = true;
		static bool _viaMirror, _viaMate;
		static (int x, int y) _mirroredFor = (-1, -1), _matedFor = (-1, -1);
		static uint _mirroredAt, _matedAt;
		static Vector2 _mateFrom;
		public static bool Enabled = true;

		static bool _running, _bypass;
		static int _gx, _gy, _rangeBoost;
		static RecedingNav.Mode _mode;
		static bool _ignoreWater, _noMine, _noBuild, _corridor, _noPlace, _resumable;
		public static bool IsRunning => _running;
		public static int GoalX => _gx;
		public static int GoalY => _gy;
		public static string Last = "";

		// 自己去塔/举镜子那一段的寻路:不拦、也不当成新目标
		public static bool InternalLeg => PylonTravel.IsRunning || Recall.IsRunning;

		// RecedingNav.Start 开头调。true = 这趟改成先瞬移,Start 不要再往下走
		public static bool Intercept(int gx, int gy, RecedingNav.Mode mode, int rangeBoost, bool ignoreWater, bool noMine, bool noBuild, bool corridor, bool noPlace, bool resumable = true)
		{
			if (_bypass || !Enabled) return false;
			if (_running && _gx == gx && _gy == gy) return true;   // 同一个目标每帧又调了一次
			if (_running) Stop("换了目标");
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) return false;
			Vector2 goal = new(gx * 16f + 8f, gy * 16f + 8f);
			float directRaw = Pylons.TilesBetween(p.Center, goal);
			if (directRaw < MinTiles) return false;
			_groundCache.Clear();
			float surfMul = SurfaceMul(p);
			float Leg(Vector2 a, Vector2 b) => LegCost(a, b, surfMul);
			float direct = Leg(p.Center, goal);

			// ---- 各候选的成本 ----
			float viaHome = float.MaxValue, viaPylon = float.MaxValue, viaMate = float.MaxValue;
			string mirrorWhy = "", pylonWhy = "", mateWhy = "";
			// 11-24 克文第 6 条:第三次世吞,/nav_recede 去 650 格外的平台,寻路选了"先回城";家离战场更远,腐化区没人,世吞钻走了。
			// boss 在场时:不回城、不坐塔(都会把战斗带走/离开 boss 的地形);传到队友身边照常
			bool bossUp = DamageMeter.AnyBoss();
			if (!MirrorEnabled) mirrorWhy = "关了";
			else if (bossUp) mirrorWhy = "boss 在场,不回城";
			else if (_mirroredFor == (gx, gy) && Main.GameUpdateCount - _mirroredAt <= 3600) mirrorWhy = "这个目标刚回过城";
			else if (!Recall.HasMirror(p)) mirrorWhy = "没魔镜";
			else if (Recall.IsRunning) mirrorWhy = "正在回城";
			else viaHome = Leg(Recall.HomeWorld(p), goal) + MirrorOverheadTiles;

			TeleportPylonInfo? from = null, to = null;
			if (bossUp) pylonWhy = "boss 在场,不坐塔";
			else if (Pylons.All.Count < 2) pylonWhy = "塔不到两座";
			else if (Pylons.AnyDanger()) pylonWhy = "身边有怪";
			// 11-20 长距离寻路分析 ③:以前把"为什么不能用"丢了,日志里只看到这一句,查不出是 NPC 不够还是别的
			else if (Pylons.Nearest(goal) is not { } t) pylonWhy = "目标附近没有塔";
			else if (!Pylons.Usable(t, out string tWhy)) pylonWhy = $"目标附近的塔不能用({tWhy})";
			else if (Pylons.NearestUsable(p.Center, t) is not { } f || !Pylons.Usable(f, out _)) pylonWhy = "身边没有能用的塔";
			else if (f.Equals(t)) pylonWhy = "两头是同一座塔";
			else { from = f; to = t; viaPylon = Leg(p.Center, Pylons.World(f)) + Leg(Pylons.World(t), goal) + PylonOverheadTiles; }

			Player mate = MateEnabled ? BestMate(p, goal, gx, gy, surfMul, out mateWhy) : null;
			if (!MateEnabled) mateWhy = "关了";
			if (mate != null) viaMate = Leg(mate.Center, goal) + MateOverheadTiles;

			// 【先回城再坐塔】(11-19 联机第五天 二·补5 E,主播:"你直接回城啊"):重铸任务从神圣洞穴 (2240,764) 去丛林里的哥布林 (5030,638),
			// 以前只比"走到身边最近的塔再坐"(要先走 1000 格到家里的森林晶塔,算出 1066)和"回城后走过去"(1865),
			// 选了坐塔,结果人从洞里一路走回家。回城 + 从家门口的塔坐过去只要 30+几格+104。
			// 回城以后 Restart 不 bypass,从家出发会再比一次,自然选坐塔(_mirroredFor 挡住了再回城)
			float viaHomePylon = float.MaxValue;
			if (viaHome != float.MaxValue && Pylons.All.Count >= 2 && Pylons.Nearest(goal) is { } tg && Pylons.Usable(tg, out _)
				&& Pylons.NearestUsable(Recall.HomeWorld(p), tg) is { } hf && Pylons.Usable(hf, out _) && !hf.Equals(tg))
				viaHomePylon = MirrorOverheadTiles + Leg(Recall.HomeWorld(p), Pylons.World(hf)) + Leg(Pylons.World(tg), goal) + PylonOverheadTiles;

			float best = System.Math.Min(System.Math.Min(viaHome, viaHomePylon), System.Math.Min(viaPylon, viaMate));
			string Fmt(float v) => v == float.MaxValue ? "-" : v.ToString("0");
			// 【人在地下,直接走按慢算】(11-20 长距离寻路分析 ③b:鱼 #967 从 (3692,764) 去 (1700,800),直线 1993、回城 1566,比值 0.79 没过 0.7,
			// 选了直接走,96 秒只往西挪了 110 格)。走廊在地表以下的粗格贵 2.5 倍(NavRunner.UndergroundFactor),这里比的却是直线格数。
			// 11-28 起这件事并进 LegCost:人在地下时直接走按"先上地表再走/在地下走"里快的那个算(以前固定 ×1.6)
			// 表里的数都是等效地表走路格(见 LegCost),直接走后面括号里是直线格数
			int depthHere = DepthRows(p.Center);
			string table = $"直接走 {direct:0}(直线 {directRaw:0} 格{(depthHere > 0 ? $",人在地下 {depthHere} 行" : "")}{(surfMul < 1f ? $",会飞 地表×{surfMul:0.##}" : "")}),回城 {Fmt(viaHome)}{(mirrorWhy.Length > 0 ? "(" + mirrorWhy + ")" : "")},回城再坐塔 {Fmt(viaHomePylon)},"
				+ $"坐塔 {Fmt(viaPylon)}{(pylonWhy.Length > 0 ? "(" + pylonWhy + ")" : "")}{(to is { } tp0 && DepthRows(Pylons.World(tp0)) is int td && td > 0 ? $"(那头的塔在地下 {td} 行)" : "")},"
				+ $"传到队友 {Fmt(viaMate)}{(mateWhy.Length > 0 ? "(" + mateWhy + ")" : "")}{(mate != null && DepthRows(mate.Center) is int md && md > 0 ? $"({mate.name} 在地下 {md} 行)" : "")}";
			if (best == float.MaxValue || best > direct * Ratio)
			{
				DiagLog.Write($"[pylon-route] 直接走 目标({gx},{gy}):{table}");
				return false;
			}

			void Remember()
			{
				_running = true;
				_gx = gx; _gy = gy; _mode = mode; _rangeBoost = rangeBoost;
				_ignoreWater = ignoreWater; _noMine = noMine; _noBuild = noBuild; _corridor = corridor; _noPlace = noPlace; _resumable = resumable;
			}

			// 队友最近:立刻传(原版 UnityTeleport,联机下服务器回包后位置才变,Tick 里等落地再接着走)
			if (best == viaMate && mate != null)
			{
				string r = TeleportToMate.Go(p, mate.name, out bool ok);
				if (ok)
				{
					Remember();
					_viaMate = true; _matedFor = (gx, gy); _matedAt = Main.GameUpdateCount; _mateFrom = p.Center;
					Last = $"传到队友 {mate.name}";
					DiagLog.Write($"[pylon-route] 传到队友 {mate.name} 目标({gx},{gy}):{table}");
					return true;
				}
				DiagLog.Write($"[pylon-route] 想传到队友但传不了:{r}");
				viaMate = float.MaxValue;
				best = System.Math.Min(System.Math.Min(viaHome, viaHomePylon), viaPylon);
				if (best == float.MaxValue || best > direct * Ratio) return false;
			}
			if (best == viaHome || best == viaHomePylon)
			{
				if (Recall.Start(3, out string rwhy, halt: false))
				{
					Remember();
					_viaMirror = true; _mirroredFor = (gx, gy); _mirroredAt = Main.GameUpdateCount;
					Last = best == viaHomePylon ? "魔镜回城,再从家坐塔" : "魔镜回城";
					DiagLog.Write($"[pylon-route] {Last} 目标({gx},{gy}):{table}");
					return true;
				}
				DiagLog.Write($"[pylon-route] 想回城但回不了:{rwhy}");
				if (viaPylon == float.MaxValue || viaPylon > direct * Ratio) return false;
			}
			// 用 PylonTravel 坐到"离目标最近的塔":给它目标坐标,它自己挑那座塔
			if (!PylonTravel.Start(null, gx, gy, out string why))
			{
				DiagLog.Write($"[pylon-route] 想坐塔但坐不了:{why},直接走");
				return false;
			}
			Remember();
			Last = $"{Pylons.Name(from.Value.TypeOfPylon)}→{Pylons.Name(to.Value.TypeOfPylon)}";
			DiagLog.Write($"[pylon-route] 坐塔 {Last} 目标({gx},{gy}):{table}");
			return true;
		}

		// 能传过去的队友里到目标最省事的(11-28 起按 LegCost 比,不按直线:在地下的队友直线近也不一定快)。传不了/不该传的写原因
		static Player BestMate(Player p, Vector2 goal, int gx, int gy, float surfMul, out string why)
		{
			why = "";
			if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient) { why = "单人"; return null; }
			if (p.team == 0) { why = "没组队"; return null; }
			if (!ImproveBags.NoConditionTP() && !p.HasUnityPotion()) { why = "没虫洞药水"; return null; }
			if (_matedFor == (gx, gy) && Main.GameUpdateCount - _matedAt <= 3600) { why = "这个目标刚传过"; return null; }
			Player best = null;
			float bestD = float.MaxValue;
			foreach (var o in Main.player)
			{
				if (o == null || !o.active || o.dead || o.whoAmI == p.whoAmI || o.team != p.team) continue;
				// 队友残血、身边有 boss(蜂王出丛林会狂暴、传进去团灭,bug 15):不往那传
				if (o.statLife < o.statLifeMax2 * 0.4f) { why = $"{o.name} 残血"; continue; }
				if (Main.npc.Any(n => n.active && n.boss && Vector2.Distance(n.Center, o.Center) < 120 * 16)) { why = $"{o.name} 身边有 boss"; continue; }
				if (o.lavaWet || o.shimmerWet) { why = $"{o.name} 在岩浆/微光里"; continue; }
				float d = LegCost(o.Center, goal, surfMul);
				if (d < bestD) { bestD = d; best = o; }
			}
			if (best == null && why.Length == 0) why = "没有队友";
			return best;
		}

		// ---- 路况估算(11-28 G3)----
		// 【给别处用的估价】(11-28 G3 二次:/nav_recede 回包的 pylon_hint,Pylons.Hint)。和 Intercept 同一套等效格。
		// 一次估价开头调 BeginEstimate(清地面线缓存,地形可能变过),再按段调 EstimateLeg
		public static float BeginEstimate(Player p) { _groundCache.Clear(); return SurfaceMul(p); }
		public static float EstimateLeg(Vector2 a, Vector2 b, float surfMul) => LegCost(a, b, surfMul);
		public static int DepthOf(Vector2 world) => DepthRows(world);

		// 地表段乘的系数:身上有扫帚类坐骑且开了 /broom_mode(无限飞、横速 8~13)最快,有翅膀次之,只能走按 1
		static float SurfaceMul(Player p)
		{
			if (global::AiTerra.Nav.Game.NavSnapshot.BroomOf(p) >= 0) return BroomSurfaceMul;
			if (global::AiTerra.Nav.Game.NavSnapshot.UseWings && p.wingTimeMax > 0) return WingSurfaceMul;
			return 1f;
		}

		// a→b 这一段的等效地表走路格。说明见类开头 BroomSurfaceMul 那段
		static float LegCost(Vector2 a, Vector2 b, float surfMul)
		{
			float dist = Pylons.TilesBetween(a, b);
			int da = DepthRows(a), db = DepthRows(b);
			if (da == 0 && db == 0) return dist * surfMul;
			float uf = System.Math.Max(1f, global::AiTerra.Nav.Game.NavRunner.UndergroundFactor);
			float dx = System.Math.Abs(a.X - b.X) / 16f;
			float viaSurface = dx * surfMul + (da + db) * uf;
			float tunnel = dist * uf;
			return System.Math.Min(viaSurface, tunnel);
		}

		// 这一点比所在那一列的地面线低多少行;不到 UndergroundRows 行算在地表(0)
		static int DepthRows(Vector2 world)
		{
			int col = (int)(world.X / 16f), row = (int)(world.Y / 16f);
			int d = row - GroundRowAt(col);
			return d > UndergroundRows ? d : 0;
		}

		// 一列的地面行:人工地表线优先;否则左右各隔 6 列共取 3 列,从上往下找第一块实心(和走廊老做法 CorridorField.GroundRows 一样:
		// 生命树木头/树叶、平台不算地面;下面 40 行内又有 15 行以上的空就是浮空的,接着往下找),3 列里取最高的(避开一列深坑)。
		// 联机没同步的格跳过;3 列都找不到用原版固定地表行(这个世界是 529,偏低,只会把地下算浅)。
		// 不用 AutoSurface v2:它一列要采 300 列宽的整片,主线程开销太大(这里每趟寻路开头算 4~6 个点)
		static readonly System.Collections.Generic.Dictionary<int, int> _groundCache = new();
		static int GroundRowAt(int col)
		{
			if (_groundCache.TryGetValue(col, out int cached)) return cached;
			int best = int.MaxValue;
			if (global::AiTerra.Nav.Game.ManualSurface.TryRow(col, out int manual)) best = manual;
			else
			{
				int top = System.Math.Max(5, (int)(Main.worldSurface * 0.15));
				int bottom = System.Math.Min(Main.maxTilesY - 2, (int)Main.rockLayer + 60);
				bool mp = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient;
				foreach (int x in new[] { col - 6, col, col + 6 })
				{
					if (x < 1 || x >= Main.maxTilesX - 1) continue;
					for (int y = top; y < bottom; y++)
					{
						if (mp && !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y))) continue;
						if (!GroundTile(Main.tile[x, y])) continue;
						int air = 0, gap = 0;
						for (int k = 1; k <= 40 && y + k < bottom; k++)
						{
							if (mp && !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y + k))) break;
							if (GroundTile(Main.tile[x, y + k])) { gap = System.Math.Max(gap, air); air = 0; }
							else air++;
						}
						if (System.Math.Max(gap, air) >= 15) continue;
						if (y < best) best = y;
						break;
					}
				}
			}
			if (best == int.MaxValue) best = (int)Main.worldSurface;
			_groundCache[col] = best;
			return best;
		}

		static bool GroundTile(Tile t)
		{
			if (!t.HasTile || t.IsActuated || !Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) return false;
			return t.TileType is not (Terraria.ID.TileID.LivingWood or Terraria.ID.TileID.LeafBlock or Terraria.ID.TileID.LivingMahogany or Terraria.ID.TileID.LivingMahoganyLeaves);
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!_running) return;
			_running = false;
			if (_viaMirror) { _viaMirror = false; Recall.Stop(why); }
			else if (_viaMate) _viaMate = false;
			else PylonTravel.Stop(why);
			DiagLog.Write($"[pylon-route] 停:{why}");
		}

		// 每帧(PylonTravel.Tick 之后)
		public static void Tick()
		{
			if (!_running || PylonTravel.IsRunning || Recall.IsRunning) return;
			if (_viaMate)
			{
				var p = Main.LocalPlayer;
				bool moved = p != null && Vector2.Distance(p.Center, _mateFrom) > 30 * 16;
				if (!moved && Main.GameUpdateCount - _matedAt < MateSettleTicks) return;
				_running = false; _viaMate = false;
				DiagLog.Write(moved ? $"[pylon-route] 传到队友身边了,接着走到({_gx},{_gy})" : $"[pylon-route] 传送 {MateSettleTicks} 帧没动,从这里直接走到({_gx},{_gy})");
				Restart(false);
				return;
			}
			_running = false;
			if (_viaMirror)
			{
				_viaMirror = false;
				DiagLog.Write(Recall.Outcome == "done" ? $"[pylon-route] 回城了,从家接着走到({_gx},{_gy})" : $"[pylon-route] 回城没成({Recall.Reason}),从这里直接走到({_gx},{_gy})");
				// 不 bypass:从家出发这趟还可以再比坐塔(_mirroredFor 挡住了再回城)
				Restart(false);
				return;
			}
			bool ok = PylonTravel.Outcome == "done";
			DiagLog.Write(ok ? $"[pylon-route] 坐塔到了({PylonTravel.Last}),接着走到({_gx},{_gy})"
				: $"[pylon-route] 坐塔没成({PylonTravel.Reason}),从这里直接走到({_gx},{_gy})");
			Restart(true);
		}

		static void Restart(bool bypass)
		{
			_bypass = bypass;
			try { RecedingNav.Start(_gx, _gy, _mode, _rangeBoost, resumable: _resumable, ignoreWater: _ignoreWater, noMine: _noMine, noBuild: _noBuild, corridor: _corridor, noPlace: _noPlace); }
			finally { _bypass = false; }
		}
	}
}
