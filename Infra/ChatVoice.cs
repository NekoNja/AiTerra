using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Terraria;
using Terraria.ID;

namespace AiTerra;

// 【游戏内对话同时出语音】(11-19 主播新需求:「鱼和克在游戏内说话时候,语音也要说。互相交流时插队为最高优先级」)
//   以前 POST /chat 只发游戏聊天,想让观众听到要另外 POST overlay 的 /say:克有时两个都发,鱼基本只发 /chat,
//   两人的对话观众多半听不到。现在 /chat 真发出去的那一刻(立刻发的、限流排队到点发的都算),由**发话的这一方**
//   把同一句顺手 POST 给 overlay 的 /say {"text","who","voice","speaker","priority":"chat"};收到队友的聊天
//   (TeamChat.OnDisplay)不发,所以一句只读一遍。overlay 那边 priority=chat 插到语音队列最前面
//   (正在播的那句播完就轮到它),几句对话按先后排在一起。
//   - 谁说的:环境变量 AITERRA_CHAT_SPEAKER=claude|deepseek 指定;没指定按角色名,名字里带 claude 的算 Claude,
//     其余算 Deepseek。Claude → who "Claude"、voice "claude";Deepseek → who "Deepseek"、不带 voice(overlay 默认肥鱼声音)。
//   - 地址:AITERRA_OVERLAY_URL(默认 http://127.0.0.1:4173)。开关 AITERRA_CHAT_VOICE=auto|on|off,
//     auto(默认,11-19 主播「默认开」)= 只在联机客户端、而且是直播存档目录(主目录 tModLoader 或 tModLoader-MP 下面)读:
//     单机没有队友、/chat 只在本机显示;测试目录(MPTest/MPSkel/MPWof…)不读,免得测试对话往直播的 overlay 出声。
//     运行中 POST /chat_voice {"mode","url","speaker","max_chars"} 改,{} 或 GET 看状态(不存档,重开游戏回到环境变量)。
	//   - 整句全念(11-19 主播试听后:「语音播报不全」「我希望能全念了」;以前只念前两句、最多 40 字):只去掉坐标,默认不截(MaxChars = 0);
	//     运行中 /chat_voice {"max_chars":N} 设了 N 才在 N 字以内的句号/逗号处断,{"max_chars":0} 回到不截。
	//     注意 overlay 的 /say 自己会 slice(0,200),超过 200 字的实际还是只念前 200 字。
