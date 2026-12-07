using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【放制作台】(11-06 主播):工作台、熔炉、书架、水晶球、水瓶、铁砧、秘银砧、猪猪存钱罐这类。
	//   1. 先看 200 格内有没有已经放好的同一种(地狱熔炉也算熔炉,秘银砧也算铁砧):有就不放,告诉调用方在哪,别重复放
	//   2. 没有:先找站着够得着的空位,没有就在附近 SearchCells 格内找放得下的(PlaceSpot 问原版能不能放),交 PlaceAnywhere 走过去放
	//   3. 放完核对那一格真是这张台子(以前 PlaceAnywhere 见格子被占就报 done,4.6:没放上也报 done)
	//   4. 没放成要说清楚:期间被战斗抢了手、在抓虫、在捡掉落、被叫停,都记下来,方便判断
	// 换位置最多 MaxSpots 次
	public static class StationPlace
	{
		const int SearchCells = 25, SearchRows = 8, MaxSpots = 3;
		// 【离人近的先找,一圈圈放大】(11-23 联机第八天 克 bug 7:"选的位置离人 250 格" —— 日志里人当时就在 3361 打史莱姆,
		// 调用方以为人在家;熔炉也被放到坡下十几格外)。先找 10 格内、再 18、再 25;回包写放的位置离人几格、人在哪。
		// 要放在别处(比如家里)给 near:[x,y],以那一格为中心找,PlaceAnywhere 自己走过去
		static readonly (int cols, int rows)[] Rings = { (10, 5), (18, 8), (SearchCells, SearchRows) };
		static (int x, int y)? _near;
		static int _fromX, _fromY;
		public const int ExistRadius = 200;

		enum Ph { Idle, Walk, Placing, Done }
		static Ph _ph = Ph.Idle;
		// near 离人 WalkFirst 格以上:先寻路走到那附近(PlaceAnywhere 只会就近挪,走不了几十格),限时 60 秒 + 每格 0.25 秒
		const int WalkFirst = 12;
		static int _walkTicks, _walkCap;
		static string _walkNote = "";
		static string _item = "";
		static int _itemId, _tile, _x, _y, _spots;
		static readonly HashSet<(int, int)> _triedSpots = new();
		static readonly Dictionary<string, int> _interrupts = new();

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Placing or Ph.Walk;

		// 存东西的家具也算(存钱罐、保险箱、护卫熔炉):主播点名的
		// 晶塔(11-06)也走这套"找位置走过去放、放完核对"。晶塔是一种方块不同样式,200 格内查重会把别的晶塔当成同一种,
		// 所以晶塔不查重,同种只能有一座由 /pylon_place 先查(Pylons.Existing)
		static readonly HashSet<int> StorageTiles = new() { TileID.PiggyBank, TileID.Safes, TileID.DefendersForge, TileID.TeleportationPylon };
		static HashSet<int> _stations;

		// 这件东西放下去是不是一张制作台(任何配方要求的台子),tile 是它放出来的方块种类
		public static bool IsStation(int itemId, out int tile)
		{
			var probe = new Item();
			probe.SetDefaults(itemId);
			tile = probe.createTile;
			if (tile < 0) return false;
			if (_stations == null)
			{
				_stations = new HashSet<int>(StorageTiles);
				for (int i = 0; i < Recipe.numRecipes; i++)
				{
					var r = Main.recipe[i];
					if (r?.requiredTile == null) continue;
					foreach (int t in r.requiredTile) if (t >= 0) _stations.Add(t);
				}
			}
			return _stations.Contains(tile);
		}

		// placed 这种方块能不能顶 wanted 用(原版 Player.AdjTiles 里写死的那几对)
		internal static bool CountsAs(int placed, int wanted) =>
			placed == wanted
			|| wanted == TileID.Furnaces && placed is TileID.Hellforge or TileID.AdamantiteForge
			|| wanted == TileID.Hellforge && placed == TileID.AdamantiteForge
			|| wanted == TileID.Anvils && placed == TileID.MythrilAnvil
			|| wanted == TileID.WorkBenches && placed == TileID.HeavyWorkBench
			|| wanted == TileID.Bottles && placed == TileID.AlchemyTable;

		// radius 格内最近的一张(能顶用的也算)。没有返回 null
		public static (int x, int y, int dist, string name)? FindExisting(Player p, int tile, int radius)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			(int x, int y, int dist, string name)? best = null;
			int x0 = System.Math.Max(0, cx - radius), x1 = System.Math.Min(Main.maxTilesX - 1, cx + radius);
			int y0 = System.Math.Max(0, cy - radius), y1 = System.Math.Min(Main.maxTilesY - 1, cy + radius);
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || !CountsAs(t.TileType, tile)) continue;
					int d = System.Math.Abs(x - cx) + System.Math.Abs(y - cy);
					if (best == null || d < best.Value.dist)
						best = (x, y, d, TileID.Search.ContainsId(t.TileType) ? TileID.Search.GetName(t.TileType) : t.TileType.ToString());
				}
			return best;
		}

		// 铁砧可以买(商人卖,50 银币),不一定要做
		public static string Hint(int itemId) =>
			itemId is ItemID.IronAnvil or ItemID.LeadAnvil ? "铁砧可以从商人那里买(50 银币),不一定要自己做;铅砧和铁砧一样用" : "";

		public static bool Start(string item, bool force, int radius, out string why, out string json, (int x, int y)? near = null)
		{
			why = ""; json = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning || PlaceAnywhere.IsRunning) { why = "busy"; return false; }
			int slot = PlaceAction.ResolveSlot(item);
			if (slot < 0)
			{
				int want = HttpServerSystem.ResolveItemNamePublic(item);
				string hint = want > 0 ? Hint(want) : "";
				why = "no_item" + (hint.Length > 0 ? ":" + hint : "");
				return false;
			}
			_itemId = p.inventory[slot].type;
			if (!IsStation(_itemId, out _tile)) { why = "not_a_station"; return false; }
			if (!force && _tile != TileID.TeleportationPylon && FindExisting(p, _tile, radius <= 0 ? ExistRadius : radius) is { } have)
			{
				why = "station_exists";
				json = $"\"at\":[{have.x},{have.y}],\"dist\":{have.dist},\"tile\":\"{HttpServerSystem.JsonEscPublic(have.name)}\",\"note\":\"附近已经有了,走过去用;真要再放一个加 force:true\"";
				return false;
			}
			_item = item;
			_near = near;
			_fromX = ActExecutor.OriginCx(p); _fromY = ActExecutor.OriginCy(p);
			_spots = 0;
			_triedSpots.Clear();
			_interrupts.Clear();
			Outcome = "running"; Reason = "";
			_walkNote = "";
			if (_near is { } wn && Dist(wn.x, wn.y) > WalkFirst)
			{
				_ph = Ph.Walk;
				_walkTicks = 0;
				_walkCap = 3600 + Dist(wn.x, wn.y) * 15;
				RecedingNav.Start(wn.x, wn.y, RecedingNav.Mode.Near, resumable: true);
				DiagLog.Write($"[station] near ({wn.x},{wn.y}) 离人 {Dist(wn.x, wn.y)} 格,先走过去再找位置");
				json = $"\"walking_to\":[{wn.x},{wn.y}],\"player\":[{_fromX},{_fromY}],\"dist\":{Dist(wn.x, wn.y)}";
				return true;
			}
			if (!NextSpot(p, out why)) { Outcome = "failed"; Reason = why; return false; }
			json = $"\"world\":[{_x},{_y}],\"player\":[{_fromX},{_fromY}],\"dist\":{Dist(_x, _y)}" + (_near is { } nn ? $",\"near\":[{nn.x},{nn.y}]" : "");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk) RecedingNav.Stop();
			PlaceAnywhere.Stop();
			Finish("stopped", why);
		}

		// 走到 near 附近:到了(或超时/走不到)就在那一带找位置;人离 near 还远就照实写进说明
		static void Walked(Player p)
		{
			if (RecedingNav.Active && ++_walkTicks <= _walkCap) return;
			if (RecedingNav.Active) RecedingNav.Stop();
			var (nx, ny) = _near.Value;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			int left = System.Math.Max(System.Math.Abs(cx - nx), System.Math.Abs(cy - ny));
			_fromX = cx; _fromY = cy;   // dist 从这里量:放之前人站的那格
			_walkNote = left <= WalkFirst ? $"走到了 near 附近(离 {left} 格)" : $"没走到 near:人停在({cx},{cy}),离 near {left} 格({(_walkTicks > _walkCap ? "超时" : RecedingNav.LastStop)})";
			DiagLog.Write($"[station] {_walkNote}");
			if (!NextSpot(p, out string why)) Finish("failed", why + ";" + _walkNote);
		}

		// 挑下一个位置交给 PlaceAnywhere。站着够得着的优先,其次附近放得下的,近的先
		static bool NextSpot(Player p, out string why)
		{
			why = "";
			string last = "";
			while (true)
			{
				if (++_spots > MaxSpots) { why = $"换了 {MaxSpots} 个位置都没放成" + (last.Length > 0 ? ",最后一个:" + last : ""); return false; }
				if (!FindSpot(p, out _x, out _y)) { why = (_near is { } c ? $"({c.x},{c.y})" : "人") + $"附近 {SearchCells} 格内没有放得下的地方" + (last.Length > 0 ? ",上一个:" + last : ""); return false; }
				_triedSpots.Add((_x, _y));
				SnapNear();
				if (PlaceAnywhere.Start(_item, _x, _y, out why)) break;
				// 当场就不行(那一格被占了之类):直接换下一个,别整个放弃
				DiagLog.Write($"[station] ({_x},{_y}) 开不了工:{why},换个位置");
				last = why;
			}
			_ph = Ph.Placing;
			DiagLog.Write($"[station] 放 {_item} 在 ({_x},{_y}) 第 {_spots} 个位置,离人 {Dist(_x, _y)} 格" + (_near is { } nc ? $"(按 near ({nc.x},{nc.y}) 找)" : ""));
			return true;
		}

		static bool FindSpot(Player p, out int bx, out int by)
		{
			bx = by = 0;
			// 以人(或 near 给的那格)为中心,一圈圈放大;每一圈里站着就够得着的优先,其余按远近
			int cx = _near?.x ?? ActExecutor.OriginCx(p), cy = _near?.y ?? ActExecutor.OriginCy(p);
			foreach (var (cols, rows) in Rings)
			{
				(int x, int y)? best = null;
				int bestD = int.MaxValue;
				for (int dx = -cols; dx <= cols; dx++)
					for (int dy = -rows; dy <= rows; dy++)
					{
						int x = cx + dx, y = cy + dy;
						if (!Predicates.InBounds(x, y) || _triedSpots.Contains((x, y))) continue;
						if (!PlaceSpot.Check(_itemId, x, y, PlaceSpot.Fill.Block, out _)) continue;
						// 原点格有砍不掉的东西(碎石堆 187 之类)PlaceAnywhere 开工就拒,三次机会全耗在这上面(11-23 测 near)
						if (Main.tile[x, y].HasTile && !Main.tileCut[Main.tile[x, y].TileType]) continue;
						// 不放在人身子里,也不把门口、自己头顶堵住:够得着的不用走,优先;其余按远近,上下差的算两倍
						if (Predicates.BodyOverlaps(p, x, y)) continue;
						// 11-25 克 14:山铜砧被放进家里地下室,比人站的地面低 6 行,站在地面上合不到(鱼合蜘蛛套卡了十分钟)。
						// 台子旁边得有能站、站了就在合成范围里的地方;和人现在这层(脚下那行)能站的优先,要下坑/上台阶才够得着的往后排
						var stand = CraftCoordinator.StandSpot(x, y, 4, 3, cx, cy + 1);
						if (stand == null) continue;
						int levelPenalty = System.Math.Abs(stand.Value.feet - cy) * 3;
						int d = System.Math.Abs(dx) + 2 * System.Math.Abs(dy) + levelPenalty - (Reach.CanPlace(p, x, y) ? 1000 : 0);
						if (d < bestD) { bestD = d; best = (x, y); }
					}
				if (best != null) { (bx, by) = best.Value; return true; }
			}
			return false;
		}

		// 放的位置离人(开工时站的那格)几格:横竖取大的
		static int Dist(int x, int y) => System.Math.Max(System.Math.Abs(x - _fromX), System.Math.Abs(y - _fromY));

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome;
			string by = _interrupts.Count == 0 ? "" : " 期间:" + string.Join("、", _interrupts.Select(kv => kv.Value < 6 ? $"{kv.Key}{kv.Value}帧" : $"{kv.Key}{kv.Value / 60f:0.#}秒"));
			Reason = (reason + by).Trim();
			_ph = Ph.Done;
			DiagLog.Write($"[station] 结束 {outcome} {Reason}");
		}

		static void Note(string what) => _interrupts[what] = _interrupts.GetValueOrDefault(what) + 1;

		// 目标格附近这种台子的格子(开工前记一份,放完比一比,多出来的才算这次放的)
		const int NearWin = 3;
		static readonly HashSet<(int, int)> _beforeNear = new();
		static void SnapNear()
		{
			_beforeNear.Clear();
			for (int x = _x - NearWin; x <= _x + NearWin; x++)
				for (int y = _y - NearWin; y <= _y + NearWin; y++)
					if (Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == _tile) _beforeNear.Add((x, y));
		}

		static bool NewStationNear(out int sx, out int sy)
		{
			sx = sy = 0;
			for (int x = _x - NearWin; x <= _x + NearWin; x++)
				for (int y = _y - NearWin; y <= _y + NearWin; y++)
					if (Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == _tile && !_beforeNear.Contains((x, y)))
					{ sx = x; sy = y; return true; }
			return false;
		}

		// 地上有没有这件东西(放出去又被顶掉/扔出去了)
		static bool DroppedNear(Player p, out int ix, out int iy)
		{
			ix = iy = 0;
			float best = 40 * 16f;
			bool found = false;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it == null || !it.active || it.type != _itemId) continue;
				float d = Microsoft.Xna.Framework.Vector2.Distance(it.Center, new Microsoft.Xna.Framework.Vector2(_x * 16 + 8, _y * 16 + 8));
				if (d > best) continue;
				best = d; found = true;
				ix = (int)(it.Center.X / 16f); iy = (int)(it.Center.Y / 16f);
			}
			if (found) DiagLog.Write($"[station] 地上有 {_itemId} 在({ix},{iy})");
			return found;
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			// 期间谁在抢:战斗拿着手、在抓虫、在捡掉落、在回城
			if (Combat.HoldsHand) Note("被战斗抢手");
			if (BugCatch.IsRunning) Note("在抓虫");
			if (LootPickup.Busy) Note("在捡掉落");
			if (Recall.IsRunning) Note("在回城");
			if (_ph == Ph.Walk) { Walked(p); return; }
			if (PlaceAnywhere.IsRunning) return;

			// 放完了:看那一格真是这张台子
			var t = Main.tile[_x, _y];
			if (t.HasTile && t.TileType == _tile) { Finish("done", ""); return; }
			// 不在那一格,但旁边多了一张(挥的时候人在走,落点偏了一两格):也算放上了,报真实位置
			if (NewStationNear(out int sx, out int sy)) { _x = sx; _y = sy; Finish("done", $"落点偏了,放在了({sx},{sy})"); return; }
			string why = PlaceAnywhere.Outcome == "done"
				? (t.HasTile ? $"那一格被别的东西占了(tile {t.TileType})" : "报放好了但那一格是空的")
				: $"{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}";
			if (PlaceAnywhere.Outcome == "stopped") { Finish("stopped", "被叫停:" + why); return; }
			if (PlaceAction.ResolveSlot(_item) < 0)
			{
				// 11-06 测:报"用完了",可附近 200 格都没有这张台子 —— 东西不是放出去了。看看是不是掉在地上
				string drop = DroppedNear(p, out int ix, out int iy) ? $",掉在地上({ix},{iy}),走过去捡回来再放" : ",附近地上也没找到";
				Finish("failed", "背包里没有了,台子也没放上" + drop + ":" + why);
				return;
			}
			DiagLog.Write($"[station] ({_x},{_y}) 没放成:{why},换个位置");
			if (!NextSpot(p, out string next)) Finish("failed", why + ";" + next);
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder("{\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"item\":\"").Append(HttpServerSystem.JsonEscPublic(_item)).Append("\",\"world\":[").Append(_x).Append(',').Append(_y)
				.Append("],\"player_before_place\":[").Append(_fromX).Append(',').Append(_fromY)
				.Append("],\"dist\":").Append(Dist(_x, _y))
				.Append(_near is { } sn ? $",\"near\":[{sn.x},{sn.y}]" : "")
				.Append(_ph == Ph.Walk ? ",\"phase\":\"walking_to_near\"" : "")
				.Append(_walkNote.Length > 0 ? ",\"walk\":\"" + HttpServerSystem.JsonEscPublic(_walkNote) + "\"" : "")
				.Append(",\"spots_tried\":").Append(_spots).Append(",\"interrupted\":{");
			sb.Append(string.Join(",", _interrupts.Select(kv => $"\"{kv.Key}\":{kv.Value}")));
			sb.Append("},\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
