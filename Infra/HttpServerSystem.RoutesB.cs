using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Rx = System.Text.RegularExpressions.Regex;
using JKind = System.Text.Json.JsonValueKind;
using JDoc = System.Text.Json.JsonDocument;

namespace AiTerra
{
	public partial class HttpServerSystem
	{
		// 路由第 2 段(/bomb_orb … /place_walls_stop)。认不出的路径回 null,Dispatch 去问第 3 段。
		// 每个接口一个小函数(在 SegB 里),共用的回包模板和"主线程跑一段"放在 SegKit
		static (int Status, string Body)? RoutesB(string path, string payload, NameValueCollection query) => path switch
		{
			"/bomb_orb" => SegB.BombOrb(payload),
			"/bomb_orb_status" => SegKit.Reply(SegKit.MainOr(OrbBomb.StatusJson, SegKit.Running)),
			"/bomb_orb_stop" => SegKit.Reply(SegKit.MainStop(() => OrbBomb.Stop())),
			"/fish_farm" => SegB.FishFarmStart(payload),
			"/pylon_farm" => SegB.PylonFarm(payload),
			"/fish_farm_status" => SegKit.Reply(SegKit.MainOr(FishFarm.StatusJson, SegKit.Running)),
			"/fish_farm_stop" => SegB.FishFarmStop(payload),
			"/fish" => SegB.FishStart(payload),
			"/fish_status" => SegKit.Reply(SegKit.MainOr(Fishing.StatusJson, SegKit.Running)),
			"/fish_stop" => SegB.FishStop(),
			"/auto_catch" => SegB.AutoCatch(payload),
			"/catch_bait" => SegB.CatchBait(payload),
			"/catch_bait_status" => SegKit.Reply(SegKit.MainOr(BugCatch.StatusJson, SegKit.Running)),
			"/catch_bait_stop" => SegKit.Reply(SegKit.MainStop(() => BugCatch.Stop())),
			"/angler" => SegKit.Reply(SegKit.MainOr(AnglerRun.StatusJson, SegKit.Busy)),
			"/angler_turn_in" => SegKit.Reply(SegKit.MainStart((out string w) => AnglerRun.StartTurnIn(out w))),
			"/angler_auto" => SegB.AnglerAutoStart(payload),
			"/angler_auto_status" => SegKit.Reply(SegKit.MainOr(AnglerAuto.StatusJson, SegKit.Running)),
			"/angler_auto_stop" => SegKit.Reply(SegKit.MainStop(() => AnglerAuto.Stop())),
			"/angler_spots" => SegB.AnglerSpotsDebug(payload),
			"/stash" or "/stash_take" => SegB.StashStart(path == "/stash", payload),
			"/stash_status" => SegKit.Reply(SegKit.MainOr(Stash.StatusJson, SegKit.Running)),
			"/chest_purge" => SegB.ChestPurgeStart(payload),
			"/chest_purge_status" => SegKit.Reply(SegKit.MainOr(ChestPurge.StatusJson, SegKit.Running)),
			"/chest_purge_stop" => SegKit.Reply(SegKit.MainStop(() => ChestPurge.Stop())),
			"/stash_stop" => SegKit.Reply(SegKit.MainStop(() => Stash.Stop())),
			"/stash_list" => SegB.StashList(payload),
			"/loot" => SegB.Loot(payload),
			"/banners" => SegB.Banners(payload),
			"/quick_respawn" => SegB.QuickRespawnSwitch(payload),
			"/spray_guard" => SegB.SprayGuardSwitch(payload),
			"/clear_graves" => SegB.ClearGraves(payload),
			"/clear_traps" or "/clear_spikes" => SegB.ClearTraps(payload),
			"/temple_mode" or "/temple_route" => SegB.TempleStart(payload),
			"/temple_mode_status" => SegKit.Reply(SegKit.MainOr(TempleMode.StatusJson, SegKit.Busy)),
			"/debug_downed" => SegB.DebugDowned(payload),
			"/temple_mode_stop" => SegB.TempleStop(),
			"/harvest_status" => SegKit.Reply(SegKit.MainOr(() => OrbBomb.ViaSmash ? OrbBomb.HarvestStatusJson() : Harvest.StatusJson(), SegKit.Running)),
			"/harvest_stop" => SegB.HarvestStop(),
			"/hold" => SegB.Hold(payload),
			"/item_use" => SegB.ItemUse(payload),
			"/item_use_stop" => SegKit.Reply(SegKit.Run(ItemUseCoordinator.Stop)),
			"/item_use_status" => SegKit.Reply(SegB.ItemUseStatus()),
			"/craft" => SegB.Craft(payload),
			"/recipe_tree" => SegB.RecipeTree(payload),
			"/recipe" => SegB.RecipeLookup(payload),
			"/terrain" => SegB.Terrain(payload),
			"/health" => SegKit.Reply(SegKit.Ok),
			"/place_at" => SegB.PlaceAt(payload),
			"/place_anywhere" => SegB.PlaceAnywhereStart(payload),
			"/place_anywhere_status" => SegKit.Reply(SegKit.Obj(SegKit.Str("outcome", PlaceAnywhere.Outcome), SegKit.Bool("running", PlaceAnywhere.IsRunning), SegKit.Str("reason", PlaceAnywhere.Reason))),
			"/place_anywhere_stop" => SegKit.Reply(SegKit.Run(PlaceAnywhere.Stop)),
			"/rope_ladder" => SegB.RopeLadderStart(payload),
			"/bridge" => SegB.BridgeStart(payload),
			"/pillar" => SegB.PillarStart(payload),
			"/pillar_status" => SegKit.Reply(PillarUp.StatusJson()),
			"/pillar_stop" => SegKit.Reply(SegKit.Run(PillarUp.Stop)),
			"/place_walls" => SegB.PlaceWallsStart(payload),
			"/place_walls_status" => SegKit.Reply(PlaceWalls.StatusJson()),
			"/place_walls_stop" => SegKit.Reply(SegKit.Run(PlaceWalls.Stop)),
			_ => null,
		};

		// ======== 两段路由(B、C)共用的小工具 ========
		static class SegKit
		{
			internal const string Ok = "{\"ok\":true}";
			internal const string Busy = "{\"ok\":false,\"error\":\"game_busy\"}";
			internal const string Running = "{\"outcome\":\"running\",\"done\":false}";
			// 主线程排不上时带一句人话,agent 才知道不是接口坏了
			internal const string BusyPaused = "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"主线程没响应,游戏可能暂停了\"}";

			internal static (int Status, string Body) Reply(string body, int status = 200) => (status, body);

			// ---- 拼 JSON 的零件:字段名都是 ASCII,值按旧口径(字符串过 JsonEsc,数字用默认 ToString) ----
			internal static string Obj(params string[] fields) => "{" + string.Join(",", fields.Where(f => f != null)) + "}";
			internal static string Raw(string key, string json) => "\"" + key + "\":" + json;
			internal static string Str(string key, string text) => Raw(key, "\"" + JsonEsc(text) + "\"");
			internal static string Lit(string key, string text) => Raw(key, "\"" + text + "\"");   // 不转义(本来就是安全字符)
			internal static string Bool(string key, bool on) => Raw(key, TF(on));
			internal static string Num(string key, long n) => Raw(key, n.ToString());
			internal static string Pair(string key, int a, int b) => Raw(key, "[" + a + "," + b + "]");
			internal static string TF(bool on) => on ? "true" : "false";
			internal static string Fail(string why) => Obj("\"ok\":false", Str("error", why));
			internal static string Refuse(string why) => Obj("\"accepted\":false", Str("reason", why));
			// 把一个 JSON 对象的字段并进另一个对象:去掉首尾大括号
			internal static string Inner(string obj) => obj.Substring(1, obj.Length - 2);

			internal delegate bool Starter(out string why);

			// 主线程跑一段拿字符串;排不上(超时撤单)或者拿到 null 都用 fallback
			internal static string MainOr(Func<string> work, string fallback, int ms = 3000)
			{
				OnMain(work, out string got, ms);
				return got ?? fallback;
			}

			internal static string MainStop(Action stop) => MainOr(() => { stop(); return Ok; }, Busy);

