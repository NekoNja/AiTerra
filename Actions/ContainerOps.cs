using Terraria;
using Terraria.ObjectData;

namespace AiTerra
{
	// 容器按量存取。现有只有 /loot_all(全拿),没有"读内容 / 取 N 个 / 存 N 个",
	// 于是 python 端那句"只转移超出保留量的部分"根本落不了地。
	//
	// 三个操作都是【同步】的:调用当帧就做完,不需要帧循环。箱子本身的开箱/关箱复用
	// TreasureGrab.OpenAt / CloseChest,不重写一遍归一化和陷阱箱判断。
	//
	// 关键约束(和 TreasureGrab 一致):
	//   - 箱子占 2x2,Chest.FindChest 只认左上角,坐标先 TileObjectData.TopLeft
	//   - 距离用 Reach.CanInteract(交互那把尺子,不是挖的那把)
	//   - 单机直接 p.chest = idx;联机走 RequestChestOpen,这里只支持单机
	public static class ContainerOps
	{
		const int ChestSlots = 40;
		const int InvSlots = 58;   // player.inventory 长度

		// 把 (x,y) 归一到箱子左上角。找不到箱子返回 false。
		static bool Resolve(int x, int y, out int ax, out int ay, out int idx, out string why)
		{
			ax = x; ay = y; idx = -1; why = "";
			if (Main.LocalPlayer is not { active: true } p) { why = "no_player"; return false; }
			var a = TileObjectData.TopLeft(x, y);
			ax = a.X >= 0 ? a.X : x;
			ay = a.Y >= 0 ? a.Y : y;
			if (HttpServerSystem.IsFakeChestPublic(ax, ay)) { why = "trapped_chest"; return false; }
			if (!Reach.CanInteract(p, ax, ay)) { why = "out_of_reach"; return false; }
			idx = Chest.FindChest(ax, ay);
			if (idx < 0 || idx >= Main.chest.Length || Main.chest[idx] == null) { why = "no_chest"; return false; }
			return true;
		}

		// 读箱内内容。返回 JSON 片段(不含外层大括号),失败时返回 null 并给 why。
		public static string Info(int x, int y, out string why)
		{
			why = "";
			int ax, ay, idx;
			if (!Resolve(x, y, out ax, out ay, out idx, out why)) return null;
			var ch = Main.chest[idx];
			if (ch?.item == null) { why = "no_chest"; return null; }

			var sb = new System.Text.StringBuilder();
			sb.Append("\"chest\":[").Append(ax).Append(',').Append(ay).Append("],");
			sb.Append("\"index\":").Append(idx).Append(',');
			sb.Append("\"items\":[");
			int n = 0, used = 0;
			for (int i = 0; i < ChestSlots && i < ch.item.Length; i++)
			{
				var it = ch.item[i];
				if (it == null || it.IsAir || it.stack <= 0) continue;
				used++;
				if (n++ > 0) sb.Append(',');
				sb.Append("{\"slot\":").Append(i)
				  .Append(",\"id\":").Append(it.type)
				  .Append(",\"stack\":").Append(it.stack)
				  .Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(it.Name)).Append("\"}");
			}
			sb.Append("],");
			sb.Append("\"used_slots\":").Append(used).Append(',');
			sb.Append("\"empty_slots\":").Append(ChestSlots - used);
			return sb.ToString();
		}

