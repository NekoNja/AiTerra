using System;

namespace AiTerra.Nav.Core
{
    // 蜜蜂坐骑的物理(原版 Mount.Hover,11-16 IL 核对 + Test2/联机逐帧实测)。跳跃表的骑蜂原语和骑蜂巡航共用这一份
    public static class BeePhysics
    {
        static double Slow(NavProfile p) => p.RunSlowdown > 0f ? p.RunSlowdown : 0.2;

        // 空中横向一帧:跑速上限 BeeRun、加速 BeeAccel;反向按先减 runSlowdown;不按或过了上限按空气阻力(runSlowdown/2)减。
        // tired = 疲劳比例 0~1(飞行时间用完以后每帧涨,原版 get_RunSpeed:飞着 runSpeed + 4×(1-疲劳)),横速上限跟着从 6 掉到 2
        public static double StepX(NavProfile p, double vx, int steer, double tired = 0)
        {
            double a = p.BeeAccel, top = p.BeeRun - 4 * tired, slow = Slow(p);
            if (steer != 0 && vx * steer < top)
            {
                if (vx * steer < -slow) vx += steer * slow;
                return vx + steer * a;
            }
            double air = slow * 0.5;
            if (Math.Abs(vx) <= air) return 0;
            return vx - Math.Sign(vx) * air;
        }

        // 竖直一帧。onGround = 这一帧开始时还站在地上(起跳那帧还会加重力);jumpLeft = 原版跳跃计数(地上新按下给 BeeJumpTicks,
        // 按着每帧先写 -jumpSpeed 再减一,松开清零)。空中:按跳 vy -= a 上限 -BeeRiseCap;按下 vy += a 上限 BeeFallCap;
        // 都不按往 -0.001 收(悬停);最后往 [up,dn] 收 a
        // 疲劳 tired(Mount.Hover IL):不按键时往 4×疲劳 收(越累越往下沉);按跳上限 -(2+6×(1-疲劳)),累满了按跳也不升
        // fresh = 这一帧是新按下的跳(上一帧没按):原版地上起跳要新按下,一直按着落地不会再起飞
        public static double StepY(NavProfile p, bool onGround, bool held, bool down, double vy, ref int jumpLeft, double tired = 0, bool fresh = true)
        {
            double a = p.BeeAccel;
            if (!held) jumpLeft = 0;
            if (held && onGround && fresh && jumpLeft == 0) { vy = -p.BeeJumpSpeed; jumpLeft = p.BeeJumpTicks; }
            else if (held && jumpLeft > 0) { vy = -p.BeeJumpSpeed; jumpLeft--; }
            if (onGround) return Math.Min(vy + p.Gravity / p.FallMult, p.MaxFallSpeed / p.FallMult);   // 悬停坐骑不走羽落分支,用原重力
            double rest = tired > 0 ? 4 * tired : -0.001;
            double up = rest, dn = rest;
            if (held && tired < 1) { up = -(p.BeeRiseCap - 6 * tired); vy -= a; }
            else if (down) { vy += a; dn = p.BeeFallCap; }
            if (vy < up) vy = up - vy < a ? up : vy + a;
            else if (vy > dn) vy = vy - dn < a ? dn : vy - a;
            return vy;
        }

        // 反向刹车每帧掉多少、以横速 v 刹停要滑多远
        public static double BrakeDecel(NavProfile p) => Slow(p) + p.BeeAccel;
        public static double BrakeDistance(NavProfile p, double v) => v <= 0 ? 0 : v * v / (2 * BrakeDecel(p)) + v / 2;
    }

    // 【骑蜂巡航】(11-16 主播:"坐骑只飞了一小段,按道理可以飞很远")。以前骑蜂只有跳跃表里的一条边(最多 48 列、落地就下坐骑)。
    // 现在走廊里前面的航点够远就骑蜂整段飞:骑上 → 起飞 → 离地保持 MinClear~MaxClear 行平飞(悬停不掉,按跳升、按下降)、前面有挡就升 →
    // 到点反向刹车 → 按下落地 → 下坐骑。飞行时间 320 帧,之后越飞越累,一段飞到疲劳 MaxTired 为止,远的分几段飞。
    // 控制规则仿真和执行共用(Next/Keys),执行时按人的真实位置速度闭环
    public enum BeePhase : byte { Climb, Level, Brake, Drop }

