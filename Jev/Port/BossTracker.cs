using System;
using Microsoft.Xna.Framework;

namespace AiTerra.JevariaCombat;

public enum BossPhase : byte { Idle, Dash, Turning }

// 推断出的相位快照。时长 tick，朝向 rad，速度 px/tick
public struct BossEstimate
{
    public BossPhase Phase;
    public int PhaseAgeTicks, DashDurationTicks, TurnDurationTicks, IdleDurationTicks;
    public int DashVotes, TurnVotes;
    public float Heading, DashSpeed, RecentDashSpeed, MaxTurnRate, TurnSpeed;
    public ulong ObservedTick;
}

// 一条 boss 分支的推演状态。位置 px，速度 px/tick，计时 tick
public struct BossPrediction
{
    public Vector2 Center, Velocity, LockedDash;
    public BossPhase Phase;
    public float Heading, DashSpeed, MaxTurnRate, TurnSpeed, IdleSpeed;
    public int Remaining, RecoveryTicks, DashTicks;
}

// 焦点 boss 的冲刺相位观测器。每 tick 喂一次真实速度（同一 tick 重复喂无效），存最近 30 帧。
// 相位：冲刺 = 快 + 朝向稳 + 速度稳，连续 DashConfirmTicks 帧；冲刺中掉速或明显转向 = 转向段。
// 冲刺速度、时长按血量三档（>50% / 20–50% / ≤20%）分别学（EMA），转向段速度学均值。
// 推演分支：0 正常、1 提前 BranchShiftTicks 结束本段、2 延后。冲刺锁定方向；转向段有界转向、
// 每条候选按自己的预测位置重新瞄（Step 的 playerCenter 参数）；转向段结束时朝该候选当刻位置起下一次冲刺。
public sealed class BossTracker
{
    const int History = 30;
    readonly Vector2[] _vel = new Vector2[History];
    readonly ulong[] _tick = new ulong[History];
    readonly float[] _dashSpeed = new float[3];
    readonly int[] _dashTicks = new int[3];
    int _head, _count, _dashBucket;
    float _turnSpeedSum;
    int _turnSpeedN;
    BossEstimate _e;

    public PlannerTuning Tuning;
    public int NpcId { get; private set; } = -1;
    public int SampleCount => _count;
    public int DashesSeen { get; private set; }
    public BossEstimate Estimate => _e;
    public BossPhase Phase => _e.Phase;

    public BossTracker(in PlannerTuning tuning) { Tuning = tuning; Reset(-1); }

    public void Reset(int npcId)
    {
        NpcId = npcId;
        _head = _count = _dashBucket = 0;
        _turnSpeedSum = 0f; _turnSpeedN = 0;
        DashesSeen = 0;
        PlannerTuning t = Tuning;
        _e = new BossEstimate
        {
            DashDurationTicks = t.InitialDashTicks, TurnDurationTicks = t.BossTurnTicks,
            IdleDurationTicks = t.BossIdleTicks, DashSpeed = t.InitialDashSpeed,
            RecentDashSpeed = t.InitialDashSpeed, MaxTurnRate = t.BossMaxTurnRate, TurnSpeed = t.BossTurnSpeed,
        };
        for (int i = 0; i < 3; i++) { _dashSpeed[i] = t.InitialDashSpeed; _dashTicks[i] = t.InitialDashTicks; }
    }

    public static int HealthBucket(int life, int lifeMax) =>
        lifeMax <= 0 || life > lifeMax * 0.5f ? 0 : life > lifeMax * 0.2f ? 1 : 2;

