// /state 的一帧快照:StateSnapshotPlayer 在主线程填,StateSerializer 在 HTTP 线程读成 JSON。
// 这里只放数据,不放逻辑。字段名和类型被填数据的一方按名字引用,改名会断;
// 字段的先后不影响 JSON(输出顺序由 StateSerializer 决定),这里按用途分组写。
namespace AiTerra
{
	// ── 顶层 ──────────────────────────────────────────────
	public sealed class Snapshot
	{
		public long Tick;
		public bool WalkToEdgeDone;

		// 几块固定区域:默认就有一份空的,序列化时不用判空
		public PlayerSnapshot Player = new();
		public WorldSnapshot World = new();
		public CameraSnapshot Camera = new();
		public EquipmentSnapshot Equipment = new();
		public MovementSnapshot Movement = new();

		// 列表类:默认长度 0(不是 null),没东西就输出 []
		public BuffEntry[] Buffs = [];
		public EnemyEntry[] Enemies = [];
		public TownNpcEntry[] TownNpcs = [];
		public WorldObjectEntry[] Objects = [];
		public DroppedItemEntry[] DroppedItems = [];
		public DetectedTileEntry[] DetectedTiles = [];
		public AvailableRecipeEntry[] AvailableRecipes = [];
		public string[] NearbyStations = [];   // 站着就能合成的(原版 adjTile)
		public StationSpot[] StationsAround = [];   // 4.7:35 格内每类最近的一个,要走过去才能用

		// 方块窗口默认没有;null 时 JSON 里整段 tiles 不写
		public TileWindowSnapshot Tiles = null;
	}

	// ── 人物 ──────────────────────────────────────────────
	public sealed class PlayerSnapshot
	{
		public int Hp, MaxHp, Mana, MaxMana, Defense;
		public float PosX, PosY, VelX, VelY, Width, Height;
		public bool OnGround, InLiquid;
		public string Direction = "right";
		public string Biome = "forest";

		// 11-19 克 bug 19:刷魂分不清洞穴层/地下层。Layer 按原版 Zone*Height 算(sky/surface/underground/cavern/hell),
		// 层线是联机时服务器发来的那两个;Zones 列出所有为真的 Zone(biome 只有一个,看不出「丛林+洞穴层」)
		public string Layer = "surface";
		public int WorldSurface, RockLayer;
		public string[] Zones = [];

		// 召唤栏位:用了几个 / 最多几个
		public int MinionSlots, MaxMinionSlots;

		// Coins 只算身上(背包+钱币栏),单位铜币;MoneyTotal 连存钱罐/保险箱/护卫熔炉/虚空袋一起算,原版买东西就从这些里扣
		public int Coins;
		public long MoneyTotal;

		// 有人报「没戴盾却往前冲」:把 dashType 原样给出来(0 无、1 克苏鲁之盾、2 忍者装备、3 日耀盾…),
		// DashDelay 是冲刺冷却帧数,大于 0 就是刚冲过
		public int DashType, DashDelay;
	}

	// 玩家抬头就看得到的世界状态:昼夜、天气、事件、进度。夜里/血月/困难模式下该干什么完全不同
	public sealed class WorldSnapshot
	{
		public bool DayTime, Raining, Sandstorm, Hardmode, BloodMoon, Eclipse;
		public double Time;   // Main.time 原值:本段白天/黑夜过了多少帧
		public string Clock = "";   // 24 小时制,"19:30"
		public float RainIntensity;

		public bool DownedEyeOfCthulhu, DownedSkeletron, DownedWallOfFlesh;
		public bool DownedEvilBoss;   // 世界吞噬怪 / 克苏鲁之脑 任一个

		// 正在进行的事件,几个同时有就取 Events 里排第一的(按危险程度排好)。
		// 取值:"" frost_moon pumpkin_moon old_ones_army goblin_army frost_legion pirates martians eclipse lunar_pillars blood_moon slime_rain
		public string[] Events = [];
		public string ActiveEvent = "";
		public int EventWave;   // 只有南瓜月/霜月有波数,其他为 0
		public string EventProgressJson = "null";   // 11-28 G5:事件进度条,已经是 JSON;没事件就是字面 null
	}

	public sealed class CameraSnapshot
	{
		public float ScreenPosX, ScreenPosY, Zoom;
		public int ScreenWidth, ScreenHeight;
	}

