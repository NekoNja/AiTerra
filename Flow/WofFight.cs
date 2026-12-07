using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 打肉山(11-17 主播:不用雷管,正常打):站在肉山平台(WofArena)那一行上,边退边打。
	//
	//   手归 Combat(自动挑武器、瞄准、开火),这里只管脚:
	//   离肉山【边缘】近于 want-退的余量 就往背着它的方向跑,远于 want+Slack 就站住(让它推过来),中间照现在的方向接着走。
	//   want 随肉山血量从 MinWant 涨到 MaxWant:血越少它推得越快(原版 1.5→3.5 px/帧),要留的路越长。
	//   只在平台那一行上动:绝不按下(按着下会穿过石平台掉进岩浆),跳也不跳(平台只有一行,跳了落点不变,还会被打下去)。
	//   掉到平台下面了:有钩爪就朝头顶的平台钩回去。
	//   平台到头了(还剩 EndGuard 格):不再往前,站着打,喊一嗓子。
	//   12-04 #41:尽头外隔几格缺口还接着平台的跳过去接着退(WofArena.FarEnd);一路估"还能撑几秒 vs 还要打几秒",不够就报 wof_platform 事件;快到头先补血。
	//   12-04 #49:人就在平台旁边、不在平台上(召完滑下平台头)→ 寻路回平台再退(Rejoin)。
	//
	// 肉山死了:LootPickup 以肉山最后的位置放大圈子捡战利品。
	// 走位(Dodge)全程让出来(StateSnapshotPlayer:WofFight.On → Dodge.YieldForWork),两边抢方向键 1103 就把人带出了桥尾
	public static class WofFight
	{
		public static bool On;
		public static string Phase = "off";   // off waiting fighting done
		public static string LastNote = "";

		// 离肉山边缘想留的格数:满血 42,空血 54(再远肉山中心超出射程 Combat.AttackCells=59,打不到)。11-17 第一场 24 格时饿鬼咬了两口(边距 22~26);12-03 传奇档 30~44 还是被小鬼推回到 6 格(主播:距离再拉远)
		const int MinWant = 42, MaxWant = 54;
		const int Slack = 8;                    // 比 want 远这么多就站住等它
		// 躲激光:肉山眼睛的激光(弹幕 83)朝人现在的位置直线飞。照这个速度再过 DodgeMin~DodgeMax 帧
		// 离人中心不到 DodgeR px 就起跳(人高 42px,一跳 10 帧抬 40px 左右),平台只有一行,跳了还落回来
		// 11-17 主播:'多调整躲避激光算法'。窗口放宽到 2~20 帧、离身 34px 都算要中(人 20x42,激光本身也有宽度)
		const int DodgeMin = 2, DodgeMax = 20;
		const float DodgeR = 34f;
		const int DashBehind = 6;               // 比想要的近这么多格就用克苏鲁护盾冲刺往外拉
		const int DashRoom = 20;                // 前面平台至少还有这么多格才冲(一冲十几格,别冲出平台)
		static int _dashes, _armCheck, _jumpHold;
		const int JumpHold = 15;

		// 人站在肉山平台上、肉山出来了 → 自动开打(11-17 联机:召唤那一步报'丢不出去'但娃娃已进岩浆,打肉山模式没开,人站着被推死)。
		// 两个人都适用,不用再单独发 /woffight
		public static void AutoArm(Player p)
		{
			if (On || p == null || !p.active || p.dead) return;
			if (++_armCheck % 15 != 0) return;
			if (FindWof() < 0 || !WofArena.OnPlatform(p)) return;
			Set(true, "平台上见到肉山");
		}
		const int EndGuard = 4;                 // 离平台尽头还剩这么几格就不往前了
		const int LootFocusTicks = 60 * 60;

		static bool _engaged, _endWarned, _fleeing, _hardAtStart;
		static int _frames, _belowFrames, _lastLog, _lastLife, _lastMax, _jumps;
		static Vector2 _wofLastCenter;

		// ===== 12-04 #41:平台够不够用 =====
		// 第七把边距稳在 40~50,可跑到平台头肉山还剩一半;第八把肉山死时离尽头只差 20 格。
		// 每秒记一次 (肉山血, 肉山 X),按最近 SampleWindow 秒算:团队秒伤 = 掉的血 ÷ 秒数,肉山速度 = 走的格数 ÷ 秒数(和它现在的速度取大的)。
		// 还能撑几秒 = (人到尽头的格数 + 边距) ÷ 肉山速度,还要打几秒 = 剩余血 ÷ 秒伤。打不完 → 报警一次;离到头不到 FinalWarnSecs 秒还打不完再报最后一次
		const int SampleEvery = 60, SampleWindow = 20, MinSamples = 10, FinalWarnSecs = 15;
		const float ShortRatio = 0.95f;
		const int EndSoonSecs = 8, EndSoonCells = 20;   // 离到头这么近就算"快到头"(先补血)
		static readonly System.Collections.Generic.Queue<(uint at, int life, float x)> _wofSamples = new();
		static uint _nextSample;
		static bool _shortWarned, _shortFinal, _endSoonNoted;
		static int _dps = -1, _secsToEnd = -1, _killSecs = -1, _roomCells = -1, _gapLog;
		static float _cellsPerSec;
		// 这一场站过的平台(行、两头,跳过缺口接上的也算)
		static int _deckRow = -1, _deckX0, _deckX1;
		// FarEnd 半秒算一次
		static uint _farAt = uint.MaxValue;
		static int _farRow, _farEnd, _farDir, _farVal;

		static int FarEndCached(int row, int end, int dir)
		{
			if (_farAt != uint.MaxValue && Main.GameUpdateCount - _farAt < 30 && _farRow == row && _farEnd == end && _farDir == dir) return _farVal;
			_farAt = Main.GameUpdateCount; _farRow = row; _farEnd = end; _farDir = dir;
			_farVal = WofArena.FarEnd(row, end, dir);
			if (_farVal != end) DiagLog.Write($"[wof-fight] 平台在 {end} 列断了,隔着缺口还接着,真正的尽头在 {_farVal} 列(第 {row} 行)");
			return _farVal;
		}

		static void PlatformBudget(NPC wof, int cx, int endX, int edge, int flee)
		{
			uint now = Main.GameUpdateCount;
			if (now >= _nextSample)
			{
				_nextSample = now + SampleEvery;
				_wofSamples.Enqueue((now, wof.life, wof.Center.X));
				while (_wofSamples.Count > SampleWindow) _wofSamples.Dequeue();
			}
			_roomCells = System.Math.Max(0, (endX - cx) * flee) + System.Math.Max(0, edge);
			if (_wofSamples.Count < MinSamples) return;
			var first = _wofSamples.Peek();
			uint dt = now - first.at;
			if (dt < 60) return;
			float dps = (first.life - wof.life) / (dt / 60f);
			float pxPerFrame = System.Math.Max(System.Math.Abs(wof.Center.X - first.x) / dt, System.Math.Abs(wof.velocity.X));
			_cellsPerSec = pxPerFrame * 60f / 16f;
			_dps = (int)dps;
			_secsToEnd = _cellsPerSec > 0.1f ? (int)(_roomCells / _cellsPerSec) : -1;
			_killSecs = dps > 1f ? (int)(wof.life / dps) : -1;
			bool shortOf = _secsToEnd >= 0 && (_killSecs < 0 || _killSecs > _secsToEnd * ShortRatio);
			if (!shortOf) return;
			if (!_shortWarned) { _shortWarned = true; EmitPlatform("short", wof, flee); }
			else if (!_shortFinal && _secsToEnd <= FinalWarnSecs) { _shortFinal = true; EmitPlatform("final", wof, flee); }
		}

		// 报给解说/agent:日志 + 游戏里一行 + 事件 wof_platform(kind = short 打不完 / final 快到头还打不完 / end 到头了)
		static void EmitPlatform(string kind, NPC wof, int flee)
		{
			string dir = flee > 0 ? "东" : "西";
			string kill = _killSecs < 0 ? (_dps < 0 ? "秒伤还没测出来" : "基本打不动") : $"照现在每秒 {_dps} 还要 {_killSecs} 秒";
			string msg = kind == "end"
				? $"平台到{dir}头了,肉山还剩 {wof.life}/{wof.lifeMax},{kill}"
				: $"平台不够:离{dir}头还能退 {_roomCells} 格,肉山每秒推 {_cellsPerSec:0.0} 格,约 {_secsToEnd} 秒到头;肉山还剩 {wof.life}/{wof.lifeMax},{kill}";
			string advice = kind == "end"
				? "已经没路退了:站着打、到头前补过血;被贴脸会往肉山身上冲"
				: "加输出(增益药/换高伤武器/队友一起打眼睛),或者下一把把平台往这头接长;到头前会自动补血";
			if (kind != "end") LastNote = msg;
			DiagLog.Write($"[wof-fight] {(kind == "final" ? "最后提醒 " : "")}{msg}。{advice}");
			Chatter.Say($"[打肉山] {msg}", 255, 160, 120);
			EventBus.Emit("wof_platform", "{\"kind\":\"" + kind + "\",\"life\":" + wof.life + ",\"life_max\":" + wof.lifeMax
				+ ",\"dps\":" + _dps + ",\"kill_sec\":" + _killSecs + ",\"room_cells\":" + _roomCells + ",\"secs_to_end\":" + _secsToEnd
				+ ",\"wof_cells_per_sec\":" + _cellsPerSec.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
				+ ",\"message\":\"" + HttpServerSystem.JsonEscPublic(msg) + "\",\"advice\":\"" + HttpServerSystem.JsonEscPublic(advice) + "\"}");
		}

		// ===== 12-04 #49:人在平台旁边、不在平台上 → 寻路回平台 =====
		// /wof_summon 召完克在 (2136,1669):平台 2140~4253、第 1660 行,人在西头外 4 格、平台下面 9 行站着,
		// 以前 DeckRow=-1 就直接 return,脚一动不动,第一次采样边距 15。现在:离平台两头 RejoinNear 格内、平台上 30 行到下面 RejoinNear 行内站稳了,
		// 寻路(RecedingNav Stand)到平台那一行上,往背离肉山那边、离人/尽头 RejoinIn 格的地方;回来了接着退。
		// 远了(死了在家复活)照旧不管,等 /wof_arena go。寻路走着时 WofFight.Tick 不跑(navigationOwns),走完下一帧接着管
		const int RejoinIn = 10, RejoinNear = 40, RejoinTries = 3, RejoinGap = 120;
		static int _rejoinTries;
		static uint _rejoinAt;
		static bool _rejoinNav;
		static void Rejoin(Player p, int cx, int cy, int flee)
		{
			if (_rejoinNav) return;
			int row, x0, x1;
			if (_deckRow > 0) { row = _deckRow; x0 = _deckX0; x1 = _deckX1; }
			else if (!WofArena.Extent(out _, out row, out x0, out x1) || row <= 0) return;
			if (cx < x0 - RejoinNear || cx > x1 + RejoinNear || cy < row - 30 || cy > row + RejoinNear) return;
			if (p.velocity.Y != 0f || p.grapCount > 0) return;   // 还在空中/挂着钩:掉下去的由 WofArena.Guard 钩回去,落稳了再说
			if (_rejoinTries >= RejoinTries || _rejoinAt != 0 && Main.GameUpdateCount - _rejoinAt < RejoinGap) return;
			_rejoinTries++; _rejoinAt = Main.GameUpdateCount;
			int tx = flee > 0 ? System.Math.Max(cx, x0) + RejoinIn : System.Math.Min(cx, x1) - RejoinIn;
			tx = System.Math.Clamp(tx, x0 + 2, x1 - 2);
			DiagLog.Write($"[wof-fight] 人({cx},{cy})不在平台上(平台第{row}行 {x0}~{x1}),寻路回 ({tx},{row - 1}) 第{_rejoinTries}次");
			if (_rejoinTries == 1) Chatter.Say("[打肉山] 不在平台上,先回平台", 255, 200, 120);
			RecedingNav.Start(tx, row - 1, RecedingNav.Mode.Stand);
			_rejoinNav = true;
		}

		// ===== 12-04 实测第三轮:打肉山时别的活的寻路往肉山那边走 → 全停 =====
		// 鱼在出生点有一单"清陷阱"的寻路还在算(规划超时),传到肉山平台后算完了,从平台往西去 (1879,1401),
		// 寻路占着脚时 WofFight.Tick 不跑(navigationOwns),骑着疾旋鼬一路冲进饿鬼和肉山,开打 10 秒就死了。
		// 直播里捡东西/清陷阱/挖矿这类自动的活同样会把人往肉山身上带。肉山在、人离肉山 GuardNear 格内,
		// 不是回平台那趟、目标在肉山那一边离肉山 GuardGoal 格内的寻路:Halt.All 停掉(在家复活走回来的远路不管)
		const int GuardNear = 120, GuardGoal = 60;
		static uint _guardNoted;
		public static void GuardNav(Player p)
		{
			if (!On || p == null || !p.active || p.dead || _rejoinNav || !RecedingNav.Active) return;
			int w = FindWof();
			if (w < 0) return;
			var wof = Main.npc[w];
			int side = wof.Center.X > p.Center.X ? 1 : -1;
			int face = (int)((side > 0 ? wof.position.X : wof.position.X + wof.width) / 16f);   // 肉山朝人那一面的列
			int cx = (int)(p.Center.X / 16f), gx = RecedingNav.RequestedWx;
			if ((face - cx) * side > GuardNear) return;              // 人离肉山远(在家复活往回走):不管
			if ((gx - cx) * side <= 0) return;                        // 目标在背离肉山那边:让它走
			if ((face - gx) * side > GuardGoal) return;               // 目标离肉山还远
			string owner = NavYield.NavOwner();
			string halted = Halt.All();
			if (Main.GameUpdateCount - _guardNoted > 120)
			{
				_guardNoted = Main.GameUpdateCount;
				DiagLog.Write($"[wof-fight] 打肉山时 {owner} 往肉山那边走(人 {cx} 列 → 目标 ({gx},{RecedingNav.RequestedWy}),肉山面在 {face} 列),全停:{halted}");
			}
		}

		// 以前扔雷管时手归这里;现在手一直归 Combat
		public static bool HoldsHand => false;

		public static void Toggle() => Set(!On, "切换");

		public static void Set(bool on, string why)
		{
			if (on == On) return;
			On = on;
			if (On)
			{
				_engaged = false; _endWarned = false; _fleeing = false; _frames = 0; _belowFrames = 0;
				_hardAtStart = Main.hardMode; _lastLife = 0; _lastMax = 0; _jumps = 0; _dashes = 0; _laserDashes = 0; _jumpHold = 0;
				var me = Main.LocalPlayer;
				Role = RoleOverride.Length > 0 ? RoleOverride : me != null && me.HasItem(ItemID.NightsEdge) ? "melee" : "ranged";
				_onlyWas = WeaponRotation.OnlyItem; _stage = ""; _clearFrames = 0; _clearDone = false; _homeTried.Clear();
				_wofSamples.Clear(); _nextSample = 0; _shortWarned = _shortFinal = _endSoonNoted = false; _dps = _secsToEnd = _killSecs = _roomCells = -1; _cellsPerSec = 0f;
				_deckRow = -1; _rejoinTries = 0; _rejoinAt = 0; _rejoinNav = false; _farAt = uint.MaxValue;
				DiagLog.Write($"[wof-fight] 分工 {Role}(永夜刃:{me?.HasItem(ItemID.NightsEdge)} 回旋镖:{me?.HasItem(ItemID.Flamarang)})");
				Phase = "waiting"; LastNote = "";
				DiagLog.Write($"[wof-fight] ON ({why})");
				Chatter.Say("[打肉山] 开", 120, 255, 120);
			}
			else
			{
				Phase = "off";
				WeaponRotation.OnlyItem = _onlyWas;
				if (_rejoinNav && RecedingNav.ActiveSelf) RecedingNav.Stop();
				_rejoinNav = false;
				DiagLog.Write($"[wof-fight] OFF ({why})");
				Chatter.Say("[打肉山] 关", 255, 200, 120);
			}
		}

		static int FindWof()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == NPCID.WallofFlesh) return i;
			return -1;
		}

		public static int WantEdge(int life, int max)
		{
			float f = max > 0 ? (float)life / max : 1f;
			if (f > 1f) f = 1f; else if (f < 0f) f = 0f;
			return (int)(MaxWant - (MaxWant - MinWant) * f + 0.5f);
		}

		// 平台那一行:记下的肉山平台优先;不在平台上就拿脚下那一行
		static int DeckRow(Player p, out int x0, out int x1)
		{
			if (WofArena.OnPlatform(p) && WofArena.CurrentExtent(p, out int row, out x0, out x1)) return row;   // 11-25 克 2:兴趣点对不上时按脚下实际平台
			x0 = int.MinValue; x1 = int.MaxValue;
			return -1;
		}

		public static void Tick()
		{
			if (!On) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) return;   // 联机时队友还在打,复活了再看(单机人一死肉山就走了,下面 w<0 收工)
			_frames++;

			int w = FindWof();
			if (w < 0)
			{
				if (!_engaged) return;   // 还没出来
				// 【打死的还是走了的】:人死光了肉山会离场(11-17 第一场 5834 血时人死了,以前照样报'肉山倒了')。
				// 第一次打死会开肉后(hardMode 变 true);或者最后看到它时血已经见底
				bool killed = !_hardAtStart && Main.hardMode || _lastMax > 0 && _lastLife <= _lastMax * 0.03f;
				Phase = killed ? "done" : "lost";
				if (killed)
				{
					LootPickup.Focus(_wofLastCenter, LootFocusTicks);
					DiagLog.Write($"[wof-fight] 肉山倒了,打了{_frames / 60}秒,跳了{_jumps}次躲激光、冲了{_dashes}次(躲激光{_laserDashes}次),去捡战利品");
					Chatter.Say("[打肉山] 肉山倒了,捡东西", 120, 255, 120);
				}
				else
				{
					LastNote = $"肉山离场了(最后看到 {_lastLife}/{_lastMax}),多半是人都死了";
					DiagLog.Write($"[wof-fight] {LastNote}");
					Chatter.Say($"[打肉山] {LastNote}", 255, 160, 120);
				}
				On = false;
				return;
			}
			var wof = Main.npc[w];
			_wofLastCenter = wof.Center;
			_lastLife = wof.life; _lastMax = wof.lifeMax;
			_engaged = true;
			Phase = "fighting";

			int side = wof.Center.X > p.Center.X ? 1 : -1;   // 肉山在哪边
			int flee = -side;
			float edgePx = System.Math.Abs(p.Center.X - wof.Center.X) - wof.width / 2f;
			int edge = (int)(edgePx / 16f);
			int want = WantEdge(wof.life, wof.lifeMax);
			// 分工(11-17 主播):近战那个先贴近清饿鬼,饿鬼少了换回旋镖打眼睛;远程那个照常远远地打
			string stage = RoleStage(p, out int lo, out int hi);
			if (lo > 0) want = lo;
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			int row = DeckRow(p, out int x0, out int x1);
			// 12-04 #41:这一场站过的平台记下来(跳过缺口到了 LivePlatform 认不出的那一段,也还算在平台上)
			if (row > 0)
			{
				if (_deckRow == row && x0 <= _deckX1 + WofArena.GapHop + 1 && x1 >= _deckX0 - WofArena.GapHop - 1)
				{ _deckX0 = System.Math.Min(_deckX0, x0); _deckX1 = System.Math.Max(_deckX1, x1); }
				else { _deckRow = row; _deckX0 = x0; _deckX1 = x1; }
				x0 = _deckX0; x1 = _deckX1;
			}
			else if (_deckRow > 0 && cy >= _deckRow - 8 && cy <= _deckRow - 1 && cx >= _deckX0 - 2 && cx <= _deckX1 + 2)
			{ row = _deckRow; x0 = _deckX0; x1 = _deckX1; }
			// 12-04 实测:鱼在竖井那列(3161)挂到绳上高出平台 9 行,判不在平台上起了回平台的寻路去 (3171,1659);
			// 一落地 FightBreak 让寻路停下打怪,这里照常往东退到 3257,寻路却还挂着,打完"接着走"又往西走回 3228,迎面撞上肉山 289 死了。
			// 人已经站回平台那一行(row > 0、脚着地)就把回平台的寻路停掉,别等它自己走完
			if (_rejoinNav && RecedingNav.Active && row > 0 && p.velocity.Y == 0f)
			{
				if (RecedingNav.ActiveSelf) RecedingNav.Stop();
				_rejoinNav = false; _rejoinTries = 0;
				DiagLog.Write($"[wof-fight] 人({cx},{cy})已经站回平台上,停掉回平台的寻路,接着退");
			}
			if (_rejoinNav && !RecedingNav.Active)
			{
				_rejoinNav = false;
				if (row > 0) _rejoinTries = 0;   // 回来了,下次再被打下去重新数
				DiagLog.Write($"[wof-fight] 回平台那趟结束({RecedingNav.LastStop}) 人({cx},{cy}) {(row > 0 ? "在平台上了,接着退" : "还不在平台上")}");
			}

			// 掉到平台下面了:WofArena.Guard 在前面已经甩钩爪了,这里不动脚
			if (WofArena.Falling) return;
			if (false && row > 0 && cy >= row && p.velocity.Y != 0f)
			{
				_belowFrames++;
				if (_belowFrames == 1) DiagLog.Write($"[wof-fight] 掉到平台下面了 人({cx},{cy}) 平台行{row},钩回去");
				int hx = cx + flee * 3;
				Cursor.AimPx(hx * 16f + 8f, row * 16f + 4f);
				p.controlHook = true;
				p.controlDown = false;
				return;
			}
			_belowFrames = 0;

			// 平台尽头
			int endX = flee > 0 ? x1 : x0;
			if (row > 0)
			{
				// 12-04 #41:尽头外面隔着几格缺口还接着平台的,接上算(见 WofArena.FarEnd),跑的时候跳过去
				endX = FarEndCached(row, endX, flee);
				if (flee > 0) _deckX1 = x1 = System.Math.Max(x1, endX); else _deckX0 = x0 = System.Math.Min(x0, endX);
			}
			bool atEnd = row > 0 && System.Math.Abs(endX - cx) <= EndGuard;
			if (atEnd && !_endWarned)
			{
				_endWarned = true;
				LastNote = $"平台到头了({endX}),肉山还剩{wof.life}/{wof.lifeMax}";
				DiagLog.Write($"[wof-fight] {LastNote}");
				Chatter.Say($"[打肉山] {LastNote}", 255, 160, 120);
				EmitPlatform("end", wof, flee);
			}
			if (row > 0) PlatformBudget(wof, cx, endX, edge, flee);

			// 带迟滞的退:近于 want 起跑,一直跑到 want+Slack/2 才停,远于 want+Slack 往回不走(站住等它推过来)
			if (Role == "melee" && stage is "清饿鬼" or "砍贴身饿鬼")
			{
				// 近战按【最近的饿鬼】保持距离(11-17 主播:'鱼没有正确与饿鬼保持距离'。原来只看肉山边距,站着让饿鬼贴脸,被击退进岩浆)。
				// 饿鬼进 MeleeHungryMin 格或者离肉山边不到 lo 格就退;饿鬼在 MeleeHungryMin+3 格外、肉山边 hi 格以上才停
				float hd = HungryDist(p);
				if (edge < lo || hd < MeleeHungryMin || edge < MeleeFloor) _fleeing = true;
				else if (edge >= hi && hd >= MeleeHungryMin + 3) _fleeing = false;
			}
			else if (edge < want) _fleeing = true;
			else if (edge >= (lo > 0 ? hi : want + Slack / 2)) _fleeing = false;

			p.controlDown = false;
			p.controlJump = false;
			// 不在平台上(联机时死了在家复活):脚不归这里管,等 /wof_arena go 坐直通车回来。
			// 12-04 #49:就在平台旁边(召完掉在平台头下面、被打下去落在下面的地上)站着的,寻路回平台上再接着退
			if (row < 0) { Rejoin(p, cx, cy, flee); return; }
			// 躲激光:起跳后按住跳 JumpHold 帧(原版按住跳那几帧匀速上升,只按一帧只是小跳一格,等于没躲)
			if (_jumpHold > 0) { p.controlJump = true; _jumpHold--; }
			else if (p.velocity.Y == 0f)
			{
				int how = LaserIncoming(p, flee);
				if (how == 1) { p.controlJump = true; _jumpHold = JumpHold; _jumps++; }
				// 跳躲不开的(斜着来的):克苏鲁护盾往背离肉山的方向冲(11-17 主播:'激光也可用克苏鲁盾躲'),顺带拉开距离
				else if (how == 2 && !atEnd && System.Math.Abs(endX - cx) > DashRoom)
				{
					if (p.mount.Active) p.mount.Dismount(p);
					else if (DashGuard.Request(p, flee, "冲刺躲激光")) { _dashes++; _laserDashes++; }
				}
			}
			if (_fleeing && !atEnd)
			{
				if (flee > 0) p.controlRight = true; else p.controlLeft = true;
				// 克苏鲁护盾冲刺拉开(11-17 主播提醒):比想要的近 DashBehind 格以上、前面平台还够冲一段、站在平台上才冲
				// 主播:史莱姆坐骑走得比走路快,但冲刺要先下坐骑。平时骑着退,要冲的时候先下来、下一帧再冲,冲完 1.5 秒再骑上
				bool needDash = edge < want - DashBehind && System.Math.Abs(endX - cx) > DashRoom;
				if (needDash && p.mount.Active && !Chillet.Riding(p) && p.dashDelay == 0 && DashGuard.DashTypeSeen != 0)
				{
					p.mount.Dismount(p); _remountAt = _frames + 90;
					DiagLog.Write($"[wof-fight] 下坐骑准备冲刺 边距{edge}/想要{want}");
				}
				// 空中也冲(11-17:鱼跳着躲激光时人在半空,原来要求站地上,冲不出去,边距 11→0 被贴脸)
				else if (needDash && DashGuard.Request(p, flee, $"冲刺拉开肉山 边距{edge}/想要{want}")) { _dashes++; _remountAt = _frames + 90; }
				// (11-17 试过骑史莱姆退,两人都掉进岩浆,主播:先不要史莱姆。只保留'骑着就先下来再冲')
				// 前面挡着一格高的东西(平台上有块)才跳;平台一行平的不跳
				var (bl, br) = Predicates.BodyCols(p);
				int fcol = flee > 0 ? br + 1 : bl - 1;
				if (p.velocity.Y == 0f && Predicates.IsWall(fcol, cy)) p.controlJump = true;
				// 12-04 #41:身前平台断了、后面还接着(endX 在缺口那边):按住跳过去(按 JumpHold 帧,只按一帧是小跳,过不去)
				else if (p.velocity.Y == 0f && _jumpHold == 0 && !Predicates.IsGround(fcol, row) && (endX - fcol) * flee > 2)
				{
					p.controlJump = true; _jumpHold = JumpHold;
					if (_frames - _gapLog > 60) { _gapLog = _frames; DiagLog.Write($"[wof-fight] 平台在 {fcol} 断了,跳过缺口(后面接到 {endX})"); }
				}
			}
			else if (atEnd && edge < 8)
			{
				// 尽头被贴脸:只能往肉山身上冲过去(穿过去后它照样往前推,会被舌头拉回来,但总比站着被嘴咬强)
				if (side > 0) p.controlRight = true; else p.controlLeft = true;
			}

			// 喝药(SurvivalReflex 也喝,这里再兜一层并记账:11-17 第一场血一路掉到 0,日志里看不出喝没喝)
			// 12-04 #41:这里以前不管"召唤物材料先留着"(SurvivalReflex.SkipReserved),第七把 310/400 就把瓶装蜂蜜喝了,
			// 药水病 60 秒,23 秒后在平台断口被肉山撞 255,掉到 38 血喝不了药,残血被火球打死。现在跟保命反射一样:只剩召唤物材料时 25% 以下才喝
			// 12-04 实测:挑到蜂蜜(召唤物材料)时换身上别的药(SurvivalReflex.HealItem);只剩召唤物材料才按 25% 留着(那时 pot 是 null)
			var pot = p.potionDelay == 0 ? SurvivalReflex.HealItem(p) : null;
			// 快到平台尽头(还有 EndSoonSecs 秒或 EndSoonCells 格):到头肯定要挨饿鬼和肉山,趁还没贴上把血补上去(浪费不到两成药量才喝)
			int ahead = row > 0 ? (endX - cx) * flee : 999;
			bool endSoon = row > 0 && (_secsToEnd >= 0 && _secsToEnd <= EndSoonSecs || ahead <= EndSoonCells);
			int heal = pot != null ? p.GetHealLife(pot, true) : 0;
			bool topUp = endSoon && heal > 0 && p.statLife + heal * 0.8f <= p.statLifeMax2;
			if (endSoon && !_endSoonNoted)
			{
				_endSoonNoted = true;
				DiagLog.Write($"[wof-fight] 快到平台尽头了:前面还剩{ahead}格,约{_secsToEnd}秒到头;血{p.statLife}/{p.statLifeMax2} 药水病{p.potionDelay / 60}秒 {(pot != null ? pot.Name + "回" + heal : "没药")},{(topUp ? "先补血" : "血够/喝不了,不补")}");
			}
			if (pot != null && (p.statLife <= SurvivalReflex.HealLine(p) || topUp))
			{
				int before = p.statLife;
				PotionLog.By(topUp && p.statLife > SurvivalReflex.HealLine(p) ? "自动战斗(肉山战·平台快到头先补血)" : "自动战斗(肉山战)", () => SurvivalReflex.QuickHeal(p));
				DiagLog.Write($"[wof-fight] 喝药 {pot.Name} 血{before}→{p.statLife} 药水病{p.potionDelay / 60}秒{(topUp ? " (平台快到头)" : "")}");
			}

			if (_frames - _lastLog >= 120)
			{
				_lastLog = _frames;
				DiagLog.Write($"[wof-fight] 边距={edge}(想要{want}) {(_fleeing ? "退" : "站")} 人({cx},{cy}) 肉山{wof.life}/{wof.lifeMax} 血{p.statLife}/{p.statLifeMax2} 药水病{p.potionDelay / 60}秒");
			}
		}

		// 激光要不要跳着躲(11-17 主播:'继续优化一下激光')。
		// 逐帧往前推 DodgeMax 帧:激光按自己的速度走,人横着按现在的速度走;竖着两种情况 —— 不跳(站在平台上不动)、
		// 跳(原版:起跳 vy=-jumpSpeed,按住跳的 15 帧里匀速上升,之后每帧 +0.4 重力)。
		// 用碰撞框判中(人 20x42 + 激光半宽 + 余量 LaserPad):不跳会中、跳了能躲开才跳;跳了也躲不开(斜着从上面来)就不跳
		const float LaserPad = 4f;
		// 0 = 不会中,1 = 跳能躲开,2 = 跳躲不开但往 flee 冲刺能躲开(冷却好了才算)
		static int _laserDashes;
		static int LaserIncoming(Player p, int flee)
		{
			bool dashReady = DashGuard.DashTypeSeen != 0 && p.dashDelay == 0;
			int result = 0;
			float jv = Player.jumpSpeed * p.jumpSpeedBoost;
			if (jv < 5f) jv = 5.01f;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!pr.active || !pr.hostile || pr.type != ProjectileID.EyeLaser) continue;
				if (pr.velocity.LengthSquared() < 1f) continue;
				bool hitStay = false, hitJump = false, hitDash = false;
				float jy = 0f, jvy = -jv, dx = 0f, dvx = 13f;
				for (int t = 1; t <= DodgeMax; t++)
				{
					Vector2 lc = pr.Center + pr.velocity * t;
					float px = p.Center.X + p.velocity.X * t;
					// 冲刺那条:克苏鲁护盾起冲约 13px/帧,之后逐帧减速(按 0.92 衰减近似)
					dx += dvx; dvx *= 0.92f;
					float pxDash = p.Center.X + flee * dx;
					// 跳的那条:前 JumpHold 帧匀速上升,之后加重力
					if (t > JumpHold) jvy += 0.4f;
					jy += jvy;
					float hw = p.width / 2f + pr.width / 2f + LaserPad, hh = p.height / 2f + pr.height / 2f + LaserPad;
					if (System.Math.Abs(lc.X - pxDash) < hw && System.Math.Abs(lc.Y - p.Center.Y) < hh) hitDash = true;
					bool xHit = System.Math.Abs(lc.X - px) < hw;
					if (!xHit) continue;
					if (System.Math.Abs(lc.Y - p.Center.Y) < hh && t >= DodgeMin) hitStay = true;
					if (System.Math.Abs(lc.Y - (p.Center.Y + jy)) < hh) hitJump = true;
				}
				if (!hitStay) continue;
				if (!hitJump) { result = 1; break; }
				if (dashReady && !hitDash) { result = 2; continue; }
				if (_frames - _laserLog > 60) { _laserLog = _frames; DiagLog.Write($"[wof-fight] 激光跳和冲都躲不开(激光速度 {pr.velocity.X:0.#},{pr.velocity.Y:0.#})"); }
			}
			return result;
		}
		static int _laserLog;

		// ===== 分工(11-17 主播)=====
		// 近战(身上有永夜刃,一般是鱼):饿鬼多于 HungryLeft 只时拿永夜刃贴近清饿鬼(离肉山边 MeleeLo~MeleeHi 格);
		//   清到只剩 HungryLeft 只以下换烈焰回旋镖打肉山眼睛(BoomLo~BoomHi 格)。
		// 远程(Claude):有饿鬼打最近的饿鬼,没有就打眼睛;武器自己挑,距离照常 30~44。
		// 目标由 Combat.Worst 开头问 PickTarget,武器用 WeaponRotation.OnlyItem 锁(收工还原)
		public static string Role = "", RoleOverride = "";
		const int HungryLeft = 2;
		// 11-17 第四场:贴到 4~12 格清饿鬼,13 秒掉 340 血死了两次;饿鬼打掉还会补上来(11→2→5→10),一直清不完。
		// 改成:开场清一轮(最多 ClearSecs 秒,或者第一次清到只剩 HungryLeft 只),之后一直回旋镖打眼睛,饿鬼贴到 MeleeReach 格内才换永夜刃砍它
		// 主播:'永夜刃距离较长,不要和饿鬼贴脸过近'。清饿鬼离肉山边 10~16 格,贴身饿鬼 7 格内才换刀
		const int MeleeLo = 12, MeleeHi = 18, BoomLo = 18, BoomHi = 24;   // 回旋镖段 16~22 时饿鬼咬了 6 口,往外挪 2 格
		const float MeleeHungryMin = 4f;   // 永夜刃够得远,饿鬼别进这么多格
		const int MeleeFloor = 14;         // 近战不管哪个阶段,离肉山边少于这么多格一律先退(11-17 砍贴身饿鬼时边距 11→0 被贴死)

		// 最近一只饿鬼横着离人几格(看不见的也算,它们会穿过来)。没有 = 很大
		static float HungryDist(Player p)
		{
			float best = 999f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.life <= 0 || n.type is not (NPCID.TheHungry or NPCID.TheHungryII)) continue;
				float d = (System.Math.Abs(n.Center.X - p.Center.X) - n.width / 2f) / 16f;
				if (System.Math.Abs(n.Center.Y - p.Center.Y) < 8 * 16 && d < best) best = d;
			}
			return best;
		}
		const int ClearSecs = 15, MeleeReach = 7, RangedHungryCells = 20;
		static int _remountAt;
		static int _onlyWas, _clearFrames;
		static bool _clearDone;
		static string _stage = "";

		// 离人 cells 格内最近的饿鬼(看得见的)。没有 = -1
		static int NearestHungry(Player p, int cells)
		{
			int best = -1; float bd = cells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.life <= 0 || n.type is not (NPCID.TheHungry or NPCID.TheHungryII)) continue;
				float d = Vector2.Distance(n.Center, p.Center);
				if (d < bd && Combat.CanSeeTarget(p, n)) { bd = d; best = i; }
			}
			return best;
		}

		// 地狱里放远程弹幕的小怪:火焰小鬼(火球)、恶魔/巫毒恶魔(镰刀)
		const int ImpCells = 20;
		static bool IsImp(NPC n) => n.type is NPCID.FireImp or NPCID.Demon or NPCID.VoodooDemon;
		static int NearestImp(Player p, int cells)
		{
			int best = -1; float bd = cells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.life <= 0 || n.friendly || !IsImp(n)) continue;
				float d = Vector2.Distance(n.Center, p.Center);
				if (d < bd && Combat.CanSeeTarget(p, n)) { bd = d; best = i; }
			}
			return best;
		}

		// 远程分工打肉山时不挑鞭子(WeaponRotation.Fits 问这里)
		public static bool NoWhips => On && Role == "ranged" && FindWof() >= 0;

		static int CountHungry()
		{
			int n = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type is NPCID.TheHungry or NPCID.TheHungryII && Main.npc[i].life > 0) n++;
			return n;
		}

		// 12-04 实测:锁武器以前看 p.HasItem(整个背包),克的恶魔之镰在背包第 30 格,锁上了它,可选武器只看快捷栏 0~9,
		// 「只用指定武器」一把都挑不出来,整场 190 秒一枪没开(fire 日志一直 按0 开枪0)。
		// 现在:在快捷栏才锁;在背包里就搬上快捷栏一次(每场每种只搬一次,免得和武器优先表来回挤),搬不上就不锁、照常自己挑
		static readonly System.Collections.Generic.HashSet<int> _homeTried = new();
		static bool OnHotbar(Player p, int type)
		{
			for (int i = 0; i < 10; i++) if (p.inventory[i]?.type == type && p.inventory[i].stack > 0) return true;
			if (!_homeTried.Add(type)) return false;
			for (int i = 10; i < 50; i++)
			{
				if (p.inventory[i]?.type != type || p.inventory[i].stack <= 0) continue;
				int h = PlaceAction.HomeSlot(i);
				bool ok = h is >= 0 and < 10 && p.inventory[h].type == type;
				DiagLog.Write($"[wof-fight] {Lang.GetItemNameValue(type)} 在背包第{i}格,{(ok ? $"搬上快捷栏第{h}格,锁它" : "快捷栏腾不出格,不锁,自己挑武器")}");
				return ok;
			}
			return false;
		}

		// 这一帧该干什么、离肉山边想留多少(lo..hi,lo=0 表示照常按血量)
		static string RoleStage(Player p, out int lo, out int hi)
		{
			lo = hi = 0;
			string st;
			int only = 0;
			if (Role == "melee")
			{
				if (!_clearDone && (CountHungry() <= HungryLeft || ++_clearFrames > ClearSecs * 60)) _clearDone = true;
				if (!_clearDone && OnHotbar(p, ItemID.NightsEdge)) { st = "清饿鬼"; lo = MeleeLo; hi = MeleeHi; only = ItemID.NightsEdge; }
				else if (NearestHungry(p, MeleeReach) >= 0 && OnHotbar(p, ItemID.NightsEdge)) { st = "砍贴身饿鬼"; lo = BoomLo; hi = BoomHi; only = ItemID.NightsEdge; }
				else if (OnHotbar(p, ItemID.Flamarang)) { st = "回旋镖打眼"; lo = BoomLo; hi = BoomHi; only = ItemID.Flamarang; }
				else st = "打眼";
			}
			// 12-03 直播:传奇肉山四把都是二十几秒团灭,鱼复盘'火焰小鬼一拥而上、火球一下带走'。远程分工先打 ImpCells 格内看得见的小鬼/恶魔
			// (血少、一两下就掉,留着它一直放火球/镰刀),没有了再按原来的饿鬼 → 眼睛
			else
			{
				st = NearestImp(p, ImpCells) >= 0 ? "打小鬼" : NearestHungry(p, RangedHungryCells) >= 0 ? "打饿鬼" : "打眼";
				// 12-04 第七把:边距拉到 42~54 后 134 秒全用烈焰火鞭(跟鼠标的单发法术,一次只能飞一发,隔四十多格飞得慢),
				// 每秒 175,肉山跑完两千格平台还剩一半(主播:小克 dps 不够)。有恶魔之镰就锁它:连发、穿透,隔得远照样一串串打到墙
				if (OnHotbar(p, ItemID.DemonScythe)) only = ItemID.DemonScythe;
			}
			WeaponRotation.OnlyItem = only > 0 ? only : _onlyWas;
			if (st != _stage) { DiagLog.Write($"[wof-fight] {Role} 换阶段 {_stage}→{st} 饿鬼剩{CountHungry()} 武器={(only > 0 ? Lang.GetItemNameValue(only) : "自己挑")}"); _stage = st; }
			return st;
		}

		// Combat.Worst 开头问这里:打肉山时打谁。-1 = 交回 Combat 自己挑
		public static int PickTarget(Player p, out int cx, out int cy, out int dist)
		{
			cx = cy = dist = 0;
			if (!On || p == null || FindWof() < 0) return -1;
			if (_stage == "打小鬼")
			{
				int imp = NearestImp(p, ImpCells);
				if (imp >= 0)
				{
					var ti = Main.npc[imp];
					cx = (int)(ti.Center.X / 16f); cy = (int)(ti.Center.Y / 16f);
					dist = System.Math.Abs(cx - (int)(p.Center.X / 16f)) + System.Math.Abs(cy - (int)(p.Center.Y / 16f));
					return imp;
				}
			}
			bool wantHungry = _stage is "清饿鬼" or "打饿鬼" or "砍贴身饿鬼";
			int best = -1; float bestD = float.MaxValue;
			for (int pass = 0; pass < 2 && best < 0; pass++)
			{
				bool hungry = pass == 0 ? wantHungry : !wantHungry;
				for (int i = 0; i < Main.maxNPCs; i++)
				{
					var n = Main.npc[i];
					if (!n.active || n.life <= 0 || n.dontTakeDamage) continue;
					bool isH = n.type is NPCID.TheHungry or NPCID.TheHungryII;
					bool isEye = n.type == NPCID.WallofFleshEye;
					if (hungry ? !isH : !isEye) continue;
					if (!Combat.CanSeeTarget(p, n)) continue;
					float d = Vector2.Distance(n.Center, p.Center);
					if (d < bestD) { bestD = d; best = i; }
				}
			}
			if (best < 0) return -1;
			var t = Main.npc[best];
			cx = (int)(t.Center.X / 16f); cy = (int)(t.Center.Y / 16f);
			dist = System.Math.Abs(cx - (int)(p.Center.X / 16f)) + System.Math.Abs(cy - (int)(p.Center.Y / 16f));
			return best;
		}

		public static string StatusJson()
		{
			int w = FindWof();
			var sb = new System.Text.StringBuilder();
			sb.Append("{\"on\":").Append(On ? "true" : "false")
			  .Append(",\"phase\":\"").Append(Phase).Append('"')
			  .Append(",\"engaged\":").Append(_engaged ? "true" : "false")
			  .Append(",\"seconds\":").Append(_frames / 60)
			  .Append(",\"fleeing\":").Append(_fleeing ? "true" : "false")
			  .Append(",\"role\":\"").Append(Role).Append("\",\"stage\":\"").Append(_stage).Append('"')
			  .Append(",\"hungry\":").Append(CountHungry());
			if (w >= 0)
			{
				var wof = Main.npc[w];
				var p = Main.LocalPlayer;
				sb.Append(",\"wof\":{\"life\":").Append(wof.life).Append(",\"life_max\":").Append(wof.lifeMax);
				if (p != null) sb.Append(",\"edge\":").Append((int)((System.Math.Abs(p.Center.X - wof.Center.X) - wof.width / 2f) / 16f))
					.Append(",\"want\":").Append(WantEdge(wof.life, wof.lifeMax));
				sb.Append('}');
			}
			else sb.Append(",\"wof\":null");
			sb.Append(",\"on_platform\":").Append(WofArena.OnPlatform(Main.LocalPlayer) ? "true" : "false");
			// 11-25 克 2:按哪条平台算的(记下的兴趣点 / 脚下实际扫出来的),两头在哪
			if (WofArena.CurrentExtent(Main.LocalPlayer, out int prow, out int px0, out int px1))
				sb.Append(",\"platform\":{\"row\":").Append(prow).Append(",\"x0\":").Append(px0).Append(",\"x1\":").Append(px1)
				  .Append(",\"from\":\"").Append(WofArena.Extent(out _, out int srow, out int sx0, out int sx1) && srow == prow && sx0 == px0 && sx1 == px1 ? "poi" : "live").Append("\"}");
			// 12-04 #41:平台够不够(-1 = 样本还不够)
			sb.Append(",\"budget\":{\"room_cells\":").Append(_roomCells).Append(",\"secs_to_end\":").Append(_secsToEnd)
			  .Append(",\"dps\":").Append(_dps).Append(",\"kill_sec\":").Append(_killSecs)
			  .Append(",\"wof_cells_per_sec\":").Append(_cellsPerSec.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
			  .Append(",\"warned\":").Append(_shortWarned ? "true" : "false").Append('}');
			if (_rejoinNav) sb.Append(",\"rejoining\":true");
			sb.Append(",\"note\":\"").Append(LastNote.Replace("\"", "'")).Append("\"}");
			return sb.ToString();
		}
	}

	public class WofFightCommand : ModCommand
	{
		public override CommandType Type => CommandType.Chat;
		public override string Command => "woffight";
		public override string Description => "在肉山平台上边退边打肉山";
		public override string Usage => "/woffight [on|off]";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			string a = args.Length > 0 ? args[0].ToLowerInvariant() : "";
			if (a is "on" or "开") WofFight.Set(true, "聊天命令");
			else if (a is "off" or "关") WofFight.Set(false, "聊天命令");
			else WofFight.Toggle();
		}
	}
}
