using System;
using System.Collections.Generic;

namespace AiTerra.Nav.Core
{
    // 【钩爪上台子】(11-07 主播要的:寻路把钩爪算进去)。
    // 站着朝高处台子边沿那一格(或头顶的平台)打钩爪,被拉过去挂在它侧面(平台就拉进平台里),按跳翻上台面。
    // 原版机制,对过 tModLoader 2026.8 的 IL(Player.GrappleMovement / GetGrapplingForces / Update):
    //   钩头从人中心朝鼠标飞,碰到第一格实心(平台也算)就挂住,钩点在那格中心;
    //   挂住后每帧 velocity = 钩点 - 人中心,长度封顶 HookPullSpeed(宝石钩 11),照常过物块碰撞,撞上的那一轴停住;
    //   挂着时整段横移/跳跃/翅膀/重力都跳过,摔落起点一直重置,翅膀时间和二段跳回满;
    //   挂着按跳(新按下):velocity.Y 恰好是 0(人中心和钩点同高:挂在侧面或平台里)才给一跳,vy = -jumpSpeed、
    //   jump = jumpHeight/2;否则只是松手往下掉。松手后是普通空中物理,按住跳超过那几帧就接上翅膀。
    // 规划时逐帧仿真拉、松手、落地,结果确定;执行前对照真实世界再仿真一遍(Replays)。
    // 碰撞是简化版:实心(含半砖、斜坡)按整格挡,平台只在往下落、脚原来在平台上面时接住。
    public sealed class GrapplePlan
    {
        public float AimX { get; init; }            // 鼠标瞄的点(世界像素)。钩头朝它飞,挂在路上碰到的第一格
        public float AimY { get; init; }
        public TilePos Hook { get; init; }          // 钩住的那一格
        public bool Platform { get; init; }         // 钩的是平台(拉进去再跳上去)
        public float StartLeft { get; init; }       // 起跳站位的碰撞箱
        public float StartTop { get; init; }
        public int FlyTicks { get; init; }          // 钩头飞过去
        public int PullTicks { get; init; }         // 拉到停住
        public float HangLeft { get; init; }        // 停住时的碰撞箱
        public float HangTop { get; init; }
        public int ReleaseHold { get; init; }       // 松手那一帧起按住跳几帧(含翅膀飞行)
        // 【脱钩跳接二段跳】(12-01 主播:"地下复杂环境多用脱钩跳")。>0 时松手后第这么多帧新按一下跳出二段跳(前一帧松开),按住 ExtraJumpTicks+1 帧
        public int ReleaseExtraAt { get; init; }
        public int Steer { get; init; }             // -1 左 1 右
        public int SteerDelay { get; init; }        // 松手后第几帧开始按方向
        public int SteerTicks { get; init; }
        public int AirTicks { get; init; }          // 松手到落地
        public int LandCol { get; init; }
        public int LandRow { get; init; }
        public int ApexRow { get; init; }           // 松手后最高点脚所在行(绝对行号)
        public int Ticks { get; init; }             // 总耗时(含对位)
        public NavProfile Profile { get; init; }

        public bool HookHalf { get; init; }         // 钩住的是半砖:钩头中心在下半格
        // 挂着挖(GrappleSim.ReleaseFrom):拉停以后先把这条边的 Edits(Clear)挖掉,再松手。边上的 Edits 就是要挖的格
        public bool DigWhileHanging { get; init; }
        public float DigHangLeft { get; init; }     // 挖完接着拉到的地方(同高,从这里松手)。挂在墙边同高挖口子时等于 HangLeft/HangTop
        public float DigHangTop { get; init; }
        public float HookX => Hook.X * NavUnits.TilePx + NavUnits.TilePx / 2f;
        public float HookY => Hook.Y * NavUnits.TilePx + (HookHalf ? 12f : NavUnits.TilePx / 2f);

        // 【连钩】(11-16 主播:"为什么钩爪不能接钩爪的使用二次调整位置")。Lead = 先打的那一钩:从站位打出去、拉到半空停住
        // (只用 Lead 的 AimX/AimY/Hook/HookHalf/FlyTicks/PullTicks/HangLeft/HangTop)。停住后在 FireLeft/FireTop 打这一钩:
        // 单钩类钩爪(原版 ProjectileID.Sets.SingleGrappleHook)新钩一出手旧钩就收掉,人在新钩飞的这几帧里往下掉,
        // 挂上时人在 LatchLeft/LatchTop,再从那儿拉到 HangLeft/HangTop、松手翻上去。没有 Lead 时这三组都等于起跳站位
        public GrapplePlan Lead { get; init; }
        public float FireLeft { get; init; }
        public float FireTop { get; init; }
        public float LatchLeft { get; init; }
        public float LatchTop { get; init; }
        public bool Chained => Lead != null;
        // 【起跳空中出钩】(11-23 主播:"钩爪接跳跃+二段跳空中钩爪")。站着钩差一点够不着的台子:原地竖直起跳(按住跳),
        // JumpExtraAt>0 时第这么多帧新按一下二段跳,第 JumpFireAt 帧在最高点(FireLeft/FireTop)出钩;之后同连钩第二钩(人边掉边飞钩头)
        public bool JumpLead { get; init; }
        public int JumpFireAt { get; init; }
        public int JumpExtraAt { get; init; }
        // 多钩类(双钩这些)连钩:第一钩不收,人挂着不掉;第二钩挂上后两钩一起拉,原版 GetGrapplingForces 拉向挂住的钩头中心的平均
        public bool BothHooks => Lead != null && Profile != null && Profile.HookChain == HookChainKind.Both;
        public float PullX => BothHooks ? (Lead.HookX + HookX) / 2f : HookX;
        public float PullY => BothHooks ? (Lead.HookY + HookY) / 2f : HookY;
        public string HookChainNote() => Profile == null ? "?" : Profile.HookChain switch
        {
            HookChainKind.Drop => "单钩,出手就掉",
            HookChainKind.Swap => "双钩,挂上换钩",
            _ => "多钩,拉向中点"
        };
    }

    public static class GrappleSim
    {
        // 落点至少比起点高这么多行才打钩爪。矮的普通跳就上去了
        public const int MinRise = 5;
        // 钩头飞到钩点时离人中心不能超过射程;钩点按格中心算,钩头碰到格边就挂,留一点余量
        public const float RangeMargin = 10f;
        // 按钩爪键到钩头真飞出去、挂住到能按跳,各留几帧
        public const int FireLatency = 2;
        public const int ReleaseLatency = 2;
        const int MaxPullTicks = 90;
        const int MaxAirTicks = 160;
        // 钩头每帧先查压着的格再往前飞,按 x 从左到右、y 从上到下找第一格能挂的。
        // 查的是钩头中心周围 10x10 的小框,不是弹幕本身 18x18 的碰撞箱(AI_007:Center-5 起 10 像素,严格大于/小于格边)。
        // 以前按 18 算,钩头离墙还差 4 像素就算挂上,原版其实贴着墙面接着飞、挂到更高一格:
        // 11-07 地牢 (5924,491) 同一个钩连失败 8 次,每次人都停在模型上面正好一格(真-模 dy=-16)
        const double LatchBox = 10;
        // 规划时钩头路线要留的余量(像素),见 TryPlan
        const double LatchMargin = 3;
        const int MaxHookFlyTicks = 120;

        // 身体不能碰的格(实心和未知另外按碰撞算)
        const NavCellFlags BodyForbidden = NavCellFlags.Lava | NavCellFlags.Hazard | NavCellFlags.Honey
            | NavCellFlags.Water | NavCellFlags.Wade;

        // 松手后的按键变体,按常用程度排:先试的成了就不再试。Hold 从松手那一帧算
        static readonly (int Hold, int Delay, int Ticks)[] Releases =
        {
            (8, 0, 1000), (8, 3, 1000), (8, 6, 1000), (8, 0, 10), (8, 3, 8), (8, 10, 1000)
        };
        // 带翅膀时多几种:松手后接着飞一段再翻上去(台面比挂点高不少时)
        static readonly (int Hold, int Delay, int Ticks)[] WingReleases =
        {
            (20, 10, 1000), (32, 20, 1000), (20, 0, 1000)
        };

        // 这一格能当钩点。原版(AI_007_GrapplingHooks_CanTileBeLatchedOnTo)要 Main.tileSolid 而且没虚化:
        // 实心、平台、关着的门都挂得上;桌子、书架这类只有顶面能踩的家具 tileSolid 是 false,钩头直接穿过去(地牢里很多)
        public static bool Latchable(in NavCell c) =>
            !c.Has(NavCellFlags.Unknown)
            && (c.Has(NavCellFlags.Solid | NavCellFlags.Door) || c.Has(NavCellFlags.PlatTop) && !c.Has(NavCellFlags.Furniture));

        // 挂住后钩头中心放在那格"看得见的框"中心(WorldGen.GetTileVisualHitbox):半砖只有下半格,中心低 4 像素
        public static double HookCenterY(in NavCell c, int row) =>
            row * NavUnits.TilePx + (c.Shape == TileShape.HalfBlock ? 12 : 8);

        // 从这个站位朝钩点格 spot 打钩爪、翻上去。成了返回计划,To = (LandCol, LandRow)。
        // 瞄准点试几个:格中心、靠人那一侧的上角、角上面一点(从下面斜着打台子边沿,瞄中心会先擦到下面那格崖壁)。
        // 实际挂在哪格按钩头飞行仿真算,挂到别的格也照样往下算,只要最后翻得上去
        public static GrapplePlan TryPlan(in GridOverlay w, NavProfile p, in PxBox start, TilePos spot, int side, bool platform, ref bool sawUnknown)
        {
            double cx = start.Left + p.WidthPx / 2, cy = start.Top + p.HeightPx / 2;
            double sx = spot.X * NavUnits.TilePx, sy = spot.Y * NavUnits.TilePx;
            double cornerX = side < 0 ? sx + 1 : side > 0 ? sx + 15 : sx + 8;
            var aims = new (double X, double Y)[]
            {
                (sx + 8, sy + 8), (cornerX, sy + 1), (cornerX, sy - 5)
            };
            TilePos? tried = null;
            foreach (var (ax, ay) in aims)
            {
                var latch = FlyHook(w, p, cx, cy, ax, ay, out int fly, ref sawUnknown);
                if (latch is not { } hook || hook == tried) continue;
                tried = hook;
                // 擦边的钩法不用:判定框放大、缩小 LatchMargin 像素各飞一遍,挂的都是同一格才算数。
                // 人站位差一两像素、鼠标坐标取整,钩头路线就偏一点,擦着别的格角飞过去的钩法真实里会挂到那格角上
                // (11-07 地牢 (5915,508):模型钩头离一格宽小石柱顶角差 1 像素擦过去,真实挂在柱顶,人被挡在下面 80 像素)
                if (FlyHook(w, p, cx, cy, ax, ay, out _, ref sawUnknown, LatchBox + 2 * LatchMargin) != hook
                    || FlyHook(w, p, cx, cy, ax, ay, out _, ref sawUnknown, LatchBox - 2 * LatchMargin) != hook) continue;
                var plan = PlanFrom(w, p, start, start.Left, start.Top, ax, ay, hook, fly, platform, ref sawUnknown);
                if (plan != null) return plan;
            }
            return null;
        }

