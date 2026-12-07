using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent;

namespace AiTerra
{
	// 【坐晶塔】/pylon_go:人不在任何一座塔 60 格内就先走到最近的塔,再用原版地图点塔那个入口(RequestTeleportation)传过去。
	// 传之前自己先把原版会拒绝的情况查一遍(NPC 不够、环境不对、有危险),说清楚为什么不能传,不让原版在聊天框里冒一条红字就完事
	public static class PylonTravel
	{
		enum Ph { Idle, Walk, Teleport, Check, Done }
		static Ph _ph = Ph.Idle;
		static TeleportPylonInfo _to;
		static int _walks, _wait;
		static Vector2 _before;
		const int MaxWalks = 3;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static string Last = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Teleport or Ph.Check;

		// to:"丛林" / "丛林晶塔";或者给坐标(gx,gy)就去离那里最近的塔
		public static bool Start(string to, int gx, int gy, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy"; return false; }
			if (Pylons.All.Count < 2) { why = "世界里晶塔不到两座，没地方传"; return false; }
			TeleportPylonInfo? target = null;
			if (!string.IsNullOrWhiteSpace(to))
			{
				var t = Pylons.ParseType(to);
				if (t == null) { why = $"认不出「{to}」是哪种晶塔;世界里现有:{string.Join("、", Pylons.All.Select(q => Pylons.Name(q.TypeOfPylon)).Distinct())}(写名字,如 \"丛林\"、\"地狱晶塔\")"; return false; }
				target = Pylons.Existing(t.Value);
				if (target == null) { why = $"世界里还没有{Pylons.Name(t.Value)}"; return false; }
			}
			else if (gx > 0 && gy > 0) target = Pylons.Nearest(new Vector2(gx * 16 + 8, gy * 16 + 8));
			if (target is not { } dest) { why = "没说去哪（to 或 gx/gy）"; return false; }
			// 【"已经在了"要说清楚是怎么回事】(11-20 联机第六天 鱼 B:回城后 tb_nav 远路,PylonRoute 当场自动坐塔把人传到了丛林晶塔,
			// 鱼紧接着发 /pylon_go 丛林,收到 error"人已经在丛林晶塔旁边了",以为是误报)。这不是失败:回包 ok,带上人在哪、刚才是谁传的
			if (Pylons.InReach(p, dest))
			{
				int fx = (int)(p.Center.X / 16f), fy = (int)((p.position.Y + p.height) / 16f);
				bool recent = _lastDoneTick > 0 && Main.GameUpdateCount - _lastDoneTick < 60 * 30;
				why = $"already_there:人已经在{Pylons.Name(dest.TypeOfPylon)}旁边(脚在 {fx},{fy}),不用再传"
					+ (recent && Last.Length > 0 ? $";{(Main.GameUpdateCount - _lastDoneTick) / 60} 秒前刚{Last}" + (PylonRoute.IsRunning || RecedingNav.ActiveSelf ? "(是寻路远路自动坐的塔,寻路还在接着走)" : "") : "");
				return false;
			}
			if (!Pylons.Usable(dest, out string bad)) { why = $"{Pylons.Name(dest.TypeOfPylon)}现在不能传进去：{bad}"; return false; }
			_to = dest; _walks = 0; _wait = 0;
			Outcome = "running"; Reason = ""; Last = "";
			_ph = Ph.Walk;
			DiagLog.Write($"[pylon] 要传到{Pylons.Name(dest.TypeOfPylon)}({dest.PositionInTiles.X},{dest.PositionInTiles.Y})");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk && RecedingNav.ActiveSelf) RecedingNav.StopSelf();
			Finish("stopped", why);
		}

		static uint _lastDoneTick;

		static void Finish(string outcome, string reason)
		{
			if (outcome == "done") _lastDoneTick = Main.GameUpdateCount;
			_ph = Ph.Done; Outcome = outcome; Reason = reason;
			DiagLog.Write($"[pylon] 结束 {outcome} {reason} {Last}");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }

			if (_ph == Ph.Walk)
			{
				if (RecedingNav.ActiveSelf) return;
				if (Pylons.InReach(p, _to)) { Finish("done", $"走着走着已经到{Pylons.Name(_to.TypeOfPylon)}旁边了"); return; }
				if (Pylons.NearPlayer(p, out bool usable, out string why) is { } here)
				{
					if (!usable) { Finish("failed", $"身边的{Pylons.Name(here.TypeOfPylon)}用不了：{why}"); return; }
					_ph = Ph.Teleport;
					return;
				}
				if (_walks >= MaxWalks) { Finish("failed", $"走不到任何一座晶塔旁边({RecedingNav.LastStop})"); return; }
				var from = Pylons.NearestUsable(p.Center, _to);
				if (from is not { } a) { Finish("failed", "没有晶塔"); return; }
				_walks++;
				DiagLog.Write($"[pylon] 先走到{Pylons.Name(a.TypeOfPylon)}旁边");
				RecedingNav.Start(a.PositionInTiles.X, a.PositionInTiles.Y + 2, RecedingNav.Mode.Near);
				return;
			}

			if (_ph == Ph.Teleport)
			{
				if (Pylons.AnyDanger()) { Finish("failed", "附近有危险（Boss 或入侵），原版不让传"); return; }
				_before = p.Center;
				Main.PylonSystem.RequestTeleportation(_to, p);
				_ph = Ph.Check; _wait = 0;
				return;
			}

			// Check:人到没到目标塔旁边
			if (Pylons.TilesBetween(p.Center, Pylons.World(_to)) < 20)
			{
				Last = $"从({(int)(_before.X / 16)},{(int)(_before.Y / 16)})传到了{Pylons.Name(_to.TypeOfPylon)}";
				Finish("done", "");
				return;
			}
			if (++_wait > 30) Finish("failed", "传送请求发了但人没过去（原版拒绝了，看聊天框）");
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder("{\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"phase\":\"").Append(_ph).Append('"')
				.Append(",\"to\":\"").Append(_ph == Ph.Idle ? "" : HttpServerSystem.JsonEscPublic(Pylons.Name(_to.TypeOfPylon))).Append('"')
				.Append(",\"last\":\"").Append(HttpServerSystem.JsonEscPublic(Last)).Append('"')
				.Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