    // 喂一帧真实观测。换了 npc 自动 Reset
    public void Update(int npcId, Vector2 velocity, int life, int lifeMax, ulong now)
    {
        if (npcId != NpcId) Reset(npcId);
        if (_count > 0 && now <= _e.ObservedTick) return;
        int bucket = HealthBucket(life, lifeMax);
        BossEstimate old = _e;
        BossEstimate next = EstimateAt(velocity, bucket, now);
        if (_count > 0 && old.Phase == BossPhase.Dash && next.Phase != BossPhase.Dash)
        {
            int duration = old.PhaseAgeTicks + 1;
            if (duration >= 8 && duration <= 90)
            {
                _dashTicks[_dashBucket] = (int)MathF.Round(0.75f * _dashTicks[_dashBucket] + 0.25f * duration);
                DashesSeen++;
            }
        }
        if (old.Phase != BossPhase.Dash && next.Phase == BossPhase.Dash) _dashBucket = bucket;
        float speed = velocity.Length();
        if (next.Phase == BossPhase.Dash && next.DashVotes > 0)
            _dashSpeed[bucket] = MathF.Max(speed, 0.85f * _dashSpeed[bucket] + 0.15f * speed);
        if (next.Phase == BossPhase.Turning && _turnSpeedN < 100000) { _turnSpeedSum += speed; _turnSpeedN++; }
        next.DashSpeed = _dashSpeed[bucket];
        next.DashDurationTicks = _dashTicks[bucket];
        next.TurnSpeed = _turnSpeedN >= 10 ? _turnSpeedSum / _turnSpeedN : Tuning.BossTurnSpeed;
        _vel[_head] = velocity; _tick[_head] = now;
        _head = (_head + 1) % History;
        if (_count < History) _count++;
        _e = next;
    }

    BossEstimate EstimateAt(Vector2 velocity, int bucket, ulong now)
    {
        PlannerTuning t = Tuning;
        BossEstimate e = _e;
        int dt = _count == 0 ? 1 : (int)Math.Min(10000UL, Math.Max(1UL, now - e.ObservedTick));
        int newest = (_head + History - 1) % History;
        Vector2 previous = _count == 0 ? velocity : _vel[newest];
        float speed = velocity.Length(), previousSpeed = previous.Length();
        float heading = speed > 0.01f ? Angle(velocity) : e.Heading;
        float turn = speed > 0.01f && previousSpeed > 0.01f
            ? MathF.Abs(MathHelper.WrapAngle(heading - Angle(previous))) / dt : 0f;
        // 最近朝向变化率取三对样本的中位数，单帧抖动不翻相位
        float a = turn, b = turn, c = turn;
        int older = (newest + History - 1) % History, oldest = (newest + History - 2) % History;
        if (_count >= 2) b = HeadingRate(_vel[newest], _vel[older], _tick[newest] - _tick[older]);
        if (_count >= 3) c = HeadingRate(_vel[older], _vel[oldest], _tick[older] - _tick[oldest]);
        float recentTurn = MathF.Max(MathF.Min(a, b), MathF.Min(MathF.Max(a, b), c));
        e.DashSpeed = _dashSpeed[bucket]; e.DashDurationTicks = _dashTicks[bucket];
        e.TurnDurationTicks = t.BossTurnTicks; e.IdleDurationTicks = t.BossIdleTicks;
        bool fast = speed >= t.DashEnterSpeedFraction * e.DashSpeed;
        bool stable = recentTurn <= t.DashHeadingThreshold &&
            MathF.Abs(speed - previousSpeed) / dt <= t.DashSpeedChangeThreshold;
        bool dashEvidence = fast && stable;
        bool turnEvidence = turn > t.TurnHeadingThreshold ||
            e.Phase == BossPhase.Dash && speed < t.DashExitSpeedFraction * e.RecentDashSpeed;
        e.DashVotes = dashEvidence ? Math.Min(10000, e.DashVotes + dt) : 0;
        e.TurnVotes = turnEvidence ? Math.Min(10000, e.TurnVotes + dt) : 0;
        BossPhase next;
        if (_count == 0) next = fast ? BossPhase.Dash : turnEvidence ? BossPhase.Turning : BossPhase.Idle;
        else if (e.Phase == BossPhase.Dash) next = e.TurnVotes >= t.TurnConfirmTicks ? BossPhase.Turning : BossPhase.Dash;
        else if (e.DashVotes >= t.DashConfirmTicks) next = BossPhase.Dash;
        else if (turnEvidence || speed > 0.4f) next = BossPhase.Turning;
        else next = BossPhase.Idle;
        e.PhaseAgeTicks = next == e.Phase && _count > 0 ? Math.Min(10000, e.PhaseAgeTicks + dt) : 0;
        e.Phase = next; e.Heading = heading; e.ObservedTick = now;
        if (next == BossPhase.Dash) e.RecentDashSpeed = MathF.Max(speed, e.RecentDashSpeed * 0.98f);
        e.MaxTurnRate = MathF.Max(t.BossMaxTurnRate, MathF.Min(0.35f, recentTurn));
        return e;
    }

