using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Terraria;

namespace AiTerra
{
	// 事件总线:给外部 agent 的「值得醒来的事」。
	//
	// 以前只有 /ws 推送:客户端不在线就丢,DSH 插件从来没接。现在每条事件先进这个环形缓冲
	// (递增 seq),/events 按 seq 拉、可以长轮询等新事件;/ws 照旧推。两条路看到的是同一份。
	//
	// 写入都走 HttpServerSystem.PushEvent(主线程),读在 HTTP 线程,所以这里全部加锁。
	public static class EventBus
	{
		public readonly struct Entry
		{
			public readonly long Seq;
			public readonly long UnixMs;
			public readonly uint Tick;
			public readonly string Type;
			public readonly string Json;   // 已经是合法 JSON 的 data 部分
			public Entry(long seq, long ms, uint tick, string type, string json)
			{ Seq = seq; UnixMs = ms; Tick = tick; Type = type; Json = json; }
		}

		const int Cap = 1024;
		static readonly object _lock = new();
		static readonly Queue<Entry> _ring = new();
		static long _seq;
		// 主线程最近一次 tick 的墙钟时间。游戏暂停时 PostUpdateEverything 不跑,这个值就不动,
		// /events 据此告诉调用方「游戏没在跑,等也白等」
		static long _lastTickMs;
		// 同类日志事件的节流:sentinel 卡住时一秒几十条,给 agent 一条就够
		static readonly Dictionary<string, long> _lastForward = new();

		public static long Seq { get { lock (_lock) return _seq; } }

		public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

		// 主线程每帧调一次
		public static void Heartbeat() => Interlocked.Exchange(ref _lastTickMs, NowMs());

		// 多久没见主线程了。>500ms 基本就是暂停/失焦/卡住
		public static long SinceLastTickMs()
		{
			long t = Interlocked.Read(ref _lastTickMs);
			return t == 0 ? -1 : NowMs() - t;
		}

		// 只记录,不推 ws。HttpServerSystem.PushEvent 调这里;别的地方要发事件用 Emit
		public static long Record(string type, string jsonData)
		{
			if (string.IsNullOrEmpty(jsonData)) jsonData = "{}";
			lock (_lock)
			{
				long seq = ++_seq;
				_ring.Enqueue(new Entry(seq, NowMs(), Main.GameUpdateCount, type ?? "misc", jsonData));
				while (_ring.Count > Cap) _ring.Dequeue();
				Monitor.PulseAll(_lock);
				return seq;
			}
		}

		// 记录 + 推 ws,一步到位
		public static void Emit(string type, string jsonData = "{}") => HttpServerSystem.PushEvent(type, jsonData);

		// 把一行人读的日志变成事件。同类型 minGapMs 内只放一条,其余丢(日志文件里本来就有全份)
		public static void Forward(string type, string message, int minGapMs = 1000)
		{
			long now = NowMs();
			lock (_lock)
			{
				if (_lastForward.TryGetValue(type, out long last) && now - last < minGapMs) return;
				_lastForward[type] = now;
			}
			Emit(type, "{\"msg\":\"" + HttpServerSystem.JsonEscPublic(message ?? "") + "\"}");
		}

		// 等到 seq 超过 since,或超时。HTTP 线程用,不碰游戏状态
		public static bool WaitFor(long since, int timeoutMs)
		{
			if (timeoutMs <= 0) return Seq > since;
			long deadline = Environment.TickCount64 + timeoutMs;
			lock (_lock)
			{
				while (_seq <= since)
				{
					long left = deadline - Environment.TickCount64;
					if (left <= 0) return false;
					Monitor.Wait(_lock, (int)Math.Min(left, 1000));
				}
				return true;
			}
		}

		// since 之后的事件(最多 limit 条,types 非空时只要这些类型)。next = 下次该传的 since
		public static List<Entry> After(long since, int limit, HashSet<string> types, out long next)
		{
			var list = new List<Entry>();
			lock (_lock)
			{
				next = since;
				foreach (var e in _ring)
				{
					if (e.Seq <= since) continue;
					next = e.Seq;
					if (types != null && types.Count > 0 && !types.Contains(e.Type)) continue;
					list.Add(e);
					if (list.Count >= limit) break;
				}
				// 被 limit 截断时 next 停在最后一条给出去的,别跳过中间的
				if (list.Count >= limit) next = list[list.Count - 1].Seq;
				else next = Math.Max(next, _seq);
			}
			return list;
		}

