using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.JevariaCombat;

namespace AiTerra.Tactic
{
	// 【宏动作执行】(11-23 长期判断重构第 4 步)。反射层选中"跟宏动作"(DodgePlanner.MacroIndex)时 Dodge 调这里按脚本按键:
	// 起跳按住 → 第 FireAt 帧朝 Aim 出钩(和 GameMovement 同一套:鼠标摆到瞄准点、releaseHook+controlHook)→ 挂上后不按跳、拉到离钩点 3 格内
	// 或拉满 24 帧按一下跳松钩(1.4.5 规则只松钩、速度带走)→ 松了以后只按方向键,落地结束。
	// 反射层改选别的候选 = 宏动作作废(Abort):钩还挂着就收掉,交回 GameMovement
	public static class MacroExec
	{
		public static bool Running { get; private set; }
		static bool _hookHeldLast, _jumpHeldLast;

		public static ActionResult Apply(Player p, GameMovement m, DodgePlanner pl)
		{
			var sc = pl.Macro;
			var intent = DodgePlanner.Candidates[DodgePlanner.MacroIndex];
			if (sc == null) return new ActionResult(intent, DodgeIntent.Idle, "macro gone", ApplyResult.InvalidAnchor);
			ulong now = Main.GameUpdateCount;
			if (sc.Start == 0)
			{
				if (p.velocity.Y != 0f || p.grapCount > 0) return new ActionResult(intent, DodgeIntent.Idle, "macro not grounded", ApplyResult.InvalidAnchor);
				m.Release(p);   // GameMovement 那边的钩爪/跳状态清掉,这几十帧归这里
				sc.Start = now;
				Running = true;
				_hookHeldLast = _jumpHeldLast = false;
				DiagLog.Write($"[macro] 开始 {sc.Why}");
				PlanStats.Count("macro_start");
			}
			int t = (int)(now - sc.Start);
			p.controlLeft = sc.Dir < 0; p.controlRight = sc.Dir > 0;
			p.controlUp = false; p.controlDown = false;
			bool jump = false, hook = false;
			if (!sc.Fired)
			{
				if (t < sc.JumpHold) { jump = true; if (t == 0) p.releaseJump = true; }
				if (t >= sc.FireAt)
				{
					GameMovement.AimHook(sc.Aim);
					p.releaseHook = true; hook = true;
					sc.Fired = true;
				}
			}
			else if (!sc.Released)
			{
				if (p.grapCount > 0 && !sc.Latched)
				{
					sc.Latched = true; sc.LatchedTick = now;
					sc.Head = HookHead(p) ?? sc.PredHead;
					PlanStats.Count("macro_latch_err", System.Math.Abs((int)(now - sc.Start) - sc.PredLatch));
				}
				if (sc.Latched)
				{
					if (p.grapCount == 0) sc.Released = true;
					else
					{
						var h = HookHead(p) ?? sc.Head;
						sc.Head = h;
						if (Vector2.Distance(p.Center, h) <= sc.ReleasePx || now - sc.LatchedTick >= GameMovement.HookMaxPullTicks)
						{
							jump = true; p.releaseJump = true;   // 新按下一次跳 = 松钩
							sc.Released = true;
						}
					}
				}
				else if (t > sc.FireAt + 45)
				{
					// 钩头飞了 45 帧还没挂上:作废
					Abort(p, pl, "钩没挂上");
					return new ActionResult(intent, DodgeIntent.Idle, "macro hook missed", ApplyResult.InvalidAnchor);
				}
			}
			p.controlJump = jump;
			p.controlHook = hook;
			// 调试(第 4 步冒烟:钩头一直"在飞"挂不上):出钩后 12 帧记钩头弹幕在不在、在哪、状态
			if (sc.Fired && !sc.Latched && t <= sc.FireAt + 12)
			{
				string hs = "";
				for (int k = 0; k < Main.maxProjectiles; k++)
				{
					var pr = Main.projectile[k];
					if (pr.active && pr.owner == p.whoAmI && pr.aiStyle == 7) hs += $" 钩#{k}({pr.Center.X / 16f:0.0},{pr.Center.Y / 16f:0.0}) ai0={pr.ai[0]:0} v=({pr.velocity.X:0.0},{pr.velocity.Y:0.0})";
				}
				DiagLog.Write($"[macro] t{t} 人({p.Center.X / 16f:0.0},{p.Center.Y / 16f:0.0}) 瞄({sc.Aim.X / 16f:0.0},{sc.Aim.Y / 16f:0.0}) mouse世界({Main.mouseX + Main.screenPosition.X:0},{Main.mouseY + Main.screenPosition.Y:0})/16=({(Main.mouseX + Main.screenPosition.X) / 16f:0.0},{(Main.mouseY + Main.screenPosition.Y) / 16f:0.0}) grap={p.grapCount} hook={hook} rel={p.releaseHook}{(hs.Length > 0 ? hs : " 没有钩头")}");
			}
			if (sc.Released && p.velocity.Y == 0f && t > 3)
			{
				int feet = (int)((p.position.Y + p.height + 1f) / 16f);
				bool ok = feet == sc.TargetRow;
				PlanStats.Count(ok ? "macro_ok" : "macro_miss");
				DiagLog.Write($"[macro] 落地 {(ok ? "到了" : "没到")} 脚在行{feet}(目标{sc.TargetRow}) x{p.Center.X / 16f:0}(预计{sc.LandX / 16f:0}) 第{t}帧(预计{sc.LandAt})");
				pl.Macro = null; Running = false;
			}
			else if (t > MacroScript.Len) { Abort(p, pl, "超时"); }
			return new ActionResult(intent, intent, $"macro t{t}{(sc.Released ? " released" : sc.Latched ? " pulling" : sc.Fired ? " hook flying" : " jumping")}");
		}

		public static void Abort(Player p, DodgePlanner pl, string why)
		{
			if (!Running) return;
			Running = false;
			if (p != null && p.grapCount > 0) p.RemoveAllGrapplingHooks();
			if (pl.Macro != null) DiagLog.Write($"[macro] 作废({why}) 第{(int)(Main.GameUpdateCount - pl.Macro.Start)}帧");
			PlanStats.Count("macro_abort");
			pl.Macro = null;
		}

		static Vector2? HookHead(Player p)
		{
			for (int k = 0; k < Main.maxProjectiles; k++)
			{
				var pr = Main.projectile[k];
				if (pr.active && pr.owner == p.whoAmI && pr.aiStyle == 7 && pr.ai[0] == 2f) return pr.Center;
			}
			return null;
		}
	}
}
