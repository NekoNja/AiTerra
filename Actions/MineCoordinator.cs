using System.Collections.Generic;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	public enum MineDir { Left, Right, Down, Up }

	public class MineRequest
	{
		// Start:开挖时人站的格,和 Target 一起围出允许活动的框。
		// Target:规划器给的落脚格,人站到这里(横向是走到这一列)就算挖通
		public int StartWx, StartWy, TargetWx, TargetWy;
		public MineDir Dir;
		// 下面两个是平整(Excavate 沿目标层横推)用的,寻路不传:
		//   Extra   计划要挖的格。身体窗口挖空后,脚下几列和前方一列里手够得着的也停下来挖掉,
		//           比人高的山头一趟削到手够得着的高度,不留悬顶(方块不会自己掉)
		//   Protect 不许挖的格(人造方块)。挡在身体窗口里就停,不从房子里穿过去
		public System.Func<int, int, bool> Protect;
		public List<(int wx, int wy)> Extra;
		// 规划器列出的要挖的格。横向:实时身体窗口滑过了障碍(比如斜坡半砖把人抬高一格)时拿它兜底;
		// 向下:只挖这里面的格(规划器只对这些格查过落差)
		public List<(int wx, int wy)> MineTiles;
	}

	// /mine 和寻路挖掘步的执行器:每帧(StateSnapshotPlayer 控制链)按身体当前所在格扫要挖的格,瞄准挥镐,挖通或出问题就收工。
	public class MineCoordinator : ModSystem
	{
		static volatile MineRequest _active;

		// 收工的原因必须说清楚:以前五个出口都是静默清空,调用方只看得到 IsActive 变 false,
		// 分不清"挖通了"和"够不着放弃了",agent 宁可拿 use_item 一格格怼也不用 /mine。
		// running done out_of_box stalled no_tiles unbreakable out_of_reach no_pickaxe stopped protected off_plan use_mine_tile
		public static string Outcome = "idle", Reason = "";
		public static bool IsActive => _active != null;
		// 这一趟挖掉了几格
		public static int MinedCount;

		// 连续这么多帧扫不出要挖的格就认输。横向有"走在已挖通的隧道里"这种正常的空帧,所以给足余量
		const int NoTargetLimit = 90;
		// 还有石头要挖、但这么多帧(约 10 秒)一格没少 = 挖不动/够不着目标
		const int NoProgressLimit = 600;
		// 起点↔目标框外留的余量(格)
		const int BoxSlack = 2;

		static int _noTargetFrames, _noProgressFrames;
		// 上一帧数到的剩余格数;MaxValue = 这一趟还没数过
		static int _prevLeft = int.MaxValue;

		public static void Start(MineRequest r)
		{
			// 先挂上请求再清计数、最后改 Outcome:和以前同一个先后,轮询方看到的组合不变
			_active = r;
			_noTargetFrames = _noProgressFrames = 0;
			_prevLeft = int.MaxValue;
			(Outcome, Reason, MinedCount) = ("running", "", 0);
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			_active = null;
		}

		// 每个出口都报自己是谁;除了 done 都带上卡在哪。
		// 先写结果再清 _active:轮询方一看到 IsActive 变 false,读到的就已经是最终结果
		static void Finish(string outcome, string why = "")
		{
			(Outcome, Reason) = (outcome, why);
			_active = null;
		}

		public static string StatusJson()
		{
			var req = _active;
			string why = Reason.Replace("\\", "\\\\").Replace("\"", "\\\"");
			var json = new System.Text.StringBuilder(96);
			json.Append($"{{\"outcome\":\"{Outcome}\"");
			json.Append($",\"running\":{(_active != null ? "true" : "false")}");
			json.Append($",\"mined\":{MinedCount}");
			json.Append($",\"reason\":\"{why}\"");
			if (req != null) json.Append($",\"target\":[{req.TargetWx},{req.TargetWy}]");
			return json.Append('}').ToString();
		}

		// 要挖的格:实心块,斜坡/半砖也算(和 StateSpacePlanner.DigSolid 同口径),它们会托住或挡住身体;
		// 平台(solidTop)是穿过去的,不挖。生命水晶 tileSolid=false、IsWall 认不出,但它是要挖的目标,单独算
		static bool DigSolid(int x, int y)
		{
			if ((uint)x >= (uint)Main.maxTilesX || (uint)y >= (uint)Main.maxTilesY) return false;
			var cell = Main.tile[x, y];
			bool lifeCrystal = cell.HasTile && cell.TileType == Terraria.ID.TileID.Heart;
			return lifeCrystal || Predicates.IsWall(x, y);
		}

		// 身体此刻占的格,每帧现算:不能用规划时的绝对坐标(落点偏一点,挖的格就跑到头顶上去了)。
		// 20px 宽 = 两列,42px 高 = 三行
		readonly struct Body
		{
			public readonly int Left, Right, Head, Foot, MidCol, FeetRow;
			public Body(Player p)
			{
				Left = (int)(p.position.X / 16f);
				Right = (int)((p.position.X + p.width - 1) / 16f);
				Head = (int)(p.position.Y / 16f);
				Foot = (int)((p.position.Y + p.height - 1) / 16f);
				MidCol = (int)(p.Center.X / 16f);
				FeetRow = (int)((p.position.Y + p.height) / 16f) - 1;
			}
		}

		// 这一帧扫出来的:第一格目标、还剩几格、是否挖通
		struct Pick
		{
			public int X, Y, Left;
			public bool Done;
			public bool Has => X != int.MinValue;
			public void Count(int x, int y)
			{
				Left++;
				if (!Has) { X = x; Y = y; }
			}
		}

		static Pick NewPick() => new Pick { X = int.MinValue, Y = int.MinValue };

		public static void ApplyControls()
		{
			if (_active is not { } req) return;
			if (Main.LocalPlayer is not { active: true } p) { Finish("stopped", "no_player"); return; }

			int pickSlot = ClearWay.PickSlot(p);
			if (pickSlot < 0) { Finish("no_pickaxe", "背包前十格没有镐"); return; }

			var body = new Body(p);

			// 安全框:挖掘只在起点↔目标的矩形(加余量)里有效。人被挤出去了说明执行已经偏离规划,
			// 停下交给闭环重规划,别对着眼前随便什么东西挖
			int bx0 = System.Math.Min(req.StartWx, req.TargetWx) - BoxSlack, bx1 = System.Math.Max(req.StartWx, req.TargetWx) + BoxSlack;
			int by0 = System.Math.Min(req.StartWy, req.TargetWy) - BoxSlack, by1 = System.Math.Max(req.StartWy, req.TargetWy) + BoxSlack;
			bool inBox = body.MidCol >= bx0 && body.MidCol <= bx1 && body.FeetRow >= by0 && body.FeetRow <= by1;
			if (!inBox)
			{
				DiagLog.Write($"[mine] out of box dir={req.Dir} p=({body.MidCol},{body.FeetRow}) box=[{bx0}..{bx1},{by0}..{by1}] → stop");
				Finish("out_of_box", $"人走出了起点到目标的范围,在({body.MidCol},{body.FeetRow})");
				return;
			}

			var pick = NewPick();
			bool goOn = req.Dir switch
			{
				MineDir.Left or MineDir.Right => ScanSideways(p, req, body, ref pick),
				MineDir.Down => ScanDown(p, req, body, ref pick),
				MineDir.Up => ScanUp(p, body, ref pick),
				_ => true,
			};
			if (!goOn) return;
			if (pick.Done) { Finish("done"); return; }

			int left = pick.Left;
			// 剩余格数变少 = 这一帧真挖掉了;用它累计比事后数背包准(掉落物可能还没进包)
			if (_prevLeft != int.MaxValue && left < _prevLeft) MinedCount += _prevLeft - left;
			// 只在"有石头、且没变少"时算卡住;left==0 是在挖通的隧道里往目标走,不是卡
			bool progressing = left == 0 || left < _prevLeft;
			_noProgressFrames = progressing ? 0 : _noProgressFrames + 1;
			_prevLeft = left;
			if (_noProgressFrames > NoProgressLimit)
			{
				DiagLog.Write($"[mine] stalled {NoProgressLimit}f dir={req.Dir} target=({req.TargetWx},{req.TargetWy}) → stop");
				Finish("stalled", $"挖了{NoProgressLimit}帧一格没掉,多半镐不够硬");
				return;
			}

			// 扫不出要挖的格。以前这里静默 return 又不清 _active:left==0 让卡住计数一直归零,看门狗永不触发,
			// _active 一直挂着,TickSteps 的 busy 门把后面每一轮都挡在 "start n=1",人不动、也没日志,
			// 只能等 sentinel 判 H 平线放弃整段(现场:(1461,230) 要挖 (1460,230),派发后 14 轮全停在 start n=1)。
			// 横向有合法的空帧,所以不是一空就停,连续空够久才交回上层重规划
			if (!pick.Has)
			{
				_noTargetFrames++;
				if (_noTargetFrames <= NoTargetLimit) return;
				DiagLog.Write($"[mine] 连着{NoTargetLimit}帧扫不出要挖的格 dir={req.Dir} target=({req.TargetWx},{req.TargetWy}) 人=({body.MidCol},{body.FeetRow}) → stop");
				Finish("no_tiles", $"这个方向扫不出要挖的格,人在({body.MidCol},{body.FeetRow})");
				_noTargetFrames = 0;
				return;
			}
			_noTargetFrames = 0;

			int tx = pick.X, ty = pick.Y;
			// 目标格上面压着东西(箱子、树…)原版不让破坏,挥多久都没用,立刻停让重规划绕开。
			// 12-02 bug 8:1.4.5 的不可破坏墙(双地牢封锁墙)前面的格也不许破坏;Port145 那条规则关掉时 CanKillTile 是真的,这里照样停
			bool sealedWall = UnbreakableWall.At(tx, ty);
			if (sealedWall || !WorldGen.CanKillTile(tx, ty))
			{
				DiagLog.Write($"[mine] unbreakable ({tx},{ty}) dir={req.Dir}{(sealedWall ? " 不可破坏墙" : "")} → stop");
				Finish("unbreakable", sealedWall
					? UnbreakableWall.Why(tx, ty) + ",换镐没用"
					: $"({tx},{ty}) 上面压着东西,原版不许破坏,换镐没用");
				return;
			}

			// 够不着就别空挥:原版够不着时根本不破坏方块,以前只管瞄准按键,挥满 600 帧一格没掉,
			// 上层重选又选中同一条边,死循环(现场:人在 (1118,829) 对着 (1117,831) 挥了 600 帧)。
			// 尺子用 Reach.CanMine(原版挖掘那一份),别另编。也不临时伸长手臂:LongArm 改的是全局 tileRangeX,
			// 别的模块(WofPrep 捅向导)可能正长期开着,这里一还就把人家的提前收了
			if (!Reach.CanMine(p, tx, ty))
			{
				int ox = ActExecutor.OriginCx(p), oy = ActExecutor.OriginCy(p);
				DiagLog.Write($"[mine] 够不着 ({tx},{ty}) dir={req.Dir} 人=({ox},{oy}) → stop");
				Finish("out_of_reach", $"够不着({tx},{ty}),人在({ox},{oy})");
				return;
			}

			Cursor.AimTile(tx, ty);
			p.selectedItem = pickSlot;
			if (p.itemTime == 0) p.controlUseItem = true;
		}

		// 横向:看身体前方那一列。返回 false = 已经收工(Finish 过)
		static bool ScanSideways(Player p, MineRequest req, in Body body, ref Pick pick)
		{
			int sign = req.Dir == MineDir.Right ? 1 : -1;
			int front = sign > 0 ? body.Right + 1 : body.Left - 1;
			// 行范围:身体三行,再往下延到目标行。出口处的斜坡/半砖会把人抬高一格,障碍滑出身体窗口
			// 但它仍在目标行或以下,所以要包含到 TargetWy;上下各封顶,防异常大的落差
			int top = System.Math.Max(body.Foot - 4, System.Math.Min(body.Foot - 2, req.TargetWy));
			int bottom = System.Math.Min(body.Foot + 2, System.Math.Max(body.Foot, req.TargetWy));
			for (int y = bottom; y >= top; y--)
			{
				if (!DigSolid(front, y)) continue;
				if (req.Protect?.Invoke(front, y) == true)
				{
					DiagLog.Write($"[mine] ({front},{y}) 是人造方块,不挖 → stop");
					Finish("protected", $"({front},{y}) 是人造方块,不挖");
					return false;
				}
				pick.Count(front, y);
			}

			// 兜底:实时窗口空了但规划里还有前方没挖的格,瞄它(人被斜坡抬起后障碍滑出窗口的情况)
			if (pick.Left == 0 && req.MineTiles != null)
				foreach (var (mx, my) in req.MineTiles)
				{
					bool ahead = sign > 0 ? mx >= body.MidCol : mx <= body.MidCol;
					if (ahead && DigSolid(mx, my)) { pick.Count(mx, my); break; }
				}

			// 平整:身体窗口挖空了,脚下这几列 + 前方一列里计划要挖、手够得着的格一起挖掉,挖的时候站住不走。
			// 身后的不管(走远了够不着),留给 Excavate 逐格收尾
			bool standStill = false;
			if (pick.Left == 0 && req.Extra != null)
			{
				int c0 = System.Math.Min(body.Left, front), c1 = System.Math.Max(body.Right, front);
				foreach (var (ex, ey) in req.Extra)
				{
					if (ex < c0 || ex > c1) continue;
					if (DigSolid(ex, ey) && Reach.CanMine(p, ex, ey) && req.Protect?.Invoke(ex, ey) != true)
						pick.Count(ex, ey);
				}
				standStill = pick.Left > 0;
			}
			if (!standStill)
			{
				if (sign > 0) p.controlRight = true;
				else p.controlLeft = true;
			}

			// 挖通 = 走到或越过目标列,而且窗口里没东西了。
			// 不要求脚正好在 TargetWy:出口斜坡把人抬高一格,那样永远等不到。
			// 也不能只看越线:斜坡半砖让身体挤进目标列几个像素,还没挖就"越线",一格没挖就报 done,
			// 重规划每 2 帧又选同一步((1502,588) 头顶斜坡循环)。真挖不通的由步骤看门狗兜
			bool crossed = sign > 0 ? body.MidCol >= req.TargetWx : body.MidCol <= req.TargetWx;
			pick.Done = crossed && pick.Left == 0;
			return true;
		}

		// 向下:只挖规划器查过落差的那几格。以前每帧按身体压着的两行重扫,人一挪一沉就挖到计划外,
		// 而落点检查只对计划里的格做过。计划里的格一格都不在身体底下 = 人不在规划的位置,停,交回重规划
		static bool ScanDown(Player p, MineRequest req, in Body body, ref Pick pick)
		{
			var plan = req.MineTiles;
			bool planned = plan != null && plan.Count > 0;
			bool underPlan = false;
			// 从脚那一行开始(不是脚下一行):站在斜坡/半砖上时托着人的那格就在脚这一行,
			// 跳过它会去挖斜坡下面那格,人永远沉不下去;站在整块上时脚这一行是空气,DigSolid 为假,无害
			for (int row = body.Foot; row <= body.Foot + 1; row++)
				for (int x = body.Left; x <= body.Right; x++)
				{
					if (planned)
					{
						if (!plan.Contains((x, row))) continue;
						underPlan = true;
					}
					if (DigSolid(x, row)) pick.Count(x, row);
				}

			if (planned && !underPlan && pick.Left == 0 && body.FeetRow < req.TargetWy)
			{
				bool planLeft = false;
				foreach (var (mx, my) in plan)
					if (DigSolid(mx, my)) { planLeft = true; break; }
				if (planLeft)
				{
					DiagLog.Write($"[mine] 人不在规划的挖点上 body cols[{body.Left}..{body.Right}] feet={body.FeetRow},计划 {string.Join(",", plan)} → stop");
					Finish("off_plan", $"身体底下没有计划要挖的格,人在({body.MidCol},{body.FeetRow})");
					return false;
				}
			}
			CenterInShaft(p, body.Left, body.Right);
			// 按下 = 穿平台。脚下平台底下是深坑时 FallGuard 会把它撤掉(1030_022159 就是这一下掉进 2086 的井)
			p.controlDown = true;
			pick.Done = body.FeetRow >= req.TargetWy;   // 沉到(或沉过)落脚格
			return true;
		}

		// 向上:一次清掉头顶两行,让后面的垫柱子步能升两格
		static bool ScanUp(Player p, in Body body, ref Pick pick)
		{
			for (int dy = 1; dy <= 2; dy++)
				for (int x = body.Left; x <= body.Right; x++)
					if (DigSolid(x, body.Head - dy)) pick.Count(x, body.Head - dy);
			CenterInShaft(p, body.Left, body.Right);
			pick.Done = pick.Left == 0;   // 头顶清空了,交给垫柱子
			return true;
		}

		// 对准两列竖井的正中(±2px),别贴着边停:贴边会留一条亚像素的沿,20px 的身子还被它托着,
		// 人掉不下去,更深的格就出了挖掘距离
		static void CenterInShaft(Player p, int leftC, int rightC)
		{
			// 两列中线的像素 x 减半个身宽 = 身体左缘该在的位置(都是 16 的整倍数和整数,浮点算得精确)
			float mid = (leftC + rightC + 1) * 8f - p.width / 2f;
			float lo = mid - 2f, hi = mid + 2f;
			float x = p.position.X;
			if (x < lo) p.controlRight = true;
			else if (x > hi) p.controlLeft = true;
		}
	}
}
