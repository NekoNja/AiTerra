using System;
using System.Collections.Generic;
using System.Text;
using Terraria;

namespace AiTerra.JevariaCombat;

// 走位验收账。每 3600 tick（60 秒）一行 [plan] 窗口，boss 战结束一行本场小结。
//   受击   StateSnapshotPlayer.OnHurt 的真实受击事件，不是掉血量、不是预测危险帧。达标 = 一个满窗口 ≤ 4 次
//   决策   DodgePlanner.Plan(+Reselect) 的耗时 p50/p95/max，目标 p95 < 1ms
//   预测   选中动作 10 tick 后：玩家预测 vs 实际、boss 匀速分支 vs 实际、boss 三分支里最近的 vs 实际
//   过滤   每 tick 26 个候选各自为什么被划掉（占候选·tick 的百分比），以及可行候选里危险的比例
//   拒绝   执行层退回的 ApplyResult 计数（每次都触发了一次重选）
// 规划器关掉（Dodge.UsePlanner=false）时受击照样计，可以拿来跟 Jev 直驱对比
public enum HitSource : byte { Boss, Minion, Projectile, Other }

public static class PlanStats
{
    static readonly int[] _bySource = new int[4];
    public const int Window = 3600;
    public const int MaxHitsPerWindow = 4;
    public static bool Running;
    // 最近一次换动作的那行日志，受击时一起打出来
    public static string LastPlan = "";
    // DodgePlanner 每次重算余量时写，窗口行带上
    public static string MarginText = "";

    static int _ticks, _hits, _hitHp;
    static readonly double[] _us = new double[Window];
    static int _usN;
    static readonly float[] _errP = new float[Window], _errB = new float[Window], _errBest = new float[Window];
    static int _errN, _errBN;
    static readonly long[] _rejects = new long[Enum.GetValues<PlanReject>().Length];
    static long _candidates, _feasible, _feasibleUnsafe;
    static readonly int[] _tiers = new int[3];
    static readonly int[] _refused = new int[Enum.GetValues<ApplyResult>().Length];
    static readonly Dictionary<string, int> _exec = new();
    static int _changes, _prefTicks, _prefVetoed, _noSafe, _tailDemoted, _phaseTicks;
    static int _arenaSoft, _arenaOut;
    static float _arenaMaxTiles, _arenaRadiusTiles;
    static int _window, _fullWindows, _passed, _fightHits, _fightTicks;

    // 【整场统计】(11-23 长期判断重构的基线对比):Begin 清零、End 以后留着,直到下一场 Begin;/weapon_lab {"op":"plan_stats"} 读
    static int _fHits, _fHp, _fTicks, _fNoSafe, _fHitsNoSafe, _fChanges, _fUsN, _fFrames;
    static readonly int[] _fTiers = new int[3];
    static readonly int[] _fUsHist = new int[2001];   // 10μs 一格,最后一格 = ≥20ms
    static readonly Dictionary<string, int> _fExec = new();
    static readonly Dictionary<string, double> _fExtra = new();
    static bool _lastAnySafe = true;
    public static string LastEnd = "";
    // 别的模块往整场统计里加计数(机动层/战术层用)
    public static void Count(string key, double add = 1)
    {
        if (!Running) return;
        _fExtra[key] = (_fExtra.TryGetValue(key, out double v) ? v : 0) + add;
    }

    public static object FightReport() => new
    {
        running = Running, end = LastEnd, seconds = Math.Round(_fTicks / 60.0, 1), hits = _fHits, hp_lost = _fHp,
        hits_no_safe = _fHitsNoSafe, no_safe_ticks = _fNoSafe, frames = _fFrames,
        no_safe_frac = _fFrames > 0 ? Math.Round((double)_fNoSafe / _fFrames, 4) : 0,
        tier = _fTiers, changes = _fChanges,
        us_p50 = HistPct(0.5), us_p95 = HistPct(0.95), us_p99 = HistPct(0.99), us_max = HistPct(1.0),
        exec = new Dictionary<string, int>(_fExec), extra = new Dictionary<string, double>(_fExtra),
    };

    static int HistPct(double q)
    {
        if (_fUsN <= 0) return 0;
        int want = Math.Max(1, (int)Math.Ceiling(q * _fUsN)), acc = 0;
        for (int b = 0; b < _fUsHist.Length; b++) { acc += _fUsHist[b]; if (acc >= want) return b * 10 + 5; }
        return 20000;
    }

