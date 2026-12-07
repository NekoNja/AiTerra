using System;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Terraria;
using Sim = AiTerra.PhysicsSimulator;

namespace AiTerra.JevariaCombat;

// 【机动层:宏动作】(11-23 长期判断重构第 4 步,docs/COMBAT_LONGTERM_1123.md)。
// 主播:"可以只算一到2步的寻路,来减少资源消耗"。第 3 步测下来战术层定的目标人只站进去 6%~39%:
// 战斗平台层距 20 行,30 帧的单键候选跨不上去(跳 ~6 行,往上钩又被"上升中不钩"挡掉)。
// 这里补"换到上一层"这一个宏动作:起跳 → 第 FireAt 帧朝上层平台出钩 → 拉 → 离钩点 3 格内松钩(1.4.5 规则:只松钩、速度带走)
// → 穿过平台落在上面。物理和第 1 步统一后的钩爪推演同一套(PhysicsSimulator + NavHookAdapter.Fly)。
// 接法:宏动作当第 27 个候选(MacroIndex)进反射层,和别的候选一样推演 30 帧、扫威胁、比安全档 —— 不安全就不选,硬安全不变。
// 选中时 Dodge 交给 MacroExec 按脚本按键,不走 GameMovement。/combat_tune {"macro":true} 开(默认关,还要 tactic on 才有目标)
public sealed class MacroScript
{
    public int Dir;              // 全程按住的左右(-1/0/1)
    public int JumpHold;         // 第 0..JumpHold-1 帧按住跳(第 0 帧起跳)
    public int FireAt;           // 第几帧出钩
    public float ReleasePx = 48f;  // 离钩点这么近就松钩(3 格 = GameMovement.HookReleaseCells;6 格 = 早松、冲过平台少飞一截)
    public Vector2 Aim;          // 钩爪瞄准点
    public int TargetRow;        // 目标层(平台所在行)
    public int LandAt;           // 仿真里落到目标层的帧
    public float LandX;
    public ulong Start;          // 开始执行的 tick(0 = 还没开始)
    public Vector2 PredHead; public int PredLatch;   // 仿真里钩头挂在哪、第几帧挂上
    public string Why = "";
    // 执行状态(MacroExec 写)
    public bool Fired, Latched, Released;
    public ulong LatchedTick;
    public Vector2 Head;
    public const int Len = 90;
}

public sealed partial class DodgePlanner
{
    public static bool MacroOn = false;
    // 跟宏动作的候选:最后一个(BuildCandidates 末尾)
    public static int MacroIndex => N - 1;
    // 同一安全档里,跟宏动作额外加的分(它的目标是战术层定的层,TacticScore 只看 30 帧末离目标点的直线距离,换层的路要先绕)
    public static float WMacro = 4f;
    public MacroScript Macro;
    public string MacroNote = "";
    ulong _macroSearchAt;

    // 【找一个"换到上一层"的宏动作】Dodge 每 tick 调(便宜的门槛先过):战术层目标在头顶那层、人站在地上、没在执行宏动作。
    // 起跳、第 FireAt 帧朝上层平台 aimX 出钩,各组合仿真到落地,挑最快站上目标层、落点离目标区最近的。没有就 null
    public void SearchMacro(Player p, int goalRow, int goalLeft, int goalRight)
    {
        if (!MacroOn) { Macro = null; return; }
        ulong now = Main.GameUpdateCount;
        if (Macro != null && Macro.Start > 0)
        {
            if (now - Macro.Start > MacroScript.Len || Macro.Released && p.velocity.Y == 0f && now - Macro.Start > 3) { MacroNote = $"宏动作结束 {(now - Macro.Start)}帧"; Macro = null; }
            return;
        }
        int feet = (int)((p.position.Y + p.height + 1f) / 16f);
        bool want = goalRow < feet - 4 && p.velocity.Y == 0f && p.grapCount == 0 && GameMovement.HookRange(p) > 0f && !_teleHook && !_hoverRide && !p.mount.Active;
        if (!want) { Macro = null; return; }
        if (Macro != null && now - _macroSearchAt < 10) return;   // 还没开始执行的,10 帧重找一次
        _macroSearchAt = now;
        long t0 = Stopwatch.GetTimestamp();
        int px = (int)(p.Center.X / 16f);
        int gx = Math.Clamp((goalLeft + goalRight) / 2, px - 10, px + 10);
        float range = GameMovement.HookRange(p);
        MacroScript best = null;
        float bestScore = float.MaxValue;
        int sims = 0;
        ReadOnlySpan<int> fires = stackalloc int[] { 4, 8, 12, 16 };
        foreach (int dir in new[] { 0, Math.Sign(gx - px) })
            foreach (int ax in new[] { px, gx, px + Math.Sign(gx - px) * 4 })
                foreach (float rel in new[] { 48f, 96f })
                foreach (int fire in fires)
                {
                    var sc = new MacroScript { Dir = dir, JumpHold = fire, FireAt = fire, ReleasePx = rel, Aim = new Vector2(ax * 16f + 8f, goalRow * 16f + 8f), TargetRow = goalRow };
                    sims++;
                    if (!SimMacro(p, sc, range, out int land, out float landX)) continue;
                    float score = land + MathF.Abs(landX / 16f - (goalLeft + goalRight) * 0.5f) * 2f;
                    if (score < bestScore) { bestScore = score; best = sc; sc.LandAt = land; sc.LandX = landX; }
                    if (dir == 0 && Math.Sign(gx - px) == 0) break;
                }
        double us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
        PlanStats.Count("macro_search_us", us);
        PlanStats.Count("macro_search_n");
        Macro = best;
        if (best != null)
        {
            best.Why = $"换层到行{goalRow}:离钩点{best.ReleasePx / 16f:0}格松 第{best.FireAt}帧钩({best.Aim.X / 16f:0},{goalRow}) 方向{best.Dir} 预计第{best.LandAt}帧落 x{best.LandX / 16f:0}";
            PlanStats.Count("macro_found");
        }
        MacroNote = best != null ? best.Why + $" 仿真{sims}种 {us:0}μs" : $"换层到行{goalRow}找不到(仿真{sims}种 {us:0}μs)";
    }

