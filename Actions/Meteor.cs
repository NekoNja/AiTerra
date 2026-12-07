using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【找陨石坑、挖陨石】(11-22 主播:"还需要一个模块,我希望能够准确定位陨石并且挖掘")。法师的流星套、太空枪都靠它。
	//
	// 原版规则(反编译核过:tML 1.4.4.9 和原版 1.4.5.8,两版一样的地方不分开写):
	//   · 什么时候落:只看 WorldGen.spawnMeteor 这个标记,有它就在夜里 time > 16200(午夜 0:00)调 WorldGen.dropMeteor。
	//     标记从哪来:① 打死世界吞噬怪/克苏鲁之脑(NPC.cs case 13/14/15/266 boss):第一次必定,以后 1/2;
	//     ② 打过它们以后(NPC.downedBoss2)每天入夜 1/50(Main.UpdateTime_StartNight)。
	//     **打碎暗影珠/猩红之心本身不落陨石**(1.4.0 起就改了;KillTile case 31 只记 shadowOrbSmashed、第 3 颗出 boss)。
	//     标记只在服务器/单机上有(存档里),联机客户端看不到。
	//     夜里 time < 15000 时标记已经在的话,15000~16200 之间天上划过一颗陨石的远景(只是画面)。
	//   · 落不落得下来(dropMeteor):地表以上已经有 400×(maxTilesX/4200) 格陨石(小 400 / 中 609 / 大 800)就不落;
	//     世界里一个人都没有也不落。落点:随机横坐标(出生点左右 8% 世界宽度以内不行),从 0.3×worldSurface 往下第一格实心块,
	//     周围 30×30 实心够多(门槛 600 起,每试一次降 0.5,云/雨云 -100、液体 -1),再交给 meteor()。
	//     meteor() 拒绝:70×70 范围里有玩家的屏幕安全区、有 NPC、有箱子、地牢砖、AvoidedByMeteorLanding(226 神庙砖等);
	//     1.4.5 另外拒绝恶魔/猩红祭坛 26(Port145 g-world-events 搬了这条)。
	//     1.4.5:dropMeteor 一个都没落下 → 1/3 改下「流星雨」(Lang.gen[92]「正在下流星雨！」),Port145 rework-weather 搬了:
	//     2600~3000 颗陨石弹幕从天上砸,砸到地 1/16 掉 2~6 个陨石(物品 116)在地上、不破坏方块,伤害 50/40/35、着火。
	//   · 形状(meteor(i,j)):以落点为圆心,先把半径约 17~22(×0.9±4)、j-5 以下的圆里实心块全变成陨石 37,
	//     再挖空中间半径约 8~13 的坑,清掉 0.7×(25~34) 里的液体和可碎物(树、仙人掌…)、掉悬空的陨石,
	//     最后 1/10、1/20 的随机点把更外圈(半径到 ~31)也零星变成陨石。所以一坑 = 宽约 40~70 格的碗,几百格(实测见 docs/METEOR_1122.md)。
	//     每格陨石块挖掉掉 1 个陨石(物品 116),3 个熔 1 个陨石锭(熔炉)。
	//   · 镐力:Player.GetPickaxeDamage 里 type 37 && pickPower < 50 → 0,要镐力 50(钨镐 50、金镐 55、铂金镐 59、骨镐 50 …)。
	//   · 烫:TileID.Sets.TouchDamageHot 含 37(还有狱石 58、狱石砖 76、230、684)。身子碰着(含两边头顶,碰撞框外 1 像素)又没有 fireWalk
	//     (黑曜石骷髅这类饰品、黑曜石皮药水)→ 上 Burning(67)20 帧,一直碰一直续:lifeRegen -60 = 每秒掉 30 血、移动速度减半。
	//   · 陨石区:SceneMetrics 附近陨石格 ≥ 75(MeteorTileThreshold)→ ZoneMeteor,刷陨石头(NPC 23,会穿墙飞)。
	//   · 提示文字:Lang.gen[59](键 LegacyWorldGen.59)单机 Main.NewText、服务器广播,颜色 (50,255,130)。
	//     1.4.4 中文「一颗陨石已降落！」类,1.4.5/Port145 换成「有一颗陨石落地了！」;这里认键不认字。
	//     联机:服务器先广播、再发以落点为中心的方块包(tML 40 格,Port145 75 格切 4 块),所以客户端收到话时坑还没到,要等几帧再扫。
	//
	// 做法:
	//   · 定位:全图扫 37 号格,按 8×8 的桶聚成一坨一坨(相邻桶连在一起),每坨报中心、包围框、格数、挖得动几格、离人多远、从哪边进;
	//     地上散落的陨石(流星雨砸的、上次没捡的)也列出来。联机客户端远处没同步就看不到,顺手向服务器要全图(MapSync)。
	//   · 事件:单机挂 WorldGen.meteor(拿到准确落点),联机客户端挂聊天(认键,等方块包到了扫出新坑);都发 meteor_landed(进 highlights)。
	//     单机还盯着 spawnMeteor 标记:一变成 true 发 meteor_coming(今晚午夜落)。流星雨发 meteor_shower。
	//   · 挖:先查镐力(不够直接说差什么镐),走标准寻路 RecedingNav(远路坐晶塔、钩跑都在里面)到坑边不烫的落脚点,
	//     再交给 Harvest.StartKinds 候选池模式把这一坑挖完、捡回来(一条条矿脉挑走得到的最近一条,30 秒没进展拉黑换下一条)。
	//     挖完再扫一遍,剩下的再挖一轮(最多 3 轮)。
	//   · 烫:寻路本来就给"贴着烫块落脚"加价(Search.HotFactor),身上有黑曜石皮药水 AutoConsume 碰着就喝。
	//     这里再兜底:没防火、在烧、血掉到一半(或不到 90)→ 停下挖,走到坑外不烫的地方回血到 85%(最多 40 秒)再接着挖,最多退 8 次。
	//   · 统计:赶路/挖各用几秒、陨石拿到几个、挨打几次(谁打的)、着火几次几秒、最低血、钩爪出钩几次/挂钩几帧/巡航几帧。
	public static class Meteor
	{
		public const int Tile = TileID.Meteorite;      // 37
		public const int Ore = ItemID.Meteorite;       // 116
		public const int NeedPick = 50;
		const int Bucket = 8;

		public sealed class Crater
		{
			public int Id, X0, Y0, X1, Y1, Cx, Cy, Tiles, Diggable, Protected, Wet, Dist, PickBlocked;
			public List<(int x, int y)> Cells = new();
			public bool Zone => Tiles >= SceneMetricsThreshold;
		}
		static int SceneMetricsThreshold => Terraria.SceneMetrics.MeteorTileThreshold;

		// ============ 扫描 ============

		// 全图(或 y < yMax)的陨石块,聚成坑,按离人远近排。主线程
		public static List<Crater> Scan(int yMax = -1, bool withCells = true)
		{
			int w = Main.maxTilesX, h = yMax > 0 ? Math.Min(yMax, Main.maxTilesY - 1) : Main.maxTilesY - 1;
			var buckets = new Dictionary<(int, int), List<(int x, int y)>>();
			for (int x = 1; x < w - 1; x++)
				for (int y = 1; y < h; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || t.TileType != Tile || t.IsActuated) continue;
					var k = (x / Bucket, y / Bucket);
					if (!buckets.TryGetValue(k, out var l)) buckets[k] = l = new List<(int x, int y)>();
					l.Add((x, y));
				}
			var (px, py) = Me();
			var seen = new HashSet<(int, int)>();
			var list = new List<Crater>();
			foreach (var start in buckets.Keys)
			{
				if (!seen.Add(start)) continue;
				var c = new Crater { X0 = int.MaxValue, Y0 = int.MaxValue, X1 = int.MinValue, Y1 = int.MinValue };
				var q = new Queue<(int, int)>();
				q.Enqueue(start);
				long sx = 0, sy = 0;
				while (q.Count > 0)
				{
					var (bx, by) = q.Dequeue();
					foreach (var (x, y) in buckets[(bx, by)])
					{
						c.Tiles++; sx += x; sy += y;
						if (x < c.X0) c.X0 = x; if (x > c.X1) c.X1 = x; if (y < c.Y0) c.Y0 = y; if (y > c.Y1) c.Y1 = y;
						if (withCells) c.Cells.Add((x, y));
					}
					for (int dx = -1; dx <= 1; dx++)
						for (int dy = -1; dy <= 1; dy++)
						{
							var n = (bx + dx, by + dy);
							if (buckets.ContainsKey(n) && seen.Add(n)) q.Enqueue(n);
						}
				}
				c.Cx = (int)(sx / c.Tiles); c.Cy = (int)(sy / c.Tiles);
				c.Dist = (int)Math.Round(Math.Sqrt((double)(c.Cx - px) * (c.Cx - px) + (double)(c.Cy - py) * (c.Cy - py)));
				list.Add(c);
			}
			list = list.OrderBy(c => c.Dist).ToList();
			for (int i = 0; i < list.Count; i++) list[i].Id = i + 1;
			return list;
		}

		// 挖得动的格、被拦的原因数(自己盖的、镐不够、泡水)
		static void Classify(Crater c)
		{
			c.Diggable = c.Protected = c.Wet = c.PickBlocked = 0;
			foreach (var (x, y) in c.Cells)
			{
				if (MineTable.Diggable(x, y, out string why)) c.Diggable++;
				else if (why == "protected") c.Protected++;
				else if (why.StartsWith("pickaxe_too_weak")) c.PickBlocked++;
				if (Harvest.InWater(x, y)) c.Wet++;
			}
		}

		static List<(int x, int y)> DiggableCells(Crater c) =>
			c.Cells.Where(t => Main.tile[t.x, t.y].HasTile && Main.tile[t.x, t.y].TileType == Tile && MineTable.Diggable(t.x, t.y, out _)).ToList();

		// 地上散落的陨石(流星雨砸下来的、背包满没捡的),按离人远近
		public static List<(int x, int y, int stack, int dist)> Loose()
		{
			var (px, py) = Me();
			var l = new List<(int x, int y, int stack, int dist)>();
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it == null || !it.active || it.type != Ore) continue;
				int x = (int)(it.Center.X / 16f), y = (int)(it.Center.Y / 16f);
				l.Add((x, y, it.stack, Math.Abs(x - px) + Math.Abs(y - py)));
			}
			return l.OrderBy(t => t.dist).ToList();
		}

		static (int px, int py) Me()
		{
			var p = Main.LocalPlayer;
			return p == null ? (0, 0) : ((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f));
		}

		static string Dir(int dx, int dy)
		{
			string h = dx > 0 ? $"东 {dx}" : dx < 0 ? $"西 {-dx}" : "";
			string v = dy > 0 ? $"下 {dy}" : dy < 0 ? $"上 {-dy}" : "";
			return (h.Length > 0 && v.Length > 0 ? h + " 格、" + v : h + v) + " 格";
		}

		// ============ 镐力、防火 ============

		// 镐力最高的那把(同镐力取格号小的),没镐 null
		public static Item BestPick(Player p)
		{
			int s = PackScan.Strongest(p, PackScan.Tool.Pick);
			return s >= 0 ? p.inventory[s] : null;
		}

		static string _pickList;
		// 镐力 50~64 的原版镐(运行时从物品数据里读,按镐力排)
		public static string PickList()
		{
			if (_pickList != null) return _pickList;
			var l = new List<(int pick, string name)>();
			for (int id = 1; id < ItemID.Count; id++)
				if (ContentSamples.ItemsByType.TryGetValue(id, out var it) && it.pick >= NeedPick && it.pick < 65 && it.axe == 0 && it.hammer == 0)
					l.Add((it.pick, Lang.GetItemNameValue(id)));
			return _pickList = string.Join("、", l.OrderBy(t => t.pick).Select(t => $"{t.name}({t.pick})")) + ",或者魔矿镐/猩红镐等更好的";
		}

		public static string PickProblem(Player p)
		{
			var b = BestPick(p);
			if (b != null && b.pick >= NeedPick) return "";
			return $"pickaxe_too_weak: 陨石要镐力 {NeedPick},{(b == null ? "身上没有镐" : $"身上最好的是{b.Name}(镐力 {b.pick}),还差 {NeedPick - b.pick}")}。"
				+ $"够用的镐:{PickList()}";
		}

		// 流星头(NPC 23,原版伤害 40)撞一下大概掉多少血:×难度倍率(经典 1 / 专家 2 / 大师 3),减一半防御
		public static int HeadHit(Player p)
		{
			float mul = Main.GameModeInfo.EnemyDamageMultiplier;
			return Math.Max(1, (int)(40 * mul - (p?.statDefense ?? 0) * (Main.masterMode ? 1f : Main.expertMode ? 0.75f : 0.5f)));
		}

		public static string Danger(Player p)
		{
			if (p == null) return "";
			int hit = HeadHit(p);
			var l = new List<string>();
			if (p.statLifeMax2 < hit * 3) l.Add($"流星头撞一下约 {hit} 血,你只有 {p.statLifeMax2} 血上限(撞 {Math.Max(1, (p.statLifeMax2 + hit - 1) / hit)} 下就死)");
			if (!FireSafe(p) && Potions(p) == 0) l.Add("没防火:碰陨石每秒掉 30 血、移动减半,只能站在坑边不烫的地方挖一点;整坑要黑曜石皮药水(黑曜石+火焰花+幌菊+水瓶,炼药桌)或黑曜石骷髅(20 黑曜石,熔炉)");
			return string.Join(";", l);
		}

		public static bool FireSafe(Player p) => p.fireWalk || p.HasBuff(BuffID.ObsidianSkin);
		static int Potions(Player p) => p.inventory.Take(58).Where(i => i != null && !i.IsAir && i.type == ItemID.ObsidianSkinPotion).Sum(i => i.stack);
		static int OreHave(Player p) => p.inventory.Take(58).Where(i => i != null && !i.IsAir && i.type == Ore).Sum(i => i.stack);

		// ============ 落脚点 ============

		// (c,r) 是脚站的那一行:身子两列三行空着、不泡水,脚下两列踩得住,身子外一圈都没有烫块/刺(同 HazardStepOff.SafeStand)
		static bool SafeStand(int c, int r)
		{
			for (int x = c - 1; x <= c + 2; x++)
				for (int y = r - 3; y <= r + 1; y++)
				{
					if (!Predicates.InBounds(x, y)) return false;
					var t = Main.tile[x, y];
					if (t.HasTile && !t.IsActuated && (TileID.Sets.TouchDamageHot[t.TileType] || Nav.Game.NavSnapshot.IsSpike(t.TileType))) return false;
				}
			for (int x = c; x <= c + 1; x++)
			{
				for (int y = r - 2; y <= r; y++)
				{
					var t = Main.tile[x, y];
					if (t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) return false;
					if (t.LiquidAmount > 0) return false;
				}
				var f = Main.tile[x, r + 1];
				if (!f.HasTile || f.IsActuated || !(Main.tileSolid[f.TileType] || Main.tileSolidTop[f.TileType])) return false;
			}
			return true;
		}

		// 坑边的进场点:从靠人那一边往外 1~24 列,每列在坑顶上方 30 行到坑底之间找不烫的落脚点,挑离坑顶那一行最近的(别挑到山顶、树上的平台),
		// 列离坑越近越好
		public static (int x, int y)? Approach(Crater c, int fromX)
		{
			foreach (int side in fromX <= c.Cx ? new[] { -1, 1 } : new[] { 1, -1 })
				for (int d = 1; d <= 24; d++)
				{
					int col = side < 0 ? c.X0 - d : c.X1 + d;
					int best = int.MinValue;
					for (int r = c.Y0 - 30; r <= c.Y1 + 3; r++)
						if (SafeStand(col, r) && (best == int.MinValue || Math.Abs(r - c.Y0) < Math.Abs(best - c.Y0))) best = r;
					if (best != int.MinValue) return (col, best);
				}
			return null;
		}

		// 身边最近的不烫落脚点(退出去回血用):左右 30 列、上下 12 行;outside = 只要坑框外的
		static (int x, int y)? NearestSafe(Player p, Crater c = null)
		{
			int cx = (int)(p.Center.X / 16f), fy = FeetRow(p);
			(int x, int y)? best = null;
			int bestS = int.MaxValue;
			for (int dx = -30; dx <= 30; dx++)
				for (int dy = -12; dy <= 12; dy++)
				{
					int s = Math.Abs(dx) + Math.Abs(dy) * 2;
					int x = cx + dx;
					if (s >= bestS || (c != null && x >= c.X0 - 2 && x <= c.X1 + 2) || !SafeStand(x, fy + dy)) continue;
					bestS = s; best = (x, fy + dy);
				}
			return best;
		}

		static int FeetRow(Player p) => (int)((p.position.Y + p.height - 1f) / 16f);
		static int Col(Player p) => (int)(p.Center.X / 16f);

		// 站在 (c,r)(脚那一行)大概够得着哪些格:原版挖掘手长 tileRangeX 5 / tileRangeY 4 按身子边算,这里往里收一格当余量。
		// 真站到了再用 Reach.CanMineWith 按实际位置算
		static bool RoughReach(int c, int r, int x, int y, int boost) =>
			x >= c - 4 - boost && x <= c + 4 + boost && y >= r - 5 - boost && y <= r + 3 + boost;

		// ============ 挖陨石的单子 ============
		//
		// 剥皮(Peel):陨石碗底下也是陨石,人一进碗就着火(每秒 30 血)。所以先只站在"不烫的落脚点"上挖:
		// 在坑框外扩 10 列、上 25 行下 8 行里找不烫的落脚点,挑"站在那儿够得着的陨石最多"的(一样多挑近的),走过去站定,
		// 按实际位置把够得着的格交给 Harvest 挖(都够得着,它不会再走);挖完重新挑。陨石挖掉以后原来烫的地方会变成能站的,一圈圈往里剥。
		// 剥不动了(没有能站着够到陨石的点):有防火(饰品/黑曜石皮 buff/带着药水)→ 剩下的交给 Harvest 候选池正常挖;
		// 没防火 → hot:"auto"(默认):血上限 ≥ 2.5 下流星头才照挖(血掉到 60% 退到坑外回血),不然收工;hot:"burst" 硬挖;hot:"stop" 收工,报还剩几格要踩着陨石才挖得到。
		// 血掉到一半(不管是不是烫的,流星头一下能打 95)也退到坑外回血。

		enum Ph { Idle, Travel, PeelWalk, PeelDig, Dig, Cool, Done }
		static Ph _ph = Ph.Idle, _coolFrom;
		public static bool IsRunning => _ph is Ph.Travel or Ph.PeelWalk or Ph.PeelDig or Ph.Dig or Ph.Cool;
		static Crater _crater;
		static (int x, int y) _approach, _stand;
		static string _outcome = "idle", _reason = "";
		public static string OutcomeNow => _outcome;   // 11-24 给 TaskWatcher 报 task_done(以前做完不发,tb_wait 干等)
		public static string ReasonNow => _reason;
		static uint _t0, _tTravelEnd, _tEnd, _phaseT0;
		static int _ore0, _pass, _retreats, _hits, _hitDmg, _burnEpisodes, _burnTicks, _minLife, _hookThrows, _hookTicks, _cruiseTicks, _travelHookThrows, _travelCruiseTicks, _deaths;
		static int _want, _travelCapTicks, _peelStands, _peelOre, _peelFails, _standOre0;
		static bool _smelt, _toVoid, _wasBurning, _travelRetry, _burst;
		static readonly Dictionary<string, int> _hitBy = new();
		static readonly HashSet<int> _hookIds = new();
		static readonly HashSet<(int, int)> _badStands = new();
		static string _travelStop = "", _harvestNote = "", _hotMode = "auto";
		const int MaxPasses = 3, MaxRetreats = 8, MaxPeelFails = 6;
		const float RetreatFrac = 0.5f, BurnRetreatFrac = 0.6f, ResumeFrac = 0.85f;
		const int CoolMaxTicks = 60 * 40, PeelWalkTicks = 60 * 30;

		public sealed class Opts
		{
			public int? Id, X, Y;
			public int Count;          // 挖几格(=几个陨石);0 = 整坑
			public bool Smelt;         // 挖完熔成陨石锭(Harvest 的熔锭:不在熔炉旁走去 250 格内最近的)
			public bool? ToVoid;       // 背包快满存虚空袋;null = 身上有就开
			public string Pick = "near";   // near / big:不给 id/x,y 时挑最近的还是最大的
			public string Hot = "auto";   // 剥不动以后、没防火时:burst 照挖(60% 血退出去回血)/ stop 收工 / auto(默认):血上限够挨 2.5 下流星头才 burst,不然 stop
			public bool NoPeel;            // 测试用:不剥皮,直接交给 Harvest 候选池(旧做法)
		}

		static bool _noPeel;

		public static bool Start(Opts o, out string why)
		{
			var p = Main.LocalPlayer;
			why = "";
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if ((why = PickProblem(p)).Length > 0) return false;
			var all = Scan();
			if (all.Count == 0)
			{
				AskSync(force: true);   // 12-02 bug 3:远处可能是旧地形,重新要全图,12 秒后自动再扫(meteor_rescan)
				why = "no_meteor: 全图没有陨石块" + (Main.netMode == NetmodeID.MultiplayerClient && SyncNote(true) is { Length: > 0 } sn ? "(" + sn + ")" : "")
					+ "。" + Rule() + LooseNote();
				return false;
			}
			Crater c;
			if (o.Id is int id) c = all.FirstOrDefault(k => k.Id == id);
			else if (o.X is int x && o.Y is int y) c = all.OrderBy(k => Math.Abs(k.Cx - x) + Math.Abs(k.Cy - y)).First();
			else
			{
				foreach (var k in all) Classify(k);
				// 不给就挑:够大的(≥ 30 格,小的多半是挖剩的、自己放的)里最近的;"big" = 最大的
				var real = all.Where(k => k.Diggable >= 30).ToList();
				if (real.Count == 0) real = all.Where(k => k.Diggable > 0).ToList();
				c = o.Pick == "big" ? real.OrderByDescending(k => k.Diggable).FirstOrDefault() : real.FirstOrDefault();
			}
			if (c == null) { why = o.Id != null ? $"no_such_crater: 没有第 {o.Id} 号坑,一共 {all.Count} 个,/meteor 看列表" : "cannot_dig: 陨石块都挖不了(自己盖的或镐不够)"; return false; }
			Classify(c);
			if (c.Diggable == 0) { why = $"cannot_dig: 第 {c.Id} 号坑 {c.Tiles} 格都挖不了(自己盖的 {c.Protected}、镐不够 {c.PickBlocked})"; return false; }

			_crater = c;
			_want = Math.Max(0, o.Count);
			_smelt = o.Smelt;
			_toVoid = o.ToVoid ?? VoidBag.Has(p);
			_hotMode = o.Hot is "stop" or "burst" ? o.Hot : "auto";
			_noPeel = o.NoPeel;
			_t0 = _phaseT0 = Main.GameUpdateCount;
			_tTravelEnd = _tEnd = 0;
			_ore0 = OreHave(p);
			_pass = _retreats = _hits = _hitDmg = _burnEpisodes = _burnTicks = _hookThrows = _hookTicks = _cruiseTicks = _travelHookThrows = _travelCruiseTicks = _deaths = 0;
			_peelStands = _peelOre = _peelFails = 0;
			_minLife = p.statLife;
			_hitBy.Clear();
			_hookIds.Clear();
			_badStands.Clear();
			_wasBurning = _travelRetry = _burst = false;
			_travelStop = _harvestNote = "";
			_outcome = "running";
			_reason = "";

			int px = Col(p), py = (int)(p.Center.Y / 16f);
			bool near = px >= c.X0 - 12 && px <= c.X1 + 12 && py >= c.Y0 - 20 && py <= c.Y1 + 12;
			var ap = Approach(c, px);
			_approach = ap ?? (c.Cx, c.Y0 - 2);
			string fire = FireSafe(p) ? "有" : Potions(p) > 0 ? $"没有,带黑曜石皮药水 {Potions(p)} 瓶(碰着就喝)" : "没有(只站在不烫的地方挖,剩下要踩陨石的" + (_hotMode == "stop" ? "不挖" : "边挖边退出去回血") + ")";
			if (near)
			{
				DiagLog.Write($"[meteor] 第 {c.Id} 号坑就在身边 ({c.Cx},{c.Cy}) {c.Tiles} 格,直接挖;防火 {fire}");
				_tTravelEnd = Main.GameUpdateCount;
				BeginWork(p);
				return true;
			}
			int far = Math.Abs(_approach.x - px) + Math.Abs(_approach.y - py);
			// 赶路时限:每格 0.3 秒,至少 2 分钟、最多 10 分钟(钩跑出生点→地牢 2188 列实测 137~175 秒)
			_travelCapTicks = Math.Clamp(far * 18, 60 * 120, 60 * 600);
			RecedingNav.Start(_approach.x, _approach.y, ap != null ? RecedingNav.Mode.Stand : RecedingNav.Mode.Near, resumable: true);
			_ph = Ph.Travel;
			DiagLog.Write($"[meteor] 开工:第 {c.Id} 号坑 中心 ({c.Cx},{c.Cy}) 框 ({c.X0},{c.Y0})-({c.X1},{c.Y1}) {c.Tiles} 格(挖得动 {c.Diggable}),"
				+ $"离人 {c.Dist} 格;先走到坑边 ({_approach.x},{_approach.y}){(ap == null ? "(没找到不烫的落脚点,走到坑顶附近)" : "")},时限 {_travelCapTicks / 60} 秒;防火 {fire}");
			return true;
		}

		static bool FireOk(Player p) => FireSafe(p) || Potions(p) > 0;
		static (int, int, int, int) Box => (_crater.X0 - 6, _crater.Y0 - 6, _crater.X1 + 6, _crater.Y1 + 6);
		static List<(int x, int y)> Left() { var (a, b, c, d) = Box; return CellsIn(a, b, c, d); }
		static bool WantDone(Player p) => _want > 0 && OreHave(p) - _ore0 >= _want;

		// 到坑边以后:先剥皮;有防火或者测试关了剥皮就直接整坑挖
		static void BeginWork(Player p)
		{
			if (_noPeel || FireOk(p)) { BeginDig(p, out _); return; }
			PeelNext(p);
		}

		// 挑下一个"站着够得着陨石最多"的不烫落脚点
		internal static string StartDanger(Player p) => Danger(p);

		static void PeelNext(Player p)
		{
			if (WantDone(p)) { Finish("done", ""); return; }
			var cells = Left();
			if (cells.Count == 0) { Finish("done", ""); return; }
			var tool = BestPick(p);
			int boost = tool?.tileBoost ?? 0;
			var c = _crater;
			int pc = Col(p), pr = FeetRow(p);
			(int x, int y)? best = null;
			int bestN = 0, bestScore = int.MinValue;
			for (int x = c.X0 - 10; x <= c.X1 + 10; x++)
				for (int r = c.Y0 - 25; r <= c.Y1 + 8; r++)
				{
					if (_badStands.Contains((x, r)) || !SafeStand(x, r)) continue;
					int n = 0;
					foreach (var t in cells) if (RoughReach(x, r, t.x, t.y, boost)) n++;
					if (n == 0) continue;
					int d = Math.Abs(x - pc) + Math.Abs(r - pr) * 2;
					// 落脚点在坑的另一边:走过去要横穿陨石碗(着火),重罚,这一边剥完再过去
					if ((x < c.Cx) != (pc < c.Cx)) d += 300;
					// 够得着的多优先,每格抵 6 步路(差不多多的挑近的,少走路)
					int score = n * 6 - d;
					if (score > bestScore) { best = (x, r); bestN = n; bestScore = score; }
				}
			if (best == null || _peelFails >= MaxPeelFails)
			{
				DiagLog.Write($"[meteor] 剥皮剥不动了(站过 {_peelStands} 个点、挖 {_peelOre} 格,连着失败 {_peelFails}),还剩 {cells.Count} 格");
				AfterPeel(p, cells.Count);
				return;
			}
			_stand = best.Value;
			_standOre0 = OreHave(p);
			_peelStands++;
			if (Math.Abs(pc - _stand.x) <= 1 && Math.Abs(pr - _stand.y) <= 1) { PeelHere(p); return; }
			RecedingNav.Start(_stand.x, _stand.y, RecedingNav.Mode.Stand);
			_ph = Ph.PeelWalk;
			_phaseT0 = Main.GameUpdateCount;
			DiagLog.Write($"[meteor] 剥皮第 {_peelStands} 个点 ({_stand.x},{_stand.y}),估计够得着 {bestN} 格(还剩 {cells.Count})");
		}

		// 站定了:按实际位置算够得着的格交给 Harvest
		static void PeelHere(Player p)
		{
			var tool = BestPick(p);
			var reach = Left().Where(t => Reach.CanMineWith(p, t.x, t.y, tool)).ToList();
			bool hot = !FireSafe(p) && AutoConsume.TouchesHot(p);
			if (reach.Count == 0 || hot)
			{
				_badStands.Add(_stand);
				_peelFails++;
				DiagLog.Write($"[meteor] 剥皮点 ({_stand.x},{_stand.y}) 人在 ({Col(p)},{FeetRow(p)}){(hot ? " 碰着烫块" : "")},够得着 {reach.Count} 格,换一个");
				PeelNext(p);
				return;
			}
			int want = _want > 0 ? Math.Max(1, _want - (OreHave(p) - _ore0)) : 0;
			if (!Harvest.StartKinds(reach, t => t.HasTile && t.TileType == Tile, want, "陨石", false, new HashSet<int> { Ore }, out string why))
			{ Finish("failed", "Harvest 没接单:" + why); return; }
			_ph = Ph.PeelDig;
			_phaseT0 = Main.GameUpdateCount;
		}

		static void AfterPeel(Player p, int left)
		{
			if (FireOk(p)) { BeginDig(p, out _); return; }
			// 11-23 联机实测(大师,克 200 血):剥皮 212 个后硬挖到 421,两下流星头(95+96)加着火,退的路上死了。
			// 默认 auto:血上限挨不住 2.5 下流星头就不硬挖
			int hh = HeadHit(p);
			bool tooFrail = _hotMode == "auto" && p.statLifeMax2 < hh * 5 / 2;
			if (_hotMode == "stop" || tooFrail)
			{
				string why = tooFrail ? $"血上限 {p.statLifeMax2} 挨不住 2.5 下流星头(一下约 {hh}),没防火不硬挖了;" : "没防火不挖了;";
				Finish(OreHave(p) - _ore0 > 0 ? "done" : "failed", $"还剩 {left} 格要踩着陨石才挖得到,{why}带黑曜石皮药水或黑曜石骷髅再来,或 hot:\"burst\" 硬挖");
				return;
			}
			_burst = true;
			DiagLog.Write($"[meteor] 没防火,剩下 {left} 格硬挖(血到 {BurnRetreatFrac:P0} 退出去回血)");
			BeginDig(p, out _);
		}

		static bool BeginDig(Player p, out string why)
		{
			why = "";
			var fresh = Left();
			int got = OreHave(p) - _ore0;
			int want = _want > 0 ? Math.Max(1, _want - got) : 0;
			if (fresh.Count == 0 || WantDone(p)) { Finish("done", _pass == 0 && _peelStands == 0 ? "坑里已经没有挖得动的陨石了" : ""); return true; }
			_pass++;
			var box = Box;
			if (!Harvest.StartKinds(fresh, t => t.HasTile && t.TileType == Tile, want, "陨石", false, new HashSet<int> { Ore }, out why,
				rescan: _ => CellsIn(box.Item1, box.Item2, box.Item3, box.Item4), scanR: 1, maxR: 1, toVoid: _toVoid, smelt: _smelt))
			{
				Finish("failed", "Harvest 没接单:" + why);
				return false;
			}
			_ph = Ph.Dig;
			_phaseT0 = Main.GameUpdateCount;
			DiagLog.Write($"[meteor] 第 {_pass} 轮整坑挖:{fresh.Count} 格{(want > 0 ? $",还要 {want} 个" : "")}{(_burst ? "(没防火硬挖)" : "")}");
			return true;
		}

		static List<(int x, int y)> CellsIn(int x0, int y0, int x1, int y1)
		{
			var l = new List<(int x, int y)>();
			for (int x = Math.Max(1, x0); x <= x1 && x < Main.maxTilesX - 1; x++)
				for (int y = Math.Max(1, y0); y <= y1 && y < Main.maxTilesY - 1; y++)
				{
					var t = Main.tile[x, y];
					if (t.HasTile && t.TileType == Tile && !t.IsActuated && MineTable.Diggable(x, y, out _)) l.Add((x, y));
				}
			return l;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if ((_ph is Ph.Dig or Ph.PeelDig) && Harvest.IsRunning) Harvest.Stop(why);
			if ((_ph is Ph.Travel or Ph.Cool or Ph.PeelWalk) && RecedingNav.ActiveSelf) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_outcome = outcome;
			_reason = reason;
			_tEnd = Main.GameUpdateCount;
			if (_tTravelEnd == 0) _tTravelEnd = _tEnd;
			_ph = Ph.Done;
			var p = Main.LocalPlayer;
			int got = p == null ? 0 : OreHave(p) - _ore0;
			string smelt = _smelt && _outcome == "done" && p != null && OreHave(p) >= 3 ? " (smelt:剥皮挖的没熔,要熔锭再发 /craft 陨石锭)" : "";
			DiagLog.Write($"[meteor] 结束 {outcome} {reason}:陨石 +{got},赶路 {(_tTravelEnd - _t0) / 60.0:0.0} 秒、挖 {(_tEnd - _tTravelEnd) / 60.0:0.0} 秒、"
				+ $"剥皮 {_peelStands} 个点 {_peelOre} 个、整坑 {_pass} 轮,"
				+ $"挨打 {_hits} 次 {_hitDmg} 血、着火 {_burnEpisodes} 次 {_burnTicks / 60.0:0.0} 秒、最低血 {_minLife}、退出去回血 {_retreats} 次,"
				+ $"出钩 {_hookThrows} 次(赶路 {_travelHookThrows})、挂钩 {_hookTicks} 帧、巡航 {_cruiseTicks} 帧(赶路 {_travelCruiseTicks}){smelt}");
			EventBus.Emit("meteor_dig_done", "{\"outcome\":\"" + Esc(outcome) + "\",\"reason\":\"" + Esc(reason) + "\",\"ore\":" + got + ",\"left\":" + (_crater == null ? 0 : Left().Count) + "}");
		}

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		// 血量兜底:血掉到一半(流星头、僵尸),或者在烧又没防火、掉到 60%,停下退到坑外回血
		static bool NeedRetreat(Player p) =>
			p.statLife < p.statLifeMax2 * RetreatFrac || p.statLife < HeadHit(p) * 1.3f + 10
			|| (!FireSafe(p) && p.HasBuff(BuffID.Burning) && p.statLife < p.statLifeMax2 * BurnRetreatFrac);

		static void Retreat(Player p, Ph from)
		{
			if (_retreats >= MaxRetreats) { if (Harvest.IsRunning) Harvest.Stop("陨石太烫"); Finish("stopped", $"退出去回血 {MaxRetreats} 次了,太危险,收工(带黑曜石皮药水/黑曜石骷髅、更好的盔甲再来)"); return; }
			if (Harvest.IsRunning) Harvest.Stop("血少,先退出去回血");
			if (RecedingNav.ActiveSelf) RecedingNav.Stop();
			_retreats++;
			// 回血点:坑框外最近的不烫落脚点,找不到就回进场点
			var safe = NearestSafe(p, _crater) ?? _approach;
			RecedingNav.Start(safe.x, safe.y, RecedingNav.Mode.Stand);
			_coolFrom = from;
			_ph = Ph.Cool;
			_phaseT0 = Main.GameUpdateCount;
			DiagLog.Write($"[meteor] 血 {p.statLife}/{p.statLifeMax2}{(p.HasBuff(BuffID.Burning) ? " 在烧" : "")},第 {_retreats} 次退到坑外 ({safe.x},{safe.y}) 回血");
		}

		// 主线程每帧
		public static void Tick()
		{
			var p = Main.LocalPlayer;
			Watch(p);
			if (!IsRunning || p == null) return;
			if (!p.active) { Finish("stopped", "no_player"); return; }
			if (p.dead) { if (Harvest.IsRunning) Harvest.Stop("死了"); Finish("failed", "死了"); return; }
			if (Manual.On) { Stop("转人工/急停"); return; }
			uint now = Main.GameUpdateCount;
			switch (_ph)
			{
				case Ph.Travel:
				{
					if (RecedingNav.Active)
					{
						if (now - _phaseT0 <= (uint)_travelCapTicks) return;
						RecedingNav.Stop();
						_travelStop = $"走了 {_travelCapTicks / 60} 秒没到";
					}
					else _travelStop = RecedingNav.LastStop ?? "";
					var c = _crater;
					int col = Col(p), row = (int)(p.Center.Y / 16f);
					bool close = col >= c.X0 - 30 && col <= c.X1 + 30 && row >= c.Y0 - 30 && row <= c.Y1 + 20;
					if (!close && !_travelRetry && _travelStop != "halt")
					{
						// 进场点走不到:改成去坑顶(Near 模式),再走一次
						_travelRetry = true;
						_phaseT0 = now;
						DiagLog.Write($"[meteor] 去坑边 ({_approach.x},{_approach.y}) 没到({_travelStop}),改去坑顶 ({c.Cx},{c.Y0})");
						RecedingNav.Start(c.Cx, c.Y0, RecedingNav.Mode.Near, resumable: true);
						return;
					}
					_tTravelEnd = now;
					if (!close) { Finish("failed", $"走不到陨石坑:{_travelStop} {RecedingNav.LastDetail}"); return; }
					DiagLog.Write($"[meteor] 到坑边了(用 {(now - _t0) / 60.0:0.0} 秒,{_travelStop}),出钩 {_travelHookThrows} 次、巡航 {_travelCruiseTicks} 帧");
					BeginWork(p);
					return;
				}
				case Ph.PeelWalk:
				{
					if (NeedRetreat(p)) { Retreat(p, Ph.PeelWalk); return; }
					if (RecedingNav.Active && now - _phaseT0 < PeelWalkTicks) return;
					if (RecedingNav.ActiveSelf) RecedingNav.Stop();
					PeelHere(p);
					return;
				}
				case Ph.PeelDig:
				{
					if (Harvest.IsRunning) { if (NeedRetreat(p)) Retreat(p, Ph.PeelDig); return; }
					if (Harvest.Reason is "外部叫停" or "oxygen") { Finish("stopped", "采集被叫停:" + Harvest.Reason); return; }
					int got = OreHave(p) - _standOre0;
					_peelOre += Math.Max(0, got);
					if (got <= 0) { _badStands.Add(_stand); _peelFails++; } else _peelFails = 0;
					PeelNext(p);
					return;
				}
				case Ph.Dig:
				{
					if (Harvest.IsRunning) { if (NeedRetreat(p)) Retreat(p, Ph.Dig); return; }
					// Harvest 停了:被叫停就收工;挖完了再扫一遍,还剩就再来一轮
					_harvestNote = $"{Harvest.Outcome} {Harvest.Reason}";
					if (Harvest.Reason is "外部叫停" or "oxygen") { Finish("stopped", "采集被叫停:" + Harvest.Reason); return; }
					int got = OreHave(p) - _ore0;
					if (WantDone(p)) { Finish("done", ""); return; }
					var left = Left();
					if (left.Count == 0) { Finish("done", ""); return; }
					if (_pass >= MaxPasses) { Finish(got > 0 ? "done" : "failed", $"挖了 {_pass} 轮还剩 {left.Count} 格(走不到/够不着):{_harvestNote}"); return; }
					DiagLog.Write($"[meteor] 第 {_pass} 轮完({_harvestNote}),还剩 {left.Count} 格,再挖一轮");
					BeginDig(p, out _);
					return;
				}
				case Ph.Cool:
				{
					bool healed = p.statLife >= p.statLifeMax2 * ResumeFrac && !p.HasBuff(BuffID.Burning);
					// 回血时还碰着烫块(没走到、被怪撞回坑里):再往进场点走
					if (!healed && !FireSafe(p) && !RecedingNav.Active && AutoConsume.TouchesHot(p) && (now - _phaseT0) % 60 == 0)
					{
						DiagLog.Write($"[meteor] 回血时站在烫块上 ({Col(p)},{FeetRow(p)}),回进场点 ({_approach.x},{_approach.y})");
						RecedingNav.Start(_approach.x, _approach.y, RecedingNav.Mode.Stand);
					}
					if (!healed && now - _phaseT0 < CoolMaxTicks) return;
					if (RecedingNav.ActiveSelf) RecedingNav.Stop();
					DiagLog.Write($"[meteor] 回血到 {p.statLife}/{p.statLifeMax2}(等了 {(now - _phaseT0) / 60.0:0.0} 秒),接着挖");
					if (_coolFrom == Ph.Dig) { _pass = Math.Max(0, _pass - 1); BeginDig(p, out _); }   // 退出去不算一轮
					else PeelNext(p);
					return;
				}
			}
		}

		// 统计:每帧都看(单子在跑时才记)
		static void Watch(Player p)
		{
			if (!IsRunning || p == null || !p.active) return;
			bool travel = _ph == Ph.Travel;
			// 出钩:自己的钩爪弹幕新出现一次算一次
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr == null || !pr.active || pr.owner != p.whoAmI || !Main.projHook[pr.type]) continue;
				if (_hookIds.Add(pr.identity)) { _hookThrows++; if (travel) _travelHookThrows++; }
			}
			if (_hookIds.Count > 64) _hookIds.RemoveWhere(id => !Main.projectile.Any(q => q != null && q.active && q.identity == id));
			if (p.grapCount > 0) _hookTicks++;
			if (Nav.Game.NavRunner.PlannedAirborne) { _cruiseTicks++; if (travel) _travelCruiseTicks++; }
			bool burning = p.HasBuff(BuffID.Burning);
			if (burning) _burnTicks++;
			if (burning && !_wasBurning) _burnEpisodes++;
			_wasBurning = burning;
			if (p.statLife < _minLife) _minLife = p.statLife;
		}

		public static void NoteHurt(Player.HurtInfo info)
		{
			if (!IsRunning) return;
			_hits++;
			_hitDmg += info.Damage;
			string who = info.DamageSource.SourceNPCIndex is int n && n >= 0 && n < Main.maxNPCs && Main.npc[n] != null ? Main.npc[n].TypeName
				: info.DamageSource.SourceProjectileType is int pt && pt > 0 ? "弹幕" + Lang.GetProjectileName(pt).Value
				: "别的";
			_hitBy[who] = _hitBy.GetValueOrDefault(who) + 1;
		}

		public static void NoteDeath() { if (IsRunning) _deaths++; }

		// ============ 事件 ============

		static bool _spawnFlagWas;
		static int _pendingTicks, _pendingScanTick;
		static List<(int cx, int cy)> _baseline;
		static string _pendingText = "";

		// 单机/服务器:WorldGen.meteor 落成了(拿到准确落点)
		internal static void OnMeteor(int i, int j)
		{
			if (Main.netMode == NetmodeID.Server || Main.gameMenu || WorldGen.generatingWorld) return;
			var c = Scan(-1, true).FirstOrDefault(k => i >= k.X0 - 5 && i <= k.X1 + 5 && j >= k.Y0 - 10 && j <= k.Y1 + 5);
			Landed(i, j, c, "hook", Lang.gen[59].Value);
		}

		// 【服务器:陨石落了就告诉客户端】(12-03 修 12-02 bug 3:联机打完世吞那晚陨石落在 (5111,466),客户端 /meteor 报"全图没有陨石块",
		// meteor_landed 也没发 —— 客户端靠聊天键 + 10 秒内扫新坑,可服务器根本没把那片的方块发过来(见 MapSync.Resend 的说明),扫不到)。
		// 现在服务器挂 WorldGen.meteor:落成了先把坑那一片(落点 ±40 格)的区块整块重发给每个客户端,再发 212/SubMeteor 带准确落点。
		// 同一条连接按顺序到,客户端收到这个包时坑已经在本地地图上了,直接扫坑发 meteor_landed
		internal static void OnServerMeteor(int i, int j)
		{
			if (Main.netMode != NetmodeID.Server || WorldGen.generatingWorld) return;
			int n = MapSync.Resend(i - 40, j - 40, i + 40, j + 40);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(MapSync.Pk); pk.Write(MapSync.SubMeteor); pk.Write(i); pk.Write(j);
			pk.Send();
			Console.WriteLine($"[AiTerra] meteor: 陨石落在 ({i},{j}),重发区块 {n} 块并通知客户端");
		}

		// 客户端:服务器说陨石落在 (x,y)(那片区块刚重发过)
		internal static void OnServerLanded(int x, int y)
		{
			if (Main.gameMenu) return;
			_pendingTicks = 0;   // 聊天那条路不用再扫了
			if (RecentlyLanded(x, y)) return;
			var c = Scan(-1, true).FirstOrDefault(k => x >= k.X0 - 5 && x <= k.X1 + 5 && y >= k.Y0 - 10 && y <= k.Y1 + 5);
			Landed(x, y, c, "server", Lang.gen[59].Value);
		}

		// 同一颗陨石别报两次(服务器包和聊天扫坑两条路)
		static uint _landedTick;
		static int _landedX = -9999, _landedY = -9999;
		static bool RecentlyLanded(int x, int y) =>
			_landedTick != 0 && Main.GameUpdateCount - _landedTick < 60 * 20 && Math.Abs(_landedX - x) < 80 && Math.Abs(_landedY - y) < 80;

		internal static void OnChat(string key, string text)
		{
			if (key == "LegacyWorldGen.59" && Main.netMode == NetmodeID.MultiplayerClient)
			{
				if (_landedTick != 0 && Main.GameUpdateCount - _landedTick < 60 * 5) return;   // 服务器包已经先到了
				// 方块包跟在话后面到:记下现在有哪些坑,之后 10 秒每秒扫一次地表,找新出来的
				_baseline = Scan(SurfaceScanRow(), false).Select(k => (k.Cx, k.Cy)).ToList();
				_pendingTicks = 600;
				_pendingScanTick = 30;
				_pendingText = text;
				DiagLog.Write($"[meteor] 聊天:{text},等方块包到了找新坑(现有 {_baseline.Count} 个)");
			}
			else if (key != null && key.EndsWith("LegacyWorldGen.92"))
				Shower(text);
		}

		static void Shower(string text)
		{
			DiagLog.Write($"[meteor] 流星雨:{text}");
			EventBus.Emit("meteor_shower", "{\"text\":\"" + Esc(text) + "\",\"note\":\"1.4.5 流星雨:天上砸陨石弹幕(伤害 50/40/35、着火,穿流星套不挨),砸到地 1/16 掉 2~6 个陨石在地上。/meteor 看 loose 去捡\"}");
		}

		internal static void OnShowerLocal(string text) => Shower(text);

		static int SurfaceScanRow() => (int)Math.Min(Main.maxTilesY - 2, Main.rockLayer + 60);

		static void Landed(int x, int y, Crater c, string source, string text)
		{
			if (RecentlyLanded(x, y)) return;
			_landedTick = Main.GameUpdateCount; _landedX = x; _landedY = y;
			var (px, py) = Me();
			var sb = new StringBuilder("{\"x\":").Append(x).Append(",\"y\":").Append(y).Append(",\"source\":\"").Append(source).Append('"')
				.Append(",\"text\":\"").Append(Esc(text)).Append('"');
			if (c != null)
				sb.Append(",\"center\":[").Append(c.Cx).Append(',').Append(c.Cy).Append("],\"tiles\":").Append(c.Tiles)
				  .Append(",\"box\":[").Append(c.X0).Append(',').Append(c.Y0).Append(',').Append(c.X1).Append(',').Append(c.Y1).Append(']');
			sb.Append(",\"dist\":").Append((int)Math.Round(Math.Sqrt((double)(x - px) * (x - px) + (double)(y - py) * (y - py))))
			  .Append(",\"dir\":\"").Append(Esc(Dir(x - px, y - py))).Append('"')
			  .Append(",\"note\":\"陨石落了:/meteor 看坑,/meteor {\\\"dig\\\":true} 去挖(要镐力 50;碰陨石会着火,带黑曜石皮药水更安全)\"}");
			EventBus.Emit("meteor_landed", sb.ToString());
			DiagLog.Write($"[meteor] 落了 ({x},{y}) {source} {(c != null ? $"{c.Tiles} 格 框 ({c.X0},{c.Y0})-({c.X1},{c.Y1})" : "没扫到坑")}");
		}

		// 每帧:单机盯 spawnMeteor 标记;联机等新坑的方块包
		internal static void WorldTick()
		{
			if (Main.gameMenu || Main.netMode == NetmodeID.Server) return;
			RescanTick();
			if (Main.netMode == NetmodeID.SinglePlayer && Main.GameUpdateCount % 60 == 0)
			{
				bool f = WorldGen.spawnMeteor;
				if (f && !_spawnFlagWas)
				{
					string when = !Main.dayTime && Main.time > 16200 ? "马上" : !Main.dayTime ? $"今晚午夜(还有约 {(16200 - Main.time) / 60:0} 秒)" : "今晚午夜";
					EventBus.Emit("meteor_coming", "{\"when\":\"" + Esc(when) + "\",\"note\":\"打了世界吞噬怪/克苏鲁之脑(或每晚 1/50):陨石标记有了,夜里 0:00 落。落了会发 meteor_landed\"}");
					DiagLog.Write($"[meteor] spawnMeteor 标记有了,{when}落");
				}
				_spawnFlagWas = f;
			}
			if (_pendingTicks > 0)
			{
				_pendingTicks--;
				if (--_pendingScanTick > 0) return;
				_pendingScanTick = 60;
				var now = Scan(SurfaceScanRow(), false);
				var fresh = now.Where(k => k.Tiles >= 30 && !_baseline.Any(b => Math.Abs(b.cx - k.Cx) < 40 && Math.Abs(b.cy - k.Cy) < 40)).OrderByDescending(k => k.Tiles).FirstOrDefault();
				if (fresh != null) { _pendingTicks = 0; Landed(fresh.Cx, fresh.Y0, fresh, "chat+scan", _pendingText); }
				else if (_pendingTicks <= 0)
				{
					EventBus.Emit("meteor_landed", "{\"source\":\"chat\",\"text\":\"" + Esc(_pendingText) + "\",\"note\":\"聊天说陨石落了,10 秒里没扫到新坑(远处没同步)。/map_sync {\\\"request\\\":true} 要全图,再 /meteor 找\"}");
					DiagLog.Write("[meteor] 聊天说落了,10 秒没扫到新坑");
				}
			}
		}

		// ============ 回包 ============

		// empty:这次全图一格陨石都没扫到
		static string SyncNote(bool empty = false)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return "";
			var (loaded, total) = MapSync.Progress();
			if (loaded < total)
				return $"联机远处没同步:已同步 {loaded}/{total} 块,看不到的地方可能还有陨石,已向服务器要全图,十几秒后再查";
			// 12-02 bug 3:Progress 100% 也可能是旧地形(服务器液体沉降/进困难模式后不再给远处发方块变化,见 MapSync.Resend)
			if (empty && _rescanAt == 0)
				return $"已同步 {loaded}/{total} 块,刚向服务器重新要过全图(30 秒内不重复要),地图是新的";
			if (empty)
				return $"客户端记着已同步 {loaded}/{total} 块,但远处可能是旧地形(服务器液体沉降、进困难模式后不再发远处的方块变化);"
					+ $"已自动向服务器重新要全图,约 {RescanTicks / 60} 秒后自动再扫一遍,结果推 meteor_rescan 事件(也可以那时再 /meteor)";
			return "";
		}

		static uint _syncAskedAt;
		// force:Progress 100% 也重新要(全图一格陨石都没扫到时,12-02 bug 3);30 秒内只要一次
		static bool AskSync(bool force = false)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return false;
			var (loaded, total) = MapSync.Progress();
			if (loaded >= total && !force) return false;
			if (_syncAskedAt != 0 && Main.GameUpdateCount - _syncAskedAt < 60 * (force ? 30 : 60)) return false;
			_syncAskedAt = Main.GameUpdateCount;
			MapSync.Request();
			if (force) _rescanAt = Main.GameUpdateCount + RescanTicks;
			DiagLog.Write($"[meteor] 向服务器重新要全图(已同步 {loaded}/{total}{(force ? ",全图没扫到陨石" : "")})");
			return true;
		}

		// 自动重新要全图以后过这么久再扫一遍,推 meteor_rescan
		const int RescanTicks = 60 * 12;
		static uint _rescanAt;

		static void RescanTick()
		{
			if (_rescanAt == 0 || Main.GameUpdateCount < _rescanAt) return;
			_rescanAt = 0;
			var all = Scan(-1, false);
			var (loaded, total) = MapSync.Progress();
			var sb = new StringBuilder("{\"craters\":").Append(all.Count).Append(",\"tiles\":").Append(all.Sum(k => k.Tiles))
				.Append(",\"map_sync\":[").Append(loaded).Append(',').Append(total).Append(']');
			if (all.Count > 0)
			{
				var c = all[0];
				sb.Append(",\"nearest\":{\"center\":[").Append(c.Cx).Append(',').Append(c.Cy).Append("],\"tiles\":").Append(c.Tiles).Append(",\"dist\":").Append(c.Dist).Append('}')
				  .Append(",\"note\":\"重新同步全图后扫到 ").Append(all.Count).Append(" 个陨石坑:/meteor 看列表,/meteor {\\\"dig\\\":true} 去挖\"");
			}
			else sb.Append(",\"note\":\"重新同步全图后还是没有陨石块(确实没落,或者落了又被挖掉了)\"");
			EventBus.Emit("meteor_rescan", sb.Append('}').ToString());
			DiagLog.Write($"[meteor] 重新同步后再扫:{all.Count} 个坑");
		}

		public static string Rule() =>
			"陨石只在 WorldGen.spawnMeteor 标记有了以后的夜里 0:00 落:打死世界吞噬怪/克苏鲁之脑第一次必落、以后 1/2;打过它们以后每晚入夜 1/50。"
			+ "打碎暗影珠/猩红之心不会落陨石(第 3 颗出 boss,打掉 boss 才算)。地表已有很多陨石(小世界 400 格)就不再落;1.4.5 落不下来时 1/3 改下流星雨";

		static string LooseNote()
		{
			var l = Loose();
			return l.Count == 0 ? "" : $"。地上有散落的陨石 {l.Sum(t => t.stack)} 个({l.Count} 堆),最近一堆 ({l[0].x},{l[0].y}) 离 {l[0].dist} 格:/mine_item {{\"item\":116}} 会去捡";
		}

		public static string FindJson(int n)
		{
			var p = Main.LocalPlayer;
			var all = Scan();
			AskSync(force: all.Count == 0);
			foreach (var c in all) Classify(c);
			var (px, py) = Me();
			var sb = new StringBuilder("{\"ok\":true,\"craters\":").Append(all.Count).Append(",\"tiles\":").Append(all.Sum(c => c.Tiles));
			sb.Append(",\"list\":[");
			for (int i = 0; i < all.Count && i < n; i++)
			{
				var c = all[i];
				if (i > 0) sb.Append(',');
				var ap = Approach(c, px);
				sb.Append("{\"id\":").Append(c.Id).Append(",\"center\":[").Append(c.Cx).Append(',').Append(c.Cy).Append(']')
				  .Append(",\"top\":[").Append(c.Cx).Append(',').Append(c.Y0).Append(']')
				  .Append(",\"box\":[").Append(c.X0).Append(',').Append(c.Y0).Append(',').Append(c.X1).Append(',').Append(c.Y1).Append(']')
				  .Append(",\"tiles\":").Append(c.Tiles).Append(",\"diggable\":").Append(c.Diggable)
				  .Append(",\"dist\":").Append(c.Dist).Append(",\"dir\":\"").Append(Esc(Dir(c.Cx - px, c.Cy - py))).Append('"')
				  .Append(",\"zone\":").Append(c.Zone ? "true" : "false");
				if (ap is { } a) sb.Append(",\"approach\":[").Append(a.x).Append(',').Append(a.y).Append(']');
				if (c.Protected > 0) sb.Append(",\"protected\":").Append(c.Protected);
				if (c.PickBlocked > 0) sb.Append(",\"pick_blocked\":").Append(c.PickBlocked);
				if (c.Wet > 0) sb.Append(",\"wet\":").Append(c.Wet);
				if (c.Y0 > Main.worldSurface) sb.Append(",\"underground\":true");
				sb.Append('}');
			}
			sb.Append(']');
			var loose = Loose();
			sb.Append(",\"loose\":{\"stacks\":").Append(loose.Count).Append(",\"ore\":").Append(loose.Sum(t => t.stack)).Append(",\"near\":[");
			for (int i = 0; i < loose.Count && i < 5; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append("{\"x\":").Append(loose[i].x).Append(",\"y\":").Append(loose[i].y).Append(",\"stack\":").Append(loose[i].stack).Append(",\"dist\":").Append(loose[i].dist).Append('}');
			}
			sb.Append("]}");
			if (p != null)
			{
				var bp = BestPick(p);
				sb.Append(",\"pick\":{\"need\":").Append(NeedPick).Append(",\"have\":").Append(bp?.pick ?? 0)
				  .Append(",\"name\":\"").Append(Esc(bp?.Name ?? "")).Append("\",\"ok\":").Append((bp?.pick ?? 0) >= NeedPick ? "true" : "false").Append('}');
				string pp = PickProblem(p);
				if (pp.Length > 0) sb.Append(",\"pick_note\":\"").Append(Esc(pp)).Append('"');
				sb.Append(",\"fire_safe\":").Append(FireSafe(p) ? "true" : "false").Append(",\"obsidian_skin_potions\":").Append(Potions(p))
				  .Append(",\"have_ore\":").Append(OreHave(p));
				sb.Append(",\"in_zone\":").Append(p.ZoneMeteor ? "true" : "false");
				sb.Append(",\"head_hit\":").Append(HeadHit(p));
				string dg = Danger(p);
				if (dg.Length > 0) sb.Append(",\"danger\":\"").Append(Esc(dg)).Append('"');
			}
			sb.Append(",\"downed_boss2\":").Append(NPC.downedBoss2 ? "true" : "false");
			if (Main.netMode == NetmodeID.SinglePlayer)
				sb.Append(",\"spawn_meteor\":").Append(WorldGen.spawnMeteor ? "true" : "false");
			sb.Append(",\"night\":").Append(Main.dayTime ? "false" : "true").Append(",\"time\":").Append((int)Main.time);
			// 地表以上陨石格超过上限就不会再落
			int cap = (int)(400.0 * Main.maxTilesX / 4200.0);
			int surf = all.Where(c => c.Y0 < Main.worldSurface).Sum(c => c.Cells.Count(t => t.y < Main.worldSurface));
			sb.Append(",\"surface_tiles\":").Append(surf).Append(",\"surface_cap\":").Append(cap);
			string sn = SyncNote(all.Count == 0);
			if (sn.Length > 0) sb.Append(",\"map_sync\":\"").Append(Esc(sn)).Append('"');
			if (Main.netMode == NetmodeID.MultiplayerClient)
			{
				var (ld, tt) = MapSync.Progress();
				sb.Append(",\"map_sync_sections\":[").Append(ld).Append(',').Append(tt).Append(']');
				if (_rescanAt != 0) sb.Append(",\"rescan_in_s\":").Append(Math.Max(0, (int)(_rescanAt - Main.GameUpdateCount) / 60));
			}
			sb.Append(",\"rule\":\"").Append(Esc(Rule())).Append('"');
			if (all.Count == 0) sb.Append(",\"note\":\"全图没有陨石块\"");
			return sb.Append('}').ToString();
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			uint end = _tEnd > 0 ? _tEnd : Main.GameUpdateCount;
			uint tEnd = _tTravelEnd > 0 ? _tTravelEnd : end;
			var sb = new StringBuilder("{\"ok\":true,\"meteor\":{\"phase\":\"").Append(_ph).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"outcome\":\"").Append(_outcome).Append("\",\"reason\":\"").Append(Esc(_reason)).Append('"');
			if (_crater != null)
			{
				var c = _crater;
				sb.Append(",\"crater\":{\"id\":").Append(c.Id).Append(",\"center\":[").Append(c.Cx).Append(',').Append(c.Cy).Append("],\"box\":[")
				  .Append(c.X0).Append(',').Append(c.Y0).Append(',').Append(c.X1).Append(',').Append(c.Y1).Append("],\"tiles\":").Append(c.Tiles)
				  .Append(",\"diggable\":").Append(c.Diggable).Append(",\"left\":").Append(CellsIn(c.X0 - 6, c.Y0 - 6, c.X1 + 6, c.Y1 + 6).Count).Append('}');
				sb.Append(",\"approach\":[").Append(_approach.x).Append(',').Append(_approach.y).Append(']');
				sb.Append(",\"want\":").Append(_want).Append(",\"peel_stands\":").Append(_peelStands).Append(",\"peel_ore\":").Append(_peelOre).Append(",\"burst\":").Append(_burst ? "true" : "false").Append(",\"hot_mode\":\"").Append(_hotMode).Append('"').Append(",\"ore\":").Append(p == null ? 0 : OreHave(p) - _ore0).Append(",\"pass\":").Append(_pass)
				  .Append(",\"travel_s\":").Append(Math.Round((tEnd - _t0) / 60.0, 1))
				  .Append(",\"dig_s\":").Append(_tTravelEnd > 0 ? Math.Round((end - _tTravelEnd) / 60.0, 1) : 0)
				  .Append(",\"travel_stop\":\"").Append(Esc(_travelStop)).Append('"')
				  .Append(",\"hits\":").Append(_hits).Append(",\"hit_damage\":").Append(_hitDmg)
				  .Append(",\"hit_by\":{").Append(string.Join(",", _hitBy.Select(kv => "\"" + Esc(kv.Key) + "\":" + kv.Value))).Append('}')
				  .Append(",\"burn_times\":").Append(_burnEpisodes).Append(",\"burn_s\":").Append(Math.Round(_burnTicks / 60.0, 1))
				  .Append(",\"min_life\":").Append(_minLife).Append(",\"retreats\":").Append(_retreats).Append(",\"deaths\":").Append(_deaths)
				  .Append(",\"hook\":{\"throws\":").Append(_hookThrows).Append(",\"travel_throws\":").Append(_travelHookThrows)
				  .Append(",\"hooked_ticks\":").Append(_hookTicks).Append(",\"cruise_ticks\":").Append(_cruiseTicks).Append(",\"travel_cruise_ticks\":").Append(_travelCruiseTicks).Append('}');
			}
			sb.Append("},\"harvest\":").Append(Harvest.StatusJson()).Append('}');
			return sb.ToString();
		}

		// 测试用:单机在 (x,y) 落一颗(原版 meteor,不管人在不在旁边)/ 随机落(原版 dropMeteor)/ 设标记
		public static string DebugJson(string op, int? x, int? y)
		{
			if (Main.netMode != NetmodeID.SinglePlayer) return "{\"ok\":false,\"error\":\"single_player_only\"}";
			switch (op)
			{
				case "drop_at":
					if (x == null || y == null) return "{\"ok\":false,\"error\":\"bad_params\",\"usage\":\"{\\\"debug\\\":\\\"drop_at\\\",\\\"x\\\":..,\\\"y\\\":..} y 给地面那一行\"}";
					bool ok = WorldGen.meteor(x.Value, y.Value, ignorePlayers: true);
					return "{\"ok\":" + (ok ? "true" : "false") + (ok ? "" : ",\"error\":\"not_landed\",\"detail\":\"原版 meteor 拒绝了:70×70 里有 NPC/箱子/地牢砖/神庙砖/祭坛,或贴着世界边\"") + "}";
				case "drop":
				{
					int before = Scan(-1, false).Sum(c => c.Tiles);
					WorldGen.dropMeteor();
					int after = Scan(-1, false).Sum(c => c.Tiles);
					return "{\"ok\":true,\"landed\":" + (after > before ? "true" : "false") + ",\"new_tiles\":" + (after - before) + "}";
				}
				case "flag":
					WorldGen.spawnMeteor = true;
					return "{\"ok\":true,\"spawn_meteor\":true,\"note\":\"夜里 time>16200(0:00)落,/debug_time 调时间\"}";
				default:
					return "{\"ok\":false,\"error\":\"unknown_debug\",\"ops\":[\"drop_at\",\"drop\",\"flag\"]}";
			}
		}
	}

	public class MeteorSystem : ModSystem
	{
		static FieldInfo _textF;

		public override void Load()
		{
			On_WorldGen.meteor += OnMeteor;
			if (Main.dedServ) return;
			_textF = typeof(NetworkText).GetField("_text", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
			On_ChatHelper.DisplayMessage += OnDisplay;
			lock (EventBus.Urgent) EventBus.Urgent.Add("meteor_landed");
		}

		public override void Unload()
		{
			On_WorldGen.meteor -= OnMeteor;
			if (Main.dedServ) return;
			On_ChatHelper.DisplayMessage -= OnDisplay;
		}

		static bool OnMeteor(On_WorldGen.orig_meteor orig, int i, int j, bool ignorePlayers)
		{
			bool ok = orig(i, j, ignorePlayers);
			try { if (ok) { if (Main.netMode == NetmodeID.Server) Meteor.OnServerMeteor(i, j); else Meteor.OnMeteor(i, j); } }
			catch (Exception e) { DiagLog.Write("[meteor] meteor hook: " + e.Message); }
			return ok;
		}

		static void OnDisplay(On_ChatHelper.orig_DisplayMessage orig, NetworkText text, Color color, byte author)
		{
			orig(text, color, author);
			try
			{
				// 单机的 ChatHelper.BroadcastChatMessage 也直接走 DisplayMessage(作者 255),所以流星雨单机联机都在这认;
				// 陨石落地单机由 meteor 钩子管(有准确落点),这里只管联机客户端
				if (author != 255 || text == null || _textF == null || Main.netMode == NetmodeID.Server) return;
				Meteor.OnChat(_textF.GetValue(text) as string, text.ToString());
			}
			catch (Exception e) { DiagLog.Write("[meteor] chat hook: " + e.Message); }
		}

		public override void PostUpdateEverything()
		{
			if (Main.dedServ) return;
			try { Meteor.WorldTick(); Meteor.Tick(); }
			catch (Exception e) { DiagLog.Write("[meteor] tick: " + e); }
		}
	}

	public class MeteorPlayer : ModPlayer
	{
		public override void OnHurt(Player.HurtInfo info)
		{
			if (Player.whoAmI == Main.myPlayer) Meteor.NoteHurt(info);
		}

		public override void Kill(double damage, int hitDirection, bool pvp, Terraria.DataStructures.PlayerDeathReason damageSource)
		{
			if (Player.whoAmI == Main.myPlayer) Meteor.NoteDeath();
		}
	}

	// 【/meteor 陨石】(11-22,Actions/Meteor.cs)
	//   {} 或 {"find":true}                         全图的陨石坑(按离人远近)、地上散落的陨石、镐力够不够、防火、陨石规则;n 报几个(默认 8)
	//   {"dig":true}                                挖最近的一坑(≥ 30 格的里最近的);"id":N 挖第 N 号;"x","y" 挖离那里最近的;"pick":"big" 挑最大的
	//                                               "count":N 只挖 N 个;"smelt":true 挖完熔成陨石锭;"to_void":true/false
	//                                               "hot":"auto"(默认,血上限够挨 2.5 下流星头才硬挖)/"burst"/"stop":只站不烫的地方挖完以后,剩下要踩陨石的格没防火时硬挖(60% 血退出去回血)还是收工
	//   /meteor_status                              进度和统计(用时、陨石数、挨打、着火、出钩/挂钩/巡航)
	//   /meteor_stop                                停
	//   {"debug":"drop_at","x":..,"y":..} / {"debug":"drop"} / {"debug":"flag"}   测试用(单机):指定处落 / 原版随机落 / 设今晚落的标记
	internal static class MeteorHttp
	{
		public static bool Handles(string path) => path is "/meteor" or "/meteor_status" or "/meteor_stop";

		static bool Flag(JsonElement o, string k) => o.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True
			|| (v.ValueKind == JsonValueKind.String && v.GetString() is "true" or "1"));
		static int? Int(JsonElement o, string k) => o.TryGetProperty(k, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;
		static string Str(JsonElement o, string k) => o.TryGetProperty(k, out var v) ? HttpParams.AsText(v) : null;

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			JsonElement o;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				o = doc.RootElement.Clone();
			}
			catch (JsonException e) { return (400, "{\"ok\":false,\"error\":\"bad_json\",\"detail\":\"" + HttpServerSystem.JsonEscPublic(e.Message) + "\"}"); }
			if (o.ValueKind != JsonValueKind.Object) o = JsonDocument.Parse("{}").RootElement.Clone();
			if (Main.gameMenu) return (409, "{\"ok\":false,\"error\":\"not_in_world\"}");

			if (path == "/meteor_status") return Game(() => (200, Meteor.StatusJson()));
			if (path == "/meteor_stop") return Game(() => { bool was = Meteor.IsRunning; Meteor.Stop(); return (200, "{\"ok\":true,\"was_running\":" + (was ? "true" : "false") + "}"); });
			if (Str(o, "debug") is { Length: > 0 } dbg) return Game(() => (200, Meteor.DebugJson(dbg, Int(o, "x"), Int(o, "y"))), 8000);
			if (!Flag(o, "dig")) return Game(() => (200, Meteor.FindJson(Math.Clamp(Int(o, "n") ?? 8, 1, 50))), 8000);

			var opts = new Meteor.Opts
			{
				Id = Int(o, "id"), X = Int(o, "x"), Y = Int(o, "y"),
				Count = Math.Max(0, Int(o, "count") ?? 0),
				Smelt = Flag(o, "smelt"),
				ToVoid = o.TryGetProperty("to_void", out var tv) ? tv.ValueKind == JsonValueKind.True : null,
				Pick = Str(o, "pick") ?? "near",
				Hot = Str(o, "hot") ?? "auto",
				NoPeel = Flag(o, "no_peel"),
			};
			return Game(() =>
			{
				if (!Meteor.Start(opts, out string why))
				{
					string code = why.Split(':')[0];
					return (409, "{\"ok\":false,\"accepted\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(code) + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}");
				}
				string dg = Meteor.StartDanger(Main.LocalPlayer);
				return (200, "{\"ok\":true,\"accepted\":true,\"status\":" + Meteor.StatusJson() + (dg.Length > 0 ? ",\"danger\":\"" + HttpServerSystem.JsonEscPublic(dg) + "\"" : "")
					+ ",\"note\":\"走标准寻路(钩跑/晶塔)到坑边,再整坑挖完捡回来。进度 /meteor_status,停 /meteor_stop\"}");
			}, 8000);
		}

		static (int Status, string Body) Game(Func<(int, string)> work, int timeoutMs = 2500) =>
			HttpServerSystem.OnMain(work, out var r, timeoutMs: timeoutMs) ? r
				: (503, "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"Game thread did not respond; the game may be paused.\"}");
	}
}