    public static class BeeCruiseSim
    {
        // 离脚下地面保持的行数:低于 MinClear 就升,高于 MaxClear 就降
        // 贴低一点飞(11-16 实测离地 3~7 行时最后降落要 40 帧:蜜蜂往下是每帧 0.16 一点点加速的)
        public const int MinClear = 2, MaxClear = 4;
        // 扫帚这类快的(11-20):离地 3~7 行,地面起伏来得及升
        static int MinC(NavProfile pb) => pb.BeeTireless ? 3 : MinClear;
        static int MaxC(NavProfile pb) => pb.BeeTireless ? 7 : MaxClear;
        // 往前看:刹车距离再多这么多像素,至少 LookMin
        const double LookSlack = 3 * NavUnits.TilePx, LookMin = 6 * NavUnits.TilePx;
        public const double StopVx = 0.3, BrakeMargin = 8;
        // 一段最多飞这么多帧(飞行时间 320,留点余量不进疲劳)
        // 一段最多飞到疲劳这么多(0~1)为止:飞行时间 320 帧用完以后越飞越累,横速 6→2、上升变弱(累满不能升、往下沉)。
        // 85% 时横速 2.6、还升得动;一段一共能飞约 10 秒(主播 11-16:"蜜蜂可以飞 10 秒,为什么寻路只飞 2 秒")
        public const double MaxTired = 0.85;

        static int Row(double px) => (int)Math.Floor(px / NavUnits.TilePx);

        static bool Blocks(in NavCell c) =>
            c.Has(NavCellFlags.Solid | NavCellFlags.Unknown | NavCellFlags.Lava | NavCellFlags.Hazard | NavCellFlags.Honey);

        static bool BoxBlocked(Func<int, int, NavCell> cell, NavProfile pb, double left, double top)
        {
            int x0 = (int)Math.Floor(left / NavUnits.TilePx), x1 = (int)Math.Floor((left + pb.WidthPx - 1e-6) / NavUnits.TilePx);
            int y0 = Row(top), y1 = Row(top + pb.HeightPx - 1e-6);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    if (Blocks(cell(x, y))) return true;
            return false;
        }

        // 往前 look 像素之内(半格一探)按当前高度会不会撞
        public static bool Ahead(Func<int, int, NavCell> cell, NavProfile pb, double left, double top, int dir, double look)
        {
            for (double d = 8; d <= look; d += 8)
                if (BoxBlocked(cell, pb, left + dir * d, top)) return true;
            return false;
        }

        // 脚下到第一层能托人的格有几行(最多看 limit 行,没有返回 limit+1)
        public static int Clearance(Func<int, int, NavCell> cell, NavProfile pb, double left, double top, int limit = 24)
        {
            int feet = Row(top + pb.HeightPx - 1e-6);
            int x0 = (int)Math.Floor(left / NavUnits.TilePx), x1 = (int)Math.Floor((left + pb.WidthPx - 1e-6) / NavUnits.TilePx);
            for (int k = 1; k <= limit; k++)
                for (int x = x0; x <= x1; x++)
                {
                    var c = cell(x, feet + k);
                    // 扫帚这类一律穿平台:平台托不住,只认实心(11-20)
                    if (!pb.BeePlatThrough && c.IsSupport || Blocks(c)) return k - 1;
                }
            return limit + 1;
        }

        // 头顶紧挨着有挡(按跳也升不上去)
        static bool Capped(Func<int, int, NavCell> cell, NavProfile pb, double left, double top) =>
            BoxBlocked(cell, pb, left, top - 2) && !BoxBlocked(cell, pb, left, top);

