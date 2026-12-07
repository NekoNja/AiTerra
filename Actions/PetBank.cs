using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Audio;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【宠物存钱罐】(11-06 主播):打开的都是猪猪存钱罐那 40 格(player.bank,跟着人物走,换世界也在)。两种宠物:
	//   原版的切斯特、钱币槽(飞猪存钱罐):Projectile.TryGetContainerIndex 认它是存钱罐(-2),当场打开、存取、关上
	//   主播的 deepseek 模组(Ai娘皮肤)里的小鲸鱼 DeepSeekPet(和橙色那只):原版不认它,是那个模组自己做的交互 ——
	//     右键 → PetCarryPlayer.Interact 把它抱起来 → 抱稳了它自己 OpenChest(-2) 打开存钱罐 → 关背包它就放下。
	//     这里走它同一个入口(反射调 Interact),等存钱罐真开了再存取,完了关背包让它自己放下:动作、音效都是它的
	// 操作:
	//   open      只打开(背包也开着),看得见在存
	//   deposit   把背包里该存的存进去(和 /stash 同一套"留在身上"的规则;11-19 起魂/钥匙/boss 召唤物默认留身上);
	//             给了 item/items(好几样逗号分开或数组)就只存那几样,一次开罐全存完(11-19 克 bug 18)
	//   存取那几秒压住自动战斗用手(HoldsHand),走位照常
	//   withdraw  按名字取,或者全取;只放进背包空格(HomeStash:取出来的要整格存进家里的箱子,不和身上的并堆)
	public static class PetBank
	{
		const int BankSlots = 40, InvFrom = 10, InvEnd = 50;
		const float NearPx = 30 * 16f;
		const int OpenTicks = 150;   // 抱起来到存钱罐打开最多等这么久
		const int IdleTicks = 120;   // 小鲸鱼还在放下的动画里:等它落地再抱,最多等这么久
		// 【开着的时间】(11-06 主播:开启时间太短,要 5~10 秒):存钱罐开着至少 MinOpenTicks、最多 MaxOpenTicks,
		// 这段时间里一格一格地存/取,东西少就开满 5 秒再关,东西多就摊开、10 秒内做完
		const int MinOpenTicks = 60 * 5, MaxOpenTicks = 60 * 10, MinStepTicks = 6, MaxStepTicks = 30;

		enum Ph { Idle, WaitIdle, Opening, Working, Done }
		static Ph _ph = Ph.Idle;
		static string _op = "", _want = "", _keep = "";
		static int _count, _ticks, _openTicks, _stepTicks, _step;
		static readonly List<int> _work = new();
		static readonly Dictionary<string, int> _names = new();
		static string _workWhy = "";
		static Projectile _pet;
		static bool _modded;

		public static string Last = "";
		public static string Outcome = "idle";
		public static string Reason = "";
		public static int LastMoved;
		// withdraw 放进了背包哪几格
		public static readonly List<int> LastSlots = new();
		public static bool IsRunning => _ph is Ph.WaitIdle or Ph.Opening or Ph.Working;
		// 这一趟是 agent 发的(/pet_bank),TaskWatcher 只报这种(自动存钱、腾格子这类自己用的不推 task_done)
		public static bool ByAgent;

		// 【存取期间压住自动战斗用手】(11-19 联机第五天 克 bug 18:/pet_bank 常回"存钱罐被关上了(被打断:手上挥了武器/东西,战斗抢手)"
		// "抱了 4 次存钱罐都没打开",得先停 farm/寻路再存)。等落地、抱起来、开着存取的这几秒里 Combat.Tick / FightCoordinator 看到它就不换手、不挥
		// (写法同 Recall.HoldsHand、ItemUseCoordinator.HoldsHand),战斗不整个关、走位照常躲。
		// 血掉到三分之一以下、或者 boss 在场(FightBreak.BossInPlay)就放手:先打先躲,存钱罐被关上算被打断,打完再存
		public static bool HoldsHand
		{
			get
			{
				if (!IsRunning || _op == "open") return false;
				var p = Main.LocalPlayer;
				return p != null && p.active && !p.dead && p.statLife * 3 >= p.statLifeMax2 && !FightBreak.BossInPlay(p);
			}
		}

		// 身边能打开存钱罐的宠物。modded = 是 deepseek 模组那种要抱起来的
		public static Projectile FindPet(Player p, out bool modded) => FindPet(p, out modded, NearPx);

		// 召唤着能存东西的宠物,不管多远(刚用完魔镜,宠物还在原地,过几帧才瞬移跟上)
		public static bool HasPet(Player p) => FindPet(p, out _, float.MaxValue) != null;

		static Projectile FindPet(Player p, out bool modded, float maxPx)
		{
			modded = false;
			Projectile best = null;
			float bestD = float.MaxValue;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr == null || !pr.active || pr.owner != p.whoAmI) continue;
				bool vanilla = pr.TryGetContainerIndex(out int idx) && idx == -2;
				bool ds = !vanilla && IsDeepSeekPet(pr);
				if (!vanilla && !ds) continue;
				float d = Vector2.Distance(p.Center, pr.Center);
				if (d < bestD) { bestD = d; best = pr; modded = ds; }
			}
			return best != null && bestD <= maxPx ? best : null;
		}

		public static Projectile FindPet(Player p) => FindPet(p, out _);

		// deepseek 模组的 DeepSeekPet(以及继承它的橙色那只)。不引用那个模组,按类型名认
		internal static bool IsDeepSeekPet(Projectile pr)
		{
			if (pr.ModProjectile == null || pr.ModProjectile.Mod?.Name != "deepseek") return false;
			for (var t = pr.ModProjectile.GetType(); t != null && t != typeof(ModProjectile); t = t.BaseType)
				if (t.Name == "DeepSeekPet") return true;
			return false;
		}

		// 只存/取这一种物品(按 type,存的时候连热键栏一起找)。0 = 不限,走原来的规则。
		// 世界魔镜用它:平时放在宠物里,换世界前取出来,到了再放回去(WorldSwitch)
		static int _onlyType;
		// 11-21:onlySlot 扩成一组格(BagRoom 腾格子一次存几格)
		static readonly List<int> _onlySlots = new();

		// 背包 0~49 格里这种物品在哪几格。type = Coins:金币和铂金币,连 50~53 钱币栏一起(AutoCoinBank 用)
		public const int Coins = -1;
		// 【deposit 给了 item 就只存那几样】(11-16 联机第三天 bug 12:想只存召唤物,结果整个背包往宠物里倒,迷你鲨、熔火之怒都被存走;
		// 按名字存又一律 409 —— deposit 根本没看 item,存的是"该存的那批",召唤物按规则留身上,于是没东西可存)。
		// 给了 item(逗号分隔多个):背包 0~49 格里名字/id 对得上的、没收藏的都存,不管留身上的规则
		static IEnumerable<int> WantedSlots(Player p, string want)
		{
			var keys = want.Split(new[] { ',', '，', '、' }, System.StringSplitOptions.RemoveEmptyEntries).Select(k => k.Trim()).Where(k => k.Length > 0).ToArray();
			// 每个名字先落到一种物品上(11-18:"石块"只认石块,不连猩红石块一起存),见 Stash.PickType
			var pool = p.inventory.Take(InvEnd).ToList();
			var matchers = keys.Select(k => Stash.Matcher(pool, k)).ToList();
			for (int i = 0; i < InvEnd && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.favorited || it.IsACoin) continue;
				if (matchers.Any(m => m(it))) yield return i;
			}
		}

		// 取的时候好几个名字(11-19 克 bug 18:items 一次取好几样):每个名字在存钱罐里落到一种物品上,对上哪个都取
		static System.Func<Item, bool> BankMatcher(Player p, string want)
		{
			var pool = p.bank.item.Take(BankSlots).ToList();
			var ms = want.Split(new[] { ',', '，', '、' }, System.StringSplitOptions.RemoveEmptyEntries).Select(k => k.Trim()).Where(k => k.Length > 0)
				.Select(k => Stash.Matcher(pool, k)).ToList();
			return it => ms.Any(m => m(it));
		}

		static IEnumerable<int> InvSlotsOf(Player p, int type)
		{
			int end = type == Coins ? 58 : InvEnd;
			for (int i = 0; i < end && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir) continue;
				// 自动存钱只存金币和铂金币(主播 11-10),铜币银币留在身上零花
				if (type == Coins ? it.type is Terraria.ID.ItemID.GoldCoin or Terraria.ID.ItemID.PlatinumCoin : it.type == type) yield return i;
			}
		}

		public static bool InPet(Player p, int type) =>
			p.bank.item.Take(BankSlots).Any(it => it != null && !it.IsAir && it.type == type);

		// 开始一次存/取/打开。原版宠物当场做完;deepseek 的要等它抱起来、存钱罐打开,见 Tick
		// onlySlot >= 0:deposit 只存背包这一格(11-18 背包满捡不起 boss 宝藏袋,BossLoot 腾一格用)
		// slots(11-21):deposit 只存背包这几格(BagRoom 用)
		public static bool Start(string op, string want, int count, string keep, out string why, int onlyType = 0, int onlySlot = -1, IEnumerable<int> slots = null, bool agent = false)
		{
			why = "";
			if (!IsRunning) ByAgent = agent;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy"; return false; }
			if (op is not ("open" or "deposit" or "withdraw")) { why = "bad_op"; return false; }
			_pet = FindPet(p, out _modded);
			if (_pet == null) { why = "no_storage_pet"; Outcome = "failed"; Reason = why; return false; }
			_onlySlots.Clear();
			if (op == "deposit")
			{
				if (onlySlot >= 0 && onlySlot < InvEnd) _onlySlots.Add(onlySlot);
				if (slots != null) _onlySlots.AddRange(slots.Where(s => s >= 0 && s < InvEnd && !_onlySlots.Contains(s)));
			}
			// 没东西可挪就别抱起来开 5 秒
			bool canDeposit = _onlySlots.Count > 0 ? _onlySlots.Any(s => p.inventory[s] is { IsAir: false })
				: onlyType != 0 ? InvSlotsOf(p, onlyType).Any() : !string.IsNullOrWhiteSpace(want) ? WantedSlots(p, want).Any() : Stash.Storable(p, keep ?? "").Any();
			if (op == "deposit" && onlyType == 0 && !string.IsNullOrWhiteSpace(want) && !canDeposit) { why = "not_in_inventory"; Outcome = "failed"; Reason = why; return false; }
			if (op == "deposit" && !canDeposit) { why = FreeSlots(p) == 0 ? "pet_full" : "nothing_to_store"; Outcome = "failed"; Reason = why; return false; }
			// 【12-02 克 K8:存满不报错】宠物 40 格满了、要存的又没有能叠进去的同种,以前照样抱起来开 5 秒、回 running,最后算 done(reason 藏着 pet_full),
			// 东西一件没进去,背包一直 0~1 格。现在一格都存不进就当场报 pet_full(HTTP 409),列出要存的和宠物里装的
			if (op == "deposit")
			{
				var cand = _onlySlots.Count > 0 ? _onlySlots.Where(sl => p.inventory[sl] is { IsAir: false }).ToList()
					: (onlyType != 0 ? InvSlotsOf(p, onlyType) : !string.IsNullOrWhiteSpace(want) ? WantedSlots(p, want) : Stash.Storable(p, keep ?? "")).ToList();
				if (cand.Count > 0 && !cand.Any(sl => Fits(p, p.inventory[sl])))
				{
					why = $"pet_full: 宠物 {BankSlots} 格满了,要存的 {Names(p, cand)} 一件都放不进(也没有能叠进去的同种);宠物里:{WhereNote(p, 0, "")}。先 /pet_bank withdraw 取些出来、/home_stash 回家存箱,或 /drop 扔掉没用的";
					Outcome = "failed"; Reason = why; return false;
				}
			}
			var wmatch = op == "withdraw" && onlyType <= 0 && !string.IsNullOrWhiteSpace(want) ? BankMatcher(p, want) : null;
			if (op == "withdraw" && !p.bank.item.Take(BankSlots).Any(it => it != null && !it.IsAir && !it.IsACoin
				&& (onlyType > 0 ? it.type == onlyType : wmatch == null || wmatch(it))))
			{
				// 11-26 P1-7(鱼 4:pet_bank 返回 pet_empty,以为存进去的东西拿不出来):写清楚宠物里实际有什么、虚空袋里有没有那件,东西多半在别处
				why = (string.IsNullOrWhiteSpace(want) && onlyType == 0 ? "pet_empty" : "not_in_pet") + ":" + WhereNote(p, onlyType, want);
				Outcome = "failed"; Reason = why; return false;
			}
			_op = op; _want = want ?? ""; _keep = keep ?? ""; _count = count; _ticks = 0; _onlyType = onlyType; _pickTries = 0;
			LastSlots.Clear(); LastMoved = 0;
			Outcome = "running"; Reason = "";
			// 背包原来开没开先记下:deepseek 的宠物存钱罐由它自己开背包,不经过下面的 Open
			InventoryUi.Hold();
			if (p.chest == -2 && ReferenceEquals(TrackedPet(p), _pet)) { BeginWork(p); return true; }
			if (p.chest != -1) { p.chest = -1; InventoryUi.Close(); }
			if (!_modded)
			{
				OpenVanilla(p, _pet);
				BeginWork(p);
				return true;
			}
			// 小鲸鱼还被抱着/在放下:这时候点它是"放下",得等它落地(ai[2] 是抱的帧数,0 = 没抱)
			if (_pet.ai[2] != 0f) { _ph = Ph.WaitIdle; DiagLog.Write("[petbank] 小鲸鱼还没落地,等它落地再抱"); return true; }
			return Pick(p, out why);
		}

		// 【自动战斗挥武器时抱不起来】(11-13 联机直播:家门口打史莱姆,withdraw 报"手上在挥东西,抱不起来"/"存钱罐没打开",
		// 要连发好几次)。手上在挥就先等它挥完再抱;抱起来没打开(被下一下挥打断)就落地后重抱,最多 MaxPickTries 次
		static int _pickTries;
		const int MaxPickTries = 4, HandWaitTicks = 60 * 6;

		static bool Pick(Player p, out string why)
		{
			why = "";
			if (p.itemAnimation > 0)
			{
				_ph = Ph.WaitIdle; _ticks = 0;
				DiagLog.Write("[petbank] 手上在挥东西,等挥完再抱");
				return true;
			}
			_pickTries++;
			if (!DeepSeekInteract(p, _pet, out why)) { Finish("failed", why); return false; }
			_ph = Ph.Opening; _ticks = 0;
			DiagLog.Write($"[petbank] 抱起小鲸鱼 {_pet.Name},等存钱罐打开再{_op}");
			return true;
		}

		// 每帧调:等小鲸鱼落地 → 抱起来 → 存钱罐开了 → 一格一格地存/取,开满 5~10 秒再关
		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (!_pet.active) { Finish("failed", "宠物没了"); return; }
			if (_ph == Ph.WaitIdle)
			{
				if (p.chest == -2 && ReferenceEquals(TrackedPet(p), _pet)) { BeginWork(p); return; }
				if (_pet.ai[2] == 0f && p.itemAnimation == 0) { Pick(p, out _); return; }
				if (++_ticks > (p.itemAnimation > 0 ? HandWaitTicks : IdleTicks))
					Finish("failed", p.itemAnimation > 0 ? "手上一直在挥东西(在打怪?),抱不起来,打完再存取" : "小鲸鱼一直没落地");
				return;
			}
			if (_ph == Ph.Opening)
			{
				if (p.chest == -2 && ReferenceEquals(TrackedPet(p), _pet)) { BeginWork(p); return; }
				if (++_ticks > OpenTicks)
				{
					if (_pickTries < MaxPickTries) { _ph = Ph.WaitIdle; _ticks = 0; DiagLog.Write($"[petbank] 存钱罐没打开,落地后重抱(第{_pickTries}次)"); return; }
					Finish("failed", $"抱了 {_pickTries} 次存钱罐都没打开(手上在挥东西/被打断?)");
				}
				return;
			}
			// Working:存钱罐要一直开着(小鲸鱼那边:挥武器、钩爪、上坐骑、关背包都会让它放下、存钱罐关上)
			if (Combat.HoldsHand) _hand = true;
			if (p.chest != -2) { DiagLog.Write("[petbank] 关上时 " + Flags(p)); EndWork(p, "存钱罐被关上了(被打断:" + WhyClosed(p) + ")"); return; }
			_openTicks++;
			if (_step < _work.Count && (++_stepTicks >= StepEvery() || _openTicks >= MaxOpenTicks))
			{
				_stepTicks = 0;
				// 到 10 秒还没做完:剩下的一次做完
				do { DoOne(p, _work[_step++]); } while (_openTicks >= MaxOpenTicks && _step < _work.Count);
				if (_op == "withdraw" && _count > 0 && LastMoved >= _count) _step = _work.Count;
			}
			if (_step >= _work.Count && _openTicks >= MinOpenTicks) EndWork(p, _workWhy);
		}

		static bool _hand;
		// 小鲸鱼模组(PetCarryPlayer.CanCarry/PostUpdate)放下宠物、关存钱罐看的那几样
		static string Flags(Player p) =>
			$"chest={p.chest} inv={Main.playerInventory} talk={p.talkNPC} cc={p.CCed} noItems={p.noItems} invis={p.invis} sit={p.sitting.isSitting} grav={p.gravDir} grap={p.grapCount} anim={p.itemAnimation} mount={p.mount.Active} petAi2={_pet?.ai[2]} tracker={p.piggyBankProjTracker.ProjectileLocalIndex}";
		static string WhyClosed(Player p) =>
			p.itemAnimation > 0 || _hand ? "手上挥了武器/东西" + (_hand ? ",战斗抢手" : "")
			: p.grapCount > 0 ? "用了钩爪"
			: p.mount.Active ? "上了坐骑"
			: !Main.playerInventory ? "背包被关了"
			: "离宠物太远/别的箱子";

		// 每隔几帧做一格:东西多摊到 10 秒内,少的话每格隔半秒,开满 5 秒
		static int StepEvery() => System.Math.Clamp((MaxOpenTicks - 60) / System.Math.Max(1, _work.Count), MinStepTicks, MaxStepTicks);

		// 存钱罐开了:列出这次要挪的格。存 = 背包里该存的格;取 = 存钱罐里要取的格
		// 这件东西宠物里放得下吗:有空格,或者有没叠满的同种(原版 PutSlot 先叠再占空格)
		static bool Fits(Player p, Item it)
		{
			if (it == null || it.IsAir) return false;
			for (int i = 0; i < BankSlots && i < p.bank.item.Length; i++)
			{
				var b = p.bank.item[i];
				if (b == null || b.IsAir) return true;
				if (b.type == it.type && b.stack < b.maxStack && ItemLoader.CanStack(b, it)) return true;
			}
			return false;
		}

		static string Names(Player p, IEnumerable<int> slots)
		{
			var list = slots.Where(sl => p.inventory[sl] is { IsAir: false }).Select(sl => $"{p.inventory[sl].Name}x{p.inventory[sl].stack}").ToList();
			return string.Join("、", list.Take(8)) + (list.Count > 8 ? $" 等 {list.Count} 格" : "");
		}

		// 开存之前每格放的是什么(EndWork 核对哪些没存进去)
		static readonly List<(int slot, int type, string name)> _before = new();

		static void BeginWork(Player p)
		{
			_ph = Ph.Working; _openTicks = 0; _stepTicks = 0; _step = 0; _work.Clear(); _names.Clear(); _workWhy = ""; _hand = false; _before.Clear();
			// 只打开:开着留给人看,不计时、不关,/pet_bank close 关
			if (_op == "open") { Last = "打开宠物存钱罐"; Finish("done", ""); return; }
			if (_op == "deposit" && _onlySlots.Count > 0) _work.AddRange(_onlySlots.Where(s => p.inventory[s] is { IsAir: false }));
			else if (_op == "deposit") _work.AddRange(_onlyType != 0 ? InvSlotsOf(p, _onlyType).ToList() : !string.IsNullOrWhiteSpace(_want) ? WantedSlots(p, _want).ToList() : Stash.Storable(p, _keep).ToList());
			else if (_op == "withdraw")
			{
				// 按名字取也先落到一种物品上(11-18:"石块"别把猩红石块也取出来),见 Stash.PickType
				var match = string.IsNullOrWhiteSpace(_want) ? null : BankMatcher(p, _want);
				for (int i = 0; i < BankSlots && i < p.bank.item.Length; i++)
				{
					var it = p.bank.item[i];
					if (it == null || it.IsAir || it.IsACoin) continue;
					if (_onlyType > 0 ? it.type != _onlyType : match != null && !match(it)) continue;
					// 取全部(没点名)时放置类增益物留在罐里,不然回家存箱子就把 buff 存没了(11-22 BuffStations)
					if (_onlyType <= 0 && match == null && BuffStations.Is(it)) continue;
					_work.Add(i);
				}
			}
			if (_op == "deposit") foreach (int sl in _work) if (p.inventory[sl] is { IsAir: false } bi) _before.Add((sl, bi.type, bi.Name));
			DiagLog.Write($"[petbank] 存钱罐开了,{_op} {_work.Count} 格,开着 {MinOpenTicks / 60}~{MaxOpenTicks / 60} 秒 | " + Flags(p));
		}

		static void DoOne(Player p, int slot)
		{
			if (_op == "deposit")
			{
				var it = p.inventory[slot];
				if (it == null || it.IsAir) return;
				string name = it.Name;
				int n = ContainerOps.PutSlot(p, p.bank, slot);
				if (n <= 0) { if (FreeSlots(p) == 0) _workWhy = "pet_full"; return; }
				LastMoved++;
				_names[name] = _names.GetValueOrDefault(name) + n;
				SoundEngine.PlaySound(SoundID.Grab);
				return;
			}
			if (_op != "withdraw" || _count > 0 && LastMoved >= _count) return;
			var b = p.bank.item[slot];
			if (b == null || b.IsAir) return;
			int to = EmptySlot(p);
			if (to < 0) { _workWhy = "inventory_full"; return; }
			int take = _count > 0 ? System.Math.Min(b.stack, _count - LastMoved) : b.stack;
			if (take < b.stack)
			{
				var piece = b.Clone();
				piece.stack = take;
				b.stack -= take;
				p.inventory[to] = piece;
			}
			else
			{
				p.inventory[to] = b;
				p.bank.item[slot] = new Item();
			}
			LastMoved += take;
			LastSlots.Add(to);
			_names[p.inventory[to].Name] = _names.GetValueOrDefault(p.inventory[to].Name) + take;
			ActionTags.Count("获取", p.inventory[to].type, take, p.inventory[to].Name);   // 头顶显示(11-18 主播)
			SoundEngine.PlaySound(SoundID.Grab);
		}

		// 取不出来时说清楚:宠物(存钱罐)里现在有什么(钱另算),要的那件在不在虚空袋/背包里
		static string WhereNote(Player p, int onlyType, string want)
		{
			var inPet = p.bank.item.Take(BankSlots).Where(it => it != null && !it.IsAir && !it.IsACoin).GroupBy(it => it.Name).Select(g => $"{g.Key}x{g.Sum(i => i.stack)}").ToList();
			int coins = p.bank.item.Take(BankSlots).Count(it => it != null && !it.IsAir && it.IsACoin);
			string s = inPet.Count == 0 ? $"宠物里没有东西{(coins > 0 ? $"(只有 {coins} 格钱)" : "")}" : $"宠物里有 {inPet.Count} 种:" + string.Join("、", inPet.Take(10));
			bool Wanted(Item it) => it != null && !it.IsAir && (onlyType > 0 ? it.type == onlyType : !string.IsNullOrWhiteSpace(want) && Stash.Matches(it, want));
			if (onlyType > 0 || !string.IsNullOrWhiteSpace(want))
			{
				int v = p.bank4?.item?.Where(Wanted).Sum(i => i.stack) ?? 0;
				int b = p.inventory.Take(58).Where(Wanted).Sum(i => i.stack);
				int c = StashLedger.CountInChests(p, onlyType > 0 ? onlyType : p.inventory.Concat(p.bank4?.item ?? System.Array.Empty<Item>()).FirstOrDefault(Wanted)?.type ?? 0);
				if (v > 0) s += $";要的在虚空袋里有 {v} 个(/void_bag withdraw)";
				if (b > 0) s += $";背包里本来就有 {b} 个";
				if (c > 0) s += $";存过的箱子里有 {c} 个(/stash_take)";
			}
			return s;
		}

		static void EndWork(Player p, string why)
		{
			string verb = _op == "deposit" ? "存进宠物" : "从宠物取出";
			Last = $"{verb} {LastMoved}{(_op == "deposit" ? " 格" : " 个")}:" + string.Join("、", _names.Select(kv => $"{kv.Key}x{kv.Value}")) + $"(开了 {_openTicks / 60f:0.#} 秒)";
			if (LastMoved == 0 && why.Length == 0)
				why = _op == "deposit" ? (FreeSlots(p) == 0 ? "pet_full" : "nothing_to_store") : string.IsNullOrWhiteSpace(_want) ? "pet_empty" : "not_in_pet";
			// 12-02 K8:存完核对:要存的格里还剩的(宠物满了/被打断)列出来;存进一部分 = partial,一件没进 = failed
			string outcome = LastMoved > 0 ? "done" : "failed";
			if (_op == "deposit")
			{
				var left = new Dictionary<string, int>();
				foreach (var (sl, type, name) in _before)
					if (p.inventory[sl] is { IsAir: false } li && li.type == type) left[name] = left.GetValueOrDefault(name) + li.stack;
				if (left.Count > 0)
				{
					string leftText = string.Join("、", left.Select(kv => $"{kv.Key}x{kv.Value}"));
					bool full = FreeSlots(p) == 0;
					why = (full ? "pet_full" : why.Length > 0 ? why : "not_all_stored") + $": 没存进去的:{leftText}" + (full ? $"(宠物 {BankSlots} 格满了)" : "");
					if (LastMoved > 0) outcome = "partial";
				}
			}
			Close(p);
			Finish(outcome, why);
		}

		static Projectile TrackedPet(Player p)
		{
			int idx = p.piggyBankProjTracker.ProjectileLocalIndex;
			return idx >= 0 && idx < Main.maxProjectiles ? Main.projectile[idx] : null;
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
			DiagLog.Write($"[petbank] {_op} {outcome} {reason} {Last}");
		}

		// 原版右键切斯特/飞猪那一套:chest = -2、记下是哪只宠物、背包打开、开箱声
		static void OpenVanilla(Player p, Projectile pet)
		{
			p.SetTalkNPC(-1);
			Main.SetNPCShopIndex(0);
			p.OpenChest((int)(pet.Center.X / 16f), (int)(pet.Center.Y / 16f), -2);
			p.piggyBankProjTracker.Set(pet);
			InventoryUi.Open();
			SoundEngine.PlaySound(SoundID.MenuOpen);
			Recipe.FindRecipes();
		}

		// deepseek 模组右键宠物走的那个入口:PetCarryPlayer.Interact(DeepSeekPet)。返回 true = 抱起来了
		static bool DeepSeekInteract(Player p, Projectile pet, out string why)
		{
			why = "";
			ModPlayer carry = null;
			foreach (var m in p.ModPlayers)
				if (m.GetType().FullName == "deepseek.Common.PetCarryPlayer") { carry = m; break; }
			var interact = carry?.GetType().GetMethod("Interact", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
			if (interact == null) { why = "deepseek 模组的 PetCarryPlayer.Interact 找不到(模组版本变了?)"; return false; }
			if (p.itemAnimation > 0) { why = "手上在挥东西,抱不起来"; return false; }
			bool ok = interact.Invoke(carry, new object[] { pet.ModProjectile }) is true;
			if (!ok) why = "小鲸鱼没抱起来(人在别的箱子/和 NPC 说话?)";
			return ok;
		}

		// 关上:原版的直接关;deepseek 的关背包,它自己放下宠物、关存钱罐
		public static void Close(Player p)
		{
			if (p.chest != -2) return;
			if (!_modded)
			{
				p.chest = -1;
				p.piggyBankProjTracker.Clear();
				SoundEngine.PlaySound(SoundID.MenuClose);
			}
			InventoryUi.Close();
			Recipe.FindRecipes();
		}

		public static int FreeSlots(Player p) => p.bank.item.Take(BankSlots).Count(it => it == null || it.IsAir);

		static int EmptySlot(Player p)
		{
			for (int i = InvFrom; i < InvEnd && i < p.inventory.Length; i++)
				if (p.inventory[i] == null || p.inventory[i].IsAir) return i;
			return -1;
		}

		public static int ItemCount(Player p) => p.bank.item.Take(BankSlots).Count(it => it != null && !it.IsAir && !it.IsACoin);

		public static string ListJson(Player p)
		{
			var pet = FindPet(p, out bool modded);
			// 11-24 克文第 19 条:主播装小鲸鱼之前,list 照样回 ok、列出 36 格东西(pet:null),deposit 却回 no_storage_pet;
			// 克照着 list 在聊天里说了两次"存进去了"。没宠物就先说没宠物;下面的 items 是存钱罐里原有的,现在拿不到
			var sb = new StringBuilder("{\"ok\":").Append(pet == null ? "false,\"error\":\"no_storage_pet\",\"detail\":\"" + HttpServerSystem.JsonEscPublic(
					"身边没有存钱罐宠物(小鲸鱼/飞猪…没召出来或离太远):现在存不进也取不出。下面 items 是存钱罐里原有的东西,召出宠物后才能用") + "\"" : "true")
				.Append(",\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\",\"pet\":");
			sb.Append(pet == null ? "null" : $"{{\"name\":\"{HttpServerSystem.JsonEscPublic(pet.Name)}\",\"type\":{pet.type},\"deepseek\":{(modded ? "true" : "false")},\"at\":[{(int)(pet.Center.X / 16f)},{(int)(pet.Center.Y / 16f)}]}}");
			sb.Append(",\"open\":").Append(p.chest == -2 ? "true" : "false").Append(",\"free\":").Append(FreeSlots(p)).Append(",\"items\":[");
			bool first = true;
			for (int i = 0; i < BankSlots && i < p.bank.item.Length; i++)
			{
				var it = p.bank.item[i];
				if (it == null || it.IsAir) continue;
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"slot\":").Append(i).Append(",\"id\":").Append(it.type).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(it.Name)).Append("\",\"stack\":").Append(it.stack).Append('}');
			}
			int invFree = 0;
			for (int i = InvFrom; i < InvEnd && i < p.inventory.Length; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) invFree++;
			return sb.Append("],\"inventory_free\":").Append(invFree).Append(",\"last\":\"").Append(HttpServerSystem.JsonEscPublic(Last)).Append("\"}").ToString();
		}
	}
}
