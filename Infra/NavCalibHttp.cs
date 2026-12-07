using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Terraria;
using AiTerra.Nav.Game;
using AiTerra.Terrain;

namespace AiTerra
{
	// 【/nav_calib 寻路校准】(11-23,Nav/Game/NavCalib.cs、NavCalibRunner.cs、NavCalibMap.cs;说明 docs/NAV_CALIB_1123.md)。
	// 出题 / 规划 / 实跑:
	//   {"op":"submit","problems":[{"from":[x,y],"to":[x,y],"name":".."}],"plan":true}   出题(点是脚站的那一格,自动吸到附近能站的地方),默认马上规划前后各一次
	//   {"op":"suggest","n":5,"min_dx":300,"max_dx":900,"seed":1,"submit":true}          地下(岩石层~地狱上 60 行)随机挑能站的点配对出题
	//   {"op":"plan","ids":[..]}                  重新规划(不给 ids = 全部),前后各一次,后台算
	//   {"op":"run","ids":[..],"calib":"both","timeout_s":300}   实跑:传送到起点再寻路,记轨迹。calib = both/on/off;"restore":false 跑完不放回地形(默认每趟跑完放回起终点周围的地形)。会传送、会挖,只在测试世界用
	//   {"op":"status"} / {"op":"cancel"}
	//   {"op":"list"}                             题目摘要 + 校准列表;{"op":"get","id":n} 一道题的全部规划/实跑(含路线和轨迹)
	//   {"op":"report","ids":[..]}                前后对比表
	//   {"op":"remove","id":n} / {"op":"clear_problems"}
	// 校准(主播一般在大地图上画,这些给脚本/AI 用):
	//   {"op":"add","kind":"prefer"|"dig","points":[[x,y],..],"width":8,"note":".."}   {"op":"add","kind":"avoid","rect":[x0,y0,x1,y1]}
	//   {"op":"delete","id":n} / {"op":"undo"} / {"op":"clear_calib"} / {"op":"calib"} 只看校准
	//   {"op":"enable","on":false}                走廊不看校准(默认开)
	// 大地图:{"op":"draw","on":true,"open_map":true,"select":id,"scale":2,"tool":"prefer"} / {"op":"reveal"} 点亮整张地图 / {"op":"map_click","sx":..,"sy":..,"ctrl/shift/alt/right":true}
	internal static class NavCalibHttp
	{
		public static bool Handles(string path) => path is "/nav_calib";

		static (int, string) Ok(object o) => (200, NavCalib.Serialize(o));
		static (int, string) Fail(string why, int status = 400) => (status, NavCalib.Serialize(new { ok = false, accepted = false, error = why, reason = why }));

		static int? Int(JsonElement obj, string key) =>
			obj.TryGetProperty(key, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;
		static bool B(JsonElement obj, string key, bool def = false) =>
			obj.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.True || v.ValueKind != JsonValueKind.False && def : def;
		static string S(JsonElement obj, string key, string def = "") =>
			obj.TryGetProperty(key, out var v) ? HttpParams.AsText(v) ?? def : def;

		static bool TryPoint(JsonElement p, out int[] pt)
		{
			pt = null;
			if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2 && HttpParams.TryInt(p[0], out long x) && HttpParams.TryInt(p[1], out long y)) pt = new[] { (int)x, (int)y };
			else if (p.ValueKind == JsonValueKind.Object && Int(p, "x") is int ox && Int(p, "y") is int oy) pt = new[] { ox, oy };
			else return false;
			return pt[0] >= 0 && pt[1] >= 0 && pt[0] < Main.maxTilesX && pt[1] < Main.maxTilesY;
		}

