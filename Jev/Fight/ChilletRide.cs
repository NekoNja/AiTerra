using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【战斗里骑疾旋鼬 + 冲撞】(11-23,规则见 Core/Chillet.cs,全文 docs/CHILLET_EGG_1123.md)。
	//
	// 骑:boss 战(附近 100 格有活着的 boss/boss 部件)、没翅膀、不在飞行坐骑模式、这个 boss 没被设成不骑 → 站在地上时骑上(+10% 全伤害)。
	//     走位要甩钩躲(原版钩一挂上就下坐骑)/ 骑史莱姆往上跳时它自己就下来了;落地 45 帧后再骑。boss 都没了 3 秒,我们骑上的就下来。
	// 冲撞(DashGuard 统一出口,寻路和走位原有的"冲刺"请求骑着时也会变成冲撞):
	//   · 躲:boss/部件预计 2~6 帧内撞上、冲撞冷却好了、人不在无敌里 → 朝它冲。冲撞的碰撞框往前多 60px,
	//     先碰上 = 先拿 10 帧碰撞无敌(GiveImmuneTimeForCollisionAttack),以 16 px/帧穿过去(和盾冲格挡一个思路,但不弹回来)。
	//   · 打:前方 4~18 格、竖着重叠、中间不隔墙、它不比 10 帧无敌能穿过的宽(≤ 150px)、离上次冲撞 ≥ 60 帧 → 冲过去撞。
	//     伤害 32(可靠版 150)× 召唤总倍率,鱼(召唤师)更划算。都先过 Dodge.DashLeavesZone(不冲出战斗区)。
	// 统计 /chillet:骑着的帧数、冲撞次数、撞到几下、估算伤害、骑着/没骑挨打。
	public static class ChilletRide
	{
		public static bool Charge = true, Parry = true;
		public static int ParryAt = 6;
		const int ParryMin = 2;
		const float ChargeMinPx = 4 * 16f, ChargeMaxPx = 18 * 16f, PassWidthPx = 150f;
		const int RemountDelay = 45, ChargeGap = 60, FightEndTicks = 180;

		// 每个 boss 骑不骑(NPC type → false = 不骑)。默认都骑,实测定;/chillet {"boss_off":[type...]} / {"boss_on":[...]}
		public static readonly HashSet<int> BossOff = new();

		// 谁骑上的:"nav" = 寻路(NavRunner.Chillet)、"fight" = 这里;别人(玩家手动/物品)骑的不管下
		public static string Owner = "";

		static uint _bossSeen, _groundSince, _lastCharge, _lastTry;
		static int _bossNpc = -1;
		public static int FightMounts, FightDismounts, ChargeTries, ParryTries, DashHits, DashHitsBoss, ParryNoHurt, ParryHurt;
		public static long DashDamage, RideTicks, FightTicks;
		public static int HurtRiding, HurtWalking, HurtDmgRiding, HurtDmgWalking;
		public static string Last = "idle";
		static bool _watchParry;
		static uint _parryTick;
		static int _lifeAtParry;

		static bool WingsOn(Player p) => p.wingsLogic > 0 && Nav.Game.NavSnapshot.UseWings;

		// 附近最近的活着的 boss / boss 部件
		static int NearBoss(Player p, float rangePx)
		{
			int best = -1; float bd = rangePx * rangePx;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.type <= 0 || n.life <= 0 || n.friendly || n.townNPC || n.lifeMax <= 1 || !(n.boss || global::AiTerra.Combat.BossPart(n.type))) continue;
				float d = Vector2.DistanceSquared(n.Center, p.Center);
				if (d < bd) { bd = d; best = i; }
			}
			return best;
		}

		// 【骑着时走位不甩钩、不换史莱姆】(DodgePlanner.Feasible 调):钩一挂上、换坐骑都会把它弄下来
		// (11-23 史莱姆王 101 秒只骑了 0.9 秒)。只管战斗里我们骑上的;挨打太多 ChilletRide 自己下来(见 Tick)
		public static bool NoHooksEnabled = true;
		public static bool NoHooks(Player p) => NoHooksEnabled && Owner == "fight" && Chillet.Riding(p) && Main.GameUpdateCount >= _hooksUntil;
		const int HurtsToYield = 2, HurtWindow = 600, HooksTicks = 900;
		static uint _hooksUntil;
		static readonly Queue<uint> _riddenHurts = new();
		public static int Yields;

		public static bool InFight => _bossSeen > 0 && Main.GameUpdateCount - _bossSeen < FightEndTicks;

		// 战斗骑乘规则(肉前肉后:有翅膀不骑)
		public static bool RideRule(Player p, int boss, out string why)
		{
			why = "";
			if (!Chillet.UseCombat) { why = "combat 关"; return false; }
			if (!Chillet.Has(p)) { why = "身上没有疾旋鼬"; return false; }
			// 12-03 直播肉山第五把:一开打就骑上、"疾旋鼬冲撞 饿鬼 13格"往肉山方向冲进饿鬼堆,还从平台蹦下去(vy=-14.7)。
			// 平台只有一行,脚归 WofFight 管
			if (WofFight.On) { why = "打肉山不骑(冲撞会冲进饿鬼堆、跳下平台)"; return false; }
			if (WingsOn(p)) { why = "有翅膀:骑着翅膀不能飞,不骑"; return false; }
			if (Nav.Game.NavSnapshot.UseBroom && Nav.Game.NavSnapshot.BroomOf(p) >= 0) { why = "飞行坐骑模式"; return false; }
			if (boss >= 0 && BossOff.Contains(Main.npc[boss].type)) { why = $"{Main.npc[boss].TypeName} 设成不骑"; return false; }
			return true;
		}

		// 每帧(本机 PostUpdate)
		public static void Tick(Player p)
		{
			if (p == null || !p.active || p.dead || Main.dedServ) return;
			if (Main.netMode == NetmodeID.MultiplayerClient && !AgentNetwork.CanAutomate) return;
			WatchHits(p);
			if (!Chillet.Loaded) return;
			uint now = Main.GameUpdateCount;
			bool riding = Chillet.Riding(p);
			if (!riding && Owner.Length > 0 && !p.mount.Active) Owner = "";   // 被钩爪/别的弄下来了
			int boss = global::AiTerra.Combat.Enabled ? NearBoss(p, 100 * 16f) : -1;
			if (boss >= 0) { _bossSeen = now; _bossNpc = boss; }
			if (InFight) { FightTicks++; if (riding) RideTicks++; }
			if (Manual.On) return;

			if (!InFight)
			{
				if (riding && Owner == "fight") { Chillet.Dismount(p, "战斗", "boss 都没了"); FightDismounts++; Owner = ""; }
				return;
			}
			if (p.velocity.Y == 0f && !p.wet) { if (_groundSince == 0) _groundSince = now; } else _groundSince = 0;
			if (!riding)
			{
				if (p.mount.Active || p.grapCount > 0 || p.pulley || p.wet || _groundSince == 0 || now - _groundSince < RemountDelay) return;
				if (now - _lastTry < 30 || now < _hooksUntil) return;
				_lastTry = now;
				if (!RideRule(p, boss, out string why)) { Last = "不骑:" + why; return; }
				if (Chillet.Mount(p, "战斗", $"boss 战 {(boss >= 0 ? $"{Main.npc[boss].TypeName}(type {Main.npc[boss].type} boss={Main.npc[boss].boss} life {Main.npc[boss].life}/{Main.npc[boss].lifeMax})" : "")}")) { Owner = "fight"; FightMounts++; Last = "骑着打"; }
				return;
			}
			// 骑着、规则不让了(中途装上翅膀/设成不骑):下来
			if (Owner == "fight" && !RideRule(p, boss, out string no)) { Chillet.Dismount(p, "战斗", no); FightDismounts++; Owner = ""; return; }
			// 骑着(不用钩爪躲)10 秒内挨了 HurtsToYield 下:下来,15 秒内照原来的办法躲(钩爪、史莱姆)
			while (_riddenHurts.Count > 0 && now - _riddenHurts.Peek() > HurtWindow) _riddenHurts.Dequeue();
			if (Owner == "fight" && _riddenHurts.Count >= HurtsToYield)
			{
				Chillet.Dismount(p, "战斗", $"骑着 {HurtWindow / 60} 秒内挨了 {_riddenHurts.Count} 下,下来用钩爪躲 {HooksTicks / 60} 秒");
				FightDismounts++; Yields++; Owner = "";
				_riddenHurts.Clear();
				_hooksUntil = now + HooksTicks;
				return;
			}
			if (boss < 0) return;
			if (!DashGuard.Ready(p) || p.dashDelay != 0) return;
			if (Parry && TryParry(p)) return;
			if (Charge) TryCharge(p, boss);
		}

		// 躲:预计 ParryMin..ParryAt 帧内撞上的 boss/部件(人框四边 4px,同冲撞碰撞框)
		static bool TryParry(Player p)
		{
			if (p.immune && p.immuneTime > 0) return false;
			int best = -1, bestT = int.MaxValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || n.damage <= 0 || n.dontTakeDamage) continue;
				if (!n.boss && !global::AiTerra.Combat.BossPart(n.type)) continue;
				if (Vector2.DistanceSquared(n.Center, p.Center) > 400f * 400f) continue;
				int t = ContactIn(p, n, ParryAt);
				if (t < ParryMin || t >= bestT) continue;
				best = i; bestT = t;
			}
			if (best < 0) return false;
			var nb = Main.npc[best];
			if (nb.width > PassWidthPx + 40f) return false;   // 太宽:10 帧穿不过去,交给走位
			int dir = nb.Center.X >= p.Center.X ? 1 : -1;
			if (MathF.Abs(nb.Center.Y - p.Center.Y) > (nb.height + p.height) * 0.5f + 8f) return false;
			if (!DashGuard.Request(p, dir, $"疾旋鼬冲撞躲 {nb.TypeName} {bestT}帧后撞上")) return false;
			ParryTries++;
			_watchParry = true; _parryTick = Main.GameUpdateCount; _lifeAtParry = p.statLife;
			_lastCharge = Main.GameUpdateCount;
			Last = $"冲撞躲 {nb.TypeName}";
			return true;
		}

		static void TryCharge(Player p, int boss)
		{
			if (Main.GameUpdateCount - _lastCharge < ChargeGap) return;
			var n = Main.npc[boss];
			if (n.dontTakeDamage || n.width > PassWidthPx) return;
			float dx = n.Center.X - p.Center.X;
			float adx = MathF.Abs(dx);
			if (adx < ChargeMinPx || adx > ChargeMaxPx) return;
			if (MathF.Abs(n.Center.Y - p.Center.Y) > (n.height + p.height) * 0.5f - 4f) return;
			if (!Collision.CanHitLine(p.position, p.width, p.height, n.position, n.width, n.height)) return;
			int dir = dx > 0 ? 1 : -1;
			// 冲过去以后落在它身后约 adx + 12 格:那里别是墙(撞墙原版速度减半、停在它怀里)
			var behind = new Vector2(n.Center.X + dir * (n.width * 0.5f + 48f), p.position.Y);
			if (Collision.SolidCollision(new Vector2(behind.X - p.width * 0.5f, behind.Y), p.width, p.height - 4)) return;
			if (!DashGuard.Request(p, dir, $"疾旋鼬冲撞 {n.TypeName} {adx / 16f:0}格")) return;
			ChargeTries++;
			_lastCharge = Main.GameUpdateCount;
			Last = $"冲撞 {n.TypeName}";
		}

		static int ContactIn(Player p, NPC n, int horizon)
		{
			Vector2 c = n.Center;
			for (int k = 0; k <= horizon; k++)
			{
				Vector2 pp = p.position + p.velocity * k;
				if (k > 0) c += n.velocity;
				var pr = new Rectangle((int)pp.X - 4, (int)pp.Y - 4, p.width + 8, p.height + 8);
				var nr = new Rectangle((int)(c.X - n.width * 0.5f), (int)(c.Y - n.height * 0.5f), n.width, n.height);
				if (pr.Intersects(nr)) return k;
			}
			return -1;
		}

		// 冲撞命中:冲刺中(dashDelay < 0)、骑着疾旋鼬,某只怪对我的无敌刚好是 20(冲撞那一下设的)
		static void WatchHits(Player p)
		{
			if (_watchParry)
			{
				uint dt = Main.GameUpdateCount - _parryTick;
				if (p.statLife < _lifeAtParry) { _watchParry = false; ParryHurt++; DiagLog.Write($"[chillet] 冲撞躲了还是挨打 -{_lifeAtParry - p.statLife}"); }
				else if (dt > 20) { _watchParry = false; ParryNoHurt++; }
			}
			if (!Chillet.Riding(p) || p.dashDelay >= 0) return;
			int dmg = (int)p.GetTotalDamage(DamageClass.Summon).ApplyTo(Chillet.DashDamageBase(p.mount.Type));
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.immune[p.whoAmI] != 20) continue;
				DashHits++; DashDamage += dmg;
				if (n.boss || global::AiTerra.Combat.BossPart(n.type)) DashHitsBoss++;
				if (DashHits <= 30 || DashHits % 20 == 0) DiagLog.Write($"[chillet] 冲撞撞到 {n.TypeName}(约 {dmg},第 {DashHits} 下)");
			}
		}

		public static void NoteHurt(Player p, Player.HurtInfo info)
		{
			if (!InFight) return;
			if (Chillet.Riding(p))
			{
				HurtRiding++; HurtDmgRiding += info.Damage;
				uint now = Main.GameUpdateCount;
				_riddenHurts.Enqueue(now);
				while (_riddenHurts.Count > 0 && now - _riddenHurts.Peek() > HurtWindow) _riddenHurts.Dequeue();
			}
			else { HurtWalking++; HurtDmgWalking += info.Damage; }
		}

		public static void ResetStats()
		{
			FightMounts = FightDismounts = ChargeTries = ParryTries = DashHits = DashHitsBoss = ParryNoHurt = ParryHurt = Yields = 0;
			_riddenHurts.Clear(); _hooksUntil = 0;
			DashDamage = RideTicks = FightTicks = 0;
			HurtRiding = HurtWalking = HurtDmgRiding = HurtDmgWalking = 0;
			Chillet.Mounts = Chillet.Dismounts = 0;
			DashGuard.ChilletDashes = DashGuard.ChilletBlocked = 0;
		}

		static string B(bool v) => v ? "true" : "false";
		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		public static string Control(JsonElement o)
		{
			var p = Main.LocalPlayer;
			string note = "";
			bool? Flag(string k) => o.TryGetProperty(k, out var v) ? v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null : null;
			// nav / only_under 写回配置(Config.ChilletNav / ChilletSurface),重启还在(11-23 主播:"坐骑要有一个开关,方便直播时如果出现问题可以取消")
			bool persist = false;
			if (Flag("nav") is bool nv)
			{
				Chillet.UseNav = nv; persist = true;
				if (Config.I != null) Config.I.ChilletNav = nv;
				// 关掉时正骑着寻路骑上的疾旋鼬:当场下来(在空中等落地,寻路那边照常按不骑的身子重新规划)
				if (!nv && p != null && Owner == "nav" && Chillet.Riding(p))
				{
					if (p.velocity.Y == 0f && Chillet.Dismount(p, "手动", "/chillet nav 关")) { Owner = ""; note = "寻路骑乘关了,下来了"; }
					else note = "寻路骑乘关了,落地就下来";
					Nav.Game.NavRunner.ChilletNavSwitchedOff();
				}
			}
			if (Flag("combat") is bool cb) Chillet.UseCombat = cb;
			if (Flag("charge") is bool ch) Charge = ch;
			if (Flag("parry") is bool pa) Parry = pa;
			if (Flag("only_under") is bool ou)
			{
				Nav.Game.NavRunner.ChilletOnlyUnder = ou; persist = true;
				if (Config.I != null) Config.I.ChilletSurface = !ou;
			}
			if (persist && !Config.Persist()) note += (note.Length > 0 ? ";" : "") + "开关没存进配置,只在这次游戏里有效";
			if (Flag("no_hooks") is bool nh) NoHooksEnabled = nh;
			if (o.TryGetProperty("parry_at", out var pat) && pat.TryGetInt32(out int pai)) ParryAt = Math.Clamp(pai, 2, 20);
			if (o.TryGetProperty("boss_off", out var bo) && bo.ValueKind == JsonValueKind.Array) foreach (var e in bo.EnumerateArray()) if (e.TryGetInt32(out int t)) BossOff.Add(t);
			if (o.TryGetProperty("boss_on", out var bn) && bn.ValueKind == JsonValueKind.Array) foreach (var e in bn.EnumerateArray()) if (e.TryGetInt32(out int t)) BossOff.Remove(t);
			if (Flag("reset") == true) { ResetStats(); note = "统计清零"; }
			if (Flag("mount") is bool m && p != null)
			{
				if (m) note = Chillet.Mount(p, "手动", "/chillet") ? "骑上了" : $"没骑上(身上{(Chillet.Has(p) ? "有" : "没有")}疾旋鼬,{(p.mount.Active ? "骑着别的" : p.grapCount > 0 ? "挂着钩" : "看能不能骑")})";
				else note = Chillet.Dismount(p, "手动", "/chillet") ? "下来了" : "没骑着";
				Owner = "";
			}
			int best = Chillet.BestMount(p);
			var md = Chillet.Data(best);
			var sb = new StringBuilder("{\"ok\":true");
			if (note.Length > 0) sb.Append(",\"note\":\"" + Esc(note) + "\"");
			sb.Append($",\"loaded\":{B(Chillet.Loaded)},\"riding\":{B(Chillet.Riding(p))},\"owner\":\"{Esc(Owner)}\",\"has\":{B(best >= 0)},\"trusty\":{B(Chillet.IsTrusty(best))}");
			if (md != null) sb.Append($",\"data\":{{\"run\":{md.runSpeed},\"dash\":{md.dashSpeed},\"acc\":{md.acceleration},\"jump_speed\":{md.jumpSpeed},\"jump_ticks\":{md.jumpHeight},\"fall_dmg\":{md.fallDamage},\"height_boost\":{md.heightBoost}}}");
			Chillet.TravelRule(p, p.wingsLogic > 0 && Nav.Game.NavSnapshot.UseWings, out string tw);
			RideRule(p, -1, out string fw);
			sb.Append($",\"nav\":{B(Chillet.UseNav)},\"combat\":{B(Chillet.UseCombat)},\"charge\":{B(Charge)},\"parry\":{B(Parry)},\"parry_at\":{ParryAt}");
			sb.Append($",\"nav_rule\":\"{Esc(tw.Length == 0 ? "赶路会骑" : "赶路不骑:" + tw)}\",\"fight_rule\":\"{Esc(fw.Length == 0 ? "boss 战会骑" : "boss 战不骑:" + fw)}\",\"hardmode\":{B(Main.hardMode)}");
			sb.Append(",\"boss_off\":[" + string.Join(",", BossOff) + "]");
			sb.Append($",\"stats\":{{\"mounts\":{Chillet.Mounts},\"dismounts\":{Chillet.Dismounts},\"fight_mounts\":{FightMounts},\"fight_dismounts\":{FightDismounts}"
				+ $",\"fight_secs\":{FightTicks / 60.0:0.0},\"ride_secs\":{RideTicks / 60.0:0.0},\"dashes\":{DashGuard.ChilletDashes},\"blocked_double_taps\":{DashGuard.ChilletBlocked}"
				+ $",\"charge_tries\":{ChargeTries},\"parry_tries\":{ParryTries},\"parry_no_hurt\":{ParryNoHurt},\"parry_hurt\":{ParryHurt}"
				+ $",\"dash_hits\":{DashHits},\"dash_hits_boss\":{DashHitsBoss},\"dash_damage_est\":{DashDamage}"
				+ $",\"yields\":{Yields},\"no_hooks\":{B(NoHooksEnabled)},\"hurt_riding\":{HurtRiding},\"hurt_dmg_riding\":{HurtDmgRiding},\"hurt_walking\":{HurtWalking},\"hurt_dmg_walking\":{HurtDmgWalking}}}");
			sb.Append($",\"nav_stats\":{Nav.Game.NavRunner.ChilletStatsJson()}");
			sb.Append(",\"last\":\"" + Esc(Last) + "\"}");
			return sb.ToString();
		}
	}

	public class ChilletRidePlayer : ModPlayer
	{
		public override void PostUpdate()
		{
			if (Player.whoAmI != Main.myPlayer) return;
			try { ChilletRide.Tick(Player); Nav.Game.NavRunner.ChilletIdleTick(Player); }
			catch (Exception e) { DiagLog.Write("[chillet] tick: " + e); }
		}

		public override void OnHurt(Player.HurtInfo info)
		{
			if (Player.whoAmI == Main.myPlayer) ChilletRide.NoteHurt(Player, info);
		}
	}
}
