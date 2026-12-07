using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【事件里的击杀分】(11-07 主播:事件里高分怪优先打,会掉装备;海盗船、船长要比普通海盗优先,
	// 人类玩家一场海盗能打 3~4 艘船,测试里只打了一艘)。分数照原版算进度的规则,对过 tModLoader 的 IL:
	//   入侵(哥布林、海盗、霜月军团、火星):NPC.checkDead 扣 Main.invasionSize 用的是 NPCID.Sets.InvasionSlotCount[type]
	//     (前面那串 switch:船长 5、海盗船 10、哥布林召唤师 10 是旧代码,随后被这个数组覆盖),
	//     而且只在 NPC.GetNPCInvasionGroup(type) == Main.invasionType 时算
	//   南瓜月 NPC.CheckProgressPumpkinMoon、霜月 NPC.CheckProgressFrostMoon:按类型查表 × GetMoonEventPointScalar()
	// 海盗船船身打不动(dontTakeDamage),要打的是它的炮(PirateShipCannon):炮按船的分算
	public static class EventValue
	{
		// 不在事件里、或者不是这场事件的怪:0
		public static float Of(NPC n)
		{
			if (n == null || !n.active) return 0f;
			int type = n.type == NPCID.PirateShipCannon ? NPCID.PirateShip : n.type;
			if (Main.invasionType > 0 && NPC.GetNPCInvasionGroup(type) == Main.invasionType)
				return NPCID.Sets.InvasionSlotCount[type];
			if (Main.pumpkinMoon) return Pumpkin(type) * MoonScalar;
			if (Main.snowMoon) return Frost(type) * MoonScalar;
			// 撒旦军队不设 Main.invasionType(DD2Event 自己管)。原版 GetMonsterPointsWorth 每只 1 分(专家 2);
			// 不杀这一波过不去的门槛怪(食人魔、黑暗法师、Betsy)当高分
			if (Dd2.Ongoing && Dd2.IsFoe(n)) return Dd2.GateFoe(type) ? 50f : Dd2.PointsPerKill;
			return 0f;
		}

		// 原版 NPC.GetMoonEventPointScalar(私有):大师 2.5、专家 2、普通 1
		static float MoonScalar => Main.masterMode ? 2.5f : Main.expertMode ? 2f : 1f;

		// 这一下把事件里的高分怪打死了就记一行(数这场打掉几艘海盗船、几个船长用)
		public static int HighValueKills;
		public static void NoteHit(NPC target)
		{
			if (target == null || target.life > 0) return;
			float v = Of(target);
			if (v <= 1f) return;
			HighValueKills++;
			DiagLog.Write($"[event] 打死 {target.TypeName} 事件分{v:0}(本次开游戏第 {HighValueKills} 只高分怪)");
		}

		// 海盗船是打炮、炮全没了船才沉,船不是我们打死的:每帧看场上的船,少了一艘就记一行
		public static int ShipsSunk;
		static readonly System.Collections.Generic.HashSet<int> _ships = new();
		public static void Tick()
		{
			if (_ships.Count == 0 && Main.invasionType != InvasionID.PirateInvasion) return;
			_ships.RemoveWhere(i =>
			{
				var n = Main.npc[i];
				if (n.active && n.type == NPCID.PirateShip) return false;
				ShipsSunk++;
				DiagLog.Write($"[event] 海盗船沉了(本次开游戏第 {ShipsSunk} 艘)");
				return true;
			});
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == NPCID.PirateShip) _ships.Add(i);
		}

		// 有没有事件在打(入侵、南瓜月、霜月)
		public static bool Active => Main.invasionType > 0 || Main.pumpkinMoon || Main.snowMoon || Dd2.Ongoing;

		// 选目标时的加分(格):每翻一倍分 +PerDoubling 格,封顶 MaxBonus。普通怪(1 分)0;
		// 船长 5 分 +14、海盗船 10 分 +20;南瓜王 150 分封顶 45
		const float PerDoubling = 6f, MaxBonus = 45f;
		public static float BonusCells(NPC n)
		{
			float v = Of(n);
			return v <= 1f ? 0f : System.MathF.Min(MaxBonus, PerDoubling * System.MathF.Log2(v));
		}

		// CheckProgressPumpkinMoon 的表(type - 305 的 switch)
		static float Pumpkin(int type) => type switch
		{
			>= 305 and <= 314 => 1f,     // 稻草人
			315 => 50f,                  // 无头骑士
			325 => 75f,                  // 哀木
			326 => 2f,                   // 树精
			327 => 150f,                 // 南瓜王
			329 => 5f,                   // 地狱犬
			330 => 10f,                  // 恶灵
			_ => 0f
		};

		// CheckProgressFrostMoon 的表(type - 338 的 switch)
		static float Frost(int type) => type switch
		{
			338 or 339 or 340 => 1f,     // 精灵僵尸
			341 => 20f,                  // 礼物宝箱怪
			342 => 2f,                   // 姜饼人
			343 => 18f,                  // 雪人
			344 => 50f,                  // 常绿尖叫怪
			345 => 150f,                 // 冰雪女王
			346 => 100f,                 // 圣诞坦克
			347 => 8f,                   // 精灵直升机
			348 or 349 => 4f,            // 胡桃夹士
			350 => 3f,                   // 精灵弓箭手
			351 => 10f,                  // 坎卜斯
			352 => 5f,                   // 雪花怪
			_ => 0f
		};
	}
}