        // 连钩:站位够不着/打不到这个台子边沿,先往别处打一钩挂到半空,停住了再打它。
        // 先打的那一钩试几个方向:直接朝台子(中间有东西就挂在那上面)、正上方、台子那一列的上方、
        // 台子靠人这一侧下面的崖壁(高崖先钩半腰再钩顶)。第二钩从挂停的地方按 TryPlan 同样的三个瞄准点试
        public const int MaxChainLeads = 6;
        public static GrapplePlan TryChain(in GridOverlay w, NavProfile p, in PxBox start, TilePos spot, int side, bool platform, ref bool sawUnknown, List<ChainAnchor> anchors = null)
        {
            double cx = start.Left + p.WidthPx / 2, cy = start.Top + p.HeightPx / 2;
            double sx = spot.X * NavUnits.TilePx + 8, sy = spot.Y * NavUnits.TilePx + 8;
            double range = p.HookRangePx - RangeMargin;
            var leads = LeadAims(w, p, cx, cy, spot, side, anchors ?? Anchors(w, p, start));
            var seen = new HashSet<TilePos>();
            int tries = 0;
            foreach (var (ax, ay) in leads)
            {
                if (++tries > MaxChainLeads) break;
                var latch = FlyHook(w, p, cx, cy, ax, ay, out int fly, ref sawUnknown);
                if (latch is not { } lead || lead == spot || !seen.Add(lead)) continue;
                if (FlyHook(w, p, cx, cy, ax, ay, out _, ref sawUnknown, LatchBox + 2 * LatchMargin) != lead
                    || FlyHook(w, p, cx, cy, ax, ay, out _, ref sawUnknown, LatchBox - 2 * LatchMargin) != lead) continue;
                double lhx = lead.X * NavUnits.TilePx + 8, lhy = HookCenterY(w[lead.X, lead.Y], lead.Y);
                double left = start.Left, top = start.Top;
                int pull = Pull(w, p, ref left, ref top, lhx, lhy, ref sawUnknown);
                if (pull < 0) continue;
                // 挂停的地方得比站位高(或者横着挪了两格以上),第二钩够得着台子
                if (top > start.Top - NavUnits.TilePx && Math.Abs(left - start.Left) < 2 * NavUnits.TilePx) continue;
                double hcx = left + p.WidthPx / 2, hcy = top + p.HeightPx / 2;
                if ((sx - hcx) * (sx - hcx) + (sy - hcy) * (sy - hcy) > range * range) continue;
                var leadPlan = new GrapplePlan
                {
                    AimX = (float)ax, AimY = (float)ay, Hook = lead, HookHalf = w[lead.X, lead.Y].Shape == TileShape.HalfBlock,
                    StartLeft = start.Left, StartTop = start.Top, FlyTicks = fly, PullTicks = pull,
                    HangLeft = (float)left, HangTop = (float)top, Profile = p
                };
                var second = SecondHook(w, p, start, leadPlan, spot, side, platform, ref sawUnknown);
                if (second != null) return second;
            }
            return null;
        }

        // 射程里挂得上、朝人那面露着的格。只看站位,和要上的台子无关:同一个站位试几个台子时共用(11-16 联机洞里每次展开都全扫一遍,钩爪占规划四成)
        public readonly record struct ChainAnchor(TilePos Tile, double X, double Y, int Fx);
        public static List<ChainAnchor> Anchors(in GridOverlay w, NavProfile p, in PxBox start)
        {
            double cx = start.Left + p.WidthPx / 2, cy = start.Top + p.HeightPx / 2;
            double range = p.HookRangePx - RangeMargin;
            int reach = (int)(range / NavUnits.TilePx) + 1;
            int ccol = Col(cx), crow = Row(cy);
            var list = new List<ChainAnchor>();
            for (int y = crow - reach; y <= crow; y++)
                for (int x = ccol - reach; x <= ccol + reach; x++)
                {
                    var c = w[x, y];
                    if (!Latchable(c)) continue;
                    double hx = x * NavUnits.TilePx + 8, hy = y * NavUnits.TilePx + 8;
                    if ((hx - cx) * (hx - cx) + (hy - cy) * (hy - cy) > range * range) continue;
                    // 挂上后人在这格靠人那一侧(或下面):那一面得空着
                    int fx = Math.Sign(cx - hx);
                    bool open = fx != 0 && !w[x + fx, y].Has(NavCellFlags.Solid | NavCellFlags.Unknown) || !w[x, y + 1].Has(NavCellFlags.Solid | NavCellFlags.Unknown);
                    if (open) list.Add(new ChainAnchor(new TilePos(x, y), hx, hy, fx));
                }
            return list;
        }

        // 第一钩打哪:Anchors 里挂上后离台子在射程 85% 以内、比现在离台子近、从那儿到台子边沿一路没实心挡着的,
        // 按离台子近排取前 4 个(瞄格中心);再补两个崖壁半腰(台子正下方 4 行、8 行:高崖先钩半腰,再钩顶或者跳上去)
        static List<(double X, double Y)> LeadAims(in GridOverlay w, NavProfile p, double cx, double cy, TilePos spot, int side, List<ChainAnchor> anchors)
        {
            double range = p.HookRangePx - RangeMargin;
            double sx = spot.X * NavUnits.TilePx + 8, sy = spot.Y * NavUnits.TilePx + 8;
            // 第二钩瞄的点:台子靠人那一侧的上角
            double tx = side < 0 ? sx - 7 : side > 0 ? sx + 7 : sx, ty = sy - 7;
            double here2 = (sx - cx) * (sx - cx) + (sy - cy) * (sy - cy);
            var cand = new List<(double X, double Y, double D)>();
            foreach (var a in anchors)
            {
                if (a.Tile == spot) continue;
                double d2 = Math.Sqrt((a.X - tx) * (a.X - tx) + (a.Y - ty) * (a.Y - ty));
                if (d2 > range * 0.85 || d2 < 3 * NavUnits.TilePx || d2 * d2 >= here2) continue;
                if (!Clear(w, a.X + a.Fx * 12, a.Y, tx, ty, spot, a.Tile)) continue;
                cand.Add((a.X, a.Y, d2));
            }
            cand.Sort
((a, b) => a.D.CompareTo(b.D));
            var aims = new List<(double X, double Y)>();
            foreach (var c in cand)
            {
                // 同一片墙上挨着的格只要一个
                if (aims.Exists(a => Math.Abs(a.X - c.X) + Math.Abs(a.Y - c.Y) < 3 * NavUnits.TilePx)) continue;
                aims.Add((c.X, c.Y));
                if (aims.Count >= 4) break;
            }
            aims.Add((sx, sy + 64));
            aims.Add((sx, sy + 128));
            return aims;
        }

        // 两点连线上(每 6 像素一查)没有实心、未知格;两头那两格不算
        static bool Clear(in GridOverlay w, double x0, double y0, double x1, double y1, TilePos endA, TilePos endB)
        {
            double dx = x1 - x0, dy = y1 - y0;
            int n = (int)(Math.Sqrt(dx * dx + dy * dy) / 6) + 1;
            for (int i = 1; i < n; i++)
            {
                var t = new TilePos(Col(x0 + dx * i / n), Row(y0 + dy * i / n));
                if (t == endA || t == endB) continue;
                if (w[t.X, t.Y].Has(NavCellFlags.Solid | NavCellFlags.Unknown)) return false;
            }
            return true;
        }

        static GrapplePlan SecondHook(in GridOverlay w, NavProfile p, in PxBox start, GrapplePlan lead, TilePos spot, int side, bool platform, ref bool sawUnknown)
        {
            double fl = lead.HangLeft, ft = lead.HangTop;
            bool falls = p.HookSingle;
            // Drop 类出手就掉;Swap(双钩)人挂着不掉、挂上后只往新钩拉;Both 两钩一起拉,拉向两钩中心的平均
            double cx = fl + p.WidthPx / 2;
            double sx = spot.X * NavUnits.TilePx, sy = spot.Y * NavUnits.TilePx;
            double cornerX = side < 0 ? sx + 1 : side > 0 ? sx + 15 : sx + 8;
            var aims = new (double X, double Y)[] { (sx + 8, sy + 8), (cornerX, sy + 1), (cornerX, sy - 5) };
            TilePos? tried = null;
            foreach (var (ax, ay) in aims)
            {
                var latch = FlyHookFalling(w, p, falls, fl, ft, ax, ay, out int fly, out double ll, out double lt, ref sawUnknown);
                if (latch is not { } hook || hook == tried || hook == lead.Hook) continue;
                tried = hook;
                if (FlyHookFalling(w, p, falls, fl, ft, ax, ay, out _, out _, out _, ref sawUnknown, LatchBox + 2 * LatchMargin) != hook
                    || FlyHookFalling(w, p, falls, fl, ft, ax, ay, out _, out _, out _, ref sawUnknown, LatchBox - 2 * LatchMargin) != hook) continue;
                double? mx = null, my = null;
                if (p.HookChain == HookChainKind.Both)
                {
                    mx = (lead.HookX + hook.X * NavUnits.TilePx + 8) / 2;
                    my = (lead.HookY + HookCenterY(w[hook.X, hook.Y], hook.Y)) / 2;
                }
                var plan = PlanFrom(w, p, start, ll, lt, ax, ay, hook, fly, platform, ref sawUnknown, mx, my);
                if (plan == null) continue;
                return new GrapplePlan
                {
                    AimX = plan.AimX, AimY = plan.AimY, Hook = plan.Hook, Platform = plan.Platform, HookHalf = plan.HookHalf,
                    StartLeft = plan.StartLeft, StartTop = plan.StartTop,
                    FlyTicks = plan.FlyTicks, PullTicks = plan.PullTicks, HangLeft = plan.HangLeft, HangTop = plan.HangTop,
                    ReleaseHold = plan.ReleaseHold, ReleaseExtraAt = plan.ReleaseExtraAt, Steer = plan.Steer, SteerDelay = plan.SteerDelay, SteerTicks = plan.SteerTicks,
                    AirTicks = plan.AirTicks, LandCol = plan.LandCol, LandRow = plan.LandRow, ApexRow = plan.ApexRow,
                    // 先打的一钩:出手 + 飞 + 拉;松开钩爪键一帧再按(新按下才出第二钩)+ 出手延迟;后面同单钩
                    Ticks = FireLatency + lead.FlyTicks + lead.PullTicks + 1 + plan.Ticks,
                    Profile = p,
                    Lead = lead,
                    FireLeft = lead.HangLeft, FireTop = lead.HangTop,
                    LatchLeft = (float)ll, LatchTop = (float)lt,
                };
            }
            return null;
        }

