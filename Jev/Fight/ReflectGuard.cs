using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【反弹弹幕时别开枪】(11-29 天顶第 3 期,docs/ZENITH_ADAPT_20261129.md 三)。
	// 原版 Projectile.Damage(Projectile.cs:12276):打中的 NPC reflectsProjectiles 为真、弹幕 CanBeReflected(友方、有伤害、
	// aiStyle 1/2/8/21/24/28/29/131 —— 子弹、箭、投掷物都在里面 —— 或者星星炮 728/955)就 ReflectProjectile 弹回来打自己。
	// FTW(天顶也算)里:克眼转阶段、骷髅王手还在时转圈、世纪之花触手随机、美杜莎时双子转阶段都开 reflectsProjectiles;
	// 还有 NPCID.Sets.ReflectStarShotsInForTheWorthy 里的 boss 一律弹星星炮。射手会自己打自己。
	// 做法:原版处理"使用"前最后一刻(PreItemCheck,所有开火路径都经过这里)看手上武器打出去的弹幕会不会被弹、
	// 瞄准线上有没有正在反弹的怪。会 → 热键栏有不会被弹的武器(鞭子、召唤、近战挥砍、激光类)就换上;没有就这一下不开火
	public static class ReflectGuard
	{
		public static bool Enabled = true;
		public static int Blocked, Swapped;
		static uint _logAt;

		static bool ReflectAi(int aiStyle) => aiStyle is 1 or 2 or 8 or 21 or 24 or 28 or 29 or 131;
		static bool StarShot(int t) => t is ProjectileID.StarCannonStar or ProjectileID.SuperStar;

		// 这件武器这一下真正打出去的弹幕(弓枪按弹药算)
		static int ShotType(Player p, Item it)
		{
			int t = it.shoot;
			if (it.useAmmo > 0 && p.PickAmmo(it, out int at, out _, out _, out _, out _, true)) t = at;
			return t;
		}

		public static bool Reflectable(int projType)
		{
			if (projType <= 0) return false;
			if (StarShot(projType)) return true;
			if (!ContentSamples.ProjectilesByType.TryGetValue(projType, out var s)) return false;
			return s.friendly && !s.hostile && ReflectAi(s.aiStyle);
		}

		static bool Reflects(NPC n, bool star) =>
			n.reflectsProjectiles || ZenithThreats.AlwaysReflects(n) || star && Main.getGoodWorld && n.type < NPCID.Sets.ReflectStarShotsInForTheWorthy.Length && NPCID.Sets.ReflectStarShotsInForTheWorthy[n.type];

		// 从人到瞄准点(再往后延 64px)这条线 24px 以内有没有正在反弹的怪
		static NPC InLine(Player p, Vector2 aim, bool star)
		{
			Vector2 a = p.Center, d = aim - a;
			float len = d.Length();
			if (len < 1f) return null;
			Vector2 b = aim + d / len * 64f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || n.life <= 0 || !Reflects(n, star)) continue;
				var r = n.Hitbox; r.Inflate(24, 24);
				if (Collision.CheckAABBvLineCollision(r.TopLeft(), r.Size(), a, b)) return n;
			}
			return null;
		}

		public static void Frame(Player p)
		{
			if (!Enabled || !p.controlUseItem || p.dead) return;
			var it = p.HeldItem;
			if (it == null || it.IsAir) return;
			if (TntGuard(p, it)) return;
			if (it.damage <= 0) return;
			int t = ShotType(p, it);
			if (!Reflectable(t)) return;
			var n = InLine(p, Main.MouseWorld, StarShot(t));
			if (n == null) return;
			// 挥到一半不能换手,这一下也别按
			int alt = p.itemAnimation == 0 ? Alternative(p) : -1;
			if (alt >= 0)
			{
				p.selectedItem = alt;
				Swapped++;
				Log($"{n.TypeName} 在反弹弹幕,{it.Name} 打出去会弹回来,换 {p.inventory[alt].Name}");
				return;
			}
			p.controlUseItem = false;
			Blocked++;
			Log($"{n.TypeName} 在反弹弹幕,{it.Name} 打出去会弹回来,热键栏没有不怕反弹的武器,先不开火");
		}

		// 【TNT 桶别挥】(11-30 天顶,docs 第 4 期):TNT 桶(654)是 tileCut,近战挥砍(镐、斧也算)碰到就炸,260×260、400 伤害,
		// 原版 WorldGen.cs:42540。只在无陷阱/FTW 世界。挥砍框里有 TNT 桶:换热键栏里不挥的武器,没有就这一下不按
		public static int TntBlocked;
		static bool Swings(Item it) => it.useStyle == ItemUseStyleID.Swing && !it.noMelee;
		public static bool TntInReach(Player p, Item it)
		{
			if (!DigTable.TrapWorld || it == null || !Swings(it)) return false;
			float r = System.Math.Max(it.width, it.height) * p.GetAdjustedItemScale(it) + 24f;
			int x0 = (int)((p.Center.X - r) / 16f), x1 = (int)((p.Center.X + r) / 16f);
			int y0 = (int)((p.Center.Y - r) / 16f), y1 = (int)((p.Center.Y + r) / 16f);
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
				{
					if (!WorldGen.InWorld(x, y)) continue;
					var t = Main.tile[x, y];
					if (t.HasTile && t.TileType == TileID.TNTBarrel) return true;
				}
			return false;
		}
		static bool TntGuard(Player p, Item it)
		{
			if (!TntInReach(p, it)) return false;
			int alt = -1, dmg = 0;
			if (p.itemAnimation == 0 && it.damage > 0)
				for (int i = 0; i < 10; i++)
				{
					var c = p.inventory[i];
					if (c == null || c.IsAir || c.damage <= dmg || Swings(c) || !Combat.Usable(p, i)) continue;
					alt = i; dmg = c.damage;
				}
			if (alt >= 0) { p.selectedItem = alt; Swapped++; Log($"旁边有 TNT 桶,{it.Name} 挥过去会炸,换 {p.inventory[alt].Name}"); return true; }
			p.controlUseItem = false;
			TntBlocked++;
			Log($"旁边有 TNT 桶,{it.Name} 挥过去会炸,先不挥");
			return true;
		}

		// 热键栏里伤害最高、打出去不会被反弹的武器
		static int Alternative(Player p)
		{
			int best = -1, dmg = 0;
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.damage <= dmg || !Combat.Usable(p, i)) continue;
				if (it.shoot > 0 && Reflectable(ShotType(p, it))) continue;
				best = i; dmg = it.damage;
			}
			return best;
		}

		static void Log(string s)
		{
			if (Main.GameUpdateCount - _logAt < 120) return;
			_logAt = Main.GameUpdateCount;
			DiagLog.Write("[reflect] " + s);
		}

		public static string StatusJson() => "{\"on\":" + (Enabled ? "true" : "false") + ",\"blocked\":" + Blocked + ",\"swapped\":" + Swapped + ",\"tnt_blocked\":" + TntBlocked + "}";
	}

	public sealed class ReflectGuardPlayer : ModPlayer
	{
		public override bool PreItemCheck()
		{
			if (Player.whoAmI == Main.myPlayer && AgentNetwork.CanAutomate && !Manual.On) ReflectGuard.Frame(Player);
			return true;
		}
	}

	// 【克脑重力反转】(FTW,NPC.cs:33139 / Player.cs:25203):克脑二阶段(ai[0]<0)时 250 格内的玩家每帧 forcedGravity=10、gravDir=-1,
	// 人往上"掉"。走位规划器、跳跃表都按 gravDir=1 推,这时按它的键只会乱飞;而且 forcedGravity>0 时世界顶上的即死线也生效
	// (Player.cs:22832),露天场地人会一直掉到顶上摔死 —— 要有实心天花板(平台挡不住倒过来的人)。
	// 这里只管:倒过来时不用规划器,只横着和 boss 拉开 KeepCells~FarCells 格,不按跳/上下/钩爪。瞄准在 Cursor.AimPx 里按原版 MouseWorld 翻过来
	public static class GravityFlip
	{
		const int KeepCells = 14, FarCells = 30;
		static bool _on;
		public static bool Active(Player p) => p != null && p.gravDir < 0f;

		public static bool Drive(Player p, NPC boss)
		{
			if (!Active(p)) { if (_on) { _on = false; DiagLog.Write("[gravflip] 重力恢复正常,走位交回规划器"); } return false; }
			if (!_on) { _on = true; DiagLog.Write($"[gravflip] 重力反过来了(克脑二阶段 FTW),不用规划器,只横着拉开距离 {KeepCells}~{FarCells} 格"); }
			p.controlJump = p.controlUp = p.controlDown = p.controlHook = false;
			p.controlLeft = p.controlRight = false;
			if (boss == null) return true;
			float dx = (boss.Center.X - p.Center.X) / 16f;
			float ad = System.Math.Abs(dx);
			if (ad < KeepCells) { if (dx > 0) p.controlLeft = true; else p.controlRight = true; }
			else if (ad > FarCells) { if (dx > 0) p.controlRight = true; else p.controlLeft = true; }
			return true;
		}
	}
}
