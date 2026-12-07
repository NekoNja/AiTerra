using System;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.ID;

namespace AiTerra
{
	// /state 的数据来源:每帧 PostUpdate 末尾拍一张快照交给 HTTP 线程。
	// 这里只读游戏状态,不改任何东西。字段口径(格/像素、窗口大小、排序)插件和寻路都在用,改之前先看 StateSerializer
	public partial class StateSnapshotPlayer
	{
		// 地形窗口:以人所在格为中心 120 列 × 70 行。tiles/objects/detected_tiles/掉落物都按这个框
		const int ViewCols = 120, ViewRows = 70;
		// 敌人框比地形窗口宽:左右 60 格、上下 36 格(像素)
		const float FoeReachX = 60 * 16f, FoeReachY = 36 * 16f;
		// stations_around 的扫描半径(格,切比雪夫距离)
		const int StationScan = 35;

		Snapshot CaptureSnapshot()
		{
			Player p = Player;
			var snap = new Snapshot();
			snap.Tick = (long)Main.GameUpdateCount;
			snap.Player = DescribeBody(p);
			snap.World = DescribeWorld(p);
			snap.Equipment = DescribeGear(p);
			snap.Camera = new CameraSnapshot();
			snap.Camera.Zoom = Main.GameZoomTarget;
			snap.Camera.ScreenWidth = Main.screenWidth;
			snap.Camera.ScreenHeight = Main.screenHeight;
			snap.Camera.ScreenPosX = Main.screenPosition.X;
			snap.Camera.ScreenPosY = Main.screenPosition.Y;
			snap.WalkToEdgeDone = false;   // /walk_to_edge 12-04 已删,字段还在(插件可能读)
			snap.Movement = DescribeMotion(p);
			snap.Buffs = ListBuffs(p);
			snap.Enemies = ListFoes(p);
			snap.TownNpcs = ListTownsfolk();
			snap.Tiles = EncodeTileWindow(p);
			snap.Objects = ListWorldObjects(p);
			snap.DroppedItems = ListGroundItems(p);
			snap.NearbyStations = StationsInCraftReach(p);
			snap.StationsAround = StationsInScan(p);
			snap.AvailableRecipes = ListCraftable();
			snap.DetectedTiles = FindSandstone(p);
			return snap;
		}

		// 人身上那一格(中心点落在哪格)。窗口、站点距离都以它为原点
		static (int x, int y) BodyTile(Player p)
			=> ((int)((p.position.X + p.width / 2f) / 16f), (int)((p.position.Y + p.height / 2f) / 16f));

		static bool InWorld(int x, int y) => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;

		// ---------------- 人物 ----------------

		PlayerSnapshot DescribeBody(Player p)
		{
			var s = new PlayerSnapshot();
			s.PosX = p.position.X; s.PosY = p.position.Y;
			s.VelX = p.velocity.X; s.VelY = p.velocity.Y;
			s.Width = p.width; s.Height = p.height;
			s.Direction = p.direction < 0 ? "left" : "right";
			s.OnGround = p.velocity.Y == 0f;
			s.InLiquid = p.wet;
			s.Hp = p.statLife; s.MaxHp = p.statLifeMax2;
			s.Mana = p.statMana; s.MaxMana = p.statManaMax2;
			s.Defense = p.statDefense;
			s.DashType = p.dashType; s.DashDelay = p.dashDelay;
			s.MinionSlots = (int)p.slotsMinions; s.MaxMinionSlots = p.maxMinions;
			s.Biome = BiomeOf(p);
			s.Layer = DepthOf(p);
			s.Zones = ActiveZones(p);
			s.WorldSurface = (int)Main.worldSurface;
			s.RockLayer = (int)Main.rockLayer;
			// 背包+钱币栏的铜币数,封顶 int(白金攒多了会溢出);能花的总数另算(含存钱罐/保险箱/虚空袋)
			long pocket = Terraria.Utils.CoinsCount(out _, p.inventory);
			s.Coins = pocket > int.MaxValue ? int.MaxValue : (int)pocket;
			s.MoneyTotal = Shop.Money(p);
			return s;
		}