        public static BeePhase Next(BeePhase phase, double left, double top, double vx, double vy, int dir, double targetX, NavProfile pb, Func<int, int, NavCell> cell)
        {
            if (phase is BeePhase.Climb or BeePhase.Level)
            {
                double cx = left + pb.WidthPx / 2.0;
                if (dir * (targetX - cx) <= BeePhysics.BrakeDistance(pb, vx * dir) + BrakeMargin) phase = BeePhase.Brake;
                else
                {
                    // 正往下落、离地不够刹住(按跳每帧减 2a)也算太低,提前升(11-16 实测平飞往下冲 4.5 碰了地)
                    int clear = Clearance(cell, pb, left, top);
                    bool falling = vy > 0 && clear * NavUnits.TilePx < vy * vy / (4 * pb.BeeAccel) + NavUnits.TilePx;
                    phase = clear >= MinC(pb) && !falling ? BeePhase.Level : BeePhase.Climb;
                }
            }
            if (phase == BeePhase.Brake && vx * dir <= StopVx) phase = BeePhase.Drop;
            return phase;
        }

        // 降落时让平台接住(原版 Collision.TileCollision:按着下、下落 ≤1 才穿平台,快于 1 或没按下都会被接住,11-16 IL 核对):
        // 脚下紧挨着一层平台、这一帧就要碰上、下落又不到 1.2 时松开下键,保证落在第一层平台上(仿真同一条)
        public static bool CatchPlatform(Func<int, int, NavCell> cell, NavProfile pb, double left, double top, double vy)
        {
            if (vy > 1.2 || pb.BeePlatThrough) return false;
            double bottom = top + pb.HeightPx;
            int feet = Row(bottom - 1e-6);
            if ((feet + 1) * NavUnits.TilePx - bottom > vy + 0.5) return false;
            int x0 = (int)Math.Floor(left / NavUnits.TilePx), x1 = (int)Math.Floor((left + pb.WidthPx - 1e-6) / NavUnits.TilePx);
            for (int x = x0; x <= x1; x++)
                if (cell(x, feet + 1).Has(NavCellFlags.PlatTop)) return true;
            return false;
        }

        // 【扫帚这类在平台上下坐骑】(11-20):原版这几只坐骑一律穿平台,落不到平台上;降落时脚下紧挨着平台(这一帧就要穿过去)
        // 就下坐骑,没骑的人不按下会被平台接住。主播家、战斗平台、长桥都是平台地板,不这样落点全是"站不住"
        public static bool PlatLand(Func<int, int, NavCell> cell, NavProfile pb, double left, double top, double vy)
        {
            if (!pb.BeePlatThrough || vy < -0.01) return false;
            double bottom = top + pb.HeightPx;
            int feet = Row(bottom - 1e-6);
            if ((feet + 1) * NavUnits.TilePx - bottom > Math.Max(0, vy) + 0.5) return false;
            int x0 = (int)Math.Floor(left / NavUnits.TilePx), x1 = (int)Math.Floor((left + pb.WidthPx - 1e-6) / NavUnits.TilePx);
            for (int x = x0; x <= x1; x++)
                if (cell(x, feet + 1).Has(NavCellFlags.PlatTop) && !cell(x, feet + 1).Has(NavCellFlags.Solid)) return true;
            return false;
        }

        // 起飞以后在 Climb/Level 阶段站到了地上(平飞时碰了地):这一帧松开跳
        public static bool TouchedDown(bool onGround, BeePhase phase) => onGround && phase is BeePhase.Climb or BeePhase.Level;

