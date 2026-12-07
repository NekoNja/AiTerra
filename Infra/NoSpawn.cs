using System.Text.Json;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【不刷怪开关】(11-23 主播:"我还希望有个不刷怪的开关来方便测试")。
	// 开着时自然刷怪(含事件怪)一律不刷;已经在场的怪不动,要清用 clear(只清敌怪,不清 boss、城镇 NPC、小动物)。
	// 不存档,重进游戏自动关(免得直播忘了关)。刷怪在服务器算:联机要在服务器端开才有用,这里只管单机/本机当主机
	//   聊天:/nospawn [on|off|clear]      HTTP:POST /no_spawn {"on":true,"clear":true}
	public static class NoSpawn
	{
		public static volatile bool On;

		// 清掉场上的敌怪,返回清了几只
		public static int Clear()
		{
			int n = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!npc.active || npc.townNPC || npc.friendly || npc.boss || npc.CountsAsACritter || npc.lifeMax <= 5) continue;
				if (npc.realLife >= 0 && npc.realLife != i && Main.npc[npc.realLife].boss) continue;   // boss 的身体节
				npc.active = false;
				n++;
			}
			return n;
		}

		public static bool Handles(string path) => path is "/no_spawn";

		public static (int, string) Dispatch(string path, string payload)
		{
			bool? on = null; bool clear = false;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind == JsonValueKind.Object)
				{
					if (o.TryGetProperty("on", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) on = v.GetBoolean();
					clear = o.TryGetProperty("clear", out var c) && c.ValueKind == JsonValueKind.True;
				}
			}
			catch (JsonException) { return (400, "{\"ok\":false,\"error\":\"bad_json\"}"); }
			if (on is bool b) On = b;
			int cleared = 0;
			if (clear && !HttpServerSystem.OnMain(() => Clear(), out cleared, timeoutMs: 3000)) return (503, "{\"ok\":false,\"error\":\"game_busy\"}");
			string mp = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient ? ",\"note\":\"联机客户端开了不管用,刷怪在服务器算\"" : "";
			return (200, "{\"ok\":true,\"no_spawn\":" + (On ? "true" : "false") + ",\"cleared\":" + cleared + mp + "}");
		}
	}

	public class NoSpawnNPC : GlobalNPC
	{
		public override void EditSpawnRate(Player player, ref int spawnRate, ref int maxSpawns)
		{
			if (NoSpawn.On) { spawnRate = int.MaxValue; maxSpawns = 0; }
		}
	}

	public class NoSpawnSystem : ModSystem
	{
		public override void OnWorldUnload() => NoSpawn.On = false;
	}

	public class NoSpawnCommand : ModCommand
	{
		public override CommandType Type => CommandType.Chat;
		public override string Command => "nospawn";
		public override string Usage => "/nospawn [on|off|clear]";
		public override string Description => "测试用:不刷怪开关(不带参数=切换;clear=清掉场上的敌怪)";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			string a = args.Length > 0 ? args[0].ToLowerInvariant() : "";
			if (a == "clear") { caller.Reply($"清掉 {NoSpawn.Clear()} 只敌怪;不刷怪:{(NoSpawn.On ? "开" : "关")}"); return; }
			NoSpawn.On = a switch { "on" => true, "off" => false, _ => !NoSpawn.On };
			int n = NoSpawn.On ? NoSpawn.Clear() : 0;
			caller.Reply(NoSpawn.On ? $"不刷怪:开(顺手清掉 {n} 只敌怪;重进游戏自动关)" : "不刷怪:关");
		}
	}
}