        // 竖直起跳(不按方向)一路按住跳的轨迹:下标 = 起跳后第几帧,[0] = 起跳站位。useExtra 时第一跳到顶(vy 变正)那一帧新按一下二段跳
        // (执行时前一帧松开)。每帧和 Release 一样:按住且 jump>0 时 vy=-JumpSpeed(撞头 vy==0 就停),然后加重力。落地或 MaxAirTicks 为止
        static List<(double L, double T)> JumpPath(in GridOverlay w, NavProfile p, double left, double top, bool useExtra, out int extraAt, ref bool sawUnknown)
        {
            extraAt = 0;
            var path = new List<(double, double)> { (left, top) };
            double vx = 0, vy = -p.JumpSpeed;
            int jump = p.JumpHeightTicks;
            bool extra = useExtra && p.ExtraJumps && p.ExtraJumpTicks > 0;
            if (!Move(w, p, ref left, ref top, ref vx, ref vy, out _, ref sawUnknown)) return null;
            path.Add((left, top));
            for (int t = 2; t <= MaxAirTicks; t++)
            {
                if (jump > 0)
                {
                    if (vy == 0) jump = 0;
                    else { vy = -p.JumpSpeed; jump--; }
                }
                vy = Math.Min(vy + p.Gravity, p.MaxFallSpeed);
                if (extra && vy >= 0 && jump == 0) { extra = false; extraAt = t; vy = -p.JumpSpeed; jump = p.ExtraJumpTicks; }
                if (!Move(w, p, ref left, ref top, ref vx, ref vy, out bool floor, ref sawUnknown)) return null;
                path.Add((left, top));
                if (floor && vy >= 0) break;
            }
            return path;
        }

        // 起跳途中第 fire 帧按钩爪键:钩头在 fire+FireLatency 帧从人中心出手朝瞄准点飞,人照着轨迹继续跳/掉;
        // 射程按每帧人现在的中心算。返回挂住的格,out 挂上那一帧人的碰撞箱
        static TilePos? FlyHookJumping(in GridOverlay w, NavProfile p, List<(double L, double T)> path, int fire, double ax, double ay,
            out int ticks, out double latchLeft, out double latchTop, ref bool sawUnknown, double box = LatchBox)
        {
            ticks = 0; latchLeft = 0; latchTop = 0;
            int s0 = fire + FireLatency;
            if (s0 >= path.Count) return null;
            double cx = path[s0].L + p.WidthPx / 2, cy = path[s0].T + p.HeightPx / 2;
            double dx = ax - cx, dy = ay - cy;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1) return null;
            double speed = Math.Max(1, p.HookShootSpeed);
            double hvx = dx / len * speed, hvy = dy / len * speed;
            double range = p.HookRangePx - RangeMargin;
            double hx = cx, hy = cy;
            for (int k = 1; k <= MaxHookFlyTicks; k++)
            {
                int t = s0 + k;
                if (t >= path.Count) return null;
                var (l, tp0) = path[t];
                double pcx = l + p.WidthPx / 2, pcy = tp0 + p.HeightPx / 2;
                if ((hx - pcx) * (hx - pcx) + (hy - pcy) * (hy - pcy) > range * range) return null;
                double bl = hx - box / 2, bt = hy - box / 2;
                int x0 = Col(bl), x1 = Col(bl + box - 0.001), y0 = Row(bt), y1 = Row(bt + box - 0.001);
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                    {
                        var c = w[x, y];
                        if (c.Has(NavCellFlags.Unknown)) { sawUnknown = true; return null; }
                        if (Latchable(c)) { ticks = FireLatency + k; latchLeft = l; latchTop = tp0; return new TilePos(x, y); }
                    }
                hx += hvx;
                hy += hvy;
            }
            return null;
        }

        public static bool JumpHookTrace;
        public static double AimJitterPx = 6;

        // 起跳空中出钩:竖直起跳(有二段跳先试带二段跳的),上升途中挑一帧出钩(钩头飞到时人差不多在最高点),之后同连钩第二钩:
        // 挂上那一帧松开跳键,拉到停住、按跳翻上去。执行:GrappleExec Phase.JumpLead
        public static GrapplePlan TryJumpHook(in GridOverlay w, NavProfile p, in PxBox start, TilePos spot, int side, bool platform, ref bool sawUnknown)
        {
            int startFeet = Row(start.Top + p.HeightPx - 0.001);
            double sx = spot.X * NavUnits.TilePx, sy = spot.Y * NavUnits.TilePx;
            double cornerX = side < 0 ? sx + 1 : side > 0 ? sx + 15 : sx + 8;
            var aims = new (double X, double Y)[] { (sx + 8, sy + 8), (cornerX, sy + 1), (cornerX, sy - 5), (cornerX, sy - 14), (sx + 8, sy - 10) };   // 后两个瞄台子上方:钩头从角上擦过去挂在顶面,不容易挂到下一行
            foreach (bool useExtra in p.ExtraJumps ? new[] { true, false } : new[] { false })
            {
                var path = JumpPath(w, p, start.Left, start.Top, useExtra, out int extraAt, ref sawUnknown);
                if (path == null || path.Count < 4) continue;
                double minTop = double.MaxValue; int apex = 0;
                for (int i = 0; i < path.Count; i++) if (path[i].T < minTop) { minTop = path[i].T; apex = i; }
                if (Row(minTop + p.HeightPx - 0.001) > startFeet - 2) continue;   // 头顶低,跳不起来
                foreach (var (ax, ay) in aims)
                {
                    for (int fire = 1; fire <= apex; fire++)
                    {
                        var latch = FlyHookJumping(w, p, path, fire, ax, ay, out int fly, out double ll, out double lt, ref sawUnknown);
                        if (latch is not { } hook) continue;
                        if (JumpHookTrace) Console.WriteLine($"    起跳钩 台子({spot.X},{spot.Y}) 二段跳={useExtra} 第{fire}帧出钩 瞄({ax / 16:0.0},{ay / 16:0.0}) -> 挂({hook.X},{hook.Y}) 挂时({ll:0},{lt:0})");
                        if (FlyHookJumping(w, p, path, fire, ax, ay, out _, out _, out _, ref sawUnknown, LatchBox + 2 * LatchMargin) != hook
                            || FlyHookJumping(w, p, path, fire, ax, ay, out _, out _, out _, ref sawUnknown, LatchBox - 2 * LatchMargin) != hook) continue;
                        // 出钩早一帧、晚一帧也要挂同一格(11-23 实机:模型第 6 帧出钩挂 (3262,466),实际挂到下面一行 (3262,467),
                        // 拉的方向偏 2 度,顶在台子底下。按键到钩头真飞出去差一两帧很常见)
                        if (fire < 1 || FlyHookJumping(w, p, path, fire - 1, ax, ay, out _, out _, out _, ref sawUnknown) != hook
                            || FlyHookJumping(w, p, path, fire + 1, ax, ay, out _, out _, out _, ref sawUnknown) != hook)
                        {
                            if (JumpHookTrace) Console.WriteLine("      早/晚一帧出钩挂的格不一样,不用");
                            continue;
                        }
                        // 瞄准点上下左右差 6px 也挂同一格(同一次实机:按"早晚一帧"查过还是挂低一行;跳的时候镜头在动,鼠标换算到世界坐标会偏几像素)
                        bool aimSteady = true;
                        foreach (var (dx, dy) in new[] { (0.0, -AimJitterPx), (0.0, AimJitterPx), (-AimJitterPx, 0.0), (AimJitterPx, 0.0) })
                            if (FlyHookJumping(w, p, path, fire, ax + dx, ay + dy, out _, out _, out _, ref sawUnknown) != hook) { aimSteady = false; break; }
                        if (!aimSteady)
                        {
                            if (JumpHookTrace) Console.WriteLine("      瞄准差几像素挂的格不一样,不用");
                            continue;
                        }
                        var plan = PlanFrom(w, p, start, ll, lt, ax, ay, hook, fly, platform, ref sawUnknown);
                        if (JumpHookTrace) Console.WriteLine($"      拉+松手 {(plan == null ? "不成" : $"落({plan.LandCol},{plan.LandRow})")}");
                        if (plan == null) continue;
                        // 【挂上时的位置差几像素也要落同一处】(11-23 实机 (3256,486) 钩 (3262,466):挂上时人比模型高 4px,
                        // 拉的路上擦着台子左下角,模型贴着侧面滑上去、实际顶在台子底下)。起跳途中挂钩,挂上那一刻人在动,比站着钩不准
                        bool steady = true;
                        foreach (var (ox, oy) in new[] { (0.0, -4.0), (0.0, 4.0), (-2.0, 0.0), (2.0, 0.0) })
                        {
                            var q = PlanFrom(w, p, start, ll + ox, lt + oy, ax, ay, hook, fly, platform, ref sawUnknown);
                            if (q == null || q.LandCol != plan.LandCol || q.LandRow != plan.LandRow || Math.Abs(q.HangLeft - plan.HangLeft) > 3 || Math.Abs(q.HangTop - plan.HangTop) > 3)
                            { steady = false; break; }
                        }
                        if (JumpHookTrace) Console.WriteLine($"      挂点差几像素 {(steady ? "照样落同一处" : "落点会变,不用")}");
                        if (!steady) continue;
                        return new GrapplePlan
                        {
                            AimX = plan.AimX, AimY = plan.AimY, Hook = plan.Hook, Platform = plan.Platform, HookHalf = plan.HookHalf,
                            StartLeft = plan.StartLeft, StartTop = plan.StartTop,
                            FlyTicks = plan.FlyTicks, PullTicks = plan.PullTicks, HangLeft = plan.HangLeft, HangTop = plan.HangTop,
                            ReleaseHold = plan.ReleaseHold, ReleaseExtraAt = plan.ReleaseExtraAt, Steer = plan.Steer, SteerDelay = plan.SteerDelay, SteerTicks = plan.SteerTicks,
                            AirTicks = plan.AirTicks, LandCol = plan.LandCol, LandRow = plan.LandRow, ApexRow = Math.Min(plan.ApexRow, Row(minTop + p.HeightPx - 0.001)),
                            Ticks = fire + plan.Ticks,
                            Profile = p,
                            JumpLead = true, JumpFireAt = fire, JumpExtraAt = extraAt > 0 && extraAt <= fire + fly ? extraAt : 0,
                            FireLeft = (float)path[Math.Min(path.Count - 1, fire + FireLatency)].L, FireTop = (float)path[Math.Min(path.Count - 1, fire + FireLatency)].T,
                            LatchLeft = (float)ll, LatchTop = (float)lt,
                        };
                    }
                }
            }
            return null;
        }

