using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra;

// 【队友状态】(11-12 主播:同机联机,两个 AI 要知道对方在干什么,但要省 token)。
//   位置、血量、死没死、手上拿什么:原版联机本来就同步,直接读 Main.player,不用发包。
//   在干什么(doing):自己这边从任务表(TaskWatcher.Running)、寻路(RecedingNav)、战斗(Combat)、Boss 汇总成一短句;
//   打算(intent):agent 自己用 POST /intent {"text":"..."} 写,最多 60 字,空串清掉。
//   这两样【变了才发】(另外最多每 15 秒补发一次,给后进来的人),走 服务器 → 其他客户端 的包,很小。
//   GET /team:只回自己和队友这几行,给 agent 代替动辄几十 KB 的 /state。
//   事件:teammate_died(队友死了)、teammate_hp_low(队友血 <30%,回到 50% 以上才会再报)。
public class TeamStatus : ModSystem
{
	public const byte PacketId = 200;
	const int ResendMs = 15000;
	const int IntentMax = 60;

	public static string Intent = "";
	// 【打算会过期】(11-18 联机第四天 bug 15:me.intent 一直停在开播时写的旧值,队友照着旧打算配合)。
	// 写进来 IntentTtlMs 没再写就当没有(/team 里 intent 变空、intent_age_s 给出写了多久)
	const long IntentTtlMs = 10 * 60 * 1000;
	static long _intentMs;
	public static string LiveIntent => Intent.Length > 0 && EventBus.NowMs() - _intentMs > IntentTtlMs ? "" : Intent;
	static string _sentDoing, _sentIntent;
	static long _sentMs;

	// 队友(按玩家编号)最近一次报来的 doing/intent 和时间
	static readonly Dictionary<int, (string doing, string intent, long ms)> _mates = new();

	// 队友在建的场地(11-12 帮忙建用):场地中心、负责哪半(-1/0/1)、当前在做哪一级(行,-1 = 没在做层)、是不是在帮忙
	public readonly record struct MateArena(int SiteX, int SiteY, int Part, int Row, bool Help);
	static readonly Dictionary<int, MateArena> _mateArena = new();
	static (int x, int y, int part, int row, bool help) _sentArena = (-1, -1, 0, -1, false);

	// 在这座场地(中心 x,y)上、负责 side 那一半的队友现在做到哪一行。没人在做返回 -1
	public static int MateRowOn(int siteX, int siteY, int side)
	{
		int row = -1;
		foreach (var (i, a) in _mateArena)
			if (Main.player[i]?.active == true && a.SiteX == siteX && a.SiteY == siteY && a.Part == side && !a.Help && a.Row >= 0)
				row = System.Math.Max(row, a.Row);
		return row;
	}

	// 在建这座场地这一半(不是帮忙的)的队友此刻在哪一列;没有返回 -1(Arena 帮忙时同一层相向做用)
	public static int MateColOn(int siteX, int siteY, int side)
	{
		foreach (var (i, a) in _mateArena)
			if (Main.player[i]?.active == true && a.SiteX == siteX && a.SiteY == siteY && a.Part == side && !a.Help && a.Row >= 0)
				return (int)(Main.player[i].Center.X / 16f);
		return -1;
	}

	// 在干某件事的队友名字(20 秒内报过的),给 /jobs 写"谁在做"
	public static List<string> MatesDoing(string task)
	{
		var names = new List<string>();
		long now = EventBus.NowMs();
		foreach (var (i, st) in _mates)
			if (Main.player[i]?.active == true && now - st.ms < 20000 && (st.doing ?? "").Contains(task)) names.Add(Main.player[i].name);
		return names;
	}

	// 在建这座场地的队友:名字和负责哪半
	public static List<string> MatesOnSite(int siteX, int siteY)
	{
		var names = new List<string>();
		foreach (var (i, a) in _mateArena)
			if (Main.player[i]?.active == true && a.SiteX == siteX && a.SiteY == siteY)
				names.Add(Main.player[i].name + (a.Help ? "(帮忙)" : a.Part < 0 ? "(左半)" : a.Part > 0 ? "(右半)" : ""));
		return names;
	}

