using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【睡觉等时间】(11-24 主播:"睡觉加速,这个好,当前服务器设定为只要有一人睡觉即可加速。有更好的体验")。
	// POST /sleep {"until":"dusk"|"dawn"|"19:30"(不写:白天睡到天黑、夜里睡到天亮), "max_s":600(现实秒上限), "x","y"(指定床,可选)}
	//   找最近的床(重生点那张、身边 ±200×±120 格里的) → 走过去 → 躺下 → 到点自己起来;挨打、来 boss、队友残血就起来。结束发 task_done(task=sleep)。
	//   GET /sleep_status:阶段、床、现在几点、还剩多久、【现在的时间倍率 Main.dayRate】、睡着没有;POST /sleep_stop 起床。
	//   POST /sleep {"find":true} 只列附近的床。
	// 原版(tML 1.4.4.9 Main.UpdateTimeRate_Inner):所有在线玩家都完全睡着(躺下 120 帧)时间 ×5;
	// 「更好的体验」1.8.2 ModifyTimeRate:全员睡着 || (BedOnlyOne && 有人睡着) 时再 ×BedTimeRate/5 ——
	// 服务器 BedOnlyOne=true、BedTimeRate 没设(默认 5):按源码一人睡是 ×1(不加速),全员都睡 ×5。status 里的 rate 就是实测值。
	// 11-24 联机三人副本实测(开播流程会话):1/3、2/3 睡 ×1.00,3/3 都睡 ×4.98 —— 和源码一致;主播在服里时全员要连主播也躺下
	// 躺着时整条自动控制链让出来(StateSnapshotPlayer.SetControlsCore 调 HoldStill):走位/开火/插火把一按键人就下床了
	public static class SleepJob
	{
		enum Ph { Idle, Walk, Lie, Sleep, Done }
		static Ph _ph = Ph.Idle;
		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Lie or Ph.Sleep;

		static Point _bed = new(-1, -1);
		static int _until = -1, _prevRem = int.MaxValue, _hp, _walks, _lieTries, _backJumps;
		static uint _t0, _phaseT, _maxTicks, _asleepTicks;
		static double _maxRate, _rateSum; static int _rateN;
		const int BedRx = 200, BedRy = 120;

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		// ── 找床 ──
		public static List<(Point at, int dist, bool spawn)> FindBeds(Player p, int max = 5)
		{
			var list = new List<(Point, int, bool)>();
			var seen = new HashSet<Point>();
			int px = (int)(p.Center.X / 16), py = (int)(p.Center.Y / 16);
			void Scan(int x0, int y0, int x1, int y1, bool spawn)
			{
				x0 = Math.Max(5, x0); y0 = Math.Max(5, y0); x1 = Math.Min(Main.maxTilesX - 6, x1); y1 = Math.Min(Main.maxTilesY - 6, y1);
				for (int x = x0; x <= x1; x++)
					for (int y = y0; y <= y1; y++)
					{
						var t = Main.tile[x, y];
						if (!t.HasTile || t.TileType != TileID.Beds) continue;
						// 床 4×2:换成左下那一格当这张床的代号
						int ox = x - t.TileFrameX % 72 / 18, oy = y - t.TileFrameY % 36 / 18 + 1;
						var key = new Point(ox, oy);
						if (!seen.Add(key)) continue;
						int d = Math.Max(Math.Abs(ox + 1 - px), Math.Abs(oy - py));
						list.Add((new Point(ox + 1, oy), d, spawn));
					}
			}
			if (p.SpawnX >= 0 && p.SpawnY >= 0) Scan(p.SpawnX - 4, p.SpawnY - 4, p.SpawnX + 4, p.SpawnY + 2, true);
			Scan(px - BedRx, py - BedRy, px + BedRx, py + BedRy, false);
			list.Sort((a, b) => a.Item2.CompareTo(b.Item2));
			return list.Count > max ? list.GetRange(0, max) : list;
		}

		// ── 时间倍率(给简报估"睡觉能缩到多久") ──
		public static (double one, double all, string note) Rates()
		{
			// 11-24 起 AiTerra 自己定倍率(SleepRate):有人睡着就 ×Rate,几个人睡都一样
			if (SleepRate.Rate > 1)
				return (SleepRate.Rate, SleepRate.Rate, $"有人睡着就 ×{SleepRate.Rate}(几个人睡都一样;boss/入侵/事件在场、有人手上拿着 boss 召唤物时这个不生效(AI 也会起床),但原版在线的人全睡着照样 ×5;/sleep {{\"rate\":N}} 改,0 关)");
			bool onlyOne = ImproveBags.Loaded && ImproveBags.Cfg("BedOnlyOne") is bool b && b;
			int rate = ImproveBags.Loaded && ImproveBags.Cfg("BedTimeRate") is int r ? r : 5;
			double all = 5.0 * (ImproveBags.Loaded ? rate / 5.0 : 1.0);
			double one = Main.netMode != NetmodeID.MultiplayerClient ? all : onlyOne ? rate / 5.0 : 1.0;
			string note = Main.netMode != NetmodeID.MultiplayerClient ? "单机:睡着就是 ×" + all
				: $"联机:在线 {Online()} 人全员都睡 ×{all}" + (onlyOne ? $";没全睡(有人睡) ×{one}(更好的体验 BedOnlyOne,BedTimeRate={rate})" : ";没全睡不加速");
			return (one, all, note);
		}

		public static int Online() { int n = 0; for (int i = 0; i < Main.maxPlayers; i++) if (Main.player[i] != null && Main.player[i].active) n++; return n; }

		// ── 开始 ──
		public static string Start(Player p, string until, int maxS, int bx, int by, out string why, bool next = false)
		{
			why = "";
			if (IsRunning) Stop("换一趟");
			int target = string.IsNullOrWhiteSpace(until) ? (Main.dayTime ? GameClock.Dusk : GameClock.Dawn) : GameClock.Parse(until);
			if (target < 0) { why = "bad_until(认 dusk/dawn/noon/midnight/天黑/天亮 或 19:30)"; return null; }
			// 【已经过点了不睡到明天】(12-05 克 #15:/sleep {"until":"dusk"} 发出去时已经 19:44(鱼先睡、时间被加速过了黄昏),
			// 目标 19:30 算成"还差 23 小时 46 分",一直睡到 23:33 被叫停,鱼那边睡到 1:47,白丢半个夜晚——本来一入夜就要召机械 boss)。
			// 天黑后要睡到 dusk、白天要睡到 dawn,或者点名的时刻 4 小时内刚过:不睡,回 already_past。真要睡到明天的这个点加 "next":true
			if (!next && !string.IsNullOrWhiteSpace(until))
			{
				int left = GameClock.TicksUntil(target), ago = GameClock.Day - left;
				bool past = target == GameClock.Dusk && !Main.dayTime || target == GameClock.Dawn && Main.dayTime || left > 0 && ago <= 4 * 3600;
				if (past)
				{
					why = $"already_past:现在 {GameClock.Fmt(GameClock.Now())},{(target == GameClock.Dusk ? "已经天黑了" : target == GameClock.Dawn ? "已经天亮了" : "已经过了 " + GameClock.Fmt(target))}"
						+ $"({ago / 60} 游戏分钟前),不用睡;真要睡到明天的 {GameClock.Fmt(target)} 加 \"next\":true";
					DiagLog.Write("[sleep] 不睡:" + why);
					return null;
				}
			}
			Point bed;
			if (bx > 0 && by > 0) bed = new Point(bx, by);
			else
			{
				var beds = FindBeds(p, 1);
				if (beds.Count == 0) { why = $"附近 ±{BedRx}×±{BedRy} 格和重生点都没有床"; return null; }
				bed = beds[0].at;
			}
			_bed = bed; _until = target; _prevRem = int.MaxValue; _walks = 0; _lieTries = 0; _backJumps = 0;
			_t0 = Main.GameUpdateCount; _phaseT = _t0; _maxTicks = (uint)(Math.Clamp(maxS <= 0 ? 900 : maxS, 10, 3600) * 60);
			_asleepTicks = 0; _maxRate = 0; _rateSum = 0; _rateN = 0;
			_dangerAtStart = NPC.AnyDanger();
			Outcome = "running"; Reason = "";
			_ph = Ph.Walk;
			DiagLog.Write($"[sleep] 开始 床({bed.X},{bed.Y}) 睡到 {GameClock.Fmt(target)} 现在 {GameClock.Fmt(GameClock.Now())}");
			return $"去床({bed.X},{bed.Y})睡到 {GameClock.Fmt(target)}";
		}

		// 开睡时就已经在的入侵/事件(force 睡的):不因为它叫醒;睡下以后才开始的照样叫醒
		static bool _dangerAtStart;

		static bool WakeReason(out string why)
		{
			why = "";
			if (SleepRate.BossAlive(out string boss)) { why = "boss 来了:" + boss + "(起床,别让时间加速)"; return true; }
			if (!_dangerAtStart && NPC.AnyDanger()) { why = "入侵/事件开始了(起床,别让时间加速)"; return true; }
			if (SleepRate.SummonerNear(out string who, Main.myPlayer)) { why = who + ",可能要召 boss/事件(起床,时间不加速)"; return true; }
			return false;
		}

		// /sleep 发出前:有 boss 在场一律不睡;有入侵/事件、有人拿着召唤物也不睡({"force":true} 才睡,boss 在场 force 也不睡)
		public static string Refuse(bool force, out string code)
		{
			code = "";
			if (SleepRate.BossAlive(out string boss))
			{ code = "boss_active"; return $"{boss} 在场,不睡:睡觉会加速时间,夜间 boss 天亮就跑了。打完再睡"; }
			if (force) return "";
			if (NPC.AnyDanger())
			{ code = "event_active"; return "入侵/事件/月总倒计时进行中,不睡(要硬睡加 \"force\":true;这时 AiTerra 的一人睡加速也不生效)"; }
			if (SleepRate.SummonerNear(out string who, Main.myPlayer))
			{ code = "summon_in_hand"; return who + ",多半要召 boss/事件,不睡(睡觉会加速时间,夜间 boss 打不完就天亮)。等他召完/收起来,或加 \"force\":true"; }
			return "";
		}

		public static void Stop(string why)
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p != null && p.sleeping.isSleeping) p.sleeping.StopSleeping(p);
			if (_ph == Ph.Walk) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string why)
		{
			_ph = Ph.Done; Outcome = outcome; Reason = why + RateText();
			DiagLog.Write($"[sleep] 结束 {outcome} {Reason}");
		}

		static string RateText() => _rateN == 0 ? "" : $";实测时间倍率 平均×{_rateSum / _rateN:0.#} 最高×{_maxRate:0.#},睡着 {_asleepTicks / 60} 秒";

		static bool NearBed(Player p) => Math.Abs(p.Center.X / 16f - (_bed.X + 0.5f)) <= 3 && Math.Abs(p.Bottom.Y / 16f - (_bed.Y + 1)) <= 3;

		// 每帧(SleepSystem.PostUpdateEverything)
		public static void Tick(Player p)
		{
			if (!IsRunning || p == null || !p.active) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			uint now = Main.GameUpdateCount;
			if (now - _t0 > _maxTicks) { if (p.sleeping.isSleeping) p.sleeping.StopSleeping(p); Finish("done", "到了时间上限 max_s"); return; }
			// 12-02 bug 9:boss 来了、睡下以后才开始的入侵/事件、有人拿着召唤物准备召 boss → 起床(走去床的路上也停)。
			// 每 10 帧看一次(扫 200 个 npc + 255 个人)
			if (now % 10 == 0 && WakeReason(out string wake))
			{
				if (p.sleeping.isSleeping) p.sleeping.StopSleeping(p);
				if (_ph == Ph.Walk) RecedingNav.Stop();
				Finish("stopped", wake);
				EventBus.Emit("sleep_woken", "{\"reason\":\"" + Esc(wake) + "\",\"clock\":\"" + GameClock.Fmt(GameClock.Now()) + "\"}");
				return;
			}
			switch (_ph)
			{
				case Ph.Walk:
					if (NearBed(p)) { RecedingNav.Stop(); _ph = Ph.Lie; _phaseT = now; return; }
					if (!RecedingNav.Active)
					{
						if (++_walks > 3) { Finish("failed", $"走不到床({_bed.X},{_bed.Y}):{RecedingNav.LastStop}"); return; }
						RecedingNav.Start(_bed.X, _bed.Y, RecedingNav.Mode.Near);
					}
					return;
				case Ph.Lie:
					if (p.sleeping.isSleeping) { _ph = Ph.Sleep; _phaseT = now; _hp = p.statLife; DiagLog.Write("[sleep] 躺下了"); return; }
					if ((now - _phaseT) % 30 != 0) return;
					if (++_lieTries > 6) { Finish("failed", "躺不上床(床被占了、站的位置不对,或者骑着坐骑)"); return; }
					if (p.mount.Active) p.mount.Dismount(p);
					p.sleeping.StartSleeping(p, _bed.X, _bed.Y);
					return;
				case Ph.Sleep:
					if (!p.sleeping.isSleeping) { Finish("stopped", "下床了(被按键/挥东西/床没了)"); return; }
					if (p.statLife < _hp) { p.sleeping.StopSleeping(p); Finish("stopped", $"挨打了({_hp}→{p.statLife})"); return; }
					_hp = Math.Max(_hp, p.statLife);
					for (int i = 0; i < Main.maxPlayers; i++)
					{
						var m = Main.player[i];
						if (i == p.whoAmI || m == null || !m.active || m.dead) continue;
						if (m.statLife * 100 < m.statLifeMax2 * 30) { p.sleeping.StopSleeping(p); Finish("stopped", $"队友 {m.name} 残血({m.statLife}/{m.statLifeMax2})"); return; }
					}
					if (p.sleeping.FullyFallenAsleep)
					{
						_asleepTicks++;
						double r = Main.dayRate;
						_rateSum += r; _rateN++; _maxRate = Math.Max(_maxRate, r);
					}
					int rem = GameClock.TicksUntil(_until);
					// 【别把服务器往回校时间当成过点】(11-27 联机第五天 克:南瓜月前睡到天黑,每次一两秒就报"到点了",连发五六次才到 21:37)。
					// 联机客户端自己按倍率走 Main.time,服务器的 WorldData 一来就把时间校回去;×25 倍率下差 24 帧就是 600 tick,
					// 旧判断"rem 比上一帧大 600 = 已经跨过目标"把往回校当成了过点。现在只认真跨过:上一帧还差不到 6 小时、这一帧变成还差 18 小时以上
					bool passed = _prevRem != int.MaxValue && _prevRem < GameClock.Day / 4 && rem > GameClock.Day * 3 / 4;
					if (!passed && _prevRem != int.MaxValue && rem > _prevRem + 600 && ++_backJumps <= 3)
						DiagLog.Write($"[sleep] 时间被往回校了 {(rem - _prevRem) / 60} 游戏分钟(联机服务器同步),不算到点;现在 {GameClock.Fmt(GameClock.Now())}");
					bool reached = rem <= 2 * Math.Max(1.0, Main.dayRate) + 1 || passed;
					_prevRem = rem;
					if (reached) { p.sleeping.StopSleeping(p); Finish("done", $"到点了 {GameClock.Fmt(GameClock.Now())}"); }
					return;
			}
		}

		// 自动控制链(StateSnapshotPlayer.SetControlsCore)开头调:躺着时整条链让出来,按键全松
		public static bool HoldStill(Player p)
		{
			if (_ph is not (Ph.Lie or Ph.Sleep)) return false;
			p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlJump = false;
			p.controlUseItem = p.controlUseTile = p.controlHook = p.controlMount = false;
			return true;
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var (one, all, note) = Rates();
			var sb = new StringBuilder("{\"ok\":true");
			sb.Append(",\"phase\":\"").Append(_ph.ToString().ToLowerInvariant()).Append('"')
			  .Append(",\"outcome\":\"").Append(Esc(Outcome)).Append("\",\"reason\":\"").Append(Esc(Reason)).Append('"')
			  .Append(",\"bed\":[").Append(_bed.X).Append(',').Append(_bed.Y).Append(']')
			  .Append(",\"until\":\"").Append(_until >= 0 ? GameClock.Fmt(_until) : "").Append('"')
			  .Append(",\"clock\":\"").Append(GameClock.Fmt(GameClock.Now())).Append('"')
			  .Append(",\"game_min_left\":").Append(_until >= 0 ? GameClock.TicksUntil(_until) / 60 : -1)
			  .Append(",\"rate_now\":").Append(Main.dayRate.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
			  .Append(",\"asleep\":").Append(p != null && p.sleeping.FullyFallenAsleep ? "true" : "false")
			  .Append(",\"in_bed\":").Append(p != null && p.sleeping.isSleeping ? "true" : "false")
			  .Append(",\"asleep_s\":").Append(_asleepTicks / 60)
			  .Append(",\"rate_avg\":").Append((_rateN == 0 ? 0 : _rateSum / _rateN).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
			  .Append(",\"rate_max\":").Append(_maxRate.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
			  .Append(",\"expect\":\"").Append(Esc(note)).Append('"');
			SleepRate.AnyAsleep(out int asleepN, out int online);
			sb.Append(",\"sleep_rate\":").Append(SleepRate.Rate).Append(",\"asleep_players\":").Append(asleepN).Append(",\"online\":").Append(online)
			  .Append(",\"blocked\":\"").Append(SleepRate.Blocked(out string bw) ? Esc(bw) : "").Append('"');
			return sb.Append('}').ToString();
		}

		// ── HTTP ──
		public static bool Handles(string path) => path is "/sleep" or "/sleep_status" or "/sleep_stop";

		public static (int, string) Dispatch(string path, string payload)
		{
			string body;
			if (path == "/sleep_status") return HttpServerSystem.OnMain(StatusJson, out body, timeoutMs: 2500) ? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
			if (path == "/sleep_stop")
				return HttpServerSystem.OnMain(() => { bool was = IsRunning; Stop("外部叫停"); return "{\"ok\":true,\"was_running\":" + (was ? "true" : "false") + "}"; }, out body, timeoutMs: 2500)
					? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
			string until = ""; int maxS = 0, x = 0, y = 0, rate = -1; bool find = false, force = false, next = false;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind == JsonValueKind.Object)
				{
					if (o.TryGetProperty("until", out var u)) until = u.ValueKind == JsonValueKind.String ? u.GetString() : u.GetRawText();
					if (o.TryGetProperty("max_s", out var m) && m.ValueKind == JsonValueKind.Number) maxS = m.GetInt32();
					if (o.TryGetProperty("x", out var xv) && xv.ValueKind == JsonValueKind.Number) x = xv.GetInt32();
					if (o.TryGetProperty("y", out var yv) && yv.ValueKind == JsonValueKind.Number) y = yv.GetInt32();
					find = o.TryGetProperty("find", out var f) && f.ValueKind == JsonValueKind.True;
					force = o.TryGetProperty("force", out var fo) && fo.ValueKind == JsonValueKind.True;
					next = o.TryGetProperty("next", out var nx) && nx.ValueKind == JsonValueKind.True;   // 12-05:过点了也睡到明天这个点
					if (o.TryGetProperty("rate", out var rv) && rv.ValueKind == JsonValueKind.Number) rate = rv.GetInt32();
				}
			}
			catch (JsonException) { return (400, "{\"ok\":false,\"error\":\"bad_json\"}"); }
			bool ok = HttpServerSystem.OnMain(() =>
			{
				var p = Main.LocalPlayer;
				if (Main.gameMenu || p == null || !p.active) return "{\"ok\":false,\"error\":\"no_player\"}";
				// 只改倍率,不去睡
				if (rate >= 0) return "{\"ok\":true,\"rate\":" + Math.Clamp(rate, 0, 100) + ",\"msg\":\"" + Esc(SleepRate.Set(rate)) + "\"}";
				if (find)
				{
					var beds = FindBeds(p, 8);
					var (one, all, note) = Rates();
					var sb = new StringBuilder("{\"ok\":true,\"beds\":[");
					for (int i = 0; i < beds.Count; i++)
						sb.Append(i > 0 ? "," : "").Append("{\"x\":").Append(beds[i].at.X).Append(",\"y\":").Append(beds[i].at.Y).Append(",\"dist\":").Append(beds[i].dist).Append(",\"spawn\":").Append(beds[i].spawn ? "true" : "false").Append('}');
					return sb.Append("],\"expect\":\"").Append(Esc(note)).Append("\"}").ToString();
				}
				// 12-02 bug 9:boss 在场 / 入侵事件 / 有人拿着召唤物时不睡
				string no = Refuse(force, out string noCode);
				if (no.Length > 0) return "{\"ok\":false,\"error\":\"" + noCode + "\",\"reason\":\"" + Esc(no) + "\"}";
				string msg = Start(p, until, maxS, x, y, out string why, next);
				// 11-28 G5:事件期间开睡也回 blocked 的说明(模组加速不生效、原版全员睡照样 ×5),别以为白睡
				string blockedNote = SleepRate.Blocked(out string bwhy) ? ",\"blocked\":\"" + Esc(bwhy) + "\"" : "";
				return msg == null ? "{\"ok\":false,\"error\":\"" + Esc(why) + "\"}"
					: "{\"ok\":true,\"msg\":\"" + Esc(msg) + "\",\"expect\":\"" + Esc(Rates().note) + "\"" + blockedNote + ",\"note\":\"进度 /sleep_status;结束发 task_done(task=sleep);/sleep_stop 起床\"}";
			}, out body, timeoutMs: 3000);
			return ok ? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}
	}

	public class SleepSystem : ModSystem
	{
		public override void PostUpdateEverything()
		{
			if (Main.dedServ || !AgentNetwork.CanAutomate) return;
			try { SleepJob.Tick(Main.LocalPlayer); } catch (Exception e) { DiagLog.Write("[sleep] " + e.Message); }
		}
		public override void OnWorldUnload() { if (SleepJob.IsRunning) SleepJob.Stop("退出世界"); }
	}
}

