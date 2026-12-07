using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra.JevariaCombat;

// ── 【蜂王按原版 AI 现推】(12-01 主播:"专门修一下垂直躲避吧,然后用史莱姆鞍")。
// 战斗录像(传奇档、战斗平台1 下面是丛林):蜂王一场挨 48~78 下本体,85% 的帧"所有走法都会中";带史莱姆鞍那场
// 坐骑大跳候选能执行的帧里 67% 判成 T2、只有 7% 判安全 —— 通用推法(BossTracker 学冲刺、每条候选"朝它冲过去"+掉头/反向)
// 让蜂王朝人逃去的任何方向冲,往上跳过冲刺线也算撞上,规划器就不选竖向大动作。
// 原版 tML 1.4.4.9 NPC.cs aiStyle 43(反编译核过),n725 = (蜂王在地表以上 +1)(人不在丛林 +1)(FTW +0.5):
//   ai0=0 冲刺:ai1 偶数 = 对齐 —— 竖着朝人加速(加速度 0.15+按血量 0.05/0.05/0.05/0.1 + 0.5·n725,封顶 12+1+1+2+2 + 3·n725),
//         横着:离人 >600 朝人 +0.15、<300 背离 0.15、中间 ×0.8,封顶 16;竖向差 < 20+20·n725 px 时开冲:
//         速度朝"人当时的中心"、大小 16(专家)+按血量 2/2/2/2 + 7·n725,之后直线(ai1 奇数)。
//         冲过人(朝背离人的方向、横向超出 600−按血量 − 100·n725)或竖差超出 1.5 倍 → 减速(×0.9、n725>0 再 ×0.7)到停,ai1+1 回对齐
//   ai0=1 放小蜜蜂:离人 >400 或看不见人 → 朝人加速(14、0.1),否则 ×0.9 停住
//   ai0=2 去人头上 200:朝 (人, 人−200) 加速(12、专家 0.1),到 200 内转 ai0=1
//   ai0=3 射毒刺:看得见人 → 去人头上 300(6、0.075);看不见(从身子下沿往上 30 连人) → 直接朝人冲(14、n725>0 时加速度 0.5)
// 每条候选按自己的路径(人每帧的位置)推。两条分支:原版 / 对齐门槛放大到 2 倍(早一点开冲,联机 ai[] 有延迟)。
// /combat_tune {"bee_model":false} 关,回到通用推法
public sealed partial class DodgePlanner
{
    public static bool BeeModel = true;
    const float BeeEarlyAlign = 2f;

    struct BeeStart
    {
        public Vector2 C, V, Aim;
        public int Ai0, Ai1;
        public float Ai2, Life, N725, AlignMul;
        public bool AimFixed, CanSee;
    }
    readonly BeeStart[] _tBee = new BeeStart[MaxThreats];

    void AddBee(NPC npc, Player p, Vector2 half, float alignMul)
    {
        if (_tCount >= MaxThreats) return;
        int k = _tCount;
        _tBoxed[k] = false;
        _tKind[k] = ThreatKind.Bee;
        Player tgt = npc.target >= 0 && npc.target < Main.maxPlayers ? Main.player[npc.target] : null;
        bool fixedAim = tgt != null && tgt.active && !tgt.dead && tgt.whoAmI != p.whoAmI;
        Player who = fixedAim ? tgt : p;
        float n725 = 0f;
        if (npc.position.Y / 16f < Main.worldSurface) n725 += 1f;
        if (!who.ZoneJungle) n725 += 1f;
        if (Main.getGoodWorld) n725 += 0.5f;
        // "看不看得见人":开推时算一次(每条候选每帧都跑一遍射线太贵)。原版用身子下沿往上 30px 那一点
        var eyeAt = new Vector2(npc.position.X + npc.width * 0.5f, npc.position.Y + npc.height * 0.8f - 30f);
        bool see = Collision.CanHit(eyeAt, 1, 1, who.position, who.width, who.height);
        _tBee[k] = new BeeStart
        {
            C = npc.Center, V = npc.velocity, Aim = who.Center, Ai0 = (int)npc.ai[0], Ai1 = (int)npc.ai[1], Ai2 = npc.ai[2],
            Life = npc.lifeMax > 0 ? (float)npc.life / npc.lifeMax : 1f, N725 = n725, AlignMul = alignMul,
            AimFixed = fixedAim, CanSee = see,
        };
        _tHalf[_tCount++] = half;
        SetLegendExtra(k, 0f);
    }

