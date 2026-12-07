using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【微光转换接口】(11-13 主播:"做微光接口")。「更好的体验」的快速微光只能在它自己的界面里点(QuickShimmerGUI 协程,产物放在界面的格子里),
	// agent 用不了 —— 这里自己做,而且照抄原版:原版是物品泡在微光里时由服务器(单人就是本机)调 Item.GetShimmered,
	// 里面分钱币幸运、月总前后几样特殊、按 ShimmerTransformToItem 整组变、放出 NPC、拆解配方(customShimmerResults)几条。不自己重写规则:
	//   客户端从背包扣掉 → 发包 210 给服务器 → 服务器在人脚下生成这件物品、调原版 GetShimmered → 产物是服务器生成的掉落物,原版拾取收进背包。
	//   (联机客户端自己 NewItem 的掉落物会凭空没了,所以必须服务器生成。)
	// 产物 shimmerTime 清 0、速度清 0:原版拾取要 shimmerTime == 0,shimmered 的东西飞得快也不捡。
	// 门槛:这个世界解锁了快速微光(「更好的体验」,用过瓶中微光船),或者人正泡在微光里。先过原版 Item.CanShimmer()
	public static class ShimmerItems
	{
		public const byte Pk = 210;
		// 【等产物真进包再报 done】(11-26 P0-3:鱼拆完马上合,材料"丢了")。以前扣完固定等 90 帧(1.5 秒)就算账,
		// 联机时产物常常 90 帧后才进包(或者被弹到几格外没吸过来),shimmer_done 报"什么也没捡到",紧接着 /craft 材料不在包里。
		// 现在:至少等 SettleTicks;该出的东西(按配方算的 _expect)都进包了就结;没齐就最多等 MaxSettleTicks,
		// 中间每 MagnetEvery 帧把还在地上的自己那几件产物挪到人身上(本机是它们的 owner,原版 21 号包同步)
		const int SettleTicks = 30, MaxSettleTicks = 360, MagnetEvery = 30;

		static Dictionary<int, int> _before;
		static Dictionary<int, int> _expect;
		static HashSet<Item> _beforeRefs;
		static bool[] _worldBefore;
		static uint _at;
		static string _what = "";
		// 头顶显示用(11-18 主播):"分解了 凤凰爆破枪" / "转化了 X x5",下面每样拿到的一行
		static string _tagHead = "";
		public static string LastResult = "";

		// 上一次转换的结果(给 /shimmer_reroll 和事件用):每样拿到的(种类、数量、带词条的名字),还在地上没进包的
		public readonly record struct Got(int Type, int Count, string Name, int Prefix);
		public static readonly List<Got> LastGained = new();
		public static readonly List<string> LastOnGround = new();
		public static uint LastSettledAt;
		public static bool LastFailed;

		// 原版这两个是 private:反射调
		static readonly System.Reflection.MethodInfo GetShimmeredMI = typeof(Item).GetMethod("GetShimmered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
		static readonly System.Reflection.MethodInfo EquivMI = typeof(Item).GetMethod("GetShimmerEquivalentType", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
		static int EquivType(Item it) => EquivMI?.Invoke(it, null) is int v ? v : it.type;

		public static bool Allowed(Player p, out string why)
		{
			why = "";
			if (p.shimmerWet) return true;
			// 【站在岸边扔进去】(11-16 联机第三天 bug 2:/shimmer 只在人泡在微光里才能转,人一下去就穿过方块往下沉,
			// Claude 沉了 140 行、DSH 沉了 116 行,产物漂在池子上方没捡回来)。原版物品扔进微光也会转,
			// 这里的转换本来就是服务器照原版 GetShimmered 做的,人在微光旁边 ShoreReach 格内就当"扔进去",不用下水
			if (NearShimmer(p, ShoreReachX, ShoreReachY)) return true;
			var qs = ImproveBags.QuickShimmer();
			if (qs.enabled) return true;
			// 【报的是哪种原因要分清】(11-19 联机第五天 鱼 bug 5:鱼坐洞穴晶塔到 (6131,1056),以为就在微光湖边,/shimmer 回 quick_shimmer_locked,
			// 又走到 (6166,1022) 还是 locked,以为是判定半径不对。查下来:微光湖水面在 (6187~6201, 1071~1075),晶塔那儿横着差 56 列、
			// 后来那一下竖着差 50 行,两次都真不在湖边;只是错误码写的是"快速微光没解锁",看起来像别的问题)。
			// 现在主错误码是 too_far_from_shimmer,写清楚最近的微光在哪、差几列几行、要几格内,快速微光没解锁放在后面当附带说明;
			// 加 "go":true 自己走过去再转(ShimmerItems.Tick 等寻路)
			string quick = !ImproveBags.Loaded ? "没装更好的体验(没有快速微光)" : qs.unlocked ? "快速微光已解锁但配置关了" : "这个世界快速微光没解锁(用一次瓶中微光船才解锁)";
			// 11-28 G5(第 8 条):以前只看身边 250 格,野外一律报 no_shimmer_nearby。现在先看身边,没有再查全图扫到的微光(KnownShimmer),
			// 报最近已知那处的坐标和距离;/shimmer 默认会自己走过去(go 默认开,{"go":false} 才只报不走)
			var near = KnownShimmer(p, out string src);
			if (near is { } n)
			{
				int fx = (int)(p.Center.X / 16f), fy = (int)(p.Center.Y / 16f);
				why = $"too_far_from_shimmer: 人在({fx},{fy}),最近{(src == "map" ? "已知" : "")}的微光在({n.x},{n.y}),横着差 {System.Math.Abs(n.x - fx)} 列、竖着差 {System.Math.Abs(n.y - fy)} 行(直线约 {Dist(fx, fy, n.x, n.y)} 格),"
					+ $"要走到微光 {ShoreReachX} 列 {ShoreReachY} 行以内(岸上就行,不用下水)。原版没有隔空微光:/shimmer 默认自己走过去再转(远路会自动坐晶塔),给了 \"go\":false 才只报不走。另外:{quick}";
			}
			else
				why = $"no_shimmer_nearby: {NoShimmerText()}另外:{quick}";
			return false;
		}

		static int Dist(int x0, int y0, int x1, int y1) => (int)System.Math.Round(System.Math.Sqrt((double)(x1 - x0) * (x1 - x0) + (double)(y1 - y0) * (y1 - y0)));

		// ---- 全图已知的微光(11-28 G5,第 8 条:野外 /shimmer 回 no_shimmer_nearby,全队为拆一件斗篷跑了 2600 格) ----
		// 世界生成完 GenVars 里的微光位置就没了,只能扫液体。全图隔 2 格扫一遍(约 500 万格,一次几十毫秒),结果按世界缓存;
		// 联机客户端没同步到的区块是空的:扫不到就最多每 KnownRescanTicks 重扫一次(MapSync 全图同步进服后几秒到几十秒才发完)。
		// 缓存里第一格不再是微光了(被抽干/填掉)也重扫。只在主线程调
		static readonly List<(int x, int y)> _known = new();
		static string _knownWorld = "";
		static bool _knownScanned;
		static uint _knownAt;
		const int KnownRescanTicks = 60 * 60, KnownMax = 60000;

		static bool IsShimmerCell(int x, int y) =>
			WorldGen.InWorld(x, y, 1) && Main.tile[x, y].LiquidAmount > 0 && Main.tile[x, y].LiquidType == LiquidID.Shimmer;

		static void ScanKnown(string key)
		{
			_known.Clear();
			_knownWorld = key; _knownScanned = true; _knownAt = Main.GameUpdateCount;
			for (int x = 2; x < Main.maxTilesX - 2 && _known.Count < KnownMax; x += 2)
				for (int y = 2; y < Main.maxTilesY - 2; y += 2)
				{
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Shimmer) _known.Add((x, y));
				}
			DiagLog.Write($"[shimmer] 全图扫微光:{_known.Count} 个样点" + (Main.netMode == NetmodeID.MultiplayerClient ? $"(联机全图同步 {SyncPct()}%)" : ""));
		}

		static int SyncPct()
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return 100;
			var (loaded, total) = MapSync.Progress();
			return total > 0 ? loaded * 100 / total : 0;
		}

		// 离人最近的微光:身边 SearchRadius 格内先找(src = "nearby"),没有再查全图扫的结果(src = "map")。都没有返回 null
		public static (int x, int y)? KnownShimmer(Player p, out string src)
		{
			src = "";
			var near = NearestShimmer(p, SearchRadius);
			if (near != null) { src = "nearby"; return near; }
			string key = Main.worldName + "|" + Main.worldID;
			uint age = Main.GameUpdateCount - _knownAt;
			if (key != _knownWorld || !_knownScanned
				|| _known.Count == 0 && age > KnownRescanTicks
				|| _known.Count > 0 && age > 600 && !IsShimmerCell(_known[0].x, _known[0].y))
				ScanKnown(key);
			if (_known.Count == 0) return null;
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			(int x, int y) best = _known[0];
			long bd = long.MaxValue;
			foreach (var c in _known)
			{
				long d = (long)(c.x - cx) * (c.x - cx) + (long)(c.y - cy) * (c.y - cy);
				if (d < bd) { bd = d; best = c; }
			}
			src = "map";
			return best;
		}

		// 找不到任何微光时的说明
		public static string NoShimmerText()
		{
			int pct = SyncPct();
			return $"身边 {SearchRadius} 格内没有微光,全图{(pct < 100 ? $"已同步的 {pct}%" : "")}也没扫到"
				+ (pct < 100 ? "(联机全图同步还没完,过一会再试或 /map_sync)" : "")
				+ ";微光湖一般在地下、世界靠海那一侧的三分之一处。";
		}

		// 从一格微光往上找到湖面那一行(岸边落脚点按湖面找才找得到)
		internal static (int x, int y) SurfaceOf(int x, int y)
		{
			int guard = 0;
			while (guard++ < 200 && IsShimmerCell(x, y - 1)) y--;
			return (x, y);
		}

		public const int ShoreReachX = 8, ShoreReachY = 8;
		const int SearchRadius = 250;

		// 离人最近的一格微光液体(按格距)。扫 ±radius 的方块,联机没加载的区块是空的、自然找不到
		public static (int x, int y)? NearestShimmer(Player p, int radius)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			(int x, int y)? best = null;
			long bestD = long.MaxValue;
			int x0 = System.Math.Max(1, cx - radius), x1 = System.Math.Min(Main.maxTilesX - 2, cx + radius);
			int y0 = System.Math.Max(1, cy - radius), y1 = System.Math.Min(Main.maxTilesY - 2, cy + radius);
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
				{
					var t = Main.tile[x, y];
					if (t.LiquidAmount == 0 || t.LiquidType != LiquidID.Shimmer) continue;
					long d = (long)(x - cx) * (x - cx) + (long)(y - cy) * (y - cy);
					if (d < bestD) { bestD = d; best = (x, y); }
				}
			return best;
		}

		// 岸上一个能站的格:脚下实心、身子两格空着没液体,离那格微光 ShoreReach 以内,离人最近
		internal static (int x, int y)? ShoreSpot(Player p, int lx, int ly)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			(int x, int y)? best = null;
			long bestD = long.MaxValue;
			for (int x = lx - ShoreReachX + 1; x <= lx + ShoreReachX - 1; x++)
				for (int y = ly - ShoreReachY + 1; y <= ly + 2; y++)
				{
					if (!WorldGen.InWorld(x, y, 3)) continue;
					if (!Predicates.IsSolid(x, y + 1)) continue;
					bool ok = true;
					for (int h = 0; h < 3 && ok; h++)
					{
						var t = Main.tile[x, y - h];
						if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] || t.LiquidAmount > 0) ok = false;
					}
					if (!ok) continue;
					long d = (long)(x - cx) * (x - cx) + (long)(y - cy) * (y - cy);
					if (d < bestD) { bestD = d; best = (x, y); }
				}
			return best;
		}

		// ---- "go":true:先走到岸边再转 ----
		static int _goType, _goCount, _goSlot;
		static bool _going;
		static uint _goStart, _goLimit;
		const int GoMaxTicks = 60 * 120;
		public static bool Going => _going;

		// 走去微光最多等多久:近的 2 分钟;远的(全图已知那处,11-28 G5)按距离加,每格 6 帧,最多 8 分钟(远路 RecedingNav 自己会比晶塔)
		public static uint WalkLimitTicks(Player p, int gx, int gy)
		{
			int fx = (int)(p.Center.X / 16f), fy = (int)(p.Center.Y / 16f);
			int d = System.Math.Max(System.Math.Abs(gx - fx), System.Math.Abs(gy - fy));
			return (uint)System.Math.Min(60 * 60 * 8, GoMaxTicks + d * 6);
		}

		// 不在湖边(go 默认开):找岸上的落脚点,起寻路;到了 Tick 里再调 Start。返回给 agent 的说明
		// 11-28 G5:身边 250 格没有就去全图已知最近的那处(KnownShimmer),不是隔空转
		public static string StartGo(Player p, int type, int count, int slot, out bool ok)
		{
			ok = false;
			if (_before != null || _going) return "busy";
			if (Allowed(p, out string why)) return Start(p, type, count, slot, out ok);
			var known = KnownShimmer(p, out string src);
			if (known == null) return why;
			var near = SurfaceOf(known.Value.x, known.Value.y);
			var shore = ShoreSpot(p, near.x, near.y);
			int gx = shore?.x ?? near.x, gy = shore?.y ?? near.y;
			_goType = type; _goCount = count; _goSlot = slot; _going = true; _goStart = Main.GameUpdateCount;
			_goLimit = WalkLimitTicks(p, gx, gy);
			RecedingNav.Start(gx, gy, shore != null ? RecedingNav.Mode.Stand : RecedingNav.Mode.Near);
			ok = true;
			int fx = (int)(p.Center.X / 16f), fy = (int)(p.Center.Y / 16f);
			DiagLog.Write($"[shimmer] 不在微光边,先走到岸上({gx},{gy})(微光在({near.x},{near.y}),{(src == "map" ? "全图已知" : "身边")},约 {Dist(fx, fy, gx, gy)} 格)再转 {Lang.GetItemNameValue(type)}");
			return $"先走到微光岸边({gx},{gy})(约 {Dist(fx, fy, gx, gy)} 格,最多走 {_goLimit / 60} 秒),到了自动转 {Lang.GetItemNameValue(type)};结束看 shimmer_done 事件";
		}

		static void TickGo(Player p)
		{
			if (!_going) return;
			if (RecedingNav.Active && Main.GameUpdateCount - _goStart < _goLimit) return;
			_going = false;
			if (RecedingNav.Active) RecedingNav.Stop();
			string r = Start(p, _goType, _goCount, _goSlot, out bool ok);
			if (ok) { DiagLog.Write($"[shimmer] 走到了,开始转:{r}"); return; }
			LastResult = $"走去微光边没转成:{r}(寻路 {RecedingNav.LastStop} {RecedingNav.LastDetail})";
			DiagLog.Write("[shimmer] " + LastResult);
			EventBus.Emit("shimmer_done", "{\"result\":\"" + HttpServerSystem.JsonEscPublic(LastResult) + "\",\"gained\":[],\"failed\":true}");
		}
		public static bool NearShimmer(Player p, int rx, int ry)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			for (int x = cx - rx; x <= cx + rx; x++)
				for (int y = cy - ry; y <= cy + ry; y++)
				{
					if (!WorldGen.InWorld(x, y, 1)) continue;
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Shimmer) return true;
				}
			return false;
		}

		// 能不能转、转成什么(回包给 agent 看的,真正转换照原版)
		public static string Preview(int type, int stack)
		{
			var probe = new Item(); probe.SetDefaults(type); probe.stack = stack;
			if (!probe.CanShimmer()) return "";
			int eq = EquivType(probe);
			if (ItemID.Sets.CoinLuckValue[type] > 0) return "钱币幸运";
			if (ItemID.Sets.ShimmerTransformToItem[eq] > 0) return Lang.GetItemNameValue(ItemID.Sets.ShimmerTransformToItem[eq]);
			if (probe.makeNPC > 0) return "放出 NPC";
			int r = Terraria.GameContent.ShimmerTransforms.GetDecraftingRecipeIndex(eq);
			if (r >= 0)
			{
				var rec = Main.recipe[r];
				var outs = rec.customShimmerResults is { Count: > 0 } c ? c : rec.requiredItem;
				return "拆成 " + string.Join("、", outs.Where(i => i != null && !i.IsAir).Select(i => i.Name + "×" + i.stack)) + $"(每 {rec.createItem.stack} 个一份)";
			}
			return "特殊转换";
		}

		// 照原版 GetShimmered 算该出什么(种类→数量):整组变的、拆解的(炼药配方三成随机少,按满数算上限)。钱币/放 NPC/月总后特殊的不算(返回空)
		public static Dictionary<int, int> ExpectedOutputs(int type, int stack)
		{
			var d = new Dictionary<int, int>();
			var probe = new Item(); probe.SetDefaults(type); probe.stack = stack;
			if (!probe.CanShimmer()) return d;
			int eq = EquivType(probe);
			if (ItemID.Sets.CoinLuckValue[eq] > 0 || probe.makeNPC > 0) return d;
			if ((eq is 1326 or 779 or 3031 or 5364) && NPC.downedMoonlord || eq == 3461) return d;
			if (ItemID.Sets.ShimmerTransformToItem[eq] > 0) { d[ItemID.Sets.ShimmerTransformToItem[eq]] = stack; return d; }
			int r = Terraria.GameContent.ShimmerTransforms.GetDecraftingRecipeIndex(eq);
			if (r < 0) return d;
			var rec = Main.recipe[r];
			int per = System.Math.Max(1, rec.createItem.stack), times = stack / per;
			if (times <= 0) return d;
			var outs = rec.customShimmerResults is { Count: > 0 } c ? c : rec.requiredItem;
			foreach (var i in outs)
			{
				if (i == null || i.IsAir || i.type <= 0) break;
				d[i.type] = d.GetValueOrDefault(i.type) + i.stack * times;
			}
			return d;
		}

		// 背包(0~49 主格)能不能装下这些产物:能叠进已有没满的堆不占新格,其余每 maxStack 一格。removedSlot:这一格的东西会被拿去转(腾出来)
		public static int SlotsNeeded(Player p, Dictionary<int, int> outs, int removedSlot)
		{
			int need = 0;
			foreach (var (t, n0) in outs)
			{
				int n = n0;
				var sample = ContentSamples.ItemsByType.TryGetValue(t, out var s) ? s : null;
				int max = System.Math.Max(1, sample?.maxStack ?? 1);
				for (int i = 0; i < 58 && n > 0; i++)
				{
					var it = p.inventory[i];
					if (i == removedSlot || it == null || it.IsAir || it.type != t || it.stack >= it.maxStack) continue;
					n -= it.maxStack - it.stack;
				}
				if (n > 0) need += (n + max - 1) / max;
			}
			return need;
		}

		public static int FreeMainSlots(Player p)
		{
			int n = 0;
			for (int i = 0; i < 50; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) n++;
			return n;
		}

		static Dictionary<int, int> Counts(Player p)
		{
			var d = new Dictionary<int, int>();
			void Add(Item it) { if (it != null && !it.IsAir) d[it.type] = d.GetValueOrDefault(it.type) + it.stack; }
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Add(p.inventory[i]);
			if (p.bank4?.item != null) foreach (var it in p.bank4.item) Add(it);   // 背包满了原版捡进虚空袋
			foreach (var it in ImproveBags.PotionBagItems(p)) Add(it);         // 药水袋开着自动收纳
			return d;
		}

		// 客户端/单人:从背包扣 count 个(不动收藏的),发给服务器(单人直接做)。返回给 agent 的说明;失败 ok=false
		public static string Start(Player p, int type, int count, int slot, out bool ok)
		{
			ok = false;
			if (_before != null) return "busy";
			if (!Allowed(p, out var why)) return why;
			var slots = new List<int>();
			if (slot >= 0) { if (slot < 58 && p.inventory[slot].type == type) slots.Add(slot); }
			else for (int i = 0; i < 58; i++) if (p.inventory[i].type == type && !p.inventory[i].favorited) slots.Add(i);
			int have = slots.Sum(i => p.inventory[i].stack);
			// 【背包里没有就从药水袋拿】(11-19 联机第五天 克 bug 11:水上漂药水在药水袋里,/shimmer 只认背包,只能主播手动拖出来)
			if (have <= 0 && slot < 0 && ImproveBags.Loaded)
			{
				string w = ImproveBags.Withdraw(p, "", type, count, out int got);
				if (got > 0)
				{
					DiagLog.Write($"[shimmer] 背包里没有,从袋子取出:{w}");
					for (int i = 0; i < 58; i++) if (p.inventory[i].type == type && !p.inventory[i].favorited) slots.Add(i);
					have = slots.Sum(i => p.inventory[i].stack);
				}
			}
			if (have <= 0) return "not_in_inventory";
			if (count <= 0 || count > have) count = have;
			string preview = Preview(type, count);
			if (preview.Length == 0) return "cannot_shimmer";
			int prefix = p.inventory[slots[0]].prefix;
			string name = count == 1 ? ItemNames.Full(p.inventory[slots[0]]) : Lang.GetItemNameValue(type);
			_before = Counts(p);
			_expect = ExpectedOutputs(type, count);
			_beforeRefs = new HashSet<Item>(ReferenceEqualityComparer.Instance);
			for (int i = 0; i < 58; i++) if (p.inventory[i] is { IsAir: false } bi) _beforeRefs.Add(bi);
			if (p.bank4?.item != null) foreach (var bi in p.bank4.item) if (bi is { IsAir: false }) _beforeRefs.Add(bi);
			_worldBefore = new bool[Main.maxItems];
			for (int i = 0; i < Main.maxItems; i++) _worldBefore[i] = Main.item[i].active;
			LastGained.Clear(); LastOnGround.Clear(); LastFailed = false;
			int left = count;
			foreach (int i in slots)
			{
				if (left <= 0) break;
				var it = p.inventory[i];
				int take = System.Math.Min(left, it.stack);
				it.stack -= take; left -= take;
				if (it.stack <= 0) it.TurnToAir();
				if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, i);
			}
			_before[type] = _before.GetValueOrDefault(type) - count;   // 扣掉的不算"少了"
			_at = Main.GameUpdateCount; _what = $"{name}×{count}";
			_tagHead = (preview.StartsWith("拆成") ? "分解了 " : "转化了 ") + name + (count > 1 ? $" x{count}" : "");
			if (Main.netMode == NetmodeID.MultiplayerClient)
			{
				var pk = ModContent.GetInstance<AiTerra>().GetPacket();
				pk.Write(Pk); pk.Write(type); pk.Write(count); pk.Write(prefix);
				// 11-26:带上本机的位置。刚传送/刚走过来时服务器那边人的位置还是旧的,产物会生成在服务器以为的地方(实测刚 tp 到湖边 3 秒就扔,5 个火把换的东西一件没看到)
				pk.Write(p.Center.X); pk.Write(p.Center.Y); pk.Write(p.shimmerWet);
				pk.Send();
			}
			else Run(p, type, count, prefix, p.Center, p.shimmerWet);
			ok = true;
			DiagLog.Write($"[shimmer] {_what} 放进微光 → {preview}");
			return $"{_what} 放进微光:{preview}";
		}

		public static void Receive(BinaryReader r, int sender)
		{
			int type = r.ReadInt32(), count = r.ReadInt32(), prefix = r.ReadInt32();
			float ax = r.ReadSingle(), ay = r.ReadSingle(); bool wetIn = r.ReadBoolean();
			if (Main.netMode != NetmodeID.Server || sender < 0 || sender >= Main.maxPlayers) return;
			var p = Main.player[sender];
			if (p == null || !p.active || count <= 0 || type <= 0 || type >= ItemLoader.ItemCount) return;
			Run(p, type, count, prefix, new Vector2(ax, ay), wetIn);
		}

		// 服务器/单人:人脚下生成这件物品,调原版 GetShimmered,产物(原地变的那件 + 新生成的)交给这个人捡
		static void Run(Player p, int type, int count, int prefix, Vector2 at, bool inShimmer)
		{
			var activeBefore = new bool[Main.maxItems];
			for (int i = 0; i < Main.maxItems; i++) activeBefore[i] = Main.item[i].active;
			int idx = Item.NewItem(new EntitySource_Misc("terrablind_shimmer"), (int)at.X - 8, (int)at.Y - 8, 16, 16, type, count, true, prefix);
			if (idx < 0 || idx >= Main.maxItems) return;
			GetShimmeredMI?.Invoke(Main.item[idx], null);
			// 【产物别带 shimmered】(11-26 P0-3 查出来的丢材料原因):原版拆出来的每件都 shimmered=true,两件 shimmered 的掉落物叠在一起会互相推开
			// (Item.UpdateItem 里按距离倒数推,贴在一起时推力封顶 10 倍,一帧几像素地往两边飞),shimmered 的还要速度 <0.2 才能捡。
			// 我们把所有产物都放在人身子正中,服务器上它们就互相弹开,弹到几格外(人吸不到,走开了才"晚到"),弹进微光湖的沉到湖底就找不回来了
			// (鱼 23:00 拆合烈火手套那段:产物 90 帧没进包 7 次,岩浆石/机械手套/巨型鸟妖之羽)。
			// 人站在岸上(不泡在微光里)时产物不在微光里,清掉 shimmered 就是普通掉落物,放在人身上马上吸进包;
			// 人泡在微光里时清了会被再转一次(再拆一层),只好保留,用 145 号包把 shimmered 同步给客户端,并且横着错开放免得互相推
			bool keepShimmered = inShimmer;
			int n = 0;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (i != idx && (activeBefore[i] || !it.active)) continue;
				if (it.active)
				{
					it.shimmerTime = 0f;
					it.velocity = Vector2.Zero;
					it.Center = keepShimmered ? at + new Vector2(((n % 5) - 2) * 18f, 0f) : at;
					it.shimmered = keepShimmered;
					it.playerIndexTheItemIsReservedFor = p.whoAmI;
					it.noGrabDelay = 0;
					n++;
				}
				if (Main.netMode == NetmodeID.Server)
				{
					NetMessage.SendData(keepShimmered && it.active ? 145 : MessageID.SyncItem, -1, -1, null, i, keepShimmered ? 1f : 0f);
					if (it.active) NetMessage.SendData(MessageID.ItemOwner, -1, -1, null, i);
				}
			}
			if (Main.netMode == NetmodeID.Server) System.Console.WriteLine($"[AiTerra] {p.name} 微光转换 {Lang.GetItemNameValue(type)}×{count}");
		}

		// 本机:扣完 SettleTicks 帧后看背包多了/少了什么,记结果、发事件 shimmer_done
		public static void Tick(Player p)
		{
			TickGo(p);
			if (_before == null) return;
			uint age = Main.GameUpdateCount - _at;
			if (age < SettleTicks) return;
			var after = Counts(p);
			bool allIn = _expect.Count > 0 && _expect.All(kv => after.GetValueOrDefault(kv.Key) - _before.GetValueOrDefault(kv.Key) >= 1);
			var ground = OurOnGround(p);
			// 该出的都进包了,或者(算不出该出什么的)地上已经没有我们的产物:结;否则等,最多 MaxSettleTicks
			if (!(allIn || _expect.Count == 0 && ground.Count == 0 && age >= 90) && age < MaxSettleTicks)
			{
				if (age % MagnetEvery == 0) Magnet(p, ground);
				return;
			}
			var gained = after.Where(kv => kv.Value > _before.GetValueOrDefault(kv.Key)).Select(kv => (kv.Key, n: kv.Value - _before.GetValueOrDefault(kv.Key))).ToList();
			var lost = _before.Where(kv => kv.Value > after.GetValueOrDefault(kv.Key)).Select(kv => (kv.Key, n: kv.Value - after.GetValueOrDefault(kv.Key))).ToList();
			// 拿到的每样起个带词条的名字:新进包的不叠的那件(武器、饰品)按它自己的词条写("恶魔 永夜刃"),能叠的写物品名
			LastGained.Clear();
			foreach (var (t, n) in gained)
			{
				var fresh = NewInstances(p, t);
				// 12-03:Port145 堆叠下饰品/武器 maxStack=9999 但带 AllowReforgeForStackableItem,也按带词条的那件记(shimmer 模式按词条停要用)
				if (fresh.Count > 0 && fresh.All(f => f.maxStack == 1 || f.AllowReforgeForStackableItem))
					foreach (var f in fresh) LastGained.Add(new Got(t, 1, ItemNames.Full(f), f.prefix));
				else LastGained.Add(new Got(t, n, Lang.GetItemNameValue(t), 0));
			}
			LastOnGround.Clear();
			foreach (var it in ground) LastOnGround.Add($"{ItemNames.Full(it)}x{it.stack}@({(int)(it.Center.X / 16f)},{(int)(it.Center.Y / 16f)})");
			_before = null; _expect = null; _beforeRefs = null; _worldBefore = null;
			LastSettledAt = Main.GameUpdateCount;
			LastFailed = LastGained.Count == 0;
			string g = LastGained.Count > 0 ? string.Join("、", LastGained.Select(x => x.Name + "×" + x.Count)) : "什么也没捡到(钱币幸运/放出 NPC,或者背包满了掉在地上)";
			LastResult = $"{_what} → {g}" + (lost.Count > 0 ? ";另外少了 " + string.Join("、", lost.Select(x => Lang.GetItemNameValue(x.Key) + "×" + x.n)) : "")
				+ (LastOnGround.Count > 0 ? $";还有 {LastOnGround.Count} 件在地上没进包:" + string.Join("、", LastOnGround) + "(背包满?/loot_go 去捡)" : "");
			DiagLog.Write($"[shimmer] 结果({age} 帧):" + LastResult);
			ActionTags.Lines("shimmer", new[] { _tagHead }.Concat(LastGained.Count > 0 ? LastGained.Select(x => $"获得了 {x.Name} x{x.Count}") : new[] { "什么也没拿到" }).ToArray());
			EventBus.Emit("shimmer_done", "{\"result\":\"" + HttpServerSystem.JsonEscPublic(LastResult) + "\",\"gained\":["
				+ string.Join(",", LastGained.Select(x => "{\"id\":" + x.Type + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(x.Name) + "\",\"count\":" + x.Count
					+ (x.Prefix > 0 ? ",\"prefix\":\"" + HttpServerSystem.JsonEscPublic(ReforgeJob.PrefixName(x.Prefix)) + "\"" : "") + "}"))
				+ "],\"on_ground\":[" + string.Join(",", LastOnGround.Select(s => "\"" + HttpServerSystem.JsonEscPublic(s) + "\"")) + "]}");
		}

		// 这次转换前没有、现在在背包/虚空袋里的这种东西(对象不一样就是新进来的)
		static List<Item> NewInstances(Player p, int type)
		{
			var list = new List<Item>();
			void Scan(Item it) { if (it != null && !it.IsAir && it.type == type && (_beforeRefs == null || !_beforeRefs.Contains(it))) list.Add(it); }
			for (int i = 0; i < 58; i++) Scan(p.inventory[i]);
			if (p.bank4?.item != null) foreach (var it in p.bank4.item) Scan(it);
			return list;
		}

		// 地上还没进包的我们的产物:转换后才出现的掉落物,种类在 _expect 里(算不出的话种类不限),留给本机捡的,离人 40 格内
		static List<Item> OurOnGround(Player p)
		{
			var list = new List<Item>();
			if (_worldBefore == null) return list;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it == null || !it.active || it.IsAir || i < _worldBefore.Length && _worldBefore[i]) continue;
				if (_expect.Count > 0 && !_expect.ContainsKey(it.type)) continue;
				if (it.playerIndexTheItemIsReservedFor != p.whoAmI && Main.netMode != NetmodeID.SinglePlayer) continue;
				if (Vector2.Distance(it.Center, p.Center) > 40 * 16f) continue;
				list.Add(it);
			}
			return list;
		}

		// 还在地上的产物挪到人身上(背包有地方才挪,没地方挪了也捡不起来)。本机是这几件的 owner,本机改位置,下一帧原版拾取就收进包(拾取时原版自己发 21 号包让服务器删掉地上那件)
		static void Magnet(Player p, List<Item> ground)
		{
			foreach (var it in ground)
			{
				if (!p.CanAcceptItemIntoInventory(it) || !p.ItemSpace(it).CanTakeItem) continue;
				if (Vector2.Distance(it.Center, p.Center) < 24f && !it.shimmered) continue;   // 已经在身上了,等原版吸
				if (p.shimmerWet) continue;   // 人泡在微光里,别把 shimmered=false 的东西拖进来再转一次
				it.Center = p.Center;
				it.velocity = Vector2.Zero;
				it.noGrabDelay = 0;
				it.shimmerTime = 0f;
				if (!ShimmerAt(it)) it.shimmered = false;
				DiagLog.Write($"[shimmer] 产物 {ItemNames.Full(it)}x{it.stack} 还在地上,挪到人身上");
			}
		}

		static bool ShimmerAt(Item it)
		{
			int x = (int)(it.Center.X / 16f), y = (int)(it.Center.Y / 16f);
			return WorldGen.InWorld(x, y, 1) && Main.tile[x, y].LiquidAmount > 0 && Main.tile[x, y].LiquidType == LiquidID.Shimmer;
		}

		public static bool Busy => _before != null;

		// 给 /craft 等:微光产物还没收完就等一会(HTTP 线程里调,不能在主线程调)。返回等了多少毫秒
		public static int WaitSettled(int maxMs)
		{
			int waited = 0;
			while ((Busy || Going) && waited < maxMs) { System.Threading.Thread.Sleep(50); waited += 50; }
			return waited;
		}
	}
}
