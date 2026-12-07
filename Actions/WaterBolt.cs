using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【去地牢挖书架上的书拿水矢】(11-22 主播:"还需要一个挖掘地牢书,来获取水矢的手段。也是对法师重要的一环")
	//
	// 规则(反编译核过,tML 1.4.4.9 WorldGen 和 1.4.5.8 DungeonGlobalBookshelves / Port145 g-dungeon-1 拷贝一样):
	//   · 书是 50 号物块 TileID.Books,放在地牢书架(木平台 19)上。frameX == 90 的那本是水矢,挖掉掉 165 水矢;其余 frameX 0~72 掉 149 书。
	//   · 生成时每本书 1/50 变成水矢,而且只在 (worldSurface + rockLayer) / 2 这条线以下(地下层中间往下)。
	//   · 1.4.5 地牢:只有 DungeonGlobalBookshelves(书架特性)出水矢;平台/入口装饰放的书走 DungeonUtils.GenerateDungeonBook,
	//     原版那里判断写成了 Main.tile[placeY, placeY](坐标笔误),几乎不会出水矢。Port145 照搬了同样的代码。
	//     书架只在地牢"样式 0"的墙区放书(别的样式区 flag3 = false)。
	//   · 数量:小世界实测 3 / 0 / 4 本(Port145 g-dungeon-2 NOTES 第 3 节),中、大世界书架更多,一般 3~5 本;有的世界一本都没有。
	//   · 书不是地牢砖(Main.tileDungeon 不含 50),什么镐都能挖。地牢砖在地表以下要镐力 100,肉前挖不动,寻路会绕。
	//   · 打骷髅王之前:人在地牢区(ZoneDungeon)就刷地牢守卫(NPC 68,秒杀),醉酒世界地牢入口往上 40 行内例外。所以没打骷髅王直接拒绝。
	//
	// 做法:扫全图找书(水矢只认 frameX 90;"全部书"只认背后是地牢墙的,不挖家里书架),交给 Harvest.StartKinds 的候选池模式
	// (挑走得到的最近一处、走标准寻路 RecedingNav → NavRunner,能用钩跑;挖完捡掉落;30 秒没进展拉黑换下一处)。进度看 /water_bolt_status。
	public static class WaterBolt
	{
		public const int BookFrame = 90;
		static readonly HashSet<int> WantWater = new() { ItemID.WaterBolt };
		static readonly HashSet<int> WantAll = new() { ItemID.WaterBolt, ItemID.Book };

		public sealed class Opts
		{
			public bool All;          // true = 地牢里所有书都挖(书 + 水矢);false = 只挖水矢那本
			public int Count = 1;     // 挖几处;0 = 全挖
			public bool Force;        // 骷髅王活着也去(测试用,会刷地牢守卫)
		}

		public static bool IsWaterBolt(Tile t) => t.HasTile && t.TileType == TileID.Books && t.TileFrameX == BookFrame;

		static bool IsDungeonBook(int x, int y)
		{
			var t = Main.tile[x, y];
			if (!t.HasTile || t.TileType != TileID.Books) return false;
			if (t.TileFrameX == BookFrame) return true;   // 水矢只有世界生成放,只会在地牢
			// 普通书:背后或下面平台那格是地牢墙才算(家里书架上的不挖)
			if (Main.wallDungeon[t.WallType]) return true;
			return Predicates.InBounds(x, y + 1) && Main.wallDungeon[Main.tile[x, y + 1].WallType];
		}

		// 全图扫:水矢书 / 地牢里所有书。Main thread
		public static List<(int x, int y)> Scan(bool all)
		{
			var list = new List<(int x, int y)>();
			for (int x = 1; x < Main.maxTilesX - 1; x++)
				for (int y = 1; y < Main.maxTilesY - 1; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || t.TileType != TileID.Books || t.IsActuated) continue;
					if (all ? IsDungeonBook(x, y) : t.TileFrameX == BookFrame) list.Add((x, y));
				}
			return list;
		}

		public static double WaterLine => (Main.worldSurface + Main.rockLayer) / 2.0;

		static int Have(Player p, int id)
		{
			int n = 0;
			for (int i = 0; i < 58; i++) if (p.inventory[i].type == id) n += p.inventory[i].stack;
			return n;
		}

		static string Guard(Player p)
		{
			if (p == null || !p.active || p.dead) return "no_player";
			if (!NPC.downedBoss3)
				return "skeletron_alive: 骷髅王还没打。打骷髅王之前进地牢会刷地牢守卫(秒杀),先打骷髅王(地牢门口的老人晚上对话召唤)";
			return "";
		}

		// /water_bolt 开工
		public static bool Start(Opts o, out string why)
		{
			var p = Main.LocalPlayer;
			why = Guard(p);
			if (why.Length > 0 && !(o.Force && why.StartsWith("skeletron"))) return false;
			why = "";
			if (ClearWay.PickSlot(p) < 0) { why = "no_pickaxe: 挖书要镐(什么镐都行)"; return false; }
			var cells = Scan(o.All);
			int found = cells.Count;
			var no = new Dictionary<string, int>();
			var ok = new List<(int x, int y)>();
			foreach (var c in cells)
				if (MineTable.Diggable(c.x, c.y, out string w)) ok.Add(c);
				else no[w] = no.GetValueOrDefault(w) + 1;
			if (found == 0)
			{
				why = o.All
					? "no_books: 地牢里没找到书(背后是地牢墙的 50 号书)"
					: "no_water_bolt: 这个世界地牢里没有水矢书了(1.4.5 每本书 1/50 是水矢,只在地下层中线以下,有的世界一本都没有)。"
					  + $"全世界还有地牢书 {Scan(true).Count} 本;要挖普通书给 {{\"all\":true}}";
				return false;
			}
			if (ok.Count == 0)
			{
				why = $"cannot_dig: 找到 {found} 本,都挖不了({string.Join("、", no.Select(kv => $"{kv.Key} {kv.Value}"))})";
				return false;
			}
			if (Harvest.IsRunning) Harvest.Stop("换成挖水矢");
			_all = o.All;
			_count = Math.Max(0, o.Count);
			_t0 = Main.GameUpdateCount;
			_tEnd = _mineT0 = _travelTicks = 0;
			_have0 = Have(p, ItemID.WaterBolt);
			_why = "";
			_deaths = _retries = 0;
			_wasDead = false;
			var near = ok.OrderBy(c => Dist(p, c)).First();
			DiagLog.Write($"[water_bolt] 开工:{(_all ? "地牢书" : "水矢")} {ok.Count}/{found} 本挖得动,要 {(_count > 0 ? _count + " 处" : "全部")};最近一本 ({near.x},{near.y}) 离 {Dist(p, near):0} 格"
				+ (NPC.downedBoss3 ? "" : " 【骷髅王活着,force】"));
			return Launch(p, out why);
		}

		// 【离地牢远先走到地牢入口】(11-22 实测:出生点出发 2740 列,钩跑到入口就 286 秒,
		// Harvest 单个目标走 300 秒没到就拉黑、6 分钟一个没拿到就收工,远路直接撞上限)。
		// 先用标准寻路(RecedingNav → NavRunner,钩跑/晶塔照常)走到入口,到了再交给 Harvest 挑最近的书
		static bool Launch(Player p, out string why)
		{
			why = "";
			if (FarFromDungeon(p))
			{
				_phase = Phase.Travel;
				_travelT0 = Main.GameUpdateCount;
				RecedingNav.Start(Main.dungeonX, Main.dungeonY, RecedingNav.Mode.Near, resumable: true);
				DiagLog.Write($"[water_bolt] 离地牢入口 ({Main.dungeonX},{Main.dungeonY}) 远,先走过去");
				return true;
			}
			return BeginMine(p, out why);
		}

		public enum Phase { Idle, Travel, Mine, Respawn, Done }
		static Phase _phase;
		static ulong _t0, _tEnd, _mineT0, _travelT0, _travelTicks;
		static int _have0, _count, _deaths, _retries, _respawnWait;
		static bool _all, _wasDead;
		static string _why = "";
		const int TravelMaxTicks = 60 * 900;   // 去入口最多 15 分钟
		// 【死了复活后接着去】(11-22 实测:大师地牢深处被愤怒骷髅怪 + 摔伤打死,Harvest 报 died 收工)。
		// "挖到为止":复活 2 秒后从出生点重新出发,最多重来 2 次
		const int MaxRetries = 2;

		static bool FarFromDungeon(Player p)
		{
			if (Main.dungeonX <= 0 || p.ZoneDungeon) return false;
			return Math.Abs(p.Center.X / 16f - Main.dungeonX) > 150 || Math.Abs(p.Center.Y / 16f - Main.dungeonY) > 150;
		}

		static bool BeginMine(Player p, out string why)
		{
			bool all = _all;
			var ok = Scan(all).Where(c => MineTable.Diggable(c.x, c.y, out string _)).ToList();
			string label = all ? "地牢书" : "水矢";
			if (_mineT0 == 0) _mineT0 = Main.GameUpdateCount;
			// 重来时只挖还差的(水矢按背包里多出来的算)
			int want = _count;
			if (!all && _count > 0) want = Math.Max(1, _count - Math.Max(0, Have(p, ItemID.WaterBolt) - _have0));
			if (ok.Count == 0) { why = all ? "no_books: 地牢里没有挖得动的书了" : "no_water_bolt: 没有挖得动的水矢书了"; Finish(why); return false; }
			if (!Harvest.StartKinds(ok, t => all ? t.HasTile && t.TileType == TileID.Books : IsWaterBolt(t), want, label, false, all ? WantAll : WantWater, out why,
				rescan: rr => Scan(all).Where(c => MineTable.Diggable(c.x, c.y, out string _)).ToList(), scanR: 9999, maxR: 9999))
			{
				Finish(why);
				return false;
			}
			_phase = Phase.Mine;
			return true;
		}

		static void Finish(string why)
		{
			_phase = Phase.Done;
			if (why != null) _why = why;
			if (_tEnd == 0) _tEnd = Main.GameUpdateCount;
		}

		// 每帧:去入口那段走完了就开挖;挖的时候/路上死了,复活后重来
		internal static void Tick()
		{
			if (_phase is Phase.Idle or Phase.Done) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead && !_wasDead && _phase is Phase.Travel or Phase.Mine)
			{
				_deaths++;
				DiagLog.Write($"[water_bolt] 死了(第 {_deaths} 次),阶段 {_phase}");
				if (_phase == Phase.Travel) { _travelTicks += Main.GameUpdateCount - _travelT0; RecedingNav.Stop(); }
				_phase = Phase.Respawn;
				_respawnWait = 0;
			}
			_wasDead = p.dead;

			if (_phase == Phase.Respawn)
			{
				if (p.dead || Harvest.IsRunning) return;
				if (++_respawnWait < 120) return;
				if (_retries >= MaxRetries) { Finish($"死了 {_deaths} 次,不再去"); DiagLog.Write($"[water_bolt] {_why}"); return; }
				_retries++;
				DiagLog.Write($"[water_bolt] 复活了,第 {_retries} 次重来");
				if (!Launch(p, out string w)) DiagLog.Write($"[water_bolt] 重来失败 {w}");
				return;
			}

			if (_phase == Phase.Mine)
			{
				if (Harvest.IsRunning) return;
				// Harvest 因为死亡收工的,上面 p.dead 那一帧已经转到 Respawn;到这里是真收工了
				Finish(Harvest.Outcome == "done" ? "" : $"{Harvest.Outcome}:{Harvest.Reason}");
				return;
			}

			// Travel
			if (p.dead) return;
			if (RecedingNav.Active && Main.GameUpdateCount - _travelT0 < TravelMaxTicks) return;
			bool arrived = RecedingNav.LastStop == "done" || !FarFromDungeon(p);
			double travel = (Main.GameUpdateCount - _travelT0) / 60.0;
			_travelTicks += Main.GameUpdateCount - _travelT0;
			if (RecedingNav.Active) { RecedingNav.Stop(); arrived = false; }
			if (!arrived)
			{
				Finish($"去地牢入口没走到({RecedingNav.LastStop}{(RecedingNav.LastDetail.Length > 0 ? ":" + RecedingNav.LastDetail : "")},走了 {travel:0} 秒)");
				DiagLog.Write($"[water_bolt] {_why}");
				return;
			}
			DiagLog.Write($"[water_bolt] 走到地牢入口 用 {travel:0} 秒,开始挖");
			if (!BeginMine(p, out string why)) DiagLog.Write($"[water_bolt] 开挖失败 {why}");
		}

		public static void Stop()
		{
			if (_phase == Phase.Travel) RecedingNav.Stop();
			if (_phase == Phase.Mine && Harvest.IsRunning) Harvest.Stop();
			if (_phase is Phase.Travel or Phase.Mine or Phase.Respawn) Finish("外部叫停");
		}

		static double Dist(Player p, (int x, int y) c) => Math.Sqrt(Sq(c.x - p.Center.X / 16f) + Sq(c.y - p.Center.Y / 16f));
		static double Sq(double v) => v * v;

		// 只查不挖:几本水矢书、在哪、离多远,地牢书一共几本,骷髅王打没打
		public static string CensusJson(int n)
		{
			var p = Main.LocalPlayer;
			var water = Scan(false);
			var books = Scan(true);
			var sb = new StringBuilder("{\"ok\":true");
			sb.Append(",\"skeletron_down\":").Append(NPC.downedBoss3 ? "true" : "false");
			sb.Append(",\"water_bolt_books\":").Append(water.Count);
			sb.Append(",\"dungeon_books\":").Append(books.Count);
			sb.Append(",\"water_line_y\":").Append((int)WaterLine);
			sb.Append(",\"have_water_bolt\":").Append(p == null ? 0 : Have(p, ItemID.WaterBolt));
			sb.Append(",\"dungeon\":[").Append(Main.dungeonX).Append(',').Append(Main.dungeonY).Append(']');
			sb.Append(",\"books\":[");
			bool first = true;
			foreach (var c in water.OrderBy(c => p == null ? 0 : Dist(p, c)).Take(Math.Max(1, n)))
			{
				if (!first) sb.Append(',');
				first = false;
				bool dig = MineTable.Diggable(c.x, c.y, out string w);
				sb.Append("{\"x\":").Append(c.x).Append(",\"y\":").Append(c.y)
				  .Append(",\"dist\":").Append(p == null ? 0 : Math.Round(Dist(p, c)))
				  .Append(",\"diggable\":").Append(dig ? "true" : "false");
				if (!dig) sb.Append(",\"why\":\"").Append(HttpServerSystem.JsonEscPublic(w)).Append('"');
				sb.Append('}');
			}
			sb.Append(']');
			if (!NPC.downedBoss3) sb.Append(",\"note\":\"骷髅王没打,进地牢会刷地牢守卫,/water_bolt 会拒绝\"");
			else if (water.Count == 0) sb.Append(",\"note\":\"这个世界地牢里没有水矢书\"");
			return sb.Append('}').ToString();
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			string h = Harvest.StatusJson();
			var sb = new StringBuilder("{\"ok\":true,\"water_bolt\":{");
			sb.Append("\"mode\":\"").Append(_all ? "all" : "water").Append('"');
			bool running = _phase is Phase.Travel or Phase.Mine or Phase.Respawn;
			ulong end = _tEnd > 0 ? _tEnd : Main.GameUpdateCount;
			sb.Append(",\"phase\":\"").Append(_phase.ToString().ToLowerInvariant()).Append('"');
			sb.Append(",\"running\":").Append(running ? "true" : "false");
			sb.Append(",\"elapsed_s\":").Append(_phase != Phase.Idle ? Math.Round((end - _t0) / 60.0, 1) : 0);
			ulong tt = _travelTicks + (_phase == Phase.Travel ? Main.GameUpdateCount - _travelT0 : 0);
			if (tt > 0) sb.Append(",\"travel_s\":").Append(Math.Round(tt / 60.0, 1));
			sb.Append(",\"deaths\":").Append(_deaths).Append(",\"retries\":").Append(_retries);
			if (_why.Length > 0) sb.Append(",\"why\":\"").Append(HttpServerSystem.JsonEscPublic(_why)).Append('"');
			int have = p == null ? 0 : Have(p, ItemID.WaterBolt);
			sb.Append(",\"have\":").Append(have).Append(",\"gained\":").Append(Math.Max(0, have - _have0));
			sb.Append("},\"harvest\":").Append(h).Append('}');
			return sb.ToString();
		}
	}

	public class WaterBoltSystem : ModSystem
	{
		public override void PostUpdateEverything()
		{
			if (Main.netMode != NetmodeID.Server) WaterBolt.Tick();
		}
	}

	internal static class WaterBoltHttp
	{
		public static bool Handles(string path) => path is "/water_bolt" or "/water_bolt_status" or "/water_bolt_find" or "/water_bolt_debug" or "/water_bolt_stop";

		static bool Flag(JsonElement o, string k) => o.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True
			|| (v.ValueKind == JsonValueKind.String && v.GetString() is "true" or "all" or "1"));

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

			if (path == "/water_bolt_status")
				return Game(() => (200, WaterBolt.StatusJson()));
			if (path == "/water_bolt_stop")
				return Game(() => { WaterBolt.Stop(); return (200, "{\"ok\":true}"); });
			// 【只给测试用,单人】{"skeletron":true|false} 改骷髅王打没打的世界标记(地牢守卫刷不刷只看这个)
			if (path == "/water_bolt_debug")
				return Game(() =>
				{
					if (Terraria.Main.netMode != NetmodeID.SinglePlayer) return (409, "{\"ok\":false,\"error\":\"singleplayer_only\"}");
					if (o.TryGetProperty("skeletron", out var sk) && sk.ValueKind is JsonValueKind.True or JsonValueKind.False) NPC.downedBoss3 = sk.GetBoolean();
					return (200, "{\"ok\":true,\"skeletron_down\":" + (NPC.downedBoss3 ? "true" : "false") + "}");
				});
			// {"find_only":true} 或 /water_bolt_find:只查不挖
			if (path == "/water_bolt_find" || Flag(o, "find_only") || Flag(o, "list"))
				return Game(() => (200, WaterBolt.CensusJson(Int(o, "n") ?? 10)), 5000);

			bool all = Flag(o, "all") || (o.TryGetProperty("books", out var b) && b.ValueKind == JsonValueKind.String && b.GetString() == "all");
			var opts = new WaterBolt.Opts { All = all, Count = Int(o, "count") ?? (all ? 0 : 1), Force = Flag(o, "force") };
			return Game(() =>
			{
				if (!WaterBolt.Start(opts, out string why))
				{
					string code = why.Split(':')[0];
					return (409, "{\"ok\":false,\"accepted\":false,\"error\":\"" + HttpServerSystem.JsonEscPublic(code) + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}");
				}
				return (200, "{\"ok\":true,\"accepted\":true,\"mode\":\"" + (opts.All ? "all" : "water") + "\",\"count\":" + opts.Count
					+ ",\"note\":\"走标准寻路去挖,挖完捡回来。进度 /water_bolt_status(或 /harvest_status),停 /harvest_stop\"}");
			}, 5000);
		}

		static (int Status, string Body) Game(Func<(int, string)> work, int timeoutMs = 2500) =>
			HttpServerSystem.OnMain(work, out var r, timeoutMs: timeoutMs) ? r
				: (503, "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"Game thread did not respond; the game may be paused.\"}");
	}
}
