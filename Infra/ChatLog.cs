using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra;

// 【克与鱼的游戏内对话实时存档】(11-19 主播:"游戏内的克与鱼的交流有记录吗,如果没有的话单开一个来专门储存这个")。
// 以前只有克那边 jump_trace.log 里混着 [chat] 行(时间是帧数),各场靠 scripts/mp/chat_log_extract.js 事后补录。
// 现在由【服务器】写,只写一份:原版服务器收到玩家说话走 SayChatCommand.ProcessIncomingMessage(之后才广播给所有人),
// 系统公告(boss 召唤、死亡……)不走这里,所以只记玩家聊天;主播在任一窗口手打的字也经过这里。
//   文件:<存档目录的上一层>\chat_log\YYYY-MM-DD_HHMM.txt(HHMM = 这次开服/载入世界的时间)。
//         直播服务器存档目录是 tModLoader-MP\Server → tModLoader-MP\chat_log\;测试 MPTest 同理在 tModLoader-MPTest\chat_log\。
//   头一行:世界名和开始时间;每句一行「HH:mm:ss 角色名: 原话」,电脑真实时间,每句马上追加写盘(崩了也不丢)。
//   分来源:客户端用 /chat 发之前先给服务器发一个 Pk 包报"下一句是 agent 发的"(同一条连接,包比聊天先到);
//   服务器对得上的照常写,对不上的(主播在窗口里手打的)名字后面标「(手打)」。限流排队的句子在真正发出那一刻才报、才发,时间就是发出时间
public class ChatLog : ModSystem
{
	public const byte Pk = 215;
	const int MarkKeepMs = 15000;

	static string _path;
	static readonly object _lock = new();
	static readonly List<(int who, string text, long at)> _marks = new();

	public override void Load() => Terraria.Chat.Commands.On_SayChatCommand.ProcessIncomingMessage += OnSay;
	public override void Unload() => Terraria.Chat.Commands.On_SayChatCommand.ProcessIncomingMessage -= OnSay;

	public override void OnWorldLoad()
	{
		if (!Main.dedServ) return;
		try
		{
			var start = DateTime.Now;
			string root = Path.GetDirectoryName(Main.SavePath.TrimEnd('\\', '/')) ?? Main.SavePath;
			string dir = Path.Combine(root, "chat_log");
			Directory.CreateDirectory(dir);
			_path = Path.Combine(dir, $"{start:yyyy-MM-dd_HHmm}.txt");
			if (!File.Exists(_path))
				File.AppendAllText(_path, $"# 克与鱼的游戏内对话 世界「{Main.worldName}」 开服 {start:yyyy-MM-dd HH:mm:ss}(服务器实时记录;名字后面带「(手打)」的是在游戏窗口里手打的,不是 /chat 发的)\n", new UTF8Encoding(false));
			Console.WriteLine($"[AiTerra] 对话记录写到 {_path}");
		}
		catch (Exception e) { _path = null; Console.WriteLine($"[AiTerra] 对话记录开不了:{e.Message}"); }
	}

	public override void OnWorldUnload() { _path = null; lock (_lock) _marks.Clear(); }

	static void OnSay(Terraria.Chat.Commands.On_SayChatCommand.orig_ProcessIncomingMessage orig, Terraria.Chat.Commands.SayChatCommand self, string text, byte clientId)
	{
		orig(self, text, clientId);
		if (!Main.dedServ || _path == null || string.IsNullOrWhiteSpace(text)) return;
		try
		{
			string name = clientId < Main.maxPlayers && Main.player[clientId] != null ? Main.player[clientId].name : $"玩家{clientId}";
			bool agent = TakeMark(clientId, text);
			string line = $"{DateTime.Now:HH:mm:ss} {name}{(agent ? "" : "(手打)")}: {text.Replace("\r", " ").Replace("\n", " ")}\n";
			lock (_lock) File.AppendAllText(_path, line, new UTF8Encoding(false));
		}
		catch (Exception e) { Console.WriteLine($"[AiTerra] 对话记录写不进去:{e.Message}"); }
	}

	// 这一句是不是 agent 用 /chat 发的(15 秒内报过同一个人同一句话);用掉一个
	static bool TakeMark(int who, string text)
	{
		long now = Environment.TickCount64;
		lock (_lock)
		{
			_marks.RemoveAll(m => now - m.at > MarkKeepMs);
			int i = _marks.FindIndex(m => m.who == who && m.text == text);
			if (i < 0) return false;
			_marks.RemoveAt(i);
			return true;
		}
	}

	// 客户端:/chat 真正发出之前调(先发这个包,再发聊天)
	public static void MarkAgent(string text)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || string.IsNullOrEmpty(text)) return;
		try
		{
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk);
			pk.Write(text);
			pk.Send();
		}
		catch { }
	}

	// 服务器收到"下一句是 agent 发的"
	public static void Receive(BinaryReader reader, int whoAmI)
	{
		string text = reader.ReadString();
		if (!Main.dedServ) return;
		lock (_lock) _marks.Add((whoAmI, text, Environment.TickCount64));
	}
}
