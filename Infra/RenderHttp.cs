using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Capture;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.Utilities;
using AiTerra.Terrain;

namespace AiTerra
{
	// 【给 agent 的眼睛:把世界一块区域渲染成 PNG】(11-26 主播:「把 Claude 的审美用在泰拉瑞亚建筑上」。agent 搭东西最大的困难是
	// 放下去看不到长什么样,没有 看→改→再看 的闭环;这个接口就是那只眼睛)
	//   POST /render {"x0":3117,"y0":290,"x1":3211,"y1":330}            按格坐标给矩形(含两端)
	//   POST /render {"x":3160,"y":310,"w":80,"h":50}                   按中心+宽高;x/y 不给就以人为中心,w/h 不给是 80×50
	// 可选:
	//   "light":"full"(默认,全亮,看方块本色和形状)|"real"(真实光照,看成品效果;夜里/洞里没灯就是黑的)
	//   "time":"current"|"day"|"night"|"dawn"|"dusk"   只在这一张图里临时换时间(天色+天空光),拍完还原。full 默认 day,real 默认 current
	//   "background":true(默认,画天空/洞穴背景)|false(背景填 "bg" 底色,默认 #1e222b)
	//   "entities":false(默认不画人/NPC/怪/掉落物) "wires":false(默认不画电线)
	//   "px":"auto"(默认,按长边 ≤1560 像素挑最大的)|2|4|8|16|32|48|64   每格多少像素。16 是原生;更小是缩小(看大布局),更大是整数倍放大(看细节)
	//   "grid":"ticks"(默认,只在上/左边距画标尺)|"lines"(标尺的格再拉贯穿线)|"cells"(每格都画线)|"none"(不留边距)
	//   "biome":"auto"(默认,按拍的这块的中心判)|"player"(按人所在,原版相机的做法)|forest/jungle/snow/desert/...  远景、水色、草木染色按哪个群系
	//   "name":"xxx"  输出文件名(不给就按时间起名,自动起名的只留最近 120 张)
	//   "selfcheck":true  多返回拍前/补光后/稳定后的整屏平均亮度,三个数该一样(查拍照有没有让游戏画面暗一下;会多等 250 毫秒)
	// 返回图片的绝对路径(<存档目录>/AiTerra/render/),和像素↔格坐标怎么换算。
	//
	// 做法:不走原版相机模式(CaptureManager)——它一帧拍一块、拍的时候整个 DoUpdate 停住,DrawTick 空闲时 Monitor.Enter 不 Exit,
	// 别的线程一碰 IsCapturing 就永远卡住。这里在 Main.OnPreDraw(DoDraw 开头,和原版 DrawTick 差不多的位置)自己调同一个
	// Main.DrawCapture 画到离屏目标,一帧一块(128×128 格),游戏照常跑。
	// 光照:拍的那一下把 Lighting._activeEngine 换成替身(全亮 = 永远返回白光;真实光照 = 一台只算这一块的新引擎),拍完换回,
	// 游戏自己的引擎不参与。DrawCapture 结尾会 Lighting.Initialize() 把屏幕的光照整个清掉,所以每块拍完马上给屏幕补
	// 4 次 LightTiles(一整轮)。11-26 实测(家里、丛林洞里,全亮和真实光照):拍前/补光后/稳定后的整屏亮度一致,画面不闪。
	public class RenderSystem : ModSystem
	{
		public override void Load() { if (!Main.dedServ) { Main.OnPreDraw += RenderHttp.DrawTick; Main.OnPostDraw += RenderHttp.PostDraw; } }
		public override void Unload() { if (!Main.dedServ) { Main.OnPreDraw -= RenderHttp.DrawTick; Main.OnPostDraw -= RenderHttp.PostDraw; } }
	}

	internal static class RenderHttp
	{
		public static bool Handles(string path) => path is "/render" or "/screenshot";

