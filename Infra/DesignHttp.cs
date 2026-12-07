using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Enums;
using Terraria.ID;
using Terraria.ObjectData;
using Terraria.Utilities;
using Entry = AiTerra.PaletteHttp.Entry;
using Slot = AiTerra.PaletteHttp.Slot;

namespace AiTerra
{
	// 【给 agent 的草稿纸:设计稿预览】(11-26 主播选的第三步。有了眼睛 /render 和颜料盒 /palette,还差一张不花材料的草稿纸:
	// 把一栋房子的设计写成文本,摆到高空的临时画布上拍一张,看了改、改了再看,定稿之后才去真盖)
	//   POST /design_preview {"file":"D:/x/hut.json"}      设计稿放文件里(改稿只改文件,不用每次把全文发一遍;相对路径相对 <存档目录>/AiTerra/design/)
	//   POST /design_preview {"design":{...}}              或者直接带在请求里
	//   POST /design_preview {"file":…,"x":3300}           【实地预览】给了 x(y 不给就落在地面上)就摆在世界里那个位置拍:看得到和周围的地形、
	//                                                      旁边的房子搭不搭;拍完原样放回,世界不留东西。回 site.top_left(真盖时带上)和 site.clear(要清几格)
	//   POST /design_site {"file":…}                       这份设计稿放哪合适:人左右各 60 列里挑几个候选(要清几格、地面平不平、压不压到别人盖的东西)
	//   POST /design_verify {"file":…,"x":3300}            世界里那一块和设计稿对一遍:哪几格不一样,并拍一张把不一样的格圈红的图
	// 可选:"px":16|32|48(默认按大小挑)  "grid":"ticks"(默认)|"lines"|"cells"|"none"  "margin":2(四周留几格空)
	//      "light":"full"(默认)|"real"  "time":"day|night|dawn|dusk"(real 时默认 day;night 能看火把照到哪)  "background":false  "name":"xxx"
	//
	// 设计稿:
	//   {
	//     "size": [24, 14],                              宽、高(格)。左上角是 (0,0),x 向右、y 向下
	//     "legend": {"#":"30", "=":"19.0", "G":"54", "o":"w4", "R":"38@13", "/":"30:br", "x":null},
	//                                                    一个字符 → 一种素材。可以直接写物品名:"木材"、"木墙"、"木平台"、"红砖@深红漆"
	//                                                    (11-26:编号对 agent 没意义,要先查图鉴;名字它本来就知道。英文内部名 Wood、GrayBrick 也认;
	//                                                    有好几种叫这个名字的会把候选列出来,不猜。预览的 resolved 里回每个名字认成了什么);
	//                                                    也可以照旧写 /palette 的 key:方块 30、墙 w4、平台 19.0、刷漆 @13;
	//                                                    后面加 :half :bl :br :tl :tr 是锤过的形状(半砖 / 斜坡,两个字母 = 实心直角在哪个角:b 下 t 上 l 左 r 右);
	//                                                    null(或 "air" / "空")= 这格必须空着:实地施工时这格有东西会清掉、验收时会查
	//                                                    (写在 tiles 里 = 不能有方块,写在 walls 里 = 不能有墙)。"." 和空格固定表示"这格不管"。
	//                                                    步道、门洞的净高就这么写:{"op":"fill","key":null,"layer":"tiles","rect":[x,y,宽,3]}
	//     "tiles": ["########", "#......#", ...],        前景层(方块、平台、种植盆)的字符画,一行一个字符串,从上到下
	//     "walls": ["........", ".oooooo.", ...],        背景墙层的字符画
	//     "ops": [                                       图元,在字符画之后按顺序做;"layer" 不写就按 key 是不是墙来定
	//       {"op":"fill",  "key":"w4",   "rect":[1,1,22,12]},            填满矩形 [x, y, 宽, 高]
	//       {"op":"frame", "key":"30",   "rect":[0,0,24,14], "t":1},     只画一圈边,t = 边厚
	//       {"op":"line",  "key":"19.0", "from":[1,7], "to":[22,7]},     线
	//       {"op":"set",   "key":"30:br","at":[[3,0],[4,1]]},            点(一个 [x,y] 或一串)
	//       {"op":"grid",  "layer":"tiles", "at":[5,2], "rows":["##","##"]},   在某处再贴一块字符画
	//       {"op":"mirror_x"}                                            把左半边照到右半边(方块、墙、形状;家具不照)
	//     ],
	//     "objects": [                                   家具,最后摆。三种定位任选:
	//       {"key":"15.0",  "on":[5,12]},                站在 (5,12) 这格上面(这格是地板/桌面;家具多格宽时 x 是最左那格)
	//       {"key":"34.0",  "under":[11,0]},             挂在 (11,0) 这格下面
	//       {"key":"240.3", "at":[8,4]},                 左上角在 (8,4)
	//       {"key":"木椅",  "on":[9,12], "facing":"left"} 朝向:left / right(左 / 右)= 人面朝那边放出来的样子,椅子就是脸朝那边
	//       {"key":"15.0",  "on":[9,12], "alt":1}        也可以照旧写 alt = 第几种摆法,默认 0
	//     ]
	//   }
	// 返回:图片路径 + 文字检查——
	//   warnings     字符画哪行长短不对、不认识的字符、家具压在方块上、摆出界
	//   unsupported  哪件家具悬空(该站地上的下面没东西、该挂的上面没东西、该挂墙的后面没墙)
	//   rooms        原版眼里这里面有几间房、每间能不能住 NPC、缺什么(是真把设计摆进世界、用原版的房间判定查的)
	//   symmetry     左右对称了多少;差一点就对称的会列出不对称的格(多半是手误)
	//   materials    要哪些物品各多少个、背包里有几个
	// 图上标尺的数字是设计稿自己的坐标,和字符画的列、行对得上。
	internal static class DesignHttp
	{
		public static bool Handles(string path) => path is "/design_preview" or "/design_build" or "/design_build_status" or "/design_build_stop"
			or "/design_site" or "/design_verify" or "/nav_scaffold";

