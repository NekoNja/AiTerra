using System.Collections.Generic;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 一次"打不打"的判决。现在战斗只会给 Fight(有目标就打),其余几种留着给旧接口认名字;成员和数值别动
	public enum CombatAct
	{
		Ignore = 0,
		Fight = 1,
		Flee = 2,
		WallOff = 3,
		Heal = 4,
	}

	public struct CombatCall
	{
		public CombatAct Act;
		public bool InterruptWork;   // boss 在场时连放置也打断
		public float Confidence; public int LatencyMs;
		public string Why, Probs;
	}

	// 自动战斗:挑目标、挑武器、瞄、按。打 boss 交给 BossFire,这里管小怪和总开关
	public static class Combat
	{
		// 默认开(和 Dodge.Enabled 一样):重启后不能退回"不还手"。停用走 /manual {"on":true}
		public static bool Enabled = true;
		const string Owner = "combat";
		// 提前量最多往前推几帧。原来 45:boss 每帧 ~5px,准星被推到前方 200px 以外,它早拐弯了,
		// 准星追着 boss 跑、子弹全空(10-28 实测:14 格、箭速 6.5、推了 34 帧、偏 193px),收到 15
		const float MaxLeadFrames = 15f;
		public static bool UseLead = true;
		// 打 boss 时新目标要比当前近出这么多格才换
		const int StickCells = 5;

		// 【boss 部位锁定 + 换目标滞后】(11-28 G4,docs/BUGS_MP_DAY13_MERGED 第 13 条:月总战一分钟换十几次目标、"收手×N"刷屏、鞭子抽到月蛭凝块)。
		// 根因一:打 boss 走 BossFire 那条路时 Combat.Release() 把 _target 清成 -1,Pick(bossPass) 里"当前目标让 StickCells 格"从来没生效过,
		//   头/左手/右手谁近半格就换谁。现在 boss 那条路单独记 _bossStick(打着的那块),粘性按它算。
		// 根因二:月总的头和手闭眼时原版 dontTakeDamage=true(1.4.5.8 AI_078/AI_079:手 frameCounter>=21、头 localAI[3]>=15),
		//   闭眼那几帧 Pick 一个 boss 都挑不到 → 掉到小怪(月蛭凝块)→ BossFire.End(收手)→ 睁眼又开打,一秒好几回。
		//   现在:刚才打的那块只是闭眼(还活着、在画面里),BossGraceTicks 内接着锁它(BossFire 瞄着不按),睁眼马上接着打。
		// 规则只管月总(MoonLordPart);BossLockAll 打开才推广到所有多部位 boss(石巨人、双子……),默认关,免得把打得好的改坏。
		// 关:Combat.BossLockOn = false(整套回到老逻辑)
		public static bool BossLockOn = true;
		public static bool BossLockAll = false;
		// 新目标要连着这么多帧都比当前好(已含 StickCells)才换
		const int BossSwitchHoldTicks = 30;
		// 打着的那块这么多帧内还算"当前目标"(中间断了一下也认)
		const int BossStickKeepTicks = 90;
		// 当前那块闭眼后最多再锁这么多帧
		const int BossGraceTicks = 45;
		static int _bossStick = -1, _bossChallenger = -1;
		static uint _bossStickAt, _bossStickValidAt, _bossChallengerSince;
		// 统计:换 boss 目标次数(每分钟小结用,见 BossMinuteNote)
		public static int BossSwitches;
		static int BossStick => _bossStick >= 0 && Main.GameUpdateCount - _bossStickAt <= BossStickKeepTicks && Main.npc[_bossStick].active ? _bossStick : -1;
		public static bool MoonLordPart(int type) => type is Terraria.ID.NPCID.MoonLordHead or Terraria.ID.NPCID.MoonLordHand or Terraria.ID.NPCID.MoonLordCore;
		// 体节类(毁灭者、共血的)不粘:各节共用血量,打最近那节就行,原来的"打最近的体节"不动
		static bool Segmented(NPC n) => n.realLife >= 0 || DestroyerSegment(n.type) || n.type == Terraria.ID.NPCID.TheDestroyer
			|| n.type is Terraria.ID.NPCID.EaterofWorldsHead or Terraria.ID.NPCID.EaterofWorldsBody or Terraria.ID.NPCID.EaterofWorldsTail;
		static bool LockScope(NPC n) => n != null && (MoonLordPart(n.type) || BossLockAll && !Segmented(n));
		static bool MoonLordUp() => FirstNpc(n => n.active && MoonLordPart(n.type)) >= 0;

		// 按格号从小到大扫 Main.npc(只到 maxNPCs-1,最后那个占位格不看),返回第一个满足条件的格号;没有 = -1
		static int FirstNpc(System.Func<NPC, bool> match)
		{
			NPC[] all = Main.npc;
			for (int slot = 0; slot < Main.maxNPCs; slot++)
				if (all[slot] is NPC n && match(n)) return slot;
			return -1;
		}

		// 世界坐标 → 格(除 16 向零取整,和原版 (int) 强转一致)
		static int Cell(float px) => (int)(px / 16f);
		// 人和怪中心所在格的横格差 + 竖格差;顺手给出怪的格坐标
		static int CellGap(Player p, NPC n, out int nx, out int ny)
		{
			nx = Cell(n.Center.X);
			ny = Cell(n.Center.Y);
			return System.Math.Abs(nx - Cell(p.Center.X)) + System.Math.Abs(ny - Cell(p.Center.Y));
		}

		// 【拜月教徒仪式里不打分身】(11-27 第一次教徒:克"挥 拜月教邪教徒(怪血10000)"打的全是分身 440)。
		// 原版 1.4.5.8 AI_084:仪式(ai[0]==5)里分身一挨打就死,本体 ai[0] 改成 6 = 仪式完成,放出幻影龙/远古光明妖(那场幻影龙打了两百多次)。
		// 分身的 ai[0] 抄本体的,ai[3] 是本体的格号。仪式里只打本体(439),本体看不见就打别的,不碰分身
		static bool RitualClone(NPC n)
		{
			if (n == null || n.type != Terraria.ID.NPCID.CultistBossClone) return false;
			if (n.ai[0] == 5f) return true;
			int o = (int)n.ai[3];
			return o >= 0 && o < Main.maxNPCs && Main.npc[o].active && Main.npc[o].type == Terraria.ID.NPCID.CultistBoss && Main.npc[o].ai[0] == 5f;
		}

		// 召唤师(登记了 summon 职业,或者没登记、热键栏里能打的只有鞭子)。不调 Usable:那里面没蓝会顺手喝魔力药
		static bool WhipFighter(Player p)
		{
			string cls = WeaponPriority.Active(p) ? WeaponPriority.MyClass : "";
			if (cls == "summon") return true;
			if (cls != "") return false;
			bool whip = false;
			for (int i = 0; i < 10 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.damage <= 0 || it.useStyle == 0 || it.consumable || SummonUse.IsSummonTool(it)) continue;
				if ((it.pick != 0 || it.axe != 0 || it.hammer != 0) && !Port145Weapons.ToolWeapon(it.type)) continue;
				if (DebuffWeapon.Applies(it)) continue;
				if (WeaponRotation.IsWhip(it)) whip = true;
				else if (!SupplementOnly(it)) return false;
			}
			return whip;
		}

		// boss 那条路这一帧打的是 tn:记成当前 boss 目标,换了就记一行(换目标次数/分钟看这行)
		static void NoteBossTarget(Player p, NPC tn)
		{
			uint now = Main.GameUpdateCount;
			int old = BossStick;
			if (tn.whoAmI != _bossStick)
			{
				// 体节类(毁灭者每帧打最近那节)不记,不然一场几千行
				if (old >= 0 && !Segmented(tn) && !Segmented(Main.npc[old]))
				{
					BossSwitches++;
					var o = Main.npc[old];
					DiagLog.Write($"[combat] boss 目标 {o.TypeName}#{old}{(o.dontTakeDamage ? "(打不动)" : "")} → {tn.TypeName}#{tn.whoAmI} 离{(int)(Microsoft.Xna.Framework.Vector2.Distance(p.Center, tn.Center) / 16f)}格");
				}
				_bossStick = tn.whoAmI;
				_bossChallenger = -1;
				_bossStickValidAt = 0;   // 新的这块下面按它自己打不打得动算
			}
			_bossStickAt = now;
			if (!tn.dontTakeDamage) _bossStickValidAt = now;
		}

		// 刚才打的那块只是闭眼:接着锁它(BossFire 看到 dontTakeDamage 只瞄不按)。不是闭眼/超时/出了画面 = -1
		static int BossGrace(Player p, out int cx, out int cy, out int dist)
		{
			cx = cy = dist = 0;
			int held = BossLockOn ? BossStick : -1;
			if (held < 0) return -1;
			NPC part = Main.npc[held];
			// 只认"锁定范围内、还活着、在画面里、只是这会儿打不动"的那块,而且闭眼没超过宽限
			bool closedEye = Hostile(part) && BossAttackTarget(part) && LockScope(part) && part.dontTakeDamage && InView(p, part);
			if (!closedEye || Main.GameUpdateCount - _bossStickValidAt > BossGraceTicks) return -1;
			dist = CellGap(p, part, out cx, out cy);
			return held;
		}

		// 月总在场、部位都打不动时召唤师只打贴身(CloseGuardCells 格内)、有伤害、看得见的;没有 = -1(不出手,仆从/哨兵自己打)
		static uint _mlHoldLogAt;
		static int PickCloseThreat(Player p, out int cx, out int cy, out int dist)
		{
			cx = cy = dist = 0;
			bool melee = WeaponRotation.HasMelee(p);
			int pick = -1;
			float nearest = float.MaxValue;
			for (int slot = 0; slot < Main.maxNPCs; slot++)
			{
				NPC foe = Main.npc[slot];
				bool harmful = Hostile(foe) && !foe.dontTakeDamage && foe.damage > 0;
				if (!harmful || BossAttackTarget(foe) || DodgeOnlyPart(foe.type) || !InView(p, foe)) continue;
				float gap = Microsoft.Xna.Framework.Vector2.Distance(p.Center, foe.Center) / 16f;
				if (gap > CloseGuardCells || gap >= nearest) continue;
				int cells = CellGap(p, foe, out int fx, out int fy);
				// 看不见的只有近战贴着(HiddenMeleeCells 格内)才算
				if (!CanSeeTarget(p, foe) && !(melee && cells <= HiddenMeleeCells)) continue;
				(pick, nearest, cx, cy, dist) = (slot, gap, fx, fy, cells);
			}
			return pick;
		}

		// 每分钟一行 boss 战小结(给实测数"换目标次数/分钟"、"短暂收手次数")
		static uint _bossMinuteAt;
		static int _bossMinuteSwitches, _bossMinuteQuick;
		static void BossMinuteNote()
		{
			uint now = Main.GameUpdateCount;
			if (_bossMinuteAt == 0 || now - _bossMinuteAt > 3600 + 600) { _bossMinuteAt = now; _bossMinuteSwitches = BossSwitches; _bossMinuteQuick = BossFire.QuickResumes; return; }
			if (now - _bossMinuteAt < 3600) return;
			if (!BossOnField()) { _bossMinuteAt = 0; return; }
			DiagLog.Write($"[combat] boss 战这 1 分钟:换 boss 目标 {BossSwitches - _bossMinuteSwitches} 次,停手不到 2 秒又接着打 {BossFire.QuickResumes - _bossMinuteQuick} 次");
			_bossMinuteAt = now; _bossMinuteSwitches = BossSwitches; _bossMinuteQuick = BossFire.QuickResumes;
		}

		// 不挥的原因变了才记一行
		static string _noFire = "";
		static int _navHandSkip = -1;
		static int _channelTicks;
		static uint _explainAt;
		static void NoFire(string why)
		{
			// 数字(差多少 px)每帧都变,原来每帧记一行(直播一晚 6 万行);去掉数字比较
			string key = System.Text.RegularExpressions.Regex.Replace(why, "[0-9]+", "#");
			if (key == _noFire) return;
			_noFire = key;
			DiagLog.Write($"[combat] 不挥:{why}");
		}

		// 毁灭者的身子和尾巴(头单独算;只有头带 boss 标志)
		public static bool DestroyerSegment(int type) => type is NPCID.TheDestroyerBody or NPCID.TheDestroyerTail;

		// 状态栏 / 瞄准点(画准星、别的模块读)
		public static string Last = "idle";
		public static Microsoft.Xna.Framework.Vector2? AimTarget;
		// 小怪那条线正在打的格号(-1 = 没在挥)、上次写进日志的目标
		static int _target = -1, _loggedTarget = -1;
		static bool _swinging;

		// 只有放置不能打断。寻路在站稳的边上放东西可以打断(它会原地等);人在空中时松手就掉下去,不打断。
		// 以前不分这两种,连着垫高几十格时一路不还手(1101_041253 血掉到 8)
		static bool WorkBusy => PlaceAnywhere.IsRunning || PlaceAction.IsRunning
			|| Main.LocalPlayer.velocity.Y != 0f && Nav.Game.NavRunner.Placing;

		// 【挨了打就不让手】。放置流程卡住时 WorkBusy 一直为真,1104 地狱桥起点人被蝙蝠围着打到 25 血一下没还手。
		// 挨打后这段时间里放置让给开火,放晚一点没关系
		public static uint LastHurtTick;
		const uint HurtFireTicks = 120;
		// 干活的模块自己请战斗先开火,效果和刚挨了打一样(11-26:设计稿施工要放方块的那格里蹲着史莱姆,
		// 放置占着手、它又没打到人,战斗一下不挥,它就一直挡着,61 秒的施工里那两格始终放不上)
		public static uint WorkYieldTick;
		static bool JustHurt => (LastHurtTick != 0 && Main.GameUpdateCount - LastHurtTick < HurtFireTicks)
			|| (WorkYieldTick != 0 && Main.GameUpdateCount - WorkYieldTick < HurtFireTicks);

		// 手上有活(导航要挖、/mine 在挖)时,怪近到这么多格以内才抢手
		const int HandCells = 3;
		// 12-04 #42:会穿墙的怪看得见时这么多格内就抢手(见 Tick 里 phaseClose)
		const int PhaseHandCells = 10;

		// 用物品的活在跑:放绳梯、垫高、铺桥、单次用物品(ItemUseCoordinator)。它们取 Use 锁比战斗晚一帧,
		// 战斗先抢到手,活就一下都挥不出去(11-07 测试:放绳 90 帧 0 次挥动,报 occupied;那时 45 格外飞来一只噬魂怪)
		// 11-15 直播:挖地狱直通车(RopeDown)和帮挖(HellAssist)也算。它们一格一格发 ItemUseCoordinator,两格之间那一帧
		// 手是空的,战斗就去挥井壁外隔墙看不见的冰雪蝙蝠/史莱姆:鱼帮挖 13 分钟只挖了 69 格,我的井卡在 668~674 不动
		static bool HandJobRunning => ItemUseCoordinator.IsActive || RopeLadder.IsRunning || PillarUp.IsRunning || BridgeBuilder.IsRunning
			|| RopeDown.IsRunning || HellAssist.IsRunning || SkyElevator.IsRunning || BuildShareOn && Arena.WantsHand;

		// 【建场地时和施工轮流用手】(11-17 主播:"修战斗平台时无限刷怪导致战斗模式一直占用手")。场地清空后怪一直刷,
		// 一直挨打(JustHurt)或怪贴身,上面那条"手上有活只为贴身/挨打的怪抢手"每帧都放行,施工一格也做不成。
		// 现在打满 BuildFightFrames 帧就把手让给施工:施工做成一格且至少 BuildTurnMinFrames 帧,或者最多 BuildTurnMaxFrames 帧,再轮回来打。
		// 血低于一半、有 boss 不轮(Arena 自己那时也会让路)
		const int BuildFightFrames = 90, BuildTurnMinFrames = 60, BuildTurnMaxFrames = 180;
		static int _buildFight, _buildTurn = -1, _buildMark, _buildTurns;
		public static bool BuildShareOn = true;   // /combat_tune {"buildshare":false} 关,对比用
		static bool BuildShare(Player p, bool bossFight) => BuildShareOn && Arena.WantsHand && !bossFight && p.statLife >= p.statLifeMax2 * 0.5f;
		// 这一帧轮到施工:返回 true 就不打
		static bool BuildTurn(Player p, bool bossFight)
		{
			if (!BuildShare(p, bossFight)) { _buildFight = 0; _buildTurn = -1; return false; }
			if (_buildTurn < 0) return false;
			_buildTurn++;
			if (_buildTurn >= BuildTurnMaxFrames || _buildTurn >= BuildTurnMinFrames && Arena.Progress != _buildMark)
			{ _buildTurn = -1; _buildFight = 0; return false; }
			return true;
		}

		// 隔着墙也打得到的武器,新武器加在这里。星星、陨石这类从天上落下来,到瞄准点那一行才开始碰方块;
		// 恶魔镰刀的弹幕不碰方块。普通的剑够不着墙后的怪,不能算进来
		static readonly HashSet<int> ThroughWallWeapons = new()
		{
			Terraria.ID.ItemID.Starfury, Terraria.ID.ItemID.StarWrath, Terraria.ID.ItemID.MeteorStaff,
			Terraria.ID.ItemID.BlizzardStaff, Terraria.ID.ItemID.LunarFlareBook,
			Terraria.ID.ItemID.DemonScythe
			// 代达罗斯风暴弓 11-18 移出去(主播点名优化):它是射手的主武器,不是"看不见时补刀"。箭从天上落、会撞方块,
			// 按普通弓要视线;命中率按实测(ShotLedger.HitRatio),瞄准见 Ballistics
		};

		// 墙后的怪:以前身上有穿墙武器(星怒)时小怪 20 格(后来 10 格)、boss 60 格内都打。11-07 主播:星怒只补伤害、不参与选目标,
		// 现在看不见的只在近战够得着时才当目标(见 Pick)
		// 打最近的(11-07 主播):按中心距离(格)挑,当前目标让 StickNearCells 格,两只差不多远时不来回换
		const float StickNearCells = 1.5f;
		// 视野/攻击距离(格,横竖相加)。11-07 主播要 1.5 倍:30 → 45;11-11 再扩 30% → 59(见 ThreatScan.RangeCells)
		public const int AttackCells = ThreatScan.RangeCells;
		// 【狙击能打两倍远】(主播 11-10:"狙击应该可以打现有距离翻倍的射程")。热键栏里有狙击、有子弹时,选目标和开火的距离放到 2 倍;
		// AttackCells 到 2 倍之间的目标只有狙击会打(WeaponRotation.TooFarFor),而且要看得见
		// 11-11 视野扩到 59 时主播定"狙击射程不变":固定 90 格(原来 45 的 2 倍),不再跟着 AttackCells 翻倍
		public const int SniperCells = 90;
		// 【索敌/攻击上限 = 人物画面】(主播 11-13:"进入界面的怪物才攻击,界面半径横向 33 格、纵向 38 格";"给所有武器,
		// 实际攻击范围不满足的话还按原来方案,这次只是加上限")。怪的碰撞箱有一部分进了以人为中心 ±33 列 × ±38 行的框才能当目标、才开火;
		// 框里面各武器原来的射程判断(横+竖 AttackCells、狙击 SniperCells、实测射程、星怒 10 格……)照旧
		// 打 boss 放宽一倍(主播 11-13:"打 boss 可以打距离外,放宽一倍"):boss 本体、部件(手、拳头、体节)、毁灭者探测怪 → ±66 列 × ±76 行
		public const int ViewHalfX = 33, ViewHalfY = 38, BossViewMul = 2;
		public static bool BossTarget(NPC n)
		{
			if (n == null) return false;
			if (n.boss || BossAttackTarget(n) || BossPart(n.type) || ShooterMinion(n.type)) return true;
			return n.realLife >= 0 && n.realLife < Main.maxNPCs && Main.npc[n.realLife].active && Main.npc[n.realLife].boss;
		}
		// 主播 11-13:"单人模式不适用这个,只在联机有效"。0 = auto(联机客户端才限)、1 = 强制开(单人测试用)、-1 = 强制关;/combat {"view_cap":"auto|on|off"}
		public static int ViewCapMode;
		public static bool ViewCapOn => ViewCapMode > 0 || ViewCapMode == 0 && Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient;
		public static bool InView(Player p, NPC n)
		{
			if (p == null || n == null) return false;
			if (!ViewCapOn) return true;
			int mul = BossTarget(n) ? BossViewMul : 1;
			var hb = n.Hitbox;
			float nx = Microsoft.Xna.Framework.MathHelper.Clamp(p.Center.X, hb.Left, hb.Right);
			float ny = Microsoft.Xna.Framework.MathHelper.Clamp(p.Center.Y, hb.Top, hb.Bottom);
			return System.Math.Abs(nx - p.Center.X) <= ViewHalfX * mul * 16f && System.Math.Abs(ny - p.Center.Y) <= ViewHalfY * mul * 16f;
		}
		public static int ReachCells(Player p) => WeaponRotation.HasSniper(p) ? System.Math.Max(SniperCells, AttackCells) : AttackCells;
		// 人到怪:横格 + 竖格(选目标、判"目标太远"用的那把尺子)
		public static int CellsTo(Player p, NPC n) =>
			System.Math.Abs((int)(n.Center.X / 16f) - (int)(p.Center.X / 16f)) + System.Math.Abs((int)(n.Center.Y / 16f) - (int)(p.Center.Y / 16f));
		// 【两只以上排在一条直线上】(主播 11-10:"狙击枪可以穿透,所以 2 个以上重合一条直线再使用";
		// 单体的话黄金雨 + 巨兽鲨比狙击高很多)。从人到目标那条枪线,往目标身后再延 LineBehindCells 格,
		// 线(按 LineWidthPx 宽)碰得到的敌怪连目标在内有两只以上
		const float LineBehindCells = 25f, LineWidthPx = 12f;
		public static bool Stacked(Player p, NPC target)
		{
			if (p == null || target == null || !target.active) return false;
			var from = p.Center;
			var dir = target.Center - from;
			float len = dir.Length();
			if (len < 1f) return false;
			var to = target.Center + dir / len * LineBehindCells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var o = Main.npc[i];
				if (i == target.whoAmI || !Hostile(o) || o.dontTakeDamage) continue;
				float at = 0f;
				if (Collision.CheckAABBvLineCollision(o.position, o.Size, from, to, LineWidthPx, ref at)) return true;
			}
			return false;
		}
		// 看不见的怪离这么近(格,横竖相加)就当近战目标,具体够不够得着 WeaponRotation.MeleeInReach 按刀长算
		const int HiddenMeleeCells = 5;

		// 名单之外:射出去的弹幕不撞方块(tileCollide=false)、也不要求"人打得到"(ownerHitCheck,斩击剑和矛是这种)的,一样算穿墙。
		// 11-08 死神镰刀(1327,弹幕穿墙)不在名单里,隔墙只按刀长 56px 算,报"哪把都打不到"。弹药武器不算(箭、子弹另有弹道)
		public static bool ThroughWall(Item it) => it != null && !it.IsAir && (ThroughWallWeapons.Contains(it.type) || PiercesTiles(it)) && !Port145Weapons.NotWall(it.type)   // 11-22:Port145 闪电之击/电弧涌动/燧石要视线,不是补刀位
			&& !(it.type == Terraria.ID.ItemID.DemonScythe && !ScytheThroughWall);
		// 【恶魔镰刀要看得见才打】(12-01 主播:"恶魔之镰刀会尝试攻击看不到的敌人")。它的弹幕不撞方块,以前和星怒一起算"穿墙补刀",
		// 人看不见的怪(墙后、平台下)也朝它放镰刀。改成普通武器:要视线,也参加平时的选武器(骷髅王前法师本来就拿它当主力)。
		// /combat_tune {"scythe_wall":true} 回到穿墙补刀
		public static bool ScytheThroughWall = false;

		// 只补刀的那一档(WeaponRotation 第二档):所有穿墙武器,名单里的星怒、恶魔镰刀和自动认出来的死神镰刀这类。
		// 11-08 主播:"镰刀也是补刀位,镰刀可以插队"。插队见 WeaponRotation.CutIn
		public static bool SupplementOnly(Item it) => ThroughWall(it) && !Port145Weapons.MainThroughWall(it.type);   // 11-22:骷髅头法书穿墙但当主武器(开关 skull_main)

		static bool PiercesTiles(Item it) => it.shoot > 0 && it.useAmmo <= 0 && it.damage > 0
			&& Terraria.ID.ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr)
			&& !pr.tileCollide && !pr.ownerHitCheck && !pr.minion && !pr.sentry && pr.aiStyle != 19 && pr.aiStyle != 190 && pr.aiStyle != 45 && pr.aiStyle != 87   // 45 = 雨云魔杖的云、87 = 爬藤怪法杖的火墙,不是打过去的
			// 11-18:191 = 1.4.4 真永夜刃这类往前飞的剑气(真永夜刃 973 不撞墙),75 = 握在手里持续出的(日耀喷发剑)。
			// 它们是主武器,以前被当成"直着穿墙的补刀位"(和死神镰刀一档),按 11-10 的规则只在看不见目标时才用,70 伤害的真永夜刃平时闲着
			// 11-21 直播:182 = 天顶剑的飞剑(FinalFractal 933,不撞墙),同样是主武器;以前被当成补刀位,打 boss 看得见目标时从来不出手
			&& pr.aiStyle != 191 && pr.aiStyle != 75 && pr.aiStyle != 182;

		// 从天上落下来的(星怒这类):隔墙只打 StarfuryCells 格内的(11-07 主播:星怒只补伤害)
		public static bool SkyFaller(int type) => type is Terraria.ID.ItemID.Starfury or Terraria.ID.ItemID.StarWrath or Terraria.ID.ItemID.MeteorStaff
			or Terraria.ID.ItemID.BlizzardStaff or Terraria.ID.ItemID.LunarFlareBook or Terraria.ID.ItemID.DaedalusStormbow;

		// 墙后的怪多远以内当目标:星怒类按 StarfuryCells;镰刀这类直着穿墙的按它实测射程,还没量出来先按 DefaultPierceCells
		// (11-08 主播:"按射程打")
		public const float DefaultPierceCells = 12f;
		// 实测射程的余量。11-08 晚先按主播说的减 2 格,后来查清镰刀打远处是实测射程被别的弹幕测歪了(见 ShotLedger),
		// 主播:"镰刀少了 2 格射程判定,改回去吧",所以回到 0,直接按实测射程判
		public const float RangeMarginCells = 0f;
		// 直着穿墙的弹幕(镰刀这类)真能打到的距离,像素:实测射程(没量出来按 DefaultPierceCells)减 RangeMarginCells
		public static float PierceReachPx(int itemType) => AcceleratingReachPx(itemType) ?? System.MathF.Max(16f, (ShotLedger.RangePx(itemType) ?? Port145Weapons.PierceDefaultPx(itemType) ?? DefaultPierceCells * 16f) - RangeMarginCells * 16f);

		// 【越飞越快、不会自己停的镰刀】(11-25 克 5:第三场肉山拿着恶魔之镰「按 0 次」,日志 "ShotLands=否(射程 13.2格)",肉山在 33~66 格外)。
		// 恶魔之镰的弹幕(45,aiStyle 18,1.4.5 源码 Projectile.AI):前 30 帧 0.2px/帧慢飘,30~100 帧每帧 ×1.06 加到约 12px/帧,之后匀速飞到 timeLeft(默认 3600)用完,
		// 穿 5 只怪。账本按"这颗弹幕飞最远那一下"量,打中怪/墙就没了,量出来的是怪离多远,不是能飞多远。按 AcceleratingCells 算
		public const float AcceleratingCells = 40f;
		public static float? AcceleratingReachPx(int itemType) => itemType == Terraria.ID.ItemID.DemonScythe ? AcceleratingCells * 16f : null;
		// 热键栏 + 背包(前 50 格)里现在用得了的穿墙武器,按格号顺序。先判穿墙再问 Usable(它可能顺手喝魔力药,别对每格都问)
		static IEnumerable<(int Slot, Item It)> WallKit(Player p)
		{
			int end = System.Math.Min(50, p.inventory.Length);
			for (int slot = 0; slot < end; slot++)
			{
				Item it = p.inventory[slot];
				if (ThroughWall(it) && Usable(p, slot)) yield return (slot, it);
			}
		}

		// 这把穿墙武器隔墙够得着几格:天上落的按 StarfuryCells,直着穿的按实测射程
		static float HiddenReach(Item it) => SkyFaller(it.type) ? StarfuryCells : PierceReachPx(it.type) / 16f;

		static float HiddenReachCells(Player p)
		{
			float widest = 0f;
			foreach (var (_, it) in WallKit(p))
			{
				float r = HiddenReach(it);
				if (r > widest) widest = r;
			}
			return widest;
		}

		// 现在能用的穿墙武器里伤害最高的一把(同伤害取靠前的),背包里的也算;没有 -1
		public static int WallWeapon(Player p)
		{
			int pick = -1, top = 0;
			foreach (var (slot, it) in WallKit(p))
				if (it.damage > top) (pick, top) = (slot, it.damage);
			return pick;
		}

		// 够得着 cells 格(中心直线距离)的穿墙武器里伤害最高的一把,背包里的也算;没有 -1。
		// 星怒这类从天上落的按 StarfuryCells,镰刀这类直着穿墙的按实测射程(PierceReachPx),和 Pick 里 starReach 同一把尺子。
		// 11-28 G4:BossFire 以前一律卡 StarfuryCells(10 格),Pick 却按 HiddenReachCells(恶魔之镰 40 格)把墙后的 boss 选成目标,
		// 10~40 格之间 boss 被选上、BossFire 又不打,这一帧整个不出手(小怪也不打)
		public static int WallWeaponInReach(Player p, float cells)
		{
			int pick = -1, top = 0;
			foreach (var (slot, it) in WallKit(p))
			{
				if (it.damage <= top || HiddenReach(it) < cells) continue;
				(pick, top) = (slot, it.damage);
			}
			return pick;
		}

		// 手现在在战斗这边。照明不在这时借手,导航要用手的边等这一下打完
		public static bool HoldsHand => AxisLock.Has(Owner, Ax.Use) || AxisLock.Has(BossFire.Owner, Ax.Use);

		// 正在打的那只,没在挥是 -1。CombatLog 读
		public static int Target => _target;

		// 算作 boss 一部分、选目标时不限射程的怪(它们没有 boss 标志):骷髅王的手、世吞各节、肉山的眼和饿鬼,
		// 还有机械骷髅王四条手臂(11-07 从"只躲不打"挪过来:wiki 和主播都说先打手臂、先打激光,排位见 PrimeArmRank)
		static readonly HashSet<int> BossParts = new()
		{
			NPCID.SkeletronHand,
			NPCID.EaterofWorldsHead, NPCID.EaterofWorldsBody, NPCID.EaterofWorldsTail,
			NPCID.WallofFleshEye, NPCID.TheHungry, NPCID.TheHungryII,
			NPCID.PrimeLaser, NPCID.PrimeVice, NPCID.PrimeSaw, NPCID.PrimeCannon,
		};
		public static bool BossPart(int type) => BossParts.Contains(type);

		// 世纪之花的触手和钩子:要躲,但打它们没意义
		public static bool DodgeOnlyPart(int type) => type is NPCID.PlanterasTentacle or NPCID.PlanterasHook;

		// 肉山本体的格号(没有 = -1)。打肉山不细挑部位,直接瞄本体
		static int WallBody() => FirstNpc(n => n.active && n.type == NPCID.WallofFlesh);

		// 【不打火星探测器】(11-11 主播:"让自动战斗不要把火星飞碟打死,会主动去找火星飞碟触发事件")。
		// 探测器 399 看到人以后飞回世界边上才开火星暴乱;打死它就没事件了
		public static bool KeepAlive(int type) => type == Terraria.ID.NPCID.MartianProbe;
		public static bool KeepAlive(NPC n) => n != null && (KeepAlive(n.type) || VoodooOverLava(n));

		// 【巫毒恶魔别在岩浆上方打死】(11-30 天顶):它必掉向导巫毒娃娃(1/1,ItemDropDatabase.cs:1098),娃娃掉进岩浆、向导活着就召肉山
		// (Item.cs:50424)。颠倒世界的家两边就是岩浆海,地狱中段(家那片)不刷它、两边的海上刷。肉前、向导在、没在打/召肉山时:
		// 它身子下面 60 行内先碰到岩浆(不是实心)就先不打,等它飞到地面上方再打。走位照样躲它
		public static bool VoodooOverLava(NPC n)
		{
			if (n.type != Terraria.ID.NPCID.VoodooDemon || Main.hardMode || NPC.AnyNPCs(Terraria.ID.NPCID.WallofFlesh) || WofSummon.IsRunning) return false;
			if (NPC.FindFirstNPC(Terraria.ID.NPCID.Guide) < 0) return false;
			int col = Cell(n.Center.X), top = Cell(n.Center.Y);
			int bottom = System.Math.Min(top + 60, Main.maxTilesY - 1);
			// 往下一格格看:先碰到岩浆 = 在岩浆上方;先碰到实心块(平台不算)= 下面是地
			for (int row = top; row < bottom && WorldGen.InWorld(col, row); row++)
			{
				Tile below = Main.tile[col, row];
				bool lava = below.LiquidAmount > 0 && below.LiquidType == LiquidID.Lava;
				if (lava) return true;
				bool floor = below.HasTile && Main.tileSolid[below.TileType] && !Main.tileSolidTop[below.TileType];
				if (floor) return false;
			}
			return false;
		}

		static bool Hostile(NPC npc)
		{
			if (npc is not { active: true, townNPC: false, friendly: false }) return false;
			if (IsDungeonTrap(npc.type) || KeepAlive(npc)) return false;
			// 5 血以下又没伤害的是小动物,不打;草蛉(女皇的蝴蝶)例外:SummonJob 要它死的时候照打
			bool critter = npc.lifeMax <= 5 && npc.damage == 0;
			return !critter || npc.type == NPCID.EmpressButterfly && SummonJob.KillLacewing;
		}

		// These NPCs deal contact damage but cannot be cleared by fighting.
		// 【醒着的宝箱怪】(11-08 直播:神圣宝箱怪在寻路挖的窄道里 11.7 秒把人打死)。原版(11-08 读 IL)aiStyle 25 / 87:
		// ai[0]=0 是装箱子(被打、被碰、人进 5 格才醒),大宝箱怪醒了 36 帧后开追,ai[0]=7 是目标死了退场。
		// 醒着的蹦着追人、一下 90 上下,走位 6 格一出就放手、导航接着挖,就会被追进窄道里打。走位和 FightBreak 按追兵算它
		// 特殊怪(11-09 主播:"宝箱怪,或者特殊怪物,比如沙漠大精灵,雪地的boss,可以优先打"):boss、算作 boss 的、
		// 原版 rarity>0 的敌怪(生命体分析仪那套,IL 核对 NPC.SetDefaults:冰雪巨人 243、沙尘精 541、宁芙、美杜莎、圣骑士、蛾怪、蒂姆……;
		// 金色小动物、被绑的 NPC 也有 rarity,但友好或没伤害,滤掉)、醒着的宝箱怪。没醒的宝箱怪不算,免得路过箱子就停
		public static bool SpecialFoe(NPC n)
		{
			if (n == null || !n.active || n.friendly || n.life <= 0 || n.damage <= 0) return false;
			if (KeepAlive(n)) return false;
			bool mimicType = n.type is Terraria.ID.NPCID.Mimic or Terraria.ID.NPCID.PresentMimic or Terraria.ID.NPCID.IceMimic
				or Terraria.ID.NPCID.BigMimicCorruption or Terraria.ID.NPCID.BigMimicCrimson or Terraria.ID.NPCID.BigMimicHallow or Terraria.ID.NPCID.BigMimicJungle;
			if (mimicType) return AwakeMimic(n);
			return n.boss || Terraria.ID.NPCID.Sets.ShouldBeCountedAsBoss[n.type] || n.rarity > 0;
		}

		public static bool AwakeMimic(NPC n) => n != null && n.active && n.life > 0 && !n.friendly
			&& (n.type is Terraria.ID.NPCID.Mimic or Terraria.ID.NPCID.PresentMimic or Terraria.ID.NPCID.IceMimic
				or Terraria.ID.NPCID.BigMimicCorruption or Terraria.ID.NPCID.BigMimicCrimson or Terraria.ID.NPCID.BigMimicHallow or Terraria.ID.NPCID.BigMimicJungle)
			&& n.ai[0] != 0f && !(n.aiStyle == 87 && n.ai[0] == 7f);

		internal static bool IsDungeonTrap(int type)
			=> type is Terraria.ID.NPCID.BlazingWheel or Terraria.ID.NPCID.SpikeBall;

		// boss 在场时优先 boss；否则小怪优先
		// 有没有要打的(和 Tick 里挑目标同一套)。喷环境改造枪看这个决定松不松手
		public static bool HasTarget(Player p) => Worst(p, out _, out _, out _) >= 0;

		static int Worst(Player p, out int cx, out int cy, out int dist)
		{
			// 打肉山按分工挑(11-17 主播:鱼先清饿鬼再打眼,Claude 打剩下的饿鬼、没有就打眼)
			if (WofFight.On)
			{
				int wt = WofFight.PickTarget(p, out cx, out cy, out dist);
				if (wt >= 0) return wt;
			}
			// 肉山本体在画面里、看得见(或者手上有穿墙武器)就直接打它
			int wall = WallBody();
			NPC wof = wall >= 0 ? Main.npc[wall] : null;
			if (wof != null && InView(p, wof) && (CanSeeTarget(p, wof) || WallWeapon(p) >= 0))
			{
				dist = CellGap(p, wof, out cx, out cy);
				return wall;
			}
			// 【会射弹的 boss 小兵先打】(主播 11-07:"蠕虫的小怪需要先打,否则会有更多弹幕")。
			// 毁灭者的探测怪一直放粉激光,11-07 测试三场被打中的大半是它:看得见的探测怪先打掉,再打本体
			int shooter = PickShooterMinion(p, out cx, out cy, out dist);
			if (shooter >= 0) return shooter;
			// 【机械骷髅王先打手臂】(wiki,主播 11-07 给的:"先聚焦于手臂会非常有益…首先聚焦于机械激光")。
			// 摸底那场整场只打头,被打中的三分之二是钳子和锯子。手臂还在、看得见、开火够得着就按 激光 > 钳 > 锯 打,都没了再打头(炮不管)
			int arm = PickPrimeArm(p, out cx, out cy, out dist);
			if (arm >= 0) return arm;
			// 【撒旦军队:按离水晶远近打】(docs/DD2_PLAN.md 3.2)。只在事件在打、水晶活着时;没有撒旦军队的怪才往下走老规则
			if (Dd2.Active)
			{
				int d2 = Dd2Target.Pick(p, out cx, out cy, out dist);
				if (d2 >= 0) return d2;
			}
			// 【boss 在场先打 boss】。以前小怪优先,克苏鲁之眼召出 8 只仆从之后
			// Combat 全程在戳小眼球,本体只靠 Dodge 那一路输出,实测 1400 血磨两分钟
			if (BossOnField())
			{
				int b = Pick(p, true, out cx, out cy, out dist);
				if (b >= 0) return b;
				// 刚才打的那块只是闭眼(月总):接着锁它,别掉到小怪再"收手"(见 BossGrace)
				int g = BossGrace(p, out cx, out cy, out dist);
				if (g >= 0) return g;
				// 月总在场、部位都打不动/看不见:召唤师不去抽月蛭凝块这类小怪(鞭子一抽仆从就跟着改打它),只打贴身有伤害的
				if (BossLockOn && MoonLordUp() && WhipFighter(p))
				{
					int t = PickCloseThreat(p, out cx, out cy, out dist);
					if (t < 0 && Main.GameUpdateCount - _mlHoldLogAt > 600) { _mlHoldLogAt = Main.GameUpdateCount; DiagLog.Write("[combat] 月总的部位这一下都打不动/看不见:拿鞭子不去抽月蛭凝块这类小怪,等部位睁眼(仆从/哨兵照打;10 秒最多记一行)"); }
					return t;
				}
			}
			// 平时:小怪那一轮先挑,一只都没有再看 boss 那一轮
			int minor = Pick(p, false, out cx, out cy, out dist);
			if (minor >= 0) return minor;
			return Pick(p, true, out cx, out cy, out dist);
		}

		// 机械骷髅王手臂的先后(wiki 攻略):激光(血少、最难躲)> 钳(攻击性强)> 锯(可预测)> 炮。
		// 炮原来不打(攻略说可以忽略);11-07 主播要"先打手",炮也算进来排最后。不在这张表里 = -1
		static int PrimeArmRank(int type) => type switch
		{
			Terraria.ID.NPCID.PrimeLaser => 0,
			Terraria.ID.NPCID.PrimeVice => 1,
			Terraria.ID.NPCID.PrimeSaw => 2,
			Terraria.ID.NPCID.PrimeCannon => 3,
			// 【骷髅王先打手】(11-17 主播:"人物需要先打手,再打头,不然头部会有高额减伤")。原版专家 aiStyle 11(IL 核对):
			// 每只手活着头 +25 防御(两只手都在 = 60 防),迷你鲨/木箭打头几乎是 1 血。手不是 boss 标志,
			// 以前走"boss 在场先打 boss"那条,头看得见就一直打头(联机测试基线第一只手 85 秒才死)。跟机械骷髅王手臂同一套挑法
			Terraria.ID.NPCID.SkeletronHand => 4,
			_ => -1,
		};

		// 【先打手】(主播 11-07):看得见的手臂里,射程内(横格+竖格 ≤ AttackCells−5)的先按排位挑,同排位挑近的;
		// 射程内一只都没有,再挑射程外看得见的(还是按排位)。只有手臂都看不见了才轮到头 ——
		// 原来只认射程内的,手臂稍远一点就退回去打头(第十一场手臂都在时有 11 秒在打头)。
		// 手臂开火走 BossFire,打 boss 部位不卡射程,选上了打得了。没有 = -1
		static int PickPrimeArm(Player p, out int cx, out int cy, out int dist)
		{
			cx = cy = dist = 0;
			int pick = -1, pickRank = int.MaxValue;
			bool pickFar = true;
			float pickGap = float.MaxValue;
			for (int slot = 0; slot < Main.maxNPCs; slot++)
			{
				NPC arm = Main.npc[slot];
				int rank = arm == null ? -1 : PrimeArmRank(arm.type);
				if (rank < 0 || !Hostile(arm) || arm.dontTakeDamage || !InView(p, arm) || !CanSeeTarget(p, arm)) continue;
				int cells = CellGap(p, arm, out int ax, out int ay);
				bool far = cells > AttackCells - 5;
				// 当前目标让 StickNearCells 格,免得两只差不多远时来回换
				float gap = Microsoft.Xna.Framework.Vector2.Distance(p.Center, arm.Center) / 16f - (slot == _target ? StickNearCells : 0f);
				// 先比"在不在射程里"(在的赢),再比排位(小的赢),最后比远近
				bool better = far != pickFar ? !far : rank != pickRank ? rank < pickRank : !(gap >= pickGap);
				if (!better) continue;
				(pick, pickRank, pickFar, pickGap) = (slot, rank, far, gap);
				(cx, cy, dist) = (ax, ay, cells);
			}
			return pick;
		}

		// 会射弹、要先清掉的 boss 小兵:毁灭者的探测怪;12-01 加暗黑法师(主播:"骷髅王二阶段我希望能先把小怪打死")。
		// 战斗录像:传奇骷髅王两只手一死(66~75 秒)就出暗黑法师,场上最多同时 6 只,水球每场打人 5~28 下,
		// 以前 boss 在场只打 boss,它们一直活着。/combat_tune {"boss_adds":false} 关(回到只清探测怪)
		public static bool BossAddsFirst = true;
		static bool ShooterMinion(int type) => type == NPCID.Probe || type == NPCID.DarkCaster && BossAddsFirst;

		// 看得见、射程内最近的那只(当前目标有粘性,别每帧换)。没有 = -1
		static int PickShooterMinion(Player p, out int cx, out int cy, out int dist)
		{
			cx = cy = dist = 0;
			int pick = -1;
			float pickGap = float.MaxValue;
			for (int slot = 0; slot < Main.maxNPCs; slot++)
			{
				NPC add = Main.npc[slot];
				if (!Hostile(add) || add.dontTakeDamage || !ShooterMinion(add.type)) continue;
				// 射程用开火那一步同一把尺子(横格 + 竖格,再留 5 格)。11-07 第五场按直线 45 格选,斜着的探测怪横加竖超过 45,
				// 选上了却报"目标太远"不开火,毁灭者在旁边也没人打,秒伤掉一半
				int cells = CellGap(p, add, out int ax, out int ay);
				if (cells > AttackCells - 5 || !InView(p, add) || !CanSeeTarget(p, add)) continue;
				float gap = Microsoft.Xna.Framework.Vector2.Distance(p.Center, add.Center) / 16f - (slot == _target ? StickNearCells : 0f);
				if (gap >= pickGap) continue;
				(pick, pickGap, cx, cy, dist) = (slot, gap, ax, ay, cells);
			}
			return pick;
		}

		static bool GolemFist(int type) => type is Terraria.ID.NPCID.GolemFistLeft or Terraria.ID.NPCID.GolemFistRight;

		// 石巨人附着头和拳头都用 BossFire。攻击优先级单独比较，走位的部件归类照旧。
		static bool BossAttackTarget(NPC npc) => npc.boss || DestroyerSegment(npc.type)
			|| npc.type == Terraria.ID.NPCID.GolemHead || GolemFist(npc.type);

		// bossPass=false 只看小怪(有射程限制);true 只看 boss(不限射程,它会飞远再冲回来)
		static int Pick(Player p, bool bossPass, out int cx, out int cy, out int dist)
		{
			cx = cy = dist = 0;
			int pick = -1;
			float pickScore = float.MinValue;
			bool pickFist = false;   // 挑中的是不是看得见的石巨人拳头(拳头那一档排在前面)
			// 先打魔焰眼
			// 考虑到机甲混战。
			// 魔焰眼被挡住时，仍可攻击露在视线内的激光眼。
			// 【魔焰眼在画面里才锁】(11-13 联机打双子:双子各追一个人,魔焰眼追着大肥鱼跑到 73 格外,出了画面上限,
			// Claude 还锁着它 → 一直不开火,身边的激光眼也不打。主播:"双子魔眼各看一个人,但是算法是优先打魔焰")
			// 【拿鞭子的不锁够不着的魔焰眼】(11-26 联机测:Nek 拉着双子跑,魔焰眼在 64~72 格外,鱼站在激光眼旁边却一直对着魔焰眼,鞭子"哪把都打不到",
			// 只能换爬藤法杖)。召唤师手上是鞭子、魔焰眼在鞭子射程外、激光眼在射程里:先抽激光眼(见 EngageBand.SkipTwinLock)
			// 【双子集火一只】(12-05 #10:激光眼 57655、魔焰眼 55542 血被打得一样平,两只都没早进二阶段)。
			// 以前只锁魔焰眼、它一出画面就打激光眼,两边各打一半。现在 TwinFocus 默认魔焰眼(主播 11-13 定的、弹幕也这么说),
			// 但激光眼血量比例低 10% 以上就改集火激光眼(滞后,不来回换):退而打另一只的那些伤害会让它变成集火目标,两只不再被打平
			int twinFocus = NPCID.Spazmatism;
			bool twinLock = false;
			if (bossPass)
			{
				twinFocus = TwinFocus();
				twinLock = VisibleType(p, twinFocus, inView: true) && OnlyTwins() && !EngageBand.SkipTwinLock(p, twinFocus);
			}
			// 下面几样每帧只问一次(顺序别动:Usable 里可能顺手喝魔力药)
			bool melee = WeaponRotation.HasMelee(p);
			bool wallShot = WallWeapon(p) >= 0;
			float hiddenReach = wallShot ? HiddenReachCells(p) : 0f;
			int reachCells = ReachCells(p);
			// 贴身(CloseGuardCells 格内)那一份单独记
			int near = -1, nx = 0, ny = 0, nd = 0;
			float nearScore = float.MinValue;
			_candN = 0;
			// boss 那一轮的粘性按 boss 那条路自己记的目标算(_target 在 BossFire 那条路上是 -1,见 BossLockOn);体节类照旧不粘
			int stick = _target;
			if (bossPass && BossLockOn)
			{
				int s = BossStick;
				stick = s >= 0 && LockScope(Main.npc[s]) ? s : -1;
			}
			bool curOk = false, curFist = false, curSeen = false, pickSeen = false;
			int curX = 0, curY = 0, curD = 0;
			// boss 在场时召唤师不抽没伤害的小怪(月蛭凝块 401、教徒分身 440 这类,damage=0):鞭子一抽,仆从就跟着改打它
			bool whipHarmless = !bossPass && BossLockOn && BossOnField() && WhipFighter(p);
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				NPC foe = Main.npc[i];
				// 这一轮只看一类:boss(含毁灭者体节、石巨人头和拳头)或者小怪。毁灭者只有头带 boss 标志,身子要是算小怪就被射程滤掉了
				if (!Hostile(foe) || BossAttackTarget(foe) != bossPass) continue;
				// 直接跳过的:毁灭者的头(打最近的体节就行)、双子锁定时的另一只、世纪之花触手钩子、打不动的(海盗船船身、
				// 无敌阶段的部件,以前对着它一直开枪)、教徒仪式里的分身(打了就放幻影龙,见 RitualClone)、
				// 召唤师 boss 战里没伤害的小怪、画面外的(含 boss 和部件,见 InView)
				bool skip = foe.type == NPCID.TheDestroyer || twinLock && foe.type != twinFocus || DodgeOnlyPart(foe.type)
					|| foe.dontTakeDamage || BossLockOn && RitualClone(foe)
					|| whipHarmless && foe.damage <= 0 && !BossPart(foe.type) || !InView(p, foe);
				if (skip) continue;
				int d = CellGap(p, foe, out int fx, out int fy);
				bool fist = GolemFist(foe.type), part = BossPart(foe.type);
				// 石巨人拳头和小怪按射程筛(boss 部件不限射程);先拿便宜的射程筛掉远的,再跑视线
				if (d > reachCells && (fist || !bossPass && !part)) continue;
				bool seen = CanSeeTarget(p, foe);
				// 普通射程外(只有狙击够得着)的必须看得见
				if (!seen && !bossPass && !part && d > ThreatScan.RangeCells) continue;
				// 看不见的只在两种情况下算:近战贴身(挥砍不判墙:钻地的虫子、台阶下面的怪),或者穿墙武器隔墙够得着
				// (11-07 主播:星怒只补伤害,别在地下一直隔着土打;隔墙只打 StarfuryCells 格内)。看不见的还排在看得见的后面(HiddenPenalty)
				float gapCells = Microsoft.Xna.Framework.Vector2.Distance(p.Center, foe.Center) / 16f;
				bool closeMelee = !seen && melee && d <= HiddenMeleeCells;
				if (!seen && !closeMelee && !(wallShot && gapCells <= hiddenReach)) continue;
				float score;
				if (bossPass)
					// boss 之间比远近,当前那块让 StickCells 格;事件分照加
					score = -d + (i == stick ? StickCells : 0) + EventValue.BonusCells(foe);
				else
				{
					// 小怪先清血少的(11-18 主播):剩余血量折成格扣分(HpCost),距离按 LowHpDistWeight 折半(Combat 不追怪,只在打得到的里挑)。
					// 事件大怪(冰雪女王、圣诞坦克、南瓜王……)不扣血量分:几万血扣 80~100 格,事件加分封顶 45,会永远排在小怪后面
					// (11-20 BUGS 9 霜月一只没打),见 HuntMode.EventBoss。LowHpFirst 关掉 = 11-07 那版纯按距离。
					// 事件高分怪(按原版进度分,见 EventValue)、特殊怪、导弹附近的另外加分
					float baseScore = LowHpFirst
						? -gapCells * LowHpDistWeight - (HuntMode.EventFirst && HuntMode.EventBoss(foe) ? 0f : HpCost(foe)) + (i == _target ? LowHpStickCells : 0f)
						: -gapCells + (i == _target ? StickNearCells : 0f);
					score = baseScore + EventValue.BonusCells(foe) + (SpecialFoe(foe) ? SpecialBonusCells : 0f) + GuidedShot.NearMissileBonus(p, foe);
				}
				if (!seen) score -= HiddenPenalty;
				bool guard = (seen || closeMelee) && gapCells <= CloseGuardCells;
				if (!bossPass)
				{
					// 贴身的另记一份,有就先打它;贴身的里面也先打血少的(LowHpFirst 关掉时按距离)
					float ns = LowHpFirst ? score : -gapCells;
					if (guard && (near < 0 || ns > nearScore)) (near, nearScore, nx, ny, nd) = (i, ns, fx, fy, d);
					AddCandidate(i, score, guard, fx, fy, d);
				}
				// 主播 11-10:看得见的石巨人拳头那一档先清,同一档里比分
				bool visibleFist = fist && seen;
				if (bossPass && i == stick) { curOk = true; curFist = visibleFist; curSeen = seen; curX = fx; curY = fy; curD = d; }
				bool better = visibleFist != pickFist ? visibleFist : !(score <= pickScore);
				if (!better) continue;
				(pick, pickScore, pickFist, pickSeen) = (i, score, visibleFist, seen);
				(cx, cy, dist) = (fx, fy, d);
			}
			// 【换 boss 目标滞后】当前那块还能打(这一轮挑得上)、挑出来的是另一块:那一块要连着 BossSwitchHoldTicks 帧都更好才换。
			// 两块不在同一档(石巨人看得见的拳头先打;当前那块隔墙看不见、新的看得见)、当前那块不在锁定范围(LockScope)就照原来立刻换
			if (bossPass && BossLockOn && pick >= 0 && stick >= 0)
			{
				bool sameTier = curOk && curFist == pickFist && curSeen == pickSeen;
				if (pick == stick || !sameTier || !LockScope(Main.npc[pick])) _bossChallenger = -1;
				else
				{
					uint now = Main.GameUpdateCount;
					if (_bossChallenger != pick) (_bossChallenger, _bossChallengerSince) = (pick, now);
					// 挑战者还没连着赢够 BossSwitchHoldTicks 帧:接着打当前那块
					if (now - _bossChallengerSince < BossSwitchHoldTicks) { (cx, cy, dist) = (curX, curY, curD); return stick; }
				}
			}
			// 【打得到的先打】(11-18 主播:"打小怪的意愿不高")。以前挑出来的那只要是哪把都打不到(近战够不着、回旋镖在飞、
			// 弹道被斜坡挡),这一帧就整个不出手,旁边打得到的怪也不打 —— 第四天直播鱼 9.8 万行"不挥"里 95% 是这个。
			// 现在按"贴身的先、再按分"排好,前 HittableTries 只里第一只这一下有武器打得到的就打它;都打不到再按原来的挑
			if (!bossPass && HittableFirst && _candN > 1)
			{
				int h = PickHittable(p, near >= 0, out int hx, out int hy, out int hd);
				if (h >= 0) { cx = hx; cy = hy; dist = hd; return h; }
			}
			// 【贴身的先打】(11-07 主播:距离太近还是要打近处的怪,防止被近战打中)。事件加分只在身边没有怪时起作用
			if (near >= 0) { (cx, cy, dist) = (nx, ny, nd); return near; }
			return pick;
		}

		// 剩余血量折成多少格的扣分:10·log2(1 + 血/50)。史莱姆 14 血 ≈ 3.6、僵尸 45 ≈ 9、骷髅 70 ≈ 12.6、
		// 200 血的甲虫 ≈ 23、1000 血 ≈ 44。距离按半格算:30 格外 45 血的(9+15)比 5 格内 200 血的(23+2.5)先打
		public static bool LowHpFirst = true;     // /combat_tune {"lowhp":false} 回到纯按距离
		public static bool HittableFirst = true;  // /combat_tune {"hittable":false} 回到"挑出来的打不到就不出手"
		const float LowHpDistWeight = 0.5f, LowHpStickCells = 3f, HpCostScale = 10f, HpCostRef = 50f;
		const int HittableTries = 5;
		static float HpCost(NPC n) => HpCostScale * System.MathF.Log2(1f + System.Math.Max(0, n.realLife >= 0 && n.realLife < Main.maxNPCs && Main.npc[n.realLife].active ? Main.npc[n.realLife].life : n.life) / HpCostRef);

		static readonly int[] _candI = new int[Main.maxNPCs], _candX = new int[Main.maxNPCs], _candY = new int[Main.maxNPCs], _candD = new int[Main.maxNPCs];
		static readonly float[] _candS = new float[Main.maxNPCs];
		static readonly bool[] _candNear = new bool[Main.maxNPCs];
		static readonly int[] _candO = new int[Main.maxNPCs];
		// 日志用:这一轮小怪候选按分排前 3 只(名字 血 距离 分),看"先清残血"有没有按规则挑
		static string CandNote()
		{
			if (_candN <= 1) return "";
			var idx = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Range(0, _candN));
			idx.Sort((a, b) => _candS[b].CompareTo(_candS[a]));
			var sb = new System.Text.StringBuilder(" 候选:");
			for (int k = 0; k < idx.Count && k < 3; k++)
			{
				var n = Main.npc[_candO[idx[k]]];
				sb.Append($" {n.TypeName}(血{n.life} {_candD[idx[k]]}格 分{_candS[idx[k]]:0})");
			}
			return sb.ToString();
		}
		static int _candN;
		static void AddCandidate(int i, float sc, bool near, int x, int y, int d)
		{
			if (_candN >= _candI.Length) return;
			_candI[_candN] = i; _candO[_candN] = i; _candS[_candN] = sc; _candNear[_candN] = near; _candX[_candN] = x; _candY[_candN] = y; _candD[_candN] = d; _candN++;
		}
		static int _skipLogAt = -1; static uint _skipLogTick;
		static int PickHittable(Player p, bool nearFirst, out int cx, out int cy, out int dist)
		{
			cx = cy = dist = 0;
			// 挥到一半:原目标还在候选里就不换(切不了格,换目标只会空挥)
			if (p.itemAnimation > 0 && _target >= 0)
				for (int k = 0; k < _candN; k++) if (_candI[k] == _target) { cx = _candX[k]; cy = _candY[k]; dist = _candD[k]; return _target; }
			int first = -1;
			for (int tries = 0; tries < HittableTries; tries++)
			{
				int bk = -1;
				for (int k = 0; k < _candN; k++)
				{
					if (_candI[k] < 0) continue;
					if (bk < 0) { bk = k; continue; }
					bool better = nearFirst && _candNear[k] != _candNear[bk] ? _candNear[k] : _candS[k] > _candS[bk];
					if (better) bk = k;
				}
				if (bk < 0) break;
				int i = _candI[bk];
				_candI[bk] = -1;
				if (first < 0) first = i;
				if (WeaponRotation.Pick(p, Main.npc[i]) < 0) continue;
				if (i != first && (_skipLogAt != first || Main.GameUpdateCount - _skipLogTick > 300))
				{
					_skipLogAt = first; _skipLogTick = Main.GameUpdateCount;
					DiagLog.Write($"[combat] 选目标:{Main.npc[first].TypeName}(血{Main.npc[first].life})这一下打不到,先打 {Main.npc[i].TypeName}(血{Main.npc[i].life})");
				}
				cx = _candX[bk]; cy = _candY[bk]; dist = _candD[bk];
				return i;
			}
			return -1;
		}

		// 这么近(格,中心距离)的小怪先打,不管事件分
		const float CloseGuardCells = 6f;
		// 特殊怪(SpecialFoe)选目标加这么多格:20 格外的冰雪巨人也排在身边 6 格外的小怪前面;贴身的照旧先打
		const float SpecialBonusCells = 20f;
		// 星怒(穿墙武器)隔墙打的距离(格,中心直线距离),小怪和 boss 一样(11-07 主播:设成 10)
		public const float StarfuryCells = 10f;
		// 看不见的排在看得见的后面
		const float HiddenPenalty = 1000f;

		// 只检查中心连线，不绕过遮挡找攻击角度。穿墙武器另算，见 ThroughWallWeapons。
		// 背景墙、液体、树、平台以及已致动的方块沿用原版的非阻挡语义。
		public static bool CanSeeTarget(Player p, NPC npc)
			=> p != null && p.active && !p.dead && npc != null && npc.active
			   && Terraria.Collision.CanHitLine(p.Center, 1, 1, npc.Center, 1, 1);

		// inView:还要在画面上限框里(联机 boss 66×76,见 InView)
		static bool VisibleType(Player p, int type, bool inView = false)
			=> FirstNpc(n => n.type == type && Hostile(n) && CanSeeTarget(p, n) && (!inView || InView(p, n))) >= 0;

		// 视线：玩家中心 → 怪中心中间有没有实心方块。用原版 Collision.CanHitLine（怪物 AI 判视线用的就是它）：
		// 按格走直线，不会像 8px 采样那样从方块角上漏过去，也比逐点采样省。
		// 平台(tileSolidTop)、通电后的方块不挡；半砖和斜坡【算挡】—— 箭和子弹会撞在它们的实心部分上，
		// 宁可少打一枪，也别对着一面斜坡墙空射
		public static bool ClearShot(Player p, NPC npc)
			=> Terraria.Collision.CanHitLine(p.position, p.width, p.height, npc.position, npc.width, npc.height);

		// 这把武器打出去会不会被墙挡。近战（noMelee=false）挥砍原版不判墙，不需要视线；
		// 用弹药的（弓/枪）一律需要；其余看它射出的弹幕会不会撞方块（矛、恶魔镰刀这类 tileCollide=false 的穿墙）
		public static bool NeedsSight(Item it)
		{
			if (it == null || it.IsAir || !it.noMelee || ThroughWall(it)) return false;
			if (it.useAmmo > 0) return true;
			if (it.type == Terraria.ID.ItemID.DemonScythe) return true;   // 12-01:镰刀弹幕不撞墙,但按主播要求只打看得见的(见 ScytheThroughWall)
			if (it.shoot <= 0) return false;
			return !Terraria.ID.ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var proj) || proj.tileCollide;
		}

		// 场上有没有这种(活着的)怪
		public static bool Alive(int type) => FirstNpc(n => n.active && n.type == type) >= 0;

		// 场上的 boss 是不是只有双子这一场。别的机械王在场时不能再锁魔焰眼
		// 【毁灭者的身体和尾巴没有 boss 标志】,漏掉就等于没看见它在场
		// 双子集火哪只(见 Pick 里 twinLock):默认魔焰眼;另一只血量比例低 TwinSwitchGap 以上就换过去。场上没双子时复位
		const float TwinSwitchGap = 0.10f;
		static int _twinFocus = Terraria.ID.NPCID.Spazmatism;
		public static int TwinFocus()
		{
			// 两只各取格号最大的那个活着的(和原来逐格覆盖一样)
			NPC spaz = null, reti = null;
			foreach (NPC eye in new System.ReadOnlySpan<NPC>(Main.npc, 0, Main.maxNPCs))
			{
				if (eye is not { active: true } || eye.life <= 0) continue;
				switch (eye.type)
				{
					case NPCID.Spazmatism: spaz = eye; break;
					case NPCID.Retinazer: reti = eye; break;
				}
			}
			if (spaz == null && reti == null) { _twinFocus = Terraria.ID.NPCID.Spazmatism; return _twinFocus; }
			if (spaz == null) return Terraria.ID.NPCID.Retinazer;
			if (reti == null) return Terraria.ID.NPCID.Spazmatism;
			float fs = spaz.life / (float)System.Math.Max(1, spaz.lifeMax), fr = reti.life / (float)System.Math.Max(1, reti.lifeMax);
			int was = _twinFocus;
			if (_twinFocus == Terraria.ID.NPCID.Spazmatism && fr < fs - TwinSwitchGap) _twinFocus = Terraria.ID.NPCID.Retinazer;
			else if (_twinFocus == Terraria.ID.NPCID.Retinazer && fs < fr - TwinSwitchGap) _twinFocus = Terraria.ID.NPCID.Spazmatism;
			if (was != _twinFocus)
				DiagLog.Write($"[combat] 双子集火换成{(_twinFocus == Terraria.ID.NPCID.Spazmatism ? "魔焰眼" : "激光眼")}:魔焰眼 {spaz.life}/{spaz.lifeMax}({fs:P0}) 激光眼 {reti.life}/{reti.lifeMax}({fr:P0})");
			return _twinFocus;
		}

		// 只要在场就不算"只有双子"的:毁灭者三段(身子尾巴不带 boss 标志,得按种类认)和机械骷髅王
		static readonly HashSet<int> OtherMechs = new() { NPCID.TheDestroyer, NPCID.TheDestroyerBody, NPCID.TheDestroyerTail, NPCID.SkeletronPrime };

		// 敌对的里面没有别的机械王、也没有双子以外的 boss
		static bool OnlyTwins() => FirstNpc(n => n.active && !n.friendly
			&& (OtherMechs.Contains(n.type) || n.boss && n.type is not (NPCID.Spazmatism or NPCID.Retinazer))) < 0;

		// 【按伤害 + 能不能打到选，不再固定 0/1 号位】
		// 2026-10-29：用户报「有星怒和铜短剑时用了前面的短剑，打不到人」。旧逻辑写死 slot 0，
		// 星怒在别的位置就永远轮不到。现在扫热键栏按伤害取最大，远距离再给"有弹道"的加权。
		public static int WeaponSlot(Player p, bool atBoss, int distCells = 0) => BestWeapon(p, 0, 10, distCells);

		static int BestWeapon(Player p, int from, int to, int distCells)
		{
			int best = -1, bestScore = int.MinValue;
			for (int i = from; i < to; i++)
			{
				if (!Usable(p, i) || DebuffWeapon.Applies(p.inventory[i])) continue;   // 黄金雨只用来挂 debuff,见 DebuffWeapon
				var it = p.inventory[i];
				int score = it.damage;
				// 枪/弓/星怒（掉星星）都算。短剑也有 shoot，那是捅出去的刺，够不到远处
				bool hasShot = it.shoot > 0 && it.useStyle != Terraria.ID.ItemUseStyleID.Rapier;
				if (distCells > 6) score += hasShot ? 60 : -40;
				if (score > bestScore) { bestScore = score; best = i; }
			}
			return best;
		}

		// 从背包换一把上来。武器不管是怎么进的背包，都不能让人站着挨打
		// （1101_024114：铜短剑在背包 40 号，之后 3555 帧一下没挥，下一局开局也打不了）
		static int FetchWeapon(Player p, int distCells)
		{
			int bag = BestWeapon(p, 10, 50, distCells);
			if (bag < 0) return -1;
			int hotbar = PlaceAction.FreeHotbarSlot(p, p.inventory[bag]);
			DiagLog.Write($"[combat] 把背包 {bag} 号的 {p.inventory[bag].Name} 换到热键 {hotbar}");
			InventorySwap.SwapSlots(bag, hotbar);
			return hotbar;
		}

		static int Strongest(Player p, int from, int to)
		{
			int best = -1;
			for (int i = from; i < to; i++)
				if (Usable(p, i)) best = System.Math.Max(best, p.inventory[i].damage);
			return best;
		}

		// 热键栏没武器，或者背包里有更强的，就换上来。新做的武器常落在背包格，
		// 不换上来就等于没做（1101 Deepseek 合出银阔剑，手里还是铜短剑）。按伤害比，不看距离，不然远近切换时来回换
		static void KeepBestInHotbar(Player p, int distCells)
		{
			if (WeaponPriority.KeepInHotbar(p, combat: true)) return;   // 设了职业就按主播的武器优先表换(11-19,WeaponPriority.cs)
			if (Strongest(p, 0, 10) < 0) FetchWeapon(p, distCells);
			else if (Strongest(p, 10, 50) > Strongest(p, 0, 10)) FetchWeapon(p, 0);
			else FetchBeeBow(p);
		}

		// 蜂膝弓比熔火之怒优先(11-17 主播),但伤害低,按伤害比永远换不上来:热键栏只有熔火之怒、蜂膝弓在背包里就换上来
		static uint _beeFetchTick;
		static void FetchBeeBow(Player p)
		{
			// 10 秒最多换一次:热键栏满时它顶的是杂物格,别的活(铺平台、放绳)又会把东西换进那一格,别来回抢
			if (_beeFetchTick != 0 && Main.GameUpdateCount - _beeFetchTick < 600) return;
			int bee = -1; bool fury = false;
			for (int i = 0; i < 50; i++)
			{
				int t = p.inventory[i]?.type ?? 0;
				if (i < 10 && t == Terraria.ID.ItemID.BeesKnees) return;
				if (i < 10 && t == Terraria.ID.ItemID.MoltenFury) fury = true;
				if (i >= 10 && t == Terraria.ID.ItemID.BeesKnees && bee < 0) bee = i;
			}
			if (!fury || bee < 0 || !Usable(p, bee)) return;
			_beeFetchTick = Main.GameUpdateCount;
			int hotbar = PlaceAction.FreeHotbarSlot(p, p.inventory[bee]);
			DiagLog.Write($"[combat] 蜂膝弓优先:把背包 {bee} 号的蜂膝弓换到热键 {hotbar}");
			InventorySwap.SwapSlots(bee, hotbar);
		}

		// 打小怪时 WeaponSlot 会挑的那把是不是近战；是的话返回"两个矩形之间最多隔多少 px 还挥得到"，不是返回 0。
		// Dodge 拿它定贴身距离（DodgePlanner.MeleeReachPx / Rule 的距离带）。
		//   挥砍（noMelee=false）：刀身从肩部伸出去，按贴图宽 × 缩放的八成算，最少 12px
		//   短剑（1.4 起是弹幕，aiStyle 161）：戳出去大约一格
		//   其余（弓枪法杖、矛、悠悠球）：不是贴身武器，0
		//   星怒这类挥一下打出东西的剑也是 0：站远了照样打得到。按近战算的话，走位规划会把怪当成
		//   “该贴上去”的目标，不躲它、还不让往上跳。夜之刃这种 shootsEveryUse 的只是刀光，还是近战
		public static bool RangedGate = true;   // /combat_tune {"rangedgate":false} 关,对比用

		public static float MeleeReachPx(Player p, int distCells)
		{
			// 远程每帧伤害不比近战差(玛瑙爆破枪实测一枪好几颗)就不往怪身上贴:贴过去只会挨打,站远了照样打得到,
			// 也不用禁止往上跳(11-07 主播:减少入侵里挨打)
			if (RangedGate && WeaponRotation.RangedBeatsMelee(p)) return 0f;
			int slot = WeaponSlot(p, false, distCells);
			if (slot < 0) return 0f;
			var it = p.inventory[slot];
			if (!it.noMelee && it.shoot > 0 && !it.shootsEveryUse) return 0f;
			if (!it.noMelee) return SwingReachPx(it);
			if (it.shoot > 0 && Terraria.ID.ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var proj)
				&& proj.aiStyle == 161) return 16f;
			return 0f;
		}

		// it.width 是掉在地上的碰撞箱,星怒只有十几,刀身长度要看贴图
		static readonly System.Collections.Generic.HashSet<int> _reachLogged = new();
		public static float SwingReachPx(Item it)
		{
			var art = Item.GetDrawHitbox(it.type, Main.LocalPlayer);
			float r = System.MathF.Max(12f, 0.8f * System.Math.Max(art.Width, art.Height) * it.scale);
			if (_reachLogged.Add(it.type)) DiagLog.Write($"[reach] {it.Name} 贴图{art.Width}x{art.Height} scale{it.scale:0.00} 刀长{r:0}px useStyle{it.useStyle} noMelee={it.noMelee}");
			return r;
		}

		// 召唤杖、哨兵杖不当武器挑(它们由 SummonUse 单独管,见 MinionTurn 和哨兵那段)
		public static bool Usable(Player p, int i) => !SummonUse.IsSummonTool(p.inventory[i]) && UsableAny(p, i);

		public static bool UsableAny(Player p, int i)
		{
			Item it = p.inventory[i];
			if (it is not { IsAir: false } || it.damage <= 0 || it.useStyle == 0) return false;
			// 镐斧锤不算武器;带斧力的斧头回旋镖这类例外(11-22,Port145Weapons.ToolWeapon)
			bool tool = it.pick != 0 || it.axe != 0 || it.hammer != 0;
			if (tool && !Port145Weapons.ToolWeapon(it.type)) return false;
			// 远程要装得上弹药:以前只看伤害,没子弹的三发猎枪一直被选中,对着 boss 干挥,dps 0
			if (it.useAmmo > 0 && !p.PickAmmo(it, out _, out _, out _, out _, out _, true)) return false;
			// 【法杖要查蓝】。和空枪一样,蓝不够时原版不出手,人举着法杖站着挨打
			if (it.mana > 0 && !ManaReady(p, it)) return false;
			return true;
		}

		// 打空过的法杖等蓝回到一半再用。回一点打一发的话,武器每秒来回换,挥到一半的剑也被打断
		static readonly System.Collections.Generic.HashSet<int> _outOfMana = new();

		static bool ManaReady(Player p, Item it)
		{
			bool drinkBoss = BossDrinkFight(p);
			bool mageBoss = drinkBoss && WeaponPriority.Active(p) && WeaponPriority.MyClass == "magic";
			if (!p.CheckMana(it, -1, false, true))
			{
				// 【法师打 boss 没蓝就喝魔力药】(11-23 大师第一天:克买了 15 瓶弱效魔力药,原版不戴魔力花不会自动喝,
				// 蓝一空就换木弓,还要等蓝回到一半才换回钻石法杖)。只喝纯魔力药(不喝带回血的恢复药,免得占回血药冷却)
				// 11-23 主播:"法师打 boss 没蓝就自动喝魔力药 设成所有角色生效" —— 不再限职业,打 boss 时谁的武器要蓝都喝
				if (!(drinkBoss && DrinkMana(p) && p.CheckMana(it, -1, false, true)))
				{
					// 1.4.5 魔力 V2(Port145):没蓝照样放,慢 2.5 倍,也比停火强(11-23 克在场地最上层蓝空了一直不打)
					if (Port145Compat.ManaV2) { JevariaCombat.PlanStats.Count("mana_v2_cast"); return true; }
					_outOfMana.Add(it.type); return false;
				}
			}
			// 法师打 boss 时不等回到一半:有蓝就打(本职业武器就是这一把,换来换去也比用弓强)
			if (_outOfMana.Contains(it.type) && p.statMana * 2 < p.statManaMax2 && !mageBoss) return false;
			_outOfMana.Remove(it.type);
			return true;
		}

		// 自动喝魔力药(/combat_tune {"mana_potion":false} 关)
		public static bool BossManaPotion = true;
		static uint _manaDrinkAt, _mageBossTick;
		// 魔力病剩这么多帧以下才喝下一瓶(60 = 剩 1 秒,伤害只 −5%)
		public static int ManaSickDrinkTicks = 60;
		static bool _mageBoss;

		static bool BossDrinkFight(Player p)
		{
			if (Main.GameUpdateCount != _mageBossTick)
			{
				_mageBossTick = Main.GameUpdateCount;
				_mageBoss = BossManaPotion && p != null && p.whoAmI == Main.myPlayer && BossOnField();
			}
			return _mageBoss;
		}

		static bool DrinkMana(Player p)
		{
			if (Main.GameUpdateCount < _manaDrinkAt) return false;
			_manaDrinkAt = Main.GameUpdateCount + 60;
			// 【不叠魔力病】(11-23 主协调:"连喝 5 瓶可能比等自然回蓝更亏")。原版(1.4.4 和 1.4.5 一样):每喝一瓶魔力病 +300 帧、封顶 600,
			// 魔法伤害 ×(1 − 0.25 × 剩余帧/300),叠满 −50%。魔力病还剩 ManaSickDrinkTicks 帧以上就不喝 ——
			// 1.4.5 魔力 V2 下没蓝照样放(慢 2.5 倍、不掉伤害),等这一瓶的病快过了再喝下一瓶,不会叠到 −25% 以上
			int sick = p.FindBuffIndex(Terraria.ID.BuffID.ManaSickness);
			if (sick >= 0 && p.buffTime[sick] > ManaSickDrinkTicks) { ManaSkip(p, $"魔力病还剩 {p.buffTime[sick] / 60f:0.0} 秒(剩 {ManaSickDrinkTicks / 60f:0.#} 秒以下才喝下一瓶,手动连喝会一直挂着)"); return false; }
			var pot = p.QuickMana_GetItemToUse();
			if (pot == null) { ManaSkip(p, "背包和虚空袋里没有魔力药"); return false; }
			if (pot.potion || pot.healLife > 0) { ManaSkip(p, $"原版先拿到的是 {pot.Name}(带回血/占药水病),不喝"); return false; }
			int before = p.statMana;
			string name = pot.Name;
			p.QuickMana();
			if (p.statMana <= before) return false;
			DiagLog.Write($"[combat] 打 boss 没蓝,喝 {name} 蓝 {before}→{p.statMana}/{p.statManaMax2}");
			JevariaCombat.PlanStats.Count("mana_drink");
			return true;
		}

		// 11-25 克 4:"蓝打到 0 也不喝"。日志里第三场肉山其实喝了 11 次,中间 38 秒没喝是手动循环喝药让魔力病一直挂着。
		// 打 boss 没蓝又没喝时把原因记一笔(5 秒最多一条),/combat 状态里 mana_skip 也能看到
		public static string LastManaSkip = "";
		static uint _manaSkipLogAt;
		static void ManaSkip(Player p, string why)
		{
			LastManaSkip = why;
			if (Main.GameUpdateCount - _manaSkipLogAt < 300) return;
			_manaSkipLogAt = Main.GameUpdateCount;
			DiagLog.Write($"[combat] 打 boss 没蓝({p.statMana}/{p.statManaMax2})但没喝:{why}");
		}

		static bool BossOnField() => FirstNpc(n => n.active && n.boss) >= 0;

		// Use 锁谁拿着都抢过来(放置那类早在前面就让过了):寻路砸网砸罐、挖矿都能重来,挨打不能等。
		// 抢到返回 true;evicted = 被挤掉的原持有者,本来就拿得到时是 null。BossFire 也走这里
		internal static bool SeizeUse(string owner, System.Func<bool> alive, out string evicted)
		{
			evicted = null;
			if (AxisLock.Take(owner, Ax.Use, alive)) return true;
			evicted = AxisLock.Held(Ax.Use);
			AxisLock.Release(evicted);
			return AxisLock.Take(owner, Ax.Use, alive);
		}

		// 这一帧战斗整个收手:打 boss 那条线也停
		static void StandDown(Player p) { BossFire.End(p); Release(); }

		public static void Tick()
		{
			AimTarget = null;
			if (!Enabled || !AgentPermissions.Attack) { StandDown(Main.LocalPlayer); return; }
			Player p = Main.LocalPlayer;
			if (p is not { active: true, dead: false } || Manual.On) { StandDown(p); return; }
			// 拜月教徒在窄洞里:先往开阔地/战斗平台撤(只编排寻路,开火照常往下走,见 CultistPull)
			CultistPull.Tick(p);
			// 回城举着镜子时不换手。换一次武器镜子就白举了,怪越多越回不去
			if (Recall.HoldsHand) { BossFire.End(p); Release(); Last = "recall, hold fire"; NoFire("在回城"); return; }
			if (SummonJob.HoldsHand) { BossFire.End(p); Release(); Last = "summon, hold fire"; NoFire("在用召唤物"); return; }
			if (Dd2Defense.HoldsHand) { BossFire.End(p); Release(); Last = "dd2 stand, hold fire"; NoFire("在右键水晶座"); return; }
			if (Clentaminate.HoldsHand) { BossFire.End(p); Release(); Last = "clentaminator, hold fire"; NoFire("在喷环境改造枪"); return; }
			if (WorldSwitch.HoldsHand) { BossFire.End(p); Release(); Last = "world mirror, hold fire"; NoFire("在举世界魔镜"); return; }
			// agent 用 /hold 拿上手的炸弹、药水、工具(11-15 大肥鱼:拿上就被换成迷你鲨)
			if (AgentHold.HoldsHand) { BossFire.End(p); Release(); Last = "agent hold, hold fire"; NoFire("手上是 /hold 拿的东西"); return; }
			// 饥荒世界站在黑处举着火把保命(11-29,DarkGuard):不换回武器,不然 2 秒后每秒扣 250
			if (DarkGuard.HoldsHand) { BossFire.End(p); Release(); Last = "dark, holding light"; NoFire("黑处举着光源"); return; }
			// agent 发的 /item_use 用水桶、瓶子、药水这类一次性东西(11-16 联机第三天 bug 9:周围有怪时自动战斗一直挥,
			// itemAnimation 永远 >0,item_use 一直等,snapped_wx=-1 卡在 running)。用完那一下(最多几秒)再打
			if (ItemUseCoordinator.HoldsHand) { BossFire.End(p); Release(); Last = "item_use, hold fire"; NoFire("在用 /item_use 的东西"); return; }
			// 12-02 鱼4/K12:/use_item 点名要用的东西(生命水晶、魔镜……)在等手/正举着,最多两三秒,让给它
			if (AutoConsume.AgentHoldsHand) { BossFire.End(p); Release(); Last = "use_item, hold fire"; NoFire("在用 /use_item 点名的东西"); return; }
			// 宠物存钱罐存取那几秒(11-19 联机第五天 克 bug 18:一挥武器小鲸鱼就放下、存钱罐关上)。血少于三分之一时 PetBank 自己放手
			if (PetBank.HoldsHand) { BossFire.End(p); Release(); Last = "pet bank, hold fire"; NoFire("在开宠物存钱罐"); return; }
			// 右键一格(祭坛)那几帧光标归 TileUse:11-10 晚第 11 场召石巨人时战斗把光标拉去打 62 格外的蜥蜴,右键没按在祭坛上
			if (TileUse.HoldsCursor) { BossFire.End(p); Release(); Last = "tile use, hold fire"; NoFire("在右键物块"); return; }
			// 没有召唤物:先用召唤杖召到上限(11-12 主播)。有没有怪都召,手被别的活占着就等
			if (MinionTurn(p)) return;

			int n = Worst(p, out int tcx, out int tcy, out int dist);
			if (n < 0) { Last = "no visible enemies"; StandDown(p); return; }
			NPC tn = Main.npc[n];

			// 打 boss 只走 BossFire 一条路(它自己选武器、瞄、按、松,见 BossFire.cs 顶上)。以前 Dodge 和这里各有一半,
			// 两套选武器、两套扣扳机,11:47 那场 70 秒只掉 2 血还分不清是哪半坏的。boss 在场时 Worst() 先挑本体/部件
			if (BossAttackTarget(tn) || BossPart(tn.type))
			{
				NoteBossTarget(p, tn);   // 记当前 boss 目标(粘性、闭眼宽限、换目标日志)
				BossMinuteNote();
				Release();   // 小怪那套的 Use 锁让给 BossFire
				KeepBestInHotbar(p, dist);   // BossFire 也只看热键栏
				if (BossFire.Tick(p, tn)) AimTarget = BossFire.Aim;
				Last = BossFire.Last;
				return;
			}
			BossFire.End(p);

			// 有目标就打,不再问 Jev"要不要停下赶路"(boss 战里它对探测器和手答了 36% 的 Ignore,武器就那么松着)。
			// boss 在场时连放置也打断,全程开火
			bool bossFight = BossOnField();
			_target = n;

			// 【远处目标不挥】2026-10-30 实测：40 格外的史莱姆也照挥，白占 Ax.Use ——
			// 于是 TerrariaBotMod 的 mine 变成"举着剑砍树"（gained 空、ok=false），
			// RecedingNav 挖不动挡路的墙，整局在"有怪就什么都干不了"里卡死。
			// 近战/弓箭在这个距离本来也打不到，直接放开 Use，留给挖掘和导航。
			// 守水晶时 Dd2Target 按直线距离挑、射程放到 Dd2Target.RangeCells(打得到打不到照样由 WeaponRotation 判)
			if (!InView(p, Main.npc[n]) || dist > (Dd2.Active && Dd2Target.LastPicked == n ? (int)Dd2Target.RangeCells : ReachCells(p)))
			{
				Last = "target too far(" + dist + "); release Use";
				NoFire("目标太远");
				Release();
				return;
			}

			if (!bossFight && WorkBusy && !JustHurt) { Last = "placing, hold fire"; NoFire("在放置"); Release(); return; }
			// 【手上有活时只为贴身的怪抢手】。远处的怪这一下本来也够不着,抢了只会让路挖不动,
			// 人站在墙前面等怪走(和上面 dist > 30 同一个坑)
			// 【挨打了就还手】(11-08 测试存档:建刷怪场放中线绳时,愤怒雨云怪飘在 10~13 格外往下砸雨,
			// 33 秒一发没打、挨了十来下 240 血,主播:"有个怪一直在打你,而你关了自动打怪")。远的怪不贴身也照打,只要 2 秒内挨过打
			string holder = AxisLock.Held(Ax.Use);
			// 12-04 #42:会穿墙的怪(幻灵、腐化者这类 noTileCollide)看得见、PhaseHandCells 格内也照打,不等它先打中人
			// (12-03 传奇砸海边祭坛:"不挥:手在干活,目标不贴身",幻灵一下 200 多,等挨了打再还手已经掉一半血)
			bool phaseClose = !tn.boss && tn.noTileCollide && tn.aiStyle != Terraria.ID.NPCAIStyleID.ManEater && dist <= PhaseHandCells && CanSeeTarget(p, tn);
			if (!bossFight && !JustHurt && !phaseClose && dist > HandCells
				&& (Nav.Game.NavRunner.NeedsHand || Harvest.NeedsHand || HandJobRunning || (holder.Length > 0 && holder != Owner)))
			{
				Last = "hand busy, target " + dist + " away";
				NoFire("手在干活,目标不贴身");
				Release();
				return;
			}
			if (BuildTurn(p, bossFight)) { Last = "arena build turn"; NoFire("建场地:轮到施工用手"); Release(); return; }
			// (不在这里清 _noFire:后面"哪把都打不到"每帧又记一行,一晚 6 万行。真开火时再清)

			// 【鼠标上拿着东西就先清掉】(11-26 P0-2:撒旦开打时买的弩车魔杖卡在鼠标上,held 一直是魔杖、选不了武器,第一段一下没打)
			if (CursorItem.Holding && p.itemAnimation == 0 && p.chest == -1 && !Main.InReforgeMenu)
				CursorItem.Clear(p, "战斗要出手");
			KeepBestInHotbar(p, dist);
			// 挥到一半不换手。目标在墙后时只有穿墙武器打得到,伤害再高的也换下来。
			// 看得见时每一下现挑,见 WeaponRotation
			// 看不见的怪:近战够得着就挥近战(挥砍原版不判墙),够不着才换穿墙武器。
			// 以前看不见一律换穿墙的星怒:"看得见"只看人和怪中心那条线,钻地的、站在台阶下面的、
			// 擦着方块角的怪都算看不见,贴身也用星怒不用永夜刃(11-06 主播)
			// 【每一下都按"这一下打不打得到"挑】(11-07 主播)。以前分两条路:看不见(人和怪中心连线被挡)一律换星怒,
			// 看得见才轮换,轮换挑不出就按伤害硬挑一把。穿墙飞的肉怪(诅咒锤、海盗诅咒这类)贴脸时中心常在墙里,
			// 还算"看不见",于是贴脸用星怒、跑远了也用星怒,直到出了隔墙距离或者死掉;硬挑那把又会对着墙开枪、够不着也挥。
			// 现在看不看得见都交给 WeaponRotation.Pick:枪弓要弹道通、近战要够得着且原版判打得到、星怒隔墙也算(按六成命中),
			// 在打得到的里挑每帧伤害最高的;一把都打不到就不出手,不浪费子弹、不空挥
			bool hidden = !CanSeeTarget(p, tn);
			// 寻路正在走要用手的边(挖、放、搭)时,墙后看不见的怪不抢手(11-09 主播:"隔墙的怪没必要打断寻路")。
			// 以前死神镰刀隔墙打,手被抢走,挖到一半的寻路原地等最多 5 秒。只是走路的边照样边走边打墙后的
			if (hidden && p.itemAnimation == 0 && Nav.Game.NavRunner.IsActive && !Nav.Game.NavRunner.FightPaused && Nav.Game.NavRunner.NeedsHand)
			{
				Last = "nav needs hand, target behind wall";
				if (_navHandSkip != n) { _navHandSkip = n; DiagLog.Write($"[combat] 不挥:导航要用手,墙后看不见的 {tn.TypeName} 不打"); }
				Release(); return;
			}
			// 看得见、身边哨兵没满:先放一个哨兵(11-12 主播),放完照常选。排在黄金雨前面:
			// 哨兵放一次一直打,黄金雨先挂的话小怪 1 秒就死完,哨兵永远轮不上(11-12 测试:3 只僵尸 1.1 秒打完没放)
			int debuff = -1;
			if (!hidden && p.itemAnimation == 0 && SummonUse.PickSentry(p, tn) is int sentry && sentry >= 0)
				debuff = sentry >= 10 ? PlaceAction.HomeSlot(sentry) : sentry;
			// 看得见、身上没灵液:先用黄金雨浇一下,挂上了再照常选(见 DebuffWeapon)
			if (debuff < 0 && !hidden && p.itemAnimation == 0) debuff = DebuffWeapon.Pick(p, tn);
			// 看得见、该放场地技能了:雨云/爬藤火墙轮流放一个(见 DebuffWeapon.PickField),放完照常选
			// 撒旦军队里飞的(飞龙、闪电虫、滑翔小妖魔、Betsy)不放云:飞得快,云留在原地白下雨,手先打它(11-20 主播#3/#4)
			if (debuff < 0 && !hidden && p.itemAnimation == 0 && !(Dd2.Active && Dd2Target.IsFlyer(tn))) debuff = DebuffWeapon.PickField(p, tn);
			int quick = p.itemAnimation > 0 || debuff >= 0 ? -1 : WeaponRotation.Pick(p, tn);
			// 11-30 手雷:按抛物线扔得到、炸不到自己、每帧伤害(算上爆炸框里的几只)比轮换挑出来的高才扔(见 Grenades)
			int nade = p.itemAnimation > 0 || debuff >= 0 ? -1 : Grenades.Pick(p, tn, quick, quick >= 0 ? WeaponRotation.LastRate : 0f);
			if (nade >= 0) quick = nade;
			int slot = p.itemAnimation > 0 ? p.selectedItem : debuff >= 0 ? debuff : quick;
			// 手上正挥着的不是武器(绳子、平台、镐这类,别的活在用):不当武器瞄,也不抢手,等它用完
			if (p.itemAnimation > 0 && !Usable(p, p.selectedItem) && !SummonUse.IsSummonTool(p.HeldItem)) { Last = "hand busy with a non-weapon"; NoFire($"手上在用 {p.HeldItem.Name},不是武器"); Release(); return; }
			_pickWhy = p.itemAnimation > 0 ? "挥到一半" : debuff >= 0 ? (SummonUse.IsSentryStaff(p.inventory[debuff]) ? "先放哨兵" : DebuffWeapon.IsFieldRod(p.inventory[debuff]) ? DebuffWeapon.FieldWhy : "先挂 debuff")
				: nade >= 0 ? Grenades.Last
				: $"这一下打得到里最划算的{(hidden ? "(看不见)" : "")}({WeaponRotation.LastNote})";
			if (slot < 0)
			{
				// 射击武器在等 itemTime(上一发还没走完):握着手等,不让给别人,下一帧接着挑
				if (p.itemTime > 0 && AxisLock.Has(Owner, Ax.Use)) { Last = "waiting itemTime"; return; }
				Last = "nothing lands";
				NoFire($"这一下哪把都打不到{(hidden ? "(看不见)" : "")}({WeaponRotation.ReachNote(p, tn)})");
				if (Main.GameUpdateCount - _explainAt >= 120) { _explainAt = Main.GameUpdateCount; DiagLog.Write($"[combat] 不挥明细 {tn.TypeName}: {WeaponRotation.Explain(p, tn)}"); }
				Release();
				return;
			}

			if (!SeizeUse(Owner, () => Enabled, out string evicted))
			{
				Last = "Use axis taken";
				DiagLog.Write($"[combat] 不挥:抢不到 Use {AxisLock.Dump()}");
				return;
			}
			if (evicted != null) DiagLog.Write($"[combat] 抢过 Use(原持有 {evicted})");
			// 建场地时打满一轮(不在挥到一半)就让手给施工
			if (BuildShare(p, bossFight) && ++_buildFight >= BuildFightFrames && p.itemAnimation == 0)
			{
				_buildTurn = 0; _buildFight = 0; _buildMark = Arena.Progress; _buildTurns++;
				if (_buildTurns <= 3 || _buildTurns % 20 == 0) DiagLog.Write($"[combat] 建场地:打了 {BuildFightFrames / 60f:0.#} 秒,手让给施工(第 {_buildTurns} 次)");
				Last = "arena build turn"; NoFire("建场地:轮到施工用手"); Release(); return;
			}

			// 自己按键,不走 ItemUseCoordinator:那套是给挖和放的,会把光标吸到附近的物块、按挖掘距离判够不着;
			// 武器只要"对着这个点一直挥",怪那格通常是空气
			if (slot >= 10) { Last = "weapon not in hotbar"; NoFire("武器不在热键栏"); return; }
			_noFire = "";
			Item weapon = p.inventory[slot];
			LogWeapon(p, slot, tn, _pickWhy);
			p.selectedItem = slot;
			Main.SmartCursorWanted_Mouse = false;
			var aim = AimFor(p, slot, tn);
			AimTarget = aim;
			// 走位这一帧在按钩爪:鼠标归钩爪,这一帧不瞄不挥(见 GameMovement.HookAimingNow)
			if (JevariaCombat.GameMovement.HookAimingNow) { Last = "hold swing this tick: hook aiming"; return; }
			Cursor.AimPx(aim.X, aim.Y);
			PullTrigger(p, weapon, tn);
			// 比的是上次写进日志的目标(_target 上面已经改成 n,拿它比永远相等)
			if (!_swinging || _loggedTarget != n)
			{
				(_swinging, _loggedTarget) = (true, n);
				string eventNote = EventValue.Of(tn) > 1f ? $" 事件分{EventValue.Of(tn):0}" : "";
				string candidates = BossAttackTarget(tn) ? "" : CandNote();
				DiagLog.Write($"[combat] 挥 {tn.TypeName}(怪血{tn.life}) ({tcx},{tcy}) {dist}格 血{p.statLife}/{p.statLifeMax} 用{weapon.Name}{(hidden ? " 看不见" : "")} {_pickWhy}{eventNote}{candidates}");
			}
			Last = $"hitting {tn.TypeName} at {dist}";
		}

		// 瞄哪儿,按优先次序:哨兵杖放哨兵的点 → 场地技能(刚挑中或正放着的那一下,放到一半被停也照原点放完)
		// → 手雷模拟出的抛物线(11-30)→ 跟鼠标走的导弹按导弹推提前量(11-26 彩虹魔杖)→ 会坠的弹幕按抛物线(黄金雨、箭)
		// → 直线提前量(UseLead 关掉就瞄中心)
		static Microsoft.Xna.Framework.Vector2 AimFor(Player p, int slot, NPC tn)
		{
			Item weapon = p.inventory[slot];
			if (SummonUse.IsSentryStaff(weapon)) return SummonUse.SentryAim;
			if (DebuffWeapon.AimsField(p, slot, out var fieldAim)) return fieldAim;
			return Grenades.Aim(p, slot, tn)
				?? GuidedShot.Aim(p, weapon, tn)
				?? Ballistics.Aim(p, weapon, tn)
				?? (UseLead ? Lead(p, tn, ShotSpeed(p, weapon)) : tn.Center);
		}

		// 按键。看 itemAnimation 不看 itemTime:itemTime 是整个使用周期(星怒要等星星落完),按它就成了挥一下等一轮
		static void PullTrigger(Player p, Item weapon, NPC tn)
		{
			if (p.itemAnimation == 0)
			{
				_channelTicks = 0;
				p.controlUseItem = true;
				DebuffWeapon.Fired(p, weapon, tn);
				if (SummonUse.IsSentryStaff(weapon)) SummonUse.SentryFired(p);
				return;
			}
			// 挥着的时候:
			//   跟鼠标走的法术(彩虹魔杖):导弹活着就一直按住,导弹没了才松一帧重放(见 GuidedShot.Hold)
			//   蓄力法杖(冰川之牙):蓄着就一直按,原版蓄满 60 帧自己出手;别定时松(缺魔时蓄满要 150 帧,中途松就是半蓄)
			//   持续开火的(星璇机枪):一直按住,每 ChannelRepickTicks 帧松一帧让轮换重挑;悠悠球松手就收回、重扔很慢,用 boss 那档的间隔
			bool hold;
			if (GuidedShot.IsGuided(weapon)) hold = GuidedShot.Hold(p, weapon);
			else if (Port145Weapons.ChargeShot(weapon.type)) hold = p.channel;
			else
			{
				int every = WeaponRotation.IsYoyo(weapon) ? BossFire.BossChannelRepickTicks : BossFire.ChannelRepickTicks;
				hold = WeaponRotation.Channel(weapon) && p.channel && ++_channelTicks % every != 0;
			}
			if (hold) p.controlUseItem = true;
		}

		// 召唤物补满这一帧占不占手。占了返回 true(这一帧不打怪)
		static bool MinionTurn(Player p)
		{
			int slot = SummonUse.PickMinion(p, out var aim);
			if (slot < 0) return false;
			// 手上挥着别的就等它挥完;手被别的活(挖、放、寻路、砍树)占着不抢,召唤物不急这一下
			if (p.itemAnimation > 0 && !SummonUse.IsMinionStaff(p.HeldItem)) return false;
			string holder = AxisLock.Held(Ax.Use);
			if (WorkBusy || Nav.Game.NavRunner.NeedsHand || Harvest.NeedsHand || HandJobRunning || (holder.Length > 0 && holder != Owner)) return false;
			// 正被打着:先还手,打完再召
			if (JustHurt && HasTarget(p)) return false;
			if (!AxisLock.Take(Owner, Ax.Use, () => Enabled)) return false;
			if (slot >= 10)
			{
				if (p.itemAnimation > 0) return true;
				slot = PlaceAction.HomeSlot(slot);
				if (slot < 0) return false;
			}
			// 召唤杖拿上手,对着 PickMinion 给的点放
			p.selectedItem = slot; AimTarget = aim;
			Main.SmartCursorWanted_Mouse = false;
			Cursor.AimPx(aim.X, aim.Y);
			if (p.itemAnimation > 0) { Last = "summoning minions"; return true; }
			p.controlUseItem = true;
			SummonUse.MinionFired(p);
			DiagLog.Write($"[summon] 用 {p.inventory[slot].Name} 召唤物 {p.slotsMinions:0.#}/{p.maxMinions}");
			Last = "summoning minions";
			return true;
		}

		// 换武器时记一行:换成哪把、为什么、目标多远看不看得见(11-06 主播:怪贴近时用坠星不用永夜刃,原来日志里看不出选的是哪把)
		static int _loggedWeapon = -1;
		static string _pickWhy = "";
		static void LogWeapon(Player p, int slot, NPC tn, string why)
		{
			int type = p.inventory[slot].type;
			if (type == _loggedWeapon) return;
			_loggedWeapon = type;
			int gap = (int)(Microsoft.Xna.Framework.Vector2.Distance(p.Center, tn.Center) / 16f);
			DiagLog.Write($"[combat] 用 {p.inventory[slot].Name}(槽{slot}) 打 {tn.TypeName} {gap}格 {(CanSeeTarget(p, tn) ? "看得见" : "看不见")} {why}"
				+ (ShotLedger.PerUse(type) is { } m ? $" 实测一下{m:0}" : ""));
		}

		// 子弹每帧真走多少 px(直线提前量用):用弹药的按 PickAmmo 给的弹种和速度(武器 + 弹药),再乘这种弹幕一帧更新几次。
		// 装不上弹药 = 0,Lead 就瞄中心
		static float ShotSpeed(Player p, Item weapon)
		{
			var (proj, px) = (weapon.shoot, weapon.shootSpeed);
			if (weapon.useAmmo != AmmoID.None && !p.PickAmmo(weapon, out proj, out px, out _, out _, out _, true)) return 0f;
			return ContentSamples.ProjectilesByType.TryGetValue(proj, out Projectile sample) ? px * (sample.extraUpdates + 1) : px;
		}

		// 提前量:每帧瞄怪当前的位置,子弹飞到时它早走了,快的 boss 全空。按 BossFire.InterceptTime 解出子弹追上它要几帧,
		// 往前推那么多帧(封顶 MaxLeadFrames:推得越远越是外推误差,它早拐弯了);追不上就瞄当前位置。
		// 不减人的速度:出膛点在发射那一帧就定了(Player.cs:7161 取当时的中心),之后子弹独立飞;减过一次,起飞时反而全空
		static Microsoft.Xna.Framework.Vector2 Lead(Player p, NPC npc, float shootSpeed)
		{
			if (shootSpeed <= 0.01f) return npc.Center;
			var drift = npc.velocity;
			if (BossFire.InterceptTime(npc.Center - p.Center, drift, shootSpeed) is not float frames) return npc.Center;
			return npc.Center + drift * (frames > MaxLeadFrames ? MaxLeadFrames : frames);
		}

		public static void Release()
		{
			AimTarget = null;
			bool holding = AxisLock.Has(Owner, Ax.Use);
			if (!holding && _target < 0) return;
			(_target, _swinging) = (-1, false);
			AxisLock.Release(Owner);
		}

		public static void Stop()
		{
			StandDown(Main.LocalPlayer);
			Last = "stopped";
		}

		// 真正打不打看这几个开关一起,只改 Enabled 时接口回成功,人还是不打
		public static bool Active => Enabled && AgentPermissions.Attack && !Manual.On;

		public static void Resume()
		{
			Manual.On = false;
			AgentPermissions.Reset();
			Enabled = true;
			Dodge.Enabled = true;
		}
	}
}
