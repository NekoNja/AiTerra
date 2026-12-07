using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using Microsoft.Xna.Framework;
using Terraria;
using Planner = AiTerra.JevariaCombat.DodgePlanner;

namespace AiTerra
{
	// 【战斗录像】(12-01 主播:"先做录像和页面";设计见 docs/COMBAT_LAB_ANALYSIS_1201.md 和 ChatGPT 的评审)。
	// 只记,不改任何控制。走位(Dodge)在打的每一帧写一行 jsonl,一场一个文件:
	//   AiTerraLogs/<世界>/fights/<日期_时间>_<boss>.jsonl.gz
	// 行的种类(k):
	//   meta  开头一行:版本、构建 MVID、世界/角色/难度、开关、候选名、场地框
	//   f     每帧一行:决策前看到的(玩家、焦点、附近敌怪和敌方弹幕) + 谁在开车 + 规划器结果 + 最终按键 + 这一帧挨的打
	//   end   结尾一行:结果、帧数、挨打次数
	// 时序:Dodge.Tick(SetControls 里)先 Stage 决策前的局面和决定,OnHurt 记这一帧挨的打,PostUpdate 时 Flush 带上最终按键和移动后的位置。
	// 原版更新顺序是先玩家再 NPC、弹幕,所以 SetControls 时看到的怪和弹幕 = 上一帧末尾的,和规划器看到的一致。
	// 写文件在后台线程(gzip),主线程只拼字符串。/fight_rec 开关:off | boss(默认,只录真 boss 战) | all
	public static class FightRecorder
	{
		public enum RecMode { Off, Boss, All }
		public static RecMode Mode = RecMode.Boss;
		public const int Format = 1;
		const int MaxNpcs = 24, MaxProjs = 48;
		const float RangePx = 100 * 16f;
		const int KeepFiles = 60;

		// ── 当前这一场 ──
		static bool _on;
		static string _path = "";
		static uint _start;
		static int _frames, _hits, _hpLost, _hpRaw;
		public static string LastPath = "";

		// ── 这一帧(Stage → Flush) ──
		static bool _staged;
		static uint _tick;
		static readonly StringBuilder _sb = new(8192);
		static readonly StringBuilder _hitSb = new(256);
		static string _drive = "";
		static string _rule = "";
		static float _ruleW;
		static int _focus = -1;

		// ── 胜负:图鉴击杀数涨了才算打死(同 BossOutcome 的硬证据;单机 RegisterKill 在 boss 消失之前) ──
		static int _bossType = -1, _kills0, _bossLife = -1, _bossLifeMax = -1;
		static int KillCount(int type)
		{
			try { return type > 0 && Terraria.ID.ContentSamples.NpcsByNetId.TryGetValue(type, out var s) ? Main.BestiaryTracker.Kills.GetKillCount(s) : 0; }
			catch { return 0; }
		}

		// ── 后台写 ──
		static readonly BlockingCollection<string> _q = new(new ConcurrentQueue<string>(), 20000);
		static Thread _thread;
		static readonly object _fileLock = new();
		static StreamWriter _w;
		static int _dropped;

		static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

		// ── 开打 / 收手(Dodge.FightStart / FightEnd) ──
		public static void Begin(Player p, NPC focus, bool isBoss, Planner pl)
		{
			End("新开一场");
			if (Mode == RecMode.Off || Mode == RecMode.Boss && !isBoss) return;
			try
			{
				string dir = Path.Combine(LogRoot.Dir ?? "", "fights");
				if (string.IsNullOrEmpty(LogRoot.Dir)) return;
				Directory.CreateDirectory(dir);
				Prune(dir);
				string name = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Safe(focus.TypeName)}";
				_path = Path.Combine(dir, name + ".jsonl.gz");
				for (int n = 2; File.Exists(_path); n++) _path = Path.Combine(dir, $"{name}_{n}.jsonl.gz");
				EnsureThread();
				_q.Add("\u0001" + _path);   // 换文件
				_on = true;
				_start = Main.GameUpdateCount;
				_frames = _hits = _hpLost = _hpRaw = 0;
				_staged = false;
				_bossType = focus.type; _kills0 = KillCount(focus.type); _bossLife = focus.life; _bossLifeMax = focus.lifeMax;
				LastPath = _path;
				_q.Add(Meta(p, focus, isBoss, pl));
				DiagLog.Write($"[fightrec] 开录 {_path}");
			}
			catch (Exception e) { _on = false; DiagLog.Write($"[fightrec] 开录失败: {e.Message}"); }
		}

