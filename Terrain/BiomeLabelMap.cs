using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Terraria;
using Terraria.ModLoader;
using AiTerra.Nav.Game;

namespace AiTerra.Terrain
{
	// 【大地图上框群系】(11-22 主播选的方式:"框矩形+选类别";"你先自己标注,我会给你修改")。
	// 全屏地图(M)里按 N 进/出:
	//   左边列表点一下 / [ ]   换类别
	//   左键点两下              第一下定一个角、第二下定对角 → 框里加上当前类别(按住 Alt 点第二下 = 框里去掉这一类)
	//   Shift+左键              删掉鼠标处当前类别的一个框(AI 画的也能删;叠着删最小的)
	//   右键                    有半个框就取消,没有就撤销主播的上一笔(AI 框不撤)
	//   R                       点亮整张地图(没去过的地方也看得见,写进角色地图记录)
	//   Ctrl+左键               看这里的标注/自动/实测(写在下面)
	//   V                       换显示:标注 / 自动 / 对比(绿 都有,红 标注有自动没有,黄 自动有标注没有)/ 实测 / 全部框
	//   左键拖动                照常移地图
	// 坐标换算和人工地表线一样走地图图层上下文(MapOverlayDrawContext),见 Nav/Game/ManualSurfaceMap.cs 的说明
	public class BiomeLabelMap : ModSystem
	{
		public static bool Active;
		public static int Cat = BiomeZone.Bit(Biome.Jungle);
		public static int View;   // 0 标注 1 自动 2 对比 3 实测 4 全部框
		static readonly string[] ViewNames = { "标注", "自动", "对比", "实测", "全部框" };
		const Keys ToggleKey = Keys.N, ViewKey = Keys.V, RevealKey = Keys.R, PrevKey = Keys.OemOpenBrackets, NextKey = Keys.OemCloseBrackets;
		const int DragPx = 6;

		static bool _keyWas, _revealWas, _viewWas, _prevWas, _nextWas, _leftWas, _rightWas, _surfWas;
		static Vector2 _leftDown;
		static Point? _corner;
		static string _last = "";
		static Texture2D _px, _tex;
		static (int lab, int auto, int cat, int view, int probe) _texKey = (-1, -1, -1, -1, -1);

		public static readonly Color[] Colors =
		{
			new(60, 200, 60), new(220, 240, 255), new(240, 210, 120), new(40, 140, 30), new(40, 120, 255), new(90, 110, 255),
			new(150, 80, 200), new(220, 40, 40), new(255, 140, 230), new(90, 100, 160), new(200, 110, 30), new(255, 190, 0),
			new(190, 140, 70), new(235, 235, 225), new(70, 70, 120), new(230, 150, 255), new(255, 70, 0),
		};

		public static void SetActive(bool on)
		{
			Active = on; _corner = null;
			if (on && ManualSurfaceMap.Active) ManualSurfaceMap.SetActive(false);   // 两个大地图模式别同时吃鼠标
		}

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
		static bool Edge(Keys k, ref bool was) { bool d = !Main.drawingPlayerChat && Main.keyState.IsKeyDown(k); bool e = d && !was; was = d; return e; }

		public override void OnWorldUnload() { Active = false; _corner = null; _haveCtx = false; }

		public static string Inspect(int x, int y)
		{
			string lab = BiomeMap.TryLabel(x, y, out uint lb) ? BiomeZone.NamesOf(lb) : "没标";
			string au = BiomeMap.TryAuto(x, y, out uint ab) ? BiomeZone.NamesOf(ab & BiomeZone.LabelMask) : "没算";
			string pr = BiomeMap.TryProbe(x, y, out uint pb) ? BiomeZone.NamesOf(pb & BiomeZone.LabelMask) : "没测";
			return $"({x},{y}) {BiomeZone.NamesOf(BiomeZone.Layers(y))}  标注:{lab}  自动:{au}  实测:{pr}";
		}

