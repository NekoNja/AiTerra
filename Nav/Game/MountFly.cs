using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【飞行坐骑模式:一直骑着飞,过不去就挖】(11-20 主播:"启动飞行坐骑模式以后,就一直使用飞行坐骑,我希望人物能够到任意方块任意位置,
    // 过不去的就挖开,除非到了水下部分坐骑无法使用")。
    // 扫帚/UFO/猪鲨坐骑/海盗船原版是无限悬停(NavSnapshot.BroomStats):上下左右想去哪就去哪、不掉、穿平台,所以寻路就是格子上的 2D 最短路:
    //   状态 = 骑着的身体占的格子框(2 列 × H 行,扫帚 H=3,UFO/猪鲨 4)的左上角;8 方向走一格(斜走要两边都空);
    //   进新格的代价:空/平台/家具/草 ≈ 0;实心 = 挖(3 + 挖掘帧/10,玩家盖的 +30,沙子 +6,烫的 +4);
    //   不进:未知、岩浆、危险格(刺能挖)、水/蜂蜜(水下不用坐骑)、门、挖不动的、禁挖区(出生点/NPC家/晶塔/微光/蓝图/井)、挖开会漏液体的格。
    // 执行:沿路径飞(同一方向的一串格当一段,按刹车距离控速),下一格框里有实心就停在当前格悬停挖开(镐子、斧子),挖完接着飞。
    // 规划不出(要下水、全被挡)或执行卡住:交回普通寻路(nav2,它会先降落下坐骑)。到了就骑着悬停在那儿(不下坐骑,模式开着一直骑)
    public sealed class MountFly
    {
        const float Inf = float.PositiveInfinity;
        const int Margin = 40, MaxExpand = 400000, MaxCells = 2_500_000;

        public readonly List<Point> Path = new();   // 身体框左上角
        public int Digs, Expanded, Mount, BodyRows;
        public bool Partial;   // 只飞到离目标最近处(到了以后剩下的交回普通寻路)
        public long PlanMs;
        public string Why = "";
        int _i, _digTicks, _stall, _ticks, _lastI = -1;
        Point? _digTile;
        float _best = float.MaxValue;
        public int Ticks => _ticks;

        static float BodyH(int mount, Player p) => Player.defaultHeight + NavSnapshot.BroomStats(mount).Boost;

        // 人现在的身体框(按骑着的高度,脚下那行对齐)
        static Point Frame(Player p, int rows)
        {
            int x = (int)MathF.Round((p.Center.X - 16f) / 16f);
            int feet = (int)((p.position.Y + p.height - 1f) / 16f);
            return new Point(x, feet - rows + 1);
        }

        // 脚底比格框底边高 2 像素:原版悬停每帧往下沉 0.001,贴着地板悬停会压进地板 0.2 像素,左右走就被地板当墙挡住(11-20 实测)
        static Vector2 CenterOf(Point s, int rows, float bodyH) => new(s.X * 16f + 16f, (s.Y + rows) * 16f - bodyH / 2f - 2f);

        // ---- 规划 ----
        public static MountFly Plan(Player p, int mount, TilePos goal, int radius, out string why, bool allowDig = true, DigGuard guardIn = null)
        {
            why = "";
            var clock = System.Diagnostics.Stopwatch.StartNew();
            float bodyH = BodyH(mount, p);
            int rows = (int)MathF.Ceiling(bodyH / 16f);
            var start = Frame(p, rows);
            int gx = goal.X - 1, gy = goal.Y - rows + 1;   // 身体框盖住目标列、脚在目标行
            int x0 = Math.Max(2, Math.Min(start.X, gx) - Margin), x1 = Math.Min(Main.maxTilesX - 4, Math.Max(start.X, gx) + Margin);
            int y0 = Math.Max(2, Math.Min(start.Y, gy) - Margin), y1 = Math.Min(Main.maxTilesY - 6, Math.Max(start.Y, gy) + Margin);
            int w = x1 - x0 + 1, h = y1 - y0 + 1;
            if (w <= 0 || h <= 0 || (long)w * h > MaxCells) { why = $"窗口太大 {w}x{h}"; return null; }
            var guard = guardIn ?? DigGuard.ForHunt(p, Math.Max(w, h));
            guard.Prepare(x0, y0, x1 + 1, y1 + rows);
            bool fireSafe = p.fireWalk || p.HasBuff(Terraria.ID.BuffID.ObsidianSkin);
            // 每格代价(懒算);身体框占 x..x+1、y..y+rows-1,框在窗口里所以格子要多算右边一列、下面 rows 行
            int tw = w + 2, th = h + rows + 1;
            var tc = new float[tw * th];
            Array.Fill(tc, float.NaN);
            float TileCost(int x, int y)
            {
                int k = (y - y0) * tw + (x - x0);
                if (k < 0 || k >= tc.Length || x - x0 >= tw) return Inf;
                float v = tc[k];
                if (!float.IsNaN(v)) return v;
                v = CellCost(x, y, guard, fireSafe, allowDig);
                tc[k] = v;
                return v;
            }
            float FrameCost(int fx, int fy, int ox, int oy, bool hasOld)
            {
                float sum = 0;
                for (int yy = fy; yy < fy + rows; yy++)
                    for (int xx = fx; xx <= fx + 1; xx++)
                    {
                        if (hasOld && xx >= ox && xx <= ox + 1 && yy >= oy && yy < oy + rows) continue;
                        float c = TileCost(xx, yy);
                        if (float.IsPositiveInfinity(c)) return Inf;
                        sum += c;
                    }
                return sum;
            }
            bool Free(int fx, int fy) => FrameCost(fx, fy, 0, 0, false) <= 0.5f;
            int Idx(int x, int y) => (y - y0) * w + (x - x0);
            if (start.X < x0 || start.X > x1 || start.Y < y0 || start.Y > y1) { why = "起点出了窗口"; return null; }
            var g = new float[w * h];
            Array.Fill(g, Inf);
            var parent = new int[w * h];
            var open = new PriorityQueue<int, float>();
            int s0 = Idx(start.X, start.Y);
            g[s0] = 0; parent[s0] = -1;
            float H(int x, int y) { int dx = Math.Abs(x - gx), dy = Math.Abs(y - gy); return Math.Max(dx, dy) + 0.414f * Math.Min(dx, dy); }
            int ok = Math.Max(1, Math.Min(radius, 4));
            open.Enqueue(s0, H(start.X, start.Y));
            int found = -1, expanded = 0, bestNode = s0;
            float bestH = H(start.X, start.Y), startH = bestH;
            var closed = new bool[w * h];
            while (open.Count > 0 && expanded < MaxExpand)
            {
                int cur = open.Dequeue();
                if (closed[cur]) continue;
                closed[cur] = true;
                expanded++;
                int cx = cur % w + x0, cy = cur / w + y0;
                float hc = H(cx, cy);
                if (hc < bestH) { bestH = hc; bestNode = cur; }
                // 到了:身体框盖住目标列附近、脚在目标行附近
                if (Math.Abs(cx - gx) <= ok && Math.Abs(cy - gy) <= ok && (cx <= goal.X && cx + 1 >= goal.X || ok > 1)) { found = cur; break; }
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = cx + dx, ny = cy + dy;
                        if (nx < x0 || nx > x1 || ny < y0 || ny > y1) continue;
                        int ni = Idx(nx, ny);
                        if (closed[ni]) continue;
                        float step;
                        if (dx != 0 && dy != 0)
                        {
                            // 斜着走:两边的直走框都要空(不切角、不斜着挖)
                            if (!Free(cx + dx, cy) || !Free(cx, cy + dy) || !Free(nx, ny)) continue;
                            step = 1.414f;
                        }
                        else
                        {
                            float fc = FrameCost(nx, ny, cx, cy, true);
                            if (float.IsPositiveInfinity(fc)) continue;
                            step = 1f + fc;
                        }
                        float ng = g[cur] + step;
                        if (ng >= g[ni]) continue;
                        g[ni] = ng; parent[ni] = cur;
                        open.Enqueue(ni, ng + H(nx, ny));
                    }
            }
            bool partial = false;
            if (found < 0)
            {
                why = open.Count == 0 ? $"没路(展开 {expanded})" : $"展开超上限 {expanded}";
                // 到不了(目标在水下、被挖不动的东西围着):先飞到能飞到的离目标最近处,剩下的交给普通寻路(主播:水下才不用坐骑)
                if (bestH > startH - 8f) return null;
                found = bestNode; partial = true;
                why += $",先飞到最近处(离目标 {bestH:0} 格)";
            }
            var mf = new MountFly { Mount = mount, BodyRows = rows, Expanded = expanded, Partial = partial };
            for (int k = found; k >= 0; k = parent[k]) mf.Path.Add(new Point(k % w + x0, k / w + y0));
            mf.Path.Reverse();
            var dug = new HashSet<Point>();
            for (int k = 1; k < mf.Path.Count; k++)
            {
                var a = mf.Path[k];
                for (int yy = a.Y; yy < a.Y + rows; yy++)
                    for (int xx = a.X; xx <= a.X + 1; xx++)
                        if (NavSnapshot.CellAt(xx, yy).Has(NavCellFlags.Solid | NavCellFlags.Spike | NavCellFlags.Web)) dug.Add(new Point(xx, yy));
            }
            mf.Digs = dug.Count;
            mf.PlanMs = clock.ElapsedMilliseconds;
            return mf;
        }

        // 一格的代价:0 = 身子能直接过;正数 = 要挖(越大越不想挖);Inf = 不进
        static float CellCost(int x, int y, DigGuard guard, bool fireSafe, bool allowDig)
        {
            if (!Predicates.InBounds(x, y)) return Inf;
            var c = NavSnapshot.CellAt(x, y);
            if (c.Has(NavCellFlags.Unknown | NavCellFlags.Lava)) return Inf;
            // 水下不用坐骑:有水的格(浅水洼除外)不进
            if (c.Has(NavCellFlags.Water | NavCellFlags.Honey) && c.LiquidAmount >= 96) return Inf;
            float extra = c.Has(NavCellFlags.Water | NavCellFlags.Honey | NavCellFlags.Wade) ? 2f : 0f;
            if (c.Has(NavCellFlags.Hazard) && !c.Has(NavCellFlags.Spike | NavCellFlags.Web)) return Inf;
            if (c.Has(NavCellFlags.Door)) return Inf;
            if (!c.Has(NavCellFlags.Solid | NavCellFlags.Spike | NavCellFlags.Web))
                return extra + (c.Has(NavCellFlags.Thorn) ? 3f : 0f);
            if (!allowDig || c.Has(NavCellFlags.Unbreakable) || guard.Forbids(x, y)) return Inf;
            // 挖开会放出液体(水/岩浆/蜂蜜从旁边灌进来):不挖
            foreach (var (ax, ay) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
                if (Predicates.InBounds(ax, ay) && Main.tile[ax, ay].LiquidAmount > 0 && !Predicates.IsSolid(ax, ay)) return Inf;
            float cost = 3f + c.MineTicks / 10f + extra;
            if (c.Has(NavCellFlags.Built)) cost += 30f;
            if (c.Has(NavCellFlags.Falling)) cost += 6f;
            if (c.Has(NavCellFlags.Hot) && !fireSafe) cost += 4f;
            return cost;
        }

        // ---- 执行 ----
        // 1 = 到了,0 = 进行中,-1 = 失败(Why),2 = 要重算(卡住)
        public int Tick(Player p, out Point? dig)
        {
            dig = null;
            _ticks++;
            p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlJump = false;
            if (p.wet && !p.lavaWet) { Why = "进水了(水下不用坐骑)"; return -1; }
            if (p.grapCount > 0 || p.pulley) { Why = "挂着钩爪/绳子"; return -1; }
            if (!(p.mount.Active && p.mount.Type == Mount))
            {
                if (p.mount.Active) p.mount.Dismount(p);
                if (!p.mount.CanMount(Mount, p)) { Why = "骑不上"; return -1; }
                p.mount.SetMount(Mount, p);
                if (!p.mount.Active) { Why = "骑不上"; return -1; }
                return 0;
            }
            float bodyH = BodyH(Mount, p);
            int last = Path.Count - 1;
            Vector2 pos = p.Center;
            // 往前推进:下一格框已经空了、人离它不比离当前格远
            // (追前视点会抄近路:往后 60 格里找离人最近的那格,中间的框都已经空了才跳过去)
            {
                float bd = Vector2.Distance(pos, CenterOf(Path[_i], BodyRows, bodyH));
                int bi = _i;
                for (int j = _i + 1; j <= Math.Min(last, _i + 60); j++)
                {
                    if (FrameSolid(Path[j]) != null) break;
                    float dj = Vector2.Distance(pos, CenterOf(Path[j], BodyRows, bodyH));
                    if (dj <= bd + 2f) { bd = dj; bi = j; }
                }
                _i = bi;
            }
            if (_i != _lastI) { _lastI = _i; _stall = 0; } else if (++_stall > 240) { Why = $"卡在第 {_i}/{last} 格 {_stall} 帧"; return 2; }
            // 当前格(塌下来的沙)或下一格有实心:悬停在当前格,挖它
            var block = FrameSolid(Path[_i]) ?? (_i < last ? FrameSolid(Path[_i + 1]) : null);
            Vector2 target;
            if (block is { } b)
            {
                if (_digTile != b) { _digTile = b; _digTicks = 0; }
                if (++_digTicks > 600) { Why = $"挖不动 ({b.X},{b.Y})"; return -1; }
                dig = b;
                _stall = 0;
                target = CenterOf(Path[_i], BodyRows, bodyH);
            }
            else
            {
                _digTile = null;
                if (_i >= last && Vector2.Distance(pos, CenterOf(Path[last], BodyRows, bodyH)) < 10f && p.velocity.Length() < 1.5f) return 1;
                // 停点:往后第一个还要挖的框(或终点);到停点的路长决定最快能飞多快(刹得住)
                int stop = _i; float rem = 0f;
                while (stop < last && stop - _i < 120 && FrameSolid(Path[stop + 1]) == null)
                {
                    rem += Vector2.Distance(CenterOf(Path[stop], BodyRows, bodyH), CenterOf(Path[stop + 1], BodyRows, bodyH));
                    stop++;
                }
                if (stop - _i >= 120) rem = 1e6f;
                // 往前看:离人 L 像素以内、身子沿直线扫过去不碰东西的最远路径点(拐弯不再一格格刹停)
                float L = MathF.Max(48f, p.velocity.Length() * 16f + 32f);
                int look = Math.Min(stop, _i + 1);
                for (int j = Math.Min(stop, _i + 60); j > _i; j--)
                {
                    var cj = CenterOf(Path[j], BodyRows, bodyH);
                    if (Vector2.Distance(pos, cj) > L) continue;
                    if (SweepClear(pos, cj, p.width, bodyH)) { look = j; break; }
                }
                target = CenterOf(Path[look], BodyRows, bodyH);
                Pursue(p, target, rem + Vector2.Distance(pos, CenterOf(Path[_i], BodyRows, bodyH)), look == stop);
            }
            if (block != null) Steer(p, target);
            // 解卡:40 帧没推进、人也不动,往上点几帧(贴着地板/斜坡被卡住时离开接触面)
            else if (_stall > 40 && _stall % 30 < 4 && p.velocity.Length() < 0.3f) { p.controlJump = p.controlUp = true; p.controlDown = false; }
            if (_stall > 0 && _stall % 60 == 0)
                DiagLog.Write($"[mountfly] 不动 {_stall} 帧 第{_i}/{last}格 框({Path[_i].X},{Path[_i].Y}) 人中心({pos.X / 16f:0.0},{pos.Y / 16f:0.0}) v=({p.velocity.X:0.00},{p.velocity.Y:0.00}) 目标({target.X / 16f:0.0},{target.Y / 16f:0.0})"
                    + $" 键 左{p.controlLeft} 右{p.controlRight} 跳{p.controlJump} 下{p.controlDown} 坐骑{p.mount.Type} 下一框{(_i < last ? $"({Path[_i + 1].X},{Path[_i + 1].Y})" : "-")} 挖{(block is { } bb ? $"({bb.X},{bb.Y})" : "-")}");
            // 远离目标的整体进度(防原地打转)
            float distLeft = (last - _i) * 16f + Vector2.Distance(pos, CenterOf(Path[_i], BodyRows, bodyH));
            if (distLeft < _best - 4f) _best = distLeft;
            if (_ticks > 600 + Path.Count * 20 + Digs * 90) { Why = $"超时 {_ticks} 帧(第 {_i}/{last} 格)"; return 2; }
            return 0;
        }

        Point? FrameSolid(Point s)
        {
            for (int y = s.Y; y < s.Y + BodyRows; y++)
                for (int x = s.X; x <= s.X + 1; x++)
                {
                    var c = NavSnapshot.CellAt(x, y);
                    if (c.Has(NavCellFlags.Solid | NavCellFlags.Spike | NavCellFlags.Web)) return new Point(x, y);
                }
            return null;
        }

        // 身子(中心 a→b 直线)扫过去碰不碰实心/刺/网
        static bool SweepClear(Vector2 a, Vector2 b, int w, float h)
        {
            float len = Vector2.Distance(a, b);
            int n = Math.Max(1, (int)(len / 6f));
            for (int i = 1; i <= n; i++)
            {
                var c = Vector2.Lerp(a, b, i / (float)n);
                int x0 = (int)MathF.Floor((c.X - w / 2f + 1f) / 16f), x1 = (int)MathF.Floor((c.X + w / 2f - 1f) / 16f);
                int y0 = (int)MathF.Floor((c.Y - h / 2f + 1f) / 16f), y1 = (int)MathF.Floor((c.Y + h / 2f - 1f) / 16f);
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                        if (NavSnapshot.CellAt(x, y).Has(NavCellFlags.Solid | NavCellFlags.Spike | NavCellFlags.Web)) return false;
            }
            return true;
        }

        // 追前视点:方向朝它,速度按到停点的路长刹得住(悬停坐骑上下左右加速都约 a),到了停点附近对准
        void Pursue(Player p, Vector2 target, float stopDist, bool atStop)
        {
            var s = NavSnapshot.BroomStats(Mount);
            Vector2 d = target - p.Center;
            float dl = d.Length();
            if (atStop && dl < 24f) { Steer(p, target); return; }
            float a = s.Accel * 0.9f;
            float mag = MathF.Min(s.Run, MathF.Sqrt(2f * a * MathF.Max(0f, stopDist - 4f)));
            Vector2 v = dl > 0.5f ? d / dl * mag : Vector2.Zero;
            v.Y = Math.Clamp(v.Y, -8f, 8f);
            if (p.velocity.X < v.X - 0.2f) p.controlRight = true;
            else if (p.velocity.X > v.X + 0.2f) p.controlLeft = true;
            bool up = p.velocity.Y > v.Y + 0.08f, down = p.velocity.Y < v.Y - 0.08f;
            if (up && p.velocity.Y == 0f && (_ticks & 3) == 3) up = false;
            // 站在地上(平台上)要往下:悬停坐骑站着不加重力、按下也不动,先点一帧跳离地,下一帧再按下穿平台
            if (down && p.velocity.Y == 0f) { up = (_ticks & 7) == 0; down = !up; }
            p.controlJump = up; p.controlUp = up; p.controlDown = down;
        }

        // 悬停坐骑的按键:横向按刹车距离要速度(反向键每帧约减 0.3),竖直按坐骑加速(上升/下降都是 a,上限 8)
        void Steer(Player p, Vector2 target)
        {
            var s = NavSnapshot.BroomStats(Mount);
            Vector2 d = target - p.Center;
            float vxWant = Math.Sign(d.X) * MathF.Min(s.Run, MathF.Sqrt(2f * 0.3f * MathF.Abs(d.X)) * 0.85f);
            if (MathF.Abs(d.X) < 1.5f) vxWant = 0f;
            if (p.velocity.X < vxWant - 0.2f) p.controlRight = true;
            else if (p.velocity.X > vxWant + 0.2f) p.controlLeft = true;
            float vyWant = Math.Sign(d.Y) * MathF.Min(8f, MathF.Sqrt(2f * s.Accel * MathF.Abs(d.Y)) * 0.8f);
            if (MathF.Abs(d.Y) < 1.5f) vyWant = 0f;
            bool up = p.velocity.Y > vyWant + 0.08f, down = p.velocity.Y < vyWant - 0.08f;
            // 站在地上要往上:地上按"上"直接离地,按住不放原版不再起,隔帧松一下
            if (up && p.velocity.Y == 0f && (_ticks & 3) == 3) up = false;
            // 站在地上(平台上)要往下:悬停坐骑站着不加重力、按下也不动,先点一帧跳离地,下一帧再按下穿平台
            if (down && p.velocity.Y == 0f) { up = (_ticks & 7) == 0; down = !up; }
            p.controlJump = up; p.controlUp = up; p.controlDown = down;
        }
    }
}
