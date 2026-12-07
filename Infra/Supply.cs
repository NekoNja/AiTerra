using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra;

// 【缺东西,队友自动补】(11-12 主播:"如果其中一人缺东西就另一个 AI 直接补上")。
// 缺的一方:
//   · 任务报缺(盖房/建场地开工拒绝"缺 平台x40、木材x20",建造中途 out_of_material,直通车 not_enough_rope)时自动调 Ask
//   · agent 也可以自己 POST /need {"items":[{"item":"木材","count":40}]} 或 {"text":"缺 木材x40、平台x100"}
//   把清单(物品 id + 数量)通过服务器发给所有队友,本地记 need_sent 事件;同一份清单 60 秒内不重发
// 队友那边(AI 客户端):
//   · 闲着(没任务在跑、没在寻路、没在交易),身上有其中几样(收藏的不算):自动用交易(GiveJob)一次送过去,记 auto_supply 事件
//   · 忙或一样都没有:记 teammate_needs 事件(谁缺什么、我能给多少、为什么没去),让它的 agent 自己决定
//   · 11-19:自己 5 分钟内也报缺的那几样不送(克 bug 17);boss 在场当在忙,挂着等 boss 没了再送
//   · 真人客户端只在聊天栏提示一行
// 东西到了缺的一方会有 task_done(task=receive),再记一条 supply_arrived。重做那件事由 agent 决定(背包、地点可能都变了)
public class Supply : ModSystem
{
	public const byte NeedPk = 206;
	const int ResendMs = 60000;

	static string _lastSig = "";
	static long _lastAskMs;
	public static string LastAsk = "";

	// 从"缺 平台x298(有107块,木头能合80)、木材x40、背包空格x5"这类文字里抠出物品清单。认不出的(背包空格、镐)跳过
	static readonly Regex Item = new(@"([^\s、,，;；:：()（）]+?)\s*[x×]\s*(\d+)", RegexOptions.Compiled);
	static readonly Dictionary<string, int> Alias = new()
	{
		["平台"] = ItemID.WoodPlatform, ["绳"] = ItemID.Rope, ["绳子"] = ItemID.Rope, ["方块"] = ItemID.StoneBlock,
		["石块"] = ItemID.StoneBlock, ["土块"] = ItemID.DirtBlock, ["木材"] = ItemID.Wood, ["木头"] = ItemID.Wood, ["火把"] = ItemID.Torch,
		["rope"] = ItemID.Rope, ["platform"] = ItemID.WoodPlatform, ["stone"] = ItemID.StoneBlock,
	};

	static int Resolve(string name)
	{
		name = name.Trim();
		if (Alias.TryGetValue(name, out int a)) return a;
		if (int.TryParse(name, out int id)) return id > 0 && id < ItemLoader.ItemCount ? id : 0;
		int t = HttpServerSystem.ResolveItemNamePublic(name);
		return t > 0 ? t : 0;
	}

	public static List<(int type, int count)> Parse(string text)
	{
		var list = new List<(int type, int count)>();
		if (string.IsNullOrEmpty(text)) return list;
		foreach (Match m in Item.Matches(text))
		{
			int type = Resolve(m.Groups[1].Value);
			if (type <= 0 || !int.TryParse(m.Groups[2].Value, out int n) || n <= 0) continue;
			int i = list.FindIndex(x => x.type == type);
			if (i >= 0) list[i] = (type, Math.Max(list[i].count, n)); else list.Add((type, n));
		}
		return list;
	}

	static string Describe(IEnumerable<(int type, int count)> items) =>
		string.Join("、", items.Select(x => $"{Lang.GetItemNameValue(x.type)}x{x.count}"));

