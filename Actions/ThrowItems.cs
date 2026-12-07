using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using Vec = Microsoft.Xna.Framework.Vector2;

namespace AiTerra
{
	// 背包塞满时原版连配方都不算可合成。这里的办法是把东西【暂时】丢到脚边,
	// 合成/放置做完再走过去捡回来 —— 不是删,丢出去的还要。
	// 挑丢哪件也不随机:随机会丢掉镐、平台、或者这次合成正要用的料,所以按"最无所谓"排序挑。
	public static class ThrowItems
	{
		// 热键栏 0..9 是手上正用的,不丢;背包只看到 49,50..57 是钱币和弹药格
		const int FirstLooseSlot = 10, InvEnd = 50;
		// 原版手动丢弃的拾取冷却(≈1.7 秒)。保持原版值:刚丢就被吸回来等于白丢,而合成只要一帧
		const int PickupDelay = 100;

		// 丢出去的每一件都登记,捡回来前不会再丢第二遍。
		// 只记 Main.item 的下标不够:那是全局数组,下标会回收,我们那件被捡走/消失后,
		// 同一个下标会被世界任何地方新掉的东西占掉,捡的时候就跑去几百格外捡别人的
		// (现场:家在地狱 1081 行,却导航去地表 (1429,533))。所以连类型和丢出时的格子一起记,捡前核对
		public struct Mark { public int Who, Type, Wx, Wy; }
		public static readonly List<Mark> Thrown = new();

		// SafeRun:掉落物会弹会滑,落点要的是脚下【连续一段】实地,不然滚下崖、掉进岩浆就捡不回来了。
		// MaxDrift:丢出去的东西就在人旁边一格,弹滑也走不了多远;离登记点超过这么多格就肯定不是我们那件(下标被复用了)
		const int SafeRun = 7, MaxDrift = 30;

		public static string LastNote = "";

		// 丢不得的:没了工具就挖不动;能放置的都可能是下一格要铺的料
		static bool Protected(Item it) =>
			it is not { IsAir: false }
			|| it.favorited
			|| it.pick > 0 || it.axe > 0 || it.hammer > 0
			|| it.createTile >= 0 || it.createWall >= 0
			|| TailFish.IsKnot(it)                          // 11-30 传奇档第 22 条:钓鱼用的鲸尾结
			|| CraftCoordinator.RecentlyCrafted(it.type);   // 11-30 传奇档第 7 条:2 分钟内刚合出来的多半是下一步的料

		// 分越低越先丢。基础分 = 堆叠数(一件一叠的先走);
		// 武器/药 +500;装备 +1000 最后才丢(11-01 背包满时挖矿衣和脚镣先被丢了)
		static int Junk(Item it)
		{
			int score = it.stack;
			bool useful = it.damage > 0 || it.healLife > 0 || it.potion;
			bool gear = it.accessory || it.defense > 0;
			if (useful) score += 500;
			if (gear) score += 1000;
			return score;
		}

		static bool IsShimmerTile(Tile cell) => cell.LiquidType == LiquidID.Shimmer && cell.LiquidAmount != 0;
		static bool HasShimmer(int x, int y) => Predicates.InBounds(x, y) && IsShimmerTile(Main.tile[x, y]);

		// 像素坐标 → 所在格
		static (int x, int y) CellOf(Vec px) => ((int)(px.X / 16f), (int)(px.Y / 16f));

		// 一列能不能接住掉落物:在图内、本格和脚下没岩浆、上中下没微光(11-26:掉进微光会被转换掉)、脚下是实心块
		static bool CatchesDrops(int x, int fy) =>
			Predicates.InBounds(x, fy)
			&& !Predicates.IsLava(x, fy) && !Predicates.IsLava(x, fy + 1)
			&& !HasShimmer(x, fy - 1) && !HasShimmer(x, fy) && !HasShimmer(x, fy + 1)
			&& Predicates.IsSolid(x, fy + 1);

		// 从脚下那列开始往 step 方向数,连续几列接得住(最多 SafeRun)
		static int SafeLen(int fx, int fy, int step)
		{
			int n = 0;
			while (n < SafeRun && CatchesDrops(fx + step * n, fy)) n++;
			return n;
		}

		// 选往哪边丢:右边够长先右,再看左边;两边都不够长就挑长的(一样长取右)。
		// 宁可丢到不保险的地方,也不能让合成卡住
		static int PickSide(Player p, out bool safe)
		{
			int ox = ActExecutor.OriginCx(p), oy = ActExecutor.OriginCy(p);
			int toRight = SafeLen(ox, oy, +1), toLeft = SafeLen(ox, oy, -1);
			safe = toRight >= SafeRun || toLeft >= SafeRun;
			if (toRight >= SafeRun) return +1;
			if (toLeft >= SafeRun) return -1;
			return toLeft > toRight ? -1 : +1;
		}

		static int EmptyIn(Item[] inv)
		{
			int end = System.Math.Min(InvEnd, inv.Length), n = 0;
			for (int i = 0; i < end; i++) n += inv[i] is { IsAir: false } ? 0 : 1;
			return n;
		}

		public static int FreeSlots()
		{
			var lp = Main.LocalPlayer;
			return lp == null ? 0 : EmptyIn(lp.inventory);
		}

