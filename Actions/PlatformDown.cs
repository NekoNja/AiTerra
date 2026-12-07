using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 平台梯往下降:站在平台上 → 往它正下方再放一块 → 轻点一下"下"穿过去落到新平台 → 重复。
	// 整趟水平位置不变,所以只在第一步对一次列,循环里不动身子。
	// 厚砖层也这样一格一格啃:下面是砖就用物块替换直接换成平台,每一步人都站在平台上。
	public static class PlatformDown
	{
		enum Step { Off, Find, Lay, Sink, Finished }

		const int TotalLimit = 60 * 180;   // 总超时 180 秒
		const int StepLimit = 300;
		const int FindLimit = 900;         // 找落脚可能要先造平台再走过去,给得多些
		const int PastTargetSlack = 3;     // 落地本来会过冲一点,掉过目标这么多行才认账
		const int MaxSameStuck = 3;
		const int RetapEvery = 20;

		static Step _step = Step.Off;
		static string _item = "";
		static int _slot = -1;
		static int _targetWy;
		static int _col, _platY;           // 钉死的列、脚下那块平台所在行
		static int _placed, _total, _stepTicks;
		static bool _tapped;
		// 同一处连续求救次数(11-22 大师第一天 bug 4:竖井口被土封住,每 300 帧求救一次,
		// Unstick 每次都说"靠近中",任务永不结束、寻路卡在 queued,主播说"天亮了你没动")
		static int _sameStuck;
		static Blocker _lastStuck;

		public static int Placed => _placed;
		public static string Reason = "";
		public static string Outcome = "idle";
		public static bool IsRunning => _step is Step.Find or Step.Lay or Step.Sink;

		public static bool Start(string itemName, int targetWy, out string why)
		{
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
			(_item, _targetWy) = (itemName, targetWy);
			_placed = _total = _stepTicks = _sameStuck = 0;
			_tapped = false;
			_col = _platY = int.MinValue;
			(Outcome, Reason) = ("running", "");
			var (lo, hi) = Predicates.BodyCols(me);
			DiagLog.Write($"[platdown] START feet={ActExecutor.OriginCy(me)} cols={lo}..{hi} → 目标{_targetWy}");
			_step = Step.Find;
			return true;
		}

		public static void Stop()
		{
			_step = Step.Off;
			Outcome = Outcome == "running" ? "stopped" : Outcome;
		}

		// 平台(19)在原版里 tileSolid 和 tileSolidTop 都是 true(Main.cs:7752)。
		// 以前多加了 !tileSolid,结果每块平台都不认,找落脚永远超时
		static bool IsPlat(int x, int y) => Predicates.InBounds(x, y) && Predicates.IsPlatform(x, y);

		// 挡着沉不下去的:实心但不是平台
		static bool Blocks(int x, int y) => !IsPlat(x, y) && Predicates.IsSolid(x, y);

		static string Describe(int x, int y)
			=> IsPlat(x, y) ? "平台" : Predicates.IsSolid(x, y) ? "砖" : Predicates.IsLava(x, y) ? "岩浆" : "空";

		static bool HandFree => !PlaceAction.IsRunning && !ItemUseCoordinator.IsActive;

		public static void Tick()
		{
			Player me = Main.LocalPlayer;
			if (!IsRunning) return;
			if (me?.active != true) { End("stuck", "no_player"); return; }
			// 总超时直接认输,不求救(11-22 大师第一天 bug 4:求救时 Unstick 看见 platdown 在跑就当"还在救",
			// 总超时也走求救的话 180 秒到了照样无限重来,只能 /halt)
			if (++_total > TotalLimit) { End("failed", $"总超时 180 秒(降了 {_placed} 格,最后:{Reason})"); return; }

			// 物块替换必须开着:关着时对砖用平台是"放不下",开着才是"换掉"
			if (!me.TileReplacementEnabled) me.builderAccStatus[10] = 0;
			(int bl, int br) = Predicates.BodyCols(me);
			int feet = ActExecutor.OriginCy(me);

			if (_step == Step.Find) FindFooting(me, feet, bl, br);
			else if (_step == Step.Lay) LayBelow(me, bl, br);
			else SinkOne(me, feet, bl, br);
		}

		// 第一步:身子压住的列里找脚下是平台的那列,找到就把列和行钉死
		static void FindFooting(Player me, int feet, int bl, int br)
		{
			int under = feet + 1;
			// 每 30 帧把脚下逐列报一次(只报首尾两列时,人跨三列中间真正踩着的那列正好漏掉)
			if (_total % 30 == 1)
			{
				string row = string.Concat(Enumerable.Range(bl, br - bl + 1).Select(x =>
					$"{x}={(IsPlat(x, under) ? "平台" : Predicates.IsSolid(x, under) ? "砖" : "空")} "));
				DiagLog.Write($"[platdown] 找平台中 f={_total} feet={feet} vy={me.velocity.Y:0.##} 脚下 {row}");
			}
			float vy = me.velocity.Y;
			if (++_stepTicks > FindLimit)
			{
				// 脚下有砖 = 地形;没有 = 要的是"站上去"(NotStanding),不是手够得着 ——
				// 报 OutOfReach 会走 Mode.Reach,手一够到就算到了,人还悬着
				bool brickUnder = Predicates.IsWall(bl, under);
				var why = new Blocker(brickUnder ? BlockKind.Terrain : BlockKind.NotStanding, bl,
					brickUnder ? under : feet, brickUnder ? "脚下被占" : "站不住");
				Stuck(why, $"站位超时 vy={vy:0.##} 身子{bl}..{br} 脚下行{under}");
				return;
			}
			// 掉过目标行就别等了:悬空时一直等落地,人一路穿过目标 40 行一句话不报
			if (feet > PastTargetSlack + _targetWy)
			{
				int at = _col != int.MinValue ? _col : bl;
				Stuck(new Blocker(BlockKind.OutOfReach, at, _targetWy, "掉过头了"),
					$"自由落体掉过目标行:现在{feet} 目标{_targetWy} vy={vy:0.##}");
				return;
			}
			if (vy != 0f) return;

			// 每一列都不能是砖(砖挡着沉不下去),不是"找到一列平台就开工":
			// 平台取最左那列,砖取最右那列
			int platCol = int.MinValue, brickCol = int.MinValue;
			for (int x = br; x >= bl; x--)
			{
				if (IsPlat(x, under)) platCol = x;
				else if (brickCol == int.MinValue && Predicates.IsSolid(x, under)) brickCol = x;
			}
			if (platCol != int.MinValue && brickCol == int.MinValue)
			{
				_col = platCol;
				_platY = under;
				DiagLog.Write($"[platdown] 站位 col={_col} 平台在({_col},{_platY}) 身子{bl}..{br}");
				Go(Step.Lay);
				return;
			}
			if (!HandFree) return;
			// 脚下全是砖(从主道下来常这样)就替换最左那格;有平台但旁边列有砖顶着,就替换那块砖。
			// 替换没有"挖掉再放"那一帧的空窗,人原地就站到平台上,也不用绕路走位
			int swap = platCol == int.MinValue ? bl : brickCol;
			SwapCell(me, swap, under);
			DiagLog.Write(platCol == int.MinValue
				? $"[platdown] 脚下全砖 → 替换({bl},{under})成平台"
				: $"[platdown] 砖{brickCol}挡着 → 替换成平台");
		}

		// 第二步:往脚下那块平台的下一格放。只办挡路的(砖必须换成平台才沉得下去),
		// 空的只铺站着的那一列 —— 多铺一格会变成下一步卡身子的东西,转头还得 unstick 挖掉
		static void LayBelow(Player me, int bl, int br)
		{
			int row = _platY + 1;
			if (++_stepTicks > StepLimit)
			{
				Stuck(new Blocker(BlockKind.Terrain, _col, row, "放不出来"), $"放不出来 ({_col},{row})");
				return;
			}
			int need = FirstBlocking(bl, br, row);
			if (need == int.MinValue && !IsPlat(_col, row)) need = _col;
			if (need == int.MinValue)
			{
				DiagLog.Write($"[platdown] 放好 列{_col} 行{row}(身子{bl}..{br})");
				_tapped = false;
				Go(Step.Sink);
				return;
			}
			// 下面是岩浆:平台梯到头,直接 stuck 让调用方换路。以前报 NoFooting 求救,
			// Unstick 看见 platdown 在跑就说"造落脚点中"等它 —— 等的就是自己,两边互等(1104 地狱 (3447,1650))
			if (!Predicates.IsSolid(need, row) && Predicates.IsLava(need, row))
			{
				End("stuck", $"下面是岩浆 ({need},{row})");
				return;
			}
			if (HandFree) SwapCell(me, need, row);
		}

		static int FirstBlocking(int bl, int br, int row)
		{
			for (int c = bl; c <= br; c++)
				if (Blocks(c, row)) return c;
			return int.MinValue;
		}

		// 第三步:点一下"下"。按住会一路穿到底(以前掉 12 格就是这么来的),所以是隔一阵重点,不是按住
		static void SinkOne(Player me, int feet, int bl, int br)
		{
			if (++_stepTicks > StepLimit) { SinkTimedOut(me, feet, bl, br); return; }
			// 那一帧被原版忽略的话只点一次就得白等满 300 帧,所以每 20 帧补点一次。
			// FallGuard 按"按住穿到底"估落差,这里只点一帧,接人的是刚核过的那块平台:先告诉它放心
			if (!_tapped || _stepTicks % RetapEvery == 0)
			{
				me.controlDown = true;
				FallGuard.Trust();
				_tapped = true;
				return;
			}
			// 落稳了才记账:下落途中脚的行也在变,那时记就把没踩住的位置当成新起点
			if (me.velocity.Y != 0f || feet + 1 <= _platY) return;
			_platY = feet + 1;
			_placed++;
			_sameStuck = 0;
			DiagLog.Write($"[platdown] 降1格 → 现在踩({_col},{_platY}) 第{_placed}格 vy={me.velocity.Y:0.##}");
			if (_platY - 1 >= _targetWy) { End("done", ""); return; }
			Go(Step.Lay);
		}

		static void SinkTimedOut(Player me, int feet, int bl, int br)
		{
			// 判据必须和 LayBelow 一模一样,否则两步互相踢皮球:这边说"没铺回去补",那边说"空的不用铺"
			int brick = FirstBlocking(bl, br, _platY + 1);
			if (brick != int.MinValue)
			{
				DiagLog.Write($"[platdown] 穿不下去,列{brick}行{_platY + 1}还有砖 → 回去换");
				Go(Step.Lay);
				return;
			}
			// 把身子 3 行 + 脚下两行逐格摊开写进原因,别再猜是哪格顶着
			var dump = new StringBuilder();
			for (int c = bl; c <= br; c++)
				for (int y = feet - 2; y <= _platY + 1; y++)
					dump.Append($"({c},{y})=").Append(Describe(c, y)).Append(' ');
			// 身体自己那 3 行里卡着平台或砖时点"下"穿不过去(原版只让人穿完全在脚底下的)。找出那格交给 Unstick 拆
			var hit = new Blocker(BlockKind.OutOfReach, _col, _platY, "穿不下去");
			var inBody = FirstInBody(bl, br, feet);
			if (inBody.HasValue) hit = new Blocker(BlockKind.Terrain, inBody.Value.x, inBody.Value.y, "卡在身体里");
			Stuck(hit, $"穿不下去 站({_col},{_platY}) 身子{bl}..{br} vy={me.velocity.Y:0.##} | {dump}");
		}

		// 从左列起,每列从脚那行往上 3 行,第一格平台或砖
		static (int x, int y)? FirstInBody(int bl, int br, int feet)
		{
			for (int c = bl; c <= br; c++)
				for (int y = feet; y > feet - 3; y--)
					if (IsPlat(c, y) || Predicates.IsWall(c, y)) return (c, y);
			return null;
		}

		// 要换的格正上方压着树干:原版 CanKillTile / IsTileReplacable 规定树干下面那格不能挖也不能换
		// (11-23 空岛/钩跑会话:地表铺平台梯,有的格 90 帧报 occupied,换不掉的上面全是树干 5;
		// 先前怀疑 Port145 替换规则是测试点碰巧没树)。砍树底那节整棵倒,下一帧就能照常换
		static void SwapCell(Player me, int x, int y)
		{
			if (!HandFree) return;
			if (!TrunkOver(x, y))
			{
				// 绝对坐标放一块;放不放得上下一帧看地图
				PlaceAction.Start(_item, x, y, n: 1, stepDx: 0, stepDy: 0, absolute: true, out string _);
				return;
			}
			int axe = Unstick.BestSlot(me, 58, it => it.axe);
			if (axe < 0) { End("failed", $"({x},{y}) 上面压着树干,原版不让替换也不让挖,身上没有斧头砍不了树"); return; }
			DiagLog.Write($"[platdown] ({x},{y}) 上面压着树干 ({x},{y - 1}),原版不让换/挖,先砍树");
			ItemUseCoordinator.Start(new ItemUseRequest { Strict = true, Slot = axe, TargetWx = x, TargetWy = y - 1, DurationTicks = 0 });
		}

		static bool TrunkOver(int x, int y)
		{
			if (y < 1 || !Predicates.InBounds(x, y - 1)) return false;
			var up = Main.tile[x, y - 1];
			if (!up.HasTile) return false;
			bool trunk = TileID.Sets.IsATreeTrunk[up.TileType] || up.TileType == TileID.PalmTree;
			return trunk && Main.tile[x, y].TileType != up.TileType;
		}

		// 卡住只从这里出。同一处连着 MaxSameStuck 次就自己 failed;求救只清这一步的计时,
		// 总计时不清 —— 清了的话 Unstick 一直说"在救",180 秒总超时永远到不了
		static void Stuck(Blocker b, string reason)
		{
			Reason = reason;
			bool again = _sameStuck > 0 && _lastStuck.Kind == b.Kind && _lastStuck.Wx == b.Wx && _lastStuck.Wy == b.Wy;
			_sameStuck = again ? _sameStuck + 1 : 1;
			_lastStuck = b;
			if (_sameStuck >= MaxSameStuck)
			{
				Unstick.Done("platdown", b);
				End("failed", $"同一处连续 {_sameStuck} 次过不去:{reason}");
				return;
			}
			if (Unstick.Handle("platdown", b)) { _stepTicks = 0; return; }
			End("stuck", reason);
		}

		static void Go(Step s)
		{
			_step = s;
			_stepTicks = 0;
		}

		static void End(string outcome, string reason)
		{
			Outcome = outcome;
			Reason = reason;
			DiagLog.Write($"[platdown] {outcome.ToUpperInvariant()} {reason} placed={_placed} 踩({_col},{_platY})");
			_step = outcome == "done" ? Step.Finished : Step.Off;
		}
	}
}