		// 只报一个群系:按这个先后挑第一个成立的。地下的丛林算 jungle,不算 cavern
		static string BiomeOf(Player p) => p switch
		{
			{ ZoneJungle: true } => "jungle",
			{ ZoneDungeon: true } => "dungeon",
			{ ZoneCorrupt: true } => "corruption",
			{ ZoneCrimson: true } => "crimson",
			{ ZoneHallow: true } => "hallow",
			{ ZoneSnow: true } => "snow",
			{ ZoneDesert: true } => "desert",
			{ ZoneBeach: true } => "ocean",
			{ ZoneUnderworldHeight: true } => "underworld",
			{ ZoneRockLayerHeight: true } => "cavern",
			{ ZoneDirtLayerHeight: true } => "underground",
			{ ZoneSkyHeight: true } => "sky",
			_ => "forest",
		};

		// 原版高度层(11-19 克 bug 19):魂只在 cavern 层刷,只看 biome 分不出来
		static string DepthOf(Player p) => p switch
		{
			{ ZoneUnderworldHeight: true } => "hell",
			{ ZoneRockLayerHeight: true } => "cavern",
			{ ZoneDirtLayerHeight: true } => "underground",
			{ ZoneSkyHeight: true } => "sky",
			_ => "surface",
		};

		// 所有成立的 Zone 标志(丛林+洞穴层这种组合 biome 一个字段表达不了);一个都没有就是 forest
		static string[] ActiveZones(Player p)
		{
			(bool on, string id)[] flags =
			{
				(p.ZoneJungle, "jungle"), (p.ZoneDungeon, "dungeon"), (p.ZoneCorrupt, "corruption"),
				(p.ZoneCrimson, "crimson"), (p.ZoneHallow, "hallow"), (p.ZoneSnow, "snow"),
				(p.ZoneDesert, "desert"), (p.ZoneUndergroundDesert, "underground_desert"), (p.ZoneBeach, "ocean"),
				(p.ZoneGlowshroom, "mushroom"), (p.ZoneMeteor, "meteor"), (p.ZoneGranite, "granite"),
				(p.ZoneMarble, "marble"), (p.ZoneHive, "hive"), (p.ZoneLihzhardTemple, "temple"),
				(p.ZoneShimmer, "shimmer"), (p.ZoneGraveyard, "graveyard"), (p.ZoneSandstorm, "sandstorm"),
				(p.ZoneTowerSolar, "tower_solar"), (p.ZoneTowerVortex, "tower_vortex"),
				(p.ZoneTowerNebula, "tower_nebula"), (p.ZoneTowerStardust, "tower_stardust"),
			};
			string[] on = flags.Where(f => f.on).Select(f => f.id).ToArray();
			return on.Length > 0 ? on : new[] { "forest" };
		}

		static MovementSnapshot DescribeMotion(Player p)
		{
			int jumps = 0;
			foreach (var extra in p.ExtraJumps)
				if (extra.Enabled) jumps++;
			var m = new MovementSnapshot();
			m.ExtraJumps = jumps;
			m.Gravity = p.gravity;
			m.MaxRunSpeed = p.maxRunSpeed;
			m.AccRunSpeed = p.accRunSpeed;
			m.WingTimeMax = p.wingTimeMax;
			m.NoFallDmg = p.noFallDmg;
			m.LavaImmune = p.lavaImmune;
			m.LavaTime = p.lavaMax;
			// 起跳速度/按住帧数是原版的静态量
			m.JumpSpeed = Player.jumpSpeed;
			m.JumpHeight = Player.jumpHeight;
			return m;
		}

		// buff 剩余时间换成秒。模组 buff 或语言包没加载时名字会是 "Mods.xxx"/"BuffName.xxx" 这种键,退回内部名
		static BuffEntry[] ListBuffs(Player p)
		{
			var buffs = new List<BuffEntry>();
			for (int slot = 0; slot < p.buffType.Length; slot++)
			{
				int id = p.buffType[slot];
				if (id <= 0) continue;
				buffs.Add(new BuffEntry { Id = id, Name = BuffLabel(id), TimeLeft = p.buffTime[slot] / 60f });
			}
			return buffs.ToArray();
		}

