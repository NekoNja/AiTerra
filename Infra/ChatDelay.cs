using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace AiTerra;

// 【聊天显示跟语音同出】(11-19 主播:"还有什么办法可以让游戏内显示对话慢一点吗,最好和语音同出,但是你们互通信息速度和之前一样即可,只是显示慢")。
// 鱼和克 /chat 的话,游戏画面上的显示(聊天框那一行 + 原版头顶字,都是 ChatHelper.DisplayMessage 一次画的)先压住,
// 等 overlay 开始念这一句(/say/status 的 current 对上、speaking 不为空)再放出来。agent 之间收消息不变慢:
// player_chat 事件在 TeamChat.OnDisplay 里照常马上推;服务器的对话存档(ChatLog)按真实发出时间记,不经过这里。
//   怎么对:current/queue 的 priority == "chat"、who 是说话的人(名字带 claude → Claude,其余 → Deepseek),
//           text 等于这句按 ChatVoice.ShortForSpeech 截出来的念法(overlay 截到 200 字、拆成小句时按"是这句的一段"认);
//           发话方用了 "say" 改念法时文字对不上,就认"这个人排在最前的那句"(文字也对不上后面压着的、刚放出去的句子)。
//   一直压(11-19 主播:"claude那边游戏与语音不一致":笔记本合成一句 100 多字的要 27 秒,原来 30 秒兜底先放了字,声音晚 14 秒):
//           这句还在 overlay 的 current 或 queue 里(合成中/排队中),就一直压到开始念。
//   提前放:对话自动念没开(跟 /chat_voice 走);不是玩家说的(系统公告);压了 GraceMs 还没在 overlay 里看到这句
//           (主播手打的、voice:false 的、不会念);看到过、后来从 overlay 里没了(被 overlay 丢了,MAX_CHAT 挤掉之类);
//           overlay 连不上(StaleMs 内没查到过);绝对上限 MaxHoldMs(90 秒)。
//   顺序:只从最前面那句开始放,后面的等前面的,不乱序。
//   只在有压着的句子时才查 /say/status(每 PollMs 一次,线程池上发,主线程不等)。
// 开关:/chat_voice {"display_delay":"auto"|"off"},默认 auto(= 对话自动念开着才压)
public class ChatDelay : ModSystem
{
	public static string Mode = "auto";
	const int PollMs = 250, GraceMs = 1500, StaleMs = 3000, MaxHoldMs = 90000;

	sealed class Held
	{
		public On_ChatHelper.orig_DisplayMessage Orig;
		public NetworkText Text; public Color Color; public byte Author;
		public string Who, Expect; public long At;
		public bool Seen;   // 在 overlay 的 current/queue 里看到过
		public string Spoken;   // 开始念时 overlay current 的文字("say" 改念法时和 Expect 不一样)
	}

	sealed class SayItem { public string Who, Text, Priority; }
	sealed class Snapshot { public bool Speaking; public SayItem Current; public List<SayItem> Queue = new(); public long At; }

