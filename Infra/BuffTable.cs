using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【无尽 buff 表】(11-24 主播:"给无尽 buff 有一个表,让 agent 知道自己已经有了什么 buff,什么 buff 没有可以去制作。
	// 比如当前没有沙漠猫雕像,但是有篝火在身上,就不要重复做篝火了")。
	// POST /buff_table {} 一张表,两部分:
	//   potions  增益药(药水、食物、灌注瓶):自己有几瓶(背包+药水袋+存钱罐/保险箱/护卫熔炉/虚空袋,和「更好的体验」认的地方一样)、
	//            队友有几瓶(联机两人合计,PotionPool)、无尽门槛(ImproveGame 配置 NoConsume_PotionRequirement)、够没够、
	//            不够的话怎么做:配方、在哪做、每样材料身上有几个、现在能做几瓶。列的是:开荒常用的一批 + 自己或队友身上有的所有增益药。
	//   stations 放置物增益(篝火、心灯、星星瓶、巴斯特雕像、施法桌……BuffStations 那张表):自己/队友身上有没有(带在身上就生效,
	//            同一种 buff 有一样就够,比如有篝火就不用壁炉)、没有的话能不能合成、缺什么。
	// summary 一段中文给 agent 直接读。{"detail":false} 只回 summary 和名单
	public static class BuffTable
	{
		public static bool Handles(string path) => path is "/buff_table" or "/buffs_table" or "/infinite_buffs";

		// 开荒常用的增益药(身上没有也列出来,告诉 agent 可以去做)
		static readonly int[] Common =
		{
			ItemID.IronskinPotion, ItemID.RegenerationPotion, ItemID.SwiftnessPotion, ItemID.EndurancePotion, ItemID.LifeforcePotion,
			ItemID.WrathPotion, ItemID.RagePotion, ItemID.ArcheryPotion, ItemID.AmmoReservationPotion, ItemID.MagicPowerPotion,
			ItemID.ManaRegenerationPotion, ItemID.SummoningPotion, ItemID.HeartreachPotion, ItemID.ThornsPotion, ItemID.TitanPotion,
			ItemID.BattlePotion, ItemID.CalmingPotion, ItemID.InfernoPotion, ItemID.ObsidianSkinPotion, ItemID.FeatherfallPotion,
			ItemID.GravitationPotion, ItemID.WaterWalkingPotion, ItemID.GillsPotion, ItemID.FlipperPotion, ItemID.WarmthPotion,
			ItemID.ShinePotion, ItemID.NightOwlPotion, ItemID.SpelunkerPotion, ItemID.HunterPotion, ItemID.TrapsightPotion,
			ItemID.MiningPotion, ItemID.BuilderPotion, ItemID.FishingPotion, ItemID.SonarPotion, ItemID.CratePotion,
			ItemID.InvisibilityPotion, ItemID.BiomeSightPotion,
		};

		// 放置物 → 给的 buff(和 ImproveGame Lookups.BuffTiles 一致,见 BuffStations 注释)
		static int StationBuff(int tile, int style) => tile switch
		{
			TileID.CatBast => BuffID.CatBast,
			TileID.Campfire or TileID.Fireplace => BuffID.Campfire,
			TileID.HangingLanterns => style == 9 ? BuffID.HeartLamp : BuffID.StarInBottle,
			TileID.Sunflower => BuffID.Sunflower,
			TileID.AmmoBox => BuffID.AmmoBox,
			TileID.BewitchingTable => BuffID.Bewitched,
			TileID.WarTable => BuffID.WarTable,
			TileID.CrystalBall => BuffID.Clairvoyance,
			TileID.SliceOfCake => BuffID.SugarRush,
			TileID.SharpeningStation => BuffID.Sharpened,
			_ => 0,
		};

		// 合成不了的放置物去哪弄(只写确定的)
		static string StationHint(int tile) => tile switch
		{
			TileID.CatBast => "合成不了:沙漠(地表/地下沙漠)里找",
			TileID.BewitchingTable => "合成不了:地牢里找",
			TileID.WarTable => "合成不了:酒馆老板卖(撒旦军队的护卫奖章)",
			TileID.SliceOfCake => "合成不了:派对女孩卖",
			TileID.Sunflower => "合成不了:地表野生的,挖下来",
			_ => "",
		};

		static bool Counts(Item it) =>
			it != null && !it.IsAir && it.stack > 0 && it.consumable && it.buffType > 0 && it.healLife <= 0 && it.healMana <= 0;

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
		static string Q(string s) => "\"" + Esc(s) + "\"";

		public static (int, string) Dispatch(string path, string payload)
		{
			bool detail = true;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.False) detail = false;
			}
			catch (JsonException) { return (400, "{\"ok\":false,\"error\":\"bad_json\"}"); }
			bool ok = HttpServerSystem.OnMain(() => Build(detail), out string body, timeoutMs: 3000);
			return ok ? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}

		// ── 材料:背包 + 存钱罐/保险箱/护卫熔炉/虚空袋(家里箱子不算;合成时要在背包里) ──
		static IEnumerable<Item> Stock(Player p)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) yield return p.inventory[i];
			foreach (var ch in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
				if (ch?.item != null) foreach (var it in ch.item) yield return it;
		}

		internal sealed class Craft
		{
			public bool Exists;
			public int CanMake;
			public string Stations = "";
			public string Conditions = "";
			public List<(string Name, int Have, int Need)> Mats = new();
		}

		// 能做这个东西的配方里,现在能做最多的那条(都做不了就挑缺得最少的)
		internal static Craft CraftOf(Player p, int itemType)
		{
			var best = new Craft();
			int bestScore = int.MinValue;
			var stock = Stock(p).Where(it => it != null && !it.IsAir).ToList();
			for (int ri = 0; ri < Recipe.numRecipes; ri++)
			{
				var r = Main.recipe[ri];
				if (r == null || r.createItem == null || r.createItem.type != itemType || r.Disabled) continue;
				var c = new Craft { Exists = true, CanMake = int.MaxValue };
				int missingKinds = 0;
				foreach (var need in r.requiredItem)
				{
					if (need == null || need.IsAir) continue;
					int have = stock.Where(it => it.type == need.type || r.AcceptedByItemGroups(it.type, need.type)).Sum(it => it.stack);
					string name = need.Name;
					foreach (int g in r.acceptedGroups)
						if (RecipeGroup.recipeGroups.TryGetValue(g, out var grp) && grp.ContainsItem(need.type)) { name = grp.GetText(); break; }
					c.Mats.Add((name, have, need.stack));
					c.CanMake = Math.Min(c.CanMake, have / Math.Max(1, need.stack));
					if (have < need.stack) missingKinds++;
				}
				if (c.CanMake == int.MaxValue) c.CanMake = 0;
				c.CanMake *= Math.Max(1, r.createItem.stack);
				c.Stations = string.Join("、", r.requiredTile.Where(t => t >= 0).Select(TileName));
				c.Conditions = string.Join("、", r.Conditions.Select(x => x.Description.Value));
				int score = c.CanMake * 100 - missingKinds;
				if (score > bestScore) { bestScore = score; best = c; }
			}
			return best;
		}

		static readonly Dictionary<int, string> _tileNames = new();
		static string TileName(int tile)
		{
			if (_tileNames.TryGetValue(tile, out var n)) return n;
			n = tile switch { TileID.Bottles => "放在桌上的玻璃瓶/炼药台", TileID.WorkBenches => "工作台", TileID.Furnaces => "熔炉", TileID.Anvils => "铁砧", _ => null };
			if (n == null)
				for (int t = 1; t < ItemID.Count; t++)
					if (ContentSamples.ItemsByType.TryGetValue(t, out var s) && s.createTile == tile) { n = s.Name; break; }
			n ??= "物块" + tile;
			_tileNames[tile] = n;
			return n;
		}

		static int StationItem(int tile, int style)
		{
			if (tile == TileID.Campfire) return ItemID.Campfire;
			for (int t = 1; t < ItemID.Count; t++)
				if (ContentSamples.ItemsByType.TryGetValue(t, out var s) && s.createTile == tile && (style < 0 || s.placeStyle == style)) return t;
			return 0;
		}

		static bool Places(Item it, int tile, int style) => it != null && !it.IsAir && it.createTile == tile && (style < 0 || it.placeStyle == style);

		static void AppendCraft(StringBuilder sb, Craft c)
		{
			if (!c.Exists) { sb.Append(",\"craftable\":false"); return; }
			sb.Append(",\"craftable\":true,\"can_make_now\":").Append(c.CanMake)
			  .Append(",\"at\":").Append(Q(c.Stations));
			if (c.Conditions.Length > 0) sb.Append(",\"conditions\":").Append(Q(c.Conditions));
			sb.Append(",\"materials\":[").Append(string.Join(",", c.Mats.Select(m =>
				"{\"name\":" + Q(m.Name) + ",\"have\":" + m.Have + ",\"need\":" + m.Need + "}"))).Append(']');
			var miss = c.Mats.Where(m => m.Have < m.Need).Select(m => $"{m.Name}{m.Need - m.Have}").ToList();
			if (miss.Count > 0) sb.Append(",\"missing\":").Append(Q("缺 " + string.Join("、", miss) + "(做一次)"));
		}

		internal static string Build(bool detail)
		{
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active) return "{\"ok\":false,\"error\":\"no_player\"}";
			int need = ImproveBags.PotionRequirement();
			bool infOn = ImproveBags.InfinitePotionsOn();
			var mine = PotionPool.Mine(p);
			var mate = PotionPool.MateTotals(p);

			// ── 药水 ──
			var types = new List<int>(Common);
			foreach (var t in mine.Keys.Concat(mate.Keys))
				if (!types.Contains(t) && ContentSamples.ItemsByType.TryGetValue(t, out var s) && Counts(s)) types.Add(t);
			var rows = new List<(int Type, string Name, string Buff, int Mine, int Mate, bool Inf, bool Active, Craft C)>();
			foreach (int t in types)
			{
				if (!ContentSamples.ItemsByType.TryGetValue(t, out var s) || s.buffType <= 0) continue;
				int a = mine.GetValueOrDefault(t), b = mate.GetValueOrDefault(t);
				bool inf = infOn && (a >= need || a + b >= need);
				rows.Add((t, s.Name, Lang.GetBuffName(s.buffType), a, b, inf, p.HasBuff(s.buffType), inf ? null : CraftOf(p, t)));
			}
			var infinite = rows.Where(r => r.Inf).Select(r => r.Name).ToList();
			var close = rows.Where(r => !r.Inf && r.Mine + r.Mate > 0).OrderBy(r => need - r.Mine - r.Mate)
				.Select(r => $"{r.Name}(还差{need - r.Mine - r.Mate}{(r.C?.Exists == true && r.C.CanMake > 0 ? $",现在能做{r.C.CanMake}" : "")})").ToList();
			var makeNow = rows.Where(r => !r.Inf && r.Mine + r.Mate == 0 && r.C?.Exists == true && r.C.CanMake > 0).Select(r => $"{r.Name}(能做{r.C.CanMake})").ToList();

			// ── 放置物 ──
			var stRows = new List<(string Name, int Item, string Buff, bool Mine, string MateName, bool Covered, bool Active, Craft C, string Hint)>();
			var buffHave = new HashSet<int>();
			var entries = BuffStations.Entries.ToList();
			var mineOf = new Dictionary<(int, int), bool>();
			var mateOf = new Dictionary<(int, int), string>();
			foreach (var (tile, style, _) in entries)
			{
				bool m = Stock(p).Any(it => Places(it, tile, style));
				string who = null;
				for (int i = 0; i < Main.maxPlayers && who == null; i++)
				{
					var o = Main.player[i];
					if (i == Main.myPlayer || o == null || !o.active || (p.team != 0 && o.team != p.team)) continue;
					if (o.inventory.Take(58).Any(it => Places(it, tile, style))) who = o.name;
				}
				mineOf[(tile, style)] = m; mateOf[(tile, style)] = who;
				if (m || who != null) buffHave.Add(StationBuff(tile, style));
			}
			foreach (var (tile, style, name) in entries)
			{
				int buff = StationBuff(tile, style);
				bool m = mineOf[(tile, style)];
				string who = mateOf[(tile, style)];
				bool covered = buffHave.Contains(buff);
				int item = StationItem(tile, style);
				var c = covered || item == 0 ? null : CraftOf(p, item);
				stRows.Add((name, item, buff > 0 ? Lang.GetBuffName(buff) : "", m, who, covered, buff > 0 && p.HasBuff(buff), c, StationHint(tile)));
			}
			var stHave = stRows.Where(r => r.Mine || r.MateName != null).Select(r => r.Name + (r.Mine ? "" : $"({r.MateName}身上)")).ToList();
			var stCovered = stRows.Where(r => r.Covered && !r.Mine && r.MateName == null).Select(r => r.Name).ToList();
			var stMissing = stRows.Where(r => !r.Covered).Select(r => r.Name + (r.C?.Exists == true ? (r.C.CanMake > 0 ? "(现在能做)" : "(能合成,缺材料)") : r.Hint.Length > 0 ? $"({r.Hint})" : "(合成不了)")).ToList();

			string summary = (infOn ? $"无尽门槛 {need} 瓶(两人合计)。" : "「更好的体验」的无尽药水没开(或没装)。")
				+ $"已无尽:{(infinite.Count > 0 ? string.Join("、", infinite) : "无")}。"
				+ (close.Count > 0 ? $"有一些但不够:{string.Join("、", close.Take(12))}。" : "")
				+ (makeNow.Count > 0 ? $"没有、但现在材料够做:{string.Join("、", makeNow.Take(10))}。" : "")
				+ $"放置物已有:{(stHave.Count > 0 ? string.Join("、", stHave) : "无")}"
				+ (stCovered.Count > 0 ? $"(同 buff 已有,不用再做:{string.Join("、", stCovered)})" : "") + "。"
				+ $"放置物还没有:{(stMissing.Count > 0 ? string.Join("、", stMissing) : "无")}。";

			var sb = new StringBuilder(4096);
			sb.Append("{\"ok\":true,\"improvegame\":").Append(ImproveBags.Loaded ? "true" : "false")
			  .Append(",\"infinite_on\":").Append(infOn ? "true" : "false").Append(",\"need\":").Append(need)
			  .Append(",\"summary\":").Append(Q(summary))
			  .Append(",\"infinite\":[").Append(string.Join(",", infinite.Select(Q))).Append(']')
			  .Append(",\"close\":[").Append(string.Join(",", close.Select(Q))).Append(']')
			  .Append(",\"make_now\":[").Append(string.Join(",", makeNow.Select(Q))).Append(']')
			  .Append(",\"stations_have\":[").Append(string.Join(",", stHave.Select(Q))).Append(']')
			  .Append(",\"stations_missing\":[").Append(string.Join(",", stMissing.Select(Q))).Append(']');
			if (detail)
			{
				sb.Append(",\"potions\":[");
				bool first = true;
				foreach (var r in rows.OrderByDescending(r => r.Inf).ThenByDescending(r => r.Mine + r.Mate))
				{
					if (!first) sb.Append(','); first = false;
					sb.Append("{\"id\":").Append(r.Type).Append(",\"name\":").Append(Q(r.Name)).Append(",\"buff\":").Append(Q(r.Buff))
					  .Append(",\"mine\":").Append(r.Mine).Append(",\"mate\":").Append(r.Mate).Append(",\"total\":").Append(r.Mine + r.Mate)
					  .Append(",\"infinite\":").Append(r.Inf ? "true" : "false").Append(",\"active\":").Append(r.Active ? "true" : "false");
					if (!r.Inf) { sb.Append(",\"short\":").Append(Math.Max(0, need - r.Mine - r.Mate)); AppendCraft(sb, r.C); }
					sb.Append('}');
				}
				sb.Append("],\"stations\":[");
				first = true;
				foreach (var r in stRows)
				{
					if (!first) sb.Append(','); first = false;
					sb.Append("{\"name\":").Append(Q(r.Name)).Append(",\"item\":").Append(r.Item).Append(",\"buff\":").Append(Q(r.Buff))
					  .Append(",\"mine\":").Append(r.Mine ? "true" : "false").Append(",\"mate\":").Append(r.MateName == null ? "null" : Q(r.MateName))
					  .Append(",\"buff_covered\":").Append(r.Covered ? "true" : "false").Append(",\"active\":").Append(r.Active ? "true" : "false");
					if (!r.Covered)
					{
						if (r.C != null) AppendCraft(sb, r.C); else sb.Append(",\"craftable\":false");
						if (r.Hint.Length > 0) sb.Append(",\"how\":").Append(Q(r.Hint));
					}
					sb.Append('}');
				}
				sb.Append(']');
			}
			sb.Append(",\"note\":").Append(Q("数量含背包、药水袋、存钱罐(小鲸鱼)/保险箱/护卫熔炉/虚空袋;家里箱子不算。放置物带在身上(含小鲸鱼)就生效,同一种 buff 有一样就够。材料要拿到背包里才能合成"));
			return sb.Append('}').ToString();
		}
	}
}
