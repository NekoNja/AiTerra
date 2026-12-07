using System.Linq;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 赶路时怪贴过来就先停下打,打完接着走。走位平时让给导航,人一路挨打不躲,
	// 1101 走地下沙漠 200 血被磨死在半路。导航任务不取消,打完从人现在的位置重新规划。
	// 怪打不完时不能一直耗着:打够一段先走一段
	public static class FightBreak
	{
		const int FoeCells = 8;
		const int BossCells = 40;
		const int QuietTicks = 30;
		const int MaxBreakTicks = 60 * 20;
		const int MoveOnTicks = 60 * 6;
		// 【打完先走一段】(11-08 直播日食:怪一直不断,走两步停一下)。接着走之后这么久里,只有贴到 CloseCells 格内的才再停
		const int RepauseCooldown = 90;
		const int CloseCells = 4;
		// 【宝箱怪追着就别走】(11-08 直播:神圣宝箱怪蹦出 8 格,导航就接着挖窄道,人在窄道里被追着打死)。
		// 醒着的宝箱怪 ChaserCells 格内看得见就停;停着时它还在 ChaserHoldCells 格内(看得见,或 ChaserNearCells 格内看不见)就不接着走,
		// "打够 20 秒先走一段"也不用(走就是背对着它挨打),最多耗 ChaserMaxBreakTicks
		const int ChaserCells = 24, ChaserHoldCells = 30, ChaserNearCells = 15;
		const int ChaserMaxBreakTicks = 60 * 60;

		static int _quiet, _ticks, _moveOn, _cool;

		// 【boss 在场】(11-19 联机第五天 鱼 bug 1:机械骷髅王 88 秒里狩猎 /hunt 发了 34 次寻路去打机械锯/机械钳,
		// 这里每次又停下让给战斗,战斗日志每 2 秒一对 nav_pause/nav_resume,走位和寻路来回抢脚,打不到本体)。
		// 离人 BossPlayCells 格内有活着的真 boss(npc.boss,或体节/部件的 realLife 指向 boss)就算 boss 在场:
		//   - 狩猎/守护/站桩巡逻/自动补给/捡特殊怪掉落这些【自动】寻路一律不发、正在跑的停掉,只留走位(各模块自己问这里);
		//   - agent 自己发的寻路(tb_nav 回场地、坐晶塔撤)照跑,但停下打/接着走加滞回(见 Tick),不再 2 秒一切
		public const int BossPlayCells = 150;
		public static bool BossInPlay(Player p) => BossInPlay(p, out _);
		public static bool BossInPlay(Player p, out NPC boss)
		{
			boss = null;
			if (p == null || !p.active) return false;
			float best = BossPlayCells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.life <= 0 || n.friendly || n.townNPC) continue;
				bool real = n.boss || n.realLife >= 0 && n.realLife < Main.maxNPCs && Main.npc[n.realLife].active && Main.npc[n.realLife].boss;
				if (!real) continue;
				float d = Vector2.Distance(n.Center, p.Center);
				if (d > best) continue;
				best = d; boss = n.realLife >= 0 && n.realLife < Main.maxNPCs && Main.npc[n.realLife].boss ? Main.npc[n.realLife] : n;
			}
			return boss != null;
		}

		// 现在的导航是不是 agent 主动发的(tb_nav、give、loot_go……),不是狩猎/守护/站桩/捡特殊怪掉落这些自动发的
		static bool AutoNav() => HuntMode.OwnsNav || Guard.OwnsNav || Farm.OwnsNav || FightLoot.Active;

		// boss 战里的滞回:停下以后 boss 连续这么久看不见/不在 40 格内才接着走;接着走之后这么久里只有 boss 贴到 BossCloseCells 格内才再停
		const int BossQuietTicks = 120, BossRepauseCooldown = 60 * 5, BossCloseCells = 12;
		static bool _bossPause;

		public static void Tick(Player p)
		{
			if (_moveOn > 0) _moveOn--;
			if (_cool > 0) _cool--;
			if (!NavRunner.IsActive || Manual.On || p.dead) { _ticks = 0; return; }
			// 撒旦军队赶去回防/转边:路上不停下打(Combat 照样边走边开火)。主播 11-09:"我需要能及时回防"
			if (Dd2Defense.Rushing) { if (NavRunner.FightPaused) NavRunner.ResumeAfterFight(); _ticks = 0; return; }
			// 定点狩猎碰到硬边界往回赶(11-26,见 HuntAnchor.cs):路上不停下打,Combat 照样边走边开火
			if (HuntMode.LeashRushing) { if (NavRunner.FightPaused) NavRunner.ResumeAfterFight(); _ticks = 0; return; }
			// 敲了球茎往场地跑:世纪之花追着也不停下(停下就在半路打了),Combat 照样边走边开火(11-09 主播:"挖掉远处的世纪之花,然后跑回来")
			if (PlanteraLure.Rushing) { if (NavRunner.FightPaused) NavRunner.ResumeAfterFight(); _ticks = 0; return; }
			// 残血回城找护士、坐晶塔这类撤退:boss 追着也不停下(停下就是在半路挨打)
			if (NurseRetreat.Active || PylonTravel.IsRunning) { if (NavRunner.FightPaused) NavRunner.ResumeAfterFight(); _ticks = 0; return; }
			// 拜月教徒在窄洞里,往开阔处/战斗平台撤(11-28 G4,Jev/Fight/CultistPull.cs):教徒追着也不停下,停下就又在洞里打不到它
			if (CultistPull.Rushing) { if (NavRunner.FightPaused) NavRunner.ResumeAfterFight(); _ticks = 0; return; }
			// 特殊怪一直记(边走边打打死的也算),死了的攒进 _kills,能停的时候去捡
			TrackSpecials(p);
			bool bossOn = BossInPlay(p, out NPC bossNpc);

			if (NavRunner.FightPaused)
			{
				// boss 在场、停着的是自动寻路:一直停着,不"打够了先走"、不"安静了接着走";boss 死了/走远了才接着走(自动模块多半已经自己停掉了)
				if (bossOn && AutoNav()) { _ticks = 0; _quiet = 0; return; }
				// boss 在场、停着的是 agent 的寻路:boss 连续 BossQuietTicks 看不见/不在 40 格内才接着走(以前 30 帧,boss 一绕到身后就接着走)
				if (bossOn && _bossPause)
				{
					_quiet = FoeNear(p, FoeCells) != null ? 0 : _quiet + 1;
					if (++_ticks < ChaserMaxBreakTicks && _quiet < BossQuietTicks) return;
					if (_ticks >= ChaserMaxBreakTicks) { _moveOn = MoveOnTicks; DiagLog.Write("[fightbreak] boss 战里 agent 的寻路停了 60 秒,先走一段"); }
					_ticks = 0;
					_cool = BossRepauseCooldown;
					NavRunner.ResumeAfterFight();
					return;
				}
				// 宝箱怪追着、特殊怪看得见(SpecialNear):不接着走,最多耗 ChaserMaxBreakTicks。
				// 11-18:只是隔墙看不见(埋在方块里)的宝箱怪最多耗 BlindTicks,没打掉血就不等它了(见 BlindCheck)
				int lvl = MimicNear(p, ChaserHoldCells, ChaserNearCells, out NPC mm);
				if (lvl == MimicBlind && BlindCheck(mm)) lvl = 0;
				else if (lvl != MimicBlind) _blindWho = -1;
				bool mimic = lvl > 0 || SpecialNear(p);
				// 12-04 #42:血低于三成、身边还有怪(或刚挨过打)就接着停,等保命反射喝上药(药水病没好就交给走位躲)、血回上来再走。
				// 12-03 直播 77706:克 108/400、药水病还剩 10 秒,爬藤怪出了 8 格 0.5 秒就"打完了,接着走",3 秒后被腐化者一下 205 打死
				NPC lowFoe = null;
				bool lowHold = !bossOn && LowHpThreat(p, out lowFoe);
				if (lowHold && !_lowNoted) { _lowNoted = true; DiagLog.Write($"[fightbreak] 血 {p.statLife}/{p.statLifeMax2} 低于 {SurvivalReflex.MinHealFraction:P0}{(lowFoe != null ? $",{lowFoe.TypeName} 还在 {Vector2.Distance(lowFoe.Center, p.Center) / 16f:0} 格" : ",刚挨过打")},先不走{(p.potionDelay > 0 ? $"(药水病还剩 {p.potionDelay / 60} 秒)" : "")}"); }
				else if (!lowHold) _lowNoted = false;
				_quiet = mimic || lowHold || FoeNear(p, FoeCells) != null ? 0 : _quiet + 1;
				int maxBreak = mimic || lowHold ? ChaserMaxBreakTicks : MaxBreakTicks;
				if (++_ticks < maxBreak && _quiet < QuietTicks) return;
				if (_ticks >= maxBreak) _moveOn = MoveOnTicks;
				if (mimic && _ticks >= maxBreak) DiagLog.Write("[fightbreak] 宝箱怪或特殊怪打了 60 秒还没打掉,先走");
				else if (lowHold && _ticks >= maxBreak) DiagLog.Write($"[fightbreak] 血少停了 {ChaserMaxBreakTicks / 60} 秒还没回上来,先走");
				_lowNoted = false;
				_ticks = 0;
				_cool = RepauseCooldown;
				// 打死了特殊怪:先捡它的掉落(背包满了存宠物)再接着走,见 FightLoot
				if (TryLoot(p)) return;
				NavRunner.ResumeAfterFight();
				return;
			}

			// 12-04 #42 急情(见 UrgentWhy):半空落下、等后台规划这些平时不让的时候也停下。boss 在场归 boss 那套,不管
			string urgent = bossOn ? null : UrgentWhy(p);
			if (!NavRunner.CanYieldForFight(p) && !(urgent != null && NavRunner.CanYieldUrgent(p))) return;
			if (urgent != null)
			{
				DiagLog.Write($"[fightbreak] {urgent},停下先打/躲");
				_hitSeen = Dodge.LastNpcHitTick;
				_quiet = _ticks = 0; _bossPause = false;
				NavRunner.PauseForFight();
				return;
			}
			// boss 在场时自动寻路(狩猎、守护、站桩……)一律停下交给走位,不管 boss 看不看得见;各模块下一次检查会自己收掉那一趟
			if (bossOn && AutoNav())
			{
				DiagLog.Write($"[fightbreak] {bossNpc.TypeName} 在场,自动寻路({NavYield.NavOwner()})停下,只留走位");
				_quiet = _ticks = 0; _bossPause = true;
				NavRunner.PauseForFight();
				return;
			}
			// 边走边打打死的:站稳了就去捡(boss 战里不捡,打完再说)
			if (!bossOn && TryLoot(p)) return;
			// boss 战里刚接着走的那几秒:只有 boss 贴到 BossCloseCells 格内才再停(以前 boss 一直按 40 格算,冷却管不到它,2 秒一切)
			if (bossOn && _cool > 0 && Vector2.Distance(bossNpc.Center, p.Center) > BossCloseCells * 16f && FoeNear(p, CloseCells, noBoss: true) == null) return;

			// 窄道里拐个弯就看不见(11-08 测试:宝箱怪一路追 20 格,全程"看不见",导航没停),近的不看视线、看走不走得过来。
			// 11-18 联机第四天 bug:宝箱怪埋在方块里(隔墙、看不见、5 格外),"走得过来"那条照样成立,
			// 克在 (3708,1282) 停了 60 秒一枪没开("不挥:看不见 隔墙"),60 秒到了先走,下一帧又被这里停下,前后耗了 2 分钟。
			// 现在:看得见/贴身的照停;只是"看不见但走得过来"的,刚打完先走那 6 秒(_moveOn)里不停,
			// 停下以后 BlindTicks 没打掉血就记一笔、拉黑它 BlindIgnoreTicks(露头/贴身了照样停)
			int chaseLvl = MimicNear(p, ChaserCells, ChaserNearCells, out NPC cm);
			if (chaseLvl == MimicBlind && _moveOn > 0) chaseLvl = 0;
			bool chase = chaseLvl > 0;
			NPC foe = null;
			if (!chase && (_moveOn > 0 || (foe = FoeNear(p, _cool > 0 ? CloseCells : FoeCells)) == null)) return;
			if (chase)
			{
				_blindWho = -1;
				DiagLog.Write(chaseLvl == MimicSeen ? "[fightbreak] 宝箱怪醒着追过来,停下打"
					: $"[fightbreak] 宝箱怪醒着追过来(看不见,{Vector2.Distance(cm.Center, p.Center) / 16f:0.0} 格,走得过来),先停 {BlindTicks / 60} 秒,打不掉血就接着走");
			}
			else DiagLog.Write($"[fightbreak] {foe.TypeName}{(Combat.SpecialFoe(foe) ? "(特殊怪)" : "")} 离 {Vector2.Distance(foe.Center, p.Center) / 16f:0.0} 格、{(Combat.CanSeeTarget(p, foe) ? "看得见" : "会穿墙、在墙里")},停下打{(bossOn ? $"(boss 在场,{BossQuietTicks / 60} 秒看不见 boss 才接着走)" : "")}");
			_quiet = _ticks = 0;
			_bossPause = bossOn;
			NavRunner.PauseForFight();
		}

		// 醒着的宝箱怪:cells 格内看得见,或 nearCells 格内看不见但走得过来(空格连通、路不超过 ReachSteps 步:
		// 窄道拐弯追过来的)。隔着墙、要绕很远的不算(11-09 主播:"隔墙的怪没必要打断寻路")
		const int ReachSteps = 24;
		// 11-18:分两档。MimicSeen = cells 格内看得见,或贴身(TouchCells 格内,近战够得着、它也打得到人);
		// MimicBlind = 看不见、只是 nearCells 格内走得过来(拉黑的那只不算)。返回最高那一档,who = 那一只
		const int MimicNone = 0, MimicBlind = 1, MimicSeen = 2;
		const int TouchCells = 3;
		static int MimicNear(Player p, int cells, int nearCells, out NPC who)
		{
			who = null;
			int best = MimicNone;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!Combat.AwakeMimic(npc)) continue;
				float d = Vector2.Distance(npc.Center, p.Center);
				if (d <= TouchCells * 16f || d <= cells * 16f && Combat.CanSeeTarget(p, npc)) { who = npc; return MimicSeen; }
				if (best == MimicNone && d <= nearCells * 16f && !BlindIgnored(i) && Reachable(p.Center, npc.Center, ReachSteps))
				{ who = npc; best = MimicBlind; }
			}
			return best;
		}

		// 【看不见的宝箱怪只等一小段】(11-18 联机第四天 bug,见上面 Tick)。停着时只有"看不见但走得过来"的那只撑着:
		// 连着 BlindTicks 帧它的血没往下掉(没打到),就记一笔、拉黑 BlindIgnoreTicks,返回 true = 不再为它停。
		// 掉了血(回旋镖/穿墙的打到了)就重新计时
		const int BlindTicks = 60 * 5, BlindIgnoreTicks = 60 * 20;
		static int _blindWho = -1, _blindLife, _blindCount, _blindGiveUps;
		static readonly Dictionary<int, uint> _blindIgnore = new();

		static bool BlindIgnored(int i)
		{
			if (!_blindIgnore.TryGetValue(i, out uint until)) return false;
			if (Main.GameUpdateCount < until) return true;
			_blindIgnore.Remove(i);
			return false;
		}

		static bool BlindCheck(NPC m)
		{
			if (m == null) return false;
			if (_blindWho != m.whoAmI || m.life < _blindLife) { _blindWho = m.whoAmI; _blindLife = m.life; _blindCount = 0; return false; }
			if (++_blindCount < BlindTicks) return false;
			_blindIgnore[m.whoAmI] = Main.GameUpdateCount + BlindIgnoreTicks;
			_blindWho = -1;
			_blindGiveUps++;
			var p = Main.LocalPlayer;
			DiagLog.Write($"[fightbreak] 宝箱怪看不见(埋在方块里/隔墙)停了 {BlindTicks / 60} 秒没打掉血(血{m.life}/{m.lifeMax},在 ({(int)(m.Center.X / 16f)},{(int)(m.Center.Y / 16f)}),"
				+ $"离 {(p != null ? Vector2.Distance(m.Center, p.Center) / 16f : 0f):0.0} 格),不等了接着赶路;{BlindIgnoreTicks / 60} 秒内它不露头不再为它停(本局第 {_blindGiveUps} 次)");
			return true;
		}

		// 两点之间有没有不超过 maxSteps 步(4 邻)的空格路:实心方块挡(平台、虚化的不挡)
		static bool Reachable(Vector2 from, Vector2 to, int maxSteps)
		{
			int sx = (int)(from.X / 16f), sy = (int)(from.Y / 16f), tx = (int)(to.X / 16f), ty = (int)(to.Y / 16f);
			if (System.Math.Abs(tx - sx) + System.Math.Abs(ty - sy) > maxSteps) return false;
			int r = maxSteps, w = 2 * r + 1;
			var dist = new short[w * w];
			var queue = new System.Collections.Generic.Queue<int>();
			int start = r * w + r;
			dist[start] = 1;
			queue.Enqueue(start);
			while (queue.Count > 0)
			{
				int at = queue.Dequeue(), cx = at % w, cy = at / w;
				int wx = sx + cx - r, wy = sy + cy - r;
				if (wx == tx && wy == ty) return true;
				if (dist[at] > maxSteps) continue;
				for (int k = 0; k < 4; k++)
				{
					int nx = cx + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = cy + (k == 2 ? 1 : k == 3 ? -1 : 0);
					if (nx < 0 || ny < 0 || nx >= w || ny >= w) continue;
					int ni = ny * w + nx;
					if (dist[ni] != 0 || Blocked(sx + nx - r, sy + ny - r)) continue;
					dist[ni] = (short)(dist[at] + 1);
					queue.Enqueue(ni);
				}
			}
			return false;
		}

		static bool Blocked(int x, int y)
		{
			if (!WorldGen.InWorld(x, y)) return true;
			var t = Main.tile[x, y];
			return t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
		}

		// 这次停下来打的时候看见过的特殊怪:npc 槽 → (类型、名字、最后位置)。打完看哪些死了
		static readonly Dictionary<int, (int Type, string Name, Vector2 Pos)> _specials = new();

		// 死了的特殊怪(名字、最后位置、哪一帧),等能停的时候交给 FightLoot;KillKeepTicks 帧还没轮到就算了
		static readonly List<(string Name, Vector2 Pos, uint At)> _kills = new();
		const int KillKeepTicks = 60 * 15, ForgetCells = 80;
		static readonly List<int> _gone = new();

		static void TrackSpecials(Player p)
		{
			_gone.Clear();
			foreach (var (i, s) in _specials)
			{
				var npc = Main.npc[i];
				if (npc.active && npc.type == s.Type && npc.life > 0)
				{
					// 还活着(同一只)就跟着它的位置;跑远了不记了(脱战消失的不当打死)
					if (Vector2.Distance(npc.Center, p.Center) > ForgetCells * 16f) _gone.Add(i);
					else _specials[i] = (s.Type, s.Name, npc.Center);
					continue;
				}
				// 槽空了 / 换了怪 / 血没了:打死了(怪死时原版先 active=false 再掉东西,掉落就在最后位置附近)
				_gone.Add(i);
				_kills.Add((s.Name, s.Pos, Main.GameUpdateCount));
				DiagLog.Write($"[fightbreak] {s.Name}(特殊怪) 没了,在 ({(int)(s.Pos.X / 16f)},{(int)(s.Pos.Y / 16f)}),等能停下来去捡掉落");
			}
			foreach (int i in _gone) _specials.Remove(i);
			_kills.RemoveAll(k => Main.GameUpdateCount - k.At > KillKeepTicks);
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				if (_specials.ContainsKey(i)) continue;
				var npc = Main.npc[i];
				if (!Combat.SpecialFoe(npc) || Vector2.Distance(npc.Center, p.Center) > BossCells * 16f || !Combat.CanSeeTarget(p, npc)) continue;
				_specials[i] = (npc.type, npc.TypeName, npc.Center);
			}
		}

		// 有打死的特殊怪就交给 FightLoot(它挂起赶路去捡)。返回 true = 接手了
		static bool TryLoot(Player p)
		{
			if (_kills.Count == 0 || FightLoot.Active || !NavRunner.CurrentIsTravel) return false;
			var list = _kills.Select(k => (k.Name, k.Pos)).ToList();
			_kills.Clear();
			return FightLoot.Begin(p, list);
		}

		static bool SpecialNear(Player p)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!Combat.SpecialFoe(npc) || Vector2.Distance(npc.Center, p.Center) > BossCells * 16f || !Combat.InView(p, npc)) continue;
				if (Combat.CanSeeTarget(p, npc)) return true;
			}
			return false;
		}

		// 墙后的小怪不算,等不到它过来;Boss 看得见就算。返回最先找到的那只(日志用),没有就 null
		static NPC FoeNear(Player p, int foeCells, bool noBoss = false)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (npc == null || !npc.active || npc.friendly || npc.life <= 0 || npc.damage <= 0) continue;
				if (Combat.IsDungeonTrap(npc.type)) continue;
				if (noBoss && (npc.boss || Combat.SpecialFoe(npc))) continue;
				// boss 和特殊怪(冰雪巨人、沙尘精、宁芙……见 Combat.SpecialFoe)40 格内看得见就停下先打
				float reach = (npc.boss || Combat.SpecialFoe(npc) ? BossCells : foeCells) * 16f;
				if (Vector2.Distance(npc.Center, p.Center) > reach || !Combat.InView(p, npc)) continue;   // 画面上限(11-13,boss 放宽一倍)
				// 12-04 实测:墙里的幻灵不算——激光步枪隔墙打不着(几段战斗小结各只打出 7~95),停着等它只是站着挨打;
				// 骑坐骑接着走反而甩得掉。它钻出墙看得见了照常停下打
				if (Combat.CanSeeTarget(p, npc)) return npc;
			}
			return null;
		}

		// ── 12-04 #42 寻路途中挨打不还手、不躲(12-03 传奇肉后:去祭坛路上爬藤怪/腐化者、砸海边祭坛幻灵,全是"走位没管 寻路中") ──
		// 走位平时让给导航(导航拿着 Move 锁),只有这里 PauseForFight 了走位才接得上。原来只认"8 格内看得见"、而且要站稳在走路/挖的边上,
		// 穿墙怪在墙里、人在落下/等后台规划时一下都不停。补三条"急情",急情时 NavRunner.CanYieldUrgent 放宽到半空落下也让:
		//   1. 刚被敌怪本体打中(新的一下,HitFreshTicks 内),它还在 HitFoeCells 格内、看得见(打得到)
		//   2. 会穿墙的怪 ThroughWallCells 格内、看得见(钻出墙了)
		//   3. 血低于 SurvivalReflex.MinHealFraction(三成,喝药线的兜底)且身边有看得见的怪/刚挨过打、而且现在能喝药(LowHpThreat);停着时也按它接着停
		// 12-04 实测改:原来 2 不管看不看得见、3 不管药水病。单机副本 4 只幻灵在墙里贴过来,停下后隔墙打不着、人卡在自己挖的楼梯里躲不开,
		// 2.8 秒挨两下死;血 20/400、药水病 41 秒时「血少先不走」原地等死。打不着、喝不了药的时候,接着走(骑坐骑甩得掉)才是躲
		// 2、3 在"打够 20 秒先走一段"(_moveOn)那 6 秒里不算,免得一直走不了;1 每挨一下只停一次(_hitSeen)
		const int ThroughWallCells = 5, HitFreshTicks = 120, HitFoeCells = 15, LowThreatCells = 20, LowHurtTicks = 180;
		static uint _hitSeen;
		static bool _lowNoted;

		// 会穿墙的敌怪(不算 boss,boss 归 boss 那套;不算地牢机关)。
		// 长在墙上的食人草类(爬藤怪、食人怪、愤怒捕手,aiStyle 13)也是 noTileCollide,但根钉死在墙上追不过来:
		// 停下等它只会被走位带开、接着走又走回去,来回停。它们看得见时照常按 8 格停,打中人了按"刚被打中"停
		static bool PhaseFoe(NPC npc) => npc != null && npc.active && npc.noTileCollide && !npc.friendly && npc.life > 0 && npc.damage > 0
			&& !npc.boss && npc.aiStyle != Terraria.ID.NPCAIStyleID.ManEater && !Combat.IsDungeonTrap(npc.type);

		static string UrgentWhy(Player p)
		{
			uint now = Main.GameUpdateCount;
			if (Dodge.LastNpcHitTick != 0 && Dodge.LastNpcHitTick != _hitSeen && now - Dodge.LastNpcHitTick <= HitFreshTicks)
			{
				int w = Dodge.LastNpcHitWho;
				var n = w >= 0 && w < Main.maxNPCs ? Main.npc[w] : null;
				if (n != null && n.active && n.life > 0 && !n.friendly && Vector2.Distance(n.Center, p.Center) <= HitFoeCells * 16f && Combat.CanSeeTarget(p, n))
					return $"刚被 {n.TypeName} 打中({(now - Dodge.LastNpcHitTick)} 帧前,离 {Vector2.Distance(n.Center, p.Center) / 16f:0.0} 格,血 {p.statLife}/{p.statLifeMax2})";
			}
			if (_moveOn > 0) return null;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!PhaseFoe(npc) || Vector2.Distance(npc.Center, p.Center) > ThroughWallCells * 16f || !Combat.InView(p, npc) || !Combat.CanSeeTarget(p, npc)) continue;
				return $"会穿墙的 {npc.TypeName} 离 {Vector2.Distance(npc.Center, p.Center) / 16f:0.0} 格(钻出墙了)";
			}
			if (LowHpThreat(p, out NPC foe))
				return $"血 {p.statLife}/{p.statLifeMax2} 低于 {SurvivalReflex.MinHealFraction:P0}{(foe != null ? $",{foe.TypeName} 离 {Vector2.Distance(foe.Center, p.Center) / 16f:0} 格" : ",刚挨过打")}";
			return null;
		}

		// 血低于三成,且 LowThreatCells 格内有怪(看得见的,或会穿墙的)、或 LowHurtTicks 内挨过打。foe = 最近那只(只是挨过打时为 null)
		static bool LowHpThreat(Player p, out NPC foe)
		{
			foe = null;
			if (p.statLife >= p.statLifeMax2 * SurvivalReflex.MinHealFraction) return false;
			if (p.potionDelay > 0) return false;   // 12-04 实测:药水病没好,停着等不来血,只会原地挨打——接着走
			float best = LowThreatCells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (npc == null || !npc.active || npc.friendly || npc.townNPC || npc.life <= 0 || npc.damage <= 0 || Combat.IsDungeonTrap(npc.type)) continue;
				float d = Vector2.Distance(npc.Center, p.Center);
				if (d > best || !Combat.InView(p, npc)) continue;
				if (!Combat.CanSeeTarget(p, npc)) continue;   // 12-04:墙里的穿墙怪也不算(打不着)
				best = d; foe = npc;
			}
			return foe != null || Dodge.LastHurtTick != 0 && Main.GameUpdateCount - Dodge.LastHurtTick <= LowHurtTicks;
		}
	}
}
