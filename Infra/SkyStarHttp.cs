using System;
using System.Collections.Generic;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
	// 【/sky_side 从空岛侧面放绳上岛开箱】、【/stars 夜里捡落星】(11-22,Flow/SkySide.cs、Flow/StarPickup.cs)
	//   /sky_islands                         全图空岛:左右边、顶/底、箱子、没开过几个(按离人横距)
	//   /sky_side {}                         挑有没开过箱子的岛里最省的一边上去开箱;"x","y" 指定岛(给岛附近任意一格);"any":true 不看箱子
	//             "side":"left|right"        只从这一边;"plan":true 只算不走;"keep_chest":true 开完不挖箱子
	//             "down":"recall|rope|none"  开完怎么下来(默认有魔镜/回忆药水就回城,没有就留在岛上)
	//   /sky_side_status                     阶段、计划、开箱结果、统计(各段用时、绳、出钩、钩跑、挨打/摔伤)
	//   /sky_side_stop                       停
	//   /stars {}                            状态+统计;"on":true|false 开关夜里自动捡;"radius":N;"go":true 现在去捡范围里的落星;"reset":true 清统计
	//          "debug_rate":N                测试用(单机):时间 N 倍速
	internal static class SkyStarHttp
	{
		public static bool Handles(string path) => path is "/sky_side" or "/sky_side_status" or "/sky_side_stop" or "/sky_islands" or "/stars" or "/stars_stop" or "/platform_down" or "/platform_down_stop" or "/platform_down_status";

		static bool Flag(JsonElement o, string k) => o.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True
			|| (v.ValueKind == JsonValueKind.String && v.GetString() is "true" or "1"));
		static int? Int(JsonElement o, string k) => o.TryGetProperty(k, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;
		static string Str(JsonElement o, string k) => o.TryGetProperty(k, out var v) ? HttpParams.AsText(v) : null;

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			JsonElement o;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				o = doc.RootElement.Clone();
			}
			catch (JsonException e) { return (400, "{\"ok\":false,\"error\":\"bad_json\",\"detail\":\"" + HttpServerSystem.JsonEscPublic(e.Message) + "\"}"); }
			if (o.ValueKind != JsonValueKind.Object) o = JsonDocument.Parse("{}").RootElement.Clone();
			if (Main.gameMenu) return (409, "{\"ok\":false,\"error\":\"not_in_world\"}");

			// 【停掉往下铺平台】(11-22 大师第一天 克 bug 4):脱困的平台梯卡住时只停它和解卡栈,不像 /halt 那样开手动、关自动战斗。
			// 寻路(卡在 queued 的那一趟)等解卡结束后自己接着走或报失败
			if (path == "/platform_down_status")
				return Game(() => (200, "{\"ok\":true,\"running\":" + (PlatformDown.IsRunning ? "true" : "false") + ",\"outcome\":\"" + PlatformDown.Outcome + "\",\"reason\":\""
					+ HttpServerSystem.JsonEscPublic(PlatformDown.Reason) + "\",\"placed\":" + PlatformDown.Placed + ",\"unstick_depth\":" + Unstick.Depth + ",\"unstick_last\":\"" + HttpServerSystem.JsonEscPublic(Unstick.LastAction) + "\"}"));
			// {"to":行} 或 {"down":格数}:从脚下往下铺平台梯降到那一行;"item" 平台(默认木平台 94)
			if (path == "/platform_down")
			{
				int? to = Int(o, "to"), dn = Int(o, "down");
				string item = Str(o, "item") ?? "94";
				return Game(() =>
				{
					var p = Main.LocalPlayer;
					int target = to ?? ActExecutor.OriginCy(p) + Math.Clamp(dn ?? 12, 1, 400);
					if (!PlatformDown.Start(item, target, out string why))
						return (409, "{\"ok\":false,\"accepted\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}");
					return (200, "{\"ok\":true,\"accepted\":true,\"to\":" + target + ",\"note\":\"进度 /platform_down_status,停 /platform_down_stop(不关自动战斗)\"}");
				});
			}
			if (path == "/platform_down_stop")
				return Game(() =>
				{
					bool was = PlatformDown.IsRunning;
					int depth = Unstick.Depth;
					PlatformDown.Stop();
					Unstick.Reset();
					DiagLog.Write($"[platdown] /platform_down_stop:{(was ? "停了平台梯" : "平台梯没在跑")},清解卡栈 {depth} 层(自动战斗不动)");
					return (200, "{\"ok\":true,\"was_running\":" + (was ? "true" : "false") + ",\"unstick_cleared\":" + depth + ",\"combat\":\"unchanged\"}");
				});
			if (path == "/sky_islands") return Game(() => (200, SkySide.IslandsJson(Main.LocalPlayer)), 8000);
			if (path == "/sky_side_status") return Game(() => (200, SkySide.StatusJson()));
			if (path == "/sky_side_stop") return Game(() => { SkySide.Stop(); return (200, SkySide.StatusJson()); });
			if (path == "/sky_side")
			{
				int? x = Int(o, "x"), y = Int(o, "y");
				bool any = Flag(o, "any"), plan = Flag(o, "plan"), keep = Flag(o, "keep_chest");
				string sideS = Str(o, "side") ?? "";
				int side = sideS is "left" or "左" ? -1 : sideS is "right" or "右" ? 1 : 0;
				string down = Str(o, "down") ?? "auto";
				return Game(() =>
				{
					bool ok = SkySide.Start(x, y, any, side, plan, keep, down, out string why, out var pl, out var notes);
					string ns = notes == null || notes.Count == 0 ? "" : ",\"notes\":[" + string.Join(",", notes.ConvertAll(n => "\"" + HttpServerSystem.JsonEscPublic(n) + "\"")) + "]";
					if (!ok) return (409, "{\"ok\":false,\"accepted\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(why.Split('(')[0]) + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(why) + "\",\"plan\":" + SkySide.PlanJson(pl) + ns + "}");
					return (200, "{\"ok\":true,\"accepted\":" + (plan ? "false" : "true") + ",\"plan\":" + SkySide.PlanJson(pl) + ns
						+ (plan ? "" : ",\"note\":\"走标准寻路到岛边→钩/绳上岛→开箱。进度 /sky_side_status,结束看 task_done(task=sky_side)\"") + "}");
				}, 8000);
			}
			if (path == "/stars_stop") return Game(() => { if (LootSweep.IsRunning) LootSweep.Stop("停捡星"); return (200, StarPickup.StatusJson()); });
			// /stars
			bool? on = o.TryGetProperty("on", out var ov) ? ov.ValueKind == JsonValueKind.True || ov.ValueKind == JsonValueKind.String && ov.GetString() is "true" or "1" : null;
			int? radius = Int(o, "radius"), rate = Int(o, "debug_rate");
			bool go = Flag(o, "go"), reset = Flag(o, "reset");
			return Game(() =>
			{
				if (reset) StarPickup.Reset();
				if (on.HasValue) { if (on.Value && !StarPickup.Enabled) StarPickup.Reset(); StarPickup.Enabled = on.Value; DiagLog.Write($"[stars] 夜里自动捡落星 {(on.Value ? "开" : "关")}"); }
				if (radius.HasValue) StarPickup.Radius = Math.Clamp(radius.Value, 10, 200);
				if (rate.HasValue) StarPickup.DebugRate = Math.Clamp(rate.Value, 1, 30);
				if (go) return (200, StarPickup.GoNow(radius ?? StarPickup.Radius));
				return (200, StarPickup.StatusJson());
			}, 4000);
		}

		static (int Status, string Body) Game(Func<(int, string)> work, int timeoutMs = 2500) =>
			HttpServerSystem.OnMain(work, out var r, timeoutMs: timeoutMs) ? r
				: (503, "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"Game thread did not respond; the game may be paused.\"}");
	}
}
