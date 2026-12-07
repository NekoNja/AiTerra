using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Terraria;

namespace AiTerra
{
	// 【狩猎优先级】(11-26 主播追加:"定点狩猎要有刷怪优先级,比如想要蜘蛛牙")。普通/地下/定点狩猎都能用:
	//   /hunt {"want_items":["蜘蛛牙"]}       从游戏自带的掉落表(Main.ItemDropsDB,和图鉴同一份)反查哪些怪掉,范围内有就先打,没有再打别的
	//   /hunt {"priority_npcs":["黑隐士",...]} 直接给怪的先后,排前面的先打;两个都给时 priority_npcs 在前、want_items 反查出来的接在后面
	//   /hunt {"want_only":true}             只打这些怪(= target_npcs 设成优先表里的所有怪);false 取消
	//   "want_items":"off" / "priority_npcs":"off" 清掉
	// 优先级只改"挑谁当目标":
	//   - 分数里每高一档减 PriorityTierCells 格(远大于刷怪框),所以范围内只要有高档的就先挑它;同一档里还是按距离;
	//   - 范围照旧:刷怪框、定点狩猎的软边界/硬边界、拉黑、挖不过去的照样筛掉,高优先级的也不准追出硬边界;
	//   - 安全照旧:追高档怪的路上,战斗打的是低档怪时,只有怪贴身(Dodge.FoeClose)或刚挨了打(SafetyHurtTicks 内)才停下先处理,
	//     不然边走边打(Combat 照样朝最近的开火),不为了低档小怪停,也不为了追高档的硬挨打。
	// 掉落反查用 includeGlobalDrops:false(只看这种怪自己的掉落规则);查不到的物品(没有怪专门掉,比如全局掉落、只能合成的)报在 want_unresolved
	public static partial class HuntMode
	{
		const float PriorityTierCells = 1000f;
		const int SafetyHurtTicks = 120;
		// 种类 → (档位 0 = 最高, 来源说明)
		static readonly Dictionary<int, (int rank, string from)> _prio = new();
		static int _prioRanks;
		static readonly List<string> _prioNpcNames = new();
		static readonly List<(int item, string name, List<(int npc, float rate)> by)> _want = new();
		static readonly Dictionary<int, int> _wantHave0 = new();
		static readonly List<string> _wantUnresolved = new();
		static bool _wantOnly;
		static readonly Dictionary<int, int> _killsByType = new();
		static uint _prioSince;

		public static bool PriorityOn => _prio.Count > 0;

		// 0 = 不在优先表;越大越优先
		static int PriorityLevel(NPC n)
		{
			if (n == null || !_prio.TryGetValue(n.type, out var r)) return 0;
			return _prioRanks - r.rank;
		}
		static float PriorityScore(NPC n) => -PriorityTierCells * PriorityLevel(n);

		// 【同一只连着去不了/卡住,拉黑加倍】(11-26 实测按墙那轮:中心旁一只黑隐士寻路连着 6 次"8 秒没挪动",
		// 每次只拉黑 5 秒,优先级又最高,人在 75 格外反复去追它,5 分钟只打 16 只)。5 → 10 → 20 → 40 → 80 秒;这只死了/换了只就清零
		static readonly Dictionary<int, (int type, int count)> _failBy = new();
		static int RepeatFailBanTicks(int who)
		{
			if (who < 0 || who >= Main.maxNPCs) return 0;
			int type = Main.npc[who].type;
			int c = _failBy.TryGetValue(who, out var f) && f.type == type ? f.count + 1 : 1;
			_failBy[who] = (type, c);
			int ticks = 300 << System.Math.Min(c - 1, 4);
			if (c >= 2) DiagLog.Write($"[hunt] {Main.npc[who].TypeName} 连着第 {c} 次去不了/卡住,拉黑 {ticks / 60} 秒");
			return ticks;
		}

		// 顺手清场(有优先表时不在表里的)只追人身边 CleanupCells 格里的:远的让它自己走过来(Combat 看得见就打)
		const int CleanupCells = 40;
		static bool CleanupNear(NPC n)
		{
			var p = Main.LocalPlayer;
			return p == null || !p.active || Microsoft.Xna.Framework.Vector2.Distance(p.Center, n.Center) <= CleanupCells * 16f;
		}

		static void NoteKill(int type)
		{
			_killsByType.TryGetValue(type, out int k);
			_killsByType[type] = k + 1;
		}

