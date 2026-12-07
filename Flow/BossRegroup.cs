using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【boss 都跑去队友那边了就传过去】(11-13 联机打双子,主播:"法师卡住了")。双子两只都追着大肥鱼跑到 233 格外,
	// 法师这边画面里一只 boss 都没有:开火被画面上限挡着(Combat.InView),走位的"出了画面往 boss 靠"一小步一小步走,
	// 超出走位关注范围(Dodge.CareCells 200 格)后走位以为打完了,人就站在家门口不动。
	// 这里:联机、自动战斗开着、场上有 boss、自己画面框里(boss 放宽框)一只 boss 都没有,连续 NoBossTicks 帧,
	// 有活着的同队队友画面框里有 boss → 传到它身边(TeleportToMate:原版队内传送,「更好的体验」无条件不扣药;没有就要虫洞药水)。
	// 两次之间至少 CooldownTicks。/combat 关着、手动模式、死了都不传
	public class BossRegroup : ModSystem
	{
		public static bool Enabled = true;
		const int NoBossTicks = 300, CooldownTicks = 1200;
		// 出 boss 立刻支援(11-19,见 PostUpdatePlayers);/combat_tune 没接,要关就 BossRegroup.FreshSupport = false
		public static bool FreshSupport = true;
		const int FreshWindowTicks = 600, FreshTicks = 45;
		static bool _hadBoss;
		static uint _freshUntil;

		// 【队友倒了先保命】(11-19 主播:"一个人倒了以后,另一个人照样硬扛,经常接着也倒")。联机、boss 在场(150 格内)、同队队友死着:
		// 走位把"太近"线放远一半(Dodge keepMin ×1.5,风筝着打)、自动喝药线提到六成血(SurvivalReflex.HealLine),等队友复活传回来再一起打
		public static bool MateDown(Player p)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient || p == null || p.team == 0) return false;
			bool down = false;
			foreach (var m in Main.player)
				if (m != null && m.active && m.whoAmI != p.whoAmI && m.team == p.team && m.dead) { down = true; break; }
			if (!down || !FightBreak.BossInPlay(p)) { _downNoted = false; return false; }
			if (!_downNoted) { _downNoted = true; DiagLog.Write("[regroup] 队友倒了,boss 还在:保命模式(拉远距离风筝、六成血就喝药),等队友复活回来"); EventBus.Emit("teammate_down_survival", "{}"); }
			return true;
		}
		static bool _downNoted;
		const int WofSafeEdge = 40;
		static int WofOut()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == NPCID.WallofFlesh) return i;
			return -1;
		}
		static int _noBoss;
		static uint _lastTp;

		public override void PostUpdatePlayers()
		{
			// 12-02 主播:真人窗口(Nek)不传送、不自动开场地框——12-01 晚 Nek 被传到克/鱼身边 13 次。开了 /god 也不传(/god 只借走位+攻击)
			if (Main.dedServ || Main.netMode != NetmodeID.MultiplayerClient || !Enabled || !AgentNetwork.CanAutomate) { _noBoss = 0; return; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead || Manual.On || !Combat.Enabled) { _noBoss = 0; return; }
			// 【回城找护士期间、刚回城那一阵不传】(11-17 鱼:"刚要传去护士身边就被拽回 boss 旁边",一晚上好多次)
			if (NurseRetreat.HoldRegroup(p) || Recall.IsRunning) { _noBoss = 0; _outOfReach = 0; _outside = 0; return; }
			// 【往开阔处拉教徒的这段不传】(11-28 G4,Jev/Fight/CultistPull.cs):撤的路上和刚到那 10 秒,别又被传回洞里的队友身边
			if (CultistPull.HoldRegroup) { _noBoss = 0; _outOfReach = 0; _outside = 0; return; }
			// 【肉山在场、我站在肉山平台上:不传】(12-03 直播第五把:克在主播东边 240 格等着,肉山一出来"出 boss 立刻支援"
			// 把克传到召唤的主播身边——正贴着肉山,2 秒后边距 -1,24 秒团灭)。平台上的人由 WofFight 自己按边距退着打
			if (WofOut() >= 0 && WofArena.OnPlatform(p)) { _noBoss = 0; _outOfReach = 0; _outside = 0; _hadBoss = true; _freshUntil = 0; return; }
			bool anyBoss = false, mine = false, aggro = false;
			NPC nearest = null; float nearestD = float.MaxValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || !Combat.BossTarget(n)) continue;
				anyBoss = true;
				if (Combat.InView(p, n)) mine = true;
				if (n.target == p.whoAmI || Dodge.BossTargetsMe(p, n)) aggro = true;
				float d = Microsoft.Xna.Framework.Vector2.Distance(p.Center, n.Center);
				if (d < nearestD) { nearestD = d; nearest = n; }
			}
			if (!anyBoss) { _noBoss = 0; _outOfReach = 0; _outside = 0; _hadBoss = false; return; }
			// 【出 boss 立刻支援】(11-19 主播:"出 boss 时能及时支援";鱼开宝箱怪时克还在路上)。场上从没有 boss 变成有 boss 的头 FreshWindowTicks 帧里,
			// 画面里没 boss、boss 在队友那边:等 FreshTicks(0.75 秒)就传,不等平时的 5 秒;手上在挖矿/建造这类活先停掉(战斗、走位不停)。
			// 撒旦军队(Betsy)、找护士、回城期间不管
			if (!_hadBoss) { _hadBoss = true; _freshUntil = Main.GameUpdateCount + FreshWindowTicks; AutoSite(p); }
			bool fresh = Main.GameUpdateCount < _freshUntil && !Dd2Defense.IsRunning && FreshSupport;
			// 【在场地外、boss 盯着我 → 传回场地里的队友身边】(11-17 主播:"在平台外并且有 boss 仇恨的角色,需要传送回平台内的另一角色,
			// 可以保证人物不掉出平台太多")。只在开着场地(/arena_go 过)时管
			if (aggro && nearest != null && BossNearSite(nearest) && TryBackToArena(p)) return;
			// 【没仇恨、打不着也传】(11-14 联机双子:主播"打 boss 时没仇恨的角色太被动")。双子 245 秒里法师四分之一时间离 boss 76 格开外,
			// 走位的"射程外往 boss 靠"只是小步走,追不上飞的 boss。boss 不盯我、最近的 boss 连着 OutOfReachTicks 帧在我最远射程外、
			// 队友就在那只 boss 射程里:传到队友身边(和下面同一个冷却)
			if (mine && !aggro && nearest != null && TryOutOfReach(p, nearest, nearestD)) return;
			if (mine) { _noBoss = 0; return; }
			if (++_noBoss < (fresh ? FreshTicks : NoBossTicks) || !fresh && Main.GameUpdateCount - _lastTp < CooldownTicks) return;
			// 画面框里有 boss 的队友,挑离 boss 最近的那个
			Player best = null; float bestD = float.MaxValue;
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.dead || m.whoAmI == p.whoAmI || p.team == 0 || m.team != p.team) continue;
				for (int i = 0; i < Main.maxNPCs; i++)
				{
					var n = Main.npc[i];
					if (n == null || !n.active || n.friendly || !Combat.BossTarget(n) || !Combat.InView(m, n)) continue;
					// 11-24 克文第 5 条 B:"只往场地里传"只在这只 boss 就在场地附近打时才算。
					// 史莱姆王(史莱姆雨)在最西边追着主播打,离战斗平台2(打骷髅王时开的,还开着)3000 格:
					// 日志一直是"Nek 在场地外,不传过去",没人过去
					// 主播 11-24 补充("最大的问题就是角色会自动传送到拥有 boss 仇恨的人那边"):我自己守在场地上时也不往场地外传,
					// 留在平台等 boss 过来(骷髅王那场 AI 一出 boss 就被传进地牢,主播只能自己下去召、再把 boss 引上来)
					if (OutsideArena(m) && (BossNearSite(n) || Dodge.InSiteRect(p, 10f))) { NoteOutside(m); continue; }
					if (EnragesAt(n, m)) { Note(m, n); continue; }
					// 肉山:队友离肉山边不到 WofSafeEdge 格就不往他身边传(传过去就是贴脸)
					if (n.type == NPCID.WallofFlesh && (System.Math.Abs(m.Center.X - n.Center.X) - n.width / 2f) / 16f < WofSafeEdge) continue;
					if (DangerSpot(m) is { } dz) { NoteDanger(m, dz); continue; }
					float d = Microsoft.Xna.Framework.Vector2.Distance(m.Center, n.Center);
					if (d < bestD) { bestD = d; best = m; }
				}
			}
			if (best == null) { _noBoss = 0; return; }   // boss 不在任何人身边(飞远了/在换形态),别乱传
			if (fresh)
			{
				string busy = NavYield.AgentBusy();
				if (busy != null || Harvest.IsRunning || Arena.IsRunning) { DiagLog.Write($"[regroup] 出 boss 了,手上的 {busy ?? (Harvest.IsRunning ? "采集" : "建场地")} 先停,传去支援"); Halt.All(); }
				_freshUntil = 0;
			}
			_lastTp = Main.GameUpdateCount; _noBoss = 0;
			string r = TeleportToMate.Go(p, best.name, out bool ok);
			DiagLog.Write($"[regroup] {(fresh ? "刚出 boss," : $"画面里 {NoBossTicks / 60} 秒没有 boss,")}boss 在 {best.name} 那边 → {(ok ? r : "传不了:" + r)}");
			EventBus.Emit("boss_regroup", "{\"to\":\"" + HttpServerSystem.JsonEscPublic(best.name) + "\",\"ok\":" + (ok ? "true" : "false")
				+ ",\"result\":\"" + HttpServerSystem.JsonEscPublic(r) + "\"}");
		}

		const int OutOfReachTicks = 240;
		// 【打不着就早点传】(11-18 主播:"继续精修多人模式打 boss 距离太远的问题")。双人史莱姆皇后 5 场:两人空闲几乎都是"离得远",
		// 鱼每场 70~96 秒、克 27~54 秒,其中 60%~90% 的秒队友比自己近 10 格以上;单次空闲 5~14 秒(皇后乱飞,走位追不上)。
		// 老条件(连续 4 秒、队友要在我射程里、冷却 20 秒)几乎不触发:鱼的射程才 22 格,克平均离皇后 38 格。
		// 现在:2.5 秒够不着、队友比我近 10 格以上而且近了一大截(在我射程九成以内,或者不到我距离的六成)就传,这条单独冷却 8 秒。
		// /combat_tune {"regroup_eager":false} 回到老条件
		public static bool Eager = true;
		const int EagerTicks = 150, EagerCooldownTicks = 480;
		static uint _lastReachTp;
		static int _outOfReach;
		static bool TryOutOfReach(Player p, NPC boss, float dist)
		{
			float reach = WeaponRotation.MaxReachPx(p);
			// 射程按碰撞箱间距(和开火同一把尺子,见 Dodge.OutOfReach)
			float gap = WeaponRotation.Gap(p, boss);
			if (reach <= 0f || (Eager ? gap <= reach : dist <= reach + 4f * 16f)) { _outOfReach = 0; return false; }
			if (Eager)
			{
				if (++_outOfReach < EagerTicks || Main.GameUpdateCount - _lastReachTp < EagerCooldownTicks || Main.GameUpdateCount - _lastTp < 120) return false;
			}
			else if (++_outOfReach < OutOfReachTicks || Main.GameUpdateCount - _lastTp < CooldownTicks) return false;
			Player best = null; float bestD = float.MaxValue;
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.dead || m.whoAmI == p.whoAmI || p.team == 0 || m.team != p.team) continue;
				if (EnragesAt(boss, m)) { Note(m, boss); continue; }
				if (OutsideArena(m) && (BossNearSite(boss) || Dodge.InSiteRect(p, 10f))) { NoteOutside(m); continue; }
				if (DangerSpot(m) is { } dz) { NoteDanger(m, dz); continue; }
				float d = Microsoft.Xna.Framework.Vector2.Distance(m.Center, boss.Center);
				if (d < bestD) { bestD = d; best = m; }
			}
			// 队友离 boss 比我近一截、而且在我射程里才传(传过去就打得到)
			if (best == null) return false;
			if (Eager ? bestD > dist - 10f * 16f || bestD > reach * 0.9f && bestD > dist * 0.6f
				: bestD > reach * 0.9f || bestD > dist - 12f * 16f) return false;
			_lastTp = Main.GameUpdateCount; _lastReachTp = Main.GameUpdateCount; _outOfReach = 0;
			string r = TeleportToMate.Go(p, best.name, out bool ok);
			DiagLog.Write($"[regroup] 没仇恨、{(Eager ? EagerTicks : OutOfReachTicks) / 60f:0.#} 秒打不着 {boss.FullName}({dist / 16f:0} 格 > 射程 {reach / 16f:0} 格),{best.name} 离它 {bestD / 16f:0} 格 → {(ok ? r : "传不了:" + r)}");
			EventBus.Emit("boss_regroup", "{\"to\":\"" + HttpServerSystem.JsonEscPublic(best.name) + "\",\"ok\":" + (ok ? "true" : "false")
				+ ",\"why\":\"out_of_reach\",\"result\":\"" + HttpServerSystem.JsonEscPublic(r) + "\"}");
			return ok;
		}

		// 【队友那儿会让 boss 狂暴就不传】(11-16 联机第三天 bug 15:蜂王战鱼回城把蜂王带出丛林,蜂王狂暴;
		// 自动汇合把 Claude 传进狂暴蜂王,团灭)。原版出了地形就狂暴的:蜂王(丛林)、世纪之花(地下丛林)、
		// 石巨人(神庙)、猪鲨(海边)。队友不在那种地形里 = 它那儿的 boss 是狂暴的,不往那儿传
		public static bool EnragesAt(NPC boss, Player m)
		{
			switch (boss.type)
			{
				case NPCID.QueenBee: return !m.ZoneJungle;
				case NPCID.Plantera: return !(m.ZoneJungle && m.position.Y / 16f > Main.worldSurface);
				case NPCID.Golem: case NPCID.GolemHead: case NPCID.GolemFistLeft: case NPCID.GolemFistRight: return !m.ZoneLihzhardTemple;
				case NPCID.DukeFishron: return !m.ZoneBeach;
				default: return false;
			}
		}
		static uint _notedAt;
		static void Note(Player m, NPC boss)
		{
			if (Main.GameUpdateCount - _notedAt < 600) return;
			_notedAt = Main.GameUpdateCount;
			DiagLog.Write($"[regroup] {m.name} 不在 {boss.FullName} 的地形里(那边 boss 狂暴),不传过去");
		}

		// 【只往场地里传】(11-17 主播:"人物在平台外,另一角色不传送平台外的人物,即使 boss 仇恨在外";
		// "距离 boss 过远 5 秒后传送的机制只在平台内奏效")。开着场地时,上面两条传送都不往场地外的队友那儿传;
		// 没开场地(野外打)照旧
		static bool OutsideArena(Player m) => Dodge.SiteRectKnown && !Dodge.InSiteRect(m);

		// 开着的场地只管在它附近的 boss(场地矩形外放 SiteBossCells 格)
		const int SiteBossCells = 150;
		static bool BossNearSite(NPC n) => n != null && Dodge.SiteRectKnown && Dodge.InSiteRect(n.Center, SiteBossCells);

		// 离人 margin 格以内的建好的战斗场地(战斗平台/大战斗平台/撒旦平台蓝图),挑最近的;没有返回 null
		static Blueprint NearBuiltArena(Player p, int margin, out int dist)
		{
			int x = (int)(p.Center.X / 16f), y = (int)(p.Center.Y / 16f);
			Blueprint best = null; dist = int.MaxValue;
			foreach (var b in Arena.Sites())
			{
				if (!Arena.IsArena(b) || Arena.IsRunning && ReferenceEquals(Arena.Current, b)) continue;
				int dx = x < b.Left ? b.Left - x : x > b.Right ? x - b.Right : 0, dy = y < b.Top ? b.Top - y : y > b.Bottom ? y - b.Bottom : 0;
				int d = System.Math.Max(dx, dy);
				if (d <= margin && d < dist) { dist = d; best = b; }
			}
			return best;
		}

		// 【出 boss 时人在建好的场地上/旁边:自动当场地用】(11-24 主播:"最大的问题就是角色会自动传送到拥有 boss 仇恨的人那边。
		// 所以我必须下去吸引 boss 上来";克文第 5 条 A:世吞一出来 0.75 秒,守平台的人被拉到 650 格外砸珠子的人身边)。
		// 不再要先手动 /arena_go:出 boss 那一刻没开场地框、人在某座建好的场地 AutoSiteCells 格以内 → 照 /arena_go 开场地框(Arena.OpenBox),
		// 不在场地矩形里就走到站位。之后"只往场地里传"生效,守着平台等 boss 过来
		const int AutoSiteCells = 60;
		static void AutoSite(Player p)
		{
			if (Dodge.SiteRectKnown || Dd2Defense.IsRunning || NearBuiltArena(p, AutoSiteCells, out int d) is not { } site) return;
			string name = Arena.Name(site);
			// 【手上有活就不自动开场地框】(12-04 实测:克坐直通车(wof_arena 去肉山平台)滑过大战斗平台1 旁边 3 格时血月出了 boss,
			// 这里开了场地框还起了一条去站位的寻路,和直通车抢身体:寻路把人拽回 580 行、对着 (3166,578) 挖了 162 下没挖开,
			// 直通车判 climb_stalled、wof_arena 自动重坐又被拽回来,主播看着是"疯狂放置然后取消")。
			// agent 给了活(直通车/挖矿/建造…)就照活干,只报一个事件,要守场地 agent 自己发 /arena_go
			if (NavYield.AgentBusy() is { } busy)
			{
				DiagLog.Write($"[regroup] 出 boss 了,我在 {name} 旁边 {d} 格,但手上在干 {busy},不自动开场地框、不走过去");
				EventBus.Emit("boss_regroup", "{\"ok\":false,\"why\":\"auto_arena_skipped_busy\",\"site\":\"" + HttpServerSystem.JsonEscPublic(name)
					+ "\",\"busy\":\"" + HttpServerSystem.JsonEscPublic(busy) + "\",\"detail\":\"" + HttpServerSystem.JsonEscPublic($"出 boss 了,我在 {name} 附近,但手上在干 {busy},没自动开场地框;要守平台发 /arena_go") + "\"}");
				return;
			}
			var (sx, sy) = Arena.OpenBox(site, out string note);
			bool walk = d > 2 && !RecedingNav.Active;
			if (walk) RecedingNav.Start(sx, sy, RecedingNav.Mode.Stand);
			DiagLog.Write($"[regroup] 出 boss 了,我在 {name} {(d <= 2 ? "上" : $"旁边 {d} 格")},自动开场地框留在平台{(walk ? $",走到站位 ({sx},{sy})" : "")} {note}");
			EventBus.Emit("boss_regroup", "{\"ok\":true,\"why\":\"auto_arena\",\"site\":\"" + HttpServerSystem.JsonEscPublic(name)
				+ "\",\"detail\":\"" + HttpServerSystem.JsonEscPublic($"出 boss 了,我在 {name} 附近,自动开了场地框(等于 /arena_go),留在平台等 boss 过来,不会被传去场地外的队友那边;真要过去支援发 /tp_mate,不要场地发 /arena_leave") + "\"}");
		}

		// 【队友在危险地形就不往那传】(11-24 主播:"场地外的队友在危险地形(地牢、岩浆、狭窄洞穴)时不往那传")。
		// 地牢(守卫、刺、狭窄)、身边 6 格有岩浆、四周很挤(身边 9×7 格里空格不到 30)
		static string DangerSpot(Player m)
		{
			if (m.ZoneDungeon) return "地牢";
			int cx = (int)(m.Center.X / 16f), cy = (int)(m.Center.Y / 16f), open = 0;
			for (int x = cx - 6; x <= cx + 6; x++)
				for (int y = cy - 6; y <= cy + 6; y++)
				{
					if (!Predicates.InBounds(x, y)) continue;
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0 && t.LiquidType == Terraria.ID.LiquidID.Lava) return "岩浆边";
					if (System.Math.Abs(x - cx) <= 4 && System.Math.Abs(y - cy) <= 3 && !(t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])) open++;
				}
			return open < 30 ? "狭窄洞穴" : null;
		}
		static uint _notedDangerAt;
		static void NoteDanger(Player m, string why)
		{
			if (Main.GameUpdateCount - _notedDangerAt < 600) return;
			_notedDangerAt = Main.GameUpdateCount;
			DiagLog.Write($"[regroup] {m.name} 在{why},不传过去");
		}
		static uint _notedOutAt;
		static void NoteOutside(Player m)
		{
			if (Main.GameUpdateCount - _notedOutAt < 600) return;
			_notedOutAt = Main.GameUpdateCount;
			DiagLog.Write($"[regroup] {m.name} 在场地({Dodge.SiteName})外,不传过去");
		}

		// 出了场地(矩形外放宽 2 格)连续 OutsideTicks 帧、boss 盯着我、有活着的队友在场地里 → 传到它身边。冷却单算,比汇合短
		const int OutsideTicks = 60, OutsideCooldownTicks = 300;
		static int _outside;
		static uint _lastBack;
		static bool TryBackToArena(Player p)
		{
			if (!Dodge.SiteRectKnown || Dodge.InSiteRect(p)) { _outside = 0; return false; }
			if (++_outside < OutsideTicks || Main.GameUpdateCount - _lastBack < OutsideCooldownTicks) return false;
			Player best = null; float bestD = float.MaxValue;
			foreach (var m in Main.player)
			{
				if (m == null || !m.active || m.dead || m.whoAmI == p.whoAmI || p.team == 0 || m.team != p.team) continue;
				if (!Dodge.InSiteRect(m, 0f)) continue;
				float d = Microsoft.Xna.Framework.Vector2.Distance(m.Center, p.Center);
				if (d < bestD) { bestD = d; best = m; }
			}
			if (best == null) return false;
			_lastBack = Main.GameUpdateCount; _lastTp = Main.GameUpdateCount; _outside = 0;
			string r = TeleportToMate.Go(p, best.name, out bool ok);
			DiagLog.Write($"[regroup] 出了场地 {Dodge.SiteName}、boss 盯着我 → 传回场地里的 {best.name} 身边:{(ok ? r : "传不了:" + r)}");
			EventBus.Emit("boss_regroup", "{\"to\":\"" + HttpServerSystem.JsonEscPublic(best.name) + "\",\"ok\":" + (ok ? "true" : "false")
				+ ",\"why\":\"back_to_arena\",\"result\":\"" + HttpServerSystem.JsonEscPublic(r) + "\"}");
			return ok;
		}

		public override void OnWorldUnload() { _noBoss = 0; _lastTp = 0; _outOfReach = 0; _outside = 0; _lastBack = 0; _lastReachTp = 0; }
	}
}