		// 按量从箱子取到背包。count < 0 = 全取。
		// 返回实际取出数量;失败返回 -1 并给 why。
		// 【联机不让用】(11-19 联机第五天 克 bug 2:/container_put 直接改 Main.chest[..].item 客户端内存,不开箱、不发同步包,
		// 服务器不知道 —— 东西在服务器那边凭空没了/凭空多了,夜光钥匙这么放进去关箱检查也不会触发)。
		// 联机下 put/take 一律拒绝,指到走原版同步的接口
		static bool MpRefuse(int id, out string why)
		{
			why = "";
			if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient) return false;
			why = MimicSummon.IsMimicKey(id)
				? "mp_unsafe: 联机下 /container_put 只改本机内存,服务器不知道。召宝箱怪用 /mimic_summon(走原版开箱/放格/关箱同步)"
				: "mp_unsafe: 联机下 /container_put、/container_take 只改本机内存不发同步包,服务器不知道。存东西用 /stash,取用 /stash_take 或 /chest_take";
			return true;
		}

		public static int Take(int x, int y, int id, int count, out string why)
		{
			why = "";
			if (MpRefuse(id, out why)) return -1;
			var p = Main.LocalPlayer;
			int ax, ay, idx;
			if (!Resolve(x, y, out ax, out ay, out idx, out why)) return -1;
			var ch = Main.chest[idx];
			if (ch?.item == null) { why = "no_chest"; return -1; }

			// 箱子这一侧:先统计可取的量,按槽位从大到小(先取大堆,少留零头)
			int available = 0;
			foreach (Item it in new System.ReadOnlySpan<Item>(ch.item, 0, System.Math.Min(ChestSlots, ch.item.Length)))
				if (it is { IsAir: false } && it.type == id) available += it.stack;
			if (available <= 0) { why = "not_in_chest"; return 0; }
			int want = count < 0 ? available : System.Math.Min(count, available);

			// 背包能放多少:同 id 未满堆 + 空格
			int space = InventoryRoomFor(p, id);
			if (space <= 0) { why = "no_space"; return 0; }
			int move = System.Math.Min(want, space);

			int done = 0;
			for (int i = 0; i < ChestSlots && i < ch.item.Length && done < move; i++)
			{
				var it = ch.item[i];
				if (it == null || it.IsAir || it.type != id || it.stack <= 0) continue;
				int take = System.Math.Min(it.stack, move - done);
				int moved = AddToInventory(p, id, take);
				done += moved;
				it.stack -= moved;
				if (it.stack <= 0) ch.item[i] = new Item();   // 清空该槽
			}
			if (done < want) why = "partial_space";
			return done;
		}

		// 按量从背包存进箱子。count < 0 = 全存。
		public static int Put(int x, int y, int id, int count, out string why)
		{
			why = "";
			if (MpRefuse(id, out why)) return -1;
			// 单人也一样:不开箱直接塞进去,原版关箱那一刻的宝箱怪检查根本不会跑(它只在"刚关上箱子"那帧检查)
			if (MimicSummon.IsMimicKey(id)) { why = "use_mimic_summon: 宝箱怪钥匙要开箱放进去再关上才召得出来,用 /mimic_summon"; return -1; }
			var p = Main.LocalPlayer;
			int ax, ay, idx;
			if (!Resolve(x, y, out ax, out ay, out idx, out why)) return -1;
			var ch = Main.chest[idx];
			if (ch?.item == null) { why = "no_chest"; return -1; }

			int have = InventoryCount(p, id);
			if (have <= 0) { why = "not_in_inventory"; return 0; }
			int want = count < 0 ? have : System.Math.Min(count, have);
			int space = ChestRoomFor(ch, id);
			if (space <= 0) { why = "chest_full"; return 0; }
			int move = System.Math.Min(want, space);

			int done = 0;
			// 主背包 0..49,不碰 50..58 的货币/弹药栏
			for (int i = 0; i < 50 && done < move; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.type != id || it.stack <= 0) continue;
				int put = System.Math.Min(it.stack, move - done);
				int moved = AddToChest(ch, id, put);
				done += moved;
				it.stack -= moved;
				if (it.stack <= 0) p.inventory[i] = new Item();
			}
			if (done > 0) StashLedger.Note(ch);
			if (done < want) why = "partial_space";
			return done;
		}

		// 整格搬进箱子。和 Put 不同,搬的是物品本身,武器和饰品的词缀不会丢。返回搬走的数量
		public static int PutSlot(Player p, Chest ch, int slot)
		{
			var it = p.inventory[slot];
			if (it == null || it.IsAir) return 0;
			// 【虚空袋不进随身仓库】(11-27 day12 克 bug 17:开播时发现虚空袋第 11 格是「虚空袋」自己,身上没袋子就打不开)。
			// 原版只在袋子收藏了时才挡它进 bank4(ChestUI.IsBlockedFromTransferIntoChest),没收藏的能被存进自己肚子里;
			// 存进存钱罐/保险箱/护卫熔炉也一样,原版 useVoidBag 只看背包,袋子就失效了。开着(VoidLens)和关着(ClosedVoidBag)两种都挡
			if (it.type is Terraria.ID.ItemID.VoidLens or Terraria.ID.ItemID.ClosedVoidBag
				&& (ReferenceEquals(ch, p.bank4) || ReferenceEquals(ch, p.bank) || ReferenceEquals(ch, p.bank2) || ReferenceEquals(ch, p.bank3)))
				return 0;
			int total = it.stack;
			for (int i = 0; i < ChestSlots && i < ch.item.Length && it.stack > 0; i++)
			{
				var other = ch.item[i];
				if (other == null || other.IsAir || other.type != it.type || other.prefix != it.prefix) continue;
				int add = System.Math.Min(other.maxStack - other.stack, it.stack);
				if (add <= 0) continue;
				other.stack += add;
				it.stack -= add;
			}
			if (it.stack > 0)
				for (int i = 0; i < ChestSlots && i < ch.item.Length; i++)
				{
					if (ch.item[i] != null && !ch.item[i].IsAir) continue;
					ch.item[i] = it;
					p.inventory[slot] = new Item();
					return total;
				}
			if (it.stack <= 0) p.inventory[slot] = new Item();
			return total - System.Math.Max(0, it.stack);
		}

		// 从箱子这一格取到背包,同样搬物品本身。返回取到的数量
		public static int TakeSlot(Player p, Chest ch, int i, int count)
		{
			var it = ch.item[i];
			if (it == null || it.IsAir) return 0;
			int want = System.Math.Min(count, it.stack), left = want;
			for (int s = 0; s < 50 && left > 0; s++)
			{
				var other = p.inventory[s];
				if (other == null || other.IsAir || other.type != it.type || other.prefix != it.prefix) continue;
				int add = System.Math.Min(other.maxStack - other.stack, left);
				if (add <= 0) continue;
				other.stack += add;
				left -= add;
			}
			if (left > 0)
				for (int s = 49; s >= 0; s--)
				{
					if (p.inventory[s] != null && !p.inventory[s].IsAir) continue;
					var copy = it.Clone();
					copy.stack = left;
					p.inventory[s] = copy;
					left = 0;
					break;
				}
			int taken = want - left;
			it.stack -= taken;
			if (it.stack <= 0) ch.item[i] = new Item();
			return taken;
		}

		// ---------- 背包/箱子容量与堆叠 ----------

		static int InventoryCount(Player p, int id) => PackScan.Count(p, id, InvSlots);

		static int InventoryRoomFor(Player p, int id)
		{
			int n = 0;
			for (int i = 0; i < InvSlots; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir)
				{
					// 空格按 1 格算(具体能放多少由物品最大堆叠决定,AddToInventory 会自己处理)
					n += 9999;
					continue;
				}
				if (it.type == id && it.stack < it.maxStack) n += it.maxStack - it.stack;
			}
			return n;
		}

		static int AddToInventory(Player p, int id, int amount)
		{
			if (amount <= 0) return 0;
			int left = amount;
			// 先填同 id 未满堆
			for (int i = 0; i < InvSlots && left > 0; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.type != id) continue;
				int room = it.maxStack - it.stack;
				if (room <= 0) continue;
				int add = System.Math.Min(room, left);
				it.stack += add; left -= add;
			}
			// 再找空格
			for (int i = 0; i < InvSlots && left > 0; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir) continue;
				var ni = new Item();
				ni.SetDefaults(id);
				if (ni.maxStack <= 0) ni.maxStack = 1;
				int add = System.Math.Min(ni.maxStack, left);
				ni.stack = add;
				p.inventory[i] = ni;
				left -= add;
			}
			return amount - left;
		}

		static int ChestRoomFor(Chest ch, int id)
		{
			int n = 0;
			for (int i = 0; i < ChestSlots && i < ch.item.Length; i++)
			{
				var it = ch.item[i];
				if (it == null || it.IsAir) { n += 9999; continue; }
				if (it.type == id && it.stack < it.maxStack) n += it.maxStack - it.stack;
			}
			return n;
		}

		static int AddToChest(Chest ch, int id, int amount)
		{
			if (amount <= 0) return 0;
			int left = amount;
			for (int i = 0; i < ChestSlots && i < ch.item.Length && left > 0; i++)
			{
				var it = ch.item[i];
				if (it == null || it.IsAir || it.type != id) continue;
				int room = it.maxStack - it.stack;
				if (room <= 0) continue;
				int add = System.Math.Min(room, left);
				it.stack += add; left -= add;
			}
			for (int i = 0; i < ChestSlots && i < ch.item.Length && left > 0; i++)
			{
				var it = ch.item[i];
				if (it != null && !it.IsAir) continue;
				var ni = new Item();
				ni.SetDefaults(id);
				if (ni.maxStack <= 0) ni.maxStack = 1;
				int add = System.Math.Min(ni.maxStack, left);
				ni.stack = add;
				ch.item[i] = ni;
				left -= add;
			}
			return amount - left;
		}
	}
}
