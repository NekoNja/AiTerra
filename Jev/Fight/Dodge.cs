using System.Net.Http;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Port = AiTerra.JevariaCombat;
using AiTerra.Jev.Debugging;

namespace AiTerra
{
	// 躲避方向:八个方位 + 原地。数值和 Port.DodgeDirection 一一对应(两边直接强转),顺序别动
	public enum Dir
	{
		Up = 0, UpRight = 1, Right = 2, DownRight = 3,
		Down = 4, DownLeft = 5, Left = 6, UpLeft = 7,
		Stay = 8,
	}
	// 幅度。横向 Medium = 甩钩爪;纵向 Medium = 往上甩钩,Large = 上坐骑。
	// 注意 None 排在最后,和 Port.Magnitude 的数值不一样,两边只能按名字换
	public enum Size
	{
		Small = 0,
		Medium = 1,
		Large = 2,
		None = 3,
	}
	public readonly record struct DodgeAction(Dir Direction, Size Horizontal, Size Vertical, Microsoft.Xna.Framework.Vector2? HookTarget = null)
	{
		public static DodgeAction Idle => new(Direction: Dir.Stay, Horizontal: Size.None, Vertical: Size.None);
	}

	// boss 战的走位。Jev 每次反应给方向和幅度,反射层每帧把它翻成按键
	public static partial class Dodge
	{
		// 【默认开】2026-10-29：以前默认 false，只有 AgentNetwork 的聊天命令 "fight" 会打开，
		// 重启后又变回去，表现为「进世界后打小怪不动」。现在进世界就是自动；要停用 /manual {"on":true}。
		public static bool Enabled = true;
		// 抢按键轴时报的名字(AxisLock 里能看到是谁拿着移动键)
		const string AxisOwnerName = "dodge";
		const Ax DodgeAxes = Ax.Move | Ax.Jump | Ax.Vertical;
		static readonly System.Func<bool> KeepAxes = () => Enabled;
		// boss 多远以内还算"在打"。太小的话远处的 boss 等于不存在,
		// 走位层隔几帧就放手一次,没人再把人拉回场上
		const int CareCells = 200;
		// 往头顶量天花板最多看几格
		const int CeilingProbeCells = 60;
		// 离地图上下边这么近就当撞到边了
		const int EdgeCells = 40;
		// 往脚下量地面最多看几格
		const int GroundProbeCells = 40;
		// Jev 给的意图多久不更新就作废(退回原地不动)
		const long IntentLifeMs = 1500;

		static readonly Port.GameSensor _sensor = new Port.GameSensor();
		static readonly Port.GameMovement _movement = new Port.GameMovement();
		// 本地规划器（见 DodgePlanner.cs）。关掉就回到老的"Jev/规则直驱"路径，PlanStats 照样计受击方便对比
		public static bool UsePlanner = true;
		static readonly Port.DodgePlanner _planner = new();
		static uint _dangerTraceTick, _lastZeroDangerTraceTick;
		static int _dangerTracePick;
		static bool _dangerTraceReady;
		static readonly System.Func<NPC, bool> _bossLike = IsBossLike;
		// 规划器的执行序号（钩爪/二段跳一个序号只触发一次），和 Jev 的请求序号分开
		static ulong _planSeq = 1UL << 32;
		static int _planIndex = -1;
		static ulong _planSnapAt;
		// Jev 回答到达的 tick；偏好权重 = age<=45 ? exp(-age/30) : 0
		static ulong _actTick;
		static bool _noSnapshotLogged;
		// 规划器抛异常：同一条消息只记一次完整堆栈，之后计数（每帧都抛的话日志不至于被刷爆）
		static string _plannerError = "";
		static int _plannerErrorCount;
		const int PlanSnapshotTicks = 30;
		// 开火不归这里管了,见 BossFire.cs。Dodge 只管走位
		// HUD 上那行状态(PlanStats 也读)和 Jev 最近一次给的动作
		public static string Last = "idle";
		public static DodgeAction Action = DodgeAction.Idle;
		// 最近一张现场快照;规划器和直驱都从它出发
		static Port.CombatSnapshot _snapshot;
		// 执行层这一帧实际做了什么、为什么(和上一帧比,变了才写日志)
		static DodgeAction _appliedAction = DodgeAction.Idle;
		static string _lastApplied = "", _movementReason = "";
		// 上一个做完的动作和它持续了多久,拍快照时交给传感器
		static DodgeAction _completedAction = DodgeAction.Idle;
		static long _completedDurationMs;
		// 直驱路径用的请求序号(一直是 0:直驱不需要钩爪去重)
		static int _appliedSequence;
		// 规则查"这一帧能用的动作"(带钩爪落点)的表,键是 ActionName
		static Dictionary<string, DodgeAction> _availableActions = new Dictionary<string, DodgeAction>();
		// Jev 最近一次回答的时间(毫秒,按下面这只表)
		static long _actAt = -100000;
		static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
		static bool IntentFresh => _clock.ElapsedMilliseconds - _actAt <= IntentLifeMs;

		// 算不算 boss 那一挂:带 boss 标志的,加上没标志但要当 boss 躲的部件
		// (骷髅王的手、世吞各节、毁灭者身子尾巴、探测器、世纪之花的触手/钩子,见 Combat.cs)
		static bool IsBossLike(NPC npc)
		{
			if (npc.boss) return true;
			int kind = npc.type;
			if (kind == NPCID.Probe || Combat.DestroyerSegment(kind)) return true;
			return Combat.BossPart(kind) || Combat.DodgeOnlyPart(kind);
		}

		// 两个点各自落在哪一格,横竖格差相加(走位里"几格远"都按这个口径)
		static int CellGap(Vector2 a, Vector2 b)
		{
			int dx = (int)(a.X / 16f) - (int)(b.X / 16f);
			int dy = (int)(a.Y / 16f) - (int)(b.Y / 16f);
			return System.Math.Abs(dx) + System.Math.Abs(dy);
		}

		// 在 maxCells 格内找离人最近、满足 keep 的 NPC;一样近的取下标小的。没有返回 null、dist = -1
		static NPC NearestNpc(Player p, int maxCells, System.Func<NPC, bool> keep, out int dist)
		{
			NPC pick = null;
			int pickGap = int.MaxValue;
			Vector2 me = p.Center;
			for (int slot = 0; slot < Main.maxNPCs; slot++)
			{
				NPC cand = Main.npc[slot];
				if (cand == null || !keep(cand)) continue;
				int gap = CellGap(cand.Center, me);
				if (gap <= maxCells && gap < pickGap) { pick = cand; pickGap = gap; }
			}
			dist = pick == null ? -1 : pickGap;
			return pick;
		}

		// 【小怪也走位】2026-10-29：打 boss 会躲、打小怪站桩，是因为 Boss() 只认 IsBossLike，
		// 没有 boss 时 Tick 直接 return。打开后，场上没有 boss 时把最近一只会伤害人的敌对 NPC
		// 交给同一套规划器躲。只取最近一只，威胁列表仍由 ThreatScan 管，boss 战优先级不变。
		public static bool FightMinions = true;
		// 【2026-10-30】原来 20 格：远处的怪也接管，角色会一直追着 10 格外的史莱姆跑，
		// 近战又够不到（挥空），砍树/挖矿还被拽走。用户要求「只有怪物贴近才接管」——
		// 远处的交给 Combat 站桩输出（有弓就射，没弓就不打），Dodge 不再追。
		const int FightFoeCells = 6;
		// 会飞的(鸟妖、恶魔眼…)：原来 40 格就接管，结果夜里恶魔眼一飞过来，角色跳着追/躲、
		// 近战又够不到空中的怪，只能挨打（2026-10-30 实测死了一次、掉一半钱）。
		// 用户要求和小怪一致：「只有怪物贴近才接管」——收到 10 格。
		const int FlyingFoeCells = 10;

		// 【冲过来的快怪提前接管】(11-07 主播:减少海盗、哥布林入侵里挨打)。固定 6 格才接管时,
		// 私船海盗、海盗水手这类一秒跑十几格的近战怪,接管时离身子只剩十来帧,规划器 26 个候选里一个安全的都没有
		// (11-06 海盗入侵 63 次挨打几乎全是"安全 0")。正朝人冲、按它最近跑过的最快速度 RushTicks 帧内就碰到,
		// RushCells 格内就接管。慢的史莱姆、远处晃的不管,还是贴近了才接管(10-30 主播:别追着 10 格外的史莱姆跑)
		public static bool RushTakeover = true;   // /combat_tune {"rush":false} 关,对比用

		// 【弹幕来了就接管】/combat_tune {"proj":false} 关。ProjectileTicks 帧内会碰到的敌方弹幕(ThreatScan.FramesToReach)
		public static bool ProjectileTakeover = true;
		const int ProjectileTicks = 45;
		const int ShooterFocusCells = 60;
		public static bool IncomingShot(Player p, int ticks = ProjectileTicks)
		{
			for (int slot = 0; slot < Main.maxProjectiles; slot++)
			{
				Projectile shot = Main.projectile[slot];
				if (!ZenithThreats.Threat(shot)) continue;
				int eta = ThreatScan.FramesToReach(p, shot);
				if (eta >= 0 && eta <= ticks) return true;
			}
			return false;
		}

		static NPC _lingerFocus;
		static bool _lingering;
		public static bool EmpressLingering => _lingering;
		// 离人 100 格内还有女皇的长戟/太阳舞/彩虹/七彩矢
		static bool LingeringEmpressShots(Player p)
		{
			for (int slot = 0; slot < Main.maxProjectiles; slot++)
			{
				Projectile shot = Main.projectile[slot];
				if (shot is not { active: true, hostile: true }) continue;
				bool empressKind = shot.type is ProjectileID.FairyQueenLance or ProjectileID.FairyQueenSunDance
					or ProjectileID.HallowBossLastingRainbow or ProjectileID.HallowBossRainbowStreak;
				if (empressKind && Vector2.DistanceSquared(shot.Center, p.Center) < 1600f * 1600f) return true;
			}
			return false;
		}

		// 弹幕接管时规划器要一个焦点:60 格内最近的敌怪(多半就是放弹幕的那只)。
		// 城镇 NPC、地牢机关(火轮、刺球)不算
		static readonly System.Func<NPC, bool> CanBeShooter = n =>
			n.active && !n.friendly && !n.townNPC && n.life > 0 && !Combat.IsDungeonTrap(n.type);
		static NPC ShooterFocus(Player p, out int dist) => NearestNpc(p, ShooterFocusCells, CanBeShooter, out dist);

		// 【打小怪时净空按 9 格算】/combat_tune {"wide":false} 关。规划器打分里权重最大的"离威胁多远"原来 64px 封顶:
		// 地面小步挪开 4 格和飞到 10 格高得分一样,飞还要扣翅膀消耗,于是几乎不飞(11-07 主播:翅膀用得太少)。
		// 放到 144px,飞到地面近战怪够不着的高度、离弹幕更远的候选明显更高分。boss 战照旧 64
		public static bool WideClearance = true;
		const float MinionClearancePx = 144f;
		const int RushCells = 16;
		const int RushTicks = 40;
		// 【导航在走时远处的不抢】(11-08 直播日食:114 秒接管 39 次、每次 0.1~0.3 秒,焦点怪在 15~37 格外,
		// 规划器多半选原地不动,却把移动键抢走,导航一停一重算,主播:"自动战斗一直在卡寻路,导致人物走不动道")。
		// 导航在走、没让给打怪(FightBreak 管 8 格内看得见的)时,冲过来的快怪和飞来的弹幕要更快就碰到才接管
		const int RushTicksWhileNav = 18, ProjectileTicksWhileNav = 18;
		static bool NavMoving => Nav.Game.NavRunner.IsActive && !Nav.Game.NavRunner.FightPaused;

		static bool Rushing(Player p, NPC npc, int cells)
		{
			if (cells > RushCells) return false;
			Vector2 rel = p.Center - npc.Center;
			float len = rel.Length();
			if (len < 1f) return true;
			Vector2 v = Port.DodgePlanner.ObservedVelocity(npc);
			float closing = Vector2.Dot(v, rel) / len;
			if (closing < 0.5f) return false;   // 没在往人这边来
			float top = npc.noGravity ? Port.NpcSpeed.Fly(npc.whoAmI) : Port.NpcSpeed.Ground(npc.whoAmI);
			float speed = System.MathF.Max(closing, System.MathF.Min(top, closing * 2f + 1f));
			float gap = System.MathF.Max(0f, len - (p.width + npc.width) * 0.5f);
			return gap / System.MathF.Max(speed, 0.1f) <= (NavMoving ? RushTicksWhileNav : RushTicks);
		}

		// 近战贴身只对【地面】小怪:飞的追不上,追着它走会走出桥边/平台边摔死
		// (2026-10-29 天路:追 13 格外的鸟妖,LeftSmall 走出桥头,摔 1290 血)
		static bool MeleeTarget(NPC npc) => !IsBossLike(npc) && !npc.noGravity;

		// 最近的非 boss 敌对 NPC（20 格内、会飞的 40 格内、有伤害、活着）
		// 醒着的宝箱怪这么多格内就接管(不管导航在不在走),而且焦点先给它。6 格才接管时它一蹦出去走位就放手
		const int ChaserCells = 20;

		static NPC NearestFoe(Player p, out int dist)
		{
			dist = -1;
			NPC best = null;
			bool bestChaser = false;
			Vector2 me = p.Center;
			for (int slot = 0; slot < Main.maxNPCs; slot++)
			{
				NPC npc = Main.npc[slot];
				if (npc is not { active: true, friendly: false } || npc.life <= 0 || npc.damage <= 0) continue;
				if (Combat.IsDungeonTrap(npc.type) || IsBossLike(npc)) continue;
				int d = CellGap(npc.Center, me);
				bool chaser = Combat.AwakeMimic(npc);
				if (d > (chaser ? ChaserCells : npc.noGravity ? FlyingFoeCells : FightFoeCells) && !(RushTakeover && Rushing(p, npc, d))) continue;
				// 【隔着墙打不到人的不躲】(11-15 主播:"战斗模式还是会尝试躲避不会打到人物的怪物","鱼在躲避头上的蝙蝠"——
				// 渔场屋顶上面洞里的蝙蝠,隔着方块过不来,鱼一直跟着躲,甩钩爪往下躲把自己拽进了渔场水里)。
				// 会被方块挡住、和人之间视线不通、又不贴身(3 格外)的不算;能穿墙的(幽灵这类 noTileCollide)照旧躲
				if (!npc.noTileCollide && d > 3 && !Collision.CanHit(p.position, p.width, p.height, npc.position, npc.width, npc.height)) continue;
				if (best != null && (bestChaser && !chaser || bestChaser == chaser && d >= dist)) continue;
				dist = d;
				best = npc;
				bestChaser = chaser;
			}
			return best;
		}

		// 焦点 boss:CareCells 格内最近的 boss 类(蠕虫就是最近的那一节),一样近取下标小的
		static readonly System.Func<NPC, bool> HostileBossLike = n => n.active && !n.friendly && IsBossLike(n);
		static NPC Boss(Player p, out int dist)
		{
			NPC focus = NearestNpc(p, CareCells, HostileBossLike, out dist);
			if (focus == null || !focus.dontTakeDamage || !Combat.MoonLordPart(focus.type) || !Combat.BossLockOn) return focus;
			// 【月总:焦点给正在打的那块】(11-28 G4 第 13 条)。最近那块打不动(心核没露、手/头闭眼)时,
			// 鞭子站位和"够不着就往 boss 靠"都按焦点算,人会贴着打不动的心核,鞭子全抽在旁边的月蛭凝块上。
			// 所以 BossFire 锁着别的月总部位时改用那块——锁着的那块闭眼也照给,免得焦点随着睁眼闭眼来回跳。只动月总
			int locked = BossFire.Target;
			NPC part = locked >= 0 && locked < Main.maxNPCs ? Main.npc[locked] : null;
			if (part is not { active: true } || part.whoAmI == focus.whoAmI || !Combat.MoonLordPart(part.type)) return focus;
			int gap = CellGap(part.Center, p.Center);
			if (gap > CareCells) return focus;
			dist = gap;
			return part;
		}

		public static void Tick()
		{
			EmpressHits.Tick();
			// 怪的速度记录不管走位开没开都要记,接管那一刻才有历史可用(见 NpcSpeed)
			Port.NpcSpeed.Tick();
			FightRecorder.TickBegin();   // 12-01 战斗录像:只记不改
			SiteExpire(Main.LocalPlayer);   // 12-01 克 bug K22:离开场地 60 秒自动关框(走位开没开都要管)
			// 12-03 实测:人死了,掉坑回场地那趟寻路取消、复活后不再自动回场地(要回去自己发 /arena_go)。走位关着也要管
			if (Main.LocalPlayer is { active: true, dead: true }) PitOnDeath();
			else if (!_pitArmed && Main.LocalPlayer is { active: true } && SiteOutsidePx(Main.LocalPlayer) is >= 0f and <= PitOutCells * 16f) _pitArmed = true;   // 回到框里(/arena_go)重新武装
			Player p = Main.LocalPlayer;
			bool allowed = Enabled && AgentPermissions.Dodge;
			if (allowed && p is { active: true, dead: true }) FightEnd("死亡");   // 死了先结算这一场
			if (!allowed || p is not { active: true, dead: false }) { Release(); return; }
			if (Manual.On) { Gate("人工"); Release(); return; }
			if (Main.gameMenu) { Gate("paused"); _movement.Release(p); return; }
			// 人自己在按方向/跳/钩/坐骑:这一帧不抢键
			bool manualInput = p.controlJump || p.controlHook || p.controlMount
				|| p.controlLeft || p.controlRight || p.controlUp || p.controlDown;

			var boss = Boss(p, out int dist);
			// 没有 boss 就把最近的小怪当目标，让它也走位（FightMinions 默认开）
			if (boss == null && FightMinions) boss = NearestFoe(p, out dist);
			// 身边没近怪、但有弹幕快打过来了:也接管(焦点给最近的敌怪)。以前远处的海盗弩手、神射手、船长的炮弹
			// 飞过来时走位根本不动,只有近战怪贴身时才顺带躲一下(11-07 主播:不会主动躲弹幕)
			if (boss == null && FightMinions && ProjectileTakeover && IncomingShot(p, NavMoving ? ProjectileTicksWhileNav : ProjectileTicks)) boss = ShooterFocus(p, out dist);
			// 【女皇死后残留的弹幕】(11-12 白天第二场:50 秒 0 命中把女皇打到 0,走位撒手交给寻路回站位,
			// 98 帧后被还在追人的七彩矢一下秒)。她的长戟/七彩矢/彩虹还在就接着躲,焦点用已经死掉的女皇(规划器只认 active 的怪)
			if (boss != null && boss.type == NPCID.HallowBoss) _lingerFocus = boss;
			else if (boss == null && _lingerFocus != null && (_lingerFocus.active ? _lingerFocus.type == NPCID.HallowBoss : true) && LingeringEmpressShots(p))
			{
				if (!_lingering) DiagLog.Write("[dodge] 女皇没了,她的弹幕还在,接着躲");
				_lingering = true;
				boss = _lingerFocus;
				dist = 0;
			}
			else if (boss == null) { if (_lingering) DiagLog.Write("[dodge] 女皇的弹幕没了,收手"); _lingering = false; _lingerFocus = null; }
			if (boss is null)
			{
				FightEnd("boss 没了(击败或离场)");
				Gate("no boss");
				Release();
				return;
			}
			if (_inFight) TrackArena(p, boss);
			else FightStart(p, boss);
			FightRecorder.Focus(boss);
			FightRecorder.Stage(p);
			// 掉出场地框太远(掉坑):交给寻路回场地站位,走位让给它(见 PitReturn)
			if (PitReturn(p)) { FightRecorder.Drive("pit_return"); Release(); return; }
			// 战术层(11-23 长期判断重构):boss 战每 30 帧定一次"接下来几秒站哪",默认影子模式只写 [tactic] 日志
			// 关着(默认)整个不进;出异常只记一次,不影响后面的走位
			if (FightWasBoss && global::AiTerra.Tactic.TacticBrain.Mode != global::AiTerra.Tactic.TacticBrain.TacticMode.Off)
			{
				try { global::AiTerra.Tactic.TacticBrain.Tick(p, boss, _planner); }
				catch (System.Exception e)
				{
					string err = e.GetType().Name + ": " + e.Message;
					if (err != _tacticError) { _tacticError = err; DiagLog.Write($"[tactic] 战术层异常,这一帧跳过: {e}"); }
				}
			}
			_sensor.Observe(p);

			// Jev 的意图过期了就当原地不动
			DodgeAction action = IntentFresh ? Action : DodgeAction.Idle;

			// 硬规则:规则管的时候(冲刺来了 / 出了距离带)用规则的动作,不管的时候交给规划器
			var rule = Rule(p, boss, out string ruleWhy);
			if (rule.HasValue) action = rule.Value;
			FightRecorder.Rule(rule.HasValue ? ruleWhy : "", rule.HasValue ? _ruleWeight : 0f);
			if (ruleWhy != _ruleWhy)
			{
				_ruleWhy = ruleWhy;
				DiagLog.Write(ruleWhy.Length > 0 ? $"[dodge] 规则接管 {ruleWhy} -> {ActionName(action)}"
					: "[dodge] 规则放手,交回规划器");
			}

			// 扫帚模式(11-20):骑扫帚飞去站位/降落时拿着移动键,有怪近身/弹幕要躲时走位优先,先让扫帚停飞
			if (AxisLock.Held(Ax.Move) == BroomRide.Owner) BroomRide.Yield("走位接管");
			// 羽落要按住 up,所以也拿 Vertical
			if (!AxisLock.Take(AxisOwnerName, DodgeAxes, KeepAxes))
			{
				string holder = AxisLock.Held(Ax.Move);
				FightRecorder.Drive("axis:" + holder);
				Gate("Move axis taken by " + holder);
				_movement.Release(p);
				_appliedAction = DodgeAction.Idle;
				_lastApplied = "";
				return;
			}
			// 有扫帚/UFO/猪鲨坐骑就骑上打(规划器按悬停物理推演,见 DodgePlanner._hoverRide)
			BroomRide.FightTick(p);
			// 克脑二阶段 FTW 重力反转(11-29):规划器按正常重力推,倒过来时只横着拉距离(GravityFlip)
			if (GravityFlip.Drive(p, boss)) { FightRecorder.Drive("gravity"); Gate($"gravity flipped {boss.TypeName} {dist}格"); return; }

			Gate($"driving {boss.TypeName} {dist}格{(rule.HasValue ? " [" + ruleWhy + "]" : "")} act={action.Direction}/{action.Horizontal}/{action.Vertical}");
			if (manualInput) { FightRecorder.Drive("manual"); _movement.Release(p); _movementReason = ""; return; }
			if (UsePlanner)
			{
				FightRecorder.Drive("plan");
				// 规划器出任何异常都不能让走位整段失效又没人知道：记下来（同一条只记一次堆栈），这 tick 退回老的直驱路径
				EngageBand.Sample(p, boss);   // 11-26 测试统计:鞭子期间离 boss 多远、导弹活着的比例(进 plan_stats extra)
				try { DrivePlanned(p, boss, dist, rule); }
				catch (System.Exception e)
				{
					_plannerErrorCount++;
					string err = e.GetType().Name + ": " + e.Message;
					if (err != _plannerError)
					{
						_plannerError = err;
						DiagLog.Write($"[plan] 规划器异常(第{_plannerErrorCount}次),这 tick 退回直驱: {e}");
					}
					else if (_plannerErrorCount % 600 == 0)
						DiagLog.Write($"[plan] 规划器异常仍在发生,累计{_plannerErrorCount}次: {err}");
					Last = "planner error: " + err;
					FightRecorder.Drive("error");
					try { Drive(p, boss, dist, action, rule.HasValue); } catch { _movement.Release(p); }
				}
			}
			else { FightRecorder.Drive("direct"); Drive(p, boss, dist, action, rule.HasValue); Port.PlanStats.Tick(); }
		}

