using System;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;
using XnaColor = Microsoft.Xna.Framework.Color;

namespace AiTerra
{
	// 地形判定的唯一出处。这里的函数只看世界、不改世界、不留状态:动作要问"这格能不能站""这里有没有岩浆"
	// 都来这儿问,不在各自文件里再推一遍,也不把坐标写死成常数。
	//
	// 分工:这里只【量】(多宽、头顶空几格、房子合不合法),【多少才够】由调用方传阈值。
	// 量法固定、阈值按任务给,所以地表小屋和地狱小屋用的是同一套判定。
	public static class Predicates
	{
		// ───────── 坐标口径 ─────────

		// 世界最外一圈不算数:列 1..maxTilesX-2、行 1..maxTilesY-2 才是能问的格子(全项目都按这个口径)
		public static bool InBounds(int x, int y)
			=> x >= 1 && x <= Main.maxTilesX - 2 && y >= 1 && y <= Main.maxTilesY - 2;

		// 像素 → 格:一律 (int) 截断,和原版一致
		static int ToCell(float px) => (int)(px / 16f);

		// 砌柱子用哪一列只看身体中心。跟 OriginCx(覆盖最多的那列)是两回事,
		// 横向对齐只能认这一个,两套判据混着用会你推我、我推你,死循环。
		public static int PillarCol(Player p) => ToCell(p.position.X + p.width / 2f);

		// 原版 TileID.Sets.IsATreeTrunk 那张表里【没有棕榈树 323】(11-08 读 IL 确认),
		// 只认那张表时海边棕榈 tb_chop 不砍、/bridge 撞上就停。原版 GetTreeBottom 是单独认 323 的,这里也补上
		public static bool IsTreeTrunk(int type) => type == TileID.PalmTree || TileID.Sets.IsATreeTrunk[type];

		// 碰撞箱占的列区间,右边缘往回收 1px:身子刚好贴着格边时右边那列其实没压到,
		// 多算一列就会在自己脚底下搭桥。
		public static (int left, int right) BodyCols(Player p)
			=> (ToCell(p.position.X), ToCell(p.position.X + p.width - 1f));
		public static (int left, int right) BodyCols(float px, float w) => (ToCell(px), ToCell(px + w - 1f));

		// 身子盖住的行区间。平地 3 行,站在半砖/斜坡上会变成 4 行
		public static (int top, int bottom) BodyRows(Player p)
			=> (ToCell(p.position.Y), ToCell(p.position.Y + p.height - 1f));

		// 这格和人的碰撞箱有没有重叠。重叠的格子什么都放不下(原版 Collision.EmptyTile 就是拿碰撞箱做矩形相交)。
		// 【不能拿 OriginCy±N 估】:半砖上脚往下沉 8px,身子从 3 行变成跨 4 行,OriginCy 也跟着降一行,
		// 估出来会漏头顶那行、多算脚下那行。现场:桥第一格和碰撞箱重合放不出来,跳开、落回半砖、又重合,卡死。
		public static bool BodyOverlaps(Player p, int x, int y)
		{
			float tileLeft = x * 16f, tileTop = y * 16f;
			return p is not null
				&& p.position.X < tileLeft + 16f && tileLeft < p.position.X + p.width
				&& p.position.Y < tileTop + 16f && tileTop < p.position.Y + p.height;
		}

		// 碰撞箱左右边各落在哪列,【不】收那 1px。问"他踩着哪几列"时要用这个:
		// 向导明明压着 3 列,BodyCols 只报 2 列,挖空以后他一滑就被第 3 列托住,永远掉不下去
		public static (int left, int right) TouchCols(float px, float w) => (ToCell(px), ToCell(px + w));

		// ───────── 单格:砖 ─────────

		// 界内且有砖时交出砖的种类。其它判定都从这里取,越界和空格一律当"没砖"
		static bool TileAt(int x, int y, out ushort kind)
		{
			kind = 0;
			if (InBounds(x, y))
			{
				Tile here = Main.tile[x, y];
				if (here.HasTile) { kind = here.TileType; return true; }
			}
			return false;
		}

		// 实心:tileSolid。注意平台(19)的 tileSolid 也是 true,所以平台在这里也算实心;树/藤/草有砖但不实心
		public static bool IsSolid(int x, int y) => TileAt(x, y, out ushort k) && Main.tileSolid[k];

