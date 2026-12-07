using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Terraria;
using Terraria.ModLoader;
using AiTerra.Terrain;

namespace AiTerra.Nav.Game
{
    // 【大地图上看寻路题、画校准】(11-23,NavCalib.cs)。全屏地图(M)里按 K 进/出:
    //   左边工具列表点一下 / [ ]   换工具:看题 / 偏好路线 / 该挖 / 禁行框
    //   , .                        上一道 / 下一道题(看题工具里左键点路线或起终点也能选)
    //   左键                        偏好路线/该挖:接着当前这条线加一个点(第一下新起一条);禁行框:点两下定对角
    //   Ctrl+左键                   另起一条线
    //   X                           这条线画完(下一下新起一条)
    //   Alt+左键                    抓起离鼠标最近的校准点,再左键点一下放到那里(拖改)
    //   Shift+左键                  删掉离鼠标最近的校准点(线只剩一个点就整条删)/ 鼠标所在的禁行框
    //   右键                        有抓着的点/半个框就取消,没有就撤销上一笔
    //   V                           显示:全部题 / 只看选中的题 / 不画题(只看校准)
    //   C                           画哪次:校准后 / 校准前 / 前后都画(前 = 细灰线)
    //   P                           按现在的校准把全部题重新规划(前后各一次,后台算,几秒)
    //   R                           点亮整张地图
    //   左键拖动                    照常移地图
    // 坐标换算和人工地表线一样走地图图层上下文(见 ManualSurfaceMap)
    public class NavCalibMap : ModSystem
    {
        public static bool Active;
        public static int Tool;       // 0 看题 1 偏好路线 2 该挖 3 禁行框
        public static int View;       // 0 全部题 1 只看选中 2 不画题
        public static int Which;      // 0 校准后 1 校准前 2 前后都画
        public static int Selected;   // 选中的题 id
        static readonly string[] ToolNames = { "看题", "偏好路线", "该挖", "禁行框" };
        static readonly string[] ToolKinds = { "", "prefer", "dig", "avoid" };
        static readonly string[] ViewNames = { "全部题", "只看选中", "不画题" };
        static readonly string[] WhichNames = { "校准后", "校准前", "前后都画" };
        const Keys ToggleKey = Keys.K;   // J 是原版快速回魔、Enter 会开聊天框,不用
        const int DragPx = 6;

        public static readonly Color[] KindColors =
        {
            new(235, 235, 235), new(120, 255, 80), new(140, 140, 150), new(255, 80, 255), new(255, 140, 0),
            new(255, 235, 0), new(60, 220, 255), new(170, 110, 255), new(40, 100, 255), new(90, 90, 90),
        };
        static readonly Color PreferColor = new(80, 255, 140), DigColor = new(200, 110, 40), AvoidColor = new(255, 40, 40);

        static bool _keyWas, _leftWas, _rightWas, _othersWas, _enterWas;
        static readonly Dictionary<Keys, bool> _was = new();
        static Vector2 _leftDown;
        static Point? _corner;
        static int _openLine;              // 正在画的线的 id(0 = 下一下新起一条)
        static (int id, int index)? _grab; // Alt 抓起的点
        static string _last = "";
        static Texture2D _px;

        public static void SetActive(bool on)
        {
            Active = on; _corner = null; _grab = null; _openLine = 0;
            if (on)
            {
                if (ManualSurfaceMap.Active) ManualSurfaceMap.SetActive(false);   // 几个大地图模式别同时吃鼠标
                if (BiomeLabelMap.Active) BiomeLabelMap.SetActive(false);
                _othersWas = false;
                if (Selected == 0 && NavCalib.Problems.Count > 0) Selected = NavCalib.Problems[0].Id;
            }
        }

        public static void SetTool(int t) { Tool = Math.Clamp(t, 0, 3); _corner = null; _grab = null; _openLine = 0; _last = "工具:" + ToolNames[Tool]; }