		// ── 本地规划 ───────────────────────────────────────────────────────
		// 每 tick：规划器在 26 个候选里选 → 执行层执行；执行层拒绝（钩爪冷却/挂点失效/超射程）就划掉重选，最多 3 次。
		// 偏好：规则在管（出距离带/冲刺）用规则，权重 1；否则不加偏好。偏好只在安全候选之间起作用
		static void DrivePlanned(Player p, NPC boss, int dist, DodgeAction? rule)
		{
			Port.DodgePlanner.Preference pref;
			if (rule.HasValue) pref = new(ToIntent(rule.Value), _ruleWeight, "rule");
			else pref = new(Port.DodgeIntent.Idle, 0f, "off");
			// 钩爪这一发用完了还选同一个动作 = 要打下一发，换个序号执行层才会再发
			if (_planIndex >= 0 && Port.DodgePlanner.IsHook(_planIndex) && _movement.HookSpent(_planSeq)) _planSeq++;

			int previous = _planIndex;
			// 打小怪拿近战：规划器往挥砍距离里贴（boss 不贴，boss 的距离归 BossBook）
			_planner.MeleeReachPx = MeleeTarget(boss) ? Combat.MeleeReachPx(p, dist) : 0f;
			// 打小怪时"离威胁多远"按更大的尺度算(见 MinionClearancePx);boss 战照旧
			var scale = _planner.Tuning;
			scale.ClearanceScale = WideClearance && !IsBossLike(boss) ? MinionClearancePx : Port.PlannerTuning.Default.ClearanceScale;
			_planner.Tuning = scale;
			// 魔焰眼在喷火/快喷火:告诉规划器离它远点(见 SpazFlaming、DodgePlanner.FlameSource)
			var flame = SpazFlaming(p);
			_planner.FlameSource = flame != null ? flame.Center : null;
			// 够不着 boss:告诉规划器往它那边靠(见 DodgePlanner.ReachTarget)。只对 boss 类,小怪照旧不追(10-30 主播)
			_planner.ReachTarget = null;
			// 战术层开着(tactic on)且有目标:规划器按"末端靠近战术目标"打分,"往 boss 靠"那项让给它(目标本来就在射程内)
			var tg = TacticOn ? global::AiTerra.Tactic.TacticBrain.Goal : null;
			_planner.TacticTarget = tg?.TargetPx;
			if (tg is { } g0) { _planner.TacticRow = g0.LayerRow; _planner.TacticLeft = g0.ZoneLeft; _planner.TacticRight = g0.ZoneRight; }
			// 机动层(第 4 步):目标在头顶那层时找一个"起跳→钩上层平台→松钩"的宏动作,当第 27 个候选给规划器挑
			if (tg is { } g1) _planner.SearchMacro(p, g1.LayerRow, g1.ZoneLeft, g1.ZoneRight);
			else if (!global::AiTerra.Tactic.MacroExec.Running) _planner.Macro = null;
			if (ReachPlanOn && !_planner.TacticTarget.HasValue && IsBossLike(boss) && !CultistPull.Holding && OutOfReach(p, boss, out _, out float rGap, out float rLine, out bool rView, out _))
			{
				_planner.ReachTarget = boss.Center;
				_planner.ReachOverPx = rView ? System.MathF.Max(rGap - rLine, 20f * 16f) : rGap - rLine;
			}
			bool reachOn = _planner.ReachTarget.HasValue;
			if (reachOn != _reachLogged)
			{
				_reachLogged = reachOn;
				DiagLog.Write(reachOn ? $"[dodge] 够不着 {boss.TypeName}(差{_planner.ReachOverPx / 16f:0}格),规划器往它靠" : "[dodge] 够得着了,规划器不再往 boss 靠");
			}
			int pick = _planner.Plan(p, boss, _movement, _bossLike, pref, previous);
			int recRaw = pick;          // 战斗录像:规划器自己选的
			string recWhy = "";         // 后面谁把它换掉了

			// 【2026-10-30 用户要求：近战打小怪时不要上跳】
			// 规划器的目标是「不挨打」，评分里没有「我现在能打到它」，所以它常选 Jump/UpSmall；
			// 一跳起来 y 和小怪错开，Combat 的挥击矩形就落空了（玩家观察到「老在跳所以近战打不到」）。
			// 这里只在小怪（非 boss）目标 + **近战武器**时兜底：把上跳/上移的动作换成同高度的安全地面动作。
			// （远武器不需要同高度，弓/星怒照常跳着打，所以用 MeleeReachPx>0 判断"这一把是近战"）
			if (MeleeTarget(boss) && Combat.MeleeReachPx(p, dist) > 0f)
			{
				var picked = FromIntent(Port.DodgePlanner.Candidates[pick]);
				if (picked.Vertical > 0)
				{
					int best = -1;
					float bestU = float.MinValue;
					for (int i = 0; i < Port.DodgePlanner.Candidates.Length; i++)
					{
						var a = FromIntent(Port.DodgePlanner.Candidates[i]);
						if (a.Vertical != 0) continue;          // 只要同高度
						if (_planner.Tier[i] > 1) continue;     // 只要安全候选（T0/T1）
						if (_planner.Utility[i] > bestU) { bestU = _planner.Utility[i]; best = i; }
					}
					if (best >= 0 && best != pick)
					{
						DiagLog.Write($"[plan] 近战小怪：跳过上跳 {PlanName(pick)} -> {PlanName(best)}");
						pick = best;
						recWhy = "melee_nojump";
					}
				}
			}
			// 死光规则选了"钩到对面/穿过去"就不经规划器挑,直接执行(规划器只在安全候选间认偏好,光束压上来时全是 T2,挑的是顺着转的方向)
			int rayPick = RayForcedPick(out Vector2? rayHook);
			// "这一帧安全才强制"(死光前用史莱姆鞍往上冲):规划器判它不安全/不可行就不顶
			if (rayPick >= 0 && !rayHook.HasValue && _rayForceSafeOnly && (_planner.Tier[rayPick] != 0 || _planner.Rejected[rayPick] != Port.PlanReject.None)) rayPick = -1;
			if (rayPick >= 0 && rayPick != pick)
			{
				if (_rayLogPick != rayPick) DiagLog.Write($"[deathray] 强制 {PlanName(rayPick)}(规划器原选 {PlanName(pick)} T{_planner.Tier[pick]},它自己 T{_planner.Tier[rayPick]} {_planner.Rejected[rayPick]})");
				pick = rayPick;
				recWhy = "deathray";
			}
			_rayLogPick = rayPick;
			Port.ActionResult result;
			int tries = 0;
			while (true)
			{
				bool refresh = _snapshot == null || Main.GameUpdateCount - _planSnapAt >= PlanSnapshotTicks;
				if (pick != _planIndex) { _planSeq++; _planIndex = pick; refresh = true; }
				if (refresh)
				{
					_snapshot = _sensor.Capture(p, _planSeq, ToIntent(_completedAction), _completedDurationMs, boss) ?? _snapshot;
					_planSnapAt = Main.GameUpdateCount;
				}
				if (_snapshot == null)
				{
					// 不许再静默站桩：每次进入这种状态记一行，面板显示停止原因
					if (!_noSnapshotLogged) { _noSnapshotLogged = true; DiagLog.Write($"[plan] 拿不到现场快照(目标 {boss.TypeName}#{boss.whoAmI}),这 tick 不走位"); }
					Last = "no snapshot: planner idle";
					FightRecorder.Drive("nosnap");
					_movement.Release(p); _appliedAction = DodgeAction.Idle;
					if (PlannerDebugFeed.Read().Active) PlannerDebugFeed.Stop((long)Main.GameUpdateCount, false);
					return;
				}
				_noSnapshotLogged = false;
				if (pick == Port.DodgePlanner.MacroIndex)
					result = global::AiTerra.Tactic.MacroExec.Apply(p, _movement, _planner);
				else
				{
					// 宏动作跑到一半被反射层换掉:收钩、交回 GameMovement
					if (global::AiTerra.Tactic.MacroExec.Running) global::AiTerra.Tactic.MacroExec.Abort(p, _planner, $"反射层改选 {PlanName(pick)} T{_planner.Tier[pick]} 首危{_planner.FirstDanger[pick]:0.0} U={_planner.Utility[pick]:0.0};宏动作 {_planner.Rejected[Port.DodgePlanner.MacroIndex]} T{_planner.Tier[Port.DodgePlanner.MacroIndex]} 首危{_planner.FirstDanger[Port.DodgePlanner.MacroIndex]:0.0} {_planner.DescribeDanger(Port.DodgePlanner.MacroIndex)}");
					result = _movement.Apply(p, Port.DodgePlanner.Candidates[pick], _snapshot with { Sequence = _planSeq },
						pick == rayPick && rayHook.HasValue ? rayHook : _planner.FistHookTarget(pick));
				}
				if (result.Status == Port.ApplyResult.Accepted || ++tries > 3) break;
				if (pick == rayPick)
				{
					DiagLog.Write($"[deathray] 执行层不认 {PlanName(pick)} {result.Status}({result.Reason})");
					rayPick = -1; _rayHookLive = false;
				}
				Port.PlanStats.Refused(result.Status);
				int next = _planner.Reselect(pick);
				DiagLog.Write($"[plan] 执行拒绝 {PlanName(pick)} {result.Status}({result.Reason}) -> 重选 {PlanName(next)}");
				recWhy += (recWhy.Length > 0 ? "," : "") + "refused:" + result.Status;
				pick = next;
			}
			_planner.Commit(pick);
			HoverProbe(p, pick);
			// 宏动作在、没被选:每 15 帧记一行它为什么没选上(第 4 步诊断)
			if (_planner.Macro != null && _planner.Macro.Start == 0 && Main.GameUpdateCount % 15 == 0)
			{
				int mi = Port.DodgePlanner.MacroIndex;
				DiagLog.Write($"[macro] 没选 {_planner.Rejected[mi]} T{_planner.Tier[mi]} 首危{_planner.FirstDanger[mi]:0.0} U={_planner.Utility[mi]:0.00} 末端({_planner.PathAt(mi, Port.DodgePlanner.Horizon).X / 16f:0},{_planner.PathAt(mi, Port.DodgePlanner.Horizon).Y / 16f:0})"
					+ $" | 选了 {PlanName(pick)} T{_planner.Tier[pick]} U={_planner.Utility[pick]:0.00} | {_planner.MacroNote}");
			}
			// 【躲不开】(11-11 主播:"所有没法躲避的都尝试用地狱烙印,因为其本身会增加防御"):选中的候选也不安全(T1/T2)、
			// 预计 Horizon 内要挨打 → 记下还有几帧,ShieldParry 据此举盾吃 +20 防御
			_unavoidableTick = Main.GameUpdateCount;
			// 只认"一定会来"的:boss 通用的掉头/追人这类推测分支判出来的不算(11-11 拜月教徒 65 次白举)
			_unavoidableIn = _planner.Tier[pick] >= 1 && _planner.FirstDanger[pick] <= Port.DodgePlanner.Horizon && !_planner.FirstThreatSpeculative(pick)
				? (int)_planner.FirstDanger[pick] : -1;
			_unavoidableWhat = _unavoidableIn >= 0 ? _planner.DescribeDanger(pick) : "";

			// 同一个动作安全档变了也记一行(11-12 白天女皇:悬停候选从 T0 悄悄变 T2 没日志,看着像"一帧之内突然躲不开")
			bool changed = pick != previous;
			bool logPlan = changed || _planner.Tier[pick] != _lastLoggedTier;
			_lastLoggedTier = _planner.Tier[pick];
			double us = _planner.LastTicks * 1e6 / System.Diagnostics.Stopwatch.Frequency;
			bool vetoed = pref.Weight > 0f && _planner.PrefMatch(pick) < 1f;
			_planner.TrackPrediction(p, boss, pick);
			Port.PlanStats.Frame(_planner, pick, us, pref.Weight > 0f, vetoed, changed);
			Port.PlanStats.Executed(result.Reason);
			FightRecorder.Plan(_planner, p, recRaw, pick, us, recWhy, result.Status.ToString(), result.Reason);
			int tier = _planner.Tier[pick];
			// 受击诊断(每个候选被谁判死)11-11 起所有 boss 战都记;"安全 0/N" 每 30 帧抽样一行还是只在祭坛房(太吵)
			{
				uint now = Main.GameUpdateCount;
				bool sample = _planner.RoomLock && (!_dangerTraceReady || now - _lastZeroDangerTraceTick >= 30);
				_dangerTraceTick = now;
				_dangerTracePick = pick;
				_dangerTraceReady = true;
				if (sample)
				{
					_planner.Count(out int safe, out int feasible);
					if (safe == 0)
					{
						_lastZeroDangerTraceTick = now;
						WriteDangerTrace($"安全0/{feasible}");
					}
				}
			}
			if (logPlan)
			{
				_planner.Count(out int safe, out int feasible);
				float fd = _planner.FirstDanger[pick], gap = _planner.MinGap[pick];
				string line = $"[plan] #{_planSeq & 0xffffffff} -> {PlanName(pick)} T{tier}"
					+ $" 首危{(fd > Port.DodgePlanner.Horizon ? "无" : fd.ToString("0.0"))} 危帧{_planner.DangerFrames[pick]}"
					+ $" 净空{(gap > 10000f ? "∞" : gap.ToString("0"))}px U={_planner.Utility[pick]:0.00} 安全{safe}/{feasible}"
					+ $" 偏好{pref.Source}:{ActionName(FromIntent(pref.Intent))} w={pref.Weight:0.00}{(vetoed ? " 被否" : "")}"
					+ $" 威胁{_planner.ThreatCount} boss{(_planner.PhaseModel ? _planner.Tracker.Phase.ToString() : _planner.QueenModel ? "皇后" : "通用")}"
					+ $" 接续{(_planner.TailSafe[pick] < 0f ? "-" : (_planner.TailSafe[pick] * 9f).ToString("0") + "/9")}"
					+ $" 翅{p.wingTime:0} 站台{_planner.PlatformScore[pick] * 100f:0}%"
					+ (_planner.ReachTarget.HasValue ? ReachNote(pick) : "")
					+ (_planner.HazardTouch[pick] > 0f || _planner.HazardEnd[pick] ? $" 碰伤人块{_planner.HazardTouch[pick] * 100f:0}%{(_planner.HazardEnd[pick] ? "(末端还碰着)" : "")}" : "")
					+ $" {(_planner.ArenaBox ? "出框" : "离中心")}{_planner.ArenaDistPx / 16f:0}格{(_planner.ArenaZone == 2 ? "(出界)" : _planner.ArenaZone == 1 ? "(软区)" : "")}"
					+ (_planner.ArenaBox && _planner.ArenaLayers > 0 ? $" 第{_planner.LayerNow + 1}层" : "") + $" {us:0}μs"
					// 11-18 "钻狗洞":记着的地面行、选的这条掉出去的扣分
					+ (!_planner.ArenaBox && _planner.SurfaceRow >= 0 ? $" 地面行{_planner.SurfaceRow}({_planner.SurfaceSpanCols.left}..{_planner.SurfaceSpanCols.right}){(_planner.EdgeScore[pick] < 0f ? $" 掉洞{_planner.EdgeScore[pick]:0.0}" : "")}" : "")
					+ (_planner.RescuedFrom == pick ? $" 救援:第{_planner.RescueSwitchAt}帧转{(_planner.RescueHover ? "悬停" : "")}({_planner.RescueH},{_planner.RescueV})" : "");
				DiagLog.Write(line);
				Port.PlanStats.LastPlan = line;
			}
			PublishDebug(p, boss, pick, us, pref);
			var requested = FromIntent(Port.DodgePlanner.Candidates[pick], _planner.Anchor[pick]);
			Settle(p, boss, dist, requested, result, _planSeq & 0xffffffff,
				$"[plan {pref.Source}{(vetoed ? " 否" : "")} T{tier}] ", false);
		}

		static int _rayLogPick = -1;
		static int _lastLoggedTier = -1;
		static uint _unavoidableTick;
		static int _unavoidableIn = -1;
		static string _unavoidableWhat = "";
		// 规划器这一 tick 判"怎么走都要挨"时还有几帧挨上;-1 = 有安全走法或这 tick 没规划
		public static int UnavoidableIn => Main.GameUpdateCount - _unavoidableTick <= 1 ? _unavoidableIn : -1;
		public static string UnavoidableWhat => _unavoidableWhat;

		// 诊断(11-11 悬浮板悬停):同一个悬停候选连着执行 10 tick,拿开始那 tick 推演的第 10 tick 位置和实际比,打 [hover-err]
		static int _hoverPick = -1, _hoverRun;
		static Vector2 _hoverPred, _hoverStart;
		static void HoverProbe(Player p, int pick)
		{
			if (!Port.DodgePlanner.Candidates[pick].Dash || pick != _hoverPick)
			{
				_hoverPick = Port.DodgePlanner.Candidates[pick].Dash ? pick : -1;
				_hoverRun = 0;
				if (_hoverPick >= 0) { _hoverPred = _planner.PathAt(pick, 10); _hoverStart = p.Center; }
				return;
			}
			if (++_hoverRun < 10) return;
			DiagLog.Write($"[hover-err] {PlanName(pick)} 10帧 预测走了({(_hoverPred - _hoverStart).X:0},{(_hoverPred - _hoverStart).Y:0}) 实际({(p.Center - _hoverStart).X:0},{(p.Center - _hoverStart).Y:0}) 差{(p.Center - _hoverPred).Length():0.0}px 速度({p.velocity.X:0.0},{p.velocity.Y:0.0}) 翅{p.wingTime:0}");
			_hoverPred = _planner.PathAt(pick, 10); _hoverStart = p.Center; _hoverRun = 0;
		}

		public static string CandidateName(int i) => PlanName(i);   // 战斗录像的候选名
		static string PlanName(int i) =>i == Port.DodgePlanner.MacroIndex ? "宏动作" : ActionName(FromIntent(Port.DodgePlanner.Candidates[i])) + (Port.DodgePlanner.Candidates[i].Dash ? "Hover" : "");

		static void WriteDangerTrace(string reason)
		{
			var line = new System.Text.StringBuilder($"[plan-danger] {reason} 规划帧{_dangerTraceTick} 选{CachedPlanName(_dangerTracePick)}");
			for (int i = 0; i < Port.DodgePlanner.Candidates.Length; i++)
				line.Append($" | {CachedPlanName(i)}={_planner.DescribeDanger(i)}");
			DiagLog.Write(line.ToString());
		}

		// 候选名只拼一次，调试面板每 tick 发布时不再分配字符串
		// 懒建：静态字段按书写顺序初始化，ActionName 依赖的东西可能还没好
		static string[] _planNames;
		static string CachedPlanName(int i)
		{
			if (_planNames == null)
			{
				var names = new string[Port.DodgePlanner.Candidates.Length];
				for (int k = 0; k < names.Length; k++) names[k] = PlanName(k);
				_planNames = names;
			}
			return _planNames[i];
		}

		// 调试面板（Jev/Debug/PlannerDebugHud.cs）每 tick 一份快照。两个"间距"别混：
		//   预测净空下界 = MinGap：30 tick 内、扣掉每 tick 相对位移一半后的最坏值，没加余量，负数 ≠ 现在已重叠
		//   当前 AABB 间距 = 此刻玩家和 boss 两个矩形的有符号距离，负数 = 现在就贴上了
		// Jev 那一栏表示"这 tick 的评分里有没有有效的 Jev 意图"，不是开关本身
		static void PublishDebug(Player p, NPC boss, int pick, double us, Port.DodgePlanner.Preference pref)
		{
			_planner.Count(out int safe, out int feasible);
			Vector2 half = new(p.width * 0.5f + boss.width * 0.5f, p.height * 0.5f + boss.height * 0.5f);
			float currentGap = Port.DodgePlanner.BoxGap(boss.Center - p.Center, half);
			// 没有威胁时 MinGap 是 float.MaxValue，面板显示成 "--"
			float minGap = _planner.MinGap[pick] > 1e6f ? float.PositiveInfinity : _planner.MinGap[pick];
			PlannerDebugFeed.Publish((long)Main.GameUpdateCount, CachedPlanName(pick), _planner.Tier[pick],
				_planner.FirstDanger[pick], minGap, us, feasible, Port.DodgePlanner.Candidates.Length,
				safe == 0, pref.Source == "jev" && pref.Weight > 0f, currentGap, safe,
				platformScore: _planner.PlatformScore[pick], returnScore: _planner.ReturnScore[pick],
				platformDistTiles: _planner.PlatformDistTiles, threatBosses: _planner.ThreatBosses,
				threatMinions: _planner.ThreatMinions, threatProjectiles: _planner.ThreatProjectiles,
				arenaDistTiles: _planner.ArenaRadiusPx > 0f ? _planner.ArenaDistPx / 16f : -1f,
				arenaRadiusTiles: _planner.ArenaRadiusPx / 16f, arenaZone: _planner.ArenaZone, arenaRule: _arenaReturning);
		}

		// PlayerDeathReason.ByOther 的编号（原版）：0 坠落 1 溺水 2 岩浆，其余照原样报编号
		static string OtherName(int index) => index switch
		{
			0 => "坠落",
			1 => "溺水",
			2 => "岩浆",
			_ => "其他#" + index,
		};

		// 受击归因：谁打的（boss 本体 / 小怪 / 弹幕 / 其他），以及这 tick 规划器的威胁集里有没有它
		// 有没有怪近到走位该接管了(狩猎模式用:寻路途中怪贴过来就停下交给走位)
		public static bool FoeClose(Player p) => p != null && NearestFoe(p, out _) != null;

		// 最近一次挨打是谁打的。PerceptionDiff 按血量差发 hurt 事件时带上,DSH 那边才知道「掉血 45」是被谁打的
		// (11-08 下播后肥鱼提的:反复看到掉血,不知道是哪只怪)
		public static string LastHurtFrom = "";
		public static uint LastHurtTick;
		// 12-04 #42:最近一次被敌怪本体(接触伤害,不是弹幕)打中的帧、是哪只。FightBreak 看到寻路途中新挨了一下就停下先打/躲
		// (12-03 传奇:去祭坛路上爬藤怪 281/207、腐化者 205,砸海边祭坛幻灵 202/213/253/222,全是"走位没管 寻路中")
		public static uint LastNpcHitTick;
		public static int LastNpcHitWho = -1;

		// 诊断(11-11 光之女皇):挨打时记她的招式 ai0/ai1、离人多远,长戟挨打时记附近长戟有几根、朝向分几种、都到了第几帧
		static string EmpressHurtNote(Terraria.DataStructures.PlayerDeathReason s)
		{
			int e = NPC.FindFirstNPC(NPCID.HallowBoss);
			if (e < 0) return "";
			var n = Main.npc[e];
			var p = Main.LocalPlayer;
			string note = $" | 女皇 ai0={n.ai[0]:0} ai1={n.ai[1]:0} 阶段{n.ai[3]:0} 离人{(n.Center - p.Center).Length() / 16f:0}格 血{n.life}/{n.lifeMax} 人({p.Center.X / 16f:0},{p.Center.Y / 16f:0}) 翅{p.wingTime:0}";
			if (s.SourceProjectileType != ProjectileID.FairyQueenLance) return note;
			int cnt = 0;
			var dirs = new System.Collections.Generic.HashSet<int>();
			float lmin = 999f, lmax = 0f;
			foreach (var pr in Main.projectile)
			{
				if (!pr.active || pr.type != ProjectileID.FairyQueenLance || (pr.Center - p.Center).Length() > 800f) continue;
				cnt++;
				dirs.Add((int)System.MathF.Round(MathHelper.ToDegrees(MathHelper.WrapAngle(pr.ai[0])) / 15f) * 15);
				lmin = System.MathF.Min(lmin, pr.localAI[0]); lmax = System.MathF.Max(lmax, pr.localAI[0]);
			}
			return note + $" 长戟{cnt}根 朝向{dirs.Count}种[{string.Join(",", dirs)}] 帧{lmin:0}~{lmax:0}";
		}

