using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.ID;

namespace AiTerra
{
	// 【撒旦军队(旧日军团,DD2Event)的原版事实】只读,不按键。方案和 IL 核对见 docs/DD2_PLAN.md。
	//   - 开始:右键水晶座(tile 466,5×4)。身上要有埃特尼亚水晶 3828、不在南瓜月/霜月、WouldFailSpawningHere 通过
	//   - 场地:StrayMethods.CheckArenaScore 从座子底往左右各派"10 格高的行人",只踩 SolidTile3(平台不算地面),两边都要 ≥60 格
	//   - 水晶 3 秒后用同一个行人(最远 120 格)在两头 +2/-2 放传送门 549
	//   - 怪只在"离它 200px 内的玩家"和水晶里挑近的,否则奔水晶;水晶被碰一下 20 帧无敌
	//   - 进行中:水晶 + 两门外包框外扩 50 格(DD2Event.ArenaHitbox)里玩家 noBuilding,不能挖放
	// 现有代码别的地方都靠 Main.invasionType 认事件,撒旦军队不设它,所以统一从这里问
	public static class Dd2
	{
		public const int Crystal = NPCID.DD2EterniaCrystal;      // 548
		public const int Portal = NPCID.DD2LanePortal;           // 549
		public const int Bartender = NPCID.DD2Bartender;         // 550
		public const int CrystalItem = ItemID.DD2ElderCrystal;   // 3828
		public const int StandItem = ItemID.DD2ElderCrystalStand; // 3816
		public const int Medal = ItemID.DefenderMedal;           // 3817
		public const int Mana = ItemID.DD2EnergyCrystal;         // 3822
		public const int StandTile = TileID.ElderCrystalStand;   // 466
		public const int StandW = 5, StandH = 4;
		// 原版 WouldFailSpawningHere:两边各要走满这么多格
		public const int NeedEachSide = 60;
		// 原版 FindArenaHitbox:外包框四边各外扩 50 格
		public const int ZoneMarginCells = 50;

		// 事件在打(原版 Ongoing),而且没输没赢
		public static bool Ongoing => DD2Event.Ongoing;
		public static bool Active => DD2Event.Ongoing && !Lost && !Won && CrystalIndex() >= 0;
		// 【联机客户端判输赢】(11-19 联机第五天 克 bug 1:第二场 T2 打赢了,/dd2_status 和 task_done 都报 lost)。
		// IL 核对:WonThisRun 只在 StartVictoryScene 里设、LostThisRun 只在 ReportLoss 里设,两个都只在服务器(单机)上跑
		// (StartVictoryScene 由 Difficulty_N_GetRequiredWaveKills ← CheckProgress 调,CheckProgress 开头 netMode==1 就 return;
		// ReportLoss 在水晶 AI 里包着 netMode!=1),也不进任何同步包 —— 联机客户端上这两个永远是 false。
		// 客户端能看到的是水晶 548 的 ai[1]:StartVictoryScene 设 ai[1]=2(胜利动画)、checkDead 设 ai[1]=1(碎裂动画),都 netUpdate,
		// 水晶 netAlways,离多远都同步。两种动画都是每帧 life=lifeMax、ai[0] 数到 600 才 StopInvasion,所以"水晶不见了"分不出输赢。
		// 胜利动画放完那一帧客户端本地也跑 StopInvasion(true)(先把 Ongoing 置 false)再 checkDead —— 本地会把 ai[1] 从 2 改成 1,
		// 所以这里只在 Ongoing 时认,真正的结论由 Dd2Watch 记"第一次看到"的那个
		static bool MpClient => Main.netMode == NetmodeID.MultiplayerClient;
		public static bool Lost => DD2Event.LostThisRun || MpClient && DD2Event.Ongoing && CrystalState == 1;
		public static bool Won => DD2Event.WonThisRun || MpClient && DD2Event.Ongoing && CrystalState == 2;
		// 原版 WinInvasionInternal 赢了掉几枚奖章(OngoingDifficulty 1/2/3 → DropMedals 3/15/60,IL 核对)
		public static int WinMedals(int tier) => tier switch { 1 => 3, 2 => 15, 3 => 60, _ => 0 };
		// 波间休息剩几帧(原版 _timeLeftUntilSpawningBegins)。>0 = 不出怪
		public static int BreakLeft => DD2Event.TimeLeftBetweenWaves;
		// 联机客户端上 NPC.waveNumber 一直是 0(服务器变量,11-18 MPTest 实测两边全程"第0波");客户端读原版同步过来的入侵进度条波次
		public static int Wave => Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient ? Main.invasionProgressWave : NPC.waveNumber;

