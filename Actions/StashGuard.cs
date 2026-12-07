using System.Collections.Generic;

namespace AiTerra
{
	// 【存箱/取箱期间锁住别的导航类请求】(11-30 传奇档 bug 3,鱼:背包只剩 3 格时发 tb_stash / home_stash,
	// 中途 agent 又发 /loot_go、/nav、/tp_mate,回家的寻路被顶掉,报「stopped(回家的寻路被换成去 (3619,785) 了)」
	// 「failed(回不了家:走了 2 回没到家:stopped)」,后面捡的东西直接掉在地上)。
	// 现在 Stash(存/取箱)或 HomeStash(回家存)在跑时,HTTP 来的导航类请求(NavPaths)一律回 409 stash_running,
	// 说清楚在跑什么、怎么办;真要打断就带 "force":true(照旧执行,存箱那边被顶掉时报是哪个接口顶的)。
	// 只拦 HTTP 入口(HttpServerSystem.Dispatch 开头调 Check):/halt 急停、/stash_stop、/home_stash_stop、/nav_stop 不拦;
	// 战斗走位、躲弹幕、氧气保护、岩浆护栏这些是游戏里自己调寻路/动作,不走 HTTP,也不受影响。
	// 在 HTTP 线程上跑:只读几个静态量,不改游戏状态
	public static class StashGuard
	{
		// 会把人带走的导航类接口。/hunt、建造这类大任务不在里面(它们是"换一件事做",agent 该先停存箱)
		static readonly HashSet<string> NavPaths = new()
		{
			"/nav_recede", "/nav2/go",   // /nav、/nav_start、/nav_unlimited 12-04 随旧导航删了
			"/loot_go", "/tp_mate", "/teleport", "/pylon_go", "/recall",
		};

		// 最近一次放行的导航类请求(force 打断、或者存箱没在跑时来的):存箱被顶掉时报"是谁顶的"
		static volatile string _lastPath = "";
		static long _lastAtMs;

		static long NowMs() => System.Environment.TickCount64;

		// 存箱在跑、这个请求是导航类、没带 force:回 409。否则 null(照常往下分发)
		public static (int Status, string Body)? Check(string path, string payload)
		{
			if (path == null || !NavPaths.Contains(path)) return null;
			bool home = HomeStash.IsRunning, stash = Stash.IsRunning;
			if (!home && !stash)
			{
				Note(path, false);
				return null;
			}
			if (Force(payload))
			{
				Note(path, true);
				return null;
			}
			// 【boss 在场时 /tp_mate 先停存箱再传】(12-05 克 #16:复活后自动存箱期间 /tp_mate 回 409,要先 /home_stash_stop)。
			// 传回队友身边打 boss 比存箱要紧:停掉存箱/取箱(停在主线程做),放行这次传送,回包里 tp_mate 自己说结果
			if (path == "/tp_mate" && HttpServerSystem.OnMain(() => { if (HomeStash.LiveBoss() == null) return false; if (HomeStash.IsRunning) HomeStash.Stop("boss 在场,/tp_mate 回去打"); if (Stash.IsRunning) Stash.Stop("boss 在场,/tp_mate 回去打"); return true; }, out bool bossStop, 2000) && bossStop)
			{
				Note(path, true);
				DiagLog.Write("[stashguard] boss 在场:/tp_mate 停掉存箱放行");
				return null;
			}
			string what = home ? "home_stash(回家存箱)" : Stash.IsTaking ? "stash_take(取箱)" : "stash(存箱)";
			string stop = home ? "/home_stash_stop" : "/stash_stop";
			// 12-02 鱼12:stash 跑了 2 分钟没完、tp_mate 被拒,回包只说在跑 —— 带上已运行秒数和阶段,看得出是卡住还是快完了
			string phase = home ? HomeStash.PhaseName + (Stash.IsRunning ? "/" + Stash.PhaseName : "") : Stash.PhaseName;
			long ranS = RunningSeconds(), phS = PhaseSeconds();
			string phaseCn = PhaseCn(phase);
			string msg = $"{what}在跑(已经 {ranS} 秒,现在在「{phaseCn}」这一步、这一步 {phS} 秒),{path} 没执行(会把存箱的寻路顶掉,背包满了后面捡的东西会掉地上)。"
				+ $"等它结束(task_done task={(home ? "home_stash" : "stash")},或看 {(home ? "/home_stash_status" : "/stash_status")}),"
				+ $"或者先 {stop} 再发;真要打断就在这个请求里加 \"force\":true。/halt 急停不受影响"
				+ (ranS >= 90 ? $"。跑了 {ranS} 秒还没完,多半是寻路绕路/卡住:看 /stash_status 的 reason,不行就 {stop}" : "");
			return (409, "{\"ok\":false,\"accepted\":false,\"error\":\"stash_running\",\"task\":\"" + (home ? "home_stash" : "stash")
				+ "\",\"phase\":\"" + HttpServerSystem.JsonEscPublic(phase) + "\",\"running_s\":" + ranS + ",\"phase_s\":" + phS
				+ ",\"reason\":\"" + HttpServerSystem.JsonEscPublic(msg) + "\"}");
		}

