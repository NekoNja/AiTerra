using System.Globalization;
using System.Text;
using Terraria;

namespace AiTerra
{
	// 从平台上往下穿,落到实心地面(或指定行)为止。房顶下到地基用这个。
	// 原版里站在平台上按住下就会立刻穿过去(fallThrough = controlDown),一路按住每层平台都穿。
	// 结束只看落地这件事,不数帧:重力、药水不同,掉多久都对。
	public static class DropDown
	{
		const int MaxFrames = 240;
		const int Ground = int.MaxValue;   // 不给停止行 = 一直掉到砖上

		static bool _falling;
		static int _ticks, _fromRow, _stopRow = Ground;

		public static string Reason = "";
		public static bool IsRunning => _falling;
		// idle running done timeout stopped
		public static string Outcome = "idle";

		public static bool Start(out string why) => Start(Ground, out why);

		// stopCy:身体行到这一行就停。爬过头一格时只要退一格,再往下穿又得重爬
		public static bool Start(int stopCy, out string why)
		{
			Player me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;
			(_falling, _ticks, _stopRow) = (true, 0, stopCy);
			_fromRow = ActExecutor.OriginCy(me);
			(Outcome, Reason) = ("running", "");
			string until = stopCy == Ground ? "ground" : stopCy.ToString();
			DiagLog.Write($"[drop] start from cy={_fromRow} stop={until}");
			return true;
		}

		public static void Stop()
		{
			_falling = false;
			Outcome = Outcome == "running" ? "stopped" : Outcome;
		}

		public static void Tick()
		{
			Player me = Main.LocalPlayer;
			if (!_falling) return;
			if (me?.active != true) { Quit("no_player"); return; }
			if (++_ticks > MaxFrames) { Quit("no_platform_or_blocked"); return; }

			string landed = Landed(me);
			if (landed is null)
			{
				// 一直按住:途中每一层平台都要穿过去,不能落在上面
				me.controlDown = true;
				return;
			}
			_falling = false;
			Outcome = "done";
			DiagLog.Write($"[drop] done at cy={ActExecutor.OriginCy(me)}{landed} after {_ticks}f");
		}

		// 落稳了吗。到了停止行算;离开起点后脚下是砖也算(脚下是平台不算,那还得接着穿)。
		// 返回日志后缀,null = 还在掉
		static string Landed(Player me)
		{
			if (me.velocity.Y != 0f) return null;
			int row = ActExecutor.OriginCy(me);
			if (row >= _stopRow) return " (stop row)";
			bool solidUnder = row > _fromRow && Predicates.IsWall(ActExecutor.OriginCx(me), row + 1);
			return solidUnder ? "" : null;
		}

		static void Quit(string why)
		{
			_falling = false;
			Outcome = "timeout";
			Reason = why;
		}

		public static string StatusJson()
		{
			var sb = MotionJson.Head(Outcome, _falling).Str("reason", Reason);
			return MotionJson.Body(sb, Main.LocalPlayer, "on_ground", pl => pl.velocity.Y == 0f);
		}
	}

	// 上下移动这几个原语(柱子/跳上/掉下/绳梯)的 *_status 回包共用的拼法。
	// 字段顺序和数字格式是插件在读的,别改
	internal static class MotionJson
	{
		public static StringBuilder Head(string outcome, bool running)
		{
			var sb = new StringBuilder(160);
			sb.Append('{').Str0("outcome", outcome);
			return sb.Append(",\"running\":").Append(running ? "true" : "false");
		}

		static StringBuilder Key(StringBuilder sb, string key) => sb.Append(",\"").Append(key).Append("\":");

		static StringBuilder Str0(this StringBuilder sb, string key, string val)
			=> sb.Append('"').Append(key).Append("\":\"").Append(val).Append('"');

		public static StringBuilder Str(this StringBuilder sb, string key, string val)
			=> Key(sb, key).Append('"').Append(val).Append('"');

		public static StringBuilder Num(this StringBuilder sb, string key, int val) => Key(sb, key).Append(val);

		public static StringBuilder Cell(this StringBuilder sb, string key, int x, int y)
			=> Key(sb, key).Append('[').Append(x).Append(',').Append(y).Append(']');

		// 有玩家时补上 origin / 一个布尔状态 / vel_y,然后收尾
		public static string Body(StringBuilder sb, Player who, string flagKey, System.Func<Player, bool> flag)
		{
			if (who is not null)
			{
				sb.Cell("origin", ActExecutor.OriginCx(who), ActExecutor.OriginCy(who));
				Key(sb, flagKey).Append(flag(who) ? "true" : "false");
				Key(sb, "vel_y").Append(who.velocity.Y.ToString("0.##", CultureInfo.InvariantCulture));
			}
			sb.Append('}');
			return sb.ToString();
		}
	}
}
