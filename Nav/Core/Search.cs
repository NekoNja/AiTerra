using System;
using System.Collections.Generic;
using System.Threading;

namespace AiTerra.Nav.Core
{
    // 多标签 A*。同一姿态可以同时留多个标签,因为剩余库存和地形修改不同的路线互相替代不了。
    // 结果语义是硬的:超预算只能是 Partial,搜索真正穷尽才是 Exhausted。

    public sealed record SearchRequest
    {
        public required GridView View { get; init; }
        public required NavProfile Profile { get; init; }
        public required AnchorPose Start { get; init; }
        public required NavGoal Goal { get; init; }
        public required ResourceVector Stock { get; init; }
        public required NavPolicy Policy { get; init; }
        public required NavEnvelope Envelope { get; init; }
        public NavMaterials Materials { get; init; } = new();
        public IPlacementRules Placement { get; init; } = new ProvisionalPlacementRules();

        // 跨重规划累计的状态,不能每次重规划清零。不填时 StockAtJobStart 取 Stock
        public ResourceVector StockAtJobStart { get; init; }
        public int TilesClearedBefore { get; init; }

        public int MaxExpansions { get; init; } = 15000;

        // 身体离水至少这么多格,0 是只要不泡水,负数不管水。人已经在这个范围里时可以往外走,
        // 普通导航不在目标附近豁免间隔;显式潜水请求才传负数
        public int WaterGap { get; init; } = -1;

        // 只生成朝目标前进的施工边。这样搜到穷尽也不算证明,调用方可以关掉再搜一次
        public bool BuildTowardGoalOnly { get; init; } = true;

        // 台阶朝远离目标的方向挖。目标那一侧的岩石挖不动时,要先往反方向挖上去再走回来
        public bool StairsAwayFromGoal { get; init; }

        // 大于 1 时路线不再保证最优,但能少展开很多状态。不影响穷尽的判断
        public float HeuristicWeight { get; init; } = 1f;

        // 只搜这些动作,为空时不限制。执行层还没实现的动作不能进路线,否则人走到半路才发现走不下去。
        // 被它挡掉的边算限制:这样搜到穷尽也不算证明
        public IReadOnlySet<EdgeKind> AllowedEdges { get; init; }

        public IReadOnlySet<(EdgeKind Kind, TilePos From, TilePos To)> BlockedMoves { get; init; }

        // 只要总价低于这个数的路。已花的加上到目标的时间下界到了这个数的标签直接丢:
        // 手里已经有一条这么贵的路,只想知道有没有更便宜的。被它丢过标签的穷尽不算证明
        public float CostBound { get; init; } = float.PositiveInfinity;

        // 憋气上限(帧),0 = 按档案算(BreathTicks × SwimBreathShare,起点在水下时放宽)。水下目标的回程检查用
        public int BreathLimitTicks { get; init; }
        // 目标在水下时先试一次能不能憋着气回到最后换气的地方(LabelSearch.CanReturn)。回程检查自己那次搜索不再查
        public bool ReturnCheck { get; init; } = true;
        // 落点头得露出水面才算到(回程检查用)
        public bool GoalHeadDry { get; init; }
    }

    public sealed record SearchResult
    {
        public SearchStatus Status { get; init; }

        // Complete 时是到目标的完整路线。Partial 时只是目前最接近目标的一段,不代表能到,可能为空
        public IReadOnlyList<NavEdge> Path { get; init; } = Array.Empty<NavEdge>();
        public AnchorPose End { get; init; }
        public float Cost { get; init; }

        // 路线在离水范围内走的格数。WaterGap 为负时不统计
        public int WetCells { get; init; }

        // 有边因为离水太近被挡掉。放宽间隔再搜才可能有不同结果
        public bool WaterFiltered { get; init; }

        // 有边因为憋不住气(头在水下待太久)被挡掉
        public bool BreathFiltered { get; init; }

        // NearestStand 解析出的落点,和原始目标一起返回给调用方
        public TilePos? ResolvedGoal { get; init; }

        public int Expanded { get; init; }
        public int Generated { get; init; }

        // IgnoreEdits 剪掉过地形不同的标签时为 false,这次穷尽不能当不可达证明
        public bool IsProof { get; init; }

        // 有合法的边因为 BuildTowardGoalOnly 或 AllowedEdges 被跳过,放开限制再搜可能有不同结果
        public bool Restricted { get; init; }

        // 有路线被边界挡住过。为 false 时放宽边界没有意义
        public bool HitEnvelope { get; init; }
        public bool SawUnloadedSection { get; init; }

        public bool IsPartial => Status == SearchStatus.BudgetExceeded;
    }

    public sealed class LabelSearch
    {
        sealed class Label
        {
            public AnchorPose Pose;
            public GridOverlay World;
            public ResourceVector Remaining;
            public int TilesCleared;
            public int WetCells;
            // 头连续泡在水里多少帧了(上次露头以后)。不用换气的人一直是 0
            public int Submerged;
            // 照这条路走到这里、接着往同方向跑时的横速估计(带符号,像素/帧)。只在有冲刺速度时算(带速起跳,JumpTable.CarryFor),
            // 不进支配比较:同一站位便宜的那条留下,速度跟着它
            public float Vx;
            public float G;
            public float H;
            public Label Parent;
            public NavEdge Via;
            public bool Dead;
        }

        // 【1.4.4待核实】速度上界用于启发函数:爬绳上行 8、下落 10 像素每 tick。
        // 这些值偏大只会让 h 偏小,不影响最优性
        const float MinTicksPerRowOnRope = 2f;
        const float MinTicksPerRowDown = 1.6f;
        const float StepUpTicksPerRow = 7f;

        // 在离水范围内每走一格多算这么多 tick。起点在水边时要尽快离开
        const float NearWaterPenalty = 150f;

