using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace AiTerra
{
	// 【召宝箱怪一条龙】(11-19 联机第五天 克 bug 2 + 鱼 bug 9)。
	// 现场:想把夜光钥匙单独放进空箱子召宝箱怪,只有 /container_put —— 它直接改 Main.chest[idx].item(客户端内存),不开箱、不发同步包,
	// 服务器不知道,关箱检查也不会触发,钥匙还会凭空没了;鱼那边把光明钥匙当召唤物 /summon 了 3 次(钥匙原版根本不能举起来用),
	// 报的是"白天/地形不对"这种误导原因。两只宝箱怪最后都是靠手动开的。
	//
	// 原版做法(IL 核对,tModLoader.dll):
	//   - NPC.BigMimicSummonCheck(x, y, player) 只在【非联机客户端】跑(单人 = 本机,联机 = 服务器),入口只有一个:Player.Update 里
	//     "chest == -1 && lastChest >= 0 && Main.chest[lastChest] != null" —— 也就是这个人刚把箱子关上的那一帧。
	//   - 要求:困难模式;箱子是 TileID.Sets.BasicChest 且不是 21 号的样式 5/6(木桶/垃圾桶);40 格里除了钥匙没有别的东西,
	//     夜光钥匙(3091)+光明钥匙(3092)合计正好 1 个(一叠 2 把也不行)。夜光 → 腐化/猩红宝箱怪(473/474,看世界是不是猩红),光明 → 神圣宝箱怪(475)。
	//     满足就清空箱子、DestroyChest + 清掉 2x2 方块、发 34 号包(拆箱)、在箱子位置 NewNPC + 发 23 号包。箱子本身没了,不掉落。
	//   - 联机同步:
	//     · 开箱:客户端发 RequestChestOpen(31),服务器 UsingChest 没人用才回 40 个 SyncChestItem(32)+ SyncPlayerChest(33),
	//       并把服务器上 Main.player[who].chest 设成这个箱子(MessageBuffer.GetData 31)。
	//     · 往箱子格里放东西:原版 ItemSlot.LeftClick 在 context 3(箱子格)、联机时发 SendData(32, -1, -1, null, player.chest, slot)。
	//       背包那边不用另发:Main.TrySyncingMyPlayer 每帧比对背包(含鼠标格 58)、虚空袋,变了就发 SyncEquipment(5)。
	//     · 关箱:客户端 chest 设 -1,TrySyncingMyPlayer 发现 chest 从 >=0 变成 -1 就发 33(number=-1),服务器 GetData 33 把
	//       Main.player[who].chest 设 -1 → 服务器下一帧 Player.Update 走上面那个入口 → BigMimicSummonCheck。TCP 有序,32 一定先于 33 到。
	//     · 放箱子:原版放置走 Chest.AfterPlacement_Hook,联机客户端发 34 号包,服务器建 Chest 再广播 34 回来,客户端 FindChest 才找得到。
	// 所以这里全走原版通路:PlaceAnywhere 挥手放箱子 → TreasureGrab.OpenAt(联机 RequestChestOpen)→ 钥匙拿到鼠标再放进第一格并发 32
	// → 停 HoldTicks 帧 → TreasureGrab.CloseChest(chest=-1 + 33)→ 等宝箱怪出来,按 NPC 出没出来判成败。单人也是同一套(关箱后本机 Player.Update 自己检查)。
	//
	// 用法:/mimic_summon {"key":"夜光钥匙"|"光明钥匙"|id, "chest":"金箱"|id(可选,背包里拿哪种箱子), "x","y"(可选,用已经放好的空箱子)}
	public static class MimicSummon
	{
		enum Ph { Idle, Place, WaitChest, Walk, Open, Hold, Wait, Done }
		static Ph _ph = Ph.Idle;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static string Note = "";
		public static bool IsRunning => _ph is Ph.Place or Ph.WaitChest or Ph.Walk or Ph.Open or Ph.Hold or Ph.Wait;

		static int _keyType, _chestItem, _chestTile = -1;
		static int _px, _py;            // 放置时的目标格(箱子的原点格,PlaceAnywhere 用)
		static int _ax = -1, _ay = -1;  // 箱子左上角
		static int _idx = -1;           // Main.chest 下标(开着时)
		static int _ticks, _total, _spots;
		static bool _reuse, _keyIn, _navStarted;
		static readonly HashSet<(int, int)> _triedSpots = new();
		static readonly HashSet<int> _mimicsBefore = new();
		static int _mimicWho = -1, _mimicType;
		static string _mimicName = "";

		const int SearchCols = 12, SearchRows = 6, MaxSpots = 3;
		const int ChestSyncTicks = 120;     // 联机放完箱子等服务器回 34 号包
		const int OpenWaitTicks = 150;      // 联机开箱等服务器回包
		const int HoldTicks = 20;           // 钥匙放进去后箱子再开一会儿(像人一样,也让 32 号包先走)
		const int WaitTicks = 60 * 4;       // 关箱后等宝箱怪出来
		const int MaxTicks = 60 * 90;       // 整趟上限(走路放箱子最费时)

		static readonly int[] MimicTypes = { NPCID.BigMimicCorruption, NPCID.BigMimicCrimson, NPCID.BigMimicHallow };

		// ---------------- 给别的接口用:钥匙/不能用的物品 ----------------

		public static bool IsMimicKey(int type) => type == ItemID.NightKey || type == ItemID.LightKey;

		// 【拿来"用"的东西其实不能用】(11-19 鱼 bug 9:光明钥匙 /summon 两次 + 一次,报"一直没举起来(白天、地形不对?)",
		// 原版钥匙 useStyle=0,根本举不起来;真正的用法是放进空箱子)。/summon、/item_use 先过这道,直接说清楚,别去按 2 秒再报误导原因
		public static bool NotUsable(int type, out string why)
		{
			why = "";
			if (type <= 0) return false;
			if (IsMimicKey(type)) return NotUsable(null, type, out why);
			var probe = new Item();
			probe.SetDefaults(type);
			return NotUsable(probe, type, out why);
		}

		// 手上已经有这件物品实例时用这个(HTTP 线程上别 new Item().SetDefaults,会跑模组钩子)
		public static bool NotUsable(Item it, out string why)
		{
			why = "";
			return it != null && !it.IsAir && NotUsable(it, it.type, out why);
		}

		static bool NotUsable(Item probe, int type, out string why)
		{
			why = "";
			if (IsMimicKey(type))
			{
				why = $"mimic_key_not_usable: {Lang.GetItemNameValue(type)}不是举起来用的。原版召宝箱怪是把一把钥匙单独放进一个空箱子再关上(要困难模式)。"
					+ $"用 /mimic_summon {{\"key\":{type}}}(自己放箱子、开箱、放钥匙、关箱、等宝箱怪)";
				return true;
			}
			if (probe == null) return false;
			if (probe.useStyle == 0 && probe.createTile < 0 && probe.createWall < 0)
			{
				// 几样"召唤物"其实是放/扔/对着东西用的,顺手指路
				string how = type switch
				{
					ItemID.GuideVoodooDoll => ";向导巫毒娃娃要扔进地狱岩浆:/wof_summon",
					ItemID.LihzahrdPowerCell => ";神庙电池要对着丛林蜥蜴祭坛右键:/tile_use {x,y}",
					ItemID.TruffleWorm => ";松露虫是钓猪鲨的鱼饵,在海里钓",
					ItemID.DD2ElderCrystal => ";埃特尼亚水晶要放在水晶座上:/dd2_start",
					_ => "",
				};
				why = $"item_not_usable: {probe.Name} 不能举起来用(原版 useStyle=0,按使用键没有任何反应){how}";
				return true;
			}
			return false;
		}

		// /control use_item 时手上的东西用不了:回包里提醒一句(不拦,原样按键)
		public static string UseWarning(Player p, int selectedSlot)
		{
			if (p == null) return null;
			int s = selectedSlot >= 0 && selectedSlot < 10 ? selectedSlot : p.selectedItem;
			var it = s >= 0 && s < p.inventory.Length ? p.inventory[s] : null;
			if (it == null || it.IsAir) return "手上是空的,按 use_item 不会有任何效果";
			return NotUsable(it, out string why) ? why : null;
		}

		// ---------------- 开工 ----------------

		public static bool Start(string keySpec, string chestSpec, int? x, int? y, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy: 上一次 /mimic_summon 还在跑,先 /mimic_summon_stop"; return false; }
			if (!Main.hardMode) { why = "not_hardmode: 宝箱怪要困难模式(原版 BigMimicSummonCheck 第一条就看 Main.hardMode),打完肉山再来"; return false; }
			PlaceAction.StashMouseItem();

			_reuse = x.HasValue && y.HasValue;
			// 用现成箱子时钥匙可能已经在箱子里(上次没成),身上没钥匙也让开箱看一眼;开了还是没有再报 no_key
			_keyType = ResolveKey(p, keySpec, out why);
			if (_keyType <= 0 && !(_reuse && why.StartsWith("no_key"))) return false;
			if (_keyType > 0 && !_reuse && KeyCount(p, _keyType, out _) <= 0)
			{
				why = $"no_key: 背包里没有{Lang.GetItemNameValue(_keyType)}" + KeyHint(p, _keyType);
				return false;
			}
			why = "";
			_chestItem = 0; _chestTile = -1;
			if (_reuse)
			{
				if (!UseExisting(p, x.Value, y.Value, out why)) return false;
			}
			else
			{
				_chestItem = PickChestItem(p, chestSpec, out why);
				if (_chestItem <= 0) return false;
				var probe = new Item(); probe.SetDefaults(_chestItem);
				_chestTile = probe.createTile;
			}

			_mimicsBefore.Clear();
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i] is { active: true } n && MimicTypes.Contains(n.type)) _mimicsBefore.Add(i);
			_mimicWho = -1; _mimicType = 0; _mimicName = "";
			_triedSpots.Clear();
			_spots = 0; _ticks = 0; _total = 0; _idx = -1; _keyIn = false; _navStarted = false;
			Outcome = "running"; Reason = ""; Note = "";
			// 别的寻路在跑会和放箱子抢方向键
			if (RecedingNav.ActiveSelf) RecedingNav.Stop();

			if (_reuse)
			{
				DiagLog.Write($"[mimic] 开始:用现成箱子({_ax},{_ay}) 钥匙={Lang.GetItemNameValue(_keyType)}");
				BeginWalk(p);
				return true;
			}
			if (!NextSpot(p, out why)) { Outcome = "failed"; Reason = why; _ph = Ph.Done; return false; }
			DiagLog.Write($"[mimic] 开始:放 {Lang.GetItemNameValue(_chestItem)} 在 ({_px},{_py}),钥匙={Lang.GetItemNameValue(_keyType)}");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Place) PlaceAnywhere.Stop();
			if (_ph == Ph.Walk && _navStarted && RecedingNav.ActiveSelf) RecedingNav.Stop();
			// 钥匙已经放进去、箱子还开着:先把钥匙拿回来再关,不然这一关就把宝箱怪召出来了
			var p = Main.LocalPlayer;
			if (p != null && _idx >= 0 && p.chest == _idx)
			{
				// 拿不回来(背包满)就别关:关上就召出来了。箱子开着留给 agent 自己处理
				if (_keyIn && _ph == Ph.Hold && !Retract(p))
				{ Finish("stopped", why + ";背包满了钥匙拿不回来,箱子没关(关上就会召出宝箱怪)"); return; }
				TreasureGrab.CloseChest();
			}
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			DiagLog.Write($"[mimic] 结束 {outcome} {reason}");
			EventBus.Emit("task_done", "{\"task\":\"mimic_summon\",\"outcome\":\"" + outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason)
				+ "\",\"chest\":[" + _ax + "," + _ay + "]" + (_mimicWho >= 0 ? ",\"mimic\":{\"who\":" + _mimicWho + ",\"type\":" + _mimicType + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(_mimicName) + "\"}" : "") + "}");
			if (outcome == "done" && _mimicName.Length > 0) ActionTags.Lines("mimic", "召唤了 " + _mimicName);
		}

		// ---------------- 钥匙 ----------------

		static int ResolveKey(Player p, string spec, out string why)
		{
			why = "";
			spec = (spec ?? "").Trim();
			int night = KeyCount(p, ItemID.NightKey, out _), light = KeyCount(p, ItemID.LightKey, out _);
			if (spec.Length == 0)
			{
				if (night > 0 && light > 0) { why = "which_key: 夜光钥匙和光明钥匙都有,写 key(夜光→腐化/猩红宝箱怪,光明→神圣宝箱怪)"; return 0; }
				if (night > 0) return ItemID.NightKey;
				if (light > 0) return ItemID.LightKey;
				why = "no_key: 背包里没有夜光钥匙也没有光明钥匙" + KeyHint(p, ItemID.NightKey);
				return 0;
			}
			string low = spec.ToLowerInvariant();
			int t = HttpServerSystem.ResolveItemNamePublic(spec);
			if (!IsMimicKey(t))
			{
				// 口语:夜/暗/腐化/猩红 = 夜光钥匙;光明/神圣 = 光明钥匙
				if (low.Contains("night") || spec.Contains("夜") || spec.Contains("暗") || spec.Contains("腐化") || spec.Contains("猩红") || low.Contains("corrupt") || low.Contains("crimson")) t = ItemID.NightKey;
				else if (low.Contains("light") || spec.Contains("光明") || spec.Contains("神圣") || low.Contains("hallow")) t = ItemID.LightKey;
			}
			if (!IsMimicKey(t)) { why = $"bad_key: key 只能是夜光钥匙(3091)或光明钥匙(3092),收到 \"{spec}\""; return 0; }
			return t;
		}

		// 背包 0~57(不含鼠标格)+ 虚空袋(原版 useVoidBag 时算身上的)里有几把
		static int KeyCount(Player p, int type, out bool inVoid)
		{
			inVoid = false;
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] is { } it && !it.IsAir && it.type == type) n += it.stack;
			if (n == 0 && p.useVoidBag() && p.bank4?.item != null)
				foreach (var it in p.bank4.item) if (it != null && !it.IsAir && it.type == type) { n += it.stack; inVoid = true; }
			return n;
		}

		static string KeyHint(Player p, int type)
		{
			bool inPet = false;
			foreach (var bank in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
				if (bank?.item != null && bank.item.Any(it => it != null && !it.IsAir && it.type == type)) inPet = true;
			if (inPet) return $";存钱罐/保险箱/虚空袋里有,先 /pet_bank {{\"op\":\"withdraw\",\"item\":{type},\"count\":1}} 取出来";
			return type == ItemID.NightKey ? ";夜光钥匙 = 15 个暗影之魂在工作台合成(地下腐化/猩红洞穴层刷)" : ";光明钥匙 = 15 个光明之魂在工作台合成(地下神圣洞穴层刷)";
		}

		// 拿一把出来(原版右键拿起一个到鼠标),返回拿到的物品;slotSync = 背包格号或虚空袋同步号
		static Item TakeOneKey(Player p, out int syncSlot)
		{
			syncSlot = -1;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.type != _keyType) continue;
				var one = it.Clone(); one.stack = 1; one.favorited = false; one.newAndShiny = false;
				if (--it.stack <= 0) it.TurnToAir();
				syncSlot = i;
				return one;
			}
			if (p.useVoidBag() && p.bank4?.item != null)
				for (int i = 0; i < p.bank4.item.Length; i++)
				{
					var it = p.bank4.item[i];
					if (it == null || it.IsAir || it.type != _keyType) continue;
					var one = it.Clone(); one.stack = 1; one.favorited = false; one.newAndShiny = false;
					if (--it.stack <= 0) it.TurnToAir();
					syncSlot = PlayerItemSlotID.Bank4_0 + i;
					return one;
				}
			return null;
		}

		// ---------------- 箱子 ----------------

		// 原版 Chest.IsLocked 里锁着的样式(IL 核对):21 号 frameX 72~106/144~178/828~1006/1296~1330/1368~1402/1440~1474,
		// 换成样式是 2、4、23~27、36、38、40;467 号是样式 13。锁着的放下去要钥匙才开得了,不用
		static bool LockedStyle(int tile, int style) =>
			tile == TileID.Containers ? style is 2 or 4 or (>= 23 and <= 27) or 36 or 38 or 40
			: tile == TileID.Containers2 && style == 13;

		// 能拿来召宝箱怪的箱子物品:放出来是普通箱子(BasicChest),不是木桶/垃圾桶(21 号样式 5/6,原版检查跳过它们),不是锁着的
		static bool GoodChestItem(Item it, out string why)
		{
			why = "";
			if (it == null || it.IsAir || it.createTile < 0 || it.createTile >= TileID.Sets.BasicChest.Length || !TileID.Sets.BasicChest[it.createTile])
			{ why = "不是普通箱子(宝箱怪只认普通箱子,陷阱箱/梳妆台/保险箱都不行)"; return false; }
			if (it.createTile == TileID.Containers && it.placeStyle is 5 or 6) { why = "木桶/垃圾桶原版不算(BigMimicSummonCheck 跳过 21 号样式 5、6)"; return false; }
			if (LockedStyle(it.createTile, it.placeStyle)) { why = "锁着的箱子放下去打不开"; return false; }
			return true;
		}

		static int PickChestItem(Player p, string spec, out string why)
		{
			why = "";
			spec = (spec ?? "").Trim();
			if (spec.Length > 0)
			{
				int want = HttpServerSystem.ResolveItemNamePublic(spec);
				if (want <= 0) { why = $"unknown_chest: 认不出箱子 \"{spec}\""; return 0; }
				var probe = new Item(); probe.SetDefaults(want);
				if (!GoodChestItem(probe, out string bad)) { why = $"bad_chest: {probe.Name} {bad}"; return 0; }
				if (PlaceAction.FindSlotById(want) < 0) { why = $"no_chest_item: 背包里没有{probe.Name};/chest_take 从附近挖一个空箱子,或者换 chest 不写(自动挑背包里最便宜的普通箱子)"; return 0; }
				return want;
			}
			// 不指定:背包里最便宜的普通箱子(召出宝箱怪时箱子会被原版直接拆掉,不掉落)
			Item best = null;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.favorited || !GoodChestItem(it, out _)) continue;
				if (best == null || it.value < best.value) best = it;
			}
			if (best == null)
			{
				why = "no_chest_item: 背包里没有能用的普通箱子(放下去会被宝箱怪拆掉)。/chest_take 从附近挖一个空箱子(或者 8 木材 + 2 铁/铅锭在工作台做一个木箱),再发 /mimic_summon";
				return 0;
			}
			return best.type;
		}

		// 用已经放好的箱子:要是普通箱子、没锁、里面是空的(或者只有一把宝箱怪钥匙,上次没成的那种,再开关一次)
		static bool UseExisting(Player p, int x, int y, out string why)
		{
			why = "";
			if (!WorldGen.InWorld(x, y, 1)) { why = "out_of_world"; return false; }
			var a = TileObjectData.TopLeft(x, y);
			_ax = a.X >= 0 ? a.X : x; _ay = a.Y >= 0 ? a.Y : y;
			var t = Main.tile[_ax, _ay];
			if (!t.HasTile || t.TileType >= TileID.Sets.BasicChest.Length || !TileID.Sets.BasicChest[t.TileType]) { why = $"no_chest: ({x},{y}) 不是普通箱子"; return false; }
			if (t.TileType == TileID.Containers && t.TileFrameX / 36 is 5 or 6) { why = "bad_chest: 木桶/垃圾桶原版不算"; return false; }
			if (Chest.IsLocked(_ax, _ay)) { why = "locked: 箱子锁着"; return false; }
			if (HttpServerSystem.IsFakeChestPublic(_ax, _ay)) { why = "trapped_chest"; return false; }
			_chestTile = t.TileType;
			// 单人/开过的箱子客户端看得到内容,先挡一下;联机没开过的箱子客户端里是空的,开了再查
			int ci = Chest.FindChest(_ax, _ay);
			if (ci >= 0 && Main.chest[ci]?.item != null && !ContentOk(Main.chest[ci], out string what)) { why = "chest_not_empty: " + what; return false; }
			return true;
		}

		// 箱子里能不能召:空的,或者正好一把宝箱怪钥匙(上次没成)
		static bool ContentOk(Chest ch, out string what)
		{
			what = "";
			var stuff = ch.item.Take(40).Where(it => it != null && !it.IsAir && it.stack > 0).ToList();
			if (stuff.Count == 0) return true;
			if (stuff.Count == 1 && IsMimicKey(stuff[0].type) && stuff[0].stack == 1) return true;
			what = "箱子里有 " + string.Join("、", stuff.Take(6).Select(it => it.Name + "x" + it.stack))
				+ ";原版要求箱子里只有一把钥匙,别的什么都不能有。换个空箱子,或先把东西取走";
			return false;
		}

		// ---------------- 放箱子 ----------------

		static bool NextSpot(Player p, out string why)
		{
			why = "";
			string last = "";
			while (true)
			{
				if (++_spots > MaxSpots) { why = $"换了 {MaxSpots} 个位置都没放成" + (last.Length > 0 ? ",最后一个:" + last : ""); return false; }
				if (!FindSpot(p, out _px, out _py)) { why = $"no_spot: 身边 {SearchCols} 格内没有放得下箱子的平地(要 2 格宽的实心地面、上面 2x2 空着、不在水里)" + (last.Length > 0 ? ";上一个:" + last : ""); return false; }
				_triedSpots.Add((_px, _py));
				if (PlaceAnywhere.Start(_chestItem.ToString(), _px, _py, out why)) break;
				DiagLog.Write($"[mimic] ({_px},{_py}) 开不了工:{why},换个位置");
				last = why;
			}
			_ph = Ph.Place; _ticks = 0;
			return true;
		}

		static bool FindSpot(Player p, out int bx, out int by)
		{
			bx = by = 0;
			var data = TileObjectData.GetTileData(_chestTile, PlaceStyleOf(_chestItem));
			int ox = data?.Origin.X ?? 0, oy = data?.Origin.Y ?? 1, w = data?.Width ?? 2, h = data?.Height ?? 2;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			(int x, int y)? best = null;
			int bestD = int.MaxValue;
			for (int dx = -SearchCols; dx <= SearchCols; dx++)
				for (int dy = -SearchRows; dy <= SearchRows; dy++)
				{
					int x = cx + dx, y = cy + dy;
					if (!Predicates.InBounds(x, y) || _triedSpots.Contains((x, y))) continue;
					if (!PlaceSpot.Check(_chestItem, x, y, PlaceSpot.Fill.Block, out _)) continue;
					bool bad = false;
					for (int i = 0; i < w && !bad; i++)
						for (int j = 0; j < h && !bad; j++)
						{
							int fx = x - ox + i, fy = y - oy + j;
							// 压着人放不了(原版矩形相交);水里/岩浆里不放(宝箱怪出来就在水里,人也得下水)
							if (Predicates.BodyOverlaps(p, fx, fy) || Main.tile[fx, fy].LiquidAmount > 0) bad = true;
						}
					if (bad) continue;
					// 够得着的不用走,优先;其余按远近,上下差算两倍
					int d = System.Math.Abs(dx) + 2 * System.Math.Abs(dy) - (Reach.CanPlace(p, x, y) ? 1000 : 0);
					if (d < bestD) { bestD = d; best = (x, y); }
				}
			if (best == null) return false;
			(bx, by) = best.Value;
			return true;
		}

		static int PlaceStyleOf(int itemType) { var it = new Item(); it.SetDefaults(itemType); return it.placeStyle; }

		// ---------------- 帧循环 ----------------

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead(人死了;钥匙要是已经放进箱子,还在箱子里)"); return; }
			_ticks++;
			if (++_total > MaxTicks && _ph is Ph.Place or Ph.WaitChest or Ph.Walk)
			{
				if (_ph == Ph.Place) PlaceAnywhere.Stop();
				if (_navStarted && RecedingNav.ActiveSelf) RecedingNav.Stop();
				Finish("failed", $"timeout: {MaxTicks / 60} 秒还没走到/放好箱子(停在 {_ph})");
				return;
			}
			switch (_ph)
			{
				case Ph.Place: TickPlace(p); return;
				case Ph.WaitChest: TickWaitChest(p); return;
				case Ph.Walk: TickWalk(p); return;
				case Ph.Open: TickOpen(p); return;
				case Ph.Hold: TickHold(p); return;
				case Ph.Wait: TickWait(p); return;
			}
		}

		static void TickPlace(Player p)
		{
			if (PlaceAnywhere.IsRunning) return;
			var t = Main.tile[_px, _py];
			if (t.HasTile && t.TileType == _chestTile)
			{
				var a = TileObjectData.TopLeft(_px, _py);
				_ax = a.X >= 0 ? a.X : _px; _ay = a.Y >= 0 ? a.Y : _py;
				DiagLog.Write($"[mimic] 箱子放好了 左上角({_ax},{_ay})");
				_ph = Ph.WaitChest; _ticks = 0;
				return;
			}
			string why = $"{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}".Trim();
			if (PlaceAnywhere.Outcome == "stopped") { Finish("stopped", "放箱子被叫停:" + why); return; }
			if (PlaceAction.FindSlotById(_chestItem) < 0) { Finish("failed", $"背包里的{Lang.GetItemNameValue(_chestItem)}没了,箱子也没放上:{why}"); return; }
			DiagLog.Write($"[mimic] ({_px},{_py}) 没放成:{why},换个位置");
			if (!NextSpot(p, out string next)) Finish("failed", "放不下箱子:" + why + ";" + next);
		}

		// 联机:客户端放下去之后要等服务器建好 Chest 回 34 号包,FindChest 才有。单人当帧就有
		static void TickWaitChest(Player p)
		{
			if (Chest.FindChest(_ax, _ay) >= 0) { BeginWalk(p); return; }
			if (!Main.tile[_ax, _ay].HasTile) { Finish("failed", $"箱子({_ax},{_ay})放下去又没了(联机服务器没认这次放置?)"); return; }
			if (_ticks > ChestSyncTicks)
			{
				// 等不到也接着开:RequestChestOpen 服务器那边找得到就会回包,找不到在开箱那一步报
				DiagLog.Write($"[mimic] 箱子({_ax},{_ay}) {ChestSyncTicks} 帧没等到服务器建箱,照样去开");
				BeginWalk(p);
			}
		}

		static void BeginWalk(Player p)
		{
			_ph = Ph.Walk; _ticks = 0; _navStarted = false;
			if (!Reach.CanInteract(p, _ax, _ay))
			{
				RecedingNav.Start(_ax, _ay, RecedingNav.Mode.Reach, -2);
				_navStarted = true;
			}
		}

		static void TickWalk(Player p)
		{
			if (_navStarted && RecedingNav.Active) return;
			if (!Reach.CanInteract(p, _ax, _ay))
			{
				Finish("failed", $"够不着箱子({_ax},{_ay}):" + (_navStarted ? "寻路 " + (RecedingNav.LastStop ?? "") + " " + RecedingNav.LastDetail : "没起寻路"));
				return;
			}
			int idx = TreasureGrab.OpenAt(_ax, _ay, out string why);
			if (idx >= 0) { Opened(p, idx); return; }
			if (why == "pending") { _ph = Ph.Open; _ticks = 0; return; }
			Finish("failed", $"箱子({_ax},{_ay})打不开:{why}");
		}

		static void TickOpen(Player p)
		{
			int want = Chest.FindChest(_ax, _ay);
			if (p.chest >= 0 && (p.chest == want || Main.chest[p.chest] is { } c && c.x == _ax && c.y == _ay)) { Opened(p, p.chest); return; }
			if (_ticks > OpenWaitTicks) Finish("failed", $"箱子({_ax},{_ay})等了 {OpenWaitTicks / 60f:0.#} 秒没打开(联机服务器没回包:队友正开着这个箱子?)");
		}

		static void Opened(Player p, int idx)
		{
			_idx = idx;
			var ch = Main.chest[idx];
			if (ch?.item == null) { TreasureGrab.CloseChest(); Finish("failed", "箱子数据是空的"); return; }
			if (!ContentOk(ch, out string what)) { TreasureGrab.CloseChest(); Finish("failed", "chest_not_empty: " + what); return; }
			var inChest = ch.item.Take(40).FirstOrDefault(it => it != null && !it.IsAir && IsMimicKey(it.type));
			if (inChest != null)
			{
				_keyIn = true;
				_keyType = inChest.type;
				Note = "箱子里本来就有一把钥匙(上次没成),这次只开关一次";
				DiagLog.Write($"[mimic] 打开箱子({_ax},{_ay}),里面已经有钥匙,直接关");
			}
			else
			{
				// 原版两下:右键从背包拿一把到鼠标,左键点箱子第一格。同一帧做完,别让别的代码(收鼠标、整理背包)插进来
				int syncSlot = -1;
				Item one = _keyType > 0 ? TakeOneKey(p, out syncSlot) : null;
				if (one == null)
				{
					TreasureGrab.CloseChest();
					Finish("failed", "no_key: 箱子里没钥匙,身上也没有" + (_keyType > 0 ? Lang.GetItemNameValue(_keyType) + KeyHint(p, _keyType) : "夜光钥匙/光明钥匙"));
					return;
				}
				Main.mouseItem = one;
				ch.item[0] = Main.mouseItem;
				Main.mouseItem = new Item();
				_keyIn = true;
				Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab);
				if (Main.netMode == NetmodeID.MultiplayerClient)
				{
					// 箱子那一格:照原版 ItemSlot.LeftClick(context 3)发 32;背包/虚空袋那一格 TrySyncingMyPlayer 也会发,这里先发一次
					NetMessage.SendData(MessageID.SyncChestItem, -1, -1, null, idx, 0);
					if (syncSlot >= 0) NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, syncSlot);
				}
				Recipe.FindRecipes();
				DiagLog.Write($"[mimic] 打开箱子({_ax},{_ay}),{Lang.GetItemNameValue(_keyType)} 放进第 1 格");
			}
			_ph = Ph.Hold; _ticks = 0;
		}

		static void TickHold(Player p)
		{
			if (p.chest != _idx)
			{
				// 被别的东西先关上了(背包自动关、走远了):钥匙已经在里面,原版关箱检查照样会跑,接着等
				Note = (Note + " 箱子被提前关上了").Trim();
				DiagLog.Write("[mimic] 箱子被提前关上(钥匙已在里面),等宝箱怪");
				BeginWait();
				return;
			}
			if (_ticks < HoldTicks) return;
			var ch = Main.chest[_idx];
			string what = "";
			if (ch?.item == null || !ContentOk(ch, out what) || !ch.item.Take(40).Any(it => it != null && !it.IsAir && IsMimicKey(it.type)))
			{
				// 关之前再看一眼:钥匙被谁拿走了/又塞了别的进来,这一关召不出来。钥匙拿回来再关(拿不回来就开着)
				if (Retract(p)) TreasureGrab.CloseChest();
				Finish("failed", "关箱前箱子里不是正好一把钥匙了(被拿走或塞进了别的):" + what);
				return;
			}
			TreasureGrab.CloseChest();
			DiagLog.Write($"[mimic] 关上箱子({_ax},{_ay}),等宝箱怪");
			BeginWait();
		}

		static void BeginWait() { _ph = Ph.Wait; _ticks = 0; _idx = -1; }

		static void TickWait(Player p)
		{
			float cxp = _ax * 16f + 16f, cyp = _ay * 16f + 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || !MimicTypes.Contains(n.type) || _mimicsBefore.Contains(i)) continue;
				if (System.Math.Abs(n.Center.X - cxp) > 16 * 16 || System.Math.Abs(n.Center.Y - cyp) > 16 * 16) continue;
				_mimicWho = i; _mimicType = n.type; _mimicName = n.FullName;
				Finish("done", $"{_mimicName} 出来了,在({(int)(n.Center.X / 16f)},{(int)(n.Center.Y / 16f)}),血 {n.life}/{n.lifeMax};自动战斗接着打" + (Note.Length > 0 ? ";" + Note : ""));
				return;
			}
			if (_ticks < WaitTicks) return;
			bool chestGone = Chest.FindChest(_ax, _ay) < 0 && !(Main.tile[_ax, _ay].HasTile && Main.tile[_ax, _ay].TileType == _chestTile);
			if (chestGone)
				Finish("failed", $"箱子({_ax},{_ay})没了但 {WaitTicks / 60} 秒没看到宝箱怪(NPC 数满了?被队友打死了?)");
			else
				Finish("failed", $"关箱后 {WaitTicks / 60} 秒没出宝箱怪,箱子({_ax},{_ay})还在,{Lang.GetItemNameValue(_keyType)}应该还在第 1 格。"
					+ "可能:不是困难模式 / 联机服务器没收到放钥匙的同步 / 箱子里还有别的东西。"
					+ $"再发 /mimic_summon {{\"x\":{_ax},\"y\":{_ay}}} 会复用这个箱子再开关一次;不召了就 /chest_take 把钥匙取回来");
		}

		// 钥匙从箱子拿回背包(叫停时用,别一关箱就把宝箱怪召出来)。箱子里不再有宝箱怪钥匙了返回 true
		static bool Retract(Player p)
		{
			if (_idx < 0 || Main.chest[_idx]?.item == null) return true;
			var ch = Main.chest[_idx];
			for (int i = 0; i < 40; i++)
			{
				var it = ch.item[i];
				if (it == null || it.IsAir || !IsMimicKey(it.type)) continue;
				int room = -1;
				for (int s = 0; s < 50; s++)
				{
					var inv = p.inventory[s];
					if (inv != null && !inv.IsAir && inv.type == it.type && inv.stack < inv.maxStack) { room = s; break; }
				}
				if (room < 0) for (int s = 49; s >= 0; s--) if (p.inventory[s] == null || p.inventory[s].IsAir) { room = s; break; }
				if (room < 0) { DiagLog.Write("[mimic] 背包满了,钥匙拿不回来,留在箱子里(箱子开着,没关)"); Recipe.FindRecipes(); return false; }
				if (p.inventory[room] == null || p.inventory[room].IsAir) p.inventory[room] = it;
				else p.inventory[room].stack += it.stack;
				ch.item[i] = new Item();
				_keyIn = false;
				if (Main.netMode == NetmodeID.MultiplayerClient)
				{
					NetMessage.SendData(MessageID.SyncChestItem, -1, -1, null, _idx, i);
					NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, room);
				}
				DiagLog.Write($"[mimic] 钥匙从箱子第 {i + 1} 格拿回背包第 {room} 格");
			}
			Recipe.FindRecipes();
			return true;
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder("{\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"phase\":\"").Append(_ph).Append('"')
				.Append(",\"key\":\"").Append(_keyType > 0 ? HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(_keyType)) : "").Append('"')
				.Append(",\"chest_item\":\"").Append(_chestItem > 0 ? HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(_chestItem)) : (_reuse ? "现成箱子" : "")).Append('"')
				.Append(",\"chest\":[").Append(_ax).Append(',').Append(_ay).Append(']')
				.Append(",\"key_in_chest\":").Append(_keyIn ? "true" : "false")
				.Append(",\"multiplayer\":").Append(Main.netMode == NetmodeID.MultiplayerClient ? "true" : "false");
			if (_mimicWho >= 0) sb.Append(",\"mimic\":{\"who\":").Append(_mimicWho).Append(",\"type\":").Append(_mimicType).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(_mimicName)).Append("\"}");
			sb.Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"');
			if (Note.Length > 0) sb.Append(",\"note\":\"").Append(HttpServerSystem.JsonEscPublic(Note)).Append('"');
			return sb.Append('}').ToString();
		}
	}

	// 帧循环挂在这里,不去动 StateSnapshotPlayer 那条长链(只编排:放箱子交给 PlaceAnywhere,它在那条链里自己跑)
	public class MimicSummonSystem : ModSystem
	{
		public override void PostUpdateEverything()
		{
			if (Main.dedServ || Main.gameMenu) return;
			MimicSummon.Tick();
		}
	}
}
