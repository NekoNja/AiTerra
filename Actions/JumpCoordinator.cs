using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 跳跃执行器:每帧由 StateSnapshotPlayer 的控制链调 ApplyControls,往 Player 上按方向键/跳键。
	// 三种跳法:
	//   Start      —— 助跑跳:先跑到起跳点、把横速跑满再按跳,跳起来按住方向直到接近目标(不自己结束)
	//   StartReplay—— 只做助跑那一半:到点、速度对了就收手,不按跳(由别人接着按)
	//   StartHop   —— 原地小跳(11-27 bug 3/15,现场 20261126_220640/220642):寻路的 SlopeHop / StepToStand 以前用 Start
	//                 在原地起跳,可 Start 要在起跳点把横速跑满才按跳,站着原地永远凑不齐,人在起跳点左右蹭;
	//                 起跳后它也不自己结束,寻路等 IsActive 变 false 才接着规划,于是一直 waiting
	//                 (克 60 格去不了、鱼神庙模式 80 秒没动一步)。小跳:站稳就跳、按住方向到过了目标,落地或 90 帧后自己结束
	public class JumpCoordinator : ModSystem
	{
		enum Style { RunUp, Replay, Hop }

		static readonly object Gate = new object();

		// 当前这一跳。只在 Gate 里读写
		static bool _on;
		static Style _style;
		static int _sign = 1;              // +1 往右,-1 往左
		static float _launchAt, _aimAt;    // 起跳点、目标点(人中心 x,像素)
		static bool _airborne;             // 已经按下过跳
		static int _holdLeft;              // 还要按住跳键几帧
		static int _hopAge;                // 小跳开始后过了几帧

		const int HopGiveUp = 90;          // 小跳最多这么多帧,没落地也算完
		const int HopWaitGround = 30;      // 小跳一直不着地(在空中、挂钩)等这么久就放弃
		const float RunUpZone = 16f;       // 离起跳点还远于这个就只管往前跑
		const float LaunchSlackPx = 4f;    // 起跳点允许的偏差
		const float SpeedSlack = 0.5f;     // 横速离满速差多少以内算跑满了
		const float CoastBeforeAim = 48f;  // 助跑跳在离目标这么近时松开方向,别冲过头

		// 起跳时推算的落点格(只写日志用);算不出来是 -1
		public static int PredictedLandWx = -1;
		public static int PredictedLandWy = -1;

		public static bool IsActive { get { lock (Gate) return _on; } }

		static void Arm(Style style, bool dirRight, float launchX, float targetX)
		{
			lock (Gate)
			{
				_style = style;
				_sign = dirRight ? 1 : -1;
				_launchAt = launchX;
				_aimAt = targetX;
				_airborne = false;
				_holdLeft = 0;
				_hopAge = 0;
				_on = true;
			}
		}

		public static void StartReplay(bool dirRight, float launchX) => Arm(Style.Replay, dirRight, launchX, launchX);

		public static void Start(bool dirRight, float launchX, float targetX) => Arm(Style.RunUp, dirRight, launchX, targetX);

		// 11-27:原地小跳。落地或 90 帧后 IsActive 自己变 false
		public static void StartHop(bool dirRight, float targetX) => Arm(Style.Hop, dirRight, targetX, targetX);

		public static void Stop()
		{
			lock (Gate) _on = false;
		}

		static void Press(Player p, int sign)
		{
			if (sign > 0) p.controlRight = true;
			else p.controlLeft = true;
		}

		static float MidX(Player p) => p.position.X + p.width / 2f;

		// 人中心有没有到(或过)目标;slack 是提前量,正数 = 离目标还差 slack 像素就算到
		static bool Reached(float cx, float slack) => _sign > 0 ? cx >= _aimAt - slack : cx <= _aimAt + slack;

		// 按住跳键的那几帧:原版 jumpHeight 帧续跳,多给两帧余量
		static void BeginHold(Player p)
		{
			_airborne = true;
			_holdLeft = Player.jumpHeight + 2;
			p.controlJump = true;
		}

		static void KeepHolding(Player p)
		{
			if (_holdLeft <= 0) return;
			p.controlJump = true;
			_holdLeft--;
		}

		// 粗略推一遍这一跳落在哪格,只为日志。按住 hold 帧保持起跳速度,之后加重力到下落封顶,
		// 每帧走原版 TileCollision;某一轴被挡住就把那一轴速度清零
		static void PredictLanding(Player p, int hold)
		{
			float g = p.gravity > 0f ? p.gravity : 0.4f;
			float cap = p.maxFallSpeed > 0f ? p.maxFallSpeed : 10f;
			var at = p.position;
			var v = new Vector2(p.velocity.X, -Player.jumpSpeed);
			int tick = 0;
			while (tick < 300)
			{
				bool wasFalling = v.Y > 0f;
				v.Y = tick < hold ? -Player.jumpSpeed : System.Math.Min(v.Y + g, cap);
				var step = Collision.TileCollision(at, v, p.width, p.height, false, false, 1);
				at += step;
				if (tick > hold && wasFalling && step.Y == 0f && v.Y > 0f)
				{
					PredictedLandWx = (int)((at.X + p.width / 2f) / 16);
					PredictedLandWy = (int)((at.Y + p.height) / 16);
					DiagLog.Write($"[jump] predict land wx={PredictedLandWx} wy={PredictedLandWy} frame={tick}");
					return;
				}
				if (System.Math.Abs(step.Y - v.Y) > 0.01f) v.Y = 0f;
				if (System.Math.Abs(step.X - v.X) > 0.01f) v.X = 0f;
				tick++;
			}
			PredictedLandWx = PredictedLandWy = -1;
		}

		// 原地小跳每帧
		static void HopTick(Player p)
		{
			if (++_hopAge > HopGiveUp)
			{
				_on = false;
				DiagLog.Write($"[jump] 原地小跳 {HopGiveUp} 帧没落地,不跳了");
				return;
			}
			float cx = MidX(p);
			bool there = Reached(cx, LaunchSlackPx);
			if (_airborne)
			{
				KeepHolding(p);
				if (!there) Press(p, _sign);
				// 续跳帧用完、竖直速度回到 0 = 落地了,这一跳结束
				if (_holdLeft == 0 && p.velocity.Y == 0f) _on = false;
				return;
			}
			// 站稳了(或挂在绳上)才起跳
			bool footed = p.velocity.Y == 0f || p.pulley;
			if (!footed)
			{
				if (_hopAge > HopWaitGround) _on = false;
				return;
			}
			BeginHold(p);
			if (!there) Press(p, _sign);
			DiagLog.Write($"[jump] 原地小跳 cx={cx:0.#} 目标 {_aimAt:0.#} 往{(_sign > 0 ? "右" : "左")}");
		}

		// 助跑阶段:到起跳点、横速跑满才起跳
		static void RunUpTick(Player p)
		{
			float cx = MidX(p);
			float ahead = (_launchAt - cx) * _sign;   // 起跳点还在前方多远
			if (ahead > RunUpZone) { Press(p, _sign); return; }

			float fullSpeed = p.maxRunSpeed * _sign;
			bool atSpot = System.Math.Abs(cx - _launchAt) <= LaunchSlackPx;
			bool atSpeed = System.Math.Abs(p.velocity.X - fullSpeed) < SpeedSlack;
			if (!(atSpot && atSpeed))
			{
				// 往起跳点那边挪(冲过头了就往回)
				Press(p, cx < _launchAt ? 1 : -1);
				return;
			}

			float off = cx - _launchAt;
			if (_style == Style.Replay)
			{
				_airborne = true;
				_on = false;
				DiagLog.Write($"[jump] takeoff replay cx={cx:0.##} vx={p.velocity.X:0.##} launchX={_launchAt:0.##} diff={off:0.##}");
				return;
			}
			_airborne = true;
			_holdLeft = Player.jumpHeight + 2;
			PredictLanding(p, Player.jumpHeight);
			DiagLog.Write($"[jump] takeoff cx={cx:0.##} vx={p.velocity.X:0.##} launchX={_launchAt:0.##} diff={off:0.##}");
			p.controlJump = true;
		}

		public static void ApplyControls()
		{
			lock (Gate)
			{
				if (!_on) return;
				var p = Main.LocalPlayer;
				if (p is not { active: true }) return;
				if (_style == Style.Hop) { HopTick(p); return; }
				if (!_airborne) { RunUpTick(p); return; }
				// 空中:续跳帧按住跳键;离目标还远就继续按方向
				KeepHolding(p);
				if (!Reached(MidX(p), CoastBeforeAim)) Press(p, _sign);
			}
		}
	}
}
