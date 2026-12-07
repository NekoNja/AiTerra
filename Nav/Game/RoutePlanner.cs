using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 规划流程。先只用不花东西的动作,到不了再动身上的材料,再只挖不施工,最后全放开。
    // 这里只碰快照,在后台线程跑。

    // Needs 是全动作路线里执行层还不会的动作,空表示放开也没搜到
    public sealed record RoutePlan(SearchResult Result, IReadOnlyList<EdgeKind> Needs)
    {
        public bool Ready => Result.Status == SearchStatus.Complete;
        public bool GoalBlocked { get; init; }   // 目标身体要占的格挖不动,不用搜
        public int? StandRow { get; init; }      // 没到成时,目标这一列最近能站的脚行
        public bool WaterBlocked { get; init; }  // 只有下水才到得了。寻路不下水,要下水用 /dive
        public bool TimedOut { get; init; }
        // 这条路是按"能拆盖的"规划的。执行前复核也要按这个算,不然拆墙那条边一律"前置不成立"
        // (11-07 测试存档封死木屋:人挖到屋墙跟前,复核用的是不拆盖的配置,重规划 6 次后放弃)
        public bool DigBuilt { get; init; }
        // 这条路是按"贴水也挖"规划的(人泡在水坑里出不去,见 Plan)。执行复核同样按这个算
        public bool WetDig { get; init; }
        // 这条路是"搭方块加罚"那一遍换出来的:原来那条搭了几块,换成了什么(RoutePlanner.Refine)。没换是 null
        public string Refined { get; init; }
        // 按附近行的目标:原来那格要搭东西才到,换成了附近不用搭就能站的这一格(RoutePlanner.PlanNear)。没换是 null
        public TilePos? NearAlt { get; init; }
    }

    public static class RoutePlanner
    {
        // 和离线 A/B 的流程一致:普通权重先搜,超预算换贪心权重,带内穷尽才放宽
        const float Weight = 2f;
        const float GreedyWeight = 64f;
        const int FirstBudget = 4000;
        const int BaseBudget = 15000;
        const int MaxBudget = 80000;
        public const int MaxPlanSeconds = 12;
        public static int HuntPlanSeconds = 4;
        // 目标挨着水时,不贴水挖的几轮(主流程 + 拆盖再搜)最多占整次规划时间的这么多,其余留给贴水挖再搜(11-23 水窝)
        // 12-05 bug 3:0.5 → 0.3。12-04 克挖秘银 (3176,721)、(2972,741) 矿泡在水窝里,"规划中"一分多钟;测试档复现 (2972,741):
        // 不贴水挖的十几轮 6 秒全停在离目标 1 格(2 格宽的身子钻不进水窝的 1 格缝),贴水挖那轮 0.27 秒算完
        const double WetGoalDryShare = 0.3;
        // 离线排查用:>0 时替换展开预算和整次规划的秒数上限,量"给够预算要展开多少才找得到"。游戏里不设
        public static int BudgetOverride, PlanSecondsOverride;
        // 【搭方块的罚】(主播 11-10 定:搭一块 = 走 10 秒路,能绕 10 秒以内就不搭;放绳每根加一次)。
        // 前面几轮照旧按耗时搜(搭一块只算几十帧),搜出来的路里搭了东西,就用这张加了罚的表、全动作(有镐就能挖)再搜一遍,
        // 以那条路加罚后的价钱封顶:只收更便宜的——少搭几块多绕点路、改成挖过去;搜不到、到时间就照旧用原来那条。
        // 罚为什么不直接放进前面几轮,见 PriceTableCost.MidBuildPenalty。
        // 设成 null 就不搜这一遍(离线 digbench --buildpen 0;--buildpen N 换成 N 帧做 A/B)
        public static PriceTable RefinePrices = PriceTableCost.MidBuildPenalty;
        // 原路搭得越多越值得多搜:6000 次/1 秒在地下常常搜不完(11-30 传奇档 #251 原路 88 块,加罚重搜 BudgetExceeded 不换)。
        // 每块多给 RefinePerBlock 次展开、RefineMsPerBlock 毫秒,封顶 RefineMaxBudget / RefineMaxCap
        const int RefineBudget = 6000, RefinePerBlock = 300, RefineMaxBudget = 30000;
        static readonly TimeSpan RefineCap = TimeSpan.FromSeconds(1);
        const int RefineMsPerBlock = 40;
        static readonly TimeSpan RefineMaxCap = TimeSpan.FromSeconds(3);

        // A/B 里 12/24 比 8/12 少绕路,和 20/40 差不多
        const int EnvelopeDown = 12;
        const int EnvelopeUp = 24;

        // 脚行提示往上下各找这么多行
        const int StandSearchRows = 24;

        // 路线离水至少这么多格,搜不到才放宽。放宽到 0 也不下水,水是别人的事:人在水里慢、气有限,
        // 贴水挖开水还会灌进来(实测 (1942,352) 从池底往下挖,整池水跟着灌进竖井,人泡了 75 秒)
        static readonly int[] WaterGaps = { WaterClearance.RequiredGap };

        // 目标在水里时,离它这么远以内找岸
        public const int ShoreSearchRadius = 60;

        // ignoreWater:不管水,只求最快到。快淹死时上岸、/dive 下水用,目标在水里时也不用躲
        // noDig:只走现成的路,不挖不放。捡怪物掉落用,够不到就算了
        // noMine:绝不挖,但还能搭方块和平台过去。tb_nav 的 noDig 用
        // 超预算/超时的规划现场(快照、起终点、库存、参数)从这里交出去,适配层存成文件,离线 digbench --snap 原样复现
        public static Action<PlanDump> SlowPlanSink;
        // 调试:每次规划都交给 SlowPlanSink(/nav_caps {"dump":true} 开)
        public static bool DumpAll;

        // 每一轮搜索的结果一行,离线基准看预算花在哪一轮。游戏里不挂
        public static Action<string> Trace;

        public static RoutePlan Plan(GridView view, NavProfile profile, AnchorPose start, NavGoal goal,
            ResourceVector stock, CancellationToken cancel = default, bool ignoreWater = false, bool noDig = false, bool noMine = false,
            IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blockedMoves = null)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            NavProfiler.Reset();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            // 【带挖掘额度的(地下狩猎)只给 HuntPlanSeconds 秒】(11-23 狩猎:追超额度/被禁挖区挡着的怪,要展开 2.4~3 万、约 10 秒才 Exhausted,
            // 狩猎"规划中"原地站 60 秒)。狩猎到不了会换下一只,不用把 12 秒都耗在一只怪上
            deadline.CancelAfter(TimeSpan.FromSeconds(PlanSecondsOverride > 0 ? PlanSecondsOverride : profile.DigCap > 0 ? HuntPlanSeconds : MaxPlanSeconds));
            var planning = deadline.Token;
            if (noMine) profile = profile with { PickPower = 0, AxePower = 0 };
            var world = new GridOverlay(view);
            // 目标关在外壳八成以上是"盖的"方块的小空间里(地下小木屋,见 SealedPocket):不拆盖的进不去,一开始就允许拆。
            // 以前要等普通几轮都搜不到才拆,普通几轮在洞里扩散就把 12 秒用完了,拆墙那轮轮不上
            // (11-07 测试存档 (3416,1139) 金箱:普通流程 12 秒没结果,直接拆墙几十毫秒就到)
            if (!noDig && !profile.DigBuilt && (profile.PickPower > 0 || profile.AxePower > 0) && view.HasBuilt
                && SealedPocket(world, goal, start, profile, out bool builtShell) && builtShell)
            {
                Trace?.Invoke($"      目标在封死的小屋里(外壳基本是盖的),一开始就允许拆");
                profile = profile with { DigBuilt = true };
            }
            // 【目标挨着水:不贴水挖的几轮最多用一半时间】(11-23 狩猎 P145Combat #8/#19:维京海盗泡在封死的水窝里,站位 (2331,803) 在水里,
            // 人在旁边干洞 (2338,804),隔两三格石头。不贴水挖到不了,主流程 + 拆盖再搜把 4 秒用完,下面"贴水挖再搜"一次没轮上;
            // 离线单跑那一轮 0.44 秒就 Complete)。目标站位身子泡在水里时给主流程和拆盖那轮另设一半时间的闸,剩下的留给贴水挖。
            // 只认身子格里真有水:只是"挨着水"(岸边站位)不算(钩跑会话回归 Meteor 1123_024808/plan_024919、024931:目标在湖岸,
            // 旧版 7.7~8 秒搜出不挖的路 66 边,闸在 6 秒叫停后改用贴水挖 133 边,慢了)
            bool goalWet = !noDig && !noMine && TileRules.NoWetDig && !profile.WetDig && profile.PickPower > 0
                && GoalBodyWet(world, goal.Requested, profile);
            using var dryCut = goalWet ? CancellationTokenSource.CreateLinkedTokenSource(planning) : null;
            dryCut?.CancelAfter(TimeSpan.FromSeconds((PlanSecondsOverride > 0 ? PlanSecondsOverride : profile.DigCap > 0 ? HuntPlanSeconds : MaxPlanSeconds) * WetGoalDryShare));
            var dryPlanning = dryCut?.Token ?? planning;
            var plan = GoalBlocked(world, goal, profile)
                ? new RoutePlan(new SearchResult { Status = SearchStatus.Exhausted, Path = Array.Empty<NavEdge>() }, Array.Empty<EdgeKind>()) { GoalBlocked = true }
                : noDig ? new RoutePlan(Search(view, profile with { PickPower = 0, AxePower = 0 }, start, goal, ResourceVector.Empty,
                    EdgeExecs.NoTools, false, planning, blockedMoves, waterGap: ignoreWater ? -1 : WaterClearance.RequiredGap), Array.Empty<EdgeKind>())
                : ignoreWater ? Route(view, profile, start, goal, stock, dryPlanning, -1, blockedMoves)
                : DryRoute(view, profile, start, goal, stock, dryPlanning, blockedMoves);
            Trace?.Invoke($"      主流程 {plan.Result.Status} {clock.ElapsedMilliseconds}ms");
            if (!noDig && !noMine && !profile.DigBuilt && !plan.Ready && !plan.GoalBlocked && !plan.Result.IsPartial && view.HasBuilt
                && plan.Result.Status != SearchStatus.Cancelled)
            {
                // 门还不会开,人关在自己屋里时只能拆墙
                var dug = Route(view, profile with { DigBuilt = true }, start, goal, stock, dryPlanning, ignoreWater ? -1 : WaterClearance.RequiredGap, blockedMoves);
                if (dug.Ready || dug.Result.IsPartial || dug.Result.Status == SearchStatus.Cancelled) plan = dug with { DigBuilt = true };
                Trace?.Invoke($"      允许拆盖的再搜 {dug.Result.Status} 累计{clock.ElapsedMilliseconds}ms");
            }
            // 只是被一半时间的闸叫停(整个规划还没到时):下面贴水挖那轮照搜,搜完还没路再按超预算交出去(不能留 Cancelled,调用方当成被叫停)
            bool dryCutOnly = dryCut != null && dryCut.IsCancellationRequested && !planning.IsCancellationRequested && !plan.Ready;
            if (profile.DigBuilt) plan = plan with { DigBuilt = true };
            // 【人泡在水坑里,贴水不挖就一步都动不了】(11-22 大师档 克:往下挖挖进水,坑底 (3184,853)/(3275,728)
            // 规划 Exhausted 展开=1 连着 78 次,mine_item 整批拉黑、只能手动救)。人已经在水里了,挖身边的格不会更糟:
            // 起点身子外扩 2 格碰到水、普通几轮都搜不到时,允许贴水挖再搜一次。
            // 目标或搜到的最近点挨着水也算(11-23 狩猎湖边 (2282,831)->(2269,834):目标是湖边一格窄沿、身子半泡水,
            // 起点离水 3 行没触发,最近点停在目标下面两格的水里,挖一级台阶就到,连着 3 趟 Exhausted)
            if (!noDig && !noMine && TileRules.NoWetDig && !profile.WetDig && profile.PickPower > 0 && !plan.Ready && !plan.GoalBlocked
                && (dryCutOnly || !plan.Result.IsPartial && plan.Result.Status != SearchStatus.Cancelled) && !planning.IsCancellationRequested
                && (StartNearWater(world, start, profile) || StartNearWater(world, AnchorPose.OnGround(goal.Requested.X, goal.Requested.Y), profile)
                    || plan.Result.End.Kind == PoseKind.Ground && StartNearWater(world, plan.Result.End, profile)))
            {
                var wet = Route(view, profile with { WetDig = true, DigBuilt = plan.DigBuilt || profile.DigBuilt }, start, goal, stock, planning, ignoreWater ? -1 : WaterClearance.RequiredGap, blockedMoves);
                Trace?.Invoke($"      起点泡在水里,允许贴水挖再搜 {wet.Result.Status} 累计{clock.ElapsedMilliseconds}ms");
                // 闸叫停时不贴水那几轮可能已经有半截路(超预算):贴水这轮也只是半截就留原来的
                if (wet.Ready || wet.Result.IsPartial && !(dryCutOnly && plan.Result.IsPartial))
                    plan = wet with { WetDig = true, DigBuilt = plan.DigBuilt || profile.DigBuilt };
            }
            if (dryCutOnly && !plan.Ready && plan.Result.Status == SearchStatus.Cancelled)
                plan = plan with { Result = plan.Result with { Status = SearchStatus.BudgetExceeded, IsProof = false }, TimedOut = true };
            if (!plan.Ready && !plan.GoalBlocked && planning.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                var result = plan.Result with { Status = SearchStatus.BudgetExceeded, IsProof = false };
                plan = plan with { Result = result, TimedOut = true };
            }
            var final = plan.Ready || plan.Result.Status == SearchStatus.Cancelled
                ? plan
                : plan with { StandRow = NearestStandRow(world, goal.Requested, profile) };
            // 狩猎(带挖掘额度)搜完了没路也存一份(11-23:展开几步就 Exhausted 的现场以前没存,离线复现不了)
            if (SlowPlanSink != null && (DumpAll || final.TimedOut || final.Result.Status == SearchStatus.BudgetExceeded
                || final.Result.Status == SearchStatus.Exhausted && (profile.DigCap > 0 || final.Result.Expanded < 64)))
            {
                try
                {
                    SlowPlanSink(new PlanDump(view, profile, start, goal, stock, ignoreWater, noDig, noMine, blockedMoves,
                        final.Result.Status.ToString(), final.Result.Expanded, clock.Elapsed.TotalMilliseconds, final.TimedOut, NavProfiler.Report()));
                }
                catch { }
            }
            return final;
        }

        // 【边走边算】(11-11 主播:"寻路在发出的那一刻,立刻开工向着目标点走 3-5 个节点,不一定是最好的但是最快的,
        // 然后在路上持续计算如何到达目标点")。整条路一时算不出来时(11-10 直播 2267 次规划里 150 次超过 1 秒、
        // 30 多次 6~12 秒,人原地干等),先用这个小搜索出开头几步:只走现成的路(不挖不搭)、小预算朝目标贪心,
        // 取开头 LeadSegments 段(同一种动作同一方向连着的算一段),终点站在地上、比起点离目标近。
        // Complete = 小搜索直接搜到了终点,整条都能用
        public const int LeadSegments = 5;
        const int LeadBudget = 2500;
        const float LeadWeight = 4f;
        static readonly TimeSpan LeadCap = TimeSpan.FromMilliseconds(150);

        public static (IReadOnlyList<NavEdge> Path, bool Complete, string Note) QuickLead(GridView view, NavProfile profile, AnchorPose start, NavGoal goal,
            bool ignoreWater, IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blockedMoves, CancellationToken cancel)
        {
            var none = (Array.Empty<NavEdge>() as IReadOnlyList<NavEdge>, false, "");
            using var capped = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            capped.CancelAfter(LeadCap);
            var bare = profile with { PickPower = 0, AxePower = 0 };
            var policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid), new TaskEnvelopePolicy(EnvelopeDown, EnvelopeUp), DominanceMode.ExactEdits);
            var envelope = policy.Envelope.Create(start.Tile, goal.Requested);
            SearchResult found;
            // 和整条规划一样:在包络里穷尽、碰过包络边,就放宽包络再搜(目标在下面二三十行时默认包络装不下)
            while (true)
            {
                found = LabelSearch.Run(new SearchRequest
                {
                    View = view,
                    Profile = bare,
                    Start = start,
                    Goal = goal,
                    Stock = ResourceVector.Empty,
                    Policy = policy,
                    Envelope = envelope,
                    AllowedEdges = EdgeExecs.NoTools,
                    BlockedMoves = blockedMoves,
                    BuildTowardGoalOnly = false,
                    HeuristicWeight = LeadWeight,
                    MaxExpansions = LeadBudget,
                    WaterGap = ignoreWater ? -1 : WaterClearance.RequiredGap
                }, capped.Token);
                if (found.Status is not (SearchStatus.Exhausted or SearchStatus.MapIncomplete) || !found.HitEnvelope
                    || capped.IsCancellationRequested || !policy.Envelope.TryWiden(envelope, SearchStatus.Exhausted, out envelope)) break;
            }
            if (cancel.IsCancellationRequested) return none;
            static bool Plain(NavEdge e) => EdgeExecs.Supported.Contains(e.Kind) && e.Edits is not { Length: > 0 } && e.PlaceItem <= 0;
            string note = $"{found.Status} 展开{found.Expanded} 边{found.Path.Count} 终点({found.End.Tile.X},{found.End.Tile.Y})";
            if (found.Status == SearchStatus.Complete && found.Path.Count > 0 && found.Path.All(Plain)) return (found.Path, true, note);
            var g = goal.Requested;
            int Dist(TilePos t) => Math.Abs(t.X - g.X) + Math.Abs(t.Y - g.Y);
            int from = Dist(start.Tile), segs = 0, cut = 0;
            var path = found.Path;
            var lw = new GridOverlay(view);
            bool startWet = (lw.BodyFlags(start.Tile.X, start.Tile.Y, profile.BodyCols, profile.BodyRows) & NavCellFlags.Water) != 0;
            for (int i = 0; i < path.Count && Plain(path[i]); i++)
            {
                var e = path[i];
                // 【先走的几步不下水】(11-22):整条路还没算出来,下不下水、水下的目标回不回得来(LabelSearch.CanReturn)要整条规划定。
                // 小搜索先把人带进湖里,整条规划从水下起算就查不了回程了(蘑菇湖实测:先走 13 条边进了湖)
                if (EdgeGen.SwimOn && !startWet && (lw.BodyFlags(e.To.Tile.X, e.To.Tile.Y, profile.BodyCols, profile.BodyRows) & NavCellFlags.Water) != 0) break;
                int dir = Math.Sign(e.To.Tile.X - e.From.Tile.X);
                if (i == 0 || e.Kind != path[i - 1].Kind || dir != Math.Sign(path[i - 1].To.Tile.X - path[i - 1].From.Tile.X)) segs++;
                if (segs > LeadSegments) break;
                if (e.To.Kind == PoseKind.Ground && Dist(e.To.Tile) < from) cut = i + 1;
            }
            return (cut == 0 ? Array.Empty<NavEdge>() : path.Take(cut).ToList(), false, note);
        }

        // 超预算但走得动的路线也收:搜索只留离目标最近的那段干路,走到头再搜
        static RoutePlan DryRoute(GridView view, NavProfile profile, AnchorPose start, NavGoal goal,
            ResourceVector stock, CancellationToken cancel, IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blockedMoves)
        {
            RoutePlan plan = null;
            foreach (int gap in WaterGaps)
            {
                plan = Route(view, profile, start, goal, stock, cancel, gap, blockedMoves);
                if (plan.Ready || plan.Result.Status == SearchStatus.Cancelled) return plan;
                if (plan.Result.IsPartial && plan.Result.Path.Count > 0) return plan;
                if (!plan.Result.WaterFiltered) return plan;   // 没有边被水挡过,放宽了结果也一样
            }
            return Route(view, profile, start, goal, stock, cancel, -1, blockedMoves).Ready ? plan with { WaterBlocked = true } : plan;
        }

        // 目标本身在水里。站立目标两种站法都泡水才算,挖和够的目标看它四周
        public static bool GoalInWater(in GridOverlay world, NavGoal goal, NavProfile profile)
        {
            var t = goal.Requested;
            if (goal is not StandAt)
                return (world.FlagsIn(new TileRect(t.X - 1, t.Y - 1, t.X + 1, t.Y + 1)) & NavCellFlags.Water) != 0;
            for (int left = t.X - profile.BodyCols + 1; left <= t.X; left++)
                if ((world.BodyFlags(left, t.Y, profile.BodyCols, profile.BodyRows) & NavCellFlags.Water) == 0) return false;
            return true;
        }

        // 只搭不挖那一轮最多搜这么久。材料一多、同样的台子换个顺序搭就算不同标签,预算用光也证明不了到不了,
        // 后面还有带镐的轮(1104 回归"洞里横穿岩壁":这一轮带 236 块土搜 22000 个标签花了 10 秒,之后挖的那轮 31 个标签就到)
        static readonly TimeSpan BuiltPassCap = TimeSpan.FromSeconds(3);
        static readonly TimeSpan DigPassCap = TimeSpan.FromSeconds(3);
        static readonly TimeSpan TowardPassCap = TimeSpan.FromSeconds(3);
        static readonly TimeSpan DigFirstCap = TimeSpan.FromSeconds(1.5);
        public static bool DigFirst = true;   // 离线对比:digbench --nodigfirst

        static RoutePlan Route(GridView view, NavProfile profile, AnchorPose start, NavGoal goal,
            ResourceVector stock, CancellationToken cancel, int waterGap, IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blockedMoves)
        {
            var none = Array.Empty<EdgeKind>();
            var bare = profile with { PickPower = 0, AxePower = 0 };
            // 目标站位在岩石里,或者目标在封死的小空间里(见 SealedPocket),不挖进不去:光走、只搭这两轮注定白搜,有镐就直接从挖的那轮开始
            // PreferDig(11-19 地下狩猎):不先"光走"那几轮,直接从带镐那轮按耗时比 —— 挖 20 格比绕 175 条边的现成路快就挖
            // (11-19 测试存档神圣洞穴:22 格外的沙贼,光走那轮先搜到一条 175 条边的绕路,按"能不挖就不挖"直接用了)
            bool needsTools = (profile.PickPower > 0 || profile.AxePower > 0)
                && (profile.PreferDig || GoalInRock(new GridOverlay(view), goal, profile) || SealedPocket(new GridOverlay(view), goal, start, profile, out _));
            SearchResult result = null;
            SearchResult dugFirst = null;   // 先挖那一轮自己跑完了(没被限时掐断),后面的"挖"那轮直接用它
            SearchResult greedyDug = null;  // dugFree 那轮贪心兜底出来的完整挖法,等朝目标那轮比完再定
            // 各轮里离目标最近的半截路。最后那轮(全动作)常常一开始就撞 12 秒上限、0 展开没路,前面几轮的半截路被丢掉,
            // 人原地不动(11-07 测试存档岩浆湖边洞穴连失败 6 次);有它就先走这一段
            SearchResult best = null;
            void Keep(SearchResult r)
            {
                if (r == null || r.Path.Count == 0 || r.Status is not (SearchStatus.BudgetExceeded or SearchStatus.MapIncomplete)) return;
                int Left(SearchResult s) { var e = s.Path[s.Path.Count - 1].To.Tile; return Math.Abs(e.X - goal.Requested.X) + Math.Abs(e.Y - goal.Requested.Y); }
                if (best == null || Left(r) < Left(best)) best = r;
            }
            if (!needsTools)
            {
                result = Search(view, bare, start, goal, ResourceVector.Empty, EdgeExecs.NoTools, false, cancel, blockedMoves, waterGap: waterGap);
                if (Final(result)) return new RoutePlan(result, none);
                Keep(result);

                var materials = BuildingMaterials(stock);
                // 【先挖再搭】(11-11 主播"接着提速")。原来光走不通就先"只搭不挖"一轮(限时 3 秒),再挖。
                // 地下要挖的路"只搭"注定搜不到,白耗满 3 秒:11-10 直播 2267 次规划里,纯挖的路 116 条有 15 条、
                // 又挖又搭的 18 条有 12 条超过 3 秒,"展开=35 用时 185f"这种几乎全是它。主播定过"能不搭方块就不搭",
                // 挖得通本来就该先挖:有镐又带着材料时,挖那一轮提前,限时 DigFirstCap;挖不通再照原顺序搭
                if (DigFirst && materials.Count > 0 && (profile.PickPower > 0 || profile.AxePower > 0))
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var dug0 = Search(view, profile, start, goal, ResourceVector.Empty, null, true, cancel, blockedMoves, DominanceMode.IgnoreEdits, waterGap, DigFirstCap);
                    if (Final(dug0)) return new RoutePlan(dug0, none);
                    Keep(dug0);
                    if (clock.Elapsed < DigFirstCap * 0.9) dugFirst = dug0;
                }
                // 【先绳后块】(12-01 主播:"不可到达就用绳子,没绳子才垫方块")。光走、只挖都不通时,先只给绳(带镐:挂绳往上挖)搜一轮,
                // 限时 RopePassCap,到得了就不进"带方块"那轮。原来绳和方块混在一轮里按耗时比,地下常常先搜到垫柱子的路
                if (RopeFirst && materials.Count > 0 && RopeOnly(stock) is { } ropeStock)
                {
                    var roped = Search(view, profile, start, goal, ropeStock, null, true, cancel, blockedMoves, DominanceMode.IgnoreEdits, waterGap, RopePassCap);
                    if (Final(roped)) return new RoutePlan(roped, none);
                    Keep(roped);
                }
                if (materials.Count > 0)
                {
                    // In a deep shaft many labels differ only in the order of placing the same supports.
                    var dominance = Math.Abs(start.Tile.Y - goal.Requested.Y) >= 16
                        ? DominanceMode.IgnoreEdits : DominanceMode.ExactEdits;
                    var built = Search(view, bare, start, goal, ResourceVector.From(materials), EdgeExecs.NoTools, true, cancel, blockedMoves, dominance, waterGap, BuiltPassCap);
                    if (Final(built)) return Refine(view, profile, start, goal, stock, cancel, waterGap, blockedMoves, built);
                    Keep(built);
                }
            }

            // 挖过的格子不同就算不同标签时,地下换几种挖法就把预算用完了。这一轮同一站位只留最优的一条:
            // 路线照样合法,只是搜不到不算证明到不了,后面还有全动作那一轮
            if (profile.PickPower > 0 || profile.AxePower > 0)
            {
                var dug = dugFirst ?? Search(view, profile, start, goal, ResourceVector.Empty, null, true, cancel, blockedMoves, DominanceMode.IgnoreEdits, waterGap);
                if (Final(dug)) return new RoutePlan(dug, none);
                Keep(dug);

                // 不限方向、仍不花材料再搜一轮:带着一包材料进全动作那轮,同一站位要留很多条库存不同的标签,
                // 贪心轮也要几万次展开(1104 digbench 裂砖气泡:带材料 22000 次、不带 3600 次,路线一样)。
                // 这一轮最多 DigPassCap,只挖就能到的直接拿走;真要搭东西的交给下一轮
                if (BuildingMaterials(stock).Count > 0)
                {
                    var dugFree = Search(view, profile, start, goal, ResourceVector.Empty, null, false, cancel, blockedMoves, DominanceMode.IgnoreEdits, waterGap, DigPassCap);
                    // 【贪心兜底出来的挖法先不拿】(11-23 SwimNav 1122_144415/plan_144510)。钩爪边认斜坡后这一轮 w2 超预算,
                    // 贪心 w64 搜出"钩到目标正上方、横挖 57 往下挖 39"共 127 条边;下面朝目标那轮 106 次展开就有落下去 14 条边。
                    // 贪心的路只保证到得了、不保证快:留着跟朝目标那轮比帧数
                    if (dugFree.Status == SearchStatus.Complete && _lastGreedy) greedyDug = dugFree;
                    else if (Final(dugFree)) return new RoutePlan(dugFree, none);
                    else Keep(dugFree);
                }
            }

            // 又要搭又要挖、但施工一路朝着目标的路:先朝目标搭+挖搜一轮,限时。全动作那轮在大空屋里(背景墙满屋,
            // 哪儿都能放块)每次展开 30 多个后继,1105 新世界地牢门后那间高屋 40 万次展开都搜不到屋顶;
            // 只许朝目标施工的话分支少得多。搜不到再交给全动作那轮
            if ((profile.PickPower > 0 || profile.AxePower > 0) && BuildingMaterials(stock).Count > 0)
            {
                var toward = Search(view, profile, start, goal, stock, null, true, cancel, blockedMoves, DominanceMode.IgnoreEdits, waterGap, TowardPassCap);
                if (toward.Status == SearchStatus.Complete && toward.Path.All(e => EdgeExecs.Supported.Contains(e.Kind))
                    && (greedyDug == null || toward.Cost < greedyDug.Cost))
                {
                    // 比代价(Cost)不比帧数:代价里有搭方块的罚,"能不搭就不搭"照样算数(1123_024808:搭 18 段桥帧数少,代价不一定少)
                    if (greedyDug != null) Trace?.Invoke($"      朝目标那轮 代价{toward.Cost:0} {PathTicks(toward)}f 比贪心挖法 代价{greedyDug.Cost:0} {PathTicks(greedyDug)}f 好,用朝目标的");
                    var refined = Refine(view, profile, start, goal, stock, cancel, waterGap, blockedMoves, toward);
                    // 精修没在时限里做完(1123_031715/plan_032546:12 秒到了没出结果)就退回贪心挖法
                    if (greedyDug != null && !refined.Ready) return new RoutePlan(greedyDug, none);
                    return refined;
                }
            }
            // 贪心挖法比不过也没有更好的:照用,不再跑全动作那轮(全动作不限时,只为比快慢不值得)
            if (greedyDug != null) return new RoutePlan(greedyDug, none);

            // 从洞里回地面、挖进洞顶这类路要先搭再挖,只朝目标施工走不通。同一站位只留一条之后,
            // 那个防组合爆炸的限制也用不着了。失败时报这一轮的结果:前面几轮动作受限,说明不了全动作为什么没到
            var full = Search(view, profile, start, goal, stock, null, false, cancel, blockedMoves, DominanceMode.IgnoreEdits, waterGap);
            if (full.Status != SearchStatus.Complete)
            {
                Keep(full);
                return new RoutePlan(full.Path.Count == 0 && best != null ? best : full, none);
            }

            var needs = full.Path.Select(e => e.Kind).Where(k => !EdgeExecs.Supported.Contains(k)).Distinct().ToArray();
            if (needs.Length == 0) return Refine(view, profile, start, goal, stock, cancel, waterGap, blockedMoves, full, towardGoal: false);
            // 光走那轮跳过了就没有现成的"没到"结果,拿全动作的壳子改个状态顶上
            result ??= full with { Status = SearchStatus.Exhausted, Path = Array.Empty<NavEdge>(), IsProof = false };
            return new RoutePlan(result, needs);
        }

        // 【按附近行的目标,不为了站那一格去搭】(11-15 主播:家里寻路乱造东西,"优先尝试不建造物块不挖矿的寻路,其次只挖掘,
        // 最后建造+挖掘")。分档本来就有(Route:光走→先挖→只搭→挖→全动作),但"按附近行"会先定死一格(NearestStandSpot),
        // 分档只围着那一格转:11-15 商人站在一根竖平台柱顶上,那格光走、只挖都到不了,只搭那档垫一块就到,人在家里叠柱子搭桥。
        // 目标附近任何能站的格都行的时候:原来那条要搭,就把目标放宽成附近 NearAltRadius 格内能站的、不给材料再规划一次
        // (不给材料就只能光走或者挖,光走那档照样在前),到得了就用它
        public const int NearAltRadius = 3;
        static readonly TimeSpan NearAltCap = TimeSpan.FromSeconds(2);

        public static RoutePlan PlanNear(GridView view, NavProfile profile, AnchorPose start, NavGoal goal,
            ResourceVector stock, CancellationToken cancel, bool ignoreWater, bool noDig, bool noMine,
            IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blockedMoves)
        {
            var plan = Plan(view, profile, start, goal, stock, cancel, ignoreWater, noDig, noMine, blockedMoves);
            if (!plan.Ready || goal is not StandAt || cancel.IsCancellationRequested) return plan;
            var (blocks, ropes) = BuiltOn(plan.Result.Path);
            if (blocks + ropes == 0) return plan;
            using var capped = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            capped.CancelAfter(NearAltCap);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var alt = Plan(view, profile, start, new NearestStand(goal.Requested, NearAltRadius), ResourceVector.Empty, capped.Token, ignoreWater, noDig, noMine, blockedMoves);
            var (ab, ar) = alt.Ready ? BuiltOn(alt.Result.Path) : (0, 0);
            bool take = alt.Ready && ab + ar == 0 && alt.Result.Path.All(e => EdgeExecs.Supported.Contains(e.Kind));
            var end = !take ? goal.Requested : alt.Result.Path.Count > 0 ? alt.Result.Path[alt.Result.Path.Count - 1].To.Tile : start.Tile;
            Trace?.Invoke($"      附近 {NearAltRadius} 格不搭再搜(原路方块{blocks} 绳{ropes}) -> {alt.Result.Status} {clock.ElapsedMilliseconds}ms"
                + (take ? $" 换到 ({end.X},{end.Y}) 挖{alt.Result.Path.Sum(e => e.TilesCleared)}" : " 不换"));
            return take ? alt with { NearAlt = end } : plan;
        }

        // 这条路放了几块方块/平台、新放了几根绳。数的是边上的事件,和价格表算钱用的是同一份
        public static (int Blocks, int Ropes) BuiltOn(IReadOnlyList<NavEdge> path)
        {
            int blocks = 0, ropes = 0;
            foreach (var edge in path)
                foreach (var e in edge.Events)
                {
                    if (e.Kind == CostEventKind.BlockPlaced) blocks += e.Amount;
                    else if (e.Kind == CostEventKind.RopeLine) ropes += e.Amount;
                }
            return (blocks, ropes);
        }

        // 见 RefinePrices。found 没搭东西、没搜成、或者没更便宜的,原样返回
        // towardGoal 跟原来那条路出自的那一轮:只朝目标施工的轮搜得快;全动作那轮出来的路(比如翻墙,垫的那块不"朝目标")
        // 用只朝目标的搜法根本搜不出来,要放开
        static RoutePlan Refine(GridView view, NavProfile profile, AnchorPose start, NavGoal goal, ResourceVector stock,
            CancellationToken cancel, int waterGap, IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blockedMoves, SearchResult found,
            bool towardGoal = true)
        {
            var none = Array.Empty<EdgeKind>();
            var prices = RefinePrices;
            if (prices == null || found.Status != SearchStatus.Complete) return new RoutePlan(found, none);
            var (blocks, ropes) = BuiltOn(found.Path);
            if (blocks + ropes == 0) return new RoutePlan(found, none);

            // found.Cost 是按没罚的表算的,加上罚就是它在这张表里的价钱
            float bound = found.Cost + blocks * prices.PerBlockPlaced + ropes * prices.PerRopeLine;
            using var capped = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            int built = blocks + ropes;
            var refineCap = RefineCap + TimeSpan.FromMilliseconds(RefineMsPerBlock * built);
            capped.CancelAfter(refineCap < RefineMaxCap ? refineCap : RefineMaxCap);
            var policy = new NavPolicy(new PriceTableCost(prices), new TaskEnvelopePolicy(EnvelopeDown, EnvelopeUp), DominanceMode.IgnoreEdits);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // 权重和第一轮一样(2,估价取横竖里大的那个,是时间下界,封顶才不会错丢更便宜的路)
            var better = LabelSearch.Run(new SearchRequest
            {
                View = view,
                Profile = profile,
                Start = start,
                Goal = goal,
                Stock = stock,
                Policy = policy,
                Envelope = policy.Envelope.Create(start.Tile, goal.Requested),
                BlockedMoves = blockedMoves,
                BuildTowardGoalOnly = towardGoal,
                HeuristicWeight = Weight,
                MaxExpansions = Math.Min(RefineMaxBudget, RefineBudget + RefinePerBlock * built),
                WaterGap = waterGap,
                CostBound = bound
            }, capped.Token);
            var (nb, nr) = BuiltOn(better.Path);
            // 要搭得更少才换。搭的一样多、只快几帧的不换:原来那条路已经顺过连跳,换了白折腾
            bool take = better.Status == SearchStatus.Complete && better.Cost < bound
                && nb * prices.PerBlockPlaced + nr * prices.PerRopeLine < blocks * prices.PerBlockPlaced + ropes * prices.PerRopeLine
                && better.Path.All(e => EdgeExecs.Supported.Contains(e.Kind));
            Trace?.Invoke($"      搭方块加罚重搜 封顶{bound:0}(原路{found.Cost:0} 方块{blocks} 绳{ropes}) -> {better.Status} 价{better.Cost:0} 展开{better.Expanded} {clock.ElapsedMilliseconds}ms"
                + (take ? $" 换成 方块{nb} 绳{nr} 挖{better.Path.Sum(e => e.TilesCleared)}" : " 不换"));
            if (!take) return new RoutePlan(found, none);
            return new RoutePlan(better, none)
            {
                Refined = $"方块{blocks}→{nb} 绳{ropes}→{nr} 挖{found.Path.Sum(e => e.TilesCleared)}→{better.Path.Sum(e => e.TilesCleared)} 耗时{found.Path.Sum(e => e.Ticks)}→{better.Path.Sum(e => e.Ticks)}t"
            };
        }

        // 目标两种站法身体要占的格里都有实心块:不挖站不进去
        static bool GoalInRock(in GridOverlay world, NavGoal goal, NavProfile profile)
        {
            if (goal is not StandAt) return false;
            var wanted = goal.Requested;
            for (int left = wanted.X - profile.BodyCols + 1; left <= wanted.X; left++)
            {
                var body = new TileRect(left, wanted.Y - profile.BodyRows + 1, left + profile.BodyCols - 1, wanted.Y);
                if ((world.FlagsIn(body) & NavCellFlags.Solid) == 0) return false;
            }
            return true;
        }

        // 目标在一个封死的小空间里(地下小木屋最常见):按人的身体(BodyCols x BodyRows 的框)从目标泛洪,
        // 框里不能有实心格(门、平台、家具、网都算能过),一次挪一格。不碰起点、不碰没数据的格、不超过 SealedPocketBoxes 个框就围住了:
        // 不挖进不去。按身体泛洪是因为 1 格宽的缝、斜着拐的窄口人钻不过,按单格泛洪会从这种缝漏出去,判成没封死
        // (11-07 测试存档:木屋底下被以前的测试挖出一条斜通道,通到木屋底下那块空地的口子只有一格宽,单格泛洪漏了,拆墙没开,又超时)。
        // builtShell:挡住身体的那些格八成以上是"盖的"(其余是挖不动的或零星几格天然石头),不拆盖的基本进不去。
        // 11-07 (3416,1139) 那间木屋外壳 61 格盖的、4 格天然:天然那几格挨着 1 格宽的缝,挖开也钻不进 2 格宽的人。
        const int SealedPocketBoxes = 1200;
        const int BuiltShellRatio = 4;   // 盖的格数 >= 天然能挖格数 × 这个

        public static bool SealedPocket(in GridOverlay world, NavGoal goal, AnchorPose start, NavProfile profile, out bool builtShell)
        {
            builtShell = false;
            if (goal is MineTile) return false;
            int cols = profile.BodyCols, rows = profile.BodyRows;
            var g = goal.Requested;
            var startBody = TileRect.Covering(start.BodyBox(profile));
            var seen = new HashSet<TilePos>();   // 框的左上角
            var shell = new HashSet<TilePos>();
            var queue = new Queue<TilePos>();
            int built = 0, natural = 0;
            bool unknown = false;
            var grid = world;   // in 参数不能进局部函数

            // 这个框能不能放下身体;挡住的实心格记进外壳
            bool Fits(TilePos box)
            {
                bool clear = true;
                for (int x = box.X; x < box.X + cols; x++)
                    for (int y = box.Y; y < box.Y + rows; y++)
                    {
                        var c = grid[x, y];
                        if (c.Has(NavCellFlags.Unknown)) { unknown = true; return false; }
                        if (!c.Has(NavCellFlags.Solid)) continue;
                        clear = false;
                        if (!shell.Add(new TilePos(x, y))) continue;
                        if (c.Has(NavCellFlags.Built)) built++;
                        else if (!c.Has(NavCellFlags.Unbreakable)) natural++;
                    }
                return clear;
            }

            // 起点:压着目标格的框
            for (int left = g.X - cols + 1; left <= g.X; left++)
                for (int top = g.Y - rows + 1; top <= g.Y; top++)
                {
                    var box = new TilePos(left, top);
                    seen.Add(box);
                    if (Fits(box)) queue.Enqueue(box);
                    if (unknown) return false;
                }
            if (queue.Count == 0) return false;   // 目标贴着岩石,身体放不到它上面,不判

            int inside = 0;
            while (queue.Count > 0)
            {
                var b = queue.Dequeue();
                bool hitsStart = b.X <= startBody.MaxX && b.X + cols - 1 >= startBody.MinX && b.Y <= startBody.MaxY && b.Y + rows - 1 >= startBody.MinY;
                if (hitsStart || ++inside > SealedPocketBoxes) return false;
                foreach (var n in new[] { new TilePos(b.X, b.Y - 1), new TilePos(b.X - 1, b.Y), new TilePos(b.X + 1, b.Y), new TilePos(b.X, b.Y + 1) })
                {
                    if (!seen.Add(n)) continue;
                    if (Fits(n)) queue.Enqueue(n);
                    if (unknown) return false;
                }
            }
            builtShell = built > 0 && built >= natural * BuiltShellRatio;
            return true;
        }

        // 上一次 Search 的路线是不是 w2 超预算后贪心 w64 搜出来的(见 dugFree 那轮)
        [ThreadStatic] static bool _lastGreedy;

        static int PathTicks(SearchResult r) => r.Path.Sum(e => e.Ticks);

        static bool Final(SearchResult result) =>
            result.Status is SearchStatus.Complete or SearchStatus.Cancelled or SearchStatus.ExecutionMismatch;

        // 站到目标要占哪两列都得把 Unbreakable 的格清掉时,搜多久都到不了。树下的格就是这样:原版不让挖,
        // 模型也不知道砍了树之后能挖
        // 只算真挡身体的:挖不动【而且是实心】。自己盖的房子、场地里每个有东西的格都标 Unbreakable(蓝图保护),
        // 平台立柱、火把、绳、椅子这种人能穿过去的以前也算,站进屋里、站到工作台旁边、站到中线绳那一列一律 goal_blocked
        // (11-08 直播:盖房 Stock 走不到工作台、去军火商身边 goal_blocked 后肥鱼把椅子挖了、去战斗平台绳那列也一样)
        // 【自己盖的实心方块也算挡】(11-11):普通导航不拆自家房子(只有目标封死在小屋里时一开始就允许拆,见 Plan 开头的 SealedPocket),
        // 目标站位压着天花板、墙也一样站不进去。11-10 直播家里储物间只有 2 格高(天花板是盖的),肥鱼要站进箱子那一层,
        // 规划每次搜满 6~7 秒才放弃,连发 4 次;现在立刻报 goal_blocked,带上这一列能站的行
        static bool GoalBlocked(in GridOverlay world, NavGoal goal, NavProfile profile)
        {
            if (goal is not StandAt) return false;
            var wanted = goal.Requested;
            for (int left = wanted.X - profile.BodyCols + 1; left <= wanted.X; left++)
            {
                bool blocked = false;
                for (int x = left; x < left + profile.BodyCols && !blocked; x++)
                    for (int y = wanted.Y - profile.BodyRows + 1; y <= wanted.Y && !blocked; y++)
                        blocked = world[x, y].Has(NavCellFlags.Solid)
                            && (world[x, y].Has(NavCellFlags.Unbreakable) || !profile.DigBuilt && world[x, y].Has(NavCellFlags.Built));
                if (!blocked) return false;
            }
            return true;
        }

        // gy 是脚所在行。目标在地里或半空时,告诉调用方这一列人能站在哪行
        // 起点身子(左列,脚行;BodyCols×BodyRows)外扩 2 格里有水
        // 目标站位(以目标格为左下角)身子格里有水
        static bool GoalBodyWet(in GridOverlay world, TilePos goal, NavProfile profile)
        {
            for (int y = goal.Y - profile.BodyRows + 1; y <= goal.Y; y++)
                for (int x = goal.X; x < goal.X + profile.BodyCols; x++)
                    if (world[x, y].Has(NavCellFlags.Water)) return true;
            return false;
        }

        static bool StartNearWater(in GridOverlay world, AnchorPose start, NavProfile profile)
        {
            var t = start.Tile;
            for (int y = t.Y - profile.BodyRows - 1; y <= t.Y + 2; y++)
                for (int x = t.X - 2; x <= t.X + profile.BodyCols + 1; x++)
                    if (world[x, y].Has(NavCellFlags.Water)) return true;
            return false;
        }

        public static int? NearestStandRow(in GridOverlay world, TilePos goal, NavProfile profile, int maxReach = StandSearchRows)
        {
            for (int reach = 0; reach <= maxReach; reach++)
            {
                foreach (int row in new[] { goal.Y - reach, goal.Y + reach })
                    for (int left = goal.X - profile.BodyCols + 1; left <= goal.X; left++)
                        if (world.Walkable(left, row, profile.BodyCols, profile.BodyRows)) return row;
            }
            return null;
        }

        // 【按附近行找站位,先左右再上下】(11-08 测试:NPC 屋里盖房留下一根三格高的土沙柱子,目标那格站不了,
        // NearestStandRow 只在那一列上下找、还先往上,一路找到 6 行上面的房顶,人停在 NPC 头顶;
        // 直播里"寻路找到 NPC 的头顶"、肥鱼只好 tb_mine 挖下去也是这个)。
        // 先原地,再同一行左右 sideCols 列内由近到远;都不行才换行,先往下(地板)后往上,每行同样允许左右挪
        public static TilePos? NearestStandSpot(in GridOverlay world, TilePos goal, NavProfile profile, int maxReach, int sideCols = 4)
        {
            for (int reach = 0; reach <= maxReach; reach++)
                foreach (int row in reach == 0 ? new[] { goal.Y } : new[] { goal.Y + reach, goal.Y - reach })
                    for (int d = 0; d <= sideCols; d++)
                        foreach (int s in d == 0 ? new[] { 0 } : new[] { -d, d })
                            for (int left = goal.X + s - profile.BodyCols + 1; left <= goal.X + s; left++)
                                if (world.Walkable(left, row, profile.BodyCols, profile.BodyRows)) return new TilePos(goal.X + s, row);
            return null;
        }

        // 水下要换气时去哪:头出水就行
        public static TilePos? NearestAirStand(in GridOverlay world, TilePos from, NavProfile profile, int radius) =>
            NearestStandOutOfLiquid(world, from, profile, radius, 1);

        // 目标在水里时停在哪:整个身体都不沾水的最近站位。这片水被岩石封死、泛洪出不去时,
        // 就取直线最近的,人不会去挖穿,但至少走到跟前
        public static TilePos? NearestDryStand(in GridOverlay world, TilePos target, NavProfile profile, int radius)
        {
            if (NearestStandOutOfLiquid(world, target, profile, radius, profile.BodyRows, true) is { } shore) return shore;
            TilePos? best = null;
            int bestDist = int.MaxValue;
            for (int y = target.Y - radius; y <= target.Y + radius; y++)
                for (int x = target.X - radius; x <= target.X + radius; x++)
                {
                    int dist = Math.Abs(x - target.X) + Math.Abs(y - target.Y);
                    if (dist >= bestDist || !world.Standable(x, y, profile.BodyCols, profile.BodyRows)) continue;
                    if (WaterClearance.Near(world, x, y, profile.BodyCols, profile.BodyRows)) continue;
                    bestDist = dist;
                    best = new TilePos(x, y);
                }
            return best;
        }

        // 从人沿不实心的格往外泛洪,最先碰到的能站、从头往下 dryRows 行不在液体里的位置,返回身体左列和脚行。
        // 不穿岩石:隔壁的洞看着近,挖过去比爬上水面慢得多
        static TilePos? NearestStandOutOfLiquid(in GridOverlay world, TilePos from, NavProfile profile, int radius, int dryRows, bool waterGap = false)
        {
            const NavCellFlags liquid = NavCellFlags.Water | NavCellFlags.Lava | NavCellFlags.Wade | NavCellFlags.Honey;
            const NavCellFlags blocked = NavCellFlags.Solid | NavCellFlags.Unknown | GridOverlay.BodyUnsafe;
            int headUp = profile.BodyRows - 1;
            var seen = new HashSet<TilePos> { from };
            var queue = new Queue<TilePos>();
            queue.Enqueue(from);

            while (queue.Count > 0)
            {
                var cell = queue.Dequeue();
                for (int left = cell.X - profile.BodyCols + 1; left <= cell.X; left++)
                {
                    if (!world.Standable(left, cell.Y, profile.BodyCols, profile.BodyRows)) continue;
                    var top = new TileRect(left, cell.Y - headUp, left + profile.BodyCols - 1, cell.Y - headUp + dryRows - 1);
                    if ((world.FlagsIn(top) & liquid) == 0 && (!waterGap || !WaterClearance.Near(world, left, cell.Y, profile.BodyCols, profile.BodyRows))) return new TilePos(left, cell.Y);
                }

                foreach (var next in new[]
                {
                    new TilePos(cell.X, cell.Y - 1), new TilePos(cell.X - 1, cell.Y),
                    new TilePos(cell.X + 1, cell.Y), new TilePos(cell.X, cell.Y + 1)
                })
                {
                    if (Math.Max(Math.Abs(next.X - from.X), Math.Abs(next.Y - from.Y)) > radius) continue;
                    if ((world[next.X, next.Y].Flags & blocked) != 0 || !seen.Add(next)) continue;
                    queue.Enqueue(next);
                }
            }
            return null;
        }

        // 从人沿不实心的格泛洪,所有能站的位置里离 target 最近的一个。
        // 目标被挖不动的墙封着、寻路到不了时,走到这里再想办法
        public static TilePos? NearestOpenStand(in GridOverlay world, TilePos from, TilePos target, NavProfile profile, int radius)
        {
            const NavCellFlags blocked = NavCellFlags.Solid | NavCellFlags.Unknown | GridOverlay.BodyUnsafe;
            var seen = new HashSet<TilePos> { from };
            var queue = new Queue<TilePos>();
            queue.Enqueue(from);
            TilePos? best = null;
            long bestDist = long.MaxValue;
            while (queue.Count > 0)
            {
                var cell = queue.Dequeue();
                long dx = cell.X - target.X, dy = cell.Y - target.Y;
                if (dx * dx + dy * dy < bestDist && world.Standable(cell.X, cell.Y, profile.BodyCols, profile.BodyRows))
                {
                    bestDist = dx * dx + dy * dy;
                    best = cell;
                }
                foreach (var next in new[]
                {
                    new TilePos(cell.X, cell.Y - 1), new TilePos(cell.X - 1, cell.Y),
                    new TilePos(cell.X + 1, cell.Y), new TilePos(cell.X, cell.Y + 1)
                })
                {
                    if (Math.Max(Math.Abs(next.X - from.X), Math.Abs(next.Y - from.Y)) > radius) continue;
                    if ((world[next.X, next.Y].Flags & blocked) != 0 || !seen.Add(next)) continue;
                    queue.Enqueue(next);
                }
            }
            return best;
        }

        // 身上能施工的材料:绳、平台、土石
        // /nav_caps {"rope_first":false} 关
        public static bool RopeFirst = true;
        static readonly TimeSpan RopePassCap = TimeSpan.FromSeconds(1.5);
        // 只留绳的库存。绳太少(不够一人高)就算没有
        static ResourceVector? RopeOnly(ResourceVector stock)
        {
            int rope = new NavMaterials().RopeItem;
            return stock[rope] > 4 ? ResourceVector.From(new[] { new KeyValuePair<int, int>(rope, stock[rope]) }) : null;
        }

        static List<KeyValuePair<int, int>> BuildingMaterials(ResourceVector stock)
        {
            var whitelist = new NavMaterials();
            var materials = new List<KeyValuePair<int, int>>();
            foreach (int item in whitelist.SolidItems.Append(whitelist.RopeItem).Append(whitelist.PlatformItem))
                if (stock[item] > 0) materials.Add(new KeyValuePair<int, int>(item, stock[item]));
            return materials;
        }

        static SearchResult Search(GridView view, NavProfile profile, AnchorPose start, NavGoal goal, ResourceVector stock,
            IReadOnlySet<EdgeKind> allowed, bool towardGoal, CancellationToken cancel,
            IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blockedMoves,
            DominanceMode dominance = DominanceMode.ExactEdits, int waterGap = -1, TimeSpan? cap = null)
        {
            // cap 只管这一轮:到时按超预算算,后面的轮照常搜;整个规划被叫停还是 Cancelled
            using var capped = cap == null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancel);
            capped?.CancelAfter(cap.Value);
            var token = capped?.Token ?? cancel;
            int dx = Math.Abs(start.Tile.X - goal.Requested.X);
            int dy = Math.Abs(start.Tile.Y - goal.Requested.Y);
            int budget = BudgetOverride > 0 ? BudgetOverride : Math.Min(MaxBudget, BaseBudget + dx * 100 + dy * 900);
            var policy = new NavPolicy(new PriceTableCost(PriceTableCost.Mid),
                new TaskEnvelopePolicy(EnvelopeDown, EnvelopeUp), dominance);
            var envelope = policy.Envelope.Create(start.Tile, goal.Requested);

            SearchResult Once(float weight, int budget)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var found = LabelSearch.Run(new SearchRequest
                {
                    View = view,
                    Profile = profile,
                    Start = start,
                    Goal = goal,
                    Stock = stock,
                    Policy = policy,
                    Envelope = envelope,
                    AllowedEdges = allowed,
                    BlockedMoves = blockedMoves,
                    BuildTowardGoalOnly = towardGoal,
                    HeuristicWeight = weight,
                    MaxExpansions = budget,
                    WaterGap = waterGap
                }, token);
                Trace?.Invoke($"      轮 w{weight} 预算{budget} 镐{profile.PickPower} 动作{(allowed == null ? "全" : allowed.Count.ToString())} 朝目标={towardGoal} 支配={dominance} 库存{stock.Items.Count()}种"
                    + $" -> {found.Status} 展开{found.Expanded} 生成{found.Generated} 边{found.Path.Count} {clock.ElapsedMilliseconds}ms 终点({found.End.Tile.X},{found.End.Tile.Y})");
                return found;
            }

            while (true)
            {
                var result = Once(Weight, FirstBudget);
                _lastGreedy = false;
                if (result.Status == SearchStatus.BudgetExceeded)
                {
                    _lastGreedy = true;
                    var greedy = Once(GreedyWeight, budget);
                    var sc = System.Diagnostics.Stopwatch.StartNew();
                    result = SmoothJumps(view, profile, greedy, policy, blockedMoves, waterGap);
                    if (sc.ElapsedMilliseconds > 100) Trace?.Invoke($"      连跳换走路 {sc.ElapsedMilliseconds}ms");
                }
                if (result.Status == SearchStatus.Cancelled && !cancel.IsCancellationRequested)
                    result = result with { Status = SearchStatus.BudgetExceeded, IsProof = false };
                if (result.Status is not (SearchStatus.Exhausted or SearchStatus.MapIncomplete) || !result.HitEnvelope) return result;
                if (!policy.Envelope.TryWiden(envelope, SearchStatus.Exhausted, out envelope)) return result;
            }
        }

        // 【贪心那一轮出来的路一路连跳】。权重 64 只看离目标多近:一跳 10 格比走 10 步少展开 9 次,
        // 预算一紧,路线就全是跳。人在平地上蹦着走,每跳还要对齐落点,比走路慢一倍多
        // (1103 出门往东,(3224,317)->(3306,312) 每次连跳 10 下;诊断日志说这一行一路走得通)。
        // 跳的两头之间用不贪心的小搜索再找一遍,只走不挖不搭、比这一跳快才换掉
        // 【自己掐表,不跟规划的 12 秒】。贪心那一轮常常正好用满 12 秒,跟着它的取消信号这里一跳都换不了
        // (1103_172138 #1 用时 722f,照样连跳)。每次小搜索几百个展开,封顶 2 秒
        const int SmoothMinCols = 3, SmoothBudget = 600, SmoothMaxSearches = 40;
        static readonly TimeSpan SmoothTime = TimeSpan.FromSeconds(2);

        internal static SearchResult SmoothJumps(GridView view, NavProfile profile, SearchResult result, NavPolicy policy,
            IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> blockedMoves, int waterGap)
        {
            using var clock = new CancellationTokenSource(SmoothTime);
            var cancel = clock.Token;
            List<NavEdge> path = null;
            var bare = profile with { PickPower = 0, AxePower = 0 };
            int searches = 0;
            for (int i = 0; i < result.Path.Count; i++)
            {
                var edge = result.Path[i];
                // 挖过、放过之后快照就不是真实地形了,后面的不再换
                if (edge.Edits is { Length: > 0 }) searches = SmoothMaxSearches;
                // 没防火时不把跳换成走:换成的那段走路可能踩着狱炎石砖,这里只比 tick 看不见烫
                if (searches < SmoothMaxSearches && profile.FireSafe && edge.Kind == EdgeKind.Jump
                    && edge.From.Kind == PoseKind.Ground && edge.To.Kind == PoseKind.Ground
                    && Math.Abs(edge.To.Tile.X - edge.From.Tile.X) >= SmoothMinCols && !cancel.IsCancellationRequested)
                {
                    searches++;
                    var to = edge.To.Tile;
                    // StandAt 认身体盖住这一列的两种站法。往右走时给最右那列,先碰到的就是 To 本身
                    int col = to.X > edge.From.Tile.X ? to.X + profile.BodyCols - 1 : to.X;
                    var walk = LabelSearch.Run(new SearchRequest
                    {
                        View = view,
                        Profile = bare,
                        Start = edge.From,
                        Goal = new StandAt(new TilePos(col, to.Y)),
                        Stock = ResourceVector.Empty,
                        Policy = policy,
                        Envelope = policy.Envelope.Create(edge.From.Tile, to),
                        AllowedEdges = EdgeExecs.NoTools,
                        BlockedMoves = blockedMoves,
                        BuildTowardGoalOnly = true,
                        HeuristicWeight = 1f,
                        MaxExpansions = SmoothBudget,
                        WaterGap = waterGap
                    }, cancel);
                    if (walk.Status == SearchStatus.Complete && walk.Path.Count > 0 && walk.End == edge.To
                        && walk.Path.All(e => e.Edits is not { Length: > 0 })
                        && walk.Path.Sum(e => e.Ticks) < edge.Ticks)
                    {
                        path ??= new List<NavEdge>(result.Path.Take(i));
                        path.AddRange(walk.Path);
                        continue;
                    }
                }
                path?.Add(edge);
            }
            return path == null ? result : result with { Path = path };
        }
    }
}