		public static void End(string result)
		{
			if (!_on) return;
			_on = false;
			_staged = false;
			var sb = new StringBuilder(256);
			sb.Append("{\"k\":\"end\",\"t\":").Append(Main.GameUpdateCount).Append(",\"result\":").Append(Q(result))
				.Append(",\"ticks\":").Append(Main.GameUpdateCount - _start).Append(",\"frames\":").Append(_frames)
				.Append(",\"hits\":").Append(_hits).Append(",\"hp_lost\":").Append(_hpLost).Append(",\"hp_raw\":").Append(_hpRaw)
				.Append(",\"dropped\":").Append(_dropped)
				.Append(",\"killed\":").Append(KillCount(_bossType) > _kills0 ? "true" : "false")
				.Append(",\"boss_life\":[").Append(_bossLife).Append(',').Append(_bossLifeMax).Append("]}");
			_q.TryAdd(sb.ToString());
			_q.TryAdd("\u0002");   // 关文件
			DiagLog.Write($"[fightrec] 收录 {result} {_frames}帧 受击{_hits} → {_path}");
		}

		public static bool Recording => _on;

		// ── Dodge.Tick 里:这一帧谁在开车 ──
		public static void Drive(string who) { if (_on) _drive = who; }
		public static void Focus(NPC boss) { if (_on) _focus = boss?.whoAmI ?? -1; }
		public static void Rule(string why, float weight) { if (_on) { _rule = why ?? ""; _ruleW = weight; } }

		// 每帧开头清掉上一帧的决定(Dodge.Tick 一进来就调)
		public static void TickBegin()
		{
			if (!_on) return;
			if (_staged && _tick != Main.GameUpdateCount) _staged = false;   // 上一帧没 Flush(人死了/暂停),丢掉
			_drive = "none"; _rule = ""; _ruleW = 0f; _focus = -1;
			_planSb.Clear();
			// 挨打不在这里清:弹幕打人发生在玩家 PostUpdate 之后(原版先更新玩家再更新弹幕),这种挨打记进下一帧那行,每条带自己的 t
		}

