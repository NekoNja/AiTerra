using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using Terraria;
using Rx = System.Text.RegularExpressions.Regex;
using JKind = System.Text.Json.JsonValueKind;
using JDoc = System.Text.Json.JsonDocument;
using NvSnap = AiTerra.Nav.Game.NavSnapshot;
using NvRun = AiTerra.Nav.Game.NavRunner;
using NvPlan = AiTerra.Nav.Game.RoutePlanner;
using NvGExec = AiTerra.Nav.Game.GrappleExec;
using NvEdges = AiTerra.Nav.Core.EdgeGen;
using NvSprint = AiTerra.Nav.Core.HookSprintSim;
using NvGSim = AiTerra.Nav.Core.GrappleSim;
using NvLabel = AiTerra.Nav.Core.LabelSearch;
using DPlan = AiTerra.JevariaCombat.DodgePlanner;
using NvPrice = AiTerra.Nav.Core.PriceTableCost;
using NvJump = AiTerra.Nav.Core.JumpPrim;
using NvFlight = AiTerra.Nav.Game.HookSprintFlight;
using NvDig = AiTerra.Nav.Game.DigGuard;
using Tactics = AiTerra.Tactic.TacticBrain;

namespace AiTerra
{
	public partial class HttpServerSystem
	{
		// 路由第 3 段(/walk_place … /say)。认不出的路径回 null,Dispatch 去问第 4 段
		static (int Status, string Body)? RoutesC(string path, string payload, NameValueCollection query) => path switch
		{
			"/walk_place" => SegC.WalkPlaceStart(payload),
			"/walk_place_status" => SegKit.Reply(WalkPlace.StatusJson()),
			"/walk_place_stop" => SegKit.Reply(SegKit.Run(WalkPlace.Stop)),
			"/drop" => SegKit.Reply(DropDown.Start(out string dropWhy) ? "{\"accepted\":true,\"note\":\"poll /drop_status\"}" : SegKit.Refuse(dropWhy)),
			"/drop_status" => SegKit.Reply(DropDown.StatusJson()),
			"/drop_stop" => SegKit.Reply(SegKit.Run(DropDown.Stop)),
			"/settle" => SegC.SettleStart(payload),
			"/settle_status" => SegKit.Reply(SettleAt.StatusJson()),
			"/settle_stop" => SegKit.Reply(SegKit.Run(SettleAt.Stop)),
			"/hop_up" => SegC.HopUpStart(payload),
			"/hop_up_status" => SegKit.Reply(HopUp.StatusJson()),
			"/bridge_status" => SegKit.Reply(BridgeBuilder.StatusJson()),
			"/bridge_stop" => SegKit.Reply(SegKit.Run(BridgeBuilder.Stop)),
			"/rope_ladder_status" => SegKit.Reply(RopeLadder.StatusJson()),
			"/rope_ladder_stop" => SegKit.Reply(SegKit.Run(RopeLadder.Stop)),
			"/rope_down" => SegC.RopeDownStart(payload),
			"/hellevator" => SegC.Hellevator(payload),
			"/hellevator_status" => SegKit.Reply(SegC.HellevatorStatus()),
			"/hellevator_stop" => SegKit.Reply(SegKit.Run(() => { global::AiTerra.Hellevator.Stop(); HellAssist.Stop("叫停"); })),
			"/rope_down_status" => SegKit.Reply(RopeDown.StatusJson()),
			"/rope_down_stop" => SegKit.Reply(SegKit.Run(RopeDown.Stop)),
			"/fall_reset" => SegKit.Reply(SegKit.Run(FallWatch.Reset)),   // move_to 开工时清零,之后 /state.player.max_fall 是这段最大落差(格)
			"/place_at_status" => SegKit.Reply(PlaceAction.StatusJson()),
			"/place_at_stop" => SegKit.Reply(SegKit.Run(PlaceAction.Stop)),
			"/origin" => SegKit.Reply(SegC.Origin()),
			"/nav2/go" => SegC.Nav2Go(payload),
			"/nav2/status" => SegKit.Reply(NvRun.StatusJson(int.TryParse(query?["id"], out int navId) ? navId : null)),
			"/nav2/cancel" => SegKit.Reply(SegKit.Run(() => NvRun.CancelFromOutside())),
			"/nav_recede" => SegC.RecedeStart(payload),
			"/nav_recede_done" or "/nav_unlimited_done" => SegKit.Reply(RecedeDoneJson()),   // 老名字 nav_unlimited_done 是同一份结果
			"/nav_backend" => SegC.NavBackend(payload),
			"/nav_caps" => SegKit.Reply(SegC.NavCaps(payload)),
			"/broom_mode" => SegKit.Reply(SegC.BroomMode(payload)),
			"/hunt" => SegKit.Reply(SegC.Hunt(payload)),
			"/combat_tune" => SegKit.Reply(SegC.CombatTune(payload)),
			"/god_toggle" => SegKit.Reply(SegC.GodToggle()),
			"/fight_rec" => SegKit.Reply(SegC.FightRec(payload)),
			"/debug_invasion" => SegKit.Reply(SegC.DebugInvasion(payload)),
			"/nav_recede_stop" => SegKit.Reply(SegC.RecedeStop()),
			"/instruction" => SegKit.Reply(AgentChat.Instructions.TryDequeue(out var said) ? SegKit.Obj(SegKit.Str("instruction", said)) : "{\"instruction\":null}"),
			"/manual" => SegKit.Reply(SegC.ManualSwitch(payload)),
			"/combat" => SegKit.Reply(SegC.CombatSwitch(payload)),
			"/say" => SegC.Say(payload),
			_ => null,
		};

		static class SegC
		{
			static (int, string) Reply(string body, int status = 200) => (status, body);
			static string Inv(float f) => f.ToString(CultureInfo.InvariantCulture);

			// 走到 dest_x,路上目标格进了手长范围就把家具放上去。{"dest_x":N,"targets":[{"x":N,"y":N,"item":"木桌"},...]}
			internal static (int, string) WalkPlaceStart(string payload)
			{
				string flat = SegKit.Flat(payload);
				string dest = SegKit.Grab(flat, "\"dest_x\"\\s*:\\s*(-?\\d+)");
				var targets = SegParseC.Targets(flat);
				if (dest == null || targets.Count == 0)
					return Reply("{\"accepted\":false,\"reason\":\"bad_params\",\"usage\":\"POST /walk_place {dest_x, targets:[{x,y,item}]}\"}", 400);
				return Reply(WalkPlace.Start(int.Parse(dest), targets, out string why)
					? SegKit.Obj("\"accepted\":true", SegKit.Num("targets", targets.Count), SegKit.Lit("note", "poll /walk_place_status"))
					: SegKit.Refuse(why));
			}

			// 刹车停稳在某一列上(窄平台上不冲过头)
			internal static (int, string) SettleStart(string payload)
			{
				string col = SegKit.Grab(payload, "\"col\"\\s*:\\s*(-?\\d+)");
				if (col == null) return Reply("{\"accepted\":false,\"reason\":\"bad_params\",\"usage\":\"POST /settle {\\\"col\\\":2027}\"}", 400);
				return Reply(SettleAt.Start(int.Parse(col), out string why) ? "{\"accepted\":true,\"note\":\"poll /settle_status\"}" : SegKit.Refuse(why));
			}

