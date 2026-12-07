using Terraria;

namespace AiTerra
{
	// 人工模式总闸(P 键):开着时自动瞄准开火、Jev 走位都让给人手;再按一次交回 AI
	public static class Manual
	{
		public static bool On;

		public static void Toggle()
		{
			bool human = On = !On;
			string banner = human ? "人工" : "自动";
			Main.NewText($"[AiTerra] {banner}", 255, 220, 120);
			DiagLog.Write("[manual] " + (human ? "转人工" : "恢复自动"));
		}
	}
}
