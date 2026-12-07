using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra;

// 【两个人当面交易】(11-12 主播:"两个人站在相隔大约 4 格的平地互相扔东西,只调一个接口,自己找到或挖出一块平地")。
// 给的一方:POST /give {"item":"木材"|"9", "count":50, "to":"角色名"(可省=最近的队友)}
//   1 找地方 在收的一方附近找一个 8 格宽 3 格高的空腔(主播定):8 列脚下同一行都是地、3 行都空(草花树苗算空)、没液体;两人站左右两端(第 2 列、第 7 列),离谁近谁站哪头
//   2 挖空腔 附近没有:走到收的一方身边,以它脚下那一行为地面挖一个 8×3,地板缺的补方块,再找一次
//   3 约人   通过服务器给收的一方发请求(站哪一格、给什么、给多少);自己走到自己那一格
//   4 扔     两人都站好:把东西扔到对方脚前,等对方回"捡到了"(最多 10 秒)
// 收的一方(AI 客户端,AiClient 开着):收到请求时手上没活就自动走过去站好、捡、回报;
//   在忙(有任务在跑、在寻路)就回"忙,在做 xxx",给的一方结束并把原因报给自己的 agent。
// 两边都推 task_done(给的 task=give,收的 task=receive),收的一方开头还有 trade_request 事件。
// 11-28 起:点名 /give 的东西收藏格也给(先给没收藏的),{"keep_favorited":true} 才不动收藏格;自动补给(StartMany)照旧不给收藏的。
// 两边交易期间临时关飞行坐骑模式、骑着扫帚/UFO/猪鲨/海盗船先下来,交易完恢复(见 PauseBroom/OffBroom)。
public class GiveJob : ModSystem
{
	public const byte Req = 204, Ack = 205;

	public static string Outcome = "idle";   // idle running done failed stopped
	public static string Reason = "";
	public static bool IsRunning => Outcome == "running";

	// 收的一方
	public static string RecvOutcome = "idle";
	public static string RecvReason = "";
	public static bool RecvRunning => RecvOutcome == "running";
	// 正在收的那一种(没在收 = 0)。自动拾取对它放行(刚 /drop 过同种也照收,LootPickup.Blocks)
	public static int RecvType => RecvRunning ? _rType : 0;
	// 12-02 K20:没写 to 时这一单选了谁、为什么(/give 回包写)
	public static string PickNote = "";

	// 交易区(11-12 主播定):8 格宽 × 3 格高的空腔,地板同一行,两人站左右两端(第 2 列和第 7 列)
	const int Width = 8, Height = 3;
	// 两人站第 3 列和第 6 列,隔 3 格(11-12 主播:原来第 2、7 列站得太远,互相靠近 2 格)
	const int Gap = Width - 5;
	const int SearchCols = 30, SearchRows = 12;
	const int MaxNavTries = 5;
	const int MaxFrames = 60 * 180;
	const int RenavFrames = 60 * 4;
	const int ReadyWaitFrames = 60 * 90;
	const int ConfirmFrames = 60 * 10;
	const int NoReplyFrames = 60 * 5, TpFarCells = 60;   // 11-27 集成:多久没回话算真人;离多远先传送
	static bool _humanMate, _tpTried, _tpOk;
	static int _reqFrame = -1;

	enum Ph { Idle, Find, Dig, Walk, WaitMate, Throw, Confirm, Drop, WaitRoom }
	static Ph _ph = Ph.Idle;
	static int _mate = -1, _type, _count, _given, _frames, _phFrames, _navFrame, _id, _nextId = 1;
	static int _col = -1, _row = -1, _mateCol = -1;   // _col 给的一方站的列,_mateCol 收的一方站的列(空腔两端,离谁近谁站哪头)
	static int _navTries;
	static int _digC, _digY;   // 挖的空腔:左端列、脚站的行
	static bool _mateReady, _dug;
	static string _itemName = "", _mateState = "";

	// 收的一方的状态
	static int _rFrom = -1, _rId, _rCol, _rRow, _rType, _rCount, _rStart, _rFrames, _rNavFrame;
	static bool _rReadySent;

	// 12-02 bug 4:对方背包满(给的一方)/我背包满有人要给我(收的一方)都是要紧事件
	public override void OnModLoad()
	{
		lock (EventBus.Urgent) { EventBus.Urgent.Add("teammate_bag_full"); EventBus.Urgent.Add("trade_bag_full"); }
	}

	public override void OnWorldUnload()
	{
		Outcome = "idle"; RecvOutcome = "idle"; _ph = Ph.Idle; _mate = -1; _rFrom = -1; _gifts.Clear(); _queue.Clear(); _queueWait = 0;
		if (_broomPaused) { _broomPaused = false; global::AiTerra.Nav.Game.NavSnapshot.UseBroom = true; }
	}

	// ───────── 公用 ─────────

	// 身上有几个。fav=false 不算收藏格(自动补给用);fav=true 收藏的也算(点名 /give、核对数量、收的一方数捡到几个)
	static int Have(Player p, int type, bool fav) => PackScan.Count(p, type, favorites: fav);

	// 这一单收藏格给不给(11-28 修 11-27 鱼 bug 3 / 克 18:泰拉棱镜、夜明锭收藏了,/give 一律"身上没有 XXX(收藏的不算)",
	// 最后主播手动帮着扔)。点名 /give 默认给(先给没收藏的,不够再动收藏的);{"keep_favorited":true} 不给;自动补给(StartMany)不给
	static bool _fav;
	static string FavNote => _fav ? "" : ",收藏的不算";

	// ───────── 飞行坐骑模式(11-28 修 11-27 克 bug 5) ─────────
	// 11-27:/broom_mode 开着时两边都骑着扫帚/UFO/猪鲨坐骑悬停,Arrive 要"脚踩地(velocity.Y==0)才算站好",
	// 悬停坐骑永远站不稳:收的一方 SettleAt 每 300 帧超时重来(鱼日志 296320~301437 一直 [settle] start),
	// 给的一方也站不到交易位,只好关了 broom 再给。现在交易期间临时关模式(BroomRide/寻路就不会再骑上去),
	// 骑着的先下来,交易完(两边都结束)恢复
	static bool _broomPaused;

	static void PauseBroom()
	{
		if (!global::AiTerra.Nav.Game.NavSnapshot.UseBroom) return;
		global::AiTerra.Nav.Game.NavSnapshot.UseBroom = false;
		_broomPaused = true;
		DiagLog.Write("[trade] 交易期间临时关飞行坐骑模式(/broom_mode),交易完恢复");
	}

	static void ResumeBroom()
	{
		if (!_broomPaused || IsRunning || RecvRunning) return;
		_broomPaused = false;
		global::AiTerra.Nav.Game.NavSnapshot.UseBroom = true;
		DiagLog.Write("[trade] 交易结束,飞行坐骑模式恢复");
	}

	// 骑着扫帚/UFO/猪鲨坐骑/海盗船就下来。站在地上直接下;悬在空中、脚下 20 格内有地、中间没岩浆也下
	// (下完把 fallStart 重置成现在这一行:原版摔伤从 fallStart 算,掉 25 格以内不掉血)。返回 true = 没骑这类坐骑了
	static bool OffBroom(Player p)
	{
		if (!p.mount.Active || !global::AiTerra.Nav.Game.NavSnapshot.IsBroomType(p.mount.Type)) return true;
		if (p.velocity.Y != 0f && !GroundBelow(p, 20)) return false;
		int mt = p.mount.Type;
		p.mount.Dismount(p);
		p.fallStart = (int)(p.position.Y / 16f);
		DiagLog.Write($"[trade] 交易要站稳:下{(global::AiTerra.Nav.Game.NavSnapshot.BroomName(mt))} 人({Col(p)},{Feet(p)})");
		return !p.mount.Active;
	}

	// 脚下 rows 行内有没有能落脚的地。逐行往下、每行从左到右看身子压着的几列:
	// 先碰到出界或岩浆就算没有(不往岩浆上下坐骑),先碰到实心块/平台就算有
	static bool GroundBelow(Player p, int rows)
	{
		var (left, right) = Predicates.BodyCols(p);
		int feet = (int)((p.position.Y + p.height) / 16f);
		for (int row = feet, stop = feet + rows; row < stop; row++)
			for (int col = left; col <= right; col++)
			{
				if (!Predicates.InBounds(col, row) || Predicates.IsLava(col, row)) return false;
				if (Predicates.IsGround(col, row)) return true;
			}
		return false;
	}

	// 背包还能放多少个这种东西:空格按一整叠算,同种没叠满的算剩下的
	static int Room(Player p, int type) => RoomFor(p, type, out _, out _);

	// 【按原版捡东西的去处算】(12-03 修 12-02 bug 4):主背包 0~49;弹药/鱼饵还能进弹药格 54~57、钱进钱格 50~53;
	// 身上有虚空袋(物品 4131,原版 IsVoidVaultEnabled = HasItem(4131))时放不下的进虚空袋 bank4(任务鱼不进)。
	// 别人的背包、虚空袋格联机原版会同步给所有客户端(PlayerItemSlotID.CanRelay:Inventory0~57、Bank4 都是 true),所以给的一方能看队友的。
	// free = 能用的空格数,maxStack = 这种东西一叠多少
	static int RoomFor(Player p, int type, out int free, out int maxStack)
	{
		free = 0; maxStack = 1;
		if (p == null || type <= 0) return 0;
		var probe = new Item(); probe.SetDefaults(type);
		int ms = Math.Max(1, probe.maxStack), room = 0, fr = 0;
		void Slot(Item it)
		{
			if (it == null || it.IsAir) { fr++; room += ms; }
			else if (it.type == type) room += Math.Max(0, it.maxStack - it.stack);
		}
		for (int i = 0; i < 50 && i < p.inventory.Length; i++) Slot(p.inventory[i]);
		if (probe.IsACoin) for (int i = 50; i < 54 && i < p.inventory.Length; i++) Slot(p.inventory[i]);
		if (probe.FitsAmmoSlot()) for (int i = 54; i < 58 && i < p.inventory.Length; i++) Slot(p.inventory[i]);
		if (!probe.questItem && type != ItemID.VoidLens && HasVoidBag(p)) foreach (var it in p.bank4.item) Slot(it);
		free = fr; maxStack = ms;
		return room;
	}

	static bool HasVoidBag(Player p) => PackScan.Find(p, ItemID.VoidLens) >= 0;

	// 【站到那一格并站稳】(11-12 实测:走着路"差一格就算到",停掉寻路后惯性又滑出去 4 格,边滑边扔)。
	// 远了(不同行或差 3 列以上)寻路过去;近了用 SettleAt 把身体中线对准那一列;对准了、横向不动、脚踩地才算到。
	// 寻路走完没到才重发,最多 MaxNavTries 次,试满 fail 给原因
	// settles:这一单 SettleAt 超时过几次(11-28:坐骑悬停/冰面/被挤着时 SettleAt 永远等不到"居中+停住+脚踩地",
	// 300 帧超时又重来,收的一方一直卡在 settle。超时 2 次以后,差 1 格以内、横向基本不动就算站好了)
	static bool Arrive(Player p, int col, int row, ref int tries, ref int settles, out string fail)
	{
		fail = null;
		if (Math.Abs(Feet(p) - row) > 1 || Math.Abs(Col(p) - col) > 3)
		{
			if (SettleAt.IsRunning) SettleAt.Stop();
			if (!RecedingNav.Active)
			{
				if (++tries > MaxNavTries) { fail = $"走不到交易位置 ({col},{row}):{RecedingNav.LastStop}"; return false; }
				RecedingNav.Start(col, row);
			}
			return false;
		}
		if (RecedingNav.Active) RecedingNav.Stop();
		if (Col(p) == col && Math.Abs(p.velocity.X) < 0.5f && p.velocity.Y == 0f)
		{
			if (SettleAt.IsRunning) SettleAt.Stop();
			return true;
		}
		if (settles >= 2 && Math.Abs(Col(p) - col) <= 1 && Math.Abs(Feet(p) - row) <= 1 && Math.Abs(p.velocity.X) < 1f)
		{
			if (SettleAt.IsRunning) SettleAt.Stop();
			DiagLog.Write($"[trade] 对准 {col} 列超时 {settles} 次(人在 {Col(p)},{Feet(p)} vy={p.velocity.Y:0.00} 坐骑{(p.mount.Active ? p.mount.Type : -1)}),差 1 格以内就算站好");
			return true;
		}
		if (!SettleAt.IsRunning)
		{
			if (SettleAt.Outcome == "timeout") settles++;
			SettleAt.Start(col, out _);
		}
		return false;
	}
	static int _settles, _rSettles;

