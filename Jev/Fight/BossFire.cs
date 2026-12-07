using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 打 boss 的【唯一】一条路。每帧由 Combat.Tick 调一次,四件事全在这里,别处一律不碰:
	//   选武器  ChooseWeapon:热键栏里真能打出东西的(远程要有弹药、法术要有蓝),远程优先,同类比伤害。
	//           选定就粘住,失效(没弹药了)才换,不每帧来回切
	//   瞄准    LeadPoint:弹速从 PickAmmo 拿(乘 extraUpdates+1),提前量封顶 MaxLeadFrames 且不超过距离一半
	//   扣扳机  点按:手空着(itemAnimation==0 && itemTime==0)并且上一帧没按,才按这一帧。
	//           原版非连发武器(三发猎枪、木弓铁弓)要求两次之间松开一帧,按住不放整场只开第一枪
	//   脱手    End:boss 没了就放掉 Use 锁、把选中格还回去
	//
	// 以前这件事 Dodge(ProjectileAim)和 Combat(兜底)各写一半,每帧先问 Dodge、失败再走 Combat,
	// 两边选武器的规则不一样(一个挑第一把、一个挑 1 号位),谁按扳机也不一样,出了问题分不清是哪一半。
	//
	// Observe 每秒打一行 [fire] 账,把"打不出伤害"拆成四段,哪段是 0 就是哪段坏了:
	//   按=这里按了几次  落=帧末 controlUseItem 还是真(=0 说明被后面的人改了)
	//   开枪=itemAnimation 0→正 的次数(=0 说明原版拒了:没松开/没弹药/UI 挡着)
	//   弹幕=我新射出的友方弹幕数(=0 说明武器根本不射东西)  掉血=目标掉了多少(弹幕有、掉血 0 = 打不中)
	public static class BossFire
	{
		public const string Owner = "bossfire";
		// 预判 15 帧（0.25s）。实测关掉（=0）后铁弓 dps 没变化，但远距离/慢弹道会吃亏，
		// 用户也确认绿十字的偏移不是问题所在，恢复。
		const float MaxLeadFrames = 15f;

		public static Vector2? Aim;
		public static string Last = "idle";

		static int _slot = -1;            // 粘住的武器格
		static int _prevSelected = -1;    // 开打前手上的格,End 时还回去
		static int _target = -1;
		// 打 boss 时这一下瞄的是谁(ShotLedger 按"武器 × 这种怪"记命中;Combat.Target 只管打小怪那条线)
		public static int Target => _active ? _target : -1;
		static bool _pressedLast;
		static int _channelTicks;
		internal const int ChannelRepickTicks = 90, BossChannelRepickTicks = 600;
		static bool _active;
		static bool _wallShot;            // 这把是 boss 躲到墙后才换上的

		// 每秒的账
		static int _frames, _presses, _landed, _swings, _spawned, _bossHpAt = -1, _mlHpAt = -1;
		static string MlDrop() { int h = HitStats.MoonLordHp(); string s = h < 0 || _mlHpAt < 0 ? "-" : (_mlHpAt - h).ToString(); _mlHpAt = h; return s; }
		// 让给钩爪瞄准的 tick 数、隔墙没扣扳机的 tick 数（每秒账里报）
		static int _hookYields, _noSight;
		static bool _animLast;
		static readonly bool[] _mineLast = new bool[Main.maxProjectiles];

		public static bool Tick(Player p, NPC boss)
		{
			// 在选武器、瞄准和抢 Use 锁之前检查；失去视线、近战又够不着就结束本轮攻击。
			bool seen = Combat.CanSeeTarget(p, boss);
			// 看不见:近战够得着就挥近战(挥砍不判墙,吞世怪钻在土里贴着人),够不着、但 Combat.StarfuryCells(10 格)内才换星怒,
			// 再远就停手。以前 60 格内都隔墙砸;11-07 主播:星怒只补伤害,索敌 10 格
			int meleeHidden = seen ? -1 : WeaponRotation.MeleeInReach(p, boss);
			// 11-28 G4:按每把穿墙武器自己的射程挑(星怒类 10 格、镰刀类按实测射程),和 Combat.Pick 选墙后 boss 的尺子一致。
			// 以前一律 10 格:Pick 按恶魔之镰 40 格把墙里的教徒选成目标,这里又不打,那一帧谁都不打
			int wallWeapon = !seen && meleeHidden < 0
				? Combat.WallWeaponInReach(p, Vector2.Distance(p.Center, boss.Center) / 16f) : -1;
			if (!seen && meleeHidden < 0 && wallWeapon < 0)
			{
				End(p);
				Last = "no line of sight";
				return false;
			}
			// 先置 _active 再抢锁:锁的存活检查读的就是它,反过来第一帧会被当成死持有者
			if (!_active)
			{
				_active = true;
				_prevSelected = p.selectedItem;
				// 【停手不到 2 秒又接着打的不逐条记】(11-28 G4:月总战 43 秒 28 条"收手"、24 条"开打",鱼看到的"收手×N 刷屏")。
				// 这种只计数,QuickLogTicks 一条汇总;真停下来(超过 QuickGapTicks 没再打)才记"收手"
				uint now = Main.GameUpdateCount;
				if (_endPending && now - _endTick <= QuickGapTicks)
				{
					_quick++; QuickResumes++;
					if (_quickSince == 0) _quickSince = now;
					if (now - _quickSince >= QuickLogTicks)
					{
						DiagLog.Write($"[fire] 近 {(now - _quickSince) / 60} 秒里停手不到 {QuickGapTicks / 60} 秒又接着打 {_quick} 次(没逐条记 收手/开打),现在打 {boss.TypeName}");
						_quick = 0; _quickSince = 0;
					}
				}
				else
				{
					FlushEnd(true);
					DiagLog.Write($"[fire] 开打 {boss.TypeName}");
				}
				_endPending = false;
			}
			// Use 锁谁拿着都抢过来(见 Combat.SeizeUse)
			if (!Combat.SeizeUse(Owner, () => _active, out string evicted)) { Last = "Use axis taken"; return false; }
			if (evicted != null) DiagLog.Write($"[fire] 抢过 Use(原持有 {evicted})");
			if (_target != boss.whoAmI) { _target = boss.whoAmI; _bossHpAt = boss.life; }

			// 【打不动的那块:瞄着不按】(11-28 G4)。只有 Combat 的闭眼宽限(BossGrace,月总的头/手闭眼)会把 dontTakeDamage 的部位交过来:
			// 不收手、不换武器,准星留在它身上,睁眼那一帧接着打;持续开火的(终极棱镜这类)接着按住,不掉蓄力
			if (boss.dontTakeDamage)
			{
				var hw = p.HeldItem;
				bool ch = WeaponRotation.Channel(hw) && p.itemAnimation > 0 && p.channel;
				Vector2 at = boss.Center;
				Aim = at;
				if (!JevariaCombat.GameMovement.HookAimingNow) Cursor.AimPx(at.X, at.Y);
				if (ch) { p.controlUseItem = true; _presses++; }
				_pressedLast = false;
				Last = $"hold fire: {boss.TypeName} 这一下打不动(闭眼),等它睁眼";
				return true;
			}

			// Boss 躲到墙后就换穿墙武器,露头了再换回最好的那把
			if (!seen && (meleeHidden >= 0 || wallWeapon >= 0))
			{
				int hidden = meleeHidden >= 0 ? meleeHidden : PlaceAction.HomeSlot(wallWeapon);
				if (hidden != _slot) DiagLog.Write($"[fire] 隔墙换 {p.inventory[hidden].Name}{(meleeHidden >= 0 ? "(近战够得着)" : "")}");
				_slot = hidden;
				_wallShot = true;
			}
			else if (_wallShot) { _wallShot = false; _slot = -1; }
			if (_slot < 0 || !Usable(p, _slot)) _slot = ChooseWeapon(p);
			if (_slot < 0) { Last = "no usable weapon"; Aim = null; return false; }

			// 手一空就现挑这一下打得到里最划算的,见 WeaponRotation。看不看得见都这样挑(枪弓要弹道通、近战要够得着、
			// 星怒隔墙也算);以前看不见就一直用粘住的穿墙武器,挑不出来也按粘住的那把,boss 贴脸、露头了还在掉星星
			// (11-07 主播)。挑不出来(这一下哪把都打不到,或者射击武器还在等 itemTime)就不按,不浪费子弹、不空挥。
			// 用的途中切不了格(原版也不让),等这一下挥完
			// boss 身上没灵液:先用黄金雨浇一下(见 DebuffWeapon),挂上了再按轮换选
			int debuff = seen && p.itemAnimation == 0 ? DebuffWeapon.Pick(p, boss) : -1;
			if (debuff < 0 && seen && p.itemAnimation == 0) debuff = DebuffWeapon.PickField(p, boss);
			int quick = debuff >= 0 ? debuff : p.itemAnimation == 0 ? WeaponRotation.Pick(p, boss) : -1;
			// 11-30 手雷:扔得到、炸不到自己、每帧伤害(算上爆炸框里的几节/几只)比轮换的高才扔(见 Grenades)
			if (debuff < 0 && p.itemAnimation == 0)
			{
				int nade = Grenades.Pick(p, boss, quick, quick >= 0 ? WeaponRotation.LastRate : 0f);
				if (nade >= 0) { if (p.selectedItem != nade) DiagLog.Write($"[fire] {Grenades.Last}"); quick = nade; }
			}
			if (debuff >= 0 && p.selectedItem != debuff) DiagLog.Write($"[fire] 先挂 debuff:{p.inventory[debuff].Name}");
			if (p.itemAnimation == 0 && quick >= 0) p.selectedItem = quick;
			var weapon = p.inventory[p.selectedItem];

			// 【提前量用实测速度】(主播 11-12:"人物左右大幅度移动时,头顶的会浪费很多输出")。月总的头/手是跟着核心摆的,
			// npc.velocity 不代表它真实怎么动;人左右跑、核心跟着跑,头顶那块横着移,按 velocity 外推就总射在它身后。
			// 这里按目标中心这几帧的位置差算(平滑 0.5),换目标就重来
			Vector2 tv = ObservedVelocity(boss);
			// 会坠的弹幕(黄金雨、普通箭)按抛物线瞄,见 Ballistics
			Vector2 aim = DebuffWeapon.AimsField(p, p.selectedItem, out var fieldAim) ? fieldAim
				: Grenades.Aim(p, p.selectedItem, boss) ?? Ballistics.Aim(p, weapon, boss, tv) ?? LeadPoint(p.Center, boss.Center, tv, ShotSpeed(p, weapon));
			Aim = aim;
			// 【隔墙不开枪】。boss 钻进土里/绕到墙后时子弹全打在墙上：照样瞄着（露头那一下立刻能打），但不扣扳机。
			// 近战和穿墙弹幕不受影响（见 Combat.NeedsSight）
			if (Combat.NeedsSight(weapon) && !Combat.ClearShot(p, boss))
			{
				if (!JevariaCombat.GameMovement.HookAimingNow) Cursor.AimPx(aim.X, aim.Y);
				_pressedLast = false;
				_noSight++;
				int far = (int)(Vector2.Distance(p.Center, boss.Center) / 16f);
				Last = $"hold fire: wall between me and {boss.TypeName} {far}格";
				return true;
			}
			// 持续开火的武器(幻影弓、星璇机枪)正在开着:钩爪要光标的这几帧也接着按住 —— 幻影弓按住越久射得越快
			// (原版 AI_075:ai0 过 40/80/120 帧射击间隔 24→22→20→18),一松手就从 24 帧重来;那一两轮箭朝钩点飞,比清零划算
			bool channeling = WeaponRotation.Channel(weapon) && p.itemAnimation > 0 && p.channel;
			// 走位这一 tick 在按钩爪键：鼠标归钩爪（指着挂点），这一 tick 不瞄不扣扳机，否则钩爪朝 boss 飞、
			// 子弹朝挂点飞。下一 tick 照常；点按逻辑本来就隔帧松开，少按这一下不丢节奏
			if (JevariaCombat.GameMovement.HookAimingNow)
			{
				_pressedLast = false;
				_hookYields++;
				if (channeling) { p.controlUseItem = true; _presses++; }
				Last = $"hold fire this tick: hook aiming ({weapon.Name})";
				return true;
			}
			Cursor.AimPx(aim.X, aim.Y);

			// 持续开火的武器正在开着:一直按住,每 BossChannelRepickTicks 帧松一帧让轮换重新挑。
			// 11-12:原来 90 帧松一次,幻影弓满速要按住 120 帧,于是永远到不了满速(一直 22~24 帧一轮,满速 18)
			if (channeling)
			{
				// 蓄力法杖(冰川之牙)不定时松:原版蓄满自己出手,中途松就是半蓄
				if (++_channelTicks % BossChannelRepickTicks != 0 || Port145Weapons.ChargeShot(weapon.type)) { p.controlUseItem = true; _presses++; }
				_pressedLast = false;
				Last = $"hold {weapon.Name} at {boss.TypeName}";
				return true;
			}
			_channelTicks = 0;
			bool ready = p.itemAnimation == 0 && quick >= 0;
			bool press = ready && !_pressedLast;
			if (press) { p.controlUseItem = true; _presses++; DebuffWeapon.Fired(p, weapon, boss); }
			_pressedLast = press;

			int dist = (int)(Vector2.Distance(p.Center, boss.Center) / 16f);
			Last = $"fire {weapon.Name} at {boss.TypeName} {dist}格";
			return true;
		}

		static int _obsWho = -1;
		static Vector2 _obsPos, _obsVel;
		static uint _obsTick;
		static Vector2 ObservedVelocity(NPC boss)
		{
			uint now = Main.GameUpdateCount;
			if (_obsWho != boss.whoAmI || now - _obsTick > 5) { _obsWho = boss.whoAmI; _obsVel = boss.velocity; }
			else if (now > _obsTick)
			{
				Vector2 d = (boss.Center - _obsPos) / (now - _obsTick);
				// 一帧挪几百 px 是传送/换位,不算
				if (d.LengthSquared() < 40f * 40f) _obsVel = Vector2.Lerp(_obsVel, d, 0.5f);
			}
			_obsPos = boss.Center; _obsTick = now;
			return _obsVel;
		}

		// 最近射出去的我方弹幕(类型 → 出手那帧每步速度),Ballistics 拿来当真实弹速(幻影弓射箭的速度不是 PickAmmo 给的那个)
		internal static readonly System.Collections.Generic.Dictionary<int, float> ShotSpeedSeen = new();
		internal static int LastArrowType = -1;

		public static void End(Player p)
		{
			if (!_active) { FlushEnd(false); return; }
			_active = false;
			_endName = _target >= 0 && Main.npc[_target].active ? Main.npc[_target].TypeName : "?";
			if (p != null && _prevSelected >= 0 && p.itemAnimation == 0) p.selectedItem = _prevSelected;
			_prevSelected = -1; _slot = -1; _target = -1; _pressedLast = false; _wallShot = false; Aim = null;
			AxisLock.Release(Owner);
			// "收手"先不记:QuickGapTicks 内又开打就只计数(见 Tick 开头),过了这段还没开打才补记(FlushEnd)
			_endPending = true; _endTick = Main.GameUpdateCount;
			Last = "idle";
		}

		// 停手不到这么多帧又开打 = 短暂中断(闭眼、一闪看不见、轮到一下小怪),不逐条记
		const int QuickGapTicks = 120, QuickLogTicks = 600;
		static bool _endPending;
		static uint _endTick, _quickSince;
		static int _quick;
		static string _endName = "";
		// 累计短暂中断次数(Combat 每分钟小结读)
		public static int QuickResumes;
		// 补记"收手":force = 马上要记下一场"开打"了,不管过没过 QuickGapTicks 都先把上一场的收手记上
		static void FlushEnd(bool force)
		{
			if (!_endPending || !force && Main.GameUpdateCount - _endTick <= QuickGapTicks) return;
			_endPending = false;
			DiagLog.Write($"[fire] 收手 {_endName}(第 {_endTick} 帧停的){(_quick > 0 ? $",这之前停手不到 {QuickGapTicks / 60} 秒又接着打 {_quick} 次" : "")}");
			_quick = 0; _quickSince = 0;
		}

		// 热键栏里能打出东西的:有伤害、能用、不是工具;远程要有弹药,法术要有蓝。远程优先,同类比伤害
		static int _choiceLogged = -1;
		static uint _choiceLoggedAt;
		static int ChooseWeapon(Player p)
		{
			int best = BestWeapon(p);
			// 同一格 10 秒内不重复记(短暂中断再开打时每次都会重选一遍)
			if (best >= 0 && (best != _choiceLogged || Main.GameUpdateCount - _choiceLoggedAt > 600))
			{
				DiagLog.Write($"[fire] 选武器 槽{best} {p.inventory[best].Name}");
				_choiceLogged = best; _choiceLoggedAt = Main.GameUpdateCount;
			}
			return best;
		}

		// 热键栏里分最高的一格:会射东西的先加 1000(远程优先),再比伤害;同分取靠前的。
		// 只挂 debuff 的(黄金雨,见 DebuffWeapon)不参加
		static int BestWeapon(Player p)
		{
			int pick = -1;
			float top = float.MinValue;
			for (int slot = 0; slot < 10; slot++)
			{
				if (!Usable(p, slot)) continue;
				Item it = p.inventory[slot];
				if (DebuffWeapon.Applies(it)) continue;
				float score = it.damage + (it.shoot > ProjectileID.None ? 1000f : 0f);
				if (!(score > top)) continue;
				top = score;
				pick = slot;
			}
			return pick;
		}

		// 打 boss 用的那把（已粘住的，否则按同样规则挑但不落日志）会不会被墙挡。Combat 挑目标时用
		public static bool WeaponNeedsSight(Player p)
		{
			int slot = _slot >= 0 && Usable(p, _slot) ? _slot : BestWeapon(p);
			return slot >= 0 && Combat.NeedsSight(p.inventory[slot]);
		}

		// 打 boss 能挑的格:真武器(有伤害、能用、不是镐斧锤,召唤杖/哨兵杖归 SummonUse 管)、
		// 远程装得上弹药、要蓝的蓝够(1.4.5 魔力 V2 没蓝也照放)
		static bool Usable(Player p, int i)
		{
			Item it = p.inventory[i];
			bool weapon = it is { IsAir: false } && it.damage > 0 && it.useStyle != ItemUseStyleID.None
				&& !SummonUse.IsSummonTool(it) && it.pick == 0 && it.axe == 0 && it.hammer == 0;
			if (!weapon) return false;
			if (it.useAmmo > AmmoID.None && !p.PickAmmo(it, out _, out _, out _, out _, out _, true)) return false;
			return it.mana <= 0 || p.statMana >= it.mana || Port145Compat.ManaV2;
		}

		// 子弹每帧真走多少 px:用弹药的按 PickAmmo 给的弹种和速度(武器 + 弹药),再乘这种弹幕一帧更新几次。
		// 不射东西 / 没弹药 = 0,LeadPoint 那边就直接瞄本体
		static float ShotSpeed(Player p, Item weapon)
		{
			if (weapon.shoot <= ProjectileID.None) return 0f;
			(int proj, float px) = (weapon.shoot, weapon.shootSpeed);
			bool loaded = weapon.useAmmo <= AmmoID.None || p.PickAmmo(weapon, out proj, out px, out _, out _, out _, true);
			if (!loaded) return 0f;
			return ContentSamples.ProjectilesByType.TryGetValue(proj, out Projectile sample) ? px * (sample.extraUpdates + 1) : px;
		}

		// 子弹(每帧 speed px,直线)从出膛点追上"相对位置 gap、速度 vel 的目标"要几帧:解 |gap + vel·t| = speed·t。
		// 二次项系数≈0(目标和子弹一样快)退化成一次方程,这时解出来可能是负的,原样交回去由调用方处理;
		// 二次方程取最小正根。追不上(判别式 < 0、没有正根)或一次项也≈0 = null。Combat.Lead 和这里的 LeadPoint 共用
		internal static float? InterceptTime(Vector2 gap, Vector2 vel, float speed)
		{
			const float Flat = 1e-4f;
			float qa = Vector2.Dot(vel, vel) - speed * speed;
			float qb = 2f * Vector2.Dot(gap, vel);
			float qc = Vector2.Dot(gap, gap);
			if (System.MathF.Abs(qa) < Flat)
				return System.MathF.Abs(qb) < Flat ? null : -qc / qb;
			float disc = qb * qb - (4f * qa) * qc;
			if (disc < 0f) return null;
			float root = System.MathF.Sqrt(disc), twoA = 2f * qa;
			static float Positive(float x) => x > 0f ? x : float.MaxValue;
			float soonest = System.MathF.Min(Positive((-qb - root) / twoA), Positive((-qb + root) / twoA));
			return soonest == float.MaxValue ? null : soonest;
		}

		// 瞄哪儿:目标位置往前推"子弹飞到那儿要的帧数"。两道封顶:最多推 MaxLeadFrames 帧;推出去的偏移不超过人到目标距离的一半
		// (冲刺刚结束、正在拐弯那一帧按冲刺速度外推,准星会甩出去十几格)。算不出正的时间就瞄本体
		static Vector2 LeadPoint(Vector2 origin, Vector2 target, Vector2 v, float s)
		{
			if (s <= 0.01f) return target;
			Vector2 gap = target - origin;
			if (InterceptTime(gap, v, s) is not float frames || frames <= 0f) return target;
			Vector2 shift = v * (frames > MaxLeadFrames ? MaxLeadFrames : frames);
			float cap = gap.Length() * 0.5f;
			return target + (shift.Length() > cap ? Vector2.Normalize(shift) * cap : shift);
		}

		// PostUpdate:原版 ItemCheck 已经跑完,这时看到的才是这一帧的最终结果
		public static void Observe(Player p)
		{
			if (!_active) { _frames = 0; return; }
			_frames++;
			if (p.controlUseItem) _landed++;
			bool anim = p.itemAnimation > 0;
			if (anim && !_animLast) _swings++;
			_animLast = anim;
			// 新出现的我方弹幕(仆从不算)记一笔;普通箭顺手记下真实出手速度给 Ballistics
			for (int k = 0; k < _mineLast.Length; k++)
			{
				Projectile shot = Main.projectile[k];
				bool mine = shot is { active: true, friendly: true, minion: false } && shot.owner == p.whoAmI;
				bool fresh = mine && !_mineLast[k];
				_mineLast[k] = mine;
				if (!fresh) continue;
				_spawned++;
				if (shot.aiStyle == 1 && shot.arrow) { ShotSpeedSeen[shot.type] = shot.velocity.Length(); LastArrowType = shot.type; }
			}
			if (_frames < 60) return;

			string boss = "?";
			int lost = 0, dist = -1;
			if (_target >= 0 && Main.npc[_target].active)
			{
				var b = Main.npc[_target];
				boss = b.TypeName;
				lost = _bossHpAt >= 0 ? _bossHpAt - b.life : 0;
				_bossHpAt = b.life;
				dist = (int)(Vector2.Distance(p.Center, b.Center) / 16f);
			}
			var held = p.HeldItem;
			bool ammo = held.useAmmo <= AmmoID.None || p.PickAmmo(held, out _, out _, out _, out _, out _, true);
			DiagLog.Write($"[fire] 1s {boss} {dist}格 槽{p.selectedItem} {held.Name} 弹药{(ammo ? "ok" : "无")}"
				+ $" | 按{_presses} 落{_landed} 开枪{_swings} 弹幕{_spawned} 掉血{lost} 让钩爪{_hookYields} 隔墙{_noSight}"
				+ $" | {HitStats.TakeLine()} 月总总血降{MlDrop()} 箭{(LastArrowType > 0 && ShotSpeedSeen.TryGetValue(LastArrowType, out float asp) ? $"{LastArrowType}@{asp:0.0}" : "-")}"
				+ $" | 灵液:{DebuffWeapon.LastWhy}"
				+ $" | inv={Main.playerInventory} mouseIface={p.mouseInterface} delayUse={p.delayUseItem}");
			_frames = _presses = _landed = _swings = _spawned = _hookYields = _noSight = 0;
		}
	}
}
