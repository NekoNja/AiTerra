using System.Linq;
using Terraria;

namespace AiTerra
{
	// 保命反射:每帧都跑、不挂在任何一个动作上。agent 隔几秒才想一次,岩浆和突然掉血等不了它。
	// 只管"活下来"(泡岩浆就跳、垫脚,血低就喝药),不追不打;一段险情开始时推一次 survival 事件叫醒 agent 拿主意。
	// 由 HttpServerSystem 的主线程钩子每帧调,直接写按键,和各协调器一样
	public static class SurvivalReflex
	{
		// 没药可算时的喝药线,也是叫醒 agent 的 low_hp 线:半血。别被小怪蹭两下就喝
		private const float HealFraction = 0.5f;
		// 贴脸挥两下的反射先关着:第一版挥得不稳,打怪该有正经设计
		private static readonly bool SwatBack = false;
		private static bool _alarmSent;              // 一段险情只推一次事件,不是每帧
		private static Microsoft.Xna.Framework.Vector2? _lastPos;   // 上一帧位置,抓"一帧动了几百格"
		// AxisLock 里垫脚反射的名字;放完一块歇几帧再看
		const string Owner = "lava-levee";
		const int LeveeCooldown = 6;

		// 【喝药线按药的回血量算】(11-12 主播,准备打专家):血掉到 上限 - 这瓶药回多少 - 10 就喝。
		// 例:400 血、药回 150 → 290 血喝。不浪费药,又不会等到一半血才喝(专家伤害翻倍,一下可能掉三四成)。
		// 药回血太多(线比上限的 30% 还低)时按 30% 兜底;身上没药按原来的 50%
		public const float MinHealFraction = 0.3f;   // 12-04 #42:FightBreak 也按这条线判"血低于三成,寻路先停"
		public static int HealLine(Player p)
		{
			// 【场上只剩自己、boss 还在:药留到 35% 再喝】(12-05 #9:女皇第六把主播倒、鱼回家,克 250 血手动喝药,
			// 随后 4 秒连吃 167+105+96+85,药在冷却,倒地,女皇剩 2047 跑了)。只剩自己时药水病里没人替你扛,
			// 药要留给真正的急救;排在下面 MateDown(还有人在场时六成就喝)前面
			if (SoleSurvivor(p)) return System.Math.Min(HealLineBase(p), (int)(p.statLifeMax2 * SoleHealFraction));
			// 队友倒了、boss 还在:六成血就喝(11-19,见 BossRegroup.MateDown)
			if (BossRegroup.MateDown(p)) return System.Math.Max(HealLineBase(p), (int)(p.statLifeMax2 * 0.6f));
			return HealLineBase(p);
		}