        // 离目标这么近时不管离水多近。目标贴水时身体总要进去,这个范围够穿过 2 格的间隔

        // 起点在水边时给这么多格离开。不设限的话,从岸边出发的路线能贴着水面一路走下去
        const int WaterEscapeCells = 8;

        // 落脚时身子泡在岩浆里(免疫才进得去)每条边多算这么多 tick。免疫有时限,
        // 干路只比岩浆路远几格时走干路;岩浆是唯一的路或者绕很远时才下去
        const float WadePenalty = 40f;

        // 落脚时身子贴着烫的方块(脚下、头顶、两边各一格),又没有防火(FireSafe=false):这条边的耗时再多算 HotFactor 倍。
        // 烧多少血按贴着的时间算,所以按 tick 加价不按边数。1105 地狱遗迹里挖狱石,一路踩着、贴着狱炎石砖走,
        // Burning 烧了十几秒烧死。绕得开就绕,绕不开(挖狱石本来就要挨着)照走
        const float HotFactor = 6f;   // 1105 贴着狱炎石砖十几秒就烧死。没防火时烫地按 7 倍时间算:绕几格、跳过去都比踩上去便宜;地狱里到处是狱炎石,再高规划会为了躲它满地图挖

        readonly SearchRequest _request;
        readonly EdgeGen _edges;
        readonly ResourceVector _stockAtStart;
        readonly int _cols;
        readonly int _rows;
        readonly float _ticksPerCol;
        readonly float _ticksPerRowUp;
        readonly List<NavEdge> _buffer = new();
        readonly Dictionary<AnchorPose, List<Label>> _labels = new();
        readonly PriorityQueue<Label, (float F, float H, long Seq)> _open = new();
        readonly bool[] _nearWater;   // 窗口里离水 WaterGap 格以内的格。窗口里没水时是 null

        TilePos _target;
        AnchorPose? _resolvedPose;
        int _slackX;
        int _slackY;
        long _sequence;
        int _expanded;
        int _generated;
        bool _sawUnknown;
        bool _sawUnloadedSection;
        bool _prunedAcrossEdits;
        bool _filteredEdges;
        bool _waterFiltered;
        Label _closest;

        public SearchResult Result { get; private set; }

        public LabelSearch(SearchRequest request)
        {
            _request = request ?? throw new ArgumentNullException(nameof(request));
            _stockAtStart = request.StockAtJobStart ?? request.Stock;
            _cols = request.Profile.BodyCols;
            _rows = request.Profile.BodyRows;
            _ticksPerCol = NavUnits.TilePx / request.Profile.GroundSpeed;
            _nearWater = request.WaterGap >= 0 ? NearWaterMap(request.View, request.WaterGap) : null;

            var world = new GridOverlay(request.View);
            if (!PrepareGoal(world)) return;
            if (!StartHolds(world)) { Finish(SearchStatus.ExecutionMismatch, null); return; }

            var jumps = JumpTable.For(request.Profile);
            _carry = CarryJumps && jumps.CarryTables.Count > 0;
            var view = new TileRect(request.View.OriginX, request.View.OriginY,
                request.View.OriginX + request.View.Width - 1, request.View.OriginY + request.View.Height - 1);
            _ticksPerRowUp = (world.FlagsIn(view) & NavCellFlags.Rope) != 0
                ? MinTicksPerRowOnRope
                : MathF.Min(StepUpTicksPerRow, jumps.MinTicksPerRowUp);
            // 飞行、钩爪往上比跳快得多,但启发函数不按它们放低:放低后洞穴里搜索到处扩散,三轮加起来超 12 秒连半截路都没有
            // (11-07 测试存档岩浆湖边洞穴,展开次数 13 万 → 21 万)。飞行、钩爪边照常生成,便宜就会被选上

            _edges = new EdgeGen(new EdgeGenContext
            {
                Profile = request.Profile,
                Jumps = jumps,
                Envelope = request.Envelope,
                Materials = request.Materials,
                Placement = request.Placement,
                BuildToward = request.BuildTowardGoalOnly ? _target : null,
                Target = _target,
                StairDirection = (_target.X < request.Start.Tile.X) != request.StairsAwayFromGoal ? -1 : 1,
                MineTarget = request.Goal is MineTile mine ? mine.Requested : null
            });

            var p0 = request.Profile;
            _breathLimit = EdgeGen.SwimOn && p0.BreathTicks > 0 && !p0.Merman ? (int)(p0.BreathTicks * SwimBreathShare) : 0;
            var root = new Label
            {
                Pose = request.Start,
                World = world,
                Remaining = request.Stock,
                TilesCleared = request.TilesClearedBefore,
                // 起点头就泡在水里:已经憋掉的那部分算进去(快照 BreathLeftTicks)
                // 头在水下时至少记 1(快照那一刻气可能还是满的):CanReturn 靠它认出"起点就在水下"
                Submerged = _breathLimit > 0 && HeadWet(world, request.Start)
                    ? Math.Max(1, p0.BreathLeftTicks >= 0 ? p0.BreathTicks - p0.BreathLeftTicks : 0) : 0
            };
            // 起点头已经在水下(下水后重规划、氧气保护救人):照规矩算可能一条水下的边都不许了,连上岸的路都规划不出来。
            // 改成"剩下的气再加 BreathRescueTicks(约 10 秒,气没了才开始掉血)以内能露头的"都行。再不行氧气保护自己往上挖
            // (11-22 实测:原来只放宽 240 帧,27 行深的水井底下救援路线全被滤掉,人淹死)
            if (_breathLimit > 0 && root.Submerged > 0) _breathLimit = Math.Max(_breathLimit, p0.BreathTicks + BreathRescueTicks);
            if (_breathLimit > 0 && request.BreathLimitTicks > 0) _breathLimit = request.BreathLimitTicks;
            root.H = Heuristic(root.Pose);
            _closest = root;
            Insert(root);
        }

