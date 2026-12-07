using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【原版刷怪框】(11-23 主播:"希望能根据生成范围,来界定我们要定的 hunter 范围",wiki NPC 生成)。
	// 照原版 NPC.GetSpawnArea(1.4.5.8 反编译 NPC.cs:932;tML 1.4.4 同一套公式):
	//   生成框 = 人周围 ±sWidth/16×0.7 列、±sHeight/16×0.7 行;安全区 = ±×0.52;怪只刷在生成框里、安全区外
	//   (随机挑一格空气,往下落到第一块实心地面,落到框底以下就作废)。拿着狙击步枪(1254)/双筒望远镜(1299)或戴瞄准镜时两框都往外扩。
	//   1.4.5.8 sWidth/sHeight 写死 1920×1200 → 生成 ±84×±52、安全 ±62×±39;tML 1.4.4 是 NPC.sWidth/sHeight 字段,运行时读
	public static class HuntRange
	{
		public static void Of(Player p, out int rx, out int ry, out int sx, out int sy)
		{
			int w = NPC.sWidth / 16, h = NPC.sHeight / 16;
			rx = (int)(w * 0.7); ry = (int)(h * 0.7);
			sx = (int)(w * 0.52); sy = (int)(h * 0.52);
			if (p == null) return;
			int held = p.inventory[p.selectedItem].type;
			if (held == Terraria.ID.ItemID.SniperRifle || held == Terraria.ID.ItemID.Binoculars || p.scope)
			{
				float k = held == Terraria.ID.ItemID.SniperRifle && p.scope ? 1.25f : held == Terraria.ID.ItemID.SniperRifle || held == Terraria.ID.ItemID.Binoculars ? 1.5f : 2f;
				rx += (int)(w * 0.5 / k); ry += (int)(h * 0.5 / k);
				sx += (int)(w * 0.5 / k); sy += (int)(h * 0.5 / k);
			}
		}

		public static string Json(Player p, int margin)
		{
			Of(p, out int rx, out int ry, out int sx, out int sy);
			return $"{{\"spawn\":[{rx},{ry}],\"safe\":[{sx},{sy}],\"hunt\":[{rx + margin},{ry + margin}],\"margin\":{margin},\"screen\":[{NPC.sWidth},{NPC.sHeight}]"
				+ $",\"view_cap\":{(Combat.ViewCapOn ? $"[{Combat.ViewHalfX},{Combat.ViewHalfY}]" : "null")}}}";
		}
	}

	// 【狩猎时寻路失败都留现场】(11-23 主播:"在测试刷怪的过程中来反推出寻路当中遇到的问题。在地下,人物不应该有任何时候
	// 到不了任何地方,只要镐力允许的情况下")。狩猎发的每一趟寻路没到(no_route/Exhausted、budget、map_incomplete、air_unreachable……)
	// 都记一行 AiTerraLogs\<本局>\hunt_navfail.jsonl + 一张地形图 hunt_navfail\<帧>.txt,并按直线挖过去要挖的格判:
	//   bug_suspect = 地下狩猎开着挖,直线上没有镐力不够的、没有禁挖区、没有岩浆、要挖的格不超额度 —— 镐力允许却到不了,交寻路会话
	//   pick_too_weak / guarded / lava / over_cap / water_on_line(直线上有水、没开下水模式:人游得过去,也是寻路该查的)/ oxygen_guard(氧气保护接管着)
	//   no_dig(没开挖)/ boxed_in_no_dig(没开挖、人被关在小空腔里)
	public static class HuntNavLog
	{
		public static int Count, Suspects;
		public static string LastFile = "";
		static readonly List<string> _recent = new();

		public static void Record(Player p, string what, Point goal, string stop, string detail, bool dig, int cap, int dug, int expanded, NPC n)
		{
			try
			{
				int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height - 1f) / 16f);
				int pick = NavRules.BestPickPower();
				// 直线(人脚 → 站位)上身子 2 宽 3 高要挖的格
				int solids = 0, hard = 0, guarded = 0, lava = 0, water = 0, hardNeed = 0;
				string guardWhy = null;
				var guard = dig ? Nav.Game.DigGuard.ForHunt(p, System.Math.Max(System.Math.Abs(goal.X - px), System.Math.Abs(goal.Y - py)) + 10) : null;
				var seen = new HashSet<long>();
				int steps = System.Math.Max(System.Math.Abs(goal.X - px), System.Math.Abs(goal.Y - py));
				for (int i = 0; i <= steps; i++)
				{
					float t = steps == 0 ? 0f : i / (float)steps;
					int lx = (int)System.MathF.Round(px + (goal.X - px) * t), ly = (int)System.MathF.Round(py + (goal.Y - py) * t);
					for (int dx = 0; dx <= 1; dx++)
						for (int dy = 0; dy <= 2; dy++)
						{
							int x = lx + dx, y = ly - dy;
							if (!Predicates.InBounds(x, y) || !seen.Add(((long)x << 32) | (uint)y)) continue;
							var tl = Main.tile[x, y];
							if (tl.LiquidAmount > 0 && tl.LiquidType == Terraria.ID.LiquidID.Lava) lava++;
							else if (tl.LiquidAmount > 0) water++;
							if (!Predicates.IsSolid(x, y)) continue;
							solids++;
							int need = PickNeed.MinPick(x, y);
							if (need > pick) { hard++; hardNeed = System.Math.Max(hardNeed, need); }
							if (guard != null && guard.Why(x, y) is { } why) { guarded++; guardWhy ??= why; }
						}
				}
				bool underground = (p.position.Y + p.height) / 16f > Main.worldSurface;
				// bad_start(起点没有模型认可的站姿,11-23 14:20 实测是人陷在蜘蛛网里)跟直线要挖几格无关,单独归类,也算镐力允许却到不了
				string verdict = stop == "bad_start" ? (detail != null && detail.Contains("Cobweb") ? "bad_start_cobweb" : "bad_start")
					: detail != null && detail.Contains("这一列能站的是") ? "goal_not_standable"
					: !dig ? (expanded is >= 1 and <= 12 ? "boxed_in_no_dig" : "no_dig")
					: OxygenRescue.Active ? "oxygen_guard" : hard > 0 ? "pick_too_weak" : guarded > 0 ? "guarded" : lava > 0 ? "lava" : solids > cap - dug ? "over_cap"
					: water > 0 && !Nav.Game.NavSnapshot.WaterMode ? "water_on_line" : py - goal.Y > 12 ? "climb_no_blocks" : "bug_suspect";
				// 11-27(鱼 8:地牢 13 次 no_dig 没人看出来是"没开挖"):没挖的写清为什么、怎么开
				string noDig = "";
				if (verdict is "no_dig" or "boxed_in_no_dig")
				{
					noDig = HuntMode.NoDigWhy(p);
					if (noDig.Length == 0) noDig = dug >= cap ? $"这只的挖格额度用完了({dug}/{cap},/hunt {{\"dig_cap\":N}} 调大)" : "这一趟按只走现成的路发的(回中心挖/不挖轮流试)";
				}
				Count++;
				ByVerdict[verdict] = ByVerdict.TryGetValue(verdict, out int vn) ? vn + 1 : 1;
				if (verdict == "bug_suspect" || verdict.StartsWith("bad_start")) Suspects++;
				string esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
				string snap = Snapshot(px, py, goal, pick);
				string line = $"{{\"tick\":{Main.GameUpdateCount},\"time\":\"{System.DateTime.Now:HH:mm:ss}\",\"what\":\"{esc(what)}\",\"npc\":\"{esc(n?.TypeName)}\",\"npc_at\":[{(n != null ? (int)(n.Center.X / 16f) : 0)},{(n != null ? (int)(n.Center.Y / 16f) : 0)}]"
					+ $",\"feet\":[{px},{py}],\"goal\":[{goal.X},{goal.Y}],\"stop\":\"{esc(stop)}\",\"detail\":\"{esc(detail)}\",\"expanded\":{expanded}"
					+ $",\"underground\":{(underground ? "true" : "false")},\"dig\":{(dig ? "true" : "false")},\"dig_cap\":{cap},\"dug\":{dug},\"pick\":{pick}"
					+ $",\"line\":{{\"solid\":{solids},\"too_hard\":{hard},\"need\":{hardNeed},\"guarded\":{guarded},\"guard\":\"{esc(guardWhy)}\",\"lava\":{lava},\"water\":{water}}}"
					+ $",\"verdict\":\"{verdict}\",\"no_dig_why\":\"{esc(noDig)}\",\"snap\":\"{esc(snap)}\",\"mp\":{(Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient ? "true" : "false")}}}";
				string dir = LogRoot.Dir;
				if (!string.IsNullOrEmpty(dir)) File.AppendAllText(Path.Combine(dir, "hunt_navfail.jsonl"), line + "\n", new UTF8Encoding(false));
				_recent.Add(line);
				if (_recent.Count > 20) _recent.RemoveAt(0);
				DiagLog.Write($"[hunt-nav] 第 {Count} 次没到:{what} 人({px},{py}) 站位({goal.X},{goal.Y}) {stop} {detail} 展开{expanded} 镐力{pick} 挖{(dig ? $"开 额度{cap} 已挖{dug}" : "关")}"
					+ $" 直线要挖 {solids} 格(镐力不够 {hard} 禁挖 {guarded}{(guardWhy != null ? "/" + guardWhy : "")} 岩浆 {lava} 水 {water}) → {verdict}{(noDig.Length > 0 ? "(" + noDig + ")" : "")}{(snap.Length > 0 ? " 现场 " + snap : "")}");
			}
			catch (System.Exception e) { DiagLog.Write($"[hunt-nav] 记录失败 {e.Message}"); }
		}

		// 起点到站位外扩 8 格的地形(最大 160×100):# 实心 - 平台 + 非实心物件 . 空气 ~ 水 L 岩浆 H 蜂蜜;X = 镐力挖不动;S 人脚 G 站位
		static string Snapshot(int px, int py, Point goal, int pick)
		{
			string dir = LogRoot.Dir;
			if (string.IsNullOrEmpty(dir)) return "";
			int x0 = System.Math.Min(px, goal.X) - 8, x1 = System.Math.Max(px, goal.X) + 9;
			int y0 = System.Math.Min(py, goal.Y) - 10, y1 = System.Math.Max(py, goal.Y) + 6;
			if (x1 - x0 > 160) { int c = (px + goal.X) / 2; x0 = c - 80; x1 = c + 80; }
			if (y1 - y0 > 100) { int c = (py + goal.Y) / 2; y0 = c - 50; y1 = c + 50; }
			var sb = new StringBuilder();
			sb.Append($"x0={x0} y0={y0} 人脚=S({px},{py}) 站位=G({goal.X},{goal.Y}) 镐力={pick}\n");
			for (int y = y0; y <= y1; y++)
			{
				sb.Append((y % 10 == 0 ? y.ToString().PadLeft(5) : "     ") + " ");
				for (int x = x0; x <= x1; x++)
				{
					char ch;
					if (x == px && y == py) ch = 'S';
					else if (x == goal.X && y == goal.Y) ch = 'G';
					else if (!Predicates.InBounds(x, y)) ch = '?';
					else
					{
						var t = Main.tile[x, y];
						if (!t.HasTile || !Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !Predicates.IsSolid(x, y))
							ch = t.HasTile ? '+' : t.LiquidAmount == 0 ? '.' : t.LiquidType == Terraria.ID.LiquidID.Lava ? 'L' : t.LiquidType == Terraria.ID.LiquidID.Honey ? 'H' : '~';
						else if (Predicates.IsPlatform(x, y)) ch = '-';
						else ch = PickNeed.MinPick(x, y) > pick ? 'X' : '#';
					}
					sb.Append(ch);
				}
				sb.Append('\n');
			}
			string sub = Path.Combine(dir, "hunt_navfail");
			Directory.CreateDirectory(sub);
			string f = Path.Combine(sub, $"{Main.GameUpdateCount}.txt");
			File.WriteAllText(f, sb.ToString(), new UTF8Encoding(false));
			LastFile = f;
			return Path.Combine("hunt_navfail", $"{Main.GameUpdateCount}.txt");
		}

		// 11-25 鱼 三/七.2:「换刷怪点失败」看着就是站着发呆,失败 90% 是禁挖区(井)和挖不动。按原因计数,再给一句结论
		public static readonly Dictionary<string, int> ByVerdict = new();
		public static string Hint()
		{
			if (Count == 0) return "";
			string top = null; int n = 0;
			foreach (var kv in ByVerdict) if (kv.Value > n) { top = kv.Key; n = kv.Value; }
			string why = top switch
			{
				"guarded" => "是禁挖区挡的(直通车井/绳井/出生点/晶塔这类保护规则),不是没路:换个离井远的地方刷,或者先走出井",
				"over_cap" => "要挖的格超过每只的额度(dig_cap),怪隔着厚岩层:换地方或调大 dig_cap",
				"pick_too_weak" => "镐力不够,挡路的方块挖不动",
				"lava" => "直线上有岩浆",
				"water_on_line" => "直线上有水,没开下水模式",
				// 11-27:按现在为什么不挖说(没开挖 → 发 {"dig":true};地表事件拦着;在地表)
				"no_dig" or "boxed_in_no_dig" => HuntMode.NoDigWhy(Main.LocalPlayer) is { Length: > 0 } nd ? nd : "没开挖(/hunt {\"dig\":true})",
				_ => ""
			};
			return why.Length == 0 ? "" : $"去不了的 {Count} 次里最多的是 {top}({n} 次):{why}";
		}
		static string VerdictJson()
		{
			var parts = new List<string>();
			foreach (var kv in ByVerdict) parts.Add($"\"{kv.Key}\":{kv.Value}");
			return "{" + string.Join(",", parts) + "}";
		}
		public static string Json() => $"{{\"fails\":{Count},\"bug_suspects\":{Suspects},\"by_verdict\":{VerdictJson()},\"hint\":\"{HttpServerSystem.JsonEscPublic(Hint())}\",\"file\":\"hunt_navfail.jsonl\",\"recent\":[{string.Join(",", _recent.GetRange(System.Math.Max(0, _recent.Count - 5), System.Math.Min(5, _recent.Count)))}]}}";
	}
}
