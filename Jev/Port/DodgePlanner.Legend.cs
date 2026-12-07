using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Sim = AiTerra.PhysicsSimulator;

namespace AiTerra.JevariaCombat;

// ── 【传奇难度的克眼 / 史莱姆王】(12-01 清单 2:11-30 传奇档(FTW+大师)克眼 4 次、史王 2 次全员倒下,
// 走位躲不开克眼冲撞和史王跳砸,一下 100+)。以前这两只走通用 boss 推法:
//   克眼 = BossTracker 学冲刺(匀速 + 正常/提前/延后三条相位分支),下一次冲刺"朝这条候选当时的位置"冲 —— 原版二阶段连冲瞄的是
//          "人现在的位置 − 人速度 × 10"(落后量),而且冲刺时刻是按 ai[] 计时定死的,学出来的时长对不上传奇的 20 px/tick 连冲;
//   史王 = 匀速直线 + 有界转向 + 减速反向,跳起来是抛物线、落地会停,直线外推全错,人站在落点下面也判安全。
// 现在按原版 AI 现推(tML 1.4.4.9 NPC.cs aiStyle 4 / aiStyle 15,逐条核过),每条候选按自己的路径推:
//   克眼:一阶段悬停(头上 200)→ 冲 3 次(速度 6/专家 7/FTW +1,100 帧一冲,40 帧后减速);转二阶段转圈 100+100 帧;
//         二阶段悬停(头上 120)→ 冲 3 次(6.8 ×1.15/×1.3 ×FTW 1.2,90 帧一冲),专家血 < 50% 接着连冲:
//         速度 20(从下面冲上来那次 26)、瞄"人 − 人速度×10(纵向 /4)"、横向为主的改成 45° 斜冲、贴身 200px 内多冲一帧,
//         20 帧冲 + 13 帧减速,连 5 次;FTW 连冲完直接再转圈(ai0=2)。血 < 12% 先到人下面 600 再从下往上冲。
//   史王:地上 vx×0.8、计时每帧 +2(按血量最多 +13),到 0 朝人起跳:第 1、2 下 vy −8 vx +4、第 3 下 −6/+4.5、第 4 下 −13/+3.5;
//         空中朝人加 0.2,横速封顶 3(FTW 6);重力 0.3 封顶 10;人在它脚底下面就穿平台。瞬移(ai1=5)单机知道落点就推到落点。
// 每只两条分支:原版计时 / 计时提前 EarlyShift 帧(联机 ai[] 同步有延迟,别全押一个时刻)。
// 传奇余量:每条克眼/史王威胁额外加 LegendExtra(大师 +6px、FTW +8px,每帧再 +0.25px),史王在空中再加 LegendAirExtra
// 开关(A/B 对比用):/combat_tune {"eye_model":false,"king_model":false,"legend_margin":false}
public sealed partial class DodgePlanner
{
    // 【12-01 测试档实测,默认关余量】传奇档副本、战斗平台1、test_god、每场 60 秒数挨打:
    //   克眼 旧推法 5/3/10/11/9/19 下(平均 9.5);新模型不加余量 13/1/5/1/3(平均 4.6);新模型+余量 7/9/10;只加余量 35/4
    //   史王 旧推法 8/12 下;新模型不加余量 1/7;新模型+余量 15
    // 余量把能躲的候选也判成"会挨打",规划器没得挑,反而更差。模型留着、余量默认关
    public static bool EyeModel = true, KingModel = true, LegendMargin = false;
    // 12-01 下午:场地里不许掉出最底层(任何候选,不只按"下"的)。/combat_tune {"floor_guard":false} 关
    public static bool FloorGuard = true;
    // 联机客户端猜史王瞬移落点(见 AddKing)。/combat_tune {"king_tele_guess":false} 关
    public static bool KingTeleGuess = true;
    static int _kingTeleNpc = -1;
    static uint _kingTeleAt;
    static Vector2 _kingTeleBottom;
    const int EyeEarlyShift = 4, KingEarlyShift = 20;
    const float LegendAirExtra = 10f;

    // 这条威胁额外的余量(px),ThreatMargin / TailCheck 都加上
    readonly float[] _tExtra = new float[MaxThreats];
    readonly float[] _tExtraGrow = new float[MaxThreats];

    float ExtraMargin(int k, int t) => _tExtra[k] + _tExtraGrow[k] * t;