        public static readonly TilePos AnyFrom = new(int.MinValue, int.MinValue);
        // 落点写成 AnyTo 的:从这个起点出发的这种动作一律不要(11-23 钩爪一出手就钩在身边、人原地不动,换哪个落点都一样)
        public static readonly TilePos AnyTo = new(int.MinValue, int.MinValue + 1);

        public static SearchResult Run(SearchRequest request, CancellationToken cancel = default)
        {
            var search = new LabelSearch(request);
            while (!search.Advance(int.MaxValue, cancel)) { }
            return search.Result;
        }

        // 最多再展开 maxExpansions 个标签,返回是否已结束。调用方可以分片执行,不长时间占住线程
        public bool Advance(int maxExpansions, CancellationToken cancel = default)
        {
            for (int done = 0; Result == null && done < maxExpansions; done++)
            {
                if (cancel.IsCancellationRequested) { Finish(SearchStatus.Cancelled, _closest); break; }
                long t = NavProfiler.Stamp();
                bool live = TryPopLive(out var label);
                NavProfiler.Lap(NavProfiler.Pop, ref t);
                if (!live)
                {
                    bool incomplete = _sawUnknown || _edges.SawUnknown;
                    Finish(incomplete ? SearchStatus.MapIncomplete : SearchStatus.Exhausted, _closest);
                    break;
                }
                if (IsGoal(label)) { Finish(SearchStatus.Complete, label); break; }
                if (_expanded >= _request.MaxExpansions) { Finish(SearchStatus.BudgetExceeded, _closest); break; }

                _expanded++;
                if (label.H < _closest.H) _closest = label;
                NoteUnknownNearby(label);
                Expand(label);
            }
            return Result != null;
        }

        // 【带速起跳】(11-23,JumpPrim.Carry)开关:/nav_caps {"carry":false} 关掉,回到每跳先停稳对位(对比用)
        public static bool CarryJumps = true;
        bool _carry;
        // 有冲刺速度时往远离目标的方向走:离目标横向超过这么多列才加价,加 BackWalkFactor 倍真实耗时(见 EdgeCost)
        const int BackWalkFreeCols = 6, SmallDropRows = 4;
        const float LandSpeedLoss = 0.5f;
        public static float BackWalkFactor = 2f;

        // 走完这条边、接着往同方向跑时的横速估计。走路/迈台阶按原版地上加速推(JumpTable.RunSpeedAfter);
        // 普通跳和带速跳从落地横速起、按着方向跑到落点那格;别的边(掉落、挖、搭、钩爪、飞行、水里)一律当停下来算 0,宁可少用带速起跳
        float CarryAfter(float v, NavEdge edge, int wet)
        {
            if (wet > 0 || edge.Edits is { Length: > 0 } || edge.From.Kind != PoseKind.Ground || edge.To.Kind != PoseKind.Ground) return 0f;
            var p = _request.Profile;
            int dx = edge.To.Tile.X - edge.From.Tile.X, dir = Math.Sign(dx);
            if (dir == 0) return 0f;
            if (edge.Kind is EdgeKind.Walk or EdgeKind.StepUp)
                return dir * JumpTable.RunSpeedAfter(p, v * dir > 0f ? MathF.Abs(v) : 0f, Math.Abs(dx) * NavUnits.TilePx);
            // 顺着跑下小台阶(同方向的 Fall,掉 SmallDropRows 行以内):空中按着方向横速不变,落地接着跑(11-23 主播:"没有把高度算在里面",
            // 以前一下台阶就当停下,坑洼地面后面的走路全按静止起步算,显得比往回走去冲撞跳还贵)
            if (edge.Kind == EdgeKind.Fall && v * dir > 0f && edge.To.Tile.Y - edge.From.Tile.Y <= SmallDropRows)
                return dir * MathF.Abs(v);
            if (edge.Kind != EdgeKind.Jump || edge.Jump is not { } j || j.Steer != dir || j.LandVx * dir <= 0f
                || j.FastAir || j.Swim || j.Underwater || j.Controls != null || j.DashAt > 0 || j.Bee) return 0f;
            // 落地后按着方向从落地那一刻的左缘跑到落点那格的对齐位(LandLeft、对齐位都相对起跳列左边线)
            float aligned = j.Dx * NavUnits.TilePx + (j.BodyCols * NavUnits.TilePx - p.WidthPx) / 2f;
            // 落地那一下擦到台阶角、斜坡会掉速(离线坑洼跑道 4.02 → 3.30),先扣 LandSpeedLoss 再往后推
            return dir * JumpTable.RunSpeedAfter(p, MathF.Max(0f, MathF.Abs(j.LandVx) - LandSpeedLoss), MathF.Max(0f, (aligned - j.LandLeft) * dir));
        }

        bool TryPopLive(out Label label)
        {
            while (_open.TryDequeue(out label, out _))
                if (!label.Dead) return true;
            return false;
        }

