using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra.Nav.Game
{
    // 【大地图上用鼠标画人工地表线】(11-22 主播:"通过 3~5 个地图的画线,让 AI 自己找到正确的地表")。
    // 打开全屏地图(M),按 G 进/出画线模式:
    //   左键点一下      加一个点(自动吸到点击处上下 10 格内的地面上沿;按住 Alt 不吸,原样放,跨坑/画水面用)
    //   Ctrl+左键       另起一段再加点(和前一段不连)
    //   Shift+左键      擦掉离鼠标最近的点
    //   右键            撤销最后一个点
    //   左键拖动        照常拖地图(按下到松开挪了超过 6 像素就算拖,不加点)
    //   R               点亮地表一带的地图(没开过的地方也能看见,写进角色的地图记录)
    // 画线模式里同时画出自动判断的地表(蓝)和人工线(黄),左下角写人工线覆盖多少列、和自动差 5 行以上的有多少列。
    // 坐标换算用原版地图图标的上下文(MapOverlayDrawContext),见 ManualSurfaceLayer
    public class ManualSurfaceMap : ModSystem
    {
        public static bool Active;
        public const Keys ToggleKey = Keys.G, RevealKey = Keys.R;
        const int SnapRows = 10, DragPx = 6, AutoStep = 2, DiffRows = 5, AutoBreakCols = 150;

        static bool _keyWas, _leftWas, _rightWas, _revealWas;
        static Vector2 _leftDown;
        static int[] _auto;              // 自动地面线,每 AutoStep 列一个
        static int _autoX0;
        static int _covered, _differ;    // 人工线覆盖的列数 / 和自动差 DiffRows 行以上的列数
        static int _statsPoints = -1;
        static string _last = "";
        static Texture2D _px;

        public static void SetActive(bool on)
        {
            Active = on;
            if (on) { RefreshAuto(); _statsPoints = -1; }
        }

        // 整张图的自动地面线(6400 宽每 2 列一个 = 3200 列,几十毫秒),进画线模式时算一次
        public static void RefreshAuto()
        {
            if (Main.gameMenu || Main.maxTilesX <= 0) return;
            _autoX0 = 0;
            _auto = CorridorField.AutoGroundLine(0, Main.maxTilesX / AutoStep, AutoStep);
        }

        // 自动线 vs 人工线:人工线覆盖的每一列比一次
        public static (int covered, int differ, List<int[]> spans) Compare(int diffRows = DiffRows)
        {
            if (_auto == null) RefreshAuto();
            int covered = 0, differ = 0;
            var spans = new List<int[]>();   // 差得多的连续列:[起列, 止列, 最大差]
            int s0 = -1, worst = 0;
            for (int i = 0; _auto != null && i < _auto.Length; i++)
            {
                int x = _autoX0 + i * AutoStep + AutoStep / 2;
                bool bad = false;
                if (ManualSurface.TryRow(x, out int row))
                {
                    covered += AutoStep;
                    int d = _auto[i] < 0 ? 999 : _auto[i] - row;
                    if (Math.Abs(d) > diffRows) { differ += AutoStep; bad = true; if (Math.Abs(d) > Math.Abs(worst)) worst = d; }
                }
                if (bad && s0 < 0) s0 = x;
                if (!bad && s0 >= 0) { spans.Add(new[] { s0, x - AutoStep, worst }); s0 = -1; worst = 0; }
            }
            if (s0 >= 0) spans.Add(new[] { s0, Main.maxTilesX - 1, worst });
            return (covered, differ, spans);
        }

        // 点击处吸到地面上沿:点在空气里往下找 SnapRows 格内第一块能站的;点在实心里往上找到它的顶
        public static int SnapRow(int x, int y)
        {
            if (x < 1 || x >= Main.maxTilesX - 1) return y;
            if (!Footing(x, y))
            {
                for (int k = 1; k <= SnapRows; k++) if (Footing(x, y + k)) return y + k;
                return y;
            }
            for (int k = 1; k <= SnapRows; k++) if (!Footing(x, y - k)) return y - k + 1;
            return y;
        }

        // 吸附认的"地面",按主播 11-22 定的画法:
        //   悬空土石/浮空岛画下面的地面(吸附只看点击处上下 10 格,点在下面的地面附近就行);峡谷深坑两边坑沿各点一下,线直接跨过去;
        //   湖和海画水面(水算地面);房子/平台/竞技场不算(平台这类只有顶面的不算,房子的实心块分不出来,点在地面上就行);
        //   活树、树冠不算(木头和树叶穿过去,吸到下面的地)
        internal static bool Footing(int x, int y)
        {
            if (y < 1 || y >= Main.maxTilesY - 1) return false;
            var t = Main.tile[x, y];
            if (t.LiquidAmount > 0) return true;
            if (!t.HasTile || t.IsActuated || !Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) return false;
            return t.TileType is not (Terraria.ID.TileID.LivingWood or Terraria.ID.TileID.LeafBlock
                or Terraria.ID.TileID.LivingMahogany or Terraria.ID.TileID.LivingMahoganyLeaves);
        }

        // 【坐标换算用原版地图图标的那套】(11-22 两次自己推公式都偏:不缩放画线比地图大 UIScale 倍,按 GameViewMatrix 画又整体缩到天上)。
        // 晶塔/人头这些图标在任何缩放下都和地形对得上,它们走 MapOverlayDrawContext:屏幕 = (格 - MapPosition) * MapScale + MapOffset,
        // 鼠标悬停用 Main.MouseScreen。画线和点击都放进一个 ModMapLayer(ManualSurfaceLayer),拿同一个上下文、同一个批次状态、同一个鼠标
        static Vector2 _mapPos, _mapOffset;
        static float _mapScale;
        static bool _haveCtx;

        internal static void SetContext(Vector2 pos, Vector2 offset, float scale) { _mapPos = pos; _mapOffset = offset; _mapScale = scale; _haveCtx = true; }
        public static string ContextText => _haveCtx ? $"pos=({_mapPos.X:0.0},{_mapPos.Y:0.0}) offset=({_mapOffset.X:0.0},{_mapOffset.Y:0.0}) scale={_mapScale:0.000} uiscale={Main.UIScale:0.00} zoom={Main.GameViewMatrix.Zoom.X:0.000} mouse=({Main.MouseScreen.X:0},{Main.MouseScreen.Y:0})" : "还没画过地图图层";

        static Vector2 MapPos => _haveCtx ? _mapPos : Main.mapFullscreenPos;
        static Vector2 MapOffset => _haveCtx ? _mapOffset : new Vector2(Main.screenWidth, Main.screenHeight) / 2f;
        static float MapScale => _haveCtx ? _mapScale : Main.mapFullscreenScale;

        // sx/sy:和 Main.MouseScreen 同一个坐标系(地图图层里)
        public static Point ScreenToTile(float sx, float sy) => new(
            (int)Math.Floor((sx - MapOffset.X) / MapScale + MapPos.X),
            (int)Math.Floor((sy - MapOffset.Y) / MapScale + MapPos.Y));

        static Vector2 TileToScreen(float tx, float ty) => (new Vector2(tx, ty) - MapPos) * MapScale + MapOffset;

        // 一次点击(大地图鼠标、或者 HTTP 模拟)。返回做了什么
        public static string Click(float sx, float sy, bool ctrl, bool shift, bool alt)
        {
            var t = ScreenToTile(sx, sy);
            if (t.X < 0 || t.Y < 0 || t.X >= Main.maxTilesX || t.Y >= Main.maxTilesY) return _last = "点在地图外";
            if (shift)
            {
                float r = Math.Max(2f, 14f / MapScale);
                return _last = ManualSurface.RemoveNearest(t.X, t.Y, r, out var rm) ? $"擦掉 ({rm.X},{rm.Y})" : "附近没有点";
            }
            int y = alt ? t.Y : SnapRow(t.X, t.Y);
            // 离最后一段两头都超过 AutoBreakCols 列:自动另起一段(11-22 鱼与克重进世界后一下点到 2975 列,
            // 接在 963~1013 那段后面,连成一条横跨 2000 列的直线)
            bool far = !ctrl && ManualSurface.LastSegmentRange(out int smin, out int smax) && (t.X < smin - AutoBreakCols || t.X > smax + AutoBreakCols);
            ManualSurface.Add(new[] { new Point(t.X, y) }, ctrl || far);
            return _last = $"{(ctrl ? "新段 " : far ? "离上一段太远,自动新段 " : "")}加点 ({t.X},{y}){(y != t.Y ? $" 吸附 {y - t.Y:+0;-0}" : "")}";
        }

        // 【点亮地表一带的地图】(11-22 主播:"看不见没开过的地图")。从天顶到岩石层下 60 行,整张图宽,
        // 写进这个角色的地图记录(永久的,和自己跑过去开图一样)。画线模式里按 R,或 /surface_line {"op":"reveal"}
        public static string RevealSurface()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int bottom = Math.Min(Main.maxTilesY - 1, (int)Main.rockLayer + 60);
            for (int x = 0; x < Main.maxTilesX; x++)
                for (int y = 0; y <= bottom; y++)
                    Main.Map.Update(x, y, 255);
            Main.refreshMap = true;
            return _last = $"点亮地图 0~{bottom} 行 用 {clock.ElapsedMilliseconds}ms";
        }

        // 【导出地表一带给离线调规则】:0~岩石层下 60 行,每格 5 字节 = 标志(1) + 方块类型(2) + 背景墙类型(2)。
        // 标志位:1 实心(不含平台、没被制动) 2 平台类(只有顶面) 4 活树木头/树叶 8 水/蜂蜜 16 岩浆 32 天然背景墙 64 玩家墙(wallHouse) 128 树叶(11-22 之前导出的文件这一位是"有方块")
        // 文件头:"TBSD" 宽 高 worldSurface rockLayer spawnX spawnY(int32)。和人工线 json 放在一起
        public static string DumpTiles()
        {
            int w = Main.maxTilesX, h = Math.Min(Main.maxTilesY, (int)Main.rockLayer + 61);
            string path = System.IO.Path.ChangeExtension(ManualSurface.FilePath, ".tiles");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            using var fs = new System.IO.FileStream(path, System.IO.FileMode.Create);
            using var bw = new System.IO.BinaryWriter(fs);
            bw.Write(new[] { (byte)'T', (byte)'B', (byte)'S', (byte)'D' });
            bw.Write(w); bw.Write(h); bw.Write((int)Main.worldSurface); bw.Write((int)Main.rockLayer); bw.Write(Main.spawnTileX); bw.Write(Main.spawnTileY);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var t = Main.tile[x, y];
                    bw.Write(AutoSurface.Flag(t));
                    bw.Write(t.HasTile ? t.TileType : (ushort)0);
                    bw.Write(t.WallType);
                }
            return path;
        }

        public static string Undo() => _last = ManualSurface.Undo(out var rm) ? $"撤销 ({rm.X},{rm.Y})" : "没有点可撤";

        public override void OnWorldUnload() { Active = false; _auto = null; _haveCtx = false; }

        static bool Ctrl => Main.keyState.IsKeyDown(Keys.LeftControl) || Main.keyState.IsKeyDown(Keys.RightControl);
        static bool Shift => Main.keyState.IsKeyDown(Keys.LeftShift) || Main.keyState.IsKeyDown(Keys.RightShift);
        static bool Alt => Main.keyState.IsKeyDown(Keys.LeftAlt) || Main.keyState.IsKeyDown(Keys.RightAlt);

        // 开关键和说明文字(UI 段,批次带 UIScaleMatrix,所以文字位置按 UI 坐标放)
        public override void PostDrawFullscreenMap(ref string mouseText)
        {
            if (Main.dedServ) return;
            // 开关键:只在全屏地图上、聊天框没开时认
            bool key = !Main.drawingPlayerChat && Main.keyState.IsKeyDown(ToggleKey);
            if (key && !_keyWas) SetActive(!Active);
            _keyWas = key;
            if (!Active) return;
            bool reveal = !Main.drawingPlayerChat && Main.keyState.IsKeyDown(RevealKey);
            if (reveal && !_revealWas) RevealSurface();
            _revealWas = reveal;
            if (ManualSurface.Version != _statsPoints)
            {
                var c = Compare();
                _covered = c.covered; _differ = c.differ; _statsPoints = ManualSurface.Version;
            }
            string help = "画地表线(G 退出):左键加点  Ctrl+左键新段  Shift+左键擦点  Alt 不吸附  右键撤销  拖动照常移地图  R 点亮地表地图\n" +
                          $"黄=人工 {ManualSurface.Segments} 段 {ManualSurface.Points} 点,覆盖 {_covered} 列   青=自动判断,和人工差 {DiffRows} 行以上 {_differ} 列" +
                          (_covered > 0 ? $"({_differ * 100 / Math.Max(1, _covered)}%)" : "") + (_last != "" ? "   上一步:" + _last : "");
            Utils.DrawBorderString(Main.spriteBatch, help, new Vector2(20, Main.screenHeight / Main.UIScale - 90), Color.White, 0.9f);
        }

        // 地图图层里调:点击 + 画线。mouse = Main.MouseScreen(原版图标悬停也用它)
        internal static void LayerDraw(ref string mouseText)
        {
            var mouse = Main.MouseScreen;
            if (Main.mouseLeft && !_leftWas) _leftDown = mouse;
            if (!Main.mouseLeft && _leftWas && Vector2.Distance(mouse, _leftDown) <= DragPx) Click(mouse.X, mouse.Y, Ctrl, Shift, Alt);
            if (Main.mouseRight && !_rightWas) Undo();
            _leftWas = Main.mouseLeft; _rightWas = Main.mouseRight;
            Draw(mouse, Alt, ref mouseText);
        }

        static void Draw(Vector2 mouse, bool alt, ref string mouseText)
        {
            var sb = Main.spriteBatch;
            if (_px == null)
            {
                _px = new Texture2D(sb.GraphicsDevice, 1, 1);
                _px.SetData(new[] { Color.White });
            }
            float scale = MapScale;
            // 看得见的列:屏幕左右边换算成格,两边多留一些(批次可能还带着画面缩放)
            float left = ScreenToTile(-Main.screenWidth, 0).X - 2;
            float right = ScreenToTile(Main.screenWidth * 2, 0).X + 2;
            float lineW = Math.Clamp(scale * 0.6f, 1.5f, 4f);

            // 自动线:亮青色、人工线:黄,都带黑边(11-22 主播:蓝线看不清)。先画所有黑边再画颜色,接头处不会被下一段的黑边盖住
            var autoSegs = new List<(Vector2, Vector2)>();
            if (_auto != null)
            {
                Vector2? prev = null;
                for (int i = 0; i < _auto.Length; i++)
                {
                    float x = _autoX0 + i * AutoStep + AutoStep / 2f;
                    if (x < left - AutoStep || x > right + AutoStep || _auto[i] < 0) { prev = null; continue; }
                    var p = TileToScreen(x, _auto[i]);
                    if (prev is Vector2 q && Math.Abs(p.Y - q.Y) < 40 * scale) autoSegs.Add((q, p));
                    prev = p;
                }
            }
            var manSegs = new List<(Vector2, Vector2)>();
            var dots = new List<Vector2>();
            foreach (var seg in ManualSurface.Dump())
                for (int k = 0; k < seg.Length; k++)
                {
                    var p = TileToScreen(seg[k][0] + 0.5f, seg[k][1]);
                    if (k + 1 < seg.Length && !(seg[k + 1][0] < left || seg[k][0] > right))
                        manSegs.Add((p, TileToScreen(seg[k + 1][0] + 0.5f, seg[k + 1][1])));
                    if (seg[k][0] >= left && seg[k][0] <= right) dots.Add(p);
                }
            float autoW = Math.Max(2f, lineW * 0.8f), edge = 2f;
            foreach (var (a, b) in autoSegs) Line(sb, a, b, Color.Black, autoW + 2 * edge);
            foreach (var (a, b) in manSegs) Line(sb, a, b, Color.Black, lineW + 2 * edge);
            foreach (var (a, b) in autoSegs) Line(sb, a, b, new Color(60, 240, 255), autoW);
            foreach (var (a, b) in manSegs) Line(sb, a, b, new Color(255, 210, 40), lineW);
            float d = Math.Clamp(scale * 1.2f, 6f, 11f);
            foreach (var p in dots)
            {
                sb.Draw(_px, new Rectangle((int)(p.X - d / 2 - edge), (int)(p.Y - d / 2 - edge), (int)(d + 2 * edge), (int)(d + 2 * edge)), Color.Black);
                sb.Draw(_px, new Rectangle((int)(p.X - d / 2), (int)(p.Y - d / 2), (int)d, (int)d), new Color(255, 90, 30));
            }
            // 鼠标处预览:点下去会落在哪
            var t = ScreenToTile(mouse.X, mouse.Y);
            if (t.X > 0 && t.Y > 0 && t.X < Main.maxTilesX && t.Y < Main.maxTilesY)
            {
                int y = alt ? t.Y : SnapRow(t.X, t.Y);
                var p = TileToScreen(t.X + 0.5f, y);
                sb.Draw(_px, new Rectangle((int)p.X - 6, (int)p.Y - 1, 12, 2), Color.White);
                sb.Draw(_px, new Rectangle((int)p.X - 1, (int)p.Y - 6, 2, 12), Color.White);
                mouseText = $"({t.X},{y}){(alt ? " 不吸附" : "")}";
            }
        }

        static void Line(SpriteBatch sb, Vector2 a, Vector2 b, Color c, float w)
        {
            var d = b - a;
            float len = d.Length();
            if (len < 0.5f) return;
            sb.Draw(_px, a, null, c, (float)Math.Atan2(d.Y, d.X), new Vector2(0, 0.5f), new Vector2(len, w), SpriteEffects.None, 0f);
        }
    }

    // 地图图层:原版画晶塔/出生点/队友头像的那一层,批次状态和坐标上下文都和地形对齐。只在全屏地图 + 画线模式时干活
    public class ManualSurfaceLayer : ModMapLayer
    {
        public override void Draw(ref Terraria.Map.MapOverlayDrawContext context, ref string text)
        {
            if (!Main.mapFullscreen || !ManualSurfaceMap.Active) return;
            ManualSurfaceMap.SetContext(context.MapPosition, context.MapOffset, context.MapScale);
            ManualSurfaceMap.LayerDraw(ref text);
        }
    }
}