		static string BuffLabel(int id)
		{
			try
			{
				string shown = Lang.GetBuffName(id) ?? "";
				bool isKey = shown.Length == 0 || shown.StartsWith("Mods.") || shown.Contains("BuffName.");
				return isKey ? BuffID.Search.GetName(id) ?? "Buff" + id : shown;
			}
			catch
			{
				return "Buff" + id;   // 内部名表里也查不到(比如模组 buff)
			}
		}

		// ---------------- 世界 ----------------

		WorldSnapshot DescribeWorld(Player p)
		{
			// 原版时钟:白天段从 4:30 起算 54000 帧,夜里从 19:30 起算 32400 帧;Main.time 是本段已过的帧数
			double hour = (Main.time / 3600.0 + (Main.dayTime ? 4.5 : 19.5)) % 24.0;
			int hh = (int)hour;
			int mm = (int)((hour - hh) * 60);

			// 11-11 霜月开着 active_event 却是空的(以前只认入侵/日食/血月)。全部列进 events,按危险程度排,第一个当 active_event
			string[] events = new (bool on, string id)[]
			{
				(Main.snowMoon, "frost_moon"),
				(Main.pumpkinMoon, "pumpkin_moon"),
				(DD2Event.Ongoing, "old_ones_army"),
				(Main.invasionType > 0, InvasionId(Main.invasionType)),
				(Main.eclipse, "eclipse"),
				(NPC.LunarApocalypseIsUp, "lunar_pillars"),
				(Main.bloodMoon, "blood_moon"),
				(Main.slimeRain, "slime_rain"),
			}.Where(e => e.on).Select(e => e.id).ToArray();

			var w = new WorldSnapshot();
			w.Clock = $"{hh:D2}:{mm:D2}";
			w.Time = Main.time;
			w.DayTime = Main.dayTime;
			w.Raining = Main.raining;
			w.RainIntensity = Main.raining ? Main.maxRaining : 0f;
			w.Sandstorm = p.ZoneSandstorm;
			w.BloodMoon = Main.bloodMoon;
			w.Eclipse = Main.eclipse;
			w.Hardmode = Main.hardMode;
			w.DownedEyeOfCthulhu = NPC.downedBoss1;
			w.DownedEvilBoss = NPC.downedBoss2;
			w.DownedSkeletron = NPC.downedBoss3;
			w.DownedWallOfFlesh = Main.hardMode;   // 进困难模式只有打肉山一条路
			w.Events = events;
			w.ActiveEvent = events.Length > 0 ? events[0] : "";
			w.EventWave = MoonWave();
			w.EventProgressJson = InvasionProgress.Json();   // 11-28 G5:入侵进度条(火星暴乱没有波次,只能看这个)
			return w;
		}

		static string InvasionId(int type) => type switch
		{
			1 => "goblin_army",
			2 => "frost_legion",
			3 => "pirates",
			4 => "martians",
			_ => "invasion",
		};

		// 南瓜月/霜月第几波,其他时候 0。
		// NPC.waveNumber 只在服务器上涨,联机客户端一直 0(11-20 联机第六天 bug 8:霜月整晚 event_wave=0);
		// 客户端改读服务器发来的进度条波次(消息 78 → Main.invasionProgressWave),和 Dd2.Wave 同一个办法
		static int MoonWave()
		{
			if (!Main.snowMoon && !Main.pumpkinMoon) return 0;
			int wave = NPC.waveNumber;
			if (Main.netMode == NetmodeID.MultiplayerClient && Main.invasionProgressWave > wave) wave = Main.invasionProgressWave;
			return wave;
		}

		// ---------------- 装备/背包 ----------------

		static EquipmentSnapshot DescribeGear(Player p)
		{
			Item[] inv = p.inventory;
			var e = new EquipmentSnapshot();
			// 槽位对照:inventory 0~9 快捷栏、10~49 背包、50~53 钱币、54~57 弹药;Worn = armor 0~9(护甲+饰品,不含时装)
			CopySlots(e.Hotbar, inv, 0);
			CopySlots(e.Inventory, inv, 10);
			CopySlots(e.Coins, inv, 50);
			CopySlots(e.Ammo, inv, 54);
			CopySlots(e.Worn, p.armor, 0);
			e.HeldItem = SlotOf(p.HeldItem);
			e.SelectedSlot = p.selectedItem;
			// 11-08:插件以前按"名字为空"数空格,数出 0 以为满了。这里直接给 0~49 的空格数
			int free = 0;
			for (int k = 0; k < 50; k++) if (inv[k] == null || inv[k].IsAir) free++;
			e.FreeSlots = free;
			e.InventoryOpen = Main.playerInventory;
			e.ChestOpen = p.chest != -1;
			e.SmartCursor = Main.SmartCursorWanted;
			return e;
		}

