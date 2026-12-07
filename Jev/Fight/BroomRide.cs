using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【女巫扫帚模式】(11-20 主播:"女巫扫帚模式,用女巫扫帚来狩猎、巡逻和寻路";又补"女巫扫帚、虾松露和宇宙车钥匙类的飞行坐骑","combat 也要适配")。
	// 扫帚(23)/UFO(7)/猪鲨坐骑(12)/海盗船(44)原版无限悬停(见 NavSnapshot.BroomStats)。这里管战斗和狩猎那两块:
	//   - 战斗:走位(Dodge)接管时身上有这类坐骑就骑上(FightTick),骑着一直不下;走位规划器按悬停物理推演(DodgePlanner._hoverRide)。
	//   - 狩猎/巡逻:目标附近找一个看得见怪、离它 D 格、身子放得下、从人到那儿直线不碰东西的空中点,骑着直接飞过去悬停(FlyTo/Drive);
	//     直线不通的交回寻路(寻路自己会骑扫帚巡航)。
	//   - 不打了、不飞了、也不狩猎:按下降到地面再下坐骑(只下我们自己骑上的)。
	// 移动键:飞/降落时拿 AxisLock(Move|Jump|Vertical),走位拿着的时候让给走位。/broom_mode 开关(NavSnapshot.UseBroom 总开关,combat/hunt 分开关)
	public static class BroomRide
	{
		public const string Owner = "broom";
		public static bool Combat = true;
		public static bool Hunt = true;
		static bool _ours;
		static uint _fightTick, _flyStart, _groundSince;
		static bool _flying, _arrived, _landing;
		static Vector2 _goal;
		static int _npc = -1, _lockMiss;
		static string _why = "";
		public static string Last = "idle";
		public static string LastFail = "";
		public static bool Flying => _flying;
		public static bool Arrived => _arrived;
		// 坐骑是我们骑上的、还骑着
		public static bool Holding => _ours && Main.LocalPlayer is { } p && p.active && p.mount.Active && NavSnapshot.IsBroomType(p.mount.Type);
		public static int StatFlights, StatFlyFails, StatFightMounts, StatLandings;
		const int FightKeepTicks = 120;   // 走位 2 秒没接管 = 这一仗打完了

		static bool NavBusy => Nav.Game.NavRunner.IsActive || RecedingNav.Active;
		static bool Riding(Player p) => p.mount.Active && NavSnapshot.IsBroomType(p.mount.Type);

		static bool Mount(Player p, string why)
		{
			if (Riding(p)) return true;
			if (p.mount.Active || p.grapCount > 0 || p.pulley || ShieldParry.Busy) return false;
			int t = NavSnapshot.BroomOf(p);
			if (t < 0 || !p.mount.CanMount(t, p)) return false;
			p.mount.SetMount(t, p);
			if (!Riding(p)) return false;
			_ours = true;
			DiagLog.Write($"[broom] 骑上{NavSnapshot.BroomName(t)}({why}) 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)})");
			return true;
		}

		// 走位这一帧在接管(Dodge.Tick 拿到移动键以后调):有扫帚就骑上,骑着打
		public static void FightTick(Player p)
		{
			_fightTick = Main.GameUpdateCount;
			if (!Combat || !NavSnapshot.UseBroom || Riding(p)) return;
			if (Mount(p, "走位接管,空中悬停打")) StatFightMounts++;
		}

		public static bool FightRecent => Main.GameUpdateCount - _fightTick < FightKeepTicks;

		// 狩猎/巡逻:骑着飞到 goal(人中心,像素)悬停。npc = 为哪只怪去的(-1 = 巡逻)
		public static bool FlyTo(Player p, Vector2 goal, int npc, string why)
		{
			if (!Hunt || NavSnapshot.BroomOf(p) < 0) return false;
			if (!_flying || Vector2.Distance(goal, _goal) > 48f) _flyStart = Main.GameUpdateCount;
			if (!_flying) StatFlights++;
			_goal = goal; _npc = npc; _why = why; _arrived = false; _landing = false; _lockMiss = 0;
			_flying = true;
			Last = $"flying to ({(int)(goal.X / 16)},{(int)(goal.Y / 16)}) {why}";
			return true;
		}

		public static void StopFly(string why)
		{
			if (!_flying) return;
			_flying = false; _arrived = false;
			AxisLock.Release(Owner);
			DiagLog.Write($"[broom] 停飞:{why}");
			Last = "hovering";
		}

		// 寻路骑着飞到了(NavRunner.MountFly):记成我们骑的,模式关掉时由这里降落
		public static void Adopt(Player p) { if (Riding(p)) _ours = true; }

		// 走位要接管:停飞、停降落、放移动键
		public static void Yield(string why)
		{
			if (_flying) StopFly(why);
			if (_landing) { _landing = false; AxisLock.Release(Owner); }
			AxisLock.Release(Owner);
		}

		static void Fail(string why)
		{
			StatFlyFails++;
			LastFail = why;
			DiagLog.Write($"[broom] 飞不过去:{why}({_why})");
			StopFly(why);
		}

		// SetControls 里每帧调(走位前面)。飞的时候驱动按键;不飞、不打、也不狩猎时把我们骑上的坐骑降落收起来
		public static void Drive(Player p)
		{
			if (p == null || !p.active || p.dead) { _flying = false; _ours = false; AxisLock.Release(Owner); return; }
			if (_ours && !Riding(p) && !_flying) _ours = false;
			if (_flying) { Fly(p); return; }
			// 飞行坐骑模式开着:一直骑着不下(主播 11-20:"启动飞行坐骑模式以后,就一直使用飞行坐骑")
			bool keep = NavSnapshot.UseBroom || FightRecent || HuntMode.On && Hunt;
			if (!Holding || keep) { if (_landing) { _landing = false; AxisLock.Release(Owner); } return; }
			// 降落:按下到落地(扫帚穿平台,落在实心地上)再下坐骑
			if (!AxisLock.Take(Owner, Ax.Move | Ax.Jump | Ax.Vertical, () => (_flying || _landing) && !NavBusy)) return;
			if (!_landing) { _landing = true; _groundSince = 0; DiagLog.Write($"[broom] 不打了,降落下坐骑 人({(int)(p.Center.X / 16)},{NavSnapshot.FeetRowOf(p)})"); }
			p.controlLeft = p.controlRight = p.controlJump = p.controlUp = false;
			bool lavaBelow = LavaBelow(p, 30);
			if (p.velocity.Y != 0f && !p.wet)
			{
				// 下面是岩浆:往旁边挪着降(没有地方就悬停不动,等别的任务接手)
				if (lavaBelow) { p.controlRight = true; return; }
				p.controlDown = true;
				return;
			}
			if (_groundSince == 0) _groundSince = Main.GameUpdateCount;
			if (Main.GameUpdateCount - _groundSince < 2) return;
			int mt = p.mount.Type;
			p.mount.Dismount(p);
			_ours = false; _landing = false;
			StatLandings++;
			AxisLock.Release(Owner);
			DiagLog.Write($"[broom] 落地,下{NavSnapshot.BroomName(mt)}");
			Last = "idle";
		}

		static void Fly(Player p)
		{
			if (!Hunt || NavSnapshot.BroomOf(p) < 0 && !Riding(p)) { StopFly("扫帚模式关了/没扫帚"); return; }
			if (NavBusy) { StopFly("寻路接管"); return; }
			if (!AxisLock.Take(Owner, Ax.Move | Ax.Jump | Ax.Vertical, () => (_flying || _landing) && !NavBusy))
			{
				// 走位/别的在管移动键:等它放手(走位只管贴身的怪)
				if (++_lockMiss > 600) Fail($"移动键一直被 {AxisLock.Held(Ax.Move)} 拿着");
				return;
			}
			_lockMiss = 0;
			if (p.grapCount > 0 || p.pulley) { Fail("挂着钩爪/绳子"); return; }
			if (!Riding(p))
			{
				if (!Mount(p, "狩猎飞过去")) { Fail("骑不上(头顶有东西?)"); return; }
				return;
			}
			_ours = true;
			uint t = Main.GameUpdateCount - _flyStart;
			Vector2 c = p.Center, d = _goal - c;
			float dist = d.Length();
			var s = NavSnapshot.BroomStats(p.mount.Type);
			if (t > 120 + (uint)(dist / 3f) + 240 && !_arrived) { Fail($"超时 {t} 帧还差 {dist / 16f:0} 格"); return; }
			// 每 10 帧看一眼前面:沿速度方向 20 帧内身子会撞(实心/岩浆/刺)就放弃,交回狩猎(它会改走寻路)
			if (t % 10 == 0 && !_arrived && p.velocity.Length() > 2f && PathBlocked(p, c, c + d * (System.MathF.Min(dist, 160f) / System.MathF.Max(1f, dist)), out string hit)) { Fail($"前面有挡 {hit}"); return; }
			if (!_arrived && dist < 20f && p.velocity.Length() < 1.2f)
			{
				_arrived = true;
				DiagLog.Write($"[broom] 到了 ({(int)(_goal.X / 16)},{(int)(_goal.Y / 16)}) {t} 帧({_why})");
				Last = $"hovering at ({(int)(_goal.X / 16)},{(int)(_goal.Y / 16)})";
			}
			// 横向:按刹车距离算想要的速度(反向按键每帧减 runSlowdown+加速,约 0.3)
			float vxWant = System.Math.Sign(d.X) * System.MathF.Min(s.Run, System.MathF.Sqrt(2f * 0.3f * System.MathF.Abs(d.X)) * 0.9f);
			p.controlLeft = p.controlRight = false;
			if (p.velocity.X < vxWant - 0.25f) p.controlRight = true;
			else if (p.velocity.X > vxWant + 0.25f) p.controlLeft = true;
			// 竖直:悬停坐骑上升/下降加速度就是坐骑加速(猪鲨 0.1),上限 8
			float a = s.Accel;
			float vyWant = System.Math.Sign(d.Y) * System.MathF.Min(8f, System.MathF.Sqrt(2f * a * System.MathF.Abs(d.Y)) * 0.85f);
			bool up = p.velocity.Y > vyWant + 0.08f, down = p.velocity.Y < vyWant - 0.08f;
			// 站在地上要往上:原版地上按"上"直接离地(velocity.Y==0 && CanHover && controlUp && releaseUp),按跳也起跳;一直按着不会再起,隔帧松一下
			if (up && p.velocity.Y == 0f && (t & 3) == 3) up = false;
			// 站在地上要往下:悬停坐骑站着按下不动,先点一帧跳离地
			if (down && p.velocity.Y == 0f) { up = (t & 7) == 0; down = !up; }
			p.controlJump = up;
			p.controlUp = up;
			p.controlDown = down;
		}

		static bool LavaBelow(Player p, int rows)
		{
			int x0 = (int)(p.position.X / 16f), x1 = (int)((p.position.X + p.width - 1) / 16f), y0 = (int)((p.position.Y + p.height) / 16f);
			for (int y = y0; y < y0 + rows; y++)
				for (int x = x0; x <= x1; x++)
				{
					if (!Predicates.InBounds(x, y)) return false;
					var tl = Main.tile[x, y];
					if (tl.LiquidAmount > 0 && tl.LiquidType == Terraria.ID.LiquidID.Lava) return true;
					if (Predicates.IsSolid(x, y)) return false;
				}
			return false;
		}

		// ---- 空中站位 ----
		static bool Bad(int x, int y, bool spot)
		{
			var cell = NavSnapshot.CellAt(x, y);
			if (cell.Has(NavCellFlags.Solid | NavCellFlags.Lava | NavCellFlags.Hazard | NavCellFlags.Unknown)) return true;
			return spot && cell.Has(NavCellFlags.Water);
		}

		// 身子(人中心 c,宽 w 高 h,外扩 pad 像素)碰不碰东西
		static bool BoxBad(Vector2 c, int w, int h, int pad, bool spot, out string hit)
		{
			hit = "";
			int x0 = (int)System.MathF.Floor((c.X - w / 2f - pad) / 16f), x1 = (int)System.MathF.Floor((c.X + w / 2f + pad - 1) / 16f);
			int y0 = (int)System.MathF.Floor((c.Y - h / 2f - pad) / 16f), y1 = (int)System.MathF.Floor((c.Y + h / 2f + pad - 1) / 16f);
			for (int y = y0; y <= y1; y++)
				for (int x = x0; x <= x1; x++)
					if (Bad(x, y, spot)) { hit = $"({x},{y})"; return true; }
			return false;
		}

		static bool PathBlocked(Player p, Vector2 from, Vector2 to, out string hit)
		{
			hit = "";
			float len = Vector2.Distance(from, to);
			int n = System.Math.Max(1, (int)(len / 8f));
			for (int i = 1; i <= n; i++)
				if (BoxBad(Vector2.Lerp(from, to, i / (float)n), p.width, p.height, 0, false, out hit)) return true;
			return false;
		}

		// 离怪多远悬停:手上是近战(不发射弹幕)贴近 3 格,其余 11 格
		static float StandoffPx(Player p)
		{
			var it = p.HeldItem;
			bool melee = it != null && !it.IsAir && it.CountsAsClass(Terraria.ModLoader.DamageClass.Melee) && it.shoot <= 0;
			return (melee ? 3f : 11f) * 16f;
		}

		// 怪附近的空中站位:离它 D、看得见它、身子放得下(外扩 1 格)、从人到那儿直线不碰东西。挑路最短的,人这一侧、偏上的优先
		public static bool AirSpot(Player p, NPC n, out Vector2 spot, out string why)
		{
			spot = default; why = "";
			if (NavSnapshot.BroomOf(p) < 0 && !Riding(p)) { why = "no_broom"; return false; }
			int boost = Riding(p) ? 0 : NavSnapshot.BroomStats(NavSnapshot.BroomOf(p)).Boost;
			int h = p.height + boost;
			float D = StandoffPx(p);
			Vector2 tc = n.Center, pc = p.Center;
			int side = pc.X < tc.X ? -1 : 1;
			float best = float.MaxValue; int tried = 0;
			foreach (float deg in new[] { 35f, 55f, 75f, 15f, 90f, 0f, -15f })
				foreach (float dmul in new[] { 1f, 0.7f, 1.4f })
					foreach (int sd in new[] { side, -side })
					{
						float r = deg * System.MathF.PI / 180f;
						var c = tc + new Vector2(sd * System.MathF.Cos(r), -System.MathF.Sin(r)) * D * dmul;
						tried++;
						if (BoxBad(c, p.width, h, 16, true, out _)) continue;
						if (!Collision.CanHitLine(c - new Vector2(4, 4), 8, 8, n.position, n.width, n.height)) continue;
						if (PathBlocked(p, pc, c, out _)) continue;
						float sc = Vector2.Distance(pc, c) + (sd == side ? 0f : 160f) + (deg < 15f ? 120f : 0f);
						if (sc < best) { best = sc; spot = c; }
					}
			if (best == float.MaxValue) { why = $"附近 {tried} 个空中点都不通(挡住/看不见/直线有挡)"; return false; }
			return true;
		}

		// 巡逻点(脚下那格)上方的空中点:离地 3 格悬停,直线能飞过去才算
		public static bool PatrolSpot(Player p, Point foot, out Vector2 spot)
		{
			spot = default;
			if (NavSnapshot.BroomOf(p) < 0 && !Riding(p)) return false;
			int h = p.height + (Riding(p) ? 0 : NavSnapshot.BroomStats(NavSnapshot.BroomOf(p)).Boost);
			foreach (int up in new[] { 3, 2, 5, 1 })
			{
				var c = new Vector2(foot.X * 16f + 16f, (foot.Y + 1 - up) * 16f - h / 2f);
				if (BoxBad(c, p.width, h, 4, true, out _)) continue;
				if (PathBlocked(p, p.Center, c, out _)) continue;
				spot = c;
				return true;
			}
			return false;
		}

		public static string Status()
		{
			var p = Main.LocalPlayer;
			int t = p != null && p.active ? NavSnapshot.BroomOf(p) : -1;
			string esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
			return $"{{\"on\":{(NavSnapshot.UseBroom ? "true" : "false")},\"combat\":{(Combat ? "true" : "false")},\"hunt\":{(Hunt ? "true" : "false")}"
				+ $",\"mount\":\"{esc(t >= 0 ? NavSnapshot.BroomName(t) : "")}\",\"mount_type\":{t},\"riding\":{(p != null && Riding(p) ? "true" : "false")}"
				+ $",\"flying\":{(_flying ? "true" : "false")},\"state\":\"{esc(Last)}\",\"last_fail\":\"{esc(LastFail)}\""
				+ $",\"flights\":{StatFlights},\"fly_fails\":{StatFlyFails},\"fight_mounts\":{StatFightMounts},\"landings\":{StatLandings}}}";
		}
	}
}
