using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 11-23 大师档第一天:克眼剩 488 血天亮跑了,boss_gone.likely_killed=true、boss_fight_end result=killed,克在直播里喊「打死了」。
	// 原因:TaskWatcher 以前「3 秒内有公告 || 消失前血 ≤ 10%」就算打死,488/大师克眼上限 ≥ 10% 线以下 → 误判。
	// 现在只认「真的死了」的硬证据(都核过原版反编译 tML-1.4.4.9):
	//   ① 图鉴击杀数涨了:NPC.NPCLoot → Main.BestiaryTracker.Kills.RegisterKill(只在真死时跑);
	//      服务器那份 NetManager.Broadcast(NetBestiaryModule.SerializeKillCount) → 联机客户端 SetKillCountDirectly,所以客户端也看得到。
	//      逃跑/脱战走 NPC.CheckActive:active=false(服务器还把 life 置 0 再发 23 号包 —— 所以联机客户端上「消失时血是 0」不能当证据)。
	//   ② 原版「已被打败」公告(BossDefeat,单机挂 CelebrateBossDeath、联机认聊天键),名字要对得上。
	//   ③ NPC.downed* 任何一个标记刚变 true(服务器 7 号包同步给客户端;只有第一次打死会变)。
	// 都没有 → 没打死:等最多 GoneWaitMs(联机证据可能比 boss 消失晚到)再发 boss_gone,带剩余血和原因(daytime / all_players_dead / far / unknown)。
	internal static class BossOutcome
	{
		// boss 消失后最多等这么久的证据(联机 11-14 实测公告比 boss 消失晚 ~0.3 秒)
		public const int GoneWaitMs = 1000;
		// 证据比消失早多少也算(吞噬怪最后一节、单机 RegisterKill 在 active=false 之前)
		const int EvidenceBeforeMs = 1500;
		const int FarTiles = 150;

		internal sealed class Track
		{
			public string Credit = "";
			public int Kills;
			public long KillMs;
			public Vector2 LastPos;
			public bool EmpressDayRage;   // 11-28 G5:光之女皇是不是白天召的狂暴版(ai[3] 是 2/3)
			// 12-02 K17:LastPos 只收靠谱的样本;每次扫描顺手记"这时离最近的活人多远",消失那一刻直接用
			public bool HasPos;
			public Vector2? Pending;      // 跳变超过 JumpTiles 的样本先挂着,下一次扫描在它附近才认
			public int NearestTiles = -1;
			public int Rejected;          // 丢掉的样本数(坏坐标 + 没确认的跳变)
		}

		// 【boss 最后位置采样】(12-01 直播 K17:史王脱战报"离玩家太远(2951 格)",当时三个人都在 250 格以内)。
		// 单位是格没错;是最后位置采样坏了:联机客户端上史王瞬移那几帧按本地(没同步的)数据摆到了 (0,0) 一类的地方,
		// 消失前最后一次扫描刚好记到那里。现在:贴着世界边(原版 41 格的边框)的坐标不要;离上一个好样本 JumpTiles 格以上的先挂着,
		// 下一次扫描还在它附近(ConfirmTiles 内)才认 —— 真瞬移(史王、克眼冲刺)下一帧会确认,坏数据不会
		const int JumpTiles = 200, ConfirmTiles = 50, EdgeTiles = 41;
		static bool BadPos(Vector2 c) =>
			c.X < EdgeTiles * 16f || c.Y < EdgeTiles * 16f || c.X > (Main.maxTilesX - EdgeTiles) * 16f || c.Y > (Main.maxTilesY - EdgeTiles) * 16f
			|| float.IsNaN(c.X) || float.IsNaN(c.Y);

		static int NearestAlive(Vector2 at)
		{
			float best = float.MaxValue;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl == null || !pl.active || pl.dead || BadPos(pl.Center)) continue;
				best = Math.Min(best, Vector2.Distance(pl.Center, at) / 16f);
			}
			return best < float.MaxValue ? (int)best : -1;
		}

		static void Sample(Track t, Vector2 c)
		{
			if (BadPos(c)) { t.Rejected++; return; }
			if (t.HasPos && Vector2.Distance(c, t.LastPos) / 16f > JumpTiles)
			{
				if (!(t.Pending is Vector2 pd && Vector2.Distance(c, pd) / 16f <= ConfirmTiles)) { t.Pending = c; t.Rejected++; return; }
			}
			t.LastPos = c; t.HasPos = true; t.Pending = null;
			t.NearestTiles = NearestAlive(c);
		}

		// 【白天光女召出 5 秒就消失】(11-28 G5,第 19 条:克 19:30 天黑前后召的,BossOutcome 报 reason unknown)。
		// 核对原版 AI_120_HallowBoss(tML-1.4.4.9 / 1.4.5.8 一样):白天召唤 → ShouldEmpressBeEnraged()=Main.dayTime → 满血时 ai[3] += 2(真狂暴,
		// AI_120_HallowBoss_IsGenuinelyEnraged 认 ai[3]==2 或 3);之后每次选招式时,真狂暴且(天黑了 || 白天 Main.time ≥ 53400,即 19:20 以后)
		// 就切到 13 号招式:往上飘、淡出、active=false —— 没打死,是"白天版天黑离场"。(颠倒世界按高度判,不在这条)
		static bool IsEmpressDayRage(NPC n) => n != null && n.type == NPCID.HallowBoss && (n.ai[3] == 2f || n.ai[3] == 3f);

		internal sealed class Gone
		{
			public string Name = "";
			public int Type, Life, LifeMax;
			public long GoneMs, KillMs;
			public string Credit = "";
			public int Kills;
			public Vector2 LastPos;
			public bool Emitted, Killed;
			public string Evidence = "", Reason = "";
			public int NearestPlayerTiles = -1;
			public bool WasDay;
			public bool HasPos;
			public int Rejected;
		}

		// ---------- 每次扫描调用 ----------

		public static Track Begin(NPC n)
		{
			var t = new Track();
			try { t.Credit = n.GetBestiaryCreditId() ?? ""; } catch { }
			t.Kills = KillCount(t.Credit);
			Sample(t, n.Center);
			t.EmpressDayRage = IsEmpressDayRage(n);
			return t;
		}

		public static void Update(Track t, NPC n, long now)
		{
			if (n != null) { Sample(t, n.Center); if (IsEmpressDayRage(n)) t.EmpressDayRage = true; }
			int k = KillCount(t.Credit);
			if (k > t.Kills) { t.Kills = k; t.KillMs = now; }
		}

		public static Gone Leave(Track t, string name, int type, int life, int lifeMax, long now)
		{
			var g = new Gone { Name = name ?? "", Type = type, Life = life, LifeMax = lifeMax, GoneMs = now, WasDay = Main.dayTime };
			if (t != null) { g.Credit = t.Credit; g.Kills = t.Kills; g.KillMs = t.KillMs; g.LastPos = t.LastPos; g.HasPos = t.HasPos; g.Rejected = t.Rejected; }
			// 原因在消失这一刻算(等证据那一秒里世界可能又变)
			bool anyAlive = false;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl != null && pl.active && !pl.dead) { anyAlive = true; break; }
			}
			// 12-02 K17:用最后一个好样本那次扫描记下的距离(样本全坏就 -1,不按 "far" 判)
			g.NearestPlayerTiles = t != null && t.HasPos ? t.NearestTiles : -1;
			bool empressLeave = type == NPCID.HallowBoss && t != null && t.EmpressDayRage
				&& (!Main.dayTime || Main.time >= 53400.0);
			g.Reason = !anyAlive ? "all_players_dead"
				: Main.dayTime && NightBoss(type) ? "daytime"
				: empressLeave ? "empress_day_rage_ended"
				: g.NearestPlayerTiles > FarTiles ? "far"
				: "unknown";
			return g;
		}

		// 证据到了或等够了 → true(该发 boss_gone 了)
		public static bool Poll(Gone g, long now)
		{
			if (g.Emitted) return false;
			int k = KillCount(g.Credit);
			if (k > g.Kills) { g.Kills = k; g.KillMs = now; }
			string ev = "";
			if (g.KillMs > 0 && g.KillMs >= g.GoneMs - EvidenceBeforeMs) ev = "kill_count";
			else if (BossDefeat.LastDefeatMs >= g.GoneMs - 3000 && NameMatches(BossDefeat.LastDefeatName, g)) ev = "announcement";
			else if (_downedChangeMs >= g.GoneMs - 3000) ev = "downed_flag";
			if (ev != "") { g.Killed = true; g.Evidence = ev; return true; }
			if (now - g.GoneMs >= GoneWaitMs) { g.Killed = false; return true; }
			return false;
		}

		static bool NameMatches(string announced, Gone g)
		{
			if (string.IsNullOrEmpty(announced)) return true;
			if (announced == g.Name) return true;
			if (g.Type is NPCID.Retinazer or NPCID.Spazmatism) return true;   // 公告名是「双子魔眼」
			try { return announced == Lang.GetNPCNameValue(g.Type); } catch { return false; }
		}

		// 天亮会跑的(原版 AI 里 Main.dayTime 就 EncourageDespawn / 飞走)
		static bool NightBoss(int type) => type is NPCID.EyeofCthulhu or NPCID.SkeletronHead or NPCID.Retinazer or NPCID.Spazmatism
			or NPCID.SkeletronPrime or NPCID.TheDestroyer or NPCID.Deerclops
			or NPCID.Pumpking or NPCID.MourningWood or NPCID.IceQueen or NPCID.SantaNK1 or NPCID.Everscream;

		static int KillCount(string credit)
		{
			if (string.IsNullOrEmpty(credit)) return 0;
			try { return Main.BestiaryTracker?.Kills?.GetKillCount(credit) ?? 0; } catch { return 0; }
		}

		// ---------- downed 标记 ----------
		static FieldInfo[] _downed;
		static bool[] _downedLast;
		static long _downedChangeMs;

		public static void ScanDowned(long now)
		{
			try
			{
				if (_downed == null)
				{
					var list = new List<FieldInfo>();
					foreach (var f in typeof(NPC).GetFields(BindingFlags.Static | BindingFlags.Public))
						if (f.FieldType == typeof(bool) && f.Name.StartsWith("downed", StringComparison.Ordinal)) list.Add(f);
					_downed = list.ToArray();
				}
				var cur = new bool[_downed.Length];
				for (int i = 0; i < _downed.Length; i++) cur[i] = (bool)_downed[i].GetValue(null);
				if (_downedLast != null && _downedLast.Length == cur.Length)
					for (int i = 0; i < cur.Length; i++)
						if (cur[i] && !_downedLast[i]) { _downedChangeMs = now; DiagLog.Write("[boss] downed 标记变了: " + _downed[i].Name); }
				_downedLast = cur;
			}
			catch { }
		}

		public static void ResetDowned() { _downedLast = null; _downedChangeMs = 0; }

		// ---------- 事件 JSON ----------

		public static string GoneJson(Gone g, int othersLeft)
		{
			var sb = new StringBuilder("{\"name\":\"").Append(HttpServerSystem.JsonEscPublic(g.Name)).Append("\",\"type\":").Append(g.Type)
				.Append(",\"last_life\":").Append(g.Life).Append(",\"life_max\":").Append(g.LifeMax)
				.Append(",\"likely_killed\":").Append(g.Killed ? "true" : "false")
				.Append(",\"killed\":").Append(g.Killed ? "true" : "false");
			if (g.Killed) sb.Append(",\"evidence\":\"").Append(g.Evidence).Append('"');
			else sb.Append(",\"reason\":\"").Append(g.Reason).Append("\",\"reason_text\":\"").Append(HttpServerSystem.JsonEscPublic(ReasonText(g))).Append('"');
			sb.Append(",\"nearest_player_tiles\":").Append(g.NearestPlayerTiles);
			// 12-02 K17:boss 最后在哪(格);丢掉了几个坏样本
			if (g.HasPos) sb.Append(",\"last_pos\":[").Append((int)(g.LastPos.X / 16f)).Append(',').Append((int)(g.LastPos.Y / 16f)).Append(']');
			else sb.Append(",\"last_pos\":null");
			sb.Append(",\"pos_rejected\":").Append(g.Rejected)
			  .Append(",\"others_left\":").Append(othersLeft).Append('}');
			Remember(g);
			return sb.ToString();
		}

		public static string ReasonText(Gone g) => g.Reason switch
		{
			"daytime" => $"天亮了跑了,没打死(还剩 {g.Life}/{g.LifeMax} 血)",
			"empress_day_rage_ended" => $"光之女皇是白天召的狂暴版,原版天一黑(或者白天 19:20 以后)她就飞走消失,没打死(还剩 {g.Life}/{g.LifeMax} 血);白天打要早点召,或者夜里召普通版",
			"all_players_dead" => $"玩家全死了,boss 脱战消失(还剩 {g.Life}/{g.LifeMax} 血)",
			"far" => $"离玩家太远({g.NearestPlayerTiles} 格)脱战消失(还剩 {g.Life}/{g.LifeMax} 血)",
			_ => $"消失了但没有打死的证据(没公告、图鉴击杀数没涨;还剩 {g.Life}/{g.LifeMax} 血)",
		};

		// 整场总结。result 仍是 killed / partly_killed / fled(插件 fmtEvent 只认这三个);没打死的细分放 end(fled / despawned)和 reason
		public static string FightEndJson(List<Gone> fight, long startMs, Player p, int col, int row)
		{
			bool allKilled = fight.TrueForAll(f => f.Killed), anyKilled = fight.Exists(f => f.Killed);
			string result = allKilled ? "killed" : anyKilled ? "partly_killed" : "fled";
			var firstMiss = fight.Find(f => !f.Killed);
			string end = allKilled ? "killed" : anyKilled ? "partly_killed" : firstMiss.Reason == "all_players_dead" ? "despawned" : "fled";
			var sb = new StringBuilder("{\"result\":\"").Append(result).Append("\",\"end\":\"").Append(end).Append('"');
			if (firstMiss != null) sb.Append(",\"reason\":\"").Append(firstMiss.Reason).Append("\",\"reason_text\":\"").Append(HttpServerSystem.JsonEscPublic(ReasonText(firstMiss))).Append('"');
			// 【partly_killed 说清哪只死哪只跑、游戏记没记打败】(12-05 #5/#11:双子团灭时魔焰眼剩 14288 先脱战,激光眼后来被打死,
			// 游戏公告「双子魔眼已被打败」、图鉴击杀数涨了 —— 原版另一只不在场时最后一只死就记打败。
			// 但 result:partly_killed + reason:all_players_dead 放一起,鱼播成"已被打败",观众以为两只都打死了)。
			// game_defeated:这场开打以后有没有原版「已被打败」公告(BossDefeat 记的);summary:一句中文,播报直接用
			bool announced = BossDefeat.LastDefeatMs > 0 && (startMs <= 0 || BossDefeat.LastDefeatMs >= startMs);
			sb.Append(",\"game_defeated\":").Append(announced ? "true" : "false");
			if (announced) sb.Append(",\"game_defeated_name\":\"").Append(HttpServerSystem.JsonEscPublic(BossDefeat.LastDefeatName)).Append('"');
			sb.Append(",\"summary\":\"").Append(HttpServerSystem.JsonEscPublic(Summary(fight, allKilled, anyKilled, announced))).Append('"');
			sb.Append(",\"bosses\":[");
			for (int i = 0; i < fight.Count; i++)
			{
				var f = fight[i];
				if (i > 0) sb.Append(',');
				sb.Append("{\"name\":\"").Append(HttpServerSystem.JsonEscPublic(f.Name)).Append("\",\"killed\":").Append(f.Killed ? "true" : "false")
				  .Append(",\"last_life\":").Append(f.Life).Append(",\"life_max\":").Append(f.LifeMax);
				if (f.Killed) sb.Append(",\"evidence\":\"").Append(f.Evidence).Append('"');
				else sb.Append(",\"reason\":\"").Append(f.Reason).Append('"');
				sb.Append('}');
			}
			sb.Append("],\"duration_s\":").Append(startMs > 0 ? (EventBus.NowMs() - startMs) / 1000 : 0)
			  .Append(",\"me_dead\":").Append(p.dead ? "true" : "false")
			  .Append(",\"pos\":[").Append(col).Append(',').Append(row).Append("]}");
			return sb.ToString();
		}

		// 整场一句话:哪几只打死、哪几只怎么没的(剩多少血)、游戏记没记打败
		static string Summary(List<Gone> fight, bool allKilled, bool anyKilled, bool announced)
		{
			var killed = fight.FindAll(f => f.Killed).ConvertAll(f => f.Name);
			var missed = fight.FindAll(f => !f.Killed).ConvertAll(f => f.Name + ReasonShort(f));
			string game = announced ? $"游戏公告了「{BossDefeat.LastDefeatName}已被打败」,记为打败" : "游戏没公告打败,不算打过";
			if (allKilled) return (killed.Count > 1 ? string.Join("、", killed) + "都打死了" : killed[0] + "打死了") + ";" + game;
			if (!anyKilled) return string.Join("、", missed) + ",一只都没打死;" + game;
			return string.Join("、", killed) + "打死了;" + string.Join("、", missed) + ",不是打死的;" + game
				+ (announced ? "(原版另一只已经不在场时,最后一只死就算打败)" : "");
		}

		static string ReasonShort(Gone g) => g.Reason switch
		{
			"daytime" => $"天亮跑了(剩 {g.Life}/{g.LifeMax})",
			"empress_day_rage_ended" => $"狂暴时间过了飞走(剩 {g.Life}/{g.LifeMax})",
			"all_players_dead" => $"在玩家全死时脱战消失(剩 {g.Life}/{g.LifeMax})",
			"far" => $"离玩家太远脱战(剩 {g.Life}/{g.LifeMax})",
			_ => $"消失了(剩 {g.Life}/{g.LifeMax})",
		};

		// ---------- /boss_outcome:最近几次判定 + 测试用 ----------
		static readonly List<string> _recent = new();
		// 11-30 bug 28:这次开游戏以来每种 boss 打了几场、打死几场(/situation 进度行「还没打过 boss」时用;只记本次游戏进程,重启清零)
		static readonly Dictionary<string, (int Tries, int Kills)> _tally = new();
		public static (int Tries, int Kills) Tally(string situationName)
		{
			// /situation 的名字可能是「世界吞噬怪/克苏鲁之脑」:几个名字加起来
			int t = 0, k = 0;
			lock (_recent)
				foreach (var kv in _tally)
					if (kv.Key.Length > 0)
					foreach (var part in situationName.Split('/'))
						if (part.Length > 0 && (kv.Key.Contains(part) || part.Contains(kv.Key))) { t += kv.Value.Tries; k += kv.Value.Kills; break; }
			return (t, k);
		}

		static void Remember(Gone g)
		{
			lock (_recent)
			{
				string tn = g.Name ?? "";
				_tally.TryGetValue(tn, out var tv);
				_tally[tn] = (tv.Tries + 1, tv.Kills + (g.Killed ? 1 : 0));
				_recent.Add($"{DateTime.Now:HH:mm:ss} {g.Name} {(g.Killed ? "打死(" + g.Evidence + ")" : "没打死(" + g.Reason + ")")} 血 {g.Life}/{g.LifeMax} 等了 {EventBus.NowMs() - g.GoneMs}ms");
				if (_recent.Count > 20) _recent.RemoveAt(0);
			}
		}

		public static bool Handles(string path) => path == "/boss_outcome";

		// {} 只查;测试用 {"debug":"life","type":4,"life":488} 把那种 boss 血改成几(只单机);
		// {"debug":"hit","type":4,"damage":N} 用原版 SimpleStrikeNPC 打一下(联机会同步给服务器,能打死)
		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			string dbg = ""; int type = 0, life = -1, dmg = 0, tx = 0, ty = 0;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.TryGetProperty("debug", out var d) && d.ValueKind == JsonValueKind.String) dbg = d.GetString();
				if (o.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number) type = t.GetInt32();
				if (o.TryGetProperty("life", out var l) && l.ValueKind == JsonValueKind.Number) life = l.GetInt32();
				if (o.TryGetProperty("damage", out var m) && m.ValueKind == JsonValueKind.Number) dmg = m.GetInt32();
				if (o.TryGetProperty("x", out var px) && px.ValueKind == JsonValueKind.Number) tx = px.GetInt32();
				if (o.TryGetProperty("y", out var py) && py.ValueKind == JsonValueKind.Number) ty = py.GetInt32();
			}
			catch { return Day2Http.Fail("bad_json", 400); }
			(int, string) Work()
			{
				var touched = new List<object>();
				if (dbg != "")
				{
					if (dbg is "life" or "pos" or "despawn" && Main.netMode != NetmodeID.SinglePlayer) return Day2Http.Fail("singleplayer_only", 409, "联机用 hit");
					for (int i = 0; i < Main.maxNPCs; i++)
					{
						var n = Main.npc[i];
						if (n == null || !n.active || n.type != type) continue;
						if (dbg == "life" && life > 0) n.life = Math.Min(life, n.lifeMax);
						else if (dbg == "hit" && dmg > 0) n.SimpleStrikeNPC(dmg, 0);
						// 12-02 K17 测试:{"debug":"pos","type":50,"x":0,"y":0} 把 boss 摆到某格(模拟联机瞬移那几帧的坏坐标);{"debug":"despawn"} 直接 active=false(模拟脱战消失)
						else if (dbg == "pos") { n.Center = new Vector2(tx * 16f + 8f, ty * 16f + 8f); n.velocity = Vector2.Zero; }
						else if (dbg == "despawn") n.active = false;
						touched.Add(new { who = i, n.type, n.life, life_max = n.lifeMax });
					}
				}
				string[] rec;
				lock (_recent) rec = _recent.ToArray();
				return Day2Http.Ok(new { ok = true, touched, recent = rec, wait_ms = GoneWaitMs });
			}
			return HttpServerSystem.OnMain(Work, out var r, timeoutMs: 2500) ? r
				: (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}
	}
}
