using System;
using System.Collections.Generic;
using System.ComponentModel;
// 只取这一个:整个 DataAnnotations 命名空间里也有 Range,会和 tML 的 Range 撞名
using StringLengthAttribute = System.ComponentModel.DataAnnotations.StringLengthAttribute;
using System.Reflection;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace AiTerra
{
	// 背板覆盖:每个 boss 一条。开局由 BossBook.Seed 自动补齐,HowItFights 留空 = 用代码里自带那段
	public class BossOverride
	{
		// 自动填的 boss 标识,别手改:改得对不上这一条就悄悄不生效
		[DefaultValue("")] public string Boss = string.Empty;

		[DefaultValue(true)] public bool Enabled = true;

		// 留空 = 用代码自带的打法
		[StringLength(4000), DefaultValue("")]
		public string HowItFights = string.Empty;

		public override string ToString()
		{
			string name = string.IsNullOrWhiteSpace(Boss) ? "?" : Boss;
			return Enabled ? name : name + " [off]";
		}
	}

	// 只影响本机(覆盖层、自己身上的 buff、自己脚下的地形),所以是 ClientSide。
	// 字段名/默认值就是 AiTerra_Config.json 的格式,改名会让老配置读不回来;字段顺序 = 配置页顺序
	public class Config : ModConfig
	{
		// 全模组读配置都走这一个实例
		public static Config I
		{
			get { return ModContent.GetInstance<Config>(); }
		}

		public override ConfigScope Mode
		{
			get { return ConfigScope.ClientSide; }
		}

		// 这个窗口归 AI 管(联机时只有 AI 客户端开;主播自己的窗口关着)
		[DefaultValue(false)] public bool AiClient = false;

		// ---- Assist ----
		// 11-06 主播定默认开:切走窗口也照常跑、照常出声;关了就是原版的单机失焦暂停
		[Header("Assist"), DefaultValue(true)]
		public bool RunInBackground = true;

		// 11-17 主播定默认关:直播共享窗口时不画游戏光标,点击不受影响(Infra/HideCursor.cs)
		[DefaultValue(false)] public bool HideCursor = false;

		// 隐藏光标时连手上抓的物品、指着箱子时的小图标也不画;机械尺/方块网格不在此列
		[DefaultValue(true)] public bool HideCursorItems = true;

		// 隐藏时换成 Windows 系统光标给主播自己看;OBS 不勾"捕获光标"观众就看不到
		[DefaultValue(true)] public bool HideCursorShowSystemCursor = true;

		// 11-12 主播:联机时每个人头上标名字(自己也标),单机不画
		[DefaultValue(true)] public bool NameTags = true;

		// 11-06:钱过 10 金、手上没活、宠物在旁边,就开宠物存钱
		[DefaultValue(true)] public bool AutoBankCoins = true;

		// 11-30 传奇档 bug 4:拾取开关以前初值写死 false,一晚上的掉落全躺地上。
		// 这一项只定开游戏时的初值;/loot 改的只算这局,不写回。人工模式和主播窗口本来就不捡
		[DefaultValue(true)] public bool AutoLoot = true;

		// 复活 2 秒后清身边 60 格墓碑(夜里/附近有怪不清)。要留墓地种阿比盖尔之花就关;
		// /clear_graves {"auto":false} 也会写回这里(11-23)
		[DefaultValue(true)] public bool AutoClearGraves = true;

		// 赶路骑疾旋鼬(11-23)。出事时 /chillet {"nav":false} 一键关并写回,重启后仍是关
		[DefaultValue(true)] public bool ChilletNav = true;

		// 地表也骑(11-23 主播:能钩跑先钩跑,钩不了才骑)。关 = 只在地下骑,/chillet {"only_under":true} 写回
		[DefaultValue(true)] public bool ChilletSurface = true;

		// 把运行中改过的开关存回 AiTerra_Config.json。tML 的 ConfigManager.Save 不公开,只能反射调;
		// 存失败也不影响本局已经生效的值
		public static bool Persist()
		{
			var cfg = I;
			if (cfg == null) return false;
			const BindingFlags anyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
			try
			{
				MethodInfo save = typeof(ConfigManager).GetMethod("Save", anyStatic, null, new[] { typeof(ModConfig) }, null);
				save?.Invoke(null, new object[] { cfg });
				return save != null;
			}
			catch (Exception ex)
			{
				DiagLog.Write("[config] 存配置失败: " + (ex.InnerException ?? ex).Message);
				return false;
			}
		}

		// 默认关:没人下令就改人家世界的地形不合适
		[DefaultValue(false)] public bool FreezeLavaUnderFeet = false;

		[DefaultValue(false)] public bool AlwaysGillsAndShine = false;

		// ---- Nav ----
		// 旧规划器专用(12-04 已删),留着只为老配置文件照样能读
		[Header("Nav"), DefaultValue(false)]
		public bool AvoidDanger = false;

		// 默认关:会自己挥武器,和放置/挖掘抢手
		[DefaultValue(false)] public bool FightBack = false;

		// 默认关:boss 战自己躲冲撞,要抢走/跳,和寻路互斥
		[DefaultValue(false)] public bool DodgeBoss = false;

		[DefaultValue(true)] public bool AimAhead = true;

		// 补齐缺的 boss 条目再让覆盖生效;返回新补了几条
		internal static int LoadPlaybook(List<BossOverride> book)
		{
			int had = book.Count;
			BossBook.Seed(book);
			BossBook.SetOverrides(book);
			return book.Count - had;
		}

		// 关掉就不给 Jev 任何 boss 背板,只剩场地和通用字段 —— 用来量背板到底值多少
		[DefaultValue(true)] public bool BossKnowledge;

		// 打法是一整段话,挤在列表一行里没法读写,所以单开一页
		[SeparatePage] public List<BossOverride> BossPlaybook = new();

		// ---- Debug ----
		[Header("Debug"), DefaultValue(true)]
		public bool ShowOverlay;

		// A* 轨迹/探索点最密、最挡画面,单独一个开关
		[DefaultValue(false)] public bool ShowPlannerTrails = false;

		// 走位调试面板(Jev/Debug/PlannerDebugHud.cs)。位置、折叠由面板拖动/点击后自己写回,
		// 坐标是 UI 逻辑单位(屏幕像素 / UIScale),指面板左上角。11-12 主播:默认不显示
		[DefaultValue(false)] public bool ShowPlannerDebugHud = false;

		[DefaultValue(true)] public bool PlannerHudCollapsed = true;

		[Range(0, 8000), DefaultValue(20)] public int PlannerHudX = 20;

		[Range(0, 8000), DefaultValue(260)] public int PlannerHudY = 260;

		// 上次真正套用过的 AutoLoot。OnChanged 很多时候是别的项触发的(/chillet 存配置、主播改别的),
		// 只有这一项真变了才去动拾取开关,免得冲掉本局 /loot 设的值
		static bool? _lootSeen;

		public override void OnChanged()
		{
			ApplyAssist();
			ApplyNavAndFight();
			ApplyDebug();
		}

		void ApplyAssist()
		{
			BackgroundRun.Enabled = RunInBackground;
			global::AiTerra.HideCursor.Apply(HideCursor, HideCursorItems, HideCursorShowSystemCursor);
			global::AiTerra.NameTags.Enabled = NameTags;
			AutoCoinBank.Enabled = AutoBankCoins;

			bool lootUnchanged = _lootSeen.HasValue && _lootSeen.Value == AutoLoot;
			if (!lootUnchanged)
			{
				_lootSeen = AutoLoot;
				LootPickup.SetEnabled(AutoLoot, "配置 AutoLoot=false");
				// 开局就是关的:清掉关闭时刻,OffText 会显示「配置 AutoLoot=false」
				if (AutoLoot == false) LootPickup.OffSinceMs = 0;
			}

			Harvest.AutoGraves = AutoClearGraves;
			global::AiTerra.Chillet.UseNav = ChilletNav;
			global::AiTerra.Nav.Game.NavRunner.ChilletOnlyUnder = ChilletSurface == false;
		}

		void ApplyNavAndFight()
		{
			// AvoidDanger 不再接任何开关(旧规划器 12-04 已删)
			BossBook.UseKnowledge = BossKnowledge;
			Dodge.Enabled = DodgeBoss;
			Combat.UseLead = AimAhead;
			Combat.Enabled = FightBack;
			// 这里也得补一次:PostSetupContent 之后 OnChanged 还会再来一次,那次列表是空的,
			// 不补就把刚铺好的二十几条又清成 0
			LoadPlaybook(BossPlaybook);
		}

		void ApplyDebug()
		{
			PathVisSystem.Enabled = ShowOverlay; PathVisSystem.ShowPlanner = ShowPlannerTrails;
			Jev.Debugging.PlannerDebugHudSystem.Enabled = ShowPlannerDebugHud;
			Jev.Debugging.PlannerDebugHudSystem.LoadLayout(PlannerHudX, PlannerHudY, PlannerHudCollapsed);
		}
	}

	// 背板必须等到 PostSetupContent 才铺:ContentSamples 在 SetupContent 之后才初始化(ModContent.cs:513),
	// 而 ModConfig.OnLoaded 比 Mod.Load 还早,那时 boss 列表是空的
	public class BossPlaybookSeeder : ModSystem
	{
		public override void PostSetupContent()
		{
			Config cfg = Config.I;
			if (cfg is null)
			{
				DiagLog.Write("[bossbook] PostSetupContent 时 Config.I 还是空的,没铺成");
				return;
			}
			int added = Config.LoadPlaybook(cfg.BossPlaybook);
			DiagLog.Write($"[bossbook] 铺了 {added} 条,现在共 {cfg.BossPlaybook.Count} 条");
		}
	}
}
