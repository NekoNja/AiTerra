using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【打完特殊怪捡掉落再走】(11-09 主播:"做,打完捡了再走";"如果捡不下了就打开宠物放东西进去")。
	// 赶路途中 FightBreak 为特殊怪(Combat.SpecialFoe:冰雪巨人、沙尘精、宝箱怪、boss……)停下来打,打死了:
	//   1. 赶路这一趟挂起(NavRunner.SuspendForLoot,id 不变,/nav2/status 报 paused、pause_reason "loot")
	//   2. LootSweep 以它死的地方为中心捡怪物掉的东西(稀有的先捡)
	//   3. 有东西因为背包放不下没捡:PetBank 把背包里该存的存进宠物(和 /stash 同一套留身上的规则),再捡一轮
	//   4. 接着赶路(NavRunner.ResumeSuspended,同一个 id 从人现在的位置重新规划)
	// 外面叫停、发了新导航、人死了:挂起的那一趟作废,不再接
	public static class FightLoot
	{
		const string Log = "[fightloot]";
		const int Radius = 25;
		const int Seconds = 60;
		const int FarCells = 80;   // 12-05:死的地方离人超过这么多格(回城/传送过)就不回去捡

		enum Ph { Idle, Sweep, WaitBank, Bank, SweepAgain, Resume }
		static Ph _ph = Ph.Idle;
		static Vector2 _center;
		static string _what = "", _endWhy = "";
		// 收尾:LootSweep 收自己最后那一件的导航要下一帧才真停,等它停了再接着赶路(11-09 测试:同一帧就接,
		// 看到导航还在跑,当成被别的导航顶掉,把赶路作废了)。_lastSub = 收尾时还在跑的那一趟(LootSweep 的)
		static int _lastSub, _waitTicks;
		const int ResumeWaitTicks = 60 * 20, BankWaitTicks = 60 * 15;

		public static bool Active => _ph != Ph.Idle;

		// FightBreak 打完时调:死掉的特殊怪(名字、最后位置)。返回 true = 接手了,FightBreak 别再接着走
		public static bool Begin(Player p, List<(string Name, Vector2 Pos)> killed)
		{
			if (Active || killed.Count == 0 || !NavRunner.CurrentIsTravel) return false;
			// 【存箱/卖东西的寻路别被拽回去捡】(12-05 克 #16:双子打完 home_stash 魔镜回家,卖东西的寻路一开工就被
			// "打死了宝箱怪,附近 25 格掉落 16 件,先捡"挂起,人从家 (3202) 跑回 250 格外的场地 (3446),卖东西 45 秒超时 stash_sell_timeout,
			// 存箱和捡东西来回跑了两趟、一分半才存完)。存箱/卖东西在跑时不接;人已经离开死的地方很远(回城/传送过)也不回去捡
			if (HomeStash.IsRunning || Stash.IsRunning || SellJob.IsRunning)
			{
				DiagLog.Write($"{Log} 打死了 {string.Join("、", killed.Select(k => k.Name))},但{(HomeStash.IsRunning ? "回家存箱" : Stash.IsRunning ? "存箱" : "卖东西")}在跑,不挂起它去捡");
				return false;
			}
			float awayCells = Vector2.Distance(p.Center, killed[0].Pos) / 16f;
			if (awayCells > FarCells)
			{
				DiagLog.Write($"{Log} 打死了 {string.Join("、", killed.Select(k => k.Name))},人已经离开那里 {(int)awayCells} 格(回城/传送过),不回去捡");
				return false;
			}
			_center = killed[0].Pos;
			_what = string.Join("、", killed.Select(k => k.Name));
			int loot = Nearby(p, out int full);
			if (loot + full == 0) { DiagLog.Write($"{Log} 打死了 {_what},附近没有掉落,接着走"); return false; }
			if (!NavRunner.SuspendForLoot()) return false;
			DiagLog.Write($"{Log} 打死了 {_what},附近 {Radius} 格掉落 {loot + full} 件(背包放不下 {full} 件),先捡");
			if (full > 0 && loot == 0 && StartBank(p)) return true;
			if (!StartSweep(Ph.Sweep)) { End("捡不了"); return true; }
			return true;
		}

		// 外面叫停(NavRunner.Cancel 调)
		public static void Abort(string why)
		{
			if (!Active) return;
			DiagLog.Write($"{Log} 不捡了:{why}");
			_ph = Ph.Idle;
			LootSweep.Stop(why);
			if (PetBank.IsRunning) PetBank.Close(Main.LocalPlayer);
			if (_bag && VoidBag.IsRunning) VoidBag.Close(Main.LocalPlayer);
		}

		public static void Tick()
		{
			if (!Active) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) { _ph = Ph.Idle; NavRunner.DropSuspended("failed", "died"); DiagLog.Write($"{Log} 人死了,不捡了"); return; }
			switch (_ph)
			{
				case Ph.Sweep:
				case Ph.SweepAgain:
				{
					if (LootSweep.IsRunning) return;
					// 导航被外面叫停,或者被肥鱼发的新赶路顶掉:挂起的这一趟作废。
					// 被模块自己的导航顶掉(潜水捡完回原地、挂旗……)不算,等它跑完再接着赶路(11-09 测试:潜水回原地顶掉了 LootSweep)
					if (LootSweep.Outcome == "stopped" && LootSweep.Reason.StartsWith("导航被"))
					{
						// 外面叫停走 NavRunner.CancelFromOutside,已经当场作废了;到这里的"叫停"是模块自己收的导航
						if (NavRunner.CurrentIsTravel)
						{
							_ph = Ph.Idle;
							NavRunner.DropSuspended("cancelled", LootSweep.Reason);
							DiagLog.Write($"{Log} 捡的时候{LootSweep.Reason},原来那一趟不接了");
							return;
						}
						End($"捡的时候{LootSweep.Reason}(模块自己的),等它跑完");
						return;
					}
					Nearby(p, out int full);
					if (_ph == Ph.Sweep && full > 0 && StartBank(p)) return;
					End(full > 0 ? $"背包和宠物都放不下 {full} 件" : "捡完了");
					return;
				}
				case Ph.WaitBank:
					// 宠物正被别的活占着(身上钱多了自动存钱 AutoCoinBank):等它用完
					if (PetBank.IsRunning && ++_waitTicks < BankWaitTicks) return;
					if (!StartBank(p)) End("宠物一直被占着");
					return;
				case Ph.Resume:
				{
					// 还在跑的是模块自己的导航(LootSweep 最后那件、潜水回原地……):等它停,最多 ResumeWaitTicks。
					// 在跑的是赶路(肥鱼发的新导航):ResumeSuspended 会把挂起的这一趟作废
					if (NavRunner.IsActive && !NavRunner.CurrentIsTravel && ++_waitTicks < ResumeWaitTicks) return;
					_ph = Ph.Idle;
					NavRunner.ResumeSuspended(_endWhy);
					return;
				}
				case Ph.Bank:
				{
					if (_bag)
					{
						if (VoidBag.IsRunning) return;
						DiagLog.Write($"{Log} 存进虚空袋 {VoidBag.LastMoved} 格({VoidBag.Outcome} {VoidBag.Reason}),再捡一轮");
						if (VoidBag.LastMoved <= 0 || !StartSweep(Ph.SweepAgain)) End($"虚空袋存不下:{VoidBag.Reason}");
						return;
					}
					if (PetBank.IsRunning) return;
					DiagLog.Write($"{Log} 存进宠物 {PetBank.LastMoved} 格({PetBank.Outcome} {PetBank.Reason}),再捡一轮");
					if (PetBank.LastMoved <= 0 || !StartSweep(Ph.SweepAgain)) End($"宠物存不下:{PetBank.Reason}");
					return;
				}
			}
		}

		static bool StartSweep(Ph ph)
		{
			if (!LootSweep.Start((int)(_center.X / 16f), (int)(_center.Y / 16f), Radius, Seconds, out string why))
			{
				DiagLog.Write($"{Log} 捡不了:{why}");
				return false;
			}
			_ph = ph;
			return true;
		}

		// 这一轮存的是虚空袋(没宠物/宠物满了才用它)
		static bool _bag;

		static bool StartBag(Player p, string petWhy)
		{
			_bag = false;
			if (!VoidBag.Has(p) || VoidBag.IsRunning) { DiagLog.Write($"{Log} {petWhy},也没有能用的虚空袋"); return false; }
			if (!VoidBag.Start("deposit", "", 0, "", out string why)) { DiagLog.Write($"{Log} {petWhy},存虚空袋也没成:{why}"); return false; }
			DiagLog.Write($"{Log} {petWhy},打开虚空袋把背包里该存的存进去");
			_bag = true; _ph = Ph.Bank;
			return true;
		}

		static bool StartBank(Player p)
		{
			_bag = false;
			if (!PetBank.HasPet(p)) return StartBag(p, "背包满了,身边没有能存东西的宠物");
			if (PetBank.IsRunning && _ph != Ph.WaitBank) { _ph = Ph.WaitBank; _waitTicks = 0; DiagLog.Write($"{Log} 背包放不下,宠物正被占着,等它用完"); return true; }
			if (!PetBank.Start("deposit", "", 0, "", out string why)) return StartBag(p, $"存宠物没成:{why}");
			DiagLog.Write($"{Log} 背包放不下,打开宠物把背包里该存的存进去");
			_ph = Ph.Bank;
			return true;
		}

		static void End(string why)
		{
			DiagLog.Write($"{Log} {_what} 的掉落:{why}(捡到 {LootSweep.LastPicked} 件),接着赶路");
			_endWhy = why;
			_lastSub = NavRunner.IsActive ? NavRunner.CurrentId : 0;
			_waitTicks = 0;
			_ph = Ph.Resume;
		}

		// 中心 Radius 格内怪物掉的、还在地上的:loot = 现在就能捡的,full = 只因为背包放不下捡不了的
		static int Nearby(Player p, out int full)
		{
			full = 0;
			int loot = 0;
			float r = Radius * 16f;
			foreach (var item in LootTag.Loot)
			{
				if (!LootPickup.OnGround(item) || Vector2.Distance(_center, item.Center) > r) continue;
				if (LootPickup.Wanted(p, item, out string why)) loot++;
				else if (why == "背包放不下") full++;
			}
			return loot;
		}
	}
}
