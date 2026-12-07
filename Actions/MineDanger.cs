using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using AiTerra.Terrain;

namespace AiTerra
{
	// 【挖矿避开危险群系】(11-23 大师档第一天 鱼 bug 5 / 克 bug 14):/mine_item 自动选"最近矿脉",挖铁、金、生命水晶几次都一头扎进地下沙漠
	// (2862,673)、(2987,630),被蚁狮蜂 / 仙人球打死鱼 4 次、克 3 次。
	// 现在每个候选格先用 BiomeMap.At(标注优先、其次自动)看在哪个群系,按当前进度(困难模式、打过的 boss)和装备(防御、防火)判:
	//   exclude = 默认不去(候选里直接去掉,半径内只剩这种就继续往外放宽找安全的);
	//   penalty = 往后排(挑矿脉的分加 Penalty 格,和"离人多少格"同一个单位)。
	// 调用方 {"allow_biomes":["ugdesert","地下丛林"]} 放行某几类(放行的不排除也不加分),["all"] 全放行。
	// 防御门槛按难度放大:大师 ×1.25、专家 ×1.1。门槛是估的(没逐个群系实测),觉得太严/太松改 Rules 里的数
	public static class MineDanger
	{
		public sealed class Rule
		{
			public string Key, Name;
			public Func<uint, bool> In;                       // 样点的群系+高度层位 → 是不是这一类
			public Func<Player, (bool exclude, int penalty, string why)> Judge;
		}

		const uint Ug = (uint)(Biome.Dirt | Biome.Rock);

		static float Mul => Main.masterMode ? 1.25f : Main.expertMode ? 1.1f : 1f;
		static int Def(Player p) => p == null ? 0 : (int)p.statDefense;
		static bool Need(Player p, int baseDef) => Def(p) < (int)Math.Ceiling(baseDef * Mul);
		static string DefNote(int baseDef) => $"防御不到 {(int)Math.Ceiling(baseDef * Mul)}";
		static bool FireOk(Player p) => p != null && (p.fireWalk || p.lavaImmune || p.buffImmune[BuffID.OnFire]);