			// "开工"类接口:主线程上调 Start(out why),排不上回 game_busy,失败把 why 原样回去
			internal static string MainStart(Starter start, string okBody = Ok, Func<string, string> onFail = null, int ms = 3000)
			{
				string why = "";
				if (!OnMain(() => start(out why), out bool started, ms)) return Busy;
				return started ? okBody : (onFail ?? Fail)(why);
			}

			// 在 HTTP 线程直接调(这些 Stop 本来就不碰主线程的东西)
			internal static string Run(Action act) { act(); return Ok; }

			// ---- 抠参数 ----
			internal static string Squash(string payload) => payload.Replace(" ", "");                 // payload 为 null 时照旧抛
			internal static string SquashSafe(string payload) => (payload ?? "").Replace(" ", "");
			internal static string Flat(string payload) => payload.Replace("\n", "").Replace("\r", "").Replace("\t", "");
			// "key" : lit,冒号两边可以有空白
			internal static bool Says(string text, string key, string lit) => Rx.IsMatch(text ?? "", "\"" + key + "\"\\s*:\\s*" + lit);
			// "key":true / "key":false;都没写回 null
			internal static bool? OnOff(string text, string key)
			{
				var m = Rx.Match(text ?? "", "\"" + key + "\"\\s*:\\s*(true|false)");
				return m.Success ? m.Groups[1].Value == "true" : null;
			}
			// 正则第一组,没匹配上回 null
			internal static string Grab(string text, string pattern)
			{
				var m = Rx.Match(text, pattern);
				return m.Success ? m.Groups[1].Value : null;
			}
			internal static int? GrabInt(string text, string pattern) => Grab(text, pattern) is string g ? int.Parse(g) : null;
			// "key":[a,b](整数对,冒号/逗号两边可空白)。先只认格式、用到时再 int.Parse,
			// 这样参数缺了先回 400,不会因为一个超大的数先抛异常(和以前顺序一样)
			internal static System.Text.RegularExpressions.Match PairMatch(string text, string key) =>
				Rx.Match(text, "\"" + key + "\"\\s*:\\s*\\[\\s*(-?\\d+)\\s*,\\s*(-?\\d+)\\s*\\]");
			internal static (int, int) PairOf(System.Text.RegularExpressions.Match m) => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
			// 物品名参数 "item":"..."(引号里可空)
			internal static string ItemText(string text) => Grab(text, "\"item\"\\s*:\\s*\"([^\"]*)\"");
			internal static int? Count(string text, string key) => GrabInt(text, "\"" + key + "\"\\s*:\\s*(\\d+)");

			// 开关表:payload 里写了 "key":false / "key":true 就调 set。两个都写时按表里的先后各调一次(后调的生效),
			// 和以前一行行 if 的效果一样
			internal static void Toggle(string text, string key, Action<bool> set, bool trueFirst = false)
			{
				foreach (bool v in trueFirst ? TrueThenFalse : FalseThenTrue)
					if (text.Contains("\"" + key + "\":" + TF(v))) set(v);
			}
			static readonly bool[] FalseThenTrue = { false, true }, TrueThenFalse = { true, false };

			// JSON 里的字符串/数字/字符串数组统一成字符串列表(数字取原文)
			internal static List<string> Words(System.Text.Json.JsonElement el, bool split)
			{
				var list = new List<string>();
				void One(System.Text.Json.JsonElement e)
				{
					if (e.ValueKind == JKind.String) list.Add(e.GetString() ?? "");
					else if (e.ValueKind == JKind.Number) list.Add(e.GetRawText());
				}
				if (el.ValueKind == JKind.Array) foreach (var e in el.EnumerateArray()) One(e);
				else if (el.ValueKind == JKind.String && split)
					list.AddRange((el.GetString() ?? "").Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries));
				else One(el);
				return list;
			}
		}

		// ======== 第 2 段各接口 ========
		static class SegB
		{
			static (int Status, string Body) Reply(string body, int status = 200) => (status, body);
			static string Q(string s) => "\"" + JsonEsc(s) + "\"";

			// 镐挖不进黑檀石时用炸弹开珠子,进度看 /bomb_orb_status
			internal static (int, string) BombOrb(string payload)
			{
				int? x = BodyInt(payload, "x"), y = BodyInt(payload, "y");
				int radius = BodyInt(payload, "radius") ?? 100;
				return Reply(SegKit.MainOr(() => OrbBomb.Start(x, y, radius, out string why) ? SegKit.Ok : SegKit.Fail(why), SegKit.Busy));
			}

			// 建渔场;同一坐标重发就接着做。{"preview":true} 只看计划;{"source":[x,y]} 是无限水点(11-14,灌水时拿桶反复点那格)
			internal static (int, string) FishFarmStart(string payload)
			{
				int? x = BodyInt(payload, "x"), y = BodyInt(payload, "y");
				int seconds = BodyInt(payload, "seconds") ?? 270;
				if (SegKit.Says(payload, "preview", "true"))
					return Reply(SegKit.MainOr(() => FishFarm.PreviewJson(x, y), SegKit.Busy));
				return Reply(SegKit.MainStart((out string why) =>
				{
					var src = Rx.Match(payload ?? "", "\"source\"\\s*:\\s*\\[\\s*(\\d+)\\s*,\\s*(\\d+)\\s*\\]");
					if (BodyInt(payload, "gap") is int gap) FishFarm.SourceGapTicks = Math.Clamp(gap, 20, 600);
					int? sx = src.Success ? int.Parse(src.Groups[1].Value) : null;
					int? sy = src.Success ? int.Parse(src.Groups[2].Value) : null;
					return FishFarm.Start(x, y, seconds, out why, sx, sy);
				}));
			}

			// 【晶塔站扩建渔场】(11-15 主播:把晶塔左侧接上水厂,从晶塔要走得到水厂)。
			// 晶塔房模板 23×8:塔在左上角 +(10,2),左墙第 0 列,地板第 6 行,左间外墙 3~5 行是门。
			// 两扇门挨着会互相挡(11-15 实测),所以共用一扇:渔场右墙就是房子左墙(渔场 x = 左墙 - 19),平台和房子地板同一行。
			// {"side":"right"} 接右边(渔场左墙 = 房子右墙 = 第 22 列);{"liquid":"honey"} 蜂蜜池;{"pylon":"雪原晶塔"} 指定哪座,默认最近的
			internal static (int, string) PylonFarm(string payload)
			{
				string want = (BodyStr(payload, "pylon") ?? "").Trim();
				bool preview = SegKit.Says(payload, "preview", "true");
				int seconds = BodyInt(payload, "seconds") ?? 900;
				bool right = (BodyStr(payload, "side") ?? "") == "right";
				int liquid = (BodyStr(payload, "liquid") ?? "") == "honey" ? Terraria.ID.LiquidID.Honey : Terraria.ID.LiquidID.Water;
				string Plan()
				{
					var me = Main.LocalPlayer;
					string key = want.Replace("晶塔", "");
					Terraria.GameContent.TeleportPylonInfo? pick = null;
					float pickDist = float.MaxValue;
					foreach (var py in Pylons.All)
					{
						if (want.Length > 0 && !Pylons.Name(py.TypeOfPylon).Contains(key)) continue;
						float d = Vector2.Distance(me.Center, Pylons.World(py));
						if (d < pickDist) (pickDist, pick) = (d, py);
					}
					if (pick is not { } pylon)
						return "{\"ok\":false,\"error\":\"no_pylon" + (want.Length > 0 ? ":" + JsonEsc(want) : "") + "\"}";
					int houseX = pylon.PositionInTiles.X - 10, houseY = pylon.PositionInTiles.Y - 2;
					int floor = houseY + 6;
					int farmX = right ? houseX + 22 : houseX - 19;
					string where = string.Join(",", SegKit.Str("pylon", Pylons.Name(pylon.TypeOfPylon)), SegKit.Pair("house", houseX, houseY), SegKit.Pair("farm", farmX, floor));
					if (preview) return SegKit.Obj("\"ok\":true", where, SegKit.Raw("farm_preview", FishFarm.PreviewJson(farmX, floor)));
					if (pickDist > 40 * 16f)
						return SegKit.Obj("\"ok\":false", SegKit.Lit("error", "too_far:先坐塔或走到这座晶塔房左间里再扩建"), where, SegKit.Pair("stand", houseX + 4, floor - 1));
					bool ok = FishFarm.Start(farmX, floor, seconds, out string why, attach: !right, liquid: liquid, attachRight: right);
					return ok ? SegKit.Obj("\"ok\":true", where, SegKit.Lit("note", "poll /fish_farm_status")) : SegKit.Obj("\"ok\":false", SegKit.Str("error", why), where);
				}
				return Reply(SegKit.MainOr(Plan, SegKit.Busy, 5000));
			}