			// 一直跳到站上指定的地面行(从绳上下到上面的平台)。col 不给 = int.MinValue(不限列)
			internal static (int, string) HopUpStart(string payload)
			{
				string row = SegKit.Grab(payload, "\"row\"\\s*:\\s*(-?\\d+)");
				string col = SegKit.Grab(payload, "\"col\"\\s*:\\s*(-?\\d+)");
				if (row == null) return Reply("{\"accepted\":false,\"reason\":\"bad_params\",\"usage\":\"POST /hop_up {\\\"row\\\":242,\\\"col\\\":2027}\"}", 400);
				int column = col != null ? int.Parse(col) : int.MinValue;
				return Reply(HopUp.Start(int.Parse(row), column, out string why) ? "{\"accepted\":true,\"note\":\"poll /hop_up_status\"}" : SegKit.Refuse(why));
			}

			// RopeLadder 反过来:从脚下往下挂绳、挖开两侧、顺绳爬到 goal_row。{item, goal_row, n, col}
			internal static (int, string) RopeDownStart(string payload)
			{
				string flat = SegKit.Flat(payload);
				string item = SegKit.ItemText(flat) ?? "绳";
				string goal = SegKit.Grab(flat, "\"goal_row\"\\s*:\\s*(-?\\d+)");
				string n = SegKit.Grab(flat, "\"n\"\\s*:\\s*(\\d+)");
				string col = SegKit.Grab(flat, "\"col\"\\s*:\\s*(-?\\d+)");
				if (goal == null) return Reply("{\"accepted\":false,\"reason\":\"need_goal_row\"}", 400);
				bool ok = RopeDown.Start(item, int.Parse(goal), n != null ? int.Parse(n) : 0, col != null ? int.Parse(col) : -1, out string why);
				return Reply(ok ? "{\"accepted\":true,\"note\":\"poll /rope_down_status\"}" : SegKit.Refuse(why));
			}

			// 地狱直通车:地表到地狱一条 3 格宽直井,中间那列一路挂绳(挖井、接绳、顺绳往下是 RopeDown 做的)。
			// 打断了再发就续上(井口记在兴趣点"地狱直通车"里)。整段解析、读地图、开工都在主线程(12-02 克 K7,见 Hellevator.HttpAnswer)。
			// {"help":true} 是帮队友挖(11-12 联机,Actions/HellAssist.cs;11-24 起和正常挖同一套:接绳、浇岩浆、插火把、补井壁),可带 goal_row
			internal static (int, string) Hellevator(string payload)
			{
				if (SegKit.SquashSafe(payload).Contains("\"help\":true")) return HellHelp(payload);
				return OnMain(() => global::AiTerra.Hellevator.HttpAnswer(payload ?? ""), out var answer, 3000)
					? answer : Reply("{\"ok\":false,\"accepted\":false,\"error\":\"game_busy\"}", 503);
			}

			static (int, string) HellHelp(string payload)
			{
				int goal = SegKit.GrabInt(payload ?? "", "\"goal_row\"\\s*:\\s*(-?\\d+)") ?? -1;
				// "" = 开工了;排不上主线程时是 null,按 game_busy 报
				OnMain(() => HellAssist.Start(out string w, goal) ? "" : w, out string refusal);
				if (refusal != "") return Reply(SegKit.Refuse(refusal ?? "game_busy"));
				string note = "帮挖和正常挖一样(接绳、浇岩浆、插火把、补井壁),结束推 task_done task=hell_help;进度看 /hellevator_status 的 help 字段";
				return Reply(SegKit.Obj("\"accepted\":true", "\"help\":true", SegKit.Str("note", note), SegKit.Raw("status", HellAssist.StatusJson())));
			}

			// 帮手(HellAssist)的状态并进 help 字段
			internal static string HellevatorStatus()
			{
				string own = global::AiTerra.Hellevator.StatusJson();
				return own.EndsWith("}") ? own.Substring(0, own.Length - 1) + ",\"help\":" + HellAssist.StatusJson() + "}" : own;
			}

			// 所有相对坐标的锚点格。人身体跨 2~3 列,哪列算数是条规则,所以让调用方先看见自己站哪格,屏幕上也高亮 5 秒。
			// surface/spawn 给 Python 的脱困判据算"地下多深";vel 给它判断停没停稳(跑着停会滑出到达框)
			internal static string Origin()
			{
				var me = Main.LocalPlayer;
				int cx = ActExecutor.OriginCx(me), cy = ActExecutor.OriginCy(me);
				PathVisSystem.SetTiles(new List<(int, int, Microsoft.Xna.Framework.Color)> { (cx, cy, new Microsoft.Xna.Framework.Color(0, 220, 255, 200)) }, ttlFrames: 300);
				static string Two(float a, float b) => "[" + a.ToString("0.##", CultureInfo.InvariantCulture) + "," + b.ToString("0.##", CultureInfo.InvariantCulture) + "]";
				return SegKit.Obj(SegKit.Num("cx", cx), SegKit.Num("cy", cy), SegKit.Num("surface", (int)Main.worldSurface),
					SegKit.Pair("spawn", Main.spawnTileX, Main.spawnTileY),
					SegKit.Raw("vel", Two(me.velocity.X, me.velocity.Y)), SegKit.Raw("pos", Two(me.position.X, me.position.Y)));
			}

			// 新导航:立刻回 id,结果查 /nav2/status
			internal static (int, string) Nav2Go(string payload)
			{
				string flat = SegKit.Squash(payload);
				string gx = SegKit.Grab(flat, "\"gx\":(-?\\d+)"), gy = SegKit.Grab(flat, "\"gy\":(-?\\d+)");
				if (gx == null || gy == null) return Reply("{\"ok\":false,\"reason\":\"bad_request\"}", 400);
				int job = NvRun.Go(int.Parse(gx), int.Parse(gy));
				NvRun.MarkTravel(job);
				return Reply(SegKit.Obj("\"ok\":true", SegKit.Num("id", job)));
			}

			// 滚动视界导航(和 K 键同一个引擎),结果查 /nav_recede_done。目标语义必须由调用方明说,不能隐式改写:
			// stand = 悬空格也要真站上去(盖房);reach = 够得着就行(开箱子);exact = 挖到那格;
			// snap = "点空中 = 去它下面的地"(10-31 起必须显式要:以前默认 snap,(3183,436) 被一路穿到地下 (3183,515),报 done 时人在地下);
			// 都没有 = Near。no_dig:这趟绝不挖,要挖才过得去就报 no_route
			internal static (int, string) RecedeStart(string payload)
			{
				string flat = SegKit.Squash(payload);
				string gx = SegKit.Grab(flat, "\"gx\":(-?\\d+)"), gy = SegKit.Grab(flat, "\"gy\":(-?\\d+)");
				if (gx == null || gy == null) return Reply("{\"ok\":false,\"reason\":\"bad_request\"}", 400);
				bool Has(string key) => Rx.IsMatch(flat, "\"" + key + "\":true");
				var mode = Has("stand") ? RecedingNav.Mode.Stand
					: Has("reach") ? RecedingNav.Mode.Reach
					: Has("exact") ? RecedingNav.Mode.Mine
					: Has("snap") ? RecedingNav.Mode.Snap
					: RecedingNav.Mode.Near;
				OnMain(() => { Harvest.Stop(); return true; }, out _);   // 要去别处了,采集别再抢人
				bool noDig = Has("no_dig");
				RecedingNav.Start(int.Parse(gx), int.Parse(gy), mode, resumable: true, noMine: noDig);
				return Reply(SegKit.Ok);
			}

