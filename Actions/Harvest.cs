using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;

namespace AiTerra
{
	// 一条指令收完一片:砍附近的树,或者挖完一坨矿。调用方只发一次再轮询,不用一步一步指挥。
	// 走路归 nav2,挥工具归 ItemUseCoordinator,这里只编排,不写控制帧
	public static class Harvest
	{
		enum Kind { Tree, Vein }
		// Bag:按物品挖时背包快满,存虚空袋;Smelt:挖完走去熔炉熔锭(11-19)
		enum Ph { Idle, Next, Walk, Swing, Settle, GatherWalk, GatherWait, Home, Breathe, Done, DropSettle, Bag, Smelt }

		const string Owner = "harvest";
		const int MaxVeinTiles = 300;
		const int MaxFailedTargets = 4;
		const int MaxWalksPerTarget = 2;
		// 神庙模式(StartTrapList)只走一次:走不到的交给钩爪/脚手架那一轮,别每格等两次 12 秒规划
		static int _walkLimit = MaxWalksPerTarget;
		const int MaxGatherHops = 40;

		// 树倒了等掉落物落地。树高 20 格,掉得最慢的要一秒
		const int SettleTicks = 60;
		// 潜水挖掉一格等掉落物出来再找。憋着气,不等一整个 SettleTicks
		const int DiveSettleTicks = 10;
		// 只捡不挖时,以给的坐标为中心找这么远。东西在水里会漂
		const int DropRadius = 6;
		const int LootNearCells = 12;
		// 走到这么近原版就会把东西吸过来(defaultItemGrabRange=42,再加半个身子)
		const float GrabPx = 56f;
		const int PullTicks = 20;
		const int MaxPullWaits = 6;

		// 找树根往上下各看这么多行。地表起伏大,树常常比人高或低十几格
		const int TreeRows = 40;

		// 走到比手长再近一格才停。nav2 停稳后还有几像素偏差,卡着手长的边会够不着
		const int ReachMargin = 1;

		// 复活后等人落地再清墓碑,只清身边的。远处的归 tb_clear_graves
		const int AutoGraveDelayTicks = 120;
		const int AutoGraveRadius = 60;
		// 【复活自动清墓碑的开关】(11-23 大师档第一天:主播要留墓地等阿比盖尔之花;出生点墓地有僵尸,复活就被拖下坑打死、
		// 又多一块墓碑,克开局死了二十多次)。/clear_graves {"auto":false} 关,存进配置 AutoClearGraves。
		// 开着也不是见了就清:夜里不清、墓碑附近有敌怪不清;清到一半天黑了/怪过来了就停
		public static bool AutoGraves = true;
		const int AutoGraveEnemyTiles = 25;   // 墓碑或人周围这么多格内有敌怪就不自动清
		public static string AutoGraveLast = "";   // 最近一次复活后自动清墓碑的结果(清了/为什么没清),/clear_graves 回给调用方
		static bool _autoGrave;   // 这一单是复活后自动开的

		static int _graveWait;
		static Kind _kind;
		static Ph _ph = Ph.Idle;
		static int _wantTrees, _wantWood, _radius;
		static (int x, int y) _target;
		static List<(int x, int y)> _vein = new();
		static readonly HashSet<(int, int)> _skipped = new();
		static readonly HashSet<int> _skippedDrops = new();
		static Rectangle _area;
		static Dictionary<int, int> _before = new();
		static int _finished, _failed, _walks, _hops, _frames, _drop;
		static bool _swinging, _useAxe, _useHammer, _dive, _dropsOnly, _wetOk;
		static (int x, int y) _home;   // 潜水干完回到这里
		static int _veinType;
		static string _gained = "{}";
		static string _why = "";   // 最近一次为什么没成,全失败时报给调用方

		public static string Outcome = "idle";
		public static string Reason = "";

		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;
		// 开过几单(Begin 一次加一):RescueNpc 用它认"我开工以后 agent 又叫了挖矿/采集"(12-05 两边抢导航)
		public static int Jobs { get; private set; }
		// /mine_tile 点名的那几格(挖完 _vein 会删掉,状态里要一直报它们现在的样子)
		static List<(int x, int y)> _askedCells;
		// 正在跑的这一单(给 /mine_tile 说"把哪一单顶掉了"):purpose + 当前目标格;没在跑 null
		public static string RunningLabel => IsRunning ? $"{Purpose()} ({_target.x},{_target.y})" : null;
		public static int Finished => _finished;
		public static int DropsLeft => _skippedDrops.Count;

		// 正在挥工具。手要留给这里,远处的怪不抢(规则见 Combat)
		public static bool NeedsHand => _ph == Ph.Swing;

		public static bool StartChop(int trees, int wood, int radius, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : Tool(p, Kind.Tree) == null ? "no_axe" : "";
			if (why.Length > 0) return false;

			Begin(Kind.Tree, "tree");
			_wantTrees = trees;
			_wantWood = wood;
			_radius = radius;
			DiagLog.Write($"[harvest] 砍树 trees={trees} wood={wood} radius={radius}");
			return true;
		}

		// 只砍这几棵(宝石农场收获,11-08):roots 是树根那格,area 是捡掉落的范围(整个农场)。
		// 别的和 /chop 一样:走过去、砍根整棵倒、等掉落落地、捡
		// 11-22 野外宝石树(GemTrees):area 给 Rectangle.Empty = 每棵树各按自己周围捡;want > 0 = 砍够这么多棵就停(roots 多给几棵候选,走不到的跳过换下一棵)
		// wantItems:这几样背包快满也照捡(LootPickup 的"剩 3 格普通方块不占新格"会把宝石果当方块拦下,11-22 实测砍翡翠树宝石果留在地上)
		// dig:走过去和捡掉落可以挖路(11-22 宝石树在地下,常和人不在同一个洞里;砍树默认只走现成的路,实测隔 2 行石头就 no_route)
		public static bool StartChopAt(List<(int x, int y)> roots, Rectangle area, out string why, int want = 0, HashSet<int> wantItems = null, bool dig = false)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : Tool(p, Kind.Tree) == null ? "no_axe" : roots.Count == 0 ? "no_tree" : "";
			if (why.Length > 0) return false;
			if (dig && ClearWay.PickSlot(p) < 0) dig = false;   // 没镐挖不了,照旧只走现成的路
			Begin(Kind.Tree, "tree");
			_wantItems = wantItems;
			_treeDig = dig;
			_wantTrees = want > 0 ? System.Math.Min(want, roots.Count) : roots.Count;
			_wantWood = 0;
			_radius = 0;
			_treeList = roots.ToList();
			_treeArea = area;
			DiagLog.Write($"[harvest] 砍指定的树 {roots.Count} 棵");
			return true;
		}

		static List<(int x, int y)> _treeList;
		static Rectangle _treeArea;
		static bool _treeDig;

		// 挖指定的一格,够不着自己走过去。树要砍根才倒,给到树上哪一格都按根算
		public static bool StartTile(int x, int y, out string why, bool force = false, bool noGather = false)
		{
			var p = Main.LocalPlayer;
			why = "";
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (!Predicates.InBounds(x, y) || !Main.tile[x, y].HasTile) { why = "no_tile"; return false; }
			// 自己盖的房子、场地里的东西不挖(11-08 直播:导航进不了军火商住的房子,肥鱼 tb_mine 把那间的椅子挖了,房子不合格了)。
			// 真要挖给 force:true
			if (!force && Blueprints.Protects(x, y))
			{
				why = $"protected_blueprint:({x},{y}) 是自己盖的房子/场地里的东西(type={Main.tile[x, y].TileType}),不挖。真要挖加 force:true";
				return false;
			}

			bool axe = Main.tileAxe[Main.tile[x, y].TileType];
			if (axe) ItemUseCoordinator.TrySnapTree(ref x, ref y);
			else if (DigTable.CostFrames(x, y) >= DigTable.Unmineable)
			{
				why = DigTable.IsForbidden(Main.tile[x, y].TileType) ? "forbidden_tile"
					: UnbreakableWall.At(x, y) ? "unbreakable_wall: " + UnbreakableWall.Why(x, y)   // 12-02 bug 8
					: !WorldGen.CanKillTile(x, y) ? "blocked" : ClearWay.PickSlot(p) < 0 ? "no_pickaxe" : "pickaxe_too_weak: " + PickNeed.Explain(p, x, y);   // 11-20:说清要镐力几、身上最好的几
				return false;
			}

			Begin(Kind.Vein, "tile");
			_useAxe = axe;
			if (Tool(p, Kind.Vein) == null) { why = axe ? "no_axe" : "no_pickaxe"; _ph = Ph.Done; Outcome = "failed"; Reason = why; return false; }
			_veinType = Main.tile[x, y].TileType;
			_vein = new List<(int x, int y)> { (x, y) };
			// 【多格家具:哪一格够得着就挥哪一格】(11-19 联机第五天 克 bug 19:/chest_take 掏空后挖箱子,人就站在箱子旁边,
			// 给的锚点那格差一行够不着,去规划站位 12 秒没结果)。箱子、生命果这种多格的东西挖哪格都整个掉,四格都算目标
			if (!axe && TileObjectData.GetTileData(Main.tile[x, y]) is { } od)
			{
				var tl = TileObjectData.TopLeft(x, y);
				for (int dx = 0; dx < od.Width; dx++)
					for (int dy = 0; dy < od.Height; dy++)
					{
						int ox = tl.X + dx, oy = tl.Y + dy;
						if ((ox, oy) != (x, y) && Predicates.InBounds(ox, oy) && Main.tile[ox, oy].HasTile && Main.tile[ox, oy].TileType == _veinType)
							_vein.Add((ox, oy));
					}
			}
			_area = new Rectangle(x - 6, y - (axe ? 30 : 6), 13, axe ? 34 : 13);
			_noGather = noGather;
			_noBan = true;   // 11-21:点名挖这一格的不看规划失败拉黑,照走
			_askedCells = new List<(int x, int y)>(_vein);
			// 水下的格从岸上挖(11-23 bug 6:tb_mine 挖到水下水晶就收工,人留在湖底等着淹):和潜水一样,收工时还泡着就回出发点
			if (WetCell(x, y) && !p.wet) { _home = (Col(p), FeetRow(p)); _wentWet = true; }
			DiagLog.Write($"[harvest] 挖一格 ({x},{y}) type={_veinType}{(noGather ? " 不捡" : "")}");
			return true;
		}

		// x、y 给了就从那一格找起,没给就找身边最近的矿
		public static bool StartVein(int? x, int? y, int radius, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : Tool(p, Kind.Vein) == null ? "no_pickaxe" : "";
			if (why.Length > 0) return false;

			(int x, int y)? seed = x.HasValue && y.HasValue ? NearestOre(x.Value, y.Value, 2) : NearestOre(Col(p), FeetRow(p), radius);
			if (seed == null) { why = "no_ore_nearby"; return false; }

			// 镐挖不动的不进来,进来了也是一格一格白挥
			var tiles = Flood(seed.Value).Where(t => DigTable.CostFrames(t.x, t.y) < DigTable.Unmineable).ToList();
			if (tiles.Count == 0) { why = UnbreakableWall.At(seed.Value.x, seed.Value.y) ? "unbreakable_wall: " + UnbreakableWall.Why(seed.Value.x, seed.Value.y) : "pickaxe_too_weak: " + PickNeed.Explain(p, seed.Value.x, seed.Value.y); return false; }

			Begin(Kind.Vein, "vein");
			_vein = tiles;
			_veinType = Main.tile[seed.Value.x, seed.Value.y].TileType;
			_area = new Rectangle(_vein.Min(t => t.x) - 4, _vein.Min(t => t.y) - 4,
				_vein.Max(t => t.x) - _vein.Min(t => t.x) + 9, _vein.Max(t => t.y) - _vein.Min(t => t.y) + 9);
			DiagLog.Write($"[harvest] 挖矿 从({seed.Value.x},{seed.Value.y}) 这一坨 {_vein.Count} 格");
			return true;
		}

		// 下水拿东西:挖掉这一格、捡掉落,再回到出发的地方。矿连着的一坨一起挖。
		// 寻路都不下水,这是唯一主动下水的指令。气不够时氧气保护会打断,再发一次就行,挖了一半的伤害原版还留着一会儿
		// 东西进了包才算完成。那格已经没了、掉落还在水里时再发同一个坐标,只捡不挖
		// 东西已经散在 (x,y) 附近时只捡不挖,捡完回到出发的地方
		public static bool StartPickup(int x, int y, out string why)
		{
			var p = Main.LocalPlayer;
			var home = p == null ? (0, 0) : (Col(p), FeetRow(p));
			if (!StartDrops(x, y, out why)) return false;
			_dive = true;
			_home = home;
			return true;
		}

		// 目标挨着水(上下左右、头顶两格有水,不算岩浆):走过去就得下水,用 StartDive
		public static bool InWater(int x, int y)
		{
			foreach (var (dx, dy) in new[] { (0, -1), (0, -2), (-1, 0), (1, 0), (0, 1) })
			{
				int ax = x + dx, ay = y + dy;
				if (!Predicates.InBounds(ax, ay)) continue;
				var t = Main.tile[ax, ay];
				if (t.LiquidAmount > 0 && t.LiquidType != LiquidID.Lava) return true;
			}
			return false;
		}

		static bool WetCell(int x, int y)
		{
			if (InWater(x, y)) return true;
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return t.LiquidAmount > 0 && t.LiquidType != LiquidID.Lava;
		}

		public static bool StartDive(int x, int y, out string why)
		{
			var p = Main.LocalPlayer;
			var home = p == null ? (0, 0) : (Col(p), FeetRow(p));
			if (p != null && TooDeepToDive(p, x, y, out why)) { Outcome = "failed"; Reason = why; return false; }
			bool started = IsOreAt(x, y) ? StartVein(x, y, 2, out why)
				: Predicates.InBounds(x, y) && !Main.tile[x, y].HasTile ? StartDrops(x, y, out why)
				: StartTile(x, y, out why);
			if (!started) return false;
			_dive = true;
			_home = home;
			DiagLog.Write($"[harvest] 潜水 目标({x},{y}) 回到({home.Item1},{home.Item2})");
			return true;
		}

