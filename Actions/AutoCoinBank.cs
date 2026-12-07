using System.Linq;
using Terraria;

namespace AiTerra
{
	// 【身上钱多了就存进宠物】(11-06 主播:身上超过 10 金时打开宠物把钱放进去)。
	// 存钱罐里的钱照样能买东西、重铸(原版买东西会从存钱罐扣),死了也不会掉。
	// 只在手上没活的时候做:打架、挖、放东西、挥武器、开着箱子/商店/对话、回城、换世界、重铸、回家存放、别的宠物存取时都不动;
	// 宠物不在身边就不动。一次没存成(被打断、宠物满了)歇 30 秒再看
	public static class AutoCoinBank
	{
		public static bool Enabled = true;                 // Config.AutoBankCoins 写进来;/pet_bank {"op":"auto_coins"} 临时开关
		// 前期(没进困难模式)身上 3 金就存,困难模式 10 金(11-12 主播,专家死了掉钱多)。agent 用 {"gold":N} 设过就按它的
		static long? _customCopper;
		public static long ThresholdCopper
		{
			get => _customCopper ?? (Main.hardMode ? 10 * 10000 : 3 * 10000);
			set => _customCopper = value;
		}
		const int CheckEvery = 60, RetryTicks = 60 * 30;
		static int _check, _cool;
		static bool _mine;
		public static string Last = "";

		public static long PocketCopper(Player p) => Utils.CoinsCount(out _, p.inventory.Take(58).ToArray());

		static string Busy(Player p)
		{
			if (PetBank.IsRunning) return "宠物存取中";
			if (HomeStash.IsRunning) return "回家存放中";
			if (ReforgeJob.IsRunning) return "重铸中";
			if (SellJob.IsRunning) return "卖东西中";
			if (Recall.IsRunning || WorldSwitch.IsRunning) return "回城/换世界中";
			if (Combat.HoldsHand) return "在打架";
			if (p.itemAnimation > 0 || ItemUseCoordinator.IsActive || MineCoordinator.IsActive || PlaceAction.IsRunning || PlaceAnywhere.IsRunning) return "手上在干活";
			if (p.talkNPC != -1 || p.chest != -1 || BotShop.IsOpen()) return "开着对话/箱子/商店";
			if (p.grapCount > 0 || p.mount.Active) return "钩爪/坐骑";
			return null;
		}

		public static void Tick()
		{
			// 自己发起的那次存完了,记一下结果
			if (_mine && !PetBank.IsRunning)
			{
				_mine = false;
				Last = $"{PetBank.Outcome} {PetBank.Last} {PetBank.Reason}".Trim();
				if (PetBank.Outcome != "done") _cool = RetryTicks;
				DiagLog.Write($"[autocoin] 结束:{Last}");
			}
			if (!Enabled || ++_check < CheckEvery) return;
			_check = 0;
			if (_cool > 0) { _cool -= CheckEvery; return; }
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active || p.dead) return;
			long pocket = PocketCopper(p);
			if (pocket <= ThresholdCopper) return;
			// 只存金币和铂金币(主播 11-10)。超过线的全是银币铜币时存不了什么,别开宠物空转
			if (!p.inventory.Take(58).Any(it => it != null && !it.IsAir && it.type is Terraria.ID.ItemID.GoldCoin or Terraria.ID.ItemID.PlatinumCoin)) return;
			if (Busy(p) != null) return;
			if (PetBank.FindPet(p) == null) return;
			if (!PetBank.Start("deposit", "", 0, "", out string why, PetBank.Coins))
			{
				Last = "没存成:" + why;
				_cool = RetryTicks;
				DiagLog.Write($"[autocoin] 身上 {ReforgeJob.Money(pocket)},{Last}");
				return;
			}
			_mine = true;
			DiagLog.Write($"[autocoin] 身上 {ReforgeJob.Money(pocket)} 超过 {ReforgeJob.Money(ThresholdCopper)},打开宠物存钱");
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			long pocket = p != null && p.active ? PocketCopper(p) : 0;
			return "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false")
				+ ",\"threshold\":\"" + ReforgeJob.Money(ThresholdCopper) + "\",\"pocket\":\"" + ReforgeJob.Money(pocket) + "\""
				+ ",\"busy\":\"" + HttpServerSystem.JsonEscPublic(p != null && p.active ? Busy(p) ?? "" : "") + "\""
				+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}";
		}
	}
}
