using Terraria;

namespace AiTerra
{
	// 掉进渔场水池时自己跳上来。没脚蹼游不起来,寻路又不算水里的跳(手册"水里不能跳"),
	// 水下有整行的平台,站在哪都能往上跳,一层层穿过去。
	// 排在所有控制之前,和被沙子埋住一样,上来了才把手交回去。tb_dive 下水是故意的,不管
	public static class PoolClimb
	{
		static bool _running;

		public static bool IsRunning => _running;

		// 氧气保护反射调 RecedingNav.RescueToAir 时也问这里
		public static bool Claim(Player p)
		{
			if (!_running && Pool(p)) Begin(p);
			return _running;
		}

		// 这一 tick 手归这里就返回 true
		public static bool Tick(Player p)
		{
			if (Manual.On || p.dead || !Pool(p)) { _running = false; return false; }
			if (!_running)
			{
				if (!p.wet || p.lavaWet || Harvest.IsRunning) return false;
				Begin(p);
			}

			p.controlLeft = p.controlRight = p.controlUp = p.controlDown = p.controlUseItem = false;
			// 上升时按住跳到顶,落下来松开,站稳了再按
			p.controlJump = p.velocity.Y < 0f || (p.velocity.Y == 0f && p.releaseJump);
			return true;
		}

		static void Begin(Player p)
		{
			_running = true;
			SiteWork.Disturb();
			DiagLog.Write($"[pool] 掉进水池,往上跳 脚({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})");
		}

		static bool Pool(Player p) => FishFarm.InPool((int)(p.Center.X / 16f), ActExecutor.OriginCy(p));
	}
}
