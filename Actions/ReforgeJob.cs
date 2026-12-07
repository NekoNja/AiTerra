using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Audio;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【哥布林工匠重铸到目标前缀】(11-06 主播:重铸要有能直接用的接口)。
	// /npc_reforge 一次只刷一下、还得自己先走过去开对话;这里一条龙:
	//   找哥布林 → 走过去 → 开对话和重铸栏 → 每半秒刷一次(原版音效和飘字) → 刷到目标就停;超预算、超次数、钱不够也停。
	// 目标不给就用这件东西能刷出来的价值最高的前缀(远程一般是虚幻、魔法神话、近战传奇或神级)。
	// 饰品最好的一档有好几个价值一样的(守护/险恶/幸运/迅速/狂暴/奥秘),不给目标就是这几个哪个都算
	public static class ReforgeJob
	{
		enum Ph { Idle, Walk, Roll, Done }
		static Ph _ph = Ph.Idle;
		static int _who = -1, _tries, _walks, _wait, _maxTries, _startPrefix;
		static long _budget, _spent;
		static Item _item;
		static string _where = "", _name = "";
		static readonly HashSet<int> _targets = new();
		static readonly HashSet<int> _second = new();   // 次一档(没算进目标的),刷到了在状态里数出来
		static int _secondHits;
		static readonly List<string> _history = new();
		const int RollEvery = 30;     // 半秒一下,观众看得见每次刷出来什么
		const int MaxWalks = 4;       // 哥布林会走动,最多重新走过去这么多趟
		const int DefaultMaxTries = 30;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Roll;

		// ── 前缀名字 ──
		public static string PrefixName(int id)
		{
			if (id <= 0) return "无前缀";
			// 有几个原版前缀没有显示名(比如 Legendary2,泰拉棱镜那类专用的),退回英文内部名
			string name = id < PrefixID.Count ? Lang.prefix[id].Value : PrefixLoader.GetPrefix(id)?.DisplayName?.Value;
			if (!string.IsNullOrWhiteSpace(name)) return name;
			return id < PrefixID.Count && PrefixID.Search.TryGetName(id, out string en) ? en : PrefixLoader.GetPrefix(id)?.Name ?? "#" + id;
		}

		internal static IEnumerable<string> PrefixKeys(int id)
		{
			yield return PrefixName(id);
			if (id < PrefixID.Count && PrefixID.Search.TryGetName(id, out string en)) yield return en;
			var mp = id >= PrefixID.Count ? PrefixLoader.GetPrefix(id) : null;
			if (mp != null) { yield return mp.Name; yield return mp.FullName; }
		}

		// 这件东西刷得出来的前缀,和其中价值最高的那一档
		// GetRollablePrefixes 不是 public,挨个问 CanRollPrefix(和原版随机重铸用的同一个判断)
		// UnloadedPrefix 是 tML 给"模组被卸载了的前缀"占位的,不是真前缀
		internal static int[] Rollable(Item item) => Enumerable.Range(1, Math.Max(0, PrefixLoader.PrefixCount - 1))
			.Where(id => item.CanRollPrefix(id) && PrefixLoader.GetPrefix(id)?.Name != "UnloadedPrefix").ToArray();

		internal static List<int> Best(Item item, int[] rollable)
		{
			var value = new Dictionary<int, int>();
			foreach (int id in rollable)
			{
				var c = item.Clone();
				c.ResetPrefix();
				if (c.Prefix(id) && c.prefix == id) value[id] = c.value;
			}
			if (value.Count == 0) return new List<int>();
			int top = value.Values.Max();
			return value.Where(kv => kv.Value == top).Select(kv => kv.Key).ToList();
		}

		// 按价值从高到低分档(同价值一档),[0] 就是 Best
		internal static List<List<int>> Tiers(Item item, int[] rollable)
		{
			var value = new Dictionary<int, int>();
			foreach (int id in rollable)
			{
				var c = item.Clone();
				c.ResetPrefix();
				if (c.Prefix(id) && c.prefix == id) value[id] = c.value;
			}
			return value.GroupBy(kv => kv.Value).OrderByDescending(g => g.Key).Select(g => g.Select(kv => kv.Key).ToList()).ToList();
		}

		// 【常见叫法】(11-20 联机第六天 鱼:/reforge 写"传说",中文原版叫"传奇",报 prefix_not_possible)。
		// 去掉末尾的"的",再把几种常见的说法换成原版英文内部名(PrefixKeys 认英文)
		internal static string Alias(string t)
		{
			t = (t ?? "").Trim();
			if (t.Length > 1 && t.EndsWith("的")) t = t.Substring(0, t.Length - 1);
			return t.ToLowerInvariant() switch
			{
				"传说" or "传说级" or "legend" => "Legendary",
				"神级" => "Godly",
				"虚幻" => "Unreal",
				"神话" => "Mythical",
				"前两档" or "前二档" or "次好" or "top2" or "top_2" => "top2",
				_ => t,
			};
		}

		// 找要重铸的东西:背包 0~57 格,再找身上的饰品栏
		static bool FindItem(Player p, string spec, int slot, out Item item, out string where)
		{
			item = null; where = "";
			if (slot >= 0)
			{
				if (slot < 58) { item = p.inventory[slot]; where = $"背包第{slot}格"; }
				return item != null && !item.IsAir;
			}
			if (string.IsNullOrWhiteSpace(spec)) return false;
			spec = spec.Trim();
			bool isId = int.TryParse(spec, out int id);
			// 【名字一模一样的优先】(11-18 联机第四天 /stash_take "石块"→猩红石块 那类问题,这里一并改):
			// 先整个背包+饰品栏找名字相等的,找不到再按包含找,包含的挑名字最短的
			bool Exact(Item it) => it != null && !it.IsAir && (isId ? it.type == id
				: it.Name == spec || it.AffixName() == spec || Lang.GetItemNameValue(it.type) == spec);
			bool Part(Item it) => it != null && !it.IsAir && !isId && (it.Name.Contains(spec) || Lang.GetItemNameValue(it.type).Contains(spec));
			for (int i = 0; i < 58; i++) if (Exact(p.inventory[i])) { item = p.inventory[i]; where = $"背包第{i}格"; return true; }
			for (int i = 3; i < 10 && i < p.armor.Length; i++) if (Exact(p.armor[i])) { item = p.armor[i]; where = $"饰品栏第{i - 2}格"; return true; }
			int bestLen = int.MaxValue;
			for (int i = 0; i < 58; i++)
				if (Part(p.inventory[i]) && p.inventory[i].Name.Length < bestLen) { bestLen = p.inventory[i].Name.Length; item = p.inventory[i]; where = $"背包第{i}格"; }
			for (int i = 3; i < 10 && i < p.armor.Length; i++)
				if (Part(p.armor[i]) && p.armor[i].Name.Length < bestLen) { bestLen = p.armor[i].Name.Length; item = p.armor[i]; where = $"饰品栏第{i - 2}格"; }
			return bestLen < int.MaxValue;
		}

		static bool StillHave(Player p) =>
			p.inventory.Take(58).Any(it => ReferenceEquals(it, _item)) || p.armor.Skip(3).Take(7).Any(it => ReferenceEquals(it, _item));

		static int FindGoblin(Player p)
		{
			int best = -1; float bd = float.MaxValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.type != NPCID.GoblinTinkerer) continue;
				float d = Vector2.Distance(p.Center, n.Center);
				if (d < bd) { bd = d; best = i; }
			}
			return best;
		}

		public static string Money(long copper)
		{
			if (copper <= 0) return "0铜";
			long pl = copper / 1000000, g = copper / 10000 % 100, s = copper / 100 % 100, c = copper % 100;
			var sb = new StringBuilder();
			if (pl > 0) sb.Append(pl).Append("铂");
			if (g > 0) sb.Append(g).Append("金");
			if (s > 0) sb.Append(s).Append("银");
			if (c > 0 && pl == 0) sb.Append(c).Append("铜");
			return sb.ToString();
		}

		static string J(string s) => HttpServerSystem.JsonEscPublic(s);
		static string Names(IEnumerable<int> ids) => "[" + string.Join(",", ids.Select(i => "\"" + J(PrefixName(i)) + "\"")) + "]";

		// 【能拆合的提示改用微光、单价会涨】(11-27 联机第五天 鱼 9:刷悬浮板花了 95 金没出险恶,微光拆合第 20 轮就出了、不花钱;
		// 克刷狱火叉 7 次花 81 金,后几次单价从 10 金涨到 18 金)。
		// 原版重铸单价 = 物品现在的价值(含前缀加成)× NPC 心情 / 3(有优惠卡再 ×0.8),所以刷到的前缀越好下一次越贵。
		// 能不能拆合照 ShimmerReroll recraft 模式开工前的检查:不能叠、微光里是拆成材料、拆它的配方正好合回一件它自己、合回来的配方条件满足。
		// 只看物品本身;微光在哪、台子在不在 /shimmer_reroll 自己会查
		static readonly System.Reflection.MethodInfo EquivMI = typeof(Item).GetMethod("GetShimmerEquivalentType", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
		internal static bool CanShimmerReroll(Item item, out string becomes)
		{
			becomes = "";
			try
			{
				// 12-03:Port145 堆叠把饰品/武器 maxStack 改成 9999(带 AllowReforgeForStackableItem),按 CanHavePrefixes 判,别看 maxStack
				if (item == null || item.IsAir || !item.CanHavePrefixes()) return false;
				string pv = ShimmerItems.Preview(item.type, 1);
				if (!pv.StartsWith("拆成")) return false;
				var probe = new Item(); probe.SetDefaults(item.type);
				int eq = EquivMI?.Invoke(probe, null) is int v ? v : probe.type;
				int r = Terraria.GameContent.ShimmerTransforms.GetDecraftingRecipeIndex(eq);
				if (r < 0) return false;
				var rec = Main.recipe[r];
				if (rec.createItem.type != item.type || rec.createItem.stack != 1) return false;
				if (rec.Conditions.Any(c => !c.IsMet())) return false;
				becomes = pv;
				return true;
			}
			catch { return false; }
		}

		// 这件东西各前缀下重铸一次要多少(最便宜 ~ 最贵)
		static (int lo, int hi) PriceRange(Player p, Item item, int[] rollable)
		{
			int lo = int.MaxValue, hi = 0;
			foreach (int id in rollable)
			{
				var c = item.Clone();
				c.ResetPrefix();
				if (!c.Prefix(id) || c.prefix != id) continue;
				int pr = NpcInteraction.ReforgePrice(p, c);
				lo = Math.Min(lo, pr); hi = Math.Max(hi, pr);
			}
			return lo == int.MaxValue ? (0, 0) : (lo, hi);
		}

		static string _shimmerTip = "";
		static int _firstPrice, _maxPrice;

		// 停下没刷到时补在原因后面:单价涨了多少、能不能改用微光
		static string FailTip()
		{
			string s = "";
			if (_maxPrice > _firstPrice && _firstPrice > 0) s += $";单价从 {Money(_firstPrice)} 涨到 {Money(_maxPrice)}(重铸价按物品现在的价值算,前缀越好越贵)";
			if (_shimmerTip.Length > 0) s += ";" + _shimmerTip;
			return s;
		}

		// quote = 只看看:能刷哪些、最好的是哪些、一次多少钱,不走不刷
		public static bool Start(string spec, int slot, string target, long budget, int maxTries, bool quote, out string why, out string json, string accept = null)
		{
			why = ""; json = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning && !quote) { why = "busy"; return false; }
			if (!FindItem(p, spec, slot, out var item, out string where)) { why = "no_item"; return false; }
			if (!NpcInteraction.CanReforge(item)) { why = "not_reforgeable"; return false; }
			int[] rollable = Rollable(item);
			if (rollable.Length == 0) { why = "no_rollable_prefix"; return false; }
			var best = Best(item, rollable);
			int price = NpcInteraction.ReforgePrice(p, item);

			var targets = new HashSet<int>();
			var tiers = Tiers(item, rollable);
			var second = tiers.Count > 1 ? tiers[1] : new List<int>();
			var tokens = (target ?? "").Split(new[] { '|', ',', '，', '、', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(Alias).ToList();
			// accept:次一档也能接受,刷到就停(11-20 bug 11:目标只给最好一档,中间刷出致命/恶魔也不停,海啸 17 次 1 铂 47 金)
			var acceptTokens = (accept ?? "").Split(new[] { '|', ',', '，', '、', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(Alias).ToList();
			bool top2 = tokens.Remove("top2");
			if (acceptTokens.Remove("top2")) top2 = true;
			if (tokens.Count == 0 || tokens.Any(t => t is "best" or "最好" or "最佳"))
				foreach (int b in best) targets.Add(b);
			if (top2) foreach (int s in second) targets.Add(s);
			foreach (string t in tokens.Where(t => t is not ("best" or "最好" or "最佳")).Concat(acceptTokens))
				{
					var hit = rollable.Where(id => PrefixKeys(id).Any(k => string.Equals(k, t, StringComparison.OrdinalIgnoreCase))).ToList();
					if (hit.Count == 0)
					{
						why = "prefix_not_possible";
						json = $"\"prefix\":\"{J(t)}\",\"possible\":{Names(rollable)},\"best\":{Names(best)}";
						return false;
					}
					foreach (int h in hit) targets.Add(h);
				}

			json = $"\"item\":\"{J(ItemNames.Full(item))}\",\"where\":\"{J(where)}\",\"prefix\":\"{J(PrefixName(item.prefix))}\",\"price\":{price},\"price_text\":\"{Money(price)}\""
				+ $",\"target\":{Names(targets)},\"best\":{Names(best)},\"second_tier\":{Names(second)},\"possible\":{Names(rollable)}";
			// 只等最好一档时提醒:大概要刷几次、次一档是哪些、怎么让它刷到次一档也停(11-20 bug 11)
			if (second.Count > 0 && !second.Any(targets.Contains))
			{
				int expect = (int)Math.Ceiling(rollable.Length / (double)Math.Max(1, targets.Count));
				string tgtNames = string.Join("/", targets.Select(PrefixName)), secNames = string.Join("|", second.Select(PrefixName));
				string tip = "只等 " + tgtNames + ";按种数粗算平均约 " + expect + " 次(一次 " + Money(price) + ")。次一档 " + secNames
					+ " 刷到不会停;想刷到次一档也停,加 accept:\"" + secNames + "\" 或 target:\"top2\"";
				json += ",\"tip\":\"" + J(tip) + "\"";
			}
			// 11-27:单价会随前缀涨;能在微光拆合的提示改用 /shimmer_reroll(不花钱)
			var (plo, phi) = PriceRange(p, item, rollable);
			if (phi > plo)
				json += ",\"price_range\":[" + plo + "," + phi + "],\"price_note\":\"" + J($"重铸一次的价按物品现在的价值算,前缀越好越贵:这件 {Money(plo)}(最差的前缀)~ {Money(phi)}(最好的前缀),现在一次 {Money(price)};刷到好前缀以后再刷会更贵") + "\"";
			string tgtWant = string.Join("|", (targets.Count > 0 ? (IEnumerable<int>)targets : best).Select(PrefixName));
			string itemArg = Lang.GetItemNameValue(item.type);
			string shimmerTip = CanShimmerReroll(item, out string becomes)
				? $"这件能在微光里拆了再合(合成随机词条,不花钱,{becomes}):/shimmer_reroll {{\"item\":\"{itemArg}\",\"want\":\"{tgtWant}\",\"go\":true}} 免费刷,省得花重铸钱"
				: "";
			if (shimmerTip.Length > 0) json += ",\"shimmer_reroll\":\"" + J(shimmerTip) + "\"";
			if (quote) return true;

			if (targets.Contains(item.prefix)) { why = "already_target"; return false; }
			int who = FindGoblin(p);
			if (who < 0)
			{
				why = "no_goblin_tinkerer";
				// 11-20 鱼:哥布林死了没入口。救过(savedGoblin)的死了会自己回来,不用再去地下救
				// 12-02 鱼13:救出来以后 reforge 还说没有工匠 —— 分清三种:还被绑着(105)/已救但现在没活的(死了等原版搬入)/从没救过
				int bound = -1;
				for (int i = 0; i < Main.maxNPCs; i++) if (Main.npc[i].active && Main.npc[i].type == NPCID.BoundGoblin) { bound = i; break; }
				string gh;
				if (bound >= 0)
				{
					var b = Main.npc[bound];
					int bx = (int)(b.Center.X / 16), by = (int)(b.Center.Y / 16);
					gh = $"哥布林工匠还被绑着,在 ({bx},{by}),离你 {(int)(Vector2.Distance(p.Center, b.Center) / 16)} 格:先 /rescue_npc 去点一下救出来(救出来当场就能重铸,不用等他搬家)";
					json += $",\"bound_goblin\":{{\"npc_id\":{bound},\"x\":{bx},\"y\":{by}}},\"next\":\"/rescue_npc\"";
				}
				else if (NPC.savedGoblin)
				{
					bool day = Main.dayTime;
					gh = "哥布林工匠已经救过,但世界里现在没有活着的工匠(多半是被打死了)。不用再去地下救:原版只在白天、大约每 2 分钟检查一次搬入,"
						+ "有空的合格房子他就重新出现在房子里" + (day ? "(现在是白天,有空房的话几分钟内会来)" : $"(现在是夜里,要等天亮,还有约 {(int)((32400 - Main.time) / 60)} 秒)")
						+ ";/npc_homes 看 missing 和有没有空房";
					json += $",\"saved\":true,\"waiting_move_in\":true,\"is_day\":{(day ? "true" : "false")}";
				}
				else gh = "世界里没有哥布林工匠,也没救过:他被绑在地下洞穴层(哥布林入侵打过之后才刷),找到后 /rescue_npc 救出来就能重铸";
				json += $",\"hint\":\"{J(gh)}\"";
				return false;
			}
			// 【不给预算时默认封顶】(11-19 联机第五天,鱼:"4 铂砸光只换来一个残暴";鱼的 tb_call 没带 budget_gold,预算不限、30 次 4铂44金)。
			// 不给 budget/budget_gold 时预算 = 能花的钱的 25%,夹在 20 金 ~ 1 铂之间;要多花就明写 budget_gold
			if (budget <= 0)
			{
				long money = Shop.Money(p);
				budget = System.Math.Clamp(money / 4, 20L * 10000, 100L * 10000);
				json += $",\"default_budget\":{budget},\"default_budget_text\":\"{Money(budget)}(没给 budget_gold,按身上钱的 1/4 封顶;要多刷就写 budget_gold)\"";
			}
			if (budget > 0 && price > budget) { why = "budget_too_low"; return false; }
			if (!p.CanAfford(price)) { why = "insufficient_funds"; return false; }

			_item = item; _where = where; _name = item.Name; _who = who; _startPrefix = item.prefix;
			_targets.Clear(); foreach (int t in targets) _targets.Add(t);
			_second.Clear(); foreach (int s in second) if (!targets.Contains(s)) _second.Add(s);
			_secondHits = 0;
			_budget = budget; _maxTries = maxTries > 0 ? maxTries : DefaultMaxTries;
			_tries = 0; _walks = 0; _wait = 0; _spent = 0; _history.Clear();
			_shimmerTip = shimmerTip; _firstPrice = 0; _maxPrice = 0;
			Outcome = "running"; Reason = "";
			_ph = Ph.Walk;
			DiagLog.Write($"[reforge] 开始:{ItemNames.Full(item)}({where}) 目标 {string.Join("/", targets.Select(PrefixName))} 一次 {Money(price)} 预算 {(budget > 0 ? Money(budget) : "不限")} 最多 {_maxTries} 次");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk && RecedingNav.Active) RecedingNav.Stop();
			if (_ph == Ph.Walk && PylonRoute.IsRunning) PylonRoute.Stop("重铸叫停");
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			var p = Main.LocalPlayer;
			if (_ph == Ph.Roll && p != null && p.talkNPC == _who)
			{
				Main.InReforgeMenu = false;
				if (!BotShop.TryClose(out _)) p.SetTalkNPC(-1);
			}
			if (_tries > 0 && p != null) ActionTags.Lines("reforge", $"重铸 {_tries} 次,共花 {ActionTags.Coins(_spent)},{ActionTags.Left(p)}");
			_ph = Ph.Done;
			Outcome = outcome; Reason = reason;
			DiagLog.Write($"[reforge] 结束 {outcome} {reason} 刷了 {_tries} 次 花了 {Money(_spent)} 现在是 {(_item != null ? ItemNames.Full(_item) : "?")}");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (!StillHave(p)) { Finish("failed", $"{_name} 不在身上了"); return; }
			var npc = _who >= 0 ? Main.npc[_who] : null;
			if (npc == null || !npc.active || npc.type != NPCID.GoblinTinkerer)
			{
				_who = FindGoblin(p);
				if (_who < 0) { Finish("failed", "哥布林工匠不见了"); return; }
				npc = Main.npc[_who];
			}

			if (_ph == Ph.Walk)
			{
				// 坐晶塔那一段 RecedingNav 不算 Active(PylonTravel 自己走去塔、传送),也要等,不然又发一趟寻路把坐塔顶掉
				if (RecedingNav.Active || PylonRoute.IsRunning) return;
				if (BotShop.InTalkRange(p, npc))
				{
					var talk = NpcInteraction.Talk(npc);
					if (talk.Status != 200) { Finish("failed", "开不了对话:" + talk.Body); return; }
					NpcInteraction.Choose(npc, "reforge", false, null);
					_ph = Ph.Roll; _wait = 0;
					DiagLog.Write($"[reforge] 到哥布林旁边了,开重铸");
					return;
				}
				if (_walks >= MaxWalks) { Finish("failed", $"走不到哥布林那里({RecedingNav.LastStop})"); return; }
				_walks++;
				// 【远路坐晶塔】(11-11 主播:"重铸系统没有接入晶塔")。resumable 才会被 PylonRoute 拦下来比一比要不要坐塔
				// (哥布林在 250 格外、坐塔短三成才坐);以前不带,重铸去找哥布林一律走过去
				RecedingNav.Start((int)(npc.Center.X / 16f), (int)(npc.Center.Y / 16f), RecedingNav.Mode.Near, resumable: true);
				return;
			}

			// Roll:对话被关了(被打断、哥布林走开了)就重新走过去
			if (p.talkNPC != npc.whoAmI) { _ph = Ph.Walk; DiagLog.Write("[reforge] 对话被关了,重新过去"); return; }
			if (++_wait < RollEvery) return;
			_wait = 0;

			// 11-27:没刷到停下时补上"单价涨了多少、能改用 /shimmer_reroll 免费刷"(FailTip)
			if (_tries >= _maxTries) { Finish("failed", $"刷了 {_tries} 次没刷到(花了 {Money(_spent)})" + FailTip()); return; }
			int price = NpcInteraction.ReforgePrice(p, _item);
			if (price < 0) { Finish("failed", "invalid_price"); return; }
			if (_firstPrice == 0) _firstPrice = price;
			_maxPrice = Math.Max(_maxPrice, price);
			if (_budget > 0 && _spent + price > _budget) { Finish("failed", $"预算用完(已花 {Money(_spent)},再刷一次要 {Money(price)})" + FailTip()); return; }
			if (!p.CanAfford(price) || !p.BuyItem(price)) { Finish("failed", $"钱不够(再刷一次要 {Money(price)})" + FailTip()); return; }
			_spent += price; _tries++;

			NpcInteraction.ApplyReforge(_item);
			SoundEngine.PlaySound(SoundID.Item37, p.position);
			// 原版重铸界面冒字之前先把物品坐标放到人身上(上浮名字从物品坐标出生)。背包里的物品坐标是 (0,0),
			// 以前没设,名字飘在地图左上角,画面上一直看不到原版重铸特效(11-18 查出)
			_item.position = p.Center - _item.Size / 2f;
			PopupText.NewText(PopupTextContext.ItemReforge, _item, _item.stack, true);
			string got = PrefixName(_item.prefix);
			// 头顶显示(11-18 主播):重铸本身用原版特效(上面那条);刷完在 Finish 里写一共刷几次、花多少、还剩多少(刷的时候不写,免得和原版字挤在一起)
			ActionTags.ReforgePopup(_item);   // 原版那条上浮名字(上面 PopupText)联机时也让对方看到
			_history.Add(got);
			if (_second.Contains(_item.prefix)) _secondHits++;
			if (_targets.Contains(_item.prefix)) { Finish("done", $"第 {_tries} 次刷到 {got}"); return; }
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder("{\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"phase\":\"").Append(_ph).Append('"')
				.Append(",\"item\":\"").Append(J(_item != null ? ItemNames.Full(_item) : "")).Append('"')
				.Append(",\"where\":\"").Append(J(_where)).Append('"')
				.Append(",\"from\":\"").Append(J(PrefixName(_startPrefix))).Append('"')
				.Append(",\"now\":\"").Append(J(_item != null ? PrefixName(_item.prefix) : "")).Append('"')
				.Append(",\"target\":").Append(Names(_targets))
				.Append(",\"second_tier_hits\":").Append(_secondHits)
				.Append(",\"tries\":").Append(_tries).Append(",\"max_tries\":").Append(_maxTries)
				.Append(",\"spent\":").Append(_spent).Append(",\"spent_text\":\"").Append(Money(_spent)).Append('"')
				.Append(",\"budget_text\":\"").Append(_budget > 0 ? Money(_budget) : "不限").Append('"')
				.Append(",\"history\":[").Append(string.Join(",", _history.TakeLast(30).Select(h => "\"" + J(h) + "\""))).Append(']')
				// 11-27:能拆合的给出 /shimmer_reroll 的写法(免费);单价第一次 / 最高
				.Append(",\"shimmer_reroll\":\"").Append(J(_shimmerTip)).Append('"')
				.Append(",\"first_price_text\":\"").Append(Money(_firstPrice)).Append("\",\"max_price_text\":\"").Append(Money(_maxPrice)).Append('"')
				.Append(",\"reason\":\"").Append(J(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
