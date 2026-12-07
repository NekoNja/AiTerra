using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 撒旦军队(docs/DD2_PLAN.md 3.8)
	//   /dd2_check   {"site"?, "x"?, "y"?}  只读:原版行人检查、预计门和不能建造区、难度、酒馆老板、钱、背包、最近晶塔
	//   /dd2_start   {"site"?, "x"?, "y"?, "crystals"?:1, "skip_waits"?:true, "max_returns"?:2, "force"?:false, "buy"?:true}
	//   /dd2_status, /dd2_stop, /dd2_skip
	//   /debug_dd2   {"lose":true} 水晶打碎 / {"win":true} 直接赢(联机都由服务器按原版路子做,只给测试,不进手册);不带参数 = 原版静态量和胜负信号
	internal static class Dd2Http
	{
		public static bool Handles(string path) =>
			path is "/dd2_check" or "/dd2_scan" or "/dd2_start" or "/dd2_status" or "/dd2_stop" or "/dd2_skip" or "/debug_dd2";

		static (int Status, string Body) Game(Func<(int Status, string Body)> work) =>
			HttpServerSystem.OnMain(work, out var result, timeoutMs: 3000) ? result : Day2Http.Fail("game_busy", 503);

		static int? Int(JsonElement o, string k) =>
			o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
		static string Str(JsonElement o, string k) =>
			o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
		static bool? Bool(JsonElement o, string k) =>
			o.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;
		static string J(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_request");
				if (path == "/dd2_status") return Game(() => (200, Dd2Defense.StatusJson()));
				if (path == "/dd2_stop") return Game(() => { Dd2Defense.Stop(); return (200, Dd2Defense.StatusJson()); });
				if (path == "/dd2_skip") return Game(() => Dd2Defense.Skip(out string why) ? (200, "{\"accepted\":true}") : Day2Http.Fail("cannot_skip", 409, why));
				string site = Str(o, "site");
				int? x = Int(o, "x"), y = Int(o, "y");
				if (path == "/dd2_check") return Game(() => (200, CheckJson(site, x, y)));
				if (path == "/dd2_scan")
				{
					int? x0 = Int(o, "x0"), x1 = Int(o, "x1"), y0 = Int(o, "y0"), y1 = Int(o, "y1"), step = Int(o, "step");
					return Game(() =>
					{
						Blueprint b = site != null ? Arena.ByName(site) : null;
						int a = x0 ?? (b != null ? b.Left + 3 : (int)(Main.LocalPlayer.Center.X / 16f) - 150);
						int z = x1 ?? (b != null ? b.Right - 3 : (int)(Main.LocalPlayer.Center.X / 16f) + 150);
						int t = y0 ?? (b != null ? b.Bottom - 1 : (int)(Main.LocalPlayer.Center.Y / 16f) - 30);
						int u = y1 ?? (b != null ? b.Bottom + 40 : (int)(Main.LocalPlayer.Center.Y / 16f) + 40);
						if (z - a > 600 || u - t > 200) return Day2Http.Fail("too_large", 400, "x 最多 600 列、y 最多 200 行");
						var spots = Dd2.Scan(a, z, t, u, step ?? 2);
						var sb = new StringBuilder("{\"range\":[" + a + "," + t + "," + z + "," + u + "],\"found\":" + spots.Count + ",\"ok\":" + spots.Count(s => s.Report.Ok) + ",\"spots\":[");
						sb.Append(string.Join(",", spots.Take(20).Select(s => $"{{\"click\":[{s.X},{s.Y}],\"ok\":{(s.Report.Ok ? "true" : "false")},\"left\":{s.Report.Left},\"right\":{s.Report.Right},\"portals\":[[{s.Report.PortalL},{s.Report.PortalLRow}],[{s.Report.PortalR},{s.Report.PortalRRow}]]" + (b != null ? $",\"post\":[{Dd2Defense.PostOf(b, new Point(s.X, s.Y)).X},{Dd2Defense.PostOf(b, new Point(s.X, s.Y)).Y}]" : "") + "}")));
						return (200, sb.Append("]}").ToString());
					});
				}
				if (path == "/dd2_start")
				{
					var opt = new Dd2Defense.Options
					{
						Site = site, X = x, Y = y,
						Crystals = Int(o, "crystals") ?? 1,
						SkipWaits = Bool(o, "skip_waits") ?? true,
						MaxReturns = Math.Clamp(Int(o, "max_returns") ?? 2, 0, 10),
						Force = Bool(o, "force") ?? false,
						Buy = Bool(o, "buy") ?? true,
						Sentry = Bool(o, "sentry") ?? true,
						SentrySide = Int(o, "sentry_side") ?? 0,
						SentryItem = Int(o, "sentry_item") ?? 0,
						FlyerPost = Bool(o, "flyer_post") ?? true,
						HuntMage = Bool(o, "hunt_mage") ?? true,
					};
					return Game(() => Dd2Defense.Start(opt, out string why)
						? (200, "{\"accepted\":true,\"note\":\"poll /dd2_status;结束推 task_done(dd2)\",\"status\":" + Dd2Defense.StatusJson() + "}")
						: Day2Http.Fail("not_started", 409, why));
				}
				if (path == "/debug_dd2")
				{
					bool lose = Bool(o, "lose") ?? false, win = Bool(o, "win") ?? false;
					return Game(() =>
					{
						var c = Dd2.CrystalNpc;
						string did = "";
						if (lose || win)
						{
							if (c == null) return Day2Http.Fail("no_crystal", 409);
							// 【联机也走服务器】(11-19 联机第五天 bug 1:验输赢判定不用真打满 7 波)。以前 lose 在客户端本地把水晶血清零,
							// 联机下只改了自己这份水晶,服务器不知道,下一个同步包又改回来。现在联机发 DebugTime 的包让服务器调 Dd2.DebugForceEnd
							// (赢 = 原版 StartVictoryScene,输 = 水晶 life=0 + checkDead),单机直接调
							string key = win ? "dd2_win" : "dd2_lose";
							if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) { DebugTime.Send(key); did = "已请求服务器 " + key; }
							else did = Dd2.DebugForceEnd(win);
							DiagLog.Write($"[dd2] debug {key}:{did}");
						}
						var E = Terraria.GameContent.Events.DD2Event.ArenaHitbox;
						return (200, "{\"ongoing\":" + (Dd2.Ongoing ? "true" : "false") + ",\"tier\":" + Dd2.Tier + ",\"wave\":" + Dd2.Wave
							+ ",\"progress\":[" + Main.invasionProgress + "," + Main.invasionProgressMax + "," + Main.invasionProgressWave + "]"
							+ ",\"wave_kills\":" + NPC.waveKills.ToString("0") + ",\"lost\":" + (Dd2.Lost ? "true" : "false") + ",\"won\":" + (Dd2.Won ? "true" : "false")
							+ ",\"won_this_run\":" + (Terraria.GameContent.Events.DD2Event.WonThisRun ? "true" : "false") + ",\"lost_this_run\":" + (Terraria.GameContent.Events.DD2Event.LostThisRun ? "true" : "false")
							+ ",\"signals\":{\"win_announce\":" + Dd2Watch.WinAnnounceTick + ",\"lose_announce\":" + Dd2Watch.LoseAnnounceTick
							+ ",\"crystal_win\":" + Dd2Watch.CrystalWinTick + ",\"crystal_lose\":" + Dd2Watch.CrystalLoseTick + ",\"now\":" + Main.GameUpdateCount + "}"
							+ ",\"break_left\":" + Dd2.BreakLeft + ",\"crystal\":" + (c != null ? $"[{c.life},{c.lifeMax},{c.ai[0]:0},{c.ai[1]:0}]" : "null")
							+ ",\"hitbox_px\":[" + E.X + "," + E.Y + "," + E.Width + "," + E.Height + "]"
							+ ",\"no_building\":" + (Main.LocalPlayer.noBuilding ? "true" : "false")
							+ ",\"did\":\"" + J(did) + "\"}");
					});
				}
				return Day2Http.Fail("not_found", 404);
			}
			catch (JsonException) { return Day2Http.Fail("bad_json"); }
		}

		static string CheckJson(string site, int? x, int? y)
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder("{");
			int tier = Dd2.Tier;
			sb.Append("\"ongoing\":").Append(Dd2.Ongoing ? "true" : "false")
			  .Append(",\"tier\":").Append(tier)
			  .Append(",\"waves\":").Append(Dd2.Waves(tier))
			  .Append(",\"need\":[").Append(string.Join(",", Enumerable.Range(1, Dd2.Waves(tier)).Select(w => Dd2.NeedOf(tier, w)))).Append(']')
			  .Append(",\"points_per_kill\":").Append(Dd2.PointsPerKill)
			  .Append(",\"crystal_life\":").Append(Dd2.CrystalLifeOf(tier))
			  .Append(",\"difficulty\":\"").Append(Main.masterMode ? "master" : Main.expertMode ? "expert" : "normal").Append('"')
			  .Append(",\"medals\":\"").Append(J(Dd2.MedalNote(tier))).Append('"');

			bool okSite = Dd2Defense.Resolve(site, x, y, out var b, out var click, out string why);
			if (!okSite) sb.Append(",\"site\":null,\"site_why\":\"").Append(J(why)).Append('"');
			else
			{
				var r = Dd2.Check(click.X, click.Y);
				var post = Dd2Defense.PostOf(b, click);
				bool stand = Dd2.StandAt(click.X, click.Y, out var tl);
				sb.Append(",\"site\":\"").Append(J(b != null ? Arena.Name(b) : "")).Append('"')
				  .Append(",\"click\":[").Append(click.X).Append(',').Append(click.Y).Append(']')
				  .Append(",\"stand_placed\":").Append(stand ? "true" : "false")
				  .Append(",\"stand_top_left\":").Append(stand ? $"[{tl.X},{tl.Y}]" : $"[{click.X - Dd2.StandW / 2},{click.Y - Dd2.StandH + 1}]")
				  .Append(",\"post\":[").Append(post.X).Append(',').Append(post.Y).Append(']')
				  .Append(",\"walker\":{\"ok\":").Append(r.Ok ? "true" : "false")
				  .Append(",\"left\":").Append(r.Left).Append(",\"right\":").Append(r.Right).Append(",\"need_each\":").Append(Dd2.NeedEachSide)
				  .Append(",\"portal_left\":[").Append(r.PortalL).Append(',').Append(r.PortalLRow).Append(']')
				  .Append(",\"portal_right\":[").Append(r.PortalR).Append(',').Append(r.PortalRRow).Append(']')
				  .Append(",\"zone\":[").Append(r.Zone.X).Append(',').Append(r.Zone.Y).Append(',').Append(r.Zone.Width).Append(',').Append(r.Zone.Height).Append(']')
				  .Append(",\"why\":\"").Append(J(r.Why)).Append("\"}");
				int pd = Dd2.NearestPylon(click.X, click.Y, out var pat);
				sb.Append(",\"pylon\":").Append(pd >= 0 ? $"{{\"at\":[{pat.X},{pat.Y}],\"cells\":{pd}}}" : "null");
				if (p != null) sb.Append(",\"me_to_site\":").Append(Math.Abs((int)(p.Center.X / 16f) - click.X) + Math.Abs((int)(p.Center.Y / 16f) - click.Y));
				// 这块地方现在有没有挡座子的东西(5×4)、底下那一行是不是能接座子(实心块/平台)
				int blocked = 0, noFloor = 0;
				int lx = click.X - Dd2.StandW / 2, ty = click.Y - Dd2.StandH + 1;
				for (int i = 0; i < Dd2.StandW; i++)
				{
					for (int j = 0; j < Dd2.StandH; j++)
						if (!stand && Predicates.InBounds(lx + i, ty + j) && Main.tile[lx + i, ty + j].HasTile && !Main.tileCut[Main.tile[lx + i, ty + j].TileType]) blocked++;
					var f = Main.tile[lx + i, click.Y + 1];
					if (!(f.HasTile && (Main.tileSolid[f.TileType] || Main.tileSolidTop[f.TileType]))) noFloor++;
				}
				sb.Append(",\"stand_space\":{\"blocked\":").Append(blocked).Append(",\"no_floor\":").Append(noFloor).Append('}');
			}

			var bt = Dd2.BartenderNpc();
			sb.Append(",\"bartender\":").Append(bt != null ? $"{{\"at\":[{(int)(bt.Center.X / 16f)},{(int)(bt.Bottom.Y / 16f)}],\"name\":\"{J(bt.GivenOrTypeName)}\"}}" : "null")
			  .Append(",\"bartender_saved\":").Append(NPC.savedBartender ? "true" : "false");
			if (p != null)
				sb.Append(",\"money\":\"").Append(J(Shop.Coins(Shop.Money(p)))).Append('"')
				  .Append(",\"crystal_price\":\"").Append(J(Shop.Coins(Dd2.CrystalPriceCopper))).Append("(再乘NPC心情系数)\"")
				  .Append(",\"bag\":{\"crystal\":").Append(Dd2.Count(p, Dd2.CrystalItem))
				  .Append(",\"stand\":").Append(Dd2.Count(p, Dd2.StandItem))
				  .Append(",\"medal\":").Append(Dd2.Count(p, Dd2.Medal))
				  .Append(",\"mana\":").Append(Dd2.Count(p, Dd2.Mana))
				  .Append(",\"sentries\":[").Append(string.Join(",", Enumerable.Range(0, 50).Where(i => !p.inventory[i].IsAir && Array.IndexOf(Dd2Defense.SentryItems, p.inventory[i].type) >= 0)
					.Select(i => "\"" + J(p.inventory[i].Name) + "\""))).Append("]}")
				  .Append(",\"bartender_gift\":").Append(p.bartenderQuestLog == 0
					? "\"还没领:走到酒馆老板旁边 /npc_talk {\\\"npc_type\\\":550} 再 /npc_choose {\\\"option\\\":\\\"help\\\"},原版送10枚奖章(/dd2_start 买弩车前也会自己领)\""
					: "\"领过了(原版每个角色只送一次)\"")
				  .Append(",\"ammo\":[").Append(string.Join(",", Dd2.AmmoReport(p).Select(a => $"{{\"gun\":\"{J(a.Gun)}\",\"left\":{a.Ammo}}}"))).Append(']');
			// 世界里已有的水晶座(点位 = 座子中间列最底行,/dd2_start 的 x,y 就给这个);有了就不再放第二个
			sb.Append(",\"stands_in_world\":[").Append(string.Join(",", Dd2.StandsInWorld().Select(s => { var c = Dd2.ClickCell(s); return $"[{c.X},{c.Y}]"; }))).Append(']');
			sb.Append(",\"other_events\":\"").Append(Main.invasionType > 0 ? "入侵 " : "").Append(Main.bloodMoon ? "血月 " : "")
			  .Append(Main.eclipse ? "日食 " : "").Append(Main.pumpkinMoon ? "南瓜月 " : "").Append(Main.snowMoon ? "霜月" : "").Append('"');
			if (Dd2.Ongoing)
			{
				var c = Dd2.CrystalNpc;
				sb.Append(",\"live\":{\"wave\":").Append(Dd2.Wave)
				  .Append(",\"crystal\":").Append(c != null ? $"[{c.life},{c.lifeMax}]" : "null")
				  .Append(",\"portals\":[").Append(string.Join(",", Dd2.Portals().Select(n => $"[{(int)(n.Center.X / 16f)},{(int)(n.Bottom.Y / 16f)}]"))).Append(']')
				  .Append(",\"zone\":[").Append(Dd2.ZoneTiles.X).Append(',').Append(Dd2.ZoneTiles.Y).Append(',').Append(Dd2.ZoneTiles.Width).Append(',').Append(Dd2.ZoneTiles.Height).Append(']')
				  .Append(",\"break_left_s\":").Append(Dd2.BreakLeft / 60).Append('}');
			}
			return sb.Append('}').ToString();
		}
	}
}
