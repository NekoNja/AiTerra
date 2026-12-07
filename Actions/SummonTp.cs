using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【召唤完传到队友身边】(11-15 主播:"召唤 boss 后,召唤者可以 tp 回到另一个角色位置,比如打骷髅王时召唤后需要立即 tp 到鱼,
	// 不然的话搭建的平台就白做了")。11-14 第二场骷髅王:Claude 在地牢老人那召唤,是手动 /tp_mate 回刷怪场2 的。
	// 我们发起召唤(SummonJob 用召唤物、老人那选诅咒)时 Arm;之后 ArmTicks 帧内出现了 Arm 时没有的 boss,
	// 队友离自己 FarCells 格以上就 TeleportToMate(原版队内传送,"更好的体验"开着就不要虫洞药水)。联机才有,/summon_tp {"on":false} 关
	public static class SummonTp
	{
		public static bool Enabled = true;
		const int ArmTicks = 20 * 60, FarCells = 50;

		static uint _armedAt;
		static bool _armed;
		static string _why = "";
		static readonly HashSet<int> _before = new();
		public static string Last = "";

		public static void Arm(string why)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient || !Enabled) return;
			_armed = true; _armedAt = Main.GameUpdateCount; _why = why;
			_before.Clear();
			for (int i = 0; i < Main.maxNPCs; i++) if (Main.npc[i].active && Main.npc[i].boss) _before.Add(i);
			DiagLog.Write($"[summon-tp] 记下:{why},{ArmTicks / 60} 秒内出 boss 就传到队友身边");
		}

		const int MaxCells = 350;
		// 会一路追着目标飞/传送过来的 boss(穿墙飞、或者原版会瞬移到目标身边)
		public static bool Follows(int type) => type is NPCID.EyeofCthulhu or NPCID.SkeletronHead or NPCID.TheDestroyer
			or NPCID.Retinazer or NPCID.Spazmatism or NPCID.SkeletronPrime or NPCID.HallowBoss or NPCID.KingSlime
			or NPCID.BrainofCthulhu or NPCID.EaterofWorldsHead;

		public static void Tick()
		{
			if (!_armed) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) return;
			if (NurseRetreat.Active) return;
			if (Main.GameUpdateCount - _armedAt > ArmTicks) { _armed = false; Last = $"{_why}:{ArmTicks / 60} 秒内没见到 boss,不传"; DiagLog.Write("[summon-tp] " + Last); return; }
			NPC boss = null;
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].boss && !_before.Contains(i)) { boss = Main.npc[i]; break; }
			if (boss == null) return;
			_armed = false;
			Player mate = null;
			float best = float.MaxValue;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var o = Main.player[i];
				if (i == p.whoAmI || o == null || !o.active || o.dead) continue;
				float d = Vector2.Distance(p.Center, o.Center);
				if (d < best) { best = d; mate = o; }
			}
			if (mate == null) { Last = $"{boss.TypeName} 出来了,没有队友在线"; DiagLog.Write("[summon-tp] " + Last); return; }
			if (best < FarCells * 16f) { Last = $"{boss.TypeName} 出来了,{mate.name} 就在 {(int)(best / 16f)} 格内,不用传"; DiagLog.Write("[summon-tp] " + Last); return; }
			// 【不追人的 boss 不传、太远不传】(11-18 联机第四天 bug 3.1:神圣召出史莱姆皇后后立刻传回 800 格外的鱼身边,皇后一秒脱战)。
			// 只有会飞过来追人的 boss(眼、骷髅王、机械三王、光女……)传过去它会跟着;史莱姆皇后、肉山、世纪之花、石巨人、蜂王、猪鲨这类
			// 不跟/出了地形就狂暴,传走就脱战。会跟的也只在 MaxCells 格内传(再远 boss 也追丢)
			if (!Follows(boss.type)) { Last = $"{boss.TypeName} 出来了,它不会跟过去(传走就脱战),留在这里打;{mate.name} 在 {(int)(best / 16f)} 格外"; DiagLog.Write("[summon-tp] " + Last); EventBus.Emit("summon_tp", "{\"ok\":false,\"boss\":\"" + HttpServerSystem.JsonEscPublic(boss.TypeName) + "\",\"why\":\"boss_does_not_follow\"}"); return; }
			if (best > MaxCells * 16f) { Last = $"{boss.TypeName} 出来了,{mate.name} 在 {(int)(best / 16f)} 格外(>{MaxCells}),太远 boss 追不过去,不传"; DiagLog.Write("[summon-tp] " + Last); EventBus.Emit("summon_tp", "{\"ok\":false,\"boss\":\"" + HttpServerSystem.JsonEscPublic(boss.TypeName) + "\",\"why\":\"mate_too_far\"}"); return; }
			string r = TeleportToMate.Go(p, mate.name, out bool ok);
			Last = ok ? $"{boss.TypeName} 出来了,传到 {mate.name} 身边({(int)(best / 16f)} 格外)" : $"{boss.TypeName} 出来了,想传到 {mate.name} 身边没成:{r}";
			DiagLog.Write("[summon-tp] " + Last);
			EventBus.Emit("summon_tp", "{\"ok\":" + (ok ? "true" : "false") + ",\"boss\":\"" + HttpServerSystem.JsonEscPublic(boss.TypeName) + "\",\"to\":\""
				+ HttpServerSystem.JsonEscPublic(mate.name) + "\",\"result\":\"" + HttpServerSystem.JsonEscPublic(r) + "\"}");
		}
	}
}

namespace AiTerra
{
	// 选完诅咒 5 秒内看骷髅王出没出来(11-15 诊断"诅咒要试好几次"):日志 + curse_result 事件
	public static class CurseWatch
	{
		static uint _at; static bool _on;
		public static void Start() { _on = true; _at = Main.GameUpdateCount; }
		public static void Tick()
		{
			if (!_on) return;
			bool there = NPC.AnyNPCs(NPCID.SkeletronHead);
			uint dt = Main.GameUpdateCount - _at;
			if (!there && dt < 5 * 60) return;
			_on = false;
			string r = there ? $"骷髅王 {dt} 帧后出来了" : "5 秒还没出骷髅王(服务器没生成,或者生成了这边看不到)";
			DiagLog.Write("[curse] " + r);
			EventBus.Emit("curse_result", "{\"ok\":" + (there ? "true" : "false") + ",\"frames\":" + dt + "}");
		}
	}
}