	public sealed class MovementSnapshot
	{
		public float Gravity, JumpSpeed, MaxRunSpeed, AccRunSpeed;
		public int JumpHeight, WingTimeMax, ExtraJumps, LavaTime;
		public bool LavaImmune, NoFallDmg;
	}

	// ── 背包和装备 ────────────────────────────────────────
	public sealed class EquipmentSnapshot
	{
		public HotbarSlot HeldItem = new();
		public int SelectedSlot;

		// 各区格数固定:热键栏 10、背包 40、穿戴 10(armor[0..9],护甲+饰品,不含时装)、钱币 4、弹药 4;
		// SlotPositions 是 0~57 每格的屏幕位置
		public HotbarSlot[] Hotbar = new HotbarSlot[10], Inventory = new HotbarSlot[40], Worn = new HotbarSlot[10];
		public HotbarSlot[] Coins = new HotbarSlot[4], Ammo = new HotbarSlot[4];
		public SlotPosition[] SlotPositions = new SlotPosition[58];

		// 0~49 里有几格空着。items 只列非空格,11-08 直播时肥鱼数「名字为空」的格子永远数出 0,以为包满了,所以单给一个数
		public int FreeSlots;
		public bool InventoryOpen, ChestOpen, SmartCursor;
	}

	public sealed class HotbarSlot
	{
		public int CreateTile = -1;   // 不能放置的物品是 -1
		public string Category = "misc";
		// Prefix 是词条,没有就空;带词条的全名是「词条 + 空格 + Name」
		public string Name = "", Prefix = "";
		public bool Consumable;
		public int Id, Stack, Damage, Pick, Axe, Hammer;
	}

	public sealed class SlotPosition
	{
		public int X, Y;
	}

	public sealed class BuffEntry
	{
		public string Name = string.Empty;
		public int Id;
		public float TimeLeft;   // 剩余帧数
	}

	// ── 周围的东西 ────────────────────────────────────────
	public sealed class EnemyEntry
	{
		public int WhoAmI, Type, Hp, MaxHp;
		public string Name = "";
		public bool Boss;
		public float PosX, PosY, VelX, VelY, Width, Height;
		public float ScreenX, ScreenY;
	}

	public sealed class TownNpcEntry
	{
		public int WhoAmI, Type;
		public string Name = "", DisplayName = "";
		public float PosX, PosY;
		public bool Homeless;
	}

	public sealed class DroppedItemEntry
	{
		public int WhoAmI, Type, Stack;
		public string Name = "";
		public float PosX, PosY;
		// 11-08 直播:boss 掉的魂排在一堆凝胶铜币后面,肥鱼只看了前十几个就以为「掉落消失了」。
		// 所以带上格坐标、稀有度、距离、是不是怪掉的,列表按 怪掉的 > 稀有 > 近 排好再给
		public int TileX, TileY, Rare, Dist;
		public bool Loot;
	}

	public sealed class WorldObjectEntry
	{
		public int Type, TileX, TileY;
		public string Name = "";
		public float PosX, PosY;
		public int Height;   // 0 = 不输出
	}

	public sealed class DetectedTileEntry
	{
		public string Name = "";
		public int TileX, TileY, RelX, RelY;
	}

	// 4.7:工作台在哪。nearby_stations 只说「现在够得着」的,要走过去找就看这个
	public sealed class StationSpot
	{
		public string Kind = "";
		public int X, Y, Dist;
	}

	public sealed class AvailableRecipeEntry
	{
		public int ItemId, ResultStack;
		public string ItemName = "";
		public IngredientEntry[] Ingredients = [];
	}

	public sealed class IngredientEntry
	{
		public string Name = string.Empty;
		public int Count;
	}

	// ── 方块窗口(按行游程压缩) ──────────────────────────
	public sealed class TileWindowSnapshot
	{
		public TileRun[][] Rows;   // 每行若干段,每段 = 连续 Count 格同类型同标志
		public int OriginTileX, OriginTileY, Width, Height;
	}

	// SFlags 位:0 有块 1 实心 2 水 3 岩浆 4 蜂蜜 5 微光 6 平台(solidTop)
	public struct TileRun
	{
		public ushort Type;
		public byte SFlags;
		public ushort Count;
	}
}