		// 开打那一刻原版 FindProperDifficulty 会选哪一档
		public static int TierNow => Main.hardMode && NPC.downedGolemBoss ? 3 : Main.hardMode && NPC.downedMechBossAny ? 2 : 1;
		public static int Tier => DD2Event.Ongoing ? DD2Event.OngoingDifficulty : TierNow;
		public static int Waves(int tier) => tier == 1 ? 5 : 7;

		// Difficulty_N_GetRequiredWaveKills(第 N 波要多少分)。T3 第 7 波是打 Betsy,进度 = 她掉的血 %
		static readonly int[][] Need =
		{
			new[] { 60, 80, 100, 120, 140 },
			new[] { 60, 80, 100, 120, 140, 180, 220 },
			new[] { 60, 80, 100, 120, 140, 180, 100 },
		};
		public static int NeedOf(int tier, int wave) => tier is >= 1 and <= 3 && wave >= 1 && wave <= Need[tier - 1].Length ? Need[tier - 1][wave - 1] : 0;
		// 每只怪算几分(GetMonsterPointsWorth):专家、大师 2,普通 1
		public static int PointsPerKill => Main.expertMode ? 2 : 1;

		// 水晶血(SetDefaults 548):T1 1000 / T2 3000 / T3 5000,大师 ×3,专家 ×2
		public static int CrystalLifeOf(int tier) => (tier == 3 ? 5000 : tier == 2 ? 3000 : 1000) * (Main.masterMode ? 3 : Main.expertMode ? 2 : 1);

		// 奖章(CheckProgress 里进第几波掉几枚 + WinInvasionInternal 赢了掉几枚)
		public static string MedalNote(int tier) => tier switch
		{
			1 => "进第4、5波各1枚,赢了3枚,共5",
			2 => "进第5/6/7波各1/3/6枚,赢了15枚,共25",
			_ => "进第4/5/6/7波各1/3/11/25枚,赢了60枚,共100",
		};

		// 埃特尼亚水晶的价钱(NPCShopDatabase.RegisterBartender 的回调,还要乘 NPC 心情系数)
		public static int CrystalPriceCopper => NPC.downedGolemBoss ? 40000 : NPC.downedMechBossAny ? 10000 : 2500;

		// ── 场上的东西 ──