    // 分支 0 正常 / 1 本段提前 BranchShiftTicks 结束 / 2 延后
    public BossPrediction Start(Vector2 center, Vector2 velocity, int branch) => Start(center, velocity, _e, branch, Tuning);

    public static BossPrediction Start(Vector2 center, Vector2 velocity, in BossEstimate e, int branch, in PlannerTuning t)
    {
        int shift = branch == 1 ? -t.BranchShiftTicks : branch == 2 ? t.BranchShiftTicks : 0;
        int duration = e.Phase == BossPhase.Dash ? e.DashDurationTicks :
            e.Phase == BossPhase.Turning ? e.TurnDurationTicks : e.IdleDurationTicks;
        return new BossPrediction
        {
            Center = center, Velocity = velocity, LockedDash = velocity, Phase = e.Phase,
            Heading = velocity.LengthSquared() > 0.0001f ? Angle(velocity) : e.Heading,
            DashSpeed = MathF.Max(0.1f, e.DashSpeed),
            MaxTurnRate = MathF.Max(t.BossMaxTurnRate, e.MaxTurnRate),
            TurnSpeed = e.TurnSpeed > 0f ? e.TurnSpeed : t.BossTurnSpeed, IdleSpeed = t.BossIdleSpeed,
            DashTicks = Math.Max(1, e.DashDurationTicks), RecoveryTicks = Math.Max(1, e.TurnDurationTicks),
            Remaining = Math.Max(0, Math.Max(0, duration - e.PhaseAgeTicks) + shift),
        };
    }

    // 推一 tick。playerCenter = 这条候选同一时刻的玩家中心。冲刺速度锁死；转向段有界转向并逼近转向速度
    public static BossPrediction Step(BossPrediction s, Vector2 playerCenter, in PlannerTuning t)
    {
        if (s.Remaining <= 0)
        {
            if (s.Phase == BossPhase.Dash) { s.Phase = BossPhase.Turning; s.Remaining = s.RecoveryTicks; }
            else
            {
                Vector2 aim = playerCenter - s.Center;
                if (aim.LengthSquared() > 0.0001f) s.Heading = Angle(aim);
                s.Phase = BossPhase.Dash; s.Remaining = s.DashTicks;
                s.LockedDash = Direction(s.Heading) * s.DashSpeed;
            }
        }
        Vector2 v;
        if (s.Phase == BossPhase.Dash) v = s.LockedDash;
        else
        {
            Vector2 to = playerCenter - s.Center;
            float desired = to.LengthSquared() > 0.0001f ? Angle(to) : s.Heading;
            s.Heading += Math.Clamp(MathHelper.WrapAngle(desired - s.Heading), -s.MaxTurnRate, s.MaxTurnRate);
            float target = s.Phase == BossPhase.Turning ? s.TurnSpeed : s.IdleSpeed;
            float speed = MoveTowards(s.Velocity.Length(), target, t.BossTurnAcceleration);
            v = Direction(s.Heading) * speed;
        }
        s.Center += v;
        s.Velocity = v;
        s.Remaining--;
        return s;
    }

    static float HeadingRate(Vector2 a, Vector2 b, ulong dt)
    {
        if (a.LengthSquared() < 0.0001f || b.LengthSquared() < 0.0001f) return 0f;
        return MathF.Abs(MathHelper.WrapAngle(Angle(a) - Angle(b))) / Math.Max(1UL, dt);
    }

    internal static float Angle(Vector2 v) => MathF.Atan2(v.Y, v.X);
    internal static Vector2 Direction(float a) => new(MathF.Cos(a), MathF.Sin(a));
    internal static float MoveTowards(float v, float target, float maxDelta) =>
        v < target ? MathF.Min(target, v + maxDelta) : MathF.Max(target, v - maxDelta);
}