	static int Col(Player p) => (int)(p.Center.X / 16f);
	static int Feet(Player p) => (int)((p.position.Y + p.height - 1) / 16f);
	static int Tiles(Player a, Player b) => (int)(Vector2.Distance(a.Center, b.Center) / 16f);
	static bool At(Player p, int col, int row) => Math.Abs(Col(p) - col) <= 1 && Math.Abs(Feet(p) - row) <= 1;

	// 12-04 #45:认不出物品时附上模糊匹配的候选
	static string CandText(string item) => ",候选:" + ItemFuzzy.CandidatesJson(item ?? "");

	// 【回包里队友在哪按"现在"算】(12-04 #47:/give 回包说离对方 2074 格,其实东西已经给出去了,要再看 /give_status)。
	// 以前回包只有开单那一刻 PickNote 里的「离我 N 格」:之后会传送/跟过去,数字早就不对;对方位置包断了时 Main.player 里还是它的旧坐标。
	// 现在回包(和 /give_status)每次现读 Main.player[对方](原版联机同步的那份)算 pos/dist,带上位置包多少秒前到的(TeamStatus.PosAgeSec),
	// 超过 TeamStatus 的 20 秒标 pos_stale:true、pos_source 写明是旧坐标
	static string MateJson(int who)
	{
		var p = Main.LocalPlayer;
		var m = who >= 0 && who < Main.maxPlayers ? Main.player[who] : null;
		if (m == null || !m.active) return "null";
		int age = TeamStatus.PosAgeSec(who);
		bool stale = TeamStatus.PosStale(who);
		string src = Main.netMode != NetmodeID.MultiplayerClient ? "本机"
			: stale ? (age >= 0 ? $"联机同步的旧坐标({age} 秒前收到的位置包,对方可能已经不在那了)" : "联机同步的旧坐标(进服后一直没收到它的位置包)")
			: $"联机同步(Main.player,{Math.Max(0, age)} 秒前)";
		return "{\"name\":\"" + HttpServerSystem.JsonEscPublic(m.name) + "\",\"pos\":[" + Col(m) + "," + Feet(m) + "],\"dist\":" + (p != null && p.active ? Tiles(p, m) : -1)
			+ ",\"dead\":" + (m.dead ? "true" : "false") + ",\"pos_age_s\":" + age + ",\"pos_stale\":" + (stale ? "true" : "false")
			+ ",\"pos_source\":\"" + HttpServerSystem.JsonEscPublic(src) + "\"}";
	}

	// 空腔里的一格:没东西,或者是人能直接穿过去的草/花/树苗(原版 tileCut);没液体。
	// 【现成的空腔不看蓝图】(11-14 主播:"不能正确识别平台")。战斗平台/大战斗平台的蓝图把整片(200×100)都罩住,
	// 两层平台之间的空气也算蓝图格,站在平台上 8 格宽、头顶 3 格空的地方被判"压着蓝图",出生点、3254、3392 三处都给不了。
	// 用现成的空腔什么都不挖,不用避蓝图;只有要挖的时候(PickDigSpot、挖的那一步)才避
	static bool AirOk(int x, int y)
	{
		if (!Predicates.InBounds(x, y) || Predicates.IsAnyLiquid(x, y)) return false;
		var t = Main.tile[x, y];
		// 火把不挡人也不挡扔过去的东西(战斗平台每隔几格插一个)
		return !t.HasTile || Main.tileCut[t.TileType] || t.TileType == TileID.Torches;
	}

	// 8×3 空腔:左上角列 c,地板上面那一行 y(人脚站的行)。8 列 × 3 行都空、8 列脚下都是地(方块或平台)。
	// width:11-18 找不到 8 宽的再退一步找 6 宽的(两人站第 2、5 列,隔 3 格不变)
	static bool CavityOk(int c, int y, int width = Width)
	{
		for (int x = c; x < c + width; x++)
		{
			if (!Predicates.IsGround(x, y + 1)) return false;
			for (int k = 0; k < Height; k++) if (!AirOk(x, y - k)) return false;
		}
		return true;
	}
	const int NarrowWidth = 6;

	// 补地板用的方块:身上最多的那种,但不是这单要给的东西
	static int BestBlock(Player p)
	{
		int best = -1, most = 0;
		for (int i = 0; i < 50; i++)
		{
			var it = p.inventory[i];
			if (it == null || it.IsAir || it.type == _type || !SiteWork.IsBlock(it) || it.stack <= most) continue;
			most = it.stack; best = i;
		}
		return best;
	}

	// 挖空腔挑哪儿:队友附近左右挪、上下 2 行以内,不碰蓝图、没液体的位置里,要挖/补的格最少、离队友最近的
	// (11-12 实测:以队友为中心挖,旁边就是建好的房子平台,蓝图格不能挖,直接失败)
	// 11-18 联机第四天 bug(克给鱼东西 4 次"挖交易的地方失败:挖不掉 (1325,901)"一类):地下/地牢里选的格子是地牢砖(type 44),
	// 镐力 70 挖不动,挖 3 次就整单失败。现在:镐挖不动的格子、上次挖/补失败的格子(_badCells)所在的位置都不选
	static bool PickDigSpot(Player p, int cx, int cy, out int left, out int row)
	{
		left = row = -1;
		int best = int.MaxValue;
		int pk = ClearWay.PickSlot(p);
		int power = pk >= 0 ? p.inventory[pk].pick : 0;
		for (int dy = -2; dy <= 2; dy++)
			for (int c = cx - 15; c <= cx + 8; c++)
			{
				int y = cy + dy, work = 0;
				bool bad = false;
				for (int x = c; x < c + Width && !bad; x++)
				{
					for (int k = 0; k < Height && !bad; k++)
					{
						if (!Predicates.InBounds(x, y - k) || Blueprints.Protects(x, y - k) || Predicates.IsAnyLiquid(x, y - k)) bad = true;
						else if (!AirOk(x, y - k))
						{
							if (_badCells.Contains((x, y - k)) || !DigTable.MineableWith(x, y - k, power)) bad = true;
							else work++;
						}
					}
					if (!Predicates.InBounds(x, y + 1) || Blueprints.Protects(x, y + 1) || _badCells.Contains((x, y + 1))) bad = true;
					else if (!Predicates.IsGround(x, y + 1)) work += 2;
				}
				if (bad) continue;
				int score = work * 2 + Math.Abs(c + Width / 2 - cx) + Math.Abs(dy) * 4;
				if (score < best) { best = score; left = c; row = y; }
			}
		return left >= 0;
	}

	// 离 (cx,cy) 最近的空腔。col = 左边那人站的列(8 宽:c+2;6 宽:c+1),右边那人站 col+Gap
	static bool FindSpot(int cx, int cy, out int col, out int row, int width = Width)
	{
		col = row = -1;
		int best = int.MaxValue;
		for (int y = cy - SearchRows; y <= cy + SearchRows; y++)
			for (int c = cx - SearchCols; c <= cx + SearchCols; c++)
			{
				int score = Math.Abs(c + width / 2 - cx) + Math.Abs(y - cy) * 3;
				if (score >= best || !CavityOk(c, y, width)) continue;
				best = score; col = c + (width - Gap) / 2; row = y;
			}
		return col >= 0;
	}

	// 【先在两人附近找现成的】(11-18 联机第四天 bug:只在收的一方附近找,地下找不到就去挖,挖失败整单失败;
	// 其实给的一方脚边、两人中间常常就有平地)。按顺序:队友附近 8 宽 → 我附近 8 宽 → 两人中间 8 宽(离得不远时)
	// → 队友附近 6 宽 → 我附近 6 宽。where = 找到的是哪一处(日志用)
	static bool FindAround(Player p, Player m, out int col, out int row, out string where)
	{
		col = row = -1; where = "";
		int mx = Col(m), my = Feet(m), px = Col(p), py = Feet(p);
		bool near = Tiles(p, m) <= 150;
		var tries = new List<(int x, int y, int w, string name)> { (mx, my, Width, "队友附近"), (px, py, Width, "我附近") };
		if (near) tries.Add(((mx + px) / 2, (my + py) / 2, Width, "两人中间"));
		tries.Add((mx, my, NarrowWidth, "队友附近(6 格宽)"));
		tries.Add((px, py, NarrowWidth, "我附近(6 格宽)"));
		foreach (var t in tries)
			if (FindSpot(t.x, t.y, out col, out row, t.w)) { where = t.name; return true; }
		return false;
	}

	// 挖/补失败过的格子,这一单里不再选;挖的位置最多换 MaxDigSpots 处
	static readonly HashSet<(int, int)> _badCells = new();
	static readonly List<string> _digFails = new();
	const int MaxDigSpots = 3;

	// 这一处挖/补/走不到失败了:记一笔、换一处(11-18)。返回 false = 试满了,已经 Finish
	static bool DigFail(int x, int y, string why)
	{
		if (x >= 0) _badCells.Add((x, y));
		// 整块空腔都拉黑:同一处换个格子多半还是不行
		for (int xx = _digC; xx < _digC + Width; xx++) for (int k = -1; k < Height; k++) _badCells.Add((xx, _digY - k));
		_digFails.Add($"({_digC}..{_digC + Width - 1},{_digY}){why}");
		if (RecedingNav.Active) RecedingNav.Stop();
		if (_digFails.Count >= MaxDigSpots)
		{
			Finish("failed", $"交易的地方换了 {_digFails.Count} 处都没弄好:{string.Join(";", _digFails)}。可以让两人走到开阔的平地上再给");
			return false;
		}
		DiagLog.Write($"[trade] 挖交易空腔失败({why}),换一处再试(第 {_digFails.Count + 1} 处)");
		_dug = false; _digC = _digY = -1; _navTries = 0;
		Go(Ph.Find);
		return true;
	}

	static void Send(byte kind, int to, Action<ModPacket> body)
	{
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(kind); pk.Write((byte)Main.myPlayer); pk.Write((byte)to);
		body(pk);
		pk.Send();
	}