		// 顺序 = 一个格同时属于几类时报哪一类(先报最要命的)
		public static readonly Rule[] Rules =
		{
			new() { Key = "dungeon", Name = "地牢", In = b => (b & (uint)Biome.Dungeon) != 0,
				Judge = p => !NPC.downedBoss3 ? (true, 0, "没打骷髅王,地牢守卫一下秒人") : (false, 60, "地牢怪多") },
			new() { Key = "temple", Name = "神庙", In = b => (b & (uint)Biome.Temple) != 0,
				Judge = p => !NPC.downedPlantBoss ? (true, 0, "没打世纪之花,神庙进不去") : (false, 120, "神庙怪和机关") },
			new() { Key = "ugdesert", Name = "地下沙漠", In = b => (b & (uint)Biome.UgDesert) != 0,
				Judge = p => !Main.hardMode
					? (Need(p, 20) ? (true, 0, "蚁狮蜂、沙虫、仙人球," + DefNote(20)) : (false, 250, "蚁狮蜂、沙虫"))
					: (!NPC.downedMechBossAny || Need(p, 40) ? (true, 0, "困难模式地下沙漠(蛇蜥、木乃伊、沙鲨)," + (!NPC.downedMechBossAny ? "没打机械 boss" : DefNote(40))) : (false, 150, "困难模式地下沙漠")) },
			new() { Key = "ugjungle", Name = "地下丛林", In = b => (b & (uint)Biome.Jungle) != 0 && (b & Ug) != 0,
				Judge = p => !Main.hardMode
					? (Need(p, 18) ? (true, 0, "黄蜂、食人鱼、曼陀罗," + DefNote(18)) : (false, 200, "黄蜂、食人鱼"))
					: (!(NPC.downedMechBoss1 && NPC.downedMechBoss2 && NPC.downedMechBoss3) && Need(p, 50) ? (true, 0, "困难模式地下丛林(巨型陆龟、飞蛾),没打完三个机械 boss," + DefNote(50)) : (false, 150, "困难模式地下丛林")) },
			new() { Key = "ugevil", Name = "地下腐化/猩红", In = b => (b & (uint)(Biome.Corrupt | Biome.Crimson)) != 0 && (b & Ug) != 0,
				Judge = p => !Main.hardMode
					? (Need(p, 10) ? (true, 0, "噬魂怪、猩红喀迈拉," + DefNote(10)) : (false, 120, "噬魂怪、猩红喀迈拉"))
					: (!NPC.downedMechBossAny && Need(p, 40) ? (true, 0, "困难模式地下邪恶群系(世界吞噬者幼虫、诅咒骷髅、血肉之牙),没打机械 boss," + DefNote(40)) : (false, 100, "困难模式地下邪恶群系")) },
			new() { Key = "ughallow", Name = "地下神圣", In = b => (b & (uint)Biome.Hallow) != 0 && (b & Ug) != 0,
				Judge = p => !Main.hardMode ? (false, 0, "")
					: (!NPC.downedMechBossAny && Need(p, 40) ? (true, 0, "地下神圣(混乱精、彩虹史莱姆),没打机械 boss," + DefNote(40)) : (false, 100, "地下神圣")) },
			new() { Key = "underworld", Name = "地狱", In = b => (b & (uint)Biome.Underworld) != 0,
				Judge = p => !Main.hardMode
					? (!FireOk(p) && Need(p, 15) ? (true, 0, "没防火(黑曜石头骨之类)," + DefNote(15) + ",火焰小鬼、岩浆") : (false, 200, "火焰小鬼、岩浆"))
					: (false, 80, "地狱怪") },
			new() { Key = "hive", Name = "蜂巢", In = b => (b & (uint)Biome.Hive) != 0,
				Judge = p => (false, 150, "蜜蜂、蜂蜜") },
			new() { Key = "marble", Name = "大理石洞", In = b => (b & (uint)Biome.Marble) != 0,
				Judge = p => !Main.hardMode ? (false, 80, "蛇发女妖、重装步兵") : (false, 0, "") },
			new() { Key = "granite", Name = "花岗岩洞", In = b => (b & (uint)Biome.Granite) != 0,
				Judge = p => !Main.hardMode ? (false, 80, "花岗岩元素") : (false, 0, "") },
			new() { Key = "meteor", Name = "陨石", In = b => (b & (uint)Biome.Meteor) != 0,
				Judge = p => !FireOk(p) ? (false, 60, "陨石头、碰陨石烫") : (false, 0, "") },
		};

		// payload 里 key 的字符串数组;也认单个字符串(逗号/顿号分开)。没有返回 null
		public static List<string> PayloadList(string payload, string key)
		{
			if (string.IsNullOrEmpty(payload)) return null;
			try
			{
				using var doc = System.Text.Json.JsonDocument.Parse(payload);
				if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object || !doc.RootElement.TryGetProperty(key, out var v)) return null;
				var list = new List<string>();
				if (v.ValueKind == System.Text.Json.JsonValueKind.Array)
				{
					foreach (var e in v.EnumerateArray()) if (e.ValueKind == System.Text.Json.JsonValueKind.String) list.Add(e.GetString());
				}
				else if (v.ValueKind == System.Text.Json.JsonValueKind.String)
					list.AddRange(v.GetString().Split(new[] { ',', '、', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries));
				else if (v.ValueKind == System.Text.Json.JsonValueKind.True) list.Add("all");
				return list;
			}
			catch (System.Text.Json.JsonException) { return null; }
		}

		// allow_biomes 里的写法 → Rule.Key。认 Rules 的 key/中文名,也认群系名("ugdesert"/"地下沙漠"/"jungle"/"丛林" → 地下丛林)
		public static string ParseAllow(string s)
		{
			if (string.IsNullOrWhiteSpace(s)) return null;
			s = s.Trim();
			if (s is "all" or "*" or "全部") return "all";
			// 11-30:挨着岩浆/机关的矿脉(Ctx.Hazard)也走 allow_biomes 放行
			if (s.ToLowerInvariant() is "lava" or "岩浆" or "熔岩") return "lava";
			if (s.ToLowerInvariant() is "trap" or "traps" or "机关" or "陷阱") return "trap";
			foreach (var r in Rules) if (string.Equals(r.Key, s, StringComparison.OrdinalIgnoreCase) || r.Name == s) return r.Key;
			string t = s.StartsWith("地下") && s != "地下沙漠" ? s.Substring(2) : s;
			switch (t.ToLowerInvariant())
			{
				case "腐化": case "猩红": case "corrupt": case "crimson": case "corruption": case "evil": case "邪恶": return "ugevil";
				case "沙漠": case "desert": case "undergrounddesert": return "ugdesert";
				case "丛林": case "jungle": return "ugjungle";
				case "神圣": case "hallow": return "ughallow";
				case "地狱层": case "hell": return "underworld";
				case "大理石": return "marble";
				case "花岗岩": return "granite";
			}
			int bit = BiomeZone.ParseBit(t);
			if (bit < 0) return null;
			uint b = 1u << bit;
			foreach (var r in Rules) if (r.In(b | Ug)) return r.Key;
			return null;
		}

