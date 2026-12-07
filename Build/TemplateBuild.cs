using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【照模板盖房】/build_template(11-08 主播:"23×8 咋能调用呢",定为待办;11-08 晚"你直接都做吧")。
	// 模板 = /tile_dump 导出的一块(主播在测试档地狱亲手造的两间晶塔房,Build/Templates/pylon_house_23x8.json)。
	// 这里不新写任何动作,按顺序把已有原语串起来,每一步做完看世界里那几格对不对:
	//   清场(Harvest.StartTile:会走过去、不挖蓝图格)→ 砸野生墙(自己挥锤)→ 方块/平台(PlaceAnywhere,从下往上)
	//   → 墙(PlaceWalls)→ 门/工作台/椅子(PlaceAnywhere,光标按 TileObjectData 的 origin 对)→ 火把 → 晶塔 → 分房 → 标保护区
	// 原地已经是实心方块、模板也要方块的格不拆(NPC 住房只要实心);要平台、要空的格才清。
	// 野生墙原版规则(11-08 读 IL,Player.CanPlayerSmashWall):房屋墙随便砸,野生墙要周围 3×3 有一格没墙或是房屋墙才砸得动,
	// 所以每次挑"现在砸得动"里最近的一格,从外往里砸;四周全是野生墙的报原因跳过。
	// 谁来盖:模板 usage 写着"房子由主播照模板造"(NPC 在 bot 造的房子里容易死,地狱尤其),DSH 说明里写清先问主播
	// partial:照设计稿盖(精确选材、从人那一角往对角推进、物块从人身上飘出去)在 Build/DesignBuild.cs,共用这里的步骤队列、走位、放置、砸墙
	public static partial class TemplateBuild
	{
		const string Owner = "tplbuild";
		const string Log = "[tplbuild]";
		public const string DefaultTemplate = "pylon_house_23x8";
		const int MaxTries = 3;
		const int StepTicks = 60 * 60;
		const int HammerTicks = 150;

		sealed class Step
		{
			public string Name;
			public Func<string> Begin;     // null = 开始了;"" = 本来就好了;其它 = 开不了的原因
			public Func<bool> Busy;
			public Func<bool> Ok;
			public Func<string> Why = () => "";
			public bool Critical;
			public int Tries, Approaches;
			// 一步里有好几格要做(清施工垫的方块):还剩几格。每少一格算有进展,不算一次失败
			public Func<int> Left;
			public int LastLeft = int.MaxValue;
		}

		// 【先走过去】PlaceAnywhere 只会就近挪脚,人在下面 5 行就报"造站位也没辙"(11-08 测试:站在土梁下面,第一块地板就失败)。
		// 离目标横 5 格、竖 4 格以外先导航到它 4 格内能站的地方;走近不算一次失败,每步最多走 2 趟
		static int _approachJob;
		static bool _approached;
		// 这一趟要站的点;去了没到(寻路 budget/unreachable)就记进 _badStand,这次盖房后面都不再挑它
		// (11-19 联机第五天 克 bug 8:第一层开工挑的 (3163,470) 寻路 12 秒没找到路,"挪开后它又把人走回同一格")
		static TilePos _approachAt = new(-1, -1);
		static readonly HashSet<(int, int)> _badStand = new();
		// 离得远(横 >4、竖 >3),或者人正压着要放的那格,都要先换个地方站
		static bool Far(int x, int y)
		{
			var p = Main.LocalPlayer;
			int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height) / 16f) - 1;
			// 压着:按真碰撞箱(11-19:以前按"脚行往上 3 行"近似,站在半砖上身子跨 4 行会漏)
			bool onIt = Predicates.BodyOverlaps(p, x, y);
			// 长手臂开着:和 HousePlan 一样按 SiteWork.ArmCells 量,站一处够得着就不走
			if (_arm && Concessions.LongArmOn) return onIt || Math.Abs(px - x) > SiteWork.ArmCells || Math.Abs(py - y) > SiteWork.ArmCells;
			// 往上够得着 5 行(脚行往上:头在脚上 2 行,手长 4),往下 3 行
			return onIt || Math.Abs(px - x) > 4 || py - y > 5 || y - py > 3;
		}

		// 【站位】(11-08 测试:PlaceAnywhere 让位挑了刚放好的方块那格当站位,寻路三次 budget 白等 25 秒)。
		// 11-19 联机第五天 克 bug 8 重写:家房顶第二层 (3159,453),地板行 459 正好在一层房顶(461)上人身子的高度(458~460)。
		//   以前只在目标左右 2~4 列、上下 -3~+5 行里找"身子不压模板里任何还没放的格"的点 —— 房顶上每一处都压着地板行,一个都找不到,
		//   就退回 NearestStand(目标, 4):寻路挑离目标最近的站位 = 正好压着目标的 (3158,460);到了 PlaceAnywhere 让位又让不开,
		//   人一直站在那格上。第一层开工挑的 (3163,470) 在家屋顶夹层里,寻路 12 秒 budget 没找到路,又白等 10 秒。
		// 现在:
		//   ① 身子(按 StandAt 的真摆法和碰撞箱)绝不压目标格;身子那几格不能有实心块/液体;脚下要踩得住;
		//   ② 站上去按【要放的那件东西】的手长够得着(长手臂开着时手长 30,搜的范围放大到左右 10、上下 10);
		//   ③ 压着模板里还没放的方块/平台格可以,但每格扣 6 分(放到那格时还要再挪);压着家具/门/火把格只扣 1 分(它们最后才放);
		//   ④ 和人现在的位置连不通(从人身边往外漫,只穿不挡人的格和门;屋顶夹层、封死的洞漫不进去)扣 50 分;
		//   ⑤ 去过没站上的(_badStand)不挑;离人近、离目标近、先左边(已经盖好那侧)的优先。
		// 一个都挑不出来:人压着目标就不走(交给 PlaceAnywhere 自己让位/接链,见 StartApproach);人离得远才 NearestStand 走过去
		static TilePos? FindStand(int x, int y, int item)
		{
			var p = Main.LocalPlayer;
			bool arm = _arm && Concessions.LongArmOn;
			int rx = arm ? 10 : 5, up = arm ? 10 : 4, down = arm ? 10 : 6;
			Item tool = null;
			for (int i = 0; i < 58 && tool == null; i++) if (p.inventory[i] is { IsAir: false } it && it.type == item) tool = it;
			if (tool == null && item > 0) { tool = new Item(); tool.SetDefaults(item); }
			var conn = Connected(p, x, y);
			int pcx = (int)(p.Center.X / 16f), pfy = (int)((p.position.Y + p.height - 1f) / 16f);
			TilePos? best = null; int bestScore = int.MaxValue;
			for (int dx = -rx; dx <= rx; dx++)
				for (int dy = -up; dy <= down; dy++)
				{
					int sx = x + dx, sy = y + dy;
					if (_badStand.Contains((sx, sy))) continue;
					var (c0, c1, r0, r1) = StandBody(p, sx, sy);
					if (x >= c0 && x <= c1 && y >= r0 && y <= r1) continue;          // 身子压着要放的那格:永远放不下
					if (!StandFits(p, sx, sy, out int planBlocks, out int planOther)) continue;
					if (!ReachFrom(p, sx, sy, x, y, tool)) continue;
					bool linked = conn == null;
					for (int c = c0; c <= c1 && !linked; c++)
						for (int r = r0; r <= r1 && !linked; r++) linked = conn.Contains((c, r));
					int score = planBlocks * 6 + planOther + Math.Abs(dy) * 3 + Math.Abs(dx) + (dx > 0 ? 2 : 0)
						+ (Math.Abs(sx - pcx) + Math.Abs(sy - pfy)) / 6 + (linked ? 0 : 50);
					if (score < bestScore) { bestScore = score; best = new TilePos(sx, sy); }
				}
			return best;
		}

		// StandAt(sx,sy) 时身子压到的列、行(nav 的地面姿态:两列宽的格子里居中,脚在 sy 行)
		static (int c0, int c1, int r0, int r1) StandBody(Player p, int sx, int sy)
		{
			float left = sx * 16f + (32f - p.width) / 2f, top = (sy + 1) * 16f - p.height;
			return ((int)(left / 16f), (int)((left + p.width - 1f) / 16f), (int)(top / 16f), sy);
		}

		// 站得下吗:身子那几格没有实心块、没有液体,脚下踩得住。顺便数压着模板里还没放的格(方块/平台、别的)
		static bool StandFits(Player p, int sx, int sy, out int planBlocks, out int planOther)
		{
			planBlocks = planOther = 0;
			var (c0, c1, r0, r1) = StandBody(p, sx, sy);
			for (int cx = c0; cx <= c1; cx++)
				for (int cy = r0; cy <= r1; cy++)
				{
					if (!Predicates.InBounds(cx, cy)) return false;
					var t = Main.tile[cx, cy];
					if (t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) return false;
					if (t.LiquidAmount > 0) return false;
					// 模板里这格还要放东西:能不站就不站,不然放到它时又得让位
					if (!t.HasTile && _plan.Contains((cx - _ox, cy - _oy)))
					{
						if (_planBlocks.Contains((cx - _ox, cy - _oy))) planBlocks++; else planOther++;
					}
				}
			for (int cx = c0; cx <= c1; cx++)
			{
				if (!Predicates.InBounds(cx, sy + 1)) continue;
				var f = Main.tile[cx, sy + 1];
				if (f.HasTile && !f.IsActuated && (Main.tileSolid[f.TileType] || Main.tileSolidTop[f.TileType])) return true;
			}
			return false;
		}

		// 铺墙站位用(墙铺在身子里也行):站得下、而且不压模板里任何还没放的格
		static bool StandOk(int sx, int sy) => StandFits(Main.LocalPlayer, sx, sy, out int b, out int o) && b == 0 && o == 0;

		// 站在 (sx,sy) 上够不够得着 (x,y):临时把人挪过去,按要放的那件东西的 tileBoost 量(原版放置那把尺子,长手臂开着就是 30 格)
		static bool ReachFrom(Player p, int sx, int sy, int x, int y, Item tool)
		{
			var save = p.position;
			p.position = new Vector2(sx * 16f + (32f - p.width) / 2f, (sy + 1) * 16f - p.height);
			bool ok = tool != null ? Reach.CanPlaceWith(p, x, y, tool) : Reach.CanPlace(p, x, y);
			p.position = save;
			return ok;
		}

		// 从人身边往外漫(4 邻;穿不挡人的格、平台和门),框 = 人和目标各外扩 24 格(太大 > 240×160 就不漫,返回 null = 不管连不连通)。
		// 只是个粗判:漫得到不代表寻路一定走得到(1 格宽的缝人过不去),但漫不到的(屋顶夹层、封死的洞)一定去不了
		static HashSet<(int, int)> Connected(Player p, int x, int y)
		{
			int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height - 1f) / 16f);
			int l = Math.Min(px, x) - 24, r = Math.Max(px, x) + 24, t = Math.Min(py, y) - 24, b = Math.Max(py, y) + 24;
			if (r - l > 240 || b - t > 160) return null;
			l = Math.Max(l, 1); t = Math.Max(t, 1); r = Math.Min(r, Main.maxTilesX - 2); b = Math.Min(b, Main.maxTilesY - 2);
			static bool Stops(int cx, int cy)
			{
				var tt = Main.tile[cx, cy];
				return tt.HasTile && !tt.IsActuated && Main.tileSolid[tt.TileType] && !Main.tileSolidTop[tt.TileType] && tt.TileType != TileID.ClosedDoor;
			}
			var seen = new HashSet<(int, int)>();
			var q = new Queue<(int, int)>();
			for (int cy = py - 2; cy <= py; cy++)
				if (cy >= t && cy <= b && px >= l && px <= r && !Stops(px, cy) && seen.Add((px, cy))) q.Enqueue((px, cy));
			while (q.Count > 0)
			{
				var (cx, cy) = q.Dequeue();
				foreach (var (ddx, ddy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
				{
					int nx = cx + ddx, ny = cy + ddy;
					if (nx < l || nx > r || ny < t || ny > b || Stops(nx, ny) || !seen.Add((nx, ny))) continue;
					q.Enqueue((nx, ny));
				}
			}
			return seen;
		}

		static bool StartApproach(int x, int y, int item)
		{
			if (_cur == null || _cur.Approaches >= 2 || !Far(x, y)) return false;
			var p = Main.LocalPlayer;
			var at = FindStand(x, y, item);
			if (at == null && Predicates.BodyOverlaps(p, x, y))
			{
				// 人压着目标、附近挑不出站位:不发 NearestStand(它会挑回离目标最近、正好压着目标的那格,11-19 克 bug 8 就是这样走回同一格),
				// 交给 PlaceAnywhere:它会接一条绕开身子的链,或者让位(让位点要身子站得下,见 PlaceAnywhere._badAside)
				DiagLog.Write($"{Log} {_cur.Name} 人压着 ({x},{y}),附近挑不出不压它的站位,交给 PlaceAnywhere 自己让位");
				return false;
			}
			_cur.Approaches++;
			_approachJob = NavRunner.ReserveId();
			if (at is { } a)
			{
				NavRunner.Go(_approachJob, new StandAt(a));
				_approachAt = a;
				DiagLog.Write($"{Log} {_cur.Name} 先站到 ({a.X},{a.Y})");
			}
			else
			{
				NavRunner.Go(_approachJob, new NearestStand(new TilePos(x, y), 4));
				_approachAt = new TilePos(-1, -1);
				DiagLog.Write($"{Log} {_cur.Name} 附近挑不出站位,走到 ({x},{y}) 附近");
			}
			_approached = true;
			return true;
		}

		// 这一趟站位走完了:没到就把那个站位拉黑(11-19)
		static void NoteApproach()
		{
			if (_approachJob == 0 || _approachAt.X < 0) return;
			var st = NavRunner.StateOf(_approachJob);
			if (st is not { State: "arrived" })
			{
				_badStand.Add((_approachAt.X, _approachAt.Y));
				DiagLog.Write($"{Log} 站位 ({_approachAt.X},{_approachAt.Y}) 没走到({st?.State} {st?.Reason}),这次盖房不再挑它");
			}
			_approachAt = new TilePos(-1, -1);
		}
		// 模板里所有要放方块/家具的格(相对左上角),挑站位时避开
		static HashSet<(int, int)> _plan = new();
		// 其中方块和平台格(先放的那批):站位压着它们扣分重
		static HashSet<(int, int)> _planBlocks = new();
		// 铺墙站位:那组中间那列、最下一行(站在房间地板上),左右上下挪几格找能站的。墙可以铺在身子里,所以不用躲开目标格
		static bool StartApproachWalls(List<(int, int)> cells)
		{
			if (_cur == null || _cur.Approaches >= 2) return false;
			int mid = (cells.Min(c => c.Item1) + cells.Max(c => c.Item1)) / 2, bottom = cells.Max(c => c.Item2);
			TilePos? at = null;
			foreach (int dy in new[] { 0, 1, -1, 2 })
			{
				foreach (int d in new[] { 0, -1, 1, -2, 2, -3, 3 })
					if (StandOk(mid + d, bottom + dy)) { at = new TilePos(mid + d, bottom + dy); break; }
				if (at != null) break;
			}
			_cur.Approaches++;
			_approachJob = NavRunner.ReserveId();
			if (at is { } a) NavRunner.Go(_approachJob, new StandAt(a));
			else NavRunner.Go(_approachJob, new NearestStand(new TilePos(mid, bottom), 4));
			_approachAt = at ?? new TilePos(-1, -1);
			_approached = true;
			DiagLog.Write($"{Log} {_cur.Name} 先站到 {(at is { } b ? $"({b.X},{b.Y})" : $"({mid},{bottom}) 附近")}");
			return true;
		}
		static bool Approaching => _approachJob != 0 && NavRunner.IsActive && NavRunner.CurrentId == _approachJob;
		static string Put(int item, int x, int y) => StartApproach(x, y, item) ? null : PlaceAnywhere.Start(item.ToString(), x, y, out string w) ? null : w;
		static bool PutBusy() => PlaceAnywhere.IsRunning || Approaching;

		enum Ph { Idle, Travel, Run, Done }
		static Ph _ph = Ph.Idle;
		// 【离工地远先走统一远路】(11-20 长距离寻路分析 ③c:克在家 (3235,479) 发蘑菇晶塔房 (1500,763),1758 格。以前每一步直接 NavRunner.Go,
		// 不经 RecedingNav → 不比晶塔/魔镜/传队友,而且每步 60 秒就掐,#956~#959 各走 60 秒被停,最后手动 /tp_mate)。
		// 现在开工前人离工地中心 TravelCells 格以上:先 RecedingNav(会自动比晶塔、魔镜、队友),到了 TravelArriveCells 格内再开始一步步盖
		const int TravelCells = 120, TravelArriveCells = 40;
		static int _travelTries;
		// 【长手臂】(主播 11-10:"这个房子也有长手模式,和其他样板房一样")。同 HousePlan:盖的时候开 Concessions.LongArm(30 格),
		// 结束/叫停/全停(Finish)收回。只收自己开的,别人先开着的不动
		static bool _arm;
		static readonly Queue<Step> _queue = new();
		static Step _cur;
		static int _curTicks, _total, _doneSteps, _ox, _oy, _w, _h;
		static uint _deadline, _t0;
		static readonly List<string> _problems = new();
		static string _name = "";
		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Run or Ph.Travel;
		static int SiteCx => _ox + _w / 2;
		static int SiteCy => _oy + _h - 2;
		static float SiteDistCells(Player p) => Vector2.Distance(p.Center, new Vector2(SiteCx * 16f + 8f, SiteCy * 16f + 8f)) / 16f;
		// 这次盖的位置(左上角、宽高),SpawnHouse 盖完找床用
		public static (int x, int y, int w, int h) Area => (_ox, _oy, _w, _h);
		// 正在盖的这块(自动照明别往里插火把;盖完 Finish 标了保护区,那边接着管)
		public static bool InSite(int x, int y) => IsRunning && x >= _ox && x < _ox + _w && y >= _oy && y < _oy + _h;
		public static string PlanJson = "";

		// ---- 模板 ----
		sealed class Tpl
		{
			public string Name; public int W, H;
			public Dictionary<(int x, int y), (int tile, int fx, int fy)> Tiles = new();
			public Dictionary<(int x, int y), int> Walls = new();
			public (int x, int y)? PylonAt;
			public List<((int x0, int y0, int x1, int y1) interior, (int x, int y) assign)> Rooms = new();
		}

		static Tpl Load(string spec, out string why)
		{
			why = "";
			string text;
			try
			{
				if (!string.IsNullOrEmpty(spec) && (spec.Contains('/') || spec.Contains('\\')) && System.IO.File.Exists(spec)) text = System.IO.File.ReadAllText(spec);
				else
				{
					string file = $"Build/Templates/{(string.IsNullOrEmpty(spec) ? DefaultTemplate : spec)}.json";
					var mod = ModLoader.GetMod("AiTerra");
					if (!mod.FileExists(file)) { why = $"没有模板 {file}"; return null; }
					text = Encoding.UTF8.GetString(mod.GetFileBytes(file));
				}
			}
			catch (Exception e) { why = "读模板失败:" + e.Message; return null; }
			try
			{
				using var doc = JsonDocument.Parse(text);
				var r = doc.RootElement;
				var t = new Tpl { Name = r.TryGetProperty("name", out var n) ? n.GetString() : spec };
				var size = r.GetProperty("size");
				t.W = size[0].GetInt32(); t.H = size[1].GetInt32();
				foreach (var e in r.GetProperty("tiles").EnumerateArray())
				{
					int x = e.GetProperty("x").GetInt32(), y = e.GetProperty("y").GetInt32();
					if (e.TryGetProperty("tile", out var tl) && tl.ValueKind == JsonValueKind.Number)
						t.Tiles[(x, y)] = (tl.GetInt32(), e.TryGetProperty("fx", out var fx) ? fx.GetInt32() : -1, e.TryGetProperty("fy", out var fy) ? fy.GetInt32() : -1);
					if (e.TryGetProperty("wall", out var wl) && wl.ValueKind == JsonValueKind.Number && wl.GetInt32() > 0) t.Walls[(x, y)] = wl.GetInt32();
				}
				if (r.TryGetProperty("pylon_slot", out var ps) && ps.TryGetProperty("place_at", out var pa))
					t.PylonAt = (pa[0].GetInt32(), pa[1].GetInt32());
				if (r.TryGetProperty("rooms", out var rooms))
					foreach (var room in rooms.EnumerateArray())
					{
						var i = room.GetProperty("interior"); var a = room.GetProperty("assign_cell");
						t.Rooms.Add(((i[0].GetInt32(), i[1].GetInt32(), i[2].GetInt32(), i[3].GetInt32()), (a[0].GetInt32(), a[1].GetInt32())));
					}
				return t;
			}
			catch (Exception e) { why = "模板格式不对:" + e.Message; return null; }
		}

		// ---- 物品 ----
		static readonly int[] BlockTiles = { TileID.WoodBlock, TileID.Ebonwood, TileID.Pearlwood, TileID.RichMahogany, TileID.Shadewood,
			TileID.BorealWood, TileID.PalmWood, TileID.SpookyWood, TileID.DynastyWood, TileID.GrayBrick, TileID.RedBrick, TileID.StoneSlab,
			// 石块:主播 11-10 手盖的床房地板是石头。不在这里就被当成家具,排在床后面放,床先摆就没地板
			TileID.Stone };

		// 【"方块"认所有普通实心建筑块】(11-19 联机第五天 克 bug 8:身上 60 个粉砖,模板说"方块 要48 身上没有";
		// 以前只认上面 BlockTiles 那十几种木头/灰砖/红砖/石板/石块)。按主播一贯的"背包里有什么实心块就用什么",但别用贵的、别用会出事的:
		//   要:放出来是【实心、不是平台、不是家具/多格物件(tileFrameImportant)】的单格方块;
		//   不要:①会往下掉的(沙、泥沙、雪泥…Sets.Falling);②矿石、宝石这类(Sets.Ore、tileSpelunker 会发光的);
		//         ③会传播的腐化/猩红/神圣块(盖出来的房子 NPC 不住,见 pylon-template 记忆里的"房屋腐化");
		//         ④天然地面:土、泥、灰烬、雪、黏土(主播 11-11:"地面的砖没有全部替换",地板不要原地的土),冰(滑)、弹力块、雨云/雪云(会下雨下雪)、炸药块;
		//         ⑤贵的:物品价值 ≥ 铜矿(value ≥ 500,金砖、陨石砖这类拿矿做的砖不拿来垫房子)
		//   先用谁:普通木头 > 老名单里(各种木头/灰砖/红砖/石板/石块)身上最多的 > 其余身上最多的
		static readonly HashSet<int> NaturalGround = new() { TileID.Dirt, TileID.Mud, TileID.Ash, TileID.SnowBlock, TileID.ClayBlock,
			TileID.IceBlock, TileID.CorruptIce, TileID.HallowedIce, TileID.FleshIce, TileID.BreakableIce,
			TileID.RainCloud, TileID.SnowCloud, TileID.Explosives };
		public static bool IsBuildBlockTile(int tile)
		{
			if (tile < 0 || tile >= TileLoader.TileCount) return false;
			if (!Main.tileSolid[tile] || Main.tileSolidTop[tile] || Main.tileFrameImportant[tile]) return false;
			if (TileID.Sets.Falling[tile] || TileID.Sets.Ore[tile] || Main.tileSpelunker[tile] || Main.tileBouncy[tile]) return false;
			if (TileID.Sets.Corrupt[tile] || TileID.Sets.Crimson[tile] || TileID.Sets.Hallow[tile]) return false;
			return !NaturalGround.Contains(tile);
		}
		public static bool IsBuildBlockItem(Item it) => it != null && !it.IsAir && it.createTile >= 0 && it.createWall <= 0
			&& it.value < 500 && IsBuildBlockTile(it.createTile);
		// 先用谁(小的先):普通木头 0,老名单里的 1,其余 2
		static int BlockRank(Item it) => it.type == ItemID.Wood ? 0 : BlockTiles.Contains(it.createTile) ? 1 : 2;

		// 背包里符合条件、存量最多的那种物品 id;没有 = 0。rank 给了就先比 rank(小的先)再比存量
		static int Pick(Player p, Func<Item, bool> ok, int prefer = 0, Func<Item, int> rank = null)
		{
			var stock = new Dictionary<int, int>();
			var rk = new Dictionary<int, int>();
			for (int i = 0; i < 58; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || !ok(it)) continue;
				stock.TryGetValue(it.type, out int s);
				stock[it.type] = s + it.stack;
				if (rank != null) rk[it.type] = rank(it);
			}
			if (prefer > 0 && stock.ContainsKey(prefer)) return prefer;
			if (stock.Count == 0) return 0;
			return stock.OrderBy(kv => rk.TryGetValue(kv.Key, out int r) ? r : 0).ThenByDescending(kv => kv.Value).First().Key;
		}

		static int Have(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58; i++) if (p.inventory[i] is { IsAir: false } it && it.type == type) n += it.stack;
			return n;
		}

		// 【一类材料】(主播 11-10:"改,混着用")。以前开工时每类只挑一种物品(有普通木的就只认普通木),
		// 13 块木平台 + 10 块红木平台也报"木平台 要20有13"。现在算料按整类加总,每放一格当场再挑:
		// 普通木那种还有就先用它,用完换身上最多的那种
		sealed class Mat
		{
			public Func<Item, bool> Ok;
			public int Prefer;
			public Func<Item, int> Rank;
			public int Now(Player p) => Pick(p, Ok, Prefer, Rank);
			public int Stock(Player p)
			{
				// 魔棒(生命木魔棒、树叶魔棒…,11-26 四树林):魔棒本身不消耗,每放一格扣一个 tileWand 那种弹药(木材)。
				// 按魔棒个数算会是 1,设计稿要 50 格生命木就报缺料;改成按弹药算,同一种弹药只算一次
				int n = 0;
				HashSet<int> ammo = null;
				for (int i = 0; i < 58; i++)
				{
					if (p.inventory[i] is not { IsAir: false } it || !Ok(it)) continue;
					if (it.tileWand > 0) { if ((ammo ??= new HashSet<int>()).Add(it.tileWand)) n += Have(p, it.tileWand); }
					else n += it.stack;
				}
				return n;
			}
		}
		static Mat MatOf(Func<Item, bool> ok, int prefer = 0) => new Mat { Ok = ok, Prefer = prefer };
		static Mat MatFor(int tile) => tile switch
		{
			TileID.Platforms => MatOf(it => it.createTile == TileID.Platforms, ItemID.WoodPlatform),
			TileID.ClosedDoor => MatOf(it => it.createTile == TileID.ClosedDoor, ItemID.WoodenDoor),
			TileID.Chairs => MatOf(it => it.createTile == TileID.Chairs, ItemID.WoodenChair),
			TileID.WorkBenches => MatOf(it => it.createTile == TileID.WorkBenches, ItemID.WorkBench),
			TileID.Tables => MatOf(it => it.createTile == TileID.Tables, ItemID.WoodenTable),
			TileID.Torches => MatOf(it => it.createTile == TileID.Torches, ItemID.Torch),
			// 11-19:认所有普通实心建筑块(IsBuildBlockItem),木头先用、老名单其次
			_ when BlockTiles.Contains(tile) => new Mat { Ok = IsBuildBlockItem, Prefer = ItemID.Wood, Rank = BlockRank },
			_ => MatOf(it => it.createTile == tile),
		};
		static readonly Mat WallMat = MatOf(it => it.createWall > 0 && Main.wallHouse[it.createWall], ItemID.WoodWall);
		// 放一格:当场挑这一类里身上有的
		static string PutMat(Mat m, int x, int y)
		{
			int item = m.Now(Main.LocalPlayer);
			return item <= 0 ? "身上没有了" : Put(item, x, y);
		}

		static bool IsSolidBlock(Tile t) => t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]
			&& !TileID.Sets.Falling[t.TileType] && !Main.tileFrameImportant[t.TileType];

		static bool Matches(int x, int y, int tile)
		{
			var t = Main.tile[x, y];
			// 【模板要方块的格:得是建筑方块、而且是整块】(主播 11-11 看测试:"地面的砖没有全部替换","有一个半砖的话家具也放不了")。
			// 以前只要实心就算对,原地的土、泥、半砖、斜坡都留着:地板不是模板的料,半砖上原版不让放家具。
			// 现在不是 BlockTiles 里那几种、或者是半砖/斜坡,就当不对,清场挖掉重铺。
			// 11-19 联机第五天 克 bug 8("我手动放的几块石头又被模板的清场挖掉了","身上 60 个粉砖它说身上没有"):
			// 改成认所有普通建筑块(IsBuildBlockTile,规则见上):已经是整块建筑块的格不挖、算做好了,放粉砖也算数。
			// 天然的土/泥/沙、矿、腐化块这些照旧当不对,清场挖掉重铺
			if (BlockTiles.Contains(tile)) return IsSolidBlock(t) && IsBuildBlockTile(t.TileType) && !t.IsHalfBlock && t.Slope == SlopeType.Solid;
			// 门被 NPC 推开就是 OpenDoor(还多占旁边一列),一样算门
			if (tile == TileID.ClosedDoor) return t.HasTile && (t.TileType == TileID.ClosedDoor || t.TileType == TileID.OpenDoor);
			return t.HasTile && t.TileType == tile;
		}

		// 火把在这格挂得住吗:后面有墙、左右有整块实心(PlaceSpot.TorchHangs),或者脚下是整块实心/平台
		static bool TorchOk(int x, int y)
		{
			if (!Predicates.InBounds(x, y) || !Predicates.InBounds(x, y + 1)) return false;
			if (PlaceSpot.TorchHangs(x, y) || PlaceSpot.FullSolid(x, y + 1)) return true;
			var b = Main.tile[x, y + 1];
			return b.HasTile && !b.IsActuated && Main.tileSolidTop[b.TileType] && b.TileType == TileID.Platforms;
		}

		// 模板火把位 (fx,fy) 挂不住时换哪格(11-19 克 bug 8):框 (x0..x1, y0..y1) 里离它最近(先同一行、再上下)、空着、
		// 不是模板要放别的东西的、挂得住的格;找不到就还是原格(交给 PlaceAnywhere,它会补支撑)
		static (int x, int y) TorchCell(int fx, int fy, int x0, int y0, int x1, int y1)
		{
			if (TorchOk(fx, fy)) return (fx, fy);
			(int, int) best = (fx, fy); int bestD = int.MaxValue;
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
				{
					if ((x, y) == (fx, fy) || Math.Abs(x - fx) > 6 || Math.Abs(y - fy) > 3) continue;
					if (_plan.Contains((x - _ox, y - _oy))) continue;
					var t = Main.tile[x, y];
					if (t.HasTile && !Main.tileCut[t.TileType]) continue;
					if (!TorchOk(x, y)) continue;
					int d = Math.Abs(x - fx) + Math.Abs(y - fy) * 2;
					if (d < bestD) { bestD = d; best = (x, y); }
				}
			return best;
		}

		// ---- 开工 ----
		// x,y:模板左上角。y 不给就按 x 那一段中间那列的地表放(模板最后一行是地面)。pylon:"auto"/"none"/晶塔名。npcs:分到两间房的 NPC
		public static bool Start(string template, int x, int? y, string pylon, List<string> npcs, bool dry, int seconds, out string why, bool longArm = true)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			var tpl = Load(template, out why);
			if (tpl == null) return false;
			if (IsRunning) Finish("stopped", "重新开始");

			int oy;
			if (y.HasValue) oy = y.Value;
			else
			{
				// 每一列各找地面取中位数。只看中间一列会被一个缺口带偏(11-08 测试:中间那列土梁有个洞,往下找到 40 行下面的地,在那儿挖了 48 格)
				int from = Math.Max(10, (int)(p.Center.Y / 16f) - 60);
				var rows = new List<int>();
				for (int cx = x; cx < x + tpl.W; cx++)
					for (int r = from; r < from + 200 && r < Main.maxTilesY - 10; r++)
					{
						var t = Main.tile[cx, r];
						if (t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !Main.tileFrameImportant[t.TileType]) { rows.Add(r); break; }
					}
				if (rows.Count < tpl.W / 2) { why = $"{x}..{x + tpl.W - 1} 列大半找不到地面,请给 y"; return false; }
				rows.Sort();
				int s = rows[rows.Count / 2];
				oy = s - (tpl.H - 1);
			}
			if (x < 20 || oy < 20 || x + tpl.W >= Main.maxTilesX - 20 || oy + tpl.H >= Main.maxTilesY - 20) { why = "out_of_world"; return false; }
			_ox = x; _oy = oy; _w = tpl.W; _h = tpl.H; _name = tpl.Name;

			// 晶塔:auto = 这里环境对、世界里还没有的第一种。身上没有就【从 NPC 那里买】(主播 11-08:晶塔不要直接进背包,要从 NPC 处买)。
			// 原版 NPC 只卖他自己所在环境的晶塔、而且心情要够好,所以买放在分房之后(分进来的 NPC 带回家,人就在这个环境里)
			TeleportPylonType? pylonType = null;
			string pylonNote = "不放";
			if (tpl.PylonAt is { } pa && !string.Equals(pylon, "none", StringComparison.OrdinalIgnoreCase))
			{
				var at = new Point16(_ox + pa.x, _oy + pa.y);
				if (string.IsNullOrEmpty(pylon) || string.Equals(pylon, "auto", StringComparison.OrdinalIgnoreCase))
				{
					var types = Pylons.TypesAt(at);
					pylonType = types.Where(tp => Pylons.Existing(tp) == null).Select(tp => (TeleportPylonType?)tp).FirstOrDefault();
					if (pylonType == null) pylonNote = types.Count == 0 ? "这里什么晶塔都放不了" : $"这里能放的 {string.Join("、", types.Select(Pylons.Name))} 世界里都已经有了";
				}
				else if (Pylons.ParseType(pylon) is { } want)
				{
					if (!Pylons.BiomeOk(want, at, out string bw)) pylonNote = $"{Pylons.Name(want)} 这里放不了:{bw}";
					else if (Pylons.Existing(want) != null) pylonNote = $"{Pylons.Name(want)} 世界里已经有一座";
					else pylonType = want;
				}
				else pylonNote = $"认不出晶塔 {pylon}";
				if (pylonType is { } pt) pylonNote = Pylons.Name(pt) + (Have(p, Pylons.ItemOf(pt)) > 0 ? "(身上有)" : "(身上没有,盖好分完房找 NPC 买)");
			}

			_problems.Clear();
			_queue.Clear();
			_plan = new HashSet<(int, int)>(tpl.Tiles.Keys);
			_planBlocks = new HashSet<(int, int)>(tpl.Tiles.Where(kv => BlockTiles.Contains(kv.Value.tile) || kv.Value.tile == TileID.Platforms).Select(kv => kv.Key));
			_badStand.Clear();
			// 按类记:同名(两把椅子)合在一起
			var need = new Dictionary<string, (Mat mat, int n)>();
			var lack = new List<string>();
			void Need(Mat mat, int n, string what)
			{
				if (n <= 0) return;
				need[what] = need.TryGetValue(what, out var o) ? (o.mat, o.n + n) : (mat, n);
			}
			int W(int dx) => _ox + dx;
			int H(int dy) => _oy + dy;

			// 1. 清场:要空的格有东西、要平台/家具的格是别的东西 → 挖。从上往下(沙子不塌下来)
			var clear = new List<(int x, int y)>();
			for (int dy = 0; dy < tpl.H; dy++)
				for (int dx = 0; dx < tpl.W; dx++)
				{
					var t = Main.tile[W(dx), H(dy)];
					if (!t.HasTile) continue;
					// 门(开着的门会多占旁边一列)永远不清,不然再跑一次就把 NPC 推开的门挖了
					if (t.TileType is TileID.OpenDoor or TileID.ClosedDoor) continue;
					bool want = tpl.Tiles.TryGetValue((dx, dy), out var wt);
					if (want && Matches(W(dx), H(dy), wt.tile)) continue;
					// 模板最后一行(地面)上本来就是地,不动
					if (!want && dy == tpl.H - 1) continue;
					clear.Add((W(dx), H(dy)));
				}
			foreach (var (cx, cy) in clear)
			{
				int fx = cx, fy = cy;
				_queue.Enqueue(new Step
				{
					Name = $"清({fx},{fy})",
					// force:盖完会标保护区,在自己工地上重跑时清的只是模板里不该有的格(门、模板方块都排除了)
					Begin = () => !Main.tile[fx, fy].HasTile ? "" : Harvest.StartTile(fx, fy, out string w, force: true, noGather: true) ? null : w,
					Busy = () => Harvest.IsRunning,
					Ok = () => !Main.tile[fx, fy].HasTile || tpl.Tiles.TryGetValue((fx - _ox, fy - _oy), out var tt) && Matches(fx, fy, tt.tile),
					Why = () => $"{Harvest.Outcome} {Harvest.Reason}",
					Critical = true,
				});
			}

			// 2. 野生墙:模板要墙的格、房间里面
			var wildCells = new HashSet<(int x, int y)>();
			foreach (var (k, _) in tpl.Walls) wildCells.Add((W(k.x), H(k.y)));
			foreach (var (room, _) in tpl.Rooms)
				for (int dy = room.y0; dy <= room.y1; dy++) for (int dx = room.x0; dx <= room.x1; dx++) wildCells.Add((W(dx), H(dy)));
			int wild = wildCells.Count(c => Main.tile[c.x, c.y].WallType > 0 && !Main.wallHouse[Main.tile[c.x, c.y].WallType]);
			if (wild > 0)
				_queue.Enqueue(new Step
				{
					Name = $"砸野生墙 {wild} 格",
					Begin = () => Hammer.Start(wildCells, out string w) ? null : w,
					Busy = () => Hammer.IsRunning,
					Ok = () => Hammer.Left(wildCells) == 0,
					Why = () => Hammer.Reason,
				});

			// 3. 方块和平台:从下往上、从左往右(上一格的锚是下面刚放的)
			Mat blockMat = MatFor(TileID.WoodBlock), platMat = MatFor(TileID.Platforms);
			int blocks = 0, plats = 0;
			foreach (var kv in tpl.Tiles.Where(kv => BlockTiles.Contains(kv.Value.tile) || kv.Value.tile == TileID.Platforms)
				.OrderByDescending(kv => kv.Key.y).ThenBy(kv => kv.Key.x))
			{
				int fx = W(kv.Key.x), fy = H(kv.Key.y), tile = kv.Value.tile;
				bool plat = tile == TileID.Platforms;
				if (Matches(fx, fy, tile)) continue;
				Mat mat = plat ? platMat : blockMat;
				if (plat) plats++; else blocks++;
				_queue.Enqueue(new Step
				{
					Name = $"{(plat ? "平台" : "方块")}({fx},{fy})",
					Begin = () => Matches(fx, fy, tile) ? "" : PutMat(mat, fx, fy),
					Busy = PutBusy,
					Ok = () => Matches(fx, fy, tile),
					Why = () => $"{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}",
					Critical = true,
				});
			}
			Need(blockMat, blocks, "方块(木材/石块/各种砖等普通实心块,不用沙土、矿、腐化块和贵的)");
			Need(platMat, plats, "平台(任意木)");

			// 4. 墙
			var wallCells = tpl.Walls.Keys.Select(k => (W(k.x), H(k.y))).Where(c => !Main.wallHouse[Main.tile[c.Item1, c.Item2].WallType] || Main.tile[c.Item1, c.Item2].WallType == 0).ToList();
			// 【墙按房间分组】PlaceWalls 人不动,够不着的格按住跳着放(那是给"先站到房间桌子上"的用法)。
			// 一次给它两间房 79 格,人站一处,另一间每格跳 4 秒才跳过,60 秒铺 13 格(11-08 主播:"这个建造为什么一直在跳跃")。
			// 现在每间房一组(房外的墙每 7 列一组),先站到那组中间最下一行的地板上,整组都够得着了再铺
			Need(WallMat, wallCells.Count, "住房墙(任意)");
			var wallGroups = new List<List<(int, int)>>();
			foreach (var (room, _) in tpl.Rooms)
				wallGroups.Add(wallCells.Where(c => c.Item1 - _ox >= room.x0 && c.Item1 - _ox <= room.x1 && c.Item2 - _oy >= room.y0 && c.Item2 - _oy <= room.y1).ToList());
			var restWalls = wallCells.Where(c => !wallGroups.Any(g => g.Contains(c))).OrderBy(c => c.Item1).ToList();
			while (restWalls.Count > 0)
			{
				int x0 = restWalls[0].Item1;
				wallGroups.Add(restWalls.Where(c => c.Item1 < x0 + 7).ToList());
				restWalls.RemoveAll(c => c.Item1 < x0 + 7);
			}
			foreach (var grp in wallGroups.Where(g => g.Count > 0))
			{
				var g = grp.OrderBy(c => c.Item2).ThenBy(c => c.Item1).ToList();
				_queue.Enqueue(new Step
				{
					Name = $"墙 {g.Count} 格 x{g.Min(c => c.Item1)}..{g.Max(c => c.Item1)}",
					Begin = () =>
					{
						var left = g.Where(c => Main.tile[c.Item1, c.Item2].WallType == 0).ToList();
						if (left.Count == 0) return "";
						if (left.Any(c => Far(c.Item1, c.Item2)) && StartApproachWalls(left)) return null;
						// 混着用:这一趟只铺当前这种墙够铺的格数,铺完 Left 变少算进展,再挑下一种接着铺
						var pw = Main.LocalPlayer;
						int wi = WallMat.Now(pw);
						if (wi <= 0) return "身上没有住房墙了";
						var batch = left.Take(Math.Max(1, Have(pw, wi))).ToList();
						return PlaceWalls.Start(wi.ToString(), batch, out string w) ? null : w;
					},
					Left = () => g.Count(c => !Main.wallHouse[Main.tile[c.Item1, c.Item2].WallType]),
					Busy = () => PlaceWalls.IsRunning || Approaching,
					Ok = () => g.All(c => Main.wallHouse[Main.tile[c.Item1, c.Item2].WallType]),
					Why = () => $"{PlaceWalls.Outcome} 还缺 {g.Count(c => !Main.wallHouse[Main.tile[c.Item1, c.Item2].WallType])} 格",
				});
			}

			// 5. 家具:同一种、连在一起的格按 TileObjectData 的宽高切成一件件,光标对 左上角+origin
			var furn = new List<(int tile, int x0, int y0, int cx, int cy, int w, int h)>();
			var seen = new HashSet<(int, int)>();
			foreach (var kv in tpl.Tiles.OrderBy(kv => kv.Key.y).ThenBy(kv => kv.Key.x))
			{
				int tile = kv.Value.tile;
				if (BlockTiles.Contains(tile) || tile == TileID.Platforms || tile == TileID.Torches || tile == TileID.TeleportationPylon || seen.Contains(kv.Key)) continue;
				var data = TileObjectData.GetTileData(tile, 0);
				int fw = data?.Width ?? 1, fh = data?.Height ?? 1;
				for (int a = 0; a < fw; a++) for (int b = 0; b < fh; b++) seen.Add((kv.Key.x + a, kv.Key.y + b));
				int ox = data?.Origin.X ?? 0, oyy = data?.Origin.Y ?? 0;
				furn.Add((tile, W(kv.Key.x), H(kv.Key.y), W(kv.Key.x) + ox, H(kv.Key.y) + oyy, fw, fh));
			}
			// 门先放(要上下都是方块),再工作台、椅子
			foreach (var f in furn.OrderBy(f => f.tile == TileID.ClosedDoor ? 0 : f.tile == TileID.WorkBenches ? 1 : 2))
			{
				Mat fmat = MatFor(f.tile);
				var ff = f;
				bool Placed() => Matches(ff.x0, ff.y0, ff.tile);
				// 【家具位上的施工垫先挖掉】(11-19 MPTest 实测:盖门上方的墙柱时 PlaceAnywhere 拿门位当垫脚接链放了粉砖,
				// 下面"清施工垫"那步特意不碰门和家具的格,4 扇门全报"已经有别的东西(tile 44)"放不上)。
				// 家具占的格里有实心方块/别的东西(不是这件家具本身)就先挖,一格一格算进展(Left)
				List<(int x, int y)> Blockers()
				{
					var list = new List<(int, int)>();
					for (int a = 0; a < ff.w; a++)
						for (int b = 0; b < ff.h; b++)
						{
							var t = Main.tile[ff.x0 + a, ff.y0 + b];
							if (t.HasTile && t.TileType != ff.tile && !Main.tileCut[t.TileType]) list.Add((ff.x0 + a, ff.y0 + b));
						}
					return list;
				}
				// 已经摆好的不算料(11-08 重跑时摆好的工作台、椅子也报"身上没有")
				if (!Placed()) Need(fmat, 1, TileName(f.tile));
				_queue.Enqueue(new Step
				{
					Name = $"{TileName(f.tile)}({f.x0},{f.y0})",
					Begin = () =>
					{
						if (Placed()) return "";
						var blk = Blockers();
						if (blk.Count > 0)
						{
							var (bx, by) = blk[0];
							DiagLog.Write($"{Log} {TileName(ff.tile)}({ff.x0},{ff.y0}) 的位置上有 ({bx},{by}) type={Main.tile[bx, by].TileType}(施工垫之类),先挖掉");
							return Harvest.StartTile(bx, by, out string bw, force: true, noGather: true) ? null : bw;
						}
						return PutMat(fmat, ff.cx, ff.cy);
					},
					Busy = () => PutBusy() || Harvest.IsRunning,
					Ok = Placed,
					Left = () => Placed() ? 0 : Blockers().Count + 1,
					Why = () => $"{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}",
				});
			}

			// 6. 火把(墙铺完才有锚)
			// 【火把位挂不住就换旁边能挂的格】(11-19 联机第五天 克 bug 8:右间火把 NoFooting(3176,464),克手动补的)。
			// 那次其实后面有墙,卡在 PlaceAnywhere/PlaceSpot 只认"底下支撑"(两处都修了);这里再兜一层:模板那格开工时
			// 后面没墙(墙那步没铺完/被叫停)、左右下也没有整块实心,就在同一间房里(不在房里就上下左右 3 格内)
			// 找最近一个空着、不是模板要放东西的、挂得住的格放,日志和 problems 写清换到了哪
			Mat torchMat = MatFor(TileID.Torches);
			foreach (var kv in tpl.Tiles.Where(kv => kv.Value.tile == TileID.Torches))
			{
				int fx = W(kv.Key.x), fy = H(kv.Key.y);
				var rooms = tpl.Rooms.Select(r => r.interior).Where(i => kv.Key.x >= i.x0 && kv.Key.x <= i.x1 && kv.Key.y >= i.y0 && kv.Key.y <= i.y1).ToList();
				// 能换去的范围(世界坐标):在房里 = 那间房的里面;不在房里 = 模板范围内、去掉地板和地面两行
				int ax0 = rooms.Count > 0 ? W(rooms[0].x0) : _ox, ax1 = rooms.Count > 0 ? W(rooms[0].x1) : _ox + _w - 1;
				int ay0 = rooms.Count > 0 ? H(rooms[0].y0) : _oy + 1, ay1 = rooms.Count > 0 ? H(rooms[0].y1) : _oy + _h - 3;
				(int x, int y)? alt = null;
				bool Placed() => Matches(fx, fy, TileID.Torches) || alt is { } a && Matches(a.x, a.y, TileID.Torches);
				if (!Matches(fx, fy, TileID.Torches)) Need(torchMat, 1, "火把");
				_queue.Enqueue(new Step
				{
					Name = $"火把({fx},{fy})",
					Begin = () =>
					{
						if (Placed()) return "";
						var (tx, ty) = TorchCell(fx, fy, ax0, ay0, ax1, ay1);
						if ((tx, ty) != (fx, fy) && alt == null)
						{
							alt = (tx, ty);
							DiagLog.Write($"{Log} 火把位 ({fx},{fy}) 挂不住(后面没墙、左右下没整块实心),改放 ({tx},{ty})");
						}
						return PutMat(torchMat, tx, ty);
					},
					Busy = PutBusy,
					Ok = Placed,
					Why = () => $"{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}",
				});
			}

			// 6.5 清掉施工垫的方块:PlaceAnywhere/解卡栈找不到站位时会就地垫土、沙当落脚点,用完不拆
			// (11-08 测试:右间里留了一根三格高的土沙柱子,导航站不进屋,停在房顶)。模板里该空的格上有实心方块(不碰门和家具)就挖掉
			List<(int x, int y)> Scaffold()
			{
				var list = new List<(int, int)>();
				for (int dy = 0; dy < tpl.H - 1; dy++)
					for (int dx = 0; dx < tpl.W; dx++)
					{
						if (tpl.Tiles.ContainsKey((dx, dy))) continue;
						var t = Main.tile[W(dx), H(dy)];
						if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !Main.tileFrameImportant[t.TileType]) list.Add((W(dx), H(dy)));
					}
				return list;
			}
			_queue.Enqueue(new Step
			{
				Name = "清施工垫的方块",
				Begin = () =>
				{
					var left = Scaffold();
					if (left.Count == 0) return "";
					var (cx, cy) = left[0];
					DiagLog.Write($"{Log} 清施工垫的 ({cx},{cy}) type={Main.tile[cx, cy].TileType},还剩 {left.Count} 格");
					return Harvest.StartTile(cx, cy, out string w, force: true, noGather: true) ? null : w;
				},
				Busy = () => Harvest.IsRunning,
				Ok = () => Scaffold().Count == 0,
				Left = () => Scaffold().Count,
				Why = () => $"还剩 {Scaffold().Count} 格:{Harvest.Outcome} {Harvest.Reason}",
			});

			// 7. 分房(带回家:买晶塔要他人在这个环境里)
			for (int i = 0; i < tpl.Rooms.Count && npcs != null && i < npcs.Count; i++)
			{
				string who = npcs[i];
				if (string.IsNullOrWhiteSpace(who)) continue;
				int ax = W(tpl.Rooms[i].assign.x), ay = H(tpl.Rooms[i].assign.y);
				string res = "";
				_queue.Enqueue(new Step
				{
					Name = $"分房 {who} → ({ax},{ay})",
					Begin = () => { var (st, body) = NpcHousing.Assign(who, ax, ay, true, false); res = body; return st == 200 && body.Contains("\"ok\":true") ? "" : body; },
					Busy = () => false,
					Ok = () => res.Contains("\"ok\":true"),
					Why = () => res,
				});
			}

			// 8. 晶塔:身上没有先找 NPC 买(PylonBuy:挑心情够好、所在环境卖这种塔的 NPC,走过去开店买),买到再放
			if (pylonType is { } ptype && tpl.PylonAt is { } pAt)
			{
				int fx = W(pAt.x), fy = H(pAt.y), item = Pylons.ItemOf(ptype);
				string pname = Pylons.Name(ptype);
				_queue.Enqueue(new Step
				{
					Name = $"买{pname}",
					Begin = () => Have(Main.LocalPlayer, item) > 0 || Matches(fx, fy, TileID.TeleportationPylon) ? "" : PylonBuy.Start(pname, out string w) ? null : w,
					Busy = () => PylonBuy.IsRunning,
					Ok = () => Have(Main.LocalPlayer, item) > 0 || Matches(fx, fy, TileID.TeleportationPylon),
					Why = () => $"{PylonBuy.Outcome} {PylonBuy.Reason}",
				});
				_queue.Enqueue(new Step
				{
					Name = $"放{pname}({fx},{fy})",
					Begin = () => Matches(fx, fy, TileID.TeleportationPylon) ? "" : Have(Main.LocalPlayer, item) <= 0 ? $"没买到{pname}" : Put(item, fx, fy),
					Busy = PutBusy,
					Ok = () => Matches(fx, fy, TileID.TeleportationPylon),
					Why = () => $"{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}",
				});
			}

			// 材料够不够
			var p0 = p;
			foreach (var (what, (mat, n)) in need)
			{
				int have = mat.Stock(p0);
				if (have < n) lack.Add(have == 0 ? $"{what} 要{n}身上没有" : $"{what} 要{n}有{have}");
			}

			_total = _queue.Count;
			PlanJson = "{\"template\":\"" + J(tpl.Name) + "\",\"top_left\":[" + _ox + "," + _oy + "],\"size\":[" + _w + "," + _h + "]"
				+ ",\"clear\":" + clear.Count + ",\"wild_walls\":" + wild + ",\"blocks\":" + blocks + ",\"platforms\":" + plats + ",\"walls\":" + wallCells.Count
				+ ",\"furniture\":" + furn.Count + ",\"pylon\":\"" + J(pylonNote) + "\",\"steps\":" + _total
				+ ",\"missing\":[" + string.Join(",", lack.Select(s => "\"" + J(s) + "\"")) + "]}";
			DiagLog.Write($"{Log} 计划 {tpl.Name} 左上({_ox},{_oy}) 清{clear.Count} 野生墙{wild} 方块{blocks} 平台{plats} 墙{wallCells.Count} 家具{furn.Count} 晶塔:{pylonNote} 共{_total}步"
				+ (lack.Count > 0 ? " 缺:" + string.Join(";", lack) : ""));
			if (dry) { Outcome = "planned"; Reason = ""; _queue.Clear(); return true; }
			if (lack.Count > 0) { why = "材料不够:" + string.Join(";", lack); _queue.Clear(); return false; }

			_doneSteps = 0;
			_cur = null;
			if (longArm && !Concessions.LongArmOn) { Concessions.LongArmBegin(); _arm = true; }
			_t0 = Main.GameUpdateCount;
			_deadline = Main.GameUpdateCount + (uint)(Math.Clamp(seconds <= 0 ? 900 : seconds, 60, 3600) * 60);
			Outcome = "running";
			Reason = "";
			_ph = Ph.Run;
			_travelTries = 0;
			if (SiteDistCells(p) > TravelCells)
			{
				_ph = Ph.Travel; _travelTries = 1;
				RecedingNav.Start(SiteCx, SiteCy, RecedingNav.Mode.Stand);
				DiagLog.Write($"{Log} 离工地 {SiteDistCells(p):0} 格,先走过去(统一远路:会比晶塔/魔镜/传队友)到 ({SiteCx},{SiteCy})");
			}
			return true;
		}

		static string TileName(int tile) => tile switch
		{
			TileID.ClosedDoor => "门",
			TileID.Chairs => "椅子",
			TileID.WorkBenches => "工作台",
			TileID.Tables => "桌子",
			TileID.Beds => "床",
			_ => $"tile{tile}",
		};

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why);
		}

		static void StopPrimitives()
		{
			if (Approaching) NavRunner.Cancel();
			if (_ph == Ph.Travel && RecedingNav.Active) RecedingNav.Stop();
			_approachJob = 0; _approached = false;
			if (Harvest.IsRunning) Harvest.Stop("模板盖房结束");
			if (PlaceAnywhere.IsRunning) PlaceAnywhere.Stop();
			if (PlaceWalls.IsRunning) PlaceWalls.Stop();
			if (PylonBuy.IsRunning) PylonBuy.Stop("模板盖房结束");
			Hammer.Stop();
			Shaper.Stop();
			Scraper.Stop();
			Painter.Stop();
		}

		static void ArmOff()
		{
			if (!_arm) return;
			_arm = false;
			Concessions.LongArmEnd();
		}

		static void Finish(string outcome, string reason)
		{
			StopPrimitives();
			ArmOff();
			DesignRelease();   // 照设计稿盖时借过的东西还回去(换到弹药栏的漆、喷漆器开关、强制的家具朝向),见 DesignBuild.cs
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			_cur = null;
			_queue.Clear();
			// 盖完(哪怕缺点东西)都标保护区:寻路、/mine_tile 不再挖这栋
			if (outcome == "done") Blueprints.Mark(_ox, _oy, _ox + _w - 1, _oy + _h - 2);
			DiagLog.Write($"{Log} 结束 {outcome} {reason} {_doneSteps}/{_total} 步 用时{(Main.GameUpdateCount - _t0) / 60}秒" + (_problems.Count > 0 ? " 问题:" + string.Join(";", _problems) : ""));
		}

		// 在 SetControls 链里调,和 HousePlan 一样只编排;砸墙那一步(Hammer)自己按键
		public static void Tick()
		{
			Hammer.Tick();
			Shaper.Tick();
			Scraper.Tick();
			Painter.Tick();
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			if (Main.GameUpdateCount >= _deadline) { Finish("stopped", "time_up"); return; }
			if (_ph == Ph.Travel)
			{
				if (RecedingNav.Active) return;
				float d = SiteDistCells(p);
				if (d > TravelArriveCells && _travelTries < 2)
				{
					_travelTries++;
					RecedingNav.Start(SiteCx, SiteCy, RecedingNav.Mode.Stand);
					DiagLog.Write($"{Log} 去工地那趟停了,还差 {d:0} 格,再走一次");
					return;
				}
				DiagLog.Write(d > TravelArriveCells ? $"{Log} 去工地走了两趟还差 {d:0} 格,就从这里开始(每步自己走近)" : $"{Log} 到工地了(离中心 {d:0} 格),开始盖");
				_ph = Ph.Run;
				return;
			}

			if (_cur != null)
			{
				if (_cur.Busy())
				{
					if (++_curTicks > StepTicks) { StopPrimitives(); DiagLog.Write($"{Log} {_cur.Name} 超过 {StepTicks / 60} 秒,停下这一步"); }
					else return;
				}
				if (_cur.Ok()) { _doneSteps++; _cur = null; if (_approached) { _approached = false; NoteApproach(); } }
				else if (_approached) { _approached = false; NoteApproach(); BeginCur(); return; }
				else if (_cur.Left != null && _cur.Left() < _cur.LastLeft) { _cur.LastLeft = _cur.Left(); BeginCur(); return; }
				else if (++_cur.Tries < MaxTries)
				{
					DiagLog.Write($"{Log} {_cur.Name} 没成({_cur.Why()}),第 {_cur.Tries + 1} 次");
					BeginCur();
					return;
				}
				else
				{
					string w = $"{_cur.Name}:{_cur.Why()}";
					_problems.Add(w);
					DiagLog.Write($"{Log} {w} 试了 {MaxTries} 次不成");
					if (_cur.Critical) { Finish("failed", w); return; }
					_doneSteps++;
					_cur = null;
				}
			}
			if (_queue.Count == 0) { Finish("done", _problems.Count > 0 ? $"有 {_problems.Count} 处没弄好" : ""); return; }
			_cur = _queue.Dequeue();
			BeginCur();
		}

		static void BeginCur()
		{
			_curTicks = 0;
			if (_cur.Left != null && _cur.LastLeft == int.MaxValue) _cur.LastLeft = _cur.Left();
			string r = _cur.Begin();
			if (r == null) { DiagLog.Write($"{Log} {_doneSteps + 1}/{_total} {_cur.Name}"); return; }
			if (r.Length == 0) return;   // 本来就好了,下一帧 Ok 通过
			// 开不了:按没成算,走重试
			DiagLog.Write($"{Log} {_cur.Name} 开不了:{r}");
			_cur.Why = () => r;
		}

		static string J(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"template\":\"").Append(J(_name)).Append('"')
			  .Append(",\"top_left\":[").Append(_ox).Append(',').Append(_oy).Append(']')
			  .Append(",\"step\":\"").Append(J(_cur?.Name ?? "")).Append('"')
			  .Append(",\"steps_done\":").Append(_doneSteps).Append(",\"steps\":").Append(_total)
			  .Append(",\"seconds\":").Append(_ph == Ph.Idle ? 0 : (Main.GameUpdateCount - _t0) / 60)
			  .Append(",\"problems\":[").Append(string.Join(",", _problems.Select(s => "\"" + J(s) + "\""))).Append(']')
			  .Append(",\"plan\":").Append(PlanJson.Length > 0 ? PlanJson : "null")
			  .Append(",\"reason\":\"").Append(J(Reason)).Append("\"}");
			return sb.ToString();
		}

		// ---- 砸野生墙 ----
		// 每次挑现在砸得动(原版 CanPlayerSmashWall)、离人最近的一格;够不着先导航走近;按住锤子直到那格没墙。
		// 有怪(Combat 有目标)就松手让给打怪
		static class Hammer
		{
			static HashSet<(int x, int y)> _cells;
			static (int x, int y) _at = (-1, -1);
			static int _ticks, _job, _fails;
			static bool _holding, _seed;
			public static bool IsRunning;
			public static string Reason = "";

			public static int Left(HashSet<(int x, int y)> cells) => cells.Count(c => Wild(c.x, c.y));
			// 要砸哪些墙:默认只砸野生墙。照设计稿盖时(11-26)连"不是设计稿要的那种住房墙"也砸了换,由它给 _need 来判
			static Func<int, int, bool> _need;
			public static void ClearNeed() => _need = null;
			static bool Wild(int x, int y)
			{
				int w = Main.tile[x, y].WallType;
				return w > 0 && (_need != null ? _need(x, y) : !Main.wallHouse[w]);
			}

			static bool Smashable(int x, int y)
			{
				if (!Wild(x, y)) return false;
				if (Main.wallHouse[Main.tile[x, y].WallType]) return true;   // 住房墙原版随时能砸(Player.CanPlayerSmashWall)
				for (int a = x - 1; a <= x + 1; a++)
					for (int b = y - 1; b <= y + 1; b++)
					{
						int w = Main.tile[a, b].WallType;
						if (w == 0 || Main.wallHouse[w]) return true;
					}
				return false;
			}

			public static bool Start(HashSet<(int x, int y)> cells, out string why, Func<int, int, bool> need = null)
			{
				why = "";
				var p = Main.LocalPlayer;
				_need = need;
				if (HammerSlot(p) < 0) { why = "身上没有锤子(砸墙要锤子)"; return false; }
				_cells = cells; _at = (-1, -1); _ticks = 0; _job = 0; _fails = 0; Reason = "";
				IsRunning = true;
				return true;
			}

			public static void Stop()
			{
				if (!IsRunning) return;
				IsRunning = false;
				Release();
				if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
				_job = 0;
			}

			static void Release()
			{
				if (_holding && Main.LocalPlayer is { } p) p.controlUseItem = false;
				_holding = false;
				AxisLock.Release(Owner);
			}

			static int HammerSlot(Player p)
			{
				int best = -1, power = 0;
				for (int i = 0; i < 50; i++)
				{
					var it = p.inventory[i];
					if (it != null && !it.IsAir && it.hammer > power) { power = it.hammer; best = i; }
				}
				return best;
			}

			// 原版 IsTargetTileInItemRange(blockRange 0)
			static bool InRange(Player p, Item it, int x, int y)
			{
				int rx = Player.tileRangeX + it.tileBoost, ry = Player.tileRangeY + it.tileBoost;
				return p.position.X / 16f - rx <= x && (p.position.X + p.width) / 16f + rx - 1f >= x
					&& p.position.Y / 16f - ry <= y && (p.position.Y + p.height) / 16f + ry - 2f >= y;
			}

			public static void Tick()
			{
				if (!IsRunning) return;
				var p = Main.LocalPlayer;
				if (p == null || !p.active || p.dead) { Stop(); return; }
				if (Left(_cells) == 0) { Reason = ""; Stop(); return; }
				int slot = HammerSlot(p);
				if (slot < 0) { Reason = "锤子不见了"; Stop(); return; }

				// 在走:等导航
				if (_job != 0)
				{
					if (NavRunner.IsActive && NavRunner.CurrentId == _job) return;
					var st = NavRunner.StateOf(_job);
					_job = 0;
					if (st is not { State: "arrived" } && ++_fails > 6) { Reason = $"走不到要砸的墙边:{st?.State} {st?.Reason}"; Stop(); return; }
				}

				if (_at.x < 0 || !Wild(_at.x, _at.y))
				{
					_ticks = 0;
					var cand = _cells.Where(c => Smashable(c.x, c.y)).OrderBy(c => Vector2.DistanceSquared(p.Center, new Vector2(c.x * 16 + 8, c.y * 16 + 8))).ToList();
					_seed = false;
					if (cand.Count == 0)
					{
						// 【强制开个口子】(主播 11-10:"所有的模板都不会拆除背景墙,可以强制拆除吗,原版要和空气墙接触才能拆")。
						// 地下整片都是野生墙时没有一格砸得动。挑最近的一格,锤子挥下去那一帧直接 KillWall 当口子,
						// 旁边的就挨着空墙了,接下来照原版规则一格一格砸
						cand = _cells.Where(c => Wild(c.x, c.y)).OrderBy(c => Vector2.DistanceSquared(p.Center, new Vector2(c.x * 16 + 8, c.y * 16 + 8))).ToList();
						if (cand.Count == 0) { Reason = ""; Stop(); return; }
						_seed = true;
						DiagLog.Write($"{Log} 剩下 {cand.Count} 格野生墙四周也都是野生墙,原版砸不动,强制拆 ({cand[0].x},{cand[0].y}) 开个口子");
					}
					_at = cand[0];
				}
				var item = p.inventory[slot];
				if (!InRange(p, item, _at.x, _at.y))
				{
					Release();
					_job = NavRunner.ReserveId();
					NavRunner.Go(_job, new NearestStand(new TilePos(_at.x, _at.y + 1), 3));
					return;
				}
				if (Combat.Enabled && AgentPermissions.Attack && Combat.HasTarget(p)) { Release(); return; }
				if (p.itemAnimation > 0 && p.HeldItem?.hammer <= 0) return;
				if (!AxisLock.Has(Owner, Ax.Use))
				{
					string holder = AxisLock.Held(Ax.Use);
					if (holder is "combat") AxisLock.Release(holder);
					if (!AxisLock.Take(Owner, Ax.Use, () => IsRunning)) return;
				}
				int hb = PlaceAction.HomeSlot(slot);
				p.selectedItem = hb;
				Cursor.AimTile(_at.x, _at.y);
				p.controlUseItem = true;
				_holding = true;
				// 口子那格:锤子真挥起来了(动画在走、手上是锤子)就直接拆掉
				if (_seed && p.itemAnimation > 0 && p.HeldItem?.hammer > 0 && Wild(_at.x, _at.y))
				{
					WorldGen.KillWall(_at.x, _at.y);
					if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.TileManipulation, -1, -1, null, 2, _at.x, _at.y);
					_seed = false;
					_at = (-1, -1);
					return;
				}
				if (++_ticks > HammerTicks)
				{
					DiagLog.Write($"{Log} 墙({_at.x},{_at.y}) wall={Main.tile[_at.x, _at.y].WallType} 砸 {HammerTicks} 帧没掉,换一格");
					_cells.Remove(_at);
					_at = (-1, -1);
				}
			}
		}
	}
}
