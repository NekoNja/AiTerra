using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【机械骷髅王的炸弹不炸地形】(12-06 主播:传奇档机械骷髅王把战斗平台1 炸得不成样子,12-06 测试档里打一场也从完好炸到 29%)。
	// 原版(tML-1.4.4.9 Projectile.Kill 约 91703 行核对):102 号弹幕「炸弹」(BombSkeletronPrime)只在 for the worthy(传奇档 = getGoodWorld)
	// 且不是颠倒世界时,炸开走 ExplodeTiles(连带墙)炸掉周围的方块。这里拦 Projectile.ExplodeTiles:是 102 就跳过,爆炸伤害、特效照旧。
	// 别的会炸地形的弹幕(玩家的炸弹、雷管、火箭……)一律不动。
	// 联机:敌方弹幕在服务器上 Kill,服务器也装着 AiTerra,钩子在服务器上生效;客户端上同样跳过,不会和服务器对不上。
	// 开关:Enabled 默认开,/prime_bomb {"on":false} 关(不存档,重开游戏回到开);{} 看状态和拦了几次。
	public sealed class PrimeBombGuard : ModSystem
	{
		public static bool Enabled = true;
		public static int Blocked;
		public static string Last = "";

		public override void Load() => On_Projectile.ExplodeTiles += OnExplodeTiles;
		public override void Unload() => On_Projectile.ExplodeTiles -= OnExplodeTiles;

		static void OnExplodeTiles(On_Projectile.orig_ExplodeTiles orig, Projectile self, Microsoft.Xna.Framework.Vector2 compareSpot, int radius, int minI, int maxI, int minJ, int maxJ, bool wallSplode)
		{
			if (Enabled && self.type == ProjectileID.BombSkeletronPrime)
			{
				Blocked++;
				Last = $"{System.DateTime.Now:HH:mm:ss} 挡掉机械骷髅王炸弹炸地形 ({(int)(self.Center.X / 16)},{(int)(self.Center.Y / 16)}) 半径 {radius}";
				if (Blocked <= 3 || Blocked % 50 == 0) { try { DiagLog.Write($"[prime-bomb] {Last} 累计 {Blocked}"); } catch { } }
				return;
			}
			orig(self, compareSpot, radius, minI, maxI, minJ, maxJ, wallSplode);
		}

		public static bool Handles(string path) => path == "/prime_bomb";

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			var hb = (payload ?? "").Replace(" ", "");
			if (hb.Contains("\"on\":false")) Enabled = false;
			if (hb.Contains("\"on\":true")) Enabled = true;
			return (200, "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false") + ",\"blocked\":" + Blocked
				+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\",\"note\":\"传奇档机械骷髅王炸弹(102)不炸方块和墙,伤害照旧;开关不存档\"}");
		}
	}
}