	// 【在干某件事的队友人在哪】(11-19 联机第五天 鱼 bug 6:/arena_build part=help 要先找"队友正在建的那座")。
	// 场地中心是跟着 doing 一个包发的,一般 MatesOnSite 就够;这里给"doing 里有 task、但没带场地中心"的兜底:返回 (编号, 列, 脚行)
	public static List<(int who, int x, int y)> MatesDoingAt(string task)
	{
		var list = new List<(int, int, int)>();
		long now = EventBus.NowMs();
		foreach (var (i, st) in _mates)
			if (Main.player[i]?.active == true && !Main.player[i].dead && now - st.ms < 20000 && (st.doing ?? "").Contains(task))
				list.Add((i, Col(Main.player[i]), Feet(Main.player[i])));
		return list;
	}

	// 12-02 克 K20:这个队友是不是 AI(60 秒内发过"在干什么"包;真人窗口不发,见 Tick)。/give 没写 to 时先挑 AI 队友
	public static bool IsAi(int who) => _mates.TryGetValue(who, out var st) && EventBus.NowMs() - st.ms < 60000;

	// 这个队友(20 秒内)报来的"在干什么";没报过返回空串
	public static string MateDoing(int who)
	{
		return _mates.TryGetValue(who, out var st) && EventBus.NowMs() - st.ms < 20000 ? st.doing ?? "" : "";
	}

	// 这个队友(20 秒内)报来的打算(/intent);没报过返回空串(11-24 局势简报用)
	public static string MateIntent(int who)
	{
		return _mates.TryGetValue(who, out var st) && EventBus.NowMs() - st.ms < 20000 ? st.intent ?? "" : "";
	}

	// 有没有队友(20 秒内报过的)的"在干什么"里带着 task(比如 hellevator)
	public static bool AnyMateDoing(string task)
	{
		long now = EventBus.NowMs();
		foreach (var (i, st) in _mates)
			if (Main.player[i]?.active == true && now - st.ms < 20000 && (st.doing ?? "").Contains(task)) return true;
		return false;
	}

	// 这座场地上别的队友负责哪一半(找帮谁):有在建的返回它的 Part(-1/1),没有返回 0
	public static int MatePartOn(int siteX, int siteY)
	{
		foreach (var (i, a) in _mateArena)
			if (Main.player[i]?.active == true && a.SiteX == siteX && a.SiteY == siteY && a.Part != 0 && !a.Help) return a.Part;
		return 0;
	}
	static readonly Dictionary<int, bool> _dead = new();
	static readonly Dictionary<int, bool> _low = new();

	public override void OnWorldLoad() { _mates.Clear(); _mateArena.Clear(); _dead.Clear(); _low.Clear(); _sentDoing = _sentIntent = null; _sentArena = (-1, -1, 0, -1, false); Intent = ""; Array.Clear(_posMs, 0, _posMs.Length); _joinMs = EventBus.NowMs(); }
	public override void OnWorldUnload() => OnWorldLoad();

	// ───── 队友位置新不新鲜(11-28 G5,第 4 条:克照 /team 里真人 Nek 的位置 tp,主播其实已经回家了)─────
	// 位置本来就是读 Main.player[i] 实体(原版联机同步的那份),但以前每项的 age_s 只是"TeamStatus 包多久前到的",
	// 真人不发这个包,age_s 永远 -1,看不出位置是不是旧的。原版客户端每 420 帧(7 秒)至少发一次 13 号包(PlayerControls,带位置),
	// 按键/方向/buff 一变也发;服务器转给所有人。这里在收包口(ModSystem.HijackGetData,只偷看前几个字节、读完把流位置拨回去、不拦包)
	// 记下每个玩家最近一次 13(控制+位置)/12(复活)/65(传送)包到的时间:pos_age_s 超过 PosStaleSec 就标 stale(正常最多 7 秒一次)
	const int PosStaleSec = 20;
	static readonly long[] _posMs = new long[256];
	static long _joinMs;