		// 顶面能站的砖(平台、桌面一类)。IsSolid 分不出平台,只能看 tileSolidTop。
		// 平台能直接穿过(不必挖),但当桥面站不稳(得换成方块),两边都要先认出它
		public static bool IsPlatform(int x, int y) => TileAt(x, y, out ushort k) && Main.tileSolidTop[k];

		// 真正挡路、得挖的:实心而且不是平台。横在面前的平台走过去/跳上去就行,挖它白费工夫
		public static bool IsWall(int x, int y) => TileAt(x, y, out ushort k) && Main.tileSolid[k] && !Main.tileSolidTop[k];

		// 占着格子却既站不上去也放不进东西:树干、藤、草。放东西会报 occupied,桥面要是认它就会留个洞
		public static bool IsClutter(int x, int y) => TileAt(x, y, out ushort k) && !Main.tileSolid[k] && !Main.tileSolidTop[k];

		// 能踩在上面的:实心块或者平台
		public static bool IsGround(int x, int y) => TileAt(x, y, out ushort k) && (Main.tileSolid[k] || Main.tileSolidTop[k]);

		// 身子塞不塞得进去。液体照样算能进(能游能趟):"进不进得去"和"进去会不会死"分开问,
		// 混成一个问题岩浆湖就成了墙
		public static bool IsPassable(int x, int y) => !IsSolid(x, y) && InBounds(x, y);

		// 腐化/猩红直接用原版的集合判,不自己抄 ID
		public static bool EvilTile(int x, int y)
			=> TileAt(x, y, out ushort k) && (TileID.Sets.Corrupt[k] || TileID.Sets.Crimson[k]);

		// ───────── 单格:液体与空位 ─────────

		static byte LiquidAt(int x, int y) => InBounds(x, y) ? Main.tile[x, y].LiquidAmount : (byte)0;

		public static bool IsAnyLiquid(int x, int y) => LiquidAt(x, y) > 0;

		public static bool IsLava(int x, int y) => LiquidAt(x, y) > 0 && Main.tile[x, y].LiquidType == LiquidID.Lava;

		static bool Bare(Tile t) => t.WallType == 0 && !t.HasTile;

		// 彻底空着:没砖也没背景墙。树/草虽不挡路但占格子;背景墙不挡路,可房子盖进去就不算独立房间
		public static bool Vacant(int x, int y) => InBounds(x, y) && Bare(Main.tile[x, y]);

		// ───────── 站位与空间 ─────────

		// 人高 3 格:(x,y) 和它上面两格都塞得进,脚下 (x,y+1) 踩得住。
		// 宽度不在这里管(人 20px 会跨两列),那归 ClearWidth
		public static bool CanStand(int x, int y)
			=> InBounds(x, y) && IsGround(x, y + 1) && Headroom(x, y, 3) == 3;

		// 从 (x,y) 往上连续塞得进的行数,最多数到 cap,免得对着天空一直数
		public static int Headroom(int x, int y, int cap)
		{
			for (int n = 0; ; n++)
				if (n >= cap || !IsPassable(x, y - n)) return n;
		}

		// 第 row 行上包含 col 的、连续能站的列有多宽,runLeft 给出这一段的最左列。
		// 先往左最多扩 cap 列,再往右扩到整段跨度达到 cap 为止。只量不判"够不够"
		public static int ClearWidth(int col, int row, int cap, out int runLeft)
		{
			int lo = col, hi = col;
			bool any = CanStand(col, row);
			if (any)
			{
				for (int step = 0; step < cap && CanStand(lo - 1, row); step++) lo--;
				for (int span = col - lo; span < cap && CanStand(hi + 1, row); span++) hi++;
			}
			runLeft = lo;
			return any ? hi - lo + 1 : 0;
		}

		// 中心周围边长 2*radius+1 的方框里有没有岩浆(lavaOnly=false 时任何液体都算)。地狱干活全靠它
		public static bool NearHazard(int cx, int cy, int radius, bool lavaOnly = true)
		{
			bool Bad(int qx, int qy) => lavaOnly ? IsLava(qx, qy) : IsAnyLiquid(qx, qy);
			for (int qy = cy - radius; qy <= cy + radius; qy++)
				for (int qx = cx - radius; qx <= cx + radius; qx++)
					if (Bad(qx, qy)) return true;
			return false;
		}

		// ───────── 房址 ─────────

		static readonly XnaColor BoxTaken = new XnaColor(255, 60, 60) * 0.55f;
		static readonly XnaColor BoxFree = new XnaColor(60, 230, 90) * 0.28f;

