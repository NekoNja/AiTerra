using System;
using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 走廊里的一段【挂在竖井绳上】的路(地狱直通车,11-06 主播:从地表去地下先坐直通车下去再找路,去地狱直接坐到底)。
    // nav2 自己也会爬绳,可它只在绳旁边有地方站的行才肯松手,直通车井壁一路补成实心,中间没有能站的行,
    // 半路下不了车;航点又落在井里,nav2 在井里挖台阶、搭桥,12 秒规划超时(11-06 新世界 #3626)。所以这一段单独执行:
    //   CarveIn  半路进井:站在井外,把隔着的井壁挖开
    //   Grab     碰撞箱中心挪进绳那一列,按住 Up 抓绳(站在井口边上就是走出井沿,掉的时候抓住)
    //   Ride     顺着绳滑/爬到出口那一行悬停
    //   CarveOut 半路出井:把出口那边的井壁(人那么高)挖开,脚下没东西就垫一块。出去那一步交给 nav2(从绳上起步,RopeExit)
    // 到绳的一头(井口、井底台子)不用开口,停住就交回 nav2。
    // 每一步都看地图和人的真实状态收尾,不按帧数猜
    public sealed class RopeRide
    {
        enum Ph { CarveIn, Grab, Ride, CarveOut, Done }

        public readonly RopeRun Run;
        Ph _ph;
        int _ticks, _phaseTicks, _swingTicks;
        int _entryRow;
        int _lastRow, _stallTicks;
        (int X, int Y)? _swing;
        public string Why { get; private set; } = "";

        const int GrabTicks = 240;          // 抓绳最多这么久
        const int RideStallTicks = 120;     // 滑绳时脚行这么久没变(又没到)算卡住
        const int SwingTicks = 150;         // 一格挖这么久还在就算挖不动
        const int MaxRideTicks = 60 * 120;  // 两千行的井滑到底也就半分钟,两分钟兜底
        const float HoverPx = 2f;           // 和 EdgeExec 的 RopeHoverPx 一样:悬停时脚底比格底高 2px

        // 挂着时脚能到的行:抓的那一格(头顶上面)要是绳,脚行 = 抓绳行 + 3(和 NavSnapshot.FeetRowOf 一个约定)。
        // 绳顶在 T 行,脚最高到 T+3;绳底在 B 行,脚最低到 B+3(井底有台子的话踩在台子上更早停)
        readonly int _target;
        readonly int _top, _bottom;
        const int BodyRows = 3;

        // 绳头在抓绳格下面(站在井口平台上,绳顶贴着平台底):原版只认 (position.Y-8)/16 那一格是不是绳(Player.FindPulley),
        // 脚在 320、绳顶 322 时抓绳格是 317,按 Up 永远抓不到(11-24 晚鱼 23/23、克 9/9 从家门口井口 grab_failed)。
        // 这时和 RopeDropInExec 一样:身体压着两列、中线进绳那一列,按 Down 穿平台落下去,掉到抓绳格碰到绳就挂上
        const int DropMaxRows = 12;
        bool _dropping, _dropChecked;
        int _downTicks, _dropTicks;
        float _dropLeft = float.NaN;
        // 骑着会飞的坐骑对准绳(_alignTicks)、掉着扇翅膀够绳(_wingLift)各最多多少帧,见 TickGrab(11-28 G3)
        const int AlignTicks = 120, WingLiftTicks = 90;
        int _alignTicks, _wingLift;

        // 这次认的是哪根绳(连失败记账用,见 RopeShafts.NoteFail)
        public int Top => _top;
        public int Bottom => _bottom;

        public RopeRide(RopeRun run, Player p)
        {
            Run = run;
            _entryRow = NavSnapshot.FeetRowOf(p);
            _ph = p.pulley ? Ph.Ride : run.EntrySide != 0 ? Ph.CarveIn : Ph.Grab;
            _lastRow = _entryRow;
            int top, bottom;
            // 【挑"通到出口"的那根绳】(11-28 G3,11-27 鱼回战斗平台1:3599 列上面一根 161~207、平台底下一根 211~214,
            // 中间 208~210 断开 3 行)。目标在上面那根,寻路先去"井底" (3599,210)(脚行 = 绳底 207 + 3,抓绳格正好 207),UFO 停在 212。
            // 以前从 EntryRow(这里是脚行 212)往上下各找 4 行、先碰到哪根就是哪根:碰到的是下面 211~214(脚就踩在它上面),
            // 结果"挂到脚 214 行"往下滑、滑出绳尾(#149 fell_off_rope 211→215),或者悬在两根中间往下掉 7 行(#150/#151 grab_missed)。
            // 现在把附近几根候选都看一遍,优先用"出口那一行的抓绳格在它范围里"的那根(通到出口的才是要滑的);
            // 候选顺序:抓绳格(EntryRow-3,挂着时 FindPulley 认的就是这格)→ 从它往出口方向 7 行 → 反方向 4 行 → 老办法(EntryRow 上下 4 行)。
            // 都不通到出口就用顺序里第一根(和以前一样)。走廊传的 EntryRow 是绳那一行、这里传的是脚行,两种都能落到同一根绳上
            int grab = run.EntryRow - BodyRows, toward = run.ExitRow >= run.EntryRow ? 1 : -1, exitGrab = run.ExitRow - BodyRows;
            var seeds = new System.Collections.Generic.List<int> { grab };
            for (int d = 1; d <= 7; d++) seeds.Add(grab + toward * d);
            for (int d = 1; d <= 4; d++) seeds.Add(grab - toward * d);
            seeds.Add(run.EntryRow);
            for (int d = 1; d <= 4; d++) { seeds.Add(run.EntryRow - d); seeds.Add(run.EntryRow + d); }
            (int T, int B)? first = null, reach = null;
            foreach (int s in seeds)
            {
                if (!IsRope(run.Col, s)) continue;
                var ext = Extent(run.Col, s);
                first ??= ext;
                if (exitGrab >= ext.T - 1 && exitGrab <= ext.B + 1) { reach = ext; break; }
            }
            (top, bottom) = reach ?? first ?? Extent(run.Col, run.EntryRow);
            // 断一两格当连着(11-16 测试:3332 列 297 行缺一格,目标 900 行只滑到 299 就报到了)。滑过断口时脱手,TickRide 按 Down 落到下面的绳上再抓(见 Extent)
            // 联机:绳底下面那段还没加载(看不见不等于没有),不按看得见的绳底截(RopeShafts.At 已经判过是同一根往下通的)
            if (!RopeShafts.Loaded(run.Col, bottom + 1)) bottom = Math.Max(bottom, run.ExitRow - BodyRows);
            _target = Math.Clamp(run.ExitRow, top + BodyRows, bottom + BodyRows);
            _top = top; _bottom = bottom;
            DiagLog.Write($"[nav2] 滑绳 开始 绳 {run.Col} 列({top}~{bottom}) {run.EntryRow}→{run.ExitRow} 行(挂到脚 {_target} 行) 进{Side(run.EntrySide)} 出{Side(run.ExitSide)} 人在 ({(int)(p.Center.X / 16f)},{_entryRow}) 先{_ph}");
        }

        static bool IsRope(int x, int y) => InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileRope[Main.tile[x, y].TileType];

        // 从 seed 那格起整根绳的上下头:断一两格当连着(RopeShafts.Line);seed 不是绳就是它自己
        static (int T, int B) Extent(int col, int seed)
        {
            if (RopeShafts.Line(col, seed, 0) is { } line) return (line.Top, line.Bottom);
            int t = seed, b = seed;
            while (IsRope(col, t - 1)) t--;
            while (IsRope(col, b + 1)) b++;
            return (t, b);
        }

        static string Side(int s) => s < 0 ? "左边" : s > 0 ? "右边" : "绳头";

        public bool Done => _ph == Ph.Done;
        // 挖开口、垫脚的时候要用手;滑的时候手留给打怪
        public bool NeedsHand => _ph is Ph.CarveIn or Ph.CarveOut;

        // 返回 1 = 滑完了(人挂在出口那一行,或者站在绳头),-1 = 失败(Why),0 = 还在干
        public int Tick(Player p)
        {
            _ticks++; _phaseTicks++;
            p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlJump = false;
            if (_ticks > MaxRideTicks) return Fail($"timeout {_ph}");
            switch (_ph)
            {
                case Ph.CarveIn: return TickCarveIn(p);
                case Ph.Grab: return TickGrab(p);
                case Ph.Ride: return TickRide(p);
                case Ph.CarveOut: return TickCarveOut(p);
                default: return 1;
            }
        }

        int Fail(string why)
        {
            Why = why;
            DiagLog.Write($"[nav2] 滑绳 失败 {why} 绳 {Run.Col} 列");
            if (_dropping) RopeEntryTrace.End(Main.LocalPlayer, "fail", why);
            return -1;
        }

        void Next(Ph ph)
        {
            DiagLog.Write($"[nav2] 滑绳 {_ph} → {ph} 用了 {_phaseTicks}t");
            _ph = ph; _phaseTicks = 0; _stallTicks = 0; _swing = null;
        }

        // ---- 半路进井:从井外把隔着的格挖开 ----
        int TickCarveIn(Player p)
        {
            int s = Run.EntrySide;   // 人在绳的这一边
            int feet = NavSnapshot.FeetRowOf(p);
            // 人身子靠井那一侧的列(不含):从井侧边那一列(Col+s)往外挖到人跟前
            int near = s > 0 ? (int)(p.position.X / 16f) - 1 : (int)((p.position.X + p.width - 1f) / 16f) + 1;
            for (int x = Run.Col + 2 * s; s > 0 ? x <= near : x >= near; x += s)
                for (int y = feet - 2; y <= feet; y++)
                {
                    if (!SolidAt(x, y)) continue;
                    if (LavaBehind(x, y)) return Fail($"carve_in_lava ({x},{y})");
                    return Mine(p, x, y, "进井开口");
                }
            if (Math.Abs(Run.Col + 2 * s - near) > 4) return Fail($"carve_in_too_far 人离井 {Math.Abs(near - Run.Col)} 列");
            _entryRow = feet;
            Next(Ph.Grab);
            return 0;
        }

        // ---- 抓绳 ----
        int TickGrab(Player p)
        {
            if (p.pulley) { if (_dropping) RopeEntryTrace.End(p, "attached", $"落 {_dropTicks}t 抓上"); Next(Ph.Ride); return 0; }
            if (_phaseTicks > GrabTicks) return Fail($"grab_failed 人在 ({(int)(p.Center.X / 16f)},{NavSnapshot.FeetRowOf(p)})");
            // 还骑着坐骑(疾旋鼬以外的,或者半路又被骑上):原版骑着不找绳,先下来。下来那一帧身高变了,下一 tick 再看
            if (p.mount.Active)
            {
                // 【骑着会飞的坐骑:先飞到"下来以后抓绳格正好是绳"再下】(11-28 G3,11-27 鱼 #150/#151:UFO 停在 (3599,212),
                // 下来以后抓绳格 209 落在两根绳中间的断口,一路往下掉 7 行报 grab_missed)。下坐骑时原版按脚底中心换回 42 高的碰撞箱
                // (Mount.Dismount → TryChangingSizeFromBottomCenter),所以按脚底算下来以后的抓绳格。最多对 AlignTicks 帧,对不上照旧直接下
                if ((NavSnapshot.IsBroomType(p.mount.Type) || p.mount.CanHover()) && _alignTicks < AlignTicks)
                {
                    int after = (int)(p.position.Y + p.height - Player.defaultHeight - 8f) / 16;
                    float c = p.position.X + p.width / 2f;
                    bool colOk = c >= Run.Col * 16 + 3 && c <= Run.Col * 16 + 13;
                    if (after > _bottom || after < _top || !colOk)
                    {
                        if (_alignTicks++ == 0)
                            DiagLog.Write($"[nav2] 滑绳 骑着坐骑 {p.mount.Type},下来以后抓绳格是 {after} 行,绳在 {_top}~{_bottom}:先飞{(after > _bottom ? "上去" : after < _top ? "下去" : "过去")}对上再下");
                        p.controlUp = after > _bottom;
                        p.controlDown = after < _top;
                        p.controlLeft = c > Run.Col * 16 + 13;
                        p.controlRight = c < Run.Col * 16 + 3;
                        FallGuard.Trust();
                        return 0;
                    }
                }
                DiagLog.Write($"[nav2] 滑绳 抓绳时还骑着坐骑 {p.mount.Type},先下来");
                if (global::AiTerra.Chillet.Riding(p)) global::AiTerra.Chillet.Dismount(p, "寻路", $"滑绳 {Run.Col} 列抓绳");
                else p.mount.Dismount(p);
                _dropChecked = false; _dropLeft = float.NaN;
                return 0;
            }
            var body = NavSnapshot.BodyOf(p);
            // 碰撞箱中心进了绳那一列、按着 Up 就抓住(站在平台上按 Down 会穿下去,所以一律按 Up)
            float target = Run.Col * 16f + (16f - p.width) / 2f;
            var keys = default(ExecKeys);
            int grabRow = (int)(p.position.Y - 8f) / 16;
            if (!_dropping && body.Grounded && _top > grabRow && _top - grabRow <= DropMaxRows)
            {
                if (!_dropChecked)
                {
                    _dropChecked = true;
                    _dropLeft = DropLeft(p, NavSnapshot.FeetRowOf(p));
                    DiagLog.Write(float.IsNaN(_dropLeft)
                        ? $"[nav2] 滑绳 绳头 {_top} 行在抓绳格 {grabRow} 下面 {_top - grabRow} 行,可两边都落不下去(脚下是实心),照旧按 Up"
                        : $"[nav2] 滑绳 绳头 {_top} 行在抓绳格 {grabRow} 下面 {_top - grabRow} 行,对齐 left={_dropLeft:0.#} 后按 Down 落上去");
                }
                if (!float.IsNaN(_dropLeft))
                {
                    FallGuard.Trust();
                    if (!Steering.Settled(_dropLeft, body))
                    {
                        Steering.Toward(_dropLeft, body, ref keys);
                        p.controlLeft = keys.Left;
                        p.controlRight = keys.Right;
                        return 0;
                    }
                    // 按着 Down 还站着不动:脚下不是平台(看错了),退回老办法
                    if (++_downTicks > 20) { DiagLog.Write($"[nav2] 滑绳 按 Down {_downTicks}t 没落下去,改按 Up"); _dropLeft = float.NaN; return 0; }
                    p.controlDown = true;
                    RopeEntryTrace.Intent(p, Run.Col, NavSnapshot.FeetRowOf(p) + 1);   // 只看不改:摔落保护前后的键、钩、坐骑都记下来
                    return 0;
                }
            }
            if (!body.Grounded && !float.IsNaN(_dropLeft)) _dropping = true;
            // 【绳在头顶上方够不着、人在往下掉:有翅膀就扇上去】(11-28 G3)。抓绳格比绳底低(悬在两根绳的断口里、或者从绳尾滑了出来),
            // 按着 Down 只会越掉越远。翅膀还有飞行时间就按住跳升上去(原版 FindPulley 要 !controlJump,所以升的时候抓不了),
            // 抓绳格回到绳上就松开跳、照常按 Up 抓。最多扇 WingLiftTicks 帧
            if (!_dropping && !body.Grounded && grabRow > _bottom && grabRow - _bottom <= 8 && p.wingTimeMax > 0 && p.wingTime > 0f && _wingLift < WingLiftTicks)
            {
                if (_wingLift++ == 0) DiagLog.Write($"[nav2] 滑绳 抓绳格 {grabRow} 在绳底 {_bottom} 下面,扇翅膀升上去再抓");
                p.controlJump = true;
                float c = p.position.X + p.width / 2f;
                p.controlLeft = c > Run.Col * 16 + 13;
                p.controlRight = c < Run.Col * 16 + 3;
                FallGuard.Trust();
                return 0;
            }
            if (_dropping)
            {
                // 落着:中线还在绳那一列就别再左右拨(拨到正中身体会压三列,蹭井壁),按着 Down 碰到绳就挂上
                p.controlDown = true;
                if (++_dropTicks <= 40 || _dropTicks % 10 == 0)
                    DiagLog.Write($"[nav2] 滑绳 落绳 t{_dropTicks} 抓绳格 ({(int)(p.Center.X / 16f)},{grabRow}) 是绳={IsRope((int)(p.Center.X / 16f), grabRow)} vy={p.velocity.Y:0.##} "
                        + $"jump={p.controlJump} hook={p.grappling[0]} mount={p.mount.Active} ropeCount={p.ropeCount} pulley={p.pulley}");
                if ((int)(p.Center.X / 16f) != Run.Col)
                {
                    float c = p.position.X + p.width / 2f;
                    p.controlLeft = c >= (Run.Col + 1) * 16;
                    p.controlRight = c < Run.Col * 16;
                }
            }
            else if (p.velocity.Y > 1f)
            {
                // 【掉着抓】(11-16 联机测试:走到井沿被撞进井里,人在 3369 列、绳在 3368 列,掉了 7 行没抓住就判失败)。
                // 原版只看身体中线那一列、头顶上 8px 那格是不是绳:中线挪进绳那一列(留 3px 边),和 RopeCatch 一样
                float center = p.position.X + p.width / 2f, lo = Run.Col * 16 + 3, hi = Run.Col * 16 + 13;
                p.controlLeft = center > hi;
                p.controlRight = center < lo;
            }
            else
            {
                if ((int)(p.Center.X / 16f) != Run.Col) Steering.Toward(target, body, ref keys);
                p.controlLeft = keys.Left;
                p.controlRight = keys.Right;
            }
            // 站着按 Up 抓(按 Down 在平台上会穿下去);已经在往下掉就按 Down,落到绳上就抓住(RopeDown 实测)
            if (_dropping) { }
            else if (p.velocity.Y > 0f) p.controlDown = true; else p.controlUp = true;
            FallGuard.Trust();   // 从井沿走出去那一下是悬空的,是故意的
            // 一直掉、没抓上:再掉下去就是顺着井摔到底。下面还是这根绳(掉进了井里)就多给几十行
            int feetNow = NavSnapshot.FeetRowOf(p);
            int fallen = feetNow - _entryRow;
            bool ropeHere = IsRope(Run.Col, feetNow - 3) || IsRope(Run.Col, feetNow - 2) || IsRope(Run.Col, feetNow);
            if (fallen > 6 && !(ropeHere && fallen < 60)) return Fail($"grab_missed 掉了 {fallen} 行没抓住绳");
            // 站着按了半秒还没抓上(半砖、斜坡上抓不住):小跳一下在空中抓
            if (!_dropping && body.Grounded && _phaseTicks % 30 == 29 && p.releaseJump) p.controlJump = true;
            return 0;
        }

        // 落绳的站位:身体压两列、中线落在绳那一列。左边那种压 Col-1/Col,右边那种压 Col/Col+1;
        // 从脚下一行到挂上时的脚行(绳头 +3),这两列都不能有实心块(平台可以,按 Down 穿过去)。都通就挑离人近的
        float DropLeft(Player p, int feet)
        {
            float w = p.width;
            float[] lefts = { Run.Col * 16f + 2f - w / 2f, Run.Col * 16f + 14f - w / 2f };
            float best = float.NaN;
            foreach (float left in lefts)
            {
                int c0 = (int)(left / 16f), c1 = (int)((left + w - 1f) / 16f);
                bool open = true;
                for (int y = feet + 1; open && y <= _top + BodyRows; y++)
                    for (int x = c0; x <= c1; x++)
                        if (SolidAt(x, y)) { open = false; break; }
                if (open && (float.IsNaN(best) || Math.Abs(left - p.position.X) < Math.Abs(best - p.position.X))) best = left;
            }
            return best;
        }

        // ---- 顺着绳到出口那一行 ----
        int TickRide(Player p)
        {
            var body = NavSnapshot.BodyOf(p);
            int row = body.FeetRow;
            if (!p.pulley)
            {
                // 滑到绳尾、脚踩在井底台子上:就是到了(出口在绳头,不用开口)
                if (body.Grounded && Run.ExitSide == 0 && Math.Abs(row - _target) <= BodyRows + 1)
                {
                    DiagLog.Write($"[nav2] 滑绳 到了井底,站在 {row} 行,{Run.EntryRow}→{row} 用了 {_phaseTicks}t");
                    Next(Ph.Done);
                    return 1;
                }
                // 脱手了:往下掉就按 Down 再抓(落到绳上就抓住),掉出去好几行就是真掉了
                if (Math.Abs(row - _lastRow) > 3) return Fail($"fell_off_rope {_lastRow}→{row}");
                if (p.velocity.Y > 0f) p.controlDown = true; else p.controlUp = true;
                FallGuard.Trust();
                if (++_stallTicks > 60) return Fail($"off_rope row={row}");
                return 0;
            }
            if (row != _lastRow) { _lastRow = row; _stallTicks = 0; }
            int dir = Math.Sign(_target - row);
            // 前面两行井里(不实心的格)有岩浆/蜂蜜:别往里滑。走廊采样时井是干净的,后来流进来的
            if (dir != 0)
            {
                int ahead = dir > 0 ? row + 1 : row - BodyRows;   // 往上爬看头顶上面那行
                for (int y = ahead; Math.Abs(y - ahead) <= 1; y += dir)
                    for (int x = Run.Col - 1; x <= Run.Col + 1; x++)
                        if (!SolidAt(x, y) && Hazard(x, y)) return Fail($"lava_in_shaft ({x},{y})");
            }
            float targetBottom = (_target + 1) * 16f - HoverPx;
            if (Math.Abs(targetBottom - body.Bottom) <= Steering.Tolerance + 1f && Math.Abs(body.Vy) <= 0.1f)
            {
                DiagLog.Write($"[nav2] 滑绳 到了 {row} 行(出口 {Run.ExitRow}),{Run.EntryRow}→{row} 用了 {_phaseTicks}t");
                if (Run.ExitSide == 0) { Next(Ph.Done); return 1; }
                Next(Ph.CarveOut);
                return 0;
            }
            var keys = default(ExecKeys);
            Steering.AlongRope(targetBottom, body, ref keys);
            p.controlUp = keys.Up;
            p.controlDown = keys.Down;
            if (++_stallTicks > RideStallTicks) return Fail($"ride_stalled row={row} 出口 {Run.ExitRow}");
            return 0;
        }

        // ---- 半路出井:挖开出口那边的井壁,脚下没地方站就垫一块 ----
        int TickCarveOut(Player p)
        {
            if (!p.pulley) return Fail("off_rope_while_carving");
            int s = Run.ExitSide;
            int row = NavSnapshot.FeetRowOf(p);
            int wall = Run.Col + 2 * s;
            for (int y = row - 2; y <= row; y++)
            {
                if (!SolidAt(wall, y)) continue;
                if (LavaBehind(wall, y)) return Fail($"exit_lava ({wall},{y})");
                return Mine(p, wall, y, "出井开口");
            }
            // 站法:身体压着井侧边和开口那两列(Col+s、Col+2s),脚下两格至少一格是实心
            if (!SolidAt(Run.Col + s, row + 1) && !SolidAt(wall, row + 1))
            {
                int slot = BlockSlot(p);
                if (slot < 0) { DiagLog.Write($"[nav2] 滑绳 出口 ({wall},{row + 1}) 脚下空着,身上没土石垫,交给 nav2"); Next(Ph.Done); return 1; }
                if (_swing != (wall, row + 1))
                {
                    if (!Reach.CanPlaceWith(p, wall, row + 1, p.inventory[slot])) return Fail($"exit_floor_out_of_reach ({wall},{row + 1})");
                    _swing = (wall, row + 1); _swingTicks = 0;
                    DiagLog.Write($"[nav2] 滑绳 出口脚下空着,垫一块 ({wall},{row + 1})");
                }
                if (++_swingTicks > SwingTicks) return Fail($"exit_floor_not_placed ({wall},{row + 1})");
                Use(p, slot, wall, row + 1);
                return 0;
            }
            DiagLog.Write($"[nav2] 滑绳 出口开好了 ({wall},{row - 2})~({wall},{row}),交给 nav2 走出去");
            Next(Ph.Done);
            return 1;
        }

        // 挖一格。挖空了下一 tick 接着挖下一格;挖太久算挖不动
        int Mine(Player p, int x, int y, string what)
        {
            if (_swing != (x, y)) { _swing = (x, y); _swingTicks = 0; DiagLog.Write($"[nav2] 滑绳 {what} 挖 ({x},{y})"); }
            if (++_swingTicks > SwingTicks) return Fail($"carve_stuck ({x},{y})");
            int pick = ClearWay.PickSlot(p);
            if (pick < 0) return Fail("no_pickaxe");
            if (!Reach.CanMineWith(p, x, y, p.inventory[pick])) return Fail($"carve_out_of_reach ({x},{y})");
            if (!DigTable.MineableWith(x, y, p.inventory[pick].pick)) return Fail($"carve_too_hard ({x},{y})");
            Use(p, pick, x, y);
            return 0;
        }

        static void Use(Player p, int slot, int x, int y)
        {
            Cursor.AimTile(x, y);
            p.selectedItem = slot;
            if (p.itemTime == 0) p.controlUseItem = true;
        }

        // 垫脚的土/石头,在背包里就搬上热键栏
        static int BlockSlot(Player p)
        {
            foreach (int type in new[] { Terraria.ID.ItemID.DirtBlock, Terraria.ID.ItemID.StoneBlock })
                for (int i = 0; i < 50 && i < p.inventory.Length; i++)
                {
                    var it = p.inventory[i];
                    if (it != null && !it.IsAir && it.type == type && it.stack > 0) return i < 10 ? i : PlaceAction.HomeSlot(i);
                }
            return -1;
        }

        static bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;

        static bool SolidAt(int x, int y)
        {
            if (!InBounds(x, y)) return false;
            var t = Main.tile[x, y];
            return t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
        }

        static bool Hazard(int x, int y)
        {
            if (!InBounds(x, y)) return false;
            var t = Main.tile[x, y];
            // 只有岩浆算危险。蜂蜜不伤人,只是慢(11-20 联机第六天 #20:世花平台中线底部 681~689 行是蜂蜜,滑绳报 lava_in_shaft 下不去)
            return t.LiquidAmount > 0 && t.LiquidType == Terraria.ID.LiquidID.Lava;
        }

        // 挖开这格会把岩浆放进井:它自己藏着,或者左右上挨着
        static bool LavaBehind(int x, int y)
        {
            bool Lava(int a, int b) => InBounds(a, b) && Main.tile[a, b].LiquidAmount > 0 && Main.tile[a, b].LiquidType == Terraria.ID.LiquidID.Lava;
            return Lava(x, y) || Lava(x - 1, y) || Lava(x + 1, y) || Lava(x, y - 1);
        }
    }
}