        static Vector2 _mapPos, _mapOffset; static float _mapScale; static bool _haveCtx;
        internal static void SetContext(Vector2 pos, Vector2 offset, float scale) { _mapPos = pos; _mapOffset = offset; _mapScale = scale; _haveCtx = true; }
        static Vector2 MapPos => _haveCtx ? _mapPos : Main.mapFullscreenPos;
        static Vector2 MapOffset => _haveCtx ? _mapOffset : new Vector2(Main.screenWidth, Main.screenHeight) / 2f;
        static float MapScale => _haveCtx ? _mapScale : Main.mapFullscreenScale;
        public static Point ScreenToTile(float sx, float sy) => new(
            (int)Math.Floor((sx - MapOffset.X) / MapScale + MapPos.X), (int)Math.Floor((sy - MapOffset.Y) / MapScale + MapPos.Y));
        static Vector2 TileToScreen(float tx, float ty) => (new Vector2(tx, ty) - MapPos) * MapScale + MapOffset;

        static bool Ctrl => Main.keyState.IsKeyDown(Keys.LeftControl) || Main.keyState.IsKeyDown(Keys.RightControl);
        static bool Alt => Main.keyState.IsKeyDown(Keys.LeftAlt) || Main.keyState.IsKeyDown(Keys.RightAlt);
        static bool Shift => Main.keyState.IsKeyDown(Keys.LeftShift) || Main.keyState.IsKeyDown(Keys.RightShift);
        static bool Edge(Keys k)
        {
            bool d = !Main.drawingPlayerChat && Main.keyState.IsKeyDown(k);
            _was.TryGetValue(k, out bool w);
            _was[k] = d;
            return d && !w;
        }

        public override void OnWorldUnload() { Active = false; _corner = null; _grab = null; _openLine = 0; _haveCtx = false; Selected = 0; }

        public static void SelectStep(int d)
        {
            var ps = NavCalib.Problems;
            if (ps.Count == 0) { _last = "还没有题"; return; }
            int i = ps.FindIndex(p => p.Id == Selected);
            i = i < 0 ? 0 : (i + d + ps.Count) % ps.Count;
            Selected = ps[i].Id;
            _last = "选中题 #" + Selected;
            // 地图挪到这道题中间
            var p = ps[i];
            Main.mapFullscreenPos = new Vector2((p.Fx + p.Tx) / 2f, (p.Fy + p.Ty) / 2f);
        }

        public static void ReplanAll()
        {
            foreach (var p in NavCalib.Problems) { NavCalibRunner.QueuePlan(p.Id, false); NavCalibRunner.QueuePlan(p.Id, true); }
            _last = $"重新规划 {NavCalib.Problems.Count} 道题(前后各一次),后台算";
        }

        // ---------- 点击(鼠标或 HTTP 模拟) ----------

        public static string Click(float sx, float sy, bool ctrl, bool shift, bool alt)
        {
            var t = ScreenToTile(sx, sy);
            if (t.X < 0 || t.Y < 0 || t.X >= Main.maxTilesX || t.Y >= Main.maxTilesY) return _last = "点在地图外";
            float r = Math.Max(2f, 14f / MapScale);
            if (shift)
            {
                _corner = null; _grab = null;
                var n = NavCalib.Nearest(t.X, t.Y, r);
                if (n is not { } h) return _last = "附近没有校准";
                NavCalib.RemovePoint(h.it.Id, Math.Max(0, h.index));
                if (h.it.Id == _openLine && (h.it.Kind == "avoid" || h.it.Pts.Length <= 1)) _openLine = 0;
                return _last = h.index < 0 || h.it.Pts.Length <= 1 ? $"删掉{NavCalib.KindOfItem(h.it.Kind)} #{h.it.Id}" : $"删掉 #{h.it.Id} 的第 {h.index + 1} 个点";
            }
            if (alt)
            {
                var n = NavCalib.Nearest(t.X, t.Y, r);
                if (n is not { } h || h.index < 0) return _last = "附近没有校准点可抓(禁行框用 Shift 删了重画)";
                _grab = (h.it.Id, h.index);
                return _last = $"抓起 #{h.it.Id} 第 {h.index + 1} 个点,左键点新位置放下(右键取消)";
            }
            if (_grab is { } g)
            {
                _grab = null;
                return _last = NavCalib.MovePoint(g.id, g.index, new[] { t.X, t.Y }) ? $"#{g.id} 第 {g.index + 1} 个点挪到 ({t.X},{t.Y})" : "那个点没了";
            }
            switch (Tool)
            {
                case 0:
                    return _last = PickProblem(sx, sy);
                case 1:
                case 2:
                {
                    string kind = ToolKinds[Tool];
                    var open = Array.Find(NavCalib.Items, i => i.Id == _openLine);
                    if (ctrl || open == null || open.Kind != kind)
                    {
                        var it = NavCalib.Add(kind, new[] { new[] { t.X, t.Y } }, 0, Selected > 0 ? $"题#{Selected}" : "", "主播");
                        _openLine = it.Id;
                        return _last = $"新{ToolNames[Tool]} #{it.Id} 第一个点 ({t.X},{t.Y})";
                    }
                    NavCalib.Append(open.Id, new[] { t.X, t.Y });
                    return _last = $"{ToolNames[Tool]} #{open.Id} 加点 ({t.X},{t.Y})";
                }
                default:
                {
                    if (_corner is not Point a) { _corner = new Point(t.X, t.Y); return _last = $"禁行框第一个角 ({t.X},{t.Y}),再点对角"; }
                    _corner = null;
                    var it = NavCalib.Add("avoid", new[] { new[] { Math.Min(a.X, t.X), Math.Min(a.Y, t.Y) }, new[] { Math.Max(a.X, t.X), Math.Max(a.Y, t.Y) } }, 0, Selected > 0 ? $"题#{Selected}" : "", "主播");
                    return _last = $"禁行框 #{it.Id} ({Math.Min(a.X, t.X)},{Math.Min(a.Y, t.Y)})~({Math.Max(a.X, t.X)},{Math.Max(a.Y, t.Y)})";
                }
            }
        }