			// 寻路开关。旧规划器 12-04 已删,只剩 nav2:{"nav2":false} 回 409;{"corridor":bool} 两级寻路(粗走廊分段),关了远目标一次规划到底
			internal static (int, string) NavBackend(string payload)
			{
				string flat = SegKit.SquashSafe(payload);
				if (flat.Contains("\"nav2\":false"))
					return Reply("{\"ok\":false,\"nav2\":true,\"reason\":\"old_planner_removed\",\"detail\":\"旧导航已删除,只有 nav2\"}", 409);
				bool want = flat.Contains("\"corridor\":false") ? false : flat.Contains("\"corridor\":true") || NvRun.CorridorAuto;
				if (want != NvRun.CorridorAuto)
				{
					NvRun.CorridorAuto = want;
					DiagLog.Write($"[nav] 两级寻路(走廊) {(want ? "开" : "关")}");
				}
				return Reply(SegKit.Obj("\"ok\":true", "\"nav2\":true", SegKit.Bool("corridor", NvRun.CorridorAuto)));
			}

			// 寻路能力开关(只影响规划时当有没有,不动装备)。{} 只看。各开关的来历:
			// wings/hook 11-07(关了翅膀摔落照 20 格上限算);slime 骑史莱姆鞍往上搭挖 11-14;water/lava 下水/岩浆模式 11-08(不避);
			// swim 游过深水 11-22;hot 不怕火块 11-16;pylon/mirror/mate 远路换乘 11-16;bonus 机动加分、hookchain 连钩、dash 冲刺 11-16;
			// hooksprint 钩跑 11-22(_water/_float/_air 细项);feather 羽落 11-25;hookdig 挂着挖 11-23;
			// hook_extra/grapple_edited/rope_dig/rope_first 12-01 地下寻路改造;build_pen/rope_pen 加罚重搜的罚(帧,12-01 默认 900/300);
			// ice 冰面刹车 12-01;slope_pull/hookdig_adapt/hookdig_spread/jump_hook 11-23;hookdig_jitter 测试用故意挂偏;
			// sprint_near/sprint_finish 近距离不钩跑/收尾距离 11-22;speedlog 逐帧速度曲线;bee 骑蜂 11-16;pillion 羽翼史莱姆 11-18;
			// broom 扫帚模式总开关 11-20;splice 走廊分段衔接 11-16;underground 地下格倍率 11-16;bomb 炸弹开路 11-22;
			// sand_swap 挖格前换掉头顶的沙 11-24;carry 带速起跳 11-23;dump 每次规划存现场(重启恢复关)
			internal static string NavCaps(string payload)
			{
				string nc = SegKit.SquashSafe(payload);
				void T(string key, Action<bool> set, bool trueFirst = false) => SegKit.Toggle(nc, key, set, trueFirst);
				// 正则取第一处 "key":true|false
				void First(string key, Action<bool> set) { if (SegKit.Grab(nc, "\"" + key + "\":(true|false)") is string v) set(v == "true"); }

				T("wings", v => NvSnap.UseWings = v);
				T("hook", v => NvSnap.UseHook = v);
				T("slime", v => NvSnap.UseSlime = v);
				T("water", v => NvSnap.WaterMode = v, trueFirst: true);
				T("swim", v => NvEdges.SwimOn = v);
				T("lava", v => NvSnap.LavaMode = v, trueFirst: true);
				T("hot", v => NvSnap.AvoidHot = v);
				T("pylon", v => PylonRoute.Enabled = v);
				T("mirror", v => PylonRoute.MirrorEnabled = v);
				T("mate", v => PylonRoute.MateEnabled = v);
				T("bonus", v => NvLabel.MoveBonusOn = v);
				T("hookchain", v => NvEdges.ChainGrapples = v);
				T("dash", v => NvSnap.UseDash = v);
				T("hooksprint", v => NvSprint.Enabled = v);
				T("hooksprint_water", v => NvSprint.WaterCross = v);
				T("feather", v => FeatherControl.Slow = v, trueFirst: true);
				T("hooksprint_float", v => NvSprint.Float = v);
				T("hooksprint_air", v => NvSprint.AirOnly = v);
				First("hookdig", v => NvEdges.HookDig = v);
				First("hook_extra", v => NvGSim.ReleaseExtraJumps = v);
				First("grapple_edited", v => NvEdges.GrappleAfterEdits = v);
				First("rope_dig", v => NvEdges.RopeDig = v);
				string buildPen = SegKit.Grab(nc, "\"build_pen\":([0-9]+)"), ropePen = SegKit.Grab(nc, "\"rope_pen\":([0-9]+)");
				if (buildPen != null || ropePen != null)
				{
					var cur = NvPlan.RefinePrices ?? NvPrice.MidBuildPenalty;
					NvPlan.RefinePrices = cur with
					{
						PerBlockPlaced = buildPen != null ? float.Parse(buildPen) : cur.PerBlockPlaced,
						PerRopeLine = ropePen != null ? float.Parse(ropePen) : cur.PerRopeLine
					};
				}
				First("ice", v => NvJump.CheckIce = v);
				First("rope_first", v => NvPlan.RopeFirst = v);
				First("slope_pull", v => NvGSim.SlopePull = v);
				First("hookdig_adapt", v => NvGExec.AdaptHangDig = v);
				First("hookdig_spread", v => NvEdges.HookDigSpread = v);
				First("jump_hook", v => NvEdges.JumpHooks = v);
				if (SegKit.Grab(nc, "\"hookdig_jitter\":(-?[0-9]+(?:\\.[0-9]+)?)") is string jitter)
					NvGExec.DebugDigAimJitterY = float.Parse(jitter, CultureInfo.InvariantCulture);
				if (SegKit.Grab(nc, "\"sprint_near\":([0-9]+)") is string near && int.TryParse(near, out int nearCols))
					NvRun.SprintNearCols = Math.Clamp(nearCols, 0, 60);
				if (SegKit.Grab(nc, "\"sprint_finish\":([0-9]+)") is string finish && int.TryParse(finish, out int finishTiles))
					NvFlight.FinishNearTiles = Math.Clamp(finishTiles, 2, 30);
				T("speedlog", v => NvRun.SpeedLog = v, trueFirst: true);
				T("bee", v => NvSnap.UseBee = v);
				T("pillion", v => NvSnap.UsePillion = v);
				T("pillion", v => NvSnap.UsePillion = v);   // 以前这条写了两遍,照样两遍
				T("broom", v => NvSnap.UseBroom = v);
				T("splice", v => NvRun.SpliceOn = v);
				if (SegKit.Grab(nc, "\"underground\":([0-9.]+)") is string ug && float.TryParse(ug, NumberStyles.Float, CultureInfo.InvariantCulture, out float factor))
					NvRun.UndergroundFactor = Math.Clamp(factor, 1f, 5f);
				T("bomb", v => NavBlast.Enabled = v);
				T("sand_swap", v => NvRun.SandSwapEnabled = v);
				T("carry", v => NvLabel.CarryJumps = v);
				T("dump", v => NvPlan.DumpAll = v, trueFirst: true);

				string caps = "";
				OnMain(() => { caps = ProfileFields(); return ""; }, out _);
				var flags = new (string, bool)[]
				{
					("feather", FeatherControl.Slow), ("wings", NvSnap.UseWings), ("hook", NvSnap.UseHook), ("slime", NvSnap.UseSlime),
					("water", NvSnap.WaterMode), ("swim", NvEdges.SwimOn), ("lava", NvSnap.LavaMode), ("hot", NvSnap.AvoidHot),
					("pylon", PylonRoute.Enabled), ("mirror", PylonRoute.MirrorEnabled), ("mate", PylonRoute.MateEnabled), ("bonus", NvLabel.MoveBonusOn),
					("dash", NvSnap.UseDash), ("bee", NvSnap.UseBee), ("broom", NvSnap.UseBroom), ("splice", NvRun.SpliceOn),
					("hookchain", NvEdges.ChainGrapples), ("hooksprint", NvSprint.Enabled), ("hooksprint_air", NvSprint.AirOnly), ("hooksprint_float", NvSprint.Float),
					("hooksprint_water", NvSprint.WaterCross), ("speedlog", NvRun.SpeedLog), ("hookdig", NvEdges.HookDig), ("slope_pull", NvGSim.SlopePull),
					("hookdig_adapt", NvGExec.AdaptHangDig), ("hookdig_spread", NvEdges.HookDigSpread), ("jump_hook", NvEdges.JumpHooks), ("hook_extra", NvGSim.ReleaseExtraJumps),
					("grapple_edited", NvEdges.GrappleAfterEdits), ("rope_dig", NvEdges.RopeDig), ("rope_first", NvPlan.RopeFirst), ("ice", NvJump.CheckIce),
				};
				var fields = new List<string> { "\"ok\":true" };
				fields.AddRange(flags.Select(f => SegKit.Bool(f.Item1, f.Item2)));
				fields.Add(SegKit.Raw("build_pen", (NvPlan.RefinePrices?.PerBlockPlaced ?? 0).ToString()));
				fields.Add(SegKit.Raw("rope_pen", (NvPlan.RefinePrices?.PerRopeLine ?? 0).ToString()));
				fields.Add(SegKit.Num("sprint_near", NvRun.SprintNearCols));
				fields.Add(SegKit.Num("sprint_finish", NvFlight.FinishNearTiles));
				fields.Add(SegKit.Raw("underground", NvRun.UndergroundFactor.ToString("0.##", CultureInfo.InvariantCulture)));
				fields.Add(SegKit.Bool("bomb", NavBlast.Enabled));
				fields.Add(SegKit.Bool("dump", NvPlan.DumpAll));
				return "{" + string.Join(",", fields) + caps + "}";
			}