namespace AiTerra
{
	// 【有人睡就固定倍率】(11-24 主播:"感觉还是 25 倍好,一个人睡觉直接加速 25 倍";"能不能设置 N 人睡和 1 人睡一样倍率")。
	// 「更好的体验」的 BedTimeRate=X 是"一人睡 X/5、全员睡 X"(开播流程会话 11-24 三人联机实测 X=10:1/3 ×1.99、3/3 ×9.93),做不到几个人睡都一样。
	// 这里在 ModifyTimeRate(服务器、客户端都跑)里:只要有任一在线玩家完全睡着(躺下 120 帧),就把三个倍率【直接赋值】成 Rate × 旅途模式时间倍率(平时 1)。
	// 赋值不乘:和 ImproveGame 的 ModifyTimeRate 谁先谁后都一样(它在 BedTimeRate 默认 5 时只 ×1)。
	// 不加速:NPC.AnyDanger(boss、入侵、南瓜月霜月、撒旦军队、月总倒计时)、旅途冻结时间、原版快进(日晷)中。
	// 血月/日食不拦:原版靠"睡不着"拦它们,ImproveGame NoSleepRestrictions(默认开)把那条关了,这里跟着它。
	// Rate 由服务器说了算:存在 {SavePath}/AiTerra_sleep_rate.txt,每 10 秒广播给客户端;客户端 /sleep {"rate":N} 发给服务器改。0/1 = 关(回到原版/ImproveGame)
	public class SleepRate : ModSystem
	{
		public const byte Pk = 216;
		public const int Default = 25;
		public static int Rate = Default;
		static string FilePath => System.IO.Path.Combine(Main.SavePath, "AiTerra_sleep_rate.txt");

