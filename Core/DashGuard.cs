using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【冲刺只在想冲的时候冲】
	// 11-12 主播:"克苏鲁之盾会在平时寻路的时候,和搭建平台的时候使用";11-13:"克苏鲁之盾用的不是很好"。
	// 原版冲刺 = 双击左/右(Player.DoCommonDashHandle,IL 核对):右键这一帧按下(controlRight && releaseRight)且 dashTime > 0
	// (15 帧内刚点过一次右)就往右冲,左边 dashTime < 0。寻路、施工、走位左右键按得很密,正好凑成双击,方向时机都不受控,
	// 打 boss 时也常常冲进 boss 怀里 —— 走位规划器里根本没有"冲刺"这个动作(Candidates 的 Dash 是悬浮板悬停)。
	// 现在:默认一律不许冲(PostUpdateEquips 把原版刚设好的 dashType 清零);走位要冲时调 Request(方向),
	// 下一帧在原版判冲刺之前把 dashTime 设成 ±15、按住那个方向、标成"刚按下",等于替原版完成一次双击。
	// 只管 AI 控制的本机角色:手动接管(/manual)时不管;联机里没开 AI 的真人客户端不管
	public class DashGuard : ModPlayer
	{
		public static bool Enabled = true;
		static int _want;          // 想冲的方向:1 右,-1 左,0 不冲
		static uint _wantTick;
		static int _blocked;
		public static int Dashes;  // 主动冲了几次(日志/统计)
		// 刚冲过(30 帧内):走位不甩钩(11-13 主播:"刚冲刺就使用钩爪,导致钩爪把人往后面钩")
		static uint _lastDash;
		public static bool JustDashed => Main.GameUpdateCount - _lastDash < 30;

		// 走位调:这一下往 dir 冲(冷却没好、没有冲刺饰品就什么都不做)。返回 true = 会冲
		public static bool Request(Player p, int dir, string why)
		{
			if (!Enabled || p == null || dir == 0 || p.dashDelay != 0 || !HasDash(p)) return false;
			// 挂在钩子上冲 = 钩子的拉扯被打断、或者冲出去又被拽回来(11-13 主播:"冲刺和钩爪的配合不是很好,法师尤为明显");骑坐骑原版也冲不了
			// 疾旋鼬例外:骑着才能冲撞(11-23,见 Core/Chillet.cs)
			if (p.grapCount > 0 || p.mount.Active && !Chillet.Riding(p)) return false;
			if (Dodge.DashLeavesZone(p, dir)) return false;   // 11-23 别冲出战斗区(见 Dodge.DashLeavesZone)
			if (_want == dir && Main.GameUpdateCount - _wantTick < 2) return true;
			_want = dir; _wantTick = Main.GameUpdateCount;
			DiagLog.Write($"[dash] 往{(dir > 0 ? "右" : "左")}冲:{why}");
			return true;
		}

		static int _dashTypeSeen;
		// 本机人物装备给的冲刺类型(原版 dashType:1 忍者装备/分趾袜,2 克苏鲁之盾,3 日耀……)。PostUpdateEquips 里原版值随后被清零,别处读这个
		// 骑着疾旋鼬时是 6(它的冲撞,装备给的冲刺骑着用不了)
		public static int DashTypeSeen => _chilletNow ? 6 : _dashTypeSeen;
		// 冷却好了、能马上冲(寻路执行层看这个)
		public static bool Ready(Player p) => Enabled && p != null && p.dashDelay == 0 && p.grapCount == 0
			&& (Chillet.Riding(p) || _dashTypeSeen != 0 && !p.mount.Active);
		static bool HasDash(Player p) => _dashTypeSeen != 0 || Chillet.Riding(p);
		static bool _chilletNow;
		public static int ChilletDashes, ChilletBlocked;

		public override void PostUpdateEquips()
		{
			if (!Enabled || Player.whoAmI != Main.myPlayer || Main.dedServ) return;
			_dashTypeSeen = Player.dashType;
			_chilletNow = Chillet.Riding(Player);
			// 【疾旋鼬冲撞】(11-23):Port145 在 DashMovement 里每帧把 dashType 重设成 6(ChilletDash.cs),这里清 dashType 拦不住。
			// 它的"双击"判定(DoCommonDashHandle)是:第一下右键按下把 dashTime 设 15、之后每帧 -1,15 帧内再按一下就冲。
			// 所以没人要求时每帧把 dashTime 清零 = 两下凑不成双击;要求时照下面的办法替它双击(同一套 dashTime/按键)
			if (_chilletNow)
			{
				if (Main.netMode == NetmodeID.MultiplayerClient && !AgentNetwork.CanAutomate) return;
				if (Manual.On) return;
				if (_want != 0 && Main.GameUpdateCount - _wantTick <= 2 && Player.dashDelay == 0)
				{
					Player.dashTime = 15 * _want;
					if (_want > 0) { Player.controlRight = true; Player.controlLeft = false; Player.releaseRight = true; }
					else { Player.controlLeft = true; Player.controlRight = false; Player.releaseLeft = true; }
					_want = 0;
					Dashes++; ChilletDashes++;
					_lastDash = Main.GameUpdateCount;
					return;
				}
				if (Main.GameUpdateCount - _wantTick > 2) _want = 0;
				if (Player.dashTime != 0) { Player.dashTime = 0; ChilletBlocked++; }
				return;
			}
			if (Player.dashType == 0) return;
			if (Main.netMode == NetmodeID.MultiplayerClient && !AgentNetwork.CanAutomate) return;
			if (Manual.On) return;
			// 走位刚要求冲:替原版"双击"
			if (_want != 0 && Main.GameUpdateCount - _wantTick <= 2 && Player.dashDelay == 0)
			{
				Player.dashTime = 15 * _want;
				if (_want > 0) { Player.controlRight = true; Player.controlLeft = false; Player.releaseRight = true; }
				else { Player.controlLeft = true; Player.controlRight = false; Player.releaseLeft = true; }
				_want = 0;
				Dashes++;
				_lastDash = Main.GameUpdateCount;
				return;
			}
			if (Main.GameUpdateCount - _wantTick > 2) _want = 0;
			Player.dashType = 0;
			if (++_blocked == 1) DiagLog.Write("[dash] 冲刺只在走位要求时用(克苏鲁之盾这类),寻路/施工/乱按左右不会冲出去");
		}
	}
}