        // (按跳, 按下, 方向)
        public static (bool Jump, bool Down, int Steer) Keys(BeePhase phase, double left, double top, double vx, double vy, int dir, NavProfile pb, Func<int, int, NavCell> cell)
        {
            switch (phase)
            {
                case BeePhase.Climb:
                    // 离地太近:先升,一直按着方向(撞到坡只是横速清零,贴着坡斜着往上升;11-16 以前前面有挡就停下横移,爬坡走走停停把飞行时间耗光)
                    return (true, false, dir);
                case BeePhase.Level:
                {
                    // 扫帚这类(BeeTireless)横速 7.75~9:往上加速只有 0.16,升 5 行要 30 帧、横着已经过去 17 格,多看 |vx|×15 像素(11-20)
                    double look = Math.Max(LookMin, BeePhysics.BrakeDistance(pb, Math.Abs(vx)) + LookSlack + (pb.BeeTireless ? Math.Abs(vx) * 15 : 0));
                    if (Ahead(cell, pb, left, top, dir, look))
                        // 前面有挡:升过去;顶着头升不动就往下钻(前面让开以后再升回来)
                        return Capped(cell, pb, left, top) ? (false, true, dir) : (true, false, dir);
                    int clear = Clearance(cell, pb, left, top);
                    // 往下降只降慢的(下落 1.5 以下),快了松开让它自己收
                    if (clear > MaxC(pb) && vy < 1.5 && !Ahead(cell, pb, left, top + NavUnits.TilePx, dir, look)) return (false, true, dir);
                    return (false, false, dir);
                }
                // 刹车时顺便往下降(离地还有 2 行以上),落地前少悬着降那几十帧
                case BeePhase.Brake: return (false, Clearance(cell, pb, left, top) >= 2 && !CatchPlatform(cell, pb, left, top, vy), vx * dir > StopVx ? -dir : 0);
                default: return (false, !CatchPlatform(cell, pb, left, top, vy), 0);
            }
        }

