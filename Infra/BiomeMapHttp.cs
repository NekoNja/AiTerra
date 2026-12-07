using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Terrain;

namespace AiTerra
{
	// 【/biome_map 群系地图】(11-22,Terrain/BiomeMap.cs)。坐标都是格;"biome" 可以写 key / 中文名 / 数组
	//   {"op":"status"}                                   概况(默认)
	//   {"op":"cats"}                                     17 类 + 高度层的 key 和中文名
	//   {"op":"at","x":..,"y":..}                         这里:标注 / 自动 / 当场原版算 / 实测
	//   {"op":"here"}                                     人现在身上的 Zone vs 同一格的标注/自动/原版算
	//   {"op":"find","biome":"jungle","not":["corrupt"],"layer":"surface","x":..,"y":..,"max":3}   离 (x,y)(默认人)最近的几处
	//   {"op":"around","x":..,"y":..,"radius":400}        这里是什么 + 附近各类在哪个方向多远(给 AI 描述环境)
	//   {"op":"auto"}                                     重算自动结果(后台,等它算完)
	//   {"op":"probe","x0":0,"y0":0,"x1":..,"y1":..,"stride":1,"base":true,"budget_ms":10}   实测(单机,挪本地玩家调原版判定);base = 结果当标注底稿
	//   {"op":"probe_status"} / {"op":"probe_stop"}
	//   {"op":"base","source":"probe|auto|none"}          底稿换成实测/自动/清空(主播的修改保留)
	//   {"op":"box","x0":..,"y0":..,"x1":..,"y1":..,"biome":"jungle","remove":false}   框一块:加上/去掉
	//   {"op":"undo"} / {"op":"edits"} / {"op":"clear_edits","confirm":true}
	//   {"op":"compare","truth":"label|probe","top":5}    自动 vs 标准答案:每类命中率、漏/多认最大的几片
	//   {"op":"draw","on":true}                           开关大地图框群系模式(M 里按 N 一样)
	//   {"op":"map_click","x":..,"y":..,"ctrl":false,"alt":false} / {"op":"map_right"}   模拟大地图点击(测试用,坐标直接给格)
	internal static class BiomeMapHttp
	{
		public static bool Handles(string path) => path is "/biome_map";