    // 史王瞬移落点(给 Dodge.KingKiteRule 提前跑开用):单机读 localAI[1..2],联机用 AddKing 记下的猜测(被盯玩家开始瞬移时的脚底)
    public static bool KingTeleDest(NPC npc, out Vector2 dest)
    {
        dest = default;
        if (npc == null || !npc.active || npc.ai[1] != 5f) return false;
        if (Main.netMode != NetmodeID.MultiplayerClient && npc.localAI[1] > 0f && npc.localAI[2] > 0f && npc.localAI[1] < Main.maxTilesX * 16f - 16f)
        { dest = new Vector2(npc.localAI[1], npc.localAI[2]); return true; }
        if (!KingTeleGuess) return false;
        if (_kingTeleNpc == npc.whoAmI && _kingTeleAt != 0) { dest = _kingTeleBottom; return true; }
        Player tg = npc.target >= 0 && npc.target < Main.maxPlayers ? Main.player[npc.target] : null;
        if (tg == null || !tg.active) return false;
        _kingTeleNpc = npc.whoAmI; _kingTeleAt = Main.GameUpdateCount; _kingTeleBottom = tg.Bottom;
        dest = _kingTeleBottom;
        return true;
    }

    // 大师/FTW 的固定余量;普通专家 3px
    static float LegendBase() =>
        !LegendMargin ? 0f : (Main.masterMode ? 6f : Main.expertMode ? 3f : 0f) + (Main.getGoodWorld ? 8f : 0f);

    void SetLegendExtra(int k, float add)
    {
        float b = LegendBase();
        _tExtra[k] = b + (LegendMargin ? add : 0f);
        _tExtraGrow[k] = b > 0f ? 0.25f : 0f;
    }

    // ── 克苏鲁之眼 ──
    struct EyeStart
    {
        public Vector2 C, V, Aim, AimVel, PV0;
        public int Ai0, Ai1, Ai3;
        public float Ai2, Life;
        public bool AimFixed;
    }
    readonly EyeStart[] _tEye = new EyeStart[MaxThreats];

    void AddEye(NPC npc, Player p, Vector2 half, int shift)
    {
        if (_tCount >= MaxThreats) return;
        int k = _tCount;
        _tBoxed[k] = false;
        _tKind[k] = ThreatKind.Eye;
        Player tgt = npc.target >= 0 && npc.target < Main.maxPlayers ? Main.player[npc.target] : null;
        bool fixedAim = tgt != null && tgt.active && !tgt.dead && tgt.whoAmI != p.whoAmI;
        var e = new EyeStart
        {
            C = npc.Center, V = npc.velocity, Ai0 = (int)npc.ai[0], Ai1 = (int)npc.ai[1], Ai2 = npc.ai[2], Ai3 = (int)npc.ai[3],
            Life = npc.lifeMax > 0 ? (float)npc.life / npc.lifeMax : 1f,
            AimFixed = fixedAim, Aim = fixedAim ? tgt.Center : p.Center, AimVel = fixedAim ? tgt.velocity : p.velocity, PV0 = p.velocity,
        };
        // 计时提前分支:各段计时往前挪 shift 帧(转圈段用 ai1、其余用 ai2)
        if (shift > 0)
        {
            if (e.Ai0 == 1 || e.Ai0 == 2) e.Ai1 += shift;
            else if (e.Ai1 != 3) e.Ai2 += shift;
        }
        _tEye[k] = e;
        _tHalf[_tCount++] = half;
        SetLegendExtra(k, 0f);
    }

    static void EyeHover(ref Vector2 v, Vector2 to, float speed, float acc) => TwinAccelToward(ref v, to, speed, acc);

    static void ZeroSmall(ref Vector2 v)
    {
        if (v.X > -0.1f && v.X < 0.1f) v.X = 0f;
        if (v.Y > -0.1f && v.Y < 0.1f) v.Y = 0f;
    }

