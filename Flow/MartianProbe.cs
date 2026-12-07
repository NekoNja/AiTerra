using System;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【去引火星探测器,开火星暴乱】11-11 主播:"让自动战斗不要把火星飞碟打死,会主动去找火星飞碟触发事件"。
	// 原版刷探测器(NPC.SpawnNPC,读 IL 核对过):399 号只在"太空"出 —— 刷怪格所在行 < worldSurface×0.35,
	// 横向离世界中线超过半宽的 0.33(两边各三分之一),那格没墙或是透光墙;要困难模式、打过石巨人、附近没 boss/入侵(AnyDanger);
	// 没打过火星人时每次判定 1/8,打过后 1/30,场上同时只一只。它发现人就往世界边缘飞,飞出去就开火星暴乱。
	// 自动战斗、特殊怪优先、狩猎都放它走(Combat.KeepAlive)。
	//   /martian_probe:探测器在不在、在哪,事件开没开,离人最近的引怪点(世界外侧、太空高度),人现在站的地方能不能刷
	public static class MartianProbe
	{
		const float OuterShare = 0.33f;   // 离中线超过半宽的这个比例才算外侧
		const float LureShare = 0.38f;    // 引怪点放在 0.33 线再往外 5% 世界宽
		const int LureAbove = 20, ZoneSlack = 30, EdgeMargin = 60, TopMargin = 40;

		public static int SpaceRow => (int)(Main.worldSurface * 0.35);

		public static bool OuterX(int x)
		{
			float half = Main.maxTilesX / 2f;
			return Math.Abs(x - Main.maxTilesX / 2) / half > OuterShare;
		}

		// 人这一侧最近的引怪点:已经在引怪线外就用自己这一列,否则挪到线上;高度在太空线往上 LureAbove 行
		public static Point LurePoint(Player p)
		{
			int col = (int)(p.Center.X / 16f);
			int mid = Main.maxTilesX / 2;
			int reach = (int)(mid * LureShare);
			int x;
			if (OuterX(col) && Math.Abs(col - mid) > reach) x = col;
			else x = col < mid ? mid - reach : mid + reach;
			x = Math.Clamp(x, EdgeMargin, Main.maxTilesX - EdgeMargin);
			return new Point(x, Math.Max(TopMargin, SpaceRow - LureAbove));
		}

		// 一句话:为什么现在刷不出来 / 能刷
		static string Verdict(int col, int row)
		{
			if (!Main.hardMode) return "不是困难模式";
			if (!NPC.downedGolemBoss) return "还没打石巨人";
			if (Main.invasionType == InvasionID.MartianMadness) return "火星暴乱已经开了";
			if (!OuterX(col)) return "人在世界中间三分之一,往两边走";
			if (row >= SpaceRow + ZoneSlack) return $"不够高,要到 {SpaceRow} 行上下(太空)";
			return "在能刷的地方,等它刷出来";
		}

		static string Tf(bool b) => b ? "true" : "false";

		public static string StatusJson(Player p)
		{
			int col = (int)(p.Center.X / 16f), row = (int)(p.Center.Y / 16f);
			Point lure = LurePoint(p);
			var o = new StringBuilder(256);
			o.Append("{\"martian_event\":").Append(Tf(Main.invasionType == InvasionID.MartianMadness));
			o.Append(",\"downed_martians\":").Append(Tf(NPC.downedMartians));
			o.Append(",\"space_row\":").Append(SpaceRow);
			o.Append(",\"lure\":[").Append(lure.X).Append(',').Append(lure.Y).Append(']');
			o.Append(",\"in_zone\":").Append(Tf(OuterX(col) && row < SpaceRow + ZoneSlack));
			o.Append(",\"why\":\"").Append(Verdict(col, row)).Append('"');
			int idx = NPC.FindFirstNPC(NPCID.MartianProbe);
			if (idx >= 0) AppendProbe(o, Main.npc[idx], p);
			return o.Append('}').ToString();
		}

		static void AppendProbe(StringBuilder o, NPC probe, Player p)
		{
			Vector2 at = probe.Center;
			float gap = (at - p.Center).Length();
			o.Append(",\"probe\":{\"tile\":[").Append((int)(at.X / 16f)).Append(',').Append((int)(at.Y / 16f)).Append("],\"dist_tiles\":")
			 .Append((int)(gap / 16f));
			o.Append(",\"ai0\":").Append(probe.ai[0].ToString("0"));
			o.Append(",\"life\":").Append(probe.life).Append('}');
		}
	}
}
