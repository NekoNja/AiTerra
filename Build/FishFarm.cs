using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;

namespace AiTerra
{
	// 渔场:一个空心方块,内部 18 宽 20 高,下面 17 行是水,水面那一行铺平台,上面 3 行站人。
	//
	//   (x,y) 是左墙在平台那一行的格,平台行和地面齐平,两边的门都开在地面高度
	//   内部列 x+1..x+18,内部行 y-3..y+16;外壳列 x 和 x+19,外壳行 y-4 和 y+17
	//   水下还有两层整行的平台,掉下去在哪都能一层层跳上来(PoolClimb)
	//
	// 蓝图、打断、外壳替换都在 Blueprints.cs。
	// 【人站在坑外】,开 30 格长手臂隔空挖和放(Concessions.LongArm)。下坑的话爬出来要垫脚,
	// 垫的东西又得清,而且 17 行深够不着上下
	public static class FishFarm
	{
		static Blueprint _plan;

		// 只算渔场。平台下面是深水,FallGuard 要分清
		public static bool Protects(int x, int y) => Blueprints.Of(Blueprints.Farm).Any(b => b.Covers(x, y));

		public static void Forget()
		{
			Stop();
			Blueprints.Forget(Blueprints.Farm);
		}

		public static bool InPool(int col, int row) =>
			Blueprints.Of(Blueprints.Farm).Any(b => col >= b.X + 1 && col <= b.X + InnerW && row >= b.Y && row < b.Y + WaterRows);

		enum Ph { Idle, Clear, Shell, Deck, Under, Chair, Door, FarDoor, Water, Done }

		const string Owner = "fishfarm";
		public const int InnerW = 18, AirRows = 3, WaterRows = 17;
		// 水下平台隔多少行一层
		const int LayerGap = 6, UnderLayers = 2;
		// 水满到这么多格算完。原版 300 格以上不打折,留一点余量
		const float FullVolume = 304f;
		// 这么近以内一格格细看,再远就全世界找
		const int WaterSearchCells = 120;
		// 打水不用大水池,小到这样才不去。钓鱼才要 75 格
		const int MinSource = 8;
		// 倒水时站在椅子旁边这么多格
		const int PourOffset = 3;
		// 水量到这么多就算这格满了,往上一格倒
		const int PourBelow = 128;
		const int MaxWalks = 6;

		static Ph _ph = Ph.Idle;
		static int _x, _y, _chairCol, _walks;
		static (int x, int y) _stand;
		static bool _returning, _scooping;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;

		static int Left => _x + 1;
		static int Right => _x + InnerW;
		static int FarWall => _x + InnerW + 1;
		static int Top => _y - AirRows;
		static int Bottom => _y + WaterRows - 1;
		static int ChairRow => _y - 1;

		// 不给坐标时有没做完的蓝图就接着做,没有才在脚边新开一个。给了做完的渔场的坐标就按现在的蓝图再核对一遍
		// 【无限水点】(主播 11-14 在测试渔场屋顶加的小隔间):屋顶上一格被墙围住的水 + 它左上那格空气,拿水桶反复点那格空气,
		// 桶满空来回变,渔场里的水每点一下 +1 格(实测 106→114,8 下)。不用跑去打水。
		// 存在蓝图的 Size/Count 里(渔场原来不用这两个),跟着存盘和联机同步。0 = 没有
		// 主播 11-14 测下来:每 30 秒 2 秒间隔 +4、1 秒 +8、0.75 秒 +10、0.5 秒 +15,定 0.5 秒。/fish_farm {"gap":帧数} 可调
		public static int SourceGapTicks = 30;
		// 【蜂蜜池】(11-15 主播:"可以创建一个新的池塘,可以外接到任意晶塔房+水池,只需要把倒水间隔变为1秒并且灌装蜂蜜即可")。
		// 同一个渔场结构、同一个无限点,灌的液体换成蜂蜜(蜂蜜桶),点击间隔 1 秒。新开工看参数,接着做看渔场里已有的液体
		static int _liquid = LiquidID.Water;
		public const int HoneyGapTicks = 60;
		static int Gap => _liquid == LiquidID.Honey ? HoneyGapTicks : SourceGapTicks;
		static int FullBucket => _liquid == LiquidID.Honey ? ItemID.HoneyBucket : ItemID.WaterBucket;
		public static bool IsHoney => _liquid == LiquidID.Honey;
		// 两下之间最少隔这么久(手上动作做完);空桶时那格剩水不超过这么多就马上舀
		const int MinUseGap = 20, ScoopBelow = 100;

		// 空桶起步舀哪一格:无限水点旁边 3 格内的水(屋顶那格存水),没有就渔场里手够得着的水
		static (int x, int y)? PrimeCell(Player p, (int x, int y) src)
		{
			var corner = Main.tile[src.x + 1, src.y + 1];
			if (corner.LiquidAmount > 0 && corner.LiquidType == _liquid) return (src.x + 1, src.y + 1);
			for (int r = 1; r <= 3; r++)
				for (int dx = -r; dx <= r; dx++)
					for (int dy = -r; dy <= r; dy++)
					{
						int x = src.x + dx, y = src.y + dy;
						if (!Predicates.InBounds(x, y) || Inside(x, y)) continue;
						var t = Main.tile[x, y];
						if (t.LiquidAmount >= 128 && t.LiquidType == _liquid) return (x, y);
					}
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			for (int y = cy; y <= cy + SiteWork.ArmCells; y++)
				for (int d = 0; d <= SiteWork.ArmCells; d++)
					foreach (int x in new[] { cx - d, cx + d })
					{
						if (x < Left || x > Right || y < _y || y > Bottom || !Predicates.InBounds(x, y)) continue;
						var t = Main.tile[x, y];
						if (t.LiquidAmount >= 128 && t.LiquidType == _liquid) return (x, y);
					}
			return null;
		}
		static uint _lastSourceUse;
		static (int x, int y)? Source => _plan != null && _plan.Size > 0 && _plan.Count > 0 ? (_plan.Size, _plan.Count) : null;

