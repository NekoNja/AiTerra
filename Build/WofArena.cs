using System.Collections.Generic;
using Terraria;
using Microsoft.Xna.Framework;
using Terraria.ID;

namespace AiTerra
{
	// 肉山平台(11-17 主播):替换掉原来"桥头盖房 → 买雷管 → 捅向导"那一套。
	//
	//   一条长支线:从地狱直通车井底往两边沿同一行铺石平台,东头短(召唤站),西头长(边跑边打)。
	//   只用石平台(主播:岩浆史莱姆会烧掉木平台;平台也让它们死后留下的岩浆漏下去)。不用雷管,正常打。
	//   平台那一行 = 直通车停的那一行下面一行(LavaLake.StopRow + 1),所以直通车滑下来正好落在平台上。
	//
	// 建法:直通车(Hellevator,不改记下的那口井)下到井底 → 井底台子已经是石平台 →
	//   一段一段交给 BridgeBuilder(它边走边铺、挖头顶三行、站在 row-1 那一行)→ 先东后西 → 记兴趣点"肉山平台"。
	// 不记进度:每次都看地图上哪一格还空着,停了重开就接着铺。
	// 肉山从离世界中心远的那一侧出来,往中心推:平台在世界中心东边,召唤站放东头,人往西跑(反过来也一样,按列算)
	public static class WofArena
	{
		public const string PoiName = "肉山平台";
		const string PoiKind = "wofarena";
		public const int Item = ItemID.StonePlatform;
		const int SegMax = 100;           // 一段最多铺这么多格(BridgeBuilder 两分钟超时)
		const int MaxFailsPerCell = 3;
		// 11-17 联机第四场:900 格 107 秒就跑到头,肉山还剩一半。默认铺满整个湖:东边召唤、往西跑(按井的列量,由 LavaLake 边界截住)
		public const int DefaultWest = 900, DefaultEast = 8;

		enum Ph { Idle, Craft, Descend, Lay, Runway, Walk, Done }
		static Ph _ph = Ph.Idle;
		static bool _goOnly;              // /wof_arena go:只下去、走到召唤站,不铺
		static int _col, _row, _x0, _x1;  // 井那一列、平台行、两头
		static int _frames, _walkTarget, _navTries;
		static int _segStart = int.MinValue;
		static readonly Dictionary<int, int> _fails = new();
		static int _descends, _threatLog, _pauseSince, _lineNavs;
		static bool Pause() => true;
		static bool _recedeOwned;
		const int MaxDescends = 3;
		const int ThreatCells = 35;          // 这么近有敌怪就停手
		const float ThreatLife = 0.6f;       // 血低于这么多也停手(等回血/喝药)

