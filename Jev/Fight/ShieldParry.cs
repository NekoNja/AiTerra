using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 地狱烙印(3823)举盾格挡(11-10 主播拿到新武器,用来挡石巨人的拳头)。
	// 原版规则(本机 tML IL 核对,Player.ItemCheck_ManageRightClickFeatures_ShieldRaise / TryTogglingShield / CanParryAgainst / Update_NPCCollision):
	// - 举得起来要:手里是 3823(或 4760)、hasRaisableShield(身上有 shieldSlot>0 的盾类饰品,钴护盾这类;只拿剑举不起来)、
	//   没骑坐骑、按右键(controlUseTile)、上一帧没按左键(releaseUseItem)、这帧也没按左键、itemAnimation==0、光标没在界面/NPC 上、没触发物块交互。
	// - 举起那帧 shield_parry_cooldown==0 才开格挡窗:shieldParryTimeLeft=1,之后每帧 +1,超过 20 归零 —— 窗口 20 帧。
	// - 放下:shield_parry_cooldown=15、ApplyAttackCooldown(20)。冷却没走完再举只有 +20 防御,没有格挡。
	// - 格挡成立:窗口内、怪中心在人朝向那一侧(Math.Sign(怪中心X-人中心X)==direction,正上方为 0 不算)、怪速度不为 0、人不在无敌。
	//   成立时不扣血,反伤 2 倍接触伤害(上限 1000)、击退 5、给 30 帧(十字项链 60)无敌、加 buff 198 五秒。
	// - 举着盾:+20 防御,移速 /3,地上横速 >3 时减半。
	// - 帧序:HorizontalMovement(按左右改朝向)→ Update_NPCCollision(判格挡)→ ItemCheck 前的举盾。所以这帧举起,下一帧起才挡得住。
	public static class ShieldParry
	{
		public static bool Enabled = true;
		// false = 只在有 boss 时挡;true = 任何有接触伤害的怪都挡
		// 11-11 改默认开(主播:"地狱烙印没有尝试格挡碰撞伤害"——四柱、小怪身边从来不举,只在有 boss 时举)
		public static bool AllFights = true;
		public const int BrandType = 3823;
		const int BrandBuff = 198;
		// 预计这么多帧内撞上就举(窗口 20 帧,前后各留余量)
		public static int RaiseAt = 12;
		// 预计这么多帧内撞上就先松左键:让 releaseUseItem 变回 true、手上这一下挥完
		const int PrearmAt = 18;
		const int Horizon = 24;
		// 举了这么久还没撞上就放下(窗口已经过了)
		const int MaxHold = 24;

		enum Phase { Idle, Raising, Guard }
		// 护盾:挡不了的伤害(弹幕、站着压人的本体)几帧内要到时也举一下,吃举盾的 +20 防御
		public static bool GuardOn = true;
		// 举着盾时被站着的怪压住就放盾(19:29 之后加的,默认关)
		public static bool PinnedDrop = false;
		// 11-11 主播:"地狱烙印5帧过于短了,感觉很多时候判断不过来,放宽到25帧"。代价:举着盾移速 /3,提前 25 帧举会让本来躲得开的也走慢
		public static int GuardAt = 25;
		// 11-11 40→30;护盾白举(没挨打就放下)后歇 GuardRestTicks 帧,这期间只有 5 帧内就要挨打才再举(主播:"为什么在无节制的格挡")
		const int GuardMaxHold = 30;
		const int GuardRestTicks = 30;
		static uint _guardRestUntil;
		static int _guardLifeAtRaise;
		static int _guardQuiet;
		static string _guardWhat = "";
		public static int GuardRaises, GuardHits;
		static Phase _phase = Phase.Idle;
		static int _threat = -1;
		static uint _startTick, _raisedTick;
		static int _lostFrames;
		static bool _sawWindow;
		static int _lastBuffTime;
		static int _lastLife;
		static string _lastSkip = "";

		public static int Raises, Parries, Misses, HitsWhileRaised, NotRaised;
		public static string Last = "idle";

		public static bool Raising => _phase == Phase.Raising;
		// 举着盾或者在预备(预计 PrearmAt 帧内撞上):走位这两帧别骑鞍(骑上原版就把盾放下了)。Dodge 排在前面,用上一帧的状态
		static uint _busyTick;
		public static bool Busy => _busyTick != 0 && Main.GameUpdateCount - _busyTick <= 2;
		// 受击日志用:这一下挨打时格挡在干什么
		public static string HurtNote(Player p) => p == null ? "" : $"盾:{Last}{(p.shieldRaised ? " 举着" : "")}{(p.shieldParryTimeLeft > 0 ? $" 窗{p.shieldParryTimeLeft}" : "")}{(p.shield_parry_cooldown > 0 ? $" 冷却{p.shield_parry_cooldown}" : "")}";

		static void Skip(string why)
		{
			if (why == _lastSkip) return;
			_lastSkip = why;
			DiagLog.Write("[parry] 不举:" + why);
		}

		// 【中士联盾 4760 也能举盾】(12-05 克 #12:主播给克和鱼各一面放快捷栏,格挡只认地狱烙印,盾放着不用)。
		// 原版 Player.UpdateEquips:手上是 4760 且飞盾弹幕 866 不在外面 → hasRaisableShield=true,不要盾类饰品;
		// ItemCheck 举盾认 3823 || 4760。地狱烙印还是要身上有盾类饰品才举得起来
		public const int BouncingShieldType = 4760, BouncingShieldProj = 866;
		public static bool IsShieldItem(int type) => type == BrandType || type == BouncingShieldType;
		// 这件东西现在举得起来:地狱烙印看盾类饰品;中士联盾看飞盾扔出去没回来
		static bool CanRaiseWith(Player p, int type) => type == BrandType ? HasShieldAccessory(p) : type == BouncingShieldType && p.ownedProjectileCounts[BouncingShieldProj] < 1;

		// 快捷栏里能举的盾:地狱烙印(戴着盾类饰品)优先,其次中士联盾;都举不起来时返回第一件(给 Skip 说原因)
		static int BrandSlot(Player p)
		{
			int any = -1, bouncing = -1;
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || !IsShieldItem(it.type)) continue;
				if (any < 0) any = i;
				if (it.type == BrandType && CanRaiseWith(p, BrandType)) return i;
				if (it.type == BouncingShieldType && bouncing < 0) bouncing = i;
			}
			return bouncing >= 0 ? bouncing : any;
		}

		// 【地狱烙印在背包里就换上快捷栏】(11-20 联机第六天:武器排序把它顶到背包 36,猪鲨第一把一次盾没举、团灭)。
		// 只在戴着盾类饰品(举得起来)、手上没在挥、鼠标没拿东西时换;2 秒最多试一次。挤哪一格交给 PlaceAction.FreeHotbarSlot
		// (空格 → 杂物 → 同类更弱的,召唤杖/雨云/魔镜/钩爪不挤)
		static uint _nextBring;
		public static int Brought;
		static bool BringBrand(Player p)
		{
			if (Main.GameUpdateCount < _nextBring || p.itemAnimation > 0 || p.channel || !Main.mouseItem.IsAir) return false;
			_nextBring = Main.GameUpdateCount + 120;
			int src = -1;
			for (int i = 10; i < 50; i++)
			{
				var it = p.inventory[i];
				// 地狱烙印要戴着盾类饰品才搬(举不起来搬上来没用);中士联盾自己就能举
				if (it != null && !it.IsAir && (it.type == BrandType && HasShieldAccessory(p) || it.type == BouncingShieldType)) { src = i; break; }
			}
			if (src < 0) return false;
			int dst = PlaceAction.FreeHotbarSlot(p, p.inventory[src]);
			if (dst < 0 || dst >= 10 || dst == p.selectedItem) return false;
			string old = p.inventory[dst] == null || p.inventory[dst].IsAir ? "空格" : p.inventory[dst].Name;
			InventorySwap.SwapSlots(src, dst);
			Brought++;
			DiagLog.Write($"[parry] {p.inventory[dst].Name}在背包 {src},换到快捷栏 {dst}(换下 {old})");
			return true;
		}

		// 身上有没有 shieldSlot>0 的饰品(原版 GrantArmorBenefits 据此给 hasRaisableShield)。
		// hasRaisableShield 每帧在 ResetEffects 清掉,这里自己看装备栏
		public static bool HasShieldAccessory(Player p)
		{
			if (p.hasRaisableShield) return true;
			for (int i = 3; i < 10 && i < p.armor.Length; i++)
			{
				var it = p.armor[i];
				if (it != null && !it.IsAir && it.shieldSlot > 0) return true;
			}
			return false;
		}

		// 光之女皇在场且是白天(原版 ShouldEmpressBeEnraged)或召出时就是白天(ai3 2/3 = 真狂暴)
		public static bool EmpressEnraged()
		{
			int e = NPC.FindFirstNPC(Terraria.ID.NPCID.HallowBoss);
			if (e < 0) return false;
			return NPC.ShouldEmpressBeEnraged() || Main.npc[e].ai[3] >= 2f;
		}

		// 场上有没有活着的 boss(只看 0..maxNPCs-1,最后那个占位格不算)
		static bool AnyBoss() => System.Array.FindIndex(Main.npc, 0, Main.maxNPCs, n => n.active && n.boss) >= 0;

		// 按两边当前速度直线外推,几帧后两个碰撞箱相交;不相交 -1。人的框放宽 4px
		static int ContactIn(Player p, NPC n, int horizon, out Vector2 npcAt, out Vector2 playerAt)
		{
			npcAt = n.Center; playerAt = p.Center;
			for (int k = 0; k <= horizon; k++)
			{
				var pp = p.position + p.velocity * k;
				var np = n.position + n.velocity * k;
				var pr = new Rectangle((int)pp.X - 4, (int)pp.Y - 4, p.width + 8, p.height + 8);
				var nr = new Rectangle((int)np.X, (int)np.Y, n.width, n.height);
				if (pr.Intersects(nr))
				{
					npcAt = np + n.Size / 2f;
					playerAt = pp + p.Size / 2f;
					return k;
				}
			}
			return -1;
		}

		// 石巨人本体(245):站着时速度是 0,蹲下(ai[1]<0)数到 -1 那帧一下跳起来,直线外推看不出。
		// 按 AI_045_Golem 推(同 DodgePlanner.AddGolem/FillGolem,IL 核对):地上 ai[1] 每帧 +1,到 -1 起跳 (4×朝向, JumpY);
		// 空中横向朝人加速 0.2 封顶 AirCap,人在正下方时横速 ×0.9、往下加速;重力照常。不算地形(起跳时穿墙)
		static int ContactGolem(Player p, NPC n, int horizon, out Vector2 npcAt, out Vector2 playerAt)
		{
			npcAt = n.Center; playerAt = p.Center;
			var v = n.velocity;
			bool airborne = n.ai[0] == 1f;
			float timer = n.ai[1];
			bool crouch = v.Y == 0f && !airborne && timer < 0f;
			if (v == Vector2.Zero && !crouch) return -1;
			float scale = n.GetMyBalance() + (Main.getGoodWorld ? 2f : 0f);
			if ((!p.ZoneLihzhardTemple && !p.ZoneJungle) || p.Center.Y < Main.worldSurface * 16) scale *= 2f;
			bool hurt = n.life < n.lifeMax, halfHp = n.life < n.lifeMax / 2;
			float jumpY = hurt ? System.MathF.Max(-19.1f, -12.1f * (scale + 9f) / 10f) : -12.1f;
			float airCap = (3f + (hurt ? 1f : 0f) + (halfHp ? 1f : 0f) + (n.life < n.lifeMax / 4 ? 1f : 0f)) * (scale + 1f) * 0.5f;
			float dive = 0.1f * (scale + 1f);
			float grav = n.noGravity ? 0f : n.gravity;
			var pos = n.position;
			bool inAir = !crouch;
			for (int k = 0; k <= horizon; k++)
			{
				if (k > 0)
				{
					var pc = p.Center + p.velocity * k;
					int dir = pc.X < pos.X + n.width / 2f ? -1 : 1;
					if (!inAir)
					{
						timer += 1f;
						if (timer >= -1f) { v = new Vector2(4f * dir, jumpY); inAir = true; }
					}
					else
					{
						bool below = pc.Y - p.height / 2f > pos.Y + n.height;
						if (System.MathF.Abs(pc.X - (pos.X + n.width / 2f)) + p.width / 2f < n.width / 2f) { v.X *= 0.9f; if (below) v.Y += dive; }
						else v.X = System.Math.Clamp(v.X + 0.2f * dir, -airCap, airCap);
					}
					if (inAir) { v.Y = System.MathF.Min(n.maxFallSpeed, v.Y + grav); pos += v; }
				}
				if (!inAir) continue;   // 还蹲着:速度 0,挡不了也撞不了人(站着压人另算)
				var pp = p.position + p.velocity * k;
				var pr = new Rectangle((int)pp.X - 4, (int)pp.Y - 4, p.width + 8, p.height + 8);
				var nr = new Rectangle((int)pos.X, (int)pos.Y, n.width, n.height);
				if (pr.Intersects(nr))
				{
					npcAt = pos + n.Size / 2f;
					playerAt = pp + p.Size / 2f;
					return k;
				}
			}
			return -1;
		}

		// 猪鲨的爆炸泡泡(371,aiStyle 70,IL 核对):每帧 velocity = (velocity×40 + 朝玩家单位向量×20)/41,一边飞一边拐弯追人。
		// 直线外推要到最后一帧才看得出来(11-10 猪鲨第 2、3 场泡泡撞上前 25 帧一条预测都没有),这里按这个公式推
		static int ContactBubble(Player p, NPC n, int horizon, out Vector2 npcAt, out Vector2 playerAt)
		{
			npcAt = n.Center; playerAt = p.Center;
			var c = n.Center; var v = n.velocity;
			for (int k = 0; k <= horizon; k++)
			{
				var pp = p.position + p.velocity * k;
				if (k > 0)
				{
					var dir = pp + p.Size / 2f - c;
					if (dir != Vector2.Zero) dir.Normalize();
					v = (v * 40f + dir * 20f) / 41f;
					c += v;
				}
				var pr = new Rectangle((int)pp.X - 4, (int)pp.Y - 4, p.width + 8, p.height + 8);
				var nr = new Rectangle((int)(c.X - n.width / 2f), (int)(c.Y - n.height / 2f), n.width, n.height);
				if (pr.Intersects(nr)) { npcAt = c; playerAt = pp + p.Size / 2f; return k; }
			}
			return -1;
		}

		static bool Parryable(Player p, NPC n) => n.active && !n.friendly && n.damage > 0 && n.velocity != Vector2.Zero
			&& !p.npcTypeNoAggro[n.type] && !(n.type >= 396 && n.type <= 401) && n.type != 636;

		static int Nearest(Player p, int horizon, out int t, out Vector2 npcAt, out Vector2 playerAt)
		{
			int best = -1; t = int.MaxValue; npcAt = playerAt = Vector2.Zero;
			// 无敌帧里怪撞不疼人、也挡不了(CanParryAgainst 要求不无敌):按"无敌结束那一帧才撞上"算,窗口要盖住那一刻
			int immune = p.immune ? p.immuneTime : 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				bool golem = n.active && n.type == Terraria.ID.NPCID.Golem && !n.friendly && n.damage > 0;
				if (!golem && !Parryable(p, n)) continue;
				if (Vector2.DistanceSquared(n.Center, p.Center) > 900f * 900f) continue;
				int k = golem ? ContactGolem(p, n, horizon, out var na, out var pa)
					: n.type == Terraria.ID.NPCID.DetonatingBubble && n.ai[0] == 0f ? ContactBubble(p, n, horizon, out na, out pa)
					: ContactIn(p, n, horizon, out na, out pa);
				if (k < 0) continue;
				k = System.Math.Max(k, immune);
				if (k >= t) continue;
				best = i; t = k; npcAt = na; playerAt = pa;
			}
			return best;
		}

		// 排在 Combat.Tick 之后:要盖掉它这一帧的换武器和左键
		public static void Tick(Player p)
		{
			if (p == null || p.dead) { Reset(); return; }
			int buffIdx = p.FindBuffIndex(BrandBuff);
			int buffTime = buffIdx >= 0 ? p.buffTime[buffIdx] : 0;
			bool parried = buffTime > _lastBuffTime + 1;
			// buff 还剩好几帧就没了 = 被一次近战命中用掉(原版 ProcessHitAgainstNPC 里 ClearBuff(198));数到头没的是过期
			bool consumed = _lastBuffTime > 2 && buffTime == 0;
			_lastBuffTime = buffTime;
			int lifeBefore = _lastLife;
			_lastLife = p.statLife;

			if (_phase == Phase.Guard && parried)
			{
				Parries++;
				DiagLog.Write($"[parry] 护盾顺带挡住一下 血{p.statLife}/{p.statLifeMax} 共挡{Parries}");
			}
			if (_phase == Phase.Raising)
			{
				if (parried)
				{
					Parries++;
					var tn = _threat >= 0 ? Main.npc[_threat] : null;
					DiagLog.Write($"[parry] 挡住 {tn?.TypeName} 举了{Main.GameUpdateCount - _startTick}帧 血{p.statLife}/{p.statLifeMax} 共挡{Parries}/举{Raises}");
					Last = "parried";
					End(p);
					return;
				}
				if (p.statLife < lifeBefore && lifeBefore > 0)
				{
					HitsWhileRaised++;
					DiagLog.Write($"[parry] 举着盾挨打 血{lifeBefore}→{p.statLife} 盾{(p.shieldRaised ? "起" : "没起")} 窗{p.shieldParryTimeLeft} 朝{p.direction} 无敌{p.immune}");
				}
			}

			if (!Enabled || !Combat.Active) { if (_phase != Phase.Idle) End(p); return; }
			int slot = BrandSlot(p);
			if (slot < 0 && BringBrand(p)) slot = BrandSlot(p);
			if (slot < 0) { if (_phase != Phase.Idle) End(p); Skip("热键栏没有地狱烙印/中士联盾"); return; }
			int shieldType = p.inventory[slot].type;
			if (!CanRaiseWith(p, shieldType))
			{
				if (_phase != Phase.Idle) End(p);
				Skip(shieldType == BrandType ? "身上没有盾类饰品,举不起盾" : "中士联盾扔出去了还没飞回来,举不起盾");
				return;
			}
			if (!AllFights && !AnyBoss()) { if (_phase != Phase.Idle) End(p); return; }
			// 【月总不举盾】(主播 11-11 夜:"打月总战斗中不举盾,机动性优先")。举盾移速只剩 1/3,还要换下幻影弓;
			// 11-11 夜一场 80 秒里 20 秒拿着地狱烙印(举盾 67 次,大多防 14~50 血的幻影眼/幻影矢)
			if (NPC.AnyNPCs(Terraria.ID.NPCID.MoonLordCore)) { if (_phase != Phase.Idle) End(p); Skip("月总:机动优先,不举盾"); return; }
			// 【白天光之女皇不举盾】(11-12):招式一律 9999,+20 防御没用;格挡只认本体接触,弹幕挡不了;举着移速 /3 反倒躲不开
			// (白天基线第一场:举盾"防超凡长戟"23 帧后被长戟一下秒)
			if (EmpressEnraged() || Dodge.EmpressLingering) { if (_phase != Phase.Idle) End(p); Skip("白天女皇:9999 伤害,机动优先,不举盾"); return; }

			int n = Nearest(p, Horizon, out int t, out var npcAt, out var playerAt);
			string gWhat = "";
			int gt = GuardOn ? GuardThreat(p, GuardAt + 4, out gWhat) : -1;
			// 规划器判怎么走都要挨(所有候选不安全):不管是弹幕、本体还是小怪,快到了也举盾吃防御(11-11 主播)
			int ua = GuardOn ? Dodge.UnavoidableIn : -1;
			if (ua >= 0 && (gt < 0 || ua < gt)) { gt = System.Math.Max(ua, p.immune ? p.immuneTime : 0); gWhat = "躲不开:" + Dodge.UnavoidableWhat; }
			bool guardNeeded = gt >= 0 && gt <= (Main.GameUpdateCount < _guardRestUntil ? 5 : GuardAt) && !Pinned(p);
			// 拳头在蓄力或已经朝人飞来:不开护盾。护盾一放下就是 15 帧格挡冷却,11-10 第四场有一拳正好晚 1 帧打在冷却里
			bool parrySoon = n >= 0 && t <= Horizon || FistCharging(p);
			if (guardNeeded && parrySoon && _phase == Phase.Idle) { guardNeeded = false; Last = $"guard yields to parry ({gWhat})"; }

			if (_phase == Phase.Guard)
			{
				if (n >= 0 && t <= RaiseAt)
				{
					// 护盾举着时拳头/本体来了:转成格挡(窗口开着就照常挡;举起时在冷却里就只是防御)
					StartRaise(p, n, t, "护盾转格挡");
				}
				else
				{
					_busyTick = Main.GameUpdateCount;
					if (p.statLife < lifeBefore && lifeBefore > 0)
					{
						GuardHits++;
						DiagLog.Write($"[parry] 护盾挨打 血{lifeBefore}→{p.statLife} 盾{(p.shieldRaised ? "起" : "没起")} 防御{p.statDefense}");
					}
					_guardQuiet = guardNeeded ? 0 : _guardQuiet + 1;
					uint gHeld = Main.GameUpdateCount - _startTick;
					if (_guardQuiet >= 3 || gHeld > GuardMaxHold)
					{
						DiagLog.Write($"[parry] 护盾放下 举了{gHeld}帧{(gHeld > GuardMaxHold ? " 太久" : "")}");
						if (p.statLife >= _guardLifeAtRaise) _guardRestUntil = Main.GameUpdateCount + GuardRestTicks;
						End(p);
						return;
					}
					HoldShield(p, slot);
					if (guardNeeded) _guardWhat = gWhat;
					Last = $"guard {_guardWhat} t={gt}";
					return;
				}
			}

			// 反击:格挡成功后下一次近战挥砍 ×5(主播 11-10:"格挡成功并攻击,收益也是巨大的,当然要能够打到人")
			if (_counterArmed && !p.parryDamageBuff)
			{
				_counterArmed = false;
				string tgt = _counterTarget >= 0 && Main.npc[_counterTarget].active ? $" 目标剩血{Main.npc[_counterTarget].life}/{Main.npc[_counterTarget].lifeMax}" : "";
				DiagLog.Write($"[parry] 反击{(consumed ? "砍中(×5 用掉)" : _counterSwung ? "挥了没砍中,buff 过期" : "没挥,buff 过期")} {_counterName}{tgt}");
				if (consumed) CounterHits++;
				_counterSwung = false;
				_counterName = "";
			}
			if (p.parryDamageBuff) _counterArmed = true;
			if (_phase == Phase.Idle && p.parryDamageBuff && !(n >= 0 && t <= RaiseAt && p.shield_parry_cooldown == 0) && shieldType == BrandType && TryCounter(p, slot))
				return;

			if (_phase == Phase.Idle)
			{
				bool parryNear = n >= 0 && t <= PrearmAt;
				if (!parryNear && !guardNeeded) { if (n < 0) Last = gt >= 0 ? $"far guard {gWhat} {gt}" : "idle"; else Last = $"far {Main.npc[n].TypeName} {t}{(p.immune ? $" 无敌{p.immuneTime}" : "")}"; return; }
				_busyTick = Main.GameUpdateCount;
				// 先松左键:原版要上一帧没按左键才举得起来
				p.controlUseItem = false;
				bool parryNow = parryNear && t <= RaiseAt && p.shield_parry_cooldown == 0;
				if (!parryNow && guardNeeded)
				{
					// 挡不了的伤害(弹幕、站着压人的本体):举盾吃 +20 防御。防御在 Update 前段算,举起后下一帧才生效,所以提前 GuardAt 帧
					if (p.mount.Active) p.mount.Dismount(p);
					if (p.mount.Active) { Last = "mounted"; return; }
					_phase = Phase.Guard;
					_startTick = Main.GameUpdateCount;
					_guardQuiet = 0;
					_guardWhat = gWhat;
					GuardRaises++;
					_guardLifeAtRaise = p.statLife;
					DiagLog.Write($"[parry] 护盾 防 {gWhat} 预计{gt}帧 血{p.statLife} 防御{p.statDefense}{(p.shield_parry_cooldown > 0 ? $" 格挡冷却{p.shield_parry_cooldown}" : "")}");
					HoldShield(p, slot);
					Last = $"guard {gWhat} t={gt}";
					return;
				}
				if (!parryNear) return;
				if (t > RaiseAt) { Last = $"prearm {Main.npc[n].TypeName} in {t}"; return; }
				if (p.shield_parry_cooldown > 0) { Last = $"cooldown {p.shield_parry_cooldown} vs {Main.npc[n].TypeName} {t}"; Skip($"放盾冷却还剩{p.shield_parry_cooldown}帧"); return; }
				// 骑着鞍举不起盾:先下鞍(走位自己的鞍状态见 GameMovement.DismountAuto,鞍没了它自己收尾)
				if (p.mount.Active)
				{
					p.mount.Dismount(p);
					DiagLog.Write($"[parry] 下鞍举盾 对 {Main.npc[n].TypeName} 预计{t}帧");
					if (p.mount.Active) { Last = "mounted"; Skip("骑着坐骑举不起盾"); return; }
				}
				StartRaise(p, n, t, "举盾");
			}

			// 举着:撞上之前一直按右键。预测抖一下(钩爪传送、怪拐弯)不放:放下就是 15 帧冷却,撑满 20 帧窗口再说
			_busyTick = Main.GameUpdateCount;
			if (n >= 0 && t <= Horizon) { _threat = n; _lostFrames = 0; }
			else _lostFrames++;
			if (p.shieldRaised && _raisedTick == 0) _raisedTick = Main.GameUpdateCount;
			if (p.shieldParryTimeLeft > 0) _sawWindow = true;
			uint held = Main.GameUpdateCount - _startTick;
			bool windowOver = _sawWindow && p.shieldParryTimeLeft == 0;
			// 目标没了(泡泡被打爆)但窗口还开着:接着举。放下就是 15 帧冷却,猪鲨第一场 5 下泡泡里好几下就撞在这段冷却里
			// 被站着的本体压住:速度 0 挡不了,举着盾移速只剩 1/3 还钻不出来、钩爪也慢(11-10 晚石巨人第 8 场,
			// 盾举着窗口开着被站着的本体连撞 5 下)。除非预测马上有能挡的撞上来,放盾让走位全速跑、用传送钩出去
			// 11-10 晚 19:29 之后加的,主播要求战斗回退到 19:29 那版:默认关
			if (PinnedDrop && Pinned(p) && !(n >= 0 && t <= RaiseAt))
			{
				Misses++;
				DiagLog.Write($"[parry] 被站着的怪压住,放盾跑 举了{held}帧");
				End(p);
				return;
			}
			bool threatGone = (_threat < 0 || !Main.npc[_threat].active) && !(p.shieldParryTimeLeft > 0);
			if (_threat >= 0 && !Main.npc[_threat].active && p.shieldParryTimeLeft > 0) _threat = -1;
			if (windowOver || held > MaxHold || threatGone)
			{
				Misses++;
				if (guardNeeded)
				{
					// 窗口过了但弹幕/压人的还在:盾不放,接着当护盾举(放下要冷却 15 帧,还丢 +20 防御)
					DiagLog.Write($"[parry] 没挡到,接着当护盾 防 {gWhat} 预计{gt}帧 举了{held}帧");
					_phase = Phase.Guard;
					_startTick = Main.GameUpdateCount;
					_guardQuiet = 0;
					_guardWhat = gWhat;
					_threat = -1;
					HoldShield(p, slot);
					return;
				}
				DiagLog.Write($"[parry] 放下 没挡到 {(windowOver ? "窗口过了" : held > MaxHold ? "举太久" : "怪没了")} 举了{held}帧 最后{_lostFrames}帧没预测到碰撞 盾{(_raisedTick > 0 ? $"第{_raisedTick - _startTick}帧起" : "一直没起")}");
				if (_raisedTick == 0) NotRaised++;
				End(p);
				return;
			}
			if (held >= 3 && _raisedTick == 0 && held % 4 == 3)
				DiagLog.Write($"[parry] 举不起来 releaseUse={p.releaseUseItem} anim={p.itemAnimation} 坐骑={p.mount.Active} 冷却={p.shield_parry_cooldown} 物块交互={p.tileInteractionHappened}");

			HoldShield(p, slot);
			if (_threat < 0) { Last = $"raising, target gone, window {p.shieldParryTimeLeft}"; return; }
			var threat = Main.npc[_threat];
			// 光标放在怪身上:别压在祭坛这类能右键的物块上(会走物块交互、举不起盾)
			if (!JevariaCombat.GameMovement.HookAimingNow) Cursor.AimPx(threat.Center.X, threat.Center.Y);
			// 朝向:撞上那一刻怪要在人面对的那边。朝向反了按一帧朝怪的方向键(原版没在挥时按左右就转身);
			// 朝向对了就不许按反方向(一按就转过去了)
			float dx = (n >= 0 ? npcAt.X - playerAt.X : threat.Center.X - p.Center.X);
			int want = dx > 0.5f ? 1 : dx < -0.5f ? -1 : 0;
			if (want != 0)
			{
				if (p.direction != want) { p.controlLeft = want < 0; p.controlRight = want > 0; }
				else if (want > 0 && p.controlLeft || want < 0 && p.controlRight) { p.controlLeft = false; p.controlRight = false; }
			}
			Last = $"raising vs {threat.TypeName} t={t}";
		}

		static void StartRaise(Player p, int n, int t, string verb)
		{
			_phase = Phase.Raising;
			_threat = n;
			_startTick = Main.GameUpdateCount;
			_raisedTick = p.shieldRaised ? Main.GameUpdateCount : 0;
			_lostFrames = 0;
			_sawWindow = false;
			_lastSkip = "";
			Raises++;
			DiagLog.Write($"[parry] {verb} 对 {Main.npc[n].TypeName} 预计{t}帧撞上 人({p.Center.X / 16f:0.0},{p.Center.Y / 16f:0.0}) 怪速({Main.npc[n].velocity.X:0.0},{Main.npc[n].velocity.Y:0.0}) 朝{p.direction}{(p.shield_parry_cooldown > 0 ? $" 冷却{p.shield_parry_cooldown}" : "")}");
		}

		static bool _counterArmed, _counterSwung;
		static string _counterName = "";
		static int _counterTarget = -1;
		public static int CounterSwings, CounterHits;

		// 反击先打谁:拳头(主播 11-10 定的先清拳)> 附着头 > 飞头 > 本体 > 其它 boss > 小怪
		static int CounterRank(NPC n) => n.type switch
		{
			Terraria.ID.NPCID.GolemFistLeft or Terraria.ID.NPCID.GolemFistRight => 0,
			Terraria.ID.NPCID.GolemHead => 1,
			Terraria.ID.NPCID.GolemHeadFree => 2,
			Terraria.ID.NPCID.Golem => 3,
			_ => n.boss ? 4 : 5
		};

		// 碰撞箱之间的空隙(同 WeaponRotation.Gap)
		static float Gap(Player p, NPC n)
		{
			float dx = System.MathF.Max(0f, System.MathF.Abs(p.Center.X - n.Center.X) - (p.width + n.width) / 2f);
			float dy = System.MathF.Max(0f, System.MathF.Abs(p.Center.Y - n.Center.Y) - (p.height + n.height) / 2f);
			return new Vector2(dx, dy).Length();
		}

		// 刀长够得着、中间没墙(穿墙飞的怪不管墙)、打得疼的目标里挑一个,换地狱烙印朝它挥。挥到一半(itemAnimation>0)就接着挥
		static bool TryCounter(Player p, int slot)
		{
			var brand = p.inventory[slot];
			if (p.itemAnimation > 0)
			{
				// 已经在挥地狱烙印:手别换,光标继续对着目标
				if (p.selectedItem == slot && _counterTarget >= 0 && Main.npc[_counterTarget].active)
				{
					if (!JevariaCombat.GameMovement.HookAimingNow) Cursor.AimPx(Main.npc[_counterTarget].Center.X, Main.npc[_counterTarget].Center.Y);
					p.controlUseTile = false;
					Last = $"counter swinging {_counterName}";
					return true;
				}
				// 手上在挥别的(枪):下面照常判,够得着就右键刚按下那套没用,只能等这一下完
			}
			float reach = Combat.SwingReachPx(brand);
			int best = -1, bestRank = int.MaxValue; float bestGap = float.MaxValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.friendly || n.dontTakeDamage || n.lifeMax <= 5 || n.immortal) continue;
				float gap = Gap(p, n);
				if (gap > reach) continue;
				if (!n.noTileCollide && !Collision.CanHit(p.position, p.width, p.height, n.position, n.width, n.height)) continue;
				int rank = CounterRank(n);
				if (rank < bestRank || rank == bestRank && gap < bestGap) { best = i; bestRank = rank; bestGap = gap; }
			}
			if (best < 0) { Last = "counter armed, nothing in reach"; return false; }
			if (p.itemAnimation > 0) { Last = $"counter waits anim {p.itemAnimation}"; p.controlUseItem = false; return true; }
			var tn = Main.npc[best];
			if (_counterTarget != best || !_counterSwung)
				DiagLog.Write($"[parry] 反击 挥地狱烙印 打 {tn.TypeName} 差{bestGap:0}px 刀长{reach:0} 血{tn.life}/{tn.lifeMax}");
			_counterTarget = best;
			_counterName = tn.TypeName;
			_counterSwung = true;
			CounterSwings++;
			p.selectedItem = slot;
			p.controlUseTile = false;   // 盾放下,原版这一帧先放盾再开始挥(开始挥时 attackCD 清零)
			p.controlUseItem = true;
			if (!JevariaCombat.GameMovement.HookAimingNow) Cursor.AimPx(tn.Center.X, tn.Center.Y);
			Last = $"counter {tn.TypeName}";
			return true;
		}

		// 石巨人的拳头在蓄力(AI_047_GolemFist ai[0]==1,30 帧后朝人打出来),离人 40 格以内
		static bool FistCharging(Player p)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.type != Terraria.ID.NPCID.GolemFistLeft && n.type != Terraria.ID.NPCID.GolemFistRight) continue;
				if (n.ai[0] == 1f && Vector2.DistanceSquared(n.Center, p.Center) < 640f * 640f) return true;
			}
			return false;
		}

		// 按住右键举盾:手上换地狱烙印、松左键
		static void HoldShield(Player p, int slot)
		{
			p.selectedItem = slot;
			p.controlUseItem = false;
			p.controlUseTile = true;
			// 手上还在挥(狙击枪一下 30 多帧):原版"右键刚按下"那一帧可以打断挥动直接举盾(TryTogglingShield 把 itemAnimation 清零)。
			// 这一帧里读 JustPressed.MouseRight 的只有举盾这一处(IL 核对),不会误触别的
			if (!p.shieldRaised && p.itemAnimation > 0) Terraria.GameInput.PlayerInput.Triggers.JustPressed.MouseRight = true;
		}

		// 挡不了、只能吃防御的伤害几帧后到:敌方弹幕直线外推(含 extraUpdates);速度为 0 的怪(站着压人的本体)按现在的位置。
		// 无敌帧里不疼,按无敌结束那帧算
		static int GuardThreat(Player p, int horizon, out string what)
		{
			what = "";
			int best = int.MaxValue;
			int immune = p.immune ? p.immuneTime : 0;
			if (immune > horizon) return -1;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!pr.active || !pr.hostile || pr.damage <= 0) continue;
				if (Vector2.DistanceSquared(pr.Center, p.Center) > 1200f * 1200f) continue;
				var v = pr.velocity * (1 + pr.extraUpdates);
				for (int k = 0; k <= horizon && k < best; k++)
				{
					var pp = p.position + p.velocity * k;
					var q = pr.position + v * k;
					var a = new Rectangle((int)pp.X - 2, (int)pp.Y - 2, p.width + 4, p.height + 4);
					var b = new Rectangle((int)q.X, (int)q.Y, pr.width, pr.height);
					if (a.Intersects(b)) { int kk = System.Math.Max(k, immune); if (kk < best) { best = kk; what = pr.Name; } break; }
				}
			}
			// 不管"被站着的本体压着":举盾移速只剩 1/3,人钻不出来,11-10 第五场被压着连挨 6 下。压着时让走位全速跑
			return best == int.MaxValue ? -1 : best;
		}

		// 人和速度为 0 的敌怪(站着的本体)重叠:护盾让路,不减速
		static bool Pinned(Player p)
		{
			var a = new Rectangle((int)p.position.X - 2, (int)p.position.Y - 2, p.width + 4, p.height + 4);
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n.active && !n.friendly && n.damage > 0 && n.velocity == Vector2.Zero && a.Intersects(n.Hitbox)) return true;
			}
			return false;
		}

		static void End(Player p)
		{
			_phase = Phase.Idle;
			_threat = -1;
			// 不按右键,原版下一帧自己放盾(15 帧冷却);Combat 下一帧照常换回武器
			if (p != null) p.controlUseTile = false;
		}

		static void Reset()
		{
			_phase = Phase.Idle;
			_threat = -1;
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			bool has = p != null && p.active;
			return "{\"on\":" + (Enabled ? "true" : "false") + ",\"all\":" + (AllFights ? "true" : "false")
				+ ",\"raise_at\":" + RaiseAt
				+ ",\"brand_slot\":" + (has ? BrandSlot(p) : -1)
				+ ",\"shield_item\":" + (has && BrandSlot(p) is int bs && bs >= 0 ? p.inventory[bs].type : 0)
				+ ",\"shield_accessory\":" + (has && HasShieldAccessory(p) ? "true" : "false")
				+ ",\"raised\":" + (has && p.shieldRaised ? "true" : "false")
				+ ",\"raises\":" + Raises + ",\"parries\":" + Parries + ",\"misses\":" + Misses
				+ ",\"not_raised\":" + NotRaised + ",\"hits_while_raised\":" + HitsWhileRaised
				+ ",\"counter_swings\":" + CounterSwings + ",\"counter_hits\":" + CounterHits
				+ ",\"guard\":" + (GuardOn ? "true" : "false") + ",\"guard_at\":" + GuardAt + ",\"guard_raises\":" + GuardRaises + ",\"guard_hits\":" + GuardHits
				+ ",\"last\":\"" + Last.Replace("\"", "'") + "\"}";
		}
	}
}
