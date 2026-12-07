using System;
using System.Reflection;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【AI 角色用 1.4.5 的快速复活】(11-23 主播:"快速复活是145新加的功能,当死亡时场上没有boss可以空格快速复活,但是agent有这个功能吗")。
	// Port145 g-respawn-skip 只在画「你死了」界面时读 PlayerInput.Triggers.Current.Jump(真人按键),
	// 机器人走 SetControls 按不到,所以 AI 一直干等倒计时。这里在 AI 客户端上替它按:
	// 本机玩家死着、Port145 这个开关开着、Port145 自己的 AllowsRespawnTimerSkip 说能跳(死满 90 帧、附近没挡复活的 boss/入侵怪、
	// 不在霜月/南瓜月/撒旦)→ respawnTimer = 1(和 1.4.5 SkipRespawnTime 一样)。判定直接反射调 Port145 那个函数,不自己抄一份。
	// 真人窗口(AiClient=false)不动,主播自己按空格。/quick_respawn {"on":false} 关
	public class QuickRespawn : ModPlayer
	{
		public static bool Enabled = true;
		public static string Last = "";
		static MethodInfo _allows;
		static bool _looked;

		static bool Allows(Player p)
		{
			if (!_looked)
			{
				_looked = true;
				try
				{
					_allows = ModLoader.TryGetMod("Port145", out Mod m)
						? m.Code?.GetType("Port145.Content.GRespawnSkip.GRespawnSkipSystem")?.GetMethod("AllowsRespawnTimerSkip", BindingFlags.Static | BindingFlags.Public)
						: null;
				}
				catch (Exception) { _allows = null; }
			}
			if (_allows == null) return false;
			try { return _allows.Invoke(null, new object[] { p }) is true; }
			catch (Exception) { return false; }
		}

		public override void PreUpdate()
		{
			if (!Enabled || Player.whoAmI != Main.myPlayer || Main.netMode == NetmodeID.Server || !Player.dead) return;
			if (Main.netMode == NetmodeID.MultiplayerClient && !Config.I.AiClient) return;
			if (Player.respawnTimer <= 1 || !Port145Compat.SwitchOn("g-respawn-skip") || !Allows(Player)) return;
			Last = $"{DateTime.Now:HH:mm:ss} 跳过复活等待(剩 {Player.respawnTimer / 60f:0.0} 秒)";
			DiagLog.Write("[respawn] " + Last);
			Player.respawnTimer = 1;
		}

		internal static string Status() =>
			"{\"ok\":true,\"on\":" + (Enabled ? "true" : "false")
			+ ",\"port145_switch\":" + (Port145Compat.SwitchOn("g-respawn-skip") ? "true" : "false")
			+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\""
			+ ",\"note\":\"死了 1.5 秒后、附近没有 boss/入侵怪、不在霜月南瓜月撒旦时自动跳过复活等待(1.4.5 按跳跃跳过);只在 AI 客户端\"}";
	}
}