		// 一次点击(鼠标或 HTTP 模拟)
		public static string Click(int tx, int ty, bool ctrl, bool alt, bool shift = false)
		{
			if (tx < 0 || ty < 0 || tx >= Main.maxTilesX || ty >= Main.maxTilesY) return _last = "点在地图外";
			if (ctrl) return _last = Inspect(tx, ty);
			if (shift)
			{
				_corner = null;
				var rm = BiomeMap.DeleteBoxAt(tx, ty, 1u << Cat);
				return _last = rm == null ? $"这里没有{BiomeZone.Names[Cat]}的框" : $"删掉{(rm.Ai ? " AI " : "")}框 ({rm.X0},{rm.Y0})~({rm.X1},{rm.Y1}) {BiomeZone.Names[Cat]}";
			}
			if (_corner is not Point a) { _corner = new Point(tx, ty); return _last = $"第一个角 ({tx},{ty}),再点对角"; }
			_corner = null;
			int n = BiomeMap.AddBox(a.X, a.Y, tx, ty, 1u << Cat, alt);
			return _last = $"第 {n} 笔:({Math.Min(a.X, tx)},{Math.Min(a.Y, ty)})~({Math.Max(a.X, tx)},{Math.Max(a.Y, ty)}) {(alt ? "去掉" : "加上")}{BiomeZone.Names[Cat]}";
		}

		public static string RightClick()
		{
			if (_corner != null) { _corner = null; return _last = "取消半个框"; }
			return _last = BiomeMap.Undo(out var e) ? $"撤销 ({e.X0},{e.Y0})~({e.X1},{e.Y1}) {(e.Remove ? "去掉" : "加上")}{BiomeZone.NamesOf(e.Bits)}" : "没有可撤的";
		}

		public override void PostDrawFullscreenMap(ref string mouseText)
		{
			if (Main.dedServ) return;
			if (Edge(ToggleKey, ref _keyWas)) SetActive(!Active);
			// 地表线模式刚被打开:让给它
			if (ManualSurfaceMap.Active && !_surfWas && Active) SetActive(false);
			_surfWas = ManualSurfaceMap.Active;
			if (!Active) return;
			if (Edge(ViewKey, ref _viewWas)) View = (View + 1) % ViewNames.Length;
			if (Edge(RevealKey, ref _revealWas)) _last = RevealAll();
			if (Edge(PrevKey, ref _prevWas)) Cat = (Cat + BiomeZone.LabelCount - 1) % BiomeZone.LabelCount;
			if (Edge(NextKey, ref _nextWas)) Cat = (Cat + 1) % BiomeZone.LabelCount;
			var l = BiomeMap.Label; var g = BiomeMap.Auto;
			string help = "框群系(N 退出):左键点两下框一块 = 加上当前类别,第二下按住 Alt = 去掉   Shift+左键删框   右键撤销   Ctrl+左键看这里\n" +
				"[ ] 或点左边换类别   V 换显示   R 点亮整张地图   拖动照常移地图\n" +
				$"当前:{BiomeZone.Names[Cat]}  显示:{ViewNames[View]}{(View == 2 ? "(绿 都有 / 红 标注有自动漏了 / 黄 自动多认)" : "")}   " +
				$"标注 {l?.KnownCount ?? 0} 格、改了 {l?.Edits ?? 0} 笔   自动{(g == null ? (BiomeMap.AutoBusy ? "计算中" : "没算") : $" {g.At:HH:mm} 算的")}   {BiomeMap.ProbeStatus}" +
				(_corner is Point c ? $"   已定一个角 ({c.X},{c.Y})" : "") + (_last != "" ? "\n上一步:" + _last : "");
			Utils.DrawBorderString(Main.spriteBatch, help, new Vector2(20, Main.screenHeight / Main.UIScale - 140), Color.White, 0.85f);
		}

