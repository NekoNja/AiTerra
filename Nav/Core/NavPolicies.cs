using System;

namespace AiTerra.Nav.Core
{
    // 三张价格表和三档任务边界的实现。数值都是实测前的候选值,最终默认值由 A/B 结果决定。

    // 单位都是 tick。Time 只算真实耗时,其余各项是愿意为省材料、少破坏多花多少时间
    public sealed record PriceTable(
        string Name,
        float Rope,
        float Platform,
        float Solid,
        float PerTileCleared,
        float MineHistoryScale,
        float ActionStart,
        float FallRiskAtCap,
        // 挖一格刺比挖普通砖多出来的代价。默认 0:挖刺和挖普通物块一个价,刺挖掉了路更安全,是正收益
        // (11-05 主播定;之前 600 时宁可绕 100 格也不挖)。不能取负,搜索要求边代价非负
        float HazardCleared = 0f,
        // 每放一块方块/平台、每新放一根绳,在材料钱之外再加的固定代价
        float PerBlockPlaced = 0f,
        float PerRopeLine = 0f,
        // 放进水里/水面上的每一块再加这么多(CostEventKind.WetBlockPlaced)
        float PerWetBlockPlaced = 0f);

    public sealed class PriceTableCost : ICostModel
    {
        // 库存越少越贵:用完时单价是原价的这么多倍
        const float ScarcityFactor = 3f;

        // 【主播 11-10 定】搭一块方块 = 走 10 秒路(600 帧):垫柱子、铺桥、垫脚跳都算,能绕 10 秒以内的路就不搭;
        // 放绳每根加一次(不按格)
        // 12-01 主播:"垂直移动优先用机动饰品+钩爪,不可到达就用绳子,没绳子才垫方块"。绳每根 600→300:一根绳顶几十块柱子,
        // 两者同价时 Refine 分不出先后。方块试过 900,不带绳的地下路线用时完全一样、原理上只会绕更远,主播定"验收看速度",退回 600
        public const float BuildPenaltyTicks = 600f;
        public const float RopePenaltyTicks = 300f;

        public static readonly PriceTable Low = new("low", 2f, 3f, 4f, 0f, 1f / 32f, 0f, 40f);
        public static readonly PriceTable High = new("high", 60f, 180f, 240f, 30f, 0f, 24f, 0f);
        // 清一格相当于多走十几格路:有现成的路就走,只在绕不过去的地方才挖
        // 【水面铺桥/水底垫柱子另加 WetBuildPenaltyTicks】(11-22 主播:"为啥不直接走而是搭方块")。和 MidBuildPenalty 不同,这一项第一轮就算:
        // 只罚放进水里、或者正下方两格内有水的块,干地上必须垫的柱子(cliff30-dirt-only 那种)不受影响,贪心轮不会先把别处搜一遍。
        // 一块 = 5 秒;游 20 格约 300 帧,铺 20 格桥多出 6000 帧,能游就不搭。游不过去(太宽、憋不住气)照样铺
        public const float WetBuildPenaltyTicks = 300f;
        public static readonly PriceTable Mid = new("mid", 20f, 40f, 60f, 100f, 1f / 64f, 12f, 20f, PerWetBlockPlaced: WetBuildPenaltyTicks);
        // Mid 加上搭方块的罚。不直接拿它当主搜索的价格表:贪心轮(权重 64)里每搭一块 f 反而变大,
        // 必须搭的地方(30 格高的崖只能垫柱子)会先把别处全搜一遍,预算用光还没垫完(11-10 回归 cliff30-dirt-only 就这么挂的)。
        // 用法见 RoutePlanner.Refine:先按 Mid 搜出一条路,里面搭了东西再用这张表、以那条路的价钱封顶重搜一遍
        public static readonly PriceTable MidBuildPenalty = Mid with
            { Name = "mid+build", PerBlockPlaced = BuildPenaltyTicks, PerRopeLine = RopePenaltyTicks };

        readonly PriceTable _prices;
        readonly NavMaterials _materials;

        public string Name => _prices.Name;

        public PriceTableCost(PriceTable prices, NavMaterials materials = null)
        {
            _prices = prices ?? throw new ArgumentNullException(nameof(prices));
            _materials = materials ?? new NavMaterials();
        }