    void FillEye(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        EyeStart e = _tEye[k];
        Vector2 c = e.C, v = e.V;
        int ai0 = e.Ai0, ai1 = e.Ai1, ai3 = e.Ai3;
        float ai2 = e.Ai2;
        bool expert = Main.expertMode, ftw = Main.getGoodWorld;
        bool flag2 = expert && e.Life < 0.12f, flag3 = expert && e.Life < 0.04f;
        float num4 = flag3 ? 10f : 20f;
        dst[off] = c;
        for (int t = 1; t < len; t++)
        {
            int pi = Math.Min(t - 1, Horizon);
            Vector2 pl = e.AimFixed ? e.Aim : _path[pathBase + pi];
            Vector2 pv = e.AimFixed ? e.AimVel : pi >= 1 ? _path[pathBase + pi] - _path[pathBase + pi - 1] : e.PV0;
            if (ai0 == 0)
            {
                if (ai1 == 0)
                {
                    float spd = (expert ? 7f : 5f) + (ftw ? 1f : 0f), acc = (expert ? 0.15f : 0.04f) + (ftw ? 0.05f : 0f);
                    EyeHover(ref v, pl + new Vector2(0f, -200f) - c, spd, acc);
                    ai2 += 1f;
                    if (ai2 >= (expert ? 210f : 600f)) { ai1 = 1; ai2 = 0f; ai3 = 0; }
                }
                else if (ai1 == 1)
                {
                    float ds = (expert ? 7f : 6f) + (ftw ? 1f : 0f);
                    Vector2 d = pl - c; float l = d.Length();
                    if (l > 0.01f) v = d * (ds / l);
                    ai1 = 2;
                }
                else if (ai1 == 2)
                {
                    ai2 += 1f;
                    if (ai2 >= 40f) { v *= 0.98f; if (expert) v *= 0.985f; if (ftw) v *= 0.99f; ZeroSmall(ref v); }
                    float cyc = (expert ? 100f : 150f) - (ftw ? 15f : 0f);
                    if (ai2 >= cyc)
                    {
                        ai3++; ai2 = 0f;
                        if (ai3 >= 3) { ai1 = 0; ai3 = 0; } else ai1 = 1;
                    }
                }
            }
            else if (ai0 == 1 || ai0 == 2)
            {
                // 转圈变身:减速,100 帧一段
                ai1++;
                if (ai1 >= 100)
                {
                    if (ai3 == 1) { ai3 = 0; ai1 = 0; }
                    else { ai0++; ai1 = 0; if (ai0 == 3) ai2 = 0f; }
                }
                v *= 0.98f; ZeroSmall(ref v);
            }
            else
            {
                if (ai1 == 0 && flag2) ai1 = 5;
                if (ai1 == 0)
                {
                    Vector2 to = pl + new Vector2(0f, -120f) - c;
                    float dist = to.Length(), spd = 6f, acc = 0.07f;
                    if (expert && dist > 400f) { spd += 1f; acc += 0.05f; if (dist > 600f) { spd += 1f; acc += 0.05f; if (dist > 800f) { spd += 1f; acc += 0.05f; } } }
                    if (ftw) { spd += 1f; acc += 0.1f; }
                    EyeHover(ref v, to, spd, acc);
                    ai2 += 1f;
                    if (ai2 >= 200f) { ai1 = expert && e.Life < 0.35f ? 3 : 1; ai2 = 0f; ai3 = 0; }
                    if (expert && flag3) { ai1 = 3; ai2 = 0f; ai3 -= 1000; }
                }
                else if (ai1 == 1)
                {
                    float ds = 6.8f;
                    if (expert && ai3 == 1) ds *= 1.15f;
                    if (expert && ai3 == 2) ds *= 1.3f;
                    if (ftw) ds *= 1.2f;
                    Vector2 d = pl - c; float l = d.Length();
                    if (l > 0.01f) v = d * (ds / l);
                    ai1 = 2;
                }
                else if (ai1 == 2)
                {
                    ai2 += 1f;
                    if (ai2 >= (expert ? 50f : 40f)) { v *= 0.97f; if (expert) v *= 0.98f; ZeroSmall(ref v); }
                    if (ai2 >= (expert ? 90f : 130f))
                    {
                        ai3++; ai2 = 0f;
                        if (ai3 >= 3)
                        {
                            ai1 = 0; ai3 = 0;
                            if (expert && e.Life < 0.5f) { ai1 = 3; ai3 += 2; }   // 原版 +rand(1..3),取中间
                        }
                        else ai1 = 1;
                    }
                }
                else if (ai1 == 3)
                {
                    if (ai3 == 4 && flag2 && c.Y > pl.Y) { ai1 = 0; ai2 = 0f; ai3 = 0; }
                    else
                    {
                        // 连冲:瞄"人 − 人速度×10"(纵向 /4),速度 20;从下面冲上来那次(ai2 = −1)×4 落后、26
                        float speed = 20f, lead = 10f;
                        if (ai2 == -1f && !flag3) { lead *= 4f; speed *= 1.3f; }
                        if (flag3) lead *= 2f;
                        float dx = pl.X - c.X - pv.X * lead, dy = pl.Y - c.Y - pv.Y * lead / 4f;
                        float d0 = MathF.Sqrt(dx * dx + dy * dy);
                        if (d0 > 0.01f) { v.X = dx * speed / d0; v.Y = dy * speed / d0; }
                        if (!flag3)
                        {
                            if (d0 < 100f)
                            {
                                if (MathF.Abs(v.X) > MathF.Abs(v.Y))
                                {
                                    float ax = MathF.Abs(v.X), ay = MathF.Abs(v.Y);
                                    if (c.X > pl.X) ay = -ay;
                                    if (c.Y > pl.Y) ax = -ax;
                                    v.X = ay; v.Y = ax;
                                }
                            }
                            else if (MathF.Abs(v.X) > MathF.Abs(v.Y))
                            {
                                float a = (MathF.Abs(v.X) + MathF.Abs(v.Y)) / 2f;
                                v.X = c.X > pl.X ? -a : a;
                                v.Y = c.Y > pl.Y ? -a : a;
                            }
                        }
                        ai1 = 4;
                    }
                }
                else if (ai1 == 4)
                {
                    ai2 += 1f;
                    if (ai2 == num4 && Vector2.Distance(c, pl) < 200f) ai2 -= 1f;
                    if (ai2 >= num4) { v *= 0.95f; ZeroSmall(ref v); }
                    if (ai2 >= num4 + 13f)
                    {
                        ai3++; ai2 = 0f;
                        if (ai3 >= 5)
                        {
                            ai1 = 0; ai3 = 0;
                            if (ftw) { ai0 = 2; ai1 = 0; ai2 = 0f; ai3 = 1; }   // FTW 连冲完再转圈(看得见人时;这里按看得见)
                        }
                        else ai1 = 3;
                    }
                }
                else if (ai1 == 5)
                {
                    EyeHover(ref v, pl + new Vector2(0f, 600f) - c, 9f, 0.3f);
                    ai2 += 1f;
                    if (ai2 >= 70f) { ai1 = 3; ai2 = -1f; ai3 = -1; }
                }
                if (flag3 && ai1 == 5) ai1 = 3;
            }
            c += v;
            dst[off + t] = c;
        }
    }

