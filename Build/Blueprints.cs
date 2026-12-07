using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AiTerra
{
	// 蓝图跟着世界存
	public class BlueprintSave : ModSystem
	{
		public override void SaveWorldData(TagCompound tag) => Blueprints.Save(tag);
		public override void LoadWorldData(TagCompound tag) => Blueprints.Load(tag);
		public override void ClearWorld() => Blueprints.Load(new TagCompound());
	}

	// 一处工地。位置定下来就存进世界,人死了、被打断、游戏重开都还在
	public sealed class Blueprint
	{
		public string Kind = "";
		public int X, Y, StandX, StandY, Left, Top, Right, Bottom;
		// 房屋是间数,储物室是宽度和箱子数
		public int Size, Count;
		public bool Finished;

		public bool Covers(int x, int y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
	}

	// 【寻路不许挖】。蓝图范围对寻路是挖不动的,Protects 接在 NavSnapshot 上。
	// 自动挂旗和自动照明也不往里放,不然占着要补的格子
	public static class Blueprints
	{
		public const string Farm = "farm", House = "house", Storage = "storage", Built = "built";

		// 只换不改:老规划器在后台线程读
		static List<Blueprint> _all = new();

		public static bool Protects(int x, int y)
		{
			foreach (var b in _all)
				if (b.Covers(x, y)) return true;
			return false;
		}

		// 刷怪场/战斗平台(Build/Arena.cs)
		public const string Arena = "arena", MobFarm = "mobfarm";
		// 宝石农场(11-08):同一套建法,100×18,最下面一排铺石头(Build/Arena.cs、Actions/GemFarm.cs)
		public const string GemFarm = "gemfarm";
		// 大战斗平台(11-09):200×100,层间距 20,同一套建法
		public const string BigArena = "bigarena";
		// 撒旦军队平台(11-18 主播:"永恒水晶座两边水平方向都至少要有 60 格空地,从底座中央算起"):底层是实心地板(原版行人只认实心块),上面两层平台
		public const string Dd2Arena = "dd2arena";
		static bool IsArenaKind(Blueprint b) => b.Kind == Arena || b.Kind == BigArena || b.Kind == Dd2Arena || b.Kind == MobFarm || b.Kind == GemFarm;

		// 【寻路用这一份】。和 Protects 只差一处:没建完的场地不算。场地自己就要挖开,
		// 地下的场地不让寻路挖进去的话人到不了中线底部;建完才挡,寻路不再挖平台和绳。
		// 自动照明、挂旗照旧用 Protects:工地里插火把会占住要铺平台/放绳的格(11-07 测试绳梯被火把挡住)
		public static bool ProtectsFromNav(int x, int y)
		{
			foreach (var b in _all)
				if (b.Covers(x, y) && (b.Finished || !IsArenaKind(b))) return true;
			return false;
		}

		// 除了 own 以外还有没有蓝图盖着这一格。场地清自己的格子时用
		public static bool ProtectsOther(int x, int y, Blueprint own)
		{
			foreach (var b in _all)
				if (!ReferenceEquals(b, own) && b.Covers(x, y)) return true;
			return false;
		}

		public static void Remove(Blueprint b) => _all = _all.Where(o => !ReferenceEquals(o, b)).ToList();

		// 老流程盖完的房子没有蓝图,只记范围,寻路一样不挖
		public static void Mark(int left, int top, int right, int bottom) =>
			Add(new Blueprint { Kind = Built, X = left, Y = bottom, Left = left, Top = top, Right = right, Bottom = bottom, Finished = true });

		// 新工地不能压在别的蓝图上
		public static bool Overlaps(int left, int top, int right, int bottom) =>
			_all.Any(b => left <= b.Right && right >= b.Left && top <= b.Bottom && bottom >= b.Top);

		// 【压着哪个蓝图、往哪挪】(11-18 联机第四天:鱼在家附近 tb_build_house 试了 4 个点,3 次只回一个 "overlaps_blueprint",
		// 不知道压的是谁、往哪边挪多少,只能乱猜坐标)。核对过:比的就是两个矩形相交,没有外扩;删掉的蓝图(Remove/Forget)不在 _all 里;
		// 建好的也算(建好的房子/场地/渔场当然不能再压)。家附近 (3090..3100,470..479) 压的是战斗平台1(2852..3151,419..478)
		// 这种 300 宽的场地,确实压着。没压返回 "";压了返回
		//   overlaps_blueprint:和 战斗平台1(2852..3151,419..478) 重叠(这次的范围 …);地板角 x 改成 3162(往右挪 62 格) 或 地板角 x 改成 2841(往左挪 259 格)能避开所有蓝图(地形另看)
		// xNow/xName = 调用方那个 x 参数现在的值和叫法(房子是"靠人这头的地板角 x",场地是"中心 x"):整体平移 dx,它也平移 dx。skip = 不算的那一个(改自己)
		// ignore(11-19 联机第五天 克 bug 19):这几条也不算(建场地时 "replace_stale":true 要顶掉的 0% 旧蓝图,先确认只有它们挡着再删)
		public static string OverlapWhy(int left, int top, int right, int bottom, int xNow, string xName, Blueprint skip = null, ICollection<Blueprint> ignore = null)
		{
			bool Skip(Blueprint b) => ReferenceEquals(b, skip) || ignore != null && ignore.Contains(b);
			var hit = _all.Where(b => !Skip(b) && left <= b.Right && right >= b.Left && top <= b.Bottom && bottom >= b.Top).ToList();
			if (hit.Count == 0) return "";
			string who = string.Join("、", hit.Take(3).Select(b => $"{NameOf(b)}({b.Left}..{b.Right},{b.Top}..{b.Bottom})"));
			if (hit.Count > 3) who += $" 等 {hit.Count} 个";
			int w = right - left + 1;
			string tip = "";
			int? dr = FreeShift(left, top, right, bottom, 1, Skip), dl = FreeShift(left, top, right, bottom, -1, Skip);
			var opts = new List<string>();
			if (dr is int r) opts.Add($"{xName} 改成 {xNow + r}(往右挪 {r} 格)");
			if (dl is int l) opts.Add($"{xName} 改成 {xNow + l}(往左挪 {-l} 格)");
			tip = opts.Count > 0 ? ";" + string.Join(" 或 ", opts) + "能避开所有蓝图(地形另看)" : ";左右 600 格内平移都避不开,换一片地方";
			return $"overlaps_blueprint:和 {who} 重叠(这次的范围 {left}..{right},{top}..{bottom},宽 {w}){tip}";
		}

		// 整体往 dir 那边挪,最少挪几格就不压任何蓝图(600 格内,出世界不算);找不到 null
		static int? FreeShift(int left, int top, int right, int bottom, int dir, System.Func<Blueprint, bool> skip)
		{
			int d = 0;
			for (int guard = 0; guard < 50; guard++)
			{
				int l = left + d, r = right + d;
				if (l < 42 || r > Main.maxTilesX - 43 || System.Math.Abs(d) > 600) return null;
				var o = _all.FirstOrDefault(b => !skip(b) && l <= b.Right && r >= b.Left && top <= b.Bottom && bottom >= b.Top);
				if (o == null) return d;
				d = dir > 0 ? o.Right + 1 - left : o.Left - 1 - right;
			}
			return null;
		}

		// 蓝图的叫法:场地用 Arena.Name(战斗平台1…),别的按种类第几个
		public static string NameOf(Blueprint b)
		{
			if (b.Kind == Arena || b.Kind == BigArena || b.Kind == Dd2Arena || b.Kind == MobFarm || b.Kind == GemFarm) return global::AiTerra.Arena.Name(b);
			string title = b.Kind == House ? "房子" : b.Kind == Storage ? "储物室" : b.Kind == Farm ? "渔场" : b.Kind == Built ? "建好的房子/保护区" : b.Kind;
			int i = 0;
			foreach (var o in Of(b.Kind)) { i++; if (ReferenceEquals(o, b)) break; }
			return title + i;
		}

		// 【施工别压在地狱直通车的井上】(11-15 直播:鱼在井里发 /storage_room,地板定在 (3368,892) 正好是挂绳那一列,
		// 12 格宽横着截断了井,井里留下平台、绳断了两处,直通车回来续挖时抓不住绳)。
		// 竖井保护 NoPlaceZones 以前只管寻路放块,储物室/盖房/渔场/建场地选址不查。井那三列外再各留 1 列
		public static string ShaftClash(int left, int top, int right, int bottom)
		{
			if (Nav.Core.NoPlaceZones.Left > Nav.Core.NoPlaceZones.Right) return "";
			int l = Nav.Core.NoPlaceZones.Left - 1, r = Nav.Core.NoPlaceZones.Right + 1;
			if (left <= r && right >= l && bottom >= Nav.Core.NoPlaceZones.Top)
				return $"overlaps_hellevator:压到地狱直通车的井(列{l + 1}..{r - 1},井口行{Nav.Core.NoPlaceZones.Top}往下),往旁边挪开至少 2 格再建";
			return "";
		}

		public static IEnumerable<Blueprint> Of(string kind) => _all.Where(b => b.Kind == kind);
		// 全部蓝图(只读快照)。地下狩猎的禁挖区要按每个蓝图外扩几格(Nav/Game/DigGuard.cs,11-19)
		public static IReadOnlyList<Blueprint> All => _all;

		// 给了坐标找盖着这一格的,没给找最后一个没做完的
		public static Blueprint Find(string kind, int? x, int? y) => x.HasValue
			? Of(kind).FirstOrDefault(b => b.Covers(x.Value, y ?? b.Y))
			: Of(kind).LastOrDefault(b => !b.Finished);

		public static void Add(Blueprint b) => _all = new List<Blueprint>(_all) { b };

		public static void Forget(string kind) => _all = _all.Where(b => b.Kind != kind || b.Finished).ToList();

		public static void Save(TagCompound tag)
		{
			tag["blueprints"] = _all.Select(b => new TagCompound
			{
				["kind"] = b.Kind,
				["cells"] = new[] { b.X, b.Y, b.StandX, b.StandY, b.Left, b.Top, b.Right, b.Bottom, b.Size, b.Count, b.Finished ? 1 : 0 }
			}).ToList();
		}

		public static void Load(TagCompound tag) => _all = Parse(tag);

		static List<Blueprint> Parse(TagCompound tag)
		{
			var all = new List<Blueprint>();
			foreach (var t in tag.GetList<TagCompound>("blueprints"))
			{
				var v = t.GetIntArray("cells");
				if (v.Length < 11) continue;
				all.Add(new Blueprint
				{
					Kind = t.GetString("kind"), X = v[0], Y = v[1], StandX = v[2], StandY = v[3],
					Left = v[4], Top = v[5], Right = v[6], Bottom = v[7], Size = v[8], Count = v[9], Finished = v[10] != 0
				});
			}
			return all;
		}

		// ── 联机同步(Infra/WorldSync.cs,11-12)──
		// 联机时世界存在服务器上,客户端的 SaveWorldData/LoadWorldData 不跑,蓝图只在各自内存里:重开就忘、两个人互相看不见。
		// 改成:客户端变了就整份发给服务器(服务器存进世界),服务器转给别人。

		public static string Sig() => string.Join(";", _all.Select(b =>
			$"{b.Kind},{b.X},{b.Y},{b.StandX},{b.StandY},{b.Left},{b.Top},{b.Right},{b.Bottom},{b.Size},{b.Count},{(b.Finished ? 1 : 0)}"));

		static string Key(Blueprint b) => $"{b.Kind},{b.Left},{b.Top},{b.Right},{b.Bottom}";

		// 收到服务器那份:【同一处工地保留本地那个对象】只更新字段。正在建的场地拿着它的引用(Arena.Current),
		// 换成新对象的话 ProtectsOther(x, y, own) 会把自己的工地当成别人的蓝图,整片跳过。
		// 服务器那份里没有、但本地正在建的那一座也留着(队友那边可能还没收到它)
		public static void ApplySync(TagCompound tag)
		{
			var incoming = Parse(tag);
			// 同一范围可能有两条(老流程 Mark 的 built 会重复记):按顺序一一配对,不能用 ToDictionary(11-12 实测重复键抛异常,这次同步整个丢了)
			var mine = new Dictionary<string, Queue<Blueprint>>();
			foreach (var b in _all)
			{
				if (!mine.TryGetValue(Key(b), out var q)) mine[Key(b)] = q = new Queue<Blueprint>();
				q.Enqueue(b);
			}
			// 范围精确对上的先配,剩下的场地再按"同一座改了层数"配(见下),顺序照服务器那份(场地名字按先后编号)
			var incomingKeys = new HashSet<string>(incoming.Select(Key));
			var result = new List<Blueprint>();
			foreach (var nb in incoming)
			{
				if (mine.TryGetValue(Key(nb), out var oq) && oq.Count > 0 && oq.Dequeue() is { } old)
				{
					old.X = nb.X; old.Y = nb.Y; old.StandX = nb.StandX; old.StandY = nb.StandY;
					old.Size = nb.Size; old.Count = nb.Count; old.Finished = nb.Finished;
					result.Add(old);
					continue;
				}
				// 【改了层数的场地还是同一座】(11-18:/arena_build 接着建时 layers 生效,底边 Bottom 变了,Key 对不上,
				// 以前会变成新旧两座叠在一起,正在建的那座还被 Arena.Current 留着)。按 种类 + 中线列 + 左右边 找本地那座
				// (它自己的旧范围服务器那份里已经没有了),更新范围接着用同一个对象
				Blueprint same = null;
				if (IsArenaKind(nb))
					foreach (var q in mine.Values)
					{
						same = q.FirstOrDefault(o => o.Kind == nb.Kind && o.X == nb.X && o.Left == nb.Left && o.Right == nb.Right && !incomingKeys.Contains(Key(o)));
						if (same == null) continue;
						var rest = q.Where(o => !ReferenceEquals(o, same)).ToList();
						q.Clear();
						foreach (var o in rest) q.Enqueue(o);
						break;
					}
				if (same == null) { result.Add(nb); continue; }
				same.X = nb.X; same.Y = nb.Y; same.StandX = nb.StandX; same.StandY = nb.StandY;
				same.Left = nb.Left; same.Top = nb.Top; same.Right = nb.Right; same.Bottom = nb.Bottom;
				same.Size = nb.Size; same.Count = nb.Count; same.Finished = nb.Finished;
				result.Add(same);
			}
			var cur = global::AiTerra.Arena.Current;
			if (cur != null && global::AiTerra.Arena.IsRunning && !result.Any(b => ReferenceEquals(b, cur))) result.Add(cur);
			_all = result;
		}
	}

	// 蓝图施工共用的打断处理和格子操作。同一时间只有一处工地。
	// 【不记进度,每一步都看地图还差什么】。打断只分一件事:先让战斗打,打完回到原位从头核对一遍,
	// 战斗走位、寻路留下的垫脚块、中途死了换地方都不用特别处理
	public static class SiteWork
	{
		public enum Beat { Work, Hold, Recheck, TimeUp }

		// 长手臂 30 格,离这么远以内才算够得着
		public const int ArmCells = Concessions.LongArm - 3;
		// 包满了挖出来的东西全留在工地上,要用的东西也收不回来
		public const int MinFreeSlots = 5;
		// 小动物站在格子里时方块也放不下,要等它走开,一次约 1.5 秒
		const int MaxTries = 10;
		const int ReturnSlack = 3;
		const int QuietTicks = 45;

		static int _ticks, _limit, _quiet;
		static bool _paused, _rescued, _disturbed;
		static readonly Dictionary<(int, int), int> _tries = new();

		public static bool Paused => _paused;

		public static void Begin(int seconds)
		{
			_limit = System.Math.Max(30, seconds) * 60;
			_ticks = _quiet = 0;
			_paused = _rescued = _disturbed = false;
			_tries.Clear();
		}

		// 人被别的东西搬走了(掉进池子爬出来),回来要重新核对
		public static void Disturb() => _disturbed = true;

		// 工地每帧先问这里。drop 停掉手上的动作
		public static Beat Tick(Player p, System.Action drop)
		{
			if (++_ticks > _limit) return Beat.TimeUp;

			// 掉进水里换气时等它救完。全停时长手臂也收了,回来再开
			if (OxygenRescue.Active) { _rescued = true; return Beat.Hold; }
			if (_rescued)
			{
				_rescued = false;
				Concessions.LongArmBegin();
				_tries.Clear();
				DiagLog.Write("[site] 换完气,按蓝图核对");
				return Beat.Recheck;
			}
			if (_disturbed)
			{
				_disturbed = false;
				drop();
				_tries.Clear();
				return Beat.Recheck;
			}

			if (LootPickup.FoeNear(p))
			{
				_quiet = 0;
				if (_paused) return Beat.Hold;
				_paused = true;
				drop();
				DiagLog.Write("[site] 怪来了,停工");
				return Beat.Hold;
			}
			if (_paused)
			{
				if (++_quiet < QuietTicks) return Beat.Hold;
				_paused = false;
				_tries.Clear();
				DiagLog.Write("[site] 打完了,按蓝图核对");
				return Beat.Recheck;
			}
			return Beat.Work;
		}

		// 上一件的挥动动画没完就把下一件换进同一个热键格,下一件会被吃掉,方块却没落地(门、桌子都这么丢过)
		public static bool Swinging(Player p) => p.itemAnimation > 0 || p.itemTime > 0;

		public static void ClearTries() => _tries.Clear();

		public static bool Away(Player p, int x, int y) =>
			System.Math.Abs(ActExecutor.OriginCx(p) - x) > ReturnSlack || System.Math.Abs(ActExecutor.OriginCy(p) - y) > ReturnSlack;

		// 站在这里长手臂够不够得着整个工地。回不到原位时够得着就接着干,比如被打下坑
		public static bool InArm(Player p, int left, int top, int right, int bottom)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			return System.Math.Max(System.Math.Abs(cx - left), System.Math.Abs(cx - right)) <= ArmCells
				&& System.Math.Max(System.Math.Abs(cy - top), System.Math.Abs(cy - bottom)) <= ArmCells;
		}

		// 同一格试太多次就认输,把坐标报出去,别一直挥
		public static bool TooMany((int x, int y) cell)
		{
			_tries[cell] = _tries.GetValueOrDefault(cell) + 1;
			return _tries[cell] > MaxTries;
		}

		// 沙子类不能当墙,看着实心,下面一动就塌
		public static bool Sound(int x, int y) => Predicates.IsWall(x, y) && !TileID.Sets.Falling[Main.tile[x, y].TileType];

		public static bool IsBlock(Item it) => it.createTile >= 0 && Main.tileSolid[it.createTile] && !Main.tileSolidTop[it.createTile]
			&& !Main.tileFrameImportant[it.createTile] && !TileID.Sets.Falling[it.createTile];

		public static bool IsPlatformItem(Item it) => it.createTile >= 0 && TileID.Sets.Platforms[it.createTile];

		public static int Count(Player p, System.Func<Item, bool> what) =>
			p.inventory.Take(50).Where(it => it != null && !it.IsAir && what(it)).Sum(it => it.stack);

		public static int Slot(Player p, System.Func<Item, bool> what)
		{
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && what(p.inventory[i])) return i;
			return -1;
		}

		// 垫路要用的土块和石块留到最后,挑别的方块里最多的,没有再用它们里最多的
		public static int BlockItem(Player p)
		{
			int best = -1, most = 0;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || !IsBlock(it) || it.stack <= most) continue;
				most = it.stack;
				best = i;
			}
			return best;
		}

		public static int AxeSlot(Player p)
		{
			int best = -1, power = 0;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.axe > power) { power = it.axe; best = i; }
			}
			return best;
		}

		public static bool UnderTree(int x, int y) => Main.tile[x, y - 1].HasTile && Main.tileAxe[Main.tile[x, y - 1].TileType];

		public static (int x, int y)? TreeIn(int left, int top, int right, int bottom)
		{
			for (int y = top; y <= bottom; y++)
				for (int x = left; x <= right; x++)
					if (Main.tile[x, y].HasTile && Main.tileAxe[Main.tile[x, y].TileType]) return (x, y);
			return null;
		}

		// 下面几个的返回值都一样:null 是这一步没什么可做了,"" 是发起了一个动作,别的是失败原因

		// 树先砍:树干压在外壳上时方块放不进去
		public static string Chop(Player p, int left, int top, int right, int bottom)
		{
			if (TreeIn(left, top, right, bottom) is not { } tree) return null;
			if (TooMany(tree)) return $"砍不掉 ({tree.x},{tree.y})";
			int axe = AxeSlot(p);
			if (axe < 0) return "no_axe";
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = tree.x, TargetWy = tree.y, Slot = PlaceAction.HomeSlot(axe), Strict = true });
			return "";
		}

		public static string Dig(Player p, int x, int y)
		{
			if (TooMany((x, y))) return $"挖不掉 ({x},{y})";
			// 上面压着树或仙人掌时这格挖不动,先砍上面的
			if (UnderTree(x, y))
			{
				int axe = AxeSlot(p);
				if (axe < 0) return "no_axe";
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = y - 1, Slot = PlaceAction.HomeSlot(axe), Strict = true });
				return "";
			}
			int pick = ClearWay.PickSlot(p);
			if (pick < 0) return "no_pickaxe";
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = y, Slot = pick, Strict = true });
			return "";
		}

		public static string Place(Player p, int slot, int x, int y)
		{
			if (TooMany((x, y))) return $"放不上 ({x},{y})";
			PlaceAction.Start(p.inventory[slot].type.ToString(), x, y, 1, 0, 0, true, out _);
			return "";
		}

		static bool Anchored(int x, int y) => Predicates.IsWall(x - 1, y) || Predicates.IsWall(x + 1, y)
			|| Predicates.IsWall(x, y - 1) || Predicates.IsWall(x, y + 1);

		// 这些格都要是不会塌的方块。空格先补,补完才动下一格。沙子和占着格子的杂物(旗子、火把、草药)
		// 要换成方块,一次只开一个口子,灌过水的池子才不会漏光。从上往下换,先挖下面的话上面的沙子就塌了
		public static string Replace(Player p, IEnumerable<(int x, int y)> cells)
		{
			var bad = cells.Where(c => !Sound(c.x, c.y)).ToList();
			if (bad.Count == 0) return null;
			var empty = bad.Where(c => !Main.tile[c.x, c.y].HasTile).ToList();
			// 方块要贴着东西才放得下。挑一格旁边已经有实心的,没有就先清掉杂物,它下面才贴得上
			var spot = empty.Cast<(int x, int y)?>().FirstOrDefault(c => Anchored(c.Value.x, c.Value.y))
				// 【11-30 传奇档第 10 条】旁边没有实心块时,原版贴着平台/绳/背景墙也能放。以前这里不认平台,下一步就把外壳上那格平台
				// (高空平台唯一能贴的东西)当杂物挖了,剩下全悬空,对着最底下一格连放 20 次「贴不住」报 补不上 (3214,209)。
				// 现在先挑贴着平台/绳/墙的空格放,砌出第一块再一格接一格
				?? empty.Cast<(int x, int y)?>().FirstOrDefault(c => ItemUseCoordinator.HasAnchor(c.Value.x, c.Value.y) || Main.tile[c.Value.x, c.Value.y].WallType > 0);
			if (spot == null && empty.Count < bad.Count)
			{
				var top = bad.Where(c => Main.tile[c.x, c.y].HasTile).OrderBy(c => c.y).First();
				return Dig(p, top.x, top.y);
			}
			var cell = spot ?? empty[0];
			if (TooMany(cell)) return $"补不上 ({cell.x},{cell.y})";
			int slot = BlockItem(p);
			if (slot < 0) return "方块用完了";
			PlaceAction.Start(p.inventory[slot].type.ToString(), cell.x, cell.y, 1, 0, 0, true, out _);
			return "";
		}

		// 这些格都要是平台,按给的顺序铺,挡着的先挖掉
		public static string Lay(Player p, IEnumerable<(int x, int y)> cells)
		{
			foreach (var c in cells)
			{
				if (Predicates.IsPlatform(c.x, c.y)) continue;
				if (Main.tile[c.x, c.y].HasTile) return Dig(p, c.x, c.y);
				int slot = Slot(p, IsPlatformItem);
				return slot < 0 ? "平台用完了" : Place(p, slot, c.x, c.y);
			}
			return null;
		}
	}
}