		static void CopySlots(HotbarSlot[] into, Item[] from, int start)
		{
			for (int k = 0; k < into.Length; k++) into[k] = SlotOf(from[start + k]);
		}

		static HotbarSlot SlotOf(Item it)
		{
			if (it == null || it.IsAir) return new HotbarSlot { Id = 0, Name = "", Stack = 0 };
			var s = new HotbarSlot();
			s.Id = it.type;
			s.Stack = it.stack;
			s.Name = ItemNames.Safe(it);   // 11-30 bug 24:item.Name 偶尔是空的,按 id 回退
			s.Prefix = it.prefix > 0 ? ReforgeJob.PrefixName(it.prefix) : "";   // 11-26:有词条就写出来
			s.Category = KindOfItem(it);
			s.Damage = it.damage;
			s.Pick = it.pick; s.Axe = it.axe; s.Hammer = it.hammer;
			s.CreateTile = it.createTile;
			s.Consumable = it.consumable;
			return s;
		}

		// 工具优先(镐斧锤也有伤害),然后是能放的东西,最后按用途
		static string KindOfItem(Item it) => it switch
		{
			{ pick: > 0 } => "pickaxe",
			{ axe: > 0 } => "axe",
			{ hammer: > 0 } => "hammer",
			{ createTile: >= 0 } => TileID.Sets.Platforms[it.createTile] ? "platform"
				: TileID.Sets.Torch[it.createTile] ? "torch" : "block",
			{ createWall: >= 0 } => "wall",
			_ when it.ammo != AmmoID.None => "ammo",
			{ damage: > 0 } => "weapon",
			{ consumable: true } => "consumable",
			_ => "misc",
		};

		// ---------------- NPC ----------------

		// 打不到人也不能打的小东西(小动物:血 ≤5 且没伤害)不算敌人;城镇 NPC 和友方另列
		static EnemyEntry[] ListFoes(Player p)
		{
			float px = p.position.X + p.width / 2f;
			float py = p.position.Y + p.height / 2f;
			var foes = new List<EnemyEntry>();
			for (int k = 0; k < Main.maxNPCs; k++)
			{
				NPC n = Main.npc[k];
				if (n == null || !n.active || n.townNPC || n.friendly) continue;
				if (n.damage == 0 && n.lifeMax <= 5) continue;
				float nx = n.position.X + n.width / 2f;
				float ny = n.position.Y + n.height / 2f;
				if (Math.Abs(nx - px) > FoeReachX || Math.Abs(ny - py) > FoeReachY) continue;
				var f = new EnemyEntry();
				f.WhoAmI = n.whoAmI;
				f.Type = n.type;
				f.Name = n.TypeName ?? "";
				f.Boss = n.boss;
				f.Hp = n.life; f.MaxHp = n.lifeMax;
				f.PosX = n.position.X; f.PosY = n.position.Y;
				f.VelX = n.velocity.X; f.VelY = n.velocity.Y;
				f.Width = n.width; f.Height = n.height;
				// 屏幕坐标(乘了缩放),给看画面的那一路对位用
				f.ScreenX = (nx - Main.screenPosition.X) * Main.GameZoomTarget;
				f.ScreenY = (ny - Main.screenPosition.Y) * Main.GameZoomTarget;
				foes.Add(f);
			}
			return foes.ToArray();
		}

		// 城镇 NPC 不限距离,全图都报(开店、找房子要用)
		static TownNpcEntry[] ListTownsfolk()
			=> Main.npc.Take(Main.maxNPCs)
				.Where(n => n != null && n.active && n.townNPC)
				.Select(n => new TownNpcEntry
				{
					WhoAmI = n.whoAmI,
					Type = n.type,
					Name = n.GivenOrTypeName ?? "",
					DisplayName = n.TypeName ?? "",
					Homeless = n.homeless,
					PosX = n.position.X,
					PosY = n.position.Y,
				})
				.ToArray();