		// attach:渔场右墙就是晶塔房左墙(/pylon_farm),查重叠时让开那一列
		static int _otherWater;
		static bool _attach, _attachRight;
		public static bool Start(int? x, int? y, int seconds, out string why, int? srcX = null, int? srcY = null, bool attach = false, int liquid = -1, bool attachRight = false)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			Stop();
			_attach = attach; _attachRight = attachRight;
			_liquid = liquid >= 0 ? liquid : LiquidID.Water;

			var plan = Blueprints.Find(Blueprints.Farm, x, y);
			// 只给了无限水点、没给坐标:记到最近那个渔场上
			if (plan == null && x == null && srcX != null) plan = Blueprints.Of(Blueprints.Farm)
				.OrderBy(b => System.Math.Abs(b.X - srcX.Value) + System.Math.Abs(b.Y - (srcY ?? 0))).FirstOrDefault();
			if (plan != null && srcX is int sx0 && srcY is int sy0)
			{
				plan.Size = sx0; plan.Count = sy0;
				DiagLog.Write($"[farm] 记下无限水点 ({sx0},{sy0})");
			}
			bool resume = plan != null;
			if (!resume)
			{
				int left = x ?? ActExecutor.OriginCx(p) + 3, row = y ?? ActExecutor.OriginCy(p) + 1;
				// 新建的都是新版模板(自带无限水点,见 ShellCells):点击格(左墙+9,平台-6)记进 Size/Count,蓝图上沿到隔间顶(平台-7)
				plan = new Blueprint
				{
					Kind = Blueprints.Farm, X = left, Y = row, StandX = ActExecutor.OriginCx(p), StandY = ActExecutor.OriginCy(p),
					Left = left, Right = left + InnerW + 1, Top = row - 7, Bottom = row + WaterRows,
					Size = left + 9, Count = row - 6
				};
			}

			_x = plan.X; _y = plan.Y;
			// 接着做、没给液体:看池里已经有的是水还是蜂蜜
			if (resume && liquid < 0)
			{
				int honey = 0, water = 0;
				for (int hx = plan.X + 1; hx <= plan.X + InnerW; hx++)
					for (int hy = plan.Y; hy < plan.Y + WaterRows; hy++)
					{
						var ht = Main.tile[hx, hy];
						if (ht.LiquidAmount == 0) continue;
						if (ht.LiquidType == LiquidID.Honey) honey++; else if (ht.LiquidType == LiquidID.Water) water++;
					}
				if (honey > water) _liquid = LiquidID.Honey;
			}
			_chairCol = _x + InnerW / 2;
			_stand = (plan.StandX, plan.StandY);
			if (!Predicates.InBounds(_x - 2, _y - 6) || !Predicates.InBounds(_x + InnerW + 3, _y + WaterRows + 2)) { why = "out_of_world"; return false; }

			// 11-30 传奇档第 10 条:外壳一格都贴不上(工地四周、下面全是空的)就别开工,直接说先垫哪
			why = (resume ? null : SiteProblem(p)) ?? FoundationProblem() ?? Missing(p);
			if (why.Length > 0) return false;

			if (!resume) Blueprints.Add(plan);
			plan.Finished = false;
			_plan = plan;
			_walks = 0;
			_autoRetries = 0;
			_returning = _scooping = false;
			_emptied.Clear(); _lastDig = (-1, -1); _sandDug = 0; _sandInSite = 0;
			for (int sx2 = _x; sx2 <= FarWall; sx2++)
				for (int sy2 = _y - 7; sy2 <= Bottom; sy2++)
					if ((Inside(sx2, sy2) || TemplateAir().Contains((sx2, sy2))) && Main.tile[sx2, sy2].HasTile && TileID.Sets.Falling[Main.tile[sx2, sy2].TileType]) _sandInSite++;
			var (fallN, fallCol, fallWorst) = FallingRisk();
			if (fallN > 0) DiagLog.Write($"[farm] 注意:工地和上面有 {fallN} 格会塌的沙/泥沙(最多的一列 {fallCol} 有 {fallWorst} 格),清场时同一格被填回 {RefillMax} 次就报 sand_refill");
			SiteWork.Begin(seconds);
			Concessions.LongArmBegin();
			Outcome = "running";
			Reason = "";
			Recheck(p);
			DiagLog.Write($"[farm] {(resume ? "接着做" : "开工")} ({_x},{_y}) 站在{_stand} 相位{_ph}");
			return true;
		}

		// 走回蓝图定下的站位。隔空施工都从这里够
		static void GoBack(Player p)
		{
			_returning = SiteWork.Away(p, _stand.x, _stand.y);
			if (_returning) Walk(_stand.x, _stand.y);
		}

		// 走之前把手还回去。寻路搭平台也要这只手,拿不到就在原地一直跳(水桶阶段走不回来)
		static void Walk(int x, int y)
		{
			AxisLock.Release(Owner);
			RecedingNav.Start(x, y, RecedingNav.Mode.Stand);
		}

		public static void Stop(string why = "外部叫停")
		{
			if (IsRunning) Finish("stopped", why);
		}

		static void DropTools()
		{
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			if (PlaceAction.IsRunning) PlaceAction.Stop();
			if (RecedingNav.Active) RecedingNav.Stop();
			AxisLock.Release(Owner);
		}