		// 铺平台要停手打怪吗:视野内有敌怪(看得见的),或者血低
		static bool Threatened(Player p, out string why)
		{
			why = "";
			// 连着停手太久(怪在打不着的地方飘)就先接着铺 10 秒
			if (_frames - _pauseSince > 60 * 20) { if (_frames - _pauseSince > 60 * 30) _pauseSince = _frames; return false; }
			if (p.statLife < p.statLifeMax2 * ThreatLife) { why = $"血{p.statLife}/{p.statLifeMax2}"; return Pause(); }
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.friendly || n.townNPC || n.lifeMax <= 5 || n.dontTakeDamage) continue;
				if (System.Math.Abs(n.Center.X - p.Center.X) > ThreatCells * 16 || System.Math.Abs(n.Center.Y - p.Center.Y) > ThreatCells * 16) continue;
				if (!Collision.CanHitLine(p.position, p.width, p.height, n.position, n.width, n.height)) continue;
				why = $"{Lang.GetNPCNameValue(n.type)} {(int)(Vector2.Distance(n.Center, p.Center) / 16)}格";
				return Pause();
			}
			_pauseSince = _frames;
			return false;
		}
		public static string Outcome = "idle", Reason = "";
		public static bool IsRunning => _ph is Ph.Craft or Ph.Descend or Ph.Lay or Ph.Runway or Ph.Walk;
		static int _need, _craftNav;
		static bool _shore;
		static bool _tunnel;
		// 【颠倒世界岸上的跑道】(11-30 天顶实测:肉山从海那头出来往世界中心推,人沿平台往岸上退,退到岸边平台就到头了,被追上吞掉)。
		// 平台铺完后把岸上这一段按平台那一行平整(Excavate:这一行以上的实心挖掉、树砍掉、人造的不动),挖完回 Lay 把这一行的缺口铺上平台
		const int LandRunway = 250;
		static int _landDir;
		static bool _runwayDone;
		static bool StartRunway(Player p)
		{
			_runwayDone = true;
			int a = _col, b = _col + _landDir * LandRunway;
			if (!Excavate.Start(System.Math.Min(a, b), System.Math.Max(a, b), _row, 8, 4, 70, _row, true, true, false, true, out string why))
			{ DiagLog.Write($"[wof-arena] 岸上跑道平整不了:{why}"); return false; }
			_ph = Ph.Runway;
			DiagLog.Write($"[wof-arena] 平台铺完,平整岸上跑道 {System.Math.Min(a, b)}~{System.Math.Max(a, b)} 平到第 {_row} 行");
			Chatter.Say($"[肉山平台] 平整岸上跑道 {LandRunway} 格", 120, 255, 120);
			return true;
		}
		// 【平台上的碎块】(11-30 天顶测试档 (1899~1900,1658~1659)):FTW 挖灰烬时周围的灰烬掉成灰烬球(WorldGen.cs:58514),
		// 落到平台上又变回灰烬块,一格高就把人垫高一行(off_row / 人不在平台行上)。垫在脚下、挡在身前身子那三行的实心格挖掉
		static bool DeckDebris(Player p, int dir)
		{
			if (p.velocity.Y != 0f) return false;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			if (cx < _x0 - 2 || cx > _x1 + 2 || cy < _row - 4 || cy > _row - 1) return false;
			var (bl, br) = Predicates.BodyCols(p);
			if (cy < _row - 1)
				for (int x = bl; x <= br; x++)
					for (int y = cy + 1; y <= _row - 1; y++)
						if (Predicates.IsWall(x, y) && ClearWay.Dig(p, x, y, "平台上垫脚的碎块")) return true;
			int col = dir > 0 ? br + 1 : bl - 1;
			if (!Predicates.IsGround(col, _row)) return false;   // 前面是还没铺的缺口,不归这里
			for (int y = _row - 3; y <= _row - 1; y++)
				if (Predicates.IsWall(col, y) && ClearWay.Dig(p, col, y, "平台上挡路的碎块")) return true;
			return false;
		}
		// 人在平台行上,朝 sx 那一段,把中间平台上面三行里的实心格挖掉(MineCoordinator 横着推,身子三行边走边挖)
		static bool StartTunnel(Player p, int sx)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			if (cy != _row - 1) return false;
			int dir = sx < cx ? -1 : 1, end = sx - dir;
			var cells = new List<(int wx, int wy)>();
			for (int x = cx; dir > 0 ? x <= end : x >= end; x += dir)
				for (int y = _row - 3; y <= _row - 1; y++)
					if (Predicates.IsSolid(x, y)) cells.Add((x, y));
			if (cells.Count == 0) return false;
			MineCoordinator.Start(new MineRequest
			{
				Dir = dir > 0 ? MineDir.Right : MineDir.Left, StartWx = cx, StartWy = _row - 1, TargetWx = end, TargetWy = _row - 1,
				MineTiles = cells, Extra = cells,
			});
			_tunnel = true;
			DiagLog.Write($"[wof-arena] 平台上面挡着({cells.Count}格实心,{cx}→{end}),先挖通道");
			return true;
		}          // 颠倒世界:平台从岸边铺出去,人走过去(不坐直通车)
		static int _summonDir = 1;

		// 召唤站在哪头:离世界中心远的那头(+1 东 -1 西)。原版 SpawnWOF(NPC.cs:90942)按娃娃在中心哪边定肉山往哪推,
		// 从离中心远的那边出来;人从召唤站往中心跑
		public static int SummonDir(int x0, int x1) => (x0 + x1) / 2 >= Main.maxTilesX / 2 ? 1 : -1;

		// 【颠倒世界找岸边】(11-30 天顶测试档:出生点 (3200,1656) 那片灰烬地两边各一片岩浆海,西边 2495 列以西湖面 1673~1678,
		// 下面到世界底全是岩浆)。从人(或给的列)往两边找:先找到 LavaLake 认得的湖面,往岸上退,第一列顶面不比平台行低的就是岸
		const int ShoreScan = 1600;
		const int SummonGap = 12;   // 对岸往海里斜着伸,缺口太靠岸娃娃会落在坡上(11-30 测试档 1895~1900 下面是西岸的坡)
		// 往海那边 limit 列内的对岸(平台那一行碰到实心、往后连着 40 列都是地)。海里十几格宽的小岛不算。没有 -1
		static int FarShore(int col, int row, int seaDir, int limit)
		{
			for (int k = 1; k <= limit; k++)
			{
				int x = col + seaDir * k;
				if (!Predicates.InBounds(x, row)) return -1;
				if (!Predicates.IsSolid(x, row)) continue;
				bool land = true;
				for (int j = 0; j < 40 && land; j += 2)
				{
					int lx = x + seaDir * j;
					bool any = false;
					for (int y = row - 3; y <= row + 3; y++) if (Predicates.IsSolid(lx, y)) { any = true; break; }
					land = any;
				}
				if (land) return x;
			}
			return -1;
		}
		static bool Thick(int x, int top, int landDir)
		{
			for (int k = 0; k <= 3; k++)
			{
				int cx = x + landDir * k;
				int t = -1;
				for (int y = top - 3; y <= top + 3; y++) if (Predicates.IsSolid(cx, y)) { t = y; break; }
				if (t < 0) return false;
				for (int y = t; y < t + 4; y++) if (!Predicates.IsSolid(cx, y)) return false;
			}
			return true;
		}
		static bool FindShore(Player p, int nearCol, out int col, out int row, out int seaDir, out string why)
		{
			col = row = -1; seaDir = 0; why = "";
			int from = nearCol >= 0 ? nearCol : ActExecutor.OriginCx(p);
			int best = int.MaxValue;
			string fail = "";
			foreach (int dir in new[] { -1, 1 })
			{
				int sea = -1;
				for (int k = 0; k <= ShoreScan; k += 4)
				{
					int x = from + dir * k;
					if (x < 30 || x > Main.maxTilesX - 30) break;
					if (LavaLake.Surface(x, Main.UnderworldLayer - 40) >= 0) { sea = x + dir * 10; break; }
				}
				if (sea < 0) { fail += $"{(dir < 0 ? "西" : "东")}边 {ShoreScan} 列内没有岩浆湖;"; continue; }
				int stop = LavaLake.StopRow(sea, Main.UnderworldLayer - 40);
				if (stop < 0) { fail += $"{sea} 列湖面量不出来;"; continue; }
				int want = stop + 1;
				for (int x = sea; System.Math.Abs(x - sea) <= 300; x -= dir)
				{
					int top = -1;
					for (int y = want - 20; y <= want; y++) if (Predicates.IsSolid(x, y)) { top = y; break; }
					if (top < 0) continue;
					// 顶面上面要站得下人(三格空)
					if (Predicates.IsSolid(x, top - 1) || Predicates.IsSolid(x, top - 2) || Predicates.IsSolid(x, top - 3)) { top = -1; }
					// 要是真的岸:下面连着 4 行实心、往岸上再 3 列也是地(11-30 测试档 2480 列是海边悬着的两格灰烬,平台接上去和岸之间空了 10 列)
					if (top >= 0 && !Thick(x, top, -dir)) top = -1;
					if (top < 0) continue;
					int d = System.Math.Abs(x - from);
					if (d < best) { best = d; col = x; row = top; seaDir = dir; }
					break;
				}
			}
			if (col < 0) { why = "颠倒世界没找到岩浆海岸边:" + fail; return false; }
			DiagLog.Write($"[wof-arena] 颠倒世界岸边({col},{row}) 海在{(seaDir < 0 ? "西" : "东")}边");
			return true;
		}

		// 最近的熔炉(普通熔炉、狱火熔炉、精金/钛金熔炉都能合灰砖)
		static bool FindFurnace(Player p, out int fx, out int fy)
		{
			fx = fy = -1;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p), best = int.MaxValue;
			for (int x = cx - 120; x <= cx + 120; x++)
				for (int y = cy - 60; y <= cy + 60; y++)
				{
					if (!Predicates.InBounds(x, y)) continue;
					var t = Main.tile[x, y];
					if (!t.HasTile || t.TileType is not (TileID.Furnaces or TileID.Hellforge or TileID.AdamantiteForge)) continue;
					int d = System.Math.Abs(x - cx) + System.Math.Abs(y - cy);
					if (d < best) { best = d; fx = x; fy = y; }
				}
			return fx >= 0;
		}

		// ===== 兴趣点:X=井那一列,Y=平台行,note 里存两头 "x0..x1" =====
		public static PoiPoint Saved() => Poi.Find(PoiName);
		public static bool Extent(out int col, out int row, out int x0, out int x1)
		{
			col = row = x0 = x1 = -1;
			var s = Saved();
			if (s == null) return false;
			col = s.X; row = s.Y;
			var m = System.Text.RegularExpressions.Regex.Match(s.Note ?? "", @"(\d+)\.\.(\d+)");
			if (m.Success) { x0 = int.Parse(m.Groups[1].Value); x1 = int.Parse(m.Groups[2].Value); }
			else
			{
				// 11-25 克 2:note 不写 x0..x1 以前直接用 col-900..col+8,平台接长/换位置就对不上。先按平台那一行实际扫两头,扫不出再用默认
				var (a, b) = ScanRun(col, row);
				if (b - a >= MinLiveRun) { x0 = a; x1 = b; }
				else { x0 = col - DefaultWest; x1 = col + DefaultEast; }
			}
			return true;
		}

		// 【脚下实际的平台】(11-25 克 2:肉山平台换了一条(接长到 2627、2400),兴趣点还记着西边 285 那口井的旧平台,
		// on_platform 一直 false,肉山战模式不往西退)。兴趣点对不上时,人在地狱层、脚下那一行是连着 MinLiveRun 格以上能站的(平台/实心,
		// 允许 MaxGap 格以内的缺口),就按这一条当肉山平台。半秒扫一次缓存
		const int MinLiveRun = 150, MaxGap = 2, ScanLimit = 2500;
		static uint _liveAt = uint.MaxValue;
		static (int row, int x0, int x1)? _live;
		static (int x0, int x1) ScanRun(int cx, int row)
		{
			if (!Predicates.InBounds(cx, row)) return (cx, cx);
			int x0 = cx, x1 = cx, gap = 0;
			for (int x = cx; x >= 1 && cx - x <= ScanLimit; x--)
			{
				if (Predicates.IsGround(x, row)) { x0 = x; gap = 0; } else if (++gap > MaxGap) break;
			}
			gap = 0;
			for (int x = cx; x < Main.maxTilesX - 1 && x - cx <= ScanLimit; x++)
			{
				if (Predicates.IsGround(x, row)) { x1 = x; gap = 0; } else if (++gap > MaxGap) break;
			}
			return (x0, x1);
		}
		// 【平台尽头再往外看】(12-04 #41):第七把克的平台在 3769 列断了一截(ScanRun 只容 MaxGap=2 格缺口),WofFight 当成到头站住不退,
		// 边距 32→5 被肉山撞 255、药水病里又挨两下,残血被火球打死;冲刺一下其实就过去了,后面还有几百格。
		// 从 end 往 dir 看:隔着不超过 GapHop 格的缺口(缺口上面身子那几行是空的,跳得过去)还接着至少 minRun 格能走的,算同一条平台,
		// 一直接到真正的尽头返回。接不上就原样返回 end(只会比原来长,不会缩短)
		public const int GapHop = 5;
		public static int FarEnd(int row, int end, int dir, int minRun = 12)
		{
			if (dir == 0 || row <= 5) return end;
			int x = end;
			for (int hops = 0; hops < 20; hops++)
			{
				int next = int.MinValue;
				for (int k = 1; k <= GapHop + 1; k++)
				{
					int c = x + dir * k;
					if (!Predicates.InBounds(c, row)) break;
					if (Predicates.IsGround(c, row)) { next = c; break; }
				}
				if (next == int.MinValue) break;
				// 缺口这几列 + 落脚那头头两列:跳的那几行(平台上面 1~5 行)不能有实心挡着
				bool clear = true;
				for (int c = x + dir; clear && c != next + dir * 2; c += dir)
					for (int y = row - 5; y <= row - 1; y++)
						if (Predicates.IsWall(c, y)) { clear = false; break; }
				if (!clear) break;
				int far = WalkRun(next, row, dir);
				if (System.Math.Abs(far - next) + 1 < minRun) break;
				x = far;
			}
			return x;
		}
		// 从 from 往 dir 沿 row 那一行能走多远:脚下能站(容 MaxGap 格缺口)、身子上面两行(row-2、row-3)没有实心
		// (row-1 一格高的碎块 WofFight 会跳过去,不算挡)
		static int WalkRun(int from, int row, int dir)
		{
			int last = from, gap = 0;
			for (int c = from; System.Math.Abs(c - from) <= ScanLimit && Predicates.InBounds(c, row); c += dir)
			{
				if (Predicates.IsWall(c, row - 2) || Predicates.IsWall(c, row - 3)) break;
				if (Predicates.IsGround(c, row)) { last = c; gap = 0; } else if (++gap > MaxGap) break;
			}
			return last;
		}

		// 是搭在岩浆湖/空中的桥,不是地狱的天然地面:每 8 列抽一列,平台下面 1~3 行七成以上是空的(岩浆/空气)
		static bool Bridgelike(int row, int x0, int x1)
		{
			int n = 0, open = 0;
			for (int x = x0; x <= x1; x += 8)
			{
				n++;
				bool solid = false;
				for (int y = row + 1; y <= row + 3; y++) if (Predicates.IsSolid(x, y)) { solid = true; break; }
				if (!solid) open++;
			}
			return n > 0 && open * 10 >= n * 7;
		}

		static bool InArenaSite(int x, int y)
		{
			foreach (var s in Arena.Sites())
				if (Arena.IsArena(s) && s.Covers(x, y)) return true;
			return false;
		}

		// 平台下面 40 行内碰到岩浆的列占三成以上(每 8 列抽一列,先碰到实心就算这列没有)
		static bool LavaBelow(int row, int x0, int x1)
		{
			int n = 0, lava = 0;
			for (int x = x0; x <= x1; x += 8)
			{
				n++;
				for (int y = row + 1; y <= row + 40 && y < Main.maxTilesY; y++)
				{
					if (Predicates.IsLava(x, y)) { lava++; break; }
					if (Predicates.IsSolid(x, y)) break;
				}
			}
			return n > 0 && lava * 10 >= n * 3;
		}

		public static bool LivePlatform(Player p, out int row, out int x0, out int x1)
		{
			row = x0 = x1 = -1;
			if (p == null || !p.active) return false;
			if (_liveAt == uint.MaxValue || Main.GameUpdateCount - _liveAt >= 30)
			{
				_liveAt = Main.GameUpdateCount;
				_live = null;
				int cx = ActExecutor.OriginCx(p), fy = (int)((p.position.Y + p.height - 1f) / 16f);
				if (fy >= Main.UnderworldLayer - 80)
					for (int r = fy + 1; r <= fy + 8; r++)   // 跳起来/掉下去几行也认
					{
						if (!Predicates.IsGround(cx, r) && !Predicates.IsGround(cx - 1, r) && !Predicates.IsGround(cx + 1, r)) continue;
						var (a, b) = ScanRun(cx, r);
						// 11-29 天顶(颠倒世界):家和战斗场地都在 UnderworldLayer-80 以下,站上任何一长条平台都被认成肉山平台,
						// HoldsFooting 让走位停手,美杜莎在大战斗平台上 12 秒打死没躲一下。登记过的战斗场地里的不算;颠倒世界还要下面真有岩浆湖
						if (b - a >= MinLiveRun && Bridgelike(r, a, b) && !InArenaSite(cx, r) && (!Main.remixWorld || LavaBelow(r, a, b))) _live = (r, a, b);
						break;
					}
			}
			if (_live is not { } l) return false;
			row = l.row; x0 = l.x0; x1 = l.x1;
			return true;
		}

		// 记下的平台和脚下的都算:人站着的那条(记下的优先)
		public static bool CurrentExtent(Player p, out int row, out int x0, out int x1)
		{
			if (Extent(out _, out row, out x0, out x1) && OnSaved(p, row, x0, x1)) return true;
			return LivePlatform(p, out row, out x0, out x1);
		}
		static bool OnSaved(Player p, int row, int x0, int x1)
		{
			if (p == null) return false;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			return cx >= x0 - 2 && cx <= x1 + 2 && cy >= row - 8 && cy <= row - 1;
		}

		// 直通车在这口井该停的脚行(平台上面一行)。不是肉山平台那口井返回 -1
		public static int GoalRowAt(int col)
		{
			var s = Saved();
			return s != null && System.Math.Abs(s.X - col) <= 1 ? s.Y - 1 : -1;
		}

		// 【井下的人造桥】(12-03 直播前实测):col 这一列(左右各放宽 1 列)从 fromRow 往下找第一条桥:
		// 那一行连着 MinLiveRun 格以上能站(允许 MaxGap 格缺口)、下面大多是空的(Bridgelike)、不在登记的战斗场地里。
		// stopAtWall:碰到不是桥的实心格就停(直通车用:井底下面先是石头就不算通了)。只认地狱层附近(UnderworldLayer-80 以下)
		public static bool BridgeBelow(int col, int fromRow, int maxRows, bool stopAtWall, out int row, out int x0, out int x1)
		{
			row = x0 = x1 = -1;
			int top = System.Math.Max(fromRow + 1, Main.UnderworldLayer - 80);
			int end = System.Math.Min(Main.maxTilesY - 5, fromRow + maxRows);
			for (int r = top; r <= end; r++)
			{
				if (Predicates.IsLava(col, r)) return false;
				int sc = Predicates.IsGround(col, r) ? col : Predicates.IsGround(col - 1, r) ? col - 1 : Predicates.IsGround(col + 1, r) ? col + 1 : -1;
				if (sc < 0) continue;
				var (a, b) = ScanRun(sc, r);
				if (b - a >= MinLiveRun && Bridgelike(r, a, b) && !InArenaSite(sc, r)) { row = r; x0 = a; x1 = b; return true; }
				if (stopAtWall && Predicates.IsWall(col, r)) return false;
			}
			return false;
		}

		// 没记下肉山平台时认一条已有的桥登记上:给的列 → 记下的直通车井 → 人脚下那条(LivePlatform)。
		// 登记的 X(井那一列)取直通车井(在桥两头之间时),不然取给的列/人所在列;note 写 x0..x1,和 Record 一样
		static bool AdoptBridge(Player p, int col, out string what)
		{
			what = "";
			int row = -1, x0 = -1, x1 = -1, at = -1;
			var shaft = Poi.Find(Hellevator.PoiName);
			foreach (int c in new[] { col, shaft?.X ?? -1 })
			{
				if (c < 0) continue;
				if (BridgeBelow(c, Main.UnderworldLayer - 81, Main.maxTilesY, false, out row, out x0, out x1)) { at = c; break; }
			}
			if (at < 0 && LivePlatform(p, out row, out x0, out x1)) at = ActExecutor.OriginCx(p);
			if (at < 0) return false;
			if (shaft != null && shaft.X >= x0 && shaft.X <= x1) at = shaft.X;
			at = System.Math.Clamp(at, x0, x1);
			Poi.Add(PoiName, PoiKind, at, row, $"{x0}..{x1} 已有的桥(自动认出);召唤站{(SummonDir(x0, x1) > 0 ? $"东头({x1})" : $"西头({x0})")},肉山往世界中心推");
			what = $"没记下肉山平台,认出已有的桥 {x0}~{x1} 列、第 {row} 行({x1 - x0 + 1} 格),登记成肉山平台(井列 {at})";
			return true;
		}

		// 人站在肉山平台上没有(平台那一行上面,两头之间;跳起来的 8 行也算)
		public static bool OnPlatform(Player p)
		{
			if (p == null) return false;
			if (Extent(out _, out int row, out int x0, out int x1) && OnSaved(p, row, x0, x1)) return true;
			return LivePlatform(p, out _, out _, out _);
		}

		// ===== 掉下平台钩回来(11-17 主播:'检测到掉下平台时可以钩爪回来')=====
		// 打赢那一刻打肉山模式一关,走位接管,冲刺躲激光+跳把 Claude 带出平台掉进岩浆。现在:人在平台两头之间、脚掉到平台那一行以下
		// (平台下面到湖面),不管在干什么,朝头顶的平台甩钩爪;钩住被拉到平台底下就按跳松钩,从下面穿过平台落到上面。
		// 掉着的时候走位让出(AutomationPriority.HoldsFooting 问 Falling)
		static int _fallFrames;
		const int GuardOut = 6;
		public static bool Falling { get; private set; }
		// 【钩了穿不上去就放手】(12-05 直播 21:41 鱼:井底东边 (3180~3197,1663),头顶 1660 行是实心方块(3159 列往东),
		// 下面 1666 行起是岩浆。原来朝头顶 cx±2 甩钩 → 拉到实心块底下 → 按跳想"穿过平台",实心块穿不过 → 掉下来再钩,
		// 45 秒出不去;寻路每次开工收回钩爪,下一帧又被这里钩上(一晚上"收回钩爪 开工时挂着"1577 次)。
		// 现在:① 只朝【下面能穿上去】的格甩:平台(只顶面实心)、或者人在平台头外面时那一头的实心端格(钩住拉到旁边,跳起来往里落);
		// ② 钩着/甩着 GiveUpFrames 帧人一行都没升过(最高到的行没变小)就放手,这一段交给寻路,
		//    直到人上了平台、离开这一片或者过了 GiveUpHoldFrames 帧再管
		const int GiveUpFrames = 5 * 60, GiveUpHoldFrames = 30 * 60;
		static int _bestCy, _bestAt, _aimX = int.MinValue, _bestDist;
		static uint _giveUpUntil, _dropAt;
		static float _dropFeet;
		static uint _jumpAt;   // Guard 自己最近一次按跳(起跳)的帧
		static uint _lastFallingAt;   // Guard 最近一次在接人(掉下平台)的帧;寻路自己要下平台时清零
		static bool _endHook;   // 这一钩是钩的平台端格(人在头外面):挂上后跳的时候往平台里面按
		public static int GiveUps;
		public static string LastGiveUp = "";
		// 调试:环境变量 AITERRA_WOF_TRACE=1 时平台下面每 3 帧记一行身体状态
		static readonly bool TraceOn = System.Environment.GetEnvironmentVariable("AITERRA_WOF_TRACE") == "1";

		public static void Guard(Player p)
		{
			Falling = false;
			if (p == null || !p.active || p.dead) { _fallFrames = 0; _giveUpUntil = 0; return; }
			if (!Extent(out _, out int row, out int x0, out int x1)) return;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			// 12-04 #49:两头外放宽到 GuardOut 格(召完人掉在西头外 4 格 (2136,1669),原来 x0-3 管不到)
			if (cx < x0 - GuardOut || cx > x1 + GuardOut || cy < row || cy > row + 45) { _fallFrames = 0; _giveUpUntil = 0; return; }
			if (TraceOn && Main.GameUpdateCount % 3 == 0)
				DiagLog.Write($"[wof-trace] 脚底px={p.position.Y + p.height:0} 列{p.Center.X / 16f:0.0} vy={p.velocity.Y:0.00} 钩={p.grapCount} jump={p.jump} 上帧跳={p.controlJump} 翅膀={p.wingTime:0}/{p.wingTimeMax} fall={_fallFrames}");
			// 【寻路自己要下平台就让路】(12-05 bug 6:12-04 21:16 克在地狱床边,自动拾取去捡平台下面岩浆里的灵液 (2148,1690),
			// 寻路的 Drop 一下平台这里就甩钩拉回去,Drop 连着失败拉黑、拾取每 30 帧重发,主播看着"寻路卡住了")。
			// 正在跑的寻路目标在平台下面(平台两头外 GuardOut 格以内):这一趟交给寻路;回来那趟目标在上面,照样接住
			if (global::AiTerra.Nav.Game.NavRunner.ActiveGoal is { } navGoal && navGoal.Y > row + 1 && navGoal.X >= x0 - GuardOut && navGoal.X <= x1 + GuardOut)
			{
				_fallFrames = 0;
				_lastFallingAt = 0;
				return;
			}
			// 这里起的跳(松钩跳、小岛上起跳),上升时一直按住跳、往两边都能穿的格挪 —— 放手期间也要按住:
			// 原版松开跳就不再往上加速(12-05 实测小岛上起跳没按住,只升 3 行又落回去,来回跳)
			if (p.velocity.Y < 0f && p.grapCount == 0 && Main.GameUpdateCount - _jumpAt < 40)
			{
				Falling = true;
				p.controlJump = true;
				if (_endHook) SteerIn(p, cx, x0, x1);
				else if (DeepExit(cx, row, x0, x1, 3, out int ux)) { p.controlLeft = ux < cx; p.controlRight = ux > cx; }
				return;
			}
			// 井两侧的井壁顶上能站人(3366/3370 列),站稳在那儿不算掉
			if (p.velocity.Y == 0f && !p.lavaWet && p.grapCount == 0 && !Predicates.IsLava(cx, cy + 1))
			{
				_fallFrames = 0;
				// 【站在平台下面的小岛上就跳上去】(12-05 实测:钩过来落在桥下 3152~3160 列第 1666 行那块石头上,头顶 5 格就是能穿的平台,
				// 原来这里当"站稳了"不管,人一直站着)。头顶 6 行以内、8 列以内有两边都能穿的平台格:挪过去,隔帧按跳起跳(上升时下面一直按住跳满)。
				// 只在刚接过人(10 秒内在接掉下来的人)时跳:寻路自己下来的(捡东西、干活)到了就别把人弹回平台(12-05 实测)
				if (cy - row <= 6 && _lastFallingAt != 0 && Main.GameUpdateCount - _lastFallingAt < 600 && !(_giveUpUntil != 0 && Main.GameUpdateCount < _giveUpUntil && global::AiTerra.Nav.Game.NavRunner.Busy) && DeepExit(cx, row, x0, x1, 8, out int jx))
				{
					Falling = true;
					p.controlLeft = jx < cx;
					p.controlRight = jx > cx;
					_lastFallingAt = Main.GameUpdateCount;
					if (jx == cx && Main.GameUpdateCount % 2 == 0) { p.controlJump = true; _jumpAt = Main.GameUpdateCount; }
					if (Main.GameUpdateCount % 60 == 0) DiagLog.Write($"[wof-arena] 人({cx},{cy}) 站在平台下面,往 {jx} 列挪、跳上平台");
				}
				return;
			}
			// 放手了:这一段交给寻路/反射,不再抢钩爪和跳
			if (_giveUpUntil != 0 && Main.GameUpdateCount < _giveUpUntil) { _fallFrames = 0; return; }
			_giveUpUntil = 0;
			Falling = true;
			_lastFallingAt = Main.GameUpdateCount;
			if (++_fallFrames == 1)
			{
				_bestCy = cy; _bestAt = 1; _aimX = int.MinValue; _endHook = false; _bestDist = int.MaxValue;
				DiagLog.Write($"[wof-arena] 掉下平台了 人({cx},{cy}) 平台行{row} vy={p.velocity.Y:0.#},甩钩爪回去");
			}
			if (cy < _bestCy) { _bestCy = cy; _bestAt = _fallFrames; }
			if (_fallFrames - _bestAt >= GiveUpFrames)
			{
				GiveUps++;
				string above = _aimX == int.MinValue ? "射程内没有能穿上去的平台格" : $"钩 ({_aimX},{row}) 拉上去也上不了平台";
				LastGiveUp = $"人({cx},{cy}) 在肉山平台(第 {row} 行)下面 {_fallFrames / 60} 秒最高只到第 {_bestCy} 行({above}),放手交给寻路 {GiveUpHoldFrames / 60} 秒";
				DiagLog.Write("[wof-arena] " + LastGiveUp);
				_giveUpUntil = Main.GameUpdateCount + GiveUpHoldFrames;
				_fallFrames = 0;
				// 钩在能穿上去的平台格上才松钩;挂在实心块底下(多半是 LavaBail 的保命钩)别松,底下是岩浆
				if (p.grapCount > 0 && (_endHook || HookOnPassable(p, row))) p.controlJump = true;
				return;
			}
			p.controlDown = false;
			if (p.grapCount > 0)
			{
				// 钩住了:拉到平台底下 3 行以内就跳(松钩往上穿过平台)
				// 一下一下按(原版只认刚按下那一帧;按住不放就一直挂着,11-17 实测卡在平台底下)
				// 【只在钩的是能穿上去的格时跳】(12-05 实测:不免疫掉进实心桥下的岩浆,LavaBail 往头顶实心块甩保命钩,
				// 这里见"钩住了、离平台 3 行以内"就按跳想穿上去 —— 实心块穿不过,按跳只是松钩掉回岩浆,LavaBail 再钩,半秒一轮掉血)。
				// 挂在实心块底下:不按跳;还在被拽就等,停住了往下走,挑能穿上去的格换钩、或者沿桥底往出口方向连钩
				if (_endHook || HookOnPassable(p, row))
				{
					// 拽停了也跳(12-05 实测:钩住 3158 格往上拽,身子顶到旁边 1661 行的凸块停在 row+4,原来只认 row+3 以内,挂了 4.5 秒)
					bool stalled = System.Math.Abs(p.velocity.X) + System.Math.Abs(p.velocity.Y) < 0.5f && cy <= row + 6;
					if (cy <= row + 3 || stalled)
					{
						p.controlJump = _fallFrames % 2 == 0;
						if (p.controlJump) _jumpAt = Main.GameUpdateCount;
						if (_endHook) SteerIn(p, cx, x0, x1);   // 钩的是端格(人在头外面):跳起来往平台里面挪,落到端格顶上
						// 钩的格紧挨实心块:跳的时候往旁边两边都能穿的那格挪,别压着实心块穿不上去
						else if (DeepExit(cx, row, x0, x1, 3, out int sx)) { p.controlLeft = sx < cx; p.controlRight = sx > cx; }
					}
					return;
				}
				// 刚决定松钩往下掉:隔帧连按几下跳(只按一帧常被同帧别的控制盖掉,松不开)
				if (Main.GameUpdateCount - _dropAt < 10) { p.controlJump = (Main.GameUpdateCount - _dropAt) % 2 == 0; return; }
				p.controlJump = false;
				if (System.Math.Abs(p.velocity.X) + System.Math.Abs(p.velocity.Y) > 0.5f) return;
			}
			// 刚松钩往上跳(速度朝上)或者刚跳过:别再甩,等落下来;离平台已经很近(跳一下就穿上去)也先跳
			// 上升时按住跳(原版松开跳就不再往上加速,跳不满高度、穿不过平台)
			else if (p.velocity.Y < 0f) { p.controlJump = true; if (_endHook) SteerIn(p, cx, x0, x1); return; }
			// 刚为绕凸块松了钩、正往下掉:往出口那边挪,下面每帧接着找能钩的平台格(人低一行线就越过凸块了)
			if (Main.GameUpdateCount - _dropAt < 40 && (Main.GameUpdateCount - _dropAt) % 5 == 0)
				DiagLog.Write($"[wof-arena] 松钩下掉 +{Main.GameUpdateCount - _dropAt}帧 脚底px={p.position.Y + p.height:0} 中心列{p.Center.X / 16f:0.0} vy={p.velocity.Y:0.0} 钩={p.grapCount}");
			if (p.grapCount == 0 && Main.GameUpdateCount - _dropAt < 40 && ExitColumn(cx, row, x0, x1, out int dex))
			{
				p.controlLeft = dex < cx; p.controlRight = dex > cx;
				// 掉得还不够低(脚底比挂着时低不到 20px)先别甩:12-05 实测才掉 2px 就甩,钩头又挂上凸块把人拉回原处
				if (p.position.Y + p.height < _dropFeet + 20f) return;
			}
			if (cy <= row + 2 && p.velocity.Y == 0f && PassableAbove(cx, row)) { p.controlJump = _fallFrames % 2 == 0; return; }
			// 朝能穿上去的那一格甩(往平台中间偏,斜一点更容易挂上)。隔帧按,没挂上能再甩
			if (!PickAim(p, cx, cy, row, x0, x1, out int tx, out _endHook))
			{
				_aimX = int.MinValue;
				// 【沿桥底连钩】(12-05 实测:免疫时"贴液面游"只靠翅膀/二段跳撑着,原版没脚蹼在液体里按跳不往上,4 秒后沉到世界底 1757 行,
				// 寻路 bad_start)。出口那一列不在射程里:往出口方向、射程内最远的桥底实心格甩一钩,拽过去停住再甩下一钩,
				// 人一直挂在桥底、不进岩浆(免疫不免疫都一样),出口进了射程就由 PickAim 换钩穿上去
				if (Main.GameUpdateCount - _dropAt >= 40 && ExitColumn(cx, row, x0, x1, out int cex) && ChainAim(p, cx, cy, row, cex, out int chx))
				{
					int dist = System.Math.Abs(cex - cx);
					if (dist < _bestDist) { _bestDist = dist; _bestAt = _fallFrames; }
					JevariaCombat.GameMovement.AimHook(new Microsoft.Xna.Framework.Vector2(chx * 16f + 8f, row * 16f + 8f));
					p.controlHook = _fallFrames % 2 == 1;
					p.controlJump = false;
					if (_fallFrames % 60 == 1) DiagLog.Write($"[wof-arena] 还在平台下面 人({cx},{cy}) {_fallFrames}帧 钩={p.grapCount}:出口 {cex} 列不在射程,沿桥底连钩 ({chx},{row})");
					return;
				}
				// 【挂在桥底拉不出线就松钩掉一点】(12-05 实测:连钩到 (3163,1663) 挂着,出口 3158 列就在射程里,可挂着的高度往西拉的线
				// 全先擦到 1661 行的凸块 3159/3160/3162,钩不到平台格也挪不动)。人低 1 行以上线就越过凸块:松钩往出口那边掉,掉的时候每帧找钩点。
				// 1.5 秒最多松一次;一直没升高照样 5 秒放手。不免疫掉进岩浆也就一两下,LavaBail 会先往能爬上去的格(平台优先)甩保命钩
				if (p.grapCount > 0 && Main.GameUpdateCount - _dropAt > 90)
				{
					_dropAt = Main.GameUpdateCount;
					_dropFeet = p.position.Y + p.height;
					p.controlJump = true;
					DiagLog.Write($"[wof-arena] 挂在桥底 人({cx},{cy}) 钩不到能穿上去的平台格、往出口也挪不动(线擦到桥底凸块),松钩往下掉一点再钩");
					return;
				}
				// 换做法:岩浆免疫(无尽黑曜石皮、熔岩靴)时,贴着岩浆面往最近的能穿上去的平台格游,到了射程、视线通了再钩。
				// 12-05 测试档:井底东边头顶全是实心块,底下岩浆一直到世界底(1757 行),不游的话人沉到底,寻路报 bad_start
				if (LavaWade.AllowForPlan(p) && ExitColumn(cx, row, x0, x1, out int ex))
				{
					int dist = System.Math.Abs(ex - cx);
					if (dist < _bestDist) { _bestDist = dist; _bestAt = _fallFrames; }
					p.controlLeft = ex < cx;
					p.controlRight = ex > cx;
					// 在液体里:脚比液面低 1 行以上就一下一下按跳往上游(液面上 5 行空气,头碰不到桥底的凸块);不在液体里松开,落到液面
					int surf = LiquidTop(cx, row);
					p.controlJump = p.wet && surf > 0 && cy > surf + 1 && _fallFrames % 2 == 0;
					if (_fallFrames % 60 == 1) DiagLog.Write($"[wof-arena] 还在平台下面 人({cx},{cy}) {_fallFrames}帧:钩爪射程内没有能穿上去的平台格,贴着液面(第 {surf} 行)往 {ex} 列游");
					return;
				}
				Falling = false;   // 不甩钩就别占着脚,寻路/反射照常走(5 秒没升高照样进上面的放手)
				if (_fallFrames % 60 == 1) DiagLog.Write($"[wof-arena] 还在平台下面 人({cx},{cy}) {_fallFrames}帧:钩爪射程内没有能穿上去的平台格,不甩钩(出口 {(ExitColumn(cx, row, x0, x1, out int nex) ? nex : -1)} 列,射程 {JevariaCombat.GameMovement.HookRange(p) / 16f:0} 格,连钩也挑不出钩点)");
				return;
			}
			_aimX = tx;
			var aim = new Microsoft.Xna.Framework.Vector2(tx * 16f + 8f, row * 16f + 8f);
			JevariaCombat.GameMovement.AimHook(aim);
			p.controlHook = _fallFrames % 2 == 1;
			if (_fallFrames % 60 == 0) DiagLog.Write($"[wof-arena] 还在平台下面 人({cx},{cy}) {_fallFrames}帧 钩={p.grapCount} 瞄({tx},{row}){(_endHook ? " 端格" : "")}");
		}

		// 井底桥下有 1661 行的凸块,隔着凸块钩平台会挂在凸块上。原来用原版 CanHitLine 判"线通不通",12-05 实测在贴着桥底的斜线上判得太严
		// (人挂在 (3164,1663),出口 3158 列就在射程里也一钩都挑不出),改成自己模拟钩头沿线第一个碰到的格。
		// 从人身上往 (x,row) 的底面拉一条线,每 4px 看一格,第一个有块(实心或平台)的格;一路没碰到就是目标格本身
		static readonly Microsoft.Xna.Framework.Vector2[] Offsets = { new(0f, 0f), new(0f, -6f), new(0f, 6f), new(-6f, 0f), new(6f, 0f) };
		static (int x, int y) FirstHit(Player p, int x, int row)
		{
			var a = p.Center;
			var b = new Microsoft.Xna.Framework.Vector2(x * 16f + 8f, row * 16f + 15f);
			int n = System.Math.Max(1, (int)(Microsoft.Xna.Framework.Vector2.Distance(a, b) / 4f));
			for (int i = 1; i <= n; i++)
			{
				var q = Microsoft.Xna.Framework.Vector2.Lerp(a, b, i / (float)n);
				int qx = (int)(q.X / 16f), qy = (int)(q.Y / 16f);
				// 钩头有宽度:线上下左右各 6px 也看(只看细线会擦着凸块过去,实际钩头挂在凸块上)
				foreach (var o in Offsets)
				{
					int ox = (int)((q.X + o.X) / 16f), oy = (int)((q.Y + o.Y) / 16f);
					if (Predicates.IsGround(ox, oy)) return (ox, oy);
				}
			}
			return (x, row);
		}

		// 钩爪挂着的那一格是不是能从下面穿上去的平台格(左右各放宽 1 列,钩头常常挂在格边上)。拿不到钩爪弹幕就按"是"(照原来跳)
		static bool HookOnPassable(Player p, int row)
		{
			int i = p.grappling[0];
			if (i < 0 || i >= Main.maxProjectiles || !Main.projectile[i].active) return true;
			var c = Main.projectile[i].Center;
			int hx = (int)(c.X / 16f), hy = (int)(c.Y / 16f);
			if (hy < row - 1 || hy > row + 1) return false;
			for (int x = hx - 1; x <= hx + 1; x++)
				if (PassableAbove(x, row)) return true;
			return false;
		}

		// 往出口 ex 方向、射程内最远的桥底格;钩头挂在沿线第一个碰到的块上,比人离出口近就算
		static bool ChainAim(Player p, int cx, int cy, int row, int ex, out int tx)
		{
			tx = -1;
			float range = JevariaCombat.GameMovement.HookRange(p);
			if (range <= 0f || ex == cx) return false;
			int dy = System.Math.Max(0, cy - 1 - row), rc = (int)(range / 16f);
			int reach = dy >= rc ? 0 : (int)System.Math.Sqrt((double)rc * rc - (double)dy * dy) - 1;
			int dir = System.Math.Sign(ex - cx);
			for (int d = System.Math.Min(reach, System.Math.Abs(ex - cx)); d >= 2; d--)
			{
				int x = cx + dir * d;
				if (!Predicates.IsGround(x, row)) continue;
				// 钩头挂在沿线第一个碰到的格(桥底或者凸块都行),挂的地方比人离出口近 2 格以上才算挪了(只近 1 格多半是挂在旁边凸块上、人根本不动)
				var (hx, _) = FirstHit(p, x, row);
				if (System.Math.Abs(ex - cx) - System.Math.Abs(ex - hx) >= 2) { tx = x; return true; }
			}
			return false;
		}


		// 平台那一行、两头之间,离 cx 最近的能从下面穿上去的格(两边各看 MaxSwim 列)
		const int MaxSwim = 150;
		static bool ExitColumn(int cx, int row, int x0, int x1, out int ex)
		{
			ex = -1;
			for (int d = 0; d <= MaxSwim; d++)
				foreach (int x in new[] { cx - d, cx + d })
					if (x >= x0 && x <= x1 && PassableAbove(x, row)) { ex = x; return true; }
			return false;
		}

		// cx 左右 maxDist 列以内、两头之间,离人最近的"左中右三格都能从下面穿上去"的平台格
		static bool DeepExit(int cx, int row, int x0, int x1, int maxDist, out int ex)
		{
			ex = -1;
			for (int d = 0; d <= maxDist; d++)
				foreach (int x in new[] { cx - d, cx + d })
					if (x >= x0 && x <= x1 && ThroughFromBelow(x - 1, row) && ThroughFromBelow(x, row) && ThroughFromBelow(x + 1, row)) { ex = x; return true; }
			return false;
		}

		// 平台下面第一行有液体的行(液面),往下看 45 行;没有给 -1
		static int LiquidTop(int cx, int row)
		{
			for (int y = row + 1; y <= row + 45; y++)
				if (Predicates.InBounds(cx, y) && Main.tile[cx, y].LiquidAmount > 0) return y;
			return -1;
		}

		static void SteerIn(Player p, int cx, int x0, int x1)
		{
			p.controlLeft = cx > x1;
			p.controlRight = cx < x0;
		}

		// 从下面能穿上去:这一列和左右至少一列(人宽 20px,常常跨两列)那一行都是平台(只顶面实心),实心块穿不过
		static bool PassableAbove(int x, int row) => ThroughFromBelow(x, row) && (ThroughFromBelow(x + 1, row) || ThroughFromBelow(x - 1, row));
		static bool ThroughFromBelow(int x, int row) => Predicates.IsPlatform(x, row) && !Predicates.IsWall(x, row);

		// 挑钩点:① 人在平台头外面、那一头端格是实心块、上面两行空着:钩端格(拉到它旁边,跳起来往里落);
		// ② 平台那一行、两头之间、钩爪射程内,能从下面穿上去的平台格,离人最近的(往平台中间偏 2 格,斜一点好挂)
		static bool PickAim(Player p, int cx, int cy, int row, int x0, int x1, out int tx, out bool endHook)
		{
			tx = -1; endHook = false;
			float range = JevariaCombat.GameMovement.HookRange(p);
			if (range <= 0f) return false;
			int dy = System.Math.Max(0, cy - 1 - row), rc = (int)(range / 16f);
			int reach = dy >= rc ? 0 : (int)System.Math.Sqrt((double)rc * rc - (double)dy * dy);
			if (cx < x0 || cx > x1)
			{
				int end = cx < x0 ? x0 : x1;
				if (System.Math.Abs(end - cx) <= reach && !PassableAbove(end, row) && Predicates.IsGround(end, row)
					&& !Predicates.IsGround(end, row - 1) && !Predicates.IsGround(end, row - 2)) { tx = end; endHook = true; return true; }
			}
			int lo = System.Math.Max(x0, cx - reach), hi = System.Math.Min(x1, cx + reach);
			int best = int.MaxValue;
			for (int x = lo; x <= hi; x++)
			{
				if (!PassableAbove(x, row)) continue;
				// 钩头实际挂上的格(沿线第一个碰到的)得是能穿上去的平台格
				var (hx, hy) = FirstHit(p, x, row);
				if (hy != row || !PassableAbove(hx, row)) continue;
				// 挂上的格紧挨实心块(左右只有一边能穿)排后面:拽过去身子压着旁边的实心块,跳不上去
				// (12-04 实测钩 (3158,1660) 上不去;12-05 实测瞄 3156、钩头先碰到 3158,又在那儿挂了 5 秒)
				bool deep = ThroughFromBelow(hx - 1, row) && ThroughFromBelow(hx, row) && ThroughFromBelow(hx + 1, row);
				int d = System.Math.Abs(x - cx) + (deep ? 0 : 6);
				if (d < best) { best = d; tx = x; }
			}
			return tx >= 0;
		}

		// 身上的石平台(不够就拿石块现合)放进热键栏,返回槽位;没有返回 -1
		public static int PlatformSlot(Player p, int need)
		{
			if (p == null) return -1;
			int have = p.CountItem(Item, 9999);
			// 石平台 = 灰砖 ×1 → ×2,不用台子;身上有灰砖在地狱里也能现合(灰砖要熔炉,见 Ph.Craft)
			if (have < need && p.CountItem(ItemID.GrayBrick, 9999) > 0)
			{
				int made = CraftCoordinator.Craft(Item, System.Math.Min(need - have + 20, 2 * p.CountItem(ItemID.GrayBrick, 9999)));
				DiagLog.Write($"[wof-arena] 石平台只有{have},拿灰砖合了{made}个(停:{CraftCoordinator.LastStop})");
			}
			if (p.CountItem(Item, 9999) <= 0) return -1;
			return PlaceAction.HomeInHotbar(Item.ToString());
		}

		// 从井那一列沿平台行往一边数,连着站得住的最远一列
		static int Reach(int col, int row, int dir, int limit)
		{
			int x = col;
			while (System.Math.Abs(x + dir - col) <= limit && Predicates.IsGround(x + dir, row)) x += dir;
			return x;
		}

		public static bool Start(int col, int west, int east, bool goOnly, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "已经在跑了"; return false; }
			var s = Saved();
			// 【已有的桥自动登记】(12-03 直播前实测:/bridge 铺的 820 格地狱石桥 2314~3169、1660 行,没登记成肉山平台,
			// /wof_arena {"go":true} 回 cannot_start;3164 列下面不是岩浆湖,按列找湖也找不到)。没记下肉山平台时,
			// 在给的列 / 记下的直通车井 / 人脚下找一条已有的桥(LivePlatform 那套判法),找到就登记成肉山平台再照常走
			if (s == null && !Main.remixWorld && AdoptBridge(p, col, out string adopt))
			{
				s = Saved(); col = s.X;
				DiagLog.Write("[wof-arena] " + adopt);
				Chatter.Say("[肉山平台] " + adopt, 120, 255, 120);
			}
			if (col < 0)
			{
				// 颠倒世界不用给列:从人往两边找岩浆海岸边(FindShore)
				if (s == null && !Main.remixWorld) { why = "没给井的列(col),也没有记下的肉山平台"; return false; }
				if (s != null) col = s.X;
			}
			int row;
			_shore = false;
			if (s != null && System.Math.Abs(s.X - col) <= 1)
			{
				row = s.Y; _shore = Main.remixWorld;
				// 颠倒世界记下的平台:岸在往世界中心那边,岸上那头也按跑道长度算
				if (_shore) { _landDir = col > Main.maxTilesX / 2 ? -1 : 1; if (_landDir > 0) east = System.Math.Max(east, LandRunway); else west = System.Math.Max(west, LandRunway); }
			}
			else if (Main.remixWorld)
			{
				// 【颠倒世界】(11-30 天顶):家就在地狱那一层,两边是没底的岩浆海,没有直通车井。从岸边往海上铺,人走过去
				if (!FindShore(p, col, out int shore, out row, out int seaDir, out string sw)) { why = sw; return false; }
				col = shore; _shore = true;
				int longSide = System.Math.Max(west, east), shortSide = LandRunway;
				_landDir = -seaDir;
				// 海不够宽、长边会接到对岸:在对岸前 SummonGap 格停,留个缺口丢娃娃(11-30 测试档西海 1895~2490,铺到对岸后召唤站前面是地,丢不了)
				int far = FarShore(col, row, seaDir, longSide);
				if (far >= 0) { longSide = System.Math.Max(20, System.Math.Abs(far - col) - SummonGap); DiagLog.Write($"[wof-arena] 对岸在 {far} 列,平台铺到离对岸 {SummonGap} 格"); }
				west = seaDir < 0 ? longSide : shortSide; east = seaDir < 0 ? shortSide : longSide;
			}
			else
			{
				int stop = LavaLake.StopRow(col, Main.UnderworldLayer - 40);
				if (stop < 0) { why = $"{col} 列下面没找到岩浆湖(地狱层两侧 4~24 列要有六成露出同一行湖面)"; return false; }
				row = stop + 1;
			}
			if (goOnly && (s == null || System.Math.Abs(s.X - col) > 1)) { why = "肉山平台还没建,先 /wof_arena 建"; return false; }
			_col = col; _row = row; _goOnly = goOnly;
			if (goOnly) Extent(out _, out _, out _x0, out _x1);
			else { _x0 = col - System.Math.Max(10, west); _x1 = col + System.Math.Max(3, east); }
			_frames = 0; _navTries = 0; _segStart = int.MinValue; _tunnel = false; _runwayDone = false; _fails.Clear(); _descends = 0; _lineNavs = 0; _threatLog = 0; _recedeOwned = false; _craftNav = 0;
			// 【开工时就把整条要用的料备够】:灰砖要熔炉,地狱井底没有(11-17 测试铺到 2817 列料用完,石块 2095 块合不出来)。
			// 人一般从家出发,家里有熔炉;不够就先走去熔炉边(Ph.Craft)
			// 料:石平台 ← 灰砖(1→2,不用台子) ← 石块(2→1,要熔炉)。算下来 1 个石块 = 1 个石平台
			_need = 0;
			if (!goOnly)
			{
				_need = MissingIn(_x0, _x1, row) + 20;
				int have = p.CountItem(Item, 9999) + 2 * p.CountItem(ItemID.GrayBrick, 9999);
				int stone = p.CountItem(ItemID.StoneBlock, 9999);
				if (have + stone / 2 * 2 < _need)
				{
					why = $"石平台不够:要铺 {_need - 20} 格,身上石平台+灰砖折算 {have} 个,石块 {stone} 块(1 石块 = 1 石平台)";
					return false;
				}
			}
			Outcome = "running"; Reason = "";
			_ph = !goOnly && p.CountItem(Item, 9999) + 2 * p.CountItem(ItemID.GrayBrick, 9999) < _need ? Ph.Craft : Ph.Descend;
			DiagLog.Write($"[wof-arena] 开工 井{col}列 平台行{row} 范围{_x0}..{_x1} {(goOnly ? "只下去走到召唤站" : "铺平台")}");
			Chatter.Say(goOnly ? "[肉山平台] 下去" : $"[肉山平台] 开工:{_x0}~{_x1} 列,第 {row} 行,只用石平台", 120, 255, 120);
			return true;
		}

		public static void Stop()
		{
			if (!IsRunning) return;
			if (BridgeBuilder.IsRunning) BridgeBuilder.Stop();
			if (Hellevator.IsRunning) Hellevator.Stop();
			if (_tunnel && MineCoordinator.IsActive) { MineCoordinator.Stop(); _tunnel = false; }
			if (_ph == Ph.Runway && Excavate.IsRunning) Excavate.Stop();
			Finish("stopped", "外部叫停");
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome; Reason = reason;
			_ph = outcome == "done" ? Ph.Done : Ph.Idle;
			if (!_goOnly) Record();
			DiagLog.Write($"[wof-arena] {outcome} {reason}");
			Chatter.Say($"[肉山平台] {(outcome == "done" ? "好了" : outcome)} {reason}", outcome == "done" ? (byte)120 : (byte)255, 220, 120);
		}

		// 记下已经连着铺好的那一段(从井那一列往两边连着站得住的)
		static void Record()
		{
			if (_row <= 0) return;
			int w = Reach(_col, _row, -1, 4000), e = Reach(_col, _row, 1, 4000);
			if (!Predicates.IsGround(_col, _row) || e - w < 20) return;
			Poi.Add(PoiName, PoiKind, _col, _row, $"{w}..{e} 石平台一行;召唤站{(SummonDir(w, e) > 0 ? $"东头({e})" : $"西头({w})")},肉山往世界中心推{(_shore ? ";颠倒世界岸边" : "")}");
			DiagLog.Write($"[wof-arena] 记下肉山平台 井{_col} 行{_row} {w}..{e}");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			// 死了不收工:复活在家,下一帧看到离平台远就重新坐直通车(最多 MaxDescends 趟)
			if (p.dead) { if (BridgeBuilder.IsRunning) BridgeBuilder.Stop(); _segStart = int.MinValue; return; }
			_frames++;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			bool onLine = cy == _row - 1 && p.velocity.Y == 0f && cx >= _x0 - 2 && cx <= _x1 + 2 && Predicates.IsGround(cx, _row);

			switch (_ph)
			{
				case Ph.Craft:
				{
					int have = p.CountItem(Item, 9999) + 2 * p.CountItem(ItemID.GrayBrick, 9999);
					if (have >= _need) { DiagLog.Write($"[wof-arena] 料够了:石平台{p.CountItem(Item, 9999)} 灰砖{p.CountItem(ItemID.GrayBrick, 9999)}"); _ph = Ph.Descend; _frames = 0; return; }
					if (p.adjTile[TileID.Furnaces])
					{
						if (RecedingNav.Active && _recedeOwned) { RecedingNav.Stop(); _recedeOwned = false; }
						int bricks = (_need - have + 1) / 2;
						int made = CraftCoordinator.Craft(ItemID.GrayBrick, bricks);
						DiagLog.Write($"[wof-arena] 熔炉边合灰砖 要{bricks} 合了{made}(停:{CraftCoordinator.LastStop})");
						if (made <= 0) { Finish("no_item", $"灰砖合不出来:{CraftCoordinator.LastStop}"); return; }
						return;
					}
					if (RecedingNav.Active) return;
					if (++_craftNav > 3) { Finish("no_item", "走不到熔炉旁边合灰砖"); return; }
					if (!FindFurnace(p, out int fx, out int fy)) { Finish("no_item", $"石平台不够(要{_need}),附近 120 格没有熔炉合灰砖"); return; }
					DiagLog.Write($"[wof-arena] 料不够(要{_need} 有{have}),去熔炉({fx},{fy})合灰砖");
					RecedingNav.Start(fx, fy, RecedingNav.Mode.Reach);
					_recedeOwned = true;
					return;
				}

				case Ph.Descend:
				{
					// 走到线上了:自己起的寻路一定要停(11-30 颠倒世界:到了平台东头寻路还在跑去 (2470,1659),14 帧后从平台上掉进岩浆海)
					if (onLine) { if (_recedeOwned && RecedingNav.Active) RecedingNav.Stop(); _recedeOwned = false; Next(); return; }
					if (_shore)
					{
						// 颠倒世界:没有井,走到岸边那一格(平台那一行上面一行)
						if (RecedingNav.Active) return;
						if (_frames > 1 && ++_descends > MaxDescends) { Finish("stuck", $"走不到岸边({_col},{_row - 1}):{RecedingNav.LastStop}"); return; }
						DiagLog.Write($"[wof-arena] 颠倒世界 走去岸边({_col},{_row - 1}) 人({cx},{cy}) 第{_descends}次");
						RecedingNav.Start(_col, _row - 1, RecedingNav.Mode.Stand);
						_recedeOwned = true;
						return;
					}
					if (_recedeOwned)
					{
						if (RecedingNav.Active) return;
						_recedeOwned = false;
						DiagLog.Write($"[wof-arena] 走到平台行那趟结束({RecedingNav.LastStop}),人在({cx},{cy})");
						_frames = 2;   // 下面按"这趟没成"处理:还在平台上方就再走一次,不然再坐直通车
						return;
					}
					if (Hellevator.IsRunning) return;
					if (Hellevator.Outcome == "done" && _frames > 1)
					{
						if (onLine || cy == _row - 1) { Next(); return; }
						Finish("stuck", $"直通车说到了,可人在({cx},{cy}),不在平台行{_row - 1}");
						return;
					}
					if (_frames > 1)
					{
						// 【直通车停在平台上方几行】(12-03 实测:3164 井底 1657 行有一排旧石平台(3165~3172),人挂绳时身子压到它,
						// 落在 1657 上(脚 1656),RopeDown 报 climb_stalled,连坐 3 趟都一样)。人已经在平台上方 10 行内、两头之间:
						// 寻路走到平台那一行(会穿平台往下落),不再重坐直通车
						if (cy >= _row - 10 && cy < _row && cx >= _x0 - 2 && cx <= _x1 + 2 && _lineNavs < 3)
						{
							_lineNavs++;
							int lx = System.Math.Clamp(cx, _x0 + 1, _x1 - 1);
							DiagLog.Write($"[wof-arena] 直通车停在 ({cx},{cy}),离平台行 {_row} 只差 {_row - cy} 行({Hellevator.Outcome} {Hellevator.Reason}),寻路走到 ({lx},{_row - 1}) 第{_lineNavs}次");
							RecedingNav.Start(lx, _row - 1, RecedingNav.Mode.Stand);
							_recedeOwned = true; _frames = 0;
							return;
						}
						// 半路死了/被停:再坐一趟(算进趟数)
						if (++_descends > MaxDescends) { Finish("stuck", $"直通车没下到平台:{Hellevator.Outcome} {Hellevator.Reason}"); return; }
						DiagLog.Write($"[wof-arena] 直通车这趟没成({Hellevator.Outcome} {Hellevator.Reason}),再坐一趟 第{_descends}次");
						_frames = 0;
						return;
					}
					if (!Hellevator.Start(_col, _row - 1, out string info, keepPoi: true)) { Finish("stuck", "直通车起不来:" + info); return; }
					return;
				}

				case Ph.Lay:
				{
					if (BridgeBuilder.IsRunning)
					{
						// 铺着铺着来了怪:停下来打(这一段不算失败,下一轮从空格接着铺)
						if (Threatened(p, out string tw0))
						{
							BridgeBuilder.Stop(); _segStart = int.MinValue;
							_threatLog = _frames; DiagLog.Write($"[wof-arena] 停手打怪:{tw0}");
						}
						return;
					}
					if (_segStart != int.MinValue)
					{
						// 上一段收尾
						string o = BridgeBuilder.Outcome;
						if (o != "done")
						{
							int n = _fails.TryGetValue(_segStart, out int f) ? f + 1 : 1;
							_fails[_segStart] = n;
							DiagLog.Write($"[wof-arena] 这段({_segStart})没铺完:{o} {BridgeBuilder.Reason} 第{n}次");
							if (n >= MaxFailsPerCell) { Finish("stuck", $"({BridgeBuilder.NextWx},{_row})铺不上:{o} {BridgeBuilder.Reason}"); return; }
							// 【平台那一行穿过海里的小岛】(11-30 天顶测试档 2106~2119 列:岛顶比平台高 3 行,人沿平台走撞上,walk_blocked 三次就收工)。
							// 先沿平台上面三行(人身子那三行)横着挖过去,挖到这一段起点前一格,再接着铺
							if (BridgeBuilder.Reason == "walk_blocked" && StartTunnel(p, _segStart)) { _segStart = int.MinValue; return; }
						}
						_segStart = int.MinValue;
					}
					if (_tunnel)
					{
						if (MineCoordinator.IsActive) return;
						_tunnel = false;
						DiagLog.Write($"[wof-arena] 挖通道结束 {MineCoordinator.Outcome} {MineCoordinator.Reason} 挖{MineCoordinator.MinedCount}格");
					}
					var seg = NextSegment();
					if (seg == null)
					{
						if (_shore && !_runwayDone && StartRunway(p)) return;
						Finish("done", $"{_x0}~{_x1} 铺完"); return;
					}
					var (sx, dir, len) = seg.Value;
					// 【离平台远(死了在家复活、被传走)就重新坐直通车下来】(11-17 主播:'为什么不走地狱直通车')。
					// 以前交给通用寻路回 (x,行),走廊规划不认这口绳井,从 3054 列往下挖了一路
					if (cy < _row - 30 || cx < _x0 - 60 || cx > _x1 + 60)
					{
						if (_recedeOwned && RecedingNav.Active) RecedingNav.Stop();
						_recedeOwned = false;
						if (++_descends > MaxDescends) { Finish("stuck", $"已经坐了{MaxDescends}趟直通车回来,还是回不到平台(人在{cx},{cy})"); return; }
						DiagLog.Write($"[wof-arena] 人({cx},{cy})离平台远,第{_descends}次坐直通车回去");
						_ph = Ph.Descend; _frames = 0;
						return;
					}
					// 有怪/掉血:停手让自动战斗打(走位照旧让出,不许它在一行平台上甩钩爪)
					if (Threatened(p, out string tw))
					{
						if (BridgeBuilder.IsRunning) BridgeBuilder.Stop();
						if (_frames - _threatLog > 120) { _threatLog = _frames; DiagLog.Write($"[wof-arena] 停手打怪:{tw}"); }
						return;
					}
					// 人要站在平台行上面一行。掉下去了(或者被抬高)先回到线上
					if (DeckDebris(p, dir)) return;
					if (cy != _row - 1 || p.velocity.Y != 0f)
					{
						if (RecedingNav.Active) return;
						if (++_navTries > 4) { Finish("stuck", $"回不到平台上(人在{cx},{cy},平台行{_row})"); return; }
						int back = sx - dir;   // 这一段前面那格是铺好的
						DiagLog.Write($"[wof-arena] 人({cx},{cy})不在平台上,寻路回({back},{_row - 1})");
						RecedingNav.Start(back, _row - 1, RecedingNav.Mode.Stand);
						_recedeOwned = true;
						return;
					}
					_navTries = 0;
					if (PlatformSlot(p, len) < 0) { Finish("no_item", $"没有石平台了(也没有石块可合),还差 {Missing()} 格"); return; }
					if (!BridgeBuilder.Start(Item.ToString(), dir > 0 ? "right" : "left", len, sx, _row, out string why))
					{ Finish("stuck", $"铺不起来({sx},{_row}):{why}"); return; }
					_segStart = sx;
					DiagLog.Write($"[wof-arena] 铺一段 从({sx},{_row})往{(dir > 0 ? "东" : "西")} {len} 格,人在({cx},{cy})");
					return;
				}

				case Ph.Runway:
				{
					if (Excavate.IsRunning) return;
					DiagLog.Write($"[wof-arena] 岸上跑道平整完:{Excavate.Outcome} {Excavate.Reason}");
					_ph = Ph.Lay; _segStart = int.MinValue;   // 回去把跑道那一行剩下的缺口铺上平台
					return;
				}
				case Ph.Walk:
				{
					// 走到东头召唤站:站到最东一格,身前那一列没平台(娃娃往东丢进岩浆)
					var (bl, br) = Predicates.BodyCols(p);
					if (DeckDebris(p, _summonDir)) return;
					if (cy != _row - 1 && p.velocity.Y == 0f) { Finish("stuck", $"人不在平台行上({cx},{cy})"); return; }
					if (_frames > 60 * 120) { Finish("stuck", "两分钟没走到召唤站"); return; }
					int sd = _summonDir;
					if (sd > 0 ? br >= _walkTarget || !Predicates.IsGround(br + 1, _row) : bl <= _walkTarget || !Predicates.IsGround(bl - 1, _row))
					{
						if (System.Math.Abs(p.velocity.X) > 0.1f) return;   // 停稳
						p.direction = sd;
						Finish("done", $"在召唤站({cx},{cy}),离{(sd > 0 ? "东" : "西")}头{WofSummon.StationBack}格;召唤 /wof_summon {{\"fight\":true}}(自己走到边上丢娃娃、丢完退回来)");
						return;
					}
					if (sd > 0) p.controlRight = true; else p.controlLeft = true;
					return;
				}
			}
		}

		static void Next()
		{
			_frames = 0; _pauseSince = 0;
			if (_goOnly)
			{
				Extent(out _, out _, out int x0, out int x1);
				// 等候位置离尽头 StationBack 格:站在边上会被恶魔镰刀打下岩浆(11-17 联机测试两人都这么死的)。召唤时 WofSummon 自己走到边上
				// 召唤站在离世界中心远的那头(肉山从那边出来往中心推;11-30 颠倒世界西边的海,召唤站在西头)
				_summonDir = SummonDir(x0, x1);
				_walkTarget = _summonDir > 0 ? x1 - WofSummon.StationBack : x0 + WofSummon.StationBack; _ph = Ph.Walk;
				DiagLog.Write($"[wof-arena] 到平台了,走去{(_summonDir > 0 ? "东" : "西")}头召唤站({_walkTarget},离边{WofSummon.StationBack}格)");
				return;
			}
			_ph = Ph.Lay;
			DiagLog.Write("[wof-arena] 到平台了,开始铺");
		}

		// 下一段:先东头再西头,从井那一列往外第一个空格起,连着空的一段
		static (int x, int dir, int n)? NextSegment()
		{
			foreach (int dir in new[] { 1, -1 })
			{
				int end = dir > 0 ? _x1 : _x0;
				for (int x = _col; dir > 0 ? x <= end : x >= end; x += dir)
				{
					if (Predicates.IsGround(x, _row)) continue;
					int n = 0;
					while (n < SegMax && (dir > 0 ? x + n * dir <= end : x + n * dir >= end) && !Predicates.IsGround(x + n * dir, _row)) n++;
					return (x, dir, n);
				}
			}
			return null;
		}

		static int Missing() => MissingIn(_x0, _x1, _row);
		static int MissingIn(int x0, int x1, int row)
		{
			int n = 0;
			for (int x = x0; x <= x1; x++) if (!Predicates.IsGround(x, row)) n++;
			return n;
		}

		public static string StatusJson()
		{
			Extent(out int col, out int row, out int x0, out int x1);
			return "{\"outcome\":\"" + Outcome + "\",\"running\":" + (IsRunning ? "true" : "false")
				+ ",\"phase\":\"" + _ph + "\",\"reason\":\"" + Reason.Replace("\\", "\\\\").Replace("\"", "'") + "\""
				+ $",\"col\":{_col},\"row\":{_row},\"from\":{_x0},\"to\":{_x1}"
				+ (IsRunning && !_goOnly ? $",\"missing\":{Missing()}" : "")
				+ (col >= 0 ? $",\"saved\":{{\"col\":{col},\"row\":{row},\"west\":{x0},\"east\":{x1}}}" : ",\"saved\":null")
				+ ",\"stone_platforms\":" + (Main.LocalPlayer?.CountItem(Item, 9999) ?? 0)
				+ ",\"stone_blocks\":" + (Main.LocalPlayer?.CountItem(ItemID.StoneBlock, 9999) ?? 0)
				+ ",\"hellevator\":\"" + Hellevator.Outcome + "\",\"bridge\":" + BridgeBuilder.StatusJson() + "}";
		}
	}
}
