using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	public class ItemUseRequest
	{
		// TargetWx/Wy:要作用的格(世界格)。非 Strict 的采集请求会被吸附改写成真正要砍/挖的那格。
		// Slot:用哪一格的物品;-1 = 手上现在拿的(找不到就去热键栏找斧头)。背包格会先换进热键栏,换完改写成热键栏格号。
		// DurationTicks:0 = 一直跑到 Stop()。挖和放【不看这个】,它们按世界里看得见的结果收工;
		//   只给药水、炸弹、召唤物这种没有可观测结果的用法当上限
		public int TargetWx, TargetWy, Slot, DurationTicks;
		// Strict:精确坐标的调用方(批量挖),绝不吸附到别的格;目标没了就报,不去找别的。
		// FromAgent:agent 发的(HTTP /item_use)。Exclusive:手上不是镐斧锤时独占手,战斗、自动喝药、照明都不抢(11-16 bug 9);
		// 直通车开工前会先停掉 agent 的
		public bool Strict, FromAgent, Exclusive;
	}

	// 用一次物品(挖/砍/锤一格、放一格方块或墙、喝药扔炸弹倒水)的执行器。
	// 每帧由 StateSnapshotPlayer 的控制链调 ApplyControls,负责选格、换手、瞄准、按键,并按世界里看得见的事实判结果。
	public class ItemUseCoordinator : ModSystem
	{
		static volatile ItemUseRequest _active;
		public static bool IsActive => _active != null;

		// ── 回报给调用方/HTTP 的结果 ──
		// 采集:removed / no_progress / timeout。放置:placed / already_there / not_placed / no_swing。
		// 一次性用法:used / no_swing。n/a 只留给既不采也不放、也不是一次性的用法(没有可观测的目标格)
		public static string Outcome = "idle";
		// 短代码。采集:blocked / tool_weak / no_damage / cant_use_items / out_of_reach。
		// 放置:occupied / rejected_no_anchor_hint / rejected / player_in_the_way / out_of_reach / wrong_item / out_of_stock
		public static string Reason = "";
		// 【Reason 只放短代码,人话放这里】(11-18 联机第四天:鱼放秘银砧/熔炉反复 occupied、rejected_no_anchor_hint,
		// 看不出哪一格被什么占、缺哪格支撑,只能换坐标碰运气)。放不下:哪格被谁占、下面缺哪格支撑、附近哪能放;挖不动:镐力多少、要多少
		public static string Detail = "";
		// 实际作用的格(吸附之后的);没定下来是 -1
		public static int SnappedWx = -1;
		public static int SnappedWy = -1;

		// ── 这一趟的进度 ──
		static int _budget;             // DurationTicks 剩余;不限就是 int.MaxValue
		static int _frames;             // 开工以来的帧数(不能用物品的帧不算)
		static bool _aimed;             // 第一帧的选格/定目标做过了没有
		static int _mineType = -1;      // 采集:盯着要消失的那格的种类;-1 = 不是采集
		static int _tileToMake = -1;    // 放方块:这件物品会在目标格造出的方块种类(createTile);-1 = 不是
		static int _wallToMake = -1;    // 放墙:目标格背景墙应变成的种类(createWall);-1 = 不是。
		                                // 11-26:/place_at 给木墙,墙放上了也不认(只盯前景方块),一直举手重试到墙用完,主播:"一直放置失败"
		static int _swingsDone;         // 挥完的次数(itemAnimation 的下降沿),不是按键帧数
		static int _animLastFrame;      // 上一帧的 itemAnimation,用来找下降沿
		static int _awayFrames;         // 连续够不着的帧数
		static int _handsTiedFrames;    // 连续不能用物品的帧数

		// 一次放置最多看几下挥完:成功一下就够,多两下吸收姿势切换、换手吃掉的那一下
		const int PlaceSwingLimit = 3;
		// 一次放置的帧数硬上限:autoReuse 的物品动画不归零、数不到挥完,靠它收工
		const int PlaceFrameLimit = 90;
		// 挥这么多帧还是零伤害 = 工具啃不动,早停("两下没动静,换工具"),别耗到超时
		const int ZeroDamageFrames = 45;
		// 开工后被挤出够得着的范围,给这么多帧等人回来
		const int AwayGrace = 30;
		// 【被诅咒/定身时不算挖不动】(11-18 联机第四天:鱼拿钴镐(110)挖秘银(要 110)报 tool_weak。现场被猩红斧打中带上
		// "被诅咒"(原版 Cursed:不能用任何物品),83 帧后开挖,两次各 45 帧零伤害,判成镐不够硬,整片秘银跳过)。
		// 不能用物品的帧不按键、不计进宽限,最多等这么久
		const int HandsTiedLimit = 600;
		// 独占手最多这么多帧,防止哪个不结束的请求把战斗永远关掉
		const int ExclusiveMaxFrames = 300;
		// 一次性用法按下去了却一直没挥起来,等这么久就报 no_swing
		const int OneShotNoSwingFrames = 180;

		// 【一次性的挥完一下就收工】(11-16 bug 9/16:水桶、瓶子既不采也不放,duration_ticks 不填 = 无限预算,
		// 倒完水一直 running,挡住直通车开工)。只管 agent 发的、不填时长的:我们按下去的那一下挥完就结束,报结果
		static bool _oneShot;
		static bool _pressed, _swinging;   // 我们按了键还没见动画 / 我们按出来的这一下动画正在放
		static int _ourSwings;
		static (int amt, int type) _liquidBefore;
		static int _usedType = -1, _usedCountBefore;

		public static bool HoldsHand => _active is { Exclusive: true } && _frames < ExclusiveMaxFrames;
		public static bool FromAgent => _active is { FromAgent: true };
		// agent 这一趟要用的格(-1 = 手上现在拿的);没在跑是 -2
		public static int ActiveSlot => _active?.Slot ?? -2;

		static bool InBounds(int x, int y) => (uint)x < (uint)Main.maxTilesX && (uint)y < (uint)Main.maxTilesY;

		// 镐/斧/锤是为了让某一格消失,找不到那格就没有终点。药水炸弹不算
		static bool IsCollectTool(Item it) => it.pick > 0 || it.axe > 0 || it.hammer > 0;

		static int Carried(Player p, int type)
		{
			if (p == null || type <= 0) return 0;
			int n = 0, end = System.Math.Min(58, p.inventory.Length);
			for (int i = 0; i < end; i++)
				if (p.inventory[i] is { } it && it.type == type) n += it.stack;
			return n;
		}

		static (int amt, int type) LiquidAt(int x, int y)
		{
			if (!InBounds(x, y)) return (0, 0);
			var cell = Main.tile[x, y];
			return (cell.LiquidAmount, cell.LiquidType);
		}

		// 不能用物品的原因(原版这几种状态下挥不出去);能用返回 null
		static string CantUseItems(Player p)
		{
			if (p.cursed) return "被诅咒(原版 Cursed:不能用物品)";
			if (p.noItems) return "noItems(不能用物品)";
			if (p.CCed) return "被定身(冰冻/石化/蛛网)";
			return null;
		}

		// 【boss 召唤物】(11-18 联机第四天:/item_use 举明胶水晶报 not_placed / rejected_no_anchor_hint ——
		// 明胶水晶有 createTile,这里会当成"放方块"盯目标格)。HTTP /item_use 遇到这类转给 SummonJob。
		// 判据:原版 ItemID.Sets.SortingPriorityBossSpawns(背包排序把召唤物排一起用的那张表,召 boss/事件的都在里面),
		// 再补几样确定是举起来用的;要对着祭坛/水晶座/岩浆用的(神庙电池、埃特尼亚水晶、松露虫、巫毒娃娃)不算
		static readonly HashSet<int> NotHandSummon = new()
		{
			ItemID.LihzahrdPowerCell, ItemID.DD2ElderCrystal, ItemID.TruffleWorm, ItemID.GuideVoodooDoll, ItemID.ClothierVoodooDoll,
		};
		static readonly HashSet<int> HandSummon = new()
		{
			ItemID.QueenSlimeCrystal, ItemID.EmpressButterfly, ItemID.DeerThing, ItemID.SlimeCrown, ItemID.SuspiciousLookingEye,
			ItemID.WormFood, ItemID.BloodySpine, ItemID.Abeemination, ItemID.MechanicalEye, ItemID.MechanicalWorm, ItemID.MechanicalSkull,
			ItemID.CelestialSigil,
		};
		public static bool IsBossSummon(Item it)
		{
			if (it == null || it.IsAir || it.type <= 0 || NotHandSummon.Contains(it.type)) return false;
			if (HandSummon.Contains(it.type)) return true;
			var set = ItemID.Sets.SortingPriorityBossSpawns;
			if (it.type >= set.Length || set[it.type] < 0) return false;
			// 表里还有原版事件道具(哥布林战旗、海盗地图、南瓜/霜月勋章、血月召唤物…):不出 boss,SummonJob 按"出没出来 boss / 少没少一个"
			// 判成败,在召唤物不消耗的服务器上会误报失败;它们照旧走 item_use 一次性用法。只转会被当成"放方块"的(有 createTile)和模组召唤物
			return it.createTile >= 0 || it.type >= ItemID.Count;
		}

		public static void Start(ItemUseRequest r)
		{
			_active = r;
			_budget = r.DurationTicks > 0 ? r.DurationTicks : int.MaxValue;
			_frames = 0;
			_aimed = false;
			_mineType = _tileToMake = _wallToMake = -1;
			_swingsDone = _animLastFrame = 0;
			_awayFrames = _handsTiedFrames = 0;
			SnappedWx = SnappedWy = -1;
			// 只管 agent 发的;模块内部自己会 Stop 的不变
			_oneShot = r.FromAgent && r.DurationTicks <= 0;
			_pressed = _swinging = false;
			_ourSwings = 0;
			_liquidBefore = LiquidAt(r.TargetWx, r.TargetWy);
			var me = Main.LocalPlayer;
			bool slotHasItem = me != null && r.Slot >= 0 && r.Slot < me.inventory.Length && !me.inventory[r.Slot].IsAir;
			_usedType = slotHasItem ? me.inventory[r.Slot].type : -1;
			_usedCountBefore = Carried(me, _usedType);
			Outcome = "running";
			Reason = Detail = "";
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			_active = null;
		}

		// 收工:写结果、松开请求
		static void End(string outcome)
		{
			Outcome = outcome;
			_active = null;
		}

		static void End(string outcome, string reason)
		{
			Reason = reason;
			End(outcome);
		}

		// 这一趟是挖还是放自己知道,两者原版的距离公式不同(放多一项 blockRange)。
		// 按要挥的那件量:第一帧手上可能还是别的东西(激光钻头手长 +10),按手上的量会白白报够不着
		static bool InReachNow(Player p, Item tool) => _tileToMake >= 0
			? Reach.CanPlaceWith(p, SnappedWx, SnappedWy, tool)
			: Reach.CanMineWith(p, SnappedWx, SnappedWy, tool);

		public static void ApplyControls()
		{
			var req = _active;
			if (req == null) return;
			var p = Main.LocalPlayer;
			if (p is not { active: true }) { _active = null; return; }

			_frames++;
			// 先认我们自己按出来的那一下:起了动画 = 挥起来了,动画归零 = 挥完了。
			// 放最前面:水桶倒空后那格变空气,后面"等手"分支会提前 return
			if (_pressed && p.itemAnimation > 0) (_pressed, _swinging) = (false, true);
			if (_swinging && p.itemAnimation == 0) { _swinging = false; _ourSwings++; }

			if (HandsTied(p, req)) return;
			if (_mineType >= 0 && CollectFinished(p)) return;
			if (_wallToMake > 0 && WallFinished(p, req)) return;
			if (OutOfTime(p, req)) return;
			_budget--;

			int slot = req.Slot;
			if (slot < 0)
			{
				slot = HotbarAxe(p);
				if (slot < 0)
				{
					Chatter.Say("[item_use] no axe in hotbar, stopping");
					_active = null;
					return;
				}
			}

			// 【上一下没挥完别换手】(11-11 测试存档:模板盖床房放完床、床的挥动画还剩 14 帧,椅子换进同一个热键格 9,
			// 原版把剩下那段动作算到椅子头上,椅子被用掉却哪儿也没放出来,三间房三次都丢椅子)。
			// 手上那件还在挥、要用的又不是它:先松手等动画走完
			var held = p.HeldItem;
			bool otherInHand = slot >= 10 || slot != p.selectedItem || held == null || held.IsAir || held.stack <= 0;
			if (p.itemAnimation > 0 && otherInHand)
			{
				p.controlUseItem = false;
				if (_oneShot && _frames % 60 == 30)
					DiagLog.Write($"[item_use] 等手:手上 {held?.Name}(槽{p.selectedItem}) itemAnimation={p.itemAnimation} itemTime={p.itemTime} channel={p.channel} Use锁={AxisLock.Held(Ax.Use)} 要用槽{slot}");
				return;
			}

			// 只有热键栏 0..9 拿得到手上。背包格先换进一个热键格(见 PlaceAction.FreeHotbarSlot)再用,
			// 并把新格号写回请求:不写的话下一帧又按背包格换一遍,工具来回搬,一下也挥不出去
			if (slot >= 10 && slot < p.inventory.Length)
			{
				int hotbar = PlaceAction.FreeHotbarSlot(p, p.inventory[slot]);
				InventorySwap.SwapSlots(slot, hotbar);
				req.Slot = slot = hotbar;
			}

			if (!_aimed)
			{
				_aimed = true;
				if (FirstFrame(p, req, p.inventory[slot])) return;
			}

			if (WatchReach(p, p.inventory[slot])) return;

			Cursor.AimPx(req.TargetWx * 16f + 8f, req.TargetWy * 16f + 8f);
			p.selectedItem = slot;

			// 数 itemAnimation 的下降沿。数"按了几帧"会把一下算成好几下(动画起来前有好几帧是 0)
			if (_animLastFrame > 0 && p.itemAnimation == 0) _swingsDone++;
			_animLastFrame = p.itemAnimation;

			// 一次性的只按一下,挥起来就松手。一直按着的话水桶倒完变空桶接着挥(舀水),
			// 动画永远不归零、数不到挥完(11-16 测试:水倒出去了却报 no_swing hand_busy)
			if (_oneShot && _swinging) { p.controlUseItem = false; return; }
			if (p.itemTime != 0) return;
			// 放置的东西在按下去的【同一帧】抹掉目标格的岩浆(早抹的话邻格会流回来);挖掘不碰液体。
			// 目标格和人自己重叠时原版拒放(Collision.EmptyTile),这是原版规则,不绕:试过临时把碰撞箱缩成 0 骗过去,
			// 人被封在方块里时原版的挤出会算炸,一帧飞几千格到地图边。要放就自己让开
			if (_tileToMake >= 0) Concessions.ClearLavaForPlacement(req.TargetWx, req.TargetWy);
			p.controlUseItem = true;
			if (!_swinging) _pressed = true;
		}

		// 不能用物品(被诅咒/定身)的帧:不按键、这帧不计数,等它过去;等太久就报。返回 true = 这帧到此为止
		static bool HandsTied(Player p, ItemUseRequest req)
		{
			string why = CantUseItems(p);
			if (why == null) return false;
			_frames--;
			p.controlUseItem = false;
			if (_handsTiedFrames++ == 0)
				DiagLog.Write($"[item_use] {why},先等着,不算挖不动/放不下 目标 ({req.TargetWx},{req.TargetWy})");
			if (_handsTiedFrames < HandsTiedLimit) return true;
			string outcome = _tileToMake >= 0 || _mineType < 0 ? "no_swing" : "no_progress";
			Detail = why + $",等了 {HandsTiedLimit / 60} 秒还没好";
			End(outcome, "cant_use_items");
			DiagLog.Write($"[item_use] {Outcome} cant_use_items 目标 ({req.TargetWx},{req.TargetWy}):{Detail}");
			return true;
		}

		// 采集的三种收尾:removed(目标没了 = 成)/ no_progress(零伤害 = 工具不行,早停)/ 超时。返回 true = 收工了
		static bool CollectFinished(Player p)
		{
			int sx = SnappedWx, sy = SnappedWy;
			var cell = Main.tile[sx, sy];
			// 【挖一下变种类不算挖掉】(11-23):原版挖草/苔藓第一下会把它变回土/泥/石头,格子还在。
			// 以前种类一变就报 removed,/terrain 看还是 #。变回底料的接着盯新种类
			if (cell.HasTile && cell.TileType != _mineType && HitConverts(_mineType, cell.TileType))
			{
				DiagLog.Write($"[item_use] ({sx},{sy}) 挖了一下 tile {_mineType}→{cell.TileType}(草/苔藓变回底料),格子还在,接着挖");
				_mineType = cell.TileType;
			}
			if (!cell.HasTile || cell.TileType != _mineType)
			{
				DiagLog.Write($"[item_use] removed ({sx},{sy}) after {_frames}f");
				End("removed");
				return true;
			}
			if (_frames < ZeroDamageFrames || TileMineDamage(p, sx, sy) > 0) return false;

			// 零伤害先分原因:上面压着树/箱子是结构问题(换镐没用),否则才可能是镐不够硬
			bool structural = !WorldGen.CanKillTile(sx, sy);
			Reason = structural ? "blocked" : "tool_weak";
			// 12-02 bug 8:不可破坏墙(双地牢封锁墙)前面的格,把原因写清(代码还是 blocked,调用方照旧当结构问题)
			if (structural && UnbreakableWall.At(sx, sy)) Detail = UnbreakableWall.Why(sx, sy);
			var tool = p.HeldItem;
			bool pickJob = !structural && tool != null && !tool.IsAir && tool.pick > 0
				&& !Main.tileAxe[cell.TileType] && !Main.tileHammer[cell.TileType];
			if (pickJob) ExplainPickPower(p, tool, sx, sy, cell.TileType);

			// 【挖不掉更要说】。以前挖掘的两个出口都是哑的:桥面净空每 45 帧挖一次 (1136,1055) type=30,
			// 2400 帧方块还在,Reason 早算出来了却没进日志。
			// 【两把尺子一起量】:mod 放行用 IsInTileInteractionRange(Simple),原版挖掘真正查的是 IsTargetTileInItemRange
			// (tileRangeX + 手上那件的 tileBoost,不封顶),判据不同;人往前挪一格就挖成了,要么是距离、要么 tileTarget
			// 没落在这一格,一次全打出来好定案
			var inHand = p.HeldItem;
			bool simpleOk = Reach.CanMine(p, sx, sy);
			bool vanillaOk = inHand != null && p.IsTargetTileInItemRange(inHand);
			int footX = (int)(p.position.X / 16f), footY = (int)((p.position.Y + p.height) / 16f) - 1;
			var line = new System.Text.StringBuilder();
			line.Append($"[item_use] no_progress at ({sx},{sy}) type={cell.TileType} reason={Reason} elapsed={_frames}");
			line.Append($" 人({footX},{footY}) px={p.position.X:0.#}");
			line.Append($" tileTarget=({Player.tileTargetX},{Player.tileTargetY}) simple={simpleOk} vanilla={vanillaOk}");
			line.Append($" tileRangeX={Player.tileRangeX} boost={inHand?.tileBoost} pick={inHand?.pick}");
			if (Detail.Length > 0) line.Append(" | ").Append(Detail);
			DiagLog.Write(line.ToString());
			End("no_progress");
			return true;
		}

		// 【按镐力挖得动就不说镐不够】(11-18 联机第四天:钴镐 110 挖秘银(原版要 110,DigTable 照原版是 <110 才挖不动),
		// 零伤害被报成 tool_weak,鱼以为要换镐)。按原版公式这把挖得动:零伤害是那几下没挥出去/没打中
		// (被抢手、被打断、刚解除诅咒),报 no_damage 让调用方原地再挥;真不够硬才报 tool_weak 并写清要多少
		static void ExplainPickPower(Player p, Item tool, int x, int y, int tileType)
		{
			if (DigTable.BreakableBy(x, y, tool.pick))
			{
				Reason = "no_damage";
				Detail = $"{tool.Name} 镐力 {tool.pick} 按原版挖得动这格(tile {tileType}),{_frames} 帧零伤害是没挥中/被打断,原地再挖一次";
				return;
			}
			int strongest = 0, end = System.Math.Min(58, p.inventory.Length);
			for (int i = 0; i < end; i++)
				if (p.inventory[i] is { IsAir: false } other) strongest = System.Math.Max(strongest, other.pick);
			string extra = "";
			if (strongest > tool.pick)
				extra = $";背包里最好的镐力 {strongest}" + (DigTable.BreakableBy(x, y, strongest) ? ",那把挖得动" : ",也挖不动");
			Detail = $"{tool.Name} 镐力 {tool.pick} 挖不动 tile {tileType}" + extra;
		}

		// 放墙:目标格背景墙成了这种 = 放上了;挥够次数/帧数还没有 = 原版不让铺,说出为什么。返回 true = 收工了
		static bool WallFinished(Player p, ItemUseRequest req)
		{
			int x = req.TargetWx, y = req.TargetWy;
			if (Main.tile[x, y].WallType == _wallToMake) { End("placed"); return true; }
			if (_swingsDone < PlaceSwingLimit && _frames < PlaceFrameLimit) return false;
			Reason = DiagnoseWall(p, req, out string why);
			Detail = why;
			DiagLog.Write($"[item_use] 墙 not_placed at ({x},{y}) swings={_swingsDone} elapsed={_frames} reason={Reason}" + (why.Length > 0 ? " | " + why : ""));
			End("not_placed");
			return true;
		}

		// 放方块的收尾、一次性用法的收尾、预算用完。返回 true = 收工了
		static bool OutOfTime(Player p, ItemUseRequest req)
		{
			int x = req.TargetWx, y = req.TargetWy;
			if (_tileToMake >= 0)
			{
				// 目标格出现了这件物品造的方块 = 放上了,不等预算
				var here = Main.tile[x, y];
				if (here.HasTile && here.TileType == _tileToMake) { End("placed"); return true; }
				// 放置只按【挥完几下】判,不按帧预算:一次放置要 useTime 帧,调用方不可能知道,
				// 按预算判会把"动画还没完"误报成"游戏拒绝了"
				if (_swingsDone < PlaceSwingLimit && _frames < PlaceFrameLimit) return false;
				Reason = DiagnosePlace(p, req);
				string hand = "";
				// 一下都没挥出去时把手上的状态记下来(11-23 平台换草:90 帧 swings=0,看不出是谁挡的)
				if (_swingsDone == 0)
				{
					var h = p.HeldItem;
					hand = $" [手 anim={p.itemAnimation} time={p.itemTime} use={p.controlUseItem} release={p.releaseUseItem} noItems={p.noItems} ui={p.mouseInterface} sel={p.selectedItem} held={h?.type} auto={h?.autoReuse} cursed={p.cursed} tile=({Player.tileTargetX},{Player.tileTargetY}) replace={p.TileReplacementEnabled}]";
				}
				DiagLog.Write($"[item_use] not_placed at ({x},{y}) swings={_swingsDone} elapsed={_frames} reason={Reason}{hand}" + (Detail.Length > 0 ? " | " + Detail : ""));
				End("not_placed");
				return true;
			}
			if (_mineType >= 0) return false;

			// 一次性用法:我们那一下挥完了,或者等了很久都没挥起来
			bool oneShotDue = _wallToMake <= 0 && _oneShot && _aimed && (_ourSwings >= 1 || _frames >= OneShotNoSwingFrames);
			if (oneShotDue) { FinishOneShot(p, req); return true; }

			// 剩下的(药水、炸弹、召唤物…)没有可观测的世界事实可等,只剩预算这一条
			if (_budget > 0) return false;
			if (Outcome == "running") Outcome = "n/a";
			_active = null;
			return true;
		}

		static void FinishOneShot(Player p, ItemUseRequest req)
		{
			var liqNow = LiquidAt(req.TargetWx, req.TargetWy);
			if (_ourSwings >= 1)
			{
				// 用掉没有看手上那件少没少(水桶变空桶、瓶子装满、药水喝了);水倒下去当场就流走,目标格液体常常看不出变化
				int consumed = _usedCountBefore - Carried(p, _usedType);
				string liq = liqNow != _liquidBefore ? $";liquid {_liquidBefore.amt}/{_liquidBefore.type}->{liqNow.amt}/{liqNow.type}" : "";
				Reason = (consumed > 0 ? $"item_consumed {consumed}" : "item_not_consumed") + liq;
				Outcome = "used";
			}
			else
			{
				Outcome = "no_swing";
				Reason = p.itemAnimation > 0 ? "hand_busy" : "not_used";
				// 【没挥出去要说是谁的事】(11-19 联机第五天 鱼 bug 9:召宝箱怪时钥匙按了几次"没反应",以为是自动战斗换了手)。
				// 手上已经不是要用的那件 = 被换走了(写清换成了什么);还是那件但原版不能用 = 这东西本来就用不了
				var nowHeld = p.HeldItem;
				bool swapped = _usedType > 0 && (nowHeld == null || nowHeld.IsAir || nowHeld.type != _usedType);
				if (swapped)
				{
					string holding = nowHeld == null || nowHeld.IsAir ? "空手" : nowHeld.Name;
					Reason = "hand_swapped";
					Detail = $"手上被换成了 {holding}(槽 {p.selectedItem}),要用的是 {Lang.GetItemNameValue(_usedType)};被自动战斗/照明抢了手,再发一次,或者先 /hold 锁 15 秒";
				}
				else if (nowHeld != null && !nowHeld.IsAir && MimicSummon.NotUsable(nowHeld, out string notUsable))
				{
					Reason = "item_not_usable";
					Detail = notUsable;
				}
			}
			DiagLog.Write($"[item_use] 一次性 {Outcome} {Reason} 目标 ({req.TargetWx},{req.TargetWy}) {_frames}f" + (Detail.Length > 0 ? " | " + Detail : ""));
			_active = null;
		}

		// 第一帧:定下真正要作用的格和要盯的结果。返回 true = 当场就收工了
		static bool FirstFrame(Player p, ItemUseRequest req, Item it)
		{
			if (it == null || it.IsAir) return false;

			if (req.Strict)
			{
				// 精确坐标:不吸附。目标格空了就报 target_gone,不去挖旁边随便哪块石头
				var exact = Main.tile[req.TargetWx, req.TargetWy];
				if (!exact.HasTile) { End("target_gone"); return true; }
				(SnappedWx, SnappedWy) = (req.TargetWx, req.TargetWy);
				_mineType = exact.TileType;
			}
			// LLM 给的常是"树大概在这儿",落在树叶或空气上。像原版 SmartCursor 那样吸附到附近能作用的格
			else if (TrySnap(it, ref req.TargetWx, ref req.TargetWy))
			{
				(SnappedWx, SnappedWy) = (req.TargetWx, req.TargetWy);
				var snapped = Main.tile[SnappedWx, SnappedWy];
				if (snapped.HasTile) _mineType = snapped.TileType;
			}

			if (_mineType < 0 && it.createTile >= 0)
			{
				// 放置不吸附:给的坐标就是要填的格。登记期望出现的方块,放置才有看得见的结果
				_tileToMake = it.createTile;
				(SnappedWx, SnappedWy) = (req.TargetWx, req.TargetWy);
				// 只有【同一种】才算放过了:草和藤蔓那格照样放得进去,不挥等于白少放一次
				var before = Main.tile[req.TargetWx, req.TargetWy];
				if (before.HasTile && before.TileType == _tileToMake)
				{
					End("already_there", before.TileType.ToString());
					return true;
				}
			}

			if (_mineType < 0 && _tileToMake < 0 && it.createWall > 0)
			{
				// 墙也给一个看得见的终点:目标格的背景墙。已经是这种墙 = 没事可做
				_wallToMake = it.createWall;
				(SnappedWx, SnappedWy) = (req.TargetWx, req.TargetWy);
				if (InBounds(req.TargetWx, req.TargetWy) && Main.tile[req.TargetWx, req.TargetWy].WallType == _wallToMake)
				{
					End("already_there", "wall " + _wallToMake);
					return true;
				}
			}

			// 采集工具吸附不到任何目标(附近一格能作用的都没有)= 没有终点,而不限时长的预算是无限的;
			// 不在这儿报,就对着空气永远挥下去
			if (_mineType < 0 && _tileToMake < 0 && IsCollectTool(it))
			{
				DiagLog.Write($"[item_use] 吸附不到 ({req.TargetWx},{req.TargetWy}),够不着,不挥了");
				End("no_progress", "out_of_reach");
				return true;
			}

			// 采集够不着就是挥空(原版会把目标钳回来),挖脚下还会把人挪走、让批量作废:直接报,不耗宽限。
			// 放置例外(11-23 联机第八天 克 bug 5):开工那一帧人常被走位/击退推开一两格,下一帧就回来了,
			// 当场报 out_of_reach、回包里 in_reach 又是 true。放置交给 WatchReach 等人回来
			if (_mineType >= 0 && !InReachNow(p, it))
			{
				End("no_progress", "out_of_reach");
				return true;
			}
			return false;
		}

		// 开工时够得着不代表一直够得着:被怪击退、脚下塌了,目标就出了射程,再挥全是空的。
		// 每帧复查、给宽限(挖矿本来就会小幅位移,一出界就放弃太脆)。返回 true = 这帧到此为止
		static bool WatchReach(Player p, Item tool)
		{
			bool placing = _tileToMake >= 0;
			if (!(placing || _mineType >= 0) || SnappedWx < 0) return false;
			if (InReachNow(p, tool)) { _awayFrames = 0; return false; }

			// 放置够不着的帧不按键(按了也放不上,还会被数成挥过),等人回来;等满了报,带上人到那格的距离说明
			if (placing) p.controlUseItem = false;
			if (++_awayFrames < AwayGrace) return placing;

			Reason = "out_of_reach";
			if (placing)
			{
				Detail = Reach.ExplainPlace(p, SnappedWx, SnappedWy, tool);
				DiagLog.Write($"[item_use] out_of_reach at ({SnappedWx},{SnappedWy}) after {_frames}f(放置等了 {AwayGrace} 帧) | {Detail}");
				End("no_swing");
			}
			else
			{
				DiagLog.Write($"[item_use] out_of_reach at ({SnappedWx},{SnappedWy}) after {_frames}f — 被挪开了");
				End("no_progress");
			}
			return true;
		}

		// 原版 WorldGen.KillTile(fail=true) 挖一下会把草、苔藓变回底料(土 0 / 石 1 / 灰砖 38 / 灰烬 57 / 泥 59),格子还在
		public static bool HitConverts(int was, int now)
			=> was != now && now is TileID.Dirt or TileID.Stone or TileID.GrayBrick or TileID.Ash or TileID.Mud
				&& was is not (TileID.Dirt or TileID.Stone or TileID.GrayBrick or TileID.Ash or TileID.Mud)
				&& (Main.tileMoss[was] || TileID.Sets.tileMossBrick[was] || TileID.Sets.Grass[was] || TileID.Sets.GrassSpecial[was]
					|| was is TileID.Grass or TileID.CorruptGrass or TileID.HallowedGrass or TileID.CrimsonGrass or TileID.JungleGrass
						or TileID.MushroomGrass or TileID.GolfGrass or TileID.GolfGrassHallowed or TileID.AshGrass);

		// 放置还在跑、调用方等不及了(PlaceCoordinator 超时):现在就按原版判一次为什么放不上,说明写进 Detail
		public static string DiagnoseNow(Player p, int x, int y)
		{
			if (p == null) return "no_player";
			int saved = _tileToMake;
			var inHand = p.inventory[p.selectedItem];
			if (_tileToMake < 0 && inHand != null && !inHand.IsAir) _tileToMake = inHand.createTile;
			Detail = "";
			string code = DiagnosePlace(p, new ItemUseRequest { TargetWx = x, TargetWy = y });
			_tileToMake = saved;
			return code;
		}

		// 墙没铺上的原因,按原版 Player.PlaceThing_Walls 的几道门依次对:手上还是不是这种墙、够不够得着、
		// 那格是不是已经有别的墙(原版不直接盖,要先锤掉)、上下左右有没有方块或墙可以挨着
		static string DiagnoseWall(Player p, ItemUseRequest req, out string detail)
		{
			detail = "";
			int x = req.TargetWx, y = req.TargetWy;
			if (!InBounds(x, y)) return "out_of_bounds";
			var wallItem = p.inventory[p.selectedItem];
			if (wallItem == null || wallItem.IsAir || wallItem.stack <= 0) return "out_of_stock";
			if (wallItem.createWall != _wallToMake) return "wrong_item";
			if (!Reach.CanPlaceWith(p, x, y, wallItem))
			{
				detail = Reach.ExplainPlace(p, x, y, wallItem);
				return "out_of_reach";
			}
			int existing = Main.tile[x, y].WallType;
			if (existing != 0)
			{
				detail = $"({x},{y}) 已经有别的墙(wall {existing}),原版不直接盖上去,先用锤子敲掉再铺";
				return "occupied";
			}
			bool leanOn = false;
			foreach (var (nx, ny) in Neighbors4(x, y))
				leanOn |= InBounds(nx, ny) && (Main.tile[nx, ny].HasTile || Main.tile[nx, ny].WallType > 0);
			if (leanOn) return "rejected";
			detail = $"({x},{y}) 上下左右没有方块也没有墙,墙要挨着方块或别的墙才铺得上";
			return "rejected_no_anchor_hint";
		}

		// 上、下、左、右
		static (int, int)[] Neighbors4(int x, int y) => new[] { (x, y - 1), (x, y + 1), (x - 1, y), (x + 1, y) };

		// 只报【观测到的事实】,不预判原版会不会接受:no_anchor 只当提示附上,永远不当拦截条件
		// (往空中放绳子是合法的,只是没意义)
		static string DiagnosePlace(Player p, ItemUseRequest req)
		{
			int x = req.TargetWx, y = req.TargetWy;
			if (!InBounds(x, y)) return "out_of_bounds";
			var held = p.inventory[p.selectedItem];
			string gate = held == null || held.IsAir ? "empty_hand"
				: held.createTile != _tileToMake ? "wrong_item"
				: held.stack <= 0 ? "out_of_stock"
				: null;
			if (gate != null) return gate;
			if (!Reach.CanPlace(p, x, y))
			{
				Detail = Reach.ExplainPlace(p, x, y, held);
				return "out_of_reach";
			}
			// 【11-18 联机第四天】以前只看给的那一格:有东西就 occupied,没东西就看上下左右有没有方块。
			// 多格家具(砧 2×1、熔炉 3×2)占的是一片、要的是下面一排实心地面,给的那格只是原点;草、藤这类原版放的时候会顶掉的
			// 也算成"占着"。鱼在家里放熔炉/秘银砧:(3209,479) occupied → 换 (3209,478) rejected_no_anchor_hint → (3205,479) occupied,
			// 回包看不出是哪格被什么占、缺哪格支撑,只能换坐标碰,秘银砧最后是碰上的。
			// 现在按原版 TileObjectData 算占位和锚点(判据同 PlaceSpot / 原版 TileObject.CanPlace),说清哪格被什么占、缺哪格支撑,
			// 再在附近找几个按原版放得下、又够得着的原点一起报。Reason 代码不变(调用方按代码判),说明在 Detail
			string code = ExplainPlace(p, held, x, y, out string why);
			Detail = why + NearbySpots(p, held, x, y);
			return code;
		}

		static string TileLabel(int type) => $"{MineTable.TileName(type)}(tile {type})";

		// 人(任何玩家)的身子压着这格。原版不让在人身上放实心方块
		static bool BodyInCell(int x, int y, out string who)
		{
			var r = new Microsoft.Xna.Framework.Rectangle(x * 16, y * 16, 16, 16);
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl != null && pl.active && !pl.dead && pl.Hitbox.Intersects(r)) { who = i == Main.myPlayer ? "自己" : pl.name; return true; }
			}
			who = "";
			return false;
		}

		// 这一格能不能当家具的锚。只为写说明,放不放得下以原版 TileObject.CanPlace 为准
		static string SupportProblem(int x, int y, Terraria.DataStructures.AnchorData a, int[] alternates)
		{
			if (!InBounds(x, y)) return "在地图外";
			var t = Main.tile[x, y];
			if (!t.HasTile || t.IsActuated) return "是空的";
			int ty = t.TileType;
			var at = a.type;
			if ((at & Terraria.Enums.AnchorType.AlternateTile) != 0 && alternates != null && System.Array.IndexOf(alternates, ty) >= 0) return null;
			if (Main.tileSolid[ty] && !Main.tileSolidTop[ty]
				&& (at & (Terraria.Enums.AnchorType.SolidTile | Terraria.Enums.AnchorType.SolidWithTop | Terraria.Enums.AnchorType.SolidSide | Terraria.Enums.AnchorType.SolidBottom)) != 0)
				return t.IsHalfBlock || t.Slope != SlopeType.Solid ? $"是半砖/斜坡的 {TileLabel(ty)},家具坐不住" : null;
			if (Main.tileTable[ty] && (at & Terraria.Enums.AnchorType.Table) != 0) return null;
			if (Main.tileSolidTop[ty] && (at & Terraria.Enums.AnchorType.SolidWithTop) != 0) return null;
			return $"是 {TileLabel(ty)},撑不住它";
		}

		// 放不下的原因:返回 Reason 代码,why 写人话
		static string ExplainPlace(Player p, Item it, int x, int y, out string why)
		{
			int type = it.createTile, style = it.placeStyle;
			var data = Terraria.ObjectData.TileObjectData.GetTileData(type, style);
			if (data == null)
			{
				// 单格的(方块、平台、绳、火把)
				var t = Main.tile[x, y];
				// 物块替换换不掉、也挖不掉:正上方是树干(原版 CanKillTile,11-23 平台梯)
				if (t.HasTile && y > 0 && Main.tile[x, y - 1].HasTile && TileID.Sets.IsATreeTrunk[Main.tile[x, y - 1].TileType] && Main.tile[x, y - 1].TileType != t.TileType)
				{ why = $"({x},{y}) 是 {TileLabel(t.TileType)},正上方压着树干,原版不让替换也不让挖,先把树砍了"; return "occupied"; }
				if (t.HasTile && PlaceSpot.Blocks(x, y)) { why = $"({x},{y}) 被 {TileLabel(t.TileType)} 占着,先挖掉或换一格"; return "occupied"; }
				if (Main.tileSolid[type] && !Main.tileSolidTop[type] && BodyInCell(x, y, out string who))
				{ why = $"({x},{y}) 和{who}的身子重叠,原版不让在人身上放实心块,让开一格再放"; return "player_in_the_way"; }
				bool wallOk = !Main.tileRope[type] && t.WallType > 0;
				if (!HasAnchor(x, y) && !wallOk)
				{
					why = Main.tileRope[type] ? $"({x},{y}) 上面没有绳/方块可挂,绳只能从已有的绳或天花板往下接"
						: $"({x},{y}) 上下左右没有能贴的方块/平台/绳,背后也没墙,原版不让凭空放";
					return "rejected_no_anchor_hint";
				}
				why = $"({x},{y}) 空着、够得着、有东西可贴,原版还是没放(多半是那几下被抢了手),原地再发一次";
				return "rejected";
			}

			int w = data.Width, h = data.Height, x0 = x - data.Origin.X, y0 = y - data.Origin.Y;
			// 别写成 "2×1":task_done 的原因会被 Supply.Parse 按 "名字×数量" 扫,"2×1" 会被当成"要 1 个 2 号物品(土块)"去跟队友要
			string shape = $"{it.Name} 宽 {w} 高 {h},占 ({x0},{y0})~({x0 + w - 1},{y0 + h - 1}),给的 ({x},{y}) 是它的原点(从左数第 {data.Origin.X + 1} 列、从上数第 {data.Origin.Y + 1} 行)";
			if (TileObject.CanPlace(x, y, type, style, p.direction, out _, onlyCheck: true))
			{
				why = shape + ";按原版判据现在放得下(多半是那几下被抢了手/当时人在动),原地再发一次";
				return "rejected";
			}
			var occ = new List<string>();
			for (int dx = 0; dx < w; dx++)
				for (int dy = 0; dy < h; dy++)
				{
					int cx = x0 + dx, cy = y0 + dy;
					if (!InBounds(cx, cy)) occ.Add($"({cx},{cy}) 在地图外");
					else if (PlaceSpot.Blocks(cx, cy)) occ.Add($"({cx},{cy}) 被 {TileLabel(Main.tile[cx, cy].TileType)} 占着");
				}
			if (occ.Count > 0)
			{
				why = shape + ";占位里有东西:" + string.Join("、", occ.GetRange(0, System.Math.Min(4, occ.Count))) + (occ.Count > 4 ? $" 等 {occ.Count} 格" : "");
				return "occupied";
			}
			var miss = new List<string>();
			if (data.AnchorBottom.tileCount > 0)
				for (int i = 0; i < data.AnchorBottom.tileCount; i++)
				{
					int cx = x0 + data.AnchorBottom.checkStart + i, cy = y0 + h;
					string pr = SupportProblem(cx, cy, data.AnchorBottom, data.AnchorAlternateTiles);
					if (pr != null) miss.Add($"下面 ({cx},{cy}) {pr}");
				}
			if (data.AnchorTop.tileCount > 0)
				for (int i = 0; i < data.AnchorTop.tileCount; i++)
				{
					int cx = x0 + data.AnchorTop.checkStart + i, cy = y0 - 1;
					string pr = SupportProblem(cx, cy, data.AnchorTop, data.AnchorAlternateTiles);
					if (pr != null) miss.Add($"上面 ({cx},{cy}) {pr}");
				}
			if (data.AnchorWall)
				for (int dx = 0; dx < w; dx++)
					for (int dy = 0; dy < h; dy++)
						if (InBounds(x0 + dx, y0 + dy) && Main.tile[x0 + dx, y0 + dy].WallType == 0) miss.Add($"({x0 + dx},{y0 + dy}) 没有背景墙");
			if (miss.Count > 0)
			{
				why = shape + ";缺支撑:" + string.Join("、", miss.GetRange(0, System.Math.Min(4, miss.Count))) + (miss.Count > 4 ? $" 等 {miss.Count} 处" : "");
				return "rejected_no_anchor_hint";
			}
			why = shape + ";占位是空的、支撑也在,原版还是不让放(朝向或特殊规则)";
			return "rejected";
		}

		// 附近哪里放得下:目标左右 8 列、上下 4 行内,够得着、按原版判据能放的原点,最近的 3 个
		static string NearbySpots(Player p, Item it, int x, int y)
		{
			int type = it.createTile, style = it.placeStyle;
			var data = Terraria.ObjectData.TileObjectData.GetTileData(type, style);
			var found = new List<(int x, int y, int d)>();
			for (int dy = -4; dy <= 4; dy++)
				for (int dx = -8; dx <= 8; dx++)
				{
					if (dx == 0 && dy == 0) continue;
					int cx = x + dx, cy = y + dy;
					if (!InBounds(cx, cy) || !Reach.CanPlace(p, cx, cy)) continue;
					bool ok;
					if (data != null) ok = TileObject.CanPlace(cx, cy, type, style, p.direction, out _, onlyCheck: true);
					else
					{
						var t = Main.tile[cx, cy];
						ok = !(t.HasTile && PlaceSpot.Blocks(cx, cy))
							&& (HasAnchor(cx, cy) || (!Main.tileRope[type] && t.WallType > 0))
							&& !(Main.tileSolid[type] && !Main.tileSolidTop[type] && BodyInCell(cx, cy, out _));
					}
					if (ok) found.Add((cx, cy, System.Math.Abs(dx) + System.Math.Abs(dy)));
				}
			if (found.Count == 0) return ";附近(左右 8 列、上下 4 行)够得着的地方按原版都放不下,换个地方或先清出一块平地";
			found.Sort((a, b) => a.d.CompareTo(b.d));
			var sb = new System.Text.StringBuilder(";附近够得着、按原版能放的原点:");
			for (int i = 0; i < found.Count && i < 3; i++) sb.Append(i > 0 ? "、" : "").Append('(').Append(found[i].x).Append(',').Append(found[i].y).Append(')');
			// 11-30 传奇档第 17 条:/place 要的是相对人的 dx,dy,上面是世界格,鱼自己换算错了又失败一次。按 /place 的原点(PlaceCoordinator.Origin)把相对格也写上
			var o = PlaceCoordinator.Origin(p);
			sb.Append("(世界格 x,y;换成 /place 的相对格 dx,dy 依次是 ");
			for (int i = 0; i < found.Count && i < 3; i++) sb.Append(i > 0 ? "、" : "").Append('(').Append(found[i].x - o.x).Append(',').Append(found[i].y - o.y).Append(')');
			sb.Append(",人站在 (").Append(o.x).Append(',').Append(o.y).Append(");/place 也直接认 {\"x\":..,\"y\":..} 世界格)");
			return sb.ToString();
		}

		// 这格上下左右有没有能挂/能贴的东西(实心块、平台、绳)。绳子只能从已有的绳或天花板往下接,
		// 对着半空放是静默失败,以前会误报成功
		public static bool HasAnchor(int x, int y)
		{
			foreach (var (nx, ny) in Neighbors4(x, y))
			{
				if (!InBounds(nx, ny)) continue;
				var cell = Main.tile[nx, ny];
				if (!cell.HasTile) continue;
				int k = cell.TileType;
				if (Main.tileSolid[k] || Main.tileSolidTop[k] || Main.tileRope[k]) return true;
			}
			return false;
		}

		// 吸附半径要给宽:LLM 给的坐标常偏出树干十几格
		const int SnapRadius = 12;

		// (cx,cy) 周围 SnapRadius 方框里离它最近(欧氏距离平方)、满足 want 的格。
		// 扫描顺序:列从左到右、每列从上到下,距离相同取先扫到的
		static bool Nearest(int cx, int cy, System.Func<int, int, bool> want, out int bx, out int by)
		{
			bx = by = -1;
			int best = int.MaxValue;
			for (int ox = -SnapRadius; ox <= SnapRadius; ox++)
			{
				int x = cx + ox;
				for (int oy = -SnapRadius; oy <= SnapRadius; oy++)
				{
					int y = cy + oy, d2 = ox * ox + oy * oy;
					if (d2 >= best || !InBounds(x, y) || !want(x, y)) continue;
					best = d2; bx = x; by = y;
				}
			}
			return bx >= 0;
		}

		// 把粗略坐标吸附到最近的能作用的格。斧头走 TrySnapTree;不是采集工具不吸附。
		// 返回 false 时坐标不动 —— 包括本来就落在能作用的格上(不需要吸附)
		static bool TrySnap(Item it, ref int wx, ref int wy)
		{
			if (it.axe > 0) return TrySnapTree(ref wx, ref wy);

			System.Func<int, int, bool> fits;
			if (it.hammer > 0)
				fits = (x, y) => Main.tile[x, y].HasTile && Main.tileHammer[Main.tile[x, y].TileType];
			else if (it.pick > 0)
				// 仙人掌不实心,但它不算斧头物块时是镐挖的(11-12 联机建场地卡在仙人掌上)
				fits = (x, y) =>
				{
					var c = Main.tile[x, y];
					if (!c.HasTile || Main.tileHammer[c.TileType]) return false;
					return Main.tileSolid[c.TileType] || (c.TileType == TileID.Cactus && !Main.tileAxe[TileID.Cactus]);
				};
			else
				return false;

			if (InBounds(wx, wy) && fits(wx, wy)) return false;
			if (!Nearest(wx, wy, fits, out int sx, out int sy)) return false;
			(wx, wy) = (sx, sy);
			return true;
		}

		internal static bool TryTreeRoot(int x, int y, out int rootX, out int rootY)
		{
			rootX = x; rootY = y;
			if (!InBounds(x, y) || !Main.tile[x, y].HasTile || !Predicates.IsTreeTrunk(Main.tile[x, y].TileType)) return false;
			WorldGen.GetTreeBottom(x, y, out rootX, out int soilY);
			rootY = soilY - 1;
			return InBounds(rootX, rootY) && Main.tile[rootX, rootY].HasTile && Predicates.IsTreeTrunk(Main.tile[rootX, rootY].TileType);
		}

		static bool IsTrunkAt(int x, int y) => Main.tile[x, y].HasTile && Predicates.IsTreeTrunk(Main.tile[x, y].TileType);
		static bool IsAxeTileAt(int x, int y) => Main.tile[x, y].HasTile && Main.tileAxe[Main.tile[x, y].TileType];

		// 砍树要砍主干最底下那格整棵才倒;砍树根/枝杈只掉那一点。
		// 树全是同一个 TileType(靠 frameX 分部位),所以先找最近的树干,再挪到主干、滑到根部
		internal static bool TrySnapTree(ref int wx, ref int wy)
		{
			// 【仙人掌这类"要用斧头、但不是树干"的】(11-12 联机建大战斗平台:右半 3323~3325 列一棵仙人掌,场地按 Main.tileAxe
			// 交给斧头,这里只认树干,吸附不到报"够不着",那几格一直跳过,60 秒一格没做成收工)。目标本身就是这种,直接砍这一格;
			// 仙人掌原版会把上面的段一起带掉,不用滑到根部
			if (InBounds(wx, wy) && IsAxeTileAt(wx, wy) && !Predicates.IsTreeTrunk(Main.tile[wx, wy].TileType))
				return true;

			if (!Nearest(wx, wy, IsTrunkAt, out int tx, out int ty))
			{
				// 附近没有树干:有仙人掌这类斧头物块就砍最近的那格
				if (!Nearest(wx, wy, IsAxeTileAt, out int ax, out int ay)) return false;
				(wx, wy) = (ax, ay);
				return true;
			}

			if (TryTreeRoot(tx, ty, out int rx, out int ry)) { (wx, wy) = (rx, ry); return true; }

			// 原版找不到根:自己找。主干是唯一贯穿整棵树高度的那一列,枝杈只占一段,所以左右 3 列里最长的那列就是主干
			int kind = Main.tile[tx, ty].TileType;
			bool Same(int x, int y) => InBounds(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == kind;
			int RunLength(int x, int step)
			{
				int n = 0;
				while (Same(x, ty + step * (n + 1))) n++;
				return n;
			}
			int trunk = tx, longest = -1;
			for (int x = tx - 3; x <= tx + 3; x++)
			{
				if (!Same(x, ty)) continue;
				int len = RunLength(x, -1) + RunLength(x, 1) + 1;
				if (len > longest) { longest = len; trunk = x; }
			}
			// 顺着主干往下走到贴地那一格
			int bottom = ty;
			while (Same(trunk, bottom + 1)) bottom++;
			(wx, wy) = (trunk, bottom);
			return true;
		}

		// /item_use_status 用的目标实况:那格还在不在、手上的工具对不对路、累积了多少挖掘伤害
		// (伤害在涨 = 挥中了;一直 0 = 在空挥)
		public static string TargetJson()
		{
			int x = SnappedWx, y = SnappedWy;
			if (x < 0 || !InBounds(x, y)) return "null";
			var cell = Main.tile[x, y];
			int kind = cell.HasTile ? cell.TileType : -1;
			bool fits = false;
			int damage = 0;
			var me = Main.LocalPlayer;
			if (kind >= 0 && me is { active: true })
			{
				var hand = me.inventory[me.selectedItem];
				if (hand is { IsAir: false })
				{
					if (hand.axe > 0) fits = Main.tileAxe[kind];
					else if (hand.hammer > 0) fits = Main.tileHammer[kind];
					else fits = hand.pick > 0 && Main.tileSolid[kind] && !Main.tileAxe[kind] && !Main.tileHammer[kind];
				}
				damage = TileMineDamage(me, x, y);
			}
			// at:这份说的是哪一格(11-23 克 bug 6:/mine_tile 连发,读到的是上一格的 removed,以为这一格挖掉了)
			string B(bool v) => v ? "true" : "false";
			return $"{{\"at\":[{x},{y}],\"has_tile\":{B(kind >= 0)},\"type\":{kind},\"tool_ok\":{B(fits)},\"damage\":{damage}}}";
		}

		// 这个玩家挥出来、还挂在这一格上的挖掘伤害(原版 hitTile 缓存,60 帧不打就衰减)。
		// >0 = 工具真的在啃;宽限期过了还是 0 = 啃不动
		static int TileMineDamage(Player p, int x, int y)
		{
			const int TileHitKind = 1;   // HitTile 里 1 = 方块
			int at = p.hitTile.TryFinding(x, y, TileHitKind);
			return at >= 0 ? p.hitTile.data[at].damage : 0;
		}

		// 热键栏第一把斧头;没有 -1
		static int HotbarAxe(Player p)
		{
			for (int i = 0; i < 10; i++)
				if (p.inventory[i] is { IsAir: false } it && it.axe > 0) return i;
			return -1;
		}
	}
}
