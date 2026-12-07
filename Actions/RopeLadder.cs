using Terraria;

namespace AiTerra
{
	// 绳梯(/rope_ladder):从脚下往上挂 N 根绳。两步严格交替,交替的原因是手臂长度不是游戏规则:
	//   放 —— 人不动,光标一格格往上,手够得着的每一格都挂一根(程序一帧挪一整格光标,没必要像人那样边挪身子边放);
	//   爬 —— 按住上。在绳上这就是爬,刚挂好的绳让下一段够得着。
	// 两步都以世界事实收尾:放以"那格真有绳"为准,爬以"身子那格真的升上去了"为准,从不数帧 ——
	// 翅膀、鞋子、蜂蜜、药水一变,按帧回放就会悄悄跑偏。
	// 最后还有一段"爬到顶":放完时人还在绳顶下面好几格,够不着上面那格;爬到顶再收工并报出绳顶坐标,
	// 下一个动作直接用坐标,不用自己推。
	public static class RopeLadder
	{
		// /rope_status 的 phase 值
		const string PhIdle = "idle", PhPlace = "place", PhClimb = "climb", PhTop = "topup", PhDone = "done";

		// 爬着爬着不动了 = 卡住(头顶挡着、掉下来了、其实不在绳上)。有上限,保证这里不会挂死
		const int ClimbStallLimit = 120;
		// 爬到顶的判据:连着 30 帧没升。爬绳本来会顿一两帧,判得太短会差好几格就收工,后面 hop 跳不上平台
		const int TopStallLimit = 30;
		// 一趟最多挖几格挡路的。爬空岛(SkyClimb)要挖穿岛底,调用方按岛底厚度传
		const int DefaultMaxDigs = 8;

		static string _phase = PhIdle;
		static string _item = "";
		static int _slot = -1, _itemType;
		static int _want, _placed, _already;
		static int _cell;              // 正在往里放的那格的行
		static int _col;               // 整根绳梯钉死的列,开工时定,不跟着身子飘
		static int _top = -1;          // 这一趟确认过的最高一根绳
		static int _climbGoal;         // 身子那格要升到这一行才回去放
		static int _lastRow, _climbStall, _topStall;
		static int _settles;           // 挪到绳那一列再抓,每趟最多两次
		static int _unsticks;          // 这一趟求救次数(11-27 集成)
		static int _maxDigs = DefaultMaxDigs, _digs;
		static bool _swingPending, _digPending;   // 挥出去的那一下结果归我们读

		public static int TopWy => _top;         // -1 = 还没有
		public static int Col => _col;           // 调用方别拿自己猜的列去查绳
		public static int Placed => _placed;
		public static string Reason = "";
		// idle running done no_item blocked stuck failed stopped
		public static string Outcome = "idle";
		public static bool IsRunning => _phase is PhPlace or PhClimb or PhTop;

		// startWy / col:调用方知道从哪格起、钉哪列时给(比如场地中线);不给就是人自己那格、那列
		public static bool Start(string itemName, int n, out string why, int startWy = -1, int col = -1, int maxDigs = -1)
		{
			_maxDigs = maxDigs <= 0 ? DefaultMaxDigs : maxDigs;
			Player me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;
			_slot = PlaceAction.HomeInHotbar(itemName);
			if (_slot < 0)
			{
				why = "no_item";
				(Outcome, Reason) = ("no_item", itemName);
				return false;
			}

			(_item, _itemType) = (itemName, me.inventory[_slot].type);
			_want = System.Math.Max(1, n);
			_placed = _already = _digs = 0;
			_top = -1;
			_swingPending = _digPending = false;
			(Outcome, Reason) = ("running", "");
			_phase = PhPlace;
			// 第一根绳挂在人自己那格:绳可以和碰撞箱重叠。瞄高一格就是对着没东西可挂的空气,
			// 原版不让放,动画却照挥 —— 看着在干活,其实一根没挂
			_cell = startWy >= 0 ? startWy : ActExecutor.OriginCy(me);
			// 列在开工那一刻定死。以前每次放都重读 OriginCx,爬的时候身子飘一格,后面的绳就串到隔壁列
			_col = col >= 0 ? col : ActExecutor.OriginCx(me);
			_settles = _unsticks = 0;
			DiagLog.Write($"[rope] start {itemName} n={_want} slot={_slot} origin=({_col},{ActExecutor.OriginCy(me)})");
			PlaceNext();
			return true;
		}