	static readonly List<Held> _held = new();
	static readonly List<(string Who, string Expect, string Spoken, long At)> _recent = new();   // 刚放出去的(认 overlay 里的句子是谁用)
	static volatile Snapshot _snap;
	static Task _poll;
	static long _nextPoll;
	static int _heldTotal, _releasedSpoken, _releasedEarly, _releasedDropped, _releasedTimeout;
	static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };

	static bool Enabled => Mode == "auto" && ChatVoice.IsActive;

	static string WhoOf(byte author)
	{
		string name = author < Main.maxPlayers ? Main.player[author]?.name ?? "" : "";
		if (author == Main.myPlayer) return ChatVoice.LocalWho(name);
		return ChatVoice.NameIsClaude(name) ? "Claude" : "Deepseek";
	}

	// TeamChat.OnDisplay 里先问这里:返回 true = 压住了(之后由这里调 orig 显示),false = 照常马上显示
	public static bool TryHold(On_ChatHelper.orig_DisplayMessage orig, NetworkText text, Color color, byte author)
	{
		if (Main.dedServ || Main.netMode != NetmodeID.MultiplayerClient || author >= Main.maxPlayers || !Enabled) return false;
		string msg = text?.ToString();
		if (string.IsNullOrWhiteSpace(msg)) return false;
		string expect = ChatVoice.ShortForSpeech(msg, ChatVoice.MaxChars);
		if (expect.Length == 0) return false;   // 念不出东西(全是坐标之类)
		lock (_held) _held.Add(new Held { Orig = orig, Text = text, Color = color, Author = author, Who = WhoOf(author), Expect = expect, At = EventBus.NowMs() });
		_heldTotal++;
		return true;
	}

	public override void PostUpdateEverything()
	{
		if (Main.dedServ) return;
		Held[] snapHeld;
		lock (_held) { if (_held.Count == 0) return; snapHeld = _held.ToArray(); }
		long now = EventBus.NowMs();
		if (now >= _nextPoll && (_poll == null || _poll.IsCompleted)) { _nextPoll = now + PollMs; _poll = Task.Run(Poll); }
		// 对话自动念被关了/离开联机:全放
		if (!Enabled || Main.gameMenu) { ReleaseUpTo(snapHeld.Length, "关了"); return; }
		var s = _snap;
		bool fresh = s != null && now - s.At < StaleMs;
		// 每句各记各的原因(以前同一帧放出的几句共用最后一个原因,日志会把"开始念了"那句也写成"队列里没有")
		var whys = new List<string>();
		// 先给每句记"在 overlay 里看到过"(排在后面的句子要等前面的放,也得知道自己是不是被丢了)
		if (fresh) foreach (var h in snapHeld) if (!h.Seen && InOverlay(s, h, snapHeld)) h.Seen = true;
		foreach (var h in snapHeld)
		{
			long age = now - h.At;
			if (age > MaxHoldMs) { whys.Add($"等了 {MaxHoldMs / 1000} 秒还没念到"); _releasedTimeout++; continue; }
			if (!fresh)
			{
				if (age > GraceMs) { whys.Add("overlay 连不上"); _releasedEarly++; continue; }
				break;
			}
			if (SpeakingThis(s, h, snapHeld)) { h.Spoken = s.Current.Text; whys.Add("开始念了"); _releasedSpoken++; continue; }
			if (InOverlay(s, h, snapHeld)) break;   // 还在合成/排队:一直等,后面的也等
			if (h.Seen) { whys.Add("overlay 里没这句了(被丢了)"); _releasedDropped++; continue; }
			if (age > GraceMs) { whys.Add("语音队列里没有这句"); _releasedEarly++; continue; }
			break;   // 刚压上,overlay 还没收到:等一会
		}
		if (whys.Count > 0) ReleaseUpTo(whys.Count, null, whys);
	}

	// overlay 的一项是不是这句:文字一样、或者是这句的一段(overlay 截到 200 字 / 拆成小句念)
	static bool Same(string itemText, string expect)
		=> itemText == expect || (itemText.Length >= 8 && expect.Contains(itemText, StringComparison.Ordinal));

	// overlay 这一项归不归 h:文字对得上;或者对不上任何压着的、刚放出去的句子(发话方用了 "say" 改念法)
	static bool Matches(SayItem it, Held h, Held[] all)
	{
		if (it == null || it.Priority != "chat" || it.Who != h.Who) return false;
		if (Same(it.Text, h.Expect)) return true;
		foreach (var o in all) if (o != h && o.Who == it.Who && Same(it.Text, o.Expect)) return false;
		lock (_recent) foreach (var r in _recent) if (r.Who == it.Who && (Same(it.Text, r.Expect) || it.Text == r.Spoken)) return false;
		return true;
	}

	// overlay 正在念的就是这一句:speaking 不为空、current 归这句
	static bool SpeakingThis(Snapshot s, Held h, Held[] all) => s.Speaking && Matches(s.Current, h, all);

	// 这句还在 overlay 里(正在合成的 current,或者排队的)
	static bool InOverlay(Snapshot s, Held h, Held[] all)
	{
		if (Matches(s.Current, h, all)) return true;
		foreach (var q in s.Queue) if (Matches(q, h, all)) return true;
		return false;
	}

	static void ReleaseUpTo(int n, string why, List<string> whys = null)
	{
		List<Held> go;
		lock (_held) { n = Math.Min(n, _held.Count); go = _held.GetRange(0, n); _held.RemoveRange(0, n); }
		long now = EventBus.NowMs();
		lock (_recent)
		{
			_recent.RemoveAll(r => now - r.At > MaxHoldMs);
			foreach (var h in go) _recent.Add((h.Who, h.Expect, h.Spoken, now));
		}
		for (int i = 0; i < go.Count; i++)
		{
			var h = go[i];
			string reason = whys != null && i < whys.Count ? whys[i] : why;
			try { h.Orig(h.Text, h.Color, h.Author); } catch (Exception e) { DiagLog.Write("[chat] 压着的那句显示不出来:" + e.Message); }
			DiagLog.Write($"[chat] 显示({reason},压了 {(now - h.At) / 1000.0:0.0} 秒):{h.Who} {h.Expect}");
		}
	}

	static async Task Poll()
	{
		try
		{
			string json = await Http.GetStringAsync(ChatVoice.Url + "/say/status").ConfigureAwait(false);
			using var doc = JsonDocument.Parse(json);
			var r = doc.RootElement;
			var s = new Snapshot { At = EventBus.NowMs() };
			s.Speaking = r.TryGetProperty("speaking", out var sp) && sp.ValueKind is not (JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined)
				&& !(sp.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(sp.GetString()));
			if (r.TryGetProperty("current", out var cur) && cur.ValueKind == JsonValueKind.Object) s.Current = ItemOf(cur);
			if (r.TryGetProperty("queue", out var q) && q.ValueKind == JsonValueKind.Array)
				foreach (var e in q.EnumerateArray()) if (e.ValueKind == JsonValueKind.Object) s.Queue.Add(ItemOf(e));
			_snap = s;
		}
		catch { }   // 连不上:留着上一次的,过了 StaleMs 就当连不上(偶尔一次超时不至于把压着的全放了)
	}

	static SayItem ItemOf(JsonElement e) => new()
	{
		Who = e.TryGetProperty("who", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : "",
		Text = e.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "",
		Priority = e.TryGetProperty("priority", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : "",
	};

	public static object Status() => new
	{
		display_delay = Mode,
		holding_now = Enabled,
		held_now = _held.Count,
		held_total = _heldTotal,
		released_when_spoken = _releasedSpoken,
		released_early = _releasedEarly,
		released_dropped = _releasedDropped,
		released_timeout = _releasedTimeout,
		max_hold_sec = MaxHoldMs / 1000,
	};

	public override void OnWorldUnload() { lock (_held) _held.Clear(); lock (_recent) _recent.Clear(); _snap = null; }
}