		public static int CrystalIndex()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == Crystal) return i;
			return -1;
		}

		public static NPC CrystalNpc { get { int i = CrystalIndex(); return i >= 0 ? Main.npc[i] : null; } }

		// 水晶在碎(ai[1]=1)或在放胜利动画(ai[1]=2)
		public static int CrystalState => CrystalNpc is NPC c ? (int)c.ai[1] : -1;

		public static List<NPC> Portals()
		{
			var l = new List<NPC>();
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == Portal) l.Add(Main.npc[i]);
			return l;
		}

		// 撒旦军队的敌怪(不含水晶和门)
		public static bool IsFoe(NPC n) =>
			n != null && n.active && n.life > 0 && !n.friendly && n.type != Crystal && n.type != Portal
			&& n.type >= 0 && n.type < NPCID.Sets.BelongsToInvasionOldOnesArmy.Length && NPCID.Sets.BelongsToInvasionOldOnesArmy[n.type];

		public static int FoeCount()
		{
			int k = 0;
			for (int i = 0; i < Main.maxNPCs; i++) if (IsFoe(Main.npc[i])) k++;
			return k;
		}

		// 这只正冲着水晶去(原版 TargetClosestOldOnesInvasion 选中了水晶)
		public static bool TargetsCrystal(NPC n)
		{
			if (n == null || !n.HasNPCTarget) return false;
			int t = n.TranslatedTargetIndex;
			return t >= 0 && t < Main.maxNPCs && Main.npc[t].active && Main.npc[t].type == Crystal;
		}

		// 不杀它这一波过不去的:黑暗法师(T1 第5波、T3)、食人魔(T2 第7波、T3)、Betsy(T3 第7波)
		public static bool GateFoe(int type) => type is NPCID.DD2DarkMageT1 or NPCID.DD2DarkMageT3
			or NPCID.DD2OgreT2 or NPCID.DD2OgreT3 or NPCID.DD2Betsy;

		// ── 不能建造区 ──

		// 原版 FindArenaHitbox 的框(px);事件不在打时原版不清它,所以先看 Ongoing
		public static bool ZoneOn => DD2Event.Ongoing && DD2Event.ArenaHitbox.Width > 0 && DD2Event.ArenaHitbox.Height > 0;
		public static bool InZone(int tx, int ty) => ZoneOn && DD2Event.ArenaHitbox.Contains(tx * 16 + 8, ty * 16 + 8);
		public static Rectangle ZoneTiles => ZoneOn
			? new Rectangle(DD2Event.ArenaHitbox.X / 16, DD2Event.ArenaHitbox.Y / 16, DD2Event.ArenaHitbox.Width / 16 + 1, DD2Event.ArenaHitbox.Height / 16 + 1)
			: Rectangle.Empty;

		// 这趟寻路要不要强制不挖不搭:事件在打,起点或终点在框里(人已经 noBuilding 也算)
		public static bool ForcesNoBuild(int goalX, int goalY)
		{
			if (!ZoneOn) return false;
			var p = Main.LocalPlayer;
			if (p != null && p.active && (p.noBuilding || InZone((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f)))) return true;
			return InZone(goalX, goalY);
		}

		// ── 水晶座 ──

		// 这一格是水晶座的哪一块 → 座子左上角
		public static bool StandAt(int x, int y, out Point topLeft)
		{
			topLeft = default;
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile || t.TileType != StandTile) return false;
			topLeft = new Point(x - t.TileFrameX / 18 % StandW, y - t.TileFrameY / 18 % StandH);
			return true;
		}

		// 以 (cx,cy) 为中心 r 格内的水晶座(左上角),近的在前
		public static List<Point> StandsNear(int cx, int cy, int r)
		{
			var seen = new HashSet<Point>();
			for (int x = System.Math.Max(1, cx - r); x <= System.Math.Min(Main.maxTilesX - 2, cx + r); x++)
				for (int y = System.Math.Max(1, cy - r); y <= System.Math.Min(Main.maxTilesY - 2, cy + r); y++)
					if (StandAt(x, y, out var tl)) seen.Add(tl);
			return seen.OrderBy(q => System.Math.Abs(q.X - cx) + System.Math.Abs(q.Y - cy)).ToList();
		}

		// 【世界里只留一个座子】(11-11 主播:"撒旦军团的底座不要放置两个,当世界已经有了一个的情况下,提示位置并且禁止放置第二个")。
		// 整个世界扫一遍水晶座,返回所有座子的左上角。8400×2400 一次几十毫秒,只在要放座子 / 开打前调
		public static List<Point> StandsInWorld()
		{
			var seen = new List<Point>();
			for (int x = 1; x < Main.maxTilesX - 1; x++)
				for (int y = 1; y < Main.maxTilesY - 1; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || t.TileType != StandTile) continue;
					if (t.TileFrameX / 18 % StandW != 0 || t.TileFrameY / 18 % StandH != 0) continue;   // 只认左上角那格
					seen.Add(new Point(x, y));
				}
			return seen;
		}

		// 世界里已经有座子就给出它的点位说明(click = 第一个座子的点位);没有返回 null
		public static string ExistingStandNote(out Point click)
		{
			click = default;
			var all = StandsInWorld();
			if (all.Count == 0) return null;
			click = ClickCell(all[0]);
			string list = string.Join("、", all.Select(s => $"({ClickCell(s).X},{ClickCell(s).Y})"));
			return $"世界里已经有埃特尼亚水晶座了,在 {list},不放第二个:要在那里打就 /dd2_start 给 x,y 指到它,换地方先把旧座子挖掉";
		}

		// 放置接口(PlaceAnywhere/PlaceAction/PlaceCoordinator)开工前调:要放的是水晶座、世界里已经有了 → 拒绝并报位置。
		// 只拦机器人的放置,主播手动放不管
		// 按物品名字/id 查:"3816" 这种数字 id 背包格解析不出来(PlaceAnywhere 那条 _wantTile 是 -1,测试时漏拦)
		public static bool BlockSecondStand(string itemName, out string why)
		{
			why = "";
			string s = (itemName ?? "").Trim();
			int id = int.TryParse(s, out int n) ? n : HttpServerSystem.ResolveItemNamePublic(s);
			if (id <= 0 || id >= Terraria.ModLoader.ItemLoader.ItemCount) return false;
			return BlockSecondStand(Terraria.ID.ContentSamples.ItemsByType.TryGetValue(id, out var it) ? it.createTile : -1, out why);
		}

		public static bool BlockSecondStand(int createTile, out string why)
		{
			why = "";
			if (createTile != StandTile) return false;
			string note = ExistingStandNote(out _);
			if (note == null) return false;
			why = "second_stand: " + note;
			DiagLog.Write($"[dd2] 拒绝放第二个水晶座:{note}");
			return true;
		}

		// 座子中间那一列、最底下那一行:右键点这格,原版 WouldFailSpawningHere 也拿这一行算
		public static Point ClickCell(Point topLeft) => new(topLeft.X + StandW / 2, topLeft.Y + StandH - 1);

		// ── 场地检查(原版行人) ──

		public sealed class SiteReport
		{
			public bool Ok;
			public int X, Y;               // 点的那格(座子中间列、最底行)
			public int Left, Right;        // 行人往左、往右走了几格
			public int PortalL, PortalR;   // 预计两个门的列(原版水晶 AI:左端 +2、右端 -2)
			public int PortalLRow, PortalRRow;
			public Rectangle Zone;         // 预计不能建造的框(格)
			public string Why = "";
		}

		// 原版:Player.TileInteractionsUse 拿点的那一列 + 座子最底行调 WouldFailSpawningHere;
		// 水晶出来 3 秒后从它脚下再跑一遍 CheckArenaScore,左端 +2、右端 -2 放门
		public static SiteReport Check(int x, int y)
		{
			var r = new SiteReport { X = x, Y = y };
			if (!Predicates.InBounds(x, y)) { r.Why = "出界"; return r; }
			bool fail = DD2Event.WouldFailSpawningHere(x, y);
			StrayMethods.CheckArenaScore(new Point(x, y).ToWorldCoordinates(), out Point l, out Point rt, 5, 10);
			r.Left = x - l.X; r.Right = rt.X - x;
			r.PortalL = l.X + 2; r.PortalR = rt.X - 2;
			r.PortalLRow = l.Y; r.PortalRRow = rt.Y;
			r.Ok = !fail;
			if (fail)
				r.Why = $"原版场地检查不过:左边走了{r.Left}格、右边{r.Right}格,两边都要≥{NeedEachSide}"
					+ "(行人 10 格高,上台阶≤3、往下≤6~8,只踩实心方块,平台不算地面)";
			// 门 78×130px(底边在门那一格的底),水晶 40×40,外包框四边各 +50 格
			int top = System.Math.Min(System.Math.Min(r.PortalLRow, r.PortalRRow) - 9, y - StandH - 3);
			int bottom = System.Math.Max(System.Math.Max(r.PortalLRow, r.PortalRRow), y) + 1;
			r.Zone = new Rectangle(r.PortalL - 3 - ZoneMarginCells, top - ZoneMarginCells,
				r.PortalR - r.PortalL + 6 + 2 * ZoneMarginCells, bottom - top + 2 * ZoneMarginCells);
			return r;
		}

		// ── 找能放座子的地方 ──

		public sealed class Spot
		{
			public int X, Y;              // 点的那格(座子中间列、最底行)
			public SiteReport Report;
		}

		static bool Free(int x, int y) => Predicates.InBounds(x, y) && (!Main.tile[x, y].HasTile || Main.tileCut[Main.tile[x, y].TileType]);

		// x0..x1 每 step 列,从 yTop 往下找第一处:5×4 空着、底下 5 格是实心地(SolidTile3,平台不算,原版行人只认这个),
		// 跑原版行人检查。过的按"短的那边走得远"排,不过的也留着看差多少
		public static List<Spot> Scan(int x0, int x1, int yTop, int yBottom, int step = 2)
		{
			var list = new List<Spot>();
			for (int x = x0; x <= x1; x += System.Math.Max(1, step))
			{
				for (int y = yTop; y <= yBottom; y++)
				{
					bool floor = true, space = true;
					for (int i = -StandW / 2; i <= StandW / 2 && floor; i++) floor = WorldGen.SolidTile3(x + i, y + 1);
					if (!floor) continue;
					for (int i = -StandW / 2; i <= StandW / 2 && space; i++)
						for (int j = 0; j < StandH && space; j++) space = Free(x + i, y - j);
					if (!space) continue;
					list.Add(new Spot { X = x, Y = y, Report = Check(x, y) });
					break;
				}
			}
			return list.OrderByDescending(s => s.Report.Ok).ThenByDescending(s => System.Math.Min(s.Report.Left, s.Report.Right)).ToList();
		}

		// 热键栏里要弹药的武器各还剩多少发(11-09 第六、七场:巨兽鲨子弹打光,只剩镰刀当近战挥,人在水晶旁被标枪扎死)
		public static List<(string Gun, int Ammo)> AmmoReport(Player p)
		{
			var l = new List<(string, int)>();
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.useAmmo <= 0 || it.damage <= 0) continue;
				int n = 0;
				for (int j = 0; j < 58; j++)
				{
					var a = p.inventory[j];
					if (a == null || a.IsAir || a.ammo != it.useAmmo || a.ammo <= 0) continue;
					// 无尽火枪袋、无尽箭袋这类不消耗的:算无限
					if (!a.consumable) { n = int.MaxValue; break; }
					n += a.stack;
				}
				l.Add((it.Name, n));
			}
			return l;
		}

		// ── 杂项 ──

		public static int Count(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) n += p.inventory[i].stack;
			return n;
		}

		public static NPC BartenderNpc()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == Bartender) return Main.npc[i];
			return null;
		}

		// 离这一格最近的晶塔(格,曼哈顿);没有 = -1
		public static int NearestPylon(int x, int y, out Point at)
		{
			at = default;
			int best = -1;
			foreach (var py in Main.PylonSystem.Pylons)
			{
				int d = System.Math.Abs(py.PositionInTiles.X - x) + System.Math.Abs(py.PositionInTiles.Y - y);
				if (best >= 0 && d >= best) continue;
				best = d; at = new Point(py.PositionInTiles.X, py.PositionInTiles.Y);
			}
			return best;
		}

		// 地上的奖章:水晶 r 格内有几枚(DropMedals 掉在水晶身上)
		public static int MedalsOnGround(Vector2 at, float rCells) => OnGround(Medal, at, rCells);

		// 地上 type 这种东西在 at 周围 r 格内一共几个
		public static int OnGround(int type, Vector2 at, float rCells)
		{
			int n = 0;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it.active && it.type == type && Vector2.Distance(it.Center, at) <= rCells * 16f) n += it.stack;
			}
			return n;
		}

		// 【测试用:让服务器按原版路子直接赢/输】(11-19 联机第五天 bug 1:联机打满 7 波才能验一次输赢判定,太贵)。
		// 单机直接调;联机客户端由 /debug_dd2 发 DebugTime 的包("dd2_win"/"dd2_lose")给服务器,在服务器上调:
		//   赢:DD2Event.StartVictoryScene()(原版最后一波打完 CheckProgress 调的就是它)→ 水晶 ai[1]=2 放 10 秒胜利动画
		//       → StopInvasion(true) → WinInvasionInternal 掉胜利奖章(DropItemInstanced,每人一份)+ 广播 DungeonDefenders2.InvasionWin
		//   输:水晶 life=0 + checkDead()(原版挨打打死走的就是这条)→ ai[1]=1 碎裂动画 → ReportLoss → 30 帧后广播 InvasionLose
		// 事件没在打、场上没水晶就什么都不做
		public static string DebugForceEnd(bool win)
		{
			if (!DD2Event.Ongoing) return "事件没在打";
			int ci = NPC.FindFirstNPC(Crystal);
			if (ci < 0) return "场上没有水晶";
			var c = Main.npc[ci];
			if (c.ai[1] != 0f) return $"水晶已经在放动画(ai[1]={c.ai[1]:0})";
			if (win) DD2Event.StartVictoryScene();
			else
			{
				c.life = 0;
				c.checkDead();
				c.netUpdate = true;
			}
			DiagLog.Write($"[dd2] debug:{(win ? "直接赢(StartVictoryScene)" : "水晶血清零(checkDead)")} netMode={Main.netMode}");
			return win ? "已调 StartVictoryScene" : "已把水晶打碎";
		}
	}

	// 【撒旦军队的胜负信号】(11-19 联机第五天 克 bug 1)。只记录、不做决定,Dd2Defense 按开打那一帧以后的信号判输赢:
	//   1) 原版胜负公告:WinInvasionInternal / LoseInvasionMessage 都走 WorldGen.BroadcastText(IL 核对):
	//      单机 Main.NewText(文字),服务器 ChatHelper.BroadcastChatMessage(NetworkText.FromKey(key)) → 客户端 ChatHelper.DisplayMessage(作者 255)。
	//      key:赢 "DungeonDefenders2.InvasionWin"(胜利动画放完、奖章掉下那一刻)、输 "DungeonDefenders2.InvasionLose"(水晶碎后 30 帧,
	//      UpdateTime 里 _timeLeftUntilSpawningBegins 数到 0 且 LostThisRun)。广播给所有人,人死着、离得远都收得到
	//   2) 水晶 ai[1] 第一次变成 2(胜利动画)/1(碎裂动画)的那一帧:PostUpdateNPCs 每帧看,人死着(SetControls 不跑)也照看。
	//      只在 Ongoing 时认(胜利动画放完客户端本地先 Ongoing=false 再 checkDead 把 2 改成 1,那一下不算)
	// 写法照 Perception/BossDefeat.cs(同样挂 DisplayMessage 认 key,联机测过)
	public class Dd2Watch : Terraria.ModLoader.ModSystem
	{
		public const string WinKey = "DungeonDefenders2.InvasionWin", LoseKey = "DungeonDefenders2.InvasionLose";
		// 收到/看到时的 Main.GameUpdateCount,0 = 没有
		public static uint WinAnnounceTick, LoseAnnounceTick, CrystalWinTick, CrystalLoseTick;
		static int _prevState;
		static System.Reflection.FieldInfo _textF;

		public override void Load()
		{
			if (Main.dedServ) return;
			_textF = typeof(Terraria.Localization.NetworkText).GetField("_text", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
			Terraria.Chat.On_ChatHelper.DisplayMessage += OnDisplay;
		}

		public override void Unload()
		{
			if (Main.dedServ) return;
			Terraria.Chat.On_ChatHelper.DisplayMessage -= OnDisplay;
			WinAnnounceTick = LoseAnnounceTick = CrystalWinTick = CrystalLoseTick = 0;
			_prevState = 0;
		}

		public override void OnWorldLoad() { WinAnnounceTick = LoseAnnounceTick = CrystalWinTick = CrystalLoseTick = 0; _prevState = 0; }

		static void OnDisplay(Terraria.Chat.On_ChatHelper.orig_DisplayMessage orig, Terraria.Localization.NetworkText text, Color color, byte author)
		{
			orig(text, color, author);
			try
			{
				if (Main.netMode != NetmodeID.MultiplayerClient || author != 255 || text == null || _textF == null) return;
				string key = _textF.GetValue(text) as string;
				if (key == WinKey) { WinAnnounceTick = System.Math.Max(1u, Main.GameUpdateCount); DiagLog.Write($"[dd2] 收到原版胜利公告:{text}"); }
				else if (key == LoseKey) { LoseAnnounceTick = System.Math.Max(1u, Main.GameUpdateCount); DiagLog.Write($"[dd2] 收到原版失败公告:{text}"); }
			}
			catch (System.Exception e) { DiagLog.Write("[dd2] 公告钩子出错: " + e.Message); }
		}

		public override void PostUpdateNPCs()
		{
			if (Main.dedServ) return;
			if (!DD2Event.Ongoing) { _prevState = 0; return; }
			int s = Dd2.CrystalState;
			if (s == _prevState) return;
			if (s == 2) { CrystalWinTick = System.Math.Max(1u, Main.GameUpdateCount); DiagLog.Write("[dd2] 水晶开始放胜利动画(ai[1]=2)"); }
			else if (s == 1) { CrystalLoseTick = System.Math.Max(1u, Main.GameUpdateCount); DiagLog.Write("[dd2] 水晶开始碎裂动画(ai[1]=1)"); }
			_prevState = s;
		}
	}
}
