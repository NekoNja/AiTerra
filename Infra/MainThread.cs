using System;
using Terraria;

namespace AiTerra
{
	// 派到主线程跑。tML 的 Main.QueueMainThreadAction / RunOnMainThread 不接异常,里面一抛整个游戏就崩
	// (Port145 0.2.2 在 Linux/macOS 上就是这么崩的),所以统一从这里走,出错只记日志
	public static class MainThread
	{
		// 游戏线程是哪一个。Mod.Load 在 tML 的加载线程上,所以每帧在玩家更新里记一次,进世界后才准
		static int _gameThread = -1;
		public static void Remember() => _gameThread = Environment.CurrentManagedThreadId;
		// 当前代码是不是在游戏线程上跑(HTTP 线程、后台 Task 都是 false)。
		// 要等几帧才有结果的接口靠它拒绝在游戏线程里同步等(会把游戏卡死)
		public static bool IsCurrent => Environment.CurrentManagedThreadId == _gameThread;

		public static void Queue(Action a) => Main.QueueMainThreadAction(() =>
		{
			try { a(); }
			catch (Exception e) { DiagLog.Write("[main-thread] 主线程任务出错: " + e); Terraria.ModLoader.ModContent.GetInstance<AiTerra>()?.Logger.Error("[main-thread] " + e); }
		});
	}
}
