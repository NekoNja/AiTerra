using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
    // 合成。判定、扣料都走原版,这里不自己算。配方表和背包主线程每帧都在读写,只能在主线程调
    public static class CraftCoordinator
    {
        // 背包满时 GetItem 收不下,剩下的落在脚边。Crafted 只数真进了背包的,Overflow 数落地的,
        // Stopped 说明为什么停。以前一律报 "crafted:96" 然后下一步查库存是 0,谎报在别处才炸。
        public static int LastCrafted, LastOverflow;
        // 这次合出来的每一件(进了背包的那个对象),带词条的名字用 ItemNames.Full 取(11-26 主播:刷词条要看到「恶魔 永夜刃」)
        public readonly record struct Made(string Name, int Count, int Prefix);
        public static readonly List<Made> LastMade = new();
        // 进了背包的那件对象(不叠的东西 GetItem 就是把这个对象放进格子;能叠的会并进已有那堆,对象本身空了)
        public static readonly List<Item> LastMadeItems = new();
        public static string LastStop = "";

        // 合成数和背包实际数对不上时,要看的是每一轮各发生了什么,不是最后一个总数
        public static bool Trace = false;

        // 只给 Trace 日志用:背包 0~57 里有几个(人没了记 -1)
        static int Count(int id) => Main.LocalPlayer is { } me ? PackScan.Count(me, id) : -1;

        // 全配方表里没禁用、有产物的配方,按表里顺序
        static IEnumerable<Recipe> EnabledRecipes()
        {
            for (int k = 0; k < Recipe.numRecipes; k++)
            {
                Recipe rec = Main.recipe[k];
                if (rec?.createItem != null && !rec.Disabled) yield return rec;
            }
        }

        static IEnumerable<Recipe> RecipesFor(int product) => EnabledRecipes().Where(rec => rec.createItem.type == product);

        // 原版"现在合得出"那张表(Main.availableRecipe 前 numAvailableRecipes 项),按表里顺序
        static IEnumerable<Recipe> CraftableNow()
        {
            int n = Main.numAvailableRecipes;
            for (int k = 0; k < n; k++) yield return Main.recipe[Main.availableRecipe[k]];
        }

        // 配方 rec 的材料里有没有 type(配方组也算:任意铁锭、任意木材……)
        static bool Uses(Recipe rec, int type) =>
            rec.requiredItem.Any(need => need is { IsAir: false } && (need.type == type || rec.AcceptedByItemGroups(type, need.type)));

        // 【先扫身边再查配方】。原版只在背包开着时跑 AdjTiles,背包一直关着,adjTile 就停在上次开背包的地方:
        // 人站在熔炉边,配方表里却没有铁锭(1101 现场 /craft IronBar 报 item_not_found)
        public static void Refresh()
        {
            if (Main.LocalPlayer is not { active: true } me) return;
            me.AdjTiles();
            Recipe.FindRecipes();
        }

        // 【不拿产物换回原料】(11-18 联机第四天 bug:鱼不在熔炉旁 /craft 灰砖,原版可合成表里只有"2 石平台 → 1 灰砖"这张拆回去的配方,
        // 报缺石平台,鱼以为"石平台要灰砖、灰砖又要石平台"是个环,做不出来)。
        // 同一样东西有正向配方(石块@熔炉)时,反向的(材料本身是用它做出来的:石平台←灰砖、铁栅栏←铁锭)不拿来合,也不拿来报缺什么。
        // 只有反向配方的(比如木材只能从木平台拆回来)照常用
        static Recipe Available(int itemId)
        {
            bool skipReverse = HasForwardRecipe(itemId);
            return CraftableNow().FirstOrDefault(r => r.createItem.type == itemId && !(skipReverse && IsReverse(r, itemId)));
        }

        // 这张配方的某样材料是"用 itemId 做出来的"(拿产物换回原料)
        public static bool IsReverse(Recipe r, int itemId)
        {
            foreach (var need in r.requiredItem)
            {
                if (need == null || need.IsAir || need.type == itemId) continue;
                if (MadeFrom(need.type, itemId)) return true;
            }
            return false;
        }

        static readonly Dictionary<(int product, int material), bool> _madeFrom = new();

        // product 有没有一张配方要用 material(含配方组,比如"任意铁锭")
        static bool MadeFrom(int product, int material)
        {
            var key = (product, material);
            if (!_madeFrom.TryGetValue(key, out bool used))
                _madeFrom[key] = used = RecipesFor(product).Any(r => Uses(r, material));
            return used;
        }

        // type 是不是 product 某一张配方的材料(含配方组:任意铁锭、任意木材……)。腾格扔东西时用,材料不扔
        public static bool IsMaterialOf(int product, int type) => type > 0 && RecipesFor(product).Any(r => Uses(r, type));

        // itemId 有没有一张"正向"配方(不是拿它自己的产物拆回来的那种)
        static bool HasForwardRecipe(int itemId) => RecipesFor(itemId).Any(r => !IsReverse(r, itemId));

        // 【刚合成的东西】(11-18 鱼报:炼好的钛金锭回家就被 /home_stash 收进箱子)。合成出来的种类记下时间,
        // RecentWindowTicks 内 Stash/PetBank 的"该存的"不算它。只记本机经 CraftCoordinator 合成的(/craft、盖房、做台子都走这里)
        public const uint RecentWindowTicks = 60 * 120;
        static readonly Dictionary<int, uint> _recent = new();

        public static void NoteCrafted(int type)
        {
            if (type > 0) _recent[type] = Main.GameUpdateCount;
        }

        public static bool RecentlyCrafted(int type) =>
            _recent.TryGetValue(type, out uint t) && Main.GameUpdateCount - t < RecentWindowTicks;

        public static int Craft(int targetItemId, int amount)
        {
            LastCrafted = 0; LastOverflow = 0; LastStop = "";
            LastMade.Clear(); LastMadeItems.Clear();
            // 满包时游戏连配方都不算 available,合成必失败。先扔两格出来,合完由调用方捡回。
            // 11-30 传奇档第 7 条:这件东西的配方材料不扔(以前把刚合好的长袍扔了,钻石长袍一直报缺长袍)
            if (ThrowItems.FreeSlots() < 2) ThrowItems.MakeRoom(2, it => IsMaterialOf(targetItemId, it.type));
            Refresh();
            var p = Main.LocalPlayer;
            if (p == null) { LastStop = "no_player"; return 0; }
            if (Trace) DiagLog.Write($"[craft] 合成前 当前数={Count(targetItemId)} 要合={amount}");

            for (int remaining = amount, round = 1; remaining > 0; round++)
            {
                var recipe = Available(targetItemId);
                if (recipe == null)
                {
                    if (Trace) DiagLog.Write($"[craft] 第{round}轮 找不到配方 当前数={Count(targetItemId)} 还要={remaining}");
                    LastStop = ThrowItems.FreeSlots() == 0 ? "inventory_full" : LastCrafted > 0 ? "no_more_materials" : "no_recipe";
                    break;
                }

                // 同原版 Main.CraftItem。Create 负责扣料:同组材料(铁锭和铅锭互通)、虚空袋、开着的箱子都算,
                // 自己按 type 扣的话这些全扣不到,东西白得。它最后会自己刷新配方表
                var made = recipe.createItem.Clone();
                made.Prefix(-1);
                int stack = made.stack;
                recipe.Create();
                RecipeLoader.OnCraft(made, recipe, new Item());
                string madeFull = ItemNames.Full(made); int madePrefix = made.prefix;   // GetItem 并堆以后这个对象可能空了,先记名字

                int before = Trace ? Count(targetItemId) : 0;
                // 返回的是没收下的部分。原来这部分直接丢了,材料白烧
                var left = p.GetItem(Main.myPlayer, made, GetItemSettings.GetItemInDropItemCheck);
                int refused = left == null || left.IsAir ? 0 : left.stack;
                LastCrafted += stack - refused;
                if (stack - refused > 0) { LastMade.Add(new Made(madeFull, stack - refused, madePrefix)); LastMadeItems.Add(made); }
                remaining -= stack;
                if (Trace)
                    DiagLog.Write($"[craft] 第{round}轮 产出{stack} 拒收{refused} 数量 {before}→{Count(targetItemId)} 还要={remaining}");
                if (refused > 0)
                {
                    p.QuickSpawnItem(p.GetSource_Misc("terrablind_craft"), left, refused);
                    LastOverflow += refused;
                    LastStop = "inventory_full";
                    break;   // 背包已经收不下,再合下去只会继续白烧材料
                }
            }
            if (Trace) DiagLog.Write($"[craft] 合成后 当前数={Count(targetItemId)} 记账crafted={LastCrafted} overflow={LastOverflow} stop={LastStop}");
            if (LastCrafted > 0)
            {
                NoteCrafted(targetItemId);
                // 头顶显示(11-18 主播)。有词条的(武器、饰品)写全名「恶魔 永夜刃」,几件词条不同就每件一行
                // (同名同词条的个数相加,词条不同各占一行)
                string madeName = MadeNames();
                foreach (var m in LastMade) ActionTags.Count("制作", targetItemId, m.Count, m.Name);
                DiagLog.Write($"[craft] 合成 {madeName} x{LastCrafted},{RecentWindowTicks / 3600} 分钟内存箱/存宠物不收它");
            }
            return LastCrafted;
        }

        // 这次合出来的东西:有词条的逐件写全名「恶魔 永夜刃、破损 永夜刃」,没词条的写物品名
        public static string MadeNames()
        {
            if (LastMade.Count == 0) return "";
            if (LastMade.All(m => m.Prefix <= 0)) return LastMade[0].Name;
            return string.Join("、", LastMade.Select(m => m.Name));
        }

        // 木头不分种类。原版乌木、红木、棕榈木各有一套自己的家具配方,只认 ItemID.Wood 的话,
        // 背包里两百块乌木也盖不了房(1103 直播砍的全是乌木)
        public static bool IsWood(int type) =>
            RecipeGroup.recipeGroups.TryGetValue(RecipeGroupID.Wood, out var group) && group.ContainsItem(type);

        // 合 amount 件 kind 认的东西,只挑材料全是木头的配方,哪种木头剩得多先用哪种,不够换下一种。
        // 返回合出来的总数,LastStop 是最后一张配方停下的原因
        public static int CraftFromWood(System.Func<Item, bool> kind, int amount)
        {
            var p = Main.LocalPlayer;
            if (p == null) { LastStop = "no_player"; return 0; }
            int made = 0;
            string stop = "no_recipe";
            var tried = new HashSet<int>();
            while (made < amount)
            {
                Refresh();
                // 现在合得出的、全木头料的配方里,挑第一样材料存量最多的(同量取表里靠前的)
                int best = -1, most = 0;
                foreach (Recipe r in CraftableNow())
                {
                    int product = r.createItem.type;
                    if (tried.Contains(product) || !kind(r.createItem) || !WoodOnly(r)) continue;
                    int stock = Have(p, r, r.requiredItem.First(it => !it.IsAir).type);
                    if (stock > most) (best, most) = (product, stock);
                }
                if (best < 0) break;
                tried.Add(best);
                made += Craft(best, amount - made);
                stop = LastStop;
                if (stop == "inventory_full") break;
            }
            LastCrafted = made;
            LastStop = made >= amount ? "" : stop;
            return made;
        }

        // 用 wood 这种木头合出来的 kind 是哪个物品(乌木 → 乌木椅)。全配方表里找,不要求现在合得出来;
        // 材料只有这种木头(或者认它的木头组)才算。找不到返回 -1
        public static int WoodVariant(int wood, System.Func<Item, bool> kind)
        {
            // 每样材料都得是这种木头(或收它的木头组),而且至少有一样材料
            bool OnlyThisWood(Recipe r) =>
                r.requiredItem.Any(it => !it.IsAir)
                && r.requiredItem.All(it => it.IsAir || it.type == wood || r.AcceptedByItemGroups(wood, it.type));
            Recipe hit = EnabledRecipes().FirstOrDefault(r => !r.createItem.IsAir && kind(r.createItem) && OnlyThisWood(r));
            return hit == null ? -1 : hit.createItem.type;
        }

        // 背包里存量最多的那种木头,没有返回 -1
        public static int MostWood(Player p)
        {
            // 按种类合计;一样多时取背包里先出现的那种
            int pick = -1, most = 0;
            var woods = p.inventory.Take(PackScan.AllSlots).Where(it => it is { IsAir: false } && IsWood(it.type));
            foreach (var kind in woods.GroupBy(it => it.type))
            {
                int total = kind.Sum(it => it.stack);
                if (total > most) (pick, most) = (kind.Key, total);
            }
            return pick;
        }

        static bool WoodOnly(Recipe r) =>
            r.requiredItem.Any(it => !it.IsAir) && r.requiredItem.All(it => it.IsAir || IsWood(it.type));

        // 这件东西现在为什么合不了。同一样东西常有几张配方(铁锭:铁矿、铁栅栏、锻铁栅栏),报缺得最少的那张。
        // 没有配方返回 null
        // 【挑哪张配方来报】(11-18 联机第四天 bug:/craft 灰砖 不在熔炉旁,报的是"2 石平台 → 1 灰砖"缺石平台,鱼以为是个环)。
        // 排序:正向配方优先(不拿产物换回原料,见 IsReverse)→ 缺的材料种数少的优先 → 缺的台子/条件少的优先。
        // 材料都够、只差台子时 LastMissingStations 写台子的中文名(熔炉),CraftAnswer 报 error=missing_station
        public static readonly List<string> LastMissingStations = new();
        public static int LastMissingItemKinds;

        public static readonly List<int> LastMissingStationTiles = new();

        // 【缺台子时告诉最近的台子在哪、还差几格】(11-20 联机第六天 鱼 A3:精金熔炉差两格就判"缺制作站",来回四五趟)。
        // 判定照原版 Player.AdjTiles(11-20 IL 核对):脚中间那列 cx=(X+width/2)/16、脚下那行 fy=(Y+height)/16,
        // 列 cx-4..cx+4、行 fy-3..fy+2 里有台子的【任意一格】就算在旁边;吃了工匠面包两个方向各 +4。我们合成前就调原版 AdjTiles,不比原版严。
        // 这里按同一个框量"差几格":gap = 横向超出 + 纵向超出(0 = 已经在范围里)
        public static string NearestStationsJson(Player p)
        {
            if (p == null || LastMissingStationTiles.Count == 0) return "[]";
            int rx = 4, ry = 3;
            if (p.ateArtisanBread) { rx += 4; ry += 4; }
            int fx = (int)((p.position.X + p.width / 2) / 16f), fy = (int)((p.position.Y + p.height) / 16f);
            var parts = new List<string>();
            foreach (int want in LastMissingStationTiles.Distinct())
            {
                int bx = -1, by = -1, bgap = int.MaxValue, bman = int.MaxValue;
                const int R = 200;
                for (int x = System.Math.Max(0, fx - R); x <= System.Math.Min(Main.maxTilesX - 1, fx + R); x++)
                    for (int y = System.Math.Max(0, fy - R); y <= System.Math.Min(Main.maxTilesY - 1, fy + R); y++)
                    {
                        var t = Main.tile[x, y];
                        if (!t.HasTile || !StationPlace.CountsAs(t.TileType, want)) continue;
                        int gx = System.Math.Max(0, System.Math.Abs(x - fx) - rx);
                        int gy = y < fy - ry ? fy - ry - y : y > fy + ry - 1 ? y - (fy + ry - 1) : 0;
                        int gap = gx + gy, man = System.Math.Abs(x - fx) + System.Math.Abs(y - fy);
                        if (gap < bgap || gap == bgap && man < bman) { bgap = gap; bman = man; bx = x; by = y; }
                    }
                string label = StationLabel(want);
                if (bx < 0)
                {
                    parts.Add($"{{\"station\":{Quoted(label)},\"found\":false,\"note\":{Quoted($"{R} 格内没有{label}(能顶用的也没有),先做一个或去别处")}}}");
                    continue;
                }
                string placed = TileName(Main.tile[bx, by].TileType);
                // 站的位置:台子那列往人这边挪 rx 格以内都行,给一个最省事的:同一行(台子那行 +1 当脚下行)、横向贴到范围边上
                // 11-25 鱼 四 / 克 14:以前给的 stand_x 正好贴在范围边上(离台子 rx 格),人按"脚那列"站过去,判定用的是身子中间那列,
                // 差一列就还在范围外(提示 3182、按 3183 算);也没说站哪一行,砧子放在地面下 6 行时站在地面上永远够不着。
                // 现在找一个真能站的点:横向离台子 rx-1 格以内、竖向留一行余量,脚下是实地、身子 2 宽 3 高是空的,离人最近的那个
                int standX = bx + System.Math.Sign(fx - bx) * System.Math.Min(rx - 1, System.Math.Abs(fx - bx));
                (int x, int feet)? stand = StandSpot(bx, by, rx, ry, fx, fy);
                if (stand is { } ss) standX = ss.x;
                string where = stand is { } s2 ? $"站到 ({s2.x},{s2.feet})(脚那一行)再合" : $"走到 x≈{standX}、脚下那行在第 {by - ry + 2}~{by + ry - 1} 行之间再合";
                string note = bgap == 0
                    ? $"{label}就在范围里({bx},{by}),还报缺多半是联机没同步到/被占了,再发一次试试"
                    : $"最近的{label}在({bx},{by}),离合成范围还差 {bgap} 格(原版:身子中间那列左右各 {rx} 格、脚下那行往上 {ry} 行往下 {ry - 1} 行内有台子任意一格才算)。{where}";
                parts.Add($"{{\"station\":{Quoted(label)},\"found\":true,\"tile\":{Quoted(placed)},\"at\":[{bx},{by}],\"gap\":{bgap},\"dist\":{bman},\"stand_x\":{standX}"
                    + (stand is { } s3 ? $",\"stand\":[{s3.x},{s3.feet}]" : "") + $",\"note\":{Quoted(note)}}}");
            }
            return "[" + string.Join(",", parts) + "]";
        }

        // 台子 (bx,by) 旁边能站、站了就在合成范围里的点。fy 口径同上:脚下那一行(实地那行);返回的 feet = 脚那一行 = 实地上面一行
        public static (int x, int feet)? StandSpot(int bx, int by, int rx, int ry, int fx, int fy)
        {
            (int x, int feet)? best = null;
            int bestD = int.MaxValue;
            for (int x = bx - (rx - 1); x <= bx + (rx - 1); x++)
                for (int g = by - ry + 2; g <= by + ry - 1; g++)   // 台子那行要在 g-ry .. g+ry-1 里,两头各留一行
                {
                    if (!Predicates.InBounds(x, g) || !Predicates.InBounds(x + 1, g - 3)) continue;
                    if (!Predicates.IsGround(x, g) && !Predicates.IsGround(x + 1, g)) continue;
                    bool clear = true;
                    for (int y = g - 3; y <= g - 1 && clear; y++)
                        for (int xx = x; xx <= x + 1; xx++)
                            if (Predicates.IsSolid(xx, y)) { clear = false; break; }
                    if (!clear) continue;
                    int d = System.Math.Abs(x - fx) + System.Math.Abs(g - fy);
                    if (d < bestD) { bestD = d; best = (x, g - 1); }
                }
            return best;
        }

        public static string MissingJson(int itemId)
        {
            LastMissingStations.Clear();
            LastMissingStationTiles.Clear();
            LastMissingItemKinds = 0;
            var p = Main.LocalPlayer;
            if (p == null) return null;
            string best = null;
            (int rev, int items, int other) bestKey = (int.MaxValue, int.MaxValue, int.MaxValue);
            List<string> bestStationNames = null;
            foreach (Recipe r in RecipesFor(itemId))
            {
                var stationTiles = r.requiredTile.Where(t => t >= 0 && !p.adjTile[t]).ToList();
                var stations = stationTiles.Select(TileName).ToList();
                var stationNames = stationTiles.Select(StationLabel).ToList();
                var conditions = r.Conditions.Where(c => !c.IsMet()).Select(c => c.Description.Value).ToList();
                // 【工作站从哪来】(肥鱼 11-13:无尽火枪袋报缺 CrystalBall,不知道是巫师卖的)。NPC 卖的站在后面注一句
                foreach (int t in stationTiles)
                    if (StationSource(t) is { } src) conditions.Add($"{TileName(t)}:{src}");
                var items = new List<string>();
                foreach (var need in r.requiredItem)
                {
                    if (need.IsAir) continue;
                    int have = Have(p, r, need.type);
                    if (have < need.stack) items.Add(ItemJson(need, have));
                }

                bool reverse = IsReverse(r, itemId);
                var key = (reverse ? 1 : 0, items.Count, stations.Count + conditions.Count);
                if (key.CompareTo(bestKey) >= 0) continue;
                bestKey = key;
                bestStationNames = stationNames;
                LastMissingStationTiles.Clear(); LastMissingStationTiles.AddRange(stationTiles);
                LastMissingItemKinds = items.Count;
                string recipeText = string.Join(" + ", r.requiredItem.Where(it => !it.IsAir).Select(it => $"{it.Name}x{it.stack}"))
                    + (r.requiredTile.Any(t => t >= 0) ? " @" + string.Join("+", r.requiredTile.Where(t => t >= 0).Select(StationLabel)) : "")
                    + $" → {r.createItem.Name}x{r.createItem.stack}";
                best = new StringBuilder("{\"stations\":[").Append(string.Join(",", stations.Select(Quoted)))
                    .Append("],\"station_names\":[").Append(string.Join(",", stationNames.Select(Quoted)))
                    .Append("],\"conditions\":[").Append(string.Join(",", conditions.Select(Quoted)))
                    .Append("],\"items\":[").Append(string.Join(",", items))
                    .Append("],\"recipe\":").Append(Quoted(recipeText))
                    .Append(",\"reverse\":").Append(reverse ? "true" : "false").Append('}').ToString();
            }
            if (bestStationNames != null) LastMissingStations.AddRange(bestStationNames);
            return best;
        }

        // 台子的中文名:放出这种格子的物品名(熔炉、秘银砧……),认不出用 TileID 内部名
        static string StationLabel(int tile)
        {
            foreach (int item in Unstick.ItemsThatPlace(tile))
            {
                string n = Lang.GetItemNameValue(item);
                if (!string.IsNullOrEmpty(n)) return n;
            }
            return TileName(tile);
        }

        // 不是自己合成、要从 NPC 买或打怪掉的工作站
        static string StationSource(int tile) => tile switch
        {
            TileID.CrystalBall => "巫师(困难模式后在地下解救)卖,放下后站在旁边合成",
            TileID.Autohammer => "松露人卖",
            TileID.TinkerersWorkbench => "哥布林工匠卖",
            TileID.DyeVat => "染料商卖",
            TileID.LunarCraftingStation => "打败拜月教邪教徒后掉",
            _ => null,
        };

        static int Have(Player p, Recipe r, int type)
        {
            int n = 0;
            void Scan(IEnumerable<Item> items)
            {
                foreach (var it in items)
                    if (it != null && !it.IsAir && (it.type == type || r.AcceptedByItemGroups(it.type, type))) n += it.stack;
            }
            Scan(p.inventory.Take(58));
            if (p.useVoidBag()) Scan(p.bank4.item);
            return n;
        }

        static string ItemJson(Item need, int have)
        {
            string name = ItemID.Search.ContainsId(need.type) ? ItemID.Search.GetName(need.type) : "";
            return $"{{\"name\":{Quoted(need.Name ?? "")},\"internal\":{Quoted(name)},\"need\":{need.stack},\"have\":{have}}}";
        }

        static string TileName(int tile) => TileID.Search.ContainsId(tile) ? TileID.Search.GetName(tile) : tile.ToString();

        static string Quoted(string text) => "\"" + HttpServerSystem.JsonEscPublic(text) + "\"";
    }
}
