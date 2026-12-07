using System;
using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【地下狩猎的禁挖区】(11-19 主播 二·补4:"可以挖掘方块到附近怪物,但注意不要在出生点附近乱挖,或者微光挖漏了")。
    // 只有地下狩猎(HuntMode.Dig)发的那一趟寻路带上它(NavRunner.Request.Guard),普通寻路 /nav、tb_nav、远路一律不受影响。
    // 拍快照时(NavSnapshot.CellAt)禁挖区里的实心格标成挖不动(Unbreakable):照常走、飞、钩,只是不许挖;走不到就换下一只怪。
    // 区域(半径都能用 /hunt 改,见 HuntMode):
    //   出生点(世界出生点 + 自己的床)半径 HomeRadius;每个镇民 NPC 的家 NpcHomeRadius(家附近的 NPC 房子已经在出生点半径里);
    //   所有晶塔 PylonRadius(运行时读 Main.PylonSystem,不写死坐标);微光液体 ShimmerRadius 格内(湖底湖岸都在里面);
    //   所有蓝图(战斗平台/刷怪场/撒旦平台/渔场/房子/储物室,没建完的也算)外扩 BlueprintMargin;直通车竖井和别的长绳井左右 ShaftMargin 列;
    //   特殊方块本身和它周围一格:暗影珠/猩红之心、世纪之花球茎、恶魔祭坛、箱子类、丛林神庙砖和祭坛、蜂巢块/蜂蜜块/幼虫(挖开放蜂蜜、招蜂王)
    public sealed class DigGuard
    {
        public static int HomeRadius = 120, NpcHomeRadius = 20, PylonRadius = 15, ShimmerRadius = 15, BlueprintMargin = 3, ShaftMargin = 3;
        // 【出生点/床的禁挖改成"核心圈 + 外圈只护房子"】(12-01 清单 11:出生点改到雪地床 (3621,786) 后,地下狩猎 82 次寻路失败 67 次是 guarded,
        // 床周围 120 格整圈禁挖,人在床附近的地下哪都挖不了)。现在:
        //   床/出生点 HomeCoreRadius 格内:整圈禁挖(房子本体、床边);
        //   HomeCoreRadius ~ HomeRadius 之间、且不低于床下 HomeFreeBelow 行:只禁"房子格"(自己或周围一格有玩家放的墙 Main.wallHouse);
        //   床下 HomeFreeBelow 行以外(地下):放行。
        // /hunt {"home_core":18,"home_free_below":30,"home_radius":120} 可调;home_core 设成和 home_radius 一样 = 回到以前整圈禁挖
        public static int HomeCoreRadius = 18, HomeFreeBelow = 30;

        readonly List<(int X, int Y, int R, string Name)> _circles = new();
        // 出生点、床(按上面的分层规则,不进 _circles)
        readonly List<(int X, int Y, string Name)> _homes = new();

        static bool HouseWallAt(int x, int y)
        {
            if (!Predicates.InBounds(x, y)) return false;
            int w = Main.tile[x, y].WallType;
            return w > 0 && w < Main.wallHouse.Length && Main.wallHouse[w];
        }

        // 这一格或周围一格有玩家放的墙(房子里、房子外壳)
        static bool HouseCell(int x, int y)
        {
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (HouseWallAt(x + dx, y + dy)) return true;
            return false;
        }

        // 出生点/床的分层规则:这一格禁不禁
        static bool HomeForbids(int hx, int hy, int x, int y)
        {
            long dx = x - hx, dy = y - hy;
            long d2 = dx * dx + dy * dy;
            int core = Math.Min(HomeCoreRadius, HomeRadius);
            if (d2 <= (long)core * core) return true;
            if (d2 > (long)HomeRadius * HomeRadius) return false;
            if (y > hy + HomeFreeBelow) return false;   // 床下面 HomeFreeBelow 行以外是地下,放行
            return HouseCell(x, y);
        }
        readonly List<(int L, int T, int R, int B, string Name)> _rects = new();
        // 11-25 鱼 三/七.2:人挖进直通车井/绳井边的禁挖带(井左右 ShaftMargin 列)以后,四面都是禁挖格,规划 Exhausted 展开几十格就没路,
        // 狩猎一百多次 no_route。人已经在井框边上(外扩 2 格内)时,人身边这一小块(左右 EscapeCols、上 EscapeUp 下 EscapeDown 行)的井框不算禁挖,
        // 让人能挖出来 / 挖进井里抓绳。出生点、NPC 家、晶塔、微光、蓝图照旧不放行
        public const int EscapeCols = 6, EscapeUp = 5, EscapeDown = 2;
        (int L, int T, int R, int B)? _escape;
        public string EscapeNote = "";
        static bool IsShaft(string name) => name == "直通车井" || name == "绳井";
        bool Escaped(int x, int y) => _escape is { } e && x >= e.L && x <= e.R && y >= e.T && y <= e.B;
        // 微光 ShimmerRadius 格内的掩码,按快照窗口现算(Prepare)
        bool[] _shimmer;
        int _sx0, _sy0, _sw, _sh;
        // 统计:这一趟快照里标成禁挖的实心格数,按种类(给日志和 /hunt 状态)
        public int MarkedCells;
        public readonly Dictionary<string, int> MarkedBy = new();

        public string Summary
        {
            get
            {
                var parts = new List<string>();
                foreach (var h in _homes) parts.Add($"{h.Name}({h.X},{h.Y})核心r{Math.Min(HomeCoreRadius, HomeRadius)}/外圈r{HomeRadius}只护房子/下{HomeFreeBelow}行放行");
                foreach (var c in _circles) parts.Add($"{c.Name}({c.X},{c.Y})r{c.R}");
                foreach (var r in _rects) parts.Add($"{r.Name}({r.L}..{r.R},{r.T}..{r.B})");
                if (EscapeNote.Length > 0) parts.Add("[" + EscapeNote + "]");
                return string.Join(" ", parts);
            }
        }

        // 从人现在的位置建一份(近处的区域才收,远处的不管:地下狩猎只追附近 RadiusCells 格的怪)
        public static DigGuard ForHunt(Player p, int reach)
        {
            var g = new DigGuard();
            int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
            bool Near(int x, int y, int r) => Math.Abs(x - px) <= reach + r && Math.Abs(y - py) <= reach + r;
            void Circle(int x, int y, int r, string name) { if (x > 0 && y > 0 && Near(x, y, r)) g._circles.Add((x, y, r, name)); }
            void Home(int x, int y, string name) { if (x > 0 && y > 0 && Near(x, y, HomeRadius)) g._homes.Add((x, y, name)); }
            Home(Main.spawnTileX, Main.spawnTileY, "出生点");
            if (p.SpawnX > 0 && p.SpawnY > 0) Home(p.SpawnX, p.SpawnY, "床");
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                var n = Main.npc[i];
                if (n != null && n.active && n.townNPC && !n.homeless && n.homeTileX > 0 && n.homeTileY > 0)
                    Circle(n.homeTileX, n.homeTileY, NpcHomeRadius, "NPC家");
            }
            try
            {
                foreach (var pylon in Main.PylonSystem.Pylons)
                    Circle(pylon.PositionInTiles.X, pylon.PositionInTiles.Y, PylonRadius, "晶塔");
            }
            catch { }
            foreach (var b in Blueprints.All)
            {
                int m = BlueprintMargin;
                if (Near((b.Left + b.Right) / 2, (b.Top + b.Bottom) / 2, Math.Max(b.Right - b.Left, b.Bottom - b.Top) + m))
                    g._rects.Add((b.Left - m, b.Top - m, b.Right + m, b.Bottom + m, "蓝图" + Blueprints.NameOf(b)));
            }
            if (NoPlaceZones.Left <= NoPlaceZones.Right && Near((NoPlaceZones.Left + NoPlaceZones.Right) / 2, py, ShaftMargin))
                g._rects.Add((NoPlaceZones.Left - ShaftMargin, NoPlaceZones.Top - 2, NoPlaceZones.Right + ShaftMargin, Main.maxTilesY - 1, "直通车井"));
            try
            {
                foreach (var s in RopeShafts.InSpan(px - reach - 40, px + reach + 40, 30))
                    g._rects.Add((s.Col - ShaftMargin, s.Top - 2, s.Col + ShaftMargin, s.Bottom + 2, "绳井"));
            }
            catch { }
            int fy = (int)((p.position.Y + p.height - 1f) / 16f);
            foreach (var r in g._rects)
            {
                if (!IsShaft(r.Name)) continue;
                if (px >= r.L - 2 && px <= r.R + 2 && fy >= r.T - 2 && fy <= r.B + 2)
                {
                    g._escape = (px - EscapeCols, fy - EscapeUp, px + EscapeCols, fy + EscapeDown);
                    g.EscapeNote = $"人在{r.Name}边({px},{fy}),身边 {EscapeCols * 2 + 1}x{EscapeUp + EscapeDown + 1} 格的井框放行(好挖出来)";
                    break;
                }
            }
            return g;
        }

        // 拍快照之前把整个窗口算成一张"禁挖原因"表(_code,0 = 能挖),快照每格查一下表(11-19 实测:每格现算要读 31×31 格找微光,
        // 137×277 的窗口拍一次 175ms,狩猎 1~2 秒发一次寻路就一卡一卡的)。窗口外扩 ShimmerRadius 扫一遍微光、特殊方块,
        // 微光做成"ShimmerRadius 格内"的掩码(方框,横竖各一次滑窗),特殊方块外扩一格
        byte[] _code;
        int _cx0, _cy0, _cw, _ch;
        readonly List<string> _names = new() { null };
        byte CodeOf(string name)
        {
            int i = _names.IndexOf(name);
            if (i < 0) { _names.Add(name); i = _names.Count - 1; }
            return (byte)Math.Min(i, 255);
        }

        public void Prepare(int minX, int minY, int maxX, int maxY)
        {
            minX = Math.Max(0, minX); minY = Math.Max(0, minY);
            maxX = Math.Min(Main.maxTilesX - 1, maxX); maxY = Math.Min(Main.maxTilesY - 1, maxY);
            int cw = maxX - minX + 1, ch = maxY - minY + 1;
            if (cw <= 0 || ch <= 0) { _code = null; return; }
            PrepareShimmer(minX, minY, maxX, maxY);
            var code = new byte[cw * ch];
            // 特殊方块:本身(OwnName)和外扩一格(SpecialName)
            for (int y = minY - 1; y <= maxY + 1; y++)
                for (int x = minX - 1; x <= maxX + 1; x++)
                {
                    if (!Predicates.InBounds(x, y)) continue;
                    var t = Main.tile[x, y];
                    if (!t.HasTile) continue;
                    if (OwnName(t.TileType) is { } own && x >= minX && x <= maxX && y >= minY && y <= maxY)
                    { int i = (y - minY) * cw + (x - minX); if (code[i] == 0) code[i] = CodeOf(own); }
                    // 12-02 bug 8:1.4.5 不可破坏墙(双地牢封锁墙)前面的方块原版挖不动,只这一格本身
                    if (x >= minX && x <= maxX && y >= minY && y <= maxY && UnbreakableWall.At(x, y))
                    { int i = (y - minY) * cw + (x - minX); if (code[i] == 0) code[i] = CodeOf(UnbreakableWall.Name); }
                    if (SpecialName(t.TileType) is { } sp)
                    {
                        byte c = CodeOf(sp);
                        for (int yy = Math.Max(minY, y - 1); yy <= Math.Min(maxY, y + 1); yy++)
                            for (int xx = Math.Max(minX, x - 1); xx <= Math.Min(maxX, x + 1); xx++)
                                code[(yy - minY) * cw + (xx - minX)] = c;
                    }
                }
            // 微光
            if (_shimmer != null)
            {
                byte c = CodeOf("微光");
                for (int y = minY; y <= maxY; y++)
                    for (int x = minX; x <= maxX; x++)
                    {
                        int lx = x - _sx0, ly = y - _sy0;
                        if (lx >= 0 && ly >= 0 && lx < _sw && ly < _sh && _shimmer[ly * _sw + lx]) code[(y - minY) * cw + (x - minX)] = c;
                    }
            }
            // 圆(出生点、NPC 家、晶塔)和框(蓝图、竖井),优先级最高
            foreach (var r in _rects)
            {
                byte c = CodeOf(r.Name);
                bool shaft = IsShaft(r.Name);
                for (int y = Math.Max(minY, r.T); y <= Math.Min(maxY, r.B); y++)
                    for (int x = Math.Max(minX, r.L); x <= Math.Min(maxX, r.R); x++)
                        if (!shaft || !Escaped(x, y)) code[(y - minY) * cw + (x - minX)] = c;
            }
            foreach (var cir in _circles)
            {
                byte c = CodeOf(cir.Name);
                long r2 = (long)cir.R * cir.R;
                for (int y = Math.Max(minY, cir.Y - cir.R); y <= Math.Min(maxY, cir.Y + cir.R); y++)
                    for (int x = Math.Max(minX, cir.X - cir.R); x <= Math.Min(maxX, cir.X + cir.R); x++)
                    {
                        long dx = x - cir.X, dy = y - cir.Y;
                        if (dx * dx + dy * dy <= r2) code[(y - minY) * cw + (x - minX)] = c;
                    }
            }
            foreach (var h in _homes)
            {
                byte c = CodeOf(h.Name);
                int R = HomeRadius;
                for (int y = Math.Max(minY, h.Y - R); y <= Math.Min(maxY, h.Y + R); y++)
                    for (int x = Math.Max(minX, h.X - R); x <= Math.Min(maxX, h.X + R); x++)
                        if (HomeForbids(h.X, h.Y, x, y)) code[(y - minY) * cw + (x - minX)] = c;
            }
            _code = code; _cx0 = minX; _cy0 = minY; _cw = cw; _ch = ch;
        }

        void PrepareShimmer(int minX, int minY, int maxX, int maxY)
        {
            int r = ShimmerRadius;
            int x0 = Math.Max(0, minX - r), y0 = Math.Max(0, minY - r);
            int x1 = Math.Min(Main.maxTilesX - 1, maxX + r), y1 = Math.Min(Main.maxTilesY - 1, maxY + r);
            int w = x1 - x0 + 1, h = y1 - y0 + 1;
            _sx0 = x0; _sy0 = y0; _sw = w; _sh = h;
            _shimmerScanned = true;
            if (w <= 0 || h <= 0) { _shimmer = null; return; }
            var src = new bool[w * h];
            bool any = false;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var t = Main.tile[x0 + x, y0 + y];
                    if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Shimmer) { src[y * w + x] = true; any = true; }
                }
            if (!any) { _shimmer = null; return; }
            // 横向:这一格左右 r 格内有微光
            var row = new bool[w * h];
            for (int y = 0; y < h; y++)
            {
                int last = int.MinValue;
                for (int x = 0; x < w; x++) { if (src[y * w + x]) last = x; if (x - last <= r) row[y * w + x] = true; }
                last = int.MaxValue;
                for (int x = w - 1; x >= 0; x--) { if (src[y * w + x]) last = x; if (last - x <= r) row[y * w + x] = true; }
            }
            // 纵向
            var mask = new bool[w * h];
            for (int x = 0; x < w; x++)
            {
                int last = int.MinValue;
                for (int y = 0; y < h; y++) { if (row[y * w + x]) last = y; if (y - last <= r) mask[y * w + x] = true; }
                last = int.MaxValue;
                for (int y = h - 1; y >= 0; y--) { if (row[y * w + x]) last = y; if (last - y <= r) mask[y * w + x] = true; }
            }
            _shimmer = mask; _sx0 = x0; _sy0 = y0; _sw = w; _sh = h;
        }

        // 这一格在禁挖区里吗。返回原因(null = 能挖)。只问"挖不挖",走不走由规划器照常定
        public string Why(int x, int y)
        {
            if (_code != null)
            {
                int lx = x - _cx0, ly = y - _cy0;
                if (lx >= 0 && ly >= 0 && lx < _cw && ly < _ch) return _names[_code[ly * _cw + lx]];
            }
            // 表外(执行前复核单格、MineWedge):现算
            foreach (var h in _homes)
                if (HomeForbids(h.X, h.Y, x, y)) return h.Name;
            foreach (var c in _circles)
            {
                long dx = x - c.X, dy = y - c.Y;
                if (dx * dx + dy * dy <= (long)c.R * c.R) return c.Name;
            }
            foreach (var r in _rects)
                if (x >= r.L && x <= r.R && y >= r.T && y <= r.B && !(IsShaft(r.Name) && Escaped(x, y))) return r.Name;
            if (ShimmerNear(x, y)) return "微光";
            if (Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && OwnName(Main.tile[x, y].TileType) is { } own) return own;
            if (UnbreakableWall.Blocks(x, y)) return UnbreakableWall.Name;
            // 周围 3×3(含自己)有特殊方块:按行从上到下、行内从左到右,先碰到哪个报哪个
            for (int k = 0; k < 9; k++)
            {
                int nx = x + k % 3 - 1, ny = y + k / 3 - 1;
                if (Predicates.InBounds(nx, ny) && Main.tile[nx, ny] is { HasTile: true } near && SpecialName(near.TileType) is { } name) return name;
            }
            return null;
        }

        // 只是这一格本身不挖(周围照挖):蜂巢块/蜂蜜块(挖开放出蜂蜜、小蜜蜂,地下丛林到处都是,周围再禁一圈就哪都挖不了)、神庙砖
        static string OwnName(int type)
        {
            if (type == TileID.Hive || type == TileID.HoneyBlock) return "蜂巢";   // 酥脆蜂蜜照挖(11-30,烫,挖开没后果)
            if (type == TileID.LihzahrdBrick) return "神庙砖";
            return null;
        }

        public bool Forbids(int x, int y) => Why(x, y) != null;

        // 快照里用:是禁挖就记一笔
        public bool Mark(int x, int y)
        {
            string why = Why(x, y);
            if (why == null) return false;
            MarkedCells++;
            MarkedBy[why] = MarkedBy.TryGetValue(why, out int n) ? n + 1 : 1;
            return true;
        }

        public string MarkedLine()
        {
            var parts = new List<string>();
            foreach (var kv in MarkedBy) parts.Add($"{kv.Key}{kv.Value}");
            return string.Join(" ", parts);
        }

        bool _shimmerScanned;
        bool ShimmerNear(int x, int y)
        {
            int sx = x - _sx0, sy = y - _sy0;
            int rr = ShimmerRadius;
            if (_shimmerScanned && sx >= rr && sy >= rr && sx < _sw - rr && sy < _sh - rr)
                return _shimmer != null && _shimmer[sy * _sw + sx];   // 扫过的范围里没微光就是没有,不用再现查
            // 掩码外(执行时复核单格):现查方框
            int r = ShimmerRadius;
            for (int yy = Math.Max(0, y - r); yy <= Math.Min(Main.maxTilesY - 1, y + r); yy++)
                for (int xx = Math.Max(0, x - r); xx <= Math.Min(Main.maxTilesX - 1, x + r); xx++)
                {
                    var t = Main.tile[xx, yy];
                    if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Shimmer) return true;
                }
            return false;
        }

        // 挖了会出事、或者是别人东西的方块:它本身和它周围一格(托着它的、贴着它的)都不挖
        static string SpecialName(int type)
        {
            if (type == TileID.ShadowOrbs) return "暗影珠/猩红之心";
            if (type == TileID.PlanteraBulb) return "世纪之花球茎";
            if (type == TileID.DemonAltar) return "恶魔祭坛";
            if (type == TileID.LihzahrdAltar) return "神庙祭坛";
            if (type == TileID.Larva) return "蜂王幼虫";
            if (Main.tileContainer[type] || TileID.Sets.BasicChest[type]) return "箱子";
            return null;
        }
    }
}