		static void Finish(string outcome, string reason)
		{
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			if (PlaceAction.IsRunning) PlaceAction.Stop();
			AxisLock.Release(Owner);
			Concessions.LongArmEnd();
			if (_plan != null && outcome == "done") _plan.Finished = true;
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			DiagLog.Write($"[farm] 结束 {outcome} {reason} 水{Volume():0}格");
		}

		// 人要站在方块外面,所有格都够得着。箱子不拆,让调用方换地方;树由 Clear 砍掉
		static string SiteProblem(Player p)
		{
			_otherWater = 0;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			if (cx >= _x - 1 && cx <= _x + InnerW + 2 && cy >= _y - AirRows - 1 && cy <= _y + WaterRows) return "stand_outside_site";
			if (System.Math.Abs(cx - (_x + InnerW / 2)) > SiteWork.ArmCells - InnerW / 2 - 1) return "too_far_from_site";
			if (Blueprints.ShaftClash(_x, _y - 7, FarWall, Bottom + 1) is { Length: > 0 } shaft) return shaft;
			if (Blueprints.Overlaps(_attachRight ? _x + 1 : _x, _y - 7, _attach ? FarWall - 1 : FarWall, Bottom + 1)) return "overlaps_blueprint";
			for (int x = _x; x <= FarWall; x++)
				for (int y = _y - 7; y <= _y + WaterRows; y++)   // 新版模板屋顶到平台上 7 行
				{
					var t = Main.tile[x, y];
					// 蜂蜜池工地里有几格天然水不碍事(沉在池底,浮标落在上面的蜂蜜里),8 格以内不拦;岩浆一格都不行
					if (t.LiquidAmount > 0 && t.LiquidType != _liquid && !(_liquid == LiquidID.Honey && t.LiquidType == LiquidID.Water && ++_otherWater <= 8)) return $"liquid_in_site_{x}_{y}";
					if (!t.HasTile) continue;
					if (Main.tileContainer[t.TileType]) return $"chest_in_site_{x}_{y}";
					// 树和树根下面那格现在挖不动,树砍了就能挖
					if (Main.tileAxe[t.TileType] || Main.tileAxe[Main.tile[x, y - 1].TileType]) continue;
					if (Inside(x, y) && !Expected(x, y) && DigTable.CostFrames(x, y) >= DigTable.Unmineable) return $"too_hard_{x}_{y}";
				}
			return null;
		}