        // 执行前复核用:同样的起跳 + 第 JumpFireAt 帧出钩,挂住的格和挂上时的位置
        static TilePos? ReplayJumpLead(in GridOverlay w, NavProfile p, GrapplePlan plan, out double left, out double top, ref bool unknown)
        {
            left = plan.StartLeft; top = plan.StartTop;
            var path = JumpPath(w, p, plan.StartLeft, plan.StartTop, plan.JumpExtraAt > 0, out int ex, ref unknown);
            if (path == null || plan.JumpExtraAt > 0 && ex != plan.JumpExtraAt) return null;
            return FlyHookJumping(w, p, path, plan.JumpFireAt, plan.AimX, plan.AimY, out _, out left, out top, ref unknown);
        }

        // 挂在半空打第二钩:单钩类出手那一帧旧钩就收掉,人从静止开始往下掉,钩头同时从出手时的人中心往前飞;
        // 射程每帧按人现在的中心算(原版 AI_007 看的是 owner.Center)。返回挂住的格,out 人挂上那一帧的碰撞箱
        static TilePos? FlyHookFalling(in GridOverlay w, NavProfile p, bool falls, double left, double top, double ax, double ay,
            out int ticks, out double latchLeft, out double latchTop, ref bool sawUnknown, double box = LatchBox)
        {
            ticks = 0; latchLeft = left; latchTop = top;
            double cx = left + p.WidthPx / 2, cy = top + p.HeightPx / 2;
            double dx = ax - cx, dy = ay - cy;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1) return null;
            double speed = Math.Max(1, p.HookShootSpeed);
            double hvx = dx / len * speed, hvy = dy / len * speed;
            double range = p.HookRangePx - RangeMargin;
            double hx = cx, hy = cy, vx = 0, vy = 0;
            for (int t = 1; t <= MaxHookFlyTicks; t++)
            {
                // 多钩类:第一钩还挂着,人不动
                if (falls)
                {
                    vy = Math.Min(vy + p.Gravity, p.MaxFallSpeed);
                    if (!Move(w, p, ref left, ref top, ref vx, ref vy, out _, ref sawUnknown)) return null;
                }
                double pcx = left + p.WidthPx / 2, pcy = top + p.HeightPx / 2;
                if ((hx - pcx) * (hx - pcx) + (hy - pcy) * (hy - pcy) > range * range) return null;
                double l = hx - box / 2, tp = hy - box / 2;
                int x0 = Col(l), x1 = Col(l + box - 0.001), y0 = Row(tp), y1 = Row(tp + box - 0.001);
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                    {
                        var c = w[x, y];
                        if (c.Has(NavCellFlags.Unknown)) { sawUnknown = true; return null; }
                        if (Latchable(c)) { ticks = t; latchLeft = left; latchTop = top; return new TilePos(x, y); }
                    }
                hx += hvx;
                hy += hvy;
            }
            return null;
        }

        static GrapplePlan PlanFrom(in GridOverlay w, NavProfile p, in PxBox start, double pullLeft, double pullTop, double ax, double ay, TilePos hook, int fly, bool platform, ref bool sawUnknown,
            double? pullX = null, double? pullY = null)
        {
            bool half = w[hook.X, hook.Y].Shape == TileShape.HalfBlock;
            // 拉向的点:单钩是钩点;多钩类连钩是两钩中心的平均
            double hx = pullX ?? hook.X * NavUnits.TilePx + 8, hy = pullY ?? HookCenterY(w[hook.X, hook.Y], hook.Y);
            double left = pullLeft, top = pullTop;
            int pull = Pull(w, p, ref left, ref top, hx, hy, ref sawUnknown);
            if (pull < 0) return null;
            // 只在人中心和钩点同高时按跳才是一跳(原版要 velocity.Y == 0)
            if (Math.Abs(top + p.HeightPx / 2 - hy) > 0.05) return null;

            int startFeet = Row(start.Top + p.HeightPx - 0.001);
            int steerTo = Math.Sign(hx - (left + p.WidthPx / 2));
            foreach (var r in Variants(p))
                foreach (int steer in steerTo == 0 ? new[] { 0, -1, 1 } : new[] { steerTo })
                {
                    var land = Release(w, p, left, top, hx, hy, r.Hold, steer, r.Delay, r.Ticks, ref sawUnknown, r.Extra);
                    if (land == null || land.Value.Row > startFeet - MinRise) continue;
                    if (!StableLanding(w, p, left, top, hx, hy, r, steer, land.Value.Row, ref sawUnknown)) continue;
                    var (col, row, air, apex) = land.Value;
                    return new GrapplePlan
                    {
                        AimX = (float)ax, AimY = (float)ay,
                        Hook = hook, Platform = platform, HookHalf = half,
                        StartLeft = start.Left, StartTop = start.Top,
                        FireLeft = start.Left, FireTop = start.Top, LatchLeft = start.Left, LatchTop = start.Top,
                        FlyTicks = fly, PullTicks = pull, HangLeft = (float)left, HangTop = (float)top,
                        ReleaseHold = r.Hold, ReleaseExtraAt = r.Extra, Steer = steer, SteerDelay = r.Delay, SteerTicks = r.Ticks,
                        AirTicks = air, LandCol = col, LandRow = row, ApexRow = apex,
                        Ticks = FireLatency + fly + pull + ReleaseLatency + air,
                        Profile = p
                    };
                }
            return null;
        }

        // ── 挂着挖(11-23 主播批的"钩爪+挖掘",见 side-session-notes/hook-dig-proposal-1123.md) ──
        // 钩住侧上方的墙、拉到贴墙停住(人中心和钩点同高,按跳才是一跳),挂着把墙里一个身子大的口子挖开,再松手翻进去。
        // 没方块没绳时爬竖井/大洞(地下狩猎 1123_070238 洞底 41 行竖井)。规划分两步:Hang 在原地图上算挂点,
        // EdgeGen 挑要挖的格,ReleaseFrom 在挖完的地图上算松手落点。执行同 GrappleExec,拉停以后多一段"挂着挖"
        // 两种挂法:
        //   同高(Level):拉到贴墙停住,人中心和钩点同高,按跳就是一跳。挂着往墙里挖口子(同高或高一行),翻进去
        //   顶住(不同高):钩在头顶石头的侧面/底面,拉到被头顶的格挡住,离钩点还差几十像素。挂着把挡在身子和钩点之间的格挖掉,
        //     原版接着往钩点拉,拉到同高再按跳翻上去。原版挂着时不同高按跳只是松手往下掉,所以必须先挖到能拉上去
        public readonly record struct HangSpot(TilePos Hook, bool Half, bool Platform, int Fly, int Pull, double Left, double Top, double Hx, double Hy, float Ax, float Ay, bool Level);

        public static string DebugFly(in GridOverlay w, NavProfile p, in PxBox start, double ax, double ay)
        {
            bool u = false; double cx = start.Left + p.WidthPx / 2, cy = start.Top + p.HeightPx / 2;
            var t = FlyHook(w, p, cx, cy, ax, ay, out int fly, ref u);
            if (t is not { } hook) return u ? "未知" : "没挂上";
            var cell = w[hook.X, hook.Y]; double hx = hook.X * NavUnits.TilePx + 8, hy = HookCenterY(cell, hook.Y);
            double left = start.Left, top = start.Top; int pull = Pull(w, p, ref left, ref top, hx, hy, ref u);
            var big = FlyHook(w, p, cx, cy, ax, ay, out _, ref u, LatchBox + 2 * LatchMargin); var small = FlyHook(w, p, cx, cy, ax, ay, out _, ref u, LatchBox - 2 * LatchMargin);
            return $"钩({hook.X},{hook.Y}) 拉{pull} 停({left:0},{top:0}) 差高{top + p.HeightPx / 2 - hy:0.0} 大框{(big is { } b ? $"({b.X},{b.Y})" : "无")} 小框{(small is { } s ? $"({s.X},{s.Y})" : "无")}";
        }

        // 从站位朝 (ax,ay) 打钩、拉到停住。擦边的钩法不用(同 TryPlan:判定框放大缩小各飞一遍,挂的都是同一格)
        // loose:判定框放大缩小挂在同一列、上下差一格以内也算(两格宽的竖井里钩头贴着井壁竖直往上飞,挂在哪一格对钩头大小很敏感,
        // 严格的话一个挂点都没有;11-23 测试世界 40 行竖井 10 个瞄准点全被擦边检查否掉)。执行时挂得不对 GrappleExec 报 dig_hang_off 交回重规划
        public static HangSpot? Hang(in GridOverlay w, NavProfile p, in PxBox start, double ax, double ay, ref bool sawUnknown, bool loose = false)
        {
            double cx = start.Left + p.WidthPx / 2, cy = start.Top + p.HeightPx / 2;
            if (FlyHook(w, p, cx, cy, ax, ay, out int fly, ref sawUnknown) is not { } hook) return null;
            bool Near(TilePos? t) => t is { } q && (q == hook || loose && q.X == hook.X && Math.Abs(q.Y - hook.Y) <= 1);
            if (!Near(FlyHook(w, p, cx, cy, ax, ay, out _, ref sawUnknown, LatchBox + 2 * LatchMargin))
                || !Near(FlyHook(w, p, cx, cy, ax, ay, out _, ref sawUnknown, LatchBox - 2 * LatchMargin))) return null;
            var cell = w[hook.X, hook.Y];
            double hx = hook.X * NavUnits.TilePx + 8, hy = HookCenterY(cell, hook.Y);
            double left = start.Left, top = start.Top;
            int pull = Pull(w, p, ref left, ref top, hx, hy, ref sawUnknown);
            if (pull < 0) return null;
            bool platform = cell.Has(NavCellFlags.PlatTop) && !cell.Has(NavCellFlags.Solid);
            return new HangSpot(hook, cell.Shape == TileShape.HalfBlock, platform, fly, pull, left, top, hx, hy, (float)ax, (float)ay,
                Math.Abs(top + p.HeightPx / 2 - hy) <= 0.05);
        }

        // 【挂点不稳时三种都算】(11-23 挂着挖 B)。两格宽竖井里钩头贴着井壁竖直飞,判定框大几像素、小几像素就挂到同一面墙
        // 上下差 3~5 行的格,Hang 判不稳返回空。挂着挖的边执行时会按真实挂点现算口子(GrappleExec.Adapt),
        // 所以这里把标准、大框、小框三种挂法都算出来:钩着的格同一列、上下差不超过 maxRows 才返回(第 0 个是标准的)
        public static HangSpot[] HangSpread(in GridOverlay w, NavProfile p, in PxBox start, double ax, double ay, int maxRows, ref bool sawUnknown)
        {
            double cx = start.Left + p.WidthPx / 2, cy = start.Top + p.HeightPx / 2;
            var res = new HangSpot[3];
            int fly0 = 0;
            for (int i = 0; i < 3; i++)
            {
                double box = i == 0 ? LatchBox : i == 1 ? LatchBox + 2 * LatchMargin : LatchBox - 2 * LatchMargin;
                if (FlyHook(w, p, cx, cy, ax, ay, out int fly, ref sawUnknown, box) is not { } hook) return null;
                if (i == 0) fly0 = fly;
                else if (hook.X != res[0].Hook.X || Math.Abs(hook.Y - res[0].Hook.Y) > maxRows) return null;
                var cell = w[hook.X, hook.Y];
                double hx = hook.X * NavUnits.TilePx + 8, hy = HookCenterY(cell, hook.Y);
                double left = start.Left, top = start.Top;
                int pull = Pull(w, p, ref left, ref top, hx, hy, ref sawUnknown);
                if (pull < 0) return null;
                bool platform = cell.Has(NavCellFlags.PlatTop) && !cell.Has(NavCellFlags.Solid);
                res[i] = new HangSpot(hook, cell.Shape == TileShape.HalfBlock, platform, i == 0 ? fly : fly0, pull, left, top, hx, hy, (float)ax, (float)ay,
                    Math.Abs(top + p.HeightPx / 2 - hy) <= 0.05);
            }
            return res;
        }

        // 挖完以后(w 是挖完的地图)从原来停住的地方接着拉。拉不动(蹭到斜坡、碰到危险格)返回空
        public static HangSpot? PullOn(in GridOverlay w, NavProfile p, in HangSpot h, ref bool sawUnknown)
        {
            double left = h.Left, top = h.Top;
            int pull = Pull(w, p, ref left, ref top, h.Hx, h.Hy, ref sawUnknown);
            if (pull < 0) return null;
            return h with { Pull = h.Pull + pull, Left = left, Top = top, Level = Math.Abs(top + p.HeightPx / 2 - h.Hy) <= 0.05 };
        }

        // w 是挂着挖完以后的地图。pre = 挖之前停住的地方,fin = 挖完接着拉到的地方(同高才能跳)。
        // 先按 prefer 方向(朝挖开的口子/钩点那一侧),不行再不按方向。落点至少比起点高 minRise 行
        public static GrapplePlan ReleaseFrom(in GridOverlay w, NavProfile p, in PxBox start, in HangSpot pre, in HangSpot fin, int prefer, int minRise, ref bool sawUnknown)
        {
            if (!fin.Level) return null;
            int startFeet = Row(start.Top + p.HeightPx - 0.001);
            foreach (var r in Variants(p))
                foreach (int steer in prefer == 0 ? new[] { 0 } : new[] { prefer, 0 })
                {
                    var land = Release(w, p, fin.Left, fin.Top, fin.Hx, fin.Hy, r.Hold, steer, r.Delay, r.Ticks, ref sawUnknown, r.Extra);
                    if (land == null || land.Value.Row > startFeet - minRise) continue;
                    if (!StableLanding(w, p, fin.Left, fin.Top, fin.Hx, fin.Hy, r, steer, land.Value.Row, ref sawUnknown)) continue;
                    var (col, row, air, apex) = land.Value;
                    return new GrapplePlan
                    {
                        AimX = pre.Ax, AimY = pre.Ay,
                        Hook = pre.Hook, Platform = pre.Platform, HookHalf = pre.Half,
                        StartLeft = start.Left, StartTop = start.Top,
                        FireLeft = start.Left, FireTop = start.Top, LatchLeft = start.Left, LatchTop = start.Top,
                        FlyTicks = pre.Fly, PullTicks = pre.Pull, HangLeft = (float)pre.Left, HangTop = (float)pre.Top,
                        DigHangLeft = (float)fin.Left, DigHangTop = (float)fin.Top,
                        ReleaseHold = r.Hold, ReleaseExtraAt = r.Extra, Steer = steer, SteerDelay = r.Delay, SteerTicks = r.Ticks,
                        AirTicks = air, LandCol = col, LandRow = row, ApexRow = apex,
                        Ticks = FireLatency + pre.Fly + fin.Pull + ReleaseLatency + air,
                        Profile = p, DigWhileHanging = true
                    };
                }
            return null;
        }

        // 挂着挖的边执行前复核:pre 是现在的地图(还没挖),post 是这条边的格都挖完以后的地图。
        // 在 pre 上打钩、拉到 HangLeft/HangTop;在 post 上接着拉到 DigHangLeft/DigHangTop(同高),再松手落到 LandCol/LandRow
        public static bool Replays(in GridOverlay pre, GrapplePlan plan, in GridOverlay post)
        {
            if (!plan.DigWhileHanging) return Replays(post, plan);
            var p = plan.Profile;
            bool unknown = false;
            double cx = plan.StartLeft + p.WidthPx / 2, cy = plan.StartTop + p.HeightPx / 2;
            if (FlyHook(pre, p, cx, cy, plan.AimX, plan.AimY, out _, ref unknown) != plan.Hook) return false;
            double left = plan.StartLeft, top = plan.StartTop;
            if (Pull(pre, p, ref left, ref top, plan.HookX, plan.HookY, ref unknown) < 0) return false;
            if (Math.Abs(left - plan.HangLeft) > 0.05 || Math.Abs(top - plan.HangTop) > 0.05) return false;
            if (Pull(post, p, ref left, ref top, plan.HookX, plan.HookY, ref unknown) < 0) return false;
            if (Math.Abs(left - plan.DigHangLeft) > 0.05 || Math.Abs(top - plan.DigHangTop) > 0.05) return false;
            if (Math.Abs(top + p.HeightPx / 2 - plan.HookY) > 0.05) return false;
            var land = Release(post, p, left, top, plan.HookX, plan.HookY, plan.ReleaseHold, plan.Steer, plan.SteerDelay, plan.SteerTicks, ref unknown, plan.ReleaseExtraAt);
            return land is { } l && l.Col == plan.LandCol && l.Row == plan.LandRow;
        }

        // 擦边的落点不用:挂的位置左右挪 LandMargin 像素各松手一遍,都落在同一行才算数(挪进墙里的那一侧不试)。
        // 11-16 Test2 连钩:模型算落在一格宽孤石顶上,真实横向差 2~3 像素,身体右边离石头左边 0.6 像素擦过去掉回地面,同一条边失败两次
        const double LandMargin = 3, ExtraLandMargin = 10;
        static bool StableLanding(in GridOverlay w, NavProfile p, double left, double top, double hx, double hy,
            (int Hold, int Delay, int Ticks, int Extra) r, int steer, int row, ref bool sawUnknown)
        {
            // 脱钩跳接二段跳空中 60 帧上下,横向误差比普通松手大(12-01 无刷怪实测 (3109,623) 钩 (3094,611):挂点分毫不差,
            // 落地时实况比模型偏左 8px,压着 (3090,605) 石头边落在 604 行,模型落 607 行,landed_row 重规划),余量放大到 ExtraLandMargin
            double margin = r.Extra > 0 ? ExtraLandMargin : LandMargin;
            foreach (double d in new[] { -margin, margin })
            {
                double l2 = left + d;
                var box = new TileRect(Col(l2), Row(top), Col(l2 + p.WidthPx - 1e-6), Row(top + p.HeightPx - 1e-6));
                if ((w.FlagsIn(box) & (NavCellFlags.Solid | NavCellFlags.Unknown)) != 0) continue;
                // 钩点跟着挪:松手那一帧的速度(拉力)不变,整条轨迹平移
                var land = Release(w, p, l2, top, hx + d, hy, r.Hold, steer, r.Delay, r.Ticks, ref sawUnknown, r.Extra);
                if (land is not { } l || l.Row != row)
                {
                    if (Environment.GetEnvironmentVariable("GRAPPLE_TRACE") == "1")
                        Console.WriteLine($"    擦边落点 left={left:0.0}{d:+0;-0} top={top:0.0} hold={r.Hold} steer={steer} delay={r.Delay} 原行 {row} 挪后 {(land is { } q ? $"({q.Col},{q.Row})" : "null")}");
                    return false;
                }
            }
            return true;
        }

        // 执行前对照现在的世界再走一遍同样的按键,挂点和落点都不变才算数
        public static bool Replays(in GridOverlay w, GrapplePlan plan)
        {
            var p = plan.Profile;
            bool unknown = false;
            double cx = plan.StartLeft + p.WidthPx / 2, cy = plan.StartTop + p.HeightPx / 2;
            double left = plan.StartLeft, top = plan.StartTop;
            if (plan.Lead is { } lead)
            {
                if (FlyHook(w, p, cx, cy, lead.AimX, lead.AimY, out _, ref unknown) != lead.Hook) return false;
                if (Pull(w, p, ref left, ref top, lead.HookX, lead.HookY, ref unknown) < 0) return false;
                if (Math.Abs(left - lead.HangLeft) > 0.05 || Math.Abs(top - lead.HangTop) > 0.05) return false;
                if (FlyHookFalling(w, p, p.HookSingle, left, top, plan.AimX, plan.AimY, out _, out left, out top, ref unknown) != plan.Hook) return false;
            }
            else if (plan.JumpLead)
            {
                if (ReplayJumpLead(w, p, plan, out left, out top, ref unknown) != plan.Hook) return false;
            }
            else if (FlyHook(w, p, cx, cy, plan.AimX, plan.AimY, out _, ref unknown) != plan.Hook) return false;
            if (Pull(w, p, ref left, ref top, plan.PullX, plan.PullY, ref unknown) < 0) return false;
            if (Math.Abs(top + p.HeightPx / 2 - plan.PullY) > 0.05) return false;
            var land = Release(w, p, left, top, plan.PullX, plan.PullY, plan.ReleaseHold, plan.Steer, plan.SteerDelay, plan.SteerTicks, ref unknown, plan.ReleaseExtraAt);
            return land is { } l && l.Col == plan.LandCol && l.Row == plan.LandRow;
        }

        // 钩头飞行(原版 AI_007):从人中心朝瞄准点以 HookShootSpeed 飞,每帧先看离人中心超没超射程,
        // 再按 x 从左到右、y 从上到下查 18x18 钩头压着的格,第一格能挂的就挂。返回挂住的格,没挂上返回 null
        static TilePos? FlyHook(in GridOverlay w, NavProfile p, double cx, double cy, double ax, double ay, out int ticks, ref bool sawUnknown, double box = LatchBox)
        {
            var grid = w;
            return FlyHook((x, y) => grid[x, y], p, cx, cy, ax, ay, out ticks, ref sawUnknown, box);
        }

        // 同上,格子从 cell 读(执行时读实时地图)。巡航里空中补翅膀也用它
        internal static TilePos? FlyHook(Func<int, int, NavCell> cell, NavProfile p, double cx, double cy, double ax, double ay, out int ticks, ref bool sawUnknown, double box = LatchBox)
        {
            ticks = 0;
            double dx = ax - cx, dy = ay - cy;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1) return null;
            double speed = Math.Max(1, p.HookShootSpeed);
            double vx = dx / len * speed, vy = dy / len * speed;
            double range = p.HookRangePx - RangeMargin;
            double hx = cx, hy = cy;
            for (int t = 1; t <= MaxHookFlyTicks; t++)
            {
                if ((hx - cx) * (hx - cx) + (hy - cy) * (hy - cy) > range * range) return null;
                double l = hx - box / 2, tp = hy - box / 2;
                int x0 = Col(l), x1 = Col(l + box - 0.001), y0 = Row(tp), y1 = Row(tp + box - 0.001);
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                    {
                        var c = cell(x, y);
                        if (c.Has(NavCellFlags.Unknown)) { sawUnknown = true; return null; }
                        if (Latchable(c)) { ticks = t; return new TilePos(x, y); }
                    }
                hx += vx;
                hy += vy;
            }
            return null;
        }

        static IEnumerable<(int Hold, int Delay, int Ticks, int Extra)> Variants(NavProfile p)
        {
            foreach (var r in Releases) yield return (r.Hold, r.Delay, r.Ticks, 0);
            if (p.HasWings) foreach (var r in WingReleases) yield return (r.Hold, r.Delay, r.Ticks, 0);
            // 没翅膀、有二段跳(云朵瓶这类):松手跳完接二段跳,台面比挂点高得多也翻得上去。排在普通松手后面,普通的够得着就不用
            else if (ReleaseExtraJumps && p.ExtraJumps && p.ExtraJumpTicks > 0)
                foreach (var r in ExtraReleases) yield return r;
        }

        // 脱钩跳接二段跳的按法:(按住跳几帧, 第几帧开始按方向, 按方向几帧, 第几帧新按二段跳)。
        // 第一跳按满(Port145 跳满 15 帧,tML 半跳 7 帧也够)紧接着按二段跳最高;晚按方向的给"先直上再横移"翻台子
        static readonly (int Hold, int Delay, int Ticks, int Extra)[] ExtraReleases =
        {
            (16, 0, 1000, 17), (16, 10, 1000, 17), (16, 20, 1000, 17), (16, 30, 1000, 17), (8, 0, 1000, 10), (16, 0, 12, 17)
        };
        // /nav_caps {"hook_extra":false} 关(退回松手只跳一下)
        public static bool ReleaseExtraJumps = true;

        // 拉到停住。返回耗时,-1 = 碰到不能碰的格或拉不到头。
        // 拉的路上身体蹭到斜坡、半砖也算不成:模型把它们当整块墙,原版却会顺着斜面把人往上推,人滑到别处才停
        // (11-07 测试存档洞里 (3306,1194) 钩左上:岩壁边上一溜斜坡,模型算人停在斜坡跟前,真实顺着斜坡滑上去 48px、高 29px,卡在岩壁顶上)
        public const int TeleportSteps = 150;

        // 拉的路上用斜块碰撞(见 Pull)。/nav_caps {"slope_pull":false} 退回整块算(蹭到斜坡就作废)
        public static bool SlopePull = true;
        [ThreadStatic] static bool _halfHit;
        static int Pull(in GridOverlay w, NavProfile p, ref double left, ref double top, double hx, double hy, ref bool sawUnknown)
        {
            int still = 0;
            bool shaped = false;
            // 失谐钩爪:同样的走法,但一帧里走完(最多 150 步),耗时算 1 帧;150 步还没停也就传到那儿
            int maxTicks = p.HookTeleports ? TeleportSteps : MaxPullTicks;
            for (int t = 1; t <= maxTicks; t++)
            {
                double dx = hx - (left + p.WidthPx / 2), dy = hy - (top + p.HeightPx / 2);
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist <= 0.01) return p.HookTeleports ? 1 : t - 1;
                double s = dist > p.HookPullSpeed ? p.HookPullSpeed / dist : 1;
                double vx = dx * s, vy = dy * s;
                double ol = left, ot = top;
                if (SlopePull)
                {
                    // 【拉的路上认斜坡】(11-23 钩爪+挖掘 A:天然洞里到处是斜坡,以前蹭到就整条作废,洞底 41 行现场几乎所有钩法都被否掉)。
                    // 用钩跑那套三角形斜块碰撞(Move slopes:true):从斜边进来不挡、推到斜面上;从直边撞上照样挡。半砖那套没做,碰到仍算不可靠
                    _halfHit = false;
                    _ceilHit = false;
                    // 【拉的路上蹭天花板斜块不用】(12-01 无刷怪实测 (3142,624) 钩 (3140,617):钩点和路上 (3139,618) 是 ◤ 斜块,
                    // 模型顺着斜面滑上去挂在 (50256,9901),实况卡在 (50250,9920) 拉不动,pull_stuck 两次拉黑。三角形碰撞只在地面斜块上验过)
                    if (!Move(w, p, ref left, ref top, ref vx, ref vy, out _, ref sawUnknown, ref shaped, slopes: true) || (_halfHit || _ceilHit) && !p.HookTeleports) return -1;
                    // 身子任何一行压着天花板斜块也算(12-01 同一局 (3161,751)/(3152,750) 钩 (3150,744):钩点那格就是 ◤,模型让人钻进它右下的空三角、
                    // 挂在和钩点同高;原版把人往下推出斜块,停低 29px、vy≠0 按跳只松钩,掉到 748 行,landed_row 每趟 3~4 次)
                    if (!p.HookTeleports && TouchesCeilSlope(w, p, left, top)) return -1;
                }
                else if (!Move(w, p, ref left, ref top, ref vx, ref vy, out _, ref sawUnknown, ref shaped) || shaped && !p.HookTeleports) return -1;
                if (Math.Abs(left - ol) + Math.Abs(top - ot) < 0.01)
                {
                    if (++still >= 2) return p.HookTeleports ? 1 : t;
                }
                else still = 0;
            }
            return p.HookTeleports ? 1 : -1;
        }

        // 松手跳起、落地、刹车、对位。返回落点站位(左列、脚行)、耗时、最高点脚行;落不到能站的地方返回 null
        static (int Col, int Row, int Ticks, int Apex)? Release(in GridOverlay w, NavProfile p, double left, double top, double hx, double hy,
            int hold, int steer, int delay, int steerTicks, ref bool sawUnknown, int extraAt = 0)
        {
            // 松手那一帧:速度是这一帧的拉力(撞着墙的那一轴会被碰撞清掉),vy = -jumpSpeed,不加重力
            double dx = hx - (left + p.WidthPx / 2), dy = hy - (top + p.HeightPx / 2);
            double dist = Math.Sqrt(dx * dx + dy * dy);
            double s = dist > p.HookPullSpeed ? p.HookPullSpeed / dist : 1;
            double vx = dx * s, vy = -p.JumpSpeed;
            // tML 原版从钩爪上跳半跳(jumpHeight/2);Port145 rework-gear-move-grapplejump 开着(直播默认开)跳满(同 HookSprintSim,11-23 补:以前这里一直按半跳算)
            int jump = p.GrappleJump145 ? p.JumpHeightTicks : p.JumpHeightTicks / 2;
            double wing = p.WingTimeMax;
            double minTop = top;
            // 松手后撞上斜坡/半砖:模型按整块墙挡住,原版顺着斜面把人推上去(11-23 MasterTest (2564,1363) 钩 (2574,1359):
            // 模型算人被 2575 列斜坡挡在 2573 列落 1358 行,实际滑上斜坡停在 1356 行,每次 landed_row 不对)。SlopePull 关着时碰到了这条边就不用;开着按斜块碰撞算
            bool shaped = false, sl = SlopePull;   // sl:同 Pull,按三角形斜块碰撞算(11-23 A:崖壁朝人那面是斜坡时一松手就蹭到,以前整条作废),只有半砖仍作废
            _halfHit = false;
            if (!Move(w, p, ref left, ref top, ref vx, ref vy, out _, ref sawUnknown, ref shaped, slopes: sl)) return null;

            double slow = p.RunSlowdown > 0 ? p.RunSlowdown : 0.2;
            double airAccel = p.RunAcceleration * (p.HasWings && p.WingAccelMult > 0 ? p.WingAccelMult : 1);
            for (int t = 1; t <= MaxAirTicks; t++)
            {
                bool holding = t < hold || extraAt > 0 && t >= extraAt && t <= extraAt + p.ExtraJumpTicks;
                int dir = t >= delay && t < delay + steerTicks ? steer : 0;
                vx = StepAir(vx, dir, p.MaxRunSpeed, slow, airAccel);
                // 二段跳:新按下那一帧 vy=-JumpSpeed、jump=ExtraJumpTicks(原版 ExtraJumpLoader.PerformJump;挂钩松手时二段跳已回满)
                if (extraAt > 0 && t == extraAt) jump = p.ExtraJumpTicks + 1;
                if (holding && jump > 0)
                {
                    if (vy == 0) jump = 0;
                    else { vy = -p.JumpSpeed; jump--; }
                }
                else if (!holding) jump = 0;
                bool flying = holding && jump == 0 && p.HasWings && wing > 0 && vy != 0;
                if (flying) { vy = WingStep(p, vy); wing -= 1; }
                else vy = Math.Min(vy + p.Gravity, p.MaxFallSpeed);

                if (!Move(w, p, ref left, ref top, ref vx, ref vy, out bool floor, ref sawUnknown, ref shaped, slopes: sl)) return null;
                minTop = Math.Min(minTop, top);
                if (!floor) continue;

                // 落地后松方向刹车,再对到最近的整列
                int row = Row(top + p.HeightPx - 0.001);
                int brake = 0;
                double v = vx;
                // 落在冰上(人中心正下方那格,同原版 FloorVisuals):反向刹车每帧只减 runSlowdown×0.1 + runAcceleration×0.7,
                // 197 是 runSlowdown 0 + runAcceleration×0.6(12-01 主播"冰太滑",见 NavCellFlags.Slippery)。滑得远,上限放到 240 帧
                var floorCell = JumpPrim.FloorOf(w, Col(left + p.WidthPx / 2), row + 1);
                bool ice = JumpPrim.CheckIce && floorCell.Has(NavCellFlags.Slippery);
                double brakeRate = !ice ? slow + p.RunAcceleration
                    : floorCell.Has(NavCellFlags.Slippery2) ? p.RunAcceleration * 0.6 : slow * 0.1 + p.RunAcceleration * 0.7;
                while (Math.Abs(v) > 0.01 && brake < (ice ? 240 : 60))
                {
                    double b = brakeRate;
                    v = Math.Abs(v) <= b ? 0 : v - Math.Sign(v) * b;
                    double vy0 = 0, vv = v;
                    if (!Move(w, p, ref left, ref top, ref vv, ref vy0, out _, ref sawUnknown, ref shaped, slopes: sl)) return null;
                    // 刹车滑出了脚下的支撑就掉下去了(11-16 Test2:落在一格宽孤石上带着 2px/帧的余速,对位时滑出去掉回地面)
                    if (!Supported(w, p, left, top)) return null;
                    if (vv == 0) v = 0;
                    brake++;
                }
                if (sl ? _halfHit : shaped) return null;
                double slack = p.BodyCols * NavUnits.TilePx - p.WidthPx;
                int col = (int)Math.Round((left - slack / 2) / NavUnits.TilePx, MidpointRounding.AwayFromZero);
                if (!w.Standable(col, row, p.BodyCols, p.BodyRows)) return null;
                double aligned = col * NavUnits.TilePx + slack / 2;
                int align = (int)Math.Ceiling(Math.Abs(aligned - left) / Math.Max(0.5, p.MaxRunSpeed));
                int apex = Row(minTop + p.HeightPx - 0.001);
                return (col, row, t + brake + align, apex);
            }
            return null;
        }

        // 脚底下那一行,身体横跨的几列里有能踩的(实心或平台顶)
        static bool Supported(in GridOverlay w, NavProfile p, double left, double top)
        {
            int row = Row(top + p.HeightPx + 0.001);
            for (int c = Col(left); c <= Col(left + p.WidthPx - 1e-6); c++)
                if (w[c, row].Has(NavCellFlags.Solid | NavCellFlags.PlatTop)) return true;
            return false;
        }

        static double StepAir(double vx, int steer, double maxRun, double slow, double accel)
        {
            if (steer != 0 && vx * steer < maxRun)
            {
                if (vx * steer < -slow) vx += steer * slow;
                return vx + steer * accel;
            }
            double air = slow * 0.5;
            if (Math.Abs(vx) <= air) return 0;
            return vx - Math.Sign(vx) * air;
        }

        static double WingStep(NavProfile p, double vy)
        {
            vy -= p.WingAscent;
            if (vy > 0) vy -= p.WingFallBrake;
            else if (vy > -p.JumpSpeed * p.WingSlowRiseFrac) vy -= p.WingSlowRise;
            double cap = -p.JumpSpeed * p.WingMaxRiseMult;
            return vy < cap ? cap : vy;
        }

        static int Row(double px) => (int)Math.Floor(px / NavUnits.TilePx);
        static int Col(double px) => (int)Math.Floor(px / NavUnits.TilePx);

        // 先横后竖各走一步,撞上的那一轴贴到格边、速度清零。floor = 往下落时被接住。
        // 身体碰到岩浆、刺、水之类返回 false;碰到未知格也返回 false 并记下
        internal static bool Move(in GridOverlay w, NavProfile p, ref double left, ref double top, ref double vx, ref double vy, out bool floor, ref bool sawUnknown)
        {
            bool shaped = false;
            return Move(w, p, ref left, ref top, ref vx, ref vy, out floor, ref sawUnknown, ref shaped);
        }

        // throughPlatforms:按住下往下落,平台不接人(原版下落时按住下穿平台)。巡航降落用
        internal static bool Move(in GridOverlay w, NavProfile p, ref double left, ref double top, ref double vx, ref double vy, out bool floor, ref bool sawUnknown, bool throughPlatforms)
        {
            bool shaped = false;
            return Move(w, p, ref left, ref top, ref vx, ref vy, out floor, ref sawUnknown, ref shaped, throughPlatforms);
        }

        // shaped:这一步撞上的格里有斜坡或半砖(模型按整块算,和原版不一样)
        internal static bool Move(in GridOverlay w, NavProfile p, ref double left, ref double top, ref double vx, ref double vy, out bool floor, ref bool sawUnknown, ref bool shaped, bool throughPlatforms = false, bool allowWater = false, bool slopes = false)
        {
            double wpx = p.WidthPx, hpx = p.HeightPx;
            floor = false;
            double ol = left;
            if (vx != 0)
            {
                double nl = left + vx;
                int r0 = Row(top), r1 = Row(top + hpx - 0.001);
                if (vx > 0)
                {
                    for (int c = Col(left + wpx - 0.001) + 1; c <= Col(nl + wpx - 0.001); c++)
                    {
                        var hit = ColHit(w, c, r0, r1, slopes ? 1 : 0);
                        if (hit == Hit.Unknown) { sawUnknown = true; return false; }
                        if (hit >= Hit.Solid) { shaped |= hit >= Hit.Shaped; if (hit == Hit.Half) _halfHit = true; nl = c * NavUnits.TilePx - wpx; vx = 0; break; }
                    }
                }
                else
                {
                    for (int c = Col(left) - 1; c >= Col(nl); c--)
                    {
                        var hit = ColHit(w, c, r0, r1, slopes ? -1 : 0);
                        if (hit == Hit.Unknown) { sawUnknown = true; return false; }
                        if (hit >= Hit.Solid) { shaped |= hit >= Hit.Shaped; if (hit == Hit.Half) _halfHit = true; nl = (c + 1) * NavUnits.TilePx; vx = 0; break; }
                    }
                }
                left = nl;
                // 【斜着往上擦到格角:原版先挡横向】(11-23 校准会话 MasterTest 题 1 (2513,1418) 连钩第一钩:往右上拉,身子右上角擦到钩点那块的左下角。
                // 原版 Collision.TileCollision 按旧位置判:不是从上面落下来、旧位置右边沿还没过这格左边 → 横向挡住,人贴着这一列接着往上;
                // 这里原来先横后竖,横向用旧的行查没挡,竖向用新的列查撞头,人钻到格子底下顶住,挂的位置差 (-16,-29)px)。
                // 只有新跨进的那几列上方挡、旧的列不挡时才这样算
                if (vx != 0 && vy < 0 && CornerFirst(w, wpx, ol, left, top, vy, slopes))
                {
                    left = vx > 0 ? (Col(ol + wpx - 0.001) + 1) * NavUnits.TilePx - wpx : Col(ol) * NavUnits.TilePx;
                    vx = 0;
                }
            }
            if (vy != 0)
            {
                double nt = top + vy;
                int c0 = Col(left), c1 = Col(left + wpx - 0.001);
                if (vy > 0)
                {
                    for (int r = Row(top + hpx - 0.001) + 1; r <= Row(nt + hpx - 0.001); r++)
                    {
                        var hit = RowHit(w, r, c0, c1, !throughPlatforms, slopes ? 1 : 0);
                        if (hit == Hit.Unknown) { sawUnknown = true; return false; }
                        if (hit >= Hit.Solid) { shaped |= hit >= Hit.Shaped; if (hit == Hit.Half) _halfHit = true; nt = r * NavUnits.TilePx - hpx; vy = 0; floor = true; break; }
                    }
                }
                else
                {
                    for (int r = Row(top) - 1; r >= Row(nt); r--)
                    {
                        var hit = RowHit(w, r, c0, c1, false, slopes ? -1 : 0);
                        if (hit == Hit.Unknown) { sawUnknown = true; return false; }
                        if (hit >= Hit.Solid) { shaped |= hit >= Hit.Shaped; if (hit == Hit.Half) _halfHit = true; nt = (r + 1) * NavUnits.TilePx; vy = 0; break; }
                    }
                }
                top = nt;
            }
            if (slopes) ResolveSlopes(w, wpx, hpx, left, ref top, ref vy, ref floor);
            // 格边界在 double 里算:float 在五万多像素处精度只有 0.004px,贴着格线时会多算/少算一格(11-07 测试存档钩柱子,模型把人算进了柱子里)
            var box = new TileRect(Col(left), Row(top), Col(left + wpx - 1e-6), Row(top + hpx - 1e-6));
            var flags = slopes ? FlagsNoSlopes(w, box) : w.FlagsIn(box);
            if ((flags & NavCellFlags.Unknown) != 0) { sawUnknown = true; return false; }
            return (flags & (allowWater ? BodyForbidden & ~NavCellFlags.Water : BodyForbidden)) == 0;
        }

        // 横着从 ol 挪到 nl 以后往上走 vy:第一行撞头的格只在新跨进的列里(旧的列那一行不挡)
        static bool CornerFirst(in GridOverlay w, double wpx, double ol, double nl, double top, double vy, bool slopes)
        {
            int oc0 = Col(ol), oc1 = Col(ol + wpx - 0.001), nc0 = Col(nl), nc1 = Col(nl + wpx - 0.001);
            if (oc0 == nc0 && oc1 == nc1) return false;
            for (int r = Row(top) - 1; r >= Row(top + vy); r--)
            {
                var hn = RowHit(w, r, nc0, nc1, false, slopes ? -1 : 0);
                if (hn == Hit.Unknown) return false;
                if (hn < Hit.Solid) continue;
                var ho = RowHit(w, r, oc0, oc1, false, slopes ? -1 : 0);
                return ho == Hit.None;
            }
            return false;
        }

        // ── 斜块碰撞(11-22,只有钩跑仿真用 slopes:true;寻路其它地方仍按整块) ──
        // 原版斜块是三角形:1 ◣ 实心在左下、2 ◢ 右下、3 ◤ 左上、4 ◥ 右上。从直边那面撞上去挡住;
        // 从斜边那面进来不挡,事后把人推到斜面上(地面斜块往上推、天花板斜块往下推)。
        // 11-22 鱼与克猩红斜隧道:两壁全是斜块,按整块算是一格一级的锯齿,钩跑每下都卡在台阶角上速度清零(仿真 1.4px/帧),游戏里一次都没用上
        static bool FloorSlope(TileShape s) => s is TileShape.SlopeDownLeft or TileShape.SlopeDownRight;
        static bool CeilSlope(TileShape s) => s is TileShape.SlopeUpLeft or TileShape.SlopeUpRight;

        // 这格斜块对这个方向的移动挡不挡。axis 0 横 1 竖;dir 移动方向 ±1;edge = 这格在身体的脚那行(地面斜块)/头那行(天花板斜块)
        static bool SlopePasses(TileShape s, int axis, int dir, bool feetRow, bool headRow)
        {
            if (axis == 0)
            {
                if (FloorSlope(s)) return feetRow && (dir > 0 ? s == TileShape.SlopeDownRight : s == TileShape.SlopeDownLeft);
                if (CeilSlope(s)) return headRow && (dir > 0 ? s == TileShape.SlopeUpRight : s == TileShape.SlopeUpLeft);
                return false;
            }
            return dir > 0 ? FloorSlope(s) : CeilSlope(s);
        }

        static void ResolveSlopes(in GridOverlay w, double wpx, double hpx, double left, ref double top, ref double vy, ref bool floor)
        {
            const double T = NavUnits.TilePx;
            int c0 = Col(left), c1 = Col(left + wpx - 1e-6);
            int fr = Row(top + hpx - 0.001);
            double best = double.MaxValue;
            for (int c = c0; c <= c1; c++)
            {
                var cell = w[c, fr];
                if (!cell.Has(NavCellFlags.Solid) || !FloorSlope(cell.Shape)) continue;
                double tl = c * T, tt = fr * T;
                double sy = cell.Shape == TileShape.SlopeDownLeft ? tt + (Math.Max(left, tl) - tl) : tt + (tl + T - Math.Min(left + wpx, tl + T));
                best = Math.Min(best, sy);
            }
            if (best < top + hpx) { top = best - hpx; if (vy > 0) vy = 0; floor = true; }
            int hr = Row(top);
            double worst = double.MinValue;
            for (int c = c0; c <= c1; c++)
            {
                var cell = w[c, hr];
                if (!cell.Has(NavCellFlags.Solid) || !CeilSlope(cell.Shape)) continue;
                double tl = c * T, tt = hr * T;
                double sy = cell.Shape == TileShape.SlopeUpLeft ? tt + (tl + T - Math.Max(left, tl)) : tt + (Math.Min(left + wpx, tl + T) - tl);
                worst = Math.Max(worst, sy);
            }
            if (worst > top) { top = worst; if (vy < 0) vy = 0; _ceilHit = true; }
        }
        // 这一步被天花板斜块(◤◥)往下推过。钩爪拉的阶段碰到就不用(见 Pull)
        [ThreadStatic] static bool _ceilHit;

        static bool TouchesCeilSlope(in GridOverlay w, NavProfile p, double left, double top)
        {
            for (int r = Row(top); r <= Row(top + p.HeightPx - 1e-6); r++)
                for (int c = Col(left); c <= Col(left + p.WidthPx - 1e-6); c++)
                {
                    var cell = w[c, r];
                    if (cell.Has(NavCellFlags.Solid) && CeilSlope(cell.Shape)) return true;
                }
            return false;
        }

        // 身体压着的格的标记,脚那行的地面斜块、头那行的天花板斜块不算(ResolveSlopes 已经把人推到斜面外了)
        static NavCellFlags FlagsNoSlopes(in GridOverlay w, TileRect box)
        {
            NavCellFlags f = 0;
            for (int r = box.MinY; r <= box.MaxY; r++)
                for (int c = box.MinX; c <= box.MaxX; c++)
                {
                    var cell = w[c, r];
                    if (cell.Has(NavCellFlags.Solid) && (r == box.MaxY && FloorSlope(cell.Shape) || r == box.MinY && CeilSlope(cell.Shape))) continue;
                    f |= cell.Flags;
                }
            return f;
        }

        // Shaped:挡住了,而且挡的格里有斜坡/半砖。>= Solid 都算挡住
        enum Hit : byte { None, Unknown, Solid, Shaped, Half }   // Half:挡住的是半砖(斜块碰撞模型里没做半砖,拉的路上碰到仍算不可靠)

        // 先碰到未知格算未知;已经挡住了就接着看后面有没有斜坡/半砖。slopeDir ≠ 0:斜块按三角形(见 SlopePasses)
        static Hit ColHit(in GridOverlay w, int c, int r0, int r1, int slopeDir = 0)
        {
            var hit = Hit.None;
            for (int r = r0; r <= r1; r++)
            {
                var cell = w[c, r];
                if (cell.Has(NavCellFlags.Unknown)) { if (hit == Hit.None) return Hit.Unknown; continue; }
                if (cell.Has(NavCellFlags.Solid))
                {
                    // 撞上/擦过天花板斜块:原版会顺着斜面推人,模型对不上(只有钩爪"拉"的阶段看这个,见 Pull)
                    if (slopeDir != 0 && CeilSlope(cell.Shape)) _ceilHit = true;
                    if (slopeDir != 0 && SlopePasses(cell.Shape, 0, slopeDir, r == r1, r == r0)) continue;
                    if (cell.Shape != TileShape.Full) return cell.Shape == TileShape.HalfBlock ? Hit.Half : Hit.Shaped;
                    hit = Hit.Solid;
                }
            }
            return hit;
        }

        // 平台只在往下落时接人(这一行是脚刚越过的那一行,所以脚原来一定在它上面)
        static Hit RowHit(in GridOverlay w, int r, int c0, int c1, bool down, int slopeDir = 0)
        {
            var stop = down ? NavCellFlags.Solid | NavCellFlags.PlatTop : NavCellFlags.Solid;
            var hit = Hit.None;
            for (int c = c0; c <= c1; c++)
            {
                var cell = w[c, r];
                if (cell.Has(NavCellFlags.Unknown)) { if (hit == Hit.None) return Hit.Unknown; continue; }
                if (cell.Has(stop))
                {
                    if (slopeDir != 0 && cell.Has(NavCellFlags.Solid) && CeilSlope(cell.Shape)) _ceilHit = true;
                    if (slopeDir != 0 && cell.Has(NavCellFlags.Solid) && SlopePasses(cell.Shape, 1, slopeDir, false, false)) continue;
                    if (cell.Shape != TileShape.Full) return cell.Shape == TileShape.HalfBlock ? Hit.Half : Hit.Shaped;
                    hit = Hit.Solid;
                }
            }
            return hit;
        }
    }

    // 窗口里所有可能的钩点(台子边沿、能站上去的平台),按 8x8 分桶。每次搜索建一次,只看底图;
    // 有修改的分支用的时候再按当前世界核一遍
    public sealed class HookSpots
    {
        const int Bucket = 8;
        readonly GridView _view;
        readonly List<(TilePos Tile, sbyte Side, bool Platform)>[] _buckets;
        readonly int _bw, _bh;

        public HookSpots(GridView view)
        {
            _view = view;
            _bw = (view.Width + Bucket - 1) / Bucket;
            _bh = (view.Height + Bucket - 1) / Bucket;
            _buckets = new List<(TilePos, sbyte, bool)>[_bw * _bh];
            var w = new GridOverlay(view);
            for (int y = view.OriginY + 1; y < view.OriginY + view.Height - 1; y++)
                for (int x = view.OriginX + 1; x < view.OriginX + view.Width - 1; x++)
                {
                    var c = w[x, y];
                    // 门挂得上但不能当台子翻上去,不当目标
                    if (!GrappleSim.Latchable(c) || c.Has(NavCellFlags.Door)) continue;
                    bool platform = c.Has(NavCellFlags.PlatTop) && !c.Has(NavCellFlags.Solid);
                    // 上面得能站人:头顶那格不挡
                    if (Blocks(w[x, y - 1])) continue;
                    if (platform) { Add(x, y, 0, true); continue; }
                    // 实心台子的边沿:挨着它的那一侧(它这一行、上一行)是空的,人能挂在侧面再翻上去
                    foreach (sbyte side in new sbyte[] { -1, 1 })
                        if (!Blocks(w[x + side, y]) && !Blocks(w[x + side, y - 1])) Add(x, y, side, false);
                }
        }

        static bool Blocks(in NavCell c) => c.Has(NavCellFlags.Solid | NavCellFlags.Unknown);

        public static bool StillSpot(in GridOverlay w, TilePos t, int side, bool platform)
        {
            var c = w[t.X, t.Y];
            if (!GrappleSim.Latchable(c) || Blocks(w[t.X, t.Y - 1])) return false;
            if (platform) return c.Has(NavCellFlags.PlatTop) && !c.Has(NavCellFlags.Solid);
            return c.Has(NavCellFlags.Solid) && !Blocks(w[t.X + side, t.Y]) && !Blocks(w[t.X + side, t.Y - 1]);
        }

        void Add(int x, int y, sbyte side, bool platform)
        {
            int b = (y - _view.OriginY) / Bucket * _bw + (x - _view.OriginX) / Bucket;
            (_buckets[b] ??= new List<(TilePos, sbyte, bool)>()).Add((new TilePos(x, y), side, platform));
        }

        public IEnumerable<(TilePos Tile, sbyte Side, bool Platform)> In(int x0, int y0, int x1, int y1)
        {
            int bx0 = Math.Max(0, (x0 - _view.OriginX) / Bucket), bx1 = Math.Min(_bw - 1, (x1 - _view.OriginX) / Bucket);
            int by0 = Math.Max(0, (y0 - _view.OriginY) / Bucket), by1 = Math.Min(_bh - 1, (y1 - _view.OriginY) / Bucket);
            if (x1 < _view.OriginX || y1 < _view.OriginY) yield break;
            for (int by = by0; by <= by1; by++)
                for (int bx = bx0; bx <= bx1; bx++)
                {
                    var list = _buckets[by * _bw + bx];
                    if (list == null) continue;
                    foreach (var s in list)
                        if (s.Tile.X >= x0 && s.Tile.X <= x1 && s.Tile.Y >= y0 && s.Tile.Y <= y1) yield return s;
                }
        }
    }
}
