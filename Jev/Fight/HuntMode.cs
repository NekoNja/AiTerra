using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【狩猎模式】(11-07 主播:打事件时怪散在各处,要配合寻路去找附近的怪打)。/hunt {"on":true} 开,默认关,重启恢复关。
	// 开着时每 CheckTicks 看一眼:
	//   已经在打(Combat 有目标、看得见、EngageCells 格内) → 不动;正在为狩猎寻路就停下,交给 Combat 和走位
	//   没在打 → 找 RadiusCells 格内最近的敌怪,寻路过去。只走现成的路:不挖、不搭方块(主播 11-07 定)
	//   目标死了/没了换一只;跑远了(离寻路目标 RetargetCells 格以上)隔 RetargetTicks 重新寻路;
	//   寻路失败的怪拉黑 BlacklistTicks,换别的
	// 别人在寻路(agent 的 tb_nav、回城这类)时不插手,也不停别人的
	// 11-26 定点狩猎(锚点模式)在 HuntAnchor.cs(同一个 partial class)
	public static partial class HuntMode
	{
		public static bool On;
		public static int RadiusCells = 80;
		// 【按原版刷怪框找怪】(11-23 主播:"刷怪模式范围有多少,我希望能根据生成范围来界定 hunter 范围")。默认开:
		// 找怪的范围 = 原版生成框(HuntRange,±84×±47~52 格)每边再放 RangeMarginCells 格(刷出来以后会走动),框外的怪本来就是别人的/快消失的。
		// 以前是 80 格圆 + 上下只看 25 行:地下竖着刷在 39~52 行的怪一只都不追。/hunt {"radius":N} 改回旧的"圆 + 25 行";{"range":"spawn"} 回到刷怪框
		public static bool SpawnRange = true;
		public static int RangeMarginCells = 10;
		// 【地下狩猎】(11-19 主播 二·补4:"可以挖掘方块到附近怪物,但注意不要在出生点附近乱挖,或者微光挖漏了")。
		// /hunt {"on":true,"dig":true}(或 "mode":"underground")开,默认关,重启恢复关。只在人在地下(worldSurface 以下)时生效,
		// 到地表退回普通狩猎(不挖不搭)。寻路允许挖,不放方块不放绳(noPlace);每只怪最多挖 DigCapCells 格,追不到拉黑换下一只;
		// 禁挖区(出生点、NPC 家、晶塔、微光、蓝图、直通车井、暗影珠/球茎/祭坛/箱子/神庙/蜂巢)只给狩猎发的这一趟,见 Nav/Game/DigGuard.cs。
		// 禁挖区里是"不挖"不是"不去":照常走、飞、钩过去打
		// 11-23 主播:"我希望地下刷怪模式为默认模式" —— 默认开({"dig":false} 关,重启恢复开)。
		// 11-22 直播鱼在雪原地下 (2401,726) 一个小空腔里开着普通狩猎,不挖哪儿都去不了,一连十几只"no_route Exhausted 展开 6~10"全拉黑,站着不动
		public static bool Dig = true;
		public static int DigCapCells = 40;
		const int DigBlacklistTicks = 1200;   // 挖着也追不到的(超上限、没路):拉黑 20 秒,重算多半还是一样
		static int _targetDug;                // 这只怪已经挖掉的格数(同一只怪跑远了重发寻路,额度接着算)
		static bool _ourDig;                  // 我们这一趟是挖着去的
		// 统计(/hunt 状态里报,和普通狩猎比效率):开着的时长、打死几只、发了几趟寻路、挖着去的几趟、一共挖了几格
		static uint _statSince;
		static int _statKills, _statNavs, _statDigNavs, _statDug, _statNoRoute;
		static readonly Dictionary<int, int> _hitBy = new();   // 我打过的怪(whoAmI → type),死了记一只
		const int EngageCells = 25;
		const int CheckTicks = 30;
		const int RetargetCells = 8;
		const int RetargetTicks = 120;
		// 自己那趟还在规划:不换目标(11-19 二·补5 A 定 6 秒)。11-23:地下狩猎的规划常要 4~8 秒("地图不完整,扩大快照重搜"),
		// 11-22 直播鱼追亡灵维京海盗 6 秒一次"目标跑远了"把还没出结果的规划顶掉,连着 15 趟、90 秒一步没走;改成最多等 20 秒(寻路自己 12 秒就报 budget)
		const int PlanHoldTicks = 1200;
		const int BlacklistTicks = 300;   // 5 秒:拉黑太久人就闲着(11-07 主播)
		const int SwitchCells = 5;        // 有比当前目标近这么多格的就换
		const int WindowRows = 25;
		const float LowHpFrac = 0.35f;
		// 狩猎只给这么快就到的弹幕让路(入侵里子弹一直在飞,按走位的 45 帧算会一直停着不动)
		const int YieldShotTicks = 30;

		// 【只在某片墙上狩猎】(11-20 联机第六天 BUGS 22 + 主播#8):神庙里狩猎去追门外的史莱姆之母、地牢边上追洞穴蝙蝠/水母,
		// 半径缩小了附近没怪就站着不动,agent 只好自己在地牢里来回发寻路(看着就是"在附近打转")。
		// /hunt {"walls":"temple"}(= 丛林蜥蜴砖墙)/"dungeon"(所有地牢墙)/"brick|slab|tile"(地牢三类)/墙 id/WallID 英文名;"off" 取消。
		// 开着时只挑身子(中心、脚、头任一格)背后是这种墙的怪;附近没有就在这片墙里巡逻(Patrol,默认开):
		// 挑一处这种墙前能站、离人 PatrolMinCells 格以上、最近没去过的地方走过去(不挖不搭),走着看到怪就转去打
		static HashSet<int> _walls;          // 墙 id;null/空 = 不按 id
		static int _wallKind = -2;           // 地牢墙种类 0/1/2;-1 = 所有地牢墙;-2 = 不按地牢种类
		static string _wallsLabel = "";
		public static bool RegionOn => _walls != null && _walls.Count > 0 || _wallKind >= -1;
		public static bool Patrol = true;
		static bool _patrolling;
		static Point _patrolGoal;
		static readonly List<Point> _visited = new();
		const int PatrolMinCells = 20, VisitedKeep = 10, VisitedCells = 16;
		static int _statPatrols, _statPatrolFails;
		// 【扫帚模式】(11-20,见 BroomRide):_ourFly = 我们这一趟是骑扫帚直飞(不是 RecedingNav);飞不过去以后 FlyBanTicks 内改走寻路
		static bool _ourFly;
		static uint _flyBanUntil;
		static int _flyFails0, _statFlies;
		const int FlyBanTicks = 300;

		// 【事件大怪优先】(11-20 BUGS 9:霜月一晚狩猎只打小怪,冰雪女王/圣诞坦克/常绿尖叫怪一只没打)。
		// 原因:选目标按"距离 − 事件分加分",加分封顶 45 格,小怪近得多;追大怪的路上 Combat 打上身边的小怪(25 格内看得见)狩猎就停下,
		// 小怪无穷无尽,永远走不到大怪那儿。现在:事件期间这些怪选目标时再减 EventBossCells 格;
		// 追着它的时候,只有怪贴身(走位该接管,Dodge.FoeClose)才停下,25 格内打得到的小怪边走边打(Combat 照常开火)
		public static bool EventFirst = true;
		const float EventBossCells = 100f;
		// 看不见的(隔着墙/地板)排后一点:地牢一层一层的,直线近的常常在另一层要绕一大圈(11-19 地牢 23:2x 来回换目标)
		const float HiddenCells = 6f;

		public static bool EventBoss(NPC n)
		{
			if (n == null || !n.active) return false;
			switch (n.type)
			{
				case Terraria.ID.NPCID.MourningWood: case Terraria.ID.NPCID.Pumpking: case Terraria.ID.NPCID.HeadlessHorseman:
					return Main.pumpkinMoon;
				case Terraria.ID.NPCID.Everscream: case Terraria.ID.NPCID.IceQueen: case Terraria.ID.NPCID.SantaNK1:
					return Main.snowMoon;
				case Terraria.ID.NPCID.Mothron:
					return Main.eclipse;
				case Terraria.ID.NPCID.PirateShip: case Terraria.ID.NPCID.PirateShipCannon: case Terraria.ID.NPCID.PirateCaptain:
				case Terraria.ID.NPCID.MartianSaucerCore: case Terraria.ID.NPCID.GoblinSummoner:
					return Main.invasionType > 0;
			}
			return false;
		}

		static bool WallIn(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			int w = Main.tile[x, y].WallType;
			if (w <= 0) return false;
			if (_walls != null && _walls.Contains(w)) return true;
			if (_wallKind == -1) return Farm.DungeonWallKind(w) >= 0;
			return _wallKind >= 0 && Farm.DungeonWallKind(w) == _wallKind;
		}

		static bool NpcInRegion(NPC n)
		{
			int x = (int)(n.Center.X / 16f);
			return WallIn(x, (int)(n.Center.Y / 16f)) || WallIn(x, (int)((n.position.Y + n.height - 1f) / 16f)) || WallIn(x, (int)((n.position.Y + 1f) / 16f));
		}

		// 返回 null = 设好了;否则是错误说明
		public static string SetWalls(string q)
		{
			q = (q ?? "").Trim();
			string s = q.ToLowerInvariant();
			if (s is "" or "off" or "none" or "all" or "不限")
			{
				if (RegionOn) DiagLog.Write($"[hunt] 不再限墙(原来 {_wallsLabel})");
				_walls = null; _wallKind = -2; _wallsLabel = ""; _visited.Clear();
				return null;
			}
			HashSet<int> walls; int kind;
			if (s is "temple" or "神庙" or "lihzahrd" or "丛林蜥蜴") { Farm.ParseWalls("lihzahrd", out walls, out kind); q = "神庙(丛林蜥蜴砖墙)"; }
			else if (s is "dungeon" or "地牢") { walls = null; kind = -1; q = "地牢(所有地牢墙)"; }
			else if (!Farm.ParseWalls(q, out walls, out kind)) return "unknown_wall(给 temple/dungeon/brick/slab/tile、墙 id 或 WallID 英文名)";
			_walls = walls != null && walls.Count > 0 ? walls : null;
			_wallKind = kind >= -1 ? kind : -2;
			_wallsLabel = q + (_walls != null ? "[" + string.Join(",", _walls) + "]" : "");
			_visited.Clear();
			DiagLog.Write($"[hunt] 只打背后是 {_wallsLabel} 的怪;附近没有就{(Patrol ? "在这片墙里巡逻" : "原地等")}");
			return null;
		}

		public static string Last = "off";
		static int _target = -1;
		static Point _goal, _tgtAt;   // 寻路目标(站位)、发起寻路时怪在哪
		static bool _ourNav;
		static uint _navAt, _lastCheck;
		static readonly Dictionary<int, uint> _blacklist = new();

		public static void SetOn(bool on)
		{
			if (On == on) return;
			On = on;
			var lp = Main.LocalPlayer;
			DiagLog.Write($"[hunt] {(on ? "开" : "关")} 范围 {(lp != null && lp.active ? RangeLabel(lp) : $"半径 {RadiusCells} 格")}{(Dig ? $" 地下狩猎(人在地下就挖,每只最多 {DigCapCells} 格)" : " 不挖")}");
			RetreatReset();
			if (on) { ResetStats(); ClearReset(); _idleSince = 0; _relocVisited.Clear(); _relocStreak = 0; _relocKills0 = 0; _leash = 0; _anchorNav = false; _noNewTargets = false; }
			if (!on) { StopOurNav("关了"); _target = -1; Last = "off"; _leash = 0; _anchorNav = false; }
		}

		public static void SetDig(bool dig)
		{
			if (Dig == dig) return;
			Dig = dig;
			DiagLog.Write($"[hunt] 地下狩猎 {(dig ? "开" : "关")}(每只最多挖 {DigCapCells} 格,禁挖区 出生点{Nav.Game.DigGuard.HomeRadius} 晶塔{Nav.Game.DigGuard.PylonRadius} 微光{Nav.Game.DigGuard.ShimmerRadius})");
			ResetStats();
		}

		static void ResetStats()
		{
			_statSince = Main.GameUpdateCount;
			_statKills = _statNavs = _statDigNavs = _statDug = _statNoRoute = 0;
			_statPatrols = _statPatrolFails = 0;
			_statFlies = 0;
			_statRelocates = _statRelocateFails = _statStuckNavs = _statSkipFar = _statSkipClimb = _statSkipWater = 0;
			_hitBy.Clear();
		}

		// 人在地下(脚在 worldSurface 以下):地下狩猎才挖
		static bool Underground(Player p) => (p.position.Y + p.height) / 16f > Main.worldSurface;

		// 【地表事件时不往深处挖着追】(11-27 联机第五天 克 + 鱼 8:日食时克开 /hunt underground,追怪顺着洞下去、到了地下就挖着追,
		// 被带到 (3203,513),血掉到 183。日食/血月/南瓜月/霜月/入侵/史莱姆雨的怪都刷在地表,往下追既打不到事件怪又危险)。
		// 有地表事件、人在地表附近(脚不深于地表线下 EventBandRows 行)、不是定点狩猎(中心是自己挑的)时:
		//   不挖(当普通狩猎走现成的路);不挑脚在地表线下 EventDeepRows 行以下的怪;换刷怪点也不挑那么深的地方。
		// 人已经在深处(洞穴层刷魂这类)不管。/hunt {"event_surface":false} 关掉这条
		public static bool EventSurfaceOnly = true;
		const int EventBandRows = 40, EventDeepRows = 12;
		static string _eventHoldLast;

		public static string SurfaceEvent()
		{
			if (Main.eclipse) return "日食";
			if (Main.pumpkinMoon) return "南瓜月";
			if (Main.snowMoon) return "霜月";
			if (Main.bloodMoon) return "血月";
			if (Main.invasionType > 0) return "入侵";
			if (Main.slimeRain) return "史莱姆雨";
			return null;
		}

		static bool EventHold(Player p, out string ev)
		{
			ev = null;
			if (!EventSurfaceOnly || AnchorOn || p == null || !p.active) return false;
			if ((p.position.Y + p.height) / 16f > Main.worldSurface + EventBandRows) return false;
			ev = SurfaceEvent();
			return ev != null;
		}

		// 这一趟能不能挖:地下狩猎开着、人在地下、没被地表事件拦
		// 12-05 bug 7:包里没镐不算能挖(12-04 22:4x~23:2x 克的镐不在包里 35 分钟,狩猎照样按"能挖 40 格"去追隔着石头的怪,
		// 88 次没到里 48 次镐力 0、记成"镐力不够",每只都白耗一轮规划)。没镐就按不挖追,no_dig 写清"包里没镐"
		static bool DigHere(Player p) => Dig && Underground(p) && !EventHold(p, out _) && HasPick();
		static bool HasPick() => NavRules.BestPickPower() > 0;
		// 地表事件拦着时太深的怪(脚在地表线下 EventDeepRows 行以下)
		static bool EventTooDeep(Player p, NPC n) => EventHold(p, out _) && Feet(n).Y > Main.worldSurface + EventDeepRows;

		// 为什么这一趟没挖(给 no_dig 日志/状态写清楚怎么办);能挖返回空串
		public static string NoDigWhy(Player p)
		{
			if (!Dig) return "没开挖:地下狩猎关着,发 /hunt {\"dig\":true} 打开";
			if (p == null || !p.active) return "";
			if (EventHold(p, out string ev)) return $"{ev}(地表事件)中、人在地表附近:不挖着往下追,只打地表线下 {EventDeepRows} 行以内的;真要挖发 /hunt {{\"event_surface\":false}}";
			if (!Underground(p)) return "人在地表:地下狩猎只在地下挖";
			if (!HasPick()) return "包里没镐:挖不了,只追不用挖就到得了的怪(拿回镐子就恢复)";
			return "";
		}

		// 打过的怪死了记一只(原版 playerInteraction:这只怪被我打过)
		// 本机打中的怪(DamageMeterPlayer.OnHitNPC / OnHitNPCWithProj 调):狩猎开着才记
		// 人自己泡在水里(没开下水模式):这一趟寻路按"不绕水"发(11-23 实测沉在雪原湖底 (2282,836),非下水模式从水里起步
		// 规划只展开 29 个就 Exhausted,3 行上面就是岸,195 秒 40 趟全失败)。氧气保护上岸用的也是这个
		static bool Wet(Player p) => p.wet && !p.lavaWet || Collision.DrownCollision(p.position, p.width, p.height, p.gravDir);

		public static void NoteHit(NPC n)
		{
			// 一下打死的这时 life 已经 ≤0,也要记(下一帧 CountKills 看它没了算一只)
			if (!On || n == null || n.friendly || n.townNPC || n.lifeMax <= 5 || n.damage <= 0 && !n.boss && n.type != Terraria.ID.NPCID.CultistDevote) return;
			_hitBy[n.whoAmI] = n.type;
		}

		static void CountKills()
		{
			int me = Main.myPlayer;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n.active && n.life > 0 && n.playerInteraction[me] && Hostile(n)) _hitBy[i] = n.type;
				// 联机客户端上 playerInteraction 是服务器设的、本地拿不到(11-19 MPTest 冒烟:地下狩猎 2.5 分钟击杀一直 0),本地命中钩子另记(NoteHit)
			}
			List<int> gone = null;
			foreach (var kv in _hitBy)
			{
				var n = Main.npc[kv.Key];
				if (n.active && n.type == kv.Value && n.life > 0) continue;
				(gone ??= new List<int>()).Add(kv.Key);
			}
			if (gone == null) return;
			foreach (int i in gone) { NoteKill(_hitBy[i]); _hitBy.Remove(i); _statKills++; }
		}

		// 11-21:拜月教忠教徒(438)伤害 0,也算(打死它们才召出邪教徒);神秘碑牌 437 不算
		static bool Hostile(NPC n) =>
			n != null && n.active && !n.friendly && !n.townNPC && n.life > 0 && n.lifeMax > 5
			&& (n.damage > 0 || n.boss || EventValue.Of(n) > 1f || n.type == Terraria.ID.NPCID.CultistDevote) &&!Combat.IsDungeonTrap(n.type) && !Combat.DodgeOnlyPart(n.type) && !Combat.KeepAlive(n);

		// 【教徒仪式自动狩猎】(11-21 联机第七天 A2:地牢口的拜月教忠教徒被一堵土墙挡住视线,战斗只打看得见的,
		// 寻路也没往别的教徒那边走,克站着 80 秒不动,最后是鱼打死的)。RitualCells 格内有教徒、狩猎关着:临时开狩猎
		// (狩猎会寻路走到怪旁边,看得见了交给 Combat);教徒都没了自动关。中途被 /hunt 关掉的,这一轮仪式不再自动开
		const int RitualCells = 100;
		static bool _ritualAuto, _ritualAutoUsed;

		static bool DevoteeNear(Player p)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n.active && n.type == Terraria.ID.NPCID.CultistDevote && n.life > 0 && Vector2.Distance(p.Center, n.Center) <= RitualCells * 16f) return true;
			}
			return false;
		}

		static void RitualAuto(Player p)
		{
			if (Main.GameUpdateCount % CheckTicks != 0 || p == null || !p.active) return;
			if (!DevoteeNear(p))
			{
				if (_ritualAuto && On) { SetOn(false); DiagLog.Write("[hunt] 教徒都没了,自动狩猎关掉"); }
				_ritualAuto = _ritualAutoUsed = false;
				return;
			}
			if (_ritualAuto && !On) { _ritualAuto = false; DiagLog.Write("[hunt] 教徒仪式的自动狩猎被关了,这一轮不再自动开"); return; }
			if (On || _ritualAutoUsed || p.dead || !Combat.Active || Manual.On) return;
			_ritualAuto = _ritualAutoUsed = true;
			SetOn(true);
			DiagLog.Write($"[hunt] {RitualCells} 格内有拜月教忠教徒:自动开狩猎去打(隔墙看不见的也走过去),教徒没了自动关");
			EventBus.Emit("hunt_auto", "{\"why\":\"cultist_devotees\",\"hint\":\"" + HttpServerSystem.JsonEscPublic("附近有拜月教忠教徒,自动开了狩猎走过去打;教徒没了自动关,POST /hunt {\"on\":false} 可以关") + "\"}");
		}

		public static void Tick(Player p)
		{
			RitualAuto(p);
			if (!On) return;
			if (p == null || !p.active || p.dead) { StopOurNav("死了"); _target = -1; Last = "dead"; return; }
			if (!Combat.Active || Manual.On) { StopOurNav("战斗关着"); Last = "combat off"; return; }
			// 【氧气保护接管着】(11-23 实测:鱼停在雪原 (2480,791) 一个没过头的水坑里,氧气保护接管、RecedingNav 等它换完气,
			// 狩猎照样每几秒发一趟寻路、状态写"going to",其实一步没走)。等它放手再找
			if (OxygenRescue.Active)
			{
				if (_ourNav) { _ourNav = false; _ourFly = false; _patrolling = false; _relocating = false; DiagLog.Write($"[hunt] 氧气保护接管({OxygenRescue.State}),这趟不管了"); }
				_target = -1;
				IdleReset(p);
				Last = $"oxygen guard {OxygenRescue.State}, waiting";
				return;
			}
			// 【boss 在场不狩猎,只留走位】(11-19 联机第五天 鱼 bug 1:机械骷髅王 88 秒里狩猎挑机械锯/机械钳发了 34 次寻路,
			// FightBreak 每次又停下让给战斗,2 秒一对 nav_pause/nav_resume,走位和寻路抢脚,288 秒打不到本体)。
			// 往 boss 靠由走位自己做("够不着 boss,规划器往它靠"),狩猎不插手;boss 死了/走远了下一次检查接着找
			if (FightBreak.BossInPlay(p, out NPC boss))
			{
				if (_ourNav) StopOurNav($"{boss.TypeName} 在场,交给走位");
				_target = -1;
				Last = $"boss {boss.TypeName} in play, hunt paused (dodge handles)";
				return;
			}
			// 【脱战】(12-01 清单 2):血低于 retreat_hp 或视野里怪 ≥ retreat_crowd 就往来路撤、不找新怪,回血再接着(见 HuntRetreat.cs)
			if (RetreatTick(p)) return;
			// 【定点狩猎】每帧看离中心多远:回程中就到这里(不为弹幕停、不找新怪),见 HuntAnchor.cs
			if (AnchorOn) { if (AnchorTick(p)) return; }
			else _noNewTargets = false;
			// 【弹幕来了先让走位躲】每帧看:寻路途中走位不管事,11-07 测试走向海盗船长时被它一发炮弹打掉 183 血(走位没管、寻路中)。
			// 有敌方弹幕快打过来就停下自己的寻路,交给走位;躲完下一次检查再接着找
			if (_ourNav && Dodge.IncomingShot(p, YieldShotTicks))
			{
				StopOurNav("弹幕来了,先躲");
				_lastCheck = Main.GameUpdateCount;
				Last = "dodging a shot";
				return;
			}
			if (Main.GameUpdateCount - _lastCheck < CheckTicks) return;
			// 刚躲过、弹幕还在飞:先不发起寻路
			if (Dodge.IncomingShot(p, YieldShotTicks)) { Last = "shots incoming, holding"; return; }
			_lastCheck = Main.GameUpdateCount;
			CountKills();
			ClearScan(p);
			// 11-27:地表事件拦不拦地下狩猎,变了记一笔
			string evHold = EventHold(p, out string evName) ? evName : null;
			if (evHold != _eventHoldLast)
			{
				DiagLog.Write(evHold != null ? $"[hunt] {evHold}(地表事件)中、人在地表附近:不挖着往下追,只打地表线下 {EventDeepRows} 行以内的怪({{\"event_surface\":false}} 关掉这条)"
					: $"[hunt] 地表事件不拦了({_eventHoldLast} 结束、人已在深处或定点狩猎),地下狩猎照常");
				_eventHoldLast = evHold;
			}

			// 【agent 发起的任务在跑:不发寻路、不抢导航】(11-18 联机第四天 bug:鱼 /loot_go 捡魂,狩猎开着,
			// 半秒一查"附近有怪"就发寻路,loot-go 报"导航被 #1892 顶掉"停在半路;鱼的日志 7 次顶掉里 6 次是狩猎:
			// loot-go/存箱这些直接走 NavRunner 不经 RecedingNav,下面"别人在寻路"那条看不见;
			// loot-go 两件之间等吸过来那 45 帧导航也是空的)。等它做完,下一次检查再接着找
			string busy = NavYield.AgentBusy();
			if (busy != null)
			{
				if (_ourNav)
				{
					if (OurNavLive()) StopOurNav($"agent 的任务 {busy} 在跑,让开");
					else { _ourNav = false; DiagLog.Write($"[hunt] 自己那趟寻路已被 {busy} 接过去,不再管"); }
				}
				Last = $"waiting: agent task {busy} running";
				return;
			}

			// 【扫帚模式】骑扫帚直飞的那一趟结束了(到了以后一直悬停,结束 = 被停/飞不过去/走位接管):
			// 飞不过去的 5 秒内改走寻路;巡逻那趟记"去过"
			if (_ourNav && _ourFly && !BroomRide.Flying)
			{
				_ourNav = false; _ourFly = false;
				bool failed = BroomRide.StatFlyFails > _flyFails0;
				if (failed) _flyBanUntil = Main.GameUpdateCount + FlyBanTicks;
				if (_patrolling) { _patrolling = false; if (_relocating) VisitReloc(_patrolGoal); else Visit(_patrolGoal); _relocating = false; }
				DiagLog.Write($"[hunt] 骑扫帚那趟结束{(failed ? $"(飞不过去:{BroomRide.LastFail},{FlyBanTicks / 60} 秒内改走寻路)" : "")}");
			}
			// 我们发起的寻路结束了:失败的拉黑。
			// 11-18:也看是不是还是我们那一趟(目标对得上):tb_nav/别的模块用 RecedingNav 发了新寻路,Active 还是 true,
			// 以前当成自己的接着管,"目标跑远了"一重发就把人家那趟顶掉了
			if (_ourNav && !OurNavLive())
			{
				_ourNav = false;
				string stop = RecedingNav.LastStop ?? "";
				// 挖着去的这一趟挖了几格(这只怪的额度、统计都记上)
				if (_ourDig) { _targetDug += Nav.Game.NavRunner.DugCells; _statDug += Nav.Game.NavRunner.DugCells; _ourDig = false; }
				if (RecedingNav.Active) { _patrolling = false; _relocating = false; DiagLog.Write($"[hunt] 自己那趟寻路被别的寻路(去 ({RecedingNav.RequestedWx},{RecedingNav.RequestedWy}))接过去,不再管"); }
				else if (_patrolling)
				{
					// 巡逻那一趟完了:到了记"去过";去不了的点拉黑(共用 Unreachable),也记"去过",下次挑别处
					_patrolling = false;
					bool reloc = _relocating;
					_relocating = false;
					if (reloc) VisitReloc(_patrolGoal); else Visit(_patrolGoal);
					if (stop != "done" && stop != "stopped")
						HuntNavLog.Record(p, reloc ? $"换刷怪点({_relocWhy})" : $"巡逻 {_wallsLabel}", _patrolGoal, stop, RecedingNav.LastDetail, _lastNavDig, DigCapCells, _targetDug, Nav.Game.NavRunner.LastPlanExpanded, null);
					if (stop != "done" && stop != "stopped" && Unreachable.TargetFault(stop) && !Unreachable.BoxedIn(stop))
					{
						if (reloc) _statRelocateFails++; else _statPatrolFails++;
						Unreachable.NoteSpot(_patrolGoal.X, _patrolGoal.Y, reloc ? "狩猎换刷怪点" : $"狩猎巡逻点({_wallsLabel})", stop, "hunt");
					}
					IdleReset(p);
					DiagLog.Write($"[hunt] {(reloc ? "换刷怪点" : "巡逻")}到 ({_patrolGoal.X},{_patrolGoal.Y}) 结束:{(stop.Length > 0 ? stop : "?")} {RecedingNav.LastDetail}");
				}
				else if (_target >= 0 && stop != "done" && stop != "stopped" && ClearMode)
				{
					// 清场:不拉黑(拉黑的怪不死、占着刷怪名额),记一次失败,下次换更狠的办法
					_statNoRoute++;
					HuntNavLog.Record(p, $"追 {NameOf(_target)}", _goal, stop, RecedingNav.LastDetail, _lastNavDig, DigCapCells, _targetDug, Nav.Game.NavRunner.LastPlanExpanded, Main.npc[_target]);
					bool boxed = Unreachable.BoxedIn(stop);
					if (boxed) DiagLog.Write($"[hunt] 规划只展开了 {Nav.Game.NavRunner.LastPlanExpanded} 个就没路:人像是被困住了,不算 {NameOf(_target)} 的失败");
					// 12-02 K11:人被困不怪这只怪(不升级办法),只记连续失败
					else NoteClearFail(_target, $"{stop} {RecedingNav.LastDetail}");
					int failed = _target;
					_target = -1;
					NoteNavFail(p, failed, stop, RecedingNav.LastDetail, boxed);
				}
				else if (_target >= 0 && stop != "done" && stop != "stopped")
				{
					// 地下狩猎挖着都去不了的(超了挖格上限、禁挖区挡着没路):重算多半一样,拉黑久一点
					int ban = _lastNavDig ? DigBlacklistTicks : BlacklistTicks;
					// 【够不着的怪逐次加长拉黑】(11-19 二·补5 A:鱼 01:18~01:22 在神圣洞穴狩猎,4 分钟发 59 次寻路,
					// 同几只沙贼/蚁狮马 map_incomplete 了拉黑 5 秒又去,到达只有 5 次)。目标本身到不了(没路、地图不完整、超时、
					// 空中够不着……)的记进共用拉黑表 Unreachable:30 秒→2 分→5 分;起点不合法这类还是原来的短拉黑。
					// 没路但规划只展开了 ≤3 个:是人自己被关在小空腔里(去哪只都一样),不怪这只怪,也照旧短拉黑
					bool boxedIn = Unreachable.BoxedIn(stop);
					if (boxedIn) DiagLog.Write($"[hunt] 规划只展开了 {Nav.Game.NavRunner.LastPlanExpanded} 个就没路:人像是被困住了,不算 {NameOf(_target)} 够不着");
					if (Unreachable.TargetFault(stop) && !boxedIn)
					{
						var ue = Unreachable.NoteNpc(_target, stop, "hunt");
						ban = System.Math.Max(ban, Unreachable.SecondsLeft(ue) * 60);
					}
					_blacklist[_target] = Main.GameUpdateCount + (uint)System.Math.Max(ban, RepeatFailBanTicks(_target));
					// 【整片拉黑】(11-23 寻路会话建议:挖着去的规划 4 秒证明不了到不了就超时,同一片的怪挨个去试,人"规划中"站 35 秒)。
					// 挖着去的这趟超时/没路(不是人被困):这只怪站位 AreaBanCells 格内的别的怪也拉黑 AreaBanTicks
					if (_lastNavDig && !boxedIn && Unreachable.TargetFault(stop))
					{
						int banned = 0;
						for (int i = 0; i < Main.maxNPCs; i++)
						{
							if (i == _target || !Hostile(Main.npc[i])) continue;
							var f = Feet(Main.npc[i]);
							if (System.Math.Abs(f.X - _goal.X) > AreaBanCells || System.Math.Abs(f.Y - _goal.Y) > AreaBanCells) continue;
							uint until = Main.GameUpdateCount + AreaBanTicks;
							if (!_blacklist.TryGetValue(i, out uint u0) || u0 < until) { _blacklist[i] = until; banned++; }
						}
						if (banned > 0) DiagLog.Write($"[hunt] 挖着去 ({_goal.X},{_goal.Y}) 那片去不了:附近 {AreaBanCells} 格内另外 {banned} 只一起拉黑 {AreaBanTicks / 60} 秒");
					}
					_statNoRoute++;
					HuntNavLog.Record(p, $"追 {NameOf(_target)}", _goal, stop, RecedingNav.LastDetail, _lastNavDig, DigCapCells, _targetDug, Nav.Game.NavRunner.LastPlanExpanded, Main.npc[_target]);
					DiagLog.Write($"[hunt] 去不了 {NameOf(_target)}({stop} {RecedingNav.LastDetail}){(_lastNavDig ? $" 地下狩猎这只已挖 {_targetDug}/{DigCapCells} 格" : "")},拉黑 {ban / 60} 秒");
					int failed = _target;
					_target = -1;
					NoteNavFail(p, failed, stop, RecedingNav.LastDetail, boxedIn);
				}
				// 12-02 K11:追怪那趟到了,连续失败清零
				else if (_target >= 0 && stop == "done") NoteNavArrived();
			}
			// 别人在寻路:不插手。11-18:NavRunner 直接发的(自动拾取、直通车、捡掉落……)也算,不只 RecedingNav
			if (!_ourNav && (RecedingNav.Active || Nav.Game.NavRunner.Busy)) { Last = "someone else navigating"; return; }

			// 已经在打:停下交给 Combat/走位。看得见、EngageCells 格内的在打;
			// 或者战斗在打、怪已经近到走位该接管了(寻路途中走位不管事,走进怪堆里才停的话一路挨打,11-07 测试死了两次)
			int t = Combat.Target;
			bool fighting = t >= 0 && Hostile(Main.npc[t]);
			// 追事件大怪的路上:Combat 打的是别的(小怪),只有贴身(走位该接管)才停;25 格内打得到的边走边打
			bool bossChase = EventFirst && _ourNav && !_patrolling && _target >= 0 && t != _target && Hostile(Main.npc[_target]) && EventBoss(Main.npc[_target])
				&& (t < 0 || !EventBoss(Main.npc[t]));
			if (fighting && bossChase && !Dodge.FoeClose(p)) { }
			// 追高优先级怪的路上:低档小怪没贴身、也没刚挨打,就边走边打不停下(HuntPriority.cs)
			else if (fighting && PriorityChaseKeepGoing(p, t)) { }
			else if (fighting && (Dodge.FoeClose(p) || Combat.CanSeeTarget(p, Main.npc[t])
				&& Vector2.Distance(p.Center, Main.npc[t].Center) <= EngageCells * 16f))
			{
				if (_ourNav) StopOurNav($"打上了 {Main.npc[t].TypeName}");
				_target = t;
				Last = $"fighting {Main.npc[t].TypeName}";
				IdleReset(p);
				return;
			}

			// 血少了不主动去找(自动喝药在 50% 以下,等回上来)
			if (p.statLife < p.statLifeMax2 * LowHpFrac) { StopOurNav("血少"); Last = "low hp, waiting"; IdleReset(p); return; }

			// 站着不动太久:换个刷怪点(见 IdleCheck)
			if (IdleCheck(p)) return;

			// 12-02 K11:刚因为连续寻路失败换刷怪点/发了 hunt_stuck,先让换位那趟走一会儿,别马上又去追那几只去不了的(HuntClear.cs)
			if (StuckHold(p)) return;

			int pick = Nearest(p);
			// 目标还在、没跑远、也没有明显更近的:接着走。以前一直追一只越跑越远的,近处的不打(11-07 测试追到 73 格外)
			// 【滞回】追着的那只上下多放 WindowSlackRows 行、不看半径(11-19 地牢:巨型蝙蝠在 25 行/40 格边上飞,
			// 一检查选上、下一次检查就"附近没怪"停下,来回好几次)
			if (_ourNav && !_patrolling && _target >= 0 && Hostile(Main.npc[_target]) && InRange(p, Main.npc[_target], WindowSlackRows) && Dodge.InSiteHuntArea(p, Main.npc[_target])
				&& (!InWater(Main.npc[_target]) || Nav.Game.NavSnapshot.WaterMode) && (!RegionOn || NpcInRegion(Main.npc[_target]))
				&& (!AnchorOn || AnchorKeep(Main.npc[_target])) && !EventTooDeep(p, Main.npc[_target]))
			{
				// 比的是"距离 - 事件加分":来了一艘海盗船就换过去。追着的这只不算"看不见"的扣分(粘一点,别因为一时被挡住就换)
				bool closer = pick >= 0 && pick != _target && Score(p, Main.npc[pick], true) < Score(p, Main.npc[_target], false) - SwitchCells;
				var now = Feet(Main.npc[_target]);
				// 挖着去的一趟重算一次要好几秒、重算时人停下:怪挪 16 格以上才重发(11-22 直播追维京海盗,它在 25 格里来回走,6 秒一重发人一直不动)
				bool moved = System.Math.Abs(now.X - _tgtAt.X) + System.Math.Abs(now.Y - _tgtAt.Y) > (_ourDig ? RetargetCells * 2 : RetargetCells);
				// 【规划还没出来不换目标】(11-19 二·补5 A:鱼那 4 分钟 59 次寻路里 35 次是被自己"有更近的/目标跑远了"顶掉的,
				// 规划要 2~3 秒,1~4 秒一换,人一直站着)。自己那趟还在等落地/规划、发出去不到 PlanHoldTicks:先等它出结果
				bool planning = Nav.Game.NavRunner.Planning && Main.GameUpdateCount - _navAt < PlanHoldTicks;
				if (closer && !planning) { Go(p, pick, "有更近的"); return; }
				// 骑扫帚飞着:怪动了半秒就重新瞄空中站位(不用规划,便宜)
				if (!moved || Main.GameUpdateCount - _navAt < (_ourFly ? CheckTicks : RetargetTicks) || planning) { Last = $"going to {Main.npc[_target].TypeName}{(planning ? " (planning)" : "")}"; return; }
				Go(p, _target, "目标跑远了");
				return;
			}

			// 【飞到一半别叫停】(11-19 测试存档洞穴晶塔旁:怪飞走了,狩猎在巡航半空中停了寻路,人松手直接掉进下面一小洼微光里)。
			// 人在自己规划的巡航/跳/飞里:等落地再停(下一次检查)
			if (pick < 0 && _ourNav && !_patrolling && Nav.Game.NavRunner.PlannedAirborne) { Last = "no foe in radius, landing first"; return; }
			// 巡逻中:没看到怪就接着走;看到了下面 Go 转过去打
			if (pick < 0 && _ourNav && _patrolling) { Last = _relocating ? $"relocating to ({_patrolGoal.X},{_patrolGoal.Y}) ({_relocWhy})" : $"patrolling {_wallsLabel} to ({_patrolGoal.X},{_patrolGoal.Y})"; return; }
			if (pick < 0)
			{
				_target = -1;
				if (RegionOn && Patrol && StartPatrol(p)) return;
				// 定点狩猎:人不在中心同种背景墙前就回墙前等(原版按人中心那格的墙刷蜘蛛,见 HuntWall.cs)
				if (AnchorOn && WallHoldTick(p)) return;
				StopOurNav("附近没怪");
				Last = RegionOn ? $"no foe on {_wallsLabel} in radius{(Patrol ? ", nowhere new to patrol" : "")}" : "no foe in radius";
				return;
			}
			Go(p, pick, _patrolling ? (_relocating ? "换位中看到" : "巡逻中看到") : _target == pick ? "接着找" : "新目标");
		}

		// 【站着不动要有动作】(11-23 主播:"鱼今天在雪地刷怪时,动不动就站在原地不动了,然后怪物刷在屏幕外,导致怪物一直卡住")。
		// 人 IdleTicks 内没挪 IdleMoveCells 格、也没在打(打上了/血少等着会清零):
		//   狩猎自己那趟寻路在跑却不动(不是还在规划) → 记一次寻路卡住(HuntNavLog)、停掉、那只怪短拉黑;
		//   范围里有怪但都去不了(拉黑着/起点被困)、或者 NoFoeIdleTicks 一直没怪 → 换刷怪点(StartRelocate):
		//   离人 RelocMin~RelocMax 格、能站、不泡水、同在地下/地表,按"四周空(怪走得过来、画面里看得见)+ 那里的刷怪框里能刷怪的地面多"挑,
		//   地下狩猎开着就挖过去(不放方块);去过的、去不了的不再挑
		const int IdleTicks = 480, NoFoeIdleTicks = 900, IdleMoveCells = 3;
		const int RelocMin = 14, RelocMax = 40, RelocStepCells = 12, RelocMaxRows = 30, RelocVisitedKeep = 6, RelocVisitedCells = 12;
		static Vector2 _idleAt;
		static uint _idleSince;
		static bool _relocating;
		static string _relocWhy = "";
		static readonly List<Point> _relocVisited = new();
		static int _statRelocates, _statRelocateFails, _statStuckNavs;
		static int _relocStreak, _relocKills0;

		static void IdleReset(Player p) { _idleAt = p.Center; _idleSince = Main.GameUpdateCount; }

		static bool AnyFoeInRange(Player p)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (Hostile(n) && !n.dontTakeDamage && n.type != Terraria.ID.NPCID.Antlion && InRange(p, n) && Dodge.InSiteHuntArea(p, n) && (!AnchorOn || AnchorPick(n))) return true;
			}
			return false;
		}

		static bool IdleCheck(Player p)
		{
			uint now = Main.GameUpdateCount;
			if (_idleSince == 0 || now < _idleSince || Vector2.Distance(p.Center, _idleAt) > IdleMoveCells * 16f) { IdleReset(p); return false; }
			uint idle = now - _idleSince;
			bool ours = _ourNav && OurNavLive();
			// 自己那趟还在规划(没超时):等它出结果
			// (规划的时间不算站着不动:11-23 实测挖着去的一趟规划了 10 秒,刚出结果就被这里当成"11 秒没挪动"停掉)
			if (ours && !_ourFly && Nav.Game.NavRunner.Planning && now - _navAt < PlanHoldTicks) { IdleReset(p); return false; }
			// 【挖着也算在动】(11-23 寻路会话:帧 3956/18883 规划成功、正一格格水下挖,挖一格要 78~182 帧人几乎不动,被这里当"8 秒没挪动"取消)。
			// 这趟又挖掉了格、或者手上正挥着镐:算有进度
			if (ours && !_ourFly)
			{
				int dug = Nav.Game.NavRunner.DugCells;
				if (dug != _idleDug || p.itemAnimation > 0 && p.HeldItem.pick > 0) { _idleDug = dug; IdleReset(p); return false; }
			}
			// 区域巡逻模式自己会挑点走,不插手
			if (!ours && RegionOn && Patrol) return false;
			bool foes = AnyFoeInRange(p);
			// 地表(多半在家门口)一直没怪:原地等,不到处挪(11-23 实测死了复活在出生点,15 秒挪一次绕着家走)
			if (!ours && !foes && !Underground(p)) return false;
			if (idle < (ours || foes ? IdleTicks : NoFoeIdleTicks)) return false;
			string why;
			if (ours)
			{
				_statStuckNavs++;
				string what = _relocating ? $"换刷怪点({_relocWhy})" : _patrolling ? $"巡逻 {_wallsLabel}" : $"追 {NameOf(_target)}";
				HuntNavLog.Record(p, what + $" 寻路 {idle / 60} 秒没挪动", _goal, "stuck", RecedingNav.LastDetail, _lastNavDig, DigCapCells,
					// 寻路还没结束,这一趟挖的格数还没并进 _targetDug(11-23 20:04 那趟挖满 40/40 却记"已挖 0",判成 bug_suspect)
					_targetDug + (_ourDig && OurNavLive() ? Nav.Game.NavRunner.DugCells : 0), Nav.Game.NavRunner.LastPlanExpanded,
					!_relocating && !_patrolling && _target >= 0 ? Main.npc[_target] : null);
				if (_relocating) { _statRelocateFails++; Unreachable.NoteSpot(_patrolGoal.X, _patrolGoal.Y, "狩猎换刷怪点", "budget", "hunt"); VisitReloc(_patrolGoal); }
				else if (_target >= 0 && !_patrolling && ClearMode) NoteClearFail(_target, $"寻路 {idle / 60} 秒没挪动");
				else if (_target >= 0 && !_patrolling) _blacklist[_target] = now + (uint)System.Math.Max(BlacklistTicks, RepeatFailBanTicks(_target));   // 11-26:同一只连着卡住加倍拉黑(HuntPriority.cs)
				StopOurNav($"寻路 {idle / 60} 秒没挪动");
				why = "寻路不动";
			}
			else why = foes ? "范围里的怪都去不了" : $"{idle / 60} 秒没怪";
			IdleReset(p);
			if (StartRelocate(p, why)) return true;
			Last = $"idle ({why}), nowhere new to relocate";
			// 12-02 K11:以前这里 return false,同一帧后面 Go 就把 Last 改回 "going to …",状态里看不到"换点失败"。
			// 这一次检查到此为止(idle 计时已清零,下一次检查照常找怪);原因另记在 clear.last_fail 里
			NoteIdleFail(p, why);
			return true;
		}

		static void VisitReloc(Point at)
		{
			_relocVisited.Add(at);
			if (_relocVisited.Count > RelocVisitedKeep) _relocVisited.RemoveAt(0);
		}

		// 原版能刷怪的地面(近似 FindSpawnTile + HasTileSpawnSpace):这一格和上面两格不实心、没液体、不是房子墙,下面一格实心
		static bool SpawnGround(int x, int y)
		{
			if (!Predicates.InBounds(x, y - 2) || !Predicates.InBounds(x, y + 1)) return false;
			if (Predicates.IsSolid(x, y) || Predicates.IsSolid(x, y - 1) || Predicates.IsSolid(x, y - 2) || !Predicates.IsSolid(x, y + 1)) return false;
			var t = Main.tile[x, y];
			return t.LiquidAmount == 0 && !Main.wallHouse[t.WallType];
		}

		static bool StartRelocate(Player p, string why)
		{
			int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height - 1f) / 16f);
			bool ug = Underground(p);
			bool evHold = EventHold(p, out _);
			// 连着换位都没打到怪(11-23 实测雪原大湖边:怪都在水里或者挖不到,14~40 格里换了 22 次 0 只):一次比一次走远,最远 RelocMax + 4×RelocStepCells
			if (_statKills != _relocKills0) { _relocKills0 = _statKills; _relocStreak = 0; }
			int grow = System.Math.Min(_relocStreak, 4) * RelocStepCells;
			int rMin = RelocMin + grow / 2, rMax = RelocMax + grow, rRows = RelocMaxRows + grow / 2;
			HuntRange.Of(p, out int rx, out int ry, out int sx, out int sy);
			const int OpenX = 20, OpenY = 12;
			int mx = System.Math.Max(rx, OpenX), my = System.Math.Max(ry, OpenY);
			int x0 = System.Math.Max(2, px - rMax - mx), x1 = System.Math.Min(Main.maxTilesX - 3, px + rMax + mx);
			int y0 = System.Math.Max(3, py - rRows - my), y1 = System.Math.Min(Main.maxTilesY - 3, py + rRows + my);
			int W = x1 - x0 + 1, H = y1 - y0 + 1;
			if (W <= 0 || H <= 0) return false;
			// 两张前缀和:能刷怪的地面、空格
			var gs = new int[(W + 1) * (H + 1)];
			var os = new int[(W + 1) * (H + 1)];
			for (int y = 0; y < H; y++)
				for (int x = 0; x < W; x++)
				{
					int g = SpawnGround(x0 + x, y0 + y) ? 1 : 0, o = Predicates.IsSolid(x0 + x, y0 + y) ? 0 : 1;
					int i = (y + 1) * (W + 1) + x + 1;
					gs[i] = g + gs[i - 1] + gs[i - (W + 1)] - gs[i - (W + 1) - 1];
					os[i] = o + os[i - 1] + os[i - (W + 1)] - os[i - (W + 1) - 1];
				}
			int Box(int[] s, int l, int t, int r, int b)
			{
				l = System.Math.Clamp(l - x0, 0, W - 1); r = System.Math.Clamp(r - x0, 0, W - 1);
				t = System.Math.Clamp(t - y0, 0, H - 1); b = System.Math.Clamp(b - y0, 0, H - 1);
				if (r < l || b < t) return 0;
				return s[(b + 1) * (W + 1) + r + 1] - s[t * (W + 1) + r + 1] - s[(b + 1) * (W + 1) + l] + s[t * (W + 1) + l];
			}
			var blocks = new Dictionary<(int, int), (Point at, int ring, int open, float d)>();
			int maxRing = 1, maxOpen = 1;
			for (int x = px - rMax; x <= px + rMax; x += 2)
				for (int y = py - rRows; y <= py + rRows; y++)
				{
					float d = System.MathF.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
					if (d < rMin || d > rMax) continue;
					var key = (x >> 3, y >> 3);
					if (blocks.ContainsKey(key) || !CanStand(x, y) || BodyHasTile(x, y)) continue;
					if (ug != (y > Main.worldSurface + 2)) continue;
					if (Main.tile[x, y].LiquidAmount > 0 || Main.tile[x, y - 1].LiquidAmount > 0 || Main.tile[x + 1, y].LiquidAmount > 0) continue;
					if (Unreachable.SpotBlocked(x, y)) continue;
					// 定点狩猎:换去的地方要在软边界里面 SpotInsideCells 格
					if (AnchorOn && !SpotInAnchor(x, y)) continue;
					// 11-27:地表事件拦着时不往深处换
					if (evHold && y > Main.worldSurface + EventDeepRows) continue;
					bool seen = false;
					foreach (var v in _relocVisited) if (System.Math.Abs(v.X - x) + System.Math.Abs(v.Y - y) < RelocVisitedCells) { seen = true; break; }
					if (seen) continue;
					int ring = Box(gs, x - rx, y - ry, x + rx, y + ry) - Box(gs, x - sx, y - sy, x + sx, y + sy);
					int open = Box(os, x - OpenX, y - OpenY, x + OpenX, y + OpenY);
					blocks[key] = (new Point(x, y), ring, open, d);
					maxRing = System.Math.Max(maxRing, ring); maxOpen = System.Math.Max(maxOpen, open);
				}
			if (blocks.Count == 0)
			{
				if (_relocVisited.Count > 0) _relocVisited.RemoveRange(0, System.Math.Min(2, _relocVisited.Count));
				DiagLog.Write($"[hunt] 想换刷怪点({why}):{rMin}~{rMax} 格内没有能站、没去过的地方{(AnchorOn ? "(定点狩猎只挑软边界里的)" : "")}");
				// 定点狩猎:附近(软边界里)没地方换,又不在中心范围 → 回中心
				if (AnchorOn && Norm(p.Center / 16f, BackX, BackY) > 1f)
				{
					_leash = 1; _aSoftReturns++; _leashSince = Main.GameUpdateCount; _returnTries = 0; _anchorNavAt = 0;
					DiagLog.Write("[hunt] 定点狩猎:没地方换刷怪点,回中心");
					return true;
				}
				return false;
			}
			Point best = default; float bestSc = float.MinValue; int bestRing = 0, bestOpen = 0;
			int hereRing = Box(gs, px - rx, py - ry, px + rx, py + ry) - Box(gs, px - sx, py - sy, px + sx, py + sy);
			int hereOpen = Box(os, px - OpenX, py - OpenY, px + OpenX, py + OpenY);
			foreach (var c in blocks.Values)
			{
				float sc = 40f * c.ring / maxRing + 40f * c.open / maxOpen - 0.5f * c.d + Main.rand.NextFloat() * 5f;
				// 定点狩猎按墙:站上去人中心在中心同种背景墙前的优先(有就只挑这些,HuntWall.cs)
				if (AnchorOn && _anchorWall > 0 && SpotOnWall(c.at.X, c.at.Y)) sc += 1000f;
				if (sc > bestSc) { bestSc = sc; best = c.at; bestRing = c.ring; bestOpen = c.open; }
			}
			bool dig = Dig && ug && !evHold;
			_ourDig = dig; _lastNavDig = dig; _targetDug = 0;
			_target = -1;
			_patrolling = true; _relocating = true; _relocWhy = why;
			_patrolGoal = best; _goal = best;
			_navAt = Main.GameUpdateCount; _ourNav = true;
			_statRelocates++; _relocStreak++;
			if (dig) _statDigNavs++;
			int dist = (int)System.MathF.Sqrt((best.X - px) * (best.X - px) + (best.Y - py) * (best.Y - py));
			DiagLog.Write($"[hunt] {why}:换刷怪点去 ({best.X},{best.Y}) {dist}格(范围 {rMin}~{rMax} 格,连着第 {_relocStreak} 次换位没打到怪;候选 {blocks.Count} 处;那里刷怪框里能刷怪的地面 {bestRing} 格、四周空格 {bestOpen},这里 {hereRing}/{hereOpen}){(dig ? $" 挖着去(最多 {DigCapCells} 格)" : " 不挖不搭")}");
			Last = $"relocating to ({best.X},{best.Y}) ({why})";
			if (!dig) { RecedingNav.Start(best.X, best.Y, RecedingNav.Mode.Near, noMine: true, noBuild: true, ignoreWater: Wet(p)); return true; }
			var guard = Nav.Game.DigGuard.ForHunt(p, rMax + 40);
			RecedingNav.Start(best.X, best.Y, RecedingNav.Mode.Near, noMine: false, noBuild: false, corridor: false, noPlace: true, ignoreWater: Wet(p), digGuard: guard, digCap: DigCapCells);
			return true;
		}

		// 选目标的分(越小越先):距离 − 事件加分 − 事件大怪加分 + 看不见扣分
		static float Score(Player p, NPC n, bool hiddenPenalty)
		{
			float s = Vector2.Distance(p.Center, n.Center) / 16f - EventValue.BonusCells(n);
			if (EventFirst && EventBoss(n)) s -= EventBossCells;
			if (hiddenPenalty && !Combat.CanSeeTarget(p, n)) s += HiddenCells;
			if (AnchorOn) s += AnchorScore(n);
			// 优先级(HuntPriority.cs):高一档减 1000 格,范围内有高档的就先挑它
			if (PriorityOn) s += PriorityScore(n);
			// 清场:失败过的往后排(先打别的,轮回来再换办法试)
			if (ClearMode) s += ClearFails(n.whoAmI) * ClearFailPenaltyCells;
			return s;
		}

		static void Visit(Point at)
		{
			_visited.Add(at);
			if (_visited.Count > VisitedKeep) _visited.RemoveAt(0);
		}

		// 【区域巡逻】在限定的墙里挑一处能站、离人 PatrolMinCells 格以上、离最近去过的点越远越好的地方走过去(不挖不搭)。
		// 半径内(上下最多 60 行)每 3 列一列地扫;按 8×8 小块各留一处,小块坐标固定,失败拉黑能认出来
		static bool StartPatrol(Player p)
		{
			int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height - 1f) / 16f);
			int r = System.Math.Clamp(RadiusCells, 30, 150), rv = System.Math.Min(r, 60);
			var blocks = new Dictionary<(int, int), Point>();
			for (int x = px - r; x <= px + r; x += 3)
				for (int y = py - rv; y <= py + rv; y++)
				{
					if (!WallIn(x, y) && !WallIn(x, y - 1)) continue;
					var key = (x >> 3, y >> 3);
					if (blocks.ContainsKey(key) || !CanStand(x, y)) continue;
					if (AnchorOn && !SpotInAnchor(x, y)) continue;
					blocks[key] = new Point(x, y);
				}
			Point best = default; float bestSc = float.MinValue; int cand = 0;
			foreach (var c in blocks.Values)
			{
				float d = System.MathF.Sqrt((c.X - px) * (c.X - px) + (c.Y - py) * (c.Y - py));
				if (d < PatrolMinCells || Unreachable.SpotBlocked(c.X, c.Y)) continue;
				float near = 60f;
				foreach (var v in _visited) near = System.MathF.Min(near, System.MathF.Sqrt((c.X - v.X) * (c.X - v.X) + (c.Y - v.Y) * (c.Y - v.Y)));
				if (near < VisitedCells) continue;
				cand++;
				// 离去过的点远的先;同样远的挑离人 40 格上下的(太远一趟走半天,太近刷怪区不怎么动),加一点随机免得两点来回
				float sc = near - System.MathF.Abs(d - 40f) * 0.3f + Main.rand.NextFloat() * 6f;
				if (sc > bestSc) { bestSc = sc; best = c; }
			}
			if (cand == 0)
			{
				// 附近都去过了:忘掉最早的几个,下次再挑
				if (_visited.Count > 0) _visited.RemoveRange(0, System.Math.Min(3, _visited.Count));
				return false;
			}
			_ourDig = false;
			_lastNavDig = false;
			_patrolling = true;
			_patrolGoal = best;
			_goal = best;
			_navAt = Main.GameUpdateCount;
			_ourNav = true;
			_statPatrols++;
			DiagLog.Write($"[hunt] {_wallsLabel} 附近没怪,巡逻去 ({best.X},{best.Y}) {(int)System.MathF.Sqrt((best.X - px) * (best.X - px) + (best.Y - py) * (best.Y - py))}格(候选 {cand} 处,去过 {_visited.Count} 处)不挖不搭");
			Last = $"patrolling {_wallsLabel} to ({best.X},{best.Y})";
			// 扫帚模式:巡逻点上方 1~5 格的空中点直线飞得到就骑着飞过去(飞着看到怪 Go 会转过去打);飞不到照旧寻路(寻路远段也会骑扫帚巡航)
			if (Main.GameUpdateCount >= _flyBanUntil && BroomRide.Hunt && Nav.Game.NavSnapshot.UseBroom && BroomRide.PatrolSpot(p, best, out var spot))
			{
				_ourFly = true; _flyFails0 = BroomRide.StatFlyFails; _statFlies++;
				DiagLog.Write($"[hunt] 巡逻骑扫帚飞去 ({(int)(spot.X / 16)},{(int)(spot.Y / 16)})");
				BroomRide.FlyTo(p, spot, -1, $"巡逻 {_wallsLabel}");
				return true;
			}
			RecedingNav.Start(best.X, best.Y, RecedingNav.Mode.Near, noMine: true, noBuild: true);
			return true;
		}

		// 半径内"距离 - 事件加分"最小的(事件里高分怪优先,见 EventValue;不在事件里就是最近的)
		static int Nearest(Player p)
		{
			int best = -1;
			float bestScore = float.MaxValue;
			// 定点狩猎:人出了软边界(在追击余量里接着打手上那只)时不挑新目标
			if (AnchorOn && _noNewTargets) return -1;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!Hostile(n)) continue;
				// 12-01 清场(HuntClear.cs):不拉黑,过滤条件和状态表共用 SkipWhy;失败过的按次数往后排
				if (ClearMode)
				{
					if (SkipWhy(p, n) != null) continue;
					float cs = Score(p, n, true);
					if (cs < bestScore) { bestScore = cs; best = i; }
					continue;
				}
				// 打不动的不去(海盗船船身例外:它的炮就挂在船上,去船那儿就是去打炮)
				if (n.dontTakeDamage && n.type != Terraria.ID.NPCID.PirateShip) continue;
				if (_blacklist.TryGetValue(i, out uint until))
				{
					if (Main.GameUpdateCount < until) continue;
					_blacklist.Remove(i);
				}
				if (!InRange(p, n)) continue;
				// 【水里的不追】(11-19 联机第五天 克 bug 6:丛林地表开狩猎,最近的是巨骨舌鱼、食人鱼,一直往水边跑,追不到就卡住)。
				// 狩猎只走现成的路、不下水,水里的怪(身子泡在水/蜂蜜里,或者它那一格是液体)跳过;/nav_caps {"water":true} 下水模式才追
				if (InWater(n) && !Nav.Game.NavSnapshot.WaterMode) continue;
				// 【埋在沙里的蚁狮不追】(11-19 MPTest 冒烟:地下狩猎 1.7 分钟一直挖过去追 (2312,797) 那只蚁狮,它埋在沙里不动、打不着,击杀 0)。
				// 蚁狮原版固定在原地往外吐沙,不会走过来;走到跟前了自动战斗照样打它
				if (n.type == Terraria.ID.NPCID.Antlion) continue;
				// 地下狩猎:身子在实心块里的(穿墙的鬼魂、钻地的虫)不挖过去追,它自己会出来
				if (Dig && InRock(n)) continue;
				// 【明显挖不过去的不挑】(11-23 寻路会话重放快照:那几趟"规划中"超时其实是 40 格额度下本来到不了,
				// 4 秒证明不了就一直超时)。看不见的怪按直线粗估要挖几格:超 2 倍额度,或者在头顶 ClimbRows 行以上又超额度(狩猎不放方块不放绳,挖台阶往上每行要挖好几格)
				if (DigHere(p) && TooFarToDig(p, n)) continue;
				// 11-27:地表事件中人在地表附近,太深的不追(EventHold)
				if (EventTooDeep(p, n)) continue;
				// 开着场地框时只找场地周围的怪,别飞去几百格外(打完人在框外 Dodge 会走回中层)
				if (!Dodge.InSiteHuntArea(p, n)) continue;
				// 限了墙(神庙/地牢):身子背后不是这种墙的不打
				if (RegionOn && !NpcInRegion(n)) continue;
				// 定点狩猎:怪在软边界外的、不是指定那几种的不挑
				if (AnchorOn && !AnchorPick(n)) continue;
				// 高价值怪(海盗船、船长、南瓜王这类)另给 HighValueRadiusCells:海盗船飞得远,80 格一出去就找不到了(11-07 主播)。距离已在 InRange 里比过
				float score = Score(p, n, true);
				if (score < bestScore) { bestScore = score; best = i; }
			}
			return best;
		}

		// 只追上下 WindowRows 行以内的:掉进洞里、地底下的不追(11-07 测试跟着怪钻到地表下 40 行)。
		// 事件里的高分怪(加分 10 格以上:海盗船、船长、南瓜王这类)放宽到 HighValueRows:海盗船飘在天上
		static bool InWindow(Player p, NPC n, int slackRows = 0) =>
			System.Math.Abs(n.Center.Y - p.Center.Y) <= ((HighValue(n) ? HighValueRows : BroomOn(p) ? BroomWindowRows : WindowRows) + slackRows) * 16f;
		static bool HighValue(NPC n) => EventValue.BonusCells(n) >= 10f || EventFirst && EventBoss(n);
		// 刷怪框(每边放 RangeMarginCells + slack 格):人的格到怪中心的格,横竖各比
		static bool InSpawnBox(Player p, NPC n, int slack = 0)
		{
			HuntRange.Of(p, out int rx, out int ry, out _, out _);
			return System.Math.Abs(n.Center.X - p.Center.X) <= (rx + RangeMarginCells + slack) * 16f && System.Math.Abs(n.Center.Y - p.Center.Y) <= (ry + RangeMarginCells + slack) * 16f;
		}
		// 这只怪在不在狩猎范围里:刷怪框模式 = 框内(事件高分怪另给 HighValueRadiusCells 圆、上下 HighValueRows);旧模式 = 圆 + 上下窗口
		static bool InRange(Player p, NPC n, int slack = 0)
		{
			// 定点狩猎清场:范围按中心硬边界(AnchorPick 里比),不看人周围
			if (AnchorClear) return true;
			float d = Vector2.Distance(p.Center, n.Center) / 16f;
			if (HighValue(n)) return d <= HighValueRadiusCells + slack && InWindow(p, n, slack);
			if (SpawnRange) return InSpawnBox(p, n, slack);
			return InWindow(p, n, slack) && (slack > 0 || d <= RadiusCells);
		}
		// 状态里报"现在找多大一片"
		static string RangeLabel(Player p)
		{
			if (!SpawnRange) return $"圆 {RadiusCells} 格、上下 {WindowRows} 行";
			HuntRange.Of(p, out int rx, out int ry, out int sx, out int sy);
			return $"刷怪框 ±{rx}×±{ry}(安全区 ±{sx}×±{sy})外扩 {RangeMarginCells} = ±{rx + RangeMarginCells}×±{ry + RangeMarginCells} 格";
		}
		// 飞行坐骑模式(11-20):一直骑着悬在半空,上下飞不费事;只看上下 25 行时地上的怪一出窗口就"附近没怪",人悬在空中干等(刷怪测试一段 2500 帧)
		const int BroomWindowRows = 50;
		static bool BroomOn(Player p) => BroomRide.Hunt && Nav.Game.NavSnapshot.UseBroom && Nav.Game.NavSnapshot.BroomOf(p) >= 0;
		const int WindowSlackRows = 8;
		const int HighValueRows = 60;
		const int HighValueRadiusCells = 250;

		static Point Feet(NPC n) => new((int)(n.Center.X / 16f), (int)((n.position.Y + n.height - 1f) / 16f));

		// ClimbRows:没钩爪时头顶这么多行以上、又超挖格额度的不挑(狩猎不放方块不放绳)。寻路会话做好"钩爪+挖掘组合边"
		// (挂在钩上挖头顶、钩墙横挖)以后要放开:/hunt {"climb_rows":N},0 = 不按往上爬跳过
		public static int ClimbRows = 12;
		const int AreaBanCells = 12;
		const uint AreaBanTicks = 1800;
		static int _statSkipFar, _statSkipClimb, _statSkipWater;
		const int DeepWaterRiseRows = 3, DeepWaterCells = 8;
		static int _idleDug;
		public static bool SkipThinIce = false;

		// 脚下(或脚旁)贴着薄冰 162、站上去身子有一格泡在水里
		static bool OnThinIceInWater(int x, int y)
		{
			bool ice = false;
			for (int dx = -1; dx <= 1 && !ice; dx++)
				for (int dy = 0; dy <= 1 && !ice; dy++)
					if (Predicates.InBounds(x + dx, y + dy) && Main.tile[x + dx, y + dy].HasTile && Main.tile[x + dx, y + dy].TileType == Terraria.ID.TileID.BreakableIce) ice = true;
			return ice && BodyWet(x, y);
		}

		// 直线(人脚 → 怪脚)上身子中间那一格有液体(水/蜂蜜)的格数
		static int LineWater(int px, int py, int gx, int gy)
		{
			int steps = System.Math.Max(System.Math.Abs(gx - px), System.Math.Abs(gy - py)), n = 0;
			for (int i = 0; i <= steps; i++)
			{
				float t = steps == 0 ? 0f : i / (float)steps;
				int lx = (int)System.MathF.Round(px + (gx - px) * t), ly = (int)System.MathF.Round(py + (gy - py) * t) - 1;
				if (Predicates.InBounds(lx, ly) && Main.tile[lx, ly].LiquidAmount > 0 && Main.tile[lx, ly].LiquidType != Terraria.ID.LiquidID.Lava) n++;
			}
			return n;
		}
		static string _lastSkip = "";

		// 直线(人脚 → 怪脚)上身子 2 宽 3 高要挖的实心格(粗估,不去重)
		static int LineSolids(int px, int py, int gx, int gy)
		{
			int steps = System.Math.Max(System.Math.Abs(gx - px), System.Math.Abs(gy - py)), n = 0;
			for (int i = 0; i <= steps; i++)
			{
				float t = steps == 0 ? 0f : i / (float)steps;
				int lx = (int)System.MathF.Round(px + (gx - px) * t), ly = (int)System.MathF.Round(py + (gy - py) * t);
				if (Predicates.IsSolid(lx, ly - 1) || Predicates.IsSolid(lx + 1, ly - 1)) n++;
				if (Predicates.IsSolid(lx, ly - 2) || Predicates.IsSolid(lx + 1, ly - 2)) n++;
			}
			return n;
		}

		static bool TooFarToDig(Player p, NPC n)
		{
			if (Combat.CanSeeTarget(p, n)) return false;
			int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height - 1f) / 16f);
			var f = Feet(n);
			int solids = LineSolids(px, py, f.X, f.Y);
			int cap = System.Math.Max(1, DigCapCells - (n.whoAmI == _target ? _targetDug : 0));
			if (solids > cap * 2) { _statSkipFar++; _lastSkip = $"{n.TypeName}({f.X},{f.Y}) 直线要挖约 {solids} 格,超额度 {cap} 两倍"; return true; }
			// 往上爬:狩猎不放方块不放绳,没钩爪就只能挖台阶,每行要挖好几格
			// 【深水里往上游不上去】(11-23 寻路会话:原版没脚蹼、不是人鱼时只有脚踩着东西才能起跳,深水里游不上去;
			// 雪原深处 (2312~2333,1064~1124) 那几只在深水中间的石沿上)。没脚蹼/鱼鳃/人鱼时,直线上水格多、目标又在头顶的不挑
			// 【水面薄冰上的】(11-23 寻路会话:帧 2396 目标站在浮在水面的薄冰(162)上、站上去下半身泡水,"从水底跳到半泡水的冰面"游泳模型算不出来,转游泳会话了)。
			// 在那之前:没脚蹼/鱼鳃/人鱼时,脚下贴着薄冰、身子泡水的不挑。
			// 11-23 08:24 游泳会话修好了(游泳连接器收"只有脚那一行泡浅水"的落点),默认关;再出问题 /hunt {"skip_thin_ice":true}
			if (SkipThinIce && !p.accFlipper && !p.gills && !p.merman && OnThinIceInWater(f.X, f.Y))
			{ _statSkipWater++; _lastSkip = $"{n.TypeName}({f.X},{f.Y}) 站在水面薄冰上,身子泡水,游泳模型还算不出来"; return true; }
			if (!p.accFlipper && !p.gills && !p.merman && py - f.Y >= DeepWaterRiseRows)
			{
				int water = LineWater(px, py, f.X, f.Y);
				if (water >= DeepWaterCells) { _statSkipWater++; _lastSkip = $"{n.TypeName}({f.X},{f.Y}) 在头顶 {py - f.Y} 行、直线上 {water} 格水,没脚蹼/鱼鳃游不上去"; return true; }
			}
			bool hook = !p.miscEquips[4].IsAir;
			if (ClimbRows > 0 && !hook && py - f.Y > ClimbRows && solids > cap)
			{ _statSkipClimb++; _lastSkip = $"{n.TypeName}({f.X},{f.Y}) 在头顶 {py - f.Y} 行、要挖约 {solids} 格,没方块/没绳/没钩爪爬不上去"; return true; }
			return false;
		}

		static bool InRock(NPC n)
		{
			int x = (int)(n.Center.X / 16f), y = (int)(n.Center.Y / 16f);
			return Predicates.InBounds(x, y) && Predicates.IsSolid(x, y);
		}

		// 怪在水里:原版 wet(水/蜂蜜/岩浆都算,岩浆里的怪本来也追不了),或者它中心那一格有液体(刚跳出水面那一帧 wet 还没置)
		static bool InWater(NPC n)
		{
			if (n.wet || n.lavaWet || n.honeyWet) return true;
			int x = (int)(n.Center.X / 16f), y = (int)(n.Center.Y / 16f);
			return Predicates.InBounds(x, y) && Main.tile[x, y].LiquidAmount > 0;
		}

		// 【不贴脸,隔一段看得见的距离】(11-07 主播:主动去找高价值怪,但别走到它身上)。
		// 站位取怪在人这一侧、横着隔 StandoffCells 格的地方;人已经比这更近就原地不动(交给战斗和走位)。
		// 地面怪取它脚下那一行;飞的(海盗船、飞龙这类)取人现在的高度,不往天上的空格去。
		// 寻路是 Near 模式,落到离这一格最近的能站的地方。看得见、EngageCells 格内就停下开打,通常走不到这一格
		const int StandoffCells = 16;
		static Point Standoff(Player p, NPC n)
		{
			var at = Feet(n);
			// 普通小怪直接走过去(主播:小怪往脸上走就行),隔开距离只给高价值怪和 boss
			if (!n.boss && EventValue.BonusCells(n) < 10f) return Fs(at.X, at.Y) ?? at;
			int side = p.Center.X < n.Center.X ? -1 : 1;
			int px = (int)(p.Center.X / 16f);
			int gx = System.Math.Abs(px - at.X) <= StandoffCells ? px : at.X + side * StandoffCells;
			int gy = n.noGravity ? (int)((p.position.Y + p.height - 1f) / 16f) : at.Y;
			// 那一格常常在房子墙里、树里:狩猎不挖,寻路直接报"目标挖不动"(11-07 测试一直拉黑、人闲着)。
			// 附近找一格真能站人的(身体 2x3 是空的、脚下有地或平台),先上下后左右;找不到就直接去怪那儿
			return Fs(gx, gy) ?? Fs(at.X, at.Y) ?? at;
		}

		// 限了墙时先找这种墙前能站的(别把站位挑到神庙门外),找不到再不限
		static Point? Fs(int x, int y) => RegionOn ? FindStand(x, y, true) ?? FindStand(x, y) : FindStand(x, y);

		// 先找身子不泡水的(11-23:站位挑进没过头的水坑,打着打着没气了),找不到再不管水
		static Point? FindStand(int x, int y, bool region = false) => FindStand(x, y, region, true) ?? FindStand(x, y, region, false);

		static bool BodyWet(int x, int y)
		{
			for (int c = x; c <= x + 1; c++)
				for (int r = y - 2; r <= y; r++)
					if (Predicates.InBounds(c, r) && Main.tile[c, r].LiquidAmount > 0) return true;
			return false;
		}

		static Point? FindStand(int x, int y, bool region, bool dry)
		{
			// 先找身子不压物件的(11-23 14:37 爬墙蜘蛛站位压着物件,寻路回"这一列能站的是 728"),找不到再放宽
			for (int pass = 0; pass < 2; pass++)
				for (int dy = 0; dy <= (dry ? 4 : 12); dy++)   // 干的只在上下 4 行里找,别挑到另一层洞去
					for (int dx = 0; dx <= 6; dx++)
						foreach (int sy in dy == 0 ? new[] { 1 } : new[] { 1, -1 })
							foreach (int sx in dx == 0 ? new[] { 1 } : new[] { -1, 1 })
							{
								int cx = x + sx * dx, cy = y + sy * dy;
								if (CanStand(cx, cy) && (pass == 1 || !BodyHasTile(cx, cy)) && (!dry || !BodyWet(cx, cy)) && (!region || WallIn(cx, cy) || WallIn(cx, cy - 1))) return new Point(cx, cy);
							}
			return null;
		}

		// 身体左列 x、脚行 y:x..x+1 列、y-2..y 行都不实心,脚下 y+1 行至少一格实心或平台
		// 换刷怪点的落点:身子 2×3 格里有非实心物件(钟乳石、藤、蛛网……)就不挑。11-23 14:28 洞底 (2295,752) 身子压着物件,
		// 寻路不认那里能站(回"这一列能站的是 741"),换位白跑一趟
		// 按寻路自己的格子标志判:危险(蛛网/尖刺/钟乳石……)或者占着又不是挥一下就掉的(草、藤、罐子)都算压着
		static bool BodyHasTile(int x, int y)
		{
			for (int c = x; c <= x + 1; c++)
				for (int r = y - 2; r <= y; r++)
				{
					if (!Predicates.InBounds(c, r) || !Main.tile[c, r].HasTile) continue;
					var f = Nav.Game.NavSnapshot.CellAt(c, r).Flags;
					if ((f & Nav.Core.NavCellFlags.Hazard) != 0 || (f & Nav.Core.NavCellFlags.Occupied) != 0 && (f & Nav.Core.NavCellFlags.Cut) == 0) return true;
				}
			return false;
		}

		static bool CanStand(int x, int y)
		{
			if (!Predicates.InBounds(x, y - 2) || !Predicates.InBounds(x + 1, y + 1)) return false;
			for (int c = x; c <= x + 1; c++)
				for (int r = y - 2; r <= y; r++)
					if (Predicates.IsSolid(c, r)) return false;
			return Predicates.IsSolid(x, y + 1) || Predicates.IsSolid(x + 1, y + 1) || Predicates.IsPlatform(x, y + 1) || Predicates.IsPlatform(x + 1, y + 1);
		}

		static void Go(Player p, int who, string why)
		{
			var n = Main.npc[who];
			// 同一只怪重发寻路(跑远了):上一趟挖的格数记进这只的额度;换了一只从 0 算
			if (_ourNav && _ourDig && OurNavLive())
			{
				_statDug += Nav.Game.NavRunner.DugCells;
				if (who == _target) _targetDug += Nav.Game.NavRunner.DugCells;
			}
			_patrolling = false; _relocating = false;
			_ourDig = false;
			if (who != _target) _targetDug = 0;
			int was = _target;
			_target = who;
			_tgtAt = Feet(n);
			// 【扫帚模式】(11-20):身上有扫帚/UFO/猪鲨坐骑,怪附近找一个看得见它、直线飞得到的空中点,骑着飞过去悬停打。
			// 地下狩猎(要挖)、刚飞失败 5 秒内照旧走寻路
			if (!DigHere(p) && Main.GameUpdateCount >= _flyBanUntil && BroomRide.Hunt && Nav.Game.NavSnapshot.UseBroom
				&& BroomRide.AirSpot(p, n, out var spot, out string noFly))
			{
				if (_ourNav && !_ourFly) StopOurNav("改骑扫帚飞");
				if (!_ourFly || was != who) { _statNavs++; _flyFails0 = BroomRide.StatFlyFails; _statFlies++; }
				bool fresh = !_ourFly || was != who;
				_ourFly = true; _ourNav = true; _navAt = Main.GameUpdateCount;
				_goal = new Point((int)(spot.X / 16f), (int)(spot.Y / 16f));
				int fd = (int)(Vector2.Distance(p.Center, n.Center) / 16f);
				if (fresh) DiagLog.Write($"[hunt] {why}:骑扫帚去打 {n.TypeName} {fd}格 怪在({_tgtAt.X},{_tgtAt.Y}) 空中站位({_goal.X},{_goal.Y})");
				BroomRide.FlyTo(p, spot, who, $"狩猎 {n.TypeName}");
				Last = $"flying to {n.TypeName} {fd}";
				return;
			}
			if (_ourFly) { BroomRide.StopFly("空中点飞不过去,改走寻路"); _ourFly = false; }
			_goal = Standoff(p, n);
			// 12-01 清场:按这只失败几次挑办法(HuntClear.cs)
			if (ClearMode && ClearGo(p, n, why)) return;
			// 已经在隔开的距离上(站位就在脚下):不寻路,等它露头或者走近
			var feet = new Point((int)(p.Center.X / 16f), (int)((p.position.Y + p.height - 1f) / 16f));
			if (System.Math.Abs(_goal.X - feet.X) + System.Math.Abs(_goal.Y - feet.Y) <= 3)
			{
				_target = who;
				StopOurNav("已经隔着合适的距离");
				Last = $"in range of {n.TypeName}, waiting for a clear look";
				return;
			}
			_navAt = Main.GameUpdateCount;
			_ourNav = true;
			int dist = (int)(Vector2.Distance(p.Center, n.Center) / 16f);
			float value = EventValue.Of(n);
			_statNavs++;
			// 【地下狩猎】人在地下才挖;到地表照旧不挖不搭。这只怪的挖格额度用完了也照旧(只走现成的路)
			bool dig = DigHere(p) && _targetDug < DigCapCells;
			_lastNavDig = dig;
			if (!dig)
			{
				// 11-27:不挖的原因写清(没开挖要发 {"dig":true};地表事件拦着;在地表;这只额度用完)
				string ndw = NoDigWhy(p);
				DiagLog.Write($"[hunt] {why}:去打 {n.TypeName} {dist}格 怪在({_tgtAt.X},{_tgtAt.Y}) 站到({_goal.X},{_goal.Y}){(value > 1f ? $" 事件分{value:0}" : "")} 不挖不搭"
					+ (ndw.Length > 0 ? $"({ndw})" : $"(这只已挖满 {_targetDug} 格)"));
				Last = $"going to {n.TypeName} {dist}";
				RecedingNav.Start(_goal.X, _goal.Y, RecedingNav.Mode.Near, noMine: true, noBuild: true, ignoreWater: Wet(p));
				return;
			}
			var guard = Nav.Game.DigGuard.ForHunt(p, RadiusCells + 40);
			int cap = DigCapCells - _targetDug;
			_ourDig = true;
			_statDigNavs++;
			DiagLog.Write($"[hunt] {why}:去打 {n.TypeName} {dist}格 怪在({_tgtAt.X},{_tgtAt.Y}) 站到({_goal.X},{_goal.Y}){(value > 1f ? $" 事件分{value:0}" : "")}"
				+ $" 地下狩猎:能挖(这只还能挖 {cap} 格),不放方块;禁挖区 {guard.Summary}");
			Last = $"digging to {n.TypeName} {dist}";
			// 不走粗格走廊(近处的怪,一次规划到底);不放方块不放绳(noPlace);挖格上限和禁挖区只给这一趟
			RecedingNav.Start(_goal.X, _goal.Y, RecedingNav.Mode.Near, noMine: false, noBuild: false, corridor: false, noPlace: true, ignoreWater: Wet(p), digGuard: guard, digCap: cap);
		}
		static bool _lastNavDig;

		static void StopOurNav(string why)
		{
			if (!_ourNav) return;
			if (_ourFly)
			{
				// 骑扫帚那趟:停飞,人骑着悬停在原地(交给走位/战斗;不打了 BroomRide 自己降落)
				_ourNav = false; _ourFly = false; _patrolling = false; _relocating = false;
				BroomRide.StopFly(why);
				DiagLog.Write($"[hunt] 停下扫帚:{why}");
				return;
			}
			_ourNav = false;
			_patrolling = false; _relocating = false;
			if (_ourDig && OurNavLive()) { _targetDug += Nav.Game.NavRunner.DugCells; _statDug += Nav.Game.NavRunner.DugCells; }
			_ourDig = false;
			// 11-18:只停自己发的那一趟。以前 RecedingNav 在跑就停,agent 刚接过去的寻路(tb_nav/give 走 RecedingNav)也被这里停掉
			if (OurNavLive()) RecedingNav.Stop();
			DiagLog.Write($"[hunt] 停下寻路:{why}");
		}

		// 现在 RecedingNav 跑的是不是狩猎自己发的那趟(请求的目标就是 _goal)
		static bool OurNavLive() => _ourFly ? BroomRide.Flying : RecedingNav.Active && RecedingNav.RequestedWx == _goal.X && RecedingNav.RequestedWy == _goal.Y;

		// 导航现在是狩猎的(被顶掉的任务写"被谁顶掉"用,见 NavYield.NavOwner)
		public static bool OwnsNav => On && _ourNav && OurNavLive();

		static string NameOf(int who) => who >= 0 && who < Main.maxNPCs ? Main.npc[who].TypeName : "?";

		public static string Status()
		{
			// 地下狩猎的统计:开着多久、打死几只(每分钟几只)、寻路几趟/挖着去几趟/一共挖几格/去不了几次
			float min = System.MathF.Max(1f / 60f, (Main.GameUpdateCount - _statSince) / 3600f);
			string stats = $"\"minutes\":{min.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)},\"kills\":{_statKills},\"kills_per_min\":{(_statKills / min).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}"
				+ $",\"navs\":{_statNavs},\"broom_flies\":{_statFlies},\"dig_navs\":{_statDigNavs},\"dug_cells\":{_statDug},\"no_route\":{_statNoRoute}";
			var p = Main.LocalPlayer;
			bool digNow = p != null && p.active && DigHere(p);
			// 11-27:现在不挖的原因(没开挖要发 {"dig":true} / 地表事件拦着 / 在地表)、地表事件拦着没有
			string noDigWhy = p != null && p.active && !digNow ? NoDigWhy(p) : "";
			string evNow = p != null && p.active && EventHold(p, out string evn) ? evn : "";
			// site 只报"现在真在限制狩猎"的场地框(人在场地附近);框还开着但人走远了不限,报在 site_box 里(11-20 BUGS 9:
			// 霜月在战斗平台1 打,状态里还挂着上次的"大战斗平台3",看着像被它限住了)
			bool siteLimits = p != null && p.active && Dodge.SiteNear(p);
			string esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
			return $"{{\"on\":{(On ? "true" : "false")},\"radius\":{RadiusCells},\"site\":\"{esc(siteLimits ? Dodge.SiteName : "")}\",\"site_box\":\"{esc(Dodge.SiteName)}\",\"state\":\"{esc(Last.Replace("\"", ""))}\",\"our_nav\":{(_ourNav ? "true" : "false")}"
				+ $",\"walls\":\"{esc(_wallsLabel)}\",\"patrol\":{(Patrol ? "true" : "false")},\"patrolling\":{(_patrolling && _ourNav ? "true" : "false")},\"patrols\":{_statPatrols},\"patrol_fails\":{_statPatrolFails}"
				+ $",\"event_first\":{(EventFirst ? "true" : "false")},\"target\":\"{esc(_target >= 0 && Main.npc[_target].active ? Main.npc[_target].TypeName : "")}\""
				+ $",\"dig\":{(Dig ? "true" : "false")},\"digging_now\":{(digNow ? "true" : "false")},\"dig_cap\":{DigCapCells},\"target_dug\":{_targetDug}"
				+ $",\"no_dig_why\":\"{esc(noDigWhy)}\",\"event_surface\":{(EventSurfaceOnly ? "true" : "false")},\"event_hold\":\"{esc(evNow)}\",\"respawn_hold\":{(_respawnHold ? "true" : "false")},\"last_death\":\"{esc(_lastDeath)}\""
				+ ",\"retreat\":" + RetreatJson()
				+ $",\"no_dig_radius\":{{\"home\":{Nav.Game.DigGuard.HomeRadius},\"home_core\":{Nav.Game.DigGuard.HomeCoreRadius},\"home_free_below\":{Nav.Game.DigGuard.HomeFreeBelow},\"npc_home\":{Nav.Game.DigGuard.NpcHomeRadius},\"pylon\":{Nav.Game.DigGuard.PylonRadius},\"shimmer\":{Nav.Game.DigGuard.ShimmerRadius},\"blueprint_margin\":{Nav.Game.DigGuard.BlueprintMargin},\"shaft_margin\":{Nav.Game.DigGuard.ShaftMargin}}}"
				// 够不着、拉黑中的怪(11-19 二·补5 A):哪只、在哪、为什么、还拉黑几秒
				// 11-23:现在按多大的范围找怪(原版刷怪框)、站着不动几秒、换过几次刷怪点、寻路失败留的现场
				+ $",\"range_mode\":\"{(SpawnRange ? "spawn" : "radius")}\",\"range_label\":\"{esc(p != null && p.active ? RangeLabel(p) : "")}\",\"range\":" + (p != null && p.active ? HuntRange.Json(p, RangeMarginCells) : "null")
				+ $",\"idle_s\":{(On && _idleSince > 0 && Main.GameUpdateCount >= _idleSince ? (Main.GameUpdateCount - _idleSince) / 60 : 0)},\"relocating\":{(_relocating && _ourNav ? "true" : "false")},\"relocates\":{_statRelocates},\"relocate_fails\":{_statRelocateFails},\"stuck_navs\":{_statStuckNavs},\"skipped\":{{\"dig_over_cap\":{_statSkipFar},\"climb_no_blocks_rope_hook\":{_statSkipClimb},\"deep_water_no_flipper\":{_statSkipWater},\"climb_rows\":{ClimbRows},\"last\":\"{esc(_lastSkip)}\"}}"
				+ ",\"nav_fail_log\":" + HuntNavLog.Json()
				+ $",{stats},\"clear\":" + ClearJson(p) + ",\"anchor\":" + AnchorJson() + ",\"priority\":" + PriorityJson() + ",\"broom\":" + BroomRide.Status() + ",\"unreachable\":" + Unreachable.Json(kind: "npc") + "}";
		}
	}
}
