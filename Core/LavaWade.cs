using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 岩浆免疫的剩余时长。两处要用:寻路拿它决定岩浆格是墙(Lava)还是能趟(Wade),生存反射拿它决定要不要把人拽出来。
	// 免疫有两个来源:黑曜石皮药水(会过期)和装备(熔岩靴、泰拉闪耀靴之类,当无限)。
	// 原版每帧先在 ResetEffects 把 lavaImmune 清零,等算到 buff、装备才重新置上;帧中间去读是假的,只有 PostUpdate 读得准,
	// 所以由 LavaWadePlayer 在 PostUpdate 拍一张快照,别处只读快照
	public static class LavaWade
	{
		// 人在岩浆外:免疫至少还剩这么久,才敢把岩浆排进路线(走完一趟穿岩浆的路还够爬出来)
		public const int PlanTicks = 1800;
		// 人已经泡在岩浆里:剩这么多就照样按能走来规划。要求再高的话起点姿态算不出来(bad_start),人只能泡着等免疫掉光
		public const int EscapeTicks = 180;
		// 剩得比这少,生存反射才接手(跳、垫块)。跟 EscapeTicks 相等,寻路和反射不会同一时刻抢身体
		public const int ReflexTicks = EscapeTicks;
		// 泡在岩浆里时黑曜石皮剩得比这少,身上有药就续一瓶
		public const int RefillTicks = 600;

		// 岩浆模式(/nav_caps {"lava":true}):不管免疫剩多少,寻路一律当岩浆能趟
		public static bool ForceMode;

		struct Snap
		{
			public bool Immune;      // 这帧末 lavaImmune
			public int PotionLeft;   // 黑曜石皮还剩几 tick;0 = 没有药(或者是无尽的)
			public bool Endless;     // 黑曜石皮是无尽续着的
			public uint Tick;        // 拍快照时的 GameUpdateCount
		}
		static Snap _snap;

		public static bool InfiniteBuff => _snap.Endless;

		public static void Sample(Player p)
		{
			int slot = p.FindBuffIndex(BuffID.ObsidianSkin);
			// 11-25 克 1:无尽黑曜石皮(更好的体验 / 两人合计)的 buffTime 永远只剩 1 秒左右,得像装备那样当无限
			bool endless = slot >= 0 && PotionPool.Sustains(p, BuffID.ObsidianSkin);
			_snap = new Snap
			{
				Immune = p.lavaImmune,
				Endless = endless,
				PotionLeft = slot < 0 || endless ? 0 : p.buffTime[slot],
				Tick = Main.GameUpdateCount,
			};
		}

		// 免疫还剩几 tick:装备(或无尽药)= int.MaxValue,不免疫 = 0。快照超过 2 帧没更新就当不免疫。
		// 装备和药水同时有时按药水报,药水一过期下次快照自然变成无限
		public static int ImmuneTicks
		{
			get
			{
				uint stale = Main.GameUpdateCount - _snap.Tick;
				if (stale > 2 || !_snap.Immune) return 0;
				if (_snap.PotionLeft <= 0) return int.MaxValue;
				return _snap.PotionLeft - (int)stale;
			}
		}

		// 现在的免疫全靠药水
		public static bool FromPotion => _snap.Immune && _snap.PotionLeft > 0;

		// 拍寻路快照时问:这一趟岩浆能不能当 Wade。人已在岩浆里就放宽到 EscapeTicks
		public static bool AllowForPlan(Player p)
		{
			if (ForceMode) return true;
			int need = Touches(p) ? EscapeTicks : PlanTicks;
			return ImmuneTicks >= need;
		}

		// 碰撞箱压到的格子里有没有岩浆,一滴也算(跟生存反射同一口径)。右/下边缘往回收 1 像素
		public static bool Touches(Player p)
		{
			var (left, right) = Predicates.BodyCols(p);
			var (top, bottom) = Predicates.BodyRows(p);
			for (int col = left; col <= right; col++)
			{
				for (int row = top; row <= bottom; row++)
				{
					if (TileAsk.Liquid(col, row, LiquidID.Lava)) return true;
				}
			}
			return false;
		}

		public static string Describe()
		{
			int left = ImmuneTicks;
			if (left <= 0) return "不免疫";
			if (left != int.MaxValue) return $"黑曜石皮剩{left / 60}秒";
			return _snap.Endless ? "无尽黑曜石皮" : "装备免疫";
		}
	}

	public sealed class LavaWadePlayer : ModPlayer
	{
		public override void PostUpdate()
		{
			if (Player.whoAmI != Main.myPlayer) return;
			LavaWade.Sample(Player);
		}
	}
}