    // ── 史莱姆王 ──
    struct KingStart
    {
        public Vector2 C, V, Half;
        public float Ai0, Life;
        public int Ai1, Dir;
        public bool TeleKnown;
        public Vector2 TeleBottom;
    }
    readonly KingStart[] _tKing = new KingStart[MaxThreats];

    void AddKing(NPC npc, Vector2 half, int shift)
    {
        if (_tCount >= MaxThreats) return;
        int k = _tCount;
        _tBoxed[k] = false;
        _tKind[k] = ThreatKind.King;
        var s = new KingStart
        {
            C = npc.Center, V = npc.velocity, Half = half, Ai0 = npc.ai[0] + shift, Ai1 = (int)npc.ai[1],
            Life = npc.lifeMax > 0 ? (float)npc.life / npc.lifeMax : 1f, Dir = npc.direction >= 0 ? 1 : -1,
        };
        // 瞬移落点:只有服务器(单机)知道(localAI 不同步给联机客户端)
        if (s.Ai1 == 5 && Main.netMode != NetmodeID.MultiplayerClient && npc.localAI[1] > 0f && npc.localAI[2] > 0f
            && npc.localAI[1] < Main.maxTilesX * 16f - 16f)
        {
            s.TeleKnown = true;
            s.TeleBottom = new Vector2(npc.localAI[1], npc.localAI[2]);
        }
        // 12-01 下午:联机客户端拿不到 localAI。原版:人离太久(localAI0 ≥ 360)瞬移到被盯玩家脚下;否则落在他左右 7~10 格的地面上。
        // 看到它刚开始瞬移(ai1 变 5)那一刻记下被盯玩家的脚底,按"落在他脚下"推(保守:规划器会横着让开 1 个身位以上)
        else if (s.Ai1 == 5 && KingTeleGuess)
        {
            if (_kingTeleNpc != npc.whoAmI || _kingTeleAt == 0 || Main.GameUpdateCount - _kingTeleAt > 150)
            {
                Player tg = npc.target >= 0 && npc.target < Main.maxPlayers ? Main.player[npc.target] : null;
                _kingTeleNpc = npc.whoAmI; _kingTeleAt = Main.GameUpdateCount;
                _kingTeleBottom = tg != null && tg.active ? tg.Bottom : npc.Bottom;
            }
            s.TeleKnown = true;
            s.TeleBottom = _kingTeleBottom;
        }
        if (s.Ai1 != 5 && _kingTeleNpc == npc.whoAmI) _kingTeleAt = 0;
        _tKing[k] = s;
        _tHalf[_tCount++] = half;
        SetLegendExtra(k, npc.velocity.Y != 0f ? LegendAirExtra : 0f);
    }

