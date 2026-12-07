using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【/god:真人客户端借 AI 的自动战斗】12-01 主播:"给 Nek 客户端的,输入 /god,可以获得 ai 的自动战斗,再次输入取消"。
	// 真人客户端(Nek 这种)AiClient 关着,AgentNetwork.CanAutomate = false,StateSnapshotPlayer 开头直接 return,AI 一概不管。
	// 开了 /god 只补跑战斗那一截:走位(Dodge)、出手(Combat)、地狱烙印举盾、克苏鲁之盾格挡,和它们帧末要的采样
	// (PhysicsSimulator.CaptureBaked、BossFire / ShotLedger 记账)以及战斗录像;寻路、挖矿、拾取、插火把、自动喝药全不碰。
	// 玩家自己按方向/跳/钩时走位那一帧让开(Dodge 的 manualInput),松手接着躲。只在本机生效、不存档,退出世界自动关。
	// AI 客户端(CanAutomate = true)本来就在自动打,输 /god 只回一句提示
	public static class GodMode
	{
		public static bool On;

		// 帧内:先清轴锁,再走位、出手、格挡,最后把钩爪瞄准补回去
		public static void Tick(Player p)
		{
			AxisLock.Sweep();
			Dodge.Tick(); Combat.Tick();
			ShieldParry.Tick(p);
			DashParry.Tick(p);
			JevariaCombat.GameMovement.ReassertHookAim();
		}

		// 帧末:录像落盘,再给物理模型和弹幕账本采样
		public static void PostUpdate(Player p)
		{
			FightRecorder.Flush(p);
			PhysicsSimulator.CaptureBaked(p);
			BossFire.Observe(p);
			ShotLedger.Observe(p);
		}

		public static string Toggle()
		{
			if (AgentNetwork.CanAutomate)
				return "这个客户端本来就是 AI 在控制,自动战斗一直开着,/god 不用开。";
			On = !On;
			return On ? SwitchOn() : SwitchOff(Main.LocalPlayer);
		}

		static string SwitchOn()
		{
			Combat.Enabled = Dodge.Enabled = true;
			Manual.On = false;
			DiagLog.Write("[god] 真人客户端打开 AI 自动战斗");
			return "已开启 AI 自动战斗(走位+攻击)。自己按方向键时走位会让开;再输入 /god 关闭。";
		}

		static string SwitchOff(Player me)
		{
			Dodge.YieldForWork();
			if (me != null) BossFire.End(me);
			DiagLog.Write("[god] 真人客户端关闭 AI 自动战斗");
			return "已关闭 AI 自动战斗,操作交还给你。";
		}
	}

	// 聊天框 /god:开关上面那个
	public class GodCommand : ModCommand
	{
		public override string Command => "god";
		public override CommandType Type => CommandType.Chat;
		public override string Description => "真人客户端:开/关 AI 自动战斗(走位+攻击),再输入一次关闭";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			string reply = GodMode.Toggle();
			caller.Reply(reply);
		}
	}

	public class GodModeSystem : ModSystem
	{
		// 离开世界就关,下次进来是真人自己操作
		public override void OnWorldUnload() { GodMode.On = false; }
	}
}
