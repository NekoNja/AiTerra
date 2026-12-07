using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【有消耗品就用掉】。药水、瓶装灌注、吃的攒在背包里只占格子,DeepSeek 背包老是满一大半就是这些。
	// 加 buff 的:buff 没了或快没了就用一个,和原版快捷 buff 键一样当场生效、不举手,打着架也能喝,不跟战斗抢手。
	// 永久加属性的(生命水晶、魔力水晶、生命果……)得真举起来用,只在闲着、身边没怪的时候用。
	// 不用的:
	//   - 黑曜石皮药水:留着下地狱(用户点名)
	//   - 回忆、传送、虫洞、返回药水:人会被挪走,手上的活全废
	//   - 重力、水上行走药水:导航的物理模型不认,跳跃落点全错
	//   - 变性药水
	//   - 回血回蓝的:保命反射要用,满血喝了还会吃药水病
	//   - Boss 召唤物
	public static class AutoConsume
	{
		public static bool Enabled = true;
		// 【喝增益药水】(主播 11-13:"把自动喝药水关掉,让药水自动进入药水袋子"):装了「更好的体验」默认不喝 —— 药水进药水袋,
		// 同种够 30 瓶(两人合计,见 PotionPool)就是无尽增益。null = 跟着有没有装 ImproveGame;/auto_consume {"drink_buffs":true|false} 改。
		// 黑曜石皮肤(熔岩保命 RefillObsidianSkin)、生命水晶这类永久提升、回血药(SurvivalReflex)不归这个开关
		public static bool? DrinkBuffsSetting;
		public static bool DrinkBuffs => DrinkBuffsSetting ?? !ImproveBags.Loaded;

		const string Log = "[consume]";
		const string Owner = "consume";
		const int ScanEvery = 30;
		// buff 只剩这么久就当没有。光芒和鱼鳃被配置每帧续 2 帧,按"有没有"判的话这两种药永远喝不掉
		const int LowTicks = 60;
		// 举一次最多等这么久
		const int UseTicks = 120;

		static readonly HashSet<int> Never = new()
		{
			ItemID.ObsidianSkinPotion,
			ItemID.RecallPotion, ItemID.TeleportationPotion, ItemID.WormholePotion, ItemID.PotionOfReturn,
			ItemID.GravitationPotion, ItemID.WaterWalkingPotion, ItemID.GenderChangePotion,
		};

		static readonly HashSet<int> Upgrades = new()
		{
			ItemID.LifeCrystal, ItemID.ManaCrystal, ItemID.LifeFruit,
			ItemID.AegisCrystal, ItemID.AegisFruit, ItemID.ArcaneCrystal, ItemID.Ambrosia,
			ItemID.GummyWorm, ItemID.GalaxyPearl, ItemID.ArtisanLoaf,
			// 专家模式肉山宝藏袋里的恶魔之心:吃了多一个饰品栏(11-12),吃完 AccessoryFill 往新格子戴一件
			ItemID.DemonHeart,
		};

		// 吃饱有三档,吃哪个都会互相顶掉
		static readonly HashSet<int> WellFed = new() { BuffID.WellFed, BuffID.WellFed2, BuffID.WellFed3 };

		static readonly Dictionary<string, int> _used = new();
		// 举了一次没少的(生命水晶吃满 15 个)这一局不再试,不然闲着就一直举
		static readonly HashSet<int> _useless = new();
		static int _slot = -1, _type, _before, _ticks;
		static bool _swung;

		public static bool Busy => _slot >= 0;

		public static void Tick(Player p)
		{
			// 保命,不看开关:自动用消耗品关了、人被叫停了也照做
			if (!p.dead && Main.GameUpdateCount % ScanEvery == 0) RefillObsidianSkin(p);
			// 天顶/饥荒世界保命(11-29):饿了就吃、上岸摘鱼鳃、黑处喝光芒。同样不看开关
			if (!p.dead && Main.GameUpdateCount % ScanEvery == 0) { Hunger.Tick(p); GillsGuard.Tick(p); }
			// 12-02 鱼4/K12:/use_item 点名要用的东西,每帧看手空没空、空了就举(排在寻路/挖矿/放块那些提前 return 的分支前面)
			if (!Busy && _req is { Done: false }) TryStartReq(p);
			if (Busy) { TickUse(p); return; }
			if (_req is { Done: false }) return;   // 还在等手:别的自动吃喝先不动
			if (!Enabled || Manual.On || p.dead || Main.GameUpdateCount % ScanEvery != 0) return;

			if (DrinkBuffs)
			{
				for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				{
					var it = p.inventory[i];
					if (IsBuff(it) && Wanted(p, it)) Drink(p, it);
				}
				// 12-02 K2:增益药都被「更好的体验」每 2 秒收进药水袋了,上面只看背包,一瓶也喝不到(史王第一回合 used:{})。
				// 袋子里没到无尽门槛的那几种(到了门槛更好的体验自己给无尽 buff,喝了反而掉出门槛)也喝:直接从袋子里扣一瓶
				DrinkFromBag(p);
			}

			// 真举手的只在闲着时用:有活、有怪、手上在挥都不行
			// 11-19:宠物存钱罐开着时也不举手(一举手小鲸鱼就放下,克 bug 18)
			bool handFree = !(Combat.HoldsHand || AgentHold.HoldsHand || ItemUseCoordinator.HoldsHand || PetBank.IsRunning || p.itemAnimation > 0);
			// 12-02 鱼4:/use_item 点名排队的生命/魔力水晶、生命果不看有没有活、身边有没有怪(寻路、挖矿时也吃,手空就举)
			if (handFree && UpgradeSlot(p, true) is int asked && asked >= 0) { BeginUse(p, asked, steal: true); if (Busy) return; }
			if (StateSnapshotPlayer.AnyWork() || LootPickup.FoeNear(p) || !handFree) return;
			int slot = UpgradeSlot(p, false);
			if (slot >= 0) BeginUse(p, slot);
		}

		// ---------------- 12-02 鱼4/K12:/use_item 的逐帧按键 ----------------
		// 以前 /use_item 只塞一个 PendingControl,它在 StateSnapshotPlayer 链尾才生效:寻路、挖矿、放块、直通车这些分支每帧提前 return,
		// 还自己 Take(Ax.Use) 换镐/平台 —— 寻路时连按 8 次都是 not_used(「按了但手上不是它,现在拿着 木平台/铁镐」)。
		// 现在 HTTP 线程只登记一个请求,这里每帧(在那些 return 之前)看手:空着就拿 Ax.Use 举起来按,和自动吃水晶同一套 TickUse。
		// 手被占着:战斗(combat/bossfire)看到 AgentHoldsHand 自己放手;寻路/挖矿/直通车这类「能重来」的等 StealAfter 帧还不放就只抢 Use 这一个方面;
		// 回城/召唤/世界魔镜/存钱罐/撒旦座子/环境改造枪/item_use 这类正举着东西的,等它们用完,到点还没空就报是谁占着
		sealed class Req
		{
			public int Id, Type, Slot, Hot = -1;
			public uint At, Until;
			public bool Done, Swung, Consumed, Started;
			public string Holder = "", Why = "";
		}
		static Req _req;
		static int _reqSeq;
		static bool _manual;   // 正在举的这一次是 /use_item 点名的
		const int ReqWaitTicks = 150, StealAfter = 20;

		// 战斗看到这个就这一下不换武器、不挥(同 ItemUseCoordinator.HoldsHand),最多 ReqWaitTicks 帧
		public static bool AgentHoldsHand => _req is { Done: false } && Main.GameUpdateCount < _req.Until + UseTicks + 30;

		// HTTP 线程经 OnMain 调。slot<0 = 按种类找。返回请求号
		public static int Request(Player p, int type, int slot)
		{
			if (Busy && _manual) EndUse(p, false);
			if (_req is { Done: false } old) { old.Done = true; old.Why = "被下一次 /use_item 顶掉"; }
			_req = new Req { Id = ++_reqSeq, Type = type, Slot = slot, At = Main.GameUpdateCount, Until = Main.GameUpdateCount + ReqWaitTicks };
			DiagLog.Write($"{Log} /use_item 点名用 {Lang.GetItemNameValue(type)}(请求 {_req.Id}),等手空了举起来;现在 {AxisLock.Dump()}");
			return _req.Id;
		}

		public readonly struct ReqView
		{
			public readonly bool Known, Done, Started, Swung, Consumed;
			public readonly int Hot;
			public readonly string Holder, Why;
			public ReqView(bool known, bool done, bool started, bool swung, bool consumed, int hot, string holder, string why)
			{ Known = known; Done = done; Started = started; Swung = swung; Consumed = consumed; Hot = hot; Holder = holder ?? ""; Why = why ?? ""; }
		}

		public static ReqView ReqState(int id) =>
			_req == null || _req.Id != id ? new ReqView(false, true, false, false, false, -1, "", "请求不见了(被顶掉)")
			: new ReqView(true, _req.Done, _req.Started, _req.Swung, _req.Consumed, _req.Hot, _req.Holder, _req.Why);

		// HTTP 等超时了:撤掉还没举完的请求
		public static void CancelReq(int id, string why)
		{
			if (_req == null || _req.Id != id || _req.Done) return;
			if (Busy && _manual) EndUse(Main.LocalPlayer, false);
			FinishReq(why);
		}

		// 正举着东西、不能抢的那几样(不走 AxisLock 的)
		static string HandFlagHolder()
		{
			if (Recall.HoldsHand) return "回城(举着魔镜/回忆药水)";
			if (SummonJob.HoldsHand) return "用召唤物(SummonJob)";
			if (WorldSwitch.HoldsHand) return "世界魔镜";
			if (PetBank.HoldsHand) return "开宠物存钱罐";
			if (Dd2Defense.HoldsHand) return "撒旦军队右键水晶座/放哨兵";
			if (Clentaminate.HoldsHand) return "环境改造枪";
			if (ItemUseCoordinator.HoldsHand) return "/item_use 在用的东西";
			if (DarkGuard.HoldsHand) return "黑处举着光源(DarkGuard)";
			return "";
		}

		static void FinishReq(string why)
		{
			if (_req == null || _req.Done) return;
			_req.Done = true;
			if (_req.Why.Length == 0) _req.Why = why;
			// 抢了手还没举起来就到点了:还回去
			if (!Busy && AxisLock.Has(Owner, Ax.Use)) AxisLock.Release(Owner);
			DiagLog.Write($"{Log} /use_item 请求 {_req.Id} {Lang.GetItemNameValue(_req.Type)} 结束:{why}");
		}

		static void TryStartReq(Player p)
		{
			var r = _req;
			uint now = Main.GameUpdateCount;
			if (p.dead) { FinishReq("人死了"); return; }
			if (now > r.Until) { FinishReq($"等了 {(now - r.At) / 60f:0.#} 秒手一直被占着:{(r.Holder.Length > 0 ? r.Holder : "Use=" + AxisLock.Held(Ax.Use))}"); return; }
			int from = r.Slot >= 0 && r.Slot < 58 && p.inventory[r.Slot] is { } si && !si.IsAir && si.type == r.Type ? r.Slot : FindSlot(p, r.Type);
			if (from < 0 || from >= 50) { FinishReq(from < 0 ? "背包里已经没有了(被用掉/扔掉/存走了)" : "在钱币/弹药栏里,举不起来"); return; }
			string holder = "";
			if (HandFlagHolder() is { Length: > 0 } f) holder = f;
			else if (p.noItems || p.CCed) holder = "被缴械/定身(诅咒、冰冻之类),原版这时什么都用不了";
			else
			{
				string h = AxisLock.Held(Ax.Use);
				if (h.Length > 0 && h != Owner)
				{
					// 战斗看到 AgentHoldsHand 下一帧自己放;寻路/挖矿/直通车这类等一会儿还不放就只抢 Use。
					// 先抢再等手上那一下挥完:寻路挖格是按住连挥的,不先抢 itemAnimation 永远 >0
					bool fight = h is "combat" or BossFire.Owner;
					if (!fight && now - r.At >= StealAfter)
					{
						AxisLock.Steal(Owner, Ax.Use, () => Busy || _req is { Done: false });
						DiagLog.Write($"{Log} /use_item 抢过 Use(原持有 {h},等了 {now - r.At} 帧)");
						r.Holder = h;
					}
					else holder = fight ? $"自动战斗({h})" : $"{h}(等它放手,{StealAfter} 帧后抢)";
				}
				if (holder.Length == 0 && p.itemAnimation > 0 && p.HeldItem?.type != r.Type) holder = $"手上正挥着 {p.HeldItem?.Name}(等这一下挥完)";
			}
			if (holder.Length > 0) { r.Holder = holder; return; }
			BeginUse(p, from, steal: true, manual: true);
		}

		static int FindSlot(Player p, int type)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] is { } it && !it.IsAir && it.type == type) return i;
			return -1;
		}

		// 12-02 鱼5:自动吃掉的水晶记一下(/craft 合出魔力水晶,接着 /use_item 报「背包里没有」—— 其实是这里闲着时先吃了)
		static readonly Dictionary<int, (uint tick, int count)> _autoAte = new();
		public static bool RecentlyAte(int type, int withinTicks, out int count, out int agoTicks)
		{
			count = 0; agoTicks = 0;
			if (!_autoAte.TryGetValue(type, out var a) || Main.GameUpdateCount - a.tick > withinTicks) return false;
			count = a.count; agoTicks = (int)(Main.GameUpdateCount - a.tick);
			return true;
		}

		// K2:药水袋里没到无尽门槛的增益药,缺这个 buff 就从袋子里扣一瓶喝。够门槛的、两人合计够门槛的(PotionPool)不碰,喝了会掉出无尽
		static void DrinkFromBag(Player p)
		{
			if (!ImproveBags.Loaded) return;
			int need = ImproveBags.PotionRequirement();
			var seen = new HashSet<int>();
			foreach (var it in ImproveBags.PotionBagItems(p).ToList())
			{
				if (!IsBuff(it) || !seen.Add(it.type)) continue;
				if (ImproveBags.InfinitePotionsOn() && (ImproveBags.BagCount(p, it.type) >= need || PotionPool.LastPooled.Contains(it.buffType))) continue;
				if (!Wanted(p, it)) continue;
				string name = it.Name;
				int type = it.type;
				if (ImproveBags.UseOneInBag(p, type, x => Drink(p, x)))
					DiagLog.Write($"{Log} 背包里没有,从药水袋喝了 {name}(袋里还剩 {ImproveBags.BagCount(p, type)},无尽门槛 {need})");
			}
		}

		// 背包里第一个该吃的永久提升(没吃满、没放弃、不在重试冷却里、原版此刻能用)。askedOnly = 只找 /use_item 点名排队的那几样
		static int UpgradeSlot(Player p, bool askedOnly)
		{
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || !Upgrades.Contains(it.type) || _useless.Contains(it.type)) continue;
				bool asked = _asked.TryGetValue(it.type, out uint until) && Main.GameUpdateCount < until;
				if (askedOnly && !asked) continue;
				if (Maxed(p, it.type)) continue;
				if (!asked && _retryAt.TryGetValue(it.type, out uint ra) && Main.GameUpdateCount < ra) continue;
				if (!CombinedHooks.CanUseItem(p, it)) continue;
				return i;
			}
			return -1;
		}

		// 【挖矿间隙吃生命水晶】(11-30 传奇档第一天克 bug 21:挖矿任务占着手,/use_item 吃水晶报"正在挥东西",只能先停挖矿;
		// 挖到的水晶有时自动吃、有时不吃)。
		// "有时不吃"的原因:上面 Tick 只在完全闲着时举手 —— AnyWork()(挖矿、寻路、存箱…任何一样在跑)、身边看得见敌怪(FoeNear)、
		// 战斗/AgentHold 占着手、手上在挥,都不吃;一次没挥起来还要等 10 秒再试。/mine_item 挖到水晶时任务还在跑,
		// 收工后 agent 往往马上又发下一单(或寻路回家),一直闲不下来,水晶就一直躺在包里;碰巧收工后站着没怪才吃上。
		// 现在 Harvest 每次开挥下一格之前问这里:有该吃的(开关开着的 Upgrades,或 /use_item 点名排队的)就先吃,
		// 拿 Use 锁举起来(约半秒),Harvest 拿不到锁就等,吃完接着挖。只看手(战斗占手、手上在挥就不吃),不看身边有没有怪 —— 挖矿本来就在挥镐
		static readonly Dictionary<int, uint> _asked = new();
		const int AskTicks = 120 * 60;   // 点名排队两分钟内有效

		public static bool IsUpgrade(int type) => Upgrades.Contains(type);

		// /use_item 点名要吃、手被挖矿占着:排进挖矿间隙(不看自动用消耗品的开关、不等重试冷却)
		public static void Ask(int type)
		{
			_asked[type] = Main.GameUpdateCount + AskTicks;
			_retryAt.Remove(type);
			DiagLog.Write($"{Log} {Lang.GetItemNameValue(type)} 排进挖矿间隙,下一次挥镐前吃");
		}

		// Harvest 开挥下一格之前调。返回 true = 正在吃(或刚举起来),这一帧别挥,等吃完
		public static bool EatBetweenSwings(Player p)
		{
			if (Busy) return true;
			// 12-02:/use_item 点名的在等手 → 挖矿这一下先别挥,让它拿
			if (_req is { Done: false }) return true;
			if (p == null || p.dead || Manual.On || p.itemAnimation > 0) return false;
			if (Combat.HoldsHand || AgentHold.HoldsHand || ItemUseCoordinator.HoldsHand || PetBank.IsRunning) return false;
			int slot = UpgradeSlot(p, !Enabled);
			if (slot < 0) return false;
			// Harvest 两格之间已经放了 Use 锁;万一还攥着(别的路径进来),调用方先放
			BeginUse(p, slot);
			if (Busy) DiagLog.Write($"{Log} 挖矿间隙:先吃 {Lang.GetItemNameValue(_type)},吃完接着挖");
			return Busy;
		}

		// 黑曜石皮平时不碰,留着下地狱。只有一种情况自己喝:身子碰着岩浆,免疫快到期或者根本没有。
		// 寻路在免疫够用时会从岩浆里走,走到一半药效见底,不续就是泡在岩浆里等死
		// 还有一种:碰着烫的方块(狱炎石、狱炎石砖、陨石,TileID.Sets.TouchDamageHot)或者已经烧起来了(Burning),
		// 又没有 fireWalk(黑曜石骷髅这类饰品、黑曜石皮药水都给)。1105 地狱遗迹里挖狱石,一路贴着狱炎石砖走,烧了十几秒烧死,
		// 身上 9999 瓶黑曜石皮一瓶没喝
		static void RefillObsidianSkin(Player p)
		{
			bool lava = LavaWade.ImmuneTicks <= LavaWade.RefillTicks && LavaWade.Touches(p);
			// 身边 3 格有岩浆、免疫不够寻路用了(剩不到 PlanTicks,寻路就把岩浆当墙):提前续。
			// 1105 地狱挖狱石,人站在岩浆坑边上、没碰着,黑曜石皮耗到剩 6 秒,寻路起点一列压着岩浆报 bad_start,连着 6 坨够不着
			bool nearLava = !lava && LavaWade.ImmuneTicks < LavaWade.PlanTicks && LavaNear(p, 3);
			bool fireSafe = p.fireWalk || LavaWade.InfiniteBuff || (p.FindBuffIndex(BuffID.ObsidianSkin) is int bi && bi >= 0 && p.buffTime[bi] > LavaWade.RefillTicks);
			bool hot = !fireSafe && (TouchesHot(p) || p.HasBuff(BuffID.Burning));
			if (!lava && !hot && !nearLava) return;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.type != ItemID.ObsidianSkinPotion) continue;
				DiagLog.Write(lava ? $"{Log} 碰着岩浆,{LavaWade.Describe()},续一瓶黑曜石皮"
					: hot ? $"{Log} 碰着烫的方块(狱炎石/狱炎石砖)在烧,喝一瓶黑曜石皮"
					: $"{Log} 身边有岩浆,{LavaWade.Describe()},不够寻路用,先续一瓶黑曜石皮");
				Drink(p, it);
				return;
			}
		}

		// 身子四周 r 格内有岩浆
		static bool LavaNear(Player p, int r)
		{
			int l = (int)(p.position.X / 16f) - r, rt = (int)((p.position.X + p.width) / 16f) + r;
			int t = (int)(p.position.Y / 16f) - r, b = (int)((p.position.Y + p.height) / 16f) + r;
			for (int x = l; x <= rt; x++)
				for (int y = t; y <= b; y++)
				{
					if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) continue;
					var tile = Main.tile[x, y];
					if (tile.LiquidAmount > 0 && tile.LiquidType == LiquidID.Lava) return true;
				}
			return false;
		}

		// 身子(四周各多 1 像素,脚下那一行也算)碰着烫的方块
		public static bool TouchesHot(Player p)
		{
			int l = (int)((p.position.X - 1f) / 16f), r = (int)((p.position.X + p.width + 1f) / 16f);
			int t = (int)((p.position.Y - 1f) / 16f), b = (int)((p.position.Y + p.height + 1f) / 16f);
			for (int x = l; x <= r; x++)
				for (int y = t; y <= b; y++)
				{
					if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) continue;
					var tile = Main.tile[x, y];
					if (tile.HasTile && TileID.Sets.TouchDamageHot[tile.TileType]) return true;
				}
			return false;
		}

		static bool IsBuff(Item it) =>
			it != null && !it.IsAir && it.stack > 0 && it.consumable && it.buffType > 0
			&& it.healLife <= 0 && it.healMana <= 0 && it.damage <= 0
			&& !Never.Contains(it.type) && ItemID.Sets.SortingPriorityBossSpawns[it.type] < 0;

		// 【别人在续的 buff 不喝】(11-13 联机装了「更好的体验」):队友共享的无尽增益在身上一直是 30 帧(0.5 秒)左右、每帧被续,
		// 按 LowTicks 当"没有"的话手里有同种药(不到 30 瓶)就白喝。只剩 LowTicks 以内的,先记下这次扫描的剩余帧数,
		// 下一次扫描(ScanEvery 帧后)还在、且没往下走 → 有人在续,不喝;往下走了 → 真快没了,喝。
		// 光芒/鱼鳃那种每帧只续 2 帧的(≤ MaintainedMinTicks)不算,照喝真药
		const int MaintainedMinTicks = 10;
		static readonly Dictionary<int, (uint tick, int time, bool skip)> _lowSeen = new();

		static bool Maintained(int buffType, int time)
		{
			if (time <= MaintainedMinTicks) return false;
			uint now = Main.GameUpdateCount;
			bool had = _lowSeen.TryGetValue(buffType, out var prev);
			if (had && prev.tick == now) return prev.skip;   // 同一次扫描里第二堆同种药:用这次的结论
			bool recent = had && now - prev.tick <= ScanEvery * 2;
			// 上次也只剩一点、这次没往下走 → 有人在续;第一次看到 → 先不喝,等下一次扫描分清(最多晚半秒,LowTicks=1 秒还来得及)
			bool skip = !recent || time >= prev.time - 2;
			_lowSeen[buffType] = (now, time, skip);
			return skip;
		}

		static bool Wanted(Player p, Item it)
		{
			if (p.CountBuffs() >= Player.MaxBuffs || !CombinedHooks.CanUseItem(p, it)) return false;
			int want = it.buffType;
			for (int j = 0; j < Player.MaxBuffs; j++)
			{
				int have = p.buffType[j];
				if (have <= 0) continue;
				if (p.buffTime[j] <= LowTicks)
				{
					bool same = have == want || WellFed.Contains(have) && WellFed.Contains(want) || Main.meleeBuff[have] && Main.meleeBuff[want];
					if (same && Maintained(have, p.buffTime[j])) return false;
					continue;
				}
				// 同一种,或者同一家互相顶掉的(吃饱三档、武器灌注瓶)
				if (have == want || WellFed.Contains(have) && WellFed.Contains(want) || Main.meleeBuff[have] && Main.meleeBuff[want]) return false;
			}
			return true;
		}

		// 照原版 Player.QuickBuff 的一个物品那段:不走举手动画,当场加 buff、扣一个
		internal static void Drink(Player p, Item it)
		{
			string name = it.Name;
			ItemLoader.UseItem(it, p);
			Terraria.Audio.SoundEngine.PlaySound(it.UseSound, p.position);
			p.AddBuff(it.buffType, it.buffTime == 0 ? 3600 : it.buffTime);
			if (ItemLoader.ConsumeItem(it, p))
			{
				it.stack--;
				if (it.stack <= 0) it.TurnToAir();
			}
			_used[name] = _used.GetValueOrDefault(name) + 1;
			DiagLog.Write($"{Log} 用了 {name},还剩 {it.stack}");
		}

		// steal:手被寻路/挖矿这类能重来的活占着就只抢 Use(点名排队的水晶、/use_item);战斗、正举着东西的不抢
		static void BeginUse(Player p, int from, bool steal = false, bool manual = false)
		{
			if (!AxisLock.Take(Owner, Ax.Use, () => Busy || _req is { Done: false }))
			{
				string h = AxisLock.Held(Ax.Use);
				if (!steal || h is "combat" or BossFire.Owner || HandFlagHolder().Length > 0 || p.itemAnimation > 0) return;
				AxisLock.Steal(Owner, Ax.Use, () => Busy || _req is { Done: false });
				DiagLog.Write($"{Log} 点名要吃,抢过 Use(原持有 {h})");
			}
			_slot = PlaceAction.HomeSlot(from);
			_type = p.inventory[_slot].type;
			_before = Count(p, _type);
			_ticks = 0;
			_swung = false;
			_manual = manual;
			if (manual && _req != null)
			{
				_req.Started = true; _req.Hot = _slot;
				// 11-25 克 7:agent 亲自点名用魔镜/回忆药水(泡在岩浆里逃命),MirrorGuard 别拦
				if (MirrorGuard.IsRecallItem(_type)) { MirrorGuard.AgentAllowType = _type; MirrorGuard.AgentAllowUntil = Main.GameUpdateCount + UseTicks + 30; }
			}
			DiagLog.Write($"{Log} 举起 {p.inventory[_slot].Name}{(manual ? "(/use_item 点名)" : "")}(热键 {_slot},从 {from} 号)");
		}

		static void TickUse(Player p)
		{
			// 怪来了战斗把手抢走、或者全停清了锁:这次不算,闲下来再用(/use_item 点名的:还没到点就接着等手)
			if (!AxisLock.Has(Owner, Ax.Use) || p.dead) { EndUse(p, false); return; }
			// 12-02:吃掉最后一颗时那格当场变空,HeldItem 不是它了 _swung 记不上;数量少了、挥完了也算完,不用干等满 2 秒
			if (++_ticks > UseTicks || (_swung || Count(p, _type) < _before) && p.itemAnimation == 0) { EndUse(p, true); return; }
			p.selectedItem = _slot;
			if (p.itemAnimation > 0) { _swung |= p.HeldItem?.type == _type; return; }
			// 不连发的物品要先松开再按,原版才认是新的一次
			p.controlUseItem = _ticks % 2 == 1;
		}

		static void EndUse(Player p, bool judge)
		{
			int now = Count(p, _type);
			string name = Lang.GetItemNameValue(_type);
			bool manual = _manual;
			_manual = false;
			// 12-02 鱼4/K12:/use_item 点名的这一次。挥起来了/少了 = 用出去了;手被抢走了且没到点 = 回去接着等手;按了 2 秒没挥起来 = 交给 HTTP 说原因
			if (manual && _req is { Done: false } r)
			{
				r.Swung |= _swung;
				r.Consumed |= now < _before;
				p.controlUseItem = false;
				_slot = -1;
				AxisLock.Release(Owner);
				if (r.Swung || r.Consumed)
				{
					if (r.Consumed && (Count(p, _type) == 0 || Maxed(p, _type))) _asked.Remove(_type);
					FinishReq(r.Consumed ? $"用了 {name} x{_before - now}" : $"挥出去了 {name}");
				}
				else if (!judge && Main.GameUpdateCount <= r.Until && !p.dead) { r.Started = false; r.Holder = $"举到一半手被抢走(Use={AxisLock.Held(Ax.Use)})"; }
				else FinishReq(judge ? $"按了 {UseTicks / 60} 秒没挥起来" : $"举到一半手被抢走(Use={AxisLock.Held(Ax.Use)})");
				return;
			}
			if (now < _before)
			{
				_used[name] = _used.GetValueOrDefault(name) + (_before - now);
				_autoAte[_type] = (Main.GameUpdateCount, _before - now + (_autoAte.TryGetValue(_type, out var ae) && Main.GameUpdateCount - ae.tick < 600 ? ae.count : 0));
				DiagLog.Write($"{Log} 用了 {name} x{_before - now}");
				if (Count(p, _type) == 0 || Maxed(p, _type)) _asked.Remove(_type);
			}
			// 11-24 克文第 4 条:生命水晶被列进 given_up,包里放着 1~2 颗好几分钟都不吃。以前"举了 2 秒数量没少"就放弃,
			// 哪怕根本没挥起来(手被战斗/AgentHold 换走、在赶路……)。
			// 现在:吃满没吃满看原版计数(Maxed);没挥起来的这次不算,等 RetryTicks 再试;
			// 只有"挥了也没扣"、又不是有上限的那几样,才这一局不再用
			else if (judge && _swung && !HasCap(_type))
			{
				_useless.Add(_type);
				DiagLog.Write($"{Log} {name} 举了没少(多半吃满了),这一局不再用");
			}
			else if (judge)
			{
				_retryAt[_type] = Main.GameUpdateCount + RetryTicks;
				// 点名排队的举了没吃上:不再每格挥镐前都试(会把挖矿拖慢),回到普通的 10 秒重试
				_asked.Remove(_type);
				DiagLog.Write($"{Log} {name} 这次{(_swung ? "挥了没扣" : "没挥起来(手被占了)")},{RetryTicks / 60} 秒后再试");
			}
			p.controlUseItem = false;
			_slot = -1;
			AxisLock.Release(Owner);
		}

		const int RetryTicks = 10 * 60;
		static readonly Dictionary<int, uint> _retryAt = new();

		static bool HasCap(int type) => type is ItemID.LifeCrystal or ItemID.ManaCrystal or ItemID.LifeFruit;

		// 原版上限(tML 1.4.4.9 Player.cs:45537~45574 吃生命水晶那几段):生命水晶 15 颗、魔力水晶 9 颗、吃满 15 颗水晶后生命果 20 个
		public static bool Maxed(Player p, int type) => type switch
		{
			ItemID.LifeCrystal => p.ConsumedLifeCrystals >= Player.LifeCrystalMax,
			ItemID.ManaCrystal => p.ConsumedManaCrystals >= Player.ManaCrystalMax,
			ItemID.LifeFruit => p.ConsumedLifeCrystals < Player.LifeCrystalMax || p.ConsumedLifeFruit >= Player.LifeFruitMax,
			_ => false,
		};

		static int Count(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) n += p.inventory[i].stack;
			return n;
		}

		public static string StatusJson()
		{
			static string Names(IEnumerable<int> types) => string.Join(",", types.Select(t => "\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(t)) + "\""));
			return new StringBuilder("{\"ok\":true,\"on\":").Append(Enabled ? "true" : "false")
				.Append(",\"drink_buffs\":").Append(DrinkBuffs ? "true" : "false")
				.Append(",\"drink_buffs_mode\":\"").Append(DrinkBuffsSetting is bool db ? (db ? "on" : "off") : "auto").Append('"')
				.Append(",\"used\":{").Append(string.Join(",", _used.Select(kv => "\"" + HttpServerSystem.JsonEscPublic(kv.Key) + "\":" + kv.Value))).Append('}')
				.Append(",\"never\":[").Append(Names(Never)).Append(']')
				.Append(",\"given_up\":[").Append(Names(_useless)).Append(']')
				.Append(",\"queued\":[").Append(Names(_asked.Where(kv => Main.GameUpdateCount < kv.Value).Select(kv => kv.Key))).Append(']')
				.Append(",\"use_item_waiting\":").Append(_req is { Done: false } rq ? "{\"item\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(rq.Type)) + "\",\"holder\":\"" + HttpServerSystem.JsonEscPublic(rq.Holder) + "\"}" : "null")
				.Append(",\"hunger\":").Append(Hunger.StatusJson(Main.LocalPlayer))
				.Append(",\"dark\":").Append(DarkGuard.StatusJson())
				.Append(",\"gills_removed\":").Append(GillsGuard.Removed).Append('}').ToString();
		}
	}
}