		// 一单挖矿用一个:判过的样点记下来(候选池几千格,同一个 8×8 样点只判一次)
		public sealed class Ctx
		{
			public readonly HashSet<string> Allow = new();
			public bool AllowAll;
			public readonly List<string> BadAllow = new();
			readonly Dictionary<(int, int), (Rule rule, bool exclude, int penalty, string why, uint bits)> _cache = new();
			public readonly Dictionary<string, int> Excluded = new();   // Rule.Name → 去掉了几格
			public readonly Dictionary<string, (int x, int y)> ExcludedAt = new();

			public static Ctx From(IEnumerable<string> allow)
			{
				var c = new Ctx();
				if (allow != null)
					foreach (var a in allow)
					{
						string k = ParseAllow(a);
						if (k == "all") c.AllowAll = true;
						else if (k != null) c.Allow.Add(k);
						else c.BadAllow.Add(a);
					}
				return c;
			}

			public (Rule rule, bool exclude, int penalty, string why, uint bits) Judge(int x, int y)
			{
				var key = (x / BiomeMap.Step, y / BiomeMap.Step);
				if (_cache.TryGetValue(key, out var v)) return v;
				uint bits = BiomeMap.At(x, y);
				v = (null, false, 0, "", bits);
				if (!AllowAll)
				{
					var p = Main.LocalPlayer;
					foreach (var r in Rules)
					{
						if (!r.In(bits)) continue;
						if (Allow.Contains(r.Key)) continue;
						var (ex, pen, why) = r.Judge(p);
						if (!ex && pen <= 0) continue;
						if (!ex && v.rule != null && pen <= v.penalty) continue;   // 只加分的几类取分最高的
						v = (r, ex, pen, why, bits);
						if (ex) break;   // 要命的先报;只是加分的继续看后面有没有要排除的
					}
				}
				_cache[key] = v;
				return v;
			}

			public bool Excludes(int x, int y)
			{
				var j = Judge(x, y);
				if (!j.exclude) return false;
				Excluded[j.rule.Name] = Excluded.GetValueOrDefault(j.rule.Name) + 1;
				if (!ExcludedAt.ContainsKey(j.rule.Name)) ExcludedAt[j.rule.Name] = (x, y);
				return true;
			}

			// 挑矿脉的加分 = 群系的 + 挨着岩浆/机关的(Hazard)
			public int Penalty(int x, int y) => Judge(x, y).penalty + Hazard(x, y).penalty;

			// 【挨着岩浆/机关的矿脉】(11-30 传奇档第一天 bug 1:克从家 (3202,449) 挖铂金,每次都先挑 (2990,603) 那条挨着 82 格岩浆的矿脉,
			// 碰岩浆任务中止 failed:lava、人也死过一次;井底小屋压力板连着毒镖、FTW 炸药一下 400)。
			// 以前只有 Harvest 里"±2 格有岩浆加 150 分"和 LavaBail.Exposed(格子上三行左右一列有岩浆才跳过),82 格的岩浆湖照样排第一。
			// 现在每个候选格看周围 HazardR 格:
			//   · 岩浆 ≥ LavaExcludeCells 格 → 排除(没有岩浆免疫时);1~9 格 → 加 40+15×格数 分
			//   · TrapExcludeR 格内有压力板/炸药/地雷/巨石(踩上、挖开会触发) → 排除;HazardR 格内有这些或飞镖机关/喷火机关/尖刺 → 加 150 分
			// allow_biomes 里写 "lava"/"岩浆" 放行岩浆这条,"trap"/"机关" 放行机关这条,"all" 全放行
			// 12-01 实测:(2990,603) 那条铂金矿脉离 82 格岩浆湖最近 8~10 格,7 格看不到;岩浆单独看 LavaR=12 格(挖开矿脉、走近时常打通到这个距离)
			public const int HazardR = 7, LavaR = 12, LavaExcludeCells = 10, TrapExcludeR = 3, TrapPenalty = 150;
			readonly Dictionary<(int, int), (bool exclude, int penalty, string why)> _hz = new();
			public int HazardCells;                                     // 这一轮扫描因为挨着岩浆/机关去掉了几格
			public int HazardVeins;                                     // 去掉的格连成几条矿脉(MineTable.DiggableIn 数)
			public (int x, int y) HazardAt = (-1, -1);
			public string HazardWhy = "";
			public readonly List<(int x, int y)> HazardList = new();

