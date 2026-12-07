using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【背包整理:召唤物只带一个、过时召唤物和淘汰武器存箱子】(12-05 主播看鱼的背包:身上堆了很多召唤物和以前淘汰的武器)。
	// 主播要的:
	//   · 召唤物每种身上最多留 1 个,多的放小鲸鱼(存钱罐 player.bank);小鲸鱼里的东西搬进箱子时(HomeStash)召唤物不搬;
	//   · 过时的召唤物不带:存包时存进箱子(身上的、小鲸鱼里的都是),事件召唤物(海盗地图、哥布林战旗、血泪、南瓜月/霜月、埃特尼亚水晶……)永远不算过时;
	//   · 淘汰武器不再带在身上:存包(/stash、/home_stash、/pet_bank deposit 不点名)时存走。
	// 判定口径:"每种召唤物最多 1 个"按【每一种】算(史莱姆王冠 1 个 + 机械魔眼 1 个 + 海盗地图 1 个……可以同时带),不是所有召唤物合计 1 个。
	// 「更好的体验」开着召唤物用了不消耗(见提示词),1 个就够。
	//
	// 召唤物这块(Tick,每秒一次,BuffStations 同一套:直接改存钱罐数组、不抱鲸鱼,联机发 SyncEquipment):
	//   · 身上(背包 0~49)某种召唤物多于 SummonKeep 个,而且小鲸鱼跟着:多的挪进存钱罐(先叠同种、再放空格)。
	//     留哪一格:收藏的 > 快捷栏 > 格号小的;别的收藏格不动(主播钉的)。没带小鲸鱼就不挪(留身上,照旧)。
	//   · 身上一个都没有、存钱罐里有(没过时的):取 1 个回背包 10~49 的空格(用召唤物的流程只认身上的)。
	//   · 过时的不挪不取,等存包时进箱子。
	//   · 只在手闲着时做:箱子/存钱罐开着、鼠标上拿着东西、存包/宠物/召 boss 在跑、正在挥东西都跳过。真人窗口不做(CanAutomate)。
	// 过时(ObsoleteSummon):按"时代"——0 肉前、1 肉后、2 世纪之花后、3 石巨人后、4 月总后(WorldEra)。
	//   · 肉前 boss 的召唤物(史莱姆王冠、可疑眼球、蠕虫诱饵、血腥脊椎、憎恶之蜂、鹿角怪那个、向导/服装商巫毒娃娃)和做它们的材料
	//     (金冠/铂金冠、魔粉/毒粉、魔菇/毒蘑菇):已经肉后(Main.hardMode)就过时,打没打过都算(主播例 1);
	//   · 别的 boss 召唤物:对应 boss 打过了(NPC.downedXXX)而且世界已经进入下一时代才过时(主播例 2)——
	//     机械魔眼/蠕虫/骷髅头、明胶水晶、奥库瑞姆剃刀、晶状体/腐肉/椎骨(做机械召唤物的材料)= 肉后那一代,打过且世纪之花打过才过时;
	//     神庙电池、松露虫、七彩草蛉 = 世纪之花后那一代,打过且石巨人打过;天界符 = 石巨人后那一代,月总打过。
	//   · 事件召唤物(EventSummons)、模组召唤物、表里没有的、配置 never_obsolete 里写的:永远不过时。
	// 淘汰武器(ObsoleteWeapon):见那个函数上面的说明。
	// 配置:和 weapon_priority.json 同一目录的 inv_tidy.json(联机两个 AI 读同一份),/inv_tidy 看状态、改(改了写回文件)
	public static class InvTidy
	{
		// ───── 配置(inv_tidy.json) ─────
		public static bool On = true;                 // 总开关
		public static bool SummonsOn = true;          // 召唤物只带 SummonKeep 个、多的进小鲸鱼
		public static int SummonKeep = 1;
		public static bool ObsoleteSummons = true;    // 过时召唤物存包时进箱子
		public static bool WeaponsOn = true;          // 淘汰武器存包时存走
		public static int ClassKeepTop = 3;           // 本职业表(武器排序表)里身上排前几名的武器留着,后面的算淘汰(换快捷栏也只换前 3 名)
		public static int StaffKeep = 2;              // 本职业表里的召唤杖、哨兵杖各留前几根
		public static int OffClassKeep = 1;           // 别的职业/没设职业:每一类(伤害类型、召唤杖、哨兵杖、鞭子、悠悠球)留最强的几把
		public static bool IncludeHotbar = true;      // 快捷栏里的淘汰武器/过时召唤物也存(原版锁了快捷栏、手上拿着的不动)
		static List<string> _neverObsolete = new(), _alwaysKeep = new(), _alwaysObsolete = new();

		public static string Last = "", LoadError = "", FilePath = "";
		static bool _loaded;
		static DateTime _mtime;
		static uint _nextStat;

		// ───── 召唤物表 ─────
		// (时代, boss 打过没有, boss 名)。时代见上面
		static readonly Dictionary<int, (int era, Func<bool> downed, string boss)> SummonEra = new()
		{
			[ItemID.SlimeCrown] = (0, () => NPC.downedSlimeKing, "史莱姆王"),
			[ItemID.SuspiciousLookingEye] = (0, () => NPC.downedBoss1, "克苏鲁之眼"),
			[ItemID.WormFood] = (0, () => NPC.downedBoss2, "世界吞噬怪"),
			[ItemID.BloodySpine] = (0, () => NPC.downedBoss2, "克苏鲁之脑"),
			[ItemID.Abeemination] = (0, () => NPC.downedQueenBee, "蜂王"),
			[ItemID.DeerThing] = (0, () => NPC.downedDeerclops, "独眼巨鹿"),
			[ItemID.ClothierVoodooDoll] = (0, () => NPC.downedBoss3, "骷髅王"),
			[ItemID.GuideVoodooDoll] = (0, () => Main.hardMode, "血肉墙"),
			[ItemID.GoldCrown] = (0, () => NPC.downedSlimeKing, "史莱姆王(材料)"),
			[ItemID.PlatinumCrown] = (0, () => NPC.downedSlimeKing, "史莱姆王(材料)"),
			[ItemID.VilePowder] = (0, () => NPC.downedBoss2, "世界吞噬怪(材料)"),
			[ItemID.ViciousPowder] = (0, () => NPC.downedBoss2, "克苏鲁之脑(材料)"),
			[ItemID.VileMushroom] = (0, () => NPC.downedBoss2, "世界吞噬怪(材料)"),
			[ItemID.ViciousMushroom] = (0, () => NPC.downedBoss2, "克苏鲁之脑(材料)"),
			[ItemID.MechanicalWorm] = (1, () => NPC.downedMechBoss1, "毁灭者"),
			[ItemID.MechanicalEye] = (1, () => NPC.downedMechBoss2, "双子魔眼"),
			[ItemID.MechanicalSkull] = (1, () => NPC.downedMechBoss3, "机械骷髅王"),
			[ItemID.MechdusaSummon] = (1, () => NPC.downedMechBoss1 && NPC.downedMechBoss2 && NPC.downedMechBoss3, "三个机械 boss"),
			[ItemID.QueenSlimeCrystal] = (1, () => NPC.downedQueenSlime, "史莱姆皇后"),
			[ItemID.Lens] = (1, () => NPC.downedMechBoss2, "双子魔眼(材料)"),
			[ItemID.RottenChunk] = (1, () => NPC.downedMechBoss1, "毁灭者(材料)"),
			[ItemID.Vertebrae] = (1, () => NPC.downedMechBoss1, "毁灭者(材料)"),
			[ItemID.LihzahrdPowerCell] = (2, () => NPC.downedGolemBoss, "石巨人"),
			[ItemID.TruffleWorm] = (2, () => NPC.downedFishron, "猪龙鱼公爵"),
			[ItemID.EmpressButterfly] = (2, () => NPC.downedEmpressOfLight, "光之女皇"),
			[ItemID.CelestialSigil] = (3, () => NPC.downedMoonlord, "月亮领主"),
		};

		// 事件召唤物:永远不过时
		public static readonly HashSet<int> EventSummons = new()
		{
			ItemID.GoblinBattleStandard, ItemID.PirateMap, ItemID.SnowGlobe, ItemID.PumpkinMoonMedallion, ItemID.NaughtyPresent,
			ItemID.SolarTablet, ItemID.BloodMoonStarter, ItemID.DD2ElderCrystal,
		};

		// 召唤 boss 的材料(KeepList 也当"召唤物"留身上):"只带 1 个"不管它们(做召唤物要好几个),过时照样存箱子
		static readonly HashSet<int> Materials = new()
		{
			ItemID.Lens, ItemID.RottenChunk, ItemID.Vertebrae, ItemID.VilePowder, ItemID.ViciousPowder, ItemID.VileMushroom, ItemID.ViciousMushroom,
			ItemID.GoldCrown, ItemID.PlatinumCrown,
		};

		static readonly string[] EraZh = { "肉前", "肉后", "世纪之花后", "石巨人后", "月总后" };
		public static int WorldEra => NPC.downedMoonlord ? 4 : NPC.downedGolemBoss ? 3 : NPC.downedPlantBoss ? 2 : Main.hardMode ? 1 : 0;

		// 真召唤物(不是材料):上面两张表里的(去掉材料),加模组召唤物(原版"召 boss"排序表里的模组物品)。
		// 不能直接用 KeepList.IsBossSummon:原版 SortingPriorityBossSpawns 里还有魔镜、冰雪镜、手机、生命水晶、魔力水晶、生命果
		// (背包排序和召唤物排在一起),12-05 测试时"魔镜×2"被当成召唤物要挪一个进小鲸鱼
		public static bool IsSummon(Item it) => it != null && !it.IsAir && !Materials.Contains(it.type)
			&& (SummonEra.ContainsKey(it.type) || EventSummons.Contains(it.type) || it.type >= ItemID.Count && KeepList.IsBossSummon(it));

		// 召唤物或做召唤物的材料(状态里列出来用)
		static bool SummonOrMaterial(Item it) => IsSummon(it) || it != null && !it.IsAir && Materials.Contains(it.type);

		public static bool ObsoleteSummon(Item it) => ObsoleteSummon(it, out _);

		public static bool ObsoleteSummon(Item it, out string why)
		{
			why = "";
			if (!On || !ObsoleteSummons || it == null || it.IsAir || !KeepList.IsBossSummon(it)) return false;
			EnsureLoaded();
			if (EventSummons.Contains(it.type) || Listed(_neverObsolete, it)) return false;
			if (!SummonEra.TryGetValue(it.type, out var e)) return false;
			int w = WorldEra;
			if (w <= e.era) return false;
			if (e.era == 0) { why = $"已经肉后,肉前 boss({e.boss})的召唤物"; return true; }
			if (!e.downed()) return false;
			why = $"{e.boss}打过了,世界已经{EraZh[w]}";
			return true;
		}

		// ───── 淘汰武器 ─────
		// 算"武器"的:有伤害、能挥、不是弹药/消耗品(手雷、飞刀这类消耗的不管)/工具(镐斧锤钻)/鱼竿/饰品/能放的方块
		public static bool IsWeapon(Item it) => it != null && !it.IsAir && it.damage > 0 && it.ammo <= 0 && !it.consumable && it.useStyle != 0
			&& it.pick <= 0 && it.axe <= 0 && it.hammer <= 0 && it.fishingPole <= 0 && !it.accessory && it.createTile < 0;

		// 一律留着的:场地技能/挂 debuff 的(爬藤法杖、雨云魔杖、猩红魔杖、彩虹枪、黄金雨……DebuffWeapon/FieldSkills)、穿墙补刀的(星怒这类,Combat.ThroughWall)、
		// 举盾格挡的(地狱烙印、中士联盾)、撒旦军队哨兵杖、/weapon_only 锁着的、配置 always_keep 里写的
		public static bool KeepSpecial(Item it, out string why)
		{
			why = DebuffWeapon.Applies(it) ? "场地技能/挂 debuff" : Combat.ThroughWall(it) ? "穿墙/穿透" : ShieldParry.IsShieldItem(it.type) ? "举盾格挡"
				: Array.IndexOf(Dd2Defense.SentryItems, it.type) >= 0 ? "撒旦军队哨兵" : WeaponRotation.OnlyItem > 0 && it.type == WeaponRotation.OnlyItem ? "/weapon_only 锁着"
				: Listed(_alwaysKeep, it) ? "配置 always_keep" : "";
			return why.Length > 0;
		}

		// 同一类里比强弱的分:召唤杖/哨兵杖按挑杖的分(召唤表名次优先),别的按每秒伤害(Stash.Dps,带上最好的弹药)
		static float Value(Player p, Item it) => SummonUse.IsSummonTool(it) ? SummonUse.StaffValue(it) : Stash.Dps(p, it);

		static string Group(Item it) =>
			SummonUse.IsMinionStaff(it) ? "召唤杖" : SummonUse.IsSentryStaff(it) ? "哨兵杖" : WeaponRotation.IsWhip(it) ? "鞭子" : WeaponRotation.IsYoyo(it) ? "悠悠球"
			: "伤害类型 " + (it.DamageType?.DisplayName?.Value ?? it.DamageType?.Type.ToString() ?? "?");

		public static bool ObsoleteWeapon(Player p, int slot) => ObsoleteWeapon(p, slot, out _);

		static string Kind(Item it) => SummonUse.IsMinionStaff(it) ? "召唤杖" : SummonUse.IsSentryStaff(it) ? "哨兵杖" : "武器";

		// 【淘汰武器】背包 0~49 这一格的武器是不是淘汰了(存包时存走)。按战斗模块的武器优先表(WeaponPriority,本机角色的职业表)判:
		//   · 不算淘汰:收藏的、手上拿着的(selectedItem)、快捷栏里的(IncludeHotbar 关了、或原版锁了快捷栏 hbLocked 时)、KeepSpecial 那些;
		//   · 同一种武器身上有好几把:留分最高的一把(一样高留格号小的),其余淘汰;
		//   · 本职业表里的(表里写了的,或没写但按"伤害×出手频率"排得进去的):身上排在它前面的本职业武器(召唤杖和武器分开比、不算挂 debuff 的)
		//     够 ClassKeepTop 种了(召唤杖、哨兵杖各自比,够 StaffKeep 根),它就淘汰 —— 自动战斗挑武器先看表、换快捷栏只换前 HotbarKeep(3)名,第 ClassKeepTop 名以后基本选不上;
		//   · 别的职业的/没设职业的角色:按一类(伤害类型;召唤杖、哨兵杖、鞭子、悠悠球各算一类)比分,这一类里比它强的够 OffClassKeep 把了就淘汰
		//     (本职业的武器都打不到时才轮到它们,每类留最强的一把当备用);
		//   · 配置 always_obsolete 里写的直接算淘汰(KeepSpecial 优先)
		public static bool ObsoleteWeapon(Player p, int slot, out string why)
		{
			why = "";
			if (!On || !WeaponsOn || p == null || slot < 0 || slot >= 50 || slot >= p.inventory.Length) return false;
			var it = p.inventory[slot];
			if (!IsWeapon(it) || it.favorited) return false;
			if (slot < 10 && (!IncludeHotbar || p.hbLocked)) return false;
			if (slot == p.selectedItem) return false;
			EnsureLoaded();
			if (KeepSpecial(it, out _)) return false;
			if (Listed(_alwaysObsolete, it)) { why = "配置 always_obsolete"; return true; }
			float v = Value(p, it);
			// 同种好几把:留最好的一把
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var o = p.inventory[i];
				if (i == slot || o == null || o.IsAir || o.type != it.type) continue;
				float ov = Value(p, o);
				if (ov > v || ov == v && (i < slot || o.favorited || i == p.selectedItem)) { why = $"同种还有一把更好的(第 {i} 格)"; return true; }
			}
			if (WeaponPriority.RankOf(p, it, out int r))
			{
				// 召唤杖和哨兵杖各自比、各留 StaffKeep 根(场上只召一种,多了用不上);武器留 ClassKeepTop 把
				string kind = Kind(it);
				var better = new HashSet<int>();
				for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				{
					var o = p.inventory[i];
					if (o == null || o.IsAir || o.type == it.type || !IsWeapon(o) || Kind(o) != kind || KeepSpecial(o, out _)) continue;   // 留着的特殊武器(挂 debuff、穿墙、盾)不算"更强的"
					if (WeaponPriority.RankOf(p, o, out int ro) && ro < r) better.Add(o.type);
				}
				int top = Math.Max(1, kind == "武器" ? ClassKeepTop : StaffKeep);
				if (better.Count < top) return false;
				why = $"{WeaponPriority.ClassZh.GetValueOrDefault(WeaponPriority.MyClass, WeaponPriority.MyClass)}表{kind}第 {r + 1} 名,身上有 {better.Count} 种排得更前(留前 {top})";
				return true;
			}
			string g = Group(it);
			var stronger = new HashSet<int>();
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var o = p.inventory[i];
				if (o == null || o.IsAir || o.type == it.type || !IsWeapon(o) || Group(o) != g || KeepSpecial(o, out _)) continue;
				float ov = Value(p, o);
				if (ov > v || ov == v && o.type < it.type) stronger.Add(o.type);
			}
			int keep = Math.Max(1, OffClassKeep);
			if (stronger.Count < keep) return false;
			why = $"{g}里有 {stronger.Count} 把更强的(每类留 {keep} 把)";
			return true;
		}

		// ───── 每秒:召唤物只带 SummonKeep 个 ─────
		const int BankSlots = 40;

		public static void Tick(Player p)
		{
			if (!On || p == null || !p.active || p.dead || p.whoAmI != Main.myPlayer || !AgentNetwork.CanAutomate) return;
			if (Main.GameUpdateCount % 60 != 23) return;
			EnsureLoaded();
			if (!SummonsOn) return;
			if (p.chest != -1 || (Main.mouseItem != null && !Main.mouseItem.IsAir) || p.itemAnimation > 0) return;
			if (PetBank.IsRunning || Stash.IsRunning || HomeStash.IsRunning || SummonJob.IsRunning) return;
			var bank = p.bank?.item;
			if (bank == null) return;
			int keep = Math.Max(1, SummonKeep);
			// 身上多的 → 小鲸鱼
			var byType = new Dictionary<int, List<int>>();
			for (int s = 0; s < 50 && s < p.inventory.Length; s++)
			{
				var it = p.inventory[s];
				if (!IsSummon(it) || ObsoleteSummon(it)) continue;
				if (!byType.TryGetValue(it.type, out var l)) byType[it.type] = l = new List<int>();
				l.Add(s);
			}
			bool pet = false, petChecked = false;
			foreach (var (type, slots) in byType)
			{
				int total = slots.Sum(s => p.inventory[s].stack);
				if (total <= keep) continue;
				if (!petChecked) { pet = PetBank.HasPet(p); petChecked = true; }
				if (!pet) { Note($"身上 {Lang.GetItemNameValue(type)}×{total} 多了,没带小鲸鱼,先留身上"); continue; }
				int keepSlot = slots.OrderByDescending(s => p.inventory[s].favorited).ThenBy(s => s).First();
				int movedTotal = 0;
				foreach (int s in slots)
				{
					var it = p.inventory[s];
					if (s != keepSlot && it.favorited) continue;
					int extra = it.stack - (s == keepSlot ? keep : 0);
					if (extra <= 0) continue;
					int put = PutBank(p, it, extra);
					if (put <= 0) { Note($"小鲸鱼满了,{it.Name} 多的 {extra} 个留身上"); break; }
					it.stack -= put;
					if (it.stack <= 0) p.inventory[s] = new Item();
					SyncInv(p, s);
					movedTotal += put;
				}
				if (movedTotal > 0)
				{
					Note($"{Lang.GetItemNameValue(type)} 身上留 {keep} 个,多的 {movedTotal} 个放进小鲸鱼");
					Recipe.FindRecipes();
				}
				return;   // 一次一种,下一秒再看
			}
			// 身上没有、小鲸鱼里有 → 取 1 个回身上(召 boss 只认身上的)
			for (int i = 0; i < BankSlots && i < bank.Length; i++)
			{
				var b = bank[i];
				if (!IsSummon(b) || ObsoleteSummon(b) || b.favorited) continue;
				if (CountOnBody(p, b.type) > 0) continue;
				int to = -1;
				for (int s = 10; s < 50 && s < p.inventory.Length; s++) if (p.inventory[s] == null || p.inventory[s].IsAir) { to = s; break; }
				if (to < 0) return;
				int n = Math.Min(keep, b.stack);
				var piece = b.Clone();
				piece.stack = n;
				piece.favorited = false;
				b.stack -= n;
				if (b.stack <= 0) bank[i] = new Item();
				p.inventory[to] = piece;
				SyncInv(p, to);
				SyncBank(p, i);
				Note($"身上没有 {piece.Name},从小鲸鱼取 {n} 个到背包第 {to} 格");
				Recipe.FindRecipes();
				return;
			}
		}

		static int CountOnBody(Player p, int type)
		{
			int n = 0;
			for (int s = 0; s < 58 && s < p.inventory.Length; s++) if (p.inventory[s] is { IsAir: false } it && it.type == type) n += it.stack;
			return n;
		}

		// 往存钱罐放 n 个(先叠同种没满的,再放空格)。返回放进去几个
		static int PutBank(Player p, Item src, int n)
		{
			var bank = p.bank.item;
			int moved = 0;
			for (int i = 0; i < BankSlots && i < bank.Length && moved < n; i++)
			{
				var b = bank[i];
				if (b == null || b.IsAir || b.type != src.type || b.stack >= b.maxStack) continue;
				int k = Math.Min(n - moved, b.maxStack - b.stack);
				b.stack += k; moved += k;
				SyncBank(p, i);
			}
			for (int i = 0; i < BankSlots && i < bank.Length && moved < n; i++)
			{
				if (bank[i] != null && !bank[i].IsAir) continue;
				var piece = src.Clone();
				piece.favorited = false;
				piece.stack = Math.Min(n - moved, piece.maxStack);
				bank[i] = piece;
				moved += piece.stack;
				SyncBank(p, i);
			}
			return moved;
		}

		static void SyncInv(Player p, int slot)
		{
			if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, slot);
		}

		static void SyncBank(Player p, int i)
		{
			if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, PlayerItemSlotID.Bank1_0 + i);
		}

		static string _lastNote = "";
		static void Note(string s)
		{
			Last = s;
			if (s == _lastNote) return;   // "没带小鲸鱼"这类每秒一样的不刷日志
			_lastNote = s;
			DiagLog.Write("[invtidy] " + s);
		}

		// ───── 名单(名字包含 / 内部名 / id) ─────
		static bool Listed(List<string> list, Item it) => it != null && !it.IsAir && list.Count > 0 && list.Any(k => Stash.Matches(it, k));

		// ───── 读写配置 ─────
		static string ResolvePath()
		{
			string wp = WeaponPriority.FilePath;
			string dir = string.IsNullOrEmpty(wp) ? Path.Combine(Main.SavePath, "AiTerra") : Path.GetDirectoryName(wp);
			return Path.Combine(dir ?? Main.SavePath, "inv_tidy.json");
		}

		public static void EnsureLoaded(bool force = false)
		{
			if (_loaded && !force && Main.GameUpdateCount < _nextStat) return;
			_nextStat = Main.GameUpdateCount + 600;   // 最多 10 秒看一次文件改没改
			try
			{
				if (!_loaded || force || FilePath.Length == 0) FilePath = ResolvePath();
				if (!File.Exists(FilePath)) { _loaded = true; Save(); _mtime = File.GetLastWriteTimeUtc(FilePath); return; }
				var mt = File.GetLastWriteTimeUtc(FilePath);
				if (_loaded && mt == _mtime && !force) return;
				Parse(File.ReadAllText(FilePath, Encoding.UTF8));
				_mtime = mt;
				LoadError = "";
			}
			catch (Exception e) { LoadError = e.Message; }
			_loaded = true;
		}

		static void Parse(string text)
		{
			var root = JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })?.AsObject();
			if (root == null) return;
			bool B(JsonNode n, bool d) { try { return n == null ? d : n.GetValue<bool>(); } catch { return d; } }
			int I(JsonNode n, int d) { try { return n == null ? d : n.GetValue<int>(); } catch { return d; } }
			List<string> L(JsonNode n) => n is JsonArray a ? a.Select(x => x?.ToString() ?? "").Where(x => x.Trim().Length > 0).Select(x => x.Trim()).ToList() : new List<string>();
			On = B(root["on"], true);
			var s = root["summons"] as JsonObject;
			SummonsOn = B(s?["on"], true);
			SummonKeep = Math.Max(1, I(s?["keep_on_body"], 1));
			ObsoleteSummons = B(s?["obsolete_to_chest"], true);
			_neverObsolete = L(s?["never_obsolete"]);
			var w = root["weapons"] as JsonObject;
			WeaponsOn = B(w?["on"], true);
			ClassKeepTop = Math.Max(1, I(w?["class_keep_top"], 3));
			StaffKeep = Math.Max(1, I(w?["staff_keep"], 2));
			OffClassKeep = Math.Max(1, I(w?["offclass_keep_per_type"], 1));
			IncludeHotbar = B(w?["include_hotbar"], true);
			_alwaysKeep = L(w?["always_keep"]);
			_alwaysObsolete = L(w?["always_obsolete"]);
		}

		static JsonArray Arr(List<string> l) { var a = new JsonArray(); foreach (var x in l) a.Add(x); return a; }

		public static bool Save()
		{
			try
			{
				if (FilePath.Length == 0) FilePath = ResolvePath();
				var root = new JsonObject
				{
					["_说明"] = "AiTerra 背包整理(12-05)。on 总开关;summons:召唤物每种身上留 keep_on_body 个、多的进小鲸鱼,obsolete_to_chest 过时召唤物存包时进箱子,never_obsolete 永不算过时(名字/id);weapons:淘汰武器存包时存走,class_keep_top 本职业武器表身上留前几名武器,staff_keep 本职业召唤杖/哨兵杖各留几根,offclass_keep_per_type 别的职业每类留几把,include_hotbar 快捷栏的也存,always_keep 永远留(名字/id),always_obsolete 直接算淘汰。改完发 /inv_tidy {} 或等 10 秒自动重读",
					["on"] = On,
					["summons"] = new JsonObject { ["on"] = SummonsOn, ["keep_on_body"] = SummonKeep, ["obsolete_to_chest"] = ObsoleteSummons, ["never_obsolete"] = Arr(_neverObsolete) },
					["weapons"] = new JsonObject
					{
						["on"] = WeaponsOn, ["class_keep_top"] = ClassKeepTop, ["staff_keep"] = StaffKeep, ["offclass_keep_per_type"] = OffClassKeep, ["include_hotbar"] = IncludeHotbar,
						["always_keep"] = Arr(_alwaysKeep), ["always_obsolete"] = Arr(_alwaysObsolete),
					},
				};
				Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
				File.WriteAllText(FilePath, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), new UTF8Encoding(false));
				_mtime = File.GetLastWriteTimeUtc(FilePath);
				return true;
			}
			catch (Exception e) { LoadError = "写配置失败:" + e.Message; return false; }
		}

		// /inv_tidy 改配置:给了哪项改哪项,改了就写回文件
		public static void Set(System.Text.Json.JsonElement obj)
		{
			EnsureLoaded();
			if (obj.ValueKind != System.Text.Json.JsonValueKind.Object) return;
			bool changed = false;
			void B(string k, ref bool f) { if (obj.TryGetProperty(k, out var v) && v.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False) { f = v.GetBoolean(); changed = true; } }
			void I(string k, ref int f) { if (obj.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out int n)) { f = Math.Max(1, n); changed = true; } }
			void L(string k, ref List<string> f)
			{
				if (!obj.TryGetProperty(k, out var v)) return;
				var l = new List<string>();
				if (v.ValueKind == System.Text.Json.JsonValueKind.Array) foreach (var e in v.EnumerateArray()) l.Add(e.ValueKind == System.Text.Json.JsonValueKind.String ? e.GetString() : e.GetRawText());
				else if (v.ValueKind == System.Text.Json.JsonValueKind.String) l.AddRange((v.GetString() ?? "").Split(new[] { ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries));
				f = l.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
				changed = true;
			}
			B("on", ref On); B("summons", ref SummonsOn); B("obsolete_summons", ref ObsoleteSummons); B("weapons", ref WeaponsOn); B("hotbar", ref IncludeHotbar);
			I("summon_keep", ref SummonKeep); I("class_keep_top", ref ClassKeepTop); I("staff_keep", ref StaffKeep); I("offclass_keep", ref OffClassKeep);
			L("never_obsolete", ref _neverObsolete); L("always_keep", ref _alwaysKeep); L("always_obsolete", ref _alwaysObsolete);
			if (changed) Save();
		}

		static string J(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
		static string JL(IEnumerable<string> l) => "[" + string.Join(",", l.Select(x => "\"" + J(x) + "\"")) + "]";

		// 现在身上/小鲸鱼里的召唤物、哪些过时;身上哪些武器算淘汰、为什么
		public static string StatusJson(Player p)
		{
			EnsureLoaded();
			var sb = new StringBuilder("{\"ok\":true");
			sb.Append(",\"on\":").Append(On ? "true" : "false")
			  .Append(",\"file\":\"").Append(J(FilePath)).Append('"')
			  .Append(",\"load_error\":\"").Append(J(LoadError)).Append('"')
			  .Append(",\"era\":\"").Append(EraZh[WorldEra]).Append('"')
			  .Append(",\"summons\":{\"on\":").Append(SummonsOn ? "true" : "false").Append(",\"keep_on_body\":").Append(SummonKeep)
			  .Append(",\"obsolete_to_chest\":").Append(ObsoleteSummons ? "true" : "false").Append(",\"never_obsolete\":").Append(JL(_neverObsolete)).Append('}')
			  .Append(",\"weapons\":{\"on\":").Append(WeaponsOn ? "true" : "false").Append(",\"class\":\"").Append(J(WeaponPriority.MyClass)).Append('"')
			  .Append(",\"class_keep_top\":").Append(ClassKeepTop).Append(",\"staff_keep\":").Append(StaffKeep).Append(",\"offclass_keep_per_type\":").Append(OffClassKeep)
			  .Append(",\"include_hotbar\":").Append(IncludeHotbar ? "true" : "false")
			  .Append(",\"always_keep\":").Append(JL(_alwaysKeep)).Append(",\"always_obsolete\":").Append(JL(_alwaysObsolete)).Append('}');
			if (p != null)
			{
				var body = new List<string>(); var petL = new List<string>(); var obs = new List<string>(); var weap = new List<string>(); var kept = new List<string>();
				for (int s = 0; s < 58 && s < p.inventory.Length; s++)
				{
					var it = p.inventory[s];
					if (it == null || it.IsAir) continue;
					if (SummonOrMaterial(it))
					{
						if (ObsoleteSummon(it, out string w)) obs.Add($"身上第{s}格 {it.Name}×{it.stack}:{w}");
						else body.Add($"{it.Name}×{it.stack}(第{s}格)");
					}
					if (s < 50 && IsWeapon(it))
					{
						if (ObsoleteWeapon(p, s, out string ww)) weap.Add($"第{s}格 {it.Name}:{ww}");
						else kept.Add($"{it.Name}(第{s}格{(KeepSpecial(it, out string ks) ? "," + ks : s == p.selectedItem ? ",手上" : it.favorited ? ",收藏" : "")})");
					}
				}
				foreach (var b in p.bank?.item?.Take(BankSlots) ?? Enumerable.Empty<Item>())
				{
					if (b == null || b.IsAir || !SummonOrMaterial(b)) continue;
					if (ObsoleteSummon(b, out string w)) obs.Add($"小鲸鱼 {b.Name}×{b.stack}:{w}");
					else petL.Add($"{b.Name}×{b.stack}");
				}
				sb.Append(",\"summons_on_body\":").Append(JL(body)).Append(",\"summons_in_pet\":").Append(JL(petL))
				  .Append(",\"obsolete_summons\":").Append(JL(obs)).Append(",\"obsolete_weapons\":").Append(JL(weap)).Append(",\"weapons_kept\":").Append(JL(kept))
				  .Append(",\"has_pet\":").Append(PetBank.HasPet(p) ? "true" : "false");
			}
			sb.Append(",\"last\":\"").Append(J(Last)).Append("\"}");
			return sb.ToString();
		}
	}
}