        // 从站着的碰撞箱(没骑时的 left/top)骑蜂朝 dir 飞,刹停在 targetX(人中心像素)上方再按下落地。
        // 成了返回计划(落点站位,按没骑的身体算站不站得住);路上碰挡、落点站不住、超过 MaxFlyTicks 返回 null
        // needTakeoff:落点要留得出骑蜂的空间(骑上高一格),落地后能接着起飞。不是终点的那几段要(11-17 联机:落在头顶有东西的地方,
        // 下一段全报 mount_blocked,改成从湖底下挖 135 条边的隧道)
        public static CruisePlan Plan(in GridOverlay w, NavProfile p, double left, double top, int dir, double targetX, ref bool sawUnknown, out string why, bool needTakeoff = false)
        {
            why = "";
            if (!p.HasBee || dir == 0) { why = "no_bee"; return null; }
            var pb = p with { HeightPx = p.BeeHeightPx };
            var grid = w;
            NavCell Cell(int x, int y) => grid[x, y];
            double feetPx = top + p.HeightPx;
            top = feetPx - pb.HeightPx;
            if (BoxBlocked(Cell, pb, left, top)) { why = "mount_blocked"; return null; }
            double vx = 0, vy = 0, minTop = top, maxSpeed = 0;
            int jumpLeft = 0, stall = 0, flyLeft = p.BeeFlyTicks;
            double fatigue = 0, fatigueMax = Math.Max(1, p.BeeFatigueMax);
            bool onGround = true;
            var phase = BeePhase.Climb;
            double bestDist = double.MaxValue;
            bool prevJump = false;
            for (int t = 1; t <= 2000; t++)
            {
                phase = t == 1 ? BeePhase.Climb : Next(phase, left, top, vx, vy, dir, targetX, pb, Cell);
                var (jump, down, steer) = Keys(phase, left, top, vx, vy, dir, pb, Cell);
                if (t == 1) jump = true;
                // 平飞中碰到地:松开一帧,下一帧新按下才起得来(执行层同一条,BeeCruiseFlight)
                else if (TouchedDown(onGround, phase)) jump = false;
                bool fresh = !prevJump;
                prevJump = jump;
                // 飞着(在空中)每帧先扣飞行时间,扣完涨疲劳(原版 Mount.Hover)
                // 扫帚/UFO/猪鲨坐骑/海盗船(BeeTireless):原版 DoesHoverIgnoresFatigue,不扣不累
                if (!onGround && !p.BeeTireless) { if (flyLeft > 0) flyLeft--; else fatigue = Math.Min(fatigueMax, fatigue + p.BeeFatigueRate); }
                double tired = fatigue / fatigueMax;
                vx = BeePhysics.StepX(pb, vx, steer, tired);
                vy = BeePhysics.StepY(pb, onGround, jump, down, vy, ref jumpLeft, tired, fresh);
                // 原版:按着下、下落 ≤1 才穿平台(降落时 CatchPlatform 会在碰上那帧松开下键)
                bool through = p.BeePlatThrough || down && vy <= 1;
                bool floor;
                // 扫帚这类穿平台:降落时脚下正好是平台就在它上面下坐骑,人(没骑)落在平台上(执行层 BeeCruiseFlight 同一条)
                if (phase == BeePhase.Drop && PlatLand(Cell, pb, left, top, vy))
                {
                    top = (Row(top + pb.HeightPx - 1e-6) + 1) * NavUnits.TilePx - pb.HeightPx;
                    vy = 0; floor = true;
                }
                else if (!GrappleSim.Move(w, pb, ref left, ref top, ref vx, ref vy, out floor, ref sawUnknown, through))
                { why = $"{(sawUnknown ? "unknown" : "hazard")} t={t} {phase} {At(left, top, pb)}"; return null; }
                onGround = floor && vy == 0;
                maxSpeed = Math.Max(maxSpeed, Math.Abs(vx));
                minTop = Math.Min(minTop, top);
                if (tired > MaxTired) { why = $"tired t={t} {phase} {At(left, top, pb)}"; return null; }
                // 原地打转(升不上去也过不去):40 帧离目标没近就算过不去
                double dist = dir * (targetX - (left + pb.WidthPx / 2.0));
                if (dist < bestDist - 1) { bestDist = dist; stall = 0; }
                else if (phase is BeePhase.Climb or BeePhase.Level && ++stall > 40) { why = $"stuck t={t} {phase} {At(left, top, pb)}"; return null; }
                if (!floor || t < 3 || phase is BeePhase.Climb or BeePhase.Level) continue;

                // 落地:下坐骑(脚不动)。刹车时一边降,落地时可能还有横速:地上按没骑的身体刹停,再对到最近的整列
                int row = Row(top + pb.HeightPx - 1e-6);
                top = top + pb.HeightPx - p.HeightPx;
                int brake = 0;
                double bv = vx, gslow = (p.RunSlowdown > 0f ? p.RunSlowdown : 0.2) + p.RunAcceleration;
                while (Math.Abs(bv) > 0.01 && brake < 120)
                {
                    bv = Math.Abs(bv) <= gslow ? 0 : bv - Math.Sign(bv) * gslow;
                    double vv = bv, vz = 0;
                    if (!GrappleSim.Move(w, p, ref left, ref top, ref vv, ref vz, out _, ref sawUnknown)) { why = "brake_hazard"; return null; }
                    if (vv == 0) bv = 0;
                    brake++;
                }
                t += brake;
                double slack = p.BodyCols * NavUnits.TilePx - p.WidthPx;
                int col = (int)Math.Round((left - slack / 2) / NavUnits.TilePx, MidpointRounding.AwayFromZero);
                if (!w.Standable(col, row, p.BodyCols, p.BodyRows)) { why = $"land_unstandable ({col},{row})"; return null; }
                if (needTakeoff && BoxBlocked(Cell, pb, col * NavUnits.TilePx + slack / 2, (row + 1) * NavUnits.TilePx - pb.HeightPx)) { why = $"land_no_takeoff ({col},{row})"; return null; }
                if ((w.BodyFlags(col, row, p.BodyCols, p.BodyRows) & (NavCellFlags.Water | NavCellFlags.Wade | NavCellFlags.Lava)) != 0) { why = $"land_wet ({col},{row})"; return null; }
                int align = (int)Math.Ceiling(Math.Abs(col * NavUnits.TilePx + slack / 2 - left) / Math.Max(0.5, p.MaxRunSpeed));
                return new CruisePlan
                {
                    Dir = dir, TargetX = targetX, LandCol = col, LandRow = row, ApexRow = Row(minTop + pb.HeightPx - 1e-6),
                    Ticks = t + align + JumpPrim.BeeMountTicks, MaxSpeed = maxSpeed
                };
            }
            why = "timeout";
            return null;
        }

        static string At(double left, double top, NavProfile p) => $"({(int)Math.Floor((left + p.WidthPx / 2.0) / NavUnits.TilePx)},{Row(top + p.HeightPx - 1e-6)})";
    }
}
