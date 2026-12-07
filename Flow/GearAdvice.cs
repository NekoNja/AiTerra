using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【装备建议】(11-14 主播:"装备建议根据 wiki 走",https://terraria.wiki.gg/zh/wiki/Guide:职业设置)。
	// 数据 Data/class_setups.json:wiki 四个职业 × 9 个阶段的盔甲/武器/配饰/增益/其它(子代理按 wiki 整理,
	// 物品名已对成 1.4.4 游戏内名字,1.4.5 才有的列在 not_in_1_4_4 里跳过)。
	// GET/POST /gear_advice {"class":"melee|ranged|magic|summoner"(不写按热键栏武器猜),"stage":"wof"(不写按打过的 boss 判)}
	//   回:现在在哪个阶段、这一阶段每件推荐装备有没有(身上/背包/存钱罐/账上的箱子)、没有的能不能现在做(缺什么、要什么工作站),
	//   "next":最该先弄的几样(wiki 标最佳的优先、能做的优先、缺得少的优先),"next_stage":下一阶段的名单
	public static class GearAdvice
	{
		static JsonDocument _doc;
		static readonly string[] Gates = { "start", "eye", "evil_boss", "skeletron", "queen_bee", "deerclops", "wof", "mech1", "mech_all", "plantera", "golem", "cultist", "moonlord" };

		static JsonElement Root
		{
			get
			{
				if (_doc == null)
				{
					var bytes = ModContent.GetInstance<AiTerra>().GetFileBytes("Data/class_setups.json");
					_doc = JsonDocument.Parse(bytes);
				}
				return _doc.RootElement;
			}
		}

		public static bool GateMet(string gate) => gate switch
		{
			"start" => true,
			"eye" => NPC.downedBoss1,
			"evil_boss" => NPC.downedBoss2,
			"skeletron" => NPC.downedBoss3,
			"queen_bee" => NPC.downedQueenBee,
			"deerclops" => NPC.downedDeerclops,
			"wof" => Main.hardMode,
			"mech1" => NPC.downedMechBossAny,
			"mech_all" => NPC.downedMechBoss1 && NPC.downedMechBoss2 && NPC.downedMechBoss3,
			"plantera" => NPC.downedPlantBoss,
			"golem" => NPC.downedGolemBoss,
			"cultist" => NPC.downedAncientCultist,
			"moonlord" => NPC.downedMoonlord,
			_ => false,
		};

		// 热键栏里每帧伤害最高的武器是哪一类
		public static string LastClassFrom = "";
		public static string GuessClass(Player p)
		{
			// 【先看武器优先表里登记的职业】(11-20 联机第六天 bug 25:克手上拿过地狱烙印,/gear_advice 就按近战给建议;
			// weapon_priority.json 的 players 里克是 ranged)。登记了就按它(yoyo 算近战、summon 算召唤),没登记才按热键栏猜
			string reg = "";
			try { reg = WeaponPriority.ClassOf(p); } catch { }
			LastClassFrom = reg.Length > 0 ? "weapon_priority.json 的 players" : "热键栏武器猜的";
			if (reg.Length > 0) return reg switch { "yoyo" => "melee", "summon" => "summoner", _ => reg };
			var score = new Dictionary<string, float>();
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.damage <= 0 || it.pick > 0 || it.axe > 0 || it.hammer > 0 || it.consumable) continue;
				string c = it.CountsAsClass(DamageClass.Summon) || it.CountsAsClass(DamageClass.SummonMeleeSpeed) ? "summoner"
					: it.CountsAsClass(DamageClass.Magic) ? "magic" : it.CountsAsClass(DamageClass.Ranged) ? "ranged"
					: it.CountsAsClass(DamageClass.Melee) ? "melee" : null;
				if (c == null) continue;
				float dps = p.GetWeaponDamage(it) * 60f / System.Math.Max(1, it.useTime);
				score[c] = System.Math.Max(score.GetValueOrDefault(c), dps);
			}
			return score.Count == 0 ? "ranged" : score.OrderByDescending(kv => kv.Value).First().Key;
		}

		static int TypeOf(string name)
		{
			var root = Root;
			if (root.TryGetProperty("item_keys", out var keys) && keys.TryGetProperty(name, out var k) && k.ValueKind == JsonValueKind.String
				&& ItemID.Search.TryGetId(k.GetString(), out int id)) return id;
			return System.Math.Max(0, HttpServerSystem.ResolveItemNameExact(name));
		}

		static bool NotIn144(string name) =>
			Root.TryGetProperty("not_in_1_4_4", out var arr) && arr.EnumerateArray().Any(e => e.GetString() == name);

		// 有几个:身上(护甲/饰品/时装/杂项)、背包、存钱罐/保险箱/护卫熔炉/虚空袋、账上的箱子
		static (int body, int bag, int bank, int chest) Owned(Player p, int type)
		{
			int body = p.armor.Count(it => it != null && it.type == type) + p.miscEquips.Count(it => it != null && it.type == type);
			int bag = 0;
			for (int i = 0; i < 58; i++) if (p.inventory[i] != null && p.inventory[i].type == type) bag += p.inventory[i].stack;
			if (Main.mouseItem != null && Main.mouseItem.type == type) bag += Main.mouseItem.stack;
			int bank = 0;
			foreach (var ch in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
				foreach (var it in ch.item) if (it != null && it.type == type) bank += it.stack;
			int chest = 0;
			try { chest = StashLedger.CountInChests(p, type); } catch { }
			return (body, bag, bank, chest);
		}

		// 背包+存钱罐里某种(或某组)材料有多少
		static int Have(Player p, int type, int group)
		{
			bool Match(Item it) => it != null && !it.IsAir && (it.type == type || (group >= 0 && RecipeGroup.recipeGroups.TryGetValue(group, out var g) && g.ContainsItem(it.type)));
			int n = 0;
			for (int i = 0; i < 58; i++) if (Match(p.inventory[i])) n += p.inventory[i].stack;
			foreach (var ch in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
				foreach (var it in ch.item) if (Match(it)) n += it.stack;
			return n;
		}

		// 做这件东西的配方里缺得最少的那个:缺什么、要什么站
		static (bool any, int missing, string missText, string stations) Craft(Player p, int type)
		{
			bool any = false; int bestMissing = int.MaxValue; string bestText = "", bestSt = "";
			for (int r = 0; r < Recipe.numRecipes; r++)
			{
				var rec = Main.recipe[r];
				if (rec == null || rec.createItem == null || rec.createItem.type != type || rec.Disabled) continue;
				any = true;
				int missing = 0; var miss = new List<string>();
				foreach (var req in rec.requiredItem)
				{
					if (req == null || req.IsAir) continue;
					int group = -1;
					foreach (int g in rec.acceptedGroups)
						if (RecipeGroup.recipeGroups.TryGetValue(g, out var rg) && rg.ContainsItem(req.type)) { group = g; break; }
					int have = Have(p, req.type, group);
					if (have < req.stack) { missing += req.stack - have; miss.Add($"{(group >= 0 ? RecipeGroup.recipeGroups[group].GetText() : req.Name)}×{req.stack - have}"); }
				}
				if (missing < bestMissing)
				{
					bestMissing = missing; bestText = string.Join(" ", miss);
					bestSt = string.Join("+", rec.requiredTile.Where(t => t >= 0).Select(t => Lang.GetMapObjectName(Terraria.Map.MapHelper.TileToLookup(t, 0)) is { Length: > 0 } nm ? nm : TileID.Search.GetName(t)));
				}
			}
			return (any, any ? bestMissing : -1, bestText, bestSt);
		}

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		// 【饰品槽:戴了什么、哪件可以换】(11-19 联机第五天 克想要的第 7 条:弹幕和主播几次说赫尔墨斯靴可以换掉,
		// 克不确定恶魔之心吃了没有)。原版 Player.IsItemSlotUnlockedAndUsable(11-19 IL 核对):armor[8] 要吃过恶魔之心且专家/大师,
		// armor[9] 要大师模式,其余 3~7 都能用。
		// swap:戴着的、不在这一阶段这个职业推荐表里的饰品 ↔ 推荐表里身上/背包/存钱罐/箱子里有、但没戴的(推荐表里标 best 的排前面)。
		// 只是建议,不自动换;推荐表外的饰品不一定没用(比如移动类),说明里写清楚
		static string AccessorySlotsJson(Player p, JsonElement st)
		{
			var rec = st.TryGetProperty("accessories", out var arr) ? arr.EnumerateArray().Select(e => e.GetString()).Where(n => n != null).ToList() : new List<string>();
			var bestSet = new HashSet<string>(st.TryGetProperty("best", out var b) ? b.EnumerateArray().Select(e => e.GetString()) : Enumerable.Empty<string>());
			var recTypes = rec.Select(n => (name: n, type: TypeOf(n))).Where(x => x.type > 0).ToList();
			var equipped = new List<string>();
			var notRec = new List<string>();
			int usable = 0, empty = 0;
			var wearing = new HashSet<int>();
			for (int i = 3; i <= 9 && i < p.armor.Length; i++)
			{
				if (!p.IsItemSlotUnlockedAndUsable(i)) continue;
				usable++;
				var it = p.armor[i];
				if (it == null || it.IsAir) { empty++; continue; }
				wearing.Add(it.type);
				bool inRec = recTypes.Any(r => r.type == it.type);
				equipped.Add($"{{\"slot\":{i},\"name\":\"{Esc(it.AffixName())}\",\"id\":{it.type},\"recommended\":{(inRec ? "true" : "false")}}}");
				if (!inRec) notRec.Add(it.Name);
			}
			var candidates = recTypes.Where(r => !wearing.Contains(r.type))
				.Select(r => (r.name, r.type, own: Owned(p, r.type)))
				.Where(x => x.own.bag + x.own.bank + x.own.chest > 0)
				.OrderByDescending(x => bestSet.Contains(x.name)).ThenByDescending(x => x.own.bag)
				.Select(x => $"{{\"name\":\"{Esc(x.name)}\",\"id\":{x.type},\"best\":{(bestSet.Contains(x.name) ? "true" : "false")},\"where\":{{\"inventory\":{x.own.bag},\"bank\":{x.own.bank},\"chests\":{x.own.chest}}}}}")
				.ToList();
			string hint = empty > 0 && candidates.Count > 0 ? $"有 {empty} 个空饰品槽,推荐表里有现成的可以直接戴"
				: notRec.Count > 0 && candidates.Count > 0 ? $"戴着的 {string.Join("、", notRec)} 不在这一阶段推荐表里,可以换成 can_wear 里的;移动类(靴子/翅膀)不在表里也可能该留着,自己判断"
				: candidates.Count == 0 ? "推荐表里的饰品身上/箱子里都没有多的,先看 next 里要做的" : "饰品都在推荐表里";
			return $"{{\"usable\":{usable},\"empty\":{empty},\"demon_heart\":{(p.extraAccessory ? "true" : "false")},\"expert\":{(Main.expertMode ? "true" : "false")},\"master\":{(Main.masterMode ? "true" : "false")}"
				+ $",\"equipped\":[{string.Join(",", equipped)}],\"not_recommended\":[{string.Join(",", notRec.Select(n => $"\"{Esc(n)}\""))}],\"can_wear\":[{string.Join(",", candidates)}],\"hint\":\"{Esc(hint)}\"}}";
		}

		public static string Json(Player p, string cls, string stageGate)
		{
			var root = Root;
			bool clsGuessed = string.IsNullOrWhiteSpace(cls);
			cls = clsGuessed ? GuessClass(p) : cls.Trim().ToLowerInvariant();
			cls = cls switch { "战士" or "近战" => "melee", "射手" or "远程" => "ranged", "法师" or "魔法" => "magic", "召唤" or "召唤师" => "summoner", _ => cls };
			if (!root.GetProperty("classes").TryGetProperty(cls, out var stages)) return "{\"ok\":false,\"error\":\"unknown_class\",\"classes\":[\"melee\",\"ranged\",\"magic\",\"summoner\"]}";
			var list = stages.EnumerateArray().ToList();
			int cur = 0;
			if (!string.IsNullOrWhiteSpace(stageGate))
			{
				int k = list.FindIndex(s => s.GetProperty("gate").GetString() == stageGate || s.GetProperty("stage").GetString() == stageGate);
				if (k >= 0) cur = k;
			}
			else for (int i = 0; i < list.Count; i++) if (GateMet(list[i].GetProperty("gate").GetString())) cur = i;
			var st = list[cur];
			var best = new HashSet<string>(st.TryGetProperty("best", out var b) ? b.EnumerateArray().Select(e => e.GetString()) : Enumerable.Empty<string>());

			var next = new List<(string name, string kind, bool best, bool craftNow, int missing, string json)>();
			string ItemJson(string name, string kind)
			{
				if (NotIn144(name)) return null;
				int type = TypeOf(name);
				if (type <= 0) return $"{{\"name\":\"{Esc(name)}\",\"known\":false}}";
				var (body, bag, bank, chest) = Owned(p, type);
				bool have = body + bag + bank + chest > 0;
				var sb = new StringBuilder($"{{\"name\":\"{Esc(name)}\",\"id\":{type},\"have\":{(have ? "true" : "false")}");
				if (have) sb.Append($",\"where\":{{\"equipped\":{body},\"inventory\":{bag},\"bank\":{bank},\"chests\":{chest}}}");
				else
				{
					var (any, missing, text, stations) = Craft(p, type);
					if (any) sb.Append($",\"craft\":{{\"missing\":{missing},\"lack\":\"{Esc(text)}\",\"stations\":\"{Esc(stations)}\"}}");
					else sb.Append(",\"craft\":null");
					// 同一件在几套里都出现(神圣头饰在三套混搭里)只记一次
					if (!next.Any(n => n.name == name)) next.Add((name, kind, best.Contains(name), any && missing == 0, any ? missing : 9999, null));
				}
				if (best.Contains(name)) sb.Append(",\"best\":true");
				return sb.Append('}').ToString();
			}
			string Names(string prop, string kind)
			{
				if (!st.TryGetProperty(prop, out var arr)) return "[]";
				return "[" + string.Join(",", arr.EnumerateArray().Select(e => ItemJson(e.GetString(), kind)).Where(s => s != null)) + "]";
			}
			// 盔甲:每套(或单件)列部件
			var armor = new List<string>();
			if (st.TryGetProperty("armor", out var arms))
				foreach (var a in arms.EnumerateArray())
				{
					string setName = a.GetProperty("name").GetString();
					bool setBest = a.TryGetProperty("best", out var ab) && ab.ValueKind == JsonValueKind.True;
					if (setBest) foreach (var pc in a.GetProperty("pieces").EnumerateArray()) best.Add(pc.GetString());
					var pieces = a.GetProperty("pieces").EnumerateArray().Select(e => ItemJson(e.GetString(), "armor")).Where(s => s != null).ToList();
					armor.Add($"{{\"set\":\"{Esc(setName)}\",\"best\":{(setBest ? "true" : "false")}"
						+ (a.TryGetProperty("role", out var role) ? $",\"role\":\"{Esc(role.GetString())}\"" : "")
						+ $",\"pieces\":[{string.Join(",", pieces)}]}}");
				}
			string weapons = Names("weapons", "weapon"), accs = Names("accessories", "accessory"), buffs = Names("buffs", "buff"), other = Names("other", "other");
			var top = next.OrderByDescending(n => n.best).ThenByDescending(n => n.craftNow).ThenBy(n => n.missing)
				.ThenBy(n => n.kind == "buff" || n.kind == "other" ? 1 : 0).Take(8)
				.Select(n => $"{{\"name\":\"{Esc(n.name)}\",\"kind\":\"{n.kind}\",\"best\":{(n.best ? "true" : "false")},\"craft_now\":{(n.craftNow ? "true" : "false")},\"missing\":{(n.missing == 9999 ? "null" : n.missing.ToString())}}}");
			string slots = AccessorySlotsJson(p, st);
			string nextStage = cur + 1 < list.Count
				? $"{{\"stage\":\"{Esc(list[cur + 1].GetProperty("stage").GetString())}\",\"gate\":\"{list[cur + 1].GetProperty("gate").GetString()}\",\"weapons\":[{string.Join(",", list[cur + 1].GetProperty("weapons").EnumerateArray().Select(e => $"\"{Esc(e.GetString())}\""))}]}}"
				: "null";
			return $"{{\"ok\":true,\"class\":\"{cls}\",\"class_guessed\":{(clsGuessed ? "true" : "false")},\"class_from\":\"{(clsGuessed ? LastClassFrom : "调用方给的")}\",\"stage\":\"{Esc(st.GetProperty("stage").GetString())}\",\"gate\":\"{st.GetProperty("gate").GetString()}\""
				+ $",\"note\":\"{Esc(st.TryGetProperty("note", out var nt) ? nt.GetString() : "")}\""
				+ $",\"next\":[{string.Join(",", top)}],\"armor\":[{string.Join(",", armor)}],\"weapons\":{weapons},\"accessories\":{accs},\"accessory_slots\":{slots},\"buffs\":{buffs},\"other\":{other}"
				+ $",\"next_stage\":{nextStage},\"source\":\"{Esc(root.GetProperty("source").GetString())}\"}}";
		}
	}
}
