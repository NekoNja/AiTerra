using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【召唤 boss / 用召唤物】(11-08 直播,主播:"召唤 boss 的时候有一段时间不会动,自动战斗不开")。
	// 以前肥鱼自己:/combat off(连走位一起关)→ tb_hold → /control use_item → 查 /state → /combat on,
	// 每一步一轮工具调用,人站着不躲被打;主播只好按 Esc 暂停救人。现在一条命令:
	//   - 举着召唤物那几帧 Use 归这里,Combat 和 FightCoordinator 看到 HoldsHand 就不换手;走位一直开着照常躲
	//   - 判据是召唤物真少了一个(原版用掉才扣),不是键按下去了;没用掉(白天、不在对的地形)就再试,几次都不行报原因
	//   - 用完马上放手,战斗接着打刚出来的 boss
	// 写法照 Recall(回城)
	public static class SummonJob
	{
		const string Owner = "summon";
		const int DefaultTries = 3, MaxTries = 10;
		const int AttemptTicks = 120;
		const int RetryGapTicks = 15;

		enum Ph { Idle, Walk, Use, Gap, Kill, Done }
		static Ph _ph = Ph.Idle;
		static int _tries, _maxTries, _ticks, _slot, _type, _countBefore;
		static bool _swung;
		static string _why = "", _name = "";
		// 【召唤物不消耗时也认得出用掉了】(11-13 联机直播):服务器装了更好的体验,召唤物用了不扣,
		// 只看"少了一个"永远判不成功 → 又按两次(boss 在场原版不让用)→ 报"3次都没用掉",前半场一直举着召唤物不开枪。
		// 现在开按前记下场上的 boss,出来新的就算成功;挥完再等 GraceTicks 让服务器把 boss 同步过来再判失败
		static readonly System.Collections.Generic.HashSet<int> _bossesBefore = new();
		static int _graceTicks;
		const int GraceTicks = 75;
		// 【用完把召唤物换回原来那格】(11-13 弹幕:召唤物把武器替了切不出来)。HomeSlot 把背包里的召唤物换上热键栏,
		// 以前用完就留在那,原来那格的东西被换进背包深处;现在记下换了哪两格,结束时换回去,手也换回原来那格
		static int _homeFrom = -1, _homeTo = -1, _prevSelected = -1;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Use or Ph.Gap or Ph.Kill;
		public static bool Walking => _ph == Ph.Walk;
		public static bool HoldsHand => _ph == Ph.Use;
		// 【光之女皇:放出七彩草蛉再打死它】(11-11)。原版 DoDeathEvents(IL 核对):草蛉 661 死时玩家打过它、场上没有 636,
		// 就在它头顶 200px 召出女皇。用 4961 只是把它放出来,所以放出来后进 Kill 段:Combat 平时滤掉血≤5 没伤害的小动物,
		// 这段把 661 当敌怪打。看到 636 出来算成功
		public static bool KillLacewing => _ph == Ph.Kill;
		const int KillTicks = 60 * 15;

		// itemType:物品 id。调用方按名字查好再给
		// 召夜间 boss 时离天亮偏短的提醒(见 Flow/NightBoss.cs),写进状态回包
		public static string Warn = "";

		// here:不看地方就地召(SummonSite 只记一句提醒);walk:false = 地方不对直接拒,不自动走过去
		public static bool Start(int itemType, int tries, out string why, bool allowDay = false, bool force = false, bool here = false, bool walk = true)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (itemType <= 0) { why = "no_item"; return false; }
			// 【原版时间条件先查】(12-01 清单 20:白天召克眼不先查,举 3 次才报"一直没举起来")。不满足直接说原因和还要等多久
			if (VanillaBlock(itemType) is { Length: > 0 } vb) { why = vb; DiagLog.Write($"[summon] 不召:{vb}"); return false; }
			// 【举不起来的东西别去按】(11-19 联机第五天 鱼 bug 9:光明钥匙 /summon 3 次,每次按 2 秒报"一直没举起来(白天、不在对的地形?)",
			// 其实钥匙原版 useStyle=0 根本不能用,召宝箱怪要放进空箱子关上)。宝箱怪钥匙指到 /mimic_summon,别的 useStyle=0 直接说不能用
			if (MimicSummon.NotUsable(itemType, out string nu)) { why = nu; DiagLog.Write($"[summon] 不召:{nu}"); return false; }
			if (Count(p, itemType) <= 0) { why = "not_in_inventory"; return false; }
			if (AlreadyRunning(itemType) is { Length: > 0 } ar) { why = "event_already_running: " + ar; return false; }   // 11-20 bug 7
			// 【夜间 boss 先算剩余夜晚】(11-19 联机第五天 克 bug 4:凌晨才召机械骷髅王,天亮没打完狂暴,两人被撞死两次)
			NightBoss.Check(itemType, force, out string nightWarn, out string refuse);
			if (refuse != null) { why = refuse; DiagLog.Write($"[summon] 不召:{refuse}"); return false; }
			Warn = nightWarn;
			if (Warn.Length > 0) DiagLog.Write($"[summon] 提醒:{Warn}");
			// 原版 ShouldEmpressBeEnraged = Main.dayTime:白天召的女皇狂暴,战斗中只要是白天她的招一律 9999 伤害(IL 核对 AI_120_HallowBoss)
			if (itemType == ItemID.EmpressButterfly && EmpressRage(p) is { Length: > 0 } er && !allowDay) { why = er; return false; }
			if (itemType == ItemID.EmpressButterfly && NPC.AnyNPCs(NPCID.HallowBoss)) { why = "empress_already_here"; return false; }
			// 11-24 克文第 8 条:这件召唤物召的 boss 已经在场(主播同时用了蠕虫诱饵),原版不让再用,
			// 以前照样按 3 次报 failed。直接说已经在场
			if (TargetUp(itemType) is { Length: > 0 } upName) { why = $"already_active:{upName} 已经在场(可能是队友召的),不用再召,{Lang.GetItemNameValue(itemType)} 留着"; DiagLog.Write($"[summon] 不召:{why}"); return false; }
			// 【天界符按原版条件先查】(11-28 修 11-27 鱼 bug 2,见 SigilBlock):倒计时已经在走 / 有 boss、天界柱、入侵 / 离教徒石板近,按下去也举不起来
			if (itemType == ItemID.CelestialSigil && SigilBlock(out bool soon) is { Length: > 0 } sb)
			{
				why = (soon ? "already_active:" : "sigil_blocked:") + sb;
				DiagLog.Write($"[summon] 不召:{why}");
				return false;
			}
			// 【召唤地点】(11-25/26 大师档:地下神圣召史莱姆皇后、地下雪原召鹿角怪)。不在地表线以上 / 群系不对 → 先走过去(见 Flow/SummonSite.cs)
			SummonSite.ResetCache();
			var site = SummonSite.Here(p, itemType);
			SummonSite.Target dest = null;
			if (!site.Ok && here)
			{
				Warn = (Warn.Length > 0 ? Warn + ";" : "") + $"here:true 就地召({site.Code}:{site.Detail})";
				DiagLog.Write($"[summon] 地方不对但 here:true,就地召:{site.Code} {site.Detail}");
			}
			else if (!site.Ok)
			{
				if (!walk) { why = $"{site.Code}:{site.Detail}。去掉 walk:false 会自动走过去再召;真要就地召加 \"here\":true"; DiagLog.Write($"[summon] 不召:{why}"); return false; }
				dest = SummonSite.Pick(p, itemType, out string pickWhy);
				if (dest == null) { why = $"{site.Code}:{site.Detail};没地方可去:{pickWhy}。真要就地召加 \"here\":true"; DiagLog.Write($"[summon] 不召:{why}"); return false; }
			}
			if (IsRunning) Finish("stopped", "换了一个召唤");
			_site = site; _dest = dest;
			_allowDay = allowDay; _force = force;
			_type = itemType;
			_name = Lang.GetItemNameValue(itemType);
			_maxTries = System.Math.Clamp(tries <= 0 ? DefaultTries : tries, 1, MaxTries);
			_tries = 0;
			_eventsAtStart = EventKey();
			_invReportsAtStart = InvasionReports.Count;
			_homeFrom = _homeTo = -1;
			_prevSelected = p.selectedItem;
			Outcome = "running";
			Reason = "";
			if (dest != null)
			{
				_walkTicks = 0; _walkLegs = 1;
				StartWalk(dest);
				DiagLog.Write($"[summon] {site.Code}:{site.Detail};先走去 {dest.Name} ({dest.X},{dest.Y}) {dest.Dist} 格再用 {_name}");
				return true;
			}
			DiagLog.Write($"[summon] 开始 用 {_name}(id {itemType})最多{_maxTries}次,战斗和走位不关");
			Begin(p);
			SummonTp.Arm("用 " + _name + " 召唤");
			return true;
		}

		// ---------- 先走到能召的地方 ----------
		static SummonSite.Verdict _site = new();
		static SummonSite.Target _dest;
		static bool _allowDay, _force;
		static int _walkTicks, _walkLegs, _navX, _navY;
		const int WalkMaxTicks = 60 * 300, WalkCheckTicks = 20, MaxWalkLegs = 3;

		static void StartWalk(SummonSite.Target d)
		{
			_dest = d;
			_navX = d.X; _navY = d.Y;
			_ph = Ph.Walk;
			_why = $"{_site.Code}:走去 {d.Name} ({d.X},{d.Y}) 再召";
			RecedingNav.Start(d.X, d.Y, d.Arena ? RecedingNav.Mode.Stand : RecedingNav.Mode.Near);
		}

		// 这趟寻路还是我发的(别人发了新目标就不是了)
		static bool OwnNav() => RecedingNav.Active && RecedingNav.RequestedWx == _navX && RecedingNav.RequestedWy == _navY;

		// 走到了/走的路上已经合格了:按原版再查一遍时间(走路花了时间),然后开始用
		static void WalkTick(Player p)
		{
			_walkTicks++;
			bool navOn = RecedingNav.Active;
			if (navOn && !OwnNav()) { Finish("stopped", "寻路被别的命令换了目标,召唤取消(要召再发 /summon)"); return; }
			if (_walkTicks > WalkMaxTicks) { Finish("failed", $"{_site.Code}:走去 {_dest?.Name} {WalkMaxTicks / 60} 秒没走到,没召"); return; }
			if (navOn && _walkTicks % WalkCheckTicks != 0) return;
			bool grounded = p.velocity.Y == 0f;
			var v = SummonSite.Here(p, _type);
			// 去场地的:走到站位附近(或寻路已经停了)才召,在平台上打;去普通地表的:路上一合格就停下召
			bool atDest = _dest == null || System.Math.Abs((int)(p.Center.X / 16f) - _dest.X) <= 4 && System.Math.Abs(Nav.Game.NavSnapshot.FeetRowOf(p) - _dest.Y) <= 4;
			bool ready = v.Ok && grounded && (_dest == null || !_dest.Arena || atDest || !navOn);
			if (ready)
			{
				if (OwnNav()) RecedingNav.Stop();
				if (!PreUse(out string refuse)) { _site = v; Finish("failed", refuse); return; }
				_site = v;
				// 走路期间战斗换过手、可能起了血月:按到了这一刻重记
				_prevSelected = p.selectedItem;
				_eventsAtStart = EventKey();
				DiagLog.Write($"[summon] 到了 {_dest?.Name}(脚 {v.Feet} 行,地表线 {v.Line} 行 {v.Src}),开始用 {_name}");
				Begin(p);
				SummonTp.Arm("用 " + _name + " 召唤");
				return;
			}
			if (navOn) return;
			// 寻路停了,人还不合格(在空中就等落地再判)
			if (!grounded && _walkTicks < WalkMaxTicks) return;
			string last = RecedingNav.LastStop ?? "";
			if (last == "done" && _walkLegs < MaxWalkLegs)
			{
				// 走到了但还不算(群系地图和原版 Zone 差一点、这列地表线估错):这一处附近拉黑,从这里再挑一次
				SummonSite.AvoidCols.Add(_navX);
				var d2 = SummonSite.Pick(p, _type, out _);
				if (d2 != null && (System.Math.Abs(d2.X - _navX) > 8 || System.Math.Abs(d2.Y - _navY) > 8))
				{
					_walkLegs++;
					_site = v;
					DiagLog.Write($"[summon] 走到了还不合格({v.Code}:{v.Detail}),换去 {d2.Name} ({d2.X},{d2.Y})");
					StartWalk(d2);
					return;
				}
			}
			_site = v;
			Finish("failed", $"{v.Code}:{v.Detail};走去 {_dest?.Name} ({_navX},{_navY}) 没走成(寻路 {last} {RecedingNav.LastDetail}),没召");
		}

		// 【女皇会不会狂暴】(11-29 颠倒世界):普通世界按 Main.dayTime;颠倒世界(remix,天顶也算)原版 NPC.ShouldEmpressBeEnraged 改成
		// "女皇中心在 worldSurface 以上" —— 一旦到过就锁定狂暴(empressRageMode)到离场,狂暴后夜里/白天 53400 帧后还会直接走(NPC.cs:47089/47989),
		// 跟白天黑夜无关。她绕着人飞,上下离人几十格,人脚要在地表线下 EmpressRemixMargin 行以下才稳。返回空串 = 不会狂暴
		const int EmpressRemixMargin = 120;
		static string EmpressRage(Player p)
		{
			if (global::AiTerra.Terrain.RemixLayers.On)
			{
				int feet = p == null ? 0 : (int)((p.position.Y + p.height) / 16f);
				return feet > (int)Main.worldSurface + EmpressRemixMargin ? ""
					: $"remix_empress_enraged(颠倒世界:光之女皇只要飞到 {(int)Main.worldSurface} 行(原版地表线)以上就锁定狂暴、一下 9999,白天黑夜都一样;人在 {feet} 行,要到 {(int)Main.worldSurface + EmpressRemixMargin} 行以下再召。真要召加 \"day\":true)";
			}
			return Main.dayTime ? "daytime_empress_enraged(白天召光之女皇是狂暴的,一下 9999;等天黑。真要白天打加 \"day\":true)" : "";
		}

		// 【原版用召唤物的时间/事件条件】(tML 1.4.4.9 Player.ItemCheck 53499 行起、ItemCheck_UseBossSpawners 43430 行起核对):
		//   可疑眼球(克眼)/机械魔眼/机械虫/机械骷髅头:!Main.IsItDay()(颠倒世界 IsItDay 恒假,随时能用);史莱姆王冠任意时间;
		//   南瓜月勋章/调皮礼物:夜里且没有南瓜月/霜月/撒旦军队;日耀碑:白天、没日食、困难模式;血泪:夜里且不是血月。
		//   群系条件(蠕虫诱饵要腐化、血腥脊椎要猩红、憎恶之蜂要丛林、明胶水晶要神圣、鹿角怪要雪原)交给 SummonSite 先走过去。
		//   不是举起来用的:向导巫毒娃娃(扔进地狱岩浆,/wof_summon)、裁缝巫毒娃娃(戴着它夜里打死裁缝)、骷髅王(夜里跟地牢门口的老人对话选"诅咒")。
		// 返回 "" = 原版条件满足;否则是给 agent 看的原因 + 还要等多少现实秒
		public static string VanillaBlock(int type)
		{
			string name = Lang.GetItemNameValue(type);
			switch (type)
			{
				case ItemID.SuspiciousLookingEye:
				case ItemID.MechanicalEye:
				case ItemID.MechanicalWorm:
				case ItemID.MechanicalSkull:
					if (!Main.IsItDay()) return "";
					return $"need_night: {name} 原版只能夜里用(白天按了举不起来)。现在 {NightBoss.Clock()} 白天,离天黑(19:30)还有 {WaitText(DayLeftTicks())}。"
						+ "先干别的,天黑再召;要快可以全队上床睡觉加速时间";
				case ItemID.PumpkinMoonMedallion:
				case ItemID.NaughtyPresent:
					if (Main.dayTime) return $"need_night: {name} 原版只能夜里用。现在 {NightBoss.Clock()} 白天,离天黑还有 {WaitText(DayLeftTicks())}";
					if (Terraria.GameContent.Events.DD2Event.Ongoing) return $"event_running: 撒旦军队进行中,原版不让用 {name}";
					return "";   // 南瓜月/霜月已经在进行由 AlreadyRunning 报
				case ItemID.SolarTablet:
					if (!Main.hardMode) return $"need_hardmode: {name} 要困难模式才能用";
					if (!Main.dayTime) return $"need_day: {name} 原版只能白天用。现在 {NightBoss.Clock()} 夜里,离天亮(4:30)还有 {WaitText(NightLeftTicks())}";
					return "";
				case ItemID.BloodMoonStarter:   // 血泪
					if (Main.dayTime) return $"need_night: {name} 原版只能夜里用。现在 {NightBoss.Clock()} 白天,离天黑还有 {WaitText(DayLeftTicks())}";
					return "";
				case ItemID.ClothierVoodooDoll:
					return $"item_not_usable: {name} 不是举起来用的:原版要夜里戴着它打死裁缝才出骷髅王;不想杀裁缝就夜里去地牢门口跟老人对话选「诅咒」"
						+ (Main.dayTime ? $"(现在 {NightBoss.Clock()} 白天,离天黑还有 {WaitText(DayLeftTicks())})" : "");
			}
			return "";
		}

		// 白天还剩多少游戏帧(原版白天 54000 帧,Main.time 从 4:30 起数);夜里返回 0
		static double DayLeftTicks() => Main.dayTime ? System.Math.Max(0, Main.dayLength - Main.time) : 0;
		static double NightLeftTicks() => Main.dayTime ? 0 : System.Math.Max(0, Main.nightLength - Main.time);

		// 游戏帧 → "约 N 秒(M 分钟)现实时间";按 Main.dayRate 算(睡觉/时间加速时会更快)
		static string WaitText(double ticks)
		{
			double rate = System.Math.Max(1.0, Main.dayRate);
			int sec = (int)System.Math.Ceiling(ticks / 60.0 / rate);
			return sec >= 120 ? $"约 {sec} 秒现实时间(约 {sec / 60} 分钟)" : $"约 {sec} 秒现实时间";
		}

		// 用之前再查一遍会变的条件(走路期间可能天亮了、队友先召了)
		static bool PreUse(out string refuse)
		{
			refuse = null;
			if (VanillaBlock(_type) is { Length: > 0 } vb) { refuse = vb; return false; }   // 走路期间天亮了
			if (_type == ItemID.EmpressButterfly && EmpressRage(Main.LocalPlayer) is { Length: > 0 } er && !_allowDay) { refuse = er; return false; }
			NightBoss.Check(_type, _force, out string nw, out string nr);
			if (nr != null) { refuse = nr; return false; }
			if (nw.Length > 0) Warn = nw;
			if (TargetUp(_type) is { Length: > 0 } up) { refuse = $"already_active:{up} 走路的时候已经出来了(可能是队友召的),没用 {_name}"; return false; }
			if (_type == ItemID.CelestialSigil && SigilBlock(out bool soon) is { Length: > 0 } sb) { refuse = (soon ? "already_active:" : "sigil_blocked:") + sb; return false; }
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why);
		}

		static void Begin(Player p)
		{
			_tries++;
			_ticks = 0;
			_swung = false;
			_graceTicks = 0;
			_why = "";
			_pressTicks = 0; _maxAnim = 0;
			_countBefore = Count(p, _type);
			_bossesBefore.Clear();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n != null && n.active && (DamageMeter.CountsAsBoss(n) || n.type == NPCID.EmpressButterfly)) _bossesBefore.Add(i);
			}
			_ph = Ph.Use;
		}

		// 按下以后场上多了 boss(草蛉也算,放出来就是它)
		static bool NewBossAppeared()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || _bossesBefore.Contains(i)) continue;
				if (_type == ItemID.EmpressButterfly ? n.type == NPCID.EmpressButterfly : DamageMeter.CountsAsBoss(n)) return true;
			}
			return false;
		}

		// 把换上热键栏的召唤物换回原来那格;那两格被别的动过(用光了、被挪走)就不动
		static void RestoreSlots(Player p)
		{
			if (p == null) return;
			if (_homeFrom > 9 && _homeTo >= 0 && _homeTo <= 9 && _homeFrom < p.inventory.Length)
			{
				var atHome = p.inventory[_homeTo];
				if (atHome == null || atHome.IsAir || atHome.type == _type)
				{
					var tmp = p.inventory[_homeTo]; p.inventory[_homeTo] = p.inventory[_homeFrom]; p.inventory[_homeFrom] = tmp;
					DiagLog.Write($"[summon] 召唤物换回第 {_homeFrom} 格,热键栏第 {_homeTo} 格还原");
				}
			}
			if (_prevSelected >= 0 && _prevSelected <= 9 && p.selectedItem == _slot && p.itemAnimation == 0) p.selectedItem = _prevSelected;
			_homeFrom = _homeTo = -1;
		}

		static void Finish(string outcome, string reason)
		{
			if (_ph == Ph.Walk && OwnNav()) RecedingNav.Stop();
			(Outcome, Reason, _ph) = (outcome, reason, Ph.Done);
			AxisLock.Release(Owner);
			Player p = Main.LocalPlayer;
			if (p is not null) p.controlUseItem = false;
			RestoreSlots(p);
			DiagLog.Write($"[summon] 结束 {outcome} {reason} 试了{_tries}次");
			CombatLog.Note("summon", $"{outcome} {reason} 试了{_tries}次");
		}

		// 每帧在 SetControls 里调,排在 Combat 前面。只写换手和按键,不碰走位
		public static void Tick(Player p)
		{
			if (!IsRunning) return;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (_ph == Ph.Walk) { WalkTick(p); return; }

			if (_ph == Ph.Kill)
			{
				if (NPC.AnyNPCs(NPCID.HallowBoss)) { Finish("done", $"放出 {_name} 打死了,出来了 {BossNow()}"); return; }
				if (++_ticks > KillTicks) { Finish("failed", $"放出 {_name} {KillTicks / 60} 秒没打死它"); return; }
				// 草蛉没了女皇也没出来:被别人抓了/飞走消失。死的那帧女皇就出来了,留 10 帧余量
				if (_ticks > 10 && !NPC.AnyNPCs(NPCID.EmpressButterfly)) { Finish("failed", $"放出来的 {_name} 不见了,女皇没出来"); return; }
				return;
			}

			// 【事件开了也算】(11-20 联机第六天 bug 7:调皮礼物开霜月,召唤物不消耗、又不出 boss,/summon 报"3次都没用掉…一直没举起来",
			// 其实第一下就开了霜月,后面两次是霜月已经在进行、原版不让再用)。开工后多了一个事件(霜月/南瓜月/日食/血月/入侵…)就算成功
			// 【天界符:倒计时开始就算成功】(11-28 修 11-27 鱼 bug 2)。原版(1.4.5.8 Player.ItemCheck 44386 行)挥天界符不出 boss,
			// 是 WorldGen.StartImpendingDoom(720):「末日将至」倒计时 12 秒(联机发 61/-8 给服务器,服务器开倒计时再用 103 号包同步下来),
			// 倒计时走完服务器才在【离地图正中上空最近的玩家】身上刷月总(Main.cs 66018 NPC.SpawnOnPlayer(Player.FindClosest(...)))。
			// 天界符又不消耗,以前只认"少了一个/75 帧内出新 boss":第 1 次其实召成了,判"举了但没用掉";
			// 第 2、3 次倒计时在走,原版 NPC.AnyDanger()(MoonLordCountdown>0)不让用,判"一直没举起来(白天、地形?)";
			// 12 秒后月总自己出来了——正好那时鱼下到了地面,看着像"地面能召、平台不能"。11-27 三次全是这样(鱼日志 310174/328884/338565)
			if (_type == ItemID.CelestialSigil && NPC.MoonLordCountdown > 0)
			{
				int sigLeft = Count(p, _type); // 11-28 单人实测:tML(1.4.4)天界符会扣一个(2→1),只有 1.4.5.8 不消耗;按实际数量写
				Finish("done", $"用了 {_name}" + (sigLeft < _countBefore ? $"(扣了一个,还剩 {sigLeft})" : "(没扣)") + $":原版「末日将至」倒计时开始,约 {NPC.MoonLordCountdown / 60 + 1} 秒后月亮领主出现在离地图正中上空最近的玩家身边"
					+ $"(现在是 {MoonLordTargetName()};跟谁召的、站哪召的无关),等它出来再打,别再按天界符");
				return;
			}

			string evNow = EventKey();
			if (IsEventItem(_type) && evNow != _eventsAtStart && EventStarted(_eventsAtStart, evNow) is { Length: > 0 } started)
			{
				Finish("done", $"用了 {_name},{started}" + (Count(p, _type) < _countBefore ? "" : "(召唤物没扣,不消耗)"));
				return;
			}
			// 【入侵类召唤物按服务器的入侵进度包判成功】(12-05 克 #14:哥布林战旗被「更好的体验」改成不消耗,第一次就开了入侵
			// (world_event invasion type 1),/summon 看战旗还在、Main.invasionType 还是 0,判"没用掉"重试 3 次报失败)。
			// 联机时服务器 StartInvasion 后只发 78 号包(入侵进度,图标 = 入侵类型+3),客户端的 invasionType 要等下一个世界数据包才变。
			// 这里认:开工以后收到了这种入侵的进度包(InvasionReports,挂 Main.ReportInvasionProgress)
			if (InvasionOf(_type) is int wantInv && wantInv > 0 && InvasionReports.SeenSince(_invReportsAtStart, wantInv + 3))
			{
				Finish("done", $"用了 {_name},开了入侵({InvasionName(wantInv)},服务器发来入侵进度)" + (Count(p, _type) < _countBefore ? "" : "(召唤物没扣,不消耗)"));
				return;
			}

			// 用掉了:召唤物少了一个,或者场上出来了新 boss(召唤物不消耗时只有这一条)
			bool consumed = Count(p, _type) < _countBefore;
			if (consumed || NewBossAppeared())
			{
				if (_type == ItemID.EmpressButterfly)
				{
					AxisLock.Release(Owner);
					p.controlUseItem = false;
					_ph = Ph.Kill;
					_ticks = 0;
					RestoreSlots(p);
					DiagLog.Write("[summon] 草蛉放出来了,交给战斗打死它");
					return;
				}
				string boss = BossNow();
				string how = consumed ? $"用掉了 {_name}" : $"用了 {_name}(没扣,召唤物不消耗)";
				Finish("done", boss.Length > 0 ? $"{how},出来了 {boss}" : how);
				return;
			}

			if (_ph == Ph.Gap)
			{
				if (++_ticks >= RetryGapTicks) Begin(p);
				return;
			}

			// 挥完了还没见 boss:联机时 boss 由服务器生成再同步下来,等一会儿,别马上再按(boss 一出来原版就不让再用)
			if (_swung && p.itemAnimation == 0 && ++_graceTicks < GraceTicks)
			{
				p.controlUseItem = false;
				return;
			}

			if (++_ticks > AttemptTicks || _swung && p.itemAnimation == 0)
			{
				// 11-28:失败原因写实际看到的(按了几帧、itemAnimation、手上拿的什么、用物品键在谁手上、脚下是什么),不再猜"白天/地形"。
				// 天界符另外按原版条件逐条查(SigilBlock),查得出哪条不满足就写哪条
				string ar2 = AlreadyRunning(_type);
				string cond = _type == ItemID.CelestialSigil ? SigilBlock(out _) : "";
				string obs = Observed(p);
				string why = _swung ? (_why.Length > 0 ? _why : "举了但没用掉")
						+ (_type == ItemID.CelestialSigil ? (cond.Length > 0 ? ";原版条件:" + cond : ";我这边原版条件都满足、也挥出去了,服务器没开倒计时(服务器那边可能有 boss/天界柱/入侵,或有人在拜月教徒石板附近)") : "")
						+ $"({obs})"
					: ar2.Length > 0 ? "一直没举起来:" + ar2
					: cond.Length > 0 ? $"一直没举起来:原版不让用:{cond}({obs})"
					: $"一直没举起来({obs})" + (_why.Length > 0 ? $";当时在{_why}" : "");
				DiagLog.Write($"[summon] 第{_tries}次没成:{why}");
				// 要召的 boss 反正出来了(别人召的,或者本来就在):调用方要的就是这个
				if (TargetUp(_type) is { Length: > 0 } upNow) { Finish("done", $"already_active:{upNow} 已经在场(不是这次用 {_name} 召的,召唤物没扣)"); return; }
				if (_tries >= _maxTries) { Finish("failed", $"{_maxTries}次都没用掉 {_name},最后一次:{why}"); return; }
				AxisLock.Release(Owner);
				_ph = Ph.Gap;
				_ticks = 0;
				return;
			}

			// 手上别的东西还在挥:等它挥完再换,半路换手原版也是白挥
			if (p.itemAnimation > 0 && p.HeldItem?.type != _type) { _why = "等手上那一下挥完"; return; }
			if (p.CCed || p.noItems) { _why = "被定身或缴械"; return; }

			if (!AxisLock.Has(Owner, Ax.Use))
			{
				string holder = AxisLock.Held(Ax.Use);
				if (holder.Length > 0) AxisLock.Release(holder);
				if (!AxisLock.Take(Owner, Ax.Use, () => HoldsHand)) { _why = $"抢不到手 {AxisLock.Dump()}"; return; }
			}

			if (p.itemAnimation > 0)
			{
				_swung = true;
				if (p.itemAnimation > _maxAnim) _maxAnim = p.itemAnimation;
				p.selectedItem = _slot;
				return;
			}

			int from = Find(p, _type);
			if (from < 0) { Finish("failed", "not_in_inventory"); return; }
			_slot = PlaceAction.HomeSlot(from);
			if (from > 9 && _homeFrom < 0) { _homeFrom = from; _homeTo = _slot; }
			p.selectedItem = _slot;
			// 小动物要放到光标那格(原版 ItemCheck_ReleaseCritter:tileTarget 在放置范围内、那格是空的)。对准身边一格空气
			if (ContentSamples.ItemsByType.TryGetValue(_type, out var sample) && sample.makeNPC > 0) AimFreeTile(p);
			// 不连发的物品要先松开再按,原版才认是新的一次。隔帧按一下
			p.controlUseItem = _ticks % 2 == 1;
			if (p.controlUseItem) _pressTicks++;
		}

		// ---------- 失败时报实际看到的(11-28) ----------
		static int _pressTicks, _maxAnim;

		// 按了几帧、动画、手上、用物品键谁拿着、脚下、坐骑/绳/钩/鼠标界面/定身
		static string Observed(Player p)
		{
			var held = p.HeldItem;
			string hand = held == null || held.IsAir ? "空手" : held.Name;
			string use = AxisLock.Held(Ax.Use);
			return $"实际看到:按了 {_pressTicks} 帧,itemAnimation 最大 {_maxAnim}、现在 {p.itemAnimation},itemTime {p.itemTime};"
				+ $"手上 {hand}(第 {p.selectedItem} 格,召唤物放在第 {_slot} 格);用物品键在{(use.Length > 0 ? " " + use + " " : "没人")}手上;脚下 {Under(p)}"
				+ (p.mount.Active ? $";骑着坐骑 {p.mount.Type}" : "")
				+ (p.pulley ? ";挂在绳上" : "") + (p.grapCount > 0 ? ";挂着钩爪" : "")
				+ (p.mouseInterface ? ";鼠标在界面上" : "") + (p.CCed || p.noItems ? ";被定身/缴械" : "");
		}

		// 脚底下那一行(两只脚的列)是什么:平台/绳/实心块/空气,站稳还是悬空
		static string Under(Player p)
		{
			int y = (int)((p.position.Y + p.height) / 16f);
			int x0 = (int)(p.position.X / 16f), x1 = (int)((p.position.X + p.width - 1) / 16f);
			string s = "";
			for (int x = x0; x <= x1 && s.Length == 0; x++)
			{
				if (!WorldGen.InWorld(x, y)) continue;
				var t = Main.tile[x, y];
				if (!t.HasTile) continue;
				if (TileID.Sets.Platforms[t.TileType]) s = $"平台(tile{t.TileType})";
				else if (Main.tileRope[t.TileType]) s = $"绳(tile{t.TileType})";
				else if (Main.tileSolid[t.TileType]) s = $"实心块(tile{t.TileType})";
			}
			if (s.Length == 0) s = "空气";
			return $"({x0},{y}) {s}" + (p.velocity.Y == 0f ? " 站稳" : $" 悬空 vy={p.velocity.Y.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}");
		}

		// 【天界符的原版条件】(1.4.5.8 Player.ItemCheck 52937 行 / 服务器 MessageBuffer 2802 行同一套):
		// 困难模式 && 打过石巨人 && !NPC.AnyDanger() && !NPC.AnyoneNearCultists()。没有白天/地形/站地面的限制。
		// AnyDanger = 末日倒计时在走、入侵、霜月/南瓜月/撒旦军队、场上有 boss 或 NPCID.Sets.DangerThatPreventsOtherDangers 的怪(天界柱等)。
		// 返回不满足的那几条(都满足返回 "");soon = 倒计时已经在走(月总马上就来,算 already_active)。
		// 注意:这是本客户端看到的;服务器还会再查一遍,远处的 NPC 本机可能看不全
		static string SigilBlock(out bool soon)
		{
			soon = false;
			if (!Main.hardMode) return "还没进困难模式";
			if (!NPC.downedGolemBoss) return "还没打过石巨人";
			if (NPC.MoonLordCountdown > 0)
			{
				soon = true;
				return $"「末日将至」倒计时已经在走(剩约 {NPC.MoonLordCountdown / 60 + 1} 秒),月亮领主马上出现在 {MoonLordTargetName()} 身边(离地图正中上空最近的玩家),不用再召";
			}
			var list = new System.Collections.Generic.List<string>();
			if (Main.invasionType > 0) list.Add($"入侵进行中(invasionType={Main.invasionType})");
			if (Main.snowMoon) list.Add("霜月进行中");
			if (Main.pumpkinMoon) list.Add("南瓜月进行中");
			if (Terraria.GameContent.Events.DD2Event.Ongoing) list.Add("撒旦军队进行中");
			var names = new System.Collections.Generic.List<string>();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active) continue;
				bool danger = n.type >= 0 && n.type < NPCID.Sets.DangerThatPreventsOtherDangers.Length && NPCID.Sets.DangerThatPreventsOtherDangers[n.type];
				if (!n.boss && !danger) continue;
				string nm = $"{n.FullName}({(int)(n.Center.X / 16f)},{(int)(n.Center.Y / 16f)})";
				if (names.Count < 4 && !names.Exists(s => s.StartsWith(n.FullName + "("))) names.Add(nm);
			}
			if (names.Count > 0) list.Add("场上有 " + string.Join("、", names) + "(boss/天界柱在场原版不让用)");
			if (NPC.AnyoneNearCultists()) list.Add("有人离拜月教徒的神秘石板太近(石板周围 2500×1500 像素框内)");
			return string.Join(";", list);
		}

		// 月总刷在谁身上:原版 Player.FindClosest(new Vector2(maxTilesX / 2, worldSurface / 2) * 16),按横竖距离加起来比
		static string MoonLordTargetName()
		{
			float ax = Main.maxTilesX / 2 * 16f, ay = (float)Main.worldSurface / 2f * 16f;
			string best = ""; float bd = float.MaxValue;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				if (pl == null || !pl.active || pl.dead) continue;
				float d = System.Math.Abs(pl.Center.X - ax) + System.Math.Abs(pl.Center.Y - ay);
				if (d < bd) { bd = d; best = pl.name; }
			}
			return best.Length > 0 ? best : "离地图正中上空最近的玩家";
		}

		static void AimFreeTile(Player p)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			int d = p.direction >= 0 ? 1 : -1;
			// 身前两格、身后两格、头顶,挑第一格不是实心块的对准;全堵着就对准自己那格
			static bool Blocked(int x, int y) => !WorldGen.InWorld(x, y, 2) || Main.tile[x, y].HasTile && Main.tileSolid[Main.tile[x, y].TileType];
			(int dx, int dy)[] tries = { (2 * d, -1), (2 * d, 0), (-2 * d, -1), (-2 * d, 0), (0, -2), (d, -2) };
			(int ax, int ay) = (cx, cy);
			for (int k = tries.Length - 1; k >= 0; k--)
				if (!Blocked(cx + tries[k].dx, cy + tries[k].dy)) (ax, ay) = (cx + tries[k].dx, cy + tries[k].dy);
			Cursor.AimTile(ax, ay);
		}

		static string _eventsAtStart = "";
		static int _invReportsAtStart;
		// 召唤物开的是哪种入侵(InvasionID);不是入侵类的 0
		static int InvasionOf(int type) => type switch
		{
			ItemID.GoblinBattleStandard => InvasionID.GoblinArmy,
			ItemID.SnowGlobe => InvasionID.SnowLegion,
			ItemID.PirateMap => InvasionID.PirateInvasion,
			_ => 0,
		};
		static string InvasionName(int inv) => inv switch { InvasionID.GoblinArmy => "哥布林军队", InvasionID.SnowLegion => "霜月军团", InvasionID.PirateInvasion => "海盗入侵", _ => "入侵" };

		// 开事件的召唤物(不出 boss):只有它们按"多了一个事件"判成功,免得召 boss 时正好天黑起了血月被当成成功
		static bool IsEventItem(int type) => type is ItemID.NaughtyPresent or ItemID.PumpkinMoonMedallion or ItemID.SolarTablet or ItemID.BloodMoonStarter
			or ItemID.GoblinBattleStandard or ItemID.SnowGlobe or ItemID.PirateMap or ItemID.CelestialSigil;

		// 事件开关拼成一串(顺序见 EventNames),最后是入侵类型
		static readonly string[] EventNames = { "日食", "南瓜月", "霜月", "血月", "撒旦军队", "史莱姆雨", "天界柱" };
		static string EventKey() =>
			$"{(Main.eclipse ? 1 : 0)}{(Main.pumpkinMoon ? 1 : 0)}{(Main.snowMoon ? 1 : 0)}{(Main.bloodMoon ? 1 : 0)}{(Terraria.GameContent.Events.DD2Event.Ongoing ? 1 : 0)}{(Main.slimeRain ? 1 : 0)}{(NPC.LunarApocalypseIsUp ? 1 : 0)}|{Main.invasionType}";

		// 从 a 到 b 新开了什么("开了霜月");只关掉了的不算
		static string EventStarted(string a, string b)
		{
			var got = new System.Collections.Generic.List<string>();
			for (int i = 0; i < EventNames.Length && i < a.Length && i < b.Length; i++)
				if (a[i] == '0' && b[i] == '1') got.Add(EventNames[i]);
			string ia = a.Substring(a.IndexOf('|') + 1), ib = b.Substring(b.IndexOf('|') + 1);
			if (ia == "0" && ib != "0") got.Add($"入侵(invasionType={ib})");
			return got.Count > 0 ? "开了" + string.Join("、", got) : "";
		}

		// 召唤物现在不能用、是因为它要开的事件已经在进行了(给失败原因用)
		static string AlreadyRunning(int type) => type switch
		{
			ItemID.NaughtyPresent or ItemID.PumpkinMoonMedallion when Main.snowMoon || Main.pumpkinMoon =>
				(Main.snowMoon ? "霜月" : "南瓜月") + "已经在进行(看 /state 的 world.active_event),原版不让再用",
			ItemID.SolarTablet when Main.eclipse => "日食已经在进行,原版不让再用",
			ItemID.BloodMoonStarter when Main.bloodMoon => "已经是血月,原版不让再用",
			ItemID.GoblinBattleStandard or ItemID.SnowGlobe or ItemID.PirateMap when Main.invasionType != 0 => $"入侵已经在进行(invasionType={Main.invasionType}),原版不让再用",
			_ => "",
		};

		static int Count(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) n += p.inventory[i].stack;
			return n;
		}

		static int Find(Player p, int type)
		{
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) return i;
			return -1;
		}

		// 每种召唤物召哪个 boss;场上没有(或者表里没这件)返回 ""
		static string TargetUp(int item)
		{
			int[] t = item switch
			{
				ItemID.WormFood => new int[] { NPCID.EaterofWorldsHead, NPCID.EaterofWorldsBody, NPCID.EaterofWorldsTail },
				ItemID.BloodySpine => new int[] { NPCID.BrainofCthulhu },
				ItemID.SuspiciousLookingEye => new int[] { NPCID.EyeofCthulhu },
				ItemID.SlimeCrown => new int[] { NPCID.KingSlime },
				ItemID.Abeemination => new int[] { NPCID.QueenBee },
				ItemID.DeerThing => new int[] { NPCID.Deerclops },
				ItemID.QueenSlimeCrystal => new int[] { NPCID.QueenSlimeBoss },
				ItemID.MechanicalEye => new int[] { NPCID.Retinazer, NPCID.Spazmatism },
				ItemID.MechanicalWorm => new int[] { NPCID.TheDestroyer },
				ItemID.MechanicalSkull => new int[] { NPCID.SkeletronPrime },
				// 奥库瑞姆剃刀(天顶世界机械魔美杜莎,11-29):本体是机械骷髅王,毁灭者、双子挂在它身上
				ItemID.MechdusaSummon => new int[] { NPCID.SkeletronPrime, NPCID.TheDestroyer, NPCID.Retinazer, NPCID.Spazmatism },
				ItemID.LihzahrdPowerCell => new int[] { NPCID.Golem },
				ItemID.TruffleWorm => new int[] { NPCID.DukeFishron },
				ItemID.CelestialSigil => new int[] { NPCID.MoonLordCore },
				_ => null,
			};
			if (t == null) return "";
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n != null && n.active && System.Array.IndexOf(t, n.type) >= 0) return n.type is NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail ? Lang.GetNPCNameValue(NPCID.EaterofWorldsHead) : n.FullName;
			}
			return "";
		}

		static string BossNow()
		{
			var names = new System.Collections.Generic.List<string>();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n != null && n.active && DamageMeter.CountsAsBoss(n))
				{
					string nm = n.type is NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail ? Lang.GetNPCNameValue(NPCID.EaterofWorldsHead) : n.FullName;
					if (!names.Contains(nm)) names.Add(nm);
				}
			}
			return string.Join("、", names);
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"item\":\"").Append(HttpServerSystem.JsonEscPublic(_name)).Append('"')
			  .Append(",\"tries\":").Append(_tries)
			  .Append(",\"max_tries\":").Append(_maxTries)
			  .Append(",\"waiting_on\":\"").Append(HttpServerSystem.JsonEscPublic(_why)).Append('"')
			  .Append(",\"boss\":\"").Append(HttpServerSystem.JsonEscPublic(BossNow())).Append('"')
			  .Append(",\"warn\":\"").Append(HttpServerSystem.JsonEscPublic(Warn)).Append('"')
			  .Append(",\"night\":").Append(NightBoss.StatusJson())
			  .Append(",\"phase\":\"").Append(_ph.ToString().ToLowerInvariant()).Append('"')
			  .Append(",\"site\":").Append(_site.Json())
			  .Append(",\"walk_to\":").Append(_dest != null ? _dest.Json() : "null")
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}