//     坐标(「(3202,478)」这种)念出来没意义,去掉;代码缩写(11-19 主播:"我希望能把代码部分多缩写一点",只改语音):
//     /接口名 念中文短名、{…}[…] 念"参数见聊天"、key:value 和英文删,规则在 SpeechText.cs。游戏聊天照发全文。
//     /chat 可以带 "say":"念的版本"(聊天里有数字、接口名时给观众念一句干净的);"say":"" 或 "voice":false 这句不念。
//   - 发送放线程池,不在游戏主线程等 HTTP;overlay 没开/出错只记一行日志,不影响 /chat。
public static class ChatVoice
{
	static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };

	static string Env(string key, string def)
	{
		string v = EnvVar.Get(key);
		return string.IsNullOrWhiteSpace(v) ? def : v.Trim();
	}

	// 11-19 主播:「默认开」。AITERRA_CHAT_VOICE 不设就是 auto(以前这几包默认 off,等新版 overlay)。
	// auto 只在【直播用的存档目录】念(见 LiveDir):测试目录 tModLoader-MPTest / MPSkel / MPWof 这些 auto 不念,
	// 免得测试时的对话从直播 overlay(4173)里念出来。测试要听:/chat_voice {"mode":"on","url":"测试 overlay 地址"}
	public static string Mode = NormMode(Env("CHAT_VOICE", "auto"));          // auto | on | off
	public static string Url = Env("OVERLAY_URL", "http://127.0.0.1:4173").TrimEnd('/');
	public static string SpeakerSetting = NormSpeaker(Env("CHAT_SPEAKER", ""));  // "" = 按角色名
	public static int MaxChars = 0;   // 0 = 不截,整句全念

	static int _posted, _failed;
	static string _lastSpoken = "", _lastError = "";
	static long _lastMs;

	static string NormMode(string m)
	{
		m = (m ?? "").Trim().ToLowerInvariant();
		return m is "on" or "1" or "true" ? "on" : m is "off" or "0" or "false" ? "off" : "auto";
	}

	static string NormSpeaker(string s)
	{
		s = (s ?? "").Trim().ToLowerInvariant();
		if (s is "claude" or "克" or "b") return "claude";
		if (s is "deepseek" or "feiyu" or "fish" or "鱼" or "大肥鱼" or "a") return "deepseek";
		return "";
	}

	static bool Active(bool multiplayer) => Mode == "on" || (Mode == "auto" && multiplayer && LiveDir);

	// 直播用的存档目录:主目录 My Games\Terraria\tModLoader(直播客户端 A),或 tModLoader-MP 下面(ClientB,以前的 ClientA)。
	// 别的(tModLoader-MPTest\ClientA、tModLoader-MPSkel\…、start-mp.ps1 -DirA 换的测试目录)都算测试,auto 不念
	static bool? _liveDir;
	internal static bool LiveDir => _liveDir ??= IsLiveDir(Main.SavePath);
	internal static bool IsLiveDir(string savePath)
	{
		try
		{
			string p = (savePath ?? "").TrimEnd('\\', '/');
			if (p.Length == 0) return true;
			string name = System.IO.Path.GetFileName(p);
			string parent = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(p) ?? "");
			return name.Equals("tModLoader", StringComparison.OrdinalIgnoreCase) || parent.Equals("tModLoader-MP", StringComparison.OrdinalIgnoreCase);
		}
		catch { return true; }
	}
	// 给 ChatDelay 用:这个客户端现在会不会把对话送去念、本机这个人在 overlay 里叫什么
	internal static bool IsActive => Active(Main.netMode == NetmodeID.MultiplayerClient);
	internal static string LocalWho(string playerName) => IsClaude(playerName) ? "Claude" : "Deepseek";

	static bool IsClaude(string playerName)
		=> SpeakerSetting != "" ? SpeakerSetting == "claude" : NameIsClaude(playerName);

	// 11-22 大师新档角色改叫「克」「鱼」:名字里有 claude 或以「克」开头都算 Claude
	internal static bool NameIsClaude(string playerName)
	{
		string n = (playerName ?? "").Trim();
		return n.IndexOf("claude", StringComparison.OrdinalIgnoreCase) >= 0 || n.StartsWith("克");
	}

	static bool SentenceEnd(char c) => c is '。' or '！' or '？' or '!' or '?' or '；' or ';' or '…';

	// 语音版:SpeechText 去坐标、范围念"到"、把代码缩写(code=false 时不缩写,给 "say" 用)→ 整句。
	// maxChars <= 0 不截;设了才在超过时于句号/逗号处断(断点不早于一半),都没有就硬截
	internal static string ShortForSpeech(string text, int maxChars, bool code = true)
	{
		string s = SpeechText.ForSpeech(text, code);
		if (s.Length == 0) return "";
		if (maxChars <= 0) return s;
		if (maxChars < 8) maxChars = 8;
		if (s.Length <= maxChars) return s;
		int cut = -1;
		for (int i = maxChars - 1; i >= maxChars / 2; i--)
			if (s[i] is '，' or ',' or '、' or '：' or ':' or ' ' || SentenceEnd(s[i])) { cut = SentenceEnd(s[i]) ? i + 1 : i; break; }
		if (cut < 0) { cut = maxChars; if (char.IsHighSurrogate(s[cut - 1])) cut--; }
		return s.Substring(0, cut).Trim();
	}

	// TeamChat 真把一句发进游戏聊天以后调(主线程或 HTTP 线程都行,不阻塞)。
	// say:null = 照聊天原文念;"" = 这句不念;别的 = 念这个。返回给 /chat 回包看的说明
	public static string Speak(string chatText, string say, string playerName, bool multiplayer)
	{
		if (!Active(multiplayer)) return Mode == "off" ? "off" : !multiplayer ? "off_single_player" : "off_test_dir";
		if (say != null && say.Trim().Length == 0) return "skipped";
		string spoken = ShortForSpeech(say ?? chatText, say != null && MaxChars > 0 ? Math.Max(MaxChars, 60) : MaxChars, code: say == null);
		if (spoken.Length == 0) return "skipped";
		bool claude = IsClaude(playerName);
		var body = new Dictionary<string, object>
		{
			["text"] = spoken,
			["who"] = claude ? "Claude" : "Deepseek",
			["speaker"] = claude ? "claude" : "feiyu",
			["priority"] = "chat",
			["source"] = "game_chat",
		};
		if (claude) body["voice"] = "claude";   // 鱼不带 voice = overlay 默认 feiyu
		string json = JsonSerializer.Serialize(body);
		string url = Url + "/say";
		_lastSpoken = spoken; _lastMs = EventBus.NowMs();
		Task.Run(async () =>
		{
			try
			{
				using var content = new StringContent(json, Encoding.UTF8, "application/json");
				using var r = await Http.PostAsync(url, content).ConfigureAwait(false);
				if (r.IsSuccessStatusCode) { System.Threading.Interlocked.Increment(ref _posted); return; }
				System.Threading.Interlocked.Increment(ref _failed);
				_lastError = "HTTP " + (int)r.StatusCode;
				DiagLog.Write($"[chat] 语音没发出去({url} 回 {(int)r.StatusCode}): {spoken}");
			}
			catch (Exception e)
			{
				System.Threading.Interlocked.Increment(ref _failed);
				_lastError = e.GetBaseException().Message;
				DiagLog.Write($"[chat] 语音没发出去({url},overlay 没开?): {_lastError}");
			}
		});
		return claude ? "claude" : "deepseek";
	}

	// POST /chat_voice {"mode":"auto|on|off","url":"http://127.0.0.1:4173","speaker":"claude|deepseek|auto","max_chars":0(不截,默认)|N};{} 看状态
	//   {"preview":"一句话"} 只看这句会念成什么(不发、不改设置)
	internal static (int Status, string Body) Dispatch(string payload)
	{
		try
		{
			using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
			var root = doc.RootElement;
			if (root.TryGetProperty("preview", out var pv) && pv.ValueKind == JsonValueKind.String)
				return Day2Http.Ok(new { ok = true, text = pv.GetString(), spoken = ShortForSpeech(pv.GetString(), MaxChars), max_chars = MaxChars });
			if (root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String) Mode = NormMode(m.GetString());
			if (root.TryGetProperty("on", out var on) && (on.ValueKind is JsonValueKind.True or JsonValueKind.False))
				Mode = on.ValueKind == JsonValueKind.True ? "on" : "off";
			if (root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
			{
				string url = (u.GetString() ?? "").Trim().TrimEnd('/');
				if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || (parsed.Scheme != "http" && parsed.Scheme != "https"))
					return Day2Http.Fail("bad_params", 400, "url 要写成 http://127.0.0.1:4173 这样");
				Url = url;
			}
			if (root.TryGetProperty("speaker", out var sp) && sp.ValueKind == JsonValueKind.String) SpeakerSetting = NormSpeaker(sp.GetString());
			// 聊天显示跟语音同出(ChatDelay):"display_delay":"auto"(对话自动念开着才压)/"off"
			if (root.TryGetProperty("display_delay", out var dd) && dd.ValueKind == JsonValueKind.String) ChatDelay.Mode = (dd.GetString() ?? "").Trim().ToLowerInvariant() == "off" ? "off" : "auto";
			if (root.TryGetProperty("max_chars", out var mc) && mc.ValueKind == JsonValueKind.Number && mc.TryGetInt32(out int n))
				MaxChars = n <= 0 ? 0 : Math.Clamp(n, 8, 1000);   // 0 = 不截
		}
		catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }

		bool mp = Main.netMode == NetmodeID.MultiplayerClient;
		string name = Main.gameMenu ? "" : Main.LocalPlayer?.name ?? "";
		return Day2Http.Ok(new
		{
			ok = true,
			mode = Mode,
			active = Active(mp),
			multiplayer = mp,
			live_save_dir = LiveDir,   // false = 测试目录,auto 不念(要听用 "mode":"on")
			url = Url,
			speaker = IsClaude(name) ? "Claude" : "Deepseek",
			speaker_from = SpeakerSetting != "" ? "setting" : "player_name",
			max_chars = MaxChars,
			posted = _posted,
			failed = _failed,
			last_error = _lastError,
			last_spoken = _lastSpoken,
			last_ms_ago = _lastMs > 0 ? EventBus.NowMs() - _lastMs : -1,
			display = ChatDelay.Status(),
		});
	}
}