			// forget:true 连没做完的蓝图一起扔掉,寻路也不再绕着它
			internal static (int, string) FishFarmStop(string payload)
			{
				bool forget = (payload ?? "").Contains("forget");
				return Reply(SegKit.MainStop(forget ? FishFarm.Forget : () => FishFarm.Stop()));
			}

			// 走到水边自动钓鱼,进度看 /fish_status。
			// bait:点名用哪种饵(名字或 id;11-20 鲸尾结占着弹药栏第一格时松露虫轮不到)。
			// 按目标钓(11-24 主播:空岛就是为了星怒):until_item / crates / crate / open_crates / max_seconds,见 FishGoalFrom;
			// 给了目标时 count/seconds 不管(插件总会带 seconds≤280)。
			// 开工回包带上这一竿的饵、渔力、水池大小和为什么挑这片水(11-30 传奇档 18/19)
			internal static (int, string) FishStart(string payload)
			{
				int? x = BodyInt(payload, "x"), y = BodyInt(payload, "y");
				int catches = BodyInt(payload, "count") ?? 20;
				int seconds = BodyInt(payload, "seconds") ?? 240;
				string bait = BodyInt(payload, "bait") is int baitId ? baitId.ToString() : BodyStr(payload, "bait");
				string goalErr = FishGoalFrom(payload, out var goal);
				if (goalErr != null) return Reply(SegKit.Fail(goalErr));
				string info = "";
				string why = "";
				bool Go()
				{
					bool ok = Fishing.Start(x, y, catches, seconds, out why, bait: bait, goal: goal);
					if (ok) info = Fishing.StartInfoJson();
					return ok;
				}
				if (!OnMain(Go, out bool started)) return Reply(SegKit.Busy);
				if (!started) return Reply(SegKit.Fail(why));
				string goalField = goal != null ? SegKit.Str("goal", FishGoalText(goal)) : null;
				string infoFields = info.Length > 2 ? SegKit.Inner(info) : null;
				return Reply(SegKit.Obj("\"ok\":true", goalField, infoFields));
			}

			// 【已经咬钩时收竿,咬住的东西照样拉上来】(11-20 联机第六天 bug 11:第二把猪鲨就是 /fish_stop 时咬着钩,原地出水)。
			// 原版浮漂 ai[1]<0 = 咬钩,localAI[1] 是咬住的东西(负数 = 怪的 NPC 类型)。停之前先看一眼,回包说清楚
			internal static (int, string) FishStop()
			{
				string Check()
				{
					string bite = BiteNote();
					Fishing.Stop();
					return bite.Length > 0
						? SegKit.Obj("\"ok\":true", "\"was_biting\":true", SegKit.Str("warn", bite))
						: "{\"ok\":true,\"was_biting\":false}";
				}
				return Reply(SegKit.MainOr(Check, SegKit.Busy));
			}

			static string BiteNote()
			{
				var bobber = Enumerable.Range(0, Main.maxProjectiles).Select(i => Main.projectile[i])
					.FirstOrDefault(pj => pj != null && pj.active && pj.bobber && pj.owner == Main.myPlayer && !(pj.ai[1] >= 0));
				if (bobber == null) return "";
				int caught = (int)bobber.localAI[1];
				if (caught < 0) return $"已经咬钩,咬住的是怪:{Lang.GetNPCNameValue(-caught)}(收竿会把它拉出水,boss 照样出来,准备打)";
				if (caught > 0) return $"已经咬钩,咬住的是 {Lang.GetItemNameValue(caught)}(收竿会拉上来)";
				return "已经咬钩";
			}

			// 自动抓虫开关:{"on":bool,"radius":1..120}。参数类型不对一律 400 bad_params
			internal static (int, string) AutoCatch(string payload)
			{
				try
				{
					using var doc = JDoc.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
					var root = doc.RootElement;
					if (root.ValueKind != JKind.Object) throw new FormatException();
					bool? on = root.TryGetProperty("on", out var onEl) ? onEl.GetBoolean() : null;
					int? radius = root.TryGetProperty("radius", out var radEl) ? radEl.GetInt32() : null;
					if (radius is < 1 or > 120) throw new FormatException();
					return OnMain(() => { BugCatch.Configure(on, radius); return BugCatch.StatusJson(); }, out string body, 2500)
						? Reply(body) : Reply(SegKit.Busy, 503);
				}
				catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
				{
					return Reply("{\"ok\":false,\"error\":\"bad_params\"}", 400);
				}
			}

			// 用虫网抓身边能当饵的小动物,进度看 /catch_bait_status。
			// only:只抓一种("松露虫"/"TruffleWorm"/374;11-20 day6 #4 数字以前被当成没填,所以先按数字读)。
			// patrol(11-20 day6 B5):[[x,y],...] 在这几点间来回;N 在开抓那行左右各 N 格;true = 左右各 40 格;巡逻时默认 420 秒
			internal static (int, string) CatchBait(string payload)
			{
				int count = BodyInt(payload, "count") ?? 10;
				int radius = BodyInt(payload, "radius") ?? 60;
				int seconds = BodyInt(payload, "seconds") ?? 120;
				string onlyName = (BodyInt(payload, "only") is int onlyNum ? onlyNum.ToString() : BodyStr(payload, "only") ?? "").Trim();
				int onlyType = onlyName.Length == 0 ? 0 : CritterType(onlyName);
				var (points, span) = PatrolOf(payload);
				if ((points != null || span > 0) && BodyInt(payload, "seconds") == null) seconds = 420;
				if (onlyType < 0)
					return Reply(SegKit.Fail("unknown_only:" + onlyName + " (松露虫、七彩草蛉、英文名或 NPC id)"));
				// 11-28 G5:没开成时把原因细节(比如草蛉的刷新条件)一起回
				string WithDetail(string why) => BugCatch.Detail.Length > 0
					? SegKit.Obj("\"ok\":false", SegKit.Str("error", why), SegKit.Str("detail", BugCatch.Detail))
					: SegKit.Fail(why);
				return Reply(SegKit.MainStart((out string why) => BugCatch.Start(count, radius, seconds, out why, onlyType, points, span), SegKit.Ok, WithDetail));
			}

			static int CritterType(string name) => name switch
			{
				"松露虫" or "松露" => Terraria.ID.NPCID.TruffleWorm,
				"七彩草蛉" or "草蛉" or "七彩仙灵" => Terraria.ID.NPCID.EmpressButterfly,
				_ when int.TryParse(name, out int id) => id,
				_ when Terraria.ID.NPCID.Search.TryGetId(name, out int id) => id,
				_ => -1,
			};

			// 坏 JSON / 类型不对就当没给;数组读到一半出错,已经读到的点照样算(以前就是这样)
			static (List<(int x, int y)> points, int span) PatrolOf(string payload)
			{
				List<(int x, int y)> points = null;
				int span = 0;
				try
				{
					using var doc = JDoc.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
					if (doc.RootElement.ValueKind != JKind.Object || !doc.RootElement.TryGetProperty("patrol", out var p)) return (null, 0);
					switch (p.ValueKind)
					{
						case JKind.Array:
							points = new List<(int x, int y)>();
							foreach (var pt in p.EnumerateArray().Where(e => e.ValueKind == JKind.Array && e.GetArrayLength() >= 2))
								points.Add((pt[0].GetInt32(), pt[1].GetInt32()));
							break;
						case JKind.Number: span = p.GetInt32(); break;
						case JKind.True: span = 40; break;
					}
				}
				catch { }
				return (points, span);
			}

			// 渔夫任务一条龙(11-15):服务器找能钓今天任务鱼的水 → 走过去钓 → 回去交。
			// duo(联机默认 true):把水池发给队友一起钓,两人都钓到再一起交(各领一份)
			internal static (int, string) AnglerAutoStart(string payload)
			{
				bool duo = !SegKit.Says(payload, "duo", "false");
				return Reply(SegKit.MainStart((out string w) => AnglerAuto.Start(duo, out w)));
			}