		// 把框画进游戏:红=有东西占着,绿=空的。选址对不对看一眼比读坐标靠谱。
		// 键盘 H 和 /scan_house 都用这一份,画的判据必须和选址的 Vacant 是同一个。
		// dir<=0 表示房子往左盖,框也往左画,不然地狱那种往左的房子框和实际位置对不上。返回被占的格数
		public static int VisualizeBox(int cornerX, int cornerY, int cols, int rows, string caption, int ttlFrames = 3600, int dir = 1)
		{
			int step = dir > 0 ? 1 : -1;
			var paint = new List<(int, int, XnaColor)>();
			int taken = 0;
			for (int i = 0; i < cols; i++)
			{
				int px = cornerX + i * step;
				for (int j = 0; j < rows; j++)
				{
					int py = cornerY - j;
					bool occupied = !Vacant(px, py);
					if (occupied) taken++;
					paint.Add((px, py, occupied ? BoxTaken : BoxFree));
				}
			}
			PathVisSystem.SetTiles(paint, ttlFrames);
			PathVisSystem.SetLabels(new List<(int, int, string, XnaColor)> { (cornerX, cornerY, caption, XnaColor.White) }, ttlFrames);
			return taken;
		}

		// 每一列上下各找多少行。房子允许悬空,所以不是贴着地表找,就是在附近找一块空地方
		const int VertScan = 60;
		const int FlatVertScan = 200;

		// 房址周围这么远内不能有邪恶方块:贴着腐化盖,蔓延过来房子就作废了
		public const int EvilClearR = 100;

		// 只查扩大后框的四个角。腐化是成片的,r=100 时角落在片里就能判出来;逐格查每个候选要扫 22 万格
		public static bool EvilNearby(int cornerX, int cornerY, int cols, int rows, int margin)
		{
			int west = cornerX - margin, east = cornerX + cols - 1 + margin;
			int north = cornerY - rows + 1 - margin, south = cornerY + margin;
			return EvilTile(west, north) || EvilTile(east, north) || EvilTile(west, south) || EvilTile(east, south);
		}

		// 从 (x,y) 下面那格起往下找第一块地,途中每格都必须彻底空着。
		// 返回要搭的梯子格数(0=脚下就是地);超过 MaxLadder、出界或中途被占都返回 -1
		public const int MaxLadder = 20;
		public static int LadderLen(int x, int y)
		{
			for (int below = y + 1; below <= y + 1 + MaxLadder; below++)
			{
				if (!InBounds(x, below)) break;
				if (IsGround(x, below)) return below - y - 1;
				if (!Vacant(x, below)) break;
			}
			return -1;
		}

		// 脚下一直往下是不是岩浆。中间隔着实心就不算(那是踩在地上,不是悬在岩浆上)。
		// 先认岩浆再认实心:泡在岩浆里的砖也算岩浆。杀向导要用它:把他脚下挖开他才掉得进去
		public const int LavaProbeDepth = 30;
		public static bool LavaBelow(int x, int y)
		{
			int k = 1;
			while (k <= LavaProbeDepth)
			{
				int row = y + k++;
				if (IsLava(x, row)) return true;
				if (IsSolid(x, row)) return false;
			}
			return false;
		}

		// 从 origin 一圈圈往外的序列:origin, origin-1, origin+1, origin-2, origin+2 …
		// 先到先得,所以扫描交出来的总是离出发点最近的那个。radius<0 时一个都不给
		static IEnumerable<int> Outward(int origin, int radius)
		{
			if (radius < 0) yield break;
			yield return origin;
			for (int d = 1; d <= radius; d++)
			{
				yield return origin - d;
				yield return origin + d;
			}
		}

		// 以 (x,y) 为左下角,往右 cols 列、往上 rows 行全都彻底空着
		static bool BoxVacant(int x, int y, int cols, int rows)
		{
			for (int c = x; c < x + cols; c++)
				for (int r = y; r > y - rows; r--)
					if (!Vacant(c, r)) return false;
			return true;
		}

		// 一个候选房址合不合格。便宜的先判,邪恶方块要看很大一片,放最后
		static bool HouseSiteOk(int x, int y, int cols, int rows, bool needLadder, bool needLava)
		{
			// 房子可以悬空,平台梯从下面的地一路搭上来:那一列要能搭(<=20 格、全空、底下是地)
			if (needLadder && LadderLen(x, y) < 0) return false;
			if (!BoxVacant(x, y, cols, rows)) return false;
			// 整排底下都得是岩浆:肉山那套要把向导从房里捅下去
			if (needLava && Enumerable.Range(x, Math.Max(0, cols)).Any(c => !LavaBelow(c, y))) return false;
			return !EvilNearby(x, y, cols, rows, EvilClearR);
		}

