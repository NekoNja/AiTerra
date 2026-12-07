using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【直播时背包一直开着】,给观众看装备和物品。这里管两件事:
	//
	// 1. HumanHandling:自动插火把、水下照明、自动捕虫原来只要背包开着就停,直播时等于永远不干。
	//    背包开着本身不算人在用。真正不能抢手的是:鼠标上拿着东西(人正在挪物品),
	//    或者开着箱子/存钱罐,或者在和 NPC 打交道(商店、重铸、向导合成都挂在对话上)。
	//    对话不管背包开没开都算:自动捕虫追虫会把人带出对话范围,原版就把对话关了(11-06 测试世界实测过一次)。
	//
	// 2. Hold / Close / Open:和 NPC 说话、关商店、存取宠物存钱罐、打肉山买雷管这些会把背包关掉
	//    (原版对话框和背包不同时开)。动手前记下背包原来开没开,等对话、箱子、商店都结束了再开回去。
	//    【只开回去,不替人关】:原来关着、我们中途开了的,照旧开着,和改之前一样。
	public class InventoryUi : ModSystem
	{
		public static bool HumanHandling(Player p) =>
			p.talkNPC != -1 || (Main.playerInventory && (!Main.mouseItem.IsAir || p.chest != -1));

		static bool _held, _wanted;
		static uint _lastHold;
		// 关完至少等这么久再开回去:deepseek 模组的宠物存钱罐要在背包关上之后的 PostUpdate 里才放下宠物、关存钱罐
		const int SettleFrames = 10;

		// 我们要改背包开关之前调。一次交互里调多次只记第一次的原状
		public static void Hold()
		{
			if (Main.gameMenu) return;
			if (!_held) { _held = true; _wanted = Main.playerInventory; DiagLog.Write($"[inv] 记下背包原状:{(_wanted ? "开着" : "关着")}"); }
			_lastHold = Main.GameUpdateCount;
		}

		public static void Close() { Hold(); Main.playerInventory = false; }
		public static void Open() { Hold(); Main.playerInventory = true; }

		// 【死了复活自动开背包】(11-11 主播:"死亡后自动打开背包")。原版死的时候把背包关了,直播要一直开着给观众看。
		// 复活那帧(ModPlayer.OnRespawn)记一下,等 RespawnOpenFrames 帧人站稳了再开,复活当帧开会被原版这一帧的收尾盖掉
		const int RespawnOpenFrames = 10;
		static int _respawnOpen;
		public static void OnRespawn() => _respawnOpen = RespawnOpenFrames;

		// 联机不开(11-13 主播:"死亡自动打开背包也可以关闭,因为双人模式画面太小"):双人直播每个窗口只有半屏,背包一开就挡住一大块
		// 11-14 主播:"直播时候不需要背包常开了" → 默认不开(RespawnOpen=false),要回到老样子发 /inventory_ui {"respawn_open":true}
		public static bool RespawnOpen = false;
		static void TickRespawnOpen(Player p)
		{
			if (!RespawnOpen || Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) { _respawnOpen = 0; return; }
			if (_respawnOpen <= 0 || p == null || !p.active) return;
			if (p.dead) return;
			// 地图全屏、设置菜单这些时候先不开,等关了再开
			if (Main.mapFullscreen || Main.inFancyUI || Main.ingameOptionsWindow) return;
			if (--_respawnOpen > 0) return;
			if (!Main.playerInventory)
			{
				Main.playerInventory = true;
				DiagLog.Write("[inv] 复活了,自动打开背包");
			}
		}

		// 【背包开着 10 秒自动关】(11-14 主播:"背包打开 10 秒后自动关","直播时候不需要背包常开了")。
		// 只数"没人在用"的时间:开着箱子/存钱罐、和 NPC 对话/商店、鼠标上拿着东西、我们自己正 Hold 着(存取、买卖)都不数;
		// 鼠标在背包界面上点了一下(人在整理)就从头数。0 = 不自动关
		public static int AutoCloseSeconds = 10;
		static int _openIdle;
		static void TickAutoClose(Player p)
		{
			// 12-02 主播:真人窗口(Nek)不自动关背包,只管 AI 窗口
			if (AutoCloseSeconds <= 0 || !AgentNetwork.CanAutomate || p == null || !p.active || !Main.playerInventory) { _openIdle = 0; return; }
			bool busy = _held || p.talkNPC != -1 || p.chest != -1 || Main.npcShop > 0 || p.sign != -1 || Main.editSign
				|| !Main.mouseItem.IsAir || PetBank.IsRunning || VoidBag.IsRunning || Main.InReforgeMenu || Main.InGuideCraftMenu
				|| (p.mouseInterface && (Main.mouseLeft || Main.mouseRight));
			if (busy) { _openIdle = 0; return; }
			if (++_openIdle < AutoCloseSeconds * 60) return;
			_openIdle = 0;
			Main.playerInventory = false;
			DiagLog.Write($"[inv] 背包开着 {AutoCloseSeconds} 秒没人用,自动关上");
		}

		public override void PostUpdatePlayers()
		{
			if (!Main.gameMenu) { TickRespawnOpen(Main.LocalPlayer); TickAutoClose(Main.LocalPlayer); }
			if (!_held) return;
			if (Main.gameMenu) { _held = false; return; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (unchecked(Main.GameUpdateCount - _lastHold) < SettleFrames) return;
			// 交互还没完:对话(含商店/重铸)、箱子(含存钱罐,chest=-2)、告示牌。
			// PetBank 在跑也算:小鲸鱼先抱起来、二十多帧后存钱罐才开,这段 chest 还是 -1,不等就提前收尾了,
			// 存钱罐开着时它自己开的背包会被当成原状(11-06 测试世界实测:原来关着,关完存钱罐背包却开着)
			if (p.talkNPC != -1 || p.chest != -1 || Main.npcShop > 0 || p.sign != -1 || Main.editSign || PetBank.IsRunning || VoidBag.IsRunning) return;
			// 这些时候开背包不合适,等过去再说
			if (p.dead || Main.mapFullscreen || Main.inFancyUI || Main.ingameOptionsWindow) return;
			if (_wanted && !Main.playerInventory)
			{
				Main.playerInventory = true;
				DiagLog.Write("[inv] 对话/箱子结束,背包按原样开回去");
			}
			_held = false;
		}

		public override void OnWorldUnload() { _held = false; _respawnOpen = 0; }
	}
}