		// ── 规划器的结果(DrivePlanned 末尾) ──
		static readonly StringBuilder _planSb = new(2048);
		public static void Plan(Planner pl, Player p, int rawPick, int pick, double us, string why, string status, string reason)
		{
			if (!_on) return;
			var sb = _planSb;
			sb.Clear();
			int n = Planner.Candidates.Length;
			pl.Count(out int safe, out int feasible);
			sb.Append(",\"pl\":{\"pick\":").Append(pick).Append(",\"raw\":").Append(rawPick)
				.Append(",\"why\":").Append(Q(why))
				.Append(",\"safe\":").Append(safe).Append(",\"feas\":").Append(feasible)
				.Append(",\"us\":").Append(((int)us).ToString(Inv));
			// 每个候选一个字符:x = 不可执行,0~3 = 安全档(0 安全)
			sb.Append(",\"tier\":\"");
			for (int i = 0; i < n; i++)
				sb.Append(pl.Rejected[i] != JevariaCombat.PlanReject.None ? 'x' : (char)('0' + Math.Clamp(pl.Tier[i], 0, 9)));
			sb.Append('"');
			// 被划掉的原因(只写被划掉的):候选号:原因
			sb.Append(",\"rej\":{");
			bool first = true;
			for (int i = 0; i < n; i++)
			{
				if (pl.Rejected[i] == JevariaCombat.PlanReject.None) continue;
				if (!first) sb.Append(','); first = false;
				sb.Append('"').Append(i).Append("\":\"").Append(pl.Rejected[i]).Append('"');
			}
			sb.Append('}');
			// 首危(第几帧开始危险,> Horizon = 不危险)
			sb.Append(",\"fd\":[");
			for (int i = 0; i < n; i++) { if (i > 0) sb.Append(','); sb.Append(F1(Math.Min(pl.FirstDanger[i], Planner.Horizon + 1))); }
			sb.Append(']');
			sb.Append(",\"u\":[");
			for (int i = 0; i < n; i++) { if (i > 0) sb.Append(','); float u = pl.Utility[i]; sb.Append(float.IsFinite(u) ? F1(u) : "null"); }
			sb.Append(']');
			// 每个候选 30 帧末端,相对人中心,格
			Vector2 c = p.Center;
			sb.Append(",\"end\":[");
			for (int i = 0; i < n; i++)
			{
				if (i > 0) sb.Append(',');
				if (pl.Rejected[i] != JevariaCombat.PlanReject.None) { sb.Append("null"); continue; }
				Vector2 e = (pl.PathAt(i, Planner.Horizon) - c) / 16f;
				sb.Append('[').Append(F1(e.X)).Append(',').Append(F1(e.Y)).Append(']');
			}
			sb.Append(']');
			// 选中那条的路径,每 5 帧一个点
			sb.Append(",\"path\":[");
			for (int t = 0; t <= Planner.Horizon; t += 5)
			{
				if (t > 0) sb.Append(',');
				Vector2 e = (pl.PathAt(pick, t) - c) / 16f;
				sb.Append('[').Append(F1(e.X)).Append(',').Append(F1(e.Y)).Append(']');
			}
			sb.Append(']');
			if (pl.Tier[pick] > 0 || safe == 0) sb.Append(",\"danger\":").Append(Q(pl.DescribeDanger(pick)));
			sb.Append(",\"exec\":").Append(Q(status)).Append(",\"reason\":").Append(Q(reason));
			sb.Append(",\"phase\":\"").Append(pl.Tracker.Phase).Append('"');
			sb.Append('}');
		}

