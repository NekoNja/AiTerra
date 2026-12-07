using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.ModLoader;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【寻路校准】(11-23 主播:"关于寻路方面我希望也有一个可视化,可编辑帮忙校准的一个模块……agent 给我几个长距离寻路点(尤其是地下),
    // 然后我来看以及判断并且帮忙纠正")。两样东西,按世界存:
    //   题目(CalibProblem):起点/终点,每次规划(PlanRec,走廊粗格路线+航点)和实跑(RunRec,人实际走过的轨迹+走法+失败点)都记在题目下
    //   校准(CalibItem):主播在大地图上画的三种标记,走廊规划(CorridorPlanner)按它加权:
    //     prefer 偏好路线(折线,两边 Width 格内的粗格代价 × PreferMul)  —— "这里该走这边"
    //     dig    该挖(折线,两边 Width 格内:实心/窄格代价 × DigMul,别的 × PreferMul)—— "这里该挖"
    //     avoid  禁行框(矩形,框里的粗格每进一格 + AvoidAdd)            —— "这里不能走"(不判死:目标就在框里还进得去)
    // 只改走廊(粗格、远路),nav2 局部规划不看;钩跑/巡航照旧按走廊航点走。
    //
    // 线程:校准的读(走廊 Capture 在后台线程)拿只读快照 _items,写在主线程(HTTP 走 OnMain)整个换一份。
    // 题目只在主线程读写(大地图画、跑题状态机、HTTP 都走 OnMain),后台规划算完扔回主线程再挂上去
    public sealed class CalibItem
    {
        public int Id;
        public string Kind = "prefer";   // prefer / dig / avoid
        public int[][] Pts = Array.Empty<int[]>();   // 折线点(tile);avoid = 两个对角
        public int Width;
        public string Note = "";
        public string By = "";           // 主播 / agent
        public string At = "";
        public CalibItem Clone() => new() { Id = Id, Kind = Kind, Pts = Array.ConvertAll(Pts, p => (int[])p.Clone()), Width = Width, Note = Note, By = By, At = At };
    }

    public sealed class PlanRec
    {
        public bool Calib;            // 这次规划用没用校准
        public bool Found;
        public string Reason = "";
        public double Ms;
        public float Cost;
        public int Expanded, Widen, DigCells, CalibCells;
        public int[][] Cells = Array.Empty<int[]>();       // 粗格路线:[格心 x, 格心 y, 走法]
        public int[][] Waypoints = Array.Empty<int[]>();
        public int[] KindCells = new int[NavCalib.KindCount];   // 每种走法多少粗格
        public string Note = "";
        public string At = "";
    }

    public sealed class RunRec
    {
        public bool Calib;
        public string State = "";     // arrived / failed / cancelled / timeout / died
        public string Reason = "", Detail = "";
        public double Seconds;        // 游戏时间(帧/60)
        public double WallSeconds;
        public int Replans, CorridorReplans;
        public int[] Start = Array.Empty<int>();
        public List<int[]> Track = new();     // [x, 脚那一行, 走法]
        public List<CalibMark> Marks = new(); // 重规划点、失败点
        public string At = "";
    }

    public sealed class CalibMark
    {
        public int X, Y;
        public string Type = "";   // replan / fail / end
        public string Text = "";
    }

    public sealed class CalibProblem
    {
        public int Id;
        public string Name = "";
        public int Fx, Fy, Tx, Ty;   // 脚站的那一格(和 /teleport、/nav2/go 同一口径)
        public string By = "";
        public string At = "";
        public List<PlanRec> Plans = new();
        public List<RunRec> Runs = new();
        public PlanRec LastPlan(bool calib) { for (int i = Plans.Count - 1; i >= 0; i--) if (Plans[i].Calib == calib) return Plans[i]; return null; }
        public RunRec LastRun(bool calib) { for (int i = Runs.Count - 1; i >= 0; i--) if (Runs[i].Calib == calib) return Runs[i]; return null; }
    }

    public static class NavCalib
    {
        // 走法编码(规划和实跑共用,大地图按它上色)
        public const int KWalk = 0, KJump = 1, KFall = 2, KHook = 3, KDig = 4, KBuild = 5, KFly = 6, KRope = 7, KSwim = 8, KOther = 9, KindCount = 10;
        public static readonly string[] KindNames = { "走", "跳/爬", "落", "钩", "挖", "搭", "飞", "绳", "游/浮", "其他" };

        // 加权(走廊代价单位 ≈ 走一格平地;挖穿一个实心粗格 80,地下再 ×2.5)
        public const float PreferMul = 0.4f, DigMul = 0.06f, AvoidAdd = 400f;   // 该挖:实心粗格 80 → 约 5,和走平地(4)差不多(11-23 实测 0.15 时挖穿还是走路的 3 倍,地下 14 行外的该挖线不走)
        public const int PreferWidth = 8, DigWidth = 4;

        // /nav_calib {"op":"enable","on":false}:走廊不看校准(对比用)
        public static volatile bool Enabled = true;

        static volatile CalibItem[] _items = Array.Empty<CalibItem>();
        public static CalibItem[] Items => _items;
        static readonly List<CalibItem[]> _undo = new();
        static int _nextItem = 1, _nextProblem = 1;
        public static readonly List<CalibProblem> Problems = new();
        public static int Version;          // 校准或题目一改就 +1(大地图按它重建显示)
        static string _key = "", _dir = "", _name = "";
        public static string LoadNote = "";
        public static string CalibFile => _dir.Length == 0 ? "" : Path.Combine(_dir, _name + ".calib.json");
        public static string ProblemFile => _dir.Length == 0 ? "" : Path.Combine(_dir, _name + ".problems.json");

        static readonly JsonSerializerOptions J = new() { IncludeFields = true, WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static string KindOfItem(string k) => k switch { "prefer" => "偏好路线", "dig" => "该挖", "avoid" => "禁行框", _ => k };

        // ---------- 走廊加权(后台线程调) ----------

        // 给一张粗格网格算每格的代价乘数/加数。没有校准盖到这张网格返回 false(数组为 null)
        public static bool Build(int x0, int y0, int cols, int rows, CoarseCell[] cells, bool? use, out float[] mul, out float[] add, out int touched)
        {
            mul = null; add = null; touched = 0;
            if (!(use ?? Enabled)) return false;
            var items = _items;
            if (items.Length == 0) return false;
            int cell = CoarseGrid.Cell;
            foreach (var it in items)
            {
                if (it.Pts.Length == 0) continue;
                if (it.Kind == "avoid")
                {
                    if (it.Pts.Length < 2) continue;
                    int ax0 = Math.Min(it.Pts[0][0], it.Pts[1][0]), ax1 = Math.Max(it.Pts[0][0], it.Pts[1][0]);
                    int ay0 = Math.Min(it.Pts[0][1], it.Pts[1][1]), ay1 = Math.Max(it.Pts[0][1], it.Pts[1][1]);
                    int cx0 = Math.Max(0, (ax0 - x0) / cell), cx1 = Math.Min(cols - 1, (ax1 - x0) / cell);
                    int cy0 = Math.Max(0, (ay0 - y0) / cell), cy1 = Math.Min(rows - 1, (ay1 - y0) / cell);
                    if (ax1 < x0 || ay1 < y0 || cx0 > cx1 || cy0 > cy1) continue;
                    for (int cy = cy0; cy <= cy1; cy++)
                        for (int cx = cx0; cx <= cx1; cx++)
                        {
                            // 格心在框里才算(框边压一点不算)
                            int tx = x0 + cx * cell + cell / 2, ty = y0 + cy * cell + cell / 2;
                            if (tx < ax0 || tx > ax1 || ty < ay0 || ty > ay1) continue;
                            Ensure(ref mul, ref add, cols * rows);
                            int i = cy * cols + cx;
                            if (add[i] == 0f && mul[i] == 1f) touched++;
                            add[i] += AvoidAdd;
                        }
                    continue;
                }
                bool dig = it.Kind == "dig";
                float w = it.Width > 0 ? it.Width : dig ? DigWidth : PreferWidth;
                for (int k = 0; k < it.Pts.Length; k++)
                {
                    var a = it.Pts[k]; var b = k + 1 < it.Pts.Length ? it.Pts[k + 1] : a;
                    if (k + 1 == it.Pts.Length && it.Pts.Length > 1) break;
                    int sx0 = (int)(Math.Min(a[0], b[0]) - w), sx1 = (int)(Math.Max(a[0], b[0]) + w);
                    int sy0 = (int)(Math.Min(a[1], b[1]) - w), sy1 = (int)(Math.Max(a[1], b[1]) + w);
                    int cx0 = Math.Max(0, (sx0 - x0) / cell), cx1 = Math.Min(cols - 1, (sx1 - x0) / cell);
                    int cy0 = Math.Max(0, (sy0 - y0) / cell), cy1 = Math.Min(rows - 1, (sy1 - y0) / cell);
                    if (sx1 < x0 || sy1 < y0) continue;
                    for (int cy = cy0; cy <= cy1; cy++)
                        for (int cx = cx0; cx <= cx1; cx++)
                        {
                            float tx = x0 + cx * cell + cell / 2f, ty = y0 + cy * cell + cell / 2f;
                            if (SegDist(tx, ty, a[0], a[1], b[0], b[1]) > w + cell / 2f) continue;
                            Ensure(ref mul, ref add, cols * rows);
                            int i = cy * cols + cx;
                            var c = cells[i];
                            float m = dig && (c.Air < 6) ? DigMul : PreferMul;
                            if (add[i] == 0f && mul[i] == 1f) touched++;
                            if (m < mul[i]) mul[i] = m;
                        }
                }
            }
            return mul != null;
        }

        static void Ensure(ref float[] mul, ref float[] add, int n)
        {
            if (mul != null) return;
            mul = new float[n]; add = new float[n];
            Array.Fill(mul, 1f);
        }

        public static float SegDist(float px, float py, float ax, float ay, float bx, float by)
        {
            float dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
            float t = l2 <= 0f ? 0f : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0f, 1f);
            float qx = ax + t * dx - px, qy = ay + t * dy - py;
            return MathF.Sqrt(qx * qx + qy * qy);
        }

        // ---------- 校准编辑(主线程) ----------

        static void Push()
        {
            _undo.Add(_items);
            if (_undo.Count > 100) _undo.RemoveAt(0);
        }

        static void Commit(CalibItem[] next)
        {
            _items = next;
            Version++;
            SaveCalib();
        }

        public static CalibItem Add(string kind, int[][] pts, int width, string note, string by)
        {
            var it = new CalibItem { Id = _nextItem++, Kind = kind, Pts = pts, Width = width, Note = note ?? "", By = by ?? "", At = DateTime.Now.ToString("MM-dd HH:mm:ss") };
            Push();
            var list = new List<CalibItem>(_items) { it };
            Commit(list.ToArray());
            return it;
        }

        // 往某条折线后面接一个点(大地图连点)
        public static bool Append(int id, int[] pt)
        {
            int k = Array.FindIndex(_items, i => i.Id == id);
            if (k < 0 || _items[k].Kind == "avoid") return false;
            Push();
            var next = (CalibItem[])_items.Clone();
            var it = next[k].Clone();
            var pts = new List<int[]>(it.Pts) { pt };
            it.Pts = pts.ToArray();
            next[k] = it;
            Commit(next);
            return true;
        }

        public static bool MovePoint(int id, int index, int[] pt)
        {
            int k = Array.FindIndex(_items, i => i.Id == id);
            if (k < 0 || index < 0 || index >= _items[k].Pts.Length) return false;
            Push();
            var next = (CalibItem[])_items.Clone();
            var it = next[k].Clone();
            it.Pts[index] = pt;
            next[k] = it;
            Commit(next);
            return true;
        }

        // 删折线上的一个点(只剩一个点的线整条删);avoid 框整个删
        public static bool RemovePoint(int id, int index)
        {
            int k = Array.FindIndex(_items, i => i.Id == id);
            if (k < 0) return false;
            Push();
            var list = new List<CalibItem>(_items);
            var it = list[k].Clone();
            if (it.Kind == "avoid" || it.Pts.Length <= 1) list.RemoveAt(k);
            else
            {
                var pts = new List<int[]>(it.Pts);
                pts.RemoveAt(index);
                it.Pts = pts.ToArray();
                list[k] = it;
            }
            Commit(list.ToArray());
            return true;
        }

        public static bool Delete(int id)
        {
            int k = Array.FindIndex(_items, i => i.Id == id);
            if (k < 0) return false;
            Push();
            var list = new List<CalibItem>(_items);
            list.RemoveAt(k);
            Commit(list.ToArray());
            return true;
        }

        public static bool Undo()
        {
            if (_undo.Count == 0) return false;
            var prev = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            Commit(prev);
            return true;
        }

        public static void ClearCalib()
        {
            Push();
            Commit(Array.Empty<CalibItem>());
        }

        // 离 (x,y) 最近、不超过 maxDist 格的折线点 / 鼠标在里面的最小禁行框(框返回 index = -1)
        public static (CalibItem it, int index)? Nearest(float x, float y, float maxDist)
        {
            CalibItem best = null; int bi = -1; float bd = maxDist * maxDist;
            foreach (var it in _items)
            {
                if (it.Kind == "avoid") continue;
                for (int k = 0; k < it.Pts.Length; k++)
                {
                    float dx = it.Pts[k][0] - x, dy = it.Pts[k][1] - y, d = dx * dx + dy * dy;
                    if (d <= bd) { bd = d; best = it; bi = k; }
                }
            }
            if (best != null) return (best, bi);
            long area = long.MaxValue;
            foreach (var it in _items)
            {
                if (it.Kind != "avoid" || it.Pts.Length < 2) continue;
                int ax0 = Math.Min(it.Pts[0][0], it.Pts[1][0]), ax1 = Math.Max(it.Pts[0][0], it.Pts[1][0]);
                int ay0 = Math.Min(it.Pts[0][1], it.Pts[1][1]), ay1 = Math.Max(it.Pts[0][1], it.Pts[1][1]);
                if (x < ax0 || x > ax1 + 1 || y < ay0 || y > ay1 + 1) continue;
                long a = (long)(ax1 - ax0 + 1) * (ay1 - ay0 + 1);
                if (a < area) { area = a; best = it; }
            }
            return best != null ? (best, -1) : null;
        }

        // 这一格在不在某个禁行框里(给走廊以外的地方用,比如航点挪站位时别挪进框里;线程安全)
        public static bool InAvoid(int x, int y)
        {
            if (!Enabled) return false;
            foreach (var it in _items)
            {
                if (it.Kind != "avoid" || it.Pts.Length < 2) continue;
                if (x >= Math.Min(it.Pts[0][0], it.Pts[1][0]) && x <= Math.Max(it.Pts[0][0], it.Pts[1][0])
                    && y >= Math.Min(it.Pts[0][1], it.Pts[1][1]) && y <= Math.Max(it.Pts[0][1], it.Pts[1][1])) return true;
            }
            return false;
        }

        // 这一格被哪些校准盖住(大地图悬停文字)
        public static string Describe(int x, int y)
        {
            var sb = new StringBuilder();
            foreach (var it in _items)
            {
                bool hit;
                if (it.Kind == "avoid")
                {
                    if (it.Pts.Length < 2) continue;
                    hit = x >= Math.Min(it.Pts[0][0], it.Pts[1][0]) && x <= Math.Max(it.Pts[0][0], it.Pts[1][0]) && y >= Math.Min(it.Pts[0][1], it.Pts[1][1]) && y <= Math.Max(it.Pts[0][1], it.Pts[1][1]);
                }
                else
                {
                    float w = it.Width > 0 ? it.Width : it.Kind == "dig" ? DigWidth : PreferWidth;
                    hit = false;
                    for (int k = 0; k < it.Pts.Length && !hit; k++)
                    {
                        var a = it.Pts[k]; var b = k + 1 < it.Pts.Length ? it.Pts[k + 1] : a;
                        hit = SegDist(x, y, a[0], a[1], b[0], b[1]) <= w;
                    }
                }
                if (hit) sb.Append($" [{KindOfItem(it.Kind)} #{it.Id}{(it.Note.Length > 0 ? " " + it.Note : "")}]");
            }
            return sb.ToString();
        }

        // ---------- 题目(主线程) ----------

        public static CalibProblem AddProblem(int fx, int fy, int tx, int ty, string name, string by)
        {
            var p = new CalibProblem { Id = _nextProblem++, Fx = fx, Fy = fy, Tx = tx, Ty = ty, Name = name ?? "", By = by ?? "", At = DateTime.Now.ToString("MM-dd HH:mm:ss") };
            Problems.Add(p);
            Version++;
            SaveProblems();
            return p;
        }

        public static CalibProblem Find(int id) => Problems.Find(p => p.Id == id);

        public static void Touch(bool save = true) { Version++; if (save) SaveProblems(); }

        public static bool RemoveProblem(int id)
        {
            int n = Problems.RemoveAll(p => p.Id == id);
            if (n > 0) Touch();
            return n > 0;
        }

        public static void ClearProblems() { Problems.Clear(); Touch(); }

        // ---------- 存盘 ----------

        static string Safe(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "") sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c == ' ' ? '_' : c);
            return sb.Length > 0 ? sb.ToString() : "world";
        }

        // 存在哪:默认 <存档目录>/AiTerraNavCalib。联机同机三开(主播 + 鱼 + 克各一个存档目录)时设环境变量
        // AITERRA_NAVCALIB_DIR(旧名 TERRABLIND_NAVCALIB_DIR 也认) 指到同一个文件夹,主播在自己客户端画的校准、agent 出的题,三个客户端都读得到
        // (每 2 秒看一眼文件改没改,别人改了就重读;同时写以后写的为准)
        public static string Dir
        {
            get
            {
                string env = EnvVar.Get("NAVCALIB_DIR");
                return !string.IsNullOrWhiteSpace(env) ? env.Trim() : Path.Combine(Main.SavePath, "AiTerraNavCalib");
            }
        }
        static DateTime _calibStamp, _probStamp;
        static uint _lastCheck;

        // 主线程每帧调:换了世界就换文件读;每 2 秒看文件是不是被别的客户端改了
        internal static void EnsureLoaded()
        {
            if (Main.gameMenu || string.IsNullOrEmpty(Main.worldName)) return;
            string key = Main.worldName + "|" + Main.worldID;
            if (key == _key)
            {
                if (Main.GameUpdateCount - _lastCheck < 120) return;
                _lastCheck = Main.GameUpdateCount;
                if (Stamp(CalibFile) != _calibStamp) { LoadCalib(); _undo.Clear(); DiagLog.Write($"[navcalib] 校准文件被别处改了,重读 {_items.Length} 条"); }
                if (Stamp(ProblemFile) != _probStamp) { LoadProblems(); DiagLog.Write($"[navcalib] 题目文件被别处改了,重读 {Problems.Count} 道"); }
                return;
            }
            _key = key;
            _dir = Dir;
            _name = $"{Safe(Main.worldName)}_{Main.worldID}";
            _undo.Clear();
            string a = LoadCalib(), b = LoadProblems();
            LoadNote = a.Length == 0 && b.Length == 0 ? "没有存档" : a + (a.Length > 0 && b.Length > 0 ? "、" : "") + b;
        }

        static DateTime Stamp(string file) { try { return File.Exists(file) ? File.GetLastWriteTimeUtc(file) : default; } catch { return default; } }

        // 读坏了:原文件改名留着(不然下一次存盘就把主播画的盖掉了),从空的开始
        static string Bad(string file, Exception e)
        {
            string stamp = DateTime.Now.ToString("MMdd_HHmmss");
            try { if (File.Exists(file)) File.Move(file, file + ".bad_" + stamp); } catch { }
            DiagLog.Write($"[navcalib] 读 {Path.GetFileName(file)} 失败 {e.Message},原文件改名 .bad_{stamp}");
            return $"{Path.GetFileName(file)} 读取失败: {e.Message}";
        }

        static string LoadCalib()
        {
            var items = new List<CalibItem>();
            int next = 1;
            string note = "";
            _calibStamp = Stamp(CalibFile);
            try
            {
                if (File.Exists(CalibFile))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(CalibFile));
                    if (doc.RootElement.TryGetProperty("items", out var arr))
                        foreach (var e in arr.EnumerateArray()) items.Add(e.Deserialize<CalibItem>(J));
                    if (doc.RootElement.TryGetProperty("next_item", out var ni) && ni.TryGetInt32(out int niv)) next = niv;
                    note = $"校准 {items.Count} 条";
                }
            }
            catch (Exception e) { note = Bad(CalibFile, e); items.Clear(); _calibStamp = default; }
            _items = items.ToArray();
            // 编号不复用:删掉的编号以后也不再发(agent 按编号 delete 时不会删错)
            _nextItem = next; foreach (var it in items) _nextItem = Math.Max(_nextItem, it.Id + 1);
            Version++;
            return note;
        }

        static string LoadProblems()
        {
            Problems.Clear();
            int next = 1;
            string note = "";
            _probStamp = Stamp(ProblemFile);
            try
            {
                if (File.Exists(ProblemFile))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(ProblemFile));
                    if (doc.RootElement.TryGetProperty("problems", out var arr))
                        foreach (var e in arr.EnumerateArray()) Problems.Add(e.Deserialize<CalibProblem>(J));
                    if (doc.RootElement.TryGetProperty("next_problem", out var np) && np.TryGetInt32(out int npv)) next = npv;
                    note = $"题目 {Problems.Count} 道";
                }
            }
            catch (Exception e) { note = Bad(ProblemFile, e); Problems.Clear(); _probStamp = default; }
            _nextProblem = next; foreach (var p in Problems) _nextProblem = Math.Max(_nextProblem, p.Id + 1);
            Version++;
            return note;
        }

        internal static void Unload()
        {
            _key = ""; _dir = ""; _name = "";
            _items = Array.Empty<CalibItem>();
            _undo.Clear();
            Problems.Clear();
        }

        // 返回写完的文件时间(记下来,好分辨是不是别处改的)
        static DateTime Write(string file, string text)
        {
            if (string.IsNullOrEmpty(file)) return default;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                string tmp = file + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(tmp, file, null);
                else File.Move(tmp, file);
                return Stamp(file);
            }
            catch (Exception e) { DiagLog.Write("[navcalib] 存盘失败 " + e.Message); return default; }
        }

        static string Head() => "{\"world\":" + JsonSerializer.Serialize(Main.worldName ?? "", J) + ",\"world_id\":" + Main.worldID + ",\"saved\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\"";

        static void SaveCalib()
        {
            var sb = new StringBuilder(Head()).Append(",\"next_item\":").Append(_nextItem).Append(",\"items\":[");
            var items = _items;
            for (int i = 0; i < items.Length; i++) sb.Append(i > 0 ? ",\n  " : "\n  ").Append(JsonSerializer.Serialize(items[i], J));
            sb.Append("\n]}\n");
            _calibStamp = Write(CalibFile, sb.ToString());
        }

        public static void SaveProblems()
        {
            var sb = new StringBuilder(Head()).Append(",\"next_problem\":").Append(_nextProblem).Append(",\"problems\":[");
            for (int i = 0; i < Problems.Count; i++) sb.Append(i > 0 ? ",\n  " : "\n  ").Append(JsonSerializer.Serialize(Problems[i], J));
            sb.Append("\n]}\n");
            _probStamp = Write(ProblemFile, sb.ToString());
        }

        public static string Serialize(object o) => JsonSerializer.Serialize(o, J);
    }

    public class NavCalibSystem : ModSystem
    {
        public override void OnWorldUnload() { NavCalib.Unload(); NavCalibRunner.Reset(); }
        public override void PostUpdateEverything()
        {
            if (Main.dedServ) return;
            NavCalib.EnsureLoaded();
            NavCalibRunner.Tick();
        }
    }
}
