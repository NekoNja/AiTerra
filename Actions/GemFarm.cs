using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 宝石农场的种、收、看(11-08,方案见 docs/GEM_FARM.md)。农场本身是 Arena 建的一种场地(100×18,最下面一排石头)。
	// 位置:地面那行往上一格是树苗下面那格,每 4 格一个(左边 +2 起),中线绳 ±2 格内不种(绳会挡住 5 格宽的生长范围)。
	// 原版规则(IL 核过):脚下石头、左右至少一格石头;苗下面那格没有人造墙;苗和左右没有液体;往上 16 行、左右各 2 格没别的东西
	//   plant   空位种满。宝石果优先用指定的那种,没指定挑最值钱的;没有就拿宝石 + 橡实现合(徒手合)
	//   harvest 只砍农场里长成的宝石树(Harvest.StartChopAt),捡完掉落再 plant
	public static class GemFarm
	{
		// 宝石果、对应宝石、名字,按值钱从高到低
		static readonly (int seed, int gem, string name)[] Seeds =
		{
			(ItemID.GemTreeDiamondSeed, ItemID.Diamond, "钻石"),
			(ItemID.GemTreeAmberSeed, ItemID.Amber, "琥珀"),
			(ItemID.GemTreeRubySeed, ItemID.Ruby, "红玉"),
			(ItemID.GemTreeEmeraldSeed, ItemID.Emerald, "翡翠"),
			(ItemID.GemTreeSapphireSeed, ItemID.Sapphire, "蓝玉"),
			(ItemID.GemTreeTopazSeed, ItemID.Topaz, "黄玉"),
			(ItemID.GemTreeAmethystSeed, ItemID.Amethyst, "紫晶"),
		};

		static string TreeName(int tileType) => tileType switch
		{
			TileID.TreeTopaz => "黄玉", TileID.TreeAmethyst => "紫晶", TileID.TreeSapphire => "蓝玉", TileID.TreeEmerald => "翡翠",
			TileID.TreeRuby => "红玉", TileID.TreeDiamond => "钻石", TileID.TreeAmber => "琥珀", _ => "?",
		};

		// ---------- 位置和状态 ----------

		public static List<int> Cols(Blueprint b)
		{
			var cols = new List<int>();
			for (int x = b.Left + 2; x <= b.Right - 2; x += 4)
				if (System.Math.Abs(x - b.X) > 2) cols.Add(x);
			return cols;
		}

		public static int SaplingRow(Blueprint b) => b.Bottom - 1;

		public enum St { Empty, Sapling, Tree, Blocked }

		// 这一格现在是什么;空的再看种下去长不长得了
		public static St State(Blueprint b, int x, out string why)
		{
			why = "";
			int y = SaplingRow(b);
			var t = Main.tile[x, y];
			if (t.HasTile)
			{
				if (t.TileType == TileID.GemSaplings) return St.Sapling;
				if (t.TileType >= TileID.TreeTopaz && t.TileType <= TileID.TreeAmber) { why = TreeName(t.TileType); return St.Tree; }
				why = $"占着(tile {t.TileType})";
				return St.Blocked;
			}
			if (!Arena.StoneFloor(x, b.Bottom)) { why = "脚下不是整块石头"; return St.Blocked; }
			if (!Arena.StoneFloor(x - 1, b.Bottom) && !Arena.StoneFloor(x + 1, b.Bottom)) { why = "左右地面都不是石头"; return St.Blocked; }
			for (int dx = -1; dx <= 1; dx++)
				if (Main.tile[x + dx, y].LiquidAmount > 0) { why = "有液体"; return St.Blocked; }
			if (!WorldGen.GemTreeWallTest(Main.tile[x, y].WallType)) { why = $"背后的墙原版不认({WallName(Main.tile[x, y].WallType)})"; return St.Blocked; }
			// 原版 EmptyTileCheck(x-2, x+2, 地面-(树高+4), 地面-1):树高最多 12,查到地面往上 16 行(B-16..B-1)。
			// 最上面那行(B-17)不查,宝石农场的火把就插在那一行
			for (int yy = b.Bottom - 1; yy >= b.Bottom - 16; yy--)
				for (int xx = x - 2; xx <= x + 2; xx++)
					if (Predicates.InBounds(xx, yy) && Main.tile[xx, yy].HasTile && !Arena.IsGemCrop(Main.tile[xx, yy].TileType))
					{ why = $"上面({xx},{yy})有东西挡着"; return St.Blocked; }
			return St.Empty;
		}

		static string WallName(int w) => WallID.Search.TryGetName(w, out string n) ? n : w.ToString();

		// 苗下面那格的墙:原版只认没墙、栅栏和几种天然墙(土墙 2、洞穴墙 54~59/61/185、196~199、208~215)。
		// 人放的墙不行,山洞里常见的 CaveWall(170/171)也不行(11-08 测试选址 23 个位置有 5 个是它)。
		// 天然墙原版要旁边露出空墙格才锤得动,整面墙中间锤不掉,所以这里只报,不自动锤
		public static string WallWarn(Blueprint b)
		{
			var bad = new List<string>();
			foreach (int x in Cols(b))
			{
				int w = Main.tile[x, SaplingRow(b)].WallType;
				if (!WorldGen.GemTreeWallTest(w)) bad.Add($"{x}({WallName(w)})");
			}
			return bad.Count == 0 ? "" : $"{bad.Count} 个位置背后是原版不认的墙,种不了:{string.Join("、", bad.Take(8))}{(bad.Count > 8 ? "…" : "")}。不想少种就换个位置";
		}

		static int Count(Player p, int id)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false } it && it.type == id) n += it.stack;
			return n;
		}

		public static Blueprint Find(string name)
		{
			var p = Main.LocalPlayer;
			var farms = Blueprints.Of(Blueprints.GemFarm).ToList();
			if (!string.IsNullOrEmpty(name)) return farms.FirstOrDefault(b => Arena.Name(b) == name || Arena.Name(b).Contains(name));
			if (p == null) return farms.FirstOrDefault();
			return farms.OrderBy(b => System.Math.Abs(b.StandX - Predicates.PillarCol(p)) + System.Math.Abs(b.StandY - ActExecutor.OriginCy(p))).FirstOrDefault();
		}

		static string J(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		public static string FarmJson(Blueprint b)
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder("{\"ok\":true,\"name\":\"").Append(J(Arena.Name(b))).Append("\",\"finished\":").Append(b.Finished ? "true" : "false")
				.Append(",\"rect\":[").Append(b.Left).Append(',').Append(b.Top).Append(',').Append(b.Right).Append(',').Append(b.Bottom).Append(']')
				.Append(",\"stand\":[").Append(b.StandX).Append(',').Append(b.StandY).Append(']');
			int empty = 0, sap = 0, tree = 0, blocked = 0;
			var trees = new Dictionary<string, int>();
			var blocks = new List<string>();
			foreach (int x in Cols(b))
			{
				switch (State(b, x, out string why))
				{
					case St.Empty: empty++; break;
					case St.Sapling: sap++; break;
					case St.Tree: tree++; trees[why] = trees.GetValueOrDefault(why) + 1; break;
					default: blocked++; if (blocks.Count < 8) blocks.Add($"{x}:{why}"); break;
				}
			}
			sb.Append(",\"sites\":").Append(Cols(b).Count).Append(",\"empty\":").Append(empty).Append(",\"saplings\":").Append(sap)
			  .Append(",\"trees\":").Append(tree).Append(",\"blocked\":").Append(blocked)
			  .Append(",\"tree_kinds\":{").Append(string.Join(",", trees.Select(kv => $"\"{J(kv.Key)}\":{kv.Value}"))).Append('}')
			  .Append(",\"blocked_why\":[").Append(string.Join(",", blocks.Select(s => $"\"{J(s)}\""))).Append(']');
			if (p != null)
			{
				sb.Append(",\"bag\":{");
				var parts = new List<string>();
				foreach (var (seed, gem, name) in Seeds)
				{
					int s = Count(p, seed), g = Count(p, gem);
					if (s > 0) parts.Add($"\"{name}宝石果\":{s}");
					if (g > 0) parts.Add($"\"{name}\":{g}");
				}
				int acorn = Count(p, ItemID.Acorn);
				if (acorn > 0) parts.Add($"\"橡实\":{acorn}");
				sb.Append(string.Join(",", parts)).Append('}');
			}
			return sb.Append('}').ToString();
		}

		// ---------- 种 / 收 ----------

		enum Ph { Idle, Harvest, Next, Walk, Place, Reclaim, Done }

		// 现合宝石果时背包满,CraftCoordinator 会先把两样东西扔到地上(ThrowItems),要调用方捡回来。
		// 11-08 测试扔了荧光棒和机械蠕虫,种完人走了,东西留在农场地上。收工前先去捡
		static string _endOutcome, _endReason;
		static int _reclaims;
		const int MaxReclaims = 6;

		static void FinishOrReclaim(string outcome, string reason)
		{
			if (ThrowItems.AnyOnGround(out _, out _))
			{
				_endOutcome = outcome; _endReason = reason; _reclaims = 0; _wait = 0;
				_ph = Ph.Reclaim;
				Note("合宝石果时扔了东西,先去捡回来");
				return;
			}
			Finish(outcome, reason);
		}

		static void ReclaimTick(Player p)
		{
			if (RecedingNav.Active) return;
			if (_wait > 0) { _wait--; return; }
			if (!ThrowItems.AnyOnGround(out int wx, out int wy) || ++_reclaims > MaxReclaims)
			{
				if (ThrowItems.AnyOnGround(out wx, out wy)) Note($"({wx},{wy}) 扔出去的东西捡不回来,留在地上了");
				ThrowItems.Forget();
				Finish(_endOutcome, _endReason);
				return;
			}
			if (System.Math.Abs(Predicates.PillarCol(p) - wx) <= 2 && System.Math.Abs(ActExecutor.OriginCy(p) - wy) <= 3) { _wait = 30; return; }   // 够近了,等原版吸过来
			RecedingNav.Start(wx, wy, RecedingNav.Mode.Pickup, noBuild: true);
		}
		static Ph _ph = Ph.Idle;
		static Blueprint _b;
		static int _gemPref = -1;   // Seeds 下标,-1 = 挑最值钱的
		static int _x, _walks, _planted, _harvested, _wait, _dropsLeft;
		static readonly HashSet<int> _skipCols = new();
		static readonly List<string> _notes = new();
		static string _harvestGained = "{}";
		const int MaxWalks = 2;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;

		static void Note(string s)
		{
			DiagLog.Write("[gem_farm] " + s);
			_notes.Add(s);
			if (_notes.Count > 20) _notes.RemoveAt(0);
		}

		public static int GemIndex(string gem)
		{
			if (string.IsNullOrEmpty(gem)) return -1;
			for (int i = 0; i < Seeds.Length; i++) if (gem.Contains(Seeds[i].name)) return i;
			return -2;
		}

		public static bool Start(Blueprint b, string gem, bool harvest, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (b == null) { why = "no_farm: 还没有宝石农场,先 tb_gem_farm build"; return false; }
			if (!b.Finished) { why = $"not_finished: {Arena.Name(b)} 还没建完,tb_gem_farm build 接着建"; return false; }
			if (IsRunning) { why = "busy: 上一单还在做,/gem_farm_stop 停掉再发"; return false; }
			int gi = GemIndex(gem);
			if (gi == -2) { why = $"认不出宝石「{gem}」,写 钻石/琥珀/红玉/翡翠/蓝玉/黄玉/紫晶"; return false; }
			_b = b; _gemPref = gi; _planted = _harvested = _dropsLeft = 0; _walks = _wait = 0; _skipCols.Clear(); _notes.Clear(); _harvestGained = "{}";
			Outcome = "running"; Reason = "";
			if (harvest)
			{
				var roots = Cols(b).Where(x => State(b, x, out _) == St.Tree).Select(x => (x, SaplingRow(b))).ToList();
				if (roots.Count > 0)
				{
					var area = new Rectangle(b.Left - 2, b.Top - 2, b.Right - b.Left + 5, b.Bottom - b.Top + 4);
					if (!Harvest.StartChopAt(roots, area, out string hw)) { why = "砍不了:" + hw; Outcome = "failed"; Reason = why; _ph = Ph.Done; return false; }
					Note($"收 {roots.Count} 棵长成的树");
					_ph = Ph.Harvest;
					return true;
				}
				Note("没有长成的树,直接补种");
			}
			_ph = Ph.Next;
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Harvest) Harvest.Stop(why);
			if (_ph is Ph.Walk or Ph.Reclaim && RecedingNav.Active) RecedingNav.Stop();
			if (_ph == Ph.Place && ItemUseCoordinator.IsActive) ItemUseCoordinator.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done;
			Outcome = outcome;
			Reason = reason;
			Note($"结束 {outcome} {reason} 收{_harvested} 种{_planted}");
		}

		// 种哪一种:指定的那种优先;没指定挑身上最值钱的宝石果;一颗都没有就拿宝石 + 橡实合
		static int SeedSlot(Player p, out string why)
		{
			why = "";
			var order = _gemPref >= 0 ? new[] { Seeds[_gemPref] } : Seeds;
			foreach (var s in order)
			{
				int slot = PlaceAction.FindSlotById(s.seed);
				if (slot >= 0) return slot;
			}
			int acorn = Count(p, ItemID.Acorn);
			foreach (var s in order)
			{
				int gems = Count(p, s.gem);
				if (gems <= 0 || acorn <= 0) continue;
				int want = System.Math.Min(System.Math.Min(gems, acorn), Cols(_b).Count);
				int made = CraftCoordinator.Craft(s.seed, want);
				Note($"拿{s.name} + 橡实合宝石果 x{want}:{(PlaceAction.FindSlotById(s.seed) >= 0 ? $"合好了 {made} 个,在槽{PlaceAction.FindSlotById(s.seed)}" : "没合出来 " + CraftCoordinator.LastStop)}");
				_lastSeeds = SeedTotal(p);
				int slot = PlaceAction.FindSlotById(s.seed);
				if (slot >= 0) return slot;
			}
			why = _gemPref >= 0
				? $"没有{Seeds[_gemPref].name}宝石果,也没有{Seeds[_gemPref].name} + 橡实(有{Count(p, Seeds[_gemPref].gem)}颗宝石、{acorn}个橡实)"
				: $"没有宝石果,也凑不出宝石 + 橡实(橡实{acorn}个)";
			return -1;
		}

		static int SeedTotal(Player p) => Seeds.Sum(s => Count(p, s.seed)) + (Main.mouseItem is { IsAir: false } m && Seeds.Any(s => s.seed == m.type) ? m.stack : 0);
		static int _lastSeeds = -1;

		public static void Tick()
		{
			if (!IsRunning) { _lastSeeds = -1; return; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }

			// 查 11-08 现合的宝石果凭空少一个:不在"放下"这一步时宝石果变少,记下当时手上和谁在跑
			int seeds = SeedTotal(p);
			if (_lastSeeds >= 0 && seeds < _lastSeeds && _ph != Ph.Place)
				Note($"宝石果少了 {_lastSeeds}→{seeds}(阶段{_ph}) 手上槽{p.selectedItem} {p.HeldItem?.Name} 动画{p.itemAnimation} 按{p.controlUseItem}"
					+ $" 鼠标{Main.mouseItem?.Name} 光标({Player.tileTargetX},{Player.tileTargetY}) item_use={ItemUseCoordinator.IsActive}/{ItemUseCoordinator.Outcome}"
					+ $" 战斗={Combat.HoldsHand} 寻路={RecedingNav.Active}");
			_lastSeeds = seeds;

			switch (_ph)
			{
				case Ph.Harvest:
					if (Harvest.IsRunning) return;
					_harvestGained = Harvest.StatusJson();
					_harvested = Harvest.Finished;
					_dropsLeft = Harvest.DropsLeft;
					if (Harvest.Outcome == "stopped") { Finish("stopped", "收的时候被叫停:" + Harvest.Reason); return; }
					Note($"收完 {Harvest.Outcome} {Harvest.Reason} 砍了{_harvested}棵{(_dropsLeft > 0 ? $",{_dropsLeft} 件没捡到" : "")},接着补种");
					_ph = Ph.Next;
					return;

				case Ph.Next:
				{
					int px = Predicates.PillarCol(p);
					var empty = Cols(_b).Where(x => !_skipCols.Contains(x) && State(_b, x, out _) == St.Empty).OrderBy(x => System.Math.Abs(x - px)).ToList();
					if (empty.Count == 0)
					{
						FinishOrReclaim("done", _skipCols.Count > 0 ? $"{_skipCols.Count} 个位置没种上(见 notes)" : "");
						return;
					}
					int slot = SeedSlot(p, out string why);
					if (slot < 0) { FinishOrReclaim(_planted > 0 || _harvested > 0 ? "done" : "failed", "宝石果用完了:" + why); return; }
					_x = empty[0];
					_walks = 0;
					GoPlant(p, slot);
					return;
				}

				case Ph.Walk:
				{
					if (RecedingNav.Active) return;
					int slot = SeedSlot(p, out string why);
					if (slot < 0) { FinishOrReclaim(_planted > 0 ? "done" : "failed", "宝石果用完了:" + why); return; }
					GoPlant(p, slot);
					return;
				}

				case Ph.Reclaim:
					ReclaimTick(p);
					return;

				case Ph.Place:
				{
					if (ItemUseCoordinator.IsActive)
					{
						// 怪贴身战斗要手:先停,打完再种
						if (Combat.HoldsHand) { ItemUseCoordinator.Stop(); _ph = Ph.Next; }
						return;
					}
					string o = ItemUseCoordinator.Outcome;
					if (o is "placed" or "already_there") { _planted++; _ph = Ph.Next; return; }
					_skipCols.Add(_x);
					Note($"({_x},{SaplingRow(_b)}) 没种上:{o} {ItemUseCoordinator.Reason}");
					_ph = Ph.Next;
					return;
				}
			}
		}

		static void GoPlant(Player p, int slot)
		{
			int y = SaplingRow(_b);
			var item = p.inventory[slot];
			if (Reach.CanPlaceWith(p, _x, y, item))
			{
				Note($"种 ({_x},{y}) 用 {item.Name} 槽{slot} 有{item.stack}");
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = _x, TargetWy = y, Slot = slot, Strict = false });
				_ph = Ph.Place;
				return;
			}
			if (++_walks > MaxWalks)
			{
				_skipCols.Add(_x);
				Note($"({_x},{y}) 走不到够得着的地方:{RecedingNav.LastStop} {RecedingNav.LastDetail}");
				_ph = Ph.Next;
				return;
			}
			// 站到苗旁边两格的地面上(农场地面,一路平地)。贴着站身子会压到那一格
			RecedingNav.Start(_x + (Predicates.PillarCol(p) < _x ? -2 : 2), y, RecedingNav.Mode.Stand, noBuild: true);
			_ph = Ph.Walk;
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder("{\"outcome\":\"").Append(Outcome).Append("\",\"done\":").Append(Outcome == "done" ? "true" : "false")
				.Append(",\"running\":").Append(IsRunning ? "true" : "false").Append(",\"phase\":\"").Append(_ph).Append('"')
				.Append(",\"harvested\":").Append(_harvested).Append(",\"planted\":").Append(_planted)
				.Append(",\"skipped\":").Append(_skipCols.Count).Append(",\"drops_left\":").Append(_dropsLeft)
				.Append(",\"reason\":\"").Append(J(Reason)).Append('"')
				.Append(",\"harvest\":").Append(_ph == Ph.Harvest ? Harvest.StatusJson() : _harvestGained);
			if (_b != null) sb.Append(",\"farm\":").Append(FarmJson(_b));
			sb.Append(",\"notes\":[").Append(string.Join(",", _notes.Select(n => $"\"{J(n)}\""))).Append("]}");
			return sb.ToString();
		}
	}
}
