using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Xna.Framework;
using ReLogic.OS;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.Utilities;

namespace AiTerra
{
	// 【给 agent 的颜料盒:素材图鉴】(11-26 主播选的第二步。agent 知道"红木""石板"这些名字,但没见过它们摆出来的样子、
	// 更没见过摆在一起的样子;图鉴就是把每种能放的方块/平台/墙各摆一小块拍下来,附上名字、主色和盖房子要知道的性质)
	//   POST /palette_build {}      生成图鉴(只在单机里做,做一次就行):图集 PNG + index.json,放在 <我的文档>/My Games/Terraria/AiTerraPalette/
	//                               (所有存档目录共用;环境变量 AITERRA_PALETTE_DIR(旧名 TERRABLIND_PALETTE_DIR 也认) 可以改)。图集按颜色排:同色系的挨在一起
	//   POST /palette {"q":"木"}    查:名字(中文/英文内部名)包含;"kind":"block|platform|wall|paint";"flag":"house";"keys":["30","w4"];
	//                               "near":"#8c6239" 按主色从近到远;"have":true 只要背包里有的;"limit":40
	//                               每条给 key、名字、主色、性质、放它的物品编号、背包里有几个、在哪张图集的哪个像素矩形
	//   POST /palette_sheet {"keys":["30","38@13","w4","19.3"],"behind":"w4","px":32}
	//                               现场把这几种并排摆出来拍一张(挑配色时用):"behind" = 方块后面都垫这面墙;也认 "blocks":[..] "walls":[..]
	// key 的写法:方块 = 方块编号 "30";墙 = "w" + 墙编号 "w4";平台 = "方块编号.样式" "19.3";后面加 "@油漆编号" 是刷了漆的 "30@13"。
	// 只收有物品能放出来的;家具(有固定贴图坐标的放置物)不在这里。
	// 样张怎么来的:RenderHttp.RunScratch——高空找块空地,摆、拍、同一帧原样放回,世界不留东西。
	internal static class PaletteHttp
	{
		public static bool Handles(string path) => path is "/palette" or "/palette_build" or "/palette_sheet";

