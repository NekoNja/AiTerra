using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【「更好的体验」自动入队从来没生效】(11-23 大师档:主播新建的 Nek 进服后不在队伍里,蛋糕块/向日葵这类放置物 buff 共享不到;
	// 主播复现确认就是不同队)。反编译 ImproveGame 1.8.2 ImprovePlayer:
	//   OnEnterWorld 里 TeamAutoJoin 开着就 ShouldUpdateTeam = true,真正 team = 1 + 发包 45 写在 PostUpdate 最末尾;
	//   可 PostUpdate 中间有一句 `if (!ImproveConfigs.Instance.JourneyResearch) return;`(旅行模式研究,默认关),
	//   我们四个目录都没开它,于是入队那段永远执行不到。原来大家在队里是手动点的。
	// 无限 buff 共享(ForEachTeammate)要求两边 team 一样且不是 0,所以没入队 = 不共享。
	// 这里替它做:联机客户端、TeamAutoJoin 开着、本机玩家 team == 0 时,进世界 1 秒后、之后每 5 秒查一次,
	// 拉进别的玩家最多的那个队(都没队就 1 = 红队),发包 45 同步。只管 team 0,自己选了别的队不动。
	// AiTerra 在真人窗口(AiClient=false)里也加载,所以主播的 Nek 也会被拉进去
	public class ImproveTeamJoinFix : ModPlayer
	{
		int _ticks;

		public override void OnEnterWorld() => _ticks = 0;

		public override void PostUpdate()
		{
			if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu || Player.whoAmI != Main.myPlayer) return;
			_ticks++;
			if (_ticks == 30) DiagLog.Write($"[team] {Player.name} 进世界 0.5 秒 team={Player.team}");
			if (_ticks < 60 || _ticks % 300 != 60) return;
			if (Player.team != 0 || !ImproveBags.Loaded || ImproveBags.Cfg("TeamAutoJoin") is not true) return;
			int team = Main.player.Where(o => o.active && o.whoAmI != Player.whoAmI && o.team != 0)
				.GroupBy(o => o.team).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
			if (team == 0) team = 1;
			Player.team = team;
			NetMessage.SendData(MessageID.PlayerTeam, -1, -1, null, Player.whoAmI);
			DiagLog.Write($"[team] {Player.name} 不在队伍里,自动加入 {team} 队(ImproveGame TeamAutoJoin 被 JourneyResearch 挡住)");
		}
	}
}
