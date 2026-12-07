using Terraria;
using Terraria.UI;

namespace AiTerra
{
	// 【新饰品栏自动戴】(11-12 主播,专家模式:恶魔之心吃了多一个饰品栏,"吃完自动把好饰品戴进新格子")。
	// 只在"能用的饰品栏变多"那一刻做一次(吃了恶魔之心),不会把 agent 手动 /unequip 脱掉的又戴回去。
	// 挑法:背包里的饰品(不含时装类),原版 AccCheck 说能戴进这一格的(同种/同类翅膀冲突的不行),
	// 专家饰品优先,再按稀有度、防御。戴上记 accessory_equipped 事件
	public static class AccessoryFill
	{
		static int _prevSlots = -1;
		// 原版 ItemSlot.AccCheck_ForLocalPlayer(private):true = 和已经戴着的冲突,不能戴进这一格
		static readonly System.Reflection.MethodInfo AccCheck = typeof(ItemSlot).GetMethod("AccCheck_ForLocalPlayer", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
		static bool Conflicts(Player p, Item it, int slot)
		{
			if (AccCheck != null) return AccCheck.Invoke(null, new object[] { p.armor, it, slot }) is true;
			for (int i = 3; i < 10; i++) if (p.armor[i] != null && !p.armor[i].IsAir && (p.armor[i].type == it.type || it.wingSlot > 0 && p.armor[i].wingSlot > 0)) return true;
			return false;
		}
		static uint _next;

		static int UsableSlots(Player p)
		{
			int n = 0;
			for (int i = 3; i < 10 && i < p.armor.Length; i++) if (p.IsItemSlotUnlockedAndUsable(i)) n++;
			return n;
		}

		public static void Tick()
		{
			if (Main.gameMenu) { _prevSlots = -1; return; }
			if (Main.GameUpdateCount < _next) return;
			_next = Main.GameUpdateCount + 60;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) return;
			int n = UsableSlots(p);
			if (_prevSlots >= 0 && n > _prevSlots)
			{
				DiagLog.Write($"[accfill] 饰品栏 {_prevSlots}→{n},往新格子戴一件");
				Fill(p);
			}
			_prevSlots = n;
		}

		public static void Fill(Player p)
		{
			for (int s = 3; s < 10 && s < p.armor.Length; s++)
			{
				if (!p.IsItemSlotUnlockedAndUsable(s) || p.armor[s] != null && !p.armor[s].IsAir) continue;
				int best = -1, bestScore = int.MinValue;
				for (int i = 0; i < 50; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir || !it.accessory || it.vanity) continue;
					if (Conflicts(p, it, s)) continue;
					int score = (it.expert ? 1000 : 0) + it.rare * 10 + it.defense;
					if (score > bestScore) { bestScore = score; best = i; }
				}
				if (best < 0) { DiagLog.Write($"[accfill] armor[{s}] 空着,背包里没有能戴的饰品"); continue; }
				var item = p.inventory[best];
				p.armor[s] = item;
				p.inventory[best] = new Item();
				Recipe.FindRecipes();
				DiagLog.Write($"[accfill] {item.Name} 从背包 {best} 号戴到 armor[{s}]");
				EventBus.Emit("accessory_equipped", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(item.Name) + "\",\"armor_slot\":" + s + ",\"why\":\"新饰品栏(恶魔之心)\"}");
			}
		}
	}
}
