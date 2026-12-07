using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【饥荒世界吃饭】(11-29 天顶第 1 期,docs/ZENITH_ADAPT_20261129.md 一-1)。
	// 饥荒种子(天顶也算)吃饱 buff 一没就进 332 稍饿 → 333 饥饿 → 334 饥饿至死(Player.UpdateHungerBuffs 10464)。
	// remix+饥荒(天顶)前两段各 28800 帧 = 8 分钟;334 不会自己消失,停自然回血、持续掉血,满血约 50 秒死。
	// 332 没有惩罚,333 防御 -2、伤害 -5%。吃任何吃饱类食物都顶掉这三个(AddBuff 的 IsFedState 分支,Player.cs:6080);
	// 吃蘑菇(物品 5)回到 332 重新计时(Player.TryToResetHungerToNeutral)。
	// 以前只有 DrinkBuffs 开着才吃,装了「更好的体验」默认关 → 直播配置根本不吃,约 16 分钟饿死。
	// 规则:333/334 不看任何开关立刻吃最便宜的;332 时身上吃的够 Reserve 份以上也吃(吃饱 buff 有属性加成),留着的那几份等饿了再吃。
	// 背包和「更好的体验」药水袋里的都算。没吃的只剩蘑菇时,饿了吃蘑菇(要没有药水病)
	public static class Hunger
	{
		public static bool Enabled = true;
		// 332 稍饿时身上至少要有这么多份吃的才吃,少了留到 333 再吃
		public static int Reserve = 3;

		const string Log = "[hunger]";
		public const int Peckish = 332, Hungry = 333, Starving = 334;
		static readonly HashSet<int> WellFed = new() { BuffID.WellFed, BuffID.WellFed2, BuffID.WellFed3 };

		static string _last = "";
		static uint _noFoodLogAt;
		public static int Eaten;

		public static bool Applies => Main.dontStarveWorld;

		// 身上现在是哪一段饥饿:0 吃饱/没有,332/333/334
		public static int Stage(Player p, out int ticks)
		{
			ticks = 0;
			int stage = 0;
			for (int i = 0; i < Player.MaxBuffs; i++)
			{
				int b = p.buffType[i];
				if (p.buffTime[i] <= 0) continue;
				if (b is Hungry or Starving or Peckish && b > stage) { stage = b; ticks = p.buffTime[i]; }
			}
			return stage;
		}

		public static bool IsFood(Item it) => it != null && !it.IsAir && it.stack > 0 && it.consumable && WellFed.Contains(it.buffType);

		static IEnumerable<Item> Foods(Player p)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (IsFood(p.inventory[i])) yield return p.inventory[i];
			foreach (var it in ImproveBags.PotionBagItems(p))
				if (IsFood(it)) yield return it;
		}

		public static int FoodCount(Player p) => Foods(p).Sum(it => it.stack);

		// 没有吃饱饭的食物时的兜底:背包里第一格蘑菇
		static Item Mushroom(Player p) => PackScan.First(p, it => it.type == ItemID.Mushroom);

		// AutoConsume.Tick 每 30 帧调一次,排在所有开关前面(保命,同黑曜石皮)
		public static void Tick(Player p)
		{
			if (!Enabled || !Applies || p.dead) return;
			int stage = Stage(p, out int left);
			if (stage == 0) return;
			int have = FoodCount(p);
			bool must = stage is Hungry or Starving;
			if (!must && have < Reserve) return;
			// 最便宜的先吃:吃饱时间、档位都差不多时没必要先吃贵的
			var food = Foods(p).OrderBy(it => it.value).ThenBy(it => it.buffTime).FirstOrDefault();
			if (food != null)
			{
				if (!Terraria.ModLoader.CombinedHooks.CanUseItem(p, food)) return;
				string why = stage == Starving ? "饥饿至死" : stage == Hungry ? "饥饿" : $"稍饿(还剩 {left / 60} 秒,身上 {have} 份)";
				string name = food.Name;   // 吃掉最后一份后物品变空气,名字要先取
				DiagLog.Write($"{Log} {why},吃一个 {name}");
				AutoConsume.Drink(p, food);
				Eaten++;
				_last = $"{why} → 吃了 {name}";
				return;
			}
			if (!must) return;
			var mush = Mushroom(p);
			if (mush != null && p.potionDelay <= 0 && !p.HasBuff(BuffID.PotionSickness))
			{
				// 照原版 ApplyPotionDelay(Player.cs:53212)吃蘑菇那一段:回血、药水病、回到稍饿
				int hpB = p.statLife;
				p.Heal(mush.healLife);
				PotionLog.Record(p, "饥荒自动吃蘑菇", mush.Name, p.statLife - hpB);
				p.potionDelay = p.potionDelayTime;
				p.AddBuff(BuffID.PotionSickness, p.potionDelay);
				p.TryToResetHungerToNeutral();
				if (--mush.stack <= 0) mush.TurnToAir();
				Eaten++;
				_last = "没吃的,吃了一个蘑菇回到稍饿";
				DiagLog.Write($"{Log} {(stage == Starving ? "饥饿至死" : "饥饿")},没有吃的,吃蘑菇回到稍饿(还剩 {mush.stack} 个)");
				return;
			}
			if (Main.GameUpdateCount - _noFoodLogAt > 60 * 60)
			{
				_noFoodLogAt = Main.GameUpdateCount;
				_last = stage == Starving ? "饥饿至死,身上没吃的" : "饥饿,身上没吃的";
				DiagLog.Write($"{Log} {_last}{(mush != null ? "(有蘑菇,药水病没过)" : "")}");
			}
		}

		// /situation 一行;不是饥荒世界返回空
		public static string Line(Player p)
		{
			if (!Applies) return "";
			int stage = Stage(p, out int left);
			string s = stage switch
			{
				Starving => "饥饿至死(掉血、不回血,马上吃)",
				Hungry => $"饥饿(还剩{left / 60}秒变饥饿至死)",
				Peckish => $"稍饿(还剩{left / 60}秒变饥饿)",
				_ => "吃饱",
			};
			for (int i = 0; i < Player.MaxBuffs; i++)
				if (WellFed.Contains(p.buffType[i]) && p.buffTime[i] > 0) { s = $"吃饱(还剩{p.buffTime[i] / 60}秒)"; break; }
			int n = FoodCount(p);
			return $"饥饿:{s},身上吃的{n}份{(n == 0 ? "(没吃的了!钓鱼做熟鱼、摇树掉水果、打猎)" : "")}";
		}

		public static string StatusJson(Player p)
		{
			int stage = p == null ? 0 : Stage(p, out _);
			return "{\"applies\":" + (Applies ? "true" : "false") + ",\"on\":" + (Enabled ? "true" : "false")
				+ ",\"stage\":" + stage + ",\"food\":" + (p == null ? 0 : FoodCount(p)) + ",\"reserve\":" + Reserve
				+ ",\"eaten\":" + Eaten + ",\"last\":\"" + HttpServerSystem.JsonEscPublic(_last) + "\"}";
		}
	}
}
