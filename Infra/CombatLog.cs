using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;

namespace AiTerra
{
	// 【战斗有没有动人】。DeepSeek 看到人不在原地、导航慢了,分不清是自己走的还是打架被带走的。
	// 每帧看一眼:自动战斗在不在挥、走位(Dodge)在不在躲、导航有没有为打怪停下、PvP 在不在打。
	// 一场从开打记到收手,结束时带开打和收手的脚下格、最远离开几格。
	// 两个出口,内容一样:
	//   /combat_log {"since":序号}  只拿 since 之后的新条目,next 给下次用,能一直轮询
	//   events/combat.log           纯文本追加,人 tail 着看
	public static class CombatLog
	{
		public sealed record Entry(long Seq, uint Tick, string Kind, string Text, int X, int Y);

		const int Keep = 500;
		// 这么久没有任何战斗信号才算这场打完。挥一下的间隙、换目标的空档不算收手
		const int QuietTicks = 45;
		// 离开打的位置这么多格以上才算"被带走了"
		const int MovedCells = 2;

		static readonly object _lock = new();
		static readonly Queue<Entry> _ring = new();
		static long _seq;

		// 一场的状态,只在主线程读写
		static bool _on, _paused, _dodging;
		static uint _since;
		static int _sx, _sy, _hp0, _maxAway, _quiet, _target = -1;
		static string _why = "";
		// 这一场里脚下格一共挪了多少,按这一帧谁在管走位分开记:导航在走 / 战斗走位(Dodge、导航让路) / 都没管(掉落、被撞)。
		// 只看起点终点分不出来:赶路时顺手打一下,人照样往前走了好几格
		static int _lastX, _lastY, _byNav, _byFight, _byOther;

		static (int x, int y) Feet(Player p) => (ActExecutor.OriginCx(p), ActExecutor.OriginCy(p));

		// 别的地方插一条:回城结果之类
		public static void Note(string kind, string text)
		{
			var p = Main.LocalPlayer;
			var (x, y) = p != null && p.active ? Feet(p) : (0, 0);
			Add(kind, text, x, y);
		}

		static void Add(string kind, string text, int x, int y)
		{
			lock (_lock)
			{
				_ring.Enqueue(new Entry(++_seq, Main.GameUpdateCount, kind, text, x, y));
				while (_ring.Count > Keep) _ring.Dequeue();
			}
			EventLog.W(Ev.Combat, $"{kind} ({x},{y}) {text}");
		}

		// 每帧在 SetControls 里调,排在 Combat/Dodge 之后
		public static void Tick(Player p)
		{
			if (p == null || !p.active) return;
			if (p.dead) { if (_on) End(p, "死了"); return; }

			bool swinging = Combat.HoldsHand;
			bool dodging = Dodge.InFight;
			bool paused = Nav.Game.NavRunner.FightPaused;
			bool engaged = swinging || dodging || paused;
			var (x, y) = Feet(p);

			if (!_on)
			{
				if (!engaged) return;
				_on = true;
				_since = Main.GameUpdateCount;
				_sx = x; _sy = y; _hp0 = p.statLife;
				_maxAway = 0; _quiet = 0; _target = -1;
				_paused = _dodging = false;
				_lastX = x; _lastY = y; _byNav = _byFight = _byOther = 0;
				_why = string.Join("+", new[] { swinging ? "挥" : null, dodging ? "走位" : null, paused ? "导航让路" : null }.Where(s => s != null));
				Add("start", $"开打({_why}) 血{p.statLife}/{p.statLifeMax} 导航{(Nav.Game.NavRunner.IsActive ? "在跑" : "没跑")}", x, y);
			}

			_maxAway = System.Math.Max(_maxAway, System.Math.Max(System.Math.Abs(x - _sx), System.Math.Abs(y - _sy)));
			int step = System.Math.Abs(x - _lastX) + System.Math.Abs(y - _lastY);
			_lastX = x; _lastY = y;
			if (AutomationPriority.NavigationActive) _byNav += step;
			else if (dodging || paused) _byFight += step;
			else _byOther += step;

			int target = Combat.Target;
			if (target >= 0 && target != _target && Main.npc[target].active)
			{
				_target = target;
				var npc = Main.npc[target];
				int dist = (int)(Microsoft.Xna.Framework.Vector2.Distance(npc.Center, p.Center) / 16f);
				Add("target", $"打 {npc.TypeName} 离{dist}格 在({(int)(npc.Center.X / 16f)},{(int)(npc.Center.Y / 16f)})", x, y);
			}
			if (paused != _paused)
			{
				_paused = paused;
				Add(paused ? "nav_pause" : "nav_resume", paused ? "导航停下让给战斗" : $"导航接着走,这期间离开打处最远{_maxAway}格", x, y);
			}
			if (dodging != _dodging)
			{
				_dodging = dodging;
				Add(dodging ? "dodge_on" : "dodge_off", dodging ? "走位开始接管移动" : "走位放手", x, y);
			}

			if (engaged) { _quiet = 0; return; }
			if (++_quiet >= QuietTicks) End(p, "");
		}

