using System;
using System.Collections.Generic;
using System.Linq;
using Terraria.ModLoader;

namespace AiTerra
{
	// /halt:一条命令把还在跑的全停了。/start stop 只停主链,地狱段(桥/铺面/肉山)和底下的原语照跑,人还会自己动
	public class HaltCommand : ModCommand
	{
		public override string Command => "halt";
		public override CommandType Type => CommandType.Chat;
		public override string Description { get; } = "急停:停掉全流程和所有正在跑的动作";

		// 联机里别的端是 AI 时,本机 /halt 不该替它做主
		public override void Action(CommandCaller caller, string input, string[] args)
			=> caller.Reply(AgentNetwork.CanAutomate ? Halt.AllAndPause() : "请用 /ai <编号> stop 停止 AI。");
	}

	public static class Halt
	{
		// 用户叫的急停顺带切到手动(停掉自主干活);内部调用(氧气保护、取消任务、PvP 交接)只停动作,不改模式
		public static string AllAndPause() { Manual.On = true; return All(); }

		// 停之前先点名:报给人看"停了哪些"。顺序就是回复里的顺序
		private static readonly (string name, Func<bool> busy)[] Roll =
		{
			("肉山平台", () => WofArena.IsRunning),
			("寻路", () => RecedingNav.Active),
			("平整", () => Excavate.IsRunning),
			("天路", () => SkyRoad.IsRunning),
			("储物室", () => StorageRoom.IsRunning),
			("采集", () => Harvest.IsRunning),
			("砍仙人掌", () => CactusJob.IsRunning),
			("种南瓜", () => PumpkinFarm.IsRunning),
			("钓鱼", () => Fishing.IsRunning),
			("抓虫", () => BugCatch.IsRunning),
			("存箱", () => Stash.IsRunning),
			("炸珠子", () => OrbBomb.IsRunning),
			("渔夫任务", () => AnglerAuto.IsRunning),
			("交任务", () => AnglerRun.IsRunning),
			("建渔场", () => FishFarm.IsRunning),
			("盖房", () => HousePlan.IsRunning),
			("卖东西", () => SellJob.IsRunning),
			("重铸", () => ReforgeJob.IsRunning),
			("微光刷词条", () => ShimmerReroll.IsRunning),
			("买晶塔", () => PylonBuy.IsRunning),
			("晶塔传送", () => PylonTravel.IsRunning),
			("放制作站", () => StationPlace.IsRunning),
			("建场地", () => Arena.IsRunning),
			("宝石农场", () => GemFarm.IsRunning),
		};

		// 【从上往下停】:先停编排层再停原语。反过来的话,上层下一帧又把原语拉起来
		public static string All()
		{
			// 氧气保护接管时(人上去换口气还要回来)导航只是暂停,不算停掉。必须最先做:
			// TreasureGrab.Stop 不管在不在跑都会调 RecedingNav.Stop。用户叫的全停(Manual.On)就真停
			bool rescue = OxygenRescue.Active && !Manual.On;
			RecedingNav.Halting = rescue;
			if (rescue) RecedingNav.SuspendForRescue();
			string why = rescue ? "oxygen" : "外部叫停";

			var names = new List<string>();
			if (AutoLighting.OwnsControls) names.Add("照明");
			AutoLighting.Stop();
			Nav.Game.NavRunner.CancelFromOutside("halt");
			names.AddRange(Roll.Where(r => r.busy()).Select(r => r.name));
			if (TempleMode.IsRunning) names.Add("神庙模式");

			foreach (var stop in Chain(rescue, why)) stop();

			// 停完还得松手:控制权锁跨帧持有,不放的话下一个动作抢不到
			AxisLock.Reset();
			RecedingNav.Halting = false;

			string list = names.Count == 0 ? null : string.Join("/", names);
			DiagLog.Write("[halt] 全停 停掉了:" + (list ?? "无"));
			return list == null ? "本来就没在跑。" : "停了:" + string.Join("、", names);
		}

