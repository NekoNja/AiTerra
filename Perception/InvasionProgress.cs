using Terraria;
using Terraria.GameContent.Events;
using Terraria.ID;

namespace AiTerra
{
	// 【入侵/事件进度】(11-28 G5,第 14 条:鱼以为火星暴乱"无限刷飞碟"死循环了)。
	// 原版火星暴乱、哥布林、海盗、霜月军团没有波次,靠进度条打满结束(Main.invasionSizeStart - invasionSize / invasionSizeStart,
	// 开局大小按在线人数加,三人档要打的更多);南瓜月/霜月/撒旦军队有波次,进度条是"这一波打了多少分/要多少分"。
	// 联机客户端没有 invasionSize(服务器变量),但服务器每杀一只就发 78 号包(Main.ReportInvasionProgress)把
	// Main.invasionProgress / invasionProgressMax / invasionProgressWave 同步过来(原版屏幕右下那个进度条就是读这几个),客户端读这份。
	// 核对过 tML-1.4.4.9 和 1.4.5.8 反编译:Main.SyncAnInvasion / MessageBuffer case 78
	public static class InvasionProgress
	{
		// 现在有没有带进度条的事件;没有返回 false
		public static bool Get(out string kind, out string name, out int progress, out int max, out int wave)
		{
			kind = ""; name = ""; progress = 0; max = 0; wave = 0;
			bool wavey = Main.snowMoon || Main.pumpkinMoon || DD2Event.Ongoing;
			if (!wavey && Main.invasionType <= 0) return false;
			if (Main.snowMoon) { kind = "frost_moon"; name = "霜月"; }
			else if (Main.pumpkinMoon) { kind = "pumpkin_moon"; name = "南瓜月"; }
			else if (DD2Event.Ongoing) { kind = "old_ones_army"; name = "撒旦军队"; }
			else
			{
				kind = Main.invasionType switch { InvasionID.GoblinArmy => "goblin_army", InvasionID.SnowLegion => "frost_legion", InvasionID.PirateInvasion => "pirates", InvasionID.MartianMadness => "martians", _ => "invasion" };
				name = Main.invasionType switch { InvasionID.GoblinArmy => "哥布林军队", InvasionID.SnowLegion => "霜月军团", InvasionID.PirateInvasion => "海盗入侵", InvasionID.MartianMadness => "火星暴乱", _ => "入侵" };
			}
			if (!wavey && Main.netMode != NetmodeID.MultiplayerClient && Main.invasionSizeStart > 0)
			{
				// 单机/服务器:直接读大小
				progress = System.Math.Max(0, Main.invasionSizeStart - Main.invasionSize);
				max = Main.invasionSizeStart;
			}
			else
			{
				progress = System.Math.Max(0, Main.invasionProgress);
				max = Main.invasionProgressMax;
				wave = wavey ? Main.invasionProgressWave : 0;
			}
			return true;
		}

		// /state 里的 event_progress:{"kind","name","progress","max","pct","wave","note"};没有事件给 null
		public static string Json()
		{
			if (!Get(out string kind, out string name, out int progress, out int max, out int wave)) return "null";
			int pct = max > 0 ? System.Math.Clamp(progress * 100 / max, 0, 100) : -1;
			string far = FarHint(kind, Main.LocalPlayer);
			return "{\"kind\":\"" + kind + "\",\"name\":\"" + name + "\",\"progress\":" + progress + ",\"max\":" + max + ",\"pct\":" + pct + ",\"wave\":" + wave
				+ ",\"note\":\"" + HttpServerSystem.JsonEscPublic(Note(kind, progress, max, wave)) + "\""
				+ (far.Length > 0 ? ",\"too_far\":true,\"where\":\"" + HttpServerSystem.JsonEscPublic(far) + "\"" : "") + "}";
		}

		// 一句话:给 /situation 和 note 用
		public static string Text()
		{
			if (!Get(out string kind, out string name, out int progress, out int max, out int wave)) return "";
			string far = FarHint(kind, Main.LocalPlayer);
			return name + Note(kind, progress, max, wave) + (far.Length > 0 ? ";" + far : "");
		}

		// 【人离入侵中心太远】(12-02 K21:哥布林在离世界出生点 220 格的平台召,进度卡 27% 不动)。
		// 原版入侵中心 invasionX 往世界出生点走、到了停在那,只给离它横向 3000 像素(187 格)内、地表附近的人刷怪(NPC.SpawnNPC)。
		// 单机读 Main.invasionX;联机客户端没同步这个值,按它最后停的地方(世界出生点)算。没波次的入侵才管(南瓜月/霜月/撒旦另算)
		public static string FarHint(string kind, Player p)
		{
			if (p == null || !p.active || kind is "" or "frost_moon" or "pumpkin_moon" or "old_ones_army" || Main.invasionType <= 0) return "";
			// 按入侵最后停的地方(世界出生点)判:还在路上时人站在出生点附近是对的,等它走过来(实测走一张中图要几十秒)
			bool local = Main.netMode != NetmodeID.MultiplayerClient;
			int col = (int)(p.Center.X / 16f);
			int d = System.Math.Abs(col - Main.spawnTileX);
			if (d <= SummonSite.InvasionCells) return "";
			bool moving = local && (int)Main.invasionX != Main.spawnTileX;
			return $"人在 {col} 列,离世界出生点 ({Main.spawnTileX},{Main.spawnTileY}) 横向 {d} 格;入侵中心{(moving ? $"现在在 {(int)Main.invasionX} 列,正往出生点走," : local ? "已经停在出生点," : "最后停在出生点(联机客户端看不到它现在走到哪),")}"
				+ $"原版只给离入侵中心 {SummonSite.InvasionCells} 格内(地表附近)的人刷入侵怪,在这儿等不到;去世界出生点附近打";
		}

		static string Note(string kind, int progress, int max, int wave)
		{
			if (max <= 0) return "(进度还没同步过来,打掉一只就有)";
			int pct = System.Math.Clamp(progress * 100 / max, 0, 100);
			if (kind is "frost_moon" or "pumpkin_moon" or "old_ones_army")
				return $"第 {wave} 波,这一波 {progress}/{max} 分({pct}%)";
			return $"进度 {progress}/{max}({pct}%,还差 {System.Math.Max(0, max - progress)};没有波次,进度条打满就结束,人多要打的多)";
		}
	}
}