		public const float SoleHealFraction = 0.35f, SoleManualMaxFraction = 0.6f;
		// 联机、boss 在场(FightBreak.BossInPlay,150 格内),队里别的人都倒了或不在 boss 附近(回家、跑远)= 只剩自己扛。
		// 世界里没有别的玩家(单人)不算:单人一直是自己扛,喝药线不变
		public static bool SoleSurvivor(Player p)
		{
			if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient || p == null || !p.active || p.dead) return false;
			if (!FightBreak.BossInPlay(p, out var boss) || boss == null) return false;
			bool anyMate = false;
			float r = FightBreak.BossPlayCells * 16f;
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.whoAmI == p.whoAmI) continue;
				if (p.team != 0 && m.team != p.team) continue;
				anyMate = true;
				if (!m.dead && System.Math.Abs(m.Center.X - boss.Center.X) <= r && System.Math.Abs(m.Center.Y - boss.Center.Y) <= r) return false;
			}
			return anyMate;
		}

		// 手动 /quick_heal(12-05 #9):只剩自己扛 boss 时血在六成以上不喝(没 force),三成五~六成照喝但回包带警告
		public static string ManualHeal(Player p, bool force)
		{
			if (p == null || !p.active || p.dead) return "{\"ok\":false,\"reason\":\"no_player\"}";
			bool sole = SoleSurvivor(p);
			int line = HealLine(p);
			string info = ",\"hp\":" + p.statLife + ",\"hp_max\":" + p.statLifeMax2 + ",\"heal_line\":" + line + ",\"potion_sick_s\":" + p.potionDelay / 60 + ",\"sole_survivor\":" + (sole ? "true" : "false");
			if (sole && !force && p.statLife > p.statLifeMax2 * SoleManualMaxFraction)
			{
				DiagLog.Write($"[reflex] 手动喝药被拦:只剩自己扛 boss,血{p.statLife}/{p.statLifeMax2} 在六成以上");
				return "{\"ok\":false,\"reason\":\"sole_survivor_high_hp\"" + info
					+ ",\"hint\":\"场上只剩你扛 boss,喝了要背药水病,这期间没人替你扛。血在六成以上先别喝,自动喝药线已压到 " + line + ";真要喝带 {\\\"force\\\":true}\"}";
			}
			string warn = sole && p.statLife > line ? ",\"warning\":\"场上只剩你扛 boss,现在喝了药水病里再挨一套就没药了;自动喝药线是 " + line + "\"" : "";
			if (sole && p.statLife > line) DiagLog.Write($"[reflex] 手动喝药(警告):只剩自己扛 boss,血{p.statLife}/{p.statLifeMax2} 高于线 {line}");
			int before = p.statLife;
			PotionLog.By("手动接口 /quick_heal", () => p.QuickHeal());
			return "{\"ok\":true,\"healed\":" + (p.statLife > before ? "true" : "false") + info + warn + "}";
		}

		// 【按回血最多的那瓶算线】(11-20 day6 B11:抓松露虫时克被打到 61 血都没自动喝药)。
		// 以前用 QuickHeal_GetItemToUse() 挑"这瓶药":原版那个函数按"缺多少血"挑最不浪费的,满血时缺 0,挑的是身上回血最少的那件
		// (蘑菇 15 血),线就成了 上限-15-10 = 425/450(/team 里克 heal_line 425、鱼 405/430)。于是掉 25 血就自动喝 ——
		// 原版这时按缺 25 血挑的是一瓶真药 —— 背上 60 秒药水病,真被打残时药水病还没过,喝不了。
		// 现在按身上能喝的回血药里回血最多的那瓶算(和 11-12 主播定的"上限 - 这瓶药回多少 - 10"本意一样),蘑菇这类只在没别的药时才算
		static int HealLineBase(Player p)
		{
			int heal = BestHeal(p);
			if (heal <= 0) return (int)(p.statLifeMax2 * HealFraction);
			return System.Math.Max(p.statLifeMax2 - heal - 10, (int)(p.statLifeMax2 * MinHealFraction));
		}

		// 身上(主背包 + 虚空袋,和原版 QuickHeal 一样的范围)能喝的回血药里,回血最多的那瓶回多少
		static int BestHeal(Player p)
		{
			int best = 0;
			void Look(Item it)
			{
				if (it == null || it.IsAir || it.stack <= 0 || !it.potion || it.healLife <= 0) return;
				if (IsSummonMaterial(it.type)) return;
				int h = p.GetHealLife(it, true);
				if (h > best) best = h;
			}
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Look(p.inventory[i]);
			if (p.useVoidBag() && p.bank4?.item != null) foreach (var it in p.bank4.item) Look(it);
			return best;
		}

		// 喝药留痕:喝了记一行;该喝没喝(药水病、没药)每段险情记一行。以前 QuickHeal 一点日志都没有,B11 查不出原因
		static bool _healNoted;
		static void HealTrace(Player p, int lifeBefore, int potionsBefore)
		{
			int potionsAfter = PotionCount(p);
			if (potionsAfter < potionsBefore || p.statLife > lifeBefore)
			{
				DiagLog.Write($"[reflex] 喝药 血{lifeBefore}→{p.statLife}/{p.statLifeMax2} 线{HealLine(p)}(药 {potionsBefore}→{potionsAfter})");
				_healNoted = false;
				return;
			}
			if (_healNoted) return;
			_healNoted = true;
			string why = p.potionDelay > 0 ? $"药水病还剩 {p.potionDelay / 60} 秒" : p.QuickHeal_GetItemToUse() == null ? "身上没有回血药" : p.cursed ? "被诅咒" : p.CCed ? "被冻住/石化/缠住" : "原版没喝(原因不明)";
			DiagLog.Write($"[reflex] 该喝药没喝:血{p.statLife}/{p.statLifeMax2} 线{HealLine(p)},{why}");
		}

		// 主背包 58 格里回血药一共几瓶(只用来比喝没喝)
		static int PotionCount(Player p)
			=> p.inventory.Take(58).Where(it => it is { IsAir: false, potion: true } && it.healLife > 0).Sum(it => it.stack);

		// 【召唤物材料不当药喝】(11-16 联机第三天 bug 12:憎恶之蜂要用蜂蜜瓶,做好的 2 瓶挨打时被自动喝药用掉了)。
		// 原版 QuickHeal 挑到的那瓶是 boss 召唤物配方的材料:血没掉到 ReserveLifeFraction 以下就不喝(还有别的药原版会先挑回血多的)
		const float ReserveLifeFraction = 0.25f;
		static System.Collections.Generic.HashSet<int> _summonMats;
		public static bool IsSummonMaterial(int type)
		{
			if (_summonMats == null)
			{
				_summonMats = new();
				for (int i = 0; i < Recipe.numRecipes; i++)
				{
					var r = Main.recipe[i];
					if (r?.createItem == null || r.createItem.IsAir || Terraria.ID.ItemID.Sets.SortingPriorityBossSpawns[r.createItem.type] < 0) continue;
					foreach (var it in r.requiredItem) if (it != null && !it.IsAir) _summonMats.Add(it.type);
				}
			}
			return _summonMats.Contains(type);
		}
		static uint _reserveNoted;
		static bool SkipReserved(Player p)
		{
			var pot = p.QuickHeal_GetItemToUse();
			if (pot == null || !IsSummonMaterial(pot.type) || !Reserving(p)) return false;
			if (HealItem(p) != null) return false;   // 有别的药:QuickHeal(p) 会喝别的
			if (Main.GameUpdateCount - _reserveNoted > 600) { _reserveNoted = Main.GameUpdateCount; DiagLog.Write($"[reflex] 能喝的只有 {pot.Name}(召唤物材料),血 {p.statLife}/{p.statLifeMax2} 没到 {ReserveLifeFraction:P0},先不喝"); }
			return true;
		}

		// 12-04 实测:鱼身上 21 瓶弱效治疗药水 + 12 瓶瓶装蜂蜜,原版 QuickHeal 挑回血多的蜂蜜(召唤物材料),
		// 以前被上面那条拦下后整个不喝了(日志还写"能喝的只有 瓶装蜂蜜"),肉山战一路掉到 84 血才喝蜂蜜,药水病里被血蛭打死。
		// 现在:挑到召唤物材料、血还没到 25% 时,把召唤物材料先藏起来(回血临时记 0)再挑一次,有别的药就喝别的
		static bool Reserving(Player p) => p.statLife >= p.statLifeMax2 * ReserveLifeFraction;
		static T WithoutReserved<T>(Player p, System.Func<T> f)
		{
			var hidden = new System.Collections.Generic.List<(Item it, int heal)>();
			void Hide(Item it) { if (it != null && !it.IsAir && it.healLife > 0 && IsSummonMaterial(it.type)) { hidden.Add((it, it.healLife)); it.healLife = 0; } }
			try
			{
				for (int i = 0; i < 58 && i < p.inventory.Length; i++) Hide(p.inventory[i]);
				if (p.bank4?.item != null) foreach (var it in p.bank4.item) Hide(it);
				return f();
			}
			finally { foreach (var (it, heal) in hidden) it.healLife = heal; }
		}

		// 自动喝药该喝哪瓶:原版挑的;挑到召唤物材料、还没到 25% 血就换不是召唤物材料的那瓶(没有就 null = 先不喝)
		public static Item HealItem(Player p)
		{
			var pot = p.QuickHeal_GetItemToUse();
			if (pot == null || !IsSummonMaterial(pot.type) || !Reserving(p)) return pot;
			return WithoutReserved(p, () => p.QuickHeal_GetItemToUse());
		}

		// 自动喝药都走这里(原版 QuickHeal,召唤物材料按上面的规矩先留着)
		public static void QuickHeal(Player p)
		{
			var pot = p.QuickHeal_GetItemToUse();
			if (pot != null && IsSummonMaterial(pot.type) && Reserving(p)) WithoutReserved(p, () => { p.QuickHeal(); return 0; });
			else p.QuickHeal();
		}


		public static void Tick()
		{
			var p = Main.LocalPlayer;
			if (p is not { active: true, dead: false }) { _alarmSent = false; _lastPos = null; return; }
			NoteWarp(p);

			// 岩浆免疫还够(黑曜石皮剩 3 秒以上或熔岩靴):岩浆不算险情,不冻液面、不跳、不垫 ——
			// 这时寻路是从岩浆里走的,反射一伸手就和它抢身体(1104 地狱:喝了药泡岩浆里,反射一直往脚下垫石块、
			// 拿着 Move 不放,挖矿和手动按键全被吃掉)
			bool immune = LavaWade.ImmuneTicks >= LavaWade.ReflexTicks;
			// 先把脚下液面凝固,排在所有岩浆处理前面:进去以后就得和浮力赛跑,深池出不来
			if (!immune && Config.I.FreezeLavaUnderFeet) Concessions.FreezeLavaBeneath(p);
			bool touching = !immune && TouchesLava(p);
			bool inLava = touching || (!immune && p.lavaWet);

			// 喝药按 HealLine(见上,boss 战里提前喝:1104 肉山第二战一瓶没少就被打穿);叫醒 agent 的 low_hp 仍是半血,
			// 不然每蹭一下都唤醒一次
			bool needHeal = p.statLife <= HealLine(p);
			bool danger = inLava || p.statLife < p.statLifeMax2 * HealFraction;

			EscapeLava(p, inLava, touching);
			DrinkIfNeeded(p, inLava, needHeal);
			if (SwatBack) Swat(p);

			// 险情开始时叫醒 agent 一次,怎么逃怎么打它定;反射只是争取时间。险情过去再复位
			if (!danger) { _alarmSent = false; return; }
			if (_alarmSent) return;
			_alarmSent = true;
			HttpServerSystem.PushEvent("survival",
				$"{{\"kind\":\"{(inLava ? "lava" : "low_hp")}\",\"hp\":{p.statLife},\"max_hp\":{p.statLifeMax2}}}");
		}

		// 一帧动了几百格 = 传送或碰撞崩了。把那一帧的真实数字打出来,猜不出来就量
		static void NoteWarp(Player p)
		{
			var now = p.position;
			if (_lastPos is { } was)
			{
				float dx = now.X - was.X, dy = now.Y - was.Y;
				if (System.MathF.Abs(dx) > 160f || System.MathF.Abs(dy) > 160f)
					DiagLog.Write($"[warp] 一帧位移 dx={dx:0.#}px({dx / 16f:0.#}格) dy={dy:0.#}px vx={p.velocity.X:0.##} vy={p.velocity.Y:0.##} w={p.width} h={p.height} →({(int)(now.X / 16f)},{(int)(now.Y / 16f)})");
			}
			_lastPos = now;
		}

		// 泡着就按跳(抵消下沉,给垫块争取时间),碰到岩浆就往脚下垫一格。
		// 跳只在自己抢到 Jump 轴时按,不然和寻路派的跳打架。
		// 挂在地狱直通车的绳上不跳不垫:一按跳就松了绳,人掉进岩浆(1105 1919 行岩浆湖烧死);
		// 绳上的逃法是顺绳往上爬,RopeDown 沾到岩浆自己会爬。药照喝
		static void EscapeLava(Player p, bool inLava, bool touching)
		{
			bool onShaftRope = RopeDown.ManagesBreath();
			if (!onShaftRope && inLava && AxisLock.Take(Owner, Ax.Jump, () => TouchesLava(Main.LocalPlayer)))
				p.controlJump = true;
			// 一离开岩浆立刻放锁,拿着不放寻路一步都走不了
			if (!onShaftRope && touching) LavaLevee(p);
			else AxisLock.Release(Owner);
		}

		// 原版 QuickHeal 自己认药水病冷却,每帧调也安全(冷却中是空操作)
		static void DrinkIfNeeded(Player p, bool inLava, bool needHeal)
		{
			bool want = inLava || needHeal;
			if (!want || SkipReserved(p))
			{
				if (!needHeal) _healNoted = false;
				return;
			}
			int life = p.statLife, bottles = PotionCount(p);
			string who = inLava ? "保命反射(泡在岩浆里)" : "保命反射(血低于喝药线)";   // 11-30 bug 14:记下是谁喝的
			PotionLog.By(who, () => QuickHeal(p));
			HealTrace(p, life, bottles);
		}

		// 够得着的敌人就挥两下。纯反射,不追,出了圈就松手
		static void Swat(Player p)
		{
			// 圈子半径 3.5 格
			if (ClosestFoe(p, 56f) is not { } foe || BestWeaponSlot(p) is not (>= 0 and var slot)) return;
			Cursor.AimPx(foe.Center.X, foe.Center.Y);
			p.selectedItem = slot;
			p.controlUseItem |= p.itemTime == 0;
		}

		// 碰撞箱碰到岩浆没有,一滴都算:零点几格的岩浆照样困人,而那种深度下 lavaWet 是假的。
		// 扫碰撞箱盖到的每一格,有岩浆就算
		static bool TouchesLava(Player p)
		{
			int left = (int)(p.position.X / 16f), right = (int)((p.position.X + p.width - 1) / 16f);
			int top = (int)(p.position.Y / 16f), bottom = (int)((p.position.Y + p.height - 1) / 16f);
			for (int y = top; y <= bottom; y++)
				for (int x = left; x <= right; x++)
					if (Predicates.InBounds(x, y) && Main.tile[x, y] is { LiquidAmount: > 0 } t && t.LiquidType == Terraria.ID.LiquidID.Lava)
						return true;
			return false;
		}

		// 垫脚反射的小状态:放完一块歇几帧;"没方块"只记一次;上次是谁占着 Move(变了才记日志)
		static (int wait, bool noBlockNoted, string heldBy) _levee = (0, false, "");

		// 泡在岩浆里只做一件事:往脚下那一格垫一块、踩住,别再往下沉。放置走 PlaceAction,
		// 它按下去那帧会抹掉液体(不然原版 CheckLavaBlocking 一路拒)。
		// 【不填一片】:以前把碰撞箱盖到的岩浆格全填了,人升一格又盖到新的,填出 5 宽 6 高的实心坨把自己封死
		// (日志 57696~57735 连填 14 块),寻路的边全被挡,泛洪只剩 1 格,在 1057↔1065 无限往返。
		// 只垫脚下一列,四周和头顶留空,剩下的交给寻路(规划器在岩浆里也会放块)
		static void LavaLevee(Player p)
		{
			if (PlaceAction.IsRunning) { _levee.wait = 0; return; }
			// Use 和 Move 都要:放一格要 90 帧,中途寻路把人挪走就 out_of_reach 作废(日志 29503 开填、29625 被挪开,一块没成)
			if (!AxisLock.Take(Owner, Ax.Use | Ax.Move, () => TouchesLava(Main.LocalPlayer)))
			{
				string holder = AxisLock.Held(Ax.Move);
				if (holder != _levee.heldBy)
				{
					_levee.heldBy = holder;
					DiagLog.Write($"[lava-levee] 控制权在 {holder} 手里,等它放开 ({AxisLock.Dump()})");
				}
				return;
			}
			_levee.heldBy = "";
			if (_levee.wait > 0) { _levee.wait--; return; }

			int col = ActExecutor.OriginCx(p), below = ActExecutor.OriginCy(p) + 1;
			if (!Predicates.InBounds(col, below)) return;
			// 脚下已经实了 = 不沉了,后面是寻路的事。方块的锚点比平台严(只认四邻实心),
			// 没锚就放不上,与其对空气挥手不如放开控制权让寻路找有锚的地方
			if (Main.tile[col, below].HasTile || !Anchors.Block(col, below)) { AxisLock.Release(Owner); return; }

			int block = Unstick.BlockItem(p);
			if (block < 0)
			{
				if (_levee.noBlockNoted) return;
				_levee.noBlockNoted = true;
				DiagLog.Write("[lava-levee] 泡在岩浆里,身上一块方块也没有");
				return;
			}
			_levee.noBlockNoted = false;
			bool ok = PlaceAction.Start(block.ToString(), col, below, 1, 0, 0, true, out string why);
			if (ok) _levee.wait = LeveeCooldown;
			DiagLog.Write(ok ? $"[lava-levee] 垫脚下 ({col},{below}) 物品 {block}" : $"[lava-levee] 垫 ({col},{below}) 没开工:{why}");
		}

		// 圈内最近的活着、会伤人的非友方
		static NPC ClosestFoe(Player p, float rangePx)
		{
			NPC hit = null;
			float near = rangePx;
			for (int k = 0; k < Main.maxNPCs; k++)
			{
				if (Main.npc[k] is not { active: true, friendly: false } n || n.damage <= 0 || n.life <= 0) continue;
				float d = Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center);
				if (d >= near) continue;
				near = d;
				hit = n;
			}
			return hit;
		}

		// 快捷栏里最好的武器:纯武器(不带镐斧锤)压过工具,同类比伤害,一样高取靠前的。蓝不够放不出的法杖不算
		// (1.4.5 魔力 V2 照样能放,由 ManaUsable 判)
		static int BestWeaponSlot(Player p)
		{
			int pick = -1;
			(bool pure, int dmg) top = (false, 0);
			for (int s = 0; s < 10; s++)
			{
				var w = p.inventory[s];
				if (w == null || w.IsAir || w.damage <= 0 || w.useStyle == 0 || !Port145Compat.ManaUsable(p, w)) continue;
				var key = (pure: (w.pick | w.axe | w.hammer) == 0, dmg: w.damage);
				bool better = key.pure != top.pure ? key.pure : key.dmg > top.dmg;
				if (!better) continue;
				top = key;
				pick = s;
			}
			return pick;
		}
	}
}