		// 点亮整张地图(主播 11-22:"我只能看到一半"——角色没去过的地方地图是黑的)。写进角色的地图记录,和自己跑过去开图一样
		public static string RevealAll()
		{
			var clock = System.Diagnostics.Stopwatch.StartNew();
			for (int x = 0; x < Main.maxTilesX; x++)
				for (int y = 0; y < Main.maxTilesY; y++)
					Main.Map.Update(x, y, 255);
			Main.refreshMap = true;
			return $"点亮整张地图 {Main.maxTilesX}×{Main.maxTilesY} 用 {clock.ElapsedMilliseconds}ms";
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
				for (int i = 0; i < BiomeZone.LabelCount; i++) if (LegendRow(i).Contains((int)mouse.X, (int)mouse.Y)) hit = i;
				if (hit >= 0) { Cat = hit; _last = "换成 " + BiomeZone.Names[hit]; }
				else { var t = ScreenToTile(mouse.X, mouse.Y); Click(t.X, t.Y, Ctrl, Alt, Shift); }
			}
			if (Main.mouseRight && !_rightWas) RightClick();
			_leftWas = Main.mouseLeft; _rightWas = Main.mouseRight;
			Draw(mouse, ref mouseText);
		}

		static Color Pm(Color c, int a) => new Color(c.R, c.G, c.B) * (a / 255f);

		static void BuildTexture(GraphicsDevice gd)
		{
			var l = BiomeMap.Label; var g = BiomeMap.Auto;
			int pv = View == 3 ? BiomeMap.ProbeVersion : 0;
			var key = (l?.Version ?? 0, g?.Version ?? 0, Cat, View, pv);
			int gw = l?.Gw ?? g?.Gw ?? 0, gh = l?.Gh ?? g?.Gh ?? 0;
			if (gw == 0) return;
			if (_tex != null && key == _texKey && _tex.Width == gw && _tex.Height == gh) return;
			_texKey = key;
			if (_tex == null || _tex.Width != gw || _tex.Height != gh) { _tex?.Dispose(); _tex = new Texture2D(gd, gw, gh); }
			uint bit = 1u << Cat;
			var col = Colors[Cat];
			var data = new Color[gw * gh];
			byte[] pkn = null; uint[] probe = View == 3 ? BiomeMap.ProbeCopy(out pkn) : null;
			for (int i = 0; i < data.Length; i++)
			{
				bool lk = l != null && l.Known[i] != 0, lh = lk && (l.Bits[i] & bit) != 0;
				bool ah = g != null && g.Cells.Length == data.Length && (g.Cells[i] & bit) != 0;
				Color c = Color.Transparent;
				switch (View)
				{
					case 0: c = lh ? Pm(col, 150) : lk ? Color.Transparent : Pm(Color.Black, 60); break;
					case 1: c = ah ? Pm(col, 150) : Color.Transparent; break;
					case 2: c = !lk ? Pm(Color.Black, 60) : lh && ah ? Pm(new Color(40, 220, 40), 80) : lh ? Pm(new Color(255, 30, 30), 190) : ah ? Pm(new Color(255, 230, 0), 190) : Color.Transparent; break;
					case 3: c = probe != null && pkn[i] != 0 ? ((probe[i] & bit) != 0 ? Pm(col, 150) : Color.Transparent) : Pm(Color.Black, 60); break;
				}
				data[i] = c;
			}
			_tex.SetData(data);
		}