		public static void OnPlayerHurt(Player.HurtInfo info)
		{
			// 不管谁在控制都记一行(走位没接管、寻路途中挨的打以前不记,统计挨打时漏掉一大半)
			{
				var s = info.DamageSource;
				string from = s.SourceNPCIndex >= 0 && s.SourceNPCIndex < Main.maxNPCs && Main.npc[s.SourceNPCIndex] != null ? Main.npc[s.SourceNPCIndex].TypeName
					: s.SourceProjectileType > 0 ? "弹幕" + Lang.GetProjectileName(s.SourceProjectileType).Value : "其他";
				LastHurtFrom = from;
				LastHurtTick = Main.GameUpdateCount;
				if (s.SourceNPCIndex >= 0 && s.SourceNPCIndex < Main.maxNPCs && Main.npc[s.SourceNPCIndex] is { active: true, friendly: false })
				{ LastNpcHitTick = Main.GameUpdateCount; LastNpcHitWho = s.SourceNPCIndex; }
				PlanteraLure.OnHurt(s);
				EmpressHits.OnHurt(info);
				DiagLog.Write($"[hurt] {info.Damage} 来自 {from} {(AxisLock.Has(AxisOwnerName, Ax.Move) ? "走位在管" : "走位没管")}{(RecedingNav.Active ? " 寻路中" : "")} {ShieldParry.HurtNote(Main.LocalPlayer)}"
					+ $" 剩{Main.LocalPlayer.statLife}/{Main.LocalPlayer.statLifeMax2}" + EmpressHurtNote(s));
			}
			var src = info.DamageSource;
			bool recentRoomPlan = _dangerTraceReady && Main.GameUpdateCount - _dangerTraceTick <= 1;
			Port.HitSource kind;
			string who;
			int npcIdx = src.SourceNPCIndex;
			if (npcIdx >= 0 && npcIdx < Main.maxNPCs && Main.npc[npcIdx] != null)
			{
				NPC n = Main.npc[npcIdx];
				kind = IsBossLike(n) ? Port.HitSource.Boss : Port.HitSource.Minion;
				who = $"{n.TypeName}#{npcIdx}{(UsePlanner ? (_planner.TracksNpc(npcIdx) ? " 在威胁集" : " 不在威胁集") : "")}";
				// 骷髅王手臂:当时在哪个阶段、头转没转、速度多快(对照 DodgePlanner.FillArm 的原版手臂模型)
				if (n.aiStyle >= 33 && n.aiStyle <= 36 && (int)n.ai[1] >= 0 && (int)n.ai[1] < Main.maxNPCs)
					who += $" 阶段{n.ai[2]:0}/{n.ai[3]:0} 头{(Main.npc[(int)n.ai[1]].ai[1] != 0f ? "在转" : "没转")} 速{n.velocity.Length():0.0}";
				// 双子:大阶段/动作/计时/冲刺次数(对照 DodgePlanner.FillTwin)
				if (n.type == NPCID.Spazmatism || n.type == NPCID.Retinazer)
					who += $" 阶段{n.ai[0]:0} 动作{n.ai[1]:0} 计时{n.ai[2]:0} 第{n.ai[3]:0}冲 速{n.velocity.Length():0.0}";
			}
			else if (src.SourceProjectileType > 0)
			{
				kind = Port.HitSource.Projectile;
				who = "弹幕" + Lang.GetProjectileName(src.SourceProjectileType).Value;
				if (recentRoomPlan)
				{
					int slot = src.SourceProjectileLocalIndex;
					who += $"({src.SourceProjectileType}#{slot}) {(_planner.TracksProjectile(slot, src.SourceProjectileType) ? "在威胁集" : "不在威胁集")}";
				}
			}
			else
			{
				kind = Port.HitSource.Other;
				who = src.SourceOtherIndex >= 0 ? OtherName(src.SourceOtherIndex) : "其他";
				Player me = Main.LocalPlayer;
				if (me != null) who += $" 翅{me.wingTime:0}/{me.wingTimeMax}";
			}
			Port.PlanStats.Hit(EmpressTestGod.RealDamage(info.Damage), kind, who);
			FightRecorder.Hit(info.Damage, EmpressTestGod.RealDamage(info.Damage), kind.ToString(), who, npcIdx, src.SourceProjectileType);
			global::AiTerra.Tactic.TacticBrain.OnHurt(Main.LocalPlayer, EmpressTestGod.RealDamage(info.Damage));
			EngageBand.OnHurt(EmpressTestGod.RealDamage(info.Damage));   // 11-26 鞭子贴近:近 5 秒挨打多了先退开
			if (recentRoomPlan) WriteDangerTrace($"受击 {who}");
			// 同一 tick 的规划快照一起冻结：外部轮询 /debug/planner 有延迟，拿轮询到的"当前"值对受击会对错 tick
			PlannerDebugFeed.RecordHit((long)Main.GameUpdateCount, info.Damage, kind.ToString(), who);
		}

		// ── 硬规则 ─────────────────────────────────────────────────────────
		// 背板(HowItFights)只是拼进 state 给 Jev 看的一段话,它不照做也没人管:
		// 11:47 那场 250 次回答 155 次 Stay,克苏鲁之眼冲过来时站着挨撞。
		// BossInfo 里写成字段的约束在这里每帧执行,返回 null = 规则不管,交给 Jev。
		//   Charges           冲刺(够快、朝我来、45 帧内撞上)→ 沿冲刺线的法向往外让,水平为主时用钩爪
		//   KeepMin/KeepMax   水平距离带(格),出带就往回走
		//   MaxAbove          比 boss 高出太多就往下(太高会被判离场)
		static string _ruleWhy = "";

		const float HoverGapTiles = 4f;
		static int _chargeWho = -1, _chargeSide = 1;

		// 魔眼烈火最远约 22 格(24 px/帧 × 15 帧)+ 框半边 2 格:离魔焰眼这么远就够了
		// 11-13 专家双子:26 格时还被魔眼烈火烧(22~24 格挨了 41~53 好几下:火 24px/帧×15 帧≈22 格,判定框 66,魔焰眼边喷边往人靠),放到 32
		const float FlameSafeCells = 32f;

