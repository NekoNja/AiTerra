using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Audio;
using Terraria.ID;

namespace AiTerra
{
	// 【虚空袋】(11-12 主播:"人物可以自由打开存放,拾取虚空袋子内的物品")。
	// 虚空袋 = 物品 VoidLens(4131),东西存在 player.bank4(40 格,跟着人物走)。原版的打开方式(IL 核对过):
	//   · 用一下虚空袋 → 放出弹幕 VoidLens(734,shootSpeed 4,速度每帧 ×0.94 停下;同一个人只留一个,旧的自己消失)
	//   · 右键那个弹幕 → Main.TryInteractingWithVoidLens:chest = -5、voidLensChest 记下是哪个弹幕、chestX/Y、
	//     SetTalkNPC(-1)、SetNPCShopIndex(0)、SoundID.Item130、Recipe.FindRecipes;再点一次关(chest = -1)
	//   · 离开范围/弹幕没了:Player.HandleBeingInChestRange 自己关上
	// 这里照做:身边没有自己的虚空袋弹幕就在身前放一个(和用物品放出来的同一个弹幕、同一个声音),然后打开、一格一格存取、关上。
	// 另外:原版"虚空袋开着"(右键物品切换,IsVoidVaultEnabled)时背包满了捡的东西会自动进袋子,合成也算袋子里的。op=auto 开关它
	// 操作:list / open / close / deposit(item=名字只存这一种;不给 = /stash 同一套"留在身上"规则)/ withdraw(item + count,不给 = 全取)/ auto
	public static class VoidBag
	{
		public const int BagItem = ItemID.VoidLens, LensProj = ProjectileID.VoidLens, ChestIndex = -5;
		// 11-25 鱼 六.1:袋子不在身上时以前只回 no_void_bag,不说可能在哪(其实被存进了家里箱子)
		public const string NoBagWhy = "no_void_bag: 背包里没有虚空袋(关着的也没有)。多半是存箱时被存进箱子了:/find_chests {\"item\":\"虚空袋\",\"go\":true} 找到装着它的箱子就自己去拿(或者按返回的 take 发 /chest_take {x,y,item});或者问队友有没有";
		const int Slots = 40, InvFrom = 10, InvEnd = 50;
		const float NearPx = 6 * 16f;
		const int SpawnTicks = 30;   // 放出弹幕到打开最多等这么久
		// 开着的时间:让看直播的人看得见在存取。东西少开满 MinOpen 再关,东西多摊开、MaxOpen 内做完
		const int MinOpenTicks = 60 * 3, MaxOpenTicks = 60 * 8, MinStepTicks = 6, MaxStepTicks = 24;

		enum Ph { Idle, Spawning, Working, Done }
		static Ph _ph = Ph.Idle;
		static string _op = "", _want = "", _keep = "";
		static int _count, _ticks, _openTicks, _stepTicks, _step;
		static bool _stayOpen;
		static readonly List<int> _work = new();
		// 按清单取(补给用):type → 还要取多少
		static readonly Dictionary<int, int> _need = new();
		static readonly Dictionary<string, int> _names = new();
		static string _workWhy = "";
		static Projectile _lens;

		public static string Last = "";
		public static string Outcome = "idle";
		public static string Reason = "";
		public static int LastMoved;
		public static bool IsRunning => _ph is Ph.Spawning or Ph.Working;

		public static bool Has(Player p) => p != null && p.useVoidBag();
		public static Chest Bag(Player p) => p.bank4;
		public static bool IsOpen(Player p) => p.chest == ChestIndex;

		// 袋子里有多少个这种东西
		public static int Count(Player p, int type)
		{
			int s = 0;
			foreach (var it in p.bank4.item.Take(Slots)) if (it != null && !it.IsAir && it.type == type) s += it.stack;
			return s;
		}

		public static int FreeSlots(Player p) => p.bank4.item.Take(Slots).Count(it => it == null || it.IsAir);

