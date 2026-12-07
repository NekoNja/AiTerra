using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【AI 不用"按上翻转重力"】(12-05 克:12-04 21:12 三人合计够 10 瓶,重力药水成了无尽增益(PotionPool/更好的体验)。
	// 原版重力药水(gravControl)、重力球(gravControl2)是"按上就翻转重力",而寻路抓绳(RopeRide 抓绳一律按 Up)、掉落时抓绳(ropecatch 按上+右)、
	// 顺绳爬都要按上。日志 108750 #332 去捡家门口绳上 417 行的铜币:抓绳按 Up 把重力翻过来了,铜币吸进来寻路就收工,
	// 人"往天上掉"(vy=-10.01,在绳上看着像往下滑),5 秒从 448 行掉到 211 行;自动拾取接着去捡天上的羽毛、星星,
	// 撞上飞龙一下 263、322,死了两次(当时以为是追落星,把坠落之星加进了 /loot skip——那个不是根因,见 bug 汇总第 8 条)。
	// 寻路、战斗、抓绳全按正常重力算,AI 自己操作的角色就不要这个效果:在原版判"按上翻转"之前把两个开关关掉,
	// 原版那段走到 else 分支,gravDir 自己回 1(已经倒过来的也翻回来)。强制倒重力(forcedGravity:FTW 克脑二阶段那类)原版先判,不受影响。
	// 真人窗口(Nek)、人工接管(Manual)不管:人自己按上就是想翻
	public sealed class NoGravFlip : ModPlayer
	{
		uint _logAt;

		public override void PostUpdateMiscEffects()
		{
			if (Player.whoAmI != Main.myPlayer || Main.dedServ || !AgentNetwork.CanAutomate || Manual.On) return;
			if (!Player.gravControl && !Player.gravControl2) return;
			bool flipped = Player.gravDir < 0f && Player.forcedGravity <= 0;
			Player.gravControl = Player.gravControl2 = false;
			if (flipped || Main.GameUpdateCount - _logAt > 60 * 60 * 10)
			{
				_logAt = Main.GameUpdateCount;
				DiagLog.Write($"[gravflip] 身上有重力药水/重力球,AI 不用按上翻转重力(寻路抓绳要按上){(flipped ? ",已经倒过来的翻回正常" : "")}");
			}
		}
	}
}
