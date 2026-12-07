using Terraria;

namespace AiTerra
{
	// 【空中抓绳】(1.7,11-05 直播:寻路回岩浆池路上掉进直通车竖井,一路掉到 1005 行;被怪打下去时也一样)。
	// 自由落体(下落速度 > 5、已经掉了 8 格以上)时身边有绳,就按住"上"并往绳那一列挪。
	// 原版 Player.FindPulley 只看【身体中线那一列、头顶上 8px 那一格】是不是绳,而且要那一帧按着上/下、没按跳。
	// 11-06 S8:被吞世怪撞进 3332 直通车,人在 3331 列、绳在 3332 列,旧版只按 1 帧上、冷却 20 帧(≈13 格)
	// 也不往绳那边挪,一路试了 70 多次没抓住,掉进地狱。现在每帧都按,并把中线对到绳那一列。
	// 不插手:已经挂在绳上、钩爪、坐骑、反重力、直通车在挖(RopeDown)、在搭绳梯(RopeLadder)、寻路正顺着绳滑(NavRunner.Riding)。
	// 抓住以后寻路发现人不在路上,会从绳上重新规划
	public static class RopeCatch
	{
		const float FastFall = 5f;
		const int MinDrop = 8;
		const int Reach = 2;        // 中线左右各看几列
		static int _logCool;
		static int _lastRope = -1;

		public static void Tick(Player p)
		{
			if (_logCool > 0) _logCool--;
			if (p == null || !p.active || p.dead || p.mount.Active || p.grapCount > 0 || p.pulley || p.gravDir < 0) { _lastRope = -1; return; }
			if (p.velocity.Y < FastFall) { _lastRope = -1; return; }
			int drop = (int)(p.position.Y / 16f) - p.fallStart;
			if (drop < MinDrop) return;
			if (RopeDown.IsRunning || SkyElevator.IsRunning || RopeLadder.IsRunning || Nav.Game.NavRunner.Riding) return;
			// 寻路自己规划的下落/跳/飞(有翅膀后不限高度,会经过绳旁):落点核过,不去抓绳
			if (Nav.Game.NavRunner.PlannedAirborne) { _lastRope = -1; return; }
			float center = p.position.X + p.width / 2f;
			int cx = (int)(center / 16f);
			int top = (int)((p.position.Y - 8f) / 16f), bottom = (int)((p.position.Y + p.height - 1) / 16f) + 1;
			int rope = FindRopeColumn(cx, top, bottom);
			if (rope < 0) { _lastRope = -1; return; }
			// 【场地中线绳,最底层下面不抓】(11-18 联机第四天"钻狗洞"):战斗平台2 封底那一格是绳,人从 474 层中线掉下去,
			// 这里在封底下面把人挂到绳上,接着躲闪按"下"就一路滑到 519 行。最底层(铺好的)下面那段中线绳不去抓
			if (Arena.MidRopeBelowFloor(rope, bottom))
			{
				if (rope != _lastRope || _logCool == 0)
				{
					DiagLog.Write($"[ropecatch] 身边 {rope} 列是场地中线绳、已在最底层下面(脚下行 {bottom}),不抓");
					_logCool = 30;
				}
				_lastRope = rope;
				return;
			}
			p.controlUp = true;
			p.controlDown = false;
			p.controlJump = false;
			// 中线挪进绳那一列(留 3px 边),到了就松开左右,让原版按"上"挂上去
			float lo = rope * 16 + 3, hi = rope * 16 + 13;
			p.controlLeft = center > hi;
			p.controlRight = center < lo;
			if (rope != _lastRope || _logCool == 0)
			{
				DiagLog.Write($"[ropecatch] 掉了 {drop} 格,身边有绳 {rope} 列(中线 {cx} 列,头顶行 {top}),按上{(p.controlLeft ? "+左" : p.controlRight ? "+右" : "")}抓");
				_logCool = 30;
			}
			_lastRope = rope;
		}

		// 中线左右 Reach 列内、头顶到脚下一格之间有绳的那一列,离中线最近的优先
		static int FindRopeColumn(int cx, int top, int bottom)
		{
			for (int d = 0; d <= Reach; d++)
				foreach (int x in d == 0 ? new[] { cx } : new[] { cx - d, cx + d })
					for (int y = top; y <= bottom; y++)
					{
						if (!Predicates.InBounds(x, y)) continue;
						var tile = Main.tile[x, y];
						if (tile.HasTile && Main.tileRope[tile.TileType]) return x;
					}
			return -1;
		}
	}
}