        public static string RightClick()
        {
            if (_grab != null) { _grab = null; return _last = "放下抓着的点(没挪)"; }
            if (_corner != null) { _corner = null; return _last = "取消半个框"; }
            return _last = NavCalib.Undo() ? "撤销上一笔" : "没有可撤的";
        }

        static string PickProblem(float sx, float sy)
        {
            var m = new Vector2(sx, sy);
            int best = 0; float bd = 24f * 24f;
            foreach (var p in NavCalib.Problems)
            {
                void Try(float x, float y) { float d = Vector2.DistanceSquared(TileToScreen(x, y), m); if (d < bd) { bd = d; best = p.Id; } }
                Try(p.Fx, p.Fy); Try(p.Tx, p.Ty);
                var pl = p.LastPlan(true) ?? p.LastPlan(false);
                if (pl != null) for (int i = 0; i < pl.Cells.Length; i += 2) Try(pl.Cells[i][0], pl.Cells[i][1]);
                var run = p.LastRun(true) ?? p.LastRun(false);
                if (run != null) for (int i = 0; i < run.Track.Count; i += 2) Try(run.Track[i][0], run.Track[i][1]);
            }
            if (best == 0) return "附近没有题";
            Selected = best;
            return "选中题 #" + best;
        }

        // ---------- 说明文字(UI 段) ----------

        public override void PostDrawFullscreenMap(ref string mouseText)
        {
            if (Main.dedServ) return;
            bool key = !Main.drawingPlayerChat && Main.keyState.IsKeyDown(ToggleKey);
            if (key && !_keyWas) SetActive(!Active);
            _keyWas = key;
            bool others = ManualSurfaceMap.Active || BiomeLabelMap.Active;
            if (Active && others && !_othersWas) SetActive(false);   // 地表线/群系框刚被打开:让给它们
            _othersWas = others;
            if (!Active) return;
            if (Edge(Keys.OemOpenBrackets)) SetTool((Tool + 3) % 4);
            if (Edge(Keys.OemCloseBrackets)) SetTool((Tool + 1) % 4);
            if (Edge(Keys.OemComma)) SelectStep(-1);
            if (Edge(Keys.OemPeriod)) SelectStep(1);
            if (Edge(Keys.V)) View = (View + 1) % ViewNames.Length;
            if (Edge(Keys.C)) Which = (Which + 1) % WhichNames.Length;
            if (Edge(Keys.P)) ReplanAll();
            if (Edge(Keys.R)) _last = BiomeLabelMap.RevealAll();
            bool enter = !Main.drawingPlayerChat && Main.keyState.IsKeyDown(Keys.X);
            if (enter && !_enterWas && _openLine != 0) { _openLine = 0; _last = "这条线画完了"; }
            _enterWas = enter;

            // 写在屏幕顶上、左边列表右侧(11-23 放底下时压在地图中间,挡路线)
            string help = "寻路校准(K 退出):[ ] 换工具  , . 换题  左键加点/选题  Ctrl+左键新线  X 线画完  Alt+左键抓点再点放下  Shift+左键删  右键撤销\n" +
                          $"V 显示:{ViewNames[View]}   C 画哪次:{WhichNames[Which]}   P 按校准重新规划全部题   R 点亮地图   校准{(NavCalib.Enabled ? "生效中" : "已关(enable)")}:{NavCalib.Items.Length} 条   " +
                          $"规划排队 {NavCalibRunner.PlanPending}   实跑:{NavCalibRunner.RunStatus}\n" +
                          SelectedText() + (_last != "" ? "\n上一步:" + _last : "");
            Utils.DrawBorderString(Main.spriteBatch, help, new Vector2(190, 12), Color.White, 0.8f);
        }

