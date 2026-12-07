using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;

namespace AiTerra;

// 【任务板:谁都能接手】(11-12 主播:"不管是平台还是造房子,任意 agent 都可以在任意时候接手")。
// 能接手靠两件已有的事:工地和直通车井口存在服务器上、两边同步(WorldSync);建造器不记进度、每步看地图还差什么。
// 所以 A 做到一半停了(死了、掉线、换去干别的),B 发同一个续建指令就从地图上接着做。
// GET /jobs 列出所有没做完的共享工作:是什么、在哪、谁正在做、接手发什么;再附上队友现在缺什么(Supply)。
internal static class Jobs
{
	internal static bool Handles(string path) => path is "/jobs";

	static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

	internal static (int Status, string Body) Dispatch(string path, string payload)
	{
		bool ok = HttpServerSystem.OnMain(Build, out string body, timeoutMs: 2500);
		return ok ? (200, body) : Day2Http.Fail("game_busy", 503);
	}

	static string Build()
	{
		var p = Main.LocalPlayer;
		if (Main.gameMenu || p == null || !p.active) return "{\"error\":\"no_player\"}";
		int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
		var rows = new List<string>();

		// 场地:没建完的战斗平台/大战斗平台/刷怪场/宝石农场
		foreach (var b in Arena.Sites().Where(b => !b.Finished))
		{
			var who = TeamStatus.MatesOnSite(b.X, b.Y);
			if (Arena.IsRunning && Arena.Current == b) who.Add("我" + (Arena.Help ? "(帮忙)" : Arena.Part != 0 ? $"({Arena.PartName})" : ""));
			string take = who.Count == 0 ? $"/arena_build {{\"x\":{b.X},\"y\":{b.Y}}}(整座接着建)"
				: $"/arena_build {{\"x\":{b.X},\"y\":{b.Y},\"part\":\"help\"}}(帮在建的人),或 part=left/right 分半";
			rows.Add(Row("arena", Arena.Name(b), b.X, b.Y, px, py, who, take));
		}

		// 房子:按蓝图盖、还没盖完的
		foreach (var b in Blueprints.Of(Blueprints.House).Where(b => !b.Finished))
		{
			var who = TeamStatus.MatesDoing("house_plan").Concat(TeamStatus.MatesDoing("build_house")).Distinct().ToList();
			if (HousePlan.IsRunning) who.Add("我");
			rows.Add(Row("house", "房子", b.StandX, b.StandY, px, py, who, $"/build_house {{\"x\":{b.X},\"y\":{b.Y}}}(按蓝图接着盖)"));
		}

		// 地狱直通车:井口在,还没到地狱(绳底看得到的部分)
		var shaft = Poi.Find(Hellevator.PoiName);
		// 12-03:已经通到地狱的井(绳底下面是桥/平台/开阔地狱)不是没做完的活,不列(有人正在挖/帮挖时照列)
		bool through = shaft != null && !Hellevator.IsRunning && !HellAssist.IsRunning && TeamStatus.MatesDoing("hellevator").Count == 0
			&& Hellevator.SavedThrough(out _, out _, out _);
		if (shaft != null && !through)
		{
			var who = TeamStatus.MatesDoing("hellevator");
			if (Hellevator.IsRunning && !HellAssist.IsRunning) who.Add("我");
			if (HellAssist.IsRunning) who.Add("我(帮挖)");
			string take = who.Count == 0 ? "/hellevator {}(走回井口接着挖)" : "/hellevator {\"help\":true}(挂在绳上帮挖)";
			rows.Add(Row("hellevator", "地狱直通车", shaft.X, shaft.Y, px, py, who, take));
		}

		var sb = new StringBuilder("{\"jobs\":[");
		sb.Append(string.Join(",", rows));
		sb.Append("],\"my_ask\":\"").Append(Esc(Supply.LastAsk)).Append("\",\"note\":\"接手就发 take 里的指令;建造器按地图接着做,前面的人做到哪都行\"}");
		return sb.ToString();
	}

	static string Row(string kind, string name, int x, int y, int px, int py, List<string> who, string take) =>
		"{\"kind\":\"" + kind + "\",\"name\":\"" + Esc(name) + "\",\"at\":[" + x + "," + y + "],\"dist\":" + (System.Math.Abs(x - px) + System.Math.Abs(y - py))
		+ ",\"working\":[" + string.Join(",", who.Select(w => "\"" + Esc(w) + "\"")) + "],\"take\":\"" + Esc(take) + "\"}";
}