			// 调试:单机下看某条任务鱼(默认今天的)能去哪钓。联机客户端地图不全,用 /angler_auto
			internal static (int, string) AnglerSpotsDebug(string payload)
			{
				int? fish = BodyInt(payload, "fish");
				string Look()
				{
					var me = Main.LocalPlayer;
					int f = fish ?? AnglerRun.QuestFish;
					if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
						return "{\"ok\":false,\"error\":\"mp_client:地图不全,联机用 /angler_auto(服务器找)\"}";
					int tx = (int)(me.Center.X / 16f), ty = (int)(me.Center.Y / 16f);
					var spots = AnglerSpots.Find(f, tx, ty, null, 5, out string note);
					string rule = AnglerSpots.RuleFor(f) is { } r ? AnglerSpots.Describe(r) : "?";
					return SegKit.Obj("\"ok\":true", SegKit.Str("fish", Lang.GetItemNameValue(f)), SegKit.Str("where", rule),
						SegKit.Raw("spots", AnglerSpots.SpotsJson(spots)), SegKit.Str("why", note),
						SegKit.Lit("zone_now", AnglerSpots.Of(me).ToString()), SegKit.Lit("zone_calc", AnglerSpots.At(tx, ty).ToString()));
				}
				return Reply(SegKit.MainOr(Look, SegKit.Busy, 20000));
			}

			// 存:用不上的收进附近箱子;取:按名字从箱子拿回来。进度看 /stash_status
			internal static (int, string) StashStart(bool store, string payload)
			{
				int radius = BodyInt(payload, "radius") ?? 80;
				bool all = SegKit.Says(payload, "all", "true");
				bool sellFirst = !SegKit.Says(payload, "sell", "false");   // 存之前先按出售策略卖(11-15 主播),{"sell":false} 跳过
				string keep = StashKeep(payload), take = StashTakeName(payload);
				string only = store ? StashOnly(payload) : "";
				bool Go(out string why) => store
					? Stash.Start(radius, keep, out why, all, sellFirst, only)
					: Stash.StartTake(take, BodyInt(payload, "count") ?? 0, radius, out why);
				string why = "";
				if (!OnMain(() => Go(out why), out bool started)) return Reply(SegKit.Busy);
				if (!started) return Reply(SegKit.Fail(why));
				// 11-30 bug 3:ok:true 只是"开始了",不是"拿到了";说清楚去哪看结果,背包放不下的提醒(StartNote)也带上
				string verb = store ? "存" : "取";
				string note = verb + "箱在后台跑(走过去、开箱、一格格" + verb + "),ok 只表示开始了。结果看 task_done(task=stash)或 /stash_status 的 outcome/"
					+ (store ? "stored" : "taken") + "/reason"
					+ (store ? "" : ";outcome=partial 是只取到一部分(reason 写取到几个、还差几个、背包满没满)")
					+ ";期间 /nav、/loot_go、/tp_mate 这类导航请求会被拒(防止把存箱顶掉),要先停用 /stash_stop";
				string warn = Stash.StartNote.Length > 0 ? SegKit.Str("warn", Stash.StartNote) : null;
				return Reply(SegKit.Obj("\"ok\":true", "\"started\":true", SegKit.Str("note", note), warn));
			}

