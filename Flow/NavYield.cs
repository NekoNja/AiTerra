using System.Collections.Generic;
using Terraria;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【自动任务给 agent 的任务让导航】(11-18 联机第四天 bug,鱼报:loot_go / tb_stash 跑着被"导航被 #xxxx 顶掉",捡一半就停)。
	// 鱼的日志(1117_204614)里 7 次"导航被顶掉":6 次是 /hunt 狩猎(半秒一查附近有怪就发寻路),1 次是 agent 自己发的寻路。
	// 原因:狩猎/守护/站桩只看 RecedingNav.Active 判断"别人在寻路",loot_go、存箱这些直接走 NavRunner,看不见;
	// loot_go 两件之间等吸过来那 45 帧、存箱开箱那几秒,导航本来就是空的,更看不见。
	// 规矩(主播定的方向):
	//   - 自动任务(狩猎、守护、站桩……)每次要发寻路/传送前先问 AgentBusy():agent 主动发起的任务在跑,就不发、不停别人的导航,
	//     等它做完再接着;
	//   - agent 主动发起的新任务顶掉旧任务可以,但被顶掉的那一方结果里写清是被谁顶掉的(NavOwner())。
	public static class NavYield
	{
		// agent 主动发起、正在用(或马上要用)导航的任务;没有返回 null。
		// 任务表沿用 TaskWatcher(agent 发的活都在那张表里,推 task_done 的就是它),再补几个不在表里、自己会走路的
		public static string AgentBusy()
		{
			if (LootSweep.IsRunning) return "loot_go";
			if (HomeStash.IsRunning) return "home_stash";
			if (SkyClimb.IsRunning) return "sky_climb";
			if (SkySide.IsRunning) return "sky_side";
			if (BridgeBuilder.IsRunning) return "bridge";
			var t = TaskWatcher.Running();
			return t.Count > 0 ? string.Join(",", t) : null;
		}

		// 现在导航是谁在用(给被顶掉的任务写进结果)。exclude = 自己的任务名(列表里别把自己算进去)
		public static string NavOwner(string exclude = null)
		{
			if (HuntMode.OwnsNav) return "狩猎 /hunt(自动)";
			if (Guard.OwnsNav) return "守护 /guard(自动)";
			if (Farm.OwnsNav) return "站桩/巡逻 /farm(自动)";
			if (FightLoot.Active) return "打完特殊怪捡掉落(自动)";
			var tasks = new List<string>(TaskWatcher.Running());
			if (exclude != null) tasks.Remove(exclude);
			if (HomeStash.IsRunning && exclude != "home_stash") tasks.Add("home_stash");
			if (SkyClimb.IsRunning && exclude != "sky_climb") tasks.Add("sky_climb");
			string who = tasks.Count > 0 ? string.Join(",", tasks) : "";
			if (RecedingNav.Active)
				return (who.Length > 0 ? who + " 的" : "agent 的 tb_nav 或别的模块的") + $"寻路(去 ({RecedingNav.RequestedWx},{RecedingNav.RequestedWy}))";
			if (who.Length > 0) return who;
			return NavRunner.IsActive ? "别的模块直接发的导航(自动拾取/直通车/走位……)" : "不明";
		}
	}
}
