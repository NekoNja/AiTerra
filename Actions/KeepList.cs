using System.Collections.Generic;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 背包满了箱子就掏不动:原版 LootAll 把装不下的原样放回箱子,好东西看得见拿不走。
	// 这里的办法是【真删掉】没用的东西。
	// 和 ThrowItems 是两回事,别合:那边是暂时丢地上、合完再捡回来;这边是一路往下走不回头,只能删。
	public static class KeepList
	{
		// 总开关,默认关 = 不动背包。以前 TerrariaBotMod 用钩子替掉了 Sweep/Drop/MakeRoom(直播一直两个 mod 一起开,
		// 实际效果就是关着:Sweep 不删、Drop 恒 false、MakeRoom 只报空格数)。合成 Ai terra 后用这个开关保持那个效果
		public static bool Disabled = true;

		// 背包 0..49 算;50..57 是钱币/弹药格,不碰。0..9 是手上要用的(HomeInHotbar 把镐/平台钉在这儿),腾位置时不碰
		const int HotbarEnd = 10, InvEnd = 50;

		// 用户点名的垃圾:这一路确实用不上,只占格子。以后要加就加在这里。
		// 芦苇呼吸管、木质回旋镖、长矛、再生法杖、梯凳、丛林草种子、植物纤维绳索宝典;
		// 三发猎枪:带在身上军火商就满足入住条件先来占房,爆破专家可能就不来了,而整条线指望他卖雷管
		static readonly HashSet<int> Junk = new(new int[]
		{
			ItemID.BreathingReed, ItemID.WoodenBoomerang, ItemID.Spear, ItemID.StaffofRegrowth,
			ItemID.PortableStool, ItemID.JungleGrassSeeds, ItemID.VineRopeCoil, ItemID.Boomstick,
		});

		// 草药和草药种子。原版没有草药集合(Sets.GrassSeeds 是草皮种子,不是这个),只能按 id:
		// 草药 313..318 加寒颤棘 2358,种子 307..312 加 2357
		static bool Herb(int type) =>
			type is (>= ItemID.Daybloom and <= ItemID.Fireblossom)
				or (>= ItemID.DaybloomSeeds and <= ItemID.FireblossomSeeds)
				or ItemID.Shiverthorn or ItemID.ShiverthornSeeds;

		// 矿石问原版 TileID.Sets.Ore,不点名(锡/铅/钨/铂的 id 不连号,点名一定漏)。
		// 用户说的是矿不含锭:锭的 createTile 是 -1,天然判不进来
		static bool Ore(Item it)
		{
			var ores = TileID.Sets.Ore;
			int tile = it.createTile;
			return tile >= 0 && tile < ores.Length && ores[tile];
		}

		// 该不该删。矿石也能放置,所以名单要独立判,不能被"能放置 = 建材留着"的想法救回来
		public static bool Drop(Item it)
		{
			// 收藏是用户自己钉的,哪张名单都盖不过
			if (Disabled || it is not { IsAir: false } || it.favorited) return false;
			return Junk.Contains(it.type) || Herb(it.type) || Ore(it);
		}

		static void Discard(Player p, int slot, string verb)
		{
			var it = p.inventory[slot];
			DiagLog.Write($"[keep] {verb} {it.Name}x{it.stack} (槽{slot})");
			p.inventory[slot] = new Item();
		}

		// 拿到就删,不等背包满(人的做法:ctrl+左键进垃圾桶)。名单上的东西留着本身就有害(猎枪招错人),
		// MakeRoom 只在缺格子时才动手,管不到这个。热键栏也扫 —— 枪放在 0..9 一样招人;
		// HomeInHotbar 钉在那儿的镐/平台不在名单上,不会误删
		public static void Sweep()
		{
			if (Disabled) return;
			var p = Main.LocalPlayer;
			if (p is not { active: true }) return;
			int end = System.Math.Min(InvEnd, p.inventory.Length), removed = 0;
			for (int slot = 0; slot < end; slot++)
			{
				if (!Drop(p.inventory[slot])) continue;
				Discard(p, slot, "拿到就扔");
				removed++;
			}
			if (removed > 0) Recipe.FindRecipes();
		}

		// 删到至少 want 个空格,返回删完的空格数。
		// 两遍,都从背包尾往前(靠后的是一路顺手捡的,靠前的是开局带的和刚掏出来的):
		//   1) 名单上的垃圾;
		//   2) 还不够就删"要保的"以外的任何东西。名单只是顺手清垃圾用的,不能当成腾位置的唯一许可 ——
		//      背包 40 格全是名单外的建材时一件都删不掉,买雷管当场卡死
		public static int MakeRoom(int want)
		{
			var p = Main.LocalPlayer;
			if (Disabled) return p == null ? 0 : Free(p);
			if (p is not { active: true }) return 0;
			int before = Free(p);
			if (before >= want) return before;

			var passes = new (System.Func<Item, bool> take, string verb)[]
			{
				(Drop, "删"),
				(it => it is { IsAir: false } && !Protected(it), "腾位置,扔"),
			};
			int removed = 0;
			foreach (var (take, verb) in passes)
				for (int slot = InvEnd - 1; slot >= HotbarEnd && before + removed < want; slot--)
				{
					if (!take(p.inventory[slot])) continue;
					Discard(p, slot, verb);
					removed++;
				}

			int after = Free(p);
			if (removed > 0) Recipe.FindRecipes();
			DiagLog.Write(removed > 0
				? $"[keep] 删了{removed}件,空格 {before}→{after}"
				: $"[keep] 要{want}格但全是要保的,空格={after}");
			return after;
		}

		// 腾位置时也不删的:这一路真正还要用的东西
		static bool Protected(Item it)
		{
			// 收藏;魂、钥匙、boss 召唤物、宝藏袋(11-19 克 bug 9,见 Category)
			if (it.favorited || Category(it) != null) return true;
			int t = it.type;
			// 11-05:土和石头是垫脚、搭桥、填水的料,背包一满被当白板杂物删了,8000 土就是这么没的
			bool staples = t is ItemID.Torch or ItemID.Dynamite or ItemID.GoldenKey or ItemID.ShadowKey or ItemID.DirtBlock or ItemID.StoneBlock
				|| CraftCoordinator.IsWood(t);
			bool tool = it.pick > 0 || it.axe > 0 || it.hammer > 0;
			var plat = TileID.Sets.Platforms;
			bool platform = it.createTile >= 0 && it.createTile < plat.Length && plat[it.createTile];
			// 2026-10-29:以前只保镐斧锤木材平台,背包一满就从后往前把武器、护甲、饰品当垃圾 new Item() 删了,
			// 连掉落物都不留 —— 那是把家底扔了。现在装备、弹药药水、有价材料、有稀有度的一律保
			bool gear = it.damage > 0 || it.defense > 0 || it.accessory || it.vanity || it.wingSlot > 0;
			bool supplies = it.ammo > 0 || it.healLife > 0 || it.healMana > 0;
			bool valuable = (it.material && it.value > 0) || it.rare > 0;
			return staples || tool || platform || gear || supplies || valuable;
		}

		// ───────────── 默认留在身上的类别 ─────────────
		// 【魂、钥匙、boss 召唤物默认留身上】(11-19 联机第五天 克 bug 9:/stash 默认规则把暗影之魂存进箱子(正在攒做钥匙,以为刷没了);
		// /pet_bank deposit 不写 item 把夜光钥匙存进小鲸鱼,要召宝箱怪时找不到;/stash all 存走火枪子弹、步枪)。
		// /stash 默认规则、/stash {"all":true}、/home_stash 从宠物取出来的、/pet_bank deposit 不写 item 都不收这几类(点名 only/items 才收)。
		// keep 里也可以直接写类别名:souls/魂、keys/钥匙、summons/召唤物、ammo/弹药(在用武器的弹药),见 Stash.KeepListed、SellJob.KeepTypes

		// 各种魂:光明/暗影/飞翔/视域/力量/恐惧
		public static bool IsSoul(Item it) => it != null && !it.IsAir && it.type is ItemID.SoulofLight or ItemID.SoulofNight or ItemID.SoulofFlight
			or ItemID.SoulofSight or ItemID.SoulofMight or ItemID.SoulofFright;

		// 各种钥匙:金钥匙、暗影钥匙、夜光钥匙、光明钥匙、五种生物群系宝箱钥匙、神庙钥匙
		public static bool IsKey(Item it) => it != null && !it.IsAir && it.type is ItemID.GoldenKey or ItemID.ShadowKey or ItemID.LightKey or ItemID.NightKey
			or ItemID.JungleKey or ItemID.CorruptionKey or ItemID.CrimsonKey or ItemID.HallowedKey or ItemID.FrozenKey or ItemID.DungeonDesertKey
			or ItemID.TempleKey;

		// boss/事件召唤物:原版排序表里算"召唤 boss"的(史莱姆王冠、可疑眼球、机械魔眼/蠕虫/骷髅头、明胶水晶、天界符……),
		// 再加几样表里没有的(向导巫毒娃娃、松露虫、七彩草蛉、蜥蜴电池、埃特尼亚水晶、海盗地图、雪球、日耀碑牌……)和召唤 boss 的材料(晶状体、腐肉、椎骨……)
		public static bool IsBossSummon(Item it)
		{
			if (it == null || it.IsAir) return false;
			if (it.type < ItemID.Sets.SortingPriorityBossSpawns.Length && ItemID.Sets.SortingPriorityBossSpawns[it.type] >= 0) return true;
			return SummonExtra.Contains(it.type);
		}

		static readonly HashSet<int> SummonExtra = new()
		{
			ItemID.GuideVoodooDoll, ItemID.ClothierVoodooDoll, ItemID.TruffleWorm, ItemID.EmpressButterfly, ItemID.LihzahrdPowerCell,
			ItemID.DD2ElderCrystal, ItemID.QueenSlimeCrystal, ItemID.MechdusaSummon, ItemID.PirateMap, ItemID.SnowGlobe, ItemID.SolarTablet,
			ItemID.GoblinBattleStandard, ItemID.PumpkinMoonMedallion, ItemID.NaughtyPresent, ItemID.BloodMoonStarter, ItemID.CelestialSigil,
			ItemID.Lens, ItemID.RottenChunk, ItemID.Vertebrae, ItemID.VilePowder, ItemID.ViciousPowder, ItemID.ViciousMushroom, ItemID.VileMushroom,
			// 金冠/铂金冠:做史莱姆王冠的材料(11-22 大师档 鱼 bug 3:金冠是时装,被出售策略当「时装」卖了,只能再做一个)
			ItemID.GoldCrown, ItemID.PlatinumCrown,
		};

		// 这件属于哪个默认留身上的类别。不属于返回 null
		// 11-24 联机第九天(鱼文第 10 条、克文第 7 条):/stash、/home_stash 把宝藏袋存进家里箱子(世吞、骷髅王、史莱姆王的袋子,
		// 写 keep:"souls,keys,summons,ammo" 也挡不住),每次都要 /find_chests 找出来再取回。
		// 宝藏袋算一个类别:默认、all、home_stash 都留在身上;真要存在 only 里点名("bags"/"宝藏袋")
		public static string Category(Item it) =>
			IsSoul(it) ? "souls" : IsKey(it) ? "keys" : IsBossSummon(it) ? "summons" : IsBag(it) ? "bags" : null;

		public static bool IsBag(Item it) => it != null && !it.IsAir && it.type > 0 && it.type < ItemID.Sets.BossBag.Length && ItemID.Sets.BossBag[it.type];

		// 【还要用的月亮材料默认留身上】(11-28 大师第六天 克1:/stash 不带 only 把日耀碎片×52 存进家里箱子,凑第三张天界符时白跑一趟;
		// 鱼那边夜明锭×25 也被快速堆叠堆进了箱子)。四柱碎片(星旋 3456/星云 3457/日耀 3458/星尘 3459)、夜明矿、夜明锭:
		// 天界符(四种碎片各 12)、夜明锭(夜明矿 4)、月亮装备/武器都要,打月总前后一直在用。
		// /stash 默认规则、/stash all、/home_stash 从宠物取出来的、快速堆叠都不收;真要存用 only 点名(名字/id,或类别名 lunar/fragments/四柱碎片)。
		// 不放进 Category:Category 还管拾取白名单(LootPickup.AlwaysWanted)和出售策略,这里只管"别存走"。要加别的"还要用"的材料加在这张表里
		public static readonly HashSet<int> LunarMaterials = new()
		{
			ItemID.FragmentVortex, ItemID.FragmentNebula, ItemID.FragmentSolar, ItemID.FragmentStardust,
			ItemID.LunarOre, ItemID.LunarBar,
		};

		public static bool IsLunarMaterial(Item it) => it != null && !it.IsAir && LunarMaterials.Contains(it.type);

		// keep 里写的是不是类别名,是就返回规范名(souls/keys/summons/ammo),不是返回 null
		public static string CategoryToken(string k)
		{
			switch ((k ?? "").Trim().ToLowerInvariant())
			{
				case "souls": case "soul": case "魂": case "各种魂": return "souls";
				case "keys": case "key": case "钥匙": case "各种钥匙": return "keys";
				case "summons": case "summon": case "召唤物": case "boss召唤物": case "boss 召唤物": return "summons";
				case "ammo": case "弹药": case "子弹": return "ammo";
				case "bags": case "bag": case "宝藏袋": case "宝箱袋": case "boss袋": case "袋子": return "bags";
				// 11-28:四柱碎片/夜明矿/夜明锭(见 LunarMaterials)。不认单写"碎片"两个字:那样 only:"碎片" 原来按名字包含能存水晶碎片,改成类别就存不了了
				case "lunar": case "fragments": case "fragment": case "四柱碎片": case "月亮材料": case "夜明材料": return "lunar";
				default: return null;
			}
		}

		// 类别名对上这件没有。ammo = 在用武器的弹药(热键栏武器、各伤害类型最强那把用的弹药)
		public static bool CategoryMatch(Player p, Item it, string token) => token switch
		{
			"souls" => IsSoul(it),
			"keys" => IsKey(it),
			"summons" => IsBossSummon(it),
			"ammo" => InUseAmmo(p, it),
			"bags" => IsBag(it),
			"lunar" => IsLunarMaterial(it),
			_ => false,
		};

		// 【在用武器的弹药】(11-19 克 bug 9:/stash all 存走火枪子弹)。热键栏 0~9 里的武器、以及背包里各伤害类型最强那把
		// (自动战斗会把它换上热键栏,Combat.KeepBestInHotbar)要用的弹药
		public static bool InUseAmmo(Player p, Item it)
		{
			if (p == null || it == null || it.IsAir || it.ammo <= 0 || it.notAmmo) return false;
			for (int i = 0; i < InvEnd && i < p.inventory.Length; i++)
			{
				var w = p.inventory[i];
				if (w == null || w.IsAir || w.useAmmo <= 0 || w.useAmmo != it.ammo || w.damage <= 0) continue;
				if (i < HotbarEnd || InUseWeapon(p, w)) return true;
			}
			return false;
		}

		// 【在用的武器/工具】(11-19 克 bug 9:/stash all 把步枪存走):热键栏里的;背包里同伤害类型(近战/远程/魔法/召唤)按面板伤害最强的那把;
		// 最好的镐。/stash all 也不收(热键栏本来就不动,这里管的是在背包 10~49 格、自动战斗会换上来用的那几件)
		public static bool InUseWeapon(Player p, Item it)
		{
			if (p == null || it == null || it.IsAir) return false;
			if (it.pick > 0)
			{
				int best = 0;
				for (int i = 0; i < InvEnd && i < p.inventory.Length; i++) if (p.inventory[i] is { IsAir: false } x) best = System.Math.Max(best, x.pick);
				return it.pick >= best;
			}
			if (it.damage <= 0 || it.ammo > 0 || it.consumable || it.axe > 0 || it.hammer > 0) return false;
			int top = 0;
			for (int i = 0; i < InvEnd && i < p.inventory.Length; i++)
			{
				var x = p.inventory[i];
				if (x == null || x.IsAir || x.damage <= 0 || x.ammo > 0 || x.consumable || x.pick > 0 || x.axe > 0 || x.hammer > 0) continue;
				if (x.DamageType == it.DamageType) top = System.Math.Max(top, x.damage);
			}
			return it.damage >= top;
		}

		// 【本职业武器优先表里登记的武器留身上】(11-28 大师第六天 克1:/stash 不带 only 两次存走利刃台风,泡泡枪、夜光也被存走一次)。
		// 根因(日志 ClientB 1127_210551):武器优先表换快捷栏(WeaponPriority.KeepInHotbar "换下 泡泡枪")和放东西腾快捷栏
		// (PlaceAction "给 土块 腾格:挤掉第 6 格 利刃台风")会把法表第 2、3 名挤回背包 10~49 格;/stash 的"留在身上"规则(Stash.Keep)
		// 只留每种伤害类型每秒伤害最高的一把,于是被挤下来的这几把都当"多余的武器"存进了箱子。
		// 现在:本人职业(/weapon_class)那张表里登记了的武器,按表里名次在【身上有的】本职业表武器里排进前 ClassKeepTop 名,就留身上
		// (/stash 默认规则、all、/pet_bank deposit 不写 item 都按这条;点名 only/items 照存)。没设职业的角色不按这条。
		// 只认表里明写的(RankIn);表里没写、靠"伤害×出手频率"临时排名的新武器照旧按每秒伤害那条
		public static int ClassKeepTop = 10;

		public static bool ClassTableWeapon(Player p, Item it)
		{
			if (ClassKeepTop <= 0 || p == null || it == null || it.IsAir || it.damage <= 0 || it.ammo > 0 || it.consumable) return false;
			string cls = WeaponPriority.ClassOf(p);
			if (string.IsNullOrEmpty(cls)) return false;
			int r = WeaponPriority.RankIn(cls, it.type);
			if (r == int.MaxValue) return false;
			// 身上(背包 0~57)排在它前面的本职业表武器有几种,够 ClassKeepTop 种了它就不算"在用的"
			var better = new HashSet<int>();
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var o = p.inventory[i];
				if (o == null || o.IsAir || o.type == it.type || o.damage <= 0 || o.consumable) continue;
				if (WeaponPriority.RankIn(cls, o.type) < r && better.Add(o.type) && better.Count >= ClassKeepTop) return false;
			}
			return true;
		}

		// 背包 0..49 里的空格数
		public static int Free(Player p)
		{
			int end = System.Math.Min(InvEnd, p.inventory.Length), empty = 0;
			for (int slot = 0; slot < end; slot++)
				if (p.inventory[slot] is not { IsAir: false }) empty++;
			return empty;
		}
	}
}
