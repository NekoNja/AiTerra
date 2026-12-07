using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra.Nav.Game
{
    // 【人工地表线】(11-22 主播:"自动判断地表太片面,前期我人工帮忙画一条地表线,走廊和钩跑都按它")。
    // 出生点→地牢那趟,粗格走廊把航点放进悬空土石(4665~4790)、山下洞道(4400~4700)、活树树冠:自动地面线
    // (CorridorField.GroundRows 从上往下找第一块实心)在这些地方要么认成了土石顶、要么认成了洞底。
    // 主播沿想走的地表打点,这里存成几段折线:每段一串 (列, 行) 点,段内相邻两点之间按列线性插值,段与段之间不连。
    //
    // 行 = 地面那一格(人站在它上面,和 GroundRows 给的"第一块实心"同一个口径;/surface_line here 取的就是脚下那格)。
    // 按世界存一个 json:<SavePath>/AiTerraSurface/<世界名>_<worldID>.json,改一次存一次,进世界读回来。
    //
    // 线程:写只在 _gate 锁里做(HTTP 线程、主线程),每次写完整个换一份只读快照;读(TryRow)不加锁,
    // 拿到哪份快照就用哪份,钩跑的后台预算线程随便调
    public static class ManualSurface
    {
        // 只读快照:每段 X 升序、同列只留一个点
        sealed class Snap
        {
            public static readonly Snap Empty = new(Array.Empty<int[]>(), Array.Empty<int[]>());
            public readonly int[][] Xs, Ys;
            public readonly int Points;
            public Snap(int[][] xs, int[][] ys)
            {
                Xs = xs; Ys = ys;
                foreach (var s in xs) Points += s.Length;
            }
        }

        static volatile Snap _snap = Snap.Empty;
        static readonly object _gate = new();
        // 可写副本(锁里改):每段一串点,按加入顺序存,出快照时排序去重
        static readonly List<List<Point>> _segs = new();
        static string _file = "", _key = "";
        static string _loadNote = "";

        public static int Points => _snap.Points;
        public static int Segments => _snap.Xs.Length;
        public static string FilePath { get { lock (_gate) return _file; } }
        public static string LoadNote { get { lock (_gate) return _loadNote; } }

        // 这一列有人工线就给出插值行(地面那一格的行号)。几段在同一列重叠时后画的那段优先
        public static bool TryRow(int col, out int row)
        {
            var s = _snap;
            for (int i = s.Xs.Length - 1; i >= 0; i--)
                if (RowIn(s.Xs[i], s.Ys[i], col, out row)) return true;
            row = -1;
            return false;
        }

        // [x0,x1] 这些列里人工线最高(行号最小)的那一行。走廊采样用:线画在山顶上,采样上边要够得着
        public static bool MinRow(int x0, int x1, out int row)
        {
            var s = _snap;
            row = int.MaxValue;
            // 折线在区间里的最高点只会落在区间内的折点或区间两头
            for (int i = 0; i < s.Xs.Length; i++)
            {
                var xs = s.Xs[i]; var ys = s.Ys[i];
                for (int k = 0; k < xs.Length; k++)
                    if (xs[k] >= x0 && xs[k] <= x1) row = Math.Min(row, ys[k]);
                if (RowIn(xs, ys, x0, out int r0)) row = Math.Min(row, r0);
                if (RowIn(xs, ys, x1, out int r1)) row = Math.Min(row, r1);
            }
            if (row == int.MaxValue) { row = -1; return false; }
            return true;
        }

        static bool RowIn(int[] xs, int[] ys, int col, out int row)
        {
            row = -1;
            if (xs.Length == 0 || col < xs[0] || col > xs[xs.Length - 1]) return false;
            int k = Array.BinarySearch(xs, col);
            if (k >= 0) { row = ys[k]; return true; }
            int hi = ~k, lo = hi - 1;   // xs[lo] < col < xs[hi]
            int dx = xs[hi] - xs[lo];
            row = ys[lo] + (int)Math.Round((ys[hi] - ys[lo]) * (double)(col - xs[lo]) / dx);
            return true;
        }

        // ---------- 写 ----------

        // 往当前段(最后一段)追加点;newSegment = 先另起一段
        public static void Add(IEnumerable<Point> pts, bool newSegment)
        {
            lock (_gate)
            {
                if (newSegment || _segs.Count == 0) _segs.Add(new List<Point>());
                _segs[^1].AddRange(pts);
                Commit();
            }
        }

        // 最后一段的列范围(没有点返回 false)。大地图点击用:离它太远就自动另起一段
        public static bool LastSegmentRange(out int min, out int max)
        {
            lock (_gate)
            {
                min = int.MaxValue; max = int.MinValue;
                if (_segs.Count == 0 || _segs[^1].Count == 0) return false;
                foreach (var p in _segs[^1]) { min = Math.Min(min, p.X); max = Math.Max(max, p.X); }
                return true;
            }
        }

        // 结束当前段:下一个点另起一段(中间不连)
        public static void Break()
        {
            lock (_gate)
            {
                if (_segs.Count > 0 && _segs[^1].Count > 0) _segs.Add(new List<Point>());
                Commit();
            }
        }

        // 撤掉最后加的那个点
        public static bool Undo(out Point removed)
        {
            lock (_gate)
            {
                removed = default;
                while (_segs.Count > 0 && _segs[^1].Count == 0) _segs.RemoveAt(_segs.Count - 1);
                if (_segs.Count == 0) return false;
                var last = _segs[^1];
                removed = last[^1];
                last.RemoveAt(last.Count - 1);
                if (last.Count == 0) _segs.RemoveAt(_segs.Count - 1);
                Commit();
                return true;
            }
        }

        // 擦掉 [x0,x1] 列里的点(画错一截重画)。返回擦了几个
        public static int Erase(int x0, int x1)
        {
            lock (_gate)
            {
                int n = 0;
                foreach (var s in _segs) n += s.RemoveAll(p => p.X >= x0 && p.X <= x1);
                _segs.RemoveAll(s => s.Count == 0);
                Commit();
                return n;
            }
        }

        // 擦掉离 (x,y) 最近、距离不超过 maxDist 格的那个点(大地图上 Shift+点)
        public static bool RemoveNearest(int x, int y, float maxDist, out Point removed)
        {
            lock (_gate)
            {
                removed = default;
                int bs = -1, bk = -1; float best = maxDist * maxDist;
                for (int s = 0; s < _segs.Count; s++)
                    for (int k = 0; k < _segs[s].Count; k++)
                    {
                        float dx = _segs[s][k].X - x, dy = _segs[s][k].Y - y, d = dx * dx + dy * dy;
                        if (d <= best) { best = d; bs = s; bk = k; }
                    }
                if (bs < 0) return false;
                removed = _segs[bs][bk];
                _segs[bs].RemoveAt(bk);
                if (_segs[bs].Count == 0) _segs.RemoveAt(bs);
                Commit();
                return true;
            }
        }

        public static void Clear()
        {
            lock (_gate) { _segs.Clear(); Commit(); }
        }

        // 给 /surface_line list:每段排好序的点
        public static List<int[][]> Dump()
        {
            var s = _snap;
            var o = new List<int[][]>();
            for (int i = 0; i < s.Xs.Length; i++)
            {
                var seg = new int[s.Xs[i].Length][];
                for (int k = 0; k < seg.Length; k++) seg[k] = new[] { s.Xs[i][k], s.Ys[i][k] };
                o.Add(seg);
            }
            return o;
        }

        // 锁里调:出新快照、存盘、亮一会儿线
        // 每改一次 +1(大地图统计按它重算)
        public static int Version => _version;
        static volatile int _version;

        static void Commit()
        {
            _version++;
            _snap = Build(_segs);
            Save();
            ManualSurfaceSystem.Flash();
        }

        static Snap Build(List<List<Point>> segs)
        {
            var xs = new List<int[]>(); var ys = new List<int[]>();
            foreach (var seg in segs)
            {
                if (seg.Count == 0) continue;
                // 同列后加的覆盖先加的(走回头路重打一个点 = 改那一列)
                var byX = new SortedDictionary<int, int>();
                foreach (var p in seg) byX[p.X] = p.Y;
                var a = new int[byX.Count]; var b = new int[byX.Count];
                int k = 0;
                foreach (var kv in byX) { a[k] = kv.Key; b[k] = kv.Value; k++; }
                xs.Add(a); ys.Add(b);
            }
            return new Snap(xs.ToArray(), ys.ToArray());
        }

        // ---------- 存盘 ----------

        static string KeyOf() => Main.worldName + "|" + Main.worldID;

        static string PathOf()
        {
            var sb = new StringBuilder();
            foreach (char c in Main.worldName ?? "")
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c == ' ' ? '_' : c);
            string name = sb.Length > 0 ? sb.ToString() : "world";
            return Path.Combine(Main.SavePath, "AiTerraSurface", $"{name}_{Main.worldID}.json");
        }

        // 主线程每帧调:进了另一个世界(或联机客户端世界名刚同步过来)就换文件读
        internal static void EnsureLoaded()
        {
            if (Main.gameMenu || string.IsNullOrEmpty(Main.worldName)) return;
            string key = KeyOf();
            if (key == _key) return;
            lock (_gate)
            {
                if (key == _key) return;   // HTTP 线程和主线程同时进来
                _key = key;
                _file = PathOf();
                _segs.Clear();
                _loadNote = "";
                try
                {
                    if (File.Exists(_file))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(_file));
                        if (doc.RootElement.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
                            foreach (var seg in segs.EnumerateArray())
                            {
                                var list = new List<Point>();
                                foreach (var p in seg.EnumerateArray())
                                    if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
                                        list.Add(new Point(p[0].GetInt32(), p[1].GetInt32()));
                                if (list.Count > 0) _segs.Add(list);
                            }
                        _loadNote = $"读回 {_segs.Count} 段";
                    }
                    else _loadNote = "没有存档";
                }
                catch (Exception e) { _loadNote = "读取失败: " + e.Message; _segs.Clear(); }
                _snap = Build(_segs);
                _version++;
            }
        }

        internal static void Unload()
        {
            lock (_gate) { _key = ""; _file = ""; _segs.Clear(); _snap = Snap.Empty; }
        }

        static void Save()
        {
            if (string.IsNullOrEmpty(_file)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                var sb = new StringBuilder();
                sb.Append("{\"world\":").Append(JsonSerializer.Serialize(Main.worldName ?? ""))
                  .Append(",\"world_id\":").Append(Main.worldID)
                  .Append(",\"saved\":\"").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append('"')
                  .Append(",\"segments\":[");
                for (int i = 0; i < _segs.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("\n  [");
                    for (int k = 0; k < _segs[i].Count; k++)
                    {
                        if (k > 0) sb.Append(',');
                        sb.Append('[').Append(_segs[i][k].X).Append(',').Append(_segs[i][k].Y).Append(']');
                    }
                    sb.Append(']');
                }
                sb.Append("\n]}\n");
                string tmp = _file + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(_file)) File.Replace(tmp, _file, null);
                else File.Move(tmp, _file);
            }
            catch { }   // 存不上不能影响游戏;list 里能看到点还在内存
        }
    }

    // 读档/卸载 + 在世界里画出这条线。
    // 平时不画(直播画面别多一条线),改一次线亮 FlashFrames 帧;/surface_line {"op":"vis","on":true} 常亮
    public class ManualSurfaceSystem : ModSystem
    {
        public static volatile bool Show;
        const int FlashFrames = 60 * 60;
        static volatile int _flash;

        public static void Flash() => _flash = FlashFrames;

        public override void OnWorldUnload() => ManualSurface.Unload();

        public override void PostUpdateEverything()
        {
            ManualSurface.EnsureLoaded();
            if (_flash > 0) _flash--;
        }

        public override void PostDrawTiles()
        {
            if (!Show && _flash <= 0) return;
            if (!PathVisSystem.Enabled || Main.dedServ) return;
            var dump = ManualSurface.Dump();
            if (dump.Count == 0) return;
            var px = Terraria.GameContent.TextureAssets.MagicPixel.Value;
            var sb = Main.spriteBatch;
            sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.LinearClamp,
                DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);
            int c0 = (int)(Main.screenPosition.X / 16f) - 2, c1 = c0 + Main.screenWidth / 16 + 4;
            var line = new Color(255, 200, 40) * 0.85f;
            var dot = new Color(255, 90, 30) * 0.95f;
            foreach (var seg in dump)
            {
                // 线:每列画一小段横条,贴在地面格的上沿(人脚踩的位置)
                for (int k = 0; k + 1 < seg.Length; k++)
                {
                    int xa = seg[k][0], ya = seg[k][1], xb = seg[k + 1][0], yb = seg[k + 1][1];
                    for (int x = Math.Max(xa, c0); x <= Math.Min(xb, c1); x++)
                    {
                        int y = ya + (int)Math.Round((yb - ya) * (double)(x - xa) / Math.Max(1, xb - xa));
                        float sx = x * 16f - Main.screenPosition.X, sy = y * 16f - Main.screenPosition.Y;
                        if (sy < -16 || sy > Main.screenHeight + 16) continue;
                        sb.Draw(px, new Rectangle((int)sx, (int)sy - 2, 16, 4), line);
                    }
                }
                foreach (var p in seg)
                {
                    if (p[0] < c0 || p[0] > c1) continue;
                    float sx = p[0] * 16f - Main.screenPosition.X, sy = p[1] * 16f - Main.screenPosition.Y;
                    if (sy < -16 || sy > Main.screenHeight + 16) continue;
                    sb.Draw(px, new Rectangle((int)sx + 4, (int)sy - 4, 8, 8), dot);
                }
            }
            sb.End();
        }
    }
}
