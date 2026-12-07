using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【手雷】(11-30 主播:"添加手雷的使用,适配一下")。以前消耗品一律不进轮换(WeaponRotation.Fits),手雷从来不扔。
	// 认哪些:消耗品、有伤害、不用弹药、射出去的是原版爆炸物(ProjectileID.Sets.Explosive 或 aiStyle 16)——
	//   手雷、粘性手雷、弹力手雷、蜜蜂手雷这些。炸弹/雷管/粘性炸弹物品伤害是 0(会炸方块),不算。
	// 原版行为(tML 1.4.4.9 反编译,Projectile.cs):
	//   - AI_016(50002):手雷(30)、粘性(397)、弹力(517)、快乐手雷(588)这几种飞满 10 帧、别的(蜜蜂手雷 183)飞满 5 帧后每帧 vy += 0.2,
	//     一帧走一步;出手速度就是物品的 shootSpeed(手雷 5.5),平地扔 45° 大约 14 格。
	//   - 碰到怪就炸(爆炸框 Resize(128,128),49955);碰到方块会弹/粘,这里一律当没扔中(弹道里碰到实心块就换个角度)。
	//   - BombsHurtPlayers(13885):aiStyle 16 / Explosive 的友方弹幕炸到自己照样掉血 → 爆炸框碰到人(再留 SelfMarginPx)就不扔。
	// 怎么扔:
	//   - 每 3° 一个角度模拟抛物线(目标按当前速度外推,最多 20 帧),取最早碰到目标的那个;墙挡住、够不着就不扔;
	//   - 每帧伤害 = 伤害 × 爆炸框里能炸到的怪数 / 出手动画帧数,比这一下轮换挑出来的武器(WeaponRotation.LastRate)高才扔,
	//     轮换一把都打不到时有解就扔;
	//   - 爆炸框里有不能打死的怪(火星探测器、岩浆上方的巫毒恶魔,见 Combat.KeepAlive)就不扔;
	//   - 背包里有、热键栏没有:换上热键栏(只占空格/杂物格,不挤武器工具)。
	// /combat_tune {"grenade":false} 关,{"grenade_keep":N} 留 N 个不扔(默认 0)
	public static class Grenades
	{
		public static bool On = true;
		public static int Keep = 0;
		public static string Last = "";
		const float SelfMarginPx = 24f;
		const float ExplodeHalf = 64f;
		const int MaxFrames = 100, MaxLeadFrames = 20, AngleStep = 3;
		const float MaxCells = 30f;
		const ulong CacheTicks = 4;   // 一次模拟 120 个角度,4 帧内同一目标复用

		public static bool IsGrenade(Item it)
		{
			if (it == null || it.IsAir || !it.consumable || it.damage <= 0 || it.shoot <= ProjectileID.None || it.useAmmo > AmmoID.None || it.ammo > AmmoID.None) return false;
			if (it.createTile >= 0 || it.createWall >= 0) return false;
			if (!ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr) || !pr.friendly) return false;
			return pr.aiStyle == ProjAIStyleID.Explosive || it.shoot < ProjectileID.Sets.Explosive.Length && ProjectileID.Sets.Explosive[it.shoot];
		}

		// 原版 AI_016 里这几种飞满 10 帧才开始坠,别的 5 帧
		static int FallDelay(int projType) => projType is 30 or 397 or 517 or 588 or 681 or 779 or 783 or 862 or 863 ? 10 : 5;

		// 这一下的解:缓存同一目标同一帧
		struct Sol { public bool Ok; public Vector2 Aim; public int Frames, Count; public float Rate; public string Why; }
		static Sol _sol; static int _solNpc = -1, _solSlot = -1; static ulong _solTick;

		// Combat / BossFire 调:要扔就返回手雷所在的热键栏格子,不扔返回 -1。bestSlot/bestRate = 轮换刚挑出来的那把和它的每帧伤害
		public static int Pick(Player p, NPC target, int bestSlot, float bestRate)
		{
			if (!On || target == null || !target.active || p.itemAnimation > 0) return -1;
			int slot = Find(p);
			if (slot < 0) return -1;
			var s = Solve(p, slot, target);
			if (!s.Ok) { Last = s.Why; return -1; }
			if (bestSlot >= 0 && s.Rate <= bestRate) { Last = $"不如 {p.inventory[bestSlot].Name}(手雷每帧 {s.Rate:0.00} ≤ {bestRate:0.00})"; return -1; }
			if (slot >= 10)
			{
				int hb = PlaceAction.HomeSlot(slot, force: false);
				if (hb < 0) { Last = "热键栏没空位"; return -1; }
				slot = hb;
				_solSlot = slot;
			}
			Last = $"扔 {p.inventory[slot].Name} 炸 {s.Count} 只 {s.Frames} 帧到 每帧 {s.Rate:0.00}" + (bestSlot >= 0 ? $" > {p.inventory[bestSlot].Name} {bestRate:0.00}" : "(别的都打不到)");
			return slot;
		}

		// 正在用(或刚挑中)的是手雷:按模拟出来的抛物线瞄;不是手雷返回 null
		public static Vector2? Aim(Player p, int slot, NPC target)
		{
			if (slot < 0 || slot >= p.inventory.Length || !IsGrenade(p.inventory[slot]) || target == null) return null;
			var s = Solve(p, slot, target);
			return s.Ok ? s.Aim : null;
		}

		static int Find(Player p)
		{
			int best = -1; float bestDamage = 0f;
			for (int i = 0; i < 50; i++)
			{
				var it = p.inventory[i];
				if (!IsGrenade(it) || it.stack <= Keep) continue;
				// 热键栏里的优先(不用换格子),同在热键栏/同在背包按伤害
				float d = p.GetWeaponDamage(it) + (i < 10 ? 10000f : 0f);
				if (d > bestDamage) { bestDamage = d; best = i; }
			}
			return best;
		}

		static Sol Solve(Player p, int slot, NPC target)
		{
			if (Main.GameUpdateCount - _solTick < CacheTicks && _solNpc == target.whoAmI && _solSlot == slot) return _sol;
			_solTick = Main.GameUpdateCount; _solNpc = target.whoAmI; _solSlot = slot;
			return _sol = SolveNow(p, p.inventory[slot], target);
		}

		static Sol SolveNow(Player p, Item it, NPC target)
		{
			var s = new Sol();
			Vector2 origin = p.RotatedRelativePoint(p.MountedCenter);
			if (Vector2.Distance(origin, target.Center) > MaxCells * 16f) { s.Why = "太远"; return s; }
			if (!ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var sample)) { s.Why = "没有弹幕数据"; return s; }
			float speed = it.shootSpeed;
			if (speed <= 0.1f) { s.Why = "出手速度 0"; return s; }
			int w = Math.Max(4, sample.width), h = Math.Max(4, sample.height);
			int delay = FallDelay(it.shoot);
			Vector2 tv = target.velocity;
			int bestF = int.MaxValue; Vector2 bestDir = Vector2.Zero, bestHit = Vector2.Zero;
			for (int deg = -180; deg < 180; deg += AngleStep)
			{
				float a = MathHelper.ToRadians(deg);
				var v = new Vector2(MathF.Cos(a), MathF.Sin(a)) * speed;
				var pos = origin;
				for (int f = 1; f <= MaxFrames && f < bestF; f++)
				{
					if (f > delay) v.Y = MathF.Min(v.Y + 0.2f, 16f);
					pos += v;
					var tl = new Vector2(pos.X - w / 2f, pos.Y - h / 2f);
					if (Collision.SolidCollision(tl, w, h)) break;
					var tc = target.Center + tv * Math.Min(f, MaxLeadFrames);
					var tr = new Rectangle((int)(tc.X - target.width / 2f) - 4, (int)(tc.Y - target.height / 2f) - 4, target.width + 8, target.height + 8);
					if (tr.Intersects(new Rectangle((int)tl.X, (int)tl.Y, w, h)))
					{
						bestF = f; bestDir = new Vector2(MathF.Cos(a), MathF.Sin(a)); bestHit = pos;
						break;
					}
					if (pos.Y > Main.maxTilesY * 16f) break;
				}
			}
			if (bestF == int.MaxValue) { s.Why = "扔不到(够不着或者弹道被挡)"; return s; }
			// 爆炸框会不会炸到自己(人这几帧大概还在原地)
			var boom = new Rectangle((int)(bestHit.X - ExplodeHalf), (int)(bestHit.Y - ExplodeHalf), (int)(ExplodeHalf * 2), (int)(ExplodeHalf * 2));
			var me = p.Hitbox; me.Inflate((int)SelfMarginPx, (int)SelfMarginPx);
			if (boom.Intersects(me)) { s.Why = "离自己太近,会炸到自己"; return s; }
			// 爆炸框里能炸到几只;有不能打死的(火星探测器这类)就不扔
			int count = 0; float weight = 0f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || n.friendly || n.townNPC || n.life <= 0 || n.dontTakeDamage) continue;
				var nc = n.Center + n.velocity * Math.Min(bestF, MaxLeadFrames);
				var nr = new Rectangle((int)(nc.X - n.width / 2f), (int)(nc.Y - n.height / 2f), n.width, n.height);
				if (!boom.Intersects(nr)) continue;
				if (Combat.KeepAlive(n)) { s.Why = $"会炸到不能打死的 {n.TypeName}"; return s; }
				if (n.lifeMax <= 5 && n.damage <= 0) continue;   // 小动物不算数
				count++;
				// 原版专家/大师:爆炸物打世界吞噬怪(13~15)只有 1/5 伤害(Projectile.cs 12846)
				weight += Main.expertMode && n.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail ? 0.2f : 1f;
			}
			if (count <= 0) { count = 1; weight = 1f; }
			int frames = CombinedHooks.TotalAnimationTime(it.useAnimation, p, it) + 1;
			s.Ok = true;
			s.Frames = bestF;
			s.Count = count;
			s.Rate = p.GetWeaponDamage(it) * weight / (float)Math.Max(1, frames);
			s.Aim = origin + bestDir * MathF.Max(96f, Vector2.Distance(origin, target.Center));
			return s;
		}
	}
}
