using System.Reflection;
using Terraria.ModLoader;

namespace AiTerra
{
	// 氧气保护(原 TerrariaBotMod,11-12 合并进来,在 Bot/Oxygen.cs):水下快没气时它接管身体上浮,再调 Halt.All 把这边的动作全停掉。
	// 合并后直接读 Bot.Oxygen;旧的 TerrariaBotMod 还开着时合并版那份不加载(BotBridge.Enabled),照旧反射读它的
	public static class OxygenRescue
	{
		static FieldInfo _state, _recalls;
		static bool _resolved;

		static void Resolve()
		{
			if (_resolved) return;
			_resolved = true;
			if (!ModLoader.TryGetMod("TerrariaBotMod", out var mod)) return;
			var type = mod.Code.GetType("TerrariaBotMod.Oxygen");
			_state = type?.GetField("State", BindingFlags.Public | BindingFlags.Static);
			_recalls = type?.GetField("Recalls", BindingFlags.Public | BindingFlags.Static);
		}

		// ok、surfacing(上浮中)、emergency(喝药回城中)、recalled(刚被魔镜传走)
		public static string State
		{
			get
			{
				if (Bot.BotBridge.Enabled) return Bot.Oxygen.State;
				Resolve(); return _state?.GetValue(null) as string ?? "ok";
			}
		}

		public static int Recalls
		{
			get
			{
				if (Bot.BotBridge.Enabled) return Bot.Oxygen.Recalls;
				Resolve(); return _recalls?.GetValue(null) is int n ? n : 0;
			}
		}

		public static bool Active => State is "surfacing" or "emergency";
	}
}