    // 从人现在的状态把整条宏动作仿真一遍:站上目标层返回 true(帧数、落点 x)
    bool SimMacro(Player p, MacroScript sc, float range, out int land, out float landX)
    {
        land = 0; landX = 0f;
        var s = new Sim.State { Px = p.position.X, Py = p.position.Y, Vx = p.velocity.X, Vy = p.velocity.Y, Grounded = p.velocity.Y == 0f, WasWet = p.wet, WingTime = p.wingTime };
        bool fired = false, latched = false, released = false;
        int latchAt = int.MaxValue, pulled = 0;
        Vector2 head = default;
        for (int t = 0; t < MacroScript.Len; t++)
        {
            StepMacro(ref s, sc, t, range, ref fired, ref latched, ref released, ref latchAt, ref pulled, ref head);
            if (fired && !latched && latchAt == int.MaxValue) return false;   // 挂不上
            if (released && s.Grounded)
            {
                int feet = (int)((s.Py + Sim.PlayerH + 1f) / 16f);
                land = t + 1; landX = s.Px + Sim.PlayerW * 0.5f;
                if (feet != sc.TargetRow) return false;
                if (sc.PredLatch == 0) { sc.PredLatch = latchAt; sc.PredHead = head; }
                return true;
            }
        }
        return false;
    }

    // 宏动作第 t 帧(相对开始)的一步。钩爪段和 Rollout 的新模型一样:钩头逐帧飞(NavHookAdapter.Fly)、拉力按钩爪种类、1.4.5 松钩
    void StepMacro(ref Sim.State s, MacroScript sc, int t, float range,
        ref bool fired, ref bool latched, ref bool released, ref int latchAt, ref int pulled, ref Vector2 head)
    {
        Vector2 c = Center(s);
        if (!fired && t == sc.FireAt)
        {
            fired = true;
            var f = NavHookAdapter.Fly(_p, c, sc.Aim, _flySpeed, range);
            if (f is { } fl) { latchAt = t + fl.Ticks + HookLatchLag; head = fl.Head; }
        }
        if (fired && !latched && !released && t >= latchAt) latched = true;
        if (latched && !released)
        {
            Vector2 to = head - c;
            float d = to.Length();
            if (d > sc.ReleasePx && pulled < GameMovement.HookMaxPullTicks)
            {
                Vector2 v = to * (MathF.Min(_pullSpeed, d) / d);
                Vector2 r = Terraria.Collision.TileCollision(new Vector2(s.Px, s.Py), v, Sim.PlayerW, Sim.PlayerH);
                s.Px += r.X; s.Py += r.Y; s.Vx = r.X; s.Vy = r.Y;
                s.JumpFramesLeft = 0; s.JumpHStart = 0; s.Grounded = false;
                pulled++;
                return;
            }
            // 松钩(1.4.5 规则,同 Rollout)
            released = true;
            Vector2 pv = d > 0.001f ? to * (MathF.Min(_pullSpeed, d) / d) : Vector2.Zero;
            bool full = _gj145 ? new Vector2(s.Vx, s.Vy).Length() < 2f && !(pv.Y > 0f && s.Vy == 0f) : pv.Y == 0f;
            s.Vx = pv.X;
            if (full) { s.Vy = -_ph.JumpSpeed; s.JumpFramesLeft = _gj145 ? _ph.JumpHeight : _ph.JumpHeight / 2; }
            else { s.Vy = pv.Y + 0.01f; s.JumpFramesLeft = 0; }
            s.JumpHStart = 0;
            s = Sim.Step(s, new Sim.ControlInput { Left = sc.Dir < 0, Right = sc.Dir > 0, Jump = full }, _phNoWing, out _, out _);
            return;
        }
        bool jump = false;
        if (!fired && t < sc.JumpHold)
        {
            if (t == 0 && s.Grounded) { s.JumpFramesLeft = _ph.JumpHeight; s.JumpHStart = 0; }
            jump = true;
        }
        s = Sim.Step(s, new Sim.ControlInput { Left = sc.Dir < 0, Right = sc.Dir > 0, Jump = jump }, _phNoWing, out _, out _);
    }

