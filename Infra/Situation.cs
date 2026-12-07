using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Microsoft.Xna.Framework;
using AiTerra.Terrain;

namespace AiTerra
{
	// 【局势简报】(11-24 主播:"我希望 agent 能自己判断下一步干什么,而不是随机抽取一个然后就开始干";
	// "当 agent 发现自己有这么多选择时候,ai 想去干什么是由 ai 自己决定的,我们只是告诉她可以这么做")。
	// POST /situation {} 回一段中文简报(text,控制在一千多字)+ 结构化字段。idle 事件里带同一段 text。
	// 内容:进度(打过哪些 boss、原版顺序里还没打的)、自己(血魔钱背包在哪)、队友(在哪、在干什么、打算)、环境(昼夜、事件)、
	// 上一件事、【现在能做的事】和【差一步的事】、下几个 boss 的召唤条件和平台。
	// 规矩(主播定):能做的事只写事实 —— 做什么、怎么发、前置够不够、大概多久、危险、做完得到什么;
	// 不排序、不打分、不写"建议/值得/最该";按固定类别摆(属性→增益→装备→探索→地狱线→建设→钓鱼日常→队友),顺序不代表先后。
	// 前置全按当前世界实时算(镐力、钥匙、绳子、药水、NPC 在不在、打过哪个 boss……),前置不够的放「差一步」并写缺什么
	// 游戏钟(11-24,/sleep、到点叫醒、简报里"要等多久"共用)。原版:白天 4:30 开始(Main.time 0~54000),夜里 19:30 开始(0~32400);
	// 1 帧 = 游戏里 1 秒,正常速度现实 1 秒 = 游戏 1 分钟;睡觉加速时 Main.dayRate 倍
	public static class GameClock
	{
		public const int Day = 86400, Dusk = 19 * 3600 + 1800, Dawn = 4 * 3600 + 1800;
		public static int Now() { int t = (int)Main.time + (Main.dayTime ? Dawn : Dusk); return t % Day; }
		// "dusk"/"天黑"/"dawn"/"天亮"/"noon"/"midnight"/"19:30" → 一天里的第几秒;认不出返回 -1
		public static int Parse(string s)
		{
			s = (s ?? "").Trim().ToLowerInvariant();
			switch (s)
			{
				case "dusk": case "night": case "天黑": case "晚上": return Dusk;
				case "dawn": case "day": case "天亮": case "早上": return Dawn;
				case "noon": case "中午": return 12 * 3600;
				case "midnight": case "半夜": case "午夜": return 0;
			}
			var parts = s.Replace("：", ":").Split(':');
			if (parts.Length == 2 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m) && h is >= 0 and < 24 && m is >= 0 and < 60) return h * 3600 + m * 60;
			return -1;
		}
		public static int TicksUntil(int target) => ((target - Now()) % Day + Day) % Day;
		public static string Fmt(int t) { t = ((t % Day) + Day) % Day; return $"{t / 3600}:{t / 60 % 60:00}"; }
		// 现在每现实秒走多少游戏秒(正常 60,睡觉加速时更多)
		public static double RatePerSec => 60.0 * Math.Max(0.0, Main.dayRate);
		public static int RealSecUntil(int target, double rate = 1) => (int)Math.Ceiling(TicksUntil(target) / (60.0 * Math.Max(1e-6, rate)));
	}

	public static class Situation
	{
		public static bool Handles(string path) => path is "/situation" or "/plan_facts";

		public static (int, string) Dispatch(string path, string payload)
		{
			// 测试用 {"pretend":"fresh"}:同一帧里把 boss 打过的标记临时清掉算一份,算完马上还原(看"刚开档"时进度相关的判断;人物身上的照实算)
			bool fresh = (payload ?? "").Replace(" ", "").Contains("\"pretend\":\"fresh\"");
			bool hm = (payload ?? "").Replace(" ", "").Contains("\"pretend\":\"hardmode\"");
			// 测试用 {"pretend":"hardmode"}:同一帧里临时当成已进肉后,算完还原(看翅膀/刷魂/宝箱怪这几条)
			bool ok = HttpServerSystem.OnMain(() => fresh ? PretendFresh(Json) : hm ? PretendHardmode(Json) : Json(), out string body, timeoutMs: 4000);
			return ok ? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}

		static string PretendHardmode(Func<string> f)
		{
			bool hm = Main.hardMode;
			try { Main.hardMode = true; return f(); } finally { Main.hardMode = hm; }
		}

		static string PretendFresh(Func<string> f)
		{
			var saved = (NPC.downedSlimeKing, NPC.downedBoss1, NPC.downedBoss2, NPC.downedBoss3, NPC.downedQueenBee, NPC.downedDeerclops, Main.hardMode,
				NPC.downedQueenSlime, NPC.downedMechBoss1, NPC.downedMechBoss2, NPC.downedMechBoss3, NPC.downedMechBossAny, NPC.downedPlantBoss,
				NPC.downedGolemBoss, NPC.downedFishron, NPC.downedEmpressOfLight, NPC.downedAncientCultist, NPC.downedMoonlord);
			try
			{
				NPC.downedSlimeKing = NPC.downedBoss1 = NPC.downedBoss2 = NPC.downedBoss3 = NPC.downedQueenBee = NPC.downedDeerclops = Main.hardMode = false;
				NPC.downedQueenSlime = NPC.downedMechBoss1 = NPC.downedMechBoss2 = NPC.downedMechBoss3 = NPC.downedMechBossAny = NPC.downedPlantBoss = false;
				NPC.downedGolemBoss = NPC.downedFishron = NPC.downedEmpressOfLight = NPC.downedAncientCultist = NPC.downedMoonlord = false;
				return f();
			}
			finally
			{
				(NPC.downedSlimeKing, NPC.downedBoss1, NPC.downedBoss2, NPC.downedBoss3, NPC.downedQueenBee, NPC.downedDeerclops, Main.hardMode,
				 NPC.downedQueenSlime, NPC.downedMechBoss1, NPC.downedMechBoss2, NPC.downedMechBoss3, NPC.downedMechBossAny, NPC.downedPlantBoss,
				 NPC.downedGolemBoss, NPC.downedFishron, NPC.downedEmpressOfLight, NPC.downedAncientCultist, NPC.downedMoonlord) = saved;
			}
		}

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
		static string N(int id) => Lang.GetItemNameValue(id);
		static string Names(params int[] ids) => string.Join("/", ids.Select(N));

		// ── 原版开荒顺序(常见顺序,事实;不是要求)──
		static readonly (string Name, Func<bool> Down)[] Bosses =
		{
			("史莱姆王", () => NPC.downedSlimeKing), ("克苏鲁之眼", () => NPC.downedBoss1),
			("世界吞噬怪/克苏鲁之脑", () => NPC.downedBoss2), ("蜂王", () => NPC.downedQueenBee),
			("骷髅王", () => NPC.downedBoss3), ("鹿角怪", () => NPC.downedDeerclops), ("血肉墙", () => Main.hardMode),
			("史莱姆皇后", () => NPC.downedQueenSlime), ("双子魔眼", () => NPC.downedMechBoss2), ("毁灭者", () => NPC.downedMechBoss1),
			("机械骷髅王", () => NPC.downedMechBoss3), ("世纪之花", () => NPC.downedPlantBoss), ("石巨人", () => NPC.downedGolemBoss),
			("猪龙鱼公爵", () => NPC.downedFishron), ("光之女皇", () => NPC.downedEmpressOfLight),
			("拜月教邪教徒", () => NPC.downedAncientCultist), ("月亮领主", () => NPC.downedMoonlord),
		};

		// 召唤物 / 别的触发方式(事实)
		static (int Item, string Other) Summon(string boss) => boss switch
		{
			"史莱姆王" => (ItemID.SlimeCrown, "史莱姆雨里杀够史莱姆也会来"),
			"克苏鲁之眼" => (ItemID.SuspiciousLookingEye, "夜里随机会来"),
			"世界吞噬怪/克苏鲁之脑" => (WorldGen.crimson ? ItemID.BloodySpine : ItemID.WormFood, "打碎 3 个暗影珠/猩红之心也会来"),
			"蜂王" => (ItemID.Abeemination, "打掉丛林蜂巢里的幼虫也会来"),
			"骷髅王" => (ItemID.ClothierVoodooDoll, "夜里跟地牢门口的老人说话"),
			"鹿角怪" => (ItemID.DeerThing, "(要在雪原用)"),
			"血肉墙" => (ItemID.GuideVoodooDoll, "(在地狱丢进岩浆,向导要活着)"),
			"史莱姆皇后" => (ItemID.QueenSlimeCrystal, "神圣之地里召"),
			"双子魔眼" => (ItemID.MechanicalEye, "夜里召"),
			"毁灭者" => (ItemID.MechanicalWorm, "夜里召"),
			"机械骷髅王" => (ItemID.MechanicalSkull, "夜里召"),
			"世纪之花" => (0, "三王都打完后打掉地下丛林的世纪之花球茎"),
			"石巨人" => (ItemID.LihzahrdPowerCell, "神庙祭坛用(进神庙要神庙钥匙)"),
			"猪龙鱼公爵" => (ItemID.TruffleWorm, "在海洋用松露虫当饵钓"),
			"光之女皇" => (0, "夜里在神圣之地打七彩草蛉"),
			"拜月教邪教徒" => (0, "打完石巨人后在地牢门口打邪教徒"),
			"月亮领主" => (ItemID.CelestialSigil, "四柱打完会来"),
			_ => (0, ""),
		};

		// ── 统计身上的东西(背包 + 存钱罐/保险箱/护卫熔炉/虚空袋)──
		static int Count(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] != null && p.inventory[i].type == type) n += p.inventory[i].stack;
			foreach (var ch in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
				if (ch?.item != null) foreach (var it in ch.item) if (it != null && it.type == type) n += it.stack;
			return n;
		}

		static bool Owns(Player p, int type) => Count(p, type) > 0 || p.armor.Any(it => it != null && it.type == type);

		static long Money(Player p)
		{
			long sum = 0;
			try
			{
				sum += Utils.CoinsCount(out _, p.inventory);
				foreach (var ch in new[] { p.bank, p.bank2, p.bank3, p.bank4 }) if (ch?.item != null) sum += Utils.CoinsCount(out _, ch.item);
			}
			catch { }
			return sum;
		}

		static int BestPick(Player p)
		{
			int best = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] != null && !p.inventory[i].IsAir) best = Math.Max(best, p.inventory[i].pick);
			return best;
		}

		static string Layer(Player p) => p.ZoneUnderworldHeight ? "地狱" : p.ZoneRockLayerHeight ? "洞穴层" : p.ZoneDirtLayerHeight ? "地下层" : p.ZoneSkyHeight ? "太空" : "地表";

		static string Biome(Player p) =>
			p.ZoneDungeon ? "地牢" : p.ZoneLihzhardTemple ? "神庙" : p.ZoneJungle ? "丛林" : p.ZoneCorrupt ? "腐化" : p.ZoneCrimson ? "猩红"
			: p.ZoneHallow ? "神圣" : p.ZoneSnow ? "雪原" : p.ZoneUndergroundDesert ? "地下沙漠" : p.ZoneDesert ? "沙漠" : p.ZoneBeach ? "海洋"
			: p.ZoneGlowshroom ? "蘑菇地" : p.ZoneGraveyard ? "墓地" : "森林";

		static string ClassOf(Player p) { try { return GearAdvice.GuessClass(p); } catch { return ""; } }
		static string ClassCn(string c) => c switch { "magic" => "法师", "summoner" => "召唤", "ranged" => "射手", "melee" => "战士", _ => c };

		// 一条事:做什么 | 怎么发 | 前置 | 时长 | 危险 | 得到
		internal sealed class Act
		{
			public string Cat, What, Cmd, Pre, Time, Risk, Get;
			public bool Ready = true;   // false = 差一步(Pre 写缺什么)
			public int Min = -1;         // 大概几分钟(估的,给"要等的事"挑短活用)
			public string Line()
			{
				var sb = new StringBuilder("· ").Append(What);
				if (!string.IsNullOrEmpty(Get)) sb.Append(":得 ").Append(Get);
				if (!string.IsNullOrEmpty(Pre)) sb.Append(Ready ? ";前置 " : ";缺 ").Append(Pre);
				if (Min > 0) sb.Append(";约").Append(Min).Append("分钟").Append(string.IsNullOrEmpty(Time) || Time.Contains("分钟") || Time.Contains("几") || Time.Contains("秒") ? "" : "(" + Time + ")");
				else if (!string.IsNullOrEmpty(Time)) sb.Append(";约").Append(Time);
				if (!string.IsNullOrEmpty(Risk)) sb.Append(";险:").Append(Risk);
				if (!string.IsNullOrEmpty(Cmd)) sb.Append(" → ").Append(Cmd);
				return sb.ToString();
			}
		}

		public static string Json()
		{
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active) return "{\"ok\":false,\"error\":\"no_player\"}";
			string text = Text(p, out var acts);
			var sb = new StringBuilder(text.Length + 2048);
			sb.Append("{\"ok\":true,\"chars\":").Append(text.Length).Append(",\"text\":\"").Append(Esc(text)).Append('"');
			sb.Append(",\"can_do\":[").Append(string.Join(",", acts.Where(a => a.Ready).Select(ActJson))).Append(']');
			sb.Append(",\"one_step_away\":[").Append(string.Join(",", acts.Where(a => !a.Ready).Select(ActJson))).Append(']');
			sb.Append(",\"note\":\"").Append(Esc("能做的事按类别固定顺序摆,不分先后;做哪件、先做哪件由你自己判断。数字都是现在这一刻按世界实时算的")).Append("\"}");
			return sb.ToString();
		}

		static string ActJson(Act a) =>
			"{\"cat\":\"" + Esc(a.Cat) + "\",\"what\":\"" + Esc(a.What) + "\",\"cmd\":\"" + Esc(a.Cmd) + "\",\"pre\":\"" + Esc(a.Pre)
			+ "\",\"time\":\"" + Esc(a.Time) + "\",\"risk\":\"" + Esc(a.Risk) + "\",\"get\":\"" + Esc(a.Get) + "\"}";

		// idle 事件里的一行摘要(11-24 主播定 agent 主动查为主,idle 只带这么一行;完整的 /situation)
		public static string Summary(Player p)
		{
			var acts = Acts(p);
			var ready = acts.Where(a => a.Ready).ToList();
			var cats = ready.GroupBy(a => a.Cat).Select(g => g.Key + g.Count());
			var notYet = Bosses.Where(b => !b.Down()).Select(b => b.Name).FirstOrDefault();
			// 11-30 bug 4:自动拾取关着放最前面(idle 事件的摘要会截到 300 字,放后面会被截掉)
			string lootOff = LootPickup.OffText();
			return (lootOff.Length > 0 ? "【注意】" + lootOff + ";" : "") + $"现在能做 {ready.Count} 件({string.Join("/", cats)}),差一步 {acts.Count - ready.Count} 件"
				+ (notYet != null ? $";原版顺序里下一个没打的 boss:{notYet}" : "")
				+ $";{(Main.dayTime ? "白天" : "夜里")} {NightBoss.Clock()}" + (Main.bloodMoon ? " 血月" : "");
		}

		// /situation 的简报正文
		internal static string Text(Player p, out List<Act> acts)
		{
			acts = Acts(p);
			var sb = new StringBuilder(2048);
			string cls = ClassCn(ClassOf(p));
			var (hd, near) = Home(p);
			int free = 0; for (int i = 0; i < 50; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) free++;
			// 自己/环境
			sb.Append("【自己】").Append(p.name).Append(cls.Length > 0 ? " " + cls : "").Append(" 血").Append(p.statLife).Append('/').Append(p.statLifeMax2)
			  .Append(" 魔").Append(p.statMana).Append('/').Append(p.statManaMax2).Append(" 背包空").Append(free).Append(" 钱").Append(ReforgeJob.Money(Money(p)))
			  .Append(" 镐力").Append(BestPick(p)).Append(" 在").Append(Biome(p)).Append(Layer(p))
			  .Append('(').Append((int)(p.Center.X / 16)).Append(',').Append((int)(p.Bottom.Y / 16)).Append(')').Append(near ? " 家附近" : $" 离家{hd}格").Append('\n');
			sb.Append("【环境】").Append(Main.dayTime ? "白天" : "夜里").Append(' ').Append(NightBoss.Clock());
			int nl = NightBoss.NightLeftSec();
			// 12-02 鱼22:夜里(nl ≥ 0)下面【要等】一定有一条"等天亮/等血月结束(天亮)"(见 Waits),写了现在几点、还要等多久;
			// 这里不再重复写"离天亮 N 秒"(骷髅王那场和 boss_dawn_risk 一起三处都在报离天亮)
			if (nl >= 0) sb.Append("(离天亮见【要等】)");
			else sb.Append(" 离天黑").Append((int)((Main.dayLength - Main.time) / 60)).Append("秒");
			if (Main.bloodMoon) sb.Append(" 血月");
			if (Main.eclipse) sb.Append(" 日食");
			// 11-28 G5(第 14 条):入侵/事件带进度(火星暴乱没有波次,打满进度条才结束;鱼以为是无限刷飞碟)
			string inv = InvasionProgress.Text();
			if (inv.Length > 0) sb.Append(' ').Append(inv);
			else if (Main.invasionType > 0) sb.Append(" 入侵中");
			if (Main.slimeRain) sb.Append(" 史莱姆雨");
			sb.Append(Main.masterMode ? (Main.getGoodWorld ? " 传奇" : " 大师") : Main.expertMode ? " 专家" : "").Append(Main.zenithWorld ? " 天顶世界" : "").Append('\n');
			// 12-03 留意项:醉酒世界(天顶世界也算)每天天亮 WorldGen.crimson 取反(tML 1.4.4 Main.UpdateTime_StartDay,服务器改、消息 7 同步),
			// 克眼袋子掉魔矿/猩红矿、腐化/猩红种子,树妖血月卖的腐化/猩红那几样都按当天算
			if (Main.drunkWorld)
				sb.Append("【邪恶】醉酒世界:今天是").Append(WorldGen.crimson ? "猩红日" : "腐化日")
				  .Append("(每天天亮 4:30 腐化/猩红互换;boss 掉的魔矿/猩红矿、腐化/猩红种子,树妖血月卖的那几样都按当天算)\n");
			// 饥荒/天顶世界(11-29):饿和黑都会死人,单独报一行
			string hungerLine = Hunger.Line(p), darkLine = DarkGuard.Line(p);
			if (hungerLine.Length > 0) sb.Append("【生存】").Append(hungerLine).Append(";").Append(darkLine).Append('\n');
			// 11-30 传奇档 bug 4:自动拾取关了一整晚没人发现(观众问「小克为什么不捡小雪怪皮毛」才查到)
			string lootOff = LootPickup.OffText();
			if (lootOff.Length > 0) sb.Append("【注意】").Append(lootOff).Append('\n');
			// 颠倒世界的分层(11-29,见 Terrain/RemixLayers.cs):只讲事实
			if (Main.remixWorld)
				sb.Append("【颠倒世界】家在地狱空洞(").Append(global::AiTerra.Terrain.RemixLayers.BandTop).Append("行以下,出生点那层);顶上 ").Append((int)Main.worldSurface)
				  .Append(" 行以上另有一层地表(低重力,光之女皇飞到那以上就锁定狂暴);夜间 boss 白天不跑不狂暴;南瓜月/霜月/入侵任意深度刷;魂不限深度;森林晶塔只能放 ")
				  .Append((int)Main.rockLayer).Append('~').Append(Main.maxTilesY - 350).Append(" 行;头顶 38 行以上即死\n");
			// 进度
			var downed = Bosses.Where(b => b.Down()).Select(b => b.Name).ToList();
			var notYet = Bosses.Where(b => !b.Down()).Select(b => b.Name).ToList();
			if (downed.Count > 0)
				sb.Append("【进度】打过:").Append(string.Join("、", downed))
				  .Append(";原版常见顺序里没打的:").Append(string.Join("、", notYet.Take(4))).Append(notYet.Count > 4 ? "…" : "").Append('\n');
			else sb.Append(FreshProgress(p)).Append('\n');   // 11-30 bug 28:一个都没打过时别只写「无」
			// 队友
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var m = Main.player[i];
				if (i == Main.myPlayer || m == null || !m.active) continue;
				string doing = TeamStatus.MateDoing(i), intent = TeamStatus.MateIntent(i);
				sb.Append("【队友】").Append(m.name).Append(m.dead ? " 死了" : "").Append(' ').Append(Biome(m)).Append(Layer(m))
				  .Append(" 距").Append((int)(Microsoft.Xna.Framework.Vector2.Distance(m.Center, p.Center) / 16)).Append("格")
				  .Append(" 血").Append(m.statLife).Append('/').Append(m.statLifeMax2);
				// 11-28 G5(第 4 条):位置超过 20 秒没同步过来(正常 7 秒一次),距离/群系可能是旧的
				if (TeamStatus.PosStale(i)) sb.Append(" (位置").Append(TeamStatus.PosAgeSec(i) is int pa && pa >= 0 ? pa + "秒" : "一直").Append("没更新,可能是旧的)");
				if (doing.Length > 0) sb.Append(" 在干:").Append(doing.Length > 40 ? doing.Substring(0, 40) : doing);
				if (intent.Length > 0) sb.Append(" 打算:").Append(intent.Length > 40 ? intent.Substring(0, 40) : intent);
				sb.Append('\n');
			}
			// 上一件
			string last = IdleWatcher.LastTaskText();
			if (last.Length > 0) sb.Append("【上一件】").Append(last).Append('\n');
			// boss
			foreach (var b in notYet.Take(2)) sb.Append(BossLine(p, b)).Append('\n');
			if (notYet.Count > 0) sb.Append("(召 boss 的规矩:先在游戏聊天问队友,同意就召)\n");
			// 要等的事(11-24:等天黑召夜间 boss、等血月结束、等天亮……写现在几点、要等多久、睡觉能缩到多久、最近的床、这段时间做得完的短活)
			foreach (var w in Waits(p, notYet, acts)) sb.Append(w).Append('\n');
			// 能做的事
			sb.Append("【现在能做的事】(按类别摆,不分先后)\n");
			foreach (var a in acts.Where(a => a.Ready)) sb.Append(a.Line()).Append('\n');
			var away = acts.Where(a => !a.Ready).ToList();
			if (away.Count > 0)
			{
				sb.Append("【差一步的】\n");
				foreach (var a in away) sb.Append(a.Line()).Append('\n');
			}
			return sb.ToString().TrimEnd('\n');
		}

		// 11-30 传奇档 bug 28:一个 boss 都没打过时,进度行以前只写「打过:无」。现在写:原版常见先打哪几个、包里已有的召唤物、
		// 这次开游戏以来每种试过几场(BossOutcome.Tally,只记本次游戏进程)。只讲事实,打哪个由 agent 自己定
		static string FreshProgress(Player p)
		{
			var early = Bosses.Take(6).Select(b => b.Name).ToList();
			var sb = new StringBuilder("【进度】还没打过任何 boss。原版常见开荒先打:").Append(string.Join("、", early.Take(4))).Append('…');
			var have = new List<string>();
			string firstHave = null;
			foreach (var name in early)
			{
				var (item, _) = Summon(name);
				if (item <= 0) continue;
				int n = Count(p, item);
				if (n > 0) { have.Add($"{N(item)}x{n}(召{name})"); firstHave ??= name; }
			}
			sb.Append(";包里的召唤物:").Append(have.Count > 0 ? string.Join("、", have) : "没有(下面【boss】行写了怎么做/别的触发方式)");
			var tried = new List<string>();
			foreach (var name in early)
			{
				var (t, k) = BossOutcome.Tally(name);
				if (t > 0) tried.Add($"{name} {t} 场" + (k > 0 ? $"打死 {k} 场" : "都没打死"));
			}
			sb.Append(";这次开游戏以来试过:").Append(tried.Count > 0 ? string.Join("、", tried) : "没有记录");
			sb.Append(";最快能开打的:").Append(firstHave != null ? $"{firstHave}(召唤物在包里)" : "史莱姆王(史莱姆王冠)/克苏鲁之眼(可疑眼球,夜里召)");
			return sb.ToString();
		}

		static readonly HashSet<string> NightBosses =new() { "克苏鲁之眼", "骷髅王", "双子魔眼", "毁灭者", "机械骷髅王", "光之女皇" };

		static List<string> Waits(Player p, List<string> notYet, List<Act> acts)
		{
			var waits = new List<(string what, int target)>();
			var nightBoss = notYet.Take(2).FirstOrDefault(NightBosses.Contains);
			if (nightBoss != null && Main.dayTime) waits.Add(($"等天黑召{nightBoss}(夜里才能召)", GameClock.Dusk));
			if (Main.bloodMoon) waits.Add(("等血月结束(天亮)", GameClock.Dawn));
			else if (!Main.dayTime) waits.Add(("等天亮(夜里地表怪多)", GameClock.Dawn));
			var lines = new List<string>();
			if (waits.Count == 0) return lines;
			var (one, all, _) = SleepJob.Rates();
			string bed;
			try
			{
				var beds = SleepJob.FindBeds(p, 1);
				bed = beds.Count > 0 ? $"最近的床({beds[0].at.X},{beds[0].at.Y})约{beds[0].dist}格" + (beds[0].spawn ? "(重生点)" : "") : "附近没有床";
			}
			catch { bed = "床查不到"; }
			string fixedChores = "整理存箱 /home_stash(约2分钟)、卖淘汰品 /sell(约2分钟)、开袋子匣子 /open_bags(约1分钟)、合药水火把弹药 /craft(约1分钟)、找NPC重铸买东西 /reforge /buy(约2分钟)、插火把补平台清墓碑(约1分钟)";
			foreach (var (what, target) in waits)
			{
				int normal = GameClock.RealSecUntil(target), sleepOne = GameClock.RealSecUntil(target, one), sleepAll = GameClock.RealSecUntil(target, all);
				var sb = new StringBuilder("【要等】").Append(what).Append(":现在").Append(GameClock.Fmt(GameClock.Now()))
					.Append(",正常要等").Append(normal / 60).Append("分").Append(normal % 60).Append("秒");
				if (one == all && one > 1.01)
					sb.Append(";睡觉(有人睡着就×").Append(one).Append(",几个人睡都一样)约").Append(sleepOne / 60).Append("分").Append(sleepOne % 60).Append("秒");
				else if (Main.netMode == NetmodeID.MultiplayerClient)
					sb.Append(";睡觉:在线").Append(SleepJob.Online()).Append("人全员都睡约").Append(sleepAll / 60).Append("分").Append(sleepAll % 60).Append("秒(主播在服里也要躺下),没全睡")
					  .Append(one > 1.01 ? $"约{sleepOne / 60}分{sleepOne % 60}秒" : "不加速(服务器 BedTimeRate 是默认 5)");
				else sb.Append(";睡觉约").Append(sleepAll / 60).Append("分").Append(sleepAll % 60).Append("秒");
				sb.Append(";").Append(bed).Append(" → /sleep {\"until\":\"").Append(target == GameClock.Dusk ? "dusk" : "dawn").Append("\"}")
				  .Append(" 或 /idle {\"wake_at\":\"").Append(target == GameClock.Dusk ? "dusk" : "dawn").Append("\"}(到点叫醒)");
				int waitMin = Math.Max(1, normal / 60);
				var shorts = acts.Where(a => a.Ready && a.Min > 0 && a.Min <= waitMin).Select(a => $"{a.What}(约{a.Min}分钟)").Take(8).ToList();
				sb.Append("\n  等的时间里做得完的(≤").Append(waitMin).Append("分钟):")
				  .Append(shorts.Count > 0 ? string.Join("、", shorts) + ";" : "").Append(fixedChores);
				lines.Add(sb.ToString());
			}
			return lines;
		}

		static (int dist, bool near) Home(Player p)
		{
			int hx = p.SpawnX >= 0 ? p.SpawnX : Main.spawnTileX, hy = p.SpawnY >= 0 ? p.SpawnY : Main.spawnTileY;
			int d = Math.Max(Math.Abs((int)(p.Center.X / 16f) - hx), Math.Abs((int)(p.Bottom.Y / 16f) - hy));
			return (d, d <= 60);
		}

		static string BossLine(Player p, string boss)
		{
			var (item, other) = Summon(boss);
			var sb = new StringBuilder("【boss】").Append(boss).Append(':');
			if (item > 0)
			{
				int have = Count(p, item);
				sb.Append(N(item)).Append(" 有").Append(have);
				if (have == 0)
				{
					var c = BuffTable.CraftOf(p, item);
					if (c.Exists) sb.Append(c.CanMake > 0 ? $"(现在能做{c.CanMake})" : "(能合成,缺" + string.Join("、", c.Mats.Where(m => m.Have < m.Need).Select(m => m.Name + (m.Need - m.Have))) + ")");
				}
			}
			if (other.Length > 0) sb.Append(item > 0 && !other.StartsWith("(") ? ";或" : "").Append(other);
			var arenas = Arena.Sites().Where(s => s.Finished).Select(Arena.Name).Distinct().ToList();
			sb.Append(";建好的战斗平台").Append(arenas.Count).Append("座").Append(arenas.Count > 0 ? "(" + string.Join("、", arenas.Take(3)) + ")" : "(/arena_build 建)");
			return sb.ToString();
		}

		// 某个 NPC 的掉落(从游戏的掉落表实时读,不手写):掉率 ≥ 2% 的物品名,去掉旗子/钱/心/星
		static string DropsOf(int npcId, int max = 6)
		{
			try
			{
				var list = new List<Terraria.GameContent.ItemDropRules.DropRateInfo>();
				foreach (var rule in Main.ItemDropsDB.GetRulesForNPCID(npcId, false))
					rule.ReportDroprates(list, new Terraria.GameContent.ItemDropRules.DropRateInfoChainFeed(1f));
				var names = list.Where(d => d.dropRate >= 0.02f && d.itemId > 0
						&& !(ContentSamples.ItemsByType.TryGetValue(d.itemId, out var s) && (s.createTile == TileID.Banners || s.IsACoin))
						&& d.itemId != ItemID.Heart && d.itemId != ItemID.Star)
					.Select(d => N(d.itemId)).Distinct().Take(max).ToList();
				return string.Join("/", names);
			}
			catch { return ""; }
		}

		static List<Act> Hardmode(Player p)
		{
			var acts = new List<Act>();
			int light = Count(p, ItemID.SoulofLight), night = Count(p, ItemID.SoulofNight), flight = Count(p, ItemID.SoulofFlight);
			Point here = new((int)(p.Center.X / 16), (int)(p.Center.Y / 16));
			string Nearest(uint biome)
			{
				try
				{
					if (BiomeMap.Auto == null && BiomeMap.Label == null) return "群系图还没算好";
					var pts = BiomeMap.FindWhere(b => (b & biome) != 0 && (b & (uint)global::AiTerra.Terrain.Biome.Rock) != 0, here, 1, 120);
					if (pts.Count == 0) return "没找到";
					var q = pts[0];
					return $"最近一片在({q.X},{q.Y}),约{(int)Math.Sqrt((double)(q.X - here.X) * (q.X - here.X) + (double)(q.Y - here.Y) * (q.Y - here.Y))}格";
				}
				catch { return "查不到"; }
			}
			string evilKey = WorldGen.crimson ? "猩红" : "腐化";
			uint evilBit = WorldGen.crimson ? (uint)global::AiTerra.Terrain.Biome.Crimson : (uint)global::AiTerra.Terrain.Biome.Corrupt;
			// 刷魂:洞穴层(rockLayer 以下)的地下神圣/地下腐化猩红怪掉(鱼与克那档 640 行刷不出,rockLayer 721)
			acts.Add(new Act { Cat = "肉后", What = $"刷光明之魂(有{light})", Get = "光明之魂(光明钥匙 15 个、翅膀/神圣装备材料)", Min = 10,
				// 颠倒世界(11-29):原版魂不限深度(Conditions.cs:1616),神圣里的怪都掉
				Pre = (Main.remixWorld ? "颠倒世界不限深度,神圣里的怪都掉;" : "要在洞穴层(" + (int)Main.rockLayer + "行以下)的地下神圣;") + Nearest((uint)global::AiTerra.Terrain.Biome.Hallow), Risk = "地下神圣怪",
				Cmd = "/find {\"biome\":\"hallow\",\"layer\":\"cavern\"} 再 /hunt 或 /farm" });
			acts.Add(new Act { Cat = "肉后", What = $"刷暗影之魂(有{night})", Get = "暗影之魂(夜光钥匙 15 个、翅膀等材料)", Min = 10,
				Pre = (Main.remixWorld ? "颠倒世界不限深度,腐化/猩红里的怪都掉;" : $"要在洞穴层({(int)Main.rockLayer}行以下)的地下腐化/猩红;") + $"{evilKey}:" + Nearest(evilBit), Risk = "地下腐化/猩红怪",
				Cmd = "/find {\"biome\":\"" + (WorldGen.crimson ? "crimson" : "corruption") + "\",\"layer\":\"cavern\"} 再 /hunt 或 /farm" });
			// 群系宝箱怪:光明钥匙 → 神圣宝箱怪;夜光钥匙 → 看世界现在的 crimson 标记(醉酒世界每天天亮翻一次),和箱子放哪无关(NPC.BigMimicSummonCheck)
			foreach (var (key, soul, have, mimic, label) in new[]
			{
				(ItemID.LightKey, "光明之魂", light, NPCID.BigMimicHallow, "神圣宝箱怪"),
				(ItemID.NightKey, "暗影之魂", night, WorldGen.crimson ? NPCID.BigMimicCrimson : NPCID.BigMimicCorruption, (WorldGen.crimson ? "猩红" : "腐化") + "宝箱怪"),
			})
			{
				int keys = Count(p, key);
				var c = BuffTable.CraftOf(p, key);
				var a = new Act { Cat = "肉后", What = $"召{label}({N(key)}有{keys})", Get = DropsOf(mimic), Min = 3, Risk = label + "很痛",
					Cmd = $"/mimic_summon {{\"key\":{key}}}" };
				if (key == ItemID.NightKey && Main.drunkWorld) a.What += "(醉酒世界:今天召出的是" + label + ",每天天亮会换)";
				if (keys == 0)
				{
					a.Ready = c.Exists && c.CanMake > 0;
					a.Pre = c.Exists ? (c.CanMake > 0 ? $"现在能做{c.CanMake}把钥匙({soul}15个/把)" : $"做钥匙缺:" + string.Join("、", c.Mats.Where(m => m.Have < m.Need).Select(m => m.Name + (m.Need - m.Have)))) : "钥匙合成不了";
				}
				acts.Add(a);
			}
			// 翅膀:按游戏里的配方实时算,现在能做的列出来;都做不了就列缺得最少的 3 种
			try
			{
				var wings = new List<(int type, BuffTable.Craft c, int missing)>();
				for (int t = 1; t < ItemID.Count; t++)
				{
					if (!ContentSamples.ItemsByType.TryGetValue(t, out var s) || s.wingSlot <= 0) continue;
					var c = BuffTable.CraftOf(p, t);
					if (!c.Exists) continue;
					wings.Add((t, c, c.Mats.Sum(m => Math.Max(0, m.Need - m.Have))));
				}
				bool hasWings = p.armor.Any(it => it != null && !it.IsAir && it.wingSlot > 0) || p.inventory.Take(58).Any(it => it != null && !it.IsAir && it.wingSlot > 0);
				var now = wings.Where(w => w.c.CanMake > 0).ToList();
				string own = (hasWings ? "身上已有翅膀;" : "") + $"飞翔之魂有{flight}(肉后天上的飞龙掉)";
				if (now.Count > 0)
					acts.Add(new Act { Cat = "肉后", What = "做翅膀", Get = string.Join("、", now.Select(w => N(w.type))), Pre = own + ";在" + now[0].c.Stations, Min = 1, Cmd = "/craft {\"item_id\":" + now[0].type + "}" });
				else if (wings.Count > 0)
				{
					var near = wings.OrderBy(w => w.missing).Take(3)
						.Select(w => N(w.type) + "(缺" + string.Join("、", w.c.Mats.Where(m => m.Have < m.Need).Select(m => m.Name + (m.Need - m.Have))) + ")");
					acts.Add(new Act { Cat = "肉后", What = "做翅膀", Get = "翅膀(飞行)", Ready = false, Pre = own + ";缺得最少的:" + string.Join("、", near), Min = 1, Cmd = "/craft" });
				}
			}
			catch (Exception e) { DiagLog.Write("[situation] wings: " + e.Message); }
			// 刷魂:世界里没找到这片群系(比如还没有地下神圣)就算差一步
			foreach (var a in acts) if (a.What.StartsWith("刷") && a.Pre != null && a.Pre.Contains("没找到")) a.Ready = false;
			return acts;
		}

		static List<Act> Acts(Player p)
		{
			var acts = new List<Act>();
			string cls = ClassOf(p);
			int pick = BestPick(p);
			bool hasPole = p.inventory.Take(58).Any(it => it != null && !it.IsAir && it.fishingPole > 0);
			int bait = p.inventory.Take(58).Where(it => it != null && !it.IsAir && it.bait > 0).Sum(it => it.stack);

			// ── 属性 ──
			if (p.statLifeMax < 400)
				acts.Add(new Act { Cat = "属性", Min = 5, What = "挖生命水晶", Get = $"血上限+20/个(现在{p.statLifeMax}/400)", Cmd = "/mine_item {\"item\":29}", Time = "每个几分钟", Risk = "洞穴层" });
			else if (p.statLifeMax < 500 && Main.hardMode)
			{
				var a = new Act { Cat = "属性", Min = 6, What = "挖生命果", Get = $"血上限+5/个(现在{p.statLifeMax}/500)", Cmd = "/mine_item {\"item\":1291}", Time = "每个几分钟", Risk = "地下丛林" };
				if (!(Main.hardMode && NPC.downedMechBossAny)) { a.Ready = false; a.Pre = "生命果要打过任意一个机械 boss 才长"; }
				acts.Add(a);
			}
			if (p.statManaMax < 200)
			{
				int stars = Count(p, ItemID.FallenStar);
				acts.Add(new Act { Cat = "属性", Min = 5, What = "做魔力水晶", Get = $"魔力上限+20/个(现在{p.statManaMax}/200)", Cmd = stars >= 5 ? "/craft {\"item_id\":109}" : (Main.dayTime ? "夜里 /stars 捡落星" : "/stars"),
					Pre = $"落星 5 个/个(有{stars})", Ready = stars >= 5 || !Main.dayTime, Time = "一晚" });
			}
			if (Main.expertMode && !p.extraAccessory && Count(p, ItemID.DemonHeart) > 0)
				acts.Add(new Act { Cat = "属性", Min = 1, What = "吃恶魔之心", Get = "多一个饰品栏", Cmd = "/use_item {\"item\":\"恶魔之心\"}", Time = "1秒" });
			int bags = p.inventory.Take(58).Where(it => it != null && !it.IsAir && it.type < ItemID.Sets.BossBag.Length && ItemID.Sets.BossBag[it.type]).Sum(it => it.stack);
			if (bags > 0) acts.Add(new Act { Cat = "属性", Min = 1, What = $"开宝藏袋({bags}个)", Get = "boss 掉落", Cmd = "/open_bags {}", Pre = "背包要有空格", Time = "几秒" });

			// ── 增益(无尽药水/放置物) ──
			try
			{
				using var bt = JsonDocument.Parse(BuffTable.Build(false));
				var r = bt.RootElement;
				int need = r.GetProperty("need").GetInt32();
				var close = r.GetProperty("close").EnumerateArray().Select(e => e.GetString()).Take(5).ToList();
				var make = r.GetProperty("make_now").EnumerateArray().Select(e => e.GetString()).Take(4).ToList();
				var inf = r.GetProperty("infinite").GetArrayLength();
				if (close.Count > 0 || make.Count > 0)
					acts.Add(new Act { Cat = "增益", Min = 3, What = $"凑无尽药水(已无尽{inf}种,门槛{need}瓶)", Get = "同种够门槛就永久有这个 buff",
						Pre = (close.Count > 0 ? "有一些的:" + string.Join("、", close) : "") + (make.Count > 0 ? ";材料够现做:" + string.Join("、", make) : ""),
						Cmd = "/buff_table 看每种缺什么,/craft 做" });
				var stMissing = r.GetProperty("stations_missing").EnumerateArray().Select(e => e.GetString()).Where(s => s.Contains("现在能做")).ToList();
				if (stMissing.Count > 0)
					acts.Add(new Act { Cat = "增益", Min = 1, What = "做放置物增益", Get = string.Join("、", stMissing) + "(带在身上/小鲸鱼里就生效)", Cmd = "/craft", Time = "几秒" });
			}
			catch (Exception e) { DiagLog.Write("[situation] buff_table: " + e.Message); }

			// ── 装备(推荐表缺口,/gear_advice 同一张表) ──
			try
			{
				using var ga = JsonDocument.Parse(GearAdvice.Json(p, null, null));
				var r = ga.RootElement;
				if (r.TryGetProperty("next", out var next) && next.GetArrayLength() > 0)
				{
					var names = next.EnumerateArray().Take(5).Select(e => e.GetProperty("name").GetString()
						+ (e.GetProperty("craft_now").GetBoolean() ? "(现在能做)" : e.GetProperty("missing").ValueKind == JsonValueKind.Number ? $"(还缺材料{e.GetProperty("missing").GetInt32()}个)" : "(合成不了)")).ToList();
					acts.Add(new Act { Cat = "装备", Min = 5, What = $"补{r.GetProperty("stage").GetString()}阶段推荐装备({ClassCn(r.GetProperty("class").GetString())})", Get = string.Join("、", names),
						Cmd = "/gear_advice {} 看全表" });
				}
			}
			catch (Exception e) { DiagLog.Write("[situation] gear_advice: " + e.Message); }
			// 饰品刷护佑
			var accs = new List<string>();
			for (int i = 3; i <= 9 && i < p.armor.Length; i++)
				if (p.IsItemSlotUnlockedAndUsable(i) && p.armor[i] != null && !p.armor[i].IsAir && p.armor[i].prefix != PrefixID.Warding) accs.Add(p.armor[i].Name);
			if (accs.Count > 0)
			{
				var a = new Act { Cat = "装备", Min = 2, What = $"饰品重铸成护佑(+4防,现在{accs.Count}件不是)", Get = "防御", Cmd = "/reforge {\"item\":\"饰品名\",\"target\":\"护佑\"}", Pre = "哥布林工匠在家、钱" };
				if (!NPC.AnyNPCs(NPCID.GoblinTinkerer)) { a.Ready = false; a.Pre = "哥布林工匠没入住"; }
				acts.Add(a);
			}

			// ── 探索 ──
			int ropes = Count(p, ItemID.Rope) + Count(p, ItemID.SilkRope) + Count(p, ItemID.VineRope) + Count(p, ItemID.WebRope);
			{
				var a = new Act { Cat = "探索", Min = 5, What = "上空岛开天域箱", Get = Names(ItemID.Starfury, ItemID.LuckyHorseshoe, ItemID.ShinyRedBalloon, ItemID.CelestialMagnet) + "之类" + (Owns(p, ItemID.Starfury) ? "(已有星怒)" : ""), Cmd = "/sky_side {}", Time = "1~2分钟/岛", Risk = "摔落/飞怪", Pre = $"绳子 100~200 根(有{ropes})" };
				if (ropes < 100) a.Ready = false;
				acts.Add(a);
			}
			acts.Add(new Act { Cat = "探索", Min = 6, What = "开地下金箱", Get = Names(ItemID.HermesBoots, ItemID.CloudinaBottle, ItemID.MagicMirror, ItemID.BandofRegeneration, ItemID.EnchantedBoomerang) + "之类", Cmd = "/find_chests {\"kind\":\"gold\"}", Time = "几分钟/个", Risk = "洞穴层" });
			acts.Add(new Act { Cat = "探索", Min = 8, What = "开地下丛林常春藤箱", Get = Names(ItemID.FeralClaws, ItemID.AnkletoftheWind, ItemID.StaffofRegrowth, ItemID.Boomstick, ItemID.FlowerBoots, ItemID.FiberglassFishingPole) + "之类", Cmd = "/find_chests {\"kind\":\"ivy\"}", Time = "几分钟/个", Risk = "地下丛林" + (Main.masterMode ? "(大师怪很痛)" : "") });
			if (NPC.downedBoss3)
			{
				int keys = Count(p, ItemID.GoldenKey);
				acts.Add(new Act { Cat = "探索", Min = 15, What = "开地牢金箱", Get = N(ItemID.CobaltShield) + "(+" + N(ItemID.ObsidianSkull) + "→" + N(ItemID.ObsidianShield) + ",防击退)/" + Names(ItemID.AquaScepter, ItemID.MagicMissile, ItemID.Muramasa, ItemID.Handgun, ItemID.ShadowKey) + ";地牢房间里还有" + N(ItemID.BewitchingTable) + "(+1召唤栏)",
					Cmd = "/find_chests {\"kind\":\"dungeon\"}", Pre = $"金钥匙开一个耗一把(有{keys},地牢怪掉)", Time = "十几分钟", Risk = "地牢" + (Main.masterMode ? "(大师)" : "") });
				if (cls == "magic" && !Owns(p, ItemID.WaterBolt))
					acts.Add(new Act { Cat = "探索", Min = 8, What = "地牢挖书拿水矢(法师武器)", Cmd = "/water_bolt {}", Time = "几分钟", Risk = "地牢", Get = "水矢" });
			}
			if (NPC.downedBoss2)
			{
				var a = new Act { Cat = "探索", Min = 8, What = "找陨石坑挖陨石", Get = "陨石锭→流星套/太空枪", Cmd = "/meteor {}", Time = "几分钟", Risk = "陨石头", Pre = $"镐力≥50(现在{pick})" };
				if (pick < 50) a.Ready = false;
				acts.Add(a);
			}
			acts.Add(new Act { Cat = "探索", Min = 6, What = "找宝石/宝石树", Get = "宝石法杖材料/卖钱", Cmd = "/gem_find {}", Time = "几分钟", Risk = "洞穴层" });

			// ── 地狱线 ──
			int obs = Count(p, ItemID.ObsidianSkinPotion);
			acts.Add(new Act { Cat = "地狱", Min = 3, What = $"做黑曜石皮药水(有{obs})", Get = "免疫岩浆", Cmd = "/buff_table 看材料", Pre = "火焰花+幌菊+黑曜石+瓶装水" });
			{
				var shaft = Poi.Find(Hellevator.PoiName);
				// 12-03:记下的井已经通到地狱(绳底下面是桥/平台/开阔地狱)就不再提"挖",改成怎么顺绳下去
				if (shaft != null && !Hellevator.IsRunning && Hellevator.SavedThrough(out int tBottom, out int tFloor, out string tWhat))
					acts.Add(new Act { Cat = "地狱", Min = 1, What = $"下地狱:直通车已通(井口({shaft.X},{shaft.Y}),绳到 {tBottom} 行,下面是{tWhat})", Get = "顺绳一分钟左右到地狱", Cmd = $"/nav_recede {{\"gx\":{shaft.X},\"gy\":{(tFloor > 0 ? tFloor - 1 : tBottom)}}}", Risk = "地狱怪(骨蛇/熔岩史莱姆),两人一起下" });
				else
					acts.Add(new Act { Cat = "地狱", Min = 6, What = "挖地狱直通车" + (shaft != null ? $"(记下的井口({shaft.X},{shaft.Y}))" : ""), Get = "以后下地狱几十秒到", Cmd = "/hellevator {}", Time = "几分钟", Risk = "挖穿洞穴/岩浆" });
			}
			{
				var a = new Act { Cat = "地狱", Min = 15, What = "挖狱石", Get = N(ItemID.HellstoneBar) + "→" + Names(ItemID.MoltenPickaxe, ItemID.ImpStaff, ItemID.FireWhip) + "/熔岩套", Cmd = "/mine_item {\"item\":174}", Time = "十几分钟", Risk = "地狱岩浆", Pre = $"镐力≥65(现在{pick})、黑曜石皮药水(有{obs})" };
				if (pick < 65 || obs == 0) { a.Ready = false; a.Pre = string.Join("、", new[] { pick < 65 ? $"镐力≥65(现在{pick})" : null, obs == 0 ? "黑曜石皮药水(有0)" : null }.Where(x => x != null)); }
				acts.Add(a);
			}

			// ── 肉后(11-24 主播:"还可以做翅膀,刷光明/黑暗之魂,打神圣/腐化/猩红宝箱怪") ──
			if (Main.hardMode) acts.AddRange(Hardmode(p));

			// ── 建设 ──
			{
				var have = Main.PylonSystem.Pylons.Select(x => Pylons.Name(x.TypeOfPylon)).Distinct().ToList();
				var missing = Pylons.Kinds.Where(k => k.Type != Terraria.GameContent.TeleportPylonType.Victory && (Main.hardMode || k.Type != Terraria.GameContent.TeleportPylonType.Hallow)
					&& !Main.PylonSystem.Pylons.Any(x => x.TypeOfPylon == k.Type)).Select(k => Pylons.Name(k.Type)).ToList();
				if (missing.Count > 0)
					acts.Add(new Act { Cat = "建设", Min = 5, What = "放晶塔", Get = "传送少跑路;已有:" + (have.Count > 0 ? string.Join("、", have) : "无") + ";没有:" + string.Join("、", missing),
						Pre = "NPC 住在那个群系、开心时卖那里的晶塔;传送要晶塔附近有 2 个 NPC;主播说过丛林晶塔放神庙附近", Cmd = "/pylon_buy、/place_station" });
			}
			if (Arena.Sites().Count(s => s.Finished) == 0)
				acts.Add(new Act { Cat = "建设", Min = 6, What = "建 boss 战斗平台", Get = "打 boss 的场地", Cmd = "/arena_build", Time = "几分钟", Risk = "高空" });

			// ── 钓鱼/日常 ──
			bool anglerHere = NPC.AnyNPCs(NPCID.Angler);
			bool anglerDone = Main.anglerWhoFinishedToday.Contains(p.name);
			if (anglerHere && !anglerDone)
			{
				string fish = Main.anglerQuest >= 0 && Main.anglerQuest < Main.anglerQuestItemNetIDs.Length ? N(Main.anglerQuestItemNetIDs[Main.anglerQuest]) : "?";
				var a = new Act { Cat = "钓鱼", Min = 4, What = $"渔夫任务(今天要{fish})", Get = "钓鱼装备/饰品/匣子之类的奖励", Cmd = "/angler_auto {}", Time = "几分钟", Pre = $"鱼竿、鱼饵(有{bait})" };
				if (!hasPole || bait == 0) a.Ready = false;
				acts.Add(a);
			}
			{
				var a = new Act { Cat = "钓鱼", Min = 10, What = "按目标钓匣子(比如空岛钓天空匣)", Get = "匣子里的东西(天空匣有星怒等)", Cmd = "/fish {\"until_item\":\"星怒\"}(或 crates:N)", Pre = $"鱼竿、鱼饵(有{bait})" };
				if (!hasPole || bait == 0) a.Ready = false;
				acts.Add(a);
			}
			if (Main.bloodMoon)
				acts.Add(new Act { Cat = "钓鱼", Min = 8, What = "血月钓鱼", Get = "钓出血月怪,掉好装备", Cmd = "/fish {}", Ready = hasPole && bait > 0, Pre = hasPole && bait > 0 ? "" : "鱼竿、鱼饵", Time = "这一晚", Risk = "血月怪" });
			if (!Main.dayTime)
				acts.Add(new Act { Cat = "日常", Min = 5, What = "捡落星", Get = "落星(魔力水晶/星星瓶/卖钱)", Cmd = "/stars {}", Time = "这一晚", Risk = "夜里地表怪" });
			acts.Add(new Act { Cat = "日常", Min = 5, What = "狩猎", Get = "钱、材料、旗子", Cmd = "/hunt {\"on\":true}" });
			int freeSlots = 0; for (int i = 0; i < 50; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) freeSlots++;
			if (freeSlots <= 5)
				acts.Add(new Act { Cat = "日常", Min = 2, What = $"回家存箱/卖东西(背包空{freeSlots})", Get = "背包空出来", Cmd = "/home_stash {}、/sell {}", Time = "一两分钟" });
			return acts;
		}
	}
}