        void Expand(Label label)
        {
            _buffer.Clear();
            _edges.CarryVx = label.Vx;
            _edges.Expand(label.Pose, label.World, label.Remaining, _buffer);
            long t = NavProfiler.Stamp();
            foreach (var edge in _buffer)
            {
                if (_request.AllowedEdges?.Contains(edge.Kind) == false) { _filteredEdges = true; continue; }
                // 起点写成 AnyFrom 的:不管从哪出发,这种动作到这个落点一律不要(钩爪落点反复对不上时用)
                if (_request.BlockedMoves?.Contains((edge.Kind, edge.From.Tile, edge.To.Tile)) == true
                    || _request.BlockedMoves?.Contains((edge.Kind, AnyFrom, edge.To.Tile)) == true
                    || _request.BlockedMoves?.Contains((edge.Kind, edge.From.Tile, AnyTo)) == true)
                {
                    _filteredEdges = true;
                    continue;
                }
                if (!label.Remaining.TryTake(edge.Consumption, out var rest)) continue;
                // 【蜂蜜块上不起跳】(11-19 #20,Player.UpdateJumpHeight IL:sticky 时跳的帧数 ÷10、速度 ÷5,15 帧 5.01 变成 1 帧 1.0)。
                // 没翅膀站在蜂蜜块上的跳一律跳不起来(有翅膀第二帧翅膀接上还飞得起来,只加价)
                if (edge.Kind == EdgeKind.Jump && !_request.Profile.HasWings && StickyFloor(label.World, edge.From))
                {
                    _filteredEdges = true;
                    continue;
                }
                // 挖格上限(地下狩猎每只怪最多挖 NavProfile.DigCap 格,11-19):超了的边不要,搜不到就报没路,狩猎换下一只
                if (_request.Profile.DigCap > 0 && edge.TilesCleared > 0 && label.TilesCleared + edge.TilesCleared > _request.Profile.DigCap)
                {
                    _filteredEdges = true;
                    continue;
                }

                var world = edge.Apply(label.World);
                NavProfiler.Lap(NavProfiler.Apply, ref t);
                int wet = _nearWater != null ? WaterCells(edge) : 0;
                if (_nearWater != null && BlockedByWater(label, edge, world, wet))
                {
                    _filteredEdges = _waterFiltered = true;
                    continue;
                }
                int submerged = 0;
                if (_breathLimit > 0)
                {
                    bool headTo = HeadWet(world, edge.To);
                    if (headTo || HeadWet(label.World, label.Pose) || SweepHeadWet(world, edge))
                    {
                        // 头在水里的边整条按憋着气算(出水那条也是,偏保守);落点露头就算换过气
                        int used = label.Submerged + edge.Ticks;
                        if (used > _breathLimit) { _filteredEdges = _breathFiltered = true; continue; }
                        submerged = headTo ? used : 0;
                    }
                }
                _generated++;

                var next = new Label
                {
                    Pose = edge.To,
                    World = world,
                    Remaining = rest,
                    TilesCleared = label.TilesCleared + edge.TilesCleared,
                    WetCells = label.WetCells + wet,
                    Submerged = submerged,
                    Vx = _carry ? CarryAfter(label.Vx, edge, wet) : 0f,
                    G = label.G + EdgeCost(label, edge) + wet * NearWaterPenalty + (Wading(world, edge.To) ? WadePenalty : 0f)
                        + (!_request.Profile.FireSafe && TouchesHot(world, edge.To) ? HotFactor * edge.Ticks : 0f)
                        + (TouchesThorn(world, edge.To) ? ThornTicks : 0f)
                        + (InSticky(world, edge.From) || InSticky(world, edge.To) ? StickyFactor * edge.Ticks : 0f),
                    Parent = label,
                    Via = edge
                };
                next.H = Heuristic(next.Pose);
                if (next.G + next.H >= _request.CostBound) { _filteredEdges = true; continue; }
                Insert(next);
                NavProfiler.Lap(NavProfiler.Insert, ref t);
            }
        }

        // 【憋气】(11-22 游过深水,原版 Player.CheckDrowning 见 NavProfile.BreathTicks)。一条路头连续泡在水里的时间不超过满气的这么多,
        // 剩下的留给执行比规划慢(水里走、跳的误差,打怪)和氧气保护(Bot/Oxygen 气低于 10% 接手上浮)。
        // 目标本身在水里(水下的箱子)时:到目标最多用掉 SwimGoalShare,而且要先试一次回程(CanReturn):从目标憋着剩下的气
        // 回到这条路最后换气的那个站位(SwimReturnShare 以内),回不去就不算到。11-22 实测蘑菇湖下面金箱:顺着 27 行深的水井掉下去 10 秒就到,
        // 没脚蹼、井壁是直的,跳不上来,人在井底淹死。"掉下去容易、爬上来难"的地方光按时间对半分不够
        public const float SwimBreathShare = 0.7f, SwimGoalShare = 0.6f, SwimReturnShare = 0.9f;
        const int BreathRescueTicks = 600;
        const int MaxReturnChecks = 4, ReturnBudget = 2000;
        static readonly TimeSpan ReturnCap = TimeSpan.FromMilliseconds(150);
        int _returnChecks;
        readonly Dictionary<(AnchorPose, int), bool> _returnCache = new();

        // 离线调试:回程检查每次的结果
        public static Action<string> ReturnTrace;

        bool CanReturn(Label label)
        {
            var entry = label;
            while (entry.Parent != null && entry.Submerged > 0) entry = entry.Parent;
            if (entry.Submerged > 0) return true;   // 起点就在水下(半路重规划):这条路下水前已经查过回程,这里查不了
            if (entry.Pose.Kind != PoseKind.Ground) return false;
            var key = (label.Pose, label.Submerged / 60);
            if (_returnCache.TryGetValue(key, out bool ok)) return ok;
            if (++_returnChecks > MaxReturnChecks) return false;
            var p = _request.Profile;
            var back = LabelSearch.Run(_request with
            {
                Profile = p with { BreathLeftTicks = Math.Max(0, p.BreathTicks - label.Submerged) },
                Start = label.Pose,
                Goal = new StandAt(entry.Pose.Tile),
                Stock = label.Remaining,
                StockAtJobStart = _stockAtStart,
                TilesClearedBefore = label.TilesCleared,
                MaxExpansions = ReturnBudget,
                BuildTowardGoalOnly = false,
                CostBound = float.PositiveInfinity,
                BreathLimitTicks = (int)(p.BreathTicks * SwimReturnShare),
                ReturnCheck = false,
                GoalHeadDry = true
            }, new System.Threading.CancellationTokenSource(ReturnCap).Token);
            ok = back.Status == SearchStatus.Complete;
            ReturnTrace?.Invoke($"回程检查 {label.Pose.Tile}->{entry.Pose.Tile} 憋了{label.Submerged} -> {back.Status} 展开{back.Expanded} 终点{back.End.Tile.X},{back.End.Tile.Y}");
            _returnCache[key] = ok;
            if (!ok) _breathFiltered = true;
            return ok;
        }
        int _breathLimit;
        bool _breathFiltered;