		// ---------------- 地形窗口 ----------------

		// 一格的编码:低 16 位是方块类型(没方块就 0),高位是 TileRun.SFlags。
		// SFlags:1 有方块 / 2 实心 / 4 水 / 8 岩浆 / 16 蜂蜜 / 32 微光 / 64 平台类(顶面可站) / 128 斜坡或半砖
		static int CellCode(int x, int y)
		{
			if (!InWorld(x, y)) return 0;
			Tile t = Main.tile[x, y];
			int bits = 0, type = 0;
			if (t.HasTile)
			{
				type = t.TileType;
				bits = 1;
				if (Main.tileSolid[type]) bits |= 2;
				if (Main.tileSolidTop[type]) bits |= 64;
				if (t.IsHalfBlock || (int)t.Slope != 0) bits |= 128;
			}
			if (t.LiquidAmount > 0)
			{
				bits |= t.LiquidType switch
				{
					LiquidID.Water => 4,
					LiquidID.Lava => 8,
					LiquidID.Honey => 16,
					LiquidID.Shimmer => 32,
					_ => 0,
				};
			}
			return type | bits << 16;
		}

		// 每行做游程编码,一行 120 格通常就几段
		static TileWindowSnapshot EncodeTileWindow(Player p)
		{
			var (cx, cy) = BodyTile(p);
			int left = cx - ViewCols / 2, top = cy - ViewRows / 2;
			var rows = new TileRun[ViewRows][];
			var codes = new int[ViewCols];
			var runs = new List<TileRun>(32);
			for (int r = 0; r < ViewRows; r++)
			{
				for (int c = 0; c < ViewCols; c++) codes[c] = CellCode(left + c, top + r);
				runs.Clear();
				int at = 0;
				while (at < ViewCols)
				{
					int len = 1;
					while (at + len < ViewCols && codes[at + len] == codes[at] && len < ushort.MaxValue) len++;
					runs.Add(new TileRun { Type = (ushort)(codes[at] & 0xFFFF), SFlags = (byte)(codes[at] >> 16), Count = (ushort)len });
					at += len;
				}
				rows[r] = runs.ToArray();
			}
			return new TileWindowSnapshot { OriginTileX = left, OriginTileY = top, Width = ViewCols, Height = ViewRows, Rows = rows };
		}

		static bool TrunkAt(int x, int y)
		{
			if (!InWorld(x, y)) return false;
			Tile t = Main.tile[x, y];
			return t.HasTile && Predicates.IsTreeTrunk(t.TileType);
		}

		// 窗口里的树(每列只报最上面那棵的树梢格,Height = 树干往下连续几格,最多数 60)和家具/箱子类。
		// 家具只认左上角那一格(帧坐标 0,0),一件多格家具只报一次
		static WorldObjectEntry[] ListWorldObjects(Player p)
		{
			var (cx, cy) = BodyTile(p);
			int left = cx - ViewCols / 2, top = cy - ViewRows / 2;
			var colHasTree = new bool[ViewCols];
			var found = new List<WorldObjectEntry>();
			for (int y = Math.Max(top, 0); y < top + ViewRows && y < Main.maxTilesY; y++)
			{
				for (int x = Math.Max(left, 0); x < left + ViewCols && x < Main.maxTilesX; x++)
				{
					Tile t = Main.tile[x, y];
					if (!t.HasTile) continue;
					int type = t.TileType;
					if (Predicates.IsTreeTrunk(type))
					{
						int col = x - left;
						if (colHasTree[col] || TrunkAt(x, y - 1)) continue;
						colHasTree[col] = true;
						int trunk = 0;
						while (trunk < 60 && TrunkAt(x, y + trunk)) trunk++;
						found.Add(new WorldObjectEntry { TileX = x, TileY = y, Type = type, Name = "tree", PosX = x * 16f, PosY = y * 16f, Height = trunk });
						continue;
					}
					if (t.TileFrameX != 0 || t.TileFrameY != 0) continue;
					string kind = TileKind(type);
					if (kind != null)
						found.Add(new WorldObjectEntry { TileX = x, TileY = y, Type = type, Name = kind, PosX = x * 16f, PosY = y * 16f });
				}
			}
			return found.ToArray();
		}

