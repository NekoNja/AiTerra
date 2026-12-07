using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;

namespace AiTerra
{
	// 【够不着的目标:逐次加长拉黑】(11-19 联机第五天 二·补5 A,主播:"我每次对你说卡了,多半是寻路出了问题")。
	// 直播 01:53~01:56 /farm 的捡东西对同一个光明之魂 (2247,792) 发了 219 次寻路,每次 0.1 秒 no_route:
	// LootSweep 一趟里"不捡了"只在这一趟有效,站桩 2 秒后又看见地上有魂、又开一趟,人原地不动。鱼的狩猎也是对同几只够不着的怪轮着发。
	// 这里记"哪个目标去不了、为什么、拉黑到什么时候",所有自动发寻路的(捡东西、站桩捡掉落、狩猎、巡逻端点)共用:
	//   - 同一目标第 1 次失败拉黑 30 秒,第 2 次 2 分钟,第 3 次 5 分钟,之后每次 10 分钟(主播:"第一次至少 30 秒,第二次 2 分钟")
	//   - 拉黑期间调用方不再为它发寻路;有别的事做别的,没有就原地打怪
	//   - 拉黑过期后 15 分钟内再失败接着往上加;15 分钟没再失败就忘掉
	//   - /farm_status、/loot_go_status、/hunt 状态里列出"够不着:光明之魂 (2247,792) no_route,拉黑到 xx"
	// 物品按"种类 + 位置(3 格内算同一个)"认:原版捡起/合并会换 Item 对象,魂又是漂着的,按对象认会被绕过去
	public static class Unreachable
	{
		const string Log = "[unreachable]";
		static readonly int[] Steps = { 30 * 60, 120 * 60, 300 * 60, 600 * 60 };
		const uint ForgetTicks = 15 * 60 * 60;
		const int SameItemCells = 3;

		public sealed class Entry
		{
			public string Kind;      // item / npc / spot
			public int Type;         // 物品/怪的种类(spot 用 0)
			public int Who = -1;     // 怪的 whoAmI(npc 用)
			public int X, Y;         // 格坐标
			public string Label;     // 给人看的名字
			public string Reason;
			public int Strikes;
			public uint Until, LastFail;
			public string Owner;     // 谁拉黑的:loot_go / farm / hunt / patrol
			public bool DigFailed;   // 短挖过也没到(LootSweep 值钱的东西):拉黑到期后再来不再挖
		}

		static readonly List<Entry> _list = new();

		static uint Now => Main.GameUpdateCount;

		static void Prune()
		{
			uint now = Now;
			_list.RemoveAll(e => now >= e.Until && now - e.LastFail > ForgetTicks);
		}

		static Entry FindItem(int type, int x, int y) =>
			_list.FirstOrDefault(e => e.Kind == "item" && e.Type == type && System.Math.Abs(e.X - x) <= SameItemCells && System.Math.Abs(e.Y - y) <= SameItemCells);

		static Entry FindNpc(int who, int type) => _list.FirstOrDefault(e => e.Kind == "npc" && e.Who == who && e.Type == type);

		static Entry FindSpot(int x, int y) => _list.FirstOrDefault(e => e.Kind == "spot" && e.X == x && e.Y == y);

		static Entry Strike(Entry e, string reason, string owner)
		{
			uint now = Now;
			e.Strikes++;
			e.Reason = reason ?? "";
			e.Owner = owner;
			e.LastFail = now;
			e.Until = now + (uint)Steps[System.Math.Min(e.Strikes, Steps.Length) - 1];
			DiagLog.Write($"{Log} 够不着:{e.Label} ({e.X},{e.Y}) {e.Reason} 第{e.Strikes}次,拉黑 {(e.Until - now) / 60} 秒({owner})");
			return e;
		}

		// 寻路失败的原因是不是"目标那儿到不了"(同一处再发一次也一样):拉黑只认这些。起点不合法、死了、被叫停这类不算
		public static bool TargetFault(string code) => code is "no_route" or "map_incomplete" or "budget" or "air_unreachable"
			or "goal_blocked" or "water_blocked" or "no_shore" or "not_supported" or "snapshot_limit";

		// 没路但上一次规划只展开了 1~3 个:人自己被关在小空腔里(去哪儿都一样),不怪目标,不拉黑(11-19 测试狩猎站在 (2214,742) 时)
		public static bool BoxedIn(string code) => code == "no_route" && global::AiTerra.Nav.Game.NavRunner.LastPlanExpanded is >= 1 and <= 3;