        static string PlanText(PlanRec r) => r == null ? "没算" : !r.Found ? $"没路({r.Reason})" :
            $"代价 {r.Cost:0} 粗格 {r.Cells.Length} 挖 {r.KindCells[NavCalib.KDig]} 搭 {r.KindCells[NavCalib.KBuild]} 飞 {r.KindCells[NavCalib.KFly]} 绳 {r.KindCells[NavCalib.KRope]}{(r.CalibCells > 0 ? $" 走校准格 {r.CalibCells}" : "")}";
        static string RunText(RunRec r) => r == null ? "没跑" : $"{r.State}{(r.State != "arrived" && r.Reason.Length > 0 ? "/" + r.Reason : "")} {r.Seconds:0.#}秒 重规划 {r.Replans}/{r.CorridorReplans}";

        static string SelectedText()
        {
            var p = NavCalib.Find(Selected);
            if (p == null) return NavCalib.Problems.Count == 0 ? "还没有题(agent 用 /nav_calib submit 出题)" : $"共 {NavCalib.Problems.Count} 道题,, . 选一道";
            return $"题 #{p.Id} {p.Name} ({p.Fx},{p.Fy})→({p.Tx},{p.Ty})   规划 前:{PlanText(p.LastPlan(false))}  后:{PlanText(p.LastPlan(true))}\n" +
                   $"        实跑 前:{RunText(p.LastRun(false))}  后:{RunText(p.LastRun(true))}";
        }

        // ---------- 地图图层里:点击 + 画 ----------

        static Rectangle LegendRow(int i) => new(16, 80 + i * 24, 150, 22);

        internal static void LayerDraw(ref string mouseText)
        {
            var mouse = Main.MouseScreen;
            if (Main.mouseLeft && !_leftWas) _leftDown = mouse;
            if (!Main.mouseLeft && _leftWas && Vector2.Distance(mouse, _leftDown) <= DragPx)
            {
                int hit = -1;
                for (int i = 0; i < 4; i++) if (LegendRow(i).Contains((int)mouse.X, (int)mouse.Y)) hit = i;
                if (hit >= 0) SetTool(hit);
                else Click(mouse.X, mouse.Y, Ctrl, Shift, Alt);
            }
            if (Main.mouseRight && !_rightWas) RightClick();
            _leftWas = Main.mouseLeft; _rightWas = Main.mouseRight;
            Draw(mouse, ref mouseText);
        }

