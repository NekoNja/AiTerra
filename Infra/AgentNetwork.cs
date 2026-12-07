using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 联机里的"AI 身份":哪个窗口归 AI 开,以及服务器替真人把 /ai 指令转给某个 AI 客户端。
	//
	// 包格式(第一个字节是包号,由 AiTerra.HandlePacket 读掉后再交给 Receive;四端必须同一版,一个字节都不能改):
	//   0 Register    客户端→服务器  (无内容)
	//   1 Request     客户端→服务器  int32 目标AI编号, string 指令
	//   2 Execute     服务器→AI客户端 int32 所有者编号(-1=无), string 指令
	//   3 Result      AI客户端→服务器 string 文本
	//   4 Reply       服务器→某客户端 string 文本
	//   5 Unregister  客户端→服务器  (无内容)
	public class AgentNetwork : ModSystem
	{
		enum Op : byte
		{
			Register = 0,
			Request = 1,
			Execute = 2,
			Result = 3,
			Reply = 4,
			Unregister = 5,
		}

		// 掉线/还没人认领的 AI,自动交给这个名字的玩家
		const string AutoOwnerName = "Reisenberg";

		// ---------------- 谁是 AI ----------------

		// 本窗口归 AI 管:单机,或联机时配置里勾了 AiClient;服务器永远不是。
		// 真人窗口(Nek)这里是 false,所有每帧钩子都靠它放过真人
		public static bool CanAutomate => !Main.dedServ && !ForceHuman && LocalIsAiSide;

		// 12-01 测 /god:环境变量 AITERRA_FORCE_HUMAN=1 时单机也按真人客户端处理
		static readonly bool ForceHuman = EnvVar.Get("FORCE_HUMAN") == "1";

		// HTTP 接口:条件同 CanAutomate 但不看 FORCE_HUMAN(测试时仍要从外面遥控)。真人联机窗口照样不开
		public static bool ServesHttp => !Main.dedServ && LocalIsAiSide;

		static bool LocalIsAiSide => Main.netMode == NetmodeID.SinglePlayer || Config.I.AiClient;

		// ---------------- 服务器端:登记表 ----------------

		// 一个已登记的 AI 客户端
		sealed class Seat
		{
			public int Owner = -1;          // 绑定的真人玩家编号,-1 = 没人管
			public bool AwaitAutoOwner;     // 等着按名字自动认领
		}

		// AI 玩家编号 -> 座位。遍历顺序 = 登记顺序(/ai list 按这个列)
		static readonly Dictionary<int, Seat> Seats = new();

		// ---------------- AI 客户端:自身状态 ----------------

		static bool _announced;          // 已向服务器发过 Register
		static int _master = -1;         // 服务器最近告诉我的所有者
		public static int OwnerPlayer => _master;
		static string _statusShown = ""; // 上次报给所有者的状态
		static uint _statusAt;           // 上次报状态的帧

		// ---------------- 真人客户端:等回复 ----------------

		static bool _waiting;
		static uint _askedAt;
		const uint ReplyTimeoutTicks = 600;   // 10 秒
		const uint StatusMinGapTicks = 60;
		const int RelayChunk = 900;
		const int MaxResultChars = 1024;
		const int MaxCommandChars = 4000;

		static void Log(string text)
		{
			string line = "[ai-net] " + text;
			DiagLog.Write(line);
			ModContent.GetInstance<AiTerra>().Logger.Info(line);
		}

		// ---------------- 发包 ----------------

		// toClient 只有服务器发给指定客户端时才填;客户端发服务器用 -1
		static void Ship(Op op, int toClient = -1, Action<BinaryWriter> body = null)
		{
			ModPacket pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write((byte)op);
			body?.Invoke(pk);
			pk.Send(toClient);
		}

		static void Execute(int bot, int owner, string command)
			=> Ship(Op.Execute, bot, w => { w.Write(owner); w.Write(command); });

		static void Reply(int player, string text)
		{
			Log($"reply to={player} chars={text.Length}");
			Ship(Op.Reply, player, w => w.Write(text));
		}

		static void Report(string text) => Ship(Op.Result, body: w => w.Write(text));

		// ---------------- 世界进出 ----------------

		public override void OnWorldLoad()
		{
			ClearAll();
			RestoreAutoSwitches();
		}

		public override void OnWorldUnload()
		{
			if (CanAutomate) Run("stop");
			ClearAll();
			RestoreAutoSwitches();
		}

		// 退世界时那次 stop 是收工,不是有人叫停。这几个静态开关跨世界存活,
		// 不复位的话回主菜单再进来就一直是人工、自动战斗不打(1102_150339)
		static void RestoreAutoSwitches()
		{
			if (!CanAutomate) return;
			Manual.On = false;
			AgentPermissions.Reset();
			var cfg = Config.I;
			Combat.Enabled = cfg.FightBack;
			Dodge.Enabled = cfg.DodgeBoss;
		}

		static void ClearAll()
		{
			Seats.Clear();
			ForgetRegistration();
			_waiting = false;
		}

		static void ForgetRegistration()
		{
			_announced = false;
			_master = -1;
			_statusShown = "";
			_statusAt = 0;
		}

		// ---------------- 每帧 ----------------

		public override void PostUpdateEverything()
		{
			switch (Main.netMode)
			{
				case NetmodeID.Server:
					ServerTick();
					break;
				case NetmodeID.MultiplayerClient when Main.LocalPlayer.active:
					ClientTick();
					break;
			}
		}

		static void ServerTick()
		{
			// 先拍快照:循环里会删座位
			foreach (var (bot, seat) in Seats.ToArray())
			{
				if (!Main.player[bot].active)
				{
					Seats.Remove(bot);
					continue;
				}
				if (seat.Owner >= 0 && !Main.player[seat.Owner].active) Orphan(bot, seat);
				ClaimForAutoOwner(bot, seat);
			}
		}

		static void ClientTick()
		{
			uint now = Main.GameUpdateCount;
			bool aiSide = Config.I.AiClient;
			if (_waiting && now - _askedAt >= ReplyTimeoutTicks)
			{
				_waiting = false;
				AgentChat.Display("AI 请求已发出，但10秒内未收到服务器回复。请检查双方日志中的 [ai-net]。");
				Log("reply timeout");
			}

			if (!aiSide)
			{
				// 运行中把 AiClient 关了:停手、通知服务器注销
				if (!_announced) return;
				Run("stop");
				Ship(Op.Unregister);
				ForgetRegistration();
				return;
			}

			if (!_announced)
			{
				Log($"register player={Main.myPlayer}");
				Ship(Op.Register);
				_announced = true;
			}

			// 有主人才汇报;最多每秒一次,且状态变了才发
			bool due = _master >= 0 && now - _statusAt >= StatusMinGapTicks;
			if (!due) return;
			string s = StatusLine();
			if (s == _statusShown) return;
			_statusShown = s;
			_statusAt = now;
			Report(s);
		}

		// ---------------- 服务器端:座位操作 ----------------

		// 所有者走了:AI 先停,挂回待认领
		static void Orphan(int bot, Seat seat)
		{
			seat.Owner = -1;
			seat.AwaitAutoOwner = true;
			Execute(bot, -1, "stop");
		}

		static void ClaimForAutoOwner(int bot, Seat seat)
		{
			if (!seat.AwaitAutoOwner || seat.Owner >= 0) return;
			int who = Enumerable.Range(0, Main.maxPlayers).FirstOrDefault(p =>
				p != bot && Main.player[p].active && Main.player[p].name == AutoOwnerName, -1);
			if (who < 0) return;
			seat.Owner = who;
			seat.AwaitAutoOwner = false;
			Log($"default owner bot={bot} owner={who} name={AutoOwnerName}");
			Execute(bot, who, "status");
		}

		public static void Disconnect(int player)
		{
			if (Main.netMode != NetmodeID.Server) return;
			Seats.Remove(player);
			foreach (var pair in Seats)
				if (pair.Value.Owner == player) Orphan(pair.Key, pair.Value);
		}

		// ---------------- 真人发请求 ----------------

		public static void Request(int bot, string command)
		{
			string verb = command.Split(' ')[0];
			Log($"request player={Main.myPlayer} bot={bot} action={verb}");
			Ship(Op.Request, body: w => { w.Write(bot); w.Write(command); });
			_askedAt = Main.GameUpdateCount;
			_waiting = true;
			AgentChat.Display(command == "list" ? "正在向服务器查询 AI 玩家……" : "AI 请求已发往服务器。");
		}

		// AI 客户端把自己的长回复转给所有者,按 900 字一段切。不在联机 AI 身份或没人管时返回 false,调用方自己显示
		public static bool RelayAgentReply(string text)
		{
			bool relaying = Main.netMode == NetmodeID.MultiplayerClient && Config.I.AiClient && _master >= 0;
			if (!relaying) return false;
			int pos = 0;
			while (pos < text.Length)
			{
				int len = Math.Min(RelayChunk, text.Length - pos);
				Report(text.Substring(pos, len));
				pos += len;
			}
			return true;
		}

		// ---------------- 收包 ----------------

		public static void Receive(BinaryReader reader, int sender, byte kind)
		{
			var op = (Op)kind;   // 包号字节已被 AiTerra.HandlePacket 读掉
			if (op != Op.Result) Log($"receive mode={Main.netMode} sender={sender} type={op}");
			if (Main.netMode == NetmodeID.Server) OnServer(reader, sender, op);
			else if (Main.netMode == NetmodeID.MultiplayerClient) OnClient(reader, op);
		}

		static void OnServer(BinaryReader reader, int sender, Op op)
		{
			bool senderOk = sender >= 0 && sender < Main.maxPlayers && Main.player[sender].active;
			if (!senderOk)
			{
				Log($"reject inactive sender={sender}");
				return;
			}
			switch (op)
			{
				case Op.Register:
					if (!Seats.TryGetValue(sender, out Seat fresh))
						Seats.Add(sender, fresh = new Seat { AwaitAutoOwner = true });
					ClaimForAutoOwner(sender, fresh);
					break;

				case Op.Unregister:
					if (Seats.Remove(sender, out Seat gone) && gone.Owner >= 0)
						Reply(gone.Owner, $"AI[{sender}] 已关闭 AI 身份并解除绑定。");
					break;

				case Op.Result:
					string text = reader.ReadString();
					if (text.Length > MaxResultChars) break;
					if (Seats.TryGetValue(sender, out Seat from) && from.Owner >= 0)
						Reply(from.Owner, $"AI[{sender}] {text}");
					break;

				case Op.Request:
					int target = reader.ReadInt32();
					string line = reader.ReadString();
					if (line.Length <= MaxCommandChars && Route(sender, target, line) is string answer)
						Reply(sender, answer);
					break;
			}
		}

		// 处理一条 /ai 请求;返回要回给请求者的话,null 表示不用回(结果会由 AI 客户端经 Result 回来)
		static string Route(int sender, int bot, string command)
		{
			if (command == "list") return ListSeats();

			// 注意先查表再碰 Main.player[bot]:bot 可能是 -1 之类的越界值
			if (bot == sender || !Seats.TryGetValue(bot, out Seat seat) || !Main.player[bot].active)
				return "目标 AI 不在线。先 /ai list。";

			if (command == "bind" && seat.Owner == -1)
			{
				seat.Owner = sender;
				seat.AwaitAutoOwner = false;
				Execute(bot, sender, "status");
				return null;
			}
			if (seat.Owner != sender) return "你没有绑定此 AI。";

			if (command == "unbind")
			{
				seat.AwaitAutoOwner = false;
				seat.Owner = -1;
				Execute(bot, -1, "stop");
				return "已解除绑定并停止 AI。";
			}

			Execute(bot, sender, command);
			return null;
		}

		static string ListSeats()
		{
			var online = Seats.Where(e => Main.player[e.Key].active)
				.Select(e => $"{e.Key}:{Main.player[e.Key].name} 所有者={e.Value.Owner}")
				.ToList();
			return online.Count > 0 ? string.Join("; ", online) : "没有 AI 在线。";
		}

		static void OnClient(BinaryReader reader, Op op)
		{
			if (op == Op.Reply)
			{
				_waiting = false;
				AgentChat.Display(reader.ReadString());
				return;
			}
			// 只有 AI 客户端执行;真人窗口收到也不读不跑。先读所有者再读指令
			if (op != Op.Execute || !Config.I.AiClient) return;
			_master = reader.ReadInt32();
			Report(Run(reader.ReadString()));
		}

		// ---------------- AI 客户端执行指令 ----------------

		static string StatusLine()
			=> $"寻路={RecedingNav.Active}/{RecedingNav.LastStop}; 战斗={Combat.Enabled}; 闪避={Dodge.Enabled}";

		static string Run(string command)
		{
			string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (words.Length == 0) return "空指令。";
			return words[0] switch
			{
				"status" => StatusLine(),
				"stop" => StopEverything(),
				"fight" => StartFighting(),
				"goto" => GoTo(words),
				_ => "支持 status、start、fight、goto X Y、stop。",
			};
		}

		// 全停并转人工:关两个自动开关、转人工、收战斗、清按键队列和远程任务、丢掉待执行的控制帧,最后 Halt 汇总报告
		static string StopEverything()
		{
			Dodge.Enabled = Combat.Enabled = false;
			Manual.On = true;
			Combat.Stop();
			KeyPress.Clear();
			StateSnapshotPlayer.StopRemoteTask();
			HttpServerSystem.PendingControl = null;
			return Halt.All();
		}

		static string StartFighting()
		{
			StopEverything();
			Dodge.Enabled = Combat.Enabled = true;
			Manual.On = false;
			return "战斗与闪避已开启。";
		}

		static string GoTo(string[] words)
		{
			// 只收 goto X Y
			if (words.Length != 3
				|| !TileCoord(words[1], Main.maxTilesX, out int x)
				|| !TileCoord(words[2], Main.maxTilesY, out int y))
				return "用法: goto <方块X> <方块Y>";
			StopEverything();
			RecedingNav.Start(x, y);
			return $"前往 ({x},{y})。";
		}

		// 坐标不能贴世界边:有效范围 [1, size-2]
		static bool TileCoord(string text, int size, out int v)
			=> int.TryParse(text, out v) && v >= 1 && v < size - 1;
	}

	// 玩家掉线时让服务器解绑他名下的 AI
	public class AgentConnectionPlayer : ModPlayer
	{
		public override void PlayerDisconnect()
		{
			int who = Player.whoAmI;
			AgentNetwork.Disconnect(who);
		}
	}

	// 真人在聊天框里用:/ai list,或 /ai <AI编号> <指令...>,指令原样拼回一行发给服务器
	public class AiCommand : ModCommand
	{
		const string HelpText = "AI 玩家: /ai list 或 /ai <玩家编号> bind|unbind|status|task 指令|rules JSON|start|fight|goto X Y|stop";

		public override string Command => "ai";
		public override string Description => HelpText;
		public override CommandType Type => CommandType.Chat;

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			DiagLog.Write("[ai-net] command mode=" + Main.netMode + " input=" + input);
			bool multiplayer = Main.netMode == NetmodeID.MultiplayerClient;
			if (!multiplayer)
			{
				caller.Reply("/ai 用于多人游戏。");
			}
			else if (args is ["list"])
			{
				AgentNetwork.Request(-1, "list");
			}
			else if (args.Length >= 2 && int.TryParse(args[0], out int bot))
			{
				AgentNetwork.Request(bot, string.Join(" ", args.Skip(1)));
			}
			else
			{
				caller.Reply(HelpText);
			}
		}
	}
}
