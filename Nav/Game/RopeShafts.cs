using System;
using System.Collections.Generic;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【世界里所有带绳的竖井】(11-16 联机第三天 bug 1:直通车井里的目标一律 air_unreachable;
    // 旧井 3368 列没登记成 POI,寻路完全不认)。以前只认兴趣点「地狱直通车」那一口,现在按地图找:
    //   At(t)      目标格左右一列内有没有一根够长的绳经过这一行
    //   Near(..)   起点/终点附近的长绳(走廊采样用),按列抽查,30 秒缓存
    // 断一两格当连着(和 HellShaft 一样)
    public static class RopeShafts
    {
        // 当"井"用的绳最短多少行。家里爬高台的短绳不算
        public const int MinRows = 12;
        const int MaxGap = 2;

        static bool Rope(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileRope[Main.tile[x, y].TileType];

        // col 列经过 row 行(±slack)的那根绳,上下延伸(跳过 ≤2 格断口)。没有返回 null
        public static ShaftLine Line(int col, int row, int slack = 3)
        {
            int hit = -1;
            for (int d = 0; d <= slack && hit < 0; d++)
            {
                if (Rope(col, row - d)) hit = row - d;
                else if (Rope(col, row + d)) hit = row + d;
            }
            if (hit < 0) return null;
            int top = hit, bottom = hit;
            while (true)
            {
                while (Rope(col, top - 1)) top--;
                int gap = 2;
                while (gap <= MaxGap + 1 && !Rope(col, top - gap)) gap++;
                if (gap > MaxGap + 1) break;
                top -= gap;
            }
            while (true)
            {
                while (Rope(col, bottom + 1)) bottom++;
                int gap = 2;
                while (gap <= MaxGap + 1 && !Rope(col, bottom + gap)) gap++;
                if (gap > MaxGap + 1) break;
                bottom += gap;
            }
            return new ShaftLine(col, top, bottom);
        }

        // 目标在一根够长的绳上:目标列 ±1 有绳,目标行(脚行)在 绳顶+0 ~ 绳底+3 之间。
        // 脚行约定:挂着时抓的那格是脚行 -3,所以脚最高到绳顶+3;这里放宽到绳顶,给"目标就是井口那一行"留余地
        public static ShaftLine At(TilePos t, int minRows = MinRows)
        {
            foreach (int dx in new[] { 0, -1, 1 })
            {
                var s = Line(t.X + dx, t.Y - 3, 3);
                if (s == null) continue;
                if (s.Bottom - s.Top < minRows) continue;
                if (t.Y < s.Top || t.Y > s.Bottom + 3) continue;
                return s;
            }
            // 【联机:目标那段井客户端还没加载】(11-16 联机测试:旧井只加载到 749 行,900 行全是空白)。
            // 从目标往上找到已加载的那段绳,绳底下面紧接着就是没加载的:当绳一直通到目标(滑下去地图会跟着加载)
            if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient && !Loaded(t.X, t.Y))
                foreach (int dx in new[] { 0, -1, 1 })
                {
                    int col = t.X + dx;
                    int y = t.Y - 3;
                    while (y > 20 && !Loaded(col, y)) y--;
                    var s = Line(col, y, 3);
                    if (s == null || s.Bottom - s.Top < minRows || Loaded(col, s.Bottom + 1)) continue;
                    return new ShaftLine(col, s.Top, Math.Max(s.Bottom, t.Y - 3));
                }
            return null;
        }

        public static bool Loaded(int x, int y) => Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient
            || Predicates.InBounds(x, y) && Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y));

        static List<ShaftLine> _cache = new();
        static (int x0, int x1) _cacheSpan = (1, 0);
        static uint _cacheAt;
        const int RowStep = 10;      // 抽查间隔:比 MinLongRows 短很多,长井一定被扫到
        const uint CacheTicks = 1800;

        // 横向 [x0,x1] 里至少 minRows 行长的绳。每列每 10 行看一格,命中再顺着找整根
        public static List<ShaftLine> InSpan(int x0, int x1, int minRows)
        {
            x0 = Math.Max(2, x0); x1 = Math.Min(Main.maxTilesX - 3, x1);
            uint now = Main.GameUpdateCount;
            if (!(_cacheSpan.x0 <= x0 && _cacheSpan.x1 >= x1 && now - _cacheAt < CacheTicks))
            {
                var found = new List<ShaftLine>();
                int yTop = Math.Max(20, (int)(Main.worldSurface * 0.35));
                int yBot = Main.maxTilesY - 20;
                for (int x = x0; x <= x1; x++)
                {
                    for (int y = yTop; y < yBot; y += RowStep)
                    {
                        if (!Rope(x, y)) continue;
                        var s = Line(x, y, 0);
                        if (s != null && s.Bottom - s.Top >= MinRows) found.Add(s);
                        // 跳过这根绳,接着往下找同一列下面别的绳
                        if (s != null) y = Math.Max(y, s.Bottom);
                    }
                }
                _cache = found; _cacheSpan = (x0, x1); _cacheAt = now;
            }
            var list = new List<ShaftLine>();
            foreach (var s in _cache)
                if (s.Col >= x0 && s.Col <= x1 && s.Bottom - s.Top >= minRows) list.Add(s);
            return list;
        }

        public static void Invalidate() => _cacheAt = 0;

        // ---- 【同一根绳连着滑不成:换别的办法上去】(11-28 G3,11-27 鱼回战斗平台1:3599 列那根绳 #149 fell_off_rope、
        // #150/#151 grab_missed 连失败 3 次,鱼说回平台试了 4 次才上去,最后在平台底下召的月总)----
        // 滑绳(RopeRide)失败一次记一笔,按列 + 绳的上下范围认是不是同一根(范围有重叠就算);成功一次就清掉。
        // 同一根 FailForgetTicks 内失败 ≥ FailLimit 次:TryRopeTarget 不再走"先去井底/井口抓绳滑"这条,改照普通目标规划
        // (空中目标飞过去/钩上去/搭上去),走廊也不再采这根井(KnownShafts)。过了 FailForgetTicks 自动忘掉,再给一次机会
        public const int FailLimit = 2;
        const uint FailForgetTicks = 5 * 60 * 60;
        sealed class FailMark { public int Col, Top, Bottom, N; public uint At; public string Why = ""; }
        static readonly List<FailMark> _fails = new();

        static FailMark FindMark(int col, int top, int bottom)
        {
            uint now = Main.GameUpdateCount;
            _fails.RemoveAll(m => now - m.At > FailForgetTicks);
            foreach (var m in _fails)
                if (Math.Abs(m.Col - col) <= 1 && m.Top <= bottom && top <= m.Bottom) return m;
            return null;
        }

        public static void NoteFail(int col, int top, int bottom, string why)
        {
            var m = FindMark(col, top, bottom);
            if (m == null) { m = new FailMark { Col = col, Top = top, Bottom = bottom }; _fails.Add(m); }
            m.N++; m.At = Main.GameUpdateCount; m.Why = why ?? "";
            m.Top = Math.Min(m.Top, top); m.Bottom = Math.Max(m.Bottom, bottom);
            DiagLog.Write($"[nav2] 滑绳 {col} 列({top}~{bottom}) 失败记一笔,{FailForgetTicks / 3600} 分钟内第 {m.N} 次({m.Why})"
                + (m.N >= FailLimit ? ",之后不再走这根绳,换飞/钩/搭" : ""));
        }

        public static void NoteOk(int col, int top, int bottom)
        {
            var m = FindMark(col, top, bottom);
            if (m != null) _fails.Remove(m);
        }

        // 这根绳最近失败了几次;0 = 没记过或已经忘了
        public static int RecentFails(int col, int top, int bottom) => FindMark(col, top, bottom)?.N ?? 0;
        public static string FailWhy(int col, int top, int bottom) => FindMark(col, top, bottom)?.Why ?? "";
    }
}