		// ── 决策前的局面(Dodge.Tick 选好焦点、还没动的时候) ──
		public static void Stage(Player p)
		{
			if (!_on) return;
			_staged = true;
			_tick = Main.GameUpdateCount;
			var sb = _sb;
			sb.Clear();
			sb.Append("{\"k\":\"f\",\"t\":").Append(_tick);
			Vector2 c = p.Center;
			sb.Append(",\"p\":[").Append(F1(c.X)).Append(',').Append(F1(c.Y)).Append(',').Append(F2(p.velocity.X)).Append(',').Append(F2(p.velocity.Y))
				.Append(',').Append(p.statLife).Append(',').Append(p.statLifeMax2)
				.Append(',').Append(p.immune ? p.immuneTime : 0).Append(',').Append((int)p.wingTime)
				.Append(',').Append(p.grapCount).Append(',').Append(p.velocity.Y == 0f ? 1 : 0)
				.Append(',').Append(p.mount.Active ? p.mount.Type : -1).Append(',').Append(p.dashDelay).Append(']');
			// 附近的敌怪(含 boss 部件):类型、序号、中心、速度、宽高、血、ai0、ai1、是否 boss
			sb.Append(",\"n\":[");
			int cnt = 0;
			for (int i = 0; i < Main.maxNPCs && cnt < MaxNpcs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || n.lifeMax <= 5) continue;
				if (n.type == _bossType) { _bossLife = n.life; _bossLifeMax = n.lifeMax; }
				if (Vector2.DistanceSquared(n.Center, c) > RangePx * RangePx && i != _focus) continue;
				if (cnt++ > 0) sb.Append(',');
				sb.Append('[').Append(n.type).Append(',').Append(i).Append(',').Append(F1(n.Center.X)).Append(',').Append(F1(n.Center.Y))
					.Append(',').Append(F2(n.velocity.X)).Append(',').Append(F2(n.velocity.Y)).Append(',').Append(n.width).Append(',').Append(n.height)
					.Append(',').Append(n.life).Append(',').Append(F1(n.ai[0])).Append(',').Append(F1(n.ai[1])).Append(',').Append(n.boss ? 1 : 0).Append(']');
			}
			sb.Append(']');
			// 敌方弹幕:类型、identity、owner、中心、速度、宽高、ai0(联机里 whoAmI 各端不同,认同一发用 identity+owner)
			sb.Append(",\"pr\":[");
			cnt = 0;
			for (int i = 0; i < Main.maxProjectiles && cnt < MaxProjs; i++)
			{
				var pr = Main.projectile[i];
				if (!ZenithThreats.Threat(pr)) continue;
				if (Vector2.DistanceSquared(pr.Center, c) > RangePx * RangePx) continue;
				if (cnt++ > 0) sb.Append(',');
				sb.Append('[').Append(pr.type).Append(',').Append(pr.identity).Append(',').Append(pr.owner).Append(',').Append(F1(pr.Center.X)).Append(',').Append(F1(pr.Center.Y))
					.Append(',').Append(F2(pr.velocity.X)).Append(',').Append(F2(pr.velocity.Y)).Append(',').Append(pr.width).Append(',').Append(pr.height)
					.Append(',').Append(F1(pr.ai[0])).Append(']');
			}
			sb.Append(']');
		}

		// ── 这一帧挨的打(OnPlayerHurt) ──
		public static void Hit(int real, int raw, string kind, string who, int srcNpc, int srcProjType)
		{
			if (!_on) return;
			_hits++; _hpLost += real; _hpRaw += raw;
			if (_hitSb.Length > 0) _hitSb.Append(',');
			_hitSb.Append("{\"t\":").Append(Main.GameUpdateCount).Append(",\"dmg\":").Append(real).Append(",\"raw\":").Append(raw).Append(",\"kind\":").Append(Q(kind))
				.Append(",\"who\":").Append(Q(who)).Append(",\"npc\":").Append(srcNpc).Append(",\"proj\":").Append(srcProjType).Append('}');
		}

		// ── PostUpdate:带上最终按键和移动后的位置,写出去 ──
		public static void Flush(Player p)
		{
			if (!_on) return;
			if (!_staged || _tick != Main.GameUpdateCount)
			{
				// 这一帧走位没跑到 Stage(让给寻路/打肉山/人工):局面照样记,谁在开车写 skip
				Stage(p);
				_drive = "skip"; _rule = ""; _ruleW = 0f; _focus = -1;
				_planSb.Clear();
			}
			_staged = false;
			var sb = _sb;
			sb.Append(",\"drv\":").Append(Q(_drive)).Append(",\"foc\":").Append(_focus);
			if (_rule.Length > 0) sb.Append(",\"rule\":").Append(Q(_rule)).Append(",\"rw\":").Append(F2(_ruleW));
			sb.Append(_planSb);
			// 最终按键(SetControls 后所有模块改完的):左右上下 跳 钩 坐骑 用 + 鼠标相对人(格)
			sb.Append(",\"key\":\"")
				.Append(p.controlLeft ? 'L' : '-').Append(p.controlRight ? 'R' : '-').Append(p.controlUp ? 'U' : '-').Append(p.controlDown ? 'D' : '-')
				.Append(p.controlJump ? 'J' : '-').Append(p.controlHook ? 'H' : '-').Append(p.controlMount ? 'M' : '-').Append(p.controlUseItem ? 'A' : '-').Append('"');
			Vector2 m = (Main.MouseWorld - p.Center) / 16f;
			sb.Append(",\"aim\":[").Append(F1(m.X)).Append(',').Append(F1(m.Y)).Append(']');
			sb.Append(",\"own\":").Append(Q(AxisLock.Held(Ax.Move)));
			// 移动后的位置(下一帧的 p 也能算出来,这里留着给单帧核对执行)
			sb.Append(",\"p1\":[").Append(F1(p.Center.X)).Append(',').Append(F1(p.Center.Y)).Append(',').Append(p.statLife).Append(']');
			if (_hitSb.Length > 0) sb.Append(",\"hit\":[").Append(_hitSb).Append(']');
			sb.Append('}');
			_hitSb.Clear();
			_frames++;
			if (!_q.TryAdd(sb.ToString())) _dropped++;
		}

		// ── 开头那行 ──
		static string Meta(Player p, NPC focus, bool isBoss, Planner pl)
		{
			var sb = new StringBuilder(2048);
			var asm = typeof(FightRecorder).Assembly;
			sb.Append("{\"k\":\"meta\",\"fmt\":").Append(Format)
				.Append(",\"t\":").Append(Main.GameUpdateCount)
				.Append(",\"wall\":").Append(Q(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")))
				.Append(",\"mvid\":").Append(Q(asm.ManifestModule.ModuleVersionId.ToString()))
				.Append(",\"ver\":").Append(Q(ModContentVersion()))
				.Append(",\"world\":").Append(Q(Main.worldName)).Append(",\"player\":").Append(Q(p.name))
				.Append(",\"mode\":").Append(Main.GameMode).Append(",\"ftw\":").Append(Main.getGoodWorld ? 1 : 0).Append(",\"zenith\":").Append(Main.zenithWorld ? 1 : 0)
				.Append(",\"net\":").Append(Main.netMode)
				.Append(",\"boss\":").Append(isBoss ? 1 : 0).Append(",\"focus\":[").Append(focus.type).Append(',').Append(Q(focus.TypeName)).Append(']')
				.Append(",\"horizon\":").Append(Planner.Horizon);
			sb.Append(",\"flags\":{\"planner\":").Append(Dodge.UsePlanner ? 1 : 0)
				.Append(",\"tactic\":").Append(Q(Tactic.TacticBrain.Mode.ToString()))
				.Append(",\"hook_nav\":").Append(Planner.HookModelNav ? 1 : 0)
				.Append(",\"eye_model\":").Append(Planner.EyeModel ? 1 : 0).Append(",\"king_model\":").Append(Planner.KingModel ? 1 : 0)
				.Append(",\"legend_margin\":").Append(Planner.LegendMargin ? 1 : 0)
				.Append(",\"floor_guard\":").Append(Planner.FloorGuard ? 1 : 0).Append(",\"king_tele_guess\":").Append(Planner.KingTeleGuess ? 1 : 0)
				.Append(",\"eye_kite\":").Append(Dodge.EyeKite ? 1 : 0).Append(",\"king_kite\":").Append(Dodge.KingKite ? 1 : 0)
				.Append(",\"boss_adds\":").Append(Combat.BossAddsFirst ? 1 : 0).Append(",\"scythe_wall\":").Append(Combat.ScytheThroughWall ? 1 : 0).Append(",\"auto_site\":").Append(Dodge.AutoSite ? 1 : 0).Append(",\"box_zone\":").Append(Planner.BoxZone ? 1 : 0).Append(",\"pit_return\":").Append(Dodge.PitReturnOn ? 1 : 0).Append(",\"bee_model\":").Append(Planner.BeeModel ? 1 : 0)
				.Append(",\"test_god\":").Append(EmpressTestGod.AnyBoss ? 1 : 0).Append('}');
			sb.Append(",\"cand\":[");
			for (int i = 0; i < Planner.Candidates.Length; i++) { if (i > 0) sb.Append(','); sb.Append(Q(Dodge.CandidateName(i))); }
			sb.Append(']');
			if (pl.ArenaBox && pl.ArenaRight > pl.ArenaLeft)
				sb.Append(",\"arena\":[").Append(F1(pl.ArenaLeft)).Append(',').Append(F1(pl.ArenaRight)).Append(',').Append(F1(pl.ArenaTopY)).Append(',').Append(F1(pl.ArenaFloorY)).Append(']');
			// 装备:翅膀、钩爪、坐骑栏、手上
			sb.Append(",\"gear\":{\"wings\":").Append(p.wingTimeMax).Append(",\"hook\":").Append(p.miscEquips[4]?.type ?? 0)
				.Append(",\"mount\":").Append(p.miscEquips[3]?.type ?? 0).Append(",\"held\":").Append(Q(p.HeldItem?.Name ?? "")).Append('}');
			sb.Append('}');
			return sb.ToString();
		}

		static string ModContentVersion()
		{
			try { return Terraria.ModLoader.ModContent.GetInstance<global::AiTerra.AiTerra>()?.Version?.ToString() ?? ""; } catch { return ""; }
		}

		// ── 后台线程 ──
		static void EnsureThread()
		{
			if (_thread != null && _thread.IsAlive) return;
			_thread = new Thread(Pump) { IsBackground = true, Name = "AiTerra.FightRecorder" };
			_thread.Start();
		}

		static void Pump()
		{
			int since = 0;
			foreach (var line in _q.GetConsumingEnumerable())
			{
				try
				{
					lock (_fileLock)
					{
						if (line.Length > 0 && line[0] == '\u0001') { CloseFile(); OpenFile(line.Substring(1)); continue; }
						if (line == "\u0002") { CloseFile(); continue; }
						if (_w == null) continue;
						_w.Write(line); _w.Write('\n');
						// 每 60 行刷一次:游戏崩了也只丢最后一秒
						if (++since >= 60) { since = 0; _w.Flush(); }
					}
				}
				catch { }
			}
		}

		static void OpenFile(string path)
		{
			var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
			_w = new StreamWriter(new GZipStream(fs, CompressionLevel.Fastest), new UTF8Encoding(false), 1 << 16);
		}

		static void CloseFile()
		{
			if (_w == null) return;
			try { _w.Flush(); _w.Dispose(); } catch { }
			_w = null;
		}

		// 卸载模组时把手上的文件收好
		public static void Unload()
		{
			End("卸载");
			try { _q.CompleteAdding(); _thread?.Join(2000); } catch { }
			lock (_fileLock) CloseFile();
		}

		// 只留最近 KeepFiles 个
		static void Prune(string dir)
		{
			try
			{
				var files = new DirectoryInfo(dir).GetFiles("*.jsonl.gz");
				if (files.Length < KeepFiles) return;
				Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
				for (int i = 0; i <= files.Length - KeepFiles; i++) files[i].Delete();
			}
			catch { }
		}

		public static string[] Recent(int max = 20)
		{
			try
			{
				string dir = Path.Combine(LogRoot.Dir ?? "", "fights");
				if (!Directory.Exists(dir)) return Array.Empty<string>();
				var files = new DirectoryInfo(dir).GetFiles("*.jsonl.gz");
				Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
				var r = new string[Math.Min(max, files.Length)];
				for (int i = 0; i < r.Length; i++) r[i] = files[i].FullName;
				return r;
			}
			catch { return Array.Empty<string>(); }
		}

		// ── 小工具 ──
		static string F1(float v) => float.IsFinite(v) ? MathF.Round(v, 1).ToString(Inv) : "0";
		static string F2(float v) => float.IsFinite(v) ? MathF.Round(v, 2).ToString(Inv) : "0";
		static string Safe(string s)
		{
			var sb = new StringBuilder();
			foreach (char ch in s ?? "") sb.Append(Path.GetInvalidFileNameChars().AsSpan().IndexOf(ch) >= 0 || ch == ' ' ? '_' : ch);
			return sb.Length > 0 ? sb.ToString() : "fight";
		}
		static string Q(string s)
		{
			if (s == null) return "\"\"";
			var sb = new StringBuilder(s.Length + 2);
			sb.Append('"');
			foreach (char ch in s)
			{
				switch (ch)
				{
					case '"': sb.Append("\\\""); break;
					case '\\': sb.Append("\\\\"); break;
					case '\n': sb.Append("\\n"); break;
					case '\r': break;
					case '\t': sb.Append("\\t"); break;
					default: if (ch < 0x20) sb.Append(' '); else sb.Append(ch); break;
				}
			}
			sb.Append('"');
			return sb.ToString();
		}
	}
}