			// 本机角色的移动参数(只读,主线程上取)。数字格式跟着当前区域设置走,和以前一样
			static string ProfileFields()
			{
				var me = Main.LocalPlayer;
				var p = NvSnap.ProfileOf(me);
				float fatigue = NvSnap.BeeFatigue(me);
				string B(bool b) => b ? "true" : "false";
				string[] parts =
				{
					$"\"jump_speed\":{p.JumpSpeed:0.##}", $"\"jump_ticks\":{p.JumpHeightTicks}", $"\"height_px\":{p.HeightPx}", $"\"run\":{p.MaxRunSpeed:0.##}",
					$"\"mounted\":{B(me.mount.Active)}", $"\"wing_time\":{p.WingTimeMax}", $"\"hook_range_px\":{p.HookRangePx:0}", $"\"hook_pull\":{p.HookPullSpeed:0.#}",
					$"\"hook_shoot\":{p.HookShootSpeed:0.#}", $"\"hook_size\":{p.HookSizePx:0}", $"\"hook_chain\":\"{p.HookChain}\"", $"\"dash_speed\":{p.DashSpeed:0.#}",
					$"\"extra_jump_ticks\":{p.ExtraJumpTicks}", $"\"extra_jump_run\":{p.ExtraJumpRunMult:0.##}", $"\"grapple_jump_145\":{B(p.GrappleJump145)}",
					$"\"hook_sprint_ok\":{B(NvSprint.Usable(p))}", $"\"bee_fly\":{p.BeeFlyTicks}", $"\"bee_fatigue\":{fatigue:0.#}",
					$"\"wing_run\":{p.WingRunSpeed:0.##}", $"\"wing_accel\":{p.WingAccelMult:0.##}", $"\"wing_max_rise\":{p.WingMaxRiseMult:0.###}",
				};
				return "," + string.Join(",", parts);
			}

			// 女巫扫帚模式(11-20):on = 总开关(同 /nav_caps broom),combat = 走位骑着打,hunt = 狩猎/巡逻骑着直飞。不给参数只看;重启回全开
			internal static string BroomMode(string payload)
			{
				string flat = SegKit.SquashSafe(payload);
				SegKit.Toggle(flat, "on", v => NvSnap.UseBroom = v);
				SegKit.Toggle(flat, "combat", v => BroomRide.Combat = v);
				SegKit.Toggle(flat, "hunt", v => BroomRide.Hunt = v);
				string status = "";
				OnMain(() => { status = BroomRide.Status(); return ""; }, out _);
				return SegKit.Obj("\"ok\":true", SegKit.Raw("broom", status.Length > 0 ? status : "{}"));
			}

			// 狩猎参数里 JSON 那部分(定点狩猎的中心、点名的怪/物品、按墙、打到什么为止)
			sealed class HuntReq
			{
				public bool Center;
				public int? Cx, Cy;
				public List<string> Npcs, Want, Prio;
				public bool? WantOnly;
				public string StandWall, UntilName;
				public int UntilCount = 1;
				public bool UntilOff;
			}

			static List<string> TextList(System.Text.Json.JsonElement el)
			{
				var list = new List<string>();
				if (el.ValueKind == JKind.Array) list.AddRange(el.EnumerateArray().Select(e => e.ValueKind == JKind.String ? e.GetString() : e.GetRawText()));
				else if (el.ValueKind == JKind.String) list.Add(el.GetString());
				else if (el.ValueKind == JKind.Number) list.Add(el.GetRawText());
				return list;
			}

			static string TextOf(System.Text.Json.JsonElement el) => el.ValueKind == JKind.String ? el.GetString() : el.GetRawText();

