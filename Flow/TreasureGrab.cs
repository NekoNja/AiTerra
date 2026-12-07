using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace AiTerra
{
	// 拿一个宝:走过去 → 开箱 → 掏空 → 验收。整条链在 mod 里跑完,python 只发一次再轮询。
	//
	// 【为什么搬进来】。原来这一套写在 python 的 _greed_collect 里:nav_to、interact、
	// 轮询 /state 的 last_interact、loot_all、记账。跨进程轮询一个【不带坐标的全局字符串】,
	// 于是这次读到的 opened 可能是上一个箱子留下的;而"拿到了"只等于"发过 loot_all",
	// 箱子到底空没空从来没人查。日志里一串 GOT 全是水分。
	public static class TreasureGrab
	{
		enum Ph { Idle, Goto, Open, WaitOpen, Loot, Dig, Home, Done }
		// 【开完把空箱子挖了捡回来】(11-13 直播主播:"开过的箱子可以挖回家使用""记得把箱子挖了";11-14 加进需求)。
		// 掏空(或本来就空)以后用 Harvest.StartTile 挖箱子那格,掉出来的箱子它自己捡。
		// 不挖:箱子在水里、存过东西的(StashLedger,家里的储物箱)、在自己的建筑蓝图里、调用方传 keep_chest
		public static bool KeepChest;
		static string _digNote = "";
		const int DigMaxTicks = 60 * 40;
		// 4.1(11-05 直播):水下的箱子寻路停在岸上,开箱报 out_of_reach。箱子泡在水里就下水去开(寻路 ignoreWater,
		// 憋气由寻路自己照管),开完回到出发的地方再报结果
		static bool _wet;
		static (int x, int y) _home;
		static string _endOutcome = "", _endReason = "";
		static int _best, _stall;   // 离箱子最近到过多少格、多少帧没更近(打怪的帧不算)
		const int GotoStall = 60 * 45, GotoHardCap = 60 * 600;
		static Ph _ph;   // 默认 Idle

		// _tx/_ty:调用方给的格(箱子四格里任意一格);_ax/_ay:归一后的左上角锚点;_idx:Main.chest 下标
		static int _tx, _ty, _ax, _ay, _idx = -1;
		static int _frames, _lootFrames, _freeSlots, _remaining;

		// LootAll 后等几帧再验收(掏空是当帧做的,留点余量)。
		// 走路不设全程超时:宝藏常在几百格外,以前 30 秒全程超时,443 格的目标一个都没拿到;改看"有没有在变近"(GotoStall)
		const int LootWait = 30;

		public static bool IsRunning => _ph is not (Ph.Idle or Ph.Done);
		public static (int x, int y) At => (_tx, _ty);   // 这一趟开的是哪一格,调用方记账用
		public static string Outcome = "idle", Reason = "";

		// 【只取指定物品】(11-18 /chest_take):调用方先 SetFilter 再 Start;Start 把它取走清零,别的调用方(/collect_treasure 等)照旧全取
		static int _pItem, _pCount, _fItem, _fCount, _taken, _closer;
		public static void SetFilter(int item, int count) { _pItem = item; _pCount = count; }

		public static bool Start(int tx, int ty, out string why)
		{
			// 过滤条件只对这一次 Start 有效,不管成没成都取走
			(int item, int count) filter = (_pItem, _pCount);
			(_pItem, _pCount) = (0, 0);
			var p = Main.LocalPlayer;
			why = p is not { active: true } ? "no_player" : IsRunning ? "busy" : !WorldGen.InWorld(tx, ty) ? "out_of_world" : "";
			if (why.Length > 0) return false;

			(_tx, _ty) = (tx, ty);
			(_ax, _ay) = Anchor(tx, ty);
			(_fItem, _fCount) = filter;
			_idx = -1;
			_frames = _lootFrames = _taken = _closer = 0;
			_fAfter = false;
			_remaining = -1;
			_freeSlots = KeepList.Free(p);
			Outcome = "running"; Reason = "";
			DiagLog.Write($"[grab] 开始 ({tx},{ty}) 锚点({_ax},{_ay})");

			// 4.1(11-05 直播):水下的箱子寻路停在岸上、开箱报 out_of_reach。泡在水里就下水去开(寻路 ignoreWater,
			// 憋气寻路自己管),开完回出发点再报结果
			_wet = Main.tile[_ax, _ay].LiquidAmount > 0 || Harvest.InWater(_ax, _ay) || Harvest.InWater(_ax + 1, _ay);
			_home = ((int)(p.Center.X / 16f), (int)((p.position.Y + p.height - 1f) / 16f));
			// 4.1:"走了1801帧还没到" —— 箱子在几十上百格外、路上还在打怪(86 格的水下箱子一分钟大半在打骷髅)。
			// 不按总时长判,按"多久没变近":45 秒(打怪的帧不算)没更近才算走不到,总兜底 10 分钟
			_best = System.Math.Abs(_home.x - _ax) + System.Math.Abs(_home.y - _ay);
			_stall = 0;

			bool here = Reach.CanInteract(p, _ax, _ay);
			if (!here)
			{
				RecedingNav.Start(_ax, _ay, RecedingNav.Mode.Interact, ignoreWater: _wet);
				if (_wet) DiagLog.Write($"[grab] 箱子泡在水里,下水开,开完回 ({_home.x},{_home.y})");
			}
			_ph = here ? Ph.Open : Ph.Goto;
			return true;
		}

		// 箱子占 2x2,Chest.FindChest 只认左上角锚点;坐标是扫地形来的,四格哪格都可能,不归一就 no_chest
		static (int x, int y) Anchor(int tx, int ty)
		{
			var tl = TileObjectData.TopLeft(tx, ty);
			return (tl.X < 0 ? tx : tl.X, tl.Y < 0 ? ty : tl.Y);
		}

		public static void Stop()
		{
			// 【唯一的无声出口】。Fail/Done 都写日志,只有它不写 --- 于是"开箱整段消失"
			// 在日志里查不出是谁干的。带上调用栈,一次定死
			// 【无条件打】。原来带 _ph 守卫,而"已经是 Idle 了"正是要查的那种情况 ---
			// 守卫一挡,连着 STOP/心跳/看门狗三条全静默,查不出是谁先动的手
			DiagLog.Write($"[grab] STOP ({_tx},{_ty}) ph={_ph} frames={_frames} 谁叫的:\n{System.Environment.StackTrace}");
			if (Outcome == "running")
			{
				Outcome = "stopped";
				// 水下开箱最常见的叫停是氧气保护(气不够,它接手上浮)。说清楚,调用方换完气再发一次就接着去
				var sp = Main.LocalPlayer;
				Reason = sp != null && sp.wet && sp.breath < sp.breathMax
					? $"气不够(剩 {sp.breath}/{sp.breathMax}),氧气保护接手上浮了。换满气再发一次 /collect_treasure 接着去"
					: "外部叫停";
			}
			if (_ph == Ph.Goto || _ph == Ph.Home) RecedingNav.Stop();
			CloseOwnChest();
			_ph = Ph.Idle;
		}

		static void Fail(string reason)
		{
			DiagLog.Write($"[grab] FAIL ({_tx},{_ty}) {reason}");
			End("failed", reason);
		}

		static void Done(string note)
		{
			if (_ph != Ph.Dig && TryDigChest(note)) return;
			note = Tag(note);
			DiagLog.Write($"[grab] DONE ({_tx},{_ty}) {note}");
			End("done", note);
		}

		static bool TryDigChest(string note)
		{
			if (KeepChest || _wet) return false;
			if (!Main.tile[_ax, _ay].HasTile || !Main.tileContainer[Main.tile[_ax, _ay].TileType]) return false;
			if (StashLedger.Knows(_ax, _ay) || Blueprints.Protects(_ax, _ay)) { DiagLog.Write($"[grab] ({_ax},{_ay}) 是存东西的箱子/蓝图里的,不挖"); return false; }
			int ci = Chest.FindChest(_ax, _ay);
			if (ci >= 0 && Main.chest[ci] != null)
				foreach (var it in Main.chest[ci].item)
					if (it != null && !it.IsAir) return false;   // 没掏干净的不挖(原版有东西也挖不掉)
			CloseOwnChest();
			// 【挖四格里现在够得着的那格】(11-18 实测:人就在箱子旁边,挖锚点那格判够不着,Harvest 去规划站位,
			// 对着箱子这种家具规划 12 秒没结果 → "空箱子没挖掉")。箱子 2x2 挖哪一格都整个掉
			// 按镐子的距离量(手上常拿着枪,tileBoost 不一样);都够不着就挑离人最近的那格给 Harvest(下排通常更近,锚点是上排)
			int dx = _ax, dy = _ay;
			var pk = Main.LocalPlayer;
			if (pk != null)
			{
				int ps = ClearWay.PickSlot(pk);
				var pick = ps >= 0 ? pk.inventory[ps] : null;
				float pcx = pk.Center.X / 16f, pcy = pk.Center.Y / 16f, best = float.MaxValue;
				bool reach = false;
				for (int i = 0; i < 4; i++)
				{
					int cx = _ax + i % 2, cy = _ay + i / 2;
					bool r = pick != null ? Reach.CanMineWith(pk, cx, cy, pick) : Reach.CanMine(pk, cx, cy);
					float d = (cx + 0.5f - pcx) * (cx + 0.5f - pcx) + (cy + 0.5f - pcy) * (cy + 0.5f - pcy);
					if ((r && !reach) || (r == reach && d < best)) { dx = cx; dy = cy; best = d; reach |= r; }
				}
			}
			if (!Harvest.StartTile(dx, dy, out string why))
			{
				DiagLog.Write($"[grab] 挖空箱子没开始:{why}");
				return false;
			}
			_digNote = note;
			_frames = 0;
			_ph = Ph.Dig;
			DiagLog.Write($"[grab] ({_ax},{_ay}) 掏空了,挖箱子带回去");
			return true;
		}

		// 结果先记下;人在水里就先回岸上(出发的地方),到了再报。不在水里直接报
		static void End(string outcome, string reason)
		{
			CloseOwnChest();
			var p = Main.LocalPlayer;
			if (_wet && p != null && p.active && p.wet)
			{
				_endOutcome = outcome; _endReason = reason;
				Outcome = "running"; Reason = "回岸上";
				if (_ph == Ph.Goto) RecedingNav.Stop();
				RecedingNav.Start(_home.x, _home.y, RecedingNav.Mode.Stand, resumable: true, ignoreWater: true);
				_frames = 0;
				_ph = Ph.Home;
				return;
			}
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
		}

		static void CloseOwnChest()
		{
			if (_idx >= 0 && Main.LocalPlayer is { } p && p.chest == _idx) CloseChest();
		}

		// 开着的箱子会挡下一个:vanilla 关箱就是 chest=-1 + FindRecipes
		public static void CloseChest()
		{
			if (Main.LocalPlayer is not { chest: not -1 } me) return;
			me.chest = -1;
			// 联机要告诉服务器"我关了",不然别人开不了这个箱子
			if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncPlayerChest, number: -1);
			Recipe.FindRecipes();
		}

		// 【开箱只此一份】:/interact(agent 直接编排动作)也走这里。以前那边自己抄了一份归一/陷阱箱/锁/占用,
		// 两份判据迟早各改各的。成功返回 Main.chest 下标;失败 -1,原因在 why;联机发了开箱请求返回 -1 + "pending"
		public static int OpenAt(int tx, int ty, out string why)
		{
			var p = Main.LocalPlayer;
			if (p is not { active: true }) { why = "no_player"; return -1; }
			if (!WorldGen.InWorld(tx, ty)) { why = "out_of_world"; return -1; }
			var (ax, ay) = Anchor(tx, ty);
			// 陷阱箱(FakeContainers)在 Main.chest 里也有条目,直接写 Player.chest 就开了 —— 绕过右键、引线不触发,
			// 等于作弊,一律不开。按锚点判(它也看 frameX)
			why = HttpServerSystem.IsFakeChestPublic(ax, ay) ? "trapped_chest" : !Reach.CanInteract(p, ax, ay) ? "out_of_reach" : "";
			if (why.Length > 0) return -1;
			return Main.netMode == NetmodeID.MultiplayerClient ? RequestOpen(p, ax, ay, out why) : OpenLocal(p, tx, ty, ax, ay, out why);
		}

		// 联机:开锁(11-18:原版是本地 Chest.Unlock + 消息 52 让服务器也解锁并转发)后请服务器开箱,结果等回包
		static int RequestOpen(Player p, int ax, int ay, out string why)
		{
			if (Chest.IsLocked(ax, ay) && !UnlockWithKey(p, ax, ay, out why)) return -1;
			CloseChest();
			NetMessage.SendData(MessageID.RequestChestOpen, number: ax, number2: ay);
			ChestFinder.NoteOpened(ax, ay);   // 记一笔"有人开过"(/find_chests 用)
			why = "pending";
			return -1;
		}

		static int OpenLocal(Player p, int tx, int ty, int ax, int ay, out string why)
		{
			why = "";
			int idx = Chest.FindChest(ax, ay);
			Chest box = idx == -1 ? null : Main.chest[idx];
			if (box == null)
			{
				why = "no_chest";
				if (idx == -1)
				{
					var raw = Main.tile[tx, ty];
					DiagLog.Write($"[grab] ({tx},{ty}) 归一到 ({ax},{ay}) 还是没找到箱子,那格 tile={(raw.HasTile ? raw.TileType.ToString() : "空")}");
				}
				return -1;
			}
			int user = Chest.UsingChest(idx);
			if (user != -1 && user != p.whoAmI) { why = "in_use"; return -1; }
			if (Chest.IsLocked(box.x, box.y) && !UnlockWithKey(p, box.x, box.y, out why)) return -1;
			if (p.chest != idx && p.chest != -1) CloseChest();
			(p.chest, p.chestX, p.chestY) = (idx, ax, ay);
			ChestFinder.NoteOpened(ax, ay);
			Main.playerInventory = true;
			Terraria.Audio.SoundEngine.PlaySound(SoundID.MenuOpen);
			return idx;
		}

		static bool UnlockWithKey(Player player, int x, int y, out string why)
		{
			why = "locked";
			var tile = Main.tile[x, y];
			if (tile.TileType != TileID.Containers && tile.TileType != TileID.Containers2) return false;
			// 钥匙照原版 Player.TileInteractionsUse(11-18 核对 IL,见 ChestFinder.KeyFor):金钥匙/暗影钥匙/五把生物群系钥匙/沙漠钥匙
			int keyType = ChestFinder.KeyFor(x, y);
			if (keyType == 0) return false;
			if (ChestFinder.BiomeLock(x, y) && !NPC.downedPlantBoss) { why = "locked(生物群系箱要先打过世纪之花)"; return false; }

			Item key = FindKey(player.inventory, 58, keyType);
			if (key == null && player.useVoidBag()) key = FindKey(player.bank4.item, 40, keyType);
			if (key == null)
			{
				why = (keyType == ItemID.GoldenKey ? "missing_golden_key" : keyType == ItemID.ShadowKey ? "missing_shadow_key" : "missing_key(" + Lang.GetItemNameValue(keyType) + ")")
					+ ":" + ChestFinder.KeyWhere(player, keyType);   // 11-20:钥匙在小鲸鱼/储物箱哪里、原版从哪来
				return false;
			}
			if (!Chest.Unlock(x, y)) return false;
			// 原版:暗影钥匙不消耗,其余开一个用一把
			if (keyType != ItemID.ShadowKey && ItemLoader.ConsumeItem(key, player) && --key.stack <= 0)
				key.TurnToAir();
			if (Main.netMode == NetmodeID.MultiplayerClient)
				NetMessage.SendData(MessageID.LockAndUnlock, -1, -1, null, player.whoAmI, 1f, x, y);
			DiagLog.Write($"[grab] 用{Lang.GetItemNameValue(keyType)}开锁 ({x},{y})");
			Recipe.FindRecipes();
			why = "";
			return true;
		}

		static Item FindKey(Item[] slots, int count, int keyType)
		{
			for (int i = 0; i < count && i < slots.Length; i++)
				if (slots[i] is { } item && item.type == keyType && item.stack > 0)
					return item;
			return null;
		}

		// 箱子还剩几件。全空 = 真掏干净了,这是唯一算数的验收
		// -1 = 下标不对或箱子没了
		static int ItemsLeft()
		{
			var slots = (uint)_idx < (uint)Main.chest.Length ? Main.chest[_idx]?.item : null;
			return slots?.Count(s => s is { IsAir: false, stack: > 0 }) ?? -1;
		}

		// 只取 _fItem:逐格 TakeSlot,联机每动一格发 SyncChestItem(同 Stash)
		static void TakeFiltered(Player p)
		{
			var ch = Main.chest[_idx];
			if (ch?.item == null) return;
			if (KeepList.Free(p) == 0) KeepList.MakeRoom(1);
			for (int i = 0; i < 40 && i < ch.item.Length; i++)
			{
				var it = ch.item[i];
				if (it == null || it.IsAir || it.type != _fItem) continue;
				if (_fCount > 0 && _taken >= _fCount) break;
				string name = it.Name; int type = it.type;
				int got = ContainerOps.TakeSlot(p, ch, i, _fCount > 0 ? _fCount - _taken : it.stack);
				if (got <= 0) continue;
				_taken += got;
				ActionTags.Count("获取", type, got, name);
				if (Main.netMode == NetmodeID.MultiplayerClient)
					NetMessage.SendData(MessageID.SyncChestItem, -1, -1, null, _idx, i);
			}
			Recipe.FindRecipes();
			_freeSlots = KeepList.Free(p);
			_remaining = ItemsLeft();
		}

		// 【拿完指定的再掏空、挖走】(11-18 主播:"开过的箱子会被挖走……就算是空箱子,过去挖走即可")。
		// 不带 keep_chest 时:先拿要的那件,再照常 LootAll 掏空 → 挖空箱子;结果前面写这件拿没拿到
		static bool _fAfter;
		static string Tag(string note)
		{
			if (!_fAfter) return note;
			string nm = Lang.GetItemNameValue(_fItem);
			return (_taken > 0 ? $"取到 {nm} x{_taken}" : $"箱子里没有 {nm}") + ";其余" + note;
		}

		static void AfterFiltered(Player p)
		{
			if (KeepChest) { FinishFiltered(); return; }
			_fAfter = true;
			if (ItemsLeft() == 0) { Done("没东西了"); return; }
			Loot(p);
			_lootFrames = 0;
			_ph = Ph.Loot;
		}

		// 【开箱 5 秒没回包为什么】(11-26 P1-7 鱼 4:chest_take 神圣锭报"服务器未允许开箱")。原版服务器在箱子被别人开着、
		// 坐标不是箱子、或者箱子锁着时不回包,客户端什么也收不到。能分辨的写清楚
		static string NoOpenWhy()
		{
			int idx = Chest.FindChest(_ax, _ay);
			if (idx < 0) return $"服务器没回开箱包:({_ax},{_ay}) 这里没有箱子(拆了?)";
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var o = Main.player[i];
				if (o != null && o.active && i != Main.myPlayer && o.chest == idx) return $"服务器没让开:箱子正被 {o.name} 开着(原版一个箱子同时只能一个人开),等他关了再拿";
			}
			if (Chest.IsLocked(_ax, _ay)) return "服务器没让开:箱子锁着(要钥匙)";
			return "服务器 5 秒没回开箱包(没人开着、也没锁;再发一次试试,还不行人走近 2 格再开)";
		}

		static void FinishFiltered()
		{
			string nm = Lang.GetItemNameValue(_fItem);
			int left = 0;
			var ch = _idx >= 0 ? Main.chest[_idx] : null;
			if (ch?.item != null) foreach (var it in ch.item) if (it != null && !it.IsAir && it.type == _fItem) left += it.stack;
			if (_taken > 0) Done($"取到 {nm} x{_taken}" + (left > 0 ? $",箱子里还剩 {left} 个" : ""));
			else if (left > 0) End("partial", $"箱子里有 {nm} x{left} 但没取到(背包空格 {KeepList.Free(Main.LocalPlayer)})");
			else End("failed", $"箱子里没有 {nm}" + (Main.netMode == NetmodeID.MultiplayerClient ? "(打开看的是服务器给的最新内容;/stash_list 联机时报的是本机上次打开时看到的,多半被队友拿走了)" : ""));
		}

		static void Loot(Player p)
		{
			// Read live slots on each attempt, then verify the same chest after LootAll.
			KeepList.MakeRoom(LootRoom);
			Terraria.UI.ChestUI.LootAll();
			_freeSlots = KeepList.Free(p);
			_remaining = ItemsLeft();
		}

		public static void Tick()
		{
			// 心跳在 241 帧断了但人还在走 = 要么 IsRunning 变假、要么这里根本没被调。最外层先记一笔才分得出来
			if (IsRunning && Main.GameUpdateCount % 120 == 0) DiagLog.Write($"[grab] tick 进来 ph={_ph} frames={_frames}");
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p is not { active: true }) { Fail("no_player"); return; }
			// 不出声的 return 也要有心跳:不然从日志分不出在走、在等,还是 Tick 没被调
			if (++_frames % 120 == 1)
				DiagLog.Write($"[grab] 心跳 {_ph} {_frames}帧 目标({_ax},{_ay}) 人({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}) nav={RecedingNav.Active} last={RecedingNav.LastStop} 够得着={Reach.CanInteract(p, _ax, _ay)}");

			switch (_ph)
			{
				case Ph.Goto: GotoTick(p); break;
				case Ph.Open: OpenTick(p); break;
				case Ph.WaitOpen: WaitOpenTick(p); break;
				case Ph.Loot: LootTick(p); break;
				case Ph.Dig: DigTick(); break;
				case Ph.Home: HomeTick(p); break;
			}
		}

		static void GotoTick(Player p)
		{
			int dist = System.Math.Abs((int)(p.Center.X / 16f) - _ax) + System.Math.Abs((int)(p.Center.Y / 16f) - _ay);
			if (dist < _best) (_best, _stall) = (dist, 0);
			else if (!FightCoordinator.IsActive) _stall++;   // 打怪那几帧不算"没走近"
			bool stalled = _stall > GotoStall;
			if (stalled || _frames > GotoHardCap)
			{
				RecedingNav.Stop();
				Fail(stalled ? $"{GotoStall / 60}秒没走近,最近到过离箱子{_best}格(nav={RecedingNav.LastStop})" : $"走了{_frames}帧还没到");
				return;
			}
			if (RecedingNav.Active) return;

			bool reach = Reach.CanInteract(p, _ax, _ay);
			if (reach) { _ph = Ph.Open; return; }
			if (RecedingNav.LastStop != "done") { Fail($"走不过去:{RecedingNav.LastStop}"); return; }
			// 寻路说到了、人还差一格(11-18 地牢:规划停在离锚点 6 格的 (1621,843),原版交互距离按身体左右边算,
			// 实际够不着 → out_of_reach)。带余量再走(同 Stash 的 Mode.Reach -2),最多补两次
			if (_closer < 2)
			{
				_closer++;
				DiagLog.Write($"[grab] 寻路到了还够不着,人在({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}),再靠近(第{_closer}次)");
				RecedingNav.Start(_ax, _ay, RecedingNav.Mode.Reach, -2, ignoreWater: _wet);
				return;
			}
			_ph = Ph.Open;   // 补够了还不行,交给 OpenAt 如实报 out_of_reach
		}

		static void OpenTick(Player p)
		{
			_idx = OpenAt(_tx, _ty, out string why);
			if (why == "pending") { _lootFrames = 0; _ph = Ph.WaitOpen; return; }
			if (_idx < 0) { Fail(why); return; }
			_remaining = ItemsLeft();
			if (_fItem > 0) { TakeFiltered(p); AfterFiltered(p); return; }
			if (_remaining == 0) { Done("本来就是空的"); return; }
			DiagLog.Write($"[grab] 开了 idx={_idx},里面 {_remaining} 件");
			BeginLoot(p);
		}

		// 联机:服务器回包是 40 条 32 再一条 33,33 到了 p.chest 才设上,这时内容已经齐了
		static void WaitOpenTick(Player p)
		{
			if (++_lootFrames > 300) { Fail(NoOpenWhy()); return; }
			if (p.chest < 0 || p.chestX != _ax || p.chestY != _ay) return;
			_idx = p.chest;
			if (_fItem > 0) { TakeFiltered(p); AfterFiltered(p); return; }
			BeginLoot(p);
		}

		// Loot 里先腾格子再 LootAll:背包满了 LootAll 会把塞不下的原样写回箱子
		static void BeginLoot(Player p)
		{
			Loot(p);
			_lootFrames = 0;
			_ph = Ph.Loot;
		}

		// 只有"箱子空了"算数。等 LootWait 帧还有剩(多半背包塞不下)就再腾一次再掏,再等一轮还剩就如实报 partial
		static void LootTick(Player p)
		{
			int left = _remaining = ItemsLeft();
			_lootFrames++;
			if (left == 0) { Done("掏空了"); return; }
			bool stillOpen = left > 0 && p.chest == _idx && p.chestX == _ax && p.chestY == _ay;
			if (!stillOpen) { Fail("chest_closed"); return; }
			if (_lootFrames == LootWait) { Loot(p); return; }
			if (_lootFrames <= LootWait * 2) return;
			_freeSlots = KeepList.Free(p);
			DiagLog.Write($"[grab] 没掏完 ({_tx},{_ty}) 还剩{left}件");
			string note = _freeSlots == 0 ? $"还剩{left}件，背包无空格" : $"还剩{left}件未转移，背包有{_freeSlots}个空格";
			End("partial", Tag(note));
		}

		static void DigTick()
		{
			bool digging = Harvest.IsRunning;
			if (digging && _frames < DigMaxTicks) return;
			if (digging) Harvest.Stop();
			var t = Main.tile[_ax, _ay];
			bool gone = !(t.HasTile && Main.tileContainer[t.TileType]);
			Done(_digNote + (gone ? ",空箱子挖了带回来" : $",空箱子没挖掉({Harvest.Outcome} {Harvest.Reason})"));
		}

		// 水下开完回岸上,到了(或 60 秒到不了)再把记下的结果报出去
		static void HomeTick(Player p)
		{
			if (RecedingNav.Active)
			{
				if (_frames < 60 * 60) return;
				RecedingNav.Stop();
			}
			Outcome = _endOutcome;
			Reason = p.wet ? _endReason + $"(没回到岸上:{RecedingNav.LastStop})" : _endReason;
			_ph = Ph.Done;
			DiagLog.Write($"[grab] 回岸 {RecedingNav.LastStop} → {Outcome} {Reason}");
		}

		const int LootRoom = 8;   // 掏之前腾几格。箱子 40 格大多是零头,腾多了等于白删建材

		public static string StatusJson()
		{
			static string Esc(string s) => HttpServerSystem.JsonEscPublic(s);
			string filter = _fItem > 0 ? $",\"item\":\"{Esc(Lang.GetItemNameValue(_fItem))}\",\"taken\":{_taken}" : "";
			string running = IsRunning ? "true" : "false";
			return $"{{\"running\":{running},\"outcome\":\"{Outcome}\",\"reason\":\"{Esc(Reason)}\",\"at\":[{_tx},{_ty}]"
				+ $",\"free_slots\":{_freeSlots},\"remaining_stacks\":{_remaining},\"anchor\":[{_ax},{_ay}]{filter}}}";
		}
	}
}