		static readonly JsonSerializerOptions JsonOpt = new()
		{
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		};
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, JsonOpt));
		static (int, string) Fail(string why, int status = 400) => (status, JsonSerializer.Serialize(new { ok = false, error = why }, JsonOpt));

		static int? Int(JsonElement obj, string key) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;
		static string S(JsonElement obj, string key, string def) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? HttpParams.AsText(v) ?? def : def;
		static bool B(JsonElement obj, string key, bool def) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
				? v.ValueKind == JsonValueKind.True || (v.ValueKind != JsonValueKind.False && HttpParams.AsText(v)?.Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes")
				: def;
		static bool Ints(JsonElement obj, string key, int n, out int[] v)
		{
			v = null;
			return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var a) && IntsOf(a, n, out v);
		}
		static bool IntsOf(JsonElement a, int n, out int[] v)
		{
			v = null;
			if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != n) return false;
			var r = new int[n]; int i = 0;
			foreach (var e in a.EnumerateArray()) { if (!HttpParams.TryInt(e, out long x)) return false; r[i++] = (int)x; }
			v = r;
			return true;
		}

		static string DesignDir() => Path.Combine(Main.SavePath, "AiTerra", "design");
		static string RenderDir() => Path.Combine(Main.SavePath, "AiTerra", "render");

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			JsonElement p;
			try { p = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload).RootElement; }
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
			try
			{
				return path switch
				{
					"/design_build" => Build(p),
					"/design_site" => Site(p),
					"/design_verify" => Verify(p),
					"/nav_scaffold" => Scaffold(p),
					"/design_build_status" => HttpServerSystem.OnMain(TemplateBuild.StatusJson, out string st, 3000) ? (200, st) : Fail("game_busy", 503),
					"/design_build_stop" => HttpServerSystem.OnMain(() => { TemplateBuild.Stop(); return TemplateBuild.StatusJson(); }, out string st2, 3000) ? (200, st2) : Fail("game_busy", 503),
					_ => Preview(p),
				};
			}
			catch (Exception e) { return Fail("exception: " + e.GetType().Name + ": " + e.Message, 500); }
		}

		// ---------- 设计稿读进来的样子 ----------

		const int MaxWarnings = 40;

		sealed class Plan
		{
			public string Name;
			public int W, H;
			public Entry[,] Tile, Wall;         // null = 不放
			public byte[,] Shape;               // 原版的 BlockType:0 整块 1 半砖 2~5 四种斜坡
			// 设计稿点名要空着的格(legend 里的 null / ops 里 key 写 null、air、空):Empty = 前景必须没有方块,NoWall = 必须没有墙。
			// 和"没写"(. / 空格 / 没碰过的格 = 不管)不是一回事:点了名的格施工时会清、验收时会查
			// (11-26 树屋群:步道净高三格没法写,只能靠铺一格墙间接清;原生树叶挡了头,验收还报"一样")
			public bool[,] Empty, NoWall;
			public readonly List<Thing> Things = new();
			public readonly List<string> Warnings = new();
			// 设计稿里用名字写的素材各认成了什么:"木材" → "30 木材"(预览里回给 agent,它看得到有没有认错)
			public readonly Dictionary<string, string> Resolved = new();
			public void Note(string written, Entry e)
			{
				if (e == null || string.Equals(written.Trim(), e.Key, StringComparison.OrdinalIgnoreCase)) return;
				Resolved[written.Trim()] = e.Name != null ? $"{e.Key} {e.Name}" : e.Key;
			}
			public void Warn(string s)
			{
				if (Warnings.Count < MaxWarnings) Warnings.Add(s);
				else if (Warnings.Count == MaxWarnings) Warnings.Add("…还有更多,先改上面这些");
			}
			public bool In(int x, int y) => x >= 0 && y >= 0 && x < W && y < H;
		}

		sealed class Thing
		{
			public string Raw, Mode;            // Mode:at / on / under
			public Entry E;
			public int Alt, PX, PY;             // 设计稿里写的那个点
			public int Facing;                  // facing 写了朝哪边:-1 左、1 右、0 没写(按 alt)
			public Slot S;
			public int X, Y;                    // 算出来的左上角
			public bool Dropped;
		}

		readonly record struct Mat(Entry E, byte Shape, bool Air);

		// 形状名 → 原版 BlockType。两个字母 = 实心直角在哪个角(11-26 摆出来看图对过)
		static readonly Dictionary<string, byte> ShapeNames = new()
		{
			["half"] = (byte)BlockType.HalfBlock, ["半砖"] = (byte)BlockType.HalfBlock,
			["bl"] = (byte)BlockType.SlopeDownLeft, ["br"] = (byte)BlockType.SlopeDownRight,
			["tl"] = (byte)BlockType.SlopeUpLeft, ["tr"] = (byte)BlockType.SlopeUpRight,
		};
		static byte MirrorShape(byte s) => (BlockType)s switch
		{
			BlockType.SlopeDownLeft => (byte)BlockType.SlopeDownRight, BlockType.SlopeDownRight => (byte)BlockType.SlopeDownLeft,
			BlockType.SlopeUpLeft => (byte)BlockType.SlopeUpRight, BlockType.SlopeUpRight => (byte)BlockType.SlopeUpLeft,
			_ => s,
		};

		const string KeyHelp = "key 可以直接写物品名(木材、木墙、木平台),也可以写 /palette 的编号(方块 30、墙 w4、平台 19.0);刷漆加 @深红漆 或 @13,锤过的形状加 :half/:bl/:br/:tl/:tr";

		// 字符画和图元里的 key:方块、平台、种植盆、墙(家具写在 objects 里)
		static bool ParseMat(JsonElement v, out Mat mat, out string why)
		{
			mat = default; why = null;
			if (v.ValueKind == JsonValueKind.Null) { mat = new Mat(null, 0, true); return true; }
			string raw = HttpParams.AsText(v)?.Trim();
			if (string.IsNullOrEmpty(raw) || raw.ToLowerInvariant() is "air" or "none" or "空") { mat = new Mat(null, 0, true); return true; }
			byte shape = 0;
			int colon = raw.IndexOf(':');
			if (colon >= 0)
			{
				if (!ShapeNames.TryGetValue(raw[(colon + 1)..].Trim().ToLowerInvariant(), out shape)) { why = $"bad_key: {raw} 的形状只有 half(半砖)/bl/br/tl/tr"; return false; }
				raw = raw[..colon];
			}
			if (!PaletteHttp.TryParseKey(raw, out var e, out why)) return false;
			if (e.Kind == "furniture" && e.Id != TileID.PlanterBox) { why = $"bad_key: {raw} 是家具,写到 objects 里({{\"key\":\"{raw}\",\"on\":[x,y]}})"; return false; }
			if (shape != 0 && e.Kind is not ("block" or "platform")) { why = $"bad_key: {raw} 不能锤形状(只有方块和平台能)"; return false; }
			mat = new Mat(e, shape, false);
			return true;
		}

		static string LayerOf(Entry e) => e.Kind == "wall" ? "walls" : "tiles";

		// layer == null 且是清空:两层都清。清空 = 点名这格要空着(Empty / NoWall),后面再往这格放东西就不算空了
		static void Put(Plan plan, string layer, int x, int y, Mat m)
		{
			if (!plan.In(x, y)) return;
			if (layer is null or "walls" && (m.Air || m.E.Kind == "wall")) { plan.Wall[x, y] = m.Air ? null : m.E; plan.NoWall[x, y] = m.Air; }
			if (layer is null or "tiles" && (m.Air || m.E.Kind != "wall")) { plan.Tile[x, y] = m.Air ? null : m.E; plan.Shape[x, y] = m.Air ? (byte)0 : m.Shape; plan.Empty[x, y] = m.Air; }
		}

		static void ApplyGrid(Plan plan, Dictionary<char, Mat> legend, HashSet<string> said, string layer, JsonElement rows, int ax, int ay, bool whole)
		{
			int r = 0;
			foreach (var rowEl in rows.EnumerateArray())
			{
				string row = rowEl.ValueKind == JsonValueKind.String ? rowEl.GetString() : "";
				if (whole && row.Length != plan.W)
					plan.Warn($"{layer} 第 {r} 行有 {row.Length} 个字符,宽是 {plan.W}({(row.Length > plan.W ? "多" : "少")} {Math.Abs(row.Length - plan.W)} 个)");
				for (int c = 0; c < row.Length; c++)
				{
					char ch = row[c];
					if (ch is '.' or ' ') continue;
					if (!legend.TryGetValue(ch, out var m))
					{
						if (said.Add("?" + ch)) plan.Warn($"字符 '{ch}' 不在 legend 里(第一次出现在 {layer} 第 {r} 行第 {c} 列),当成不动");
						continue;
					}
					if (!m.Air && LayerOf(m.E) != layer)
					{
						if (said.Add(layer + ch)) plan.Warn($"字符 '{ch}'({m.E.Key})是{(m.E.Kind == "wall" ? "墙" : "方块")},却写在 {layer} 层(第 {r} 行第 {c} 列),没摆。墙写 walls,方块和平台写 tiles");
						continue;
					}
					Put(plan, layer, ax + c, ay + r, m);
				}
				r++;
			}
			if (whole && r != plan.H) plan.Warn($"{layer} 有 {r} 行,高是 {plan.H}");
		}

		static string ApplyOps(Plan plan, Dictionary<char, Mat> legend, HashSet<string> said, JsonElement ops)
		{
			int n = 0;
			foreach (var op in ops.EnumerateArray())
			{
				n++;
				string name = S(op, "op", "").Trim().ToLowerInvariant();
				string where = $"ops 第 {n} 条 {name}";
				string layer = S(op, "layer", null)?.Trim().ToLowerInvariant();
				if (layer != null && layer is not ("tiles" or "walls")) return $"bad_op: {where} 的 layer 只能是 tiles 或 walls";
				if (name == "mirror_x")
				{
					for (int y = 0; y < plan.H; y++)
						for (int x = 0; x < plan.W / 2; x++)
						{
							int m = plan.W - 1 - x;
							plan.Tile[m, y] = plan.Tile[x, y]; plan.Wall[m, y] = plan.Wall[x, y]; plan.Shape[m, y] = MirrorShape(plan.Shape[x, y]);
							plan.Empty[m, y] = plan.Empty[x, y]; plan.NoWall[m, y] = plan.NoWall[x, y];
						}
					continue;
				}
				if (name == "grid")
				{
					if (layer == null) return $"bad_op: {where} 要写 layer(tiles 或 walls)";
					if (!op.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return $"bad_op: {where} 缺 rows";
					int[] at = { 0, 0 };
					if (op.TryGetProperty("at", out _) && !Ints(op, "at", 2, out at)) return $"bad_op: {where} 的 at 要 [x,y]";
					ApplyGrid(plan, legend, said, layer, rows, at[0], at[1], false);
					continue;
				}
				if (name is not ("fill" or "frame" or "line" or "set")) return $"bad_op: {where} 不认识(有 fill/frame/line/set/grid/mirror_x)";
				if (!op.TryGetProperty("key", out var keyEl)) return $"bad_op: {where} 缺 key(清空写 \"key\":null)";
				if (!ParseMat(keyEl, out var mat, out string why)) return $"{why}({where})。{KeyHelp}";
				if (!mat.Air && layer != null && LayerOf(mat.E) != layer) return $"bad_op: {where} 的 key {mat.E.Key} 不属于 {layer} 层";
				string target = mat.Air ? layer : LayerOf(mat.E);

				if (name is "fill" or "frame")
				{
					if (!Ints(op, "rect", 4, out var r) || r[2] < 1 || r[3] < 1) return $"bad_op: {where} 的 rect 要 [x,y,宽,高]";
					int t = name == "frame" ? Math.Max(1, Int(op, "t") ?? 1) : int.MaxValue;
					for (int y = r[1]; y < r[1] + r[3]; y++)
						for (int x = r[0]; x < r[0] + r[2]; x++)
							if (x - r[0] < t || r[0] + r[2] - 1 - x < t || y - r[1] < t || r[1] + r[3] - 1 - y < t) Put(plan, target, x, y, mat);
					if (r[0] < 0 || r[1] < 0 || r[0] + r[2] > plan.W || r[1] + r[3] > plan.H) plan.Warn($"{where} 的 rect [{string.Join(",", r)}] 有一部分在设计稿外面({plan.W}×{plan.H}),外面的没摆");
				}
				else if (name == "line")
				{
					if (!Ints(op, "from", 2, out var a) || !Ints(op, "to", 2, out var b)) return $"bad_op: {where} 要 from:[x,y] 和 to:[x,y]";
					int dx = Math.Abs(b[0] - a[0]), dy = Math.Abs(b[1] - a[1]), sx = a[0] < b[0] ? 1 : -1, sy = a[1] < b[1] ? 1 : -1, err = dx - dy, x = a[0], y = a[1];
					for (int guard = 0; guard < 1000; guard++)
					{
						Put(plan, target, x, y, mat);
						if (x == b[0] && y == b[1]) break;
						int e2 = 2 * err;
						if (e2 > -dy) { err -= dy; x += sx; }
						if (e2 < dx) { err += dx; y += sy; }
					}
					if (!plan.In(a[0], a[1]) || !plan.In(b[0], b[1])) plan.Warn($"{where} 有一头在设计稿外面,外面的没摆");
				}
				else
				{
					if (!op.TryGetProperty("at", out var at) || at.ValueKind != JsonValueKind.Array || at.GetArrayLength() == 0) return $"bad_op: {where} 要 at:[x,y] 或 at:[[x,y],…]";
					var points = new List<int[]>();
					if (at[0].ValueKind == JsonValueKind.Array) { foreach (var pt in at.EnumerateArray()) { if (!IntsOf(pt, 2, out var xy)) return $"bad_op: {where} 的 at 里每个点要 [x,y]"; points.Add(xy); } }
					else { if (!IntsOf(at, 2, out var xy)) return $"bad_op: {where} 的 at 要 [x,y]"; points.Add(xy); }
					foreach (var xy in points)
					{
						if (!plan.In(xy[0], xy[1])) plan.Warn($"{where} 的点 ({xy[0]},{xy[1]}) 在设计稿外面,没摆");
						Put(plan, target, xy[0], xy[1], mat);
					}
				}
			}
			return null;
		}

		static string ParsePlan(JsonElement d, out Plan plan)
		{
			plan = null;
			if (d.ValueKind != JsonValueKind.Object) return "bad_design: 设计稿要是一个对象 {\"size\":[宽,高],…}";
			bool hasTiles = d.TryGetProperty("tiles", out var tiles) && tiles.ValueKind == JsonValueKind.Array;
			bool hasWalls = d.TryGetProperty("walls", out var walls) && walls.ValueKind == JsonValueKind.Array;
			int w, h;
			if (Ints(d, "size", 2, out var size)) { w = size[0]; h = size[1]; }
			else if (hasTiles || hasWalls)
			{
				// 没写 size 就按字符画最长的那行和行数算
				var rows = (hasTiles ? tiles.EnumerateArray() : Enumerable.Empty<JsonElement>()).Concat(hasWalls ? walls.EnumerateArray() : Enumerable.Empty<JsonElement>()).ToList();
				w = rows.Max(r => r.ValueKind == JsonValueKind.String ? r.GetString().Length : 0);
				h = Math.Max(hasTiles ? tiles.GetArrayLength() : 0, hasWalls ? walls.GetArrayLength() : 0);
			}
			else return "bad_design: 缺 size:[宽,高]";
			int max = RenderHttp.ScratchMax - 2 * MaxMargin;
			if (w < 1 || h < 1 || w > max || h > max) return $"bad_design: size [{w},{h}] 要在 1~{max} 之间(更大的分块预览)";
			plan = new Plan { Name = S(d, "name", null), W = w, H = h, Tile = new Entry[w, h], Wall = new Entry[w, h], Shape = new byte[w, h], Empty = new bool[w, h], NoWall = new bool[w, h] };

			var legend = new Dictionary<char, Mat>();
			if (d.TryGetProperty("legend", out var lg))
			{
				if (lg.ValueKind != JsonValueKind.Object) return "bad_design: legend 要是 {\"字符\":\"key\",…}";
				foreach (var kv in lg.EnumerateObject())
				{
					if (kv.Name.Length != 1) return $"bad_design: legend 的键 \"{kv.Name}\" 要是一个字符";
					if (kv.Name[0] is '.' or ' ') return "bad_design: \".\" 和空格固定表示这格不动,不能当 legend 的键";
					if (!ParseMat(kv.Value, out var m, out string why)) return $"{why}(legend \"{kv.Name}\")。{KeyHelp}";
					legend[kv.Name[0]] = m;
					if (!m.Air) plan.Note((HttpParams.AsText(kv.Value) ?? "").Split(':')[0], m.E);
				}
			}
			var said = new HashSet<string>();
			if (hasWalls) ApplyGrid(plan, legend, said, "walls", walls, 0, 0, true);
			if (hasTiles) ApplyGrid(plan, legend, said, "tiles", tiles, 0, 0, true);
			if (d.TryGetProperty("ops", out var ops))
			{
				if (ops.ValueKind != JsonValueKind.Array) return "bad_design: ops 要是数组";
				string err = ApplyOps(plan, legend, said, ops);
				if (err != null) return err;
			}
			if (d.TryGetProperty("objects", out var objects))
			{
				if (objects.ValueKind != JsonValueKind.Array) return "bad_design: objects 要是数组";
				int n = 0;
				foreach (var o in objects.EnumerateArray())
				{
					n++;
					string raw = S(o, "key", null);
					if (raw == null) return $"bad_design: objects 第 {n} 个缺 key";
					if (!PaletteHttp.TryParseKey(raw, out var e, out string why)) return $"{why}(objects 第 {n} 个)";
					if (e.Kind != "furniture") return $"bad_design: objects 第 {n} 个 {raw} 不是家具({(e.Kind == "wall" ? "墙写 walls" : "方块和平台写 tiles")},或者用 ops 的 set)";
					string mode = o.TryGetProperty("on", out _) ? "on" : o.TryGetProperty("under", out _) ? "under" : "at";
					if (!Ints(o, mode, 2, out var xy)) return $"bad_design: objects 第 {n} 个 {raw} 要写位置:on:[x,y](站在这格上面)、under:[x,y](挂在这格下面)或 at:[x,y](左上角)";
					// 朝向:facing 写 left / right(左 / 右)= 人面朝那边放出来的样子(椅子就是脸朝那边);也可以照旧写 alt
					int face = (S(o, "facing", null) ?? S(o, "face", null))?.Trim().ToLowerInvariant() switch
					{
						null or "" => 0,
						"left" or "l" or "左" or "朝左" => -1,
						"right" or "r" or "右" or "朝右" => 1,
						_ => 2,
					};
					if (face == 2) return $"bad_design: objects 第 {n} 个 {raw} 的 facing 只能是 left / right(左 / 右)";
					plan.Note(raw, e);
					plan.Things.Add(new Thing { Raw = raw, E = e, Mode = mode, PX = xy[0], PY = xy[1], Alt = Int(o, "alt") ?? 0, Facing = face });
				}
			}
			return null;
		}

		// 家具占几格要查放置数据(主线程):算出左上角,出界的、摆不了的去掉,压着方块的把方块顶掉
		static void ResolveThings(Plan plan)
		{
			var taken = new Thing[plan.W, plan.H];
			foreach (var t in plan.Things)
			{
				if (t.Facing != 0)
				{
					// 原版的朝向 = 这种家具的哪一种摆法(alternate)标着"人朝左放"/"人朝右放";0 是基础摆法,1 起是其余的
					int count = TileObjectData.GetTileData(t.E.Id, t.E.Style)?.AlternatesCount ?? 0, found = -1;
					for (int a = 0; a <= count && found < 0; a++)
						if (TemplateBuild.DirOf(t.E.Id, t.E.Style, a) == t.Facing) found = a;
					if (found >= 0) t.Alt = found;
					else plan.Warn($"家具 {t.Raw} 不分左右,facing 没用上");
				}
				t.S = PaletteHttp.MakeFurniture(t.E, out string why, t.Alt);
				if (t.S == null) { t.Dropped = true; plan.Warn($"家具 {t.Raw} 摆不了:{why}"); continue; }
				if (t.E.Id == TileID.PlanterBox) { t.Dropped = true; plan.Warn($"种植盆 {t.Raw} 是一格一格连着摆的,写到 tiles 里(legend 里给它一个字符),没摆"); continue; }
				t.X = t.PX;
				t.Y = t.Mode switch { "on" => t.PY - t.S.H, "under" => t.PY + 1, _ => t.PY };
				if (!plan.In(t.X, t.Y) || !plan.In(t.X + t.S.W - 1, t.Y + t.S.H - 1))
				{
					t.Dropped = true;
					plan.Warn($"家具 {t.Raw}({t.S.W}×{t.S.H})按 {t.Mode}:[{t.PX},{t.PY}] 要占 ({t.X},{t.Y})~({t.X + t.S.W - 1},{t.Y + t.S.H - 1}),出了设计稿,没摆");
					continue;
				}
				bool overTile = false; Thing overThing = null;
				for (int k = 0; k < t.S.W; k++)
					for (int l = 0; l < t.S.H; l++)
					{
						int x = t.X + k, y = t.Y + l;
						if (taken[x, y] != null) overThing = taken[x, y];
						if (plan.Tile[x, y] != null) { overTile = true; plan.Tile[x, y] = null; plan.Shape[x, y] = 0; }
						plan.Empty[x, y] = false;
						taken[x, y] = t;
					}
				if (overThing != null) plan.Warn($"家具 {t.Raw} 在 ({t.X},{t.Y}) 和 {overThing.Raw} 叠在一起了");
				if (overTile) plan.Warn($"家具 {t.Raw} 在 ({t.X},{t.Y})~({t.X + t.S.W - 1},{t.Y + t.S.H - 1}) 压着方块,那几格方块被它顶掉了");
			}
		}

		// ---------- 摆进世界(主线程,临时画布上) ----------

		static void Stamp(Plan plan, int ox, int oy)
		{
			for (int x = 0; x < plan.W; x++)
				for (int y = 0; y < plan.H; y++)
				{
					var t = Main.tile[ox + x, oy + y];
					var wall = plan.Wall[x, y];
					if (wall != null) { t.WallType = (ushort)wall.Id; t.WallColor = (byte)wall.Paint; }
					var e = plan.Tile[x, y];
					if (e == null) continue;
					t.HasTile = true; t.TileType = (ushort)e.Id; t.TileColor = (byte)e.Paint;
					// 平台和种植盆:贴图纵坐标 = 样式×18,横着的接缝后面由 TileFrame 算;普通方块整个交给 TileFrame
					if (e.Kind == "block") { t.TileFrameX = -1; t.TileFrameY = -1; }
					else { t.TileFrameX = 0; t.TileFrameY = (short)(e.Style * 18); }
					t.BlockType = (BlockType)plan.Shape[x, y];
				}
			foreach (var th in plan.Things)
				if (!th.Dropped) PaletteHttp.PutFurniture(th.S, ox + th.X, oy + th.Y);
		}

		// 实地预览:真盖的时候会先清掉的东西(要放东西的格上别的方块、屋里的方块)在这一下先拿掉,被动到的树连上面的一起拿掉。
		// 只动 bounds 里面的格——临时画布只存了这一块,出了这块的改动放不回去。返回清了几格(草、花这类一碰就掉的不算)
		static int ClearForDesign(Plan plan, int ox, int oy, Rectangle bounds)
		{
			var thing = new bool[plan.W, plan.H];
			foreach (var th in plan.Things)
				if (!th.Dropped)
					for (int a = 0; a < th.S.W; a++)
						for (int b = 0; b < th.S.H; b++) thing[th.X + a, th.Y + b] = true;
			int n = 0;
			for (int x = 0; x < plan.W; x++)
				for (int y = 0; y < plan.H; y++)
				{
					var t = Main.tile[ox + x, oy + y];
					if (plan.NoWall[x, y]) t.WallType = 0;
					if (plan.Tile[x, y] == null && plan.Wall[x, y] == null && !thing[x, y] && !plan.Empty[x, y]) continue;
					if (!t.HasTile) continue;
					if (plan.Tile[x, y] != null && t.TileType == plan.Tile[x, y].Id) continue;
					bool tree = TileID.Sets.IsATreeTrunk[t.TileType];
					if (!Main.tileCut[t.TileType]) n++;
					t.HasTile = false;
					if (!tree) continue;
					for (int r = oy + y - 1; r >= bounds.Top; r--)
					{
						bool any = false;
						for (int c = Math.Max(bounds.Left, ox + x - 1); c <= Math.Min(bounds.Right - 1, ox + x + 1); c++)
						{
							var up = Main.tile[c, r];
							if (up.HasTile && TileID.Sets.IsATreeTrunk[up.TileType]) { up.HasTile = false; any = true; }
						}
						if (!any) break;
					}
				}
			return n;
		}

		// ---------- 文字检查(主线程,设计摆在世界里的那一下) ----------

		static bool Holds(int wx, int wy)
		{
			var t = Main.tile[wx, wy];
			return t.HasTile && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType] || Main.tileTable[t.TileType]);
		}

		// 这件家具有没有东西托着/挂着:它的任何一种摆法(原版的 alternate:落地、贴左墙、贴右墙、贴背景墙…)的要求全满足就算
		static bool Anchored(Thing th, int wx, int wy)
		{
			var basis = TileObjectData.GetTileData(th.E.Id, th.E.Style);
			if (basis == null) return true;
			for (int alt = 0; alt <= 8; alt++)
			{
				var d = TileObjectData.GetTileData(th.E.Id, th.E.Style, alt);
				if (alt > 0 && ReferenceEquals(d, basis)) break;   // 没有更多摆法了
				bool ok = true;
				for (int i = 0; i < d.AnchorBottom.tileCount; i++) ok &= Holds(wx + d.AnchorBottom.checkStart + i, wy + d.Height);
				for (int i = 0; i < d.AnchorTop.tileCount; i++) ok &= Holds(wx + d.AnchorTop.checkStart + i, wy - 1);
				for (int i = 0; i < d.AnchorLeft.tileCount; i++) ok &= Holds(wx - 1, wy + d.AnchorLeft.checkStart + i);
				for (int i = 0; i < d.AnchorRight.tileCount; i++) ok &= Holds(wx + d.Width, wy + d.AnchorRight.checkStart + i);
				if (d.AnchorWall)
					for (int k = 0; k < d.Width; k++)
						for (int l = 0; l < d.Height; l++) ok &= Main.tile[wx + k, wy + l].WallType > 0;
				if (ok) return true;
			}
			return false;
		}

		static string RoomFailure(TownNPCRoomCheckFailureReason r) => r switch
		{
			TownNPCRoomCheckFailureReason.RoomIsTooBig => "太大(超过 750 格)",
			TownNPCRoomCheckFailureReason.RoomIsTooSmall => "太小(不到 60 格)",
			TownNPCRoomCheckFailureReason.HoleInWallIsTooBig => "没封住:四周没用方块/门/平台围严,或者里面有一片没铺背景墙",
			TownNPCRoomCheckFailureReason.TooCloseToWorldEdge => "离世界边缘太近",
			_ => r.ToString(),
		};

		// 原版眼里这份设计有几间房:从每个"有背景墙、没被实心块占着"的格出发让原版查一遍,查过的格不再查
		static List<object> Rooms(Plan plan, int ox, int oy)
		{
			var rooms = new List<object>();
			var seen = new HashSet<(int, int)>();
			var failed = new HashSet<TownNPCRoomCheckFailureReason>();
			bool Has(int[] ids) { foreach (int id in ids) if (WorldGen.houseTile[id]) return true; return false; }
			for (int y = 0; y < plan.H; y++)
				for (int x = 0; x < plan.W; x++)
				{
					int wx = ox + x, wy = oy + y;
					var t = Main.tile[wx, wy];
					if (t.WallType == 0 || (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) || !seen.Add((wx, wy))) continue;
					bool shape = WorldGen.StartRoomCheck(wx, wy);
					int n = Math.Min(WorldGen.numRoomTiles, WorldGen.roomX.Length);
					for (int i = 0; i < n; i++) seen.Add((WorldGen.roomX[i], WorldGen.roomY[i]));
					if (!shape)
					{
						// 同一种不成房间的原因只报一处,免得一片敞开的墙刷一屏
						if (failed.Add(WorldGen.roomCheckFailureReason))
							rooms.Add(new { at = new[] { x, y }, ok = false, why = RoomFailure(WorldGen.roomCheckFailureReason) });
						continue;
					}
					var missing = new List<string>();
					if (!Has(TileID.Sets.RoomNeeds.CountsAsDoor)) missing.Add("门(或者能进出的平台)");
					if (!Has(TileID.Sets.RoomNeeds.CountsAsTable)) missing.Add("桌子类");
					if (!Has(TileID.Sets.RoomNeeds.CountsAsChair)) missing.Add("椅子类");
					if (!Has(TileID.Sets.RoomNeeds.CountsAsTorch)) missing.Add("光源");
					rooms.Add(new
					{
						at = new[] { x, y },
						bounds = new[] { WorldGen.roomX1 - ox, WorldGen.roomY1 - oy, WorldGen.roomX2 - ox, WorldGen.roomY2 - oy },
						tiles = n,
						ok = missing.Count == 0,
						missing = missing.Count > 0 ? missing : null,
					});
				}
			return rooms;
		}

		// ---------- /design_preview ----------

		const int MaxMargin = 6;

		// 读设计稿(文件里的,或者请求里带的)、解析、把家具占几格查出来。出错就返回要回给调用方的应答
		static (int, string)? LoadPlan(JsonElement p, out Plan plan, out Dictionary<int, int> have)
		{
			plan = null; have = null;
			JsonElement d;
			string file = S(p, "file", "").Trim();
			if (file != "")
			{
				string full = Path.IsPathRooted(file) ? file : Path.Combine(DesignDir(), file);
				if (!File.Exists(full)) return Fail($"no_file: 找不到 {full}");
				try { d = JsonDocument.Parse(File.ReadAllText(full)).RootElement; }
				catch (JsonException e) { return Fail($"bad_json: {full} 不是合法的 JSON:{e.Message}"); }
			}
			else if (p.TryGetProperty("design", out var inner) && inner.ValueKind == JsonValueKind.Object) d = inner;
			else d = p;
			string bad = ParsePlan(d, out plan);
			if (bad != null) return Fail(bad);
			var parsed = plan;
			if (!HttpServerSystem.OnMain(() => { ResolveThings(parsed); return PaletteHttp.InventoryCounts(); }, out have, 5000)) return Fail("game_busy", 503);
			return null;
		}

		// ---------- /design_build:真去盖 ----------
		//   POST /design_build {"file":"…/cabin.json","x":3300}            x = 设计稿左上角放在世界哪一列;y 不给就让设计稿最后一行落在那一段地面上
		//   可选:"y":行  "from":"auto"(默认,人在工地哪半边就从哪边的下角起)|"left"|"right"  "dry":true 只看计划和缺什么料
		//        "seconds":1800  "long_arm":true(默认,和模板盖房一样开 30 格长手臂)  "fx":true(默认,物块从人身上飘出去)
		//        "replace_walls":true(默认:已经铺着别种墙的格砸了换成设计稿的;false = 住房墙不换、只报)
		//   不给 x:不开工,回 need_x 和附近合适的候选位置(sites),挑一个带上它的 x、y 再来。
		//   不给 y:那一列附近已经盖着这份设计稿的大半就是那里(重跑补缺不用记 y);不然最后一行落在地面上。
		//   设计稿不带漆、那格原来带着漆的会用漆铲刮掉(身上没有漆铲就不刮、报出来;前景要留着漆的格后面的墙刮不了)。
		//   结束时施工器拿设计稿和世界逐格对一遍,结果在 status 的 plan.verify 里(diff = 几处不一样,cells = 哪几格)。
		//   家具的 alt(朝向)照设计稿摆;刷了漆的(key 带 @)会刷:身上有喷漆器(放背包里就算)时放下去就是对的颜色,
		//   没有就要带漆刷(方块、家具)和漆滚(墙),最后一格一格补。漆按格数备,家具占几格算几格
		//   进度 /design_build_status,停 /design_build_stop(和 /build_template_status 是同一个施工器,同一时间只能盖一处)
		// 设计稿范围里:要放东西但现在是别的东西的格、屋里(铺了墙不放方块)的格、点名要空着(null)的格会被挖掉;设计稿没管的格(既没方块也没墙)不动。
	// 施工期间人在工地附近时导航不挖方块(只走、飞、钩、搭平台),为了走近垫的平台收工时拆掉(status 的 plan.verify 里还会再查一遍)。
		// 盖 NPC 要住的房子照老规矩先问主播。
		static (int, string) Build(JsonElement p)
		{
			if (LoadPlan(p, out var plan, out _) is { } failed) return failed;
			int? x = Int(p, "x"), y = Int(p, "y");
			var ex = ToExact(plan);
			if (x == null)
			{
				// 没说放哪:放哪是它的决定,不替它选,把附近合适的地方列出来让它挑
				string near = SitesNear(ex, p);
				return (400, "{\"ok\":false,\"error\":\"need_x: 没说放哪。x = 设计稿左上角在世界哪一列(y 不给就让最后一行落在地面上)。附近合适的地方在 sites 里,挑一个把它的 x、y 带上\""
					+ ",\"sites\":" + (near ?? "[]") + ",\"how_to_read\":\"" + SiteHelp + "\"}");
			}
			string from = S(p, "from", "auto").Trim().ToLowerInvariant();
			if (from is not ("auto" or "left" or "right")) return Fail("bad_from: auto/left/right");
			bool dry = B(p, "dry", false), arm = B(p, "long_arm", true), fx = B(p, "fx", true), replaceWalls = B(p, "replace_walls", true);
			int seconds = Int(p, "seconds") ?? 0;

			if (!HttpServerSystem.OnMain(() =>
			{
				bool ok = TemplateBuild.StartDesign(ex, x.Value, y, from, dry, seconds, out string why, arm, fx, replaceWalls);
				return (ok, why, status: TemplateBuild.StatusJson(), plan: TemplateBuild.PlanJson);
			}, out var res, 10000)) return Fail("game_busy", 503);
			string warnings = JsonSerializer.Serialize(plan.Warnings, JsonOpt);
			if (!res.ok)
				return (409, "{\"ok\":false,\"error\":" + JsonSerializer.Serialize(res.why, JsonOpt) + ",\"warnings\":" + warnings
					+ ",\"plan\":" + (res.plan.Length > 0 ? res.plan : "null") + "}");
			return (200, "{\"ok\":true,\"accepted\":" + (dry ? "false" : "true") + ",\"note\":\"" + (dry ? "只看计划,没开工" : "开工了,进度看 /design_build_status;结束后 status 的 plan.verify 是和设计稿的差异")
				+ "\",\"warnings\":" + warnings + ",\"status\":" + res.status + "}");
		}

		const string SiteHelp = "x、y 是设计稿左上角,直接带去 /design_build 或 /design_preview。clear 要清掉几格,uneven 地面高低差几格,gaps 最后一行下面悬空几列,"
			+ "trees 压到几棵树,liquid 几格水,built 压到几格别人盖的东西(大于 0 别选),protected 在保护区里,dist 离你几列。已经按合适程度排好";

		// 人(或 near_x / near_y)左右各 radius 列里,这份设计稿放哪合适。主线程上算,回 JSON 数组;人不在世界里回 null
		static string SitesNear(TemplateBuild.ExactPlan ex, JsonElement p)
		{
			int radius = Math.Clamp(Int(p, "radius") ?? 60, ex.W, 300), max = Math.Clamp(Int(p, "limit") ?? 5, 1, 12);
			int? nx = Int(p, "near_x"), ny = Int(p, "near_y");
			HttpServerSystem.OnMain(() =>
			{
				var pl = Main.LocalPlayer;
				if (pl == null || !pl.active) return null;
				int cx = nx ?? (int)(pl.Center.X / 16f), cy = ny ?? (int)((pl.position.Y + pl.height) / 16f) - 1;
				return "[" + string.Join(",", TemplateBuild.DesignSites(ex, cx, cy, radius, max).Select(TemplateBuild.SiteJson)) + "]";
			}, out string sites, 8000);
			return sites;
		}

		// ---------- /design_site:这份设计稿放哪合适 ----------
		//   POST /design_site {"file":"…/cabin.json"}     可选 "radius":60(人左右各找多少列)"near_x" "near_y"(不以人为中心)"limit":5
		// 只看落在地面上的放法(最后一行落在那一段地面上)。挂在半空的自己给 x、y
		static (int, string) Site(JsonElement p)
		{
			if (LoadPlan(p, out var plan, out _) is { } failed) return failed;
			string sites = SitesNear(ToExact(plan), p);
			if (sites == null) return Fail("not_in_world", 503);
			return (200, "{\"ok\":true,\"size\":[" + plan.W + "," + plan.H + "],\"sites\":" + sites + ",\"how_to_read\":\"" + SiteHelp
				+ "\",\"next\":\"想看摆上去的样子:/design_preview 带上 x、y(实地预览,不落地)\"}");
		}

		// ---------- /nav_scaffold:导航自己垫的方块和平台 ----------
		//   POST /nav_scaffold {}                 导航走不通时垫的柱子、小桥里还立着的(只记这一局的;绳子不算)
		//   POST /nav_scaffold {"clean":true}     一格一格拆掉并捡回来(进度再发 {} 看 clean.left);{"stop":true} 停
		//   POST /nav_scaffold {"forget":true}    不拆,只销账(想留着当路)
		//   都可以带 "x0","y0","x1","y1" 只管这一块
		// 设计稿施工收工时会自己拆工地附近的和施工期间垫的;这个接口管别的时候(做完行走测试、赶完路)垫的
		// (11-26 树屋群:关掉翅膀做行走测试,导航合了 102 块木平台在桥下搭柱子和小桥,留下 27 块,只能拿 /tile_dump 一格一格找)
		static (int, string) Scaffold(JsonElement p)
		{
			Rectangle? area = null;
			int? x0 = Int(p, "x0"), y0 = Int(p, "y0"), x1 = Int(p, "x1"), y1 = Int(p, "y1");
			if (x0 != null || y0 != null || x1 != null || y1 != null)
			{
				if (x0 == null || y0 == null || x1 == null || y1 == null || x1 < x0 || y1 < y0) return Fail("bad_area: x0,y0,x1,y1 要四个都给,左上到右下");
				area = new Rectangle(x0.Value, y0.Value, x1.Value - x0.Value + 1, y1.Value - y0.Value + 1);
			}
			bool clean = B(p, "clean", false), stop = B(p, "stop", false), forget = B(p, "forget", false);
			if (!HttpServerSystem.OnMain(() =>
			{
				string why = "";
				int forgot = -1;
				if (stop) global::AiTerra.Nav.Game.NavScaffold.StopClean();
				else if (forget) forgot = global::AiTerra.Nav.Game.NavScaffold.Forget(area);
				else if (clean && !global::AiTerra.Nav.Game.NavScaffold.StartClean(area, out why)) return (ok: false, why, forgot, json: "");
				return (ok: true, why, forgot, json: global::AiTerra.Nav.Game.NavScaffold.StatusJson(area));
			}, out var res, 5000)) return Fail("game_busy", 503);
			if (!res.ok) return Fail(res.why, 409);
			return (200, res.forgot >= 0 ? res.json[..^1] + ",\"forgot\":" + res.forgot + "}" : res.json);
		}

		// ---------- /design_verify:世界里那一块和设计稿对一遍 ----------
		//   POST /design_verify {"file":"…/cabin.json","x":3300}     y 不给:那一列附近已经盖着它就是那里;"picture":false 不拍图
		// 回哪几格不一样(方块、形状、漆、墙、屋里多出来的方块、点名要空着却有东西的格、家具没摆上/朝向/漆、
		// 工地四周 30 格内导航垫了没拆的方块),并拍一张把不一样的格用红框圈出来的图。
		// 盖完以后施工器自己会对一遍(/design_build_status 的 plan.verify),这个接口是任何时候都能再对、并且带图
		static (int, string) Verify(JsonElement p)
		{
			if (LoadPlan(p, out var plan, out _) is { } failed) return failed;
			int? x = Int(p, "x"), y = Int(p, "y");
			if (x == null) return Fail("need_x: 给 x = 设计稿左上角在世界哪一列(盖的时候用的那个)");
			var ex = ToExact(plan);
			if (!HttpServerSystem.OnMain(() =>
			{
				if (!TemplateBuild.DesignOrigin(ex, x.Value, y, out int oy, out string why)) return (ok: false, why, oy: 0, diff: (List<TemplateBuild.DiffCell>)null);
				return (ok: true, why: "", oy, diff: TemplateBuild.DesignDiff(ex, x.Value, oy));
			}, out var res, 8000)) return Fail("game_busy", 503);
			if (!res.ok) return Fail(res.why);

			string file = null, pictureError = null;
			if (B(p, "picture", true))
			{
				const int pad = 3;
				var job = RenderHttp.RenderArea(new Rectangle(x.Value - pad, res.oy - pad, plan.W + 2 * pad, plan.H + 2 * pad), out pictureError);
				if (job != null)
				{
					int px = Math.Max(job.Area.Width, job.Area.Height) * 32 + 58 <= 1560 ? 32 : 16;
					var png = RenderHttp.Compose(job, px / 16, "ticks", 0x1e, 0x22, 0x2b, out int iw, out int ih, out int ml, out int mt, out _);
					Outline(png, iw, ih, px, ml, mt, job.Area.X, job.Area.Y, res.diff.Select(d => (d.X, d.Y)).Distinct());
					string name = Path.GetFileNameWithoutExtension(Path.GetFileName(S(p, "name", "") ?? "").Trim());
					if (string.IsNullOrEmpty(name)) name = $"verify_{DateTime.Now:MMdd_HHmmss_fff}";
					file = Path.Combine(RenderDir(), name + ".png");
					Directory.CreateDirectory(RenderDir());
					using var fs = File.Create(file);
					PlatformUtilities.SavePng(fs, iw, ih, iw, ih, png);
				}
			}
			const int maxCells = 40;
			return Ok(new
			{
				ok = true,
				same = res.diff.Count == 0,
				top_left = new[] { x.Value, res.oy },
				diff = res.diff.Count,
				cells = res.diff.Take(maxCells).Select(d => d.Text),
				more = res.diff.Count > maxCells ? res.diff.Count - maxCells : (int?)null,
				file,
				picture_error = pictureError,
				warnings = plan.Warnings.Count > 0 ? plan.Warnings : null,
				note = res.diff.Count == 0 ? "和设计稿一样" : "图上红框圈的就是不一样的格。用同样的参数再 /design_build 一次会补它们(刮不了的旧漆、挡着的东西除外)",
			});
		}

		// 把这些格在图上用红框圈出来(rgba 是 Compose 出来的整张图)
		static void Outline(byte[] rgba, int iw, int ih, int px, int ml, int mt, int areaX, int areaY, IEnumerable<(int x, int y)> cells)
		{
			int thick = Math.Max(2, px / 12);
			void Dot(int x, int y)
			{
				if (x < 0 || y < 0 || x >= iw || y >= ih) return;
				int i = (y * iw + x) * 4;
				rgba[i] = 255; rgba[i + 1] = 40; rgba[i + 2] = 40; rgba[i + 3] = 255;
			}
			foreach (var (wx, wy) in cells)
			{
				int x0 = ml + (wx - areaX) * px, y0 = mt + (wy - areaY) * px;
				for (int k = 0; k < px; k++)
					for (int t = 0; t < thick; t++)
					{
						Dot(x0 + k, y0 + t); Dot(x0 + k, y0 + px - 1 - t);
						Dot(x0 + t, y0 + k); Dot(x0 + px - 1 - t, y0 + k);
					}
			}
		}

		static TemplateBuild.ExactPlan ToExact(Plan plan)
		{
			var ex = new TemplateBuild.ExactPlan
			{
				Name = plan.Name, W = plan.W, H = plan.H,
				Tile = new int[plan.W, plan.H], Styled = new bool[plan.W, plan.H], Style = new int[plan.W, plan.H],
				Shape = new byte[plan.W, plan.H], Wall = new int[plan.W, plan.H],
				TilePaint = new byte[plan.W, plan.H], WallPaint = new byte[plan.W, plan.H],
				Empty = (bool[,])plan.Empty.Clone(), NoWall = (bool[,])plan.NoWall.Clone(),
			};
			for (int cx = 0; cx < plan.W; cx++)
				for (int cy = 0; cy < plan.H; cy++)
				{
					var e = plan.Tile[cx, cy];
					ex.Tile[cx, cy] = e?.Id ?? -1;
					if (e != null)
					{
						ex.Styled[cx, cy] = e.Kind != "block"; ex.Style[cx, cy] = e.Style; ex.Shape[cx, cy] = plan.Shape[cx, cy];
						ex.TilePaint[cx, cy] = (byte)e.Paint;
					}
					var wall = plan.Wall[cx, cy];
					ex.Wall[cx, cy] = wall?.Id ?? 0;
					ex.WallPaint[cx, cy] = (byte)(wall?.Paint ?? 0);
				}
			foreach (var t in plan.Things.Where(t => !t.Dropped))
				ex.Things.Add(new TemplateBuild.ExactThing
				{
					Tile = t.E.Id, Style = t.E.Style, Alt = t.Alt, Paint = t.E.Paint, X = t.X, Y = t.Y, W = t.S.W, H = t.S.H, OX = t.S.OX, OY = t.S.OY,
					FX = t.S.Fx[0, 0], FY = t.S.Fy[0, 0], Key = t.Raw,
				});
			return ex;
		}

		static (int, string) Preview(JsonElement p)
		{
			string light = S(p, "light", "full").Trim().ToLowerInvariant();
			if (light is not ("full" or "real")) return Fail("bad_light: full 或 real");
			string time = S(p, "time", "day").Trim().ToLowerInvariant();
			if (time is not ("day" or "night" or "dawn" or "dusk")) return Fail("bad_time: day/night/dawn/dusk");
			string grid = S(p, "grid", "ticks").Trim().ToLowerInvariant();
			if (grid is not ("ticks" or "lines" or "cells" or "none")) return Fail("bad_grid: ticks/lines/cells/none");
			// 给了 x 就是实地预览:摆在世界里那个位置拍(看得到和周围的地形、旁边的房子搭不搭),拍完原样放回,世界不留东西
			int? siteX = Int(p, "x"), siteY = Int(p, "y");
			bool onSite = siteX != null;
			bool background = B(p, "background", onSite);
			int margin = Math.Clamp(Int(p, "margin") ?? (onSite ? MaxMargin : 2), 0, MaxMargin);

			if (LoadPlan(p, out var plan, out var have) is { } failed) return failed;

			// 落在哪一行,和真盖的时候是同一个算法
			int siteOy = 0;
			if (onSite)
			{
				var ex = ToExact(plan);
				if (!HttpServerSystem.OnMain(() => TemplateBuild.DesignOrigin(ex, siteX.Value, siteY, out int oy, out string why) ? (ok: true, oy, why) : (ok: false, oy: 0, why),
					out var o, 5000)) return Fail("game_busy", 503);
				if (!o.ok) return Fail(o.why);
				siteOy = o.oy;
			}
			int cleared = 0;

			int cw = plan.W + 2 * margin, ch = plan.H + 2 * margin, px;
			string pxRaw = S(p, "px", "auto").Trim().ToLowerInvariant();
			if (pxRaw == "auto") px = Math.Max(cw, ch) * 48 + 58 <= 1560 ? 48 : Math.Max(cw, ch) * 32 + 58 <= 1560 ? 32 : 16;
			else if (!int.TryParse(pxRaw, out px) || px is not (16 or 32 or 48)) return Fail("bad_px: auto 或 16/32/48");

			// 摆、查、拍
			var unsupported = new List<string>();
			List<object> rooms = null;
			var names = PaletteHttp.Load()?.Entries.ToDictionary(e => e.Key);
			string NameOf(Entry e) => names != null && names.TryGetValue(PaletteHttp.KeyOf(e.Kind, e.Id, e.Style), out var k) ? k.Name : null;
			var job = RenderHttp.RunScratch(cw, ch, area =>
			{
				int ox = area.X + margin, oy = area.Y + margin;
				if (onSite) cleared = ClearForDesign(plan, ox, oy, area);
				Stamp(plan, ox, oy);
				foreach (var th in plan.Things)
				{
					if (th.Dropped || Anchored(th, ox + th.X, oy + th.Y)) continue;
					string need = th.S.Floor && th.S.Ceiling ? "上下都要顶着方块" : th.S.Floor ? "下面要有方块、平台或桌面托着" : th.S.Ceiling ? "上面要有方块可挂"
						: th.S.BackWall ? "后面要有背景墙" : "要挨着方块或背景墙";
					unsupported.Add($"{th.Raw} {NameOf(th.E)} 在 ({th.X},{th.Y}) 占 {th.S.W}×{th.S.H}:{need}");
				}
				rooms = Rooms(plan, ox, oy);
			}, out string err, j =>
			{
				j.Full = light == "full"; j.Time = time; j.Background = background;
				if (onSite) j.At = new Point(siteX.Value - margin, siteOy - margin);   // 标尺就是世界格坐标
				else { j.LabelX = -margin; j.LabelY = -margin; }
				j.SelfCheck = B(p, "selfcheck", false);
			});
			if (job == null) return Fail(err, 503);

			var png = RenderHttp.Compose(job, px / 16, grid, 0x40, 0x44, 0x4f, out int iw, out int ih, out int ml, out int mt, out int step);
			string name = Path.GetFileNameWithoutExtension(Path.GetFileName(S(p, "name", "") ?? "").Trim());
			if (string.IsNullOrEmpty(name)) name = $"design_{DateTime.Now:MMdd_HHmmss_fff}";
			string outFile = Path.Combine(RenderDir(), name + ".png");
			Directory.CreateDirectory(RenderDir());
			using (var fs = File.Create(outFile)) PlatformUtilities.SavePng(fs, iw, ih, iw, ih, png);

			// 材料
			var need = new Dictionary<string, (Entry e, int n)>();
			var paintNeed = new SortedDictionary<int, int>();
			// cells:这件东西占几格——原版刷一下只刷一格,家具要按格数备漆
			void Count(Entry e, int cells = 1)
			{
				string k = PaletteHttp.KeyOf(e.Kind, e.Id, e.Style);
				need[k] = (e, need.GetValueOrDefault(k).n + 1);
				if (e.Paint > 0) paintNeed[e.Paint] = paintNeed.GetValueOrDefault(e.Paint) + cells;
			}
			int tileCount = 0, wallCount = 0, keepClear = 0;
			for (int x = 0; x < plan.W; x++)
				for (int y = 0; y < plan.H; y++)
				{
					if (plan.Tile[x, y] != null) { tileCount++; Count(plan.Tile[x, y]); }
					if (plan.Wall[x, y] != null) { wallCount++; Count(plan.Wall[x, y]); }
					if (plan.Empty[x, y] || plan.NoWall[x, y]) keepClear++;
				}
			var placed = plan.Things.Where(t => !t.Dropped).ToList();
			foreach (var t in placed) Count(t.E, t.S.W * t.S.H);
			var index = PaletteHttp.Load();
			var paintInfo = index?.Paints.ToDictionary(x => x.Id);

			// 左右对称了多少(只看至少一边有东西的格)
			int pairs = 0, same = 0;
			var uneven = new List<int[]>();
			for (int y = 0; y < plan.H; y++)
				for (int x = 0; x < plan.W / 2; x++)
				{
					int m = plan.W - 1 - x;
					if (plan.Tile[x, y] == null && plan.Tile[m, y] == null && plan.Wall[x, y] == null && plan.Wall[m, y] == null) continue;
					pairs++;
					if (plan.Tile[x, y]?.Key == plan.Tile[m, y]?.Key && plan.Wall[x, y]?.Key == plan.Wall[m, y]?.Key && plan.Shape[m, y] == MirrorShape(plan.Shape[x, y])) same++;
					else if (uneven.Count < 12) uneven.Add(new[] { x, y });
				}
			double match = pairs == 0 ? 0 : Math.Round((double)same / pairs, 3);

			return Ok(new
			{
				ok = true,
				file = outFile,
				image = new { w = iw, h = ih },
				px_per_tile = px,
				design = new { w = plan.W, h = plan.H, tiles = tileCount, walls = wallCount, objects = placed.Count, keep_clear = keepClear > 0 ? keepClear : (int?)null },
				origin_px = new[] { ml + margin * px, mt + margin * px },   // 设计稿 (0,0) 那格的左上角在图上的像素
				// 实地预览:设计稿左上角落在世界哪一格(真盖时把这个 x、y 带上就是图上这个位置)、真盖时要先清掉几格
				site = onSite ? new { top_left = new[] { siteX.Value, siteOy }, clear = cleared } : null,
				light, time = light == "real" || background ? time : null,
				warnings = plan.Warnings.Count > 0 ? plan.Warnings : null,
				resolved = plan.Resolved.Count > 0 ? plan.Resolved : null,   // 用名字写的素材各认成了什么
				unsupported = unsupported.Count > 0 ? unsupported : null,
				rooms,
				// 差一点就对称(≥八成)才列不对称的格,多半是手误;本来就不对称的设计只给个数
				symmetry = pairs == 0 ? null : new { match, uneven = match >= 0.8 && match < 1 ? uneven : null },
				materials = need.Values.OrderByDescending(v => v.n).Select(v =>
				{
					Entry k = null; names?.TryGetValue(PaletteHttp.KeyOf(v.e.Kind, v.e.Id, v.e.Style), out k);
					int got = k?.Items.Sum(i => have.GetValueOrDefault(i)) ?? 0;
					return new { key = PaletteHttp.KeyOf(v.e.Kind, v.e.Id, v.e.Style), name = k?.Name, need = v.n, have = got, item = k?.Items.FirstOrDefault() };
				}),
				paints = paintNeed.Count == 0 ? null : paintNeed.Select(kv =>
				{
					PaletteHttp.PaintInfo info = null; paintInfo?.TryGetValue(kv.Key, out info);
					return new { id = kv.Key, name = info?.Name, need = kv.Value, have = info != null ? have.GetValueOrDefault(info.Item) : 0 };
				}),
				spawned = job.Spawned,   // 摆设计稿时世界里多出来的掉落物/弹幕,该是 0
				selfcheck = job.SelfCheck ? new { screen_light_before = job.LightBefore, screen_light_after = job.LightAfter } : null,
				how_to_read = grid == "none"
					? $"每格 {px} 像素,设计稿 (0,0) 在像素 ({margin * px},{margin * px})"
					: onSite
						? $"这是摆在实地的样子(没有真放,世界没动)。标尺是世界格坐标,设计稿左上角在 ({siteX},{siteOy});四周 {margin} 格是原来的环境。满意就 /design_build 带上 x={siteX}、y={siteOy}"
						: $"标尺上的数字就是设计稿的 x(列)和 y(行),和字符画对得上;每 {step} 格标一个,数字标的是黄条压着的那一格。四周 {margin} 格是留的空",
				note = index == null ? "还没生成图鉴(/palette_build),材料和家具的名字查不到" : null,
			});
		}
	}
}
