using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.ObjectData;

namespace AiTerra
{
	// 【按种类找宝箱】(11-18 主播:"找到对应种类的宝箱,比如丛林箱子、冰雪箱子、普通木箱、金箱子、暗影箱子……用来快速找特定物品")。
	//
	// POST /find_chests
	//   {}                                   各种箱子全图各有几个、几个没人开过、最近的一个在哪(总览)
	//   {"kind":"ivy","n":10,"max_dist":800} 这种箱子,近的在前;kind 可以逗号分隔多个,中文也认(常春藤/冰冻/地牢/暗影……)
	//   {"item":"蜂膝弓"}                     ① 开过的箱子里有它的 ② 原版这东西一般出在哪种箱子(战利品表)③ 那种箱子最近还没开过的几个
	//   "unopened":true 只要没人开过的;"peek":true 连没开过的箱子里的东西也读(作弊,主播同意才用)
	// POST /chest_kinds   全部种类、中文名、在哪、主战利品
	// POST /chest_take {"x","y","item":"名字或id","count":N}  走过去(统一远路)→ 有钥匙就开锁 → 先拿这件 → 掏空剩下的 → 挖走箱子;keep_chest:true 只拿不挖
	//
	// 【读箱子内容的规矩】11-05 主播定过"开锁前读箱子内容算作弊"(DungeonChests 同口径)。默认只给【有人开过】的箱子的内容:
	//   有人开过 = 这个模组在跑时看见有玩家打开过它(ChestSeen 记在世界存档里,联机由服务器记),
	//             或者它原来是锁着的现在没锁了(地牢金箱/暗影箱/生物群系箱的锁只有开箱的人会去开)。
	// 【联机】原版只在玩家打开箱子时(消息 31 → 服务器回 40 条 32 + 33)把内容发给【这一个】客户端;别人改了箱子(32)服务器不转发。
	//   所以客户端 Main.chest 里只有自己上次打开时的快照,没开过的是空的,会过期。这里联机一律问服务器(包 214):
	//   服务器扫 Main.chest(全图、权威、当前内容),按发请求的玩家位置算距离,回物品 id;客户端按自己的语言出中文名。
	public static class ChestFinder
	{
		public const byte Pk = 214;
		const byte PkReq = 0, PkReply = 1, PkOpened = 2;

		// 自己的动作开箱(TreasureGrab.OpenAt)开、取、关常在同一帧,ChestSeen 每 5 帧看 Player.chest 会漏:开的时候直接记一笔。
		// 联机告诉服务器(账在服务器)
		public static void NoteOpened(int x, int y)
		{
			var p = Main.LocalPlayer;
			if (p == null) return;
			if (Main.netMode == NetmodeID.SinglePlayer) { ChestSeen.Note(x, y, p.name); return; }
			if (Main.netMode != NetmodeID.MultiplayerClient) return;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(PkOpened); pk.Write(0); pk.Write(x + "," + y);
			pk.Send();
		}
		const int MaxN = 30;

		// ======================= 种类表 =======================
		// 样式号 = frameX/36,名字核对过 tModLoader.dll 里 zh_Hans Legacy.json 的 LegacyChestType / LegacyChestType2
		public sealed class Kind
		{
			public string Key, Cn, Where;
			public string[] Alias;
			public Func<ushort, int, bool, bool> Is;   // (tileType, style, 背后是地牢墙) → 是不是这种
		}

		const ushort C1 = TileID.Containers, C2 = TileID.Containers2;

		public static readonly Kind[] Kinds =
		{
			new() { Key = "wood", Cn = "木箱", Where = "地表和浅层地下的木屋/地下小屋(也包括玩家自己放的木箱)", Alias = new[] { "木", "木箱", "宝箱", "地表", "普通" },
				Is = (t, s, d) => t == C1 && s == 0 && !d },
			// 467:4 = 死人宝箱(原版 DeadMansChestBiome 把一部分地下金箱换成它,外观、名字都是金箱,连着陷阱,开箱 WorldGen.IsChestRigged → 触发)
			new() { Key = "gold", Cn = "金箱", Where = "地下层/洞穴层的地下小屋、金字塔(地牢里的另算 dungeon);含死人宝箱", Alias = new[] { "金", "金箱", "金箱子", "地下金箱", "死人宝箱" },
				Is = (t, s, d) => ((t == C1 && (s == 1 || s == 2)) || (t == C2 && s == 4)) && !d },
			// 地牢墙上的木箱也算:轮换到金钥匙那一格,原版传的是 Style 0(木箱外观)
			new() { Key = "dungeon", Cn = "地牢金箱", Where = "地牢里(加锁金箱,要金钥匙,开一个消耗一把;装金钥匙的那个是木箱)", Alias = new[] { "地牢", "地牢箱", "地牢金箱", "dungeon_gold" },
				Is = (t, s, d) => t == C1 && (s == 0 || s == 1 || s == 2) && d },
			new() { Key = "dungeon_locked", Cn = "加锁金箱(还没开)", Where = "地牢里还锁着的金箱", Alias = new[] { "加锁金箱", "锁着的金箱", "locked_gold" },
				Is = (t, s, d) => t == C1 && s == 2 },
			new() { Key = "shadow", Cn = "暗影箱", Where = "地狱的废墟房子(加锁,要暗影钥匙,钥匙不消耗)", Alias = new[] { "暗影", "暗影箱", "地狱", "地狱箱", "加锁暗影箱" },
				Is = (t, s, d) => t == C1 && (s == 3 || s == 4) },
			new() { Key = "ivy", Cn = "常春藤箱", Where = "地下丛林", Alias = new[] { "常春藤", "常春藤箱", "丛林", "丛林箱", "丛林箱子", "jungle" },
				Is = (t, s, d) => t == C1 && s == 10 },
			new() { Key = "mahogany", Cn = "红木箱", Where = "丛林地表的红木小屋", Alias = new[] { "红木", "红木箱" },
				Is = (t, s, d) => t == C1 && s == 8 },
			new() { Key = "ice", Cn = "冰冻箱", Where = "地下冰雪(原版生成的是冰冻箱;冰雪箱多半是玩家放的)", Alias = new[] { "冰", "冰冻", "冰冻箱", "冰雪", "冰雪箱", "冰雪箱子", "frozen", "snow" },
				Is = (t, s, d) => t == C1 && (s == 11 || s == 22) && !d },
			new() { Key = "water", Cn = "水中箱", Where = "海底/地下水里", Alias = new[] { "水", "水中", "水中箱", "海", "海洋", "ocean" },
				Is = (t, s, d) => t == C1 && s == 17 },
			new() { Key = "sky", Cn = "天域箱", Where = "空岛的房子", Alias = new[] { "天域", "天域箱", "空岛", "天空", "floating_island", "skyware" },
				Is = (t, s, d) => t == C1 && s == 13 },
			new() { Key = "mushroom", Cn = "蘑菇箱", Where = "地下发光蘑菇地", Alias = new[] { "蘑菇", "蘑菇箱" },
				Is = (t, s, d) => t == C1 && s == 32 },
			new() { Key = "living", Cn = "生命木箱", Where = "生命树(大树)里面", Alias = new[] { "生命木", "生命木箱", "生命树", "大树", "living_wood" },
				Is = (t, s, d) => t == C1 && s == 12 },
			new() { Key = "web", Cn = "蛛丝箱", Where = "蜘蛛洞", Alias = new[] { "蛛丝", "蛛丝箱", "蜘蛛", "蜘蛛洞", "spider" },
				Is = (t, s, d) => t == C1 && s == 15 },
			new() { Key = "desert", Cn = "沙岩箱", Where = "地下沙漠", Alias = new[] { "沙漠", "沙岩", "沙岩箱", "地下沙漠", "sandstone" },
				Is = (t, s, d) => t == C2 && s == 10 },
			new() { Key = "granite", Cn = "花岗岩箱", Where = "花岗岩洞", Alias = new[] { "花岗岩", "花岗岩箱" },
				Is = (t, s, d) => t == C1 && s == 50 },
			new() { Key = "marble", Cn = "大理石箱", Where = "大理石洞", Alias = new[] { "大理石", "大理石箱" },
				Is = (t, s, d) => t == C1 && s == 51 },
			new() { Key = "lihzahrd", Cn = "丛林蜥蜴箱", Where = "丛林神庙(进门要神庙钥匙,打完世纪之花)", Alias = new[] { "蜥蜴", "丛林蜥蜴", "丛林蜥蜴箱", "神庙", "temple" },
				Is = (t, s, d) => t == C1 && s == 16 },
			new() { Key = "biome", Cn = "地牢生物群系箱", Where = "地牢深处(丛林/腐化/猩红/神圣/冰雪/沙漠箱,要对应生物群系钥匙,打完世纪之花才开得了)", Alias = new[] { "生物群系", "生物群系箱", "钥匙箱", "biome_chest" },
				Is = (t, s, d) => (t == C1 && s >= 18 && s <= 27 && (s >= 23 || d)) || (t == C2 && (s == 12 || s == 13)) },
		};