		static List<int> Ids(JsonElement obj)
		{
			var ids = new List<int>();
			if (obj.TryGetProperty("ids", out var a) && a.ValueKind == JsonValueKind.Array)
				foreach (var e in a.EnumerateArray()) if (HttpParams.TryInt(e, out long n)) ids.Add((int)n);
			if (Int(obj, "id") is int one) ids.Add(one);
			if (ids.Count == 0) ids.AddRange(NavCalib.Problems.Select(p => p.Id));
			return ids;
		}

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var obj = doc.RootElement.Clone();
				if (obj.ValueKind != JsonValueKind.Object) return Fail("bad_request");
				string op = S(obj, "op", "list").Trim().ToLowerInvariant();
				if (Main.gameMenu) return Fail("not_in_world", 409);
				(int, string) res = default;
				int timeout = op is "suggest" or "reveal" ? 30000 : 5000;
				if (!HttpServerSystem.OnMain(() => { NavCalib.EnsureLoaded(); res = Do(op, obj); return 0; }, out _, timeoutMs: timeout)) return Fail("game_busy", 503);
				return res;
			}
			catch (Exception e) { return Fail(e.Message); }
		}

		static object ProblemSummary(CalibProblem p)
		{
			object Plan(PlanRec r) => r == null ? null : new { found = r.Found, reason = r.Reason, cost = Math.Round(r.Cost), cells = r.Cells.Length, waypoints = r.Waypoints.Length, dig_cells = r.DigCells, calib_cells = r.CalibCells, widen = r.Widen, ms = Math.Round(r.Ms), kinds = Kinds(r.KindCells), at = r.At };
			object Run(RunRec r) => r == null ? null : new { state = r.State, reason = r.Reason, detail = r.Detail, seconds = r.Seconds, wall_seconds = r.WallSeconds, replans = r.Replans, corridor_replans = r.CorridorReplans, track = r.Track.Count, marks = r.Marks.Select(m => new { m.X, m.Y, m.Type, m.Text }), at = r.At };
			return new { id = p.Id, name = p.Name, from = new[] { p.Fx, p.Fy }, to = new[] { p.Tx, p.Ty }, by = p.By, at = p.At,
				plan_before = Plan(p.LastPlan(false)), plan_after = Plan(p.LastPlan(true)), run_before = Run(p.LastRun(false)), run_after = Run(p.LastRun(true)), plans = p.Plans.Count, runs = p.Runs.Count };
		}

		static Dictionary<string, int> Kinds(int[] k)
		{
			var d = new Dictionary<string, int>();
			for (int i = 0; i < k.Length && i < NavCalib.KindCount; i++) if (k[i] > 0) d[NavCalib.KindNames[i]] = k[i];
			return d;
		}

		static object Calib() => NavCalib.Items.Select(i => new { id = i.Id, kind = i.Kind, name = NavCalib.KindOfItem(i.Kind), points = i.Pts, width = i.Width, note = i.Note, by = i.By, at = i.At });

		static object Status() => new { ok = true, enabled = NavCalib.Enabled, items = NavCalib.Items.Length, problems = NavCalib.Problems.Count, plan_pending = NavCalibRunner.PlanPending, run_pending = NavCalibRunner.RunPending, run = NavCalibRunner.RunStatus, map_active = NavCalibMap.Active, calib_file = NavCalib.CalibFile, problem_file = NavCalib.ProblemFile, load = NavCalib.LoadNote };

		static (int, string) Do(string op, JsonElement obj)
		{
			switch (op)
			{
				case "status":
					return Ok(Status());
				case "list":
					return Ok(new { status = Status(), problems = NavCalib.Problems.Select(ProblemSummary), calib = Calib() });
				case "calib":
					return Ok(new { ok = true, enabled = NavCalib.Enabled, calib = Calib() });
				case "get":
				{
					var p = Int(obj, "id") is int id ? NavCalib.Find(id) : null;
					if (p == null) return Fail("no_problem", 404);
					return Ok(new { ok = true, summary = ProblemSummary(p), problem = p });
				}
				case "submit":
				{
					if (!obj.TryGetProperty("problems", out var arr) || arr.ValueKind != JsonValueKind.Array) return Fail("need problems:[{from:[x,y],to:[x,y]}]");
					bool plan = B(obj, "plan", true);
					var added = new List<object>();
					foreach (var e in arr.EnumerateArray())
					{
						if (!e.TryGetProperty("from", out var f) || !e.TryGetProperty("to", out var t) || !TryPoint(f, out var a) || !TryPoint(t, out var b)) return Fail("bad_problem: " + e.GetRawText());
						bool snapA = NavCalibRunner.SnapStand(a[0], a[1], 30, out var sa), snapB = NavCalibRunner.SnapStand(b[0], b[1], 30, out var sb);
						var p = NavCalib.AddProblem(sa.X, sa.Y, sb.X, sb.Y, S(e, "name"), S(obj, "by", "agent"));
						if (plan) { NavCalibRunner.QueuePlan(p.Id, false); NavCalibRunner.QueuePlan(p.Id, true); }
						added.Add(new { id = p.Id, from = new[] { p.Fx, p.Fy }, to = new[] { p.Tx, p.Ty }, from_snapped = snapA && (sa.X != a[0] || sa.Y != a[1]), to_snapped = snapB && (sb.X != b[0] || sb.Y != b[1]), from_standable = snapA, to_standable = snapB });
					}
					return Ok(new { ok = true, added, planning = plan, note = "poll {\"op\":\"list\"};主播在大地图 M→K 看" });
				}
				case "suggest":
				{
					int n = Math.Clamp(Int(obj, "n") ?? 5, 1, 30);
					int minDx = Int(obj, "min_dx") ?? 300, maxDx = Math.Max(minDx, Int(obj, "max_dx") ?? 900);
					int y0 = Int(obj, "y0") ?? (int)Main.rockLayer + 10, y1 = Int(obj, "y1") ?? Main.maxTilesY - 260;
					var list = NavCalibRunner.Suggest(n, minDx, maxDx, Int(obj, "seed") ?? Environment.TickCount, y0, Math.Max(y0 + 1, y1));
					var outp = new List<object>();
					bool submit = B(obj, "submit", true);
					foreach (var (fx, fy, tx, ty) in list)
					{
						if (submit)
						{
							var p = NavCalib.AddProblem(fx, fy, tx, ty, S(obj, "name", "地下随机"), S(obj, "by", "agent"));
							NavCalibRunner.QueuePlan(p.Id, false); NavCalibRunner.QueuePlan(p.Id, true);
							outp.Add(new { id = p.Id, from = new[] { fx, fy }, to = new[] { tx, ty } });
						}
						else outp.Add(new { from = new[] { fx, fy }, to = new[] { tx, ty } });
					}
					return Ok(new { ok = true, problems = outp, submitted = submit });
				}
				case "plan":
				{
					var ids = Ids(obj);
					foreach (int id in ids) if (NavCalib.Find(id) != null) { NavCalibRunner.QueuePlan(id, false); NavCalibRunner.QueuePlan(id, true); }
					return Ok(new { ok = true, queued = ids, pending = NavCalibRunner.PlanPending });
				}
				case "run":
				{
					var ids = Ids(obj).Where(id => NavCalib.Find(id) != null).ToList();
					string calib = S(obj, "calib", "both").ToLowerInvariant();
					if (calib is not ("both" or "on" or "off")) return Fail("calib = both/on/off");
					if (Int(obj, "timeout_s") is int ts) NavCalibRunner.TimeoutSeconds = Math.Clamp(ts, 20, 1800);
					var pl = Main.LocalPlayer;
					if (pl == null || !pl.active || pl.dead) return Fail("no_player", 409);
					// 实跑要传送、跑完放回地形(只改本机的格子):联机会和服务器对不上,只许单机
					if (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer) return Fail("run_singleplayer_only:联机只能 plan,实跑请在单机测试世界", 409);
					foreach (int id in ids)
					{
						if (calib != "on") NavCalibRunner.QueueRun(id, false, B(obj, "restore", true));
						if (calib != "off") NavCalibRunner.QueueRun(id, true, B(obj, "restore", true));
					}
					return Ok(new { ok = true, queued = ids, calib, restore = B(obj, "restore", true), timeout_s = NavCalibRunner.TimeoutSeconds, pending = NavCalibRunner.RunPending, note = "会传送到起点再寻路;poll {\"op\":\"status\"}" });
				}
				case "cancel":
					NavCalibRunner.Cancel();
					return Ok(Status());
				case "report":
				{
					var rows = Ids(obj).Select(NavCalib.Find).Where(p => p != null).Select(ProblemSummary).ToList();
					return Ok(new { ok = true, rows });
				}
				case "remove":
					return Int(obj, "id") is int rid && NavCalib.RemoveProblem(rid) ? Ok(Status()) : Fail("no_problem", 404);
				case "clear_problems":
					NavCalib.ClearProblems();
					return Ok(Status());
				case "add":
				{
					string kind = S(obj, "kind", "prefer").ToLowerInvariant();
					if (kind is not ("prefer" or "dig" or "avoid")) return Fail("kind = prefer/dig/avoid");
					var pts = new List<int[]>();
					if (kind == "avoid")
					{
						if (!obj.TryGetProperty("rect", out var r) || r.ValueKind != JsonValueKind.Array || r.GetArrayLength() < 4) return Fail("need rect:[x0,y0,x1,y1]");
						int[] v = new int[4];
						for (int i = 0; i < 4; i++) { if (!HttpParams.TryInt(r[i], out long n)) return Fail("bad rect"); v[i] = (int)n; }
						pts.Add(new[] { Math.Min(v[0], v[2]), Math.Min(v[1], v[3]) });
						pts.Add(new[] { Math.Max(v[0], v[2]), Math.Max(v[1], v[3]) });
					}
					else
					{
						if (!obj.TryGetProperty("points", out var arr) || arr.ValueKind != JsonValueKind.Array) return Fail("need points:[[x,y],..]");
						foreach (var e in arr.EnumerateArray()) { if (!TryPoint(e, out var pt)) return Fail("bad_point: " + e.GetRawText()); pts.Add(pt); }
						if (pts.Count == 0) return Fail("no_points");
					}
					var it = NavCalib.Add(kind, pts.ToArray(), Math.Clamp(Int(obj, "width") ?? 0, 0, 40), S(obj, "note"), S(obj, "by", "agent"));
					return Ok(new { ok = true, added = it.Id, calib = Calib() });
				}
				case "avoid_biome":
				{
					// 11-24 鱼文第 9 条/克文第 17 条:大师档沙漠地表(沙球、仙人球一下 168~305)和地下沙漠/丛林打死了六次,tb_nav、tb_mine_item 照样直穿。
					// {"op":"avoid_biome","biome":"desert"|"ugdesert"|"jungle"|...,"min_cells":20}:把群系地图上这种群系的每一片变成一个禁行框
					// (走廊加代价,不是墙:目标就在框里照样进得去)。{"op":"avoid_biome","clear":true} 全部去掉。
					// mine_item 有自己的群系罚分(MineDanger),这个管远路
					const string Tag = "auto_biome:";
					if (B(obj, "clear"))
					{
						int n = 0;
						foreach (var ci in NavCalib.Items.Where(i => i.Kind == "avoid" && (i.Note ?? "").StartsWith(Tag)).ToList()) if (NavCalib.Delete(ci.Id)) n++;
						return Ok(new { ok = true, removed = n, calib = Calib() });
					}
					string key = S(obj, "biome").Trim().ToLowerInvariant();
					int bi = Array.IndexOf(BiomeZone.Keys, key);
					if (bi < 0) bi = Array.IndexOf(BiomeZone.Names, S(obj, "biome").Trim());
					if (bi < 0 || bi >= BiomeZone.LabelCount) return Fail("bad_biome: 用 " + string.Join("/", BiomeZone.Keys.Take(BiomeZone.LabelCount)));
					uint bit = 1u << bi;
					int step = BiomeMap.Step * 2, gw = Main.maxTilesX / step + 1, gh = Main.maxTilesY / step + 1;
					var on = new bool[gw, gh];
					int known = 0;
					for (int gx = 0; gx < gw; gx++)
						for (int gy = 0; gy < gh; gy++)
						{
							int x = Math.Min(gx * step + step / 2, Main.maxTilesX - 1), y = Math.Min(gy * step + step / 2, Main.maxTilesY - 1);
							uint bits;
							if (BiomeMap.TryLabel(x, y, out bits) || BiomeMap.TryAuto(x, y, out bits)) { known++; on[gx, gy] = (bits & bit) != 0; }
						}
					if (known == 0) return Fail("biome_map_not_ready: 群系地图还没算出来,先打开大地图 M→N 或等自动底稿算完", 409);
					int minCells = Math.Max(1, Int(obj, "min_cells") ?? 20);
					var seen = new bool[gw, gh];
					var added = new List<int[]>();
					var stack = new Stack<(int, int)>();
					for (int gx = 0; gx < gw; gx++)
						for (int gy = 0; gy < gh; gy++)
						{
							if (!on[gx, gy] || seen[gx, gy]) continue;
							int x0 = gx, x1 = gx, y0 = gy, y1 = gy, cnt = 0;
							stack.Push((gx, gy)); seen[gx, gy] = true;
							while (stack.Count > 0)
							{
								var (cx, cy) = stack.Pop(); cnt++;
								x0 = Math.Min(x0, cx); x1 = Math.Max(x1, cx); y0 = Math.Min(y0, cy); y1 = Math.Max(y1, cy);
								foreach (var (nx, ny) in new[] { (cx + 1, cy), (cx - 1, cy), (cx, cy + 1), (cx, cy - 1) })
									if (nx >= 0 && ny >= 0 && nx < gw && ny < gh && on[nx, ny] && !seen[nx, ny]) { seen[nx, ny] = true; stack.Push((nx, ny)); }
							}
							if (cnt < minCells) continue;
							int[] rect = { x0 * step, y0 * step, Math.Min(Main.maxTilesX - 1, (x1 + 1) * step - 1), Math.Min(Main.maxTilesY - 1, (y1 + 1) * step - 1) };
							NavCalib.Add("avoid", new[] { new[] { rect[0], rect[1] }, new[] { rect[2], rect[3] } }, 0, Tag + BiomeZone.Names[bi], "agent");
							added.Add(rect);
						}
					return Ok(new { ok = true, biome = BiomeZone.Names[bi], boxes = added, note = "走廊规划经过这些框会加代价(能绕就绕),目标在框里照样进得去;去掉发 {\"op\":\"avoid_biome\",\"clear\":true}" });
				}
				case "delete":
					return Int(obj, "id") is int did && NavCalib.Delete(did) ? Ok(new { ok = true, calib = Calib() }) : Fail("no_item", 404);
				case "undo":
					return NavCalib.Undo() ? Ok(new { ok = true, calib = Calib() }) : Fail("nothing_to_undo", 409);
				case "clear_calib":
					NavCalib.ClearCalib();
					return Ok(new { ok = true, calib = Calib() });
				case "enable":
					NavCalib.Enabled = B(obj, "on", true);
					return Ok(Status());
				case "draw":
				{
					bool on = B(obj, "on", true);
					NavCalibMap.SetActive(on);
					if (on && B(obj, "open_map")) { Main.mapFullscreen = true; Main.resetMapFull = true; }
					if (Int(obj, "select") is int sel && NavCalib.Find(sel) is { } sp)
					{
						// 地图挪到这道题中间(resetMapFull 会把地图拉回人身上,这里不设)
						NavCalibMap.Selected = sel;
						Main.mapFullscreenPos = new Microsoft.Xna.Framework.Vector2((sp.Fx + sp.Tx) / 2f, (sp.Fy + sp.Ty) / 2f);
						Main.resetMapFull = false;
					}
					if (obj.TryGetProperty("scale", out var scv) && scv.TryGetDouble(out double scd)) Main.mapFullscreenScale = (float)Math.Clamp(scd, 0.2, 16);
					string tool = S(obj, "tool");
					if (tool.Length > 0) NavCalibMap.SetTool(tool switch { "prefer" => 1, "dig" => 2, "avoid" => 3, _ => 0 });
					if (Int(obj, "view") is int v) NavCalibMap.View = Math.Clamp(v, 0, 2);
					if (Int(obj, "which") is int w) NavCalibMap.Which = Math.Clamp(w, 0, 2);
					return Ok(new { ok = true, active = NavCalibMap.Active, tool = NavCalibMap.Tool, selected = NavCalibMap.Selected, view = NavCalibMap.View, which = NavCalibMap.Which });
				}
				case "reveal":
					return Ok(new { ok = true, note = global::AiTerra.Terrain.BiomeLabelMap.RevealAll() });
				case "map_click":
				{
					float sx = Int(obj, "sx") ?? Main.screenWidth / 2, sy = Int(obj, "sy") ?? Main.screenHeight / 2;
					var tile = NavCalibMap.ScreenToTile(sx, sy);
					string what = B(obj, "right") ? NavCalibMap.RightClick() : NavCalibMap.Click(sx, sy, B(obj, "ctrl"), B(obj, "shift"), B(obj, "alt"));
					return Ok(new { ok = true, what, tile = new[] { tile.X, tile.Y } });
				}
				default:
					return Fail("unknown op: " + op + "(submit/suggest/plan/run/status/cancel/list/get/report/remove/clear_problems/add/delete/undo/clear_calib/calib/enable/draw/map_click)");
			}
		}
	}
}
