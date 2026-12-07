using System.IO;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【测试调时间,联机也能用】(11-13 主播要联机看战士+法师打双子,双子要晚上召唤)。
	// 单人直接改;联机客户端发包(207)给服务器,服务器改 Main.dayTime/time 再广播 WorldData,所有客户端跟着变
	public static class DebugTime
	{
		public const byte Pk = 207;

		// 认得的名字返回 true
		public static bool Apply(string to)
		{
			switch (to)
			{
				case "night": Main.dayTime = false; Main.time = 0; break;            // 19:30
				case "midnight": Main.dayTime = false; Main.time = 16200; break;     // 0:00
				case "dawn": Main.dayTime = false; Main.time = 32000; break;         // 快天亮
				case "day": Main.dayTime = true; Main.time = 0; break;               // 4:30
				case "noon": Main.dayTime = true; Main.time = 27000; break;
				case "dusk": Main.dayTime = true; Main.time = 53000; break;          // 快天黑
				case "eclipse": Main.dayTime = true; Main.time = 0; Main.eclipse = true; break;
				case "eclipse_off": Main.eclipse = false; break;
				// 霜月/南瓜月(11-20 测狩猎"事件大怪优先"):天黑 + 原版 startSnowMoon/startPumpkinMoon(从第 1 波开始)
				case "frost_moon": Main.dayTime = false; Main.time = 0; Main.startSnowMoon(); break;
				case "pumpkin_moon": Main.dayTime = false; Main.time = 0; Main.startPumpkinMoon(); break;
				case "moon_off": Main.snowMoon = false; Main.pumpkinMoon = false; break;
				// 下雨(11-13 测后台窗口雨滴):原版 StartRain/StopRain,联机由服务器改完广播 WorldData
				case "rain": Main.StartRain(); Main.maxRaining = System.Math.Max(Main.maxRaining, 0.6f); Main.cloudAlpha = Main.maxRaining; break;
				case "rain_off": Main.StopRain(); break;
				// 撒旦军队直接赢/输(11-19 联机第五天 bug 1,/debug_dd2 {"win"|"lose":true} 借这个包让服务器按原版路子结束,见 Dd2.DebugForceEnd)
				case "dd2_win": System.Console.WriteLine("[AiTerra] dd2_win: " + Dd2.DebugForceEnd(true)); break;
				case "dd2_lose": System.Console.WriteLine("[AiTerra] dd2_lose: " + Dd2.DebugForceEnd(false)); break;
				case "": break;
				default: return false;
			}
			return true;
		}

		public static void Send(string to)
		{
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(to ?? "");
			pk.Send();
		}

		public static void Receive(BinaryReader r, int sender)
		{
			string to = r.ReadString();
			if (Main.netMode != NetmodeID.Server) return;
			if (!Apply(to)) return;
			NetMessage.SendData(MessageID.WorldData);
			System.Console.WriteLine($"[AiTerra] 玩家 {sender} 把时间调到 {to}");
		}
	}
}