    public static void Begin()
    {
        _fHits = _fHp = _fTicks = _fNoSafe = _fHitsNoSafe = _fChanges = _fUsN = _fFrames = 0;
        Array.Clear(_fTiers); Array.Clear(_fUsHist); _fExec.Clear(); _fExtra.Clear(); _lastAnySafe = true; LastEnd = "";
        ResetWindow();
        _window = _fullWindows = _passed = _fightHits = _fightTicks = 0;
        LastPlan = "";
        Running = true;
    }

    public static void End(string why)
    {
        if (!Running) return;
        if (_ticks > 0) Flush(false);
        Running = false;
        LastEnd = why;
        float mins = _fightTicks / 3600f;
        string line = $"{why} {_fightTicks / 60f:0}秒 受击{_fightHits}次 折合{(mins > 0f ? _fightHits / mins : 0f):0.0}次/60秒"
            + $" 满窗口{_fullWindows}个 达标{_passed}个(≤{MaxHitsPerWindow}次/3600tick)";
        global::AiTerra.DiagLog.Write("[plan] " + line);
        // 只有真 boss 战才刷聊天框；小怪/空转只写日志
        if (global::AiTerra.Dodge.FightWasBoss)
            Main.NewText("[AiTerra] " + line, 255, 220, 120);
    }

    public static void Hit(int damage, HitSource kind, string who)
    {
        if (!Running) return;
        _hits++;
        _hitHp += damage;
        _fightHits++;
        _fHits++; _fHp += damage; if (!_lastAnySafe) _fHitsNoSafe++;
        _bySource[(int)kind]++;
        string doing = global::AiTerra.Dodge.Last;
        global::AiTerra.DiagLog.Write($"[plan] 受击 {damage}血 来自{who} 本窗口第{_hits}次 tick{_ticks} | 执行中:{doing} | 上次换动作:{LastPlan}");
    }

    public static void Frame(DodgePlanner pl, int pick, double us, bool prefActive, bool vetoed, bool changed)
    {
        if (!Running) return;
        _ticks++;
        _fightTicks++;
        if (_usN < Window) _us[_usN++] = us;
        _fFrames++; _fTicks++; _fUsN++; _fUsHist[Math.Clamp((int)(us / 10.0), 0, _fUsHist.Length - 1)]++;
        int n = pl.Rejected.Length;
        _candidates += n;
        bool anySafe = false;
        for (int i = 0; i < n; i++)
        {
            _rejects[(int)pl.Rejected[i]]++;
            if (pl.Rejected[i] != PlanReject.None) continue;
            _feasible++;
            if (pl.Tier[i] != 0) _feasibleUnsafe++;
            else anySafe = true;
        }
        if (!anySafe) { _noSafe++; _fNoSafe++; }
        _lastAnySafe = anySafe;
        _tailDemoted += pl.TailDemoted;
        if (pl.ArenaRadiusPx > 0f)
        {
            _arenaMaxTiles = MathF.Max(_arenaMaxTiles, pl.ArenaDistPx / 16f);
            _arenaRadiusTiles = pl.ArenaRadiusPx / 16f;
            if (pl.ArenaZone == 1) _arenaSoft++;
            else if (pl.ArenaZone == 2) _arenaOut++;
        }
        if (pl.PhaseModel) _phaseTicks++;
        _tiers[Math.Clamp(pl.Tier[pick], 0, 2)]++;
        _fTiers[Math.Clamp(pl.Tier[pick], 0, 2)]++;
        if (changed) { _changes++; _fChanges++; }
        if (prefActive) { _prefTicks++; if (vetoed) _prefVetoed++; }
        if (_ticks >= Window) Flush(true);
    }

    // 只在没有规划器的 tick（Jev 直驱）里推进窗口，好让受击照样按 3600 tick 结算
    public static void Tick()
    {
        if (!Running) return;
        _ticks++;
        _fTicks++;
        _fightTicks++;
        if (_ticks >= Window) Flush(true);
    }

    public static void Refused(ApplyResult status)
    {
        if (Running) _refused[(int)status]++;
    }

    public static void Executed(string reason)
    {
        if (!Running || string.IsNullOrEmpty(reason)) return;
        int cut = reason.IndexOf('(');
        string key = cut > 0 ? reason.Substring(0, cut).TrimEnd() : reason;
        _exec[key] = _exec.TryGetValue(key, out int c) ? c + 1 : 1;
        _fExec[key] = _fExec.TryGetValue(key, out int fc) ? fc + 1 : 1;
    }

    public static void Prediction(float player, float boss, float bossBest)
    {
        if (!Running || _errN >= Window) return;
        _errP[_errN++] = player;
        if (boss >= 0f && _errBN < Window)
        {
            _errB[_errBN] = boss;
            _errBest[_errBN++] = bossBest;
        }
    }