    // 地上每帧计时加多少(原版 aiStyle 15:2 + 血 < 80% +1、< 60% +1、< 40% +2、< 20% +3、< 10% +4)
    static float KingTick(float life) =>
        2f + (life < 0.8f ? 1f : 0f) + (life < 0.6f ? 1f : 0f) + (life < 0.4f ? 2f : 0f) + (life < 0.2f ? 3f : 0f) + (life < 0.1f ? 4f : 0f);

    static void KingStep(ref KingStart q, Vector2 player)
    {
        bool grounded = q.V.Y == 0f;
        bool busy = false;   // 瞬移那两段(原版 flag7):不起跳
        if (q.Ai1 == 5)
        {
            busy = true;
            q.Ai0 += 1f;
            if (q.Ai0 >= 60f && q.TeleKnown)
            {
                q.C = new Vector2(q.TeleBottom.X, q.TeleBottom.Y - q.Half.Y);
                q.V = Vector2.Zero;
                q.Ai1 = 6; q.Ai0 = 0f;
            }
        }
        else if (q.Ai1 == 6)
        {
            busy = true;
            q.Ai0 += 1f;
            if (q.Ai0 >= 30f) { q.Ai1 = 0; q.Ai0 = 0f; }
        }
        if (grounded)
        {
            q.V.X *= 0.8f;
            if (q.V.X > -0.1f && q.V.X < 0.1f) q.V.X = 0f;
            if (!busy)
            {
                q.Ai0 += KingTick(q.Life);
                if (q.Ai0 >= 0f)
                {
                    q.Dir = player.X < q.C.X ? -1 : 1;   // 原版起跳前 TargetClosest
                    if (q.Ai1 == 3) { q.V.Y = -13f; q.V.X += 3.5f * q.Dir; q.Ai0 = -200f; q.Ai1 = 0; }
                    else if (q.Ai1 == 2) { q.V.Y = -6f; q.V.X += 4.5f * q.Dir; q.Ai0 = -120f; q.Ai1++; }
                    else { q.V.Y = -8f; q.V.X += 4f * q.Dir; q.Ai0 = -120f; q.Ai1++; }
                }
            }
        }
        else
        {
            float cap = Main.getGoodWorld ? 6f : 3f;
            if (q.Dir == 1 && q.V.X < cap || q.Dir == -1 && q.V.X > -cap)
            {
                if (q.Dir == -1 && q.V.X < 0.1f || q.Dir == 1 && q.V.X > -0.1f) q.V.X += 0.2f * q.Dir;
                else q.V.X *= 0.93f;
            }
        }
        if (q.Ai1 != 5 || q.Ai0 < 60f)
        {
            q.V.Y += QueenGravity;
            if (q.V.Y > QueenMaxFall) q.V.Y = QueenMaxFall;
        }
        float b0 = q.C.Y + q.Half.Y;
        q.C += q.V;
        if (q.V.Y > 0f)
        {
            // 原版 Collision_DecideFallThroughPlatforms:目标玩家的头顶比它脚底低就穿平台
            bool fall = player.Y - Sim.PlayerH * 0.5f > b0;
            if (QueenGround(q.C.X - q.Half.X, q.C.X + q.Half.X, b0, b0 + q.V.Y, fall, out float gy))
            {
                q.C.Y = gy - q.Half.Y;
                q.V.Y = 0f;
            }
        }
    }

    void FillKing(int k, int pathBase, Vector2[] dst, int off, int len)
    {
        KingStart q = _tKing[k];
        dst[off] = q.C;
        for (int t = 1; t < len; t++)
        {
            KingStep(ref q, _path[pathBase + Math.Min(t - 1, Horizon)]);
            dst[off + t] = q.C;
        }
    }

