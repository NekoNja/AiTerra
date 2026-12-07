using System;
using System.Text.Json;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.ID;
using Terraria.GameContent;

namespace AiTerra
{
	// 【/use_item:用一下手上/背包里的东西,回包说清楚用没用出去】(11-20 联机第六天 鱼 B:日耀碑牌按了三次没反馈。
	// 鱼发的是 /control {"key":"use_item"} —— /control 不认 key,一个键都没按,回包还是 ok/released;后来又发 /use_item,404)。
	//   POST /use_item {"item":"日耀碑牌"|2767} 或 {"slot":N}
	// 拿到手上 → 按一下使用键 → 最多看 1.2 秒:挥起来了(itemAnimation>0)/少了一个/事件开了 = 用出去了。
	// 没挥起来就按原版 ItemCheck_CheckCanUse 的条件(IL 核对过的几样事件物品)说为什么。
	// 给了 target_wx/target_wy(对着某格用:水桶、炸弹……)或者是 boss 召唤物:照旧交给 /item_use(召唤物会再转 /summon)。
	// 只按一下:不连发的东西按住也只用一次,用完马上松键
	internal static class UseItemHttp
	{
		public static bool Handles(string path) => path == "/use_item";

		static string J(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		// 【防成环】(12-06)/use_item 转 /item_use、/item_use 没目标格又转回 /use_item。正常最多来回一趟:
		// /use_item → /item_use → /use_item 就该在这里结束。还在【转出去的那一趟里】又要转 /item_use = 成环了,
		// 直接回错,不再转(以前坐标是 null、召唤物带 "raw":true 都会来回转到栈溢出,.NET 栈溢出直接杀进程)。
		// 按线程记:HTTP 请求整条转发链都在同一个线程上同步跑
		[ThreadStatic] static int _toItemUse;

		static (int Status, string Body) ToItemUse(string payload)
		{
			if (_toItemUse > 0)
			{
				DiagLog.Write($"[use_item] /use_item 和 /item_use 互相转发成环,不再转:{payload}");
				return (400, "{\"ok\":false,\"error\":\"bad_params\",\"detail\":\"/use_item 和 /item_use 互相转发成环了(这组参数两边都不接),没用。对着某格用给整数 target_wx/target_wy;只是用一下就只给 item 或 slot\"}");
			}
			_toItemUse++;
			try { return HttpServerSystem.Dispatch("/item_use", payload); }
			finally { _toItemUse--; }
		}

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			int itemId; string raw; int slot = -1; bool hasTarget;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.ValueKind != JsonValueKind.Object) return (400, "{\"ok\":false,\"error\":\"bad_request\"}");
				itemId = HttpParams.PayloadItem(payload, "item", out raw);
				if (o.TryGetProperty("slot", out var sv) && HttpParams.TryInt(sv, out long sl)) slot = (int)sl;
				hasTarget = o.TryGetProperty("target_wx", out _) && o.TryGetProperty("target_wy", out _);
			}
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
			// 【12-06 坐标读不出来别转】以前两个键在就转 /item_use;值是 null/"abc" 时 /item_use 读不出坐标,
			// 又因为给了 slot/item 转回来,两边来回转到栈溢出,游戏直接没了。照 /item_use 自己的读法(BodyInt)
			// 能读出来才转;键在、读不出就当参数错
			if (hasTarget)
			{
				string rb = payload.Replace(" ", "");
				if (HttpServerSystem.BodyInt(rb, "target_wx") == null || HttpServerSystem.BodyInt(rb, "target_wy") == null)
					return (400, "{\"ok\":false,\"error\":\"bad_params\",\"detail\":\"target_wx/target_wy 要是整数格坐标(给了但读不出来);不对着格子用就别带这两个键\""
						+ ",\"usage\":\"POST /use_item {\\\"item\\\":\\\"名字或id\\\"} 或 {\\\"slot\\\":N};对着某格用再加 target_wx/target_wy\"}");
				return ToItemUse(payload);
			}
			// 下面要在 HTTP 线程上等主线程几帧;从主线程调(AgentTools)就会把游戏卡死,不接
			if (MainThread.IsCurrent) return (409, "{\"ok\":false,\"error\":\"main_thread\",\"detail\":\"/use_item 要等几帧,只能从 HTTP 调\"}");
			if (itemId < 0) return (400, "{\"ok\":false,\"error\":\"unknown_item\",\"item\":\"" + J(raw) + "\"}");
			if (itemId == 0 && slot < 0) return (400, "{\"ok\":false,\"error\":\"bad_params\",\"usage\":\"POST /use_item {\\\"item\\\":\\\"名字或id\\\"} 或 {\\\"slot\\\":N};对着某格用再加 target_wx/target_wy\"}");