			// 定点狩猎(11-26,Jev/Fight/HuntAnchor.cs):center = "here" | [x,y] | {"x":..,"y":..}("off" 不算),没有 center 时也认 gx/gy。
			// target_npcs / want_items / priority_npcs(11-26,HuntPriority.cs)/ want_only / stand_wall(HuntWall.cs)/
			// until_item = {"name"|"item":..,"count":N} | "名字" | "off" / "" / null / false。坏 JSON 当没给;类型不对(比如 center 里不是数)照旧抛
			static HuntReq HuntArgs(string payload)
			{
				var q = new HuntReq();
				try
				{
					using var doc = JDoc.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
					var root = doc.RootElement;
					if (root.ValueKind != JKind.Object) return q;
					void At(System.Text.Json.JsonElement x, System.Text.Json.JsonElement y) { q.Center = true; q.Cx = (int)x.GetDouble(); q.Cy = (int)y.GetDouble(); }
					if (root.TryGetProperty("center", out var c))
					{
						switch (c.ValueKind)
						{
							case JKind.String: if ((c.GetString() ?? "") != "off") q.Center = true; break;
							case JKind.Array when c.GetArrayLength() >= 2: At(c[0], c[1]); break;
							case JKind.Object when c.TryGetProperty("x", out var cx) && c.TryGetProperty("y", out var cy): At(cx, cy); break;
						}
					}
					else if (root.TryGetProperty("gx", out var gx) && root.TryGetProperty("gy", out var gy) && gx.ValueKind == JKind.Number) At(gx, gy);
					if (root.TryGetProperty("target_npcs", out var npcs)) q.Npcs = TextList(npcs);
					if (root.TryGetProperty("want_items", out var want)) q.Want = TextList(want);
					if (root.TryGetProperty("priority_npcs", out var prio)) q.Prio = TextList(prio);
					if (root.TryGetProperty("want_only", out var wo) && wo.ValueKind is JKind.True or JKind.False) q.WantOnly = wo.ValueKind == JKind.True;
					if (root.TryGetProperty("stand_wall", out var sw)) q.StandWall = TextOf(sw);
					if (root.TryGetProperty("until_item", out var until))
					{
						if (until.ValueKind == JKind.Object)
						{
							if (until.TryGetProperty("name", out var un) || until.TryGetProperty("item", out un)) q.UntilName = TextOf(un);
							if (until.TryGetProperty("count", out var uc) && uc.ValueKind == JKind.Number) q.UntilCount = uc.GetInt32();
						}
						else if (until.ValueKind == JKind.String)
						{
							string s = until.GetString() ?? "";
							if (s is "off" or "") q.UntilOff = true; else q.UntilName = s;
						}
						else if (until.ValueKind is JKind.Null or JKind.False) q.UntilOff = true;
					}
				}
				catch (System.Text.Json.JsonException) { }
				return q;
			}

			// 狩猎模式(11-07):附近没怪就寻路去找最近的。{"on":bool,"radius":N};{} 只看。
			// 地下狩猎(11-19):{"dig":true} 或 mode underground 开,dig_cap 每只最多挖几格,禁挖区半径 home/npc/pylon/shimmer/blueprint/shaft(只管狩猎发的寻路)。
			// 定点狩猎(11-26):mode anchor 或给 center;soft/chase(可分 _x/_y)、metric box|euclid、back;默认挖、开狩猎({"on":false} 只设不开)。
			// range spawn|radius(11-23 默认按原版刷怪框,margin 外扩);climb_rows;skip_thin_ice;event_surface(11-27 地表事件时不往深处追);
			// retreat_*(12-01 脱战,HuntRetreat.cs:比例或百分数)、clear/clear_cap1/2(12-01 清场,HuntClear.cs);
			// walls(11-20 只打某种墙上的怪)、patrol、event_first。名字认不出就整条不生效,免得半径改了中心没设
			internal static string Hunt(string payload)
			{
				string hb = SegKit.SquashSafe(payload);
				bool Has(string lit) => hb.Contains(lit);
				int? HInt(string key) => SegKit.GrabInt(hb, "\"" + key + "\":(\\d+)");
				float? HFrac(string key)
				{
					string s = SegKit.Grab(hb, "\"" + key + "\":(\\d+(?:\\.\\d+)?)");
					if (s == null || !float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) return null;
					return Math.Clamp(f > 1f ? f / 100f : f, 0f, 1f);
				}
				void Clamped(string key, int lo, int hi, Action<int> set) { if (HInt(key) is int v) set(Math.Clamp(v, lo, hi)); }

				bool anchorMode = Has("\"mode\":\"anchor\"");
				bool anchorOff = Has("\"anchor\":false") || Has("\"center\":\"off\"") || Has("\"mode\":\"underground\"") || Has("\"mode\":\"normal\"");
				var q = HuntArgs(payload);
				string err = null;
				int untilItem = 0;
				if (q.UntilName != null)
				{
					untilItem = int.TryParse(q.UntilName, out int n) ? n : Math.Max(0, ResolveItemName(q.UntilName));
					if (untilItem <= 0) err = "unknown_item(" + q.UntilName + ")";
				}
				string status = "", centerJson = "";
				bool IsWallWord(string w) => w.Trim().ToLowerInvariant() is "" or "auto" or "off" or "none";
				void StandWall() { if (HuntMode.SetStandWall(q.StandWall) is string e) err = e; }

				string Apply()
				{
					err ??= HuntMode.ValidateNames(q.Npcs, q.Prio, q.Want);
					if (err == null && q.StandWall != null && !IsWallWord(q.StandWall) && !Farm.ParseWalls(q.StandWall.Trim(), out _, out _))
						err = "unknown_wall(" + q.StandWall + ")";
					if (err == null && q.Npcs != null && HuntMode.SetOnly(q.Npcs) is string onlyErr) err = onlyErr;
					if (err != null) { status = HuntMode.Status(); return ""; }
					HuntMode.SetPriorityNpcs(q.Prio);
					HuntMode.SetWantItems(q.Want, Main.LocalPlayer);
					if (q.WantOnly is bool only) HuntMode.SetWantOnly(only);
					bool anchored = anchorMode || q.Center;
					if (q.StandWall != null && !anchored) StandWall();
					// 定点狩猎的半径先设,SetAnchor 写日志要用
					Clamped("soft", 10, 1000, v => HuntMode.SoftX = HuntMode.SoftY = v);
					Clamped("chase", 0, 500, v => HuntMode.ChaseX = HuntMode.ChaseY = v);
					Clamped("soft_x", 10, 1000, v => HuntMode.SoftX = v);
					Clamped("soft_y", 10, 1000, v => HuntMode.SoftY = v);
					Clamped("chase_x", 0, 500, v => HuntMode.ChaseX = v);
					Clamped("chase_y", 0, 500, v => HuntMode.ChaseY = v);
					Clamped("back", 0, 1000, v => HuntMode.BackCells = v);
					if (Has("\"metric\":\"box\"")) HuntMode.AnchorBoxMetric = true;
					if (Has("\"metric\":\"euclid\"")) HuntMode.AnchorBoxMetric = false;
					var me = Main.LocalPlayer;
					if (q.UntilOff) HuntMode.SetUntil(me, 0, 1);
					else if (untilItem > 0) HuntMode.SetUntil(me, untilItem, q.UntilCount);
					if (anchorOff && !anchorMode) HuntMode.ClearAnchor("请求关掉");
					if (anchored && err == null && me != null && me.active)
					{
						HuntMode.SetAnchor(me, q.Cx, q.Cy);
						var used = HuntMode.AnchorCenter;
						centerJson = "," + SegKit.Pair("center_used", used.X, used.Y) + ",\"center_from\":\"" + HuntMode.CenterFrom + "\""
							+ (HuntMode.CenterPrev is Microsoft.Xna.Framework.Point prev ? "," + SegKit.Pair("center_prev", prev.X, prev.Y) : "");
						if (q.StandWall != null) StandWall();
						// 定点 = 地下狩猎 + 中心点:默认挖、默认开
						if (!Has("\"dig\":false")) HuntMode.SetDig(true);
						if (!Has("\"on\":false")) HuntMode.SetOn(true);
					}
					Clamped("radius", 10, 300, v => HuntMode.RadiusCells = v);
					// 11-23 起默认按原版刷怪框找怪;"radius" 才回到旧的"半径圆 + 上下 25 行"(肥鱼习惯带 radius:100,只给 radius 不切模式)
					if (Has("\"range\":\"spawn\"")) HuntMode.SpawnRange = true;
					if (Has("\"range\":\"radius\"")) HuntMode.SpawnRange = false;
					Clamped("margin", 0, 60, v => HuntMode.RangeMarginCells = v);
					// 没钩爪时头顶几行以上、又超挖格额度的怪不挑(0 = 不按往上爬跳过)
					Clamped("climb_rows", 0, 200, v => HuntMode.ClimbRows = v);
					SegKit.Toggle(hb, "skip_thin_ice", v => HuntMode.SkipThinIce = v, trueFirst: true);
					SegKit.Toggle(hb, "event_surface", v => HuntMode.EventSurfaceOnly = v);
					Clamped("dig_cap", 1, 400, v => HuntMode.DigCapCells = v);
					if (HFrac("retreat_hp") is float rhp) HuntMode.RetreatHp = rhp;
					if (HFrac("resume_hp") is float rsh) HuntMode.ResumeHp = rsh;
					Clamped("retreat_crowd", 0, 100, v => HuntMode.RetreatCrowd = v);
					Clamped("retreat_seconds", 0, 170, v => HuntMode.RetreatSeconds = v);
					SegKit.Toggle(hb, "retreat", v => HuntMode.RetreatOn = v);
					SegKit.Toggle(hb, "clear", v => HuntMode.ClearOn = v);
					Clamped("clear_cap1", 10, 400, v => HuntMode.ClearCap1 = v);
					Clamped("clear_cap2", 10, 600, v => HuntMode.ClearCap2 = v);
					// 禁挖区:床/出生点外圈、核心圈(整圈禁挖)、床下多少行以外放行(12-01 清单 11)、NPC 家、晶塔、微光、蓝图外扩、竖井左右
					Clamped("home_radius", 0, 1000, v => NvDig.HomeRadius = v);
					Clamped("home_core", 0, 1000, v => NvDig.HomeCoreRadius = v);
					Clamped("home_free_below", 0, 1000, v => NvDig.HomeFreeBelow = v);
					Clamped("npc_radius", 0, 200, v => NvDig.NpcHomeRadius = v);
					Clamped("pylon_radius", 0, 200, v => NvDig.PylonRadius = v);
					Clamped("shimmer_radius", 0, 100, v => NvDig.ShimmerRadius = v);
					Clamped("blueprint_margin", 0, 50, v => NvDig.BlueprintMargin = v);
					Clamped("shaft_margin", 0, 50, v => NvDig.ShaftMargin = v);
					if (Has("\"dig\":true") || Has("\"mode\":\"underground\"")) HuntMode.SetDig(true);
					if (Has("\"dig\":false") || Has("\"mode\":\"normal\"")) HuntMode.SetDig(false);
					// walls:"temple"|"dungeon"|"brick"|墙 id|WallID 名|"off";附近没有就在这片墙里巡逻(patrol:false 关)
					var walls = Rx.Match(payload ?? "", "\"walls\"\\s*:\\s*(?:\"([^\"]*)\"|(\\d+))");
					if (walls.Success && HuntMode.SetWalls(walls.Groups[1].Success ? walls.Groups[1].Value : walls.Groups[2].Value) is string wallErr) err = wallErr;
					SegKit.Toggle(hb, "patrol", v => HuntMode.Patrol = v);
					SegKit.Toggle(hb, "event_first", v => HuntMode.EventFirst = v);
					SegKit.Toggle(hb, "on", HuntMode.SetOn, trueFirst: true);
					status = HuntMode.Status();
					return "";
				}
				OnMain(Apply, out _);
				return err != null
					? "{\"ok\":false,\"error\":\"" + JsonEscPublic(err) + "\",\"hunt\":" + status + "}"
					: "{\"ok\":true" + centerJson + ",\"hunt\":" + status + "}";
			}

