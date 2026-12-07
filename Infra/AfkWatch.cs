using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【站着不动看门狗 afk】(11-26 主播:"经常在基地附近挂机,很多时候会 afk,使用不了天国物品时会挂机")。
	// idle 事件(IdleWatcher)管不到的三种站桩,这里每秒看一次,各推一条要紧事件 afk(一段只推一次,挪窝/状态变了重新计),
	// 同时写 [afk] 日志和 AiTerraLogs/<场次>/afk.jsonl,事后能查:
	//   no_task        人原地(MoveCells 格内)站了 AfterS 秒,身上没有任务在跑。idle 事件只推一次,agent 没理就一直站着;
	//                  agent 反复 /use_item 失败时 IdleWatcher 还按 agent_control 算忙,连那一次都没有 —— 这里不把 agent_control 当活。
	//   task_stuck     有任务在跑(不是钓鱼/睡觉/站桩刷怪/守塔这类本来就站着的),人却 BusyAfterS 秒没挪窝:任务多半卡在某个等待里。
	//   dd2_unattended 撒旦军团在打,自己没在守(Dd2Defense 没跑) Dd2AfterS 秒:IdleWatcher 在撒旦期间一律不推 idle,
	//                  /dd2_start 失败(背包满买不了、座子不见了)以后人就一直站着,第四天克/鱼都这样过。
	// 不推:死了、人工(/halt)、主播说「待命」、在打怪(有目标)、开着箱子/商店。/afk {} 看状态,/afk {"on":false} 关,
	// {"after_s":N,"busy_after_s":N,"dd2_after_s":N} 调阈值(不存档)
	public class AfkWatch : ModSystem
	{
		public static bool On = true;
		public static int AfterS = 90;
		public static int BusyAfterS = 240;
		public static int Dd2AfterS = 10;
		public static int HuntAfterS = 120;
		public static int BlindAfterS = 15;
		static int _blindTicks;
		static bool _firedBlind;
		const int MoveCells = 3;
		const int CheckTicks = 60;

		// 本来就站着干的活:占着这些时不算"任务卡住"
		static readonly HashSet<string> Stationary = new()
		{
			"Fishing", "FishFarm", "AnglerAuto", "AnglerRun", "Farm", "Guard", "SleepJob", "Dd2Defense", "WofFight", "OpenBags", "ReforgeJob",
			"SellJob", "PetBank", "VoidBag", "Stash", "HomeStash", "ChestPurge", "PylonBuy", "ActExecutor", "SkillExecutor", "TempleMode",
		};

		static Point _anchor = new(-1, -1);
		static int _stillTicks, _dd2Ticks;
		static bool _firedIdle, _firedBusy, _firedDd2;
		static uint _lastCheck;
		static int _total;
		static string _last = "";
		static string _busyKey = "";

		public override void OnModLoad() => EventBus.Urgent.Add("afk");
		public override void OnWorldLoad() => ResetAll();
		public override void OnWorldUnload() => ResetAll();
		static void ResetAll() { _anchor = new(-1, -1); _stillTicks = _dd2Ticks = 0; _firedIdle = _firedBusy = _firedDd2 = false; _busyKey = ""; }

		public override void PostUpdateEverything()
		{
			if (Main.dedServ || !AgentNetwork.CanAutomate || !On) return;
			uint now = Main.GameUpdateCount;
			if (now - _lastCheck < CheckTicks && _lastCheck != 0) return;
			int dt = _lastCheck == 0 ? CheckTicks : (int)Math.Min(now - _lastCheck, 120u);
			_lastCheck = now;
			try { Step(dt); } catch (Exception e) { DiagLog.Write("[afk] " + e.Message); }
		}

		static bool Fighting(Player p)
		{
			int t = Combat.Target;
			return t >= 0 && t < Main.maxNPCs && Main.npc[t].active && Main.npc[t].life > 0 && Combat.CellsTo(p, Main.npc[t]) <= 60;
		}

		static void Step(int dt)
		{
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active || p.dead || Manual.On || IdleWatcher.Standby.Length > 0 || p.chest != -1 || Main.npcShop > 0)
			{ _stillTicks = 0; _dd2Ticks = 0; _anchor = new(-1, -1); return; }

			// ── 撒旦军团在打、自己没在守 ──
			if (DD2Event.Ongoing && Dd2.CrystalNpc != null && !Dd2Defense.IsRunning)
			{
				_dd2Ticks += dt;
				if (!_firedDd2 && _dd2Ticks >= Dd2AfterS * 60) { _firedDd2 = true; Fire(p, "dd2_unattended", _dd2Ticks / 60, IdleWatcher.BusyNow(p)); }
			}
			else { _dd2Ticks = 0; _firedDd2 = false; }

			// ── 守着撒旦、场上有怪,战斗却一直没有目标(看不见)──(11-26 副本实测:人困在座子底下的洞里 50 秒"no visible enemies",水晶 9000 → 碎)
			if (Dd2Defense.IsRunning && DD2Event.Ongoing && Dd2.CrystalNpc != null && Dd2.FoeCount() > 0 && Combat.Target < 0)
			{
				_blindTicks += dt;
				if (!_firedBlind && _blindTicks >= BlindAfterS * 60) { _firedBlind = true; Fire(p, "dd2_blind", _blindTicks / 60, IdleWatcher.BusyNow(p)); }
			}
			else { _blindTicks = 0; _firedBlind = false; }

			// ── 原地不动 ──
			var at = new Point((int)(p.Center.X / 16f), (int)(p.Bottom.Y / 16f));
			if (_anchor.X < 0 || Math.Abs(at.X - _anchor.X) > MoveCells || Math.Abs(at.Y - _anchor.Y) > MoveCells)
			{ _anchor = at; _stillTicks = 0; _firedIdle = _firedBusy = false; return; }
			if (Fighting(p)) { _stillTicks = 0; return; }
			_stillTicks += dt;

			var busy = IdleWatcher.BusyNow(p).Where(n => n != "agent_control").ToList();
			string key = string.Join(",", busy);
			if (key != _busyKey) { _busyKey = key; _firedBusy = false; if (busy.Count == 0) _firedIdle = false; }
			if (busy.Count == 0)
			{
				if (!_firedIdle && _stillTicks >= AfterS * 60) { _firedIdle = true; Fire(p, "no_task", _stillTicks / 60, busy); }
				return;
			}
			if (busy.Any(n => Stationary.Contains(n.Split('.')[0].Split('+')[0]) || n.StartsWith("task:dd2"))) return;
			// 只剩狩猎开着(寻路的探针跟着它一开一关):狩猎空转比别的任务更常见(11-26 鱼 23:36~00:18 狩猎开着,96 次 bad_start 只打到 1 只怪,
			// HuntMode.On 一直算忙,idle 50 分钟没推),阈值短一些
			bool huntOnly = busy.Contains("HuntMode.On") && busy.All(n => n == "HuntMode.On" || n.StartsWith("NavRunner") || n.StartsWith("RecedingNav"));
			// 定点狩猎在中心点软边界里等刷怪是正常的(11-26 hunt-anchor 会话:HuntMode.AnchorHolding),不报;回程中卡住照报
			if (huntOnly && HuntMode.AnchorHolding) return;
			int limit = huntOnly ? System.Math.Min(BusyAfterS, HuntAfterS) : BusyAfterS;
			if (!_firedBusy && _stillTicks >= limit * 60) { _firedBusy = true; Fire(p, huntOnly ? "hunt_stuck" : "task_stuck", _stillTicks / 60, busy); }
		}

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		static string Hint(string kind, List<string> busy)
		{
			string lastTask = IdleWatcher.LastTaskText();
			switch (kind)
			{
				case "dd2_unattended":
					return "撒旦军团在打,你没在守:"
						+ (Dd2Defense.Outcome is "failed" or "stopped" ? $"上一次 /dd2_start {Dd2Defense.Outcome}({Trim(Dd2Defense.Reason, 80)})。" : "")
						+ "发 /dd2_start(鱼用 tb_dd2 start)会直接接上去守,不用再买座子/水晶";
				case "dd2_blind":
				{
					var c = Dd2.CrystalNpc;
					return $"在守撒旦,场上有 {Dd2.FoeCount()} 只怪,可战斗 {BlindAfterS} 秒以上一只都看不见/打不到(水晶 {(c != null ? c.life + "/" + c.lifeMax : "-")})。"
						+ "多半人困在洞里或站位被墙挡住:看 /dd2_status 的 me 和 combat_last;挪不出来就先 /dd2_stop,走出来再 /dd2_start 接上";
				}
				case "hunt_stuck":
					return "狩猎开着,人却原地没挪窝、也没在打怪(附近没怪,或者寻路去不了:看 /hunt_status 和 hunt_navfail)。换个地方狩猎,或者关掉狩猎做别的";
				case "task_stuck":
					return $"有任务在跑({string.Join(",", busy.Take(4))}),人却 原地没挪窝,多半卡在某个等待里。查它的 _status 看卡在哪,不行就 _stop 它换别的事";
				default:
					return "原地站着、手上没有任务"
						+ (lastTask.Length > 0 ? $"(上一件:{lastTask})" : "")
						+ "。上一件失败了就按原因换做法;想看现在能做什么发 /situation(鱼用 tb_situation),做哪件自己决定";
			}
		}

		static string Trim(string s, int n) => string.IsNullOrEmpty(s) ? "" : s.Length > n ? s.Substring(0, n) + "…" : s;

		static void Fire(Player p, string kind, int stillS, List<string> busy)
		{
			_total++;
			var sb = new StringBuilder(512);
			sb.Append("{\"kind\":\"").Append(kind).Append("\",\"still_s\":").Append(stillS)
			  .Append(",\"busy\":[").Append(string.Join(",", busy.Select(n => "\"" + Esc(n) + "\""))).Append(']')
			  .Append(",\"blocked\":\"").Append(Esc(IdleWatcher.BlockedNow(p))).Append('"')
			  .Append(",\"last_task\":\"").Append(Esc(IdleWatcher.LastTaskText())).Append('"')
			  .Append(",\"last_step\":\"").Append(Esc(IdleWatcher.LastStepText())).Append('"')
			  .Append(",\"held\":\"").Append(Esc(p.HeldItem?.Name ?? "")).Append('"')
			  .Append(",\"cursor\":\"").Append(Esc(CursorItem.Holding ? Main.mouseItem.Name : "")).Append('"')
			  .Append(",\"dd2\":{\"ongoing\":").Append(DD2Event.Ongoing ? "true" : "false")
			  .Append(",\"running\":").Append(Dd2Defense.IsRunning ? "true" : "false")
			  .Append(",\"outcome\":\"").Append(Esc(Dd2Defense.Outcome)).Append("\",\"reason\":\"").Append(Esc(Trim(Dd2Defense.Reason, 160))).Append("\"}");
			IdleWatcher.AppendPlayerJson(sb, p);
			sb.Append(",\"hint\":\"").Append(Esc(Hint(kind, busy))).Append("\",\"n\":").Append(_total).Append('}');
			string json = sb.ToString();
			EventBus.Emit("afk", json);
			_last = json;
			DiagLog.Write($"[afk] {kind} 原地{stillS}秒 ({(int)(p.Center.X / 16f)},{(int)(p.Bottom.Y / 16f)}) 忙:{(busy.Count == 0 ? "无" : string.Join(",", busy))} 上一件:{IdleWatcher.LastTaskText()} 撒旦:{(DD2Event.Ongoing ? "在打" : "没打")}/{Dd2Defense.Outcome}");
			string dir = LogRoot.Dir;
			if (!string.IsNullOrEmpty(dir))
			{
				string line = "{\"tick\":" + Main.GameUpdateCount + ",\"time\":\"" + DateTime.Now.ToString("HH:mm:ss") + "\"," + json.Substring(1) + "\n";
				System.Threading.Tasks.Task.Run(() => { try { File.AppendAllText(Path.Combine(dir, "afk.jsonl"), line); } catch { } });
			}
		}

		public static (int, string) Dispatch(string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind == JsonValueKind.Object)
				{
					if (o.TryGetProperty("on", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) On = v.GetBoolean();
					if (o.TryGetProperty("after_s", out var a) && a.TryGetInt32(out int an)) AfterS = Math.Clamp(an, 10, 3600);
					if (o.TryGetProperty("busy_after_s", out var b) && b.TryGetInt32(out int bn)) BusyAfterS = Math.Clamp(bn, 10, 7200);
					if (o.TryGetProperty("dd2_after_s", out var d) && d.TryGetInt32(out int dn)) Dd2AfterS = Math.Clamp(dn, 3, 600);
				}
			}
			catch (JsonException) { return (400, "{\"ok\":false,\"error\":\"bad_json\"}"); }
			bool ok = HttpServerSystem.OnMain(() => Status(), out string body, timeoutMs: 2500);
			return ok ? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}

		static string Status()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder(256);
			sb.Append("{\"ok\":true,\"on\":").Append(On ? "true" : "false").Append(",\"after_s\":").Append(AfterS)
			  .Append(",\"busy_after_s\":").Append(BusyAfterS).Append(",\"dd2_after_s\":").Append(Dd2AfterS)
			  .Append(",\"still_s\":").Append(_stillTicks / 60).Append(",\"dd2_unattended_s\":").Append(_dd2Ticks / 60)
			  .Append(",\"anchor\":[").Append(_anchor.X).Append(',').Append(_anchor.Y).Append(']')
			  .Append(",\"fired\":{\"no_task\":").Append(_firedIdle ? "true" : "false").Append(",\"task_stuck\":").Append(_firedBusy ? "true" : "false")
			  .Append(",\"dd2_unattended\":").Append(_firedDd2 ? "true" : "false").Append('}')
			  .Append(",\"emitted_total\":").Append(_total);
			if (p != null && p.active && !Main.gameMenu)
				sb.Append(",\"busy\":[").Append(string.Join(",", IdleWatcher.BusyNow(p).Select(n => "\"" + Esc(n) + "\""))).Append(']')
				  .Append(",\"fighting\":").Append(Fighting(p) ? "true" : "false");
			if (_last.Length > 0) sb.Append(",\"last\":").Append(_last);
			return sb.Append('}').ToString();
		}
	}
}
