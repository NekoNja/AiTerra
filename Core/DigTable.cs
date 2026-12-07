using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
    // /digtable 只置个标记:读方块要在主线程,下一帧 PostUpdateEverything 里再打印
    public class DigTableSystem : ModSystem
    {
        public static volatile bool Pending;

        public override void PostUpdateEverything()
        {
            if (!Pending) return;
            Pending = false;
            DigTable.Dump();
        }
    }

    // 挖一格要多久、挖不挖得动。寻路快照、建场地估时、挖矿都从这里问,口径必须统一
    public static class DigTable
    {
        public const int Unmineable = 100000;

        // ================= 镐力 =================
        // 每挥一下打掉多少"血"(满 100 碎)。结果要和原版 Player.GetPickaxeDamage 逐值一致,
        // 只是写成:基础份额 → 门槛表(镐力不够打 0)→ 软方块加成 → 一下碎的特例。
        // 原版末尾还有一段框架物件(武器架/梳妆台)会改坐标、写 hitTile,寻路只挖实心块用不到,没搬

        // 第一步:镐力按方块折算。顺序就是优先级,先命中的算数
        static int BaseShare(int type, int pick) => type switch
        {
            _ when Main.tileDungeon[type] => pick / 2,
            TileID.Ebonstone or TileID.Hellstone or TileID.Pearlstone or TileID.Crimstone => pick / 2,
            TileID.Tombstones => Main.getGoodWorld ? pick / 4 : pick,
            TileID.Spikes or TileID.WoodenSpikes => pick * 2,
            _ when TileID.Sets.Clouds[type] => pick * 2,
            TileID.LihzahrdBrick => pick / 4,
            TileID.Cobalt or TileID.Palladium => pick / 2,
            TileID.Mythril or TileID.Orichalcum => pick / 3,
            TileID.Adamantite or TileID.Titanium => pick / 4,
            TileID.Chlorophyte => pick / 5,
            _ => pick,
        };

        // 第二步的附加条件。Gate 判"这一条管不管这格",Strike 判"管了以后打不打 0"
        enum Extra : byte { None, BelowSurface, InUnderworld, ArmedTrap, DungeonFlank }

        // 门槛表:从上往下找第一条管得着的,找到就停(原版是一串 else-if,顺序不能乱)。
        // Types 为 null 表示"地牢砖"这一类(按 Main.tileDungeon 认)。
        // 腐化/猩红石原版还多一个 !Main.infectedSeed 条件,tML 的程序集没露这个字段,按普通世界(false)算
        readonly record struct PickGate(int Min, Extra Extra, int[] Types);
        static readonly PickGate[] Gates =
        {
            new(65, Extra.None, new int[] { TileID.Ebonstone, TileID.Crimstone, TileID.Pearlstone }),
            new(50, Extra.None, new int[] { TileID.Meteorite }),
            new(55, Extra.BelowSurface, new int[] { TileID.Demonite, TileID.Crimtane }),
            new(55, Extra.None, new int[] { TileID.Obsidian }),
            new(65, Extra.InUnderworld, new int[] { TileID.Hellforge }),
            new(65, Extra.None, new int[] { TileID.Hellstone }),
            new(210, Extra.None, new int[] { TileID.LihzahrdBrick, TileID.LihzahrdAltar }),
            new(210, Extra.ArmedTrap, new int[] { TileID.Traps }),
            new(100, Extra.DungeonFlank, null),
            new(100, Extra.None, new int[] { TileID.Cobalt, TileID.Palladium }),
            new(110, Extra.None, new int[] { TileID.Mythril, TileID.Orichalcum }),
            new(150, Extra.None, new int[] { TileID.Adamantite, TileID.Titanium }),
        };

        // 叶绿矿不在那串 else-if 里,单独一条:镐力 200 以下永远挖不动
        const int ChlorophyteMin = 200;

        // 软方块(土、沙、泥、雪、泥沙…)每下额外再加一份镐力
        static readonly HashSet<int> SoftBlocks = new()
        {
            TileID.Dirt, TileID.ClayBlock, TileID.Sand, TileID.Ash, TileID.Mud, TileID.Silt,
            TileID.SnowBlock, TileID.Slush, TileID.HardenedSand,
        };

        // 神庙压力板这类陷阱:只有"蜂与无陷阱同开且不是十周年"的世界放行;其余世界 frameY 第 1~4 行的陷阱要镐力 210
        static bool TrapsArmed => !Main.notTheBeesWorld || !Main.noTrapsWorld || Main.tenthAnniversaryWorld;

        // null = 这条不管(接着找下一条);true = 打 0;false = 这条管了但放行
        static bool? Strike(Extra extra, int x, int y, Tile tile)
        {
            switch (extra)
            {
                case Extra.BelowSurface:
                    return y > Main.worldSurface ? true : null;
                case Extra.InUnderworld:
                    return y >= Main.UnderworldLayer ? true : null;
                case Extra.ArmedTrap:
                    if (!TrapsArmed) return null;
                    int row = tile.TileFrameY / 18;
                    return row >= 1 && row <= 4;
                case Extra.DungeonFlank:
                    // 地表以下的地牢砖,世界中间 30% 以外才要熔岩镐
                    if (!(y > Main.worldSurface)) return null;
                    return x < Main.maxTilesX * 0.35 || x > Main.maxTilesX * 0.65;
                default:
                    return true;
            }
        }

        static bool GateCovers(in PickGate g, int type)
            => g.Types == null ? Main.tileDungeon[type] : System.Array.IndexOf(g.Types, type) >= 0;

        static bool TooWeakFor(int x, int y, int pick, Tile tile)
        {
            int type = tile.TileType;
            if (type == TileID.Chlorophyte && pick < ChlorophyteMin) return true;
            if (pick >= 210) return false;   // 表里最高门槛 210,够了就不用逐条看(寻路快照每格都问)
            foreach (var g in Gates)
            {
                if (!GateCovers(g, type) || pick >= g.Min) continue;
                bool? verdict = Strike(g.Extra, x, y, tile);
                if (verdict.HasValue) return verdict.Value;
            }
            return false;
        }

        static int GetPickaxeDamage(int x, int y, int pickPower, Tile tileTarget)
        {
            int type = tileTarget.TileType;
            int hit = (Main.tileNoFail[type] ? 100 : 0) + BaseShare(type, pickPower);
            if (TooWeakFor(x, y, pickPower, tileTarget)) hit = 0;
            if (SoftBlocks.Contains(type)) hit += pickPower;
            if (type == TileID.DesertFossil) hit += 5;
            // 钟乳石、绳子一类、猩红草:一下就碎
            if (type == TileID.Stalactite || type == TileID.CrimsonGrass || Main.tileRope[type]) hit = 100;
            return hit;
        }
        // ================= 镐力 end =================

        // 颠倒世界挖东西伤害翻倍(原版 PickTile 里乘的),所有判定都按翻倍后的算
        static int Hit(int x, int y, int pickPower, Tile tile)
        {
            int dmg = GetPickaxeDamage(x, y, pickPower, tile);
            return Main.getGoodWorld ? dmg * 2 : dmg;
        }

        static bool InWorld(int x, int y) => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;

        // 不管镐多好都不能碰的格:禁挖类型、陷阱世界的巨石/TNT、1.4.5 不可破坏墙后面的格
        static bool OffLimits(int x, int y, int type) => IsForbidden(type) || TrapCell(x, y) || UnbreakableWall.At(x, y);

        // 挥几下:ceil(100 / 伤害),伤害必须 > 0
        static int SwingsFor(int dmg) => 99 / dmg + 1;

        // 历史:蜂巢块、地牢砖都曾整类禁挖。现在都放开了(地牢砖 11-05、蜂巢 11-15 主播定,
        // 渔夫任务的蜂蜜池在蜂巢里面进不去),改成 Trouble 里记后果代价。函数留着,调用方还在问
        public static bool IsForbidden(int type) => false;

        // ---- 陷阱世界(无陷阱种子 / 天顶):巨石、TNT 桶 ----
        // 挖掉巨石或它下面的支撑,巨石就滚下来砸人;TNT 桶被镐挥到就炸(400 伤害)。
        // 这些格、巨石脚下那格、TNT 桶四周 TntRadius 格内一律当挖不动(11-29 天顶适配)
        public const int TntRadius = 4;   // 挥镐的判定框约 4 格;半径 2 时会被 ReflectGuard.TntGuard 拦住挖矿
        public static bool TrapWorld => Main.noTrapsWorld || Main.getGoodWorld;
        public static bool IsBoulder(int type)
            => type == TileID.Boulder || type == TileID.BouncyBoulder || type == TileID.LifeCrystalBoulder || type == TileID.RollingCactus;

        public static bool TrapCell(int x, int y)
        {
            if (!TrapWorld || !InWorld(x, y)) return false;
            if (y > 0 && BoulderAt(x, y - 1)) return true;   // 巨石的支撑格
            int x0 = System.Math.Max(0, x - TntRadius), x1 = System.Math.Min(Main.maxTilesX - 1, x + TntRadius);
            int y0 = System.Math.Max(0, y - TntRadius), y1 = System.Math.Min(Main.maxTilesY - 1, y + TntRadius);
            for (int cx = x0; cx <= x1; cx++)
                for (int cy = y0; cy <= y1; cy++)
                    if (TypeAt(cx, cy) == TileID.TNTBarrel) return true;   // 包括这格自己是 TNT 桶
            return BoulderAt(x, y);
        }

        static int TypeAt(int x, int y)
        {
            var t = Main.tile[x, y];
            return t.HasTile ? t.TileType : -1;
        }

        static bool BoulderAt(int x, int y)
        {
            int ty = TypeAt(x, y);
            return ty >= 0 && IsBoulder(ty);
        }

        // 地牢里通往下层的裂砖,一碰就碎:寻路当空气看
        public static bool IsCracked(int type)
            => type == TileID.CrackedBlueDungeonBrick || type == TileID.CrackedGreenDungeonBrick || type == TileID.CrackedPinkDungeonBrick;

        public static bool IsDungeonBrick(int type)
            => Main.tileDungeon[type] || IsCracked(type)
               || type == TileID.BlueDungeonBrick || type == TileID.GreenDungeonBrick || type == TileID.PinkDungeonBrick;

        // ---- 后果代价:不是挖得慢,是挖开以后麻烦 ----
        // 蜂巢/蜂蜜块:挖开流蜂蜜、出蜜蜂、可能招蜂王,而且蜂蜜块软,只按耗时算规划器会专挑它。
        // 酥脆蜂蜜不算(11-30 主播):挖了没后果,它烫,穿过去比贴着走划算
        const int HiveTrouble = 1000;
        // 地牢砖:旁边常有现成竖井/走廊,别硬挖(11-24 地牢里来回重规划的现场)。
        // 地表以下镐力不到 100 本来就挖不动,那是 GetPickaxeDamage 的事
        const int DungeonTrouble = 600;
        // 头顶压着会掉的块(各种沙、泥沙、雪泥…):挖一格塌一片,人被埋。连着几格就记几份,最多 4 格(11-24)
        const int FallingTrouble = 240;
        const int FallingDepth = 4;
        // 颠倒世界挖灰烬:旁边悬空的灰烬会变成灰烬球砸下来还会连锁。不判死,挨着几块记几份(11-30)
        const int AshTrouble = 40;

        static int Trouble(int type)
        {
            if (type == TileID.Hive || type == TileID.HoneyBlock) return HiveTrouble;
            return IsDungeonBrick(type) && !IsCracked(type) ? DungeonTrouble : 0;
        }

        static int SandAbove(int x, int y)
        {
            int stack = 0;
            if (x >= 0 && x < Main.maxTilesX)
            {
                for (int ay = y - 1; ay >= 0 && stack < FallingDepth; ay--)
                {
                    var t = Main.tile[x, ay];
                    bool loose = t.HasTile && !t.IsActuated && TileID.Sets.Falling[t.TileType];
                    if (!loose) break;
                    stack++;
                }
            }
            return stack * FallingTrouble + AshAround(x, y);
        }

        // 左上、正上、右上、左、右 五格里的灰烬块
        static readonly (int dx, int dy)[] AshProbe = { (-1, -1), (0, -1), (1, -1), (-1, 0), (1, 0) };

        static int AshAround(int x, int y)
        {
            if (!Main.getGoodWorld) return 0;
            int ash = 0;
            foreach (var (dx, dy) in AshProbe)
            {
                int ax = x + dx, ay = y + dy;
                if (!InWorld(ax, ay)) continue;
                var t = Main.tile[ax, ay];
                if (t.HasTile && !t.IsActuated && t.TileType == TileID.Ash) ash++;
            }
            return ash * AshTrouble;
        }

        // ---- 对外的判定 ----

        // 镐力够不够。只看镐力:树压着、箱子挨着这种"暂时不让挖"不算挖不动(砍了树就能挖)。
        // 非实心格、空格一律不算"太弱"
        public static bool PickTooWeak(int x, int y, int pickPower)
        {
            if (pickPower <= 0 || !InWorld(x, y)) return false;
            var tile = Main.tile[x, y];
            return tile.HasTile && Main.tileSolid[tile.TileType] && Hit(x, y, pickPower, tile) <= 0;
        }

        // 寻路和挖矿共用的"能挖":空格算能挖;蓝图保护的格不能挖。
        // 必须和代价场同一套定义:当年漏了 CanKillTile,树根块算成便宜的 160,线穿过去了每个生成器都拒绝,人被钉在树下
        public static bool MineableWith(int x, int y, int pickPower)
            => CanBreak(x, y, pickPower, honorBlueprints: true);

        // 同上但不看蓝图。场地清自己的格子用:自己的蓝图就盖着这片,别人的蓝图调用方另查
        public static bool BreakableBy(int x, int y, int pickPower)
            => CanBreak(x, y, pickPower, honorBlueprints: false);

        static bool CanBreak(int x, int y, int pickPower, bool honorBlueprints)
        {
            if (!InWorld(x, y) || pickPower <= 0) return false;
            var tile = Main.tile[x, y];
            if (!tile.HasTile) return true;
            if (OffLimits(x, y, tile.TileType)) return false;
            if (honorBlueprints && Blueprints.ProtectsFromNav(x, y)) return false;
            return Hit(x, y, pickPower, tile) > 0 && WorldGen.CanKillTile(x, y);
        }

        // 纯挥镐帧数,挖不动给 false。askKill:要不要再问原版 CanKillTile
        static bool TrySwingFrames(int x, int y, Tile tile, Item pick, float pickSpeed, bool askKill, out int frames)
        {
            frames = Unmineable;
            if (OffLimits(x, y, tile.TileType)) return false;
            int dmg = Hit(x, y, pick.pick, tile);
            if (dmg <= 0) return false;
            if (askKill && !WorldGen.CanKillTile(x, y)) return false;
            int swings = SwingsFor(dmg);
            frames = (int)(swings * pick.useTime * pickSpeed);
            return true;
        }

        // 导航快照每格调一次:镐由调用方一次挑好传进来。不问 CanKillTile(树、箱子那种暂时挖不了的不算)。
        // 但不可破坏墙后面的格照样当挖不动(12-02:以前按镐力算成能挖,寻路对着 (2672,1106) 的泥块反复 MineDown)
        public static int FramesWith(Tile tile, int x, int y, Item pick, float pickSpeed)
            => TrySwingFrames(x, y, tile, pick, pickSpeed, askKill: false, out int f)
                ? f + Trouble(tile.TileType) + SandAbove(x, y)
                : Unmineable;

        // 只算挥镐,不加后果代价(12-02 建场地估时用)。CostFrames 是寻路的代价,两者别混
        public static int SwingFrames(int x, int y, Item pick, float pickSpeed)
        {
            if (pick == null || !InWorld(x, y)) return Unmineable;
            return TrySwingFrames(x, y, Main.tile[x, y], pick, pickSpeed, askKill: true, out int f) ? f : Unmineable;
        }

        // 身上(背包前 54 格)镐力最高的镐;镐力一样取靠前的;没有返回 null
        public static Item BestPick(Player p)
        {
            if (p == null) return null;
            Item best = null;
            int limit = System.Math.Min(54, p.inventory.Length);
            for (int i = 0; i < limit; i++)
            {
                Item it = p.inventory[i];
                if (it == null || it.IsAir) continue;
                if (it.pick > (best == null ? 0 : best.pick)) best = it;
            }
            return best;
        }

        // 寻路代价:用身上最好的镐(真挖时 ClearWay.PickSlot 会把它搬上热键栏)的挥镐帧数,再加后果代价
        public static int CostFrames(int x, int y)
        {
            if (!InWorld(x, y)) return Unmineable;
            var p = Main.LocalPlayer;
            Item pick = BestPick(p);
            if (pick == null) return Unmineable;
            var tile = Main.tile[x, y];
            if (!TrySwingFrames(x, y, tile, pick, p.pickSpeed, askKill: true, out int f)) return Unmineable;
            return f + Trouble(tile.TileType) + SandAbove(x, y);
        }

        // /digtable:热键栏第一把镐的参数,再列出周围 29x25 格里每种实心块的寻路代价(每种取第一次见到的坐标,
        // 因为有的门槛跟深度、横坐标有关)
        public static void Dump()
        {
            var p = Main.LocalPlayer;
            if (p == null || !p.active) { DiagLog.Write("[digtable] no player"); return; }

            Item pick = null;
            for (int i = 0; i < 10 && pick == null; i++)
            {
                var it = p.inventory[i];
                if (it != null && !it.IsAir && it.pick > 0) pick = it;
            }
            if (pick == null) { DiagLog.Write("[digtable] no pickaxe in hotbar"); return; }
            DiagLog.Write($"[digtable] pickaxe='{pick.Name}' pickPower={pick.pick} useTime={pick.useTime} pickSpeed={p.pickSpeed:0.##}");

            int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
            var order = new List<ushort>();
            var first = new Dictionary<ushort, (int x, int y)>();
            var count = new Dictionary<ushort, int>();
            for (int y = cy - 12; y <= cy + 12; y++)
                for (int x = cx - 14; x <= cx + 14; x++)
                {
                    if (!InWorld(x, y) || !Predicates.IsSolid(x, y)) continue;
                    ushort type = Main.tile[x, y].TileType;
                    if (first.TryAdd(type, (x, y))) { order.Add(type); count[type] = 0; }
                    count[type]++;
                }

            var sb = new StringBuilder("[digtable] surrounding blocks (type frames count):\n");
            foreach (ushort type in order)
            {
                var (fx, fy) = first[type];
                int frames = CostFrames(fx, fy);
                string shown = frames >= Unmineable ? "UNMINEABLE" : frames.ToString();
                sb.Append("  type=").Append(type).Append(" frames=").Append(shown).Append(" cnt=").Append(count[type]).Append('\n');
            }
            DiagLog.Write(sb.ToString());
        }
    }
}