			public void HazardReset() { HazardCells = 0; HazardVeins = 0; HazardAt = (-1, -1); HazardWhy = ""; HazardList.Clear(); }

			static bool TrapTrigger(int type) => type is TileID.PressurePlates or TileID.WeightedPressurePlate or TileID.Explosives or TileID.LandMine
				or TileID.Boulder or TileID.BouncyBoulder or TileID.LifeCrystalBoulder or TileID.RollingCactus || TileID.Sets.PressurePlate[type] != -1;
			static bool TrapAny(int type) => TrapTrigger(type) || type is TileID.Traps or TileID.GeyserTrap || Harvest.IsTrapTile(type);

			public (bool exclude, int penalty, string why) Hazard(int x, int y)
			{
				if (_hz.TryGetValue((x, y), out var v)) return v;
				v = (false, 0, "");
				bool lavaOk = AllowAll || Allow.Contains("lava") || LavaWade.ImmuneTicks >= LavaWade.PlanTicks;
				bool trapOk = AllowAll || Allow.Contains("trap");
				if (!lavaOk || !trapOk)
				{
					int lava = 0, traps = 0;
					string trapName = null, nearName = null;
					for (int dx = -LavaR; dx <= LavaR; dx++)
						for (int dy = -LavaR; dy <= LavaR; dy++)
						{
							int ax = x + dx, ay = y + dy;
							if (!Predicates.InBounds(ax, ay)) continue;
							var t = Main.tile[ax, ay];
							if (!lavaOk && t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) lava++;
							if (trapOk || System.Math.Abs(dx) > HazardR || System.Math.Abs(dy) > HazardR || (dx == 0 && dy == 0) || !t.HasTile || t.IsActuated || !TrapAny(t.TileType)) continue;
							traps++;
							trapName ??= MineTable.TileName(t.TileType);
							if (nearName == null && System.Math.Abs(dx) <= TrapExcludeR && System.Math.Abs(dy) <= TrapExcludeR && TrapTrigger(t.TileType))
								nearName = MineTable.TileName(t.TileType) + $"({ax},{ay})";
						}
					if (lava >= LavaExcludeCells) v = (true, 0, $"周围 {LavaR} 格内 {lava} 格岩浆");
					else if (nearName != null) v = (true, 0, $"{TrapExcludeR} 格内有机关 {nearName},踩到/挖开会触发");
					else
					{
						int pen = 0;
						var parts = new List<string>();
						if (lava > 0) { pen += 40 + lava * 15; parts.Add($"{LavaR} 格内 {lava} 格岩浆"); }
						if (traps > 0) { pen += TrapPenalty; parts.Add($"{HazardR} 格内有机关 {trapName}"); }
						if (pen > 0) v = (false, pen, string.Join("、", parts));
					}
				}
				_hz[(x, y)] = v;
				return v;
			}

			// DiggableIn 用:挨着岩浆/机关要排除的记一笔
			public bool HazardExcludes(int x, int y)
			{
				var h = Hazard(x, y);
				if (!h.exclude) return false;
				HazardCells++;
				HazardList.Add((x, y));
				if (HazardAt.x < 0) { HazardAt = (x, y); HazardWhy = h.why; }
				return true;
			}

			public string HazardNote() => HazardCells == 0 ? ""
				: $"跳过 {HazardVeins} 条挨着岩浆/机关的危险矿脉({HazardCells} 格,如 ({HazardAt.x},{HazardAt.y}) {HazardWhy})。"
					+ "真要挖:喝黑曜石皮药水(岩浆那条自动放行),或发 allow_biomes:[\"lava\"] / [\"trap\"]";

