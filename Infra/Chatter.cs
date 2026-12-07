using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 聊天框里的诊断播报(卡点、脱困、超时、相位…)。录视频时刷屏,而日志里本来就有一份,所以默认不显示。
	// 注意:AgentChat 的 <you → TB> / <TB> 对话是录像的主角,它自己调 Main.NewText,别改成走这里。
	public static class Chatter
	{
		// 现场想看内部状态时用 /tbdiag 打开
		public static bool Diag = false;

		public static void Say(string msg, Color c)
		{
			if (!Diag) return;
			Main.NewText(msg, c);
		}

		public static void Say(string msg, byte r, byte g, byte b) => Say(msg, new Color(r, g, b));

		public static void Say(string msg) => Say(msg, Color.White);
	}

	public class ChatterCommand : ModCommand
	{
		const string Name = "tbdiag";

		public override string Command => Name;
		public override CommandType Type => CommandType.Chat;
		public override string Usage => "/" + Name;
		public override string Description => "游戏内诊断刷屏开关(录视频时关掉)";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			bool on = Chatter.Diag = !Chatter.Diag;
			Main.NewText("[AiTerra] 诊断刷屏 " + (on ? "开" : "关"), 200, 200, 120);
		}
	}
}
