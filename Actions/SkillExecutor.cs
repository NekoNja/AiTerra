using System;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 现在只有 PillarBuild 会被设上;其余成员是老 /skill 接口留下的,枚举本身对外不变
	public enum SkillState
	{
		Idle,
		PillarBuild,
		PillarWait,
		PillarLaunch,
		DigDown,
		DigLeft,
		DigRight,
		DigUp,
	}

	// "平台当绳子"原地往上爬:站稳了就起跳,上升途中头顶那格一进射程就补一块平台,落在新平台上再跳,直到脚踩到目标行。
	// 调用方:盖房爬到左下角(HouseBuilder 的 Lift);储物间、防摔、急停只看 IsActive / 调 Stop。
	// 每帧现看现放,不回放录好的按键:录制写死一跳两格,地形一变就错。
	public class SkillExecutor : ModSystem
	{
		// 每跳按住几帧。实测爬 10 格:7 帧 156 帧、9 帧 133 帧、11 帧反而更慢 —— 瓶颈是放块的手,跳太高只是在空中等
		const int HoldJump = 9;
		const int NudgeGrace = 20;    // 起跳被头顶挡住时,最多往能跳的一边挪几帧
		const int StallLimit = 3;     // 连着几跳没升高就放弃
		const float MinRise = 10f;    // 没遮挡的一跳能升 93px;推演出来不到 10px 就是头顶被挡死了
		const int SimHold = 15;

		public static volatile SkillState State = SkillState.Idle;
		public static bool IsActive => State != SkillState.Idle;
		// 只是记一下往哪边爬,现在没人读
		public static volatile bool DirectionRight = true;
		// 打开后每帧记一行:跳多高、往哪格放、够不够得着、手空没空。要改跳跃帧数先拿它把放置窗口量清楚
		public static bool PillarTrace;

		// 一次爬升的全部进度;开工时整个换新的
		sealed class Climb
		{
			public int Goal;                     // 脚要踩上的行
			public int Pin = int.MinValue;       // 调用方钉死的列;MinValue=没钉
			public int Col;                      // 这一跳往哪列放
			public int Next = int.MaxValue;      // 下一块平台放哪行;MaxValue=还没落过地,锚点没定
			public int Hold, Air, Takeoff, Stalls, Nudges;
			public int Placed, Jumps, Frames;
			public string Veto = "";
		}

		static Climb _c = new();

		// col:钉死在哪一列砌。不钉就每次落地按脚下支撑现找 —— 人卡在两列中间时那个结果会来回跳,
		// 锚点跟着换列,一块也砌不稳(规划给 2906、执行放 2907,50 次只成 5 次)。
		public static void StartPillarJump(bool dirRight, int targetWy, bool trace = true, int col = int.MinValue)
		{
			_c = new Climb { Goal = targetWy, Pin = col, Col = col == int.MinValue ? 0 : col };
			(PillarTrace, DirectionRight) = (trace, dirRight);
			DiagLog.Write($"[pillar] start dirRight={dirRight} targetWy={targetWy}");
			State = SkillState.PillarBuild;
		}

		// 放块那只手(PlaceCoordinator)也一起收
		public static void Stop() { State = SkillState.Idle; PlaceCoordinator.Stop(); }

		static void Quit(string note)
		{
			DiagLog.Write(note);
			Stop();
		}

		public static void ApplyControls()
		{
			if (State == SkillState.Idle) return;
			Player me = Main.LocalPlayer;
			if (me is not { active: true }) { Quit("[pillar] stop: no player"); return; }
			// 每帧都找一次:平台只在背包里就顺手换到快捷栏
			int slot = PlatformSlot(me);
			if (State != SkillState.PillarBuild) return;
			if (slot < 0) { Quit("[pillar] stop: no platform slot"); return; }
			ClimbFrame(me, slot, _c);
		}

		static void ClimbFrame(Player me, int slot, Climb c)
		{
			// 这一步顺带把干地/水/蜂蜜三份参数交给推演器,每帧都要做
			var phys = PhysicsSimulator.Params.FromPlayer(me);
			int feet = (int)((me.position.Y + me.height) / 16f);
			bool standing = me.velocity.Y == 0f;

			// 只在站着时问"跳不跳得起来":空中的人头顶本来就贴着刚放的平台,一问就把自己判死
			if (standing && Rise(me, 0f, phys) < MinRise)
			{
				TakeoffBlocked(me, c, phys);
				return;
			}
			c.Nudges = 0;
			c.Frames++;

			// 到没到看脚下真有东西:只比行号的话起步那一帧就"到了"(脚下地面行本来就是目标行),
			// 调用方按身体行判又说没到,两边差一格就 start/done 空转
			if (standing && feet <= c.Goal && Predicates.IsGround(MidCol(me), feet))
			{
				DiagLog.Write($"[pillar] done feetY={feet} target={c.Goal} placed={c.Placed} jumps={c.Jumps} frames={c.Frames} hold={HoldJump}");
				Stop();
				return;
			}
			if (standing && !Landed(me, c, feet)) return;

			if (c.Hold > 0) { c.Hold--; me.controlJump = true; }
			if (!standing) c.Air++;

			// 悬空开工时还没落过地,锚点还是初值,拿它当下标会越界。等第一次落地定下来
			if (c.Next == int.MaxValue) return;
			int floorOfGoal = c.Goal - 1;
			while (c.Next > floorOfGoal && Main.tile[c.Col, c.Next].HasTile) c.Next--;

			bool go = c.Next >= floorOfGoal && Placeable(me, c.Col, c.Next, c);
			if (PillarTrace && DiagLog.Trace) TraceFrame(me, c, slot, feet, go);
			if (!go) return;

			me.selectedItem = slot;
			Main.SmartCursorWanted_Mouse = false;
			Cursor.AimTile(c.Col, c.Next);
			if (me.itemTime != 0) return;
			me.controlUseItem = true;
			c.Placed++;
		}

		// 头顶被挡:只有一边挪一点能跳就往那边挪。挪动下一帧才生效,这一帧必须让出来,
		// 拿没变的位置再判一次肯定还是挡着(以前就是这么把自己判死的)
		static void TakeoffBlocked(Player me, Climb c, PhysicsSimulator.Params phys)
		{
			bool left = Rise(me, -4f, phys) >= MinRise;
			bool right = Rise(me, 4f, phys) >= MinRise;
			if (left != right && ++c.Nudges <= NudgeGrace)
			{
				if (c.Nudges == 1)
					DiagLog.Write($"[pillar_nudge] blocked px={me.position.X:0.##} clearLeft={left} clearRight={right} 挪开试试");
				if (left) me.controlLeft = true;
				else me.controlRight = true;
				return;
			}
			Quit(c.Nudges > NudgeGrace
				? $"[pillar] 挪了{NudgeGrace}帧还是跳不起来 px={me.position.X:0.##},放弃"
				: $"[pillar] 跳不起来 px={me.position.X:0.##} clearLeft={left} clearRight={right},放弃");
		}

		// 原地起跳按满 SimHold 帧,推演能升多少像素
		static float Rise(Player me, float shiftX, PhysicsSimulator.Params phys)
		{
			var from = new PhysicsSimulator.State
			{
				Px = me.position.X + shiftX,
				Py = me.position.Y,
				Vx = 0f,
				Vy = 0f,
				Grounded = true,
				JumpFramesLeft = SimHold,
			};
			return me.position.Y - PhysicsSimulator.SimulateJump(from, 0, SimHold, phys).MinPy;
		}

		// 落地这一帧:结算上一跳、定下一跳往哪列哪行放、再起跳。返回 false = 已经放弃
		static bool Landed(Player me, Climb c, int feet)
		{
			if (c.Air > 0)
			{
				bool rose = feet < c.Takeoff;
				c.Stalls = rose ? 0 : c.Stalls + 1;
				if (!rose)
				{
					DiagLog.Write($"[pillar] stall feetY={feet} was={c.Takeoff} stalls={c.Stalls} anchor=({c.Col},{c.Next}) target={c.Goal} veto={c.Veto} placed={c.Placed}");
					if (c.Stalls >= StallLimit) { Quit("[pillar] stop: no progress"); return false; }
				}
				c.Air = 0;
			}
			if (c.Takeoff != 0 && c.Takeoff != feet)
				DiagLog.Write($"[pillar] jump#{c.Jumps} rose={c.Takeoff - feet} feetY={feet}");
			c.Takeoff = feet;

			// 先用钉死的列;那列脚下真没东西才换成脚踩着的那列。
			// 只看身体中心的话,人悬在两列之间时锚点贴不住(站 2711 却往 2712 放)
			bool pinHolds = c.Pin != int.MinValue && Predicates.IsSolid(c.Pin, Bearing(c.Pin, feet));
			c.Col = pinHolds ? c.Pin : FootCol(me, feet);
			c.Next = Bearing(c.Col, feet) - 1;
			c.Hold = HoldJump;
			c.Jumps++;
			return true;
		}

		// 真正托住人的行:斜坡上人会陷下去一点,脚所在行未必是实心,往下最多找两行
		static int Bearing(int col, int feet)
		{
			for (int dy = 0; dy <= 2; dy++)
				if (Predicates.IsSolid(col, feet + dy)) return feet + dy;
			return feet;
		}

		// 身体压着的几列里哪列脚下有东西;中心列站得住优先,都没有就退回中心列
		static int FootCol(Player me, int feet)
		{
			int mid = MidCol(me);
			if (Predicates.IsSolid(mid, Bearing(mid, feet))) return mid;
			var box = Body(me);
			for (int x = box.l; x <= box.r; x++)
				if (Predicates.IsSolid(x, Bearing(x, feet))) return x;
			return mid;
		}

		static int MidCol(Player me) => (int)((me.position.X + me.width / 2f) / 16f);

		static (int l, int r, int t, int b) Body(Player me) => (
			(int)(me.position.X / 16f),
			(int)((me.position.X + me.width - 1) / 16f),
			(int)(me.position.Y / 16f),
			(int)((me.position.Y + me.height - 1) / 16f));

		// 这一格现在能不能放:界内、空着、不在身体里、够得着、旁边有东西可贴(原版不贴邻居会拒)
		static bool Placeable(Player me, int x, int y, Climb c)
		{
			c.Veto = Refusal(me, x, y) ?? "";
			return c.Veto.Length == 0;
		}

		static string Refusal(Player me, int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return "oob";
			if (Main.tile[x, y].HasTile) return "occupied";
			var box = Body(me);
			if (box.l <= x && x <= box.r && box.t <= y && y <= box.b) return $"in_body[{box.l}..{box.r}]x[{box.t}..{box.b}]";
			if (!Reach.CanPlace(me, x, y)) return "out_of_reach";
			// 问的是四个邻居,不是这格自己(它当然是空的)
			bool leaning = Predicates.IsGround(x, y - 1) || Predicates.IsGround(x, y + 1)
						|| Predicates.IsGround(x - 1, y) || Predicates.IsGround(x + 1, y);
			return leaning ? null : "no_anchor";
		}

		static bool IsPlatformItem(Item it)
		{
			if (it is not { IsAir: false } || it.createTile < 0) return false;
			var plat = Terraria.ID.TileID.Sets.Platforms;
			return plat != null && it.createTile < plat.Length && plat[it.createTile];
		}

		// 快捷栏(0..9,selectedItem 只认这些)里的平台;没有就从背包挪一叠上来。补货不归这里,归 PlatformStock
		static int PlatformSlot(Player me)
		{
			int hot = Array.FindIndex(me.inventory, 0, 10, IsPlatformItem);
			if (hot >= 0) return hot;
			int bag = Array.FindIndex(me.inventory, 10, IsPlatformItem);
			if (bag < 0) return -1;
			int to = PlaceAction.FreeHotbarSlot(me);
			(me.inventory[to], me.inventory[bag]) = (me.inventory[bag], me.inventory[to]);
			return to;
		}

		// 头顶到第一块实心还空几格(最多看 12 格):跳不满多半是它挡的
		static int Headroom(Player me, int col)
		{
			int head = (int)(me.position.Y / 16f);
			int n = 0;
			while (n < 12 && !Predicates.IsSolid(col, head - 1 - n)) n++;
			return n;
		}

		static void TraceFrame(Player me, Climb c, int slot, int feet, bool go)
		{
			var box = Body(me);
			Item held = me.inventory[slot];
			int useTime = held is { IsAir: false } ? held.useTime : -1;
			float dx = c.Col * 16f + 8f - me.Center.X, dy = c.Next * 16f + 8f - me.Center.Y;
			float cells = MathF.Sqrt(dx * dx + dy * dy) / 16f;
			DiagLog.Trc($"[ptrace] f={c.Frames} feetY={feet} vy={me.velocity.Y:0.##} hold={c.Hold} "
				+ $"box=[{box.l}..{box.r}]x[{box.t}..{box.b}] anchor=({c.Col},{c.Next}) dist={cells:0.0}格 "
				+ $"itemTime={me.itemTime} useTime={useTime} head={Headroom(me, c.Col)} veto={(go ? "OK" : c.Veto)}");
		}
	}
}