			// 战斗对照开关(默认都开,重启恢复)。{} 只看,另回各武器实测每下伤害(shot_per_use)。
			// 11-07 走位:rush 快怪提前接管、topspeed 追人用最近最快速度、rangedgate 远程更强时不贴怪;11-17 buildshare 建场地时轮流用手;
			// 11-18 lowhp/hittable/reach_plan/reach_rule;11-20 fishron_zone;11-28 G4 boss_lock(_all)/cultist_pull;
			// 12-01 boss_adds/scythe_wall/auto_site/box_zone/pit_return;11-27 rainbow_field(场地技能表里彩虹枪那项,主线程改);
			// 11-22 dmg_aware;11-23 hook_model old|nav、mana_v2/mana_sick_ticks、macro/macro_w、tactic off|shadow|on、fight_zone/mana_potion;
			// 11-22 whip_swap 0/1/2、skull_main;11-26 engage/guided(_release/_trace);11-30 grenade/grenade_keep;
			// tail_ticks 接续检查帧数(0 = 默认 30);11-12 白天女皇对照 emp_*、lance_far;12-01 eye_model/king_model/legend_margin + LegendTune。
			// 数字参数格式不对会抛(以前也是),前面的开关已经生效,所以顺序要和以前一样
			internal static string CombatTune(string payload)
			{
				string ct = SegKit.SquashSafe(payload);
				void T(string key, Action<bool> set, bool trueFirst = false) => SegKit.Toggle(ct, key, set, trueFirst);
				void Num(string key, string digits, Action<string> set) { if (SegKit.Grab(ct, "\"" + key + "\":(" + digits + ")") is string s) set(s); }
				float F(string s) => float.Parse(s, CultureInfo.InvariantCulture);

				T("rush", v => Dodge.RushTakeover = v);
				T("topspeed", v => DPlan.UseTopSpeed = v);
				T("rangedgate", v => Combat.RangedGate = v);
				T("buildshare", v => Combat.BuildShareOn = v);
				T("lowhp", v => Combat.LowHpFirst = v);
				T("hittable", v => Combat.HittableFirst = v);
				T("reach_plan", v => Dodge.ReachPlanOn = v);
				T("regroup_eager", v => BossRegroup.Eager = v);
				T("fishron_zone", v => Dodge.SetFishronOcean(v));
				T("boss_lock", v => Combat.BossLockOn = v);
				T("boss_lock_all", v => Combat.BossLockAll = v);
				T("cultist_pull", v => CultistPull.Enabled = v);
				T("boss_adds", v => Combat.BossAddsFirst = v);
				T("scythe_wall", v => Combat.ScytheThroughWall = v);
				T("auto_site", v => Dodge.AutoSite = v);
				T("box_zone", v => DPlan.BoxZone = v);
				T("pit_return", v => Dodge.PitReturnOn = v);
				if (ct.Contains("\"rainbow_field\":false") || ct.Contains("\"rainbow_field\":true"))
				{
					bool rainbow = ct.Contains("\"rainbow_field\":true");
					OnMain(() => { FieldSkills.EnsureBound(Main.LocalPlayer); FieldSkills.Reload(); FieldSkills.SetRainbowCompat(rainbow); return ""; }, out _);
				}
				Num("reach_frac", "[0-9.]+", s => Dodge.NoAggroReachFrac = F(s));
				Num("reach_rule", "[0-9.]+", s => Dodge.ReachRuleWeight = F(s));
				Num("reach_w", "[0-9.]+", s => DPlan.WReach = F(s));
				T("yieldratio", v => Arena.YieldRatioOn = v);
				T("proj", v => Dodge.ProjectileTakeover = v);
				T("dmg_aware", v => DPlan.DamageAware = v);
				if (ct.Contains("\"hook_model\":\"old\"")) DPlan.HookModelNav = false;
				if (ct.Contains("\"hook_model\":\"nav\"")) DPlan.HookModelNav = true;
				T("mana_v2", v => Port145Compat.ManaV2Aware = v);
				Num("mana_sick_ticks", "\\d+", s => Combat.ManaSickDrinkTicks = int.Parse(s));
				T("macro", v => DPlan.MacroOn = v, trueFirst: true);
				Num("macro_w", "[0-9.]+", s => DPlan.WMacro = F(s));
				foreach (var (word, mode) in new[] { ("off", Tactics.TacticMode.Off), ("shadow", Tactics.TacticMode.Shadow), ("on", Tactics.TacticMode.On) })
					if (ct.Contains("\"tactic\":\"" + word + "\"")) Tactics.Mode = mode;
				Num("hook_lag", "-?\\d+", s => DPlan.HookLatchLag = int.Parse(s));
				Num("whip_swap", "[0-2]", s => WhipSwap.Mode = int.Parse(s));
				T("engage", v => EngageBand.On = v);
				T("guided", v => GuidedShot.On = v);
				Num("guided_release", "\\d+", s => GuidedShot.ReleaseAfterHits = int.Parse(s));
				Num("guided_trace", "[0-9]+", s => GuidedShot.TraceFrames = int.Parse(s));
				T("skull_main", v => Port145Weapons.SkullBookMain = v);
				T("grenade", v => Grenades.On = v);
				Num("grenade_keep", "\\d+", s => Grenades.Keep = int.Parse(s));
				T("fight_zone", v => DPlan.FightZone = v);
				T("mana_potion", v => Combat.BossManaPotion = v);
				T("wide", v => Dodge.WideClearance = v);
				Num("tail_ticks", "\\d+", s => { int t = int.Parse(s); DPlan.TailTicksOverride = t > 0 ? t : -1; });
				T("emp_sun", v => Dodge.EmpSunOn = v);
				T("emp_lance", v => Dodge.EmpLanceOn = v);
				T("emp_bolt", v => Dodge.EmpBoltOn = v);
				T("emp_spot", v => Dodge.EmpLanceSpotOn = v);
				T("emp_night", v => Dodge.EmpRulesAtNight = v);
				T("emp_god", v => EmpressTestGod.On = v);
				T("test_god", v => EmpressTestGod.AnyBoss = v);
				T("rescue_carry", v => DPlan.RescueCarryOn = v);
				T("lance_far", v => DPlan.LanceFarView = v);
				T("eye_model", v => DPlan.EyeModel = v);
				T("king_model", v => DPlan.KingModel = v);
				T("legend_margin", v => DPlan.LegendMargin = v);
				DPlan.LegendTune(ct);
				Num("emp_weight", "[0-9.]+", s => Dodge.EmpressRuleWeight = F(s));
				Num("sun_cells", "\\d+", s => Dodge.SunSafeCells = int.Parse(s));
				Num("spot_speed", "[0-9.]+", s => Dodge.SpotSpeed = F(s));
				Num("spot_margin", "[0-9.]+", s => Dodge.SpotMargin = F(s));

				string ledger = "";
				OnMain(() => { ledger = ShotLedger.Dump(); return ""; }, out _);
				string B(string key, bool on) => SegKit.Bool(key, on);
				return SegKit.Obj("\"ok\":true",
					B("rush", Dodge.RushTakeover), B("topspeed", DPlan.UseTopSpeed), B("engage", EngageBand.On), B("guided", GuidedShot.On),
					SegKit.Num("whip_swap", WhipSwap.Mode), B("rainbow_field", FieldSkills.Active(Terraria.ID.ItemID.RainbowGun)),
					B("rangedgate", Combat.RangedGate), B("buildshare", Combat.BuildShareOn), B("lowhp", Combat.LowHpFirst), B("hittable", Combat.HittableFirst),
					B("reach_plan", Dodge.ReachPlanOn), SegKit.Raw("reach_rule", Inv(Dodge.ReachRuleWeight)), SegKit.Raw("reach_w", Inv(DPlan.WReach)),
					B("yieldratio", Arena.YieldRatioOn), B("boss_lock", Combat.BossLockOn), B("boss_lock_all", Combat.BossLockAll), B("cultist_pull", CultistPull.Enabled),
					B("boss_adds", Combat.BossAddsFirst), B("scythe_wall", Combat.ScytheThroughWall), B("auto_site", Dodge.AutoSite),
					B("dmg_aware", DPlan.DamageAware),
					B("proj", Dodge.ProjectileTakeover), B("wide", Dodge.WideClearance), SegKit.Num("tail_ticks", DPlan.TailTicksOverride),
					B("emp_sun", Dodge.EmpSunOn), B("emp_lance", Dodge.EmpLanceOn), B("emp_bolt", Dodge.EmpBoltOn), B("emp_spot", Dodge.EmpLanceSpotOn),
					B("emp_night", Dodge.EmpRulesAtNight), B("emp_god", EmpressTestGod.On), B("test_god", EmpressTestGod.AnyBoss), B("rescue_carry", DPlan.RescueCarryOn),
					SegKit.Raw("emp_weight", Inv(Dodge.EmpressRuleWeight)), SegKit.Num("sun_cells", Dodge.SunSafeCells),
					SegKit.Raw("spot_speed", Inv(Dodge.SpotSpeed)), SegKit.Raw("spot_margin", Inv(Dodge.SpotMargin)), B("lance_far", DPlan.LanceFarView),
					SegKit.Str("shot_per_use", ledger), SegKit.Raw("legend", DPlan.LegendJson()));
			}