			// ① 主线程:找格子、能不能用的硬条件、拿上手、记下用之前的样子、按键
			int type = 0, hot = -1, before = 0, reqId = 0; string evBefore = "", name = "", via = "";
			(int, string)? early = null;
			bool forward = false;
			if (!HttpServerSystem.OnMain(() =>
			{
				var p = Main.LocalPlayer;
				if (Main.gameMenu || p == null || !p.active) { early = (409, "{\"ok\":false,\"error\":\"no_player\"}"); return true; }
				if (p.dead) { early = (409, "{\"ok\":false,\"error\":\"dead\",\"detail\":\"人死着,复活了再用\"}"); return true; }
				int from = slot >= 0 ? slot : FindSlot(p, itemId);
				// 【药水在药水袋里】(11-26 P1-7 鱼 4:强效/弱效治疗药水背包里查不到,use_item 报 item_not_in_inventory,残血喝不到药。
				// 「更好的体验」药水袋开着自动收纳,喝的药进了袋子(/state 背包里看不到)。背包里没有就先从袋子里取一瓶出来再用
				string bagNote = "";
				if (slot < 0 && from < 0 && itemId > 0 && ImproveBags.Loaded)
				{
					string w = ImproveBags.Withdraw(p, "", itemId, 1, out int moved);
					if (moved > 0) { from = FindSlot(p, itemId); bagNote = w; DiagLog.Write($"[use_item] 背包里没有,从袋子里取出来:{w}"); }
				}
				// 【虚空袋里的也认】(11-27 大师第五天 鱼 3:/use_item 治疗药水 回 item_not_in_inventory、in_potion_bag:0,鱼以为药在袋子里)。
				// 原版快捷回血本来就读虚空袋(Player.QuickHeal_GetItemToUse 在 useVoidBag 时扫 bank4)。喝的当场在袋子里喝;
				// 要举起来挥的拿一个到背包空格再按
				Item voidIt = null; int voidSync = -1;
				if (slot < 0 && from < 0 && itemId > 0) voidIt = VoidBagItem(p, itemId, out voidSync);
				// 【点名的那种回血药没有,换一种回血药】(同一条:日志查下来鱼身上的「治疗药水」喝完了,手上是刚买的 20 瓶「弱效治疗药水」,
				// 点名查不到就报没有,残血喝不上药)。点名的是回血药、背包和虚空袋里都没有这种 → 照原版快捷回血挑一瓶(回血最接近缺的血)
				if (slot < 0 && from < 0 && voidIt == null && itemId > 0 && IsHealPotion(itemId) && p.QuickHeal_GetItemToUse() is { } qh && !qh.IsAir)
				{
					from = IndexOf(p.inventory, qh, 58);
					int vi = from < 0 && p.useVoidBag() ? IndexOf(p.bank4.item, qh, p.bank4.item.Length) : -1;
					if (vi >= 0) { voidIt = qh; voidSync = PlayerItemSlotID.Bank4_0 + vi; }
					if (from >= 0 || voidIt != null)
					{
						via = $"身上没有 {Lang.GetItemNameValue(itemId)},换成原版快捷回血会挑的 {qh.Name}" + (voidIt != null ? "(在虚空袋里)" : "");
						DiagLog.Write($"[use_item] {via}");
					}
				}
				else if (voidIt != null) via = "背包里没有,用虚空袋里的";
				if (voidIt != null && !DrinkNow.Drinkable(voidIt))
				{
					int fs = MoveOneOut(p, voidIt, voidSync);
					if (fs < 0)
					{
						early = (409, "{\"ok\":false,\"error\":\"inventory_full\",\"item\":\"" + J(voidIt.Name) + "\",\"detail\":\"" + J($"背包里没有,虚空袋里有 {VoidBag.Count(p, voidIt.type)} 个,背包没空格拿不出来:先 /stash 或 /drop 腾一格") + "\"}");
						return true;
					}
					DiagLog.Write($"[use_item] 背包里没有,从虚空袋拿 1 个 {voidIt.Name} 到 {fs} 号");
					from = fs; voidIt = null;
					via = via.Length > 0 ? via + ";从虚空袋拿出 1 个" : "从虚空袋拿出 1 个";
				}
				if (voidIt == null && (from < 0 || from >= 58 || p.inventory[from] == null || p.inventory[from].IsAir))
				{
					// 12-02 鱼5:/craft 魔力水晶 → crafted:3 in_slot:40,紧接着 /use_item 报 item_not_in_inventory。是 AutoConsume 闲着时
					// (没活、身边没怪)半秒内就把 3 颗吃了。最近 60 秒自动吃过这种 → 不是错,回 200 说已经吃了
					if (slot < 0 && itemId > 0 && AutoConsume.RecentlyAte(itemId, 60 * 60, out int ateN, out int ateAgo)) { early = AutoAteBody(itemId, ateN, ateAgo); return true; }
					int inBags = 0, inPet = 0;
					foreach (var bi in ImproveBags.PotionBagItems(p)) if (bi != null && !bi.IsAir && bi.type == itemId) inBags += bi.stack;
					if (itemId > 0 && p.bank?.item != null) foreach (var bi in p.bank.item) if (bi != null && !bi.IsAir && bi.type == itemId) inPet += bi.stack;
					early = (409, "{\"ok\":false,\"error\":\"item_not_in_inventory\",\"item\":\"" + J(raw) + "\",\"item_id\":" + itemId + ",\"in_potion_bag\":" + inBags + ",\"in_pet_bank\":" + inPet
						+ ",\"detail\":\"" + J(inBags > 0 ? $"背包里没有,药水袋里有 {inBags} 个但取不出来(袋子关着/背包满?)"
							: inPet > 0 ? $"背包、药水袋、虚空袋里都没有;小鲸鱼(存钱罐)里有 {inPet} 个,先 /pet_bank {{\"op\":\"withdraw\",\"item\":{itemId}}} 拿出来"
							: IsHealPotion(itemId) ? "背包、药水袋、虚空袋里都没有,别的回血药也没有了(原版快捷回血也挑不出)。存在箱子里的 /stash_take 拿,或者去商人/护士那买"
							: "背包里没有(药水袋、虚空袋里也没有)。存在小鲸鱼/箱子里的先 /pet_bank withdraw 或 /stash_take 拿出来") + "\"}");
					return true;
				}
				var it = voidIt ?? p.inventory[from];
				type = it.type; name = it.Name;
				if (MimicSummon.NotUsable(it, out string nu)) { early = (409, "{\"ok\":false,\"used\":false,\"error\":\"item_not_usable\",\"item\":\"" + J(name) + "\",\"detail\":\"" + J(nu) + "\"}"); return true; }
				// 11-26 天国物品(撒旦军团)用不了先说清楚为什么、该用哪个接口,不按(主播:"使用不了天国物品时会挂机")。见 Flow/Dd2Items.cs
				if (Dd2Items.NotUsable(p, it, false, out string dn)) { DiagLog.Write($"[use_item] {name} 用不了:{dn}"); early = (409, "{\"ok\":false,\"used\":false,\"error\":\"item_not_usable\",\"item\":\"" + J(name) + "\",\"detail\":\"" + J(dn) + "\"}"); return true; }
				if (ItemUseCoordinator.IsBossSummon(it)) { forward = true; return true; }
				// 11-24 鱼文第 1 条:药水/加 buff 的吃的照原版快捷回血那样当场生效,挥着武器也照喝(不再 busy_swinging)
				if (DrinkNow.Drinkable(it))
				{
					// 11-27:虚空袋里的照样当场喝,剩几个也把袋子里的算上
					int lifeB = p.statLife, manaB = p.statMana, left0 = Count(p, type) + (voidIt != null ? VoidBag.Count(p, type) : 0);
					// 11-30 bug 14:记下是手动接口喝的;药水病回包带上「最近一次是谁喝的」(满血还报药水病,多半是自动战斗/保命反射刚喝过)
					string err, dd;
					string whoOld = PotionLog.Who;
					PotionLog.Who = "手动接口 /use_item";
					try { err = DrinkNow.Try(p, it, out dd); }
					finally { PotionLog.Who = whoOld; }
					if (err == "potion_sickness" && PotionLog.Text() is { Length: > 0 } lastHeal) dd += ";" + lastHeal;
					int left1 = Count(p, type) + (voidIt != null ? VoidBag.Count(p, type) : 0);
					if (voidIt != null && voidSync >= 0 && Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, voidSync);
					DiagLog.Write($"[use_item] 直接喝 {name}{(voidIt != null ? "(虚空袋里)" : "")}:{(err.Length == 0 ? "ok" : err)} 血{lifeB}->{p.statLife} 魔{manaB}->{p.statMana} {dd}");
					string viaJ = via.Length > 0 ? ",\"via\":\"" + J(via) + "\"" : "";
					early = err.Length == 0
						? (200, "{\"ok\":true,\"used\":true,\"drank\":true,\"item\":\"" + J(name) + "\",\"item_id\":" + type + ",\"consumed\":" + (left1 < left0 ? "true" : "false")
							+ ",\"left\":" + left1 + ",\"hp\":" + p.statLife + ",\"max_hp\":" + p.statLifeMax2 + ",\"mana\":" + p.statMana + ",\"potion_sickness_s\":" + (p.potionDelay / 60) + viaJ + "}")
						: (409, "{\"ok\":false,\"used\":false,\"error\":\"" + err + "\",\"item\":\"" + J(name) + "\",\"detail\":\"" + J(dd) + "\",\"hp\":" + p.statLife + ",\"max_hp\":" + p.statLifeMax2
								+ ",\"potion_sickness_s\":" + (p.potionDelay / 60) + ",\"last_heal\":" + PotionLog.Json() + viaJ + "}");
					return true;
				}
				// 生命/魔力水晶、生命果吃满了直接说
				if (AutoConsume.IsUpgrade(type) && AutoConsume.Maxed(p, type)) { early = (409, "{\"ok\":false,\"used\":false,\"error\":\"already_maxed\",\"item\":\"" + J(name) + "\",\"detail\":\"" + J("已经吃满了,再吃也不加") + "\"}"); return true; }
				// 【12-02 鱼4/K12:不再塞 PendingControl】。PendingControl 只在 StateSnapshotPlayer 链尾生效,寻路/挖矿/放块/直通车每帧提前 return、
				// 自己 Take(Ax.Use) 换镐/平台,寻路时连按都是 not_used(「按了但手上不是它,现在拿着 木平台/铁镐」)。
				// 现在登记给 AutoConsume:它每帧在那些 return 之前看手,战斗让手、寻路/挖矿这类等 1/3 秒不放就只抢 Use,
				// 拿到就举起来按(同自动吃水晶那套 TickUse)。以前手上在挥别的直接回 busy_swinging,现在等这一下挥完。
				// 挖矿(Harvest)在跑时它挥下一格前也会让手(AutoConsume.EatBetweenSwings),不用先停挖矿
				before = Count(p, type);
				evBefore = EventKey();
				reqId = AutoConsume.Request(p, type, from);
				DiagLog.Write($"[use_item] 登记 {name}(从 {from} 号,请求 {reqId}),交给 AutoConsume 每帧按;{AxisLock.Dump()}");
				return true;
			}, out bool _ok))
				return (503, "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"主线程没响应,游戏可能暂停了\"}");
			if (early is { } e1) return e1;
			if (forward) return ToItemUse(payload);

