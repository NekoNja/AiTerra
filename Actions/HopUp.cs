using Terraria;

namespace AiTerra
{
	// 跳上去,站到正上方那层表面上。典型用法:爬到绳顶后上刚放好的平台 ——
	// 人挂在绳上,平台从下面是穿过去的,光按住跳不会停在平台上面。
	// 结束看"脚站在目标行上、竖直不动",不数跳跃帧:鞋子、翅膀、重力一变,固定帧数就错。
	public static class HopUp
	{
		const int MaxFrames = 300;
		// 行号连着这么多帧没变 = 跳不上去。一跳约 20 帧,留两跳的余量
		const int StallDig = 45;

		static bool _hopping;
		static bool _aligning;      // 先横着走到 _alignCol 再起跳
		static bool _wasFalling;    // 上一帧在往下掉:这一帧落地才是真"落地"
		static int _target;         // 要站上去的那层表面所在行
		static int _alignCol;
		static int _budget, _stall, _seenRow;

		public static int TargetCy => _target;
		// idle running done timeout stopped
		public static string Outcome = "idle";
		public static bool IsRunning => _hopping;

		// targetWy = 要落脚的表面行;col = 起跳前先对齐的列(int.MinValue = 不对齐),
		// 让人笔直升进平台那一列。一跳不够高会先落在中间某层,再蹬一次("跳两下")是正常的
		public static bool Start(int targetWy, int col, out string why)
		{
			Player me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;
			(_target, _alignCol, _aligning) = (targetWy, col, col > int.MinValue);
			_budget = _stall = 0;
			_seenRow = ActExecutor.OriginCy(me);
			_wasFalling = false;
			_hopping = true;
			Outcome = "running";
			DiagLog.Write($"[hop] start target_row={targetWy} col={col} from=({ActExecutor.OriginCx(me)},{_seenRow})");
			return true;
		}

		public static void Stop()
		{
			_hopping = false;
			Outcome = Outcome == "running" ? "stopped" : Outcome;
		}

		static void End(string how)
		{
			_hopping = false;
			Outcome = how;
		}

		public static void Tick()
		{
			Player me = Main.LocalPlayer;
			if (!_hopping) return;
			if (me?.active != true) { End("timeout"); return; }

			// 挖头顶的帧不扣预算:预算是给跳的,挖掘有 ClearWay 自己的失败判据;
			// 算进来的话挖几格就超时,人还没开始跳
			bool digging = ItemUseCoordinator.IsActive;
			if (!digging && ++_budget > MaxFrames) { End("timeout"); return; }

			int row = ActExecutor.OriginCy(me);
			if (_aligning)
			{
				int at = ActExecutor.OriginCx(me);
				if (at == _alignCol) _aligning = false;
				else if (at > _alignCol) me.controlLeft = true;
				else me.controlRight = true;
				return;
			}

			bool grounded = me.velocity.Y == 0f;
			if (grounded && row <= _target - 1)   // 自己那格在目标行正上方 = 站上去了
			{
				End("done");
				DiagLog.Write($"[hop] done at row {row} after {_budget}f");
				return;
			}

			// 落地那一帧松开跳,下一帧的 controlJump 才算新按键("跳两下")。
			// 起跳前站着不动也是 vy=0,不能当落地 —— 所以只认"上一帧在下落、这一帧着地"。
			// (泰拉 y 向下为正:上升 vy<0,下落 vy>0)
			bool landedNow = _wasFalling && grounded;
			_wasFalling = me.velocity.Y > 0f;
			// 正在挖头顶也别跳:一跳人就离开原地,镐够不着目标,挖一半又落回来
			if (digging || landedNow) return;
			me.controlJump = true;

			_stall = row != _seenRow ? 0 : _stall + 1;
			_seenRow = row;
			if (!grounded || _stall <= StallDig) return;

			// 跳不上去 = 头顶被挡,挖掉。以前只数不管,人对着天花板跳满 300 帧超时、调用方重启、再跳满,
			// 无限循环(现场 hop target_row=1041 from=(2100,1042) 连三轮停在 1042)
			_stall = 0;
			if (DigToTarget(me, row) || ClearWay.HasPick(me)) return;
			// 挖不了又没镐:当场认账,别再耗满预算
			DiagLog.Write($"[hop] 卡在{row}行,要到{_target},头顶挡着但没镐");
			End("timeout");
		}

		// 人头顶(身子 3 行之上)到目标行下面一格之间,从下往上找第一格挡路的挖
		static bool DigToTarget(Player me, int feetRow)
		{
			var (left, right) = Predicates.BodyCols(me);
			for (int y = feetRow - 3; y >= _target - 1; y--)
				for (int x = left; x <= right; x++)
				{
					if (!ClearWay.Dig(me, x, y, "挡着爬柱子")) continue;
					DiagLog.Write($"[hop] 卡在{feetRow}行上不去,挖({x},{y})");
					return true;
				}
			return false;
		}

		public static string StatusJson()
		{
			var sb = MotionJson.Head(Outcome, _hopping).Num("target_row", _target).Num("frames", _budget);
			return MotionJson.Body(sb, Main.LocalPlayer, "on_ground", pl => pl.velocity.Y == 0f);
		}
	}
}
