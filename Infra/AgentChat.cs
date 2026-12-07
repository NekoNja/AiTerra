using System;
using System.Collections.Concurrent;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace AiTerra
{
	// /tb <话>:人在游戏里给 agent 下指令。显示在聊天框、进指令队列,同时推一条事件让 agent 立刻知道(不用等它轮询 /instruction)
	public class AgentChatCommand : ModCommand
	{
		const string Name = "tb";
		const string Help = "/" + Name + " <instruction>";

		public override string Command => Name;
		public override CommandType Type => CommandType.Chat;
		public override string Usage => Help;
		public override string Description => "Give the AiTerra agent an instruction";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			string said = string.Join(" ", args);
			if (said.Trim().Length == 0)
			{
				caller.Reply("usage: " + Help);
				return;
			}
			AgentChat.Display("<you → TB> " + said, 120, 200, 255);
			DiagLog.Write("[agent] instruction: " + said);
			AgentChat.Instructions.Enqueue(said);
			DiagLog.Write("[agent] instruction queued: " + said);
			HttpServerSystem.PushEvent("instruction", "{\"text\":\"" + HttpServerSystem.JsonEscPublic(said) + "\"}");
		}
	}

	// agent 说的话进聊天框。Say 可以从任何线程调(HTTP 线程居多),真正上屏在游戏线程的 PostUpdateEverything
	public class AgentChat : ModSystem
	{
		readonly record struct Line(string Text, bool Scripted);

		static readonly ConcurrentQueue<Line> _outbox = new();

		// /tb 收到的指令,agent 经 HTTP 取走
		public static readonly ConcurrentQueue<string> Instructions = new();

		// 脚本硬编的进度播报(bot=true)和 LLM 自己说的话(false)用不同颜色,一眼分得出哪句是"想"出来的
		static readonly Color ScriptedColor = new(140, 170, 200);
		static readonly Color ThoughtColor = new(90, 230, 120);

		// 按屏幕宽度(扣掉 UI 缩放,限制在 100~700 像素)手动折行,每行一条消息,长句不会被截断
		public static void Display(string text, byte r = 255, byte g = 255, byte b = 255)
		{
			int usable = (int)(Main.screenWidth / Main.UIScale) - 40;
			int wrapAt = Math.Clamp(usable, 100, 700);
			string[] pieces = Utils.WordwrapString(text, FontAssets.MouseText.Value, wrapAt, text.Length + 1, out _);
			var color = new Color(r, g, b);
			foreach (string piece in pieces)
			{
				if (piece == null) continue;
				Main.NewText(piece, color);
			}
		}

		public static void Say(string text, bool bot = false) => _outbox.Enqueue(new Line(text, bot));

		public override void PostUpdateEverything()
		{
			while (_outbox.TryDequeue(out var line))
			{
				// 联机时 AI 客户端的话交给网络转发,本地不再显示
				if (AgentNetwork.RelayAgentReply(line.Text)) continue;
				Color c = line.Scripted ? ScriptedColor : ThoughtColor;
				Display("<TB> " + line.Text, c.R, c.G, c.B);
			}
		}

		// 换世界时旧的话和没取走的指令一起作废
		public override void OnWorldUnload()
		{
			_outbox.Clear();
			Instructions.Clear();
		}
	}
}
