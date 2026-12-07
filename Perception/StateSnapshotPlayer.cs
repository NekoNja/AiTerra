using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 本机 AI 玩家的每帧入口:
	//   SetControls  → SetControlsCore:按优先级把这一帧的按键交给各个自动化模块(顺序就是优先级,别随手挪)
	//   PostUpdate   → 观测类模块 + 拍 /state 快照(拍快照的部分在 StateSnapshotPlayer.Snapshot.cs)
	// 真人客户端(AgentNetwork.CanAutomate = false)这里几乎什么都不做,只有 /god 那一段例外
	public partial class StateSnapshotPlayer : ModPlayer
	{
		const int ControlTimeoutTicks = 60;   // /control 发来的按键超过 1 秒没续就作废
		const int RecipeRefreshTicks = 30;
		const int JumpHoldFrames = 15;        // 一次跳按住多少帧(原版空中最多认 15 帧)

		// >0:还要按住跳几帧;-1:刚松开,这一帧不许再起跳(原版要先松一帧才认下一次跳);0:空闲
		int _jumpFramesLeft;
		float _prevVy;
		bool _jumpPlaceFired;
		static bool _uiBlocking;
		static uint _uiBlockFrom;

		// /jump_place:下一次跳到最高点时往脚下放一块平台
		public static bool JumpPlaceEnabled = false;
		// 调试:人在动时每帧记一行跳跃参数
		public static bool WalkTraceEnabled = false;

		// 盖房子每间要一支火把,但火把要凝胶(这个世界不刷怪),只能靠开箱砸罐;
		// 沿路去找会一路走进丛林深处,房子反倒没盖。出生直接给 4 支,省掉这道坎
		public override IEnumerable<Item> AddStartingItems(bool mediumCoreDeath)
			=> new[] { new Item(ItemID.Torch, 4) };

		public override void ProcessTriggers(Terraria.GameInput.TriggersSet triggersSet)
		{
			if (AgentNetwork.CanAutomate && AiTerra.ToggleManual?.JustPressed == true) Manual.Toggle();
		}

		// 联机里队友叫停:建造类的编排都停
		public static void StopRemoteTask()
		{
			JumpPlaceEnabled = false;
			RecedingNav.Stop();
			HouseBuilder.Stop();
			WofFight.Set(false, "远程叫停");
		}

		// 我们自己的东西这一帧在不在操控人物。全仓库只认这一处判据,别处别另写一套。
		// 【打 boss 的战斗/走位也算】:漏了就不清 UI 拦截,而 delayUseItem 只有松开左键才会被原版清掉
		static bool TbAutoActive()
		{
			if (AutoLighting.OwnsControls || AnyWork()) return true;
			if (Manual.On) return false;
			if (Combat.Enabled || Dodge.Enabled) return true;
			return LiquidLighting.Enabled && AutoLighting.Enabled && LiquidLighting.InLiquid(Main.LocalPlayer);
		}

		// 手上有活(掉落物要等这些都停了才去捡)
		public static bool AnyWork()
			=> BugCatch.IsRunning || AnyWorkExceptBugCatch();

		// ownNavigation:调用方自己就是在寻路的那个(抓虫子追过去时),寻路不算"别的活"
		internal static bool AnyWorkExceptBugCatch(bool ownNavigation = false)
		{
			if (!ownNavigation && Nav.Game.NavRunner.IsActive) return true;
			return BuildingBusy() || GatheringBusy() || CoordinatorsBusy();
		}

		static bool CoordinatorsBusy()
			=> PlaceCoordinator.IsActive || ItemUseCoordinator.IsActive || MineCoordinator.IsActive
			|| AutomationPriority.OtherNavigationActive || RecedingNav.Active || PlaceAction.IsRunning || AutoConsume.Busy;

		static bool BuildingBusy()
			=> BridgeBuilder.IsRunning || PillarUp.IsRunning || HouseBuilder.IsRunning || HousePlan.IsRunning
			|| StorageRoom.IsRunning || PlaceAnywhere.IsRunning || PlaceWalls.IsRunning || WalkPlace.IsRunning
			|| WofArena.IsRunning || WofFight.On || WofSummon.IsRunning || Arena.IsRunning
			|| TemplateBuild.IsRunning || BiomeBuild.IsRunning;

		static bool GatheringBusy()
			=> TreasureGrab.IsRunning || Harvest.IsRunning || PlantTrees.IsRunning || OrbBomb.IsRunning
			|| Stash.IsRunning || Recall.IsRunning || Fishing.IsRunning || AnglerRun.IsRunning || AnglerAuto.IsRunning
			|| FishFarm.IsRunning || SummonJob.IsRunning || PlanteraLure.IsRunning || LootSweep.IsRunning || Clentaminate.IsRunning;

		// 【只能挂在 ResetEffects】:原版先 SetControls 后 ResetEffects,ResetEffects 会把 tileRangeX/Y 打回 5/4,
		// 写在 SetControls 里的手长下一步就被冲掉
		public override void ResetEffects()
		{
			if (Player != Main.LocalPlayer || !AgentNetwork.CanAutomate) return;
			Concessions.LongArmKeep();
			Arena.ArmKeep();        // 建刷怪场/战斗平台那段时间加手长
			BannerHang.ArmKeep();   // 挂旗那几帧用长手(11-09 主播要求)
			TempleMode.ArmKeep();   // 神庙模式手长 +2(11-20)
			if (!Config.I.AlwaysGillsAndShine) return;
			// 演示配置:常驻鱼鳃(掉水里不淹)+光芒(地狱/洞里看得见),每帧续 2 帧。
			// 天顶世界(FTW)里鱼鳃上岸反而会淹死,只在头泡在水里时续
			bool headUnderwater = Collision.DrownCollision(Player.position, Player.width, Player.height, Player.gravDir);
			if (headUnderwater || !Main.getGoodWorld) Player.AddBuff(BuffID.Gills, 2, quiet: true);
			Player.AddBuff(BuffID.Shine, 2, quiet: true);
		}

		public override void SetControls()
		{
			bool local = Player == Main.LocalPlayer;
			// SetControlsCore 清 UI 拦截时会把 mouseInterface 抹掉,先记下光标是不是压在界面上(给 MirrorGuard)
			bool cursorOnUi = Player.mouseInterface || Player.delayUseItem;
			if (local && AgentNetwork.CanAutomate) LiquidLighting.BeforeWork(Player);
			SetControlsCore();
			LiquidLighting.AfterWork(Player);
			// 被打下竖井、自由落体时碰到绳就按上抓住。放最后,别的模块改不掉;只在我们干活时管
			if (local && AgentNetwork.CanAutomate && TbAutoActive()) RopeCatch.Tick(Player);
			// MirrorGuard 在 PreItemCheck(原版处理"使用"之前)拦魔镜,要知道这一帧光标在不在界面上
			if (local) MirrorGuard.OverUi = cursorOnUi;
		}

		void SetControlsCore()
		{
			// 游戏线程 id 只能在这里记:Mod.Load 在 tML 加载线程上跑,在那里记的 id 和游戏线程对不上,
			// OnMainThread 永远 false,规划器 35ms 封顶失效(1029_120633 一次规划 18 秒,游戏未响应)
			MainThread.Remember();
			bool local = Player == Main.LocalPlayer;
			if (local) FallWatch.Tick(Player);
			if (local && !AgentNetwork.CanAutomate && GodMode.On) { GodMode.Tick(Player); return; }   // 真人客户端开了 /god:只跑战斗(Infra/GodMode.cs)
			if (!local || !AgentNetwork.CanAutomate) return;

			if (TbAutoActive()) LiftUiBlock();
			// 打肉山的方向键和左键必须走 SetControls 这条线,而且【要在清拦截之后】:delayUseItem 会自锁,
			// 先按左键再清就清不掉了。战斗本身排在照明/导航后面(见 FightPhase)
			if (JumpPlaceEnabled) TickJumpPlace();
			_prevVy = Player.velocity.Y;

			// 锁跨帧有效。所有 Tick 都从这条链走,所以在链头回收已经不干活的持有者的锁
			AxisLock.Sweep();
			BugCatch.BeforeWork(Player);
			if (SleepJob.HoldStill(Player)) return;   // 躺在床上等天亮(11-24):整条链让出来,一按键人就下床
			if (PlaceCoordinator.IsActive) { PlaceCoordinator.ApplyControls(); return; }
			if (Unbury.Tick(Player) || PoolClimb.Tick(Player)) return;
			// 优先级:插火把 > 导航 > 走位。空中/挂绳这类不能打断的动作做完一段才让出来
			if (AutoLighting.Update(Player)) return;

			foreach (var job in BeforeFight) job(Player);
			FightPhase();
			foreach (var job in Orchestrators) job(Player);
			if (BugCatch.Tick()) return;
			foreach (var job in AfterBugCatch) job(Player);

			if (PrimitiveOwnsFrame()) return;
			FeedPendingControl();
		}

		// ---- 战斗前:占手的编排(回城、用召唤物……)。它们占着手时 Combat 这一帧不换武器,走位照常 ----
		static readonly Action<Player>[] BeforeFight =
		{
			p => Recall.Tick(p),
			p => SummonJob.Tick(p),
			p => MineMulti.Tick(p),       // 挖矿多目标 + 顺路开箱(只编排,11-26)
			// 引世纪之花必须排在战斗前:以前挂在 Arena.Tick 后面,打 boss 时战斗那段先 return,
			// 回城后一直轮不到它,人没回站位、场地框没开(11-09 实测人飞到场地顶上 120 行)
			p => PlanteraLure.Tick(p),
			p => Dd2Defense.Tick(p),      // 撒旦军队:右键座子那几帧占手,其余只编排
			p => Clentaminate.Tick(p),    // 环境改造枪,有怪时自己松手
			p => TileUse.Tick(p),         // 右键一格(祭坛、拉杆)
			p => MountProbe.Tick(p),
			p => WorldSwitch.Tick(p),     // 世界魔镜
			p => FightBreak.Tick(p),
			p => CombatLog.Tick(p),
			p => WofArena.Guard(p),       // 掉下肉山平台甩钩回去,要排在走位/打肉山前面
			p => WofFight.AutoArm(p),
			p => WofFight.GuardNav(p),    // 12-04:打肉山时别的活的寻路往肉山那边走就停
		};

		// 【战斗在所有早退分支之前】:铺桥/挖矿那些分支自己 return,排在后面永远轮不到。
		// 导航在跑时只让出走位(移动键);Combat 只碰左键,和走路不打架。以前整段让出去,路上贴脸的怪也不还手
		void FightPhase()
		{
			if (AutomationPriority.NavigationActive || AutomationPriority.HoldsFooting)
			{
				Dodge.YieldForWork();
				Combat.Tick();
				JevariaCombat.GameMovement.ReassertHookAim();   // 掉下平台甩钩时别让瞄准被打怪拉走
				return;
			}
			WofFight.Tick();   // 导航占着时它不跑(见上面 GuardNav)
			// 扫帚模式(11-20):狩猎骑扫帚飞去空中站位,要排在走位前;走位要接管时它自己让
			BroomRide.Drive(Player);
			// 打肉山时走位归 WofFight(按血量定距离、退着扔雷管)。两边抢方向键 1103 把人带出桥尾掉进岩浆
			if (WofFight.On) Dodge.YieldForWork();
			else Dodge.Tick();
			Combat.Tick();
			ShieldParry.Tick(Player);   // 地狱烙印举盾:要盖掉 Combat 这一帧的换武器和左键
			DashParry.Tick(Player);     // 克苏鲁之盾格挡(11-17):把走位这一帧的"往外冲"改成"往 boss 身上冲"
			JevariaCombat.GameMovement.ReassertHookAim();   // 兜底:走位按着钩爪键时,不管谁动过鼠标都改回挂点
		}

		// ---- 战斗后:只编排、不写(或很少写)按键的长任务。要读这一帧在不在打,所以排在战斗后;
		//      又要排在下面那些独占原语前面(SettleAt 那块会 return,排后面的话打起来时停不掉自己起的 SettleAt) ----
		static readonly Action<Player>[] Orchestrators =
		{
			_ => Excavate.Tick(),        // 平整地面
			_ => SkyRoad.Tick(),         // 天路:绳上空岛 + 横桥 + 开箱;下绳那步自己按下
			_ => Arena.Tick(),           // 刷怪场/战斗平台;爬绳/抓绳那两步自己按上下
			_ => StorageRoom.Tick(),     // 储物室:走位和放置期间也要能超时、停止
			_ => Harvest.Tick(),
			p => TempleMode.ControlTick(p),   // 神庙模式爬脚手架的按键(11-20)
			_ => HazardStepOff.Tick(),
			_ => PlantTrees.Tick(),
			_ => OrbBomb.Tick(),
			_ => NavBlast.Tick(),        // 镐力不够时炸弹开路,挂起的赶路炸开再走(11-22)
			_ => PetBank.Tick(),         // 小鲸鱼抱起来后等存钱罐打开
			_ => VoidBag.Tick(),
			_ => AutoCoinBank.Tick(),    // 身上超过 10 金又闲着:存进宠物
			_ => HomeStash.Tick(),       // 回城/存箱/宠物,要排在 Stash 前
			_ => ChestPurge.Tick(),      // 清仓:箱子里的垃圾拿出来卖(11-15)
			_ => StationPlace.Tick(),
			_ => ReforgeJob.Tick(),
			_ => ShimmerReroll.Tick(),   // 微光刷词条(11-26)
			_ => PylonTravel.Tick(),
			_ => PylonRoute.Tick(),      // 远路先坐晶塔,坐完接着寻路
			_ => PylonBuy.Tick(),
			_ => SellJob.Tick(),
			_ => GemFarm.Tick(),
			_ => CactusJob.Tick(),       // 11-22
			_ => PumpkinFarm.Tick(),     // 11-22
			_ => Stash.Tick(),
			_ => FishFarm.Tick(),
			_ => HousePlan.Tick(),
			_ => TemplateBuild.Tick(),   // 照模板盖房;砸野生墙那步自己按键
			_ => BiomeBuild.Tick(),      // 人造群系
			p => SpawnHouse.Tick(p),     // 床房盖完走到床边设出生点
			_ => Fishing.Tick(),
			_ => AnglerAuto.Tick(),      // 渔夫任务一条龙
			_ => SummonTp.Tick(),        // 召出 boss 后队友离得远就传过去
			_ => NurseRetreat.Tick(),    // 残血回城找护士(11-18)
			_ => CurseWatch.Tick(),
		};

		// ---- 抓虫子没占住这一帧时再跑的 ----
		static readonly Action<Player>[] AfterBugCatch =
		{
			_ => AnglerRun.Tick(),
			_ => RescueNpc.Tick(),       // 看到被困 NPC 记事件;/rescue_npc 去解救
			_ => OpenBags.Tick(),        // /open_bags;背包里多了宝藏袋记 boss_bag
			_ => AccessoryFill.Tick(),   // 饰品栏变多(恶魔之心)往新格子戴一件
			_ => HouseBuilder.Guard(),
			_ => LootSweep.Tick(),
			_ => Farm.Tick(),            // 定点刷怪:只发导航和指定拾取
			_ => global::AiTerra.Guard.Tick(),   // 跟随/守护队友:只发导航和队内传送
			_ => SkyClimb.Tick(),        // 上空岛
			_ => HookDig.Tick(),         // 挂钩爪上挖穿天花板
			_ => FightLoot.Tick(),       // 打完特殊怪捡掉落,捡完接着赶路
			_ => LootPickup.Tick(),
			_ => BannerHang.Tick(),
			p => AutoConsume.Tick(p),
			p => ImproveBags.Tick(p),    // 「更好的体验」:药水/旗帜收进袋子(11-13)
			p => BuffStations.Tick(p),   // 放置物增益站各收 1 个进小鲸鱼(11-22)
			p => InvTidy.Tick(p),        // 召唤物每种身上留 1 个、多的进小鲸鱼(12-05)
			p => ShimmerItems.Tick(p),   // 微光转换后看捡回了什么
			// 语义放置:靠 ItemUseCoordinator 推进格子队列。排在下面那些原语前,这一帧开始的格子马上就挥
			_ => PlaceAction.Tick(),
		};

		// 寻路光调 Tick 只是派发,真走路要 Update(TickBlocks + ApplyControls)。
		// 独占原语自己 return 时,替它把挂起的寻路和手上的挥动跑掉,否则它在等的东西永远不动
		void PumpWalkAndHand()
		{
			if (Nav.Game.NavRunner.IsActive) Nav.Game.NavRunner.Update(Player);
			else if (RecedingNav.Active)
			{
				RecedingNav.Tick();
				if (MineCoordinator.IsActive) MineCoordinator.ApplyControls();
			}
			PumpHand();
		}

		static void PumpHand()
		{
			if (ItemUseCoordinator.IsActive) ItemUseCoordinator.ApplyControls();
		}

		// 独占型原语:谁在跑谁占住这一帧的按键,返回 true 表示这一帧已经交出去了。
		// 好几处要"替排在后面的原语跑一下",原因都是它们的 Tick 在这个 return 后面永远轮不到
		bool PrimitiveOwnsFrame()
		{
			if (RopeLadder.IsRunning)
			{
				// 绳梯要先 SettleAt 挪到绳那一列再抓;SettleAt 排在后面轮不到 → 绳停在 11 根 28 秒不动(11-09)
				if (SettleAt.IsRunning) SettleAt.Tick();
				RopeLadder.Tick();
				PumpHand();
				return true;
			}
			Hellevator.Tick();   // 地狱直通车只调度(走回井口、挖井交给 RopeDown),不按键
			if (SkyElevator.IsRunning)
			{
				SkyElevator.Tick();   // 天空直通车(11-30),走回井底的寻路也在这里推
				PumpWalkAndHand();
				return true;
			}
			if (RopeDown.IsRunning)
			{
				// 被怪打下绳后 RopeDown 发 RecedingNav 走回绳边,不替它推的话人站着不动、5 秒后报 not_on_rope(11-15)
				RopeDown.Tick();
				PumpWalkAndHand();
				return true;
			}
			if (PillarUp.IsRunning)
			{
				// 卡住时派出去的让位/靠近也在后面,不替它们跑就一直"靠近中"(1101 (3043,275) 空等 2500 帧)
				if (SettleAt.IsRunning) SettleAt.Tick();
				else if (Nav.Game.NavRunner.IsActive) Nav.Game.NavRunner.Update(Player);
				else PillarUp.Tick();
				return true;
			}
			if (PlaceAnywhere.IsRunning)
			{
				PlaceAnywhere.Tick();
				NudgePlaceAnywhereHelpers();
				PumpWalkAndHand();
				return true;
			}
			if (PlatformDown.IsRunning) { PlatformDown.Tick(); PumpHand(); return true; }   // 踩平台一格格往下
			if (PlaceWalls.IsRunning) { PlaceWalls.Tick(); return true; }
			if (WalkPlace.IsRunning) { WalkPlace.Tick(); return true; }
			if (DropDown.IsRunning) { DropDown.Tick(); return true; }   // 从房顶穿平台落到地面
			if (SettleAt.IsRunning)
			{
				SettleAt.Tick();
				if (Arena.PassingUse) ItemUseCoordinator.ApplyControls();   // 建场地沿层挪的时候顺手铺/挖(11-22)
				return true;
			}
			if (HopUp.IsRunning)
			{
				// 跳不上去时会挖头顶,挖走的是 ItemUseCoordinator;不替它发控制帧,镐不动,白跳满 300 帧
				HopUp.Tick();
				PumpHand();
				return true;
			}

			// 纯编排(自己不写按键),先 Tick 让它这一帧起的步骤马上被下面执行
			if (HouseBuilder.IsRunning) HouseBuilder.Tick();
			if (WofArena.IsRunning) WofArena.Tick();
			if (WofSummon.IsRunning) WofSummon.Tick();

			if (BridgeBuilder.IsRunning) { BridgeBuilder.Tick(); PumpHand(); return true; }

			// 导航闲着时后台预热跳跃表;在水里时导航跑着也预热(11-23 潜水换气:水里的档案和岸上不同,上岸导航开头建表 369 帧)
			if (!Nav.Game.NavRunner.IsActive || Player.wet) Nav.Game.NavRunner.WarmJumps(Player);
			if (Nav.Game.NavRunner.IsActive && Nav.Game.NavRunner.Update(Player))
			{
				if (Nav.Game.NavRunner.AllowsPassingUse) BugCatch.CatchInPassing(Player);
				// 建场地边走边干(11-22):走平路那一步手空着,顺手挥的那下照常按
				if (Nav.Game.NavRunner.AllowsPassingUse && Arena.PassingUse) ItemUseCoordinator.ApplyControls();
				return true;
			}
			RecedingNav.Tick();   // 换完气接着走挂起的寻路;nav2 没回调就停了的兜底

			if (MineCoordinator.IsActive) { MineCoordinator.ApplyControls(); return true; }
			if (ItemUseCoordinator.IsActive) { ItemUseCoordinator.ApplyControls(); return true; }
			if (SkillExecutor.IsActive) { SkillExecutor.ApplyControls(); PlaceCoordinator.ApplyControls(); return true; }
			if (JumpCoordinator.IsActive) { JumpCoordinator.ApplyControls(); return true; }
			return false;
		}

		// PlaceAnywhere 会停下来等别的原语造落脚点/让位(现场 3400 帧"等落脚点造好"),
		// 而那些原语的分支排在它后面,替它们各跑一次。PlaceAction 是放平台的那只手
		static void NudgePlaceAnywhereHelpers()
		{
			if (SettleAt.IsRunning) SettleAt.Tick();
			if (PlatformDown.IsRunning) { PlatformDown.Tick(); PlaceAction.Tick(); }
			if (PillarUp.IsRunning) PillarUp.Tick();
		}

		// 光标压在 UI 上时原版用 delayUseItem 吞掉这一帧的使用,而且它会【自锁】:原版只在松开左键时清,
		// 我们每帧都按着,所以是永久失效。HoveringOverAnNPC 也会拦右键
		void LiftUiBlock()
		{
			bool blockedNow = Player.delayUseItem || Player.mouseInterface;
			// 只记开始和结束两行。以前每帧一行,光标往背包上一放就几百行,895 行日志里 670 行是它
			if (blockedNow && !_uiBlocking)
			{
				_uiBlockFrom = Main.GameUpdateCount;
				DiagLog.Write($"[ui-block] 开始拦 delayUse={Player.delayUseItem} mouseIface={Player.mouseInterface}");
			}
			else if (!blockedNow && _uiBlocking)
			{
				DiagLog.Write($"[ui-block] 拦完了 共{Main.GameUpdateCount - _uiBlockFrom}帧");
			}
			_uiBlocking = blockedNow;
			Player.delayUseItem = false;
			Player.mouseInterface = false;
			Main.HoveringOverAnNPC = false;
			Main.SmartInteractShowingGenuine = false;
		}

		// /jump_place:上升转下落的那一帧(最高点)往脚下一格放平台,落地后自动关
		void TickJumpPlace()
		{
			bool atApex = _prevVy < 0f && Player.velocity.Y >= 0f;
			if (atApex && !_jumpPlaceFired)
			{
				_jumpPlaceFired = true;
				int slot = Array.FindIndex(Player.inventory, 0, 10,
					it => it != null && !it.IsAir && it.createTile >= 0 && TileID.Sets.Platforms[it.createTile]);
				if (slot >= 0) DropPlatformUnderFeet(slot);
			}
			if (_jumpPlaceFired && Player.velocity.Y == 0f)
			{
				_jumpPlaceFired = false;
				JumpPlaceEnabled = false;
			}
		}

		void DropPlatformUnderFeet(int slot)
		{
			int col = (int)((Player.position.X + Player.width / 2f) / 16f);
			int row = 1 + (int)((Player.position.Y + Player.height) / 16f);   // 脚下再往下一格,落下来正好踩上
			Player.selectedItem = slot;
			Player.controlUseItem = true;
			Cursor.AimTile(col, row);
			Main.SmartCursorWanted_Mouse = false;
			var mark = new List<(int, int, Color)> { (col, row, new Color(255, 220, 0, 200)) };
			PathVisSystem.SetTiles(mark, ttlFrames: 180);
			DiagLog.Write($"[jump_place] fired at peak vy_prev={_prevVy:0.##} vy={Player.velocity.Y:0.##} slot={slot} tile=({col},{row}) itemTime={Player.itemTime} itemAnimation={Player.itemAnimation}");
		}

		// 推进"按住跳"的计数:按满 JumpHoldFrames 后松开一帧
		void AdvanceJumpHold()
		{
			if (_jumpFramesLeft == -1) { _jumpFramesLeft = 0; return; }
			if (_jumpFramesLeft <= 0) return;
			Player.controlJump = true;
			_jumpFramesLeft = _jumpFramesLeft > 1 ? _jumpFramesLeft - 1 : -1;
		}

		void StartJumpHold()
		{
			_jumpFramesLeft = JumpHoldFrames;
			Player.controlJump = true;
		}

		// 链尾:没有任何原语占着时,执行 /control 发来的按键(HttpServerSystem.PendingControl)
		void FeedPendingControl()
		{
			bool placeWasActive = PlaceCoordinator.IsActive;
			PlaceCoordinator.ApplyControls();
			ControlInput req = HttpServerSystem.PendingControl;   // volatile,只读这一次
			int holdBefore = _jumpFramesLeft;
			AdvanceJumpHold();

			if (!AutomationPriority.SuppressCombat) FightCoordinator.Tick(Player);
			if (WalkTraceEnabled && (Math.Abs(Player.velocity.X) > 0.02f || Math.Abs(Player.velocity.Y) > 0.02f))
				DiagLog.Write($"[jump-trace] py={Player.position.Y:0.##} vy={Player.velocity.Y:0.###} jump={Player.jump} feetCy={(int)((Player.position.Y + Player.height) / 16f)} wet={Player.wet} jumpH={Player.jumpHeight}");

			if (req == null)
			{
				if (placeWasActive || holdBefore != 0)
					DiagLog.JumpTrace($"jfl={holdBefore}->{_jumpFramesLeft} ci=null place={placeWasActive} cJ={Player.controlJump}");
				return;
			}
			long age = (long)Main.GameUpdateCount - req.Tick;
			if (age > ControlTimeoutTicks)
			{
				DiagLog.JumpTrace($"jfl={holdBefore}->{_jumpFramesLeft} ci=EXPIRED age={age} place={placeWasActive}");
				HttpServerSystem.PendingControl = null;
				return;
			}

			bool askedJump = req.Jump;   // 下面起跳后会清掉,日志要原值
			Player.controlLeft |= req.Left;
			Player.controlRight |= req.Right;
			Player.controlUp |= req.Up;
			Player.controlDown |= req.Down;

			// 往一边走却贴着墙停住了(站在地上、横向几乎不动)→ 自动起跳;前面是坑的话不跳(FallGuard 判)
			bool walking = (req.Left || req.Right) && !req.Down;
			bool stalled = Player.velocity.Y == 0f && Math.Abs(Player.velocity.X) < 0.1f;
			bool autoHop = false, askedHop = false;
			if (walking && stalled && _jumpFramesLeft == 0 && !FallGuard.HopIntoPit(Player, req.Right ? 1 : -1))
			{
				StartJumpHold();
				autoHop = true;
			}
			// 请求里的跳:正按着/刚松开时先不消费,留到下一帧
			if (req.Jump && _jumpFramesLeft == 0)
			{
				StartJumpHold();
				req.Jump = false;
				askedHop = true;
			}

			if (req.UseItem) Player.controlUseItem = true;
			if (req.UseTile) Player.controlUseTile = true;
			if (req.SmartCursor >= 0) Main.SmartCursorWanted_Mouse = req.SmartCursor == 1;
			if (req.SelectedSlot is >= 0 and <= 9) Player.selectedItem = req.SelectedSlot;
			if (!float.IsNaN(req.Mx) && !float.IsNaN(req.My)) Cursor.AimOffset(Player, req.Mx, req.My);

			if (placeWasActive || askedJump || autoHop || askedHop || holdBefore != 0)
			{
				DiagLog.JumpTrace(
					$"jfl={holdBefore}->{_jumpFramesLeft} ciJ={askedJump} ciL={req.Left} ciR={req.Right} ciD={req.Down} " +
					$"age={age} walk={walking} blk={stalled} vy={Player.velocity.Y:F2} vx={Player.velocity.X:F2} " +
					$"place={placeWasActive} autoJ={autoHop} ciJfire={askedHop} cJ={Player.controlJump} cUI={Player.controlUseItem}");
			}
			// 兜底:Combat 有目标时最后再瞄一次。前面的放置原语会把鼠标挪到放置点,
			// 打断后残留一帧就成了"一直朝一边打";Combat.Tick 排得比它们早,所以在这里补
			if (!AutoLighting.OwnsControls && Combat.Enabled && Combat.AimTarget is Vector2 aim)
				Cursor.AimPx(aim.X, aim.Y);
		}

		// 走位验收按原版真实受击事件计数(不是掉血量,也不是预测的危险帧),见 PlanStats
		public override void OnHurt(Player.HurtInfo info)
		{
			if (Player != Main.LocalPlayer) return;
			Dodge.OnPlayerHurt(info);
			Nav.Game.NavRunner.NoteHurt(info);
			Combat.LastHurtTick = Main.GameUpdateCount;   // 放最后:前两个读的是上一次受击的时刻
		}

		// 实际打出去的伤害(挥砍 + 自己的弹幕,星怒的星星也算)。Dodge 打小怪时的 dps 只能靠这个
		public override void OnHitNPC(NPC target, NPC.HitInfo hit, int damageDone)
		{
			if (Player != Main.LocalPlayer) return;
			Dodge.DamageDealt += damageDone;
			EventValue.NoteHit(target);
		}

		// 【12-01】弹幕命中时 tML 已经调过 OnHitNPC(伤害已记),这里只记"哪把武器真打中了多少"(选武器按实测命中率,ShotLedger.HitRatio)
		public override void OnHitNPCWithProj(Projectile proj, NPC target, NPC.HitInfo hit, int damageDone)
		{
			if (Player == Main.LocalPlayer) ShotLedger.Landed(proj, target, hit);
		}

		// 死的那一刻(人还在死的地方)
		public override void Kill(double damage, int hitDirection, bool pvp, Terraria.DataStructures.PlayerDeathReason damageSource)
		{
			// 11-27:定点狩猎死在中心附近,复活后先等血回满,连死两次就停(HuntAnchor.cs)
			if (Player == Main.LocalPlayer && AgentNetwork.CanAutomate) HuntMode.OnDeath(Player, damageSource);
		}

		public override void OnRespawn()
		{
			if (Player != Main.LocalPlayer) return;
			Nav.Game.NavRunner.OnRespawn();
			RecedingNav.OnRespawn();
			Harvest.Stop("died");
			PlantTrees.Stop();
			Harvest.OnRespawn();
			InventoryUi.OnRespawn();
		}

		public override void OnCatchNPC(NPC npc, Item item, bool failed) => BugCatch.OnCatch(Player, npc, item, failed);

		public override void PostUpdate()
		{
			bool local = Player == Main.LocalPlayer;
			if (local && !AgentNetwork.CanAutomate && GodMode.On) { GodMode.PostUpdate(Player); return; }
			if (!local || !AgentNetwork.CanAutomate) return;

			FightRecorder.Flush(Player);           // 战斗录像:这一帧按键都定了、人也动完了,记一行
			PhysicsSimulator.CaptureBaked(Player); // 速度类字段在 Player.Update 很靠后才乘上 moveSpeed,只有这里读到的可信
			BossFire.Observe(Player);              // 打 boss 每秒账:ItemCheck 跑完才知道这一帧开没开枪
			ShotLedger.Observe(Player);            // 每把射击武器实际打出去多少
			HuntMode.Tick(Player);                 // /hunt:附近没怪就寻路去找
			EventValue.Tick();
			PlatformStock.Tick();
			ShotTrace.Tick(Player);
			// 可合成列表读的是原版 availableRecipe,背包关着时原版不刷,走到工作台边也不会变;背包开着时原版自己刷
			if (!Main.playerInventory && Main.GameUpdateCount % RecipeRefreshTicks == 0) CraftCoordinator.Refresh();

			HttpServerSystem.LatestSnapshot = CaptureSnapshot();
		}
	}
}
