using Terraria;
using AiTerra.Nav.Core;

namespace AiTerra
{
	// 【够不够得着,只有这一份】。原来全用 IsInTileInteractionRange(Simple),而 vanilla 的挖和放
	// 各有各的公式,三把尺子互不相同
	//   Simple  : tileRangeX                       (还封顶 20)
	//   挖(46562): tileRangeX + tileBoost
	//   放(38990): tileRangeX + tileBoost + blockRange
	// 后果是两边都错、方向还相反:
	//   挖。镐子 tileBoost=-1 时 Simple 更松,放行了 vanilla 不许的事,ClearWay 每 45 帧
	//         重挥一次挖不动的格子,人杵在 (1098,1050) 对着 (1103,1052) 挥了 2400 帧。
	//   放。Simple 少算 blockRange(Concessions 的 8 格全在这儿),比 vanilla 更严,
	//         明明伸手就能放却先走过去。
	// 公式照抄 Player.IsTargetTileInItemRange / PlaceThing,一个字都不改。
	public static class Reach
	{
		// 右键交互(开箱/开门):vanilla 有【第四把尺子】,和挖/放都不一样
		// IsInInteractionRangeToMultiTileHitbox(Player.cs:29203) 量的是【玩家中心格】到目标的距离,
		// 只有 tileRangeX,不含 tileBoost 也不含 blockRange,比放置那把窄得多。
		// 拿 CanPlace 当"到了"的判据会宽出 blockRange(让步的 8 格),人停在够不着的地方开不了箱。
		// vanilla 自己每帧复查这条,走远了自动关箱。停位不对连开都开不成。
		// 跟寻路规划器共用 TileReach 那一份公式,规划时认为"开得到"的停位,到了现场也一定开得到
		public static bool CanInteract(Player p, int tx, int ty)
		{
			var target = new TilePos(tx, ty);
			var hitbox = new PxBox(p.position.X, p.position.Y, p.width, p.height);
			return TileReach.CanInteract(hitbox, target, Player.tileRangeX, Player.tileRangeY);
		}

		// 【手上拿什么就按什么量】。通用光标动作(ActExecutor)挖和放都可能,写死一把尺子必错一半:
		// 用 CanPlace 会在挖不到的地方放行(宽出 blockRange),用 CanMine 又会把够得着的放置判成够不着。
		// 手上是能放出砖的东西(createTile>=0)就按放置量,否则按挖量
		public static bool CanUse(Player p, int tx, int ty)
			=> p.HeldItem is { IsAir: false, createTile: >= 0 } ? CanPlace(p, tx, ty) : CanMine(p, tx, ty);

		// 挖:vanilla Player.cs:46562 IsTargetTileInItemRange
		public static bool CanMine(Player p, int tx, int ty) => InItemRange(p, HeldBoost(p), 0, tx, ty);

		// 放:vanilla Player.cs:38990,比挖多一项 blockRange
		public static bool CanPlace(Player p, int tx, int ty) => InItemRange(p, HeldBoost(p), p.blockRange, tx, ty);

		// 还没拿到手的工具也按它自己的手长量。铜镐铜斧 tileBoost=-1,按手上那件量会多算一格
		public static bool CanMineWith(Player p, int tx, int ty, Item item) => InItemRange(p, BoostOf(item), 0, tx, ty);

		// 规划放置要按候选的那件物品量,不能按手上正拿着的镐子
		public static bool CanPlaceWith(Player p, int tx, int ty, Item item) => InItemRange(p, BoostOf(item), p.blockRange, tx, ty);

		// 一件物品给的手长加成;没有东西(空手、空格)就没有加成
		static int BoostOf(Item item) => item is { IsAir: false } ? item.tileBoost : 0;

		// 按手上正拿着的那件算
		static int HeldBoost(Player p) => BoostOf(p.HeldItem);

		// 【Port145 g-interact-range 开着时按 1.4.5 的整数格区域】(11-23 联机第八天 克 bug 5:/place_at 3~6 格报 out_of_reach)。
		// 那个包把原版挖/放的四个浮点比较换成 floor/ceil(Port145 GInteractRangeSystem.UseRange):
		//   LX = floor(左/16) - r、HX = ceil(右/16) - 1 + r、LY = floor(上/16) - r、HY = ceil(下/16) - 1 + r(r 含 tileBoost、blockRange)
		// 比 tML 宽:左右上各约 1 格、下面 1~2 格。原版开着它就按它放,这边还按 tML 量就会把原版放得下的判成够不着。
		// 开关一帧同步一次(ReachSync,主线程),后台寻路线程读的是同一个值,不去调 Mod.Call
		static volatile bool _region145;
		public static bool Region145 => _region145;
		internal static void Sync() => _region145 = Port145Compat.SwitchOn("g-interact-range");

