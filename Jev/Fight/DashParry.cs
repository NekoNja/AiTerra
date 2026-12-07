using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【克苏鲁之盾格挡】(11-17 主播:"希望能够使用克苏鲁之盾,来规避一些近战伤害,就像现有的地狱烙印一样")。
	// 原版(本机 tML IL 核对,Player.DashMovement / GiveImmuneTimeForCollisionAttack):
	// - 克苏鲁之盾冲刺(dashType 2)起冲那帧 eocDash=15;之后每帧(eocDash>0、速度还在冲)拿"人的框 + 半帧速度、四边各放 4px"
	//   去碰怪,碰上就:给怪 30 点近战伤害、eocDash=10、dashDelay=30、人反弹(横速 ∓9、竖速 −4)、GiveImmuneTimeForCollisionAttack(4)。
	// - GiveImmuneTimeForCollisionAttack(4):20 帧内第 3 次起不给;否则 immune=true、immuneTime=4(已有更长的不缩短)。
	// - DashMovement 在 Update_NPCCollision(接触伤害)之前,所以这一帧先撞上就先拿到无敌,接触伤害这帧不算;
	//   但起冲那一帧还不判碰撞,要在撞上前至少 2 帧起冲。
	// 做法(同地狱烙印 ShieldParry 的"预计几帧内撞上就举"):boss 或 boss 部件(骷髅王的头/手、机械骷髅王手臂……)预计
	// DashMin..DashAt 帧内撞上、冲刺冷却好了、没挂钩没骑坐骑、人不在无敌里 → 朝它冲(DashGuard.Request)。
	// 骷髅王转圈的头按原版追踪公式推(DodgePlanner.SkelSpinSpeed),别的按两边当前速度直线推。
	// 排在 Dodge/Combat/ShieldParry 之后:同一帧走位要是请求了"往外冲",这里改成"往它身上冲"(最后一个请求算数)
	public static class DashParry
	{
		public static bool Enabled = true;
		// false = 只挡 boss 和 boss 部件
		public static bool AllFights = false;
		public static int DashAt = 6;
		const int DashMin = 2;
		public static int Tries, Bounces, HitAnyway;
		public static string Last = "idle";
		static uint _triedTick;
		static int _triedNpc = -1, _lifeAtTry;
		static bool _watch;

		public static void Tick(Player p)
		{
			if (p == null || !p.active || p.dead) return;
			Watch(p);
			if (!Enabled || Manual.On || !Dodge.Enabled || !Combat.Enabled) return;
			// 打肉山不格挡(11-17 联机实测:饿鬼一靠近就'往右冲'撞它,7 次都是朝肉山冲,距离越冲越近)。冲刺留给 WofFight 往外拉距离
			if (WofFight.On) return;
			if (DashGuard.DashTypeSeen != 2 || !DashGuard.Ready(p)) return;
			if (p.immune && p.immuneTime > 0) return;
			int best = -1, bestT = int.MaxValue;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || n.damage <= 0 || n.dontTakeDamage) continue;
				if (!AllFights && !n.boss && !Combat.BossPart(n.type)) continue;
				if (Vector2.DistanceSquared(n.Center, p.Center) > 400f * 400f) continue;
				int t = ContactIn(p, n, DashAt);
				if (t < DashMin || t >= bestT) continue;
				best = i; bestT = t;
			}
			if (best < 0) return;
			var nb = Main.npc[best];
			int dir = nb.Center.X >= p.Center.X ? 1 : -1;
			// 冲刺是横着的:它在正上/正下方(竖着差得多、横着几乎重合)冲过去也碰不着
			if (System.MathF.Abs(nb.Center.Y - p.Center.Y) > (nb.height + p.height) * 0.5f + 8f) return;
			// 撞上会往反方向弹(横速 9):身后 4 格内是墙就不冲,弹进墙根正好被它压住
			if (Collision.SolidCollision(p.position - new Vector2(dir * 64f, 0f), p.width, p.height - 4)) { Last = "身后是墙,不冲"; return; }
			if (!DashGuard.Request(p, dir, $"盾冲格挡 {nb.TypeName} {bestT}帧后撞上")) return;
			Tries++;
			_triedTick = Main.GameUpdateCount; _triedNpc = best; _lifeAtTry = p.statLife; _watch = true;
			Last = $"冲向 {nb.TypeName}({bestT}帧)";
		}

		// 冲出去以后 20 帧内看结果:弹开了(eocHit 指向它)还是照样挨打
		static void Watch(Player p)
		{
			if (!_watch) return;
			uint dt = Main.GameUpdateCount - _triedTick;
			if (p.eocHit >= 0 && dt <= 20)
			{
				_watch = false; Bounces++;
				Last = $"弹开 {(p.eocHit < Main.maxNPCs ? Main.npc[p.eocHit].TypeName : "?")}";
				DiagLog.Write($"[dashparry] 撞上 {Last},无敌{p.immuneTime}帧 第{Bounces}次/{Tries}");
				return;
			}
			if (p.statLife < _lifeAtTry)
			{
				_watch = false; HitAnyway++;
				DiagLog.Write($"[dashparry] 冲了还是挨打 -{_lifeAtTry - p.statLife}(第{HitAnyway}次/{Tries})");
				return;
			}
			if (dt > 20) { _watch = false; Last = "没碰上"; }
		}

		// 预计几帧后碰上(人的框四边放 4px,同原版冲刺碰撞);不碰 -1
		static int ContactIn(Player p, NPC n, int horizon)
		{
			bool spin = n.type == NPCID.SkeletronHead && n.ai[1] == 1f && n.target == p.whoAmI;
			int hands = spin ? JevariaCombat.DodgePlanner.SkelHands(n) : 0;
			Vector2 c = n.Center;
			for (int k = 0; k <= horizon; k++)
			{
				Vector2 pp = p.position + p.velocity * k;
				if (k > 0)
				{
					if (spin)
					{
						Vector2 d = pp + p.Size * 0.5f - c;
						float len = d.Length();
						if (len > 0.01f) c += d * (JevariaCombat.DodgePlanner.SkelSpinSpeed(len, hands) / len);
					}
					else c += n.velocity;
				}
				var pr = new Rectangle((int)pp.X - 4, (int)pp.Y - 4, p.width + 8, p.height + 8);
				var nr = new Rectangle((int)(c.X - n.width * 0.5f), (int)(c.Y - n.height * 0.5f), n.width, n.height);
				if (pr.Intersects(nr)) return k;
			}
			return -1;
		}

		public static string StatusJson() => $"{{\"enabled\":{(Enabled ? "true" : "false")},\"all_fights\":{(AllFights ? "true" : "false")},\"dash_at\":{DashAt},\"tries\":{Tries},\"bounces\":{Bounces},\"hit_anyway\":{HitAnyway},\"last\":\"{HttpServerSystem.JsonEscPublic(Last)}\"}}";
	}
}