        static void Draw(Vector2 mouse, ref string mouseText)
        {
            var sb = Main.spriteBatch;
            if (_px == null) { _px = new Texture2D(sb.GraphicsDevice, 1, 1); _px.SetData(new[] { Color.White }); }
            float scale = MapScale;
            float lineW = Math.Clamp(scale * 1.0f, 3f, 6f);

            // 校准:偏好绿带、该挖棕带、禁行红框
            foreach (var it in NavCalib.Items)
            {
                if (it.Kind == "avoid")
                {
                    if (it.Pts.Length < 2) continue;
                    var p0 = TileToScreen(it.Pts[0][0], it.Pts[0][1]); var p1 = TileToScreen(it.Pts[1][0] + 1, it.Pts[1][1] + 1);
                    if (p1.X < -50 || p1.Y < -50 || p0.X > Main.screenWidth + 50 || p0.Y > Main.screenHeight + 50) continue;
                    sb.Draw(_px, new Rectangle((int)p0.X, (int)p0.Y, (int)(p1.X - p0.X), (int)(p1.Y - p0.Y)), AvoidColor * 0.25f);
                    Box(sb, p0, p1, AvoidColor, 2.5f);
                    Utils.DrawBorderString(sb, $"禁#{it.Id}", p0 + new Vector2(3, 1), AvoidColor, 0.7f);
                    continue;
                }
                var col = it.Kind == "dig" ? DigColor : PreferColor;
                float w = (it.Width > 0 ? it.Width : it.Kind == "dig" ? NavCalib.DigWidth : NavCalib.PreferWidth) * 2f * scale;
                for (int k = 0; k + 1 < it.Pts.Length; k++)
                {
                    var a = TileToScreen(it.Pts[k][0] + 0.5f, it.Pts[k][1] + 0.5f); var b = TileToScreen(it.Pts[k + 1][0] + 0.5f, it.Pts[k + 1][1] + 0.5f);
                    RawLine(sb, a, b, col * 0.22f, Math.Max(w, 4f));
                    Line(sb, a, b, col, lineW);
                }
                for (int k = 0; k < it.Pts.Length; k++)
                {
                    var p = TileToScreen(it.Pts[k][0] + 0.5f, it.Pts[k][1] + 0.5f);
                    bool grabbed = _grab is { } g && g.id == it.Id && g.index == k;
                    Dot(sb, p, grabbed ? 12f : 8f, grabbed ? Color.White : col);
                    if (k == 0) Utils.DrawBorderString(sb, $"{(it.Kind == "dig" ? "挖" : "偏")}#{it.Id}", p + new Vector2(6, -18), col, 0.7f);
                }
            }

            // 题:规划路线(粗格,按走法上色)、航点、实跑轨迹、重规划/失败点
            var marks = new List<(Vector2 p, string text)>();
            if (View != 2)
                foreach (var p in NavCalib.Problems)
                {
                    bool sel = p.Id == Selected;
                    if (View == 1 && !sel) continue;
                    float dim = sel || NavCalib.Problems.Count == 1 ? 1f : 0.55f;
                    if (Which == 2)
                    {
                        DrawPlan(sb, p.LastPlan(false), lineW * 0.7f, 0.9f * dim, gray: true);
                        DrawPlan(sb, p.LastPlan(true), lineW, dim, gray: false);
                        DrawRun(sb, p.LastRun(false), lineW * 0.5f, 0.6f * dim, true, marks, sel);
                        DrawRun(sb, p.LastRun(true), lineW * 0.6f, dim, false, marks, sel);
                    }
                    else
                    {
                        bool c = Which == 0;
                        DrawPlan(sb, p.LastPlan(c) ?? (c ? p.LastPlan(false) : null), lineW, dim, gray: false);
                        DrawRun(sb, p.LastRun(c), lineW * 0.6f, dim, false, marks, sel);
                    }
                    var s = TileToScreen(p.Fx + 0.5f, p.Fy + 0.5f); var e = TileToScreen(p.Tx + 0.5f, p.Ty + 0.5f);
                    Dot(sb, s, sel ? 14f : 10f, new Color(40, 230, 60));
                    Dot(sb, e, sel ? 14f : 10f, new Color(255, 50, 50));
                    Utils.DrawBorderString(sb, $"#{p.Id}起", s + new Vector2(8, -10), sel ? Color.Yellow : Color.White, 0.75f);
                    Utils.DrawBorderString(sb, $"#{p.Id}终", e + new Vector2(8, -10), sel ? Color.Yellow : Color.White, 0.75f);
                    marks.Add((s, $"题 #{p.Id} 起点 ({p.Fx},{p.Fy})"));
                    marks.Add((e, $"题 #{p.Id} 终点 ({p.Tx},{p.Ty})"));
                }

            var t = ScreenToTile(mouse.X, mouse.Y);
            if (_corner is Point a0)
            {
                var q0 = TileToScreen(Math.Min(a0.X, t.X), Math.Min(a0.Y, t.Y)); var q1 = TileToScreen(Math.Max(a0.X, t.X) + 1, Math.Max(a0.Y, t.Y) + 1);
                Box(sb, q0, q1, AvoidColor, 3f);
            }
            if (Tool is 1 or 2 && Array.Find(NavCalib.Items, i => i.Id == _openLine) is { Pts.Length: > 0 } open && !Ctrl)
                Line(sb, TileToScreen(open.Pts[^1][0] + 0.5f, open.Pts[^1][1] + 0.5f), mouse, (Tool == 2 ? DigColor : PreferColor) * 0.6f, 2f);

            // 左边:工具 + 走法颜色
            for (int i = 0; i < 4; i++)
            {
                var r = LegendRow(i);
                sb.Draw(_px, r, (i == Tool ? Color.White : Color.Black) * 0.55f);
                var c = i switch { 1 => PreferColor, 2 => DigColor, 3 => AvoidColor, _ => Color.Yellow };
                sb.Draw(_px, new Rectangle(r.X + 3, r.Y + 3, 16, 16), c);
                Utils.DrawBorderString(sb, ToolNames[i], new Vector2(r.X + 24, r.Y + 2), i == Tool ? Color.Yellow : Color.White, 0.8f);
            }
            for (int i = 0; i < NavCalib.KindCount; i++)
            {
                var r = new Rectangle(16, 80 + 4 * 24 + 10 + i * 18, 110, 16);
                sb.Draw(_px, r, Color.Black * 0.45f);
                sb.Draw(_px, new Rectangle(r.X + 3, r.Y + 6, 22, 4), KindColors[i]);
                Utils.DrawBorderString(sb, NavCalib.KindNames[i], new Vector2(r.X + 30, r.Y), Color.White, 0.65f);
            }
            {
                int y = 80 + 4 * 24 + 10 + NavCalib.KindCount * 18 + 4;
                Utils.DrawBorderString(sb, "细线 = 实跑轨迹\n黄× 重规划  红× 失败\n白点 = 航点", new Vector2(18, y), Color.White, 0.65f);
            }

            bool overLegend = false;
            for (int i = 0; i < 4; i++) if (LegendRow(i).Contains((int)mouse.X, (int)mouse.Y)) overLegend = true;
            if (!overLegend && t.X >= 0 && t.Y >= 0 && t.X < Main.maxTilesX && t.Y < Main.maxTilesY)
            {
                string near = "";
                float bd = 14f * 14f;
                foreach (var (p, text) in marks) { float d = Vector2.DistanceSquared(p, mouse); if (d < bd) { bd = d; near = text; } }
                mouseText = $"({t.X},{t.Y}){NavCalib.Describe(t.X, t.Y)}{(near.Length > 0 ? "\n" + near : "")}{(_grab != null ? "\n左键放下抓着的点" : "")}";
            }
        }

