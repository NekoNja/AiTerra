using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【最近一次喝治疗药:谁喝的、几秒前、回了多少】(11-30 传奇档 bug 14:鱼满血时 /use_item 治疗药水 回「药水病还剩 60 秒」,
	// 是自动战斗/保命反射刚喝过,agent 这边看不到,以为接口坏了)。
	// 所有喝回血药的路(原版 QuickHeal、DrinkNow 当场喝、举手喝)都会先调 ItemLoader.UseItem、回完血再调 ItemLoader.ConsumeItem
	// (tML 1.4.4.9 反编译 Player.cs:6311/6326、DrinkNow.cs),在这两处一前一后量血,差值就是这瓶实际回的血。
	// 谁喝的:调用方喝之前设 Who(用 By(...) 包一下);没设的算「原版快捷回血/其他」
	public static class PotionLog
	{
		// 调用方在喝之前设,喝完清掉。只在主线程用
		public static string Who;
		// Bot 层按 controlQuickHeal(原版在这一帧稍后才喝)用:几帧内喝的都算它
		static string _hint;
		static uint _hintTick;

		public static string LastWho = "", LastItem = "";
		public static int LastHealed = -1, LastHpAfter, LastSickS;
		public static long LastMs;   // EventBus.NowMs(),0 = 本次进游戏还没喝过

		static int _preLife = -1;
		static uint _preTick;

		public static void Hint(string who) { _hint = who; _hintTick = Main.GameUpdateCount; }

		// p.QuickHeal() 之类包一下:PotionLog.By("保命反射", () => p.QuickHeal())
		public static void By(string who, System.Action drink)
		{
			string old = Who;
			Who = who;
			try { drink(); }
			finally { Who = old; }
		}

		static bool IsHeal(Item it, Player p) =>
			it != null && !it.IsAir && it.healLife > 0 && p != null && p.whoAmI == Main.myPlayer && !Main.dedServ;

		internal static void BeforeUse(Item it, Player p)
		{
			if (!IsHeal(it, p)) return;
			_preLife = p.statLife;
			_preTick = Main.GameUpdateCount;
		}

		internal static void AfterConsume(Item it, Player p)
		{
			if (!IsHeal(it, p)) return;
			int healed = _preLife >= 0 && Main.GameUpdateCount - _preTick <= 2 ? p.statLife - _preLife : -1;
			_preLife = -1;
			string who = Who;
			if (string.IsNullOrEmpty(who) && _hint != null && Main.GameUpdateCount - _hintTick <= 3) who = _hint;
			if (string.IsNullOrEmpty(who)) who = "原版快捷回血/其他(没标来源:手按快捷键或别的模块)";
			Record(p, who, ItemNames.Safe(it), healed);
		}

		// 不走 UseItem/ConsumeItem 的(饥荒自动吃蘑菇直接 Heal)自己记
		public static void Record(Player p, string who, string item, int healed)
		{
			LastWho = who ?? "";
			LastItem = item ?? "";
			LastHealed = healed;
			LastHpAfter = p.statLife;
			LastSickS = p.potionDelay / 60;
			LastMs = EventBus.NowMs();
			DiagLog.Write($"[potion] {LastWho} 喝了 {LastItem},回 {(healed >= 0 ? healed.ToString() : "?")} 血,现在 {p.statLife}/{p.statLifeMax2},药水病 {LastSickS} 秒");
		}

		public static int AgoS => LastMs <= 0 ? -1 : (int)((EventBus.NowMs() - LastMs) / 1000);

		// 给人看的一句;没喝过返回 ""
		public static string Text()
		{
			if (LastMs <= 0) return "";
			return $"最近一次喝治疗药:{AgoS} 秒前 {LastWho} 喝了 {LastItem}," + (LastHealed >= 0 ? $"回了 {LastHealed} 血" : "回了多少没量到") + $"(喝完 {LastHpAfter} 血)";
		}

		// /state 里的对象;没喝过给 null
		public static string Json()
		{
			if (LastMs <= 0) return "null";
			return "{\"who\":\"" + HttpServerSystem.JsonEscPublic(LastWho) + "\",\"item\":\"" + HttpServerSystem.JsonEscPublic(LastItem)
				+ "\",\"ago_s\":" + AgoS + ",\"healed\":" + LastHealed + ",\"hp_after\":" + LastHpAfter + "}";
		}
	}

	public class PotionLogItem : GlobalItem
	{
		public override bool? UseItem(Item item, Player player)
		{
			PotionLog.BeforeUse(item, player);
			return null;
		}

		public override bool ConsumeItem(Item item, Player player)
		{
			PotionLog.AfterConsume(item, player);
			return true;
		}
	}
}
