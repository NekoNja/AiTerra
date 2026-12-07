using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 各路由共用的小工具:主线程跑活、读请求参数、拼 JSON,以及合成/穿戴/拿在手上这几类回包
	public partial class HttpServerSystem
	{
		public static string JsonEscPublic(string s) => JsonEsc(s);
		public static int ResolveItemNamePublic(string raw) => ResolveItemName(raw);

		// ═════════════ 主线程执行 ═════════════
		// 背包、配方表、地形主线程每帧在读写,HTTP 线程直接动会撞车:排到主线程,做完再回话。
		// 等超时了(游戏暂停、还没进世界)就撤单——撤掉的活以后不许再偷偷跑
		internal static bool OnMain<T>(Func<T> work, out T result, int timeoutMs = 3000)
		{
			// 已经在主线程(AgentTools 直接调 Dispatch):再排队就是自己等自己
			if (MainThread.IsCurrent)
			{
				result = work();
				return true;
			}
			var job = new MainThreadJob<T>(work);
			_mainWork.Enqueue(job.Run);
			return job.Await(timeoutMs, out result);
		}

		sealed class MainThreadJob<T>
		{
			const int Waiting = 0, Running = 1, Withdrawn = 2;
			readonly Func<T> _work;
			readonly ManualResetEventSlim _finished = new();
			int _state = Waiting;
			T _value;
			ExceptionDispatchInfo _error;

			public MainThreadJob(Func<T> work) => _work = work;

			// 主线程上调;已经撤单就什么也不做
			public void Run()
			{
				if (Interlocked.CompareExchange(ref _state, Running, Waiting) != Waiting) return;
				try { _value = _work(); }
				catch (Exception e) { _error = ExceptionDispatchInfo.Capture(e); }
				finally { _finished.Set(); }
			}

			// 超时还没开工就撤单返回 false;已经开工就等它做完(异常原样抛回 HTTP 线程)
			public bool Await(int timeoutMs, out T result)
			{
				result = default;
				bool inTime = _finished.Wait(timeoutMs);
				if (!inTime && Interlocked.CompareExchange(ref _state, Withdrawn, Waiting) == Waiting) return false;
				_finished.Wait();
				_error?.Throw();
				result = _value;
				return true;
			}
		}

		// ═════════════ 读请求参数 ═════════════
		// 裸数字先认;agent 有时把数字写成字符串("4988"、"4988.0"),第二遍再认(11-18 联机第四天)
		static readonly string[] BodyIntShapes = { @"\s*:\s*(-?\d+)", @"\s*:\s*""\s*(-?\d+)(?:\.0+)?\s*""" };

		internal static int? BodyInt(string payload, string key)
		{
			string text = payload ?? "";
			foreach (string shape in BodyIntShapes)
			{
				var hit = Regex.Match(text, "\"" + key + "\"" + shape);
				if (hit.Success) return int.Parse(hit.Groups[1].Value);
			}
			return null;
		}

		// 字符串值走真正的 JSON 解析:中文名、带转义引号的名字正则抠不准
		static string BodyStr(string payload, string key)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var root = doc.RootElement;
				if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var value)) return null;
				return value.ValueKind == JsonValueKind.String ? value.GetString().Trim() : null;
			}
			catch (JsonException) { return null; }
		}

		// ═════════════ JSON 小工具 ═════════════
		static string JsonEsc(string s)
		{
			int n = s.Length;   // null 照样抛,调用方的 500 行为不变
			StringBuilder sb = null;
			for (int i = 0; i < n; i++)
			{
				string swap = s[i] switch
				{
					'\\' => "\\\\",
					'"' => "\\\"",
					'\n' => "\\n",
					'\r' => "\\r",
					'\t' => "\\t",
					_ => null,
				};
				if (swap == null) { sb?.Append(s[i]); continue; }
				sb ??= new StringBuilder(n + 8).Append(s, 0, i);
				sb.Append(swap);
			}
			return sb?.ToString() ?? s;
		}

		// 逐条整体替换(不是严格的反转义,"\\n" 会先被当成换行):老调用方依赖这个结果,别改成单遍解析
		static readonly (string Escaped, string Plain)[] JsonUnescSteps =
			{ (@"\n", "\n"), (@"\r", "\r"), (@"\t", "\t"), ("\\\"", "\""), (@"\\", "\\") };

		static string JsonUnesc(string s) => JsonUnescSteps.Aggregate(s, (acc, step) => acc.Replace(step.Escaped, step.Plain));

		static string QuoteEsc(string s) => "\"" + JsonEsc(s) + "\"";
		static string TrueFalse(bool b) => b ? "true" : "false";

		// "显示名/内部名",内部名查不到就只写显示名。给 LLM 看:失败一次就知道下回该发哪个
		static string NameWithInternalJson(string shown, int type)
		{
			string internalName = ItemID.Search.ContainsId(type) ? ItemID.Search.GetName(type) : "";
			return internalName.Length == 0 ? QuoteEsc(shown) : "\"" + JsonEsc(shown) + "/" + JsonEsc(internalName) + "\"";
		}

		// ═════════════ 钓鱼目标 ═════════════
		// /fish 的 until_item / crates。都没给 → goal=null(普通钓法);参数错 → 返回错误串
		static string FishGoalFrom(string payload, out FishGoal goal)
		{
			goal = null;
			var wanted = ReadUntilItemNames(payload);
			int crates = Math.Max(0, BodyInt(payload, "crates") ?? 0);
			if (wanted.Count == 0 && crates == 0) return null;

			var items = new List<int>();
			foreach (string name in wanted)
			{
				int type = ResolveItemName(name);
				if (type <= 0) return $"unknown_item: until_item 里的「{name}」认不出(写物品中文名或 id)";
				if (!items.Contains(type)) items.Add(type);
			}

			string crateSpec = BodyInt(payload, "crate") is int crateId ? crateId.ToString() : BodyStr(payload, "crate");
			HashSet<int> kinds = null;
			string crateLabel = "";
			bool anyCrate = string.IsNullOrWhiteSpace(crateSpec) || crateSpec is "any" or "all";
			if (!anyCrate)
			{
				kinds = Fishing.ResolveCrateKind(crateSpec, out crateLabel);
				if (kinds == null) return $"unknown_crate: crate「{crateSpec}」不是钓鱼匣子(写 天空匣/sky、丛林匣、木匣、铁匣、金匣…… 或者不写=任何匣子)";
			}

			bool keepClosed = Regex.IsMatch(payload ?? "", "\"open_crates\"\\s*:\\s*(false|0|\"false\")");
			goal = new FishGoal
			{
				Items = items.ToArray(),
				ItemLabel = string.Join("/", items.Select(t => Lang.GetItemNameValue(t))),
				Crates = crates,
				CrateKinds = kinds,
				CrateLabel = crateLabel,
				Open = !keepClosed,
				MaxSeconds = Math.Clamp(BodyInt(payload, "max_seconds") ?? 1800, 60, 7200),
			};
			return null;
		}

		// until_item 可以是数字、名字、数组,名字里还能用逗号/顿号/竖线隔开写好几个
		static List<string> ReadUntilItemNames(string payload)
		{
			var names = new List<string>();
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("until_item", out var spec)) return names;
				IEnumerable<JsonElement> entries = spec.ValueKind == JsonValueKind.Array ? spec.EnumerateArray().ToArray() : new[] { spec };
				foreach (var entry in entries)
				{
					if (entry.ValueKind == JsonValueKind.Number) names.Add(entry.GetRawText());
					else if (entry.ValueKind == JsonValueKind.String)
						names.AddRange(entry.GetString().Split(new[] { ',', '，', '、', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
				}
			}
			catch (JsonException) { }
			return names;
		}

		static string FishGoalText(FishGoal g)
		{
			var clauses = new List<string>(2);
			if (g.Items.Length > 0) clauses.Add("钓到 " + g.ItemLabel);
			if (g.Crates > 0)
			{
				string what = g.CrateLabel.Length > 0 ? g.CrateLabel : "匣子";
				clauses.Add((g.Open ? "开" : "钓") + $"够 {g.Crates} 个" + what);
			}
			string tail = g.Open ? ",钓上来的匣子边钓边开" : "";
			return string.Join(" 或 ", clauses) + $" 就停,最多 {g.MaxSeconds / 60} 分钟" + tail;
		}

		// ═════════════ 开工类接口 ═════════════
		delegate bool HarvestStarter(out string why);

		// 主线程上调一个"开工"函数,统一回包。timeoutMs:放宽半径要扫上百万格的给长一点
		static (int Status, string Body) HarvestStart(HarvestStarter start, int timeoutMs = 3000)
		{
			string why = "";
			if (!OnMain(() => start(out why), out bool started, timeoutMs))
				return (503, "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"主线程没响应,游戏可能暂停了\"}");
			return (200, started ? "{\"ok\":true}" : "{\"ok\":false,\"error\":" + QuoteEsc(why) + "}");
		}

		// /cactus、/chop {"cactus":N}:目标是身上一共攒到多少个
		static (int Status, string Body) CactusStart(string payload)
		{
			int? total = BodyInt(payload, "cactus") ?? BodyInt(payload, "count");
			int? more = BodyInt(payload, "more");
			string set = BodyStr(payload, "set");
			int radius = BodyInt(payload, "radius") ?? 300;   // 测试世界沙漠宽约 300 列,150 格内只找到 3 棵
			int preset = set == null ? -1 : CactusJob.Preset(set);
			if (set != null && preset < 0)
				return (400, "{\"ok\":false,\"error\":\"bad_set\",\"detail\":" + QuoteEsc("set 写 armor(盔甲三件 75 个)或 full(加仙人掌剑、镐 100 个)") + "}");

			string why = "";
			bool started = false;
			bool answered = OnMain(() =>
			{
				int want = more is int extra ? CactusJob.Have(Main.LocalPlayer) + extra : total ?? (preset > 0 ? preset : 75);
				started = CactusJob.Start(want, radius, out why);
				return true;
			}, out bool _, 8000);
			if (!answered) return (503, "{\"ok\":false,\"error\":\"game_busy\"}");
			return (200, started
				? "{\"ok\":true,\"note\":" + QuoteEsc("进度看 /cactus_status,结束推 task_done(task=cactus)") + "}"
				: "{\"ok\":false,\"error\":" + QuoteEsc(why) + "}");
		}

		// ═════════════ /craft ═════════════
		// 只在主线程调。中文名、英文显示名、内部名都认("Work Bench"→WorkBench);不只限当前能合的,
		// 否则身边没台子时只会报 item_not_found,看不出缺什么
		static (int Status, string Body) CraftAnswer(int itemId, string rawName, int amount, bool force = false)
		{
			int target = itemId >= 0 ? itemId : rawName.Length > 0 ? ResolveItemName(rawName) : -1;
			if (target < 0) return CraftUnknownAnswer(rawName, rawName.Length > 0);

			string hint = StationPlace.Hint(target);
			string hintJson = hint.Length == 0 ? "" : ",\"hint\":" + QuoteEsc(hint);
			if (!force && CraftRefusalJson(target, hintJson) is { } refusal) return (200, refusal);

			int crafted = CraftCoordinator.Craft(target, amount);
			// crafted 只数真进了背包的;要 96 进 0 也是失败,不能报 ok
			var tail = new StringBuilder()
				.Append(",\"wanted\":").Append(amount)
				.Append(",\"overflow\":").Append(CraftCoordinator.LastOverflow)
				.Append(",\"stop\":").Append(QuoteEsc(CraftCoordinator.LastStop))
				.Append(",\"free_slots\":").Append(FreeSlots())
				.Append(hintJson)
				.Append(CraftMadeItemsJson());
			// 合出永久提升(生命/魔力水晶之类):自动吃开着的话一两秒内就没了,先说清楚(12-02 鱼5)
			if (crafted > 0 && AutoConsume.IsUpgrade(target))
				tail.Append(",\"note\":").Append(QuoteEsc(AutoConsume.Enabled
					? "自动用消耗品(/auto_consume)开着:闲着(没活、身边没怪)时一两秒内会自己吃掉,不用再 /use_item;过两秒看 /state 的血/魔上限。在忙时 /use_item 会等手空了举起来吃"
					: "自动用消耗品关着,要 /use_item 吃"));
			string extra = tail.ToString();
			if (crafted >= amount)
				return (200, "{\"ok\":true,\"crafted\":" + crafted + ",\"in_slot\":" + PlaceAction.FindSlotById(target) + extra + "}");

			// MissingJson 顺带算出缺的材料种数和缺的台子,下面两个判断要在它之后读
			string missing = ",\"missing\":" + (CraftCoordinator.MissingJson(target) ?? "null") + ",\"available_names\":" + AvailableNamesJson();
			var stations = CraftCoordinator.LastMissingStations;
			bool stationOnly = CraftCoordinator.LastMissingItemKinds == 0 && stations.Count > 0;
			string stationJson = stations.Count == 0 ? ""
				: ",\"missing_station\":" + QuoteEsc(string.Join("、", stations)) + ",\"nearest_station\":" + CraftCoordinator.NearestStationsJson(Main.LocalPlayer);
			if (crafted > 0)
				return (200, "{\"ok\":false,\"error\":\"partial\",\"crafted\":" + crafted + extra + stationJson + missing + "}");

			string error = CraftCoordinator.LastStop == "inventory_full" ? "inventory_full" : stationOnly ? "missing_station" : "not_available";
			string stationNote = stationOnly ? ",\"note\":\"材料够,缺制作站:" + JsonEsc(string.Join("、", stations)) + "。走到它旁边(或先放一个)再合\"" : "";
			return (200, "{\"ok\":false,\"error\":\"" + error + "\",\"crafted\":0,\"item_id\":" + target + extra + stationJson + stationNote + missing + "}");
		}

		static (int Status, string Body) CraftUnknownAnswer(string rawName, bool named)
		{
			CraftCoordinator.Refresh();
			var sb = new StringBuilder("{\"error\":\"item_not_found\"");
			sb.Append(",\"name_matched\":").Append(TrueFalse(named));
			sb.Append(",\"available_count\":").Append(Main.numAvailableRecipes);
			// 背包满时一个配方都不算 available,available_count=0 看着像没材料
			sb.Append(",\"free_slots\":").Append(FreeSlots());
			sb.Append(",\"raw_name\":").Append(QuoteEsc(rawName));
			sb.Append(",\"similar_names\":").Append(SimilarNamesJson(rawName));
			// 模糊候选(名字+id),多个时让调用方挑(12-04 #45)
			sb.Append(",\"candidates\":").Append(named ? ItemFuzzy.CandidatesJson(rawName) : "[]");
			sb.Append(",\"available_names\":").Append(AvailableNamesJson());
			return (400, sb.Append('}').ToString());
		}

		// 不该合的两种情况(force:true 跳过):200 格内已有同种制作台(11-06 主播:别重复放);生命/魔力水晶已经吃满(11-24)
		static string CraftRefusalJson(int target, string hintJson)
		{
			if (StationPlace.IsStation(target, out int stationTile)
				&& StationPlace.FindExisting(Main.LocalPlayer, stationTile, StationPlace.ExistRadius) is { } near)
				return "{\"ok\":false,\"error\":\"station_exists\",\"item_id\":" + target + ",\"at\":[" + near.x + "," + near.y + "],\"dist\":" + near.dist
					+ ",\"tile\":" + QuoteEsc(near.name) + ",\"note\":\"" + StationPlace.ExistRadius + " 格内已经有了,走过去用;真要再做一个加 force:true\"" + hintJson + "}";

			bool crystal = target == ItemID.ManaCrystal || target == ItemID.LifeCrystal;
			if (!crystal || Main.LocalPlayer is not { } me || !AutoConsume.Maxed(me, target)) return null;
			string detail = target == ItemID.ManaCrystal
				? $"魔力已经吃满了(魔力水晶 {me.ConsumedManaCrystals}/9,上限 {me.statManaMax}),再合也吃不了,白花落星;要做给队友加 force:true"
				: $"生命水晶已经吃满了({me.ConsumedLifeCrystals}/15);要做给队友加 force:true";
			return "{\"ok\":false,\"error\":\"already_maxed\",\"item_id\":" + target + ",\"detail\":" + QuoteEsc(detail) + hintJson + "}";
		}

		// 合出来的每件带词条全名(11-26 主播:「恶魔 永夜刃」)
		static string CraftMadeItemsJson()
		{
			var made = CraftCoordinator.LastMade;
			if (made.Count == 0) return "";
			var entries = made.Select(m =>
			{
				string prefix = m.Prefix > 0 ? ",\"prefix\":" + QuoteEsc(ReforgeJob.PrefixName(m.Prefix)) : "";
				return "{\"name\":" + QuoteEsc(m.Name) + ",\"count\":" + m.Count + prefix + "}";
			});
			return ",\"made\":" + QuoteEsc(CraftCoordinator.MadeNames()) + ",\"made_items\":[" + string.Join(",", entries) + "]";
		}

		// ═════════════ 穿戴 ═════════════
		// armor 下标:0~2 护甲(头身腿),3~9 饰品,10~19 时装(10~12 对应头身腿)
		static bool NoItem(Item it) => it == null || it.IsAir;
		static bool LooksOnly(Item it) => it.vanity || it.defense <= 0;
		static bool FitsArmorPart(Item it, int part) => part switch
		{
			0 => it.headSlot >= 0,
			1 => it.bodySlot >= 0,
			_ => it.legSlot >= 0,
		};
		static int ArmorPartOf(Item it) => it.headSlot >= 0 ? 0 : it.bodySlot >= 0 ? 1 : it.legSlot >= 0 ? 2 : -1;

		// 换下来的东西放哪:先 10~49 主背包,再热键栏(别占武器的位置)。没有返回 -1
		static int FreeGearBagSlot(Player p)
		{
			foreach (int i in Enumerable.Range(10, 40).Concat(Enumerable.Range(0, 10)))
				if (NoItem(p.inventory[i])) return i;
			return -1;
		}

		// 护甲栏换下的是时装、对应时装栏又空着:挪过去,外观照旧(克 bug 15:开局换木甲把 Claude 时装换掉了)
		static string ParkReplacedInVanity(Player p, int part, Item replaced, int bagSlot)
		{
			int vanitySlot = 10 + part;
			p.armor[vanitySlot] = replaced;
			p.inventory[bagSlot] = new Item();
			DiagLog.Write($"[equip] 换下的 {replaced.Name} 是时装,挪进时装栏 armor[{vanitySlot}]");
			return ",\"replaced_to_vanity\":" + vanitySlot;
		}

		static bool CanParkInVanity(Player p, int part, Item replaced) =>
			LooksOnly(replaced) && 10 + part < p.armor.Length && NoItem(p.armor[10 + part]) && FitsArmorPart(replaced, part);

		static string EquipOkJson(int slot, string name, int armorSlot, string extraBefore, string replaced, string extraAfter) =>
			"{\"ok\":true,\"slot\":" + slot + ",\"name\":" + QuoteEsc(name) + ",\"armor_slot\":" + armorSlot + extraBefore + ",\"replaced\":" + QuoteEsc(replaced) + extraAfter + "}";

		// 只在主线程调。LLM 点不了背包(UIPI 会吞掉合成的鼠标事件),这里替它穿。
		// 饰品不交给原版挑格:armor[8]、[9] 要专家/大师才开,放进去不生效
		static (int Status, string Body) EquipAnswer(int slot, string replace = null, bool vanity = false)
		{
			var p = Main.LocalPlayer;
			if (slot < 0 || slot >= p.inventory.Length) return (400, "{\"ok\":false,\"error\":\"bad_slot\",\"slot\":" + slot + "}");
			var item = p.inventory[slot];
			if (NoItem(item)) return (200, "{\"ok\":false,\"error\":\"empty_slot\",\"slot\":" + slot + "}");

			if (item.accessory && AccessoryTarget(p, item, replace) is int accSlot)
				return EquipAccessory(p, slot, item, accSlot, replace);

			string name = item.Name ?? "";
			int part = ArmorPartOf(item);
			// {"vanity":true}:头身腿穿进时装栏(11-22 大师档 克 bug 15)
			if (vanity && part >= 0 && 10 + part < p.armor.Length)
				return EquipIntoVanity(p, slot, item, name, part);
			// 没写 vanity:头身腿一律进护甲栏自己换。原版见了 item.vanity 会塞进时装栏(12-03 第 5 条,蜜蜂帽)
			if (!vanity && part >= 0 && !item.accessory && part < p.armor.Length)
				return EquipIntoArmor(p, slot, item, name, part);
			return EquipViaVanilla(p, slot, item, name);
		}

		static (int Status, string Body) EquipAccessory(Player p, int slot, Item item, int accSlot, string replace)
		{
			if (accSlot == -3)
				return (200, "{\"ok\":false,\"error\":\"accessories_full\",\"detail\":" + QuoteEsc("饰品栏都戴满了,没换。用 replace 点名换下哪一件") + ",\"worn\":" + WornAccessoriesJson(p) + "}");
			if (accSlot < 0)
				return (200, "{\"ok\":false,\"error\":\"replace_not_worn\",\"replace\":" + QuoteEsc(replace ?? "") + ",\"worn\":" + WornAccessoriesJson(p) + "}");
			var taken = p.armor[accSlot];
			p.armor[accSlot] = item;
			p.inventory[slot] = taken ?? new Item();
			string takenName = NoItem(taken) ? "" : taken.Name ?? "";
			DiagLog.Write($"[equip] {item.Name} 从背包 {slot} 号戴到饰品 armor[{accSlot}],换下 {(takenName == "" ? "无" : takenName)}");
			return (200, EquipOkJson(slot, item.Name ?? "", accSlot, "", takenName, ""));
		}

		static (int Status, string Body) EquipIntoVanity(Player p, int slot, Item item, string name, int part)
		{
			int target = 10 + part;
			var taken = p.armor[target];
			p.armor[target] = item;
			p.inventory[slot] = taken ?? new Item();
			string takenName = NoItem(taken) ? "" : taken.Name ?? "";
			DiagLog.Write($"[equip] {name} 从背包 {slot} 号穿到时装 armor[{target}],换下 {(takenName == "" ? "无" : takenName)}");
			return (200, EquipOkJson(slot, name, target, ",\"vanity\":true", takenName, ""));
		}

		static (int Status, string Body) EquipIntoArmor(Player p, int slot, Item item, string name, int part)
		{
			var taken = p.armor[part];
			bool hadOld = !NoItem(taken);
			int returnSlot = slot;
			Item worn = item;
			if (item.stack > 1)
			{
				// Port145 能堆叠盔甲:一摞只穿一件,其余留原格;换下来的找空格放
				returnSlot = -1;
				if (hadOld)
				{
					returnSlot = FreeGearBagSlot(p);
					if (returnSlot < 0)
						return (200, "{\"ok\":false,\"error\":\"inventory_full\",\"detail\":" + QuoteEsc($"{name} 是一摞,穿一件要把换下的 {taken.Name} 放进背包空格,背包满了") + "}");
				}
				worn = item.Clone();
				worn.stack = 1;
				item.stack--;
			}
			worn.favorited = false;
			p.armor[part] = worn;
			if (item.stack <= 0 || ReferenceEquals(worn, item)) p.inventory[slot] = hadOld ? taken : new Item();
			else if (hadOld) p.inventory[returnSlot] = taken;

			string parked = hadOld && returnSlot >= 0 && ReferenceEquals(p.inventory[returnSlot], taken) && CanParkInVanity(p, part, taken)
				? ParkReplacedInVanity(p, part, taken, returnSlot) : "";
			string note = LooksOnly(worn)
				? ",\"note\":" + QuoteEsc($"{name} 是时装/没有防御,穿在护甲栏 armor[{part}] 不加防御;想穿进时装栏加 \"vanity\":true") : "";
			DiagLog.Write($"[equip] {name} 从背包 {slot} 号穿到护甲 armor[{part}],换下 {(hadOld ? taken.Name : "无")}");
			return (200, EquipOkJson(slot, name, part, "", hadOld ? taken.Name ?? "" : "", parked + note));
		}

		static (int Status, string Body) EquipViaVanilla(Player p, int slot, Item item, string name)
		{
			int type = item.type;
			Terraria.UI.ItemSlot.SwapEquip(p.inventory, Terraria.UI.ItemSlot.Context.InventoryItem, slot);
			// 原版不报成败:没穿上的话格子里还是同一个对象
			var back = p.inventory[slot];
			if (ReferenceEquals(back, item))
				return (200, "{\"ok\":false,\"error\":\"not_equippable\",\"slot\":" + slot + ",\"name\":" + QuoteEsc(name) + "}");

			int armorSlot = Array.FindIndex(p.armor, a => a != null && a.type == type);
			string parked = armorSlot is >= 0 and < 3 && !back.IsAir && CanParkInVanity(p, armorSlot, back)
				? ParkReplacedInVanity(p, armorSlot, back, slot) : "";
			DiagLog.Write($"[equip] {name} 从背包 {slot} 号穿到 armor[{armorSlot}],换下 {(back.IsAir ? "无" : back.Name)}");
			return (200, EquipOkJson(slot, name, armorSlot, "", back.IsAir ? "" : back.Name ?? "", parked));
		}

		// 脱下来放进背包空格,放不下的留在身上(写进 left_on)。只在主线程调
		static (int Status, string Body) UnequipAnswer(string item, int? armorSlot, string what)
		{
			var p = Main.LocalPlayer;
			int limit = Math.Min(20, p.armor.Length);
			List<int> picked;
			if (armorSlot is int one)
			{
				if (one < 0 || one >= limit) return (400, "{\"ok\":false,\"error\":\"bad_slot\",\"armor_slot\":" + one + "}");
				picked = new List<int> { one };
			}
			else if (!string.IsNullOrWhiteSpace(what))
			{
				(int from, int to)? span = what.Trim().ToLowerInvariant() switch
				{
					"armor" or "护甲" => (0, 3),
					"accessories" or "accessory" or "饰品" => (3, 10),
					"vanity" or "时装" => (10, 20),
					"all" or "全部" => (0, 10),   // 全部 = 护甲+饰品;时装要单独说
					_ => null,
				};
				if (span is not { } r)
					return (400, "{\"ok\":false,\"error\":\"bad_what\",\"what\":" + QuoteEsc(what) + ",\"usage\":\"armor|accessories|vanity|all\"}");
				picked = Enumerable.Range(r.from, Math.Max(0, Math.Min(r.to, p.armor.Length) - r.from)).ToList();
			}
			else
			{
				string want = item.Trim();
				int found = FindWornSlot(p, limit, it => it.type.ToString() == want || it.Name == want
					|| (ItemID.Search.TryGetName(it.type, out var internalName) && internalName == want));
				if (found < 0) found = FindWornSlot(p, limit, it => it.Name.Contains(want));
				if (found < 0) return (200, "{\"ok\":false,\"error\":\"not_worn\",\"item\":" + QuoteEsc(want) + "}");
				picked = new List<int> { found };
			}

			var moved = new List<string>();
			var stuck = new List<string>();
			foreach (int s in picked)
			{
				var it = p.armor[s];
				if (NoItem(it)) continue;
				string nm = it.Name ?? "";
				int to = FreeGearBagSlot(p);
				if (to < 0) { stuck.Add(nm); continue; }
				p.inventory[to] = it;
				p.armor[s] = new Item();
				moved.Add("{\"name\":" + QuoteEsc(nm) + ",\"armor_slot\":" + s + ",\"to_slot\":" + to + "}");
				DiagLog.Write($"[unequip] {nm} 从 armor[{s}] 脱到背包 {to} 号");
			}
			if (moved.Count > 0) Recipe.FindRecipes();
			string verdict = moved.Count > 0 ? "\"ok\":true" : "\"ok\":false,\"error\":\"" + (stuck.Count > 0 ? "inventory_full" : "nothing_worn") + "\"";
			return (200, "{" + verdict + ",\"moved\":[" + string.Join(",", moved) + "],\"left_on\":[" + string.Join(",", stuck.Select(QuoteEsc)) + "]}");
		}

		static int FindWornSlot(Player p, int limit, Func<Item, bool> match)
		{
			for (int i = 0; i < limit; i++)
				if (!NoItem(p.armor[i]) && match(p.armor[i])) return i;
			return -1;
		}

		// 饰品格逐个列:戴着什么、能不能用(原版 IsItemSlotUnlockedAndUsable:[8] 要专家/大师+恶魔之心,[9] 要大师)
		static string WornAccessoriesJson(Player p)
		{
			var rows = new List<string>();
			for (int i = 3; i < Math.Min(10, p.armor.Length); i++)
			{
				bool usable = p.IsItemSlotUnlockedAndUsable(i);
				string worn = NoItem(p.armor[i]) ? "" : p.armor[i].Name ?? "";
				string locked = usable ? "" : i switch { 8 => "要吃恶魔之心(专家/大师)", 9 => "只有大师模式有", _ => "没解锁" };
				rows.Add("{\"armor_slot\":" + i + ",\"usable\":" + TrueFalse(usable) + ",\"name\":" + QuoteEsc(worn)
					+ (locked.Length > 0 ? ",\"locked\":" + QuoteEsc(locked) : "") + "}");
			}
			return "[" + string.Join(",", rows) + "]";
		}

		// 饰品戴哪一格。null = 交给原版(没有能用的格,或同一种已经戴着);
		// 给了 replace:换那件,没戴着 -1;没给:先空格,翅膀换翅膀,都不行 -3(满了,不擅自换——11-25 克 9 魔法手铐被顶掉)
		static int? AccessoryTarget(Player p, Item item, string replace)
		{
			var usable = Enumerable.Range(3, Math.Max(0, Math.Min(10, p.armor.Length) - 3)).Where(p.IsItemSlotUnlockedAndUsable).ToList();
			if (usable.Count == 0) return null;
			if (usable.Any(i => !NoItem(p.armor[i]) && p.armor[i].type == item.type)) return null;
			if (!string.IsNullOrWhiteSpace(replace))
			{
				int named = usable.FindIndex(i => !NoItem(p.armor[i]) && (p.armor[i].Name == replace || p.armor[i].type.ToString() == replace));
				return named < 0 ? -1 : usable[named];
			}
			int free = usable.FindIndex(i => NoItem(p.armor[i]));
			if (free >= 0) return usable[free];
			if (item.wingSlot > 0)
			{
				int wings = usable.FindIndex(i => p.armor[i].wingSlot > 0);
				if (wings >= 0) return usable[wings];
			}
			return -3;
		}

		// /equip {"item":...} 在背包 0~57 里找:id 对上 > 显示名/带词条名全等 > 名字包含(取最短)> 不是装备但对得上(让 EquipAnswer 报清楚)
		static int EquipFindSlot(Player p, int itemId, string raw)
		{
			if (p == null) return -1;
			string want = (raw ?? "").Trim();
			bool byId = itemId > 0, byName = want.Length > 0;
			static bool Wearable(Item it) => !NoItem(it) && (it.accessory || it.headSlot >= 0 || it.bodySlot >= 0 || it.legSlot >= 0);
			var bag = Enumerable.Range(0, 58);

			int hit = bag.FirstOrDefault(i => Wearable(p.inventory[i]) && byId && p.inventory[i].type == itemId, -1);
			if (hit >= 0) return hit;
			hit = bag.FirstOrDefault(i => Wearable(p.inventory[i]) && byName && (p.inventory[i].Name == want || p.inventory[i].AffixName() == want), -1);
			if (hit >= 0) return hit;
			int bestLen = int.MaxValue;
			foreach (int i in bag)
			{
				var it = p.inventory[i];
				if (Wearable(it) && byName && it.Name.Contains(want) && it.Name.Length < bestLen) { hit = i; bestLen = it.Name.Length; }
			}
			if (hit >= 0) return hit;
			return bag.FirstOrDefault(i => p.inventory[i] is { IsAir: false } it && (byId && it.type == itemId || byName && it.Name == want), -1);
		}

		// 背包里没有时看身上(12-03 第 5 条):已经在想要的那类栏 → ok+already_equipped;
		// 没写 vanity 却穿在时装栏 / 写了 vanity 却穿在护甲饰品栏 → 409 说先 /unequip 哪一格;身上也没有 → null。只在主线程调
		static (int Status, string Body)? EquipWornAnswer(Player p, int itemId, string raw, bool vanity)
		{
			if (p == null) return null;
			string want = (raw ?? "").Trim();
			bool Matches(Item it, bool loose) => !NoItem(it) && (itemId > 0 && it.type == itemId
				|| want.Length > 0 && (it.Name == want || it.AffixName() == want || loose && (it.Name ?? "").Contains(want)));
			IEnumerable<int> order = vanity ? Enumerable.Range(10, 10).Concat(Enumerable.Range(0, 10)) : Enumerable.Range(0, 20);
			int at = -1;
			foreach (bool loose in new[] { false, true })
			{
				at = order.FirstOrDefault(i => i < p.armor.Length && Matches(p.armor[i], loose), -1);
				if (at >= 0) break;
			}
			if (at < 0) return null;

			var worn = p.armor[at];
			string head = ",\"name\":" + QuoteEsc(worn.Name ?? "") + ",\"armor_slot\":" + at;
			string where = at < 3 ? "护甲栏" : at < 10 ? "饰品栏" : "时装栏";
			bool inVanity = at >= 10;
			if (inVanity == vanity)
				return (200, "{\"ok\":true,\"already_equipped\":true" + head + ",\"where\":\"" + where + "\",\"detail\":"
					+ QuoteEsc($"{worn.Name} 已经穿在{where} armor[{at}],没动") + "}");
			string unequipHint = "先 /unequip {\"armor_slot\":" + at + "} 再 /equip";
			if (!vanity)
				return (409, "{\"ok\":false,\"error\":\"worn_in_vanity_slot\"" + head + ",\"where\":\"时装栏\",\"detail\":"
					+ QuoteEsc($"{worn.Name} 穿在时装栏 armor[{at}](只管外观、不加防御)。要穿进护甲栏:" + unequipHint) + "}");
			return (409, "{\"ok\":false,\"error\":\"worn_in_armor_slot\"" + head + ",\"where\":\"" + where + "\",\"detail\":"
				+ QuoteEsc($"{worn.Name} 穿在{where} armor[{at}]。要挪进时装栏:" + unequipHint + " 加 \"vanity\":true") + "}");
		}

		// ═════════════ /hold ═════════════
		// 只在主线程调
		static (int Status, string Body) HoldAnswer(string rawName, int? slot)
		{
			var p = Main.LocalPlayer;
			if (rawName.Length == 0 && slot == null) return (400, "{\"ok\":false,\"error\":\"bad_params\"}");
			int from = slot ?? OwnedSlot(p, rawName);
			bool present = from >= 0 && from < 50 && !NoItem(p.inventory[from]);
			if (!present)
				return (200, "{\"ok\":false,\"error\":\"not_in_inventory\",\"item\":" + QuoteEsc(rawName) + ",\"slot\":" + (slot ?? -1) + "}");
			// 挥到一半换手,剩下的动画算到新东西头上(11-07:三次把手换成魔镜直接回城)。等挥完再来
			if (p.itemAnimation > 0 || p.itemTime > 0)
				return (200, "{\"ok\":false,\"error\":\"busy_swinging\",\"detail\":\"手上正在挥东西,挥完再换(约半秒后重试)\",\"item_animation\":" + p.itemAnimation + "}");
			int hotbar = PlaceAction.HomeSlot(from);
			p.selectedItem = hotbar;
			var held = p.inventory[hotbar];
			AgentHold.Set(held);
			DiagLog.Write($"[hold] {held.Name} 从 {from} 号拿到手上,热键 {hotbar}");
			return (200, "{\"ok\":true,\"slot\":" + hotbar + ",\"from\":" + from + ",\"name\":" + QuoteEsc(held.Name ?? "") + "}");
		}

		// 掉落物没有配方,ResolveItemName 认不出它的中文名;所以同时直接比背包里的显示名(不分大小写)
		static int OwnedSlot(Player p, string rawName)
		{
			int type = ResolveItemName(rawName);
			string lowered = rawName.ToLowerInvariant();
			for (int i = 0; i < 50; i++)
			{
				var it = p.inventory[i];
				if (NoItem(it)) continue;
				if (it.type == type || (it.Name ?? "").ToLowerInvariant() == lowered) return i;
			}
			return -1;
		}

		// ═════════════ 名字提示 ═════════════
		// 名字对不上时给几个像的(11-25 鱼 四:真名「蜘蛛面具」,试「蜘蛛头盔」「蜘蛛面罩」都报 item_not_found)。
		// 在全部有配方的产物里打分:含整个原名 100;原名开头两个字 20(一般是材料/套装名),别的两字片段 10;
		// 原名像装备时头身腿 +5、饰品 +3;同分短名在前,最多 12 个
		static HashSet<int> _craftable;
		const string SimilarGearChars = "盔帽面罩甲衣袍腿胫裤靴鞋";

		static string SimilarNamesJson(string raw)
		{
			raw = (raw ?? "").Trim();
			if (raw.Length == 0) return "[]";
			_craftable ??= CollectCraftableTypes();

			var probes = new List<(string text, int weight)> { (raw, 100) };
			for (int i = 0; i + 2 <= raw.Length; i++) probes.Add((raw.Substring(i, 2), i == 0 ? 20 : 10));
			bool gearish = raw.Any(SimilarGearChars.Contains);

			var ranked = new List<(int score, int len, string json)>();
			foreach (int type in _craftable)
			{
				string shown = Lang.GetItemNameValue(type);
				if (string.IsNullOrEmpty(shown)) continue;
				int score = probes.Where(pr => shown.Contains(pr.text, StringComparison.OrdinalIgnoreCase)).Sum(pr => pr.weight);
				if (score == 0) continue;
				if (gearish && ContentSamples.ItemsByType.TryGetValue(type, out var sample))
					score += sample.headSlot >= 0 || sample.bodySlot >= 0 || sample.legSlot >= 0 ? 5 : sample.accessory ? 3 : 0;
				ranked.Add((score, shown.Length, NameWithInternalJson(shown, type)));
			}
			var top = ranked.OrderByDescending(r => r.score).ThenBy(r => r.len).Select(r => r.json).Distinct().Take(12);
			return "[" + string.Join(",", top) + "]";
		}

		static HashSet<int> CollectCraftableTypes()
		{
			var set = new HashSet<int>();
			for (int i = 0; i < Recipe.numRecipes; i++)
				if (Main.recipe[i]?.createItem is { type: > 0 } made) set.Add(made.type);
			return set;
		}

		// 现在就能合的东西
		static string AvailableNamesJson()
		{
			int count = Main.numAvailableRecipes;
			var names = new string[count];
			for (int k = 0; k < count; k++)
			{
				var made = Main.recipe[Main.availableRecipe[k]].createItem;
				names[k] = NameWithInternalJson(made.Name ?? "", made.type);
			}
			return "[" + string.Join(",", names) + "]";
		}

		// ═════════════ 寻路结束状态 ═════════════
		// 没到也得让调用方看出已经结束:tb_nav 只认 done/outcome,失败不带 outcome 它要干等 90 秒。
		// done 的含义不动(DSH 插件把 done:true 当"到了"),另加 finished 表示结束了没有,失败看 status(11-05)
		static string RecedeDoneJson()
		{
			string goal = $"\"requested\":[{RecedingNav.RequestedWx},{RecedingNav.RequestedWy}],\"goal\":[{RecedingNav.GoalWx},{RecedingNav.GoalWy}]";
			// 还在坐晶塔那一段:整趟没完,requested 报原目标
			if (PylonRoute.IsRunning)
				return "{\"done\":false,\"finished\":false,\"status\":\"running\",\"phase\":\"pylon\",\"pylon\":" + QuoteEsc(PylonRoute.Last)
					+ $",\"requested\":[{PylonRoute.GoalX},{PylonRoute.GoalY}]}}";
			if (RecedingNav.Active) return "{\"done\":false,\"finished\":false,\"status\":\"running\"," + goal + "}";
			string detail = ",\"detail\":" + QuoteEsc(RecedingNav.LastDetail ?? "") + ",";
			if (RecedingNav.LastStop == "done") return "{\"done\":true,\"finished\":true,\"status\":\"done\"" + detail + goal + "}";
			return "{\"done\":false,\"finished\":true,\"status\":\"failed\",\"outcome\":\"failed\",\"reason\":\"" + (RecedingNav.LastStop ?? "never_ran") + "\"" + detail + goal + "}";
		}

		// ═════════════ 物品/箱子查询 ═════════════
		// 鼠标悬停框里的说明,逐行用 " | " 连起来。同名易混的东西(BOMB 召唤 vs 炸弹)只能靠它分
		static string ItemTooltipText(Item it)
		{
			try
			{
				var tip = it.ToolTip ?? Lang.GetTooltip(it.type);
				if (tip == null || tip.Lines <= 0) return "";
				var lines = Enumerable.Range(0, tip.Lines).Select(tip.GetLine).Where(l => !string.IsNullOrWhiteSpace(l));
				return string.Join(" | ", lines);
			}
			catch { return ""; }
		}

		public static bool IsFakeChestPublic(int x, int y) => IsFakeChest(x, y);

		// 陷阱箱(TileID 441/468)外观和真箱子一样。箱子 2x2,给的可能是任意一角,往左上回看 4 格
		static bool IsFakeChest(int x, int y)
		{
			for (int k = 0; k < 4; k++)
			{
				int cx = x - (k & 1), cy = y - (k >> 1);
				if (!Predicates.InBounds(cx, cy)) continue;
				var tile = Main.tile[cx, cy];
				if (tile.HasTile && tile.TileType is TileID.FakeContainers or TileID.FakeContainers2) return true;
			}
			return false;
		}

		// 蜂巢墙(86 自然生成 / 108 玩家放的)。宝藏那一格可能恰好没墙,看 3x3
		static bool InHive(int x, int y)
		{
			for (int k = 0; k < 9; k++)
			{
				int cx = x + k % 3 - 1, cy = y + k / 3 - 1;
				if (Predicates.InBounds(cx, cy) && Main.tile[cx, cy].WallType is WallID.HiveUnsafe or WallID.Hive) return true;
			}
			return false;
		}

		// 箱子名查 Lang.chestType / chestType2(别用地图颜色表,几种箱子共用一色)。查不到叫 Chest
		static string ChestKindName(int tileType, int style)
		{
			try
			{
				var names = tileType == TileID.Containers2 ? Lang.chestType2 : Lang.chestType;
				string found = style >= 0 && style < names.Length ? names[style]?.Value : null;
				return string.IsNullOrEmpty(found) ? "Chest" : found;
			}
			catch { return "Chest"; }
		}
	}
}