		// 原版集合判不了的家具按类型号查
		static readonly Dictionary<int, string> FurnitureKind = new()
		{
			[TileID.Containers2] = "chest",
			[TileID.WorkBenches] = "workbench",
			[TileID.HeavyWorkBench] = "workbench",
			[TileID.Anvils] = "anvil",
			[TileID.MythrilAnvil] = "anvil",
			[TileID.Furnaces] = "furnace",
			[TileID.Hellforge] = "furnace",
			[TileID.AdamantiteForge] = "furnace",
			[TileID.Pots] = "pot",
			[TileID.Signs] = "sign",
			[TileID.Beds] = "bed",
			[TileID.Bottles] = "alchemy",
			[TileID.AlchemyTable] = "alchemy",
			[TileID.CookingPots] = "cooking_pot",
			[TileID.Sawmill] = "sawmill",
			[TileID.TinkerersWorkbench] = "tinkerer",
			[TileID.DemonAltar] = "altar",
			[TileID.Loom] = "loom",
			[TileID.Solidifier] = "solidifier",
		};

		// 平台虽然也是"能放的家具",这里不报(到处都是)
		static string TileKind(int type) => type switch
		{
			_ when TileID.Sets.BasicChest[type] => "chest",
			_ when TileID.Sets.BasicDresser[type] => "dresser",
			_ when Predicates.IsTreeTrunk(type) => "tree",
			_ when TileID.Sets.Torch[type] => "torch",
			_ when TileID.Sets.Platforms[type] => null,
			_ => FurnitureKind.TryGetValue(type, out string k) ? k : null,
		};

		// 不是合成站的那些种类(箱子、罐子、牌子、床、火把、梳妆台、树)
		static readonly HashSet<string> NotStations = new() { "chest", "pot", "sign", "bed", "torch", "dresser", "tree" };
		static bool IsCraftStation(string kind) => kind != null && !NotStations.Contains(kind);

		// 4.7(11-05 直播):以前扫 35 格"看见就算在旁边",站在 (3171,315) 报有铁砧、合成却缺铁砧(铁砧在 30 格外)。
		// 合成认原版 Player.adjTile(身边几格),这里就报它,判据和合成一致;要走过去找看 stations_around
		static string[] StationsInCraftReach(Player p)
		{
			var kinds = new List<string>();
			void Note(string k) { if (!kinds.Contains(k)) kinds.Add(k); }
			bool[] near = p.adjTile;
			for (int type = 0; type < near.Length; type++)
			{
				if (!near[type]) continue;
				string k = TileKind(type);
				if (IsCraftStation(k)) Note(k);
			}
			if (p.adjWater) Note("water");
			if (p.adjLava) Note("lava");
			if (p.adjHoney) Note("honey");
			return kinds.ToArray();
		}

		// 35 格内每种合成站最近的一个(同样近取先扫到的),按距离排。"够不够得着"以 nearby_stations 为准
		static StationSpot[] StationsInScan(Player p)
		{
			var (cx, cy) = BodyTile(p);
			var nearest = new List<StationSpot>();
			var slotOf = new Dictionary<string, int>();
			for (int y = cy - StationScan; y <= cy + StationScan; y++)
			{
				for (int x = cx - StationScan; x <= cx + StationScan; x++)
				{
					if (!InWorld(x, y)) continue;
					Tile t = Main.tile[x, y];
					if (!t.HasTile) continue;
					string k = TileKind(t.TileType);
					if (!IsCraftStation(k)) continue;
					int d = Math.Max(Math.Abs(x - cx), Math.Abs(y - cy));
					var spot = new StationSpot { Kind = k, X = x, Y = y, Dist = d };
					if (!slotOf.TryGetValue(k, out int at)) { slotOf[k] = nearest.Count; nearest.Add(spot); }
					else if (d < nearest[at].Dist) nearest[at] = spot;
				}
			}
			StationSpot[] sorted = nearest.ToArray();
			Array.Sort(sorted, (a, b) => a.Dist - b.Dist);
			return sorted;
		}

