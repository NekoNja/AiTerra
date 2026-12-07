using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 从水里起跳(11-09 主播:"在水中规划和陆地不一样,不会直接起飞")。
    // 以前跳跃检查把水格当墙(GridOverlay.JumpForbidden 含 Water)、跳跃表只有干地物理,人站在水底一条跳/飞的边都没有,
    // 只能放绳、垫柱子爬出去(11-09 测试存档 (1852,748) 水坑:6 根绳 + 2 块柱子)。
    // 这里按需跑一次局部空中连接器(AirSearch swim 模式):水格不挡身体,逐帧按原版水里物理算,游/跳出水面后接干地物理飞到岸上。
    //
    // 原版(11-09 IL 核对):
    // - Player.Update 开头按上一帧的 wet 定参数:普通水 gravity 0.2、maxFallSpeed 5(+0.01)、jumpHeight 30、jumpSpeed 6.01;
    //   人鱼(accMerman 且 wet)gravity 0.3、maxFallSpeed 7(+0.01),jumpHeight/jumpSpeed 不重置。
    //   UpdateJumpHeight 再叠加成:气球直接改成 20/6.51,其余(狼人 +2 帧 +0.2、蛙腿、女皇胸针……)照加;人鱼时去掉狼人。
    // - 人鱼:每帧强制 releaseJump、accFlipper,可见翅膀清零(wingsLogic 不动);JumpMovement 里 jump>0 时
    //   vy = -jumpSpeed,人鱼不减 jump(swimTime ≤10 就续 30),所以按住跳一直往上游,jump 到不了 0,翅膀飞不起来。
    //   移动不走 WaterCollision(DryCollision 全速)。
    // - 普通水:WaterCollision 先 TileCollision,再 position += velocity*0.5(被挡的轴按挡后的速度)。翅膀照常飞。
    // - Collision.WetCollision:身体中间 10×(高/2) 的框,和液体格(从格子下沿往上 液体量/256 格高)有交叠就是湿的。
    //   在 JumpMovement 之后、这一帧移动之前,按上一帧移完的位置算;从湿变干那一帧 jump 截到 jumpHeight/5。
    public sealed partial class JumpTable
    {
        // 只算物理、不建表的实例(Replay / TrackFor 用)。建表要 0.7 秒,执行层每条边都要用,不能走 For() 的缓存(换了参数会重建)
        JumpTable(NavProfile profile, bool flight, bool physicsOnly)
        {
            _profile = profile ?? throw new System.ArgumentNullException(nameof(profile));
            _flight = flight;
        }

        // 飞行表原语每帧移完的左缘(相对起跳列左边线),执行层横向闭环用(JumpExec.TrackSteer)。
        // 11-09 测试存档丛林往上 500 行:飞行表原语开环执行,悬停飞 37 格到台子时横速还有 5~6,冲过台子边掉下去,同一跳失败两次往回绕
        // 原语逐帧重放(左缘、脚底、横速、竖速、按没按跳),离线测试和对照用
        public static List<(float Left, float Bottom, float Vx, float Vy, bool Held)> ReplayFor(NavProfile profile, JumpPrim prim, int ticks) =>
            new JumpTable(profile, prim.FastAir, true).Replay(prim, ticks);

        public static float[] TrackFor(NavProfile profile, JumpPrim prim, int ticks)
        {
            var rep = new JumpTable(profile, prim.FastAir, true).Replay(prim, ticks);
            var track = new float[rep.Count];
            for (int i = 0; i < rep.Count; i++) track[i] = rep[i].Left;
            return track;
        }

        // 水里起跳参数。快照里没填(旧现场)就按干地推:普通水没气球 +15 帧 +1.0,人鱼同干地
        float WetJumpSpeed => _profile.WetJumpTicks > 0 ? _profile.WetJumpSpeed : _profile.JumpSpeed + 1f;
        int WetJumpTicks => _profile.WetJumpTicks > 0 ? _profile.WetJumpTicks : _profile.JumpHeightTicks + 15;
        float SwimJumpSpeed => _profile.SwimJumpTicks > 0 ? _profile.SwimJumpSpeed : _profile.JumpSpeed;
        int SwimJumpTicks => _profile.SwimJumpTicks > 0 ? _profile.SwimJumpTicks : _profile.JumpHeightTicks;

        const float WaterGravity = 0.2f, WaterMaxFall = 5.01f, MermanGravity = 0.3f, MermanMaxFall = 7.01f;
        // 蜂蜜(Player.Update IL_0139:honeyWet → gravity 0.1、maxFallSpeed 3,不碰 jumpHeight/jumpSpeed)
        const float HoneyGravity = 0.1f, HoneyMaxFall = 3f;
        // 水里下落封顶时每帧实际走的像素(5.01 × 0.5)
        public const float WaterFallPx = WaterMaxFall * 0.5f;

        // 从 (x,y) 水里的站位起跳,搜到的上岸落点原语(Swim,每个 (Dx,Dy) 留最快的一条),已在 w 上 Check 过。
        // 有翅膀用飞行表;没翅膀的人鱼用普通表(只能游上去再跳)
        // dive【潜游】(11-09 直播神庙:去祭坛的路要从一个水池潜下去、贴着池底往右穿 30 列再上来,池底左半边全是木刺;
        // 规划每次"水格=0",人只会回上层,主播手动带过去的)。只给人鱼:不用换气,按住跳随时往上游。
        // 多搜一轮,落点可以是水里能站的地方(比起点离目标近一截),也可以直接是对岸;起点在岸上、旁边是水时只搜这一轮(跳进水里)。
        // 水底的落点接着再跑一次就能上岸。身体不碰刺(AirGrid 里 Hazard 是挡的)
        public List<JumpPrim> SwimConnect(in GridOverlay w, int x, int y, TilePos? target, int budget, int maxLandings, out int expanded, bool dive = false)
        {
            // 11-22 起没翅膀也不是人鱼(普通人)也跑:水底起跳一次(原版没脚蹼只能站着起跳),出水后干地物理落到岸上。
            // 普通人只在出水口附近跑(EdgeGen.SwimLinks 看头顶水深),水里横着走的部分是水下跳跃表(WetFor)
            if (_profile.WetMotion) { expanded = 0; return new List<JumpPrim>(); }
            // 两轮各一半额度:一轮往目标(落在离目标近的岸上),一轮往最近的岸。只往目标飞常常全落在半路的小石包上、
            // 刹车滑下去被判挡住(11-09 水坑现场 29 条全是这样);先上岸要紧,后面的路普通飞行表接得上
            var fragile = new List<JumpPrim>();
            var toward = new List<JumpPrim>();
            expanded = 0;
            if (InWater(w, x, y))
            {
                toward = AirSearch(w, x, y, target, budget / 2, maxLandings, true, out int e1, fragileOut: fragile);
                var shore = AirSearch(w, x, y, target, budget - budget / 2, maxLandings, true, out int e2, shore: true, fragileOut: fragile);
                expanded = e1 + e2;
                Merge(toward, shore);
            }
            if (dive && _profile.Merman && target != null)
            {
                var deep = AirSearch(w, x, y, target, budget, maxLandings, true, out int e3, fragileOut: fragile, dive: true);
                expanded += e3;
                Merge(toward, deep);
            }
            // 两轮都只有落在边上的,才用它们
            if (toward.Count == 0) Merge(toward, fragile);
            return toward;

            static void Merge(List<JumpPrim> into, List<JumpPrim> from)
            {
                foreach (var p in from)
                {
                    int at = into.FindIndex(q => q.Dx == p.Dx && q.Dy == p.Dy);
                    if (at < 0) into.Add(p);
                    else if (p.Ticks < into[at].Ticks) into[at] = p;
                }
            }
        }

        bool WetAt(AirGrid g, int x, int y, float left, float bottom) => WetAt(g, x, y, left, bottom, out _);

        // 原版 WetCollision。left/bottom 相对站位 (x,y):左缘相对 x 列左边线,脚底相对 y 行下沿。
        // honey:碰到的液体里有蜂蜜(原版 Collision.honey,碰到的任何一格是蜂蜜就置)
        bool WetAt(AirGrid g, int x, int y, float left, float bottom, out bool honey)
        {
            honey = false;
            bool wet = false;
            int widthPx = _profile.WidthPx, heightPx = _profile.HeightPx;
            float px = x * NavUnits.TilePx + left, py = (y + 1) * NavUnits.TilePx + bottom - heightPx;
            int boxW = Math.Min(10, widthPx), boxH = heightPx / 2;
            float bx = px + widthPx / 2 - boxW / 2, by = py + heightPx / 2 - boxH / 2;
            int c0 = (int)MathF.Floor(bx / NavUnits.TilePx), c1 = (int)MathF.Floor((bx + boxW) / NavUnits.TilePx);
            int r0 = (int)MathF.Floor(by / NavUnits.TilePx), r1 = (int)MathF.Floor((by + boxH) / NavUnits.TilePx);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    int amount = g.WaterAt(c, r);
                    if (amount <= 0) continue;
                    float drop = (256 - amount) / 32f * 2f;
                    float lx = c * NavUnits.TilePx, ly = r * NavUnits.TilePx + drop;
                    int lh = NavUnits.TilePx - (int)drop;
                    if (bx + boxW > lx && bx < lx + NavUnits.TilePx && by + boxH > ly && by < ly + lh)
                    {
                        wet = true;
                        if (g.HoneyAt(c, r)) { honey = true; return true; }
                    }
                }
            return wet;
        }

        // 站位身体格里有没有水
        bool InWater(in GridOverlay w, int x, int y) =>
            (w.BodyFlags(x, y, _profile.BodyCols, _profile.BodyRows) & NavCellFlags.Water) != 0;

        // 【浅水落点】(11-23 狩猎 (2338,800)->(2336,795):目标站在薄冰上,脚那一行泡在水面那层浅水里,头露在外面)。
        // 原版身体中间那块泡着水就算 wet,站在这里也是;以前连接器只收身子完全出水的落点、出过水再湿就作废,这种站位永远到不了。
        // 只有脚那一行有水、往上的身子格全干(能喘气),算能站的落点;出过水再落进这种浅水也不作废。蜂蜜不算
        bool Shallow(in GridOverlay w, int x, int y) =>
            (w.BodyFlags(x, y - 1, _profile.BodyCols, _profile.BodyRows - 1) & NavCellFlags.Water) == 0
            && (w.BodyFlags(x, y, _profile.BodyCols, 1) & NavCellFlags.Sticky) == 0;

        // 同上,按像素位置:身子除了最下面 16px,压到的格都没水
        bool ShallowAt(AirGrid g, int x, int y, float left, float bottom)
        {
            float px = x * NavUnits.TilePx + left, pb = (y + 1) * NavUnits.TilePx + bottom, top = pb - _profile.HeightPx;
            int c0 = (int)MathF.Floor(px / NavUnits.TilePx), c1 = (int)MathF.Floor((px + _profile.WidthPx - 0.01f) / NavUnits.TilePx);
            int r0 = (int)MathF.Floor(top / NavUnits.TilePx), r1 = (int)MathF.Floor((pb - NavUnits.TilePx - 0.01f) / NavUnits.TilePx);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                    if (g.WaterAt(c, r) > 0) return false;
            return true;
        }

        // 原版翅膀竖直部分,升速上限、慢升阈值按这一帧的 jumpSpeed(静态量,水里是水里的值)
        float WingStep(float vy, float jumpSpeed)
        {
            var p = _profile;
            vy -= p.WingAscent;
            if (vy > 0f) vy -= p.WingFallBrake;
            else if (vy > -jumpSpeed * p.WingSlowRiseFrac) vy -= p.WingSlowRise;
            float cap = -jumpSpeed * p.WingMaxRiseMult;
            return vy < cap ? cap : vy;
        }

        // 水里的横向:跑速上限和加速度用水里烘焙的那份。人鱼不走 WingAirLogicTweaks,没有翅膀的空中加速段;
        // 普通水里有翅膀照常有(和 StepAir 一样过了跑速每帧 0.4 倍加速度,到 AirTopSpeed)
        // honey:蜂蜜里原版不改跑速上限和加速度(只有站在蜂蜜块上才 ×0.25),用干地那份
        float StepSwim(float vx, int steer, bool merman, bool honey = false)
        {
            float top = !honey && _profile.SwimRunSpeed > 0f ? _profile.SwimRunSpeed : _profile.MaxRunSpeed;
            float accel = !honey && _profile.SwimRunAccel > 0f ? _profile.SwimRunAccel : _profile.RunAcceleration;
            if (!merman && _profile.HasWings && _profile.WingAccelMult > 0f) accel *= _profile.WingAccelMult;
            if (steer != 0 && vx * steer < top)
            {
                if (vx * steer < -GroundSlowdown) vx += steer * GroundSlowdown;
                return vx + steer * accel;
            }
            if (!merman && _flight && steer != 0 && vx * steer < AirTopSpeed) return vx + steer * accel * 0.4f;
            if (MathF.Abs(vx) <= AirSlowdown) return 0f;
            return vx - MathF.Sign(vx) * AirSlowdown;
        }

        // 一帧,返回这帧实际位移(普通水里半速)。FlySwim 和 TraceSwim 共用,搜索和截取的轨迹一致
        (float Dx, float Dy) SwimTick(ref AirNode n, int t, bool held, int steer, AirGrid g, int x, int y)
        {
            var p = _profile;
            bool wetNow = WetAt(g, x, y, n.Left, n.Bottom, out bool honeyNow);
            // 【蜂蜜】(11-19 #20,Player.Update IL 核对):开头按上一帧 honeyWet 定参数 —— 重力 0.1、最大落速 3,
            // 跳的帧数/速度不重置(干地那份);移动走 HoneyCollision:每帧位移 ×0.25(人鱼也一样,蜂蜜分支在人鱼前面)。
            // 以前蜂蜜按水算(0.2/5/30 帧 6.01、×0.5),规划出的游出去的跳实际只有一半多高,人在蜂蜜池里一遍遍跳不出来
            bool merman = p.Merman && n.Wet && !n.Honey;
            float grav, maxFall, js;
            int jh;
            if (!n.Wet) { grav = p.Gravity; maxFall = p.MaxFallSpeed; js = p.JumpSpeed; jh = p.JumpHeightTicks; }
            else if (n.Honey) { grav = HoneyGravity * p.FallMult; maxFall = HoneyMaxFall * p.FallMult; js = p.JumpSpeed; jh = p.JumpHeightTicks; }   // 羽落 ÷3(11-25)
            else if (merman) { grav = MermanGravity * p.FallMult; maxFall = MermanMaxFall * p.FallMult; js = SwimJumpSpeed; jh = SwimJumpTicks; }
            else { grav = WaterGravity * p.FallMult; maxFall = WaterMaxFall * p.FallMult; js = WetJumpSpeed; jh = WetJumpTicks; }

            n.Vx = n.Wet ? StepSwim(n.Vx, steer, merman, n.Honey) : StepAir(n.Vx, steer);
            bool flying = false;
            if (held)
            {
                if (n.Jump > 0) { n.Vy = -js; if (!merman) n.Jump--; }
                // 站着起跳只在第一帧;人鱼在水里松过再按随时能起(脚蹼跳,tML FlipperJump 水里一直可用)
                else if (t == 1 || merman) { n.Vy = -js; n.Jump = (short)jh; }
                // 起跳计数这一帧减到 0 就同一帧接上翅膀(和 Trace 第 holdTicks+1 帧一样)
                if (_flight && !merman && n.Jump == 0 && n.Wing > 0) { n.Vy = WingStep(n.Vy, js); n.Wing--; flying = true; }
            }
            else n.Jump = 0;
            if (!flying)
            {
                // 按着跳慢落是翅膀的滑翔:飞行表也给只有云朵瓶/飞毯/冲刺的人建,没翅膀照常落(11-23 湖底:模型按 3.33 飘下去、
                // 实机按 0.4 加速到 9,落点算错还把薄冰砸穿)。同 Trace 的 _profile.HasWings 条件
                if (_flight && p.HasWings && held && !merman && n.Jump == 0 && n.Vy > 0f) n.Vy = MathF.Min(n.Vy + grav * GlideMult, maxFall * GlideMult);
                else n.Vy = MathF.Min(n.Vy + grav, maxFall);
            }
            if (n.Wet && !wetNow)
            {
                if (n.Jump > jh / 5) n.Jump = (short)(jh / 5);
                n.Out = true;
            }
            n.Wet = wetNow;
            n.Honey = wetNow && honeyNow;
            n.Jumping = n.Jump > 0;
            float k = n.Honey ? 0.25f : wetNow && !merman && !p.WaterFullMove ? 0.5f : 1f;
            return (n.Vx * k, n.Vy * k);
        }

        // 按 ctl 走一段(SegTicks 帧)。出过水再湿就丢掉:只管从这一池水出去
        AirStep FlySwim(ref AirNode n, byte ctl, AirGrid w, int x, int y, out int landRow, out int landTick)
        {
            landRow = 0; landTick = 0;
            bool held = (ctl & CtlJump) != 0;
            int steer = CtlSteer(ctl);
            for (int k = 0; k < SegTicks; k++)
            {
                int t = n.T + 1;
                if (t > AirMaxTicks) { SwimDbg[5]++; return AirStep.Dead; }
                n.T = (short)t;
                bool wasOut = n.Out;
                var (mx, my) = SwimTick(ref n, t, held, steer, w, x, y);
                if (wasOut && n.Wet && (n.Honey || !ShallowAt(w, x, y, n.Left, n.Bottom))) { SwimDbg[6]++; return AirStep.Dead; }

                float previous = n.Bottom;
                n.Left += mx;
                n.Bottom += my;
                n.Highest = MathF.Min(n.Highest, n.Bottom);
                if (MathF.Abs(n.Left) > AirMaxDx * NavUnits.TilePx || n.Bottom < AirMinDy * NavUnits.TilePx
                    || n.Bottom > AirMaxDy * NavUnits.TilePx) { SwimDbg[7]++; return AirStep.Dead; }

                if (my > 0f)
                {
                    int firstRow = FloorDiv(previous) + 1, lastRow = FloorDiv(n.Bottom);
                    for (int row = firstRow; row <= lastRow; row++)
                        if (Supported(w, x, y, n.Left, row, n.Vy)) { landRow = row; landTick = t; return AirStep.Landed; }
                }
                if (BodyHits(w, x, y, n.Left, my < 0f ? MathF.Min(n.Bottom, 0f) : n.Bottom)
                    && !Bump(w, x, y, ref n, n.Left - mx, previous, my)) { SwimDbg[8]++; return AirStep.Dead; }
            }
            return AirStep.Alive;
        }

        // 【撞头】(11-23 狩猎复测 P145Combat 14:38 水坑 (2323,798):坑口上方 (2322~2323,791) 是天花板,
        // 从坑底往左上那块半砖跳,按满跳都会顶到它,以前一碰就整条作废,连接器只剩右岸三个落点)。
        // 原版 Collision.TileCollision 往上撞实心:头顶贴住那格下沿(+0.01)、Player.Update 里 velocity.Y = 0.01、
        // jump = 0(人鱼不清),横着照走。只认纯竖直撞:新横坐标、原来高度不撞才算;横着就撞上的照旧死
        // 撞上了:先看是不是横着撞墙(原版 TileCollision 横向贴住墙、velocity.X = 0,竖直照走),再看是不是撞头。
        // 都不是(斜着卡进角里这种)照旧死。横着撞贴墙按退回上一帧横坐标算,差不到一帧的位移(≤3px)
        bool Bump(AirGrid w, int x, int y, ref AirNode n, float prevLeft, float previous, float my)
        {
            if (!SwimSideBump) return my < 0f && HeadBump(w, x, y, ref n, previous);
            float eff = my < 0f ? MathF.Min(n.Bottom, 0f) : n.Bottom;
            if (n.Left != prevLeft && !BodyHits(w, x, y, prevLeft, eff))
            {
                n.Left = prevLeft;
                n.Vx = 0f;
                return true;
            }
            if (my >= 0f) return false;
            if (HeadBump(w, x, y, ref n, previous)) return true;
            if (n.Left == prevLeft) return false;
            float keep = n.Left;   // 斜着撞进角:横竖都贴住
            n.Left = prevLeft;
            if (HeadBump(w, x, y, ref n, previous)) { n.Vx = 0f; return true; }
            n.Left = keep;
            return false;
        }

        // 身体在 (left,bottom) 时压到的挡路格(同 BodyHits 的口径),偏移相对起跳站位,给 JumpPrim.Bumps
        void HitCells(AirGrid w, int x, int y, float left, float bottom, List<TileOffset> into)
        {
            var rect = TileRect.Covering(new PxBox(left, bottom - _profile.HeightPx, _profile.WidthPx, _profile.HeightPx));
            for (int cy = rect.MinY; cy <= rect.MaxY; cy++)
                for (int cx = rect.MinX; cx <= rect.MaxX; cx++)
                    if (w.Forbidden(x + cx, y + cy + 1))
                    {
                        var o = new TileOffset((short)cx, (short)(cy + 1));
                        if (!into.Contains(o)) into.Add(o);
                    }
        }

        // 开关(离线对比用):false 时只认撞头,横着撞墙照旧死
        public static bool SwimSideBump = true;

        bool HeadBump(AirGrid w, int x, int y, ref AirNode n, float previous)
        {
            if (BodyHits(w, x, y, n.Left, MathF.Min(previous, 0f))) return false;
            float top = MathF.Min(n.Bottom, 0f) - _profile.HeightPx;
            float bottom = (FloorDiv(top) + 1) * NavUnits.TilePx + _profile.HeightPx + 0.01f;
            if (bottom > previous || BodyHits(w, x, y, n.Left, MathF.Min(bottom, 0f))) return false;
            n.Bottom = bottom;
            n.Vy = 0.01f;
            if (!_profile.Merman) n.Jump = 0;
            return true;
        }

        JumpPrim CaptureSwim(List<AirNode> nodes, int parent, byte last, int landTick, int landRow, AirGrid g, int x, int y)
        {
            var ctl = Controls(nodes, parent, last, landTick);
            int prefix = 0;
            while (prefix < ctl.Length && (ctl[prefix] & CtlJump) != 0) prefix++;
            // 【松开以后再按跳去掉】(11-23 湖底薄冰):没翅膀、不是人鱼时,SwimTick 里第一次松开跳以后再按什么都不发生
            // (站着起跳只在第 1 帧,水里不能再起跳),但实机出了水再按会触发云朵瓶这类二段跳:实测最高点比模型高 5~6 行,
            // 落回去 vy 8~10 把落点的薄冰砸穿。把这些模型里没用的按键清掉,执行时不按,轨迹和模型一致
            if (!_profile.HasWings && !_profile.Merman)
                for (int i = prefix; i < ctl.Length; i++) ctl[i] = (byte)(ctl[i] & ~CtlJump);
            lock (_captureGate)
            {
                _ctl = ctl; _captureTick = landTick; _captureRow = landRow; _captured = null; _captureSwim = true; _track = new List<float>(landTick); _bumps = null;
                try { TraceSwim(g, x, y, prefix); }
                finally { _ctl = null; _captureSwim = false; _track = null; _bumps = null; }
                var prim = _captured;
                _captured = null;
                return prim;
            }
        }

        // Trace 的水里版本(只有按键脚本模式):同样的扫过格、穿过的地板、落地刹车对齐,物理换成 SwimTick
        void TraceSwim(AirGrid g, int x, int y, int hold)
        {
            var body = new BodyTrace(_profile);
            var n = new AirNode { Left = body.AlignedLeft + _captureShift, Bottom = _startDrop, Wing = (short)(_flight ? _profile.WingTimeMax : 0) };
            n.Wet = WetAt(g, x, y, n.Left, n.Bottom, out n.Honey);
            float highest = 0f;
            var passFloor = new List<TileOffset>();
            body.Add(n.Left, MathF.Min(n.Bottom, 0f));
            for (int t = 1; t <= _captureTick; t++)
            {
                byte c = t <= _ctl.Length ? _ctl[t - 1] : (byte)0;
                var (mx, my) = SwimTick(ref n, t, (c & CtlJump) != 0, CtlSteer(c), g, x, y);
                float previous = n.Bottom;
                n.Left += mx;
                n.Bottom += my;
                float hitBottom = my < 0f ? MathF.Min(n.Bottom, 0f) : n.Bottom;
                if (BodyHits(g, x, y, n.Left, hitBottom))   // 同 FlySwim;撞到的格记下来,复核时要求还是实心
                {
                    HitCells(g, x, y, n.Left, hitBottom, _bumps ??= new List<TileOffset>());
                    Bump(g, x, y, ref n, n.Left - mx, previous, my);
                }
                _track?.Add(n.Left);
                body.Add(n.Left, my < 0f ? MathF.Min(previous, 0f) : previous);
                highest = MathF.Min(highest, n.Bottom);
                if (my > 0f)
                {
                    int firstRow = FloorDiv(previous) + 1, lastRow = FloorDiv(n.Bottom);
                    for (int row = firstRow; row <= lastRow; row++)
                    {
                        Land(null, body, passFloor, n.Left, row, n.Vx, t, highest, hold, 0, 0, 0, 0f, 0, landVy: n.Vy);
                        foreach (int col in body.ColsAt(n.Left))
                            passFloor.Add(new TileOffset((short)col, (short)(row + 1)));
                    }
                }
                body.Add(n.Left, my < 0f ? MathF.Min(n.Bottom, 0f) : n.Bottom);
            }
        }

        // 离线调试:按 ctl 逐帧走,返回每帧移完的状态和是否撞上(digbench --swimdbg)
        public List<string> SwimDebug(in GridOverlay w, int x, int y, byte[] ctl)
        {
            var g = new AirGrid(w, x - AirMaxDx - 4, y + AirMinDy - _profile.BodyRows - 2, x + AirMaxDx + 4, y + AirMaxDy + 2, true);
            var n = new AirNode { Left = (_profile.BodyCols * NavUnits.TilePx - _profile.WidthPx) / 2f, Bottom = _startDrop, Wing = (short)(_flight ? _profile.WingTimeMax : 0) };
            n.Wet = WetAt(g, x, y, n.Left, n.Bottom, out n.Honey);
            var lines = new List<string> { $"start wet={n.Wet} merman={_profile.Merman} flight={_flight} wing={n.Wing} wetJ={WetJumpTicks}/{WetJumpSpeed:0.00} swimJ={SwimJumpTicks}/{SwimJumpSpeed:0.00}" };
            for (int t = 1; t <= ctl.Length; t++)
            {
                var (mx, my) = SwimTick(ref n, t, (ctl[t - 1] & CtlJump) != 0, CtlSteer(ctl[t - 1]), g, x, y);
                float prevBottom = n.Bottom;
                n.Left += mx; n.Bottom += my;
                bool hit = BodyHits(g, x, y, n.Left, my < 0f ? MathF.Min(n.Bottom, 0f) : n.Bottom);
                if (hit && Bump(g, x, y, ref n, n.Left - mx, prevBottom, my)) { hit = false; lines.Add($"  撞了贴住 L{n.Left:0.0} B{n.Bottom:0.0}"); }
                lines.Add($"t{t} L{n.Left:0.0} B{n.Bottom:0.0} 世界 {x * NavUnits.TilePx + n.Left:0.0},{(y + 1) * NavUnits.TilePx + n.Bottom:0.0} {((ctl[t - 1] & CtlJump) != 0 ? "J" : "")}{(CtlSteer(ctl[t - 1]) > 0 ? "R" : CtlSteer(ctl[t - 1]) < 0 ? "L" : "")} vx{n.Vx:0.00} vy{n.Vy:0.00} wet{(n.Wet ? 1 : 0)} out{(n.Out ? 1 : 0)} jump{n.Jump} wing{n.Wing}{(hit ? " HIT" : "")}");
                if (hit) break;
            }
            // 同一组按键按连接器的分段(FlySwim)再走一遍,看死在哪/落在哪
            var m = new AirNode { Left = (_profile.BodyCols * NavUnits.TilePx - _profile.WidthPx) / 2f, Bottom = _startDrop, Wing = (short)(_flight ? _profile.WingTimeMax : 0) };
            m.Wet = WetAt(g, x, y, m.Left, m.Bottom, out m.Honey);
            var before = (long[])SwimDbg.Clone();
            for (int seg = 0; seg * SegTicks < ctl.Length; seg++)
            {
                var st = FlySwim(ref m, ctl[seg * SegTicks], g, x, y, out int lr, out int lt);
                if (st == AirStep.Alive) continue;
                var died = new List<string>();
                for (int i = 0; i < SwimDbg.Length; i++) if (SwimDbg[i] != before[i]) died.Add(i.ToString());
                string why = st == AirStep.Landed ? $"落地 row{lr} t{lt}" : "死:" + string.Join(",", died);
                lines.Add($"分段 {seg} {why} L{m.Left:0.0} B{m.Bottom:0.0} T{m.T}");
                break;
            }
            return lines;
        }

        // 起跳位置左右各偏 SwimShiftPx 再按同样的按键走一遍,落点还站得住(Check 合、落脚列差不过 1、站得住)才算稳。
        // 执行层对齐有 1.5px 容差;11-09 水坑那条落在石包边上,实机偏 7px 就滑下去了
        const float SwimShiftPx = 3f;
        float _captureShift;

        bool SwimRobust(JumpPrim prim, int landTick, int landRow, AirGrid g, in GridOverlay w, int x, int y)
        {
            foreach (float shift in new[] { -SwimShiftPx, SwimShiftPx })
            {
                JumpPrim moved;
                lock (_captureGate)
                {
                    _ctl = prim.Controls; _captureTick = landTick; _captureRow = landRow; _captured = null; _captureSwim = true; _captureShift = shift; _bumps = null;
                    try { TraceSwim(g, x, y, prim.HoldTicks); }
                    finally { _ctl = null; _captureSwim = false; _captureShift = 0f; _bumps = null; }
                    moved = _captured;
                    _captured = null;
                }
                if (moved == null || moved.Check(w, x, y) != JumpFit.Fits || Math.Abs(moved.Dx - prim.Dx) > 1 || moved.Dy != prim.Dy) return false;
                if (!w.Standable(x + moved.Dx, y + moved.Dy, _profile.BodyCols, _profile.BodyRows)) return false;
            }
            return true;
        }

        // 沿父链拼出逐帧按键(最后一段只到落地那一帧)
        static byte[] Controls(List<AirNode> nodes, int parent, byte last, int landTick)
        {
            var ctl = new byte[landTick];
            int lastStart = nodes[parent].T;
            for (int i = lastStart; i < landTick; i++) ctl[i] = last;
            for (int at = parent; at > 0; at = nodes[at].Parent)
            {
                int end = nodes[at].T, start = nodes[nodes[at].Parent].T;
                for (int i = start; i < end; i++) ctl[i] = nodes[at].Ctl;
            }
            return ctl;
        }
    }
}
