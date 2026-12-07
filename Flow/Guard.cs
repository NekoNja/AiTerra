using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【跟随/守护模式】(11-14 主播:"在被守护角色周围走动清怪,不干扰它放方块,能的话帮忙建造;离开 40 格以外传送回去")。
	//   /guard {"who":"Deepseek"} 开始(不写 who = 第一个同队队友);{"stop":true} 或 /guard_stop 停;{} 看状态。
	//   · 打怪:交给自动战斗(/combat 开着才清怪;它打视野里最近的,人跟在队友旁边,打的就是队友身边的怪)。
	//   · 走位:离队友超过 FollowCells 格,走到队友【背后】StandCells 格那一格(朝向的反方向:人放方块多半在面前)。
	//     贴得太近(横向 TooCloseCells 格内)也挪到背后。寻路不挖不放(noMine/noBuild/noPlace),不在队友的工地上动方块。
	//   · 离开 TpCells 格以上:原版队内传送(TeleportToMate,「更好的体验」开着不扣药),两次至少隔 TpCooldown 帧。
	//   · 别的寻路接管(不是守护自己发的)、/halt:收工(照 /farm 的规矩,把人交给发寻路的那一方)。
	//   · 帮忙建造:场地/直通车已有 /arena_build {"part":"help"}、/hellevator {"help":true},这里不另做。
	// 单机测试:{"npc":"Guide"} 守一个城镇 NPC(只给测试用,传送用原版 Teleport)
	public static class Guard
	{
		const string Log = "[guard]";
		const int FollowCells = 12, StandCells = 6, TooCloseCells = 2, TpCells = 40;
		const int TpCooldown = 600, ReplanTicks = 45, StuckTicks = 900;

		static bool _running, _npc;
		static int _idx = -1;
		static string _name = "";
		static int _ourNavX = int.MinValue, _ourNavY = int.MinValue;
		static uint _t0, _lastTp, _nextMove, _navSince;
		static int _tps, _walks, _tpFails;
		static string _last = "";

		public static string Outcome = "idle", Reason = "";
		public static bool IsRunning => _running;

		public static bool Start(string who, string npc, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			bool wasRunning = _running;
			if (!string.IsNullOrWhiteSpace(npc))
			{
				int t = int.TryParse(npc, out int id) ? id : NPCID.Search.TryGetId(npc, out id) ? id : 0;
				int i = t <= 0 ? -1 : Enumerable.Range(0, Main.maxNPCs).Where(k => Main.npc[k].active && Main.npc[k].type == t)
					.OrderBy(k => Vector2.Distance(Main.npc[k].Center, p.Center)).DefaultIfEmpty(-1).First();
				if (i < 0) { why = "npc_not_found"; return false; }
				_npc = true; _idx = i; _name = Main.npc[i].GivenOrTypeName;
			}
			else
			{
				if (Main.netMode != NetmodeID.MultiplayerClient) { why = "multiplayer_only(单机测试用 {\"npc\":\"Guide\"})"; return false; }
				var mates = Enumerable.Range(0, Main.maxPlayers).Select(k => Main.player[k])
					.Where(o => o != null && o.active && o.whoAmI != p.whoAmI).ToList();
				var mate = string.IsNullOrWhiteSpace(who) ? mates.FirstOrDefault(o => p.team != 0 && o.team == p.team) ?? mates.FirstOrDefault()
					: mates.FirstOrDefault(o => o.name == who) ?? mates.FirstOrDefault(o => o.name.Contains(who) || who.Contains(o.name));
				if (mate == null) { why = "teammate_not_found"; return false; }
				_npc = false; _idx = mate.whoAmI; _name = mate.name;
			}
			// 参数都对了才停旧的(以前先停再查,查不过就把正在守的那趟停了)
			if (wasRunning) { if (OurNav()) RecedingNav.Stop(); DiagLog.Write($"{Log} 换守护对象"); }
			_running = true; _t0 = Main.GameUpdateCount; _lastTp = 0; _nextMove = 0; _navSince = 0;
			_tps = _walks = _tpFails = 0; _last = "";
			_ourNavX = _ourNavY = int.MinValue;
			_lastMatePos = Vector2.Zero;
			Outcome = "running"; Reason = "";
			DiagLog.Write($"{Log} 开始守护 {_name}{(_npc ? "(NPC,测试)" : "")}:离开 {FollowCells} 格跟上、{TpCells} 格以上传送{(Combat.Enabled ? "" : ";注意 /combat 关着,不会清怪")}");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!_running) return;
			if (OurNav()) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_running = false; Outcome = outcome; Reason = reason;
			DiagLog.Write($"{Log} 结束 {outcome} {reason} 用时{(Main.GameUpdateCount - _t0) / 60}秒 跟了{_walks}趟 传送{_tps}次");
			EventBus.Emit("task_done", "{\"task\":\"guard\",\"outcome\":\"" + outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\"}");
		}

		static bool OurNav() => RecedingNav.Active && RecedingNav.RequestedWx == _ourNavX && RecedingNav.RequestedWy == _ourNavY;
		// 导航现在是守护的(被顶掉的任务写"被谁顶掉"用,见 NavYield.NavOwner)
		public static bool OwnsNav => _running && OurNav();

		// 被守护的那位:位置、朝向、活着没
		static bool Target(out Vector2 center, out Vector2 feet, out int dir, out bool dead, out bool gone)
		{
			center = feet = Vector2.Zero; dir = 1; dead = gone = false;
			if (_npc)
			{
				var n = _idx >= 0 && _idx < Main.maxNPCs ? Main.npc[_idx] : null;
				if (n == null || !n.active) { gone = true; return false; }
				center = n.Center; feet = new Vector2(n.Center.X, n.position.Y + n.height); dir = n.direction == 0 ? 1 : n.direction;
				return true;
			}
			var m = _idx >= 0 && _idx < Main.maxPlayers ? Main.player[_idx] : null;
			if (m == null || !m.active || m.name != _name) { gone = true; return false; }
			if (m.dead) { dead = true; return false; }
			center = m.Center; feet = new Vector2(m.Center.X, m.position.Y + m.height); dir = m.direction == 0 ? 1 : m.direction;
			return true;
		}

		// 每帧调(StateSnapshotPlayer,Farm.Tick 旁边)。手和打怪都不碰
		public static void Tick()
		{
			if (!_running) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) return;   // 死了等复活接着守
			if (!Target(out var tc, out var tf, out int dir, out bool dead, out bool gone))
			{
				if (gone) Finish("stopped", $"{_name} 不在了(下线/换了人)");
				else _last = $"{_name} 死了,原地等";
				return;
			}
			uint now = Main.GameUpdateCount;
			// 【agent 发起的任务在跑:先等着,不跟、不传送】(11-18 联机第四天 bug:loot_go/存箱/交易直接走 NavRunner,
			// 下面"别的寻路接管"只看 RecedingNav 看不见,守护照样发寻路跟队友/传送,把捡了一半的那趟顶掉)。
			// 那边做完接着守;自己那趟寻路还在跑就先停
			string busy = NavYield.AgentBusy();
			if (busy != null)
			{
				if (OurNav()) RecedingNav.Stop();
				_ourNavX = _ourNavY = int.MinValue;
				_farTicks = 0;
				_nextMove = now + 30;
				_last = $"等 {busy} 做完再跟";
				return;
			}
			// 【boss 在场不跟,只留走位】(11-19 联机第五天 鱼 bug 1:boss 战里自动寻路和走位抢脚,见 FightBreak.BossInPlay)。
			// 队友太远由 BossRegroup 传送,这里不发寻路、不传送;boss 死了/走远了接着守
			if (FightBreak.BossInPlay(p, out NPC boss))
			{
				if (OurNav()) RecedingNav.Stop();
				_ourNavX = _ourNavY = int.MinValue;
				_farTicks = 0;
				_nextMove = now + 30;
				_last = $"{boss.TypeName} 在场,不跟,交给走位";
				return;
			}
			// 别人发了寻路(不是守护自己发的):收工,把人交给那一方
			if (now - _t0 > 60 && RecedingNav.Active && !OurNav())
			{
				Finish("stopped", $"别的寻路接管了(去 ({RecedingNav.RequestedWx},{RecedingNav.RequestedWy})),守护收工,要接着守就再发 /guard");
				return;
			}
			float dist = Vector2.Distance(p.Center, tc) / 16f;
			// 【队友瞬移走了不跟】(11-16 联机第三天 bug 15:鱼魔镜回城,守护过 2 秒用队内传送把 Claude 也传回家,丛林那趟白跑)。
			// 一帧挪了 TeleportJumpCells 格以上、落点离我 TpCells 格以外 = 回城/坐塔/传送:收工,要跟再发 /guard
			bool jumped = _lastMatePos != Vector2.Zero && Vector2.Distance(_lastMatePos, tc) / 16f > TeleportJumpCells;
			_lastMatePos = tc;
			if (jumped && dist > TpCells && !_npc)
			{
				if (OurNav()) RecedingNav.Stop();
				Finish("stopped", $"{_name} 瞬移走了(回城/坐塔/传送,现在离我 {dist:0} 格),守护不跟,收工;要跟再发 /guard");
				return;
			}
			int mx = (int)(tc.X / 16f), my = (int)(tf.Y / 16f) - 1;   // 它脚下那一格的上面一格 = 站的那一行
			int px = (int)(p.Center.X / 16f);

			// 太远:传过去。队友在空中(它自己寻路正飞着)不传:11-14 联机实测 A 寻路先飞高 55 行,B 一开始就传到半空里,
			// 掉下来再自己飞,来回跑。要队友站在地上、连着 2 秒都超过 TpCells 才传
			_farTicks = dist > TpCells ? _farTicks + 1 : 0;
			if (dist > TpCells)
			{
				if (!MateGrounded()) { _last = $"离 {_name} {dist:0} 格,它在空中,等它落地"; return; }
				if (_farTicks < 120) { _last = $"离 {_name} {dist:0} 格"; return; }
				if (now - _lastTp < TpCooldown) { _last = $"离 {_name} {dist:0} 格,传送冷却中"; return; }
				_lastTp = now;
				if (OurNav()) RecedingNav.Stop();
				string r; bool ok;
				if (_npc)
				{
					p.Teleport(new Vector2(tf.X - p.width / 2f, tf.Y - p.height), TeleportationStyleID.TeleportationPotion);
					r = $"传到 {_name} 身边(测试:原版 Teleport)"; ok = true;
				}
				else r = TeleportToMate.Go(p, _name, out ok);
				if (ok) _tps++; else _tpFails++;
				_last = ok ? r : "传不了:" + r;
				DiagLog.Write($"{Log} 离 {_name} {dist:0} 格 > {TpCells} → {_last}");
				EventBus.Emit("guard_teleport", "{\"to\":\"" + HttpServerSystem.JsonEscPublic(_name) + "\",\"ok\":" + (ok ? "true" : "false")
					+ ",\"result\":\"" + HttpServerSystem.JsonEscPublic(r) + "\"}");
				_ourNavX = _ourNavY = int.MinValue;
				return;
			}

			// 站位:队友背后 StandCells 格
			int sx = mx - dir * StandCells, sy = my;
			bool far = System.Math.Abs(px - mx) > FollowCells || System.Math.Abs((int)(p.Center.Y / 16f) - my) > FollowCells;
			bool crowding = System.Math.Abs(px - mx) <= TooCloseCells && System.Math.Abs(p.Center.Y - tc.Y) < 3 * 16f;
			if (OurNav())
			{
				// 跑着的这趟:队友自己挪了 8 格以上(比发寻路那会儿)才重新发 —— 只是转身(站位换到另一边)不重发,
				// 不然向导/队友来回转身,人就在两边来回跑。跑太久就放弃这趟
				bool stale = System.Math.Abs(_planMx - mx) > 8 || System.Math.Abs(_planMy - my) > 8;
				if (stale && now >= _nextMove) { Go(sx, sy, mx, my, now, "队友走远了,换个站位"); return; }
				if (now - _navSince > StuckTicks) { RecedingNav.Stop(); _last = "跟了 15 秒没到,先停,等下一轮(太远会传送)"; _nextMove = now + 120; }
				return;
			}
			if (now < _nextMove) return;
			if (far) { Go(sx, sy, mx, my, now, $"离 {_name} {dist:0} 格,跟上"); return; }
			if (crowding && p.velocity.Y == 0f) { Go(sx, sy, mx, my, now, $"贴着 {_name} 了,让到背后"); return; }
			_last = $"在 {_name} 身边 {dist:0} 格";
		}

		static int _planMx, _planMy, _farTicks;
		static Vector2 _lastMatePos;
		const int TeleportJumpCells = 60;

		static bool MateGrounded()
		{
			if (_npc) return _idx >= 0 && Main.npc[_idx].velocity.Y == 0f;
			var m = _idx >= 0 && _idx < Main.maxPlayers ? Main.player[_idx] : null;
			return m != null && m.velocity.Y == 0f && m.grappling[0] < 0 && !m.pulley;
		}

		static void Go(int x, int y, int mx, int my, uint now, string why)
		{
			_ourNavX = x; _ourNavY = y; _planMx = mx; _planMy = my; _navSince = now; _nextMove = now + ReplanTicks; _walks++;
			_last = why;
			RecedingNav.Start(x, y, RecedingNav.Mode.Near, noMine: true, noBuild: true, noPlace: true);
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			string dist = "null";
			if (_running && p != null && Target(out var tc, out _, out _, out _, out _)) dist = (Vector2.Distance(p.Center, tc) / 16f).ToString("0");
			return "{\"ok\":true,\"running\":" + (_running ? "true" : "false") + ",\"who\":\"" + HttpServerSystem.JsonEscPublic(_name) + "\",\"npc\":" + (_npc ? "true" : "false")
				+ ",\"dist\":" + dist + ",\"walks\":" + _walks + ",\"teleports\":" + _tps + ",\"tp_fails\":" + _tpFails
				+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(_last) + "\",\"outcome\":\"" + Outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason) + "\""
				+ ",\"combat\":" + (Combat.Enabled ? "true" : "false") + "}";
		}

		public static void OnWorldUnload() { _running = false; Outcome = "idle"; }
	}

	public class GuardSystem : Terraria.ModLoader.ModSystem
	{
		public override void OnWorldUnload() => Guard.OnWorldUnload();
	}
}