		static void Draw(Vector2 mouse, ref string mouseText)
		{
			var sb = Main.spriteBatch;
			if (_px == null) { _px = new Texture2D(sb.GraphicsDevice, 1, 1); _px.SetData(new[] { Color.White }); }
			BuildTexture(sb.GraphicsDevice);
			float scale = MapScale;
			if (_tex != null && View != 4)
				sb.Draw(_tex, TileToScreen(0, 0), null, Color.White, 0f, Vector2.Zero, scale * BiomeMap.Step, SpriteEffects.None, 0f);

			// 框:AI 画的 = 类别颜色,主播加的 = 白,去掉 = 品红。平时只画当前类别,"全部框"画所有类别并写名字
			uint bit = 1u << Cat;
			var magenta = new Color(255, 60, 255);
			var labels = new List<(Vector2, string, Color)>();
			foreach (var e in BiomeMap.Edits())
			{
				if (View != 4 && (e.Bits & bit) == 0) continue;
				int c = System.Numerics.BitOperations.TrailingZeroCount(e.Bits);
				if (c >= BiomeZone.LabelCount) continue;
				var p0 = TileToScreen(e.X0, e.Y0); var p1 = TileToScreen(e.X1 + 1, e.Y1 + 1);
				if (p1.X < -50 || p1.Y < -50 || p0.X > Main.screenWidth + 50 || p0.Y > Main.screenHeight + 50) continue;
				var col = e.Remove ? magenta : e.Ai ? Colors[c] : Color.White;
				bool cur = (e.Bits & bit) != 0;
				Box(sb, p0, p1, col, View == 4 && !cur ? 1.5f : 2.5f);
				if (View == 4 && p1.X - p0.X > 40 && p1.Y - p0.Y > 16)
					labels.Add((p0 + new Vector2(3, 1), (e.Remove ? "-" : "") + BiomeZone.Names[c], col));
			}
			foreach (var (p, s, col) in labels) Utils.DrawBorderString(sb, s, p, col, 0.7f);
			var t = ScreenToTile(mouse.X, mouse.Y);
			if (_corner is Point a)
				Box(sb, TileToScreen(Math.Min(a.X, t.X), Math.Min(a.Y, t.Y)), TileToScreen(Math.Max(a.X, t.X) + 1, Math.Max(a.Y, t.Y) + 1), Alt ? new Color(255, 60, 255) : Colors[Cat], 3f);

			// 左边类别列表
			for (int i = 0; i < BiomeZone.LabelCount; i++)
			{
				var r = LegendRow(i);
				sb.Draw(_px, r, (i == Cat ? Color.White : Color.Black) * 0.55f);
				sb.Draw(_px, new Rectangle(r.X + 3, r.Y + 3, 16, 16), Colors[i]);
				Utils.DrawBorderString(sb, BiomeZone.Names[i], new Vector2(r.X + 24, r.Y + 2), i == Cat ? Color.Yellow : Color.White, 0.8f);
			}
			bool overLegend = false;
			for (int i = 0; i < BiomeZone.LabelCount; i++) if (LegendRow(i).Contains((int)mouse.X, (int)mouse.Y)) overLegend = true;
			if (!overLegend && t.X >= 0 && t.Y >= 0 && t.X < Main.maxTilesX && t.Y < Main.maxTilesY)
				mouseText = Inspect(t.X, t.Y);
		}

		static void Box(SpriteBatch sb, Vector2 a, Vector2 b, Color c, float w)
		{
			Line(sb, a, new Vector2(b.X, a.Y), c, w); Line(sb, new Vector2(b.X, a.Y), b, c, w);
			Line(sb, b, new Vector2(a.X, b.Y), c, w); Line(sb, new Vector2(a.X, b.Y), a, c, w);
		}

		static void Line(SpriteBatch sb, Vector2 a, Vector2 b, Color c, float w)
		{
			var d = b - a; float len = d.Length();
			if (len < 0.5f) return;
			sb.Draw(_px, a, null, Color.Black, (float)Math.Atan2(d.Y, d.X), new Vector2(0, 0.5f), new Vector2(len, w + 2), SpriteEffects.None, 0f);
			sb.Draw(_px, a, null, c, (float)Math.Atan2(d.Y, d.X), new Vector2(0, 0.5f), new Vector2(len, w), SpriteEffects.None, 0f);
		}
	}

	public class BiomeLabelLayer : ModMapLayer
	{
		public override void Draw(ref Terraria.Map.MapOverlayDrawContext context, ref string text)
		{
			if (!Main.mapFullscreen || !BiomeLabelMap.Active) return;
			BiomeLabelMap.SetContext(context.MapPosition, context.MapOffset, context.MapScale);
			BiomeLabelMap.LayerDraw(ref text);
		}
	}
}