        static bool OnScreen(Vector2 a, Vector2 b) =>
            !(Math.Max(a.X, b.X) < -20 || Math.Min(a.X, b.X) > Main.screenWidth + 20 || Math.Max(a.Y, b.Y) < -20 || Math.Min(a.Y, b.Y) > Main.screenHeight + 20);

        static void DrawPlan(SpriteBatch sb, PlanRec r, float w, float alpha, bool gray)
        {
            if (r == null || !r.Found || r.Cells.Length == 0) return;
            var segs = new List<(Vector2, Vector2, Color)>();
            for (int i = 0; i + 1 < r.Cells.Length; i++)
            {
                var a = TileToScreen(r.Cells[i][0], r.Cells[i][1]); var b = TileToScreen(r.Cells[i + 1][0], r.Cells[i + 1][1]);
                if (!OnScreen(a, b)) continue;
                if (gray && (i & 1) == 1) continue;   // 校准前那条画成虚线,和"走"的白线分得开
                segs.Add((a, b, gray ? new Color(215, 215, 215) : KindColors[Math.Clamp(r.Cells[i + 1][2], 0, NavCalib.KindCount - 1)]));
            }
            foreach (var (a, b, _) in segs) RawLine(sb, a, b, Color.Black * alpha, w + 3f);
            foreach (var (a, b, c) in segs) RawLine(sb, a, b, c * alpha, w);
            if (!gray)
                foreach (var wp in r.Waypoints)
                {
                    var p = TileToScreen(wp[0] + 0.5f, wp[1] + 0.5f);
                    if (p.X > -10 && p.Y > -10 && p.X < Main.screenWidth + 10 && p.Y < Main.screenHeight + 10) Dot(sb, p, 5f, Color.White * alpha);
                }
        }