		public static bool AnyAsleep(out int asleep, out int online)
		{
			asleep = 0; online = 0;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl == null || !pl.active) continue;
				online++;
				if (pl.sleeping.FullyFallenAsleep) asleep++;
			}
			return asleep > 0;
		}

		// 【12-02 bug 9:睡觉 25 倍速让夜间 boss 秒天亮跑掉】克躺着 ×25 等天黑,主播那边拿着可疑眼球准备召克眼,
		// boss 还没出来之前时间照样 ×25 往前走(boss 在场才拦),等克眼出来已经快天亮,两秒就跑了。
		// 现在:有人(没躺床上的)手上拿着 boss/事件召唤物(原版 ItemID.Sets.SortingPriorityBossSpawns 那张表,
		// 可疑眼球、蠕虫诱饵、机械魔眼、哥布林战旗、南瓜勋章……)也当"要打 boss 了",不加速。
		// 服务器和客户端都跑(时间以服务器为准,服务器知道每个人的选中格和背包),所以两边判的是同一件事
		// skip:不看这个人(/sleep 发出前不看自己手上拿的)
		public static bool SummonerNear(out string who, int skip = -1)
		{
			who = "";
			var set = ItemID.Sets.SortingPriorityBossSpawns;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (i == skip || pl == null || !pl.active || pl.dead || pl.sleeping.isSleeping) continue;
				var it = pl.HeldItem;
				if (it == null || it.IsAir || it.type <= 0 || it.type >= set.Length || set[it.type] < 0) continue;
				who = $"{pl.name} 手上拿着{it.Name}";
				return true;
			}
			return false;
		}

		// 每帧用的快速版:不只信 Main.CurrentFrameFlags.AnyActiveBossNPC(那个标记只在原版 ignoreErrors 分支里算),自己再扫一遍 npc.boss
		static bool AnyBossNpc()
		{
			for (int i = 0; i < Main.maxNPCs; i++) if (Main.npc[i].active && Main.npc[i].boss) return true;
			return false;
		}

		// 有活着的 boss(npc.boss)
		public static bool BossAlive(out string name)
		{
			name = "";
			// 12-03 实测:世吞的节不是 npc.boss(只在 ShouldBeCountedAsBoss 里),砸珠刷出世吞时 /sleep 报成 event_active
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n.active && (n.boss || n.type >= 0 && n.type < NPCID.Sets.ShouldBeCountedAsBoss.Length && NPCID.Sets.ShouldBeCountedAsBoss[n.type]))
				{ name = n.FullName; return true; }
			}
			return false;
		}

		public static bool Blocked(out string why)
		{
			why = "";
			if (SummonerNear(out string who))
			{
				why = $"{who},可能要召 boss/事件:AiTerra 的一人睡 ×{Rate} 先不生效,免得夜里 boss 还没打完就天亮";
				return true;
			}
			// 11-28 G5(第 17 条:日耀柱在场时克 /sleep 看到 blocked,以为睡了也没用;三人都躺下后 9:03→13:32 约 50 秒)。
			// 拦的只是 AiTerra 自己的"一人睡就 ×Rate";原版 Main.UpdateTimeRate 只看"在线的人是不是全睡着",不管 boss/事件,全员睡照样 ×5
			if (NPC.AnyDanger(quickBossNPCCheck: true))
			{
				why = $"boss/入侵/事件在场:AiTerra 的一人睡 ×{Rate} 不生效;原版全员睡着照样 ×5(在线 {SleepJob.Online()} 人都要躺下,主播也算)";
				return true;
			}
			return false;
		}

		public override void ModifyTimeRate(ref double timeRate, ref double tileUpdateRate, ref double eventUpdateRate)
		{
			if (Rate <= 1 || Main.gameMenu || Main.IsFastForwardingTime()) return;
			var cpm = Terraria.GameContent.Creative.CreativePowerManager.Instance;
			if (cpm.GetPower<Terraria.GameContent.Creative.CreativePowers.FreezeTime>().Enabled) return;
			if (!AnyAsleep(out _, out _) || NPC.AnyDanger(quickBossNPCCheck: true) || AnyBossNpc() || SummonerNear(out _)) return;   // 和 Blocked 同一条件(每帧跑)
			int baseRate = Math.Max(1, cpm.GetPower<Terraria.GameContent.Creative.CreativePowers.ModifyTimeRate>().TargetTimeRate);
			double r = Rate * baseRate;
			timeRate = r; tileUpdateRate = r; eventUpdateRate = r;
		}

		public override void OnWorldLoad()
		{
			if (Main.netMode == NetmodeID.MultiplayerClient) return;   // 客户端等服务器广播
			try { if (System.IO.File.Exists(FilePath) && int.TryParse(System.IO.File.ReadAllText(FilePath).Trim(), out int r)) Rate = Math.Clamp(r, 0, 100); }
			catch { }
		}

		public override void PostUpdateWorld()
		{
			if (Main.netMode == NetmodeID.Server && Main.GameUpdateCount % 600 == 0) Send(-1, Rate);
		}

		// 客户端 → 服务器:改倍率;服务器 → 客户端:现在的倍率
		public static void Send(int to, int rate)
		{
			if (Main.netMode == NetmodeID.SinglePlayer) return;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write((short)rate);
			pk.Send(to);
		}

		public static string Set(int rate)
		{
			rate = Math.Clamp(rate, 0, 100);
			Rate = rate;
			if (Main.netMode == NetmodeID.MultiplayerClient) Send(-1, rate);
			else Save();
			DiagLog.Write($"[sleep] 睡觉倍率设成 {rate}");
			return rate <= 1 ? "关了(回到原版/更好的体验的睡觉加速)" : $"有人睡着就 ×{rate}";
		}

		static void Save() { try { System.IO.File.WriteAllText(FilePath, Rate.ToString()); } catch { } }

		public static void Receive(System.IO.BinaryReader r, int sender)
		{
			int rate = r.ReadInt16();
			if (Main.netMode == NetmodeID.Server)
			{
				Rate = Math.Clamp(rate, 0, 100);
				Save();
				Send(-1, Rate);
				Console.WriteLine($"[AiTerra] 睡觉倍率改成 {Rate}(玩家 {sender})");
			}
			else Rate = rate;
		}
	}
}
