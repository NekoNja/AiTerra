using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【开局盘点】(12-03 主播:"希望她们刚进游戏要首先知道自己身上有什么,穿了什么装备,这样就不会重复建造,有个基本概念";
	// 还有"不要老让我提醒更好的体验的内容:10 瓶药水=无限 buff、腐化不蔓延、boss 和事件召唤物不消耗")。
	// POST /loadout {} 回一段中文(text,一两千字)+ 几个结构化字段:
	//   【更好的体验】三条规则按服务器配置现读(药水门槛、召唤物不消耗、邪恶不蔓延),不靠提示词记;
	//   【身上】穿戴/饰品/武器/工具/移动/消耗/召唤物/增益药(含队友合计)/材料/放置物/仓库;
	//   【世界里已有】出生点和床、建好的/没建完的场地和房子、兴趣点(直通车井、肉山平台…)、晶塔、住着的 NPC。
	// 只读不改;/state 太大(四万字),开局和压缩上下文后用这个。
	public static class Loadout
	{
		public static bool Handles(string path) => path is "/loadout" or "/gear" or "/whoami";

		public static (int, string) Dispatch(string path, string payload)
		{
			bool ok = HttpServerSystem.OnMain(Json, out string body, timeoutMs: 4000);
			return ok ? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
		static string N(Item it) { try { return it.AffixName(); } catch { return it.Name; } }
		static string NT(int type) => Lang.GetItemNameValue(type);

		static string Json()
		{
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active) return "{\"ok\":false,\"error\":\"no_player\"}";
			string rules = Rules();
			string me = Me(p);
			string world = World(p);
			string text = rules + me + world;
			return "{\"ok\":true,\"chars\":" + text.Length + ",\"text\":\"" + Esc(text) + "\""
				+ ",\"rules\":\"" + Esc(rules.TrimEnd('\n')) + "\""
				+ ",\"note\":\"" + Esc("开局、刚压缩完上下文、换了一大批装备后看一遍。建东西前先看【世界里已有】,已经有的别重建;缺的东西先看【身上】和【仓库】再去做/挖") + "\"}";
		}

		// ── 「更好的体验」的规则:按配置现读 ──
		internal static string Rules()
		{
			if (!ImproveBags.Loaded) return "";
			var parts = new List<string>();
			if (ImproveBags.InfinitePotionsOn())
				parts.Add($"同种增益药水(背包+药水袋+存钱罐/保险箱/虚空袋,同队两人合计)够 {ImproveBags.PotionRequirement()} 瓶就是无尽 buff,一直有、不用喝、不消耗");
			if (ImproveBags.Cfg("NoConsume_SummonItem") is bool sum && sum)
				parts.Add("boss 召唤物和事件召唤物(史莱姆王冠、可疑眼球、骷髅王/向导巫毒娃娃、哥布林战旗、南瓜月/霜月召唤物……)用了不消耗,召完还在包里,不用补做、不用省着");
			bool noSpread = ImproveBags.Cfg("NoBiomeSpread") is bool ns ? ns : !WorldGen.AllowedToSpreadInfections;
			if (noSpread) parts.Add("腐化/猩红/神圣不会蔓延(禁止邪恶群系蔓延开着),不用挖隔离带、不用担心家和场地被传染");
			if (ImproveBags.Cfg("BanTombstone") is bool bt && bt) parts.Add("死了不掉墓碑");
			if (parts.Count == 0) return "";
			return "【更好的体验】(服务器配置现读,都已经开着,不用跟主播确认或提醒)" + string.Join(";", parts) + "\n";
		}

		static bool Air(Item it) => it == null || it.IsAir || it.stack <= 0;

		// 背包 0~57(含钱币栏、弹药栏)
		static IEnumerable<Item> Inv(Player p)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (!Air(p.inventory[i])) yield return p.inventory[i];
		}

		static string Joined(IEnumerable<(int type, int n)> list, int take = 99) =>
			string.Join("、", list.Take(take).Select(t => NT(t.type) + (t.n > 1 ? "×" + t.n : "")));

		static List<(int type, int n)> Group(IEnumerable<Item> items) =>
			items.GroupBy(i => i.type).Select(g => (g.Key, g.Sum(i => i.stack))).ToList();

		static string Me(Player p)
		{
			var sb = new StringBuilder(2048);
			int free = 0; for (int i = 0; i < 50; i++) if (Air(p.inventory[i])) free++;
			string cls = "";
			try { cls = GearAdvice.GuessClass(p) switch { "magic" => "法师", "summoner" => "召唤", "ranged" => "射手", "melee" => "战士", var c => c }; } catch { }
			sb.Append("【身上】").Append(p.name).Append(cls.Length > 0 ? " " + cls : "")
			  .Append(" 血上限").Append(p.statLifeMax).Append(" 魔上限").Append(p.statManaMax)
			  .Append(" 防御").Append((int)p.statDefense).Append(" 背包空").Append(free).Append("格");
			try { sb.Append(" 钱").Append(ReforgeJob.Money(Utils.CoinsCount(out _, p.inventory))); } catch { }
			sb.Append(Main.hardMode ? " 困难模式" : " 肉前").Append('\n');

			// 穿戴
			string Slot(int i) => i < p.armor.Length && !Air(p.armor[i]) ? N(p.armor[i]) : "空";
			sb.Append("【穿着】头 ").Append(Slot(0)).Append(" · 身 ").Append(Slot(1)).Append(" · 腿 ").Append(Slot(2));
			if (!string.IsNullOrWhiteSpace(p.setBonus)) sb.Append("(套装:").Append(Short(p.setBonus, 40)).Append(')');
			sb.Append('\n');
			var acc = new List<string>(); int accSlots = 0, accEmpty = 0;
			for (int i = 3; i < 10 && i < p.armor.Length; i++)
			{
				if (!p.IsItemSlotUnlockedAndUsable(i)) continue;
				accSlots++;
				if (Air(p.armor[i])) accEmpty++; else acc.Add(N(p.armor[i]));
			}
			sb.Append("【饰品】").Append(acc.Count > 0 ? string.Join("、", acc) : "没戴").Append($"(饰品栏 {accSlots} 格,空 {accEmpty} 格)\n");
			var vanity = new List<string>();
			for (int i = 10; i < 20 && i < p.armor.Length; i++) if (!Air(p.armor[i])) vanity.Add(p.armor[i].Name);
			if (vanity.Count > 0) sb.Append("【时装】").Append(string.Join("、", vanity)).Append('\n');

			// 移动:翅膀/钩爪/坐骑/鞋/魔镜
			var move = new List<string>();
			var wings = p.armor.Skip(3).Take(7).FirstOrDefault(it => !Air(it) && it.wingSlot > 0);
			move.Add(wings != null ? "翅膀 " + wings.Name : "没翅膀");
			Item Misc(int i) => p.miscEquips != null && i < p.miscEquips.Length && !Air(p.miscEquips[i]) ? p.miscEquips[i] : null;
			var hook = Misc(4) ?? Inv(p).FirstOrDefault(IsHook);
			move.Add(hook != null ? "钩爪 " + hook.Name : "没钩爪");
			var spare = Inv(p).Where(it => IsHook(it) && (hook == null || it.type != hook.type)).Select(it => it.Name).Distinct().ToList();
			if (spare.Count > 0) move.Add("备用钩爪 " + string.Join("/", spare));
			var mount = Misc(3) ?? Inv(p).FirstOrDefault(it => it.mountType >= 0 && !it.consumable);
			if (mount != null) move.Add("坐骑 " + mount.Name);
			var recall = Inv(p).FirstOrDefault(it => it.type is ItemID.MagicMirror or ItemID.IceMirror or ItemID.CellPhone or ItemID.Shellphone
				or ItemID.ShellphoneSpawn or ItemID.ShellphoneHell or ItemID.ShellphoneOcean or ItemID.MagicConch or ItemID.DemonConch);
			move.Add(recall != null ? "回城 " + recall.Name : "没魔镜");
			int recallPots = Inv(p).Where(it => it.type == ItemID.RecallPotion).Sum(it => it.stack);
			if (recallPots > 0) move.Add("回忆药水×" + recallPots);
			var pets = new[] { Misc(0), Misc(1) }.Where(x => x != null).Select(x => x.Name).ToList();
			if (pets.Count > 0) move.Add("宠物 " + string.Join("/", pets));
			sb.Append("【移动】").Append(string.Join(";", move)).Append('\n');

			// 武器(不含消耗品和工具),伤害高的在前
			var weapons = Inv(p).Where(it => it.damage > 0 && !it.consumable && it.ammo == 0 && it.pick == 0 && it.axe == 0 && it.hammer == 0
					&& !(it.createTile >= 0))
				.GroupBy(it => it.type).Select(g => g.OrderByDescending(x => x.damage).First())
				.OrderByDescending(it => it.damage).Take(10).ToList();
			sb.Append("【武器】").Append(weapons.Count > 0 ? string.Join("、", weapons.Select(it => $"{N(it)}({Cls(it)}{it.damage})")) : "没有").Append('\n');

			// 工具
			var pick = Inv(p).Where(it => it.pick > 0).OrderByDescending(it => it.pick).FirstOrDefault();
			var axe = Inv(p).Where(it => it.axe > 0).OrderByDescending(it => it.axe).FirstOrDefault();
			var ham = Inv(p).Where(it => it.hammer > 0).OrderByDescending(it => it.hammer).FirstOrDefault();
			var tools = new List<string>
			{
				pick != null ? $"镐 {pick.Name}(镐力{pick.pick})" : "没镐",
				axe != null ? $"斧 {axe.Name}(斧力{axe.axe * 5})" : "没斧",
				ham != null ? $"锤 {ham.Name}(锤力{ham.hammer})" : "没锤",
			};
			var rod = Inv(p).Where(it => it.fishingPole > 0).OrderByDescending(it => it.fishingPole).FirstOrDefault();
			if (rod != null) tools.Add($"鱼竿 {rod.Name}");
			foreach (int bagType in new[] { ItemID.VoidLens, ItemID.ClosedVoidBag, ItemID.MoneyTrough, ItemID.ChesterPetItem })
				if (Inv(p).Any(it => it.type == bagType)) tools.Add(NT(bagType));
			try
			{
				foreach (var it in Inv(p).Where(ImproveBags.IsContainer).GroupBy(i => i.type).Select(g => g.First()))
					tools.Add(it.Name);
			}
			catch { }
			sb.Append("【工具】").Append(string.Join(";", tools)).Append('\n');

			// 消耗:回血/回魔/投掷/弹药/建材
			var heal = Group(Inv(p).Where(it => it.consumable && it.healLife > 0 && it.potion));
			var mana = Group(Inv(p).Where(it => it.consumable && it.healMana > 0 && it.healLife <= 0));
			var thrown = Group(Inv(p).Where(IsThrown));
			var ammo = Group(Inv(p).Where(it => it.ammo > 0 && it.damage > 0 && it.consumable && !IsCoin(it))).OrderByDescending(t => t.n).ToList();
			int ropes = Inv(p).Where(it => it.type is ItemID.Rope or ItemID.SilkRope or ItemID.VineRope or ItemID.WebRope).Sum(it => it.stack);
			int plats = Inv(p).Where(it => it.createTile == TileID.Platforms).Sum(it => it.stack);
			int torches = Inv(p).Where(it => it.createTile == TileID.Torches).Sum(it => it.stack);
			var blocks = Group(Inv(p).Where(it => it.createTile >= 0 && it.createTile < Main.tileSolid.Length && Main.tileSolid[it.createTile]
				&& !Main.tileSolidTop[it.createTile] && !Main.tileFrameImportant[it.createTile])).OrderByDescending(t => t.n).ToList();
			int wood = Inv(p).Where(it => it.type == ItemID.Wood).Sum(it => it.stack);
			var cons = new List<string>
			{
				"回血药 " + (heal.Count > 0 ? Joined(heal) : "没有"),
			};
			if (mana.Count > 0) cons.Add("回魔药 " + Joined(mana));
			var boosters = Group(Inv(p).Where(it => NotSummon.Contains(it.type)));
			if (boosters.Count > 0) cons.Add("没吃的 " + Joined(boosters) + "(用 /use_item 吃)");
			if (thrown.Count > 0) cons.Add("投掷/炸弹 " + Joined(thrown, 6));
			if (ammo.Count > 0) cons.Add("弹药 " + Joined(ammo, 5));
			cons.Add($"绳{ropes} 平台{plats} 火把{torches} 木材{wood}");
			if (blocks.Count > 0) cons.Add("方块 " + Joined(blocks, 5) + $"(合计{blocks.Sum(b => b.n)})");
			sb.Append("【消耗】").Append(string.Join(";", cons)).Append('\n');

			// 召唤物(背包+仓库)
			var summonTypes = new HashSet<int> { ItemID.GuideVoodooDoll, ItemID.ClothierVoodooDoll };
			bool IsSummon(Item it) => summonTypes.Contains(it.type)
				|| it.consumable && it.type < ItemID.Sets.SortingPriorityBossSpawns.Length && ItemID.Sets.SortingPriorityBossSpawns[it.type] >= 0
				&& !NotSummon.Contains(it.type);
			var summons = Group(Inv(p).Concat(Banks(p)).Where(IsSummon));
			sb.Append("【召唤物】").Append(summons.Count > 0 ? Joined(summons) : "没有");
			if (summons.Count > 0 && ImproveBags.Cfg("NoConsume_SummonItem") is bool nc && nc) sb.Append("(都不消耗,一个就够反复召)");
			sb.Append('\n');

			// 增益药:自己 + 队友合计,够门槛的标无尽
			try
			{
				if (ImproveBags.Loaded)
				{
					int req = ImproveBags.PotionRequirement();
					var mine = PotionPool.Mine(p);
					var total = PotionPool.Total(p);
					var inf = total.Where(kv => kv.Value >= req).OrderByDescending(kv => kv.Value).Select(kv => NT(kv.Key) + (mine.GetValueOrDefault(kv.Key) >= req ? "" : $"(合计{kv.Value})")).ToList();
					var near = total.Where(kv => kv.Value < req).OrderByDescending(kv => kv.Value).Take(8)
						.Select(kv => $"{NT(kv.Key)} {kv.Value}/{req}").ToList();
					sb.Append("【增益药】无尽的:").Append(inf.Count > 0 ? string.Join("、", inf) : "还没有");
					if (near.Count > 0) sb.Append(";不够的:").Append(string.Join("、", near));
					sb.Append('\n');
				}
			}
			catch { }

			// 材料:剩下的东西按稀有度/价值排(锭、矿、宝石、鳞片……),土石木不列
			bool Skip(Item it) => NotSummon.Contains(it.type) || IsThrown(it) || IsHook(it) || it.mountType >= 0 || it.fishingPole > 0 || IsContainerSafe(it)
				|| it.type is ItemID.MagicMirror or ItemID.IceMirror or ItemID.CellPhone or ItemID.Shellphone or ItemID.ShellphoneSpawn or ItemID.ShellphoneHell
					or ItemID.ShellphoneOcean or ItemID.MagicConch or ItemID.DemonConch
				|| it.damage > 0 || it.pick > 0 || it.axe > 0 || it.hammer > 0 || it.accessory || it.headSlot >= 0 || it.bodySlot >= 0 || it.legSlot >= 0
				|| it.consumable && (it.healLife > 0 || it.healMana > 0 || it.buffType > 0) || IsSummon(it) || it.type is >= ItemID.CopperCoin and <= ItemID.PlatinumCoin
				|| it.createTile == TileID.Platforms || it.createTile == TileID.Torches || it.type is ItemID.Rope or ItemID.SilkRope or ItemID.VineRope or ItemID.WebRope
				|| it.createTile >= 0 && it.createTile < Main.tileSolid.Length && Main.tileSolid[it.createTile] && it.value <= 0 || it.type == ItemID.Wood;
			var rest = Inv(p).Where(it => !Skip(it) && !IsFurniture(it))
				.GroupBy(i => i.type).Select(g => (item: g.First(), n: g.Sum(i => i.stack)))
				.OrderByDescending(t => t.item.rare).ThenByDescending(t => t.item.value).ToList();
			var mats = rest.Where(t => t.item.material).Take(16).ToList();
			var other = rest.Where(t => !t.item.material).Take(10).ToList();
			if (mats.Count > 0) sb.Append("【材料】").Append(string.Join("、", mats.Select(t => t.item.Name + (t.n > 1 ? "×" + t.n : "")))).Append('\n');
			if (other.Count > 0) sb.Append("【其他】").Append(string.Join("、", other.Select(t => t.item.Name + (t.n > 1 ? "×" + t.n : "")))).Append('\n');

			// 放置物:工作站、家具、床、晶塔……
			var furn = Group(Inv(p).Where(IsFurniture));
			if (furn.Count > 0) sb.Append("【放置物】").Append(Joined(furn, 14)).Append('\n');

			// 仓库
			var banks = new List<string>();
			void Bank(string name, Chest ch)
			{
				if (ch?.item == null) return;
				var items = ch.item.Where(it => !Air(it)).ToList();
				if (items.Count == 0) return;
				var top = items.GroupBy(i => i.type).Select(g => (item: g.First(), n: g.Sum(i => i.stack)))
					.OrderByDescending(t => t.item.rare).ThenByDescending(t => t.item.value).Take(6)
					.Select(t => t.item.Name + (t.n > 1 ? "×" + t.n : ""));
				banks.Add($"{name}{items.Count}格({string.Join("、", top)}{(items.Count > 6 ? "…" : "")})");
			}
			Bank("存钱罐", p.bank); Bank("保险箱", p.bank2); Bank("护卫熔炉", p.bank3); Bank("虚空袋", p.bank4);
			try
			{
				var potionBag = ImproveBags.PotionBagItems(p).Where(it => !Air(it)).ToList();
				if (potionBag.Count > 0) banks.Add($"药水袋{potionBag.Count}种");
			}
			catch { }
			if (banks.Count > 0) sb.Append("【仓库】").Append(string.Join(";", banks)).Append('\n');
			return sb.ToString();
		}

		// 用了会加属性的(生命水晶这些)在原版排序表里和召唤物排一起,不算召唤物
		static readonly HashSet<int> NotSummon = new()
		{
			ItemID.LifeCrystal, ItemID.ManaCrystal, ItemID.LifeFruit, ItemID.AegisCrystal, ItemID.AegisFruit, ItemID.ArcaneCrystal,
			ItemID.Ambrosia, ItemID.GummyWorm, ItemID.GalaxyPearl, ItemID.PeddlersSatchel, ItemID.DemonHeart, ItemID.MinecartPowerup, ItemID.TorchGodsFavor, ItemID.ArtisanLoaf,
		};
		static bool IsCoin(Item it) => it.type is >= ItemID.CopperCoin and <= ItemID.PlatinumCoin;
		static bool IsHook(Item it) => it.shoot > 0 && it.shoot < Main.projHook.Length && Main.projHook[it.shoot];
		// 炸弹、手雷、投掷刀这类:物品本身 damage 常是 0,按"消耗品 + 射出弹幕"认
		static bool IsThrown(Item it) => it.consumable && it.shoot > 0 && it.ammo == 0 && it.createTile < 0 && it.buffType == 0 && it.healLife <= 0 && it.healMana <= 0
			&& !IsCoin(it) && it.mountType < 0
			&& (it.type >= ItemID.Sets.SortingPriorityBossSpawns.Length || ItemID.Sets.SortingPriorityBossSpawns[it.type] < 0);
		static bool IsContainerSafe(Item it) { try { return ImproveBags.IsContainer(it); } catch { return false; } }

		// 能放的"东西"(工作站、家具、床、晶塔、箱子……);能放下去的宝石、锭、瓶子、种子、书这些算材料
		static readonly HashSet<int> NotFurnitureTiles = new()
		{
			TileID.ExposedGems, TileID.MetalBars, TileID.Bottles, TileID.Saplings, TileID.ImmatureHerbs, TileID.Books,
			TileID.Torches, TileID.Platforms, TileID.Rope, TileID.SilkRope, TileID.VineRope, TileID.WebRope, TileID.Cobweb,
		};
		static bool IsFurniture(Item it) =>
			it.createTile >= 0 && it.createTile < Main.tileFrameImportant.Length && Main.tileFrameImportant[it.createTile] && !NotFurnitureTiles.Contains(it.createTile);

		static IEnumerable<Item> Banks(Player p)
		{
			foreach (var ch in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
				if (ch?.item != null) foreach (var it in ch.item) if (!Air(it)) yield return it;
		}

		static string Cls(Item it)
		{
			var d = it.DamageType;
			if (d == null) return "";
			if (d.CountsAsClass(Terraria.ModLoader.DamageClass.Summon) || d.CountsAsClass(Terraria.ModLoader.DamageClass.SummonMeleeSpeed)) return "召唤";
			if (d.CountsAsClass(Terraria.ModLoader.DamageClass.Magic)) return "魔法";
			if (d.CountsAsClass(Terraria.ModLoader.DamageClass.Ranged)) return "远程";
			if (d.CountsAsClass(Terraria.ModLoader.DamageClass.Melee)) return "近战";
			return "";
		}

		static string Short(string s, int n)
		{
			s = (s ?? "").Replace("\n", " ").Trim();
			return s.Length > n ? s.Substring(0, n) + "…" : s;
		}

		// ── 世界里已经有的东西 ──
		static string World(Player p)
		{
			var sb = new StringBuilder(1024);
			sb.Append("【世界里已有】出生点(").Append(Main.spawnTileX).Append(',').Append(Main.spawnTileY).Append(')');
			sb.Append(p.SpawnX >= 0 ? $";你的床/重生点({p.SpawnX},{p.SpawnY})" : ";你没设床(死了回出生点)");
			if (Main.dungeonX > 0) sb.Append(";地牢入口(").Append(Main.dungeonX).Append(',').Append(Main.dungeonY).Append(')');
			sb.Append('\n');

			// 场地
			try
			{
				var sites = Arena.Sites();
				if (sites.Count > 0)
				{
					var done = sites.Where(b => b.Finished).Select(b => $"{Arena.Name(b)}({b.Left}~{b.Right}列,中心{b.X},{b.Y})").ToList();
					var open = sites.Where(b => !b.Finished).Select(b => $"{Arena.Name(b)} {Arena.ProgressPct(b)}%({b.X},{b.Y})").ToList();
					sb.Append("【场地】");
					if (done.Count > 0) sb.Append("建好的:").Append(string.Join("、", done));
					if (open.Count > 0) sb.Append(done.Count > 0 ? ";" : "").Append("没建完:").Append(string.Join("、", open)).Append("(接着建看 /jobs,别另开新的)");
					sb.Append('\n');
				}
				else sb.Append("【场地】还没有战斗平台/刷怪场\n");
			}
			catch { }

			// 兴趣点(录过的 + 房屋/渔场/储物室;场地上面已经列了)
			try
			{
				var pois = Poi.All().Where(a => a.Kind is not ("arena" or "mobfarm" or "gemfarm" or "spawn" or "dungeon"))
					.Select(a => $"{a.Name}({a.X},{a.Y}){(string.IsNullOrWhiteSpace(a.Note) ? "" : " " + Short(a.Note, 28))}").Take(20).ToList();
				if (pois.Count > 0) sb.Append("【地点】").Append(string.Join(";", pois)).Append('\n');
			}
			catch { }

			// 晶塔
			try
			{
				var pylons = Main.PylonSystem.Pylons.Select(py => $"{PylonName(py)}({py.PositionInTiles.X},{py.PositionInTiles.Y})").ToList();
				sb.Append("【晶塔】").Append(pylons.Count > 0 ? string.Join("、", pylons) : "还没放").Append('\n');
			}
			catch { }

			// 住着的城镇 NPC
			var town = new List<string>(); int homeless = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || !n.townNPC || n.type == NPCID.OldMan || n.type == NPCID.TravellingMerchant) continue;
				if (NPCID.Sets.IsTownPet[n.type]) continue;
				town.Add(n.TypeName + (n.homeless ? "(没房)" : ""));
				if (n.homeless) homeless++;
			}
			sb.Append("【NPC】").Append(town.Count > 0 ? $"{town.Count} 个:" + string.Join("、", town) : "一个都没有");
			if (homeless > 0) sb.Append($"({homeless} 个没房子)");
			sb.Append('\n');
			return sb.ToString();
		}

		// 1.4.5 移植的晶塔(Port145)是模组晶塔,TypeOfPylon 只是 Count/数字:按晶塔格掉落的物品名报
		static string PylonName(Terraria.GameContent.TeleportPylonInfo py)
		{
			// 原版 9 种共用一种方块(按样式分),名字照类型报;只有模组晶塔才按方块找物品名
			if (py.TypeOfPylon < Terraria.GameContent.TeleportPylonType.Count) return PylonName(py.TypeOfPylon);
			try
			{
				var mp = py.ModPylon;
				if (mp != null)
				{
					string n = "";
					try { n = Lang.GetMapObjectName(Terraria.Map.MapHelper.TileToLookup(mp.Type, 0)); } catch { }
					if (string.IsNullOrWhiteSpace(n))
					{
						int drop = Terraria.ModLoader.TileLoader.GetItemDropFromTypeAndStyle(mp.Type, 0);
						if (drop > 0) n = Lang.GetItemNameValue(drop);
					}
					if (string.IsNullOrWhiteSpace(n)) n = mp.Name;
					return n.Replace("晶塔", "");
				}
			}
			catch { }
			return PylonName(py.TypeOfPylon);
		}

		static string PylonName(Terraria.GameContent.TeleportPylonType t) => t switch
		{
			Terraria.GameContent.TeleportPylonType.SurfacePurity => "森林",
			Terraria.GameContent.TeleportPylonType.Jungle => "丛林",
			Terraria.GameContent.TeleportPylonType.Hallow => "神圣",
			Terraria.GameContent.TeleportPylonType.Underground => "洞穴",
			Terraria.GameContent.TeleportPylonType.Beach => "海洋",
			Terraria.GameContent.TeleportPylonType.Desert => "沙漠",
			Terraria.GameContent.TeleportPylonType.Snow => "雪原",
			Terraria.GameContent.TeleportPylonType.GlowingMushroom => "蘑菇",
			Terraria.GameContent.TeleportPylonType.Victory => "万能",
			_ => t.ToString(),
		};
	}
}
