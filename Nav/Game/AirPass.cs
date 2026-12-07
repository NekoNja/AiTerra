using System;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【空中目标经过即到】(11-11 主播:"如果目标点在空中,只要经过也算达到,不要搭一个超大平台到达目标点,
    // 最好是到达最近的地点,然后飞到目标点,经过后自然落下即可。比如拾取飞翔之魂")。
    // 目标悬在半空时:先走到附近能直接飞过去的落脚点(正下方优先),按住跳飞过去,身子擦过目标就算到,
    // 之后松手让人自己落下。路上任何时候身子擦过目标也算到
    public static class AirPass
    {
        // 目标下面这么多行内(脚所在行)有地站,就不算空中目标:站在那儿目标就在头顶上,伸手、跳一下就到
        public const int MinRows = 3;
        // 起飞点左右找这么多列
        const int SearchCols = 16;
        const int AboveRows = 8;
        // 身子碰撞箱外扩这么多像素碰到目标格中心就算经过(原版捡东西的吸取范围 42px,这里取小的,坐标目标也适用)
        public const float PassSlackPx = 10f;
        // 能飞多高按估算打个折:翅膀实际升速要爬一会儿才到顶
        const float RiseMargin = 0.85f;

        // 目标格身子过得去,脚行在 [t.Y, t.Y+MinRows] 里、目标左右一列内都没地方站
        public static bool IsAir(TilePos t)
        {
            if (!Predicates.InBounds(t.X, t.Y) || Predicates.IsSolid(t.X, t.Y)) return false;
            // 【联机没同步过来的地方不算空中】(11-15 大肥鱼:去西边猩红、空岛、沙漠,目标那片客户端还没加载,读出来全是空气,
            // 一开工就报 air_unreachable,只好 200 格一段挪过去,失败几十次)。当未知:照常规划,地图不全时寻路会先走一段再接着算
            if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
                for (int x = t.X - 1; x <= t.X + 1; x++)
                    for (int y = t.Y; y <= t.Y + MinRows; y++)
                        if (Predicates.InBounds(x, y) && !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y))) return false;
            // 【液体里的目标不是空中目标】(11-16 bug 2:微光湖里的目标一律报 air_unreachable,开了下水模式也一样)。
            // 目标格或它下面几行有液体:交给规划层,水→岸上(下水模式就游过去)、微光→最近的岸
            for (int y = t.Y; y <= t.Y + MinRows; y++)
                if (Predicates.InBounds(t.X, y) && Main.tile[t.X, y].LiquidAmount > 0) return false;
            for (int x = t.X - 1; x <= t.X + 1; x++)
                for (int y = t.Y; y <= t.Y + MinRows; y++)
                    if (Predicates.CanStand(x, y)) return false;
            return true;
        }

        // 从地上起跳按住跳一直往上,最多能升多少行。逐帧推:起跳那几帧匀速,接着翅膀(原版 WingMovement 竖直部分,
        // 和 JumpTable.WingStep 同一套),飞行时间用完再靠惯性滑到顶。没翅膀(或 /nav_caps 关了翅膀)只算跳。
        // 11-11 测试:恶魔之翼算出 50 来行,巡航实测最高升 53 行
        public static int MaxRiseRows(NavProfile p)
        {
            double y = 0, vy = -p.JumpSpeed;
            for (int t = 0; t < p.JumpHeightTicks; t++) y += vy;
            if (NavSnapshot.UseWings && p.HasWings)
                for (int t = 0; t < p.WingTimeMax; t++)
                {
                    vy -= p.WingAscent;
                    if (vy > 0) vy -= p.WingFallBrake;
                    else if (vy > -p.JumpSpeed * p.WingSlowRiseFrac) vy -= p.WingSlowRise;
                    vy = Math.Max(vy, -p.JumpSpeed * p.WingMaxRiseMult);
                    y += vy;
                }
            for (int t = 0; t < 600 && vy < 0; t++) { vy += p.Gravity; y += Math.Min(0, vy); }
            return (int)(-y * RiseMargin / NavUnits.TilePx);
        }

        // 身子碰撞箱(外扩 PassSlackPx)碰到目标格中心
        public static bool Passed(Player p, TilePos t)
        {
            float cx = t.X * NavUnits.TilePx + NavUnits.TilePx / 2f, cy = t.Y * NavUnits.TilePx + NavUnits.TilePx / 2f;
            return cx >= p.position.X - PassSlackPx && cx <= p.position.X + p.width + PassSlackPx
                && cy >= p.position.Y - PassSlackPx && cy <= p.position.Y + p.height + PassSlackPx;
        }

        // 找起飞点:目标左右 SearchCols 列里,每列从目标那一行往下找第一个站得住的地方(不超过能升的高度),
        // 从那里到目标一路身子都不碰实心块(平台能从下面穿过去)。代价 = 要升的行数 + 横着差的列数×2,正下方最便宜
        public static bool FindLaunch(TilePos t, NavProfile profile, bool avoidWater, out TilePos launch, out string why)
        {
            launch = default;
            int maxRise = MaxRiseRows(profile);
            if (maxRise <= MinRows) { why = $"飞不起来(最多升 {maxRise} 行)"; return false; }
            int minX = Math.Max(1, t.X - SearchCols - 2), maxX = Math.Min(Main.maxTilesX - 2, t.X + SearchCols + 2);
            int minY = Math.Max(1, t.Y - AboveRows - 4), maxY = Math.Min(Main.maxTilesY - 2, t.Y + maxRise + 2);
            var grid = new GridOverlay(NavSnapshot.Capture(minX, minY, maxX, maxY));
            int cols = profile.BodyCols, rows = profile.BodyRows;
            int best = int.MaxValue, tooHigh = 0, blocked = 0, wet = 0;
            for (int d = 0; d <= SearchCols; d++)
                foreach (int s in d == 0 ? new[] { 0 } : new[] { -1, 1 })
                {
                    int x = t.X + s * d;
                    // 身子左边那一列:目标那一列被身子盖住的两种站法
                    for (int left = x - cols + 1; left <= x; left++)
                    {
                        if (left < minX || left + cols - 1 > maxX) continue;
                        int row = -1;
                        // 11-26 P2-9:也从目标上面 AboveRows 行起找(目标挂在浮空平台边上时,平台上就是最近的起飞点,从上面落/飞过去)
                        for (int r = Math.Max(minY + rows, t.Y - AboveRows); r <= t.Y + maxRise && r < maxY; r++)
                        {
                            // 身子塞不进:刚开始几行是目标旁边的东西,跳过;再往下就是这一列被挡住了(落脚点在挡板下面,飞不上去)
                            if ((grid.BodyFlags(left, r, cols, rows) & (GridOverlay.BodyBlocking | GridOverlay.BodyUnsafe)) != 0)
                            { if (r > t.Y + rows) break; continue; }
                            if (grid.Standable(left, r, cols, rows)) { row = r; break; }
                        }
                        if (row < 0) { tooHigh++; continue; }
                        int cost = Math.Abs(row - t.Y) + 2 * d;
                        if (cost >= best) continue;
                        double px = left * NavUnits.TilePx + (cols * NavUnits.TilePx - profile.WidthPx) / 2.0, py = (row + 1) * NavUnits.TilePx - profile.HeightPx;
                        if (avoidWater && NavSnapshot.WaterNearBox(px, py, profile.WidthPx, profile.HeightPx)) { wet++; continue; }
                        if (!LineClear(px, py, profile.WidthPx, profile.HeightPx, t)) { blocked++; continue; }
                        best = cost;
                        // StandAt 认身子盖住的任意一列:给站姿左边那列
                        launch = new TilePos(left, row);
                    }
                }
            if (best == int.MaxValue)
            {
                why = $"左右 {SearchCols} 列内没有能飞过去的落脚点(能升 {maxRise} 行;太高 {tooHigh} 处、路上有挡 {blocked} 处、贴水 {wet} 处)";
                return false;
            }
            why = "";
            return true;
        }

        // 身子(左上角 px,py)沿直线挪到目标格中心,每 4 像素取一次,碰撞箱都不压实心块(平台、虚化的不算)
        public static bool LineClear(double px, double py, int w, int h, TilePos t)
        {
            double fx = px + w / 2.0, fy = py + h / 2.0;
            double tx = t.X * NavUnits.TilePx + NavUnits.TilePx / 2.0, ty = t.Y * NavUnits.TilePx + NavUnits.TilePx / 2.0;
            double len = Math.Sqrt((tx - fx) * (tx - fx) + (ty - fy) * (ty - fy));
            int steps = Math.Max(1, (int)(len / 4));
            for (int i = 1; i <= steps; i++)
            {
                double k = i / (double)steps;
                double cx = fx + (tx - fx) * k, cy = fy + (ty - fy) * k;
                int c0 = (int)Math.Floor((cx - w / 2.0) / NavUnits.TilePx), c1 = (int)Math.Floor((cx + w / 2.0 - 1) / NavUnits.TilePx);
                int r0 = (int)Math.Floor((cy - h / 2.0) / NavUnits.TilePx), r1 = (int)Math.Floor((cy + h / 2.0 - 1) / NavUnits.TilePx);
                for (int x = c0; x <= c1; x++)
                    for (int y = r0; y <= r1; y++)
                        if (BlocksBody(x, y)) return false;
            }
            return true;
        }

        static bool BlocksBody(int x, int y)
        {
            if (!Predicates.InBounds(x, y)) return true;
            var tile = Main.tile[x, y];
            return tile.HasTile && !tile.IsActuated && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];
        }
    }

    // 飞过空中目标:按住跳往上飞,横向朝目标那一列靠,快到了反向刹车;目标在身子下面了就松跳往下落。
    // 身子擦过目标返回 1,飞不过去返回 -1(Why 写原因),还在飞返回 0。移动键全归这里
    public sealed class AirFlight
    {
        // 最多飞这么久
        const int MaxTicks = 60 * 8;
        // 这么多帧离目标没近一点就算被挡住了
        const int StallTicks = 50;
        // 横向离目标那一列这么近就不再按方向键
        const float DeadbandPx = 6f;
        // 照现在的横速再滑这么多帧会冲过头,就反向按
        const float BrakeLookTicks = 14f;

        readonly TilePos _t;
        int _ticks, _stall;
        bool _armed, _left;
        float _best = float.MaxValue;
        public string Why { get; private set; } = "";
        public int Ticks => _ticks;

        public AirFlight(TilePos target) { _t = target; }

        public int Tick(Player p)
        {
            p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlJump = false;
            p.controlHook = false;
            if (AirPass.Passed(p, _t)) return 1;
            // 起跳要新按下跳:上一帧还按着就先松一帧
            if (!_armed)
            {
                if (!p.releaseJump) return 0;
                _armed = true;
            }
            _ticks++;
            string at = $"人在({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)}) 目标({_t.X},{_t.Y}) 飞行时间{p.wingTime:0}";
            if (_ticks > MaxTicks) { Why = $"飞了 {_ticks} 帧没到 {at}"; return -1; }
            if (p.mount.Active || p.pulley || p.grappling[0] >= 0) { Why = $"被打断 坐骑={p.mount.Active} 绳={p.pulley} 钩爪={p.grappling[0] >= 0}"; return -1; }

            float tx = _t.X * NavUnits.TilePx + NavUnits.TilePx / 2f, ty = _t.Y * NavUnits.TilePx + NavUnits.TilePx / 2f;
            float dx = tx - p.Center.X, dy = ty - p.Center.Y;
            float dist = MathF.Abs(dx) + MathF.Abs(dy);
            if (dist < _best - 1f) { _best = dist; _stall = 0; }
            else if (++_stall > StallTicks) { Why = $"{StallTicks} 帧没靠近(多半头顶被挡住) {at}"; return -1; }

            bool grounded = p.velocity.Y == 0f;
            if (grounded && _left && _ticks > 6) { Why = $"起飞后又落回地面 {at}"; return -1; }
            if (!grounded) _left = true;
            // 飞行时间用完、开始往下掉,目标还在头顶上一格以上:到不了了
            if (_left && p.velocity.Y > 0f && p.wingTime <= 0f && dy < -NavUnits.TilePx && p.rocketTime <= 0)
            { Why = $"飞行时间用完还差 {(int)(-dy / NavUnits.TilePx)} 行 {at}"; return -1; }

            // 目标在身子中心上面(或差不多同高)就一直按跳往上飞;在下面就松手往下落
            p.controlJump = dy < NavUnits.TilePx / 2f;

            float vx = p.velocity.X;
            if (MathF.Abs(dx) > DeadbandPx)
            {
                int dir = Math.Sign(dx);
                bool overshoot = Math.Sign(vx) == dir && MathF.Abs(vx) * BrakeLookTicks > MathF.Abs(dx);
                if (overshoot) { if (dir > 0) p.controlLeft = true; else p.controlRight = true; }
                else if (dir > 0) p.controlRight = true; else p.controlLeft = true;
            }
            else if (MathF.Abs(vx) > 1f)
            {
                if (vx > 0) p.controlLeft = true; else p.controlRight = true;
            }
            return 0;
        }
    }
}