		// 能丢的格按"最无所谓"排好。keep 挡掉的(这次合成的料)只计数
		static List<(int junk, int slot)> Candidates(Player p, System.Func<Item, bool> keep, out int kept)
		{
			kept = 0;
			var list = new List<(int junk, int slot)>();
			int end = System.Math.Min(InvEnd, p.inventory.Length);
			for (int slot = FirstLooseSlot; slot < end; slot++)
			{
				var item = p.inventory[slot];
				if (Protected(item)) continue;
				if (keep?.Invoke(item) == true) { kept++; continue; }
				list.Add((Junk(item), slot));
			}
			list.Sort((a, b) => a.junk.CompareTo(b.junk));
			return list;
		}

		// 把这一格整叠丢到 side 那边、贴着人,速度清零(不清会带着人的速度飞走),并登记
		static bool Toss(Player p, int slot, int side, bool safe)
		{
			var stackHere = p.inventory[slot];
			if (stackHere is not { IsAir: false }) return false;
			var source = p.GetSource_Misc("terrablind_throw");
			var dropped = p.QuickSpawnItemDirect(source, stackHere, stackHere.stack);
			if (dropped == null) return false;
			dropped.position = new Vec(p.position.X + side * 16f, p.position.Y);
			dropped.velocity = default;
			dropped.noGrabDelay = PickupDelay;
			var (cx, cy) = CellOf(dropped.position);
			Thrown.Add(new Mark { Wx = cx, Wy = cy, Type = dropped.type, Who = dropped.whoAmI });
			string way = side > 0 ? "右" : "左";
			DiagLog.Write($"[throw] 扔出 {stackHere.Name}x{stackHere.stack} (槽{slot}) 往{way} 安全={safe}");
			p.inventory[slot] = new Item();
			return true;
		}

		// 腾到至少 want 个空格,返回腾完后的空格数。丢出去的登记在 Thrown,等着捡回来。
		// keep:这次一定不能丢的(合成时传配方材料)。
		// 【11-30 传奇档第 7 条】背包满时合钻石长袍,腾格挑中了刚合好的长袍(一件一叠分最低)丢掉,配方立刻缺长袍;
		// 自动拾取捡回来再合又丢一遍,一共丢了 7 次。所以配方材料要挡住
		public static int MakeRoom(int want, System.Func<Item, bool> keep = null)
		{
			LastNote = "";
			var me = Main.LocalPlayer;
			int freeBefore = me == null ? 0 : FreeSlots();
			if (me == null || freeBefore >= want) return freeBefore;

			var order = Candidates(me, keep, out int kept);
			if (kept > 0) DiagLog.Write($"[throw] 腾格时跳过 {kept} 格这次要用的材料");

			int side = PickSide(me, out bool safe);
			if (!safe)
			{
				// 11-26 P0-3:微光湖边两边都接不住就不丢 —— 漂进微光会被转换,等于丢了。宁可这次合不成
				if (ShimmerItems.NearShimmer(me, 10, 6))
				{
					LastNote = $"背包满,旁边是微光、两边没有 {SafeRun} 格安全实地,扔出去会漂进微光被转换,没扔 空格={freeBefore}";
					DiagLog.Write("[throw] " + LastNote);
					return freeBefore;
				}
				DiagLog.Write($"[throw] 两边都没有{SafeRun}格实地,照扔不误(可能捡不回来)");
			}

			int tossed = 0;
			for (int k = 0; k < order.Count && freeBefore + tossed < want; k++)
				if (Toss(me, order[k].slot, side, safe)) tossed++;
			Recipe.FindRecipes();
			int freeAfter = FreeSlots();
			LastNote = tossed > 0
				? $"扔了{tossed}件,空格 {freeBefore}→{freeAfter}"
				: $"背包满但没有可扔的(全是工具/收藏/建材) 空格={freeAfter}";
			DiagLog.Write("[throw] " + LastNote);
			return freeAfter;
		}

		// 登记的这一件还在地上、而且身份核对得上吗;对得上给出它的格子
		static bool StillOurs(Mark mark, out int gx, out int gy)
		{
			gx = gy = 0;
			if (mark.Who < 0 || mark.Who >= Main.maxItems) return false;
			var onGround = Main.item[mark.Who];
			// 不在了、或类型变了 = 下标已被别的掉落物复用,挡掉绝大多数冒名的
			if (onGround is not { active: true, IsAir: false } || onGround.type != mark.Type) return false;
			(gx, gy) = CellOf(onGround.position);
			// 类型碰巧相同的再看距离:真是我们那件滑不出几十格
			int moved = System.Math.Abs(gx - mark.Wx) + System.Math.Abs(gy - mark.Wy);
			if (moved > MaxDrift)
			{
				DiagLog.Write($"[throw] ({gx},{gy})离扔出点({mark.Wx},{mark.Wy}){moved}格,不是我们那件,不去捡");
				return false;
			}
			// 落进岩浆的不捡:去捡等于把人也送进岩浆
			if (Predicates.IsLava(gx, gy))
			{
				DiagLog.Write($"[throw] ({gx},{gy})那件掉岩浆里了,不去捡");
				return false;
			}
			return true;
		}

		// 地上还有没有我们丢的东西;有就给第一件的格子(捡回来靠走过去,原版吸取半径约 2.6 格)
		public static bool AnyOnGround(out int wx, out int wy)
		{
			foreach (var mark in Thrown)
				if (StillOurs(mark, out wx, out wy)) return true;
			wx = wy = 0;
			return false;
		}

		public static void Forget() => Thrown.Clear();
	}
}