        // 头泡在水里(原版 DrownCollision:头顶往上 2px 起 10×12 的框,对齐站位时就是身体最上面一行、居中的两列)
        bool HeadWet(in GridOverlay world, AnchorPose pose)
        {
            int top = pose.Tile.Y - _rows + 1;
            int c0 = pose.Kind == PoseKind.Rope ? pose.Tile.X - 1 : pose.Tile.X, c1 = pose.Kind == PoseKind.Rope ? pose.Tile.X + 1 : pose.Tile.X + _cols - 1;
            for (int c = c0; c <= c1; c++)
            {
                var cell = world[c, top];
                if (cell.Has(NavCellFlags.Water) && !cell.Has(NavCellFlags.Solid)) return true;
            }
            return false;
        }

        // 边内竖直经过的那几段(掉落、爬绳)头有没有泡过水
        bool SweepHeadWet(in GridOverlay world, NavEdge edge)
        {
            foreach (var s in edge.Sweeps)
            {
                int step = s.FromFeet <= s.ToFeet ? 1 : -1;
                for (int feet = s.FromFeet; ; feet += step)
                {
                    for (int c = s.Col; c < s.Col + _cols; c++)
                    {
                        var cell = world[c, feet - _rows + 1];
                        if (cell.Has(NavCellFlags.Water) && !cell.Has(NavCellFlags.Solid)) return true;
                    }
                    if (feet == s.ToFeet) break;
                }
            }
            return false;
        }

        // 【蜂蜜里慢】(11-19 #20,IL 核对):泡在蜂蜜里每帧位移 ×0.25(Player.HoneyCollision),站在蜂蜜块上跑速、加速 ×0.25
        // (Player.Update sticky 分支)。边的耗时是按干地/水里算的,真走要慢三四倍。起点或落点身子泡在蜂蜜里、脚下是蜂蜜块的边,
        // 耗时多算 StickyFactor 倍:能绕就绕,泡在里面了挑最短的路出去
        const float StickyFactor = 3f;
        bool InSticky(in GridOverlay world, AnchorPose pose) =>
            pose.Kind == PoseKind.Ground
            && ((world.BodyFlags(pose.Tile.X, pose.Tile.Y, _cols, _rows) & NavCellFlags.Sticky) != 0 || StickyFloor(world, pose));

        // 脚下踩着蜂蜜块(实心 + Sticky)
        bool StickyFloor(in GridOverlay world, AnchorPose pose)
        {
            if (pose.Kind != PoseKind.Ground) return false;
            for (int c = pose.Tile.X; c < pose.Tile.X + _cols; c++)
            {
                var below = world[c, pose.Tile.Y + 1];
                if (below.Has(NavCellFlags.Sticky) && below.Has(NavCellFlags.Solid)) return true;
            }
            return false;
        }

        // 身子那一圈(左右、头顶、脚下各多一格)里有烫的方块
        // 落脚时身子压着荆棘:挨一下扎(原版碰着荆棘按格扣血,之后有无敌帧)。按 ThornTicks 加价:
        // 绕几格、挥一下砍掉(镐/刀一下十几 tick)都比硬穿便宜,真绕不开才穿;不再整片当墙(11-06 主播:惩罚太高)
        const float ThornTicks = 45f;
        bool TouchesThorn(in GridOverlay world, AnchorPose pose) =>
            (world.FlagsIn(pose.BodyBox(_request.Profile)) & NavCellFlags.Thorn) != 0;

        bool TouchesHot(in GridOverlay world, AnchorPose pose) =>
            (world.FlagsIn(new TileRect(pose.Tile.X - 1, pose.Tile.Y - _rows, pose.Tile.X + _cols, pose.Tile.Y + 1)) & NavCellFlags.Hot) != 0;

        bool Wading(in GridOverlay world, AnchorPose pose) =>
            (world.BodyFlags(pose.Tile.X, pose.Tile.Y, _cols, _rows) & NavCellFlags.Wade) != 0;

        static bool[] NearWaterMap(GridView view, int gap)
        {
            bool[] map = null;
            int w = view.Width, h = view.Height;
            var small = WaterClearance.SmallWaterMask(view);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    if (!view[view.OriginX + x, view.OriginY + y].Has(NavCellFlags.Water)) continue;
                    if (small != null && small[y * w + x]) continue;   // 小水洼不算水,见 WaterClearance.SmallWaterCells
                    map ??= new bool[w * h];
                    for (int ny = Math.Max(0, y - gap); ny <= Math.Min(h - 1, y + gap); ny++)
                        for (int nx = Math.Max(0, x - gap); nx <= Math.Min(w - 1, x + gap); nx++)
                            map[ny * w + nx] = true;
                }
            return map;
        }

        bool NearWater(int x, int y)
        {
            var v = _request.View;
            x -= v.OriginX;
            y -= v.OriginY;
            return x >= 0 && y >= 0 && x < v.Width && y < v.Height && _nearWater[y * v.Width + x];
        }

        bool BodyNearWater(int x, int feet)
        {
            for (int col = x; col < x + _cols; col++)
                for (int row = feet - _rows + 1; row <= feet; row++)
                    if (NearWater(col, row)) return true;
            return false;
        }