		// 地面掉落物:地形窗口那么大的框(像素,按物品中心)。
		// 11-08 直播:插件只看前十几个(凝胶铜币),boss 掉的魂排在后面没看见。所以排序是 怪物掉的 > 稀有度高 > 近
		static DroppedItemEntry[] ListGroundItems(Player p)
		{
			float px = p.position.X + p.width / 2f;
			float py = p.position.Y + p.height / 2f;
			const float boxX = ViewCols / 2f * 16f, boxY = ViewRows / 2f * 16f;
			var drops = new List<DroppedItemEntry>();
			for (int k = 0; k < Main.maxItems; k++)
			{
				Item it = Main.item[k];
				if (it == null || !it.active || it.IsAir) continue;
				float ix = it.position.X + it.width / 2f;
				float iy = it.position.Y + it.height / 2f;
				float dx = ix - px, dy = iy - py;
				if (Math.Abs(dx) > boxX || Math.Abs(dy) > boxY) continue;
				var d = new DroppedItemEntry();
				d.WhoAmI = k;
				d.Type = it.type;
				d.Stack = it.stack;
				d.Name = ItemNames.Safe(it);
				d.Rare = it.rare;
				d.Loot = LootTag.IsLoot(it);
				d.PosX = it.position.X; d.PosY = it.position.Y;
				d.TileX = (int)(ix / 16f); d.TileY = (int)(iy / 16f);
				d.Dist = (int)(MathF.Sqrt(dx * dx + dy * dy) / 16f);
				drops.Add(d);
			}
			drops.Sort(GroundItemOrder);
			return drops.ToArray();
		}

		static int GroundItemOrder(DroppedItemEntry a, DroppedItemEntry b)
		{
			int c = b.Loot.CompareTo(a.Loot);   // 怪物掉的在前
			if (c == 0) c = b.Rare.CompareTo(a.Rare);
			if (c == 0) c = a.Dist.CompareTo(b.Dist);
			return c;
		}

		const int SandstoneWallMark = 220;

		// 沙漠标志物(找地下沙漠用):砂岩块、硬化沙块、砂岩墙,各报窗口里扫到的第一格(从上往下、从左往右)
		static DetectedTileEntry[] FindSandstone(Player p)
		{
			var (cx, cy) = BodyTile(p);
			int left = cx - ViewCols / 2, top = cy - ViewRows / 2;
			var hits = new List<DetectedTileEntry>(3);
			for (int y = top; y < top + ViewRows && hits.Count < 3; y++)
			{
				for (int x = left; x < left + ViewCols && hits.Count < 3; x++)
				{
					if (!InWorld(x, y)) continue;
					Tile t = Main.tile[x, y];
					string what = !t.HasTile ? null : t.TileType switch
					{
						TileID.Sandstone => "sandstone",
						TileID.HardenedSand => "hardened_sand",
						_ => null,
					};
					// 墙号 220 一直按"砂岩墙"报。注意原版里 220 其实是 WallID.CorruptSandstone(腐化砂岩墙),插件口径如此,别改号
					if (what == null && t.WallType == SandstoneWallMark) what = "sandstone_wall";
					if (what == null || hits.Exists(h => h.Name == what)) continue;
					hits.Add(new DetectedTileEntry { Name = what, TileX = x, TileY = y, RelX = x - cx, RelY = y - cy });
				}
			}
			return hits.ToArray();
		}

		// ---------------- 合成 ----------------

		// 原版"现在能合成的"列表(Main.availableRecipe)。背包关着时原版不刷,PostUpdate 里每 30 帧替它刷一次
		static AvailableRecipeEntry[] ListCraftable()
			=> Enumerable.Range(0, Main.numAvailableRecipes)
				.Select(k => Main.recipe[Main.availableRecipe[k]])
				.Select(r => new AvailableRecipeEntry
				{
					ItemId = r.createItem.type,
					ItemName = ItemNames.Safe(r.createItem),   // 11-30 bug 24:名字空时按 id 回退
					ResultStack = r.createItem.stack,
					Ingredients = r.requiredItem
						.Where(need => !need.IsAir)
						.Select(need => new IngredientEntry { Name = ItemNames.Safe(need), Count = need.stack })
						.ToArray(),
				})
				.ToArray();
	}
}