		// 找最近的房址。站点=左下角,往右 cols 列、往上 rows 行(含自己)全空。
		// needLadder=false:地狱起点是悬空的,底下多半是岩浆,要求梯子就一个都选不出(落脚点是人造的)。
		// needLava=true:整排底下都要是岩浆
		public static bool ScanHouse(int originX, int originY, int cols, int rows, int radius,
			out int siteX, out int siteY, out int tried, bool needLadder = true, bool needLava = false)
		{
			tried = 0;
			siteX = siteY = -1;
			foreach (int x in Outward(originX, radius))
			{
				if (x < 1 || x + cols >= Main.maxTilesX - 1) continue;
				// 同一列里由近到远试各个高度
				foreach (int y in Outward(originY, VertScan))
				{
					bool inside = InBounds(x, y) && InBounds(x + cols - 1, y - rows + 1);
					if (!inside) continue;
					tried++;
					if (!HouseSiteOk(x, y, cols, rows, needLadder, needLava)) continue;
					(siteX, siteY) = (x, y);
					return true;
				}
			}
			return false;
		}

		// 第 y 行从 x 起能不能铺开 cols 宽、rows 高的一块平地,能的话 left 给出这块地的最左列
		static bool FlatSiteAt(int x, int y, int cols, int rows, int hazardR, out int left)
		{
			left = x;
			if (!CanStand(x, y)) return false;
			if (ClearWidth(x, y, cols + 4, out left) < cols) return false;
			// 头顶空间要整段都够,不能只看探测的那一列
			for (int c = left; c < left + cols; c++)
				if (Headroom(c, y, rows) < rows) return false;
			return hazardR <= 0 || !NearHazard(left + cols / 2, y, hazardR);
		}

		public static bool ScanFlat(int originX, int originY, int cols, int rows, int hazardR, int radius,
			out int siteX, out int siteY, out int tried)
		{
			tried = 0;
			siteX = siteY = -1;
			foreach (int x in Outward(originX, radius))
			{
				if (x < 1 || x >= Main.maxTilesX - 1) continue;
				foreach (int y in Outward(originY, FlatVertScan))
				{
					if (!InBounds(x, y)) continue;
					tried++;
					if (!FlatSiteAt(x, y, cols, rows, hazardR, out int left)) continue;
					(siteX, siteY) = (left, y);
					return true;
				}
			}
			return false;
		}

		// ───────── 房间合法性(用原版判定) ─────────

		// 原版缺什么就报什么:"NPC 没入住"不算诊断,"缺门"才算。原版的 roomDoor/roomTable 是私有的,
		// 只能从公开的 houseTile[](StartRoomCheck 扫过的砖)反推。
		static readonly string[] Needs = { "door", "table", "chair", "torch" };

		// 每次现取:模组加家具会把这几张表整张换掉,缓存数组引用会漏掉模组家具
		static int[] NeedKinds(int i) => i switch
		{
			0 => TileID.Sets.RoomNeeds.CountsAsDoor,
			1 => TileID.Sets.RoomNeeds.CountsAsTable,
			2 => TileID.Sets.RoomNeeds.CountsAsChair,
			_ => TileID.Sets.RoomNeeds.CountsAsTorch,
		};

		static bool RoomHas(int need)
		{
			bool[] seen = WorldGen.houseTile;
			foreach (int kind in NeedKinds(need))
				if ((uint)kind < (uint)seen.Length && seen[kind]) return true;
			return false;
		}

		// 传房间【内部】一格。不合法时 why = 原版的失败原因,或者第一样缺的东西(door/table/chair/torch)
		public static bool RoomLegal(int x, int y, out string why)
		{
			if (!WorldGen.StartRoomCheck(x, y))
			{
				why = WorldGen.roomCheckFailureReason.ToString();
				return false;
			}
			int miss = Enumerable.Range(0, Needs.Length).FirstOrDefault(i => !RoomHas(i), -1);
			why = miss < 0 ? "" : Needs[miss];
			return miss < 0;
		}

		static string J(bool b) => b ? "true" : "false";