        // 这条边在离水范围内走了几格,没进范围是 0。落点之外还要看半路:跳过水面、掉下去擦过水边都算。
        // 一次掉很深按经过的行算
        int WaterCells(NavEdge edge)
        {
            var to = edge.To.Tile;
            if (BodyNearWater(to.X, to.Y)) return Math.Max(1, Math.Abs(to.Y - edge.From.Tile.Y));
            foreach (var sweep in edge.Sweeps)
            {
                int step = sweep.FromFeet <= sweep.ToFeet ? 1 : -1;
                for (int feet = sweep.FromFeet; feet != sweep.ToFeet + step; feet += step)
                    if (BodyNearWater(sweep.Col, feet)) return 1;
            }
            // 跳/飞只看落点(主播 11-08 定"飞越水面不限,只管落点"):轨迹本来就不许进水格(JumpForbidden 含 Water),
            // 贴着水面、擦着水边飞过去不算。以前为了不贴着水飞,能飞过去的地方架桥(11-09 测试存档丛林小水洼)
            return 0;
        }

        // 已经泡在水里的只管往外走。其余情况:不许下水;不许挖开贴水的格,水会灌进来,快照里的干路走到那时已经不干了;
        // 不在离水范围里的不许走进去。间隔放宽到 0 时只剩不下水
        bool BlockedByWater(Label label, NavEdge edge, in GridOverlay after, int wet)
        {
            var from = label.Pose.Tile;
            var to = edge.To.Tile;
            if (_request.WaterGap > 0)
                foreach (var edit in edge.Edits)
                    if (edit.Kind == EditKind.Clear && NearWater(edit.Tile.X, edit.Tile.Y)) return true;
            if (wet == 0) return false;
            if (!BodyNearWater(from.X, from.Y) || label.WetCells >= WaterEscapeCells) return true;
            // 起点在离水范围里:WaterEscapeCells 格内可以走出来。【只要身体不碰水就行,离水近一点也允许】
            // (11-15 渔夫任务:钓完鱼人站在岸边一块高出来的地方 (2989,486),出去第一步得先往下掉一点、离水更近,
            // 原来"不许往更近走"把唯一的出口也拦了,规划一条边都没有,报 water_blocked,回去交不了任务)
            // 原来就在水里的(垫方块爬出水)照旧能出来:只拦"从没碰水走到碰水"
            return WaterDistance(to.X, to.Y) == 0 && WaterDistance(from.X, from.Y) > 0;
        }

        int WaterDistance(int x, int feet)
        {
            for (int gap = 0; gap <= _request.WaterGap; gap++)
                if ((new GridOverlay(_request.View).FlagsIn(new TileRect(x - gap, feet - _rows + 1 - gap, x + _cols - 1 + gap, feet + gap)) & NavCellFlags.Water) != 0) return gap;
            return _request.WaterGap + 1;
        }

        static bool NextToWater(in GridOverlay w, TilePos t) =>
            w[t.X - 1, t.Y].Has(NavCellFlags.Water) || w[t.X + 1, t.Y].Has(NavCellFlags.Water)
            || w[t.X, t.Y - 1].Has(NavCellFlags.Water) || w[t.X, t.Y + 1].Has(NavCellFlags.Water);

        float EdgeCost(Label from, NavEdge edge)
        {
            var context = new CostContext(_stockAtStart, from.Remaining, from.TilesCleared);
            float cost = _request.Policy.Cost.Score(edge.Events, context)
                + _request.Policy.Envelope.PenaltyTicks(edge.FeetRows, _request.Envelope, _target.Y);
            if (!(cost >= 0f) || float.IsInfinity(cost))
                throw new InvalidOperationException($"{edge.Kind} 的成本 {cost} 不是有限的非负数");
            // 【走路按真实起步算】(11-23 主播:"骑疾旋鼬老是回头")。走路边的耗时按满冲刺速度给(EdgeGen._walkTicks,疾旋鼬 9 → 2 帧/格),
            // 实际从静止起步一格 4~20 帧:规划器以为往回退 10 格只要 20 帧,常常先往回走一段再冲撞跳。
            // 有冲刺速度时按这条路走到这里的横速(Label.Vx)逐帧推:顺着跑越跑越便宜,掉头要先刹停再起步
            if (_carry && edge.Kind is EdgeKind.Walk or EdgeKind.StepUp && edge.Edits is not { Length: > 0 } && edge.From.Kind == PoseKind.Ground)
            {
                int dx = edge.To.Tile.X - edge.From.Tile.X;
                float real = JumpTable.RunTicks(_request.Profile, from.Vx * Math.Sign(dx), Math.Abs(dx) * NavUnits.TilePx);
                if (real > edge.Ticks) cost += real - edge.Ticks;
                // 【不为助跑往回走】(11-23 主播:"地势不平的地面还是有回头"):离目标还远时往反方向走的那几格再加 BackWalkFactor 倍。
                // 实测(西线 3232→2850):规划先往回退 8~10 格、刹停,再用冲撞跳一下冲 30 格正好落到航点上;冲撞要停稳才冲,还多冲 10~40px
                if (dx != 0 && Math.Abs(_target.X - edge.From.Tile.X) > BackWalkFreeCols && Math.Sign(dx) != Math.Sign(_target.X - edge.From.Tile.X))
                    cost += BackWalkFactor * real;
            }
            return cost * MoveBonus(edge);
        }