	// 服务器只转发;客户端按种类处理
	public static void Receive(byte kind, BinaryReader r, int sender)
	{
		byte from = r.ReadByte(), to = r.ReadByte();
		if (Main.netMode == NetmodeID.Server)
		{
			// 原样转给 to(读出来再写回去)
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(kind); pk.Write((byte)sender); pk.Write(to);
			if (kind == Req) { pk.Write(r.ReadInt32()); pk.Write(r.ReadInt32()); pk.Write(r.ReadInt32()); pk.Write(r.ReadInt32()); pk.Write(r.ReadInt32()); }
			else { pk.Write(r.ReadInt32()); pk.Write(r.ReadString()); pk.Write(r.ReadInt32()); }
			if (to < Main.maxPlayers) pk.Send(to);
			return;
		}
		if (to != Main.myPlayer) return;
		if (kind == Req) OnRequest(from, r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
		else OnAck(from, r.ReadInt32(), r.ReadString(), r.ReadInt32());
	}

	// ───────── 给的一方 ─────────

	// keepFav:true = 收藏格不给(HTTP {"keep_favorited":true});默认点名的东西收藏格也给
	// fromQueue:队里排的那单开始(QueueTick),不清队列
	public static bool Start(string item, int count, string to, out string why, bool keepFav = false, bool fromQueue = false)
	{
		why = "";
		var p = Main.LocalPlayer;
		if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
		if (Main.netMode != NetmodeID.MultiplayerClient) { why = "联机时才能给队友东西"; return false; }
		int type = int.TryParse(item, out int id) ? id : HttpServerSystem.ResolveItemNamePublic(item);
		if (type <= 0) { why = "认不出物品:" + item + CandText(item); return false; }
		int have = Have(p, type, !keepFav);
		if (have <= 0)
		{
			string nm = Lang.GetItemNameValue(type);
			int favN = Have(p, type, true);
			why = keepFav && favN > 0 ? $"{nm} 被收藏了({favN} 个),去掉 keep_favorited(或加 \"force\":true)就会给,或者先取消收藏"
				: $"身上没有 {nm}" + Elsewhere(p, type, to);
			return false;
		}
		// 【12-02 克 K20:/give 给鱼,人却到了主播 Nek 身边,还说"它捡到了"】没写 to 时以前挑离我最近的活人,真人主播离得近就给了主播。
		// 现在没写 to 先挑 AI 队友(TeamStatus.IsAi:发"在干什么"包的),没有 AI 队友才挑最近的人;选了谁写进回包(PickNote)
		int mate = -1, bestD = int.MaxValue;
		bool bestAi = false;
		for (int i = 0; i < Main.maxPlayers; i++)
		{
			var m = Main.player[i];
			if (i == Main.myPlayer || m == null || !m.active || m.dead) continue;
			if (!string.IsNullOrEmpty(to) && !string.Equals(m.name, to, StringComparison.OrdinalIgnoreCase)) continue;
			int d = Tiles(p, m);
			bool ai = string.IsNullOrEmpty(to) && TeamStatus.IsAi(i);
			if (ai && !bestAi || ai == bestAi && d < bestD) { bestD = d; mate = i; bestAi = ai; }
		}
		if (mate < 0) { why = string.IsNullOrEmpty(to) ? "没有活着的队友" : $"没有叫 {to} 的队友(或它死了)"; return false; }
		{
			var mm = Main.player[mate];
			PickNote = !string.IsNullOrEmpty(to) ? $"给 {mm.name}(离我 {bestD} 格)"
				: $"没写 to,选了 {mm.name}(离我 {bestD} 格,{(bestAi ? "AI 队友优先" : "没有 AI 队友,挑最近的人")});要给别人就写 \"to\":\"角色名\"";
			if (TeamStatus.PosStale(mate)) PickNote += $";注意:{mm.name} 的位置{(TeamStatus.PosAgeSec(mate) is int pa && pa >= 0 ? $" {pa} 秒" : "一直")}没同步过来,我看到的可能是它之前待的地方";
			// 12-04 #47:这里的格数是开单那一刻的;离得远会先传送/跟过去,给没给出去看 task_done 或 /give_status(mate 是现读的位置)
			if (bestD > TpFarCells) PickNote += $";{bestD} 格是开单时的距离,远了我会先寻路/传送过去,不是给不了";
			DiagLog.Write("[trade] " + PickNote);
		}
		// 代码里直接调 Start(渔夫任务等)= 换一单:顶掉在跑的,排队的也不给了(11-30:HTTP /give 走 Enqueue 排队,不走这里顶)
		if (IsRunning) Stop("换一单" + (_queue.Count > 0 ? $"(排队的 {_queue.Count} 单 /give 也取消了)" : ""));
		if (!fromQueue) _queue.Clear();
		_more.Clear(); _doneNotes = "";
		_fav = !keepFav;
		StartOne(mate, type, count);
		return true;
	}

	// 【身上没有时看看在哪】(11-28 修 11-27 克 bug 5"万花筒报错但鱼说吸进包了"):鱼的日志里万花筒在克说"正在给"之前
	// 就已经进了鱼的背包(253732 帧),鱼那边也没有任何 [trade] 记录——东西很可能根本没经过 /give(克背包满开袋,掉在地上被鱼捡了),
	// 克那边报的具体错没留下日志。报错时顺带说:队友身上已经有几个(联机原版把每个人的背包格同步给所有客户端)、附近地上有没有
	static string Elsewhere(Player p, int type, string to)
	{
		var notes = new List<string>();
		for (int i = 0; i < Main.maxPlayers; i++)
		{
			var m = Main.player[i];
			if (i == Main.myPlayer || m == null || !m.active) continue;
			if (!string.IsNullOrEmpty(to) && !string.Equals(m.name, to, StringComparison.OrdinalIgnoreCase)) continue;
			int n = Have(m, type, true);
			if (n > 0) notes.Add($"{m.name} 身上已经有 {n} 个(可能已经捡到了)");
		}
		int ground = 0, gx = 0, gy = 0, best = int.MaxValue;
		for (int i = 0; i < Main.maxItems; i++)
		{
			var it = Main.item[i];
			if (it == null || !it.active || it.type != type) continue;
			int d = (int)(Vector2.Distance(it.Center, p.Center) / 16f);
			if (d > 100) continue;
			ground += it.stack;
			if (d < best) { best = d; gx = (int)(it.Center.X / 16f); gy = (int)(it.Center.Y / 16f); }
		}
		if (ground > 0) notes.Add($"附近地上有 {ground} 个,最近的在 ({gx},{gy}) 离我 {best} 格");
		return notes.Count > 0 ? ";" + string.Join(";", notes) : "";
	}

	// ───── 【连发 /give 排队】(11-30 传奇档 bug 13:克连发三个 /give 给鱼铁甲,Start 里 IsRunning 就 Stop("换一单"),
	// 前两单被顶掉,只到了最后一件护胫)。HTTP /give 在有单在跑(或队里还有)时不顶掉,排到队尾,按顺序一单一单给;
	// 每单照常推 task_done(task=give)。上一单结束后隔 QueueGapFrames 帧再开下一单(TaskWatcher 每帧比 Outcome,
	// 当帧就开下一单它会看不到 done,上一单的 task_done 就丢了)。/give_stop 连队列一起清。
	// 别的代码直接调 Start(渔夫任务、Supply 走 StartMany)照旧:顶掉在跑的那单、清空队列,原因里写清楚
	sealed class Pending { public string Item, To; public int Count; public bool KeepFav; public string Name; }
	static readonly Queue<Pending> _queue = new();
	static int _queueWait;
	const int QueueGapFrames = 3, MaxQueue = 20;

	// 排一单(HTTP /give 用)。先做 Start 那几样能当场判的检查(物品认得、身上有、队友在),别排了一单到时候才报"认不出"。
	// 返回 false = 当场就给不了,why 是原因;true = 排上了,pos = 排第几(1 = 下一单就是它)
	static bool Enqueue(string item, int count, string to, bool keepFav, out string why, out int pos)
	{
		why = ""; pos = 0;
		var p = Main.LocalPlayer;
		if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
		if (Main.netMode != NetmodeID.MultiplayerClient) { why = "联机时才能给队友东西"; return false; }
		if (_queue.Count >= MaxQueue) { why = $"排队的 /give 已经有 {_queue.Count} 单了,等前面的给完再发(/give_status 看 queue)"; return false; }
		int type = int.TryParse(item, out int id) ? id : HttpServerSystem.ResolveItemNamePublic(item);
		if (type <= 0) { why = "认不出物品:" + item + CandText(item); return false; }
		if (Have(p, type, true) <= 0) { why = $"身上没有 {Lang.GetItemNameValue(type)}" + Elsewhere(p, type, to); return false; }
		if (!string.IsNullOrEmpty(to))
		{
			bool found = false;
			for (int i = 0; i < Main.maxPlayers && !found; i++)
			{
				var m = Main.player[i];
				found = i != Main.myPlayer && m != null && m.active && string.Equals(m.name, to, StringComparison.OrdinalIgnoreCase);
			}
			if (!found) { why = $"没有叫 {to} 的队友"; return false; }
		}
		_queue.Enqueue(new Pending { Item = item, To = to, Count = count, KeepFav = keepFav, Name = Lang.GetItemNameValue(type) });
		pos = _queue.Count;
		DiagLog.Write($"[trade] /give 排队:{Lang.GetItemNameValue(type)} x{(count <= 0 ? "全部" : count.ToString())} 排第 {pos}(在给的:{_itemName} x{_count})");
		return true;
	}

	// 上一单结束后开队里的下一单(PostUpdateEverything 每帧调)。开不了(身上没了、队友不在了)就推一条 task_done failed 说清楚,接着看下一单
	static void QueueTick()
	{
		if (IsRunning || _queue.Count == 0) { _queueWait = 0; return; }
		if (++_queueWait < QueueGapFrames) return;
		_queueWait = 0;
		var next = _queue.Dequeue();
		if (Start(next.Item, next.Count, next.To, out string why, next.KeepFav, fromQueue: true))
		{
			DiagLog.Write($"[trade] 排队的 /give 开始:{next.Name}(队里还剩 {_queue.Count} 单)");
			return;
		}
		string reason = $"排队的 /give {next.Name} 没开成:{why}(队里还剩 {_queue.Count} 单)";
		DiagLog.Write("[trade] " + reason);
		var p = Main.LocalPlayer;
		EventBus.Emit("task_done", "{\"task\":\"give\",\"outcome\":\"failed\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\",\"pos\":["
			+ (p != null ? Col(p) + "," + Feet(p) : "0,0") + "]}");
	}

	static string QueueJson() =>
		"[" + string.Join(",", _queue.Select(q => "{\"item\":\"" + HttpServerSystem.JsonEscPublic(q.Name) + "\",\"count\":" + q.Count
			+ ",\"to\":\"" + HttpServerSystem.JsonEscPublic(q.To ?? "") + "\"}")) + "]";

	// 一次给好几样(自动补给用,见 Infra/Supply.cs):第一样照常走交易,做完同一个地方接着给下一样
	static readonly Queue<(int type, int count)> _more = new();
	static string _doneNotes = "";

	public static bool StartMany(int mate, List<(int type, int count)> items, out string why)
	{
		why = "";
		var p = Main.LocalPlayer;
		if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
		if (IsRunning) { why = "正在给别人东西"; return false; }
		_more.Clear(); _doneNotes = "";
		_fav = false;   // 自动补给不动收藏格
		foreach (var it in items) if (Have(p, it.type, false) > 0) _more.Enqueue(it);
		if (_more.Count == 0) { why = "身上一样都没有"; return false; }
		var first = _more.Dequeue();
		StartOne(mate, first.type, first.count);
		return true;
	}

	static void StartOne(int mate, int type, int count)
	{
		int have = Have(Main.LocalPlayer, type, _fav);
		_mate = mate; _type = type; _count = Math.Min(count <= 0 ? have : count, have); _given = 0;
		_itemName = Lang.GetItemNameValue(type);
		_id = _nextId++; _frames = 0; _mateReady = false; _mateState = ""; _dug = false; _col = _row = _mateCol = -1; _digC = _digY = -1;
		_badCells.Clear(); _digFails.Clear(); _dropped = false; _busyWhy = ""; _dropX = _dropY = -1;
		_humanMate = false; _reqFrame = -1; _tpTried = false; _tpOk = false;
		_settles = 0; _mateGot = 0; _fullReplies = 0;
		// 11-28:开始时记下自己和队友身上各有几个(收藏的也算),失败时核对(见 Finish)
		_startAll = Have(Main.LocalPlayer, type, true);
		_mateStart = Have(Main.player[mate], type, true);
		Outcome = "running"; Reason = "";
		PauseBroom();
		// 12-02 bug 4:对方背包放不下就先不约交易,等它腾格子
		if (RoomOk(Main.player[mate], Ph.Find)) Go(Ph.Find);
		DiagLog.Write($"[trade] 给 {Main.player[mate].name} {_itemName} x{_count}(身上有 {have}{(_fav ? ",收藏的也给" : "")})");
	}

	static void Go(Ph ph) { _ph = ph; _phFrames = 0; _navFrame = -RenavFrames; _navTries = 0; }

	// ───────── 对方背包放不下:先等它腾格子(12-02 bug 4) ─────────
	// 12-02 直播:克给鱼东西,鱼回"busy: 背包满了",东西就扔在脚边,被别人的自动拾取捡走或落点不对弄丢,来回三四次才接上;给主播(真人)也是直接扔脚边。
	// 现在给之前(开单、跟到身边扔之前、站好对扔之前)按原版捡东西的去处算对方还能放几个(RoomFor,看的是同步过来的队友背包):
	// 放不下就不约交易、不扔,推 teammate_bag_full(对方还剩几格/要几格),给对方发 bagfull(AI 推 trade_bag_full 事件,真人窗口聊天框提示),
	// 每 30 帧看一次,腾够了接着给;等满 WaitRoomFrames 还不够就报失败,东西留在自己身上
	const int WaitRoomFrames = 60 * 90, RoomNoticeFrames = 60 * 20, MaxFullReplies = 3;
	static Ph _roomResume = Ph.Find;
	static int _roomNoticeAt, _fullReplies, _lastRoom, _lastFree;

	// 对方放得下就 true;放不下转 WaitRoom(resume = 腾够了回到哪一步)
	static bool RoomOk(Player m, Ph resume, bool force = false)
	{
		int need = _count - _given;
		if (need <= 0 || m == null) return true;
		int room = RoomFor(m, _type, out int free, out int ms);
		if (room >= need && !force) return true;
		_roomResume = resume;
		_lastRoom = room; _lastFree = free;
		int slots = room >= need ? 1 : (need - room + ms - 1) / ms;
		string who = m.name, humanTag = TeamStatus.IsAi(m.whoAmI) ? "" : "(多半是真人玩家)";
		string msg = force && room >= need
			? $"{who} 那边说背包满了放不下 {_itemName}(我这边看它还能放 {room} 个,可能没同步),等它腾格子"
			: $"{who}{humanTag} 背包放不下:要给 {_itemName} x{need},它还能放 {room} 个(空 {free} 格),还要再腾 {slots} 格";
		DiagLog.Write("[trade] " + msg + ",先不给,等它腾出来");
		EventBus.Emit("teammate_bag_full", "{\"to\":\"" + HttpServerSystem.JsonEscPublic(who) + "\",\"item\":\"" + HttpServerSystem.JsonEscPublic(_itemName)
			+ "\",\"type\":" + _type + ",\"count\":" + need + ",\"room\":" + room + ",\"free_slots\":" + free + ",\"need_slots\":" + slots
			+ ",\"human\":" + (humanTag.Length > 0 ? "true" : "false") + ",\"wait_s\":" + WaitRoomFrames / 60
			+ ",\"note\":\"" + HttpServerSystem.JsonEscPublic(msg + $"。我先不扔(扔脚边会被别人捡走),每半秒看一次它的背包,腾够了自动接着给;{WaitRoomFrames / 60} 秒还不够就报失败,东西留在我身上。/give_stop 取消,或者把 count 改成 {room} 先给一部分") + "\"}");
		NotifyBagFull(need, room, free, slots);
		Go(Ph.WaitRoom);
		_roomNoticeAt = 0;
		return false;
	}

	// 告诉对方:我要给你东西,你背包放不下(AI 推 trade_bag_full,真人窗口聊天框提示)
	static void NotifyBagFull(int need, int room, int free, int slots)
	{
		if (_mate < 0) return;
		int id = _id, type = _type;
		Send(Ack, _mate, pk => { pk.Write(id); pk.Write($"bagfull:{type}:{need}:{room}:{free}"); pk.Write(slots); });
	}

	static void WaitRoomTick(Player p, Player m)
	{
		if (RecedingNav.Active) RecedingNav.Stop();
		if (_phFrames % 30 != 0) return;
		int need = _count - _given;
		int room = RoomFor(m, _type, out int free, out int ms);
		_lastRoom = room; _lastFree = free;
		if (room >= need)
		{
			DiagLog.Write($"[trade] {m.name} 腾出地方了(还能放 {room} 个,要 {need}),接着给(等了 {_phFrames / 60} 秒)");
			Go(_roomResume);
			return;
		}
		int slots = (need - room + ms - 1) / ms;
		if (_phFrames > WaitRoomFrames)
		{
			Finish("failed", $"teammate_bag_full: {m.name} 背包放不下 {_itemName} x{need}(它还能放 {room} 个、空 {free} 格,还差 {slots} 格),等了 {WaitRoomFrames / 60} 秒没腾出来;"
				+ $"东西没扔,还在我身上。让它腾格子(存箱子/扔杂物)再 /give,或者 count 改成 {room} 先给一部分");
			return;
		}
		if (_phFrames - _roomNoticeAt >= RoomNoticeFrames) { _roomNoticeAt = _phFrames; NotifyBagFull(need, room, free, slots); }
	}

	public static void Stop(string why)
	{
		if (!IsRunning) return;
		_more.Clear();
		if (_mate >= 0) Send(Ack, _mate, pk => { pk.Write(_id); pk.Write("cancel"); pk.Write(0); });
		Finish("stopped", why);
	}

	// 开始时自己/队友身上这种东西各几个(收藏的也算);队友回 got 时报的数
	static int _startAll, _mateStart, _mateGot;

	static void Finish(string outcome, string reason, bool noCountCheck = false)
	{
		_staleWarned = false;
		if (RecedingNav.Active) RecedingNav.Stop();
		if (SettleAt.IsRunning) SettleAt.Stop();
		// 【报失败前核一次数量】(11-28 修 11-27 克 bug 5"接口报错但其实给到了"):东西已经扔出去(_given>0),
		// 或者身上少了、队友身上多了,就按给成了/给了一部分报,把原来的失败原因附在后面。
		// 代码里会这样的路:扔完在 Confirm 等回话时撞上总超时(跟真人/跟"正缺这个"的队友最多跟 180 秒 = 以前的总时限)
		if (outcome == "failed" && _type > 0 && !noCountCheck)
		{
			var me = Main.LocalPlayer;
			int now = me != null && me.active ? Have(me, _type, true) : _startAll;
			int lost = Math.Max(0, _startAll - now);
			var mm = _mate >= 0 ? Main.player[_mate] : null;
			int gain = mm != null && mm.active ? Math.Max(0, Have(mm, _type, true) - _mateStart) : 0;
			if (_given > 0 || lost > 0 && gain > 0)
			{
				int n = Math.Min(_count, Math.Max(_given, Math.Max(lost, gain)));
				string part = n >= _count ? "给出" : $"部分给出({n}/{_count})";
				reason = $"{part} {_itemName} x{n}:我身上从 {_startAll} 个变成 {now} 个"
					+ (mm != null ? $",{mm.name} 身上{(gain > 0 ? $"多了 {gain} 个" : "看不出变化(可能还在地上,让它 /loot_go)")}" : "")
					+ $"。原来要报的失败:{reason}";
				outcome = "done";
			}
		}
		DiagLog.Write($"[trade] 给:{outcome} {reason}");
		// 还有下一样要给:同一个人、同一个地方接着来,任务不算结束
		if (outcome == "done" && _more.Count > 0 && _mate >= 0 && Main.player[_mate]?.active == true)
		{
			_doneNotes += (_doneNotes.Length > 0 ? ";" : "") + reason;
			var next = _more.Dequeue();
			if (Have(Main.LocalPlayer, next.type, _fav) > 0) { StartOne(_mate, next.type, next.count); return; }
			Finish("done", "下一样身上没有了");
			return;
		}
		if (_doneNotes.Length > 0) { reason = _doneNotes + ";" + reason; _doneNotes = ""; }
		Outcome = outcome; Reason = reason; _ph = Ph.Idle;
		ResumeBroom();
	}

	// 【寻路在跑就不重发】(11-12 实测:目标没变也每 4 秒重发一次,规划一次要好几秒,两人原地不动 150 秒)。
	// 走完没到才再发,最多 MaxNavTries 次;返回 false = 试满了。【不用 exact】:exact 是 Mode.Mine(走到手够得着那格就算到),
	// 11-12 实测收的一方离站位 6 格、寻路当场报到了,人没动;站位要用默认的 Snap(落到能站的那一行)
	static bool NavTo(int col, int row)
	{
		if (RecedingNav.Active) return true;
		if (++_navTries > MaxNavTries) return false;
		RecedingNav.Start(col, row);
		return true;
	}

	static void GiverTick(Player p)
	{
		var m = _mate >= 0 ? Main.player[_mate] : null;
		if (m == null || !m.active) { Finish("failed", "队友不在了"); return; }
		if (p.dead) { Finish("failed", "自己死了"); return; }
		// 11-28:跟着扔(Drop)和扔完等回话(Confirm)有自己的时限,总时限不卡它们(以前跟真人最多 180 秒 = 总时限,扔完在 Confirm 撞上总超时报失败,
		// 东西其实已经扔过去了);再兜一个 2 倍总时限
		++_frames;
		if (_frames > MaxFrames && _ph != Ph.Drop && _ph != Ph.Confirm && _ph != Ph.WaitRoom || _frames > MaxFrames * 2) { Finish("failed", $"{_frames / 60} 秒没交易成({_ph},队友:{(_mateState.Length > 0 ? _mateState : "没回话")})"); return; }
		_phFrames++;
		// 飞行坐骑:骑着悬停站不稳,先下来(PauseBroom 已经关了模式,不会再骑上去)
		OffBroom(p);
		// 【还没扔队友就说收到了】(11-28,鱼日志 376704~382259:鱼给克终极棱镜,主播先手动扔给了克,克那边回 got 收工,
		// 鱼还站着等克到交易位,90 秒后报"队友没到")。东西已经到它手上了(不是我扔的),这单不用再给
		if (_mateState.StartsWith("got") && _given == 0 && !_dropped)
		{
			Finish("done", $"{m.name} 那边说已经收到 {_itemName} x{_mateGot}(不是我扔的,可能别人先给了它),这单我没扔,我身上的还在");
			return;
		}
		// 【队友在忙也能给:走到它身边扔在它脚边】(11-18 联机第四天 bug:鱼在存箱/建场地/采集/寻路时一律回 busy,
		// 克这边当场失败,一晚上 9 单这么没的)。改成:跟到队友身边 DropCells 格内、看得见,把东西扔在它脚前
		// (离得近原版自己就吸进它包里),再给它发 "dropped",它那边推 trade_dropped 事件、捡到了回 got。背包满了照旧失败
		if (_mateState.StartsWith("busy") && _ph != Ph.Drop && _ph != Ph.Confirm)
		{
			string why = _mateState.Substring(4).Trim(':', ' ');
			// 12-02 bug 4:队友说背包满,不再当场失败,也不扔脚边:等它腾格子(WaitRoom),腾够了重新约。连着说 MaxFullReplies 次才认输
			if (why.Contains("背包满"))
			{
				_mateState = "";
				if (++_fullReplies > MaxFullReplies) { Finish("failed", $"teammate_bag_full: 队友连着 {_fullReplies} 次说背包满了:{why};东西没扔,还在我身上"); return; }
				if (_ph != Ph.WaitRoom) RoomOk(m, Ph.Find, force: true);
				return;
			}
			_busyWhy = why; _mateState = "";
			// 正在等它腾格子时它说在忙(去存箱子了):腾够以后直接跟到它身边扔,不再约交易位
			if (_ph == Ph.WaitRoom) { _roomResume = Ph.Drop; DiagLog.Write($"[trade] 等队友腾格子时它在忙({why}),腾够了跟到它身边扔"); return; }
			DiagLog.Write($"[trade] 队友在忙({why}),不等它站位了:跟到它身边把 {_itemName} 扔在它脚边");
			Go(Ph.Drop);
			return;
		}
		if (_mateState == "cancel") { Finish("failed", "队友取消了"); return; }
		// 【对方不回话 = 多半是真人玩家】(11-27 集成,新问题 4:克离 Nek 260 格时 /give,交易点算在克身边,真人不会自己走过来,等 90 秒失败)。
		// AI 收到请求一两帧内就回 coming/ready/busy;NoReplyFrames 内一句都没回,就不等它站位了:离得远先传送到它身边(原版队内传送,
		// 要虫洞药水或「更好的体验」无条件传送),再走"跟到它身边扔在它脚边"那条路(Ph.Drop)
		if (!_humanMate && _reqFrame >= 0 && _mateState.Length == 0 && !_mateReady && (_ph == Ph.Walk || _ph == Ph.WaitMate) && _frames - _reqFrame > NoReplyFrames)
		{
			_humanMate = true;
			_busyWhy = "它没回话,多半是真人玩家(不会自己走过来),我走到它身边扔";
			if (RecedingNav.Active) RecedingNav.Stop();
			int far = Tiles(p, m);
			string tp = "";
			if (far > TpFarCells && !_tpTried)
			{
				_tpTried = true;
				// 12-02 K20:它的位置太久没同步(看到的是旧位置)就别传送,传过去多半落在它之前待的地方(那次落在了主播身边)
				if (TeamStatus.PosStale(m.whoAmI)) tp = $";它的位置 {StaleText(m)} 没同步过来,不知道它现在在哪,不传送";
				else
				{
					tp = TeleportToMate.Go(p, m.name, out bool tok); _tpOk = tok;
					tp = tok ? ";先传送到它身边:" + tp : ";想传送过去没成(" + tp + "),走过去";
				}
			}
			DiagLog.Write($"[trade] {m.name} {NoReplyFrames / 60} 秒没回话,多半是真人玩家:不等它来交易点,我去它身边扔(离 {far} 格){tp}");
			Go(Ph.Drop);
			return;
		}

		switch (_ph)
		{
			case Ph.WaitRoom:
				WaitRoomTick(p, m);
				return;

			case Ph.Find:
				if (m.dead) return;
				if (FindAround(p, m, out int cavL, out _row, out string where))
				{
					// 离我近的那一端我站,另一端给队友
					bool meLeft = Col(p) <= cavL + Gap / 2;
					_col = meLeft ? cavL : cavL + Gap; _mateCol = meLeft ? cavL + Gap : cavL;
					DiagLog.Write($"[trade] 空腔({where}) 脚站行{_row},我站 {_col},队友站 {_mateCol}");
					Send(Req, _mate, pk => { pk.Write(_id); pk.Write(_mateCol); pk.Write(_row); pk.Write(_type); pk.Write(_count); });
					if (_reqFrame < 0) _reqFrame = _frames;
					Go(Ph.Walk);
					return;
				}
				if (_dug) { DigFail(-1, -1, "挖完了还是认不出 8×3 的空腔"); return; }
				// 【两人已经挨着就直接扔,不挖空腔】(11-19 联机第五天 克 bug 18:家里窄,附近没有 8×3,
				// 去挖一个又补不上地板(半空放不了方块,同一格重试 17 秒),/give 卡在 Dig,只好停掉重发)。
				// 两人在 DropCells+2 格内、上下差 3 行以内、看得见、都站在地上:走"扔在它脚边"那条路(它那边捡到回 got)
				if (!m.dead && Tiles(p, m) <= DropCells + 2 && Math.Abs(Feet(p) - Feet(m)) <= 3 && p.velocity.Y == 0f && m.velocity.Y == 0f
					&& Collision.CanHit(p.position, p.width, p.height, m.position, m.width, m.height))
				{
					_busyWhy = "附近没有 8×3 空腔,两人就挨着,直接扔";
					DiagLog.Write($"[trade] 两人附近没有现成的空腔,但队友就在 {Tiles(p, m)} 格外、看得见:不挖了,直接扔在它脚边");
					Go(Ph.Drop);
					return;
				}
				DiagLog.Write($"[trade] 两人附近 {SearchCols} 列内都没有现成的 8×3 / 6×3 空腔,过去挖一个");
				Go(Ph.Dig);
				return;

			case Ph.Drop:
			{
				// 跟到队友身边扔。队友在空中/挪远了就接着跟,最多 DropChaseFrames
				// 队友回的是 "needs:..."(在建造、正缺这个):跟 3 倍时长、寻路重试也多给(11-22 克 bug 11)
				// 11-30 bug 23:"accept:..." = 它在忙但照收(不停手),同样跟紧、时限放宽
				bool wanted = _busyWhy.StartsWith("needs:") || _busyWhy.StartsWith("accept:");
				if (TeleportToMate.Pending) return;   // 11-27 集成:给真人时先传送过去,等落地
				// 12-02 K20:队友位置太久没同步,跟/扔都是照旧位置来的,扔下去它也捡不到(那次扔在了主播脚边,主播捡了)。
				// 先等它的位置更新 StaleWaitFrames;一直不更新就不扔,报失败,东西留在身上
				if (TeamStatus.PosStale(m.whoAmI))
				{
					if (RecedingNav.Active) RecedingNav.Stop();
					if (!_staleWarned) { _staleWarned = true; _staleFrame = _phFrames; DiagLog.Write($"[trade] {m.name} 的位置 {StaleText(m)} 没同步过来,先不跟不扔,等它位置更新"); }
					if (_phFrames - _staleFrame > StaleWaitFrames)
						Finish("failed", $"{m.name} 的位置 {StaleText(m)} 没同步过来(我看到它在 ({Col(m)},{Feet(m)}),可能是旧的),不知道它现在在哪,{_itemName} 没扔,还在我身上;让它走近点或用 /team 看它在哪再给");
					return;
				}
				int chase = wanted || _humanMate ? DropChaseFrames * 3 : DropChaseFrames;
				// 【队友在跑也能交付】(11-28 修 11-27 克 bug 5"鱼在寻路,克给东西卡住"):东西是在队友脚前生成的(ThrowAt 按队友的位置扔),
				// 自己站不站稳无所谓。所以:① 不再要求自己脚踩地(开翅膀/坐骑飞着跟也能扔);② 跟了 DropLooseFrames 还没贴到 4 格内,
				// 10 格内看得见也扔;③ 跟满时限还没贴上,DropLastCells 格内看得见就最后扔一次,不直接报失败
				int dist = Tiles(p, m);
				bool see = !m.dead && Collision.CanHit(p.position, p.width, p.height, m.position, m.width, m.height);
				bool close = see && (dist <= DropCells && Math.Abs(Feet(p) - Feet(m)) <= 3 || _phFrames > DropLooseFrames && dist <= DropLooseCells);
				if (!close && _phFrames > chase)
				{
					if (see && dist <= DropLastCells) { close = true; _busyWhy += $";跟了 {chase / 60} 秒没贴到身边,{dist} 格外看得见,直接扔在它脚前"; }
					else { Finish("failed", $"{BusyText},跟了 {chase / 60} 秒没跟到它身边(离 {dist} 格{(see ? "" : ",看不见它")})"); return; }
				}
				if (m.dead) return;
				if (!close)
				{
					int tx = Col(m) + (Col(p) <= Col(m) ? -2 : 2), ty = Feet(m);
					bool moved = Math.Abs(tx - _dropX) + Math.Abs(ty - _dropY) > 6;
					if (!RecedingNav.Active || moved && _phFrames - _navFrame > RenavFrames)
					{
						if (++_navTries > MaxNavTries * (wanted ? 9 : 3)) { Finish("failed", $"{BusyText},走不到它身边({RecedingNav.LastStop} {RecedingNav.LastDetail})"); return; }
						_dropX = tx; _dropY = ty; _navFrame = _phFrames;
						RecedingNav.Start(tx, ty);
					}
					return;
				}
				if (RecedingNav.Active) RecedingNav.Stop();
				// 12-02 bug 4:扔之前再看一眼它放不放得下(真人窗口也一样),放不下就先不扔,等它腾格子,腾够了回来接着扔
				if (!RoomOk(m, Ph.Drop)) return;
				var at = ThrowAt(p, m);
				if (_given == 0) { Finish("failed", $"扔的时候身上已经没有了(身上 {Lang.GetItemNameValue(_type)} 共 {Have(p, _type, _fav)}{FavNote})"); return; }
				_dropped = true;
				int ax = (int)(at.X / 16f), ay = (int)(at.Y / 16f);
				_dropX = ax; _dropY = ay;
				Send(Ack, _mate, pk => { pk.Write(_id); pk.Write($"dropped:{_type}:{ax}:{ay}"); pk.Write(_given); });
				DiagLog.Write($"[trade] 扔在 {m.name} 脚边 ({ax},{ay}) {_itemName} x{_given}(它在忙:{_busyWhy})");
				Go(Ph.Confirm);
				return;
			}

			case Ph.Dig:
			{
				// 以队友脚下那一行为地面、队友为中心,挖一个 8 格宽 3 格高的空腔:人站在中间,每格都在原版手长以内。
				// 腔里挡着的(方块、向日葵这类不能直接穿过的)从上往下挖掉,地板缺的补方块(没方块补平台)。
				// (11-12 先试的是 Excavate 平整地面:它要先在窗口里找地表线,小空腔找不到,"没有一列看得见地表")
				if (!_dug)
				{
					if (_digY < 0)
					{
						// 11-18:队友附近挑不出就在我附近挑(镐挖不动的、失败过的格子都不选,见 PickDigSpot)
						if (!PickDigSpot(p, Col(m), Feet(m), out _digC, out _digY) && !PickDigSpot(p, Col(p), Feet(p), out _digC, out _digY))
						{
							Finish("failed", "两人附近都没有能挖 8×3 空腔的地方(都压着蓝图、有液体,或者是镐挖不动的砖)"
								+ (_digFails.Count > 0 ? ";之前试过:" + string.Join(";", _digFails) : ""));
							return;
						}
						DiagLog.Write($"[trade] 选在 列{_digC}..{_digC + Width - 1} 脚站行{_digY} 挖 8×3 空腔");
					}
					// 走到空腔中间附近(那格可能还是实心,用"走近"不用"站到")
					int mx = _digC + Width / 2;
					if (Math.Abs(Col(p) - mx) > 2 || Math.Abs(Feet(p) - _digY) > 2)
					{
						if (!RecedingNav.Active)
						{
							if (++_navTries > MaxNavTries) { DigFail(-1, -1, $"走不到要挖空腔的地方 ({mx},{_digY}):{RecedingNav.LastStop} {RecedingNav.LastDetail}"); return; }
							RecedingNav.Start(mx, _digY);
						}
						return;
					}
					if (RecedingNav.Active) RecedingNav.Stop();
					_dug = true;
					SiteWork.ClearTries();
				}
				if (ItemUseCoordinator.IsActive || PlaceAction.IsRunning || SiteWork.Swinging(p)) return;
				for (int k = Height - 1; k >= 0; k--)
					for (int x = _digC; x < _digC + Width; x++)
					{
						int y = _digY - k;
						if (AirOk(x, y)) continue;
						// 11-18:挖/补失败不再整单失败,记下这一格换一处(DigFail,最多 MaxDigSpots 处,最后把每处的原因一起报)
						if (Blueprints.Protects(x, y)) { DigFail(x, y, $"({x},{y}) 是蓝图里的格,不能挖"); return; }
						if (Predicates.IsAnyLiquid(x, y)) { DigFail(x, y, $"({x},{y}) 有液体"); return; }
						string r = SiteWork.Dig(p, x, y);
						if (!string.IsNullOrEmpty(r)) DigFail(x, y, $"挖不掉 ({x},{y}) tile{Main.tile[x, y].TileType}:{r}");
						return;
					}
				for (int x = _digC; x < _digC + Width; x++)
				{
					if (Predicates.IsGround(x, _digY + 1)) continue;
					// 补地板挑方块,但不用这单要给的东西(11-12 实测给木材时,木材被当方块用掉了一些)
					int slot = BestBlock(p);
					if (slot < 0) slot = SiteWork.Slot(p, it => SiteWork.IsPlatformItem(it) && it.type != _type);
					if (slot < 0) { DigFail(x, _digY + 1, $"地板 ({x},{_digY + 1}) 是空的,身上没有方块或平台补"); return; }
					string r = SiteWork.Place(p, slot, x, _digY + 1);
					if (!string.IsNullOrEmpty(r)) DigFail(x, _digY + 1, $"补地板 ({x},{_digY + 1}) 失败:{r}");
					return;
				}
				DiagLog.Write("[trade] 空腔挖好了");
				Go(Ph.Find);
				return;
			}

			case Ph.Walk:
				if (!Arrive(p, _col, _row, ref _navTries, ref _settles, out string wf)) { if (wf != null) Finish("failed", wf); return; }
				Go(Ph.WaitMate);
				return;

			case Ph.WaitMate:
				// 队友回了 ready,或者人已经站到它那格了(真人玩家不回话,看位置)
				if (_mateReady || (!m.dead && At(m, _mateCol, _row))) { Go(Ph.Throw); return; }
				if (!At(p, _col, _row)) { Go(Ph.Walk); return; }
				if (_phFrames > ReadyWaitFrames) { Finish("failed", $"等了 {ReadyWaitFrames / 60} 秒队友没到({_mateCol},{_row}),它离我 {Tiles(p, m)} 格"); return; }
				return;

			case Ph.Throw:
			{
				if (!RoomOk(m, Ph.WaitMate)) return;   // 12-02 bug 4:站好了也先核一次它放不放得下
				ThrowAt(p, m);
				if (_given == 0) { Finish("failed", $"扔的时候身上已经没有了(身上 {Lang.GetItemNameValue(_type)} 共 {Have(p, _type, _fav)}{FavNote})"); return; }
				Go(Ph.Confirm);
				return;
			}

			case Ph.Confirm:
				if (_dropped)
				{
					if (_humanMate && !_mateState.StartsWith("got") && _phFrames > 60 * 3)
					{
						Finish("done", $"{m.name} 没回话(多半是真人玩家,不会自己走过来),我走到它身边把 {_itemName} x{_given} 扔在它脚边 ({_dropX},{_dropY});{GiftTicks / 60} 秒内我自己不会捡回来,它走过去就能捡到");
						return;
					}
					if (_mateState.StartsWith("got")) { Finish("done", _humanMate ? $"{m.name} 没回话(多半是真人玩家,不会自己走过来),我{(_tpOk ? "传送" : "走")}到它身边把 {_itemName} x{_given} 扔在它脚边 ({_dropX},{_dropY}),它那边背包多了 {_mateGot} 个" : $"{m.name} 在忙({_busyWhy}),走到它身边把 {_itemName} x{_given} 扔在它脚边 ({_dropX},{_dropY}),它那边背包多了 {_mateGot} 个"); return; }
					// 12-02 K20:收的一方看那一处没东西了、自己背包也没多 = 不是它捡的(被别人捡了,或者照旧位置扔错了地方)
					if (_mateState.StartsWith("notpicked:gone"))
					{
						string tail = _mateState.Length > "notpicked:gone".Length ? _mateState.Substring("notpicked:gone".Length).Trim(':', ' ') : "";
						Finish("failed", $"{_itemName} x{_given} 扔在 {m.name} 脚边 ({_dropX},{_dropY}),但它没收到:{(tail.Length > 0 ? tail : "那一处看不到了,它背包也没多")}。可能被别人捡走了,或者我看到的它的位置是旧的、扔错了地方", noCountCheck: true);
						return;
					}
					if (_mateState.StartsWith("notpicked") || _phFrames > ConfirmFrames + 60 * 5)
						Finish("done", $"{m.name} 在忙({_busyWhy}),{_itemName} x{_given} 扔在它脚边 ({_dropX},{_dropY}) 附近,{(_mateState.StartsWith("notpicked") ? "它那边说还在地上没进包" : "没等到它回话")};已给它发 trade_dropped 事件,让它 /loot_go 指定拾取");
					return;
				}
				if (_mateState.StartsWith("got")) { Finish("done", $"在 ({_col},{_row}) 给了 {m.name} {_itemName} x{_given},它那边背包多了 {_mateGot} 个"); return; }
				if (_phFrames > ConfirmFrames) Finish("done", $"在 ({_col},{_row}) 扔给 {m.name} {_itemName} x{_given},10 秒内它没回话(可能是真人玩家),东西在它脚前");
				return;
		}
	}

	// 队友在忙时跟到它身边扔(11-18):离它这么多格以内、看得见才扔;最多跟这么久
	const int DropCells = 4, DropChaseFrames = 60 * 60;
	// 11-28:跟了这么久还没贴到 4 格内,这么近看得见也扔;跟满时限最后一次扔的距离
	const int DropLooseFrames = 60 * 8, DropLooseCells = 10, DropLastCells = 30;
	static bool _dropped;
	static string _busyWhy = "";
	// 11-30 bug 23:给 agent 看的"队友在忙"说明,accept/needs 前缀翻成人话(它没拒收,是我没跟上)
	static string BusyText => _busyWhy.StartsWith("accept:") ? $"队友在忙({_busyWhy.Substring(7)},它说照收、手上的活不停)"
		: _busyWhy.StartsWith("needs:") ? $"队友在忙({_busyWhy.Substring(6)},建造正缺这个)" : $"队友在忙({_busyWhy})";
	static int _dropX = -1, _dropY = -1;
	static bool _staleWarned;
	static int _staleFrame;
	const int StaleWaitFrames = 60 * 15;
	static string StaleText(Player m) => TeamStatus.PosAgeSec(m.whoAmI) is int a && a >= 0 ? $"{a} 秒" : "一直";

	// 面朝队友,扔到它脚前一格(原版 DropSelectedItem 的扔法:NewItem + 联机发 SyncItem)。扔出去的数量加进 _given,返回扔的位置
	static Vector2 ThrowAt(Player p, Player m)
	{
		int dir = m.Center.X >= p.Center.X ? 1 : -1;
		p.ChangeDir(dir);
		var at = new Vector2(m.Center.X - dir * 16f, m.position.Y);
		int left = _count - _given, given0 = _given;
		// 【先给背包里的,热键栏的最后动】(11-13 联机直播:身上两把迷你鲨,给队友时把热键栏第 0 格正在用的那把给了,
		// 召唤物随后占了空出来的第 0 格,战斗把背包里那把挪到第 7 格)。背包 10~57 先,热键栏 0~9 后
		// 11-28:这一单允许给收藏格(_fav)时,没收藏的先给完,不够再给收藏的(第二轮);扔出去的是新造的一件,收的一方拿到的不带收藏标记
		var order = System.Linq.Enumerable.Range(10, 48).Concat(System.Linq.Enumerable.Range(0, 10)).ToList();
		foreach (int pass in _fav ? new[] { 0, 1 } : new[] { 0 })
		foreach (int i in order)
		{
			if (left <= 0) break;
			var it = p.inventory[i];
			if (it == null || it.IsAir || it.type != _type || it.favorited != (pass == 1)) continue;
			int n = Math.Min(left, it.stack);
			int idx = Item.NewItem(p.GetSource_Misc("terrablind_trade"), at, 8, 8, _type, n);
			// 联机客户端 NewItem 一律返回 400(Main.maxItems):那是客户端专门用来发 SyncItem 的临时格,服务器收到再分真格子。
			// 11-12 第一版把 400 当失败跳出,一件都没扔出去
			if (idx < 0 || idx > Main.maxItems) break;
			// NewItem 按 id 新造一件,武器的前缀(词条)会丢;照原样带上
			if (it.prefix > 0) Main.item[idx].Prefix(it.prefix);
			Main.item[idx].velocity = new Vector2(dir * 1.5f, -2f);
			NetMessage.SendData(MessageID.SyncItem, -1, -1, null, idx, 0f);
			it.stack -= n;
			if (it.stack <= 0) p.inventory[i] = new Item();
			left -= n; _given += n;
		}
		if (_given > given0) NoteGift(_type, at);
		return at;
	}

	// 【给出去的别又被自己捡回来】(11-27 day12 克 bug 6:第五场撒旦后克把地狱之剑给 Nek(真人,不是 AiClient,不会自己来接),
	// 扔在 Nek 脚边,服务器给扔的人的 100 帧(ownIgnore/ownTime)一过,克站在 3 格外,原版拾取(LootTag.CanPickup→LootPickup.Blocks)就吸回来了,
	// 只好临时把地狱之剑加进 /loot skip 再给)。扔出去的种类和位置记 GiftTicks:这段时间里、离扔的地方 GiftCells 格内的同种东西
	// 自己的自动拾取不捡(对方捡走了地上就没了,记录到点自己作废)。只影响给的一方自己的客户端,收的一方(AI 或真人)照常捡;
	// agent 点名 /loot_go 去捡照样放行(Blocks 里先判 LootSweep)。联机扔出去的那件槽位要等服务器分配,所以按 种类+位置 认,不按 whoAmI
	sealed class Gift { public int Type, X, Y; public uint Until; }
	static readonly List<Gift> _gifts = new();
	const int GiftTicks = 60 * 30, GiftCells = 8;

	static void NoteGift(int type, Vector2 at)
	{
		_gifts.RemoveAll(g => Main.GameUpdateCount >= g.Until);
		_gifts.Add(new Gift { Type = type, X = (int)(at.X / 16f), Y = (int)(at.Y / 16f), Until = Main.GameUpdateCount + GiftTicks });
	}

	// 地上这件是不是刚给队友扔出去的(同种、离扔的地方 GiftCells 格内、GiftTicks 内)
	public static bool RecentlyGiven(Item item)
	{
		if (_gifts.Count == 0 || item == null || item.IsAir) return false;
		uint now = Main.GameUpdateCount;
		int x = (int)(item.Center.X / 16f), y = (int)(item.Center.Y / 16f);
		foreach (var g in _gifts)
			if (g.Type == item.type && now < g.Until && Math.Abs(g.X - x) <= GiftCells && Math.Abs(g.Y - y) <= GiftCells) return true;
		return false;
	}

	static void OnAck(int from, int id, string state, int n)
	{
		// 给的一方发给收的一方的话(11-18):dropped = 它在忙,东西扔在它脚边了;cancel = 给的一方叫停
		// (以前 cancel 发过来没人管,收的一方照样走过去站着等)
		if (state.StartsWith("dropped:")) { OnDropped(from, id, state, n); return; }
		if (state.StartsWith("bagfull:")) { OnBagFull(from, state, n); return; }
		if (state == "cancel" && RecvRunning && from == _rFrom && id == _rId) { RecvFinish("stopped", "给的一方叫停了"); return; }
		if (!IsRunning || from != _mate || id != _id) return;
		_mateState = state;
		if (state.StartsWith("got")) _mateGot = n;
		if (state == "ready") _mateReady = true;
		DiagLog.Write($"[trade] 队友回话:{state} {n}");
	}

	// 给的一方说:要给我东西,我背包放不下(12-02 bug 4)。它在那边等我腾格子,腾够了自动接着给。
	// AI 窗口推 trade_bag_full(要紧事件);真人窗口(主播)在聊天框提示一句
	static void OnBagFull(int from, string state, int slots)
	{
		var parts = state.Split(':');
		if (parts.Length < 5 || !int.TryParse(parts[1], out int type) || !int.TryParse(parts[2], out int need)
			|| !int.TryParse(parts[3], out int room) || !int.TryParse(parts[4], out int free)) return;
		string name = Main.player[from]?.name ?? "队友";
		string item = Lang.GetItemNameValue(type);
		DiagLog.Write($"[trade] {name} 要给我 {item} x{need},我背包放不下(还能放 {room} 个、空 {free} 格,要再腾 {slots} 格),它在等");
		if (!AgentNetwork.CanAutomate)
		{
			Main.NewText($"[交易] {name} 要给你 {item} x{need},你背包放不下(还能放 {room} 个),腾出 {slots} 格后它会自动给你", 255, 200, 80);
			return;
		}
		EventBus.Emit("trade_bag_full", "{\"from\":\"" + HttpServerSystem.JsonEscPublic(name) + "\",\"item\":\"" + HttpServerSystem.JsonEscPublic(item)
			+ "\",\"type\":" + type + ",\"count\":" + need + ",\"room\":" + room + ",\"free_slots\":" + free + ",\"need_slots\":" + slots
			+ ",\"note\":\"" + HttpServerSystem.JsonEscPublic($"{name} 要给你 {item} x{need},你背包放不下(还能放 {room} 个、空 {free} 格),要再腾 {slots} 格。"
				+ $"tb_stash 存箱子、/drop 扔掉没用的或存虚空袋,腾够了它那边会自动接着给(最多等 {WaitRoomFrames / 60} 秒);不要了就让它 /give_stop") + "\"}");
	}

	// ───────── 收的一方 ─────────

	static string Busy()
	{
		var tasks = TaskWatcher.Running();
		// 收之前自己开虚空袋腾地方(_rBag)不算别的事;TaskWatcher 的表晚一拍,袋子已经关了也不算
		tasks.RemoveAll(t => t is "receive" or "give" || t == "void_bag" && (_rBag || !VoidBag.IsRunning)
			|| t == "angler_auto" && AnglerAuto.WantsGift   // 渔夫任务回城等队友给任务鱼(11-15)
			// 11-28:settle(对准某一列站好)只是寻路刹车/交易站位的一个小动作,不算"在忙"(11-27 鱼回"我在忙(settle)"拒收,
			// 其实是上一单收东西留下的 SettleAt 还在跑);寻路时的跳一下/下平台也一样,归到下面的"寻路"
			|| t == "settle" || RecedingNav.Active && t is "hop_up" or "drop");
		if (tasks.Count > 0) return string.Join(",", tasks);
		if (RecedingNav.Active) return "寻路";
		if (IsRunning) return "自己也在给别人东西";
		return "";
	}

	// 建造类任务(只在忙这些)而且这样东西是建造材料、或者自己刚报过缺(Supply.INeed):算"正缺这个"
	static readonly HashSet<string> BuildTasks = new()
	{
		"arena_build", "rope_ladder", "rope_down", "pillar", "bridge", "bridge_start", "build_house", "build_template", "house_plan",
		"storage_room", "place_anywhere", "place", "walk_place", "place_walls", "platform_down", "deck", "hell_bridge", "hell_deck",
		"hellevator", "sky_road", "gem_farm", "wof_arena", "spawn_house", "fish_farm", "biome_build", "excavate",
	};
	static readonly HashSet<int> BuildMaterials = new()
	{
		ItemID.Wood, ItemID.WoodPlatform, ItemID.Rope, ItemID.SilkRope, ItemID.VineRope, ItemID.WebRope, ItemID.Chain,
		ItemID.StoneBlock, ItemID.DirtBlock, ItemID.GrayBrick, ItemID.Torch, ItemID.Gel,
	};
	static bool BuildWants(string busy, int type)
	{
		if (busy.Length == 0 || busy == "寻路" || busy.StartsWith("背包满")) return false;
		foreach (var t in busy.Split(','))
			if (!BuildTasks.Contains(t.Trim())) return false;
		return BuildMaterials.Contains(type) || Supply.INeed(type);
	}

	static void OnRequest(int from, int id, int col, int row, int type, int count)
	{
		var giver = Main.player[from];
		string name = giver?.name ?? "队友";
		string item = Lang.GetItemNameValue(type);
		// 真人客户端(没开 AiClient)不自动走,自己过去就行
		if (!AgentNetwork.CanAutomate) { Main.NewText($"[交易] {name} 要给你 {item} x{count},去 ({col},{row}) 站好", 120, 220, 255); return; }
		string busy = Busy();
		// 背包放不下就别过去了(11-12 实测:背包 50 格全满,东西扔到脚下捡不起来,两边干等)
		// 有虚空袋、袋子还有空:先把背包里该存的存进袋子腾地方,再过去(11-12 实测:A 背包满、袋子空 36 格,秘银矿送不过去)
		bool bagFirst = false, full = false;
		// 12-02 bug 4:放不下全部也算满(以前只看"一个都放不下",放得下一部分就照收,剩下的留在地上被别人捡走),和给的一方 RoomFor 同一个算法
		int roomNow = Room(Main.LocalPlayer, type);
		if (roomNow < Math.Max(1, count))
		{
			// 在忙时不开虚空袋(开袋要占手/开界面,会打断手上的活),直接按背包满报
			if (busy.Length == 0 && VoidBag.Has(Main.LocalPlayer) && !VoidBag.IsRunning && VoidBag.FreeSlots(Main.LocalPlayer) > 0 && VoidBag.Start("deposit", "", 0, "", out _)) bagFirst = true;
			else { busy = $"背包满了,放不下{item} x{count}(还能放 {roomNow} 个),先收拾背包(tb_stash 或扔掉没用的)"; full = true; }
		}
		// 【干活时也收】(11-30 传奇档 bug 23:克建战斗平台时鱼送 400 木头,克回"在忙"被当成拒收,停了建场才收到)。
		// 收东西本来就是被动的:给的一方走到我身边扔在脚边,原版靠近就吸进包(LootPickup 对 DropWatchType 放行),我手上的活不用停。
		// 所以在忙(任务/寻路)时不再"回绝",回 "busy:accept:..."(建造正缺这个照旧回 "busy:needs:..."),给的一方按"我要,跟紧我"
		// 跟 3 倍时长扔过来(见 Ph.Drop 的 wanted)。真正拒收的只剩一种:背包放不下(full)——扔过来也捡不起来
		bool accept = !full;
		EventBus.Emit("trade_request", "{\"from\":\"" + HttpServerSystem.JsonEscPublic(name) + "\",\"item\":\"" + HttpServerSystem.JsonEscPublic(item)
			+ "\",\"count\":" + count + ",\"spot\":[" + col + "," + row + "],\"accepted\":" + (accept ? "true" : "false")
			+ ",\"busy\":\"" + HttpServerSystem.JsonEscPublic(busy) + "\""
			+ (busy.Length > 0 && accept ? ",\"mode\":\"drop_while_busy\",\"note\":\"你在忙,不用停手:队友会跟到你身边把东西扔在脚边,靠近就自动进包\"" : "")
			+ "}");
		if (busy.Length > 0)
		{
			// 【在建造、缺的正是这样】(11-22 大师第一天 克 bug 11):克在 arena_build 挂中线绳,鱼两次送木头,
			// 回 busy 后鱼改成"跟到身边扔",克在地下工地跑来跑去,鱼跟了 60 秒没跟上(离 97 格)就放弃了。
			// 回 "busy:needs:..." 让给的一方知道"我要,跟紧我":跟的时限放宽到 3 倍(见 Ph.Drop)。工地本身不停(Arena 在别的会话手上改)
			bool wants = !full && BuildWants(busy, type);
			string msg = full ? "busy:" + busy : (wants ? "busy:needs:" : "busy:accept:") + busy;
			Send(Ack, from, pk => { pk.Write(id); pk.Write(msg); pk.Write(0); });
			DiagLog.Write($"[trade] {name} 要给 {item} x{count},我在忙({busy}),{(full ? "背包放不下,回绝了" : wants ? "建造正缺这个:让它跟紧我扔过来" : "手上的活不停,照收:让它跟到我身边扔在脚边")}");
			return;
		}
		_rFrom = from; _rId = id; _rCol = col; _rRow = row; _rType = type; _rCount = count;
		// 11-28:捡到几个按全背包数(收藏的也算):自己有一叠收藏的同种东西时,捡起来会叠进那一叠,不算收藏格就永远数不出"捡到了"
		_rStart = Have(Main.LocalPlayer, type, true); _rFrames = 0; _rNavFrame = 0; _rReadySent = false; _rBag = bagFirst;
		_rBestFar = float.MaxValue; _rFarFrames = 0; _rSettles = 0;
		if (bagFirst) DiagLog.Write($"[trade] 背包满了,先存虚空袋再去收 {item}");
		RecvOutcome = "running"; RecvReason = "";
		PauseBroom();
		Send(Ack, from, pk => { pk.Write(id); pk.Write("coming"); pk.Write(0); });
		DiagLog.Write($"[trade] {name} 要给 {item} x{count},去 ({col},{row}) 站好");
	}

	// 收的一方放弃:告诉给的一方(它那边别再走过来扔),再收工
	const int RecvFarCells = 150, RecvFarFrames = 60 * 30;
	static float _rBestFar = float.MaxValue;
	static int _rFarFrames;

	static void RecvGiveUp(string reason, string outcome = "failed")
	{
		if (_rFrom >= 0) { int id = _rId; Send(Ack, _rFrom, pk => { pk.Write(id); pk.Write("busy:收的一方不等了:" + reason); pk.Write(0); }); }
		RecvFinish(outcome, reason);
	}

	static void RecvFinish(string outcome, string reason)
	{
		if (RecedingNav.Active) RecedingNav.Stop();
		// 11-28:站位用的 SettleAt 一起停(以前留着接着跑,下一单来时 Busy 报"在忙(settle)"拒收)
		if (SettleAt.IsRunning) SettleAt.Stop();
		RecvOutcome = outcome; RecvReason = reason;
		ResumeBroom();
		DiagLog.Write($"[trade] 收:{outcome} {reason}");
	}

	// 收之前正在往虚空袋里腾地方
	static bool _rBag;

	static void ReceiverTick(Player p)
	{
		var g = _rFrom >= 0 ? Main.player[_rFrom] : null;
		if (g == null || !g.active) { RecvFinish("failed", "给东西的队友不在了"); return; }
		if (++_rFrames > MaxFrames) { RecvGiveUp($"等了 {MaxFrames / 60} 秒没交易成"); return; }
		// 【给的一方走远了就别干等】(11-20 联机第六天 bug 16:克 receive 站在 (3701,765) 等,鱼的 give 却在寻路去 1950 格外,
		// 克卡着不动、狩猎也停着等它,只能 /give_stop 绕)。队友离交易点 RecvFarCells 格以外、RecvFarFrames 帧没走近就放弃,告诉对方
		float far = Vector2.Distance(g.Center, new Vector2(_rCol * 16f + 8f, _rRow * 16f)) / 16f;
		if (far < _rBestFar - 3f) { _rBestFar = far; _rFarFrames = 0; }
		else if (far > RecvFarCells && ++_rFarFrames > RecvFarFrames)
		{ RecvGiveUp($"{g.name} 离交易点 {(int)far} 格,{RecvFarFrames / 60} 秒没走近,不等了"); return; }
		if (_rBag)
		{
			if (VoidBag.IsRunning) return;
			_rBag = false;
			_rStart = Have(p, _rType, true);   // 同种东西可能也存进袋子了,重新数
			if (Room(p, _rType) < Math.Max(1, _rCount))
			{
				Send(Ack, _rFrom, pk => { pk.Write(_rId); pk.Write("busy:背包满了,虚空袋也腾不出地方"); pk.Write(0); });
				RecvFinish("failed", "背包满了,存虚空袋没腾出地方:" + VoidBag.Reason);
				return;
			}
		}
		int got = Have(p, _rType, true) - _rStart;
		// 捡够了;或者捡到一些、脚边已经没有这种东西了(给的一方身上不够,扔的比说的少)
		if (got >= _rCount || (got > 0 && _rReadySent && _rFrames % 60 == 0 && !ItemNear(p, _rType)))
		{
			Send(Ack, _rFrom, pk => { pk.Write(_rId); pk.Write("got"); pk.Write(got); });
			RecvFinish("done", $"从 {g.name} 那里拿到 {Lang.GetItemNameValue(_rType)} x{got}");
			return;
		}
		// 飞行坐骑悬停站不稳,先下来(11-27 鱼骑着 UFO 收星云碎片,SettleAt 5 分钟一直超时重来)
		OffBroom(p);
		if (!_rReadySent && !Arrive(p, _rCol, _rRow, ref _rNavFrame, ref _rSettles, out string rf))
		{
			if (rf != null) { Send(Ack, _rFrom, pk => { pk.Write(_rId); pk.Write("busy:走不到交易位置"); pk.Write(0); }); RecvFinish("failed", rf); }
			return;
		}
		if (!_rReadySent) { _rReadySent = true; Send(Ack, _rFrom, pk => { pk.Write(_rId); pk.Write("ready"); pk.Write(0); }); }
	}

	// 【在忙时队友扔在脚边的】(11-18):推 trade_dropped 事件(agent 知道地上有给它的东西),然后看着:
	// 那一处 5 格内这种东西没了(原版吸进包了)回 got,DropWatchFrames 还在地上回 notpicked
	static int _dwFrom = -1, _dwId, _dwType, _dwX, _dwY, _dwN, _dwFrames, _dwStart;
	const int DropWatchFrames = 60 * 10, DropGoneFrames = 60 * 3;
	// 队友扔在脚边、正等着吸进包的那种物品(0 = 没有)。自动拾取的 only/skip/留格规则对它放行(11-19 LootPickup.Blocks)
	public static int DropWatchType => _dwFrom >= 0 ? _dwType : 0;

	static void OnDropped(int from, int id, string state, int n)
	{
		var parts = state.Split(':');
		if (parts.Length < 4 || !int.TryParse(parts[1], out int type) || !int.TryParse(parts[2], out int x) || !int.TryParse(parts[3], out int y)) return;
		string name = Main.player[from]?.name ?? "队友";
		string item = Lang.GetItemNameValue(type);
		_dwFrom = from; _dwId = id; _dwType = type; _dwX = x; _dwY = y; _dwN = n; _dwFrames = 0;
		_dwStart = Have(Main.LocalPlayer, type, true);
		DiagLog.Write($"[trade] {name} 看我在忙,把 {item} x{n} 扔在我脚边 ({x},{y})");
		EventBus.Emit("trade_dropped", "{\"from\":\"" + HttpServerSystem.JsonEscPublic(name) + "\",\"item\":\"" + HttpServerSystem.JsonEscPublic(item)
			+ "\",\"type\":" + type + ",\"count\":" + n + ",\"at\":[" + x + "," + y + "]"
			+ ",\"note\":\"你在忙,队友把东西扔在你脚边了;离得近原版会自己吸进包,没进包就 /loot_go {\\\"x\\\":" + x + ",\\\"y\\\":" + y + ",\\\"radius\\\":10,\\\"items\\\":[" + type + "]} 去捡\"}");
	}

	static void DropWatchTick()
	{
		if (_dwFrom < 0) return;
		_dwFrames++;
		bool left = false;
		var c = new Vector2(_dwX * 16f + 8f, _dwY * 16f + 8f);
		for (int i = 0; i < Main.maxItems && !left; i++)
		{
			var it = Main.item[i];
			if (it != null && it.active && it.type == _dwType && Vector2.Distance(it.Center, c) < 80f) left = true;
		}
		int from = _dwFrom, id = _dwId, n = _dwN;
		// 【12-02 克 K20:"它捡到了"其实没给到】以前只看"那一处 5 格内没这种东西了"就回 got:给的一方照我的旧位置扔到了主播脚边,
		// 主播捡走了(或者那一处离我太远本机根本没同步到),我这边照样回 got。现在核对自己背包(收藏的也算)这种东西多了没有:
		//   多了(够数,或那一处已经没了)→ got,报实际多了几个;那一处没了、背包也没多 → notpicked:gone(不是我捡的);到点还在地上 → notpicked
		var me = Main.LocalPlayer;
		int gained = me != null && me.active ? Have(me, _dwType, true) - _dwStart : 0;
		string item = Lang.GetItemNameValue(_dwType);
		if (gained > 0 && (gained >= n || !left && _dwFrames > 30 || _dwFrames > DropWatchFrames))
		{
			Send(Ack, from, pk => { pk.Write(id); pk.Write("got"); pk.Write(gained); });
			DiagLog.Write($"[trade] 队友扔在脚边的 {item} x{n} 进包了(背包多了 {gained} 个)");
			_dwFrom = -1;
		}
		else if (!left && gained <= 0 && _dwFrames > DropGoneFrames)
		{
			int far = me != null && me.active ? (int)(Vector2.Distance(me.Center, c) / 16f) : -1;
			string why = $"那一处 ({_dwX},{_dwY}) 看不到 {item} 了,我背包也没多(离我 {far} 格),不是我捡的";
			Send(Ack, from, pk => { pk.Write(id); pk.Write("notpicked:gone:" + why); pk.Write(n); });
			DiagLog.Write($"[trade] 队友说扔在我脚边的 {item} x{n}:{why}");
			_dwFrom = -1;
		}
		else if (_dwFrames > DropWatchFrames)
		{
			Send(Ack, from, pk => { pk.Write(id); pk.Write("notpicked"); pk.Write(n); });
			DiagLog.Write($"[trade] 队友扔在脚边的 {item} x{n} 10 秒还在地上 ({_dwX},{_dwY})");
			_dwFrom = -1;
		}
	}

	// 脚边 4 格内还有没有这种东西在地上(扔过来的还没捡完)
	static bool ItemNear(Player p, int type)
	{
		for (int i = 0; i < Main.maxItems; i++)
		{
			var it = Main.item[i];
			if (it != null && it.active && it.type == type && Vector2.Distance(it.Center, p.Center) < 64f) return true;
		}
		return false;
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		var p = Main.LocalPlayer;
		if (p == null || !p.active) return;
		if (IsRunning) GiverTick(p);
		QueueTick();   // 11-30 bug 13:连发的 /give 排队,上一单完了开下一单
		DropWatchTick();
		if (RecvRunning)
		{
			// 收的过程中 agent 自己发了别的任务:让给它,告诉给的一方
			string busy = Busy();
			// 11-30 bug 23:不再站到交易位了,但东西照收:回 "busy:accept:",给的一方跟到身边扔在脚边
			if (busy.Length > 0 && busy != "寻路") { Send(Ack, _rFrom, pk => { pk.Write(_rId); pk.Write("busy:accept:" + busy); pk.Write(0); }); RecvFinish("stopped", "自己有别的事(" + busy + "),不去交易位了,让队友跟到身边扔在脚边"); return; }
			if (!p.dead) ReceiverTick(p);
		}
	}

	public static string StatusJson() =>
		"{\"give\":{\"outcome\":\"" + Outcome + "\",\"running\":" + (IsRunning ? "true" : "false") + ",\"phase\":\"" + _ph + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason)
		+ "\",\"to\":\"" + HttpServerSystem.JsonEscPublic(_mate >= 0 && Main.player[_mate] != null ? Main.player[_mate].name : "")
		+ "\",\"item\":\"" + HttpServerSystem.JsonEscPublic(_itemName) + "\",\"count\":" + _count + ",\"given\":" + _given
		+ ",\"spot\":[" + _col + "," + _row + "],\"mate_state\":\"" + HttpServerSystem.JsonEscPublic(_mateState) + "\""
		+ ",\"favorited_ok\":" + (_fav ? "true" : "false") + ",\"broom_paused\":" + (_broomPaused ? "true" : "false")
		+ ",\"queued\":" + _queue.Count + ",\"queue\":" + QueueJson()
		+ ",\"mate\":" + MateJson(_mate)   // 12-04 #47:对方现在在哪(现读),pos_stale 看是不是旧坐标
		+ (_ph == Ph.WaitRoom ? ",\"waiting_room\":{\"mate_room\":" + _lastRoom + ",\"mate_free_slots\":" + _lastFree + ",\"need\":" + (_count - _given)
			+ ",\"waited_s\":" + _phFrames / 60 + ",\"max_s\":" + WaitRoomFrames / 60 + ",\"then\":\"" + _roomResume + "\"}" : "") + "}"
		+ ",\"receive\":{\"outcome\":\"" + RecvOutcome + "\",\"running\":" + (RecvRunning ? "true" : "false") + ",\"reason\":\"" + HttpServerSystem.JsonEscPublic(RecvReason)
		+ "\",\"spot\":[" + _rCol + "," + _rRow + "]}}";

