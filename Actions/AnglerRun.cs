using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 渔夫任务。看今天要什么鱼,钓到了走过去交。一天一次,黎明换任务。
	// 交任务照抄原版聊天框的按钮(Main.GUIChatDrawInner)
	public static class AnglerRun
	{
		const float TalkPx = 8 * 16f;

		static bool _running;
		static int _who = -1;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _running;
		// 这次开游戏以来交了几次(测试数数用)
		public static int TotalTurnedIn;

		public static int QuestFish => Main.anglerQuestItemNetIDs[Main.anglerQuest];

		public static bool DoneToday(Player p) => Main.anglerQuestFinished || Main.anglerWhoFinishedToday.Contains(p.name);

		// 醒着的或者海边睡着的,都能找到
		public static int FindAngler()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type is NPCID.Angler or NPCID.SleepingAngler) return i;
			return -1;
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			int who = FindAngler();
			var sb = new StringBuilder();
			sb.Append("{\"fish\":\"").Append(HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(QuestFish))).Append('"')
			  .Append(",\"fish_id\":").Append(QuestFish)
			  .Append(",\"quest\":\"").Append(HttpServerSystem.JsonEscPublic(Lang.AnglerQuestChat(false))).Append('"')
			  .Append(",\"done_today\":").Append(DoneToday(p) ? "true" : "false")
			  .Append(",\"has_fish\":").Append(p.HasItem(QuestFish) ? "true" : "false")
			  .Append(",\"finished_total\":").Append(p.anglerQuestsFinished)
			  .Append(",\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"');
			if (who >= 0)
				sb.Append(",\"angler\":[").Append((int)(Main.npc[who].Center.X / 16f)).Append(',').Append((int)(Main.npc[who].Center.Y / 16f)).Append(']')
				  .Append(",\"asleep\":").Append(Main.npc[who].type == NPCID.SleepingAngler ? "true" : "false");
			return sb.Append('}').ToString();
		}

		public static bool StartTurnIn(out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player"
				: DoneToday(p) ? "done_today"
				: !p.HasItem(QuestFish) ? "no_quest_fish"
				: FindAngler() < 0 ? "no_angler" : "";
			if (why.Length > 0) return false;

			_who = FindAngler();
			_running = true;
			Outcome = "running";
			Reason = "";
			if (Vector2.Distance(p.Center, Main.npc[_who].Center) > TalkPx)
				RecedingNav.Start((int)(Main.npc[_who].Center.X / 16f), (int)(Main.npc[_who].Center.Y / 16f), RecedingNav.Mode.Near);
			DiagLog.Write($"[angler] 去交 {Lang.GetItemNameValue(QuestFish)}");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!_running) return;
			RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_running = false;
			Outcome = outcome;
			Reason = reason;
			DiagLog.Write($"[angler] 结束 {outcome} {reason}");
		}

		public static void Tick()
		{
			if (!_running || RecedingNav.Active) return;
			var p = Main.LocalPlayer;
			var npc = Main.npc[_who];
			if (p == null || p.dead) { Finish("failed", "player_dead"); return; }
			if (!npc.active || npc.type is not (NPCID.Angler or NPCID.SleepingAngler)) { Finish("failed", "no_angler"); return; }
			if (Vector2.Distance(p.Center, npc.Center) > TalkPx) { Finish("failed", "走不到渔夫那里 " + RecedingNav.LastStop); return; }

			if (npc.type == NPCID.SleepingAngler) npc.Transform(NPCID.Angler);
			int slot = p.FindItem(QuestFish);
			if (slot < 0) { Finish("failed", "no_quest_fish"); return; }

			var fish = p.inventory[slot];
			if (--fish.stack <= 0) p.inventory[slot] = new Item();
			Terraria.Audio.SoundEngine.PlaySound(SoundID.Chat);
			p.anglerQuestsFinished++;
			p.GetAnglerReward(npc, QuestFish);
			Main.anglerQuestFinished = true;
			// 【联机要告诉服务器】(11-15):原版聊天框按钮在联机时发 75 号消息,服务器把名字记进今天交过的名单;
			// 以前只改本地,服务器不知道,换天以后的状态也对不上
			if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.AnglerQuestFinished);
			else Main.anglerWhoFinishedToday.Add(p.name);
			TotalTurnedIn++;
			EventBus.Emit("angler_turned_in", "{\"fish\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(QuestFish)) + "\",\"finished_total\":" + p.anglerQuestsFinished + "}");
			Finish("done", "");
		}
	}
}
