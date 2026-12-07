using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【最后一道闸】:所有自动控制都写完之后、原版拿它去动人之前,检查这一帧会不会把人送进一次摔死的自由落体。
	// 规划器、各个执行器各有各的落差检查,可只要有一条路漏了,前面全白费:
	//   1030_020334/021259 挖脚下(digDown 落点按最浅的列算) → 已修
	//   1030_022159 MineCoordinator 往下挖时每帧按 Down"穿平台",人站在盖着 2086 竖井的平台上,一按就掉 48 格
	// 所以在出口拦,不管是谁按的:
	//   0. 挂在绳上按跳(当场松手)且下面落差 > SafeFallRows → 撤掉跳
	//   1. 站在平台上按 Down(穿过去)且下面落差 > SafeFallRows → 撤掉 Down
	//   2. 站着、往一侧走,下一帧身体就悬空且落差 > SafeFallRows → 撤掉这一侧的输入、横速清零
	// 免摔伤、按着跳(跳过坑是合法的)、手动模式都不管。自己核过落点的动作调 Trust 放行。
	//
	// 【必须挂 PostUpdateMiscEffects,挂 PreUpdateMovement 拦不住】。Player.Update(tML 2026.8)的顺序:
	//   IL_1010 SetControls 链(TerrariaBotMod 排在 AiTerra 后面) → IL_3140 这里 → IL_393a 挂绳按跳松手
	//   → IL_6107 加重力 → IL_7e44 controlDown 存进 fallThrough → IL_8232 PreUpdateMovement
	// 挂在 IL_8232 时规则 0、1 撤键已经晚了,站着的人 vy 也已经是重力值,规则 1、2 走不到判断(1030_054915 tick 2376)。
	// 这里排在所有 SetControls 之后,后台自动化绕开 IL_1010 时也一样经过
	public class FallGuard : ModPlayer
	{
		public static int Blocks { get; private set; }
		static int _logCooldown;
		static uint _trustTick = uint.MaxValue;

		// 调用方自己核过这次离地的落点:写键的同一 tick 调一次,这一 tick 不拦
		public static void Trust() => _trustTick = Main.GameUpdateCount;

		public override void PostUpdateMiscEffects()
		{
			RopeEntryTrace.BeforeGuard(Player);
			try { ApplyGuard(); }
			finally { RopeEntryTrace.AfterGuard(Player); }
		}

		private void ApplyGuard()
		{
			var p = Player;
			if (p != Main.LocalPlayer || !AgentNetwork.CanAutomate) return;
			if (_logCooldown > 0) _logCooldown--;
			WatchRopeUp(p);
			// 渔场平台下面是 17 行深水,没脚蹼上不来,躲怪按的下键也不许穿。摔不死的人下面的规则不管,所以放在前面
			if (p.controlDown && !p.dead && !Manual.On && FishFarm.Protects((int)(p.Center.X / 16f), (int)((p.position.Y + p.height) / 16f)))
			{
				p.controlDown = false;
				Note("撤掉 Down:脚下是渔场平台");
			}
			// 【钩爪也不许往渔场平台下面勾】(11-15 实测:躲怪 LeftMediumDownSmall + 甩钩爪,钩在平台下面,人被拽穿平台进了水池,
			// 水还没灌满,在水里跳不回平台,灌水的点击格也够不着,卡死)。挂上的钩头在脚下就全收回
			// 主播:"渔场要允许钩爪,不然掉下去了上不来了"——只拦往脚下勾的;人已经在水里(掉下去了)时一律不管,往上勾爬出来
			if (!p.dead && !p.wet && !Manual.On && FishFarm.Protects((int)(p.Center.X / 16f), (int)((p.position.Y + p.height) / 16f)))
			{
				float feetY = p.position.Y + p.height;
				for (int gi = 0; gi < p.grapCount; gi++)
				{
					int gp = p.grappling[gi];
					if (gp >= 0 && gp < Main.maxProjectiles && Main.projectile[gp].active && Main.projectile[gp].Center.Y > feetY + 8f)
					{
						p.RemoveAllGrapplingHooks();
						Note("收回钩爪:钩在渔场平台下面");
						break;
					}
				}
				for (int j = 0; j < Main.maxProjectiles; j++)
				{
					var hk = Main.projectile[j];
					if (hk.active && hk.owner == p.whoAmI && hk.aiStyle == 7 && hk.ai[0] == 0f && hk.velocity.Y > 0f && hk.Center.Y > feetY)
					{
						hk.Kill();
						Note("收回钩爪:往渔场平台下面飞");
					}
				}
			}
			BreakFall(p);
			HookBrake(p);
			// 有翅膀就当摔不疼(11-07 主播定),和免摔伤、羽落一样不拦
			if (p.dead || p.noFallDmg || global::AiTerra.PhysicsSimulator.FeatherFallOf(p) || PhysicsSimulator.WingTimeMaxOf(p) > 0f || Manual.On || _trustTick == Main.GameUpdateCount) return;
			// 有能用的二段跳/飞毯:深落差交给 BreakFall 在落地前破摔,规划器也按免摔规划,这里不拦(拦了人就卡在崖边)
			if (p.AnyExtraJumpUsable() || p.carpet && p.wingTime == 0f && (p.canCarpet || p.carpetTime > 0)) return;
			int feet = (int)((p.position.Y + p.height) / 16f) - 1;   // 脚所在的那一行
			int l = (int)(p.position.X / 16f), r = (int)((p.position.X + p.width - 1f) / 16f);

			// 0. 挂在绳上按跳 = 松手。下面是深井就不许(1030 第八轮:挂在 268 的绳上,导航一跳松了手)
			// 只认 pulley:跳着路过一根绳时身子也蹭着绳,这时撤跳,这一跳就断在井中间了
			if (p.controlJump && p.pulley)
			{
				int drop = BestDrop(l, r, feet + 1);
				if (drop > NavRules.SafeFallRows)
				{
					p.controlJump = false;
					Note($"撤掉跳:挂在绳上,松手会掉 {drop} 格 cols[{l}..{r}] row={feet}");
				}
			}

			// 已经在空中:这一帧拦不住了,也不是"迈出去"的那一刻。挂绳、吊钩时 vy 也是 0,但那不是站着
			if (p.velocity.Y != 0f || p.pulley || p.grappling[0] >= 0) return;

			// 1. 穿平台
			if (p.controlDown && StandingOnlyOnPlatforms(l, r, feet))
			{
				// 中心那一列正下方是绳:原版按中心列抓绳,穿下去就挂上了。井口铺了好几块平台时,身子另一列底下没绳,
				// 按最深那列算会把这个 Down 撤掉,人永远下不去
				int ccol = (int)(p.Center.X / 16f);
				int drop = ColumnDrop(ccol, feet + 2, throughPlatforms: true) == 0 && RopeAt(ccol, feet + 2)
					? 0 : WorstDrop(l, r, feet + 2, throughPlatforms: true) + 1;
				if (drop > NavRules.SafeFallRows && !HookBrakeCovers(p, l, feet, drop))
				{
					p.controlDown = false;
					Note($"撤掉 Down:脚下是平台,穿过去会掉 {drop} 格 cols[{l}..{r}] row={feet + 1}");
				}
			}

			// 2. 走下悬崖。按着跳不管
			if (p.controlJump) return;
			int dir = p.controlRight && !p.controlLeft ? 1 : p.controlLeft && !p.controlRight ? -1 : 0;
			// 【没按键、靠惯性滑出去也算】。1030 第九轮:Python 进了 ±1 框就停导航,人还跑着,松手后靠惯性
			// 滑过井口那一块平台掉进旁边那列,50 格。以前这里只看按键,dir=0 直接放行
			bool coasting = dir == 0 && System.Math.Abs(p.velocity.X) > 0.1f;
			if (coasting) dir = p.velocity.X > 0 ? 1 : -1;
			if (dir == 0) return;
			// 下一帧大致的位置:现速 + 一点加速,宁可早拦一帧
			float nx = p.position.X + p.velocity.X + dir * 2f;
			int nl = (int)(nx / 16f), nr = (int)((nx + p.width - 1f) / 16f);
			bool supported = false;
			for (int c = nl; c <= nr; c++)
				if (Floor(c, feet + 1)) { supported = true; break; }
			if (supported) return;
			// 悬空下落时人还带着横速,会飘进旁边更深的那列:按身体各列里【最深】的算(保守)
			int fall = WorstDrop(nl, nr, feet + 1, throughPlatforms: false);
			// 掉下去途中能甩钩刹车(HookBrake)的不拦,寻路就是按这个规划的长下落
			if (fall > NavRules.SafeFallRows && !HookBrakeCovers(p, nl, feet, fall))
			{
				if (dir > 0) p.controlRight = false; else p.controlLeft = false;
				if (p.velocity.X * dir > 0f) p.velocity.X = 0f;
				Note($"{(coasting ? "刹住惯性" : "撤掉" + (dir > 0 ? "右" : "左"))}:再走一步就悬空,会掉 {fall} 格 cols[{nl}..{nr}] row={feet + 1}");
			}
		}

		// 【二段跳/飞毯破摔】(11-14 主播:"这些物品在一定程度上我希望可以防止坠落伤害")。
		// 原版摔伤:落地时 (int)(position.Y/16) - fallStart > 25 + extraFall(gravDir=1)。竖直速度 ≤0 的帧摔落起点重置成当前行,
		// 飞毯生效的帧(CarpetMovement)也重置。所以往下掉、预计落地会摔伤时,离地 BreakRows 行以内按一下跳:
		// 有二段跳就二段跳(要新按下,上一帧按着就先松一帧);没有就飞毯(按着就生效,竖直速度抵成 ~0,下一帧不按接着落)。
		// 规划器按 NavProfile.FallBreaker 把这种人当免摔,深落差照走
		const int BreakRows = 6;
		static uint _breakLogTick;
		static void BreakFall(Player p)
		{
			if (p.dead || Manual.On || p.noFallDmg || global::AiTerra.PhysicsSimulator.FeatherFallOf(p) || PhysicsSimulator.WingTimeMaxOf(p) > 0f) return;
			// 骑疾旋鼬例外(11-23):它不挡二段跳(blockExtraJumps 没设),规划器按免摔排了长下落,这里要照样破摔
			if (p.velocity.Y <= 0f || p.pulley || p.grappling[0] >= 0 || p.wet || p.mount.Active && !Chillet.Riding(p)) return;
			bool extra = p.AnyExtraJumpUsable();
			bool carpet = p.carpet && (p.canCarpet || p.carpetTime > 0) && p.wingTime == 0f;
			if (!extra && !carpet) return;
			int feet = (int)((p.position.Y + p.height) / 16f) - 1;
			int l = (int)(p.position.X / 16f), r = (int)((p.position.X + p.width - 1f) / 16f);
			int drop = BestDrop(l, r, feet + 1);
			if (drop > BreakRows) return;
			int fallen = (int)(p.position.Y / 16f) + drop - p.fallStart;
			if (fallen < 25 + p.extraFall) return;   // 照这样落下去也摔不疼
			if (extra && !p.releaseJump) { p.controlJump = false; return; }   // 二段跳要新按下:先松一帧
			p.controlJump = true;
			if (Main.GameUpdateCount - _breakLogTick > 60)
			{
				_breakLogTick = Main.GameUpdateCount;
				DiagLog.Write($"[fallguard] 破摔:已掉 {(int)(p.position.Y / 16f) - p.fallStart} 行,离地 {drop} 行,按跳用{(extra ? "二段跳" : "飞毯")} ({(l + r) / 2},{feet})");
			}
		}

		// 【甩钩破摔】(11-22 主播:洞里/崖边/树顶下落超过 20 行时寻路宁可挖竖井或绕一大圈,"加")。
		// 原版挂上钩的那一帧摔落起点重置成当前行(GrappleMovement 里 fallStart = position.Y/16)。所以往下掉、照这样落地会摔伤、
		// 已经掉了 BrakeAfterRows 行以上时,朝钩爪射程内最近的能挂的格甩钩;挂上就按跳松开,接着往下掉,从这里重新算摔落。
		// 规划器那边(EdgeGen.FallAllowed)只在刹车点附近射程内真有能挂的格、刹车后剩下的落差不超过上限时才放行长下落。
		// 有二段跳/飞毯的交给上面的 BreakFall;失谐钩爪(会传送)不用
		public static bool HookBrakeOn = true;
		public const int BrakeAfterRows = 12;
		static bool _hookBraking;
		static uint _hookBrakeTick, _hookBrakeLogTick;
		// 正在甩钩刹车(钩头在飞或刚挂上):寻路开工时别把这个钩收掉(11-22 地牢 收回钩爪:开工时挂着 把它收了,人掉 53 格摔 226 血)
		public static bool HookBraking => _hookBraking && Main.GameUpdateCount - _hookBrakeTick <= 40;
		public static int HookBrakes;

		static void HookBrake(Player p)
		{
			if (!HookBrakeOn || p.dead || Manual.On || p.noFallDmg || global::AiTerra.PhysicsSimulator.FeatherFallOf(p) || PhysicsSimulator.WingTimeMaxOf(p) > 0f || p.mount.Active || p.wet || p.pulley)
			{ _hookBraking = false; return; }
			if (_hookBraking)
			{
				// 挂上了:按跳松开(要新按下:上一帧按着就先松一帧)
				if (p.grappling[0] >= 0) { p.controlJump = p.releaseJump; return; }
				if (Main.GameUpdateCount - _hookBrakeTick <= 25) return;   // 钩头还在飞
				_hookBraking = false;
			}
			if (p.velocity.Y <= 4f || p.grappling[0] >= 0 || p.AnyExtraJumpUsable()) return;
			if (p.carpet && (p.canCarpet || p.carpetTime > 0) && p.wingTime == 0f) return;
			int top = (int)(p.position.Y / 16f);
			if (top - p.fallStart < BrakeAfterRows) return;
			int feet = (int)((p.position.Y + p.height) / 16f) - 1;
			int l = (int)(p.position.X / 16f), r = (int)((p.position.X + p.width - 1f) / 16f);
			int drop = BestDrop(l, r, feet + 1);
			if (top + drop - p.fallStart < 25 + p.extraFall) return;   // 照这样落下去也摔不疼
			if (!HookTarget(p, p.Center.X, p.Center.Y, out float hx, out float hy)) return;
			Cursor.AimPx(hx, hy);
			p.controlHook = true;
			p.releaseHook = true;
			_hookBraking = true;
			_hookBrakeTick = Main.GameUpdateCount;
			HookBrakes++;
			if (Main.GameUpdateCount - _hookBrakeLogTick > 30)
			{
				_hookBrakeLogTick = Main.GameUpdateCount;
				DiagLog.Write($"[fallguard] 甩钩破摔:已掉 {top - p.fallStart} 行,离地 {drop} 行,钩 ({(int)(hx / 16)},{(int)(hy / 16)}) 人({(l + r) / 2},{feet})");
			}
		}

		// 能用来刹车的钩爪(钩爪栏或背包里第一个;失谐钩爪会传送不用)
		static bool BrakeHookRange(Player p, out float range)
		{
			range = 0f;
			int type = p.miscEquips[4].shoot;
			if (type <= 0 || !Main.projHook[type])
			{
				type = 0;
				for (int s = 0; s < 58 && type == 0; s++) { int c = p.inventory[s].shoot; if (c > 0 && Main.projHook[c]) type = c; }
			}
			if (type <= 0 || type == 935) return false;
			range = global::AiTerra.JevariaCombat.GameMovement.HookRange(p) * 0.85f;
			return range > 48f;
		}

		// 从 (cx,cy) 看,钩爪射程内最近的能挂的格(实心/平台;身体正下方 3 格内的不要:那是落地点,钩上去等于没刹)
		public static bool HookTarget(Player p, float cx, float cy, out float hx, out float hy)
		{
			hx = hy = 0f;
			if (!BrakeHookRange(p, out float range)) return false;
			int rc = (int)(range / 16f), c0 = (int)(cx / 16f), r0 = (int)(cy / 16f);
			float best = float.MaxValue;
			for (int dr = -rc; dr <= rc; dr++)
				for (int dc = -rc; dc <= rc; dc++)
				{
					int x = c0 + dc, y = r0 + dr;
					if (!Terraria.WorldGen.InWorld(x, y, 2)) continue;
					if (dr > 0 && dr <= 4 && System.Math.Abs(dc) <= 1) continue;
					var cell = global::AiTerra.Nav.Game.NavSnapshot.CellAt(x, y);
					if (!global::AiTerra.Nav.Core.GrappleSim.Latchable(cell)) continue;
					float tx = x * 16f + 8f, ty = y * 16f + 8f;
					float d = (tx - cx) * (tx - cx) + (ty - cy) * (ty - cy);
					if (d > range * range || d < 24f * 24f) continue;
					if (d < best) { best = d; hx = tx; hy = ty; }
				}
			return best < float.MaxValue;
		}

		// 规则 1/2 放行长下落用:从 (col 左列, feetRow) 往下掉 fall 行,掉到 BrakeAfterRows 行时射程内有能挂的格、刹车后剩下的不超过安全落差
		static bool HookBrakeCovers(Player p, int col, int feetRow, int fall)
		{
			if (!HookBrakeOn || fall - BrakeAfterRows - 2 > NavRules.SafeFallRows) return false;
			return HookTarget(p, col * 16f + p.width / 2f, (feetRow + BrakeAfterRows + 1) * 16f - p.height / 2f, out _, out _);
		}

		// /control 走路时人没速度就自动小跳,从静止起步的第一帧也算。小跳带着跳键,规则 2 不管,崖边一起步就跳下去了。
		// 小跳前问这里:落脚范围里有深坑就别跳,走到崖边自然归规则 2 拦
		public static bool HopIntoPit(Player p, int dir)
		{
			if (p.dead || p.noFallDmg || global::AiTerra.PhysicsSimulator.FeatherFallOf(p) || Manual.On || p.velocity.Y != 0f || p.pulley) return false;
			int feet = (int)((p.position.Y + p.height) / 16f) - 1;
			int col = (int)(p.Center.X / 16f);
			for (int k = 1; k <= HopCols; k++)
				if (ColumnDrop(col + dir * k, feet + 1, throughPlatforms: false) > NavRules.SafeFallRows) return true;
			return false;
		}
		const int HopCols = 4;

		// 【谁在绳上按了 Up】。1030_024639:RopeDown 滑到 292 收工后,人又顺着绳爬回了 243,
		// AiTerra 这边没有任何动作留下日志,憋气反射也没触发。这里在所有控制写完之后看:
		// 在绳上、Up 按着、而本该按 Up 的 RopeLadder 没在跑 → 把当时谁在跑全记下来
		static int _upLogCooldown;
		static void WatchRopeUp(Player p)
		{
			if (_upLogCooldown > 0) { _upLogCooldown--; return; }
			// 建刷怪场/战斗平台时 Arena 自己顺绳爬(爬到第几层、抓绳),也是本该按 Up 的
			if (!p.controlUp || RopeLadder.IsRunning || Arena.IsRunning) return;
			int cy = (int)((p.position.Y + p.height) / 16f) - 1;
			int l = (int)(p.position.X / 16f), r = (int)((p.position.X + p.width - 1f) / 16f);
			bool onRope = false;
			for (int dy = -2; dy <= 1 && !onRope; dy++)
				for (int c = l; c <= r; c++)
					if (InBounds(c, cy + dy) && Main.tile[c, cy + dy].HasTile && Main.tileRope[Main.tile[c, cy + dy].TileType]) { onRope = true; break; }
			if (!onRope) return;
			_upLogCooldown = 60;
			DiagLog.Write($"[upwatch] 在绳上按着 Up ({(int)(p.Center.X / 16f)},{cy}) vy={p.velocity.Y:0.##} jump={p.controlJump} "
				+ $"ropedown={RopeDown.IsRunning} recede={RecedingNav.Active} mine={MineCoordinator.IsActive} "
				+ $"skill={SkillExecutor.IsActive} fight={Dodge.InFight} skyroad={SkyRoad.IsRunning} "
				+ $"http_ctl={(HttpServerSystem.PendingControl != null)} (都 false = TerrariaBotMod 那边按的:input 通道或憋气反射)");
		}

		static void Note(string msg)
		{
			Blocks++;
			if (_logCooldown > 0) return;
			_logCooldown = 60;
			DiagLog.Write($"[fallguard] {msg}");
		}

		static bool RopeAt(int c, int y) => InBounds(c, y) && Main.tile[c, y].HasTile && Main.tileRope[Main.tile[c, y].TileType];

		static bool StandingOnlyOnPlatforms(int l, int r, int feet)
		{
			bool anyPlat = false;
			for (int c = l; c <= r; c++)
			{
				if (!InBounds(c, feet + 1)) continue;
				var t = Main.tile[c, feet + 1];
				if (!t.HasTile) continue;
				if (TileID.Sets.Platforms[t.TileType]) anyPlat = true;
				else if (Main.tileSolid[t.TileType]) return false;   // 有实地托着,穿不下去
			}
			return anyPlat;
		}

		// 从 fromRow 往下,body 各列各自掉到哪;取最深的(保守:身子可能滑进最深那列)
		static int WorstDrop(int l, int r, int fromRow, bool throughPlatforms)
		{
			int worst = 0;
			for (int c = l; c <= r; c++)
			{
				int d = ColumnDrop(c, fromRow, throughPlatforms);
				if (d > worst) worst = d;
			}
			return worst;
		}

		// 身体悬空后,最先碰到地的那列托住人:取最浅的
		static int BestDrop(int l, int r, int fromRow)
		{
			int best = int.MaxValue;
			for (int c = l; c <= r; c++)
			{
				int d = ColumnDrop(c, fromRow, throughPlatforms: false);
				if (d < best) best = d;
			}
			return best == int.MaxValue ? 0 : best;
		}

		const int Probe = 80;
		static int ColumnDrop(int c, int fromRow, bool throughPlatforms)
		{
			for (int k = 0; k <= Probe; k++)
			{
				int y = fromRow + k;
				if (!InBounds(c, y)) return Probe;
				var t = Main.tile[c, y];
				if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Water) return k;   // 掉进水里不摔伤
				if (!t.HasTile) continue;
				// 穿平台时正下方有绳:按着 Down 落到绳上就是抓住往下爬(RopeDown 从井口平台下挂绳就是这么下去的),不是掉
				if (throughPlatforms && Main.tileRope[t.TileType]) return k;
				if (TileID.Sets.Platforms[t.TileType]) { if (!throughPlatforms) return k; continue; }
				if (Main.tileSolid[t.TileType]) return k;
			}
			return Probe;
		}

		static bool Floor(int c, int y)
		{
			if (!InBounds(c, y)) return false;
			var t = Main.tile[c, y];
			return t.HasTile && (Main.tileSolid[t.TileType] || TileID.Sets.Platforms[t.TileType] || Main.tileSolidTop[t.TileType]);
		}

		static bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;
	}
}