		public static void Stop()
		{
			_phase = PhIdle;
			Outcome = Outcome == "running" ? "stopped" : Outcome;
			ItemUseCoordinator.Stop();
		}

		static bool Done => _placed + _already >= _want;

		// 记下 _cell 那格已经有绳,光标上移一格
		static void Mark()
		{
			_top = _cell;
			_cell--;
		}

		// 决定下一格怎么办:够不着就去爬,已经有绳就跳过,被占着就先挖,否则挥绳
		static void PlaceNext()
		{
			Player me = Main.LocalPlayer;
			for (;;)
			{
				// 够不够得着以原版的距离判定为准。够不着不是失败,是该爬了:下面挂好的绳就是上去的路
				if (!Reach.CanPlace(me, _col, _cell)) { StartClimb(); return; }
				// 只有"已经是绳"才跳过不挥。草、藤这些一碰就掉的不挡绳;把 HasTile 当占用,
				// 第一根就被悄悄跳过,上面那格没绳可挂。不预测游戏收不收,挥了再看地图
				if (!IsRope(_col, _cell)) break;
				_already++;
				Mark();
				if (Done) { StartTopUp(); return; }
			}

			if (Occupied(_col, _cell))
			{
				if (_digs < _maxDigs)
				{
					if (TryClearCell(me)) return;
				}
				else DiagLog.Write($"[rope] ({_col},{_cell}) 被 tile{Main.tile[_col, _cell].TileType} 占着,挖的次数用完了({_digs}/{_maxDigs})");
			}

			if (!HaveRope(me)) return;
			ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = _col, TargetWy = _cell, Slot = _slot, DurationTicks = 0, Strict = false });
			_swingPending = true;
		}

		// 11-07:火把、树苗、旗子这类不是草的东西占着格子,绳确实挂不进
		// (实测 (3254,302) 火把、(3260,305) 树苗、(3202,317) 旗子,90 帧一下没挥出去)。
		// 主播:挡路的只要不是挖不动/禁挖就挖掉。返回 true = 已经接手(去挖或去爬)
		static bool TryClearCell(Player me)
		{
			int pick = ClearWay.PickSlot(me);
			Item tool = pick >= 0 ? me.inventory[pick] : null;
			int power = tool != null ? tool.pick : 0;
			bool canBreak = pick >= 0 && DigTable.MineableWith(_col, _cell, power);
			if (canBreak && Reach.CanMineWith(me, _col, _cell, tool))
			{
				_digs++;
				DiagLog.Write($"[rope] ({_col},{_cell}) 被 tile{Main.tile[_col, _cell].TileType} 占着,先挖掉");
				ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = _col, TargetWy = _cell, Slot = pick, DurationTicks = 0, Strict = true });
				_digPending = true;
				return true;
			}
			// 挖得动但手不够长(放置比挖掘多算一项 blockRange,放得到不等于挖得到):先顺着下面的绳爬上去。
			// 11-07 地下中线一口气放了 31 格,第 32 格是石头,没挖就挥绳 → occupied → 整趟失败
			if (canBreak && _top >= 0) { StartClimb(); return true; }
			bool reachable = pick >= 0 && Reach.CanMineWith(me, _col, _cell, tool);
			DiagLog.Write($"[rope] ({_col},{_cell}) 被 tile{Main.tile[_col, _cell].TileType} 占着但没挖:镐槽{pick} 镐力{power} 挖得动={canBreak} 够得着={reachable} 绳顶{_top}");
			return false;
		}

		// 挥之前确认手上还是这种绳(11-22 大师第一天克 bug 12:宝石树场挂中线绳 10/17 用完,空手照挥,
		// out_of_reach 被当成"该爬了",爬放来回转一直 running)。这堆空了先换同名的另一堆
		// (11-22 空岛:200 根在另一格,48 根那堆用完就卡住);都没了就 failed,原因写成"缺 绳xN",
		// TaskWatcher 推 task_done 后 Supply.OnTaskDone 照这句自动跟队友要
		static bool HaveRope(Player me)
		{
			if (IsOurs(_slot >= 0 && _slot < me.inventory.Length ? me.inventory[_slot] : null, needStack: true)) return true;
			int other = PlaceAction.HomeInHotbar(_item);
			if (other >= 0 && IsOurs(me.inventory[other], needStack: false))
			{
				DiagLog.Write($"[rope] 第 {_slot} 格的 {_item} 用完了,换同名的另一堆(第 {other} 格,{me.inventory[other].stack} 根)");
				_slot = other;
				return true;
			}
			int left = System.Math.Max(1, _want - _placed - _already);
			string name = _itemType > 0 ? Lang.GetItemNameValue(_itemType) : _item;
			Reason = $"缺 {name}x{left}(放了 {_placed}/{_want},绳顶 {_top} 行)";
			Finish("failed");
			return false;
		}

		static bool IsOurs(Item it, bool needStack)
			=> it != null && !it.IsAir && (!needStack || it.stack > 0) && it.type == _itemType;

		// 挂不进绳的占用:有方块、不是绳、也不是 tileCut(草藤之类原版挂绳时自己会顶掉)
		static bool Occupied(int x, int y)
		{
			int kind = TypeAt(x, y);
			return kind >= 0 && !Main.tileRope[kind] && !Main.tileCut[kind];
		}

		// 那格的方块种类;出图或空格 -1
		static int TypeAt(int x, int y)
		{
			if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return -1;
			Tile here = Main.tile[x, y];
			return here.HasTile ? here.TileType : -1;
		}

		static void StartTopUp()
		{
			_lastRow = ActExecutor.OriginCy(Main.LocalPlayer);
			_topStall = 0;
			_phase = PhTop;
		}

		// 一次只要求升一格:每升一格就重新问一遍真实的够不够得着,不假设手有多长
		static void StartClimb()
		{
			int row = ActExecutor.OriginCy(Main.LocalPlayer);
			_climbGoal = row - 1;
			_lastRow = row;
			_climbStall = 0;
			_phase = PhClimb;
		}

		public static void Tick()
		{
			Player me = Main.LocalPlayer;
			if (!IsRunning) return;
			if (me?.active != true)
			{
				Finish("stuck");
				Reason = "no_player";   // 先收工后写原因:收工日志里留的是上一条原因
				return;
			}
			switch (_phase)
			{
				case PhPlace: AfterSwing(); break;
				case PhTop: ClimbToTop(me); break;
				default: Climb(me); break;
			}
		}

		// 放:等这一下挥完再看结果
		static void AfterSwing()
		{
			if (ItemUseCoordinator.IsActive) return;
			if (_digPending)
			{
				// 挖完回去重看那格;没挖掉的话次数用完后照样挥绳,如实报 occupied
				_digPending = false;
				DiagLog.Write($"[rope] 挖占格 {ItemUseCoordinator.Outcome} {ItemUseCoordinator.Reason}");
				PlaceNext();
				return;
			}
			if (!_swingPending) return;   // 没有我们发出去的那一下,别拿旧结果下结论
			_swingPending = false;

			string verdict = ItemUseCoordinator.Outcome;
			// 地图说了算:那格有绳就是成了,不管协调器怎么判。
			// 查的是钉死的列不是身子的列 —— 放完一根人飘一格,按身子查看不见刚放的绳,报 blocked,
			// 调用方换列重起,绳梯就分成两列(2026-10-29 天路:2099 一根、2100 一整根)
			if (IsRope(_col, _cell))
			{
				if (verdict == "already_there") _already++;
				else _placed++;
				Mark();
				if (Done) StartTopUp();
				else PlaceNext();
				return;
			}
			// 手不够长是"该爬了",不是错误
			string why = ItemUseCoordinator.Reason;
			if (verdict == "no_swing" && why == "out_of_reach") { StartClimb(); return; }
			Reason = why.Length > 0 ? why : verdict;
			Finish("blocked");
		}

		static void ClimbToTop(Player me)
		{
			me.controlUp = true;
			int row = ActExecutor.OriginCy(me);
			if (row != _lastRow) { _lastRow = row; _topStall = 0; return; }
			if (++_topStall >= TopStallLimit) Finish("done");
		}

		static void Climb(Player me)
		{
			if (SettleAt.IsRunning) return;
			// 站在地上但身子中心不在绳那一列:原版按中心列认绳,按上抓不到。先挪过去,不干等 2 秒
			// (11-08 直播战斗平台1:人中心偏绳右边 0.85px,卡了 20 多秒)
			if (!me.pulley && me.velocity.Y == 0f && Predicates.PillarCol(me) != _col && _settles < 2)
			{
				SettleOnto("人站在列 " + Predicates.PillarCol(me) + ",不在绳那一列 " + _col + ",先挪过去再抓");
				return;
			}
			// 在绳上按上就是爬;判据是身子那格真的升了,快慢、蜂蜜减速都一样对
			me.controlUp = true;
			int row = ActExecutor.OriginCy(me);
			if (row != _lastRow) { _lastRow = row; _climbStall = 0; }
			else if (++_climbStall >= ClimbStallLimit) { ClimbStalled(me); return; }
			if (row <= _climbGoal)
			{
				_phase = PhPlace;
				PlaceNext();
			}
		}

		static void SettleOnto(string what)
		{
			_settles++;
			_climbStall = 0;
			SettleAt.Start(_col, out _);
			DiagLog.Write($"[rope] {what}(第 {_settles} 次)");
		}

		static void ClimbStalled(Player me)
		{
			bool hanging = OnRope(me);
			if (!hanging && _settles < 2)
			{
				SettleOnto($"爬不动、人不在绳上,先挪到绳那一列 {_col} 再抓");
				return;
			}
			Reason = hanging ? "climb_blocked" : "not_on_rope";
			// 一根没挂上、人也不在绳上(11-27 集成新问题 2:联机战斗平台1 起手时人在半空 ——
			// 撒旦刚打完还在飞/被怪带着 —— 第一根挂不上,按"够不着就爬"进了爬,爬不动求救再爬,永远 running)。
			// 第一根都没成,爬没有意义:报原因收工,让调用方站稳了再发
			if (_placed + _already == 0 && !hanging)
			{
				Reason = $"first_rope_failed: 第一根绳没放上(人在 ({ActExecutor.OriginCx(me)},{ActExecutor.OriginCy(me)}),绳那一列 {_col} 行 {_cell};"
					+ (me.velocity.Y != 0f ? "人在空中," : "") + "原版要那格上面或下面有方块/绳才挂得住)。站稳在地上、头顶或脚下有东西挂的地方再发";
				Finish("blocked");
				return;
			}
			// 同一现场求救几次还爬不动就收工,不无限救
			if (++_unsticks > 3) { Reason += $"(救了 {_unsticks - 1} 次还是爬不动)"; Finish("stuck"); return; }
			// 在绳上爬不动 = 头顶挡着(挖);不在绳上 = 够不着绳(靠过去)。
			// 靠过去的目标列写绳那一列,不是人的列:11-08 战斗平台1 按人的列去靠,挪到平台外面卡了 20 多秒
			Blocker ask = hanging
				? new Blocker(BlockKind.Terrain, ActExecutor.OriginCx(me), ActExecutor.OriginCy(me) - 3, "头顶挡着")
				: new Blocker(BlockKind.OutOfReach, _col, _climbGoal, "不在绳上");
			if (!Unstick.Handle("rope", ask)) Finish("stuck");
			else _climbStall = 0;
		}

		static void Finish(string outcome)
		{
			_phase = PhDone;
			Outcome = outcome;
			DiagLog.Write($"[rope] {outcome} placed={_placed} already={_already}/{_want} reason={Reason}");
		}

		static bool IsRope(int x, int y)
		{
			int kind = TypeAt(x, y);
			return kind >= 0 && Main.tileRope[kind];
		}

		// 身子那格或脚下那格是绳
		static bool OnRope(Player me)
		{
			int col = ActExecutor.OriginCx(me), row = ActExecutor.OriginCy(me);
			return IsRope(col, row) || IsRope(col, row + 1);
		}

		public static string StatusJson()
		{
			var sb = MotionJson.Head(Outcome, IsRunning)
				.Str("phase", _phase).Str("item", _item)
				.Num("placed", _placed).Num("already_there", _already).Num("wanted", _want)
				.Str("reason", Reason)
				.Cell("target_cell", _col, _cell);
			// top/above_top 是后面墙、地板、家具的锚点,必须报绳梯真正所在的列;
			// 报身子的列的话飘一格整座房子就盖到隔壁去了
			if (_top >= 0) sb.Cell("top", _col, _top).Cell("above_top", _col, _top - 1);
			return MotionJson.Body(sb, Main.LocalPlayer, "on_rope", OnRope);
		}
	}
}
