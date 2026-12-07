using System;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
	// 召宝箱怪(11-19 联机第五天 克 bug 2,见 Actions/MimicSummon.cs)
	//   /mimic_summon        {"key":"夜光钥匙"|"光明钥匙"|3091|3092(只有一种时可不写), "chest":"金箱"|id(可选), "x","y"(可选:用已经放好的空箱子)}
	//   /mimic_summon_status 进度;结束有 task_done(task=mimic_summon)
	//   /mimic_summon_stop   叫停(钥匙已放进去还没关箱的,先拿回来再关,不会召出来)
	internal static class MimicHttp
	{
		public static bool Handles(string path) => path is "/mimic_summon" or "/mimic_summon_status" or "/mimic_summon_stop";

		static (int Status, string Body) Game(Func<(int Status, string Body)> work) =>
			HttpServerSystem.OnMain(work, out var result, timeoutMs: 2500) ? result : Day2Http.Fail("game_busy", 503);

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_request");
				if (path == "/mimic_summon_status") return Game(() => (200, MimicSummon.StatusJson()));
				if (path == "/mimic_summon_stop") return Game(() => { MimicSummon.Stop(); return (200, MimicSummon.StatusJson()); });

				string key = o.TryGetProperty("key", out var kv) ? HttpParams.AsText(kv) ?? "" : "";
				string chest = o.TryGetProperty("chest", out var cv) ? HttpParams.AsText(cv) ?? "" : "";
				int? x = null, y = null;
				if (o.TryGetProperty("x", out var xv) && xv.ValueKind != JsonValueKind.Null)
				{ if (!HttpParams.TryInt(xv, out long lx)) return Day2Http.Fail("bad_params", 400, "x 要是整数(格)"); x = (int)lx; }
				if (o.TryGetProperty("y", out var yv) && yv.ValueKind != JsonValueKind.Null)
				{ if (!HttpParams.TryInt(yv, out long ly)) return Day2Http.Fail("bad_params", 400, "y 要是整数(格)"); y = (int)ly; }
				if (x.HasValue != y.HasValue) return Day2Http.Fail("bad_params", 400, "x、y 要一起给(用现成箱子)或都不给(自己放一个)");
				return Game(() => MimicSummon.Start(key, chest, x, y, out string why)
					? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"" + HttpServerSystem.JsonEscPublic("放箱子→开箱→钥匙放第 1 格→关箱→等宝箱怪;poll /mimic_summon_status,结束有 task_done(task=mimic_summon)。宝箱怪出来就在箱子那儿,自动战斗接着打")
						+ "\",\"status\":" + MimicSummon.StatusJson() + "}")
					: Day2Http.Fail(Code(why), 409, why));
			}
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
		}

		// why 前面那截英文是给程序判的短代码,后面中文是说明
		static string Code(string why)
		{
			int i = (why ?? "").IndexOf(':');
			return i > 0 ? why.Substring(0, i) : why ?? "failed";
		}
	}
}
