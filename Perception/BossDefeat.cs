using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace AiTerra
{
	// 11-14 主播:"很多情况下 dsh 和 claude 都不能接收到第一手 boss 打完/消失的消息"。
	// 以前只靠 TaskWatcher 每 10 帧扫 NPC 表、boss 不见了按剩余血量猜是不是打死。这里补一个原版的权威信号:
	//   原版 NPC.DoDeathEvents_CelebrateBossDeath(IL 核对):单机 Main.NewText("Announcement.HasBeenDefeated_Single/Plural"),
	//   服务器 ChatHelper.BroadcastChatMessage(NetworkText.FromKey(同一个 key, boss 名), 颜色, -1) → 客户端走 ChatHelper.DisplayMessage(作者 255)。
	// 单机挂 CelebrateBossDeath,联机客户端挂 DisplayMessage 认 key。都发 boss_defeated {name, text}。
	// 双子魔眼要两只都死才公告一次("双子魔眼已被打败!");世界吞噬怪最后一节死了才公告。
	public class BossDefeat : ModSystem
	{
		static FieldInfo _textF, _subsF;
		// TaskWatcher 判 boss_gone 是打死还是跑了:3 秒内有过公告就算打死
		public static long LastDefeatMs;
		public static string LastDefeatName = "";

		public override void Load()
		{
			if (Main.dedServ) return;
			const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
			_textF = typeof(NetworkText).GetField("_text", F);
			_subsF = typeof(NetworkText).GetField("_substitutions", F);
			On_ChatHelper.DisplayMessage += OnDisplay;
			On_NPC.DoDeathEvents_CelebrateBossDeath += OnCelebrate;
		}

		public override void Unload()
		{
			if (Main.dedServ) return;
			On_ChatHelper.DisplayMessage -= OnDisplay;
			On_NPC.DoDeathEvents_CelebrateBossDeath -= OnCelebrate;
			LastDefeatMs = 0; LastDefeatName = "";
		}

		public static bool DefeatedRecently(int withinMs = 3000) => LastDefeatMs > 0 && EventBus.NowMs() - LastDefeatMs <= withinMs;

		static void OnCelebrate(On_NPC.orig_DoDeathEvents_CelebrateBossDeath orig, NPC self, string typeName)
		{
			orig(self, typeName);
			try
			{
				if (Main.netMode != NetmodeID.SinglePlayer) return;   // 服务器那份由客户端从聊天里认
				string name = self.type is NPCID.Retinazer or NPCID.Spazmatism ? Language.GetTextValue("Enemies.TheTwins")
					: !string.IsNullOrEmpty(typeName) ? typeName : self.FullName;
				Mark(name, Language.GetTextValue("Announcement.HasBeenDefeated_Single", name));
			}
			catch (Exception e) { DiagLog.Write("[boss] celebrate hook failed: " + e.Message); }
		}

		static void OnDisplay(On_ChatHelper.orig_DisplayMessage orig, NetworkText text, Color color, byte author)
		{
			orig(text, color, author);
			try
			{
				if (Main.netMode != NetmodeID.MultiplayerClient || author != 255 || text == null || _textF == null) return;
				string key = _textF.GetValue(text) as string;
				if (key != "Announcement.HasBeenDefeated_Single" && key != "Announcement.HasBeenDefeated_Plural") return;
				string name = "";
				if (_subsF?.GetValue(text) is object[] subs && subs.Length > 0) name = subs[0]?.ToString() ?? "";
				Mark(name, text.ToString());
			}
			catch (Exception e) { DiagLog.Write("[boss] announcement hook failed: " + e.Message); }
		}

		static void Mark(string name, string text)
		{
			LastDefeatMs = EventBus.NowMs();
			LastDefeatName = name ?? "";
			TaskWatcher.NoteDefeat(LastDefeatName);
			EventBus.Emit("boss_defeated", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(LastDefeatName) + "\",\"text\":\""
				+ HttpServerSystem.JsonEscPublic(text ?? "") + "\"}");
			DiagLog.Write($"[boss] defeated: {name} ({text})");
		}
	}
}
