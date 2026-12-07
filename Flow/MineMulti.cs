using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;

namespace AiTerra
{
	// 【挖矿 + 顺路开箱子/挖箱子】(11-26 主播:"最好还能把开箱子挖箱子加入进去")。
	// /mine_item {"targets":[{"item":"叶绿矿","count":30},{"item":"生命果","count":2},"chests"]}:
	//   矿那部分交给 Harvest 的多目标(MineTable.StartDigMulti,哪个近挖哪个、各自攒够停);
	//   每挖完一条矿脉问一下:身边 ChestNear 格内有没有能开的宝箱 → 有就让 Harvest 收工(yield),TreasureGrab 去开箱、掏空、挖箱子,
	//   开完再按剩下的数重新发矿那部分。只要箱子(targets 只有 "chests")= 半径内由近到远一个个开。
	// 哪些箱子:原版生成的那些种类(ChestFinder.KindOf 不是 other);家/NPC 房/晶塔附近的(储物箱)、存过东西的、蓝图里的不碰;
	//   锁着的没钥匙跳过(生物群系箱没打世纪之花跳过);死人宝箱(连陷阱)跳过;危险群系(MineDanger)里的跳过;泡水的没下水本事跳过。
	//   地牢、神庙的箱子只开不挖(主播:不该挖的不挖)。
	public static class MineMulti
	{
		enum Ph { Idle, Pick, Ore, Chest, Done }
		static Ph _ph = Ph.Idle;
		public static bool Active => _ph is Ph.Pick or Ph.Ore or Ph.Chest;
		public static string Outcome = "idle";
		public static string Reason = "";

		sealed class T { public int Item, Count, Have0, Con0; }
		static List<T> _ores = new();
		static int _chestMax;           // 最多开几个(0 = 不开箱子;int.MaxValue = 不限)
		static int _chestsDone, _chestsDug;
		static int _radius, _maxRadius;
		static int? _x, _y;
		static MineTable.MineOpts _opt;
		static bool _oresOut;           // 矿那部分已经挖不到了(not_found / 拉黑完 / 失败),剩下只开箱子
		static string _oreWhy = "";
		static readonly HashSet<(int, int)> _visited = new();
		static readonly List<string> _log = new();
		static (int x, int y) _chestAt = (-1, -1);
		static bool _chestDig, _quiet;
		const int ChestNear = 40;       // 挖矿时身边这么多格内的箱子算"路过"
		const int ChestScanMax = 300;

		public static bool Start(List<(int item, int count)> ores, int chests, int? x, int? y, int radius, int maxRadius, MineTable.MineOpts opt, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if ((ores == null || ores.Count == 0) && chests <= 0) { why = "bad_params: targets 里没有矿也没有 chests"; return false; }
			if (Active) Stop("换了一单");
			if (Harvest.IsRunning) Harvest.Stop("换成 /mine_item 多目标");
			if (TreasureGrab.IsRunning) TreasureGrab.Stop();
			_ores = (ores ?? new()).Select(o => new T { Item = o.item, Count = o.count, Have0 = Have(p, o.item), Con0 = Con(p, o.item) }).ToList();
			_chestMax = chests;
			_chestsDone = _chestsDug = 0;
			_radius = radius; _maxRadius = maxRadius;
			_x = x; _y = y;
			_opt = opt ?? new MineTable.MineOpts();
			_oresOut = _ores.Count == 0;
			_oreWhy = "";
			_visited.Clear(); _log.Clear();
			_chestAt = (-1, -1);
			_holdUntil = 0; _rescueAt = 0;
			Outcome = "running"; Reason = "";
			_ph = Ph.Pick;
			DiagLog.Write($"[mine_multi] 开始:{OresText(p)}{(chests > 0 ? $";箱子{(chests == int.MaxValue ? "不限" : $"最多 {chests} 个")}" : "")} 半径 {radius}");
			// 第一步同步做掉:矿的开工回包(候选格)、找不到的原因能直接回给调用方
			_quiet = true;
			Pick(p, true, out why);
			_quiet = false;
			if (_ph == Ph.Done && Outcome == "failed") { why = Reason; return false; }
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!Active) return;
			if (_ph == Ph.Ore && Harvest.IsRunning) Harvest.Stop(why);
			if (_ph == Ph.Chest && TreasureGrab.IsRunning) TreasureGrab.Stop();
			Finish("stopped", why);
		}