    // 12-01 下午的开关/参数:/combat_tune {"floor_guard":false,"box_floor_frac":0.5,...}
    static readonly System.Collections.Generic.List<(string key, Func<bool> get, Action<bool> set)> _legendBools = new()
    {
        ("floor_guard", () => FloorGuard, v => FloorGuard = v),
        ("eye_kite", () => global::AiTerra.Dodge.EyeKite, v => global::AiTerra.Dodge.EyeKite = v),
        ("king_kite", () => global::AiTerra.Dodge.KingKite, v => global::AiTerra.Dodge.KingKite = v),
        ("king_tele_guess", () => KingTeleGuess, v => KingTeleGuess = v),
        ("bee_model", () => BeeModel, v => BeeModel = v),   // 12-01 蜂王按原版 AI 现推(DodgePlanner.Bee.cs)
        ("bee_jungle", () => global::AiTerra.Dodge.BeeJungleBack, v => global::AiTerra.Dodge.BeeJungleBack = v),   // 12-01 蜂王战出了丛林往回走
        ("bee_hop", () => global::AiTerra.Dodge.BeeHop, v => global::AiTerra.Dodge.BeeHop = v),   // 12-01 蜂王冲撞姿态骑鞍跳
    };
    static readonly System.Collections.Generic.List<(string key, Func<float> get, Action<float> set)> _legendNums = new()
    {
        ("box_floor_frac", () => global::AiTerra.Arena.BoxFloorFrac, v => global::AiTerra.Arena.BoxFloorFrac = v),
        ("eye_kite_w", () => global::AiTerra.Dodge.EyeKiteWeight, v => global::AiTerra.Dodge.EyeKiteWeight = v),
        ("eye_turn", () => global::AiTerra.Dodge.EyeTurnCells, v => global::AiTerra.Dodge.EyeTurnCells = v),
        ("eye_hover_turn", () => global::AiTerra.Dodge.EyeHoverTurnCells, v => global::AiTerra.Dodge.EyeHoverTurnCells = v),
        ("eye_spin_near", () => global::AiTerra.Dodge.EyeSpinNearCells, v => global::AiTerra.Dodge.EyeSpinNearCells = v),
        ("king_kite_w", () => global::AiTerra.Dodge.KingKiteWeight, v => global::AiTerra.Dodge.KingKiteWeight = v),
        ("king_gap", () => global::AiTerra.Dodge.KingGapCells, v => global::AiTerra.Dodge.KingGapCells = v),
        ("king_reach", () => global::AiTerra.Dodge.KingReachCells, v => global::AiTerra.Dodge.KingReachCells = v),
    };
    public static void LegendBool(string key, Func<bool> get, Action<bool> set) => _legendBools.Add((key, get, set));
    public static void LegendNum(string key, Func<float> get, Action<float> set) => _legendNums.Add((key, get, set));

    public static void LegendTune(string ct)
    {
        if (string.IsNullOrEmpty(ct)) return;
        foreach (var (k, _, set) in _legendBools)
        {
            if (ct.Contains("\"" + k + "\":false")) set(false);
            if (ct.Contains("\"" + k + "\":true")) set(true);
        }
        foreach (var (k, _, set) in _legendNums)
        {
            var m = System.Text.RegularExpressions.Regex.Match(ct, "\"" + k + "\":(-?[0-9.]+)");
            if (m.Success && float.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f)) set(f);
        }
    }

    // 给 /combat_tune 回包看
    public static string LegendJson()
    {
        var ic = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"eye_model\":").Append(EyeModel ? "true" : "false").Append(",\"king_model\":").Append(KingModel ? "true" : "false")
          .Append(",\"legend_margin\":").Append(LegendMargin ? "true" : "false").Append(",\"legend_base_px\":").Append(LegendBase().ToString("0.#", ic));
        foreach (var (k, get, _) in _legendBools) sb.Append(",\"").Append(k).Append("\":").Append(get() ? "true" : "false");
        foreach (var (k, get, _) in _legendNums) sb.Append(",\"").Append(k).Append("\":").Append(get().ToString("0.###", ic));
        sb.Append(",\"rules\":").Append(global::AiTerra.Dodge.LegendRulesJson());
        return sb.Append('}').ToString();
    }
}
