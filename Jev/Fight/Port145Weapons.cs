using System.Collections.Generic;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【Port145(1.4.5.8 移植模组)新武器的特殊用法】(11-22 主播:"部分帕鲁的召唤物没有做适配,对于一些 1.45 新加的新型武器需要测试并适配")。
	// 改动只写在 Ai terra 里,Port145 不动(主播:"145 模组只是 145")。没装 Port145 时这里全是空表,什么都不改。
	// 每件为什么这样归类、实测数据见 docs/PORT145_COMBAT_1122.md。
	//   NotWall   弹幕不撞墙、但其实要视线的主武器 —— 不当"穿墙补刀"(补刀位只在看不见目标时用)
	//             闪电之击:蓄能点沿视线放到光标处,12px 内有怪就吸上去跟着劈;电弧涌动:从手到光标打电弧,碰墙就停;
	//             燧石:点按出一道扇形斩击(原版判"人打得到")
	//   Slash     燧石按斩击剑算(点按斩击 ×1.78,不蓄力),不按引导武器一直按住
	//   ToolWeapon 带斧力的武器:斧头回旋镖(飞出去顺手砍树),Combat.UsableAny 别当工具排除
	//   RangePx   估射程(按原版发射规则):电弧涌动主弧到光标、副弧挑 1000×800 内的怪,按 28 格算
	//   Single    同时只能有一只的召唤物:场上有了再按 = 火绒狐举在手里喷火 / 捣蛋猫杀掉重召,召唤物格数不涨。
	//             family 里任意一只在场就别再拿这几根杖去补格子(否则召 3 下不涨就停 60 秒,别的杖也不召了)
	public static class Port145Weapons
	{
		static bool _ready;
		static readonly HashSet<int> _notWall = new(), _slash = new(), _toolWeapon = new();
		static readonly Dictionary<int, float> _range = new();
		// 召唤杖 → 同一家的召唤物弹幕(火绒狐两种互相顶掉、捣蛋猫两种互相顶掉)
		static readonly Dictionary<int, int[]> _single = new();
		public static bool Loaded { get; private set; }

		static int Item(Mod m, string name) => m.TryFind<ModItem>(name, out var mi) ? mi.Type : -1;
		static int Proj(Mod m, string name) => m.TryFind<ModProjectile>(name, out var mp) ? mp.Type : -1;

		static void Ready()
		{
			if (_ready) return;
			_ready = true;
			if (!ModLoader.TryGetMod("Port145", out var m)) return;
			Loaded = true;
			foreach (var n in new[] { "LightningStrike", "ArcSurge", "DeadCellsFlint" }) if (Item(m, n) is int t and > 0) _notWall.Add(t);
			if (Item(m, "DeadCellsFlint") is int flint and > 0) _slash.Add(flint);
			if (Item(m, "Axearang") is int axe and > 0) _toolWeapon.Add(axe);
			if (Item(m, "ArcSurge") is int arc and > 0) _range[arc] = 28f * 16f;
			_glacier = Item(m, "GlacierFang");
			int[] fox = { Proj(m, "PalworldMinionFoxsparks"), Proj(m, "PalworldMinionTrustyFoxsparks") };
			int[] cat = { Proj(m, "PalworldMinionCattiva"), Proj(m, "PalworldMinionTrustyCattiva") };
			foreach (var n in new[] { "PalworldMinionFoxsparks", "PalworldMinionTrustyFoxsparks" }) if (Item(m, n) is int t and > 0) _single[t] = fox;
			foreach (var n in new[] { "PalworldMinionCattiva", "PalworldMinionTrustyCattiva" }) if (Item(m, n) is int t and > 0) _single[t] = cat;
		}

		public static bool NotWall(int type) { Ready(); return _notWall.Contains(type); }

		// 【冰川之牙:按住蓄力】(11-30 主播:"145 的蓄力法师冰霜肉前武器,从冰雪箱子里开的,自动战斗需要适配")。
		// Port145 wpn-7/GlacierFangShot.cs 照 1.4.5 AI_208:按住时冰锥举在手前蓄力,每帧 +1(缺魔慢速时 +0.4),到 60 原版自己松手出手;
		// 出手时按 r = 蓄力/60(不满 10 帧算 0)放大:伤害、击退 ×(1+3r),穿透 1→3(每穿一个 ×0.66),判定框四周 +22px,
		// 弹速 4→15 每步、满蓄一帧走 3 步(extraUpdates 2),重力 0.15→0.025 每步(蓄过 45 帧就几乎直飞)。20、40 帧各再扣一次蓝。
		// 以前的问题:
		//   - 每帧伤害按"持续开火、每 24 帧一发 11"算,满蓄一发 44 没算进去;
		//   - 提前量按出手速度 4 算(满蓄实际 45px/帧),准星推到怪前面老远;
		//   - 缺魔时蓄满要 150 帧,超过"持续开火每 90 帧松一帧重挑",半蓄就被放出去。
		// 现在:一直按到原版自己松手(Combat/BossFire 不定时松)、按满蓄弹道瞄(Ballistics)、按"满蓄一发 ×4 / 整轮帧数"算每帧伤害(WeaponRotation)
		static int _glacier = -1;
		public const float ChargeFull = 60f, ChargeMult = 4f, ChargeSpeed = 15f, ChargeGravity = 0.025f;
		public const int ChargeSteps = 3, ChargeTail = 10;   // 满蓄一帧 3 步;蓄力时原版每帧 SetDummyItemTime(10),出手后还占手 10 帧
		public static bool ChargeShot(int type) { Ready(); return type > 0 && type == _glacier; }
		// 一整轮(按下 → 蓄满 → 出手后占手那几帧)多少帧。1.4.5 魔力 V2:蓝不够一发时蓄力和占手都 ×2.5(Port145 ManaPlayer.SlowMagicMultiplier)
		public static float ChargeCycleFrames(Player p, Item it)
		{
			float slow = Port145Compat.ManaV2 && p.statMana < p.GetManaCost(it) ? 2.5f : 1f;
			return (ChargeFull + ChargeTail) * slow;
		}
		public static bool Slash(int type) { Ready(); return _slash.Contains(type); }
		public static bool ToolWeapon(int type) { Ready(); return _toolWeapon.Contains(type); }

		// 【骷髅头法书当主武器】(11-22 主播:"骷髅王掉落的骨头书,成为了前期不可或缺的穿墙/追踪武器")。
		// Port145 rework-mage 按 1.4.5 改了:使用 26→32、弹速 3.5→4.5;骷髅头寿命 480、穿墙(在实心块里每帧多扣 33 寿命,只穿得过几格厚)、追踪惯性 32→20。
		// 原来它算"穿墙补刀"(弹幕不撞墙),只在看不见目标时用:看得见时只带它一下都不打,隔墙打 12 格外的也不当目标。
		// 开着时:还算穿墙(Stash 照样留着它、隔墙照样能打),但不再只当补刀,看得见时也和别的主武器比每帧伤害;没实测射程时按 PierceDefaultCells 算
		public static bool SkullBookMain = false;   // 11-22 实测看得见时 176 秒伤(太空枪 75);直播前先默认关,/combat_tune {"skull_main":true} 打开
		const float SkullBookPierceCells = 24f;
		public static bool MainThroughWall(int type) => SkullBookMain && type == Terraria.ID.ItemID.BookofSkulls && Loaded0();
		public static float? PierceDefaultPx(int type) => MainThroughWall(type) ? SkullBookPierceCells * 16f : null;
		static bool Loaded0() { Ready(); return Loaded; }
		public static float? RangePx(int type) { Ready(); return _range.TryGetValue(type, out float r) ? r : null; }

		// 这根杖是"同时只能有一只"的,而且它那一家已经有一只在场了
		public static bool SingleAlreadyOut(Player p, Item it)
		{
			Ready();
			if (it == null || it.IsAir || !_single.TryGetValue(it.type, out var family)) return false;
			foreach (int t in family) if (t > 0 && p.ownedProjectileCounts[t] > 0) return true;
			return false;
		}
	}
}
