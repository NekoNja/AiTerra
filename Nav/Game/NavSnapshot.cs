using System;
using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // Main.tile 和 Player 到 Core 的适配。只能在主线程调用;
    // 产出的 GridView 和 NavProfile 是拷贝,之后交给后台线程只读。
    public static class NavSnapshot
    {
        public static bool WaterNearBody(Player player, float offsetX = 0) =>
            WaterNearBox(player.position.X + offsetX, player.position.Y, player.width, player.height);

        // 这个像素框外扩 RequiredGap 格里有没有真的水(小水洼不算),和规划器的离水规矩一样
        public static bool WaterNearBox(double px, double py, int w, int h)
        {
            var rect = TileRect.Covering(new PxBox((float)px, (float)py, w, h));
            int gap = WaterClearance.RequiredGap;
            for (int y = Math.Max(0, rect.MinY - gap); y <= Math.Min(Main.maxTilesY - 1, rect.MaxY + gap); y++)
                for (int x = Math.Max(0, rect.MinX - gap); x <= Math.Min(Main.maxTilesX - 1, rect.MaxX + gap); x++)
                {
                    var tile = Main.tile[x, y];
                    if (tile.LiquidAmount > 0 && tile.LiquidType == LiquidID.Water && !SmallWaterAt(x, y)) return true;
                }
            return false;
        }

        // 这一格水是不是小水洼(连通不超过 SmallWaterCells 格、每列不超过 SmallWaterDepth 行深),规划器同一个规矩
        static bool SmallWaterAt(int x0, int y0)
        {
            var cells = new HashSet<(int, int)> { (x0, y0) };
            var queue = new Queue<(int X, int Y)>();
            queue.Enqueue((x0, y0));
            while (queue.Count > 0)
            {
                var (x, y) = queue.Dequeue();
                foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
                {
                    if (nx < 0 || ny < 0 || nx >= Main.maxTilesX || ny >= Main.maxTilesY || cells.Contains((nx, ny))) continue;
                    var t = Main.tile[nx, ny];
                    if (t.LiquidAmount == 0 || t.LiquidType != LiquidID.Water) continue;
                    cells.Add((nx, ny));
                    if (cells.Count > WaterClearance.SmallWaterCells) return false;
                    queue.Enqueue((nx, ny));
                }
            }
            var depth = new Dictionary<int, int>();
            foreach (var (x, _) in cells) { depth.TryGetValue(x, out int d); depth[x] = d + 1; }
            foreach (var d in depth.Values) if (d > WaterClearance.SmallWaterDepth) return false;
            return true;
        }
        // 执行前复核一条边时要拍的范围。跳跃最远 12 列加 4 格助跑,身体和轨迹上下留够,
        // 读到范围外是 Unknown,复核失败,不会误判成通过
        const int EdgeMarginX = 20;
        const int EdgeMarginY = 14;

        // 拍快照时身上最好的镐和斧。每格现找太慢,一次快照找一次
        static Item _pick, _axe;
        static float _pickSpeed = 1f;

        // 拍快照时人岩浆免疫还够,岩浆格给 Wade(当水走)而不是 Lava(当墙)。一次快照定一次
        static bool _wade;
        public static bool WadeLava => _wade;

        // 拍快照时有没有水上漂(waterWalk 连岩浆也托、waterWalk2 只托水和蜂蜜),一次快照定一次
        static bool _waterWalk, _waterWalkLava;

        // 实心、没被制动器关掉的整格(液体存在里面也碰不着人)
        static bool SolidFull(Tile t) => t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];

        // 【NPC 住房和自己床房附近盖的东西不挖】(主播 11-10:"鱼偶尔会破坏房屋")。
        // 寻路两种时候会拆"盖的"格:目标关在外壳基本是盖的小屋里(SealedPocket,本来给地下木屋的金箱)、
        // 或者不拆就没路(RoutePlanner DigBuilt 那一轮)。NPC 的房子长得和地下木屋一样,也会被拆。
        // 每次拍快照记一下 NPC 的家和重生点床,这些格附近(左右 12 列、上 12 行、下 2 行)的"盖的"格一律当挖不动
        static (int x, int y)[] _homes = System.Array.Empty<(int, int)>();
        const int HomeHalfW = 12, HomeUp = 12, HomeDown = 2;
        static void RefreshHomes()
        {
            var list = new System.Collections.Generic.List<(int, int)>();
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                var n = Main.npc[i];
                if (n != null && n.active && n.townNPC && !n.homeless && n.homeTileX > 0 && n.homeTileY > 0) list.Add((n.homeTileX, n.homeTileY));
            }
            var p = Main.LocalPlayer;
            if (p != null && p.SpawnX > 0 && p.SpawnY > 0) list.Add((p.SpawnX, p.SpawnY));
            _homes = list.ToArray();
        }
        static bool NearHome(int x, int y)
        {
            foreach (var (hx, hy) in _homes)
                if (Math.Abs(x - hx) <= HomeHalfW && y >= hy - HomeUp && y <= hy + HomeDown) return true;
            return false;
        }

        // 【这一趟寻路的禁挖区】(11-19 地下狩猎,见 DigGuard)。只有地下狩猎发的寻路带着它(NavRunner.ActiveGuard),
        // 别的寻路这里是 null,快照和以前一模一样。每次拍快照取一次,执行前复核单格(LiveWorld)也用这一份
        static DigGuard _guard;

        public static GridView Capture(int minX, int minY, int maxX, int maxY)
        {
            FindTools(Main.LocalPlayer);
            RefreshHomes();
            _wade = Main.LocalPlayer != null && LavaWade.AllowForPlan(Main.LocalPlayer);
            _waterWalk = Main.LocalPlayer != null && (Main.LocalPlayer.waterWalk || Main.LocalPlayer.waterWalk2);
            _waterWalkLava = Main.LocalPlayer != null && Main.LocalPlayer.waterWalk;
            _guard = NavRunner.ActiveGuard;
            _guard?.Prepare(minX, minY, maxX, maxY);
            minX = Math.Max(0, minX);
            minY = Math.Max(0, minY);
            maxX = Math.Min(Main.maxTilesX - 1, maxX);
            maxY = Math.Min(Main.maxTilesY - 1, maxY);

            int width = maxX - minX + 1, height = maxY - minY + 1;
            var cells = new NavCell[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    cells[y * width + x] = CellAt(minX + x, minY + y);
            return new GridView(minX, minY, width, height, cells);
        }

        // 执行前复核这条边用的窗口。要盖住这条边真正扫过的地方:翅膀飞行边能升到起终点上面 50 来行、横着 30 来列,
        // 钩爪边的钩点在 27 格外。以前只按起终点各留 20 列、14 行,窗口外按未知算,飞得高的边复核一律"前置不成立",
        // 同一条边反复失败(11-07 测试存档 (4721,338) 卡住)
        public static GridView Around(NavEdge edge)
        {
            var from = edge.From.Tile;
            var to = edge.To.Tile;
            int minX = Math.Min(from.X, to.X) - EdgeMarginX, maxX = Math.Max(from.X, to.X) + EdgeMarginX;
            int minY = Math.Min(Math.Min(from.Y, to.Y), edge.MinY - GridOverlay.DefaultBodyRows) - EdgeMarginY;
            int maxY = Math.Max(Math.Max(from.Y, to.Y), edge.MaxY) + EdgeMarginY;
            if (edge.Jump is { } jump)
                foreach (var o in jump.Swept)
                {
                    minX = Math.Min(minX, edge.JumpCol + o.X - 2); maxX = Math.Max(maxX, edge.JumpCol + o.X + 2);
                    minY = Math.Min(minY, from.Y + o.Y - 2); maxY = Math.Max(maxY, from.Y + o.Y + 2);
                }
            if (edge.Grapple is { } g)
            {
                int ax = (int)(g.AimX / NavUnits.TilePx), ay = (int)(g.AimY / NavUnits.TilePx);
                minX = Math.Min(minX, Math.Min(g.Hook.X, ax) - 3); maxX = Math.Max(maxX, Math.Max(g.Hook.X, ax) + 3);
                minY = Math.Min(minY, Math.Min(g.Hook.Y, ay) - 3); maxY = Math.Max(maxY, Math.Max(g.Hook.Y, ay) + 3);
                if (g.Lead is { } lead)
                {
                    int lx = (int)(lead.AimX / NavUnits.TilePx), ly = (int)(lead.AimY / NavUnits.TilePx);
                    minX = Math.Min(minX, Math.Min(lead.Hook.X, lx) - 3); maxX = Math.Max(maxX, Math.Max(lead.Hook.X, lx) + 3);
                    minY = Math.Min(minY, Math.Min(lead.Hook.Y, ly) - 3); maxY = Math.Max(maxY, Math.Max(lead.Hook.Y, ly) + 3);
                }
            }
            minX = Math.Max(0, minX); minY = Math.Max(0, minY);
            maxX = Math.Min(Main.maxTilesX - 1, maxX); maxY = Math.Min(Main.maxTilesY - 1, maxY);
            return Capture(minX, minY, maxX, maxY);
        }

        // 颠倒世界(和原版 forcedGravity 同一段)头顶即死:人头顶要低于 (640+16-42)/16 ≈ 38.4 行。留 3 行余量:比这行高的格当墙
        public static int RemixCeilingRow => Main.remixWorld ? 41 : 0;

        public static NavCell CellAt(int x, int y)
        {
            // 世界外面是边界墙,不是未知。地狱离世界底边只有几十行(1105 人在 2330,底边 2400),往下扫一列岩浆
            // 就扫出世界,规划报 map_incomplete,扩大快照也没用(窗口越大越扫得出去),狱石一坨都够不着
            if (!Predicates.InBounds(x, y)) return new NavCell(NavCellFlags.Solid | NavCellFlags.Unbreakable | NavCellFlags.Occupied, 0);
            // 【颠倒世界顶上是即死线】(11-29,Player.cs:22832):remix 下人物 position.Y < 640+16-height 像素(约 38 行)直接 KillMe。
            // 顶上这几行当边界墙,寻路飞不上去
            if (y < RemixCeilingRow) return new NavCell(NavCellFlags.Solid | NavCellFlags.Unbreakable | NavCellFlags.Occupied, 0);
            if (!Loaded(x, y)) return NavCell.Unknown;
            // 神庙模式的围栏(11-20 主播:"当前寻路为啥走到神庙外了"):神庙外面的格当挖不动的实心,见 TempleMode.FenceBlocks
            if (TempleMode.FenceBlocks(x, y)) return new NavCell(NavCellFlags.Solid | NavCellFlags.Unbreakable | NavCellFlags.Occupied, 0);

            var tile = Main.tile[x, y];
            var flags = NavCellFlags.None;
            if (tile.WallType != 0) flags |= NavCellFlags.Wall;
            // 【实心块里藏着的微光不算危险】(11-26 鱼 23:40 在微光湖边 96 次 bad_start)。原版把方块放进液体里液体不消失(记忆 liquid-stored-in-blocks),
            // 湖岸、湖面上垫的平台下面那块实心块里存着微光,以前整格算 Hazard,站上去就"脚下危险"。实心块里的水照旧记 Water(挖开会放水)
            if (tile.LiquidAmount > 0 && !(tile.LiquidType == LiquidID.Shimmer && SolidFull(tile))) flags |= LiquidFlag(tile.LiquidType);
            // 【水上漂:液面当平台顶】(11-25 克/鱼:药水袋里水上漂是无尽 buff,人站在水面/岩浆面上,寻路报 bad_start「脚下空(x,y+1)无[Water]」)。
            // 原版 Collision.WaterCollision:有液体、上面一格没液体的格,液面就是一层只从上面托人的"平台"(按下键穿下去);
            // waterWalk 连岩浆也托,waterWalk2 不托岩浆。岩浆面还要能趟(免疫够,_wade)才给站;微光面一律不当地面(掉进去会穿方块往下沉)
            if (_waterWalk && tile.LiquidAmount > 0 && !SolidFull(tile) && tile.LiquidType != LiquidID.Shimmer
                && (tile.LiquidType != LiquidID.Lava || _waterWalkLava && _wade)
                && Predicates.InBounds(x, y - 1) && Main.tile[x, y - 1].LiquidAmount == 0)
                flags |= NavCellFlags.PlatTop;
            // 【蜂蜜另记一位】(11-19 #20):液体还是按水走(见 LiquidFlag),多一个 Sticky 让规划器知道这是蜂蜜(不算小水洼、物理按蜂蜜)
            if (tile.LiquidAmount > 0 && tile.LiquidType == LiquidID.Honey) flags |= NavCellFlags.Sticky;
            // 【微光液面正上面那一格也算危险】(11-16 联机测试:两次走到微光湖面上的平台,一碰就开始穿方块往下沉 120 行)。
            // 空格、平台这类不实心的格,下面一格是微光:身子不进、不当落脚处。实心块(湖岸)照常能站
            // 11-26 鱼 23:40:下面那格是实心块(里面藏着微光)不算;这一格本身是平台/工作台这类能站的顶、自己没泡着微光,也不算
            // (鱼在湖面平台上垫了工匠作坊站着拆合,工作台被当 Hazard)。人站在顶上脚底正好是这格上沿,碰不着下面的液面
            if (Predicates.InBounds(x, y + 1) && Main.tile[x, y + 1].LiquidAmount > 0 && Main.tile[x, y + 1].LiquidType == LiquidID.Shimmer
                && !SolidFull(Main.tile[x, y + 1])
                && !(tile.HasTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType])
                && !(tile.HasTile && (Main.tileSolidTop[tile.TileType] || TileID.Sets.Platforms[tile.TileType]) && tile.LiquidAmount == 0))
                flags |= NavCellFlags.Hazard;
            // 神庙模式:压力板左右相邻的空格也算危险(跳落有一格误差,擦到板子就放陷阱;主播 11-20 定的三条之二)
            if (!tile.HasTile && TempleMode.PlateBuffer(x, y)) flags |= NavCellFlags.Hazard;
            if (!tile.HasTile) return new NavCell(flags, 0, tile.LiquidAmount);

            int type = tile.TileType;
            // 【不可破坏墙】(12-02 bug 8,Infra/UnbreakableWall.cs):1.4.5 双地牢封锁墙前面的方块原版挖不动、炸不掉、割不掉,
            // 不管什么镐都一样。这里一律标 Unbreakable(挖掘帧数 0),规划时就当实心挖不动,不再出穿墙的 MineDown/MineForward;
            // 裂砖也不塌(原版 CanKillTile 先挡住),按挖不动的实心算
            bool unbreakableWall = UnbreakableWall.At(x, y);
            if (unbreakableWall && DigTable.IsCracked(type))
                return new NavCell(flags | NavCellFlags.Occupied | NavCellFlags.Solid | NavCellFlags.Unbreakable, 0, tile.LiquidAmount, ShapeOf(tile));
            // 【裂砖】地牢楼梯尽头通往下层的暗门。1104 实测:能站,站着不塌(20 秒);走上去/带速度踩上去才塌;
            // 从侧面走进去不塌(人被挡住);一镐就碎,而且连锁塌一片。按挖不动的实心算是死路(走廊和 nav2 都 no_route),
            // 按空气算人要么站在砖上落点差 7 行报 bad_start、要么横着走被挡住 stuck。所以按"实心、一镐就开"算
            // (Solid+Cut,一次挥镐的工时):规划器安排 Mine/MineDown 边,执行层挥一镐整片塌掉,人掉下去,
            // 多塌的部分靠重规划接上。Cracked 位留给 FallExec:真落在它上面时晃几帧也能让它塌
            if (DigTable.IsCracked(type))
                return new NavCell(flags | NavCellFlags.Occupied | NavCellFlags.Solid | NavCellFlags.Cut | NavCellFlags.Cracked,
                    NavCell.ClampMineTicks(_pick == null ? 0 : (int)(_pick.useTime * _pickSpeed)), tile.LiquidAmount, ShapeOf(tile));
            flags |= NavCellFlags.Occupied;

            // 虚化方块只留 Occupied。solidTop 的家具(桌子、工作台)只有最上一行能踩,平台的 tileSolid 也是 true
            if (!tile.IsActuated)
            {
                if (Main.tileSolidTop[type])
                {
                    if (Main.tileSolid[type] || tile.TileFrameY == 0) flags |= NavCellFlags.PlatTop;
                }
                else if (Main.tileSolid[type]) flags |= NavCellFlags.Solid;
            }

            if (Main.tileRope[type]) flags |= NavCellFlags.Rope;
            if (Main.tileCut[type]) flags |= NavCellFlags.Cut;
            if (Main.tileAxe[type]) flags |= NavCellFlags.Axe;
            // 门能穿过去:走路时 NavRunner 让原版自动开门。Door 这一位留着,挖和放都绕开它
            // 锁着的丛林蜥蜴门(关着的门第 11 种,frameY 594~647)推不开,当挖不动的墙(11-20 神庙模式测试:新档没用神庙钥匙,寻路规划直接穿门,卡在门口)
            if (type == TileID.ClosedDoor && tile.TileFrameY / 54 == 11) return new NavCell(flags | NavCellFlags.Solid | NavCellFlags.Unbreakable, 0, tile.LiquidAmount, ShapeOf(tile));
            if (type == TileID.ClosedDoor || TileID.Sets.OpenDoorID[type] != -1) flags = (flags | NavCellFlags.Door) & ~NavCellFlags.Solid;
            if (IsHazard(type)) flags |= NavCellFlags.Hazard;
            if (IsSpike(type)) flags |= NavCellFlags.Spike;
            if (type == TileID.Cobweb) flags |= NavCellFlags.Web;
            if (IsThorn(type)) flags |= NavCellFlags.Thorn | NavCellFlags.Cut;
            // 酥脆蜂蜜(230)原版只在 FTW 才烫(Collision.CanTileHurt,Collision.cs:3713),别的世界不算
            if (TileID.Sets.TouchDamageHot[type] && (type != TileID.CrispyHoneyBlock || Main.getGoodWorld)) flags |= NavCellFlags.Hot;
            if (TileID.Sets.Falling[type]) flags |= NavCellFlags.Falling;
            // 蜂蜜块(229):站上去原版 sticky(Player.FloorVisuals 只认 229),跑不动、跳不起来。11-19 测试存档蜂巢蜂蜜池底就是一层蜂蜜块
            if (type == TileID.HoneyBlock) flags |= NavCellFlags.Sticky;
            if (type == TileID.BreakableIce) flags |= NavCellFlags.ThinIce;
            if (TileID.Sets.IceSkateSlippery[type]) flags |= NavCellFlags.Slippery;
            if (type == 197) flags |= NavCellFlags.Slippery | NavCellFlags.Slippery2;
            if (IsBuilt(x, y, type)) flags |= NavCellFlags.Built;
            if (Main.tileFrameImportant[type] && !TileID.Sets.Platforms[type]
                && (flags & (NavCellFlags.Rope | NavCellFlags.Cut | NavCellFlags.Axe)) == 0)
                flags |= NavCellFlags.Furniture;

            // 地下狩猎的禁挖区:实心格(和特殊方块)挖不动,人照样能从旁边走、飞、钩过去(只给狩猎那一趟,见 DigGuard)
            bool guarded = _guard != null && (flags & (NavCellFlags.Solid | NavCellFlags.Furniture | NavCellFlags.Cracked)) != 0 && _guard.Mark(x, y);
            // 12-02 克 K9:这一趟挖格边失败过、标成挖不动的格(BadDigCells)
            int frames = guarded || unbreakableWall || Blueprints.ProtectsFromNav(x, y) || ((flags & NavCellFlags.Built) != 0 && NearHome(x, y)) || BadDigCells.Contains(x, y)
                ? DigTable.Unmineable : MineFrames(tile, x, y, flags);
            if (frames >= DigTable.Unmineable) return new NavCell(flags | NavCellFlags.Unbreakable, 0, tile.LiquidAmount, ShapeOf(tile));
            return new NavCell(flags, NavCell.ClampMineTicks(frames), tile.LiquidAmount, ShapeOf(tile));
        }

        // 【1.4.4待核实】树按斧子每下 1.2 倍斧力、满 100 算,草按挥一下算
        static int MineFrames(Tile tile, int x, int y, NavCellFlags flags)
        {
            if ((flags & NavCellFlags.Axe) != 0)
                return _axe == null ? 0 : (int)(MathF.Ceiling(100f / (_axe.axe * AxeDamage)) * _axe.useTime * _pickSpeed);
            if (_pick == null) return 0;
            if ((flags & NavCellFlags.Cut) != 0) return (int)(_pick.useTime * _pickSpeed);
            if ((flags & NavCellFlags.Solid) == 0) return 0;
            return Pinned(x, y) ? DigTable.Unmineable : DigTable.FramesWith(tile, x, y, _pick, _pickSpeed);
        }

        const float AxeDamage = 1.2f;

        // 上面压着树或箱子的格挖不动。原版判定每格都调太慢,头顶是空的或实心块时结果一定是能挖
        static bool Pinned(int x, int y)
        {
            if (y < 1) return false;
            var above = Main.tile[x, y - 1];
            return above.HasTile && !Main.tileSolid[above.TileType] && !WorldGen.CanKillTile(x, y);
        }

        static void FindTools(Player player)
        {
            _pick = _axe = null;
            if (player == null) return;
            _pickSpeed = player.pickSpeed;
            foreach (var item in player.inventory)
            {
                if (item == null || item.IsAir) continue;
                if (item.pick > (_pick?.pick ?? 0)) _pick = item;
                if (item.axe > (_axe?.axe ?? 0)) _axe = item;
            }
        }

        // 平地上连跳时说清楚为什么不走:同一行里第一个走不过去的格是什么方块、哪一位挡的。
        // 1103 出门往东 (3226,316)->(3306,312) 每次连跳 10 下,离线地图复现不出来,得看真格子
        public static string WhyNoWalk(GridView view, TilePos from, TilePos to, int cols, int rows)
        {
            var w = new GridOverlay(view);
            int dir = Math.Sign(to.X - from.X), y = from.Y;
            if (dir == 0) return null;
            for (int x = from.X + dir; x != to.X; x += dir)
            {
                for (int c = x; c < x + cols; c++)
                    for (int r = y - rows + 1; r <= y; r++)
                        if (w[c, r].Has(GridOverlay.BodyBlocking | GridOverlay.BodyUnsafe | NavCellFlags.Honey))
                            return Describe(w, "身体", c, r);
                bool supported = false;
                for (int c = x; c < x + cols; c++)
                {
                    if (w[c, y + 1].Has(GridOverlay.BodyUnsafe | NavCellFlags.Unknown)) return Describe(w, "脚下", c, y + 1);
                    supported |= w[c, y + 1].IsSupport;
                }
                if (!supported) return Describe(w, "脚下空", x, y + 1);
            }
            return "这一行一路走得通,是代价选了跳";
        }

        static string Describe(in GridOverlay w, string part, int x, int y)
        {
            var tile = Main.tile[x, y];
            string type = !tile.HasTile ? "无" : TileID.Search.ContainsId(tile.TileType) ? TileID.Search.GetName(tile.TileType) : tile.TileType.ToString();
            return $"{part}({x},{y}) {w[x, y].Flags} tile={type} 液体={tile.LiquidAmount}";
        }

        // 联机时没同步到的区块读出来是空气,要当未知
        static bool Loaded(int x, int y) =>
            Main.netMode != NetmodeID.MultiplayerClient
            || Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y));

        // 【1.4.4待核实】微光先归危险,和 NavCellFlags.Hazard 的约定一致
        static NavCellFlags LiquidFlag(int liquid) => liquid switch
        {
            LiquidID.Lava => _wade ? NavCellFlags.Wade : NavCellFlags.Lava,
            // 蜂蜜按水算(11-15 蜂后场地:丛林里挖开一格,旁边的蜂蜜流过来把人泡住,核心把 Honey 格当禁区,
            // 人四周全是禁格,规划展开 1 个就 Exhausted,去中线底部 5 趟全 no_route)。原版蜂蜜不伤人,只比水慢、更粘;
            // 按水算就走水那一套:平时离 2 格不进,泡进去了按出水规则往外走,深了能游。执行层是闭环的,慢一点也到得了
            LiquidID.Honey => NavCellFlags.Water,
            LiquidID.Shimmer => NavCellFlags.Hazard,
            _ => NavCellFlags.Water
        };

        // 玩家盖的东西:平台、木头和砖,或者贴着玩家铺的墙的方块。天然的墙 wallHouse 都是 false,
        // 所以房子的土石外壳也认得出来。地下小木屋也算在内,绕开它不亏。
        // 蜘蛛网不算:地下木屋里常结网,贴着屋墙就成了"盖的",平时不让清,网后面的箱子够不着(11-07 测试存档 (3227,1164))
        static bool IsBuilt(int x, int y, int type) => type != TileID.Cobweb && (
            TileID.Sets.Platforms[type] || IsBuildingBlock(type) && (!IsBrick(type) || NearHome(x, y))
            || HouseWall(x, y) || HouseWall(x - 1, y) || HouseWall(x + 1, y) || HouseWall(x, y - 1) || HouseWall(x, y + 1));

        // 【砖光凭方块种类不算"盖的"】(12-05 bug 2:12-04 克从大战斗平台2 (1001,478) 去 (1081,777),走廊航点 (992,574),
        // 每轮 12 秒超时只挪 1~4 行,人在 470~478 行来回)。平台下面 518 行往下是 1.4.5 新地牢的灰砖带(世界生成,带抖动花纹,
        // 地牢里的房间墙是非房屋墙),灰砖在 IsBuildingBlock 里,整片两万多格都标成"盖的",前几轮不挖它,规划器在砖带里的
        // 空洞泛洪到超时,轮不到"允许拆盖的"那一轮。离线回放 ClientB 1204_205012 的 5 个现场:去掉这片的 Built 后
        // 4 个从 12 秒超时变成 0.3~2.7 秒 Complete 到目标,剩 1 个本来就是 Exhausted(起点卡死)。
        // 现在砖只在家附近(NearHome)或贴着房屋墙(下面 HouseWall,玩家的房子都有)时算盖的;木头照旧(地下小木屋要绕开)。
        // 登记过的场地/平台另有 Blueprints.ProtectsFromNav 保护,不靠这个
        static bool IsBrick(int type) => type is TileID.GrayBrick or TileID.RedBrick or TileID.StoneSlab;

        // 【世界生成的沙岩砖通道不算"盖的"】(11-19 联机第五天 二·补5 B / 第一节 #14):神圣沙漠地下 (2100~2350, 650~850)
        // 那几条 7 格宽的斜通道是世界生成的沙岩砖结构,方块是沙岩砖(151)、背后的墙是沙岩砖墙(34),原版 wallHouse[34] 是 true,
        // 于是整条通道的砖壁都被当成"玩家盖的"、不拆盖的那几轮挖不动;15~30 格的近目标被砖壁隔开,规划器在通道里绕到 12 秒超时
        // (克 30 个超时现场里 12 个在这里)。离线回放这 12 个现场:砖壁当能挖时全部 2~3 秒算完(原来 12 秒超时或绕 160 多条边)。
        // 玩家很少用沙岩砖墙盖房;家附近(NearHome)照旧算盖的,蓝图里的另有 Blueprints 保护
        static bool HouseWall(int x, int y)
        {
            if (!Predicates.InBounds(x, y)) return false;
            int wall = Main.tile[x, y].WallType;
            if (!Main.wallHouse[wall]) return false;
            return wall != WallID.SandstoneBrick || NearHome(x, y);
        }

        static bool IsBuildingBlock(int type) =>
            type is TileID.WoodBlock or TileID.Ebonwood or TileID.Pearlwood or TileID.RichMahogany or TileID.Shadewood
                or TileID.BorealWood or TileID.PalmWood or TileID.SpookyWood or TileID.DynastyWood
                or TileID.GrayBrick or TileID.RedBrick or TileID.StoneSlab;

        // 蜘蛛网不伤人,但要 20~100 tick 才挣得开,模型没算这个,身子先绕开(Hazard);挖的那几轮能一镐清掉(Web,见 TileRules.CanClear)
        // 尖刺:危险但能挖。NavRunner 起步挖身下的刺、SurvivalReflex 挖碰着的刺都用这一份
        public static bool IsSpike(int type) => type is TileID.Spikes or TileID.WoodenSpikes;

        // 腐化/猩红/丛林荆棘不算 Hazard,另给 Thorn 一位(见 NavCellFlags.Thorn)。世纪之花的刺还是 Hazard
        static bool IsHazard(int type) =>
            type is TileID.Spikes or TileID.WoodenSpikes or TileID.PlanteraThorns or TileID.LandMine or TileID.Cobweb
                // TNT 桶(11-29,无陷阱种子/天顶才生成):tileCut,挥镐挥刀碰到就 400 伤害爆炸,身子别穿过去
                or TileID.TNTBarrel
            || TileID.Sets.PressurePlate[type] != -1;

        public static bool IsThorn(int type) => type is TileID.CorruptThorns or TileID.CrimsonThorns or TileID.JungleThorns;

        static TileShape ShapeOf(Tile tile) =>
            tile.IsHalfBlock ? TileShape.HalfBlock : (TileShape)(int)tile.Slope;

        // 原版高空重力按高度打折(Player.Update),地面的数在空岛上差好几行落点。
        // 取整到 0.05:跳跃表按重力缓存,一行一个数就每次都重算
        static float SkyGravity(Player player)
        {
            float world = Main.maxTilesX / 4200f;
            // 颠倒世界(remix,天顶也算)原版改了公式(Player.cs:23579):除数 worldSurface/1、下限 0.1 —— 地表线往下 80 多行以内都是低重力
            // (11-29 天顶档实测:中号 worldSurface 413,要到 497 行以下才是 1)。以前一律按原版普通世界 /6、下限 0.25 算,上半区跳跃表全错
            double div = Main.remixWorld ? Main.worldSurface : Main.worldSurface / 6.0;
            double scale = (player.position.Y / 16f - (60f + 10f * world * world)) / div;
            return MathF.Round(Math.Clamp((float)scale, Main.remixWorld ? 0.1f : 0.25f, 1f) * 20f) / 20f;
        }

        // /nav_caps 的开关:规划时用不用翅膀、钩爪。关了就当没装(装备不动)
        public static bool UseWings = true, UseHook = true;
        // 要搭/挖着往上时骑史莱姆鞍(11-14,见 NavRunner.TrySlimeMount)
        public static bool UseSlime = true;

        // 坐骑栏(miscEquips[3])是史莱姆鞍
        public static bool HasSlimeSaddle(Player player) =>
            player.miscEquips[3] is { IsAir: false } it && it.type == ItemID.SlimySaddle;

        // 【骑着史莱姆的人物参数】原版骑坐骑时跑速/冲刺/加速换成坐骑的(Player.Update,mount.Active 分支);
        // 起跳按实测每帧 7.85px 连 13 帧(DodgePlanner 11-10 实测,原版数据 8.25/12 过修正后);
        // 骑着不能用翅膀、二段跳、飞毯,也不抓绳、不甩钩爪(甩了会自动下来);身子高度原版已经算进 player.height
        static NavProfile SlimeMounted(Player player, NavProfile p)
        {
            var md = Mount.mounts[MountID.Slime];
            // 11-14 Test2 /debug_mount 逐帧实测:骑鞍时竖直方向每帧位移 = 2×velocity.Y(vy -7.85 走 15.7px,下落 vy 2.55 走 5.1px),
            // 横向照常 1 倍。按住跳 13 帧,一跳上升约 350px(22 格)。模型直接用位移:起跳 15.7、重力 ×2、最大落速 ×2
            return p with
            {
                OnSlime = true,
                JumpSpeed = 15.7f, JumpHeightTicks = 13,
                Gravity = p.Gravity * 2f, MaxFallSpeed = p.MaxFallSpeed * 2f,
                MaxRunSpeed = md.runSpeed, SprintSpeed = md.dashSpeed, RunAcceleration = md.acceleration,
                WingTimeMax = 0, WingAscent = 0f, WingRunSpeed = 0f, WingAccelMult = 0f, HoverRunSpeed = 0f, HoverAccelMult = 0f,
                ExtraJumps = false, ExtraJumpTicks = 0, HasCarpet = false, DashSpeed = 0f,
                HookRangePx = 0f,
                NoFallDmg = p.NoFallDmg || md.fallDamage <= 0f,
            };
        }
        // 【下水模式 / 岩浆模式】(11-08 主播:"下水模式,我希望能让所有导航都不避水,还有岩浆模式,都不避开岩浆")。
        // /nav_caps {"water":false} 关下水模式(11-22 起默认开)/ {"lava":true} 开岩浆模式(默认关),重启回到默认。
        // 水:所有导航按 ignoreWater 走,目标在水里不改去岸上;憋气照旧由氧气保护管(戴海神/月亮贝壳在水里不掉气)。
        // 岩浆:岩浆格一律当 Wade(能趟),飞行时的岩浆护栏不拦。生存反射照旧(没免疫泡在岩浆里还是会被往外拽、自动续黑曜石皮)
        // 11-22 主播改:默认开("路线上的水只要不涉及水里挖掘,大部分情况不会淹死,就可以无视")。之前"离水 1 格"把湖边大路挡死,
        // 只能挖土隧道绕(鱼与克丛林湖 water_blocked、MasterTest 蘑菇湖边挖着挖着掉进水里)。水里/贴着水的格不挖,见 TileRules.NoWetDig
        public static bool WaterMode = true;
        // /nav_caps {"hot":false}:不怕火块(当成有防火),贴着狱石走不加价。重启恢复 true
        public static bool AvoidHot = true;
        public static bool LavaMode { get => LavaWade.ForceMode; set => LavaWade.ForceMode = value; }

        // 第一个能用的二段跳按住能维持上升几帧(原版按 ExtraJumps 的顺序挑第一个能用的)
        static int ExtraJumpTicksOf(Player player, int jumpHeight)
        {
            try
            {
                foreach (var jump in Terraria.ModLoader.ExtraJumpLoader.OrderedJumps)
                    if (player.GetJumpState(jump).Available)
                        return Math.Max(1, (int)(jumpHeight * jump.GetDurationMultiplier(player)));
            }
            catch { }
            return 0;
        }

        // 第一个能用的二段跳生效时的跑速上限/加速度倍率(原版 ExtraJump.UpdateHorizontalSpeeds,沙暴瓶 ×2/×1.5 这些)。
        // 拿人身上的两个数临时改成 1 调一次再改回去,模组二段跳也能读到;ProfileOf 在 SetControls 时点调,不影响这一帧
        static (float Run, float Acc) ExtraJumpMults(Player player)
        {
            float run0 = player.maxRunSpeed, acc0 = player.runAcceleration;
            try
            {
                foreach (var jump in Terraria.ModLoader.ExtraJumpLoader.OrderedJumps)
                    if (player.GetJumpState(jump).Available)
                    {
                        player.maxRunSpeed = 1f; player.runAcceleration = 1f;
                        jump.UpdateHorizontalSpeeds(player);
                        return (Math.Clamp(player.maxRunSpeed, 0.5f, 4f), Math.Clamp(player.runAcceleration, 0.5f, 6f));
                    }
            }
            catch { }
            finally { player.maxRunSpeed = run0; player.runAcceleration = acc0; }
            return (1f, 1f);
        }

        // 钩跑只用"挂上就往钩点拉"的钩爪:失谐(935 传送)、静止钩(652 不拉)、反重力钩(446 绕点转)、865 不用
        static bool HookPullsOf(Player player)
        {
            Item item = player.miscEquips[4];
            if (item == null || item.IsAir || item.shoot <= 0 || !Main.projHook[item.shoot])
            {
                item = null;
                for (int s = 0; s < 58; s++)
                {
                    var it = player.inventory[s];
                    if (it != null && !it.IsAir && it.shoot > 0 && Main.projHook[it.shoot]) { item = it; break; }
                }
            }
            return item != null && item.shoot is not (935 or 652 or 446 or 865);
        }

        public static NavProfile ProfileOf(Player player)
        {
            // 跑速用 PostUpdate 抓的烘焙值:SetControls 这个时点读到的是重置后的 3。
            // 竖直参数在水里读到的是水里的值,模型只做干地,所以这时取干地默认值
            var dry = PhysicsSimulator.Params.DryOf(player);
            var wing = UseWings ? WingOf(player) : WingOf(null);
            var hook = UseHook ? HookOf(player) : (Range: 0f, Shoot: 12f, Pull: 11f, Size: 18f, Teleports: false, Chain: HookChainKind.Drop);
            var wetJump = PhysicsSimulator.WetJumpOf();
            var swimJump = PhysicsSimulator.SwimJumpOf();
            // 骑蜂边执行到一半(骑着蜜蜂)时别的地方要规划:用没骑时的档案(骑着时跑速、身高都是坐骑的,蜜蜂物理只在骑蜂边里建模)
            if (player.mount.Active && (player.mount.Type is MountID.Bee or MountID.QueenSlime || IsBroomType(player.mount.Type)) && _unmounted != null) return _unmounted;
            var calm = Calm(player, dry, wing, hook, wetJump, swimJump);
            LastCalm = calm;
            if (!player.mount.Active)
            {
                calm = WithBroom(player, WithPillion(player, WithBee(player, calm)));
                _unmounted = calm;
            }
            if (player.mount.Active && Chillet.IsChillet(player.mount.Type)) return ChilletMounted(player, calm);
            return player.mount.Active && player.mount.Type == MountID.Slime ? SlimeMounted(player, calm) : calm;
        }

        // 【骑着疾旋鼬的人物参数】(11-23,Port145 帕鲁-2,规则见 Core/Chillet.cs):跑速/冲刺/加速读坐骑数据,跳按 ChilletJump(实测),
        // 身高 +heightBoost;骑着翅膀不能飞、不能甩钩爪(一挂上就下坐骑)、不抓绳;二段跳(云朵瓶)能用;冲撞按 dashType 6 的参数建模。
        // 摔伤只减半(25 格门槛不变),下落上限照旧按 MaxUnprotectedFallTiles
        public static NavProfile ChilletMounted(Player player, NavProfile p)
        {
            var md = Chillet.Data(player.mount.Type);
            if (md == null) return p;
            var (js, jt) = ChilletJump(player.mount.Type);
            bool dash = UseDash && DashGuard.Enabled;
            return p with
            {
                HeightPx = Player.defaultHeight + md.heightBoost,
                JumpSpeed = js, JumpHeightTicks = jt,
                MaxRunSpeed = md.runSpeed, SprintSpeed = md.dashSpeed, RunAcceleration = md.acceleration,
                WingTimeMax = 0, WingAscent = 0f, WingRunSpeed = 0f, WingAccelMult = 0f, HoverRunSpeed = 0f, HoverAccelMult = 0f,
                HasCarpet = false, HookRangePx = 0f,
                ExtraJumpTicks = p.ExtraJumps ? ExtraJumpTicksOf(player, jt) : 0,   // 骑着时原版二段跳按坐骑的跳帧 × 倍率(JumpMovement 里 jumpHeight 换成坐骑的)
                HasPillion = false, Pillion = false, BeeFlyTicks = 0, BroomMount = -1,
                DashSpeed = dash ? Chillet.DashStart : 0f, DashCap = Chillet.DashCap, DashDecay = Chillet.DashDecay, DashDecay2 = Chillet.DashDecay2,
                DashCooldown = Chillet.DashCooldown,
            };
        }

        // 骑疾旋鼬起跳:(每帧上升速度, 按住能维持几帧)。默认照坐骑数据,实测校正见 docs/CHILLET_EGG_1123.md
        public static (float Speed, int Ticks) ChilletJump(int mountType)
        {
            var md = Chillet.Data(mountType);
            return md == null ? (5.01f, 15) : (md.jumpSpeed, md.jumpHeight);
        }

        // 上一次 ProfileOf 算出的"不骑坐骑"档案(骑着史莱姆时 ProfileOf 返回的是史莱姆档案)。预热跳跃表时两张一起建:
        // 骑史莱姆潜水、氧气保护叫上岸导航先下坐骑,不骑的那张没建过就要现建(11-23 换气导航 369 帧)
        public static NavProfile LastCalm;
        static NavProfile _unmounted;
        static uint _beeRestNoted;
        // 原版 Mount._fatigue(私有):飞行时间用完后的疲劳,下坐骑不清,站在地上每帧 -2
        public static float BeeFatigue(Player player) => player?.mount?._fatigue ?? 0f;   // tML 里是公开字段
        // /nav_caps {"bee":false}:寻路不骑蜜蜂飞(涂蜜护目镜)。重启回到 true
        public static bool UseBee = true;
        // /nav_caps {"pillion":false}:寻路不骑羽翼史莱姆飞(明胶后座)。重启回到 true
        public static bool UsePillion = true;
        public static bool HasPillionMount(Player player)
        {
            if (player.miscEquips[3] is { IsAir: false } m && m.mountType == MountID.QueenSlime) return true;
            for (int i = 0; i < 58; i++)
                if (player.inventory[i] is { IsAir: false } it && it.mountType == MountID.QueenSlime) return true;
            return false;
        }
        static NavProfile WithPillion(Player player, NavProfile p) => UsePillion && HasPillionMount(player) ? p with { HasPillion = true } : p;

        // 【骑羽翼史莱姆飞的档案】(11-18 /debug_mount {"item":4981} 实测,数同 DodgePlanner.Pillion*):起跳 -6.85 连 10 帧,
        // 接着按住跳 -5.44 匀速升 80 帧(飞行计数 160 每帧 -2),用完按着跳每帧 +0.133、封顶 3.34 —— 正好是翅膀仿真里的"滑翔"(重力 ÷3、封顶 ÷3)。
        // 所以当成一对翅膀:飞 80 帧、上升瞬间到 5.44、横速 5.6。骑着身高 +heightBoost。挂钩爪原版会把人从坐骑上拽下来,补翅膀的钩爪不用(射程 0)
        public static NavProfile PillionProfile(NavProfile p, Player player)
        {
            var md = Mount.mounts[MountID.QueenSlime];
            int boost = md?.heightBoost ?? 20;
            return p with
            {
                Pillion = true, HeightPx = player.height + boost,
                JumpSpeed = PillionJumpSpeed, JumpHeightTicks = PillionJumpFrames,
                WingTimeMax = PillionFlyFrames, WingAscent = 10f, WingMaxRiseMult = PillionRiseSpeed / PillionJumpSpeed,
                WingFallBrake = 0f, WingSlowRise = 0f, WingRunSpeed = PillionRunSpeed, WingAccelMult = 1f,
                // 跳+下 = 悬停(主播 11-18:"按住下+空格可以达到类似悬浮板的效果";实测竖直速度每帧 ×0.9 收到 0、横速 5.6、加速 0.2、飞行计数每帧 -2),
                // 和翅膀仿真里悬浮板那套一样;只按下或什么都不按 = 普通重力快速往下掉(封顶 10,免摔),只有按住跳才慢慢滑落
                HoverRunSpeed = PillionHoverSpeed, HoverAccelMult = p.RunAcceleration > 0f ? PillionHoverAccel / p.RunAcceleration : 2.5f,
                // 羽落时不按下也是 ÷3(原版坐骑不在飞就走羽落分支,11-25)
                Gravity = 0.4f * p.FallMult, MaxFallSpeed = 10f * p.FallMult, HookRangePx = 0f, NoFallDmg = true,   // wiki:骑着免疫摔落伤害
            };
        }
        public const float PillionJumpSpeed = 6.85f, PillionRiseSpeed = 5.44f, PillionRunSpeed = 5.6f, PillionHoverSpeed = 5.6f, PillionHoverAccel = 0.2f;
        public const int PillionJumpFrames = 10, PillionFlyFrames = 80;

        // 【女巫扫帚模式】(11-20 主播:"女巫扫帚、虾松露和宇宙车钥匙类的飞行坐骑",寻路/狩猎/巡逻/战斗都骑)。
        // 原版(1.4.5.8 反编译 Mount.cs / Player.cs 核对;tML 里由 /debug_mount 实测):
        //   23 女巫扫帚(物品 4444):跑速 9、加速 0.16、起跳 4×10 帧、身高 +0
        //    7 UFO(宇宙车钥匙 2768):跑速 8、加速 0.16、起跳 4×10、+16
        //   12 猪鲨坐骑(虾松露 3367):飞着 runSpeed+13.5=15.5,但不在"特殊状态"(血过半、不在水里、没下雨刮风)时跑速和加速都 ÷2 → 7.75 / 0.1,
        //      悬停竖直加速也 ×0.5 → 0.1;起跳 3×4;+14
        //   44 海盗船(黑斑):飞着 runSpeed+4=7、加速 0.12、起跳 1×3、+24
        // 共同:usesHover、DoesHoverIgnoresFatigue(飞行时间和疲劳都不扣=无限飞)、按跳/上升到 -8、按下降到 8、不按收到 0(悬停),
        // 碰撞一律穿平台(Player.Update fallThrough 名单),摔落伤害 0,骑着不能用翅膀(CanUseWings=false)。
        // 选最快的那只;同速选矮的(扫帚身高不变,钻洞最方便)。钻头坐骑(8)也无限飞,但它左键是钻头光束、不能用武器,不用
        // 飞行坐骑模式总开关(/broom_mode {"on":true} 或 /nav_caps {"broom":true}),默认关、重启回到关:
        // 开着 = 寻路整趟骑着飞过不去就挖(MountFly)、巡航优先它、狩猎/巡逻骑着飞、走位骑着打、一直不下坐骑(水下除外)
        public static bool UseBroom = false;
        public static readonly int[] BroomTypes = { MountID.WitchBroom, MountID.UFO, MountID.CuteFishron, MountID.PirateShip };
        public static bool IsBroomType(int t) => t == MountID.WitchBroom || t == MountID.UFO || t == MountID.CuteFishron || t == MountID.PirateShip;
        public static string BroomName(int t) => t switch
        {
            MountID.WitchBroom => "女巫扫帚", MountID.UFO => "UFO", MountID.CuteFishron => "猪鲨坐骑", MountID.PirateShip => "海盗船", _ => $"坐骑{t}",
        };
        // (横速上限, 加速度, 起跳速度, 起跳帧, 身高加成)。猪鲨按不特殊算(保守:实际可能更快,执行层闭环)
        public static (float Run, float Accel, float JumpSpeed, int JumpTicks, int Boost) BroomStats(int t)
        {
            var md = t >= 0 && t < Mount.mounts.Length ? Mount.mounts[t] : null;
            float acc = md?.acceleration ?? 0.16f, js = md?.jumpSpeed ?? 4f;
            int jh = md?.jumpHeight ?? 10, boost = md?.heightBoost ?? 0;
            float run = md?.runSpeed ?? 9f;
            if (t == MountID.CuteFishron) { run = (run + 13.5f) / 2f; acc /= 2f; }
            else if (t == MountID.PirateShip) run += 4f;
            return (run, acc, js, jh, boost);
        }
        // 身上(坐骑栏或背包)最好的那只;没有 -1。/broom_mode 关了也返回 -1
        public static int BroomOf(Player player)
        {
            if (!UseBroom || player == null) return -1;
            int best = -1; float bestRun = 0f; int bestBoost = 99;
            void Consider(Item it)
            {
                if (it == null || it.IsAir || !IsBroomType(it.mountType)) return;
                var s = BroomStats(it.mountType);
                if (s.Run > bestRun + 0.01f || MathF.Abs(s.Run - bestRun) <= 0.01f && s.Boost < bestBoost) { best = it.mountType; bestRun = s.Run; bestBoost = s.Boost; }
            }
            Consider(player.miscEquips[3]);
            for (int i = 0; i < 58; i++) Consider(player.inventory[i]);
            return best;
        }
        static NavProfile WithBroom(Player player, NavProfile p) { int t = BroomOf(player); return t >= 0 ? p with { BroomMount = t } : p; }

        // 骑扫帚巡航用的档案:把 Bee* 那套换成这只坐骑的数(BeeCruiseSim/BeeCruiseFlight 共用)
        public static NavProfile BroomProfile(NavProfile p, Player player)
        {
            var s = BroomStats(p.BroomMount);
            return p with
            {
                BeeFlyTicks = 320, BeeAccel = s.Accel, BeeRun = s.Run, BeeJumpSpeed = s.JumpSpeed, BeeJumpTicks = s.JumpTicks,
                BeeHeightPx = player.height + s.Boost, BeeRiseCap = 8f, BeeFallCap = 8f,
                BeeMount = p.BroomMount, BeeTireless = true, BeePlatThrough = true, BeeFatigueRate = 0f,
            };
        }

        // 坐骑栏里是蜜蜂坐骑(涂蜜护目镜):给档案填骑蜂飞的参数(读原版坐骑数据;上升/下降上限是 Mount.Hover 写死的 2+6、8)
        // 有蜜蜂坐骑(涂蜜护目镜):坐骑栏或背包里都算。走位每 2 秒会把背包里的史莱姆鞍换进坐骑栏(GameMovement.EnsureVerticalMount),
        // 所以骑蜂边不靠坐骑栏,直接 SetMount 蜜蜂(NavRunner 应用 ExecKeys.Mount)
        public static bool HasBeeMount(Player player)
        {
            if (player.miscEquips[3] is { IsAir: false } m && m.mountType == MountID.Bee) return true;
            for (int i = 0; i < 58; i++)
                if (player.inventory[i] is { IsAir: false } it && it.mountType == MountID.Bee) return true;
            return false;
        }

        static NavProfile WithBee(Player player, NavProfile p)
        {
            if (!UseBee || !HasBeeMount(player)) return p;   // 能不能骑上看起跳那格(原语扫格含骑着的身高),不看人现在站的地方
            // 【蜜蜂累了先歇着】(11-16 主播:"体力耗尽后要休息 3 秒左右,再用效果会变差,这期间下一个行动改用其他方式")。
            // 原版疲劳下坐骑也不清,站在地上每帧恢复 2(累满 320 要 2.7 秒);没恢复完就骑上,一开始就是累的(慢、升不动)。
            // 疲劳没回到 0 的这段时间规划当没有蜜蜂:走、跳、钩爪,等歇好了下一次规划再骑
            if (BeeFatigue(player) > 0f)
            {
                if (Main.GameUpdateCount - _beeRestNoted > 60) { _beeRestNoted = Main.GameUpdateCount; DiagLog.Write($"[nav2] 蜜蜂累了在歇(疲劳 {BeeFatigue(player):0}),这次规划不骑蜂"); }
                return p;
            }
            var md = Mount.mounts[MountID.Bee];
            if (md == null || !md.usesHover || md.flightTimeMax <= 0) return p;
            return p with
            {
                BeeFlyTicks = md.flightTimeMax, BeeAccel = md.acceleration, BeeRun = md.runSpeed + 4f,
                BeeJumpSpeed = md.jumpSpeed, BeeJumpTicks = md.jumpHeight, BeeHeightPx = player.height + md.heightBoost,
                BeeRiseCap = 8f, BeeFallCap = 8f,
                // 疲劳每帧涨 max(0.25, 重力/0.4),羽落 ÷3(Mount.Hover IL)。p.Gravity 已含天空重力打折和羽落 ÷3(Calm 里除好的,11-25),不再除
                BeeFatigueMax = md.fatigueMax > 0 ? md.fatigueMax : 320,
                BeeFatigueRate = MathF.Max(0.25f, p.Gravity / 0.4f),
            };
        }

        // 憋气装备:Breathes = 不用换气(鳃药 buff、人鱼、海神/月亮/天界贝壳);Cd = 每格气撑几帧(原版 breathCDMax 7,潜水头盔类 ×6)。
        // 按物品和 buff 认:寻路多在 SetControls 里取快照,那时 gills/accDivingHelm/accMerman 已被 ResetEffects 清掉(同 Harvest.WaterGear)
        internal static (bool Breathes, int Cd) BreathGearOf(Player p)
        {
            bool breathes = p.gills || p.accMerman || p.merman || p.HasBuff(BuffID.Gills), helm = p.accDivingHelm;
            for (int i = 0; i < 10 && i < p.armor.Length; i++)
            {
                var it = p.armor[i];
                if (it == null || it.IsAir) continue;
                int t = it.type;
                if (t is ItemID.NeptunesShell or ItemID.MoonShell or ItemID.CelestialShell) breathes = true;
                if (t is ItemID.DivingHelmet or ItemID.DivingGear or ItemID.JellyfishDivingGear or ItemID.ArcticDivingGear) helm = true;
            }
            int cd = Math.Max(1, p.breathCDMax);
            if (helm) cd = Math.Max(cd, 42);
            return (breathes, cd);
        }

        static NavProfile Calm(Player player, PhysicsSimulator.Params dry, (int Time, float Ascent, float FallBrake, float MaxRise, float SlowFrac, float SlowRise, float RunSpeed, float AccelMult, float HoverRun, float HoverAccel) wing,
            (float Range, float Shoot, float Pull, float Size, bool Teleports, HookChainKind Chain) hook, (int Ticks, float Speed) wetJump, (int Ticks, float Speed) swimJump)
        {
            var dash = DashOf(player);
            var breath = BreathGearOf(player);
            return new NavProfile
            {
                WingTimeMax = wing.Time,
                WingAscent = wing.Ascent,
                WingFallBrake = wing.FallBrake,
                WingMaxRiseMult = wing.MaxRise,
                WingSlowRiseFrac = wing.SlowFrac,
                WingSlowRise = wing.SlowRise,
                WingRunSpeed = wing.RunSpeed,
                WingAccelMult = wing.AccelMult,
                HoverRunSpeed = wing.HoverRun,
                HoverAccelMult = wing.HoverAccel,
                ExtraJumps = player.AnyExtraJumpUsable(),
                ExtraJumpTicks = ExtraJumpTicksOf(player, dry.JumpHeight),
                ExtraJumpRunMult = ExtraJumpMults(player).Run,
                ExtraJumpAccMult = ExtraJumpMults(player).Acc,
                GrappleJump145 = Port145Compat.SwitchOn("rework-gear-move-grapplejump"),
                HookPulls = HookPullsOf(player),
                HasCarpet = player.carpet,
                DashSpeed = dash.Speed, DashCap = dash.Cap, DashDecay = dash.Decay, DashDecay2 = dash.Decay2, DashCooldown = dash.Cooldown,
                Wind = WindOf(player),
                Merman = MermanOf(player),
                WetJumpTicks = wetJump.Ticks,
                WetJumpSpeed = wetJump.Speed,
                SwimJumpTicks = swimJump.Ticks,
                SwimJumpSpeed = swimJump.Speed,
                SwimRunSpeed = PhysicsSimulator.SwimRunOf().Run,
                SwimRunAccel = PhysicsSimulator.SwimRunOf().Accel,
                WaterFullMove = !MermanOf(player) && PhysicsSimulator.IgnoreWaterOf(player),
                IceSkate = IceSkateOf(player),
                // 憋气(11-22 游过深水):满气能憋几帧、现在还剩几帧。鱼鳃、人鱼(戴着贝壳)不用换气。
                // 按物品/buff 认(11-23 游泳会话:寻路在 SetControls 里取快照,那一刻 gills/accDivingHelm 已被 ResetEffects 清掉,鳃药、潜水头盔都读不到),见 BreathGearOf
                BreathTicks = breath.Breathes ? 0 : player.breathMax * breath.Cd,
                BreathLeftTicks = player.breath >= player.breathMax ? -1 : Math.Max(0, player.breath) * breath.Cd,
                HookRangePx = hook.Range,
                HookShootSpeed = hook.Shoot,
                HookPullSpeed = hook.Pull,
                HookSizePx = hook.Size,
                HookTeleports = hook.Teleports,
                HookChain = hook.Chain,
                WidthPx = player.width,
                HeightPx = player.height,
                // 羽落(11-25):不按下时重力、下落封顶都 ÷3,见 NavProfile.FeatherFall
                Gravity = dry.Gravity * SkyGravity(player) * (PhysicsSimulator.FeatherSlowOf(player) ? 1f / 3f : 1f),
                MaxFallSpeed = dry.MaxFall * (PhysicsSimulator.FeatherSlowOf(player) ? 1f / 3f : 1f),
                MaxRunSpeed = dry.MaxRun,
                SprintSpeed = dry.AccRunSpeed,
                RunSlowdown = dry.RunSlowdown,
                RunAcceleration = dry.AccRun,
                // 用 PostUpdate 抓的干地实际值(含狼人、气球、蛙腿等加成),这里直接读静态量是 Update 开头重置后的 15/5.01
                JumpHeightTicks = dry.JumpHeight,
                JumpSpeed = dry.JumpSpeed,
                TileRangeX = Player.tileRangeX,
                TileRangeY = Player.tileRangeY,
                BlockRange = player.blockRange,
                PickPower = BestTool(player, static item => item.pick),
                AxePower = BestTool(player, static item => item.axe),
                NoFallDmg = player.noFallDmg || PhysicsSimulator.FeatherFallOf(player),   // 羽落开关关着(正常重力)也免摔(11-25)
                FireSafe = !AvoidHot || player.fireWalk || player.FindBuffIndex(BuffID.ObsidianSkin) >= 0 || HasItem(player, ItemID.ObsidianSkinPotion),
                FeatherFall = PhysicsSimulator.FeatherSlowOf(player),
                ExtraFallTiles = player.extraFall
            };
        }

        // 冰鞋按装备认:快照在 SetControls 里取,那一刻 iceSkate 已被 ResetEffects 清掉(同 BreathGearOf)
        static bool IceSkateOf(Player player)
        {
            for (int i = 3; i < 10; i++)
            {
                var item = player.armor[i];
                if (item == null || item.IsAir) continue;
                if (item.type == ItemID.IceSkates || item.type == ItemID.FrostsparkBoots || item.type == ItemID.TerrasparkBoots) return true;
            }
            return false;
        }

        // /nav_caps {"dash":false}:寻路不用冲刺(克苏鲁之盾这类)。重启回到 true
        public static bool UseDash = true;

        // 冲刺参数(原版 Player.DashMovement,11-16 IL 核对 + Test2 逐帧实测):1 = 忍者装备/分趾袜,2 = 克苏鲁之盾。
        // 日耀盾(3)等别的冲刺带撞击/位移效果,不建模。骑坐骑原版不冲刺。dashType 被 DashGuard 清零,读它记下的
        static (float Speed, float Cap, float Decay, float Decay2, int Cooldown) DashOf(Player player)
        {
            if (UseDash && DashGuard.Enabled && Chillet.Riding(player)) return (Chillet.DashStart, Chillet.DashCap, Chillet.DashDecay, Chillet.DashDecay2, Chillet.DashCooldown);
            if (!UseDash || player.mount.Active || !DashGuard.Enabled) return (0f, 12f, 0.985f, 0.94f, 30);
            return DashGuard.DashTypeSeen switch
            {
                1 => (16.9f, 12f, 0.992f, 0.96f, 20),
                2 => (14.5f, 12f, 0.985f, 0.94f, 30),
                _ => (0f, 12f, 0.985f, 0.94f, 30),
            };
        }

        // 进水会不会变人鱼。原版 accMerman 在 UpdateEquips 里设、同一帧用完就清掉(Player.Update IL 核对),别处读到的总是 false,
        // 所以看人现在是不是人鱼,再看功能饰品格里有没有海神/月亮/天界贝壳
        static bool MermanOf(Player player)
        {
            if (player.merman || player.forceMerman) return true;
            for (int i = 3; i < 10; i++)
            {
                var item = player.armor[i];
                if (item == null || item.IsAir) continue;
                if (item.type == ItemID.NeptunesShell || item.type == ItemID.MoonShell || item.type == ItemID.CelestialShell) return true;
            }
            return false;
        }

        // 翅膀参数。竖直部分是原版 Player.WingMovement 按 wingsLogic 写死的几组(tML 2026.8 IL 核过),
        // 水平部分读 ArmorIDs.Wing.Sets.Stats。模组翅膀走 ItemLoader.VerticalWingSpeeds,这里按默认那组算
        static (int Time, float Ascent, float FallBrake, float MaxRise, float SlowFrac, float SlowRise, float RunSpeed, float AccelMult, float HoverRun, float HoverAccel) WingOf(Player player)
        {
            int time = player == null ? 0 : (int)PhysicsSimulator.WingTimeMaxOf(player);
            if (time <= 0) return (0, 0.1f, 0.5f, 1.5f, 0.5f, 0.1f, 0f, 1f, 0f, 0f);
            if (PhysicsSimulator.EndlessWingsOf(player)) time = 200;
            int logic = PhysicsSimulator.WingsLogicOf(player);
            float ascent = 0.1f, brake = 0.5f, maxRise = 1.5f, slowFrac = 0.5f, slowRise = 0.1f;
            switch (logic)
            {
                case 26: case 37: brake = 0.75f; slowRise = 0.15f; slowFrac = 1f; maxRise = 2.5f; ascent = 0.125f; break;
                case 44: brake = 0.85f; slowRise = 0.15f; slowFrac = 1f; maxRise = 2.75f; ascent = 0.125f; break;
                case 45: brake = 0.95f; slowRise = 0.15f; slowFrac = 1f; maxRise = 4.5f; break;
                case 29: case 32: brake = 0.85f; slowRise = 0.15f; slowFrac = 1f; maxRise = 3f; ascent = 0.135f; break;
                case 30: case 31: slowFrac = 1f; maxRise = 2.45f; ascent = 0.15f; break;
                case 8: case 11: case 24: case 27: case 22: maxRise = 1.66f; break;
                case 21: case 12: case 20: case 23: maxRise = 1.805f; break;
            }
            float run = 0f, accel = 1f, hoverRun = 0f, hoverAccel = 0f;
            var stats = ArmorIDs.Wing.Sets.Stats;
            if (logic > 0 && logic < stats.Length)
            {
                if (stats[logic].AccRunSpeedOverride > 0f) run = stats[logic].AccRunSpeedOverride;
                if (stats[logic].AccRunAccelerationMult > 0f) accel = stats[logic].AccRunAccelerationMult;
                // 悬停(11-11 悬浮板 10 / ×10):和走位规划器 DodgePlanner 读的是同一组
                if (stats[logic].HasDownHoverStats && stats[logic].DownHoverSpeedOverride > 0f)
                {
                    hoverRun = stats[logic].DownHoverSpeedOverride;
                    hoverAccel = stats[logic].DownHoverAccelerationMult > 0f ? stats[logic].DownHoverAccelerationMult : 1f;
                }
            }
            return (time, ascent, brake, maxRise, slowFrac, slowRise, run, accel, hoverRun, hoverAccel);
        }

        // 钩爪:射程、钩头飞行速度、拉人速度。射程表沿用走位那份(GameMovement.HookRange);拉人速度是原版 GetGrapplingForces 的几档
        static (float Range, float Shoot, float Pull, float Size, bool Teleports, HookChainKind Chain) HookOf(Player player)
        {
            if (player.mount.Active) return (0f, 12f, 11f, 18f, false, HookChainKind.Drop);
            float range = JevariaCombat.GameMovement.HookRange(player);
            if (range <= 0f || range > 1000f) return (0f, 12f, 11f, 18f, false, HookChainKind.Drop);   // 读不到的模组钩爪不用
            Item item = player.miscEquips[4];
            if (item == null || item.IsAir || item.shoot <= 0 || !Main.projHook[item.shoot])
            {
                item = null;
                for (int s = 0; s < 58; s++)
                {
                    var it = player.inventory[s];
                    if (it != null && !it.IsAir && it.shoot > 0 && Main.projHook[it.shoot]) { item = it; break; }
                }
            }
            if (item == null) return (0f, 12f, 11f, 18f, false, HookChainKind.Drop);
            int type = item.shoot;
            float pull = type == 315 ? 14f : type == 487 || type == 935 ? 12f : type >= 646 && type <= 649 ? 16f : 11f;
            // 钩头碰撞框:从弹幕样本读(各种钩爪大小不同,按 18 算挂点会差格)
            float size = 18f;
            if (Terraria.ID.ContentSamples.ProjectilesByType.TryGetValue(type, out var sample) && sample.width > 0)
                size = Math.Max(sample.width, sample.height);
            return (range, item.shootSpeed > 0f ? item.shootSpeed : 12f, pull, size, type == 935,
                type < Terraria.ID.ProjectileID.Sets.SingleGrappleHook.Length && Terraria.ID.ProjectileID.Sets.SingleGrappleHook[type] ? HookChainKind.Drop
                : type == 73 || type == 74 ? HookChainKind.Swap : HookChainKind.Both);
        }

        static bool HasItem(Player player, int type)
        {
            foreach (var item in player.inventory)
                if (item != null && !item.IsAir && item.type == type && item.stack > 0) return true;
            return false;
        }

        static int BestTool(Player player, Func<Item, int> power)
        {
            int best = 0;
            foreach (var item in player.inventory)
                if (item != null && !item.IsAir) best = Math.Max(best, power(item));
            return best;
        }

        public static ResourceVector StockOf(Player player)
        {
            var stacks = new List<KeyValuePair<int, int>>();
            foreach (var item in player.inventory)
                if (item != null && !item.IsAir) stacks.Add(new KeyValuePair<int, int>(item.type, item.stack));
            return ResourceVector.From(stacks);
        }

        // 钩爪挂着时 vy 也是 0,但那不是站着:Grounded 给 false,另报 Hooked
        public static BodyState BodyOf(Player player) => new(
            player.position.X, player.position.Y + player.height,
            player.velocity.X, player.velocity.Y,
            player.velocity.Y == 0f && !player.pulley && player.grappling[0] < 0, player.releaseJump, FeetRowOf(player), player.pulley,
            player.HasBuff(Terraria.ID.BuffID.WindPushed), player.grappling[0] >= 0, HookTileOf(player),
            player.wet && !player.merman && !PhysicsSimulator.IgnoreWaterOf(player),   // ignoreWater 在 SetControls 时已被 ResetEffects 清掉,读烘焙值
            IceSlowdownOf(player), player.grapCount, DashGuard.Ready(player),
            player.mount.Active && player.mount.Type == MountID.Bee, player.mount.Active ? player.mount.FlyTime : -1);

        // 强风基础推力(见 NavProfile.Wind):有 windPushed buff 才算;坐骑站在地上原版不推,骑着就当没风
        // /debug_wind 改了风速的话按改后的算
        public static float WindOf(Player player)
        {
            if (!player.HasBuff(Terraria.ID.BuffID.WindPushed) || player.mount.Active) return 0f;
            float ws = Main.windSpeedCurrent;
            if (ws == 0f) return 0f;
            return MathF.Sign(ws) * 0.06f * (MathF.Abs(ws) > 0.5f ? 1.37f : 1f);
        }

        // 冰面(原版 Player.Update,IL 核对:IceSkateSlippery 地块减速度 ×0.1、冰冻史莱姆块 197 减速度 0;戴冰鞋减速不变)。
        // SetControls 这一刻人身上的 runSlowdown 是 ResetEffects 重置后的值(11-14 实测冰上读到 0.200),冰面那 ×0.1 要到 Update 后面才乘,
        // 所以按 slippy 标志自己乘干地值。不在冰上给 0 = 照常用 NavProfile 的
        static float IceSlowdownOf(Player player)
        {
            if (player.velocity.Y != 0f || player.mount.Active) return 0f;
            if (player.slippy2) return 0.004f;
            if (player.slippy && !player.iceSkate) return MathF.Max(0.004f, PhysicsSimulator.DrySlowdown * 0.1f);
            return 0f;
        }

        static TilePos? HookTileOf(Player player)
        {
            if (player.grappling[0] < 0) return null;
            // 多钩类挂了好几个:报最新挂上的那个(原版挂住时 grappling[grapCount++] = 自己)
            int i = Math.Clamp(player.grapCount - 1, 0, player.grappling.Length - 1);
            if (player.grappling[i] < 0) i = 0;
            var c = Main.projectile[player.grappling[i]].Center;
            return new TilePos((int)(c.X / NavUnits.TilePx), (int)(c.Y / NavUnits.TilePx));
        }

        // 抓绳看的那一格:头顶上方 8px。这格不是绳了人就脱手
        static int GrabRowOf(Player player) => (int)(player.position.Y - 8f) / NavUnits.TilePx;

        // 站在半砖或斜坡上时脚压进了支撑格,要按支撑行折算,否则和模型差一行。
        // 挂绳时脚的像素不成整行,按抓绳行推算,和模型“脚行减身高就是绳”的约定一致
        public static int FeetRowOf(Player player)
        {
            int row = player.pulley
                ? GrabRowOf(player) + GridOverlay.DefaultBodyRows
                : (int)((player.position.Y + player.height - 1f) / NavUnits.TilePx);
            var (left, right) = Predicates.BodyCols(player);
            for (int col = left; col <= right; col++)
            {
                if (!Predicates.IsSolid(col, row)) continue;
                var tile = Main.tile[col, row];
                if (tile.IsHalfBlock || tile.Slope != SlopeType.Solid) return row - 1;
            }
            // 【水上漂站在浅液面上】液面不满一格时,原版液面在这一格中间(liquid/32*2+2 像素高),脚压进液面那格;和半砖一样按上一行算,
            // 液面那格当支撑(快照里 PlatTop)
            // 【液面那格是平台】(11-28 G3,11-27 鱼 (5012,733) 连两次 bad_start「脚下空(5012,734)无[Water]」):湖面上搭了一排平台
            // (5012~5015,733),平台那格里也存着水(liquid 132,液面在格顶下 10px)。Drop 边按 Down 穿平台,刚穿过平台顶就松手,
            // 水上漂把人托在平台格中间的液面上(脚底 11734 = 733 行顶 +6px)。平台 tileSolid 也是 true,以前 IsSolid 把这格排除了,
            // 脚行算成 733、脚下 734 是水,模型认不出站姿。平台格照样当液面支撑(快照里那格本来就是 PlatTop),按上一行算
            if (!player.pulley && (player.waterWalk || player.waterWalk2) && !player.wet && player.velocity.Y == 0f)
                for (int col = left; col <= right; col++)
                {
                    if (!Predicates.InBounds(col, row - 1)) continue;
                    if (Main.tile[col, row].LiquidAmount > 0 && (!Predicates.IsSolid(col, row) || Predicates.IsPlatform(col, row))
                        && Main.tile[col, row - 1].LiquidAmount == 0) return row - 1;
                }
            return row;
        }

        // 人不一定正好对齐,取最近的、模型认可的站立姿态。后面第一条边负责走到位
        public static bool TryPoseOf(Player player, in GridOverlay world, NavProfile profile, out AnchorPose pose)
        {
            int row = FeetRowOf(player);
            if (player.pulley)
            {
                int ropeCol = (int)(player.position.X + player.width / 2) / NavUnits.TilePx;
                pose = AnchorPose.OnRope(ropeCol, row, SideOf(player, ropeCol));
                return world[ropeCol, row - profile.BodyRows].Has(NavCellFlags.Rope);
            }

            float slack = (profile.BodyCols * NavUnits.TilePx - profile.WidthPx) / 2f;
            int col = (int)MathF.Round((player.position.X - slack) / NavUnits.TilePx);
            foreach (int x in new[] { col, col + 1, col - 1 })
            {
                if (!world.CanOccupy(x, row, profile.BodyCols, profile.BodyRows)) continue;
                pose = AnchorPose.OnGround(x, row);
                return true;
            }
            pose = default;
            return false;
        }

        // TryPoseOf 为什么不认:三个候选列各自卡在哪一格。bad_start 原来只说"附近没有站立姿态",
        // 看不出是压力板、斜坡卡进身体、脚下是空的还是挨着岩浆
        public static string WhyNoPose(Player player, in GridOverlay world, NavProfile profile)
        {
            int row = FeetRowOf(player);
            float slack = (profile.BodyCols * NavUnits.TilePx - profile.WidthPx) / 2f;
            int col = (int)MathF.Round((player.position.X - slack) / NavUnits.TilePx);
            var why = new System.Text.StringBuilder($"脚行{row} 脚底{player.position.Y + player.height:0}px");
            foreach (int x in new[] { col, col + 1, col - 1 })
            {
                why.Append($" | 左列{x}:");
                string hit = null;
                for (int c = x; c < x + profile.BodyCols && hit == null; c++)
                    for (int r = row - profile.BodyRows + 1; r <= row && hit == null; r++)
                        if (world[c, r].Has(GridOverlay.BodyBlocking | GridOverlay.BodyUnsafe)) hit = "身体压着" + Cell(world, c, r);
                bool supported = false;
                for (int c = x; c < x + profile.BodyCols && hit == null; c++)
                {
                    if (world[c, row + 1].Has(GridOverlay.BodyUnsafe | NavCellFlags.Unknown)) hit = "脚下危险" + Cell(world, c, row + 1);
                    supported |= world[c, row + 1].IsSupport;
                }
                why.Append(hit ?? (supported ? "能站(不该到这)" : "脚下空" + Cell(world, x, row + 1)));
            }
            return why.ToString();
        }

        static string Cell(in GridOverlay world, int x, int y)
        {
            var tile = Main.tile[x, y];
            string shape = tile.IsHalfBlock ? " 半砖" : tile.Slope != SlopeType.Solid ? " " + tile.Slope : "";
            string type = !tile.HasTile ? "无" : TileID.Search.ContainsId(tile.TileType) ? TileID.Search.GetName(tile.TileType) : tile.TileType.ToString();
            return $"({x},{y}){type}{shape}[{world[x, y].Flags}]";
        }

        static RopeSide SideOf(Player player, int ropeCol)
        {
            float offset = player.position.X - (ropeCol * NavUnits.TilePx + (NavUnits.TilePx - player.width) / 2f);
            float half = AnchorPose.RopeSideOffsetPx / 2f;
            return offset > half ? RopeSide.Right : offset < -half ? RopeSide.Left : RopeSide.Center;
        }

        // 执行器验收放置用。只能在主线程调
        public sealed class LiveWorld : IExecWorld
        {
            NavCell IExecWorld.CellAt(int x, int y) => NavSnapshot.CellAt(x, y);
        }
    }
}
