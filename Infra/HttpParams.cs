using System;
using System.Globalization;
using System.Text.Json;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【HTTP 参数统一解析】(11-18 联机第四天 bug,鱼报)。
	// tb_mine_item 偶发 "item must be an integer":传的是数字,重发又好。两个 agent 发参数时同一个数一会儿是 4988、
	// 一会儿是 "4988"、偶尔是 4988.0(LLM 生成 JSON 不稳定);各路由各自解析,口径不一:
	//   - Day3Http.Number 只认 JSON 整数(字符串 "4988"、4988.0 都抛 "must be an integer")
	//   - Day3Http.Text 只认字符串,/summon、/shimmer 给数字 4988 反而抛 "must be a string"
	//   - HttpServerSystem.BodyInt 用正则只抠裸数字,"4988" 读成没给
	// 统一成:数字、数字字符串、整数值的浮点、物品名(中英文显示名、内部名、模组名/内部名)都接受。
	// 注:报错原文 `"item" must be an integer` 的格式出自 DSH harness 的 JSON Schema 校验(插件里 item 声明成 integer,
	// 模型偶尔发成字符串就在 harness 那层被拒,没到游戏)。这里先让游戏这边什么都认;插件那边要另改参数类型。
	internal static class HttpParams
	{
		// 整数:JSON 数字(含 123.0 这种整数值浮点)、数字字符串("123"、" 123 "、"123.0")。认不出返回 false
		public static bool TryInt(JsonElement e, out long v)
		{
			v = 0;
			switch (e.ValueKind)
			{
				case JsonValueKind.Number:
					if (e.TryGetInt64(out v)) return true;
					return e.TryGetDouble(out double d) && Integral(d, out v);
				case JsonValueKind.String:
					return TryIntText(e.GetString(), out v);
				default:
					return false;
			}
		}

		// 文本里的整数:"123"、" 123 "、"123.0"。名字之类返回 false
		public static bool TryIntText(string s, out long v)
		{
			v = 0;
			s = (s ?? "").Trim();
			if (s.Length == 0) return false;
			if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return true;
			return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double ds) && Integral(ds, out v);
		}

		static bool Integral(double d, out long v)
		{
			v = 0;
			if (double.IsNaN(d) || double.IsInfinity(d) || Math.Abs(d) > 9e15) return false;
			double r = Math.Round(d);
			if (Math.Abs(d - r) > 1e-6) return false;
			v = (long)r;
			return true;
		}

		// 文本:字符串原样(去首尾空白);数字转成文本(整数值写成 "4988",不带 .0);true/false 转成 "true"/"false";null 当空串。
		// 对象/数组认不出返回 null
		public static string AsText(JsonElement e)
		{
			switch (e.ValueKind)
			{
				case JsonValueKind.String: return (e.GetString() ?? "").Trim();
				case JsonValueKind.Number: return TryInt(e, out long n) ? n.ToString(CultureInfo.InvariantCulture) : e.GetRawText();
				case JsonValueKind.True: return "true";
				case JsonValueKind.False: return "false";
				case JsonValueKind.Null: return "";
				default: return null;
			}
		}

		// 物品:数字 / 数字字符串 / 名字 → 物品 id。没给或空串返回 0,认不出返回 -1。
		// 名字走 HttpServerSystem.ResolveItemName(内部名、合成表里的名字、当前语言显示名、模组物品都认)
		public static int ItemId(JsonElement e)
		{
			if (e.ValueKind == JsonValueKind.Null) return 0;
			if (TryInt(e, out long n)) return n > 0 && n < ItemLoader.ItemCount ? (int)n : -1;
			if (e.ValueKind != JsonValueKind.String) return -1;
			string s = (e.GetString() ?? "").Trim();
			if (s.Length == 0) return 0;
			int id = HttpServerSystem.ResolveItemNamePublic(s);
			return id > 0 ? id : -1;
		}

		public static int ItemId(JsonElement obj, string key) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var e) ? ItemId(e) : 0;

		// 给用正则抠参数的老路由(HttpServerSystem 那一大串)用:整段 payload 解析一遍,只看顶层 key。
		// payload 不是合法 JSON 返回 null / 0,调用方照旧走自己的正则
		public static int? PayloadInt(string payload, string key)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(key, out var e)) return null;
				return TryInt(e, out long v) && v >= int.MinValue && v <= int.MaxValue ? (int)v : null;
			}
			catch (JsonException) { return null; }
		}

		// 物品参数(老路由用):没给 0,认不出 -1;raw 是原样的文本(报错时回给调用方)
		public static int PayloadItem(string payload, string key, out string raw)
		{
			raw = "";
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(key, out var e)) return 0;
				raw = AsText(e) ?? e.GetRawText();
				return ItemId(e);
			}
			catch (JsonException) { return 0; }
		}

		// 【bad_json 要说清楚坏在哪】(11-19 联机第五天 克 bug 12:/loot_go 的 items 回 bad_json,克以为是 \uXXXX 转义不认。
		// 查下来服务器的 System.Text.Json 认 \uXXXX(实测转义版本没出过错);真凶是克写的 .ps1 是无 BOM 的 UTF-8、里面直接写了中文,
		// Windows PowerShell 5.1 按 GBK 读,中文变乱码还吃掉了后面的引号,发出去的 JSON 本身就是坏的)。
		// 以前只回一个 "bad_json",看不出是哪一位坏了、为什么坏。现在带上解析器的原话(第几行第几个字节)和请求体开头,
		// 请求体里有非 ASCII 字符时再提醒 PS5.1 那个坑
		public static (int Status, string Body) BadJson(JsonException e, string payload)
		{
			payload ??= "";
			string head = payload.Length > 160 ? payload.Substring(0, 160) + "…" : payload;
			bool nonAscii = false;
			foreach (char c in payload) if (c > 127) { nonAscii = true; break; }
			string detail = e.Message + " | 请求体开头:" + head
				+ (nonAscii ? " | 请求体里有非 ASCII 字符:Windows PowerShell 5.1 按 GBK 读无 BOM 的 .ps1,中文会读坏、吃掉引号;中文写成 \\uXXXX 转义(服务器认)或存成 UTF-8 带 BOM" : "");
			return Day2Http.Fail("bad_json", 400, detail);
		}
	}
}