		public static string RoomJson(int x, int y)
		{
			bool shapeOk = WorldGen.StartRoomCheck(x, y);
			var has = new bool[Needs.Length];
			for (int i = 0; i < has.Length; i++) has[i] = shapeOk && RoomHas(i);
			bool legal = shapeOk && has.All(b => b);
			string hasObj = string.Join(",", Needs.Select((n, i) => $"\"{n}\":{J(has[i])}"));
			string missing = string.Join(",", Needs.Where((n, i) => shapeOk && !has[i]).Select(n => $"\"{n}\""));
			return $"{{\"legal\":{J(legal)},\"shape_ok\":{J(shapeOk)},\"reason\":\"{WorldGen.roomCheckFailureReason}\""
				+ $",\"has\":{{{hasObj}}},\"missing\":[{missing}],\"tiles\":{WorldGen.numRoomTiles}"
				+ $",\"bounds\":[{WorldGen.roomX1},{WorldGen.roomY1},{WorldGen.roomX2},{WorldGen.roomY2}]}}";
		}

		// ───────── 物品 ─────────

		static int StackOf(Item it, int id) => it != null && !it.IsAir && it.type == id ? it.stack : 0;

		static int StacksIn(Item[] items, int id) => items?.Sum(it => StackOf(it, id)) ?? 0;

		// 背包(快捷栏+主背包,0..57)里某物品一共几个。【鼠标上拎着的也算】:放置/合成途中东西会挂在
		// Main.mouseItem 上,不在 inventory 里。只数背包会少一个,就以为够了不再补合成,摆到最后一张报 no_item
		// (当年"合成报成功却只出 2 张桌子"就是这个)
		public static int Have(int id)
		{
			Player me = Main.LocalPlayer;
			if (me == null || id < 0) return 0;
			int total = StackOf(Main.mouseItem, id);
			int slots = Math.Min(58, me.inventory.Length);
			for (int s = 0; s < slots; s++) total += StackOf(me.inventory[s], id);
			return total;
		}

		// /have 的完整回答(11-28 大师第六天:克2 查 3458 回 0,紧接着背包第 13 格出现日耀碎片×52)。
		// 查日志发现当时碎片还躺在日耀柱那儿的地上,后来路过被原版拾取吸进来,have=0 本身没错。
		// 为了一眼看清"东西在哪":have 口径不变(背包 0~57 + 鼠标),另外报背包里哪几格、虚空袋、宠物、
		// 存过的箱子(StashLedger)、本机知道的地上掉落物和最近那堆。要在主线程调(StashLedger 会顺手划掉拆掉的箱子)
		public static string HaveJson(int id, int want)
		{
			Player me = Main.LocalPlayer;
			int has = Have(id);
			var slots = new List<int>();
			int inVoid = 0, inPet = 0, inChests = 0, onGround = 0;
			int nearD = int.MaxValue, nearX = 0, nearY = 0, nearN = 0;
			if (me is not null)
			{
				int n = Math.Min(58, me.inventory.Length);
				for (int s = 0; s < n; s++)
					if (StackOf(me.inventory[s], id) > 0) slots.Add(s);
				inVoid = StacksIn(me.bank4?.item, id);
				inPet = StacksIn(me.bank?.item, id);
				inChests = StashLedger.CountInChests(me, id);
				int cx = ToCell(me.Center.X), cy = ToCell(me.Center.Y);
				foreach (Item gi in Main.item.Take(Main.maxItems))
				{
					if (gi == null || !gi.active || StackOf(gi, id) == 0) continue;
					onGround += gi.stack;
					int gx = ToCell(gi.Center.X), gy = ToCell(gi.Center.Y);
					int d = Math.Max(Math.Abs(gx - cx), Math.Abs(gy - cy));
					if (d >= nearD) continue;
					(nearD, nearX, nearY, nearN) = (d, gx, gy, gi.stack);
				}
			}
			string name = id > 0 && id < Terraria.ModLoader.ItemLoader.ItemCount ? Lang.GetItemNameValue(id) : "";
			string hint = "";
			if (has == 0)
			{
				var where = new List<string>();
				if (inVoid > 0) where.Add($"虚空袋里 {inVoid} 个(/void_bag withdraw)");
				if (inPet > 0) where.Add($"宠物里 {inPet} 个(/pet_bank withdraw)");
				if (inChests > 0) where.Add($"存过的箱子里 {inChests} 个(/stash_take)");
				if (onGround > 0) where.Add($"地上 {onGround} 个,最近一堆 {nearN} 个在 ({nearX},{nearY}) 离你 {nearD} 格(走过去自动捡,或 /loot_go)");
				hint = where.Count > 0 ? "背包里没有;" + string.Join(";", where) : "背包、虚空袋、宠物、存过的箱子、地上(本机知道的)都没有";
			}
			var json = new StringBuilder(256);
			json.Append($"{{\"id\":{id},\"name\":\"{HttpServerSystem.JsonEscPublic(name)}\"");
			json.Append($",\"have\":{has},\"want\":{want},\"enough\":{J(has >= want)}");
			json.Append($",\"slots\":[{string.Join(",", slots)}]");
			json.Append($",\"in_void_bag\":{inVoid},\"in_pet\":{inPet},\"in_chests\":{inChests},\"on_ground\":{onGround}");
			if (onGround > 0) json.Append($",\"nearest_ground\":{{\"x\":{nearX},\"y\":{nearY},\"stack\":{nearN},\"dist\":{nearD}}}");
			if (hint.Length > 0) json.Append($",\"hint\":\"{HttpServerSystem.JsonEscPublic(hint)}\"");
			json.Append('}');
			return json.ToString();
		}