    static void Flush(bool full)
    {
        _window++;
        bool pass = _hits <= MaxHitsPerWindow;
        if (full) { _fullWindows++; if (pass) _passed++; }
        var sb = new StringBuilder();
        sb.Append($"[plan] 窗口{_window} {_ticks}tick 受击{_hits}次/{_hitHp}血 ");
        sb.Append(full ? (pass ? "达标" : "超标") : "不满3600tick不计");
        if (_hits > 0)
            sb.Append($" 来源 boss{_bySource[0]} 小怪{_bySource[1]} 弹幕{_bySource[2]} 其他{_bySource[3]}");
        if (_usN > 0)
            sb.Append($" | 决策 p50 {Pct(_us, _usN, 0.5):0}μs p95 {Pct(_us, _usN, 0.95):0}μs max {Pct(_us, _usN, 1.0):0}μs");
        if (_errN > 0)
        {
            sb.Append($" | 预测@{DodgePlanner.ProbeTicks}tick 玩家 p50 {Pct(_errP, _errN, 0.5):0.0} p95 {Pct(_errP, _errN, 0.95):0.0}px");
            if (_errBN > 0)
                sb.Append($" boss匀速 p50 {Pct(_errB, _errBN, 0.5):0.0} p95 {Pct(_errB, _errBN, 0.95):0.0}px"
                    + $" boss最近分支 p50 {Pct(_errBest, _errBN, 0.5):0.0} p95 {Pct(_errBest, _errBN, 0.95):0.0}px");
            sb.Append($" n={_errN}");
        }
        int planned = _tiers[0] + _tiers[1] + _tiers[2];
        if (planned > 0)
        {
            sb.Append($" | 选中 tier0 {100f * _tiers[0] / planned:0}% tier1 {100f * _tiers[1] / planned:0}% tier2 {100f * _tiers[2] / planned:0}%");
            sb.Append($" 无安全候选{_noSafe}tick 换动作{_changes}次 偏好被否{_prefVetoed}/{_prefTicks}tick");
            sb.Append($" 接续死路降级{_tailDemoted}次 boss相位模型{100f * _phaseTicks / planned:0}%tick");
        }
        if (_arenaRadiusTiles > 0f)
            sb.Append($" | 场地 半径{_arenaRadiusTiles:0}格 最远离中心{_arenaMaxTiles:0}格 软区{_arenaSoft}tick 出界{_arenaOut}tick");
        if (MarginText.Length > 0) sb.Append(" | ").Append(MarginText);
        if (_candidates > 0)
        {
            sb.Append($" | 候选 可行{100f * _feasible / _candidates:0}% 其中危险{(_feasible > 0 ? 100f * _feasibleUnsafe / _feasible : 0f):0}% 过滤:");
            for (int r = 1; r < _rejects.Length; r++)
                if (_rejects[r] > 0) sb.Append($" {(PlanReject)r} {100f * _rejects[r] / _candidates:0.0}%");
        }
        bool anyRefused = false;
        for (int r = 0; r < _refused.Length; r++) if (_refused[r] > 0) anyRefused = true;
        if (anyRefused)
        {
            sb.Append(" | 执行拒绝→重选");
            for (int r = 0; r < _refused.Length; r++)
                if (_refused[r] > 0) sb.Append($" {(ApplyResult)r} {_refused[r]}");
        }
        if (_exec.Count > 0)
        {
            sb.Append(" | 执行层");
            foreach (var kv in _exec) sb.Append($" {kv.Key} {kv.Value}");
        }
        global::AiTerra.DiagLog.Write(sb.ToString());
        ResetWindow();
    }

    static void ResetWindow()
    {
        _ticks = _hits = _hitHp = _usN = _errN = _errBN = 0;
        Array.Clear(_bySource);
        Array.Clear(_rejects);
        _candidates = _feasible = _feasibleUnsafe = 0;
        Array.Clear(_tiers);
        Array.Clear(_refused);
        _exec.Clear();
        _changes = _prefTicks = _prefVetoed = _noSafe = _tailDemoted = _phaseTicks = 0;
        _arenaSoft = _arenaOut = 0;
        _arenaMaxTiles = _arenaRadiusTiles = 0f;
    }

    static readonly double[] _sortD = new double[Window];
    static readonly float[] _sortF = new float[Window];

    static double Pct(double[] data, int n, double q)
    {
        Array.Copy(data, _sortD, n);
        Array.Sort(_sortD, 0, n);
        return _sortD[Math.Min(n - 1, (int)(q * (n - 1) + 0.5))];
    }

    static float Pct(float[] data, int n, double q)
    {
        Array.Copy(data, _sortF, n);
        Array.Sort(_sortF, 0, n);
        return _sortF[Math.Min(n - 1, (int)(q * (n - 1) + 0.5))];
    }
}