			// 测试用:和真人客户端聊天里 /god 同一个开关(Infra/GodMode.cs),要配 AITERRA_FORCE_HUMAN=1 才有意义
			internal static string GodToggle()
			{
				string reply = "";
				OnMain(() => { reply = GodMode.Toggle(); return ""; }, out _);
				return SegKit.Obj("\"ok\":true", SegKit.Bool("on", GodMode.On), SegKit.Bool("can_automate", AgentNetwork.CanAutomate), SegKit.Str("reply", reply));
			}

			// 战斗录像(12-01,Infra/FightRecorder.cs):{"mode":"off|boss|all"} 改开关(不存档,重启回 boss);{} 只看。
			// {"clear":true} 测试用、只许单机:两场之间把敌怪(不含城镇 NPC)和敌方弹幕清掉,免得残余混进下一场录像
			internal static string FightRec(string payload)
			{
				string flat = SegKit.SquashSafe(payload);
				foreach (var (word, mode) in new[] { ("off", FightRecorder.RecMode.Off), ("boss", FightRecorder.RecMode.Boss), ("all", FightRecorder.RecMode.All) })
					if (flat.Contains("\"mode\":\"" + word + "\"")) FightRecorder.Mode = mode;
				int cleared = -1;
				if (flat.Contains("\"clear\":true"))
					OnMain(() =>
					{
						if (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer) return "";
						cleared = 0;
						foreach (var npc in Main.npc.Take(Main.maxNPCs).Where(n => n != null && n.active && !n.friendly && !n.townNPC && n.lifeMax > 5))
						{
							npc.active = false;
							npc.life = 0;
							cleared++;
						}
						foreach (var shot in Main.projectile.Take(Main.maxProjectiles).Where(pr => pr != null && pr.active && pr.hostile)) shot.Kill();
						return "";
					}, out _);
				var files = FightRecorder.Recent();
				return SegKit.Obj("\"ok\":true", SegKit.Lit("mode", FightRecorder.Mode.ToString().ToLowerInvariant()), SegKit.Bool("recording", FightRecorder.Recording),
					SegKit.Num("cleared", cleared), SegKit.Str("last", FightRecorder.LastPath), SegKit.Raw("files", "[" + string.Join(",", files.Select(f => "\"" + JsonEsc(f) + "\"")) + "]"));
			}

