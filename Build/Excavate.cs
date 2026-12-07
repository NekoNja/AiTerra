using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 平整地面的执行器。照 LevelPlan 那一份计划(和 /level_preview 画的是同一份),按用户给的顺序从左往右扫(2026-10-29):
	//   1 树   每列砍最底那节树干(斧子),整棵倒
	//   2 地   每列从上往下挖目标层以上的格(镐)。最左那列挖下去 = "先挖到目标层",之后站在挖平的地上往右推:
	//          人一站上目标层(绿线),就交给 MineCoordinator 横着推到这一段的头 -- 身体三行边走边挖,
	//          手够得着的山头顺手削掉(MineRequest.Extra),碰到人造方块就停(Protect)。
	//          推不动(掉坑、出框、啃不动)就退回逐格:剩下的格照旧一格一格走过去挖
	//   3 坑   每个坑从下往上填(土块 > 石块 > 泥/黏土),一格压一格,不缺锚点
	// 只编排,不写控制帧:挖/砍/放全走 ItemUseCoordinator(按世界事实收尾:格没了/格有了),
	// 够不着先走过去 -- 先试站到目标层的落脚点(平地上 SettleAt,别处 RecedingNav Stand),不行再 RecedingNav 够到它。
	// 规矩:
	//   打架让路  Dodge 在打或 Combat 有目标 → 停掉自己起的原语、原地等;打完从当前目标接着来(不算失败次数)
	//   保护列    默认关(平整在造家之前)。protect=true 时计划整列排除人造方块那几列,
	//             要穿过保护列时导航开 PreserveTerrain(不挖不搭),免得从房子里挖过去
	//   失败上限  每个目标最多 MaxTries 次(走一趟或挥一轮各算一次),还不成就跳过、记原因,不卡住整趟
	//   坑        深过 MaxFillDepth 行的列不填(无底列也在这里被挡掉);没方块了整段停
	public static class Excavate
	{
		enum Ph { Idle, Trees, Ground, Fill, Done }
		enum Sub { None, Nav, Use, Line }

		const int MaxTries = 4;
		const int MaxFillDepth = 8;
		const int ReachRowsAbove = 6;    // 站在目标层上,头顶往上大约够得着几行(估算,真够不够由 Reach 判)
		const int StandScan = 6;         // 找落脚点最远看几列
		const int SkipLogMax = 40;       // status 里留最近这么多条跳过原因

		static Ph _ph = Ph.Idle;
		static Sub _sub = Sub.None;
		static LevelPlan.Result _plan;
		static readonly List<(int x, int y)> _trees = new(), _dig = new(), _fill = new();
		static int _i, _tries;
		static string _lastWhy = "";
		static bool _paused, _preserveSet, _preservePrev;
		static int _pauses;
		static bool _doTrees, _doDig, _doFill;
		static bool _protect;   // 保护人造方块(默认关:平整在造家之前)
		static bool _afterNav;  // 上一步是走过去,这一步不再按估算判距离,直接挥
		static readonly Dictionary<Ph, int> _ok = new(), _skipped = new();
		static readonly List<string> _skipLog = new();
		static (int x, int y) _cur = (-1, -1);
		// 沿线推:这一趟从哪一列出发;从同一列出发一格没挖成就不再从这儿推(退回逐格),免得反复起同一趟
		static int _lineFrom = int.MinValue, _lineDeadAt = int.MinValue;
		static int _lines, _lineMined;

		public static bool IsRunning => _ph == Ph.Trees || _ph == Ph.Ground || _ph == Ph.Fill;
		public static string Outcome = "idle";   // idle running done stopped no_plan
		public static string Reason = "";

		public static bool Start(int x0, int x1, int cy, int up, int down, int pct, int baseOverride,
			bool trees, bool dig, bool fill, bool protect, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { why = "no_player"; return false; }
			StopSub();
			_protect = protect;
			_plan = LevelPlan.Compute(x0, x1, cy, up, down, pct, BestPick(p).power, baseOverride, protect);
			if (_plan.BaseY < 0) { why = _plan.Why; Outcome = "no_plan"; Reason = why; return false; }
			LevelPlan.Draw(_plan, 60 * 60 * 30);

			_trees.Clear(); _dig.Clear(); _fill.Clear();
			// 树:只认【主干的根部】那一格 = 一棵树一个目标,砍它整棵倒。
			// 原来按"有树格的列"每列一个目标、砍这列最底那格,而树的枝杈和根是长在主干左右两列的树格:
			// 枝那列最底下就是一根枝,砍掉只剪了枝;根那列砍的是根,树不倒(2026-10-29 截图:树杈被修掉,树还站着)
			var treeCols = new SortedSet<int>();
			foreach (var (x, _) in _plan.TreeCells) treeCols.Add(x);
			foreach (int x in treeCols)
			{
				int b = TrunkBase(x);
				if (b >= 0) _trees.Add((x, b));
			}
			_dig.AddRange(_plan.Dig);
			_dig.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));   // 列从左到右,列内从上往下
			var pitCols = new Dictionary<int, List<int>>();
			foreach (var (x, y) in _plan.Pit)
			{
				if (!pitCols.TryGetValue(x, out var ys)) pitCols[x] = ys = new List<int>();
				ys.Add(y);
			}
			_ok.Clear(); _skipped.Clear(); _skipLog.Clear();
			foreach (var kv in new SortedDictionary<int, List<int>>(pitCols))
			{
				if (kv.Value.Count > MaxFillDepth) { Skip(Ph.Fill, kv.Key, _plan.BaseY, $"坑深{kv.Value.Count}行>{MaxFillDepth},不填"); continue; }
				kv.Value.Sort((a, b) => b.CompareTo(a));   // 从下往上
				foreach (int y in kv.Value) _fill.Add((kv.Key, y));
			}

			_doTrees = trees; _doDig = dig; _doFill = fill;
			_i = 0; _tries = 0; _lastWhy = ""; _paused = false; _pauses = 0; _cur = (-1, -1);
			_lineFrom = _lineDeadAt = int.MinValue; _lines = _lineMined = 0;
			_afterNav = false;
			_ph = Ph.Trees;
			Outcome = "running"; Reason = "";
			DiagLog.Write($"[excavate] start {LevelPlan.Label(_plan)} 树{_trees.Count}棵(主干根部) 挖{_dig.Count} 填{_fill.Count} 开关 树{trees} 挖{dig} 填{fill}");
			return true;
		}

		public static void Stop()
		{
			if (!IsRunning) return;
			StopSub();
			Finish("stopped", "外部叫停");
		}

		// 每帧在 Combat/Dodge 之后、所有原语之前调。自己不写控制帧,只起/停原语
		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { StopSub(); Finish("stopped", "no_player"); return; }

			if (Dodge.InFight || Combat.AimTarget.HasValue)
			{
				if (!_paused)
				{
					_paused = true; _pauses++;
					StopSub();
					DiagLog.Write($"[excavate] 让路:在打 {PhName(_ph)} 第{_i + 1}个 ({_cur.x},{_cur.y})");
				}
				return;
			}
			if (_paused) { _paused = false; DiagLog.Write("[excavate] 打完了,接着来"); }

			// 别人的导航在跑(打完仗 Dodge 会自己走回平台):等它走完再接着干,别抢
			if (_sub == Sub.None && (RecedingNav.Active || SettleAt.IsRunning)) return;

			if (_sub == Sub.Nav)
			{
				if (RecedingNav.Active || SettleAt.IsRunning) return;
				EndNav();
			}
			else if (_sub == Sub.Use)
			{
				if (ItemUseCoordinator.IsActive) return;
				_sub = Sub.None;
				OnUseDone();
			}
			else if (_sub == Sub.Line)
			{
				if (MineCoordinator.IsActive) return;
				EndLine(p);
			}
			Step(p);
		}

		static void Step(Player p)
		{
			// 跳过已经满足的目标(可能被别人挖了/填了),到头就换下一段
			(int x, int y) t;
			while (true)
			{
				if (!PhaseOn(_ph) || _i >= List(_ph).Count) { if (!NextPhase()) return; continue; }
				t = List(_ph)[_i];
				if (_ph == Ph.Trees)
				{
					// 主干根部还在就砍它;树已经倒了(这列只剩不相干的东西)就下一棵
					int ty = TrunkBase(t.x);
					if (ty < 0) { Advance(); continue; }
					t = (t.x, ty);
				}
				// 已经满足了(沿线推挖掉的、别人挖/填的)也算成
				else if (!Pending(_ph, t)) { Count(_ok, _ph); Advance(); continue; }
				break;
			}
			_cur = t;

			if (_ph == Ph.Ground && TryLine(p, t)) return;

			if (_tries >= MaxTries) { Skip(_ph, t.x, t.y, _lastWhy.Length > 0 ? _lastWhy : "试满了"); Advance(); return; }

			// 这一步用什么、对着哪格。填坑时那格被占着(树干长在坑里、树苗、罐子…)先清掉再填:
			// 原来直接往树干格里放土,90 帧 occupied × 4 次后跳过(1029_075231 三棵树都这样)
			(int x, int y) aim = t;
			bool place = _ph == Ph.Fill;
			int slot;
			if (place && Occupant(t.x, t.y, out bool trunk))
			{
				place = false;
				if (trunk)
				{
					// 坑里这格是树:有主干根部就砍根部(整棵倒),否则(枝/根)砍这列最底那节
					int tb = TrunkBase(t.x);
					aim = (t.x, tb >= 0 ? tb : System.Math.Max(t.y, LowestTrunk(t.x)));
					slot = BestAxe(p);
				}
				else slot = BestPick(p).slot;
				if (slot < 0) { _lastWhy = trunk ? "坑里长着树,没斧子" : "坑里有东西挡着,没镐"; _tries = MaxTries; return; }
			}
			else slot = ToolSlot(p, _ph);
			if (slot < 0)
			{
				string need = _ph == Ph.Trees ? "没有斧子" : _ph == Ph.Ground ? "没有镐" : "没有能填坑的方块";
				DiagLog.Write($"[excavate] {PhName(_ph)}整段跳过:{need}");
				for (int k = _i; k < List(_ph).Count; k++) Count(_skipped, _ph);
				AddSkipLog($"{PhName(_ph)} 整段: {need}");
				_i = List(_ph).Count;
				return;
			}

			// 【先把要用的那件拿到手上再量距离】。Reach 按手上那件的 tileBoost 算,拿着别的东西量出来的
			// 和真挥时不一样:寻路(按交互距离)说到了、这里说够不着,来回 4 次空跑就把树跳过了
			slot = PlaceAction.HomeSlot(slot);
			if (slot >= 0 && slot <= 9) p.selectedItem = slot;
			// 刚走完一趟就直接挥:够没够得着让 ItemUseCoordinator 用真工具判,别再按估算原地空转
			bool inReach = _afterNav || (place ? Reach.CanPlace(p, aim.x, aim.y) : Reach.CanMine(p, aim.x, aim.y));
			_afterNav = false;
			_tries++;
			if (inReach)
			{
				ItemUseCoordinator.Start(new ItemUseRequest
				{ TargetWx = aim.x, TargetWy = aim.y, Slot = slot, DurationTicks = 0, Strict = !place });
				_sub = Sub.Use;
				return;
			}
			StartNav(p, aim);
		}

		// 坑里这格有没有挡着放方块的东西。草/花/藤(tileCut)放方块时原版会自己割掉,不算
		static bool Occupant(int x, int y, out bool trunk)
		{
			trunk = false;
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile || Main.tileSolid[t.TileType] || Main.tileCut[t.TileType]) return false;
			trunk = Predicates.IsTreeTrunk(t.TileType);
			return true;
		}

		static void OnUseDone()
		{
			string o = ItemUseCoordinator.Outcome, r = ItemUseCoordinator.Reason;
			if (o == "removed" || o == "placed" || o == "already_there" || o == "target_gone")
			{
				_tries = 0; _lastWhy = "";
				// 填坑时挖掉的是挡路的东西,这格还没填:留在原地,下一轮放方块
				if (_ph == Ph.Fill && o == "removed") return;
				Count(_ok, _ph);
				// 树:同一列可能还剩一截(砍的是枝不是干),回到 Step 再找这列最底那节;挖/填:下一格
				if (_ph != Ph.Trees) _i++;
				return;
			}
			_lastWhy = r.Length > 0 ? $"{o}/{r}" : o;
			// 镐/斧不够硬、上面压着东西:再挥也一样,直接跳
			if (r == "tool_weak" || r == "blocked") _tries = MaxTries;
		}

		static void StartNav(Player p, (int x, int y) t)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			int baseFeet = _plan.BaseY - 1;
			bool cross = CrossesGuarded(cx, t.x);

			// 挖地/填坑:先试站到目标层的落脚点上,从那儿够。太高的格(山头)站在平地上够不着,直接去够它
			if (_ph != Ph.Trees && t.y >= baseFeet - ReachRowsAbove)
			{
				int sx = FindStand(t.x, baseFeet, cx <= t.x ? -1 : 1);
				if (sx >= 0)
				{
					if (cy == baseFeet && p.velocity.Y == 0f && FlatPath(cx, sx, baseFeet))
					{
						SettleAt.Start(sx, out _);
						_sub = Sub.Nav;
						DiagLog.Write($"[excavate] 平地挪到列{sx} 去够({t.x},{t.y})");
						return;
					}
					Preserve(cross);
					RecedingNav.Start(sx, baseFeet, RecedingNav.Mode.Stand);
					_sub = Sub.Nav;
					DiagLog.Write($"[excavate] 走到({sx},{baseFeet})站好 去够({t.x},{t.y}){(cross ? " 穿保护列:不挖不搭" : "")}");
					return;
				}
			}
			Preserve(cross);
			RecedingNav.Start(t.x, t.y, RecedingNav.Mode.Reach);
			_sub = Sub.Nav;
			DiagLog.Write($"[excavate] 走过去够({t.x},{t.y}){(cross ? " 穿保护列:不挖不搭" : "")}");
		}

		// 人站在目标层(脚在 base-1 行、落地)上,目标在右边同一段里 → 交给 MineCoordinator 横着推到这段计划里最右那格。
		// 段 = 两条保护列之间连着的列,推的时候不会进房子;Protect 再兜一层
		static bool TryLine(Player p, (int x, int y) t)
		{
			int cx = ActExecutor.OriginCx(p), feet = ActExecutor.OriginCy(p);
			if (feet != _plan.BaseY - 1 || p.velocity.Y != 0f) return false;
			if (t.x <= cx || cx == _lineDeadAt) return false;
			var (a, b) = Segment(t.x);
			if (cx < a - 1 || cx > b) return false;            // 中间隔着保护列
			var pick = BestPick(p);
			if (pick.slot < 0 || pick.slot >= 10) return false; // MineCoordinator 只认热键栏的镐;逐格那路会先换进来
			var extra = new List<(int x, int y)>();
			int end = -1;
			foreach (var c in _dig)
				if (c.x >= cx - 1 && c.x <= b && Pending(Ph.Ground, c)) { extra.Add(c); end = System.Math.Max(end, c.x); }
			if (end <= cx) return false;
			MineCoordinator.Start(new MineRequest
			{
				Dir = MineDir.Right, StartWx = cx, StartWy = feet, TargetWx = end, TargetWy = feet,
				Extra = extra, Protect = _protect ? LevelPlan.IsBuilt : null,
			});
			_sub = Sub.Line; _lineFrom = cx; _lines++;
			DiagLog.Write($"[excavate] 沿线推 {cx}→{end} 脚在{feet}行 段[{a},{b}] 计划格{extra.Count}");
			return true;
		}

		static void EndLine(Player p)
		{
			_sub = Sub.None;
			int mined = MineCoordinator.MinedCount;
			_lineMined += mined;
			int cx = ActExecutor.OriginCx(p);
			// 出发点没挪、一格没挖 = 这儿推不动,不再从这儿起;挪了或挖了就允许下一趟
			_lineDeadAt = mined == 0 && cx == _lineFrom ? _lineFrom : int.MinValue;
			DiagLog.Write($"[excavate] 沿线推结束 {MineCoordinator.Outcome} {MineCoordinator.Reason} 挖{mined} 停在列{cx}");
		}

		// x 所在的、不含保护列的连续列段(限在计划范围内)
		static (int a, int b) Segment(int x)
		{
			int a = x, b = x;
			while (a - 1 >= _plan.X0 && !_plan.Guarded.Contains(a - 1)) a--;
			while (b + 1 <= _plan.X1 && !_plan.Guarded.Contains(b + 1)) b++;
			return (a, b);
		}

		static void EndNav()
		{
			_sub = Sub.None;
			_afterNav = true;
			if (_preserveSet) { NavRules.PreserveTerrain = _preservePrev; _preserveSet = false; }
			if (RecedingNav.LastStop != null && RecedingNav.LastStop != "done") _lastWhy = "nav:" + RecedingNav.LastStop;
		}

		static void StopSub()
		{
			if (_sub == Sub.Nav) { RecedingNav.Stop(); SettleAt.Stop(); }
			else if (_sub == Sub.Use) ItemUseCoordinator.Stop();
			else if (_sub == Sub.Line) MineCoordinator.Stop();
			_afterNav = false;
			if (_preserveSet) { NavRules.PreserveTerrain = _preservePrev; _preserveSet = false; }
			_sub = Sub.None;
		}

		static void Preserve(bool on)
		{
			if (!on || _preserveSet) return;
			_preservePrev = NavRules.PreserveTerrain;
			NavRules.PreserveTerrain = true;
			_preserveSet = true;
		}

		static bool NextPhase()
		{
			_i = 0; _tries = 0; _lastWhy = "";
			_ph = _ph switch { Ph.Trees => Ph.Ground, Ph.Ground => Ph.Fill, _ => Ph.Done };
			if (_ph == Ph.Done)
			{
				Finish("done", "");
				return false;
			}
			DiagLog.Write($"[excavate] 进入{PhName(_ph)} {List(_ph).Count}个目标");
			return true;
		}

		static void Advance() { _i++; _tries = 0; _lastWhy = ""; }

		static void Finish(string outcome, string reason)
		{
			_ph = outcome == "done" ? Ph.Done : Ph.Idle;
			Outcome = outcome; Reason = reason;
			DiagLog.Write($"[excavate] {outcome} {reason} | 树 成{Get(_ok, Ph.Trees)} 跳{Get(_skipped, Ph.Trees)}"
				+ $" | 挖 成{Get(_ok, Ph.Ground)} 跳{Get(_skipped, Ph.Ground)} | 填 成{Get(_ok, Ph.Fill)} 跳{Get(_skipped, Ph.Fill)} | 让路{_pauses}次"
				+ $" | 沿线推{_lines}趟 挖{_lineMined}");
		}

		// ── 判据 ──

		static bool PhaseOn(Ph ph) => ph == Ph.Trees ? _doTrees : ph == Ph.Ground ? _doDig : ph == Ph.Fill && _doFill;
		static List<(int x, int y)> List(Ph ph) => ph == Ph.Trees ? _trees : ph == Ph.Ground ? _dig : _fill;

		static bool Pending(Ph ph, (int x, int y) t)
			=> ph == Ph.Ground ? Predicates.IsWall(t.x, t.y) && !(_protect && LevelPlan.IsBuilt(t.x, t.y))
			 : !Predicates.IsWall(t.x, t.y);

		// 这一列的【主干根部】:树格、脚下是地(不是树格)、头顶还是树格。
		//   根(主干左右贴地那两格):头顶没有树格 → 不算
		//   枝(主干左右半空那些):脚下是空气 → 不算
		// 整窗口里从下往上找(树可能长在坑里比目标层还低);没有返回 -1
		static int TrunkBase(int x)
		{
			for (int y = _plan.Bottom; y >= _plan.Top; y--)
			{
				if (!IsTreeTile(x, y) || IsTreeTile(x, y + 1) || !IsTreeTile(x, y - 1)) continue;
				if (Predicates.IsGround(x, y + 1)) return y;
			}
			return -1;
		}

		static bool IsTreeTile(int x, int y) => TileAsk.Trunk(x, y);

		// 这一列最底那节树干(整窗口里找,树可能长在坑里比目标层还低);没有返回 -1
		static int LowestTrunk(int x)
		{
			int row = _plan.Bottom;
			while (row >= _plan.Top && !TileAsk.Trunk(x, row)) row--;
			return row >= _plan.Top ? row : -1;
		}

		// 从目标列往人那一侧找站得住的列(目标层上),先人那侧再另一侧;不站在保护列上
		static int FindStand(int tx, int feetRow, int towardPlayer)
		{
			for (int d = 1; d <= StandScan; d++)
				foreach (int s in new[] { towardPlayer, -towardPlayer })
				{
					int x = tx + s * d;
					if (_plan.Guarded.Contains(x)) continue;
					if (CellKind.Stands(x, feetRow)) return x;
				}
			return -1;
		}

		// 同一行横着走过去会不会撞墙/掉坑:身体三行都空、脚下都有地
		static bool FlatPath(int fromX, int toX, int feetRow)
		{
			int lo = System.Math.Min(fromX, toX), hi = System.Math.Max(fromX, toX);
			for (int x = lo; x <= hi; x++)
			{
				for (int y = feetRow - 2; y <= feetRow; y++)
					if (Predicates.IsWall(x, y)) return false;
				if (!Predicates.IsGround(x, feetRow + 1)) return false;
			}
			return true;
		}

		static bool CrossesGuarded(int fromX, int toX)
		{
			int lo = System.Math.Min(fromX, toX), hi = System.Math.Max(fromX, toX);
			for (int x = lo + 1; x < hi; x++)
				if (_plan.Guarded.Contains(x)) return true;
			return false;
		}

		// ── 工具 ──

		static int ToolSlot(Player p, Ph ph)
		{
			if (ph == Ph.Trees) return BestAxe(p);
			if (ph == Ph.Ground) return BestPick(p).slot;
			foreach (int id in new[] { ItemID.DirtBlock, ItemID.StoneBlock, ItemID.MudBlock, ItemID.ClayBlock })
			{
				int s = PlaceAction.FindSlotById(id);
				if (s >= 0) return s;
			}
			return -1;
		}

		// 整个背包(0..57)找;不在热键栏的由 ItemUseCoordinator 换进去
		static int BestAxe(Player p) => Pockets.Strongest(p, it => it.axe).slot;

		static (int slot, int power) BestPick(Player p) => Pockets.Strongest(p, it => it.pick);

		// ── 记账 ──

		static void Skip(Ph ph, int x, int y, string why)
		{
			Count(_skipped, ph);
			AddSkipLog($"{PhName(ph)} ({x},{y}) {why}");
			DiagLog.Write($"[excavate] 跳过 {PhName(ph)} ({x},{y}) {why}");
		}

		static void AddSkipLog(string s)
		{
			_skipLog.Add(s);
			if (_skipLog.Count > SkipLogMax) _skipLog.RemoveAt(0);
		}

		static void Count(Dictionary<Ph, int> d, Ph ph) => d[ph] = Get(d, ph) + 1;
		static int Get(Dictionary<Ph, int> d, Ph ph) => d.TryGetValue(ph, out int n) ? n : 0;

		static string PhName(Ph ph) => ph switch { Ph.Trees => "砍树", Ph.Ground => "挖地", Ph.Fill => "填坑", Ph.Done => "完成", _ => "空闲" };

		public static string StatusJson()
		{
			var sb = new StringBuilder(512);
			sb.Append("{\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(Tf(IsRunning))
			  .Append(",\"phase\":\"").Append(_ph.ToString().ToLowerInvariant()).Append("\",\"paused\":").Append(Tf(_paused))
			  .Append(",\"pauses\":").Append(_pauses)
			  .Append(",\"line_passes\":").Append(_lines).Append(",\"line_mined\":").Append(_lineMined)
			  .Append(",\"sub\":\"").Append(_sub.ToString().ToLowerInvariant()).Append('"')
			  .Append(",\"index\":").Append(_i).Append(",\"tries\":").Append(_tries)
			  .Append(",\"target\":[").Append(_cur.x).Append(',').Append(_cur.y).Append(']')
			  .Append(",\"last_why\":\"").Append(Esc(_lastWhy)).Append('"')
			  .Append(",\"reason\":\"").Append(Esc(Reason)).Append('"');
			if (_plan != null) sb.Append(",\"base_y\":").Append(_plan.BaseY).Append(",\"x0\":").Append(_plan.X0).Append(",\"x1\":").Append(_plan.X1);
			foreach (var ph in new[] { Ph.Trees, Ph.Ground, Ph.Fill })
			{
				string k = ph == Ph.Trees ? "trees" : ph == Ph.Ground ? "dig" : "fill";
				sb.Append(",\"").Append(k).Append("\":{\"total\":").Append(List(ph).Count)
				  .Append(",\"ok\":").Append(Get(_ok, ph)).Append(",\"skipped\":").Append(Get(_skipped, ph)).Append('}');
			}
			sb.Append(",\"skips\":[");
			for (int k = 0; k < _skipLog.Count; k++) { if (k > 0) sb.Append(','); sb.Append('"').Append(Esc(_skipLog[k])).Append('"'); }
			sb.Append("]}");
			return sb.ToString();
		}

		static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

		static string Tf(bool b) => b ? "true" : "false";
	}
}