		// 最近 n 条(首次连接看看最近发生了什么,不想从 0 开始翻)
		public static List<Entry> Tail(int n)
		{
			lock (_lock)
			{
				var all = _ring.ToArray();
				int start = Math.Max(0, all.Length - n);
				var list = new List<Entry>(all.Length - start);
				for (int i = start; i < all.Length; i++) list.Add(all[i]);
				return list;
			}
		}

		public static string ToJson(List<Entry> list, long nowSeq, long next, bool paused, List<Entry> highlights = null)
		{
			var sb = new StringBuilder(256 + list.Count * 96);
			sb.Append("{\"ok\":true,\"now_seq\":").Append(nowSeq)
			  .Append(",\"next\":").Append(next)
			  .Append(",\"count\":").Append(list.Count)
			  .Append(",\"paused\":").Append(paused ? "true" : "false")
			  .Append(",\"since_tick_ms\":").Append(SinceLastTickMs())
			  .Append(",\"events\":[");
			AppendEntries(sb, list);
			sb.Append(']');
			// 这一页被 limit/types 截掉的要紧事件(boss 打完、死了、队友说话…)单独列出来,不用翻页也能第一时间看到
			if (highlights != null && highlights.Count > 0)
			{
				sb.Append(",\"highlights\":[");
				AppendEntries(sb, highlights);
				sb.Append(']');
			}
			return sb.Append('}').ToString();
		}

		static void AppendEntries(StringBuilder sb, List<Entry> list)
		{
			for (int i = 0; i < list.Count; i++)
			{
				var e = list[i];
				if (i > 0) sb.Append(',');
				sb.Append("{\"seq\":").Append(e.Seq)
				  .Append(",\"t\":").Append(e.UnixMs)
				  .Append(",\"tick\":").Append(e.Tick)
				  .Append(",\"type\":\"").Append(HttpServerSystem.JsonEscPublic(e.Type)).Append('"')
				  .Append(",\"data\":").Append(string.IsNullOrEmpty(e.Json) ? "{}" : e.Json)
				  .Append('}');
			}
		}

		// 不管有没有被 limit 截断、types 有没有点到,都值得第一时间知道的事
		public static readonly HashSet<string> Urgent = new()
		{
			"boss_spawned", "boss_gone", "boss_defeated", "boss_fight_end", "boss_loot_dropped",
			// 11-18 联机第四天:背包满捡不起宝藏袋(BossLoot.RoomForBag)
			"inventory_full_boss_bag",
			"died", "respawned", "teammate_died", "player_chat",
			// 11-24:床边重生点失效(SpawnWatch)
			"spawn_invalid",
			// 11-24:手上没活连续 20 秒(之后一直闲着每 30 秒一次),叫醒去自己找事做(Infra/IdleWatcher.cs)。忙的时候不会发
			"idle",
			// 11-24:/idle {"wake_at":...} 到点叫醒
			"wake",
			// 12-02 K16:看到被困(被网住/绑着)的 NPC(Flow/RescueNpc.cs,同一个只记一次)。12-01 直播挖直通车时出现两次,
			// 只在普通事件里,克在挂绳没看到,是弹幕提醒的,去的时候已经没了
			"bound_npc_seen",
			// 12-02 K11:狩猎连续寻路失败、人原地不动(Jev/Fight/HuntClear.cs)
			"hunt_stuck",
		};

		// since 之后、这一页没给出去的要紧事件(最多 max 条,新的优先)
		public static List<Entry> UrgentNotIn(long since, List<Entry> page, int max = 20)
		{
			var inPage = new HashSet<long>();
			foreach (var e in page) inPage.Add(e.Seq);
			var list = new List<Entry>();
			lock (_lock)
				foreach (var e in _ring)
					if (e.Seq > since && !inPage.Contains(e.Seq) && Urgent.Contains(e.Type)) list.Add(e);
			if (list.Count > max) list.RemoveRange(0, list.Count - max);
			return list;
		}

		public static void Clear()
		{
			lock (_lock) { _ring.Clear(); _lastForward.Clear(); Monitor.PulseAll(_lock); }
		}
	}
}
