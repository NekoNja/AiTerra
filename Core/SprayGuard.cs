using System;
using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【机器人放的东西不让喷漆器染】(11-26 主播选的"修喷漆器误染")。
	// 喷漆器(2216,还有建筑师发明背包 3061、手持工具箱 5126)放在背包里就有 player.autoPaint:开着时人放下去的每一格方块、墙、家具,
	// 原版都顺手刷上背包里排最前的那罐漆(先弹药栏 54~57,再 0~57)。人自己盖东西要的就是这个;
	// 机器人放的没人要:自动插的火把、模板盖房、搭桥、平台、放置原语垫的临时块,全被刷上碰巧排最前的那罐
	// (11-26 实测:设计稿施工结束后自动插的一支火把被染黑;保护关着让机器人放 3 块石头,3 块全黑、耗 3 罐漆)。
	// 机器人放东西的入口有三十多处(各自按 controlUseItem 走原版 PlaceThing),一处处关开关管不过来;
	// 原版自动喷漆却只有四个调用点,都是 Player.TryPainting(x, y, 墙?, applyItemAnimation: false)(漆刷、漆滚走的是 true):
	//   PlaceThing_Walls(放墙)、PlaceThing_Walls_FillEmptySpace(放墙时顺手填的邻格)、PlaceThing_TryReplacingWalls(换墙)、
	//   PlaceThing_Tiles_PlaceIt_AutoPaintAndActuate(放方块、家具)。
	// 在这四处把"调 TryPainting"换成调 Guarded,由它决定这一下喷不喷:
	//   · 联机里的真人窗口(AiClient=false):不管,照原版。
	//   · 有施工器登记了 Want(设计稿施工):只有"这格放下去的正是设计稿要的东西、设计稿要它带漆、排最前的正是那罐漆"才喷,别的一律不喷。
	//   · 没有施工器在管:窗口在前台、人正按着鼠标左键、光标也还在人指的地方 → 人放的,照原版;
	//     其余都是机器人放的(机器人放东西必先挪光标)→ 不喷。
	// 不动 builderAccStatus[3](那是玩家存档里的开关),只是这一下不刷、不耗漆。/spray_guard {"on":false} 关掉保护。
	//
	// 【为什么不只钩 On_Player.TryPainting】第一版只钩了它,实测方块、火把拦住了,墙没拦住:
	// Port145(g-interact-range)给 PlaceThing_Walls 打过 IL 补丁,补丁生成的新方法当场就编译,TryPainting 这种小方法被直接内联进去,
	// 之后再钩 TryPainting 的入口,对那个已经内联的调用点没用。换调用点会让这四个方法带着所有补丁重新生成,不怕内联。
	// On 钩留着兜底(别的模组自己调 TryPainting 的、哪天原版多出一个调用点的)。
	// 注册顺序:先里后外(被调用的先钩上,最后才是 PlaceThing_Walls),免得外层重新编译时又把里层的旧样子内联进去
	public class SprayGuard : ModSystem
	{
		public static bool Enabled = true;
		// 施工器登记:世界格 (x, y)、是不是墙 → 现在放在这格上的东西该带几号漆;0 = 不该喷。null = 没有施工器在管
		public static Func<int, int, bool, int> Want;
		public static int Blocked, Passed, Swapped;
		public static string Last = "";
		static uint _lastLog;
		static Action<Player, int, int, bool, bool> _orig;
		static MethodInfo _guarded;
		[ThreadStatic] static bool _judged;

		public override void Load()
		{
			if (Main.dedServ) return;
			On_Player.TryPainting += OnTryPainting;
			try
			{
				const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
				var target = typeof(Player).GetMethod("TryPainting", any, null, new[] { typeof(int), typeof(int), typeof(bool), typeof(bool) }, null);
				_guarded = typeof(SprayGuard).GetMethod(nameof(Guarded), BindingFlags.Public | BindingFlags.Static);
				if (target == null || _guarded == null) { DiagLog.Write("[spray] Player.TryPainting 没找到,只挂了入口钩子(别的模组补过的调用点可能拦不住)"); return; }
				_orig = (Action<Player, int, int, bool, bool>)Delegate.CreateDelegate(typeof(Action<Player, int, int, bool, bool>), target);
				IL_Player.PlaceThing_Walls_FillEmptySpace += Swap;
				IL_Player.PlaceThing_TryReplacingWalls += Swap;
				IL_Player.PlaceThing_Tiles_PlaceIt_AutoPaintAndActuate += Swap;
				IL_Player.PlaceThing_Walls += Swap;
			}
			catch (Exception e) { DiagLog.Write($"[spray] 换调用点失败,只剩入口钩子:{e.GetType().Name} {e.Message}"); }
		}

		public override void Unload() { Want = null; _orig = null; _guarded = null; Swapped = 0; }

		static void Swap(ILContext il)
		{
			var c = new ILCursor(il);
			int n = 0;
			while (c.TryGotoNext(i => i.MatchCallOrCallvirt<Player>("TryPainting")))
			{
				// 只换调用的目标:Guarded(Player, x, y, 墙, 动画) 和实例方法 TryPainting 在栈上的摆法一样,不删不插,跳转标签不受影响
				c.Next.OpCode = OpCodes.Call;
				c.Next.Operand = il.Import(_guarded);
				c.Index++;
				n++;
			}
			Swapped += n;
			DiagLog.Write($"[spray] {il.Method.Name} 换了 {n} 处喷漆调用");
		}

		// 【这一下是人放的还是机器人放的】人的点击这一帧拷进 controlUseItem 的那一刻(TriggersSet.CopyInto 末尾的 ProcessTriggers,
		// 在机器人的 SetControls 之前)记下:人按没按左键、当时光标在哪。机器人要放东西必先把光标挪到目标格上,
		// 所以"人按着、机器人这几帧没碰过光标(Cursor.AimedLately)、光标到放的那一刻也还在人指的地方"才是人放的;拿不准的一律当机器人放的。
		// 第一版只看"人按没按着":机器人施工时主播点了两下游戏窗口,那两帧机器人放的墙就被当成人放的染黑了(11-26 实测模板盖房耗了 2 罐)。
		// 光标位置那一条单用也不够:窗口在后台时原版不刷新 Main.mouseX,机器人上一帧写的目标会留到下一帧,被当成"人指的地方"
		internal static bool HumanUse, TestHumanHeld;
		internal static int HumanMx, HumanMy;
		internal static uint HumanFrame;
		static bool HumanPlacing()
		{
			if (Cursor.AimedLately(3)) return false;
			if (HumanFrame != Main.GameUpdateCount || Main.mouseX != HumanMx || Main.mouseY != HumanMy) return false;
			return TestHumanHeld || (HumanUse && BackgroundRun.RealFocus);
		}

		// 这一下喷不喷
		static bool Judge(Player self, int x, int y, bool wall, bool anim)
		{
			if (anim || !Enabled || self.whoAmI != Main.myPlayer
				|| (Main.netMode == NetmodeID.MultiplayerClient && !Config.I.AiClient)) return true;
			var front = self.FindPaintOrCoating();
			if (front == null) return false;   // 身上没漆,原版也什么都不做
			var want = Want;
			bool pass;
			if (want != null)
			{
				int paint = 0;
				try { paint = want(x, y, wall); } catch (Exception) { }
				pass = paint > 0 && front.paint == paint && front.paintCoating == 0;
			}
			else pass = HumanPlacing();
			if (pass) { Passed++; return true; }
			Blocked++;
			Last = $"{DateTime.Now:HH:mm:ss} ({x},{y}){(wall ? "墙" : "")} 没喷 {front.Name}";
			if (_lastLog == 0 || Main.GameUpdateCount - _lastLog > 600)   // 一趟施工能拦几百下,十秒记一条
			{
				_lastLog = Math.Max(1, Main.GameUpdateCount);
				DiagLog.Write($"[spray] 机器人放的东西没让喷漆器染:{Last}(累计拦 {Blocked}、放行 {Passed})");
			}
			return false;
		}

		// 四个调用点换成调它(Swap)
		public static void Guarded(Player self, int x, int y, bool paintingAWall, bool applyItemAnimation)
		{
			if (!Judge(self, x, y, paintingAWall, applyItemAnimation)) return;
			bool was = _judged;
			_judged = true;
			try { _orig(self, x, y, paintingAWall, applyItemAnimation); }
			finally { _judged = was; }
		}

		// 兜底:没被换掉的调用点
		static void OnTryPainting(On_Player.orig_TryPainting orig, Player self, int x, int y, bool paintingAWall, bool applyItemAnimation)
		{
			if (_judged || Judge(self, x, y, paintingAWall, applyItemAnimation)) orig(self, x, y, paintingAWall, applyItemAnimation);
		}

		internal static string Status()
		{
			var p = Main.LocalPlayer;
			var front = p?.FindPaintOrCoating();
			return "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false")
				+ ",\"sprayer\":" + (p != null && p.autoPaint ? "true" : "false")
				+ ",\"sprayer_switch_on\":" + (p != null && p.builderAccStatus[3] == 0 ? "true" : "false")
				+ ",\"front_paint\":" + (front == null ? "null" : "{\"item\":" + front.type + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(front.Name) + "\",\"paint\":" + front.paint + ",\"coating\":" + front.paintCoating + "}")
				+ ",\"builder\":" + (Want != null ? "true" : "false")
				+ ",\"call_sites\":" + Swapped
				+ (TestHumanHeld ? ",\"test_human_held\":true" : "")
				+ ",\"blocked\":" + Blocked + ",\"passed\":" + Passed
				+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\""
				+ ",\"note\":\"带着喷漆器时,机器人放的方块/墙/家具/火把不再被刷上背包里排最前的那罐漆;人按着鼠标放的照原版;设计稿施工(/design_build)里要漆的格照常喷。call_sites 应该是 4\"}";
		}
	}

	// 记下这一帧人的输入(见 SprayGuard.HumanPlacing)
	public class SprayGuardPlayer : ModPlayer
	{
		public override void ProcessTriggers(TriggersSet triggersSet)
		{
			if (Player.whoAmI != Main.myPlayer) return;
			SprayGuard.HumanUse = triggersSet.MouseLeft;
			SprayGuard.HumanMx = Main.mouseX;
			SprayGuard.HumanMy = Main.mouseY;
			SprayGuard.HumanFrame = Main.GameUpdateCount;
		}
	}
}
