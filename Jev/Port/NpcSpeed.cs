using System;
using Terraria;

namespace AiTerra.JevariaCombat;

// 每只怪最近跑过多快(每 tick 由 Dodge.Tick 更新)。
// 走位规划器的追人分支原来按"当前速度和 2px/帧取大"给地面怪封顶:海盗、哥布林这类冲过来的近战怪转身、落地那几帧速度很低,
// 按 2 算以为横挪一小步就甩开了,其实它马上又追上(11-06 海盗入侵 63 次挨打,大半是私船海盗、海盗水手贴身)。
// 记最近一段的最大速度,慢慢衰减;被打中的那帧(击退)不算
public static class NpcSpeed
{
    // 每 tick 乘这么多:半衰约 2 秒
    const float Decay = 0.995f;
    // 封顶,防止传送、被弹飞那种一帧几十像素的数混进来
    const float MaxGround = 10f, MaxFly = 16f;

    static readonly float[] _ground = new float[Main.maxNPCs];
    static readonly float[] _fly = new float[Main.maxNPCs];
    static readonly int[] _type = new int[Main.maxNPCs];
    static uint _tick = uint.MaxValue;

    public static void Tick()
    {
        if (_tick == Main.GameUpdateCount) return;
        _tick = Main.GameUpdateCount;
        for (int i = 0; i < Main.maxNPCs; i++)
        {
            NPC n = Main.npc[i];
            if (n == null || !n.active) { _ground[i] = _fly[i] = 0f; _type[i] = -1; continue; }
            if (_type[i] != n.type) { _type[i] = n.type; _ground[i] = _fly[i] = 0f; }
            _ground[i] *= Decay;
            _fly[i] *= Decay;
            if (n.justHit) continue;
            var v = DodgePlanner.ObservedVelocity(n);
            _ground[i] = MathF.Max(_ground[i], MathF.Min(MathF.Abs(v.X), MaxGround));
            _fly[i] = MathF.Max(_fly[i], MathF.Min(v.Length(), MaxFly));
        }
    }

    // 最近的最大水平速度(地面怪)/最大速度(飞的),px/tick
    public static float Ground(int who) => who >= 0 && who < Main.maxNPCs ? _ground[who] : 0f;
    public static float Fly(int who) => who >= 0 && who < Main.maxNPCs ? _fly[who] : 0f;
}