		// 【地基预检】(11-30 传奇档第 10 条:鱼在主播 6 格宽的高空平台上建渔场,下面是虚空,连着 20 次 rejected_no_anchor_hint「贴不住」,
		// 最后报 failed(补不上 (3214,209)),不说该怎么办;克在旁边 preview 也没报)。
		// 方块要贴着东西才放得下(原版:上下左右有方块/平台/绳,或者背后有墙)。外壳是一整圈连着的,只要有一格贴得上就能一格接一格砌完
		// (SiteWork.Replace 先挑贴得上的格);一格都贴不上就永远砌不起来。清场会挖掉的工地内部不算能贴的东西(水下那几层平台除外)
		static string FoundationProblem()
		{
			int top = _y - 5, bottom = _y + WaterRows;
			bool cleared(int x, int y) => x >= Left && x <= Right && y > top && y < bottom && !(IsLayer(x, y) && IsPlatform(x, y));
			bool holds(int x, int y)
			{
				if (!Predicates.InBounds(x, y) || cleared(x, y)) return false;
				var t = Main.tile[x, y];
				return t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType] || Main.tileRope[t.TileType]);
			}
			var ring = new List<(int x, int y)>();
			for (int y = top; y <= bottom; y++) { ring.Add((_x, y)); ring.Add((FarWall, y)); }
			for (int x = Left; x <= Right; x++) { ring.Add((x, top)); ring.Add((x, bottom)); }
			foreach (var (x, y) in ring)
			{
				if (!Predicates.InBounds(x, y)) continue;
				if (holds(x, y) || Main.tile[x, y].WallType > 0) return null;
				if (holds(x - 1, y) || holds(x + 1, y) || holds(x, y - 1) || holds(x, y + 1)) return null;
			}
			// 一格都贴不上:找离外壳最近的能贴的东西,告诉从哪接过来
			(int x, int y)? near = null;
			int best = int.MaxValue;
			const int Look = 30;
			for (int x = _x - Look; x <= FarWall + Look; x++)
				for (int y = top - Look; y <= bottom + Look; y++)
				{
					if (x >= _x && x <= FarWall && y >= top && y <= bottom) continue;
					if (!holds(x, y)) continue;
					int dx = x < _x ? _x - x : x > FarWall ? x - FarWall : 0, dy = y < top ? top - y : y > bottom ? y - bottom : 0;
					if (dx + dy < best) { best = dx + dy; near = (x, y); }
				}
			int w = FarWall - _x + 1;
			string tail = near is { } n
				? $";离工地最近能贴的东西在 ({n.x},{n.y}),离外壳 {best} 格:从那儿垫一排方块接到工地边上,或者先在第 {bottom} 行 x {_x}~{FarWall} 垫 {w} 格地基(从 ({n.x},{n.y}) 那边接过来)"
				: $";{Look} 格内都是空的:先在第 {bottom} 行 x {_x}~{FarWall} 垫 {w} 格地基(要从有方块/平台的地方一格格接过去),或者换到贴着地面/平台的地方建";
			return $"foundation_missing: 工地下面和四周都是空的,渔场外壳(x {_x}~{FarWall}、行 {top}~{bottom})一格都贴不上,方块放不上去" + tail;
		}

		// 还缺什么一次报全,调用方备齐了再来
		static string Missing(Player p)
		{
			var lack = new List<string>();
			if (ClearWay.PickSlot(p) < 0) lack.Add("镐");
			if (SiteWork.TreeIn(_x, Top - 1, FarWall, Bottom + 1) != null && SiteWork.AxeSlot(p) < 0) lack.Add("斧子");
			int platforms = DeckCells().Concat(UnderCells()).Count(c => !IsPlatform(c.x, c.y));
			if (SiteWork.Count(p, SiteWork.IsPlatformItem) < platforms) lack.Add($"平台x{platforms}");
			if (!Main.tile[_chairCol, ChairRow].HasTile && SiteWork.Count(p, it => it.createTile == TileID.Chairs) < 1) lack.Add("椅子");
			int doors = new[] { _x, FarWall }.Count(c => !IsDoor(c, _y - 2));
			if (SiteWork.Count(p, it => it.createTile == TileID.ClosedDoor) < doors) lack.Add($"门x{doors}");
			int shell = ShellCells().Count(c => !SiteWork.Sound(c.x, c.y));
			if (SiteWork.Count(p, SiteWork.IsBlock) < shell) lack.Add($"方块x{shell}");
			if (Volume() < FullVolume && (_liquid != LiquidID.Water || Slot(p, ItemID.BottomlessBucket) < 0) && Slot(p, ItemID.EmptyBucket) < 0 && Slot(p, FullBucket) < 0) lack.Add(_liquid == LiquidID.Honey ? "蜂蜜桶" : "水桶");
			if (ThrowItems.FreeSlots() < SiteWork.MinFreeSlots) lack.Add($"背包空格x{SiteWork.MinFreeSlots}(先 tb_stash)");
			return lack.Count == 0 ? "" : "缺 " + string.Join("、", lack);
		}

		static int Slot(Player p, int type) => SiteWork.Slot(p, it => it.type == type);

		static bool Inside(int x, int y) => (x >= Left && x <= Right && y >= Top && y <= Bottom) || InDoor(x, y);

		// 屋顶要贴着东西才放得下,两面墙都留门洞就悬空了。对面的门洞先砌实,屋顶铺完才开(FarDoor)
		static bool InDoor(int x, int y) => (x == _x || (x == FarWall && IsDoor(FarWall, _y - 2))) && y >= Top && y < _y;

		static bool IsPlatform(int x, int y) => Main.tile[x, y].HasTile && TileID.Sets.Platforms[Main.tile[x, y].TileType];

		static bool IsDoor(int x, int y) => Main.tile[x, y].HasTile && Main.tile[x, y].TileType is TileID.ClosedDoor or TileID.OpenDoor;

		static IEnumerable<(int x, int y)> DeckCells() => Enumerable.Range(Left, InnerW).Select(c => (c, _y));

		static IEnumerable<(int x, int y)> UnderCells() => Enumerable.Range(1, UnderLayers)
			.SelectMany(n => Enumerable.Range(Left, InnerW).Select(c => (c, _y + n * LayerGap)));

		static bool IsLayer(int x, int y) => x >= Left && x <= Right && y >= _y && (y - _y) % LayerGap == 0 && (y - _y) / LayerGap <= UnderLayers;

		// 这一格本来就该有东西:平台那几层、椅子、门。门有人走过时开着,类型不同,还多占旁边一列
		static bool Expected(int x, int y)
		{
			var t = Main.tile[x, y];
			if (IsLayer(x, y)) return IsPlatform(x, y);
			if (x == _chairCol && (y == ChairRow || y == ChairRow - 1)) return t.TileType == TileID.Chairs;
			return (InDoor(x, y) && t.TileType == TileID.ClosedDoor) || (y >= Top && y < _y && t.TileType == TileID.OpenDoor);
		}

		// 外壳,脚下到头顶,一圈。门洞留空,门的上下两格要实心
		static IEnumerable<(int x, int y)> ShellCells()
		{
			for (int y = _y + WaterRows; y >= _y - AirRows - 1; y--)
			{
				if (!InDoor(_x, y)) yield return (_x, y);
				if (!InDoor(FarWall, y)) yield return (FarWall, y);
			}
			for (int x = Left; x <= Right; x++) yield return (x, _y + WaterRows);
			// 【新版渔场模板,自带无限水】(11-15 主播:"能把这个新版渔场做成模板吗",照 Test2 (3462,354) 主播手改的屋顶):
			//   平台行 _y,左墙 _x,dx 是离左墙几列:
			//   _y-7  dx7~11 方块(隔间顶)
			//   _y-6  dx7、dx11 方块;dx8~10 空气,dx9 是点击格(无限水点 = Source)
			//   _y-5  新屋顶:dx0~19 方块,dx8 留口子让水流进渔场,dx10 是存水格(三面围住)
			//   _y-4  原来的屋顶这行拆开,只留 dx9~11 托住存水格
			// 满桶倒在点击格,一部分流进存水格、一部分从口子流进渔场,趁点击格还剩一点空桶舀回来(1.4.4 舀半格给满桶),只要起步一桶水
			if (TemplateRoof)
			{
				// 顺序要让每块放下时都挨着已有的块:屋顶两段从两边墙顶接过来(dx9 先空着,它左右都是空),
				// 再从 dx11 往左挂下 -4 行三块,最后补 dx9;隔间立在屋顶上
				for (int dx = 0; dx <= 7; dx++) yield return (_x + dx, _y - 5);
				for (int dx = InnerW + 1; dx >= 11; dx--) yield return (_x + dx, _y - 5);
				for (int dx = 11; dx >= 9; dx--) yield return (_x + dx, _y - 4);
				yield return (_x + 9, _y - 5);
				yield return (_x + 7, _y - 6); yield return (_x + 11, _y - 6);
				for (int dx = 7; dx <= 11; dx++) yield return (_x + dx, _y - 7);
				yield break;
			}
			// 有无限水点(不是模板位置的,主播手改的屋顶,11-14:屋顶抬高一行、挖开一列让水流进来):不核对也不补,不然补墙会把水路堵死
			if (Source != null) yield break;
			for (int x = Left; x <= Right; x++) yield return (x, _y - AirRows - 1);
		}

		// 无限水点正好在模板位置(左墙+9,平台-6):屋顶按新版模板盖。新建的渔场都是这样
		static bool TemplateRoof => _plan != null && _plan.Size == _x + 9 && _plan.Count == _y - 6;

		// 模板屋顶里必须是空气的格:原来的屋顶行(除 dx9~11)、屋顶口子、隔间里三格
		static IEnumerable<(int x, int y)> TemplateAir()
		{
			if (!TemplateRoof) yield break;
			for (int dx = 1; dx <= InnerW; dx++) if (dx < 9 || dx > 11) yield return (_x + dx, _y - 4);
			yield return (_x + 8, _y - 5);
			for (int dx = 8; dx <= 10; dx++) yield return (_x + dx, _y - 6);
		}

		static float Volume()
		{
			float sum = 0f;
			for (int x = _x + 1; x <= _x + InnerW; x++)
				for (int y = _y; y <= _y + WaterRows - 1; y++)
					if (Main.tile[x, y].LiquidType is LiquidID.Water or LiquidID.Honey) sum += Main.tile[x, y].LiquidAmount / 255f;   // 蜂蜜池底下那几格天然水也算满
			return sum;
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }

			switch (SiteWork.Tick(p, DropTools))
			{
				case SiteWork.Beat.TimeUp: Finish("stopped", "time_up"); return;
				case SiteWork.Beat.Hold: return;
				case SiteWork.Beat.Recheck:
					Recheck(p);
					return;
			}

			if (RecedingNav.Active || ItemUseCoordinator.IsActive || PlaceAction.IsRunning || SiteWork.Swinging(p)) return;
			if (_returning)
			{
				_returning = false;
				if (SiteWork.Away(p, _stand.x, _stand.y) && !SiteWork.InArm(p, _x, Top - 1, FarWall, Bottom + 1)) { Finish("failed", $"回不到原位 {RecedingNav.LastStop}"); return; }
			}

			switch (_ph)
			{
				case Ph.Clear: Step(Clear(p), Ph.Shell); break;
				case Ph.Shell: Step(SiteWork.Replace(p, ShellCells()), Ph.Deck); break;
				case Ph.Deck: Step(SiteWork.Lay(p, DeckCells()), Ph.Under); break;
				case Ph.Under: Step(SiteWork.Lay(p, UnderCells()), Ph.Chair); break;
				case Ph.Chair: Fixture(p, _chairCol, ChairRow, TileID.Chairs, it => it.createTile == TileID.Chairs, Ph.Door); break;
				case Ph.Door: Fixture(p, _x, _y - 2, TileID.ClosedDoor, it => it.createTile == TileID.ClosedDoor, Ph.FarDoor); break;
				case Ph.FarDoor: FarDoor(p); break;
				case Ph.Water: Water(p); break;
			}
		}

		// 一步的结果:null 做完了进下一步,"" 动作发出去了等着,别的是失败原因
		static void Step(string step, Ph next)
		{
			if (step == null) Advance(next);
			else if (step.Length > 0)
			{
				// 【一格试满次数就整个失败】(11-13 联机直播空岛渔场:清场报"挖不掉 (4315,112)/(4310,115)/(4306,116)",
				// 每次手动重发都能往前推,因为重发会清零次数)。现在自己重来:清零次数、走回站位,最多 MaxAutoRetries 次
				if (_autoRetries < MaxAutoRetries && (step.StartsWith("挖不掉") || step.StartsWith("放不上") || step.StartsWith("砍不掉")))
				{
					_autoRetries++;
					DiagLog.Write($"[farm] {step},自己重来第{_autoRetries}次");
					AxisLock.Release(Owner);
					SiteWork.ClearTries();
					var p = Main.LocalPlayer;
					if (p != null && !OnDeck(p)) GoBack(p);
					return;
				}
				Finish("failed", step);
			}
		}

		static int _autoRetries;
		const int MaxAutoRetries = 5;

		// 【只算不开工】(11-13 直播:拿 /fish_farm 带坐标试位置看水量,站得近直接开了工,误开两个蓝图)。
		// {"x":..,"y":..,"preview":true}:蓝图位置、里面现成有多少水、站位/工地问题、还缺什么,不建蓝图不动人
		public static string PreviewJson(int? x, int? y)
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return "{\"ok\":false,\"error\":\"no_player\"}";
			int sx = _x, sy = _y, sc = _chairCol;
			try
			{
				var plan = Blueprints.Find(Blueprints.Farm, x, y);
				_x = plan?.X ?? x ?? ActExecutor.OriginCx(p) + 3;
				_y = plan?.Y ?? y ?? ActExecutor.OriginCy(p) + 1;
				_chairCol = _x + InnerW / 2;
				string site = plan != null ? "" : (SiteProblem(p) ?? "");
				// 11-30 第 10 条:预览也跑开工时同一个地基预检(以前克在 (3203,191) 预览没报,鱼开工连着 20 次贴不住)
				string foundation = FoundationProblem() ?? "";
				if (site.Length == 0) site = foundation;
				string miss = Missing(p);
				float vol = Volume();
				// 会塌的沙(11-23 克 bug 10):工地里和屋顶上面连着的沙/泥沙/雪泥,挖开会掉下来填回去
				var (fall, fallCol, fallWorst) = FallingRisk();
				var sb = new StringBuilder();
				sb.Append("{\"ok\":true,\"preview\":true,\"x\":").Append(_x).Append(",\"y\":").Append(_y)
				  .Append(",\"falling_blocks\":").Append(fall)
				  .Append(",\"falling_note\":\"").Append(fall == 0 ? "" : HttpServerSystem.JsonEscPublic($"工地和上面有 {fall} 格会往下掉的沙/泥沙/雪泥(最多的一列 {fallCol} 有 {fallWorst} 格),清场时挖开会塌下来填回去,清场会报 sand_refill 停下;换个离沙丘远的地方")).Append('"')
				  .Append(",\"existing_blueprint\":").Append(plan != null ? "true" : "false")
				  .Append(",\"water\":").Append((int)vol).Append(",\"water_goal\":").Append((int)FullVolume)
				  .Append(",\"door\":[").Append(_x).Append(',').Append(_y - 2).Append(']')
				  .Append(",\"far_door\":[").Append(FarWall).Append(',').Append(_y - 2).Append(']')
				  .Append(",\"chair\":[").Append(_chairCol).Append(',').Append(ChairRow).Append(']')
				  .Append(",\"source\":").Append(plan != null && plan.Size > 0 && plan.Count > 0 ? $"[{plan.Size},{plan.Count}]" : "null")
				  .Append(",\"site_problem\":\"").Append(HttpServerSystem.JsonEscPublic(site)).Append('"')
				  .Append(",\"foundation_problem\":\"").Append(HttpServerSystem.JsonEscPublic(foundation)).Append('"')
				  .Append(",\"missing\":\"").Append(HttpServerSystem.JsonEscPublic(miss)).Append("\"}");
				return sb.ToString();
			}
			finally { if (!IsRunning) { _x = sx; _y = sy; _chairCol = sc; } }
		}

		// 从上往下逐格核对。除了平台、椅子、门,空腔里有什么清什么,导航留的垫脚块也一样
		// 【沙子塌下来填回去】(11-23 大师第一天 克 bug 10:沙漠渔场 2786~2805 右边紧贴沙丘,清场十几分钟一直是 Clear,日志只有"开工")。
		// 挖掉一格沙,上面的沙就掉下来填上,每一下都"挖成了",永远清不完也不报错。现在记每一格挖空过几次:
		// 同一格挖空以后又有东西、第 RefillMax 次还要挖,就报 sand_refill 停下,说清楚是哪一格、上面有多少会塌的
		const int RefillMax = 3, RefillAboveMin = 20;
		static readonly Dictionary<(int, int), int> _emptied = new();
		static (int x, int y) _lastDig = (-1, -1);

		// 沙子是整列往下掉、落在挖空区最底下,每次填的不一定是同一格(11-23 实测堆 100 格沙,单格一直没凑满 3 次)。
		// 所以再看总数:清场挖掉的会塌方块累计超过 SandDigMax 格还没清完,也报 sand_refill
		const int SandDigMax = 60;
		static int _sandDug, _sandInSite;   // 工地里原来就有的沙(沙漠里建渔场,工地本身就是沙,不算塌进来的)
		static bool _lastDigFalling;

		static string Clear(Player p)
		{
			// 挖成了没有看挖的那一下的结果,不看那格现在空不空:沙子几帧内就掉下来填上,等到这里再看那格又是满的(11-23 实测挖掉约 200 格沙一次没记上)
			if (_lastDig.x >= 0 && (!Main.tile[_lastDig.x, _lastDig.y].HasTile
				|| ItemUseCoordinator.Outcome == "removed" && ItemUseCoordinator.SnappedWx == _lastDig.x && ItemUseCoordinator.SnappedWy == _lastDig.y))
			{
				_emptied[_lastDig] = _emptied.GetValueOrDefault(_lastDig) + 1;
				if (_lastDigFalling) _sandDug++;
			}
			_lastDig = (-1, -1);
			if (_sandDug >= _sandInSite + SandDigMax && Junk() is { } still)
			{
				var (fall, fallCol, fallWorst) = FallingRisk();
				return $"sand_refill:清场已经挖掉 {_sandDug} 格沙/泥沙/雪泥还没清完,工地和上面还有 {fall} 格会塌的(最多的一列 {fallCol} 有 {fallWorst} 格),"
					+ $"下一格要挖的是 ({still.x},{still.y})。工地贴着沙丘,换个离沙丘远一点的地方,或先把上面的沙挖掉/换成别的方块再建";
			}
			string chop = SiteWork.Chop(p, _x, Top - 1, FarWall, Bottom + 1);
			if (chop != null) return chop;
			if (Junk() is not { } cell) return null;
			// 上面剩的沙不多(< RefillAboveMin)就接着挖,挖几下就没了(11-23 实测:一格填回 3 次时上面只剩 13 格,停下反而亏)
			if (_emptied.GetValueOrDefault(cell) >= RefillMax && FallingAbove(cell.x, cell.y) >= RefillAboveMin)
			{
				var t = Main.tile[cell.x, cell.y];
				int above = FallingAbove(cell.x, cell.y);
				return $"sand_refill:({cell.x},{cell.y}) 挖空 {_emptied[cell]} 次又被填回来(现在是 tile {t.TileType}{(TileID.Sets.Falling[t.TileType] ? ",会往下掉的沙/泥沙/雪泥" : "")}),"
					+ $"这一列上面还有 {above} 格会塌的。换个离沙丘远一点的地方,或先把上面的沙挖掉/换成别的方块再建";
			}
			_lastDig = cell;
			_lastDigFalling = TileID.Sets.Falling[Main.tile[cell.x, cell.y].TileType];
			return SiteWork.Dig(p, cell.x, cell.y);
		}

		// (x,y) 这一列往上连着的会往下掉的方块(沙、泥沙、雪泥、各色沙)有几格
		static int FallingAbove(int x, int y)
		{
			int n = 0;
			for (int yy = y - 1; yy >= System.Math.Max(1, y - 60); yy--)
			{
				var t = Main.tile[x, yy];
				if (!t.HasTile) continue;
				if (!TileID.Sets.Falling[t.TileType]) break;
				n++;
			}
			return n;
		}

		// 工地(外壳两列之间、屋顶往上)上方会塌进来的方块:每列从屋顶往上数连着的会掉的格。preview 用
		static (int total, int worstCol, int worst) FallingRisk()
		{
			int total = 0, worstCol = -1, worst = 0;
			for (int x = _x; x <= FarWall; x++)
			{
				// 工地里面本来就是沙的也算(挖开它上面的就掉),从工地最底往上数到连续的会掉方块断开
				int n = 0;
				for (int y = Bottom; y >= System.Math.Max(1, _y - 7 - 60); y--)
				{
					var t = Main.tile[x, y];
					if (t.HasTile && TileID.Sets.Falling[t.TileType]) n++;
					else if (y < _y - 7 && (t.HasTile || n > 0)) break;
				}
				total += n;
				if (n > worst) { worst = n; worstCol = x; }
			}
			return (total, worstCol, worst);
		}

		static (int x, int y)? Junk()
		{
			foreach (var c in TemplateAir())
				if (Main.tile[c.x, c.y].HasTile) return c;
			for (int y = Top; y <= Bottom; y++)
				for (int x = _x; x <= FarWall; x++)
					if (Inside(x, y) && Main.tile[x, y].HasTile && !Expected(x, y)) return (x, y);
			return null;
		}

		// 蓝图没坏就只差水。打水时人可能在地面,回来核对要跑一趟,没坏就接着打
		static bool Intact() => Junk() == null && ShellCells().All(c => SiteWork.Sound(c.x, c.y))
			&& DeckCells().Concat(UnderCells()).All(c => IsPlatform(c.x, c.y))
			&& Main.tile[_chairCol, ChairRow].HasTile && IsDoor(_x, _y - 2) && IsDoor(FarWall, _y - 2);

		// 从头核对。坏了才走回原位
		static void Recheck(Player p)
		{
			if (Intact()) { _ph = Ph.Water; _returning = false; return; }
			_ph = Ph.Clear;
			if (!OnDeck(p)) GoBack(p);
		}

		static void Fixture(Player p, int x, int y, int tile, System.Func<Item, bool> what, Ph next)
		{
			int there = Main.tile[x, y].HasTile ? Main.tile[x, y].TileType : -1;
			if (there == tile || (tile == TileID.ClosedDoor && there == TileID.OpenDoor)) { Advance(next); return; }
			int slot = SiteWork.Slot(p, what);
			if (slot < 0) { Finish("failed", $"缺 {Lang.GetMapObjectName(Terraria.Map.MapHelper.TileToLookup(tile, 0))}"); return; }
			Step(SiteWork.Place(p, slot, x, y), next);
		}

		static void FarDoor(Player p)
		{
			if (!IsDoor(FarWall, _y - 2))
				for (int y = Top; y < _y; y++)
					if (Main.tile[FarWall, y].HasTile) { Step(SiteWork.Dig(p, FarWall, y), Ph.FarDoor); return; }
			Fixture(p, FarWall, _y - 2, TileID.ClosedDoor, it => it.createTile == TileID.ClosedDoor, Ph.Water);
		}

		static void Advance(Ph next)
		{
			DiagLog.Write($"[farm] → {next}");
			AxisLock.Release(Owner);
			_ph = next;
			SiteWork.ClearTries();
		}

		// 无底水桶直接倒。普通桶先全打满,回来全倒完,再去打下一趟
		static void Water(Player p)
		{
			// 墙破了倒多少漏多少,先补
			if (ShellCells().Any(c => !SiteWork.Sound(c.x, c.y))) { Advance(Ph.Shell); return; }
			if (Volume() >= FullVolume) { Finish("done", ""); return; }
			int bottomless = _liquid == LiquidID.Water ? Slot(p, ItemID.BottomlessBucket) : -1;
			if (bottomless >= 0) { Pour(p, bottomless); return; }
			if (Source is { } src)
			{
				// 无限水点:站在渔场平台上,满桶倒在那一格,趁水还没流走用空桶舀回来(1.4.4 舀半格也给满桶,多出来的流进渔场)。
				// 循环得从满桶开始:空桶时那格没水(刚开工、或者水已经流光了)就先从旁边那格水 / 渔场里舀一桶起步
				int fullB = Slot(p, FullBucket), emptyB = Slot(p, ItemID.EmptyBucket);
				if (fullB < 0 && emptyB < 0) { Finish("failed", "水桶没了"); return; }
				int bucket = fullB >= 0 ? fullB : emptyB;
				var aim = src;
				uint since = Main.GameUpdateCount - _lastSourceUse;
				int left = Main.tile[src.x, src.y].LiquidAmount;
				if (fullB < 0)
				{
					// 空桶:舀半格也给满桶,倒下去的减去舀回来的就是赚的。趁那格只剩一点水(≤ScoopBelow)马上舀,赚得最多;
					// 那格还多就等到间隔再舀;流光了(0)等两倍间隔还没水,才去右下角存水格舀一桶起步
					// (主播 11-14:没成的那一下,水会落在点击格右下角那一格)
					if (since < MinUseGap) return;
					if (left > 0) { if (left > ScoopBelow && since < Gap) return; }
					else
					{
						if (since < Gap * 2) return;
						if (PrimeCell(p, src) is { } prime) aim = prime;
						else { Finish("failed", $"无限水点 ({src.x},{src.y}) 起步要一桶水:附近、渔场里都没水,先倒一桶进去"); return; }
					}
				}
				else if (since < Gap) return;
				if (!OnDeck(p))
				{
					if (++_walks > MaxWalks) { Finish("failed", $"进不了渔场 {RecedingNav.LastStop}"); return; }
					Walk(System.Math.Clamp(src.x, Left, Right), ChairRow);
					return;
				}
				_walks = 0;
				// 点太快不稳(主播 11-14:"点的稍微慢一点"):隔 SourceGapTicks 点一下,实测 2 秒一下每下 +2 格,桶满空一下下交替
				if (p.itemAnimation > 0 || p.itemTime > 0) return;
				Use(p, bucket, aim.x, aim.y);
				if (p.controlUseItem) _lastSourceUse = Main.GameUpdateCount;
				return;
			}

			int full = Slot(p, FullBucket), empty = Slot(p, ItemID.EmptyBucket);
			if (full < 0 && empty < 0) { Finish("failed", "水桶没了"); return; }
			if (empty < 0) _scooping = false;
			else if (full < 0) _scooping = true;

			if (_scooping) Scoop(p, empty);
			else Pour(p, full);
		}

		// 进到渔场里,站在平台上往脚下倒。走的是门,寻路顺便把进出的路走通
		static bool OnDeck(Player p)
		{
			int cx = ActExecutor.OriginCx(p);
			return cx >= Left && cx <= Right && ActExecutor.OriginCy(p) == ChairRow && p.velocity.Y == 0f;
		}

		static void Pour(Player p, int slot)
		{
			if (!OnDeck(p))
			{
				if (++_walks > MaxWalks) { Finish("failed", $"进不了渔场 {RecedingNav.LastStop}"); return; }
				Walk(_chairCol + PourOffset, ChairRow);
				return;
			}
			_walks = 0;
			// 倒进最低的没满的格。水摊开后水面上留一层薄水,只找全空的格就再也倒不进去了(停在 288)。
			// 原版水量 200 以上的格不让倒,平台那行倒不满,最后几桶倒在平台上面那格,水穿过平台流下去
			int col = System.Math.Clamp(ActExecutor.OriginCx(p) + 2, Left, Right);
			for (int y = Bottom; y >= _y - 1; y--)
			{
				if (Main.tile[col, y].LiquidAmount >= PourBelow) continue;
				Use(p, slot, col, y);
				return;
			}
			// 脚下这一列满了,水还没摊平,等它流开
		}

		static void Scoop(Player p, int slot)
		{
			if (WaterInArm(p) is { } cell)
			{
				_walks = 0;
				Use(p, slot, cell.x, cell.y);
				return;
			}
			var near = Fishing.NearestPond(p, WaterSearchCells, MinSource, _x, _y - AirRows, _x + InnerW + 1, _y + WaterRows)
				?? Fishing.FarPond(p, MinSource, _x, _y - AirRows, _x + InnerW + 1, _y + WaterRows);
			if (near is not { } pond)
			{
				if (Slot(p, FullBucket) >= 0) { _scooping = false; return; }
				Finish("failed", "no_water_nearby");
				return;
			}
			if (++_walks > MaxWalks) { Finish("failed", $"走不到水边 {RecedingNav.LastStop} {RecedingNav.LastDetail}"); return; }
			DiagLog.Write($"[farm] 去打水 ({pond.x},{pond.y})");
			Walk(pond.x, pond.y);
		}

		// 手够得着的水,渔场自己里面的不算
		static (int x, int y)? WaterInArm(Player p)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			(int x, int y)? best = null;
			int bestDist = int.MaxValue;
			for (int x = cx - SiteWork.ArmCells; x <= cx + SiteWork.ArmCells; x++)
				for (int y = cy - SiteWork.ArmCells; y <= cy + SiteWork.ArmCells; y++)
				{
					if (!Predicates.InBounds(x, y) || (x >= _x && x <= _x + InnerW + 1 && y >= Top - 1 && y <= Bottom + 1)) continue;
					var t = Main.tile[x, y];
					if (t.LiquidAmount < 128 || t.LiquidType != _liquid) continue;
					int d = (x - cx) * (x - cx) + (y - cy) * (y - cy);
					if (d < bestDist) { bestDist = d; best = (x, y); }
				}
			return best;
		}

		// 倒水打水都是用一下物品,不是放方块,自己按键
		static void Use(Player p, int slot, int x, int y)
		{
			if (Combat.HoldsHand || !AxisLock.Take(Owner, Ax.Use, () => IsRunning)) return;
			int hot = PlaceAction.HomeSlot(slot);
			if (p.itemAnimation > 0 || p.itemTime > 0) return;
			p.selectedItem = hot;
			Cursor.AimTile(x, y);
			p.controlUseItem = true;
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder(384);
			sb.Append("{\"outcome\":\"").Append(Outcome).Append("\",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"paused\":").Append(SiteWork.Paused ? "true" : "false")
			  .Append(",\"water\":").Append(_x > 0 ? (int)Volume() : 0)
			  .Append(",\"water_goal\":").Append((int)FullVolume)
			  .Append(",\"x\":").Append(_x).Append(",\"y\":").Append(_y)
			  .Append(",\"door\":[").Append(_x).Append(',').Append(_y - 1).Append(']')
			  .Append(",\"far_door\":[").Append(FarWall).Append(',').Append(_y - 1).Append(']')
			  .Append(",\"chair\":[").Append(_chairCol).Append(',').Append(ChairRow).Append(']')
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
