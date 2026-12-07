using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【物品名模糊匹配】(12-04 #45:「流星子弹」回 item_not_found,正名「流星弹」,只有英文 Meteor Shot 才查到)。
	// 只在 HttpServerSystem.ResolveItemName 的精确匹配(内部名、显示名、合成表、模组物品、别名、护甲部位)全失败后才走,三步,每步「唯一命中才用」:
	//   1. 去掉常见字再比:空格/标点、「的」「之」,「子弹」→「弹」、「箭矢」→「箭」(流星子弹→流星弹、永夜之刃→永夜刃)
	//   2. 包含关系:原名(至少 3 个字)是某个物品名的一段、物品名最多多 2 个字(凤凰爆破→凤凰爆破枪),或者原名比某个物品名只多 1 个字(铁镐子→铁镐)
	//   3. 编辑距离:中文 4 字起差 1 个字、8 字起差 2 个;英文内部名 5 个字母起差 1、9 个起差 2
	// 哪一步对上多个(去重后显示名不同)就停,不猜,回 -1;调用方用 CandidatesJson 把候选(名字+id)回给 agent 自己挑
	public static class ItemFuzzy
	{
		sealed class Entry { public int Id; public string Name, Core, Internal; }

		static List<Entry> _pool;
		static string _poolCulture;
		static readonly object _lock = new();

		const int MaxCandidates = 6;

		// 归一化:小写、去空白和标点、去「的」「之」、子弹→弹、箭矢→箭
		public static string Core(string s)
		{
			if (string.IsNullOrEmpty(s)) return "";
			var sb = new StringBuilder(s.Length);
			foreach (char c in s.ToLowerInvariant())
			{
				if (char.IsWhiteSpace(c) || c is '·' or '-' or '_' or '\'' or '’' or '「' or '」' or '"' or '“' or '”' or '.' or '。' or '、' or '的' or '之') continue;
				sb.Append(c);
			}
			return sb.Replace("子弹", "弹").Replace("箭矢", "箭").ToString();
		}

		static bool Ascii(string s) { foreach (char c in s) if (c > 127) return false; return true; }

		static List<Entry> Pool()
		{
			string culture = Terraria.Localization.Language.ActiveCulture?.Name ?? "";
			lock (_lock)
			{
				if (_pool != null && _poolCulture == culture && _pool.Count > 0) return _pool;
				var list = new List<Entry>();
				for (int t = 1; t < ItemLoader.ItemCount; t++)
				{
					if (t < ItemID.Count && ItemID.Sets.Deprecated[t]) continue;
					string nm = Lang.GetItemNameValue(t) ?? "";
					string inm = t < ItemID.Count ? (ItemID.Search.TryGetName(t, out string n) ? n : "") : ItemLoader.GetItem(t)?.Name ?? "";
					if (nm.Length == 0 && inm.Length == 0) continue;
					list.Add(new Entry { Id = t, Name = nm, Core = Core(nm), Internal = Core(inm) });
				}
				_pool = list; _poolCulture = culture;
				return _pool;
			}
		}

		// 按显示名去重(同名的几个 id 取最小的,和精确匹配「先对上的」一个口径)
		static List<Entry> Groups(IEnumerable<Entry> hits) =>
			hits.GroupBy(e => e.Name.Length > 0 ? e.Name : "#" + e.Internal).Select(g => g.OrderBy(e => e.Id).First()).ToList();

		static int Threshold(string a, string b)
		{
			int l = Math.Max(a.Length, b.Length);
			if (Ascii(a) && Ascii(b)) return l >= 9 ? 2 : l >= 5 ? 1 : 0;
			// 12-04 实测:「恶魔之廉」去掉「之」只剩 3 个字,原来 4 字起才比,候选里连恶魔之镰都没有。3 字起差 1 字;
			// 3 字的名字差一字的邻居多(恶魔弓/恶魔眼/恶魔镰),多个就只给候选,不会乱认
			return l >= 8 ? 2 : l >= 3 ? 1 : 0;
		}

		static int Lev(string a, string b, int cap)
		{
			if (Math.Abs(a.Length - b.Length) > cap) return cap + 1;
			var prev = new int[b.Length + 1];
			var cur = new int[b.Length + 1];
			for (int j = 0; j <= b.Length; j++) prev[j] = j;
			for (int i = 1; i <= a.Length; i++)
			{
				cur[0] = i;
				int rowMin = cur[0];
				for (int j = 1; j <= b.Length; j++)
				{
					int cost = a[i - 1] == b[j - 1] ? 0 : 1;
					cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
					if (cur[j] < rowMin) rowMin = cur[j];
				}
				if (rowMin > cap) return cap + 1;
				(prev, cur) = (cur, prev);
			}
			return prev[b.Length];
		}

		// 唯一命中返回 id;对不上或对上多个返回 -1(cands 是候选,最多 MaxCandidates 个,唯一命中时就是那一个)
		public static int Resolve(string raw, out List<(int id, string name)> cands)
		{
			cands = new List<(int, string)>();
			string q = Core(raw);
			if (q.Length == 0) return -1;
			var pool = Pool();
			bool qa = Ascii(q);

			// 1. 去掉常见字后一样
			var g = Groups(pool.Where(e => e.Core == q || e.Internal.Length > 0 && e.Internal == q));
			if (g.Count > 0) return Pick(g, cands, raw, "去常见字");

			// 2. 包含关系。中文:原名 ≥2 字是物品名的一段,或原名比物品名只多 1 字;英文内部名:原名 ≥5 个字母才比
			var loose = new List<(Entry e, int diff)>();
			foreach (var e in pool)
			{
				if (!qa && q.Length >= 2 && e.Core.Contains(q, StringComparison.Ordinal)) loose.Add((e, e.Core.Length - q.Length));
				else if (!qa && e.Core.Length >= 2 && q.Length - e.Core.Length == 1 && q.Contains(e.Core, StringComparison.Ordinal)) loose.Add((e, 1));
				else if (qa && q.Length >= 5 && e.Internal.Contains(q, StringComparison.Ordinal)) loose.Add((e, e.Internal.Length - q.Length));
			}
			if (loose.Count > 0)
			{
				g = Groups(loose.OrderBy(h => h.diff).Select(h => h.e));
				// 唯一、原名至少 3 个字、只差一两个字才用;两个字的原名(「星座」「凤凰」)或差太多只给候选
				int lim = qa ? 4 : 2;
				if (g.Count == 1 && (qa || q.Length >= 3) && loose.Where(h => h.e.Name == g[0].Name).Min(h => h.diff) <= lim) return Pick(g, cands, raw, "包含");
				Fill(cands, g);
				return -1;
			}

			// 3. 编辑距离
			var near = new List<(Entry e, int d)>();
			foreach (var e in pool)
			{
				string other = qa ? e.Internal : e.Core;
				if (other.Length == 0) continue;
				int th = Threshold(q, other);
				if (th <= 0) continue;
				int d = Lev(q, other, th);
				if (d <= th) near.Add((e, d));
			}
			if (near.Count > 0)
			{
				// 阈值内所有的(不只最近的)去重后只剩一个才用:「钢镐」离铁镐、铜镐、银镐…都差 1 个字,不猜
				g = Groups(near.OrderBy(h => h.d).Select(h => h.e));
				if (g.Count == 1) return Pick(g, cands, raw, "编辑距离");
				Fill(cands, g);
				return -1;
			}

			// 4. 都对不上:按共同的两字片段/单字给几个像的(只当候选,不自动用)
			var scored = new List<(Entry e, int s)>();
			foreach (var e in pool)
			{
				string other = qa ? e.Internal : e.Core;
				if (other.Length == 0) continue;
				int s = 0;
				for (int i = 0; i + 2 <= q.Length; i++) if (other.Contains(q.Substring(i, 2), StringComparison.Ordinal)) s += 10;
				if (!qa) foreach (char c in q.Distinct()) if (other.IndexOf(c) >= 0) s += 1;
				if (s >= (qa ? 20 : 2)) scored.Add((e, s));
			}
			Fill(cands, Groups(scored.OrderByDescending(h => h.s).ThenBy(h => h.e.Name.Length).Select(h => h.e)));
			return -1;
		}

		static int Pick(List<Entry> g, List<(int id, string name)> cands, string raw, string how)
		{
			Fill(cands, g);
			if (g.Count != 1) return -1;
			DiagLog.Write($"[item] 「{raw}」精确没对上,按{how}认成 {g[0].Name}({g[0].Id})");
			return g[0].Id;
		}

		static void Fill(List<(int id, string name)> cands, List<Entry> g)
		{
			foreach (var e in g.Take(MaxCandidates)) cands.Add((e.Id, e.Name.Length > 0 ? e.Name : e.Internal));
		}

		// 给 item_not_found / unknown_item 回包用:[{"name":"流星弹","id":234,"internal":"MeteorShot"},...]
		public static string CandidatesJson(string raw)
		{
			try
			{
				Resolve(raw, out var cands);
				return "[" + string.Join(",", cands.Select(c => "{\"name\":\"" + HttpServerSystem.JsonEscPublic(c.name) + "\",\"id\":" + c.id
					+ ",\"internal\":\"" + HttpServerSystem.JsonEscPublic(c.id < ItemID.Count ? (ItemID.Search.TryGetName(c.id, out string n) ? n : "") : ItemLoader.GetItem(c.id)?.Name ?? "") + "\"}")) + "]";
			}
			catch (Exception e) { DiagLog.Write("[item] 候选算失败:" + e.Message); return "[]"; }
		}
	}
}