        // 【移动工具加分】(11-16 主播:"钩爪一次钩越远加分越多,能大幅提高移动速度;史莱姆的纵向跳跃和落下、翅膀、
        // 魔毯按漂浮距离都要加分")。按边的跨度给代价打折(不低于 MinBonus):同样到得了,优先用这些工具的路线。
        // /nav_caps {"bonus":false} 关(MoveBonusOn)
        public static bool MoveBonusOn = true;
        const float MinBonus = 0.4f;
        float MoveBonus(NavEdge edge)
        {
            if (!MoveBonusOn) return 1f;
            var p = _request.Profile;
            int dx = Math.Abs(edge.To.Tile.X - edge.From.Tile.X), dy = Math.Abs(edge.To.Tile.Y - edge.From.Tile.Y);
            switch (edge.Kind)
            {
                case EdgeKind.Grapple:
                    // 一钩 10 格打 75 折,24 格以上 4 折
                    return Math.Max(MinBonus, 1f - 0.025f * (dx + dy));
                case EdgeKind.Jump:
                case EdgeKind.Fall:
                    if (p.OnSlime && dy >= 4) return Math.Max(0.6f, 1f - 0.02f * dy);              // 史莱姆跳得高、落下不摔
                    if (edge.Kind == EdgeKind.Jump && p.HasWings && dx + dy >= 6) return Math.Max(0.6f, 1f - 0.01f * (dx + dy));   // 翅膀
                    if (edge.Kind == EdgeKind.Jump && p.HasCarpet && dx >= 6) return Math.Max(0.6f, 1f - 0.015f * dx);           // 魔毯横着飘
                    if (edge.Kind == EdgeKind.Jump && edge.Jump is { DashAt: > 0 } && dx >= 6) return Math.Max(0.6f, 1f - 0.015f * dx);   // 冲刺
                    if (edge.Kind == EdgeKind.Jump && edge.Jump is { Bee: true } && dx + dy >= 6) return Math.Max(0.6f, 1f - 0.01f * (dx + dy));   // 骑蜂飞
                    return 1f;
                default:
                    return 1f;
            }
        }

        void Insert(Label label)
        {
            if (!_labels.TryGetValue(label.Pose, out var peers))
            {
                peers = new List<Label>(2);
                _labels[label.Pose] = peers;
            }

            foreach (var peer in peers)
                if (Dominates(peer, label)) return;

            for (int i = peers.Count - 1; i >= 0; i--)
            {
                if (!Dominates(label, peers[i])) continue;
                peers[i].Dead = true;
                peers.RemoveAt(i);
            }

            peers.Add(label);
            _open.Enqueue(label, (label.G + label.H * _request.HeuristicWeight, label.H, _sequence++));
        }

        // 库存还剩这么多以上就算"管够",支配比较里不再区分多几块少几块(见 ResourceVector.CoversSaturated)
        public static int PlentyStock = 100;

        bool Dominates(Label a, Label b)
        {
            if (a.G > b.G || a.TilesCleared > b.TilesCleared || a.Submerged > b.Submerged || !a.Remaining.CoversSaturated(b.Remaining, PlentyStock)) return false;
            bool sameWorld = a.World.SameContent(b.World);
            if (_request.Policy.Dominance == DominanceMode.ExactEdits) return sameWorld;
            _prunedAcrossEdits |= !sameWorld;
            return true;
        }

        // 贴着身体的一圈里有未知格才算没搜完。隔着实心墙的窗口外面走不到,不影响穷尽
        void NoteUnknownNearby(Label label)
        {
            var view = _request.View;
            if (_sawUnknown && (_sawUnloadedSection || !view.HasUnknown)) return;
            var t = label.Pose.Tile;
            int left = label.Pose.Kind == PoseKind.Rope ? t.X - 1 : t.X;
            var around = new TileRect(left - 1, t.Y - _rows, t.X + _cols, t.Y + 1);
            if ((label.World.FlagsIn(around) & NavCellFlags.Unknown) == 0) return;
            _sawUnknown = true;
            if (!view.HasUnknown || _sawUnloadedSection) return;
            // A snapshot edge and an unsynced section are both Unknown, but only the latter is inside the view.
            for (int y = Math.Max(around.MinY, view.OriginY); y <= Math.Min(around.MaxY, view.OriginY + view.Height - 1); y++)
                for (int x = Math.Max(around.MinX, view.OriginX); x <= Math.Min(around.MaxX, view.OriginX + view.Width - 1); x++)
                    if (view[x, y].Has(NavCellFlags.Unknown)) { _sawUnloadedSection = true; return; }
        }

        bool StartHolds(in GridOverlay world)
        {
            var start = _request.Start;
            return start.Kind == PoseKind.Ground
                ? world.CanOccupy(start.Tile.X, start.Tile.Y, _cols, _rows)
                : world[start.Tile.X, start.Tile.Y - _rows].Has(NavCellFlags.Rope);
        }

        bool PrepareGoal(in GridOverlay world)
        {
            _target = _request.Goal.Requested;
            switch (_request.Goal)
            {
                case StandAt:
                    _slackX = _cols;
                    return true;
                case NearestStand nearest:
                    if (!TryResolveNearest(nearest, world, out var pose))
                    {
                        Finish(_sawUnknown ? SearchStatus.MapIncomplete : SearchStatus.Exhausted, null);
                        return false;
                    }
                    _resolvedPose = pose;
                    _target = pose.Tile;
                    _slackX = 1;
                    return true;
                default:
                    _slackX = _request.Profile.TileRangeX + _cols;
                    _slackY = _request.Profile.TileRangeY + _rows;
                    return true;
            }
        }