		// 【没呼吸装备下不了深水】(肥鱼 11-13:湖底生命水晶 (3442,675) 试了 4 次,每次下去 2 秒就被氧气保护拉回)。
		// 氧气保护(Bot/Oxygen.TriggerAt)在头顶水行数 × 9 + 70 > 剩余呼吸时就开始上浮,头顶十几行水一下水就触发。
		// 下水前按目标头顶有几行水先算一遍,不够就直接说要什么装备,别白跑
		const int DiveBreathPerRow = 9, DiveBreathMargin = 70;
		static bool TooDeepToDive(Player p, int x, int y, out string why)
		{
			why = "";
			// 11-15 起氧气保护只在气低于 10% 接手,有史莱姆鞍就骑上浮出水,不用预先拒绝
			if (p.gills || p.merman || p.accFlipper || global::AiTerra.Nav.Game.NavSnapshot.WaterMode || global::AiTerra.Nav.Game.NavSnapshot.HasSlimeSaddle(p)) return false;
			int rows = 0;
			for (int yy = y - 1; yy > 1 && Predicates.InBounds(x, yy); yy--)
			{
				var t = Main.tile[x, yy];
				if (t.LiquidAmount == 0 || (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])) break;
				rows++;
			}
			int need = rows * DiveBreathPerRow + DiveBreathMargin;
			if (need < p.breathMax) return false;
			bool gillsPotion = false;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == ItemID.GillsPotion) { gillsPotion = true; break; }
			why = $"too_deep: ({x},{y}) 头顶有 {rows} 行水,不带呼吸装备一下水氧气保护就会拉人上浮(要 {need} 口气,只有 {p.breathMax})。"
				+ (gillsPotion ? "身上有鱼鳃药水,先喝了再潜" : "先喝鱼鳃药水(/recipe 鱼鳃药水 查配方),或戴潜水头盔/脚蹼,不然这颗放弃");
			return true;
		}

		static bool StartDrops(int x, int y, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;

			Begin(Kind.Vein, "pickup");
			_dropsOnly = true;
			_area = new Rectangle(x - DropRadius, y - DropRadius, DropRadius * 2 + 1, DropRadius * 2 + 1);
			if (NearestDrop(p) >= 0) return true;
			why = _why.Length > 0 ? _why : "no_tile";
			_ph = Ph.Done;
			Outcome = "failed";
			Reason = why;
			return false;
		}

		// 砸暗影珠、猩红之心。流程和挖生命水晶一样,走到够得着,换锤子砸,掉落捡回来。
		// 珠子在黑檀石里、镐挖不进去时用 OrbBomb 拿炸弹开
		public static bool StartOrb(int? x, int? y, int radius, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : HammerSlot(p) < 0 ? "no_hammer" : "";
			if (why.Length > 0) return false;

			var seed = x.HasValue && y.HasValue ? NearestOrb(x.Value, y.Value, 2) : NearestOrb(Col(p), FeetRow(p), radius);
			if (seed == null) { why = "no_orb_nearby"; return false; }

			Begin(Kind.Vein, "orb");
			_useHammer = true;
			_vein = Flood(seed.Value);
			_veinType = TileID.ShadowOrbs;
			_noBan = true;   // 11-22:点名砸这颗,不看上一单的规划失败拉黑(OrbBomb 炸开墙后马上再来砸,刚失败过的格还在黑名单里)
			// 11-22:炸开墙后上面的水常灌进心那个洞,寻路停在岸上报"目标在水里"。砸心可以下水(憋气由寻路照管)
			_wetOk = true;
			_area = new Rectangle(_vein.Min(t => t.x) - 4, _vein.Min(t => t.y) - 4,
				_vein.Max(t => t.x) - _vein.Min(t => t.x) + 9, _vein.Max(t => t.y) - _vein.Min(t => t.y) + 9);
			DiagLog.Write($"[harvest] 砸珠子 ({seed.Value.x},{seed.Value.y})");
			return true;
		}

		// 9.1(11-05 直播):砸祭坛(恶魔祭坛/猩红祭坛,同一个 TileID)。和砸珠子一样走到够得着、换锤子砸,砸完看那 6 格没了才算。
		// 原版规矩:锤力 80 以上(神锤)才砸得动;困难模式之前砸会扣血还砸不掉,所以不进来。
		// 9.4:祭坛泡在水里就下水砸,砸完回到出发的地方(和 /dive 同一套,憋气由寻路照管)
		public static bool StartAltar(int? x, int? y, int radius, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			int hs = HammerSlot(p);
			if (hs < 0) { why = "no_hammer"; return false; }
			if (p.inventory[hs].hammer < 80) { why = $"hammer_too_weak: 最好的锤子 {p.inventory[hs].Name} 锤力 {p.inventory[hs].hammer},祭坛要 80(神锤)"; return false; }
			if (!Main.hardMode) { why = "not_hardmode: 困难模式之前砸祭坛只会扣血,砸不掉"; return false; }

			var seed = x.HasValue && y.HasValue ? NearestAltar(x.Value, y.Value, 3) : NearestAltar(Col(p), FeetRow(p), radius);
			if (seed == null)
			{
				why = (x.HasValue && y.HasValue ? $"no_altar_nearby: ({x},{y}) 附近 3 格没有祭坛了(已经砸掉了?)" : $"no_altar_nearby: {radius} 格内没有祭坛") + "。" + NextAltarsText(p);
				// 11-25 克 12:连发 /smash_altar 时这里直接返回,/harvest_status 还挂着上一个的 done,同一个目标看着连报三次 done。没在跑就把状态改成这次的结果
				if (!IsRunning) { Outcome = "failed"; Reason = why; _label = "祭坛"; }
				return false;
			}

			var home = (Col(p), FeetRow(p));
			Begin(Kind.Vein, "altar");
			_useHammer = true;
			_vein = Flood(seed.Value);
			_veinType = TileID.DemonAltar;
			_area = new Rectangle(_vein.Min(t => t.x) - 4, _vein.Min(t => t.y) - 4,
				_vein.Max(t => t.x) - _vein.Min(t => t.x) + 9, _vein.Max(t => t.y) - _vein.Min(t => t.y) + 9);
			if (_vein.Any(t => InWater(t.x, t.y)))
			{
				_dive = true;
				_home = home;
			}
			DiagLog.Write($"[harvest] 砸祭坛 ({seed.Value.x},{seed.Value.y}) {_vein.Count}格 锤={p.inventory[hs].Name}{(_dive ? " 在水里,下水砸" : "")}");
			return true;
		}

		// 11-08 主播要:按物品挖。cells 由 MineTable 找好(会掉这个东西、挖得动的格),match 认"这一格还在不在"。
		// 挖法同挖矿:够得着的站着挖,够不着走过去,掉落捡回来。count>0 挖够这么多处就停(多格的东西一处算一个)
		// rescan 不给(只挖一格的 radius:0):还是老办法,cells 就是要挖的全部。
		// rescan 给了 = 【走得到的最近矿脉循环】(11-19 联机第五天 克 bug 7 + 鱼 bug 4):cells 是范围里所有候选格(候选池),
		// 每次挑一条"走得到 + 近"的矿脉(连在一起的同种格)整条挖完、捡完再挑下一条;30 秒没进展整条拉黑;
		// 池子挖完了、count 还没够,就按 MineTable.NextRadius 放宽到 maxR 重新扫。toVoid:背包快满存虚空袋;smelt:挖完熔锭
		public static bool StartKinds(List<(int x, int y)> cells, System.Func<Tile, bool> match, int count, string label, bool hammer,
			HashSet<int> wantItems, out string why, System.Func<int, List<(int x, int y)>> rescan = null, int scanR = 0, int maxR = 0,
			bool toVoid = false, bool smelt = false, MineDanger.Ctx danger = null,
			List<(int item, int count)> goals = null, System.Func<Tile, int> itemOf = null)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (hammer ? HammerSlot(p) < 0 : ClearWay.PickSlot(p) < 0) { why = hammer ? "no_hammer" : "no_pickaxe"; return false; }
			if (cells.Count == 0) { why = "no_target"; return false; }

			Begin(Kind.Vein, "item");
			// 【几种一起挖,各自攒够停】(11-26 主播:"叶绿+生命果""精金+钛金",前期生命水晶+某种矿)。
			// goals 给了:每样一个数(0 = 不限,顺手挖),都够了收工;够了的那种不再挑新格
			if (goals != null && goals.Count > 0)
			{
				_goals = goals.Select(g => new Goal { Item = g.item, Count = g.count, Have0 = HaveOf(p, g.item), Con0 = ConsumedOf(p, g.item) }).ToList();
				_itemOf = itemOf;
			}
			_useHammer = hammer;
			_match = match;
			_want = count;
			_label = label;
			_wantItems = wantItems;
			_wantHave0 = WantHave(p);
			_consumed0 = ConsumedNow(p);
			_home = (Col(p), FeetRow(p));
			_veinType = -1;
			if (rescan == null)
			{
				_vein = cells.Take(MaxVeinTiles).ToList();
				_area = new Rectangle(_vein.Min(t => t.x) - 4, _vein.Min(t => t.y) - 4,
					_vein.Max(t => t.x) - _vein.Min(t => t.x) + 9, _vein.Max(t => t.y) - _vein.Min(t => t.y) + 9);
				DiagLog.Write($"[harvest] 按物品挖 {label} {_vein.Count} 处{(count > 0 ? $" 要 {count} 处" : "")}{(hammer ? " 用锤子" : "")}");
				return true;
			}
			// 候选池模式:_vein 先空着,NextOre 第一次就挑最近的一条
			SetPool(cells);
			_rescan = rescan;
			_danger = danger;
			_scanR = _startR = scanR;
			_maxR = System.Math.Max(scanR, maxR);
			_toVoid = toVoid && VoidBag.Has(p);
			_progressMark = ProgressMark(p);
			if (smelt) SetupSmelt();
			DiagLog.Write($"[harvest] 按物品挖 {label} 半径 {scanR} 格内 {cells.Count} 处{(count > 0 ? $" 要 {count} 处" : " 全挖")}"
				+ $"{(_maxR > scanR ? $",不够就放宽到 {_maxR} 格" : "")}{(hammer ? " 用锤子" : "")}{(_toVoid ? ",背包快满存虚空袋" : "")}"
				+ $"{(smelt ? (_smeltBar > 0 ? $",挖完熔成{Lang.GetItemNameValue(_smeltBar)}" : $",熔锭:{_smeltNote}") : "")}");
			return true;
		}

		// 挖下来的东西已经散在地上(背包满了没捡上),腾出格子后再发 /mine_item 走这里:过去只捡不挖
		public static bool StartLoose(int x, int y, out string why) => StartDrops(x, y, out why);

		static System.Func<Tile, bool> _match;
		static int _want;

		// ---------- 几种一起挖(/mine_item {"targets":[...]},11-26) ----------
		sealed class Goal { public int Item, Count, Have0, Con0; }
		static List<Goal> _goals;                 // null = 老的单一目标
		static System.Func<Tile, int> _itemOf;    // 这一格挖了掉哪样(按 MineTable 的来源表认,129 号照样按 frameX 分)
		// 矿脉之间问一下要不要让出去(MineMulti:顺路开箱子)。true = 这一单在这里收工,reason 以 "yield" 开头
		public static System.Func<Player, bool> YieldBetweenVeins;
		public static bool LastYielded;

		static int HaveOf(Player p, int item)
		{
			if (p == null) return 0;
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false } it && it.type == item) n += it.stack;
			if (p.bank4?.item != null)
				foreach (var it in p.bank4.item)
					if (it != null && !it.IsAir && it.type == item) n += it.stack;
			return n;
		}
		static int ConsumedOf(Player p, int item) => p == null ? 0
			: item == ItemID.LifeFruit ? p.ConsumedLifeFruit : item == ItemID.LifeCrystal ? p.ConsumedLifeCrystals : item == ItemID.ManaCrystal ? p.ConsumedManaCrystals : 0;
		static int GotOf(Player p, Goal g) => System.Math.Max(0, HaveOf(p, g.Item) - g.Have0) + System.Math.Max(0, ConsumedOf(p, g.Item) - g.Con0);
		public static int GotItem(Player p, int item) => _goals?.FirstOrDefault(g => g.Item == item) is { } g ? GotOf(p, g) : 0;
		static bool GoalMet(Player p, Goal g) => g.Count > 0 && GotOf(p, g) >= g.Count;
		// 都挖够了:单一目标照旧看 _want;多目标 = 给了数的每样都够了(都没给数 = 不限,挖完范围为止)
		static bool GoalsDone(Player p)
		{
			if (_goals == null) return _want > 0 && Got(p) >= _want;
			bool any = false;
			foreach (var g in _goals) { if (g.Count <= 0) continue; any = true; if (!GoalMet(p, g)) return false; }
			return any;
		}
		// 还要不要放宽半径接着找:给了数的还有没够的
		static bool WantsMore(Player p) => _goals == null ? _want > 0 : _goals.Any(g => g.Count > 0 && !GoalMet(p, g));
		// 这一格掉的那样已经够了:不再挑它
		static bool CellDone(Player p, (int x, int y) c)
		{
			if (_goals == null || _itemOf == null || !Predicates.InBounds(c.x, c.y)) return false;
			int it = _itemOf(Main.tile[c.x, c.y]);
			var g = _goals.FirstOrDefault(q => q.Item == it);
			return g != null && GoalMet(p, g);
		}
		static string GoalsJson(Player p) => _goals == null ? "null" : "[" + string.Join(",", _goals.Select(g =>
			"{\"item\":" + g.Item + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(g.Item)) + "\",\"want\":" + g.Count + ",\"got\":" + GotOf(p, g) + ",\"done\":" + (GoalMet(p, g) ? "true" : "false") + "}")) + "]";
		static string GoalsText(Player p) => _goals == null ? "" : string.Join("、", _goals.Select(g => $"{Lang.GetItemNameValue(g.Item)} {GotOf(p, g)}{(g.Count > 0 ? "/" + g.Count : "")}"));
		static string _label;
		static HashSet<int> _wantItems;           // 按物品挖时要的那几样;null = 不分
		// /loot 的 skip/only/留格规则给 /mine_item 要的东西放行用(LootPickup.HarvestWants;以前是按字段名反射读)
		public static bool WantsItem(int type) => IsRunning && _wantItems != null && _wantItems.Contains(type);
		static (int x, int y) _retried = (-1, -1);  // 零伤害原地再挥过一次的格
		// 背包只剩这么几格时,按物品挖只捡要的东西(能叠进已有那堆的照捡)。
		// 11-08 实测腾出两格,顺手捡的金色平台、金钢琴先占满,挖下来的阿比盖尔的花反而"背包放不下"留在地上
		const int ReserveSlots = 1;

		static bool StacksIntoBag(Player p, Item it)
		{
			if (it.IsACoin) return true;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var b = p.inventory[i];
				if (b != null && !b.IsAir && b.type == it.type && b.stack < b.maxStack) return true;
			}
			return false;
		}

		// 挖下来留在地上的要的东西:"生命果x1@(5407,1034)"
		static string DropsLeftText()
		{
			var parts = new List<string>();
			foreach (int i in _skippedDrops)
			{
				var it = Main.item[i];
				if (!it.active || it.IsAir || _wantItems != null && !_wantItems.Contains(it.type)) continue;
				parts.Add($"{it.Name}x{it.stack}@({(int)(it.Center.X / 16f)},{(int)(it.Center.Y / 16f)})");
			}
			return string.Join("、", parts.Take(6));
		}

		// 要的东西背包放不下、留在地上:报失败,说清在哪。不然报 done,调用方以为拿到了
		static void FinishItems(string doneReason)
		{
			if (_wantItems != null)
				foreach (int i in _skippedDrops)
				{
					var it = Main.item[i];
					if (!it.active || !_wantItems.Contains(it.type)) continue;
					int ix = (int)(it.Center.X / 16f), iy = (int)(it.Center.Y / 16f);
					// 背包真放不下才报满。11-08 实测掉进水里没吸过来也被报成"背包放不下",其实腾出的格子还空着
					bool full = ThrowItems.FreeSlots() == 0 && !StacksIntoBag(Main.LocalPlayer, it);
					var fp = Main.LocalPlayer;
					string bagNote = !VoidBag.Has(fp) ? "(身上没有虚空袋)" : VoidBag.FreeSlots(fp) == 0 ? "(虚空袋也满了)" : _toVoid ? "" : "(这次没开 to_void)";
					FinishVein("failed", full
						? $"inventory_full: 背包放不下{it.Name}{bagNote},挖下来的在 ({ix},{iy}) 地上。腾出格子后再发一次同样的 /mine_item 会过去捡"
						: $"pickup_failed: 挖下来了,{it.Name} 在 ({ix},{iy}) 没捡到({_why})。再发一次同样的 /mine_item 会再去捡");
					return;
				}
			// 11-24 克文第 14 条:(1213,1215) 的生命水晶报"挖够 1 个"、(3466,1606) 的火焰花报 got 1,/have 却是 0、地上也没有。
			// 计数是"格子没了",东西没进包(被队友捡了、掉进岩浆烧了、或者根本没掉)。按包里实际多了几个说
			if (_wantItems != null && Main.LocalPlayer is { } gp && _finished > 0 && !_smeltTried)
			{
				int gain = System.Math.Max(0, WantHave(gp) - _wantHave0) + Consumed(gp);   // 自动吃掉的生命果也算进包(11-26)
				if (gain == 0)
				{
					FinishVein("failed", $"mined_not_received: 挖掉了 {_finished} 处,包里(含虚空袋)一个都没多,附近地上也没找到。"
						+ "可能被队友捡走了、掉进岩浆/烧掉了,或者这格没掉东西;/have 看一眼,需要就再发一次 /mine_item");
					return;
				}
				if (gain < _finished) doneReason = JoinNote(doneReason, $"挖掉 {_finished} 处,包里实际多了 {gain} 个(其余没捡到:队友捡了/掉进岩浆?)");
			}
			// 挖完熔锭(11-19 克想要第 5 条):在熔炉旁就地熔,不在就走去 250 格内最近的熔炉,熔完再报
			if (_smeltBar > 0 && !_smeltTried && StartSmelt(doneReason)) return;
			FinishVein("done", JoinNote(doneReason, _smeltNote));
		}

		static string JoinNote(string a, string b) => string.IsNullOrEmpty(b) ? a : string.IsNullOrEmpty(a) ? b : a + ";" + b;

		// 离人最近的几处祭坛(同一个祭坛 3×2 格只算一处),只看客户端已经加载的格
		public static string NextAltarsText(Player p, int radius = 700, int n = 3)
		{
			int cx = Col(p), cy = FeetRow(p);
			var found = new List<(int x, int y, int d)>();
			for (int x = System.Math.Max(1, cx - radius); x <= System.Math.Min(Main.maxTilesX - 2, cx + radius); x++)
				for (int y = System.Math.Max(1, cy - radius); y <= System.Math.Min(Main.maxTilesY - 2, cy + radius); y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || t.TileType != TileID.DemonAltar) continue;
					if (found.Any(f => System.Math.Abs(f.x - x) <= 3 && System.Math.Abs(f.y - y) <= 2)) continue;
					found.Add((x, y, System.Math.Max(System.Math.Abs(x - cx), System.Math.Abs(y - cy))));
				}
			if (found.Count == 0) return $"{radius} 格内(已加载的地图)也没看到别的祭坛,用 /poi_find 祭坛 找远的";
			return "附近还有的祭坛:" + string.Join("、", found.OrderBy(f => f.d).Take(n).Select(f => $"({f.x},{f.y}) {f.d}格")) + $"(共 {found.Count} 处,/smash_altar 带 x,y 去砸)";
		}

		public static (int x, int y)? NearestAltar(int cx, int cy, int radius)
		{
			(int x, int y)? best = null;
			int bestDist = int.MaxValue;
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = cy - radius; y <= cy + radius; y++)
				{
					if (!Predicates.InBounds(x, y) || !Main.tile[x, y].HasTile || Main.tile[x, y].TileType != TileID.DemonAltar) continue;
					int d = (x - cx) * (x - cx) + (y - cy) * (y - cy);
					if (d < bestDist) { bestDist = d; best = (x, y); }
				}
			return best;
		}

		public static (int x, int y)? NearestOrb(int cx, int cy, int radius)
		{
			(int x, int y)? best = null;
			int bestDist = int.MaxValue;
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = cy - radius; y <= cy + radius; y++)
				{
					if (!Predicates.InBounds(x, y) || !Main.tile[x, y].HasTile || Main.tile[x, y].TileType != TileID.ShadowOrbs) continue;
					int d = (x - cx) * (x - cx) + (y - cy) * (y - cy);
					if (d < bestDist) { bestDist = d; best = (x, y); }
				}
			return best;
		}

		// 清掉附近的墓碑。死多了墓碑成片就是墓地环境,白天也刷僵尸。挖法和生命水晶一样,只是一次找全。
		// _area 留空:掉落的墓碑不捡,捡了背包很快被占满
		public static bool StartGraves(int radius, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : Tool(p, Kind.Vein) == null ? "no_pickaxe" : "";
			if (why.Length > 0) return false;

			var graves = new List<(int x, int y)>();
			int cx = Col(p), feet = FeetRow(p);
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = feet - radius; y <= feet + radius; y++)
					if (IsGrave(x, y) && DigTable.CostFrames(x, y) < DigTable.Unmineable) graves.Add((x, y));
			if (graves.Count == 0) { why = "no_graves_nearby"; return false; }

			Begin(Kind.Vein, "graves");
			_vein = graves;
			_veinType = TileID.Tombstones;
			DiagLog.Write($"[harvest] 清墓碑 {graves.Count / 4} 个 半径 {radius}");
			return true;
		}

		static bool IsGrave(int x, int y) =>
			Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == TileID.Tombstones;

		// 清掉附近的陷阱:刺、神庙木刺、压力板(含神庙压力板),挖法同墓碑:一次找全,从近到远挨个挖,掉落不捡。
		// 11-05 主播定:刺一律挖掉,陷阱压力板一起清。踩中陷阱时自动触发(见 Tick),也能 /clear_traps 手动发。
		// 挖不动的(神庙砖上的、镐不够硬)DigTable 判成 Unmineable,直接跳过
		// reachOnly:只挖站着够得着的(自动触发用);手动 /clear_traps 不限,会走过去挖
		// rows:只清脚上下这么多行里的(-1 不限)。11-09 直播神庙:默认半径 30 把刚走过的上一层通道也圈进来,人飞回去清
		public static bool StartTraps(int radius, out string why, bool reachOnly = false, int rows = -1)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : Tool(p, Kind.Vein) == null ? "no_pickaxe" : "";
			if (why.Length > 0) return false;

			var traps = new List<(int x, int y)>();
			int cx = Col(p), feet = FeetRow(p);
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = feet - (rows >= 0 ? System.Math.Min(rows, radius) : radius); y <= feet + (rows >= 0 ? System.Math.Min(rows, radius) : radius); y++)
					if (IsTrap(x, y) && DigTable.CostFrames(x, y) < DigTable.Unmineable) traps.Add((x, y));
			if (traps.Count == 0) { why = "no_traps_nearby"; return false; }

			Begin(Kind.Vein, "traps");
			_vein = traps;
			_veinType = TileID.Spikes;   // Present 按"是不是陷阱"认,见 TrapTile
			_reachOnly = reachOnly;
			DiagLog.Write($"[harvest] 清陷阱 {traps.Count} 格 半径 {radius}{(reachOnly ? " 只挖够得着的" : "")}");
			return true;
		}

		// 神庙模式(TempleMode,11-20)用:给定一批陷阱格,走过去挖(够不着时寻路可以搭柱子上去),掉落不捡
		// clusterSince(11-21):从这一刻起算"同一片连着规划失败"(神庙模式给开工时刻,一批一批地算);0 = 只算这一单
		public static bool StartTrapList(List<(int x, int y)> cells, string label, out string why, uint clusterSince = 0)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : Tool(p, Kind.Vein) == null ? "no_pickaxe" : "";
			if (why.Length > 0) return false;
			var traps = cells.Where(t => IsTrap(t.x, t.y)).ToList();
			if (traps.Count == 0) { why = "no_traps"; return false; }
			// 11-21(B1):跨单拉黑的、或这一趟同一片(12 格内)已经 2 格规划失败的,不再走过去(每格白等 12~30 秒);站着够得着的照挖
			var tool0 = Tool(p, Kind.Vein);
			var dead = traps.Where(t => (NavBanned(t.x, t.y) || clusterSince > 0 && NavFailsNear(t.x, t.y, clusterSince) >= ClusterFails)
				&& !Reach.CanMineWith(p, t.x, t.y, tool0)).ToList();
			if (dead.Count > 0)
			{
				DiagLog.Write($"[harvest] {label}:{dead.Count} 格在走不过去的那片(规划超时/没路),不走过去:{string.Join(" ", dead.Take(6).Select(t => $"({t.x},{t.y})"))}");
				traps = traps.Except(dead).ToList();
				if (traps.Count == 0) { why = "nav_cluster: 这批都在走不过去的那片(规划超时/没路)"; return false; }
			}
			Begin(Kind.Vein, "temple_traps");
			if (clusterSince > 0) _clusterSince = clusterSince;
			_vein = traps;
			_veinType = TileID.Spikes;
			_noGather = true;
			_walkLimit = 1;
			DiagLog.Write($"[harvest] {label}:清陷阱 {traps.Count} 格");
			return true;
		}

		public static bool IsTrapTile(int type) => TrapTile(type);
		public static bool IsTrapAt(int x, int y) => IsTrap(x, y);

		// 刺、木刺(神庙)、压力板(含神庙压力板、计重压力板)
		static bool TrapTile(int type) => Nav.Game.NavSnapshot.IsSpike(type)
			|| type is TileID.PressurePlates or TileID.WeightedPressurePlate || TileID.Sets.PressurePlate[type] != -1;

		static bool IsTrap(int x, int y) =>
			Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && !Main.tile[x, y].IsActuated && TrapTile(Main.tile[x, y].TileType);

		// 碰撞箱外扩一像素里有陷阱:原版贴着刺的侧面也扎,压力板踩上去就触发
		static bool TouchingTrap(Player p)
		{
			int x0 = (int)((p.position.X - 1f) / 16f), x1 = (int)((p.position.X + p.width + 1f) / 16f);
			int y0 = (int)((p.position.Y - 1f) / 16f), y1 = (int)((p.position.Y + p.height + 1f) / 16f);
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
					if (IsTrap(x, y)) return true;
			return false;
		}

		// 中了陷阱后把身边这一片清掉。导航中不管:导航自己会把挡路的刺排成挖的边,起步站在刺或压力板上时 NavRunner 先挖脚下的
		const int AutoTrapRadius = 8;
		const int AutoTrapCooldownTicks = 60;   // 清完一轮(或清不了)后隔一秒再看,别每帧重扫
		// 被外部叫停后隔久一点再自动触发:叫停那一刻人多半还站在刺上,一秒后又自己开工(1105 实测叫停后人被传走,
		// 新开的那一单还往回走去挖)
		const int StoppedTrapCooldownTicks = 600;
		static int _trapCooldown;
		static bool _reachOnly;

		public static void OnRespawn() { _graveWait = AutoGraveDelayTicks; _gravePending = 0; }

		// /clear_graves {"auto":..}:改开关并写回 AiTerra_Config.json(ConfigManager.Save 是 internal,同 HideCursor 的做法)。
		// 存不了也照样在这次游戏里生效
		public static bool SetAutoGraves(bool on)
		{
			AutoGraves = on;
			if (!on) { _graveWait = 0; _gravePending = 0; }
			// 关的时候正在自动清就停下(手动 /clear_graves 开的不管)
			if (!on && _autoGrave && IsRunning && _veinType == TileID.Tombstones) { AutoGraveLast = "开关关了,停下"; Finish("stopped", "auto_graves:off"); }
			DiagLog.Write($"[harvest] 复活自动清墓碑 {(on ? "开" : "关")}");
			var config = Config.I;
			if (config == null) return false;
			config.AutoClearGraves = on;
			try
			{
				var m = typeof(Terraria.ModLoader.Config.ConfigManager).GetMethod("Save",
					System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
					null, new[] { typeof(Terraria.ModLoader.Config.ModConfig) }, null);
				if (m == null) { DiagLog.Write("[harvest] 找不到 ConfigManager.Save,自动清墓碑开关只在本次游戏内有效"); return false; }
				m.Invoke(null, new object[] { config });
				return true;
			}
			catch (System.Exception e)
			{
				DiagLog.Write("[harvest] 存配置失败: " + (e.InnerException ?? e).Message);
				return false;
			}
		}

		// 复活后到点了、有别的活在跑:挂起等它结束(11-30 bug 26)。_graveAt = 到点时人在哪,走开 AutoGraveRadius 以上就不清了
		static int _gravePending, _graveYield;
		static (int x, int y) _graveAt;
		const int GravePendingTicks = 3 * 60 * 60;

		// 别人的活(不算自动清墓碑自己的寻路/挥镐):正在自动清时它们开工了就让路
		static string OtherJobThanGraves()
		{
			if (Manual.On) return "手动操作";
			if (MineMulti.Active) return "mine_multi";
			if (RescueNpc.IsRunning) return "救 NPC";
			if (JobOwner() is { } j) return j;
			// 自动清墓碑自己走路用 RecedingNav;RecedingNav 没在走、NavRunner 却在跑 = agent 发的寻路
			if (Nav.Game.NavRunner.IsActive && !RecedingNav.Active) return "寻路";
			if (MineCoordinator.IsActive) return "挖格(/mine)";
			if (Stash.IsRunning) return "存取箱";
			if (ItemUseCoordinator.IsActive && ItemUseCoordinator.FromAgent) return "用物品";
			if (PlaceCoordinator.IsActive || PlaceAction.IsRunning || BridgeBuilder.IsRunning || PillarUp.IsRunning || HouseBuilder.IsRunning) return "放置/建造";
			if (Fishing.IsRunning || AnglerRun.IsRunning || AnglerAuto.IsRunning) return "钓鱼";
			return null;
		}

		// 到点时能不能开清:Harvest 自己有单子、在寻路、任何别的动作在跑(StateSnapshotPlayer.AnyWork)都不开。能开给 null
		static string GraveBlockedBy()
		{
			if (IsRunning) return Purpose() is { Length: > 0 } pu ? pu : "采集";
			if (RecedingNav.Active || Nav.Game.NavRunner.Busy) return "寻路";
			if (OtherJobThanGraves() is { } o) return o;
			if (StateSnapshotPlayer.AnyWork()) return "别的动作";
			return null;
		}

		// 复活 2 秒后:开关开着、白天、墓碑附近没怪,才清身边 60 格的墓碑
		static void AutoClearGraves()
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) return;
			if (!AutoGraves) { AutoGraveLast = "开关关着,没清"; return; }
			var graves = new List<(int x, int y)>();
			int cx = Col(p), feet = FeetRow(p);
			for (int x = cx - AutoGraveRadius; x <= cx + AutoGraveRadius; x++)
				for (int y = feet - AutoGraveRadius; y <= feet + AutoGraveRadius; y++)
					if (IsGrave(x, y)) graves.Add((x, y));
			if (graves.Count == 0) { AutoGraveLast = "身边没有墓碑"; return; }
			if (AutoGraveBlocked(graves) is { } why)
			{
				AutoGraveLast = "没清:" + why;
				DiagLog.Write($"[harvest] 复活后不自动清墓碑:{why}(身边 {graves.Count / 4} 个)");
				return;
			}
			if (StartGraves(AutoGraveRadius, out string sw)) { _autoGrave = true; AutoGraveLast = $"开始清 {graves.Count / 4} 个"; }
			else AutoGraveLast = "没清:" + sw;
		}

		// 不该自动清的原因,能清给 null。夜里墓地刷僵尸;墓碑或人周围 25 格内有敌怪(怪不一定在墓碑旁,人走过去就撞上)
		static string AutoGraveBlocked(List<(int x, int y)> graves)
		{
			if (!Main.dayTime) return "夜里";
			var p = Main.LocalPlayer;
			float r = AutoGraveEnemyTiles * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || n.townNPC || n.lifeMax <= 5 || n.damage <= 0) continue;
				if (p != null && Vector2.Distance(n.Center, p.Center) < r) return $"人旁边有 {n.FullName}";
				foreach (var g in graves)
					if (Vector2.Distance(n.Center, new Vector2(g.x * 16 + 8, g.y * 16 + 8)) < r) return $"墓碑({g.x},{g.y})旁边有 {n.FullName}";
			}
			return null;
		}

		// /harvest_status 的 purpose:这一单是干什么的(11-23 克的后台脚本只看 kind=vein 停单,把砍仙人掌、盖床房清场也误停了)。
		// 墓碑/陷阱按挖的东西认,别的先看是哪个编排在用 Harvest,都不是就按开工的入口
		static string _purpose = "";

		static string JobOwner() =>
			CactusJob.IsRunning ? "cactus"
			: PumpkinFarm.IsRunning ? "pumpkin"
			: SpawnHouse.IsRunning ? "spawn_house"
			: TemplateBuild.IsRunning ? "template_build"
			: TempleMode.IsRunning ? "temple"
			: GemFarm.IsRunning ? "gem_farm"
			: Meteor.IsRunning ? "meteor"
			: OrbBomb.IsRunning ? "orb_bomb"
			: TreasureGrab.IsRunning ? "treasure"
			: PlanteraLure.IsRunning ? "plantera_lure"
			: LootSweep.IsRunning ? "loot_sweep"
			: null;

		// 开工那一刻是哪个编排叫的就记住(Begin 里记):收工时编排多半也停了,再算就只剩入口名。
		// 11-23 实测:盖床房清场的单子几秒就挖完,轮询时已经收工、床房也盖完了,只按查询时算会报成 tile
		static string _lastPurpose;

		static string Purpose()
		{
			if (_kind == Kind.Vein && _veinType == TileID.Tombstones) return _autoGrave ? "graves_auto" : "graves";
			if (IsRunning && _lastPurpose == null) _lastPurpose = JobOwner();
			return _lastPurpose ?? (_purpose == "temple_traps" ? "temple" : _purpose);
		}

		static void Begin(Kind kind, string purpose)
		{
			Stop();
			Jobs++;
			_kind = kind;
			_purpose = purpose;
			_autoGrave = false;
			_lastPurpose = JobOwner();   // 叫 Harvest 的编排这时已经在跑了(CactusJob/PumpkinFarm/SpawnHouse/TemplateBuild 都是先进自己的阶段再调进来)
			_ph = Ph.Next;
			_finished = _failed = _walks = _hops = _frames = 0;
			_walkLimit = MaxWalksPerTarget;
			_swinging = false;
			_useAxe = false;
			_useHammer = false;
			_dive = false;
			_wetOk = false;
			_noGather = false;
			_dropsOnly = false;
			_reachOnly = false;
			_match = null;
			_want = 0;
			_label = null;
			_wantItems = null;
			_goals = null;
			_itemOf = null;
			LastYielded = false;
			_treeList = null;
			_retried = (-1, -1);
			_wetTry = (-1, -1);
			_wentWet = false;
			_airStops = 0; _airFinished = 0; _airTrips = 0; _airGiveUp = null;
			_why = "";
			_skipped.Clear();
			_skippedDrops.Clear();
			UserSkip.Clear(); UserSkip.AddRange(PendingSkip); PendingSkip.Clear();   // /mine_item 的 skip(11-26)只管这一单
			_settledDrops.Clear();
			_settlingDrop = -1;
			_badDropCells.Clear();
			_fullDrops.Clear();
			// 按物品挖的候选池/矿脉循环/虚空袋/熔锭(11-19)
			_pool = null;
			_poolSet = null;
			_rescan = null;
			_danger = null;
			_scanR = _maxR = _startR = 0;
			_veinNo = _veinsFailed = _veinStartFinished = _tooDeep = _lavaSkipped = 0;
			_startFails = _startFailsRow = _hopWait = 0; _startFailTarget = (-1, -1);
			_veinWhy.Clear();
			_badCells.Clear();
			_stall = _noYield = _progressMark = 0;
			_bestApproach = int.MaxValue;
			_toVoid = false;
			_bagCooldown = _bagged = _bagOps = 0;
			_smeltBar = _smeltOre = _smeltPer = _smeltTile = 0;
			_smeltTried = false;
			_smeltNote = _smeltReason = "";
			_walkMargin = ReachMargin;
			_clusterSince = Main.GameUpdateCount;
			_noBan = false;
			_treeDig = false;
			// 别的采集单开工了:/harvest_status 不再报 /smash_orb 那一单(OrbBomb 自己调进来砸的时候不清)
			// 炸心还在跑时别的地方开的采集(打完 boss 捡掉落下水 11-22 实测)也不清:不然 /harvest_status 报成那一单
			if (!OrbBomb.InnerStart && !OrbBomb.IsRunning) OrbBomb.ViaSmash = false;
			_vein = new List<(int x, int y)>();
			_askedCells = null;
			_area = default;
			_before = Inventory();
			Outcome = "running";
			Reason = "";
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_kind == Kind.Vein && _veinType == TileID.Spikes) _trapCooldown = StoppedTrapCooldownTicks;
			// 按物品挖被氧气保护打断:不收工,等换完气接着挖。11-08 地下神圣挖明胶水晶,往下挖穿水袋,换气一次整单就结束了
			// 11-23 起潜水挖(tb_dive)、挖一格(tb_mine)也一样:大师第一天水下生命水晶 (3373,742) 被叫停 3 次都是直接收工,肥鱼重发、又淹。
			// 换完气回来挖同一个目标(_vein/_target 都还在);中间挖掉过东西就不算"白跑",计数清零。被魔镜传走的不续(Stop 会再来一次,那时已在 Breathe)
			if (why == "oxygen" && _finished > _airFinished) { _airStops = 0; _airFinished = _finished; }
			// 换气途中又被氧气保护接手(11-23 实测:换气站位上被骷髅打回水里,气掉到 10%):它在带人上浮,接着等,别收工。
			// 魔镜回城(emergency)才收工:人已经不在原地
			if (why == "oxygen" && _ph == Ph.Breathe && OxygenRescue.State != "emergency")
			{
				if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
				AxisLock.Release(Owner);
				_swinging = false;
				DiagLog.Write("[harvest] 换气时氧气保护接手了,等它救完再接着挖");
				return;
			}
			if (why == "oxygen" && OxygenRescue.State != "emergency" && (_label != null || _dive || Main.LocalPlayer is { wet: true }) && _ph is not (Ph.Home or Ph.Breathe) && ++_airStops <= MaxAirStops)
			{
				if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
				AxisLock.Release(Owner);
				_swinging = false;
				_ph = Ph.Breathe;
				_frames = 0;
				DiagLog.Write($"[harvest] 换气暂停 第{_airStops}次,换完接着挖");
				return;
			}
			// 东西都进包了,回程被换气打断不算没做成。回程的导航换完气自己接着走
			if (_ph == Ph.Home) Finish(_homeOutcome, _homeReason);
			else Finish(_dive && _finished > 0 && !_vein.Any(Present) && _skippedDrops.Count == 0 && NearestDrop(Main.LocalPlayer) < 0 ? "done" : "stopped", why);
		}

		// 外面(LavaBail)要它马上收工:用调用方给的结果和原因
		public static void StopFor(string outcome, string reason)
		{
			if (!IsRunning) return;
			Finish(outcome, reason);
		}

		static void Finish(string outcome, string reason)
		{
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			if (_ph is Ph.Walk or Ph.GatherWalk or Ph.Home or Ph.Smelt) RecedingNav.Stop();
			// 存虚空袋存到一半被叫停:把袋子关了,VoidBag 自己收尾
			if (_ph == Ph.Bag && VoidBag.IsRunning && Main.LocalPlayer is { } bp) VoidBag.Close(bp);
			AxisLock.Release(Owner);
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			// 收获数停在这一刻。一结束 PlatformStock 就开始拿木材合平台,晚点读就对不上砍到的数了
			_gained = GainedJson();
			// 11-25 鱼 五:砸完一个不说下一个在哪,得自己 /poi_find 再找。砸祭坛收工时带上最近几处
			if (_purpose == "altar" && _veinType == TileID.DemonAltar && Main.LocalPlayer is { active: true } ap) Reason = (Reason + " " + NextAltarsText(ap)).Trim();
			DiagLog.Write($"[harvest] 结束 {outcome} {reason} 完成{_finished} 跳过{_skipped.Count} 留在地上{_skippedDrops.Count}");
			UserSkip.Clear();   // /mine_item 的 skip 只管这一单
		}

		static bool BossAlive()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i] != null && Main.npc[i].active && Main.npc[i].boss) return true;
			return false;
		}

		public static void Tick()
		{
			// 【boss 还在就不自动清墓碑/陷阱】(11-17 骷髅王测试,主播问"Claude 后面的闪避突然失效了"):死了复活、传回场地后
			// 自动清墓碑开工,Harvest.IsRunning 算"寻路占着"(AutomationPriority),走位整段让出来,骷髅王贴脸连撞 4 下 307 血又死了。
			// boss 在场:复活后的清墓碑推迟到 boss 没了;正在清墓碑时 boss 出来了就停掉
			bool boss = BossAlive();
			if (boss && _graveWait > 0) _graveWait = AutoGraveDelayTicks;
			if (boss && IsRunning && _veinType == TileID.Tombstones) { Finish("stopped", "boss_fight"); return; }
			// 自动开的清墓碑:天黑了、墓碑附近来了怪就停(11-23:墓地里的僵尸把人拖下坑)。手动 /clear_graves 不管
			if (_autoGrave && IsRunning && _veinType == TileID.Tombstones && Main.GameUpdateCount % 30 == 0
				&& AutoGraveBlocked(_vein.Where(Present).ToList()) is { } stopWhy)
			{
				AutoGraveLast = "清到一半停了:" + stopWhy;
				Finish("stopped", "auto_graves:" + stopWhy);
				return;
			}
			// 【别的任务在跑就不清,等它结束】(11-30 传奇档第一天克 bug 26:自动清墓碑打断挖矿)。
			// 以前到点只看 Harvest 自己和 RecedingNav:agent 复活后发的寻路(NavRunner)、/mine_item 多目标开箱子那段(MineMulti/TreasureGrab)、
			// 砍仙人掌等编排在两单之间、存箱…都会被它插进来抢走寻路,agent 那边的活就断了。
			// 现在到点时有别的活(GraveBlockedBy)就挂起,每半秒看一次,活停了再清;人走开 60 格以上或等满 3 分钟就这次不清了。
			// 正在自动清时别的任务开工了:清墓碑让路(下面 Finish stopped auto_graves:yield),不停别人
			if (_graveWait > 0 && --_graveWait == 0)
			{
				if (GraveBlockedBy() is { } busy)
				{
					_gravePending = GravePendingTicks;
					_graveAt = Main.LocalPlayer is { } gp0 ? (Col(gp0), FeetRow(gp0)) : (0, 0);
					AutoGraveLast = $"有别的活在跑({busy}),等它结束再清";
					DiagLog.Write($"[harvest] 复活后自动清墓碑:{AutoGraveLast}");
				}
				else AutoClearGraves();
			}
			else if (_gravePending > 0 && Main.GameUpdateCount % 30 == 0)
			{
				_gravePending = System.Math.Max(0, _gravePending - 30);
				var gp = Main.LocalPlayer;
				if (gp == null || !gp.active || gp.dead || !AutoGraves) _gravePending = 0;
				else if (System.Math.Abs(Col(gp) - _graveAt.x) + System.Math.Abs(FeetRow(gp) - _graveAt.y) > AutoGraveRadius)
				{
					_gravePending = 0;
					AutoGraveLast = "等别的活的时候人已经走开了,这次不清";
				}
				else if (!boss && GraveBlockedBy() == null) { _gravePending = 0; AutoClearGraves(); }
				else if (_gravePending == 0) AutoGraveLast = $"等了 {GravePendingTicks / 3600} 分钟别的活一直在跑,这次不清";
			}
			// 连着 20 帧都看到别人的活才让(RecedingNav 刚停的那一两帧 NavRunner 还在收尾,别误判成 agent 在寻路)
			string other = _autoGrave && IsRunning && _veinType == TileID.Tombstones ? OtherJobThanGraves() : null;
			_graveYield = other != null ? _graveYield + 1 : 0;
			if (other != null && _graveYield >= 20)
			{
				_graveYield = 0;
				AutoGraveLast = $"清到一半让路给 {other}";
				Finish("stopped", "auto_graves:yield(" + other + ")");
				return;
			}
			if (_trapCooldown > 0) _trapCooldown--;
			else if (!boss && !IsRunning && !RecedingNav.Active && !Nav.Game.NavRunner.Busy && !Manual.On
				&& Main.LocalPlayer is { active: true, dead: false, cursed: false } me && TouchingTrap(me))
			{
				_trapCooldown = AutoTrapCooldownTicks;
				StartTraps(AutoTrapRadius, out _, reachOnly: true);
			}
			if (!IsRunning) { IdleAirCheck(); return; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			// 按物品挖的看门狗:30 秒没进展整条矿脉拉黑换下一条,太久一个没挖到就收工(11-19 鱼 bug 4:tb_mine_item 411/571 秒不动)
			if (_pool != null && ItemWatch(p)) return;
			if (AirCheck(p)) return;

			switch (_ph)
			{
				case Ph.Next: Next(p); break;
				case Ph.Walk: Walked(p); break;
				case Ph.Swing: Swing(p); break;
				case Ph.Settle:
					if (++_frames >= SettleTicks) _ph = Ph.Next;
					break;
				case Ph.GatherWalk:
					if (RecedingNav.Active)
					{
						// 【去捡掉落的寻路卡住整个任务就挂着】(肥鱼 11-13:tb_mine_item radius 200 "还剩 213",
						// GatherWalk 119 秒、335 秒原地不动)。走太久就放弃这一件,接着挖下一处。
						// 按物品挖只给 20 秒(11-19 鱼:去捡远处的叶列茨球、邪箭一走 60 秒)
						int cap = _pool != null ? GatherWalkItemTicks : GatherWalkMaxTicks;
						if (++_frames > cap)
						{
							RecedingNav.Stop();
							_skippedDrops.Add(_drop);
							_badDropCells.Add(((int)(_dropAt.X / 16f), (int)(_dropAt.Y / 16f)));
							_why = $"去捡掉落走了 {cap / 60} 秒没到,跳过 {RecedingNav.LastStop}";
							DiagLog.Write($"[harvest] {_why}");
							_ph = Ph.Next;
						}
						break;
					}
					_frames = 0;
					_ph = Ph.GatherWait;
					break;
				case Ph.GatherWait: GatherWait(p); break;
				case Ph.DropSettle: DropSettle(); break;
				case Ph.Home:
					// 回出发点也要有头(11-19:不能假死)。回不去就报挖的结果,人在哪由调用方看
					if (RecedingNav.Active && ++_frames < HomeMaxTicks) break;
					if (RecedingNav.Active) { RecedingNav.Stop(); _homeReason += $"(回出发点走了 {HomeMaxTicks / 60} 秒没到,停在原地)"; }
					_ph = Ph.Next; _dive = false; Finish(_homeOutcome, _homeReason);
					break;
				case Ph.Breathe:
					// 上岸换气的导航走完、气回满再接着挖。最多等 BreatheMaxTicks(11-19:不能假死)
					// 到了换气站位又被打回/掉回水里(头泡着、没人在带):隔一秒再找一次能喘气的地方
					if (_frames % 60 == 59 && !RecedingNav.Active && !RecedingNav.RescueRunning() && !OxygenRescue.Active
						&& Collision.DrownCollision(p.position, p.width, p.height, p.gravDir) && !WaterGear(p).Breathes)
					{
						DiagLog.Write("[harvest] 换气站位上头又泡进水里了,再找一次喘气的地方");
						if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
						RecedingNav.RescueToAir();
					}
					if ((RecedingNav.Active || RecedingNav.RescueRunning() || OxygenRescue.Active || p.breath < p.breathMax) && ++_frames < BreatheMaxTicks) break;
					// 来回气不够、这一趟出水是为了收工:出了水再报(潜水的回出发点)
					if (_airGiveUp != null) { string why = _airGiveUp; _airGiveUp = null; FinishVein("failed", why); break; }
					DiagLog.Write(_frames >= BreatheMaxTicks ? $"[harvest] 换气等了 {BreatheMaxTicks / 60} 秒,不等了接着挖" : "[harvest] 换完气,接着挖");
					_walks = 0;
					_ph = Ph.Next;
					break;
				case Ph.Bag: BagDone(p); break;
				case Ph.Smelt: SmeltTick(p); break;
			}
		}

		const int MaxAirStops = 3;
		const int GatherWalkMaxTicks = 60 * 60;
		const int GatherWalkItemTicks = 60 * 20;
		const int HomeMaxTicks = 60 * 90;
		const int BreatheMaxTicks = 60 * 45;
		static int _airStops;
		// 【水下自己管换气】(11-23 大师第一天 bug 6:水下生命水晶 (3373,742) 头顶 15 行直水,氧气保护 10% 才接手,剩 2 秒气没脚蹼浮不上 15 行,
		// 6 秒后还差 2 行、掉血被魔镜拉回,3 次都这样,最后一次淹死)。氧气保护只兜底;挖矿任务在水下每 10 帧估一下"从这里出水要几帧气"
		// (沿水泛洪到最近的空气:往上一行 30 帧、有史莱姆鞍 10 帧、有脚蹼 8 帧,横 12、下 8,另留 360 帧给规划和意外,鞍/脚蹼 240;
		// 实测没鞍交给导航从 (3361,739) 出水约 380 帧,直播 (3362,741) 那次约要 500~550,按这套算 780),
		// 剩的气不够就叫氧气保护提前上浮(Oxygen.SurfaceEarly:有鞍骑史莱姆 1 秒多出水;自己另找站位导航光规划就 6 秒、还绕路),换完回来接着挖同一个目标。
		// 连着 AirTripsMax 趟一格没挖掉就先出水再收工报 too_deep_breath(满气也来回不够),不硬挖到淹死。身上有鱼鳃药水先喝
		static int _airFinished, _airTrips, _airNoSpot;
		static string _airGiveUp;
		const int AirTripsMax = 3, AirUpTicks = 30, AirUpSlimeTicks = 10, AirUpFlipperTicks = 8, AirSideTicks = 12, AirDownTicks = 8,
			AirMarginTicks = 360, AirMarginFastTicks = 240, AirRadius = 40;
		public static string AirNote = "";   // 最近一次估算,给 /harvest_status 和日志看

		// 头泡在水里、没呼吸装备、剩的气已经不够出水了
		static bool LowAir(Player p, out int cd, out bool slime)
		{
			cd = 7; slime = false;
			if (!Collision.DrownCollision(p.position, p.width, p.height, p.gravDir)) return false;
			var (breathes, helm, flipper) = WaterGear(p);
			if (breathes) return false;
			cd = helm ? 42 : 7;   // 原版 breathCDMax:7,潜水头盔 ×6(SetControls 这一刻 accDivingHelm 已被 ResetEffects 清掉,按装备认)
			int have = p.breath * cd - p.breathCD;
			slime = global::AiTerra.Nav.Game.NavSnapshot.HasSlimeSaddle(p);
			int need = AirNeedTicks(p, flipper ? AirUpFlipperTicks : slime ? AirUpSlimeTicks : AirUpTicks,
				flipper || slime ? AirMarginFastTicks : AirMarginTicks, out int dist);
			AirNote = $"剩 {have} 帧气,出水要约 {need} 帧(泛洪 {dist} 格)";
			return have < need;
		}

		// 【收工后泡在水里没人管】(11-23 实测 /mine_tile 挖到水下水晶 9 秒就收工,人留在湖底,14 秒后 10% 才被氧气保护接手,
		// 上浮慢、血掉一半魔镜回城)。闲着(没有采集、没在寻路、不是手动)时也按同一套估算,气不够出水就叫氧气保护提前上浮
		static void IdleAirCheck()
		{
			if (Main.GameUpdateCount % 10 != 5 || OxygenRescue.Active || Manual.On || RecedingNav.Active || Nav.Game.NavRunner.Busy) return;
			if (!Bot.BotBridge.Enabled || Main.LocalPlayer is not { active: true, dead: false } p) return;
			if (!LowAir(p, out _, out _) || DrinkGills(p)) return;
			Bot.Oxygen.SurfaceEarly(p, "闲着泡在水里:" + AirNote);
		}

		static bool AirCheck(Player p)
		{
			if (_ph is Ph.Breathe or Ph.Home or Ph.Bag or Ph.Smelt or Ph.Done or Ph.Idle) return false;
			if (_airNoSpot > 0) { _airNoSpot--; return false; }
			if (Main.GameUpdateCount % 10 != 0 || OxygenRescue.Active) return false;
			if (!LowAir(p, out int cd, out bool slime)) return false;
			if (DrinkGills(p)) return false;
			if (_finished > _airFinished) { _airTrips = 0; _airFinished = _finished; }
			if (++_airTrips > AirTripsMax)
				_airGiveUp = $"too_deep_breath: 连着 {AirTripsMax} 趟下水一格都没挖掉就得回去换气({AirNote},满气 {p.breathMax * cd} 帧)。"
					+ "喝鱼鳃药水、戴潜水头盔/脚蹼或装上史莱姆鞍再来";
			var was = _ph;
			_ph = Ph.Breathe;   // 先进 Breathe:SurfaceEarly 里 Halt.All 会叫 Stop("oxygen"),Breathe 里不收工
			_frames = 0;
			DiagLog.Write($"[harvest] 提前换气 第{_airTrips}趟:{AirNote}{(slime ? ",骑史莱姆上浮" : "")},换完回来接着挖");
			if (Bot.BotBridge.Enabled && Bot.Oxygen.SurfaceEarly(p, AirNote)) return true;
			if (was is Ph.Walk or Ph.GatherWalk) RecedingNav.Stop();
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			AxisLock.Release(Owner);
			_swinging = false;
			if (!RecedingNav.RescueToAir())
			{
				_ph = was;
				_airTrips--; _airGiveUp = null;
				_airNoSpot = 120;
				DiagLog.Write($"[harvest] 气不够但附近找不到能喘气的站位({AirNote}),交给氧气保护");
				return false;
			}
			return true;
		}

		// 身上的水下装备(按物品/buff 认,不读 gills/accFlipper/accDivingHelm:SetControls 时已被 ResetEffects 清掉)
		static (bool Breathes, bool Helm, bool Flipper) WaterGear(Player p)
		{
			bool breathes = p.merman || p.HasBuff(BuffID.Gills), helm = false, flipper = p.HasBuff(BuffID.Flipper);
			for (int i = 0; i < 10 && i < p.armor.Length; i++)
			{
				var it = p.armor[i];
				if (it == null || it.IsAir) continue;
				int t = it.type;
				if (t is ItemID.NeptunesShell or ItemID.MoonShell or ItemID.CelestialShell) breathes = true;
				if (t is ItemID.DivingHelmet or ItemID.DivingGear or ItemID.JellyfishDivingGear or ItemID.ArcticDivingGear) helm = true;
				if (t is ItemID.Flipper or ItemID.DivingGear or ItemID.JellyfishDivingGear or ItemID.ArcticDivingGear or ItemID.FrogFlipper or ItemID.FrogGear) flipper = true;
			}
			return (breathes, helm, flipper);
		}

		// 从头所在格沿水(和空气)泛洪到最近一格不带液体的空气,按方向计帧。找不到给 1100(满气 1400 的八成):多半是封死的水坑,早点回
		static int AirNeedTicks(Player p, int up, int margin, out int dist)
		{
			int cx = (int)(p.Center.X / 16f), hy = (int)(p.position.Y / 16f);
			const int R = AirRadius, W = 2 * R + 1;
			var best = new int[W * W];
			System.Array.Fill(best, int.MaxValue);
			var open = new PriorityQueue<int, int>();
			int start = R * W + R;
			best[start] = 0;
			open.Enqueue(start, 0);
			dist = -1;
			while (open.TryDequeue(out int i, out int d))
			{
				if (d > best[i]) continue;
				int x = cx - R + i % W, y = hy - R + i / W;
				var t = Main.tile[x, y];
				if (d > 0 && t.LiquidAmount == 0) { dist = System.Math.Abs(x - cx) + System.Math.Abs(y - hy); return d + margin; }
				for (int k = 0; k < 4; k++)
				{
					int dx = k == 0 ? -1 : k == 1 ? 1 : 0, dy = k == 2 ? -1 : k == 3 ? 1 : 0;
					int nx = x + dx, ny = y + dy, ix = nx - cx + R, iy = ny - hy + R;
					if (ix < 0 || iy < 0 || ix >= W || iy >= W || !Predicates.InBounds(nx, ny)) continue;
					var n = Main.tile[nx, ny];
					if (n.HasTile && Main.tileSolid[n.TileType] && !Main.tileSolidTop[n.TileType]) continue;
					if (n.LiquidAmount > 0 && n.LiquidType == LiquidID.Lava) continue;
					int nd = d + (dy < 0 ? up : dy > 0 ? AirDownTicks : AirSideTicks);
					int j = iy * W + ix;
					if (nd < best[j]) { best[j] = nd; open.Enqueue(j, nd); }
				}
			}
			return 1100;
		}

		static bool DrinkGills(Player p)
		{
			if (p.HasBuff(BuffID.Gills)) return false;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.type != ItemID.GillsPotion) continue;
				// 照 AutoConsume.Drink / 原版 QuickBuff 的一个物品那段:当场加 buff、扣一个
				Terraria.ModLoader.ItemLoader.UseItem(it, p);
				Terraria.Audio.SoundEngine.PlaySound(it.UseSound, p.position);
				p.AddBuff(it.buffType, it.buffTime == 0 ? 3600 : it.buffTime);
				if (Terraria.ModLoader.ItemLoader.ConsumeItem(it, p)) { it.stack--; if (it.stack <= 0) it.TurnToAir(); }
				DiagLog.Write($"[harvest] 水下气不够({AirNote}),喝了鱼鳃药水,还剩 {it.stack}");
				return true;
			}
			return false;
		}
		static bool _wentWet;                         // 按物品挖下过水:收工时人还泡着就回出发点
		static (int x, int y) _wetTry = (-1, -1);     // 普通寻路因为水走不过去、改成可以下水再走的目标

		// 潜水干完先回去再报结果,回不去也报挖的结果,人在哪由调用方看
		static string _homeOutcome, _homeReason;

		static void FinishVein(string outcome, string reason)
		{
			if (!_dive && !(_wentWet && Main.LocalPlayer is { wet: true })) { Finish(outcome, reason); return; }
			_homeOutcome = outcome;
			_homeReason = reason;
			_ph = Ph.Home;
			_frames = 0;
			RecedingNav.Start(_home.x, _home.y, RecedingNav.Mode.Stand, resumable: true, ignoreWater: true);
		}

		static void Next(Player p)
		{
			if (_kind == Kind.Tree) NextTree(p);
			else NextOre(p);
		}

		static void NextTree(Player p)
		{
			if (StartGather(p)) return;
			if ((_wantTrees > 0 && _finished >= _wantTrees) || (_wantWood > 0 && WoodGained(p) >= _wantWood))
			{ Finish("done", _treeList != null ? LeftOnGround() : ""); return; }
			if (_failed >= MaxFailedTargets) { Finish(_finished > 0 ? "done" : "failed", "连续够不着树"); return; }
			// 砍指定的树(宝石农场)不因背包满停:宝石、宝石果、石块多半叠得进去,真捡不下的留在地上照报。
			// 11-08 测试背包满,4 棵只砍了 2 棵就收工
			if (_treeList == null && ThrowItems.FreeSlots() == 0) { Finish("done", "inventory_full"); return; }

			if (FindTree(p) is not { } root)
			{
				if (_finished > 0) Finish("done", "no_more_trees");
				else Finish("failed", _treeList != null && _skipped.Count > 0 ? $"unreachable: 指定的 {_skipped.Count} 棵树都走不到({_why})" : "no_tree_nearby");
				return;
			}
			_target = root;
			_walks = 0;
			_area = _treeList != null && !_treeArea.IsEmpty ? _treeArea : new Rectangle(root.x - 9, root.y - 30, 19, 34);
			GoSwing(p);
		}

		// 砍指定的树收工时:没捡上的掉落说一句(11-22 宝石树:背包满了宝石果留在地上,以前 reason 是空的,只有 drops_left 看得出)
		static string LeftOnGround()
		{
			var names = new Dictionary<string, int>();
			foreach (int i in _skippedDrops)
			{
				var it = Main.item[i];
				if (it != null && it.active) names[it.Name] = names.GetValueOrDefault(it.Name) + it.stack;
			}
			return names.Count == 0 ? "" : "留在地上没捡:" + string.Join("、", names.Select(kv => $"{kv.Key}×{kv.Value}")) + (ThrowItems.FreeSlots() == 0 ? "(背包满了)" : "");
		}

		static void NextOre(Player p)
		{
			_vein.RemoveAll(t => !Present(t) || _skipped.Contains(t) || UserSkipped(t) || CellDone(p, t));
			// 按物品挖:背包快满先存虚空袋(11-19 鱼想要:来回跑城比挖的时间长)
			if (_pool != null && TryBag(p, false)) return;
			// 【包满就停,不再挖】(11-26 P1-5:背包满、小鲸鱼也满(free:0),克照挖,生命果掉地上)。存不进虚空袋、要的东西一样都收不下:
			// 收工报 inventory_full,挖下来没捡到的写清楚在哪,腾格子后再发同样的 /mine_item 会先去捡
			if (_pool != null && !RoomForWant(p))
			{
				string left = DropsLeftText();
				Finish(Got(p) > 0 ? "stopped" : "failed", $"inventory_full: 背包满了(空格 {ThrowItems.FreeSlots()},虚空袋{(p.useVoidBag() ? "也满" : "没有")}),{_label}再挖也收不进来,先停。已经进包 {Got(p)} 个"
					+ (left.Length > 0 ? ";地上还有:" + left : "") + "。/stash 或 /pet_bank 腾格子后再发同样的 /mine_item");
				return;
			}
			// 按物品挖够数了:捡完这一处的掉落就收工(几种一起挖:给了数的每样都够了)
			if (GoalsDone(p))
			{
				if (StartGather(p)) return;
				if (_pool != null && TryBag(p, true)) return;
				FinishItems(_pool != null ? (_goals != null ? $"都挖够了:{GoalsText(p)}({_veinNo} 条矿脉)" : $"挖够 {Got(p)} 个({_veinNo} 条矿脉)") : "");
				return;
			}
			var tool = Tool(p, Kind.Vein);
			if (tool == null) { Finish("failed", _useAxe ? "no_axe" : "no_pickaxe"); return; }

			// 能站着不动挖的先挖完。挖矿时脚下那格放最后,挖了人就掉下去,手够得着的就变了。
			// 清陷阱反过来:扎人的就是脚下和贴着身子的刺,脚下最先、贴身的其次、其余按远近
			// (1105 第三个世界地牢 (5850,1290) 站在刺上,清陷阱先挖了旁边几格,脚下的留到最后,人被扎死)
			bool traps = _veinType == TileID.Spikes;
			// 挖不动的不挑:刺上面摆着箱子时原版不让挖那格,对着它挥只是白挨扎
			var reachable = _vein.Where(t => Reach.CanMineWith(p, t.x, t.y, tool) && (!traps || DigTable.MineableWith(t.x, t.y, tool.pick)))
				.OrderBy(t => traps
					? (UnderFeet(p, t) ? 0 : TouchesBody(p, t) ? 1000 : 2000) + Dist2(p, t)
					: Dist2(p, t) + (UnderFeet(p, t) ? 400 : 0)).ToList();
			if (reachable.Count > 0)
			{
				_target = reachable[0];
				_walks = 0;
				_ph = Ph.Swing;
				return;
			}
			// 自动清陷阱只挖站着够得着的,够不着的不走过去:深坑陷阱里走不出去,走过去只会多挨扎(11-05 主播定)
			if (_reachOnly) { FinishVein(_finished > 0 ? "done" : "failed", "够不着的不清"); return; }
			if (StartGather(p)) return;
			if (_vein.Count == 0 && _pool != null)
			{
				// 背包满掉在地上没捡上的:存完虚空袋回去捡,再换下一条(换了矿脉捡东西的范围就跟着走了)
				if (TryBag(p, true)) return;
				// 矿脉之间:编排层(MineMulti)要顺路去开箱子就在这里收工让出去,它开完再接着发
				if (YieldBetweenVeins != null && _veinNo > 0 && YieldBetweenVeins(p))
				{
					LastYielded = true;
					Finish("done", $"yield: 矿脉之间让出去(顺路开箱子),{(_goals != null ? GoalsText(p) : $"已挖 {Got(p)}")}");
					return;
				}
				// 这条挖完/拉黑了:挑下一条走得到的最近矿脉,池子空了就放宽半径
				if (NextVein(p)) { _ph = Ph.Next; return; }
				FinishPool();
				return;
			}
			if (_vein.Count == 0)
			{
				if (_dive && _skippedDrops.Count > 0) FinishVein("failed", "掉落没捡到:" + _why);
				else if (_finished > 0 && _label != null) FinishItems(_skipped.Any(Present) ? "有几格挖不到" : "");
				else if (_finished > 0 || _dropsOnly) FinishVein("done", _skipped.Any(Present) ? "有几格挖不到" : "");
				else FinishVein("failed", "一格都没挖到:" + _why);
				return;
			}
			if (_failed >= MaxFailedTargets)
			{
				// 按物品挖:这一条连着够不着几格,整条拉黑换下一条,不收工
				if (_pool != null) { AbandonVein($"连续 {MaxFailedTargets} 格够不着"); return; }
				FinishVein(_finished > 0 ? "done" : "failed", "连续够不着目标");
				return;
			}
			// 11-21(B1):跨单拉黑的(上一单规划超时/没路)不再走过去,站着够得着的上面已经挖了
			int banned = 0;
			if (!_noBan) foreach (var t in _vein) if (NavBanned(t.x, t.y) && _skipped.Add(t)) banned++;
			if (banned > 0)
			{
				DiagLog.Write($"[harvest] {banned} 格最近规划超时/没路过,还在拉黑,不走过去");
				if (_why.Length == 0) _why = "走不过去(规划超时/没路,拉黑中)";
				_ph = Ph.Next;
				return;
			}
			_target = _vein.OrderBy(t => Dist2(p, t)).First();
			_walks = 0;
			GoSwing(p);
		}

		static void GoSwing(Player p)
		{
			var tool = Tool(p, _kind);
			if (tool == null) { Finish("failed", _kind == Kind.Tree || _useAxe ? "no_axe" : "no_pickaxe"); return; }
			if (Reach.CanMineWith(p, _target.x, _target.y, tool)) { _ph = Ph.Swing; return; }
			if (++_walks > _walkLimit) { Skip(walkFail: true); return; }
			// 【手长余量看情况】(11-19 联机第五天 克 bug 19:挖掏空的箱子,人在箱子左上 3 格,钻头 tileBoost -1 再减 1 格余量,
			// 规划器的手长只剩 3×2,够得着的站位全在箱子那间木屋的墙里(盖的方块规划器不挖),12 秒搜不出路;
			// 离线回放同一个现场,余量 0(按原版手长)2 条边 Fall 就到)。
			// 第一趟:目标就在身边(8 格内)按原版手长走,远的留一格余量(到了停稳有几像素偏差);
			// 第二趟看第一趟怎么没成:规划没走到就去掉余量,走到了还差一点就加上余量
			_walkMargin = _walks == 1 ? (Near(p, _target) ? 0 : ReachMargin) : (_lastWalkArrived ? ReachMargin : 0);
			// 去远处的矿脉(放宽半径后可能几百格)多给点时间,30 秒没靠近由看门狗管
			int far = System.Math.Abs(_target.x - Col(p)) + System.Math.Abs(_target.y - FeetRow(p));
			_walkCap = _pool != null ? System.Math.Clamp(far * 20, WalkMaxTicks, WalkFarMaxTicks) : _walkLimit == 1 ? TrapWalkMaxTicks : WalkMaxTicks;
			_bestApproach = int.MaxValue;
			_moveAnchor = (Col(p), FeetRow(p));
            RecedingNav.Start(_target.x, _target.y, RecedingNav.Mode.Reach, tool.tileBoost - _walkMargin, ignoreWater: _dive || _wetOk || _wetTry == _target, noBuild:(_kind==Kind.Tree && !_treeDig)||_useAxe);
			_ph = Ph.Walk;
			_walkTicks = 0;
		}

		// 去一格的寻路最多等这么久(肥鱼 11-13:mine_vein 剩最后 1 处反复 walk 走不过去,一直挂着)
		const int WalkMaxTicks = 60 * 120;
		// 神庙模式(_walkLimit==1)每格最多走 30 秒:神庙里寻路慢,走不到的交给钩爪/脚手架那一轮(11-20 实测一格走满 120 秒)
		const int TrapWalkMaxTicks = 60 * 30;
		const int WalkFarMaxTicks = 60 * 300;
		// 走廊还在推进时最多再走到这么久(12-03 水矢绕远路)
		const int WalkCorridorMaxTicks = 60 * 900;
		static int _walkTicks, _walkCap = WalkMaxTicks, _walkMargin = ReachMargin;
		static bool _lastWalkArrived = true;

		// 目标就在身边:按原版手长走,不留余量
		static bool Near(Player p, (int x, int y) t) =>
			System.Math.Max(System.Math.Abs(t.x - Col(p)), System.Math.Abs(t.y - FeetRow(p))) <= NearCells;
		const int NearCells = 8;

		// 【起步站不住不怪矿脉】(11-25 克 10:精金、钛金都遇到。人站在水里/薄冰上,寻路报 bad_start(起点没有模型认可的站姿)
		// 或 not_grounded,以前当成"这条矿脉走不到"整条扔掉,一条条试下去连扔 6 条,报「1000 格内走得到的都挖完了」)。
		// 是人脚下的问题:不拉黑、不算这条失败,往目标那边跳着挪 30 帧再走,同一格最多 3 次;
		// 连着 StartFailMax 次(换了格也一样)就收工,原因写清楚"起步站不住"
		const int StartFailMax = 6;
		static int _startFails, _startFailsRow, _hopWait, _hopDir;
		static (int x, int y) _startFailTarget = (-1, -1);
		static bool StartFault(string code) => code is "bad_start" or "not_grounded";

		static void Hop(Player p)
		{
			_hopWait--;
			p.controlJump = _hopWait > 8;
			if (_hopDir > 0) p.controlRight = true; else p.controlLeft = true;
			if (_hopWait > 0) return;
			_walks = System.Math.Max(0, _walks - 1);
			GoSwing(p);
		}

		static void Walked(Player p)
		{
			if (_hopWait > 0 && !RecedingNav.Active) { Hop(p); return; }
			if (RecedingNav.Active)
			{
				// 12-04 #42:寻路为打怪/血少停着(FightBreak,最多 60 秒一段)的时间不算走路时限,不然打完一架就被判走不到、跳过
				if (Nav.Game.NavRunner.FightPaused || ++_walkTicks <= _walkCap) return;
				// 12-03 实测(水矢):走廊路线 126 段、先往东绕到 2400 列再下去,300 秒时人还在按段推进,被这条总时限判死。
				// 按物品挖(_pool)的远路:最近 30 秒走廊还在推进(换段 / 离航点更近,见 Approaching)就接着走,最多 WalkCorridorMaxTicks
				if (_pool != null && _walkTicks < WalkCorridorMaxTicks && Nav.Game.NavRunner.CorridorNow.Legs > 1 && Main.GameUpdateCount - _bestAt < 60 * 30)
				{
					if (_walkTicks == _walkCap + 1) DiagLog.Write($"[harvest] 去 ({_target.x},{_target.y}) 走满 {_walkCap / 60} 秒,走廊还在推进(第 {Nav.Game.NavRunner.CorridorNow.Leg}/{Nav.Game.NavRunner.CorridorNow.Legs} 段),接着走,最多 {WalkCorridorMaxTicks / 60} 秒");
					return;
				}
				RecedingNav.Stop();
				_why = $"去 ({_target.x},{_target.y}) 走了 {_walkTicks / 60} 秒没到";
				DiagLog.Write($"[harvest] {_why},跳过这格");
				// 11-21(B1):走满时限还没到,多半是一直在规划超时重算,和规划失败一样拉黑
				Skip(walkFail: true, navFault: true);
				return;
			}
			var tool = Tool(p, _kind);
			if (tool != null && Reach.CanMineWith(p, _target.x, _target.y, tool)) { _ph = Ph.Swing; return; }
			if (StartFault(RecedingNav.LastStop ?? ""))
			{
				if (_startFailTarget != _target) { _startFailTarget = _target; _startFails = 0; }
				_startFails++; _startFailsRow++;
				if (_startFailsRow > StartFailMax)
				{
					Finish("failed", $"start_unstable: 连着 {StartFailMax} 次起步站不住({RecedingNav.LastStop}),人在 ({Col(p)},{FeetRow(p)})"
						+ (p.wet ? " 泡在水里" : "") + "。不是矿挖完了:先走到干的实地上再发");
					return;
				}
				// 日志(克 1124_210549 1250xxx):脚下那格是空的、全是水 —— 人浮在水里。普通寻路不认水里的起点,先按能下水规划再走一次
				if (p.wet && _wetTry != _target)
				{
					DiagLog.Write($"[harvest] ({_target.x},{_target.y}) 人泡在水里起步站不住({RecedingNav.LastStop}),不拉黑矿脉,改成可以下水再走");
					_wetTry = _target; _wentWet = true;
					_walks = System.Math.Max(0, _walks - 1);
					GoSwing(p);
					return;
				}
				if (_startFails <= 3)
				{
					_hopDir = _target.x * 16 + 8 > p.Center.X ? 1 : -1;
					if (_startFails == 2) _hopDir = -_hopDir;
					_hopWait = 30;
					DiagLog.Write($"[harvest] ({_target.x},{_target.y}) 起步站不住({RecedingNav.LastStop}{(p.wet ? ",人在水里" : "")}),不拉黑矿脉,往{(_hopDir > 0 ? "右" : "左")}跳着挪一下再走(第 {_startFails} 次)");
					return;
				}
				// 同一格挪了 3 次还是不行:只跳过这一格(不拉黑、不算整条矿脉失败)
				DiagLog.Write($"[harvest] ({_target.x},{_target.y}) 挪了 3 次还是起步站不住,这一格先跳过(不拉黑)");
				_skipped.Add(_target); _ph = Ph.Next;
				return;
			}
			_startFailsRow = 0;
			// 按物品挖:普通寻路要身子离水 2 格,目标挨着水就走不过去。改成可以下水(憋气由寻路照管)再走一次。
			// 11-08 实测明胶水晶就在脚下 2 格,寻路报 water_blocked 直接跳过,去挖 45 格外的下一颗
			// 目标本身泡在水里时寻路停在岸上报"到了",原因只写在 LastDetail("目标在水里,停在最近的岸上")
			if (_label != null && !_dive && _wetTry != _target
				&& ((RecedingNav.LastStop ?? "").Contains("water") || (RecedingNav.LastDetail ?? "").Contains("水里")))
			{
				DiagLog.Write($"[harvest] ({_target.x},{_target.y}) 普通寻路被水挡住,改成可以下水再走");
				_wetTry = _target;
				_wentWet = true;
				_walks = 0;
				GoSwing(p);
				return;
			}
			// 余量换一下再走一趟(见 GoSwing):规划没走到、刚才留着余量 → 按原版手长再规划;走到了、刚才没留余量 → 留一格再走
			bool arrived = RecedingNav.LastStop == "done";
			_lastWalkArrived = arrived;
			// 余量只在最后几格起作用:离得远的规划失败不是余量的事,不再白搜一轮(一轮最多 12 秒)
			bool closeEnough = System.Math.Max(System.Math.Abs(_target.x - Col(p)), System.Math.Abs(_target.y - FeetRow(p))) <= NearCells * 2;
			if (_walks < _walkLimit && (arrived ? _walkMargin == 0 : _walkMargin > 0 && closeEnough))
			{
				DiagLog.Write($"[harvest] ({_target.x},{_target.y}) {(arrived ? "走到了还差一点够不着,留一格余量" : $"按手长减 {_walkMargin} 格规划没走到({RecedingNav.LastStop}),按原版手长")}再走一次");
				GoSwing(p);
				return;
			}
			DiagLog.Write($"[harvest] ({_target.x},{_target.y}) 走不到手够得着的地方:{RecedingNav.LastStop}");
			// 目标在水里时 nav2 停在岸上,LastDetail 写着怎么办
			_why = RecedingNav.LastDetail.Length > 0 ? RecedingNav.LastDetail : "走不过去 " + RecedingNav.LastStop;
			Skip(walkFail: true, navFault: PlannerFault(RecedingNav.LastStop));
		}

		// walkFail:走不过去(不是挥了没掉)。按物品挖时,这条矿脉一格都还没挖到就走不过去,
		// 别的格多半也一样(同一片地形),整条拉黑换下一条,不一格一格地试(每格规划最多 12 秒)
		// navFault(11-21 B1):规划失败(budget/no_route)或走满时限:目标跨单拉黑;按物品挖这条挖到过也整条换掉;
		// 清陷阱同一片(12 格内)连着 2 格这样,这片剩下的不走过去了
		static void Skip(bool walkFail = false, bool navFault = false)
		{
			_skipped.Add(_target);
			_failed++;
			_ph = Ph.Next;
			if (!walkFail) return;
			_badCells.Add(_target);
			if (!navFault) NoteWalkFail();
			if (navFault) OnNavFault();
			if (_pool != null && (_finished == _veinStartFinished || navFault)) AbandonVein(_why.Length > 0 ? _why : "走不到");
		}

		// ============ 规划失败拉黑(11-21 B1) ============
		// 现场:docs/stuck/20261120_224631(/mine_item 生命果,同一颗 (5320,1144) 一单一单地选,每次规划等满 12 秒)、
		// 20261120_202929(神庙模式 (5111..5241,1455..1466) 一批刺一格一格"走不到手够得着的地方 budget")。
		// 规划失败的目标拉黑 5 分钟(15 分钟内再失败拉黑 15 分钟),新开的单也不再选它;Unreachable 那套第一次只拉黑 30 秒,
		// 挖矿一单好几分钟,过期了下一单又选回来,所以这里单独记
		const int NavBanTicks = 60 * 300, NavBanLongTicks = 60 * 900;
		const int ClusterCells = 12, ClusterFails = 2;
		static readonly Dictionary<(int, int), (uint until, uint last, int strikes)> _navBan = new();
		static readonly List<(int x, int y, uint at)> _navFails = new();
		static int _navBanWorld = -1;
		static uint _clusterSince;
		static bool _noBan;

		// 只认"目标那儿到不了"的:人自己被关在小空腔里(BoxedIn)不怪目标
		static bool PlannerFault(string code) => code is "budget" or "no_route" && !Unreachable.BoxedIn(code);

		static void NavBanWorld()
		{
			if (_navBanWorld == Main.worldID) return;
			_navBanWorld = Main.worldID;
			_navBan.Clear();
			_navBanWhy.Clear();
			_navFails.Clear();
			_walkFailsAny.Clear();
		}

		public static bool NavBanned(int x, int y)
		{
			NavBanWorld();
			if (!_navBan.TryGetValue((x, y), out var b)) return false;
			uint now = Main.GameUpdateCount;
			// 计数器倒回去了(重进世界)也当过期
			return now < b.until && b.until - now <= NavBanLongTicks;
		}

		static int NavBannedCount()
		{
			NavBanWorld();
			uint now = Main.GameUpdateCount;
			int n = 0;
			foreach (var b in _navBan.Values) if (now < b.until && b.until - now <= NavBanLongTicks) n++;
			return n;
		}

		// 拉黑的原因(11-23 克 bug「影响体验」4:观众看到"克路过水晶不挖",回包只有 nav_banned 一个数,不知道是哪几格、为什么)
		static readonly Dictionary<(int, int), string> _navBanWhy = new();

		static void NavBan((int x, int y) t, string why = "")
		{
			NavBanWorld();
			uint now = Main.GameUpdateCount;
			if (_navBan.Count > 4000)
				foreach (var k in _navBan.Where(kv => now >= kv.Value.until || kv.Value.until - now > NavBanLongTicks).Select(kv => kv.Key).ToList()) { _navBan.Remove(k); _navBanWhy.Remove(k); }
			int strikes = _navBan.TryGetValue((t.x, t.y), out var b) && now >= b.last && now - b.last < NavBanLongTicks ? b.strikes + 1 : 1;
			_navBan[(t.x, t.y)] = (now + (uint)(strikes > 1 ? NavBanLongTicks : NavBanTicks), now, strikes);
			_navBanWhy[(t.x, t.y)] = why ?? "";
		}

		// 还在拉黑的格,离人近的先报(最多 n 格):在哪、是什么格、还拉黑几秒、第几次、为什么
		static string NavBannedJson(int n = 12)
		{
			NavBanWorld();
			uint now = Main.GameUpdateCount;
			var p = Main.LocalPlayer;
			int px = p == null ? 0 : Col(p), py = p == null ? 0 : FeetRow(p);
			var live = _navBan.Where(kv => now < kv.Value.until && kv.Value.until - now <= NavBanLongTicks)
				.OrderBy(kv => System.Math.Abs(kv.Key.Item1 - px) + System.Math.Abs(kv.Key.Item2 - py)).Take(n);
			var sb = new StringBuilder("[");
			bool first = true;
			foreach (var kv in live)
			{
				var (x, y) = kv.Key;
				if (!first) sb.Append(',');
				first = false;
				var t = Predicates.InBounds(x, y) ? Main.tile[x, y] : default;
				sb.Append("{\"x\":").Append(x).Append(",\"y\":").Append(y)
				  .Append(",\"what\":\"").Append(HttpServerSystem.JsonEscPublic(Predicates.InBounds(x, y) && t.HasTile ? MineTable.TileName(t.TileType) : "空")).Append('"')
				  .Append(",\"left_s\":").Append((kv.Value.until - now) / 60)
				  .Append(",\"strikes\":").Append(kv.Value.strikes)
				  .Append(",\"why\":\"").Append(HttpServerSystem.JsonEscPublic(_navBanWhy.GetValueOrDefault(kv.Key, ""))).Append("\"}");
			}
			return sb.Append(']').ToString();
		}

		// 从 since 起这附近(ClusterCells 格内)规划失败过几格
		public static int NavFailsNear(int x, int y, uint since)
		{
			NavBanWorld();
			int n = 0;
			foreach (var f in _navFails)
				if (f.at >= since && System.Math.Abs(f.x - x) <= ClusterCells && System.Math.Abs(f.y - y) <= ClusterCells) n++;
			return n;
		}

		static void OnNavFault()
		{
			NavBanWorld();
			uint now = Main.GameUpdateCount;
			_navFails.RemoveAll(f => f.at > now || now - f.at > NavBanLongTicks);
			_navFails.Add((_target.x, _target.y, now));
			NavBan(_target, "寻路规划失败" + (_why.Length > 0 ? ":" + _why : ""));
			// 按物品挖:这条一个没挖到就整条拉黑(同一片地形,别的格多半也一样)
			if (_pool != null && _finished == _veinStartFinished)
				foreach (var c in _vein) if (c != _target) NavBan(c, $"同一条矿脉的 ({_target.x},{_target.y}) 寻路规划失败,整条一起拉黑");
			int bans = _pool != null && _finished == _veinStartFinished ? _vein.Count : 1;
			DiagLog.Write($"[harvest] ({_target.x},{_target.y}) 规划失败,拉黑 {bans} 格 {NavBanTicks / 60} 秒起(新开的单也不选)");
			if (_pool != null || _veinType != TileID.Spikes) return;
			// 清陷阱:同一片连着规划失败,这片剩下的不走过去(站着够得着的照挖)
			if (NavFailsNear(_target.x, _target.y, _clusterSince) < ClusterFails) return;
			var p = Main.LocalPlayer;
			var tool = p != null ? Tool(p, Kind.Vein) : null;
			int n = 0;
			foreach (var t in _vein)
			{
				if (_skipped.Contains(t) || System.Math.Abs(t.x - _target.x) > ClusterCells || System.Math.Abs(t.y - _target.y) > ClusterCells) continue;
				if (tool != null && Reach.CanMineWith(p, t.x, t.y, tool)) continue;
				_skipped.Add(t);
				n++;
			}
			if (n > 0) DiagLog.Write($"[harvest] ({_target.x},{_target.y}) 附近 {ClusterCells} 格里已经 {NavFailsNear(_target.x, _target.y, _clusterSince)} 格规划失败,这片剩下 {n} 格不走过去了");
		}

		// ============ 按物品挖:走得到的最近矿脉循环(11-19 联机第五天 克 bug 7 + 鱼 bug 4) ============
		// 现场(两边日志 1119_0016xx):克在地下丛林 /mine_item {"item":947,"count":150,"radius":300},3 分多钟 finished 0;
		// 鱼同一片挖叶绿 tb_mine_item 两次 411/571 秒不动。日志里全是 GatherWalk:以前一次把半径里 300 格全塞进 _vein,
		// 捡掉落的范围 _area 是这 300 格的外框(差不多 600×600),NearestDrop 把整片丛林里的钱币、回忆药水、邪箭、蛛网都当成
		// "挖下来的",一件件走过去(每件最多 60 秒),(4992,835) 一堆钱一枚枚"走不到"(钱币合并换编号,按编号拉黑拦不住)。
		// 克改成自己循环 find_only 拿最近一格 → /mine_tile,两分钟 63 个。
		// 现在:候选池里每次挑一条"走得到 + 近"的矿脉整条挖,捡掉落只在这条矿脉外扩 4 格里捡(加上身边 12 格的怪物掉落),
		// 30 秒没进展(没挖掉、没捡到要的、走路没靠近)整条拉黑换下一条;池子挖完、count 没够就放宽半径(最多 maxR);
		// 连着 6 条一个没挖到、或 6 分钟一个没挖到就收工,reason 里写拉黑了哪几条、为什么

		static List<(int x, int y)> _pool;                       // 候选池;null = 不是这种模式(别的采集照老样子)
		static HashSet<(int, int)> _poolSet;
		static System.Func<int, List<(int x, int y)>> _rescan;   // 按半径重新扫挖得动的候选格(MineTable 给)
		static MineDanger.Ctx _danger;                           // 危险群系(11-23,MineTable 给):挑矿脉时加分、状态里报在哪个群系
		static int _scanR, _maxR, _startR;
		static int _veinNo, _veinsFailed, _veinStartFinished, _tooDeep, _lavaSkipped;
		static readonly List<string> _veinWhy = new();           // 拉黑的矿脉和原因,收工时报
		static readonly HashSet<(int, int)> _badCells = new();   // 走不过去的格:挑下一条时它附近的往后排
		static readonly HashSet<(int, int)> _badDropCells = new(); // 掉落走不到的格:附近 1 格内的掉落不再去
		static readonly HashSet<int> _fullDrops = new();         // 背包放不下没捡的(存完虚空袋回来捡)
		static int _stall, _noYield, _progressMark, _bestApproach;
		static (int x, int y) _moveAnchor;

		const int VeinStallTicks = 60 * 30;     // 一条矿脉 30 秒没进展就拉黑
		const int NoYieldMaxTicks = 60 * 360;   // 6 分钟一个都没挖到/捡到就收工
		const int MaxFailedVeins = 6;           // 连着这么多条一个没挖到就收工
		const int WetPenalty = 120, LavaPenalty = 150, BadNearPenalty = 80, BadNearCells = 4, VeinAreaPad = 4;

		static void SetPool(List<(int x, int y)> cells)
		{
			_pool = cells;
			_poolSet = new HashSet<(int, int)>();
			foreach (var c in cells) _poolSet.Add((c.x, c.y));
		}

		static int PoolLeft()
		{
			int n = 0;
			foreach (var c in _pool) if (!_skipped.Contains(c) && Present(c)) n++;
			return n;
		}

		// 能在水里待:开了下水模式、鱼鳃药水、人鱼(戴海神/月亮/天界贝壳,进水就变)。和 NavSnapshot.MermanOf 同一个认法
		static bool WaterOk(Player p)
		{
			if (Nav.Game.NavSnapshot.WaterMode || p.gills || p.merman || p.forceMerman) return true;
			for (int i = 3; i < 10 && i < p.armor.Length; i++)
			{
				var a = p.armor[i];
				if (a != null && !a.IsAir && a.type is ItemID.NeptunesShell or ItemID.MoonShell or ItemID.CelestialShell) return true;
			}
			return false;
		}

		static bool NearLava(int x, int y)
		{
			for (int dx = -2; dx <= 2; dx++)
				for (int dy = -2; dy <= 2; dy++)
				{
					int ax = x + dx, ay = y + dy;
					if (Predicates.InBounds(ax, ay) && Main.tile[ax, ay].LiquidAmount > 0 && Main.tile[ax, ay].LiquidType == LiquidID.Lava) return true;
				}
			return false;
		}

		static bool NearBad((int x, int y) c)
		{
			foreach (var (bx, by) in _badCells)
				if (System.Math.Abs(bx - c.x) <= BadNearCells && System.Math.Abs(by - c.y) <= BadNearCells) return true;
			return false;
		}

		static bool NearBadDrop(int x, int y)
		{
			foreach (var (bx, by) in _badDropCells)
				if (System.Math.Abs(bx - x) <= 1 && System.Math.Abs(by - y) <= 1) return true;
			return false;
		}

		// 挑矿脉的分,越小越先挖:离人的格数(往上比往下贵一半);挨着水的(没有下水本事时)、挨着岩浆的、
		// 挨着走不过去过的格的往后排。不跑寻路试(一次规划最多 12 秒),走不过去的靠拉黑 + 附近加分慢慢排开
		static int SeedScore(Player p, (int x, int y) c, bool waterOk)
		{
			int dx = System.Math.Abs(c.x - Col(p)), dy = c.y - FeetRow(p);
			int s = dx + (dy < 0 ? -dy * 3 / 2 : dy);
			if (!waterOk && InWater(c.x, c.y)) s += WetPenalty;
			if (NearLava(c.x, c.y)) s += LavaPenalty;
			if (_badCells.Count > 0 && NearBad(c)) s += BadNearPenalty;
			// 危险群系往后排(11-23 大师档第一天:最近的矿在地下沙漠,一头扎进去死了 7 次;默认要排除的在 MineTable 那边已经去掉了)
			if (_danger != null) s += _danger.Penalty(c.x, c.y);
			return s;
		}

		static (int x, int y)? BestSeed(Player p)
		{
			bool waterOk = WaterOk(p);
			(int x, int y)? best = null;
			int bestS = int.MaxValue;
			foreach (var c in _pool)
			{
				if (_skipped.Contains(c) || !Present(c)) continue;
				// 11-26 P1-4:/mine_item 的 skip 点名不挖的(那格左右上下 2 格内都算,生命果是 2×2)
				if (UserSkipped(c)) { _skipped.Add(c); continue; }
				// 几种一起挖:这格掉的那样已经够了,不挑(不拉黑,别的数变了也不会再要它)
				if (CellDone(p, c)) continue;
				// 11-21(B1):上一单规划超时/没路拉黑的不选(以前每开一单又先挑最近的那颗生命果,又等 12 秒)
				if (NavBanned(c.x, c.y)) { _skipped.Add(c); continue; }
				// 泡在深水里、身上没有呼吸装备:下去一趟氧气保护就把人拉上来(TooDeepToDive 的算法),直接跳过
				if (!waterOk && InWater(c.x, c.y) && TooDeepToDive(p, c.x, c.y, out _)) { _skipped.Add(c); _tooDeep++; continue; }
				// 11-24 克文第 1 条:没有岩浆免疫时,挖开会放进岩浆、或者站位挨着岩浆的格不挖
				if (LavaBail.Exposed(p, c.x, c.y)) { _skipped.Add(c); _lavaSkipped++; continue; }
				int s = SeedScore(p, c, waterOk);
				if (s < bestS) { bestS = s; best = c; }
			}
			return best;
		}

		// 挑下一条。池子里没有了:count 没够就放宽半径重新扫(count 不给 = 只挖这片范围里的,不放宽)
		static bool NextVein(Player p)
		{
			if (_veinsFailed >= MaxFailedVeins) return false;
			while (true)
			{
				if (BestSeed(p) is { } seed) { StartVeinAt(p, seed); return true; }
				if (_rescan == null || !WantsMore(p) || _scanR >= _maxR) return false;
				_scanR = System.Math.Min(MineTable.NextRadius(_scanR), _maxR);
				SetPool(_rescan(_scanR));
				DiagLog.Write($"[harvest] {_label}:附近的挖完/走不到了,搜索半径放宽到 {_scanR} 格,候选 {_pool.Count} 处");
			}
		}

		static void StartVeinAt(Player p, (int x, int y) seed)
		{
			_vein = FloodPool(seed);
			_veinNo++;
			_veinStartFinished = _finished;
			_failed = 0;
			_hops = 0;
			_stall = 0;
			_bestApproach = int.MaxValue;
			_moveAnchor = (Col(p), FeetRow(p));
			int x0 = _vein.Min(t => t.x), x1 = _vein.Max(t => t.x), y0 = _vein.Min(t => t.y), y1 = _vein.Max(t => t.y);
			// 捡掉落只在这一条外扩几格里捡,不再是整个搜索范围的外框
			_area = new Rectangle(x0 - VeinAreaPad, y0 - VeinAreaPad, x1 - x0 + VeinAreaPad * 2 + 1, y1 - y0 + VeinAreaPad * 2 + 1);
			int d = System.Math.Abs(seed.x - Col(p)) + System.Math.Abs(seed.y - FeetRow(p));
			DiagLog.Write($"[harvest] {_label} 第 {_veinNo} 条矿脉 从({seed.x},{seed.y}) {_vein.Count} 格,离人 {d} 格{(InWater(seed.x, seed.y) ? " 挨着水" : "")}"
				+ $"(已挖 {Got(p)}{(_want > 0 ? $"/{_want}" : "")},半径 {_scanR})"
				+ (_danger != null ? $" 群系:{_danger.Where(seed.x, seed.y)}{(_danger.Penalty(seed.x, seed.y) > 0 ? $"(危险,加 {_danger.Penalty(seed.x, seed.y)} 分)" : "")}" : ""));
		}

		// 连在一起(斜着挨也算)、在候选池里、没拉黑、还在的同种格。多格物件(生命果)池里只有左上角那格,一处就是一条
		static List<(int x, int y)> FloodPool((int x, int y) seed)
		{
			var found = new List<(int x, int y)> { seed };
			var seen = new HashSet<(int, int)> { (seed.x, seed.y) };
			for (int i = 0; i < found.Count && found.Count < MaxVeinTiles; i++)
				for (int dx = -1; dx <= 1; dx++)
					for (int dy = -1; dy <= 1; dy++)
					{
						var n = (x: found[i].x + dx, y: found[i].y + dy);
						if (!seen.Add((n.x, n.y)) || !_poolSet.Contains((n.x, n.y)) || _skipped.Contains(n) || !Present(n)) continue;
						if (LavaBail.Exposed(Main.LocalPlayer, n.x, n.y)) { _skipped.Add(n); _lavaSkipped++; continue; }
						found.Add(n);
					}
			return found;
		}

		// 整条拉黑,换下一条
		static void AbandonVein(string why)
		{
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			if (_ph is Ph.Walk or Ph.GatherWalk) RecedingNav.Stop();
			AxisLock.Release(Owner);
			_swinging = false;
			bool none = _finished == _veinStartFinished;
			foreach (var c in _vein) _skipped.Add(c);
			// 11-21(B1):走着 30 秒没靠近(看门狗)的目标也跨单拉黑
			if (_ph == Ph.Walk) { _skipped.Add(_target); _badCells.Add(_target); NavBan(_target, "走过去时" + why); }
			_veinWhy.Add($"第{_veinNo}条({_target.x},{_target.y}){why}");
			if (none) _veinsFailed++;
			DiagLog.Write($"[harvest] {_label} 拉黑第 {_veinNo} 条矿脉({_vein.Count} 格,这条挖到 {_finished - _veinStartFinished}):{why}");
			_vein.Clear();
			_stall = 0;
			_failed = 0;
			_ph = Ph.Next;
		}

		static string DroppedTail() =>
			(_veinWhy.Count > 0 ? $";拉黑了 {_veinWhy.Count} 条:" + string.Join(";", _veinWhy.Skip(System.Math.Max(0, _veinWhy.Count - 3))) : "")
			+ (_tooDeep > 0 ? $";{_tooDeep} 处泡在深水里、身上没呼吸装备,跳过(喝鱼鳃药水或 /nav_caps {{\"water\":true}})" : "")
			+ (_lavaSkipped > 0 ? $";{_lavaSkipped} 处挨着岩浆、身上没岩浆免疫,跳过(喝黑曜石皮药水再挖)" : "");

		// 池子挖完(或连着拉黑太多条)收工:挖到过就照 FinishItems 报(背包满的、熔锭都在那),一个没挖到报 failed 写清原因
		static void FinishPool()
		{
			string head = _veinsFailed >= MaxFailedVeins ? $"连着 {_veinsFailed} 条矿脉一个都没挖到,不找了"
				// 11-25 克 10:有矿脉是被拉黑的就别说"挖完了"(观众/队友以为附近没矿了),说剩下的走不到
				: _veinWhy.Count > 0 ? $"{_scanR} 格内剩下的{_label}这次都走不到(拉黑的过几分钟会放出来,不是挖完了){(_scanR > _startR ? $"(从 {_startR} 格放宽到 {_scanR} 格)" : "")}"
				: $"{_scanR} 格内走得到的{_label}都挖完了{(_scanR > _startR ? $"(从 {_startR} 格放宽到 {_scanR} 格)" : "")}";
			if (_finished > 0)
				FinishItems((_want > 0 && Got(Main.LocalPlayer) < _want ? $"只挖到 {Got(Main.LocalPlayer)}/{_want} 个:" : "") + head + DroppedTail());
			else
				FinishVein("failed", $"一格都没挖到:{head}{DroppedTail()}" + (_why.Length > 0 ? $";最后一次:{_why}" : ""));
		}

		// 进展的指纹:挖掉的格数 + 身上(含虚空袋)要的东西数,变了就是有进展
		static int ProgressMark(Player p) => unchecked(_finished * 1000003 + WantHave(p));

		// 【按物品挖:count 按拿到的个数算】(11-19 MPTest 实测:服务器装了「更好的体验」连锁挖矿,挥一下整条矿脉都掉,
		// _finished 按"挥掉了几格"数,2 分钟拿了 83 个叶绿矿还显示"已挖 6/20";agent 说"挖 150 个"指的是矿的个数)。
		// 现在 = max(挥掉的格数, 开工以后身上+虚空袋里要的东西多了几个)
		static int _wantHave0;
		// 【got 只数真进包的】(11-26 P1-5:包满时挖下来的生命果掉在 (5407,1034) 地上,harvest_status 照样报 got:2,是观众先发现的)。
		// 以前取 max(挖掉的格数, 包里多出来的),挖掉就算拿到。现在 = 包里(含虚空袋)多出来的 + 自动吃掉的(生命果/生命水晶/魔力水晶,吃了包里不会多)
		static int Got(Player p) => _wantItems != null && p != null ? System.Math.Max(0, WantHave(p) - _wantHave0) + Consumed(p) : _finished;
		static (int lf, int lc, int mc) _consumed0;
		static (int lf, int lc, int mc) ConsumedNow(Player p) => p == null ? (0, 0, 0) : (p.ConsumedLifeFruit, p.ConsumedLifeCrystals, p.ConsumedManaCrystals);
		static int Consumed(Player p)
		{
			if (_wantItems == null || p == null) return 0;
			var now = ConsumedNow(p);
			int n = 0;
			if (_wantItems.Contains(ItemID.LifeFruit)) n += System.Math.Max(0, now.lf - _consumed0.lf);
			if (_wantItems.Contains(ItemID.LifeCrystal)) n += System.Math.Max(0, now.lc - _consumed0.lc);
			if (_wantItems.Contains(ItemID.ManaCrystal)) n += System.Math.Max(0, now.mc - _consumed0.mc);
			return n;
		}

		// 背包(含虚空袋)还能不能收下要挖的东西:要的每样都收不下 = 满
		static bool RoomForWant(Player p)
		{
			if (_wantItems == null || _wantItems.Count == 0) return ThrowItems.FreeSlots() > 0;
			foreach (int t in _wantItems)
				if (ContentSamples.ItemsByType.TryGetValue(t, out var s) && p.ItemSpace(s).CanTakeItem) return true;
			return false;
		}

		static int WantHave(Player p)
		{
			if (_wantItems == null || p == null) return 0;
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && _wantItems.Contains(it.type)) n += it.stack;
			}
			if (p.bank4?.item != null)
				foreach (var it in p.bank4.item)
					if (it != null && !it.IsAir && _wantItems.Contains(it.type)) n += it.stack;
			return n;
		}

		// 走路的进展:离目标比之前最近的还近 2 格,或者从上次记下的地方挪开了 6 格(绕路时先远后近也算在动)
		// 【来回绕不算进展】(11-26 P1-4:克去 (4933,1039) 的生命果,寻路在 (4910~4925,970~977) 来回绕了 3 分钟,
		// 每次挪开 6 格都算"在动",看门狗一直不响)。挪动只在最近 BestStaleTicks 内离目标更近过才算;一分钟没更近,挪来挪去也开始数卡住
		const int BestStaleTicks = 60 * 60;
		static uint _bestAt;
		// 【按走廊进度算进展】(12-03 直播前实测:水矢去 (1647,1375),走廊 129 段,先往东走到 2404 列再绕回来;
		// 只看"离目标更近"的话往远处走那一段全算没进展,195 秒时判 30 秒没进展拉黑)。寻路在走走廊时,
		// 走到下一段(段号变大)、或者离这一段的航点比之前最近的还近 2 格,都算进展;航点换了(重规划)从新航点重新量,不算进展
		static int _navSeenId, _navSeenLeg, _wpBest = int.MaxValue;
		static Nav.Core.TilePos? _wpSeen;
		static bool CorridorProgress(int cx, int cy)
		{
			if (!Nav.Game.NavRunner.IsActive) return false;
			var (id, leg, legs, wp) = Nav.Game.NavRunner.CorridorNow;
			if (id == 0 || legs <= 1) return false;
			if (id != _navSeenId) { _navSeenId = id; _navSeenLeg = leg; _wpSeen = null; _wpBest = int.MaxValue; }
			else if (leg > _navSeenLeg) { _navSeenLeg = leg; _wpSeen = wp; _wpBest = int.MaxValue; return true; }
			if (wp is not { } w) return false;
			int dw = System.Math.Abs(cx - w.X) + System.Math.Abs(cy - w.Y);
			if (_wpSeen != w) { _wpSeen = w; _wpBest = dw; return false; }
			if (dw <= _wpBest - 2) { _wpBest = dw; return true; }
			return false;
		}
		static bool Approaching(Player p)
		{
			int cx = Col(p), cy = FeetRow(p);
			int d = System.Math.Abs(cx - _target.x) + System.Math.Abs(cy - _target.y);
			if (_bestApproach == int.MaxValue) { _bestAt = Main.GameUpdateCount; _navSeenId = 0; }
			if (d <= _bestApproach - 2) { _bestApproach = d; _moveAnchor = (cx, cy); _bestAt = Main.GameUpdateCount; return true; }
			if (CorridorProgress(cx, cy)) { _moveAnchor = (cx, cy); _bestAt = Main.GameUpdateCount; return true; }
			if (System.Math.Abs(cx - _moveAnchor.x) + System.Math.Abs(cy - _moveAnchor.y) >= 6 && Main.GameUpdateCount - _bestAt < BestStaleTicks)
			{ _moveAnchor = (cx, cy); return true; }
			return false;
		}

		// ---- /mine_item {"skip":[[5110,941],[4933,1039]]}(11-26 P1-4:够不着的那颗每单都先选它,没法跳过)----
		// 点名的格左右上下 SkipNear 格内都不挖(生命果 2×2、矿脉点哪一格都行)。每单开工时由 HTTP 重设,不给就清空
		public static readonly List<(int x, int y)> UserSkip = new();
		public static readonly List<(int x, int y)> PendingSkip = new();   // HTTP 开单前放这里,开单清状态时搬进 UserSkip
		const int SkipNear = 2;
		static bool UserSkipped((int x, int y) c)
		{
			foreach (var s in UserSkip) if (System.Math.Abs(s.x - c.x) <= SkipNear && System.Math.Abs(s.y - c.y) <= SkipNear) return true;
			return false;
		}

		// 【走不到的不管什么原因,两单都走不到就跨单拉黑】(11-26 P1-4:(5110,941) 在大战斗平台1 地板正下方,寻路规划不出来、
		// 报的不是 budget/no_route,只在这一单里跳过,下一单又第一个选它)。同一格累计 WalkFailBan 次(跨单,换世界清)就拉黑
		const int WalkFailBan = 2;
		static readonly Dictionary<(int, int), int> _walkFailsAny = new();
		static void NoteWalkFail()
		{
			NavBanWorld();
			int n = _walkFailsAny.GetValueOrDefault(_target) + 1;
			_walkFailsAny[_target] = n;
			if (n >= WalkFailBan && !NavBanned(_target.x, _target.y))
				NavBan(_target, $"走不到 {n} 次({(_why.Length > 0 ? _why : RecedingNav.LastStop)})");
		}

		// 看门狗,每帧一次。返回 true = 这一帧已经换了阶段/收工,Tick 别再往下走
		static bool ItemWatch(Player p)
		{
			if (_bagCooldown > 0) _bagCooldown--;
			int mark = ProgressMark(p);
			if (mark != _progressMark)
			{
				_progressMark = mark;
				_stall = 0;
				_noYield = 0;
				_veinsFailed = 0;
				return false;
			}
			// 这几个阶段自己有时限(存袋子 15 秒、换气 45 秒、回出发点 90 秒、去熔炉 120 秒),收尾阶段也别再收一次工
			if (_ph is Ph.Bag or Ph.Breathe or Ph.Home or Ph.Smelt or Ph.Done or Ph.Idle) { _stall = 0; return false; }
			// 12-03:走廊远路还在推进(最近 30 秒有进展)的那段不算"没挖到"的时间,走路自己有时限(Walked 里最多 WalkCorridorMaxTicks)
			bool walkingOn = _ph == Ph.Walk && RecedingNav.Active && Main.GameUpdateCount - _bestAt < 60 * 30;
			if (!walkingOn && ++_noYield >= NoYieldMaxTicks)
			{
				string why = $"{NoYieldMaxTicks / 3600} 分钟一个{_label}都没挖到/捡到,收工(卡在 {_ph})";
				DiagLog.Write($"[harvest] {why}");
				if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
				if (_ph is Ph.Walk or Ph.GatherWalk) RecedingNav.Stop();
				AxisLock.Release(Owner);
				_swinging = false;
				_ph = Ph.Next;
				if (_finished > 0) FinishItems(why + DroppedTail());
				else FinishVein("failed", why + DroppedTail() + (_why.Length > 0 ? $";最后一次:{_why}" : ""));
				return true;
			}
			if (_ph == Ph.Walk && Approaching(p)) { _stall = 0; return false; }
			// 自动战斗占着手(贴身的怪)时慢慢数:打怪不算卡,但一直打不完也不能挂着(4 倍时间)
			// 12-04 #42:寻路为打怪/血少停着(FightBreak)也一样慢慢数
			if ((Combat.HoldsHand || Nav.Game.NavRunner.FightPaused) && (Main.GameUpdateCount & 3) != 0) return false;
			if (++_stall < VeinStallTicks) return false;
			AbandonVein($"{VeinStallTicks / 60} 秒没进展(卡在 {_ph}{(_ph == Ph.Walk ? ",寻路" + (RecedingNav.Active ? "还在走" : RecedingNav.LastStop) : "")})");
			return true;
		}

		// ---- 背包快满存虚空袋(11-19 鱼想要:挖矿时矿自动进虚空袋,来回跑城的时间比挖的时间长;克:挖钛金背包满了矿掉地上没捡) ----
		// 原版(tML 2026.8 IL 核过):Player.Update 每帧 IsVoidVaultEnabled = HasItem(虚空袋),ItemSpace/GetItem 在背包满时会往袋子里塞,
		// 所以身上有袋子、袋子有空时,背包满了捡东西本来就进袋子。卡人的是背包"快满":鱼的手册写着空格少于 5 个就回家存箱,
		// 采集也会因为空格 ≤1 只捡要的东西。这里在背包只剩 BagLowSlots 格时开袋子,按 /stash 的"留在身上"规则把该存的(矿、方块、杂物)存进去;
		// 背包放不下留在地上的,存完回去捡
		const int BagLowSlots = 4;
		const int BagMaxTicks = 60 * 15;
		const int MaxBagOps = 8;
		static bool _toVoid;
		static int _bagCooldown, _bagged, _bagOps;

		static bool TryBag(Player p, bool forFull)
		{
			if (!_toVoid || _bagCooldown > 0 || _bagOps >= MaxBagOps) return false;
			if (forFull ? _fullDrops.Count == 0 : ThrowItems.FreeSlots() > BagLowSlots) return false;
			if (!VoidBag.Has(p) || VoidBag.IsRunning || PetBank.IsRunning) return false;
			_bagOps++;
			if (!VoidBag.Start("deposit", "", 0, "", out string why))
			{
				_bagCooldown = 60 * 60;
				DiagLog.Write($"[harvest] 背包快满,存虚空袋没成:{why}(一分钟内不再试)");
				return false;
			}
			DiagLog.Write($"[harvest] {(forFull ? $"有 {_fullDrops.Count} 件背包放不下留在地上" : $"背包只剩 {ThrowItems.FreeSlots()} 格")},先存进虚空袋");
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			AxisLock.Release(Owner);
			_swinging = false;
			_frames = 0;
			_ph = Ph.Bag;
			return true;
		}

		static void BagDone(Player p)
		{
			if (VoidBag.IsRunning && ++_frames < BagMaxTicks) return;
			if (VoidBag.IsRunning) VoidBag.Close(p);
			int moved = VoidBag.LastMoved;
			_bagged += moved;
			DiagLog.Write($"[harvest] 虚空袋存了 {moved} 格({VoidBag.Outcome} {VoidBag.Reason}),背包空 {ThrowItems.FreeSlots()} 格");
			if (moved > 0)
			{
				// 背包放不下留在地上的,腾出地方了回去捡
				_skippedDrops.ExceptWith(_fullDrops);
				_fullDrops.Clear();
				// 存完还是没腾出几格(剩下的都是留身上的东西):一分钟内别再开,不然每 5 秒开一次袋子
				_bagCooldown = ThrowItems.FreeSlots() > BagLowSlots ? 60 * 5 : 60 * 60;
			}
			else
			{
				// 袋子满了/没东西可存:一分钟内别再开;留在地上的照实在收工时报 inventory_full
				_bagCooldown = 60 * 60;
				_fullDrops.Clear();
			}
			_ph = Ph.Next;
		}

		// ---- 挖完熔锭(11-19 克想要第 5 条:"挖够 N 个就熔成锭")。串的是 /craft 同一个 CraftCoordinator.Craft ----
		const int SmeltRadius = 250;
		const int SmeltWalkMaxTicks = 60 * 120;
		static int _smeltBar, _smeltOre, _smeltPer, _smeltTile;
		static bool _smeltTried;
		static string _smeltNote = "", _smeltReason = "";

		// 找"只要这一种矿、在熔炉类台子上做"的配方(矿 → 锭)
		static void SetupSmelt()
		{
			if (_wantItems == null || _wantItems.Count != 1) { _smeltNote = "按 tile 挖的不知道是什么矿,没熔"; return; }
			int ore = _wantItems.First();
			for (int ri = 0; ri < Recipe.numRecipes; ri++)
			{
				var r = Main.recipe[ri];
				if (r?.createItem == null || r.createItem.IsAir || r.Disabled) continue;
				var req = r.requiredItem.Where(it => it != null && !it.IsAir).ToList();
				if (req.Count != 1 || req[0].type != ore) continue;
				var tiles = r.requiredTile.Where(t => t >= 0).ToList();
				if (tiles.Count != 1 || tiles[0] is not (TileID.Furnaces or TileID.Hellforge or TileID.AdamantiteForge)) continue;
				_smeltOre = ore;
				_smeltBar = r.createItem.type;
				_smeltPer = System.Math.Max(1, req[0].stack);
				_smeltTile = tiles[0];
				return;
			}
			_smeltNote = $"{Lang.GetItemNameValue(ore)} 没有熔炉熔锭的配方,没熔";
		}

		static int CountWithBag(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) n += p.inventory[i].stack;
			if (p.bank4?.item != null)
				foreach (var it in p.bank4.item) if (it != null && !it.IsAir && it.type == type) n += it.stack;
			return n;
		}

		// 返回 true = 去熔炉了(Ph.Smelt),到了熔完再收工;false = 已经熔了或熔不了,_smeltNote 写着
		static bool StartSmelt(string doneReason)
		{
			_smeltTried = true;
			_smeltReason = doneReason;
			var p = Main.LocalPlayer;
			string bar = Lang.GetItemNameValue(_smeltBar), ore = Lang.GetItemNameValue(_smeltOre);
			int have = CountWithBag(p, _smeltOre), n = have / _smeltPer;
			if (n <= 0) { _smeltNote = $"{ore} 只有 {have} 个,不够熔 1 个{bar}(要 {_smeltPer})"; return false; }
			if (_dive || p.wet) { _smeltNote = $"人在水里没熔;身上 {ore}x{have},到熔炉旁 /craft {bar} x{n}"; return false; }
			if (SmeltHere(p, n)) return false;
			var st = StationPlace.FindExisting(p, _smeltTile, SmeltRadius);
			if (st == null)
			{
				_smeltNote = $"{SmeltRadius} 格内没有能熔{bar}的台子({MineTable.TileName(_smeltTile)}),没熔;身上 {ore}x{have},到台子旁 /craft {bar} x{n}";
				return false;
			}
			DiagLog.Write($"[harvest] 熔锭:走去 ({st.Value.x},{st.Value.y}) 的 {st.Value.name}(离 {st.Value.dist} 格)熔 {bar} x{n}");
			RecedingNav.Start(st.Value.x, st.Value.y, RecedingNav.Mode.Pickup, noPlace: true);
			_frames = 0;
			_ph = Ph.Smelt;
			return true;
		}

		// 站在台子旁(原版 AdjTiles 认得到,熔炉/地狱熔炉/精金熔炉互相顶用)就熔。返回 false = 不在台子旁
		static bool SmeltHere(Player p, int n)
		{
			CraftCoordinator.Refresh();
			if (_smeltTile < 0 || _smeltTile >= p.adjTile.Length || !p.adjTile[_smeltTile]) return false;
			int made = n > 0 ? CraftCoordinator.Craft(_smeltBar, n) : 0;
			_smeltNote = made > 0 ? $"熔了 {Lang.GetItemNameValue(_smeltBar)}x{made}" : $"在台子旁边也没熔成({CraftCoordinator.LastStop})";
			DiagLog.Write($"[harvest] 熔锭:{_smeltNote}");
			return true;
		}

		static void SmeltTick(Player p)
		{
			if (RecedingNav.Active && ++_frames < SmeltWalkMaxTicks) return;
			if (RecedingNav.Active) RecedingNav.Stop();
			int n = CountWithBag(p, _smeltOre) / System.Math.Max(1, _smeltPer);
			if (!SmeltHere(p, n)) _smeltNote = $"去熔炉没走到({RecedingNav.LastStop}),没熔";
			FinishItems(_smeltReason);
		}

		static void Swing(Player p)
		{
			// 【挖矿间隙吃生命水晶/魔力水晶/生命果】(11-30 传奇档 bug 21):开挥下一格之前,包里有该吃的就先让手,
			// AutoConsume 拿 Use 锁举起来吃(半秒多),吃完这里再拿锁接着挖。见 AutoConsume.EatBetweenSwings
			if (!_swinging && !_dive)
			{
				if (AutoConsume.Busy) { AxisLock.Release(Owner); return; }
				if (AxisLock.Has(Owner, Ax.Use) && !ItemUseCoordinator.IsActive) AxisLock.Release(Owner);
				if (AutoConsume.EatBetweenSwings(p)) return;
			}
			// 贴身的怪优先。手被战斗拿走就停下,打完接着挥,砍了一半的伤害原版还留着一会儿
			if (Combat.HoldsHand || !AxisLock.Take(Owner, Ax.Use, () => NeedsHand))
			{
				if (ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
				_swinging = false;
				return;
			}
			if (!_swinging)
			{
				int slot = ToolSlot(p, _kind);
				if (slot < 0) { Finish("failed", _kind == Kind.Tree || _useAxe ? "no_axe" : "no_pickaxe"); return; }
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = _target.x, TargetWy = _target.y, Slot = slot, Strict = true, DurationTicks = 0 });
				_swinging = true;
				return;
			}
			if (ItemUseCoordinator.IsActive) return;

			_swinging = false;
			AxisLock.Release(Owner);
			string outcome = ItemUseCoordinator.Outcome;
			if (outcome is "removed" or "target_gone")
			{
				_finished++;
				_failed = 0;
				_hops = 0;
				_frames = _dive ? SettleTicks - DiveSettleTicks : 0;
				_ph = _kind == Kind.Tree || _dive ? Ph.Settle : Ph.Next;
				return;
			}
			DiagLog.Write($"[harvest] ({_target.x},{_target.y}) 没挥掉:{outcome} {ItemUseCoordinator.Reason}");
			_why = $"{outcome} {ItemUseCoordinator.Reason}";
			// 被打退了手够不着,再走一趟。别的原因(镐不够硬、上面压着东西)再挥也一样
			if (ItemUseCoordinator.Reason == "out_of_reach") GoSwing(p);
			// 按物品挖的格事先查过挖得动,零伤害多半是没挥出去:原地再挥一次。
			// 11-08 实测阿比盖尔的花第一次 45 帧零伤害,同一个站位再挖 2 帧就掉了
			else if (_label != null && ItemUseCoordinator.Reason == "tool_weak" && _retried != _target) { _retried = _target; _ph = Ph.Swing; }
			// 【镐力够却零伤害、被诅咒挥不出去:原地再挥】(11-18 联机第四天 bug:钴镐挖秘银被诅咒期间零伤害,报 tool_weak 整片跳过)。
			// ItemUseCoordinator 现在把这两种分出来报 no_damage / cant_use_items,不算镐不够硬;不管是不是按物品挖,每格都再试一次
			else if (ItemUseCoordinator.Reason is "no_damage" or "cant_use_items" && _retried != _target) { _retried = _target; _ph = Ph.Swing; }
			else Skip();
		}

		// 还有掉落物要捡就去捡。东西在手能够到、吸不到的地方,不走过去就白挖了
		// 【挖完不捡】(主播 11-10:"为什么鱼现在不继续建造")。模板盖房清场每挖一格都去捡附近掉落,
		// 走不到的铜币凝胶各试 1 秒多,捡一块泥走了 60 秒把那一步超时了,81 步走了 2 步。清场的东西不值得捡
		static bool _noGather;
		static bool StartGather(Player p)
		{
			if (_noGather) return false;
			if (_hops >= MaxGatherHops) return false;
			_drop = NearestDrop(p);
			if (_drop < 0) return false;
			var it = Main.item[_drop];
			// 【还在飞的先等它落稳】(11-09 直播 #1844/#1846:镰刀割下来的发光蘑菇还在半空,拿那一刻的位置当站位,
			// 垫了 3 格柱子、铺了 5 格桥,到了东西早落到别处)。每件只等一次,到时间还在动(水里慢慢沉)就按它脚下的地面走
			if (!_settledDrops.Contains(_drop) && !it.beingGrabbed && it.velocity.LengthSquared() > 0.25f)
			{
				if (_settlingDrop != _drop) { _settlingDrop = _drop; _frames = 0; }
				_ph = Ph.DropSettle;
				return true;
			}
			_hops++;
			_frames = 0;
			_dropType = it.type;
			_dropAt = it.Center;
			if (Vector2.Distance(p.Center, it.Center) <= GrabPx) { _ph = Ph.GatherWait; return true; }

			int x = (int)(it.Center.X / 16f), y = FloorRow((int)(it.Center.X / 16f), (int)(it.Center.Y / 16f));
			DiagLog.Write($"[harvest] 去捡 {it.Name} ({x},{y})");
			// 树的掉落物在地面上,差几行没关系;矿的掉在岩石缝里,要挖到那一格。
			// 挖的那一片外面、顺手捡的怪物掉落:走到它 2 格内能站的地方就行,不挖不搭
			// (11-06 实测按 Stand/Near 走,东西落在屋里的家具格上,站不进去报 goal_blocked)
			bool loot = !_area.Contains(x, y);
			// 按物品挖:要的东西掉进水里(水晶碎块、明胶水晶常挨着水)就下水去捡,普通寻路停在岸上吸不到
			bool wetGrab = (_wetOk || _wantItems != null && _wantItems.Contains(it.type)) && WetCell(x, y);   // 11-22:砸心那一单(_wetOk)掉进水里的也下水捡
			if (wetGrab) _wentWet = true;
            RecedingNav.Start(x, y, loot ? RecedingNav.Mode.Pickup : _kind == Kind.Tree ? RecedingNav.Mode.Near : RecedingNav.Mode.Stand,
				ignoreWater: _dive || wetGrab, noBuild: loot || (_kind == Kind.Tree && !_treeDig) || _useAxe, noPlace: true);
			_ph = Ph.GatherWalk;
			return true;
		}

		static readonly System.Collections.Generic.HashSet<int> _settledDrops = new();
		static int _settlingDrop = -1;
		const int DropSettleMax = 90;
		const int FloorSearchRows = 40;

		// 这一格往下第一处有东西托着的行(实心块或平台顶上)。本格下面就是地时原样返回;找不到也原样返回
		static int FloorRow(int x, int y)
		{
			for (int row = y; row <= y + FloorSearchRows; row++)
			{
				if (!Predicates.InBounds(x, row + 1)) break;
				var below = Main.tile[x, row + 1];
				if (below.HasTile && !below.IsActuated && (Main.tileSolid[below.TileType] || Main.tileSolidTop[below.TileType])) return row;
			}
			return y;
		}

		static void DropSettle()
		{
			var it = _settlingDrop >= 0 ? Main.item[_settlingDrop] : null;
			bool moving = it != null && it.active && !it.beingGrabbed && it.velocity.LengthSquared() > 0.25f;
			if (moving && ++_frames < DropSettleMax) return;
			if (moving && _settlingDrop >= 0) _settledDrops.Add(_settlingDrop);   // 到时间还在动的才记,下次不再等
			_settlingDrop = -1;
			_ph = Ph.Next;
		}

		static int _dropType;
		static Vector2 _dropAt;

		static void GatherWait(Player p)
		{
			var it = Main.item[_drop];
			// 走过去的路上那件被捡了/没了,原版把这个编号给了别处新掉的东西(11-08 夜里掉的坠落之星在几千格外),
			// 种类或位置对不上就当已经没了,别去追
			if (!it.active || it.type != _dropType || Vector2.Distance(it.Center, _dropAt) > 20 * 16f) { _ph = Ph.Next; return; }
			// 已经在往身上飞就别走。水里飞得慢,20 帧到不了(1101 生命水晶报了没捡到,其实进了包)
			if (++_frames < PullTicks || (it.beingGrabbed && _frames < PullTicks * MaxPullWaits)) return;
			_skippedDrops.Add(_drop);
			_badDropCells.Add(((int)(it.Center.X / 16f), (int)(it.Center.Y / 16f)));
			_why = $"{it.Name} 在 ({(int)(it.Center.X / 16f)},{(int)(it.Center.Y / 16f)}) 走不到 {RecedingNav.LastStop}";
			DiagLog.Write($"[harvest] 没捡到:{_why}");
			_ph = Ph.Next;
		}

		static int NearestDrop(Player p)
		{
			int best = -1;
			float bestDist = float.MaxValue;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it == null || !it.active || _skippedDrops.Contains(i)) continue;
				// 挖的那一片里掉的;再加上身边 LootNearCells 格内怪物掉的(11-05 直播 2.2:挖丛林植物时打下来的毒刺,
				// 自动拾取只在闲着时捡,挖矿脚本一个接一个发,一直没空)。下水那种不加,水里多走一步都费气
				int icx = (int)(it.Center.X / 16f), icy = (int)(it.Center.Y / 16f);
				bool inArea = _area.Contains(icx, icy);
				bool nearLoot = !_dive && LootTag.IsLoot(it) && Vector2.Distance(p.Center, it.Center) <= LootNearCells * 16f;
				if (!inArea && !nearLoot) continue;
				// 【同一个地方走不到的别反复去】(11-19 鱼的日志:(4992,835) 一堆铜币银币,一枚一枚去、一枚一枚"走不到",
				// 原版钱币会合并换编号,按编号记跳过拦不住)。走不到过的那格周围 1 格内的都不去了
				if (_pool != null && NearBadDrop(icx, icy)) continue;
				if (_wantItems != null && !_wantItems.Contains(it.type) && ThrowItems.FreeSlots() <= ReserveSlots && !StacksIntoBag(p, it)) continue;
				if (!LootPickup.Wanted(p, it, out string notWanted))
				{
					_skippedDrops.Add(i);
					// 背包放不下的记下来:按物品挖开着虚空袋时,存完袋子回来捡(11-19 克:挖钛金背包满了矿掉地上)
					if (notWanted == "背包放不下") _fullDrops.Add(i);
					_why = $"{notWanted} {it.Name}";
					DiagLog.Write($"[harvest] {_why}");
					continue;
				}
				float d = Vector2.DistanceSquared(p.Center, it.Center);
				if (d < bestDist) { bestDist = d; best = i; }
			}
			return best;
		}

		// 砍根部才整棵倒。根是树干最底下那格:脚下不是树、头顶还是树,左右贴地的小树根头顶没有树所以不算
		static (int x, int y)? FindTree(Player p)
		{
			int cx = Col(p), feet = FeetRow(p);
			(int x, int y)? best = null;
			int bestDist = int.MaxValue;
			if (_treeList != null)
			{
				// 指定的树:还立着(根那格还是树干)、没跳过的里面挑最近的
				foreach (var r in _treeList)
				{
					if (_skipped.Contains(r) || !Predicates.InBounds(r.x, r.y) || !Main.tile[r.x, r.y].HasTile || !Predicates.IsTreeTrunk(Main.tile[r.x, r.y].TileType)) continue;
					int d = System.Math.Abs(r.x - cx) + System.Math.Abs(r.y - feet);
					if (d < bestDist) { bestDist = d; best = r; }
				}
				return best;
			}
			for (int x = cx - _radius; x <= cx + _radius; x++)
				for (int y = feet + TreeRows; y >= feet - TreeRows; y--)
				{
                    if (!IsRoot(x, y)||!ItemUseCoordinator.TryTreeRoot(x,y,out int rootX,out int rootY)||_skipped.Contains((rootX,rootY))) continue;
					// 【不砍蘑菇树】(11-20 联机第六天 bug 26:地下砍的是蘑菇树,不出木头,接着往地面爬又规划超时)。/chop 是要木头的
					if (Main.tile[rootX, rootY].TileType == TileID.MushroomTrees) continue;
                    int d = System.Math.Abs(rootX - cx) + System.Math.Abs(rootY - feet);
                    if (d < bestDist) { bestDist = d; best = (rootX,rootY); }
				}
			return best;
		}

		static bool IsRoot(int x, int y) =>
			Choppable(x, y) && Choppable(x, y - 1) && !Choppable(x, y + 1) && Predicates.IsGround(x, y + 1);

		static bool Choppable(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return t.HasTile && Predicates.IsTreeTrunk(t.TileType) && Main.tileAxe[t.TileType];
		}

		// 生命水晶不算矿,但一样是拿镐挖、挖完要捡的东西,放这里 tb_mine_vein 走到跟前就能挖
		// 4.9(11-05 直播):黑曜石不在原版 Ore 表里,/mine_vein 对它找不到"矿",马上就结束。黑曜石也是一坨一坨挖的料,算进来
		static bool IsOre(int type) => TileID.Sets.Ore[type] || type == TileID.Heart || type == TileID.Obsidian
			|| type is TileID.Amethyst or TileID.Topaz or TileID.Sapphire or TileID.Emerald or TileID.Ruby or TileID.Diamond;

		static bool IsOreAt(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return t.HasTile && IsOre(t.TileType);
		}

		// 这一格还在不在。挖掉后原地长出别的东西不算
		static bool Present((int x, int y) t)
		{
			if (!Predicates.InBounds(t.x, t.y)) return false;
			var tile = Main.tile[t.x, t.y];
			if (_match != null) return _match(tile);
			// 草/苔藓挖一下变回土/石头(原版 KillTile fail),格子还在(11-23 克 bug 6)
			return tile.HasTile && (tile.TileType == _veinType || _veinType == TileID.Spikes && TrapTile(tile.TileType)
				|| ItemUseCoordinator.HitConverts(_veinType, tile.TileType));
		}

		static (int x, int y)? NearestOre(int cx, int cy, int radius)
		{
			(int x, int y)? best = null;
			int bestDist = int.MaxValue;
			for (int x = cx - radius; x <= cx + radius; x++)
				for (int y = cy - radius; y <= cy + radius; y++)
				{
					if (!IsOreAt(x, y)) continue;
					int d = (x - cx) * (x - cx) + (y - cy) * (y - cy);
					if (d < bestDist) { bestDist = d; best = (x, y); }
				}
			return best;
		}

		// 同一种矿连在一起的全算一坨,斜着挨的也算
		static List<(int x, int y)> Flood((int x, int y) seed)
		{
			int type = Main.tile[seed.x, seed.y].TileType;
			var found = new List<(int x, int y)> { seed };
			var seen = new HashSet<(int, int)> { seed };
			for (int i = 0; i < found.Count && found.Count < MaxVeinTiles; i++)
				for (int dx = -1; dx <= 1; dx++)
					for (int dy = -1; dy <= 1; dy++)
					{
						var next = (found[i].x + dx, found[i].y + dy);
						if (!seen.Add(next) || !Predicates.InBounds(next.Item1, next.Item2)) continue;
						var tile = Main.tile[next.Item1, next.Item2];
						if (tile.HasTile && tile.TileType == type) found.Add(next);
					}
			return found;
		}

		static int Col(Player p) => (int)(p.Center.X / 16f);
		static int FeetRow(Player p) => (int)((p.position.Y + p.height - 1f) / 16f);

		static int Dist2(Player p, (int x, int y) t)
		{
			int dx = t.x - Col(p), dy = t.y - FeetRow(p);
			return dx * dx + dy * dy;
		}

		static bool UnderFeet(Player p, (int x, int y) t) =>
			t.y == FeetRow(p) + 1 && System.Math.Abs(t.x * 16f + 8f - p.Center.X) < p.width;

		// 碰撞箱外扩一像素碰得着的格(和 TouchingTrap 同一个范围)
		static bool TouchesBody(Player p, (int x, int y) t)
		{
			int x0 = (int)((p.position.X - 1f) / 16f), x1 = (int)((p.position.X + p.width + 1f) / 16f);
			int y0 = (int)((p.position.Y - 1f) / 16f), y1 = (int)((p.position.Y + p.height + 1f) / 16f);
			return t.x >= x0 && t.x <= x1 && t.y >= y0 && t.y <= y1;
		}

		public static int HammerSlotOf(Player p) => HammerSlot(p);
		public static string GainedNow => IsRunning ? GainedJson() : _gained;
		// 砸心/炸心那一单的捡掉落可以下水(炸开的坑底常有水,11-22 实测链球、钨子弹落在坑底水里报 no_route)
		public static void AllowWater() { if (IsRunning) _wetOk = true; }

		// 锤子/斧头只在 0~49 里挑(钱、弹药格不会放工具),同力取格号小的
		static int HammerSlot(Player p) => PackScan.Strongest(p, PackScan.Tool.Hammer, 50);

		// 砸祭坛用锤;挖矿用 ClearWay 那套挑镐(它会顾及快捷栏);砍树或点名用斧就挑最好的斧
		static int ToolSlot(Player p, Kind kind) => _useHammer ? HammerSlot(p)
			: kind == Kind.Vein && !_useAxe ? ClearWay.PickSlot(p)
			: PackScan.Strongest(p, PackScan.Tool.Axe, 50);

		static Item Tool(Player p, Kind kind)
		{
			int slot = ToolSlot(p, kind);
			return slot < 0 ? null : p.inventory[slot];
		}

		static Dictionary<int, int> Inventory()
		{
			var counts = new Dictionary<int, int>();
			var p = Main.LocalPlayer;
			if (p == null) return counts;
			foreach (var it in p.inventory.Take(58))
				if (it != null && !it.IsAir) counts[it.type] = counts.GetValueOrDefault(it.type) + it.stack;
			// 虚空袋里的也算(11-19:按物品挖会把挖到的存进虚空袋,只数背包的话"获得"就少了)。开工时也是这样数的,没动过的两边抵掉
			if (p.bank4?.item != null)
				foreach (var it in p.bank4.item)
					if (it != null && !it.IsAir) counts[it.type] = counts.GetValueOrDefault(it.type) + it.stack;
			return counts;
		}

		static int WoodGained(Player p)
		{
			var wood = RecipeGroup.recipeGroups[RecipeGroupID.Wood];
			return Inventory().Where(kv => wood.ContainsItem(kv.Key))
				.Sum(kv => kv.Value - _before.GetValueOrDefault(kv.Key));
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"kind\":\"").Append(_kind == Kind.Tree ? "tree" : _label != null ? "item" : "vein").Append('"');
			// purpose(11-23):graves_auto 复活自动清墓碑 / graves 手动清墓碑 / traps / temple / cactus / pumpkin / spawn_house / template_build /
			// gem_farm / meteor / orb_bomb / treasure / plantera_lure / loot_sweep,都不是就是入口名 tree/tile/vein/pickup/orb/altar/item
			// 停墓碑单子只看 purpose 是不是 graves_auto,别看 kind
			sb.Append(",\"purpose\":\"").Append(Purpose()).Append('"')
			  .Append(",\"auto_graves\":").Append(AutoGraves ? "true" : "false");
			if (_label != null) sb.Append(",\"label\":\"").Append(HttpServerSystem.JsonEscPublic(_label)).Append("\",\"want\":").Append(_want);
			if (_label != null) sb.Append(",\"got\":").Append(Got(Main.LocalPlayer));
			if (_goals != null) sb.Append(",\"targets\":").Append(GoalsJson(Main.LocalPlayer));
			if (MineMulti.Active || MineMulti.Outcome != "idle") sb.Append(",\"multi\":").Append(MineMulti.StatusJson());
			sb
			  .Append(",\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"finished\":").Append(_finished)
			  .Append(",\"left\":").Append(_pool != null ? PoolLeft() : _vein.Count(Present))
			  .Append(",\"skipped\":").Append(_skipped.Count)
			  .Append(",\"nav_banned\":").Append(NavBannedCount())   // 11-21:规划失败还在拉黑的格数
			  .Append(",\"nav_banned_cells\":").Append(NavBannedJson())   // 11-23:是哪几格、还拉黑几秒、为什么(离人近的先报,最多 12 格)
			  .Append(",\"drops_left\":").Append(_skippedDrops.Count)
			  .Append(",\"target\":[").Append(_target.x).Append(',').Append(_target.y).Append(']');
			// 点名挖一格(/mine_tile):那几格现在的真实状态,按 Main.tile 读(11-23 克 bug 6:读 /item_use_status 拿到上一格的 removed)
			if (_purpose == "tile" && _askedCells is { Count: <= 16 } asked)
			{
				sb.Append(",\"cells_now\":[");
				for (int i = 0; i < asked.Count; i++)
				{
					var (vx, vy) = asked[i];
					bool has = Predicates.InBounds(vx, vy) && Main.tile[vx, vy].HasTile;
					sb.Append(i > 0 ? "," : "").Append("{\"at\":[").Append(vx).Append(',').Append(vy).Append("],\"has_tile\":").Append(has ? "true" : "false")
					  .Append(",\"type\":").Append(has ? Main.tile[vx, vy].TileType : -1).Append('}');
				}
				sb.Append("],\"removed\":").Append(asked.Any(Present) ? "false" : "true");
			}
			// 按物品挖的矿脉循环(11-19):第几条矿脉、这条还剩几格、现在的搜索半径、拉黑了几条、存进虚空袋几格、熔锭结果
			if (_pool != null)
				sb.Append(",\"vein\":").Append(_veinNo)
				  .Append(",\"vein_left\":").Append(_vein.Count(t => Present(t) && !_skipped.Contains(t)))
				  .Append(",\"radius\":").Append(_scanR)
				  .Append(",\"max_radius\":").Append(_maxR)
				  .Append(",\"veins_dropped\":").Append(_veinWhy.Count)
				  // 11-23:最近拉黑的几条和原因、这条矿脉在哪个群系、危险群系默认去掉了多少
				  .Append(",\"veins_dropped_why\":[").Append(string.Join(",", _veinWhy.Skip(System.Math.Max(0, _veinWhy.Count - 5)).Select(w => "\"" + HttpServerSystem.JsonEscPublic(w) + "\""))).Append(']')
				  .Append(_danger != null && _vein.Count > 0 ? ",\"vein_biome\":\"" + HttpServerSystem.JsonEscPublic(_danger.Where(_vein[0].x, _vein[0].y)) + "\"" : "")
				  .Append(_danger != null && _danger.Excluded.Count > 0 ? ",\"danger_excluded\":" + _danger.ExcludedJson() : "")
				  // 11-30 传奇档 bug 1:挨着岩浆/机关跳过的矿脉(最近一次扫描/放宽)
				  .Append(_danger != null && _danger.HazardCells > 0 ? ",\"hazard_skipped\":" + _danger.HazardJson() : "")
				  .Append(",\"to_void\":").Append(_toVoid ? "true" : "false")
				  .Append(",\"bagged\":").Append(_bagged)
				  .Append(",\"stall_s\":").Append(_stall / 60);
			if (_smeltBar > 0 || _smeltNote.Length > 0)
				sb.Append(",\"smelt\":\"").Append(HttpServerSystem.JsonEscPublic(_smeltBar > 0 ? Lang.GetItemNameValue(_smeltBar) : "")).Append('"')
				  .Append(",\"smelt_note\":\"").Append(HttpServerSystem.JsonEscPublic(_smeltNote)).Append('"');
			sb
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"')
			  .Append(",\"gained\":").Append(IsRunning ? GainedJson() : _gained);
			return sb.Append('}').ToString();
		}

		static string GainedJson()
		{
			var sb = new StringBuilder("{");
			bool first = true;
			foreach (var (type, count) in Inventory())
			{
				int gained = count - _before.GetValueOrDefault(type);
				if (gained <= 0) continue;
				if (!first) sb.Append(',');
				first = false;
				sb.Append('"').Append(HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(type))).Append("\":").Append(gained);
			}
			return sb.Append('}').ToString();
		}
	}
}