    void FillBee(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        BeeStart b = _tBee[k];
        Vector2 c = b.C, v = b.V;
        int ai0 = b.Ai0, ai1 = b.Ai1;
        float ai2 = b.Ai2, n = b.N725, life = b.Life;
        bool expert = Main.expertMode;
        // 冲刺 / 对齐的参数(按血量,只算一次)
        float dashSpeed = expert ? 16f + (life < 0.75f ? 2f : 0f) + (life < 0.5f ? 2f : 0f) + (life < 0.25f ? 2f : 0f) + (life < 0.1f ? 2f : 0f) : 12f;
        dashSpeed += 7f * n;
        float alignMax = 12f, alignAcc = 0.15f;
        if (expert)
        {
            if (life < 0.75f) { alignMax += 1f; alignAcc += 0.05f; }
            if (life < 0.5f) { alignMax += 1f; alignAcc += 0.05f; }
            if (life < 0.25f) { alignMax += 2f; alignAcc += 0.05f; }
            if (life < 0.1f) { alignMax += 2f; alignAcc += 0.1f; }
        }
        alignMax += 3f * n; alignAcc += 0.5f * n;
        float alignGate = (20f + 20f * n) * b.AlignMul;
        int passPx = 600;
        if (expert) passPx = life < 0.1f ? 300 : life < 0.25f ? 450 : life < 0.5f ? 500 : life < 0.75f ? 550 : 600;
        passPx -= (int)(100f * n);
        float stopEps = 0.1f + (expert && life < 0.5f ? 0.05f : 0f) + (expert && life < 1f / 3f ? 0.05f : 0f) + (expert && life < 0.2f ? 0.05f : 0f);
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            int pi = Math.Min(t - 1, Horizon);
            Vector2 pl = b.AimFixed ? b.Aim : _path[pathBase + pi];
            int dirToPl = pl.X >= c.X ? 1 : -1;
            if (ai0 == 0)
            {
                if ((ai1 & 1) == 0)
                {
                    if (Math.Abs(c.Y - pl.Y) < alignGate)
                    {
                        // 开冲:方向锁定朝"人这一刻的中心"
                        Vector2 d = pl - c;
                        float L = d.Length();
                        v = L > 1f ? d * (dashSpeed / L) : new Vector2(dirToPl * dashSpeed, 0f);
                        ai1++; ai2 = 0f;
                    }
                    else
                    {
                        v.Y += c.Y < pl.Y ? alignAcc : -alignAcc;
                        v.Y = Math.Clamp(v.Y, -alignMax, alignMax);
                        float dx = Math.Abs(c.X - pl.X);
                        if (dx > 600f) v.X += 0.15f * dirToPl;
                        else if (dx < 300f) v.X -= 0.15f * dirToPl;
                        else v.X *= 0.8f;
                        v.X = Math.Clamp(v.X, -16f, 16f);
                    }
                }
                else
                {
                    int dir = v.X < 0f ? -1 : 1;
                    int away = c.X < pl.X ? -1 : 1;   // 原版 num738:人在右边 = -1(往左飞就是背离)
                    bool stop = false;
                    if (dir == away && Math.Abs(c.X - pl.X) > passPx) stop = true;
                    if (Math.Abs(c.Y - pl.Y) > passPx * 1.5f) stop = true;
                    if (stop && ai2 == 0f && n > 0f) v *= 0.5f;
                    if (stop) ai2 = 1f;
                    if (ai2 == 1f)
                    {
                        v *= 0.9f;
                        if (expert && life < 0.5f) v *= 0.9f;
                        if (expert && life < 1f / 3f) v *= 0.9f;
                        if (expert && life < 0.2f) v *= 0.9f;
                        if (n > 0f) v *= 0.7f;
                        if (Math.Abs(v.X) + Math.Abs(v.Y) < stopEps) { ai2 = 0f; ai1++; }
                    }
                }
            }
            else if (ai0 == 1)
            {
                float dist = Vector2.Distance(c, pl);
                if (dist > 400f || !b.CanSee) TwinAccelToward(ref v, pl - c, 14f, 0.1f);
                else v *= 0.9f;
            }
            else if (ai0 == 2)
            {
                Vector2 to = pl + new Vector2(0f, -200f) - c;
                if (to.Length() < 200f) ai0 = 1;
                else TwinAccelToward(ref v, to, 12f, expert ? 0.1f : 0.07f);
            }
            else if (ai0 == 3)
            {
                if (b.CanSee) TwinAccelToward(ref v, pl + new Vector2(0f, -300f) - c, expert ? 6f : 4f, expert ? 0.075f : 0.05f);
                else TwinAccelToward(ref v, pl - c, 14f, n > 0f ? 0.5f : 0.1f);
            }
            // ai0 = -1(下一招还没定)/ 4、5(脱战):按当前速度直线
            c += v;
            dst[off + t] = c;
        }
    }
}