			// ② 等结果:挥起来了 / 少了一个 / 事件开了。等手最多 2.5 秒 + 按 2 秒;事件物品挥起来后再等 1.2 秒服务器开事件
			bool swung = false, consumed = false; string evNow = evBefore; int after = before;
			var st = AutoConsume.ReqState(reqId);
			var t0 = Environment.TickCount64;
			long doneAt = 0;
			while (Environment.TickCount64 - t0 < 5500)
			{
				System.Threading.Thread.Sleep(60);
				HttpServerSystem.OnMain(() =>
				{
					var p = Main.LocalPlayer;
					if (p == null) return true;
					if (p.itemAnimation > 0 && p.HeldItem?.type == type) swung = true;
					after = Count(p, type);
					consumed = after < before;
					evNow = EventKey();
					st = AutoConsume.ReqState(reqId);
					return true;
				}, out bool _, 1000);
				swung |= st.Swung; consumed |= st.Consumed;
				if (evNow != evBefore) break;
				if (st.Done && doneAt == 0) doneAt = Environment.TickCount64;
				// 用出去了:事件物品联机要等服务器开事件,多等一会儿;别的东西挥起来就够了
				if (doneAt > 0 && (!(swung || consumed) || !IsEventItem(type) || Environment.TickCount64 - doneAt > 1200)) break;
			}
			if (!st.Done) HttpServerSystem.OnMain(() => { AutoConsume.CancelReq(reqId, "HTTP 等了 5.5 秒没等到结果" + ChainNote()); st = AutoConsume.ReqState(reqId); return true; }, out bool _, 1000);
			hot = st.Hot;