		// 够得着的格子区域(整数,含边界)。tML 公式是浮点,这里换成等价的整数边界:lo <= t 等价 t >= ceil(lo)、hi >= t 等价 t <= floor(hi)
		public static void Region(Player p, int boost, int extra, out int lx, out int ly, out int hx, out int hy)
		{
			int rx = Player.tileRangeX + boost + extra, ry = Player.tileRangeY + boost + extra;
			if (_region145)
			{
				lx = (int)System.MathF.Floor(p.position.X / 16f) - rx;
				hx = (int)System.MathF.Ceiling((p.position.X + p.width) / 16f) - 1 + rx;
				ly = (int)System.MathF.Floor(p.position.Y / 16f) - ry;
				hy = (int)System.MathF.Ceiling((p.position.Y + p.height) / 16f) - 1 + ry;
				return;
			}
			lx = (int)System.MathF.Ceiling(p.position.X / 16f - rx);
			hx = (int)System.MathF.Floor((p.position.X + p.width) / 16f + rx - 1f);
			ly = (int)System.MathF.Ceiling(p.position.Y / 16f - ry);
			hy = (int)System.MathF.Floor((p.position.Y + p.height) / 16f + ry - 2f);
		}

		// 目标格在不在够得着的范围里。1.4.5 开关开着走整数区域;否则按 tML 的浮点不等式,
		// 运算顺序保持"先除 16 再加减射程",浮点结果和原版逐位一致
		static bool InItemRange(Player p, int boost, int extra, int tx, int ty)
		{
			if (Region145)
			{
				Region(p, boost, extra, out int minX, out int minY, out int maxX, out int maxY);
				return minX <= tx && tx <= maxX && minY <= ty && ty <= maxY;
			}
			float spanX = Player.tileRangeX + boost + extra, spanY = Player.tileRangeY + boost + extra;
			float left = p.position.X / 16f, right = (p.position.X + p.width) / 16f;
			float top = p.position.Y / 16f, bottom = (p.position.Y + p.height) / 16f;
			bool okX = tx >= left - spanX && tx <= right + spanX - 1f;
			bool okY = ty >= top - spanY && ty <= bottom + spanY - 2f;
			return okX && okY;
		}

		// 人站的那格:中心列,脚所在的行(碰撞箱底边往上一格)
		static (int cx, int cy) FeetCell(Player p)
		{
			float feetPx = p.position.Y + p.height;
			return ((int)(p.Center.X / 16f), (int)(feetPx / 16f) - 1);
		}

		// 放置距离的说明:人在哪、目标差几格、超出几格、射程多少、按哪把尺子。放不到时写进回包
		public static string ExplainPlace(Player p, int tx, int ty, Item item)
		{
			int boost = BoostOf(item);
			Region(p, boost, p.blockRange, out int lx, out int ly, out int hx, out int hy);
			var (cx, cy) = FeetCell(p);
			int ox = tx < lx ? lx - tx : tx > hx ? tx - hx : 0, oy = ty < ly ? ly - ty : ty > hy ? ty - hy : 0;
			return $"人在({cx},{cy}) 目标({tx},{ty}) 横差{tx - cx} 竖差{ty - cy};够得着的区域 列{lx}~{hx} 行{ly}~{hy}"
				+ (ox > 0 || oy > 0 ? $",超出 横{ox} 竖{oy} 格" : ",在区域内")
				+ $"(射程 {Player.tileRangeX}/{Player.tileRangeY} 加成 {boost} blockRange {p.blockRange},{(_region145 ? "Port145 1.4.5 整数格区域" : "tML 浮点公式")})";
		}

		// 同上,结构化:人(脚下那格)到目标的差、超出几格。JSON 用
		public static string PlaceDistJson(Player p, int tx, int ty, Item item)
		{
			Region(p, BoostOf(item), p.blockRange, out int lx, out int ly, out int hx, out int hy);
			var (cx, cy) = FeetCell(p);
			int ox = tx < lx ? lx - tx : tx > hx ? tx - hx : 0, oy = ty < ly ? ly - ty : ty > hy ? ty - hy : 0;
			return "{\"player\":[" + cx + "," + cy + "],\"dx\":" + (tx - cx) + ",\"dy\":" + (ty - cy)
				+ ",\"over_x\":" + ox + ",\"over_y\":" + oy + ",\"region\":[" + lx + "," + ly + "," + hx + "," + hy + "]"
				+ ",\"rule\":\"" + (_region145 ? "1.4.5" : "tml") + "\"}";
		}
	}

	public class ReachSync : Terraria.ModLoader.ModSystem
	{
		public override void PreUpdatePlayers() => Reach.Sync();
		public override void OnWorldLoad() => Reach.Sync();
	}
}
