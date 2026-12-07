using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【碰到岩浆就撂下手里的活、往回撤】(11-24 联机第九天克文 1:地狱挖狱石 /mine_item 174、摘火焰花 /mine_item 318、
	// /bridge 被怪撞下桥,三处都是人泡在岩浆里 hurt 每下 43、任务还在 Swing/Walk,七八下死掉)。
	// 原因:生存反射(SurvivalReflex)会跳、往脚下垫方块,可垫方块要拿 Ax.Use|Ax.Move,挖矿挥镐时手被 harvest 锁着,
	// 反射一直"等 harvest 放开控制权";挖矿自己又不知道人在岩浆里,接着挥。
	// 这里:不免疫(黑曜石皮剩不到 3 秒、没有熔岩靴)、碰撞箱碰到岩浆连着 BailTicks 帧,而且手上有活
	// (挖矿/采集、铺桥、平整地面、单挖一格、举着工具) —— 把这些活全停掉(结果写 failed + lava:…),
	// 锁放开以后反射就能跳/垫;人一离开岩浆,寻路走回最近记下的安全落脚点(LastSafe)。
	// 直通车不在这里管:挂在绳上的逃法是顺绳往上爬,RopeDown 自己处理(SurvivalReflex 也不在绳上跳)
	public static class LavaBail
	{
		const int BailTicks = 3;              // 连着碰到这么多帧才算(一帧的溅射不算)
		const int RetreatWaitTicks = 4 * 60;  // 停活以后最多等这么久人离开岩浆再走回去
		const int RetreatMaxTiles = 80;       // 安全点比这远就不回(多半是传送过),交给反射+调用方
		const int SafeStaleTicks = 60 * 60;   // 安全点一分钟没更新就不信它了

		static int _touch, _retreatWait;
		static (int x, int y) _safe;
		static uint _safeAt;
		public static string Last = "";       // 最近一次撂活的说明,/state 和任务回包可以带上

		// 不免疫、而且碰着岩浆
		public static bool InLava(Player p) =>
			p != null && !p.dead && LavaWade.ImmuneTicks < LavaWade.ReflexTicks && (p.lavaWet || LavaWade.Touches(p));

		// 不免疫时这一格挖开/站过去危险:格子本身、上面三行、左右各一列里有岩浆(挖开就流进来,站位也在这一圈里)。
		// 免疫够一趟(PlanTicks)就不拦
		public static bool Exposed(Player p, int x, int y)
		{
			if (p == null || LavaWade.ImmuneTicks >= LavaWade.PlanTicks) return false;
			for (int dx = -1; dx <= 1; dx++)
				for (int dy = -3; dy <= 1; dy++)
				{
					int ax = x + dx, ay = y + dy;
					if (!Predicates.InBounds(ax, ay)) continue;
					var t = Main.tile[ax, ay];
					if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) return true;
				}
			return false;
		}

		static bool JobRunning() =>
			Harvest.IsRunning || BridgeBuilder.IsRunning || Excavate.IsRunning
			|| MineCoordinator.Outcome == "running" || ItemUseCoordinator.IsActive && ItemUseCoordinator.FromAgent;

		public static void Tick()
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead || Main.gameMenu) { _touch = 0; _retreatWait = 0; return; }
			bool lava = InLava(p);
			if (!lava) RecordSafe(p);

			if (_retreatWait > 0)
			{
				_retreatWait--;
				if (!lava && p.velocity.Y == 0f) { Retreat(p); _retreatWait = 0; }
				else if (_retreatWait == 0) DiagLog.Write("[lava-bail] 等了 4 秒人还在岩浆里/空中,不走回去了,交给生存反射");
			}

			// 直通车挂绳上:RopeDown 自己往上爬
			if (!lava || RopeDown.ManagesBreath()) { _touch = 0; return; }
			if (++_touch < BailTicks || !JobRunning()) return;
			_touch = 0;
			Bail(p);
		}

		static void Bail(Player p)
		{
			string what = Harvest.IsRunning ? "挖矿/采集" : BridgeBuilder.IsRunning ? "铺桥"
				: Excavate.IsRunning ? "平整地面" : MineCoordinator.Outcome == "running" ? "挖格" : "挥工具";
			int cx = (int)(p.Center.X / 16f), fy = (int)((p.position.Y + p.height - 1f) / 16f);
			string why = $"lava:人在 ({cx},{fy}) 碰到岩浆、没有岩浆免疫({LavaWade.Describe()}),{what}中止并撤离。"
				+ "去地狱/岩浆边干活先喝黑曜石皮药水(火焰花+水叶草+黑曜石+瓶装水)";
			Last = why;
			DiagLog.Write($"[lava-bail] {why} 血{p.statLife}/{p.statLifeMax2}");
			if (Harvest.IsRunning) Harvest.StopFor("failed", why);
			if (BridgeBuilder.IsRunning) { BridgeBuilder.Stop(); BridgeBuilder.Outcome = "failed"; BridgeBuilder.Reason = why; }
			if (Excavate.IsRunning) { Excavate.Stop(); Excavate.Outcome = "failed"; Excavate.Reason = why; }
			if (MineCoordinator.Outcome == "running") { MineCoordinator.Stop(); MineCoordinator.Outcome = "failed"; MineCoordinator.Reason = why; }
			if (ItemUseCoordinator.IsActive && ItemUseCoordinator.FromAgent) ItemUseCoordinator.Stop();
			// 实测(11-24 测试档):挖矿收工了,寻路(nav2)还攥着移动/跳的锁,垫脚的反射"等 nav2 放开控制权"3 秒,人沉进岩浆海 18 行。
			// 不免疫时寻路本来就不会走岩浆,这趟一起停掉,把身子交给生存反射
			if (RecedingNav.Active) RecedingNav.Stop();
			if (Nav.Game.NavRunner.Busy) Nav.Game.NavRunner.Cancel();
			p.controlUseItem = false;
			HttpServerSystem.PushEvent("survival", "{\"kind\":\"lava_bail\",\"hp\":" + p.statLife + ",\"max_hp\":" + p.statLifeMax2
				+ ",\"detail\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}");
			_retreatWait = RetreatWaitTicks;
		}

		static void Retreat(Player p)
		{
			int cx = (int)(p.Center.X / 16f), fy = (int)((p.position.Y + p.height - 1f) / 16f);
			if (_safeAt == 0 || Main.GameUpdateCount - _safeAt > SafeStaleTicks) { DiagLog.Write("[lava-bail] 出了岩浆,没有新近的安全点,原地不动"); return; }
			int d = System.Math.Abs(_safe.x - cx) + System.Math.Abs(_safe.y - fy);
			if (d <= 1) return;
			if (d > RetreatMaxTiles) { DiagLog.Write($"[lava-bail] 安全点 ({_safe.x},{_safe.y}) 离人 {d} 格太远,不走回去"); return; }
			if (RecedingNav.Active || Nav.Game.NavRunner.Busy) return;   // 调用方已经在让人走了
			int id = Nav.Game.NavRunner.Go(_safe.x, _safe.y);
			DiagLog.Write($"[lava-bail] 出了岩浆,走回最近的安全落脚点 ({_safe.x},{_safe.y}) nav#{id}");
		}

		// 【掉进岩浆海:甩钩往上拽】(11-24 实测:测试档把人放进西边地狱的岩浆海(276,1675),挖矿 3 帧内撂下了,可脚下 20 多行都是岩浆、
		// 四邻没有能依附的格,反射垫不了方块,跳也浮不起来,沉到海底 1699 才垫上,血掉光。克文 1 的"被怪撞下桥掉进岩浆"就是这种)。
		// 不免疫、泡在岩浆里、没挂在绳上、钩爪没挂着:每 12 帧往头顶(人顶上一行以上)射程内最近的能挂的格甩一钩,挂上就被拽出岩浆。
		// 按键要在 PostUpdateMiscEffects 里按才算数(和 FallGuard 甩钩刹车同一个时机),见 LavaBailPlayer
		static uint _hookTick;
		public static int Hooks;
		internal static void HookUp(Player p)
		{
			if (!InLava(p) || RopeDown.ManagesBreath() || p.pulley) return;
			// 实测:寻路让人骑着疾旋鼬,连人带坐骑掉进岩浆,一直骑着(钩不出、垫不了)直到沉底才"下疾旋鼬"。泡在岩浆里先下坐骑
			if (p.mount.Active)
			{
				DiagLog.Write($"[lava-bail] 泡在岩浆里还骑着坐骑(mount {p.mount.Type}),先下来再甩钩");
				p.mount.Dismount(p);
				return;
			}
			if (p.grappling[0] >= 0) { p.controlJump = false; return; }   // 挂上了:别按跳(按跳会松钩)
			if (Main.GameUpdateCount - _hookTick < 12) return;
			int type = p.miscEquips[4].shoot;
			if (type <= 0 || !Main.projHook[type])
			{
				type = 0;
				for (int s = 0; s < 58 && type == 0; s++) { int c = p.inventory[s].shoot; if (c > 0 && Main.projHook[c]) type = c; }
			}
			if (type <= 0 || type == 935) return;   // 没钩爪 / 失谐钩爪会传送,不用
			float range = global::AiTerra.JevariaCombat.GameMovement.HookRange(p) * 0.85f;
			if (range < 48f) return;
			int rc = (int)(range / 16f), c0 = (int)(p.Center.X / 16f), top = (int)(p.position.Y / 16f);
			float best = float.MaxValue, hx = 0f, hy = 0f;
			for (int y = top - 1; y >= top - rc; y--)
				for (int dc = -rc; dc <= rc; dc++)
				{
					int x = c0 + dc;
					if (!WorldGen.InWorld(x, y, 2)) continue;
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) continue;
					// 原版钩爪(AI_007)挂得住的:有块、没被促动、实心或平台顶。头顶常常就是木平台桥(GrappleSim.Latchable 实测不认,一钩都没甩)
					if (!t.HasUnactuatedTile || !(Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType])) continue;
					float tx = x * 16f + 8f, ty = y * 16f + 8f;
					float d = (tx - p.Center.X) * (tx - p.Center.X) + (ty - p.Center.Y) * (ty - p.Center.Y) * 0.6f;   // 偏好正上方
					// 12-05:能上去的格优先 —— 平台(从下面穿上去)或者上面两行空着(拉过去能爬上顶面)。
					// 实心天花板底面只是"挂着出了岩浆",寻路一开工收钩人又掉回去(井底实心桥下面就是这样来回)
					bool climbable = (Main.tileSolidTop[t.TileType] && !Main.tileSolid[t.TileType])
						|| (!Predicates.IsGround(x, y - 1) && !Predicates.IsGround(x, y - 2));
					if (!climbable) d *= 4f;
					if ((tx - p.Center.X) * (tx - p.Center.X) + (ty - p.Center.Y) * (ty - p.Center.Y) > range * range) continue;
					if (d < best) { best = d; hx = tx; hy = ty; }
				}
			if (best == float.MaxValue) return;
			_hookTick = Main.GameUpdateCount;
			Cursor.AimPx(hx, hy);
			p.controlHook = true;
			p.releaseHook = true;
			Hooks++;
			DiagLog.Write($"[lava-bail] 泡在岩浆里,往头顶 ({(int)(hx / 16)},{(int)(hy / 16)}) 甩钩往上拽 人({c0},{top})");
		}

		// 站在地上、身边一圈(左右 2 列、上下 3 行)没有岩浆:记成安全点。每 10 帧记一次
		static void RecordSafe(Player p)
		{
			if (Main.GameUpdateCount % 10 != 0 || p.velocity.Y != 0f || p.wet || p.grappling[0] >= 0 || p.pulley) return;
			int cx = (int)(p.Center.X / 16f), fy = (int)((p.position.Y + p.height - 1f) / 16f);
			for (int dx = -2; dx <= 2; dx++)
				for (int dy = -3; dy <= 2; dy++)
				{
					int ax = cx + dx, ay = fy + dy;
					if (!Predicates.InBounds(ax, ay)) return;
					var t = Main.tile[ax, ay];
					if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) return;
				}
			_safe = (cx, fy);
			_safeAt = Main.GameUpdateCount;
		}
	}
}

namespace AiTerra
{
	public sealed class LavaBailPlayer : Terraria.ModLoader.ModPlayer
	{
		public override void PostUpdateMiscEffects()
		{
			// 真人窗口(Nek)不接管:掉进岩浆时自动下坐骑、甩钩都不做(12-02 主播:真人不要被 AI 限制)
			if (Player.whoAmI == Main.myPlayer && !Player.dead && !Manual.On && AgentNetwork.CanAutomate) LavaBail.HookUp(Player);
		}
	}
}