			// 只给离线测试用(测走位躲入侵):{"type":"goblin"|"pirate"|"martian"} 开一场并让它立刻到出生点;{"stop":true} 结束;{"status":true} 看。
			// 不写进 DSH 手册,直播里不要用
			internal static string DebugInvasion(string payload)
			{
				string flat = SegKit.SquashSafe(payload);
				string res = "";
				OnMain(() =>
				{
					if (flat.Contains("\"stop\":true"))
					{
						Main.invasionType = 0;
						Main.invasionSize = 0;
						res = "stopped";
					}
					else if (flat.Contains("\"status\":true"))
						res = $"type={Main.invasionType} left={Main.invasionSize} start={Main.invasionSizeStart} x={Main.invasionX:0}";
					else
					{
						int type = flat.Contains("pirate") ? Terraria.ID.InvasionID.PirateInvasion
							: flat.Contains("martian") ? Terraria.ID.InvasionID.MartianMadness
							: Terraria.ID.InvasionID.GoblinArmy;
						Main.invasionDelay = 0;
						Main.StartInvasion(type);
						if (Main.invasionType != 0) Main.invasionX = Main.spawnTileX;
						res = $"type={Main.invasionType} size={Main.invasionSize} x={Main.invasionX:0} spawn={Main.spawnTileX}";
					}
					return "";
				}, out _);
				return SegKit.Obj("\"ok\":true", SegKit.Str("invasion", res));
			}

			internal static string RecedeStop()
			{
				RecedingNav.Stop();
				OnMain(() => { PylonRoute.Stop("nav_recede_stop"); return true; }, out _);
				return SegKit.Ok;
			}

			// 外部"转人工":Manual.On 时 Combat.Tick / Dodge.Tick 第一行就 return。键盘注入对 Terraria 无效(Raw Input),只能开 HTTP 口切
			internal static string ManualSwitch(string payload)
			{
				bool on = Rx.IsMatch(payload, "\"on\"\\s*:\\s*true");
				Manual.On = on;
				DiagLog.Write($"[manual] http -> {(on ? "人工" : "自动")}");
				return SegKit.Obj("\"ok\":true", SegKit.Bool("manual", Manual.On));
			}

			// 攻击层单独开关(10-30 用户:拿到星怒前清怪效率低,Combat 每帧抢 Ax.Use 会让砍树/挖矿/导航卡死)。
			// 和 /manual 不同:这里切 Combat.Enabled,Dodge 一起切(人被"带走"是 Dodge 干的:FightMinions 时它接管 20 格内地面小怪、40 格内飞怪),
			// 关了攻击留着 Dodge 砍树照样被拽走。开的时候 Combat.Resume() 把 Manual.On 也清掉,不然回 true 人还是不打。
			// 只带 minions / sentries(11-12)或 view_cap(11-13:auto 只在联机限、on 单人也限、off 不限)时不动 on
			internal static string CombatSwitch(string payload)
			{
				string body = payload ?? "";
				bool? minions = SegKit.OnOff(body, "minions"), sentries = SegKit.OnOff(body, "sentries");
				if (minions is bool m) SummonUse.Minions = m;
				if (sentries is bool s) SummonUse.Sentries = s;
				string cap = SegKit.Grab(body, "\"view_cap\"\\s*:\\s*\"?(auto|on|off|true|false)\"?");
				if (cap != null)
				{
					Combat.ViewCapMode = cap is "on" or "true" ? 1 : cap is "off" or "false" ? -1 : 0;
					DiagLog.Write($"[combat] http -> view_cap {cap}");
				}
				bool summonOnly = (minions != null || sentries != null || cap != null) && !Rx.IsMatch(body, "\"on\"\\s*:");
				bool on = summonOnly ? Combat.Enabled : !SegKit.Says(body, "on", "false");
				if (summonOnly) DiagLog.Write($"[combat] http -> minions {SummonUse.Minions} sentries {SummonUse.Sentries}");
				else
				{
					Combat.Enabled = on;
					Dodge.Enabled = on;
					if (on) Combat.Resume(); else Combat.Stop();
					DiagLog.Write($"[combat] http -> {(on ? "on" : "off")} (combat+dodge)");
				}
				string capMode = Combat.ViewCapMode > 0 ? "on" : Combat.ViewCapMode < 0 ? "off" : "auto";
				string viewCap = SegKit.Obj(SegKit.Lit("mode", capMode), SegKit.Bool("active", Combat.ViewCapOn),
					SegKit.Raw("half_cells", "[" + Combat.ViewHalfX + "," + Combat.ViewHalfY + "]"), SegKit.Raw("boss_mul", "" + Combat.BossViewMul));
				return SegKit.Obj("\"ok\":true", SegKit.Bool("combat", on), SegKit.Bool("dodge", Dodge.Enabled), SegKit.Bool("manual", Manual.On),
					SegKit.Raw("view_cap", viewCap), SegKit.Raw("summon", SummonUse.StatusJson(Main.LocalPlayer)));
			}

			// 头顶说一句。{"bot":true} = 脚本播报(灰蓝),缺省 = LLM 说的(橙)
			internal static (int, string) Say(string payload)
			{
				string text = SegKit.Grab(payload, "\"text\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
				if (text == null) return Reply("{\"error\":\"bad_params\",\"usage\":\"POST /say {\\\"text\\\":\\\"...\\\"}\"}", 400);
				AgentChat.Say(JsonUnesc(text), Rx.IsMatch(payload, "\"bot\"\\s*:\\s*true"));
				return Reply(SegKit.Ok);
			}
		}

		// #region SegParseC(离线对拍用)
		static class SegParseC
		{
			// {"x":N,"y":N,"item":"..."} 这种目标,字段顺序固定
			internal static List<(int wx, int wy, string item)> Targets(string flat) =>
				Rx.Matches(flat, "\\{\\s*\"x\"\\s*:\\s*(-?\\d+)\\s*,\\s*\"y\"\\s*:\\s*(-?\\d+)\\s*,\\s*\"item\"\\s*:\\s*\"([^\"]*)\"\\s*\\}")
					.Select(m => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Value)).ToList();
		}
		// #endregion SegParseC
	}
}