		static readonly Kind Other = new() { Key = "other", Cn = "其他箱子", Where = "玩家放的各种箱子、桶、垃圾桶等", Alias = Array.Empty<string>(), Is = (t, s, d) => true };

		public static Kind KindOf(ushort type, int style, bool dungeonWall)
		{
			foreach (var k in Kinds)
				if (k.Key != "dungeon_locked" && k.Is(type, style, dungeonWall)) return k;
			return Other;
		}

		public static Kind FindKind(string q)
		{
			q = (q ?? "").Trim().ToLowerInvariant();
			if (q.Length == 0) return null;
			if (q == "other" || q == "其他") return Other;
			foreach (var k in Kinds) if (k.Key == q || k.Cn == q) return k;
			foreach (var k in Kinds) if (k.Alias.Any(a => a.ToLowerInvariant() == q)) return k;
			return null;
		}

		static Kind ByKey(string key) => key == "other" ? Other : Kinds.FirstOrDefault(k => k.Key == key);

		// ======================= 锁和钥匙 =======================
		// 照原版 Player.TileInteractionsUse(11-18 核对 IL):默认金钥匙 327;暗影锁箱(frameX 144~178)暗影钥匙 329;
		// 生物群系锁箱(frameX 828~1006,样式 23~27)= 1533 + (样式-23):丛林/腐化/猩红/神圣/冰雪钥匙;Containers2 样式 13 沙漠钥匙 4714。
		// 除了暗影钥匙,开锁都消耗一把钥匙
		public static int KeyFor(int x, int y)
		{
			var t = Main.tile[x, y];
			if (!t.HasTile) return 0;
			if (t.TileType == C2) return TileObjectData.GetTileStyle(t) == 13 ? ItemID.DungeonDesertKey : ItemID.GoldenKey;
			if (t.TileType != C1) return ItemID.GoldenKey;
			if (t.TileFrameX >= 144 && t.TileFrameX <= 178) return ItemID.ShadowKey;
			if (t.TileFrameX >= 828 && t.TileFrameX <= 1006) return ItemID.JungleKey + (t.TileFrameX / 36 - 23);
			return ItemID.GoldenKey;
		}

		public static bool BiomeLock(int x, int y)
		{
			var t = Main.tile[x, y];
			return t.HasTile && ((t.TileType == C1 && t.TileFrameX >= 828 && t.TileFrameX <= 1006) || (t.TileType == C2 && TileObjectData.GetTileStyle(t) == 13));
		}

		// 【钥匙在哪、从哪来】(11-20 联机第六天 鱼 B:锁着的箱子只报"要金钥匙,身上没有",不说别处有没有)。
		// 查小鲸鱼/存钱罐、保险箱、护卫熔炉、虚空袋(没开自动用的)、账上的储物箱;都没有就说原版从哪来
		public static string KeyWhere(Player p, int key)
		{
			if (p == null || key <= 0) return "";
			var where = new List<string>();
			void Bank(Item[] items, string name, string how)
			{
				int n = 0;
				if (items != null) foreach (var it in items) if (it != null && !it.IsAir && it.type == key) n += it.stack;
				if (n > 0) where.Add($"{name}里有 {n} 把({how})");
			}
			Bank(p.bank.item, "小鲸鱼/存钱罐", "/pet_bank op=withdraw item=" + key);
			Bank(p.bank2.item, "保险箱", "走到保险箱开箱拿");
			Bank(p.bank3.item, "护卫熔炉", "走到护卫熔炉开箱拿");
			if (!p.useVoidBag()) Bank(p.bank4.item, "虚空袋", "虚空袋没开自动用,先把它打开或拿出来");
			try
			{
				int inChests = StashLedger.CountInChests(p, key);
				if (inChests > 0)
				{
					var at = StashLedger.Find(p, Lang.GetItemNameValue(key));
					where.Add($"家里储物箱有 {inChests} 把" + (at is { } a ? $"(最近的在 ({a.x},{a.y}),{a.dist} 格)" : "") + ",用 /stash_take 拿(name=" + Lang.GetItemNameValue(key) + ")");
				}
			}
			catch { }
			if (where.Count > 0) return "钥匙在:" + string.Join(";", where);
			string src = key switch
			{
				ItemID.GoldenKey => "金钥匙:地牢里的怪随机掉,地牢里也常有现成的一把(/find_chests 或 /mine_lookup 金钥匙);开一个锁箱用掉一把",
				ItemID.ShadowKey => "暗影钥匙:地牢里的金箱开出来,不消耗",
				ItemID.JungleKey or ItemID.CorruptionKey or ItemID.CrimsonKey or ItemID.HallowedKey or ItemID.FrozenKey or ItemID.DungeonDesertKey
					=> $"{Lang.GetItemNameValue(key)}:困难模式在对应环境打怪掉(很稀有),箱子要先打过世纪之花才开得了",
				_ => "",
			};
			return "身上、小鲸鱼、储物箱里都没有" + (src.Length > 0 ? ";" + src : "");
		}