		static readonly JsonSerializerOptions J = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, J));
		static (int, string) Fail(string why, int status = 400) =>
			(status, JsonSerializer.Serialize(new { ok = false, accepted = false, error = why, reason = why }, J));
		static int? Int(JsonElement obj, string key) => obj.TryGetProperty(key, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;
		static bool Bool(JsonElement obj, string key, bool def = false) =>
			obj.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() is "true" or "1") : def;

		// "jungle" / "丛林" / ["jungle","hallow"] → 位;认不出的写进 bad
		static uint Bits(JsonElement obj, string key, List<string> bad)
		{
			uint b = 0;
			if (!obj.TryGetProperty(key, out var v)) return 0;
			IEnumerable<string> items = v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(e => HttpParams.AsText(e)) : (HttpParams.AsText(v) ?? "").Split(',', '，', '、', '+', ' ');
			foreach (var s in items)
			{
				if (string.IsNullOrWhiteSpace(s)) continue;
				int i = BiomeZone.ParseBit(s);
				if (i < 0) bad.Add(s); else b |= 1u << i;
			}
			return b;
		}

		static object Cell(uint bits) => new { names = BiomeZone.NamesOf(bits), keys = BiomeZone.KeysOf(bits) };

		static object Status()
		{
			var g = BiomeMap.Auto; var l = BiomeMap.Label;
			return new
			{
				ok = true,
				world = Main.worldName, file = BiomeMap.FilePath, load = BiomeMap.LoadNote, step = BiomeMap.Step, port145_biomes = BiomeZone.Port145Biomes, drunk = Main.drunkWorld,
				auto = g == null ? (object)(BiomeMap.AutoBusy ? "计算中" : "没算") : new { at = g.At.ToString("MM-dd HH:mm:ss"), ms = g.Ms, scan = new[] { g.ScanW, g.ScanH }, g.Gw, g.Gh, sync_pct_then = (int)(g.SyncFrac * 100), sync_pct_now = (int)(BiomeMap.SyncFracNow() * 100) },
				labels = l == null ? null : new { known_cells = l.KnownCount, edits = l.Edits, base_note = BiomeMap.BaseNote },
				probe = new { running = BiomeMap.Probing, status = BiomeMap.ProbeStatus, note = BiomeMap.ProbeNote },
				draw = BiomeLabelMap.Active,
			};
		}

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var obj = doc.RootElement;
				if (obj.ValueKind != JsonValueKind.Object) return Fail("bad_request");
				string op = obj.TryGetProperty("op", out var o) ? (HttpParams.AsText(o) ?? "status").Trim().ToLowerInvariant() : "status";
				if (Main.gameMenu) return Fail("not_in_world", 409);
				var bad = new List<string>();
				switch (op)
				{
					case "status": return Ok(Status());
					case "cats":
						return Ok(new { ok = true, label = Enumerable.Range(0, BiomeZone.LabelCount).Select(i => new { key = BiomeZone.Keys[i], name = BiomeZone.Names[i] }),
							other = Enumerable.Range(BiomeZone.LabelCount, BiomeZone.Keys.Length - BiomeZone.LabelCount).Select(i => new { key = BiomeZone.Keys[i], name = BiomeZone.Names[i] }) });
					case "at":
					{
						if (Int(obj, "x") is not int x || Int(obj, "y") is not int y) return Fail("need x,y");
						return Ok(new
						{
							ok = true, x, y, layer = BiomeZone.NamesOf(BiomeZone.Layers(y)),
							best = Cell(BiomeMap.At(x, y)),
							label = BiomeMap.TryLabel(x, y, out uint lb) ? Cell(lb) : null,
							auto = BiomeMap.TryAuto(x, y, out uint ab) ? Cell(ab) : null,
							exact = Cell(BiomeZone.Exact(x, y)),
							probe = BiomeMap.TryProbe(x, y, out uint pb) ? Cell(pb) : null,
						});
					}
					case "here":
					{
						int x = 0, y = 0; uint live = 0, exact = 0;
						var mods = new List<string>();
						int dungeonCount = 0, dungeonWall = 0;
						bool done = HttpServerSystem.OnMain(() =>
						{
							var p = Main.LocalPlayer;
							if (p == null || !p.active) return 409;
							var c = p.Center.ToTileCoordinates(); x = c.X; y = c.Y;
							live = BiomeZone.FromPlayer(p); exact = BiomeZone.Exact(x, y);
							foreach (var mb in Terraria.ModLoader.ModContent.GetContent<Terraria.ModLoader.ModBiome>())
								if (p.InModBiome(mb)) mods.Add(mb.Mod.Name + "/" + mb.Name);
							dungeonCount = Main.SceneMetrics.DungeonTileCount; dungeonWall = Main.tile[x, y].WallType;
							return 200;
						}, out int st, timeoutMs: 2500);
						if (!done) return Fail("game_busy", 503);
						if (st != 200) return Fail("no_player", st);
						BiomeMap.TryAuto(x, y, out uint ab);
						const uint cmp = BiomeZone.LabelMask | BiomeZone.LayerMask;
						return Ok(new
						{
							ok = true, x, y, live = Cell(live), exact = Cell(exact), auto = Cell(ab), mod_biomes = mods, dungeon_tiles = dungeonCount, wall = dungeonWall,
							label = BiomeMap.TryLabel(x, y, out uint lb) ? Cell(lb) : null,
							exact_matches_live = (exact & cmp) == (live & cmp),
							auto_matches_live = (ab & cmp) == (live & cmp),
							diff_exact = Cell((exact ^ live) & cmp),
						});
					}
					case "find":
					{
						uint want = Bits(obj, "biome", bad) | Bits(obj, "layer", bad), none = Bits(obj, "not", bad);
						if (bad.Count > 0) return Fail("unknown_biome: " + string.Join(",", bad));
						if (want == 0) return Fail("need biome");
						var from = Origin(obj);
						var pts = BiomeMap.Find(want, none, from, Math.Clamp(Int(obj, "max") ?? 3, 1, 20), Int(obj, "spread") ?? 80, Int(obj, "max_dist") ?? 100000);
						return Ok(new { ok = true, want = BiomeZone.NamesOf(want), from = new[] { from.X, from.Y },
							found = pts.Select(p => new { x = p.X, y = p.Y, dist = (int)Vector2.Distance(p.ToVector2(), from.ToVector2()), what = BiomeZone.NamesOf(BiomeMap.At(p.X, p.Y)) }) });
					}
					case "around":
					{
						var at = Origin(obj);
						var (here, near) = BiomeMap.Describe(at.X, at.Y, Math.Clamp(Int(obj, "radius") ?? 400, 20, 3000));
						string text = $"这里({at.X},{at.Y})是{here}" + (near.Count > 0 ? ";附近:" + string.Join(",", near.Take(6).Select(n => $"{n.dir}{n.dist}格{n.name}")) : "");
						return Ok(new { ok = true, x = at.X, y = at.Y, here, text, near = near.Select(n => new { n.name, n.key, n.dist, n.dir, x = n.at.X, y = n.at.Y }) });
					}
					case "auto":
					{
						var sw = System.Diagnostics.Stopwatch.StartNew();
						var t = BiomeMap.RefreshAuto();
						t.Wait(60000);
						return Ok(new { ok = true, waited_ms = sw.ElapsedMilliseconds, status = Status() });
					}
					case "probe":
					{
						string r = BiomeMap.StartProbe(Int(obj, "x0") ?? 0, Int(obj, "y0") ?? 0, Int(obj, "x1") ?? Main.maxTilesX - 1, Int(obj, "y1") ?? Main.maxTilesY - 1,
							Int(obj, "stride") ?? 1, Bool(obj, "base", true), obj.TryGetProperty("budget_ms", out var bm) && bm.TryGetDouble(out double d) ? d : 10);
						return Ok(new { ok = !r.StartsWith("实测只"), result = r });
					}
					case "probe_status": return Ok(new { ok = true, running = BiomeMap.Probing, status = BiomeMap.ProbeStatus, note = BiomeMap.ProbeNote });
					case "probe_stop": BiomeMap.StopProbe(); return Ok(new { ok = true, status = BiomeMap.ProbeStatus });
					case "base":
					{
						string src = obj.TryGetProperty("source", out var s) ? HttpParams.AsText(s) : "probe";
						return Ok(new { ok = true, result = BiomeMap.BaseFrom(src), status = Status() });
					}
					case "box":
					{
						if (Int(obj, "x0") is not int x0 || Int(obj, "y0") is not int y0 || Int(obj, "x1") is not int x1 || Int(obj, "y1") is not int y1) return Fail("need x0,y0,x1,y1");
						uint b = Bits(obj, "biome", bad);
						if (bad.Count > 0) return Fail("unknown_biome: " + string.Join(",", bad));
						if ((b & BiomeZone.LabelMask) == 0) return Fail("need biome(17 类之一,高度层不用标)");
						int n = BiomeMap.AddBox(x0, y0, x1, y1, b, Bool(obj, "remove"));
						return Ok(new { ok = true, edits = n, what = (Bool(obj, "remove") ? "去掉 " : "加上 ") + BiomeZone.NamesOf(b & BiomeZone.LabelMask) });
					}
					case "undo":
						return Ok(new { ok = true, result = BiomeLabelMap.RightClick() });
					case "edits":
					{
						var all = BiomeMap.Edits();
						bool onlyUser = Bool(obj, "user_only");
						return Ok(new { ok = true, total = all.Count, ai = all.Count(e => e.Ai), user = all.Count(e => !e.Ai),
							edits = all.Select((e, i) => new { i, e.X0, e.Y0, e.X1, e.Y1, biomes = BiomeZone.KeysOf(e.Bits), remove = e.Remove, ai = e.Ai, t = e.T }).Where(e => !onlyUser || !e.ai) });
					}
					// AI 按实测(或自动)结果先画框:{"op":"ai_boxes","source":"probe","block":4,"min":2,"max":60}(block 个样点 = block×8 格一块)
					case "ai_boxes":
					{
						string src = obj.TryGetProperty("source", out var s) ? HttpParams.AsText(s) : "probe";
						var sw = System.Diagnostics.Stopwatch.StartNew();
						string r = BiomeMap.AiBoxes(src == "auto" ? "auto" : "probe", Int(obj, "block") ?? 2, Int(obj, "min") ?? 2, Int(obj, "max") ?? 120, Bool(obj, "strict", true));
						return Ok(new { ok = true, result = r, ms = sw.ElapsedMilliseconds });
					}
					// 框内加密抽查:{"op":"check_boxes","step":4}
					case "check_boxes":
					{
						var (cats, ms, err) = BiomeMap.CheckBoxes(Math.Clamp(Int(obj, "step") ?? 4, 2, 16));
						if (err != null) return Fail(err, 409);
						int pts = cats.Sum(c => c.Points), badn = cats.Sum(c => c.Bad);
						return Ok(new { ok = true, ms, points = pts, bad = badn,
							cats = cats.Where(c => c.Boxes > 0).Select(c => new { c.Name, c.Boxes, c.Points, c.Bad,
								bad_boxes = c.BadBoxes.Take(8).Select(b => new { i = b[0], x0 = b[1], y0 = b[2], x1 = b[3], y1 = b[4], bad = b[5], points = b[6], first_bad = new[] { b[7], b[8] }, ai = b[9] == 1 }) }) });
					}
					case "delete_box":
					{
						if (Int(obj, "i") is int di) { var d = BiomeMap.DeleteIndex(di); return d == null ? Fail("no_such_box") : Ok(new { ok = true, deleted = new { d.X0, d.Y0, d.X1, d.Y1, biomes = BiomeZone.KeysOf(d.Bits), d.Ai } }); }
						if (Int(obj, "x") is not int x || Int(obj, "y") is not int y) return Fail("need i 或 x,y,biome");
						uint b = Bits(obj, "biome", bad);
						if (b == 0) b = 1u << BiomeLabelMap.Cat;
						var rm = BiomeMap.DeleteBoxAt(x, y, b);
						return rm == null ? Fail("这里没有这一类的框") : Ok(new { ok = true, deleted = new { rm.X0, rm.Y0, rm.X1, rm.Y1, biomes = BiomeZone.KeysOf(rm.Bits), rm.Ai } });
					}
					case "reveal":
					{
						string r = "";
						if (!HttpServerSystem.OnMain(() => { r = BiomeLabelMap.RevealAll(); return 0; }, out _, timeoutMs: 30000)) return Fail("game_busy", 503);
						return Ok(new { ok = true, result = r });
					}
					case "clear_edits":
						if (!Bool(obj, "confirm")) return Fail("这会删掉主播的全部修改,确认要加 \"confirm\":true");
						return Ok(new { ok = true, cleared = BiomeMap.ClearEdits() });
					case "compare":
					{
						string truth = obj.TryGetProperty("truth", out var tv) ? HttpParams.AsText(tv) : "label";
						var (cells, exact, cats, err) = BiomeMap.Compare(truth == "probe" ? "probe" : "label", Math.Clamp(Int(obj, "top") ?? 5, 0, 30));
						if (err != null) return Fail(err, 409);
						static string Pct(int a, int b) => b == 0 ? "-" : $"{a * 100.0 / b:0.0}%";
						return Ok(new
						{
							ok = true, truth, cells, exact_all = Pct(exact, cells),
							cats = cats.Where(c => c.Truth + c.Auto > 0).Select(c => new
							{
								c.Key, c.Name, truth = c.Truth, auto = c.Auto, both = c.Both, miss = c.Miss, extra = c.Extra,
								agree = Pct(c.Cells - c.Miss - c.Extra, c.Cells), recall = Pct(c.Both, c.Truth), precision = Pct(c.Both, c.Auto),
								miss_spans = c.MissSpans, extra_spans = c.ExtraSpans,
							}),
						});
					}
					case "draw":
					{
						// {"op":"draw","on":true,"open_map":true,"biome":"jungle","view":2,"x":..,"y":..,"scale":..} open_map 顺手打开全屏地图(给了 x,y 就移过去)
						bool on = Bool(obj, "on", !BiomeLabelMap.Active), open = Bool(obj, "open_map");
						uint b = Bits(obj, "biome", bad);
						int? view = Int(obj, "view"), cx = Int(obj, "x"), cy = Int(obj, "y");
						float? sc = obj.TryGetProperty("scale", out var sv) && sv.TryGetDouble(out double sd) ? (float)sd : null;
						if (!HttpServerSystem.OnMain(() =>
						{
							BiomeLabelMap.SetActive(on);
							if ((b & BiomeZone.LabelMask) != 0) BiomeLabelMap.Cat = System.Numerics.BitOperations.TrailingZeroCount(b);
							if (view is int v && v >= 0 && v < 5) BiomeLabelMap.View = v;
							if (open && on)
							{
								Main.mapFullscreen = true;
								if (cx is int mx && cy is int my) Main.mapFullscreenPos = new Vector2(mx, my); else Main.resetMapFull = true;
								if (sc is float s) Main.mapFullscreenScale = s;
							}
							if (!on && open) Main.mapFullscreen = false;
							return 0;
						}, out _, timeoutMs: 5000)) return Fail("game_busy", 503);
						return Ok(new { ok = true, draw = BiomeLabelMap.Active, cat = BiomeZone.Names[BiomeLabelMap.Cat], view = BiomeLabelMap.View });
					}
					case "map_click":
					{
						if (Int(obj, "x") is not int x || Int(obj, "y") is not int y) return Fail("need x,y");
						if (obj.TryGetProperty("biome", out _)) { uint b = Bits(obj, "biome", bad); if (b != 0) BiomeLabelMap.Cat = System.Numerics.BitOperations.TrailingZeroCount(b); }
						return Ok(new { ok = true, result = BiomeLabelMap.Click(x, y, Bool(obj, "ctrl"), Bool(obj, "alt"), Bool(obj, "shift")) });
					}
					case "map_right": return Ok(new { ok = true, result = BiomeLabelMap.RightClick() });
					default: return Fail("unknown_op: " + op);
				}
			}
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
			catch (Exception e) { return Fail("error: " + e.Message, 500); }
		}

		// ---------- /find 带 "biome":按群系找地方(主播 11-22:"接入/find即可") ----------
		//   POST /find {"biome":"jungle","layer":"underground","not":"corrupt","limit":3,"cx":..,"cy":..}
		//   biome 可以写 key / 中文 / 数组(都要有);layer = surface 地表 / underground 地下(含洞穴)/ cavern 洞穴 / sky 太空 / underworld 地狱(任一);
		//   回最近几处【能站的点】(x,y = 脚下地面上面那一格,和 /find_biome 一样;floor_y = 地面那格),站在那里原版会判成要的群系。
		//   查表优先用标注(主播改过的框,框里每一点都是),没标的地方用自动(= 原版规则)
		public static bool IsBiomeFind(string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				return doc.RootElement.ValueKind == JsonValueKind.Object && (doc.RootElement.TryGetProperty("biome", out _) || doc.RootElement.TryGetProperty("layer", out _));
			}
			catch (JsonException) { return false; }
		}

		static uint LayerOf(string s)
		{
			switch ((s ?? "").Trim().ToLowerInvariant())
			{
				case "": return 0;
				case "surface": case "overworld": case "地表": case "地面": return (uint)Biome.Surface;
				case "underground": case "地下": case "below": return (uint)(Biome.Dirt | Biome.Rock);
				case "dirt": case "浅层": case "土层": return (uint)Biome.Dirt;
				case "cavern": case "rock": case "洞穴": case "洞穴层": case "岩石层": return (uint)Biome.Rock;
				case "sky": case "space": case "太空": case "天空": return (uint)Biome.Sky;
				case "underworld": case "hell": case "地狱": return (uint)Biome.Underworld;
				default: return uint.MaxValue;
			}
		}

		public static (int Status, string Body) AgentFind(string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var obj = doc.RootElement;
				if (Main.gameMenu) return Fail("no_world", 503);
				var bad = new List<string>();
				uint want = Bits(obj, "biome", bad) & ~BiomeZone.LayerMask, none = Bits(obj, "not", bad);
				uint layer = LayerOf(obj.TryGetProperty("layer", out var lv) ? HttpParams.AsText(lv) : "");
				if (bad.Count > 0) return Fail("unknown_biome: " + string.Join(",", bad) + "(认的:" + string.Join(" ", BiomeZone.Keys.Take(BiomeZone.LabelCount)) + ",中文也认)");
				if (layer == uint.MaxValue) return Fail("unknown_layer(surface/underground/cavern/sky/underworld)");
				if (want == 0 && layer == 0) return Fail("need biome");
				// 11-28 G5(第 12 条):刚进世界自动图还没算完/联机时是在全图没同步完的时候算的 → 这里当场重算一遍再查(HTTP 线程,最多等 20 秒)
				string refreshed = "";
				if (BiomeMap.Auto == null && BiomeMap.Label == null || BiomeMap.AutoStale(out _, out _) && BiomeMap.Auto != null && BiomeMap.Auto.SyncFrac < 0.98)
				{
					var sw0 = System.Diagnostics.Stopwatch.StartNew();
					BiomeMap.RefreshAuto().Wait(20000);
					refreshed = $"群系图刚重算了一遍({sw0.ElapsedMilliseconds}ms)";
				}
				if (BiomeMap.Auto == null && BiomeMap.Label == null) return Fail("群系图还没算好,过一两秒再问", 503);
				Point from = Int(obj, "cx") is int cx && Int(obj, "cy") is int cy ? new Point(cx, cy) : Origin(obj);
				int limit = Math.Clamp(Int(obj, "limit") ?? 3, 1, 10);
				bool Match(uint b) => (b & want) == want && (b & none) == 0 && (layer == 0 || (b & layer) != 0);
				// 候选多拿(相隔 spread 格),能站的优先;能站的不够 limit 个才补上站不住的
				var cells = BiomeMap.FindWhere(Match, from, limit * 10, Int(obj, "spread") ?? 120, Int(obj, "max_dist") ?? 100000);
				// 一个都没有:自动图是旧的(全图同步后还没重算过,或者算了超过 1 分钟、困难模式会蔓延)就重算一次再找
				if (cells.Count == 0 && refreshed.Length == 0 && BiomeMap.Auto is { } ag0 && (ag0.SyncFrac < 0.98 || (DateTime.Now - ag0.At).TotalSeconds > 60))
				{
					var sw1 = System.Diagnostics.Stopwatch.StartNew();
					BiomeMap.RefreshAuto().Wait(20000);
					refreshed = $"一个都没找到,群系图重算了一遍({sw1.ElapsedMilliseconds}ms)再找";
					cells = BiomeMap.FindWhere(Match, from, limit * 10, Int(obj, "spread") ?? 120, Int(obj, "max_dist") ?? 100000);
				}
				double syncNow = BiomeMap.SyncFracNow();
				int dangerR = Math.Clamp(Int(obj, "danger_radius") ?? 40, 5, 150);
				var good = new List<object>(); var poor = new List<object>();
				foreach (var c in cells)
				{
					var st = StandNear(c.X, c.Y, 24, Match);
					var p = st ?? c;
					int dx = p.X - from.X, dy = p.Y - from.Y;
					var item = new
					{
						x = p.X, y = st.HasValue ? p.Y - 1 : p.Y, floor_y = st.HasValue ? p.Y : (int?)null, standable = st.HasValue,
						dist = (int)Math.Round(Math.Sqrt((double)dx * dx + (double)dy * dy)), dir = Dir(dx, dy),
						what = BiomeZone.NamesOf((st.HasValue ? BiomeZone.Exact(p.X, p.Y - 2) : BiomeMap.At(p.X, p.Y)) & ~(uint)Biome.Purity),
						danger = Danger(p.X, p.Y, dangerR),
					};
					(st.HasValue ? good : poor).Add(item);
					if (good.Count >= limit) break;
				}
				var results = good.Concat(poor).Take(limit).ToList();
				string want_s = (want != 0 ? BiomeZone.NamesOf(want) : "") + (layer != 0 ? "(" + BiomeZone.NamesOf(layer, "/") + ")" : "");
				return Ok(new
				{
					ok = true, find = want_s, from = new { x = from.X, y = from.Y }, here = BiomeZone.NamesOf(BiomeMap.At(from.X, from.Y) & ~(uint)Biome.Purity),
					count = results.Count, results,
					note = results.Count == 0
						? (syncNow < 0.98 ? $"已同步的 {(int)(syncNow * 100)}% 地图里没有这样的地方(联机全图同步还没完,远处还是空白;过一会再问或 /map_sync)" : "全图没有这样的地方")
						: "x,y 是能站的那一格(脚下 floor_y 是地面),站在那里原版判成要的群系;standable=false 是附近 24 格找不到落脚点,给的是群系里的点(可能在石头里)",
					map_synced_pct = (int)(syncNow * 100),
					refreshed,
					danger_note = $"每个结果的 danger:目标点 ±{dangerR} 格内现在有几只敌怪(只数已加载的;loaded=false 是离玩家太远、怪还没刷出来,不代表安全),"
						+ "level none/few/many/swarm;many/swarm 别直接导航进去,先回满血、在外围清怪或换一处。\"danger_radius\":N 改范围",
				});
			}
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
			catch (Exception e) { return Fail("error: " + e.Message, 500); }
		}

		// 【目标点附近现在有多少敌怪】(12-01 清单 27:/find 给的 (3662,522) 周围怪群远超预期,导航过去直接进战场)。
		// 只数本机已加载的 NPC(联机时客户端只同步玩家附近的怪;单机也只有玩家附近刷得出怪)—— 离所有玩家都很远的点,0 只不代表安全。
		// 蠕虫只算头;level:none / few(1~3)/ many(4~7)/ swarm(≥8,怪群)。HTTP 线程只读 Main.npc,不改
		const int LoadedCells = 100;   // 离最近的玩家这么多格以内才算"怪是加载着的"
		static object Danger(int x, int y, int r)
		{
			int count = 0, maxDmg = 0; long hp = 0;
			var names = new Dictionary<string, int>();
			string strongest = "";
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || n.townNPC || n.lifeMax <= 5 || n.damage <= 0 && !n.boss) continue;
				if (n.realLife >= 0 && n.realLife != i) continue;
				int nx = (int)(n.Center.X / 16f), ny = (int)(n.Center.Y / 16f);
				if (Math.Abs(nx - x) > r || Math.Abs(ny - y) > r) continue;
				count++; hp += n.life;
				string nm = n.TypeName ?? "?";
				names[nm] = names.TryGetValue(nm, out int k) ? k + 1 : 1;
				if (n.damage > maxDmg) { maxDmg = n.damage; strongest = nm; }
			}
			int nearPlayer = int.MaxValue;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl == null || !pl.active || pl.dead) continue;
				int d = Math.Max(Math.Abs((int)(pl.Center.X / 16f) - x), Math.Abs((int)(pl.Center.Y / 16f) - y));
				if (d < nearPlayer) nearPlayer = d;
			}
			bool loaded = nearPlayer <= LoadedCells;
			string level = count == 0 ? "none" : count <= 3 ? "few" : count <= 7 ? "many" : "swarm";
			var hints = new List<string>();
			if (!loaded) hints.Add($"离最近的玩家 {(nearPlayer == int.MaxValue ? -1 : nearPlayer)} 格,那里的怪还没刷出来/没同步,0 只不代表安全,走近了再看");
			else if (count >= 8) hints.Add($"{r} 格内 {count} 只敌怪,是怪群:别直接导航进去,先在外围清一清或换一处");
			else if (count >= 4) hints.Add($"{r} 格内 {count} 只敌怪,偏多,去之前回满血");
			if (y > Main.UnderworldLayer) hints.Add("地狱:岩浆、火焰小鬼、恶魔");
			else if (y > Main.rockLayer && Main.hardMode) hints.Add("困难模式洞穴层,怪伤害高");
			if (Main.getGoodWorld) hints.Add("For the Worthy 世界:怪伤害、血量都高");
			return new
			{
				radius = r, enemies = count, level, loaded, nearest_player_cells = nearPlayer == int.MaxValue ? -1 : nearPlayer,
				enemy_life_sum = hp, strongest, strongest_damage = maxDmg,
				types = names.OrderByDescending(kv => kv.Value).Take(5).Select(kv => kv.Key + "x" + kv.Value).ToList(),
				hint = string.Join(";", hints),
			};
		}

		static string Dir(int dx, int dy) =>
			Math.Abs(dx) >= Math.Abs(dy) * 2 ? (dx < 0 ? "左" : "右")
			: Math.Abs(dy) >= Math.Abs(dx) * 2 ? (dy < 0 ? "上" : "下")
			: (dy < 0 ? "上" : "下") + (dx < 0 ? "左" : "右");

		// (x, y) 附近 r 格内一个能站的地面格:地面实心(或平台),上面两列三格是空的、没岩浆;人站上去(Center 在地面上 2 格)群系要对
		static Point? StandNear(int x, int y, int r, Func<uint, bool> ok)
		{
			bool Air(int ax, int ay)
			{
				if (ax < 1 || ay < 1 || ax >= Main.maxTilesX - 1 || ay >= Main.maxTilesY - 1) return false;
				var t = Main.tile[ax, ay];
				if (t.LiquidAmount > 0 && t.LiquidType == Terraria.ID.LiquidID.Lava) return false;
				return !t.HasTile || t.IsActuated || !Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType];
			}
			bool Floor(int fx, int fy)
			{
				if (fx < 1 || fy < 1 || fx >= Main.maxTilesX - 1 || fy >= Main.maxTilesY - 1) return false;
				var t = Main.tile[fx, fy];
				return t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]);
			}
			for (int d = 0; d <= r; d++)
				for (int dy = -d; dy <= d; dy++)
					for (int dx = -d; dx <= d; dx++)
					{
						if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != d) continue;
						int fx = x + dx, fy = y + dy;
						if (!Floor(fx, fy) || !Floor(fx + 1, fy) && !Floor(fx - 1, fy)) continue;
						bool clear = true;
						for (int k = 1; k <= 3 && clear; k++) clear = Air(fx, fy - k) && Air(fx + 1, fy - k);
						if (!clear) continue;
						if (!ok(BiomeMap.At(fx, fy - 2)) || !ok(BiomeZone.Exact(fx, fy - 2)) || !ok(BiomeZone.Exact(fx + 1, fy - 2))) continue;   // 查表是最近样点(8 格一个),落脚点再当场按原版算一遍
						return new Point(fx, fy);
					}
			return null;
		}

		// x,y 没给就用人的位置
		static Point Origin(JsonElement obj)
		{
			if (Int(obj, "x") is int x && Int(obj, "y") is int y) return new Point(x, y);
			var p = Main.LocalPlayer;
			return p != null && p.active ? p.Center.ToTileCoordinates() : new Point(Main.spawnTileX, Main.spawnTileY - 2);
		}
	}
}
