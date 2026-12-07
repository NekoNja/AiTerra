using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 边走边摆:朝一个方向走到终点列,路上哪个目标进了射程就把对应的东西放上去,不为每个目标停下。
	// 盖房时横穿地板顺手把家具摆到指定列用的。
	//
	// 每个目标 = 世界格 + 物品名。只放一次;放没放上看地图(那格变成了这件东西造的砖),不看挥手结果。
	// 走到终点列、目标全放完才算完。
	public static class WalkPlace
	{
		const int FrameBudget = 1200;
		const int WaitForHand = 90;   // 够得着却迟迟没放上,等这么久就当放不上,别死等

		public struct Target { public int Wx, Wy, Slot, TileType, ItemType; public bool Done; }

		// 盖房后面几步还要用的物品 id:换快捷栏时尽量别把它们挤走。只看本轮目标不够——
		// 摆桌子那轮曾把热键 0 的椅子换到槽 48,结果少了一把(arm 物品32 槽48→热键0 换出=34x3,原本 4 把)
		public static readonly List<int> Protected = new();

		static bool _on;
		static int _goalCol, _dir;
		static readonly List<Target> _list = new();
		static readonly List<(int wx, int wy, string item)> _asked = new();
		static bool _resolved, _armed;
		static int _age, _waited;

		public static string Reason = "";
		public static int PlacedCount { get; private set; }
		public static bool IsRunning => _on;
		public static string Outcome = "idle";   // idle running done timeout no_item incomplete stopped

		// targets:(世界格, 物品名);destCx:停在哪列。方向由起点和终点自己定
		public static bool Start(int destCx, List<(int wx, int wy, string item)> targets, out string why)
		{
			var me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;

			// 【手没收干净前不碰背包】:ResolveSlot 会把鼠标上的东西收回背包,而这里常紧跟着上一个动作(合成/放置)的同一帧;
			// 原版冷却归零那帧会拿手上那格补扣一次,东西扣了却没落地(桌子丢一张、椅子丢一把都是这个窗口)。
			// 所以这里只记名字,到 Tick 里手空了再解析
			_asked.Clear();
			_asked.AddRange(targets);
			_list.Clear();
			_resolved = _armed = false;
			_goalCol = destCx;
			int startCol = ActExecutor.OriginCx(me);
			_dir = destCx >= startCol ? 1 : -1;
			_age = _waited = 0;
			PlacedCount = 0;
			_on = true;
			(Outcome, Reason) = ("running", "");
			DiagLog.Write($"[walkplace] 开工 终点列={destCx} 方向={_dir} 人在列={startCol} 目标{_asked.Count}个(手空了再解析)");
			return true;
		}

		public static void Stop()
		{
			_on = false;
			Outcome = Outcome == "running" ? "stopped" : Outcome;
		}

		// 目标格周围 3x3 的占用图(# 有砖 . 空 ? 界外)。桌子 3 宽 2 高,锚点那格空不代表放得下,脚下支撑要一起看
		static string Neighborhood(int col, int row)
		{
			var map = new StringBuilder(12);
			for (int r = row - 1; r <= row + 1; r++)
			{
				for (int c = col - 1; c <= col + 1; c++)
					map.Append(!Inside(c, r) ? '?' : Main.tile[c, r].HasTile ? '#' : '.');
				map.Append('/');
			}
			return map.ToString();
		}

		static void LogMissing(string tag)
		{
			var me = Main.LocalPlayer;
			string Describe(Target g)
			{
				string cell = !Inside(g.Wx, g.Wy) ? "oob"
					: Main.tile[g.Wx, g.Wy].HasTile ? "占用t" + Main.tile[g.Wx, g.Wy].TileType : "空";
				bool canReach = me != null && Reach.CanPlace(me, g.Wx, g.Wy);
				return $"({g.Wx},{g.Wy})槽{g.Slot} 够得着={canReach} 那格={cell} 周围={Neighborhood(g.Wx, g.Wy)}";
			}
			string missing = string.Join(" ", _list.Where(g => !g.Done).Select(Describe));
			int col = me != null ? ActExecutor.OriginCx(me) : -1, hand = me != null ? me.selectedItem : -1;
			DiagLog.Write($"[walkplace] {tag} 已放 {PlacedCount}/{_list.Count} 没放上:{missing} 人在列={col} 手上槽={hand} 帧={_age}");
		}

		static bool EmptySlot(Item it) => it == null || it.IsAir;

		// 快捷栏全满时挤哪格:本轮和后面都用不着的最好;Protected 的只在别无选择时才动;
		// 本轮还要放的那几种绝不挤(挤了它的槽位就失效)。空格最好,谁都不动
		static int SpareHotbar(Player me, Dictionary<int, int> homeOf)
		{
			int fallback = -1;
			for (int hb = 0; hb < 10; hb++)
			{
				if (homeOf.ContainsValue(hb)) continue;
				Item sitting = me.inventory[hb];
				if (EmptySlot(sitting)) return hb;
				int kind = sitting.type;
				if (_list.Any(g => !g.Done && g.ItemType == kind)) continue;
				if (!Protected.Contains(kind)) return hb;
				if (fallback < 0) fallback = hb;
			}
			return fallback < 0 ? 0 : fallback;
		}

		// 每种物品在快捷栏占一个固定的家(以前每次放都临时换槽,几个目标抢同一格会互相踢掉)。
		// 只在手空闲时调:冷却里换槽会被原版补扣一次
		static void AssignHomes(Player me)
		{
			var homeOf = new Dictionary<int, int>();
			int cursor = 0;   // 找空快捷栏格的指针,跨目标往前推
			for (int n = 0; n < _list.Count; n++)
			{
				Target g = _list[n];
				if (homeOf.TryGetValue(g.ItemType, out int home))
				{
					g.Slot = home;
					_list[n] = g;
					continue;
				}
				home = g.Slot;
				if (home > 9)
				{
					while (cursor < 10 && (homeOf.ContainsValue(cursor) || !EmptySlot(me.inventory[cursor])))
						cursor++;
					// 快捷栏没空格:以前硬挤 0 号,换出去的要是本轮另一种料,它的槽位就指向了别人的格子
					int bag = g.Slot;
					home = cursor < 10 ? cursor : SpareHotbar(me, homeOf);
					Item evicted = me.inventory[home];
					me.inventory[home] = me.inventory[bag];
					me.inventory[bag] = evicted;
					string out_ = EmptySlot(evicted) ? "空" : $"{evicted.type}x{evicted.stack}";
					DiagLog.Write($"[walkplace] 安家 物品{g.ItemType} 槽{bag}→热键{home} 换出={out_}");
				}
				homeOf[g.ItemType] = home;
				g.Slot = home;
				_list[n] = g;
			}
		}

		// 这个目标为什么没放上。占位/支撑/锚点都问 PlaceSpot(它查的是原版的表),这里不硬编尺寸
		static Blocker Diagnose(Player me, Target g)
		{
			int id = g.ItemType;
			if (Predicates.Have(id) < 1) return Blocker.Item(id, 1, "要放但背包没有");
			// 人压着占位得先让开,不然清占位会把自己也算进去
			var body = Predicates.BodyCols(me);
			int feet = ActExecutor.OriginCy(me);
			var size = PlaceSpot.Size(id);
			bool sameCols = g.Wx + size.w > body.left && g.Wx <= body.right;
			bool sameRows = g.Wy >= feet - 2 && g.Wy - size.h < feet;
			BlockKind kind;
			string note;
			if (sameCols && sameRows) (kind, note) = (BlockKind.SelfInWay, "人压着占位");
			else if (!Reach.CanPlace(me, g.Wx, g.Wy)) (kind, note) = (BlockKind.OutOfReach, "够不着");
			// 屋里补支撑用方块
			else if (!PlaceSpot.Check(id, g.Wx, g.Wy, PlaceSpot.Fill.Block, out var spotSays)) return spotSays;
			else (kind, note) = (BlockKind.OutOfReach, "都满足却没放上");
			return new Blocker(kind, g.Wx, g.Wy, note);
		}

		static bool Landed(Target g)
		{
			if (!Inside(g.Wx, g.Wy)) return false;
			Tile cell = Main.tile[g.Wx, g.Wy];
			return cell.HasTile && cell.TileType == g.TileType;
		}

		// 手空了才解析物品名到槽位(Start 那帧动背包会吃掉东西)。没有某件就整趟报 no_item
		static void ResolveAll(Player me)
		{
			foreach (var ask in _asked)
			{
				int at = PlaceAction.ResolveSlot(ask.item);
				if (at < 0)
				{
					(Outcome, Reason) = ("no_item", ask.item);
					_on = false;
					DiagLog.Write($"[walkplace] 背包里没有 {ask.item}");
					return;
				}
				Item found = me.inventory[at];
				var g = new Target { Wx = ask.wx, Wy = ask.wy, Slot = at, ItemType = found.type, TileType = found.createTile };
				_list.Add(g);
			}
			_resolved = true;
			DiagLog.Write("[walkplace] 手空了才解析:" + string.Join(" ", _list.Select(g => $"({g.Wx},{g.Wy})槽{g.Slot}")));
		}

		// 按物品种类认这一格,不认下标:中途别的动作可能把料挪走了。拿错格挥一下,料没少也没放上。
		// 找不到这件了返回 false
		static bool Rehome(Player me, ref Target g)
		{
			Item inHand = me.inventory[g.Slot];
			if (!EmptySlot(inHand) && inHand.type == g.ItemType) return true;
			int now = PlaceAction.FindSlotById(g.ItemType);
			if (now < 0)
			{
				DiagLog.Write($"[walkplace] 物品{g.ItemType} 没了,({g.Wx},{g.Wy}) 放不了");
				return false;
			}
			if (now > 9)
			{
				Item swap = me.inventory[g.Slot];
				me.inventory[g.Slot] = me.inventory[now];
				me.inventory[now] = swap;
			}
			else g.Slot = now;
			DiagLog.Write($"[walkplace] 物品{g.ItemType} 槽位漂了,改用 {g.Slot}");
			return true;
		}

		// 扫一遍目标:落地的记完成;够得着的(这帧还没挥过、手空着)就挥一下。返回"有够得着却还没放上的"
		static bool SweepTargets(Player me)
		{
			bool swung = false, waiting = false;
			for (int n = 0; n < _list.Count; n++)
			{
				Target g = _list[n];
				if (g.Done) continue;
				if (Landed(g))
				{
					g.Done = true;
					_list[n] = g;
					PlacedCount++;
					continue;
				}
				if (!Reach.CanPlace(me, g.Wx, g.Wy)) continue;
				waiting = true;
				if (swung || me.itemTime != 0) continue;
				bool have = Rehome(me, ref g);
				_list[n] = g;
				if (!have) continue;
				me.selectedItem = g.Slot;
				Cursor.AimTile(g.Wx, g.Wy);
				me.controlUseItem = true;
				swung = true;
			}
			return waiting;
		}

		public static void Tick()
		{
			if (!_on) return;
			var me = Main.LocalPlayer;
			if (me is not { active: true })
			{
				(Reason, Outcome) = ("no_player", "timeout");
				_on = false;
				return;
			}

			_age++;
			if (_age > FrameBudget)
			{
				Outcome = "timeout";
				_on = false;
				LogMissing("timeout");
				return;
			}

			// 上一个动作的手还没收:这时换槽,冷却归零那帧原版拿刚换进来的补扣(桌子每次蒸发一张就是这个)
			if (!_armed)
			{
				bool handBusy = me.itemTime > 0 || me.itemAnimation > 0;
				if (handBusy) return;
				if (!_resolved)
				{
					ResolveAll(me);
					return;   // 解析这帧不动手,让背包稳一帧
				}
				AssignHomes(me);
				_armed = true;
			}

			// 放没放上看地图
			bool waiting = SweepTargets(me);

			int col = ActExecutor.OriginCx(me);
			bool arrived = _dir > 0 ? col >= _goalCol : col <= _goalCol;
			if (arrived && _list.TrueForAll(g => g.Done))
			{
				Outcome = "done";
				_on = false;
				DiagLog.Write($"[walkplace] 完成 放上 {PlacedCount}");
				return;
			}

			// 到了终点也要等手:最后一件的射程窗口常和终点重叠,一到就判失败等于没给它机会
			if (!waiting) _waited = 0;
			else if (++_waited <= WaitForHand) return;

			if (!arrived)
			{
				me.controlRight |= _dir > 0;
				me.controlLeft |= _dir <= 0;
				return;
			}

			LogMissing("incomplete");
			// 走到头还有没放上的:先问 Unstick 救不救得了(没料去合、够不着走过去、被占就挖)。
			// 以前直接 incomplete,上层只能整个盖房失败,而缺一张桌子明明能补。只问第一个没放上的
			int first = _list.FindIndex(g => !g.Done && !Landed(g));
			if (first >= 0 && Unstick.Handle("walkplace", Diagnose(me, _list[first])))
			{
				_age = _waited = 0;
				return;
			}
			Outcome = "incomplete";
			_on = false;
		}

		public static string StatusJson()
		{
			var me = Main.LocalPlayer;
			var j = new StringBuilder();
			j.Append($"{{\"outcome\":\"{Outcome}\",\"running\":{(_on ? "true" : "false")}");
			j.Append($",\"placed\":{PlacedCount},\"targets\":{_list.Count},\"reason\":\"{Reason}\",\"cells\":[");
			j.AppendJoin(',', _list.Select(g => $"{{\"at\":[{g.Wx},{g.Wy}],\"done\":{(g.Done ? "true" : "false")}}}"));
			j.Append(']');
			if (me != null) j.Append($",\"origin\":[{ActExecutor.OriginCx(me)},{ActExecutor.OriginCy(me)}]");
			return j.Append('}').ToString();
		}

		static bool Inside(int col, int row) => (uint)col < (uint)Main.maxTilesX && (uint)row < (uint)Main.maxTilesY;
	}
}