	static string ItemsJson(IEnumerable<(int type, int count)> items) =>
		"[" + string.Join(",", items.Select(x => "{\"type\":" + x.type + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(x.type)) + "\",\"count\":" + x.count + "}")) + "]";

	// 【自己也缺的不送】(11-19 联机第五天 克 bug 17:两人建同一座撒旦平台都缺石块,克发了 /need 石块x100,
	// 鱼先前的"缺石块x300"挂在 _pending 里,克一空下来就把身上 122 个石块全送给了鱼,自己随即 out_of_material:stone)。
	// 自己发过缺货单(agent 的 /need、任务报缺、out_of_material)的那几样记下时间,MyNeedMs 内队友要同一样不自动送
	// 11-20 联机第六天 bug 29:5 分钟太短 —— 克 93559 帧要了石块x2000(要盖大平台),18000 帧后(5 分钟)过期,115140 帧鱼要石块就把身上 170 个全送了。
	// 改成:记下要了多少,30 分钟内身上还没攒够那个数就一直算"我也缺"
	const long MyNeedMs = 30 * 60 * 1000;
	static readonly Dictionary<int, (long ms, int count)> _myNeeds = new();

	internal static bool INeed(int type) => _myNeeds.TryGetValue(type, out var nd) && EventBus.NowMs() - nd.ms < MyNeedMs
		&& (Main.LocalPlayer == null || HaveAll(Main.LocalPlayer, type) < nd.count);

	// 发一份缺货清单给队友。返回发了什么(没东西可发返回 "")
	public static string Ask(List<(int type, int count)> items, string why)
	{
		if (items.Count == 0 || Main.LocalPlayer == null) return "";
		// 虚空袋补得上、60 秒内重发被去重的也算"我缺这个"
		long nowMs = EventBus.NowMs();
		foreach (var (t, c) in items) _myNeeds[t] = (nowMs, Math.Max(c, _myNeeds.TryGetValue(t, out var old) && nowMs - old.ms < MyNeedMs ? old.count : 0));
		// 【先翻自己的虚空袋】(11-12 主播要虚空袋能存能取):袋子里有的先取出来,只跟队友要剩下的
		items = PullFromBag(items, why);
		if (Main.netMode != NetmodeID.MultiplayerClient || items.Count == 0) return "";
		string sig = string.Join(",", items.Select(x => x.type + ":" + x.count));
		long now = EventBus.NowMs();
		if (sig == _lastSig && now - _lastAskMs < ResendMs) return "";
		_lastSig = sig; _lastAskMs = now;
		LastAsk = Describe(items) + (string.IsNullOrEmpty(why) ? "" : $"({why})");
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk); pk.Write((byte)Main.myPlayer); pk.Write((byte)items.Count);
		foreach (var (t, c) in items) { pk.Write(t); pk.Write(c); }
		pk.Write(why ?? "");
		pk.Send();
		EventBus.Emit("need_sent", "{\"items\":" + ItemsJson(items) + ",\"why\":\"" + HttpServerSystem.JsonEscPublic(why ?? "") + "\"}");
		DiagLog.Write($"[supply] 向队友要 {LastAsk}");
		return LastAsk;
	}

	public static string AskText(string text, string why) => Ask(Parse(text), why);

	public static string LastBagPull = "";
	static int _pulls;

	// 缺的东西自己虚空袋里有:开袋子取出来(异步,做完有 task_done task=void_bag,另记 bag_supply 事件)。返回袋子补不上的部分
	static List<(int type, int count)> PullFromBag(List<(int type, int count)> items, string why)
	{
		var p = Main.LocalPlayer;
		if (!VoidBag.Has(p) || VoidBag.IsRunning) return items;
		var need = new Dictionary<int, int>();
		var rest = new List<(int type, int count)>();
		foreach (var (t, c) in items)
		{
			int inBag = VoidBag.Count(p, t);
			if (inBag > 0) need[t] = Math.Min(c, inBag);
			if (c - inBag > 0) rest.Add((t, c - inBag));
		}
		if (need.Count == 0) return items;
		if (!VoidBag.Start("withdraw", "", 0, "", out string vwhy, need)) { DiagLog.Write($"[supply] 虚空袋里有但取不出:{vwhy}"); return items; }
		var got = need.Select(kv => (kv.Key, kv.Value)).ToList();
		LastBagPull = Describe(got); _pulls++;
		EventBus.Emit("bag_supply", "{\"items\":" + ItemsJson(got) + ",\"still_need\":" + ItemsJson(rest) + ",\"why\":\"" + HttpServerSystem.JsonEscPublic(why ?? "") + "\"}");
		DiagLog.Write($"[supply] 先从虚空袋取 {LastBagPull}" + (rest.Count > 0 ? $",还缺 {Describe(rest)} 跟队友要" : ""));
		return rest;
	}

	public static void Receive(BinaryReader r, int sender)
	{
		byte from = r.ReadByte(); int n = r.ReadByte();
		var items = new List<(int type, int count)>();
		for (int i = 0; i < n; i++) items.Add((r.ReadInt32(), r.ReadInt32()));
		string why = r.ReadString();
		if (Main.netMode == NetmodeID.Server)
		{
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(NeedPk); pk.Write((byte)sender); pk.Write((byte)items.Count);
			foreach (var (t, c) in items) { pk.Write(t); pk.Write(c); }
			pk.Write(why);
			pk.Send(-1, sender);
			return;
		}
		if (from == Main.myPlayer || from >= Main.maxPlayers) return;
		OnNeed(from, items, why);
	}

	static int Have(Player p, int type)
	{
		int s = 0;
		for (int i = 0; i < 58; i++) { var it = p.inventory[i]; if (it != null && !it.IsAir && it.type == type && !it.favorited) s += it.stack; }
		return s;
	}

	// 背包 + 虚空袋一共能给多少
	static int HaveAll(Player p, int type) => Have(p, type) + (VoidBag.Has(p) ? VoidBag.Count(p, type) : 0);

	// 这一单已经为谁开过一次袋子(取失败也不反复开)
	static readonly HashSet<int> _bagTried = new();

	static readonly List<(int from, List<(int type, int count)> items, string why, long ms)> _pending = new();
	const int PendingMs = 5 * 60 * 1000;

	static void OnNeed(int from, List<(int type, int count)> items, string why, bool retry = false)
	{
		var p = Main.LocalPlayer;
		string name = Main.player[from]?.name ?? "队友";
		if (!AgentNetwork.CanAutomate) { Main.NewText($"[补给] {name} 缺 {Describe(items)}", 255, 220, 120); return; }
		var can = items.Select(x => (x.type, count: Math.Min(x.count, _bagTried.Contains(from) ? Have(p, x.type) : HaveAll(p, x.type)))).Where(x => x.count > 0).ToList();
		// 自己也在报缺的那几样不送(11-19 克 bug 17,见 _myNeeds)
		var mine = can.Where(x => INeed(x.type)).ToList();
		if (mine.Count > 0)
		{
			can = can.Where(x => !INeed(x.type)).ToList();
			if (!retry) DiagLog.Write($"[supply] {name} 缺 {Describe(items)},其中 {Describe(mine)} 我自己也在缺,不送");
		}
		string busy = BusyNow();
		// 【刚空下来不算闲】(11-20 联机第六天 bug 29:克挖叶绿,一趟 /mine_item 刚结束、agent 还没发下一条,补给就把人拉去给鱼送木平台,
		// 送完再传回丛林)。agent 两条命令之间常空十几秒,连续空闲 IdleGraceMs 才自动送;不够就挂着,空够了再送
		if (busy.Length == 0)
		{
			long idleMs = _idleSinceMs > 0 ? EventBus.NowMs() - _idleSinceMs : 0;
			if (idleMs < IdleGraceMs) busy = $"刚空下来 {idleMs / 1000} 秒(连续空 {IdleGraceMs / 1000} 秒才自动送,免得打断 agent 接着干的活)";
		}
		// 【boss 在场不送】(11-19 联机第五天:GiveJob 会寻路走到队友身边,boss 战里和走位抢脚)。当成在忙,挂进 _pending,boss 没了再送。
		// agent 自己发的 /give 不走这里,不拦
		bool bossBusy = false;
		if (busy.Length == 0 && FightBreak.BossInPlay(p, out NPC boss)) { busy = "boss 在场(" + boss.TypeName + ")"; bossBusy = true; }
		// boss 战可能打很久:挂着的这一单在 boss 在场期间不过期(PendingMs 从 boss 没了才开始算)
		if (bossBusy && retry)
		{
			int k = _pending.FindIndex(x => x.from == from);
			if (k >= 0) _pending[k] = (_pending[k].from, _pending[k].items, _pending[k].why, EventBus.NowMs());
		}
		string ev = "{\"from\":\"" + HttpServerSystem.JsonEscPublic(name) + "\",\"needs\":" + ItemsJson(items) + ",\"can_give\":" + ItemsJson(can)
			+ ",\"why\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"";
		if (can.Count == 0 || busy.Length > 0 || p.dead)
		{
			string reason = can.Count == 0 ? (mine.Count > 0 ? $"{Describe(mine)} 我自己也在缺" : "身上一样都没有") : p.dead ? "死了" : "在忙:" + busy;
			// 能送的全是自己也缺的:这一单不再挂着等
			if (can.Count == 0 && mine.Count > 0 && _pending.RemoveAll(x => x.from == from) > 0 && retry)
				DiagLog.Write($"[supply] 挂着的 {name} 缺 {Describe(items)} 不送了:{Describe(mine)} 我自己也在缺");
			// 【忙就先记着,空下来自动送】(11-12 实测:请求到的时候正好在走路,判"在忙:寻路"就不管了)。5 分钟内有效,同一个人只记最新一份
			if (can.Count > 0 && !retry)
			{
				_pending.RemoveAll(x => x.from == from);
				_pending.Add((from, items, why, EventBus.NowMs()));
				reason += ",空下来就送";
			}
			if (!retry)
			{
				EventBus.Emit("teammate_needs", ev + ",\"auto\":false,\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\"}");
				DiagLog.Write($"[supply] {name} 缺 {Describe(items)},没自动送:{reason}");
			}
			return;
		}
		// 要给的东西有一部分在虚空袋里:先取出来,记着这一单,取完(下一秒的重试)再送
		var fromBag = new Dictionary<int, int>();
		foreach (var (t, c) in can) { int lack = c - Have(p, t); if (lack > 0) fromBag[t] = lack; }
		if (fromBag.Count > 0 && !_bagTried.Contains(from))
		{
			_bagTried.Add(from);
			if (VoidBag.Start("withdraw", "", 0, "", out string vwhy, fromBag))
			{
				_pending.RemoveAll(x => x.from == from);
				_pending.Add((from, items, why, EventBus.NowMs()));
				DiagLog.Write($"[supply] {name} 缺 {Describe(items)},先从虚空袋取 {Describe(fromBag.Select(kv => (kv.Key, kv.Value)))} 再送");
				return;
			}
			DiagLog.Write($"[supply] 虚空袋取不出:{vwhy},只送身上的");
			can = can.Select(x => (x.type, count: Math.Min(x.count, Have(p, x.type)))).Where(x => x.count > 0).ToList();
			if (can.Count == 0) { EventBus.Emit("teammate_needs", ev + ",\"auto\":false,\"reason\":\"" + HttpServerSystem.JsonEscPublic("虚空袋里有但取不出:" + vwhy) + "\"}"); return; }
		}
		_bagTried.Remove(from);
		_pending.RemoveAll(x => x.from == from);
		if (!GiveJob.StartMany(from, can, out string gwhy))
		{
			EventBus.Emit("teammate_needs", ev + ",\"auto\":false,\"reason\":\"" + HttpServerSystem.JsonEscPublic(gwhy) + "\"}");
			return;
		}
		EventBus.Emit("auto_supply", ev + ",\"auto\":true}");
		DiagLog.Write($"[supply] {name} 缺 {Describe(items)},自动送 {Describe(can)}");
	}

	// 收完一单通知缺的那一方的 agent:东西到了,可以重做刚才那件事了
	static string _lastRecv = "idle";
	public override void OnWorldUnload() { _pending.Clear(); _bagTried.Clear(); _myNeeds.Clear(); RescueNpc.OnWorldUnload(); }

	const long IdleGraceMs = 15000;
	static long _idleSinceMs;

	// 在忙什么(没在忙返回 "")。收东西、已经停了的虚空袋不算忙
	static string BusyNow()
	{
		var tasks = TaskWatcher.Running();
		tasks.RemoveAll(t => t is "receive" || t == "void_bag" && !VoidBag.IsRunning);
		return tasks.Count > 0 ? string.Join(",", tasks) : RecedingNav.Active ? "寻路" : GiveJob.IsRunning || GiveJob.RecvRunning ? "在交易" : VoidBag.IsRunning ? "开虚空袋" : "";
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		// 连续空闲从什么时候开始(半秒看一次)
		if (Main.GameUpdateCount % 30 == 0 && AgentNetwork.CanAutomate)
		{
			bool idle = BusyNow().Length == 0 && Main.LocalPlayer is { dead: false };
			if (!idle) _idleSinceMs = 0;
			else if (_idleSinceMs == 0) _idleSinceMs = EventBus.NowMs();
		}
		// 记着的缺货:每秒看一次,空下来了就送(过期的、人走了的扔掉)
		if (_pending.Count > 0 && Main.GameUpdateCount % 60 == 0)
		{
			long now = EventBus.NowMs();
			_pending.RemoveAll(x => now - x.ms > PendingMs || Main.player[x.from]?.active != true);
			if (_pending.Count > 0)
			{
				var x = _pending[0];
				OnNeed(x.from, x.items, x.why, retry: true);
			}
		}
		if (GiveJob.RecvOutcome != _lastRecv)
		{
			_lastRecv = GiveJob.RecvOutcome;
			// 11-27 第五天 克 P0-1:误发的那张单(撒旦"这场捡到…")之后鱼给克强化钓竿,supply_arrived 的 asked 还是那串 ——
			// LastAsk 从来不过期。超过 PendingMs(队友那边挂单也只留这么久)的不再当"这是你要的"报,另给 asked_age_s
			long askAge = _lastAskMs > 0 ? EventBus.NowMs() - _lastAskMs : -1;
			string asked = askAge >= 0 && askAge <= PendingMs ? LastAsk : "";
			if (_lastRecv == "done") EventBus.Emit("supply_arrived", "{\"reason\":\"" + HttpServerSystem.JsonEscPublic(GiveJob.RecvReason) + "\",\"asked\":\"" + HttpServerSystem.JsonEscPublic(asked)
				+ "\",\"asked_age_s\":" + (asked.Length > 0 ? askAge / 1000 : -1) + "}");
		}
	}

	// 任务结束时(TaskWatcher 的 task_done)按原因自动要:"缺 xxx"、out_of_material:rope/platform/stone
	// 【只认"缺"后面那段】(11-27 第五天 克 P0-1:撒旦打赢的原因"打赢了;…;这场捡到:地狱之剑×1、飞翔之魂×32、羽毛×1;…"
	// 以前整句 Parse,抠出"名字×数量"就 Ask,鱼按"克缺货"把自己刚捡的地狱之剑和 32 个飞翔之魂送了过来,这张单还一直挂着)。
	// 现在:原因里有"缺"才解析,而且只解析每个"缺"后面到 ;。换行 或括号外逗号为止的那一段(RopeLadder"缺 绳xN(…)"、
	// 建场地/盖房"缺 平台x298(有107块,…)、木材x40"照旧认得);没有"缺"只看 out_of_material:xxx。
	// 其余 failed/done 的原因不再整句扫(战利品、坐标、"宽 2 高 1"这类都不会被当成缺货,见 ItemUseCoordinator 597 行的老坑)
	public static void OnTaskDone(string task, string outcome, string reason)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || task is "give" or "receive") return;
		outcome ??= ""; reason ??= "";
		var items = Parse(LackSegments(reason));
		if (items.Count == 0 && outcome.StartsWith("out_of_material:"))
		{
			string what = outcome.Substring("out_of_material:".Length);
			int type = what == "rope" ? ItemID.Rope : what == "platform" ? ItemID.WoodPlatform : what == "stone" ? ItemID.StoneBlock : 0;
			if (type > 0) items.Add((type, what == "rope" ? 200 : 300));
		}
		if (items.Count > 0) Ask(items, $"{task} {outcome}");
	}

	// 把原因里每个"缺"后面那一段拼起来(11-27,见 OnTaskDone)。一段到 ; ； 。 换行 | 为止,括号外的 , ， 也算结束;
	// 括号里的(有107块,木头能合80)不切。"缺少""缺口"这类后面没有"名字x数量",Parse 自然抠不出东西
	internal static string LackSegments(string reason)
	{
		if (string.IsNullOrEmpty(reason) || reason.IndexOf('缺') < 0) return "";
		var sb = new StringBuilder();
		int i = 0;
		while ((i = reason.IndexOf('缺', i)) >= 0)
		{
			int depth = 0, j = i + 1;
			for (; j < reason.Length; j++)
			{
				char c = reason[j];
				if (c is '(' or '（') depth++;
				else if (c is ')' or '）') { if (depth > 0) depth--; }
				else if (c is ';' or '；' or '。' or '\n' or '\r' or '|') break;
				else if (depth == 0 && c is ',' or '，') break;
			}
			sb.Append(reason, i + 1, j - i - 1).Append('、');
			i = j;
		}
		return sb.ToString();
	}

	internal static bool Handles(string path) => path is "/need";

	internal static (int Status, string Body) Dispatch(string path, string payload)
	{
		var items = new List<(int type, int count)>();
		string why = "agent 要的";
		try
		{
			using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
			var o = doc.RootElement;
			if (o.TryGetProperty("text", out var tv) && tv.ValueKind == JsonValueKind.String) items = Parse(tv.GetString());
			if (o.TryGetProperty("items", out var iv) && iv.ValueKind == JsonValueKind.Array)
				foreach (var e in iv.EnumerateArray())
				{
					string nm = e.TryGetProperty("item", out var n) ? (n.ValueKind == JsonValueKind.Number ? n.GetRawText() : n.GetString()) : "";
					int c = e.TryGetProperty("count", out var cv) && cv.ValueKind == JsonValueKind.Number ? cv.GetInt32() : 1;
					int t = Resolve(nm ?? "");
					if (t > 0 && c > 0) items.Add((t, c));
				}
			if (o.TryGetProperty("why", out var wv) && wv.ValueKind == JsonValueKind.String) why = wv.GetString();
		}
		catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }
		if (items.Count == 0) return Day2Http.Fail("bad_params", 400, "POST /need {\"items\":[{\"item\":\"木材\",\"count\":40}]} 或 {\"text\":\"缺 木材x40、平台x100\"}");
		_lastSig = "";   // agent 主动要的不受 60 秒去重
		string bag0 = LastBagPull; int pulls0 = _pulls;
		bool ok = HttpServerSystem.OnMain(() => Ask(items, why), out string sent, timeoutMs: 2500);
		if (!ok) return Day2Http.Fail("game_busy", 503);
		string fromBag = _pulls != pulls0 ? LastBagPull : "";
		if (sent.Length == 0 && fromBag.Length == 0) return Day2Http.Fail("not_sent", 409, "单人游戏或清单是空的");
		return Day2Http.Ok(new { ok = true, from_void_bag = fromBag, asked = sent, note = fromBag.Length > 0 ? "袋子里的正在取出,做完有 task_done task=void_bag" : "" });
	}
}