		// ───────── NPC / 单格诊断 ─────────

		// JSON 字符串里只需要转义反斜杠和双引号(NPC 名字)
		static string Esc(string raw)
			=> string.IsNullOrEmpty(raw) ? "" : string.Concat(raw.Select(c => c == '\\' || c == '"' ? "\\" + c : c.ToString()));

		// 按类型找 NPC 在哪(type<0 = 全部活着的)。等商人来、挖向导脚下那格都要先知道某个 NPC 的位置
		public static string NpcJson(int type)
		{
			var rows = new List<string>();
			for (int slot = 0; slot < Main.maxNPCs; slot++)
			{
				NPC n = Main.npc[slot];
				bool wanted = n is { active: true } && (type < 0 || n.type == type);
				if (!wanted) continue;
				string nm = Esc(n.FullName ?? n.TypeName ?? "");
				rows.Add($"{{\"idx\":{slot},\"type\":{n.type},\"name\":\"{nm}\",\"town\":{J(n.townNPC)}"
					+ $",\"cell\":[{ToCell(n.Center.X)},{ToCell(n.Center.Y)}],\"home\":[{n.homeTileX},{n.homeTileY}],\"life\":{n.life}}}");
			}
			return "{\"npcs\":[" + string.Join(",", rows) + "]}";
		}

		// 一格的全部几何判定一次给齐,问"为什么站不了"时拿到的是原因而不是一个光秃秃的 false
		public static string CellJson(int x, int y, int widthCap, int headCap)
		{
			int run = ClearWidth(x, y, widthCap, out int runLeft);
			return $"{{\"cell\":[{x},{y}],\"can_stand\":{J(CanStand(x, y))},\"ground_below\":{J(IsGround(x, y + 1))}"
				+ $",\"solid\":{J(IsSolid(x, y))},\"headroom\":{Headroom(x, y, headCap)},\"clear_width\":{run},\"run_left\":{runLeft}"
				+ $",\"lava\":{J(IsLava(x, y))},\"liquid\":{J(IsAnyLiquid(x, y))},\"furniture\":{J(FurnitureInBody(x, y))}}}";
		}

		// 身子那三格(y, y-1, y-2)里有没有家具(多格物件、桌面这种顶面能站的)。CanStand 故意不看这个:
		// 桌面会把人托高一格,stand 模式要的"脚在这格"永远对不上,人在目标点原地跳。
		// 只当 /can_stand 的附加字段给上层挑落脚点,不改 CanStand(规划器和盖房都靠它)
		public static bool FurnitureInBody(int x, int y)
		{
			for (int yy = y; yy > y - 3; yy--)
			{
				if ((uint)x >= (uint)Main.maxTilesX || (uint)yy >= (uint)Main.maxTilesY) continue;
				Tile t = Main.tile[x, yy];
				if (t.HasTile && Furniture(t)) return true;
			}
			return false;
		}

		static bool Furniture(Tile t)
		{
			ushort k = t.TileType;
			// 平台、可割的草花、火把:人可以和它们叠着站
			if (TileID.Sets.Platforms[k] || Main.tileCut[k] || k == TileID.Torches) return false;
			return Main.tileSolidTop[k] || TileObjectData.GetTileData(t) != null;
		}
	}
}
