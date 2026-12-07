using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AiTerra
{
	// 【测试用换装】(11-12 主播:专家 boss 基线"按阶段配装备",配装照 wiki「Guide:职业设置」,一个法师一个战士)。
	// /debug_loadout {"op":"apply","class":"melee|mage|summon","stage":"pre_boss|pre_skeletron|pre_wof|pre_mech|pre_plantera|pre_golem|pre_cultist|pre_moonlord"}
	//   第一次 apply 先把身上(护甲饰品 0~9、染料、背包 0~57、钩爪坐骑那一排)和生命/魔力水晶数存成 <存档目录>/loadout_backup_<角色名>.nbt,
	//   已经有备份就不再覆盖(连着换好几套也只存最初那一份);然后清空背包和功能栏,换上这一阶段的护甲、饰品、武器(热键栏)、钩爪、药水,
	//   血量/魔力上限按阶段改(生命水晶/生命果/魔力水晶数),打完肉山的阶段开恶魔之心那一格。
	// {"op":"restore"} 从备份原样还原(词缀、数量都在),备份改名成 .restored。{"op":"list"} 看有哪些阶段、哪些物品名认不出
	// 11-13 主播:法师的蠕虫围巾换成鞋子(机械前闪电靴、世纪前霜火靴、之后泰拉闪耀靴),跑得快好躲
	// 11-13 主播:战士不走悠悠球路线("悠悠球不是很厉害"),前四阶段换成 wiki 同阶段的非悠悠球近战,悠悠球饰品换成实用的
	// 只给测试世界用:会清背包。名字是原版内部名(ItemID.Search),认不出的跳过并写进回包
	public static class Loadouts
	{
		public sealed class Kit
		{
			public string[] Armor = new string[3];
			public string[] Weapons = System.Array.Empty<string>();
			public string[] Acc = System.Array.Empty<string>();
			public string Hook = "GrapplingHook";
			// 坐骑:默认不带。11-13 试过史莱姆鞍(主播:"用史莱姆鞍快速让人物上下",规划器认它:向上大跳=坐骑起跳,向下大幅=坐骑下砸),
			// 专家双子 冲刺+鞍 两职业都 90~108 秒死,只冲刺 战士 188 秒赢 —— 骑着坐骑原版不让冲刺,鞍和克苏鲁之盾互相抵消。
			// 没有冲刺饰品的配装可以填 "SlimySaddle"
			public string Mount = "";
			public (string item, int count)[] Items = System.Array.Empty<(string, int)>();
			public int LifeCrystals, LifeFruit, ManaCrystals;
			public bool ExtraAcc;
		}

		static (string, int)[] Pots(string heal, params (string, int)[] more)
		{
			var l = new List<(string, int)> { (heal, 30), ("IronskinPotion", 10), ("RegenerationPotion", 10), ("SwiftnessPotion", 10), ("EndurancePotion", 10) };
			l.AddRange(more);
			return l.ToArray();
		}

		// 阶段 → 这一阶段要打的 boss(给人看)
		public static readonly Dictionary<string, string> Bosses = new()
		{
			["pre_boss"] = "史莱姆王、克苏鲁之眼",
			["pre_skeletron"] = "世界吞噬者/克苏鲁之脑、蜂王、鹿角怪、骷髅王",
			["pre_skeletron_bee"] = "骷髅王(输出对比:蜜蜂枪+蜂之背包+鲨牙项链)",
			["pre_skeletron_bloom"] = "骷髅王(输出对比:神秘绽放)",
			["pre_skeletron_amethyst"] = "骷髅王(输出对比:紫晶袍+翡翠杖)",
			["pre_wof"] = "血肉墙",
			["pre_mech"] = "史莱姆皇后、毁灭者、双子魔眼、机械骷髅王",
			["pre_plantera"] = "世纪之花",
			["pre_golem"] = "石巨人",
			["pre_cultist"] = "猪龙鱼公爵、光之女皇、拜月教邪教徒",
			["pre_moonlord"] = "月亮领主",
		};

		static readonly Dictionary<string, Kit> Kits = new()
		{
			// ───── 战士(近战) ─────
			["melee/pre_boss"] = new Kit { Armor = new[] { "GoldHelmet", "GoldChainmail", "GoldGreaves" }, Weapons = new[] { "Starfury", "BladeofGrass", "ThornChakram" },
				Acc = new[] { "FeralClaws", "BandofRegeneration", "Aglet", "HermesBoots", "CloudinaBottle" }, Hook = "GrapplingHook",
				Items = Pots("LesserHealingPotion"), LifeCrystals = 5, Mount = "" },
			["melee/pre_skeletron"] = new Kit { Armor = new[] { "ShadowHelmet", "ShadowScalemail", "ShadowGreaves" }, Weapons = new[] { "Starfury", "Flamarang", "FieryGreatsword" },
				Acc = new[] { "FeralClaws", "BandofRegeneration", "CloudinaBottle", "HermesBoots", "EoCShield" }, Hook = "GrapplingHook",
				Items = Pots("HealingPotion", ("Ale", 10)), LifeCrystals = 10 },
			["melee/pre_wof"] = new Kit { Armor = new[] { "MoltenHelmet", "MoltenBreastplate", "MoltenGreaves" }, Weapons = new[] { "NightsEdge", "DarkLance", "Flamarang" },
				Acc = new[] { "FeralClaws", "MagmaStone", "BandofRegeneration", "HermesBoots", "EoCShield" }, Hook = "IvyWhip",
				Items = Pots("HealingPotion", ("Ale", 10), ("FlaskofFire", 10)), LifeCrystals = 15 },
			["melee/pre_mech"] = new Kit { Armor = new[] { "TitaniumMask", "TitaniumBreastplate", "TitaniumLeggings" }, Weapons = new[] { "ShadowFlameKnife", "Bananarang", "ChainGuillotines", "FetidBaghnakhs" },
				Acc = new[] { "WarriorEmblem", "BerserkerGlove", "LightningBoots", "DemonWings", "EoCShield", "WormScarf" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("GreaterHealingPotion", ("Ale", 10), ("FlaskofCursedFlames", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15 },
			["melee/pre_plantera"] = new Kit { Armor = new[] { "HallowedMask", "HallowedPlateMail", "HallowedGreaves" }, Weapons = new[] { "TrueNightsEdge", "TrueExcalibur", "DeathSickle" },
				Acc = new[] { "WarriorEmblem", "FireGauntlet", "BerserkerGlove", "DemonWings", "EoCShield", "WormScarf" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("GreaterHealingPotion", ("Ale", 10), ("FlaskofIchor", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, LifeFruit = 10 },
			["melee/pre_golem"] = new Kit { Armor = new[] { "TurtleHelmet", "TurtleScaleMail", "TurtleLeggings" }, Weapons = new[] { "TerraBlade", "Seedler", "FlowerPow" },
				Acc = new[] { "FireGauntlet", "BerserkerGlove", "WarriorEmblem", "DemonWings", "EoCShield", "WormScarf" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("GreaterHealingPotion", ("Ale", 10), ("FlaskofVenom", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, LifeFruit = 20 },
			["melee/pre_cultist"] = new Kit { Armor = new[] { "BeetleHelmet", "BeetleShell", "BeetleLeggings" }, Weapons = new[] { "TerraBlade", "NorthPole", "Flairon" },
				Acc = new[] { "FireGauntlet", "BerserkerGlove", "WarriorEmblem", "DemonWings", "EoCShield", "WormScarf" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("GreaterHealingPotion", ("Ale", 10), ("FlaskofVenom", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, LifeFruit = 20 },
			["melee/pre_moonlord"] = new Kit { Armor = new[] { "BeetleHelmet", "BeetleShell", "BeetleLeggings" }, Weapons = new[] { "DayBreak", "SolarEruption", "TerraBlade" },
				Acc = new[] { "FireGauntlet", "BerserkerGlove", "WarriorEmblem", "DemonWings", "EoCShield", "WormScarf" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("SuperHealingPotion", ("Ale", 10), ("FlaskofVenom", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, LifeFruit = 20 },

			// ───── 法师(魔法) ─────
			["mage/pre_boss"] = new Kit { Armor = new[] { "JungleHat", "JungleShirt", "JunglePants" }, Weapons = new[] { "DiamondStaff", "Vilethorn", "WandofSparking" },
				Acc = new[] { "ManaRegenerationBand", "MagnetFlower", "HermesBoots", "CloudinaBottle" }, Hook = "GrapplingHook",
				Items = Pots("LesserHealingPotion", ("LesserManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10)), LifeCrystals = 5, ManaCrystals = 4, Mount = "" },
			// 12-01:骷髅王前这几套生命水晶 10 → 15(400 血,和直播里的克一样)
			["mage/pre_skeletron"] = new Kit { Armor = new[] { "MeteorHelmet", "MeteorSuit", "MeteorLeggings" }, Weapons = new[] { "SpaceGun", "DemonScythe", "DiamondStaff" },
				Acc = new[] { "CelestialCuffs", "MagnetFlower", "ManaRegenerationBand", "HermesBoots", "EoCShield" }, Hook = "GrapplingHook",
				Items = Pots("HealingPotion", ("ManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10)), LifeCrystals = 15, ManaCrystals = 9 },
			// 【骷髅王前法师 输出对比三套】(12-01 主播:"伤害过于低了,蜜蜂枪+背包+鲨牙项链","另一组用神秘绽放,还有一组用紫晶袍翡翠杖")。
			// 每套只带要比的那一把主武器,打骷髅王的用时就是这把的输出;护具和其余饰品同上面 pre_skeletron(紫晶那套换成魔法帽+紫晶袍)
			["mage/pre_skeletron_bee"] = new Kit { Armor = new[] { "MeteorHelmet", "MeteorSuit", "MeteorLeggings" }, Weapons = new[] { "BeeGun" },
				Acc = new[] { "HiveBackpack", "SharkToothNecklace", "CelestialCuffs", "EoCShield", "HermesBoots" }, Hook = "GrapplingHook",
				Items = Pots("HealingPotion", ("ManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10)), LifeCrystals = 15, ManaCrystals = 9 },
			["mage/pre_skeletron_bloom"] = new Kit { Armor = new[] { "MeteorHelmet", "MeteorSuit", "MeteorLeggings" }, Weapons = new[] { "Port145/Petalstorm" },
				Acc = new[] { "CelestialCuffs", "MagnetFlower", "ManaRegenerationBand", "HermesBoots", "EoCShield" }, Hook = "GrapplingHook",
				Items = Pots("HealingPotion", ("ManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10)), LifeCrystals = 15, ManaCrystals = 9 },
			["mage/pre_skeletron_amethyst"] = new Kit { Armor = new[] { "MagicHat", "AmethystRobe", "" }, Weapons = new[] { "EmeraldStaff" },
				Acc = new[] { "CelestialCuffs", "MagnetFlower", "ManaRegenerationBand", "HermesBoots", "EoCShield" }, Hook = "GrapplingHook",
				Items = Pots("HealingPotion", ("ManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10)), LifeCrystals = 15, ManaCrystals = 9 },
			["mage/pre_wof"] = new Kit { Armor = new[] { "MeteorHelmet", "MeteorSuit", "MeteorLeggings" }, Weapons = new[] { "SpaceGun", "DemonScythe", "WaterBolt", "Flamelash" },
				Acc = new[] { "CelestialCuffs", "MagnetFlower", "HermesBoots", "CloudinaBottle", "EoCShield" }, Hook = "IvyWhip",
				Items = Pots("HealingPotion", ("ManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10)), LifeCrystals = 15, ManaCrystals = 9 },
			["mage/pre_mech"] = new Kit { Armor = new[] { "AdamantiteHeadgear", "AdamantiteBreastplate", "AdamantiteLeggings" }, Weapons = new[] { "CrystalSerpent", "GoldenShower", "FrostStaff", "ShadowFlameHexDoll", "NimbusRod" },
				Acc = new[] { "CelestialCuffs", "SorcererEmblem", "ManaCloak", "DemonWings", "EoCShield", "LightningBoots" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("GreaterHealingPotion", ("GreaterManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, ManaCrystals = 9 },
			["mage/pre_plantera"] = new Kit { Armor = new[] { "HallowedHood", "HallowedPlateMail", "HallowedGreaves" }, Weapons = new[] { "RainbowRod", "MagicalHarp", "ShadowFlameHexDoll", "NimbusRod" },
				Acc = new[] { "CelestialEmblem", "CelestialCuffs", "SorcererEmblem", "DemonWings", "EoCShield", "FrostsparkBoots" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("GreaterHealingPotion", ("GreaterManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, LifeFruit = 10, ManaCrystals = 9 },
			["mage/pre_golem"] = new Kit { Armor = new[] { "SpectreMask", "SpectreRobe", "SpectrePants" }, Weapons = new[] { "InfernoFork", "ToxicFlask", "WaspGun", "SpectreStaff" },
				Acc = new[] { "CelestialEmblem", "CelestialCuffs", "SorcererEmblem", "DemonWings", "EoCShield", "TerrasparkBoots" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("GreaterHealingPotion", ("GreaterManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, LifeFruit = 20, ManaCrystals = 9 },
			["mage/pre_cultist"] = new Kit { Armor = new[] { "SpectreMask", "SpectreRobe", "SpectrePants" }, Weapons = new[] { "RazorbladeTyphoon", "LaserMachinegun", "Razorpine", "BlizzardStaff" },
				Acc = new[] { "CelestialEmblem", "CelestialCuffs", "SorcererEmblem", "DemonWings", "EoCShield", "TerrasparkBoots" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("GreaterHealingPotion", ("GreaterManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, LifeFruit = 20, ManaCrystals = 9 },
			["mage/pre_moonlord"] = new Kit { Armor = new[] { "SpectreMask", "SpectreRobe", "SpectrePants" }, Weapons = new[] { "NebulaBlaze", "NebulaArcanum", "RazorbladeTyphoon" },
				Acc = new[] { "CelestialEmblem", "CelestialCuffs", "SorcererEmblem", "DemonWings", "EoCShield", "TerrasparkBoots" }, Hook = "DualHook", ExtraAcc = true,
				Items = Pots("SuperHealingPotion", ("SuperManaPotion", 50), ("MagicPowerPotion", 10), ("ManaRegenerationPotion", 10), ("LifeforcePotion", 10), ("WrathPotion", 10)), LifeCrystals = 15, LifeFruit = 20, ManaCrystals = 9 },

			// ───── 召唤师(11-22 主播:大师档鱼与克用召唤师+法师,照 wiki「Guide:职业设置」,docs/class_setups_wiki.json)─────
			// Boss前:小雪怪皮毛外套(+1 仆从)、吸血鬼青蛙/小雪怪法杖、荆鞭;骷髅王前:黑曜石套、加小鬼/黄蜂法杖、矮人项链(+1 仆从)、
			// 眼球激光塔哨兵、学徒围巾/侍卫护盾(+1 哨兵)。机动饰品和战士/法师一样补赫尔墨斯靴/云瓶/克苏鲁之盾
			["summon/pre_boss"] = new Kit { Armor = new[] { "", "FlinxFurCoat", "" }, Weapons = new[] { "ThornWhip", "VampireFrogStaff", "FlinxStaff" },
				Acc = new[] { "FeralClaws", "BandofRegeneration", "HermesBoots", "CloudinaBottle" }, Hook = "GrapplingHook",
				Items = Pots("LesserHealingPotion", ("SummoningPotion", 10)), LifeCrystals = 5 },
			["summon/pre_skeletron"] = new Kit { Armor = new[] { "ObsidianHelm", "ObsidianShirt", "ObsidianPants" }, Weapons = new[] { "ThornWhip", "ImpStaff", "HornetStaff", "VampireFrogStaff", "FlinxStaff", "HoundiusShootius" },
				Acc = new[] { "PygmyNecklace", "FeralClaws", "ApprenticeScarf", "HermesBoots", "EoCShield" }, Hook = "GrapplingHook",
				Items = Pots("HealingPotion", ("SummoningPotion", 10)), LifeCrystals = 10 },
		};

		// 永久强化(埃癸斯水晶/果、奥术水晶、银河珍珠、黏性蠕虫、仙馔密酒、工匠面包):测试角色是后期号,吃过这些,
		// 前期阶段测 boss 要按新角色算 → 肉前阶段全关(备份里存着原值,restore 还原)
		// 配装饰品不够填满能用的饰品格时,按顺序补(已经穿着的跳过)
		static readonly string[] FillAcc = { "CloudinaBottle", "LuckyHorseshoe", "Aglet" };
		static bool PreHardmode(string stage) => stage is "pre_boss" or "pre_wof" || stage.StartsWith("pre_skeletron");

		static int Id(string name, List<string> bad)
		{
			if (ItemID.Search.TryGetId(name, out int id)) return id;
			// "模组名/内部名"(11-22:Port145 的 1.4.5 新物品,比如 Port145/MeteorWhip)
			if (name.Contains('/') && ModContent.TryFind<ModItem>(name, out var mi)) return mi.Type;
			bad.Add(name);
			return 0;
		}

		static Item Make(int type, int stack = 1)
		{
			var it = new Item();
			it.SetDefaults(type);
			it.stack = System.Math.Min(stack, it.maxStack);
			return it;
		}

		static string BackupPath(Player p) => Path.Combine(Main.SavePath, $"loadout_backup_{p.name}.nbt");

		static void SaveBackup(Player p)
		{
			var t = new TagCompound
			{
				["armor"] = p.armor.Select(ItemIO.Save).ToList(),
				["dye"] = p.dye.Select(ItemIO.Save).ToList(),
				["inv"] = p.inventory.Select(ItemIO.Save).ToList(),
				["misc"] = p.miscEquips.Select(ItemIO.Save).ToList(),
				["miscDye"] = p.miscDyes.Select(ItemIO.Save).ToList(),
				["life"] = p.ConsumedLifeCrystals, ["fruit"] = p.ConsumedLifeFruit, ["mana"] = p.ConsumedManaCrystals,
				["extra"] = p.extraAccessory,
				["perm"] = new List<bool> { p.usedAegisCrystal, p.usedAegisFruit, p.usedArcaneCrystal, p.usedGalaxyPearl, p.usedGummyWorm, p.usedAmbrosia, p.ateArtisanBread },
			};
			TagIO.ToFile(t, BackupPath(p));
			DiagLog.Write($"[loadout] 备份 {p.name} 的装备到 {BackupPath(p)}");
		}

		static void Load(Item[] into, IList<TagCompound> from)
		{
			for (int i = 0; i < into.Length; i++) into[i] = i < from.Count ? ItemIO.Load(from[i]) : new Item();
		}

		public static string Restore(Player p, out bool ok)
		{
			ok = false;
			string path = BackupPath(p);
			if (!File.Exists(path)) return "no_backup";
			var t = TagIO.FromFile(path);
			Load(p.armor, t.GetList<TagCompound>("armor"));
			Load(p.dye, t.GetList<TagCompound>("dye"));
			Load(p.inventory, t.GetList<TagCompound>("inv"));
			Load(p.miscEquips, t.GetList<TagCompound>("misc"));
			Load(p.miscDyes, t.GetList<TagCompound>("miscDye"));
			p.ConsumedLifeCrystals = t.GetInt("life"); p.ConsumedLifeFruit = t.GetInt("fruit"); p.ConsumedManaCrystals = t.GetInt("mana");
			p.extraAccessory = t.GetBool("extra");
			if (t.ContainsKey("perm") && t.GetList<bool>("perm") is { Count: >= 7 } pm)
			{
				p.usedAegisCrystal = pm[0]; p.usedAegisFruit = pm[1]; p.usedArcaneCrystal = pm[2]; p.usedGalaxyPearl = pm[3];
				p.usedGummyWorm = pm[4]; p.usedAmbrosia = pm[5]; p.ateArtisanBread = pm[6];
			}
			File.Move(path, path + "." + System.DateTime.Now.ToString("MMdd_HHmmss") + ".restored");
			Recipe.FindRecipes();
			ok = true;
			DiagLog.Write($"[loadout] 还原 {p.name} 的装备");
			return "restored";
		}

		public static string Apply(Player p, string cls, string stage, out bool ok)
		{
			ok = false;
			if (!Kits.TryGetValue(cls + "/" + stage, out var k)) return "unknown class/stage";
			if (!File.Exists(BackupPath(p))) SaveBackup(p);
			var bad = new List<string>();
			// 功能护甲+饰品清空(时装、染料留着好看);背包 0~57 除了钱全清;坐骑拿掉、钩爪换成这一阶段的
			for (int i = 0; i < 10; i++) p.armor[i] = new Item();
			for (int i = 0; i < 58; i++) if (!(i is >= 50 and <= 53)) p.inventory[i] = new Item();
			p.miscEquips[3] = k.Mount is { Length: > 0 } && Id(k.Mount, bad) is int mt and > 0 ? Make(mt) : new Item();
			p.miscEquips[4] = k.Hook is { Length: > 0 } && Id(k.Hook, bad) is int hk and > 0 ? Make(hk) : new Item();
			for (int i = 0; i < 3; i++) if (!string.IsNullOrEmpty(k.Armor[i]) && Id(k.Armor[i], bad) is int a and > 0) p.armor[i] = Make(a);
			p.extraAccessory = k.ExtraAcc;
			if (PreHardmode(stage))
			{
				p.usedAegisCrystal = p.usedAegisFruit = p.usedArcaneCrystal = p.usedGalaxyPearl = false;
				p.usedGummyWorm = p.usedAmbrosia = p.ateArtisanBread = false;
			}
			int accSlot = 3;
			foreach (var name in k.Acc)
			{
				if (Id(name, bad) is not (int id and > 0)) continue;
				while (accSlot < 10 && !p.IsItemSlotUnlockedAndUsable(accSlot)) accSlot++;
				if (accSlot >= 10) break;
				p.armor[accSlot++] = Make(id);
			}
			// 【空着的饰品格补满】(12-01 主播:"饰品没有做适配,少了一格饰品")。大师模式白给一格(专家恶魔之心另一格),
			// 配装只写了 5 件,那一格一直空着。按这个顺序补没穿上的机动/保命饰品:云朵瓶(二段跳)→ 幸运马蹄铁(免摔)→ 金属带扣(移速)
			var worn = new HashSet<int>();
			for (int s = 3; s < 10; s++) if (p.armor[s] != null && !p.armor[s].IsAir) worn.Add(p.armor[s].type);
			foreach (var name in FillAcc)
			{
				while (accSlot < 10 && !p.IsItemSlotUnlockedAndUsable(accSlot)) accSlot++;
				if (accSlot >= 10) break;
				if (Id(name, bad) is not (int id and > 0) || worn.Contains(id)) continue;
				p.armor[accSlot++] = Make(id);
				worn.Add(id);
			}
			int slot = 0;
			foreach (var name in k.Weapons) if (Id(name, bad) is int w and > 0 && slot < 10) p.inventory[slot++] = Make(w);
			slot = 10;
			foreach (var (name, count) in k.Items) if (Id(name, bad) is int t and > 0 && slot < 50) p.inventory[slot++] = Make(t, count);
			// 寻路垫路、上下用的:平台、绳、火把(和 boss 无关,别让寻路因为没材料卡住)
			foreach (var (name, count) in new[] { ("WoodPlatform", 300), ("Rope", 300), ("Torch", 99), ("DirtBlock", 300) })
				if (Id(name, bad) is int t and > 0 && slot < 50) p.inventory[slot++] = Make(t, count);
			p.ConsumedLifeCrystals = k.LifeCrystals; p.ConsumedLifeFruit = k.LifeFruit; p.ConsumedManaCrystals = k.ManaCrystals;
			p.statLifeMax = 100 + 20 * k.LifeCrystals + 5 * k.LifeFruit;
			p.statManaMax = 20 + 20 * k.ManaCrystals;
			p.statLife = p.statLifeMax; p.statMana = p.statManaMax;
			p.selectedItem = 0;
			Recipe.FindRecipes();
			ok = true;
			string msg = $"换上 {cls}/{stage}(打 {Bosses.GetValueOrDefault(stage)}),血 {p.statLifeMax} 蓝 {p.statManaMax}" + (bad.Count > 0 ? ",认不出:" + string.Join(",", bad) : "");
			DiagLog.Write("[loadout] " + msg);
			return msg;
		}

		public static string ListJson()
		{
			var sb = new StringBuilder("{\"ok\":true,\"stages\":[");
			sb.Append(string.Join(",", Bosses.Select(kv => "{\"stage\":\"" + kv.Key + "\",\"bosses\":\"" + HttpServerSystem.JsonEscPublic(kv.Value) + "\"}")));
			var bad = new List<string>();
			foreach (var k in Kits.Values)
				foreach (var n in k.Armor.Concat(k.Weapons).Concat(k.Acc).Append(k.Hook).Concat(k.Items.Select(x => x.item)))
					if (!string.IsNullOrEmpty(n) && !ItemID.Search.TryGetId(n, out _) && !bad.Contains(n)) bad.Add(n);
			var p = Main.LocalPlayer;
			return sb.Append("],\"unknown_names\":[").Append(string.Join(",", bad.Select(n => "\"" + n + "\""))).Append("],\"has_backup\":")
				.Append(p != null && File.Exists(BackupPath(p)) ? "true" : "false").Append('}').ToString();
		}
	}
}
