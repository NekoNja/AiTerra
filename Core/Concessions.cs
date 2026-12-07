using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 环境上的让步:把一些和"能不能跑通"无关的麻烦(料断了、掉进岩浆)从环境里拿掉。
	// 规划器该自己找路、自己判够不够得着,一样不少;这里只是减少噪音,失败了仍然是真失败
	public class Concessions : ModPlayer
	{
		// ---------- 开关和常量(数值别动,很多地方的判据和注释拿它们举例) ----------

		// 总开关:岩浆保护、长手臂这些便利逻辑。保持开
		public static bool Enabled = true;

		// 物资注入:2026-10-29 起默认关,角色得自己在世界里弄物资。
		// 开了的话:木头补到 WoodKeep(房子、平台、家具全靠木头合,断料时现场很难查);开局送一把 StartWeapon,只送一次
		public static bool TopUpWoodOn = false;
		public const int WoodKeep = 9999;
		public static bool GiveWeaponOn = false;
		public const int StartWeapon = 65;

		// 放置距离加成、放/挖用时倍率:都已回到原版(0 和 1)。常量留着,几处判据的注释拿它们举例
		public const int ReachBoost = 0;
		public const float UseTimeMul = 1f;

		// ---------- 超长手臂 ----------
		// 挖和对话的距离以静态的 Player.tileRangeX/Y 为底,只加 blockRange 够不着向导脚下每一列,只能改静态值。
		// 它是全局的,寻路判据也在读,所以开了必须关(WofPrep:BackToGuide 开,Patch 收尾关)。
		// 原版每帧 ResetEffects 会把它打回 5/4,开着期间要每帧重写
		static (int x, int y)? _armBackup;
		public const int LongArm = 30;   // 格

		public static bool LongArmOn => _armBackup.HasValue;

		public static void LongArmBegin()
		{
			if (_armBackup.HasValue) return;   // 已经开着:再存一次会把加长后的 30 当成原值
			_armBackup = (Terraria.Player.tileRangeX, Terraria.Player.tileRangeY);
			StretchArm();
			DiagLog.Write($"[reach] 手臂加长到{LongArm}格(原{_armBackup.Value.x}/{_armBackup.Value.y})");
		}

		public static void LongArmKeep()
		{
			if (_armBackup.HasValue) StretchArm();
		}

		public static void LongArmEnd()
		{
			if (_armBackup is not { } saved) return;
			Terraria.Player.tileRangeX = saved.x;
			Terraria.Player.tileRangeY = saved.y;
			DiagLog.Write($"[reach] 手臂还原到{saved.x}/{saved.y}");
			_armBackup = null;
		}

		static void StretchArm()
		{
			Terraria.Player.tileRangeX = LongArm;
			Terraria.Player.tileRangeY = LongArm;
		}

		// ---------- 岩浆里放方块 ----------
		// 原版放置前会查目标格:方块(tileSolid)沾岩浆直接不让放,平台走 tileLavaDeath。这个检查是私有的,tML 没钩子,
		// 改 tileLavaDeath 对方块没用。但它只在"目标格有岩浆"时拦,所以先把那一格的岩浆抹掉就放得下了;
		// 那格反正马上被方块占住,岩浆没了和被填掉一回事。
		// 不调 Liquid 更新:邻格岩浆会立刻流回来把门又关上
		public static void ClearLavaForPlacement(int wx, int wy)
		{
			// 联机客户端也抹(11-15 直通车下到岩浆湖,井壁全是岩浆格放不下)。拦截在客户端的放置代码里,抹本地就够;
			// 但客户端不发方块包:服务器多半不认客户端改液体,还会把这片发回来,赶在放块之前又盖上岩浆
			if (Main.netMode == NetmodeID.Server || !Enabled) return;
			bool inside = (uint)wx < (uint)Main.maxTilesX && (uint)wy < (uint)Main.maxTilesY;
			if (!inside) return;
			Tile cell = Main.tile[wx, wy];
			if (!IsLavaCell(cell)) return;
			cell.LiquidAmount = 0;
			if (Main.netMode == NetmodeID.SinglePlayer) NetMessage.SendTileSquare(-1, wx, wy, 1);
		}

		// 这件东西放下以后会不会被岩浆烧掉(平台会,方块不会)。抹岩浆只管"放得下",管不了放下以后烧不烧,
		// 所以往上堤自救只能用方块。直接问原版的 tileLavaDeath 表
		public static bool BurnsInLava(string itemSpec)
		{
			int at = PlaceAction.ResolveSlot(itemSpec);
			if (at < 0) return false;
			Item it = Main.LocalPlayer?.inventory[at];
			bool placesTile = it != null && !it.IsAir && it.createTile >= 0;
			return placesTile && Main.tileLavaDeath[it.createTile];
		}

		static bool IsLavaCell(Tile t) => t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava;

		// ---------- 落进岩浆前把液面凝成方块 ----------
		// 掉进去再往上堤很难(人是浮的、深池根本堤不出来),在脚碰到岩浆之前把液面那一行变成方块,人直接站上去。
		// 只管往下掉的情况;横着走进岩浆是寻路的错,别一路走一路凝。
		// 人碰撞箱里不放东西:试过把碰撞箱临时缩成 0 骗过原版检查,人被封进方块后原版挤出会一帧飞出几千格,
		// 所以重叠的格跳过,等人再往下落一点下一帧再凝
		public const int FreezeLookahead = 2;   // 往前看几帧:1 帧来不及(放置有延迟),太多会白凝不需要的格

		public static void FreezeLavaBeneath(Player p)
		{
			if (Main.netMode != NetmodeID.SinglePlayer || !Enabled) return;
			if (p == null || !p.active || p.dead || p.velocity.Y <= 0f) return;

			int blockItem = Unstick.BlockItem(p);
			if (blockItem < 0) return;
			int blockTile = TileOfItem(blockItem);
			if (blockTile < 0) return;

			float feetNow = p.position.Y + p.height;
			int firstCol = (int)(p.position.X / 16f);
			int lastCol = (int)((p.position.X + p.width - 1) / 16f);
			int rowNow = (int)((feetNow - 1) / 16f);
			int rowSoon = (int)((feetNow + p.velocity.Y * FreezeLookahead) / 16f);
			if (rowSoon <= rowNow) return;

			// 一行一行往下看,整行判完再决定(以前列循环里见砖就收工,左脚踩砖右脚悬在岩浆上时漏掉)
			for (int row = rowNow; row <= rowSoon + 1; row++)
			{
				var (floor, lava) = ScanRow(firstCol, lastCol, row);
				if (floor) return;        // 整行都是地,人落在这儿
				if (!lava) continue;      // 还是空气,往下

				// 液面:人跨几列凝几列,只凝一列人会歪着陷进去
				for (int col = firstCol; col <= lastCol; col++)
				{
					if (!Predicates.InBounds(col, row)) continue;
					var cell = Main.tile[col, row];
					if (cell.HasTile || !IsLavaCell(cell) || BodyOverlaps(p, col, row)) continue;
					if (!SpendOne(p, blockItem)) break;   // 料用完了,凝几列算几列
					Solidify(col, row, blockTile);
				}
				DiagLog.Write($"[lava-freeze] 落点({firstCol}..{lastCol},{row})是岩浆面,vy={p.velocity.Y:0.##} → 就地凝成方块");
				return;
			}
		}

		// 这一行:是不是每列都有方块(出界的列不算数),有没有空着的岩浆格
		static (bool floor, bool lava) ScanRow(int firstCol, int lastCol, int row)
		{
			bool floor = true, lava = false;
			for (int col = firstCol; col <= lastCol; col++)
			{
				if (!Predicates.InBounds(col, row)) continue;
				var t = Main.tile[col, row];
				if (t.HasTile) continue;
				floor = false;
				lava |= IsLavaCell(t);
			}
			return (floor, lava);
		}

		// 原地换成一整块(不是半砖、不带斜坡),液体清空,再按原版规则重算贴图并广播
		static void Solidify(int col, int row, int tileType)
		{
			Tile cell = Main.tile[col, row];
			cell.TileType = (ushort)tileType;
			cell.HasTile = true;
			cell.IsHalfBlock = false;
			cell.Slope = SlopeType.Solid;
			cell.LiquidAmount = 0;
			WorldGen.SquareTileFrame(col, row);
			NetMessage.SendTileSquare(-1, col, row, 1);
		}

		// 和原版 Collision.EmptyTile 一样的矩形相交判定
		static bool BodyOverlaps(Player p, int x, int y)
		{
			float cellLeft = x * 16f, cellTop = y * 16f;
			bool xHit = p.position.X < cellLeft + 16f && cellLeft < p.position.X + p.width;
			bool yHit = p.position.Y < cellTop + 16f && cellTop < p.position.Y + p.height;
			return xHit && yHit;
		}

		// 真从背包里扣一个(凭空造方块的话,"料够不够"永远暴露不出来)
		static bool SpendOne(Player p, int itemId)
		{
			int from = FindSlot(p, 58, it => it.type == itemId && it.stack > 0);
			if (from < 0) return false;
			Item stack = p.inventory[from];
			if (--stack.stack <= 0) stack.TurnToAir();
			return true;
		}

		static int TileOfItem(int itemId)
			=> ContentSamples.ItemsByType.TryGetValue(itemId, out Item sample) ? sample.createTile : -1;

		// 背包前 limit 格里第一个满足条件的非空物品,没有返回 -1
		static int FindSlot(Player p, int limit, System.Func<Item, bool> match)
		{
			int end = System.Math.Min(limit, p.inventory.Length);
			for (int i = 0; i < end; i++)
			{
				Item it = p.inventory[i];
				if (it != null && !it.IsAir && match(it)) return i;
			}
			return -1;
		}

		// 前 50 格(不含钱币/弹药栏)里第一个空格
		static int EmptySlot(Player p)
		{
			int end = System.Math.Min(50, p.inventory.Length);
			for (int i = 0; i < end; i++)
				if (p.inventory[i] == null || p.inventory[i].IsAir) return i;
			return -1;
		}

		// ---------- 每帧 ----------

		public override void PostUpdateEquips()
		{
			if (Enabled) Player.blockRange += ReachBoost;
		}

		public override void PostUpdate()
		{
			if (!AgentNetwork.CanAutomate || Player.whoAmI != Main.myPlayer || !Enabled) return;
			if (TopUpWoodOn) TopUpWood();
			if (GiveWeaponOn) GiveWeapon();
		}

		static Player LivePlayer()
		{
			Player me = Main.LocalPlayer;
			return me != null && me.active ? me : null;
		}

		static bool _weaponGiven;
		public static void ResetWeaponGrant() => _weaponGiven = false;

		static void GiveWeapon()
		{
			if (_weaponGiven || LivePlayer() is not { } p) return;
			if (FindSlot(p, 58, it => it.type == StartWeapon) >= 0) { _weaponGiven = true; return; }
			int free = EmptySlot(p);
			if (free < 0) return;   // 包满,下一帧再试
			var gift = new Item();
			gift.SetDefaults(StartWeapon);
			p.inventory[free] = gift;
			_weaponGiven = true;
			DiagLog.Write($"[concession] 开局武器 {gift.Name}(id{StartWeapon}) 放在第{free}格");
		}

		// 木头补到 WoodKeep:有木头就加到第一摞上,一摞都没有就放进空格
		static void TopUpWood()
		{
			if (LivePlayer() is not { } p) return;
			int firstStack = FindSlot(p, 58, it => it.type == ItemID.Wood);
			int total = 0;
			for (int i = System.Math.Max(firstStack, 0); i < System.Math.Min(58, p.inventory.Length); i++)
			{
				Item it = p.inventory[i];
				if (it != null && !it.IsAir && it.type == ItemID.Wood) total += it.stack;
			}
			int missing = WoodKeep - total;
			if (missing <= 0) return;
			if (firstStack >= 0) { p.inventory[firstStack].stack += missing; return; }
			int free = EmptySlot(p);
			if (free < 0) return;
			var wood = new Item();
			wood.SetDefaults(ItemID.Wood);
			wood.stack = WoodKeep;
			p.inventory[free] = wood;
		}
	}

	// 用时倍率放在 GlobalItem 上:ModPlayer 的倍率只管手里那件,这里所有物品(挖和放)一起管
	public class ConcessionSpeed : GlobalItem
	{
		// 雷管不加速:原版 40 帧一扔,打肉山的距离表按这个节奏定的,加速了距离和血量全对不上
		static float Multiplier(Item item)
			=> !Concessions.Enabled || (item != null && item.type == ItemID.Dynamite) ? 1f : Concessions.UseTimeMul;

		public override float UseTimeMultiplier(Item item, Player player) => Multiplier(item);

		public override float UseAnimationMultiplier(Item item, Player player) => Multiplier(item);
	}
}