		// 这个物品哪些怪掉(掉落表实时读)
		static List<(int npc, float rate)> DroppersOf(int item)
		{
			var res = new List<(int, float)>();
			int count = Terraria.ModLoader.NPCLoader.NPCCount;
			var list = new List<Terraria.GameContent.ItemDropRules.DropRateInfo>();
			for (int t = 1; t < count; t++)
			{
				list.Clear();
				try
				{
					foreach (var rule in Main.ItemDropsDB.GetRulesForNPCID(t, false))
						rule.ReportDroprates(list, new Terraria.GameContent.ItemDropRules.DropRateInfoChainFeed(1f));
				}
				catch { continue; }
				// 同一样东西常有好几条规则(普通/专家各一条、带条件的),图鉴是分开列的;这里取最大那条当"每只掉的概率"(11-26 实测黑隐士两条加起来报 140%)
				float rate = 0f;
				foreach (var d in list) if (d.itemId == item) rate = System.MathF.Max(rate, d.dropRate);
				if (rate > 0f) res.Add((t, rate));
			}
			return res;
		}

		// 【暗影之魂/光明之魂是环境全局掉落】(12-05 #18:/hunt want_items:["暗影之魂"] 反查不到,只能手动 /biome_map 找腐化再设锚点)。
		// 原版:困难模式、怪死在洞穴层(rockLayer 以下,见 11-19 魂要洞穴层)的腐化/猩红(暗影之魂)或神圣(光明之魂),任何怪都可能掉,
		// 不在哪只怪自己的掉落表里。这里不当优先怪,回包说清去哪刷:群系地图上离人最近的几处洞穴层腐化/猩红/神圣,带 /hunt 锚点写法
		static string GlobalSoulHint(int id, Player p)
		{
			uint want; string what;
			if (id == Terraria.ID.ItemID.SoulofNight) { want = (uint)(global::AiTerra.Terrain.Biome.Corrupt | global::AiTerra.Terrain.Biome.Crimson); what = "洞穴层的腐化或猩红"; }
			else if (id == Terraria.ID.ItemID.SoulofLight) { want = (uint)global::AiTerra.Terrain.Biome.Hallow; what = "洞穴层的神圣"; }
			else return null;
			string where = "";
			try
			{
				var from = p != null && p.active ? new Microsoft.Xna.Framework.Point((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f)) : new Microsoft.Xna.Framework.Point(Main.spawnTileX, Main.spawnTileY);
				var pts = global::AiTerra.Terrain.BiomeMap.FindWhere(b => (b & want) != 0 && (b & (uint)global::AiTerra.Terrain.Biome.Rock) != 0, from, max: 3, spread: 60);
				if (pts.Count > 0)
					where = ";群系地图上最近的:" + string.Join("、", pts.Select(q => $"({q.X},{q.Y}) 离人 {(int)System.Math.Sqrt((double)(q.X - from.X) * (q.X - from.X) + (double)(q.Y - from.Y) * (q.Y - from.Y))} 格"))
						+ $"。去那里 /hunt {{\"mode\":\"anchor\",\"center\":[{pts[0].X},{pts[0].Y}]}} 就行";
				else where = ";群系地图上没找到(/biome_map 看一下,或者等自动群系算完)";
			}
			catch { }
			return $"全局掉落,不归哪只怪:{(Main.hardMode ? "" : "要困难模式,")}在{what}(洞穴层,rockLayer 以下)打死任何怪都可能掉,不用挑怪" + where;
		}