        public float Score(ReadOnlySpan<CostEvent> events, in CostContext context)
        {
            float cost = 0f;
            int cleared = context.TilesClearedBefore;
            for (int index = 0; index < events.Length; index++)
            {
                var e = events[index];
                switch (e.Kind)
                {
                    case CostEventKind.Ticks:
                        cost += e.Amount;
                        break;
                    case CostEventKind.ActionStart:
                        cost += _prices.ActionStart * e.Amount;
                        break;
                    case CostEventKind.ItemUse:
                        int spent = SpentBefore(events, index, e.ItemType);
                        for (int i = 0; i < e.Amount; i++)
                            cost += ItemPrice(e.ItemType, spent + i, context);
                        break;
                    case CostEventKind.TileCleared:
                        cost += e.Amount * (1f + cleared * _prices.MineHistoryScale) + _prices.PerTileCleared;
                        cleared++;
                        break;
                    case CostEventKind.FallLanding:
                        float share = e.Amount / (float)NavUnits.MaxUnprotectedFallTiles;
                        cost += _prices.FallRiskAtCap * share * share;
                        break;
                    case CostEventKind.HazardCleared:
                        cost += _prices.HazardCleared * e.Amount;
                        break;
                    case CostEventKind.BlockPlaced:
                        cost += _prices.PerBlockPlaced * e.Amount;
                        break;
                    case CostEventKind.RopeLine:
                        cost += _prices.PerRopeLine * e.Amount;
                        break;
                    case CostEventKind.WetBlockPlaced:
                        cost += _prices.PerWetBlockPlaced * e.Amount;
                        break;
                }
            }
            return cost;
        }

        // 这条边里在此之前用掉的同一种物品。各种物品的库存互不相干
        static int SpentBefore(ReadOnlySpan<CostEvent> events, int index, int item)
        {
            int spent = 0;
            for (int i = 0; i < index; i++)
                if (events[i].Kind == CostEventKind.ItemUse && events[i].ItemType == item)
                    spent += events[i].Amount;
            return spent;
        }

        // 每件物品按消耗时的剩余量定价,一次用十件和分十次用总价相同
        float ItemPrice(int item, int spentInThisEdge, in CostContext context)
        {
            float price = item == _materials.RopeItem ? _prices.Rope
                : item == _materials.PlatformItem ? _prices.Platform
                : _prices.Solid;
            int start = context.StockAtJobStart[item];
            if (start <= 0) return price;
            float left = MathF.Max(0f, context.StockBefore[item] - spentInThisEdge) / start;
            float used = 1f - left;
            return price * (1f + ScarcityFactor * used * used);
        }
    }

    public enum SoftPenalty : byte { Vaway, Phi }

    // 边界绑定任务的原始起终点。放宽只发生在带内穷尽之后,每次放宽到下一个倍数,到上限为止
    public sealed class TaskEnvelopePolicy : IEnvelopePolicy
    {
        const int WidenFactor = 2;
        const int MaxDown = 640;
        const int MaxUp = 384;

        readonly int _down;
        readonly int _up;
        readonly SoftPenalty _soft;
        readonly float _ticksPerRow;
        int _highestRow;
        int _lowestRow;

        public string Name => $"{_down}/{_up}";

        public TaskEnvelopePolicy(int down, int up, SoftPenalty soft = SoftPenalty.Vaway, float ticksPerRow = 12f)
        {
            _down = down;
            _up = up;
            _soft = soft;
            _ticksPerRow = ticksPerRow;
        }

        public NavEnvelope Create(TilePos requestedStart, TilePos requestedGoal)
        {
            _highestRow = Math.Min(requestedStart.Y, requestedGoal.Y);
            _lowestRow = Math.Max(requestedStart.Y, requestedGoal.Y);
            return new NavEnvelope(_highestRow - _up, _lowestRow + _down);
        }

        public float PenaltyTicks(ReadOnlySpan<int> feetRows, in NavEnvelope envelope, int goalY)
        {
            float total = 0f;
            for (int i = 1; i < feetRows.Length; i++)
                total += _soft == SoftPenalty.Vaway
                    ? Away(feetRows[i - 1], feetRows[i], goalY)
                    : Potential(feetRows[i - 1], feetRows[i]);
            return total;
        }

        public bool TryWiden(in NavEnvelope current, SearchStatus status, out NavEnvelope wider)
        {
            wider = current;
            if (status != SearchStatus.Exhausted) return false;

            // 余量按起终点算,每次翻倍,到上限就停,所以放宽一定会结束
            int down = current.Bottom - _lowestRow, up = _highestRow - current.Top;
            int nextDown = Math.Max(down, Math.Min(MaxDown, down * WidenFactor));
            int nextUp = Math.Max(up, Math.Min(MaxUp, up * WidenFactor));
            if (nextDown == down && nextUp == up) return false;
            wider = new NavEnvelope(_highestRow - nextUp, _lowestRow + nextDown);
            return true;
        }

        // 朝目标高度移动不收费,离开目标高度按行收费
        float Away(int from, int to, int goalY)
        {
            int before = Math.Abs(from - goalY), after = Math.Abs(to - goalY);
            return _ticksPerRow * Math.Max(0, Math.Abs(to - from) + after - before) / 2f;
        }

        // 软带是起终点之间的行,硬边界比它宽。超出硬边界的边根本不生成,
        // 所以势能必须按软带算,按硬边界算带内永远是 0
        float Potential(int from, int to)
        {
            float before = SoftExcursion(from), after = SoftExcursion(to);
            return Math.Max(0f, 1.5f * (after * after - before * before));
        }

        int SoftExcursion(int y) => y > _lowestRow ? y - _lowestRow : y < _highestRow ? _highestRow - y : 0;
    }
}
