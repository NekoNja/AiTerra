using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【找巨型龙蛋、拿蛋、开蛋】(11-23 主播:"以及巨大龙蛋的寻找";"龙蛋一般每人拿一个就行了")。全文 docs/CHILLET_EGG_1123.md。
	//
	// 原版(Port145 帕鲁-6,照 1.4.5.8 WorldGen.PlaceChilletEggs 搬):物块 752(tML 里是 Port145 的模组物块 PalworldChilletEgg),2×2,
	// 小/中/大世界 6/9/12 个,都在洞穴层(rockLayer 以下、离世界底 200 以上),脚下是土/石/泥/草/苔藓这些,互相隔 20 格以上;
	// 只在装了 Port145 以后新建的世界里有。敲掉(镐,一格就整块掉)掉 1 个物品「巨型龙蛋」;右键开:疾旋鼬 / 疾旋火鼬五五开(只是颜色不一样)。
	// 联机:没加载的区块读不到物块,改读小地图(Main.Map 里这一格画的是不是龙蛋;MapSync 全图同步过就全有)。
	//
	// 流程:Travel(RecedingNav Reach 到够得着蛋)→ Dig(挨着水用 Harvest.StartDive 下水敲 + 换气 + 回岸,不然 Harvest.StartTile 敲 + 捡)
	//       → Open(背包里的龙蛋 ItemLoader.RightClick)→ Done。默认:身上已经有疾旋鼬/龙蛋就不去(每人一个),"force":true 照拿
	public static class ChilletEgg
	{
		public sealed class Egg
		{
			public int X, Y, Dist;          // 左上格
			public bool Loaded, Water, Lava;
			public string Layer = "", Biome = "";
		}

		public static List<Egg> Scan(Player p)
		{
			var list = new List<Egg>();
			int tile = Chillet.EggTile;
			if (tile < 0) return list;
			int px = p == null ? Main.spawnTileX : (int)(p.Center.X / 16f), py = p == null ? Main.spawnTileY : (int)(p.Center.Y / 16f);
			ushort mapType = 0;
			try { mapType = (ushort)MapHelper.TileToLookup(tile, 0); } catch { }
			bool mp = Main.netMode == NetmodeID.MultiplayerClient;
			var seen = new HashSet<(int, int)>();
			for (int x = 1; x < Main.maxTilesX - 1; x++)
				for (int y = 1; y < Main.maxTilesY - 1; y++)
				{
					var t = Main.tile[x, y];
					bool real = t.HasTile && t.TileType == tile;
					if (real)
					{
						if (t.TileFrameX % 36 != 0 || t.TileFrameY % 36 != 0) continue;   // 只认左上格
					}
					else if (mp && mapType != 0 && !t.HasTile && t.TileType == 0 && Main.Map != null && Main.Map.IsRevealed(x, y))
					{
						// 没加载的区块(物块全空):小地图这格是龙蛋,而且左边、上边不是 → 左上格
						if (Main.Map[x, y].Type != mapType || Main.Map[x - 1, y].Type == mapType || Main.Map[x, y - 1].Type == mapType) continue;
					}
					else continue;
					if (!seen.Add((x, y))) continue;
					var e = new Egg { X = x, Y = y, Loaded = real, Dist = Math.Abs(x - px) + Math.Abs(y - py) };
					for (int dx = 0; dx < 2; dx++)
						for (int dy = 0; dy < 2; dy++)
						{
							if (Harvest.InWater(x + dx, y + dy)) e.Water = true;
							var c = Main.tile[x + dx, y + dy];
							if (c.LiquidAmount > 0 && c.LiquidType == LiquidID.Lava) e.Lava = true;
							if (Predicates.InBounds(x + dx, y + dy - 1) && Main.tile[x + dx, y + dy - 1] is var up && up.LiquidAmount > 0 && up.LiquidType == LiquidID.Lava) e.Lava = true;
						}
					e.Layer = y >= Main.UnderworldLayer ? "地狱" : y >= Main.rockLayer ? "洞穴层" : y >= Main.worldSurface ? "地下层" : "地表";
					try { e.Biome = Terrain.BiomeMap.Describe(x, y, 0).here ?? ""; } catch { }
					list.Add(e);
				}
			return list.OrderBy(e => e.Dist).ToList();
		}

		static int Count(Player p, Func<Item, bool> f)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] is { IsAir: false } it && f(it)) n += it.stack;
			if (f(p.miscEquips[3])) n++;
			return n;
		}
		public static int EggsHave(Player p) => Chillet.EggItem < 0 ? 0 : Count(p, it => it is { IsAir: false } && it.type == Chillet.EggItem);
		public static int ChilletsHave(Player p) => Count(p, Chillet.IsChilletItem);
		static int FreeSlots(Player p)
		{
			int n = 0;
			for (int i = 0; i < 50; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) n++;
			return n;
		}
		static bool HasEggStack(Player p)
		{
			for (int i = 0; i < 50; i++) if (p.inventory[i] is { IsAir: false } it && it.type == Chillet.EggItem && it.stack < it.maxStack) return true;
			return false;
		}

		// ---- 单子 ----
		enum Ph { Idle, Travel, Dig, Open, Done }
		static Ph _ph = Ph.Idle;
		public static bool IsRunning => _ph is Ph.Travel or Ph.Dig or Ph.Open;
		static Egg _egg;
		static bool _open, _retried;
		static int _eggs0, _chillets0, _digTries, _deaths;
		static uint _t0, _tArrive, _tDug, _tEnd, _phaseT0;
		static int _travelCap;
		static string _outcome = "idle", _reason = "", _got = "", _travelStop = "";
		public static string OutcomeNow => _outcome;   // 11-24 给 TaskWatcher 报 task_done(以前做完不发,tb_wait 干等)
		public static string ReasonNow => _reason;

		public sealed class Opts { public int? X, Y; public bool Open = true, Force, NoWater; }

		public static bool Start(Opts o, out string why)
		{
			var p = Main.LocalPlayer;
			why = "";
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (!Chillet.Loaded || Chillet.EggTile < 0) { why = "no_port145: 没装 Port145(或者版本里没有帕鲁-6 巨型龙蛋)"; return false; }
			if (IsRunning) { why = "busy: 已经在拿蛋了,/chillet_egg_stop 先停"; return false; }
			if (!o.Force && (ChilletsHave(p) > 0 || EggsHave(p) > 0))
			{
				why = $"already_have: 身上已经有{(ChilletsHave(p) > 0 ? "疾旋鼬" : "巨型龙蛋")}了(主播:每人拿一个就行),真要再拿加 \"force\":true";
				if (EggsHave(p) > 0 && ChilletsHave(p) == 0 && o.Open) { why = ""; return BeginOpen(p, "身上有龙蛋,直接开"); }
				return false;
			}
			if (ClearWay.PickSlot(p) < 0) { why = "no_pickaxe: 没有镐"; return false; }
			if (FreeSlots(p) < 1 && !HasEggStack(p))
			{
				why = "bag_full: 背包没空格,敲下来的蛋会掉在地上(11-23 实测过)。先 /home_stash 或 /sell 腾一格";
				return false;
			}
			var all = Scan(p);
			if (all.Count == 0)
			{
				why = "no_eggs: 全图没有巨型龙蛋" + (Main.netMode == NetmodeID.MultiplayerClient ? "(联机只看得到加载过的区块和小地图上开过的地方)" : "")
					+ "。龙蛋只在装了 Port145 以后新建的世界里生成,洞穴层,小/中/大世界 6/9/12 个";
				return false;
			}
			var cand = all.Where(e => !e.Lava && !(o.NoWater && e.Water)).ToList();
			if (o.X is int x && o.Y is int y)
			{
				cand = all.OrderBy(e => Math.Abs(e.X - x) + Math.Abs(e.Y - y)).Take(1).ToList();
				// 那里有掉在地上的龙蛋(背包满了没捡上):去那里只捡
				for (int i = 0; i < Main.maxItems; i++)
				{
					var it = Main.item[i];
					if (!it.active || it.type != Chillet.EggItem || Math.Abs(it.Center.X / 16f - x) > 12 || Math.Abs(it.Center.Y / 16f - y) > 12) continue;
					int ix = (int)(it.Center.X / 16f), iy = (int)(it.Center.Y / 16f);
					cand = new List<Egg> { new Egg { X = ix, Y = iy, Loaded = true, Water = Harvest.InWater(ix, iy), Layer = "地上的蛋",
						Dist = Math.Abs(ix - (int)(p.Center.X / 16f)) + Math.Abs(iy - (int)(p.Center.Y / 16f)) } };
					break;
				}
			}
			if (cand.Count == 0) { why = $"no_safe_egg: {all.Count} 个蛋都泡在岩浆里" + (o.NoWater ? "或水里" : ""); return false; }
			_egg = cand[0];
			_open = o.Open;
			_retried = false;
			_eggs0 = EggsHave(p); _chillets0 = ChilletsHave(p);
			_digTries = _deaths = 0;
			_t0 = _phaseT0 = Main.GameUpdateCount; _tArrive = _tDug = _tEnd = 0;
			_outcome = "running"; _reason = ""; _got = ""; _travelStop = "";
			int far = _egg.Dist;
			_travelCap = Math.Clamp(far * 18, 60 * 120, 60 * 600);
			DiagLog.Write($"[chillet_egg] 开工:全图 {all.Count} 个蛋,去最近的 ({_egg.X},{_egg.Y}) {_egg.Layer}{(_egg.Water ? " 在水里" : "")} {_egg.Biome} 离人 {far} 格,时限 {_travelCap / 60} 秒");
			if (Near(p)) { _tArrive = Main.GameUpdateCount; return BeginDig(p, out why); }
			RecedingNav.Start(_egg.X, _egg.Y, RecedingNav.Mode.Reach, resumable: true);
			_ph = Ph.Travel;
			return true;
		}

		static bool Near(Player p)
		{
			float dx = Math.Abs(p.Center.X / 16f - (_egg.X + 1)), dy = Math.Abs(p.Center.Y / 16f - (_egg.Y + 1));
			return dx <= 5 && dy <= 5;
		}
		static bool EggThere() => _egg != null && Predicates.InBounds(_egg.X, _egg.Y) && Main.tile[_egg.X, _egg.Y] is var t && t.HasTile && t.TileType == Chillet.EggTile;

		static bool BeginDig(Player p, out string why)
		{
			why = "";
			_digTries++;
			// 物块已经没了(敲掉了、背包满了东西掉在地上/水里):只捡不敲。StartDive 自己认"格子空了就捡";StartTile 不认,走 StartLoose
			// (11-23 实测:背包被宝藏袋占满,蛋掉地上,第二次 StartTile 报 no_tile 收工)
			bool there = EggThere();
			bool ok = _egg.Water ? Harvest.StartDive(_egg.X, _egg.Y, out why)
				: there ? Harvest.StartTile(_egg.X, _egg.Y, out why) : Harvest.StartLoose(_egg.X, _egg.Y, out why);
			if (!there) DiagLog.Write($"[chillet_egg] 蛋已经敲掉了,东西在 ({_egg.X},{_egg.Y}) 附近,只捡");
			if (!ok) { Finish("failed", "Harvest 没接单:" + why); return false; }
			_ph = Ph.Dig;
			_phaseT0 = Main.GameUpdateCount;
			DiagLog.Write($"[chillet_egg] 第 {_digTries} 次敲蛋 ({_egg.X},{_egg.Y}){(_egg.Water ? ",下水敲(Harvest 管换气、回岸)" : "")}");
			return true;
		}

		static bool BeginOpen(Player p, string why)
		{
			_ph = Ph.Open;
			_phaseT0 = Main.GameUpdateCount;
			if (_outcome != "running") { _outcome = "running"; _t0 = Main.GameUpdateCount; _chillets0 = ChilletsHave(p); }
			DiagLog.Write($"[chillet_egg] 开蛋:{why}");
			return true;
		}

		static void OpenOne(Player p)
		{
			int slot = -1;
			for (int i = 0; i < 58; i++) if (p.inventory[i] is { IsAir: false } it && it.type == Chillet.EggItem) { slot = i; break; }
			if (slot < 0) { Finish("failed", "背包里没找到巨型龙蛋"); return; }
			int free = 0;
			for (int i = 0; i < 50; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) free++;
			if (free < 1) { Finish("done", "拿到了龙蛋,背包满了没开(腾一格再 /chillet_egg {\"open_only\":true})"); return; }
			try { ItemLoader.RightClick(p.inventory[slot], p); }
			catch (Exception e) { Finish("failed", "开蛋出错:" + e.Message); return; }
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (RecedingNav.ActiveSelf) RecedingNav.Stop();
			if (Harvest.IsRunning) Harvest.Stop(why);
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done;
			_outcome = outcome; _reason = reason ?? "";
			_tEnd = Main.GameUpdateCount;
			DiagLog.Write($"[chillet_egg] 收工 {outcome} {reason} 用时 {(_tEnd - _t0) / 60.0:0.0} 秒{(_got.Length > 0 ? " 开出 " + _got : "")}");
		}

		public static void Tick()
		{
			var p = Main.LocalPlayer;
			if (!IsRunning || p == null) return;
			if (!p.active) { Finish("stopped", "no_player"); return; }
			if (p.dead) { if (Harvest.IsRunning) Harvest.Stop("死了"); if (RecedingNav.ActiveSelf) RecedingNav.Stop(); _deaths++; Finish("failed", "死了"); return; }
			if (Manual.On) { Stop("转人工/急停"); return; }
			uint now = Main.GameUpdateCount;
			switch (_ph)
			{
				case Ph.Travel:
				{
					if (RecedingNav.Active)
					{
						if (now - _phaseT0 <= (uint)_travelCap) return;
						RecedingNav.Stop();
						_travelStop = $"走了 {_travelCap / 60} 秒没到";
					}
					else _travelStop = RecedingNav.LastStop ?? "";
					if (!Near(p) && !_retried && _travelStop != "halt")
					{
						_retried = true; _phaseT0 = now;
						DiagLog.Write($"[chillet_egg] 没走到蛋旁边({_travelStop} {RecedingNav.LastDetail}),改按附近再走一次");
						RecedingNav.Start(_egg.X, _egg.Y + 1, RecedingNav.Mode.Near, resumable: true);
						return;
					}
					_tArrive = now;
					float dx = Math.Abs(p.Center.X / 16f - _egg.X), dy = Math.Abs(p.Center.Y / 16f - _egg.Y);
					if (dx > 25 || dy > 25) { Finish("failed", $"走不到蛋旁边:{_travelStop} {RecedingNav.LastDetail}(人离蛋 {dx:0}/{dy:0} 格)"); return; }
					DiagLog.Write($"[chillet_egg] 到蛋旁边了(用 {(now - _t0) / 60.0:0.0} 秒,{_travelStop}),人离蛋 {dx:0}/{dy:0} 格");
					BeginDig(p, out _);
					return;
				}
				case Ph.Dig:
				{
					if (Harvest.IsRunning) return;
					int got = EggsHave(p) - _eggs0;
					if (got > 0)
					{
						_tDug = now;
						DiagLog.Write($"[chillet_egg] 拿到巨型龙蛋 ×{got}(敲 {_digTries} 次,{Harvest.Outcome} {Harvest.Reason})");
						if (_open) { BeginOpen(p, "拿到就开"); return; }
						Finish("done", "拿到龙蛋,没开(open:false)");
						return;
					}
					if (FreeSlots(p) < 1 && !HasEggStack(p)) { Finish("failed", $"背包满了,蛋掉在 ({_egg.X},{_egg.Y}) 附近的地上。腾一格再发 /chillet_egg {{\"get\":true,\"force\":true,\"x\":{_egg.X},\"y\":{_egg.Y}}} 只捡"); return; }
					if (_digTries >= 3) { Finish("failed", $"敲了 {_digTries} 次没拿到:{Harvest.Outcome} {Harvest.Reason}{(EggThere() ? "(蛋还在)" : "(蛋没了,东西没捡到)")}"); return; }
					DiagLog.Write($"[chillet_egg] 这次没拿到({Harvest.Outcome} {Harvest.Reason}{(EggThere() ? ",蛋还在" : ",蛋没了")}),再来");
					BeginDig(p, out _);
					return;
				}
				case Ph.Open:
				{
					if (now - _phaseT0 == 2) OpenOne(p);
					if (!IsRunning) return;
					if (now - _phaseT0 < 20) return;
					int newCh = ChilletsHave(p) - _chillets0;
					if (newCh <= 0) { Finish("failed", "开了蛋背包里没多出疾旋鼬"); return; }
					for (int i = 0; i < 58; i++)
						if (p.inventory[i] is { IsAir: false } it && Chillet.IsChilletItem(it)) { _got = it.Name; break; }
					Finish("done", "");
					return;
				}
			}
		}

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		public static string FindJson(int n)
		{
			var p = Main.LocalPlayer;
			if (!Chillet.Loaded || Chillet.EggTile < 0) return "{\"ok\":false,\"error\":\"no_port145\"}";
			var all = Scan(p);
			var sb = new StringBuilder("{\"ok\":true,\"count\":" + all.Count + ",\"world_size\":\"" + (Main.maxTilesX > 8000 ? "大" : Main.maxTilesX > 6000 ? "中" : "小")
				+ "\",\"expected\":" + (Main.maxTilesX > 8000 ? 12 : Main.maxTilesX > 6000 ? 9 : 6)
				+ ",\"have_eggs\":" + EggsHave(p) + ",\"have_chillets\":" + ChilletsHave(p)
				+ ",\"riding\":" + (Chillet.Riding(p) ? "true" : "false") + ",\"eggs\":[");
			for (int i = 0; i < all.Count && i < n; i++)
			{
				var e = all[i];
				if (i > 0) sb.Append(',');
				sb.Append($"{{\"x\":{e.X},\"y\":{e.Y},\"dist\":{e.Dist},\"layer\":\"{Esc(e.Layer)}\",\"biome\":\"{Esc(e.Biome)}\",\"water\":{(e.Water ? "true" : "false")},\"lava\":{(e.Lava ? "true" : "false")},\"loaded\":{(e.Loaded ? "true" : "false")}}}");
			}
			sb.Append("],\"rule\":\"龙蛋只在装 Port145 后新建的世界里有;敲掉掉巨型龙蛋,右键开出疾旋鼬/疾旋火鼬五五开。/chillet_egg {\\\"get\\\":true} 去拿最近的\"}");
			return sb.ToString();
		}

		public static string StatusJson()
		{
			uint now = Main.GameUpdateCount, end = _tEnd > 0 ? _tEnd : now;
			return $"{{\"phase\":\"{_ph}\",\"outcome\":\"{Esc(_outcome)}\",\"reason\":\"{Esc(_reason)}\""
				+ (_egg != null ? $",\"egg\":{{\"x\":{_egg.X},\"y\":{_egg.Y},\"water\":{(_egg.Water ? "true" : "false")},\"dist\":{_egg.Dist}}}" : "")
				+ $",\"secs\":{(_t0 == 0 ? 0 : (end - _t0) / 60.0):0.0},\"travel_secs\":{(_tArrive > 0 ? (_tArrive - _t0) / 60.0 : 0):0.0},\"dig_tries\":{_digTries}"
				+ $",\"got\":\"{Esc(_got)}\",\"travel_stop\":\"{Esc(_travelStop)}\",\"harvest\":\"{Esc(Harvest.Outcome + " " + Harvest.Reason)}\"}}";
		}
	}

	public class ChilletEggSystem : ModSystem
	{
		public override void PostUpdateEverything()
		{
			if (Main.dedServ) return;
			try { ChilletEgg.Tick(); }
			catch (Exception e) { DiagLog.Write("[chillet_egg] tick: " + e); }
		}
	}

	// 【/chillet_egg 巨型龙蛋、/chillet 疾旋鼬】(11-23,Actions/ChilletEgg.cs、Core/Chillet.cs)
	//   /chillet_egg {}                     全图的龙蛋(按远近)、身上有几个蛋/疾旋鼬;"n":报几个(默认 12)
	//   /chillet_egg {"get":true}           去拿最近的(不在岩浆里的):走过去、敲、捡,水里的下水敲(换气),拿到就开("open":false 不开)
	//                                       "x","y" 指定;"no_water":true 跳过水里的;身上已经有疾旋鼬/龙蛋就不去("force":true 照拿)
	//   /chillet_egg {"open_only":true}     只开背包里的龙蛋
	//   /chillet_egg_status、/chillet_egg_stop
	//   /chillet {}                         疾旋鼬状态(骑没骑、身上哪只、规则、统计);{"mount":true}/{"mount":false} 骑上/下来
	//                                       {"nav":false} 寻路不骑、{"combat":false} 战斗不骑、{"charge":false} 战斗不冲撞(重启恢复默认开)
	internal static class ChilletHttp
	{
		public static bool Handles(string path) => path is "/chillet_egg" or "/chillet_egg_status" or "/chillet_egg_stop" or "/chillet";

		static bool? Bool(JsonElement o, string k) => o.TryGetProperty(k, out var v) ? v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.String && v.GetString() is "true" or "1" : null;
		static int? Int(JsonElement o, string k) => o.TryGetProperty(k, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;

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

			if (path == "/chillet") return Game(() => (200, ChilletRide.Control(o)));
			if (path == "/chillet_egg_status") return Game(() => (200, ChilletEgg.StatusJson()));
			if (path == "/chillet_egg_stop") return Game(() => { bool was = ChilletEgg.IsRunning; ChilletEgg.Stop(); return (200, "{\"ok\":true,\"was_running\":" + (was ? "true" : "false") + "}"); });
			bool openOnly = Bool(o, "open_only") == true;
			if (Bool(o, "get") != true && !openOnly) return Game(() => (200, ChilletEgg.FindJson(Math.Clamp(Int(o, "n") ?? 12, 1, 50))), 8000);
			var opts = new ChilletEgg.Opts
			{
				X = Int(o, "x"), Y = Int(o, "y"),
				Open = Bool(o, "open") != false,
				Force = Bool(o, "force") == true && !openOnly,
				NoWater = Bool(o, "no_water") == true,
			};
			return Game(() =>
			{
				var p = Main.LocalPlayer;
				if (openOnly && ChilletEgg.EggsHave(p) == 0) return (409, "{\"ok\":false,\"error\":\"no_egg_in_bag\"}");
				if (!ChilletEgg.Start(opts, out string why))
				{
					string code = why.Split(':')[0];
					return (409, "{\"ok\":false,\"accepted\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(code) + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}");
				}
				return (200, "{\"ok\":true,\"accepted\":true,\"status\":" + ChilletEgg.StatusJson() + ",\"note\":\"走标准寻路到蛋旁边,敲下来捡走,拿到就开。进度 /chillet_egg_status,停 /chillet_egg_stop\"}");
			}, 10000);
		}

		static (int Status, string Body) Game(Func<(int, string)> work, int timeoutMs = 2500) =>
			HttpServerSystem.OnMain(work, out var r, timeoutMs: timeoutMs) ? r
				: (503, "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"Game thread did not respond; the game may be paused.\"}");
	}
}