		// names:物品名/id;null = 不改,空/"off" = 清掉。返回 null = 好了,否则错误(认不出的名字)
		public static string SetWantItems(IList<string> names, Player p)
		{
			if (names == null) return null;
			var parsed = new List<(int item, string name)>();
			if (!(names.Count == 0 || names.Count == 1 && (names[0] ?? "").Trim().ToLowerInvariant() is "" or "off" or "none"))
				foreach (var raw in names)
				{
					string q = (raw ?? "").Trim();
					if (q.Length == 0) continue;
					int id = int.TryParse(q, out int tid) ? tid : System.Math.Max(0, HttpServerSystem.ResolveItemNamePublic(q));
					if (id <= 0) return "unknown_item(" + q + ")";
					parsed.Add((id, Lang.GetItemNameValue(id)));
				}
			_want.Clear(); _wantHave0.Clear(); _wantUnresolved.Clear();
			foreach (var (id, name) in parsed)
			{
				var by = DroppersOf(id);
				if (by.Count == 0) { _wantUnresolved.Add($"{name}({id}):" + (GlobalSoulHint(id, p) ?? "掉落表里没有怪专门掉它(可能是全局掉落/合成/宝箱)")); continue; }
				_want.Add((id, name, by));
				_wantHave0[id] = p != null && p.active ? CountHave(p, id) : 0;
			}
			RebuildPriority();
			DiagLog.Write($"[hunt] 想要的掉落:{(_want.Count == 0 ? "无" : string.Join(";", _want.Select(w => w.name + "←" + string.Join("、", w.by.Select(b => $"{Lang.GetNPCNameValue(b.npc)}[{b.npc}] {b.rate * 100f:0.##}%")))))}"
				+ (_wantUnresolved.Count > 0 ? ";查不到:" + string.Join(";", _wantUnresolved) : ""));
			return null;
		}

		// names:怪名/id,排前面的先打;null = 不改,空/"off" = 清掉
		public static string SetPriorityNpcs(IList<string> names)
		{
			if (names == null) return null;
			var keep = new List<string>();
			if (!(names.Count == 0 || names.Count == 1 && (names[0] ?? "").Trim().ToLowerInvariant() is "" or "off" or "none"))
				foreach (var raw in names)
				{
					string q = (raw ?? "").Trim();
					if (q.Length == 0) continue;
					if (ResolveNpcTypes(q).Count == 0) return "unknown_npc(" + q + ")";
					keep.Add(q);
				}
			_prioNpcNames.Clear(); _prioNpcNames.AddRange(keep);
			RebuildPriority();
			return null;
		}

		// 先全部认一遍名字,有一个认不出就整条请求不生效(返回错误)
		public static string ValidateNames(IList<string> targetNpcs, IList<string> prioNpcs, IList<string> wantItems)
		{
			static bool Off(IList<string> l) => l.Count == 0 || l.Count == 1 && (l[0] ?? "").Trim().ToLowerInvariant() is "" or "off" or "none" or "all" or "不限";
			foreach (var l in new[] { targetNpcs, prioNpcs })
				if (l != null && !Off(l))
					foreach (var q in l) { string s = (q ?? "").Trim(); if (s.Length > 0 && ResolveNpcTypes(s).Count == 0) return "unknown_npc(" + s + ")"; }
			if (wantItems != null && !Off(wantItems))
				foreach (var q in wantItems)
				{
					string s = (q ?? "").Trim();
					if (s.Length > 0 && !int.TryParse(s, out _) && HttpServerSystem.ResolveItemNamePublic(s) <= 0) return "unknown_item(" + s + ")";
				}
			return null;
		}

		public static void SetWantOnly(bool on) { _wantOnly = on; RebuildPriority(); }

		static void RebuildPriority()
		{
			_prio.Clear();
			int rank = 0;
			foreach (var q in _prioNpcNames)
			{
				bool any = false;
				foreach (int t in ResolveNpcTypes(q)) if (!_prio.ContainsKey(t)) { _prio[t] = (rank, "priority_npcs:" + q); any = true; }
				if (any) rank++;
			}
			if (_want.Count > 0)
			{
				bool any = false;
				foreach (var w in _want)
					foreach (var b in w.by)
						if (!_prio.ContainsKey(b.npc)) { _prio[b.npc] = (rank, $"want_items:{w.name}({b.rate * 100f:0.##}%)"); any = true; }
				if (any) rank++;
			}
			_prioRanks = rank;
			_prioSince = Main.GameUpdateCount;
			_killsByType.Clear();
			// 只打这些:和 target_npcs 共用一个过滤
			if (_wantOnly && _prio.Count > 0)
			{
				_onlyTypes = new HashSet<int>(_prio.Keys);
				_onlyLabel = "优先表里的 " + string.Join(",", _prio.Keys.Select(k => Lang.GetNPCNameValue(k) + "[" + k + "]"));
			}
			else if (_onlyLabel.StartsWith("优先表里的")) { _onlyTypes = null; _onlyLabel = ""; }
			if (_prio.Count > 0) DiagLog.Write($"[hunt] 优先级 {_prioRanks} 档:{string.Join(" ", _prio.OrderBy(kv => kv.Value.rank).Select(kv => $"{kv.Value.rank}:{Lang.GetNPCNameValue(kv.Key)}[{kv.Key}]"))}{(_wantOnly ? ",只打这些" : ",没有时打别的")}");
		}

		// 和 SetOnly 一样的名字解析:先找完全同名(中文显示名/英文内部名),没有再找包含的
		static List<int> ResolveNpcTypes(string q)
		{
			var hit = new List<int>();
			int count = Terraria.ModLoader.NPCLoader.NPCCount;
			if (int.TryParse(q, out int id)) { if (id > 0 && id < count) hit.Add(id); return hit; }
			for (int t = 1; t < count; t++)
			{
				string zh = Lang.GetNPCNameValue(t) ?? "";
				string en = Terraria.ID.NPCID.Search.TryGetName(t, out string e) ? e : "";
				if (zh == q || string.Equals(en, q, System.StringComparison.OrdinalIgnoreCase)) hit.Add(t);
			}
			if (hit.Count == 0)
				for (int t = 1; t < count; t++)
				{
					string zh = Lang.GetNPCNameValue(t) ?? "";
					string en = Terraria.ID.NPCID.Search.TryGetName(t, out string e) ? e : "";
					if (zh.Length > 0 && zh.Contains(q) || en.Length > 0 && en.IndexOf(q, System.StringComparison.OrdinalIgnoreCase) >= 0) hit.Add(t);
				}
			return hit;
		}

		// 追高档怪的路上:战斗打的是更低档的,只有贴身或刚挨打才停下(见文件头)
		static bool PriorityChaseKeepGoing(Player p, int combatTarget)
		{
			if (!PriorityOn || !_ourNav || _patrolling || _target < 0 || combatTarget == _target) return false;
			if (!Hostile(Main.npc[_target]) || PriorityLevel(Main.npc[_target]) <= 0) return false;
			if (combatTarget >= 0 && PriorityLevel(Main.npc[combatTarget]) >= PriorityLevel(Main.npc[_target])) return false;
			if (Dodge.FoeClose(p)) return false;
			if (Combat.LastHurtTick != 0 && Main.GameUpdateCount - Combat.LastHurtTick < SafetyHurtTicks) return false;
			return true;
		}

		static string PriorityJson()
		{
			var p = Main.LocalPlayer;
			string esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
			float min = System.MathF.Max(1f / 60f, (Main.GameUpdateCount - _prioSince) / 3600f);
			string tgt = "null";
			if (_target >= 0 && _target < Main.maxNPCs && Main.npc[_target].active)
			{
				var n = Main.npc[_target];
				tgt = _prio.TryGetValue(n.type, out var r)
					? $"{{\"npc\":\"{esc(n.TypeName)}\",\"type\":{n.type},\"rank\":{r.rank},\"from\":\"{esc(r.from)}\"}}"
					: $"{{\"npc\":\"{esc(n.TypeName)}\",\"type\":{n.type},\"rank\":null,\"from\":\"不在优先表(顺手清场)\"}}";
			}
			var wants = _want.Select(w =>
			{
				int have = p != null && p.active ? CountHave(p, w.item) : 0;
				int h0 = _wantHave0.TryGetValue(w.item, out int v) ? v : 0;
				int kills = w.by.Sum(b => _killsByType.TryGetValue(b.npc, out int k) ? k : 0);
				return $"{{\"item\":{w.item},\"name\":\"{esc(w.name)}\",\"have\":{have},\"have_at_start\":{h0},\"gained\":{have - h0},\"per_min\":{((have - h0) / min).ToString("0.00", CultureInfo.InvariantCulture)}"
					+ $",\"droppers\":[{string.Join(",", w.by.Select(b => $"{{\"npc\":\"{esc(Lang.GetNPCNameValue(b.npc))}\",\"type\":{b.npc},\"rate\":{b.rate.ToString("0.####", CultureInfo.InvariantCulture)},\"kills\":{(_killsByType.TryGetValue(b.npc, out int k2) ? k2 : 0)}}}"))}],\"dropper_kills\":{kills}}}";
			});
			string kills = string.Join(",", _killsByType.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"\"{esc(Lang.GetNPCNameValue(kv.Key))}[{kv.Key}]\":{kv.Value}"));
			return $"{{\"on\":{(PriorityOn ? "true" : "false")},\"only\":{(_wantOnly ? "true" : "false")},\"minutes\":{min.ToString("0.0", CultureInfo.InvariantCulture)},\"ranks\":{_prioRanks}"
				+ $",\"table\":[{string.Join(",", _prio.OrderBy(kv => kv.Value.rank).Select(kv => $"{{\"rank\":{kv.Value.rank},\"npc\":\"{esc(Lang.GetNPCNameValue(kv.Key))}\",\"type\":{kv.Key},\"from\":\"{esc(kv.Value.from)}\"}}"))}]"
				+ $",\"target\":{tgt},\"want\":[{string.Join(",", wants)}],\"want_unresolved\":[{string.Join(",", _wantUnresolved.Select(s => "\"" + esc(s) + "\""))}],\"kills_by_type\":{{{kills}}}}}";
		}
	}
}