			string effect = evNow != evBefore ? Describe(evBefore, evNow) : "";
			bool used = swung || consumed || effect.Length > 0;
			string why = "";
			// 12-02 鱼5:没用上、背包里也少了 —— 多半是自动用消耗品抢先吃了
			bool autoAte = false; int ateN = 0, ateAgo = 0;
			if (!used) HttpServerSystem.OnMain(() =>
			{
				why = WhyNot(type, st);
				autoAte = Count(Main.LocalPlayer, type) < before && AutoConsume.RecentlyAte(type, 600, out ateN, out ateAgo);
				return true;
			}, out bool _, 1000);
			DiagLog.Write($"[use_item] {name} used={used} swung={swung} consumed={consumed} effect={effect} autoAte={autoAte} hot={hot} {why}");
			if (autoAte) return AutoAteBody(type, ateN, ateAgo);
			return (200, "{\"ok\":" + (used ? "true" : "false") + ",\"used\":" + (used ? "true" : "false")
				+ ",\"item\":\"" + J(name) + "\",\"item_id\":" + type + ",\"hotbar\":" + hot
				+ ",\"swung\":" + (swung ? "true" : "false") + ",\"consumed\":" + (consumed ? "true" : "false") + ",\"left\":" + after
				+ (effect.Length > 0 ? ",\"effect\":\"" + J(effect) + "\"" : "")
				+ (via.Length > 0 ? ",\"via\":\"" + J(via) + "\"" : "")
				+ (st.Holder.Length > 0 ? ",\"waited_for\":\"" + J(st.Holder) + "\"" : "")
				+ (!used ? ",\"error\":\"not_used\",\"detail\":\"" + J(why) + "\"" : "")
				+ (used && !consumed && effect.Length == 0 && IsEventItem(type) ? ",\"note\":\"挥出去了,联机时事件由服务器开,过一两秒看 /state 的 world.active_event 或等事件公告\"" : "")
				+ "}");
		}

		// 12-02 鱼5:点名的水晶/生命果背包里已经没有了,但 AutoConsume 刚自动吃过 → 不是错,回 200 告诉它已经吃了
		static (int, string) AutoAteBody(int type, int n, int agoTicks)
		{
			var p = Main.LocalPlayer;
			DiagLog.Write($"[use_item] {Lang.GetItemNameValue(type)} 背包里没有了:{agoTicks / 60f:0.#} 秒前自动用消耗品已经吃了 {n} 个");
			return (200, "{\"ok\":true,\"used\":true,\"used_by\":\"auto_consume\",\"item\":\"" + J(Lang.GetItemNameValue(type)) + "\",\"item_id\":" + type + ",\"count\":" + n
				+ ",\"seconds_ago\":" + (agoTicks / 60) + ",\"max_hp\":" + (p?.statLifeMax ?? 0) + ",\"max_mana\":" + (p?.statManaMax ?? 0)
				+ ",\"detail\":\"" + J($"背包里已经没有了:{agoTicks / 60f:0.#} 秒前自动用消耗品(/auto_consume 开着)替你吃了 {n} 个,上限已经加上了,不用再发") + "\"}");
		}

		// AutoConsume.Tick 排在 StateSnapshotPlayer 链的这些提前 return 之后:它们在跑时请求一帧都轮不到
		static string ChainNote()
		{
			var parts = new System.Collections.Generic.List<string>();
			if (PlaceCoordinator.IsActive) parts.Add("放置(PlaceCoordinator)");
			return parts.Count > 0 ? ";这段时间在跑:" + string.Join("、", parts) + ",排在它后面轮不到" : "";
		}

		static int FindSlot(Player p, int type)
		{
			for (int i = 0; i < 58; i++) if (p.inventory[i] is { } it && !it.IsAir && it.type == type) return i;
			return -1;
		}

		// 11-27:按引用找格子(Item 没重写 Equals,但别依赖它)
		static int IndexOf(Item[] arr, Item it, int n)
		{
			for (int i = 0; arr != null && i < n && i < arr.Length; i++) if (ReferenceEquals(arr[i], it)) return i;
			return -1;
		}

		static bool IsHealPotion(int type) => ContentSamples.ItemsByType.TryGetValue(type, out var s) && s.potion && s.healLife > 0;

		// 虚空袋(bank4)里这种东西的第一格;原版只在 useVoidBag()(身上有虚空袋)时用它
		static Item VoidBagItem(Player p, int type, out int sync)
		{
			sync = -1;
			if (!p.useVoidBag() || p.bank4?.item == null) return null;
			for (int i = 0; i < p.bank4.item.Length; i++)
			{
				var it = p.bank4.item[i];
				if (it != null && !it.IsAir && it.type == type) { sync = PlayerItemSlotID.Bank4_0 + i; return it; }
			}
			return null;
		}

		// 从虚空袋拿 1 个放进背包空格(先 10~49 再热键栏),返回放进的格子;没空格 -1。联机两边都发 SyncEquipment(同 MimicSummon.TakeOneKey)
		static int MoveOneOut(Player p, Item src, int srcSync)
		{
			int dst = -1;
			for (int i = 10; i < 50 && dst < 0; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) dst = i;
			for (int i = 0; i < 10 && dst < 0; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) dst = i;
			if (dst < 0) return -1;
			var one = src.Clone(); one.stack = 1; one.favorited = false; one.newAndShiny = false;
			p.inventory[dst] = one;
			if (--src.stack <= 0) src.TurnToAir();
			if (Main.netMode == NetmodeID.MultiplayerClient)
			{
				NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, dst);
				if (srcSync >= 0) NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, srcSync);
			}
			Recipe.FindRecipes();
			return dst;
		}

		static int Count(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58; i++) if (p.inventory[i] is { } it && !it.IsAir && it.type == type) n += it.stack;
			return n;
		}

		static bool IsEventItem(int type) => type is ItemID.SolarTablet or ItemID.PumpkinMoonMedallion or ItemID.NaughtyPresent or ItemID.BloodMoonStarter
			or ItemID.GoblinBattleStandard or ItemID.SnowGlobe or ItemID.PirateMap or ItemID.CelestialSigil;

		// 事件开关拼成一串,前后比一比就知道开了什么
		static string EventKey() =>
			$"{(Main.eclipse ? 1 : 0)}{(Main.pumpkinMoon ? 1 : 0)}{(Main.snowMoon ? 1 : 0)}{(Main.bloodMoon ? 1 : 0)}{(DD2Event.Ongoing ? 1 : 0)}{(Main.slimeRain ? 1 : 0)}{(NPC.LunarApocalypseIsUp ? 1 : 0)}|{Main.invasionType}";

		static string Describe(string a, string b)
		{
			string[] names = { "日食", "南瓜月", "霜月", "血月", "撒旦军队", "史莱姆雨", "天界柱" };
			var parts = new System.Collections.Generic.List<string>();
			for (int i = 0; i < names.Length && i < a.Length && i < b.Length; i++)
				if (a[i] != b[i]) parts.Add((b[i] == '1' ? "开始了:" : "结束了:") + names[i]);
			string ia = a.Substring(a.IndexOf('|') + 1), ib = b.Substring(b.IndexOf('|') + 1);
			if (ia != ib) parts.Add(ib != "0" ? $"入侵开始(invasionType={ib})" : "入侵结束");
			return string.Join(",", parts);
		}

		// 没挥起来:按原版 ItemCheck_CheckCanUse 的条件说原因(11-20 IL 核对这几样)
		static string WhyNot(int type, AutoConsume.ReqView st)
		{
			// 12-02 鱼4/K12:以前这里一律写「可能被自动战斗换走了」,寻路/挖矿占着手时也这么说。现在说真正占手的是谁(AxisLock 的持有者/正举着什么)
			if (!st.Started) return "没拿到手:" + (st.Why.Length > 0 ? st.Why : "手一直被占着") + (st.Holder.Length > 0 && !st.Why.Contains(st.Holder) ? $"(最后占着的:{st.Holder})" : "")
				+ $";现在 Use={(AxisLock.Held(Ax.Use) is { Length: > 0 } hu ? hu : "空")}。过一会儿再发";
			string cond = type switch
			{
				ItemID.SolarTablet => !Main.hardMode ? "日耀碑牌要困难模式" : !Main.dayTime ? "日耀碑牌只能白天用(现在是晚上)" : Main.eclipse ? "已经在日食了" : "",
				ItemID.PumpkinMoonMedallion or ItemID.NaughtyPresent => Main.dayTime ? "要晚上用(现在是白天)"
					: Main.pumpkinMoon ? "南瓜月正在进行" : Main.snowMoon ? "霜月正在进行" : DD2Event.Ongoing ? "撒旦军队正在进行" : "",
				ItemID.BloodMoonStarter => Main.dayTime ? "血泪要晚上用" : Main.bloodMoon ? "已经是血月了" : "",
				ItemID.GoblinBattleStandard or ItemID.SnowGlobe or ItemID.PirateMap => Main.invasionType != 0 ? $"已经有入侵在进行(invasionType={Main.invasionType})" : "",
				ItemID.CelestialSigil => !NPC.downedGolemBoss ? "天界符要先打过石巨人" : "",
				_ => "",
			};
			if (cond.Length > 0) return "原版不让用:" + cond;
			var p = Main.LocalPlayer;
			// 举起来按过了(按完寻路/挖矿可能已经把镐换回来,不看现在手上是什么,按这种物品本身判)
			var held = p?.HeldItem is { } hi && hi.type == type ? hi : ContentSamples.ItemsByType.TryGetValue(type, out var smp) ? smp : null;
			if (held == null || p == null) return "按了但没挥起来:" + st.Why;
			if (Dd2Items.IsDd2(held)) { string dw = Dd2Items.WhyNotAfter(p, held); if (dw.Length > 0) return dw; }   // 11-26 撒旦哨兵:落脚点叠了/在方块里/以太魔力
			// 11-24 鱼文第 8 条:新召唤物回 not_used,写的是通用的"已有同类事件或 boss 在场",其实是召唤栏 2/2 被小雪怪占着。
			// 召唤物就说召唤栏、魔力、哨兵数
			if (held.shoot > 0 && ContentSamples.ProjectilesByType.TryGetValue(held.shoot, out var sp) && (sp.minion || sp.sentry))
			{
				int cost = p.GetManaCost(held);
				if (p.statMana < cost) return $"召唤物要 {cost} 魔力,现在只有 {p.statMana}";
				if (sp.minion) return $"召唤栏 {p.numMinions:0.#}/{p.maxMinions}" + (p.numMinions >= p.maxMinions ? ":召唤栏已满。原版满了会顶掉最早的那只;没顶掉多半是这件召唤物占的栏位比空出来的多,先 /unequip 或换掉现有召唤物" : ",有空位但没召出来(被打断/手被换走?),再发一次");
				return $"哨兵 {p.maxTurrets} 个上限,{(System.Linq.Enumerable.Count(Main.projectile, x => x.active && x.owner == p.whoAmI && x.sentry))} 个在场";
			}
			return $"举起来按了没挥起来({st.Why}):原版条件不满足(时间/地点/已有同类事件或 boss 在场),或者这件东西本来就要对着某格用(加 target_wx/target_wy)";
		}
	}
}