		public static int CountKeys(Player p, int key)
		{
			int n = 0;
			for (int i = 0; i < 58; i++) if (p.inventory[i] is { } it && it.type == key) n += it.stack;
			if (p.useVoidBag()) for (int i = 0; i < 40; i++) if (p.bank4.item[i] is { } it && it.type == key) n += it.stack;
			return n;
		}

		static bool DungeonWallBehind(int x, int y)
		{
			for (int dx = 0; dx < 2; dx++)
				for (int dy = 0; dy < 2; dy++)
					if (WorldGen.InWorld(x + dx, y + dy) && Main.wallDungeon[Main.tile[x + dx, y + dy].WallType]) return true;
			return false;
		}

		// 原本锁着、现在没锁:只有开箱的人会去开锁(地牢金箱生成时全是加锁的,地狱暗影箱也是)
		static bool UnlockedNativeLock(ushort type, int style, bool dungeon) =>
			(type == C1 && style == 1 && dungeon) || (type == C1 && style == 3)
			|| (type == C1 && style >= 18 && style <= 22 && dungeon) || (type == C2 && style == 12 && dungeon);

		// 【自己家的箱子】(11-18 实测:家里一排储物箱被当成"没人开过的金箱/水中箱")。ChestSeen 是今天才有的,以前开过的都不知道。
		// 世界出生点、玩家的床、城镇 NPC 的家、晶塔附近的箱子算自己家的:内容可以读(自己的储物箱),不算"没开过"
		static List<(int X, int Y, int Rx, int Ry)> HomeAnchors()
		{
			var a = new List<(int, int, int, int)> { (Main.spawnTileX, Main.spawnTileY, 60, 35) };
			for (int i = 0; i < Main.maxPlayers; i++)
				if (Main.player[i] is { active: true } pl && pl.SpawnX >= 0 && pl.SpawnY >= 0) a.Add((pl.SpawnX, pl.SpawnY, 30, 20));
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i] is { active: true, townNPC: true, homeless: false } n && n.homeTileX > 0) a.Add((n.homeTileX, n.homeTileY, 25, 15));
			try { foreach (var py in Main.PylonSystem.Pylons) a.Add((py.PositionInTiles.X, py.PositionInTiles.Y, 25, 15)); } catch { }
			return a;
		}

		// 给 MineMulti(挖矿顺路开箱子,11-26)用:储物箱不碰
		public static List<(int X, int Y, int Rx, int Ry)> HomeAnchorsPublic() => HomeAnchors();
		public static bool AtHomePublic(List<(int X, int Y, int Rx, int Ry)> anchors, int x, int y) => AtHome(anchors, x, y);

		static bool AtHome(List<(int X, int Y, int Rx, int Ry)> anchors, int x, int y)
		{
			foreach (var h in anchors) if (Math.Abs(x - h.X) <= h.Rx && Math.Abs(y - h.Y) <= h.Ry) return true;
			return false;
		}

		// ======================= 服务器/单机:扫箱子 =======================
		// 请求(已经归一):种类 key 列表、物品 id、n、max_dist、peek、unopened_only、summary
		public sealed class Req
		{
			public string[] Kinds = Array.Empty<string>();
			public int Item;
			public int N = 10;
			public int MaxDist;
			public bool Peek, Unopened, Summary, Opened;
		}

		// 原始结果(只带 id,不带名字;联机由服务器做,语言按客户端的出)
		public sealed class RawChest
		{
			public int X { get; set; }
			public int Y { get; set; }
			public int T { get; set; }        // TileType
			public int S { get; set; }        // style
			public double D { get; set; }     // 距离(格)
			public bool Lk { get; set; }      // 锁着
			public bool Dg { get; set; }      // 背后地牢墙
			public bool Seen { get; set; }    // 有人开过
			public bool Home { get; set; }    // 自己家附近(储物箱)
			public string By { get; set; }    // 谁开过
			public bool Has { get; set; }     // 里面有要找的物品(读得到内容的才算)
			public int[] It { get; set; }     // type,stack,prefix 三个一组;读不到 = null
		}

		public sealed class RawKindCount
		{
			public string K { get; set; }
			public int Total { get; set; }
			public int Unseen { get; set; }
			public int Locked { get; set; }
			public int Home { get; set; }
			public int Opened { get; set; }   // 开过、还在地上、不是自己家的:过去挖走
			public RawChest NearOpened { get; set; }
			public RawChest Near { get; set; }
			public RawChest NearUnseen { get; set; }
		}

		public sealed class Raw
		{
			public bool Ok { get; set; } = true;
			public string Err { get; set; }
			public int Scanned { get; set; }
			public int Matched { get; set; }
			public int MatchedUnseen { get; set; }
			public List<RawChest> Chests { get; set; } = new();
			public List<RawChest> Holding { get; set; } = new();
			public List<RawKindCount> Counts { get; set; }
			public int[] From { get; set; }
		}

		static readonly JsonSerializerOptions RawJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

		// 主线程
		public static Raw Scan(Player p, Req q)
		{
			var raw = new Raw();
			if (p == null || !p.active) { raw.Ok = false; raw.Err = "no_player"; return raw; }
			float px = p.Center.X / 16f, py = p.Center.Y / 16f;
			raw.From = new[] { (int)px, (int)py };
			var want = new HashSet<string>(q.Kinds);
			var all = new List<(RawChest c, Kind k)>();
			var homes = HomeAnchors();
			for (int i = 0; i < Main.maxChests; i++)
			{
				var ch = Main.chest[i];
				if (ch == null || !WorldGen.InWorld(ch.x, ch.y)) continue;
				var tile = Main.tile[ch.x, ch.y];
				if (!tile.HasTile || (tile.TileType != C1 && tile.TileType != C2)) continue;
				int style = TileObjectData.GetTileStyle(tile);
				if (style < 0) style = tile.TileFrameX / 36;
				bool dg = DungeonWallBehind(ch.x, ch.y);
				var kind = KindOf(tile.TileType, style, dg);
				raw.Scanned++;
				string by = ChestSeen.Who(ch.x, ch.y);
				bool home = AtHome(homes, ch.x, ch.y);
				// 世界生成的箱子至少有一件(AddBuriedChest 里 while 格子数==0 重填),空的 = 被人搬空过(或者是玩家新放的空箱子),都没东西可找
				bool empty = ch.item == null || ch.item.All(it => it == null || it.IsAir || it.stack <= 0);
				bool seen = by != null || home || empty || UnlockedNativeLock(tile.TileType, style, dg);
				var rc = new RawChest
				{
					X = ch.x, Y = ch.y, T = tile.TileType, S = style, Dg = dg,
					D = Math.Round(Math.Sqrt((ch.x + 1 - px) * (ch.x + 1 - px) + (ch.y + 1 - py) * (ch.y + 1 - py)), 1),
					Lk = Chest.IsLocked(ch.x, ch.y), Seen = seen, By = by, Home = home,
				};
				bool readable = seen || q.Peek;
				if (readable && ch.item != null)
				{
					var its = new List<int>();
					foreach (var it in ch.item)
						if (it != null && !it.IsAir && it.stack > 0)
						{
							its.Add(it.type); its.Add(it.stack); its.Add(it.prefix);
							if (q.Item > 0 && it.type == q.Item) rc.Has = true;
						}
					rc.It = its.ToArray();
				}
				all.Add((rc, kind));
			}

			if (q.Summary)
			{
				raw.Counts = new List<RawKindCount>();
				foreach (var g in all.GroupBy(a => a.k.Key))
				{
					var list = g.Select(a => a.c).OrderBy(c => c.D).ToList();
					raw.Counts.Add(new RawKindCount
					{
						K = g.Key, Total = list.Count, Unseen = list.Count(c => !c.Seen), Locked = list.Count(c => c.Lk), Home = list.Count(c => c.Home),
						Opened = list.Count(c => c.Seen && !c.Home), NearOpened = Slim(list.FirstOrDefault(c => c.Seen && !c.Home)),
						Near = Slim(list.FirstOrDefault()), NearUnseen = Slim(list.FirstOrDefault(c => !c.Seen)),
					});
				}
				return raw;
			}

			// 装着要找的物品的(读得到的箱子里),不管种类
			if (q.Item > 0)
				raw.Holding = all.Where(a => a.c.Has && (q.MaxDist <= 0 || a.c.D <= q.MaxDist)).Select(a => a.c).OrderBy(c => c.D).Take(q.N).ToList();

			var match = all.Where(a => want.Count == 0 ? q.Item <= 0 : want.Contains(a.k.Key) || (want.Contains("dungeon_locked") && a.c.T == C1 && a.c.S == 2)).Select(a => a.c).ToList();
			raw.Matched = match.Count;
			raw.MatchedUnseen = match.Count(c => !c.Seen);
			raw.Chests = match.Where(c => (q.MaxDist <= 0 || c.D <= q.MaxDist) && (!q.Unopened || !c.Seen) && (!q.Opened || (c.Seen && !c.Home)))
				.OrderBy(c => c.D).Take(q.N).ToList();
			// 按物品找时,候选种类里的箱子不带内容(上面 Holding 已经列了装着的)
			return raw;
		}

		static RawChest Slim(RawChest c) => c == null ? null : new RawChest { X = c.X, Y = c.Y, T = c.T, S = c.S, D = c.D, Lk = c.Lk, Dg = c.Dg, Seen = c.Seen, By = c.By, Home = c.Home };

		// ======================= 联机:客户端问服务器 =======================
		static int _seq;
		static readonly ConcurrentDictionary<int, string> _replies = new();

		static void SendReq(int id, Req q)
		{
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(PkReq); pk.Write(id);
			pk.Write(JsonSerializer.Serialize(q, new JsonSerializerOptions { IncludeFields = true }));
			pk.Send();
		}

		public static void Receive(BinaryReader r, int sender)
		{
			byte op = r.ReadByte();
			int id = r.ReadInt32();
			string body = r.ReadString();
			if (op == PkOpened && Main.netMode == NetmodeID.Server)
			{
				var xy = body.Split(',');
				if (xy.Length == 2 && int.TryParse(xy[0], out int ox) && int.TryParse(xy[1], out int oy))
				{
					int ci = Chest.FindChest(ox, oy);
					if (ci >= 0 && Main.player[sender] is { } who) ChestSeen.Note(ox, oy, who.name);
				}
			}
			else if (op == PkReq && Main.netMode == NetmodeID.Server)
			{
				string reply;
				try
				{
					var q = JsonSerializer.Deserialize<Req>(body, new JsonSerializerOptions { IncludeFields = true }) ?? new Req();
					var raw = Scan(Main.player[sender], q);
					reply = JsonSerializer.Serialize(raw, RawJson);
					// 包上限 65535:装不下就砍掉物品明细
					if (Encoding.UTF8.GetByteCount(reply) > 60000)
					{
						foreach (var c in raw.Chests) c.It = null;
						reply = JsonSerializer.Serialize(raw, RawJson);
					}
				}
				catch (Exception e) { reply = JsonSerializer.Serialize(new Raw { Ok = false, Err = "server_error: " + e.Message }, RawJson); }
				var pk = ModContent.GetInstance<AiTerra>().GetPacket();
				pk.Write(Pk); pk.Write(PkReply); pk.Write(id); pk.Write(reply);
				pk.Send(sender);
			}
			else if (op == PkReply && Main.netMode == NetmodeID.MultiplayerClient)
				_replies[id] = body;
		}

		// HTTP 线程调用:单机在主线程扫;联机发包问服务器,在 HTTP 线程上等回包(最多 4 秒)
		static (Raw raw, string err) Fetch(Req q)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient)
			{
				if (!HttpServerSystem.OnMain(() => Scan(Main.LocalPlayer, q), out var r, 2500)) return (null, "game_busy");
				return (r, null);
			}
			if (MainThread.IsCurrent) return (null, "联机要从 HTTP 线程调(在游戏线程里等不到服务器回包)");
			int id = System.Threading.Interlocked.Increment(ref _seq);
			if (!HttpServerSystem.OnMain(() => { SendReq(id, q); return true; }, out _, 2500)) return (null, "game_busy");
			var sw = System.Diagnostics.Stopwatch.StartNew();
			while (sw.ElapsedMilliseconds < 4000)
			{
				if (_replies.TryRemove(id, out string body))
				{
					try { return (JsonSerializer.Deserialize<Raw>(body, RawJson), null); }
					catch (Exception e) { return (null, "bad_reply: " + e.Message); }
				}
				System.Threading.Thread.Sleep(15);
			}
			return (null, "server_timeout(服务器 4 秒没回;服务器的 AiTerra 是不是旧版?)");
		}

		// ======================= HTTP =======================
		public static bool Handles(string path) => path is "/find_chests" or "/find_chest" or "/chest_kinds" or "/chest_take" or "/chest_take_status" or "/chest_take_stop";

		static readonly JsonSerializerOptions OutJson = new()
		{
			Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
			DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
		};

		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, OutJson));
		static (int, string) Fail(string err, string detail = null, int status = 400) => (status, JsonSerializer.Serialize(new { ok = false, error = err, detail }, OutJson));

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind != JsonValueKind.Object) return Fail("bad_request");
				if (path == "/chest_kinds") return Ok(KindsTable());
				if (path == "/chest_take_status") return Game(() => (200, TreasureGrab.StatusJson()));
				if (path == "/chest_take_stop") return Game(() => { TreasureGrab.Stop(); return (200, TreasureGrab.StatusJson()); });
				if (path == "/chest_take") return Take(o);
				return Find(o);
			}
			catch (JsonException) { return Fail("bad_json"); }
			catch (ArgumentException e) { return Fail("bad_params", e.Message); }
			// 别的异常也回一句话,不再是空 body 的 500(11-20 bug 11)
			catch (Exception e) { DiagLog.Write($"[chest] {path} 出错:{e}"); return Fail("internal_error", e.GetType().Name + ": " + e.Message, 500); }
		}

		static (int, string) Game(Func<(int, string)> work) =>
			HttpServerSystem.OnMain(work, out var r, 2500) ? r : Fail("game_busy", null, 503);

		static string Str(JsonElement o, string k) =>
			o.TryGetProperty(k, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null : null;
		static int Int(JsonElement o, string k, int def)
		{
			var s = Str(o, k);
			return s != null && double.TryParse(s, out double d) ? (int)d : def;
		}
		static bool Bool(JsonElement o, string k) => o.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() == "true"));

		static List<string> KindList(JsonElement o)
		{
			var outp = new List<string>();
			if (!o.TryGetProperty("kind", out var v) && !o.TryGetProperty("kinds", out v)) return outp;
			IEnumerable<string> parts = v.ValueKind == JsonValueKind.Array
				? v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())
				: (v.ValueKind == JsonValueKind.String ? v.GetString() : "").Split(new[] { ',', '，', '|', '、', ' ' }, StringSplitOptions.RemoveEmptyEntries);
			foreach (var part in parts)
			{
				var k = FindKind(part);
				if (k == null) throw new ArgumentException($"不认识的箱子种类「{part}」。可选:{string.Join(" ", Kinds.Select(x => x.Key + "(" + x.Cn + ")"))} other any");
				if (!outp.Contains(k.Key)) outp.Add(k.Key);
			}
			return outp;
		}

		static int ResolveItem(string s, out string note)
		{
			note = null;
			if (string.IsNullOrWhiteSpace(s)) return 0;
			int t = HttpServerSystem.ResolveItemNamePublic(s.Trim());
			if (t > 0) return t;
			// 名字只是包含:挑最短的(蜂膝 → 蜂膝弓)
			string q = s.Trim();
			var cands = new List<int>();
			for (int i = 1; i < ItemID.Count; i++)
			{
				string n = Lang.GetItemNameValue(i);
				if (!string.IsNullOrEmpty(n) && n.Contains(q, StringComparison.OrdinalIgnoreCase)) cands.Add(i);
			}
			if (cands.Count == 0) return -1;
			cands = cands.OrderBy(i => Lang.GetItemNameValue(i).Length).ToList();
			if (cands.Count > 1) note = $"「{q}」不是完整名字,挑了 {Lang.GetItemNameValue(cands[0])}({cands[0]});也可能是:{string.Join("、", cands.Skip(1).Take(5).Select(i => Lang.GetItemNameValue(i) + "(" + i + ")"))}";
			return cands[0];
		}

		static (int, string) Find(JsonElement o)
		{
			var kinds = KindList(o);
			bool any = kinds.Count == 0 && (Str(o, "kind") ?? "").Trim().ToLowerInvariant() is "any" or "all" or "全部";
			string itemText = Str(o, "item") ?? Str(o, "name");
			int item = 0; string itemNote = null;
			if (!string.IsNullOrWhiteSpace(itemText))
			{
				bool okItem = HttpServerSystem.OnMain(() => ResolveItem(itemText, out itemNote), out item, 2500);
				if (!okItem) return Fail("game_busy", null, 503);
				if (item <= 0) return Fail("unknown_item", $"认不出物品「{itemText}」,换个名字或给 id");
			}
			int n = Math.Clamp(Int(o, "n", 10), 1, MaxN);
			var q = new Req { N = n, MaxDist = Math.Max(0, Int(o, "max_dist", 0)), Peek = Bool(o, "peek"), Unopened = Bool(o, "unopened"), Opened = Bool(o, "opened"), Item = item };

			// 按物品找:原版战利品表里它出在哪几种箱子,那几种也一起找(只给没开过的)
			List<ChestLoot.Source> sources = null;
			if (item > 0)
			{
				sources = ChestLoot.SourcesOf(item);
				if (kinds.Count == 0)
				{
					foreach (var s in sources) if (!kinds.Contains(s.Kind)) kinds.Add(s.Kind);
					q.Unopened = true;
				}
			}
			if (kinds.Count == 0 && !any && item <= 0 && q.Opened) any = true;   // {"opened":true} 不给种类 = 所有种类里开过没挖的
			if (kinds.Count == 0 && !any && item <= 0) q.Summary = true;
			if (any) kinds = Kinds.Select(k => k.Key).Append("other").ToList();
			q.Kinds = kinds.ToArray();

			var (raw, err) = Fetch(q);
			if (raw == null) return Fail(err.StartsWith("game_busy") ? "game_busy" : "scan_failed", err, 503);
			if (!raw.Ok) return Fail(raw.Err ?? "scan_failed");

			string res = null;
			HttpServerSystem.OnMain(() => Render(raw, q, item, itemNote, sources), out res, 2500);
			if (res == null) return Fail("game_busy", null, 503);
			// 【go:true 真的去拿】(11-26 P2-12 克:以前 go 被静默忽略,VoidBag.NoBagWhy 却写着"带 go 去拿")。
			// 按物品找时,挑最近一个确实装着它(has_item)、没锁或有钥匙的箱子,转给 /chest_take {x,y,item}
			if (Bool(o, "go"))
			{
				if (item <= 0) return Fail("bad_params", "go 要和 item 一起用:{\"item\":\"虚空袋\",\"go\":true};按种类找的箱子用返回里的 take 去开");
				var hit = raw.Chests?.FirstOrDefault(c => c.Has && !c.Lk) ?? raw.Chests?.FirstOrDefault(c => c.Has);
				if (hit == null) return (200, res.TrimEnd('}') + ",\"go\":false,\"go_note\":\"没找到确定装着它的箱子(没开过的箱子不读内容),没去;看 chests 里的 take\"}");
				using var td = JsonDocument.Parse(JsonSerializer.Serialize(new { x = hit.X, y = hit.Y, item = itemText }));
				var (ts, tb) = Take(td.RootElement);
				return (ts, "{\"ok\":" + (ts == 200 ? "true" : "false") + ",\"go\":true,\"chest\":[" + hit.X + "," + hit.Y + "],\"take\":" + tb + "}");
			}
			return (200, res);
		}

		// ======================= 出结果(客户端语言) =======================
		static string KeyName(int key) => key switch
		{
			ItemID.GoldenKey => "金钥匙",
			ItemID.ShadowKey => "暗影钥匙",
			_ => Lang.GetItemNameValue(key),
		};

		static string ChestName(int t, int s)
		{
			try
			{
				var tbl = t == C2 ? Lang.chestType2 : Lang.chestType;
				if (s >= 0 && s < tbl.Length && !string.IsNullOrEmpty(tbl[s]?.Value) && !tbl[s].Value.Contains("{$")) return tbl[s].Value;
			}
			catch { }
			if (t == C2 && s == 4) return "死人宝箱(金箱外观)";
			if (t == C2) return s switch { 10 => "沙岩箱", 12 => "沙漠箱", 13 => "加锁沙漠箱", _ => "箱子(467:" + s + ")" };
			return "箱子(" + s + ")";
		}

		static object ChestOut(RawChest c, Player p, string itemText, bool forHolding)
		{
			var kind = KindOf((ushort)c.T, c.S, c.Dg);
			int key = c.Lk ? KeyFor(c.X, c.Y) : 0;
			int haveKeys = key > 0 && p != null ? CountKeys(p, key) : 0;
			List<string> items = null;
			if (c.It != null)
			{
				items = new List<string>();
				for (int i = 0; i + 2 < c.It.Length; i += 3)
				{
					string nm = Lang.GetItemNameValue(c.It[i]);
					if (c.It[i + 2] > 0)
					{
						string pre = Lang.prefix[c.It[i + 2]].Value;
						if (!string.IsNullOrEmpty(pre)) nm = pre + nm;
					}
					items.Add(c.It[i + 1] > 1 ? $"{nm} x{c.It[i + 1]}" : nm);
				}
			}
			string state = c.Lk ? (c.Seen ? "锁着(有人开过又锁上?)" : "锁着,没人开过")
				: c.Home && string.IsNullOrEmpty(c.By) ? "自己家附近的箱子(当储物箱看)"
				: !c.Seen ? "没人开过(内容不读,走过去开才知道)"
				: items != null && items.Count == 0 ? "开过,已经搬空" : "开过";
			bool stash = Main.netMode != NetmodeID.Server && StashLedger.Knows(c.X, c.Y);
			string take = $"/chest_take {{\"x\":{c.X},\"y\":{c.Y}" + (forHolding && itemText != null ? $",\"item\":\"{itemText}\"" : "") + "}";
			return new
			{
				x = c.X, y = c.Y, dist = c.D,
				kind = kind.Key, name = ChestName(c.T, c.S),
				locked = c.Lk,
				key = key > 0 ? $"{KeyName(key)}(身上{haveKeys}把{(key == ItemID.ShadowKey ? ",不消耗" : ",开一个用掉一把")}{(BiomeLock(c.X, c.Y) && !NPC.downedPlantBoss ? ",要先打过世纪之花" : "")})" : null,
				state,
				opened_by = string.IsNullOrEmpty(c.By) ? null : c.By,
				stash = stash ? true : (bool?)null,
				trap = c.T == C2 && c.S == 4 ? "死人宝箱:原版开箱会触发连着的陷阱(爆炸/飞镖/巨石),联机开一定触发。先看周围电线,或者开完立刻跑" : null,
				items,
				has_item = c.Has ? true : (bool?)null,
				take = c.Lk && haveKeys <= 0 ? null : take,
			};
		}

		static string Render(Raw raw, Req q, int item, string itemNote, List<ChestLoot.Source> sources)
		{
			var p = Main.LocalPlayer;
			string itemName = item > 0 ? Lang.GetItemNameValue(item) : null;
			string mode = q.Peek ? "peek(没开过的也读了,作弊)" : "只读有人开过的箱子";
			if (q.Summary)
			{
				var kinds = raw.Counts.OrderBy(c => Array.FindIndex(Kinds, k => k.Key == c.K) is int i && i >= 0 ? i : 999).Select(c =>
				{
					var k = ByKey(c.K) ?? Other;
					var near = c.NearUnseen ?? c.Near;
					return new
					{
						kind = c.K, name = k.Cn, where = k.Where, total = c.Total, unopened = c.Unseen, locked = c.Locked, at_home = c.Home > 0 ? c.Home : (int?)null,
						opened_left = c.Opened > 0 ? c.Opened : (int?)null,
						nearest_opened = c.NearOpened == null ? null : new { x = c.NearOpened.X, y = c.NearOpened.Y, dist = c.NearOpened.D },
						nearest = near == null ? null : new { x = near.X, y = near.Y, dist = near.D, opened = near.Seen, name = ChestName(near.T, near.S) },
						loot = ChestLoot.Brief(c.K),
					};
				});
				return JsonSerializer.Serialize(new
				{
					ok = true, scanned = raw.Scanned, from = raw.From, kinds,
					note = "nearest 优先给没人开过的那种里最近的一个;at_home 是家/NPC房子/晶塔附近的储物箱(不算没开过);opened_left 是开过、还没挖走的(含空箱子),{\"opened\":true} 列出来,发 take 过去掏空挖走。查一种:{\"kind\":\"ivy\"};找东西:{\"item\":\"名字\"}。联机数据来自服务器(全图、当前)。",
				}, OutJson);
			}
			var chests = raw.Chests.Select(c => ChestOut(c, p, itemName, false)).ToList();
			var holding = raw.Holding.Select(c => ChestOut(c, p, itemName, true)).ToList();
			string hint = null;
			if (item > 0)
			{
				hint = sources.Count == 0
					? $"{itemName} 不在原版箱子的主战利品表里(表只收各种箱子的主战利品和代表性附加物;药水、锭、箭、钱这类次要物品哪种箱子都可能有)。是装备/武器的话多半要打怪、合成或买"
					: $"{itemName} 原版出在:" + string.Join(";", sources.GroupBy(s => s.Note).Select(g => $"{string.Join("、", g.Select(s => ByKey(s.Kind)?.Cn ?? s.Kind))}({g.Key})"));
			}
			var loot = q.Kinds.Distinct().Where(k => item <= 0).Select(k => new { kind = k, name = (ByKey(k) ?? Other).Cn, where = (ByKey(k) ?? Other).Where, loot = ChestLoot.Brief(k) }).ToList();
			return JsonSerializer.Serialize(new
			{
				ok = true, mode, from = raw.From,
				item = item > 0 ? new { id = item, name = itemName, note = itemNote } : null,
				hint,
				holding = item > 0 ? holding : null,
				holding_note = item > 0 ? (holding.Count == 0 ? $"开过的箱子里没有 {itemName}" : $"这几个开过的箱子里有 {itemName},直接发 take 那条") : null,
				matched = raw.Matched, matched_unopened = raw.MatchedUnseen,
				chests,
				chests_note = item > 0 && chests.Count > 0 ? $"这几个是 {itemName} 可能出的那几种箱子里最近的、还没人开过的:每个都不保证有(看 hint 的概率),发 take 那条走过去开、全取" : null,
				loot = loot.Count > 0 ? loot : null,
			}, OutJson);
		}

		static object KindsTable() => new
		{
			ok = true,
			kinds = Kinds.Select(k => new { kind = k.Key, name = k.Cn, where = k.Where, alias = k.Alias, loot = ChestLoot.Brief(k.Key) }),
			rule = "默认只读有人开过的箱子的内容(11-05 主播:开锁前读内容算作弊)。peek:true 才读没开过的。",
		};

		// ======================= 去拿 =======================
		static (int, string) Take(JsonElement o)
		{
			int x = Int(o, "x", int.MinValue), y = Int(o, "y", int.MinValue);
			if (x == int.MinValue || y == int.MinValue) return Fail("bad_params", "要 x、y(箱子任意一格)");
			string itemText = Str(o, "item") ?? Str(o, "name");
			int count = Int(o, "count", int.MaxValue);
			bool keep = Bool(o, "keep_chest");
			return Game(() =>
			{
				// 【上一个还没完就回 busy】(11-20 联机第六天 bug 11:连发 /chest_take 回空 body 的 500)。
				// 以前先改 KeepChest/过滤再 Start,Start 才报 busy —— 第二次的 keep_chest 会改到正在跑的那一趟头上(可能把储物箱挖走)
				if (TreasureGrab.IsRunning)
				{
					var (bx, by) = TreasureGrab.At;
					return Fail("busy", $"上一个 /chest_take(箱子 ({bx},{by}))还在跑,等 task_done 或 /chest_take_status 结束再发;要换就先 /chest_take_stop", 409);
				}
				int item = 0; string note = null;
				if (!string.IsNullOrWhiteSpace(itemText))
				{
					item = ResolveItem(itemText, out note);
					if (item <= 0) return Fail("unknown_item", $"认不出物品「{itemText}」");
				}
				// 11-30 bug 9:认箱子改走 ResolveChest(2x2 任一格都认;给的格不是就就近几格找;联机客户端这一片还没加载就照坐标走过去)
				string bad = ResolveChest(x, y, out int ax, out int ay, out string resolveNote);
				if (bad != null) return Fail("no_chest", bad);
				// 锁着的:先看钥匙,别走几百格过去才发现开不了
				if (Chest.IsLocked(ax, ay))
				{
					int key = KeyFor(ax, ay);
					if (BiomeLock(ax, ay) && !NPC.downedPlantBoss) return Fail("locked", "生物群系箱要先打过世纪之花才开得了");
					if (CountKeys(Main.LocalPlayer, key) <= 0) return Fail("locked", $"锁着,要{KeyName(key)},身上没有。{KeyWhere(Main.LocalPlayer, key)}");
				}
				// 11-25 克 8:从家里储物箱拿药水,背包满,/chest_take 照"开过的箱子"那套把整箱杂物都掏进背包("其余掏空了"),
				// 紧接着自动存箱又把背包里的药水存回箱子。家/NPC 房子/晶塔附近的箱子是自己的储物箱:只拿点名的那件,不掏空、不挖;没点名就不动
				string homeNote = null;
				if (AtHome(HomeAnchors(), ax, ay))
				{
					if (item <= 0) return Fail("home_chest", $"({ax},{ay}) 是家里的储物箱:要点名拿什么({{\"item\":\"名字\",\"count\":N}}),不整箱掏空");
					if (!keep) homeNote = "家里的储物箱:只拿这件,不掏空、不挖";
					keep = true;
				}
				TreasureGrab.KeepChest = keep;   // 主播 11-18:开过的箱子要挖走。拿完指定的照样掏空、挖箱子;keep_chest:true 只拿这件不挖
				TreasureGrab.SetFilter(item, count == int.MaxValue ? 0 : count);
				if (!TreasureGrab.Start(ax, ay, out string why)) { TreasureGrab.SetFilter(0, 0); return Fail("cannot_start", why); }
				return Ok(new { ok = true, accepted = true, x = ax, y = ay, item = item > 0 ? Lang.GetItemNameValue(item) : "全部", item_note = note, home = homeNote, chest_note = resolveNote, poll = "/chest_take_status" });
			});
		}

		// ───── 11-30 传奇档 bug 9:find_chests 的坐标 chest_take 不认 ─────
		// 鱼:/find_chests {"kind":"gold"} 报 (3133,670) 没开过的金箱,/chest_take {"x":3133,"y":670} 回「(3133,670) 不是箱子」。
		// 两边坐标口径其实一样:find_chests 报的是 Main.chest 的 x/y = 箱子左上角(Chest.FindChest 要的锚点),chest_take 也先 TopLeft 归一。
		// 对不上的原因是【数据来源不同】:联机时 find_chests 在服务器上扫(全图、当前),chest_take 在客户端判 Main.tile ——
		// 离人远、客户端还没收到那一片(section)的物块时,Main.tile 那格是空的,就报"不是箱子"。现在:
		//   · 客户端那一片没加载:不判,照坐标走过去(TreasureGrab 到了跟前开箱时会再按左上角归一);
		//   · 给的那格就是箱子(2x2 任一格):归一到左上角;
		//   · 不是:就近 NearCells 格内找最近的箱子格,归一到它的左上角,chest_note 里说清楚改成了哪个;
		//   · 还没有:报附近(NearbyCols×NearbyRows 内、客户端加载了的)最近几个箱子在哪
		const int NearCells = 3, NearbyCols = 60, NearbyRows = 40;

		static bool SectionReady(int x, int y) =>
			Main.netMode != NetmodeID.MultiplayerClient || Main.sectionManager.SectionLoaded(Netplay.GetSectionX(x), Netplay.GetSectionY(y));

		static bool ContainerAt(int x, int y) =>
			WorldGen.InWorld(x, y) && Main.tile[x, y].HasTile && Main.tileContainer[Main.tile[x, y].TileType];

		static (int x, int y) AnchorOf(int x, int y)
		{
			var a = TileObjectData.TopLeft(x, y);
			return (a.X >= 0 ? a.X : x, a.Y >= 0 ? a.Y : y);
		}

		// 返回 null = 认到了(ax/ay 是左上角,note 是给调用方的说明,可以是 null);否则是报错原因
		static string ResolveChest(int x, int y, out int ax, out int ay, out string note)
		{
			ax = x; ay = y; note = null;
			if (!WorldGen.InWorld(x, y)) return $"({x},{y}) 不在世界里";
			if (!SectionReady(x, y))
			{
				note = $"({x},{y}) 离得远,这一片客户端还没加载,看不到是不是箱子;按坐标(/find_chests 给的是左上角)走过去,到了再认、再开";
				return null;
			}
			if (ContainerAt(x, y)) { (ax, ay) = AnchorOf(x, y); return null; }
			int best = int.MaxValue;
			for (int dy = -NearCells; dy <= NearCells; dy++)
				for (int dx = -NearCells; dx <= NearCells; dx++)
				{
					int cx = x + dx, cy = y + dy;
					if (!ContainerAt(cx, cy)) continue;
					int d = Math.Abs(dx) + Math.Abs(dy);
					if (d >= best) continue;
					best = d; (ax, ay) = AnchorOf(cx, cy);
				}
			if (best < int.MaxValue)
			{
				note = $"({x},{y}) 本身不是箱子,旁边 ({ax},{ay})(左上角)是,按它开";
				return null;
			}
			return $"({x},{y}) 不是箱子,附近 {NearCells} 格内也没有。" + NearestChests(x, y);
		}

		// 附近(客户端加载了的)最近几个箱子的左上角
		static string NearestChests(int x, int y)
		{
			var seen = new HashSet<(int, int)>();
			var list = new List<(int x, int y, int d)>();
			for (int cy = y - NearbyRows; cy <= y + NearbyRows; cy++)
				for (int cx = x - NearbyCols; cx <= x + NearbyCols; cx++)
				{
					if (!ContainerAt(cx, cy)) continue;
					var a = AnchorOf(cx, cy);
					if (!seen.Add(a)) continue;
					list.Add((a.x, a.y, Math.Max(Math.Abs(a.x - x), Math.Abs(a.y - y))));
				}
			if (list.Count == 0)
				return $"左右 {NearbyCols}、上下 {NearbyRows} 格内客户端看得到的箱子一个都没有(箱子可能被挖走了)。重新 /find_chests 看看(联机数据来自服务器,是现在的)";
			return "最近的箱子:" + string.Join(";", list.OrderBy(c => c.d).Take(3).Select(c => $"({c.x},{c.y}) 离给的坐标 {c.d} 格"))
				+ "。要开哪个就把它的坐标发给 /chest_take";
		}
	}

	// 【谁开过哪个箱子】。单机看本地玩家,联机在服务器看所有玩家的 Player.chest(原版开箱时服务器设它,消息 31)。
	// 跟着世界存档(联机是服务器的存档;客户端的 SaveWorldData 不跑,也用不着)
	public class ChestSeen : ModSystem
	{
		static Dictionary<(int, int), string> _seen = new();
		static readonly object _lock = new();

		public static string Who(int x, int y)
		{
			lock (_lock) return _seen.TryGetValue((x, y), out var s) ? s : null;
		}

		public static void Note(int x, int y, string who)
		{
			who = string.IsNullOrWhiteSpace(who) ? "?" : who.Replace(",", " ");
			lock (_lock)
			{
				if (_seen.TryGetValue((x, y), out var s))
				{
					if (s.Split(',').Contains(who)) return;
					_seen[(x, y)] = s + "," + who;
				}
				else _seen[(x, y)] = who;
			}
			DiagLog.Write($"[chests] 记下 {who} 开过箱子 ({x},{y})");
		}

		public override void PostUpdateEverything()
		{
			if (Main.netMode == NetmodeID.MultiplayerClient || Main.GameUpdateCount % 5 != 0) return;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl == null || !pl.active || pl.chest < 0 || pl.chest >= Main.maxChests) continue;
				var ch = Main.chest[pl.chest];
				if (ch == null) continue;
				string who = Who(ch.x, ch.y);
				if (who == null || !who.Split(',').Contains(pl.name)) Note(ch.x, ch.y, pl.name);
				if (Main.netMode == NetmodeID.SinglePlayer) break;
			}
		}

		public override void SaveWorldData(TagCompound tag)
		{
			lock (_lock)
			{
				tag["tb_chest_seen_xy"] = _seen.Keys.SelectMany(k => new[] { k.Item1, k.Item2 }).ToArray();
				tag["tb_chest_seen_who"] = _seen.Values.ToList();
			}
		}

		public override void LoadWorldData(TagCompound tag)
		{
			var d = new Dictionary<(int, int), string>();
			if (tag.ContainsKey("tb_chest_seen_xy") && tag.ContainsKey("tb_chest_seen_who"))
			{
				var xy = tag.GetIntArray("tb_chest_seen_xy");
				var who = tag.GetList<string>("tb_chest_seen_who");
				for (int i = 0; i * 2 + 1 < xy.Length && i < who.Count; i++) d[(xy[i * 2], xy[i * 2 + 1])] = who[i];
			}
			lock (_lock) _seen = d;
		}

		public override void ClearWorld() { lock (_lock) _seen = new(); }
	}
}
