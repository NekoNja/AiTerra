using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Text.Json;

namespace AiTerra
{
	// GET/POST /events:按 seq 拉事件,可长轮询。
	//
	//   /events                         最近 20 条 + now_seq(首次连接拿游标)
	//   /events?since=N                 N 之后的全部(最多 limit)
	//   /events?since=N&timeout_ms=20000  没新事件就最多等 20 秒,来一条立刻回
	//   /events?since=N&types=task_done,nav_done  只要这些类型(等待时其它类型不算)
	//
	// POST 同样的字段放 JSON body 也行。在 HTTP 线程上答,不排主线程队列:等事件时游戏照常跑。
	// 长轮询的请求由 HttpServerSystem 单独开线程处理,不会堵住别的接口。
	internal static class EventsHttp
	{
		public const int MaxTimeoutMs = 30000;
		public const int PausedMs = 5000;

		public static bool Handles(string path) => path == "/events";

		public static bool IsLongPoll(string path, string payload, NameValueCollection query)
		{
			if (path != "/events") return false;
			try { return Timeout(payload, query) > 0; } catch { return false; }
		}

		static string Param(JsonElement? obj, NameValueCollection query, string key)
		{
			if (query != null && query[key] != null) return query[key];
			if (obj.HasValue && obj.Value.ValueKind == JsonValueKind.Object && obj.Value.TryGetProperty(key, out var v))
				return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
			return null;
		}

		static int Timeout(string payload, NameValueCollection query)
		{
			JsonElement? obj = null;
			if (!string.IsNullOrWhiteSpace(payload))
			{
				using var doc = JsonDocument.Parse(payload);
				obj = doc.RootElement.Clone();
			}
			string t = Param(obj, query, "timeout_ms");
			return t == null ? 0 : Math.Clamp(int.Parse(t), 0, MaxTimeoutMs);
		}

		public static (int Status, string Body) Dispatch(string path, string payload, NameValueCollection query)
		{
			try
			{
				JsonElement? obj = null;
				if (!string.IsNullOrWhiteSpace(payload))
				{
					using var doc = JsonDocument.Parse(payload);
					if (doc.RootElement.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_request");
					obj = doc.RootElement.Clone();
				}
				string sinceText = Param(obj, query, "since");
				int limit = Math.Clamp(int.Parse(Param(obj, query, "limit") ?? "100"), 1, 500);
				int timeout = Math.Clamp(int.Parse(Param(obj, query, "timeout_ms") ?? "0"), 0, MaxTimeoutMs);
				string typesText = Param(obj, query, "types");
				HashSet<string> types = null;
				if (!string.IsNullOrWhiteSpace(typesText))
				{
					types = new HashSet<string>();
					foreach (var t in typesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) types.Add(t);
				}

				// 【暂停判定 5 秒】(11-20 联机第六天 鱼 C:tb_wait 一晚上报了十几次"游戏没在跑(主线程 1 秒没动)",都是误报 ——
				// 寻路规划、地图同步这类重活一帧能卡 1~4 秒。真暂停/失焦都是十几秒起。500ms 太紧,改成 PausedMs)
				bool paused = EventBus.SinceLastTickMs() > PausedMs;
				if (sinceText == null)
				{
					// 没给 since:最近几条 + 游标,不等
					var tail = EventBus.Tail(Math.Min(limit, 20));
					long now = EventBus.Seq;
					return (200, EventBus.ToJson(tail, now, now, paused));
				}

				long since = long.Parse(sinceText);
				if (since < 0) since = EventBus.Seq;
				long deadline = Environment.TickCount64 + timeout;
				long origSince = since;
				while (true)
				{
					var list = EventBus.After(since, limit, types, out long next);
					long left = deadline - Environment.TickCount64;
					// 11-14:boss 打完/消失、死了、队友说话这类要紧事,哪怕不在 types 里、哪怕排在这一页 limit 后面,
					// 也放进 highlights 一起回;带 types 长轮询时它们来了也提前返回
					var hi = EventBus.UrgentNotIn(origSince, list);
					if (list.Count > 0 || left <= 0 || (types != null && hi.Count > 0))
						return (200, EventBus.ToJson(list, EventBus.Seq, next, EventBus.SinceLastTickMs() > PausedMs, hi));
					// 有过滤时可能新来的都不是想要的类型:接着等,但游标推过它们
					since = next;
					EventBus.WaitFor(since, (int)Math.Min(left, int.MaxValue));
				}
			}
			catch (JsonException) { return Day2Http.Fail("bad_json"); }
			catch (FormatException e) { return Day2Http.Fail("bad_params", 400, e.Message); }
			catch (OverflowException e) { return Day2Http.Fail("bad_params", 400, e.Message); }
		}
	}
}