		// ---- 物品 ----
		public static Entry NoteItem(Item it, string reason, string owner)
		{
			if (it == null) return null;
			int x = (int)(it.Center.X / 16f), y = (int)(it.Center.Y / 16f);
			Prune();
			var e = FindItem(it.type, x, y);
			if (e == null) { e = new Entry { Kind = "item", Type = it.type, X = x, Y = y }; _list.Add(e); }
			e.X = x; e.Y = y;
			e.Label = it.Name;
			return Strike(e, reason, owner);
		}

		public static bool ItemBlocked(Item it) => it != null && ItemBlocked(it.type, (int)(it.Center.X / 16f), (int)(it.Center.Y / 16f));

		public static bool ItemBlocked(int type, int x, int y)
		{
			var e = FindItem(type, x, y);
			return e != null && Now < e.Until;
		}

		// 这件东西短挖过也到不了
		public static bool ItemDigFailed(Item it) => it != null && FindItem(it.type, (int)(it.Center.X / 16f), (int)(it.Center.Y / 16f)) is { DigFailed: true };

		// 地上这件东西捡到了/没了:清掉它的记录(以后同一处再掉一个从头算)
		public static void ClearItem(int type, int x, int y)
		{
			var e = FindItem(type, x, y);
			if (e != null) _list.Remove(e);
		}

		// ---- 怪 ----
		public static Entry NoteNpc(int who, string reason, string owner)
		{
			if (who < 0 || who >= Main.maxNPCs) return null;
			var n = Main.npc[who];
			Prune();
			var e = FindNpc(who, n.type);
			if (e == null) { e = new Entry { Kind = "npc", Type = n.type, Who = who }; _list.Add(e); }
			e.X = (int)(n.Center.X / 16f); e.Y = (int)(n.Center.Y / 16f);
			e.Label = n.TypeName;
			return Strike(e, reason, owner);
		}

		public static bool NpcBlocked(int who)
		{
			if (who < 0 || who >= Main.maxNPCs) return false;
			var n = Main.npc[who];
			var e = FindNpc(who, n.type);
			if (e == null) return false;
			// 怪死了换成别的怪占了这个格子:记录作废
			if (!n.active) { _list.Remove(e); return false; }
			return Now < e.Until;
		}

		// ---- 地点(巡逻端点这类) ----
		public static Entry NoteSpot(int x, int y, string label, string reason, string owner)
		{
			Prune();
			var e = FindSpot(x, y);
			if (e == null) { e = new Entry { Kind = "spot", X = x, Y = y }; _list.Add(e); }
			e.Label = label;
			return Strike(e, reason, owner);
		}

		public static bool SpotBlocked(int x, int y)
		{
			var e = FindSpot(x, y);
			return e != null && Now < e.Until;
		}

		// 拉黑还剩几秒(没拉黑 0)
		public static int SecondsLeft(Entry e) => e == null || Now >= e.Until ? 0 : (int)((e.Until - Now) / 60);

		// 正在拉黑的(owner 为 null 时全部)
		public static List<Entry> Active(string owner = null, string kind = null)
		{
			uint now = Now;
			return _list.Where(e => now < e.Until && (owner == null || e.Owner == owner) && (kind == null || e.Kind == kind)).ToList();
		}

		// 给人看的一句:够不着:光明之魂 (2247,792) no_route 第2次,还拉黑 95 秒(到 12:34 游戏时间)
		public static string Line(Entry e) =>
			$"够不着:{e.Label} ({e.X},{e.Y}) {e.Reason} 第{e.Strikes}次,还拉黑 {SecondsLeft(e)} 秒";

		public static string Summary(string owner = null, string kind = null)
		{
			var a = Active(owner, kind);
			return a.Count == 0 ? "" : string.Join(";", a.Select(Line));
		}

		// 状态 JSON 里的数组:[{"what":"光明之魂","kind":"item","x":2247,"y":792,"reason":"no_route","strikes":2,"blocked_sec":95,"by":"farm"}]
		public static string Json(string owner = null, string kind = null)
		{
			var sb = new StringBuilder("[");
			bool first = true;
			foreach (var e in Active(owner, kind))
			{
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"what\":\"").Append(HttpServerSystem.JsonEscPublic(e.Label ?? "")).Append('"')
				  .Append(",\"kind\":\"").Append(e.Kind).Append('"')
				  .Append(",\"x\":").Append(e.X).Append(",\"y\":").Append(e.Y)
				  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(e.Reason ?? "")).Append('"')
				  .Append(",\"strikes\":").Append(e.Strikes)
				  .Append(",\"blocked_sec\":").Append(SecondsLeft(e))
				  .Append(",\"by\":\"").Append(e.Owner ?? "").Append("\"}");
			}
			return sb.Append(']').ToString();
		}

		// 调试/手动:清空(/unreachable_clear)
		public static int Clear()
		{
			int n = _list.Count;
			_list.Clear();
			return n;
		}
	}
}
