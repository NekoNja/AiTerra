using System;
using System.Collections.Generic;
using System.Linq;
using Terraria.ModLoader;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【残血回城找护士,治好立刻传回去】(11-18 主播:"很重要";11-17 晚史莱姆皇后打了九次,最后靠外挂脚本 bossguard.ps1 赢的)。
	// 打 boss / 刷怪时血 < HpPct% 最大血:
	//   回城(Recall,魔镜/手机/回忆药水)→ 追着护士走,够得着就对话 + 治疗(白天护士到处走,边追边重试)
	//   → 治好了【立刻】传回去:联机传到队友身边(TeleportToMate),没 boss 的刷怪按原路走回战场。
	//   护士不在/死了/钱不够:在家等血回到 ReturnPct% 再回去,别空血传回去。
	// 联机 boss 战的条件(主播定):队友活着、在场(离 boss MateCells 格内)、队友自己不在回城,才回;否则留在场上喝药扛
	// (两人同时回城 boss 会脱战)。不要加"队友血要够""离 boss 多近"这种条件:11-17 晚克就是因为这两条"死战不退"死了两次。
	// 单人打 boss 没有队友扛,回城 = boss 脱战,所以只在没 boss 时回。
	// 回城期间和刚回城那一阵:BossRegroup(追 boss 传送)、SummonTp 不许把人拽回去(鱼 11-17 报的第 1 条)
	public static class NurseRetreat
	{
		// 【默认关】(11-19 主播):平时不开,要用时 /nurse_retreat {"on":true} 手动打开({"on":false} 关)。
		// 主播先提过"同一个 boss 输两次自动开",随后改口:不要自动开,只要开关接口
		public static bool Enabled = false;
		// 【boss 战里默认开】(12-05 直播 bug 汇总 P0 #3/#6:鱼和克的女皇、双子都是开了 {"on":true,"hp_pct":50} 才过的;
		// 前六把女皇都是 40% 还硬吃、被秒、复活太远、boss 脱战)。BossAuto=true 时不管 Enabled,场上有 boss 就按 HpPct 回城。
		// 平时(没 boss 的刷怪)还是跟着 Enabled 走,默认关。原来的两条照旧:重生点离护士 >150 格不回、只在队友在 boss 200 格内扛着时才回。
		// 关掉:/nurse_retreat {"boss_auto":false}
		public static bool BossAuto = true;
		public static int HpPct = 50, ReturnPct = 75;
		// 这一刻自动回城开着没有:手动开关开着,或者 boss 在场且 boss 默认开
		static bool On(bool bossNow) => Enabled || BossAuto && bossNow;
		const int MateCells = 200;
		// 追护士:每 ChaseEvery 帧看一次她挪了没有,挪了 ChaseMoveCells 格以上就重新发寻路;最多重发 MaxChases 次
		const int ChaseEvery = 30, ChaseMoveCells = 3, MaxChases = 6, TalkEvery = 10;
		const int NurseTimeoutTicks = 45 * 60, RegenTimeoutTicks = 150 * 60, CooldownTicks = 10 * 60;
		// 【护士离重生点太远就不回城】(12-02 K3:重生点设在左地牢的床,护士在家,建场地时残血 → 魔镜回了地牢的床,再寻路追 2480 格外的护士)。
		// 回城落在重生点;重生点离最近的护士超过这么多格,回城也够不着她:不回城,原地喝药扛。追护士时她离人超过这么多格也不追,原地等血
		const int NurseFarCells = 150;
		static uint _lastSkipLog, _lastFarLog;

		enum Ph { Idle, Recall, Nurse, Regen, Done }
		static Ph _ph = Ph.Idle;
		static uint _phAt, _doneAt, _lastNoMate, _lastTalkTry;
		static int _chases, _nurseWho = -1;
		static Point _navGoal;
		static bool _boss, _manual;
		static Vector2 _field;
		static string _bossName = "";
		public static string Last = "idle";


		public static bool Active => _ph is Ph.Recall or Ph.Nurse or Ph.Regen;
		// 正在走去护士身边(走位让脚,见 AutomationPriority.HoldsFooting)
		public static bool WalkingToNurse => _ph == Ph.Nurse && (RecedingNav.Active || PylonRoute.IsRunning);

		// 回城后的这一阵(自己 /recall 的也算):别让"boss 跑去队友那边了自动传过去"把人拽回 boss 旁边。
		// 血回到 90% 以上、或者回城 60 秒后才放开
		public static bool HoldRegroup(Player p)
		{
			if (Active) return true;
			if (p == null) return false;
			if (p.talkNPC >= 0 && p.talkNPC < Main.maxNPCs && Main.npc[p.talkNPC].active && Main.npc[p.talkNPC].type == NPCID.Nurse) return true;
			return Recall.LastDoneTick != 0 && Main.GameUpdateCount - Recall.LastDoneTick < 60 * 60 && p.statLife < p.statLifeMax2 * 0.9f;
		}

		static void Log(string s) { Last = s; DiagLog.Write("[nurse] " + s); }
		static void Emit(string phase, string detail) =>
			EventBus.Emit("nurse_retreat", "{\"phase\":\"" + phase + "\",\"detail\":\"" + HttpServerSystem.JsonEscPublic(detail) + "\"}");

		static void Enter(Ph ph) { _ph = ph; _phAt = Main.GameUpdateCount; }
		static uint InPhase => Main.GameUpdateCount - _phAt;

		public static void Stop(string why = "外部叫停")
		{
			if (!Active) return;
			if (_ph == Ph.Nurse && RecedingNav.Active) RecedingNav.Stop();
			Finish("stopped:" + why);
		}

		static void Finish(string why)
		{
			Enter(Ph.Done);
			_doneAt = Main.GameUpdateCount;
			Log("结束:" + why);
			Emit("done", why);
		}

		// 场上活着的 boss(本体);没有返回 null
		static NPC Boss(Player p)
		{
			int at = NpcScan.Nearest(n => n.boss && !n.friendly, n => Vector2.DistanceSquared(n.Center, p.Center), out _);
			return at < 0 ? null : Main.npc[at];
		}

		// 能替我扛 boss 的队友:活着、同队、离 boss MateCells 格内、自己不在回城
		static Player MateHolding(Player p, NPC boss)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return null;
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.dead || m.whoAmI == p.whoAmI) continue;
				if (p.team != 0 && m.team != p.team) continue;
				if (boss != null && (Math.Abs(m.Center.X - boss.Center.X) > MateCells * 16f || Math.Abs(m.Center.Y - boss.Center.Y) > MateCells * 16f)) continue;
				if (TeamStatus.MateDoing(m.whoAmI).Contains("回城找护士")) continue;
				return m;
			}
			return null;
		}

		static Player AnyMate(Player p)
		{
			foreach (var m in Main.player)
				if (m != null && m.active && !m.dead && m.whoAmI != p.whoAmI && (p.team == 0 || m.team == p.team)) return m;
			return null;
		}

		// 5 秒内打过怪或 3 秒内挨过打都算在打(怪一波一波来,两波之间也算)
		static uint _lastFight;
		static bool Fighting(Player p)
		{
			if (Combat.Target >= 0) _lastFight = Main.GameUpdateCount;
			return _lastFight != 0 && Main.GameUpdateCount - _lastFight < 300 || Combat.LastHurtTick != 0 && Main.GameUpdateCount - Combat.LastHurtTick < 180;
		}

		// 手动开一轮(/nurse_retreat {"go":true}):不看血线和战斗,直接回城找护士
		public static string StartManual(Player p)
		{
			if (Active) return "already_running";
			if (p == null || !p.active || p.dead) return "no_player";
			var boss = Boss(p);
			return Begin(p, boss, manual: true) ? "ok" : Last;
		}

		public static void Tick()
		{
			var p = Main.LocalPlayer;
			if (Main.dedServ || p == null || !p.active) return;
			if (Active && p.dead) { Finish("死了"); return; }
			// 12-02 K3:关了开关还在 phase:regen「在家等血回到 75%」,要 /nurse_retreat_stop 才停。自动开的一轮跟着开关走;手动 go 的不管开关
			// 12-05:boss 默认开的那一轮(_boss)看 BossAuto;boss 死了/跑了 Back 里自己收尾,这里不因为"boss 没了"提前停
			if (Active && !_manual && !(Enabled || _boss && BossAuto)) { Stop("开关关了"); return; }
			if (_ph == Ph.Recall) { TickRecall(p); return; }
			if (_ph == Ph.Nurse) { TickNurse(p); return; }
			if (_ph == Ph.Regen) { TickRegen(p); return; }

			// 要不要开一轮
			if (Combat.Target >= 0) _lastFight = Main.GameUpdateCount;
			if (!(Enabled || BossAuto) || p.dead || Manual.On || !Combat.Enabled || !AgentPermissions.Attack) return;
			if (p.statLife >= p.statLifeMax2 * HpPct / 100f) return;
			if (_doneAt != 0 && Main.GameUpdateCount - _doneAt < CooldownTicks) return;
			var boss2 = Boss(p);
			if (!On(boss2 != null)) return;
			if (boss2 == null && !Fighting(p)) return;
			// 12-02 K3(主播同意的默认):没 boss 时只在刷怪类任务里回城(狩猎、定点刷怪、守护队友、入侵/撒旦军队)。
			// 建场地、挖矿、赶路这些干活时挨一下打不回城(以前建场地被打到 48 血就魔镜回城,活全停了)
			if (boss2 == null && !FarmTask())
			{
				if (Main.GameUpdateCount - _lastSkipLog > 1800) { _lastSkipLog = Main.GameUpdateCount; Log($"血 {p.statLife}/{p.statLifeMax2},没 boss、也不在刷怪任务里(干活挨打),不回城"); }
				return;
			}
			if (!Recall.HasTool(p) && !NearNurse(p)) return;
			// 12-02 K3:重生点离护士太远,回城也够不着 → 不回城,原地喝药扛
			if (!NearNurse(p) && NurseFromSpawn(p, out string far) is false)
			{
				_doneAt = Main.GameUpdateCount;   // 冷却 10 秒再看,不每帧算
				if (p.potionDelay == 0 && p.statLife < p.statLifeMax2) PotionLog.By("残血找护士(护士离重生点太远,不回城)", () => p.QuickHeal());
				if (Main.GameUpdateCount - _lastFarLog > 1800) { _lastFarLog = Main.GameUpdateCount; Log($"血 {p.statLife}/{p.statLifeMax2}:{far},不回城,原地喝药扛"); Emit("skipped", far); }
				return;
			}
			if (boss2 != null && MateHolding(p, boss2) == null)
			{
				if (Main.GameUpdateCount - _lastNoMate > 600)
				{
					_lastNoMate = Main.GameUpdateCount;
					Log($"血 {p.statLife}/{p.statLifeMax2} 但{(Main.netMode == NetmodeID.MultiplayerClient ? "队友不在场(死了/离 boss 太远/也在回城)" : "单人没有队友扛")},{boss2.FullName} 还在 → 留在场上喝药扛");
				}
				return;
			}
			Begin(p, boss2, manual: false);
		}

		// 刷怪类任务:狩猎(含定点)、定点刷怪 /farm、守护队友、入侵/南瓜月霜月/撒旦军队
		static bool FarmTask() => HuntMode.On || Farm.IsRunning || global::AiTerra.Guard.IsRunning || EventValue.Active || Dd2.Active;

		// 回城落在哪:有床的重生点,没有就世界出生点
		static Point SpawnTile(Player p) => p.SpawnX >= 0 && p.SpawnY >= 0 ? new Point(p.SpawnX, p.SpawnY) : new Point(Main.spawnTileX, Main.spawnTileY);

		// 回城后够不够得着护士:重生点离最近的护士 NurseFarCells 格内 → true;否则 false,why 说清楚
		static bool NurseFromSpawn(Player p, out string why)
		{
			var sp = SpawnTile(p);
			Vector2 home = sp.ToVector2();
			// 量的是格距(像素 /16 以后的直线距离)
			int best = NpcScan.Nearest(IsNurse, n => Vector2.Distance(n.Center / 16f, home), out float bd);
			string spWhat = p.SpawnX >= 0 ? $"重生点(床)({sp.X},{sp.Y})" : $"重生点(世界出生点)({sp.X},{sp.Y})";
			if (best < 0) { why = $"没有护士(死了或没住进来),回城到{spWhat}也治不了"; return false; }
			var nc = Main.npc[best].Center / 16f;
			why = $"{spWhat}离最近的护士 ({(int)nc.X},{(int)nc.Y}) {(int)bd} 格";
			if (bd > NurseFarCells) { why += $",超过 {NurseFarCells} 格,回城也够不着"; return false; }
			return true;
		}

		static bool NearNurse(Player p)
		{
			int w = FindNurse(p);
			return w >= 0 && Vector2.Distance(p.Center, Main.npc[w].Center) < 60 * 16f;
		}

		static bool Begin(Player p, NPC boss, bool manual)
		{
			_boss = boss != null; _bossName = boss?.FullName ?? ""; _manual = manual;
			_field = p.Center; _chases = 0; _nurseWho = -1; _navGoal = new Point(-1, -1);
			string what = $"血 {p.statLife}/{p.statLifeMax2}{(boss != null ? $",{boss.FullName} 在场" : ",在打怪")}";
			if (NearNurse(p))
			{
				Enter(Ph.Nurse);
				Log(what + " → 护士就在附近,直接过去治疗");
				Emit("nurse", what);
				return true;
			}
			// 12-02 K3:手动 go 也一样,回城够不着护士就不回(自动的在 Tick 里已经挡过)
			if (!NurseFromSpawn(p, out string far)) { Log(what + " → " + far + ",不回城"); _doneAt = Main.GameUpdateCount; Emit("skipped", far); return false; }
			// Recall.Start 开头会 Halt.All(停手上所有活);这时还没算开工,不会把自己停掉
			if (!Recall.Start(5, out string why, halt: true)) { Log(what + " → 回不了城:" + why); _doneAt = Main.GameUpdateCount; Emit("failed", "recall:" + why); return false; }
			Enter(Ph.Recall);
			Log(what + " → 回城找护士" + (manual ? "(手动)" : ""));
			Emit("recall", what);
			return true;
		}

		static void TickRecall(Player p)
		{
			if (Recall.IsRunning) return;
			if (Recall.Outcome != "done") { Finish("回城没成:" + Recall.Reason); return; }
			Enter(Ph.Nurse);
			Log("回到家了,找护士");
		}

		static bool IsNurse(NPC n) => n.type == NPCID.Nurse;

		// 离人最近的护士在 Main.npc 里的下标;没有 = -1
		static int FindNurse(Player p) => NpcScan.Nearest(IsNurse, n => Vector2.DistanceSquared(n.Center, p.Center), out _);

		static void TickNurse(Player p)
		{
			if (p.statLife >= p.statLifeMax2) { StopNav(); Back(p, "血已经满了"); return; }
			int w = FindNurse(p);
			if (w < 0) { StopNav(); Log("护士不在(死了或没住进来),在家等血回到 " + ReturnPct + "%"); Emit("regen", "no_nurse"); Enter(Ph.Regen); return; }
			var nurse = Main.npc[w];
			_nurseWho = w;
			// 12-02 K3:护士离人太远(白天走远了、重生点不在家)不追,原地等血
			int nd = (int)(Vector2.Distance(nurse.Center, p.Center) / 16f);
			if (nd > NurseFarCells) { StopNav(); Log($"护士在 {nd} 格外,超过 {NurseFarCells} 格不追,原地等血回到 {ReturnPct}%"); Emit("regen", "nurse_far:" + nd); Enter(Ph.Regen); return; }
			if (InPhase > NurseTimeoutTicks) { StopNav(); Log($"追护士 {NurseTimeoutTicks / 60} 秒没追上,在家等血回到 {ReturnPct}%"); Enter(Ph.Regen); return; }

			if (BotShop.InTalkRange(p, nurse))
			{
				if (Main.GameUpdateCount - _lastTalkTry < TalkEvery) return;
				_lastTalkTry = Main.GameUpdateCount;
				StopNav();
				var talk = NpcInteraction.Talk(nurse);
				if (talk.Status != 200) { Log("对话没开成:" + talk.Body); return; }
				var heal = NpcInteraction.Choose(nurse, "heal", false, null);
				CloseTalk(p);
				if (heal.Status == 200) { Log($"护士治好了:{heal.Body}"); Emit("healed", heal.Body); Back(p, "治好了"); return; }
				if (heal.Body.Contains("insufficient_funds") || heal.Body.Contains("heal_rejected") || heal.Body.Contains("price_limit"))
				{ Log("护士治不了:" + heal.Body + ",在家等血回到 " + ReturnPct + "%"); Enter(Ph.Regen); return; }
				Log("治疗没成,再试:" + heal.Body);
				return;
			}

			// 够不着:追她现在的位置。她走开了(离上次发的目标 ChaseMoveCells 格以上)就重新发,最多 MaxChases 次
			var nt = new Point((int)(nurse.Center.X / 16f), (int)(nurse.Bottom.Y / 16f) - 1);
			bool moved = _navGoal.X < 0 || Math.Abs(nt.X - _navGoal.X) + Math.Abs(nt.Y - _navGoal.Y) >= ChaseMoveCells;
			bool idle = !RecedingNav.Active && !PylonRoute.IsRunning;
			if ((idle || moved && InPhase % ChaseEvery == 0))
			{
				if (_chases >= MaxChases) { StopNav(); Log($"追了 {MaxChases} 次护士都没够着,在家等血回到 {ReturnPct}%"); Enter(Ph.Regen); return; }
				_chases++;
				_navGoal = nt;
				RecedingNav.Start(nt.X, nt.Y, RecedingNav.Mode.Near);
				if (_chases == 1 || moved) Log($"追护士 第{_chases}次 → ({nt.X},{nt.Y}){(idle && _chases > 1 ? $" 上一趟:{RecedingNav.LastStop}" : "")}");
			}
		}

		static void StopNav() { if (RecedingNav.Active) RecedingNav.Stop(); }

		static void CloseTalk(Player p)
		{
			if (p.talkNPC < 0) return;
			p.SetTalkNPC(-1);
			Main.npcChatText = "";
			if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncTalkNPC, number: p.whoAmI);
		}

		static void TickRegen(Player p)
		{
			if (p.statLife >= p.statLifeMax2 * ReturnPct / 100f) { Back(p, $"血回到 {p.statLife}/{p.statLifeMax2}"); return; }
			// 等的时候护士回来了(白天走回家、刚刷出来)就再去找她
			if (InPhase % 300 == 299 && FindNurse(p) is int fw && fw >= 0 && _chases < MaxChases
				&& Vector2.Distance(Main.npc[fw].Center, p.Center) <= NurseFarCells * 16f) { Enter(Ph.Nurse); return; }
			if (InPhase > RegenTimeoutTicks) Finish($"等了 {RegenTimeoutTicks / 60} 秒血才 {p.statLife},不回去了");
		}

		// 治好了:立刻回去。boss 战(联机)传到队友身边;刷怪按原路走回战场
		static void Back(Player p, string why)
		{
			var boss = Boss(p);
			if (_boss)
			{
				if (boss == null) { Finish(why + ";boss 已经没了,留在家里"); return; }
				var mate = MateHolding(p, boss) ?? AnyMate(p);
				if (mate == null) { Finish(why + ";队友不在(死了/掉线),不回去"); return; }
				string r = TeleportToMate.Go(p, mate.name, out bool ok);
				Finish(why + (ok ? $";传回 {mate.name} 身边打 {boss.FullName}" : $";想传回 {mate.name} 身边没成:{r}"));
				return;
			}
			if (_manual) { Finish(why); return; }
			// 刷怪:联机队友还在原来那片就传过去(快),不然走回去
			var m2 = AnyMate(p);
			if (m2 != null && Vector2.Distance(m2.Center, _field) < 80 * 16f)
			{
				string r = TeleportToMate.Go(p, m2.name, out bool ok);
				if (ok) { Finish(why + $";传回 {m2.name} 身边接着刷"); return; }
			}
			if (Vector2.Distance(p.Center, _field) > 30 * 16f)
			{
				RecedingNav.Start((int)(_field.X / 16f), (int)(_field.Y / 16f), RecedingNav.Mode.Near, resumable: true);
				Finish(why + $";寻路回战场 ({(int)(_field.X / 16f)},{(int)(_field.Y / 16f)})");
				return;
			}
			Finish(why);
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			return "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false") + ",\"boss_auto\":" + (BossAuto ? "true" : "false") + ",\"hp_pct\":" + HpPct + ",\"return_pct\":" + ReturnPct
				+ ",\"running\":" + (Active ? "true" : "false") + ",\"phase\":\"" + _ph.ToString().ToLowerInvariant() + "\",\"boss\":\"" + HttpServerSystem.JsonEscPublic(_bossName)
				+ "\",\"chases\":" + _chases + ",\"hold_regroup\":" + (HoldRegroup(p) ? "true" : "false")
				+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}";
		}

		internal static bool Handles(string path) => path is "/nurse_retreat" or "/nurse_retreat_status" or "/nurse_retreat_stop";

		// POST /nurse_retreat {"on":bool,"hp_pct":25,"return_pct":75,"go":true}:开关、调线;go=立刻回城找护士(不看血线,关着也能用)
		internal static (int Status, string Body) Dispatch(string path, string payload)
		{
			bool go = false, stop = false, turnedOff = false;
			if (path == "/nurse_retreat" && !string.IsNullOrWhiteSpace(payload))
			{
				try
				{
					using var doc = System.Text.Json.JsonDocument.Parse(payload);
					var o = doc.RootElement;
					if (o.TryGetProperty("on", out var on) && (on.ValueKind == System.Text.Json.JsonValueKind.True || on.ValueKind == System.Text.Json.JsonValueKind.False)) Enabled = on.GetBoolean();
					if (o.TryGetProperty("boss_auto", out var ba) && (ba.ValueKind == System.Text.Json.JsonValueKind.True || ba.ValueKind == System.Text.Json.JsonValueKind.False)) BossAuto = ba.GetBoolean();
					if (o.TryGetProperty("hp_pct", out var h) && h.TryGetInt32(out int hv)) HpPct = Math.Clamp(hv, 5, 90);
					if (o.TryGetProperty("return_pct", out var r) && r.TryGetInt32(out int rv)) ReturnPct = Math.Clamp(rv, 20, 100);
					go = o.TryGetProperty("go", out var g) && g.ValueKind == System.Text.Json.JsonValueKind.True;
					// 12-02 K3:{"on":false} 立即停掉正在跑的这一轮;{"stop":true} 同 /nurse_retreat_stop
					turnedOff = o.TryGetProperty("on", out var on2) && on2.ValueKind == System.Text.Json.JsonValueKind.False;
					stop = o.TryGetProperty("stop", out var sv) && sv.ValueKind == System.Text.Json.JsonValueKind.True;
				}
				catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }
			}
			bool ok = HttpServerSystem.OnMain(() =>
			{
				var p = Main.LocalPlayer;
				if (Main.gameMenu || p == null || !p.active) return null;
				if (path == "/nurse_retreat_stop" || stop) Stop();
				else if (turnedOff) Stop("开关关了");
				string started = go ? StartManual(p) : null;
				string s = StatusJson();
				return started == null ? s : s.Insert(s.Length - 1, ",\"started\":\"" + HttpServerSystem.JsonEscPublic(started) + "\"");
			}, out string body, timeoutMs: 2500);
			if (!ok) return Day2Http.Fail("game_busy", 503);
			if (body == null) return Day2Http.Fail("no_player", 409);
			return (200, body);
		}
	}
}