			static string QuotedField(string payload, string key) => SegKit.Grab(payload ?? "", "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"") ?? "";

			// keep:逗号字符串,或者 JSON 数组(11-18 联机第四天:数组以前被当空)。["石平台","木平台",3] → "石平台,木平台,3"
			static string StashKeep(string payload)
			{
				string text = QuotedField(payload, "keep");
				if (text.Length > 0) return text;
				string inside = SegKit.Grab(payload ?? "", "\"keep\"\\s*:\\s*\\[([^\\]]*)\\]");
				if (inside == null) return "";
				return string.Join(",", Rx.Matches(inside, "\"([^\"]*)\"|(-?\\d+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
			}

			// 取:name / item 都认,也认数字 id({"name":3}、{"id":3})
			static string StashTakeName(string payload)
			{
				foreach (var key in new[] { "name", "item" })
				{
					string s = QuotedField(payload, key);
					if (s.Length > 0) return s;
				}
				return SegKit.Grab(payload ?? "", "\"(?:name|item|id|item_id)\"\\s*:\\s*(\\d+)") ?? "";
			}

			// only / items:只存点名的(11-19 联机第五天 鱼 bug 2、3)。两个都给就合起来;走 JSON 解析,\u 转义的中文也认
			static string StashOnly(string payload)
			{
				var parts = new List<string>();
				try
				{
					using var doc = JDoc.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
					var root = doc.RootElement;
					foreach (var key in new[] { "only", "items" })
					{
						if (root.ValueKind != JKind.Object || !root.TryGetProperty(key, out var v)) continue;
						if (v.ValueKind == JKind.Array)
							parts.AddRange(v.EnumerateArray().Select(e => e.ValueKind == JKind.String ? e.GetString() ?? "" : e.GetRawText()));
						else if (v.ValueKind == JKind.String) parts.Add(v.GetString() ?? "");
						else if (v.ValueKind == JKind.Number) parts.Add(v.GetRawText());
					}
				}
				catch (System.Text.Json.JsonException) { }
				return string.Join(",", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
			}

			// 清仓(11-15 主播):附近箱子里出售策略要卖的拿出来卖给附近 NPC,背包满了分几轮
			internal static (int, string) ChestPurgeStart(string payload)
			{
				int radius = BodyInt(payload, "radius") ?? 80;
				return Reply(SegKit.MainStart((out string w) => ChestPurge.Start(radius, out w), "{\"ok\":true,\"note\":\"poll /chest_purge_status\"}"));
			}

			internal static (int, string) StashList(string payload)
			{
				int radius = BodyInt(payload, "radius") ?? 80;
				return Reply(SegKit.MainOr(() => Stash.ListJson(radius), SegKit.Busy));
			}

			// 闲着时捡掉落,默认开。
			// 关的时候记下谁关的({"why":"下水"})、可以只关一阵({"minutes":10} 到点自己开),关着时 /state、/situation、idle 都会提醒(11-30 bug 4)。
			// 白名单/黑名单/留格(11-19 联机第五天 克 bug 10,见 LootPickup.Blocks):{"only":[..]} 只捡这些、{"skip":[..]} 不捡、[] 清掉、
			// {"reserve":3} 背包剩几格起不捡普通方块(0 关);原版路过吸进包也管。回包是现在生效的规则
			internal static (int, string) Loot(string payload)
			{
				if (SegKit.OnOff(payload, "on") is bool on)
				{
					string by = SegKit.Grab(payload ?? "", "\"why\"\\s*:\\s*\"([^\"]*)\"");
					LootPickup.SetEnabled(on, by != null ? "/loot:" + by : "", BodyInt(payload, "minutes") ?? 0);
				}
				List<string> only = null, skip = null;
				int? reserve = null;
				try
				{
					using var doc = JDoc.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
					var root = doc.RootElement;
					if (root.ValueKind == JKind.Object)
					{
						List<string> Names(string key)
						{
							if (!root.TryGetProperty(key, out var v)) return null;
							var list = SegKit.Words(v, split: true);
							list.RemoveAll(string.IsNullOrWhiteSpace);
							return list;
						}
						only = Names("only");
						skip = Names("skip");
						if (root.TryGetProperty("reserve", out var rv) && HttpParams.TryInt(rv, out long n)) reserve = (int)n;
					}
				}
				catch (System.Text.Json.JsonException) { }
				if (only == null && skip == null && reserve == null) return Reply(LootPickup.RulesJson());
				return Reply(OnMain(() => LootPickup.RulesJson(LootPickup.Configure(only, skip, reserve)), out string rules) ? rules : SegKit.Busy);
			}

			// 闲着时把背包里的旗子挂到身边;和 /loot 分开管(11-08 主播)
			internal static (int, string) Banners(string payload)
			{
				if (SegKit.OnOff(payload, "on") is bool on) BannerHang.Enabled = on;
				return Reply(SegKit.Obj(SegKit.Bool("ok", true), SegKit.Bool("on", BannerHang.Enabled)));
			}

			// 1.4.5 快速复活(能跳过就自动跳过),默认开(11-23)
			internal static (int, string) QuickRespawnSwitch(string payload)
			{
				if (SegKit.OnOff(payload, "on") is bool on) QuickRespawn.Enabled = on;
				return Reply(QuickRespawn.Status());
			}

			// 带着喷漆器时机器人放的东西不被染(11-26,Core/SprayGuard.cs),默认开;不带参数看状态和拦了几次。
			// test_human_held 只给测试:当作人一直按着左键,不存配置
			internal static (int, string) SprayGuardSwitch(string payload)
			{
				if (SegKit.OnOff(payload, "on") is bool on) SprayGuard.Enabled = on;
				if (SegKit.OnOff(payload, "test_human_held") is bool held) SprayGuard.TestHumanHeld = held;
				return Reply(SprayGuard.Status());
			}

			const string GraveNote = "复活后自动清墓碑:夜里、墓碑或人 25 格内有敌怪时不清,清到一半天黑/来怪就停;挖矿/寻路/别的任务在跑时不清,等它结束(最多等 3 分钟、人走开 60 格就不清了),清到一半别的任务开工就让路";

			// 清附近墓碑(自己走过去挖,进度看 /harvest_status)。
			// {"auto":bool}(11-23)只改"复活后自动清"开关并存配置,不开工,要顺便清一次加 "start":true;{"auto_status":true} 只看开关和上次结果
			internal static (int, string) ClearGraves(string payload)
			{
				bool? auto = SegKit.OnOff(payload, "auto");
				bool saved = auto is bool a && Harvest.SetAutoGraves(a);
				bool justSwitch = auto != null && !SegKit.Says(payload, "start", "true");
				if (justSwitch || SegKit.Says(payload, "auto_status", "true"))
					return Reply(SegKit.Obj("\"ok\":true", SegKit.Bool("auto", Harvest.AutoGraves),
						auto != null ? SegKit.Bool("saved", saved) : null,
						SegKit.Raw("last_auto", "\"" + JsonEscPublic(Harvest.AutoGraveLast) + "\""), SegKit.Lit("note", GraveNote)));
				int radius = BodyInt(payload, "radius") ?? 100;
				return HarvestStart((out string why) => Harvest.StartGraves(radius, out why));
			}

			// 手动清一大片陷阱(刺、神庙木刺、压力板);踩中时会自动清身边 8 格。
			// rows:只清脚上下几行(默认 6 = 同一层通道),-1 = 和 radius 一样
			internal static (int, string) ClearTraps(string payload)
			{
				int radius = BodyInt(payload, "radius") ?? 30;
				int rows = BodyInt(payload, "rows") ?? 6;
				return HarvestStart((out string why) => Harvest.StartTraps(radius, out why, rows: rows));
			}

			// 神庙模式(11-20 主播):explore = 清刺和压力板(够不着搭脚手架,完了拆)+ 拿空挖掉箱子 + 走到祭坛;
			// farm = 入口和石巨人房间之间来回刷;traps = 只清陷阱。scaffold / go_altar 默认 true。站在神庙通道里(或门口 16 格内)发
			internal static (int, string) TempleStart(string payload)
			{
				string mode = SegKit.Grab(payload ?? "", "\"mode\"\\s*:\\s*\"([a-z]+)\"") ?? "explore";
				string flat = SegKit.SquashSafe(payload);
				bool scaffold = !flat.Contains("\"scaffold\":false");
				bool altar = !flat.Contains("\"go_altar\":false");
				string arm = SegKit.Grab(flat, "\"arm\":(\\d)");
				TempleMode.Arm = arm != null ? Math.Clamp(int.Parse(arm), 0, 5) : 5;
				var entM = Rx.Match(flat, "\"entrance\":\\[(\\d+),(\\d+)\\]");
				(int x, int y)? entrance = entM.Success ? (int.Parse(entM.Groups[1].Value), int.Parse(entM.Groups[2].Value)) : null;
				bool clearAll = flat.Contains("\"clear\":\"all\"");
				string why = "", summary = "";
				if (!OnMain(() => TempleMode.Start(mode, scaffold, altar, out why, out summary, entrance, clearAll), out bool ok, 8000))
					return Reply(SegKit.Busy);
				return Reply(SegKit.Obj(SegKit.Bool("ok", ok), ok ? null : SegKit.Str("error", why), SegKit.Str("summary", summary), SegKit.Lit("note", "poll /temple_mode_status")));
			}

			// 只给测试用、只许单人(11-20 神庙验收:新档没打世纪之花,神庙箱子锁着)。{"plantera":true,"golem":false,"unlock_door":[x,y]}
			internal static (int, string) DebugDowned(string payload)
			{
				if (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer) return Reply("{\"ok\":false,\"error\":\"singleplayer_only\"}");
				string flat = SegKit.SquashSafe(payload);
				OnMain(() =>
				{
					if (flat.Contains("\"plantera\":true")) NPC.downedPlantBoss = true;
					if (flat.Contains("\"plantera\":false")) NPC.downedPlantBoss = false;
					if (flat.Contains("\"golem\":true")) NPC.downedGolemBoss = true;
					if (flat.Contains("\"golem\":false")) NPC.downedGolemBoss = false;
					var door = Rx.Match(flat, "\"unlock_door\":\\[(\\d+),(\\d+)\\]");
					if (door.Success) WorldGen.UnlockDoor(int.Parse(door.Groups[1].Value), int.Parse(door.Groups[2].Value));
					return true;
				}, out _);
				return Reply(SegKit.Obj("\"ok\":true", SegKit.Bool("plantera", NPC.downedPlantBoss), SegKit.Bool("golem", NPC.downedGolemBoss)));
			}

			// 排不上主线程时回 null 体(以前就没兜底)
			internal static (int, string) TempleStop()
			{
				OnMain(() => { TempleMode.Stop(); return SegKit.Ok; }, out string body);
				return Reply(body);
			}

			// /smash_orb 发的单(OrbBomb)也一起停
			internal static (int, string) HarvestStop()
			{
				OnMain(() => { if (OrbBomb.ViaSmash) OrbBomb.Stop(); Harvest.Stop(); return true; }, out _);
				return Reply(SegKit.Ok);
			}

			// 把一件东西拿到手上(背包里的先换到热键栏);/control 的 slot 只能切 0..9。
			// item 给数字(4988)以前抠不到(11-18 联机第四天),现在字符串没有就按 PayloadItem 读
			internal static (int, string) Hold(string payload)
			{
				string name = SegKit.Grab(payload ?? "", "\"item\"\\s*:\\s*\"([^\"]+)\"") ?? "";
				if (name.Length == 0)
				{
					HttpParams.PayloadItem(payload, "item", out string raw);
					name = raw ?? "";
				}
				int? slot = BodyInt(payload, "slot");
				return OnMain(() => HoldAnswer(name, slot), out var held) ? held : Reply(SegKit.BusyPaused, 503);
			}

			// 拿某格/某件东西对着某格用。分支顺序就是优先级:
			// 物品认不出/不在包里 → 举不起来的(钥匙这类)→ boss 召唤物转 /summon → 给了目标格走 ItemUseCoordinator → 只给物品转 /use_item → 用法
			internal static (int, string) ItemUse(string payload)
			{
				string flat = SegKit.Squash(payload);
				// 数字参数也认字符串("2157",11-18 联机第四天);可以只给 item 不给 slot
				int? targetX = BodyInt(flat, "target_wx"), targetY = BodyInt(flat, "target_wy");
				int slot = BodyInt(flat, "slot") ?? -1;
				int itemId = HttpParams.PayloadItem(payload, "item", out string itemRaw);
				var me = Main.LocalPlayer;
				if (slot < 0 && itemId > 0 && me != null) slot = PlaceAction.FindSlotById(itemId);
				Item held = me != null && slot >= 0 && slot < me.inventory.Length ? me.inventory[slot] : null;
				bool raw = Rx.IsMatch(flat, "\"raw\":true");

				if (itemId < 0)   // 认不出名字:给候选(12-04 #45)
					return Reply(SegKit.Obj("\"ok\":false", SegKit.Lit("error", "unknown_item"), SegKit.Str("item", itemRaw), SegKit.Raw("candidates", ItemFuzzy.CandidatesJson(itemRaw))), 400);
				if (itemId > 0 && slot < 0)
					return Reply(SegKit.Obj("\"ok\":false", SegKit.Lit("error", "item_not_in_inventory"), SegKit.Str("item", itemRaw)), 409);
				// 举不起来的直接回错(11-19 鱼 bug 9:钥匙原版 useStyle=0,以前回 ok 再在 status 里报 not_used,看着像被战斗换了手)
				if (!raw && MimicSummon.NotUsable(held, out string notUsable))
					return Reply(SegKit.Obj("\"ok\":false", SegKit.Lit("error", MimicSummon.IsMimicKey(held.type) ? "mimic_key_not_usable" : "item_not_usable"),
						SegKit.Str("item", held.Name ?? ""), SegKit.Str("detail", notUsable)), 409);
				// boss 召唤物一律走 SummonJob(11-18:明胶水晶 createTile>=0 被当成放方块,挥不出去判失败)。真要原样用加 "raw":true
				if (!raw && ItemUseCoordinator.IsBossSummon(held)) return SummonInstead(held, flat);
				if (targetX != null && targetY != null) return UseAtTile(targetX.Value, targetY.Value, slot, held, flat);
				// 11-24 克文第 18 条:不给目标格只给物品 = "用一下这个",转给 /use_item
				if (slot >= 0 || itemId > 0)
				{
					var fwd = UseItemHttp.Dispatch("/use_item", payload);
					string b = fwd.Body;
					return Reply(b.Length > 1 && b.EndsWith("}") ? b.Substring(0, b.Length - 1) + ",\"redirected\":\"use_item\"}" : b, fwd.Status);
				}
				return Reply("{\"error\":\"bad_params\",\"usage\":\"POST /item_use {\\\"target_wx\\\":N,\\\"target_wy\\\":N,\\\"slot\\\":N,\\\"duration_ticks\\\":N};不对着格子用就发 {\\\"item\\\":\\\"名字或id\\\"}(等于 /use_item)\"}", 400);
			}

			static (int, string) SummonInstead(Item held, string flat)
			{
				int type = held.type;
				bool day = Rx.IsMatch(flat, "\"day\":true");
				bool force = Rx.IsMatch(flat, "\"force\":true");
				bool here = SegKit.Says(flat, "here", "true");
				bool walk = !SegKit.Says(flat, "walk", "false");
				string why = "";
				if (!OnMain(() => SummonJob.Start(type, 0, out why, day, force, here, walk), out bool ok))
					return Reply(SegKit.BusyPaused, 503);
				if (!ok)
					return Reply(SegKit.Obj("\"ok\":false", SegKit.Lit("error", "use_summon_instead"), SegKit.Str("summon_error", why),
						SegKit.Str("detail", $"{held.Name} 是 boss 召唤物,要用 /summon {{\"item\":{type}}};转过去时 /summon 报 {why}")), 409);
				string note = "这是 boss 召唤物,已转给 /summon(举着时战斗不换手、按 boss 出没出来判成败)。进度看 /summon_status,结束有 task_done(task=summon);下次直接发 /summon {\"item\":" + type + "}";
				return Reply(SegKit.Obj("\"ok\":true", "\"accepted\":true", SegKit.Lit("redirected", "summon"), SegKit.Str("item", held.Name ?? ""), SegKit.Str("note", note)));
			}

			// 坐标一律按格(11-16 bug 9);写 "unit":"px" 或者数大到超出世界(一定是像素)就 /16。
			// 手上不是镐斧锤(水桶、瓶子、药水、炸弹)就独占手,战斗这几秒不挥
			static (int, string) UseAtTile(int tx, int ty, int slot, Item held, string flat)
			{
				int? ticks = SegKit.GrabInt(flat, "\"duration_ticks\"\\s*:\\s*(\\d+)");
				bool pixels = flat.Contains("\"unit\":\"px\"") || tx >= Main.maxTilesX || ty >= Main.maxTilesY;
				if (pixels) { tx /= 16; ty /= 16; }
				bool exclusive = held != null && !held.IsAir && held.pick <= 0 && held.axe <= 0 && held.hammer <= 0;
				ItemUseCoordinator.Start(new ItemUseRequest
				{
					TargetWx = tx,
					TargetWy = ty,
					Slot = slot,
					DurationTicks = ticks ?? 0,
					Strict = flat.Contains("\"strict\":true"),
					FromAgent = true,
					Exclusive = exclusive,
				});
				return Reply(SegKit.Obj("\"ok\":true", SegKit.Pair("target_tile", tx, ty), SegKit.Lit("unit_in", pixels ? "px" : "tile"), SegKit.Bool("exclusive", exclusive),
					SegKit.Lit("note", "坐标按格;不填 duration_ticks 的一次性物品(水桶、瓶子)挥一下就结束,outcome=used,reason 写目标格液体变化")));
			}

			// outcome: running | removed(要采的格没了)| timeout(挥完了格还在)| stopped | n/a。
			// detail(11-18):放不下时哪格被什么占、缺哪格支撑、附近哪能放;挖不动时镐力够不够
			internal static string ItemUseStatus() => SegKit.Obj(
				SegKit.Bool("active", ItemUseCoordinator.IsActive),
				SegKit.Str("outcome", ItemUseCoordinator.Outcome),
				SegKit.Str("reason", ItemUseCoordinator.Reason),
				SegKit.Str("detail", ItemUseCoordinator.Detail),
				SegKit.Num("snapped_wx", ItemUseCoordinator.SnappedWx),
				SegKit.Num("snapped_wy", ItemUseCoordinator.SnappedWy),
				SegKit.Raw("target", ItemUseCoordinator.TargetJson()));

			// 参数名放宽(11-16 bug 10):item_id / id 填数字;item_name / item / name 填名字(纯数字也当 id);amount / count 都认
			internal static (int, string) Craft(string payload)
			{
				var req = SegParse.CraftArgs(payload);
				// 11-26 P0-3:刚 /shimmer 拆完马上合,材料还没进包;等微光产物收完(最多 6 秒)
				int waited = ShimmerItems.WaitSettled(6000);
				if (waited > 0) DiagLog.Write($"[craft] 等微光产物进包等了 {waited}ms 再合");
				if (OnMain(() => CraftAnswer(req.Id, req.Name, req.Amount, req.Force), out var answer)) return answer;
				return Reply("{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"主线程没响应,游戏可能暂停了,这次什么都没合\"}", 503);
			}

			// 把目标递归展开到叶子:要去世界上弄到哪些东西、按什么顺序合、要哪些台子。纯查表,不该一层层过 HTTP。
			// 12-04 #44:item / item_name 当 name 的别名,数字当 id;都没给时说清楚缺 name
			internal static (int, string) RecipeTree(string payload)
			{
				string raw = SegParse.RecipeName(payload);
				if (raw == null)
					return Reply(SegKit.Obj(SegKit.Lit("error", "bad_request"), SegKit.Str("detail", "缺 name(要展开的物品名或 id;item 也认)"),
						SegKit.Lit("usage", "POST /recipe_tree {\\\"name\\\":\\\"凤凰爆破枪\\\",\\\"qty\\\":1}")), 400);
				int root = ResolveItemName(raw);
				if (root < 0)
					return Reply(SegKit.Obj(SegKit.Lit("error", "item_not_found"), SegKit.Str("raw_name", raw), SegKit.Raw("candidates", ItemFuzzy.CandidatesJson(raw))), 404);
				int qty = SegKit.GrabInt(SegKit.SquashSafe(payload), "\"(?:qty|count|amount)\":(\\d+)") ?? 1;
				return Reply(BuildRecipeTree(root, qty));
			}

			// 查配方:要什么材料、站哪种台子、还差多少(craft 失败只说 not_available)。不限当前能合的,没材料照样能查。
			// 11-26 P2-12(克):item / item_name / name / item_id / id 都认,数字当 id,中文名和内部名走 ResolveItemName(和 /craft 一个口径)
			internal static (int, string) RecipeLookup(string payload)
			{
				string raw = SegParse.RecipeName(payload);
				if (raw == null)
					return Reply("{\"error\":\"bad_request\",\"usage\":\"POST /recipe {\\\"item\\\":\\\"永夜刃\\\"}(也认 name / item_id)\"}", 400);
				int want = RecipeTarget(raw);
				string lower = raw.ToLowerInvariant();
				var me = Main.LocalPlayer;
				var craftable = new HashSet<int>();
				OnMain(() =>
				{
					CraftCoordinator.Refresh();
					craftable.UnionWith(Main.availableRecipe.Take(Main.numAvailableRecipes));
					return true;
				}, out _);
				var hits = new List<string>();
				for (int i = 0; i < Recipe.numRecipes && hits.Count < 12; i++)
				{
					var r = Main.recipe[i];
					if (r == null || r.createItem == null || r.createItem.type <= 0) continue;
					bool match = want >= 0 ? r.createItem.type == want : (r.createItem.Name ?? "").ToLowerInvariant() == lower;
					if (match) hits.Add(RecipeJson(r, craftable.Contains(i), me));
				}
				string body = "{\"recipes\":[" + string.Join(",", hits) + "],\"found\":" + hits.Count + "}";
				return Reply(body, hits.Count == 0 ? 404 : 200);
			}

			// 数字(>0)直接当 id;再按内部名(原样、去空格)查;最后走中文名/模糊
			static int RecipeTarget(string raw)
			{
				if (int.TryParse(raw, out int id) && id > 0) return id;
				string internalName = new[] { raw, raw.Replace(" ", "") }.FirstOrDefault(Terraria.ID.ItemID.Search.ContainsName);
				int found = internalName != null ? Terraria.ID.ItemID.Search.GetId(internalName) : -1;
				if (found >= 0) return found;
				return ResolveItemName(raw) is int r && r > 0 ? r : -1;
			}

			static string InternalItemName(int type) => Terraria.ID.ItemID.Search.ContainsId(type) ? Terraria.ID.ItemID.Search.GetName(type) : "";

			static int Stack(IEnumerable<Item> items, int type) => items.Where(it => it != null && !it.IsAir && it.type == type).Sum(it => it.stack);

			static string RecipeJson(Recipe r, bool canNow, Player me)
			{
				// 逗号按下标位置加(第 0 个不加),和以前完全一样
				string Listed(int count, Func<int, string> one)
				{
					var sb = new System.Text.StringBuilder();
					for (int k = 0; k < count; k++)
						if (one(k) is string piece) sb.Append(k > 0 ? "," : "").Append(piece);
					return sb.ToString();
				}
				string ingredients = Listed(r.requiredItem.Count, k => r.requiredItem[k] is { type: > 0 } ing ? IngredientJson(ing, me) : null);
				string stations = Listed(r.requiredTile.Count, k => r.requiredTile[k] >= 0 ? StationJson(r.requiredTile[k], me) : null);
				return SegKit.Obj(SegKit.Str("makes", r.createItem.Name ?? ""), SegKit.Str("internal", InternalItemName(r.createItem.type)),
					SegKit.Num("amount", r.createItem.stack), SegKit.Bool("can_craft_now", canNow),
					SegKit.Raw("ingredients", "[" + ingredients + "]"), SegKit.Raw("stations", "[" + stations + "]"));
			}

			// have = 背包 + 虚空袋(合成认这两处)。小鲸鱼(宠物存钱罐)单列 in_pet、不算进 have:
			// 12-05 #18 克查彩虹魔杖光明之魂 have 0 却说背包 39,多半在小鲸鱼里,原版合成不认那里
			static string IngredientJson(Item ing, Player me)
			{
				int bag = 0, voidBag = 0, pet = 0;
				if (me != null)
				{
					bag = Stack(me.inventory, ing.type);
					if (me.useVoidBag()) voidBag = Stack(me.bank4.item, ing.type);
					if (me.bank?.item != null) pet = Stack(me.bank.item, ing.type);
				}
				string hint = bag + voidBag < ing.stack && pet > 0 ? SegKit.Str("hint", $"小鲸鱼(宠物)里还有 {pet} 个,合成用不了,先 /pet_bank withdraw 取出来") : null;
				return SegKit.Obj(SegKit.Str("name", ing.Name ?? ""), SegKit.Str("internal", InternalItemName(ing.type)), SegKit.Num("need", ing.stack),
					SegKit.Num("have", bag + voidBag), SegKit.Num("in_inventory", bag), SegKit.Num("in_void_bag", voidBag), SegKit.Num("in_pet", pet), hint);
			}

			// 一种台子有几百个材质变体,语义一样:身上有的排前面,其余按 id 升序(前期物品 id 小),只列前 3 个
			static string StationJson(int tile, Player me)
			{
				string tileName = Terraria.ID.TileID.Search.ContainsId(tile) ? Terraria.ID.TileID.Search.GetName(tile) : tile.ToString();
				var placers = Unstick.ItemsThatPlace(tile);
				var shown = placers.OrderBy(id => StationHave(me, id) > 0 ? 0 : 1).ThenBy(id => id).Take(3).Select(id =>
				{
					var probe = new Item();
					probe.SetDefaults(id);
					return SegKit.Obj(SegKit.Str("name", probe.Name ?? ""), SegKit.Str("internal", InternalItemName(id)), SegKit.Num("have", StationHave(me, id)));
				});
				return SegKit.Obj(SegKit.Str("tile", tileName), SegKit.Raw("items", "[" + string.Join(",", shown) + "]"), SegKit.Num("total", placers.Count));
			}

			// 一块区域的字符画:'.' 空气、'~' 水、'L' 岩浆、'H' 蜂蜜(液体不算方块,不单独画就和空气一样)、
			// '#' 实心、'-' 平台类、'+' 其它方块、'?' 出界。cx/cy 都不给(或都是 0)就以脚下为中心
			internal static (int, string) Terrain(string payload)
			{
				var a = SegParse.TerrainArgs(payload);
				int cx = a.Cx, cy = a.Cy;
				var me = Main.LocalPlayer;
				if (cx == 0 && cy == 0 && me != null)
				{
					cx = (int)((me.position.X + me.width / 2f) / 16f);
					cy = (int)((me.position.Y + me.height) / 16f);
				}
				int left = cx - a.W / 2, top = cy - a.H / 2;
				var rows = Enumerable.Range(0, a.H).Select(r => "\"" + new string(Enumerable.Range(0, a.W).Select(c => TerrainGlyph(left + c, top + r)).ToArray()) + "\"");
				return Reply(SegKit.Obj(SegKit.Num("cx", cx), SegKit.Num("cy", cy), SegKit.Num("w", a.W), SegKit.Num("h", a.H),
					SegKit.Num("x0", left), SegKit.Num("y0", top), SegKit.Raw("rows", "[" + string.Join(",", rows) + "]")));
			}

			static char TerrainGlyph(int x, int y)
			{
				if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return '?';
				var t = Main.tile[x, y];
				if (t == null || !t.HasTile)
				{
					if (t == null || t.LiquidAmount == 0) return '.';
					return t.LiquidType switch { Terraria.ID.LiquidID.Lava => 'L', Terraria.ID.LiquidID.Honey => 'H', _ => '~' };
				}
				if (Predicates.IsWall(x, y)) return '#';
				return Main.tileSolidTop[t.TileType] ? '-' : '+';
			}

			// 语义放置:说放什么(按名字,不是槽号)、放哪(at 相对脚下原点格,world 是绝对格,两个都给按 world)。
			// 回的是 accepted 不是 ok:只说收下了,放没放上要看 /place_at_status(逐格报)
			internal static (int, string) PlaceAt(string payload)
			{
				string flat = SegKit.Flat(payload);
				string item = SegKit.ItemText(flat);
				var world = SegKit.PairMatch(flat, "world");
				var spot = world.Success ? world : SegKit.PairMatch(flat, "at");
				if (item == null || !spot.Success)
					return Reply("{\"accepted\":false,\"reason\":\"bad_params\",\"usage\":\"POST /place_at {\\\"item\\\":\\\"绳\\\",\\\"at\\\":[0,-1]} 或 {\\\"world\\\":[2051,239]}; 可加 n/step\"}", 400);
				int n = SegKit.Count(flat, "n") ?? 1;
				var step = SegKit.PairMatch(flat, "step");
				var (stepX, stepY) = step.Success ? SegKit.PairOf(step) : (0, 0);
				var (px, py) = SegKit.PairOf(spot);
				return Reply(PlaceAction.Start(item, px, py, n, stepX, stepY, world.Success, out string why)
					? SegKit.Obj("\"accepted\":true", SegKit.Num("n", n), SegKit.Lit("note", "poll /place_at_status for what actually happened"))
					: SegKit.Refuse(why));
			}

			// /place_at 只对着那格挥一下;这个会自己挪脚、让位、挖墙、接锚点链。world 不给就自己找个放得下又够得着的格
			// (省得调用方拿个悬空格过来,白走一趟自救再卡死)
			internal static (int, string) PlaceAnywhereStart(string payload)
			{
				string flat = SegKit.Flat(payload);
				string item = SegKit.ItemText(flat);
				var given = SegKit.PairMatch(flat, "world");
				if (item == null)
					return Reply("{\"accepted\":false,\"reason\":\"bad_params\",\"usage\":\"POST /place_anywhere {\\\"item\\\":\\\"工作台\\\"} -- world 省略就由代码选位置\"}", 400);
				if (PlaceAnywhere.IsRunning) return Reply("{\"accepted\":false,\"reason\":\"busy\"}");
				int x = 0, y = 0;
				string why = "";
				bool located = given.Success;
				if (located) (x, y) = SegKit.PairOf(given);
				else
				{
					var me = Main.LocalPlayer;
					int slot = PlaceAction.ResolveSlot(item);
					if (me == null || slot < 0) why = $"背包里没有{item}";
					else if (PlaceSpot.FindSpot(me, me.inventory[slot].type, out x, out y)) located = true;
					else why = "附近没有放得下又够得着的地方";
				}
				bool ok = located && PlaceAnywhere.Start(item, x, y, out why);
				return Reply(ok ? SegKit.Obj("\"accepted\":true", SegKit.Pair("world", x, y), SegKit.Lit("note", "poll /place_anywhere_status")) : SegKit.Refuse(why));
			}

			// 从脚下往上立一根 N 高的绳:手够多远放多远,爬上刚放的绳,再来。两步都以世界状态收尾,什么移速都稳
			internal static (int, string) RopeLadderStart(string payload)
			{
				string flat = SegKit.Flat(payload);
				string item = SegKit.ItemText(flat) ?? "绳";
				int n = SegKit.Count(flat, "n") ?? 20;
				return Reply(RopeLadder.Start(item, n, out string why)
					? SegKit.Obj("\"accepted\":true", SegKit.Str("item", item), SegKit.Num("n", n), SegKit.Lit("note", "poll /rope_ladder_status for what actually happened"))
					: SegKit.Refuse(why));
			}

			// 铺一段 N 长的平台:手够多远铺多远,走到铺好的上面再铺;只在已经铺好的地上走,不用对速度。
			// dir 认 "left"/"right",也认 -1/1(11-06 S8:-1 以前被悄悄当 right)。
			// 桥面行开工时定死(3.1/3.3,11-05 直播:停了再叫会从人现在的高度另起一行):{"continue":true} 沿上次那行从停下那格接着铺,
			// 或者直接给 {"row":行,"from_x":列};{"on_ground":true} 铺在地面上(先垫一格,见 BridgeBuilder.StartOnGround)
			internal static (int, string) BridgeStart(string payload)
			{
				string flat = SegKit.Flat(payload);
				string item = SegKit.ItemText(flat) ?? "木平台";
				string dirWord = SegKit.Grab(flat, "\"dir\"\\s*:\\s*\"(left|right)\"");
				string dirNum = SegKit.Grab(flat, "\"dir\"\\s*:\\s*(-?1)\\b");
				bool dirGiven = dirWord != null || dirNum != null;
				string dir = dirWord ?? (dirNum == null ? "right" : dirNum == "-1" ? "left" : "right");
				int n = SegKit.Count(flat, "n") ?? 10;
				bool resume = SegKit.Says(flat, "continue", "true");
				int fromX = BodyInt(payload, "from_x") ?? int.MinValue, row = BodyInt(payload, "row") ?? int.MinValue;
				if (resume && BridgeBuilder.Outcome != "idle")
				{
					(fromX, row) = (BridgeBuilder.NextWx, BridgeBuilder.RowWy);
					if (!dirGiven) dir = BridgeBuilder.Dir > 0 ? "right" : "left";
				}
				bool onGround = SegKit.Says(flat, "on_ground", "true");
				string why;
				bool ok = onGround && !resume ? BridgeBuilder.StartOnGround(item, dir, n, out why) : BridgeBuilder.Start(item, dir, n, fromX, row, out why);
				if (!ok) return Reply(SegKit.Refuse(why));
				return Reply(SegKit.Obj("\"accepted\":true", SegKit.Str("item", item), SegKit.Lit("dir", dir), SegKit.Num("n", n),
					SegKit.Num("row", BridgeBuilder.RowWy), SegKit.Num("from_x", BridgeBuilder.NextWx), SegKit.Lit("note", "poll /bridge_status for what actually happened")));
			}

			// 跳起来往脚下垫方块,垫出 N 高的实心柱。col 不给 = -1(脚下那列)
			internal static (int, string) PillarStart(string payload)
			{
				string flat = SegKit.Flat(payload);
				string item = SegKit.ItemText(flat) ?? "木材";
				int n = SegKit.Count(flat, "n") ?? 9;
				int col = SegKit.GrabInt(flat, "\"col\"\\s*:\\s*(-?\\d+)") ?? -1;
				return Reply(PillarUp.Start(item, n, col, out string why)
					? SegKit.Obj("\"accepted\":true", SegKit.Str("item", item), SegKit.Num("n", n), SegKit.Lit("note", "poll /pillar_status for what actually happened"))
					: SegKit.Refuse(why));
			}

			// 按给定顺序在一串绝对格放背景墙(原版墙会蔓延,顺序有讲究)。{"item":"木墙","cells":[[x,y],...]}
			internal static (int, string) PlaceWallsStart(string payload)
			{
				string flat = SegKit.Flat(payload);
				string item = SegKit.ItemText(flat);
				var cells = SegParse.Cells(flat);
				if (item == null || cells.Count == 0)
					return Reply("{\"accepted\":false,\"reason\":\"bad_params\",\"usage\":\"POST /place_walls {item, cells:[[x,y],...]}\"}", 400);
				return Reply(PlaceWalls.Start(item, cells, out string why)
					? SegKit.Obj("\"accepted\":true", SegKit.Num("cells", cells.Count), SegKit.Lit("note", "poll /place_walls_status"))
					: SegKit.Refuse(why));
			}
		}

		// ======== 不碰游戏状态的参数解析(离线对拍用;只依赖 BodyInt/BodyStr/JsonEsc 和 BCL) ========
		// #region SegParse
		static class SegParse
		{
			internal readonly record struct CraftReq(int Id, string Name, int Amount, bool Force);

			// id:先找 "item_id"/"id":数字,没有再看名字字段是不是纯数字;名字和那个数字一样时不再当名字
			internal static CraftReq CraftArgs(string payload)
			{
				string flat = SegKit.Squash(payload);
				string id = SegKit.Grab(flat, "\"(?:item_id|id)\":(\\d+)") ?? SegKit.Grab(flat, "\"(?:item_name|item|name)\":\"?(\\d+)\"?[,}]");
				string name = SegKit.Grab(payload, "\"(?:item_name|item|name)\"\\s*:\\s*\"([^\"]+)\"");
				if (name != null && id != null && name == id) name = null;
				int amount = SegKit.GrabInt(flat, "\"(?:amount|count)\":(\\d+)") ?? 1;
				return new CraftReq(id != null ? int.Parse(id) : -1, name ?? "", amount, flat.Contains("\"force\":true"));
			}

			// /recipe、/recipe_tree 共用:name / item / item_name / item_id / id,引号可有可无;没给回 null
			internal static string RecipeName(string payload) =>
				SegKit.Grab(payload ?? "", "\"(?:name|item|item_name|item_id|id)\"\\s*:\\s*\"?([^\",}]+?)\"?\\s*[,}]")?.Trim();

			internal readonly record struct TerrainReq(int Cx, int Cy, int W, int H);

			internal static TerrainReq TerrainArgs(string payload)
			{
				string flat = SegKit.Squash(payload);
				int Get(string key, string num, int fallback) => SegKit.GrabInt(flat, "\"" + key + "\":(" + num + ")") ?? fallback;
				return new TerrainReq(Get("cx", "-?\\d+", 0), Get("cy", "-?\\d+", 0), Get("w", "\\d+", 40), Get("h", "\\d+", 20));
			}

			// 所有 [x,y] 整数对(按出现顺序)
			internal static List<(int, int)> Cells(string flat) =>
				Rx.Matches(flat, "\\[\\s*(-?\\d+)\\s*,\\s*(-?\\d+)\\s*\\]").Select(m => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value))).ToList();
		}
		// #endregion SegParse
	}
}
