using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【拜月教徒在窄洞里:先把它拉到开阔处再打】(11-28 G4,docs/BUGS_MP_DAY13_MERGED 第 7 条)。
	// 11-27 第一次教徒:地牢入口 (887,576) 一带是 4~5 格宽的竖井,教徒一直躲在右边墙里,克 289 秒里只有 37 秒在对它开火
	// (BossFire 每秒账 37 行),dps 141,最后脱战;第二次拉到上方战斗平台2(896..1201,331..396)93 秒打死。
	// 原版 1.4.5.8 AI_084_LunaticCultist:教徒(和分身)飞到 目标玩家中心 + (0,-1) 转一个角 × (300,200)px 的地方,
	// 也就是人头顶一圈横 19 格、竖 12.5 格的椭圆上,noTileCollide 穿墙;离目标 5600px(350 格)以上脱战。
	// 人在窄洞里,这一圈多半落在实心块里,隔墙谁都打不到它。
	//
	// 触发:教徒在场、连着 WindowTicks 帧里一半以上时间看不见它(或它在实心块里)、人头顶那一圈开阔的不到一半(Narrow)、不在场地框里。
	// 【去哪:只去不用挖就到得了的最近开阔处】(11-28 单人实测返工:第一版先挑 224 格外的战斗平台2,那条路要挖 93 条边,
	//   45 秒只爬了 120 行就超时,克死在半路,开火占比 7% 比不撤还差)。现在从人脚下按身子(2×3 格)在空格里做一次泛洪
	//   (实心块不通、平台和背景墙通、岩浆不通),只在泛洪摸得到的格子里挑"能站、头顶那一圈至少 GoodOpenFrac 开阔"的,
	//   按泛洪步数取最近的。泛洪摸不到 = 要挖才过得去,直接不考虑;落在建好的战斗场地里就顺手开场地框。
	//   寻路按 noMine 发(只走、飞、搭,不挖),时限按泛洪步数估。
	// 走的这段:FightBreak 不为打怪停下(Rushing)、BossRegroup 不传送(HoldRegroup),Combat 照常开火(不挖,手是空的,教徒露头就打)。
	// 路上人已经站到开阔处、教徒看得见:提前收手,就地打。
	// 失败(超时、几秒没往前走、寻路报错)就这一只教徒不再撤;成功的话冷却 30 秒,一只教徒最多撤 MaxPulls 次。
	// 【第二次返工(11-28 复测 55260be5 A 把)】撤到的点离教徒 42~62 格,教徒不跟,走位"射程外往 boss 靠"又把人拉回窄处,开火 1%。
	//   现在:候选点离教徒 NearCultistCells(30)格内才要,人头顶/同高的优先;到了以后开 HoldTicks(20 秒)的站住框(Dodge.SetSite),
	//   这段 Dodge 不按"射程外往 boss 靠"走、规划器也不设往 boss 靠的目标(CultistPull.Holding),走位按场地框圈在开阔处。
	// 关:CultistPull.Enabled = false(/combat_tune {"cultist_pull":false})
	public static class CultistPull
	{
		public static bool Enabled = true;
		const int CareCells = 150;
		const int WindowTicks = 240;
		const float HiddenFrac = 0.5f;
		const float NarrowOpenFrac = 0.5f;
		const float GoodOpenFrac = 0.75f;
		// 泛洪:以人为中心 ±FloodR 格的方框,最多走 FloodMaxSteps 步(4 邻接);目标至少离开 MinSteps 步
		const int FloodR = 130, FloodMaxSteps = 280, MinSteps = 6, MaxOpenChecks = 4000;
		// 时限:每步 FramesPerStep 帧(飞 ~10 格/秒;地上走慢一些,靠"几秒没往前走"兜底)+ 起步 StartSlackTicks,封顶 MaxTimeoutTicks
		const int FramesPerStep = 6, StartSlackTicks = 5 * 60, MaxTimeoutTicks = 30 * 60;
		// 这么多帧离目标没近 ProgressCells 格就算走不动(规划要几秒,别给太短)
		const int NoProgressTicks = 8 * 60, ProgressCells = 3;
		const int CooldownTicks = 30 * 60, ArriveCells = 3, RegroupHoldTicks = 10 * 60, MaxPulls = 2;
		// 血少于这么多不开始拉(走的这段走位让给寻路,不躲)
		const float MinHpFrac = 0.4f;
		// 【目的地要离教徒够近】(11-28 复测 A 把:撤到竖井下面 (887,587),离教徒 42~62 格,教徒没跟过来,走位"射程外往 boss 靠"又把人拉回西边窄处,
		// 本体 106/秒、开火 1%)。候选点(身子中心)到教徒中心不超过 NearCultistCells 格才要;
		// 人头顶/同一高度(脚行 ≤ 起点脚行)的优先,比最近的候选多走不到 AboveSlackSteps 步就选上面那个
		const float NearCultistCells = 30f;
		const int AboveSlackSteps = 20;
		// 【到了以后站住】:撤成功后 HoldTicks 内用 Dodge 的场地框(SetSite,40×30 格,出框扣分、"出了场地框往中心拽")把走位圈在开阔处附近,
		// 不让"射程外往 boss 靠"一步步把人拉回窄处。只在当时没开别的场地框时开;到时间/教徒没了/离开 120 格(框自己不生效)就撤框
		const int HoldTicks = 20 * 60;
		const string HoldName = "教徒开阔处";
		static uint _holdUntil;

		static bool _running, _arrived;
		static int _gx, _gy, _frames, _hidden, _steps, _bestLeft;
		static int _cultist = -1, _pulls, _noMoreFor = -1;
		static uint _startAt, _endAt, _tickAt, _deadline, _progressAt;
		static string _goal = "";
		public static string Last = "idle";

		// 正在往开阔处撤(Combat.Tick 每帧调 Tick;两帧没调到就当没在跑,免得 /combat 关了留个死标记)
		public static bool Rushing => _running && Main.GameUpdateCount - _tickAt <= 2;
		// 撤的这段、和撤到以后 RegroupHoldTicks 内:BossRegroup 不传(不然又被传回洞里的队友身边)
		public static bool HoldRegroup => Rushing || _arrived && _endAt != 0 && Main.GameUpdateCount - _endAt < RegroupHoldTicks
			|| _holdUntil != 0 && Main.GameUpdateCount < _holdUntil && Main.GameUpdateCount - _tickAt <= 2;

		// 正在开阔处站住(站住框还是我开的那个):Dodge 这段不按"射程外往 boss 靠"把人往教徒那边(墙里/窄处)拉,也不给规划器设"往 boss 靠"的目标
		public static bool Holding => _holdUntil != 0 && Main.GameUpdateCount < _holdUntil && Main.GameUpdateCount - _tickAt <= 2 && Dodge.SiteName == HoldName;

		static void Log(string s) { Last = s; DiagLog.Write("[cultist] " + s); }

		// 撤成功、人站在开阔处:开场地框把走位圈在这里(当时开着别的场地框就不动它)
		static void StartHold(Player p)
		{
			if (Dodge.SiteName.Length > 0) { Log($"到了,但已经开着场地框 {Dodge.SiteName},不另开站住框"); return; }
			int x = (int)(p.Center.X / 16f), y = Nav.Game.NavSnapshot.FeetRowOf(p);
			Dodge.SetSite(HoldName, x, y);
			_holdUntil = Main.GameUpdateCount + HoldTicks;
			Log($"在 ({x},{y}) 开站住框 {HoldTicks / 60} 秒(走位按场地框圈在这附近,别被拉回窄处)");
		}

		static void ReleaseHold(string why)
		{
			if (_holdUntil == 0) return;
			_holdUntil = 0;
			// 框被别人换掉了(agent /arena_go 之类)就不碰
			if (Dodge.SiteName == HoldName) Dodge.ClearSite("教徒开阔处站住框撤掉:" + why);
		}

		public static void Tick(Player p)
		{
			_tickAt = Main.GameUpdateCount;
			if (!Enabled || p == null || !p.active || p.dead || Manual.On)
			{
				if (_running) Finish(p, "停了(关掉/手动/死了)", ok: false, stopNav: !(p != null && p.dead));
				ReleaseHold("关掉/手动/死了");
				_frames = _hidden = 0;
				return;
			}
			NPC c = Cultist(p);
			if (c == null)
			{
				if (_running) Finish(p, "教徒没了", ok: true, stopNav: true);
				ReleaseHold("教徒没了");
				_frames = _hidden = 0;
				_cultist = -1; _pulls = 0; _noMoreFor = -1;
				return;
			}
			// 换了一只教徒(上一只脱战/打死后又召):次数重新数
			if (c.whoAmI != _cultist) { _cultist = c.whoAmI; _pulls = 0; _noMoreFor = -1; }
			if (_running) { Supervise(p, c); return; }
			if (_holdUntil != 0 && Main.GameUpdateCount >= _holdUntil) ReleaseHold($"{HoldTicks / 60} 秒到了");

			// 采样:这一帧看不看得见教徒本体
			_frames++;
			if (!Combat.CanSeeTarget(p, c) || Collision.SolidCollision(c.position, c.width, c.height)) _hidden++;
			if (_frames < WindowTicks) return;
			float hiddenFrac = _hidden / (float)_frames;
			_frames = _hidden = 0;
			if (hiddenFrac < HiddenFrac) return;
			// 这一只撤失败过、或者撤够次数了:不再撤(11-28 返工:失败了别反复撤)
			if (_noMoreFor == c.whoAmI || _pulls >= MaxPulls) return;
			if (_endAt != 0 && Main.GameUpdateCount - _endAt < CooldownTicks) return;
			if (Dodge.SiteRectKnown && Dodge.InSiteRect(p)) return;   // 已经在场地里
			if (_holdUntil != 0) return;   // 正在开阔处站住

			if (NurseRetreat.Active || Recall.IsRunning) return;
			// 别人(agent 发的寻路)正在走:不抢。被 FightBreak 停着的不算在走
			if (Nav.Game.NavRunner.IsActive && !Nav.Game.NavRunner.FightPaused) return;
			if (p.statLifeMax2 > 0 && p.statLife < p.statLifeMax2 * MinHpFrac) return;
			float open = OpenFrac(p.Center);
			if (open >= NarrowOpenFrac) return;

			string why = $"教徒 {hiddenFrac * 100f:0}% 时间看不见/在墙里,人头顶那一圈只有 {open * 100f:0}% 开阔";
			if (!FloodSpot(p, c, out int sx, out int sy, out int steps, out float so, out int checks, out int farSkipped))
			{
				// 不算失败(没走),冷却 CooldownTicks 后再看:教徒挪了位置,离它 30 格内的开阔处可能就有了
				_endAt = Main.GameUpdateCount; if (_endAt == 0) _endAt = 1;
				_arrived = false;
				Log($"{why},但不用挖就走得到的 {FloodMaxSteps} 步以内找不到头顶开阔(≥{GoodOpenFrac * 100f:0}%)、离教徒 {NearCultistCells:0} 格内、能站的地方"
					+ $"(查了 {checks} 处,离教徒太远跳过的落脚点 {farSkipped} 处),不拉,就地打;{CooldownTicks / 60} 秒后再看");
				EventBus.Emit("cultist_pull", "{\"phase\":\"no_spot\",\"detail\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}");
				return;
			}
			string goal = $"开阔处({sx},{sy}) 泛洪 {steps} 步(头顶那一圈 {so * 100f:0}% 开阔,离教徒 {Vector2.Distance(new Vector2(sx * 16f + 16f, (sy - 1) * 16f + 8f), c.Center) / 16f:0} 格)";
			// 正好落在建好的战斗场地里(或挨着):开场地框(等于 /arena_go),到了以后 BossRegroup "只往场地里传"、走位按场地框
			var site = SiteAt(sx, sy);
			string note = "";
			if (site != null) { Arena.OpenBox(site, out note); goal = $"{Arena.Name(site)} 里的" + goal; }
			Begin(c, sx, sy, steps, goal, note.Length > 0 ? why + ";" + note : why);
		}

		static void Begin(NPC c, int x, int y, int steps, string goal, string why)
		{
			_running = true; _arrived = false;
			_gx = x; _gy = y; _goal = goal; _steps = steps;
			_startAt = _progressAt = Main.GameUpdateCount;
			_deadline = _startAt + (uint)System.Math.Min(MaxTimeoutTicks, StartSlackTicks + steps * FramesPerStep);
			_bestLeft = int.MaxValue;
			_pulls++;
			// 被 FightBreak 停着的那趟(agent 的)这里顶掉:停着也走不了,教徒在墙里一直打不到。
			// noMine:泛洪是按"不挖"找的,寻路也不许挖(挖台阶占着手,一路不开火;11-28 实测 93 条边一路挖)
			RecedingNav.Start(x, y, RecedingNav.Mode.Near, noMine: true);
			Log($"{why} → 往 {goal} 撤,把教徒拉出来打(不挖、边走边打,最多 {(_deadline - _startAt) / 60} 秒)");
			EventBus.Emit("cultist_pull", "{\"phase\":\"start\",\"to\":[" + x + "," + y + "],\"steps\":" + steps + ",\"detail\":\"" + HttpServerSystem.JsonEscPublic(Last)
				+ "\",\"note\":\"" + HttpServerSystem.JsonEscPublic("模组自动把教徒往附近开阔处拉;队友最好一起过去(教徒跟着它盯的那个人)。不想拉:发 /nav_stop 或者在别处发寻路") + "\"}");
		}

		static void Supervise(Player p, NPC c)
		{
			uint now = Main.GameUpdateCount;
			int px = (int)(p.Center.X / 16f), py = Nav.Game.NavSnapshot.FeetRowOf(p);
			int left = System.Math.Abs(px - _gx) + System.Math.Abs(py - _gy);
			if (left < _bestLeft - ProgressCells || _bestLeft == int.MaxValue) { _bestLeft = left; _progressAt = now; }
			if (NurseRetreat.Active) { Finish(p, "残血回城找护士接管了", ok: false, stopNav: false); return; }
			if (RecedingNav.Active && (RecedingNav.RequestedWx != _gx || RecedingNav.RequestedWy != _gy)) { Finish(p, "寻路被别的目标顶掉了(agent 或别的模块发了新寻路)", ok: false, stopNav: false); return; }
			if (left <= ArriveCells) { _arrived = true; Finish(p, $"到了,离教徒 {Vector2.Distance(p.Center, c.Center) / 16f:0} 格", ok: true, stopNav: true); return; }
			// 路上已经到了开阔处、教徒看得见:就地打,不用非走到点上
			if ((now - _startAt) % 15 == 0 && now - _startAt >= 30 && Combat.CanSeeTarget(p, c)
				&& Vector2.Distance(p.Center, c.Center) <= NearCultistCells * 16f && OpenFrac(p.Center) >= GoodOpenFrac)
			{ _arrived = true; Finish(p, $"路上到了开阔处 ({px},{py}),教徒看得见,就地打", ok: true, stopNav: true); return; }
			if (!RecedingNav.Active)
			{
				bool done = RecedingNav.LastStop == "done";
				_arrived = done;
				Finish(p, done ? "到了" : $"寻路没走到:{RecedingNav.LastStop} {RecedingNav.LastDetail}", ok: done, stopNav: false);
				return;
			}
			if (now - _progressAt > NoProgressTicks) { Finish(p, $"{NoProgressTicks / 60} 秒没往前走(还差 {left} 格),不拉了", ok: false, stopNav: true); return; }
			if (now > _deadline) { Finish(p, $"{(_deadline - _startAt) / 60} 秒还没走到(还差 {left} 格),不拉了", ok: false, stopNav: true); return; }
		}

		static void Finish(Player p, string why, bool ok, bool stopNav)
		{
			if (stopNav && RecedingNav.Active && RecedingNav.RequestedWx == _gx && RecedingNav.RequestedWy == _gy) RecedingNav.Stop();
			_running = false;
			_endAt = Main.GameUpdateCount;
			if (_endAt == 0) _endAt = 1;
			_frames = _hidden = 0;
			if (!ok) _noMoreFor = _cultist;   // 失败了这一只就不再撤,就地打
			else if (_arrived && p != null && p.active && !p.dead) StartHold(p);
			Log($"往 {_goal} 撤:{why}(用了 {(Main.GameUpdateCount - _startAt) / 60f:0.0} 秒){(ok ? "" : ";这只教徒不再撤")}");
			EventBus.Emit("cultist_pull", "{\"phase\":\"end\",\"arrived\":" + (_arrived ? "true" : "false") + ",\"ok\":" + (ok ? "true" : "false")
				+ ",\"detail\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}");
		}

		// 离人 CareCells 格内的教徒本体(439);分身(440)不算
		static NPC Cultist(Player p)
		{
			NPC best = null;
			float bestD = CareCells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.type != NPCID.CultistBoss || n.life <= 0) continue;
				float d = Vector2.Distance(n.Center, p.Center);
				if (d > bestD) continue;
				bestD = d; best = n;
			}
			return best;
		}

		// 人(身子中心 center)头顶那一圈(教徒会停的椭圆,左右 ±80° 九个点)有几成是空的、而且从人这里看得见
		public static float OpenFrac(Vector2 center)
		{
			int open = 0, total = 0;
			for (int k = -4; k <= 4; k++)
			{
				Vector2 v = new Vector2(0f, -1f).RotatedBy(MathHelper.ToRadians(k * 20f)) * new Vector2(300f, 200f);
				Vector2 pt = center + v;
				total++;
				int tx = (int)(pt.X / 16f), ty = (int)(pt.Y / 16f);
				if (!Predicates.InBounds(tx - 2, ty - 3) || !Predicates.InBounds(tx + 2, ty + 3)) continue;
				// 教徒的碰撞箱 24×50
				if (Collision.SolidCollision(pt - new Vector2(12f, 25f), 24, 50)) continue;
				if (!Collision.CanHitLine(center, 1, 1, pt, 1, 1)) continue;
				open++;
			}
			return total > 0 ? open / (float)total : 0f;
		}

		// 落在(或挨着)哪座建好的战斗场地里;没有 null
		static Blueprint SiteAt(int x, int y)
		{
			foreach (var b in Arena.Sites())
			{
				if (!Arena.IsArena(b) || Arena.IsRunning && ReferenceEquals(Arena.Current, b)) continue;
				if (!b.Finished && Arena.BuiltLayerRows(b).Length == 0) continue;
				if (x >= b.Left - 2 && x <= b.Right + 2 && y >= b.Top - 2 && y <= b.Bottom + 2) return b;
			}
			return null;
		}

		// ---------- 不挖能到的最近开阔处 ----------
		// 泛洪:格 (x,y) = 人脚在 y 行、身子占 x..x+1 列、y-2..y 行。身子那 6 格都不是实心(平台、背景墙、致动过的都算空)、不是岩浆就能待。
		// 只管"空格连不连通",不管跳不跳得上去 —— 打教徒的时候都有翅膀/钩爪,真上不去寻路(noMine)会报失败,这只教徒就不再撤
		const int FloodW = FloodR * 2 + 1;
		static readonly short[] _dist = new short[FloodW * FloodW];
		static readonly int[] _queue = new int[FloodW * FloodW];
		static readonly int[] _dx = { 1, -1, 0, 0 }, _dy = { 0, 0, 1, -1 };

		static bool FloodSpot(Player p, NPC cultist, out int gx, out int gy, out int steps, out float openAt, out int checks, out int farSkipped)
		{
			gx = gy = steps = 0; openAt = 0f; checks = 0; farSkipped = 0;
			// 最近的合格点(any)和最近的"人头顶/同高"合格点(above);above 比 any 多走不到 AboveSlackSteps 步就用 above
			int anyX = 0, anyY = 0, anyD = -1; float anyO = 0f;
			float nearPx = NearCultistCells * 16f;
			int x0 = (int)(p.position.X / 16f), y0 = Nav.Game.NavSnapshot.FeetRowOf(p);
			int ox = x0 - FloodR, oy = y0 - FloodR;
			System.Array.Fill(_dist, (short)-1);
			int head = 0, tail = 0;
			// 起点:脚下那格,四舍五入差一列的话试左右
			foreach (int sx in new[] { x0, x0 - 1, x0 + 1 })
				if (Body(sx, y0)) { int i = (y0 - oy) * FloodW + (sx - ox); _dist[i] = 0; _queue[tail++] = i; break; }
			if (tail == 0) return false;
			while (head < tail)
			{
				int i = _queue[head++];
				int cx = ox + i % FloodW, cy = oy + i / FloodW, d = _dist[i];
				// 已经有最近的合格点了,再往外走 AboveSlackSteps 步还没找到上面的:就用最近那个
				if (anyD >= 0 && d > anyD + AboveSlackSteps) break;
				if (d >= MinSteps && Floor(cx, cy) && checks < MaxOpenChecks)
				{
					Vector2 body = new Vector2(cx * 16f + 16f, (cy - 1) * 16f + 8f);
					// 离教徒太远的不要:它绕着人转那一圈够不着,不会跟过来(11-28 复测 A 把)
					if (Vector2.Distance(body, cultist.Center) > nearPx) farSkipped++;
					else
					{
						checks++;
						float o = OpenFrac(body);
						// 按泛洪顺序出队 = 步数从小到大
						if (o >= GoodOpenFrac)
						{
							if (cy <= y0) { gx = cx; gy = cy; steps = d; openAt = o; return true; }   // 人头顶/同高:直接要
							if (anyD < 0) { anyX = cx; anyY = cy; anyD = d; anyO = o; }
						}
					}
				}
				if (d >= FloodMaxSteps) continue;
				for (int k = 0; k < 4; k++)
				{
					int nx = cx + _dx[k], ny = cy + _dy[k];
					if (nx < ox || nx >= ox + FloodW || ny < oy || ny >= oy + FloodW) continue;
					int j = (ny - oy) * FloodW + (nx - ox);
					if (_dist[j] >= 0 || !Body(nx, ny)) continue;
					_dist[j] = (short)(d + 1);
					_queue[tail++] = j;
				}
			}
			// 上面没有合格的:用最近那个(在人下面也行,只要离教徒够近)
			if (anyD >= 0) { gx = anyX; gy = anyY; steps = anyD; openAt = anyO; return true; }
			return false;
		}

		// 身子在 (x,y) 待得下:x..x+1 列、y-2..y 行都不是实心、不是岩浆
		static bool Body(int x, int y)
		{
			if (!Predicates.InBounds(x - 1, y - 3) || !Predicates.InBounds(x + 2, y + 1)) return false;
			for (int cx = x; cx <= x + 1; cx++)
				for (int cy = y - 2; cy <= y; cy++)
				{
					var t = Main.tile[cx, cy];
					if (t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) return false;
					if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) return false;
				}
			return true;
		}

		// 脚下有东西踩(实心或平台),身子那两列任一列下面有就行
		static bool Floor(int x, int y)
		{
			for (int cx = x; cx <= x + 1; cx++)
			{
				var g = Main.tile[cx, y + 1];
				if (g.HasUnactuatedTile && (Main.tileSolid[g.TileType] || Main.tileSolidTop[g.TileType])) return true;
			}
			return false;
		}
	}
}