		// 停的顺序。每一项、先后都是踩坑定下来的,增删时注意注释
		private static IEnumerable<Action> Chain(bool rescue, string why)
		{
			yield return () => TempleMode.Stop(why);    // 先停它:不然它看 Harvest 停了会接着发下一批
			yield return () => SleepJob.Stop("外部叫停");  // 睡觉等时间(11-24)
			yield return () => CactusJob.Stop(why);     // 先于 Harvest:不然它接着砍下一棵
			yield return () => PumpkinFarm.Stop(why);
			yield return () => Harvest.Stop(why);
			yield return () => PlantTrees.Stop();
			// 11-08 直播:卖东西走去商人那边,tb_halt 停不掉白跑 5 分钟 —— 后加的任务都要进这张单。
			// HomeStash 不进:它回城要调 Recall,Recall 开头就是 Halt.All,会把自己停掉
			yield return () => SellJob.Stop(why);
			yield return () => ReforgeJob.Stop(why);
			yield return () => ShimmerReroll.Stop(why);
			yield return () => PylonBuy.Stop(why);
			yield return () => PylonTravel.Stop(why);
			yield return () => StationPlace.Stop(why);
			yield return () => SummonJob.Stop(why);
			yield return () => MimicSummon.Stop(why);   // 召宝箱怪(11-19):钥匙放进去还没关箱的先拿回来
			yield return () => LootSweep.Stop(why);
			yield return () => Clentaminate.Stop(why);
			yield return () => TileUse.Stop(why);
			yield return () => Farm.Stop(why);
			yield return () => Guard.Stop(why);
			yield return () => SkyClimb.Stop(why);
			yield return () => SkySide.Stop(why);       // 空岛侧面上岛(11-22)
			yield return () => HookDig.Stop(why);
			// 换气不算叫停:蓝图工地等救完自己接着按蓝图做
			if (!rescue)
			{
				yield return () => FishFarm.Stop();
				yield return () => HousePlan.Stop();
				yield return () => TemplateBuild.Stop();
				yield return () => StorageRoom.Stop();
				yield return () => Arena.Stop();
				yield return () => GemFarm.Stop();
			}
			yield return () => Fishing.Stop(why);
			yield return () => BugCatch.Stop();
			yield return () => Stash.Stop();
			yield return () => Recall.Stop();
			yield return () => NurseRetreat.Stop();
			yield return () => OrbBomb.Stop();
			if (!rescue) yield return () => AnglerAuto.Stop();
			yield return () => AnglerRun.Stop();
			yield return () => Excavate.Stop();
			yield return () => SkyRoad.Stop();
			yield return () => WofArena.Stop();
			yield return () => WofSummon.Stop();
			yield return () => HouseBuilder.Stop();
			yield return () => BridgeBuilder.Stop();
			yield return () => TreasureGrab.Stop();
			// 氧气保护叫停:挖矿那段 Harvest 换完气自己接着挖,编排不停(开箱那段停了等一会儿再接)
			yield return rescue ? () => MineMulti.OnRescue() : () => MineMulti.Stop("外部叫停");

			yield return () => RecedingNav.Stop();

			// 原语层
			yield return () => PlaceAnywhere.Stop();
			yield return () => PlaceAction.Stop();
			yield return () => PlaceWalls.Stop();
			yield return () => PillarUp.Stop();
			yield return () => PlatformDown.Stop();
			yield return () => RopeLadder.Stop();
			yield return () => RopeDown.Stop();
			yield return () => SettleAt.Stop();
			yield return () => HopUp.Stop();
			yield return () => DropDown.Stop();
			yield return () => WalkPlace.Stop();
			yield return () => MineCoordinator.Stop();
			yield return () => ItemUseCoordinator.Stop();
			yield return () => SkillExecutor.Stop();
		}
	}
}
