using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace AiTerra;

// 【两个 AI 在游戏聊天里对话】(11-12 主播:同机联机,大肥鱼和 Claude 要能自由交流,观众在画面里也看得到)。
//   发:POST /chat {"text":"..."}。联机时走原版客户端聊天(服务器广播,所有人聊天栏和头顶气泡都有,带角色名);
//       单机只在本地显示。开头的 / 去掉,免得被服务器当成聊天命令。
//   收:原版客户端显示别人的聊天走 ChatHelper.DisplayMessage(text, color, 发言人编号)。挂在那儿,
//       发言人是别的玩家(不是自己、不是服务器 255)就记一条 player_chat 事件 {from, who, text}。
//       主播自己在某个窗口里打字也算那个角色说的话。
//   限频(防两个 AI 互相回话停不下来、刷屏烧 token):同一个客户端两句至少隔 12 秒,两分钟内最多 5 句。
//   超了先排队(最多 3 句,到点自动发,回 queued:true),排满才返回 429(11-16)。
//   【同时出语音】(11-19 主播新需求):真发出去的那一刻由发话方把同一句 POST 给 overlay /say(priority=chat 插队),
//   收到队友的不发。可选 "say":"念的版本" / "say":"" 或 "voice":false 不念。细节和开关见 ChatVoice.cs、/chat_voice。
public class TeamChat : ModSystem
{
	public const int MinGapMs = 12000;
	public const int WindowMs = 120000;
	public const int MaxInWindow = 5;
	public const int MaxLen = 200;

	static readonly Queue<long> _sent = new();
	static readonly Queue<(string Text, string Say)> _pending = new();   // Say:语音版(null 照原文念,"" 不念)
	public const int MaxPending = 3;

	// 排队的句子到点就发(本机主线程)
	public override void PostUpdateEverything()
	{
		if (Main.dedServ) return;
		string next = null, nextSay = null;
		long now = EventBus.NowMs();
		lock (_sent)
		{
			if (_pending.Count == 0) return;
			while (_sent.Count > 0 && now - _sent.Peek() > WindowMs) _sent.Dequeue();
			long wait = Math.Max(_lastMs + MinGapMs - now, _sent.Count >= MaxInWindow ? _sent.Peek() + WindowMs - now : 0);
			if (wait > 0) return;
			(next, nextSay) = _pending.Dequeue();
			_sent.Enqueue(now); _lastMs = now;
		}
		var p = Main.LocalPlayer;
		if (Main.gameMenu || p == null || !p.active) { lock (_sent) _pending.Clear(); return; }
		bool mp = Main.netMode == NetmodeID.MultiplayerClient;
		if (mp) { ChatLog.MarkAgent(next); ChatHelper.SendChatMessageFromClient(new ChatMessage(next)); }   // 先报服务器"这句是 /chat 发的"(对话记录不标手打,11-19)
		else Main.NewText($"<{p.name}> {next}");
		string voice = ChatVoice.Speak(next, nextSay, p.name, mp);   // 不阻塞:HTTP 在线程池上发
		DiagLog.Write($"[chat] 排队的发出去了(语音 {voice}): {next}");
		EventBus.Emit("chat_sent", "{\"text\":\"" + HttpServerSystem.JsonEscPublic(next) + "\",\"queued\":true,\"voice\":\"" + voice + "\"}");
	}
	static long _lastMs;

	public override void Load()
	{
		if (Main.dedServ) return;
		On_ChatHelper.DisplayMessage += OnDisplay;
	}

	public override void Unload()
	{
		if (Main.dedServ) return;
		On_ChatHelper.DisplayMessage -= OnDisplay;
	}

	static void OnDisplay(On_ChatHelper.orig_DisplayMessage orig, NetworkText text, Color color, byte author)
	{
		// 显示跟语音同出(11-19,见 ChatDelay):对话自动念开着时玩家的话先压住,等 overlay 念到再显示;下面的 player_chat 照常马上推
		if (!ChatDelay.TryHold(orig, text, color, author)) orig(text, color, author);
		try
		{
			if (Main.netMode != NetmodeID.MultiplayerClient || author >= Main.maxPlayers || author == Main.myPlayer) return;
			string msg = text?.ToString();
			if (string.IsNullOrWhiteSpace(msg)) return;
			string from = Main.player[author]?.name ?? "";
			EventBus.Emit("player_chat", "{\"from\":\"" + HttpServerSystem.JsonEscPublic(from) + "\",\"who\":" + author
				+ ",\"text\":\"" + HttpServerSystem.JsonEscPublic(msg) + "\"}");
			DiagLog.Write($"[chat] <{from}> {msg}");
			IdleWatcher.OnChat(from, msg);   // 主播说「待命」「自由活动」(11-24)
		}
		catch (Exception e) { DiagLog.Write("[chat] event failed: " + e.Message); }
	}

