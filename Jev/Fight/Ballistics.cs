using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【会往下坠的弹幕怎么瞄】(11-06 主播:黄金雨的准度要单独调)。
	// 以前一律对着怪的中心(再加直线提前量)瞄,黄金雨是一股往下坠的水流,远一点就从怪脚下过去了。
	// 参数是在测试存档里用 /debug_shot_trace 量的,不是记忆:
	//   黄金雨(弹幕 280,aiStyle 12,extraUpdates 2):每步按 velocity 走,一帧 3 步;出手速度 = shootSpeed(10)每步;
	//   前 4 步(ai[0] 数到 4)不坠,之后每步 vy += 0.075。平着打 20 格外,落差一格半以上;斜着打能飞 60 多格。
	// 解法:往目标上方抬高"飞到那里时坠下去的量",迭代几次(飞行步数跟方向有关);目标会动就按飞行帧数外推
	public static class Ballistics
	{
		readonly record struct Arc(float G, int Delay);

		static readonly Dictionary<int, Arc> Table = new()
		{
			[ProjectileID.GoldenShowerFriendly] = new Arc(0.075f, 4),
		};

		// 外推最多这么多帧,和 Combat/BossFire 的直线提前量一个量级(怪会拐弯)
		const float MaxLeadFrames = 20f;

		// 【普通箭也坠】(主播 11-12:"瞄准偏上一点点")。原版 AI_001 通用箭:每次更新 ai0+1,数到 15 之后每次更新 vy += 0.1
		// (特殊写法的几种箭另算,这里不细分)。幻影弓 20 格外打头顶,不抬就从下面过去
		static readonly Arc ArrowArc = new(0.1f, 15);
		public static bool AimArrows = true;
		// 代达罗斯的箭从屏幕上方落到光标要几十帧,目标在这段时间里会挪:按实测速度往前带这么多帧
		const float DaedalusLeadFrames = 25f;

		// 这把武器打出去的弹幕会坠:瞄准点(让弹幕落到目标身上);不会坠返回 null,调用方照旧。targetVel = 目标实测速度
		public static Vector2? Aim(Player p, Item weapon, NPC target) => Aim(p, weapon, target, target.velocity);

		public static Vector2? Aim(Player p, Item weapon, NPC target, Vector2 targetVel)
		{
			if (weapon == null || weapon.IsAir || weapon.shoot <= ProjectileID.None) return null;
			// 【代达罗斯风暴弓】(11-18 主播点名优化):原版箭从天上往光标那一点落(Player.Shoot 里在光标上方生成),
			// 不是从人这里射出去,不能按抛物线往上抬 —— 抬了箭全落在目标头顶上。直接瞄目标,按下落时间往前带一点
			if (weapon.type == ItemID.DaedalusStormbow) return target.Center + targetVel * DaedalusLeadFrames;
			// 【蓄力法杖(冰川之牙)】按满蓄那一发瞄:每步 15px、一帧 3 步、每步坠 0.025(见 Port145Weapons.ChargeShot)。
			// 物品上的出手速度 4 是没蓄的,拿它算提前量会推到怪前面老远;出手点在手前 40px,差这点不管
			if (Port145Weapons.ChargeShot(weapon.type))
				return Solve(p.Center, target.Center, targetVel, Port145Weapons.ChargeSpeed, Port145Weapons.ChargeSteps, new Arc(Port145Weapons.ChargeGravity, 0));
			int type = weapon.shoot;
			float speed = weapon.shootSpeed;
			if (weapon.useAmmo > AmmoID.None && !p.PickAmmo(weapon, out type, out speed, out _, out _, out _, true)) return null;
			// 幻影弓这类手持弓:PickAmmo 给的是手上那张弓的弹幕,真正飞出去的是箭 → 用最近实际射出的箭的类型和出手速度
			bool arrowWeapon = weapon.useAmmo == AmmoID.Arrow;
			if (arrowWeapon && !(ContentSamples.ProjectilesByType.TryGetValue(type, out var s0) && s0.arrow) && BossFire.LastArrowType > 0)
				type = BossFire.LastArrowType;
			Arc arc;
			if (Table.TryGetValue(type, out var a)) arc = a;
			else if (AimArrows && ContentSamples.ProjectilesByType.TryGetValue(type, out var sp) && sp.arrow && sp.aiStyle == 1) arc = ArrowArc;
			else return null;
			if (BossFire.ShotSpeedSeen.TryGetValue(type, out float seen) && seen > 0.5f) speed = seen;
			if (speed <= 0.01f) return null;
			int steps = ContentSamples.ProjectilesByType.TryGetValue(type, out var proj) ? proj.extraUpdates + 1 : 1;
			return Solve(p.Center, target.Center, targetVel, speed, steps, arc);
		}

		static Vector2 Solve(Vector2 origin, Vector2 target, Vector2 targetVel, float speed, int steps, Arc arc)
		{
			Vector2 goal = target;
			Vector2 dir = goal - origin;
			if (dir.LengthSquared() < 1f) return target;
			dir.Normalize();
			for (int k = 0; k < 6; k++)
			{
				Vector2 d = goal - origin;
				// 飞到目标要几步:按水平分量算;几乎竖直时按直线距离
				float vx = MathF.Abs(dir.X) * speed;
				float u = vx > 1f ? MathF.Abs(d.X) / vx : d.Length() / speed;
				float n = MathF.Max(0f, u - arc.Delay);
				float fall = arc.G * n * (n + 1f) / 2f;
				Vector2 want = d - new Vector2(0f, fall);
				if (want.LengthSquared() > 1f) dir = Vector2.Normalize(want);
				goal = target + targetVel * MathF.Min(u / steps, MaxLeadFrames);
			}
			// 原版按"光标减人中心"定方向,离多远都一样;给远一点,准星不贴着人
			return origin + dir * MathF.Max(96f, (goal - origin).Length());
		}
	}
}