		// 氧气保护叫停时:开箱子那段被停了不算收工,等 HoldTicks 再从头挑(那个箱子放回去)
		static uint _rescueAt, _holdUntil;
		const int HoldTicks = 60 * 6;
		public static void OnRescue() { if (Active) _rescueAt = Main.GameUpdateCount; }

		static int Have(Player p, int item)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] is { IsAir: false } it && it.type == item) n += it.stack;
			if (p.bank4?.item != null) foreach (var it in p.bank4.item) if (it != null && !it.IsAir && it.type == item) n += it.stack;
			return n;
		}
		static int Con(Player p, int item) => item == ItemID.LifeFruit ? p.ConsumedLifeFruit : item == ItemID.LifeCrystal ? p.ConsumedLifeCrystals : item == ItemID.ManaCrystal ? p.ConsumedManaCrystals : 0;
		static int Got(Player p, T t) => System.Math.Max(0, Have(p, t.Item) - t.Have0) + System.Math.Max(0, Con(p, t.Item) - t.Con0);
		static bool Met(Player p, T t) => t.Count > 0 && Got(p, t) >= t.Count;
		static bool OresDone(Player p) => _ores.Count > 0 && _ores.Any(t => t.Count > 0) && _ores.Where(t => t.Count > 0).All(t => Met(p, t));
		static string OresText(Player p) => _ores.Count == 0 ? "只开箱子" : string.Join("、", _ores.Select(t => $"{Lang.GetItemNameValue(t.Item)} {Got(p, t)}{(t.Count > 0 ? "/" + t.Count : "")}"));
		static bool ChestsLeft => _chestMax > 0 && _chestsDone < _chestMax;

		static void Finish(string outcome, string reason)
		{
			Harvest.YieldBetweenVeins = null;
			TreasureGrab.KeepChest = false;
			var p = Main.LocalPlayer;
			string sum = (p != null ? OresText(p) : "") + (_chestMax > 0 ? $";开了 {_chestsDone} 个箱子、挖回 {_chestsDug} 个" : "");
			Outcome = outcome;
			Reason = (reason + ";" + sum).Trim(';');
			_ph = Ph.Done;
			// TaskWatcher 的 harvest 那一行跑着时报这里;收工后回到 Harvest.Outcome,把最后结果写过去只推一次 task_done。
			// 开箱子那行(collect_treasure)这一单里不推,收工时归 idle
			// 开工那一下就失败(HTTP 直接回错)不推事件
			if (!_quiet) { Harvest.Outcome = Outcome; Harvest.Reason = Reason; }
			if (_chestsDone > 0 || _ph == Ph.Chest) { TreasureGrab.Outcome = "idle"; TreasureGrab.Reason = ""; }
			DiagLog.Write($"[mine_multi] 结束 {outcome}:{Reason}");
		}

		public static void Tick(Player p)
		{
			if (!Active) return;
			if (p == null || !p.active || p.dead) { Stop("player_dead"); return; }
			switch (_ph)
			{
				case Ph.Pick:
					if (Main.GameUpdateCount < _holdUntil) return;
					Pick(p, false, out _); break;
				case Ph.Ore:
					if (Harvest.IsRunning) return;
					Harvest.YieldBetweenVeins = null;
					if (Harvest.LastYielded) { _ph = Ph.Pick; return; }
					if (Harvest.Outcome == "stopped" && !(Harvest.Reason ?? "").StartsWith("yield")) { Finish("stopped", "挖矿被叫停:" + Harvest.Reason); return; }
					// 矿那部分自己收工了:够了(下一轮 Pick 收工)或者挖不到了(剩下开箱子)
					if (!OresDone(p)) { _oresOut = true; _oreWhy = $"{Harvest.Outcome}:{Harvest.Reason}"; _log.Add("矿:" + _oreWhy); }
					_ph = Ph.Pick;
					break;
				case Ph.Chest:
					if (TreasureGrab.IsRunning) return;
					if (TreasureGrab.Outcome == "stopped" && Main.GameUpdateCount - _rescueAt < 120)
					{
						_visited.Remove(_chestAt);
						_holdUntil = Main.GameUpdateCount + HoldTicks;
						_log.Add($"箱子({_chestAt.x},{_chestAt.y}) 被氧气保护打断,换完气再说");
						_ph = Ph.Pick;
						return;
					}
					_chestsDone++;
					bool dug = !(Main.tile[_chestAt.x, _chestAt.y].HasTile && Main.tileContainer[Main.tile[_chestAt.x, _chestAt.y].TileType]);
					if (dug) _chestsDug++;
					string r = $"箱子({_chestAt.x},{_chestAt.y}) {TreasureGrab.Outcome}:{TreasureGrab.Reason}{(dug ? " 挖回来了" : _chestDig ? " 没挖掉" : " 只开不挖")}";
					_log.Add(r);
					DiagLog.Write($"[mine_multi] {r}");
					if (TreasureGrab.Outcome == "stopped") { Finish("stopped", "开箱子被叫停"); return; }
					_ph = Ph.Pick;
					break;
			}
		}

		// 下一步:够了就收工;身边有箱子先开;还有矿要挖就发矿;只剩箱子就去最近的箱子
		static void Pick(Player p, bool first, out string why)
		{
			why = "";
			if (OresDone(p)) { Finish("done", "都挖够了"); return; }
			bool oresOpen = !_oresOut && _ores.Count > 0;
			if (ChestsLeft)
			{
				var near = NextChest(p, oresOpen ? ChestNear : System.Math.Min(ChestScanMax, System.Math.Max(_radius, ChestNear)));
				if (near is { } c) { GoChest(p, c.x, c.y, c.dig); return; }
			}
			if (oresOpen)
			{
				var left = _ores.Where(t => !Met(p, t)).Select(t => (t.Item, t.Count > 0 ? t.Count - Got(p, t) : 0)).ToList();
				var o = _opt;
				var opt = new MineTable.MineOpts { Expand = o.Expand, RadiusGiven = o.RadiusGiven, MaxRadius = _maxRadius, ToVoid = o.ToVoid, Smelt = o.Smelt, Danger = o.Danger };
				Harvest.YieldBetweenVeins = ChestsLeft ? (pp => NextChest(pp, ChestNear) != null) : null;
				Harvest.PendingSkip.Clear(); Harvest.PendingSkip.AddRange(Skip);   // 点名不挖的格每一段都带上
				if (MineTable.StartDigMulti(left, _x, _y, _radius, out string w, opt) && Harvest.IsRunning)
				{
					_ph = Ph.Ore;
					DiagLog.Write($"[mine_multi] 挖矿:{OresText(p)}");
					return;
				}
				Harvest.YieldBetweenVeins = null;
				// 直接开不了(找不到/挖不动)或者只是去捡地上的(StartLoose 也是 Harvest)
				if (Harvest.IsRunning) { _ph = Ph.Ore; return; }
				_oresOut = true; _oreWhy = w; _log.Add("矿:" + w);
				if (first && !ChestsLeft) { why = w; Finish("failed", w); return; }
			}
			// 矿挖不到了 / 只要箱子:半径内由近到远
			if (ChestsLeft)
			{
				var far = NextChest(p, System.Math.Min(ChestScanMax, System.Math.Max(_radius, ChestNear)));
				if (far is { } c2) { GoChest(p, c2.x, c2.y, c2.dig); return; }
			}
			// 没得干了
			if (_ores.Count > 0 && !OresDone(p) && _ores.Any(t => t.Count > 0))
				Finish(_chestsDone > 0 || _ores.Any(t => Got(p, t) > 0) ? "stopped" : "failed", $"矿没挖够:{_oreWhy}");
			else Finish("done", _chestMax > 0 ? (_chestsDone == 0 ? "附近没有能开的箱子" : "附近能开的箱子都开完了") : "范围内挖完了");
			if (first && Outcome == "failed") why = Reason;
		}

		static void GoChest(Player p, int x, int y, bool dig)
		{
			_visited.Add((x, y));
			TreasureGrab.KeepChest = !dig;
			TreasureGrab.SetFilter(0, 0);
			if (!TreasureGrab.Start(x, y, out string w))
			{
				_log.Add($"箱子({x},{y}) 开不了:{w}");
				_ph = Ph.Pick;
				return;
			}
			_chestAt = (x, y); _chestDig = dig;
			_ph = Ph.Chest;
			DiagLog.Write($"[mine_multi] 去开箱子 ({x},{y}){(dig ? ",掏空后挖回来" : ",只开不挖(地牢/神庙)")}");
		}

		// 身边 r 格内最近一个能开的箱子(锚点 = 左上角)
		static (int x, int y, bool dig)? NextChest(Player p, int r)
		{
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			var home = ChestFinder.HomeAnchorsPublic();
			(int x, int y, bool dig)? best = null; int bestD = int.MaxValue;
			bool waterOk = Nav.Game.NavSnapshot.WaterMode || p.gills || p.merman;
			for (int x = System.Math.Max(1, px - r); x <= System.Math.Min(Main.maxTilesX - 2, px + r); x++)
				for (int y = System.Math.Max(1, py - r); y <= System.Math.Min(Main.maxTilesY - 2, py + r); y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || t.TileType != TileID.Containers && t.TileType != TileID.Containers2) continue;
					if (t.TileFrameX % 36 != 0 || t.TileFrameY != 0) continue;   // 只看左上角
					int d = System.Math.Abs(x - px) + System.Math.Abs(y - py);
					if (d >= bestD || _visited.Contains((x, y))) continue;
					if (!ChestOk(p, x, y, home, waterOk, out bool dig)) continue;
					bestD = d; best = (x, y, dig);
				}
			return best;
		}

		static bool ChestOk(Player p, int x, int y, List<(int X, int Y, int Rx, int Ry)> home, bool waterOk, out bool dig)
		{
			dig = true;
			var t = Main.tile[x, y];
			int style = TileObjectData.GetTileStyle(t);
			bool dungeonWall = false;
			for (int dx = 0; dx <= 1 && !dungeonWall; dx++) for (int dy = 0; dy <= 1 && !dungeonWall; dy++) dungeonWall = Main.wallDungeon[Main.tile[x + dx, y + dy].WallType];
			var kind = ChestFinder.KindOf(t.TileType, style, dungeonWall);
			if (kind.Key == "other") return false;                                   // 玩家放的各种箱子
			if (t.TileType == TileID.Containers2 && style == 4) return false;        // 死人宝箱:开箱触发陷阱
			if (StashLedger.Knows(x, y) || Blueprints.Protects(x, y)) return false;  // 存过东西的、蓝图里的
			if (ChestFinder.AtHomePublic(home, x, y)) return false;                  // 家/NPC 房/晶塔附近 = 储物箱
			if (Chest.IsLocked(x, y))
			{
				if (ChestFinder.BiomeLock(x, y) && !NPC.downedPlantBoss) return false;
				if (ChestFinder.CountKeys(p, ChestFinder.KeyFor(x, y)) <= 0) return false;
			}
			if (_opt?.Danger != null && _opt.Danger.Excludes(x, y)) return false;
			if (!waterOk && (Harvest.InWater(x, y) || Main.tile[x, y].LiquidAmount > 0)) return false;
			// 地牢、神庙:只开不挖
			bool temple = kind.Key == "lihzahrd" || Main.tile[x, y].WallType == WallID.LihzahrdBrickUnsafe;
			if (dungeonWall || temple || kind.Key is "dungeon" or "biome") dig = false;
			return true;
		}

		// ---------- HTTP 参数 ----------
		// targets(也认 items):数组,每个元素可以是
		//   数字 / 数字字符串 / 名字("叶绿矿"、"叶绿矿:30"、"叶绿矿*30"、"叶绿矿×30")
		//   {"item":"叶绿矿","count":30}
		//   "chests" / "箱子" / "宝箱" / {"chests":5}(开几个;不写数 = 不限)
		// 顶层 "chests":true / 数字 也行。返回 null = 这单没给 targets(走老的单一 item)
		public static List<(int item, int count)> ParseTargets(string payload, out int chests, out string err, out string note)
		{
			chests = 0; err = null; note = null;
			List<(int, int)> list = null;
			var notes = new List<string>();
			int top = -1;
			try
			{
				using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
				top = o.TryGetProperty("chests", out var tc) ? ChestCount(tc) : -1;
				if (top > 0) chests = top;
				if (!o.TryGetProperty("targets", out var arr) && !o.TryGetProperty("items", out arr)) return chests > 0 ? new List<(int, int)>() : null;
				// 顶层给了数(11-26 实测:{"targets":[..,"chests"],"chests":2} 被 targets 里的 "chests" 改成了不限):顶层的数说了算
				if (arr.ValueKind == System.Text.Json.JsonValueKind.String)
				{
					// "叶绿矿:30,生命果:2,chests" 一串也认
					var parts = arr.GetString().Split(new[] { ',', '，', '、', '+', '|' }, System.StringSplitOptions.RemoveEmptyEntries);
					list = new();
					foreach (var s in parts) if (!AddOne(s.Trim(), 0, list, ref chests, notes, out err)) return null;
				}
				else if (arr.ValueKind == System.Text.Json.JsonValueKind.Array)
				{
					list = new();
					foreach (var e in arr.EnumerateArray())
					{
						if (e.ValueKind == System.Text.Json.JsonValueKind.Number) { list.Add((e.GetInt32(), 0)); continue; }
						if (e.ValueKind == System.Text.Json.JsonValueKind.String) { if (!AddOne(e.GetString().Trim(), 0, list, ref chests, notes, out err)) return null; continue; }
						if (e.ValueKind == System.Text.Json.JsonValueKind.Object)
						{
							if (e.TryGetProperty("chests", out var ec) || e.TryGetProperty("chest", out ec)) { chests = System.Math.Max(chests, ChestCount(ec)); continue; }
							int cnt = e.TryGetProperty("count", out var cv) && cv.TryGetInt32(out int ci) ? System.Math.Max(0, ci) : 0;
							if (!e.TryGetProperty("item", out var iv)) { err = "bad_params: targets 里的对象要有 item(或 chests)"; return null; }
							if (iv.ValueKind == System.Text.Json.JsonValueKind.Number) list.Add((iv.GetInt32(), cnt));
							else if (!AddOne(iv.GetString()?.Trim() ?? "", cnt, list, ref chests, notes, out err)) return null;
							continue;
						}
						err = "bad_params: targets 每一项要是物品 id、名字、{item,count} 或 \"chests\""; return null;
					}
				}
				else { err = "bad_params: targets 要是数组"; return null; }
			}
			catch (System.Text.Json.JsonException) { return null; }
			if (top > 0 && top != int.MaxValue) chests = top;
			// 同一样写了两次:数加起来
			list = list.GroupBy(t => t.Item1).Select(g => (g.Key, g.Sum(t => t.Item2))).ToList();
			// 前期"生命果"其实是生命水晶(主播口头):肉前没有生命果,换成生命水晶 29
			for (int i = 0; i < list.Count; i++)
				if (list[i].Item1 == ItemID.LifeFruit && !Main.hardMode) { list[i] = (ItemID.LifeCrystal, list[i].Item2); notes.Add("还没进困难模式,生命果换成生命水晶(29)"); }
			list = list.GroupBy(t => t.Item1).Select(g => (g.Key, g.Sum(t => t.Item2))).ToList();
			note = notes.Count > 0 ? string.Join(";", notes) : null;
			return list;
		}

		static int ChestCount(System.Text.Json.JsonElement v) => v.ValueKind switch
		{
			System.Text.Json.JsonValueKind.True => int.MaxValue,
			System.Text.Json.JsonValueKind.Number => v.TryGetInt32(out int n) ? (n <= 0 ? 0 : n) : 0,
			System.Text.Json.JsonValueKind.String => int.TryParse(v.GetString(), out int n2) ? System.Math.Max(0, n2) : v.GetString() is "all" or "true" ? int.MaxValue : 0,
			_ => 0,
		};

		static bool AddOne(string s, int cnt, List<(int, int)> list, ref int chests, List<string> notes, out string err)
		{
			err = null;
			if (s.Length == 0) return true;
			// "名字:30"
			var m = System.Text.RegularExpressions.Regex.Match(s, @"^(.*?)\s*[:：*×xX]\s*(\d+)$");
			if (m.Success && m.Groups[1].Value.Length > 0) { s = m.Groups[1].Value.Trim(); cnt = int.Parse(m.Groups[2].Value); }
			string low = s.ToLowerInvariant();
			if (low is "chests" or "chest" or "箱子" or "宝箱" or "开箱子" or "挖箱子") { chests = cnt > 0 ? System.Math.Max(chests, cnt) : int.MaxValue; return true; }
			int id = int.TryParse(s, out int n) ? n : HttpServerSystem.ResolveItemNamePublic(s);
			if (id <= 0 && GemTrees.Parse(s, null) is { Count: 1 } gem) id = gem[0].Item;
			if (id <= 0) { err = $"unknown_item: 认不出「{s}」。targets 里给物品 id 或名字(先 /mine_lookup 查),箱子写 \"chests\""; return false; }
			list.Add((id, cnt));
			return true;
		}

		public static readonly List<(int x, int y)> Skip = new();

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append("\",\"phase\":\"").Append(_ph.ToString().ToLowerInvariant()).Append('"')
			  .Append(",\"ores\":[");
			for (int i = 0; i < _ores.Count; i++)
			{
				var t = _ores[i];
				if (i > 0) sb.Append(',');
				sb.Append("{\"item\":").Append(t.Item).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(t.Item)))
				  .Append("\",\"want\":").Append(t.Count).Append(",\"got\":").Append(p != null ? Got(p, t) : 0).Append(",\"done\":").Append(p != null && Met(p, t) ? "true" : "false").Append('}');
			}
			sb.Append("],\"ores_out\":").Append(_oresOut ? "true" : "false")
			  .Append(",\"chests\":{\"max\":").Append(_chestMax == int.MaxValue ? -1 : _chestMax).Append(",\"opened\":").Append(_chestsDone).Append(",\"dug\":").Append(_chestsDug)
			  .Append(",\"current\":").Append(_ph == Ph.Chest ? $"[{_chestAt.x},{_chestAt.y}]" : "null").Append('}')
			  .Append(",\"log\":[").Append(string.Join(",", _log.Skip(System.Math.Max(0, _log.Count - 8)).Select(s => "\"" + HttpServerSystem.JsonEscPublic(s) + "\""))).Append(']')
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