        static void DrawRun(SpriteBatch sb, RunRec r, float w, float alpha, bool gray, List<(Vector2, string)> marks, bool sel)
        {
            if (r == null) return;
            var tr = r.Track;
            for (int i = 0; i + 1 < tr.Count; i++)
            {
                var a = TileToScreen(tr[i][0] + 0.5f, tr[i][1] + 0.5f); var b = TileToScreen(tr[i + 1][0] + 0.5f, tr[i + 1][1] + 0.5f);
                if (!OnScreen(a, b)) continue;
                var c = gray ? new Color(200, 200, 200) : KindColors[Math.Clamp(tr[i + 1][2], 0, NavCalib.KindCount - 1)];
                RawLine(sb, a, b, Color.Black * alpha, w + 2f);
                RawLine(sb, a, b, c * alpha, w);
            }
            foreach (var m in r.Marks)
            {
                var p = TileToScreen(m.X + 0.5f, m.Y + 0.5f);
                var c = m.Type == "fail" ? new Color(255, 30, 30) : m.Type == "end" ? new Color(40, 255, 80) : new Color(255, 230, 0);
                Cross(sb, p, m.Type == "fail" ? 9f : 6f, c * alpha);
                marks.Add((p, $"{(r.Calib ? "校准后" : "校准前")}实跑:{m.Text}"));
                if (sel && m.Type == "fail") Utils.DrawBorderString(sb, m.Text.Length > 60 ? m.Text[..60] + "…" : m.Text, p + new Vector2(10, 4), c, 0.65f);
            }
        }

        static void Dot(SpriteBatch sb, Vector2 p, float d, Color c)
        {
            sb.Draw(_px, new Rectangle((int)(p.X - d / 2 - 2), (int)(p.Y - d / 2 - 2), (int)(d + 4), (int)(d + 4)), Color.Black * (c.A / 255f));
            sb.Draw(_px, new Rectangle((int)(p.X - d / 2), (int)(p.Y - d / 2), (int)d, (int)d), c);
        }

        static void Cross(SpriteBatch sb, Vector2 p, float r, Color c)
        {
            Line(sb, p + new Vector2(-r, -r), p + new Vector2(r, r), c, 3f);
            Line(sb, p + new Vector2(-r, r), p + new Vector2(r, -r), c, 3f);
        }

        static void Box(SpriteBatch sb, Vector2 a, Vector2 b, Color c, float w)
        {
            Line(sb, a, new Vector2(b.X, a.Y), c, w); Line(sb, new Vector2(b.X, a.Y), b, c, w);
            Line(sb, b, new Vector2(a.X, b.Y), c, w); Line(sb, new Vector2(a.X, b.Y), a, c, w);
        }

        // 带黑边
        static void Line(SpriteBatch sb, Vector2 a, Vector2 b, Color c, float w)
        {
            RawLine(sb, a, b, Color.Black * (c.A / 255f), w + 2);
            RawLine(sb, a, b, c, w);
        }

        static void RawLine(SpriteBatch sb, Vector2 a, Vector2 b, Color c, float w)
        {
            var d = b - a; float len = d.Length();
            if (len < 0.5f) return;
            sb.Draw(_px, a, null, c, (float)Math.Atan2(d.Y, d.X), new Vector2(0, 0.5f), new Vector2(len, w), SpriteEffects.None, 0f);
        }
    }

    public class NavCalibLayer : ModMapLayer
    {
        public override void Draw(ref Terraria.Map.MapOverlayDrawContext context, ref string text)
        {
            if (!Main.mapFullscreen || !NavCalibMap.Active) return;
            NavCalibMap.SetContext(context.MapPosition, context.MapOffset, context.MapScale);
            NavCalibMap.LayerDraw(ref text);
        }
    }
}