	// /receive_status、/receive_stop(11-20 day6 bug 16:以前没有,/receive_stop 404,只能 /give_stop 顺带停)
	internal static bool Handles(string path) => path is "/give" or "/give_status" or "/give_stop" or "/receive_status" or "/receive_stop";

	internal static (int Status, string Body) Dispatch(string path, string payload)
	{
		string item = "", to = ""; int count = 0;
		bool keepFav = false;
		if (path == "/give")
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.TryGetProperty("item", out var iv)) item = iv.ValueKind == JsonValueKind.Number ? iv.GetRawText() : iv.GetString() ?? "";
				if (o.TryGetProperty("count", out var cv) && cv.ValueKind == JsonValueKind.Number) count = cv.GetInt32();
				if (o.TryGetProperty("to", out var tv) && tv.ValueKind == JsonValueKind.String) to = tv.GetString() ?? "";
				// 11-28:收藏格默认也给;{"keep_favorited":true} 不给收藏格;{"force":true} 一定给(压过 keep_favorited)
				if (o.TryGetProperty("keep_favorited", out var kf) && kf.ValueKind == JsonValueKind.True) keepFav = true;
				if (o.TryGetProperty("force", out var fv) && fv.ValueKind == JsonValueKind.True) keepFav = false;
			}
			catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }
			if (item.Length == 0) return Day2Http.Fail("bad_params", 400, "POST /give {\"item\":\"木材\",\"count\":50,\"to\":\"角色名(可省)\",\"keep_favorited\":false(true=收藏格不给)}");
		}
		bool ok = HttpServerSystem.OnMain(() =>
		{
			if (path == "/give_status" || path == "/receive_status") return (200, StatusJson());
			if (path == "/receive_stop") { if (RecvRunning) RecvGiveUp("叫停", "stopped"); return (200, StatusJson()); }
			if (path == "/give_stop")
			{
				// 11-30:排队的也一起清(不然停了这单,队里的下一单 3 帧后又开始)
				int dropped = _queue.Count; _queue.Clear();
				Stop("叫停" + (dropped > 0 ? $"(排队的 {dropped} 单也取消了)" : ""));
				if (RecvRunning) RecvFinish("stopped", "叫停");
				return (200, StatusJson());
			}
			// 【有单在跑就排队,不顶掉】(11-30 bug 13)
			if (IsRunning || _queue.Count > 0)
			{
				string now = IsRunning ? $"正在给 {(_mate >= 0 && Main.player[_mate] != null ? Main.player[_mate].name : "队友")} {_itemName} x{_count}" : "上一单刚结束,队里还有";
				return Enqueue(item, count, to, keepFav, out string qwhy, out int pos)
					? (200, "{\"accepted\":true,\"queued\":true,\"position\":" + pos + ",\"note\":\"" + HttpServerSystem.JsonEscPublic(
						$"{now},这一单排在第 {pos} 个,前面的给完自动接着给(不会顶掉前面的)。每单结束各推一条 task_done(task=give);/give_status 的 queue 看还排着哪些,/give_stop 连排队的一起取消")
						+ "\",\"status\":" + StatusJson() + "}")
					: (409, "{\"accepted\":false,\"reason\":\"" + HttpServerSystem.JsonEscPublic(qwhy) + "\"}");
			}
			return Start(item, count, to, out string why, keepFav)
				? (200, "{\"accepted\":true,\"to\":\"" + HttpServerSystem.JsonEscPublic(_mate >= 0 && Main.player[_mate] != null ? Main.player[_mate].name : "") + "\",\"picked\":\"" + HttpServerSystem.JsonEscPublic(PickNote)
					+ "\",\"note\":\"poll /give_status,结束有 task_done(task=give)。连发多个 /give 会排队按顺序给\",\"status\":" + StatusJson() + "}")
				: (409, "{\"accepted\":false,\"reason\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}");
		}, out var res, timeoutMs: 2500);
		return ok ? res : Day2Http.Fail("game_busy", 503);
	}
}
