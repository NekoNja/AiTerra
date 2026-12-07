using System.Linq;
using Terraria;

namespace AiTerra
{
	// 被真砖挡住的唯一挖法。地狱要塞墙、矿脉、山体横在路上都走这里。
	// 以前 HellDeck 一套、DeckBuilder 漏一套,同一堵墙老路能过新路卡死 —— 判据只能有这一份。
	public static class ClearWay
	{
		// 人身占 3 行,再多 1 行起跳余量:脚上方挖到第 4 行才算清干净
		public const int HeadClear = 4;

		// 挖不动的格只报一次日志,不然每帧刷屏
		static (int x, int y) _hardSeen = (int.MinValue, int.MinValue);

		static int Power(Item it) => it is null || it.IsAir ? 0 : it.pick;

		// 有没有镐。没有的话"挖开"这条路不存在,调用方得另想办法别干等
		public static bool HasPick(Player p) => !(PickSlot(p) < 0);

		// 能用的最好那把镐的槽号,没有 -1。
		// 背包里的也算:新做的镐常落在 10..53,只看热键栏就会"带着镐被判过不去"。
		public static int PickSlot(Player p)
		{
			Item[] bag = p.inventory;
			int hotSlot = -1, hotPow = 0, bagSlot = -1, bagPow = 0;
			for (int s = 0, end = System.Math.Min(54, bag.Length); s < end; s++)
			{
				int pw = Power(bag[s]);
				if (s >= 10)
				{
					if (pw > System.Math.Max(hotPow, bagPow)) (bagSlot, bagPow) = (s, pw);   // 比手上的更好才值得搬
				}
				else if (pw > hotPow) (hotSlot, hotPow) = (s, pw);
			}
			if (bagSlot == -1) return hotSlot;
			// 只有主线程能搬背包。代价图/规划在后台线程也问这个,它们只要知道"有镐",动背包会和主线程撞车写坏
			if (!MainThread.IsCurrent) return bagSlot;
			int home = PlaceAction.HomeSlot(bagSlot);
			DiagLog.Write($"[clearway] 背包槽{bagSlot}有更好的镐(pick={bagPow}),换到热键{home}");
			return home;
		}

		// 挖 (x,y) 一格。开挥了(或上一镐还在挥)返回 true,这一帧交给它;
		// false = 这格我处理不了(不是砖 / 挖不动 / 够不着 / 没镐),调用方去绕、跳、搭
		public static bool Dig(Player p, int x, int y, string why)
		{
			// 平台和空格不挖:穿过去或跳上去就行,挖了白耗时间
			bool brick = Predicates.IsWall(x, y);
			// 镐力不够伤害恒为 0(地狱熔炉、祭坛、神庙砖、双地牢封锁墙)。以前照样开挥并报 true,
			// 调用方每帧等着,人对着熔炉挥一辈子。判据沿用 DigTable 那份原版伤害表
			if (brick && DigTable.CostFrames(x, y) >= DigTable.Unmineable) NoteHard(x, y);
			else if (brick && Reach.CanMine(p, x, y))
			{
				int slot = PickSlot(p);
				if (slot >= 0) return ItemUseCoordinator.IsActive || Swing(slot, x, y, why);
			}
			return false;
		}

		static bool Swing(int slot, int x, int y, string why)
		{
			var req = new ItemUseRequest { Slot = slot, TargetWx = x, TargetWy = y, Strict = true };
			ItemUseCoordinator.Start(req);
			DiagLog.Write($"[clearway] 挖({x},{y}) {why} type={Main.tile[x, y].TileType}");
			return true;
		}

		static void NoteHard(int x, int y)
		{
			if (_hardSeen == (x, y)) return;
			_hardSeen = (x, y);
			string whose = UnbreakableWall.At(x, y) ? "背后是不可破坏墙(双地牢封锁墙),什么镐都" : "这把镐";
			DiagLog.Write($"[clearway] ({x},{y}) type={Main.tile[x, y].TileType} {whose}挖不动,不挥了 —— 绕开它");
		}

		// 前进方向紧挨身子的那一列 + 脚所在行
		static (int col, int feet) Ahead(Player who, int dir)
		{
			var (left, right) = Predicates.BodyCols(who);
			return (dir > 0 ? right + 1 : left - 1, ActExecutor.OriginCy(who));
		}

		// 前方那一列从脚往上挖到 HeadClear 行,一帧最多开一镐,开了返回 true(这帧别再按方向键)。
		// stuck=false 是顺手清路:脚那行只有一格高的台阶要留着 —— 跳一下就上去,挖了等于拆刚铺好的桥面
		//   (现场:刚放的衔接方块 40 帧后被当挡路挖掉,桥断在那儿)。
		// stuck=true 是调用方已确认推不动:卡住本身证明跳不过去,台阶照挖。
		// 挖 4 行不是 3 行:身子过去占 3 行,第 4 行的砖照样顶头跳不起来
		public static bool Forward(Player p, int dir, string why = "挡路", bool stuck = false)
		{
			(int col, int feet) = Ahead(p, dir);
			bool oneStep = Predicates.IsWall(col, feet) && !Predicates.IsWall(col, feet - 1);
			int from = oneStep && !stuck ? 1 : 0;
			return Enumerable.Range(from, HeadClear + 1 - from).Any(up => Dig(p, col, feet - up, why));
		}

		// 前方那一列 HeadClear+1 行是不是全空了。Forward 一帧只挖一格,挖开 3 格人就挤过去了,
		// 头顶剩下的会漏掉,调用方靠这个决定还要不要接着挖
		public static bool ForwardClear(Player p, int dir)
		{
			(int col, int feet) = Ahead(p, dir);
			return !Enumerable.Range(0, HeadClear + 1).Any(up => Predicates.IsWall(col, feet - up));
		}

		// 头顶挡着(跳不上去、柱子顶不上去)。身子跨几列就清几列;从头顶那行一直清到留出跳的余量,
		// 只清一行的话连着几层砖挖掉一层还是跳不动
		public static bool Above(Player p, string why = "头顶挡着")
		{
			var (left, right) = Predicates.BodyCols(p);
			int top = ActExecutor.OriginCy(p) - 3;
			for (int row = top; row >= top - (HeadClear - 3); row--)
				for (int c = left; c <= right; c++)
					if (Dig(p, c, row, why)) return true;
			return false;
		}
	}
}
