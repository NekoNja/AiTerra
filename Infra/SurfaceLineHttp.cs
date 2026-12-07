using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【/surface_line 人工地表线】(11-22,存储和插值在 Nav/Game/ManualSurface.cs)。
	//   {"op":"add","points":[[x,y],...]}        往当前段追加点(行 = 地面那一格);"new_segment":true 先另起一段
	//   {"op":"here"}                            把人脚下那一格追加成一个点(边走边打点);人在空中就往下找第一块实心
	//   {"op":"break"}                           结束当前段,下一个点另起一段(中间不连)
	//   {"op":"undo"}                            撤掉最后一个点
	//   {"op":"erase","x1":..,"x2":..}           擦掉这些列里的点
	//   {"op":"clear"}                           全清
	//   {"op":"list"}                            看现在的线、存档路径
	//   {"op":"row","x":..}                      查某一列的插值行
	//   {"op":"vis","on":true/false}             世界里常亮/不常亮(平时改一次亮一分钟)
	internal static class SurfaceLineHttp
	{
		public static bool Handles(string path) => path is "/surface_line";

		static readonly JsonSerializerOptions J = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, J));
		static (int, string) Fail(string why, int status = 400) =>
			(status, JsonSerializer.Serialize(new { ok = false, accepted = false, error = why, reason = why }, J));

		static int? Int(JsonElement obj, string key) =>
			obj.TryGetProperty(key, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var obj = doc.RootElement;
				if (obj.ValueKind != JsonValueKind.Object) return Fail("bad_request");
				string op = obj.TryGetProperty("op", out var o) ? (HttpParams.AsText(o) ?? "list").Trim().ToLowerInvariant() : "list";
				if (Main.gameMenu) return Fail("not_in_world", 409);
				ManualSurface.EnsureLoaded();
				switch (op)
				{
					case "add":
					{
						var pts = new List<Point>();
						if (obj.TryGetProperty("points", out var arr) && arr.ValueKind == JsonValueKind.Array)
							foreach (var p in arr.EnumerateArray())
							{
								if (!TryPoint(p, out var pt)) return Fail("bad_point: " + p.GetRawText());
								pts.Add(pt);
							}
						else if (Int(obj, "x") is int x && Int(obj, "y") is int y) pts.Add(new Point(x, y));
						if (pts.Count == 0) return Fail("no_points");
						bool fresh = obj.TryGetProperty("new_segment", out var ns) && ns.ValueKind == JsonValueKind.True;
						ManualSurface.Add(pts, fresh);
						return Ok(Summary("added", new { count = pts.Count, new_segment = fresh }));
					}
					case "here":
					{
						Point pt = default; bool grounded = false; int scanned = 0;
						bool done = HttpServerSystem.OnMain(() =>
						{
							var pl = Main.LocalPlayer;
							if (pl == null || !pl.active) return (409, "no_player");
							int x = (int)((pl.position.X + pl.width / 2f) / 16f);
							int y = (int)((pl.position.Y + pl.height) / 16f);   // 脚下那一格
							grounded = pl.velocity.Y == 0f;
							for (int k = 0; k <= 60 && y + k < Main.maxTilesY - 1; k++)
							{
								// 和大地图吸附同一个"地面":平台、活树不算,水面算
								if (ManualSurfaceMap.Footing(x, y + k)) { y += k; scanned = k; break; }
							}
							pt = new Point(x, y);
							return (200, "");
						}, out var res, timeoutMs: 2500);
						if (!done) return Fail("game_busy", 503);
						if (res.Item1 != 200) return Fail(res.Item2, res.Item1);
						bool fresh = obj.TryGetProperty("new_segment", out var ns) && ns.ValueKind == JsonValueKind.True;
						ManualSurface.Add(new[] { pt }, fresh);
						return Ok(Summary("added", new { point = new[] { pt.X, pt.Y }, grounded, scanned_down = scanned, new_segment = fresh }));
					}
					case "break":
						ManualSurface.Break();
						return Ok(Summary("break", null));
					case "undo":
						return ManualSurface.Undo(out var rm) ? Ok(Summary("undo", new { removed = new[] { rm.X, rm.Y } })) : Fail("empty", 409);
					case "erase":
					{
						int? a = Int(obj, "x1") ?? Int(obj, "x"), b = Int(obj, "x2") ?? a;
						if (a == null) return Fail("need x1/x2");
						int n = ManualSurface.Erase(Math.Min(a.Value, b.Value), Math.Max(a.Value, b.Value));
						return Ok(Summary("erase", new { erased = n }));
					}
					case "clear":
						ManualSurface.Clear();
						return Ok(Summary("clear", null));
					case "row":
					{
						if (Int(obj, "x") is not int x) return Fail("need x");
						bool has = ManualSurface.TryRow(x, out int row);
						return Ok(new { ok = true, x, has, row });
					}
					case "vis":
					{
						bool on = !(obj.TryGetProperty("on", out var v) && v.ValueKind == JsonValueKind.False);
						ManualSurfaceSystem.Show = on;
						if (on) ManualSurfaceSystem.Flash();
						return Ok(Summary("vis", new { show = on }));
					}
					case "list":
						return Ok(Summary("list", null));
					// 大地图画线模式:{"op":"draw","on":true,"open_map":true}(open_map 顺手把全屏地图打开、移到人身上)
					case "draw":
					{
						bool on = !(obj.TryGetProperty("on", out var v) && v.ValueKind == JsonValueKind.False);
						bool open = obj.TryGetProperty("open_map", out var om) && om.ValueKind == JsonValueKind.True;
						if (!HttpServerSystem.OnMain(() =>
						{
							ManualSurfaceMap.SetActive(on);
							if (open && on) { Main.mapFullscreen = true; Main.resetMapFull = true; }
							return 0;
						}, out _, timeoutMs: 5000)) return Fail("game_busy", 503);
						return Ok(Summary("draw", new { active = on }));
					}
					// 模拟一次大地图点击(测试用):{"op":"map_click","sx":屏幕x,"sy":屏幕y,"ctrl":..,"shift":..,"alt":..} 或 "right":true 撤销
					case "map_click":
					{
						float sx = Int(obj, "sx") ?? Main.screenWidth / 2, sy = Int(obj, "sy") ?? Main.screenHeight / 2;
						bool B(string k) => obj.TryGetProperty(k, out var b) && b.ValueKind == JsonValueKind.True;
						string what = "";
						Point tile = default;
						if (!HttpServerSystem.OnMain(() =>
						{
							var m = new Microsoft.Xna.Framework.Vector2(sx, sy);   // sx/sy 和 Main.MouseScreen 同一个坐标系(用上一帧地图图层的上下文换算)
							tile = ManualSurfaceMap.ScreenToTile(m.X, m.Y);
							what = B("right") ? ManualSurfaceMap.Undo() : ManualSurfaceMap.Click(m.X, m.Y, B("ctrl"), B("shift"), B("alt"));
							return 0;
						}, out _, timeoutMs: 2500)) return Fail("game_busy", 503);
						return Ok(Summary("map_click", new { what, tile = new[] { tile.X, tile.Y }, map_pos = new[] { Main.mapFullscreenPos.X, Main.mapFullscreenPos.Y }, map_scale = Main.mapFullscreenScale, ctx = ManualSurfaceMap.ContextText, screen = new[] { Main.screenWidth, Main.screenHeight } }));
					}
					// 自动地表 vs 人工线:覆盖多少列、差 diff 行(默认 5)以上的有多少列、差得多的连续区间 [起列,止列,最大差(自动-人工)]
					case "compare":
					{
						int diff = Int(obj, "diff") ?? 5;
						(int covered, int differ, List<int[]> spans) c = default;
						if (!HttpServerSystem.OnMain(() =>
						{
							ManualSurfaceMap.RefreshAuto();
							c = ManualSurfaceMap.Compare(diff);
							return 0;
						}, out _, timeoutMs: 5000)) return Fail("game_busy", 503);
						return Ok(new { ok = true, c.covered, c.differ, diff_rows = diff, spans = c.spans });
					}
					// 自动找地表用哪版:{"op":"rule","v2":false} 切回旧做法对比(走廊和大地图蓝线都跟着变)
					case "rule":
					{
						if (obj.TryGetProperty("v2", out var v2) && v2.ValueKind is JsonValueKind.True or JsonValueKind.False) AutoSurface.UseV2 = v2.GetBoolean();
						HttpServerSystem.OnMain(() => { ManualSurfaceMap.RefreshAuto(); return 0; }, out _, timeoutMs: 10000);
						return Ok(new { ok = true, v2 = AutoSurface.UseV2 });
					}
					// 导出地表一带方块/墙给离线调规则(Nav/Game/ManualSurfaceMap.DumpTiles)
					case "dump":
					{
						string file = "";
						if (!HttpServerSystem.OnMain(() => { file = ManualSurfaceMap.DumpTiles(); return 0; }, out _, timeoutMs: 60000)) return Fail("game_busy", 503);
						return Ok(new { ok = true, file, line = ManualSurface.FilePath });
					}
					case "reveal":
					{
						string note = "";
						if (!HttpServerSystem.OnMain(() => { note = ManualSurfaceMap.RevealSurface(); return 0; }, out _, timeoutMs: 30000)) return Fail("game_busy", 503);
						return Ok(new { ok = true, note });
					}
					default:
						return Fail("unknown op: " + op + "(add/here/break/undo/erase/clear/list/row/vis/draw/map_click/compare)");
				}
			}
			catch (Exception e) { return Fail(e.Message); }
		}

		static bool TryPoint(JsonElement p, out Point pt)
		{
			pt = default;
			if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2
				&& HttpParams.TryInt(p[0], out long x) && HttpParams.TryInt(p[1], out long y)) { pt = new Point((int)x, (int)y); }
			else if (p.ValueKind == JsonValueKind.Object && Int(p, "x") is int ox && Int(p, "y") is int oy) pt = new Point(ox, oy);
			else return false;
			return pt.X >= 0 && pt.Y >= 0 && pt.X < Main.maxTilesX && pt.Y < Main.maxTilesY;
		}

		static Dictionary<string, object> Summary(string op, object detail) => new()
		{
			["ok"] = true,
			["op"] = op,
			["detail"] = detail,
			["segments"] = ManualSurface.Dump(),
			["points"] = ManualSurface.Points,
			["show"] = ManualSurfaceSystem.Show,
			["file"] = ManualSurface.FilePath,
			["load"] = ManualSurface.LoadNote,
		};
	}
}
