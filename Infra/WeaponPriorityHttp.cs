using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
	// 武器优先表(11-19,见 Jev/Fight/WeaponPriority.cs、docs/WEAPON_PRIORITY_1119.md)
	//   /weapon_class     {}只看 / {"class":"ranged"} 设自己的职业(远程/近战/悠悠球/魔法/召唤,""=关) / {"player":"名字","class":..} 设别人
	//   /weapon_priority  {}看自己职业的前 15 名 + 哪几把在身上 / {"class":"ranged","all":true} 看整张表
	//                     {"move":"神圣连弩","to":1,"class":"ranged"} 挪位置(不给 class 用自己的职业) / {"on":false} 总开关
	//                     {"hotbar_keep":3} / {"reload":true} 重读文件(其实每次调这两个接口都会看文件改没改) / {"apply":true} 现在就换快捷栏(打架模式,可挤杂物格)
	//   /weapon_catalog   测试用:全部原版武器分类写到 AiTerraLogs/weapon_catalog.json
	internal static class WeaponPriorityHttp
	{
		public static bool Handles(string path) => path is "/weapon_class" or "/weapon_priority" or "/weapon_catalog";

		static readonly JsonSerializerOptions J = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, J));
		static (int, string) Fail(string why, int status = 400) => (status, JsonSerializer.Serialize(new { ok = false, error = why }, J));

		static (int Status, string Body) Game(Func<(int Status, string Body)> work, int ms = 3000) =>
			HttpServerSystem.OnMain(work, out var result, timeoutMs: ms) ? result : Fail("game_busy", 503);

		static string Text(JsonElement o, string k) => o.TryGetProperty(k, out var v) ? HttpParams.AsText(v) : null;
		static bool? Bool(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
		static long? Int(JsonElement o, string k) => o.TryGetProperty(k, out var v) && HttpParams.TryInt(v, out long n) ? n : null;

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement.Clone();
				if (o.ValueKind != JsonValueKind.Object) return Fail("bad_request");
				if (path == "/weapon_catalog") return Game(() => (200, WeaponPriority.DumpCatalog()), 10000);
				if (path == "/weapon_class") return Game(() => ClassRoute(o));
				return Game(() => PriorityRoute(o));
			}
			catch (Exception e) { return Fail("bad_request: " + e.Message); }
		}

		static (int, string) ClassRoute(JsonElement o)
		{
			var p = Main.LocalPlayer;
			WeaponPriority.EnsureLoaded(force: true);   // 主播手改过文件就在这里重读(只看一次修改时间)
			string who = Text(o, "player") ?? p.name;
			string raw = Text(o, "class");
			if (raw != null)
			{
				string c = WeaponPriority.Norm(raw);
				if (c.Length == 0 && raw.Trim().Length > 0 && raw.Trim() != "off" && raw.Trim() != "none") return Fail("unknown_class: 用 melee/yoyo/ranged/magic/summon 或 近战/悠悠球/远程/魔法/召唤,\"\" 关掉");
				WeaponPriority.SetClass(who, c);
			}
			return Ok(Status(p, who));
		}

		static object Status(Player p, string who = null)
		{
			who ??= p.name;
			string c = WeaponPriority.Players.TryGetValue(who, out var cc) ? cc : "";
			return new
			{
				ok = true,
				player = who,
				@class = c,
				class_zh = c.Length > 0 ? WeaponPriority.ClassZh[c] : "没设(按老规则:打得到的里每帧伤害最高)",
				on = WeaponPriority.Enabled,
				active = who == p.name && WeaponPriority.Active(p),
				hotbar_keep = WeaponPriority.HotbarKeep,
				players = WeaponPriority.Players,
				file = WeaponPriority.FilePath,
				load_error = WeaponPriority.LoadError,
				last_swap = WeaponPriority.LastSwap,
				bag_scans = WeaponPriority.Scans,
				summon_last = SummonUse.Last,
				// 场上自己的召唤物(只在调接口时数一遍,看召唤表有没有起作用)
				minions = Main.projectile.Where(pr => pr.active && pr.owner == p.whoAmI && pr.minion).GroupBy(pr => Lang.GetProjectileName(pr.type).Value).ToDictionary(g => g.Key, g => g.Count()),
				last_pick = WeaponRotation.LastNote,
				weapon_only = WeaponRotation.OnlyItem,
			};
		}

		static (int, string) PriorityRoute(JsonElement o)
		{
			var p = Main.LocalPlayer;
			WeaponPriority.EnsureLoaded(force: true);   // 主播手改过文件就在这里重读(只看一次修改时间);reload 也是这个
			if (Bool(o, "on") is bool on) { WeaponPriority.Enabled = on; WeaponPriority.MarkPending(); }
			if (Int(o, "hotbar_keep") is long hk) { WeaponPriority.HotbarKeep = (int)Math.Clamp(hk, 1, 8); WeaponPriority.Save(); }
			string cls = WeaponPriority.Norm(Text(o, "class") ?? "");
			if (cls.Length == 0) cls = WeaponPriority.ClassOf(p);
			string mv = Text(o, "move");
			if (mv != null)
			{
				if (cls.Length == 0) return Fail("no_class: 给 class,或者先 /weapon_class 设自己的职业");
				int type = HttpServerSystem.ResolveItemNamePublic(mv);
				if (type <= 0) return Fail("unknown_item: " + mv);
				int to = (int)(Int(o, "to") ?? 1);
				if (!WeaponPriority.Move(cls, type, to, out string why)) return Fail(why);
			}
			if (Bool(o, "apply") == true) { WeaponPriority.MarkPending(); WeaponPriority.KeepInHotbar(p, combat: true); }

			// 身上有哪些(背包 0~49 + 快捷栏),按排名
			var have = new Dictionary<int, List<int>>();
			for (int i = 0; i < 50; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir) continue;
				if (!have.TryGetValue(it.type, out var l)) have[it.type] = l = new List<int>();
				l.Add(i);
			}
			bool all = Bool(o, "all") == true;
			var list = cls.Length > 0 ? WeaponPriority.ListOf(cls) : new List<(int rank, int type, string entry)>();
			var shown = (all ? list : list.Where(e => e.rank > 0).Take(15)).Select(e => new
			{
				rank = e.rank,
				entry = e.entry,
				id = e.type,
				slots = e.type > 0 && have.TryGetValue(e.type, out var s) ? s : null,
			}).ToList();
			var mine = list.Where(e => e.type > 0 && have.ContainsKey(e.type)).Select(e => new
			{
				rank = e.rank,
				name = Lang.GetItemNameValue(e.type),
				slots = have[e.type],
				hotbar = have[e.type].Any(s => s < 10),
			}).ToList();
			var unresolved = list.Where(e => e.type <= 0 && !WeaponPriority.IsHeader(e.entry)).Select(e => e.entry).ToList();
			var hotbar = Enumerable.Range(0, 10).Select(i => p.inventory[i]).Select((it, i) => it == null || it.IsAir ? $"{i}:空" : $"{i}:{it.Name}" + (cls.Length > 0 && WeaponPriority.RankIn(cls, it.type) is int r && r != int.MaxValue ? $"(第{r + 1})" : "")).ToList();
			return Ok(new { status = Status(p), list_class = cls, count = list.Count(e => e.rank > 0), hotbar, owned = mine, list = shown, unresolved });
		}
	}
}
