using System;
using System.Globalization;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 站定:让身体中心停在目标位置上、完全停住,不冲过头(窄平台上冲过头就掉下去了)。
	//
	// 刹车距离用原版自己的摩擦算:地上松开方向键时 velocity.X 每帧减 runSlowdown(线性),
	// 滑行距离就是等差数列和 ≈ v²/(2·runSlowdown)。runSlowdown 是玩家身上的活字段,鞋子、翅膀、蜂蜜都已算进去,
	// 所以换什么装备都不会过时(写死一个距离就会)。
	//
	// 每帧拿"剩下的距离"和"现在松手能滑多远"比:滑不到就继续推;滑得到就松手,明显会冲过头就反向踩刹车。
	// 中心进容差、几乎停住、脚在地上,连续几帧,才算站定。
	public static class SettleAt
	{
		// 【按列站定比半格严】:容差半格(8px)时人停在列边上也算到,而调用方都拿 PillarCol 验收,
		// 算出来还是隔壁列 → "站上去→判掉了→再归位"死循环(1104 地狱桥起点 (2564,1646) 对 2563)。
		// 4px 以内中心一定落在目标列,两边说法一致
		const float ColumnSlack = 4f;
		const int GiveUpFrames = 300;
		const int CalmFramesNeeded = 5;

		public static string Reason = "";

		static bool _on;
		static int _col;
		static float _goalX;          // 目标:身体中心的世界 x
		static float _slack = 8f;
		static int _age, _calm;

		public static string Outcome = "idle";   // idle running done timeout stopped
		public static bool IsRunning => _on;
		public const float VxDead = 0.05f;   // |vx| 低于这个算停住(到达判定全项目共用这一份)

		public static bool Start(int col, out string why)
		{
			float middle = (col + 0.5f) * 16f;   // 这一列正中的像素
			return StartPx(col, middle, ColumnSlack, out why);
		}

		// 站定到【恰好占 leftCol..rightCol 这几列】。像素零容差做不到:落点靠摩擦滑行,是亚像素,永远等不到相等。
		// 占哪几列是整数条件:算出碰撞箱左缘的合法区间,瞄区间中点,容差取半宽,列上就是零容差
		public static bool StartSpan(int leftCol, int rightCol, out string why)
		{
			var me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;
			float bodyW = me.width;
			// 左缘 L 落在 leftCol 那格里,右缘 L+w-1 落在 rightCol 那格里,两个区间取交
			float minL = MathF.Max(leftCol * 16f, rightCol * 16f - bodyW + 1f);
			float maxL = MathF.Min(leftCol * 16f + 15f, rightCol * 16f + 16f - bodyW);
			if (maxL < minL)
			{
				why = $"span_impossible {leftCol}..{rightCol} w={bodyW}";
				return false;
			}
			float half = (maxL - minL) / 2f;
			float centre = minL + half + bodyW / 2f;
			return StartPx(leftCol, centre, half + 0.4f, out why);
		}

		// 精确停位:身体中心停到 centerPx(容差 tol)。柱子落哪列看身体中心;半格容差下人可能跨 {col-1,col}
		// 也可能跨 {col,col+1},头顶哪列有方块就撞哪列,所以要精确时由调用方给像素
		public static bool StartPx(int col, float centerPx, float tol, out string why)
		{
			var me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;
			(_col, _goalX, _slack) = (col, centerPx, tol);
			_age = _calm = 0;
			_on = true;
			(Outcome, Reason) = ("running", "");
			DiagLog.Write($"[settle] 开始 目标列={col} 出发列={ActExecutor.OriginCx(me)}");
			return true;
		}

		public static void Stop()
		{
			_on = false;
			Outcome = Outcome == "running" ? "stopped" : Outcome;
		}

		static void Quit(string outcome)
		{
			Outcome = outcome;
			_on = false;
		}

		public static void Tick()
		{
			if (!_on) return;
			var me = Main.LocalPlayer;
			if (me is not { active: true })
			{
				Reason = "no_player";
				Quit("timeout");
				return;
			}
			_age++;
			if (_age > GiveUpFrames) { Quit("timeout"); return; }

			float speed = me.velocity.X;
			float gap = _goalX - (me.position.X + me.width / 2f);   // 还差多远,>0 目标在右

			bool stopped = MathF.Abs(speed) <= VxDead && me.velocity.Y == 0f;
			if (stopped && MathF.Abs(gap) <= _slack)
			{
				_calm++;
				if (_calm < CalmFramesNeeded) return;
				Quit("done");
				DiagLog.Write($"[settle] 站定在列 {_col},用了 {_age} 帧");
				return;
			}
			_calm = 0;

			// 现在松手顺着当前运动方向还能滑多远(每帧现读 runSlowdown)
			float decel = MathF.Max(me.runSlowdown, 0.01f);
			float coast = MathF.Sign(speed) * (speed * speed / (2f * decel));
			bool coastArrives = MathF.Sign(coast) == MathF.Sign(gap) && MathF.Abs(coast) >= MathF.Abs(gap);
			if (!coastArrives)
			{
				// 惯性不够,朝目标推
				me.controlRight |= gap > 0f;
				me.controlLeft |= !(gap > 0f);
				return;
			}
			// 惯性够了:超出容差的冲过头就逆着运动踩刹车,否则什么都不按,让摩擦停下
			if (MathF.Abs(coast) - MathF.Abs(gap) <= _slack) return;
			me.controlLeft |= speed > 0f;
			me.controlRight |= speed < 0f;
		}

		public static string StatusJson()
		{
			var me = Main.LocalPlayer;
			string run = _on ? "true" : "false";
			string head = $"{{\"outcome\":\"{Outcome}\",\"running\":{run},\"col\":{_col},\"reason\":\"{Reason}\"";
			if (me is null) return head + "}";
			string ground = me.velocity.Y == 0f ? "true" : "false";
			string vel = me.velocity.X.ToString("0.###", CultureInfo.InvariantCulture);
			return head + $",\"origin\":[{ActExecutor.OriginCx(me)},{ActExecutor.OriginCy(me)}],\"on_ground\":{ground},\"vel_x\":{vel}}}";
		}
	}
}