namespace AiTerra
{
	// 客户端收到的入侵进度包(Main.ReportInvasionProgress:联机 78 号包、单机原版自己调)。SummonJob 用它判入侵类召唤物用成没有(12-05 #14)
	public class InvasionReports : Terraria.ModLoader.ModSystem
	{
		public static int Count;          // 收到过几次
		public static int LastIcon;       // 最近一次的图标(入侵类型 + 3;撒旦军队等别的事件另有编号)
		static readonly System.Collections.Generic.Queue<(int n, int icon)> _recent = new();

		// 第 since 次之后有没有收到过图标为 icon 的进度包
		public static bool SeenSince(int since, int icon)
		{
			lock (_recent) foreach (var r in _recent) if (r.n > since && r.icon == icon) return true;
			return false;
		}

		public override void Load()
		{
			if (Main.dedServ) return;
			Terraria.On_Main.ReportInvasionProgress += OnReport;
		}

		public override void Unload()
		{
			if (Main.dedServ) return;
			Terraria.On_Main.ReportInvasionProgress -= OnReport;
		}

		static void OnReport(Terraria.On_Main.orig_ReportInvasionProgress orig, int progress, int progressMax, int icon, int progressWave)
		{
			orig(progress, progressMax, icon, progressWave);
			lock (_recent)
			{
				Count++;
				LastIcon = icon;
				_recent.Enqueue((Count, icon));
				while (_recent.Count > 32) _recent.Dequeue();
			}
		}
	}
}