		static string PhaseCn(string phase) => string.Join("/", System.Array.ConvertAll(phase.Split('/'), s => s switch
		{
			"Recall" => "回城(魔镜)", "Walk" => "走路", "Stash" => "存箱", "Unload" => "从宠物取出", "Sell" => "先卖东西",
			"Open" => "开箱子", "Work" => "放/取东西", _ => s,
		}));

		// ---- 存箱从什么时候开始跑、这一步从什么时候开始(主线程 StashGuardClock 每帧记,HTTP 线程只读) ----
		static long _runStartMs, _phaseStartMs;
		static string _seenPhase = "";
		public static long RunningSeconds() { long t = System.Threading.Interlocked.Read(ref _runStartMs); return t == 0 ? 0 : (NowMs() - t) / 1000; }
		public static long PhaseSeconds() { long t = System.Threading.Interlocked.Read(ref _phaseStartMs); return t == 0 ? 0 : (NowMs() - t) / 1000; }
		internal static void ClockTick()
		{
			bool running = HomeStash.IsRunning || Stash.IsRunning;
			if (!running) { System.Threading.Interlocked.Exchange(ref _runStartMs, 0); System.Threading.Interlocked.Exchange(ref _phaseStartMs, 0); _seenPhase = ""; return; }
			long now = NowMs();
			if (System.Threading.Interlocked.Read(ref _runStartMs) == 0) System.Threading.Interlocked.Exchange(ref _runStartMs, now);
			string ph = (HomeStash.IsRunning ? "H" + HomeStash.PhaseName : "") + (Stash.IsRunning ? "S" + Stash.PhaseName : "");
			if (ph != _seenPhase) { _seenPhase = ph; System.Threading.Interlocked.Exchange(ref _phaseStartMs, now); }
		}

		static bool Force(string payload) =>
			!string.IsNullOrEmpty(payload) && System.Text.RegularExpressions.Regex.IsMatch(payload, "\"force\"\\s*:\\s*true");

		static void Note(string path, bool forced)
		{
			_lastPath = path + (forced ? "(带 force 打断了存箱)" : "");
			System.Threading.Interlocked.Exchange(ref _lastAtMs, NowMs());
		}

		// 同上,只要接口名(不带秒数,/team doing 用,免得每秒都变)
		public static string RecentNavPath(long withinMs)
		{
			string p = _lastPath;
			long at = System.Threading.Interlocked.Read(ref _lastAtMs);
			return string.IsNullOrEmpty(p) || at == 0 || NowMs() - at > withinMs ? "" : p;
		}

		// 最近 withinMs 毫秒内来过的导航类 HTTP 请求,给存箱被顶掉时的原因用;没有返回 ""
		public static string RecentNav(long withinMs = 15000)
		{
			string p = _lastPath;
			long at = System.Threading.Interlocked.Read(ref _lastAtMs);
			if (string.IsNullOrEmpty(p) || at == 0) return "";
			long ago = NowMs() - at;
			return ago <= withinMs ? $"{ago / 1000} 秒前 HTTP 来过 {p}" : "";
		}
	}

	// 12-02 鱼12:每帧记存箱从什么时候开始跑、这一步从什么时候开始(StashGuard 409 报已运行秒数和阶段)
	public class StashGuardClock : Terraria.ModLoader.ModSystem
	{
		public override void PostUpdateEverything() => StashGuard.ClockTick();
	}
}
