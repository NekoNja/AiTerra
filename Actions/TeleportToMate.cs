using System.Linq;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【传到队友身边】(11-13 主播装了「更好的体验」要测 tp):原版队内传送 = 全屏地图上点同队队友的头像,
	// 要背包/虚空袋里有虫洞药水(Player.HasUnityPotion),传完扣一瓶(TakeUnityPotion),走 Player.UnityTeleport(队友 position):
	// Teleport(style 3) + 发 65 号包让服务器同步。「更好的体验」的无条件队内传送(NoConditionTP)把药水这一条去掉、也不扣。
	// 这里照原版:有药或 NoConditionTP 开着才传;队友要同队(team≠0)、活着。只在联机。传之前停掉自己的导航(路线作废)
	public static class TeleportToMate
	{
		// 11-28 G5(第 20 条:第一把月总复活后 tp 鱼失败,没留原因,后来团灭)。返回值还是短错误码(调用方照旧用),
		// 具体原因写在 LastWhy:谁不在、谁死了还要几秒复活、不同队、没药;校验失败(Tick)也写:离队友多远、补发过没有
		public static string LastWhy = "";

		public static string Go(Player p, string who, out bool ok)
		{
			ok = false;
			LastWhy = "";
			if (Main.netMode != NetmodeID.MultiplayerClient) { LastWhy = "只有联机才有队内传送"; return "multiplayer_only"; }
			if (p.dead) { LastWhy = $"自己死了,还有 {(p.respawnTimer + 59) / 60} 秒复活"; return "dead"; }
			if (p.team == 0) { LastWhy = "自己没在队伍里(原版地图上没队伍的看不到队友头像)"; return "no_team"; }   // 原版地图上没队伍的看不到队友头像
			var mates = Enumerable.Range(0, Main.maxPlayers).Select(i => Main.player[i])
				.Where(o => o != null && o.active && o.whoAmI != p.whoAmI && !o.dead && o.team == p.team).ToList();
			// 点名的那个人在不在、为什么不能传(死了/不同队),先写清楚
			// 【12-02 克 K20】以前名字对不上时退回"互相包含"(who.Contains(o.name) 也算),"鱼2"/"Nek2" 这类短名字容易认错人。
			// 现在:先完全一样,再不分大小写一样,最后才是包含 —— 而且只有唯一一个人对得上才用,多个对得上报出来让 agent 写全名
			var others0 = Enumerable.Range(0, Main.maxPlayers).Select(i => Main.player[i]).Where(o => o != null && o.active && o.whoAmI != p.whoAmI).ToList();
			string ambiguous = "";
			var named = string.IsNullOrWhiteSpace(who) ? null : Pick(others0, who, out ambiguous);
			if (ambiguous.Length > 0) { LastWhy = $"「{who}」对得上好几个人:{ambiguous},写全名"; return "teammate_ambiguous"; }
			if (named != null && named.dead) { LastWhy = $"{named.name} 死了,还有 {(named.respawnTimer + 59) / 60} 秒复活(原版不能传到死人身边)"; return "teammate_dead"; }
			if (named != null && named.team != p.team) { LastWhy = $"{named.name} 不在同一队(他 team={named.team},自己 team={p.team}),原版只能传给同队的"; return "teammate_not_in_team"; }
			if (mates.Count == 0)
			{
				var others = Enumerable.Range(0, Main.maxPlayers).Select(i => Main.player[i]).Where(o => o != null && o.active && o.whoAmI != p.whoAmI).ToList();
				LastWhy = others.Count == 0 ? "服里没有别人" : "同队的队友都不能传:" + string.Join("、", others.Select(o => o.name + (o.dead ? $"(死了,{(o.respawnTimer + 59) / 60} 秒后复活)" : o.team != p.team ? $"(不同队 team={o.team})" : "")));
				return "no_teammate";
			}
			var mate = string.IsNullOrWhiteSpace(who) ? mates[0] : Pick(mates, who, out _);
			if (mate == null) { LastWhy = $"没有叫「{who}」的队友;能传的:" + string.Join("、", mates.Select(o => o.name)); return "teammate_not_found"; }
			bool free = ImproveBags.NoConditionTP();
			if (!free && !p.HasUnityPotion()) { LastWhy = "背包/虚空袋里没有虫洞药水,「更好的体验」无条件队内传送也没开"; return "no_wormhole_potion"; }
			if (Nav.Game.NavRunner.IsActive) Nav.Game.NavRunner.CancelFromOutside("tp_mate");
			var from = p.Center;
			var to = mate.Center;   // 传送这一帧还没落到 p 上,回包写目标
			p.UnityTeleport(mate.position);
			if (!free) p.TakeUnityPotion();
			ok = true;
			_mate = mate.whoAmI; _from = from; _sentTick = Main.GameUpdateCount; _resent = false; Arrived = false; Verify = "pending";
			string msg = $"传到 {mate.name} 身边:({(int)(from.X / 16)},{(int)(from.Y / 16)}) → ({(int)(to.X / 16)},{(int)(to.Y / 16)}){(free ? "(更好的体验:无条件,不扣药)" : ",用掉一瓶虫洞药水")}";
			// 11-28 G5(第 4 条):坐标就是本机看到的队友实体位置(服务器同步来的那份);这份超过 20 秒没更新(正常 7 秒一次)就提醒可能传到旧位置
			if (TeamStatus.PosStale(mate.whoAmI))
			{
				int pa = TeamStatus.PosAgeSec(mate.whoAmI);
				msg += $";注意:{mate.name} 的位置{(pa >= 0 ? $" {pa} 秒" : "一直")}没同步过来,可能传到他之前待的地方";
			}
			DiagLog.Write("[tp_mate] " + msg);
			return msg;
		}

		// 名字认人:完全一样 → 不分大小写一样 → 名字里包含 who(只有唯一一个时)。多个都包含时 ambiguous 列出来、返回 null
		static Player Pick(System.Collections.Generic.List<Player> list, string who, out string ambiguous)
		{
			ambiguous = "";
			who = who.Trim();
			var hit = list.FirstOrDefault(o => o.name == who) ?? list.FirstOrDefault(o => string.Equals(o.name, who, System.StringComparison.OrdinalIgnoreCase));
			if (hit != null) return hit;
			var part = list.Where(o => o.name.Contains(who, System.StringComparison.OrdinalIgnoreCase)).ToList();
			if (part.Count == 1) return part[0];
			if (part.Count > 1) ambiguous = string.Join("、", part.Select(o => o.name));
			return null;
		}

		// 【传送校验】(11-22 大师档 鱼 bug 10:两次 /tp_mate 回包说传到 (3659,650),feet 还在原地,再发一次才过去)。
		// 联机里 UnityTeleport 只是发 65 号包,由服务器传完再同步回来,发出那一帧人还没动、回包里的位置是旧的;服务器偶尔没处理就一直不动。
		// 发出后盯着:到了队友 8 格内算到;VerifyTicks 帧后还在出发点 5 格内、队友还活着,就补发一次;再过 VerifyTicks 还没到算失败。
		// 所有调用方(召唤传送、boss 汇合、护士、晶塔路线、/tp_mate)都走这里
		const int VerifyTicks = 40;
		static int _mate = -1;
		static Microsoft.Xna.Framework.Vector2 _from;
		static uint _sentTick;
		static bool _resent;
		public static bool Arrived;
		public static string Verify = "";   // pending / arrived / resent / failed
		public static bool Pending => _mate >= 0;

		public static void Tick()
		{
			if (_mate < 0) return;
			var p = Main.LocalPlayer;
			var m = _mate < Main.maxPlayers ? Main.player[_mate] : null;
			if (p == null || !p.active || p.dead || m == null || !m.active || m.dead)
			{
				_mate = -1; Verify = "failed";
				LastWhy = p == null || !p.active ? "自己不在世界里了" : p.dead ? "传送途中自己死了" : m == null || !m.active ? "队友下线了" : $"传送途中 {m.name} 死了";
				DiagLog.Write("[tp_mate] 校验中断:" + LastWhy);
				EmitFailed(m);
				return;
			}
			if (Dist(p.Center, m.Center) <= 8 * 16f) { _mate = -1; Arrived = true; Verify = _resent ? "resent" : "arrived"; DiagLog.Write($"[tp_mate] 已到 {m.name} 身边" + (_resent ? "(补发后)" : "")); return; }
			uint age = Main.GameUpdateCount - _sentTick;
			bool moved = Dist(p.Center, _from) > 5 * 16f;
			if (age >= VerifyTicks && !moved && !_resent)
			{
				_resent = true; _sentTick = Main.GameUpdateCount;
				p.UnityTeleport(m.position);
				DiagLog.Write($"[tp_mate] {VerifyTicks} 帧还在原地,补发一次");
				return;
			}
			if (age >= VerifyTicks && (_resent || moved))
			{
				_mate = -1; Verify = "failed";
				int d = (int)(Dist(p.Center, m.Center) / 16);
				LastWhy = moved
					? $"传出去了但没落在 {m.name} 身边:离他 {d} 格(他可能刚好在动,或者本机看到的他的位置是旧的{(TeamStatus.PosStale(m.whoAmI) ? $",他的位置 {TeamStatus.PosAgeSec(m.whoAmI)} 秒没同步" : "")})"
					: $"补发了一次还在原地(服务器没处理传送包),离 {m.name} {d} 格";
				DiagLog.Write($"[tp_mate] 没传到 {m.name} 身边:{LastWhy}");
				EmitFailed(m);
			}
		}

		// 11-28 G5:回包以后才判出的失败(召唤传送/boss 汇合/护士/晶塔路线调完就走了,没人看 Verify),发个事件留原因
		static void EmitFailed(Player m) =>
			EventBus.Emit("tp_mate_failed", "{\"to\":\"" + HttpServerSystem.JsonEscPublic(m?.name ?? "") + "\",\"why\":\"" + HttpServerSystem.JsonEscPublic(LastWhy) + "\"}");

		static float Dist(Microsoft.Xna.Framework.Vector2 a, Microsoft.Xna.Framework.Vector2 b) => Microsoft.Xna.Framework.Vector2.Distance(a, b);
	}

	public class TeleportToMateSystem : Terraria.ModLoader.ModSystem
	{
		public override void PostUpdatePlayers() { if (Main.netMode != NetmodeID.Server) TeleportToMate.Tick(); }
	}
}
