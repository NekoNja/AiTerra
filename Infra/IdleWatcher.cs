using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【闲下来事件 idle】(11-24 主播:"ai 只能完成我说的特定任务,没有自发的想法"。docs/自主行动方案_草稿_20261124.md C 节)。
	// 鱼/克做完一件事就愣在原地:tb_wait 只等自己发的任务,根本没任务时没人叫醒它。这里在【手上什么活都没有】时发一条 idle:
	//   活着、不是人工(/halt)、场上没 boss、没有入侵/月亮事件/撒旦军队/四柱、身上没有任何任务在跑,连续 AfterS 秒 → 发 idle;
	//   一直闲着每 RepeatS 秒再发一次;一忙起来(或死了、来 boss)就从头计时。
	// idle 进 EventBus.Urgent:带 types 长轮询的 /events 收到它提前返回,不在 types 里也会出现在 highlights。
	//
	// 【"忙不忙"怎么判】不靠手写清单(新任务加了容易漏):第一次用时反射扫本模组所有类型的静态 bool 属性/字段
	//   IsRunning / IsActive / Running(Harvest、Arena、Hellevator、Stash、GiveJob、Fishing、Farm、Guard、NavRunner、
	//   MineCoordinator……全是这个名字),再补几个叫 Active/On 的(RecedingNav 寻路、狩猎 HuntMode.On、护士、氧气保护……)
	//   和 TaskWatcher.Running()(收东西 receive 这种只有 Outcome 的)。去掉几个不是任务的(回放、语音、走位宏)。
	//   /idle {} 列出现在是谁占着,/idle {"probes":true} 列全部探针。
	// 计时用游戏帧:单机切出去暂停时不算闲。不存档,默认开;/idle {"on":false} 关(重进游戏恢复开)。
	public class IdleWatcher : ModSystem
	{
		public static bool On = true;
		public static int AfterS = 20;
		public static int RepeatS = 0;    // 11-24 主播先改成 30 秒,后来定"防止过度被动调用":一段闲只推一次(0 = 不重发;参数照旧能调)
		// 【主播说待命】(11-24 主播定:不往提示词里加规则,做进模组)。主播(Nek)在游戏聊天里说「待命」「别乱跑」就停发 idle,
		// 说「自由活动」再开回;/idle {"standby":true/false} 手动也行。Standby 非空 = 停着,内容是谁说的哪句
		public static string Standby = "";
		public static readonly HashSet<string> Streamers = new(StringComparer.OrdinalIgnoreCase) { "Nek" };
		// agent 醒来后选择先不动(比如在跟观众聊):/idle {"snooze_s":N} 这么多秒内不发
		static uint _snoozeUntil;
		const int CheckTicks = 30;          // 半秒看一次
		const int AgentCtrlMs = 10000;      // agent 10 秒内直接按过键(/control、/use_item)也算忙
		const int NearHomeCells = 60;
		const int BriefMax = 300;         // 事件里只带一行摘要(完整的 /situation)

		// ── 探针 ──
		static List<(string Name, Func<bool> Get, bool Nav)> _probes;
		// 不是"任务"的同名开关:语音、走位里的宏动作、战斗计时
		static readonly HashSet<string> Excluded = new()
		{
			"AiTerra.ChatVoice", "AiTerra.Tactic.MacroExec", "AiTerra.JevariaCombat.PlanStats",
			"AiTerra.IdleWatcher",
		};
		// 寻路这一类:它们结束发的 nav_done 只有在"没有别的任务在跑"时才算"上一件任务"(采集/狩猎走路也发 nav_done)
		static readonly HashSet<string> NavTypes = new()
		{
			"RecedingNav", "NavRunner",
			"JumpCoordinator", "PylonRoute", "NavBlast",
		};

		// ── 状态(主线程写;/idle 也在主线程读)──
		static uint _lastCheck;
		static int _idleTicks;              // 连续闲了多少帧
		static int _lastEmitAt = -1;        // 这一段闲里上一次发的时候 _idleTicks 是多少
		static int _nth;                    // 这一段闲里发了几次
		static int _totalEmits;
		static List<string> _busyNow = new();
		static string _blocked = "";        // 不算"有活"但也不发:死了/人工/boss/事件/在菜单
		static List<string> _lastBusy = new();   // 闲下来之前最后一次看到的忙(谁占着)
		static uint _busyEndTick;
		static bool _lastBusyHadNonNav;
		static long _seen = -1;             // 已经看过的事件 seq
		static Rec _lastTask, _lastStep;     // 上一件任务 / 上一个零碎步骤(挖一格、用一下)
		static long _agentCtrlMs;

		sealed class Rec { public string Task, Outcome, Reason; public uint Tick; }
		static readonly HashSet<string> Minor = new() { "mine", "item_use", "hop_up", "settle", "drop", "walk_place", "place", "place_anywhere" };
		static readonly HashSet<string> DoneTypes = new() { "task_done", "nav_done" };

		public override void OnWorldLoad() => ResetAll();
		public override void OnWorldUnload() => ResetAll();
		static void ResetAll()
		{
			_idleTicks = 0; _lastEmitAt = -1; _nth = 0; _busyNow = new(); _blocked = ""; _lastBusy = new();
			_lastTask = _lastStep = null; _seen = -1; _lastCheck = 0; _lastBusyHadNonNav = false; _busyEndTick = 0; _workEndTick = 0; _synthFor = 0;
		}

		// HTTP 线程:agent 直接按键/用东西,记个时间
		public static void NoteRequest(string path)
		{
			if (path is "/control" or "/use_item" or "/item_use" or "/key" or "/keys" or "/press" or "/aim")
				Interlocked.Exchange(ref _agentCtrlMs, EventBus.NowMs());
		}

		public override void PostUpdateEverything()
		{
			if (Main.dedServ || !AgentNetwork.CanAutomate) return;
			uint now = Main.GameUpdateCount;
			if (now - _lastCheck < CheckTicks && _lastCheck != 0) return;
			int dt = _lastCheck == 0 ? CheckTicks : (int)Math.Min(now - _lastCheck, 60u);   // 卡帧/读档跳一大截不算闲
			_lastCheck = now;
			try { Step(dt); } catch (Exception e) { DiagLog.Write("[idle] " + e.Message); }
		}

		static void Step(int dt)
		{
			var p = Main.LocalPlayer;
			ScanDone();
			if (Main.gameMenu || p == null || !p.active) { Reset("no_player"); return; }
			CheckWake(p);
			_blocked = Blocked(p);
			_busyNow = Busy(p);
			if (_blocked.Length > 0 || _busyNow.Count > 0)
			{
				if (_busyNow.Count > 0)
				{
					_lastBusy = _busyNow;
					_lastBusyHadNonNav = _busyNow.Exists(n => !NavTypes.Contains(n.Split('.')[0]));
					_workEndTick = Main.GameUpdateCount;
				}
				_busyEndTick = Main.GameUpdateCount;
				Reset(null);
				return;
			}
			_idleTicks += dt;
			SynthLastTask();
			if (!On || Standby.Length > 0 || Main.GameUpdateCount < _snoozeUntil || WakePending) return;
			bool first = _nth == 0 && _idleTicks >= AfterS * 60;
			bool again = _nth > 0 && RepeatS > 0 && _idleTicks - _lastEmitAt >= RepeatS * 60;
			if (!first && !again) return;
			_nth++; _totalEmits++; _lastEmitAt = _idleTicks;
			string json = EventJson(p);
			EventBus.Emit("idle", json);
			DiagLog.Write($"[idle] 第{_nth}次 闲了{_idleTicks / 60}秒 上一件:{_lastTask?.Task}/{_lastTask?.Outcome} 之前忙:{string.Join(",", _lastBusy)}");
		}

		// 游戏聊天(TeamChat 收到别的玩家说话时调)。只认主播(Streamers 里的名字),弹幕/别的 agent 说"待命"不算
		static readonly string[] ResumeWords = { "自由活动", "取消待命", "不用待命", "解除待命" };
		static readonly string[] StandbyWords = { "待命", "别乱跑", "不要乱跑", "原地等", "先别动" };
		public static void OnChat(string from, string text)
		{
			if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(text) || !Streamers.Contains(from.Trim())) return;
			if (ResumeWords.Any(text.Contains))
			{
				if (Standby.Length == 0) return;
				Standby = "";
				EventBus.Emit("idle_standby", "{\"on\":false,\"by\":\"" + Esc(from) + "\",\"text\":\"" + Esc(text) + "\",\"note\":\"" + Esc("主播说自由活动,idle 恢复") + "\"}");
				DiagLog.Write($"[idle] 主播解除待命:<{from}> {text}");
			}
			else if (StandbyWords.Any(text.Contains))
			{
				Standby = $"主播待命({from}:{(text.Length > 40 ? text.Substring(0, 40) : text)})";
				EventBus.Emit("idle_standby", "{\"on\":true,\"by\":\"" + Esc(from) + "\",\"text\":\"" + Esc(text) + "\",\"note\":\"" + Esc("主播说待命:闲着也不发 idle,等主播说「自由活动」") + "\"}");
				DiagLog.Write($"[idle] 主播待命:<{from}> {text}");
			}
		}

		// 简报里的「上一件」一行
		public static string LastTaskText()
		{
			var r = _lastTask;
			if (r == null) return "";
			// 11-26:dd2 的 won/lost/unknown 以前都落到"失败"(afk 事件里写"dd2 失败(打赢了…)")
			string res = r.Outcome is "done" or "arrived" ? "完成" : r.Outcome == "won" ? "打赢了" : r.Outcome == "lost" ? "输了" : r.Outcome == "unknown" ? "结束(输赢没判出)"
				: r.Outcome is "stopped" or "cancelled" ? "被停" : r.Outcome == "ended" ? "结束" : "失败";
			string reason = r.Reason ?? "";
			if (reason.Length > 50) reason = reason.Substring(0, 50);
			return $"{r.Task} {res}{(reason.Length > 0 ? "(" + reason + ")" : "")} {(Main.GameUpdateCount - r.Tick) / 60}秒前";
		}

		// 【到点叫醒】(11-24 开播流程会话转主播:要等到某个时间的事,这段时间 idle 不催,到点发一条要紧事件 wake)。
		// /idle {"wake_at":"dusk"|"dawn"|"19:30"}(游戏钟,睡觉加速也跟着快)或 {"wake_in_s":120}(现实秒);{"wake_at":""} 取消
		static int _wakeClock = -1, _wakePrevRem = int.MaxValue;   // 游戏钟目标(一天里第几秒)、上次看还剩多少
		static uint _wakeTick;                                     // 现实秒目标(GameUpdateCount)
		static string _wakeWhy = "";
		static bool WakePending => _wakeClock >= 0 || _wakeTick > 0;

		public static string SetWake(string at, int inS, string why)
		{
			_wakeClock = -1; _wakeTick = 0; _wakePrevRem = int.MaxValue; _wakeWhy = why ?? "";
			if (!string.IsNullOrWhiteSpace(at))
			{
				int c = GameClock.Parse(at);
				if (c < 0) return "bad_wake_at";
				_wakeClock = c;
			}
			else if (inS > 0) _wakeTick = Main.GameUpdateCount + (uint)(inS * 60);
			return "";
		}

		static void CheckWake(Player p)
		{
			if (!WakePending) return;
			bool fire = false; string at = "";
			if (_wakeClock >= 0)
			{
				int rem = GameClock.TicksUntil(_wakeClock);
				// 到了:剩的很少,或者绕过了一圈(剩的忽然变多 = 已经过了目标)
				fire = rem <= 60 * Math.Max(1.0, Main.dayRate) || (_wakePrevRem != int.MaxValue && rem > _wakePrevRem + 600);
				_wakePrevRem = rem;
				at = GameClock.Fmt(_wakeClock);
			}
			else if (Main.GameUpdateCount >= _wakeTick) { fire = true; at = "wake_in_s"; }
			if (!fire) return;
			string why = _wakeWhy;
			_wakeClock = -1; _wakeTick = 0; _wakePrevRem = int.MaxValue; _wakeWhy = "";
			// wake 已经叫醒过了,这一段闲不再补一条 idle(11-24 实测同一帧 wake + idle 各一条)
			_nth = Math.Max(_nth, 1); _lastEmitAt = _idleTicks;
			string brief = "";
			try { brief = Situation.Summary(p); } catch { }
			EventBus.Emit("wake", "{\"at\":\"" + Esc(at) + "\",\"clock\":\"" + GameClock.Fmt(GameClock.Now()) + "\",\"day\":" + (Main.dayTime ? "true" : "false")
				+ ",\"why\":\"" + Esc(why) + "\",\"brief\":\"" + Esc(brief) + "\",\"hint\":\"" + Esc("到点了" + (why.Length > 0 ? "(" + why + ")" : "") + "。想看现在能做什么就发 /situation(鱼用 tb_situation)") + "\"}");
			DiagLog.Write($"[idle] 到点叫醒 {at} {why}");
		}

		static string WakeText() => _wakeClock >= 0 ? $"到点叫醒:游戏 {GameClock.Fmt(_wakeClock)}(还有游戏 {GameClock.TicksUntil(_wakeClock) / 60} 分钟)"
			: _wakeTick > 0 ? $"到点叫醒:还有 {(_wakeTick - Main.GameUpdateCount) / 60} 秒" : "";

		static string PausedBy() => !On ? "off" : Standby.Length > 0 ? Standby : WakePending ? WakeText()
			: Main.GameUpdateCount < _snoozeUntil ? $"snooze(还有{(_snoozeUntil - Main.GameUpdateCount) / 60}秒)" : "";

		// 【模式类的结束不发 task_done】(11-24 实测:狩猎开 106 秒关掉,idle 里 last_task 还是 5 分钟前那次采集)。
		// 狩猎、守护这种开关式的事,以及寻路以外没进 TaskWatcher 表的,停下来时没有 task_done。闲下来 1 秒后看:
		// 这一段忙结束前后 2 秒内没收到 task_done/nav_done,就用最后占着的那件事补一条 last_task(outcome=ended)
		static uint _synthFor, _workEndTick;   // _workEndTick:最后一次看到真有任务在跑(死了/boss 不算)
		static void SynthLastTask()
		{
			if (_workEndTick == 0 || _synthFor == _workEndTick || _lastBusy.Count == 0) return;
			if (Main.GameUpdateCount - _workEndTick < 60) return;
			_synthFor = _workEndTick;
			if (_lastTask != null && _lastTask.Tick + 120 >= _workEndTick) return;
			string main = _lastBusy.Find(n => !n.StartsWith("task:") && !NavTypes.Contains(n.Split('.')[0]))
				?? _lastBusy.Find(n => n.StartsWith("task:")) ?? _lastBusy[0];
			string cls = main.StartsWith("task:") ? main.Substring(5) : main.Split('.')[0];
			string task = cls switch
			{
				"HuntMode" => "hunt", "Guard" => "guard", "RecedingNav" or "NavRunner" => "nav",
				_ => cls.ToLowerInvariant(),
			};
			_lastTask = new Rec { Task = task, Outcome = "ended", Reason = "结束时没有 task_done;最后占着的:" + string.Join(",", _lastBusy), Tick = _workEndTick };
		}

		static void Reset(string why)
		{
			_idleTicks = 0; _lastEmitAt = -1; _nth = 0;
			if (why != null) { _busyNow = new(); _blocked = why; }
		}

		// 死了/人工/boss/事件:不算"手上没活",也不叫醒去找事
		static string Blocked(Player p)
		{
			if (p.dead) return "dead";
			if (Manual.On) return "manual";
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active) continue;
				if (n.boss || (n.type >= 0 && n.type < NPCID.Sets.ShouldBeCountedAsBoss.Length && NPCID.Sets.ShouldBeCountedAsBoss[n.type])
					|| n.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail)
					return "boss:" + n.FullName;
			}
			if (Main.invasionType > 0) return "invasion";
			if (Main.pumpkinMoon) return "pumpkin_moon";
			if (Main.snowMoon) return "frost_moon";
			if (Terraria.GameContent.Events.DD2Event.Ongoing) return "old_ones_army";
			if (NPC.LunarApocalypseIsUp) return "lunar_pillars";
			return "";
		}

		static void Discover()
		{
			var list = new List<(string, Func<bool>, bool)>();
			Type[] types;
			try { types = typeof(IdleWatcher).Assembly.GetTypes(); }
			catch (ReflectionTypeLoadException e) { types = Array.FindAll(e.Types, t => t != null); }
			const BindingFlags F = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
			foreach (var t in types)
			{
				if (t.ContainsGenericParameters || t.FullName == null || Excluded.Contains(t.FullName)) continue;
				foreach (string name in new[] { "IsRunning", "IsActive", "Running" })
				{
					Func<bool> get = null;
					try
					{
						var pi = t.GetProperty(name, F);
						if (pi != null && pi.PropertyType == typeof(bool) && pi.GetIndexParameters().Length == 0 && pi.GetMethod != null)
							get = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), pi.GetMethod);
						else
						{
							var fi = t.GetField(name, F);
							if (fi != null && fi.FieldType == typeof(bool)) get = () => (bool)fi.GetValue(null);
						}
					}
					catch { get = null; }
					if (get == null) continue;
					string label = (t.DeclaringType != null ? t.DeclaringType.Name + "+" : "") + t.Name;
					list.Add((label + "." + name, get, NavTypes.Contains(t.Name)));
				}
			}
			// 叫 Active / On 的那几个(同名的还有很多是功能开关,不能一把扫)
			list.Add(("RecedingNav.Active", () => RecedingNav.Active, true));
			list.Add(("NurseRetreat.Active", () => NurseRetreat.Active, false));
			list.Add(("FightLoot.Active", () => FightLoot.Active, false));
			list.Add(("OxygenRescue.Active", () => OxygenRescue.Active, false));
			list.Add(("Oxygen.Active", () => Bot.Oxygen.Active, false));
			list.Add(("HuntMode.On", () => HuntMode.On, false));
			list.Add(("WofFight.On", () => WofFight.On, false));
			list.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
			_probes = list;
			DiagLog.Write($"[idle] 探针 {list.Count} 个:{string.Join(",", list.ConvertAll(x => x.Item1))}");
		}

		static List<string> Busy(Player p)
		{
			if (_probes == null) Discover();
			var busy = new List<string>();
			foreach (var (name, get, _) in _probes)
			{
				bool on;
				try { on = get(); } catch { on = false; }
				if (on) busy.Add(name);
			}
			// 只有 Outcome 的(收东西 receive 等):TaskWatcher 表里 running 的
			foreach (var t in TaskWatcher.Running()) busy.Add("task:" + t);
			long ctrl = Interlocked.Read(ref _agentCtrlMs);
			if (ctrl > 0 && EventBus.NowMs() - ctrl < AgentCtrlMs) busy.Add("agent_control");
			return busy;
		}

		// 看新来的 task_done / nav_done,记"上一件任务"
		static void ScanDone()
		{
			if (_seen < 0) { _seen = EventBus.Seq; return; }
			var list = EventBus.After(_seen, 200, DoneTypes, out long next);
			_seen = next;
			foreach (var e in list)
			{
				try
				{
					using var doc = JsonDocument.Parse(e.Json);
					var o = doc.RootElement;
					var r = new Rec { Tick = e.Tick };
					if (e.Type == "nav_done")
					{
						// 别的任务在跑时它的寻路结束不算一件事(采集、狩猎、存箱走路都会发)
						if (_lastBusyHadNonNav && _busyNow.Count > 0) continue;
						if (_busyNow.Exists(n => !NavTypes.Contains(n.Split('.')[0]))) continue;
						string res = Str(o, "result");
						bool done = o.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True;
						r.Task = "nav"; r.Outcome = done ? "done" : res == "stopped" ? "stopped" : "failed";
						string det = Str(o, "detail");
						r.Reason = done ? "" : (res + (det.Length > 0 ? ":" + det : ""));
						if (o.TryGetProperty("goal", out var g) && g.ValueKind == JsonValueKind.Array && g.GetArrayLength() == 2)
							r.Reason = (r.Reason.Length > 0 ? r.Reason + " " : "") + "目标(" + g[0].GetRawText() + "," + g[1].GetRawText() + ")";
					}
					else
					{
						r.Task = Str(o, "task"); r.Outcome = Str(o, "outcome"); r.Reason = Str(o, "reason");
					}
					if (Minor.Contains(r.Task)) _lastStep = r; else _lastTask = r;
				}
				catch { }
			}
		}

		static string Str(JsonElement o, string k) =>
			o.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()) : "";

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		static void AppendRec(StringBuilder sb, string key, Rec r)
		{
			sb.Append(",\"").Append(key).Append("\":");
			if (r == null) { sb.Append("null"); return; }
			string outcome = r.Outcome is "done" or "arrived" ? "done" : r.Outcome is "stopped" or "cancelled" ? "stopped" : r.Outcome == "ended" ? "ended" : "failed";
			sb.Append("{\"task\":\"").Append(Esc(r.Task)).Append("\",\"result\":\"").Append(outcome)
			  .Append("\",\"outcome\":\"").Append(Esc(r.Outcome)).Append("\",\"reason\":\"").Append(Esc(r.Reason))
			  .Append("\",\"ago_s\":").Append((Main.GameUpdateCount - r.Tick) / 60).Append('}');
		}

		static string Layer(Player p) => p.ZoneUnderworldHeight ? "hell" : p.ZoneRockLayerHeight ? "cavern"
			: p.ZoneDirtLayerHeight ? "underground" : p.ZoneSkyHeight ? "sky" : "surface";

		static List<string> Zones(Player p)
		{
			var z = new List<string>(4);
			void Add(bool on, string name) { if (on) z.Add(name); }
			Add(p.ZoneJungle, "jungle"); Add(p.ZoneDungeon, "dungeon"); Add(p.ZoneCorrupt, "corruption");
			Add(p.ZoneCrimson, "crimson"); Add(p.ZoneHallow, "hallow"); Add(p.ZoneSnow, "snow");
			Add(p.ZoneDesert, "desert"); Add(p.ZoneUndergroundDesert, "underground_desert"); Add(p.ZoneBeach, "ocean");
			Add(p.ZoneGlowshroom, "mushroom"); Add(p.ZoneMeteor, "meteor"); Add(p.ZoneGranite, "granite");
			Add(p.ZoneMarble, "marble"); Add(p.ZoneHive, "hive"); Add(p.ZoneLihzhardTemple, "temple");
			Add(p.ZoneShimmer, "shimmer"); Add(p.ZoneGraveyard, "graveyard");
			if (z.Count == 0) z.Add("forest");
			return z;
		}

		static int FreeSlots(Player p)
		{
			int free = 0;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				if (p.inventory[i] == null || p.inventory[i].IsAir) free++;
			return free;
		}

		static (int dist, bool near) Home(Player p)
		{
			int hx = p.SpawnX >= 0 ? p.SpawnX : Main.spawnTileX, hy = p.SpawnY >= 0 ? p.SpawnY : Main.spawnTileY;
			int dx = Math.Abs((int)(p.Center.X / 16f) - hx), dy = Math.Abs((int)(p.Bottom.Y / 16f) - hy);
			int d = Math.Max(dx, dy);
			return (d, d <= NearHomeCells);
		}

		static void AppendPlayer(StringBuilder sb, Player p)
		{
			var zones = Zones(p);
			var (hd, near) = Home(p);
			sb.Append(",\"pos\":[").Append((int)(p.Center.X / 16f)).Append(',').Append((int)((p.position.Y + p.height - 1) / 16f)).Append(']')
			  .Append(",\"layer\":\"").Append(Layer(p)).Append('"')
			  .Append(",\"biome\":\"").Append(zones[0]).Append('"')
			  .Append(",\"zones\":[").Append(string.Join(",", zones.ConvertAll(z => "\"" + z + "\""))).Append(']')
			  .Append(",\"free_slots\":").Append(FreeSlots(p))
			  .Append(",\"hp\":").Append(p.statLife).Append(",\"hp_pct\":").Append(p.statLifeMax2 > 0 ? p.statLife * 100 / p.statLifeMax2 : 0)
			  .Append(",\"mana\":").Append(p.statMana).Append(",\"mana_pct\":").Append(p.statManaMax2 > 0 ? p.statMana * 100 / p.statManaMax2 : 0)
			  .Append(",\"near_home\":").Append(near ? "true" : "false").Append(",\"home_dist\":").Append(hd)
			  .Append(",\"day\":").Append(Main.dayTime ? "true" : "false")
			  .Append(",\"blood_moon\":").Append(Main.bloodMoon ? "true" : "false");
		}

		static string EventJson(Player p)
		{
			var sb = new StringBuilder(512);
			sb.Append("{\"idle_s\":").Append(_idleTicks / 60).Append(",\"nth\":").Append(_nth);
			AppendRec(sb, "last_task", _lastTask);
			if (_lastStep != null && (_lastTask == null || _lastStep.Tick > _lastTask.Tick)) AppendRec(sb, "last_step", _lastStep);
			sb.Append(",\"last_busy\":[").Append(string.Join(",", _lastBusy.ConvertAll(n => "\"" + Esc(n) + "\""))).Append(']')
			  .Append(",\"busy_ended_s\":").Append(_busyEndTick == 0 ? -1 : (int)((Main.GameUpdateCount - _busyEndTick) / 60));
			AppendPlayer(sb, p);
			// 11-24 主播:"agent 能自己判断下一步干什么";"ai 想去干什么由 ai 自己决定,我们只是告诉她可以这么做";
			// 后来又定:"这样也可以防止过度被动调用" —— agent 自己主动查 /situation 为主,idle 只当保险、只推一次,
			// 事件里只带一行摘要(能做几件、下一个 boss),完整的让 agent 自己去查
			string brief;
			try { brief = Situation.Summary(p); } catch (Exception e) { brief = "(摘要出错:" + e.Message + ")"; }
			if (brief.Length > BriefMax) brief = brief.Substring(0, BriefMax) + "…";
			sb.Append(",\"next_in_s\":").Append(RepeatS > 0 ? RepeatS : -1)
			  .Append(",\"hint\":\"").Append(Esc("闲下来了。想看现在能做什么就发 /situation(鱼用 tb_situation),做哪件自己决定"
				  // 11-24 主播:"当血月来临时,我希望能够提醒 agent 血月可以钓鱼,来打怪获得更好装备"
				  + (Main.bloodMoon ? "。现在是血月,可以血月钓鱼" : "")
				  // 11-30 传奇档 bug 4:自动拾取关了一整晚没人发现
				  + (LootPickup.Enabled ? "" : "。注意:" + LootPickup.OffText())))
			  .Append("\",\"brief\":\"").Append(Esc(brief)).Append("\"}");
			return sb.ToString();
		}

		// ── /idle ──
		public static bool Handles(string path) => path is "/idle" or "/afk";

		// 给 AfkWatch(站着不动看门狗,11-26)用:同一套判忙/挡住/玩家现场
		public static List<string> BusyNow(Player p) => Busy(p);
		public static string BlockedNow(Player p) => Blocked(p);
		public static void AppendPlayerJson(StringBuilder sb, Player p) => AppendPlayer(sb, p);
		public static string LastStepText() => _lastStep == null ? "" : $"{_lastStep.Task}/{_lastStep.Outcome}";
		public static string PausedText() => PausedBy();

		public static (int, string) Dispatch(string path, string payload)
		{
			if (path == "/afk") return AfkWatch.Dispatch(payload);
			bool probes = false;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind == JsonValueKind.Object)
				{
					if (o.TryGetProperty("on", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) On = v.GetBoolean();
					if (o.TryGetProperty("after_s", out var a)) AfterS = Math.Clamp(Num(a), 5, 3600);
					if (o.TryGetProperty("repeat_s", out var r)) { int n = Num(r); RepeatS = n <= 0 ? 0 : Math.Clamp(n, 10, 3600); }
					probes = o.TryGetProperty("probes", out var pr) && pr.ValueKind == JsonValueKind.True;
					if (o.TryGetProperty("snooze_s", out var sz)) { int n = Math.Clamp(Num(sz), 0, 3600); _snoozeUntil = n == 0 ? 0 : Main.GameUpdateCount + (uint)(n * 60); }
					if (o.TryGetProperty("wake_at", out var wa) || o.TryGetProperty("wake_in_s", out _))
					{
						string at = wa.ValueKind == JsonValueKind.String ? wa.GetString() : "";
						int ins = o.TryGetProperty("wake_in_s", out var wi) ? Math.Clamp(Num(wi), 0, 7200) : 0;
						string why = o.TryGetProperty("why", out var wy) && wy.ValueKind == JsonValueKind.String ? wy.GetString() : "";
						string err = SetWake(at, ins, why);
						if (err.Length > 0) return (400, "{\"ok\":false,\"error\":\"" + err + "\",\"hint\":\"wake_at 认 dusk/dawn/noon/midnight/天黑/天亮 或 19:30\"}");
					}
					if (o.TryGetProperty("standby", out var sbv) && sbv.ValueKind is JsonValueKind.True or JsonValueKind.False)
						Standby = sbv.GetBoolean() ? "手动待命(/idle standby)" : "";
					if (o.TryGetProperty("streamer", out var stv) && stv.ValueKind == JsonValueKind.String && stv.GetString().Trim().Length > 0) Streamers.Add(stv.GetString().Trim());
					// 测试用:当成某人在游戏聊天里说了这句(单机没有别的玩家,测"待命"用)
					if (o.TryGetProperty("test_chat", out var tc) && tc.ValueKind == JsonValueKind.Object)
						OnChat(tc.TryGetProperty("from", out var tf) ? tf.GetString() : "", tc.TryGetProperty("text", out var tt) ? tt.GetString() : "");
				}
			}
			catch (JsonException) { return (400, "{\"ok\":false,\"error\":\"bad_json\"}"); }
			catch (FormatException) { return (400, "{\"ok\":false,\"error\":\"bad_params\"}"); }
			bool ok = HttpServerSystem.OnMain(() => Status(probes), out string body, timeoutMs: 2500);
			return ok ? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}

		static int Num(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetInt32() : int.Parse(e.GetString() ?? "");

		static string Status(bool probes)
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder(512);
			sb.Append("{\"ok\":true,\"on\":").Append(On ? "true" : "false")
			  .Append(",\"after_s\":").Append(AfterS).Append(",\"repeat_s\":").Append(RepeatS);
			if (Main.gameMenu || p == null || !p.active) return sb.Append(",\"error\":\"no_player\"}").ToString();
			if (_probes == null) Discover();
			var busy = Busy(p);
			string blocked = Blocked(p);
			string state = blocked.Length > 0 ? "blocked" : busy.Count > 0 ? "busy" : "idle";
			sb.Append(",\"state\":\"").Append(state).Append('"')
			  .Append(",\"blocked_by\":\"").Append(Esc(blocked)).Append('"')
			  .Append(",\"busy_by\":[").Append(string.Join(",", busy.ConvertAll(n => "\"" + Esc(n) + "\""))).Append(']')
			  .Append(",\"idle_s\":").Append(_idleTicks / 60)
			  .Append(",\"emitted_this_stretch\":").Append(_nth).Append(",\"emitted_total\":").Append(_totalEmits);
			int nextIn = !On || state != "idle" ? -1 : _nth == 0 ? Math.Max(0, AfterS - _idleTicks / 60)
				: RepeatS <= 0 ? -1 : Math.Max(0, RepeatS - (_idleTicks - _lastEmitAt) / 60);
			sb.Append(",\"next_emit_in_s\":").Append(nextIn);
			AppendRec(sb, "last_task", _lastTask);
			AppendRec(sb, "last_step", _lastStep);
			sb.Append(",\"last_busy\":[").Append(string.Join(",", _lastBusy.ConvertAll(n => "\"" + Esc(n) + "\""))).Append(']');
			AppendPlayer(sb, p);
			sb.Append(",\"paused_by\":\"").Append(Esc(PausedBy())).Append('"')
			  .Append(",\"streamers\":[").Append(string.Join(",", Streamers.Select(s => "\"" + Esc(s) + "\""))).Append(']');
			sb.Append(",\"probe_count\":").Append(_probes.Count);
			if (probes) sb.Append(",\"probes\":[").Append(string.Join(",", _probes.ConvertAll(x => "\"" + Esc(x.Name) + "\""))).Append(']');
			return sb.Append('}').ToString();
		}
	}
}