	public override bool HijackGetData(ref byte messageType, ref BinaryReader reader, int playerNumber)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || messageType is not (12 or 13 or 65)) return false;
		try
		{
			var s = reader.BaseStream;
			if (!s.CanSeek) return false;
			long at = s.Position;
			try
			{
				int who = -1;
				if (messageType is 12 or 13) who = reader.ReadByte();
				else
				{
					byte flags = reader.ReadByte();
					short id = reader.ReadInt16();
					if ((flags & 3) == 0) who = id;   // 65 号:低两位都是 0 = 传送的是玩家,id 就是玩家编号
				}
				if (who >= 0 && who < _posMs.Length) _posMs[who] = EventBus.NowMs();
			}
			finally { s.Position = at; }
		}
		catch { }
		return false;
	}

	// 这个玩家的位置多少秒前同步过来的;-1 = 没收到过(单机/自己也是 -1)
	public static int PosAgeSec(int who)
	{
		if (who < 0 || who >= _posMs.Length || _posMs[who] <= 0) return -1;
		return (int)((EventBus.NowMs() - _posMs[who]) / 1000);
	}

	// 位置是不是太旧(只在联机客户端、对别人判断):超过 PosStaleSec 秒没收到他的位置包;进服 PosStaleSec 秒后还一次都没收到也算
	public static bool PosStale(int who)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || who == Main.myPlayer) return false;
		int age = PosAgeSec(who);
		return age > PosStaleSec || age < 0 && EventBus.NowMs() - _joinMs > PosStaleSec * 1000L;
	}

	// 自己这一行「在干什么」
	// 12-02 鱼12/鱼14:「寻路→(x,y)」不说是谁在带人走(tb_wait 被打断三次:hunt / stash / recall,都看不出是哪个任务顶着)。
	// RecedingNav 本身不记发起方,这里按正在跑的、会调寻路的东西推断(优先级:残血回城 > 回家存箱 > 存/取箱 > 回城 > 狩猎 > 护卫 > 其它任务),
	// 都没有就写最近一条 HTTP 导航请求(agent 自己发的 /nav_recede 这类)
	public static string NavOwner(List<string> tasks = null)
	{
		if (NurseRetreat.Active) return "为 nurse_retreat 残血找护士";
		if (HomeStash.IsRunning) return $"为 home_stash 回家存箱,{HomeStash.PhaseName}";
		if (Stash.IsRunning) return $"为 {(Stash.IsTaking ? "stash_take 取箱" : "stash 存箱")},{Stash.PhaseName}";
		if (Recall.IsRunning) return "为 recall 回城";
		tasks ??= TaskWatcher.Running();
		var others = tasks.FindAll(t => t is not ("home_stash" or "stash" or "recall"));
		if (others.Count > 0) return "为 " + string.Join("/", others);
		if (HuntMode.On) return "为 hunt 狩猎追怪/回中心";
		if (Guard.IsRunning) return "为 guard 跟人";
		string http = StashGuard.RecentNavPath(300000);
		return http.Length > 0 ? "多半是 HTTP " + http + " 发的" : "发起方不明";
	}

	public static string Doing()
	{
		var p = Main.LocalPlayer;
		if (p == null || !p.active) return "";
		if (p.dead) return "死了,等复活";
		var parts = new List<string>();
		var tasks = TaskWatcher.Running();
		// 分半建场地时带上负责哪半边,队友一看就知道别去那边
		if (NurseRetreat.Active) parts.Add("残血回城找护士");
		// 11-25 鱼 一:地下狩猎/护卫是常驻模式,不算任务。开着时 tb_wait 等着人也会自己追怪、跟人跑,要写出来
		if (HuntMode.On) parts.Add("地下狩猎开着(会自己追怪走,/hunt {\"on\":false} 关)");
		if (Guard.IsRunning) parts.Add("护卫/跟随开着(会跟着人走)");
		if (tasks.Count > 0) parts.Add(string.Join(",", tasks.ConvertAll(t => t == "arena_build" && Arena.Part != 0
			? $"arena_build({(Arena.Help ? "帮忙做" : "")}{Arena.PartName}{(Arena.LevelRow >= 0 ? $",在行{Arena.LevelRow}" : "")})" : t)));
		// 带上寻路进度(11-19 二·补5 D:挖深井 3 分钟 doing 一直是同一句,看着像卡住)
		string navProg = global::AiTerra.Nav.Game.NavRunner.ProgressText();
		if (RecedingNav.Active) parts.Add($"寻路→({RecedingNav.GoalWx},{RecedingNav.GoalWy})({NavOwner(tasks)}){(navProg.Length > 0 ? " " + navProg : "")}");
		else if (navProg.Length > 0) parts.Add("寻路 " + navProg);
		string boss = null;
		for (int i = 0; i < Main.maxNPCs; i++)
			if (Main.npc[i].active && Main.npc[i].boss) { boss = Main.npc[i].FullName; break; }
		if (boss != null) parts.Add("Boss " + boss + " 在场");
		else if (Combat.AimTarget.HasValue) parts.Add("在打怪");
		return parts.Count == 0 ? "闲着" : string.Join("; ", parts);
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.LocalPlayer == null || !Main.LocalPlayer.active) return;
		if (Main.GameUpdateCount % 30 != 0) return;   // 半秒看一次够了
		long now = EventBus.NowMs();

		// 发自己的
		string doing = Doing();
		var b = Arena.IsRunning ? Arena.Current : null;
		var arena = b == null ? (-1, -1, 0, -1, false) : (b.X, b.Y, Arena.Part, Arena.LevelRow, Arena.Help);
		string liveIntent = LiveIntent;
		// 11-28 联机实测:真人窗口(AiClient=false,主播 Nek)也装着 AiTerra,以前照样发这个包,/team 里 Nek 变成 ai:true、
		// age_s 成了"在干什么"包的年龄(0~14 跳),G5 的"真人看位置包年龄"那条走不到。真人不发,/team 才认得出是真人
		if (AgentNetwork.CanAutomate && (doing != _sentDoing || liveIntent != _sentIntent || arena != _sentArena || now - _sentMs > ResendMs))
		{
			var pk = Mod.GetPacket();
			pk.Write(PacketId);
			pk.Write((byte)Main.myPlayer);
			pk.Write(doing ?? "");
			pk.Write(liveIntent ?? "");
			pk.Write(arena.Item1); pk.Write(arena.Item2); pk.Write((sbyte)arena.Item3); pk.Write(arena.Item4); pk.Write(arena.Item5);
			pk.Send();
			_sentDoing = doing; _sentIntent = liveIntent; _sentArena = arena; _sentMs = now;
		}

		// 看队友:死了/血低发事件(只在变化时发一次)
		for (int i = 0; i < Main.maxPlayers; i++)
		{
			if (i == Main.myPlayer) continue;
			var m = Main.player[i];
			if (m == null || !m.active) { _dead.Remove(i); _low.Remove(i); _mates.Remove(i); _mateArena.Remove(i); continue; }
			bool dead = m.dead;
			if (_dead.TryGetValue(i, out bool wasDead) && dead && !wasDead)
				EventBus.Emit("teammate_died", "{\"from\":\"" + HttpServerSystem.JsonEscPublic(m.name) + "\",\"pos\":[" + Col(m) + "," + Feet(m) + "]}");
			_dead[i] = dead;
			if (dead) { _low[i] = false; continue; }
			bool wasLow = _low.TryGetValue(i, out bool l) && l;
			if (!wasLow && m.statLife * 100 < m.statLifeMax2 * 30)
			{
				_low[i] = true;
				EventBus.Emit("teammate_hp_low", "{\"from\":\"" + HttpServerSystem.JsonEscPublic(m.name) + "\",\"hp\":" + m.statLife + ",\"max_hp\":" + m.statLifeMax2
					+ ",\"pos\":[" + Col(m) + "," + Feet(m) + "],\"dist\":" + Dist(m) + "}");
			}
			else if (wasLow && m.statLife * 100 >= m.statLifeMax2 * 50) _low[i] = false;
		}
	}

	// 服务器:转给其他客户端;客户端:记下来
	public static void Receive(BinaryReader r, int sender)
	{
		byte who = r.ReadByte();
		string doing = r.ReadString(), intent = r.ReadString();
		int sx = r.ReadInt32(), sy = r.ReadInt32(); sbyte part = r.ReadSByte(); int row = r.ReadInt32(); bool help = r.ReadBoolean();
		if (doing.Length > 200) doing = doing.Substring(0, 200);
		if (intent.Length > IntentMax) intent = intent.Substring(0, IntentMax);
		if (Main.netMode == NetmodeID.Server)
		{
			if (sender < 0 || sender >= Main.maxPlayers) return;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(PacketId); pk.Write((byte)sender); pk.Write(doing); pk.Write(intent);
			pk.Write(sx); pk.Write(sy); pk.Write(part); pk.Write(row); pk.Write(help);
			pk.Send(-1, sender);
			return;
		}
		if (who < Main.maxPlayers && who != Main.myPlayer)
		{
			_mates[who] = (doing, intent, EventBus.NowMs());
			if (sx >= 0) _mateArena[who] = new MateArena(sx, sy, part, row, help); else _mateArena.Remove(who);
		}
	}

	static int Col(Player p) => (int)(p.Center.X / 16f);
	static int Feet(Player p) => (int)((p.position.Y + p.height - 1) / 16f);
	static int Dist(Player p) => (int)(Vector2Dist(p) / 16f);
	static float Vector2Dist(Player p) => Main.LocalPlayer == null ? 0 : Microsoft.Xna.Framework.Vector2.Distance(p.Center, Main.LocalPlayer.Center);

	static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

	// GET /team 的内容(在主线程上算)
	public static string Json()
	{
		var me = Main.LocalPlayer;
		var sb = new StringBuilder(512);
		sb.Append("{\"me\":{\"name\":\"").Append(Esc(me.name)).Append("\",\"feet\":[").Append(Col(me)).Append(',').Append(Feet(me))
		  .Append("],\"hp\":").Append(me.statLife).Append(",\"max_hp\":").Append(me.statLifeMax2).Append(",\"heal_line\":").Append(SurvivalReflex.HealLine(me))
		  // 11-19 克 bug 19:层级(魂只在 cavern 层掉)和离天亮还有多少秒(-1 = 白天),省得为这两样去拉 4 万字的 /state
		  .Append(",\"layer\":\"").Append(me.ZoneUnderworldHeight ? "hell" : me.ZoneRockLayerHeight ? "cavern" : me.ZoneDirtLayerHeight ? "underground" : me.ZoneSkyHeight ? "sky" : "surface")
		  .Append("\",\"clock\":\"").Append(NightBoss.Clock()).Append("\",\"night_left_sec\":").Append(NightBoss.NightLeftSec())
		  .Append(",\"doing\":\"").Append(Esc(Doing())).Append("\",\"intent\":\"").Append(Esc(LiveIntent)).Append("\",\"intent_age_s\":").Append(Intent.Length == 0 ? -1 : (EventBus.NowMs() - _intentMs) / 1000).Append("},\"teammates\":[");
		bool first = true;
		long now = EventBus.NowMs();
		for (int i = 0; i < Main.maxPlayers; i++)
		{
			if (i == Main.myPlayer) continue;
			var m = Main.player[i];
			if (m == null || !m.active) continue;
			if (!first) sb.Append(',');
			first = false;
			_mates.TryGetValue(i, out var st);
			sb.Append("{\"name\":\"").Append(Esc(m.name)).Append("\",\"feet\":[").Append(Col(m)).Append(',').Append(Feet(m))
			  .Append("],\"dist\":").Append(Dist(m)).Append(",\"hp\":").Append(m.statLife).Append(",\"max_hp\":").Append(m.statLifeMax2)
			  .Append(",\"dead\":").Append(m.dead ? "true" : "false")
			  .Append(",\"held\":\"").Append(Esc(m.HeldItem?.IsAir == false ? m.HeldItem.Name : "")).Append('"')
			  .Append(",\"doing\":\"").Append(Esc(st.doing)).Append("\",\"intent\":\"").Append(Esc(st.intent)).Append('"')
			  .Append(",\"ai\":").Append(st.ms > 0 ? "true" : "false");
			// 11-28 G5:age_s —— AI 队友照旧是"在干什么"包多久前到的;真人(不发那个包)改成位置包多久前到的。
			// pos_age_s 都给;stale = 位置超过 20 秒没同步(正常 7 秒内一次),照这个坐标 tp/汇合前先确认
			int posAge = PosAgeSec(i);
			bool stale = PosStale(i);
			sb.Append(",\"age_s\":").Append(st.ms > 0 ? (now - st.ms) / 1000 : posAge)
			  .Append(",\"pos_age_s\":").Append(posAge)
			  .Append(",\"stale\":").Append(stale ? "true" : "false");
			if (stale) sb.Append(",\"stale_note\":\"").Append(Esc(posAge < 0 ? "进服以后一次都没收到他的位置包,feet 可能是旧的" : $"{posAge} 秒没收到他的位置包(正常 7 秒内一次),feet 可能是旧的")).Append('"');
			sb.Append('}');
		}
		sb.Append(']');
		AppendBosses(sb, me);
		sb.Append('}');
		return sb.ToString();
	}

	// 【/team 带 boss 血量】(12-05 克 #18:没有查 boss 血的接口,只能从 /state 的 enemies 里抠,boss 出了视野就查不到)。
	// boss 在联机里 netAlways(服务器一直同步),出了画面也有血。蠕虫(毁灭者/世界吞噬怪)按头算,体节共享的血看 realLife;
	// 世界吞噬怪每节各自的血,合计成一条。双子两只分开列。没有 boss 时 "bosses":[]
	static void AppendBosses(StringBuilder sb, Player me)
	{
		sb.Append(",\"bosses\":[");
		bool first = true;
		int eowLife = 0, eowMax = 0, eowSegs = 0; NPC eowHead = null;
		for (int i = 0; i < Main.maxNPCs; i++)
		{
			var n = Main.npc[i];
			if (n == null || !n.active || n.friendly || n.life <= 0) continue;
			if (n.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail)
			{
				eowLife += n.life; eowMax += n.lifeMax; eowSegs++;
				if (eowHead == null || n.type == NPCID.EaterofWorldsHead) eowHead = n;
				continue;
			}
			if (!n.boss) continue;
			if (!first) sb.Append(',');
			first = false;
			BossEntry(sb, me, n, n.FullName, n.life, n.lifeMax, 0);
		}
		if (eowHead != null)
		{
			if (!first) sb.Append(',');
			BossEntry(sb, me, eowHead, Lang.GetNPCNameValue(NPCID.EaterofWorldsHead), eowLife, eowMax, eowSegs);
		}
		sb.Append(']');
	}

	static void BossEntry(StringBuilder sb, Player me, NPC n, string name, int life, int max, int segs)
	{
		int dist = (int)(Microsoft.Xna.Framework.Vector2.Distance(me.Center, n.Center) / 16f);
		sb.Append("{\"name\":\"").Append(Esc(name)).Append("\",\"type\":").Append(n.type)
		  .Append(",\"life\":").Append(life).Append(",\"life_max\":").Append(max)
		  .Append(",\"pct\":").Append(max > 0 ? (int)System.Math.Round(life * 100.0 / max) : 0)
		  .Append(",\"pos\":[").Append((int)(n.Center.X / 16f)).Append(',').Append((int)(n.Center.Y / 16f)).Append(']')
		  .Append(",\"dist\":").Append(dist);
		if (segs > 0) sb.Append(",\"segments\":").Append(segs);
		if (n.type is NPCID.Spazmatism or NPCID.Retinazer) sb.Append(",\"phase2\":").Append(n.ai[0] >= 3f ? "true" : "false");
		sb.Append('}');
	}

	internal static bool Handles(string path) => path is "/team" or "/intent";

	internal static (int Status, string Body) Dispatch(string path, string payload)
	{
		if (path == "/intent")
		{
			string text;
			try
			{
				using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				text = doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null;
			}
			catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }
			if (text == null) return Day2Http.Fail("bad_params", 400, "POST /intent {\"text\":\"...\"},空串清掉");
			text = text.Replace('\n', ' ').Trim();
			if (text.Length > IntentMax) text = text.Substring(0, IntentMax);
			Intent = text;
			_intentMs = EventBus.NowMs();
			return Day2Http.Ok(new { ok = true, intent = Intent });
		}
		// {"set_team":0~5}(11-23):换本机队伍并同步(包 45)。0 = 不在队伍里,1 红 2 绿 3 蓝 4 黄 5 粉;测自动入队、手动拉人进队用
		var setTeam = System.Text.RegularExpressions.Regex.Match(payload ?? "", "\"set_team\"\\s*:\\s*([0-5])");
		bool ok = HttpServerSystem.OnMain(() =>
		{
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active) return null;
			if (setTeam.Success)
			{
				p.team = int.Parse(setTeam.Groups[1].Value);
				if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
					NetMessage.SendData(Terraria.ID.MessageID.PlayerTeam, -1, -1, null, p.whoAmI);
			}
			return Json();
		}, out string body, timeoutMs: 2500);
		if (!ok) return Day2Http.Fail("game_busy", 503);
		if (body == null) return Day2Http.Fail("no_player", 409);
		return (200, body);
	}
}
