using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 【自动找地表 v2】(11-22,用主播在 MasterTest 上画的人工地表线校准;离线工具和数据在 docs/SURFACE_LINE_1122.md)。
    // 旧做法(CorridorField.GroundRows):每列从上往下找第一块实心,下面 40 行内有 15 行以上的"空"就当浮空、接着往下找。
    // 毛病:山洞(背后有天然墙的空气)也算"空",地表被跳过,线掉进洞里;活树当透明顺着根往下钻。MasterTest 上只有 56% 的列在人工线 5 行以内。
    //
    // 这里按主播给的画法和线索:
    //   1. 露天空气 = 没有天然背景墙的空气(玩家墙、平台、树干都算露天),从天顶四连通灌下来的才算"连着天"
    //   2. 背后有墙的空气:头顶直到天上都没实心(挖开的坑、峡谷、场地),或者正上方就是连着天的空气 → 也算连着天(没有洞顶)
    //   3. 通道(主播:"山洞附近只有一个口算地下,两个口以上的算地表通道"):头顶 Roof 格内就碰到连天空气的浅层空气连成片,
    //      碰到连天空气的口(按列聚,隔 ExitGap 列以上算两个)有两个以上 → 整片算连着天
    //   4. 每列:上面一格连着天、自己是实心(不含平台/活树)或液体(湖海画水面) → 候选;取最低的(浮空岛、悬空土石画下面的地面)
    //   5. 活树(活木/树叶)挡住连天,但自己不当地面;没候选的列按两边接直线(主播:活树从树中间挖开走)
    //   6. 深坑:相邻列往下掉 PitDepth 行以上、PitWidth 列内又升回坑沿 → 两边坑沿连直线(主播:峡谷深坑跨过去)
    // 四张图(主播专挑出错的地方画的人工线)差 5 行以内:MasterTest 56% → 86%,鱼与克 42% → 71%,deepseek7 47% → 74%,溪谷(新建世界) 42% → 85%,沼泽(新建世界) 71% → 88%。
    public static class SurfaceRule
    {
        // 格子标志位(和 /surface_line dump 的 .tiles 文件一样)
        public const byte Solid = 1, Top = 2, Living = 4, Water = 8, Lava = 16, NaturalWall = 32, HouseWall = 64, Leaf = 128;

        public sealed class Options
        {
            // 通道:头顶 Roof 格内碰到连天空气的才参与;连成的片子宽超 BoxW / 高超 BoxH = 地下洞网,不算
            // (鱼与克 4246~4365:山肚子里两头通的洞,洞顶离山顶 50 行,主播画的从洞里穿)
            public int Roof = 80, ExitGap = 8, MaxComp = 40000, BoxW = 250, BoxH = 40;
            public int PitWidth = 60, PitDepth = 12, FillMax = 200;
            public bool Tunnels = true;
            // 玩家墙后的空气也当墙后空气(房子按有顶算;玩家挖的坑道不再算露天。鱼与克 2232~2365 斜坑道,线跟着掉到 706 行)
            public bool HouseWallRoofed = true;
            // 细尖刺:宽 SpikeWidth 列内、比两边都高/低 SpikeHeight 行以上 → 两边接直线(鱼与克 2953 空中湖边上两列选了湖面)
            public int SpikeWidth = 4, SpikeHeight = 15;
            // 树叶透明:树冠底下的空气照样连天(鱼与克 1100~1230 几棵活树树冠连成片,线跑到夹在树冠里的土块顶上)。活木(树干、树根)照旧挡
            public bool LeafOpen = true;
            // 浅层两口通道(叠在整片判断上):头顶 TwoExitRoof 格内的空气,沿空气走 TwoExitReach 格内能碰到两个不同的口(隔 ExitMerge 格内的出口算一个口)。
            // 整片判断遇到"薄壳下的走廊连着斜井通到深洞"就因片子太大不认(溪谷 5225~5300)
            public int TwoExitRoof = 20, TwoExitReach = 80, ExitMerge = 6;
            // 深坑 v2:往下凹、Pit2Width 列内回到坑沿高度(差 Pit2Tol 行内)、中间最深比坑沿低 Pit2Depth 行以上 → 跨过去,正反各扫一遍。
            // 斜壁的窄深坑每列只降几行,旧的"相邻列突降"认不出(溪谷 679~710、2373~2388)
            public int Pit2Width = 60, Pit2Depth = 12, Pit2Tol = 3;
            // 两种深坑都要够陡:最深处比坑沿低的行数 ≥ PitRatio × 坑宽才跨(主播:V 形山谷顺着谷底走,又窄又陡的竖坑才跨。沼泽 4370~4510 两个 45° 山谷被跨了)
            public double PitRatio = 0.7;
            // 空心山(主播 11-22 溪谷:"红框处是双开口,所以要画在下面""右侧那个墙太薄了"):比左右 HollowRange 列内最低的地面高 HollowHeight 行以上的山包,
            // 山肚子里、比两边地面最多低 HollowDepth 行的空洞,宽 ≥ HollowMinWidth、宽 ≥ HollowAspect × 高(横着穿山,不是竖井),
            // 左右都有开口(隔着 HollowThin 格以内的薄墙碰到连天空气也算) → 当通道。山包门槛 20 行会把 deepseek7 的竖井带进来
            public bool Hollow = true;
            public int HollowRange = 150, HollowHeight = 25, HollowDepth = 40, HollowThin = 4, HollowMinWidth = 40;
            public double HollowAspect = 1.2;
            // 认定后顺着空洞往两边多并 HollowSpill 列内挨着的空气(洞口外那一小截,溪谷右开口连到湖边那片),不比两边地面低 SpillDepth 行以上
            public int HollowSpill = 40, SpillDepth = 10;
            // 崖下凹洞不算地面(主播 11-22 溪谷 3060~3115:"不进崖下凹洞""用这个山包反推出来应该在哪里"):候选上面是普通连天空气(不是通道),
            // 往上 OverhangRows 行内就碰到至少 OverhangThick 格厚的实心盖子 → 不算,这一列取上面山体外沿。一格厚的天桥不算盖子。
            // 以新建世界为准选的(溪谷 79→84%,沼泽 86→86%);玩家改造多的鱼与克掉 5%(玩家搭的厚桥),主播:那两张人工干预太多,以新图为准
            public int OverhangRows = 12, OverhangThick = 5;
            // 盖子底下这层空气往左、往右 OverhangPass 列内都走到头顶没盖子的列 = 穿山通道,照算(主播:鱼与克"山体左右两侧可以通行,地表为山体内部")
            public int OverhangPass = 100;
            // 窄高包抹平(主播 11-22 溪谷 2076~2089 雪包:线从包底平着过):宽 BumpWidth 列内、比两边高 BumpHeight 行以上、两边高差 ≤ BumpRimDiff → 两边接直线
            public int BumpWidth = 20, BumpHeight = 10, BumpRimDiff = 8;
            // 通道底下陷的小竖井直接跨(溪谷 2045~2066):坑里 TunnelDipFrac 以上的列在坑沿高度是通道空气,就不看深宽比、深 3 行以上就跨
            public bool TunnelDip = true;
            public double TunnelDipFrac = 0.6;
        }

        const byte KSolid = 0, KOpen = 1, KWallAir = 2, KLiquid = 3, KTunnel = 4, KLiving = 5;

        // flags:w*h,行优先(y*w+x),第 0 行是这块区域的最上面一行(应该是天上)。返回每列的地面行(区域内行号,-1 = 没有)
        public static int[] Compute(byte[] flags, int w, int h, Options o = null)
        {
            o ??= new Options();
            int n = w * h;
            var kind = new byte[n];
            for (int i = 0; i < n; i++)
            {
                byte f = flags[i];
                if ((f & Living) != 0) kind[i] = KLiving;
                else if ((f & Solid) != 0) kind[i] = KSolid;
                else if ((f & (Water | Lava)) != 0) kind[i] = KLiquid;
                else if ((f & (o.HouseWallRoofed ? NaturalWall | HouseWall : NaturalWall)) != 0) kind[i] = KWallAir;
                else kind[i] = KOpen;
            }
            // 头顶直到区域顶都没有实心/活树的墙后空气:露天
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                {
                    int i = y * w + x;
                    if (kind[i] == KSolid || kind[i] == KLiving) break;
                    if (kind[i] == KWallAir) kind[i] = KOpen;
                }
            if (o.LeafOpen)
                for (int i = 0; i < n; i++)
                    if ((flags[i] & Leaf) != 0 && kind[i] == KLiving) kind[i] = KOpen;
            // 从顶上灌连天
            var sky = new bool[n];
            var stack = new Stack<int>();
            for (int x = 0; x < w; x++) if (kind[x] == KOpen) { sky[x] = true; stack.Push(x); }
            Flood(stack, sky, kind, w, h, KOpen);
            // 正上方连着天的墙后空气往下延伸(没有洞顶)
            for (int y = 1; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (kind[i] == KWallAir && sky[i - w]) { sky[i] = true; kind[i] = KOpen; }
                }
            if (o.Tunnels) MarkTunnels(kind, sky, w, h, o);
            if (o.Tunnels && o.TwoExitReach > 0) TwoExit(kind, sky, w, h, o.TwoExitRoof, o.TwoExitReach, o.ExitMerge);
            if (o.Hollow) MarkHollows(kind, sky, w, h, o);

            // 候选:上面一格连着天,自己实心或液体;取最低
            var g = new int[w];
            for (int x = 0; x < w; x++)
            {
                g[x] = -1;
                for (int y = 1; y < h; y++)
                {
                    byte k = kind[y * w + x];
                    if ((k == KSolid || k == KLiquid) && sky[(y - 1) * w + x] && !UnderOverhang(x, y)) g[x] = y;
                }
            }

            bool UnderOverhang(int x, int y)
            {
                if (o.OverhangRows <= 0 || kind[(y - 1) * w + x] != KOpen) return false;
                for (int yy = y - 1; yy >= Math.Max(0, y - 1 - o.OverhangRows); yy--)
                {
                    byte kk = kind[yy * w + x];
                    if (kk != KSolid && kk != KLiving) continue;
                    int t = 0;
                    for (int z = yy; z >= 0 && t < o.OverhangThick; z--)
                    {
                        byte k2 = kind[z * w + x];
                        if (k2 == KSolid || k2 == KLiving) t++; else break;
                    }
                    if (t < o.OverhangThick) return false;
                    return !(o.OverhangPass > 0 && Reach(x, y, -1) && Reach(x, y, 1));
                }
                return false;
            }

            bool Open(int cx, int y)
            {
                for (int z = y - 1; z >= Math.Max(0, y - 1 - o.OverhangRows); z--)
                {
                    byte k3 = kind[z * w + cx];
                    if (k3 == KSolid || k3 == KLiving) return false;
                }
                return true;
            }

            bool Reach(int x, int y, int dir)
            {
                for (int cx = x + dir, n2 = 0; cx >= 0 && cx < w && n2 < o.OverhangPass; cx += dir, n2++)
                {
                    int i = (y - 1) * w + cx;
                    if (kind[i] == KSolid || kind[i] == KLiving || !sky[i]) return false;
                    if (Open(cx, y)) return true;
                }
                return false;
            }
            // 没候选的列接直线
            for (int x = 0; x < w;)
            {
                if (g[x] >= 0) { x++; continue; }
                int e = x;
                while (e < w && g[e] < 0) e++;
                int a = x - 1;
                if (a >= 0 && e < w && e - a <= o.FillMax)
                    for (int k = x; k < e; k++) g[k] = g[a] + (int)Math.Round((g[e] - g[a]) * (double)(k - a) / (e - a));
                x = e;
            }
            // 细尖刺抹平
            if (o.SpikeWidth > 0)
                for (int x = 1; x < w - 1; x++)
                    for (int len = 1; len <= o.SpikeWidth && x + len < w; len++)
                    {
                        int a = g[x - 1], b = g[x + len];
                        if (a < 0 || b < 0) continue;
                        bool up = true, down = true;
                        for (int k = x; k < x + len; k++)
                        {
                            if (!(g[k] < a - o.SpikeHeight && g[k] < b - o.SpikeHeight)) up = false;
                            if (!(g[k] > a + o.SpikeHeight && g[k] > b + o.SpikeHeight)) down = false;
                        }
                        if (up || down)
                        {
                            for (int k = x; k < x + len; k++) g[k] = a + (int)Math.Round((b - a) * (double)(k - x + 1) / (len + 1));
                            break;
                        }
                    }
            // 窄高包抹平
            if (o.BumpWidth > 0)
                for (int x = 1; x < w - 1; x++)
                {
                    if (g[x - 1] < 0 || g[x] < 0 || g[x] > g[x - 1] - 3) continue;
                    int a2 = g[x - 1];
                    for (int e = x + 1; e < Math.Min(w, x + o.BumpWidth + 1); e++)
                    {
                        if (g[e] < 0) break;
                        if (g[e] < a2 - 3) continue;
                        if (Math.Abs(g[e] - a2) > o.BumpRimDiff) break;
                        int top = int.MaxValue;
                        for (int k = x; k < e; k++) top = Math.Min(top, g[k]);
                        if (Math.Max(a2, g[e]) - top >= o.BumpHeight)
                        {
                            for (int k = x; k < e; k++) g[k] = a2 + (int)Math.Round((g[e] - a2) * (double)(k - x + 1) / (e - x + 1));
                            x = e - 1;
                        }
                        break;
                    }
                }
            // 深坑跨过去
            if (o.PitWidth > 0)
                for (int x = 1; x < w - 1;)
                {
                    if (g[x] >= 0 && g[x - 1] >= 0 && g[x] - g[x - 1] >= o.PitDepth)
                    {
                        int rim = g[x - 1], e = -1;
                        for (int k = x + 1; k < Math.Min(w, x + o.PitWidth); k++)
                            if (g[k] >= 0 && g[k] <= rim + o.PitDepth - 1 && g[k] < g[k - 1]) { e = k; break; }
                        if (e > 0)
                        {
                            int dmax = -1;
                            for (int k = x; k < e; k++) dmax = Math.Max(dmax, g[k]);
                            if (dmax - Math.Max(rim, g[e]) < o.PitRatio * (e - x + 1)) e = -1;
                        }
                        if (e > 0)
                        {
                            for (int k = x; k < e; k++) g[k] = rim + (int)Math.Round((g[e] - rim) * (double)(k - x + 1) / (e - x + 1));
                            x = e;
                            continue;
                        }
                    }
                    x++;
                }
            if (o.Pit2Width > 0)
            {
                var fwd = new int[w];
                for (int i = 0; i < w; i++) fwd[i] = i;
                Pit2(g, fwd, o, kind, w);
                Array.Reverse(fwd);
                Pit2(g, fwd, o, kind, w);
            }
            return g;
        }

        static void MarkHollows(byte[] kind, bool[] sky, int w, int h, Options o)
        {
            int n = w * h;
            var g0 = new int[w];
            for (int x = 0; x < w; x++)
            {
                g0[x] = -1;
                for (int y = 1; y < h; y++)
                {
                    byte k = kind[y * w + x];
                    if ((k == KSolid || k == KLiquid) && sky[(y - 1) * w + x]) g0[x] = y;
                }
            }
            var elig = new bool[n];
            var rimLs = new int[w]; var rimRs = new int[w];
            for (int x = 0; x < w; x++)
            {
                int rimL = -1, rimR = -1;
                for (int k = Math.Max(0, x - o.HollowRange); k < x; k++) rimL = Math.Max(rimL, g0[k]);
                for (int k = x + 1; k <= Math.Min(w - 1, x + o.HollowRange); k++) rimR = Math.Max(rimR, g0[k]);
                rimLs[x] = rimL; rimRs[x] = rimR;
                if (g0[x] < 0 || rimL < 0 || rimR < 0) continue;
                if (g0[x] > Math.Min(rimL, rimR) - o.HollowHeight) continue;   // 不是山包
                int bot = Math.Min(h - 1, Math.Max(rimL, rimR) + o.HollowDepth);
                for (int y = g0[x] + 1; y <= bot; y++)
                {
                    int i = y * w + x;
                    if (!sky[i] && (kind[i] == KOpen || kind[i] == KWallAir)) elig[i] = true;
                }
            }
            var seen = new bool[n];
            var comp = new List<int>();
            for (int i0 = 0; i0 < n; i0++)
            {
                if (!elig[i0] || seen[i0]) continue;
                comp.Clear(); comp.Add(i0); seen[i0] = true;
                for (int p = 0; p < comp.Count; p++)
                {
                    int i = comp[p], x = i % w;
                    if (x > 0) Add(i - 1);
                    if (x < w - 1) Add(i + 1);
                    if (i >= w) Add(i - w);
                    if (i + w < n) Add(i + w);
                }
                int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
                foreach (int i in comp) { int x = i % w, y = i / w; minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
                if (maxX - minX < o.HollowMinWidth || maxX - minX < o.HollowAspect * (maxY - minY)) continue;
                bool left = false, right = false;
                foreach (int i in comp)
                {
                    if (!left && Side(i, -1)) left = true;
                    if (!right && Side(i, 1)) right = true;
                    if (left && right) break;
                }
                if (!(left && right)) continue;
                foreach (int i in comp) { kind[i] = KTunnel; sky[i] = true; }
                if (o.HollowSpill <= 0) continue;
                var q = new Stack<int>(comp);
                while (q.Count > 0)
                {
                    int i = q.Pop(), x = i % w;
                    if (x > 0) Spill(i - 1);
                    if (x < w - 1) Spill(i + 1);
                    if (i >= w) Spill(i - w);
                    if (i + w < n) Spill(i + w);
                }

                void Spill(int j)
                {
                    if (sky[j] || !(kind[j] == KOpen || kind[j] == KWallAir)) return;
                    int jx = j % w, jy = j / w;
                    if (jx < minX - o.HollowSpill || jx > maxX + o.HollowSpill || jy > maxY + 10) return;
                    if (rimLs[jx] < 0 || rimRs[jx] < 0 || jy > Math.Max(rimLs[jx], rimRs[jx]) + o.SpillDepth) return;
                    kind[j] = KTunnel; sky[j] = true; q.Push(j);
                }
            }

            void Add(int j) { if (elig[j] && !seen[j]) { seen[j] = true; comp.Add(j); } }
            // 往 dir 方向隔着 ≤HollowThin 格实心能碰到连天空气
            bool Side(int i, int dir)
            {
                int row = i - i % w, x = i % w, c = 0;
                for (int s = 0; s <= o.HollowThin + 1; s++)
                {
                    x += dir;
                    if (x < 0 || x >= w) return false;
                    int j = row + x;
                    if (sky[j]) return true;
                    if (kind[j] == KSolid || kind[j] == KLiving) { if (++c > o.HollowThin) return false; }
                    else return false;
                }
                return false;
            }
        }

        static void Pit2(int[] g, int[] idx, Options o, byte[] kind, int w)
        {
            for (int p = 0; p < idx.Length - 2; p++)
            {
                int x = idx[p];
                if (g[x] < 0 || g[idx[p + 1]] <= g[x]) continue;
                int deep = -1;
                for (int q = p + 1; q < Math.Min(idx.Length, p + o.Pit2Width); q++)
                {
                    int k = idx[q];
                    if (g[k] < 0) break;
                    if (g[k] <= g[x] + o.Pit2Tol && q > p + 1)
                    {
                        int rimRow = Math.Min(g[x], g[k]), tunCols = 0;
                        if (o.TunnelDip && rimRow >= 1)
                            for (int r = p + 1; r < q; r++) if (kind[(rimRow - 1) * w + idx[r]] == KTunnel) tunCols++;
                        bool tun = o.TunnelDip && tunCols >= o.TunnelDipFrac * (q - p - 1);
                        int depth = deep - Math.Max(g[x], g[k]);
                        if (depth >= (tun ? 3 : o.Pit2Depth) && (tun || depth >= o.PitRatio * (q - p)))
                        {
                            for (int r = p + 1; r < q; r++) g[idx[r]] = g[x] + (int)Math.Round((g[k] - g[x]) * (double)(r - p) / (q - p));
                            p = q - 1;
                        }
                        break;
                    }
                    deep = Math.Max(deep, g[k]);
                }
            }
        }

        static void TwoExit(byte[] kind, bool[] sky, int w, int h, int roof, int reach, int merge)
        {
            int n = w * h;
            var elig = new bool[n];
            for (int x = 0; x < w; x++)
            {
                int lastSky = -1_000_000;
                for (int y = 0; y < h; y++)
                {
                    int i = y * w + x;
                    if (sky[i]) { lastSky = y; continue; }
                    if ((kind[i] == KWallAir || kind[i] == KOpen) && y - lastSky <= roof) elig[i] = true;
                }
            }
            var seeds = new List<int>();
            for (int i = 0; i < n; i++)
            {
                if (!elig[i]) continue;
                int x = i % w;
                if ((x > 0 && sky[i - 1]) || (x < w - 1 && sky[i + 1]) || (i >= w && sky[i - w]) || (i + w < n && sky[i + w])) seeds.Add(i);
            }
            if (seeds.Count == 0) return;
            var lab = new Dictionary<int, int>(seeds.Count);
            for (int k = 0; k < seeds.Count; k++) lab[seeds[k]] = k;
            var par = new int[seeds.Count];
            for (int k = 0; k < par.Length; k++) par[k] = k;
            int Find(int k) { while (par[k] != k) { par[k] = par[par[k]]; k = par[k]; } return k; }
            foreach (int i in seeds)
            {
                int x = i % w, y = i / w, li = lab[i];
                for (int dy = -merge; dy <= merge; dy++)
                    for (int dx = -merge; dx <= merge; dx++)
                    {
                        int xx = x + dx, yy = y + dy;
                        if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                        if (lab.TryGetValue(yy * w + xx, out int lj)) { int a = Find(li), b = Find(lj); if (a != b) par[a] = b; }
                    }
            }
            // 两源 BFS:每格记最近的两个不同口
            var l1 = new int[n]; var l2 = new int[n];
            Array.Fill(l1, -1); Array.Fill(l2, -1);
            var cur = new List<int>(); var nxt = new List<int>();
            foreach (int i in seeds) { int L = Find(lab[i]); l1[i] = L; cur.Add(i); cur.Add(L); }
            for (int d = 0; d < reach && cur.Count > 0; d++)
            {
                nxt.Clear();
                for (int p = 0; p < cur.Count; p += 2)
                {
                    int i = cur[p], L = cur[p + 1], x = i % w;
                    if (x > 0) Go(i - 1, L);
                    if (x < w - 1) Go(i + 1, L);
                    if (i >= w) Go(i - w, L);
                    if (i + w < n) Go(i + w, L);
                }
                (cur, nxt) = (nxt, cur);
            }
            for (int i = 0; i < n; i++) if (l2[i] >= 0) { kind[i] = KTunnel; sky[i] = true; }

            void Go(int j, int L)
            {
                if (!elig[j]) return;
                if (l1[j] < 0) { l1[j] = L; nxt.Add(j); nxt.Add(L); }
                else if (l1[j] != L && l2[j] < 0) { l2[j] = L; nxt.Add(j); nxt.Add(L); }
            }
        }

        static void Flood(Stack<int> stack, bool[] sky, byte[] kind, int w, int h, byte through)
        {
            while (stack.Count > 0)
            {
                int i = stack.Pop(), x = i % w, y = i / w;
                if (x > 0) Visit(i - 1);
                if (x < w - 1) Visit(i + 1);
                if (y > 0) Visit(i - w);
                if (y < h - 1) Visit(i + w);
            }
            void Visit(int j)
            {
                if (sky[j] || kind[j] != through) return;
                sky[j] = true;
                stack.Push(j);
            }
        }

        static void MarkTunnels(byte[] kind, bool[] sky, int w, int h, Options o)
        {
            int n = w * h;
            var shallow = new bool[n];
            for (int x = 0; x < w; x++)
            {
                int lastSky = -1_000_000;
                for (int y = 0; y < h; y++)
                {
                    int i = y * w + x;
                    if (sky[i]) { lastSky = y; continue; }
                    byte k = kind[i];
                    if ((k == KWallAir || k == KOpen) && y - lastSky <= o.Roof) shallow[i] = true;
                }
            }
            var seen = new bool[n];
            var comp = new List<int>();
            var exits = new List<int>();
            for (int i0 = 0; i0 < n; i0++)
            {
                if (!shallow[i0] || seen[i0]) continue;
                comp.Clear(); exits.Clear();
                comp.Add(i0); seen[i0] = true;
                for (int p = 0; p < comp.Count && comp.Count < o.MaxComp; p++)
                {
                    int i = comp[p], x = i % w, y = i / w;
                    if (x > 0) Step(i - 1);
                    if (x < w - 1) Step(i + 1);
                    if (y > 0) Step(i - w);
                    if (y < h - 1) Step(i + w);
                }
                if (comp.Count >= o.MaxComp) continue;
                int xa = int.MaxValue, xb = -1, ya = int.MaxValue, yb = -1;
                foreach (int i in comp) { int cx = i % w, cy = i / w; if (cx < xa) xa = cx; if (cx > xb) xb = cx; if (cy < ya) ya = cy; if (cy > yb) yb = cy; }
                if (xb - xa > o.BoxW || yb - ya > o.BoxH) continue;
                exits.Sort();
                int count = exits.Count > 0 ? 1 : 0;
                for (int k = 1; k < exits.Count; k++) if (exits[k] - exits[k - 1] > o.ExitGap) count++;
                if (count >= 2)
                    foreach (int i in comp) { kind[i] = KTunnel; sky[i] = true; }
            }

            void Step(int j)
            {
                if (sky[j]) exits.Add(j % w);
                else if (shallow[j] && !seen[j]) { seen[j] = true; comp.Add(j); }
            }
        }
    }
}
