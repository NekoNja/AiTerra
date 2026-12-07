using System.Linq;
using System.Collections.Generic;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【解救被困 NPC】(11-12 主播:"检测到被束缚的 npc,agent 可以调用接口来自动寻路并且解救")。
	// 原版(NPC.VanillaAI_Inner → AI_000_TransformBoundNPC,IL 核对):这几种被困的,只要有玩家在和它对话(talkNPC)就 Transform 成城镇 NPC
	//   高尔夫球手 589→588、哥布林 105→107、巫师 106→108、机械师 123→124、发型师 354→353、渔夫 376→369、酒馆老板 579→550
	//   联机由服务器判:客户端发 SyncTalkNPC(NpcInteraction.Talk 已经发)
	// 发现:每 2 秒扫一遍本机看得到的 NPC,新看到的被困 NPC 记一条 bound_npc_seen 事件(同一个只记一次)
	// 解救:POST /rescue_npc {"who":N} 或不给(最近的)→ 寻路到它旁边(RecedingNav Near)→ 够得着就对话 → 等它变成城镇 NPC
	public static class RescueNpc
	{
		public static readonly Dictionary<int, int> Bound = new()
		{
			[NPCID.GolferRescue] = NPCID.Golfer,
			[NPCID.BoundGoblin] = NPCID.GoblinTinkerer,
			[NPCID.BoundWizard] = NPCID.Wizard,
			[NPCID.BoundMechanic] = NPCID.Mechanic,
			[NPCID.WebbedStylist] = NPCID.Stylist,
			[NPCID.SleepingAngler] = NPCID.Angler,
			[NPCID.BartenderUnconscious] = NPCID.DD2Bartender,
		};

		public static bool IsBound(NPC n) => n != null && n.active && Bound.ContainsKey(n.type);

		// Approach(12-04 #43):NPC 不在加载范围(联机客户端只看得到身边的),先走到最后看到它的地方,看见了再转 Walk
		enum Ph { Idle, Approach, Walk, Wait }
		static Ph _ph = Ph.Idle;
		static int _who = -1, _type, _ticks, _navTries, _talks;
		static string _name = "";
		const int MaxNavTries = 4, WaitTicks = 120, MaxTalks = 3;
		// 走到记住的位置这么近还没看到它,就算它不在那了;到了记住的位置附近,这么多格内同种的被困 NPC 都算它(联机重新同步下标一般不变,保险起见按种类认)
		const int ArriveCells = 12;
		static int _tx, _ty, _lostSwitches;   // _lostSwitches:这一单 Walk 里跟丢几回转 Approach(最多 3 回,别来回打转)

		public static string Outcome = "idle", Reason = "", Last = "";
		public static bool IsRunning => _ph != Ph.Idle;
		// 这次是不是先走去记住的位置(回包说明用)
		public static bool Approaching => _ph == Ph.Approach;
		public static string ApproachNote = "";

		// 【记住最后看到的位置】(12-04 #43:bound_npc_seen 报受缚巫师 who=26 在 (3443,722),人走远后 /rescue_npc {"who":26} 回 not_bound_npc、bound:[]——
		// 联机客户端离远了 NPC 不再同步,Main.npc[26] 变成 inactive,认不出来)。Scan 每 2 秒把看得到的被困 NPC 的下标、种类、坐标记下来;
		// 看得到它变成城镇 NPC(救出来了)或者那个下标换成了别的 NPC 就删掉;看不到(inactive)就留着
		static readonly Dictionary<int, (int type, string name, int x, int y, uint seen)> _lastAt = new();

		public static bool Start(int? who, out string why)
		{
			why = "";
			ApproachNote = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy"; return false; }
			_lostSwitches = 0;
			NPC npc = null;
			if (who is int w) npc = (uint)w < Main.maxNPCs ? Main.npc[w] : null;
			else
			{
				float best = float.MaxValue;
				for (int i = 0; i < Main.maxNPCs; i++)
					if (IsBound(Main.npc[i]) && Vector2.DistanceSquared(p.Center, Main.npc[i].Center) < best) { best = Vector2.DistanceSquared(p.Center, Main.npc[i].Center); npc = Main.npc[i]; }
			}
			if (!IsBound(npc))
			{
				// 12-04 #43:现在认不出,但以前看到过(而且那个下标现在没有别的 NPC):先走过去
				int rw = -1;
				if (who is int w2) { if (Remembered(w2)) rw = w2; }
				else
				{
					float best = float.MaxValue;
					foreach (var (i, r) in _lastAt)
					{
						if (!Remembered(i)) continue;
						float d = Vector2.DistanceSquared(p.Center, new Vector2(r.x * 16f, r.y * 16f));
						if (d < best) { best = d; rw = i; }
					}
				}
				if (rw >= 0)
				{
					var r = _lastAt[rw];
					_who = rw; _type = r.type; _name = r.name; _tx = r.x; _ty = r.y; _ticks = 0; _navTries = 0; _talks = 0;
					_ph = Ph.Approach; Outcome = "running"; Reason = "";
					int ago = (int)((Main.GameUpdateCount - r.seen) / 60);
					ApproachNote = $"{_name} 现在不在加载范围(离远了联机看不到),先走到最后看到它的地方 ({_tx},{_ty})({ago} 秒前看到的),到了看见它再救。注意:被困 NPC 是洞穴层按刷怪规则刷出来的,人走远了它会像普通怪一样消失,隔久了多半已经不在";
					Last = $"去救 {_name}:先走到最后看到的 ({_tx},{_ty})";
					DiagLog.Write("[rescue] " + ApproachNote);
					TakeOver();
					return true;
				}
				why = who.HasValue ? "not_bound_npc" : "no_bound_npc_seen"; Outcome = "failed"; Reason = why; return false;
			}
			_who = npc.whoAmI; _type = npc.type; _name = npc.TypeName; _ticks = 0; _navTries = 0; _talks = 0;
			_ph = Ph.Walk; Outcome = "running"; Reason = "";
			Last = $"去救 {_name}({(int)(npc.Center.X / 16)},{(int)(npc.Center.Y / 16)})";
			DiagLog.Write("[rescue] " + Last);
			TakeOver();
			return true;
		}

		// 【和挖矿/采集不同时跑】(12-05 克:挖钛金矿时 agent 叫 /rescue_npc,两边各起 RecedingNav 互相顶掉——日志 #452 cancelled、#454/#456/#458 都"被 N 取代",
		// 人在矿脉 (2862,1133)/(2996,1405)/(3172,1356) 和发型师 (2870,1265) 之间来回拖了 300 多格,救的那头 4 分钟后 agent 叫停)。
		// 后叫的赢:开救就停掉正在挖的单子;救到一半 agent 又开了挖矿/采集(Harvest.Jobs 变了),救这头收工让路(task_done 写清)。
		// 寻路自己挖路不走 Harvest(NavScaffold 只在 /scaffold 清理时用),自动清墓碑见到救 NPC 在跑会等它(Harvest.OtherJobThanGraves)
		static int _harvestJobs;
		static void TakeOver()
		{
			if (MineMulti.Active) MineMulti.Stop("让路给救 NPC");
			if (Harvest.IsRunning) { DiagLog.Write("[rescue] 先停掉正在挖的单子(两个同时跑会互相抢寻路)"); Harvest.Stop("让路给救 NPC"); }
			_harvestJobs = Harvest.Jobs;
		}

		// 这个下标记着一个被困 NPC(下标现在被别的怪占着也算:联机里出了同步范围下标会被重用,见 Scan)
		static bool Remembered(int i) => (uint)i < Main.maxNPCs && _lastAt.ContainsKey(i);

		// 走过去的路上:原下标重新同步过来了,或者记住的位置附近有同种的被困 NPC,就认它
		static NPC FindApproached()
		{
			var n = Main.npc[_who];
			if (IsBound(n) && n.type == _type) return n;
			// 12-04 实测:重新同步后下标 25→18、位置也差了 77 格(记住的坐标是远处同步来的,不准),40 格内找不到,走到了报「没看到它」,
			// 眼前就站着那只受缚巫师。同种被困 NPC 原版同时只有一只:加载范围里看到同种的就认它(多只取离记住的点最近的)
			var at = new Vector2(_tx * 16f + 8f, _ty * 16f + 8f);
			NPC best = null; float bestD = float.MaxValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var m = Main.npc[i];
				if (!IsBound(m) || m.type != _type) continue;
				float d = Vector2.Distance(m.Center, at);
				if (d < bestD) { best = m; bestD = d; }
			}
			return best;
		}

		static void ApproachTick(Player p)
		{
			var seen = FindApproached();
			if (seen != null)
			{
				if (RecedingNav.Active) RecedingNav.Stop();
				_who = seen.whoAmI; _navTries = 0;
				_ph = Ph.Walk;
				Last = $"走近了看到 {_name}({(int)(seen.Center.X / 16)},{(int)(seen.Center.Y / 16)}),去救";
				DiagLog.Write("[rescue] " + Last);
				return;
			}
			// 被别人救了:那个下标现在是它对应的城镇 NPC
			var n = Main.npc[_who];
			if (n.active && Bound.TryGetValue(_type, out int town) && n.type == town)
			{
				_lastAt.Remove(_who);
				Finish("done", $"{n.FullName} 已经被救出来了(不是我救的)");
				return;
			}
			if (RecedingNav.Active) return;
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			if (System.Math.Abs(px - _tx) <= ArriveCells && System.Math.Abs(py - _ty) <= ArriveCells)
			{
				_lastAt.Remove(_who);
				Finish("failed", $"走到了最后看到 {_name} 的地方 ({_tx},{_ty}),没看到它——被困 NPC 和普通怪一样,人走远就会消失(12-04 实测:受缚巫师都是在离人 68~88 格处刷出来、走开后没了)。在洞穴层附近多待会儿会再刷一只,看到 bound_npc_seen 就马上救");
				return;
			}
			if (++_navTries > MaxNavTries) { Finish("failed", $"走不到最后看到 {_name} 的地方 ({_tx},{_ty}):{RecedingNav.LastStop}"); return; }
			bool overWater = Predicates.InBounds(_tx, _ty + 2) && (Main.tile[_tx, _ty + 1].LiquidAmount > 0 || Main.tile[_tx, _ty + 2].LiquidAmount > 0);
			RecedingNav.Start(_tx, _ty, RecedingNav.Mode.Near, ignoreWater: overWater);
		}

		public static void Stop(string why)
		{
			if (!IsRunning) return;
			if (RecedingNav.Active) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Idle; Outcome = outcome; Reason = reason;
			DiagLog.Write($"[rescue] {outcome} {reason}");
		}

		public static void Tick()
		{
			Scan();
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || p.dead) { Finish("failed", "player_dead"); return; }
			if (Harvest.IsRunning && Harvest.Jobs != _harvestJobs) { Finish("stopped", "agent 又叫了挖矿/采集,救 NPC 这头让路(两个同时跑会互相抢寻路)"); return; }
			if (_ph == Ph.Approach) { ApproachTick(p); return; }
			var npc = Main.npc[_who];
			// 变成城镇 NPC 了(联机是服务器转的,同一个下标)
			if (npc.active && Bound.TryGetValue(_type, out int town) && npc.type == town)
			{
				if (p.talkNPC == _who) p.SetTalkNPC(-1);
				Main.npcChatText = "";
				Last = $"救出了 {npc.FullName}";
				Finish("done", Last);
				EventBus.Emit("npc_rescued", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(npc.FullName) + "\",\"type\":" + npc.type + ",\"at\":[" + (int)(npc.Center.X / 16) + "," + (int)(npc.Center.Y / 16) + "]}");
				return;
			}
			// 12-04 #43:走着走着它出了加载范围(inactive,或者下标已经被别的怪占了),记得位置就改成先走到那里
			if ((!npc.active || npc.type != _type) && _ph == Ph.Walk && _lostSwitches < 3 && _lastAt.Values.Where(v => v.type == _type).Select(v => ((int, int, int)?)(v.type, v.x, v.y)).FirstOrDefault() is { } lost)
			{
				if (RecedingNav.Active) RecedingNav.Stop();
				_lostSwitches++;
				_tx = lost.Item2; _ty = lost.Item3; _navTries = 0; _ph = Ph.Approach;
				DiagLog.Write($"[rescue] {_name} 出了加载范围,先走到最后看到它的地方 ({_tx},{_ty})");
				return;
			}
			if (!npc.active || npc.type != _type) { Finish("failed", $"{_name} 不见了(别人救了/离开了加载范围)"); return; }
			if (_ph == Ph.Walk)
			{
				if (BotShop.InTalkRange(p, npc))
				{
					if (RecedingNav.Active) RecedingNav.Stop();
					var (st, body) = NpcInteraction.Talk(npc);
					_talks++;
					if (st != 200) { if (_talks >= MaxTalks) Finish("failed", "对话打不开:" + body); return; }
					_ph = Ph.Wait; _ticks = 0;
					DiagLog.Write($"[rescue] 到了,和 {_name} 对话");
					return;
				}
				if (RecedingNav.Active) return;
				if (++_navTries > MaxNavTries) { Finish("failed", $"走不到 {_name} 旁边:{RecedingNav.LastStop}"); return; }
				// 【漂在水上的也能救】(11-15 实测:睡着的渔夫刷在海面上 (6169,328),离岸 45 格,目标当悬空点报 air_unreachable)。NPC 在水里/水面上就不避水走过去
				int nx = (int)(npc.Center.X / 16f), ny = (int)(npc.Center.Y / 16f);
				bool overWater = npc.wet || Predicates.InBounds(nx, ny + 2) && (Main.tile[nx, ny + 1].LiquidAmount > 0 || Main.tile[nx, ny + 2].LiquidAmount > 0);
				RecedingNav.Start(nx, ny, RecedingNav.Mode.Near, ignoreWater: overWater);
				return;
			}
			// Wait:对话开着,等原版(或服务器)转换
			if (++_ticks > WaitTicks)
			{
				if (_talks >= MaxTalks) { Finish("failed", $"对话了 {_talks} 次 {_name} 还没变(这种可能不是对话就能救的)"); return; }
				_ph = Ph.Walk;
			}
		}

		// ── 发现 ──
		// 每个 NPC 下标看到的是哪种被困 NPC(同一个只报一次)
		static readonly Dictionary<int, int> _seen = new();
		static uint _nextScan;

		static void Scan()
		{
			if (Main.GameUpdateCount < _nextScan) return;
			_nextScan = Main.GameUpdateCount + 120;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			// 12-04 #43 实测:联机里被困 NPC 出了同步范围,客户端马上把这个下标给别的怪用,原来「下标换成别的 NPC 就删」把记忆删光了
			// (鱼 138 格外看到受缚巫师,一转身 remembered 就空了)。改成:下标被占了不删;救出来了(对应的城镇 NPC 出现)才删;
			// 同种的在别的下标又看到了,旧下标那条去掉(原版同种被困 NPC 同时只有一只,重新同步后下标/坐标会变)
			foreach (int k in _lastAt.Keys.ToList())
				if (Bound.TryGetValue(_lastAt[k].type, out int townType) && NPC.AnyNPCs(townType)) _lastAt.Remove(k);
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!IsBound(n)) { _seen.Remove(i); continue; }
				foreach (int k in _lastAt.Keys.ToList())
					if (k != i && _lastAt[k].type == n.type) _lastAt.Remove(k);
				_lastAt[i] = (n.type, n.TypeName, (int)(n.Center.X / 16), (int)(n.Center.Y / 16), Main.GameUpdateCount);
				if (_seen.TryGetValue(i, out int t) && t == n.type) continue;
				_seen[i] = n.type;
				int dist = (int)(Vector2.Distance(p.Center, n.Center) / 16f);
				DiagLog.Write($"[rescue] 看到被困的 {n.TypeName} ({(int)(n.Center.X / 16)},{(int)(n.Center.Y / 16)}) {dist} 格");
				EventBus.Emit("bound_npc_seen", "{\"who\":" + i + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(n.TypeName) + "\",\"type\":" + n.type
					+ ",\"at\":[" + (int)(n.Center.X / 16) + "," + (int)(n.Center.Y / 16) + "],\"dist\":" + dist + ",\"rescue\":\"POST /rescue_npc {\\\"who\\\":" + i + "}\"}");
			}
		}

		public static void OnWorldUnload() { _seen.Clear(); _lastAt.Clear(); _ph = Ph.Idle; }

		public static string ListJson()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder("{\"ok\":true,\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\",\"last\":\"").Append(HttpServerSystem.JsonEscPublic(Last)).Append("\",\"bound\":[");
			bool first = true;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!IsBound(n)) continue;
				if (!first) sb.Append(',');
				first = false;
				int dist = p == null ? -1 : (int)(Vector2.Distance(p.Center, n.Center) / 16f);
				sb.Append("{\"who\":").Append(i).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(n.TypeName)).Append("\",\"type\":").Append(n.type)
					.Append(",\"at\":[").Append((int)(n.Center.X / 16)).Append(',').Append((int)(n.Center.Y / 16)).Append("],\"dist\":").Append(dist).Append('}');
			}
			// 12-04 #43:以前看到过、现在不在加载范围的(/rescue_npc {"who":N} 会先走到 last_at 再救)
			sb.Append("],\"remembered\":[");
			first = true;
			foreach (var (i, r) in _lastAt)
			{
				if (IsBound(Main.npc[i]) && Main.npc[i].type == r.type) continue;   // 正看得见的列在 bound 里
				if (!first) sb.Append(',');
				first = false;
				int dist = p == null ? -1 : (int)(Vector2.Distance(p.Center, new Vector2(r.x * 16f, r.y * 16f)) / 16f);
				sb.Append("{\"who\":").Append(i).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(r.name)).Append("\",\"type\":").Append(r.type)
					.Append(",\"last_at\":[").Append(r.x).Append(',').Append(r.y).Append("],\"dist\":").Append(dist)
					.Append(",\"seen_s_ago\":").Append((Main.GameUpdateCount - r.seen) / 60).Append(",\"loaded\":false}");
			}
			if (_ph == Ph.Approach) sb.Append("],\"approaching\":{\"who\":").Append(_who).Append(",\"to\":[").Append(_tx).Append(',').Append(_ty).Append("]}");
			else sb.Append(']');
			return sb.Append('}').ToString();
		}
	}
}
