using System.Reflection;
using Terraria;
using Terraria.Audio;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【马上喝药,不走挥手动画】(11-24 联机第九天 鱼文第 1 条:boss 战里自动战斗一直在挥武器,/use_item 弱效治疗药水 一直回 busy_swinging,
	// 280 血掉到 14 血,当晚至少三次死亡是"喝不上药")。原版快捷回血/回魔/buff 键都不走举手动画,挥着武器也当场生效。
	// 这里照抄 Player.QuickHeal 的"一件物品"那段(tML 1.4.4.9 反编译 Player.cs:6294),只是换成指定的那一格:
	// ItemCheck_CheckCanUse → 音效 → ApplyPotionDelay(药水病)→ ItemLoader.UseItem → ApplyLifeAndOrMana → buff → 扣一个。
	// 三个 Player 私有函数用反射调(缓存)
	public static class DrinkNow
	{
		static readonly MethodInfo _canUse = typeof(Player).GetMethod("ItemCheck_CheckCanUse", BindingFlags.Instance | BindingFlags.NonPublic);
		static readonly MethodInfo _delay = typeof(Player).GetMethod("ApplyPotionDelay", BindingFlags.Instance | BindingFlags.NonPublic);
		static readonly MethodInfo _apply = typeof(Player).GetMethod("ApplyLifeAndOrMana", BindingFlags.Instance | BindingFlags.NonPublic);

		// 原版快捷键能不举手用的:回血/回魔药水、消耗型 buff 药水和吃的。
		// 生命水晶、魔力水晶、召唤物这些不算(它们在 ItemCheck 里改上限/生成东西,得真挥一下)
		public static bool Drinkable(Item it) =>
			it != null && !it.IsAir && it.consumable
			&& (it.healLife > 0 || it.healMana > 0 || it.buffType > 0 && (it.useStyle == ItemUseStyleID.DrinkLiquid || it.useStyle == ItemUseStyleID.EatFood))
			&& it.type != ItemID.LifeCrystal && it.type != ItemID.ManaCrystal && it.type != ItemID.LifeFruit;

		// 成功返回 "",否则返回错误代码,detail 写给人看的原因
		public static string Try(Player p, Item it, out string detail)
		{
			detail = "";
			if (p.dead) { detail = "人死着"; return "dead"; }
			if (p.cursed || p.CCed) { detail = "被诅咒/冻住/石化,原版这时什么都喝不了"; return "cant_use_now"; }
			if (it.potion && p.potionDelay > 0) { detail = $"药水病还剩 {p.potionDelay / 60 + 1} 秒"; return "potion_sickness"; }
			bool wantsLife = it.healLife > 0, wantsMana = it.healMana > 0, buff = it.buffType > 0;
			if (wantsLife && !wantsMana && !buff && p.statLife >= p.statLifeMax2) { detail = "血是满的,没喝(省药)"; return "full_life"; }
			if (wantsMana && !wantsLife && !buff && p.statMana >= p.statManaMax2) { detail = "魔力是满的,没喝"; return "full_mana"; }
			if (_canUse != null && !(bool)_canUse.Invoke(p, new object[] { it })) { detail = "原版 CanUseItem 不让用(模组钩子/条件不满足)"; return "cant_use_now"; }
			SoundEngine.PlaySound(it.UseSound, p.position);
			if (it.potion)
			{
				if (_delay != null) _delay.Invoke(p, new object[] { it });
				else { p.potionDelay = p.potionDelayTime; p.AddBuff(BuffID.PotionSickness, p.potionDelay); }
			}
			ItemLoader.UseItem(it, p);
			if (_apply != null) _apply.Invoke(p, new object[] { it });
			else
			{
				if (it.healLife > 0) { int h = p.GetHealLife(it, true); p.statLife = System.Math.Min(p.statLifeMax2, p.statLife + h); p.HealEffect(h); }
				if (it.healMana > 0) { int m = p.GetHealMana(it, true); p.statMana = System.Math.Min(p.statManaMax2, p.statMana + m); p.ManaEffect(m); }
			}
			if (it.buffType > 0) p.AddBuff(it.buffType, it.buffTime == 0 ? 3600 : it.buffTime);
			if (ItemLoader.ConsumeItem(it, p)) it.stack--;
			if (it.stack <= 0) it.TurnToAir();
			Recipe.FindRecipes();
			return "";
		}
	}
}