		static void End(Player p, string why)
		{
			var (x, y) = Feet(p);
			float secs = (Main.GameUpdateCount - _since) / 60f;
			int away = System.Math.Max(System.Math.Abs(x - _sx), System.Math.Abs(y - _sy));
			bool moved = System.Math.Max(away, _maxAway) >= MovedCells;
			Add("end", $"收手{(why.Length > 0 ? "(" + why + ")" : "")} 用时{secs:0.0}秒 从({_sx},{_sy})到({x},{y}) 位移{x - _sx},{y - _sy} 最远{_maxAway}格"
				+ $" {(moved ? "有位移" : "没挪")} 挪动归属:导航{_byNav}格 战斗走位{_byFight}格 其他{_byOther}格 血{_hp0}→{p.statLife}", x, y);
			_on = false;
			_target = -1;
		}

		// 现在这一场的样子。没在打时 fighting=false
		static string StateJson()
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return "{\"fighting\":false}";
			var (x, y) = Feet(p);
			if (!_on) return $"{{\"fighting\":false,\"pos\":[{x},{y}]}}";
			int away = System.Math.Max(System.Math.Abs(x - _sx), System.Math.Abs(y - _sy));
			string target = _target >= 0 && Main.npc[_target].active ? Main.npc[_target].TypeName : "";
			return new StringBuilder("{\"fighting\":true")
				.Append(",\"since_tick\":").Append(_since)
				.Append(",\"seconds\":").Append(((Main.GameUpdateCount - _since) / 60f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
				.Append(",\"start\":[").Append(_sx).Append(',').Append(_sy).Append(']')
				.Append(",\"pos\":[").Append(x).Append(',').Append(y).Append(']')
				.Append(",\"away\":").Append(away)
				.Append(",\"max_away\":").Append(_maxAway)
				.Append(",\"moved_by_nav\":").Append(_byNav)
				.Append(",\"moved_by_fight\":").Append(_byFight)
				.Append(",\"moved_other\":").Append(_byOther)
				.Append(",\"swinging\":").Append(Combat.HoldsHand ? "true" : "false")
				.Append(",\"dodging\":").Append(Dodge.InFight ? "true" : "false")
				.Append(",\"nav_paused\":").Append(Nav.Game.NavRunner.FightPaused ? "true" : "false")
				.Append(",\"target\":\"").Append(HttpServerSystem.JsonEscPublic(target)).Append("\"}").ToString();
		}

		// since=0 给最近 limit 条;since=上次的 next 只给新的
		public static string Json(long since, int limit)
		{
			List<Entry> rows;
			long next;
			lock (_lock)
			{
				rows = since > 0 ? _ring.Where(e => e.Seq > since).Take(limit).ToList() : _ring.Skip(System.Math.Max(0, _ring.Count - limit)).ToList();
				next = rows.Count > 0 ? rows[^1].Seq : System.Math.Max(since, _seq);
			}
			var sb = new StringBuilder("{\"ok\":true,\"next\":").Append(next)
				.Append(",\"tick\":").Append(Main.GameUpdateCount)
				.Append(",\"state\":").Append(StateJson())
				.Append(",\"entries\":[");
			for (int i = 0; i < rows.Count; i++)
			{
				var e = rows[i];
				if (i > 0) sb.Append(',');
				sb.Append("{\"seq\":").Append(e.Seq).Append(",\"tick\":").Append(e.Tick)
				  .Append(",\"kind\":\"").Append(e.Kind).Append("\",\"pos\":[").Append(e.X).Append(',').Append(e.Y)
				  .Append("],\"text\":\"").Append(HttpServerSystem.JsonEscPublic(e.Text)).Append("\"}");
			}
			return sb.Append("]}").ToString();
		}
	}
}
