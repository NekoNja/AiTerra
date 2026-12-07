using Terraria;

namespace AiTerra
{
	// 每次落地记一下掉了几格,和 vanilla 算摔伤用的是同一个量:落地那一帧的行号 - 上一帧的 fallStart。
	// vanilla 在上升/站着/抓绳/在水里时把 fallStart 一直刷成当前行,所以它就是这一跳的最高点。
	// Python 的 move_to 开工时 /fall_reset,收工时读 max_fall 当结果里的 max_drop:
	// 轮询 /origin 太慢,抓不住一次自由落体
	public static class FallWatch
	{
		static int _prevFallStart = -1;
		static bool _airborne;
		public static int MaxFall { get; private set; }
		public static int LastFall { get; private set; }

		public static void Reset() { MaxFall = 0; LastFall = 0; }

		public static void Tick(Player p)
		{
			if (p == null || !p.active) return;
			bool air = p.velocity.Y != 0f;
			if (_airborne && !air && _prevFallStart >= 0)
			{
				int rows = (int)(p.position.Y / 16f) - _prevFallStart;
				if (rows > 0)
				{
					LastFall = rows;
					if (rows > MaxFall) MaxFall = rows;
					if (rows > 20 && !p.noFallDmg) DiagLog.Write($"[fall] 掉了 {rows} 格 落在 ({(int)(p.Center.X / 16f)},{(int)(p.position.Y / 16f)})");
				}
			}
			_airborne = air;
			_prevFallStart = p.fallStart;
		}
	}
}