		static int InvFree(Player p)
		{
			int n = 0;
			for (int i = InvFrom; i < InvEnd && i < p.inventory.Length; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) n++;
			return n;
		}

		static Projectile FindLens(Player p)
		{
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr != null && pr.active && pr.owner == p.whoAmI && pr.type == LensProj && Vector2.Distance(p.Center, pr.Center) <= NearPx) return pr;
			}
			return null;
		}

		static Projectile Tracked(Player p)
		{
			int idx = p.voidLensChest.ProjectileLocalIndex;
			return idx >= 0 && idx < Main.maxProjectiles ? Main.projectile[idx] : null;
		}

		// 背包里能存进袋子的格:按名字只挑这一种,否则走 /stash 的规则。虚空袋自己、收藏的、钱币不存
		static IEnumerable<int> DepositSlots(Player p)
		{
			// 按名字先落到一种物品上(11-18:"石块"不连猩红石块一起),见 Stash.PickType
			var match = string.IsNullOrWhiteSpace(_want) ? null : Stash.Matcher(p.inventory.Take(InvEnd).ToList(), _want.Trim());
			// 11-21:给了 slots(BagRoom 腾格子)就只存这几格
			IEnumerable<int> src = _slots.Count > 0 ? _slots.Where(i => i >= 0 && i < InvEnd)
				: match == null
				? Stash.Storable(p, _keep)
				: Enumerable.Range(0, InvEnd).Where(i => p.inventory[i] != null && !p.inventory[i].IsAir && match(p.inventory[i]));
			// 11-27 day12 克 bug 17:关着的虚空袋(ClosedVoidBag)以前没挡,点名/给格子存时会把袋子存进它自己(见 IsBagItself)
			return src.Where(i => p.inventory[i] != null && !p.inventory[i].IsAir && !IsBagItself(p.inventory[i])
				&& !p.inventory[i].favorited && (!p.inventory[i].IsACoin || !string.IsNullOrWhiteSpace(_want)));
		}

		static IEnumerable<int> WithdrawSlots(Player p)
		{
			var match = _need.Count > 0 || string.IsNullOrWhiteSpace(_want) ? null : Stash.Matcher(p.bank4.item.Take(Slots).ToList(), _want.Trim());
			for (int i = 0; i < Slots && i < p.bank4.item.Length; i++)
			{
				var it = p.bank4.item[i];
				if (it == null || it.IsAir) continue;
				if (_need.Count > 0 ? !_need.ContainsKey(it.type) : match != null && !match(it)) continue;
				yield return i;
			}
		}

		// 开始一次。open 打开就留着(给人看/让 agent 自己看),deposit/withdraw 做完自己关
		// slots(11-21):deposit 只存背包这几格(BagRoom 用)
		static readonly List<int> _slots = new();
		public static bool Start(string op, string want, int count, string keep, out string why, Dictionary<int, int> need = null, IEnumerable<int> slots = null)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy"; return false; }
			_op = op;
			_slots.Clear();
			if (op == "deposit" && slots != null) _slots.AddRange(slots.Distinct());
			if (op is not ("open" or "deposit" or "withdraw")) { why = "bad_op"; return false; }
			// 11-27 day12 克 bug 17:袋子被存进了它自己里面(背包里没有、bank4 里有):原版打开虚空袋只看弹幕不看物品(AI_154_VoidLens、
			// HandleBeingInChestRange 都不查背包),照样放弹幕打开,这一次改成只把袋子取出来;原来要做的事取出来后再发一次
			_rescue = false;
			if (!Has(p))
			{
				int inside = InsideSlot(p);
				if (inside < 0) { why = NoBagWhy; Fail(why); return false; }
				if (InvFree(p) == 0) { why = "void_bag_inside_itself: 虚空袋被存进了它自己里面,背包 10~49 格没空位取不出来,先腾一格(/drop 或 /pet_bank deposit)再发 /void_bag"; Fail(why); return false; }
				DiagLog.Write($"[voidbag] 背包里没有虚空袋,它在虚空袋自己第 {inside} 格里:这次先把它取出来(原来要 {op})");
				_rescueOp = op;
				_rescue = true;
				_slots.Clear();
				op = "withdraw"; want = ""; count = 1;
				need = new Dictionary<int, int> { [p.bank4.item[inside].type] = 1 };
				_op = op;
			}
			if (PetBank.IsRunning) { why = "宠物存钱罐正开着"; Fail(why); return false; }
			_op = op; _want = want ?? ""; _keep = keep ?? ""; _count = count;
			_need.Clear();
			if (need != null) foreach (var kv in need) if (kv.Value > 0) _need[kv.Key] = kv.Value;
			// 没东西可挪就别开
			if (op == "deposit" && !DepositSlots(p).Any()) { why = "nothing_to_store"; Fail(why); return false; }
			if (op == "deposit" && FreeSlots(p) == 0 && !DepositSlots(p).Any(i => CanStack(p, p.inventory[i]))) { why = "void_bag_full"; Fail(why); return false; }
			if (op == "withdraw" && !WithdrawSlots(p).Any()) { why = string.IsNullOrWhiteSpace(want) && _need.Count == 0 ? "void_bag_empty" : "not_in_void_bag"; Fail(why); return false; }
			if (op == "withdraw" && InvFree(p) == 0) { why = "inventory_full"; Fail(why); return false; }
			_ticks = 0; LastMoved = 0; _stayOpen = op == "open";
			Outcome = "running"; Reason = "";
			InventoryUi.Hold();
			if (IsOpen(p) && Tracked(p)?.active == true) { BeginWork(p); return true; }
			if (p.chest != -1) { PetBank.Close(p); p.chest = -1; }
			_lens = FindLens(p);
			if (_lens == null)
			{
				// 和用虚空袋放出来的同一个弹幕:往面朝的方向飘一点停下
				var bag = p.inventory.FirstOrDefault(it => it != null && !it.IsAir && it.type == BagItem);
				// 11-27:袋子在它自己里面时背包里没有那件物品,来源换成 Misc
				var src = bag != null ? p.GetSource_ItemUse(bag) : p.GetSource_Misc("terrablind_voidbag_rescue");
				int idx = Projectile.NewProjectile(src,p.Center + new Vector2(p.direction * 20f, -6f), new Vector2(p.direction * 1.5f, 0f), LensProj, 0, 0f, p.whoAmI);
				_lens = idx >= 0 && idx < Main.maxProjectiles ? Main.projectile[idx] : null;
				if (_lens == null) { why = "放不出虚空袋"; Fail(why); return false; }
				SoundEngine.PlaySound(SoundID.Item130, p.Center);
			}
			_ph = Ph.Spawning;
			DiagLog.Write($"[voidbag] 放出虚空袋,准备{op}");
			return true;
		}

		// 虚空袋自己(开着 VoidLens / 关着 ClosedVoidBag 两种)。11-27 bug 17:以前只挡开着的那种
		public static bool IsBagItself(Item it) => it != null && !it.IsAir && it.type is ItemID.VoidLens or ItemID.ClosedVoidBag;

		// 袋子在它自己 bank4 的哪一格(没有 -1)
		public static int InsideSlot(Player p)
		{
			if (p?.bank4?.item == null) return -1;
			for (int i = 0; i < Slots && i < p.bank4.item.Length; i++) if (IsBagItself(p.bank4.item[i])) return i;
			return -1;
		}

		// 这一次是"把袋子从它自己里面取出来"(_rescueOp = 本来要做的 op)
		static bool _rescue;
		static string _rescueOp = "";

		static bool CanStack(Player p, Item it) =>
			it != null && p.bank4.item.Take(Slots).Any(b => b != null && !b.IsAir && b.type == it.type && b.prefix == it.prefix && b.stack < b.maxStack);

		static void Fail(string why) { Outcome = "failed"; Reason = why; DiagLog.Write($"[voidbag] {_op} 没做:{why}"); }

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (_ph == Ph.Spawning)
			{
				if (_lens == null || !_lens.active || _lens.type != LensProj) { Finish("failed", "虚空袋弹幕没了"); return; }
				// 等一两帧让它停稳(速度 ×0.94/帧),也让看的人看见它出来
				if (++_ticks < 8) return;
				if (!OpenUi(p, _lens)) { if (_ticks > SpawnTicks) Finish("failed", "虚空袋打不开(在和 NPC 说话/开着别的箱子?)"); return; }
				BeginWork(p);
				return;
			}
			// Working:袋子要一直开着(离远了、弹幕没了、关背包原版都会关)
			if (!IsOpen(p)) { EndWork(p, "虚空袋被关上了(" + (!Main.playerInventory ? "背包被关了" : "离开了/被打断") + ")"); return; }
			_openTicks++;
			if (_step < _work.Count && (++_stepTicks >= StepEvery() || _openTicks >= MaxOpenTicks))
			{
				_stepTicks = 0;
				do { DoOne(p, _work[_step++]); } while (_openTicks >= MaxOpenTicks && _step < _work.Count);
				if (_op == "withdraw" && (_count > 0 && LastMoved >= _count || _need.Count > 0 && _need.Values.All(v => v <= 0))) _step = _work.Count;
			}
			if (_step >= _work.Count && _openTicks >= MinOpenTicks) EndWork(p, _workWhy);
		}

		static int StepEvery() => System.Math.Clamp((MaxOpenTicks - 60) / System.Math.Max(1, _work.Count), MinStepTicks, MaxStepTicks);

		// 原版右键虚空袋那一套
		static bool OpenUi(Player p, Projectile lens)
		{
			if (p.talkNPC != -1 && Main.npcShop > 0) return false;
			p.SetTalkNPC(-1);
			Main.SetNPCShopIndex(0);
			p.chest = ChestIndex;
			p.voidLensChest.Set(lens);
			p.chestX = (int)(lens.Center.X / 16f);
			p.chestY = (int)(lens.Center.Y / 16f);
			InventoryUi.Open();
			SoundEngine.PlaySound(SoundID.Item130);
			Recipe.FindRecipes();
			return true;
		}

		static void BeginWork(Player p)
		{
			_ph = Ph.Working; _openTicks = 0; _stepTicks = 0; _step = 0; _work.Clear(); _names.Clear(); _workWhy = "";
			if (_op == "open") { Last = "打开虚空袋"; Finish("done", ""); return; }
			_work.AddRange(_op == "deposit" ? DepositSlots(p).ToList() : WithdrawSlots(p).ToList());
			DiagLog.Write($"[voidbag] 虚空袋开了,{_op} {_work.Count} 格");
		}

		static void DoOne(Player p, int slot)
		{
			if (_op == "deposit")
			{
				var it = p.inventory[slot];
				if (it == null || it.IsAir) return;
				string name = it.Name;
				int n = ContainerOps.PutSlot(p, p.bank4, slot);
				if (n <= 0) { if (FreeSlots(p) == 0) _workWhy = "void_bag_full"; return; }
				LastMoved++;
				_names[name] = _names.GetValueOrDefault(name) + n;
				SoundEngine.PlaySound(SoundID.Grab);
				return;
			}
			var b = p.bank4.item[slot];
			if (b == null || b.IsAir) return;
			int want = b.stack;
			if (_need.Count > 0) want = System.Math.Min(want, _need.GetValueOrDefault(b.type));
			else if (_count > 0) want = System.Math.Min(want, _count - LastMoved);
			if (want <= 0) return;
			int type = b.type; string bname = b.Name;
			int got = ContainerOps.TakeSlot(p, p.bank4, slot, want);
			if (got <= 0) { _workWhy = "inventory_full"; return; }
			LastMoved += got;
			if (_need.ContainsKey(type)) _need[type] -= got;
			_names[bname] = _names.GetValueOrDefault(bname) + got;
			SoundEngine.PlaySound(SoundID.Grab);
		}

		static void EndWork(Player p, string why)
		{
			string verb = _op == "deposit" ? "存进虚空袋" : "从虚空袋取出";
			Last = $"{verb} {LastMoved}{(_op == "deposit" ? " 格" : " 个")}:" + string.Join("、", _names.Select(kv => $"{kv.Key}x{kv.Value}")) + $"(开了 {_openTicks / 60f:0.#} 秒)";
			if (LastMoved == 0 && why.Length == 0)
				why = _op == "deposit" ? (FreeSlots(p) == 0 ? "void_bag_full" : "nothing_to_store") : "not_in_void_bag";
			if (!_stayOpen) Close(p);
			Finish(LastMoved > 0 ? "done" : "failed", why);
		}

		static void Finish(string outcome, string reason)
		{
			if (_rescue)
			{
				_rescue = false;
				bool back = Has(Main.LocalPlayer) || Main.LocalPlayer?.inventory.Any(IsBagItself) == true;
				reason = (back ? "虚空袋被存进了它自己里面,这次先把它取回背包了" : "虚空袋被存进了它自己里面,想取出来没成") + $";原来要做的 {_rescueOp} 没做,再发一次"
					+ (Main.LocalPlayer?.inventory.Any(it => it != null && it.type == ItemID.ClosedVoidBag) == true ? "(取出来的是关着的袋子,右键背包里的它切成开着才能用)" : "")
					+ (reason.Length > 0 ? ";" + reason : "");
			}
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
			DiagLog.Write($"[voidbag] {_op} {outcome} {reason} {Last}");
		}

		public static void Close(Player p)
		{
			if (!IsOpen(p)) return;
			p.chest = -1;
			p.voidLensChest.Clear();
			SoundEngine.PlaySound(SoundID.Item130);
			InventoryUi.Close();
			Recipe.FindRecipes();
		}

		// 原版"背包满了捡的东西自动进虚空袋"开关(右键背包里的虚空袋切换的那个)
		public static bool Auto(Player p) => p.IsVoidVaultEnabled;
		public static void SetAuto(Player p, bool on) => p.IsVoidVaultEnabled = on;

		public static string ListJson(Player p)
		{
			var sb = new StringBuilder("{\"ok\":true,\"has_bag\":").Append(Has(p) ? "true" : "false")
				// 11-27 bug 17:袋子在它自己里面(发 open/deposit/withdraw 任一个都会先把它取出来)
				.Append(!Has(p) && InsideSlot(p) >= 0 ? ",\"bag_inside_itself\":true,\"hint\":\"虚空袋被存进了它自己里面:发 /void_bag {\\\"op\\\":\\\"withdraw\\\"} 会先把它取回背包\"" : "")
				.Append(",\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"')
				.Append(",\"open\":").Append(IsOpen(p) ? "true" : "false")
				.Append(",\"auto_pickup\":").Append(Auto(p) ? "true" : "false")
				.Append(",\"free\":").Append(FreeSlots(p)).Append(",\"items\":[");
			bool first = true;
			for (int i = 0; i < Slots && i < p.bank4.item.Length; i++)
			{
				var it = p.bank4.item[i];
				if (it == null || it.IsAir) continue;
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"slot\":").Append(i).Append(",\"id\":").Append(it.type).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(it.Name)).Append("\",\"stack\":").Append(it.stack).Append('}');
			}
			return sb.Append("],\"inventory_free\":").Append(InvFree(p)).Append(",\"last\":\"").Append(HttpServerSystem.JsonEscPublic(Last)).Append("\"}").ToString();
		}
	}
}
