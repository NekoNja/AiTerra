using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
	// 场地技能表(11-27,见 Jev/Fight/FieldSkills.cs、docs/fix1127/FIELD_SKILLS.md)。打架时随时调,下一帧生效,按角色存档
	//   /field_skills {}                                   只看:每把启用没、在不在身上、上次放是几帧前、下一把轮到谁
	//                 {"on":false|true}                    总开关
	//                 {"gap":300} / {"gap_sec":5}          总间隔(所有场地技能共用,60~36000 帧)
	//                 {"disable":"彩虹枪"} {"enable":..}    停用/启用(启用不在表里的会加到最后);都可以给数组
	//                 {"add":"猩红魔杖","to":2}             加进表(to 第几位,1 起,不给放最后);{"remove":"雨云魔杖"} 移出
	//                 {"move":"爬藤怪法杖","to":1}          挪位置;{"order":["彩虹枪","雨云魔杖"]} 按给的先后排,没列的接在后面
	//                 {"item":"彩虹枪","min_gap":600}       这一把自己的最短间隔(帧,min_gap_sec 按秒),0 = 只看总间隔
	//                 {"reset":true}                       回默认(四把全开、300 帧)
	//   一次可以给好几项,按 reset→on→gap→remove→add→enable/disable→move→order→min_gap 的顺序在同一帧里改完;
	//   有一项不认识(名字认不出、不是场地技能武器、to 不对)就整个不改,回 ok:false 和原因
	internal static class FieldSkillsHttp
	{
		public static bool Handles(string path) => path is "/field_skills";

		static readonly JsonSerializerOptions J = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			JsonElement o;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				o = doc.RootElement.Clone();
			}
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
			if (o.ValueKind != JsonValueKind.Object) return (400, JsonSerializer.Serialize(new { ok = false, error = "bad_request: 要一个 JSON 对象" }, J));
			// 整个改动在主线程一次做完(帧与帧之间,不在战斗那一帧中间)
			return HttpServerSystem.OnMain(() => Route(o), out var r) ? r : (503, JsonSerializer.Serialize(new { ok = false, error = "game_busy" }, J));
		}

		static bool? Bool(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
		static long? Int(JsonElement o, string k) => o.TryGetProperty(k, out var v) && HttpParams.TryInt(v, out long n) ? n : null;
		static double? Num(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : o.TryGetProperty(k, out v) && v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : null;

		// 一项或一组物品(名字/id)
		static List<JsonElement> Items(JsonElement o, string k)
		{
			var l = new List<JsonElement>();
			if (!o.TryGetProperty(k, out var v)) return l;
			if (v.ValueKind == JsonValueKind.Array) l.AddRange(v.EnumerateArray());
			else l.Add(v);
			return l;
		}

		static string Raw(JsonElement e) => HttpParams.AsText(e) ?? e.GetRawText();

		// 认物品 + 必须是有已知放法的场地技能
		static bool ResolveSkill(JsonElement e, out int type, out string err)
		{
			type = HttpParams.ItemId(e);
			err = null;
			if (type <= 0) { err = $"unknown_item: 认不出「{Raw(e)}」"; return false; }
			if (FieldSkills.KindOf(type) == null)
			{
				string known = string.Join(";", FieldSkills.Kinds.Select(k => k.Zh + "(" + string.Join("、", k.Items.Select(Lang.GetItemNameValue)) + ")"));
				err = $"not_field_skill: {Lang.GetItemNameValue(type)} 没有已知的场地放法,不能当场地技能。现在认的:{known}。别的武器要先在 FieldSkills.Kinds 里登记放法";
				return false;
			}
			return true;
		}

		static (int, string) Route(JsonElement o)
		{
			var p = Main.LocalPlayer;
			FieldSkills.EnsureBound(p);
			FieldSkills.Reload();   // 主播手改过文件就先读进来,在它上面改
			var c = FieldSkills.Current.Clone();
			var changed = new List<string>();
			string err = null;

			if (Bool(o, "reset") == true)
			{
				var d = new FieldSkills.FieldCfg();
				d.List = FieldSkills.Kinds.SelectMany(k => k.Items).Select(t => new FieldSkills.Entry { Type = t }).ToList();
				c = d;
				changed.Add("回默认");
			}
			if (Bool(o, "on") is bool on && on != c.On) { c.On = on; changed.Add(on ? "总开关开" : "总开关关"); }
			long? gap = Int(o, "gap");
			if (gap == null && Num(o, "gap_sec") is double gs) gap = (long)Math.Round(gs * 60);
			if (gap is long g)
			{
				int gi = (int)Math.Clamp(g, FieldSkills.MinGapTicks, FieldSkills.MaxGapTicks);
				changed.Add($"总间隔 {c.Gap}→{gi} 帧" + (gi != g ? $"(给的 {g} 超出 {FieldSkills.MinGapTicks}~{FieldSkills.MaxGapTicks},按 {gi})" : ""));
				c.Gap = gi;
			}

			foreach (var e in Items(o, "remove"))
			{
				int t = HttpParams.ItemId(e);
				if (t <= 0) { err ??= $"unknown_item: 认不出「{Raw(e)}」"; continue; }
				int i = c.IndexOf(t);
				if (i < 0) { changed.Add($"{Lang.GetItemNameValue(t)} 本来就不在表里"); continue; }
				c.List.RemoveAt(i);
				changed.Add($"移出 {Lang.GetItemNameValue(t)}");
			}

			var addTo = Int(o, "to");
			bool moving = o.TryGetProperty("move", out _);
			foreach (var e in Items(o, "add"))
			{
				if (!ResolveSkill(e, out int t, out string why)) { err ??= why; continue; }
				int i = c.IndexOf(t);
				var en = i >= 0 ? c.List[i] : new FieldSkills.Entry { Type = t };
				if (i >= 0) c.List.RemoveAt(i);
				en.Enabled = true;
				// 给了 to 就放那;没给:已经在表里的原地启用,新的放最后
				int at = !moving && addTo is long to ? (int)Math.Clamp(to - 1, 0, c.List.Count) : i >= 0 ? Math.Min(i, c.List.Count) : c.List.Count;
				c.List.Insert(at, en);
				changed.Add(i >= 0 ? $"{Lang.GetItemNameValue(t)} 已在表里,启用、排第{at + 1}" : $"加入 {Lang.GetItemNameValue(t)} 排第{at + 1}");
			}

			foreach (var (key, val) in new[] { ("enable", true), ("disable", false) })
				foreach (var e in Items(o, key))
				{
					if (!ResolveSkill(e, out int t, out string why)) { err ??= why; continue; }
					int i = c.IndexOf(t);
					if (i < 0)
					{
						if (!val) { changed.Add($"{Lang.GetItemNameValue(t)} 不在表里,本来就不放"); continue; }
						c.List.Add(new FieldSkills.Entry { Type = t });
						changed.Add($"{Lang.GetItemNameValue(t)} 不在表里,加到最后并启用");
						continue;
					}
					if (c.List[i].Enabled != val) { c.List[i].Enabled = val; changed.Add((val ? "启用 " : "停用 ") + Lang.GetItemNameValue(t)); }
				}

			if (o.TryGetProperty("move", out var mv))
			{
				int t = HttpParams.ItemId(mv);
				int i = t > 0 ? c.IndexOf(t) : -1;
				if (t <= 0) err ??= $"unknown_item: 认不出「{Raw(mv)}」";
				else if (i < 0) err ??= $"not_in_list: {Lang.GetItemNameValue(t)} 不在表里,先 add";
				else if (addTo is not long to) err ??= "no_to: move 要给 to(第几位,1 起)";
				else
				{
					var en = c.List[i];
					c.List.RemoveAt(i);
					int at = (int)Math.Clamp(to - 1, 0, c.List.Count);
					c.List.Insert(at, en);
					changed.Add($"{Lang.GetItemNameValue(t)} 挪到第{at + 1}");
				}
			}

			if (o.TryGetProperty("order", out var ord))
			{
				if (ord.ValueKind != JsonValueKind.Array) err ??= "bad_order: order 要一个数组";
				else
				{
					var front = new List<FieldSkills.Entry>();
					foreach (var e in ord.EnumerateArray())
					{
						int t = HttpParams.ItemId(e);
						int i = t > 0 ? c.IndexOf(t) : -1;
						if (t <= 0) { err ??= $"unknown_item: 认不出「{Raw(e)}」"; continue; }
						if (i < 0) { err ??= $"not_in_list: {Lang.GetItemNameValue(t)} 不在表里,先 add"; continue; }
						front.Add(c.List[i]);
						c.List.RemoveAt(i);
					}
					c.List.InsertRange(0, front);
					changed.Add("顺序改成 " + string.Join(" → ", c.List.Select(e => Lang.GetItemNameValue(e.Type))));
				}
			}

			long? mg = Int(o, "min_gap");
			if (mg == null && Num(o, "min_gap_sec") is double ms) mg = (long)Math.Round(ms * 60);
			if (mg is long m)
			{
				if (!o.TryGetProperty("item", out var ie)) err ??= "no_item: min_gap 要和 item 一起给(哪一把)";
				else
				{
					int t = HttpParams.ItemId(ie);
					int i = t > 0 ? c.IndexOf(t) : -1;
					if (t <= 0) err ??= $"unknown_item: 认不出「{Raw(ie)}」";
					else if (i < 0) err ??= $"not_in_list: {Lang.GetItemNameValue(t)} 不在表里,先 add";
					else
					{
						int mi = (int)Math.Clamp(m, 0, FieldSkills.MaxGapTicks);
						changed.Add($"{Lang.GetItemNameValue(t)} 自己的最短间隔 {c.List[i].MinGap}→{mi} 帧");
						c.List[i].MinGap = mi;
					}
				}
			}

			if (err != null)
				return (400, JsonSerializer.Serialize(new { ok = false, error = err, note = "这次一项都没改", status = FieldSkills.Status(p) }, J));
			if (changed.Count > 0) FieldSkills.Commit(c, string.Join(";", changed));
			return (200, JsonSerializer.Serialize(new { changed, status = FieldSkills.Status(p) }, J));
		}
	}
}
