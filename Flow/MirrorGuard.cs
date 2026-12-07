using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【挥到一半换手不许回城】(11-07)。原版在 itemAnimation > 0 时换 selectedItem,剩下的挥动算到新物品头上;
	// 新物品是魔镜/冰雪镜/手机/贝壳电话/回忆药水的话,ItemCheck_Inner 到一半就 Spawn(RecallFromItem) 把人送回出生点。
	// 测试存档里收播时手上停在第 0 格魔镜,寻路途中隔两三百帧就被传回家一次(一晚 50 多次,日志只有 [warp])。
	// 世界魔镜早就这么防(WorldMirror.UseStyle):起手时原版按起手那件物品的 useAnimation 设 itemAnimationMax,
	// 对不上就是别的东西的动画。这里给原版回城物品补上同一道检查;人自己拿魔镜用、/recall 都是魔镜起手,不受影响
	public sealed class MirrorGuard : ModSystem
	{
		public override void Load() => On_Player.Spawn += GuardSpawn;
		public override void Unload() => On_Player.Spawn -= GuardSpawn;

		public static bool IsRecallItem(int type) =>
			type is ItemID.MagicMirror or ItemID.IceMirror or ItemID.CellPhone or ItemID.RecallPotion
				or ItemID.Shellphone or ItemID.ShellphoneSpawn or ItemID.ShellphoneOcean or ItemID.ShellphoneHell or ItemID.ShellphoneDummy;

		// 这一下挥动是不是由手上这件东西起的手
		public static bool SwingStartedWith(Player p, Item item) =>
			item != null && !item.IsAir && p.itemAnimationMax == CombinedHooks.TotalAnimationTime(item.useAnimation, p, item);

		static uint _lastLog;
		// agent 这次点名用的回城物品(UseItemHttp 记),到这一帧前都放行
		public static int AgentAllowType;
		public static uint AgentAllowUntil;
		public static bool OverUi;   // StateSnapshotPlayer.SetControls 记的:这一帧光标压在背包/界面上

		// PreItemCheck(原版处理"使用"前的最后一刻)调。这一帧要开始用回城物品,但不是 /recall、/world_switch 在用,
		// 也不是人在世界里亲手点的(窗口有焦点、物理左键按着、光标不在背包/界面上)→ 取消这次"使用"。
		// 11-07 测试存档:收播时手上停在魔镜,寻路途中有模块按了"使用"、或同一帧后面的模块把手切回第 0 格,
		// 魔镜从自己起手,上面那道"挥到一半"的检查拦不住。放在 SetControls 末尾试过拦不到:按键是在 Player.Update
		// 之后、ItemCheck 之前的 ModSystem 钩子里按的
		public static void FinalCheck(Player p, bool overUi)
		{
			if (!p.controlUseItem || p.itemAnimation > 0) return;
			var held = p.HeldItem;
			if (held == null || held.IsAir || !IsRecallItem(held.type)) return;
			if (Recall.IsRunning || WorldSwitch.IsRunning) return;
			// 氧气保护 emergency 就是要用魔镜/回忆药水逃命(11-23 地下狩猎 1123_052654:淹在水坑里转 emergency,回忆药水被这里拦了 105 秒,
			// emergency 一直不结束,RecedingNav 一直等它,后面所有寻路都不开工)
			if (OxygenRescue.State == "emergency") return;
			// 11-25 克 7:泡在岩浆里想 /item_use 魔镜/回忆药水逃命,被这里拦了(只认 /recall)。agent 亲自发 /item_use 点名用的就是这一格:放行
			if (ItemUseCoordinator.FromAgent && (ItemUseCoordinator.ActiveSlot == p.selectedItem || ItemUseCoordinator.ActiveSlot == -1)) return;
			// /use_item(/item_use 不给目标格时也转到这)按的是 PendingControl,不经过 ItemUseCoordinator:按下那一刻记下物品,2 秒内放行
			if (held.type == AgentAllowType && Main.GameUpdateCount <= AgentAllowUntil) return;
			// "人亲手点的"要物理鼠标左键真按着(Main.mouseLeft)。只看 Triggers.MouseLeft 不够:11-07 测试存档里
			// 没人碰鼠标、窗口一直在前台,Triggers.MouseLeft 照样间歇为真(它还收手柄右扳机等别的绑定),魔镜被用了几十次
			bool humanClick = BackgroundRun.RealFocus && Main.mouseLeft && Terraria.GameInput.PlayerInput.Triggers.Current.MouseLeft && !overUi;
			if (humanClick) return;
			p.controlUseItem = false;
			if (Main.GameUpdateCount - _lastLog > 60)
			{
				_lastLog = Main.GameUpdateCount;
				DiagLog.Write($"[mirrorguard] 拦下用{held.Name}(槽{p.selectedItem}):不是回城任务也不是人亲手点的"
					+ $" 人的左键={Terraria.GameInput.PlayerInput.Triggers.Current.MouseLeft} 鼠标原始={Main.mouseLeft} 有焦点={BackgroundRun.RealFocus} 光标在界面上={overUi}"
					+ $" 输入模式={Terraria.GameInput.PlayerInput.CurrentInputMode} 手柄={Terraria.GameInput.PlayerInput.UsingGamepad}"
					+ $" 右扳机={Microsoft.Xna.Framework.Input.GamePad.GetState(Microsoft.Xna.Framework.PlayerIndex.One).Triggers.Right:0.00}"
					+ $" 寻路=#{Nav.Game.NavRunner.CurrentId} 灯={AutoLighting.OwnsControls} 抓虫={BugCatch.IsRunning}"
					+ $" 喝药={AutoConsume.Busy} 采集={Harvest.IsRunning} 跳放={StateSnapshotPlayer.JumpPlaceEnabled}");
			}
		}

		static void GuardSpawn(On_Player.orig_Spawn orig, Player self, PlayerSpawnContext context)
		{
			if (context == PlayerSpawnContext.RecallFromItem && self.whoAmI == Main.myPlayer && !Main.gameMenu)
			{
				var held = self.HeldItem;
				if (held != null && IsRecallItem(held.type) && !SwingStartedWith(self, held))
				{
					DiagLog.Write($"[mirrorguard] 拦下回城:{held.Name}(槽{self.selectedItem})拿到的是别的东西挥到一半的动画"
						+ $"(itemAnimationMax={self.itemAnimationMax},{held.Name} 自己起手应是 {CombinedHooks.TotalAnimationTime(held.useAnimation, self, held)});"
						+ $"起手物品见上一条 [handswap],人在 ({(int)(self.position.X / 16f)},{(int)(self.position.Y / 16f)})");
					return;
				}
			}
			orig(self, context);
		}
	}

	// 挥到一半手被换到回城物品上时记一笔:换之前拿的是什么、换到哪一格。查是谁换的手用
	public sealed class HandSwapTrace : ModPlayer
	{
		int _lastSel = -1, _lastType;

		public override bool PreItemCheck()
		{
			if (Player.whoAmI == Main.myPlayer)
			{
				if (AgentNetwork.CanAutomate) MirrorGuard.FinalCheck(Player, MirrorGuard.OverUi);
				int sel = Player.selectedItem;
				if (_lastSel >= 0 && sel != _lastSel && Player.itemAnimation > 0)
				{
					var held = Player.HeldItem;
					if (held != null && MirrorGuard.IsRecallItem(held.type) && !MirrorGuard.SwingStartedWith(Player, held))
						DiagLog.Write($"[handswap] 挥到一半换手:槽{_lastSel}({Lang.GetItemNameValue(_lastType)}) → 槽{sel}({held.Name}),"
							+ $"itemAnimation={Player.itemAnimation}/{Player.itemAnimationMax} itemTime={Player.itemTime}");
				}
				_lastSel = sel; _lastType = Player.HeldItem?.type ?? 0;
				_preAnim = Player.itemAnimation; _preUse = Player.controlUseItem; _preSel = sel;
				_preHeld = Player.HeldItem?.Name; _preCan = AgentNetwork.CanAutomate;
			}
			return true;
		}

		int _preAnim, _preSel; bool _preUse, _preCan; string _preHeld;

		// 回城物品起手的那一帧记一笔:PreItemCheck 里看到的按键状态,和起手后的状态
		public override void PostItemCheck()
		{
			if (Player.whoAmI != Main.myPlayer) return;
			var held = Player.HeldItem;
			if (_preAnim == 0 && Player.itemAnimation > 0 && held != null && MirrorGuard.IsRecallItem(held.type))
				DiagLog.Write($"[mirroruse] {held.Name} 起手:Pre 时 use={_preUse} 槽{_preSel}({_preHeld}) CanAutomate={_preCan} | 现在 槽{Player.selectedItem}"
					+ $" anim={Player.itemAnimation}/{Player.itemAnimationMax} 人的左键={Terraria.GameInput.PlayerInput.Triggers.Current.MouseLeft}"
					+ $" 鼠标原始={Main.mouseLeft} 输入模式={Terraria.GameInput.PlayerInput.CurrentInputMode} 手柄={Terraria.GameInput.PlayerInput.UsingGamepad}"
					+ $" 右扳机={Microsoft.Xna.Framework.Input.GamePad.GetState(Microsoft.Xna.Framework.PlayerIndex.One).Triggers.Right:0.00}"
					+ $" 手柄连着={Microsoft.Xna.Framework.Input.GamePad.GetState(Microsoft.Xna.Framework.PlayerIndex.One).IsConnected} 焦点={BackgroundRun.RealFocus}"
					+ $" 回城任务={Recall.IsRunning} 寻路=#{Nav.Game.NavRunner.CurrentId}");
		}
	}
}