			public string HazardJson() => "{\"veins\":" + HazardVeins + ",\"cells\":" + HazardCells
				+ (HazardAt.x >= 0 ? ",\"example\":[" + HazardAt.x + "," + HazardAt.y + "],\"why\":\"" + HttpServerSystem.JsonEscPublic(HazardWhy) + "\"" : "") + "}";

			// 这格在哪(给回包和日志):"地下沙漠、洞穴" + 危险说明
			public string Where(int x, int y) => BiomeZone.NamesOf(Judge(x, y).bits);

			public string ExcludedNote()
			{
				if (Excluded.Count == 0) return "";
				var parts = Excluded.Select(kv =>
				{
					var r = Rules.First(rr => rr.Name == kv.Key);
					var (_, _, why) = r.Judge(Main.LocalPlayer);
					var at = ExcludedAt[kv.Key];
					return $"{kv.Key} {kv.Value} 格(如 ({at.x},{at.y}),{why})";
				});
				return "危险群系默认不去:" + string.Join(";", parts) + "。真要去发 allow_biomes:[" + string.Join(",", Excluded.Keys.Select(n => "\"" + Rules.First(r => r.Name == n).Key + "\"")) + "]";
			}

			public string ExcludedJson()
			{
				var sb = new StringBuilder("{");
				bool first = true;
				foreach (var kv in Excluded)
				{
					var r = Rules.First(rr => rr.Name == kv.Key);
					if (!first) sb.Append(',');
					first = false;
					var at = ExcludedAt[kv.Key];
					sb.Append('"').Append(r.Key).Append("\":{\"name\":\"").Append(HttpServerSystem.JsonEscPublic(r.Name))
					  .Append("\",\"cells\":").Append(kv.Value).Append(",\"example\":[").Append(at.x).Append(',').Append(at.y)
					  .Append("],\"why\":\"").Append(HttpServerSystem.JsonEscPublic(r.Judge(Main.LocalPlayer).why)).Append("\"}");
				}
				return sb.Append('}').ToString();
			}

			// 单个候选格的 JSON 片段(给 find_only 和开工回包):,"biome":"地下沙漠、洞穴","danger":"exclude","danger_key":"ugdesert","danger_why":"..."
			public string CellJson(int x, int y)
			{
				var j = Judge(x, y);
				var sb = new StringBuilder(",\"biome\":\"").Append(HttpServerSystem.JsonEscPublic(BiomeZone.NamesOf(j.bits))).Append('"');
				// 挨着岩浆/机关(11-30):hazard = exclude(默认不挖)/ penalty(往后排)
				var h = Hazard(x, y);
				if (h.exclude || h.penalty > 0)
					sb.Append(",\"hazard\":\"").Append(h.exclude ? "exclude" : "penalty").Append('"')
					  .Append(h.exclude ? "" : ",\"hazard_penalty\":" + h.penalty)
					  .Append(",\"hazard_why\":\"").Append(HttpServerSystem.JsonEscPublic(h.why)).Append('"');
				if (j.rule != null)
					sb.Append(",\"danger\":\"").Append(j.exclude ? "exclude" : "penalty").Append('"')
					  .Append(",\"danger_key\":\"").Append(j.rule.Key).Append('"')
					  .Append(j.exclude ? "" : ",\"penalty\":" + j.penalty)
					  .Append(",\"danger_why\":\"").Append(HttpServerSystem.JsonEscPublic(j.rule.Name + ":" + j.why)).Append('"');
				return sb.ToString();
			}
		}

		// 规则说明(给 /mine_item 的 usage、提示词):现在每类是排除/加分/不管
		public static string RulesJson()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder("[");
			for (int i = 0; i < Rules.Length; i++)
			{
				var r = Rules[i];
				var (ex, pen, why) = r.Judge(p);
				if (i > 0) sb.Append(',');
				sb.Append("{\"key\":\"").Append(r.Key).Append("\",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(r.Name))
				  .Append("\",\"now\":\"").Append(ex ? "exclude" : pen > 0 ? "penalty" : "ok").Append('"');
				if (!ex && pen > 0) sb.Append(",\"penalty\":").Append(pen);
				if (why.Length > 0) sb.Append(",\"why\":\"").Append(HttpServerSystem.JsonEscPublic(why)).Append('"');
				sb.Append('}');
			}
			return sb.Append(']').ToString();
		}
	}
}
