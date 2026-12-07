using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 刷怪场 / 战斗平台(2026-11-07 主播定的规格)
	//
	//   刷怪场   100 宽 × 60 高,5 层平台:底边、底-10、-20、-30、-40(最顶那 20 行不铺)
	//   战斗平台 300 宽 × 60 高,6 层平台:底边、底-10 … 底-50
	//   大战斗平台 200 宽 × 100 高,5 层平台,层间距 20:底边、底-20 … 底-80(最顶 19 行不铺)(11-09 主播)
	//   层间距每种场地自己定(Spec 第 4 项,GapOf),老的三种是 10
	//   位置     给中心 (x,y);不给 = 人站的地方当底边中点(底边 = 脚下那一行)
	//
	// 形状:中线一根从底贯到顶的整绳(整片清空时到场地顶;只清 3 行时到最上层上面 4 格。挂绳时脚停在绳顶下 3 行)。
	// 每层平台从绳的左右两边往外铺,绳当侧面锚点(11-07 实测平台贴着绳放得上)。层里绳那一格是绳不是平台,
	// 人 20px 宽跨得过 1 格的缝。默认整片清空:场地里除了层平台和中线绳什么都不留(11-07 主播);full:false 只清每层平台上面 3 行。
	//
	// 建法(原版手长,不开长手臂,11-07 主播:慢一点没关系):
	//   1 去中线底部   寻路走到 (中线, 底部地面上一格) 站好对准(地下的场地寻路自己挖进去)
	//   2 中线         先挖掉中线上挡绳的东西(火把、树苗、方块…)和两边贴身的实心块,再 RopeLadder 从脚下放绳爬到绳顶
	//   3 一级一级     级 = 层平台 + 站脚排(哪一层都够不着的行还有东西时才起,踩原有的方块,空的补平台,见下面 PlanTopDown)。先做手上这一级,
	//                  做完换下一级(整片清空:从上往下,先做最高的;只清每层上面:离人最近的):顺绳爬到脚踩那一级的高度,挂在绳上把够得着的做了,轻跳一下离绳落到这一级上,
	//                  沿着它往外边挖边铺(每列先清够得着的行,从上往下,再铺这一级的平台),做完走回中线抓绳去下一级
	//   每一格:有东西挡着先清(树砍根部整棵倒,方块上面压着树先砍树;别的用镐挖,挖不动/禁挖/别的蓝图的就跳过并记原因),再放平台
	//
	// 【不记进度,每一步都看地图还差什么】。被打断、人死了、重开游戏:蓝图跟世界存,/arena_build 不给坐标就接着建最后一座没建完的。
	// 打架让路:挂在绳上不让(停手就从半空掉下去,走位也让出来,见 AutomationPriority.HoldsFooting);站在层上时近处有怪/弹幕才停手让 Dodge 躲。
	// 液体:挖开前旁边有岩浆,有水桶就先浇成黑曜石,没有就跳过那格;水不管,挖开往下流,平台不挡水,最后积在场地最底下。
	// 没建完的场地寻路可以挖(人要能进到中线底部),建完才保护;自动照明、挂旗一直不往场地里放(火把会占住要放绳/平台的格)。
	public static class Arena
	{
		const int HeadRows = 3;
		const int RopeAbove = 4;
		const int MaxGroundBelow = 40;
		const int MaxTries = 4;
		const int MaxDeaths = 3;
		const int MaxPours = 2;
		const int PourWaitFrames = 40;
		const int ClimbStall = 120;
		const int GrabFrames = 30;
		const int LogMax = 40;
		const int SkipLogMax = 30;

		static readonly int[] RopeIds = { ItemID.Rope, ItemID.SilkRope, ItemID.VineRope, ItemID.WebRope };

		// 宝石农场(11-08 主播:"先定一个100宽x18高的矩形,最下面一排铺设石头"):一层,这一层是石头不是平台,
		// 上面 17 行整片清空(宝石树高 7~12 再空 4 行)。不插火把(火把 2 格内树苗长不了),种下的苗和树重建时不挖
		// (宽, 高, 层数, 层间距)。大战斗平台(11-09 主播):"宽 200、高 100,每 20 行一层平台";11-12 主播:它当默认场地,左右扩大一倍 → 400 宽
		// (已建的场地按蓝图里存的边界,不受影响)
		public static (int w, int h, int layers, int gap) Spec(string kind) =>
			kind == Blueprints.Arena ? (300, 60, 6, 10) : kind == Blueprints.BigArena ? (400, 100, 5, 20) : kind == Blueprints.Dd2Arena ? (Dd2Width, 30, 3, 10)
			: kind == Blueprints.GemFarm ? (100, 18, 1, 10) : (100, 60, 5, 10);
		// 【撒旦军队平台加宽】(11-19 主播:"当前的天国场地不够长,是为什么")。原版水晶出来后从座子往左右各派一个行人,每边最多走 120 格,
		// 走到哪传送门开在哪;路越长怪走到水晶越久。以前 161 宽(按每边 ≥60 格的下限),座子在中线右 8 格 → 左 88、右 72;
		// 直播的撒旦军队平台1 右边出平台就是山脚,右门只有 78 格,第 7 波漏怪主要在右边。
		// 现在 261 宽(中线左右各 130):座子照旧放中线右 8 格(避开中线绳和 ±5/±15 的火把列),左 138、右 122,两边都走满 120。
		// 已有的窄平台用 {"kind":"dd2","widen":true} 原地往两边加宽(中线、层、座子都不动,加出来那片照常清场铺地板)
		public const int Dd2Width = 261;
		// 这座场地的层间距(按种类,蓝图不另存:老存档里的场地读出来照旧是 10)
		public static int GapOf(Blueprint b) => Spec(b.Kind).gap;
		public static string Title(string kind) => kind == Blueprints.Arena ? "战斗平台" : kind == Blueprints.BigArena ? "大战斗平台" : kind == Blueprints.Dd2Arena ? "撒旦军队平台" : kind == Blueprints.GemFarm ? "宝石农场" : "刷怪场";
		public static bool IsKind(string kind) => kind == Blueprints.Arena || kind == Blueprints.BigArena || kind == Blueprints.Dd2Arena || kind == Blueprints.MobFarm || kind == Blueprints.GemFarm;
		public static bool Gem(Blueprint b) => b != null && b.Kind == Blueprints.GemFarm;
		// 打架用的场地(兴趣点 kind 记 arena)
		public static bool IsArena(Blueprint b) => b != null && (b.Kind == Blueprints.Arena || b.Kind == Blueprints.BigArena || b.Kind == Blueprints.Dd2Arena);
		public static string KindKey(Blueprint b) => b.Kind == Blueprints.Arena ? "arena" : b.Kind == Blueprints.BigArena ? "bigarena" : b.Kind == Blueprints.Dd2Arena ? "dd2arena" : Gem(b) ? "gemfarm" : "farm";

		public static List<Blueprint> Sites() => Blueprints.Of(Blueprints.MobFarm).Concat(Blueprints.Of(Blueprints.Arena)).Concat(Blueprints.Of(Blueprints.BigArena)).Concat(Blueprints.Of(Blueprints.Dd2Arena))
			.Concat(Blueprints.Of(Blueprints.GemFarm)).ToList();

		// ── 【0% 的旧蓝图】(11-19 联机第五天 鱼 bug 6 / 克 bug 19 第 2 条)──
		// 世界里留着一条"刷怪场1"(3250..3349,449..508)的记录:没铺过一格平台、没放过一根绳,也没人在建。
		//   ① 鱼发 /arena_build {"part":"help"}:不给 kind 时取"离人最近的没建完的",鱼离它比离克正在建的撒旦军队平台1 近,
		//      就去接着建了刷怪场1(克那座一格没帮上);
		//   ② 克在家右边新开撒旦军队平台,选址压着这条记录被 overlaps_blueprint 拒了,/arena_remove 又被克那边 Claude Code 的
		//      自动模式分类器当成"破坏性操作"拦了(不是模组拦的,见 ArenaHttp /arena_remove 那段注释)。
		// 现在:进度按地图现读(平台/宝石农场石头 + 中线绳,和 /arena_list 的 progress_pct 同一个算法),
		// 【没完工、进度 0%、自己和队友都没在建】的叫"旧蓝图"(stale):接着建/帮忙时排在最后;/arena_list 标出来;
		// 新场地压着它时报清楚是哪条、怎么清(/arena_build 加 "replace_stale":true 顶掉,或 /arena_remove)。
		public static int ProgressPct(Blueprint b)
		{
			if (b == null) return 0;
			int all = 0, done = 0;
			for (int k = 0; k < b.Size; k++)
			{
				int row = LayerRow(b, k);
				for (int x = b.Left; x <= b.Right; x++)
				{
					if (x == b.X || !Predicates.InBounds(x, row)) continue;
					all++;
					if (LayerOk(b, x, row)) done++;
				}
			}
			foreach (var c in ColumnCells(b)) { all++; if (IsRope(c.x, c.y)) done++; }
			return all > 0 ? done * 100 / all : 0;
		}

		// 有人在建这一座:自己正在建,或者队友报来在建它(TeamStatus 同步的场地中心),或者队友在干 arena_build、人就在它附近
		public static bool InUse(Blueprint b) => b != null && (IsRunning && ReferenceEquals(b, _b) || MateOn(b));
		static bool MateOn(Blueprint b)
		{
			if (TeamStatus.MatesOnSite(b.X, b.Y).Count > 0) return true;
			foreach (var (_, mx, my) in TeamStatus.MatesDoingAt("arena_build"))
				if (mx >= b.Left - 30 && mx <= b.Right + 30 && my >= b.Top - 30 && my <= b.Bottom + 30) return true;
			return false;
		}

		// 旧蓝图:没完工、进度 0%、没人在建(进度先看,省得给每座都问一遍队友)
		public static bool Stale(Blueprint b) => b != null && !b.Finished && ProgressPct(b) == 0 && !InUse(b);

		// 【不给坐标时接着建哪一座】(11-19 鱼 bug 6):以前"离人最近的没建完的"。现在按
		//   ① 队友正在建的那座(TeamStatus 同步过来的场地中心;没同步到就看"在干 arena_build 的队友人在哪座附近");
		//   ② 有进度(>0%)的没建完的,离人近的先;
		//   ③ 进度 0% 的旧蓝图最后(选上了 note 里写清楚是旧蓝图、离多远、不想要怎么办)。
		// kind 空 = 不限种类。没有没建完的返回 null
		public static Blueprint PickResume(Player p, string kind, out string note)
		{
			note = "";
			var open = Sites().Where(b => !b.Finished && (string.IsNullOrEmpty(kind) || b.Kind == kind)).ToList();
			if (open.Count == 0) return null;
			int mx = p != null ? (int)(p.Center.X / 16f) : 0, my = p != null ? (int)(p.Center.Y / 16f) : 0;
			int Dist(Blueprint b) => System.Math.Abs(b.X - mx) + System.Math.Abs(b.Y - my);
			var mate = open.Where(MateOn).OrderBy(Dist).FirstOrDefault();
			if (mate != null)
			{
				var who = TeamStatus.MatesOnSite(mate.X, mate.Y);
				note = $"接着建队友正在建的 {Name(mate)}{(who.Count > 0 ? "(" + string.Join("、", who) + ")" : "")}";
				return mate;
			}
			var pct = open.ToDictionary(b => b, ProgressPct);
			var live = open.Where(b => pct[b] > 0).OrderBy(Dist).FirstOrDefault();
			if (live != null)
			{
				var skipped = open.Where(b => pct[b] == 0 && Dist(b) < Dist(live)).Select(Name).ToList();
				if (skipped.Count > 0) note = $"接着建 {Name(live)}(进度 {pct[live]}%);更近的 {string.Join("、", skipped)} 是进度 0% 的旧蓝图,跳过了";
				return live;
			}
			var old = open.OrderBy(Dist).First();
			note = $"能接着建的只有进度 0% 的旧蓝图 {Name(old)}(离你 {Dist(old)} 格,没铺过平台、没放过绳、没人在建)。"
				+ $"不是要建它的话:/arena_build_stop,给 kind 和 x、y 在别处新开;确认不要这条记录就 /arena_remove {{\"name\":\"{Name(old)}\"}}(只删记录不拆东西)";
			return old;
		}

		// 删记录以后同种场地的编号会往前挪(名字按同种里的先后数):返回"刷怪场2→刷怪场1"这种说明,没有挪的返回 ""
		public static string RenameNote(Blueprint gone)
		{
			if (gone == null) return "";
			var same = Blueprints.Of(gone.Kind).ToList();
			int at = same.FindIndex(o => ReferenceEquals(o, gone));
			if (at < 0 || at == same.Count - 1) return "";
			var moves = new List<string>();
			for (int i = at + 1; i < same.Count; i++) moves.Add($"{Title(gone.Kind)}{i + 1}→{Title(gone.Kind)}{i}");
			return "同种场地编号往前挪:" + string.Join("、", moves);
		}

		// 宝石树能扎根的地面:原版 GemTreeGroundTest(Conversion.Stone 或苔藓石),整块(不是半砖、斜坡),没被促动器收起
		public static bool StoneFloor(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return t.HasTile && !t.IsActuated && !t.IsHalfBlock && t.Slope == Terraria.ID.SlopeType.Solid
				&& (TileID.Sets.Conversion.Stone[t.TileType] || TileID.Sets.Conversion.Moss[t.TileType]);
		}

		// 这一层这一格做好了没:场地是平台,宝石农场是宝石树认的石头。
		// 原有的黑檀石/猩红石/珍珠石/苔藓石留着(主播 11-08:"黑檀石可以,树苗会生长,所以无所谓"),缺的补普通石块
		static bool LayerOk(Blueprint b, int x, int y) => Gem(b) ? StoneFloor(x, y) : Dd2Floor(b, y) ? SolidFloor(x, y) : IsPlatformTile(x, y);

		// 撒旦军队平台的底层是实心地板(11-18):原版守塔场地检查的"行人"只踩 WorldGen.SolidTile3(实心、没被促动、不是平台),两边各走满 60 格才过
		// 【所有场地最底层改成实心地板】(11-22 主播:"为了节省时间以及材料,所有平台最下一层,我希望改为实体方块以及火把的组合……
		// 最下层可以铺设2层任意物块(石头/土/雪/冰),如果有的选的话,尽量选择临近方块为铺平方块")。
		// 底边那一行和下面一行(封底,SealOn)都要整块实心:原地是整块地面就直接当地板(不挖不换),空着才补,补的方块按旁边的挑同种(FloorBlock)。
		// 火把照旧插在地板上面那一格。只管 11-22 起新开的场地(蓝图 Count 位 SolidBaseBit),老场地底层照旧是平台
		public static bool Dd2Floor(Blueprint b, int y) => b != null && SolidBase(b) && y == b.Bottom;
		public static bool SolidBase(Blueprint b) => b != null && !Gem(b) && (b.Kind == Blueprints.Dd2Arena || (b.Count & SolidBaseBit) != 0);
		static bool SolidBottom(Blueprint b) => Gem(b) || SolidBase(b);
		const int SolidBaseBit = 32;
		public static bool? WantSolidBase;   // /arena_build 的 "solid_base",新开场地时读(null = 开)
		// 整块实心(不是半砖、斜坡,没被促动器收起,不是平台)
		public static bool SolidFloor(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return t.HasTile && !t.IsActuated && !t.IsHalfBlock && t.Slope == Terraria.ID.SlopeType.Solid && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
		}
		static bool BottomOk(Blueprint b, int x) => Gem(b) ? StoneFloor(x, b.Bottom) : SolidFloor(x, b.Bottom);

		public static bool IsGemCrop(int type) => type == TileID.GemSaplings || type >= TileID.TreeTopaz && type <= TileID.TreeAmber;

		// 名字 = 种类 + 这一种里的第几座(按建的先后),和兴趣点里的一样
		public static string Name(Blueprint b)
		{
			int i = 0;
			foreach (var o in Blueprints.Of(b.Kind)) { i++; if (ReferenceEquals(o, b)) break; }
			return Title(b.Kind) + i;
		}

		public static Blueprint ByName(string name) =>
			Sites().FirstOrDefault(b => string.Equals(Name(b), name, System.StringComparison.OrdinalIgnoreCase));

		public static int Layers(Blueprint b) => b.Size;
		public static int LayerRow(Blueprint b, int k) => b.Bottom - GapOf(b) * k;
		public static int MidLayer(Blueprint b) => b.Size / 2;
		public static int TopLayerRow(Blueprint b) => LayerRow(b, b.Size - 1);
		// 整片清空时绳放到场地顶:最上层再往上那片要搭脚手架挖,人要能顺绳挂到那么高(挂绳时脚在绳顶下 3 行)
		public static int RopeTop(Blueprint b) => Full(b) ? b.Top : TopLayerRow(b) - RopeAbove;
		public static bool Full(Blueprint b) => (b.Count & 1) == 1;

		// 【封底、两侧围墙可选】(11-18 主播:"是否把最下层平台下方铺满实心方块、左右两侧铺一个柱子方块,都是可选项,限制人物不要跑离战斗平台,
		// 在地底下尤为重要,地表无所谓")。存在蓝图 Count 的高位里(低位 1 = 整片清空),存档和联机同步不用改格式:
		//   2 = 封底开、4 = 封底关;8 = 围墙开、16 = 围墙关;都没给 = 自动(地下开、地表关)。/arena_build {"seal":true|false,"walls":true|false}
		const int SealOnBit = 2, SealOffBit = 4, WallsOnBit = 8, WallsOffBit = 16;
		static bool Underground(Blueprint b) => b.Bottom > Main.worldSurface;
		public static bool SealOn(Blueprint b) => SolidBase(b) && b.Kind != Blueprints.Dd2Arena || (b.Count & SealOnBit) != 0 || (b.Count & SealOffBit) == 0 && Underground(b);
		public static bool WallsOn(Blueprint b) => IsArena(b) && ((b.Count & WallsOnBit) != 0 || (b.Count & WallsOffBit) == 0 && Underground(b));
		public static int OptionBits(bool? seal, bool? walls, int old) =>
			(old & ~(SealOnBit | SealOffBit | WallsOnBit | WallsOffBit))
			| (seal is bool s ? (s ? SealOnBit : SealOffBit) : old & (SealOnBit | SealOffBit))
			| (walls is bool w ? (w ? WallsOnBit : WallsOffBit) : old & (WallsOnBit | WallsOffBit));
		// /arena_build 这次给的封底、围墙选项(null = 没给,按蓝图里的/自动),Start 读
		public static bool? WantSeal, WantWalls;

		// 中线底部的地面行:底边那一行往下第一块能站的(绳不算)。底边本来就是地面(人站着开工)就是底边自己
		public static int GroundRow(Blueprint b)
		{
			// 宝石农场的绳从地面那排往上挂。11-08 宝石农场2 中线那一列地面原来是空洞,绳一路挂到洞底穿过地面那排,
			// 地面铺石头以后绳两边"要空着才爬得动"的两格变成了石头,放绳那步永远做不完(放了 0 根转圈)。
			// 中线脚下不是实心的话,Approach 先补一块石头
			if (SolidBottom(b)) return b.Bottom;
			for (int y = b.Bottom; y <= b.Bottom + MaxGroundBelow; y++)
				if (Predicates.IsGround(b.X, y) && !IsRope(b.X, y)) return y;
			return -1;
		}

		// 某一层要清的行(平台行上面):默认 3 行;full 模式一直清到上一层平台下面那行,最上层清到场地顶
		static IEnumerable<int> HeadRowsOf(Blueprint b, int k)
		{
			int row = LayerRow(b, k);
			int upTo = !Full(b) ? row - HeadRows : k + 1 < b.Size ? LayerRow(b, k + 1) + 1 : b.Top;
			for (int y = row - 1; y >= upTo; y--) yield return y;
		}

		// ── 选址 / 开工 ──

		enum Ph { Idle, Ground, Approach, Column, Layers, Dead, Done }
		enum Sub { None, Nav, Settle, Use, Pour, PourWait, Rope, Climb, Grab, StepOff, Chest, HopPlace }
		// 从远处走过来(复活、重开游戏)可能要一两分钟,所以寻路那一段不算
		const int NoProgressFrames = 60 * 60;
		static int _lastDone = -1, _idle;
		static int _stepDir = 1;
		static bool _columnNoted;

		static Ph _ph = Ph.Idle;
		static Sub _sub = Sub.None;
		static Blueprint _b;
		static string _kName = "";
		static int _k = -1, _tries, _deaths, _frames, _limit, _subFrames, _climbTo, _climbLast, _climbStall;
		static int _settleNudges;
		static int _settleFromX, _settleTo, _pourWait;
		static (int x, int y) _cur = (-1, -1);
		static bool _paused, _grabAfter, _useIsPlace, _useIsChop, _useIsTorch;
		// 预判够得着、原版却说够不着的那一格:下一步先走近再做,别算进跳过(跳过平台行的一格,后面的全没锚点)
		static (int x, int y) _closer = (-1, -1);
		static string _material = "", _fail = "";
		static int _placed, _dug, _chopped, _ropes, _pours, _pauses, _skippedN, _torches;
		static int _pauseRun, _pushUntil = -1, _pushes;
		const int MaxYieldFrames = 600, PushThroughFrames = 900, YieldWindowFrames = 600;
		static int _winFrames, _winPaused, _winYields;
		const int YieldCountMax = 5;
		const int FlyBackCols = 20, FlyBackRows = 30;
		public static bool YieldRatioOn = true;   // /combat_tune {"yieldratio":false} 关,对比用
		static readonly Dictionary<(int, int), int> _cellTries = new();
		static readonly Dictionary<(int, int), int> _pourTries = new();
		static readonly Dictionary<(int, int), string> _skip = new();
		static readonly List<string> _skipLog = new();
		static readonly List<string> _log = new();

		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;

		// 【两个人分着建同一座】(11-12 主播:联机两个 AI 建同一个战斗平台)。0 = 整座;-1 = 只做每层中线左边;+1 = 只做右边。
		// 建造器本来就不记进度、每步看地图,两边各做各的半边互不重复;中线的绳只归左半(-1)和整座(0)放,右半等绳好了再上层。
		// 一半做完不算整座完工:另一半也没活了才记 Finished
		public static int Part;
		public static string PartName => Part < 0 ? "左半" : Part > 0 ? "右半" : "";
		static bool DoSide(int side) => Part == 0 || Part == side;

		// 【帮队友建它那半边】(11-12 主播:自己那半做完了去帮另一个 AI)。Help = true 时 Part 是队友那一半。
		// 队友照常从上往下做,帮忙的【从下往上】做,两人在中间会合;帮忙的只做比队友当前那一级低一个层间距以上的级
		// (队友在哪一级由 TeamStatus 发过来),够不着下面没剩活了就收工。帮忙的不放中线绳
		public static bool Help;
		// part:help 加入队友那一半(11-22 起 Help 恒为 false,见 Start):队友还在这座上时不放中线绳
		public static bool JoinNoRope;
		// 【帮忙也能在同一层】(11-12 联机实测:场地改成从上往下建以后,队友做到最底层时帮手"下面"没有层了,1 秒就收工站着)。
		// 下面没活了就去队友正在做的那一层,从这一半的尽头往中线做,停在离队友 HelpGapCells 列的地方,两人相向会合
		static bool _helpOuter;
		const int HelpGapCells = 15;
		public static int LevelRow => IsRunning && _ph == Ph.Layers ? _k : -1;
		// 挑新的一级要在队友下面隔一个层间距以上;正在做的这一级只要队友还在它上面就做完
		// (11-12 实测只按"隔一层"判,队友下到上一层时手上那级做了一半就收工,剩下的又留给队友)
		static bool HelpOk(Level l, bool current = false)
		{
			if (!Help) return true;
			int mate = TeamStatus.MateRowOn(_b.X, _b.Y, Part);
			if (_helpOuter && mate >= 0 && l.Row == mate) return true;
			return mate < 0 || l.Row > mate + (current ? 0 : GapOf(_b));
		}

		public static string Outcome = "idle";   // idle running done stopped failed out_of_material:rope|platform time_up
		public static string Reason = "";
		public static Blueprint Current => _b;

		// 人挂在场地中线的绳上。这时走位让出来、施工也不为打架停手:停了就从半空掉下去
		public static bool Hanging
		{
			get
			{
				if (!IsRunning || _b == null || _paused) return false;
				var p = Main.LocalPlayer;
				return p != null && p.active && !p.dead && p.pulley && Predicates.PillarCol(p) == _b.X;
			}
		}

		// 【建场地要用手】(11-17 主播:"修战斗平台时无限刷怪导致战斗模式一直占用手")。没在让路、下一步或这一步要挥东西(挖/砍/铺/放绳/倒水)。
		// Combat 据此:远处不打人的怪不抢手;要打的时候和施工轮流用手(见 Combat.BuildTurn)
		public static bool WantsHand => IsRunning && _ph != Ph.Dead && !_paused && _b != null
			&& (_sub == Sub.None || _sub == Sub.Use || _sub == Sub.Pour || _sub == Sub.Rope || _passOn);
		// 施工做成了几格(铺/挖/砍/放绳/插火把),Combat 用它判断这一轮施工有没有做成一格
		public static int Progress => _placed + _dug + _chopped + _ropes + _torches + RopeLadder.Placed;

		// kind = arena/mobfarm;x,y 给了是中心。不给坐标:有没建完的同种场地就接着建,没有就以人脚下为底边中点新开
		// layers:这一座要几层(11-15 主播蜂后场地:"将平台缩减到4层"),高度跟着改成 层数×层间距;不给按种类默认。存进蓝图 Size,接着建照旧
		// replaceStale(11-19 克 bug 19):新场地只被进度 0% 的旧蓝图(Stale)挡着时,删掉那几条记录再开工(同种的直接顶替它,名字不变)
		public static bool Start(string kind, int? x, int? y, bool full, int seconds, int armCap, out string why, out string warn, int part = 0, bool help = false, int? layersWanted = null, bool replaceStale = false, bool widen = false)
		{
			why = ""; warn = "";
			_groundPick = "null"; _groundWhy = "";
			List<Blueprint> replaceList = null;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (!IsKind(kind)) { why = "kind 只能是 arena(战斗平台)、farm(刷怪场) 或 gemfarm(宝石农场)"; return false; }
			if (part != 0 && kind == Blueprints.GemFarm) { why = "宝石农场只有一层,不分左右半"; return false; }
			Stop("换一座");
			_keepFurn = WantKeepFurniture; WantKeepFurniture = null;
			Part = System.Math.Sign(part);
			// 【不要帮忙模式】(11-22 主播:"很明显,并不需要帮忙模式,直接发一个指令即可")。MasterTest 战斗平台1:克 part:help 被分到
			// 鱼那半边、按"从下往上、隔一层"挑级,站在 (4237,332) 把 40 多格外的格全记"够不着"跳过,dug=0;改发 part:left(和鱼同一半)
			// 40 秒挖 133、铺 25,两人一起往外推没打架(建造器每步看地图,做过的不重做)。
			// 现在 help 就等于普通接着建队友那一半,只是队友还在这座上时不放中线绳(两人同一列放绳会互相挖掉)
			Help = false;
			JoinNoRope = help && Part != 0;

			var (w, h, layers, gapK) = Spec(kind);
			if (layersWanted is int lw && kind != Blueprints.GemFarm)
			{
				if (lw < 2 || lw > 10) { why = "layers 要在 2~10 之间"; return false; }
				layers = lw;
				h = lw * gapK;
			}
			Blueprint plan = x.HasValue ? Blueprints.Find(kind, x, y) : Blueprints.Find(kind, null, null);
			// widen:建好了的窄撒旦平台也拿来加宽(Find 不给坐标只找没完工的,这里另找离人最近的那座)
			if (widen && kind == Blueprints.Dd2Arena && plan == null)
				plan = Blueprints.Of(kind).OrderBy(b => System.Math.Abs(b.X - Predicates.PillarCol(p)) + System.Math.Abs(b.Bottom - ActExecutor.OriginCy(p))).FirstOrDefault();
			if (widen && (plan == null || plan.Kind != Blueprints.Dd2Arena)) { why = "widen_needs_dd2:附近没有撒旦军队平台可加宽(widen 只给 kind dd2 用)"; return false; }
			bool resume = plan != null;
			if (resume && plan.Finished && !x.HasValue && !widen) resume = false;
			if (resume) _groundPick = $"{{\"mode\":\"resume\",\"bottom\":{plan.Bottom},\"reason\":\"接着建 {Name(plan)},底边用蓝图里的 {plan.Bottom}\"}}";
			if (resume && widen)
			{
				string wz = Widen(plan, w, replaceStale);
				if (wz != null) { why = wz; return false; }
				plan.Finished = false;
			}
			if (!resume)
			{
				int cx = x ?? Predicates.PillarCol(p);
				// 底边:给了 y 按 y(中心);不给 y(11-22 主播:"你错误的选择了地面,选择了一个相对较高的地形")按场地宽度里的地形自动挑(AutoBottom);
				// "ground":"feet" 或宝石农场照旧用脚踩的那一行。不用 OriginCy+1:站在半砖上 OriginCy 读低一行,底边会低一行(11-09)
				int bottom;
				if (y.HasValue) { bottom = y.Value + h / 2; _groundPick = $"{{\"mode\":\"given\",\"bottom\":{bottom},\"reason\":\"给了中心 y={y.Value},底边 = y + 高/2 = {bottom}\"}}"; }
				else if (GroundMode == "feet" || kind == Blueprints.GemFarm)
				{
					bottom = StandRow(p);
					_groundPick = $"{{\"mode\":\"feet\",\"bottom\":{bottom},\"reason\":\"{(kind == Blueprints.GemFarm ? "宝石农场" : "给了 ground:feet")},底边 = 脚踩的那一行 {bottom}\"}}";
				}
				else bottom = AutoBottom(p, cx, w, h, kind == Blueprints.Dd2Arena || (WantSolidBase ?? true), out _groundPick, out _groundWhy);
				int left = cx - w / 2;
				plan = new Blueprint
				{
					Kind = kind, X = cx, Y = bottom - h / 2, Size = layers, Count = (full ? 1 : 0) | (kind != Blueprints.GemFarm && (WantSolidBase ?? true) ? SolidBaseBit : 0),
					Left = left, Right = left + w - 1, Top = bottom - h + 1, Bottom = bottom,
				};
				plan.StandX = cx + 2;
				plan.StandY = LayerRow(plan, MidLayer(plan)) - 1;
				// 【压着 0% 的旧蓝图】(11-19 联机第五天 克 bug 19:撒旦军队平台被一条进度 0% 的"刷怪场1"记录挡住选址,
				// /arena_remove 又被克那边的 Claude Code 自动模式拦了)。旧蓝图 = 没完工、进度 0%、自己和队友都没在建(Stale)。
				// 不默认删:删记录会让同种场地后面的编号往前挪(刷怪场2 变刷怪场1),两个 AI 和记忆里都按名字叫,删不删让调用方说。
				//   没给 replace_stale:照常拒,但说清楚挡着的是哪条旧蓝图、怎么清;
				//   给了 "replace_stale":true、而且【只有】这几条旧蓝图挡着:同种的那条直接被新场地顶替(对象和名字不变,不挪编号),
				//   别的种类的删记录(不拆任何东西),warn 里写删了哪条、哪些编号挪了。还压着别的真工地就照常拒,一条都不删
				var stale = Sites().Where(o => plan.Left <= o.Right && plan.Right >= o.Left && plan.Top <= o.Bottom && plan.Bottom >= o.Top && Stale(o)).ToList();
				string bad = SiteProblem(plan, null, replaceStale && stale.Count > 0 ? stale : null);
				if (bad != null)
				{
					if (stale.Count > 0 && !replaceStale)
						bad += $"。其中 {string.Join("、", stale.Select(o => $"{Name(o)}({o.Left}..{o.Right},{o.Top}..{o.Bottom})"))} 是进度 0% 的旧蓝图(没铺过平台、没放过绳、没人在建):"
							+ "确认不要了就在这次 /arena_build 里加 \"replace_stale\":true(只删记录、不拆东西;同种场地直接顶替它的名字),"
							+ $"或者 /arena_remove {{\"name\":\"{Name(stale[0])}\"}};删记录后同种场地后面的编号会往前挪";
					else if (stale.Count > 0) bad += $"(旧蓝图 {string.Join("、", stale.Select(Name))} 没删:除了它们还有别的挡着)";
					if (_groundWhy.Length > 0) bad += $"。底边是自动选的:{_groundWhy}(要按脚下那一行建加 \"ground\":\"feet\",或给 x、y)";
					why = bad; return false;
				}
				// 真删/顶替放到下面所有检查(中线底下有没有地、有没有镐)都过了、要 Add 的时候再做,检查没过就什么都不动
				if (replaceStale && stale.Count > 0) replaceList = stale;
			}
			else if (plan.Finished)
			{
				// 给了坐标、点到一座建好的:照样核对一遍,缺的补上(被怪拆了、被人挖了)
				plan.Finished = false;
			}
			// 【接着建时 layers 也生效】(11-18 联机第四天:战斗平台2 鱼按默认 6 层开的工,我接着建时发 {"kind":"arena","layers":4},
			// 走的是"接着建"这条路,layers 只拿去算了新场地的高度、蓝图 Size 没动,照样按 6 层从上往下做;开工那行日志又打的是
			// 请求里的 4 层,看着像生效了)。接着建、层数和蓝图不一样 → 改蓝图:场地是从上往下建的,【最上层那一行不动】,
			// 往下数 layers 层定底边(缩了就把没建的下面几层去掉,加了就往下延,延出去的那片照样查压没压别的蓝图)
			if (resume && layersWanted is int want && !Gem(plan) && want != plan.Size)
			{
				string rz = Resize(plan, want);
				if (rz != null) { why = rz; return false; }
			}
			// 接着建时也按这次的清理方式(老场地是 rows,再建一遍默认就升成整片清空)
			if (resume) plan.Count = (plan.Count & ~1) | (full ? 1 : 0);
			plan.Count = OptionBits(WantSeal, WantWalls, plan.Count);
			WantSeal = WantWalls = null;

			_b = plan;
			if (GroundRow(_b) < 0) { why = $"中线 {_b.X} 列从底边 {_b.Bottom} 往下 {MaxGroundBelow} 行都没有地面,绳没处起。中心给低一点"; _b = null; return false; }
			string lack = Missing(p);
			if (lack.StartsWith("缺 镐")) { why = lack; _b = null; return false; }
			warn = lack;
			// 12-02 bug 1:开工前按蓝图扫一遍,当前镐力挖不动 / 不可破坏墙后面的格按种类汇总;多了(或挡在中线)直接 out_of_tool,不静默开工
			string toolFail = ToolScan(_b, p, true, out string toolWarn, out int toolDigTotal);
			if (toolFail != null) { why = toolFail; DiagLog.Write("[arena] 开工前查镐力:" + toolFail); _b = null; return false; }
			if (toolWarn.Length > 0) warn = warn.Length > 0 ? warn + ";" + toolWarn : toolWarn;

			if (!resume && replaceList != null)
			{
				// replace_stale(见上):同种的那条旧蓝图被新场地顶替(对象留在表里原位,名字不变),别的种类的删记录
				var reuse = replaceList.FirstOrDefault(o => o.Kind == kind);
				var notes = new List<string>();
				foreach (var o in replaceList.Where(o => !ReferenceEquals(o, reuse)))
				{
					string n = Name(o), rn = RenameNote(o);
					if (Dodge.SiteName == n) Dodge.ClearSite("旧蓝图删了");
					Forget(o);
					notes.Add($"删了旧蓝图记录 {n}(进度 0%,没拆东西{(rn.Length > 0 ? ";" + rn : "")})");
				}
				if (reuse != null)
				{
					notes.Add($"新场地顶替了旧蓝图 {Name(reuse)}(进度 0%,原范围 {reuse.Left}..{reuse.Right},{reuse.Top}..{reuse.Bottom}),名字不变");
					reuse.X = plan.X; reuse.Y = plan.Y; reuse.StandX = plan.StandX; reuse.StandY = plan.StandY;
					reuse.Left = plan.Left; reuse.Top = plan.Top; reuse.Right = plan.Right; reuse.Bottom = plan.Bottom;
					reuse.Size = plan.Size; reuse.Count = plan.Count; reuse.Finished = false;
					_builtCache.Remove(reuse);
					_b = plan = reuse;
				}
				else Blueprints.Add(_b);
				string sn = string.Join(";", notes);
				DiagLog.Write($"[arena] replace_stale:{sn}");
				warn = warn.Length > 0 ? sn + ";" + warn : sn;
			}
			else if (!resume) Blueprints.Add(_b);
			Reset();
			GroundMode = null;
			// 走过去清地形(11-22 主播,见 GroundStep):整片清空、露天的场地默认开;"walk_clear":false 关(照旧全靠层平台/站脚排够)
			_groundOn = (WantWalkClear ?? true) && GroundEligible(_b);
			WantWalkClear = null;
			_limit = System.Math.Max(60, seconds) * 60;
			_arm = 0;
			int need = NeededArm(_b, p);
			// 主播 11-07:比原版高 2 格就行。最多 +2,给了 arm 只能再调低;还够不着的地方(刷怪场最上面那片)照旧搭脚手架
			_arm = System.Math.Min(need, System.Math.Clamp(armCap >= 0 ? armCap : MaxArm, 0, MaxArm));
			Note($"施工手长 +{_arm} 格(不起站脚排要 +{need}{(armCap >= 0 ? ",上限 " + armCap : "")}),只在建场地时生效");
			Outcome = "running"; Reason = "";
			// 12-01 鱼 bug 2:场地里要留的床/箱子/家具先数一遍,写进日志和回包 warn
			_keptNote = KeptSummary(_b).note;
			if (_keptNote.Length > 0) { Note(_keptNote); warn = warn.Length > 0 ? warn + ";" + _keptNote : _keptNote; }
			_toolWarn = toolWarn; _toolDigTotal = toolDigTotal;
			if (_toolWarn.Length > 0) Note(_toolWarn);
			// 12-01 克 bug K22:开工建造时把场地框关了(以前 /arena_go 开的框一直留着,人去别处干活打完怪被拉回平台中层)。守塔时框归撒旦军队管
			if (Dodge.SiteName.Length > 0 && !Dd2Defense.IsRunning) Dodge.ClearSite("开工建场地");
			Note($"{(resume ? "接着建" : "开工")} {Name(_b)}{(Help ? $"(帮队友做{PartName},从下往上,只做它下面隔一层以上的级,不放绳)" : Part != 0 ? $"(只做{PartName},另一半给队友{(Part > 0 ? ",中线绳等队友放" : "")})" : "")} 中心({_b.X},{_b.Y}) 范围 x{_b.Left}..{_b.Right} y{_b.Top}..{_b.Bottom}"
				// 层数打蓝图里的(11-18:以前打请求里的 layers,接着建时蓝图其实还是 6 层,日志却写 4 层)
				+ $" 层距{GapOf(_b)} 封底{(SealOn(_b) ? "开" : "关")} 围墙{(WallsOn(_b) ? "开" : "关")}" + $" {_b.Size}层(行 {string.Join(",", Enumerable.Range(0, _b.Size).Select(k => LayerRow(_b, k)))}) 绳 {_b.X} 列 {RopeTop(_b)}..{GroundRow(_b) - 1}"
				+ $" 清理={(Full(_b) ? "整片挖空" : "平台上3行")} 中层站位({_b.StandX},{_b.StandY}){(warn.Length > 0 ? " 注意:" + warn : "")}");
			if (_groundWhy.Length > 0) Note(_groundWhy);
			Note(_groundOn ? "先走过去清地形:人站在原有的地上从高往低削,树走到根部砍,够不着的留给层平台" : "不走过去清地形(" + (Full(_b) ? "场地顶上不是露天/帮忙/关了" : "只清平台上3行") + ")");
			Go(Ph.Approach);
			return true;
		}

		// ── 【只算不开工 + 工作量预估】(11-23 大师第一天 克 体验 3:"宝石树场 100×18 全是实心石头,开工前没有提示要挖多少格、大概多久")──
		// /arena_build {"preview":true,...}、/gem_farm {"action":"preview"}:和开工同一套选址(接着建哪座 / 新开在哪、自动底边),
		// 不建蓝图、不停手上的活、不动人。数要挖的实心格(按身上最好的镐算每格几帧,DigTable.CostFrames)、要铺的平台/地板方块、绳、火把,
		// 估一个总时间。估时系数是 11-22 实测折出来的:挖一格除了挥镐再加约 4 帧走动对准,铺/放一格约 20 帧(含沿层走)
		const int EstDigOverhead = 4, EstPlaceFrames = 20, EstTreeFrames = 90;
		public static string PreviewJson(string kind, int? x, int? y, bool full, int? layersWanted)
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return "{\"ok\":false,\"error\":\"no_player\"}";
			if (!IsKind(kind)) return "{\"ok\":false,\"error\":\"bad_kind\"}";
			var (w, h, layers, gapK) = Spec(kind);
			if (layersWanted is int lw && kind != Blueprints.GemFarm && lw >= 2 && lw <= 10) { layers = lw; h = lw * gapK; }
			Blueprint plan = x.HasValue ? Blueprints.Find(kind, x, y) : Blueprints.Find(kind, null, null);
			bool resume = plan != null && !(plan.Finished && !x.HasValue);
			string pick = "null", why = "", problem = "";
			if (!resume)
			{
				int cx = x ?? Predicates.PillarCol(p);
				int bottom;
				if (y.HasValue) bottom = y.Value + h / 2;
				else if (GroundMode == "feet" || kind == Blueprints.GemFarm) bottom = StandRow(p);
				else bottom = AutoBottom(p, cx, w, h, kind == Blueprints.Dd2Arena || (WantSolidBase ?? true), out pick, out why);
				int left = cx - w / 2;
				plan = new Blueprint
				{
					Kind = kind, X = cx, Y = bottom - h / 2, Size = layers, Count = (full ? 1 : 0) | (kind != Blueprints.GemFarm && (WantSolidBase ?? true) ? SolidBaseBit : 0),
					Left = left, Right = left + w - 1, Top = bottom - h + 1, Bottom = bottom,
				};
				plan.StandX = cx + 2; plan.StandY = LayerRow(plan, MidLayer(plan)) - 1;
				problem = SiteProblem(plan) ?? "";
			}
			// 数工作量
			// 【估时只算挥镐】(12-01 鱼 bug 9:预览「挖 13015 格、283 分钟」,实际两人 + 主播炸 26 分钟建完)。以前每格用寻路的
			// DigTable.CostFrames,里面带寻路"后果代价"(蜂巢/蜂蜜 +1000、地牢砖 +600、头顶每格沙 +240),丛林场地一格就算成十几秒;
			// 树按每一格干算一次 20 帧;也不管几个人在建。现在:挖 = 纯挥镐帧(DigTable.SwingFrames,不改寻路用的 CostFrames)+ 走动对准;
			// 树按棵(树根)算,一棵砍一次整棵倒;回包同时给单人和 N 人(自己 + TeamStatus 里在建/帮建这座的队友)两个数
			var keepF = _keepFurn; _keepFurn = WantKeepFurniture;
			var kept = KeptSummary(plan);
			int dig = 0, unmineable = 0, clutter = 0, plats = 0, floor = 0, torches = 0, trees = 0, treeCells = 0;
			long digFrames = 0, oldFrames = 0;
			var roots = new HashSet<(int, int)>();
			var bestPick = DigTable.BestPick(p);
			for (int xx = plan.Left; xx <= plan.Right; xx++)
				for (int yy = plan.Top; yy <= plan.Bottom; yy++)
				{
					if (!Predicates.InBounds(xx, yy)) continue;
					bool center = xx == plan.X;
					if (IsLayerRow(plan, yy) && !center)
					{
						if (!LayerOk(plan, xx, yy)) { if (Dd2Floor(plan, yy) || Gem(plan)) floor++; else plats++; }
						if (IsTorchCol(plan, xx) && !(Main.tile[xx, yy - 1].HasTile && TileID.Sets.Torch[Main.tile[xx, yy - 1].TileType])) torches++;
					}
					var t = Main.tile[xx, yy];
					if (!t.HasTile) continue;
					bool dirty = center ? !IsRope(xx, yy) && !Untouchable(xx, yy) : Dirty(plan, xx, yy, null);
					if (!dirty) continue;
					if (Terrain(xx, yy))
					{
						int f = bestPick == null ? DigTable.Unmineable : DigTable.SwingFrames(xx, yy, bestPick, p.pickSpeed);
						if (f >= DigTable.Unmineable) unmineable++;
						else { dig++; digFrames += f + EstDigOverhead; oldFrames += DigTable.CostFrames(xx, yy) + EstDigOverhead; }
					}
					else if (IsTreeCell(xx, yy))
					{
						// 树:顺着这一列往下找树根(第一格不是树的上面那格),同一棵只算一次
						treeCells++;
						int ry = yy;
						while (ry + 1 < Main.maxTilesY && IsTreeCell(xx, ry + 1)) ry++;
						int rx = xx, rry = ry;
						ItemUseCoordinator.TrySnapTree(ref rx, ref rry);
						if (roots.Add((rx, rry))) trees++;
					}
					else clutter++;
				}
			// 12-02 bug 1:和开工同一套"镐力够不够"检查(预览不分左右半,整座扫)
			string toolFail = ToolScan(plan, p, false, out string toolWarn, out _);
			_keepFurn = keepF;
			if (SolidBase(plan) && SealOn(plan))
				for (int xx = plan.Left; xx <= plan.Right; xx++) if (!Predicates.IsWall(xx, plan.Bottom + 1)) floor++;
			int ropeNeed = 0, g = GroundRow(plan);
			if (g >= 0) for (int yy = g - 1; yy >= RopeTop(plan); yy--) if (!IsRope(plan.X, yy)) ropeNeed++;
			long frames = digFrames + (long)trees * EstTreeFrames + (long)(clutter + plats + floor + torches + ropeNeed) * EstPlaceFrames;
			long oldEst = oldFrames + (long)(clutter + treeCells + plats + floor + torches + ropeNeed) * EstPlaceFrames;
			int minutes = (int)System.Math.Ceiling(frames / 3600.0);
			// 几个人在建:自己 + 在这座上的队友(TeamStatus 同步的场地中心;没同步到就数在干 arena_build、人在场地附近的)。
			// 新开的场地没人在上面:联机有队友在线时另给一个"两人分半"的数
			int mates = TeamStatus.MatesOnSite(plan.X, plan.Y).Count;
			if (mates == 0)
				foreach (var (_, mx, my) in TeamStatus.MatesDoingAt("arena_build"))
					if (mx >= plan.Left - 30 && mx <= plan.Right + 30 && my >= plan.Top - 30 && my <= plan.Bottom + 30) mates++;
			int builders = 1 + mates;
			int online = 0;
			if (Main.netMode != NetmodeID.SinglePlayer) for (int i = 0; i < Main.maxPlayers; i++) if (Main.player[i] != null && Main.player[i].active) online++;
			int teamN = builders > 1 ? builders : System.Math.Max(1, System.Math.Min(online, 2));
			long teamFrames = frames / teamN;
			int teamMin = (int)System.Math.Ceiling(teamFrames / 3600.0);
			DiagLog.Write($"[arena] 预览估时 {(resume ? Name(plan) : $"新场地({plan.X},{plan.Y})")}:挥镐 {frames / 60} 秒(单人)/ {teamFrames / 60} 秒({teamN} 人);旧算法(寻路代价+树按格){oldEst / 60} 秒;树 {trees} 棵 {treeCells} 格");
			var pk = BestTool(p, it => it.pick);
			string pickName = pk.slot >= 0 ? $"{p.inventory[pk.slot].Name}(镐力{pk.power})" : "没有镐";
			// 材料:借 Missing 算(它读 _b),算完换回去。HTTP 在主线程同步跑,和 Tick 不交错
			var keep = _b; _b = plan;
			string lack;
			try { lack = Missing(p); } finally { _b = keep; }
			string note = $"要挖 {dig} 格实心{(unmineable > 0 ? $"(另有 {unmineable} 格现在挖不了:多半是上面压着树/箱子,砍了树就能挖;镐力不够的会跳过)" : "")}、砍树 {trees} 棵、清 {clutter} 格杂物(草/火把…)、铺平台 {plats} 块"
				+ (floor > 0 ? (Gem(plan) ? $"、地面石块 {floor} 块" : $"、地板方块 {floor} 块") : "") + $"、绳 {ropeNeed} 根、火把 {torches} 支;按身上最好的镐 {pickName} 单人约 {minutes} 分钟"
				+ (teamN > 1 ? $",{teamN} 人{(builders > 1 ? "(在建的)" : "分左右半(part left/right)")}一起约 {teamMin} 分钟" : "")
				+ "(只算挥镐和铺放,不算打怪让路、赶路;炸药炸开的更快)"
				+ (kept.note.Length > 0 ? "。" + kept.note : "")
				+ (toolFail != null ? "。开工会被拒 " + toolFail : toolWarn.Length > 0 ? "。" + toolWarn : "");
			var sb = new StringBuilder();
			sb.Append("{\"ok\":true,\"preview\":true,\"kind\":\"").Append(kind).Append("\",\"resume\":").Append(resume ? "true" : "false")
			  .Append(",\"name\":\"").Append(resume ? Esc(Name(plan)) : "").Append('"')
			  .Append(",\"center\":[").Append(plan.X).Append(',').Append(plan.Y).Append(']')
			  .Append(",\"rect\":{\"left\":").Append(plan.Left).Append(",\"top\":").Append(plan.Top).Append(",\"right\":").Append(plan.Right).Append(",\"bottom\":").Append(plan.Bottom).Append('}')
			  .Append(",\"layers\":").Append(plan.Size).Append(",\"solid_base\":").Append(SolidBase(plan) ? "true" : "false")
			  .Append(",\"ground_pick\":").Append(resume ? $"{{\"mode\":\"resume\",\"bottom\":{plan.Bottom}}}" : pick)
			  .Append(",\"site_problem\":\"").Append(Esc(problem)).Append('"')
			  .Append(",\"missing\":\"").Append(Esc(lack)).Append('"')
			  .Append(",\"out_of_tool\":\"").Append(Esc(toolFail ?? "")).Append('"')   // 非空 = 真开工会被拒(12-02 bug 1)
			  .Append(",\"tool_warn\":\"").Append(Esc(toolWarn)).Append('"')
			  .Append(",\"work\":{\"dig\":").Append(dig).Append(",\"unmineable\":").Append(unmineable).Append(",\"clutter\":").Append(clutter)
			  .Append(",\"platforms\":").Append(plats).Append(",\"floor_blocks\":").Append(floor).Append(",\"ropes\":").Append(ropeNeed).Append(",\"torches\":").Append(torches)
			  .Append(",\"trees\":").Append(trees).Append('}')
			  .Append(",\"kept\":{\"beds\":").Append(kept.beds).Append(",\"chests\":").Append(kept.boxes).Append(",\"furniture\":").Append(kept.furn)
			  .Append(",\"spawn_beds\":[").Append(string.Join(",", kept.spawnBeds.Select(s => "\"" + Esc(s) + "\""))).Append("],\"note\":\"").Append(Esc(kept.note)).Append("\"}")
			  .Append(",\"pick\":\"").Append(Esc(pickName)).Append('"')
			  .Append(",\"estimate_seconds\":").Append(frames / 60)
			  .Append(",\"estimate_seconds_solo\":").Append(frames / 60)
			  .Append(",\"builders\":").Append(builders)
			  .Append(",\"estimate_team_size\":").Append(teamN)
			  .Append(",\"estimate_seconds_team\":").Append(teamFrames / 60)
			  .Append(",\"estimate_note\":\"").Append(Esc(note)).Append("\"}");
			return sb.ToString();
		}

		static int _deathMark = -1;

		static void Reset()
		{
			_sub = Sub.None; _k = -1; _kName = ""; _tries = 0; _deaths = 0; _frames = 0; _paused = false; _deathMark = -1; _settleNudges = 0;
			// 计划缓存、看门狗、走近标记都跟着场地换:11-07 刚建完刷怪场3 接着建战斗平台,拿了上一座的计划(行 410)去爬,失败
			_plan = null; _planFrame = -1000; _lastDone = -1; _idle = 0; _backStep = 0; _altarNoted = false; _treeNoted = false; _lastWork = (-1, -1, -1); _lastWorkTried = false; _closer = (-1, -1); _lastWhy.Clear(); _columnNoted = false;
			_material = ""; _fail = "";
			_placed = _dug = _chopped = _ropes = _pours = _pauses = _skippedN = _torches = 0;
			_pauseRun = 0; _pushUntil = -1; _pushes = 0; _winFrames = 0; _winPaused = 0; _winYields = 0; _threatWho = ""; _entryTries = 0;
			_npcHouse.Clear(); _npcHouseFrame = -100000; _npcHouseNote = "";
			_cellTries.Clear(); _pourTries.Clear(); _skip.Clear(); _retried.Clear(); _drain = 0; _drainNext = 0; _skipLog.Clear(); _log.Clear();
			_walkways.Clear();
			_toolSkips.Clear(); _toolNeed.Clear(); _wallSkips = 0; _toolWarn = ""; _toolDigTotal = 0;   // 12-02 bug 1
			_gapMode = false; _gapTries.Clear();                                                         // 12-02 bug 10
			_yieldGround = (-1, -1); _yieldSpot = (-1, -1, -1); _yieldSpotTried = true; _yieldOnRope = false;
			_cur = (-1, -1);
			_groundDone = false; _gCands = null; _gFrame = -1000; _gNavTried.Clear(); _gUnreach.Clear(); _gCloser.Clear(); _oorTries.Clear(); _gNavTarget = (-1, -1); _gNavTimedOut = false; _gStartFrame = -1; _gFailRun = 0; _gFailMark = -1; _hopTries = 0; _mateWait = 0; _gDug0 = 0; _gChop0 = 0; _gNote = ""; _passOn = false; _passN = 0;
		}

		// ── 【自动选底边】(11-22 主播:"你错误的选择了地面,选择了一个相对较高的地形","很多情况下需要人工指导")──
		// 以前不给 y 时底边 = 脚踩的那一行。MasterTest 雪原人站在小山顶 (4330,316),整座场地就架在山顶高度,两边的雪原低地在 331~334。
		// 现在对脚下上下各 GroundUp/GroundDown 行里的每个候选底边 B,把场地宽度里每一列算一遍:
		//   挖 = 场地框(B-高+1 .. B)里的实心地形格数(整片清空都要挖掉;底层那行是地面的也要挖了换平台);
		//   悬空 = 底层平台下面(B+1 往下)连着几格空的,单列最多算 HangCap(深坑、悬崖那几列不至于把底边拽下去);
		//   泡水 = 底层上面 3 行(人站的地方)有液体的格,算 2 倍。
		// 取 挖 + 3×悬空 + 2×泡水 最少的 B(一样多取低的)。悬空算 3 倍:底层下面空着,人从平台边上/按下掉下去就出了场地,
		// 怪堆在下面;挖只是一次性的施工时间。按一格换一格,相当于取地表高度"从低往高数 3/4 处"那一档:
		// 场地里四分之一以上的列是低地,底边就落在低地上,小山挖掉;不会因为人站在山顶就整座架高。
		// (11-22 MasterTest 雪原中心 4330 那 300 列:挖:悬空 = 1:1 选到 314,和站山顶差不多;2 倍 330;3 倍 331,低地是 331~333)
		// 最省的是平台直接压在地面上一行(地面行-1:不用挖地面那一行、下面也没空)。
		// 地下的场地同一个算法:框里岩石最少、底层下面别悬空(落在洞底)。撒旦军队平台底层要实心:底边就是地面那一行时不用补。
		// 回包 ground_pick 里有挑中的底边、为什么、这片地表的轮廓和"按脚下建"要挖/悬空多少,方便人检查
		const int GroundUp = 40, GroundDown = 40, HangCap = 12, HangW = 3, WetRows = 3, WetW = 2;
		public static string GroundMode;      // /arena_build 的 "ground":"feet"/"auto"(null = auto),Start 读完清掉
		public static bool? WantWalkClear;    // /arena_build 的 "walk_clear",Start 读完清掉
		static string _groundPick = "null", _groundWhy = "";

		// 地形实心格(挖/踩):实心、不是平台、没被促动器收起。树、草、藤、火把不算
		static bool Terrain(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
		}

		static int AutoBottom(Player p, int cx, int w, int h, bool solidFloor, out string json, out string why)
		{
			int feet = StandRow(p);
			int left = cx - w / 2, right = left + w - 1;
			int bMin = System.Math.Max(feet - GroundUp, 45 + h), bMax = System.Math.Min(feet + GroundDown, Main.maxTilesY - 45 - MaxGroundBelow);
			if (bMin > bMax)
			{
				why = $"自动选底边没有可选的行,按脚下 {feet}";
				json = $"{{\"mode\":\"feet\",\"bottom\":{feet},\"reason\":\"{Esc(why)}\"}}";
				return feet;
			}
			int y0 = bMin - h + 1, y1 = bMax + HangCap + 1, n = y1 - y0 + 1, nb = bMax - bMin + 1;
			var dig = new int[nb]; var hang = new int[nb]; var wet = new int[nb];
			var colDig = new int[nb]; var colHang = new int[nb]; var colFlush = new int[nb]; var maxDig = new int[nb];
			var pre = new int[n + 1]; var airRun = new int[n + 1];
			var surf = new List<(int x, int g)>();
			int openTop = 0, cols = 0;
			for (int x = System.Math.Max(left, 42); x <= System.Math.Min(right, Main.maxTilesX - 43); x++)
			{
				cols++;
				for (int i = 0; i < n; i++) pre[i + 1] = pre[i] + (Terrain(x, y0 + i) ? 1 : 0);
				airRun[n] = 0;
				for (int i = n - 1; i >= 0; i--) airRun[i] = Terrain(x, y0 + i) ? 0 : 1 + airRun[i + 1];
				// 地表轮廓(只给人看):从最上面往下,先过掉实心的(地下时),再过掉空的,第一块实心
				int s = 0;
				while (s < n && Terrain(x, y0 + s)) s++;
				if (s == 0) openTop++;
				while (s < n && !Terrain(x, y0 + s)) s++;
				surf.Add((x, s < n ? y0 + s : -1));
				for (int b = bMin; b <= bMax; b++)
				{
					int j = b - bMin, bi = b - y0, top = b - h + 1 - y0;
					// 实心地板(11-22 起所有场地;撒旦军队平台本来就是):底边那行和下面一行是地面就不用动,空着一格补一块(算 1),
					// 悬空从地板下面那行再往下数。平台底层:底边那行有实心也要挖了换平台
					int d = solidFloor ? pre[bi] - pre[top] + (Terrain(x, b) ? 0 : 1) + (Terrain(x, b + 1) ? 0 : 1) : pre[bi + 1] - pre[top];
					int hg = solidFloor ? (Terrain(x, b + 1) ? 0 : System.Math.Min(HangCap, airRun[bi + 2])) : System.Math.Min(HangCap, airRun[bi + 1]);
					int wt = 0;
					for (int r = b - WetRows; r < b; r++) if (Predicates.InBounds(x, r) && !Terrain(x, r) && Main.tile[x, r].LiquidAmount > 0) wt++;
					dig[j] += d; hang[j] += hg; wet[j] += wt;
					int dOnly = solidFloor ? pre[bi] - pre[top] : d;
					if (dOnly > (solidFloor ? 0 : 1)) colDig[j]++; else if (hg > 0) colHang[j]++; else colFlush[j]++;
					if (d > maxDig[j]) maxDig[j] = d;
				}
			}
			// 中线那列底边往下 MaxGroundBelow 行里要有地(绳从那里起),没有的 B 不选
			bool CenterOk(int b)
			{
				for (int yy = b; yy <= b + MaxGroundBelow; yy++) if (Predicates.IsGround(cx, yy) && !IsRope(cx, yy)) return true;
				return false;
			}
			int best = -1; long bestCost = long.MaxValue;
			for (int b = bMax; b >= bMin; b--)
			{
				int j = b - bMin;
				long c = dig[j] + (long)HangW * hang[j] + (long)WetW * wet[j];
				if (c < bestCost && CenterOk(b)) { bestCost = c; best = b; }
			}
			if (best < 0)
			{
				why = $"自动选底边:中线 {cx} 列附近都没有地,按脚下 {feet}";
				json = $"{{\"mode\":\"feet\",\"bottom\":{feet},\"reason\":\"{Esc(why)}\"}}";
				return feet;
			}
			int bj = best - bMin;
			bool feetIn = feet >= bMin && feet <= bMax;
			int fj = feet - bMin;
			// 轮廓分段:相邻列地表差 2 行以内并成一段,短于 6 列的并进前一段;最多列 8 段
			string profile = "";
			if (openTop * 2 >= cols)
			{
				var segs = new List<(int x0, int x1, int lo, int hi)>();
				foreach (var (sx, g) in surf)
				{
					if (g < 0) continue;
					if (segs.Count > 0 && System.Math.Abs(g - (segs[^1].lo + segs[^1].hi) / 2) <= 2 && sx == segs[^1].x1 + 1)
					{ var q = segs[^1]; segs[^1] = (q.x0, sx, System.Math.Min(q.lo, g), System.Math.Max(q.hi, g)); }
					else segs.Add((sx, sx, g, g));
				}
				for (int i = segs.Count - 1; i > 0; i--)
					if (segs[i].x1 - segs[i].x0 < 5)
					{ var a = segs[i - 1]; var q = segs[i]; segs[i - 1] = (a.x0, q.x1, System.Math.Min(a.lo, q.lo), System.Math.Max(a.hi, q.hi)); segs.RemoveAt(i); }
				profile = string.Join(",", segs.Take(8).Select(q => $"{q.x0}..{q.x1}:{(q.lo == q.hi ? q.lo.ToString() : q.lo + "~" + q.hi)}")) + (segs.Count > 8 ? ",…" : "");
			}
			why = $"自动选底边 {best}(人脚踩 {feet}):按\"挖的实心格{(solidFloor ? " + 补地板的方块" : "")} + 3×底层悬空格 + 2×泡水格\"最少挑(悬空比挖坏:底层下面空着{(solidFloor ? "要一格格补方块,怪在下面刷" : ",人掉下去就出了场地")})。{(solidFloor ? "底层是两行实心地板(原地的地面直接用)。" : "")}底边 {best}:贴地 {colFlush[bj]} 列、要挖 {colDig[bj]} 列(共挖 {dig[bj]} 格,最深一列 {maxDig[bj]})、悬空 {colHang[bj]} 列(共 {hang[bj]} 格)、泡水 {wet[bj]} 格"
				+ (feetIn ? $";按脚下 {feet} 建要挖 {dig[fj]}、悬空 {hang[fj]}、泡水 {wet[fj]}" : "")
				+ (profile.Length > 0 ? $"。场地 {left}..{right} 地表行(列..列:行):{profile}" : $"。场地顶上不是露天(地下),按框里岩石最少挑");
			json = $"{{\"mode\":\"auto\",\"bottom\":{best},\"feet_row\":{feet},\"dig\":{dig[bj]},\"hang\":{hang[bj]},\"wet\":{wet[bj]},\"cols_flush\":{colFlush[bj]},\"cols_dig\":{colDig[bj]},\"cols_hang\":{colHang[bj]},\"max_dig\":{maxDig[bj]}"
				+ (feetIn ? $",\"feet_dig\":{dig[fj]},\"feet_hang\":{hang[fj]},\"feet_wet\":{wet[fj]}" : "")
				+ $",\"profile\":\"{Esc(profile)}\",\"reason\":\"{Esc(why)}\"}}";
			return best;
		}

		// 选址拒绝的情况:出界、压着别的蓝图、压着 NPC 的家。self = 改层数时它自己(不算重叠)
		// ignore = 这次要顶掉的 0% 旧蓝图(replace_stale,11-19),不算重叠
		static string SiteProblem(Blueprint b, Blueprint self = null, ICollection<Blueprint> ignore = null)
		{
			if (b.Left - 2 < 41 || b.Right + 2 > Main.maxTilesX - 42 || b.Top - 2 < 41 || b.Bottom + MaxGroundBelow > Main.maxTilesY - 42)
				return "out_of_world:场地出了世界边界";
			// 宝石树苗只在地表层以下长(原版靠地下随机更新,主播 11-08 也提醒了):苗占地面上面两格,两格都要在地表线以下
			if (Gem(b) && b.Bottom - 2 <= (int)Main.worldSurface)
				return $"above_surface:宝石树只在地表层以下长,地面行 {b.Bottom} 要比地表线 {(int)Main.worldSurface} 低至少 3 行,往下走一点再建";
			if (Blueprints.ShaftClash(b.Left, b.Top, b.Right, b.Bottom) is { Length: > 0 } shaft) return shaft;
			// 压着别的蓝图(11-18 鱼报"试了 4 个点都 overlaps_blueprint",查 DSH 记录那 4 次其实是 tb_build_house,
			// 回包只有一个词、不说和谁、往哪挪;场地这里同一个问题)。现在带上那座的名字、范围,
			// 和"中心 x 改成多少能避开"(场地用中心坐标,整体平移 dx 中心也平移 dx)
			string ov = Blueprints.OverlapWhy(b.Left, b.Top, b.Right, b.Bottom, b.X, "中心 x", self, ignore);
			if (ov.Length > 0) return ov;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || !n.townNPC || n.homeless) continue;
				if (n.homeTileX >= b.Left - 2 && n.homeTileX <= b.Right + 2 && n.homeTileY >= b.Top - 2 && n.homeTileY <= b.Bottom + 2)
					return $"npc_home_in_site:{n.TypeName}的家({n.homeTileX},{n.homeTileY})在场地里,换个位置";
			}
			return null;
		}

		// 撒旦军队平台原地加宽到 w(见 Dd2Width):中线 X、层、座子不动,左右边界对称往外扩;扩出来那片照样核对选址(不算自己)
		static string Widen(Blueprint b, int w, bool replaceStale = false)
		{
			int left = b.X - w / 2, right = left + w - 1;
			if (b.Left <= left && b.Right >= right) return $"already_wide:{Name(b)} 已经是 {b.Right - b.Left + 1} 宽({b.Left}..{b.Right}),不用加宽";
			var probe = new Blueprint { Kind = b.Kind, X = b.X, Y = b.Y, Size = b.Size, Count = b.Count, Left = System.Math.Min(left, b.Left), Right = System.Math.Max(right, b.Right), Top = b.Top, Bottom = b.Bottom, StandX = b.StandX, StandY = b.StandY };
			string bad = SiteProblem(probe, b);
			// 只被进度 0% 的旧蓝图挡着(11-19 MPTest:撒旦军队平台1 往左加宽压着 0% 的刷怪场1):给了 replace_stale 就删那几条记录(不拆东西),和新开场地一样
			var stale = Sites().Where(o => !ReferenceEquals(o, b) && probe.Left <= o.Right && probe.Right >= o.Left && probe.Top <= o.Bottom && probe.Bottom >= o.Top && Stale(o)).ToList();
			if (bad != null && replaceStale && stale.Count > 0 && SiteProblem(probe, b, stale) == null)
			{
				foreach (var o in stale) { string sn = Name(o), rn = RenameNote(o); if (Dodge.SiteName == sn) Dodge.ClearSite("旧蓝图删了"); Forget(o); Note($"加宽时删了旧蓝图记录 {sn}(进度 0%,没拆东西{(rn.Length > 0 ? ";" + rn : "")})"); }
				bad = null;
			}
			if (bad != null) return $"widen_blocked:{Name(b)} 加宽到 {probe.Left}..{probe.Right} 不行:{bad}"
				+ (stale.Count > 0 && !replaceStale ? $"。其中 {string.Join("、", stale.Select(Name))} 是进度 0% 的旧蓝图,确认不要了就加 \"replace_stale\":true(只删记录不拆东西)" : "");
			int oldL = b.Left, oldR = b.Right;
			b.Left = probe.Left; b.Right = probe.Right;
			_builtCache.Remove(b);
			Note($"加宽 {Name(b)}:{oldL}..{oldR}({oldR - oldL + 1} 宽)→ {b.Left}..{b.Right}({b.Right - b.Left + 1} 宽),中线 {b.X}、层、座子不动;加出来那片清场铺地板");
			return null;
		}

		// 接着建时改层数(见 Start):最上层那一行和场地顶不动,底边 = 最上层 + 层间距×(层数-1)。
		// 往下延的先核对选址(不算自己);中线底下要有地(GroundRow)。都过了才改蓝图,改完联机照常同步(Blueprints.ApplySync 认得出是同一座)
		static string Resize(Blueprint b, int want)
		{
			if (want < 2 || want > 10) return "layers 要在 2~10 之间";
			int gap = GapOf(b), top = TopLayerRow(b);
			int bottom = top + gap * (want - 1);
			var probe = new Blueprint
			{
				Kind = b.Kind, X = b.X, Y = bottom - want * gap / 2, Size = want, Count = b.Count,
				Left = b.Left, Right = b.Right, Top = b.Top, Bottom = bottom, StandX = b.StandX,
			};
			if (bottom > b.Bottom && SiteProblem(probe, b) is string bad) return "layers_resize:往下延到行 " + bottom + " 不行:" + bad;
			if (GroundRow(probe) < 0) return $"layers_resize:改成 {want} 层后底边是行 {bottom},中线 {b.X} 列往下 {MaxGroundBelow} 行都没有地面,绳没处起";
			int oldSize = b.Size, oldBottom = b.Bottom;
			b.Size = want;
			b.Bottom = bottom;
			b.Y = probe.Y;
			b.StandY = LayerRow(b, MidLayer(b)) - 1;
			_builtCache.Remove(b);
			Note($"改层数 {Name(b)}:{oldSize} 层(底边行 {oldBottom}) → {want} 层(行 {string.Join(",", Enumerable.Range(0, want).Select(k => LayerRow(b, k)))}),最上层行 {top} 不动");
			return null;
		}

		// ── 已经建好的层(11-18 联机第四天)──
		// 神圣地的战斗平台2 蓝图 6 层(行 514..464),只从上往下铺了 464、474 两层,475 行土块封底。
		// /arena_go 的框和站位按蓝图全部层算:站位是第 4 层(484)上面一格 = 483 行,在封底下面,
		// 寻路顺着中线的绳把人带到封底下面去了;框的"最底层"是 514,底层扣分、穿出最底层划掉都落在没建的空里,
		// 平台堆分层也按 6 层给分。现在框/站位/中线绳禁区都只看【铺了一半以上的层】
		const float BuiltFrac = 0.5f;
		const int BuiltCacheFrames = 120;
		static readonly Dictionary<Blueprint, (uint at, int size, int bottom, int[] rows)> _builtCache = new();

		// 铺好(一半以上的格是平台/宝石农场的石头)的层,从下往上(行号从大到小)
		public static int[] BuiltLayerRows(Blueprint b)
		{
			if (b == null) return System.Array.Empty<int>();
			uint now = Main.GameUpdateCount;
			if (_builtCache.TryGetValue(b, out var c) && now - c.at < BuiltCacheFrames && c.size == b.Size && c.bottom == b.Bottom) return c.rows;
			var rows = new List<int>();
			for (int k = 0; k < b.Size; k++)
			{
				int row = LayerRow(b, k), total = 0, done = 0;
				for (int x = b.Left; x <= b.Right; x++)
				{
					if (x == b.X || !Predicates.InBounds(x, row)) continue;
					total++;
					if (LayerOk(b, x, row)) done++;
				}
				if (total > 0 && done >= total * BuiltFrac) rows.Add(row);
			}
			var arr = rows.ToArray();
			if (_builtCache.Count > 64) _builtCache.Clear();
			_builtCache[b] = (now, b.Size, b.Bottom, arr);
			return arr;
		}

		// 场地框、站位用的层:有铺好的层就只算铺好的 —— 底 = 铺好的最底层,顶 = 铺好的最上层,站位在铺好的那几层正中那层上面一格;
		// 一层都没铺好(还没开始建)照旧按蓝图全部层。built = 铺好几层,partial = 没铺齐
		public static (int floor, int top, int standY, int built, bool partial) BoxLayers(Blueprint b)
		{
			var rows = BuiltLayerRows(b);
			if (rows.Length == 0) return (b.Bottom, TopLayerRow(b), b.StandY, 0, true);
			// 【底下没铺齐的层不当框底】(12-01 传奇克眼:战斗平台1 的 450 行只铺了一半、460 行右边挨着一个 25 格深的天然坑,
			// 框底按 460 算,人被冲撞一路往下压进坑里,坑里能走的只剩 2~6 个方向,三场全死在那)。
			// 从下往上跳过铺得不到 BoxFloorFrac 的层,至少留 2 层
			int skip = 0;
			while (rows.Length - skip > 2 && LayerFrac(b, rows[skip]) < BoxFloorFrac) skip++;
			if (skip > 0) rows = rows[skip..];
			return (rows[0], rows[^1], rows[rows.Length / 2] - 1, rows.Length, rows.Length < b.Size);
		}

		public static float BoxFloorFrac = 0.9f;

		// 这一层铺了几成(和 BuiltLayerRows 同一把尺子)
		public static float LayerFrac(Blueprint b, int row)
		{
			int total = 0, done = 0;
			for (int x = b.Left; x <= b.Right; x++)
			{
				if (x == b.X || !Predicates.InBounds(x, row)) continue;
				total++;
				if (LayerOk(b, x, row)) done++;
			}
			return total > 0 ? (float)done / total : 0f;
		}

		// 开场地框(/arena_go 用):框的底、顶、分层、站位都按 BoxLayers。返回站位(寻路去那里)和一句说明
		public static (int x, int y) OpenBox(Blueprint site, out string note)
		{
			var (floor, top, standY, built, partial) = BoxLayers(site);
			int gap = GapOf(site);
			// 场地顶:最上层铺好了就是蓝图的顶;最上面几层没铺(从下往上建的老场地)就到铺好的最上层上面一个层间距
			int rectTop = top == TopLayerRow(site) ? site.Top : top - gap + 1;
			Dodge.SetSite(Name(site), site.StandX, standY, floor, top, site.Left, site.Right, rectTop, gap);
			note = built == 0 ? $"还没有铺好的层,按蓝图 {site.Size} 层(最底层行 {site.Bottom})"
				: partial ? $"只按铺好的 {built} 层(行 {string.Join(",", BuiltLayerRows(site))})算,蓝图 {site.Size} 层里没铺的不算;最底层是行 {floor},站位({site.StandX},{standY})"
				: $"{built} 层都铺好了,最底层行 {floor}";
			if (partial && built > 0) DiagLog.Write($"[arena] 场地框 {Name(site)}:{note}");
			return (site.StandX, standY);
		}

		// 某座场地(不含宝石农场)中线那一列是 col、(col,row) 在它上下范围附近的:返回它;没有 null
		static Blueprint MidlineSite(int col, int row)
		{
			foreach (var b in Sites())
				if (!Gem(b) && b.X == col && row >= b.Top - 4 && row <= b.Bottom + MaxGroundBelow + 4) return b;
			return null;
		}

		// 【中线绳不往最底层下面滑】(11-18 联机第四天,观众叫"钻狗洞"):战斗平台2 中线 2168 列的绳从场地顶一直挂到 519 行,
		// 474 层那一格和 475 封底那一格都是绳(层里绳那格不铺平台,封底铺到绳就停了)。躲闪站在 474 层中线上按"下",
		// 原版 FindPulley 按下也会抓绳,一抓就顺着绳滑过 475 那格到封底下面;掉下来时 RopeCatch 又会在封底下面把人挂到绳上。
		// 人在某座场地的中线绳那一列、脚已经到(铺好的)最底层上面 2 行或更低 → true(这时按"下"会往最底层下面滑)。
		// 正在建的那一座不管(建场地自己要顺绳上下,铺好的层还没到底)
		public static bool MidRopeNoDown(Player p, out int floor)
		{
			floor = -1;
			if (p == null || !p.active || p.dead) return false;
			int cx = (int)((p.position.X + p.width * 0.5f) / 16f);
			int feet = (int)((p.position.Y + p.height - 1f) / 16f);
			var b = MidlineSite(cx, feet);
			if (b == null || IsRunning && ReferenceEquals(b, _b)) return false;
			// 这一列身边(头顶上一格到脚下一格)有绳才算:原版抓绳看中线那列头顶上 8px 那格
			int top = (int)((p.position.Y - 8f) / 16f);
			bool rope = false;
			for (int y = top; y <= feet + 1 && !rope; y++) rope = Predicates.InBounds(cx, y) && IsRope(cx, y);
			if (!rope) return false;
			var rows = BuiltLayerRows(b);
			floor = rows.Length > 0 ? rows[0] : b.Bottom;
			return feet >= floor - 2;
		}

		// 绳这一格(col,row)是某座场地中线、而且在(铺好的)最底层那一行下面:RopeCatch 别在这里抓绳(抓上了人就挂在封底下面)。
		// 正在建的那一座不管
		public static bool MidRopeBelowFloor(int col, int row)
		{
			var b = MidlineSite(col, row);
			if (b == null || IsRunning && ReferenceEquals(b, _b)) return false;
			var rows = BuiltLayerRows(b);
			int floor = rows.Length > 0 ? rows[0] : b.Bottom;
			return row > floor;
		}

		// 还缺什么(镐是必须的;绳、平台、斧子、水桶只提醒,铺到没料了再停,下次接着铺)
		static string Missing(Player p)
		{
			var lack = new List<string>();
			if (BestTool(p, it => it.pick).slot < 0) lack.Add("镐");
			int ropeNeed = ColumnCells(_b).Count(c => !IsRope(c.x, c.y));
			int ropeHave = RopeIds.Sum(Count);
			if (ropeHave < ropeNeed) lack.Add($"绳x{ropeNeed - ropeHave}");
			int platNeed = 0, floorNeed = 0;
			for (int k = 0; k < _b.Size; k++)
				for (int x = _b.Left; x <= _b.Right; x++)
					if (x != _b.X && !LayerOk(_b, x, LayerRow(_b, k))) { if (!Gem(_b) && Dd2Floor(_b, LayerRow(_b, k))) floorNeed++; else platNeed++; }
			// 实心地板(11-22):底边那行 + 下面那行缺的方块。开工时身上常常还没有,挖下来的土石雪冰会用上,只提醒
			if (SolidBase(_b) && SealOn(_b))
				for (int x = _b.Left; x <= _b.Right; x++) if (!Predicates.IsWall(x, _b.Bottom + 1)) floorNeed++;
			if (floorNeed > 0 && FloorStock() < floorNeed) lack.Add($"铺地板的方块x{floorNeed - FloorStock()}(土/石/泥/雪/冰/黑檀石/猩红石/珍珠石…普通实心方块都行,挖下来的会用上{FloorLootHint()})");
			int platHave = PlatformStock(out _) + Count(ItemID.Wood) * 2;
			if (Gem(_b))
			{
				// 地面要的是石块;平台只给脚手架用(17 行高,+2 手长够不着上面那片),先要一两百块
				int stoneHave = StoneStock(out _);
				if (stoneHave < platNeed) lack.Add($"石块x{platNeed - stoneHave}");
				if (platHave < 150) lack.Add($"平台(脚手架用,有{PlatformStock(out _)}块,木头能合{Count(ItemID.Wood) * 2},建议 150 以上)");
			}
			else if (platHave < platNeed) lack.Add($"平台x{platNeed - platHave}(有{PlatformStock(out _)}块,木头能合{Count(ItemID.Wood) * 2})");
			// 整片清空的站脚排踩原有的方块,碰上空洞才补平台,补的用完拆下来还能再用;地下空洞多的地方先多备一两百块
			else if (Full(_b) && platHave < platNeed + 200) lack.Add($"平台(层平台够了,站脚排碰上空洞要补,有{PlatformStock(out _)}块,建议再多 200)");
			if (BestTool(p, it => it.axe).slot < 0 && AnyTreeInRows()) lack.Add("斧子(平台行上有树)");
			return lack.Count == 0 ? "" : "缺 " + string.Join("、", lack);
		}

		// ── 【开工前查镐力】(12-02 传奇第三天 bug 1:丛林大战斗平台2 底下是黑檀石,要 65 镐力,鱼拿铂金镐 59;
		// 以前静默跳过 1810 格,status 一直 running、人"让路→回原点→再让路",原因只藏在 skips 里,十分钟进度不动)──
		// 按蓝图把这一趟要挖的格(Dirty 口径 + 中线绳那一列 + 贴身两列)扫一遍,当前最好的镐挖不动的按方块种类汇总,
		// 不可破坏方块墙(1.4.5 墙 350,Port145 映射成别的 id,见 UnbreakableWall)后面的格也算挖不动(挖不掉也炸不掉)。
		//   · 挖不动的 ≥ OutOfToolMin 格、且占要挖的 OutOfToolPct% 以上,或者有一格挡在中线绳那一列/贴身两列(绳放不上去):返回 out_of_tool 原因,开工被拒;
		//   · 零星几格(比如地下丛林里的叶绿矿脉):开工照旧,warn/日志写明会跳过哪些。
		// mine:true 只扫自己这半边(分半建);预览传 false 扫整座。digTotal = 要挖的格数(运行中判"跳过大半是镐力不够"用)
		const int OutOfToolMin = 20, OutOfToolPct = 2;
		const string WallWhy = "不可破坏墙后面,挖不掉也炸不掉(打赢对应的 boss 才解开)";
		static string _toolWarn = "";
		static int _toolDigTotal;
		static string ToolScan(Blueprint b, Player p, bool mine, out string warnNote, out int digTotal)
		{
			warnNote = ""; digTotal = 0;
			var tool = BestTool(p, it => it.pick);
			if (tool.slot < 0) return null;   // 没镐由 Missing 报
			int power = tool.power;
			var cells = new HashSet<(int x, int y)>();
			var crit = new HashSet<(int x, int y)>();
			bool Col(int x) => !mine || MyCol(x);
			for (int x = b.Left; x <= b.Right; x++)
			{
				if (x == b.X || !Col(x)) continue;
				for (int y = b.Top; y <= b.Bottom; y++)
					if (Predicates.InBounds(x, y) && Dirty(b, x, y, null)) cells.Add((x, y));
			}
			if (Col(b.X))
				foreach (var c in ColumnCells(b))
					if (Main.tile[c.x, c.y].HasTile && !IsRope(c.x, c.y) && !Untouchable(c.x, c.y)) { cells.Add(c); crit.Add(c); }
			foreach (var c in ColumnSides(b))
				if (Col(c.x) && Predicates.IsWall(c.x, c.y) && !Untouchable(c.x, c.y)) { cells.Add(c); crit.Add(c); }
			var byType = new Dictionary<int, (int n, int need, int x, int y)>();
			int wallN = 0, critN = 0;
			(int x, int y) wallAt = (-1, -1), critAt = (-1, -1);
			foreach (var c in cells)
			{
				var t = Main.tile[c.x, c.y];
				if (!t.HasTile || t.TileType == TileID.Hive || t.TileType == TileID.DemonAltar) continue;
				bool solid = Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
				if (solid) digTotal++;
				bool wall = UnbreakableWall.At(c.x, c.y);
				if (!wall && (!solid || !DigTable.PickTooWeak(c.x, c.y, power))) continue;
				if (crit.Contains(c)) { critN++; if (critAt.x < 0) critAt = c; }
				if (wall) { wallN++; if (wallAt.x < 0) wallAt = c; continue; }
				int tt = t.TileType;
				var e = byType.GetValueOrDefault(tt);
				byType[tt] = (e.n + 1, System.Math.Max(e.need, NeedPick(c.x, c.y)), e.n == 0 ? c.x : e.x, e.n == 0 ? c.y : e.y);
			}
			int bad = byType.Values.Sum(v => v.n) + wallN;
			if (bad == 0) return null;
			// cnt(n):失败原因里写"×N"(主播要的样子);warn 里写"N 格"——开工 warn 带"缺"时 ArenaHttp 会把整段 warn 交给 Supply.AskText,
			// 它按"名字×数量"抠物品去跟队友要,写成 ×N 就会去要 1810 块黑檀石
			string Fmt(System.Func<int, string> cnt)
			{
				var parts = byType.OrderByDescending(kv => kv.Value.n)
					.Select(kv => $"{TileCn(kv.Key)} {cnt(kv.Value.n)}(需 {(kv.Value.need > 0 ? kv.Value.need + " 镐力" : "更好的镐")},当前 {power};如({kv.Value.x},{kv.Value.y}))").ToList();
				if (wallN > 0) parts.Add($"{WallWhy} {cnt(wallN)}(如({wallAt.x},{wallAt.y}))");
				return string.Join("、", parts);
			}
			string pickName = $"{p.inventory[tool.slot].Name}(镐力{power})";
			bool many = bad >= OutOfToolMin && (long)bad * 100 >= (long)System.Math.Max(1, digTotal) * OutOfToolPct;
			if (many || critN > 0)
				return $"out_of_tool:场地里要挖的 {digTotal} 格中有 {bad} 格挖不动:{Fmt(k => "×" + k)};身上最好的镐 {pickName}"
					+ (critN > 0 ? $"。其中 {critN} 格在中线绳那一列/贴身两列(如({critAt.x},{critAt.y})),绳放不上去" : "")
					+ $"。换镐力够的镐再 /arena_build{(wallN > 0 ? "(不可破坏墙要先打赢对应的 boss)" : "")},或者换个地方建(preview 可以先看 out_of_tool)";
			warnNote = $"场地里有 {bad} 格挖不动,会跳过:{Fmt(k => k + " 格")};身上最好的镐 {pickName}";
			return null;
		}

		// 这一格最少要多少镐力(原版几档门槛里第一档挖得动的);都不行返回 -1
		static readonly int[] PickTiers = { 35, 50, 55, 65, 100, 110, 150, 180, 200, 210, 230 };
		static int NeedPick(int x, int y)
		{
			foreach (int pw in PickTiers) if (!DigTable.PickTooWeak(x, y, pw)) return pw;
			return -1;
		}

		// 方块的中文名:先用挖下来掉的物品名(12-03 实测神庙砖小地图名是空的,报成了 LihzahrdBrick),再用小地图悬停名,拿不到用内部名
		static string TileCn(int type)
		{
			string n = "";
			try { int drop = Terraria.ModLoader.TileLoader.GetItemDropFromTypeAndStyle(type, 0); if (drop > 0) n = Lang.GetItemNameValue(drop); } catch { }
			if (string.IsNullOrEmpty(n))
				try { n = Lang.GetMapObjectName(Terraria.Map.MapHelper.TileToLookup(type, 0)); } catch { }
			return string.IsNullOrEmpty(n) ? MineTable.TileName(type) : n;
		}

		static bool AnyTreeInRows()
		{
			for (int k = 0; k < _b.Size; k++)
				for (int x = _b.Left; x <= _b.Right; x++)
					if (IsTreeCell(x, LayerRow(_b, k))) return true;
			return false;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			StopSub();
			Finish("stopped", why);
		}

		// 只忘掉蓝图(兴趣点跟着没了),不拆东西
		public static bool Forget(Blueprint b)
		{
			if (b == null) return false;
			if (ReferenceEquals(b, _b)) Stop("蓝图删了");
			Blueprints.Remove(b);
			return true;
		}

		// ── 每帧 ──

		// 在 Dodge/Combat 之后、所有原语之前调(StateSnapshotPlayer.SetControlsCore)。
		// 编排为主;爬绳、抓绳这两步自己按上下键(没有现成的"爬到第几行"原语)
		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { StopSub(); Finish("failed", "no_player"); return; }

			if (p.dead)
			{
				if (_ph != Ph.Dead)
				{
					StopSub();
					_deaths++;
					Note($"人死了(第{_deaths}次),复活后回来接着建");
					if (_deaths > MaxDeaths) { Finish("failed", $"死了{_deaths}次"); return; }
					_ph = Ph.Dead;
				}
				return;
			}
			if (_ph == Ph.Dead) { Note("复活了,回场地"); Go(Ph.Approach); }
			// 人死的那段时间 SetControls 根本不跑,上面那段多半看不到 p.dead(11-07 地下那座被海盗打死,一次没记上)。
			// 按原版的死亡计数对一遍:变了就是死过一回,复活后从去中线底部重来
			int deathsNow = p.numberOfDeathsPVE + p.numberOfDeathsPVP;
			if (_deathMark >= 0 && deathsNow > _deathMark)
			{
				StopSub();
				_deaths += deathsNow - _deathMark;
				Note($"死过了(第{_deaths}次),回场地接着建");
				if (_deaths > MaxDeaths) { _deathMark = deathsNow; Finish("failed", $"死了{_deaths}次"); return; }
				_paused = false;
				Go(Ph.Approach);
			}
			_deathMark = deathsNow;

			if (++_frames > _limit) { StopSub(); Finish("time_up", $"超过{_limit / 60}秒,下次 /arena_build 接着建"); return; }
			// 12-02 bug 1:运行中跳过的格大半是镐力不够/不可破坏墙,停下报原因,不空转
			if (ToolStuck(out string toolWhy)) { StopSub(); Finish("out_of_tool", toolWhy); return; }
			if (OxygenRescue.Active) { if (_sub != Sub.None) StopSub(); return; }
			RefreshNpcHouses();

			// 近处有怪/弹幕就停手让走位躲。挂在绳上也让(11-07 实测挂着不动只会被撞下去;这个角色免摔伤、有翅膀),
			// 只有绳梯正在放(停了中线就断在半截)和寻路那一段(寻路自己会停下打怪;取消了就永远走不到,11-07 海盗入侵里来回被取消)不让。打完按地图接着来,掉下去了就从中线底部重新爬
			// 【让路有上限】(11-16 联机第三天 bug 6:蜂巢旁蜜蜂一直刷,"让路→打完了"循环 5 分钟 0 块)。
			// 连着让路 MaxYieldFrames 帧还没清干净:边打边建 PushThroughFrames 帧(战斗照样会还手),只有残血或 boss 才让
			bool mustYield = p.statLife < p.statLifeMax2 * 0.5f || Main.npc.Any(n => n.active && n.boss && Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center) < NearFoeCells * 16f);
			// 【按比例算让路】(11-17 主播:"修战斗平台时无限刷怪导致战斗模式一直占用手")。蜜蜂这类一直刷、一会儿清空一会儿又来:
			// 让路一两秒 → "打完了" → 又让路,连续让路永远凑不满 MaxYieldFrames,边打边建从不触发。实测蜜蜂群 2 分钟只铺 7 格。
			// 现在每 YieldWindowFrames 帧看一次:这段时间里一半以上在让路,就边打边建(战斗和施工轮流用手,见 Combat.BuildTurn)
			if (YieldRatioOn && _frames >= _pushUntil)
			{
				_winFrames++;
				if (_paused) _winPaused++;
				if (_winFrames >= YieldWindowFrames)
				{
					// 【让路次数也算】(11-20 BUGS 第 13 条):每次让路只停 1~40 帧,时间占比凑不到一半,可每停一次手上那格从头来、
					// 人被走位带下层又走回中线,10 秒里停 8、9 次一格都做不成。10 秒里让路 YieldCountMax 次以上也边打边建
					if ((_winPaused * 2 >= _winFrames || _winYields >= YieldCountMax) && !mustYield)
					{
						_pushUntil = _frames + PushThroughFrames; _pushes++;
						Note($"{YieldWindowFrames / 60} 秒里让路 {_winYields} 次共 {_winPaused / 60f:0.#} 秒,怪一直来:边打边建 {PushThroughFrames / 60} 秒(第 {_pushes} 次)");
					}
					_winFrames = 0; _winPaused = 0; _winYields = 0;
				}
			}
			bool pushing = _frames < _pushUntil;
			if (_sub != Sub.Rope && _sub != Sub.Nav && (!pushing || mustYield) && Threatened(p))
			{
				if (!_paused) { _paused = true; _pauses++; _winYields++; _pauseRun = 0; RememberYield(p); StopSub(); Note($"让路:近处有怪 {_threatWho} ({PhName()})"); }
				if (++_pauseRun > MaxYieldFrames && !mustYield)
				{
					_pushUntil = _frames + PushThroughFrames; _pushes++;
					Note($"让路 {MaxYieldFrames / 60} 秒怪还没清完,边打边建 {PushThroughFrames / 60} 秒(第 {_pushes} 次)");
				}
				else return;
			}
			if (_paused) { _paused = false; _pauseRun = 0; Note("打完了,看地图接着来"); _tries = 0; _backStep = 0; _airWait = 0; }

			// 看门狗:不算让路的时间,连续 NoProgressFrames 帧一格没做成(没铺、没挖、没砍、没放绳)就停下报原因,别空转。
			// 寻路和顺绳爬也不算(赶路;爬不动由 ClimbTick 的 _climbStall 管)。11-09 大战斗平台2 从上往下建到第 4 层(776):
			// 人被丛林怪打下去 / 让路掉下去 9 次,每次寻路回底部再爬 60 行,爬绳的时间攒满 60 秒报了 failed
			int done = _placed + _dug + _chopped + _ropes + _torches + RopeLadder.Placed;
			if (done != _lastDone) { _lastDone = done; _idle = 0; }
			else if (_sub != Sub.Nav && _sub != Sub.Climb && _sub != Sub.Chest && ++_idle > NoProgressFrames)
			{
				StopSub();
				Finish("failed", $"{NoProgressFrames / 60}秒一格没做成,停在{PhName()} 人({Predicates.PillarCol(p)},{ActExecutor.OriginCy(p)}) 目标格({_cur.x},{_cur.y})");
				return;
			}

			PassTick(p);
			if (SubBusy(p)) return;

			switch (_ph)
			{
				case Ph.Ground: GroundStep(p); break;
				case Ph.Approach: Approach(p); break;
				case Ph.Column: Column(p); break;
				case Ph.Layers: LayersStep(p); break;
			}
		}

		// 正在跑的下级动作:没完返回 true;完了在这里收结果
		static bool SubBusy(Player p)
		{
			_subFrames++;
			switch (_sub)
			{
				case Sub.None: return false;
				case Sub.Nav:
					// 去中线底部的路上已经挂上中线的绳(掉下去时自动抓绳),或者站到了某一级上:不用再走了,停掉寻路接着干。
					// 11-07 战斗平台:人早挂在绳上,寻路还在"站到绳底那一格"(那格就是绳),抓绳边一直验收不过,重规划出一条绕 300 格的远路
					// 去补中线脚下石头的那趟不掐(11-08 人站在地面上,这条一帧就把那趟寻路停了,5 趟用完报够不着)
					if (_ph == Ph.Approach && RecedingNav.Active && !_baseNav)
					{
						var at = Where(p, _plan);
						// 和 Approach 同一个条件:站在层的高度上还要一路平地走得到中线(11-08 两边条件不一样,掐了 5 趟寻路报走不到)
						if (at.rope || (ColumnDone() && at.level >= 0 && FlatPath(Predicates.PillarCol(p), _b.X, ActExecutor.OriginCy(p))))
						{ RecedingNav.Stop(); _sub = Sub.None; return false; }
					}
					// 【走过去清地形的单趟寻路限时】(11-22 钩跑核对:近距离钩跑来回 128 次 446 秒;没翅膀时 154 趟寻路规划失败白花 1075 秒)。
					// 建场地的看门狗不算寻路时间,寻路自己转圈时这里会一直等。超过 GroundNavMaxFrames 就停掉,当成这一格走不过去
					if (_ph == Ph.Ground && RecedingNav.Active && _subFrames > GroundNavMaxFrames)
					{
						RecedingNav.Stop();
						_gNavTimedOut = true;
						Note($"走过去清地形:去 ({_gNavTarget.x},{_gNavTarget.y}) 的寻路 {GroundNavMaxFrames / 60} 秒还没到,停掉,这一片留给层平台");
					}
					if (RecedingNav.Active) return true;
					_sub = Sub.None;
					_baseNav = false;
					if (PassToUse()) return true;
					return false;
				case Sub.Settle:
					if (SettleAt.IsRunning) return true;
					_sub = Sub.None;
					if (PassToUse()) { _grabAfter = false; return true; }
					if (_settleTo != _settleFromX && Predicates.PillarCol(p) == _settleFromX && _tries++ > MaxTries)
					{ Fail($"挪不动:想从列{_settleFromX}走开,{SettleAt.Outcome}"); return true; }
					if (_grabAfter) { _grabAfter = false; _sub = Sub.Grab; _subFrames = 0; return true; }
					return false;
				case Sub.Use:
					if (ItemUseCoordinator.IsActive) return true;
					_sub = Sub.None;
					OnUseDone();
					return false;
				case Sub.Pour:
					if (ItemUseCoordinator.IsActive) return true;
					_sub = Sub.PourWait; _pourWait = PourWaitFrames;
					return true;
				case Sub.PourWait:
					if (--_pourWait > 0) return true;
					_sub = Sub.None;
					return false;
				case Sub.Rope:
					if (RopeLadder.IsRunning) return true;
					_sub = Sub.None;
					_ropes += RopeLadder.Placed;
					Note($"放绳 {RopeLadder.Outcome} 放了{RopeLadder.Placed} {RopeLadder.Reason}");
					if (RopeLadder.Placed == 0 && RopeLadder.Outcome != "done" && _tries++ > MaxTries)
					{ Fail($"中线放不上绳:{RopeLadder.Outcome}/{RopeLadder.Reason}"); return true; }
					// 12-02 bug 10:绳梯"done 放了0"(从脚往上全是绳),中线却还断着(被挖断的那几段在人脚下面,绳梯管不到):
					// 下一步按地图找断开的段,走过去补(见 FixRopeGaps),不再原地重起绳梯死循环
					if (RopeLadder.Placed == 0 && RopeLadder.Outcome == "done" && RopeBreaks().Count > 0 && !_gapMode)
					{
						_gapMode = true;
						Note($"放绳放了 0 根,中线还断着:{GapSegs(RopeBreaks())},按地图过去补");
					}
					return false;
				case Sub.Climb:
					return ClimbTick(p);
				case Sub.HopPlace:
					// 11-24 克文第 12 条:人站在中线要补的那格里,settle 一直超时("挪不动:想从列3600走开,timeout")。
					// 照玩家的做法:跳起来,身子一离开那格就往脚下补
					if (_subFrames <= 14) p.controlJump = true;
					if (!BodyOn(p, _hopCell) && OtherBodyOn(_hopCell) == null && InReach(p, _hopCell, place: true, stone: true))
					{
						_sub = Sub.None;
						Note($"跳起来往脚下 ({_hopCell.x},{_hopCell.y}) 补石头");
						Place(p, _hopCell, stone: true);
						return true;
					}
					if (_subFrames > 70) { _sub = Sub.None; return false; }
					return true;
				case Sub.StepOff:
					// 跳一下离绳:原版挂绳时按左右只改朝向,不离绳;挂绳的高度也不对齐格子,直接侧移会从平台里穿下去(11-07 掉了 54 格)。
					// 起跳那 2 帧按跳,之后只按方向,从上面落到这一层的平台上
					if (_subFrames <= 2) { p.controlJump = true; }
					else p.controlJump = false;
					if (_stepDir > 0) p.controlRight = true; else p.controlLeft = true;
					if (_subFrames > 4 && !p.pulley && p.velocity.Y == 0f) { _sub = Sub.None; return false; }
					if (_subFrames > 90) { _sub = Sub.None; return false; }
					return true;
				case Sub.Chest:
					if (TreasureGrab.IsRunning && _subFrames < 60 * 90) return true;
					if (TreasureGrab.IsRunning) TreasureGrab.Stop();
					Note($"开箱:{TreasureGrab.Outcome} {TreasureGrab.Reason}");
					_sub = Sub.None;
					return false;
				case Sub.Grab:
					if (p.pulley) { _sub = Sub.None; return false; }
					if (_subFrames > GrabFrames)
					{
						_sub = Sub.None;
						if (_tries++ > MaxTries) Fail($"在({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})抓不住中线的绳");
						return false;
					}
					p.controlUp = true;
					return true;
			}
			return false;
		}

		static bool _baseNav;   // 这趟寻路是去补中线脚下的石头

		static void StopSub()
		{
			_baseNav = false;
			_gNavTarget = (-1, -1);   // 让路/停工打断的寻路不算"走不过去"
			if (_passOn) { _passOn = false; if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop(); }
			switch (_sub)
			{
				case Sub.Nav: RecedingNav.Stop(); break;
				case Sub.Settle: SettleAt.Stop(); break;
				case Sub.Use: case Sub.Pour: ItemUseCoordinator.Stop(); break;
				case Sub.Rope: RopeLadder.Stop(); break;
				case Sub.Chest: TreasureGrab.Stop(); break;
			}
			_sub = Sub.None;
			_grabAfter = false;
		}

		// ── 1 去中线底部 ──

		static void Approach(Player p)
		{
			// 露天场地先走过去清地形(见 GroundStep);死了、被打断回来也先接着清完
			if (_groundOn && !_groundDone) { Go(Ph.Ground); return; }
			int g = GroundRow(_b);
			if (g < 0) { Fail("中线底下没有地面了"); return; }
			int feet = g - 1, cx = _b.X;
			// 和 SubBusy 用同一个判断(算上脚手架)。11-08 宝石农场:让完路人站在脚手架上,SubBusy 按"站在某一级上"停了寻路,
			// 这里不算脚手架又发寻路,一帧一趟,4 帧把 5 趟用完报"走不到中线底部"
			var at = Where(p, _plan);
			bool colDone = ColumnDone();
			// 挂在中线绳上,或者中线绳已经好了、人站在某一层上:直接干活(铺层那步自己会走回中线抓绳)。
			// 【中线没好时站在层的高度上不算】:11-07 地下那座寻路挖隧道挖到一半被打断,人站在第 1 层高度、离中线 7 列,
			// 去"走到中线抓绳"——中线还没绳、中间是石头,三次挪不动就失败了
			int pc = Predicates.PillarCol(p), cy = ActExecutor.OriginCy(p);
			bool grounded = p.velocity.Y == 0f;
			// 宝石农场:中线脚下(地面那排)要是一块实心石头,人站在上面抓绳。空的补石头,是绳或别的先挖掉再补
			if (SolidBottom(_b) && !BottomOk(_b, cx))
			{
				var c = (cx, _b.Bottom);
				bool has = Main.tile[cx, _b.Bottom].HasTile;
				if (_skip.TryGetValue(c, out var sw)) { Fail($"中线脚下({cx},{_b.Bottom})补不上:{sw}"); return; }
				// 【人站在要补的那格里】(11-22 实测:中线脚下原来是树根,清地形砍了树,(4330,331) 成了坑,人掉在坑里,
				// 往自己身子占着的格里放方块原版拒绝 player_in_the_way,4 次跳过后空转到看门狗)。先挪开两列再补
				if (!has && Predicates.InBounds(cx, _b.Bottom))
				{
					if (BodyOn(p, c))
					{
						// 先跳起来补(1 格宽的坑里也行);连着不成才走开再补
						if (_hopTries++ < HopTriesMax)
						{
							Note($"人站在中线脚下要补的那格({cx},{_b.Bottom})里,跳起来往脚下补(第 {_hopTries} 次)");
							_hopCell = c; _sub = Sub.HopPlace; _subFrames = 0;
							return;
						}
						int to = Predicates.IsGround(cx + 2, _b.Bottom) || !Predicates.IsGround(cx - 2, _b.Bottom) ? cx + 2 : cx - 2;
						Note($"人站在中线脚下要补的那格({cx},{_b.Bottom})里,跳起来补了 {HopTriesMax} 次没成,先挪到 {to} 列再补");
						StartSettle(to, grab: false);
						return;
					}
					// 11-24 鱼文第 6 条:队友的身子站在那格 (3599,220) 上,放了 4 次都被拒(player_in_the_way)。
					// 等他走开(在建另一半/路过),说一次;等满 MateWaitMax 才放弃
					if (OtherBodyOn(c) is { } mate)
					{
						if (_mateWait++ == 0)
						{
							Note($"队友 {mate.name} 站在中线脚下要补的那格({cx},{_b.Bottom})上,等他走开");
							EventBus.Emit("arena_blocked_by_mate", "{\"mate\":\"" + HttpServerSystem.JsonEscPublic(mate.name) + "\",\"cell\":[" + cx + "," + _b.Bottom + "]}");
						}
						if (_mateWait > MateWaitMax) { Fail($"队友 {mate.name} 一直站在中线脚下({cx},{_b.Bottom})上({MateWaitMax / 60} 秒),补不上石头;让他挪开再发 /arena_build"); return; }
						_idle = 0;   // 故意在等,不算卡住
						return;
					}
					_mateWait = 0;
				}
				if (InReach(p, c, place: !has, stone: true))
				{
					if (has) { if (!Clear(p, c)) Fail($"中线脚下({cx},{_b.Bottom})挖不掉:{(_skip.TryGetValue(c, out var w) ? w : "")}"); }
					else Place(p, c, stone: true);
					return;
				}
				if (_tries++ > MaxTries) { Fail($"够不着中线脚下({cx},{_b.Bottom}),补不上石头:{RecedingNav.LastStop}"); return; }
				// 寻路按手长修正走近:Reach 到了只说明空手碰得到,斧钻(tileBoost −1)挖还差一格(11-08 走到了 5 趟都报够不着)
				var pk = BestTool(p, it => it.pick);
				RecedingNav.Start(cx, _b.Bottom, RecedingNav.Mode.Reach, (pk.slot >= 0 ? p.inventory[pk.slot].tileBoost : 0) - 1);
				_sub = Sub.Nav; _subFrames = 0; _baseNav = true;
				Note($"中线脚下({cx},{_b.Bottom})不是实心,先过去补一块石头");
				return;
			}
			// 补石头那步放在这句前面:人一站上地面(某一层)就直接去干活,11-08 中线脚下的绳一直没换成石头。
			// 站在层的高度上还要一路平地走得到中线才算:11-08 战斗平台2 人站在行 312 的天然地面上(第 2 层的高度),
			// 这里交给"一级一级",那边路不平又交回来,来回推谁也不发寻路,人站着不动
			if (at.rope || (colDone && at.level >= 0 && FlatPath(pc, cx, cy))) { Go(colDone ? Ph.Layers : Ph.Column); return; }
			// "站在中线底部的地上"三处(这里、Column、LayersStep)用同一个判定 OnBaseRow:站稳 + 脚踩的那一格就是地面行。
			// 以前比 OriginCy == 地面行-1:脚下是半砖时 OriginCy 读低一行,人明明站在中线底部也不算(11-09 查 11-08 那两次"走不到中线底部:done")
			bool onBase = OnBaseRow(p, g);
			int sr = StandRow(p);
			if (onBase && pc == cx) { Go(Ph.Column); return; }
			// 【中线已经有绳:从旁边的绳口上,不非得去底部】(11-20 DSH"arena_build 卡在蜂蜜" / BUGS 第 20 条后半:
			// 大战斗平台3 中线底部 681~689 行是蜂蜜,寻路把蜂蜜当危险液体(Nav/Game/RopeRide.cs Hazard 认蜂蜜,规划器也绕),
			// 鱼"去中线底部"5 趟、每趟规划 12 秒超时,一分钟白等;人其实就站在离中线 3 列的 618 行,旁边就是绳)。
			//   · 人这一行中线上是绳、平路走得过去:走过去抓绳(爬绳那步自己会去该去的高度,中线没清完的 Column 也能挂绳做);
			//   · 去底部的寻路失败过:改去离人最近的绳口(中线左右一列、脚下能站、身子三行空着、不泡在液体里、旁边两格是绳),到了抓绳
			if (!onBase && grounded && IsRope(cx, cy) && IsRope(cx, cy - 1) && System.Math.Abs(pc - cx) <= 40 && FlatPath(pc, cx, cy))
			{
				Note($"人在({pc},{cy}),这一行旁边就是中线的绳,走过去抓绳,不去底部");
				StartSettle(cx, grab: true);
				return;
			}
			if (_tries > 0 && RecedingNav.LastStop != "done" && _entryTries < 2 && RopeEntry(pc, cy, g) is (int ex, int ey))
			{
				_entryTries++;
				string why = RecedingNav.LastStop ?? "-";
				RecedingNav.Start(ex, ey, RecedingNav.Mode.Stand);
				_sub = Sub.Nav; _subFrames = 0;
				Note($"去中线底部没走成({why}),改去最近的绳口({ex},{ey})抓绳(第{_entryTries}次)");
				return;
			}
			if (onBase && System.Math.Abs(pc - cx) <= 6 && FlatPath(pc, cx, feet))
			{
				StartSettle(cx, grab: false);
				return;
			}
			// 人就站在中线底部旁边(脚踩地面行、离中线 3 列以内),中间只是身子那 3 行有实心块挡着:自己挖开,下一步平路挪过去,不靠寻路。
			// 11-09 地下丛林大战斗平台2:中线底部那格是泥,右边隔一层草是水,寻路"离水不足 2 格"5 趟规划 0 边报 water_blocked,人就站在旁边一列
			if (onBase && System.Math.Abs(pc - cx) <= 3 && WayBlock(pc, cx, feet) is (int, int) wb && InReach(p, wb, place: false) && Clear(p, wb))
			{
				Note($"人在中线底部旁边 ({pc},{cy}),先挖开挡路的 ({wb.Item1},{wb.Item2})");
				return;
			}
			// 寻路报"到了"(0 条边)而上面两条没认:人就在中线一两列内、高度对得上,挪到中线正上方再来,不算一趟。
			// 以前连发 5 趟寻路、9 帧用完报"走不到中线底部"(11-08 直播 战斗平台1 (3548,322)、战斗平台2 (1617,310),
			// 人就站在中线底部,半个身子悬着,FlatPath 嫌旁边那列脚下没地)。还没落稳(落地那一两帧、被走位推着)就先等它落地,也不算一趟
			// 【踩在中线旁边高一格的土上下不去】(11-22 MasterTest:中线 4330 列地面是 333,右边 4331 列 332 行高一格,人 20px 宽总压着它,
			// 踩在 332 上挪正 3 次、寻路 5 趟都"到了",报走不到中线底部)。中线左右那两格放绳时本来就要挖空(ColumnSides),现在就挖,人落到地面行
			if (grounded && System.Math.Abs(pc - cx) <= 1 && sr == g - 1)
				foreach (int sx in new[] { cx + 1, cx - 1 })
					if (Predicates.IsWall(sx, g - 1) && !_skip.ContainsKey((sx, g - 1)) && InReach(p, (sx, g - 1), place: false) && Clear(p, (sx, g - 1)))
					{ Note($"中线底部旁边 ({sx},{g - 1}) 高一格,人踩在上面下不去,先挖掉"); return; }
			if (_tries > 0 && RecedingNav.LastStop == "done" && System.Math.Abs(pc - cx) <= 2 && System.Math.Abs(sr - g) <= 1)
			{
				if (!grounded && _baseWait++ < 60) return;
				if (_settleNudges < 3)
				{
					_settleNudges++;
					Note($"寻路说到了,人在 ({pc},脚踩{sr}) 没对上中线 ({cx},脚踩{g}) 站稳={grounded},挪过去");
					StartSettle(cx, grab: false);
					return;
				}
			}
			if (_tries++ > MaxTries)
			{
				Fail($"走不到中线底部({cx},{feet}):{RecedingNav.LastStop} | 人({pc},{cy}) 脚踩行={sr} 地面行={g} 站稳={grounded} 平路={FlatPath(pc, cx, feet)} 绳上={at.rope} 层={at.level} 中线好了={colDone} 挪正{_settleNudges}次");
				return;
			}
			// 中线底部积了水/蜂蜜也要站进去(11-15 蜂后场地:丛林蜂蜜流到中线底部,寻路"目标在水里改去岸上",
			// 5 趟都停在旁边 2 格,建场地判没到)。场地自己有排水那一步,浅液体里站着放绳没事
			RecedingNav.Start(cx, feet, RecedingNav.Mode.Stand, ignoreWater: true);
			_sub = Sub.Nav; _subFrames = 0;
			Note($"去中线底部 ({cx},{feet}) 第{_tries}趟");
		}

		static int _entryTries;

		// 离人最近的绳口:中线左右一列、脚下能站、身子三行空着、脚那格没有液体,中线这一行和上一行都是绳(人站过去按上就挂上)。
		// 中线底部那几行(地面行往上 3 行内)不算:去那儿和去底部一样。按"横着走的列数 + 上下差的行数"挑
		// near:给了就偏向离这一行近的绳口(让路前挂绳的高度,12-02 bug 1),上下每差一行多算 2
		static (int x, int y)? RopeEntry(int pc, int cy, int g, int near = int.MinValue)
		{
			(int, int)? best = null;
			int bestCost = int.MaxValue;
			for (int y = System.Math.Max(_b.Top + 2, RopeTop(_b) + 2); y <= g - 4; y++)
			{
				if (!IsRope(_b.X, y) || !IsRope(_b.X, y - 1)) continue;
				foreach (int ex in new[] { _b.X - 1, _b.X + 1 })
				{
					if (!Predicates.InBounds(ex, y + 1) || !Predicates.IsGround(ex, y + 1)) continue;
					if (Predicates.IsWall(ex, y) || Predicates.IsWall(ex, y - 1) || Predicates.IsWall(ex, y - 2)) continue;
					if (Main.tile[ex, y].LiquidAmount > 0 || Main.tile[ex, y - 1].LiquidAmount > 0) continue;
					int cost = System.Math.Abs(pc - ex) + System.Math.Abs(cy - y) + (near != int.MinValue ? 2 * System.Math.Abs(near - y) : 0);
					if (cost < bestCost) { bestCost = cost; best = (ex, y); }
				}
			}
			return best;
		}

		// ── 0 走过去清地形(11-22 主播:"我希望角色通过改变站位,站在需要被拆除的地方去拆掉对应的方块")──
		// 以前露天场地里的小山、树、树顶,全靠层平台和"站脚排"去够:中线放绳 → 挂绳/站在半空铺出来的层上往外挖;哪一层都够不着的行
		// (11-22 MasterTest 战斗平台1 场地顶 304 行的树)就从中线往外在半空铺一整排站脚平台过去,看着就是搭脚手架。
		// 现在整片清空、场地顶上是露天的,先走一遍:人站在原有的地上(山顶、山坡、低地),走到要拆的格旁边去拆。
		//   · 树:走到够得着树根的地方砍根(整棵倒);
		//   · 别的:只挑露在外面的格(自己不是实心,或挨着空的),而且附近有能站的地方(原版手长内、脚下有地、身子 3 格空);
		//     从高往低削:一格只有在左右 GroundLocal 列里最高的那格往下 GroundBand 行以内才挖,坑最多两三格深,人站在剩下的地上,跳得出来;
		//   · 先挖手边够得着的(从上往下),够不着就寻路走过去(能挖不放块,不搭),走到了还够不着两次就留给后面的层平台;
		//   · 底层那一行(要挖了换平台)、中线绳那一列的绳留给后面;中线那列的土石这里一起挖掉。
		// 走完了照常:去中线底部 → 放绳 → 从上往下铺层。这时场地里基本只剩空气,层平台只管铺,站脚排很少还要起
		const int GroundBand = 2, GroundLocal = 8, GroundNavTries = 2, GroundRefresh = 30;
		static bool _groundOn, _groundDone;
		static int _gFrame = -1000, _gStartFrame = -1, _gDug0, _gChop0;
		static string _gNote = "";
		static List<(int x, int y)> _gCands;
		static readonly Dictionary<(int, int), int> _gNavTried = new();
		static readonly HashSet<(int, int)> _gUnreach = new();
		static readonly HashSet<(int, int)> _gCloser = new();   // 原版说够不着的:先走近再做
		// 正在去的那一格(寻路结束后看走没走到);单趟寻路上限;没走到时周围几格一起标走不过去
		static (int x, int y) _gNavTarget = (-1, -1);
		static bool _gNavTimedOut;
		const int GroundNavMaxFrames = 60 * 20, GroundFailRadius = 2;

		// 整片清空、不是宝石农场、不是帮忙,场地顶那一行一半以上不是实心(露天/半空):地下整块岩石里照旧按层从上往下挖
		static bool GroundEligible(Blueprint b)
		{
			if (b == null || !Full(b) || Gem(b) || Help) return false;
			int open = 0, all = 0;
			for (int x = b.Left; x <= b.Right; x++) { all++; if (!Predicates.IsWall(x, b.Top)) open++; }
			return open * 2 >= all;
		}

		// 分半建:这一列归不归我。中线那列归左半/整座(放绳的那个)
		static bool MyCol(int x) => x == _b.X ? Part <= 0 && !Help : DoSide(x > _b.X ? 1 : -1);

		// 树根:顺着树干往下到最下面那节(树枝那格先挪到树干那一列)
		static (int x, int y) TreeRoot(int x, int y)
		{
			int rx = x, ry = y;
			if (ItemUseCoordinator.TrySnapTree(ref rx, ref ry) && IsTreeCell(rx, ry)) return (rx, ry);
			while (IsTreeCell(x, y + 1)) y++;
			return (x, y);
		}

		// 露在外面:这格自己不是实心(草、火把这类),或者上下左右有一格不是实心
		static bool Exposed(int x, int y) =>
			!Predicates.IsWall(x, y) || !Predicates.IsWall(x + 1, y) || !Predicates.IsWall(x - 1, y) || !Predicates.IsWall(x, y - 1) || !Predicates.IsWall(x, y + 1);

		// 附近有地方站得住、站在那里原版手长够得着这一格(脚在 f 行:够 f-up .. f+down 行、左右 rx 列)
		static bool HasStand(int x, int y, int rx, int up, int down)
		{
			for (int f = y - down; f <= y + up; f++)
				for (int sx = x - rx; sx <= x + rx; sx++)
					if (Predicates.InBounds(sx, f - 2) && Predicates.IsGround(sx, f + 1) && !Predicates.IsWall(sx, f) && !Predicates.IsWall(sx, f - 1) && !Predicates.IsWall(sx, f - 2)
						&& !Predicates.IsLava(sx, f)) return true;
			return false;
		}

		static bool GroundPending((int x, int y) c)
		{
			if (_skip.ContainsKey(c) || _gUnreach.Contains(c)) return false;
			var t = Main.tile[c.x, c.y];
			if (!t.HasTile) return false;
			if (IsTreeCell(c.x, c.y)) return true;
			return c.x == _b.X ? !IsRope(c.x, c.y) && !Untouchable(c.x, c.y) : Dirty(_b, c.x, c.y, null);
		}

		static List<(int x, int y)> GroundCands(Player p)
		{
			_pickPow = BestTool(p, it => it.pick).power;
			int rx = Player.tileRangeX + Boost(p), up = Up(p), down = Down(p);
			var cells = new List<(int x, int y)>();
			var roots = new HashSet<(int x, int y)>();
			int w = _b.Right - _b.Left + 1;
			var colMin = new int[w];
			for (int i = 0; i < w; i++) colMin[i] = int.MaxValue;
			for (int x = _b.Left; x <= _b.Right; x++)
			{
				if (!MyCol(x)) continue;
				for (int y = _b.Top; y <= _b.Bottom; y++)
				{
					if (!Predicates.InBounds(x, y) || !Main.tile[x, y].HasTile) continue;
					var c = (x, y);
					if (_skip.ContainsKey(c) || _gUnreach.Contains(c)) continue;
					if (IsTreeCell(x, y))
					{
						var r = TreeRoot(x, y);
						if (!_skip.ContainsKey(r) && !_gUnreach.Contains(r) && HasStand(r.x, r.y, rx, up, down)) roots.Add(r);
						continue;
					}
					if (y >= _b.Bottom || !GroundPending(c) || Skipped(x, y) || !Exposed(x, y) || !HasStand(x, y, rx, up, down)) continue;
					cells.Add(c);
					if (y < colMin[x - _b.Left]) colMin[x - _b.Left] = y;
				}
			}
			// 从高往低削:只要左右 GroundLocal 列里最高那格往下 GroundBand 行以内的
			var list = cells.Where(c =>
			{
				int lt = int.MaxValue;
				for (int i = System.Math.Max(0, c.x - _b.Left - GroundLocal); i <= System.Math.Min(w - 1, c.x - _b.Left + GroundLocal); i++) lt = System.Math.Min(lt, colMin[i]);
				return c.y <= lt + GroundBand;
			}).ToList();
			list.AddRange(roots);
			return list;
		}

		static void GroundStep(Player p)
		{
			if (_gStartFrame < 0) { _gStartFrame = _frames; _gDug0 = _dug; _gChop0 = _chopped; }
			if (_gCands == null || _frames - _gFrame >= GroundRefresh) { _gCands = GroundCands(p); _gFrame = _frames; }
			_gCands.RemoveAll(c => !GroundPending(c));
			if (_gCands.Count == 0)
			{
				// 收工前按最新地图再算一遍(缓存里没了不代表真没了:下面一层刚露出来)
				if (_gFrame != _frames) { _gCands = null; return; }
				_groundDone = true;
				_gNote = $"走过去清地形完了:挖 {_dug - _gDug0} 格、砍树 {_chopped - _gChop0} 次,用了 {(_frames - _gStartFrame) / 60} 秒;走过去还够不着、留给层平台的 {_gUnreach.Count} 格";
				Note(_gNote);
				Go(Ph.Approach);
				return;
			}
			int px = Predicates.PillarCol(p), cy = ActExecutor.OriginCy(p);
			// 上一趟寻路没走到(规划失败、超时、被叫停):这一格和它周围 GroundFailRadius 格里的候选一起标走不过去,不再一格格各试两趟。
			// 11-22 没翅膀实测:77 格走不过去,每格 2 趟 × 约 7 秒规划预算,白花 1075 秒;它们多半挤在同一面崖上
			if (_gNavTarget.x >= 0)
			{
				var gt = _gNavTarget;
				_gNavTarget = (-1, -1);
				bool failed = _gNavTimedOut || RecedingNav.LastStop != null && RecedingNav.LastStop != "done";
				_gNavTimedOut = false;
				if (failed && GroundPending(gt) && !InReach(p, gt, place: false))
				{
					int n = 0;
					foreach (var c in _gCands.ToList())
						if (System.Math.Abs(c.x - gt.x) <= GroundFailRadius && System.Math.Abs(c.y - gt.y) <= GroundFailRadius) { _gUnreach.Add(c); _gCands.Remove(c); n++; }
					_gUnreach.Add(gt); _gCands.Remove(gt);
					DiagLog.Write($"[arena] 走过去清地形:去 ({gt.x},{gt.y}) 没走到({RecedingNav.LastStop ?? "超时"}),它和周围 {GroundFailRadius} 格里 {n} 格一起留给层平台");
					// 11-24 鱼文第 7 条/克文第 12 条:两座平台都卡在走过去清地形("山爬不上去",unreach 4,每趟 20 秒),
					// 两个 AI 都是重发 walk_clear=false 才过去。连着几趟走不到、中间一格没清掉 = 山走不上去:
					// 自动跳过整个清地形,剩下的交给层平台
					if (_dug + _chopped == _gFailMark) _gFailRun++; else { _gFailRun = 1; _gFailMark = _dug + _chopped; }
					if (_gFailRun >= GroundFailStreakMax) { SkipGround($"连着 {_gFailRun} 趟走不过去、中间一格没清掉(山爬不上去?)"); return; }
					return;
				}
			}
			if (_frames - _gStartFrame > GroundMaxFrames) { SkipGround($"清了 {GroundMaxFrames / 3600} 分钟还没完"); return; }
			// 12-02 bug 1:让路打断时正在挖的那一格,打完先回去接着挖它(够得着就挖,够不着走回去),不另挑一格
			if (_yieldGround.x >= 0)
			{
				var yg = _yieldGround;
				_yieldGround = (-1, -1);
				if (GroundPending(yg) && !Skipped(yg.x, yg.y))
				{
					if (InReach(p, yg, place: false)) { if (Clear(p, yg)) return; }
					else if (_gNavTried.GetValueOrDefault(yg) < GroundNavTries)
					{
						_gNavTried[yg] = _gNavTried.GetValueOrDefault(yg) + 1;
						_gNavTarget = yg;
						bool ytree = IsTreeCell(yg.x, yg.y);
						var ytool = ytree ? BestTool(p, it => it.axe) : BestTool(p, it => it.pick);
						RecedingNav.Start(yg.x, yg.y, RecedingNav.Mode.Reach, (ytool.slot >= 0 ? p.inventory[ytool.slot].tileBoost : 0) - 1, noPlace: true);
						_sub = Sub.Nav; _subFrames = 0;
						Note($"让路完了,回去接着挖刚才那格 ({yg.x},{yg.y}),人在({px},{cy})");
						return;
					}
				}
			}
			// 手边够得着的先挖(从上往下,近的先)。树根按斧子量
			(int x, int y)? here = null;
			foreach (var c in _gCands.OrderBy(c => c.y).ThenBy(c => System.Math.Abs(c.x - px)))
				if (!_gCloser.Contains(c) && InReach(p, c, place: false)) { here = c; break; }
			if (here is (int, int) h)
			{
				if (!Clear(p, h)) _gCands.Remove(h);
				return;
			}
			// 够不着:走过去(寻路能挖不放块)。离人近的先,上下差的算两倍(少爬)
			// 原版说够不着的那格排最前(就在手边,走近一点就行)
			var t = _gCands.OrderBy(c => _gCloser.Contains(c) ? 0 : 1).ThenBy(c => System.Math.Abs(c.x - px) + 2 * System.Math.Abs(c.y - cy)).First();
			_gCloser.Remove(t);
			int tries = _gNavTried.GetValueOrDefault(t);
			if (tries >= GroundNavTries)
			{
				_gUnreach.Add(t); _gCands.Remove(t);
				DiagLog.Write($"[arena] 走过去清地形:({t.x},{t.y}) 走了 {tries} 趟还够不着({RecedingNav.LastStop ?? "-"}),留给层平台");
				return;
			}
			_gNavTried[t] = tries + 1;
			_gNavTarget = t;
			bool tree = IsTreeCell(t.x, t.y);
			var tool = tree ? BestTool(p, it => it.axe) : BestTool(p, it => it.pick);
			RecedingNav.Start(t.x, t.y, RecedingNav.Mode.Reach, (tool.slot >= 0 ? p.inventory[tool.slot].tileBoost : 0) - 1, noPlace: true);
			_sub = Sub.Nav; _subFrames = 0;
			if (tries == 0 && (tree || _gNavTried.Count % 20 == 1)) Note($"走过去清地形:去{(tree ? "砍树根" : "挖")} ({t.x},{t.y}),人在({px},{cy}),还剩 {_gCands.Count} 格露在外面");
		}

		const int GroundFailStreakMax = 3, GroundMaxFrames = 60 * 60 * 4;
		static int _gFailRun, _gFailMark = -1;

		static void SkipGround(string why)
		{
			_groundDone = true;
			_gNote = $"走过去清地形自动跳过:{why}。挖了 {_dug - _gDug0} 格、砍树 {_chopped - _gChop0} 次,剩下 {_gCands?.Count ?? 0} 格 + 走不到的 {_gUnreach.Count} 格交给层平台(下次可直接加 \"walk_clear\":false)";
			Note(_gNote);
			if (RecedingNav.Active) RecedingNav.Stop();
			_gFailRun = 0; _gFailMark = -1;
			Go(Ph.Approach);
		}

		// ── 边走边干(11-22 主播:"还有一个方法可以加快建造,就是在走路的过程中进行建造")──
		// 以前一律"走到 → 停稳 → 挥 → 再走":走过去清地形时每个目标都要寻路到跟前,沿层往外铺时挪到离目标 3 列停下才动手。
		// 原版手和脚是分开的,边走边挖、边走边放都行。现在两段路上顺手做手边够得着的:
		//   · 走过去清地形的寻路走平路那一步(NavRunner.AllowsPassingUse,捕虫网也是这时候顺手挥):挖露在外面的格、砍树根。
		//     不挖脚下和前面要走的地:脚那一行往下的只挖身后 2 列以外的(挖了前面的,寻路要踩的地就没了,得重算路);
		//   · 沿着层往外挪(SettleAt)的时候:这一边下一格要做的(清头顶、铺平台、插火把、清下面)够得着就做,不挖身子底下那几格。
		// 挥的那一下照常走 ItemUseCoordinator(StateSnapshotPlayer 在寻路/挪位那两个分支里替它按键);挥完按同一套结果记账(OnUseDone)。
		// 路走完了这一下还没挥完就接着当普通的"用"等它挥完。让路、停工时一起停。/combat_tune 没加开关,对比改 PassOn
		public static bool PassOn = true;
		static bool _passOn, _passPlace, _passChop, _passTorch;
		static (int x, int y) _passCell = (-1, -1);
		static int _passN;
		public static bool PassingUse => _passOn && ItemUseCoordinator.IsActive && IsRunning;

		static void PassTick(Player p)
		{
			if (_passOn)
			{
				if (ItemUseCoordinator.IsActive) return;
				// 顺手那一下挥完了:按普通的"用"记账,手上的子动作(寻路/挪位)不动
				_passOn = false;
				var keep = (_cur, _useIsPlace, _useIsChop, _useIsTorch, _closer);
				_cur = _passCell; _useIsPlace = _passPlace; _useIsChop = _passChop; _useIsTorch = _passTorch;
				OnUseDone();
				(_cur, _useIsPlace, _useIsChop, _useIsTorch, _closer) = keep;
				_passN++;
				return;
			}
			if (!PassOn || _paused || ItemUseCoordinator.IsActive || p.itemAnimation > 0) return;
			if (_ph == Ph.Ground && _sub == Sub.Nav && Nav.Game.NavRunner.IsActive && Nav.Game.NavRunner.AllowsPassingUse) GroundPass(p);
			else if (_ph == Ph.Layers && _sub == Sub.Settle && SettleAt.IsRunning && !_grabAfter) LayerPass(p);
		}

		// 路走完了顺手那一下还没挥完:接着当普通的"用"(SubBusy 等它挥完再记账)。返回 true = 转过去了
		static bool PassToUse()
		{
			if (!_passOn) return false;
			_passOn = false;
			if (!ItemUseCoordinator.IsActive)
			{
				var keep = (_cur, _useIsPlace, _useIsChop, _useIsTorch);
				_cur = _passCell; _useIsPlace = _passPlace; _useIsChop = _passChop; _useIsTorch = _passTorch;
				OnUseDone();
				(_cur, _useIsPlace, _useIsChop, _useIsTorch) = keep;
				_passN++;
				return false;
			}
			_cur = _passCell; _useIsPlace = _passPlace; _useIsChop = _passChop; _useIsTorch = _passTorch;
			_sub = Sub.Use; _subFrames = 0;
			_passN++;
			return true;
		}

		// 起一下顺手的:Clear/Place/PlaceTorch 照常发起(它们会把子动作改成 Use),这里把子动作改回去,记成顺手的。
		// 发起的不是一下普通的挥(浇水防岩浆、开箱子)就撤掉,留给停下来以后照常做
		static bool PassStart(Player p, (int x, int y) c, bool place, bool stone, bool torch)
		{
			var sub = _sub; int sf = _subFrames;
			var keep = (_cur, _useIsPlace, _useIsChop, _useIsTorch);
			bool Box(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileContainer[Main.tile[x, y].TileType];
			if (LavaNear(c, out _) || Box(c.x, c.y) || Box(c.x, c.y - 1)) return false;
			if (torch) PlaceTorch(p, c); else if (place) Place(p, c, stone); else Clear(p, c);
			if (!IsRunning) return true;   // 没料了(OutOfMaterial)整座停了
			bool ok = _sub == Sub.Use && ItemUseCoordinator.IsActive;
			if (ok)
			{
				_passOn = true; _passCell = _cur; _passPlace = _useIsPlace; _passChop = _useIsChop; _passTorch = _useIsTorch;
			}
			else if (_sub == Sub.Pour || _sub == Sub.Chest) { if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop(); if (TreasureGrab.IsRunning) TreasureGrab.Stop(); }
			_sub = sub; _subFrames = sf;
			(_cur, _useIsPlace, _useIsChop, _useIsTorch) = keep;
			return ok;
		}

		static void GroundPass(Player p)
		{
			if (_gCands == null || _gCands.Count == 0) return;
			int px = Predicates.PillarCol(p), feet = ActExecutor.OriginCy(p);
			int dir = p.velocity.X > 0.3f ? 1 : p.velocity.X < -0.3f ? -1 : 0;
			foreach (var c in _gCands.OrderBy(c => c.y).ThenBy(c => System.Math.Abs(c.x - px)))
			{
				if (_gCloser.Contains(c) || !GroundPending(c)) continue;
				// 脚那一行往下:只挖身后 2 列以外的(站着的地、前面要走的地都不动)
				if (c.y > feet && (dir == 0 || (c.x - px) * dir > -2)) continue;
				if (!InReach(p, c, place: false)) continue;
				if (PassStart(p, c, false, false, false)) return;
			}
		}

		// 这一格是铺(平台/石块)、插火把还是挖:和 LayersStep 同一套判断
		static void CellKind(Level lvl, (int x, int y) c, out bool place, out bool stone, out bool torch)
		{
			bool seal = IsSealCell(lvl, c);
			bool has = Main.tile[c.x, c.y].HasTile;
			place = (c.y == lvl.Row && !seal || seal) && !has;
			torch = !has && (Gem(_b) ? IsTorchSpot(_b, c.x, c.y) : !lvl.Temp && c.y == lvl.Row - 1 && IsTorchCol(_b, c.x));
			bool anchor = IsTorchAnchor(_b, c.x, c.y) && !has;
			if (anchor) place = true;
			stone = place && (Gem(_b) && (!lvl.Temp || anchor) || seal || !lvl.Temp && Dd2Floor(_b, c.y));
		}

		static void LayerPass(Player p)
		{
			if (_plan == null) return;
			var lvl = _plan.FirstOrDefault(l => l.Row == _k);
			if (lvl == null || lvl.Teardown) return;
			int side = System.Math.Sign(_settleTo - _settleFromX);
			if (side == 0 || !DoSide(side)) return;
			var t = FirstPending(lvl, side, Up(p), Down(p), _plan);
			if (t == null) return;
			var c = t.Value;
			if (NpcHouse(c.x, c.y) || KeptFurniture(c.x, c.y, out _)) return;
			CellKind(lvl, c, out bool place, out bool stone, out bool torch);
			// 身子底下那几格(脚踩的那行往下、身子左右各宽一列)不挖:挖了就掉下去
			var (bl, br) = Predicates.BodyCols(p);
			if (!place && !torch && c.y >= StandRow(p) && c.x >= bl - 1 && c.x <= br + 1) return;
			if ((place || torch) && BodyOn(p, c)) return;   // 压着身子的格放不进去,留给停下来以后退开再补
			if (!(torch ? InReachTorch(p, c) : InReach(p, c, place, stone))) return;
			PassStart(p, c, place, stone, torch);
		}

		// ── 2 中线 ──

		// 中线上要是绳的格(从地面上一格到绳顶)
		static IEnumerable<(int x, int y)> ColumnCells(Blueprint b)
		{
			int g = GroundRow(b);
			if (g < 0) yield break;
			for (int y = g - 1; y >= RopeTop(b); y--) yield return (b.X, y);
		}

		// 中线两边贴身的那两列:人挂绳时身子宽 20px,两边各压 2px,实心的话爬不动
		static IEnumerable<(int x, int y)> ColumnSides(Blueprint b)
		{
			int g = GroundRow(b);
			if (g < 0) yield break;
			for (int y = g - 1; y >= System.Math.Max(b.Top, RopeTop(b) - 2); y--)
			{
				yield return (b.X - 1, y);
				yield return (b.X + 1, y);
			}
		}

		static bool ColumnCellPending((int x, int y) c) => !IsRope(c.x, c.y) && !_skip.ContainsKey(c);
		static bool SidePending((int x, int y) c) => Predicates.IsWall(c.x, c.y) && !_skip.ContainsKey(c);

		static bool ColumnDone() => !ColumnCells(_b).Any(ColumnCellPending) && !ColumnSides(_b).Any(SidePending);

		static bool _waitRopeNoted;

		static void Column(Player p)
		{
			if (ColumnDone())
			{
				if (!_columnNoted) { _columnNoted = true; Note("中线的绳到顶了"); }
				_waitRopeNoted = false;
				Go(Ph.Layers);
				return;
			}
			// 右半和帮忙的不放中线绳(两个人在同一列放绳会互相挖掉对方的):等队友放好。等的时间不算"一格没做成"
			if (Part > 0 || Help || JoinNoRope && MateOn(_b))
			{
				if (!_waitRopeNoted) { _waitRopeNoted = true; Note($"{(Help ? "帮忙" : "右半")}:中线绳归队友放,等它放好再上层"); }
				_idle = 0;
				return;
			}
			_columnNoted = false;
			var at = Where(p);
			int cx = _b.X;
			// 正在补断绳(12-02 bug 10):人不在绳上也不在底部(寻路走到断口旁边了),就地补,别回底部
			if (_gapMode && !at.rope && !AtBase(p) && FixRopeGaps(p, at, -1)) return;
			// 不在中线底部:回去(Approach 会判能不能平地挪过去,不能就寻路)
			if (!at.rope && !AtBase(p)) { Go(Ph.Approach); return; }
			// 站在底部时绳从地面上一格起放(不拿 OriginCy:半砖上它读成地面那一行,第一根绳会去挖地面)
			int feet = at.rope ? ActExecutor.OriginCy(p) : GroundRow(_b) - 1;
			// 先清:两边贴身的实心块 + 中线上不是绳的东西,从下往上,够得着的先做
			foreach (var c in ColumnSides(_b).Where(SidePending).Concat(ColumnCells(_b).Where(c => c.y <= feet && ColumnCellPending(c) && Main.tile[c.x, c.y].HasTile))
				.OrderByDescending(c => c.y))
			{
				if (!InReach(p, c, place: false)) continue;
				if (Clear(p, c)) return;
			}
			// 中线有一格被跳过(挖不动)就没法往上放了
			var stuck = ColumnCells(_b).FirstOrDefault(c => _skip.ContainsKey(c));
			if (_skip.ContainsKey(stuck) && stuck.y < feet) { Fail($"中线({stuck.x},{stuck.y})清不掉:{_skip[stuck]}"); return; }

			// 人往上要放的绳都已经在了,剩下的是绳梯管不到的(两边贴身的实心块、脚下面中线上的杂物)而且够不着:
			// 顺绳爬到它旁边去清(在下面就爬到它上面 3 行,在上面就爬到它下面 3 行);爬到了还够不着就跳过,留给清层时挖。
			// 11-09 地下丛林大战斗平台2:绳 99/99 到顶,人挂在绳顶(脚 740),左边 1933 列 824..827 还有泥够不着,
			// 绳梯"往上 4 根"全是绳放 0 根就收工,下一帧再起,每 30 帧转一圈;一直在"放绳"不让路,人挂在绳顶被打死
			if (!ColumnCells(_b).Any(c => c.y <= feet && ColumnCellPending(c)))
			{
				var far = ColumnSides(_b).Where(SidePending)
					.Concat(ColumnCells(_b).Where(c => c.y > feet && ColumnCellPending(c) && Main.tile[c.x, c.y].HasTile))
					.OrderBy(c => System.Math.Abs(c.y - feet)).Select(c => ((int x, int y)?)c).FirstOrDefault();
				if (far is (int, int) fc)
				{
					if (!at.rope) { _sub = Sub.Grab; _subFrames = 0; return; }   // 站在底部,绳已经在头顶:先抓绳
					int to = System.Math.Clamp(fc.Item2 > feet ? fc.Item2 - 3 : fc.Item2 + 3, RopeTop(_b) + 3, GroundRow(_b) - 1);
					if (to == feet) { Skip(fc, $"挂在中线绳上够不着(人脚在{feet})"); return; }
					Note($"中线旁边({fc.Item1},{fc.Item2})还没清、够不着,顺绳爬到脚踩{to + 1}行去清");
					StartClimb(to);
					return;
				}
			}

			// 中线断了(12-02 bug 10):人挂在断口上面,绳梯从脚往上放管不到下面断开的段;或者上一趟绳梯放了 0 根。按地图去补
			if (FixRopeGaps(p, at, feet)) return;

			int id = BestRope(out _);
			if (id < 0) { OutOfMaterial("rope"); return; }
			int n = System.Math.Max(1, feet - RopeTop(_b) + 1);
			// 绳钉在中线那一列、从 feet 那一格起(人身子中心偏一点时 OriginCx 可能是隔壁列)
			if (!RopeLadder.Start(id.ToString(), n, out string why, startWy: feet, col: cx))
			{
				if (_tries++ > MaxTries) Fail("绳梯起不来:" + why);
				return;
			}
			_sub = Sub.Rope; _subFrames = 0;
		}

		// ── 【中线绳断了补段】(12-02 传奇第三天 克 bug 10:中线绳在 1154~1159、1177~1183 两段被挖断,site.rope 86/99,
		// 任务一直"放绳 done 放了0",phase 在"放中线的绳"反复空转,克手动 /place_at 绳补上才好)──
		// 根因:人从旁边的绳口抓上了断口【上面】那截绳,Column 的绳梯从脚往上放,上面全是绳 → done 放 0;下面断开的格是空的,
		// "far"那段只管有东西要挖的格,谁都不管,下一帧再起绳梯。
		// 现在:断口 = 中线上空着、上面某处有绳的格(RopeBreaks)。人挂在断口上面、或者上一趟绳梯放了 0 根,进补段模式(_gapMode):
		//   挨着现成绳/方块的那格先补(原版绳要上下有东西挂),离人近的先;够得着就放;挂在绳上就顺绳爬到离它 2 格的绳上再放;
		//   都不行就寻路走到够得着它的地方。同一格 GapTriesMax 次还补不上 → failed,原因写出是哪几段(列, 行~行)
		const int GapTriesMax = 6;
		static bool _gapMode;
		static readonly Dictionary<(int, int), int> _gapTries = new();

		// 中线上断开的格:空着(没方块)、还没跳过、上面有绳。最上面那截还没放到顶的不算(那是绳梯从下往上的活)
		static List<(int x, int y)> RopeBreaks()
		{
			var list = new List<(int x, int y)>();
			int g = GroundRow(_b);
			if (g < 0) return list;
			bool ropeAbove = false;
			for (int y = RopeTop(_b); y <= g - 1; y++)
			{
				if (!Predicates.InBounds(_b.X, y)) continue;
				if (IsRope(_b.X, y)) { ropeAbove = true; continue; }
				if (ropeAbove && !Main.tile[_b.X, y].HasTile && !_skip.ContainsKey((_b.X, y))) list.Add((_b.X, y));
			}
			return list;
		}

		// 断开的格按连续的行并成段:"列 x 行 1154~1159、1177~1183"
		static string GapSegs(List<(int x, int y)> gaps)
		{
			if (gaps.Count == 0) return "";
			var ys = gaps.Select(c => c.y).OrderBy(y => y).ToList();
			var segs = new List<string>();
			int a = ys[0], prev = ys[0];
			for (int i = 1; i <= ys.Count; i++)
			{
				if (i < ys.Count && ys[i] == prev + 1) { prev = ys[i]; continue; }
				segs.Add(a == prev ? $"{a}" : $"{a}~{prev}");
				if (i < ys.Count) { a = prev = ys[i]; }
			}
			return $"中线 {gaps[0].x} 列 行 {string.Join("、", segs)}(共 {gaps.Count} 格)";
		}

		// 返回 true = 这一帧发起了动作(放/爬/寻路)或者已经停工;false = 没有要补的(或不归它管),照旧走绳梯
		static bool FixRopeGaps(Player p, (bool rope, int level) at, int feet)
		{
			var gaps = RopeBreaks();
			if (gaps.Count == 0)
			{
				if (_gapMode) { _gapMode = false; Note("中线断开的绳补齐了"); }
				return false;
			}
			if (!_gapMode)
			{
				// 绳梯管得到的不接手:只接人挂在绳上、断口在脚下面的
				if (!(at.rope && feet >= 0 && gaps.Any(q => q.y > feet))) return false;
				_gapMode = true;
				Note($"中线绳断了:{GapSegs(gaps)};人挂在上面(脚{feet}),绳梯从脚往上放管不到,过去补");
			}
			int id = BestRope(out _);
			if (id < 0) { OutOfMaterial("rope"); return true; }
			int slot = PlaceAction.FindSlotById(id);
			if (slot < 0) { OutOfMaterial("rope"); return true; }
			int px = Predicates.PillarCol(p), cy = ActExecutor.OriginCy(p);
			// 挨着现成的绳/方块(挂得住)的先补,离人近的先
			bool Anchored((int x, int y) g) => Predicates.InBounds(g.x, g.y - 1) && Main.tile[g.x, g.y - 1].HasTile || Predicates.InBounds(g.x, g.y + 1) && Main.tile[g.x, g.y + 1].HasTile;
			var c = gaps.OrderBy(g => Anchored(g) ? 0 : 1).ThenBy(g => System.Math.Abs(g.y - cy)).First();
			int n = _gapTries.GetValueOrDefault(c);
			if (n >= GapTriesMax)
			{
				string lw = LastWhy(c);
				Fail($"中线绳断了补不上:{GapSegs(gaps)};({c.x},{c.y}) 试了 {n} 次{(lw.Length > 0 ? ",最后一次 " + lw : "")}{(RecedingNav.LastStop != null ? ",寻路 " + RecedingNav.LastStop : "")},人在({px},{cy})。"
					+ "可以手动在这几格 /place_at 绳,补好再 /arena_build");
				return true;
			}
			if (Reach.CanPlaceWith(p, c.x, c.y, p.inventory[slot]))
			{
				_gapTries[c] = n + 1;
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = c.x, TargetWy = c.y, Slot = slot, Strict = false });
				Begin(c, Sub.Use, place: true, rope: true);
				return true;
			}
			if (at.rope)
			{
				// 挂在绳上:顺绳爬到离断口 2 格的那根绳上(那格得是绳,不是就再往人这边靠),再往断口里放
				int dir = c.y > cy ? 1 : -1;
				int to = dir > 0 ? System.Math.Max(cy, c.y - 2) : System.Math.Min(cy, c.y + 2);
				while (to != cy && !IsRope(_b.X, to)) to -= dir;
				if (to != cy)
				{
					_gapTries[c] = n + 1;
					Note($"顺绳爬到脚踩{to + 1}行,去补断开的 ({c.x},{c.y})");
					StartClimb(to);
					return true;
				}
			}
			// 站在中线底部、头顶就是绳:先抓绳,下一步顺绳爬过去
			if (!at.rope && AtBase(p) && (IsRope(_b.X, cy) || IsRope(_b.X, cy - 1)))
			{
				_gapTries[c] = n + 1;
				_sub = Sub.Grab; _subFrames = 0;
				return true;
			}
			// 不在绳上(或顺绳够不着):寻路走到够得着它的地方
			_gapTries[c] = n + 1;
			RecedingNav.Start(c.x, c.y, RecedingNav.Mode.Reach, 0);
			_sub = Sub.Nav; _subFrames = 0;
			Note($"去补中线断开的绳 ({c.x},{c.y}),人在({px},{cy})(第 {n + 1} 次)");
			return true;
		}

		// ── 3 一级一级(层平台 + 站脚排) ──
		//
		// 原版手长(11-07 主播:不开长手臂,慢一点没关系):脚在 F 行时够得到 F-Up .. F+Down 行(Up = tileRangeY+镐的 tileBoost+1,
		// Down = tileRangeY+tileBoost-1,原版 5 和 3),左右 tileRangeX+tileBoost 格。
		// 所以"整片清空"时有的行从任何一层上都够不着:两层平台之间那几行(间距 20 时 7 行),最上层再往上那片。
		// 这些地方要是还有东西,就起一条【站脚排】(PlanTopDown):原有的实心块直接站,空的补平台,从中线往外边挖边走。
		// 11-09 主播:"你最好从高处往低处建造,这样就可以少挖掘很多方块以及垫脚的部分可以用原来方块代替"——整片清空一律从上往下,先做最高那一级。
		// (以前从下往上:在够不着的行下面铺临时脚手架,那一行原有的方块先挖掉再铺平台,用完再拆,一格要动三次。)
		// 挖干净了站脚排就不再算"要用的":下面那一层够得着就当杂物顺手挖掉,够不着就站在上面从外往里拆。全按地图现算,不记进度

		// Teardown:要拆的旧平台排,人站在它上面从最外头往里拆(主播 11-07:"为什么不直接站在旧的平台上依次拆除")
		// Natural:宝石农场从上往下建时站脚的那一排(11-08 主播:"上面原有的石头可以站人,如果是空气的话就自己补齐能够站的方块/平台")。
		// 原有的实心块就站在上面,空着的补平台;用完了站在上面从外往里挖掉
		sealed class Level { public int Row; public bool Temp, Teardown, Natural; public int Lo, Hi; }

		// 这一轮用过的站脚排:上面挖完了要把它自己拆掉
		static readonly HashSet<int> _walkways = new();

		static int Boost(Player p)
		{
			var t = BestTool(p, it => it.pick);
			return t.slot >= 0 ? p.inventory[t.slot].tileBoost : 0;
		}
		static int Up(Player p) => System.Math.Max(2, Player.tileRangeY + Boost(p) + 1);
		static int Down(Player p) => System.Math.Max(1, Player.tileRangeY + Boost(p) - 1);

		// ── 施工手长(11-07 主播:"挖掘距离稍微调高一点,不用脚手架的距离即可","该设置只在两个建设中有效")──
		// 只在建场地时、每帧 ResetEffects 之后给 tileRangeX/Y 加 _arm(原版每帧把它们打回 5/4,停工下一帧就自己还原)。
		// _arm 开工时按场地算:最少加多少,两层平台之间、最上层往上那片就都能从某一层平台上够着,不用搭脚手架;但最多 +2(主播:"和正常高2格就行了")。
		// 原版手长下斧钻(tileBoost −1)往上只够 4 行:两层之间要 +2~3,战斗平台最上面 9 行要 +4,刷怪场最上面 19 行要 +14。
		// +2 时两层之间都够得着;刷怪场最上面那片还够不着,照旧用脚手架兜底。/arena_build 的 arm 只能往下调(0~2)
		const int MaxArm = 2;
		static int _arm, _applied;
		public static int Arm => IsRunning ? _arm : 0;

		public static void ArmKeep()
		{
			_applied = 0;
			if (!IsRunning || _arm <= 0 || Concessions.LongArmOn) return;
			Player.tileRangeX += _arm;
			Player.tileRangeY += _arm;
			_applied = _arm;
		}

		// 不搭脚手架要加几格:按原版手长(加上之前)模拟每一层平台够得着的行,看整片(full)或每层上面 3 行(rows)是不是都盖住
		static int NeededArm(Blueprint b, Player p)
		{
			int baseY = Player.tileRangeY - _applied, pb = Boost(p);   // 这一帧已经加上的先减掉
			for (int e = 0; e <= 30; e++)
			{
				int up = System.Math.Max(2, baseY + e + pb + 1), down = System.Math.Max(1, baseY + e + pb - 1);
				var cov = new bool[b.Bottom - b.Top + 1];
				for (int k = 0; k < b.Size; k++)
				{
					int f = LayerRow(b, k) - 1;
					for (int y = f - up; y <= f + down; y++) if (y >= b.Top && y <= b.Bottom) cov[y - b.Top] = true;
				}
				bool ok = true;
				for (int y = b.Top; y <= b.Bottom && ok; y++)
				{
					bool need = Full(b) || Enumerable.Range(1, HeadRows).Any(r => IsLayerRow(b, y + r));
					if (need && !cov[y - b.Top] && !IsLayerRow(b, y)) ok = false;
				}
				if (ok) return e;
			}
			return 30;
		}

		static bool IsLayerRow(Blueprint b, int y)
		{
			int d = b.Bottom - y, gap = GapOf(b);
			return d >= 0 && d % gap == 0 && d / gap < b.Size;
		}

		// 场地里这一格该空着却还有东西(不看跳过)。
		// full(默认,11-07 主播:除了我们的层平台、中线绳、正在用的脚手架,别的平台、方块一律不要):有任何东西就算,火把、草、树、旧平台、旧绳都挖。
		// rows(full:false):只管每层平台上面 3 行里人走不过去的实心块和会把人顺上去的旧平台
		static bool Dirty(Blueprint b, int x, int y, List<Level> plan)
		{
			if (!Predicates.InBounds(x, y) || x == b.X || x < b.Left || x > b.Right || y < b.Top || y > b.Bottom) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile) return false;
			// 根本动不了的不算杂物(11-09 主播:"出了bug,禁挖蜂巢发力了"):以前每次重开游戏跳过列表清空,禁挖的蜂巢、球茎/幼虫/暗影珠、
			// 托着球茎和幼虫的那格又算"要清的",计划为它们起站脚排(大战斗平台2 每次 792、802、823),搭好走过去才发现挖不了再拆
			if (Untouchable(x, y)) return false;
			bool plat = TileID.Sets.Platforms[t.TileType];
			if (plat && IsLayerRow(b, y)) return false;
			// 宝石农场:地面那排石头是这一层本身;种下的宝石果苗和长成的宝石树是庄稼,重建时不挖
			if (Gem(b) && (IsLayerRow(b, y) && LayerOk(b, x, y) || IsGemCrop(t.TileType))) return false;
			// 撒旦军队平台:底层地板那排实心块就是这一层本身
			if (Dd2Floor(b, y) && SolidFloor(x, y)) return false;
			// 地面格上面已经种了苗/长了树:就算不是普通石块也不换,挖了苗就毁了(原版宝石树在黑檀石这些上也长)
			if (Gem(b) && IsLayerRow(b, y) && StoneFloor(x, y) && Predicates.InBounds(x, y - 1)
				&& Main.tile[x, y - 1].HasTile && IsGemCrop(Main.tile[x, y - 1].TileType)) return false;
			// 我们自己插的火把(每层平台上面那一格、中线左右每 10 格)不算杂物
			if (TileID.Sets.Torch[t.TileType] && IsTorchSpot(b, x, y)) return false;
			// 吊在层平台正下方的旗子不算杂物(11-09 主播:挂旗要在身边 6 格里找地方,站在场地层平台上时就挂在脚下平台底下,见 BannerSpotOk)
			if (t.TileType == TileID.Banners && BannerUnderLayer(b, x, y - (t.TileFrameY / 18) % 3)) return false;
			// 撒旦军队的水晶座(主播 11-09:用打机械三王的战斗平台守水晶,座子放底层)不算杂物
			if (t.TileType == Dd2.StandTile) return false;
			// 宝石农场顶行火把贴着的那块石头也不是杂物
			if (IsTorchAnchor(b, x, y) && Predicates.IsWall(x, y)) return false;
			if (!Full(b))
			{
				bool head = false;
				for (int r = 1; r <= HeadRows; r++) if (IsLayerRow(b, y + r)) head = true;
				return head && (Predicates.IsWall(x, y) || plat);
			}
			// 正在用的级:脚手架的平台、宝石农场站脚排里能站的实心块,都先留着
			if ((plat || Predicates.IsGround(x, y)) && plan != null)
				foreach (var l in plan)
					if (l.Temp && !l.Teardown && l.Row == y && x >= l.Lo && x <= l.Hi && (plat || l.Natural)) return false;
			return true;
		}

		// 还能看出要做的格(给状态用,脚手架的平台也算杂物)
		static bool HeadCellDirty(Blueprint b, int x, int y) => Dirty(b, x, y, null);

		// 这一轮的"级":层平台 + 要用的脚手架。30 帧算一次
		static List<Level> _plan;
		static int _planFrame = -1000;
		static List<Level> Plan(Player p)
		{
			if (_plan != null && _frames - _planFrame < 30) return _plan;
			int up = Up(p), down = Down(p);
			var plan = new List<Level>();
			var covered = new bool[_b.Bottom - _b.Top + 1];
			void Cover(int s)
			{
				for (int y = s - 1 - up; y <= s - 1 + down; y++)
					if (y >= _b.Top && y <= _b.Bottom) covered[y - _b.Top] = true;
				if (s >= _b.Top && s <= _b.Bottom) covered[s - _b.Top] = true;
			}
			for (int k = 0; k < _b.Size; k++)
			{
				int r = LayerRow(_b, k);
				plan.Add(new Level { Row = r, Lo = _b.Left, Hi = _b.Right });
				Cover(r);
			}
			// 整片清空一律从上往下(宝石农场 11-08;战斗平台/刷怪场/大战斗平台 11-09 主播:"你最好从高处往低处建造,这样就可以少挖掘很多方块以及垫脚的部分可以用原来方块代替")。
			// 以前是从下往上,够不着的行在下面铺一条临时脚手架(先挖掉那一行的方块再铺平台、用完再拆),见 docs/ARENA.md
			if (Full(_b)) PlanTopDown(plan, covered, Cover, up, down);
			_plan = plan; _planFrame = _frames;
			return plan;
		}

		// 从上往下(宝石农场 11-08 主播:"建造时我建议从上往下建造,这样就可以少搭建脚手架了";11-09 起所有整片清空的场地都这样)。
		// 从上往下找第一行还要挖、哪一级都够不着的 y,站脚排在够得着 y 的几行里挑(PickWalkway;以前固定 s = y + Up + 1,人站上去刚好够到 y)。
		// 那一排原有的实心块直接站,空着的补平台(FirstPending 里 TempCellOk)。100×18 的农场一排就够:上面 7 行从它上面挖,
		// 它下面 3 行也从它上面往下挖,地面那层管剩下的。站脚排算进 covered,所以它自己那些石头不会被当杂物排进别的级。
		// 上面和下面都干净了,这一排就不再是级,剩下的石头/平台排成拆除级:人站在上面从最外头往里挖,离绳两格以内挂绳挖完
		static void PlanTopDown(List<Level> plan, bool[] covered, System.Action<int> cover, int up, int down)
		{
			var real = new bool[covered.Length];
			var lo = new int[covered.Length]; var hi = new int[covered.Length];
			for (int y = _b.Top; y <= _b.Bottom; y++)
			{
				int i = y - _b.Top, l = int.MaxValue, h = int.MinValue;
				if (_walkways.Contains(y)) continue;   // 站脚排自己的石头不算要挖的(用完再拆)
				for (int x = _b.Left; x <= _b.Right; x++)
				{
					// 顶行还没插的火把也算活:要有一级站得够得着它(建好的农场再发 build 就是靠这条补火把)
					if (!(TorchPending(x, y) && y < _b.Bottom - 1) && (_skip.ContainsKey((x, y)) || !Dirty(_b, x, y, null))) continue;
					// 藤不单独起站脚排(11-09 大战斗平台2:场地顶上那行是天然丛林草,藤一直往 737 里长,为了割 (1838,737) 一根藤
					// 又起了一排 745,要从中线铺近百块平台过去)。藤不挡路;哪一级够得着它的时候照样割,托它的草挖掉它自己就断
					if (Main.tile[x, y].HasTile && TileID.Sets.IsVine[Main.tile[x, y].TileType]) continue;
					l = System.Math.Min(l, x); h = System.Math.Max(h, x);
				}
				real[i] = l <= h; lo[i] = l; hi[i] = h;
			}
			var used = new HashSet<int>();
			for (int y = _b.Top; y <= _b.Bottom; y++)
			{
				int i = y - _b.Top;
				if (covered[i] || !real[i]) continue;
				// 已经站过的排够得着 y 就接着用它,不另起
				int s = _walkways.Where(w => w - 1 - up <= y && w - 1 + down >= y).DefaultIfEmpty(-1).Max();
				if (s < 0) s = PickWalkway(y, up, down, covered, real, lo, hi);
				if (s < 0)
				{
					// 不能压在地面那层的头顶 3 行里:人站在地面上走,头会顶到站脚排的石头走不过去。
					// 11-08 宝石农场2 重启后站脚排定在行 517(地面 520 上面 3 行),地面那层沿着走走不出去,419 格全报够不着跳过
					s = System.Math.Min(y + up + 1, _b.Bottom - 1 - HeadRows);
					while (s > y && (IsLayerRow(_b, s) || Enumerable.Range(1, HeadRows).Any(r => IsLayerRow(_b, s + r)))) s--;
				}
				// 横向范围:这一排要管的所有行(够得着、别的级还没盖住、有活)里要挖的那段并起来,再连到中线绳(人从绳上踏出去)。
				// 以前只看第一行 y:下面几行伸得更远的话哪一级都不管,收工时还留着(11-09 大战斗平台一排要管 7~11 行)
				int l = _b.X - 1, h = _b.X + 1;
				for (int yy = System.Math.Max(_b.Top, s - 1 - up); yy <= System.Math.Min(_b.Bottom, s - 1 + down); yy++)
				{
					int j = yy - _b.Top;
					if (covered[j] || !real[j]) continue;
					l = System.Math.Min(l, lo[j] - 1); h = System.Math.Max(h, hi[j] + 1);
				}
				l = System.Math.Max(_b.Left, l); h = System.Math.Min(_b.Right, h);
				var lv = plan.FirstOrDefault(p => p.Row == s);
				if (lv != null) { lv.Lo = System.Math.Min(lv.Lo, l); lv.Hi = System.Math.Max(lv.Hi, h); }
				else plan.Add(new Level { Row = s, Temp = true, Natural = true, Lo = l, Hi = h });
				if (_walkways.Add(s)) Note($"站脚排定在行{s}(够到行{y}):原有的石头直接站,空的补平台");
				used.Add(s);
				cover(s);
			}
			// 不再要用的站脚排:还剩能站的东西就拆
			foreach (int w in _walkways.ToList())
			{
				if (used.Contains(w)) continue;
				int l = int.MaxValue, h = int.MinValue;
				for (int x = _b.Left; x <= _b.Right; x++)
					if (x != _b.X && !_skip.ContainsKey((x, w)) && Dirty(_b, x, w, null)) { l = System.Math.Min(l, x); h = System.Math.Max(h, x); }
				if (l > h) { _walkways.Remove(w); Note($"站脚排行{w}拆完了"); continue; }
				if (covered[w - _b.Top]) continue;   // 地面那层够得着,当普通杂物挖
				plan.Add(new Level { Row = w, Temp = true, Teardown = true, Natural = true, Lo = l, Hi = h });
				covered[w - _b.Top] = true;
			}
		}

		// 站脚排挑哪一行(11-09 主播:"垫脚的部分可以用原来方块代替"):站上去够得着 y 的那几行里,
		// 先挑盖住 y 往下还没人管的活最多的(少起一排;站脚排自己那行用完会拆掉或被下面那层顺手挖掉,也算盖住),
		// 再挑原有能站的格子(实心块、旧平台、上回的脚手架)最多的(少补平台),再挑靠下的(下面那层够得着它的话,用完当杂物顺手挖掉,不用另外拆)。
		// 不压层平台、不进层平台头顶 3 行(人在层上走会顶头;11-08 宝石农场2 站脚排定在地面上 3 行,地面那层走不出去);
		// 挂绳时脚最高到绳顶下 3 行,所以不高过 Top+4。都不行返回 -1(调用处退回老算法)
		static int PickWalkway(int y, int up, int down, bool[] covered, bool[] real, int[] lo, int[] hi)
		{
			int best = -1, bestCov = -1, bestGround = -1;
			int sMin = System.Math.Max(y - down + 1, _b.Top + 4), sMax = System.Math.Min(y + up + 1, _b.Bottom - 1 - HeadRows);
			for (int s = sMin; s <= sMax; s++)
			{
				if (IsLayerRow(_b, s) || Enumerable.Range(1, HeadRows).Any(r => IsLayerRow(_b, s + r))) continue;
				int cov = 0, l = _b.X - 1, h = _b.X + 1;
				for (int yy = y; yy <= System.Math.Min(_b.Bottom, s - 1 + down); yy++)
				{
					int j = yy - _b.Top;
					if (covered[j] || !real[j]) continue;
					cov++; l = System.Math.Min(l, lo[j] - 1); h = System.Math.Max(h, hi[j] + 1);
				}
				int ground = 0;
				for (int x = System.Math.Max(_b.Left, l); x <= System.Math.Min(_b.Right, h); x++)
					if (x != _b.X && Predicates.IsGround(x, s)) ground++;
				if (cov > bestCov || cov == bestCov && (ground > bestGround || ground == bestGround && s > best))
				{ best = s; bestCov = cov; bestGround = ground; }
			}
			return best;
		}

		// 站脚排上这一格能不能站:原有的实心块、平台都行
		static bool TempCellOk(int x, int y) => Predicates.IsGround(x, y);

		static string LevelName(Level l) => l.Natural ? (l.Teardown ? $"拆站脚排(行{l.Row})" : $"站脚排(行{l.Row})")
			: l.Teardown ? $"拆旧平台(行{l.Row})" : l.Temp ? $"脚手架(行{l.Row})" : $"第{(_b.Bottom - l.Row) / GapOf(_b) + 1}层(行{l.Row})";

		// 这一级往 side 那边,从中线往外第一格要做的:每列先清够得着的行(从上往下),再铺自己那一行(先挖掉占着的)
		static (int x, int y)? FirstPending(Level l, int side, int up, int down, List<Level> plan)
		{
			// 拆旧平台:从最外头往里,人站在里面一点的平台上;离中线两格以内的挂在绳上拆
			if (l.Teardown)
			{
				for (int x = side > 0 ? l.Hi : l.Lo; side > 0 ? x > _b.X : x < _b.X; x -= side)
					if (!_skip.ContainsKey((x, l.Row)) && (l.Natural ? Dirty(_b, x, l.Row, null) && !IsVineAt(x, l.Row) : IsPlatformTile(x, l.Row))) return (x, l.Row);
				return null;
			}
			int feet = l.Row - 1;
			int yTop = System.Math.Max(_b.Top, feet - up), yBot = System.Math.Min(_b.Bottom, feet + down);
			int xEnd = side > 0 ? l.Hi : l.Lo;
			_pickPow = Main.LocalPlayer != null ? BestTool(Main.LocalPlayer, it => it.pick).power : 0;
			// 帮忙且和队友同一层:从尽头往中线,停在队友外侧 HelpGapCells 列;否则照旧从中线往外
			int xFrom = _b.X + side, xTo = xEnd, step = side;
			if (Help && _helpOuter && TeamStatus.MateRowOn(_b.X, _b.Y, Part) == l.Row)
			{
				int mateCol = TeamStatus.MateColOn(_b.X, _b.Y, Part);
				int stop = mateCol >= 0 ? mateCol + side * HelpGapCells : _b.X + side;
				xFrom = xEnd; xTo = stop; step = -side;
				if (side > 0 ? xTo > xFrom : xTo < xFrom) return null;   // 队友已经做到尽头附近了
			}
			for (int x = xFrom; step > 0 ? x <= xTo : x >= xTo; x += step)
			{
				// 先清这一级上面的(从上往下),再铺这一级自己那一格,最后清下面的:先有落脚的平台,人才走得过去。
				// 11-07 下面一行的旧脚手架排在前面,挂在绳上差一点够不着、旁边又没平台可落,跳下去→回中线底部→再爬,转圈到看门狗
				for (int y = yTop; y < l.Row; y++)
					if (!_skip.ContainsKey((x, y)) && Dirty(_b, x, y, plan) && !Skipped(x, y)) return (x, y);
				// 宝石农场顶行的火把:站在站脚排上够得着,上面清完就插
				if (l.Natural && !l.Teardown)
					for (int y = yTop; y < l.Row; y++)
						if (TorchPending(x, y))
						{
							int ax = AnchorX(_b, x);
							if (y == _b.Top && !Predicates.IsWall(ax, y) && !_skip.ContainsKey((ax, y))) return (ax, y);   // 先放贴的那块石头
							return (x, y);
						}
				if (!_skip.ContainsKey((x, l.Row)) && !(l.Natural ? TempCellOk(x, l.Row) : l.Temp ? IsPlatformTile(x, l.Row) : LayerOk(_b, x, l.Row)) && !Skipped(x, l.Row)) return (x, l.Row);
				// 平台铺好了再插这一列的火把(层平台才插,脚手架不插;身上没火把就不插,不算失败)
				if (!l.Temp && IsTorchSpot(_b, x, l.Row - 1) && !Main.tile[x, l.Row - 1].HasTile && !_skip.ContainsKey((x, l.Row - 1)) && TorchSlot(Main.LocalPlayer) >= 0)
					return (x, l.Row - 1);
				for (int y = l.Row + 1; y <= yBot; y++)
					if (!_skip.ContainsKey((x, y)) && Dirty(_b, x, y, plan) && !Skipped(x, y)) return (x, y);
				if (SealPending(l, x, l.Row + 1)) return (x, l.Row + 1);
			}
			// 最底层两头外面那一格也封上(大战斗平台2 (2034,836) 是个缺口,从边上走出去就掉进洞里)
			int end = side > 0 ? _b.Right + 1 : _b.Left - 1;
			if (SealPending(l, end, l.Row)) return (end, l.Row);
			// 【场地两头外面的坑补上】(11-23 大师第一天观众:"坑没堵,掉下去就白送")。实心地板的场地:底层那行和下面一行往外再铺 EdgePad 列,
			// 空着才补(原地有地就不动,高出来的山不挖),从场地尽头往外一格格接过去(放方块要挨着已有的块)
			if (SolidBase(_b) && l.Row == _b.Bottom && !l.Temp && SealPending(l, end, l.Row + 1)) return (end, l.Row + 1);
			if (SolidBase(_b) && l.Row == _b.Bottom && !l.Temp)
				for (int d = 1; d <= EdgePad; d++)
				{
					int ex = end + side * d;
					if (SealPending(l, ex, l.Row)) return (ex, l.Row);
					if (SealPending(l, ex, l.Row + 1)) return (ex, l.Row + 1);
				}
			// 两侧围墙:这一级够得着的那段(和清理同一片行)。先放挨着这一级平台尽头的那格,再一格一格往上(放方块要挨着别的块),
			// 再往下。分半建时左右各管自己那边
			if (WallsOn(_b) && !(Help && _helpOuter))
			{
				// 最上层把场地顶那几行也包了(11-18 实测:战斗平台1 顶上 419、420 两行不在任何一层的施工范围里,漏了)
				int wTop = l.Row == TopLayerRow(_b) ? _b.Top : System.Math.Max(_b.Top, yTop), wBot = System.Math.Min(_b.Bottom + (SealOn(_b) ? 1 : 0), yBot + (l.Row == _b.Bottom ? 1 : 0));
				for (int y = l.Row; y >= wTop; y--) if (WallPending(l, end, y)) return (end, y);
				for (int y = l.Row + 1; y <= wBot; y++) if (WallPending(l, end, y)) return (end, y);
			}
			return null;
		}

		// 【地下场地封底】(11-09 大战斗平台2 打世纪之花:右下角最底层下面是个洞,人按下穿出去、从边上走出去,掉进死胡同里死了)。
		// 地下的场地,最底层平台正下方那一格、两头外面那一格不是实心就补一块(身上最多的那种土石):从底层往下穿最多落一格。
		// 空中、地表的场地不补(主播没要在天上铺一整排方块)
		static bool SealPending(Level l, int x, int y)
		{
			// 中线和两边贴身那两列不封:绳一直放到地面上一格(比底层低两行),ColumnSides 要求绳两边空着。
			// 11-09 直播大战斗平台1:封底往 (2250,907) 放石块、放绳那步又把它挖掉,每 18 帧一轮,转了 60 多秒
			// 实心地板的场地绳只到地板上面一格,中线左右也照封(11-22)
			if (l.Temp || Gem(_b) || l.Row != _b.Bottom || !SealOn(_b) || !SolidBase(_b) && System.Math.Abs(x - _b.X) <= 1) return false;
			if (!Predicates.InBounds(x, y) || _skip.ContainsKey((x, y)) || Predicates.IsWall(x, y) || NpcHouse(x, y) || KeptKind(x, y) != null) return false;
			return !Blueprints.ProtectsOther(x, y, _b);
		}

		// 两侧围墙这一格(场地左边外一列 / 右边外一列,从场地顶到底边,开了封底再往下一格)还没实心
		static bool WallPending(Level l, int x, int y)
		{
			if (l.Temp || Gem(_b) || !WallsOn(_b)) return false;
			if (x != _b.Left - 1 && x != _b.Right + 1 || y < _b.Top || y > _b.Bottom + (SealOn(_b) ? 1 : 0)) return false;
			if (!Predicates.InBounds(x, y) || _skip.ContainsKey((x, y)) || Predicates.IsWall(x, y) || NpcHouse(x, y) || KeptKind(x, y) != null) return false;
			return !Blueprints.ProtectsOther(x, y, _b);
		}

		// 实心地板往场地两头外面多铺几列(补坑,见 FirstPending)
		const int EdgePad = 4;

		// 通行空间:某一层平台上面 3 行(人在层上走、跳的地方),场地范围内、不是中线
		static bool InPassage(int x, int y)
		{
			if (_b == null || x < _b.Left || x > _b.Right || x == _b.X) return false;
			for (int r = 1; r <= HeadRows; r++) if (IsLayerRow(_b, y + r)) return true;
			return false;
		}

		// 收工时通行空间里还剩的实心块(写进收工说明,方便人看为什么没挖)
		static string PassageLeft()
		{
			var left = new List<string>();
			int n = 0;
			for (int k = 0; k < _b.Size; k++)
				for (int x = _b.Left; x <= _b.Right; x++)
					for (int r = 1; r <= HeadRows; r++)
					{
						int y = LayerRow(_b, k) - r;
						if (x == _b.X || !Predicates.IsWall(x, y)) continue;
						n++;
						if (left.Count < 6) left.Add($"({x},{y}){(_skip.TryGetValue((x, y), out var w) ? w : "")}");
					}
			return n == 0 ? "" : $"通行空间(各层上面 3 行)还剩 {n} 格实心:{string.Join("、", left)}{(n > left.Count ? "…" : "")}";
		}

		static bool IsSealCell(Level l, (int x, int y) c) =>
			!l.Temp && !Gem(_b) && (l.Row == _b.Bottom && (c.y == l.Row + 1 || c.y == l.Row && (c.x < _b.Left || c.x > _b.Right))
				|| WallsOn(_b) && (c.x == _b.Left - 1 || c.x == _b.Right + 1));

		// 分半建时只看自己那一边(Part);AllDone 看两边,判整座完工用
		static bool LevelDone(Level l, int up, int down, List<Level> plan) =>
			(!DoSide(1) || FirstPending(l, 1, up, down, plan) == null) && (!DoSide(-1) || FirstPending(l, -1, up, down, plan) == null);

		static bool AllDone(List<Level> plan, int up, int down) =>
			plan.All(l => FirstPending(l, 1, up, down, plan) == null && FirstPending(l, -1, up, down, plan) == null);

		// 接着做手上这一级;做完了换离人现在高度最近、还有活的那一级。都做完 = null
		static Level NextLevel(Player p, List<Level> plan, int up, int down)
		{
			var cur = plan.FirstOrDefault(l => l.Row == _k);
			if (cur != null && !LevelDone(cur, up, down, plan) && HelpOk(cur, current: true)) return cur;
			// 帮忙:从下往上,只挑队友下面隔一层以上还有活的级;下面没有了就去队友那一层从外头往里做(见 _helpOuter)
			if (Help)
			{
				_helpOuter = false;
				var below = plan.Where(l => HelpOk(l) && !LevelDone(l, up, down, plan)).OrderByDescending(l => l.Row).FirstOrDefault();
				if (below != null) return below;
				int mateRow = TeamStatus.MateRowOn(_b.X, _b.Y, Part);
				if (mateRow < 0) return null;
				_helpOuter = true;
				var same = plan.FirstOrDefault(l => l.Row == mateRow && !LevelDone(l, up, down, plan));
				if (same == null) { _helpOuter = false; return null; }
				Note($"下面没活了,去队友那一层(行{same.Row})从{PartName}尽头往中线做,停在离队友 {HelpGapCells} 列");
				return same;
			}
			// 整片清空从上往下(11-09 主播):先做最高那一级。上面清完了,下面那一级要挖的就少了,站脚排也踩得到原有的方块
			if (Full(_b)) return plan.Where(l => !LevelDone(l, up, down, plan)).OrderBy(l => l.Row).FirstOrDefault();
			int cy = ActExecutor.OriginCy(p), bestD = int.MaxValue;
			Level best = null;
			foreach (var l in plan)
			{
				if (LevelDone(l, up, down, plan)) continue;
				int d = System.Math.Abs(l.Row - 1 - cy);
				if (d < bestD) { bestD = d; best = l; }
			}
			return best;
		}

		static void LayersStep(Player p)
		{
			if (!ColumnDone()) { Go(Ph.Column); return; }
			var plan = Plan(p);
			int up = Up(p), down = Down(p);
			var lvl = NextLevel(p, plan, up, down);
			if (lvl == null)
			{
				// 判完成前用最新的地图重算一次计划:计划 30 帧才算一次,最后一块挖掉时手里还是旧计划,
				// 用完的脚手架还没排进拆除就收工了(11-07 刷怪场3 行 398 留下 51 块)
				if (_planFrame != _frames) { _planFrame = -1000; return; }
				// 收工前把够不着/压着身子跳过的放回去再做一遍(11-22:以前只在换级时放回,最底层跳过的收工时还留着)
				if (RetrySkipped(final: true) > 0) { _plan = null; _planFrame = -1000; return; }
				FinishDone(p);
				return;
			}
			// 同一行从"站脚排"变成"拆站脚排"也算换级(重算计划、记一条日志)
			if (lvl.Row != _k || LevelName(lvl) != _kName)
			{
				// 换级前用最新的地图重算一次计划(计划 30 帧才算一次):刚做完的站脚排这时才排进拆除。
				// 11-09 大战斗平台2:站脚排 744 做完,手里的旧计划里还没有"拆站脚排 744",先换到第 5 层 756,做完一整层再爬回去拆
				if (_planFrame != _frames) { _planFrame = -1000; return; }
				_k = lvl.Row; _kName = LevelName(lvl); _tries = 0; Note($"做{_kName}");
				RetrySkipped();
			}
			if (TryDrain(p, lvl)) return;
			int feet = lvl.Row - 1;
			var at = Where(p, plan);
			int cy = ActExecutor.OriginCy(p), px = Predicates.PillarCol(p);

			// 地面高低不平(比底层高一格的地上)也算站在这一层:够不够得着交给 Reach 判。只放宽 1 行,别把层和脚手架混了
			bool nearLayer = !lvl.Temp && !p.pulley && p.velocity.Y == 0f && System.Math.Abs(cy - feet) <= 1
				&& px >= _b.Left && px <= _b.Right;
			bool workHere = at.level == lvl.Row || (at.rope && cy == feet) || nearLayer;
			if (!workHere)
			{
				if (at.rope) { StartClimb(feet); return; }
				// 【被打断后先回刚才干活的那个点】(11-22 主播:"部分情况下被打断后,人物强制要走到中间绳子的问题(同样导致绕远)……直接回到上一个掉下来的点位")。
				// 让路时走位把人带下这一层、被怪撞下去,以前站在别的层上就走回中线抓绳再爬回来,哪怕刚才是在 100 列外干活。
				// 现在手上这一级有"上一次站着干活的点"就先寻路回那里(不挖不放,同"先飞");回不去才照旧(飞回最近一格 → 绳口 → 中线)
				if (!_lastWorkTried && _lastWork.row == lvl.Row)
				{
					if (Airborne(p) && _airWait++ < 120) return;
					_airWait = 0;
					_lastWorkTried = true;
					var (lx, lf, _) = _lastWork;
					if (Predicates.IsGround(lx, lvl.Row) && !Predicates.IsWall(lx, lf) && !Predicates.IsWall(lx, lf - 1) && !Predicates.IsWall(lx, lf - 2))
					{
						RecedingNav.Start(lx, lf, RecedingNav.Mode.Stand, noBuild: true);
						_sub = Sub.Nav; _subFrames = 0;
						Note($"被打断了,人在({px},{cy}):回刚才干活的点({lx},{lf}),不去中线");
						return;
					}
				}
				// 12-02 bug 1(克):还在去这一级的路上就被让路打断了 → 回让路那一刻的位置接着走,不从"去中线底部"重来(见 RememberYield)
				if (!_yieldSpotTried && _yieldSpot.row == lvl.Row)
				{
					if (Airborne(p) && _airWait++ < 120) return;
					_airWait = 0;
					_yieldSpotTried = true;
					var (sx, sf, _) = _yieldSpot;
					if (_yieldOnRope)
					{
						// 挂在中线绳上被打下来:去离那个高度最近的绳口(中线左右一列能站的地方),到了走过去抓绳接着爬
						if (RopeEntry(px, cy, GroundRow(_b), sf) is (int ex, int ey) && (System.Math.Abs(ex - px) > 1 || ey != cy))
						{
							RecedingNav.Start(ex, ey, RecedingNav.Mode.Stand, noBuild: true);
							_sub = Sub.Nav; _subFrames = 0;
							Note($"让路前挂在中线绳上(脚{sf}),人现在在({px},{cy}):去离那里最近的绳口({ex},{ey})抓绳接着爬,不回中线底部");
							return;
						}
					}
					else if ((System.Math.Abs(sx - px) > 1 || System.Math.Abs(sf - cy) > 1)
						&& Predicates.IsGround(sx, sf + 1) && !Predicates.IsWall(sx, sf) && !Predicates.IsWall(sx, sf - 1) && !Predicates.IsWall(sx, sf - 2))
					{
						RecedingNav.Start(sx, sf, RecedingNav.Mode.Stand, noBuild: true);
						_sub = Sub.Nav; _subFrames = 0;
						Note($"让路前在({sx},{sf})往{LevelName(lvl)}走,人现在在({px},{cy}):回那里接着走,不回中线底部");
						return;
					}
				}
				// 【离中线远就先飞回去】(11-20 BUGS 第 13 条:世花平台在站脚排 601 离中线 100 多列干活,让路时走位把人带下 610 那层,
				// "打完了"以后每次都从 5342 走回中线 5236 抓绳再爬上去,还没走到又让路,两分钟 dug 不涨)。
				// 离中线 FlyBackCols 列以上、手上那一级就在上下 FlyBackRows 行内:先按"被打下去"的第 0 步寻路飞回那一级(不挖不放),
				// 飞不回去(_backStep 已经是 1)再照旧走回中线
				if (at.level >= 0 && _backStep == 0 && System.Math.Abs(px - _b.X) >= FlyBackCols && System.Math.Abs(at.level - lvl.Row) <= FlyBackRows
					&& BackTo(p, lvl, px, cy)) return;
				// 站在别的级上:一路平地就走回中线抓绳
				if (at.level >= 0 && FlatPath(px, _b.X, cy)) { StartSettle(_b.X, grab: true); return; }
				// 站在中线绳旁边(绳口,比如让路后刚走回来):这一行和上一行中线都是绳、平路过得去,走过去抓绳顺绳爬,不绕去中线底部
				if (!p.pulley && p.velocity.Y == 0f && px != _b.X && System.Math.Abs(px - _b.X) <= 2 && IsRope(_b.X, cy) && IsRope(_b.X, cy - 1) && FlatPath(px, _b.X, cy))
				{ StartSettle(_b.X, grab: true); return; }
				// 站在中线底部的地上:对准了就按上抓绳,差几列先挪过去(绳就在手边,比飞稳)
				int g = GroundRow(_b);
				if (OnBaseRow(p, g) && System.Math.Abs(px - _b.X) <= 6 && FlatPath(px, _b.X, g - 1))
				{
					if (px == _b.X) { _sub = Sub.Grab; _subFrames = 0; }
					else StartSettle(_b.X, grab: true);
					return;
				}
				// 被打下去 / 让路掉下去了(11-09 主播:"先飞,不行抓绳")。以前一律寻路回中线底部再顺绳爬,
				// 从上往下建时一掉就是几十行,776 那层来回 9 趟。还在空中就先等落地(掉在绳旁边的 RopeCatch 会抓),最多 2 秒(挂在钩爪上之类)
				if (Airborne(p) && _airWait++ < 120) return;
				_airWait = 0;
				if (BackTo(p, lvl, px, cy)) return;
				Go(Ph.Approach);
				return;
			}
			_backStep = 0; _airWait = 0;
			// 站在这一级上干活:记下这个点(被打断后先回这里,见上面)
			if (!p.pulley && p.velocity.Y == 0f) { _lastWork = (px, cy, lvl.Row); _lastWorkTried = false; }

			// 两侧各自第一格要做的,先做离人近的那一侧(分半建只看自己那一侧)
			var r = DoSide(1) ? FirstPending(lvl, 1, up, down, plan) : null;
			var l = DoSide(-1) ? FirstPending(lvl, -1, up, down, plan) : null;
			(int x, int y)? t = r == null ? l : l == null ? r
				: System.Math.Abs(r.Value.x - px) <= System.Math.Abs(l.Value.x - px) ? r : l;
			if (t == null) return;   // 这一级做完了,下一帧换
			var c = t.Value;
			// NPC 的房子那几格(层平台、火把、站脚排穿过房子)不铺不插,记跳过(见 RefreshNpcHouses)
			if (NpcHouse(c.x, c.y)) { Skip(c, "NPC 的房子,不铺不挖"); return; }
			if (Main.tile[c.x, c.y].HasTile && KeptFurniture(c.x, c.y, out string keptAt)) { Skip(c, $"{keptAt},保留,这格不铺不挖"); return; }
			bool seal = IsSealCell(lvl, c);
			bool place = (c.y == lvl.Row && !seal || seal) && !Main.tile[c.x, c.y].HasTile;
			bool torch = !Main.tile[c.x, c.y].HasTile && (Gem(_b) ? IsTorchSpot(_b, c.x, c.y) : !lvl.Temp && c.y == lvl.Row - 1 && IsTorchCol(_b, c.x));
			// 拆旧平台拆到中线边上两格:先抓绳挂着拆,别把脚下那块拆了掉下去
			if (lvl.Teardown && System.Math.Abs(c.x - _b.X) <= 2 && !p.pulley)
			{
				if (px == _b.X) { _sub = Sub.Grab; _subFrames = 0; }
				else StartSettle(_b.X, grab: true);
				return;
			}
			// 拆旧平台时要拆的那块在人身子底下或紧挨着:先往中线那边退 3 格再拆。
			// 11-07 够得着就直接挖,把自己脚下那块拆了,每拆五六块掉下去一次,回中线底部重新爬
			if (lvl.Teardown && !p.pulley)
			{
				var (bl, br) = Predicates.BodyCols(p);
				if (c.x >= bl - 1 && c.x <= br + 1)
				{
					int sd = c.x > _b.X ? 1 : -1;
					int back = c.x - sd * 3;
					if (sd > 0 ? back <= _b.X : back >= _b.X) { StartSettle(_b.X, grab: true); return; }
					StartSettle(back, grab: false);
					return;
				}
			}
			// 【要补的格压着人的身子】(11-22 实测:实心地板 4338、4339 两列原来是坑,人走到那里掉进坑里,往自己身子占着的格里放方块
			// 原版拒绝 player_in_the_way,4 次跳过;地板断在 4337,右边整排报够不着跳过 20 格)。先往中线那边退两列(爬一格台阶)再补
			if ((place || torch) && !p.pulley && BodyOn(p, c))
			{
				int sd = c.x > _b.X ? 1 : -1, back = c.x - sd * 2;
				if (sd > 0 ? back <= _b.X : back >= _b.X) back = c.x + sd * 2;
				if (back != px) { Note($"要补的({c.x},{c.y})压着人身子,先退到 {back} 列再补"); StartSettle(back, grab: false); return; }
			}
			bool closer = _closer == c;
			// 顶行火把贴的那块石头:空着就放石块
			bool anchor = IsTorchAnchor(_b, c.x, c.y) && !Main.tile[c.x, c.y].HasTile;
			if (anchor) place = true;
			// 宝石农场的地面那一层放石头,脚手架照旧放平台
			bool stone = place && (Gem(_b) && (!lvl.Temp || anchor) || seal || !lvl.Temp && Dd2Floor(_b, c.y));
			if (!closer && (torch ? InReachTorch(p, c) : InReach(p, c, place, stone)))
			{
				if (torch) PlaceTorch(p, c); else if (place) Place(p, c, stone); else Clear(p, c);
				return;
			}
			_closer = (-1, -1);
			int side = c.x > _b.X ? 1 : -1;
			if (p.pulley)
			{
				// 这一级贴着绳的那格已经没地可踩(站脚排拆到只剩外头几格):跳下去只会掉到下面那层,再爬回来再跳。
				// 11-10 测试存档大战斗平台1 拆站脚排 815:右边 95 列外挂着一根藤被当成要拆的,人挂在绳上够不着就跳,
				// 掉到 826 层、走回中线、爬上来、再跳,每 200 帧一圈转到看门狗(主播:"寻路出了 bug 导致循环")
				if (!Predicates.IsGround(_b.X + side, lvl.Row))
				{
					Skip(c, $"挂在绳上够不着,{LevelName(lvl)}那边没有落脚的地方");
					return;
				}
				// 挂在绳上:轻跳一下落到这一级上,下一步再走过去
				_stepDir = side; _sub = Sub.StepOff; _subFrames = 0;
				return;
			}
			// 够不着:沿这一级往那边走到离它 3 列的地方,但不超过已经能站的最远那列
			int edge = WalkEdge(lvl.Row, side);
			int tx = c.x - side * 3;
			if (side > 0 ? tx > edge : tx < edge) tx = edge;
			if (side > 0 ? tx <= _b.X : tx >= _b.X) tx = _b.X + side;
			if (tx == px)
			{
				Skip(c, $"从{LevelName(lvl)}够不着(人在{px},{cy})");
				return;
			}
			StartSettle(tx, grab: false);
		}

		// 从中线往 side 那边沿这一级能连着站到哪一列:脚下是平台/地,身子三行没实心块(中线那格是绳,跨过去)
		// ── 先排水再建底层(主播 11-10 定)──
		// 11-09 直播大战斗平台1:上面挖开后水全沉到最底层(887~905 行整片),人泡在水里施工,鱼打断 446 次,火把插不上。
		// 轮到做最底层、那里水多时:在场地正下方找一个接得住这些水的干空洞(不碰岩浆),从底层已经清开的一列往下打一口井通过去,
		// 等水流走再接着建;井口那一格由封底补上。下面没有合适的空洞、井没打通就照常建(记一条日志)。
		const int DrainMinWater = 80, DrainMaxDepth = 80, DrainWaitMax = 60 * 240, DrainStallMax = 60 * 25, DrainRecheck = 600, DrainTryCols = 12;
		static int _drainNavs, _drain, _drainX, _drainY, _drainWater, _drainFrames, _drainStall, _drainNext;

		// 矩形里有水的格数(一滴也算一格,岩浆蜂蜜不算)
		static int WaterIn(int x0, int x1, int y0, int y1)
		{
			int wet = 0;
			for (int col = x0; col <= x1; col++)
				for (int row = y0; row <= y1; row++)
					if (TileAsk.Liquid(col, row, LiquidID.Water)) wet++;
			return wet;
		}

		static bool DryOpen(int x, int y) => Predicates.InBounds(x, y) && !Predicates.IsWall(x, y) && Main.tile[x, y].LiquidAmount == 0;

		// 从 (x,y) 沿干的空格泛洪,数到 need 格就够了
		static bool CavityHolds(int x, int y, int need)
		{
			var seen = new HashSet<(int, int)> { (x, y) };
			var q = new Queue<(int, int)>();
			q.Enqueue((x, y));
			while (q.Count > 0 && seen.Count < need)
			{
				var (cx, cy) = q.Dequeue();
				foreach (var n in new[] { (cx + 1, cy), (cx - 1, cy), (cx, cy + 1), (cx, cy - 1) })
					if (n.Item2 > _b.Bottom + 1 && DryOpen(n.Item1, n.Item2) && seen.Add(n)) q.Enqueue(n);
			}
			return seen.Count >= need;
		}

		// 井打在哪一列、通到哪一行(空洞顶上那格实心)。列:底层那格已经清开、上面有水、不挨着中线;
		// 往下 DrainMaxDepth 行内碰到两列宽、四行高的干空洞;中间不能有液体(岩浆、别的水层)
		static bool FindDrain(int water, out int wx, out int wy, out string why)
		{
			wx = wy = 0;
			var cands = new List<(int depth, int x, int top)>();
			for (int x = _b.Left + 2; x <= _b.Right - 3; x++)
			{
				if (System.Math.Abs(x - _b.X) <= 3 || Predicates.IsWall(x, _b.Bottom) || Predicates.IsWall(x + 1, _b.Bottom)) continue;
				if (Main.tile[x, _b.Bottom - 1].LiquidAmount == 0) continue;
				for (int y = _b.Bottom + 2; y <= _b.Bottom + DrainMaxDepth; y++)
				{
					if (!Predicates.InBounds(x, y + 4)) break;
					if (Main.tile[x, y].LiquidAmount > 0 || Main.tile[x + 1, y].LiquidAmount > 0) break;
					bool open = true;
					for (int r = 0; r < 4 && open; r++) open = DryOpen(x, y + r) && DryOpen(x + 1, y + r);
					if (!open) continue;
					cands.Add((y - _b.Bottom, x, y));
					break;
				}
			}
			if (cands.Count == 0) { why = $"正下方 {DrainMaxDepth} 行内没有干的空洞(或者底层还没有清开的列)"; return false; }
			foreach (var c in cands.OrderBy(c => c.depth).Take(DrainTryCols))
				if (CavityHolds(c.x, c.top, water))
				{
					wx = c.x; wy = c.top - 1; why = "";
					return true;
				}
			why = "下面的空洞装不下这些水";
			return false;
		}

		static bool ShaftOpen(int x, int top, int bottom)
		{
			foreach (int col in new[] { x, x + 1, x - 1 })
			{
				bool open = true;
				for (int y = top; y <= bottom && open; y++) open = !Predicates.IsWall(col, y);
				if (open) return true;
			}
			return false;
		}

		// 返回 true = 这一帧归排水(在走、在挖、在等)
		static bool TryDrain(Player p, Level lvl)
		{
			if (_drain == 3 || lvl.Row != _b.Bottom || lvl.Temp || Gem(_b) || _b.Bottom <= Main.worldSurface) return false;
			if (_drain == 0)
			{
				if (_frames < _drainNext) return false;
				_drainNext = _frames + DrainRecheck;
				int water = WaterIn(_b.Left, _b.Right, _b.Bottom - 20, _b.Bottom);
				if (water < DrainMinWater) return false;   // 现在不多,过一会儿再看(上面的水可能还在往下流)
				if (!FindDrain(water, out _drainX, out _drainY, out string why))
				{
					// 底层一列都没清开时先建着,清开了再找;别的原因就不排了
					if (why.Contains("没有清开")) return false;
					Note($"最底层泡着 {water} 格水,{why},照常建");
					_drain = 3;
					return false;
				}
				Note($"最底层泡着 {water} 格水:先排水,从 ({_drainX},{_b.Bottom + 1}) 往下打井到 ({_drainX},{_drainY}),下面有空洞接水");
				RecedingNav.Start(_drainX, _b.Bottom - 1, RecedingNav.Mode.Stand, ignoreWater: true, noBuild: true);
				_sub = Sub.Nav; _subFrames = 0; _drain = 1;
				return true;
			}
			if (_drain == 1) { _drain = 4; _drainNavs = 0; }
			if (_drain == 4)
			{
				// 自己一格格往下挖(两列宽),不交给寻路:11-10 头一版发的是"挖开井底那一格",寻路从中线下面绕着挖过去,
				// 把中线脚下的地挖穿了,绳底悬空,放绳那步转到看门狗
				(int x, int y)? c = null;
				for (int y = _b.Bottom + 1; y <= _drainY && c == null; y++)
					foreach (int col in new[] { _drainX, _drainX + 1 })
						if (Predicates.IsWall(col, y) && !_skip.ContainsKey((col, y))) { c = (col, y); break; }
				if (c == null)
				{
					if (!ShaftOpen(_drainX, _b.Bottom + 1, _drainY)) { Note("排水井有挖不动的格,没打通,照常建"); _drain = 3; return false; }
					_drain = 2; _drainFrames = 0; _drainStall = 0;
					_drainWater = WaterIn(_b.Left, _b.Right, _b.Bottom - 20, _b.Bottom);
					Note($"排水井打通了,等水流走(现在 {_drainWater} 格)");
					return true;
				}
				if (InReach(p, c.Value, place: false))
				{
					if (!Clear(p, c.Value) && !_skip.ContainsKey(c.Value)) { Note("排水井挖不下去,照常建"); _drain = 3; return false; }
					return true;
				}
				// 够不着:下到井里已经挖开的最深处接着挖(只走现成的路,不挖不放)
				if (_drainNavs++ >= 10) { Note($"排水井挖到一半下不去({RecedingNav.LastStop ?? "-"}),照常建"); _drain = 3; return false; }
				int deep = _b.Bottom - 1;
				for (int y = _b.Bottom + 1; y < c.Value.y && !Predicates.IsWall(_drainX, y) && !Predicates.IsWall(_drainX + 1, y); y++) deep = y;
				RecedingNav.Start(_drainX, deep, RecedingNav.Mode.Stand, ignoreWater: true, noBuild: true);
				_sub = Sub.Nav; _subFrames = 0;
				return true;
			}
			// 等水退:每秒数一次。少到一半阈值、25 秒不再少、或者等满 4 分钟就接着建
			_idle = 0;   // 等水不算"一格没做成"
			_drainFrames++;
			if (_drainFrames % 60 != 0) return true;
			int now = WaterIn(_b.Left, _b.Right, _b.Bottom - 20, _b.Bottom);
			if (now < _drainWater) { _drainWater = now; _drainStall = 0; } else _drainStall += 60;
			if (now < DrainMinWater / 2 || _drainStall >= DrainStallMax || _drainFrames >= DrainWaitMax)
			{
				Note($"排水结束,最底层还剩 {now} 格水,用了 {_drainFrames / 60} 秒,接着建");
				_drain = 3;
				return false;
			}
			return true;
		}

		// 藤:不为它起站脚排,拆站脚排时也不当成要拆的格(场地顶上是天然草时藤一直往里长)
		static bool IsVineAt(int x, int y) => Main.tile[x, y].HasTile && TileID.Sets.IsVine[Main.tile[x, y].TileType];

		static int WalkEdge(int row, int side)
		{
			int last = _b.X;
			for (int x = _b.X + side; x >= _b.Left && x <= _b.Right; x += side)
			{
				if (!Predicates.IsGround(x, row) || Predicates.IsWall(x, row - 1) || Predicates.IsWall(x, row - 2) || Predicates.IsWall(x, row - 3)) break;
				last = x;
			}
			return last;
		}

		// ── 被打下去以后回去(11-09 主播:"先飞,不行抓绳")──

		// 人在空中:速度不为 0,或者速度是 0 但脚下那一行身子底下没有能站的(被传送/刚被打飞那一帧速度还是 0;11-09 实测传到绳旁半空,头一帧当成落地去寻路了)
		static bool Airborne(Player p)
		{
			if (p.pulley) return false;
			if (p.velocity.Y != 0f) return true;
			var (bl, br) = Predicates.BodyCols(p);
			int sr = StandRow(p);
			for (int x = bl; x <= br; x++) if (Predicates.IsGround(x, sr)) return false;
			return true;
		}

		// 落地了、不在任何一级上(或者那一级走不回中线):
		//   第 0 步 先飞:寻路去手上那一级、从中线连着走得通的那段里离人最近的一格,只走现成的路(noBuild:不挖不放,场地里不留方块),到了接着干;
		//   第 1 步 飞不回去 → 去最近的"绳口":中线左右那列上已经站得住的一级,按"人走过去的格数 + 从那里顺绳到手上那一级的行数"挑最省的,
		//           比中线底部还远就跳过;到了走回中线抓绳(上面"站在别的级上"那条);
		//   第 2 步 → 回中线底部(Approach,照旧能挖能搭)。
		// 返回 true = 发了寻路
		static bool BackTo(Player p, Level lvl, int px, int cy)
		{
			int feet = lvl.Row - 1;
			if (_backStep == 0)
			{
				_backStep = 1;
				int lo = WalkEdge(lvl.Row, -1), hi = WalkEdge(lvl.Row, 1);
				int best = int.MinValue;
				for (int x = lo; x <= hi; x++)
					if (x != _b.X && Predicates.IsGround(x, lvl.Row) && (best == int.MinValue || System.Math.Abs(x - px) < System.Math.Abs(best - px))) best = x;
				if (best != int.MinValue)
				{
					RecedingNav.Start(best, feet, RecedingNav.Mode.Stand, noBuild: true);
					_sub = Sub.Nav; _subFrames = 0;
					Note($"被打下去了,人在({px},{cy}):先飞回{LevelName(lvl)}的({best},{feet})");
					return true;
				}
			}
			if (_backStep == 1)
			{
				_backStep = 2;
				int g = GroundRow(_b);
				if (g < 0) return false;
				int Cost(int ex, int ef) => System.Math.Abs(px - ex) + System.Math.Abs(cy - ef) + System.Math.Abs(ef - feet);
				int bestCost = Cost(_b.X, g - 1);   // 中线底部
				(int x, int y)? entry = null;
				foreach (int row in Plan(p).Select(l => l.Row).Distinct())
					foreach (int ex in new[] { _b.X - 1, _b.X + 1 })
					{
						if (!Predicates.IsGround(ex, row) || Predicates.IsWall(ex, row - 1) || Predicates.IsWall(ex, row - 2) || Predicates.IsWall(ex, row - 3)) continue;
						int c = Cost(ex, row - 1);
						if (c < bestCost) { bestCost = c; entry = (ex, row - 1); }
					}
				if (entry is (int ex2, int ey2))
				{
					RecedingNav.Start(ex2, ey2, RecedingNav.Mode.Stand, noBuild: true);
					_sub = Sub.Nav; _subFrames = 0;
					Note($"飞不回去({RecedingNav.LastStop ?? "-"}),去最近的绳口({ex2},{ey2})");
					return true;
				}
			}
			return false;
		}

		// 脚踩的那一格:脚底往下 1px 落在哪一行。整块地、平台上 = 那块所在的行;半砖(表面在格子中间)也还是那一格。
		// ActExecutor.OriginCy 在半砖上读低一行(= 地面行本身),拿它和"地面行上一格"比会判成没站到
		static int StandRow(Player p) => (int)((p.position.Y + p.height + 1f) / 16f);
		static bool OnBaseRow(Player p, int g) => g >= 0 && p.velocity.Y == 0f && !p.pulley && StandRow(p) == g;
		// 站在中线底部:中线那一列、脚踩地面行
		static bool AtBase(Player p) => OnBaseRow(p, GroundRow(_b)) && Predicates.PillarCol(p) == _b.X;

		// 从人那列到中线之间,身子 3 行里第一块挡路的实心块(先挖靠人的、从上往下);没有或已跳过 = null。脚下缺地不管(那要搭,交给寻路)
		static (int, int)? WayBlock(int fromX, int toX, int feetRow)
		{
			int step = toX >= fromX ? 1 : -1;
			for (int x = fromX + step; ; x += step)
			{
				for (int y = feetRow - 2; y <= feetRow; y++)
					if (Predicates.IsWall(x, y) && !_skip.ContainsKey((x, y))) return (x, y);
				if (x == toX) break;
			}
			return null;
		}

		// 同一行横着走过去走得通:身子三行都没实心块、脚下都踩得住(绳那一格是 1 格的缝,人跨得过)
		static bool FlatPath(int fromX, int toX, int feetRow)
		{
			int lo = System.Math.Min(fromX, toX), hi = System.Math.Max(fromX, toX);
			for (int x = lo; x <= hi; x++)
			{
				for (int y = feetRow - 2; y <= feetRow; y++)
					if (Predicates.IsWall(x, y)) return false;
				if (!Predicates.IsGround(x, feetRow + 1) && !IsRope(x, feetRow + 1)) return false;
			}
			return true;
		}

		// 人在哪:挂在中线的绳上,或者站在某一级(层平台/脚手架)上(-1 = 都不是)
		static (bool rope, int level) Where(Player p, List<Level> plan = null)
		{
			bool rope = p.pulley && Predicates.PillarCol(p) == _b.X;
			if (rope || p.velocity.Y != 0f) return (rope, -1);
			int px = Predicates.PillarCol(p), cy = ActExecutor.OriginCy(p);
			if (px < _b.Left - 1 || px > _b.Right + 1) return (false, -1);
			int row = cy + 1;
			if (IsLayerRow(_b, row)) return (false, row);
			if (plan != null && plan.Any(l => l.Row == row)) return (false, row);
			return (false, -1);
		}

		// ── 动作 ──

		static void StartSettle(int col, bool grab)
		{
			var p = Main.LocalPlayer;
			_settleFromX = Predicates.PillarCol(p); _settleTo = col;
			_grabAfter = grab;
			SettleAt.Start(col, out _);
			_sub = Sub.Settle; _subFrames = 0;
		}

		static void StartClimb(int feet)
		{
			var p = Main.LocalPlayer;
			_climbTo = feet; _climbLast = ActExecutor.OriginCy(p); _climbStall = 0;
			_sub = Sub.Climb; _subFrames = 0;
		}

		// 挂在绳上爬到脚在 _climbTo 行。到了松手(人挂着不动)
		static bool ClimbTick(Player p)
		{
			int cy = ActExecutor.OriginCy(p);
			if (cy == _climbTo && (p.pulley || p.velocity.Y == 0f)) { _sub = Sub.None; return false; }
			if (!p.pulley && p.velocity.Y == 0f && Where(p).level < 0)
			{
				// 脱手落地了,不在任何一层上
				_sub = Sub.None;
				return false;
			}
			if (cy != _climbLast) { _climbLast = cy; _climbStall = 0; }
			else if (++_climbStall > ClimbStall)
			{
				_sub = Sub.None;
				if (_tries++ > MaxTries) Fail($"顺绳爬不动:停在({ActExecutor.OriginCx(p)},{cy}),要到脚踩{_climbTo + 1}行");
				return false;
			}
			if (cy > _climbTo) p.controlUp = true;
			else p.controlDown = true;
			return true;
		}

		const int HopTriesMax = 3, MateWaitMax = 60 * 20;
		static int _hopTries, _mateWait;
		static (int x, int y) _hopCell;

		// 别的玩家的身子压着这一格(原版同样拒绝往里放:player_in_the_way)
		static Player OtherBodyOn((int x, int y) c)
		{
			var r = new Microsoft.Xna.Framework.Rectangle(c.x * 16, c.y * 16, 16, 16);
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var m = Main.player[i];
				if (m == null || !m.active || m.dead || i == Main.myPlayer) continue;
				if (m.getRect().Intersects(r)) return m;
			}
			return null;
		}

		// 人的身子(碰撞箱)压着这一格:往这格里放东西原版拒绝 player_in_the_way
		static bool BodyOn(Player p, (int x, int y) c)
		{
			int bl = (int)(p.position.X / 16f), br = (int)((p.position.X + p.width - 1f) / 16f);
			int bt = (int)(p.position.Y / 16f), bb = (int)((p.position.Y + p.height - 1f) / 16f);
			return c.x >= bl && c.x <= br && c.y >= bt && c.y <= bb;
		}

		static bool InReach(Player p, (int x, int y) c, bool place, bool stone = false)
		{
			if (place)
			{
				int s = PlaceAction.FindSlotById(stone ? (Gem(_b) ? BestStone(out _) : FloorBlock(c)) : BestPlatform(out _));
				return Reach.CanPlaceWith(p, c.x, c.y, s >= 0 ? p.inventory[s] : null);
			}
			var t = Main.tile[c.x, c.y];
			var tool = t.HasTile && IsTreeCell(c.x, c.y) ? BestTool(p, it => it.axe)
				: t.HasTile && t.TileType == TileID.DemonAltar ? BestTool(p, it => it.hammer) : BestTool(p, it => it.pick);
			return Reach.CanMineWith(p, c.x, c.y, tool.slot >= 0 ? p.inventory[tool.slot] : null);
		}

		// 清掉这一格里的东西。发起了动作返回 true;这格没法清(记进跳过)返回 false
		static bool Clear(Player p, (int x, int y) c)
		{
			var t = Main.tile[c.x, c.y];
			if (!t.HasTile) return false;
			// 一挖就召唤 boss 的格不碰(11-09 主播:大战斗平台是给世纪之花准备的,要建在地下丛林):
			// 世纪之花球茎 238 → 世纪之花;幼虫 231 → 蜂王;暗影珠/猩红之心 31 → 世界吞噬者/克苏鲁之脑。原版镐子都敲得碎
			if (SummonTile(t.TileType, out string boss)) { Skip(c, $"挖了会召唤{boss}(tile {t.TileType}),留着"); return false; }
			// 托着它们的那一格也不挖(11-09 核对原版 IL):球茎要正下方两格是实心丛林草(WorldGen.CheckJunglePlant),
			// 幼虫要正下方三格实心(Check3x3);挖掉一格它就碎,最近的玩家在 50 格内就召唤。暗影珠是悬空的,不用托
			if (c.y > 0 && Main.tile[c.x, c.y - 1] is var above && above.HasTile && above.TileType != TileID.ShadowOrbs
				&& SummonTile(above.TileType, out string held))
			{ Skip(c, $"托着上面的{(above.TileType == TileID.PlanteraBulb ? "球茎" : "幼虫")},挖了会召唤{held},留着"); return false; }
			if (Blueprints.ProtectsOther(c.x, c.y, _b)) { Skip(c, "别的蓝图保护着"); return false; }
			// 12-01 鱼 bug 2:床/家附近的箱子桌椅门、托着它们的格不挖(见 KeptFurniture)
			if (KeptFurniture(c.x, c.y, out string keptWhat)) { Skip(c, $"{keptWhat},保留不挖{(keptWhat.Contains("床") ? "(重生点要用)" : "")}"); return false; }
			if (NpcHouse(c.x, c.y)) { Skip(c, "NPC 的房子(墙/门/平台/家具),不拆"); return false; }
			// 12-02 bug 1/8:1.4.5 不可破坏方块墙后面的格挖不掉、炸不掉,别硬挖
			if (UnbreakableWall.At(c.x, c.y)) { Skip(c, WallWhy); return false; }
			if (TooMany(c)) { Skip(c, $"试了{MaxTries}次 {LastWhy(c)}"); return false; }
			// 联机的箱子(11-15 蜂后场地:丛林里天然箱子,客户端没开过看不到里面有东西,Empty 判成空去挖,服务器不让,
			// "tool_weak" 卡 60 秒整座场地失败)。交给 TreasureGrab:开箱全拿、把空箱子挖了捡回来;同一只只交一次,还挖不掉就跳过
			if (Main.netMode == NetmodeID.MultiplayerClient && MpChestCell(c.x, c.y) is { } mc)
				return StartChestGrab(c, mc);
			if (Main.netMode == NetmodeID.MultiplayerClient && MpChestCell(c.x, c.y - 1) is { } mca)
				return StartChestGrab(c, mca);
			// 箱子:这一格是装着东西的箱子,先倒空(见 EmptyChest),下面接着用镐挖它
			if (ContainerAt(c.x, c.y) is int ci && ci >= 0 && !Empty(ci))
			{
				if (!CanEmpty(ci, out string no)) { Skip(c, no); return false; }
				EmptyChest(p, ci);
			}
			// 正上方压着箱子(托箱子的那块,原版箱子还在就挖不掉):倒空了先把箱子挖了(同上面压着树)
			if (ContainerAt(c.x, c.y - 1) is int ca && ca >= 0)
			{
				if (!Empty(ca)) { if (!CanEmpty(ca, out string no)) { Skip(c, "托着" + no); return false; } EmptyChest(p, ca); }
				var pk = BestTool(p, it => it.pick);
				if (pk.slot < 0) { Skip(c, "上面压着箱子,没镐"); return false; }
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = c.x, TargetWy = c.y - 1, Slot = PlaceAction.HomeSlot(pk.slot), Strict = true });
				Begin(c, Sub.Use, place: false);
				return true;
			}
			if (IsTreeCell(c.x, c.y))
			{
				var axe = BestTool(p, it => it.axe);
				if (axe.slot < 0) { Skip(c, "树,没斧子"); return false; }
				// 不精确:斧子会吸到这棵树的根部,砍根部整棵倒。
				// 树根够不着就精确砍这一格(11-08 神圣战斗平台2:左边地面比最底层低好几格,树从下面地上长上来,层平台那行穿过树干。
				// 吸到根部报 out_of_reach → 走近 → 人已经在跟前 → 判够不着跳过,这格过不去,左边整片跟着跳过,行322、行312 都这样)。
				// 砍断一节树干,上面那截没了支撑自己断,场地下面的树桩留着不碍事
				int rx = c.x, ry = c.y;
				bool strict = ItemUseCoordinator.TrySnapTree(ref rx, ref ry) && !Reach.CanMineWith(p, rx, ry, p.inventory[axe.slot]);
				// 【树根够不着就砍够得着的最下面一节】(11-22 主播:"砍树从上往下砍,导致效率低下")。以前精确砍的是计划排到的这一格,
				// 每列从上往下排,排到的总是树顶那节:砍一节掉一节,一棵树砍十几次。现在顺着树干那一列从根往上找第一节够得着的,砍断它上面整截一起倒
				int tx = c.x, ty = c.y;
				if (strict)
					for (int yy = ry; yy >= c.y; yy--)
						if (IsTreeCell(rx, yy) && Reach.CanMineWith(p, rx, yy, p.inventory[axe.slot])) { tx = rx; ty = yy; break; }
				if (strict && (tx != c.x || ty != c.y) && !_treeNoted) { _treeNoted = true; Note($"树根({rx},{ry})够不着,砍够得着的最下面一节({tx},{ty}),上面整截一起倒"); }
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = tx, TargetWy = ty, Slot = PlaceAction.HomeSlot(axe.slot), Strict = strict });
				Begin(c, Sub.Use, place: false, chop: true);
				return true;
			}
			// 上面压着树(树根那格):原版不让挖(CanKillTile=false),先把树砍了(11-07 (3604,323) 三格被当成挖不动跳过)
			if (IsTreeCell(c.x, c.y - 1))
			{
				var axe = BestTool(p, it => it.axe);
				if (axe.slot < 0) { Skip(c, "上面压着树,没斧子"); return false; }
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = c.x, TargetWy = c.y - 1, Slot = PlaceAction.HomeSlot(axe.slot), Strict = false });
				Begin(c, Sub.Use, place: false, chop: true);
				return true;
			}
			// 恶魔祭坛/猩红祭坛(同一个 TileID)要锤子砸,镐敲不动(11-09 主播:"角色试图用稿子挖掉恶魔祭坛而不是神锤";
			// 大战斗平台2 (1985~1987,787~788) 一座,拿镐敲到看门狗报 failed、重开又敲)。原版:锤力 80 以上(神锤)、困难模式才砸得掉,
			// 困难模式之前砸只扣血(同 Harvest.StartAltar)。砸掉一座世界里会长出新的困难模式矿、可能刷出幽魂
			if (t.TileType == TileID.DemonAltar)
			{
				var hammer = BestTool(p, it => it.hammer);
				if (hammer.slot < 0 || hammer.power < AltarHammer) { Skip(c, $"祭坛要锤力 {AltarHammer} 的锤子(神锤),身上{(hammer.slot < 0 ? "没有锤子" : $"最好的锤力 {hammer.power}")}"); return false; }
				if (!Main.hardMode) { Skip(c, "祭坛:困难模式之前砸不掉,只会扣血"); return false; }
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = c.x, TargetWy = c.y, Slot = PlaceAction.HomeSlot(hammer.slot), Strict = true });
				Begin(c, Sub.Use, place: false);
				if (!_altarNoted) { _altarNoted = true; Note($"({c.x},{c.y}) 是祭坛,换 {p.inventory[hammer.slot].Name} 砸"); }
				return true;
			}
			var pick = BestTool(p, it => it.pick);
			if (pick.slot < 0) { Skip(c, "没镐"); return false; }
			// 蜂巢:DigTable 给寻路定的禁挖,建场地照挖(11-09 主播:"把禁止挖蜂巢给关了");原版能不能挖照样问 CanKillTile
			bool hive = t.TileType == TileID.Hive && WorldGen.CanKillTile(c.x, c.y);
			if (!hive && !DigTable.BreakableBy(c.x, c.y, pick.power))
			{
				// 12-02 bug 1/8:分清原因。"挖不动(tile"开头的只给镐力不够(运行中按它判 out_of_tool),不可破坏墙后面另记,
				// 镐力够、原版此刻不让挖(CanKillTile 假)的写明,别算成镐力问题
				Skip(c, DigTable.IsForbidden(t.TileType) ? $"禁挖(tile {t.TileType})"
					: UnbreakableWall.At(c.x, c.y) ? WallWhy
					: DigTable.PickTooWeak(c.x, c.y, pick.power) ? $"挖不动(tile {t.TileType},镐力{pick.power},需{NeedPick(c.x, c.y)})"
					: $"原版现在不让挖(tile {t.TileType},镐力{pick.power}够)");
				return false;
			}
			// 挖开会放出岩浆:先浇水
			if (LavaNear(c, out var lava))
			{
				int ws = WaterSlot(p);
				_pourTries.TryGetValue(lava, out int poured);
				if (ws < 0 || poured >= MaxPours) { Skip(c, ws < 0 ? $"旁边({lava.x},{lava.y})有岩浆,没水桶" : $"旁边({lava.x},{lava.y})的岩浆浇了{poured}桶还在"); return false; }
				_pourTries[lava] = poured + 1; _pours++;
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = lava.x, TargetWy = lava.y, Slot = PlaceAction.HomeSlot(ws), DurationTicks = 8 });
				_cur = lava; _sub = Sub.Pour; _subFrames = 0;
				Note($"挖({c.x},{c.y})前先往岩浆({lava.x},{lava.y})浇水");
				return true;
			}
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = c.x, TargetWy = c.y, Slot = PlaceAction.HomeSlot(pick.slot), Strict = true });
			Begin(c, Sub.Use, place: false);
			return true;
		}

		// ── 场地里挂旗(11-09 主播:"自动放旗帜...无法放脚底平台,我希望让他能自动周围6x6范围内找到地方把旗帜放了")──
		// 以前 Blueprints.Protects 把整座场地都划成不挂,站在大战斗平台层上身边 12 格一格都挂不了。
		// 现在允许旗子顶格(top)吊在某一层平台正下方:不在中线绳和贴身两列、不在宝石农场(那里地面是石头、下面是外面)。
		// 吊在层平台下面那 3 行是两层之间的空当,不是下一层人走路的那几行,也不是绳梯要的那几列;建场地时也不当杂物挖
		static bool BannerUnderLayer(Blueprint b, int x, int top) =>
			!Gem(b) && x != b.X && System.Math.Abs(x - b.X) > 1 && x >= b.Left && x <= b.Right && IsLayerRow(b, top - 1) && top + 2 <= b.Bottom;

		// 这一格能不能当旗子的顶格:没有蓝图盖着,或者只有一座场地盖着、而且是那座场地某一层平台的正下方(三格都没有别的蓝图)
		public static bool BannerSpotOk(int x, int top)
		{
			if (!Blueprints.Protects(x, top) && !Blueprints.Protects(x, top + 2)) return true;
			var site = Sites().FirstOrDefault(b => b.Covers(x, top));
			if (site == null || !BannerUnderLayer(site, x, top)) return false;
			for (int y = top; y <= top + 2; y++) if (Blueprints.ProtectsOther(x, y, site)) return false;
			return true;
		}

		// ── 场地里的箱子(11-09 主播:"当前战斗平台遇到箱子后挖不动,走不了……我提议可以把箱子里的东西都丢了,然后只留一个饰品在身上,然后其他的都挖掉")──
		// 原版装着东西的箱子挖不掉(Chest.CanDestroyChest),托着箱子的方块也挖不掉(WorldGen.CanKillTile)。大战斗平台2 (1965~1966,791~792)
		// 一只箱子,托它的两块红木正好在 796 层人走路的头顶那行,1972 往右 62 格全够不着跳过,层平台缺 67 块。
		// 现在:箱子里价值最高的一件饰品放进背包(背包有空格才放),别的全丢在箱子旁边地上(扔的人 10 秒内捡不回来,同原版扔东西),
		// 箱子空了照常用镐挖。锁着的箱子(要钥匙)开不了,跳过;只在单机做
		static int ContainerAt(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return -1;
			var t = Main.tile[x, y];
			if (!t.HasTile || !Main.tileContainer[t.TileType]) return -1;
			int ci = Chest.FindChestByGuessing(x, y);
			return ci >= 0 && Main.chest[ci] != null ? ci : -1;
		}

		static bool Empty(int ci) => Main.chest[ci].item.All(i => i == null || i.IsAir);

		// 联机:这一格是箱子就返回它的左上角
		static (int x, int y)? MpChestCell(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return null;
			var t = Main.tile[x, y];
			if (!t.HasTile || !Main.tileContainer[t.TileType]) return null;
			var a = Terraria.ObjectData.TileObjectData.TopLeft(x, y);
			return a.X >= 0 ? (a.X, a.Y) : (x, y);
		}

		static readonly HashSet<(int x, int y)> _chestGrabbed = new();
		static bool StartChestGrab((int x, int y) c, (int x, int y) chest)
		{
			if (_chestGrabbed.Contains(chest)) { Skip(c, $"箱子({chest.x},{chest.y})开过一次还在(锁着/背包满/挖不掉),留着"); return false; }
			if (TreasureGrab.IsRunning) return true;
			_chestGrabbed.Add(chest);
			TreasureGrab.KeepChest = false;
			if (!TreasureGrab.Start(chest.x, chest.y, out string gw)) { Skip(c, $"箱子({chest.x},{chest.y})开不了:{gw}"); return false; }
			Note($"场地里有箱子({chest.x},{chest.y}),先开箱全拿再挖");
			_sub = Sub.Chest; _subFrames = 0;
			return true;
		}

		static bool CanEmpty(int ci, out string why)
		{
			var ch = Main.chest[ci];
			why = Chest.IsLocked(ch.x, ch.y) ? $"锁着的箱子({ch.x},{ch.y}),要钥匙,挖不掉"
				: Main.netMode != NetmodeID.SinglePlayer ? "联机时不倒箱子" : "";
			return why.Length == 0;
		}

		static void EmptyChest(Player p, int ci)
		{
			var ch = Main.chest[ci];
			var keep = ch.item.Where(i => i != null && !i.IsAir && i.accessory).OrderByDescending(i => i.value).ThenByDescending(i => i.rare).FirstOrDefault();
			string kept = "";
			if (keep != null)
			{
				int free = -1;
				for (int i = 0; i < 50 && i < p.inventory.Length; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) { free = i; break; }
				if (free >= 0) { kept = keep.Name; p.inventory[free] = keep.Clone(); keep.TurnToAir(); }
			}
			var src = new Terraria.DataStructures.EntitySource_TileBreak(ch.x, ch.y);
			var names = new List<string>();
			int n = 0;
			foreach (var it in ch.item)
			{
				if (it == null || it.IsAir) continue;
				int idx = Item.NewItem(src, ch.x * 16, ch.y * 16, 32, 32, it.type, it.stack, false, it.prefix);
				if (idx >= 0 && idx < Main.maxItems) { Main.item[idx].noGrabDelay = 100; Main.item[idx].ownIgnore = p.whoAmI; Main.item[idx].ownTime = 600; }
				n++;
				if (names.Count < 8) names.Add($"{it.Name}x{it.stack}");
				it.TurnToAir();
			}
			Note($"箱子({ch.x},{ch.y})倒空:{(kept.Length > 0 ? "留下 " + kept + "," : "")}丢了 {n} 样({string.Join("、", names)}{(n > names.Count ? "…" : "")})");
		}

		// 建场地永远不动的格:一挖就召唤 boss 的、托着球茎/幼虫的。Dirty 不算它们,Clear 遇到照样记跳过。
		// 蜂巢以前也在这里(DigTable 禁挖),11-09 主播:"把禁止挖蜂巢给关了"——建场地照挖(寻路照旧不挖)
		static bool Untouchable(int x, int y)
		{
			var t = Main.tile[x, y];
			if (!t.HasTile) return false;
			if (NpcHouse(x, y)) return true;
			if (DigTable.IsForbidden(t.TileType) && t.TileType != TileID.Hive || SummonTile(t.TileType, out _)) return true;
			if (KeptFurniture(x, y, out _)) return true;
			return y > 0 && Main.tile[x, y - 1] is var up && up.HasTile && up.TileType != TileID.ShadowOrbs && SummonTile(up.TileType, out _);
		}

		// ── 【床、箱子、家具不挖】(12-01 传奇第二天 鱼 bug 2:战斗平台2 clear:"full" 把 (790,464)、(850,438)、(921,458) 三张床
		// 当杂物挖了,三个人的重生点一晚上失效三次)。以前 Untouchable 只护 NPC 房间和一挖就召 boss 的格,床/箱子/桌椅门都算杂物。
		// 现在:
		//   ① 床(原版能设重生点的,TileID.Sets.CanBeSleptIn / IsValidSpawnPoint)一律不挖,任何玩家的重生床更不挖;
		//   ② 箱子/梳妆台(Main.tileContainer)、算房间家具的桌椅门(TileID.Sets.RoomNeeds):在"家附近"(任一玩家重生点、世界出生点、
		//      有家的 NPC 的家 KeepBaseCells 格以内)才不挖——野外木屋/地牢/丛林小屋里的天然箱子照旧开箱倒空再挖(11-09 主播要的);
		//      /arena_build {"keep_furniture":true} 全部不挖,false 照旧全挖(床还是不挖);
		//   ③ 托着它们的那一格(正下方)、门正上方那一格也不挖(挖了它们就碎)。
		// Dirty、预览计数、走过去清地形(GroundCands)、中线都走 Untouchable,跟着跳过;层平台/封底/围墙铺到这几格也记跳过
		const int KeepBaseCells = 50;
		public static bool? WantKeepFurniture;   // /arena_build 的 "keep_furniture",Start/预览读
		static bool? _keepFurn;                  // 这一趟施工(或这次预览)用的;null = 按"家附近"判

		static HashSet<int> _roomNeeds;
		static bool RoomFurniture(int type)
		{
			if (_roomNeeds == null)
			{
				var s = new HashSet<int>();
				foreach (var arr in new[] { TileID.Sets.RoomNeeds.CountsAsChair, TileID.Sets.RoomNeeds.CountsAsTable, TileID.Sets.RoomNeeds.CountsAsDoor })
					if (arr != null) foreach (int id in arr) s.Add(id);
				// 原版 CountsAsDoor 里有平台(19,NPC 房子的"门"可以是平台):平台是场地自己的层、旧平台要拆,不算家具
				s.RemoveWhere(id => id >= 0 && id < TileID.Sets.Platforms.Length && TileID.Sets.Platforms[id]);
				_roomNeeds = s;
			}
			return _roomNeeds.Contains(type);
		}

		public static bool IsBedTile(int type) =>
			type == TileID.Beds || type < TileID.Sets.CanBeSleptIn.Length && TileID.Sets.CanBeSleptIn[type]
			|| type < TileID.Sets.IsValidSpawnPoint.Length && TileID.Sets.IsValidSpawnPoint[type];

		// 这一格本身是要留的家具:返回种类("床"/"箱子"/"家具"),不是返回 null
		static string KeptKind(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return null;
			var t = Main.tile[x, y];
			if (!t.HasTile) return null;
			if (IsBedTile(t.TileType)) return "床";
			bool box = Main.tileContainer[t.TileType], furn = !box && RoomFurniture(t.TileType);
			if (!box && !furn) return null;
			if (_keepFurn == false || _keepFurn != true && !NearBase(x, y)) return null;
			return box ? "箱子" : "家具";
		}

		// 托着家具的格(正下方)、门上面那格也算
		static bool KeptFurniture(int x, int y, out string what)
		{
			what = KeptKind(x, y);
			if (what != null) return true;
			// 这格本身不是要留的家具(上面判过了),正上方是 → 这格托着它
			string up = KeptKind(x, y - 1);
			if (up != null) { what = "托着" + up; return true; }
			// 门上下都靠实心块挂着:门正上方那格也留
			if (Predicates.InBounds(x, y + 1) && Main.tile[x, y + 1].HasTile && Main.tile[x, y + 1].TileType is TileID.ClosedDoor or TileID.OpenDoor
				&& KeptKind(x, y + 1) != null) { what = "挂着门"; return true; }
			return false;
		}

		// 家附近:任一玩家重生点、世界出生点、有家的镇民的家,KeepBaseCells 格以内
		static bool NearBase(int x, int y)
		{
			bool Near(int ax, int ay) => ax > 0 && ay > 0 && System.Math.Abs(ax - x) <= KeepBaseCells && System.Math.Abs(ay - y) <= KeepBaseCells;
			if (Near(Main.spawnTileX, Main.spawnTileY)) return true;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl != null && pl.active && Near(pl.SpawnX, pl.SpawnY)) return true;
			}
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n != null && n.active && n.townNPC && !n.homeless && Near(n.homeTileX, n.homeTileY)) return true;
			}
			return false;
		}

		// 场地框里要留的床/箱子/家具(按件数,不按格),回包和日志用。spawnBeds = 谁的重生床在里面
		static (int beds, int boxes, int furn, List<string> spawnBeds, string note) KeptSummary(Blueprint b)
		{
			int beds = 0, boxes = 0, furn = 0;
			var seen = new HashSet<(int, int)>();
			var spawn = new List<string>();
			var where = new List<string>();
			for (int x = b.Left; x <= b.Right; x++)
				for (int y = b.Top; y <= b.Bottom; y++)
				{
					string k = KeptKind(x, y);
					if (k == null) continue;
					var tl = Terraria.ObjectData.TileObjectData.TopLeft(x, y);
					if (!seen.Add(tl.X >= 0 ? (tl.X, tl.Y) : (x, y))) continue;
					if (k == "床") beds++; else if (k == "箱子") boxes++; else furn++;
					if (where.Count < 8) where.Add($"{k}({x},{y})");
				}
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl == null || !pl.active || pl.SpawnX <= 0 || pl.SpawnY <= 0) continue;
				int bx = pl.SpawnX, by = pl.SpawnY - 1;
				if (bx >= b.Left && bx <= b.Right && by >= b.Top && by <= b.Bottom && Predicates.InBounds(bx, by) && Main.tile[bx, by].HasTile && IsBedTile(Main.tile[bx, by].TileType))
					spawn.Add($"{pl.name}({pl.SpawnX},{pl.SpawnY})");
			}
			string note = beds + boxes + furn == 0 ? ""
				: $"场地里有{(beds > 0 ? $" {beds} 张床" : "")}{(boxes > 0 ? $" {boxes} 只箱子" : "")}{(furn > 0 ? $" {furn} 件桌椅门" : "")}保留不挖(连托着的那格):{string.Join("、", where)}{(beds + boxes + furn > where.Count ? "…" : "")}"
				+ (spawn.Count > 0 ? $",其中是重生床的:{string.Join("、", spawn)}" : "")
				+ ";层平台在它们那几格断开" + (_keepFurn == true ? "" : ",家附近以外的箱子/桌椅照旧清(要全留加 \"keep_furniture\":true)");
			return (beds, boxes, furn, spawn, note);
		}
		static string _keptNote = "";

		// ── 【NPC 的房子不拆】(11-20 BUGS 第 27 条 + DSH:大战斗平台3 左半整片清空,把丛林晶塔边酒馆老板 Jerry 小屋的门挖了,
		// 他无家可归,晶塔差一个住户用不了)。选址只拒"NPC 的家那一格在场地里",房子本身可以压着场地边、门和墙在场地范围里。
		// 现在每 NpcHouseRefresh 帧按原版找房间的办法(从 NPC 的家那格往上一格起,四向扩到实心块/平台/门为止)把场地附近每个
		// 有家的镇民的房间圈出来:房间里面的格 + 贴着房间的一圈(墙、门、平台、屋顶)都不挖、不放、不铺。
		// 房间漏了(早被挖开、超过原版 750 格上限)就只护住家那格周围一小块(左右 3 格、往上 5 行)。
		// 那几格记进跳过(skips 里写"NPC 的房子"),层平台在房子那段断开
		static readonly HashSet<(int, int)> _npcHouse = new();
		static int _npcHouseFrame = -100000;
		static string _npcHouseNote = "";
		const int NpcHouseRefresh = 300, NpcHouseMargin = 40, RoomMaxCells = 750, RoomMaxSpan = 40;

		static bool NpcHouse(int x, int y) => _npcHouse.Count > 0 && _npcHouse.Contains((x, y));

		// 原版房间的边:实心块(含平台、关着的门)、开着的门、开着的高门/活板门
		static bool RoomEdge(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return true;
			var t = Main.tile[x, y];
			return t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || t.TileType == TileID.OpenDoor || t.TileType == TileID.TallGateOpen || t.TileType == TileID.TrapdoorOpen);
		}

		static void RefreshNpcHouses()
		{
			if (_b == null || _frames - _npcHouseFrame < NpcHouseRefresh) return;
			_npcHouseFrame = _frames;
			_npcHouse.Clear();
			var who = new List<string>();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || !n.townNPC || n.homeless) continue;
				int hx = n.homeTileX, hy = n.homeTileY;
				if (hx < _b.Left - NpcHouseMargin || hx > _b.Right + NpcHouseMargin || hy < _b.Top - NpcHouseMargin || hy > _b.Bottom + NpcHouseMargin) continue;
				int before = _npcHouse.Count;
				bool room = AddRoom(hx, hy - 1) || AddRoom(hx, hy - 2);
				if (!room)
					for (int x = hx - 3; x <= hx + 3; x++)
						for (int y = hy - 5; y <= hy; y++) _npcHouse.Add((x, y));
				who.Add($"{n.GivenOrTypeName}({hx},{hy}){(room ? "" : "房间漏了,只护家旁边")}");
			}
			string note = who.Count > 0 ? $"避开 NPC 的房子 {_npcHouse.Count} 格:{string.Join("、", who)}" : "";
			if (note != _npcHouseNote && note.Length > 0) Note(note);
			_npcHouseNote = note;
		}

		static readonly (int dx, int dy)[] Step4 = { (1, 0), (0, 1), (-1, 0), (0, -1) };

		// 从 (sx,sy) 把房间内部泛洪出来,连墙带一圈记进 _npcHouse。房间跨度超过 RoomMaxSpan、格数超过 RoomMaxCells
		// 就认为漏到外面去了(不是一间封闭的屋),什么都不记、返回 false。结果只看连通块本身,跟泛洪先走哪边无关
		static bool AddRoom(int sx, int sy)
		{
			if (!Predicates.InBounds(sx, sy) || RoomEdge(sx, sy)) return false;
			var inside = new HashSet<(int, int)> { (sx, sy) };
			var pending = new Stack<(int x, int y)>();
			pending.Push((sx, sy));
			while (pending.TryPop(out var at))
			{
				foreach (var (dx, dy) in Step4)
				{
					var next = (at.x + dx, at.y + dy);
					if (inside.Contains(next) || RoomEdge(next.Item1, next.Item2)) continue;
					bool leaks = System.Math.Abs(next.Item1 - sx) > RoomMaxSpan || System.Math.Abs(next.Item2 - sy) > RoomMaxSpan;
					if (leaks || inside.Count >= RoomMaxCells) return false;
					inside.Add(next);
					pending.Push(next);
				}
			}
			foreach (var cell in inside) GuardAround(cell.Item1, cell.Item2);
			return true;
		}

		// 房间格周围 3×3 都护上。碰到门再把门左右各一列护上:开着的门占两列,往外开的半边离房间隔一格;
		// 关着的门 NPC 一过就会打开,同样伸到外面那列(11-19 直播:酒馆老板小屋东墙 5035 的门开向场地,施工挖了 (5036,637),整扇门没了)
		static void GuardAround(int x, int y)
		{
			for (int cy = y - 1; cy <= y + 1; cy++)
				for (int cx = x - 1; cx <= x + 1; cx++)
				{
					_npcHouse.Add((cx, cy));
					if (!Predicates.InBounds(cx, cy)) continue;
					Tile t = Main.tile[cx, cy];
					if (t.HasTile && t.TileType is TileID.OpenDoor or TileID.ClosedDoor)
					{
						_npcHouse.Add((cx - 1, cy));
						_npcHouse.Add((cx + 1, cy));
					}
				}
		}

		const int AltarHammer = 80;
		static bool _altarNoted, _treeNoted;

		static bool SummonTile(int type, out string boss)
		{
			boss = type == TileID.PlanteraBulb ? "世纪之花" : type == TileID.Larva ? "蜂王" : type == TileID.ShadowOrbs ? "世界吞噬者/克苏鲁之脑" : null;
			return boss != null;
		}

		// ── 火把(11-07 主播:要加上火把)──
		// 每层平台上面那一格(人走路那一行,火把不挡路),中线左右每 TorchStep 格一支:中线 ±5、±15、±25…
		// 刷怪场每层 10 支、战斗平台每层 30 支。用身上最多的那种火把;没火把就不插,不算失败。场地里的火把只有这些位置的不算杂物
		const int TorchStep = 10, TorchOffset = 5;

		static bool IsTorchCol(Blueprint b, int x) =>
			!Gem(b) && x != b.X && x >= b.Left && x <= b.Right && System.Math.Abs(x - b.X) % TorchStep == TorchOffset;

		static bool IsTorchSpot(Blueprint b, int x, int y) => Gem(b) ? GemTorchSpot(b, x, y) : IsLayerRow(b, y + 1) && IsTorchCol(b, x);

		// 宝石农场的火把(11-08 主播:"我想要把火把也加到这个树场里""太黑了还是")。
		// 宝石树要苗上方 5 格宽的范围里没别的东西,每 4 格一棵,这些范围首尾相连盖住了几乎每一列。原版 GrowTreeWithSettings 的
		// EmptyTileCheck 只查到地面往上 树高(≤12)+4 = 16 行,农场 17 行高,【最上面那一行】不在里面:顶行每 10 格一支(中线 ±5、±15…)。
		// 另外中线绳左右各一格没有苗(苗离绳 2 格以内不种),地面上各插一支。顶行要靠背景墙挂住,没墙的地方插不上就跳过
		static bool GemTorchSpot(Blueprint b, int x, int y)
		{
			if (x < b.Left || x > b.Right || x == b.X) return false;
			if (y == b.Top) return System.Math.Abs(x - b.X) % TorchStep == TorchOffset;
			return y == b.Bottom - 1 && System.Math.Abs(x - b.X) == 1;
		}

		static bool TorchPending(int x, int y) =>
			IsTorchSpot(_b, x, y) && !Main.tile[x, y].HasTile && !_skip.ContainsKey((x, y)) && TorchSlot(Main.LocalPlayer) >= 0;

		// 顶行火把贴着的那块石头:在火把靠绳那一侧。11-08 宝石农场3 顶行背后没墙,10 支全 rejected。
		// 火把能贴实心块的侧面,顶行又不在生长检查里,放一块石头就挂得住,有没有墙都行
		static int AnchorX(Blueprint b, int torchX) => torchX + (torchX > b.X ? -1 : 1);
		static bool IsTorchAnchor(Blueprint b, int x, int y) =>
			Gem(b) && y == b.Top && x != b.X && GemTorchSpot(b, x + (x > b.X ? 1 : -1), y);

		// wet:要插的那格有水。普通火把进不了水(物品 noWet),只挑防水的(珊瑚、诅咒、灵液这些)
		static int TorchSlot(Player p, bool wet = false)
		{
			if (p == null) return -1;
			int best = -1, most = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.createTile < 0 || !TileID.Sets.Torch[it.createTile] || it.stack <= most || wet && it.noWet) continue;
				most = it.stack; best = i;
			}
			return best;
		}

		static bool InReachTorch(Player p, (int x, int y) c)
		{
			int s = TorchSlot(p);
			return s >= 0 && Reach.CanPlaceWith(p, c.x, c.y, p.inventory[s]);
		}

		static void PlaceTorch(Player p, (int x, int y) c)
		{
			if (TooMany(c)) { Skip(c, $"火把插不上,试了{MaxTries}次 {LastWhy(c)}"); return; }
			// 【水里的火把】(11-09 直播大战斗平台1:886 层插不上 not_placed/rejected,每格白试 4 次)。这格有水:身上有防水火把就用它,
			// 没有就先记跳过(换级时会再看一遍,水退了就补上,见 RetrySkipped)
			bool wet = Main.tile[c.x, c.y].LiquidAmount > 0;
			int slot = TorchSlot(p, wet);
			if (slot < 0) { if (wet) Skip(c, "泡在水里,身上没有防水火把(珊瑚/诅咒/灵液),先不插"); return; }
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = c.x, TargetWy = c.y, Slot = slot, Strict = false });
			Begin(c, Sub.Use, place: true, torch: true);
		}

		static void Place(Player p, (int x, int y) c, bool stone = false)
		{
			if (TooMany(c)) { Skip(c, $"试了{MaxTries}次 {LastWhy(c)}"); return; }
			int id = stone ? (Gem(_b) ? BestStone(out _) : FloorBlock(c)) : EnsurePlatforms(32);
			if (id < 0) { OutOfMaterial(stone ? (Gem(_b) ? "stone" : "block") : "platform"); return; }
			int slot = PlaceAction.FindSlotById(id);
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = c.x, TargetWy = c.y, Slot = slot, Strict = false });
			Begin(c, Sub.Use, place: true);
		}

		static void Begin((int x, int y) c, Sub sub, bool place, bool chop = false, bool torch = false, bool rope = false)
		{
			_cur = c; _sub = sub; _subFrames = 0; _useIsPlace = place; _useIsChop = chop; _useIsTorch = torch; _useIsRope = rope;
		}
		static bool _useIsRope;   // 这一下是补中线断开的绳(12-02 bug 10),放成了记进放绳数

		static readonly Dictionary<(int, int), string> _lastWhy = new();
		static readonly Dictionary<(int, int), int> _oorTries = new();
		const int OorMax = 8;
		static string LastWhy((int x, int y) c) => _lastWhy.TryGetValue(c, out var w) ? w : "";

		static void OnUseDone()
		{
			string o = ItemUseCoordinator.Outcome, r = ItemUseCoordinator.Reason;
			var c = _cur;
			if (o == "removed" || o == "target_gone")
			{
				if (_useIsChop) _chopped++; else _dug++;
				_cellTries.Remove(c); _tries = 0;
				return;
			}
			if (o == "placed" || o == "already_there")
			{
				if (_useIsTorch) _torches++; else if (_useIsRope && _ph == Ph.Column) _ropes++; else if (_useIsPlace) _placed++;
				_cellTries.Remove(c); _tries = 0;
				return;
			}
			_lastWhy[c] = r.Length > 0 ? $"{o}/{r}" : o;
			// 树砍完了树格也就没了:ItemUseCoordinator 盯的是根部那格,这一格可能早没了
			if (!Main.tile[c.x, c.y].HasTile && !_useIsPlace) { _cellTries.Remove(c); return; }
			// 原版说够不着:不算一次失败,下一步先走近
			if (r == "out_of_reach")
			{
				_cellTries[c] = System.Math.Max(0, _cellTries.GetValueOrDefault(c) - 1);
				if (_ph == Ph.Layers) _closer = c;
				// 走过去清地形:下一步先走近(11-22 实测:土上面压着树,Clear 去砍树、对的是树根,预判按那格土量的够得着,原版说够不着,
				// 以前这里只把次数退回去,每帧重试,60 秒看门狗停工)
				if (_ph == Ph.Ground) _gCloser.Add(c);
				// 原版一直说够不着(走近了也不行):同一格 OorMax 次就跳过,别永远转
				int oor = _oorTries[c] = _oorTries.GetValueOrDefault(c) + 1;
				if (oor >= OorMax) Skip(c, $"原版连着 {oor} 次说够不着");
				return;
			}
			// 按镐力本来挖得动却零伤害:多半是那几下被抢了手(战斗打远处的怪),不算一次失败。
			// 11-08 宝石农场2 黑檀石 (3054,520) 镐力 200、够得着、瞄得准,45 帧零伤害,一次就被打满次数跳过
			var pk = BestTool(Main.LocalPlayer, it => it.pick);
			if (r == "tool_weak" && pk.slot >= 0 && DigTable.BreakableBy(c.x, c.y, pk.power))
			{
				_cellTries[c] = System.Math.Max(0, _cellTries.GetValueOrDefault(c) - 1);
				return;
			}
			// 再挥也一样。【平台、火把这类一下就碎的不算】:它们没伤害只会是那几下被抢了手(怪贴身时战斗接管),照常重试
			if ((r == "tool_weak" || r == "blocked") && !IsPlatformTile(c.x, c.y) && !(Main.tile[c.x, c.y].HasTile && TileID.Sets.Torch[Main.tile[c.x, c.y].TileType])) _cellTries[c] = MaxTries;
		}

		static bool TooMany((int x, int y) c)
		{
			_cellTries[c] = _cellTries.GetValueOrDefault(c) + 1;
			return _cellTries[c] > MaxTries;
		}

		// 【镐子挖不动的不算"还有活"】(11-15 直播刷怪场2:左边 1250~1255 列压进了地牢,地牢砖死亡使者镐挖不动。
		// 右半做完时把左半那些地牢砖算成"队友还在建,还剩3级",可鱼早就停了;我去帮也只能跳过 180 格)。
		// 看到这种格直接记进跳过(带原因,skips 里看得到),两边都一样,判一半做完、整座做完都不再卡在它上面
		static int _pickPow;
		static bool Skipped(int x, int y)
		{
			if (_skip.ContainsKey((x, y))) return true;
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile || t.TileType == TileID.Hive || t.TileType == TileID.DemonAltar) return false;
			if (UnbreakableWall.At(x, y)) { Skip((x, y), WallWhy); return true; }   // 12-02 bug 1/8
			if (_pickPow <= 0 || !DigTable.PickTooWeak(x, y, _pickPow)) return false;
			Skip((x, y), $"挖不动(tile {t.TileType},镐力{_pickPow},需{NeedPick(x, y)})");
			return true;
		}

		// ── 【运行中跳过的大半是镐力不够就停】(12-02 bug 1)──
		// 开工前 ToolScan 只放行零星几格;要是运行中挖不动的又攒到 OutOfToolMin 格以上、占要挖的 OutOfToolPct% 以上,
		// 而且是跳过里的大半(镐被换下/扔了、场地被别人改过……),停下报 out_of_tool,不让人在原地"让路→回去→跳过"空转
		static readonly Dictionary<int, int> _toolSkips = new();   // 方块种类 → 镐力不够跳过的格数
		static readonly Dictionary<int, int> _toolNeed = new();    // 方块种类 → 要多少镐力
		static int _wallSkips;
		static bool ToolStuck(out string why)
		{
			why = "";
			int bad = _toolSkips.Values.Sum() + _wallSkips;
			if (bad < OutOfToolMin || bad * 2 < _skip.Count || (long)bad * 100 < (long)System.Math.Max(1, _toolDigTotal) * OutOfToolPct) return false;
			var p = Main.LocalPlayer;
			var pk = p != null ? BestTool(p, it => it.pick) : (-1, 0);
			why = $"跳过的 {_skip.Count} 格里 {bad} 格挖不动:{ToolSkipText()};身上最好的镐{(pk.Item1 >= 0 ? $" {p.inventory[pk.Item1].Name}(镐力{pk.Item2})" : ":没有")}。"
				+ "停下不空转:换镐力够的镐再 /arena_build 接着建,或者换个地方建";
			return true;
		}
		static string ToolSkipText()
		{
			var parts = _toolSkips.OrderByDescending(kv => kv.Value)
				.Select(kv => $"{TileCn(kv.Key)} ×{kv.Value}{(_toolNeed.TryGetValue(kv.Key, out int nd) && nd > 0 ? $"(需 {nd} 镐力)" : "")}").ToList();
			if (_wallSkips > 0) parts.Add($"{WallWhy} ×{_wallSkips}");
			return string.Join("、", parts);
		}

		static void Skip((int x, int y) c, string why)
		{
			if (_skip.ContainsKey(c)) return;
			_skip[c] = why;
			_skippedN++;
			if (why.StartsWith("挖不动(tile ") && Predicates.InBounds(c.x, c.y) && Main.tile[c.x, c.y].HasTile)
			{
				int type = Main.tile[c.x, c.y].TileType;
				_toolSkips[type] = _toolSkips.GetValueOrDefault(type) + 1;
				if (!_toolNeed.ContainsKey(type)) _toolNeed[type] = NeedPick(c.x, c.y);
			}
			else if (why == WallWhy) _wallSkips++;
			string s = $"({c.x},{c.y}) {why}";
			_skipLog.Add(s);
			if (_skipLog.Count > SkipLogMax) _skipLog.RemoveAt(0);
			DiagLog.Write("[arena] 跳过 " + s);
		}

		// 【够不着的别永久跳过】(11-09 直播大战斗平台1:866 层 WalkEdge 卡在 2237,左边 1224 格一格格报够不着,这一轮再也不碰,
		// 约 950 块没挖,要重发 /arena_build 才清)。每次换级把"够不着""泡在水里"这两类跳过放回去重新看一遍:
		// 上面一级挖通了、平台铺过去了、水退了,这回可能就做得了。每格最多放回 RetryMax 次,做不了的还是会停下来
		const int RetryMax = 2;
		static readonly Dictionary<(int, int), int> _retried = new();

		// final:收工前那一次。【通行空间(每层平台上面 3 行)里的实心块】(11-23 大师第一天观众:"本来可以打过,一直卡脚,土块没铲")
		// 不管当时为什么跳过(试满次数、被抢手零伤害…),只要不是永远动不了的(NPC 房子、别的蓝图、召唤物、挖不动、锁着的箱子),收工前都再挖一遍
		static int RetrySkipped(bool final = false)
		{
			var back = new List<(int, int)>();
			foreach (var kv in _skip)
			{
				if (_retried.GetValueOrDefault(kv.Key) >= RetryMax) continue;
				bool soft = kv.Value.Contains("够不着") || kv.Value.Contains("泡在水里") || kv.Value.Contains("player_in_the_way");
				bool passage = final && kv.Value.StartsWith("试了") && InPassage(kv.Key.Item1, kv.Key.Item2) && Predicates.IsWall(kv.Key.Item1, kv.Key.Item2);
				if (soft || passage) back.Add(kv.Key);
			}
			if (back.Count == 0) return 0;
			foreach (var c in back) { _skip.Remove(c); _retried[c] = _retried.GetValueOrDefault(c) + 1; _cellTries.Remove(c); }
			_skippedN = System.Math.Max(0, _skippedN - back.Count);
			Note($"换级/收工前:之前够不着/泡水/压着身子跳过的 {back.Count} 格放回去再看一遍");
			return back.Count;
		}

		// 近处有看得见的敌怪(15 格、有视线),或者敌方弹幕到了跟前(10 格)。
		// 【要有视线】:11-07 一只绿史莱姆在底层地面下面的洞里(隔着土,战斗看不见不打),施工按 SkyRoad.Threatened 只看距离,让路等了 150 秒
		const int NearFoeCells = 15, NearShotCells = 10;
		// 【蜂巢小怪不让路】(11-20 联机第六天 主播:"场地挖蜂巢的小怪可以无视")。世花平台在地下丛林,挖到蜂巢一直出蜜蜂、黄蜂,
		// 毒刺满天飞,施工每几秒停一次("让路→打完了"一轮 1~40 帧,一层要停上百次),每停一次手上那格从头挖、人还被走位带走。
		// 这些怪不触发让路:施工照做,战斗照打(贴身 3 格内、2 秒内挨过打照样还手,和施工轮流用手,见 Combat.BuildTurn);
		// 血掉到一半以下照旧全停让路(mustYield)。/combat_tune 没加开关,要对比改 HiveIgnore
		public static bool HiveIgnore = true;
		static bool HiveSmallFry(NPC n) => !n.boss && (n.type == NPCID.Bee || n.type == NPCID.BeeSmall || n.type == NPCID.Hornet || n.type == NPCID.MossHornet
			|| n.type >= NPCID.HornetFatty && n.type <= NPCID.HornetStingy);
		// 上一次让路是为了谁(写进日志,方便查"为谁停的")
		static string _threatWho = "";

		// 【隔墙/钻在土里的怪不让路】(11-20 BUGS 第 13 条:世花平台施工反复"让路:近处有怪"↔"打完了",两分钟 dug 不涨;
		// 第一次是钻在土里的腐化宝箱怪,打掉后又是隔墙的怪)。原来只看 15 格 + CanHitLine,CanHitLine 斜着能从缝里漏过去,
		// 卡在实心块里的怪也算"看得见"。现在:不穿墙的怪身子卡在实心块里不算;视线从人和怪的中心各看一次(两头都要通);
		// 敌方弹幕要朝着人飞过来、中间没挡着才算(以前 10 格内有一发就停,飞走的、打在墙另一边的也停)
		static bool Threatened(Player p)
		{
			float foe = NearFoeCells * 16f, shot = NearShotCells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || n.townNPC || n.damage <= 0 || n.life <= 0) continue;
				float d2 = Microsoft.Xna.Framework.Vector2.DistanceSquared(n.Center, p.Center);
				if (d2 > foe * foe) continue;
				if (n.boss) { _threatWho = $"{n.FullName}(boss)"; return true; }
				if (HiveIgnore && HiveSmallFry(n)) continue;
				if (!n.noTileCollide && Collision.SolidCollision(n.position, n.width, n.height)) continue;   // 卡在土里/墙里的
				if (!Collision.CanHitLine(p.position, p.width, p.height, n.position, n.width, n.height)
					|| !Collision.CanHitLine(n.position, n.width, n.height, p.position, p.width, p.height)) continue;
				_threatWho = $"{n.FullName} {(int)(System.Math.Sqrt(d2) / 16)}格";
				return true;
			}
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr == null || !pr.active || !pr.hostile || pr.damage <= 0) continue;
				if (HiveIgnore && pr.type == ProjectileID.Stinger) continue;   // 黄蜂的毒刺
				var to = p.Center - pr.Center;
				if (to.LengthSquared() > shot * shot) continue;
				// 朝人飞(静止的、往外飞的不算;速度 0 的陷阱弹幕贴脸 3 格内照算)
				if (Microsoft.Xna.Framework.Vector2.Dot(pr.velocity, to) <= 0f && to.LengthSquared() > 48f * 48f) continue;
				if (pr.tileCollide && !Collision.CanHitLine(pr.position, pr.width, pr.height, p.position, p.width, p.height)) continue;
				_threatWho = $"弹幕{Lang.GetProjectileName(pr.type).Value} {(int)(to.Length() / 16)}格";
				return true;
			}
			return false;
		}

		static bool LavaNear((int x, int y) c, out (int x, int y) lava)
		{
			foreach (var (dx, dy) in new[] { (0, 0), (0, -1), (-1, 0), (1, 0), (0, 1) })
			{
				int x = c.x + dx, y = c.y + dy;
				if (!Predicates.InBounds(x, y)) continue;
				var t = Main.tile[x, y];
				if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) { lava = (x, y); return true; }
			}
			lava = (-1, -1);
			return false;
		}

		// 第一只水桶(普通水桶或无底水桶)所在格
		static int WaterSlot(Player p) => Pockets.First(p, it => it.type is ItemID.WaterBucket or ItemID.BottomlessBucket);

		// ── 收尾 ──

		static void FinishDone(Player p)
		{
			int skipped = _skip.Count;
			string sk = skipped > 0 ? $"跳过{skipped}格(见 skips)" : "";
			string pl = PassageLeft();
			if (pl.Length > 0) { Note(pl); sk = sk.Length > 0 ? sk + ";" + pl : pl; }
			// 分半建:自己这半边没活了,另一半(队友那边)也没活了才算整座建完
			if (Part != 0 && _plan != null && !(AllDone(_plan, Up(p), Down(p)) && ColumnDone()))
			{
				int up = Up(p), down = Down(p);
				if (Help)
				{
					int mate = TeamStatus.MateRowOn(_b.X, _b.Y, Part);
					Finish("done", $"帮队友把{PartName}下面能做的做完了{(mate >= 0 ? $",剩下的(行{mate}往上)队友在做" : "")}{(sk.Length > 0 ? ";" + sk : "")}");
					return;
				}
				// 告诉 agent 另一半还剩多少、怎么帮(11-12 主播:做完给反馈,agent 自己决定去干别的还是去帮忙)
				var left = _plan.Where(l => FirstPending(l, -Part, up, down, _plan) != null).Select(l => l.Row).OrderBy(r => r).ToList();
				string rest = left.Count > 0 ? $",还剩{left.Count}级(行{left.First()}~{left.Last()})" : "";
				// 11-15:队友那半早停了还说"队友还在建",人照着去发 help 又被拒。按队友此刻在不在建这座分开说
				bool mateBuilding = TeamStatus.MatePartOn(_b.X, _b.Y) == -Part;
				// 11-22 主播:不要帮忙模式,直接再发一次指令
				string other = Part < 0 ? "right" : "left";
				Finish("done", mateBuilding
					? $"{PartName}做完了,另一半队友还在建{rest}。要一起建就直接再发 /arena_build {{\"part\":\"{other}\"}}(和队友做同一半,每步看地图,做过的不重做),不建就去干别的{(sk.Length > 0 ? ";" + sk : "")}"
					: $"{PartName}做完了,另一半没人在建{rest}。要接着建就直接再发 /arena_build {{}}(整座接着做完),不建就去干别的{(sk.Length > 0 ? ";" + sk : "")}");
				return;
			}
			_b.Finished = true;
			Finish("done", sk);
		}

		static void OutOfMaterial(string what)
		{
			_material = what;
			StopSub();
			Finish("out_of_material:" + what, what == "rope" ? "绳用完了,补了再 /arena_build 接着建"
				: what == "stone" ? "石块用完了,补了再接着建" : what == "block" ? $"铺地板的方块(土/石/泥/雪/冰/黑檀石/猩红石/珍珠石…普通实心方块都行,沙子雪泥不用)用完了,补了再 /arena_build 接着建{FloorLootHint()}"
				: "平台和木头都用完了,补了再 /arena_build 接着建");
		}

		static void Fail(string why)
		{
			_fail = why;
			StopSub();
			Finish("failed", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done;
			Outcome = outcome; Reason = reason;
			Note($"{outcome} {reason} | 边走边做{_passN}次 铺平台{_placed} 火把{_torches} 挖{_dug} 砍树{_chopped} 放绳{_ropes} 浇水{_pours} 跳过{_skippedN} 让路{_pauses}次 边打边建{_pushes}次 死{_deaths}次 用了{_frames / 60}秒");
		}

		static void Go(Ph ph) { _ph = ph; _tries = 0; _sub = Sub.None; _baseWait = 0; }
		// 被打下去以后怎么回去(11-09 主播:"先飞,不行抓绳"):0 先寻路飞回手上那一级,1 飞不回去 → 去最近的绳口,2 → 回中线底部。
		// 回到手上那一级、打完一场架都从 0 重来。半空中掉在绳旁边由全局的 RopeCatch 抓(掉 8 格以上、身边 2 列有绳就按上)
		static int _backStep, _airWait;
		// 上一次站在手上那一级干活的点(列, 脚那一行, 级的行);被打断后先回这里试一次
		static (int x, int feet, int row) _lastWork = (-1, -1, -1);
		static bool _lastWorkTried;

		// ── 【让路后回刚才的目标点】(12-02 bug 1 克那一半:丛林怪多,还没走到那一层的人只要 14 格内有怪就让路,
		// 走位把人从绳上/半路带下去,打完以后从"去中线底部"那一步重来,一直推进不了)──
		// 让路那一刻记下要回哪:
		//   · 做某一级、人此刻不在这一级上(站在这一级上的照旧由 _lastWork 管,不动;_lastWork 先试,回不去再用这里):
		//     挂在中线绳上 → 记挂绳的高度,打完去离那个高度最近的绳口抓绳接着爬;站在地上 → 记那个点,打完寻路(不挖不放)回去接着走;
		//   · 走过去清地形:记正在挖的那一格,打完先回去接着挖它,不另挑一格。
		static (int x, int y) _yieldGround = (-1, -1);
		static (int x, int feet, int row) _yieldSpot = (-1, -1, -1);
		static bool _yieldSpotTried = true, _yieldOnRope;
		static void RememberYield(Player p)
		{
			_yieldGround = (-1, -1); _yieldSpot = (-1, -1, -1); _yieldSpotTried = true; _yieldOnRope = false;
			if (_b == null) return;
			if (_ph == Ph.Ground)
			{
				if (_sub == Sub.Use && _cur.x >= 0 && !_useIsPlace) _yieldGround = _cur;
				return;
			}
			if (_ph != Ph.Layers || _k < 0) return;
			int px = Predicates.PillarCol(p), cy = ActExecutor.OriginCy(p);
			// 人就站在手上这一级上(含高低差一格的地面):照旧由 _lastWork 管
			if (!p.pulley && p.velocity.Y == 0f && (Where(p, _plan).level == _k || System.Math.Abs(cy - (_k - 1)) <= 1)) return;
			if (p.pulley && px == _b.X) { _yieldSpot = (_b.X, cy, _k); _yieldOnRope = true; _yieldSpotTried = false; }
			else if (!Airborne(p) && px >= _b.Left - 1 && px <= _b.Right + 1) { _yieldSpot = (px, cy, _k); _yieldSpotTried = false; }
		}
		static int _baseWait;   // 寻路说到了、人还没落稳:等几帧再判(不算一趟)

		// ── 格子 ──

		static bool IsRope(int x, int y) => TileAsk.Rope(x, y);

		static bool IsPlatformTile(int x, int y) => TileAsk.Platform(x, y);

		// 要砍不要挖的格:树干(含棕榈)或者斧子才砍得动的东西(蘑菇树、仙人掌……)
		static bool IsTreeCell(int x, int y) =>
			TileAsk.Trunk(x, y) || Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tileAxe[Main.tile[x, y].TileType];

		// ── 材料 ──

		static int Count(int id) => Pockets.Count(Main.LocalPlayer, id);

		static int BestRope(out int stock)
		{
			int best = -1; stock = 0;
			foreach (int id in RopeIds) { int c = Count(id); if (c > stock) { stock = c; best = id; } }
			return best;
		}

		// 能放出任何一种平台的物品,按物品 id 合计(收藏的也算)
		static int PlatformStock(out Dictionary<int, int> byType) =>
			Pockets.Tally(Main.LocalPlayer, it => it.createTile >= 0 && TileID.Sets.Platforms[it.createTile], out byType);

		// 宝石农场地面补的石块:只用放下去是 TileID.Stone 的普通石块,黑檀石这类会扩散的不放;收藏的不动
		static int StoneStock(out Dictionary<int, int> byType) =>
			Pockets.Tally(Main.LocalPlayer, it => it.createTile == TileID.Stone && !it.favorited, out byType);

		// 【实心地板/封底/围墙补哪种方块】(11-22 主播:"任意物块(石头/土/雪/冰),如果有的选的话,尽量选择临近方块为铺平方块")。
		// 只用普通填充方块(不放会往下掉的沙子雪泥;会扩散的黑檀石/猩红石/珍珠石 12-02 起也认,同分排在后面);身上有的里面,
		// 看这一格周围 5×5 里哪种最多(草算土、丛林草算泥),同分挑身上多的。宝石农场照旧只认石块(BestStone)
		// 【12-02 克 bug 11:不认黑檀石】身上 900 多黑檀石,照样报"铺地板的方块用完了"。现在普通实心方块都认:黑檀石/猩红石/珍珠石、
		// 各色硬化沙/沙岩、彩色冰块也算。还是不用:会往下掉的(沙子、泥沙、雪泥…)、烫的(狱石、陨石)、矿石宝石(要留着做东西)、
		// 木头(要合平台)。会扩散的那几种(腐化/猩红/神圣)只在和周围同种、或身上只剩它们时才用(同分先挑不扩散的,见 FloorBlock)
		static readonly int[] FloorItems = { ItemID.DirtBlock, ItemID.StoneBlock, ItemID.SnowBlock, ItemID.IceBlock, ItemID.MudBlock, ItemID.ClayBlock, ItemID.AshBlock, ItemID.Granite, ItemID.Marble, ItemID.HardenedSand,
			ItemID.Sandstone, ItemID.EbonstoneBlock, ItemID.CrimstoneBlock, ItemID.PearlstoneBlock,
			ItemID.CorruptHardenedSand, ItemID.CrimsonHardenedSand, ItemID.HallowHardenedSand, ItemID.CorruptSandstone, ItemID.CrimsonSandstone, ItemID.HallowSandstone,
			ItemID.PurpleIceBlock, ItemID.RedIceBlock, ItemID.PinkIceBlock };
		static readonly int[] SpreadingFloor = { ItemID.EbonstoneBlock, ItemID.CrimstoneBlock, ItemID.PearlstoneBlock, ItemID.CorruptHardenedSand, ItemID.CrimsonHardenedSand, ItemID.HallowHardenedSand,
			ItemID.CorruptSandstone, ItemID.CrimsonSandstone, ItemID.HallowSandstone, ItemID.PurpleIceBlock, ItemID.RedIceBlock, ItemID.PinkIceBlock };

		// 断料时的提示(12-02 bug 11:克给 /loot 设了不捡泥块、土块,挖出来的都留在地上,断料更快):不捡名单里有能铺地板的方块就点名;
		// 身上收藏了的地板方块不拿来用,也说一声
		static string FloorLootHint()
		{
			var parts = new List<string>();
			var skip = LootPickup.Skip;
			if (skip != null && skip.Count > 0)
			{
				var names = FloorItems.Where(skip.Contains).Select(id => Lang.GetItemNameValue(id)).ToList();
				if (names.Count > 0) parts.Add($"/loot 的不捡名单里有 {string.Join("、", names)},挖下来的都留在地上了:先把它们从 skip 里去掉(/loot {{\"skip\":[]}} 清空)再建");
			}
			var p = Main.LocalPlayer;
			if (p != null)
			{
				int fav = Pockets.Sum(p, it => it.favorited && IsFloorItem(it.type));
				if (fav > 0) parts.Add($"身上还有 {fav} 块收藏了的方块没拿来用(取消收藏就会用)");
			}
			return parts.Count == 0 ? "" : ";" + string.Join(";", parts);
		}
		static int FloorBlock((int x, int y) at)
		{
			var p = Main.LocalPlayer;
			if (p == null) return -1;
			var stock = new Dictionary<int, (int n, int tile)>();
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.favorited || it.createTile < 0 || System.Array.IndexOf(FloorItems, it.type) < 0) continue;
				stock[it.type] = (stock.GetValueOrDefault(it.type).n + it.stack, it.createTile);
			}
			if (stock.Count == 0) return -1;
			var near = new Dictionary<int, int>();
			for (int dx = -2; dx <= 2; dx++)
				for (int dy = -2; dy <= 2; dy++)
				{
					int x = at.x + dx, y = at.y + dy;
					if ((dx | dy) == 0 || !Predicates.InBounds(x, y) || !Main.tile[x, y].HasTile) continue;
					int t = Main.tile[x, y].TileType;
					if (t == TileID.Grass || t == TileID.CorruptGrass || t == TileID.CrimsonGrass || t == TileID.HallowedGrass) t = TileID.Dirt;
					else if (t == TileID.JungleGrass || t == TileID.MushroomGrass) t = TileID.Mud;
					near[t] = near.GetValueOrDefault(t) + 1;
				}
			int best = -1, bestScore = -1, bestN = -1, bestSp = 2;
			foreach (var (id, (n, tile)) in stock)
			{
				int s = near.GetValueOrDefault(tile);
				int sp = System.Array.IndexOf(SpreadingFloor, id) >= 0 ? 1 : 0;   // 同分先挑不会扩散的(12-02 bug 11)
				if (s > bestScore || s == bestScore && (sp < bestSp || sp == bestSp && n > bestN)) { best = id; bestScore = s; bestN = n; bestSp = sp; }
			}
			return best;
		}
		static bool IsFloorItem(int type) => System.Array.IndexOf(FloorItems, type) >= 0;

		// 能拿来铺地板的方块一共几块(收藏的不算)
		static int FloorStock() => Pockets.Sum(Main.LocalPlayer, it => !it.favorited && IsFloorItem(it.type));

		// 剩得最多的那种石块 / 平台;一块都没有 = -1
		static int BestStone(out int stock)
		{
			StoneStock(out var byType);
			return Pockets.Most(byType, out stock);
		}

		static int BestPlatform(out int stock)
		{
			PlatformStock(out var byType);
			return Pockets.Most(byType, out stock);
		}

		// 平台少于 want 块就拿木头合木平台(1 木 = 2 平台)。一块都没有、木头也没有 = -1
		static int EnsurePlatforms(int want)
		{
			int id = BestPlatform(out int stock);
			if (stock >= want || stock > 0 && Count(ItemID.Wood) == 0) return id;
			int wood = Count(ItemID.Wood);
			if (wood > 0)
			{
				int before = PlatformStock(out _);
				CraftCoordinator.Craft(ItemID.WoodPlatform, System.Math.Min(want * 4, wood * 2));
				Note($"平台剩{before},拿木头合到{PlatformStock(out _)}{(PlatformStock(out _) > before ? "" : " 合不出:" + CraftCoordinator.LastStop)}");
				id = BestPlatform(out _);
			}
			return id;
		}

		// 镐/斧/锤里最强的一把(整个背包 0..57,不在快捷栏的由 ItemUseCoordinator 换进去)
		static (int slot, int power) BestTool(Player p, System.Func<Item, int> power) => Pockets.Strongest(p, power);

		// ── 记账 / 状态 ──

		static void Note(string s)
		{
			DiagLog.Write("[arena] " + s);
			_log.Add(s);
			if (_log.Count > LogMax) _log.RemoveAt(0);
		}

		static string PhName() => _ph switch
		{
			Ph.Ground => "走过去清地形", Ph.Approach => "去中线底部", Ph.Column => "放中线的绳", Ph.Layers => $"做行{_k}", Ph.Dead => "等复活", Ph.Done => "完成", _ => "空闲",
		};

		// 每层:平台行一共多少格、铺好多少;头顶要清的还剩多少
		static void LayerProgress(Blueprint b, int k, out int total, out int done, out int headLeft)
		{
			int row = LayerRow(b, k);
			total = done = headLeft = 0;
			var heads = HeadRowsOf(b, k).ToList();
			for (int x = b.Left; x <= b.Right; x++)
			{
				foreach (int y in heads) if (HeadCellDirty(b, x, y)) headLeft++;
				if (x == b.X) continue;
				total++;
				if (LayerOk(b, x, row)) done++;
			}
		}

		// 场地里还要清的格数(Dirty 口径:full 整片、rows 每层头顶 3 行;中线不算)。正在建的这座去掉已经记了跳过的
		static int ClearLeft(Blueprint b)
		{
			bool mine = ReferenceEquals(b, _b);
			int n = 0;
			for (int x = b.Left; x <= b.Right; x++)
				for (int y = b.Top; y <= b.Bottom; y++)
					if (Dirty(b, x, y, null) && !(mine && _skip.ContainsKey((x, y)))) n++;
			return n;
		}

		public static string SiteJson(Blueprint b, Player p)
		{
			var sb = new StringBuilder();
			int col = p != null ? Predicates.PillarCol(p) : 0, row = p != null ? ActExecutor.OriginCy(p) : 0;
			sb.Append("{\"name\":\"").Append(Name(b)).Append("\",\"kind\":\"").Append(KindKey(b))
			  .Append("\",\"center\":[").Append(b.X).Append(',').Append(b.Y).Append(']')
			  .Append(",\"stand\":[").Append(b.StandX).Append(',').Append(b.StandY).Append(']')
			  .Append(",\"rect\":{\"left\":").Append(b.Left).Append(",\"top\":").Append(b.Top).Append(",\"right\":").Append(b.Right).Append(",\"bottom\":").Append(b.Bottom).Append('}')
			  .Append(",\"rope_col\":").Append(b.X).Append(",\"rope_top\":").Append(RopeTop(b))
			  .Append(",\"finished\":").Append(b.Finished ? "true" : "false").Append(",\"gap\":").Append(GapOf(b)).Append(",\"seal\":").Append(SealOn(b) ? "true" : "false").Append(",\"walls\":").Append(WallsOn(b) ? "true" : "false")
			  .Append(",\"clear\":\"").Append(Full(b) ? "full" : "rows").Append('"')
			  .Append(",\"dist\":").Append(System.Math.Abs(b.StandX - col) + System.Math.Abs(b.StandY - row))
			  .Append(",\"layers\":[");
			int allT = 0, allD = 0;
			for (int k = 0; k < b.Size; k++)
			{
				LayerProgress(b, k, out int t, out int d, out int h);
				allT += t; allD += d;
				if (k > 0) sb.Append(',');
				int tor = 0, torOf = 0, lr = LayerRow(b, k);
				for (int x = b.Left; x <= b.Right; x++)
					if (IsTorchCol(b, x)) { torOf++; var tt = Main.tile[x, lr - 1]; if (tt.HasTile && TileID.Sets.Torch[tt.TileType]) tor++; }
				sb.Append("{\"row\":").Append(LayerRow(b, k)).Append(",\"platforms\":").Append(d).Append(",\"of\":").Append(t).Append(",\"head_blocks_left\":").Append(h).Append(",\"torches\":").Append(tor).Append(",\"torches_of\":").Append(torOf).Append('}');
			}
			int ropeT = 0, ropeD = 0;
			foreach (var c in ColumnCells(b)) { ropeT++; if (IsRope(c.x, c.y)) ropeD++; }
			// 11-18:铺好一半以上的层(/arena_go 的框和站位只按这些算)
			sb.Append("],\"layers_built\":[").Append(string.Join(",", BuiltLayerRows(b))).Append(']');
			int pct = allT + ropeT > 0 ? (allD + ropeD) * 100 / (allT + ropeT) : 0;
			// 【100% 了还在清地形】(12-01 鱼 bug 17:报 100% 后还在挖第 6 层上方 114 格实心,主播喊别挖了)。进度只数平台和绳,
			// 清地形没算进去。现在 clear_left = 场地里还要清的格(和 Dirty 同一个口径,正在建的这座去掉已记跳过的);
			// 没建完、还有要清的,进度封顶 99 并写 progress_note
			int clearLeft = ClearLeft(b);
			bool capped = !b.Finished && clearLeft > 0 && pct >= 100;
			if (capped) pct = 99;
			sb.Append(",\"rope\":{\"done\":").Append(ropeD).Append(",\"of\":").Append(ropeT).Append('}')
			  .Append(",\"clear_left\":").Append(clearLeft)
			  .Append(",\"progress_pct\":").Append(pct);
			if (capped) sb.Append(",\"progress_note\":\"").Append(Esc($"平台和绳都齐了,还在收尾清地形,还剩 {clearLeft} 格")).Append('"');
			// 【旧蓝图标出来】(11-19 联机第五天 克 bug 19):没完工、进度 0%、没人在建 → stale:true;
			// building_by = 谁在建(自己 + TeamStatus 同步来的队友),空 = 没人
			var by = TeamStatus.MatesOnSite(b.X, b.Y);
			if (IsRunning && ReferenceEquals(b, _b)) by.Insert(0, (Main.LocalPlayer?.name ?? "我") + (Help ? "(帮忙)" : Part < 0 ? "(左半)" : Part > 0 ? "(右半)" : ""));
			bool stale = !b.Finished && pct == 0 && !InUse(b);
			sb.Append(",\"stale\":").Append(stale ? "true" : "false")
			  .Append(",\"building_by\":[").Append(string.Join(",", by.Select(n => "\"" + Esc(n) + "\""))).Append(']')
			  .Append('}');
			return sb.ToString();
		}

		// stale_sites:进度 0% 的旧蓝图名字;有的话 stale_note 说怎么清(11-19)
		public static string ListJson(Player p)
		{
			var sites = Sites();
			var stale = sites.Where(Stale).Select(Name).ToList();
			return "{\"sites\":[" + string.Join(",", sites.Select(b => SiteJson(b, p))) + "],\"box_on\":\"" + Esc(Dodge.SiteName) + "\""
				+ ",\"stale_sites\":[" + string.Join(",", stale.Select(n => "\"" + Esc(n) + "\"")) + "]"
				+ (stale.Count > 0 ? ",\"stale_note\":\"" + Esc($"{string.Join("、", stale)} 是进度 0% 的旧蓝图(没铺过平台、没放过绳、没人在建)。"
					+ "不给坐标的 /arena_build 和 part=help 会排在最后才选它;新场地压着它会被拒,确认不要了就在 /arena_build 里加 \"replace_stale\":true 顶掉,"
					+ "或 /arena_remove {\"name\":\"名字\"}(只删记录不拆东西,删了以后同种场地后面的编号往前挪)。删不删先问主播") + "\"" : "")
				+ "}";
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Esc(Outcome)).Append('"')
			  .Append(",\"reason\":\"").Append(Esc(Reason)).Append('"')
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph.ToString().ToLowerInvariant()).Append('"')
			  .Append(",\"part\":\"").Append(Part < 0 ? "left" : Part > 0 ? "right" : "all").Append('"')
			  .Append(",\"help\":").Append(Help ? "true" : "false")
			  .Append(",\"phase_cn\":\"").Append(PhName()).Append('"')
			  .Append(",\"sub\":\"").Append(_sub.ToString().ToLowerInvariant()).Append('"')
			  .Append(",\"paused\":").Append(_paused ? "true" : "false")
			  .Append(",\"level_row\":").Append(_k)
			  .Append(",\"cell\":[").Append(_cur.x).Append(',').Append(_cur.y).Append(']')
			  .Append(",\"placed\":").Append(_placed).Append(",\"torches\":").Append(_torches).Append(",\"dug\":").Append(_dug).Append(",\"chopped\":").Append(_chopped)
			  .Append(",\"ropes\":").Append(_ropes).Append(",\"pours\":").Append(_pours)
			  .Append(",\"pauses\":").Append(_pauses).Append(",\"pushes\":").Append(_pushes).Append(",\"deaths\":").Append(_deaths)
			  .Append(",\"last_yield_for\":\"").Append(Esc(_threatWho)).Append('"')
			  .Append(",\"npc_houses\":\"").Append(Esc(_npcHouseNote)).Append('"')
			  .Append(",\"kept\":\"").Append(Esc(_keptNote)).Append('"')   // 12-01 鱼 bug 2:场地里保留不挖的床/箱子/家具
			  .Append(",\"clear_left\":").Append(_b != null ? ClearLeft(_b) : 0)   // 12-01 鱼 bug 17
			  // 12-02 bug 1:挖不动跳过的按种类汇总(不用翻 skips);开工时预知会跳过的
			  .Append(",\"tool_skips\":").Append(_toolSkips.Values.Sum() + _wallSkips)
			  .Append(",\"tool_skips_text\":\"").Append(Esc(ToolSkipText())).Append('"')
			  .Append(",\"tool_warn\":\"").Append(Esc(_toolWarn)).Append('"')
			  // 12-02 bug 10:中线断开的段(空 = 没断)、是不是在补
			  .Append(",\"rope_gaps\":\"").Append(Esc(_b != null ? GapSegs(RopeBreaks()) : "")).Append('"')
			  .Append(",\"rope_gap_fixing\":").Append(_gapMode ? "true" : "false")
			  .Append(",\"seconds\":").Append(_frames / 60)
			  // 11-22:底边怎么选的(auto/feet/given/resume,理由和地表轮廓);走过去清地形的进度
			  .Append(",\"passing\":").Append(_passN)   // 边走边顺手做成的次数(11-22)
			  .Append(",\"ground_pick\":").Append(_groundPick)
			  .Append(",\"walk_clear\":{\"on\":").Append(_groundOn ? "true" : "false").Append(",\"done\":").Append(_groundDone ? "true" : "false")
			  .Append(",\"left\":").Append(_gCands?.Count ?? -1).Append(",\"unreach\":").Append(_gUnreach.Count)
			  .Append(",\"dug\":").Append(_gStartFrame >= 0 ? _dug - _gDug0 : 0).Append(",\"chopped\":").Append(_gStartFrame >= 0 ? _chopped - _gChop0 : 0)
			  .Append(",\"note\":\"").Append(Esc(_gNote)).Append("\"}");
			if (p != null)
			{
				sb.Append(",\"platform_stock\":").Append(PlatformStock(out _)).Append(",\"rope_stock\":").Append(RopeIds.Sum(Count))
				  .Append(",\"wood\":").Append(Count(ItemID.Wood))
				  .Append(",\"me\":[").Append(Predicates.PillarCol(p)).Append(',').Append(ActExecutor.OriginCy(p)).Append(']')
				  .Append(",\"on_rope\":").Append(p.pulley ? "true" : "false");
			}
			if (_b != null) sb.Append(",\"site\":").Append(SiteJson(_b, p));
			sb.Append(",\"skips\":[");
			for (int i = 0; i < _skipLog.Count; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(Esc(_skipLog[i])).Append('"'); }
			sb.Append("],\"log\":[");
			for (int i = 0; i < _log.Count; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(Esc(_log[i])).Append('"'); }
			sb.Append("]}");
			return sb.ToString();
		}

		static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ");
	}
}