    bool _mtFired, _mtLatched, _mtReleased;
    int _mtLatchAt, _mtPulled, _mtK;
    Vector2 _mtHead;
    float _mtRange;

    // 跟宏动作的接续检查:30 帧末接着按脚本跑 tail 帧,对 TailCheck 粗筛留下的威胁做扫掠,一路不撞 = 能接上
    bool MacroTailOk(int tail, int live)
    {
        var sc = Macro;
        var s = _end[MacroIndex];
        bool fired = _mtFired, latched = _mtLatched, released = _mtReleased;
        int latchAt = _mtLatchAt, pulled = _mtPulled;
        Vector2 head = _mtHead;
        Vector2 prev = Center(s);
        for (int j = 1; j <= tail; j++)
        {
            StepMacro(ref s, sc, _mtK + j - 1, _mtRange, ref fired, ref latched, ref released, ref latchAt, ref pulled, ref head);
            Vector2 cur = Center(s);
            int t = Horizon + j;
            float margin = _margin[t];
            for (int q = 0; q < live; q++)
            {
                int k = _tailLive[q];
                if (t > _tLife[k] || t < _tBirth[k]) continue;
                Vector2[] src = _tKind[k] == ThreatKind.Linear ? _tPos : _tDyn;
                int tb = k * TStride;
                float mk = _tExact[k] ? MathF.Min(margin, ExactMargin(t)) : margin;
                Vector2 half = _tHalf[k] + PlayerHalf + new Vector2(mk, mk);
                if (SweptAabb(src[tb + t - 1] - prev, src[tb + t] - cur, half, out _)) return false;
            }
            prev = cur;
        }
        return true;
    }

    // 反射层第 27 个候选能不能用:有宏动作、人在它预计的轨道上
    PlanReject MacroFeasible(Player p)
    {
        if (!MacroOn || Macro == null) return PlanReject.Refused;
        if (Macro.Start == 0 && (p.velocity.Y != 0f || p.grapCount > 0)) return PlanReject.Refused;
        return PlanReject.None;
    }

    // 跟宏动作 30 帧的推演:从现在的真实状态、脚本的第 k 帧接着仿真(已出钩/挂上/松了按执行层记的状态)
    void RolloutMacro(int i)
    {
        var sc = Macro;
        _rollKey[i] = -1;
        _slimeDescentBoost[i] = 0;
        _noWings[i] = true;
        int k = sc.Start == 0 ? 0 : (int)(Main.GameUpdateCount - sc.Start);
        var s = new Sim.State { Px = _p.position.X, Py = _p.position.Y, Vx = _p.velocity.X, Vy = _p.velocity.Y, Grounded = _p.velocity.Y == 0f, WasWet = _p.wet, WingTime = _p.wingTime,
            JumpFramesLeft = _p.jump, JumpHStart = _p.jump > 0 ? _ph.JumpHeight : 0 };
        bool fired = sc.Fired, latched = sc.Latched, released = sc.Released;
        int latchAt = latched ? 0 : fired ? Math.Max(k, sc.PredLatch) : int.MaxValue, pulled = latched ? (int)(Main.GameUpdateCount - sc.LatchedTick) : 0;
        Vector2 head = latched ? sc.Head : sc.PredHead;
        float range = GameMovement.HookRange(_p);
        int b = i * Stride, onPlatform = 0;
        _path[b] = Center(s);
        _states[b] = s;
        LatchTick[i] = fired ? 0 : Math.Max(1, sc.PredLatch - k);
        for (int t = 1; t <= Horizon; t++)
        {
            StepMacro(ref s, sc, k + t - 1, range, ref fired, ref latched, ref released, ref latchAt, ref pulled, ref head);
            if (Standing(s)) onPlatform++;
            _path[b + t] = Center(s);
            _states[b + t] = s;
        }
        _end[i] = s;
        // 接续检查(MacroTailOk)从这里接着跑脚本
        _mtFired = fired; _mtLatched = latched; _mtReleased = released; _mtLatchAt = latchAt; _mtPulled = pulled; _mtHead = head; _mtK = k + Horizon; _mtRange = range;
        PlatformScore[i] = (float)onPlatform / Horizon;
        _blocked[i] = 0;
        _active[i] = Horizon;
        _resource[i] = 1f;
        _rolled[i] = true;
    }
}
