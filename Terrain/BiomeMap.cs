using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra.Terrain
{
	// 【群系地图】三份同一套格子(每 Step=8 格一个样点,样点 = 格 (gx*8+4, gy*8+4) 当人的 Center):
	//   自动   BiomeZone.Grid 按原版规则从方块算出来(进世界后台算一次,之后每 5 分钟重算,困难模式会蔓延)
	//   实测   探针:把本地玩家逐点放过去调原版 Player.ForceUpdateBiomes,读 Zone(= 原版判定本身,只在单机测试世界用)
	//   标注   主播 11-22:"你先自己标注,我会给你修改"。底稿 = 实测结果(AI 先标),主播在大地图上框矩形改:
	//          框 + 类别 = 框里加上这一类;Alt 框 = 框里去掉这一类。底稿和每一笔修改分开存,修改能撤
	// 标注 = 标准答案。查询优先用标注(和人工地表线一样人工优先),没标的地方用自动。
	// 存档:<SavePath>/AiTerraBiome/<世界名>_<worldID>.json(格子用 gzip+base64)
	public static class BiomeMap
	{
		public const int Step = 8;

		public sealed class Grid
		{
			public int Gw, Gh, ScanW, ScanH; public uint[] Cells; public long Ms; public DateTime At; public int Version;
			public double SyncFrac = 1;   // 11-28 G5:算的时候联机全图同步了多少(单机/服务器 1);没同步完算的远处是空白
		}

		public sealed class Edit
		{
			public int X0, Y0, X1, Y1; public uint Bits; public bool Remove; public long T;
			public bool Ai;   // AI 按实测生成的框(主播 11-22:"你先把框画出来")
			public long Area => (long)(X1 - X0 + 1) * (Y1 - Y0 + 1);
			public bool Contains(int x, int y) => x >= X0 && x <= X1 && y >= Y0 && y <= Y1;
		}

		// 标注快照(只读):Bits = 底稿 + 修改,Known = 有没有标过
		public sealed class Labels
		{
			public int Gw, Gh; public uint[] Bits; public byte[] Known; public int Version; public int KnownCount, Edits;
		}

		static volatile Grid _auto;
		static volatile Labels _labels;
		static readonly object _gate = new();
		static uint[] _base, _probe; static byte[] _baseKnown, _probeKnown;
		static int _gw, _gh;
		static string _baseNote = "", _probeNote = "";
		static readonly List<Edit> _edits = new();
		static string _key = "", _file = "", _loadNote = "";
		static int _version;
		static Task _autoTask; static int _autoGen;
		static DateTime _autoDue = DateTime.MaxValue;

		public static Grid Auto => _auto;
		public static Labels Label => _labels;
		public static string FilePath { get { lock (_gate) return _file; } }
		public static string LoadNote { get { lock (_gate) return _loadNote; } }
		public static string BaseNote { get { lock (_gate) return _baseNote; } }
		public static string ProbeNote { get { lock (_gate) return _probeNote; } }
		public static bool AutoBusy => _autoTask != null && !_autoTask.IsCompleted;

		static int Gx(int x) => Math.Clamp(x / Step, 0, Math.Max(0, _gw - 1));
		static int Gy(int y) => Math.Clamp(y / Step, 0, Math.Max(0, _gh - 1));
		public static int CellX(int gx) => Math.Min(gx * Step + Step / 2, Main.maxTilesX - 1);
		public static int CellY(int gy) => Math.Min(gy * Step + Step / 2, Main.maxTilesY - 1);

		// ---------- 查询(任何线程) ----------

		// 自动结果(最近的样点;没算好返回 false)
		public static bool TryAuto(int x, int y, out uint bits)
		{
			var g = _auto; bits = 0;
			if (g == null || x < 0 || y < 0) return false;
			int gx = Math.Min(x / Step, g.Gw - 1), gy = Math.Min(y / Step, g.Gh - 1);
			bits = g.Cells[gy * g.Gw + gx];
			return true;
		}

		// 标注结果(主播标过/AI 底稿覆盖到的地方)。只含 17 类群系位,高度层另算
		public static bool TryLabel(int x, int y, out uint bits)
		{
			var l = _labels; bits = 0;
			if (l == null || x < 0 || y < 0) return false;
			int gx = Math.Min(x / Step, l.Gw - 1), gy = Math.Min(y / Step, l.Gh - 1);
			int i = gy * l.Gw + gx;
			if (l.Known[i] == 0) return false;
			bits = l.Bits[i];
			return true;
		}

		// 给其它模块用的:人 Center 在 (x, y) 时是哪些群系 + 高度层。标注优先,其次自动,都没有就当场按原版算
		public static uint At(int x, int y)
		{
			if (TryLabel(x, y, out uint lb)) return lb | BiomeZone.Layers(y) | (TryAuto(x, y, out uint ab) ? ab & ~(BiomeZone.LabelMask | BiomeZone.LayerMask) : 0);
			if (TryAuto(x, y, out uint a)) return a;
			return BiomeZone.Exact(x, y);
		}

		public static bool Has(int x, int y, Biome b) => (At(x, y) & (uint)b) == (uint)b;

		// 找离 from 最近的几处:want 里的位都要有,none 里的位都不能有;spread = 结果之间至少隔多少格
		public static List<Point> Find(uint want, uint none, Point from, int max = 3, int spread = 80, int maxDist = 100000)
			=> FindWhere(b => (b & want) == want && (b & none) == 0, from, max, spread, maxDist);

		// 同上,条件自己给(样点的群系+高度层位 → 要不要)
		public static List<Point> FindWhere(Func<uint, bool> ok, Point from, int max = 3, int spread = 80, int maxDist = 100000)
		{
			var res = new List<Point>();
			var g = _auto; var l = _labels;
			int gw = g?.Gw ?? l?.Gw ?? 0, gh = g?.Gh ?? l?.Gh ?? 0;
			if (gw == 0) return res;
			var cand = new List<(long d, int gx, int gy)>();
			for (int gy = 0; gy < gh; gy++)
				for (int gx = 0; gx < gw; gx++)
				{
					int i = gy * gw + gx;
					uint b;
					int cx = CellX(gx), cy = CellY(gy);
					if (l != null && l.Gw == gw && l.Known[i] != 0) b = l.Bits[i] | BiomeZone.Layers(cy);
					else if (g != null) b = g.Cells[i];
					else continue;
					if (!ok(b)) continue;
					long dx = cx - from.X, dy = cy - from.Y;
					long d = dx * dx + dy * dy;
					if (d > (long)maxDist * maxDist) continue;
					cand.Add((d, gx, gy));
				}
			cand.Sort((a, b) => a.d.CompareTo(b.d));
			foreach (var c in cand)
			{
				var p = new Point(CellX(c.gx), CellY(c.gy));
				bool near = false;
				foreach (var q in res) if (Math.Abs(q.X - p.X) < spread && Math.Abs(q.Y - p.Y) < spread) { near = true; break; }
				if (near) continue;
				res.Add(p);
				if (res.Count >= max) break;
			}
			return res;
		}

		// 一句话描述:这里是什么 + 附近 radius 格内每一类最近在哪个方向多远
		public static (string here, List<(string name, string key, int dist, string dir, Point at)> near) Describe(int x, int y, int radius = 400)
		{
			uint b = At(x, y);
			var near = new List<(string, string, int, string, Point)>();
			for (int i = 0; i < BiomeZone.LabelCount; i++)
			{
				if ((b & (1u << i)) != 0) continue;
				var f = Find(1u << i, 0, new Point(x, y), 1, 1, radius);
				if (f.Count == 0) continue;
				var p = f[0];
				int dx = p.X - x, dy = p.Y - y;
				int dist = (int)Math.Round(Math.Sqrt((double)dx * dx + (double)dy * dy));
				string dir = Math.Abs(dx) >= Math.Abs(dy) * 2 ? (dx < 0 ? "左" : "右")
					: Math.Abs(dy) >= Math.Abs(dx) * 2 ? (dy < 0 ? "上" : "下")
					: (dy < 0 ? "上" : "下") + (dx < 0 ? "左" : "右");
				near.Add((BiomeZone.Names[i], BiomeZone.Keys[i], dist, dir, p));
			}
			near.Sort((a, c) => a.Item3.CompareTo(c.Item3));
			return (BiomeZone.NamesOf(b), near);
		}

		// ---------- 自动 ----------

		// 后台算整张图(大约一两秒);进世界自动调一次
		public static Task RefreshAuto()
		{
			if (Main.gameMenu || Main.maxTilesX <= 0) return Task.CompletedTask;
			if (AutoBusy) return _autoTask;
			int gen = ++_autoGen;
			string key = _key;
			double frac = SyncFracNow();
			_autoTask = Task.Run(() =>
			{
				try
				{
					var sw = Stopwatch.StartNew();
					int sW = Main.buffScanAreaWidth, sH = Main.buffScanAreaHeight;
					var cells = BiomeZone.Grid(Step, out int gw, out int gh, () => gen != _autoGen || key != _key || Main.gameMenu);
					if (cells == null || key != _key) return;
					_auto = new Grid { Gw = gw, Gh = gh, Cells = cells, Ms = sw.ElapsedMilliseconds, At = DateTime.Now, ScanW = sW, ScanH = sH, Version = (_auto?.Version ?? 0) + 1, SyncFrac = frac };
					_autoDue = DateTime.Now.AddMinutes(5);
				}
				catch (Exception e) { ModContent.GetInstance<BiomeMapSystem>()?.Mod.Logger.Warn("BiomeMap 自动群系算失败: " + e); }
			});
			return _autoTask;
		}

		// 【联机刚进服就算了一遍空白图】(11-28 G5,第 12 条:克刚进世界 /find 神圣地表回「全图没有」,先跑 /biome_map auto 才找得到)。
		// 进世界那一帧就自动算(EnsureLoaded),但联机客户端那时只有身边几块区块,远处(MapSync 全图同步要几秒到几十秒才发完)是空白,
		// 算出来全是"纯净/空",下次自动重算要等 5 分钟。现在记下算的时候同步了多少(Grid.SyncFrac),同步明显变多了/同步完了就再算一遍
		public static double SyncFracNow()
		{
			if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient) return 1;
			try { var (loaded, total) = global::AiTerra.MapSync.Progress(); return total > 0 ? (double)loaded / total : 1; }
			catch { return 1; }
		}

		// 自动图是不是在全图没同步完的时候算的(联机才会)
		public static bool AutoStale(out double fracThen, out double fracNow)
		{
			var g = _auto;
			fracThen = g?.SyncFrac ?? 0; fracNow = SyncFracNow();
			return g == null || g.SyncFrac < 0.98 && fracNow - g.SyncFrac >= 0.02;
		}

		// ---------- 标注 ----------

		static void EnsureArrays()
		{
			int gw = (Main.maxTilesX + Step - 1) / Step, gh = (Main.maxTilesY + Step - 1) / Step;
			if (_base != null && _gw == gw && _gh == gh) return;
			_gw = gw; _gh = gh;
			_base = new uint[gw * gh]; _baseKnown = new byte[gw * gh];
			_probe = new uint[gw * gh]; _probeKnown = new byte[gw * gh];
		}

		// 锁里调:底稿 + 修改 → 新快照
		static void Rebuild()
		{
			EnsureArrays();
			var bits = (uint[])_base.Clone(); var known = (byte[])_baseKnown.Clone();
			foreach (var e in _edits)
			{
				int gx0 = Math.Max(0, (e.X0 - Step / 2 + Step - 1) / Step), gx1 = Math.Min(_gw - 1, (e.X1 - Step / 2) / Step);
				int gy0 = Math.Max(0, (e.Y0 - Step / 2 + Step - 1) / Step), gy1 = Math.Min(_gh - 1, (e.Y1 - Step / 2) / Step);
				for (int gy = gy0; gy <= gy1; gy++)
					for (int gx = gx0; gx <= gx1; gx++)
					{
						int i = gy * _gw + gx;
						if (e.Remove) bits[i] &= ~e.Bits; else bits[i] |= e.Bits;
						known[i] = 1;
					}
			}
			int kc = 0; foreach (var k in known) kc += k;
			_labels = new Labels { Gw = _gw, Gh = _gh, Bits = bits, Known = known, Version = ++_version, KnownCount = kc, Edits = _edits.Count };
		}

		public static int Version => _labels?.Version ?? 0;

		// 框:x0..x1、y0..y1(格,含两头),bits = 这些类;remove = 去掉
		public static int AddBox(int x0, int y0, int x1, int y1, uint bits, bool remove)
		{
			if (x1 < x0) (x0, x1) = (x1, x0);
			if (y1 < y0) (y0, y1) = (y1, y0);
			lock (_gate)
			{
				_edits.Add(new Edit { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Bits = bits & BiomeZone.LabelMask, Remove = remove, T = DateTimeOffset.Now.ToUnixTimeSeconds() });
				Rebuild(); Save();
				return _edits.Count;
			}
		}

		public static bool Undo(out Edit e)
		{
			lock (_gate)
			{
				e = null;
				// 只撤主播(非 AI)的修改;AI 框用 Shift+点删
				int k = _edits.FindLastIndex(x => !x.Ai);
				if (k < 0) return false;
				e = _edits[k]; _edits.RemoveAt(k);
				Rebuild(); Save();
				return true;
			}
		}

		public static List<Edit> Edits() { lock (_gate) return new List<Edit>(_edits); }

		// 删掉 (x, y) 处一个"加上 bit"的框(几个叠着就删最小的);返回删掉的框
		public static Edit DeleteBoxAt(int x, int y, uint bit)
		{
			lock (_gate)
			{
				int best = -1;
				for (int i = 0; i < _edits.Count; i++)
				{
					var e = _edits[i];
					if (e.Remove || (e.Bits & bit) == 0 || !e.Contains(x, y)) continue;
					if (best < 0 || e.Area < _edits[best].Area) best = i;
				}
				if (best < 0) return null;
				var rm = _edits[best];
				_edits.RemoveAt(best);
				Rebuild(); Save();
				return rm;
			}
		}

		// 【框内加密抽查】按原版规则(BiomeZone.Grid,和实测逐点一致)每 step 格算一个点(step=4 时点落在 8 格样点之间),
		// 检查每个"加上"框里每个点是不是真是这一类。回:每类 点数/不符数/有问题的框
		public sealed class BoxCheck { public string Name; public int Boxes, Points, Bad; public List<int[]> BadBoxes = new(); }
		public static (List<BoxCheck> cats, long ms, string err) CheckBoxes(int step)
		{
			var sw = Stopwatch.StartNew();
			if (Main.gameMenu || Main.maxTilesX <= 0) return (null, 0, "不在世界里");
			var cells = BiomeZone.Grid(step, out int gw, out int gh);
			var res = new List<BoxCheck>();
			for (int c = 0; c < BiomeZone.LabelCount; c++) res.Add(new BoxCheck { Name = BiomeZone.Names[c] });
			int Cx(int gx) => Math.Min(gx * step + step / 2, Main.maxTilesX - 1);
			int Cy(int gy) => Math.Min(gy * step + step / 2, Main.maxTilesY - 1);
			var edits = Edits();
			for (int k = 0; k < edits.Count; k++)
			{
				var e = edits[k];
				if (e.Remove) continue;
				int gx0 = Math.Max(0, (e.X0 - step / 2 + step - 1) / step), gx1 = Math.Min(gw - 1, (e.X1 - step / 2) / step);
				int gy0 = Math.Max(0, (e.Y0 - step / 2 + step - 1) / step), gy1 = Math.Min(gh - 1, (e.Y1 - step / 2) / step);
				for (int c = 0; c < BiomeZone.LabelCount; c++)
				{
					uint bit = 1u << c;
					if ((e.Bits & bit) == 0) continue;
					var r = res[c]; r.Boxes++;
					int bad = 0, pts = 0, fx = -1, fy = -1;
					for (int gy = gy0; gy <= gy1; gy++)
						for (int gx = gx0; gx <= gx1; gx++)
						{
							pts++;
							if ((cells[gy * gw + gx] & bit) == 0) { bad++; if (fx < 0) { fx = Cx(gx); fy = Cy(gy); } }
						}
					r.Points += pts; r.Bad += bad;
					if (bad > 0) r.BadBoxes.Add(new[] { k, e.X0, e.Y0, e.X1, e.Y1, bad, pts, fx, fy, e.Ai ? 1 : 0 });
				}
			}
			return (res, sw.ElapsedMilliseconds, null);
		}

		public static Edit DeleteIndex(int i)
		{
			lock (_gate)
			{
				if (i < 0 || i >= _edits.Count) return null;
				var rm = _edits[i]; _edits.RemoveAt(i);
				Rebuild(); Save();
				return rm;
			}
		}

		// 【AI 先画框】(主播 11-22:"你先把框画出来",然后主播改框)。
		// 按实测(或自动)结果,每一类:样点格并成 block×block 的块(块里过半是这一类就算),
		// 反复取剩下的块里面积最大的全满矩形当一个框,直到剩下的都比 minBlocks 小或框数到 maxPerCat。
		// 底稿换成"全图已标、什么都没有",AI 框放在修改列表最前面,主播的修改(非 AI)保留在后面。
		public static string AiBoxes(string source, int block, int minBlocks, int maxPerCat, bool strict = true)
		{
			lock (_gate)
			{
				EnsureArrays();
				uint[] src; byte[] known = null;
				if (source == "auto") { var g = _auto; if (g == null || g.Gw != _gw) return "自动结果还没算好"; src = g.Cells; }
				else { src = _probe; known = _probeKnown; int n = 0; foreach (var k in known) n += k; if (n < known.Length / 2) return "实测还没做完(不到一半),先 probe"; }
				block = Math.Clamp(block, 1, 16);
				int bw = (_gw + block - 1) / block, bh = (_gh + block - 1) / block;
				var boxes = new List<Edit>();
				var perCat = new List<string>();
				long now = DateTimeOffset.Now.ToUnixTimeSeconds();
				for (int c = 0; c < BiomeZone.LabelCount; c++)
				{
					uint bit = 1u << c;
					var m = new bool[bw * bh];
					for (int by = 0; by < bh; by++)
						for (int bx = 0; bx < bw; bx++)
						{
							int on = 0, all = 0;
							for (int gy = by * block; gy < Math.Min(_gh, by * block + block); gy++)
								for (int gx = bx * block; gx < Math.Min(_gw, bx * block + block); gx++)
								{
									int i = gy * _gw + gx;
									if (known != null && known[i] == 0) continue;
									all++; if ((src[i] & bit) != 0) on++;
								}
							bool ok = all > 0 && (strict ? on == all : on * 2 > all);   // 严格(主播 11-22:"框内任意一点必须是指定环境,边缘有余量没关系"):块里每个样点都得是
							// 看人所在那一格背景墙的几类(地牢/神庙/蜂巢/地下沙漠/大理石/花岗岩),样点之间可能夹着一格别的墙:严格时块里每一格的墙都要对
							if (ok && strict && BiomeZone.WallBased(c))
							{
								int x0 = bx * block * Step, y0 = by * block * Step;
								for (int y = y0; ok && y < Math.Min(Main.maxTilesY, y0 + block * Step); y++)
									for (int x = x0; x < Math.Min(Main.maxTilesX, x0 + block * Step); x++)
										if (!BiomeZone.WallOk(c, Main.tile[x, y].WallType)) { ok = false; break; }
							}
							m[by * bw + bx] = ok;
						}
					int made = 0;
					var h = new int[bw];
					var stack = new Stack<int>();
					while (made < maxPerCat)
					{
						// 最大全满矩形(直方图法)
						Array.Clear(h);
						long bestA = 0; int bx0 = 0, by0 = 0, bx1 = 0, by1 = 0;
						for (int by = 0; by < bh; by++)
						{
							for (int bx = 0; bx < bw; bx++) h[bx] = m[by * bw + bx] ? h[bx] + 1 : 0;
							stack.Clear();
							for (int bx = 0; bx <= bw; bx++)
							{
								int cur = bx < bw ? h[bx] : 0;
								while (stack.Count > 0 && h[stack.Peek()] >= cur)
								{
									int top = stack.Pop();
									int ht = h[top];
									if (ht == 0) continue;
									int left = stack.Count > 0 ? stack.Peek() + 1 : 0;
									long a = (long)ht * (bx - left);
									if (a > bestA) { bestA = a; bx0 = left; bx1 = bx - 1; by1 = by; by0 = by - ht + 1; }
								}
								stack.Push(bx);
							}
						}
						if (bestA < minBlocks) break;
						for (int by = by0; by <= by1; by++) for (int bx = bx0; bx <= bx1; bx++) m[by * bw + bx] = false;
						int cell = block * Step;
						boxes.Add(new Edit
						{
							X0 = strict ? CellX(bx0 * block) : bx0 * cell, Y0 = strict ? CellY(by0 * block) : by0 * cell,
							X1 = strict ? CellX(Math.Min(_gw - 1, (bx1 + 1) * block - 1)) : Math.Min(Main.maxTilesX - 1, (bx1 + 1) * cell - 1),
							Y1 = strict ? CellY(Math.Min(_gh - 1, (by1 + 1) * block - 1)) : Math.Min(Main.maxTilesY - 1, (by1 + 1) * cell - 1),   // 严格时边收到最外面的样点上
							Bits = bit, Ai = true, T = now,
						});
						made++;
					}
					if (made > 0) perCat.Add($"{BiomeZone.Names[c]} {made}");
				}
				for (int i = 0; i < _base.Length; i++) { _base[i] = 0; _baseKnown[i] = 1; }
				_baseNote = $"AI 框({(source == "auto" ? "自动" : "实测")},块 {block * Step} 格{(strict ? ",严格" : ",过半")})";
				_edits.RemoveAll(e => e.Ai);
				_edits.InsertRange(0, boxes);
				Rebuild(); Save();
				return $"AI 画了 {boxes.Count} 个框:" + string.Join("、", perCat);
			}
		}

		public static int ClearEdits() { lock (_gate) { int n = _edits.Count; _edits.Clear(); Rebuild(); Save(); return n; } }

		// 底稿换成实测(或自动)结果;修改保留
		public static string BaseFrom(string source)
		{
			lock (_gate)
			{
				EnsureArrays();
				int n = 0;
				if (source == "probe")
				{
					for (int i = 0; i < _base.Length; i++)
					{
						_base[i] = _probe[i] & BiomeZone.LabelMask; _baseKnown[i] = _probeKnown[i]; n += _probeKnown[i];
					}
					_baseNote = $"AI 实测底稿({_probeNote})";
				}
				else if (source == "auto")
				{
					var g = _auto;
					if (g == null || g.Gw != _gw) return "自动结果还没算好";
					for (int i = 0; i < _base.Length; i++) { _base[i] = g.Cells[i] & BiomeZone.LabelMask; _baseKnown[i] = 1; n++; }
					_baseNote = $"AI 自动底稿({g.At:MM-dd HH:mm})";
				}
				else if (source == "none")
				{
					Array.Clear(_base); Array.Clear(_baseKnown);
					_baseNote = "";
				}
				else return "source 只能是 probe / auto / none";
				Rebuild(); Save();
				return $"底稿 {n} 格";
			}
		}

		// ---------- 实测探针(单机,主线程) ----------

		sealed class ProbeJob
		{
			public int Gx0, Gx1, Gy0, Gy1, Stride, Next, Total, Done; public bool IntoBase; public Stopwatch Clock = Stopwatch.StartNew(); public double BudgetMs = 10;
		}
		static ProbeJob _job;
		static string _probeLast = "";
		static int _probeVersion, _probeTicks;
		public static int ProbeVersion => _probeVersion;
		public static uint[] ProbeCopy(out byte[] known)
		{
			lock (_gate) { known = _probeKnown == null ? null : (byte[])_probeKnown.Clone(); return _probe == null ? null : (uint[])_probe.Clone(); }
		}
		public static bool Probing => _job != null;
		public static string ProbeStatus => _job is ProbeJob j ? $"实测中 {j.Done}/{j.Total} 点 用时 {j.Clock.Elapsed.TotalSeconds:0}s" : _probeLast;

		// 区域(格,含两头);stride = 每几个样点测一个(1 = 每 8 格)
		public static string StartProbe(int x0, int y0, int x1, int y1, int stride, bool intoBase, double budgetMs)
		{
			if (Main.netMode != 0) return "实测只在单机测试世界里做(要挪本地玩家)";
			lock (_gate)
			{
				EnsureArrays();
				var j = new ProbeJob
				{
					Gx0 = Math.Clamp(x0 / Step, 0, _gw - 1), Gx1 = Math.Clamp(x1 / Step, 0, _gw - 1),
					Gy0 = Math.Clamp(y0 / Step, 0, _gh - 1), Gy1 = Math.Clamp(y1 / Step, 0, _gh - 1),
					Stride = Math.Max(1, stride), IntoBase = intoBase, BudgetMs = Math.Clamp(budgetMs, 2, 40),
				};
				int nx = (j.Gx1 - j.Gx0) / j.Stride + 1, ny = (j.Gy1 - j.Gy0) / j.Stride + 1;
				j.Total = nx * ny;
				_job = j;
				return $"开始实测 {j.Total} 点";
			}
		}

		public static void StopProbe() { if (_job != null) { _probeLast = $"实测被停下,测了 {_job.Done}/{_job.Total}"; _job = null; } }

		internal static void ProbeTick()
		{
			var j = _job;
			if (j == null) return;
			if (Main.netMode != 0 || Main.gameMenu) { StopProbe(); return; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) return;
			var pos = p.position; var vel = p.velocity; var scr = Main.screenPosition;
			var sw = Stopwatch.StartNew();
			int nx = (j.Gx1 - j.Gx0) / j.Stride + 1;
			var half = new Vector2(Main.screenWidth, Main.screenHeight) / 2f;
			try
			{
				while (j.Done < j.Total && sw.Elapsed.TotalMilliseconds < j.BudgetMs)
				{
					int gx = j.Gx0 + (j.Done % nx) * j.Stride, gy = j.Gy0 + (j.Done / nx) * j.Stride;
					int cx = CellX(gx), cy = CellY(gy);
					var center = new Vector2(cx * 16 + 8, cy * 16 + 8);
					p.position = center - new Vector2(p.width / 2f, p.height / 2f);
					Main.screenPosition = center - half;
					p.ForceUpdateBiomes();
					uint b = BiomeZone.FromPlayer(p);
					int i = gy * _gw + gx;
					_probe[i] = b; _probeKnown[i] = 1;
					j.Done++;
				}
			}
			finally
			{
				p.position = pos; p.velocity = vel; Main.screenPosition = scr;
				p.ForceUpdateBiomes();
			}
			if (++_probeTicks % 30 == 0) _probeVersion++;
			if (j.Done >= j.Total)
			{
				_job = null; _probeVersion++;
				lock (_gate)
				{
					_probeNote = $"{DateTime.Now:MM-dd HH:mm} 实测 {j.Total} 点,扫描框 {Main.buffScanAreaWidth}×{Main.buffScanAreaHeight},用时 {j.Clock.Elapsed.TotalSeconds:0}s";
					_probeLast = "实测完成:" + _probeNote;
					if (j.IntoBase)
					{
						for (int i = 0; i < _base.Length; i++)
							if (_probeKnown[i] != 0) { _base[i] = _probe[i] & BiomeZone.LabelMask; _baseKnown[i] = 1; }
						_baseNote = $"AI 实测底稿({_probeNote})";
						Rebuild();
					}
					Save();
				}
			}
		}

		// 实测结果(没测过返回 false)
		public static bool TryProbe(int x, int y, out uint bits)
		{
			lock (_gate)
			{
				bits = 0;
				if (_probe == null) return false;
				int i = Gy(y) * _gw + Gx(x);
				if (_probeKnown[i] == 0) return false;
				bits = _probe[i]; return true;
			}
		}

		// ---------- 打分 ----------

		public sealed class CatScore
		{
			public string Key, Name; public int Truth, Auto, Both, Miss, Extra, Cells;
			public List<int[]> MissSpans = new(), ExtraSpans = new();   // [x0,y0,x1,y1,格数]
		}

		// truth:"label"(主播标注)或 "probe"(实测);和自动比。只比 truth 有值的格
		public static (int cells, int exact, List<CatScore> cats, string err) Compare(string truthKind, int topSpans = 5)
		{
			var g = _auto;
			if (g == null) return (0, 0, null, "自动结果还没算好");
			uint[] tb; byte[] tk;
			if (truthKind == "probe") lock (_gate) { if (_probe == null) return (0, 0, null, "没实测过"); tb = (uint[])_probe.Clone(); tk = (byte[])_probeKnown.Clone(); }
			else { var l = _labels; if (l == null) return (0, 0, null, "没有标注"); tb = l.Bits; tk = l.Known; }
			if (tb.Length != g.Cells.Length) return (0, 0, null, "格子大小对不上(世界变了?)");
			int cells = 0, exact = 0;
			var cats = new List<CatScore>();
			for (int c = 0; c < BiomeZone.LabelCount; c++) cats.Add(new CatScore { Key = BiomeZone.Keys[c], Name = BiomeZone.Names[c] });
			for (int i = 0; i < tb.Length; i++)
			{
				if (tk[i] == 0) continue;
				cells++;
				uint t = tb[i] & BiomeZone.LabelMask, a = g.Cells[i] & BiomeZone.LabelMask;
				if (t == a) exact++;
				for (int c = 0; c < BiomeZone.LabelCount; c++)
				{
					bool tt = (t & (1u << c)) != 0, aa = (a & (1u << c)) != 0;
					var s = cats[c];
					s.Cells++;
					if (tt) s.Truth++; if (aa) s.Auto++;
					if (tt && aa) s.Both++; else if (tt) s.Miss++; else if (aa) s.Extra++;
				}
			}
			// 错的地方连成片,报最大的几片
			for (int c = 0; c < BiomeZone.LabelCount; c++)
			{
				var s = cats[c];
				if (s.Miss > 0) s.MissSpans = Blobs(g.Gw, g.Gh, i => tk[i] != 0 && (tb[i] & (1u << c)) != 0 && (g.Cells[i] & (1u << c)) == 0, topSpans);
				if (s.Extra > 0) s.ExtraSpans = Blobs(g.Gw, g.Gh, i => tk[i] != 0 && (tb[i] & (1u << c)) == 0 && (g.Cells[i] & (1u << c)) != 0, topSpans);
			}
			return (cells, exact, cats, null);
		}

		static List<int[]> Blobs(int gw, int gh, Func<int, bool> bad, int top)
		{
			var seen = new bool[gw * gh];
			var all = new List<int[]>();
			var q = new Queue<int>();
			for (int s = 0; s < seen.Length; s++)
			{
				if (seen[s] || !bad(s)) continue;
				int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1, n = 0;
				seen[s] = true; q.Enqueue(s);
				while (q.Count > 0)
				{
					int i = q.Dequeue(); n++;
					int gx = i % gw, gy = i / gw;
					x0 = Math.Min(x0, gx); x1 = Math.Max(x1, gx); y0 = Math.Min(y0, gy); y1 = Math.Max(y1, gy);
					void Try(int nx, int ny) { if (nx < 0 || ny < 0 || nx >= gw || ny >= gh) return; int k = ny * gw + nx; if (!seen[k] && bad(k)) { seen[k] = true; q.Enqueue(k); } }
					Try(gx - 1, gy); Try(gx + 1, gy); Try(gx, gy - 1); Try(gx, gy + 1);
				}
				all.Add(new[] { x0 * Step, y0 * Step, x1 * Step + Step - 1, y1 * Step + Step - 1, n });
			}
			all.Sort((a, b) => b[4].CompareTo(a[4]));
			if (all.Count > top) all.RemoveRange(top, all.Count - top);
			return all;
		}

		// ---------- 存读 ----------

		static string KeyOf() => Main.worldName + "|" + Main.worldID;

		static string PathOf()
		{
			var sb = new StringBuilder();
			foreach (char c in Main.worldName ?? "")
				sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c == ' ' ? '_' : c);
			string name = sb.Length > 0 ? sb.ToString() : "world";
			return Path.Combine(Main.SavePath, "AiTerraBiome", $"{name}_{Main.worldID}.json");
		}

		static string Pack(uint[] a)
		{
			var bytes = new byte[a.Length * 4];
			Buffer.BlockCopy(a, 0, bytes, 0, bytes.Length);
			return Pack(bytes);
		}
		static string Pack(byte[] bytes)
		{
			using var ms = new MemoryStream();
			using (var gz = new GZipStream(ms, CompressionLevel.Optimal)) gz.Write(bytes, 0, bytes.Length);
			return Convert.ToBase64String(ms.ToArray());
		}
		static byte[] UnpackBytes(string s)
		{
			using var ms = new MemoryStream(Convert.FromBase64String(s));
			using var gz = new GZipStream(ms, CompressionMode.Decompress);
			using var o = new MemoryStream();
			gz.CopyTo(o);
			return o.ToArray();
		}
		static uint[] UnpackUInts(string s)
		{
			var b = UnpackBytes(s);
			var a = new uint[b.Length / 4];
			Buffer.BlockCopy(b, 0, a, 0, a.Length * 4);
			return a;
		}

		// 锁里调
		static void Save()
		{
			if (string.IsNullOrEmpty(_file)) return;
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(_file));
				using var fs = new FileStream(_file + ".tmp", FileMode.Create);
				using (var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
				{
					w.WriteStartObject();
					w.WriteString("world", Main.worldName ?? ""); w.WriteNumber("world_id", Main.worldID);
					w.WriteNumber("step", Step); w.WriteNumber("gw", _gw); w.WriteNumber("gh", _gh);
					w.WriteString("base_note", _baseNote); w.WriteString("probe_note", _probeNote);
					w.WriteStartArray("edits");
					foreach (var e in _edits)
					{
						w.WriteStartObject();
						w.WriteNumber("x0", e.X0); w.WriteNumber("y0", e.Y0); w.WriteNumber("x1", e.X1); w.WriteNumber("y1", e.Y1);
						w.WriteStartArray("biomes"); foreach (var k in BiomeZone.KeysOf(e.Bits)) w.WriteStringValue(k); w.WriteEndArray();
						w.WriteBoolean("remove", e.Remove); w.WriteNumber("t", e.T); if (e.Ai) w.WriteBoolean("ai", true);
						w.WriteEndObject();
					}
					w.WriteEndArray();
					w.WriteString("base", Pack(_base)); w.WriteString("base_known", Pack(_baseKnown));
					w.WriteString("probe", Pack(_probe)); w.WriteString("probe_known", Pack(_probeKnown));
					w.WriteEndObject();
				}
				fs.Close();
				File.Copy(_file + ".tmp", _file, true);
				File.Delete(_file + ".tmp");
			}
			catch (Exception e) { _loadNote = "存档失败: " + e.Message; }
		}

		// 主线程每帧调:换了世界就换文件读
		internal static void EnsureLoaded()
		{
			if (Main.gameMenu || string.IsNullOrEmpty(Main.worldName) || Main.maxTilesX <= 0) return;
			string key = KeyOf();
			if (key == _key)
			{
				if (DateTime.Now > _autoDue && !AutoBusy) { _autoDue = DateTime.MaxValue; RefreshAuto(); }
				// 11-28 G5:联机客户端进服时算的那遍是空白图;全图同步又多了 25% 或者同步完了就重算(每 2 秒看一次)
				else if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient && Main.GameUpdateCount % 120 == 0 && !AutoBusy && _auto is { } ag && ag.SyncFrac < 0.98)
				{
					double now = SyncFracNow();
					if (now >= 0.98 || now - ag.SyncFrac >= 0.25) RefreshAuto();
				}
				return;
			}
			lock (_gate)
			{
				_key = key; _file = PathOf(); _loadNote = "";
				_base = null; EnsureArrays(); _edits.Clear(); _baseNote = ""; _probeNote = "";
				_auto = null; _job = null;
				if (File.Exists(_file))
				{
					try
					{
						using var doc = JsonDocument.Parse(File.ReadAllText(_file));
						var r = doc.RootElement;
						if (r.GetProperty("gw").GetInt32() == _gw && r.GetProperty("gh").GetInt32() == _gh && r.GetProperty("step").GetInt32() == Step)
						{
							_base = UnpackUInts(r.GetProperty("base").GetString()); _baseKnown = UnpackBytes(r.GetProperty("base_known").GetString());
							_probe = UnpackUInts(r.GetProperty("probe").GetString()); _probeKnown = UnpackBytes(r.GetProperty("probe_known").GetString());
							_baseNote = r.TryGetProperty("base_note", out var bn) ? bn.GetString() : "";
							_probeNote = r.TryGetProperty("probe_note", out var pn) ? pn.GetString() : "";
							foreach (var e in r.GetProperty("edits").EnumerateArray())
							{
								uint bits = 0;
								foreach (var k in e.GetProperty("biomes").EnumerateArray()) { int bi = BiomeZone.ParseBit(k.GetString()); if (bi >= 0) bits |= 1u << bi; }
								_edits.Add(new Edit
								{
									X0 = e.GetProperty("x0").GetInt32(), Y0 = e.GetProperty("y0").GetInt32(), X1 = e.GetProperty("x1").GetInt32(), Y1 = e.GetProperty("y1").GetInt32(),
									Bits = bits, Remove = e.TryGetProperty("remove", out var rm) && rm.GetBoolean(), T = e.TryGetProperty("t", out var t) ? t.GetInt64() : 0,
									Ai = e.TryGetProperty("ai", out var ai) && ai.ValueKind == JsonValueKind.True,
								});
							}
							_loadNote = $"读回 {_edits.Count} 笔修改";
						}
						else _loadNote = "存档格子大小对不上,没读";
					}
					catch (Exception e) { _loadNote = "读档失败: " + e.Message; _base = null; EnsureArrays(); _edits.Clear(); }
				}
				Rebuild();
			}
			BiomeZone.RefreshSwitches();
			RefreshAuto();
		}

		internal static void Unload()
		{
			lock (_gate) { _key = ""; _file = ""; _base = null; _probe = null; _edits.Clear(); _labels = null; _auto = null; _job = null; _autoGen++; }
		}
	}

	public class BiomeMapSystem : ModSystem
	{
		public override void PostUpdateEverything()
		{
			if (Main.dedServ) return;
			if (Main.GameUpdateCount % 60 == 0 || Main.gameMenu) BiomeZone.RefreshSwitches();
			BiomeMap.EnsureLoaded();
			BiomeMap.ProbeTick();
		}
		public override void OnWorldUnload() => BiomeMap.Unload();
	}
}
