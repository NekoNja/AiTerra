using System;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra;

// 【两个人一起挖地狱直通车】帮手:POST /hellevator {"help":true}
// 11-24 主播:"帮挖主要是有bug,可不可以把帮挖和正常挖设置成一样,就是帮挖也会放绳子引水,以及放置火把和物块。"
// 以前这里是一套单独的逻辑:挂在绳底只挖下面几行的格,不放绳、不浇岩浆、不插火把、不补井壁,
// 寻路/抓绳都自己写,一被战斗或汇合顶掉就收工(一趟只帮挖十几格)。
// 现在帮手跑的就是主挖那一套:Hellevator 走回同一口井(兴趣点"地狱直通车")→ RopeDown 挂上绳、顺绳下到绳底续挖,
// 接绳、浇岩浆、排水、插火把、补井壁、换气、掉出绳外走回去、井底搭台子全一样。
// 两个人在同一口井里:玩家之间不挡;谁先把格子挖掉/把绳接上算谁的(RopeDown 每一下都按地图判,队友挖掉的格算挖成、
// 队友接上的绳顺着往下数)。帮手清两侧那几行时从下往上、先右后左,和挖井的人错开(见 RopeDown.Helper)。
// 这里只管:开工前的检查(井口、绳)、把 Hellevator 的结果报成 hell_help 的任务结果。
public class HellAssist : ModSystem
{
	public static string Outcome = "idle";   // idle running done failed stopped lava need_water_bucket
	public static string Reason = "";
	public static bool IsRunning => Outcome == "running";

	static int _col, _mouth, _goal, _bottom;
	static uint _t0;

	public override void OnWorldUnload() { Outcome = "idle"; Hellevator.Helper = false; }

	static bool Rope(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile
		&& (Main.tileRope[Main.tile[x, y].TileType] || TileID.Sets.Platforms[Main.tile[x, y].TileType]);

	// 绳底:从井口往下数,1~2 格断口跨过去
	static int RopeBottom()
	{
		int y = _mouth;
		while (!Rope(_col, y) && y < _mouth + 3) y++;
		if (!Rope(_col, y)) return -1;
		while (true)
		{
			if (Rope(_col, y + 1)) { y++; continue; }
			if (Rope(_col, y + 2) && !Predicates.IsSolid(_col, y + 1)) { y += 2; continue; }
			if (Rope(_col, y + 3) && !Predicates.IsSolid(_col, y + 1) && !Predicates.IsSolid(_col, y + 2)) { y += 3; continue; }
			return y;
		}
	}

	static int Ropes(Player p)
	{
		int n = 0;
		foreach (var it in p.inventory)
			if (it != null && !it.IsAir && it.type == ItemID.Rope) n += it.stack;
		return n;
	}

	public static bool Start(out string why, int goalRow = -1)
	{
		why = "";
		var p = Main.LocalPlayer;
		if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
		var shaft = Poi.Find(Hellevator.PoiName);
		if (shaft == null) { why = "还没有地狱直通车(兴趣点里没有井口),先让一个人 /hellevator 开挖"; return false; }
		if (Hellevator.IsRunning) { why = IsRunning ? "已经在帮挖了" : "自己正在挖直通车,帮手是给另一个人用的"; return false; }
		_col = shaft.X; _mouth = shaft.Y;
		_bottom = RopeBottom();
		if (_bottom < 0) { why = $"井口 ({_col},{_mouth}) 下面没有绳,等挖井的人先挂上绳"; return false; }
		// 帮挖也接绳(和正常挖一样),身上一根都没有就开不了工:找队友要,说清楚
		if (Ropes(p) <= 0)
		{
			string asked = "";
			try { asked = Supply.Ask(new System.Collections.Generic.List<(int, int)> { (ItemID.Rope, 200) }, "帮挖直通车要接绳"); } catch { }
			why = "no_rope:帮挖和正常挖一样要接绳,身上一根绳都没有" + (string.IsNullOrEmpty(asked) ? "" : $"(已向队友要:{asked})") + ",买/做了绳再发";
			return false;
		}
		if (!Hellevator.Start(_col, goalRow, out string info, asHelper: true))
		{
			why = "hellevator_" + info;
			return false;
		}
		_goal = Hellevator.GoalRow;
		_t0 = Main.GameUpdateCount;
		Outcome = "running"; Reason = "";
		DiagLog.Write($"[hell_help] 帮挖直通车(跑主挖那一套) 列{_col} 井口{_mouth} 绳底{_bottom} 目标{_goal} 身上绳 {Ropes(p)}");
		return true;
	}

	public static void Stop(string why)
	{
		if (!IsRunning) return;
		if (Hellevator.IsRunning) Hellevator.Stop();
		Finish("stopped", why);
	}

	static void Finish(string outcome, string reason)
	{
		Outcome = outcome; Reason = reason;
		// Hellevator.Helper 不在这里清:清了 TaskWatcher 的 hellevator 那一行会把这次的结果再报一遍。
		// 下一次正常 /hellevator 开工时 Hellevator.Start 自己清(见 Hellevator.Helper)
		DiagLog.Write($"[hell_help] {outcome} {reason} 用时 {(Main.GameUpdateCount - _t0) / 60} 秒");
	}

	// 帮挖时挂在井里:就是 RopeDown 的挂绳判定(走位让出来,见 AutomationPriority.HoldsFooting)
	public static bool Hanging => IsRunning && RopeDown.Hanging;

	public override void PostUpdateEverything()
	{
		if (!IsRunning) return;
		if (Hellevator.IsRunning) return;
		// Hellevator 收工了(到底/卡住/岩浆/死了/叫停):原样报成帮挖的结果
		string o = Hellevator.Outcome;
		Finish(o is "idle" or "travel" or "digging" ? "stopped" : o, Hellevator.Reason ?? "");
	}

	public static string StatusJson()
	{
		var p = Main.LocalPlayer;
		return "{\"outcome\":\"" + Outcome + "\",\"running\":" + (IsRunning ? "true" : "false") + ",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason)
			+ "\",\"col\":" + _col + ",\"mouth\":" + _mouth + ",\"rope_bottom\":" + (IsRunning ? Math.Max(_bottom, RopeBottom()) : _bottom) + ",\"goal\":" + _goal
			+ ",\"same_as_main_dig\":true,\"hanging\":" + (Hanging ? "true" : "false")
			+ ",\"ropes\":" + (p == null ? 0 : Ropes(p))
			// 12-02 鱼 7:开工前身上一个桶都没有,已先向队友要的桶;挖到岩浆没桶会挂在绳上等(outcome 跟着 Hellevator 是 running)
			+ (Hellevator.PreAsk.Length > 0 ? ",\"water_asked\":\"" + HttpServerSystem.JsonEscPublic(Hellevator.PreAsk) + "\"" : "")
			+ (Hellevator.HoldsRope ? ",\"waiting_water\":true" : "") + "}";
	}
}
