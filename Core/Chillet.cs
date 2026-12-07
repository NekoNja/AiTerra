using System;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【疾旋鼬坐骑(Port145 帕鲁-2)】(11-23 主播:"我还希望加入疾旋鼬 在寻路和战斗模块中,以及巨大龙蛋的寻找,以及肉前肉后的不同")。全文 docs/CHILLET_EGG_1123.md。
	//
	// 原版(1.4.5.8 Mount.SetAsChillet,Port145 Content/pal-2/ChilletMounts.cs 照抄):
	//   普通版(坐骑 62/63):跑速 3、冲刺速度 6.5、加速 0.32、跳 8.01×6 帧;可靠版(64/65):冲刺 9、跳 8.1×11 帧。身高 +4,没有飞行时间。
	//   摔伤 ×0.5(门槛不变,还是 25 格起扣);blockExtraJumps 没设 = 骑着能用云朵瓶这类二段跳;
	//   不在 MountID.Sets.CanUseHooks 里:钩爪一挂上就下坐骑(tML 1.4.4 GrappleMovement 骑着任何坐骑都下);
	//   不是 dismountsOnItemUse:骑着能挥武器、放召唤。骑着近战/远程/魔法/召唤伤害 +10%。
	//   冲撞(dashType 6,Port145 ChilletDash.cs):双击方向键;起冲横速 16(地上起冲带 −4 小跳)、>12 时每帧 ×0.992、>冲刺速度时 ×0.96,
	//   冲完 dashDelay 20;冲刺全程拿"人框 + 前方 60px"碰怪:伤害 32(可靠版 150)× 召唤总倍率,击退 6,怪无敌 20 帧,自己碰撞无敌 10 帧。
	// tML 里这些都是模组类型(坐骑/物品/物块 ID 不是 62/5665/752),按 Port145 的内部名查。
	//
	// 肉前肉后(11-23 主播"你定吧",定成 A+B):
	//   赶路:没翅膀、不在飞行坐骑模式时骑它(肉前基本都是这样);有翅膀(肉后通常有)就不骑它赶路,翅膀/扫帚优先。
	//   有可靠版就骑可靠版(冲刺 9 跳得高,冲撞 150),普通版留着。
	//   战斗:没翅膀时 boss 战骑着打(+10%、冲撞);有翅膀时不骑(骑着翅膀不能飞,肉后 boss 要飞着躲)。每个 boss 骑不骑按实测定(ChilletRide.BossRule)
	public static class Chillet
	{
		// /nav_caps {"chillet":false} 关寻路骑乘;/chillet {"combat":false} 关战斗骑乘
		public static bool UseNav = true, UseCombat = true;

		static bool _looked;
		static int _mNormal = -1, _mIgnis = -1, _mTrusty = -1, _mTrustyIgnis = -1;
		static int _iNormal = -1, _iIgnis = -1, _iTrusty = -1, _iTrustyIgnis = -1;
		static int _eggItem = -1, _eggTile = -1;

		static void Look()
		{
			if (_looked) return;
			_looked = true;
			try
			{
				if (!ModLoader.TryGetMod("Port145", out _)) return;
				int M(string n) => ModContent.TryFind<ModMount>("Port145", n, out var m) ? m.Type : -1;
				int I(string n) => ModContent.TryFind<ModItem>("Port145", n, out var m) ? m.Type : -1;
				_mNormal = M("Chillet"); _mIgnis = M("ChilletIgnis"); _mTrusty = M("TrustyChillet"); _mTrustyIgnis = M("TrustyChilletIgnis");
				_iNormal = I("PalworldPetChillet"); _iIgnis = I("PalworldPetChilletIgnis");
				_iTrusty = I("PalworldMountTrustyChillet"); _iTrustyIgnis = I("PalworldMountTrustyChilletIgnis");
				_eggItem = I("PalworldChilletEgg");
				_eggTile = ModContent.TryFind<ModTile>("Port145", "PalworldChilletEgg", out var t) ? t.Type : -1;
				DiagLog.Write($"[chillet] Port145 类型:坐骑 {_mNormal}/{_mIgnis}/{_mTrusty}/{_mTrustyIgnis} 物品 {_iNormal}/{_iIgnis}/{_iTrusty}/{_iTrustyIgnis} 龙蛋物品 {_eggItem} 物块 {_eggTile}");
			}
			catch (Exception e) { DiagLog.Write("[chillet] 查 Port145 类型失败:" + e.Message); }
		}

		public static bool Loaded { get { Look(); return _mNormal >= 0; } }
		public static int EggItem { get { Look(); return _eggItem; } }
		public static int EggTile { get { Look(); return _eggTile; } }

		public static bool IsChillet(int mountType)
		{
			if (mountType < 0) return false;
			Look();
			return mountType == _mNormal || mountType == _mIgnis || mountType == _mTrusty || mountType == _mTrustyIgnis;
		}
		public static bool IsTrusty(int mountType) { Look(); return mountType >= 0 && (mountType == _mTrusty || mountType == _mTrustyIgnis); }
		public static bool Riding(Player p) => p != null && p.mount.Active && IsChillet(p.mount.Type);

		public static bool IsChilletItem(Item it)
		{
			if (it == null || it.IsAir) return false;
			Look();
			return it.type == _iNormal || it.type == _iIgnis || it.type == _iTrusty || it.type == _iTrustyIgnis;
		}

		// 身上(坐骑栏 + 背包)最好的那只:可靠版优先。没有 = -1
		public static int BestMount(Player p)
		{
			if (p == null) return -1;
			Look();
			if (_mNormal < 0) return -1;
			int best = -1, score = 0;
			void Try(Item it)
			{
				if (!IsChilletItem(it) || it.mountType < 0) return;
				int s = IsTrusty(it.mountType) ? 2 : 1;
				if (s > score) { score = s; best = it.mountType; }
			}
			Try(p.miscEquips[3]);
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Try(p.inventory[i]);
			return best;
		}
		public static bool Has(Player p) => BestMount(p) >= 0;

		// 数据(读 tML 里注册的坐骑数据,不写死)
		public static Terraria.Mount.MountData Data(int type) => type >= 0 && type < Terraria.Mount.mounts.Length ? Terraria.Mount.mounts[type] : null;

		// 冲撞参数(见文件头;Port145 ChilletDash.cs 核对):(起速, 第一段衰减上限, 第一段衰减, 第二段衰减, 冷却)
		// 11-23 实测(/debug_mount 平地):12 以上每帧净 ×0.9855,12 以下 ×0.96;地上起冲竖直 -3.6
		// 这里填代码值 0.992:跳跃表 StepAir 自己会先减原版空中减速(RunSlowdown×0.5),再乘这个系数,(v-0.1)×0.992 ≈ 净 0.9855。
		// 早先填净值 0.9855 等于减速算了两遍,模型冲出 310px/27 帧,实测 379px/33 帧,冲刺跳落点比模型远 1.6~1.8 格(冲刺跳跃会话 11-23 报的);
		// 改成 0.992 后模型 384px/32 帧
		public const float DashStart = 16f, DashCap = 12f, DashDecay = 0.992f, DashDecay2 = 0.96f;
		public const int DashCooldown = 20;
		public static int DashDamageBase(int mountType) => IsTrusty(mountType) ? 150 : 32;

		// 骑上(直接 SetMount,不走坐骑栏:走位每 2 秒会把史莱姆鞍换进坐骑栏)。who = 谁骑的(日志)
		public static bool Mount(Player p, string who, string why)
		{
			if (p == null || !p.active || p.dead) return false;
			if (Riding(p)) return true;
			int t = BestMount(p);
			if (t < 0 || p.mount.Active || p.grapCount > 0 || p.pulley || !p.mount.CanMount(t, p)) return false;
			p.mount.SetMount(t, p);
			if (!Riding(p)) return false;
			Mounts++;
			DiagLog.Write($"[chillet] {who} 骑上{(IsTrusty(t) ? "可靠的" : "")}疾旋鼬({why}) 人({(int)(p.Center.X / 16)},{(int)((p.position.Y + p.height) / 16)})");
			return true;
		}

		public static bool Dismount(Player p, string who, string why)
		{
			if (!Riding(p)) return false;
			p.mount.Dismount(p);
			Dismounts++;
			DiagLog.Write($"[chillet] {who} 下疾旋鼬({why}) 人({(int)(p.Center.X / 16)},{(int)((p.position.Y + p.height) / 16)})");
			return true;
		}

		public static int Mounts, Dismounts;

		// 肉前肉后的赶路规则:能用翅膀(装着而且没关 /nav_caps wings)或开着飞行坐骑模式 → 不骑它赶路
		public static bool TravelRule(Player p, bool hasWings, out string why)
		{
			why = "";
			if (!UseNav) { why = "nav_caps chillet 关"; return false; }
			if (!Has(p)) { why = "身上没有疾旋鼬"; return false; }
			if (hasWings) { why = Main.hardMode ? "肉后有翅膀,翅膀优先" : "有翅膀,翅膀优先"; return false; }
			if (Nav.Game.NavSnapshot.UseBroom && Nav.Game.NavSnapshot.BroomOf(p) >= 0) { why = "飞行坐骑模式开着"; return false; }
			return true;
		}
	}
}