	internal static bool Handles(string path) => path is "/chat" or "/chat_voice";

	internal static (int Status, string Body) Dispatch(string path, string payload)
	{
		if (path == "/chat_voice") return ChatVoice.Dispatch(payload);   // 语音开关/地址/谁(11-19)
		string text, say = null;
		bool unmarked = false;
		try
		{
			using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
			text = doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "";
			// 语音版(11-19):"say":"念的版本";"say":"" 或 "voice":false 这句不念
			if (doc.RootElement.TryGetProperty("say", out var sv) && sv.ValueKind == JsonValueKind.String) say = (sv.GetString() ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
			if (doc.RootElement.TryGetProperty("voice", out var vv) && vv.ValueKind == JsonValueKind.False) say = "";
			// 测试用:"unmarked":true 不给服务器报"这句是 /chat 发的",对话记录里会当成窗口里手打的(11-19 测 ChatLog)
			if (doc.RootElement.TryGetProperty("unmarked", out var um) && um.ValueKind == JsonValueKind.True) unmarked = true;
		}
		catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }
		text = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim().TrimStart('/').Trim();
		if (text.Length == 0) return Day2Http.Fail("bad_params", 400, "POST /chat {\"text\":\"...\"}");
		if (text.Length > MaxLen) text = text.Substring(0, MaxLen);

		long now = EventBus.NowMs();
		lock (_sent)
		{
			while (_sent.Count > 0 && now - _sent.Peek() > WindowMs) _sent.Dequeue();
			long wait = Math.Max(_lastMs + MinGapMs - now, _sent.Count >= MaxInWindow ? _sent.Peek() + WindowMs - now : 0);
			// 【限流了排队,不吞掉】(11-16 联机第三天 P2:给鱼的坐标更正被 429 吞了,她按错的位置开工)。
			// 排队最多 MaxPending 句,到点按顺序自动发(PostUpdateEverything);排满了才回 429
			if (wait > 0 || _pending.Count > 0)
			{
				if (_pending.Count >= MaxPending) return Day2Http.Fail("too_soon", 429, new { retry_after_ms = wait, pending = _pending.Count, rule = $"两句至少隔 {MinGapMs / 1000} 秒,两分钟最多 {MaxInWindow} 句,排队最多 {MaxPending} 句" });
				_pending.Enqueue((text, say));
				DiagLog.Write($"[chat] 限流,排队第 {_pending.Count} 句({wait}ms 后起发): {text}");
				return Day2Http.Ok(new { ok = true, queued = true, position = _pending.Count, send_in_ms = Math.Max(0, wait) + (_pending.Count - 1) * MinGapMs, text });
			}
		}

		string sendText = text;
		string pname = "";
		bool mp = false;
		bool ok = HttpServerSystem.OnMain(() =>
		{
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active) return "no_player";
			pname = p.name;
			mp = Main.netMode == NetmodeID.MultiplayerClient;
			if (mp) { if (!unmarked) ChatLog.MarkAgent(sendText); ChatHelper.SendChatMessageFromClient(new ChatMessage(sendText)); }
			else Main.NewText($"<{p.name}> {sendText}");
			return "";
		}, out string err, timeoutMs: 2500);
		if (!ok) return Day2Http.Fail("game_busy", 503);
		if (err != "") return Day2Http.Fail(err, 409);

		lock (_sent) { _sent.Enqueue(now); _lastMs = now; }
		// 语音:发话方顺手 POST overlay /say(线程池上发,不等;voice=claude/deepseek 表示发了,off_*/skipped 表示没念)
		string voice = ChatVoice.Speak(sendText, say, pname, mp);
		DiagLog.Write($"[chat] sent(语音 {voice}): {sendText}");
		return Day2Http.Ok(new { ok = true, text = sendText, multiplayer = mp, voice });
	}
}
