using Terraria.ModLoader;

namespace AiTerra
{
	public class AiTerra : Mod
	{
		// 第一个字节分流:TeamStatus 用 200,WorldSync 用 201~203,其余是 AgentNetwork 的 Message(0..5)
		public override void HandlePacket(System.IO.BinaryReader reader, int whoAmI)
		{
			byte kind = reader.ReadByte();
			if (kind == TeamStatus.PacketId) TeamStatus.Receive(reader, whoAmI);
			else if (kind is WorldSync.Push or WorldSync.State or WorldSync.Req) WorldSync.Receive(kind, reader, whoAmI);
			else if (kind is GiveJob.Req or GiveJob.Ack) GiveJob.Receive(kind, reader, whoAmI);
			else if (kind == Supply.NeedPk) Supply.Receive(reader, whoAmI);
			else if (kind == DebugTime.Pk) DebugTime.Receive(reader, whoAmI);
			else if (kind == DamageMeter.Pk) DamageMeter.Receive(reader, whoAmI);
			else if (kind == PotionPool.Pk) PotionPool.Receive(reader, whoAmI);
			else if (kind == ShimmerItems.Pk) ShimmerItems.Receive(reader, whoAmI);
			else if (kind == AnglerAuto.Pk) AnglerAuto.Receive(reader, whoAmI);
			else if (kind == MapSync.Pk) MapSync.Receive(reader, whoAmI);
			else if (kind == ActionTags.Pk) ActionTags.Receive(reader, whoAmI);
			else if (kind == ChestFinder.Pk) ChestFinder.Receive(reader, whoAmI);
			else if (kind == ChatLog.Pk) ChatLog.Receive(reader, whoAmI);
			else if (kind == SleepRate.Pk) SleepRate.Receive(reader, whoAmI);   // 睡觉固定倍率(11-24,Actions/SleepJob.cs)
			else AgentNetwork.Receive(reader, whoAmI, kind);
		}

		// 改名前叫 TerraBlind:老配置要在 tML 读配置之前复制过来(见 Infra/LegacyMigration.cs)
		public AiTerra() => LegacyMigration.CopyConfig();

		// P 切手动模式(自动战斗/走位暂停)。轮询在 StateSnapshotPlayer.ProcessTriggers
		public static ModKeybind ToggleManual;

		public override void Load()
		{
			MainThread.Remember();   // 加载线程,不一定是游戏线程;进世界后 StateSnapshotPlayer.SetControls 每帧重记
			LegacyMigration.CopyData(this);
			ToggleManual = KeybindLoader.RegisterKeybind(this, "ToggleManual", "P");
			// 原 TerrariaBotMod 的 ModPlayer:在自动加载之后注册,排在最后(见 BotPlayer 上的注释)
			if (Bot.BotBridge.Enabled) AddContent(new Bot.BotPlayer());
			else Logger.Warn("[bot] 旧的 TerrariaBotMod 还开着,7777 桥和憋气反射让给它;请停用 TerrariaBotMod");
			DiagLog.Write("[keybind] ToggleManual=P registered");
		}

		public override void Unload()
		{
			ToggleManual = null;
		}
	}
}