		static readonly JsonSerializerOptions JsonOpt = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, JsonOpt));
		static (int, string) Fail(string why, int status = 400) => (status, JsonSerializer.Serialize(new { ok = false, error = why }, JsonOpt));

		static int? Int(JsonElement obj, string key) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;
		static string S(JsonElement obj, string key, string def) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) ? HttpParams.AsText(v) ?? def : def;
		static bool B(JsonElement obj, string key, bool def)
		{
			if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var v)) return def;
			if (v.ValueKind == JsonValueKind.True) return true;
			if (v.ValueKind == JsonValueKind.False) return false;
			string s = HttpParams.AsText(v)?.Trim().ToLowerInvariant();
			return s is "true" or "1" or "on" or "yes" ? true : s is "false" or "0" or "off" or "no" ? false : def;
		}

		static string Dir() => Path.Combine(Main.SavePath, "AiTerra", "render");

		// 一块最多 128 格见方(2048 像素的离屏目标),相邻两块重叠 2 格——和原版相机一样,块边上那圈画不全,让后一块盖掉
		const int ChunkSize = 128, ChunkStep = 126, TargetSize = 2048;
		const int MaxChunks = 48;
		const long MaxImagePixels = 24_000_000;
		static readonly int[] PxChoices = { 2, 4, 8, 16, 32, 48, 64 };

		internal sealed class Job
		{
			// 临时画布(素材图鉴、对比样张用):不拍世界里现有的东西,而是在高空一块空地上摆样张、拍、同一帧原样放回。
			// 有它时 Area 进来只带宽高,位置由 RenderScratch 找
			public Action<Rectangle> Build;
			// 临时画布摆在哪:null = 高空找块空地(看不到环境);给了 = 就摆在世界里这个位置(实地预览:看得到和周围搭不搭),拍完一样原样放回
			public Point? At;
			public int ScratchTries;
			public int Spawned;             // 摆样张前后,世界里的掉落物+弹幕多了几个(该是 0)
			public int? LabelX, LabelY;     // 标尺上左上角那格标几(不给就是世界格坐标);临时画布在世界哪儿是随机的,标世界坐标没用
			public Rectangle Area;
			public bool Full, Background, Entities, Wires;
			public string Time;
			public CaptureBiome Biome;      // 背景、水的样子、方块染色按哪个群系;null = 按人所在的
			public bool SelfCheck;          // 记拍前、补光后的整屏平均亮度(查拍照有没有让游戏画面变暗)
			public float LightBefore = -1, LightAfter = -1;
			public int BasePx;              // 缓冲里每格多少像素(≤16);放大留到出图时做
			public int W, H;                // 缓冲尺寸(像素)
			public byte[] Rgba;             // 预乘 alpha
			public readonly Queue<Rectangle> Chunks = new();
			public int ChunkTotal;
			public int Phase;               // 0 排队 1 开拍 2 撤单
			public readonly ManualResetEventSlim Done = new();
			public string Error;
			public double DrawMs;
		}

		static readonly ConcurrentQueue<Job> _jobs = new();
		static Job _cur;

		// ---------- HTTP 线程 ----------

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			JsonElement p;
			try { p = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload).RootElement; }
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
			try { return path == "/screenshot" ? Screenshot(p) : Render(p); }
			catch (Exception e) { return Fail("exception: " + e.GetType().Name + ": " + e.Message, 500); }
		}

		// ---------- /screenshot:游戏窗口里现在这一帧(含界面、粒子、人),原样截下来 ----------
		//   POST /screenshot {"shrink":2,"name":"xxx"}   shrink = 缩小几倍(1~4,默认 1)
		// /render 是另画一遍世界,拍不到粒子和界面;要看动效、看屏幕上到底是什么样用这个。在 Main.OnPostDraw(这一帧画完、还没送显)读后备缓冲,不动任何东西
		sealed class Shot
		{
			public Color[] Pixels; public int W, H;
			public int Phase;               // 0 排队 1 截了 2 撤单
			public readonly ManualResetEventSlim Done = new();
			public string Error;
		}
		static readonly ConcurrentQueue<Shot> _shots = new();

		internal static void PostDraw(GameTime _)
		{
			while (_shots.TryDequeue(out var s))
			{
				if (Interlocked.CompareExchange(ref s.Phase, 1, 0) != 0) continue;
				try
				{
					var gd = Main.instance.GraphicsDevice;
					s.W = gd.PresentationParameters.BackBufferWidth; s.H = gd.PresentationParameters.BackBufferHeight;
					s.Pixels = new Color[s.W * s.H];
					gd.GetBackBufferData(s.Pixels);
				}
				catch (Exception e) { s.Error = e.GetType().Name + ": " + e.Message; }
				s.Done.Set();
			}
		}

		static (int, string) Screenshot(JsonElement p)
		{
			if (Main.dedServ) return Fail("dedicated_server: 服务器没有画面");
			if (MainThread.IsCurrent) return Fail("main_thread: /screenshot 只能从 HTTP 调");
			int f = Math.Clamp(Int(p, "shrink") ?? 1, 1, 4);
			var s = new Shot();
			_shots.Enqueue(s);
			if (!s.Done.Wait(5000) && Interlocked.CompareExchange(ref s.Phase, 2, 0) == 0) return Fail("no_draw: 5 秒内游戏没有画新的一帧,没截成", 503);
			s.Done.Wait();
			if (s.Error != null) return Fail("shot_failed: " + s.Error, 500);
			int w = s.W / f, h = s.H / f;
			var o = new byte[w * h * 4];
			for (int y = 0; y < h; y++)
				for (int x = 0; x < w; x++)
				{
					int r = 0, g = 0, b = 0;
					for (int sy = 0; sy < f; sy++)
						for (int sx = 0; sx < f; sx++) { var c = s.Pixels[(y * f + sy) * s.W + x * f + sx]; r += c.R; g += c.G; b += c.B; }
					int k = (y * w + x) * 4, n = f * f;
					o[k] = (byte)(r / n); o[k + 1] = (byte)(g / n); o[k + 2] = (byte)(b / n); o[k + 3] = 255;
				}
			string dir = Dir();
			Directory.CreateDirectory(dir);
			string name = Path.GetFileNameWithoutExtension(Path.GetFileName(S(p, "name", "") ?? "").Trim());
			bool autoName = string.IsNullOrEmpty(name);
			if (autoName) name = $"r_{DateTime.Now:MMdd_HHmmss_fff}_screen";
			string file = Path.Combine(dir, name + ".png");
			using (var fs = File.Create(file)) PlatformUtilities.SavePng(fs, w, h, w, h, o);
			if (autoName) Prune(dir);
			return Ok(new { ok = true, file, image = new { w, h }, window = new { w = s.W, h = s.H }, shrink = f });
		}

		static (int, string) Render(JsonElement p)
		{
			if (Main.dedServ) return Fail("dedicated_server: 服务器没有画面");
			// 要等下一次绘制才出图;在主线程上等就是自己等自己
			if (MainThread.IsCurrent) return Fail("main_thread: /render 只能从 HTTP 调");
			if (Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active) return Fail("not_in_world");

			// 区域
			Rectangle area;
			int? x0 = Int(p, "x0"), y0 = Int(p, "y0"), x1 = Int(p, "x1"), y1 = Int(p, "y1");
			if (x0 != null && y0 != null && x1 != null && y1 != null)
			{
				int l = Math.Min(x0.Value, x1.Value), t = Math.Min(y0.Value, y1.Value);
				area = new Rectangle(l, t, Math.Abs(x1.Value - x0.Value) + 1, Math.Abs(y1.Value - y0.Value) + 1);
			}
			else if (x0 != null || y0 != null || x1 != null || y1 != null)
				return Fail("bad_area: x0/y0/x1/y1 要四个一起给;或者给中心 x/y 加 w/h");
			else
			{
				int w = Int(p, "w") ?? 80, h = Int(p, "h") ?? 50;
				if (w < 1 || h < 1) return Fail("bad_area: w/h 要 ≥1");
				var c = Main.LocalPlayer.Center;
				int cx = Int(p, "x") ?? (int)(c.X / 16f), cy = Int(p, "y") ?? (int)(c.Y / 16f);
				area = new Rectangle(cx - w / 2, cy - h / 2, w, h);
			}
			// 世界最外面一圈本来就不画
			int left = Math.Max(area.Left, 10), top = Math.Max(area.Top, 10);
			int right = Math.Min(area.Right, Main.maxTilesX - 10), bottom = Math.Min(area.Bottom, Main.maxTilesY - 10);
			if (right <= left || bottom <= top) return Fail($"bad_area: 区域在世界外面(世界 {Main.maxTilesX}×{Main.maxTilesY})");
			area = new Rectangle(left, top, right - left, bottom - top);

			int chunksX = (area.Width + ChunkStep - 1) / ChunkStep, chunksY = (area.Height + ChunkStep - 1) / ChunkStep;
			if (chunksX * chunksY > MaxChunks)
				return Fail($"too_large: {area.Width}×{area.Height} 格要拍 {chunksX * chunksY} 块,最多 {MaxChunks} 块(大约 750×750 格);分几次拍");

			// 光照和时间
			string light = S(p, "light", "full").Trim().ToLowerInvariant();
			if (light is not ("full" or "real")) return Fail("bad_light: full 或 real");
			bool full = light == "full";
			string time = S(p, "time", full ? "day" : "current").Trim().ToLowerInvariant();
			if (time is not ("current" or "day" or "night" or "dawn" or "dusk")) return Fail("bad_time: current/day/night/dawn/dusk");

			// 每格像素
			string pxRaw = S(p, "px", "auto").Trim().ToLowerInvariant();
			string grid = S(p, "grid", "ticks").Trim().ToLowerInvariant();
			if (grid is not ("ticks" or "lines" or "cells" or "none")) return Fail("bad_grid: ticks/lines/cells/none");
			int margin = grid == "none" ? 0 : MarginLeft;
			int longSide = Math.Max(area.Width, area.Height), px;
			if (pxRaw == "auto")
			{
				px = PxChoices[0];
				for (int i = PxChoices.Length - 2; i >= 0; i--)   // 自动最多放大到 48
					if (longSide * PxChoices[i] + margin <= 1560) { px = PxChoices[i]; break; }
			}
			else if (!int.TryParse(pxRaw, out px) || Array.IndexOf(PxChoices, px) < 0)
				return Fail("bad_px: auto 或 2/4/8/16/32/48/64");
			if ((long)area.Width * px * area.Height * px > MaxImagePixels)
				return Fail($"too_large: {area.Width}×{area.Height} 格 × 每格 {px} 像素 = {area.Width * px}×{area.Height * px},图太大;px 调小或者分块拍");

			if (!TryColor(S(p, "bg", "#1e222b"), out byte bgR, out byte bgG, out byte bgB)) return Fail("bad_bg: 要 #rrggbb");

			string biomeRaw = S(p, "biome", "auto").Trim().ToLowerInvariant();
			if (!TryBiome(biomeRaw, area, out var biome, out string biomeKey))
				return Fail("bad_biome: auto(按拍的这块)/player(按人所在)/forest/corrupt/crimson/hallow/jungle/snow/desert/ugdesert/ocean/mushroom/dirt/rock");

			var job = new Job
			{
				Area = area, Full = full, Time = time, Biome = biome, SelfCheck = B(p, "selfcheck", false),
				Background = B(p, "background", true), Entities = B(p, "entities", false), Wires = B(p, "wires", false),
				BasePx = Math.Min(px, 16),
			};
			job.W = area.Width * job.BasePx; job.H = area.Height * job.BasePx;
			job.Rgba = new byte[job.W * job.H * 4];
			for (int i = area.X; i < area.Right; i += ChunkStep)
				for (int j = area.Y; j < area.Bottom; j += ChunkStep)
					job.Chunks.Enqueue(new Rectangle(i, j, Math.Min(ChunkSize, area.Right - i), Math.Min(ChunkSize, area.Bottom - j)));
			job.ChunkTotal = job.Chunks.Count;

			// 联机客户端只有服务器发过来的区块
			bool unloaded = Main.netMode == NetmodeID.MultiplayerClient
				&& !Main.sectionManager.TilesLoaded(area.Left, area.Top, area.Right - 1, area.Bottom - 1);

			_jobs.Enqueue(job);
			// 5 秒没轮到 = 游戏没在画(还在读档、窗口没了);撤单,不让它事后偷偷拍
			if (!job.Done.Wait(5000) && Interlocked.CompareExchange(ref job.Phase, 2, 0) == 0)
				return Fail("no_draw: 5 秒内游戏没有画新的一帧,没拍成", 503);
			if (!job.Done.Wait(20000 + job.ChunkTotal * 2000)) return Fail("timeout: 开拍了但没拍完", 503);
			if (job.Error != null) return Fail("draw_failed: " + job.Error, 500);
			// 自检:补光后的亮度该和拍前、和过一会儿稳定下来的一样;差得多就是拍照让屏幕暗了一下
			float settled = -1;
			if (job.SelfCheck) { Thread.Sleep(250); HttpServerSystem.OnMain(() => ScreenLight(), out settled, 2000); }

			var png = Compose(job, px / job.BasePx, grid, bgR, bgG, bgB, out int iw, out int ih, out int ml, out int mt, out int step);
			string dir = Dir();
			Directory.CreateDirectory(dir);
			string name = Path.GetFileNameWithoutExtension(Path.GetFileName(S(p, "name", "") ?? "").Trim());
			bool autoName = string.IsNullOrEmpty(name);
			if (autoName) name = $"r_{DateTime.Now:MMdd_HHmmss_fff}_{area.X}_{area.Y}_{area.Width}x{area.Height}";
			string file = Path.Combine(dir, name + ".png");
			using (var fs = File.Create(file)) PlatformUtilities.SavePng(fs, iw, ih, iw, ih, png);
			if (autoName) Prune(dir);

			return Ok(new
			{
				ok = true,
				file,
				area = new { x0 = area.Left, y0 = area.Top, x1 = area.Right - 1, y1 = area.Bottom - 1, w = area.Width, h = area.Height },
				px_per_tile = px,
				image = new { w = iw, h = ih },
				margin = new { left = ml, top = mt },
				grid,
				grid_step = step,
				light, time, biome = biomeKey,
				background = job.Background, entities = job.Entities, wires = job.Wires,
				selfcheck = job.SelfCheck ? new { screen_light_before = job.LightBefore, screen_light_after = job.LightAfter, screen_light_settled = settled } : null,
				chunks = job.ChunkTotal,
				draw_ms = Math.Round(job.DrawMs, 1),
				unloaded,
				how_to_read = grid == "none"
					? $"图左上角就是格 ({area.Left},{area.Top}),每格 {px} 像素:格x = {area.Left} + 像素x/{px},格y = {area.Top} + 像素y/{px}"
					: $"画面从像素 ({ml},{mt}) 开始,每格 {px} 像素:格x = {area.Left} + (像素x-{ml})/{px},格y = {area.Top} + (像素y-{mt})/{px}。"
						+ $"标尺每 {step} 格标一个数,数字标的是黄条压着的那一格" + (grid == "ticks" ? "" : ";贯穿线画在这一格的左边/上边"),
				note = unloaded ? "联机客户端:这块区域有没从服务器收到的区块,那部分是空的。人走近了再拍" : null,
			});
		}

		// 背景画哪种远景、水是什么颜色、草木要不要染色,原版相机按"人所在的群系"定——人在丛林洞里拍森林里的家,
		// 家后面就成了丛林、天色发紫(11-26 实测)。默认改成按拍的这块的中心判(BiomeZone.Exact = 原版判定)
		static bool TryBiome(string raw, Rectangle area, out CaptureBiome biome, out string key)
		{
			biome = null; key = "player";
			if (raw == "player") return true;
			int cx = area.Center.X, cy = area.Center.Y;
			uint bits;
			if (raw == "auto") bits = BiomeZone.Exact(cx, cy);
			else if (raw is "dirt" or "rock") bits = 0;
			else
			{
				int bit = BiomeZone.ParseBit(raw == "purity" ? "forest" : raw);
				if (bit < 0) return false;
				bits = 1u << bit;
			}
			bool Has(Biome b) => (bits & (uint)b) != 0;
			var s = (b: (CaptureBiome)null, k: "");
			if (Has(Biome.Corrupt)) s = (CaptureBiome.Styles.Corruption, "corrupt");
			else if (Has(Biome.Crimson)) s = (CaptureBiome.Styles.Crimson, "crimson");
			else if (Has(Biome.Hallow)) s = (CaptureBiome.Styles.Hallow, "hallow");
			else if (Has(Biome.Mushroom)) s = (CaptureBiome.Styles.Mushroom, "mushroom");
			else if (Has(Biome.Jungle)) s = (CaptureBiome.Styles.Jungle, "jungle");
			else if (Has(Biome.Snow)) s = (CaptureBiome.Styles.Snow, "snow");
			else if (Has(Biome.UgDesert)) s = (CaptureBiome.Styles.UndergroundDesert, "ugdesert");
			else if (Has(Biome.Desert)) s = (CaptureBiome.Styles.Desert, "desert");
			else if (Has(Biome.Ocean)) s = (CaptureBiome.Styles.Ocean, "ocean");
			// 纯净:地下只有水的颜色分层;地表按世界从左到右的四段森林选远景
			else if (raw == "rock" || (raw == "auto" && cy > Main.rockLayer)) s = (CaptureBiome.Styles.RockLayer, "rock");
			else if (raw == "dirt" || (raw == "auto" && cy > Main.worldSurface)) s = (CaptureBiome.Styles.DirtLayer, "dirt");
			else
				s = (cx < Main.treeX[0] ? CaptureBiome.Styles.Purity : cx < Main.treeX[1] ? CaptureBiome.Styles.Purity2
					: cx < Main.treeX[2] ? CaptureBiome.Styles.Purity3 : CaptureBiome.Styles.Purity4, "forest");
			biome = s.b; key = s.k;
			return true;
		}

		static bool TryColor(string s, out byte r, out byte g, out byte b)
		{
			r = g = b = 0;
			s = (s ?? "").Trim().TrimStart('#');
			if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v)) return false;
			r = (byte)(v >> 16); g = (byte)(v >> 8); b = (byte)v;
			return true;
		}

		// 自动起名的图只留最近 120 张
		static void Prune(string dir)
		{
			try
			{
				var files = new DirectoryInfo(dir).GetFiles("r_*.png");
				if (files.Length <= 120) return;
				Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
				for (int i = 0; i < files.Length - 120; i++) files[i].Delete();
			}
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
		}

		// ---------- 主线程:绘制开头,一帧拍一块 ----------

		internal static void DrawTick(GameTime _)
		{
			if (_cur == null)
			{
				if (!_jobs.TryDequeue(out var next)) return;
				if (Interlocked.CompareExchange(ref next.Phase, 1, 0) != 0) return;   // 等不及撤单了
				_cur = next;
			}
			var job = _cur;
			try
			{
				if (Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active) throw new InvalidOperationException("not_in_world");
				if (job.Build != null)
				{
					if (!RenderScratch(job))
					{
						if (++job.ScratchTries < 600) return;   // 世界正在存档,下一帧再来
						throw new InvalidOperationException("save_busy: 世界一直在存档,没拍成");
					}
				}
				else
				{
					RenderChunk(job, job.Chunks.Dequeue());
					if (job.Chunks.Count > 0) return;
				}
			}
			catch (Exception e) { job.Error = e.GetType().Name + ": " + e.Message; }
			_cur = null;
			job.Done.Set();
		}

		sealed class FullbrightEngine : ILightingEngine
		{
			public void Rebuild() { }
			public void AddLight(int x, int y, Vector3 color) { }
			public void ProcessArea(Rectangle area) { }
			public Vector3 GetColor(int x, int y) => Vector3.One;
			public void Clear() { }
		}
		static readonly FullbrightEngine Fullbright = new();

		// 真实光照的替身:一台新的原版引擎,只算拍的这一块。
		// 原版引擎一轮是四步(调四次 ProcessArea):导出小地图、场景统计、扫描光源、模糊+换上。前两步是给屏幕用的——
		// 场景统计会重置 Main.SceneMetrics、按拍的这块改"附近的音乐盒/喷泉/独石碑"、对这块每个方块触发模组的 NearbyEffects。
		// 拍照只要后两步,所以前三次调用什么都不做,第四次直接跑 扫描→衰减参数→模糊→换上。
		// 【不能调 ProcessBlur / ApplyPerFrameLights】(11-26 二分实测):Port145 给 ApplyPerFrameLights 挂了钩子
		// (GOldMechDraw2Misc.PerFrameLights:同一次游戏更新里第二次调就复用上一份实体光),它的缓存是全局的、不分哪台引擎。
		// 替身一调,缓存被换成替身的空表;紧接着给屏幕补光时游戏引擎的实体光(人、宠物)被这张空表顶掉,
		// 整屏平均亮度掉 1~5%(洞里宠物是主光源,人脚下 0.55→0.20),屏幕暗一帧。原版的模糊就是 衰减参数+实体光+LightMap.Blur,这里跳过实体光
		sealed class SceneLightEngine : ILightingEngine
		{
			const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
			static readonly MethodInfo Scan = typeof(LightingEngine).GetMethod("ProcessScan", Private);
			static readonly MethodInfo Decay = typeof(LightingEngine).GetMethod("UpdateLightDecay", Private);
			static readonly MethodInfo Present = typeof(LightingEngine).GetMethod("Present", Private);
			static readonly FieldInfo Working = typeof(LightingEngine).GetField("_workingLightMap", Private);

			readonly LightingEngine _inner = new();
			int _calls;

			public void ProcessArea(Rectangle area)
			{
				// 版本变了找不到:退回原版的四步(图照样对,只是屏幕可能暗一帧)
				if (Scan == null || Decay == null || Present == null || Working == null) { _inner.ProcessArea(area); return; }
				if (++_calls % 4 != 0) return;
				Scan.Invoke(_inner, new object[] { area });
				Decay.Invoke(_inner, null);
				((LightMap)Working.GetValue(_inner)).Blur();
				Present.Invoke(_inner, null);
			}
			public Vector3 GetColor(int x, int y) => _inner.GetColor(x, y);
			public void Rebuild() { }
			public void AddLight(int x, int y, Vector3 color) { }   // 拍的这一下不要实体光(人手里的火把、宠物)
			public void Clear() { }
		}

		const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
		static readonly FieldInfo ActiveEngineField = typeof(Lighting).GetField("_activeEngine", AnyStatic);

		// 自检用:屏幕这块每 6 格取一个点的平均亮度
		static float ScreenLight()
		{
			Main.GetAreaToLight(out int fx, out int lx, out int fy, out int ly);
			float sum = 0; int n = 0;
			for (int x = fx; x <= lx; x += 6)
				for (int y = fy; y <= ly; y += 6) { sum += Lighting.Brightness(x, y); n++; }
			return n == 0 ? 0 : sum / n;
		}

		// ---------- 临时画布:高空找块空地 → 摆样张 → 拍 → 原样放回,都在这一帧里 ----------

		internal const int ScratchMax = 120;   // 一块(128 格)拍得下,不跨帧:世界被改着的样子不能留到下一帧
		const int ScratchPad = 3;              // 样张四周留的空气,不碰外面的东西
		static readonly FieldInfo IoLockField = typeof(Terraria.IO.WorldFile).GetField("IOLock", AnyStatic);
		static Point _lastSpot = new(-1, -1);

		struct Cell
		{
			public TileTypeData Type; public WallTypeData Wall; public LiquidData Liquid;
			public TileWallWireStateData State; public TileWallBrightnessInvisibilityData Coat;
		}

		// HTTP 线程调:排一张 w×h 格的临时画布,build 在主线程里往给它的矩形上摆东西(直接写 Main.tile),返回拍好的缓冲(透明底,每格 16 像素)
		// configure:入队前改这张画布的拍法(默认全亮、不画背景;设计稿预览会换成真实光照/夜里、让标尺显示设计稿自己的坐标)
		internal static Job RunScratch(int w, int h, Action<Rectangle> build, out string error, Action<Job> configure = null)
		{
			error = null;
			if (Main.dedServ) { error = "dedicated_server: 服务器没有画面"; return null; }
			if (MainThread.IsCurrent) { error = "main_thread: 只能从 HTTP 调"; return null; }
			if (Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active) { error = "not_in_world"; return null; }
			if (w < 1 || h < 1 || w > ScratchMax || h > ScratchMax) { error = $"bad_size: 临时画布最大 {ScratchMax}×{ScratchMax} 格,要的是 {w}×{h}"; return null; }
			var job = new Job
			{
				Area = new Rectangle(0, 0, w, h), Build = build,
				Full = true, Time = "day", Background = false, Biome = CaptureBiome.Styles.Purity,
				BasePx = 16, W = w * 16, H = h * 16, ChunkTotal = 1,
			};
			configure?.Invoke(job);
			job.Rgba = new byte[job.W * job.H * 4];
			_jobs.Enqueue(job);
			if (!job.Done.Wait(5000) && Interlocked.CompareExchange(ref job.Phase, 2, 0) == 0)
			{ error = "no_draw: 5 秒内游戏没有画新的一帧,没拍成"; return null; }
			if (!job.Done.Wait(30000)) { error = "timeout: 开拍了但没拍完"; return null; }
			if (job.Error != null) { error = "draw_failed: " + job.Error; return null; }
			return job;
		}

		// HTTP 线程调:把世界里一块矩形照 /render 的默认拍法拍下来(全亮、白天、带背景、按这块的群系),返回缓冲(每格 16 像素)。
		// 给别的接口顺手出图用(设计稿验收把不一样的格圈出来)
		internal static Job RenderArea(Rectangle area, out string error)
		{
			error = null;
			if (Main.dedServ) { error = "dedicated_server: 服务器没有画面"; return null; }
			if (MainThread.IsCurrent) { error = "main_thread: 只能从 HTTP 调"; return null; }
			if (Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active) { error = "not_in_world"; return null; }
			int left = Math.Max(area.Left, 10), top = Math.Max(area.Top, 10);
			int right = Math.Min(area.Right, Main.maxTilesX - 10), bottom = Math.Min(area.Bottom, Main.maxTilesY - 10);
			if (right <= left || bottom <= top) { error = "bad_area: 区域在世界外面"; return null; }
			area = new Rectangle(left, top, right - left, bottom - top);
			TryBiome("auto", area, out var biome, out _);
			var job = new Job { Area = area, Full = true, Time = "day", Biome = biome, Background = true, BasePx = 16 };
			job.W = area.Width * 16; job.H = area.Height * 16;
			job.Rgba = new byte[job.W * job.H * 4];
			for (int i = area.X; i < area.Right; i += ChunkStep)
				for (int j = area.Y; j < area.Bottom; j += ChunkStep)
					job.Chunks.Enqueue(new Rectangle(i, j, Math.Min(ChunkSize, area.Right - i), Math.Min(ChunkSize, area.Bottom - j)));
			job.ChunkTotal = job.Chunks.Count;
			_jobs.Enqueue(job);
			if (!job.Done.Wait(5000) && Interlocked.CompareExchange(ref job.Phase, 2, 0) == 0)
			{ error = "no_draw: 5 秒内游戏没有画新的一帧,没拍成"; return null; }
			if (!job.Done.Wait(20000 + job.ChunkTotal * 2000)) { error = "timeout: 开拍了但没拍完"; return null; }
			if (job.Error != null) { error = "draw_failed: " + job.Error; return null; }
			return job;
		}

		static bool IsEmpty(Rectangle r)
		{
			for (int x = r.Left; x < r.Right; x++)
				for (int y = r.Top; y < r.Bottom; y++)
				{
					var t = Main.tile[x, y];
					if (t.HasTile || t.WallType != 0 || t.LiquidAmount != 0 || t.RedWire || t.BlueWire || t.GreenWire || t.YellowWire || t.HasActuator) return false;
				}
			return true;
		}

		// 从世界中线往两边、从上往下找;避开屏幕(人正看着的地方)
		static bool FindEmptySky(int w, int h, out Point at)
		{
			Main.GetAreaToLight(out int sx0, out int sx1, out int sy0, out int sy1);
			var screen = new Rectangle(sx0 - 30, sy0 - 30, sx1 - sx0 + 60, sy1 - sy0 + 60);
			bool Ok(int x, int y)
			{
				if (x < 50 || y < 50 || x + w > Main.maxTilesX - 50 || y + h > Main.maxTilesY - 50) return false;
				var r = new Rectangle(x, y, w, h);
				return !r.Intersects(screen) && IsEmpty(r);
			}
			at = _lastSpot;
			if (at.X >= 0 && Ok(at.X, at.Y)) return true;
			int top = 60, bottom = Math.Max(top, (int)(Main.worldSurface * 0.6) - h), mid = Main.maxTilesX / 2;
			for (int y = top; y <= bottom; y += 12)
				for (int d = 0; d < mid; d += 24)
				{
					if (Ok(mid + d, y)) { at = _lastSpot = new Point(mid + d, y); return true; }
					if (Ok(mid - d - w, y)) { at = _lastSpot = new Point(mid - d - w, y); return true; }
				}
			at = default;
			return false;
		}

		// 返回 false = 这一帧没拍(世界正在存档),下一帧再来
		static bool RenderScratch(Job job)
		{
			int w = job.Area.Width, h = job.Area.Height;
			Point spot;
			if (job.At is { } at)
			{
				spot = new Point(at.X - ScratchPad, at.Y - ScratchPad);
				if (spot.X < 12 || spot.Y < 12 || spot.X + w + ScratchPad * 2 > Main.maxTilesX - 12 || spot.Y + h + ScratchPad * 2 > Main.maxTilesY - 12)
					throw new InvalidOperationException("out_of_world: 这个位置太靠世界边上,摆不下");
				// 实地:背景、水色、草木染色按这块地的群系来
				if (TryBiome("auto", new Rectangle(at.X, at.Y, w, h), out var here, out _)) job.Biome = here;
			}
			else if (!FindEmptySky(w + ScratchPad * 2, h + ScratchPad * 2, out spot))
				throw new InvalidOperationException($"no_empty_sky: 高空找不到 {w + ScratchPad * 2}×{h + ScratchPad * 2} 格的空地");
			var outer = new Rectangle(spot.X, spot.Y, w + ScratchPad * 2, h + ScratchPad * 2);
			var area = new Rectangle(spot.X + ScratchPad, spot.Y + ScratchPad, w, h);

			// 单机的自动存档在线程池里读 Main.tile(WorldGen.saveAndPlay → WorldFile.SaveWorld,进门先 TryEnter(IOLock),拿不到就跳过这一次)。
			// 动世界前占住这把锁;它正存着就等下一帧。联机客户端不存世界,不用
			object io = null; bool locked = false;
			if (Main.netMode == NetmodeID.SinglePlayer)
			{
				io = IoLockField?.GetValue(null) ?? throw new InvalidOperationException("找不到 WorldFile.IOLock(游戏版本变了?),不动世界");
				if (!Monitor.TryEnter(io)) return false;
				locked = true;
			}

			var saved = new Cell[outer.Width * outer.Height];
			bool restored = false, destroy = WorldGen.destroyObject, noActions = WorldGen.noTileActions;
			int entities = ActiveItemsAndProjectiles();
			void Restore()
			{
				if (restored) return;
				restored = true;
				for (int x = 0; x < outer.Width; x++)
					for (int y = 0; y < outer.Height; y++)
					{
						var t = Main.tile[outer.X + x, outer.Y + y];
						int i = y * outer.Width + x;
						t.Get<TileTypeData>() = saved[i].Type; t.Get<WallTypeData>() = saved[i].Wall; t.Get<LiquidData>() = saved[i].Liquid;
						t.Get<TileWallWireStateData>() = saved[i].State; t.Get<TileWallBrightnessInvisibilityData>() = saved[i].Coat;
					}
			}
			try
			{
				for (int x = 0; x < outer.Width; x++)
					for (int y = 0; y < outer.Height; y++)
					{
						var t = Main.tile[outer.X + x, outer.Y + y];
						saved[y * outer.Width + x] = new Cell
						{
							Type = t.Get<TileTypeData>(), Wall = t.Get<WallTypeData>(), Liquid = t.Get<LiquidData>(),
							State = t.Get<TileWallWireStateData>(), Coat = t.Get<TileWallBrightnessInvisibilityData>(),
						};
					}
				// 原版各种 CheckXxx(家具没了支撑就拆掉、掉物品)进门都是 if (destroyObject) return;摆着样张的这一下全部跳过。
				// noTileActions:算接缝时沙子这类下面悬空的会变成下落的弹幕(TileFrame → SpawnFallingBlockProjectile),关掉
				WorldGen.destroyObject = true; WorldGen.noTileActions = true;
				job.Build(area);
				for (int x = area.Left; x < area.Right; x++)
					for (int y = area.Top; y < area.Bottom; y++)
					{
						var t = Main.tile[x, y];
						// 家具的贴图坐标是摆的人写死的;普通方块、平台、种植盆按邻居算接缝
						if (t.HasTile && (!Main.tileFrameImportant[t.TileType] || TileID.Sets.Platforms[t.TileType] || t.TileType == TileID.PlanterBox))
							WorldGen.TileFrame(x, y, !Main.tileFrameImportant[t.TileType], true);
						if (t.WallType > 0) Framing.WallFrame(x, y, true);
					}
				job.Area = area;
				RenderChunk(job, area, Restore);   // 拍完先放回世界,再给屏幕补光(不然补光会把样张的光算进去)
			}
			finally
			{
				Restore();
				WorldGen.destroyObject = destroy; WorldGen.noTileActions = noActions;
				if (locked) Monitor.Exit(io);
				job.Spawned = ActiveItemsAndProjectiles() - entities;
			}
			return true;
		}

		// 摆样张不该凭空多出掉落物或弹幕;前后各数一遍,多了就是哪种方块在算接缝时被拆了/掉下来了
		static int ActiveItemsAndProjectiles()
		{
			int n = 0;
			for (int i = 0; i < Main.maxItems; i++) if (Main.item[i].active) n++;
			for (int i = 0; i < Main.maxProjectiles; i++) if (Main.projectile[i].active) n++;
			return n;
		}

		static void RenderChunk(Job job, Rectangle chunk, Action beforeRelight = null)
		{
			if (ActiveEngineField == null) throw new InvalidOperationException("找不到 Lighting._activeEngine(游戏版本变了?)");
			var sw = Stopwatch.StartNew();
			var gd = Main.instance.GraphicsDevice;
			var settings = new CaptureSettings
			{
				Area = job.Area, UseScaling = true,
				CaptureEntities = job.Entities, CaptureBackground = job.Background, CaptureMech = job.Wires,
				Biome = job.Biome ?? CaptureBiome.GetCaptureBiome(-1),   // -1 = 原版的"按人所在的环境"
			};
			if (job.SelfCheck && job.LightBefore < 0) job.LightBefore = ScreenLight();

			// DrawCapture 自己会还原的不管;这里记它不还原的,和它半路抛异常时来不及还原的
			bool dayTime = Main.dayTime; double time = Main.time; bool mapEnabled = Main.mapEnabled;
			Color tileColor = Main.tileColor, sky = Main.ColorOfTheSkies;
			int screenW = Main.screenWidth, screenH = Main.screenHeight, offScreenRange = Main.offScreenRange;
			Vector2 screenPos = Main.screenPosition;
			var viewMatrix = Main.GameViewMatrix;
			object realEngine = ActiveEngineField.GetValue(null);

			RenderTarget2D target = null;
			try
			{
				switch (job.Time)
				{
					case "day": Main.dayTime = true; Main.time = 27000; break;      // 正午
					case "night": Main.dayTime = false; Main.time = 16200; break;   // 午夜
					case "dawn": Main.dayTime = true; Main.time = 1800; break;      // 5:00
					case "dusk": Main.dayTime = true; Main.time = 52200; break;     // 19:00
				}
				Main.mapEnabled = false;   // 开着的话,地图上没探索过的格会被盖成黑块
				// 拍的这一下光照走替身,游戏自己的引擎不参与:全亮是永远白光的假引擎,真实光照是一台新的原版引擎(只算拍的这块)
				ActiveEngineField.SetValue(null, job.Full ? Fullbright : new SceneLightEngine());

				Main.instance.TilesRenderer.PrepareForAreaDrawing(chunk.Left, chunk.Right, chunk.Top, chunk.Bottom, prepareLazily: false);
				Main.instance.TilePaintSystem.PrepareAllRequests();
				target = new RenderTarget2D(gd, TargetSize, TargetSize, false, gd.PresentationParameters.BackBufferFormat, DepthFormat.None);
				gd.SetRenderTarget(target);
				gd.Clear(Color.Transparent);
				// 不套屏幕滤镜(血月、暴雪那些全屏着色器):和原版复古光照模式下拍照走的是同一条路
				Main.instance.DrawCapture(chunk, settings);
				gd.SetRenderTarget(null);

				int pw = chunk.Width * 16, ph = chunk.Height * 16;
				var pixels = new Color[pw * ph];
				target.GetData(0, new Rectangle(0, 0, pw, ph), pixels, 0, pixels.Length);
				Blit(job, chunk, pixels, pw);
			}
			catch
			{
				// 画到一半抛出来:批次可能还开着,屏幕尺寸还是这一块的
				try { Main.spriteBatch.End(); } catch (InvalidOperationException) { }
				try { Main.tileBatch.End(); } catch (InvalidOperationException) { }
				Main.screenWidth = screenW; Main.screenHeight = screenH; Main.screenPosition = screenPos;
				Main.offScreenRange = offScreenRange; Main.GameViewMatrix = viewMatrix;
				throw;
			}
			finally
			{
				gd.SetRenderTarget(null);
				target?.Dispose();
				ActiveEngineField.SetValue(null, realEngine);
				Main.dayTime = dayTime; Main.time = time; Main.mapEnabled = mapEnabled;
				Main.tileColor = tileColor; Main.ColorOfTheSkies = sky;
				try { beforeRelight?.Invoke(); }
				finally
				{
					// 屏幕的光照被清了,补一整轮(扫描→模糊→换上),不然这一帧屏幕是黑的;顺带把场景统计(群系方块数)也扫回屏幕这块
					Main.GetAreaToLight(out int fx, out int lx, out int fy, out int ly);
					for (int i = 0; i < 4; i++) Lighting.LightTiles(fx, lx, fy, ly);
					if (job.SelfCheck) job.LightAfter = ScreenLight();
					job.DrawMs += sw.Elapsed.TotalMilliseconds;
				}
			}
		}

		// 一块的像素写进整张缓冲;每格不足 16 像素时按面积平均缩小
		static void Blit(Job job, Rectangle chunk, Color[] src, int srcW)
		{
			int bp = job.BasePx, f = 16 / bp;
			int ox = (chunk.X - job.Area.X) * bp, oy = (chunk.Y - job.Area.Y) * bp;
			int dw = chunk.Width * bp, dh = chunk.Height * bp;
			var dst = job.Rgba;
			for (int y = 0; y < dh; y++)
			{
				int di = ((oy + y) * job.W + ox) * 4;
				if (f == 1)
				{
					int si = y * srcW;
					for (int x = 0; x < dw; x++, di += 4)
					{
						var c = src[si + x];
						dst[di] = c.R; dst[di + 1] = c.G; dst[di + 2] = c.B; dst[di + 3] = c.A;
					}
					continue;
				}
				for (int x = 0; x < dw; x++, di += 4)
				{
					int r = 0, g = 0, b = 0, a = 0;
					for (int sy = 0; sy < f; sy++)
					{
						int si = (y * f + sy) * srcW + x * f;
						for (int sx = 0; sx < f; sx++) { var c = src[si + sx]; r += c.R; g += c.G; b += c.B; a += c.A; }
					}
					int n = f * f;
					dst[di] = (byte)(r / n); dst[di + 1] = (byte)(g / n); dst[di + 2] = (byte)(b / n); dst[di + 3] = (byte)(a / n);
				}
			}
		}

		// ---------- HTTP 线程:铺底色、放大、画标尺 ----------

		const int MarginLeft = 58, MarginTop = 26;
		static readonly int[] Steps = { 1, 2, 5, 10, 20, 50, 100, 200, 500 };

		internal static byte[] Compose(Job job, int up, string grid, byte bgR, byte bgG, byte bgB, out int w, out int h, out int ml, out int mt, out int step)
		{
			int px = job.BasePx * up;
			bool ruler = grid != "none";
			ml = ruler ? MarginLeft : 0; mt = ruler ? MarginTop : 0;
			int cw = job.W * up, ch = job.H * up;
			w = cw + ml; h = ch + mt;
			var o = new byte[w * h * 4];
			if (ruler)
				for (int i = 0; i < o.Length; i += 4) { o[i] = 22; o[i + 1] = 24; o[i + 2] = 30; o[i + 3] = 255; }

			// 离屏目标里是预乘 alpha:透明的地方(没画背景时的空气)垫上底色
			var src = job.Rgba;
			var row = new byte[cw * 4];
			for (int y = 0; y < job.H; y++)
			{
				int si = y * job.W * 4, ri = 0;
				for (int x = 0; x < job.W; x++, si += 4)
				{
					int ia = 255 - src[si + 3];
					byte r = (byte)Math.Min(255, src[si] + bgR * ia / 255);
					byte g = (byte)Math.Min(255, src[si + 1] + bgG * ia / 255);
					byte b = (byte)Math.Min(255, src[si + 2] + bgB * ia / 255);
					for (int k = 0; k < up; k++, ri += 4) { row[ri] = r; row[ri + 1] = g; row[ri + 2] = b; row[ri + 3] = 255; }
				}
				for (int k = 0; k < up; k++) Buffer.BlockCopy(row, 0, o, ((mt + y * up + k) * w + ml) * 4, row.Length);
			}

			step = 0;
			if (!ruler) return o;
			foreach (int s in Steps) { step = s; if (s * px >= 64) break; }
			var img = new Canvas(o, w, h);
			bool everyCell = grid == "cells" && px >= 8;
			bool through = grid is "lines" or "cells";
			int bar = Math.Max(1, px - 1);

			int labelX0 = job.LabelX ?? job.Area.Left, labelY0 = job.LabelY ?? job.Area.Top;
			for (int i = 0; i < job.Area.Width; i++)
			{
				int tx = labelX0 + i, x = ml + i * px;
				bool major = tx % step == 0;
				if (px >= 8) img.Fill(x, mt - 3, 1, 3, 110, 115, 125);
				if (everyCell && !major) img.Contrast(x, mt, 1, ch, 46);
				if (!major) continue;
				img.Fill(x + (px > 2 ? 1 : 0), mt - 6, bar, 4, 255, 210, 80);
				string label = tx.ToString();
				int tw = Canvas.TextWidth(label);
				img.Text(Math.Clamp(x + px / 2 - tw / 2, ml, Math.Max(ml, w - tw)), 3, label, 235, 235, 235);
				if (through) img.Contrast(x, mt, 1, ch, 105);
			}
			for (int i = 0; i < job.Area.Height; i++)
			{
				int ty = labelY0 + i, y = mt + i * px;
				bool major = ty % step == 0;
				if (px >= 8) img.Fill(ml - 3, y, 3, 1, 110, 115, 125);
				if (everyCell && !major) img.Contrast(ml, y, cw, 1, 46);
				if (!major) continue;
				img.Fill(ml - 6, y + (px > 2 ? 1 : 0), 4, bar, 255, 210, 80);
				string label = ty.ToString();
				img.Text(ml - 10 - Canvas.TextWidth(label), Math.Clamp(y + px / 2 - 7, mt, Math.Max(mt, h - 14)), label, 235, 235, 235);
				if (through) img.Contrast(ml, y, cw, 1, 105);
			}
			return o;
		}

		// 在 RGBA 字节上画实心块、反差线、数字
		internal readonly struct Canvas
		{
			readonly byte[] _o; readonly int _w, _h;
			public Canvas(byte[] o, int w, int h) { _o = o; _w = w; _h = h; }

			public void Fill(int x, int y, int rw, int rh, byte r, byte g, byte b)
			{
				for (int j = Math.Max(0, y); j < Math.Min(_h, y + rh); j++)
					for (int i = Math.Max(0, x); i < Math.Min(_w, x + rw); i++)
					{
						int k = (j * _w + i) * 4;
						_o[k] = r; _o[k + 1] = g; _o[k + 2] = b; _o[k + 3] = 255;
					}
			}

			// 亮的地方压暗、暗的地方提亮,天空和洞里都看得见线
			public void Contrast(int x, int y, int rw, int rh, int alpha)
			{
				for (int j = Math.Max(0, y); j < Math.Min(_h, y + rh); j++)
					for (int i = Math.Max(0, x); i < Math.Min(_w, x + rw); i++)
					{
						int k = (j * _w + i) * 4;
						int lum = (_o[k] * 299 + _o[k + 1] * 587 + _o[k + 2] * 114) / 1000;
						int to = lum > 128 ? 0 : 255;
						_o[k] = (byte)(_o[k] + (to - _o[k]) * alpha / 255);
						_o[k + 1] = (byte)(_o[k + 1] + (to - _o[k + 1]) * alpha / 255);
						_o[k + 2] = (byte)(_o[k + 2] + (to - _o[k + 2]) * alpha / 255);
					}
			}

			// 5×7 点阵数字放大两倍:每个字 10×14,字距 2
			static readonly byte[][] Digits =
			{
				new byte[] { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E },
				new byte[] { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E },
				new byte[] { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F },
				new byte[] { 0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E },
				new byte[] { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 },
				new byte[] { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E },
				new byte[] { 0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E },
				new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 },
				new byte[] { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E },
				new byte[] { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C },
			};

			public static int TextWidth(string s) => s.Length * 12 - 2;

			// 数字之外只有图鉴标签用的几个:w(墙)、点(平台样式)、@(油漆)、横杠
			static readonly byte[] GlyphW = { 0x00, 0x00, 0x11, 0x11, 0x15, 0x15, 0x0A };
			static readonly byte[] GlyphDot = { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C };
			static readonly byte[] GlyphDash = { 0x00, 0x00, 0x00, 0x0E, 0x00, 0x00, 0x00 };
			static readonly byte[] GlyphAt = { 0x0E, 0x11, 0x17, 0x15, 0x17, 0x10, 0x0E };

			public void Text(int x, int y, string s, byte r, byte g, byte b)
			{
				foreach (char ch in s)
				{
					var rows = ch >= '0' && ch <= '9' ? Digits[ch - '0'] : ch == 'w' ? GlyphW : ch == '.' ? GlyphDot : ch == '@' ? GlyphAt : ch == '-' ? GlyphDash : null;
					if (rows != null)
						for (int j = 0; j < 7; j++)
							for (int i = 0; i < 5; i++)
								if ((rows[j] >> (4 - i) & 1) != 0) Fill(x + i * 2, y + j * 2, 2, 2, r, g, b);
					x += 12;
				}
			}
		}
	}
}
