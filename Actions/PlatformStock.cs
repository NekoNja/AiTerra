using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 木平台常备库存:低于 Low 就拿背包里真实的木材合到 High,不管谁在用、流程走到哪。
	// 背包 198 木材却因为平台见底悬在半空,是最冤的失败。木材不够就等,不凭空补。
	public class PlatformStock : ModSystem
	{
		public const int ItemId = ItemID.WoodPlatform;

		const int Low = 50, High = 150;      // 与 python 侧 PLAT_LOW / PLAT_HIGH 一致
		const int WoodReserve = 30;          // 留给房子家具的木材,平台不许吃
		const int CheckEvery = 30;
		const int RetryCooldown = 600;       // 真合不出来:别每半秒重试
		const int ShortRetry = 60;           // 配方表没建好 / 木材暂时不够:一秒后再看

		static int _nextTry;

		// GameUpdateCount 每进一次世界从 0 数;上一局的 _nextTry 留着会让新局开头几十秒不补
		public override void OnWorldLoad() => _nextTry = 0;

		// 每 20 次检查才说一句,别刷屏
		static bool Chatty(uint now) => now % (CheckEvery * 20) == 0;

		public static void Tick()
		{
			if (Main.LocalPlayer?.active != true || Harvest.IsRunning) return;   // 边砍边合,砍树的木材目标永远到不了
			uint now = Main.GameUpdateCount;
			if (now % CheckEvery > 0) return;

			int plats = Predicates.Have(ItemId);
			bool cooling = now < _nextTry;
			// 冷却里也要吭声:不然上游只看到"等平台 0/20",分不清是没在补还是补不动
			if (cooling && plats < Low && Chatty(now))
				DiagLog.Write($"[platstock] 平台{plats}/{Low},在等冷却到{_nextTry}帧");
			if (cooling || plats >= Low) return;

			int logs = Predicates.Have(ItemID.Wood);
			// 一次合成出 2 块平台
			int batches = System.Math.Min((High - plats + 1) / 2, logs - WoodReserve);
			if (batches < 1)
			{
				// 木材不够是"再等等"不是失败:刚进世界背包没读完会读到 0,
				// 吃长冷却的话连几轮就是两千多帧,人早到房址干等了
				_nextTry = ShortRetry + (int)now;
				if (Chatty(now))
					DiagLog.Write($"[platstock] 木材{logs}(留{WoodReserve})不够合平台,平台{plats}/{Low},过{ShortRetry}帧再看");
				return;
			}

			CraftCoordinator.Craft(ItemId, 2 * batches);
			int after = Predicates.Have(ItemId);
			string stop = CraftCoordinator.LastStop;
			DiagLog.Write($"[platstock] 平台{plats}<{Low},木材{logs} → 合到 {after} stop={stop}");
			// no_recipe 多半是刚进世界配方表还没建:短冷却。实测长冷却时 1200 帧才补上,房子 1040 帧就要用
			if (after <= plats) _nextTry = (stop == "no_recipe" ? ShortRetry : RetryCooldown) + (int)now;
		}
	}
}