        // 从目标向外泛洪,只走不实心的格,所以不会穿过岩石落到洞里
        bool TryResolveNearest(NearestStand goal, in GridOverlay world, out AnchorPose pose)
        {
            var origin = goal.Requested;
            var seen = new HashSet<TilePos> { origin };
            var queue = new Queue<TilePos>();
            queue.Enqueue(origin);

            while (queue.Count > 0)
            {
                var cell = queue.Dequeue();
                for (int x = cell.X - _cols + 1; x <= cell.X; x++)
                {
                    if (!world.CanStand(x, cell.Y, _cols, _rows)) continue;
                    pose = AnchorPose.OnGround(x, cell.Y);
                    return true;
                }

                foreach (var next in new[]
                {
                    new TilePos(cell.X - 1, cell.Y), new TilePos(cell.X + 1, cell.Y),
                    new TilePos(cell.X, cell.Y - 1), new TilePos(cell.X, cell.Y + 1)
                })
                {
                    if (Math.Max(Math.Abs(next.X - origin.X), Math.Abs(next.Y - origin.Y)) > goal.Radius) continue;
                    var flags = world[next.X, next.Y];
                    _sawUnknown |= flags.Has(NavCellFlags.Unknown);
                    // 裂砖一镐就开,找站位时允许穿过去:航点偶尔落在裂砖堆里,旁边的空格照样能当目标
                    if ((flags.Has(NavCellFlags.Solid | NavCellFlags.Unknown) && !flags.Has(NavCellFlags.Cracked)) || !seen.Add(next)) continue;
                    queue.Enqueue(next);
                }
            }
            pose = default;
            return false;
        }

        // 只说明这个姿态在模型里满足目标。真正的到达由执行层用真实玩家状态验收
        bool IsGoal(Label label)
        {
            if (!AtGoal(label)) return false;
            // 头在水下的目标:憋气够不够、回不回得来(到了目标才查,回程检查一次几十毫秒)
            if (_breathLimit > 0 && label.Submerged > 0)
            {
                if (_request.GoalHeadDry || label.Submerged > _request.Profile.BreathTicks * SwimGoalShare) return false;
                if (_request.ReturnCheck && !CanReturn(label)) return false;
            }
            return true;
        }

        bool AtGoal(Label label)
        {
            if (label.Pose.Kind != PoseKind.Ground) return false;
            var tile = label.Pose.Tile;
            if (_nearWater != null && BodyNearWater(tile.X, tile.Y)) return false;
            var wanted = _request.Goal.Requested;
            var cell = label.World[wanted.X, wanted.Y];
            switch (_request.Goal)
            {
                case StandAt:
                    return tile.Y == wanted.Y && tile.X <= wanted.X && wanted.X < tile.X + _cols
                        && label.World.CanOccupy(tile.X, tile.Y, _cols, _rows);
                case NearestStand:
                    return label.Pose == _resolvedPose;
                case ReachTile reach:
                    if (cell.Has(NavCellFlags.Unknown)) { _sawUnknown = true; return false; }
                    if (reach.Interaction)
                        return TileReach.CanInteract(label.Pose.BodyBox(_request.Profile), wanted,
                            _request.Profile.TileRangeX, _request.Profile.TileRangeY);
                    return InReach(label.Pose, wanted);
                case MineTile:
                    if (cell.Has(NavCellFlags.Unknown)) { _sawUnknown = true; return false; }
                    return !cell.Has(NavCellFlags.Occupied | NavCellFlags.Solid);
                default:
                    return false;
            }
        }

        bool InReach(AnchorPose pose, TilePos tile)
        {
            var body = pose.BodyBox(_request.Profile);
            return TileReach.InRange(body, tile, _request.Profile.TileRangeX, _request.Profile.TileRangeY);
        }

        // 权重到这么大就算贪心轮,估价改成横竖相加。GreedySum 是离线基准做 A/B 的开关
        const float GreedySumWeight = 8f;
        public static bool GreedySum = true;

        // 时间下界。成本模型要保留 Ticks 事件的全部时间,否则这个下界可能偏大。
        // 贪心轮改用横竖相加:取大的那个时,竖向差距大的话横着走 h 不变、一步只贵几 tick,挖一行要两三百,
        // 搜索会先把洞里横着能走到的地方全走一遍再挖一格(1104 直播 #410 挖 40 行 MineDown 展开 14000 还没完,
        // 离线同样 40 行土 2000 次就完)。相加不是真实时间的下界(跑着落下去横竖是同时的),只给不保证最优的贪心轮用
        float Heuristic(AnchorPose pose)
        {
            int dx = Math.Max(0, Math.Abs(pose.Tile.X - _target.X) - _slackX);
            int dy = pose.Tile.Y - _target.Y;
            int up = Math.Max(0, dy - _slackY);
            int down = Math.Max(0, -dy - _slackY);
            float across = dx * _ticksPerCol, vertical = MathF.Max(up * _ticksPerRowUp, down * MinTicksPerRowDown);
            return GreedySum && _request.HeuristicWeight >= GreedySumWeight ? across + vertical : MathF.Max(across, vertical);
        }

        void Finish(SearchStatus status, Label end)
        {
            var path = new List<NavEdge>();
            for (var label = end; label?.Via != null; label = label.Parent)
                path.Add(label.Via);
            path.Reverse();

            Result = new SearchResult
            {
                Status = status,
                Path = path,
                End = end?.Pose ?? _request.Start,
                Cost = end?.G ?? 0f,
                WetCells = end?.WetCells ?? 0,
                WaterFiltered = _waterFiltered,
                BreathFiltered = _breathFiltered,
                ResolvedGoal = _resolvedPose?.Tile,
                Expanded = _expanded,
                Generated = _generated,
                IsProof = status == SearchStatus.Exhausted && !_prunedAcrossEdits && !_filteredEdges
                    && !(_edges?.SkippedBuildEdges ?? false),
                Restricted = _filteredEdges || (_edges?.SkippedBuildEdges ?? false),
                HitEnvelope = _edges?.HitEnvelope ?? false,
                SawUnloadedSection = _sawUnloadedSection
            };
        }
    }
}