		// 魔焰眼正在喷火或快要喷火:二阶段喷火(ai[0]=3、ai[1]=0);变身中(ai[0]=1/2,变完先喷火);
		// 二阶段最后一冲(ai[1]=2、ai[3]≥5,冲完回去喷火)。原版计数见 DodgePlanner.FillTwin
		static NPC SpazFlaming(Player p)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				NPC n = Main.npc[i];
				if (!n.active || n.type != NPCID.Spazmatism) continue;
				bool flaming = n.ai[0] == 3f && (n.ai[1] == 0f || n.ai[1] == 2f && n.ai[3] >= 5f) || n.ai[0] == 1f || n.ai[0] == 2f;
				if (flaming && Vector2.Distance(n.Center, p.Center) <= FlameSafeCells * 2f * 16f) return n;
			}
			return null;
		}
		static ulong _chargeTick;

		// 身边有没有马上会伤人的东西:10 格内的敌怪(含 boss 的每一节)、8 格内的敌方弹幕。
		// 场地框的"往中心走"只在没有这些时才接管;有的话只当规划器打分里的一项,先躲。
		// 11-07 毁灭者冲到 0~1 格时场地框规则接管成往中心走,和躲冲刺抢方向,人被撞死
		// 往 dir(-1 左 / 1 右)那边 AheadCells 格、人上下 AheadRows 格的走廊里有没有敌方弹幕。旋风柱又宽又高,
		// 中心常在 DangerClose 的 8 格外,人正朝它走
		const int AheadCells = 14, AheadRows = 4;
		static bool ShotAhead(Player p, int dir)
		{
			float x0 = dir > 0 ? p.Center.X : p.Center.X - AheadCells * 16f;
			var lane = new Rectangle((int)x0, (int)(p.Center.Y - AheadRows * 16f), AheadCells * 16, AheadRows * 32);
			foreach (var pr in Main.projectile)
			{
				if (!ZenithThreats.Threat(pr)) continue;
				if (lane.Intersects(pr.Hitbox)) return true;
			}
			return false;
		}

		// 10 格内有敌方子弹(会伤人的)
		static bool ShotClose(Player p)
		{
			const float r = 10 * 16f;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (ZenithThreats.Threat(pr) && Vector2.DistanceSquared(pr.Center, p.Center) <= r * r) return true;
			}
			return false;
		}

		static bool DangerClose(Player p)
		{
			const float foe = 10 * 16f, shot = 8 * 16f;
			foreach (var n in Main.npc)
			{
				if (n == null || !n.active || n.friendly || n.townNPC || n.damage <= 0 || n.life <= 0) continue;
				if (Vector2.DistanceSquared(n.Center, p.Center) <= foe * foe) return true;
			}
			foreach (var pr in Main.projectile)
			{
				if (!ZenithThreats.Threat(pr)) continue;
				if (Vector2.DistanceSquared(pr.Center, p.Center) <= shot * shot) return true;
			}
			return false;
		}

		// 毁灭者的头:冲撞伤害最高(主播 11-07:"现在貌似没有对毁灭者的冲撞单独躲避")。
		// 走位盯的是离人最近的那一节(常是身子或探测怪),躲冲刺只看它,头冲过来时只有它刚好最近才会躲。
		// 这里单独看头:40 格内、朝我来(夹角余弦 > 0.7)、60 帧内撞上 → 返回它
		const float HeadCareCells = 40f, HeadCos = 0.7f, HeadFrames = 60f, HeadMinSpeed = 4f;
		static NPC DestroyerHeadComing(Player p)
		{
			foreach (var n in Main.npc)
			{
				if (n == null || !n.active || n.type != Terraria.ID.NPCID.TheDestroyer) continue;
				Vector2 d = p.Center - n.Center;
				float len = d.Length(), speed = n.velocity.Length();
				if (len > HeadCareCells * 16f || speed < HeadMinSpeed || len < 1f) continue;
				if (Vector2.Dot(n.velocity, d) / (speed * len) > HeadCos && len / speed < HeadFrames) return n;
			}
			return null;
		}

		// 太近往外拉时,那边离场地边不到这么多格就改成绕到另一边
		const int RoomCells = 25, ZoneRoomCells = 12;

		// 【冲刺别冲出战斗区】(11-23 直播档天桥复测:克苏鲁之盾冲一下十几格,"too close 0格,冲刺"和躲冲撞的冲刺把人从桥头冲下去)。
		// 往这边离战斗区边不到 DashRoomCells 格就不冲,DashGuard.Request 统一查
		const float DashRoomCells = 16f;
		internal static bool DashLeavesZone(Player p, int dir)
		{
			if (p == null || dir == 0 || !Enabled) return false;
			var z = _planner.ZoneSpanPx;
			if (z == null) return false;
			float room = dir > 0 ? z.Value.right - p.Center.X : p.Center.X - z.Value.left;
			return room < DashRoomCells * 16f;
		}
		// 【月亮领主幻影死光:绕着眼睛顺着转的方向跑】(11-11,IL 核对 NPC.VanillaAI_Inner 发射处 + Projectile aiStyle 84):
		// 发射那帧以"眼睛→人"为中线,先偏开 60°(−s·2π/6),之后每帧转 s·2π/540,180 帧共扫 120°(s = 人在眼睛右边 ? −1 : 1)。
		// 光束一出来就满长(≤2400px),离眼睛远时扫得比人飞得快,等规划器 60 帧内看到再躲来不及(11-11 基线 4 下 98~132)。
		// 扇形外就安全:顺着转的方向切向跑,人的角速度到光束一半就追不上(离眼 600px 只要 3.5px/帧)。光束已经扫过人就不管
		// 11-11 夜复盘(19:57 那场 9 下死光):"顺着转"跑没用 —— 月总跟着人走,领先角照样每帧掉 0.6~1°;规则要的"钩到对面"
		// 只是偏好,规划器只在安全候选之间才认,16 帧里一钩都没出;光束压到身上以后所有候选都是 T2,规划器挑了顺着转的方向,
		// 人和光束一起转,在光里待 80 帧连中 3 下(2787/2827/2867,正好隔 40 帧无敌)。改成:
		//   1. 钩点自己找:从人往 32 个方向找第一块能钩的方块(同 TryHookPoint:2 格内跳过、要 >6 格),挑落在光束已经扫过那一侧、
		//      钩头飞到之前光束还碰不到人的、离人最近的。不再只看规划器那 8 个方向的挂点,也不受传送钩 45 帧冷却限制(执行层同拳头横钩那样越过冷却)
		//   2. 选中了就强制执行(DrivePlanned 直接用它,不经规划器挑),钩头在飞时一直按住同一个,直到挂上(人传过去)
		//   3. 已经在光里,或者没钩点、几帧内就扫到:强制逆着转动方向穿过去(挨一下有 40 帧无敌,穿过去就不会再挨)
		//   4. 剩下的扫角够不到人(光束快到头了)就不管
		const float HookCrossFrames = 45f, RayCrossFrames = 6f;
		static int _rayDiagIdent = -1, _rayRateIdent = -1;
		static float _rayRate, _rayRelPrev;
		static uint _rayRelTick;
		static int _raNear, _raSlow, _raFront, _raEye, _raBox, _raVert, _raEmpty, _rayNoAnchorIdent = -1;
		// 这一 tick 死光规则要强制执行的动作(DrivePlanned 读),和正在飞的那一钩
		static Port.DodgeIntent _rayForce;
		static Vector2? _rayForceHook;
		static uint _rayForceTick = uint.MaxValue;
		static Port.DodgeIntent _rayHookIntent;
		static Vector2 _rayHookAnchor;
		static uint _rayHookTick;
		static bool _rayHookLive;

		static bool _rayForceSafeOnly;
		static void ForceRay(Port.DodgeIntent intent, Vector2? hook, bool safeOnly = false)
		{
			_rayForce = intent;
			_rayForceHook = hook;
			_rayForceTick = Main.GameUpdateCount;
			_rayForceSafeOnly = safeOnly;
		}

		// 规划器这一 tick 要被死光规则顶掉吗:返回候选下标(-1 = 不顶),hook = 要钩的点
		static int RayForcedPick(out Vector2? hook)
		{
			hook = null;
			uint now = Main.GameUpdateCount;
			Port.DodgeIntent want;
			// 钩头已经打出去、还没挂上:接着按同一钩(最多等 HookMissTicks)
			bool flying = _rayHookLive && _movement.HookBusy && !_movement.HookLatched;
			if (flying) _rayHookFired = true;
			if (flying && now - _rayHookTick < Port.GameMovement.HookMissTicks)
			{ want = _rayHookIntent; hook = _rayHookAnchor; }
			else
			{
				// 这一钩打出去过、现在不在飞了:挂上(人已经传过去)或者落空,记一行
				if (_rayHookFired)
				{
					var pl = Main.LocalPlayer;
					DiagLog.Write(_movement.HookLatched || pl.grapCount > 0
						? $"[deathray] 挂上了 人({pl.Center.X / 16f:0},{pl.Center.Y / 16f:0}) 落点({_rayHookAnchor.X / 16f:0},{_rayHookAnchor.Y / 16f:0}) 出钩后{now - _rayHookTick}帧"
						: $"[deathray] 钩没挂上 出钩后{now - _rayHookTick}帧 钩在飞{_movement.HookBusy}");
					_rayHookFired = false;
					_rayHookLive = false;
				}
				if (_rayForceTick != now) { _rayHookLive = false; return -1; }
				want = _rayForce; hook = _rayForceHook;
				if (!hook.HasValue) _rayHookLive = false;
			}
			for (int i = 0; i < Port.DodgePlanner.Candidates.Length; i++)
				if (Port.DodgePlanner.Candidates[i] == want) return i;
			hook = null;
			return -1;
		}
		static bool _rayHookFired;

		// 人身边找一个钩过去就到光束背后的点。eye/beam/sgn = 光束中心、朝向、转动符号;reach = 光束边缘几帧后碰到人
		static bool RayAnchor(Player p, Vector2 eye, float beam, float sgn, float widthPx, float reach,
			out Vector2 anchor, out float latch, out float behindDeg)
		{
			anchor = default; latch = 0f; behindDeg = 0f;
			float range = Port.GameMovement.HookRange(p);
			if (range <= 0f) return false;
			float speed = System.MathF.Max(4f, Port.DodgePlanner.HookFlySpeedOf(p));
			float bestD = float.MaxValue;
			_raNear = _raSlow = _raFront = _raEye = _raBox = _raVert = _raEmpty = 0;
			for (int a = 0; a < 32; a++)
			{
				Vector2 step = (a * MathHelper.TwoPi / 32f).ToRotationVector2() * 4f;
				Vector2 pt = p.Center;
				bool hit = false;
				for (float dist = 0f; dist <= range; dist += 4f, pt += step)
				{
					int x = (int)(pt.X / 16f), y = (int)(pt.Y / 16f);
					if (!WorldGen.InWorld(x, y, 2)) break;
					Tile tile = Main.tile[x, y];
					if (!tile.HasTile || tile.IsActuated || !Main.tileSolid[tile.TileType] && tile.TileType != TileID.MinecartTrack) continue;
					Vector2 f = new(x * 16f + 8f, y * 16f + 8f);
					float dd = Vector2.Distance(p.Center, f);
					// 11-11 夜第 3 场:身边 2 格内的方块(脚下平台)钩头也会先挂上,人原地不动 → 这条线作废
					if (dd <= 2f * 16f) { hit = true; _raNear++; break; }
					hit = true;
					// 钩头碰到的第一块就是挂点:近于 3.5 格的不要(传送钩执行层 3 格以上都认,见 GameMovement.ValidHookPoint)
					if (dd <= 3.5f * 16f) { _raNear++; break; }
					float t = dd / speed;
					Vector2 fe = f - eye;
					float fl = fe.Length();
					float half = System.MathF.Atan2(widthPx, System.MathF.Max(fl, 1f));
					float behind = -MathHelper.WrapAngle(fe.ToRotation() - beam) * sgn;
					var off = f - p.Center;
					bool horiz = System.MathF.Abs(off.X) >= 16f;
					if (!(behind >= half + MathHelper.ToRadians(8f) && behind <= MathHelper.ToRadians(150f))) _raFront++;
					else if (t + 6f >= reach) _raSlow++;
					else if (fl <= 8f * 16f) _raEye++;
					else if (_planner.TeleAnchorOutside(f)) _raBox++;
					else if (!(horiz || off.Y < 0f && p.velocity.Y > -2f)) _raVert++;
					else if (dd < bestD) { bestD = dd; anchor = f; latch = t; behindDeg = MathHelper.ToDegrees(behind); }
					break;
				}
				if (!hit) _raEmpty++;
			}
			return bestD < float.MaxValue;
		}

		static Port.DodgeIntent HookIntentTo(Player p, Vector2 anchor)
		{
			var off = anchor - p.Center;
			if (System.MathF.Abs(off.X) < 16f)
				return new Port.DodgeIntent(Port.DodgeDirection.Up, Port.Magnitude.None, Port.Magnitude.Medium, false);
			int x = System.Math.Sign(off.X), y = System.MathF.Abs(off.Y) > 16f ? System.Math.Sign(off.Y) : 0;
			return new Port.DodgeIntent(Port.GameMovement.Compose(x, y), Port.Magnitude.Medium, y != 0 ? Port.Magnitude.Small : Port.Magnitude.None, false);
		}

		// 逆着转动方向穿出光束:能悬停就用悬停(悬浮板横速 10)
		static Port.DodgeIntent CrossIntent(Player p, Vector2 back)
		{
			int x = System.MathF.Abs(back.X) * 2f > System.MathF.Abs(back.Y) ? System.Math.Sign(back.X) : 0;
			int y = System.MathF.Abs(back.Y) * 2f > System.MathF.Abs(back.X) ? System.Math.Sign(back.Y) : 0;
			if (x == 0 && y == 0) x = System.Math.Sign(back.X) == 0 ? 1 : System.Math.Sign(back.X);
			if (y == 0 && p.velocity.Y != 0f && p.wingTime > 0f)
			{
				var hover = new Port.DodgeIntent(x < 0 ? Port.DodgeDirection.Left : Port.DodgeDirection.Right, Port.Magnitude.Small, Port.Magnitude.None, true);
				for (int i = 0; i < Port.DodgePlanner.Candidates.Length; i++)
					if (Port.DodgePlanner.Candidates[i] == hover && _planner.Rejected[i] == Port.PlanReject.None) return hover;
			}
			return new Port.DodgeIntent(Port.GameMovement.Compose(x, y), x != 0 ? Port.Magnitude.Small : Port.Magnitude.None, y != 0 ? Port.Magnitude.Small : Port.Magnitude.None, false);
		}

		static DodgeAction? DeathrayRule(Player p, out string why)
		{
			why = "";
			uint now = Main.GameUpdateCount;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!pr.active || pr.type != ProjectileID.PhantasmalDeathray || pr.localAI[0] >= 175f) continue;
				Vector2 c = pr.Center, d = p.Center - c;
				float dl = System.MathF.Max(d.Length(), 1f);
				float len = pr.localAI[1] > 16f ? pr.localAI[1] : 2400f;
				if (dl > len + 200f) continue;
				float w = pr.ai[0];
				if (System.MathF.Abs(w) < 1e-4f) continue;
				float sgn = System.MathF.Sign(w);
				float beam = pr.velocity.ToRotation();
				// 人在光束中线前方多少弧度(沿转动方向);光束宽 36·scale、人半宽约 20 → 折成角度
				float rel = MathHelper.WrapAngle(d.ToRotation() - beam) * sgn;
				float widthPx = 18f * System.MathF.Max(pr.scale, 1f) + 22f;
				float halfAng = System.MathF.Atan2(widthPx, dl);
				// 已经扫过去了
				if (rel < -halfAng - MathHelper.ToRadians(25f)) continue;
				// 【刚扫过/刚钩过来】(11-11 夜第 2 场:钩到光束后 16° 规则就放手,月总的头一挪,36 帧后又被同一道扫到)。
				// 背后 25° 以内接着偏好"背着转动方向拉开"(只是偏好,规划器在安全候选里挑)
				if (rel < -halfAng)
				{
					Vector2 back = sgn > 0 ? new Vector2(d.Y, -d.X) : new Vector2(-d.Y, d.X);
					int bx = System.MathF.Abs(back.X) * 2f > System.MathF.Abs(back.Y) ? System.Math.Sign(back.X) : 0;
					int by = System.MathF.Abs(back.Y) * 2f > System.MathF.Abs(back.X) ? System.Math.Sign(back.Y) : 0;
					Dir bd = (bx, by) switch
					{
						(1, 0) => Dir.Right, (-1, 0) => Dir.Left, (0, 1) => Dir.Down, (0, -1) => Dir.Up,
						(1, 1) => Dir.DownRight, (1, -1) => Dir.UpRight, (-1, 1) => Dir.DownLeft, _ => Dir.UpLeft
					};
					why = $"死光 刚扫过 在光束后{MathHelper.ToDegrees(-rel - halfAng):0}° 往后拉开";
					return RuleAction(bd, bx != 0 ? Size.Small : Size.None, by != 0 ? Size.Small : Size.None);
				}
				// 【领先角实际掉得多快】(11-11 夜第 1 场:光束自转 0.667°/帧,但月总的头在追人,领先角实测每帧掉 1.2°,
				// 按自转算"43 帧后到"的那道 15 帧就到了,钩要 20 帧才挂上,挨了 138)。每道光束记上一帧的领先角,
				// 下降速度做平滑(0.3),和自转取大
				float spin = System.MathF.Abs(w);
				if (_rayRateIdent != pr.identity) { _rayRateIdent = pr.identity; _rayRate = spin; }
				else if (now > _rayRelTick)
				{
					float drop = (_rayRelPrev - rel) / (now - _rayRelTick);
					if (drop > -0.2f && drop < 0.2f) _rayRate += 0.3f * (drop - _rayRate);
				}
				_rayRelPrev = rel; _rayRelTick = now;
				float rate = System.MathF.Max(spin, _rayRate);
				// 剩下的扫角够不到人
				float left = rate * (179f - pr.localAI[0]);
				if (rel - halfAng > left + MathHelper.ToRadians(3f)) continue;
				bool inside = rel <= halfAng;
				float reach = inside ? 0f : (rel - halfAng) / rate;
				Vector2 t = sgn > 0 ? new Vector2(-d.Y, d.X) : new Vector2(d.Y, -d.X);
				if (_rayDiagIdent != pr.identity)
				{
					_rayDiagIdent = pr.identity;
					DiagLog.Write($"[deathray] 新光束#{pr.identity} 眼({c.X / 16f:0},{c.Y / 16f:0}) 人({p.Center.X / 16f:0},{p.Center.Y / 16f:0}) 离眼{dl / 16f:0}格 领先{MathHelper.ToDegrees(rel):0}° 转{(sgn > 0 ? "顺" : "逆")}时针 剩扫{MathHelper.ToDegrees(left):0}° 钩冷却{_movement.HookCoolingDown}");
				}
				// 钩头已经在飞:等它挂上,别换点(换点要先收钩,来回折腾)
				if (_rayHookLive && _movement.HookBusy && !_movement.HookLatched)
				{
					why = $"死光 等钩挂上 落点({(int)(_rayHookAnchor.X / 16f)},{(int)(_rayHookAnchor.Y / 16f)})";
					return FromIntent(_rayHookIntent, _rayHookAnchor);
				}
				// 【钩到对面】光束碰到人之前钩头来得及挂上
				if (!inside && reach <= HookCrossFrames && Port.DodgePlanner.HookTeleports(p)
					&& RayAnchor(p, c, beam, sgn, widthPx, reach, out Vector2 an, out float latch, out float behindDeg))
				{
					var hi = HookIntentTo(p, an);
					// 别的钩还在飞(规划器自己打的),先收回来
					if (_movement.HookBusy && !_movement.HookLatched && Vector2.DistanceSquared(_movement.HookTarget, an) > 16f * 16f) _movement.Release(p);
					ForceRay(hi, an);
					if (!_rayHookLive || Vector2.DistanceSquared(_rayHookAnchor, an) > 16f * 16f)
					{
						DiagLog.Write($"[deathray] 钩过去 #{pr.identity} 落点({an.X / 16f:0},{an.Y / 16f:0}) 离人{Vector2.Distance(an, p.Center) / 16f:0}格 约{latch:0}帧挂上 光束{reach:0}帧后到 落点在光束后{behindDeg:0}° 领先角每帧掉{MathHelper.ToDegrees(rate):0.0}° 人({p.Center.X / 16f:0},{p.Center.Y / 16f:0})");
						_rayHookTick = now;
					}
					_rayHookLive = true; _rayHookIntent = hi; _rayHookAnchor = an;
					why = $"死光 {reach:0}帧后扫到 钩到对面 落点({(int)(an.X / 16f)},{(int)(an.Y / 16f)})";
					return FromIntent(hi, an);
				}
				// 【穿过去】已经在光里,或者马上扫到又没钩点:逆着转动方向走,挨一下(40 帧无敌)也比跟着光束转连挨强
				if (inside || reach <= RayCrossFrames)
				{
					if (!inside && _rayNoAnchorIdent != pr.identity)
					{
						_rayNoAnchorIdent = pr.identity;
						DiagLog.Write($"[deathray] 没钩点 #{pr.identity} 32 个方向:近于3.5格{_raNear} 在光束前面{_raFront} 来不及{_raSlow} 贴着眼{_raEye} 出框{_raBox} 竖着钩不了{_raVert} 射程内没方块{_raEmpty} | 人({p.Center.X / 16f:0},{p.Center.Y / 16f:0}) 离眼{dl / 16f:0}格 领先角每帧掉{MathHelper.ToDegrees(rate):0.0}° 钩在飞{_movement.HookBusy}");
					}
					var ci = CrossIntent(p, -t);
					ForceRay(ci, null);
					why = inside ? $"死光 在光里 逆着转穿出去" : $"死光 {reach:0}帧后扫到 没钩点 逆着转穿过去";
					return FromIntent(ci);
				}
				// 【贴着头就顺着转跑】(主播 11-11 夜:"大激光还有一个躲避方法,就是飞高,飞到月总头上去")。离眼近时人绕眼睛的角速度大:
				// 离眼 8 格(128px)悬浮板 10px/帧 = 4.5°/帧,光束 0.667°/帧,月总挪动也追不上。离眼 RayCloseCells 格内、
				// 光束 RayCloseFrames 帧内到:强制顺着转动方向跑(能悬停就悬停),跑到扫角尽头外面就安全
				if (dl < RayCloseCells * 16f && reach <= RayCloseFrames)
				{
					var fi = CrossIntent(p, t);
					ForceRay(fi, null);
					why = $"死光 贴头{dl / 16f:0}格 顺着转跑 {reach:0}帧后到";
					return FromIntent(fi);
				}
				int hx = System.MathF.Abs(t.X) * 2f > System.MathF.Abs(t.Y) ? System.Math.Sign(t.X) : 0;
				int vy = System.MathF.Abs(t.Y) * 2f > System.MathF.Abs(t.X) ? System.Math.Sign(t.Y) : 0;
				Dir dir = (hx, vy) switch
				{
					(1, 0) => Dir.Right, (-1, 0) => Dir.Left, (0, 1) => Dir.Down, (0, -1) => Dir.Up,
					(1, 1) => Dir.DownRight, (1, -1) => Dir.UpRight, (-1, 1) => Dir.DownLeft, _ => Dir.UpLeft
				};
				why = $"死光 领先{MathHelper.ToDegrees(rel):0}° 离眼{dl / 16f:0}格 顺着转";
				return RuleAction(dir, hx != 0 ? Size.Small : Size.None, vy != 0 ? Size.Small : Size.None);
			}
			return null;
		}


		// 【死光开火前飞到头上方】(主播 11-11 夜:"飞高,飞到月总头上去,垂直快速提升方法可以是史莱姆鞍")。
		// 头 ai0 == 1 是死光招式,招式内第 180 帧开火(DodgePlanner.MLDeathrayIn 按招式表算还剩几帧)。RayPrepFrames 帧内:
		// 往"眼睛正上方 RayPrepAboveCells 格"去,到了就在那附近待着。离得近,光束出来以后人绕眼睛的角速度大,顺着转跑就甩开(见上面贴头那支)。
		// 只是偏好(规划器在安全候选里挑);要往上 RaySaddleCells 格以上、而 UpLarge(史莱姆鞍起跳/飞)这一帧安全,就强制它
		// 11-12 实测:核心以 ≤8px/帧追"人下方 130px"(IL),头总回到人头顶约 16 格,飞不上去;飞高了附近没方块,钩爪也用不了 → 两支先关(0)
		const float RayCloseCells = 0f, RayCloseFrames = 40f, RayPrepAboveCells = 8f, RaySaddleCells = 6f;
		const int RayPrepFrames = 0;
		const float MLBoxUpCells = 0f;
		const float EmpressBoxUpCells = 0f;   // 配长戟墙规则用的(往上挪),规则默认关 → 不放
		static int _rayPrepLogHead = -1;
		static uint _rayPrepLogTick;

		static DodgeAction? DeathrayPrepRule(Player p, out string why)
		{
			why = "";
			int hi = NPC.FindFirstNPC(NPCID.MoonLordHead);
			if (hi < 0) return null;
			var head = Main.npc[hi];
			int k = Port.DodgePlanner.MLDeathrayIn(head);
			if (k < 1 || k > RayPrepFrames) return null;
			Vector2 target = head.Center + new Vector2(0f, -RayPrepAboveCells * 16f);
			Vector2 d = target - p.Center;
			if (_rayPrepLogHead != hi || Main.GameUpdateCount - _rayPrepLogTick > 200)
			{
				_rayPrepLogHead = hi; _rayPrepLogTick = Main.GameUpdateCount;
				DiagLog.Write($"[deathray] 头还有{k}帧放死光 去头上方 头({head.Center.X / 16f:0},{head.Center.Y / 16f:0}) 人({p.Center.X / 16f:0},{p.Center.Y / 16f:0}) 差({d.X / 16f:0},{d.Y / 16f:0})格 鞍{Port.GameMovement.EquippedVerticalMount(p)} 翅{p.wingTime:0}");
			}
			if (d.Length() < 3f * 16f) { why = $"死光还有{k}帧 在头上方等"; return RuleAction(Dir.Stay, Size.None, Size.None); }
			int x = System.MathF.Abs(d.X) > 2f * 16f ? System.Math.Sign(d.X) : 0;
			int y = System.MathF.Abs(d.Y) > 2f * 16f ? System.Math.Sign(d.Y) : 0;
			Dir dir = (x, y) switch
			{
				(1, 0) => Dir.Right, (-1, 0) => Dir.Left, (0, 1) => Dir.Down, (0, -1) => Dir.Up,
				(1, 1) => Dir.DownRight, (1, -1) => Dir.UpRight, (-1, 1) => Dir.DownLeft, (-1, -1) => Dir.UpLeft, _ => Dir.Stay
			};
			why = $"死光还有{k}帧 去头上方 差({d.X / 16f:0},{d.Y / 16f:0})格";
			if (-d.Y > RaySaddleCells * 16f)
			{
				// 往上差得多:史莱姆鞍起跳(没鞍就是按住跳飞),这一帧安全才强制
				var up = new Port.DodgeIntent(Port.DodgeDirection.Up, Port.Magnitude.None, Port.Magnitude.Large, false);
				ForceRay(up, null, safeOnly: true);
			}
			return RuleAction(dir, x != 0 ? Size.Small : Size.None, y != 0 ? Size.Small : Size.None);
		}

		// ── 【光之女皇:太阳舞前提前拉开】(11-12 白天女皇)──
		// 原版 AI_120(IL 核对):选招(ai0=1)时 ai0 = 招式表[ai2 % 表长],然后 ai2++ → 任何时候 ai2 % 表长 就是"下一招"。
		//   一阶段(表长 10):七彩矢2 冲刺8 太阳舞6 冲刺8 彩虹5 七彩矢2 冲刺8 长戟4 冲刺8 彩虹5(冲刺 8/9 按人在左右)
		//   二阶段:长戟墙7 七彩矢2 冲刺8 [长戟11,专家/白天才有] 彩虹5 七彩矢2 太阳舞6 长戟4 冲刺8 七彩矢12
		// 白天(或专家)太阳舞 8 根光束,ai1=0/60/120 各放一轮(两组错开 22.5°),每根活 180 帧、前 60 帧不伤人;光束长 800·scale,
		// 510px 内宽 70、660 内宽 42、再往外宽 7。几轮叠起来光束间只隔 10° 左右:离她 500px 内根本没空当,
		// 只有拉到 660px 外(细尖)或 800px 外(够不着)才安全。她跳舞时只以 3.6px/帧 往"人 + (−80,−500)"挪,人横着跑 6.5~10 跑得过。
		// 白天基线 13 秒死就是太阳舞(她悬在头顶 350px 时开舞)。下一招是太阳舞或正在跳:横着往远离她那边拉到 SunSafeCells 格外
		static readonly int[] EmpressCycle1 = { 2, 8, 6, 8, 5, 2, 8, 4, 8, 5 };
		static readonly int[] EmpressCycle2Expert = { 7, 2, 8, 11, 5, 2, 6, 4, 8, 12 };
		static readonly int[] EmpressCycle2 = { 7, 2, 8, 5, 2, 6, 4, 8, 12 };
		public static int SunSafeCells = 52;
		static int _empLastState = -1, _empPredicted = -1, _empSunSide;
		public static int EmpressPredictHits, EmpressPredictMiss;

		public static int EmpressNext(NPC n)
		{
			bool phase2 = n.ai[3] == 1f || n.ai[3] == 3f;
			bool expertLike = Main.expertMode || NPC.ShouldEmpressBeEnraged();
			int[] cyc = !phase2 ? EmpressCycle1 : expertLike ? EmpressCycle2Expert : EmpressCycle2;
			int i = (int)n.ai[2];
			return cyc[((i % cyc.Length) + cyc.Length) % cyc.Length];
		}

		static DodgeAction? EmpressSunRule(Player p, out string why)
		{
			why = "";
			int e = NPC.FindFirstNPC(NPCID.HallowBoss);
			if (e < 0) { _empLastState = -1; return null; }
			var n = Main.npc[e];
			int st = (int)n.ai[0];
			// 诊断:招式切换时对一下预测(9 当 8 算)
			if (st != _empLastState)
			{
				if (_empLastState == 1 && _empPredicted >= 0)
				{
					int a = st == 9 ? 8 : st, b = _empPredicted;
					if (a == b || st == 10) EmpressPredictHits++; else EmpressPredictMiss++;
					DiagLog.Write($"[empress] 换招 {_empLastState}→{st} 预测{b}{(a == b ? " 对" : st == 10 ? "(换阶段)" : " 错")} ai2={n.ai[2]:0} 阶段{n.ai[3]:0} 血{n.life}");
				}
				_empLastState = st;
			}
			int next = EmpressNext(n);
			if (st == 1) _empPredicted = next;
			if (!EmpSunOn || !EmpRulesActive()) return null;
			bool dancing = st == 6;
			// 下一招是太阳舞:选招那几帧,或前一招快完了(冲刺 ai1>85 已穿过人、七彩矢/其它 ai1>40)就开始拉
			bool soon = next == 6 && (st == 1 || (st is 8 or 9 ? n.ai[1] > 85f : n.ai[1] > 40f));
			if (!dancing && !soon) { _empSunSide = 0; return null; }
			Vector2 d = p.Center - n.Center;
			if (d.Length() >= SunSafeCells * 16f) return null;
			// 往远离她那边;贴着场地边(那边不到 25 格)时:还没开舞就换边,开舞了就往下拉竖直距离
			int side = _empSunSide != 0 ? _empSunSide : (System.MathF.Abs(d.X) > 32f ? System.Math.Sign(d.X) : (p.Center.X < (_planner.ArenaLeft + _planner.ArenaRight) * 0.5f ? 1 : -1));
			if (_planner.ArenaBox && _planner.ArenaRight > _planner.ArenaLeft)
			{
				float room = side > 0 ? _planner.ArenaRight - p.Center.X : p.Center.X - _planner.ArenaLeft;
				if (room < RoomCells * 16f)
				{
					if (dancing) { why = "女皇太阳舞 贴边往下拉"; return RuleAction(Dir.Down, Size.None, Size.Small); }
					side = -side;
				}
			}
			_empSunSide = side;
			why = $"女皇{(dancing ? "太阳舞" : "下一招太阳舞")} 往{(side > 0 ? "右" : "左")}拉开到{SunSafeCells}格";
			return RuleAction(side > 0 ? Dir.Right : Dir.Left, Size.Medium, Size.None);
		}

		// ── 【光之女皇:长戟墙(招式 7)】(11-12 白天,二阶段第一招,白天 3 场里 2 场死在这)──
		// 原版(IL 核对):ai1 每 40 帧一轮共 6 轮(0..200),每轮 19 根排在 1800/2520px 长的线上、离人 900/720px,等 60 帧再 40px/帧飞。
		// 白天方向 = Lerp(基准方向, 指向"人 + 人速度×20×i/18", 0.75):扇面朝人当时的位置收,最上/最下那根在人那一列各偏 ~290px,
		// 中间 19 根间隔 ~32px、没缝。轮 0 从左横着扎、轮 1 从右横着扎(下移 100) → 到达(~87/126 帧)时要竖着离开生成时的位置 ≥300px;
		// 轮 2/3 从上方两侧斜着扎、轮 4/5 从下方两侧往上扎 → 横着离开就行。规划器 30~60 帧的视野等看见时已经挪不开(第 1 场 9842 帧 0/16)。
		// 所以:前 LanceVertTicks 帧竖着走(上面地方够就往上:最上那根瞄准人本身、不带提前量),之后横着朝地方大的一侧一直跑
		const float LanceVertTicks = 125f, LanceDiagTicks = 90f, LanceRightCells = 60f;
		// 女皇这两条规则的偏好权重(规划器里 ×WI 0.5,一般规则是 1 → +0.5;层数/平台分动辄 2~3,往上挪的偏好一直"被否")。
		// 偏好只在安全(T0)候选之间比,不会为了它走进算到的危险
		public static float EmpressRuleWeight = 4f;
		// 夜里也开女皇规则(11-12 夜光测试用:/combat_tune {"emp_night":true})
		public static bool EmpRulesAtNight = false;
		// 女皇刚死、她的长戟还在(_lingering)时照上一刻算:白天召的就还当白天(11-12 免死统计里"长戟@死后"每几场就有一下)
		static bool _empWasDay;
		static bool EmpRulesActive()
		{
			if (NPC.AnyNPCs(NPCID.HallowBoss)) _empWasDay = ShieldParry.EmpressEnraged();
			else if (!_lingering) _empWasDay = false;
			return EmpRulesAtNight || ShieldParry.EmpressEnraged() || _lingering && _empWasDay;
		}
		static float _ruleWeight = 1f;
		static int _lanceUp, _lanceSide;
		static readonly Vector2[] _lanceSpawnAt = new Vector2[6];
		static DodgeAction? EmpressLanceWallRule(Player p, out string why)
		{
			why = "";
			int e = NPC.FindFirstNPC(NPCID.HallowBoss);
			if (e < 0 || !EmpLanceOn || !EmpRulesActive()) { _lanceUp = _lanceSide = 0; return null; }
			var n = Main.npc[e];
			int st = (int)n.ai[0];
			// 换阶段(10)之后一定是长戟墙:提前开始往上挪
			bool pre = st == 10;
			if (st != 7 && !pre) { _lanceUp = _lanceSide = 0; return null; }
			// 诊断:每轮生成时记人的位置,~87 帧后(长戟扫过人那一列)记位移
			if (st == 7)
			{
				int a1i = (int)n.ai[1];
				if (a1i % 40 == 0 && a1i <= 200) _lanceSpawnAt[a1i / 40] = p.Center;
				if (a1i >= 87 && (a1i - 87) % 40 == 0 && (a1i - 87) / 40 <= 5)
				{
					int k = (a1i - 87) / 40;
					Vector2 dd = p.Center - _lanceSpawnAt[k];
					DiagLog.Write($"[lancewall] 第{k}轮 生成时人({_lanceSpawnAt[k].X / 16f:0},{_lanceSpawnAt[k].Y / 16f:0}) 87帧后位移({dd.X / 16f:0.0},{dd.Y / 16f:0.0})格 翅{p.wingTime:0}");
				}
			}
			bool box = _planner.ArenaBox && _planner.ArenaRight > _planner.ArenaLeft;
			if (_lanceUp == 0)
			{
				float top = _planner.ArenaCenter.Y - _planner.ArenaHalfH;
				float bottom = _planner.ArenaCenter.Y + _planner.ArenaHalfH + _planner.ArenaDown;
				float upRoom = box ? p.Center.Y - top : 9999f, downRoom = box ? bottom - p.Center.Y : 0f;
				_lanceUp = upRoom >= 22f * 16f || upRoom >= downRoom ? -1 : 1;
			}
			// 横着的方向:第 2 轮从左上扎(往右挪 ~400px 就出扇面、往左要 500+),第 4 轮从左下同理,第 3/5 轮往右 600px 也够 →
			// 一直往右;右边不到 LanceRightCells 格才往左
			if (_lanceSide == 0)
			{
				float right = box ? _planner.ArenaRight - p.Center.X : 9999f, left = box ? p.Center.X - _planner.ArenaLeft : 0f;
				_lanceSide = right >= LanceRightCells * 16f || right >= left ? 1 : -1;
			}
			if (pre || n.ai[1] < LanceDiagTicks)
			{
				why = $"女皇长戟墙 前两轮横着扎,往{(_lanceUp < 0 ? "上" : "下")}挪";
				return RuleAction(_lanceUp < 0 ? Dir.Up : Dir.Down, Size.None, Size.Small);
			}
			if (n.ai[1] < LanceVertTicks)
			{
				why = $"女皇长戟墙 第1轮还没到、第2轮斜着来,往{(_lanceUp < 0 ? "上" : "下")}{(_lanceSide > 0 ? "右" : "左")}";
				Dir dg = (_lanceUp < 0, _lanceSide > 0) switch { (true, true) => Dir.UpRight, (true, false) => Dir.UpLeft, (false, true) => Dir.DownRight, _ => Dir.DownLeft };
				return RuleAction(dg, Size.Small, Size.Small);
			}
			why = $"女皇长戟墙 斜着扎,往{(_lanceSide > 0 ? "右" : "左")}一直跑";
			return RuleAction(_lanceSide > 0 ? Dir.Right : Dir.Left, Size.Medium, Size.None);
		}

		// ── 【光之女皇:长戟安全落点】(11-12,开关 EmpLanceSpotOn,默认开)──
		// 长戟(AI_179)等到 localAI0=60 后沿 ai0 方向 40px/帧直飞、360 消失;碰撞是中心 ±40px、宽 8 的线段。
		// 规划器只看 30~60 帧,长戟墙要提前 80 帧挪开。这里每 LanceSpotEvery 帧在人周围 ±40×±24 格(步长 3)挑落点:
		// 估计走到那里要 T 帧(横 7px/帧、上 5px/帧且要有翅膀、下 8px/帧),从 T−10 帧起没有任何长戟扫过它 = 安全;
		// 安全的里挑 T 最小的(再看离框中心),全不安全就挑"最早挨打 − T"最大的。然后把人往那边引
		// 11-12 进化:关掉它每分钟受击 ~3.1~3.5,开着 ~2.1,默认开
		public static bool EmpLanceSpotOn = true;
		const int LanceSpotEvery = 5;
		// 进化用(/combat_tune {"spot_speed":7,"spot_margin":14}):估计横着走多快、长戟两边留多少
		public static float SpotSpeed = 7f, SpotMargin = 14f;
		static uint _spotTick;
		static Vector2? _spot;
		static string _spotNote = "";
		static readonly System.Collections.Generic.List<(Vector2 c0, Vector2 dir, int wait, int birth, int life)> _spotLances = new();

		static DodgeAction? EmpressLanceSpotRule(Player p, out string why)
		{
			why = "";
			if (!EmpLanceSpotOn) { _spot = null; return null; }
			int e = NPC.FindFirstNPC(NPCID.HallowBoss);
			if (e < 0 && !_lingering || !EmpRulesActive()) { _spot = null; return null; }
			uint now = Main.GameUpdateCount;
			if (_spot == null || now - _spotTick >= LanceSpotEvery)
			{
				_spotTick = now;
				_spotLances.Clear();
				for (int i = 0; i < Main.maxProjectiles; i++)
				{
					var pr = Main.projectile[i];
					if (!pr.active || pr.type != ProjectileID.FairyQueenLance) continue;
					int l0 = (int)pr.localAI[0];
					if (l0 >= 340 || Vector2.DistanceSquared(pr.Center, p.Center) > 2000f * 2000f) continue;
					_spotLances.Add((pr.Center, pr.ai[0].ToRotationVector2(), System.Math.Max(0, 59 - l0), System.Math.Max(0, 61 - l0), 359 - l0));
				}
				// 长戟墙/换阶段时就算现在没长戟也要找(下一轮马上来);别的时候没有还没飞过去的长戟就不管
				int st = e >= 0 ? (int)Main.npc[e].ai[0] : -1;
				if (_spotLances.Count == 0 && st != 7) { _spot = null; return null; }
				FindLanceSpot(p);
			}
			if (_spot is not Vector2 q) return null;
			Vector2 d = q - p.Center;
			if (System.MathF.Abs(d.X) < 24f && System.MathF.Abs(d.Y) < 24f) return null;
			int x = System.MathF.Abs(d.X) >= 24f ? System.Math.Sign(d.X) : 0;
			int y = System.MathF.Abs(d.Y) >= 24f ? System.Math.Sign(d.Y) : 0;
			Dir dir = (x, y) switch
			{
				(1, 0) => Dir.Right, (-1, 0) => Dir.Left, (0, 1) => Dir.Down, (0, -1) => Dir.Up,
				(1, 1) => Dir.DownRight, (1, -1) => Dir.UpRight, (-1, 1) => Dir.DownLeft, _ => Dir.UpLeft
			};
			why = "女皇长戟 去安全落点";
			return RuleAction(dir, x != 0 ? Size.Small : Size.None, y != 0 ? Size.Small : Size.None);
		}

		static void FindLanceSpot(Player p)
		{
			Vector2 pc = p.Center;
			float wingPx = p.wingTime * 5f;
			Vector2 best = pc; float bestKey = float.MaxValue; bool bestSafe = false;
			float bestUnsafeSlack = float.MinValue; Vector2 bestUnsafe = pc;
			for (int gx = -40; gx <= 40; gx += 3)
			for (int gy = -24; gy <= 24; gy += 3)
			{
				Vector2 q = pc + new Vector2(gx * 16f, gy * 16f);
				if (_planner.ArenaBox && _planner.BoxOutside(q) > 0f) continue;
				if (Terraria.Collision.SolidCollision(q - new Vector2(10f, 21f), 20, 42)) continue;
				float up = System.MathF.Max(0f, -gy * 16f), down = System.MathF.Max(0f, gy * 16f);
				if (up > 48f && up > wingPx + 48f) continue;   // 翅膀不够飞上去
				float T = System.MathF.Max(System.MathF.Abs(gx * 16f) / SpotSpeed, System.MathF.Max(up / (SpotSpeed * 5f / 7f), down / 8f)) + 3f;
				float earliest = float.MaxValue;
				foreach (var (c0, dir, wait, birth, life) in _spotLances)
				{
					Vector2 rel = q - c0;
					Vector2 perp = new(-dir.Y, dir.X);
					float ext = 4f + System.MathF.Abs(perp.X) * 10f + System.MathF.Abs(perp.Y) * 21f + SpotMargin;
					if (System.MathF.Abs(Vector2.Dot(rel, perp)) > ext) continue;
					float s = Vector2.Dot(rel, dir);
					float along = 40f + System.MathF.Abs(dir.X) * 10f + System.MathF.Abs(dir.Y) * 21f + SpotMargin;
					// 长戟中心 s(t) = 40·(t − wait),盖住 [s − along, s + along] 的那几帧
					float tIn = wait + (s - along) / 40f, tOut = wait + (s + along) / 40f;
					if (tOut < birth) continue;
					tIn = System.MathF.Max(tIn, birth);
					if (tOut > life) tOut = life;
					if (tOut < tIn) continue;
					if (tOut < T - 10f) continue;   // 到之前就扫过去了
					earliest = System.MathF.Min(earliest, tIn);
				}
				// 离框中心远一点扣一点,免得挤到边上下一轮没地方挪
				float center = _planner.ArenaBox ? System.MathF.Abs(q.X - _planner.ArenaCenter.X) / 16f * 0.05f : 0f;
				if (earliest == float.MaxValue)
				{
					float key = T + center;
					if (key < bestKey) { bestKey = key; best = q; bestSafe = true; }
				}
				else if (!bestSafe)
				{
					float slack = earliest - T;
					if (slack > bestUnsafeSlack) { bestUnsafeSlack = slack; bestUnsafe = q; }
				}
			}
			Vector2 pick = bestSafe ? best : bestUnsafe;
			string note = bestSafe ? $"安全 ({(pick.X - pc.X) / 16f:0},{(pick.Y - pc.Y) / 16f:0})格 约{bestKey:0}帧" : $"没有安全的 挑余量{bestUnsafeSlack:0}帧 ({(pick.X - pc.X) / 16f:0},{(pick.Y - pc.Y) / 16f:0})格";
			if (_spot == null || Vector2.Distance(_spot.Value, pick) > 64f || bestSafe != _spotNote.StartsWith("安全"))
				DiagLog.Write($"[lancespot] 长戟{_spotLances.Count}根 {note}");
			_spotNote = note;
			_spot = pick;
		}

		// ── 【光之女皇:七彩矢】(11-12 白天:每 2 帧一发共 30 发,timeLeft 140..30 按 SmoothStep 追人到 30px/帧)──
		// 第五版两场都死在一阶段七彩矢:人在平台上左右小步挪(地面跑速 < 悬停 10),9 帧里安全候选 3→0。
		// 追踪弹转向慢,朝一边一直全速跑它们只能追在后面(11-11 夜里的结论)。场上还有在追的七彩矢就锁定一侧横着跑
		static int _boltSide;
		// 11-12 05:5x 默认按"白天+免死"进化结果(evolve.sh 第七次,~50 场):七彩矢规则开、太阳舞规则关、长戟墙规则关(落点规则代替);/combat_tune 可改
		public static bool EmpSunOn = false, EmpLanceOn = false, EmpBoltOn = true;
		static DodgeAction? EmpressBoltRule(Player p, out string why)
		{
			why = "";
			int e = NPC.FindFirstNPC(NPCID.HallowBoss);
			if (e < 0 || !EmpBoltOn || !EmpRulesActive()) { _boltSide = 0; return null; }
			bool live = false;
			for (int i = 0; i < Main.maxProjectiles && !live; i++)
			{
				var pr = Main.projectile[i];
				live = pr.active && pr.hostile && pr.type == ProjectileID.HallowBossRainbowStreak && pr.timeLeft > 25
					&& Vector2.DistanceSquared(pr.Center, p.Center) < 1600f * 1600f;
			}
			if (!live) { _boltSide = 0; return null; }
			bool box = _planner.ArenaBox && _planner.ArenaRight > _planner.ArenaLeft;
			float right = box ? _planner.ArenaRight - p.Center.X : 9999f, left = box ? p.Center.X - _planner.ArenaLeft : 9999f;
			if (_boltSide == 0) _boltSide = right >= left ? 1 : -1;
			// 跑到边上(不到 12 格)才掉头
			if ((_boltSide > 0 ? right : left) < 12f * 16f) _boltSide = -_boltSide;
			why = $"女皇七彩矢 往{(_boltSide > 0 ? "右" : "左")}一直跑";
			return RuleAction(_boltSide > 0 ? Dir.Right : Dir.Left, Size.Medium, Size.None);
		}

		// 【机械骷髅王转圈追人】(11-13 专家测试:战士 43 秒、法师 26 秒都死在头撞上,一下 68~109 血)。
		// 转圈阶段(ai[1] = 1,天亮狂暴 = 2)头一边转一边朝人追,走的是弧线:冲撞规则要"速度够快且直线朝我"(cos>0.85)常常不触发;
		// 它又是 Hovers,在头顶时水平距离带不算数,于是被它从上面砸下来。头在 PrimeSpinCells 格内:背着它跑,
		// 它在上面就往斜下跑,在下面(或同高)就往斜上飞
		const float PrimeSpinCells = 20f;
		static DodgeAction? PrimeSpinRule(Player p, out string why)
		{
			why = "";
			int h = NPC.FindFirstNPC(NPCID.SkeletronPrime);
			if (h < 0) return null;
			var n = Main.npc[h];
			if (!(n.ai[1] == 1f || n.ai[1] == 2f)) return null;
			Vector2 d = p.Center - n.Center;   // 头 → 我
			float len = d.Length();
			if (len > PrimeSpinCells * 16f) return null;
			bool right = d.X >= 0f;
			bool headAbove = d.Y > 0f;          // 我在头下面
			// 【机械魔美杜莎】(天顶,11-29 实测死因):毁灭者的头钉在骷髅王下面 100px、身子一串挂下来(NPC.cs:53304),
			// 人在它下面往斜下跑正好撞进毁灭者身子(一下 627)。美杜莎时只横着跑,不往下
			bool mech = NPC.IsMechQueenUp;
			Dir dir = right ? (headAbove ? (mech ? Dir.Right : Dir.DownRight) : Dir.UpRight) : (headAbove ? (mech ? Dir.Left : Dir.DownLeft) : Dir.UpLeft);
			why = $"机械骷髅王转圈 {len / 16f:0}格,背着它往{(right ? "右" : "左")}{(headAbove ? (mech ? "(美杜莎,身下挂着毁灭者,不往下)" : "下") : "上")}跑";
			// 贴得太近(10 格内)跑不过它的头:有克苏鲁之盾这类冲刺就往外冲一下(11-13 战士被头贴着 2.7 秒连撞 4 下)
			if (len < 10f * 16f && DashGuard.Request(p, right ? 1 : -1, $"机械骷髅王的头 {len / 16f:0}格")) why += ",冲刺";
			return RuleAction(dir, Size.Medium, Size.Small);
		}

		// 【骷髅王转圈】(11-17 主播:"优化算法,打赢骷髅王")。直播 5 场 + 测试基线:头转圈(ai[1]=1,400 帧)时追上人,
		// 人在头底下左右晃,无敌帧一过(40 帧)就再撞一下,一圈连挨 4~6 下 60~86 血。原版转圈每帧直接朝目标玩家飞(见 DodgePlanner.FillSkel),
		// 专家速度 3.5~4(远了更快),人跑 3.6~3.75:一直往一个方向跑能把它吊在身后 10 格左右,来回换方向就是迎着它撞。
		//   盯我:背着它定一个方向一直跑(这一圈粘住,不来回换),10 格内有克苏鲁之盾就往前冲;
		//         前面不到 SkelRoomCells 格就要掉头:不在最底层就往下穿一层再往回跑(头从上面追下来,下面过得去),在最底层就往回斜上甩钩;
		//         刚挨过一下(无敌帧还剩 15 帧以上)头又贴着:趁无敌直接从它身边穿过去往回跑并冲刺,不在它底下等第二下
		//   快开转(SkelPreFrames 帧内)而且离头最近(原版开转时 TargetClosest):先往场地中间挪,两边都留地方
		//   盯队友:离头 SkelMateCells 格内就背着它走开,别挡在队友和头之间
		const float SkelSpinCells = 30f, SkelRoomCells = 7f, SkelTurnCells = 15f, SkelMateCells = 14f, SkelPreFrames = 240f, SkelEndCells = 6f;
		public static float SkelRuleWeight = 3f;
		static int _skelSide;
		static DodgeAction? SkeletronSpinRule(Player p, out string why)
		{
			why = "";
			int h = NPC.FindFirstNPC(NPCID.SkeletronHead);
			if (h < 0) { _skelSide = 0; return null; }
			var n = Main.npc[h];
			bool spin = n.ai[1] == 1f;
			bool soon = n.ai[1] == 0f && n.ai[2] >= 800f - SkelPreFrames;
			if (!spin) _skelSide = 0;
			if (!spin && !soon) return null;
			Vector2 d = p.Center - n.Center;   // 头 → 我
			float len = d.Length();
			bool me = spin ? n.target == p.whoAmI : ClosestPlayer(n) == p.whoAmI;
			if (!me)
			{
				if (!spin || len > SkelMateCells * 16f) return null;
				why = $"骷髅王转圈追队友,离头 {len / 16f:0}格,背着它走开";
				return RuleAction(d.X >= 0f ? Dir.Right : Dir.Left, Size.Small, Size.None);
			}
			bool box = _planner.ArenaBox && _planner.ArenaRight > _planner.ArenaLeft;
			// 【开转前先去场地一端】(11-17 主播:"角色没有长期规划走位,会被经常压入死角")。开转时刻是定的(悬停计时 800 帧),
			// 一圈 400 帧、人跑 3.6~3.75 → 约 90 格,刷怪场 100 宽:开转时站在一端,一圈正好从这头跑到那头,中途不用掉头。
			// 以前站哪算哪,跑到墙根才想掉头,头贴着换不了层,只能硬吃。只有现在被盯的那个去;没被盯的不去同一端
			if (soon)
			{
				if (!box || n.target != p.whoAmI) return null;
				float leftRoom = p.Center.X - _planner.ArenaLeft, rightRoom = _planner.ArenaRight - p.Center.X;
				int end = leftRoom <= rightRoom ? -1 : 1;
				float toEnd = System.MathF.Min(leftRoom, rightRoom) - SkelEndCells * 16f;
				if (toEnd <= 16f) return null;
				why = $"骷髅王还有{800f - n.ai[2]:0}帧转圈,先去场地{(end > 0 ? "右" : "左")}端(还差{toEnd / 16f:0}格),开转后一路跑到另一端";
				return RuleAction(end > 0 ? Dir.Right : Dir.Left, Size.Small, Size.None);
			}
			if (len > SkelSpinCells * 16f) return null;
			float RoomOf(int side) => !box ? 9999f : side > 0 ? _planner.ArenaRight - p.Center.X : p.Center.X - _planner.ArenaLeft;
			// 开转那一刻定方向:地方大的一边;头已经横着偏到那边 8 格以上才改往另一边(11-17 第一场:背着头跑,跑进了场地左墙根)
			if (_skelSide == 0)
			{
				int roomy = RoomOf(1) >= RoomOf(-1) ? 1 : -1;
				_skelSide = System.MathF.Sign(-d.X) == roomy && System.MathF.Abs(d.X) > 8f * 16f ? -roomy : roomy;
			}
			float roomAhead = RoomOf(_skelSide);
			bool headAhead = System.MathF.Sign(-d.X) == _skelSide && System.MathF.Abs(d.X) > 2f * 16f;   // 头跑到我前面去了
			// 【趁无敌帧穿过去】刚挨过一下、头还贴着:无敌帧里撞不疼,往地方大的一边跑、能冲就冲,不管头在不在那边
			// (规划器那边无敌帧内的接触也不算危险,见 DodgePlanner ThreatKind.Skel)。11-17 第一场:翻了方向下一帧"头在前面"又翻回来,人一直在墙根
			if (p.immune && p.immuneTime > 8 && len < 8f * 16f)
			{
				_skelSide = RoomOf(1) >= RoomOf(-1) ? 1 : -1;
				DashGuard.Request(p, _skelSide, "骷髅王:刚挨过一下,趁无敌穿过去");
				why = $"骷髅王转圈,无敌还有{p.immuneTime}帧,穿过它往{(_skelSide > 0 ? "右" : "左")}跑";
				return RuleAction(_skelSide > 0 ? Dir.Right : Dir.Left, Size.Small, Size.None);
			}
			// 头跑到前面去了:另一边地方够就掉头背着它跑
			if (headAhead && RoomOf(-_skelSide) >= SkelRoomCells * 16f) { _skelSide = -_skelSide; roomAhead = RoomOf(_skelSide); }
			if (roomAhead < SkelTurnCells * 16f)
			{
				bool bottom = _planner.ArenaFloorY > 0f && p.Bottom.Y >= _planner.ArenaFloorY - 4 * 16f;
				int back = -_skelSide;
				// 已经和头错开一层(竖着差 5 格以上):往回跑
				if (System.MathF.Abs(d.Y) >= 5f * 16f)
				{
					_skelSide = back;
					if (len < 14f * 16f) DashGuard.Request(p, _skelSide, "骷髅王:错开一层往回跑");
					why = $"骷髅王转圈,和头错开 {d.Y / 16f:0}格,往{(_skelSide > 0 ? "右" : "左")}跑回去";
					return RuleAction(_skelSide > 0 ? Dir.Right : Dir.Left, Size.Small, Size.None);
				}
				// 头还远(9 格外)才换层:贴着的时候换层只会被它从上面/下面截住,不如接着往前跑,挨一下再趁无敌穿回来
				if (len > 9f * 16f)
				{
					if (!bottom)
					{
						why = $"骷髅王转圈,{(_skelSide > 0 ? "右" : "左")}边只剩{roomAhead / 16f:0}格,往下穿一层再回头";
						return RuleAction(_skelSide > 0 ? Dir.DownRight : Dir.DownLeft, Size.Small, Size.Large);
					}
					why = $"骷髅王转圈,最底层只剩{roomAhead / 16f:0}格,往上甩钩换层再回头";
					return RuleAction(_skelSide > 0 ? Dir.UpRight : Dir.UpLeft, Size.Small, Size.Medium);
				}
			}
			if (len < 12f * 16f) DashGuard.Request(p, _skelSide, $"骷髅王的头 {len / 16f:0}格");
			why = $"骷髅王转圈 {len / 16f:0}格,背着它往{(_skelSide > 0 ? "右" : "左")}一直跑(前面{System.MathF.Min(roomAhead, 999f * 16f) / 16f:0}格)";
			return RuleAction(_skelSide > 0 ? Dir.Right : Dir.Left, Size.Small, Size.None);
		}

		static int ClosestPlayer(NPC n)
		{
			int best = -1; float bd = float.MaxValue;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var o = Main.player[i];
				if (o == null || !o.active || o.dead) continue;
				float dd = Vector2.DistanceSquared(o.Center, n.Center);
				if (dd < bd) { bd = dd; best = i; }
			}
			return best;
		}

		// 【冲刺躲子弹】(11-13 主播:"激光眼躲闪,其实如果配合克苏鲁盾牌很好躲")。
		// 敌方子弹按它现在的速度往前推 ShotDashFrames 帧,会撞上人的碰撞箱、又是竖着/斜着来的(横冲能离开它的线):
		// 往离开那条线的一侧冲一下。横着飞来的(|vx| 远大于 |vy|)横冲没用,交给规划器跳/飞。只是顺手请求冲刺,不抢走位的动作
		const int ShotDashFrames = 12;
		static int _shotDashFor = -1;
		static void ShotDash(Player p)
		{
			if (p.dashDelay != 0) return;
			Rectangle me = p.Hitbox;
			me.Inflate(4, 4);
			int best = -1, bestT = int.MaxValue;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!ZenithThreats.Threat(pr) || i == _shotDashFor) continue;
				Vector2 v = pr.velocity * (pr.extraUpdates + 1);
				if (v.LengthSquared() < 16f) continue;   // 慢的(4px/帧以下)走位来得及
				if (System.MathF.Abs(v.X) > System.MathF.Abs(v.Y) * 2.5f) continue;   // 横着飞的,横冲躲不开
				if (Vector2.DistanceSquared(pr.Center, p.Center) > 40f * 16f * 40f * 16f) continue;
				Rectangle r = pr.Hitbox;
				for (int t = 1; t <= ShotDashFrames; t++)
				{
					r.X = (int)(pr.position.X + v.X * t); r.Y = (int)(pr.position.Y + v.Y * t);
					if (r.Intersects(me)) { if (t < bestT) { bestT = t; best = i; } break; }
				}
			}
			if (best < 0) return;
			var s = Main.projectile[best];
			Vector2 sv = s.velocity;
			// 往哪边冲:人在弹道的哪一侧就往哪侧;几乎正中就往场地里地方大的那边
			float cross = sv.X * (p.Center.Y - s.Center.Y) - sv.Y * (p.Center.X - s.Center.X);
			int dir = System.MathF.Abs(sv.Y) > 0.1f ? (cross * System.MathF.Sign(sv.Y) < 0f ? 1 : -1) : 0;
			if (dir == 0 || System.MathF.Abs(p.Center.X - s.Center.X) < 8f)
			{
				bool box = _planner.ArenaBox && _planner.ArenaRight > _planner.ArenaLeft;
				dir = !box || _planner.ArenaRight - p.Center.X >= p.Center.X - _planner.ArenaLeft ? 1 : -1;
			}
			if (DashGuard.Request(p, dir, $"{s.Name} {bestT} 帧后打中")) _shotDashFor = best;
		}

		static DodgeAction? Rule(Player p, NPC boss, out string why)
		{
			why = "";
			_ruleWeight = 1f;
			ShotDash(p);
			if (DeathrayRule(p, out why) is { } ray) return ray;
			if (DeathrayPrepRule(p, out why) is { } prep) return prep;
			if (PrimeSpinRule(p, out why) is { } spin) return spin;
			if (SkeletronSpinRule(p, out why) is { } skel) { _ruleWeight = SkelRuleWeight; return skel; }
			if (EyeKiteRule(p, out why) is { } eyeKite) { _ruleWeight = EyeKiteWeight; return eyeKite; }
			if (KingKiteRule(p, out why) is { } kingKite) { _ruleWeight = KingKiteWeight; return kingKite; }
			if (QueenBeeRule(p, out why) is { } beeRule) { _ruleWeight = BeeRuleWeight; return beeRule; }   // 12-01 蜂王:别出丛林、冲撞姿态骑鞍跳(Dodge.Bee.cs)
			// 毁灭者的头冲过来:不管现在盯的是哪一节,先沿冲撞线的法向让开
			var head = DestroyerHeadComing(p);
			if (head != null) boss = head;
			// 世纪之花:盯着的是钩子/触手(Boss() 挑最近的部件,钩子常钉在人旁边的墙上)时,距离带和冲刺都按本体算。
			// 以前就是因为对着钩子量,世纪之花不敢设 KeepMin(11-09 主播:"主要问题是距离世纪之花太过近了……拉开到 35 格就很好打","是子弹没躲掉")
			if (boss.type != NPCID.Plantera && BossBook.Canonical(boss.type) == NPCID.Plantera)
			{
				int body = NPC.FindFirstNPC(NPCID.Plantera);
				if (body >= 0) boss = Main.npc[body];
			}
			var info = BossBook.Of(boss.type);
			Vector2 d = p.Center - boss.Center;   // boss → 我
			float len = d.Length();
			float speed = boss.velocity.Length();
			if (head != null || info.Charges && speed >= info.ChargeSpeed && len > 1f)
			{
				float cos = Vector2.Dot(boss.velocity, d) / (speed * len);
				float frames = len / speed;
				if (head != null || cos > 0.85f && frames < 45f)
				{
					// 冲刺线的法向,取我所在的那一侧,沿它往外走。
					// 【人几乎在冲刺线上时沿用上一次选的那一侧】:11-07 毁灭者那场,离线不到一格时法向的正负每帧翻,
					// 规则在 LeftSmall/RightSmall 之间来回换,等于原地不动被撞
					Vector2 n = new(-boss.velocity.Y, boss.velocity.X);
					n /= speed;
					float side = Vector2.Dot(n, d);
					bool recent = _chargeWho == boss.whoAmI && Main.GameUpdateCount - _chargeTick < 30;
					int s = System.MathF.Abs(side) < 24f && recent ? _chargeSide : (side >= 0f ? 1 : -1);
					_chargeWho = boss.whoAmI; _chargeTick = Main.GameUpdateCount; _chargeSide = s;
					if (s < 0) n = -n;
					why = head != null ? $"毁灭者头冲过来 {speed:0.0}px/f {frames:0}帧" : $"charge {speed:0.0}px/f {frames:0}帧";
					// 快撞上了(20 帧内)而且往外是横着的:有冲刺就冲一下离开冲撞线(11-13 主播:"克苏鲁之盾用的不是很好")
					if (frames < 20f && System.MathF.Abs(n.X) >= 0.5f && DashGuard.Request(p, n.X > 0f ? 1 : -1, why)) why += ",冲刺";
					if (System.MathF.Abs(n.X) >= System.MathF.Abs(n.Y) * 0.5f)
						return RuleAction(n.X > 0f ? Dir.Right : Dir.Left, Size.Medium, Size.None);
					// 【场地最底层不往下躲】(11-15 主播:骷髅王第二场"人物卡在了平台左下角出不了")。冲撞线法向朝下时规则一直按下,
					// 人从刷怪场2 最底层(640 行)穿下去掉到 653~655 行,头顶 0 格的窄缝里(左下是地牢砖),骷髅王贴脸连打三下死了。
					// 有场地框、人在最底层站位往上 4 格以内或更低:改成横着往离 boss 远的一边躲(能冲刺就冲)
					if (n.Y > 0f && _planner.ArenaBox && _planner.ArenaFloorY > 0f && p.Bottom.Y >= _planner.ArenaFloorY - 4 * 16f)
					{
						int awayDir = d.X >= 0f ? 1 : -1;
						why += ",最底层不往下躲";
						DashGuard.Request(p, awayDir, why);
						return RuleAction(awayDir > 0 ? Dir.Right : Dir.Left, Size.Medium, Size.None);
					}
					return RuleAction(n.Y < 0f ? Dir.Up : Dir.Down, Size.None, Size.Small);
				}
			}
			if (EmpressSunRule(p, out string sunWhy) is { } sun) { why = sunWhy; _ruleWeight = EmpressRuleWeight; return sun; }
			if (EmpressLanceSpotRule(p, out string spotWhy) is { } spot) { why = spotWhy; _ruleWeight = EmpressRuleWeight; return spot; }
			if (EmpressLanceWallRule(p, out string lwWhy) is { } lw) { why = lwWhy; _ruleWeight = EmpressRuleWeight; return lw; }
			if (EmpressBoltRule(p, out string boltWhy) is { } bolt) { why = boltWhy; _ruleWeight = EmpressRuleWeight; return bolt; }
			// 【喷火时、喷火之前离魔焰眼远点】(主播 11-07:先说"围着它转圈",试了一场偏好全被否,改成"喷火以及喷火之前快点拉开")。
			// 原版(IL 核过)魔焰眼二阶段喷火时只以 4 px/帧、每帧改 0.1 往玩家旁边 180px 靠;魔眼烈火 24 px/帧、只活 15 帧、
			// 算伤害的框 66×66,最远约 22 格。火压上来以后所有候选都是 T2、偏好轮不到比,所以要在它喷之前(变身、二阶段最后一冲)就往外走。
			// 规则只给偏好(沿 它→我 往外);真正起作用的是规划器里"离它远了多少"那项(DodgePlanner.FlameSource)
			var spaz = SpazFlaming(p);
			if (spaz != null)
			{
				Vector2 dd = p.Center - spaz.Center;
				float L = System.MathF.Max(1f, dd.Length());
				if (L >= FlameSafeCells * 16f) goto noFlame;
				Vector2 want = dd / L;
				why = $"离喷火的魔焰眼远点 {L / 16f:0}格";
				Dir h = want.X > 0.3f ? Dir.Right : want.X < -0.3f ? Dir.Left : Dir.Stay;
				Dir v = want.Y > 0.3f ? Dir.Down : want.Y < -0.3f ? Dir.Up : Dir.Stay;
				Dir dir = (h, v) switch
				{
					(Dir.Right, Dir.Up) => Dir.UpRight, (Dir.Right, Dir.Down) => Dir.DownRight, (Dir.Right, _) => Dir.Right,
					(Dir.Left, Dir.Up) => Dir.UpLeft, (Dir.Left, Dir.Down) => Dir.DownLeft, (Dir.Left, _) => Dir.Left,
					(_, Dir.Up) => Dir.Up, (_, Dir.Down) => Dir.Down, _ => Dir.Stay,
				};
				return RuleAction(dir, h != Dir.Stay ? Size.Small : Size.None, v != Dir.Stay ? Size.Small : Size.None);
			}
			noFlame:
			// 【射程外主动靠近】(11-13 主播:"当远离 boss 后,另一个没有仇恨的角色不会积极的贴近 boss 用钩爪或者位移道具,法师很多输出浪费")。
			// 原来拉近只有距离带那条:只看水平、只慢慢走;boss 在头顶很高、或者在带里但超出武器实际射程(实测射程比"横+竖 59 格"短),
			// 就既不靠近也打不到。现在:热键栏最远那把(WeaponRotation.MaxReachPx)够不着 boss(留 2 格)、身边没危险,就朝 boss 斜着靠过去;
			// 差 10 格以上用钩爪大步走并朝它冲刺。最远的武器都打不到"太近"那条线(纯近战打双子)就不硬冲
			bool outOfReach = OutOfReach(p, boss, out float reachPx, out float bossDist, out float reachLine, out bool outOfView, out bool aggroOnMe);
			int keepMinEff = aggroOnMe ? info.KeepMin : info.KeepMin / 2;
			// 队友倒了、boss 还在:拉远一半风筝着打(11-19,见 BossRegroup.MateDown)
			if (BossRegroup.MateDown(p)) keepMinEff = info.KeepMin * 3 / 2;
			// 11-28 G4:刚把教徒拉到开阔处、站住框开着(CultistPull.Holding)时不往 boss 靠 —— 教徒在墙里时"往它靠"就是走回窄处(复测 A 把)
			if (outOfReach && !TacticHasGoal && !ShotClose(p) && !DangerClose(p) && !CultistPull.Holding)
			{
				// 规则偏好加重(11-18 主播:"离 boss 太远时贴近 boss 的优先级不高")。偏好只在安全档最好的候选之间比,不会走进算到的危险
				_ruleWeight = ReachRuleWeight;
				Vector2 to = boss.Center - p.Center;
				bool far = bossDist > reachPx + 10f * 16f;
				Dir rh = to.X > 16f ? Dir.Right : to.X < -16f ? Dir.Left : Dir.Stay;
				Dir rv = to.Y < -64f ? Dir.Up : to.Y > 64f ? Dir.Down : Dir.Stay;
				Dir rd = (rh, rv) switch
				{
					(Dir.Right, Dir.Up) => Dir.UpRight, (Dir.Right, Dir.Down) => Dir.DownRight, (Dir.Right, _) => Dir.Right,
					(Dir.Left, Dir.Up) => Dir.UpLeft, (Dir.Left, Dir.Down) => Dir.DownLeft, (Dir.Left, _) => Dir.Left,
					(_, Dir.Up) => Dir.Up, (_, Dir.Down) => Dir.Down, _ => Dir.Stay,
				};
				if (rd != Dir.Stay)
				{
					why = outOfView ? $"出了画面上限 {bossDist / 16f:0}格,往 boss 靠{(aggroOnMe ? "" : "(仇恨在队友身上)")}"
						: $"射程外 {bossDist / 16f:0}格>{reachLine / 16f:0}格,往 boss 靠{(aggroOnMe ? "" : "(仇恨在队友身上)")}";
					// 靠近只用钩爪(Medium = 甩钩),不同时冲刺:两样一起会把钩子的拉扯打断
					return RuleAction(rd, rh != Dir.Stay ? (far ? Size.Medium : Size.Small) : Size.None, rv != Dir.Stay ? Size.Small : Size.None);
				}
			}
			// 往回走会掉出射程(离射程边不到 6 格)时,场地框先不往回拉,免得和上面这条来回拉扯
			bool nearReachEdge = reachPx > 0f && bossDist > reachPx - 6f * 16f;
			// 出了战斗区域：朝中心走（优先级在"冲刺来了"之后、距离带之前）。出界触发，回到软区以内（0.7R）才放手，
			// 免得在边界上来回抖。规划器模式下它只是偏好，往回走会撞照样先躲
			float arenaR = _planner.ArenaRadiusPx;
			if (arenaR > 0f && _planner.ArenaBox)
			{
				// 场地框:出框超过 BoxSoftPx 才接管,回到框里放手。横着出得多就横着回,竖着出得多就上下回
				float e = _planner.BoxOutside(p.Center);
				if (e > _planner.Tuning.BoxSoftPx) _arenaReturning = true;
				else if (e <= 0f) _arenaReturning = false;
				// 身边有危险时不接管(只留规划器打分里的框罚分),先躲
				if (_arenaReturning && !nearReachEdge && !DangerClose(p) && !ShotAhead(p, p.Center.X > _planner.ArenaCenter.X ? -1 : 1))
				{
					float offX = p.Center.X - _planner.ArenaCenter.X, offY = p.Center.Y - _planner.ArenaCenter.Y;
					float ox = System.MathF.Max(0f, System.MathF.Abs(offX) - _planner.ArenaHalfW);
					float oy = System.MathF.Max(0f, System.MathF.Abs(offY) - _planner.ArenaHalfH);
					why = $"出了场地框 {e / 16f:0}格";
					if (ox >= oy) return RuleAction(offX > 0f ? Dir.Left : Dir.Right, Size.Small, Size.None);
					return RuleAction(offY > 0f ? Dir.Up : Dir.Down, Size.None, Size.Small);
				}
			}
			else if (arenaR > 0f)
			{
				float off = p.Center.X - _planner.ArenaCenter.X;
				float dist = System.MathF.Abs(off);
				if (dist > arenaR) _arenaReturning = true;
				else if (dist < _planner.Tuning.BattleInnerFrac * arenaR) _arenaReturning = false;
				// 身边有危险、或往回走的那一路上有敌方弹幕(猪鲨停在原地的旋风柱)时不接管,交给规划器躲。
				// 11-10 晚猪鲨几场克苏鲁旋风的受击多半是出界后这条规则直接按着往回走、穿过旋风柱
				int back = off > 0f ? -1 : 1;
				// 往回走会掉出射程时不拉(和场地框那支一样,11-18:双人打史莱姆皇后,鱼一场被这条往回拉 372 次,离 boss 越来越远)
				bool backAway = System.MathF.Sign(boss.Center.X - p.Center.X) != back;
				if (_arenaReturning && !(nearReachEdge && backAway) && !DangerClose(p) && !ShotAhead(p, back))
				{
					why = $"out of arena {dist / 16f:0}格>{arenaR / 16f:0}格";
					return RuleAction(back < 0 ? Dir.Left : Dir.Right, Size.Small, Size.None);
				}
			}
			int dxCenter = (int)(System.MathF.Abs(d.X) / 16f);
			// 【2026-11-04】boss 的距离带按【碰撞箱边缘的水平间距】算,不按中心距。史莱姆王 6 格宽,中心距 8 格时
			// 边上只差两格,规则还没动它已经落在头上(1104_134830 三次被压,中心距 5-7 格)。小 boss 两种算法只差一两格,
			// 大的(史莱姆王、肉山、毁灭者头)差得多。BossBook 里的 KeepMin/KeepMax 从此都是"边缘间距"
			int dx = (int)(System.MathF.Max(0f, System.MathF.Abs(d.X) - (boss.width + p.width) / 2f) / 16f);
			int above = (int)((boss.Center.Y - p.Center.Y) / 16f);   // 正数 = 我在 boss 上方
			Dir toward = d.X > 0f ? Dir.Left : Dir.Right;            // boss 在我左边就往左
			Dir away = toward == Dir.Left ? Dir.Right : Dir.Left;
			// 小怪 + 近战：BossBook 查不到小怪（KeepMin/KeepMax 都是 0），这里补一条只拉近、不推远的距离带。
			// 规划器那边有贴身项；这条是偏好（权重 1），会撞的方向照样被 tier 否掉。小怪照旧按中心距,挥砍距离就是按中心算的
			if (!IsBossLike(boss))
			{
				// 飞的不追(见 MeleeTarget),交给规划器照常躲、Combat 远程打
				if (!MeleeTarget(boss)) return null;
				float reach = Combat.MeleeReachPx(p, (int)(len / 16f));
				int keepMax = reach > 0f ? (int)System.MathF.Ceiling(reach / 16f) + 1 : 0;
				if (keepMax > 0 && dxCenter > keepMax) { why = $"melee too far >{keepMax}格"; return RuleAction(toward, Size.Small, Size.None); }
				// 召唤师拿鞭子打地上的小怪:鞭梢够不着就往它那边走一点(11-26,见 EngageBand;只拉近不推远,飞的照旧不追)
				if (keepMax == 0 && EngageBand.WhipMode(p, boss, out _, out float wpx) && WeaponRotation.Gap(p, boss) > wpx - EngageBand.MarginCells * 16f)
				{ why = $"whip too far >{wpx / 16f:0}格"; return RuleAction(toward, Size.Small, Size.None); }
				return null;
			}
			// 场地框开着时不管"太高":MaxAbove 是给地下丛林洞顶低、出丛林狂暴留的,在 100 格高的大战斗平台里它把人往世纪之花身上推
			// (11-09 一场 497 次)。出场地有出界扣分和框管着
			if (info.MaxAbove > 0 && above > info.MaxAbove && !_planner.ArenaBox && !TacticHasGoal) { why = $"too high {above}格"; return RuleAction(Dir.Down, Size.None, Size.Small); }
			// 【用悠悠球时站在绳长以内】(11-12 主播:"角色和 boss 保持距离过远")。BossBook 的距离带是给远程定的
			// (克眼 20~30 格),亚马逊球带白绳才 18 格左右,站在带里悠悠球永远够不着。热键栏有能用的悠悠球:上限压到绳长 - 2 格,
			// 下限跟着降(至少留 6 格的带宽)。冲刺躲闪(上面 charge 那条)照旧
			int bandMax = info.KeepMax, bandMin = keepMinEff;
			// 【仇恨不在我身上时距离带上限也收紧】(11-14 主播:"打 boss 时没仇恨的角色太被动,要主动贴近 boss")。
			// 11-13 只改了"太近"线减半和射程外靠近,"太远"线还是 BossBook 的(克眼 30 格),人在 18~30 格之间就不动,
			// 法杖弹幕飞那么远多半打空。没仇恨时上限压到六成(克眼 30→18),至少比下限宽 6 格
			if (!aggroOnMe && bandMax > 0) bandMax = System.Math.Max(bandMin + 6, (int)(bandMax * 0.6f));
			int yoyoCells = YoyoKeepCells(p);
			if (yoyoCells > 0)
			{
				if (bandMax <= 0 || bandMax > yoyoCells) bandMax = yoyoCells;
				if (bandMin > bandMax - 6) bandMin = System.Math.Max(0, bandMax - 6);
			}
			// 【召唤师拿鞭子:距离带按鞭子定】(11-26,见 EngageBand):上限 = 鞭梢够得着 − 1.5 格,下限 = 安全线(KeepMin 打四折、冲刺/接触伤害高的再加)。
			// 鞭子够不够得着看的是碰撞箱直线间距,不是水平间距(boss 在头顶 18 格时水平 0 格也够得着),所以鞭子时 dx 换成直线间距,
			// 不然"太近"往外推、"射程外"往里拉会来回拉扯
			if (EngageBand.Apply(p, boss, keepMinEff, ref bandMin, ref bandMax))
			{
				dx = (int)(WeaponRotation.Gap(p, boss) / 16f);
				_whipBandNote = $"(鞭子 {bandMin}~{bandMax}格)";
			}
			else _whipBandNote = "";
			// 【距离带让给躲子弹】(11-13 专家双子:大量激光是在"太远/太近"规则接管、直接按着左右键时挨的)。
			// 10 格内有敌方子弹:太远不管;太近只在 boss 已经贴到 6 格内时才接管(那是撞上的危险)
			bool shotClose = ShotClose(p);
			if (bandMax > 0 && dx > bandMax && !shotClose && !TacticHasGoal) { why = $"too far {dx}格{(yoyoCells > 0 ? "(悠悠球)" : "")}{_whipBandNote}"; return RuleAction(toward, Size.Small, Size.None); }
			// 悬在头顶的 boss(BossInfo.Hovers):底边离我头顶还有 HoverGapTiles 格以上时,水平间距不算数。
			// 它压到我这一层、或者手/头冲下来时,照常走 too close 和 charge
			float gapY = (p.position.Y - (boss.position.Y + boss.height)) / 16f;   // 正数 = 它整个在我上方,隔这么多格
			if (bandMin > 0 && dx < bandMin && !(info.Hovers && gapY >= HoverGapTiles) && !(shotClose && dx >= 6))
			{
				why = $"too close {dx}格{_whipBandNote}";
				// 已经贴上了(3 格内):冲刺甩开(11-13 双子贴脸撞 50~72)
				if (dx <= 3 && DashGuard.Request(p, away == Dir.Right ? 1 : -1, why)) why += ",冲刺";
				// 往外那边还有多少地方(11-09 主播:"不知道为什么会往右下角的死胡同钻,而不是去左侧的大平地"——
				// 世纪之花在左边就一直往右拉,挤到场地右下角、从底层掉进下面的洞里死了)。场地框开着、往外那边离场地边不到 RoomCells 格:
				// 从它上面(它在下面或同高)或下面绕到另一边去,不往角落钻
				// 11-23:没开场地框时用战斗区(开打时脚下那片平台,见 DodgePlanner.FightZone)的左右边,余量 ZoneRoomCells。
				// 直播档三层天桥复测:这条一直把人往桥头推,到头被克眼撞下去
				bool boxLR = _planner.ArenaBox && _planner.ArenaRight > _planner.ArenaLeft;
				var zs = _planner.ZoneSpanPx ?? (0f, 0f);
				if (boxLR || zs.right > zs.left)
				{
					float lo = boxLR ? _planner.ArenaLeft : zs.left, hi = boxLR ? _planner.ArenaRight : zs.right;
					float room = away == Dir.Right ? hi - p.Center.X : p.Center.X - lo;
					if (room < (boxLR ? RoomCells : ZoneRoomCells) * 16f)
					{
						bool over = boss.Center.Y >= p.Center.Y - 4f * 16f;
						Dir around = toward == Dir.Left ? (over ? Dir.UpLeft : Dir.DownLeft) : (over ? Dir.UpRight : Dir.DownRight);
						why += $" 往外只剩{room / 16f:0}格,从{(over ? "上面" : "下面")}绕过去";
						return RuleAction(around, Size.Medium, Size.Medium);
					}
				}
				// 【Medium 而不是 Small】。boss 冲刺 6px/帧(≈22格/秒)，Small 的横移拉不开，
				// 每次擦身吃 1 血（2026-10-28 实测 60 秒被打 42 次，意图几乎全是 Small）。
				// Medium 会用钩爪，位移大一个量级；没钩爪时 RuleAction 会自动退回 Small。
				return RuleAction(away, Size.Medium, Size.Small);
			}
			return null;
		}

		// 【够不着 boss 了没有】(射程外主动靠近、规划器"往 boss 靠"那项共用)。
		// 距离按碰撞箱间距(WeaponRotation.Gap)算,和开火那边 ShotLands 同一把尺子:以前按中心距,史莱姆皇后这种大个子
		// 中心距比真实间距多 3~4 格,"射程外"判得过早过晚都有。reachPx 是热键栏最远那把(没实测的回旋镖按弹幕数据估,见 MaxReachPx)。
		// 仇恨不在我身上:站进射程七成五以内(11-13 主播:没仇恨时更激进)。出了画面上限(联机 boss 66×76)也算够不着
		internal static bool OutOfReach(Player p, NPC boss, out float reachPx, out float gapPx, out float reachLine, out bool outOfView, out bool aggroOnMe)
		{
			var info = BossBook.Of(boss.type);
			reachPx = WeaponRotation.MaxReachPx(p);
			gapPx = WeaponRotation.Gap(p, boss);
			aggroOnMe = BossTargetsMe(p, boss);
			int keepMinEff = aggroOnMe ? info.KeepMin : info.KeepMin / 2;
			// 队友倒了、boss 还在:拉远一半风筝着打(11-19,见 BossRegroup.MateDown)
			if (BossRegroup.MateDown(p)) keepMinEff = info.KeepMin * 3 / 2;
			reachLine = aggroOnMe ? reachPx - 2f * 16f : reachPx * NoAggroReachFrac;
			// 【召唤师拿鞭子:按接下来要抽的那把鞭子站】(11-26 主播:"根据拥有的武器来选择攻击范围","鱼用鞭子……不会贴怪物太近"。见 EngageBand)。
			// 射程 = 那把鞭子,站在鞭梢够得着往里 1.5 格;"太近"线换成 EngageBand 的安全线,下面"打不到太近线就不硬冲"那条不再拦鞭子
			bool whip = EngageBand.WhipMode(p, boss, out _, out float whipPx);
			if (whip)
			{
				reachPx = whipPx;
				reachLine = whipPx - EngageBand.MarginCells * 16f;
			}
			// 最远的武器都打不到"太近"那条线(纯近战打双子)就不硬冲
			bool outOfReach = reachPx > 0f && gapPx > reachLine && (whip || !(keepMinEff > 0 && reachPx < (keepMinEff + 3) * 16f));
			outOfView = !Combat.InView(p, boss);
			if (outOfView && reachPx > 0f) outOfReach = true;
			// 【离远了无敌的 boss】(11-23 鹿角怪:中心距 ≥450px 半秒就进暗影无敌,克躲在场地最上层一直打不动,见 TacticBrain.FarInvulnTiles):
			// 超过那条线也算够不着,规则和规划器"往 boss 靠"一起把人拉回来
			float farInv = global::AiTerra.Tactic.TacticBrain.FarInvulnTiles(boss.type) * 16f;
			if (farInv > 0f && Microsoft.Xna.Framework.Vector2.Distance(p.Center, boss.Center) > farInv)
			{
				outOfReach = true;
				reachLine = System.MathF.Min(reachLine, System.MathF.Max(16f, gapPx - (Microsoft.Xna.Framework.Vector2.Distance(p.Center, boss.Center) - farInv)));
			}
			return outOfReach;
		}
		// 没仇恨时站进最远射程的这么多(11-13 定 0.75;11-18 双人皇后测下来鱼还是一半时间在射程边上打不着,收到 0.65)
		public static float NoAggroReachFrac = 0.65f;
		public static float ReachRuleWeight = 3f;   // /combat_tune {"reach_rule":1} 回到原来的 1
		static bool _reachLogged;
		static string _whipBandNote = "";
		// 规划器日志:选的这个靠近分多少;靠近分最高的那个候选是什么、哪一档、为什么没选(被划掉/档差/总分低)
		static string ReachNote(int pick)
		{
			int bi = -1;
			for (int i = 0; i < _planner.ReachScore.Length; i++)
				if (_planner.Rejected[i] == Port.PlanReject.None && (bi < 0 || _planner.ReachScore[i] > _planner.ReachScore[bi])) bi = i;
			if (bi < 0) return " 靠近-";
			string why = bi == pick ? "就是它" : _planner.Tier[bi] != _planner.Tier[pick] ? $"T{_planner.Tier[bi]}" : $"U{_planner.Utility[bi]:0.0}";
			return $" 靠近{_planner.ReachScore[pick]:0.0}(最高{_planner.ReachScore[bi]:0.0} {PlanName(bi)} {why})";
		}
		public static bool ReachPlanOn = true;     // /combat_tune {"reach_plan":false} 关掉规划器"往 boss 靠"那项,对比用
		// 战术层接管站位(11-23 长期判断重构第 3 步):/combat_tune {"tactic":"on"}。开着且有目标时"太远/太高/射程外靠近"三条让位,"太近"和冲刺让线照旧
		static bool TacticOn => global::AiTerra.Tactic.TacticBrain.Mode == global::AiTerra.Tactic.TacticBrain.TacticMode.On;
		static string _tacticError = "";
		static bool TacticHasGoal => TacticOn && global::AiTerra.Tactic.TacticBrain.Goal.HasValue;

		// 可选动作表里有就用表里那个(钩爪落点在里面),没有就换一个【真的会有位移】的替代
		static DodgeAction RuleAction(Dir dir, Size h, Size v)
		{
			// 刚冲过不甩钩:Medium 横/竖都是钩爪,降成小步(冲刺的惯性还在,钩子会把人往回拽)
			if (DashGuard.JustDashed) { if (h == Size.Medium) h = Size.Small; if (v == Size.Medium) v = Size.Small; }
			var want = new DodgeAction(dir, h, v);
			if (_availableActions.TryGetValue(ActionName(want), out var listed)) return listed;
			// 【别退回纯横移】。Medium 不在表里 = 钩爪落点/冷却不允许这一帧用，
			// 但降级成 Small 只有几 px/帧，boss 冲刺 6.8px/帧根本拉不开（2026-10-28：60 秒被打 40+ 次）。
			// 改成「斜向跳」：横移 + 起跳，跳跃没有冷却，垂直位移能真正脱离冲刺线。
			if (h == Size.Medium) return new DodgeAction(dir, Size.Small, Size.Small);
			if (v == Size.Medium || v == Size.Large) return new DodgeAction(dir, h, Size.Small);
			return want;
		}

		// HUD 状态每帧都更新;日志只在"状态本体"变了才写一行——
		// 末尾 " act=..." 那段每帧都在变,比较时去掉,不然日志被刷屏
		static string _loggedState = "";
		static void Gate(string why)
		{
			Last = why;
			int tail = why.IndexOf(" act=", System.StringComparison.Ordinal);
			string state = tail <= 0 ? why : why[..tail];
			if (state == _loggedState) return;
			_loggedState = state;
			DiagLog.Write($"[dodge] {why}");
		}

		// 方向 → (横, 竖) 单位步,屏幕坐标:上是 -1。下标就是 Dir 的数值,Stay 和越界都是 (0,0)
		static readonly sbyte[] StepX = { 0, 1, 1, 1, 0, -1, -1, -1 };
		static readonly sbyte[] StepY = { -1, -1, 0, 1, 1, 1, 0, -1 };
		static (int X, int Y) Vec(Dir d)
		{
			int k = (int)d;
			return k >= 0 && k < StepX.Length ? (StepX[k], StepY[k]) : (0, 0);
		}

		// 动作的文字名,例:"LeftMedium"、"RightSmallUpLarge"、"DownSmall"、"Stay"。
		// _availableActions 的键、日志、调试面板都用它,格式别改
		static string ActionName(DodgeAction action)
		{
			if (action.Direction == Dir.Stay) return "Stay";
			(int sx, int sy) = Vec(action.Direction);
			string across = sx switch { < 0 => "Left" + action.Horizontal, > 0 => "Right" + action.Horizontal, _ => "" };
			string upDown = sy switch { < 0 => "Up" + action.Vertical, > 0 => "Down" + action.Vertical, _ => "" };
			return across + upDown;
		}

		// Size 和 Port.Magnitude 名字相同、数值不同(None 的位置不一样),只能按名字对应
		static Port.Magnitude ToMagnitude(Size s) => s switch
		{
			Size.None => Port.Magnitude.None,
			Size.Small => Port.Magnitude.Small,
			Size.Medium => Port.Magnitude.Medium,
			Size.Large => Port.Magnitude.Large,
			_ => System.Enum.Parse<Port.Magnitude>(s.ToString()),
		};
		static Size ToSize(Port.Magnitude m) => m switch
		{
			Port.Magnitude.None => Size.None,
			Port.Magnitude.Small => Size.Small,
			Port.Magnitude.Medium => Size.Medium,
			Port.Magnitude.Large => Size.Large,
			_ => System.Enum.Parse<Size>(m.ToString()),
		};
		// 方向两边数值一致,直接强转;我们这边从来不发冲刺(Dash 位只给规划器的悬停候选用)
		static Port.DodgeIntent ToIntent(DodgeAction action)
			=> new Port.DodgeIntent((Port.DodgeDirection)action.Direction, ToMagnitude(action.Horizontal), ToMagnitude(action.Vertical), false);
		static DodgeAction FromIntent(Port.DodgeIntent intent, Vector2? hook = null)
			=> new DodgeAction((Dir)intent.Direction, ToSize(intent.HorizontalSize), ToSize(intent.VerticalSize), hook);

		static void Drive(Player p, NPC boss, int dist, DodgeAction action, bool forced)
		{
			// 规则接管时不看 Jev 意图过没过期,而且要用这一帧的现场(上次发请求时拍的那张可能已经旧了)
			if (forced)
				_snapshot = _sensor.Capture(p, (ulong)_appliedSequence, ToIntent(_completedAction), _completedDurationMs, boss) ?? _snapshot;
			bool usable = _snapshot != null && (forced || IntentFresh);
			if (!usable) { HaltDirect(p); return; }
			var snap = _snapshot with { Sequence = (ulong)_appliedSequence };
			// 规则带了钩点(死光"钩到对面"从规划器拿的落点)就照它钩,不让执行层自己另找
			var result = _movement.Apply(p, ToIntent(action), snap, action.HookTarget);
			// 执行层不再自己把钩爪降成 Small；直驱没有规划器重选，这里显式换成不带钩爪的版本
			if (result.Status != Port.ApplyResult.Accepted)
				result = _movement.Apply(p, Port.GameMovement.WithoutHook(ToIntent(action)), snap);
			Settle(p, boss, dist, action, result, (ulong)_appliedSequence, forced ? $"[{_ruleWhy}] " : "", true);
		}

		// 直驱这一帧不动:松键,清掉"正在做什么"
		static void HaltDirect(Player p)
		{
			_movement.Release(p);
			_appliedAction = DodgeAction.Idle;
			_movementReason = "";
		}

		// 执行之后两条路径共用的收尾：记 applied、dps、掉血、飞行，HUD 状态，喝药
		static void Settle(Player p, NPC boss, int dist, DodgeAction requested, Port.ActionResult result,
			ulong seq, string prefix, bool logEveryChange)
		{
			DodgeAction done = FromIntent(result.Applied);
			_appliedAction = done;
			string doneName = ActionName(done);
			bool reasonMoved = result.Reason != _movementReason;
			if (reasonMoved || doneName != _lastApplied)
			{
				// 规划器换动作时自己会写 [plan];这里只补"执行层改了东西"(原因变了/做的和要的不一样),直驱则每次变化都写
				string wanted = ActionName(requested);
				_movementReason = result.Reason;
				_lastApplied = doneName;
				if (logEveryChange || reasonMoved || doneName != wanted)
					DiagLog.Write($"[dodge] applied #{seq} requested={wanted} applied={doneName} reason={result.Reason} vx={p.velocity.X:0.0} vy={p.velocity.Y:0.0} mount={p.mount.Active}/{p.mount.Type}");
			}
			// 每帧的记录:输出、掉血、飞行(只写日志/统计,不影响走位)
			TrackDps();
			Hurt(p, boss, dist, done.Direction, done.Horizontal, done.Vertical);
			Fly(p, done.Direction);
			Last = $"{prefix}{_lastApplied} 目标 {dist}格 {result.Reason}";
			// 原来 TryAttackBoss 顺带喝药,开火挪走以后这件事留在走位这边
			if (p.statLife <= SurvivalReflex.HealLine(p) || p.lavaWet) PotionLog.By("自动战斗(boss 走位里血低)", () => p.QuickHeal());   // 和 SurvivalReflex 同一条线(11-12)
		}

		// 最近 60 帧 boss 掉的血
		// ── 输出统计 ──
		// BossDps = 最近 60 帧(1 秒)打出去的伤害;DpsTypical = 最近 30 次每秒采样的中位数("常驻输出");
		// DpsPct = 这一秒相对常驻的百分比(常驻是 0 时记 100)
		public static int BossDps;
		public static int DpsTypical;
		public static int DpsPct = 100;
		const int DpsFrames = 60, DpsSeconds = 30;
		static readonly int[] _frameDmg = new int[DpsFrames];
		static int _frameSlot, _frameSum;
		static readonly int[] _secondDps = new int[DpsSeconds];
		static int _secondSlot, _secondsKept, _framesIntoSecond;
		// 上一帧 boss 总血量;-1 = 还没量过(第一帧只记不算)
		static int _lastBossHp = -1;

		// 场上 boss 类的总血量。蠕虫各节共用一条命(realLife 指向头),只算头那一份
		static int TotalBossHp()
		{
			int total = 0;
			for (int slot = 0; slot < Main.maxNPCs; slot++)
			{
				NPC n = Main.npc[slot];
				if (n is not { active: true, friendly: false } || !IsBossLike(n)) continue;
				bool ownLife = n.realLife < 0 || n.realLife == slot;
				if (ownLife) total += n.life;
			}
			return total;
		}

		// 本地玩家打出去的伤害累计（StateSnapshotPlayer.OnHitNPC/OnHitNPCWithProj 加）。
		// 打小怪时 TotalBossHp 恒为 0，dps 只能靠它；boss 战仍按 boss 掉血算（蠕虫共用 realLife 那套已经对过）
		public static long DamageDealt;
		static long _dealtSeen = -1;

		// 每帧调一次。boss 战按 boss 总血量的减少算,打小怪按 DamageDealt 的增量算;
		// 负数(boss 回血、离场)当 0。每满 60 帧写一行输出和人离地/离天花板的高度,只进日志
		static void TrackDps()
		{
			int bossHp = TotalBossHp();
			long dealtNow = DamageDealt;
			long dealtStep = _dealtSeen < 0 ? 0 : dealtNow - _dealtSeen;
			_dealtSeen = dealtNow;
			int prevHp = _lastBossHp;
			_lastBossHp = bossHp;
			if (prevHp < 0) return;

			int step = FightWasBoss ? prevHp - bossHp : (int)dealtStep;
			int gain = step > 0 ? step : 0;
			_tally.Dealt += gain;
			// 滚动和:减掉被挤出窗口的那一帧,加上这一帧
			_frameSum += gain - _frameDmg[_frameSlot];
			_frameDmg[_frameSlot] = gain;
			_frameSlot = (_frameSlot + 1) % DpsFrames;
			BossDps = _frameSum;

			if (++_framesIntoSecond < DpsFrames) return;
			_framesIntoSecond = 0;
			_secondDps[_secondSlot] = BossDps;
			_secondSlot = (_secondSlot + 1) % DpsSeconds;
			if (_secondsKept < DpsSeconds) _secondsKept++;
			int[] window = _secondDps[.._secondsKept];
			System.Array.Sort(window);
			DpsTypical = window[_secondsKept / 2];
			DpsPct = DpsTypical > 0 ? BossDps * 100 / DpsTypical : 100;
			Player me = Main.LocalPlayer;
			int footRow = (int)((me.position.Y + me.height) / 16f);
			DiagLog.Write($"[dodge] dps {BossDps} 常驻{DpsTypical} {DpsPct}% | 脚在第{footRow}行 离地{CellsAboveGround(me)} 头顶{CeilingDistance(me)}");
		}

		// 一场 boss 战的累计,结束时记一行小结
		static bool _inFight;
		// 走位这一路在不在打(有焦点、规划器在开)。Excavate 这类长活据此让路
		public static bool InFight => _inFight;
		// 一场仗的流水账:FightStart 换一本新的,Hurt/TrackDps 往里记,FightEnd 写小结。
		// Deaths = 开打时的死亡次数:人死了 Dodge.Tick 不一定赶上 p.dead 那几帧
		// (11-07 第三场骷髅王死了,复活后才结算成"boss 没了"),结束时比一下次数
		sealed class FightTally
		{
			public ulong StartTick;
			public int Deaths;
			public int Hits, HitHp;   // 被打中(给了无敌帧)的次数和掉的血
			public int DotHp;         // 没给无敌帧的掉血:中毒、着火、岩浆这类
			public int Dealt;         // 打出去的伤害
		}
		static FightTally _tally = new FightTally();
		// 离不开群系的 boss：玩家出了群系就脱战，场地半径用小的那档
		static bool BiomeBound(int type) =>
			type == Terraria.ID.NPCID.EaterofWorldsHead || type == Terraria.ID.NPCID.EaterofWorldsBody ||
			type == Terraria.ID.NPCID.EaterofWorldsTail || type == Terraria.ID.NPCID.BrainofCthulhu ||
			type == Terraria.ID.NPCID.Creeper;

		// 战斗区域：中心 = 开打时人站的地方（PlannerTuning.BattleCenterTileX/Y 可覆盖），半径按 boss 选档。
		// 世吞会钻地绕圈，跟着 boss 走中心就漂了，所以中心定死
		static bool _arenaReturning;
		// 区域是给哪只 boss 定的(Canonical 类型)。-1 = 没有区域
		static int _arenaBoss = -1;

		// 场地框(11-07):/arena_go 到了刷怪场/战斗平台就开,/arena_leave 关。中心 = 场地中层站位。
		// 开着时不管打 boss 还是刷小怪都用框(左右 BoxHalfWCells、上下 BoxHalfHCells),框里不罚、出框越远越罚。
		// 人离中心 BoxArmCells 格以外不生效:回家、去别处时不往回拽
		static Vector2? _siteCenter;
		// 框本身(px):一般 = 中层站位为中心、Tuning 的 40×30;大战斗平台(层间距 ≥ 20,11-09)= 整座场地。
		// 主播 11-09:"主要问题是距离世纪之花太过近了……例如35格","挨打都是在距离boss很近的地方"——40 宽的框一出就被"出了场地框"往中心拽回它身边(一场 1539 次)
		static Vector2 _boxCenter;
		static float _boxHalfW, _boxHalfH;
		static (int x, int y) _siteStand;
		static string _siteName = "";
		public static string SiteName => _siteCenter.HasValue ? _siteName : "";
		public static (int x, int y) SiteStand => _siteStand;

		// 最底层:站在最底层平台上时身子中心的 y(px),0 = 不知道。框往下延到它下面几格,越靠近越加分(DodgePlanner.FloorScore)
		static float _siteFloorY;
		static float SiteDown(Vector2 c) => _siteFloorY > 0f
			? System.MathF.Max(0f, _siteFloorY + _planner.Tuning.FloorMarginCells * 16f - (c.Y + _boxHalfH)) : 0f;

		// 平台堆:最上层站位中心 y、左右边(px)。底层分只在左右边之内给;人在场地矩形外 SiteArmMarginCells 格以内框都算开着
		static float _siteTopY, _siteLeft, _siteRight;
		static int _siteFloorRow, _siteLayers, _siteGap = 10;
		static Rectangle _siteRect;
		const int SiteArmMarginCells = 40;

		// gap = 这座场地的层间距(大战斗平台 20,别的 10)
		public static void SetSite(string name, int standX, int standY, int floorRow = -1, int topRow = -1, int leftCol = -1, int rightCol = -1, int rectTop = -1, int gap = 10)
		{
			_siteGap = System.Math.Max(1, gap);
			_siteAwayFrames = 0;
			// 12-03:开框(/arena_go、自动开框)= 重新武装掉坑回场地(死过 / /nav_stop / 关框撤掉的)
			if (Main.LocalPlayer is { active: true, dead: false }) { _pitArmed = true; _pitSince = 0; }
			_siteName = name ?? "";
			_siteStand = (standX, standY);
			// 人站在 standY 行(脚)时身子中心大约在脚上面一格多
			_siteCenter = new Vector2(standX * 16f + 8f, (standY - 1) * 16f + 8f);
			// 站在 floorRow 那层平台上:脚在 floorRow-1 行,中心按同一个算法
			_siteFloorY = floorRow > 0 ? (floorRow - 2) * 16f + 8f : 0f;
			_siteTopY = topRow > 0 ? (topRow - 2) * 16f + 8f : 0f;
			_siteFloorRow = floorRow > 0 ? floorRow : 0;
			// 11-18:只铺好一层时 topRow == floorRow 也算 1 层(/arena_go 按铺好的层开框),"穿出最底层划掉"照样管(DodgePlanner.Cliff)
			_siteLayers = floorRow > 0 && topRow > 0 && topRow <= floorRow ? (floorRow - topRow) / _siteGap + 1 : 0;
			_siteLeft = leftCol >= 0 && rightCol > leftCol ? leftCol * 16f : 0f;
			_siteRight = leftCol >= 0 && rightCol > leftCol ? (rightCol + 1) * 16f : 0f;
			// 场地矩形(格):有左右边、最底层就用它判"人还在不在场地附近";没有就退回离中心 BoxArmCells
			_siteRect = _siteRight > _siteLeft && floorRow > 0
				? new Rectangle(leftCol, rectTop > 0 ? rectTop : (topRow > 0 ? topRow : standY) - 10, rightCol - leftCol + 1, floorRow - (rectTop > 0 ? rectTop : (topRow > 0 ? topRow : standY) - 10) + 1)
				: Rectangle.Empty;
			if (_siteGap >= 20 && !_siteRect.IsEmpty)
			{
				_boxCenter = new Vector2((_siteRect.Left + _siteRect.Right) * 8f, (_siteRect.Top + floorRow) * 8f);
				_boxHalfW = (_siteRect.Width / 2f - 2f) * 16f;
				_boxHalfH = (floorRow - _siteRect.Top) / 2f * 16f;
			}
			else
			{
				_boxCenter = _siteCenter.Value;
				_boxHalfW = _planner.Tuning.BoxHalfWCells * 16f;
				_boxHalfH = _planner.Tuning.BoxHalfHCells * 16f;
			}
			// 带上正在打的 boss(11-17:Claude 召完骷髅王传回场地才 /arena_go,不带类型框就只有中层左右 20 格,骷髅王的整场宽度没生效)
			if (_inFight) SetSiteBox("开场地框时正在打", _arenaBoss > 0 ? _arenaBoss : 0);
			DiagLog.Write($"[dodge] 场地框 开:{_siteName} 站位({standX},{standY - 1}) 框中心({(int)(_boxCenter.X / 16f)},{(int)(_boxCenter.Y / 16f)}) {_boxHalfW * 2f / 16f:0}×{_boxHalfH * 2f / 16f:0}格"
				+ (floorRow > 0 ? $" 往下延到最底层 {floorRow} 行下面 {_planner.Tuning.FloorMarginCells:0} 格(多 {SiteDown(_boxCenter) / 16f:0} 格),第2、3层待着加分(钩爪上下都有平台)" : ""));
		}

		// 封闭房间(神庙祭坛房):走位不许选会出场地矩形的走法,见 DodgePlanner.RoomLock
		public static void RoomLock(bool on)
		{
			_planner.RoomLock = on;
			_dangerTraceReady = false;
		}

		// 【场地框自动过期】(12-01 克 bug K22:/arena_go 开的框建完/离开后一直留着,去场地附近刷晶状体,每打完一波怪
		// ReturnToPlatform 就把人拉回平台中层,得手动 /arena_leave)。现在人连续 SiteAwaySeconds 秒不在场地附近(!SiteOn:场地矩形外放宽
		// SiteArmMarginCells 格)就自动关框。死着、有 boss 活着(复活后往回赶)、撒旦军队守门在跑时不计时
		const int SiteAwaySeconds = 60;
		static int _siteAwayFrames;
		static void SiteExpire(Player p)
		{
			if (!_siteCenter.HasValue || p == null || !p.active || Main.gameMenu) { _siteAwayFrames = 0; return; }
			if (p.dead || SiteOn(p)) { _siteAwayFrames = 0; return; }
			if (++_siteAwayFrames < SiteAwaySeconds * 60) return;
			if (Dd2Defense.IsRunning) { _siteAwayFrames = 0; return; }
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i] is { active: true, boss: true }) { _siteAwayFrames = SiteAwaySeconds * 60 - 300; return; }   // 5 秒后再看
			ClearSite($"离开场地 {SiteAwaySeconds} 秒");
		}

		public static void ClearSite(string why)
		{
			CancelPitNav("场地框关了(" + why + ")");
			if (!_siteCenter.HasValue) return;
			_siteAwayFrames = 0;
			_siteCenter = null;
			if (_planner.ArenaBox) ClearArena(why);
			DiagLog.Write($"[dodge] 场地框 关:{why}");
		}

		// 人还在场地附近:场地矩形外放宽 SiteArmMarginCells 格以内(11-07 第四场:300 宽的战斗平台,人被手臂追到平台一头,
		// 离中层中心 120 格就把框撤了,底层加分跟着没了);没矩形退回离中心 BoxArmCells 格
		static bool SiteOn(Player p)
		{
			if (_siteCenter is not Vector2 c || p == null) return false;
			if (_siteRect.IsEmpty) return Vector2.Distance(c, p.Center) <= _planner.Tuning.BoxArmCells * 16f;
			float x = p.Center.X / 16f, y = p.Center.Y / 16f, m = SiteArmMarginCells;
			return x >= _siteRect.Left - m && x <= _siteRect.Right + m && y >= _siteRect.Top - m && y <= _siteRect.Bottom + m;
		}

		// 狩猎模式(刷事件)和场地框一起开时,狩猎只找场地周围的怪:框外再放宽 SiteHuntMarginCells 格。
		// 没开框、或人不在场地附近 → 不限制(主播 11-07:巡航模式要能和战斗平台一起用)
		const int SiteHuntMarginCells = 15;
		// 人现在在场地附近、场地框真在管(狩猎状态里报 site 用)
		public static bool SiteNear(Player p) => SiteOn(p);
		public static bool InSiteHuntArea(Player p, NPC n)
		{
			if (!SiteOn(p) || _siteCenter is not Vector2 c || n == null) return true;
			var t = _planner.Tuning;
			return Port.DodgePlanner.BoxOutside(n.Center, _boxCenter, _boxHalfW + SiteHuntMarginCells * 16f,
				_boxHalfH + SiteHuntMarginCells * 16f, SiteDown(_boxCenter)) <= 0f;
		}

		// 开着场地(/arena_go 过、知道整座场地的矩形)时,某个玩家在不在场地矩形里(四边放宽 marginCells 格;最底层下面多放 3 格,
		// 站在最底层平台上的人脚在平台那一行)。给 boss 战传送用(BossRegroup):主播 11-17 "人物在平台外,另一角色不传送过去"
		public static bool SiteRectKnown => _siteCenter.HasValue && !_siteRect.IsEmpty;
		// 同样的判断,给世界坐标点(px)用,比如 boss 中心(BossRegroup:开着的场地管不管这只 boss)
		public static bool InSiteRect(Vector2 px, float marginCells)
		{
			if (!SiteRectKnown) return false;
			float x = px.X / 16f, y = px.Y / 16f;
			return x >= _siteRect.Left - marginCells && x <= _siteRect.Right + marginCells
				&& y >= _siteRect.Top - marginCells && y <= _siteRect.Bottom + 3f + marginCells;
		}

		public static bool InSiteRect(Player m, float marginCells = 2f)
		{
			if (!SiteRectKnown || m == null || !m.active) return false;
			float x = m.Center.X / 16f, y = m.Center.Y / 16f;
			return x >= _siteRect.Left - marginCells && x <= _siteRect.Right + marginCells
				&& y >= _siteRect.Top - marginCells && y <= _siteRect.Bottom + 3f + marginCells;
		}

		// 人此刻离场地框多远(px,框里 0);没开框 = -1
		public static float SiteOutsidePx(Player p)
		{
			if (_siteCenter is not Vector2 c || p == null) return -1f;
			var t = _planner.Tuning;
			return Port.DodgePlanner.BoxOutside(p.Center, _boxCenter, _boxHalfW, _boxHalfH, SiteDown(_boxCenter));
		}

		static void SetSiteBox(string forWhat, int bossType = 0)
		{
			if (_siteCenter is not Vector2 c) return;
			var t = _planner.Tuning;
			Vector2 center = _boxCenter;
			float halfW = _boxHalfW;
			// 光之女皇(11-11):七彩矢最后 30px/帧追人,左右来回躲不掉,要朝一边一直跑让它追在后面;
			// 40 宽的框一出就往回拽,正好迎着七彩矢掉头(第二场 18 下里 13 下是七彩矢)。横向放到整座场地
			// 月亮领主(11-11)同理:躲死光要顺着光束转的方向切向跑,40 宽的框会拽回来
			// 骷髅王(11-17):头转圈 6.7 秒、比人跑得还快一点,要顺着一个方向一直跑;40 宽的框把人往回拽,正好迎着头(刷怪场2 测试基线"出了场地框"接管 793 次)
			if ((bossType is NPCID.HallowBoss or NPCID.MoonLordCore or NPCID.MoonLordHead or NPCID.MoonLordHand or NPCID.MoonLordFreeEye or NPCID.SkeletronHead or NPCID.SkeletronHand) && _siteRight > _siteLeft
				|| bossType == NPCID.EyeofCthulhu && EyeKite && _siteRight > _siteLeft
				|| bossType == NPCID.KingSlime && KingKite && _siteRight > _siteLeft)
			{
				center.X = (_siteLeft + _siteRight) * 0.5f;
				halfW = System.MathF.Max(halfW, (_siteRight - _siteLeft) * 0.5f - 3f * 16f);
			}
			// 月总:框往上多放 MLBoxUpCells 格(框底不动),死光前要飞到头上方,头常在原来框顶附近
			float halfH = _boxHalfH, topY = _siteRect.IsEmpty ? 0f : _siteRect.Top * 16f;
			if (bossType is NPCID.MoonLordCore or NPCID.MoonLordHead or NPCID.MoonLordHand or NPCID.MoonLordFreeEye)
			{
				center.Y -= MLBoxUpCells * 8f;
				halfH += MLBoxUpCells * 8f;
				if (topY > 0f) topY -= MLBoxUpCells * 16f;
			}
			// 光之女皇(11-12 白天):长戟墙前两轮要竖着挪开 ~300px(见 EmpressLanceWallRule),框顶往上放 EmpressBoxUpCells 格(框底不动)
			if (bossType == NPCID.HallowBoss)
			{
				center.Y -= EmpressBoxUpCells * 8f;
				halfH += EmpressBoxUpCells * 8f;
				if (topY > 0f) topY -= EmpressBoxUpCells * 16f;
			}
			_planner.SetArenaBox(center, halfW, halfH, _siteFloorRow, _siteLayers, _siteGap, _siteLeft, _siteRight, topY);
			_arenaReturning = false;
			DiagLog.Write($"[dodge] 战斗区域 = 场地框 {_siteName} 中心({(int)(center.X / 16f)},{(int)(center.Y / 16f)}) 左右{halfW / 16f:0}格 上{_boxHalfH / 16f:0}格 下{(_boxHalfH + _planner.ArenaDown) / 16f:0}格"
				+ (_siteLayers > 0 ? $" 分层:最底层第{_siteFloorRow}行共{_siteLayers}层,第2、3层待着加分" : "") + $" for {forWhat}");
		}

		static void SetArena(Player p, NPC boss)
		{
			if (SiteOn(p)) { SetSiteBox(boss.TypeName, boss.type); _arenaBoss = BossBook.Canonical(boss.type); return; }
			var t = _planner.Tuning;
			bool biome = BiomeBound(boss.type);
			int cells = biome ? t.BattleRadiusCells : t.BattleRadiusCellsOpen;
			Vector2 c = p.Center;
			// 【2026-11-04】开打时 boss 已经在软区外(史莱姆王在 98 格外被盯上):区域钉在人站的地方,
			// 只会和 BossBook 的"太远,去追"打架,人追过去就出界被拽回来(1104_134830 出界接管 122 次)。
			// 离不开群系的 boss 才钉人这里(人在群系里);其余以 boss 为中心,仗在哪打区域就在哪
			bool farBoss = !biome && System.MathF.Abs(boss.Center.X - p.Center.X) > t.BattleInnerFrac * cells * 16f;
			if (farBoss) c.X = boss.Center.X;
			if (t.BattleCenterTileX >= 0) c.X = t.BattleCenterTileX * 16f + 8f;
			if (t.BattleCenterTileY >= 0) c.Y = t.BattleCenterTileY * 16f + 8f;
			string ocean = boss.type == NPCID.DukeFishron ? ClampFishronArena(ref c, ref cells) : "";
			_planner.SetArena(c, cells * 16f);
			_arenaReturning = false;
			_arenaBoss = BossBook.Canonical(boss.type);
			DiagLog.Write($"[dodge] 战斗区域 中心({(int)(c.X / 16f)},{(int)(c.Y / 16f)}) 半径{cells}格"
				+ $"{(biome ? " (离不开群系的 boss)" : farBoss ? " (boss 在远处,以它为中心)" : "")} 软区从{t.BattleInnerFrac * cells:0}格开始 for {boss.TypeName}{ocean}");
		}

		// 【猪鲨战斗圈收在海洋里】(11-20 联机第六天 BUGS 2:第一把从 214 列开打,圈是 214±150 = 64..364 列,
		// 打着打着漂到 421 列、人出了海洋猪鲨狂暴,克死在那儿;第四把又漂到 342~369)。
		// 原版 AI_069_DukeFishron(IL 核对)按目标玩家左上角:离世界左右边 400 格以外就狂暴。这里把圈的右边(右边海是左边)
		// 收到离边 400 − FishronArenaSafeCells 格,另一边收到世界边 FishronWorldEdgeCells 格;中心取收完以后的中点。
		// 规划器那边另有 FishronZoneLock(真出界的走法最差档、余量带里扣分),两条一起管。/combat_tune {"fishron_zone":false} 两条都关
		public static bool FishronOcean = true;
		public const int FishronArenaSafeCells = 70, FishronWorldEdgeCells = 45;
		public static void SetFishronOcean(bool on) { FishronOcean = on; _planner.Tuning.FishronZoneLock = on; }
		static string ClampFishronArena(ref Vector2 c, ref int cells)
		{
			if (!FishronOcean) return "";
			int cx = (int)(c.X / 16f), w = Main.maxTilesX;
			bool left = cx < w / 2;
			int lo = left ? FishronWorldEdgeCells : w - 400 + FishronArenaSafeCells;
			int hi = left ? 400 - FishronArenaSafeCells : w - FishronWorldEdgeCells;
			// 开打时人不在海洋那一段(已经狂暴了):不收,原样
			if (cx < lo - 20 || cx > hi + 20) return $" (猪鲨:人在 {cx} 列,不在海洋 {lo}..{hi},圈没收)";
			int a = System.Math.Max(lo, cx - cells), b = System.Math.Min(hi, cx + cells);
			if (b - a < 40) { a = lo; b = hi; }
			int oldCells = cells;
			c.X = (a + b) * 8f + 8f;
			cells = System.Math.Max(20, (b - a) / 2);
			return $" (猪鲨:圈收在海洋 {a}..{b} 列,原来 {cx - oldCells}..{cx + oldCells};离边 400 格外狂暴)";
		}

		// 热键栏里能用的悠悠球(伤害最高那个)绳长,换成"边缘水平间距"格数再留 2 格;没有返回 0
		static int YoyoKeepCells(Player p)
		{
			Item best = null;
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (!WeaponRotation.IsYoyo(it) || !Combat.Usable(p, i)) continue;
				if (best == null || it.damage > best.damage) best = it;
			}
			if (best == null) return 0;
			return System.Math.Max(3, (int)(WeaponRotation.YoyoRangePx(p, best) / 16f) - 3);
		}

		// 这只 boss(双子按两只算、毁灭者按整条)现在盯的是不是我。单人一律算是
		internal static bool BossTargetsMe(Player p, NPC boss)
		{
			if (Main.netMode == NetmodeID.SinglePlayer) return true;
			int canon = BossBook.Canonical(boss.type);
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.life <= 0) continue;
				bool same = n.whoAmI == boss.whoAmI || (boss.realLife >= 0 && n.realLife == boss.realLife) || (n.boss && BossBook.Canonical(n.type) == canon);
				if (same && n.target == p.whoAmI) return true;
			}
			return false;
		}

		static void ClearArena(string why)
		{
			if (_planner.ArenaRadiusPx <= 0f && _arenaBoss < 0) return;
			_planner.ClearArena();
			_arenaReturning = false;
			_arenaBoss = -1;
			DiagLog.Write("[dodge] 战斗区域 撤掉:" + why);
		}

		// 区域只跟着真 boss。boss 死了接着打小怪时撤掉(不然被拽回老中心,和捡掉落的导航拔河,
		// 1104_134830 史莱姆王死后往左拽了 500 帧);换了一只 boss 就按新的重设
		static void TrackArena(Player p, NPC target)
		{
			// 在场地里:小怪也用场地框,换目标不重设
			if (SiteOn(p)) { if (!_planner.ArenaBox) SetSiteBox(target.TypeName); return; }
			// 正在场地里打 boss、被追出去了(11-09 世纪之花把人追出大战斗平台顶 50 多行):框不撤,出了场地矩形那项接着往回拉
			if (_planner.ArenaBox && _siteCenter.HasValue && IsBossLike(target)) return;
			if (_planner.ArenaBox) { ClearArena("离场地太远"); }
			if (!IsBossLike(target)) { ClearArena("目标换成小怪 " + target.TypeName); return; }
			if (BossBook.Canonical(target.type) != _arenaBoss) SetArena(p, target);
		}

		// 本场是不是真 boss。小怪（含 NearestFoe 临时接管的那只）不往聊天框报小结。
		public static bool FightWasBoss;
		// 正在打 boss(DashGuard 用:只有打 boss 时才放克苏鲁之盾这类冲刺)
		public static bool InBossFight => _inFight && FightWasBoss;

		// 【人已经在场地里开打,自动开场地框】(12-01 战斗录像:传送/走到战斗平台1 上直接打骷髅王,没走 /arena_go,
		// 场地框从来没开;骷髅王转圈规则以为"前面还有 625 格",背着它一路跑出平台,笔记本两场 58~68% 的时间在平台外,
		// 最远跑出 567 列、掉到平台下 100 行)。只在 boss 战、还没有场地框、人在某个场地(战斗平台/大平台/撒旦平台)蓝图范围
		// 外扩 SiteArmMarginCells 格以内时开;框的底和层照 /arena_go 那套(Arena.OpenBox,没铺齐的底层不当框底)。
		// /combat_tune {"auto_site":false} 关
		public static bool AutoSite = true;

		// 【boss 战里掉坑就寻路回场地】(12-01 主播:"笔记本经常掉坑里(场地外)";录像:战斗平台1 左边下面是天然坑、底下两层没铺完,
		// 人被骷髅王撞出平台边掉下去,最低到 594 行(框底 440)。"出了场地框"规则只会往上跳,身边一有危险还让位,爬不回来)。
		// 开着场地框的 boss 战里,人出框超过 PitOutCells 格、持续 PitTicks 帧,而且寻路没在跑:寻路去场地站位(钩爪、绳子它都会用),
		// 寻路在跑时走位自动让出移动键(StateSnapshotPlayer 的 navigationOwns),攻击照常。两次之间至少隔 PitCooldown 帧。
		// /combat_tune {"pit_return":false} 关
		public static bool PitReturnOn = true;
		const float PitOutCells = 6f;
		const int PitTicks = 90, PitCooldown = 300;
		static uint _pitSince, _pitLastGo;
		// 【12-03 直播前实测】在地牢老人旁召骷髅王 → 自动开了战斗平台2 的框 → 人被顶出框 40 格,掉坑回场地发了寻路;
		// 人死了这趟没取消,在家复活后(骷髅王还在)又按"出框"发寻路,人自己往 2260 格外的平台走;/arena_leave、/nav_stop 都停不掉。
		// 现在:① 记下自己发的那趟 id,人死了 / 关框(/arena_leave)/ /nav_stop 时取消;
		// ② 死过一次就不再自动回场地,直到人自己回到框里(重新 /arena_go)才重新生效;③ 出框超过 PitMaxCells 格不算掉坑,不管
		const float PitMaxCells = 150f;
		static int _pitNavId;
		static bool _pitArmed = true;
		public static int PitNavId => _pitNavId;
		static void PitOnDeath()
		{
			_pitArmed = false; _pitSince = 0;
			CancelPitNav("人死了");
		}
		// 掉坑回场地发的寻路还在跑就取消。返回取消了没有。不管取没取消,都先不再自动回场地(人死了 / 关框 / /nav_stop 都是"别再往回走"),
		// 人自己回到框里才重新武装(Tick 里)。12-03 实测:只取消不撤武装,/nav_stop 5 秒后又按"出框"发了一趟
		public static bool CancelPitNav(string why)
		{
			int id = _pitNavId;
			_pitArmed = false; _pitSince = 0;
			if (id == 0) return false;
			_pitNavId = 0;
			if (Nav.Game.NavRunner.CurrentId != id || !Nav.Game.NavRunner.IsActive) return false;
			Nav.Game.NavRunner.CancelFromOutside("pit_return_cancel");
			DiagLog.Write($"[dodge] 掉坑回场地的寻路 #{id} 取消:{why}");
			return true;
		}
		static bool PitReturn(Player p)
		{
			if (!PitReturnOn || !FightWasBoss || !_siteCenter.HasValue || !_planner.ArenaBox) { _pitSince = 0; return false; }
			if (RecedingNav.Active || Nav.Game.NavRunner.IsActive) return false;
			uint now = Main.GameUpdateCount;
			float e = _planner.BoxOutside(p.Center);
			if (e <= PitOutCells * 16f) { _pitSince = 0; _pitArmed = true; return false; }
			if (!_pitArmed || e > PitMaxCells * 16f) { _pitSince = 0; return false; }
			if (_pitSince == 0) { _pitSince = now; return false; }
			if (now - _pitSince < PitTicks || now - _pitLastGo < PitCooldown) return false;
			_pitLastGo = now; _pitSince = 0;
			DiagLog.Write($"[dodge] boss 战掉出场地框 {e / 16f:0}格 {PitTicks} 帧了 → 寻路回{_siteName}站位 ({_siteStand.x},{_siteStand.y})");
			_pitNavId = Nav.Game.NavRunner.Go(_siteStand.x, _siteStand.y);
			return true;
		}
		static void AutoSiteBox(Player p, NPC boss)
		{
			if (!AutoSite || _siteCenter.HasValue || !IsBossLike(boss) || p == null) return;
			// 认"人在哪个场地里"用紧的边(先 0 格、再 5 格):战斗平台1 正下方就是大战斗平台1,按 40 格放宽会认错
			int x = (int)(p.Center.X / 16f), y = (int)(p.Center.Y / 16f);
			foreach (int m in new[] { 0, 5 })
				foreach (var b in Arena.Sites())
				{
					if (!Arena.IsArena(b) || x < b.Left - m || x > b.Right + m || y < b.Top - m || y > b.Bottom + m) continue;
					Arena.OpenBox(b, out string note);
					DiagLog.Write($"[dodge] 人在场地 {b.Kind}({b.StandX},{b.StandY}) 里开打 {boss.TypeName},自动开场地框:{note}");
					return;
				}
		}

		static void FightStart(Player p, NPC boss)
		{
			FightWasBoss = boss.boss || Combat.BossPart(boss.type);
			_inFight = true;
			_tally = new FightTally { StartTick = Main.GameUpdateCount, Deaths = p.numberOfDeathsPVE + p.numberOfDeathsPVP };
			_lifeSeen = -1;              // 掉血从这一场重新量
			_dealtSeen = DamageDealt;   // 两场之间打出去的不算进这场
			Action = DodgeAction.Idle;
			Port.PlanStats.Begin();
			_planner.ResetFight();
			AutoSiteBox(p, boss);
			// 小怪开打不设区域:以前给一只绿史莱姆也钉一个 150 格的圈,没意义
			if (IsBossLike(boss) || SiteOn(p)) SetArena(p, boss); else ClearArena("开打的是小怪");
			DiagLog.Write($"[dodge] 战斗开始 走位={(UsePlanner ? "本地规划" : "规则直驱")}");
			FightRecorder.Begin(p, boss, FightWasBoss, _planner);
		}
		static void FightEnd(string result)
		{
			if (!_inFight) return;
			_inFight = false;
			_planner.ClearZone();   // 11-23 战斗区下一场重新量
			global::AiTerra.Tactic.TacticBrain.Reset();
			FightTally t = _tally;
			Player me = Main.LocalPlayer;
			bool diedMeanwhile = me != null && me.numberOfDeathsPVE + me.numberOfDeathsPVP > t.Deaths;
			if (diedMeanwhile) result = "死亡";
			float secs = (Main.GameUpdateCount - t.StartTick) / 60f;
			float avgDps = secs > 0 ? t.Dealt / secs : 0f;
			string line = $"战斗小结 {result} 用时{secs:0.0}秒 被打中{t.Hits}次{t.HitHp}血 持续掉血{t.DotHp}血 打出{t.Dealt} 平均秒伤{avgDps:0}";
			DiagLog.Write($"[dodge] {line}");
			if (FightWasBoss) DiagLog.Write("[dodge] 实测命中率(武器→瞄的怪 打中/打出×下数) " + ShotLedger.DumpHits());
			// 【只有真 boss 才刷聊天框】打小怪一律只写日志
			if (FightWasBoss)
				Main.NewText("[AiTerra] " + line, 255, 220, 120);
			Port.PlanStats.End(result);
			FightRecorder.End(result);
			if (result != "死亡") ReturnToPlatform(Main.LocalPlayer);
		}

		// 战斗结束（boss 没了）时人不在平台上 → 交给新导航走回最近的平台（站上去为止）。
		// 战斗中回平台靠规划器的 ReturnScore；这里管的是 Dodge 放手之后，没人再驾驶的那段。
		// 打小怪不回：最近的平台可能只是路上随手放的，走回去只会打断手上的事（1101_020416 打僵尸后被拖回一块够不到的平台）
		const int ReturnScanTiles = 60, ReturnSameRows = 3, ReturnOtherRows = 30;
		static void ReturnToPlatform(Player p)
		{
			if (p == null || !p.active || p.dead || Manual.On) return;
			// 在场地里(刷怪、打 boss 都算):打完人在框外就回中层站位,别停在框外等下一波
			if (SiteOn(p) && SiteOutsidePx(p) > 0f)
			{
				// 12-03:跟掉坑回场地同一套限制——死过一次(还没回框)或出框超过 PitMaxCells 格(在家复活)不回,
				// 发的寻路也记进 _pitNavId,/arena_leave、/nav_stop、人死了都能停
				if (!_pitArmed || SiteOutsidePx(p) > PitMaxCells * 16f) { DiagLog.Write($"[dodge] 战斗结束 人在场地框外 {SiteOutsidePx(p) / 16f:0}格,{(_pitArmed ? "太远" : "死过还没回框")},不自动回场地"); return; }
				if (RecedingNav.Active || Nav.Game.NavRunner.IsActive) { DiagLog.Write("[dodge] 战斗结束 人在场地框外,导航已在跑,不抢"); return; }
				DiagLog.Write($"[dodge] 战斗结束 人在场地框外 {SiteOutsidePx(p) / 16f:0}格 → 回{_siteName}中层站位 ({_siteStand.x},{_siteStand.y})");
				_pitNavId = Nav.Game.NavRunner.Go(_siteStand.x, _siteStand.y);
				return;
			}
			if (!FightWasBoss) return;
			if (Port.DodgePlanner.OnPlatform(p)) { DiagLog.Write("[dodge] 战斗结束 人在平台上,不用回"); return; }
			if (RecedingNav.Active || Nav.Game.NavRunner.IsActive) { DiagLog.Write("[dodge] 战斗结束 不在平台上,但导航已在跑,不抢"); return; }
			int cx = (int)(p.Center.X / 16f), footY = (int)((p.position.Y + p.height + 1f) / 16f);
			if (!Port.DodgePlanner.NearestPlatform(cx, footY, ReturnScanTiles, ReturnSameRows, ReturnOtherRows, out int tx, out int ty))
			{
				DiagLog.Write($"[dodge] 战斗结束 不在平台上,左右 {ReturnScanTiles} 格 / 上下 {ReturnOtherRows} 行内没找到平台,不导航");
				return;
			}
			DiagLog.Write($"[dodge] 战斗结束 不在平台上 → 导航回最近平台 ({tx},{ty}) 水平{System.Math.Abs(tx - cx)}格 垂直{ty - footY}行");
			Nav.Game.NavRunner.Go(tx, ty - 1);
		}

		// ── 掉血记录 ──
		// 上一帧的血量(-1 = 新一场还没量)和无敌帧。无敌帧比上一帧多 = 刚被打中(会重新给无敌帧),
		// 掉了血却没多无敌帧 = 持续掉血(中毒/着火/岩浆)
		static int _lifeSeen = -1;
		static int _immuneSeen;
		const int FarCells = 999;   // "最近的"一个都没有时报的格数
		static void Hurt(Player p, NPC boss, int dist, Dir dir, Size hSize, Size vSize)
		{
			int immune = p.immuneTime, life = p.statLife;
			bool struck = immune > _immuneSeen;
			_immuneSeen = immune;
			int before = _lifeSeen;
			_lifeSeen = life;
			if (before < 0) return;
			int lost = before - life;
			if (lost <= 0) return;
			if (struck) { _tally.Hits++; _tally.HitHp += lost; }
			else _tally.DotHp += lost;

			// 掉血那一刻身边最近的会伤人的 NPC 和最近的威胁弹幕(整张表都扫,和原来口径一样)
			Vector2 at = p.Center;
			NPC nearNpc = null;
			int npcCells = FarCells;
			foreach (NPC n in Main.npc)
			{
				if (n is not { active: true, friendly: false } || n.damage <= 0) continue;
				int cells = (int)(Vector2.Distance(n.Center, at) / 16f);
				if (cells < npcCells) { npcCells = cells; nearNpc = n; }
			}
			Projectile nearShot = null;
			int shotCells = FarCells;
			foreach (Projectile shot in Main.projectile)
			{
				if (!ZenithThreats.Threat(shot)) continue;
				int cells = (int)(Vector2.Distance(shot.Center, at) / 16f);
				if (cells < shotCells) { shotCells = cells; nearShot = shot; }
			}
			string npcText = nearNpc == null ? "无" : $"{nearNpc.TypeName}(伤{nearNpc.damage})";
			string shotText = nearShot == null ? "无" : $"{nearShot.Name}(伤{nearShot.damage})";
			string kind = struck ? "被打中" : "持续";
			DiagLog.Write($"[dodge] 掉血 {lost} {kind} 无敌帧{p.immuneTime} 回血{p.lifeRegen} 剩{p.statLife}/{p.statLifeMax} 离{boss.TypeName} {dist}格 意图{dir}/{hSize}/{vSize} | 最近NPC {npcText} {npcCells}格 | 最近弹幕 {shotText} {shotCells}格 | debuff {Debuffs(p)}");
		}

		// 身上 debuff 的名字,逗号隔开;一个都没有返回"无"
		static string Debuffs(Player p)
		{
			string joined = "";
			for (int slot = 0; slot < Player.MaxBuffs; slot++)
			{
				int id = p.buffType[slot];
				bool active = id > 0 && p.buffTime[slot] > 0 && Main.debuff[id];
				if (!active) continue;
				string name = Lang.GetBuffName(id);
				joined = joined.Length == 0 ? name : joined + "," + name;
			}
			return joined.Length == 0 ? "无" : joined;
		}

		// ── 飞行记录 ──
		// 起飞、落地各记一行。要 wingTime 在减少【并且】人在往上走才算飞:缓降也会烧 wingTime
		static bool _flying;
		static float _wingSeen;
		static void Fly(Player p, Dir dir)
		{
			float wing = p.wingTime;
			bool burning = wing < _wingSeen - 0.01f;
			_wingSeen = wing;
			bool flying = burning && p.velocity.Y < -0.5f;
			if (flying == _flying) return;
			_flying = flying;
			string edge = flying ? "开始" : "结束";
			DiagLog.Write($"[dodge] 飞行{edge} 方向={dir} wingMax={p.wingTimeMax} wingTime={p.wingTime:0.0} vy={p.velocity.Y:0.0}");
		}

		// 头顶到天花板(挡身子的实心块,平台不算)还空几格,只看人身子宽度那几列,最多看 CeilingProbeCells 格;
		// 快到地图上边(EdgeCells 以内)也当顶到了
		static int CeilingDistance(Player p)
		{
			Rectangle body = p.Hitbox;
			int colL = body.Left / 16, colR = (body.Right - 1) / 16;
			int row = body.Top / 16;
			int clear = 0;
			while (clear < CeilingProbeCells)
			{
				row--;
				if (row <= EdgeCells || RowHasWall(colL, colR, row)) break;
				clear++;
			}
			return clear;
		}
		static bool RowHasWall(int colL, int colR, int row)
		{
			for (int col = colL; col <= colR; col++)
				if (Predicates.IsWall(col, row)) return true;
			return false;
		}

		// 脚下离"能踩的"(实心块或平台)还有几格,只看身子中线那一列,最多看 GroundProbeCells 格;
		// 快到地图下边(EdgeCells 以内)也当着地
		static int CellsAboveGround(Player p)
		{
			int col = (int)(p.Center.X / 16f);
			int row = (int)((p.position.Y + p.height) / 16f);
			int bottom = Main.maxTilesY - EdgeCells;
			for (int drop = 0; drop < GroundProbeCells; drop++, row++)
			{
				if (row >= bottom || Predicates.IsSolid(col, row) || Predicates.IsPlatform(col, row)) return drop;
			}
			return GroundProbeCells;
		}

		public static void YieldForWork()
		{
			// Preserve Enabled and the combat session, but discard inputs and stale trajectories.
			Release();
			_snapshot = null;
			Action = DodgeAction.Idle;
		}

		// 走位整个放手:松键、清掉执行记录、交还按键轴、调试面板显示已停
		static void Release()
		{
			_movement.Release(Main.LocalPlayer);
			_appliedAction = _completedAction = DodgeAction.Idle;
			_completedDurationMs = 0;
			_lastApplied = _movementReason = "";
			_planIndex = -1;
			AxisLock.Release(AxisOwnerName);
			// 调试面板：AI 停了就明确显示停止，别挂着上一条"安全"
			if (PlannerDebugFeed.Read().Active) PlannerDebugFeed.Stop((long)Main.GameUpdateCount, false);
		}
	}
}