		static readonly JsonSerializerOptions JsonOpt = new()
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
			PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		};
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, JsonOpt));
		static (int, string) Fail(string why, int status = 400) => (status, JsonSerializer.Serialize(new { ok = false, error = why }, JsonOpt));

		static int? Int(JsonElement obj, string key) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;
		static string S(JsonElement obj, string key, string def) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Array ? HttpParams.AsText(v) ?? def : def;
		static bool B(JsonElement obj, string key) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
			&& (v.ValueKind == JsonValueKind.True || HttpParams.AsText(v)?.Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes");
		static List<string> Strings(JsonElement obj, string key)
		{
			var list = new List<string>();
			if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var v)) return list;
			if (v.ValueKind == JsonValueKind.Array) { foreach (var e in v.EnumerateArray()) { string s = HttpParams.AsText(e); if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim()); } }
			else { string s = HttpParams.AsText(v); if (!string.IsNullOrWhiteSpace(s)) list.AddRange(s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); }
			return list;
		}

		public static string Dir()
		{
			string env = EnvVar.Get("PALETTE_DIR");
			return !string.IsNullOrWhiteSpace(env) ? env : Path.Combine(Platform.Get<IPathService>().GetStoragePath("Terraria"), "AiTerraPalette");
		}
		static string RenderDir() => Path.Combine(Main.SavePath, "AiTerra", "render");

		public sealed class Entry
		{
			public string Key { get; set; }
			public string Kind { get; set; }             // block / platform / wall / furniture
			public int Id { get; set; }
			public int Style { get; set; }
			public int[] Size { get; set; }              // 家具占几格 [宽, 高]
			public string Group { get; set; }            // 家具是哪种放置物(方块的英文内部名:Chairs、Tables、Banners…),同一种的不同样式挨在一起
			[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
			public int Paint { get; set; }               // 油漆编号(图鉴里的条目都是 0,对比样张和油漆总表才有)
			public string Name { get; set; }
			public string NameEn { get; set; }
			public List<int> Items { get; set; } = new();
			public List<string> Flags { get; set; } = new();
			public string Rgb { get; set; }              // 样张的平均颜色
			public int[] Hsl { get; set; }               // 色相 0~359、饱和 0~100、明度 0~100
			public string Page { get; set; }
			public int[] Rect { get; set; }              // 在图集里的像素矩形 [x, y, w, h]
		}

		public sealed class PaintInfo
		{
			public int Id { get; set; }
			public string Name { get; set; }
			public int Item { get; set; }
		}

		public sealed class Index
		{
			public string Generated { get; set; }
			public int PxPerTile { get; set; }
			public int TileCount { get; set; }           // 生成时的方块/墙种数:模组变了编号会变,对不上就该重新生成
			public int WallCount { get; set; }
			public List<string> Pages { get; set; } = new();
			public List<Entry> Entries { get; set; } = new();
			public List<PaintInfo> Paints { get; set; } = new();
			public string PaintSheet { get; set; }
			public List<string> PaintSheetBases { get; set; }
		}

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			JsonElement p;
			try { p = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload).RootElement; }
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
			try
			{
				return path switch
				{
					"/palette_build" => Build(),
					"/palette_sheet" => Sheet(p),
					_ => Query(p),
				};
			}
			catch (Exception e) { return Fail("exception: " + e.GetType().Name + ": " + e.Message, 500); }
		}

		// ---------- 收集:有物品能放出来的方块、平台、墙,和油漆 ----------

		const int MaxPaint = PaintID.NegativePaint;   // 1~30;31 是老的夜明漆,1.4.4 起改成涂层了

		internal static string KeyOf(string kind, int id, int style, int paint = 0) =>
			(kind == "wall" ? "w" + id : kind is "platform" or "furniture" ? id + "." + style : id.ToString()) + (paint > 0 ? "@" + paint : "");

		static (List<Entry>, List<PaintInfo>) Collect()
		{
			var map = new Dictionary<string, Entry>();
			var paints = new SortedDictionary<int, PaintInfo>();
			foreach (var kv in ContentSamples.ItemsByType.OrderBy(kv => kv.Key))
			{
				int type = kv.Key; var it = kv.Value;
				if (type <= 0 || it == null || it.IsAir || ItemID.Sets.Deprecated[type]) continue;
				if (it.paint > 0 && it.paint <= MaxPaint && !paints.ContainsKey(it.paint))
					paints[it.paint] = new PaintInfo { Id = it.paint, Name = Lang.GetItemNameValue(type), Item = type };
				string kind; int id, style = 0;
				if (it.createWall > 0) { kind = "wall"; id = it.createWall; }
				else if (it.createTile >= 0)
				{
					id = it.createTile;
					if (TileID.Sets.Platforms[id]) { kind = "platform"; style = it.placeStyle; }
					else if (!Main.tileFrameImportant[id]) kind = "block";
					else continue;   // 家具
				}
				else continue;
				string key = KeyOf(kind, id, style);
				if (!map.TryGetValue(key, out var e))
					map[key] = e = new Entry
					{
						Key = key, Kind = kind, Id = id, Style = style,
						Name = Lang.GetItemNameValue(type), NameEn = ItemID.Search.TryGetName(type, out string en) ? en : null,
						Flags = kind == "wall" ? WallFlags(id) : TileFlags(id),
					};
				e.Items.Add(type);
			}
			return (map.Values.ToList(), paints.Values.ToList());
		}

		// 盖房子要知道的性质
		static readonly Dictionary<string, string> FlagLegend = new()
		{
			["walk_through"] = "人能穿过去(不挡路)",
			["solid_top"] = "只有顶面能站(平台那样)",
			["lets_light"] = "不挡光",
			["glows"] = "自己发光",
			["falls"] = "下面悬空会掉下来(沙子那类)",
			["spreads"] = "会感染周围(腐化/猩红/神圣)",
			["grass"] = "草,会往旁边的土上长",
			["slippery"] = "滑",
			["hurts"] = "碰到掉血",
			["house"] = "算房屋的墙(NPC 认)",
			["not_house"] = "不算房屋的墙(NPC 不认)",
			["see_through"] = "透明,看得到后面的背景",
			// 家具
			["on_floor"] = "要放在地面/台面上",
			["hangs"] = "要挂在天花板下面",
			["on_wall"] = "要挂在背景墙上",
			["on_side"] = "能贴在方块侧面",
			["surface"] = "台面,上面能摆东西(瓶子、蜡烛)",
			["container"] = "能存东西",
			["room_chair"] = "算 NPC 房间要的椅子",
			["room_table"] = "算 NPC 房间要的桌子",
			["room_light"] = "算 NPC 房间要的光源",
			["room_door"] = "算 NPC 房间要的门",
		};

		static List<string> TileFlags(int t)
		{
			var f = new List<string>();
			if (!Main.tileSolid[t]) f.Add("walk_through");
			else if (Main.tileSolidTop[t]) f.Add("solid_top");
			if (!Main.tileBlockLight[t]) f.Add("lets_light");
			if (Main.tileLighted[t]) f.Add("glows");
			if (TileID.Sets.Falling[t]) f.Add("falls");
			if (TileID.Sets.Corrupt[t] || TileID.Sets.Crimson[t] || TileID.Sets.Hallow[t]) f.Add("spreads");
			if (TileID.Sets.Grass[t]) f.Add("grass");
			if (TileID.Sets.IceSkateSlippery[t]) f.Add("slippery");
			if (t is TileID.Spikes or TileID.WoodenSpikes or TileID.Meteorite or TileID.Hellstone) f.Add("hurts");
			return f;
		}

		static List<string> WallFlags(int w)
		{
			var f = new List<string> { Main.wallHouse[w] ? "house" : "not_house" };
			if (WallID.Sets.Transparent[w]) f.Add("see_through");
			if (Main.wallLight[w]) f.Add("lets_light");
			if (WallID.Sets.Corrupt[w] || WallID.Sets.Crimson[w] || WallID.Sets.Hallow[w]) f.Add("spreads");
			return f;
		}

		// ---------- 摆样张 ----------

		// 每种一小块 4×3 格,上面留空写 key。
		// 紧排:只有方块和平台时用,格子间空 1 格。松排:有墙时用——墙的贴图比格子四周各大出 8 像素,空 1 格会粘在一起、盖住字
		const int CellW = 4, CellH = 3;
		readonly record struct Layout(int StepX, int StepY, int OffX, int Cols, int Rows)
		{
			public bool Loose => StepX > 5;
			public int PerPage => Cols * Rows;
		}
		// 一页不超过 1568 像素见方,读图时不会被缩小
		static readonly Layout Tight = new(5, 4, 0, 19, 24), LooseGrid = new(6, 5, 1, 16, 19);
		const byte BgR = 0x40, BgG = 0x44, BgB = 0x4f;   // 中灰底:黑曜石和雪块都分得出来

		static void Stamp(Entry e, int cx, int cy, int behind)
		{
			for (int dx = 0; dx < CellW; dx++)
				for (int dy = 0; dy < CellH; dy++)
				{
					var t = Main.tile[cx + dx, cy + dy];
					if (e.Kind == "wall") { t.WallType = (ushort)e.Id; t.WallColor = (byte)e.Paint; continue; }
					if (behind > 0) t.WallType = (ushort)behind;
					if (e.Kind == "platform")
					{
						if (dy != 0) continue;   // 贴着自己的 key,不然夹在上下两行字中间分不清是谁的
						t.HasTile = true; t.TileType = (ushort)e.Id; t.TileFrameX = 0; t.TileFrameY = (short)(e.Style * 18);
					}
					else { t.HasTile = true; t.TileType = (ushort)e.Id; t.TileFrameX = -1; t.TileFrameY = -1; }
					t.TileColor = (byte)e.Paint;
				}
		}

		// 第 i 个样张左上角在画布里的格坐标
		static (int x, int y) CellAt(int i, int cols, Layout L) => (L.OffX + i % cols * L.StepX, i / cols * L.StepY + (L.StepY - CellH));

		// 第 i 个样张在缓冲(每格 16 像素)里的像素矩形
		static (int x, int y, int w, int h) CellRect(int i, int cols, Layout L)
		{
			var (x, y) = CellAt(i, cols, L);
			return (x * 16, y * 16, CellW * 16, CellH * 16);
		}

		static RenderHttp.Job RenderCells(IReadOnlyList<Entry> cells, int cols, Layout L, int behind, out string error, bool selfCheck = false)
		{
			int rows = (cells.Count + cols - 1) / cols;
			return RenderHttp.RunScratch(L.OffX + Math.Min(cells.Count, cols) * L.StepX, rows * L.StepY, area =>
			{
				for (int i = 0; i < cells.Count; i++)
				{
					var (x, y) = CellAt(i, cols, L);
					Stamp(cells[i], area.X + x, area.Y + y, behind);
				}
			}, out error, j => j.SelfCheck = selfCheck);
		}

		// 样张的平均颜色。缓冲是预乘 alpha:颜色和 alpha 各自求和再相除,透明的地方自然不算
		static void Measure(Entry e, RenderHttp.Job job, int i, int cols, Layout L)
		{
			var (x0, y0, w, h) = CellRect(i, cols, L);
			int inset = 4;
			if (e.Kind == "platform") { h = 16; inset = 2; }
			long r = 0, g = 0, b = 0, a = 0;
			for (int y = y0 + inset; y < y0 + h - inset; y++)
				for (int x = x0 + inset; x < x0 + w - inset; x++)
				{
					int k = (y * job.W + x) * 4;
					r += job.Rgba[k]; g += job.Rgba[k + 1]; b += job.Rgba[k + 2]; a += job.Rgba[k + 3];
				}
			if (a == 0) { e.Rgb = null; e.Hsl = null; return; }
			int R = (int)Math.Min(255, r * 255 / a), G = (int)Math.Min(255, g * 255 / a), Bl = (int)Math.Min(255, b * 255 / a);
			e.Rgb = $"#{R:x2}{G:x2}{Bl:x2}";
			e.Hsl = ToHsl(R, G, Bl);
		}

		static int[] ToHsl(int r, int g, int b)
		{
			float rf = r / 255f, gf = g / 255f, bf = b / 255f;
			float max = Math.Max(rf, Math.Max(gf, bf)), min = Math.Min(rf, Math.Min(gf, bf)), l = (max + min) / 2, d = max - min;
			float h = 0, s = 0;
			if (d > 0.0001f)
			{
				s = d / (1 - Math.Abs(2 * l - 1));
				h = max == rf ? (gf - bf) / d % 6 : max == gf ? (bf - rf) / d + 2 : (rf - gf) / d + 4;
				h *= 60; if (h < 0) h += 360;
			}
			return new[] { (int)h % 360, (int)Math.Round(Math.Min(1, s) * 100), (int)Math.Round(l * 100) };
		}

		static bool TryRgb(string s, out int r, out int g, out int b)
		{
			r = g = b = 0;
			s = (s ?? "").Trim().TrimStart('#');
			if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v)) return false;
			r = v >> 16 & 255; g = v >> 8 & 255; b = v & 255;
			return true;
		}

		// 图集里的顺序:灰的(饱和度低)放最后按明暗排;有颜色的按色相分 12 段,段内从亮到暗
		static (int, int, int) ColorOrder(Entry e)
		{
			if (e.Hsl == null) return (3, 0, 0);
			return e.Hsl[1] < 12 ? (2, 0, -e.Hsl[2]) : (1, e.Hsl[0] / 30, -e.Hsl[2]);
		}

		// 铺底色、放大、在每个样张上面写 key
		static byte[] Finish(RenderHttp.Job job, IReadOnlyList<Entry> cells, int cols, Layout L, int up, out int w, out int h)
		{
			var png = RenderHttp.Compose(job, up, "none", BgR, BgG, BgB, out w, out h, out _, out _, out _);
			var img = new RenderHttp.Canvas(png, w, h);
			for (int i = 0; i < cells.Count; i++)
			{
				var (x, y, _, _) = CellRect(i, cols, L);
				// 松排时让开墙往上多画出来的那 8 像素
				img.Text(x * up, y * up - (L.Loose ? 8 * up + 14 : 15), cells[i].Key, 240, 240, 240);
			}
			return png;
		}

		// ---------- 家具:大小不一,要垫地板/天花板/背景墙,按货架排 ----------

		// 一个样张。方块/墙/平台也能当样张放进货架(对比样张里和家具混排时)
		internal sealed class Slot
		{
			public Entry E;
			public int W = CellW, H = CellH;       // 内容占几格
			public short[,] Fx, Fy;                // 家具每格的贴图坐标;方块/墙/平台是 null
			public bool Floor, Ceiling, BackWall;  // 家具要垫的东西
			public int OX, OY;                     // 原版放这件家具时光标对的那格,相对左上角(TileObjectData.Origin)
			public int X, Y;                       // 排好以后:内容左上角在画布里的格坐标
			// 至少 4 格宽才写得下 key;墙的贴图四周多画 8 像素,多空一格
			public int CellWidth => Math.Max(W, 4) + (E.Kind == "wall" ? 2 : 1);
			public int CellHeight => H + 3;        // key 一行 + 天花板一行 + 内容 + 地板一行
		}

		// 垫的东西用石板:灰、平,不抢样张的颜色
		const ushort PropBlock = TileID.StoneSlab, PropWall = WallID.StoneSlab;
		const int ShelfPage = 96, MaxFurnitureSize = 24;

		// 照 TileObject.Place 的算法把每格的贴图坐标算出来(不调它:它会跑放置钩子,而且要求支撑合法)。只在主线程调。
		// alt:这种家具的第几种摆法(原版的 alternate:椅子、床朝另一边,火把贴墙…),0 是默认
		internal static Slot MakeFurniture(Entry e, out string why, int alt = 0)
		{
			why = null;
			var d = Terraria.ObjectData.TileObjectData.GetTileData(e.Id, e.Style, alt);
			// GetTileData 遇到没有的 alt 不报错,悄悄给回默认摆法;拿到的和默认的是同一份就说明没有这种摆法
			if (alt != 0 && (d == null || ReferenceEquals(d, Terraria.ObjectData.TileObjectData.GetTileData(e.Id, e.Style))))
			{ why = $"没有第 {alt} 种摆法(alt)"; return null; }
			if (d == null)
			{
				// 没有放置数据的里头只收种植盆:贴图纵坐标 = 样式×18,横着的接缝交给 TileFrame,摆一排四个。
				// (宝石 178 照 样式×18 摆出来只露个尖,规则没摸准;滴管本身不画东西;机关、轨道、宝石灯没试——都没收)
				if (e.Id != TileID.PlanterBox) { why = "没有放置数据(TileObjectData),不是按样式摆的东西"; return null; }
				var box = new Slot { E = e, W = 4, H = 1, Fx = new short[4, 1], Fy = new short[4, 1] };
				for (int k = 0; k < 4; k++) box.Fy[k, 0] = (short)(e.Style * 18);
				e.Size = new[] { 1, 1 };
				if (e.Flags.Count == 0 && Main.tileSolidTop[e.Id]) e.Flags.Add("solid_top");
				return box;
			}
			if (d.Width < 1 || d.Height < 1 || d.Width > MaxFurnitureSize || d.Height > MaxFurnitureSize || d.CoordinateHeights == null || d.CoordinateHeights.Length < d.Height)
			{ why = $"尺寸 {d.Width}×{d.Height} 摆不了"; return null; }
			int style = d.CalculatePlacementStyle(e.Style, alt, -1), line = 0;
			if (d.StyleWrapLimit > 0) { line = style / d.StyleWrapLimit * d.StyleLineSkip; style %= d.StyleWrapLimit; }
			int baseX = d.StyleHorizontal ? d.CoordinateFullWidth * style : d.CoordinateFullWidth * line;
			int baseY = d.StyleHorizontal ? d.CoordinateFullHeight * line : d.CoordinateFullHeight * style;
			var s = new Slot { E = e, W = d.Width, H = d.Height, Fx = new short[d.Width, d.Height], Fy = new short[d.Width, d.Height] };
			for (int k = 0; k < d.Width; k++)
			{
				int fy = baseY;
				for (int l = 0; l < d.Height; l++)
				{
					s.Fx[k, l] = (short)(baseX + k * (d.CoordinateWidth + d.CoordinatePadding));
					s.Fy[k, l] = (short)fy;
					fy += d.CoordinateHeights[l] + d.CoordinatePadding;
				}
			}
			s.OX = d.Origin.X; s.OY = d.Origin.Y;
			s.Floor = d.AnchorBottom.tileCount > 0;
			s.Ceiling = d.AnchorTop.tileCount > 0;
			s.BackWall = d.AnchorWall;
			e.Size = new[] { d.Width, d.Height };
			if (e.Flags.Count == 0)
			{
				if (s.Floor) e.Flags.Add("on_floor");
				if (s.Ceiling && !s.Floor) e.Flags.Add("hangs");
				if (s.BackWall) e.Flags.Add("on_wall");
				if (d.AnchorLeft.tileCount > 0 || d.AnchorRight.tileCount > 0) e.Flags.Add("on_side");
				int t = e.Id;
				if (Main.tileLighted[t]) e.Flags.Add("glows");
				if (Main.tileTable[t]) e.Flags.Add("surface");
				if (Main.tileSolidTop[t]) e.Flags.Add("solid_top");
				if (Main.tileContainer[t]) e.Flags.Add("container");
				if (Array.IndexOf(TileID.Sets.RoomNeeds.CountsAsChair, t) >= 0) e.Flags.Add("room_chair");
				if (Array.IndexOf(TileID.Sets.RoomNeeds.CountsAsTable, t) >= 0) e.Flags.Add("room_table");
				if (Array.IndexOf(TileID.Sets.RoomNeeds.CountsAsTorch, t) >= 0) e.Flags.Add("room_light");
				if (Array.IndexOf(TileID.Sets.RoomNeeds.CountsAsDoor, t) >= 0) e.Flags.Add("room_door");
			}
			return s;
		}

		static (List<Slot> slots, List<string> skipped) CollectFurniture()
		{
			var map = new Dictionary<string, Slot>();
			var skipped = new List<string>();
			var seenBad = new HashSet<string>();
			foreach (var kv in ContentSamples.ItemsByType.OrderBy(kv => kv.Key))
			{
				int type = kv.Key; var it = kv.Value;
				if (type <= 0 || it == null || it.IsAir || ItemID.Sets.Deprecated[type] || it.createTile < 0) continue;
				int id = it.createTile, style = it.placeStyle;
				if (!Main.tileFrameImportant[id] || TileID.Sets.Platforms[id]) continue;
				string key = KeyOf("furniture", id, style);
				if (map.TryGetValue(key, out var have)) { have.E.Items.Add(type); continue; }
				if (seenBad.Contains(key)) continue;
				var e = new Entry
				{
					Key = key, Kind = "furniture", Id = id, Style = style,
					Name = Lang.GetItemNameValue(type), NameEn = ItemID.Search.TryGetName(type, out string en) ? en : null,
					Group = TileID.Search.TryGetName(id, out string g) ? g : null,
				};
				var slot = MakeFurniture(e, out string why);
				if (slot == null) { seenBad.Add(key); skipped.Add($"{key} {e.Name}: {why}"); continue; }
				e.Items.Add(type);
				map[key] = slot;
			}
			return (map.Values.OrderBy(s => s.E.Id).ThenBy(s => s.E.Style).ToList(), skipped);
		}

		// 货架排版:从左到右摆,摆不下换行,行高跟这一行最高的走;一页摆满换页
		static List<(List<Slot> slots, int w, int h)> Shelf(IReadOnlyList<Slot> all, int pageW = ShelfPage, int pageH = ShelfPage)
		{
			var pages = new List<(List<Slot>, int, int)>();
			var cur = new List<Slot>();
			int x = 1, y = 0, rowH = 0, usedW = 0;
			foreach (var s in all)
			{
				if (x + s.CellWidth > pageW && x > 1) { y += rowH; x = 1; rowH = 0; }
				if (y + s.CellHeight > pageH && cur.Count > 0)
				{
					pages.Add((cur, usedW, y + rowH));
					cur = new List<Slot>(); x = 1; y = 0; rowH = 0; usedW = 0;
				}
				s.X = x; s.Y = y + 2;
				x += s.CellWidth; rowH = Math.Max(rowH, s.CellHeight); usedW = Math.Max(usedW, x);
				cur.Add(s);
			}
			if (cur.Count > 0) pages.Add((cur, usedW, y + rowH));
			return pages;
		}

		// 只把家具本身写进世界(左上角在 x0,y0);垫不垫东西是调用方的事
		internal static void PutFurniture(Slot s, int x0, int y0)
		{
			for (int k = 0; k < s.W; k++)
				for (int l = 0; l < s.H; l++)
				{
					var t = Main.tile[x0 + k, y0 + l];
					t.HasTile = true; t.TileType = (ushort)s.E.Id; t.TileFrameX = s.Fx[k, l]; t.TileFrameY = s.Fy[k, l];
					t.TileColor = (byte)s.E.Paint; t.BlockType = BlockType.Solid;
				}
		}

		static void StampSlot(Slot s, int ox, int oy, int behind)
		{
			int x0 = ox + s.X, y0 = oy + s.Y;
			if (s.Fx == null) { Stamp(s.E, x0, y0, behind); return; }
			PutFurniture(s, x0, y0);
			int wall = behind > 0 ? behind : s.BackWall ? PropWall : 0;
			for (int k = 0; k < s.W; k++)
			{
				if (wall > 0) for (int l = 0; l < s.H; l++) Main.tile[x0 + k, y0 + l].WallType = (ushort)wall;
				if (s.Ceiling) { var t = Main.tile[x0 + k, y0 - 1]; t.HasTile = true; t.TileType = PropBlock; t.TileFrameX = -1; t.TileFrameY = -1; }
				if (s.Floor) { var t = Main.tile[x0 + k, y0 + s.H]; t.HasTile = true; t.TileType = PropBlock; t.TileFrameX = -1; t.TileFrameY = -1; }
			}
		}

		static RenderHttp.Job RenderSlots(IReadOnlyList<Slot> slots, int w, int h, int behind, out string error, bool selfCheck = false) =>
			RenderHttp.RunScratch(w, h, area => { foreach (var s in slots) StampSlot(s, area.X, area.Y, behind); }, out error, j => j.SelfCheck = selfCheck);

		// 样张内容(不含垫的东西)在缓冲里的像素矩形
		static (int x, int y, int w, int h) SlotRect(Slot s) => (s.X * 16, s.Y * 16, s.W * 16, (s.E.Kind == "platform" ? 1 : s.H) * 16);

		static void MeasureSlot(Slot s, RenderHttp.Job job)
		{
			var (x0, y0, w, h) = SlotRect(s);
			long r = 0, g = 0, b = 0, a = 0;
			for (int y = y0; y < y0 + h; y++)
				for (int x = x0; x < x0 + w; x++)
				{
					int k = (y * job.W + x) * 4;
					r += job.Rgba[k]; g += job.Rgba[k + 1]; b += job.Rgba[k + 2]; a += job.Rgba[k + 3];
				}
			// 家具后面垫了背景墙的话,这个平均色里掺着墙的灰
			if (a == 0) { s.E.Rgb = null; s.E.Hsl = null; return; }
			int R = (int)Math.Min(255, r * 255 / a), G = (int)Math.Min(255, g * 255 / a), Bl = (int)Math.Min(255, b * 255 / a);
			s.E.Rgb = $"#{R:x2}{G:x2}{Bl:x2}";
			s.E.Hsl = ToHsl(R, G, Bl);
		}

		static byte[] FinishSlots(RenderHttp.Job job, IReadOnlyList<Slot> slots, int up, out int w, out int h)
		{
			var png = RenderHttp.Compose(job, up, "none", BgR, BgG, BgB, out w, out h, out _, out _, out _);
			var img = new RenderHttp.Canvas(png, w, h);
			foreach (var s in slots)
				img.Text(s.X * 16 * up, (s.Y - 1) * 16 * up - 15, s.E.Key, 240, 240, 240);   // 写在天花板那一行的上面
			return png;
		}

		// 摆一批家具量主色;哪一页画的时候抛异常(个别放置物没有对应的实体数据就画不了),对半拆开找出是谁,记下来跳过
		static string ProbeFurniture(List<Slot> group, List<Slot> good, List<string> skipped, ref int spawned)
		{
			foreach (var (slots, w, h) in Shelf(group))
			{
				var job = RenderSlots(slots, w, h, 0, out string err);
				if (job != null)
				{
					spawned += job.Spawned;
					foreach (var s in slots) MeasureSlot(s, job);
					good.AddRange(slots);
					continue;
				}
				if (!err.StartsWith("draw_failed")) return err;
				if (slots.Count == 1) { skipped.Add($"{slots[0].E.Key} {slots[0].E.Name}: 画的时候出错({err})"); continue; }
				foreach (var half in new[] { slots.GetRange(0, slots.Count / 2), slots.GetRange(slots.Count / 2, slots.Count - slots.Count / 2) })
				{
					string fatal = ProbeFurniture(half, good, skipped, ref spawned);
					if (fatal != null) return fatal;
				}
			}
			return null;
		}

		static void SavePng(string file, byte[] rgba, int w, int h)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(file));
			using var fs = File.Create(file);
			PlatformUtilities.SavePng(fs, w, h, w, h, rgba);
		}

		// ---------- /palette_build ----------

		static readonly string[] PaintBases = { "30", "38", "54", "w4" };   // 油漆总表刷在:木材、灰砖、玻璃、木墙

		static (int, string) Build()
		{
			if (Main.netMode != NetmodeID.SinglePlayer) return Fail("singleplayer_only: 图鉴在单机档里生成一次就行,产物是文件,联机时直接查");
			var sw = Stopwatch.StartNew();
			if (!HttpServerSystem.OnMain(Collect, out var found, 20000)) return Fail("game_busy", 503);
			var (all, paints) = found;
			int spawned = 0;
			var groups = new[]
			{
				(name: "blocks", L: Tight, list: all.Where(e => e.Kind != "wall").ToList()),
				(name: "walls", L: LooseGrid, list: all.Where(e => e.Kind == "wall").ToList()),
			};

			// 第一遍:按编号顺序摆,只为量每种的主色
			foreach (var (_, L, list) in groups)
				for (int at = 0; at < list.Count; at += L.PerPage)
				{
					var cells = list.GetRange(at, Math.Min(L.PerPage, list.Count - at));
					var job = RenderCells(cells, L.Cols, L, 0, out string err);
					if (job == null) return Fail(err, 503);
					spawned += job.Spawned;
					for (int i = 0; i < cells.Count; i++) Measure(cells[i], job, i, L.Cols, L);
				}

			// 第二遍:按颜色排好再摆(平台跟在方块后面),写 key、存图
			string dir = Dir();
			var index = new Index
			{
				Generated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), PxPerTile = 16,
				TileCount = TileLoader.TileCount, WallCount = WallLoader.WallCount, Paints = paints,
			};
			foreach (var (name, L, list) in groups)
			{
				var sorted = list.OrderBy(e => e.Kind == "platform" ? 1 : 0).ThenBy(ColorOrder).ThenBy(e => e.Id).ThenBy(e => e.Style).ToList();
				for (int at = 0, page = 1; at < sorted.Count; at += L.PerPage, page++)
				{
					var cells = sorted.GetRange(at, Math.Min(L.PerPage, sorted.Count - at));
					var job = RenderCells(cells, L.Cols, L, 0, out string err);
					if (job == null) return Fail(err, 503);
					spawned += job.Spawned;
					string file = $"{name}_{page}.png";
					for (int i = 0; i < cells.Count; i++)
					{
						var (x, y, w, h) = CellRect(i, L.Cols, L);
						cells[i].Page = file; cells[i].Rect = new[] { x, y, w, h };
					}
					SavePng(Path.Combine(dir, file), Finish(job, cells, L.Cols, L, 1, out int iw, out int ih), iw, ih);
					index.Pages.Add(file);
					index.Entries.AddRange(cells);
				}
			}

			// 家具:同一种放置物的各个样式挨着(按方块编号、样式排)。先摆一遍量主色、顺便筛掉画不了的,再排版出图
			if (!HttpServerSystem.OnMain(CollectFurniture, out var furniture, 30000)) return Fail("game_busy", 503);
			var skipped = furniture.skipped;
			var good = new List<Slot>();
			string fatal = ProbeFurniture(furniture.slots, good, skipped, ref spawned);
			if (fatal != null) return Fail(fatal, 503);
			good = good.OrderBy(s => s.E.Id).ThenBy(s => s.E.Style).ToList();
			int furniturePage = 1;
			foreach (var (slots, w, h) in Shelf(good))
			{
				var job = RenderSlots(slots, w, h, 0, out string err);
				if (job == null) return Fail(err, 503);
				spawned += job.Spawned;
				string file = $"furniture_{furniturePage++}.png";
				foreach (var s in slots)
				{
					var (x, y, rw, rh) = SlotRect(s);
					s.E.Page = file; s.E.Rect = new[] { x, y, rw, rh };
				}
				SavePng(Path.Combine(dir, file), FinishSlots(job, slots, 1, out int iw, out int ih), iw, ih);
				index.Pages.Add(file);
				index.Entries.AddRange(slots.Select(s => s.E));
			}

			// 油漆总表:几种底子各刷一遍全部油漆,一行 15 种
			if (paints.Count > 0)
			{
				var cells = new List<Entry>();
				foreach (string b in PaintBases)
					foreach (var paint in paints)
						if (TryParseKey(b + "@" + paint.Id, out var e, out _)) cells.Add(e);
				var job = RenderCells(cells, 15, LooseGrid, 0, out string err);
				if (job == null) return Fail(err, 503);
				spawned += job.Spawned;
				SavePng(Path.Combine(dir, "paints_1.png"), Finish(job, cells, 15, LooseGrid, 1, out int iw, out int ih), iw, ih);
				index.PaintSheet = "paints_1.png"; index.PaintSheetBases = PaintBases.ToList();
			}

			File.WriteAllText(Path.Combine(dir, "index.json"), JsonSerializer.Serialize(index, JsonOpt));
			_index = null;

			return Ok(new
			{
				ok = true, dir, pages = index.Pages, paint_sheet = index.PaintSheet,
				blocks = all.Count(e => e.Kind == "block"), platforms = all.Count(e => e.Kind == "platform"), walls = all.Count(e => e.Kind == "wall"),
				furniture = good.Count, paints = paints.Count,
				no_color = index.Entries.Where(e => e.Rgb == null).Select(e => e.Key).ToList(),   // 样张是全透明的(没画出来)
				skipped_count = skipped.Count,
				skipped = skipped.Take(60),   // 没收进来的家具和原因
				spawned,   // 摆样张时世界里多出来的掉落物/弹幕,该是 0
				ms = sw.ElapsedMilliseconds,
				note = "图集每个样张上面的字是 key(方块编号 / w+墙编号 / 平台和家具的 方块编号.样式 / @后面是油漆编号)。方块和墙按颜色排,家具按种类排;家具下面/上面/后面的灰石板是垫的。查名字和性质用 /palette",
			});
		}

		// ---------- /palette ----------

		static Index _index;
		static DateTime _indexTime;

		internal static Index Load()
		{
			string file = Path.Combine(Dir(), "index.json");
			if (!File.Exists(file)) return null;
			var time = File.GetLastWriteTimeUtc(file);
			if (_index != null && time == _indexTime) return _index;
			_index = JsonSerializer.Deserialize<Index>(File.ReadAllText(file), JsonOpt);
			_indexTime = time;
			return _index;
		}

		internal static Dictionary<int, int> InventoryCounts()
		{
			var have = new Dictionary<int, int>();
			var inv = Main.LocalPlayer?.inventory;
			if (inv == null) return have;
			for (int i = 0; i < 58 && i < inv.Length; i++)
				if (inv[i] != null && !inv[i].IsAir) have[inv[i].type] = have.GetValueOrDefault(inv[i].type) + inv[i].stack;
			return have;
		}

		// 人眼觉得的色差(加权 RGB)
		static double ColorDistance(int r1, int g1, int b1, int r2, int g2, int b2)
		{
			double rm = (r1 + r2) / 2.0, dr = r1 - r2, dg = g1 - g2, db = b1 - b2;
			return Math.Sqrt((2 + rm / 256) * dr * dr + 4 * dg * dg + (2 + (255 - rm) / 256) * db * db);
		}

		static (int, string) Query(JsonElement p)
		{
			var index = Load();
			if (index == null) return Fail($"no_palette: 还没生成图鉴。在单机档里 POST /palette_build {{}} 生成一次(会放到 {Dir()})");
			string stale = index.TileCount != TileLoader.TileCount || index.WallCount != WallLoader.WallCount
				? "图鉴生成之后模组变过(方块/墙的种数对不上),模组内容的编号可能已经不对,重新 /palette_build" : null;
			HttpServerSystem.OnMain(InventoryCounts, out var have, 2000);
			have ??= new Dictionary<int, int>();

			string kind = S(p, "kind", "").Trim().ToLowerInvariant();
			if (kind == "paint")
				return Ok(new
				{
					ok = true, dir = Dir(), generated = index.Generated, stale,
					paints = index.Paints.Select(x => new { x.Id, x.Name, x.Item, have = have.GetValueOrDefault(x.Item) > 0 ? have[x.Item] : (int?)null }),
					sheet = index.PaintSheet,
					sheet_bases = index.PaintSheetBases,
					hint = "刷了漆的 key = 原来的 key + @油漆编号,比如 30@13。总表 sheet 里每种底子各刷一遍;想看别的底子刷漆:/palette_sheet {\"keys\":[\"38@13\",\"w4@25\"]}",
				});

			IEnumerable<Entry> q = index.Entries;
			if (kind != "") { if (kind is not ("block" or "platform" or "wall" or "furniture")) return Fail("bad_kind: block/platform/wall/furniture/paint"); q = q.Where(e => e.Kind == kind); }
			string flag = S(p, "flag", "").Trim().ToLowerInvariant();
			if (flag != "") { if (!FlagLegend.ContainsKey(flag)) return Fail("bad_flag: " + string.Join("/", FlagLegend.Keys)); q = q.Where(e => e.Flags.Contains(flag)); }
			var keys = Strings(p, "keys");
			if (keys.Count > 0) q = q.Where(e => keys.Contains(e.Key));
			string text = S(p, "q", "").Trim();
			if (text != "")
				q = q.Where(e => (e.Name?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
					|| (e.NameEn?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
					|| (e.Group?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) || e.Key == text);
			int Have(Entry e) => e.Items.Sum(i => have.GetValueOrDefault(i));
			if (B(p, "have")) q = q.Where(e => Have(e) > 0);

			string near = S(p, "near", "").Trim();
			var list = q.ToList();
			if (near != "")
			{
				if (!TryRgb(near, out int nr, out int ng, out int nb)) return Fail("bad_near: 要 #rrggbb");
				list = list.Where(e => e.Rgb != null)
					.OrderBy(e => { TryRgb(e.Rgb, out int r, out int g, out int b); return ColorDistance(nr, ng, nb, r, g, b); }).ToList();
			}
			int limit = Math.Clamp(Int(p, "limit") ?? 40, 1, 400);

			return Ok(new
			{
				ok = true, dir = Dir(), generated = index.Generated, stale,
				total = index.Entries.Count,
				matched = list.Count,
				entries = list.Take(limit).Select(e => new
				{
					e.Key, e.Kind, e.Name, e.NameEn, e.Group, e.Size, e.Rgb, e.Hsl, e.Flags, e.Items,
					have = Have(e) > 0 ? Have(e) : (int?)null,
					e.Page, e.Rect,
				}),
				pages = index.Pages,
				flags = FlagLegend,
				hint = "key:方块=编号,墙=w+编号,平台和家具=方块编号.样式。图集 PNG 在 dir 下,rect 是 [x,y,宽,高] 像素。想把几种并排看:/palette_sheet {\"keys\":[...]}",
			});
		}

		// ---------- /palette_sheet ----------

		// ---------- 名字 → key ----------
		// (11-26 主播:"对于agent而言,调用越简单越好")key 可以直接写物品名:"木材"、"木墙"、"木椅"、"木材@深红漆"。
		// 编号对语言模型没有意义,要先查图鉴才知道;名字它本来就知道。名字表从游戏里的物品现算(不靠图鉴文件,模组物品也在内),
		// 当前语言的显示名和英文内部名(Wood、WoodenChair,大小写空格下划线不分)都认。
		// 正好叫这个名字的只有一种就用它;没有正好的、但名字里带它的只有一种也用;有好几种就把候选列出来,不猜
		sealed class Named
		{
			public string Kind, Name, NameEn;
			public int Id, Style;
			public string Key => KeyOf(Kind, Id, Style);
		}
		static Dictionary<string, List<Named>> _byName;
		static List<Named> _named;
		static Dictionary<string, int> _paintByName;
		static readonly object _nameLock = new();
		static string Norm(string s) => (s ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "");

		static void EnsureNames()
		{
			if (_byName != null) return;
			lock (_nameLock)
			{
				if (_byName != null) return;
				var by = new Dictionary<string, List<Named>>();
				var all = new Dictionary<(string, int, int), Named>();
				var paints = new Dictionary<string, int>();
				foreach (var kv in ContentSamples.ItemsByType)
				{
					var it = kv.Value;
					if (kv.Key <= 0 || it == null || it.IsAir || ItemID.Sets.Deprecated[kv.Key]) continue;
					string cn = Lang.GetItemNameValue(kv.Key);
					string en = kv.Key < ItemID.Count ? ItemID.Search.GetName(kv.Key) : it.ModItem?.Name;
					if (it.paint > 0 && it.paint <= MaxPaint && it.paintCoating == 0)
					{
						foreach (string s in new[] { cn, en })
						{
							string n = Norm(s);
							if (n.Length == 0) continue;
							paints.TryAdd(n, it.paint);
							if (n.EndsWith("漆") && n.Length > 1) paints.TryAdd(n[..^1], it.paint);          // "深红" 也认
							if (n.EndsWith("paint") && n.Length > 5) paints.TryAdd(n[..^5], it.paint);      // "deepred" 也认
						}
						continue;
					}
					string kind; int id, style = 0;
					if (it.createWall > 0) { kind = "wall"; id = it.createWall; }
					else if (it.createTile >= 0)
					{
						id = it.createTile;
						if (TileID.Sets.Platforms[id]) { kind = "platform"; style = it.placeStyle; }
						else if (Main.tileFrameImportant[id]) { kind = "furniture"; style = it.placeStyle; }
						else kind = "block";
					}
					else continue;
					if (!all.TryGetValue((kind, id, style), out var named))
						all[(kind, id, style)] = named = new Named { Kind = kind, Id = id, Style = style, Name = cn, NameEn = en };
					foreach (string s in new[] { cn, en })
					{
						string n = Norm(s);
						if (n.Length == 0) continue;
						if (!by.TryGetValue(n, out var list)) by[n] = list = new List<Named>();
						if (!list.Contains(named)) list.Add(named);
					}
				}
				_named = all.Values.ToList();
				_paintByName = paints;
				_byName = by;
			}
		}

		static bool TryPaint(string s, out int paint, out string why)
		{
			why = null;
			if (int.TryParse(s, out paint))
			{
				if (paint >= 1 && paint <= MaxPaint) return true;
				why = $"bad_key: 油漆编号要 1~{MaxPaint}";
				return false;
			}
			EnsureNames();
			if (_paintByName.TryGetValue(Norm(s), out paint)) return true;
			why = $"bad_key: 没有叫「{s}」的油漆。写编号 1~{MaxPaint} 或者名字(红漆、深红漆、黑漆、白漆……/palette {{\"kind\":\"paint\"}} 能列全部)";
			return false;
		}

		static bool TryName(string body, int paint, out Entry e, out string why)
		{
			e = null; why = null;
			EnsureNames();
			string n = Norm(body);
			bool exact = _byName.TryGetValue(n, out var hit);
			if (!exact)
			{
				hit = _named.Where(x => Norm(x.Name).Contains(n) || Norm(x.NameEn).Contains(n)).Take(9).ToList();
				if (hit.Count == 0)
				{
					why = $"bad_key: 没有叫「{body}」的素材(要是能放出来的方块、墙、平台、家具的物品名,也可以写编号)。/palette {{\"q\":\"…\"}} 查查它叫什么";
					return false;
				}
			}
			if (hit.Count > 1)
			{
				why = $"bad_key: 「{body}」{(exact ? "有好几种" : "没有正好叫这个的,名字里带它的有")}:"
					+ string.Join("、", hit.Take(8).Select(x => $"{x.Name}({x.Key})")) + (hit.Count > 8 ? "…" : "") + "。写全名,或者直接写括号里的 key";
				return false;
			}
			var h = hit[0];
			e = new Entry { Key = KeyOf(h.Kind, h.Id, h.Style, paint), Kind = h.Kind, Id = h.Id, Style = h.Style, Paint = paint, Name = h.Name };
			return true;
		}

		static readonly Regex NumericKey = new(@"^w?\d+(\.\d+)?$", RegexOptions.Compiled);

		internal static bool TryParseKey(string key, out Entry e, out string why)
		{
			e = null; why = null;
			const string usage = "(可以直接写物品名:木材、木墙、木椅;也可以写编号:方块=编号,墙=w+编号,平台和家具=方块编号.样式。刷漆在后面加 @油漆名或编号)";
			string[] halves = key.Trim().Split('@');
			if (halves.Length > 2) { why = $"bad_key: {key} 里 @ 只能有一个{usage}"; return false; }
			int paint = 0;
			if (halves.Length == 2 && !TryPaint(halves[1].Trim(), out paint, out why)) return false;
			string body = halves[0].Trim();
			if (body.Length == 0) { why = $"bad_key: {key} 缺素材{usage}"; return false; }
			if (!NumericKey.IsMatch(body.ToLowerInvariant())) return TryName(body, paint, out e, out why);
			key = body.ToLowerInvariant();
			string kind = key.StartsWith('w') ? "wall" : "block";
			string[] parts = key.TrimStart('w').Split('.');
			if (parts.Length > 2 || !int.TryParse(parts[0], out int id) || id < 0) { why = $"bad_key: {key}{usage}"; return false; }
			int style = 0;
			if (parts.Length == 2 && (kind == "wall" || !int.TryParse(parts[1], out style) || style < 0)) { why = $"bad_key: {key}{usage}"; return false; }
			if (kind == "wall") { if (id == 0 || id >= WallLoader.WallCount) { why = $"bad_key: 没有 {id} 号墙"; return false; } }
			else
			{
				if (id >= TileLoader.TileCount) { why = $"bad_key: 没有 {id} 号方块"; return false; }
				if (TileID.Sets.Platforms[id]) kind = "platform";
				else if (Main.tileFrameImportant[id]) kind = "furniture";
				else if (parts.Length == 2) { why = $"bad_key: {key} 只有平台和家具才分样式"; return false; }
			}
			e = new Entry { Key = KeyOf(kind, id, style, paint), Kind = kind, Id = id, Style = style, Paint = paint };
			return true;
		}

		static (int, string) Sheet(JsonElement p)
		{
			var keys = Strings(p, "keys");
			keys.AddRange(Strings(p, "blocks"));
			keys.AddRange(Strings(p, "walls").Select(w => w.StartsWith('w') ? w : "w" + w));
			if (keys.Count == 0) return Fail("need_keys: 给 \"keys\":[\"30\",\"w4\",\"19.3\",\"30@13\"](方块=编号,墙=w+编号,平台=方块编号.样式,刷漆加 @油漆编号)");
			if (keys.Count > 200) return Fail("too_many: 一张最多 200 种");
			var cells = new List<Entry>();
			foreach (string k in keys) { if (!TryParseKey(k, out var e, out string why)) return Fail(why); cells.Add(e); }

			int behind = 0;
			string behindRaw = S(p, "behind", "").Trim();
			if (behindRaw != "")
			{
				if (!TryParseKey(behindRaw.StartsWith('w') ? behindRaw : "w" + behindRaw, out var bw, out string why)) return Fail(why);
				behind = bw.Id;
			}
			int px = Int(p, "px") ?? 32;
			if (px is not (16 or 32 or 48)) return Fail("bad_px: 16/32/48");
			if (cells.Any(e => e.Kind == "furniture")) return FurnitureSheet(p, cells, behind, px);
			var L = behind > 0 || cells.Any(e => e.Kind == "wall") ? LooseGrid : Tight;
			int maxCols = (RenderHttp.ScratchMax - L.OffX) / L.StepX, maxRows = RenderHttp.ScratchMax / L.StepY;
			int cols = Int(p, "cols") ?? Math.Max(1520 / (L.StepX * px), (cells.Count + maxRows - 1) / maxRows);
			cols = Math.Clamp(cols, 1, maxCols);
			if ((cells.Count + cols - 1) / cols > maxRows) return Fail($"too_many: {cols} 列摆不下 {cells.Count} 种(最多 {maxRows} 行),列数调大或者分两张");

			var job = RenderCells(cells, cols, L, behind, out string err, B(p, "selfcheck"));
			if (job == null) return Fail(err, 503);
			var png = Finish(job, cells, cols, L, px / 16, out int iw, out int ih);
			var rects = cells.Select((_, i) => CellRect(i, cols, L)).ToList();
			return SheetResult(p, job, png, iw, ih, px, behind, cells, rects, "每个样张 4×3 格(平台只有最上面一行),上面的字是 key;从左到右、从上到下就是给的顺序");
		}

		// 有家具的对比样张:家具大小不一,走货架排版;方块/墙/平台也照 4×3 一块混在里面
		static (int, string) FurnitureSheet(JsonElement p, List<Entry> cells, int behind, int px)
		{
			// 家具每格的贴图坐标要查放置数据,在主线程算
			if (!HttpServerSystem.OnMain(() =>
			{
				var list = new List<Slot>();
				foreach (var e in cells)
				{
					if (e.Kind != "furniture") { list.Add(new Slot { E = e }); continue; }
					var s = MakeFurniture(e, out string why);
					if (s == null) return (slots: (List<Slot>)null, error: $"bad_key: {e.Key} {why}");
					list.Add(s);
				}
				return (slots: list, error: (string)null);
			}, out var made, 5000)) return Fail("game_busy", 503);
			if (made.slots == null) return Fail(made.error);

			var pages = Shelf(made.slots, Math.Min(RenderHttp.ScratchMax, Math.Max(24, 1520 / px)), RenderHttp.ScratchMax);
			if (pages.Count != 1) return Fail($"too_many: {cells.Count} 种一张摆不下,分几张拍");
			var (slots, w, h) = pages[0];
			var job = RenderSlots(slots, w, h, behind, out string err, B(p, "selfcheck"));
			if (job == null) return Fail(err, 503);
			var png = FinishSlots(job, slots, px / 16, out int iw, out int ih);
			return SheetResult(p, job, png, iw, ih, px, behind, cells, slots.Select(SlotRect).ToList(),
				"上面的字是 key;家具下面/上面/后面的灰石板是垫的(它要放地上/挂天花板/挂墙上),不算样张;从左到右、从上到下就是给的顺序");
		}

		static (int, string) SheetResult(JsonElement p, RenderHttp.Job job, byte[] png, int iw, int ih, int px, int behind,
			List<Entry> cells, List<(int x, int y, int w, int h)> rects, string note)
		{
			string name = Path.GetFileNameWithoutExtension(Path.GetFileName(S(p, "name", "") ?? "").Trim());
			if (string.IsNullOrEmpty(name)) name = $"sheet_{DateTime.Now:MMdd_HHmmss_fff}";
			string file = Path.Combine(RenderDir(), name + ".png");
			SavePng(file, png, iw, ih);

			var index = Load();
			var known = index?.Entries.ToDictionary(e => e.Key);
			var paintNames = index?.Paints.ToDictionary(x => x.Id, x => x.Name);
			return Ok(new
			{
				ok = true, file,
				image = new { w = iw, h = ih },
				px_per_tile = px,
				behind = behind > 0 ? "w" + behind : null,
				spawned = job.Spawned,   // 摆样张时世界里多出来的掉落物/弹幕,该是 0
				scratch_at = new[] { job.Area.X, job.Area.Y, job.Area.Width, job.Area.Height },   // 临时摆在世界的哪块(拍完已原样放回)
				// "selfcheck":true 时给:拍前、拍完补光后的整屏平均亮度,该一样(查摆样张有没有让游戏画面暗一下)
				selfcheck = job.SelfCheck ? new { screen_light_before = job.LightBefore, screen_light_after = job.LightAfter } : null,
				entries = cells.Select((e, i) =>
				{
					var (x, y, w, h) = rects[i];
					Entry k = null; known?.TryGetValue(KeyOf(e.Kind, e.Id, e.Style), out k);
					string paint = null; if (e.Paint > 0) paintNames?.TryGetValue(e.Paint, out paint);
					return new { e.Key, e.Kind, name = k?.Name, paint, size = k?.Size, flags = k?.Flags, rect = new[] { x * px / 16, y * px / 16, w * px / 16, h * px / 16 } };
				}),
				note,
			});
		}
	}
}
