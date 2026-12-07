using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 卖东西(11-08 主播要研究赚钱)。tb_buy 的反面:挑价钱最好的 NPC → 走过去 → 开店 → 一帧卖一格 → 关店。
	// 卖价全照原版(Player.GetItemExpectedPrice 的 IL 核过):卖价 = round(商店价值 / NPC 价格系数),SellItem 再 /5、不足 1 按 1。
	// NPC 心情越好价格系数越低,卖得越贵;骷髅商人这类没有心情的按 1 算。
	// 两种挑货:
	//   · items 点名:按名字(中文名、英文内部名、id)卖,可以"留 N 个";只挡收藏的、钱币、mod 自己的、身上最好的镐、不值钱的。
	//   · min_price 扫货:单价(按选中的 NPC 算)不低于这个数的都卖,但热键栏、工具武器装备、弹药鱼饵、药水食物、
	//     召唤 Boss 用的、加血加魔的、建材一律不动。要卖这些得点名。
	// preview 只算不走:报选哪个 NPC、每样卖多少、哪些不卖、为什么
	public static class SellJob
	{
		public sealed class Want { public string Name; public int Keep; }

		sealed class Line
		{
			public int Slot, Type, Count;
			public string Name;
			public long Unit;
		}

		enum Ph { Idle, Walk, Shop, Done }
		static Ph _ph = Ph.Idle;
		static int _who = -1, _walks, _wait, _next;
		static List<Line> _lines = new();
		static readonly List<(string name, int count, long got)> _sold = new();
		static readonly List<(string name, string why)> _skipped = new();
		static long _moneyBefore, _gained;
		public static long Gained => _gained;
		public static string SoldText => string.Join("、", _sold.Select(s => s.count > 1 ? $"{s.name}x{s.count}" : s.name));
		static double _price;
		const int MaxWalks = 4;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Shop;

		static string J(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		// ---------- 价钱 ----------

		// 在价格系数 adj 的 NPC 那里一件卖多少(铜)。0 = 商人不收
		static long UnitAt(Item it, double adj)
		{
			if (it == null || it.IsAir || it.shopSpecialCurrency != -1) return 0;
			int sv = it.GetStoreValue();
			if (sv <= 0) return 0;
			long sell = (long)Math.Round(sv / (adj > 0 ? adj : 1.0));
			long u = sell / 5;
			return u < 1 ? 1 : u;
		}

		static bool HasShop(NPC n) => NPCShopDatabase.TryGetNPCShop(NPCShopDatabase.GetShopName(n.type, "Shop"), out _);

		static double Adj(Player p, NPC n) => Main.ShopHelper.GetShoppingSettings(p, n).PriceAdjustment;

		static string Job(NPC n) => Lang.GetNPCNameValue(n.type);

		// 【卖给最近的】(主播 11-10:"直接卖最近的,而不是最快乐的,卖最快乐会导致寻路走到很远的地方去")。
		// 以前挑价钱最好的(差不到 0.05 才比远近),为多卖几个点穿半张地图。要指定谁,给 npc(名字/职业对得上的里面还是挑最近的)
		static NPC PickNpc(Player p, string want, out string why)
		{
			why = "";
			var cands = new List<NPC>();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || !n.townNPC || !HasShop(n)) continue;
				if (!string.IsNullOrEmpty(want) && !(n.GivenOrTypeName.Contains(want) || Job(n).Contains(want))) continue;
				cands.Add(n);
			}
			if (cands.Count == 0)
			{
				why = string.IsNullOrEmpty(want) ? "世界里没有开店的 NPC" : $"没有叫「{want}」、开店的 NPC";
				return null;
			}
			return cands.OrderBy(n => Vector2.Distance(p.Center, n.Center)).First();
		}

		// "1铂2金50银" / "50银" / "3g" / 纯数字(铜) → 铜
		public static long ParseCoins(string s)
		{
			if (string.IsNullOrWhiteSpace(s)) return -1;
			s = s.Trim().ToLowerInvariant();
			if (long.TryParse(s, out long plain)) return plain;
			long total = 0, num = 0;
			bool any = false;
			foreach (char c in s)
			{
				if (char.IsDigit(c)) { num = num * 10 + (c - '0'); continue; }
				long mul = c switch { '铂' or 'p' => 1000000, '金' or 'g' => 10000, '银' or 's' => 100, '铜' or 'c' => 1, _ => 0 };
				if (mul == 0) continue;
				total += num * mul;
				num = 0;
				any = true;
			}
			return any ? total + num : -1;
		}

		// ---------- 挑货 ----------

		static bool IsMine(Item it) => it.ModItem?.Mod?.Name == "AiTerra";

		// 点名也不卖
		static string Hard(Player p, int slot, Item it, double adj)
		{
			if (it.favorited) return "收藏的";
			if (it.IsACoin) return "钱币";
			if (IsMine(it)) return "mod 自己的东西";
			if (it.type == ItemID.MoneyTrough) return "钱币槽(自动存钱用)";
			// 【回城物品点名也不卖】(11-19 联机第五天 鱼 bug 10:items 点名"魔镜",热键栏正在用的那面跟着一起卖了),见 SellPolicy.IsTravel
			if (SellPolicy.IsTravel(it)) return "回城物品(魔镜/手机/海螺一类),一律不卖";
			// 11-30 传奇档第 22 条
			if (TailFish.IsKnot(it)) return "鲸尾结(钓鱼饵,不消耗),一律不卖";
			if (slot == ClearWay.PickSlot(p)) return "身上最好的镐";
			if (UnitAt(it, adj) <= 0) return "商人不收";
			return null;
		}

		// 召唤 Boss 的材料。wiki 赚钱指南特别提醒别卖:打 Boss 比卖材料赚得多
		static readonly HashSet<int> SummonMats = new()
		{
			ItemID.Lens, ItemID.RottenChunk, ItemID.Vertebrae,
			ItemID.SoulofSight, ItemID.SoulofMight, ItemID.SoulofFright,
			ItemID.GuideVoodooDoll, ItemID.ClothierVoodooDoll, ItemID.TruffleWorm, ItemID.EmpressButterfly,
		};

		static readonly HashSet<int> Keys = new()
		{
			ItemID.GoldenKey, ItemID.ShadowKey, ItemID.LightKey, ItemID.NightKey,
			ItemID.JungleKey, ItemID.CorruptionKey, ItemID.CrimsonKey, ItemID.HallowedKey, ItemID.FrozenKey, ItemID.DungeonDesertKey,
		};

		static readonly HashSet<int> Crafting = new()
		{
			ItemID.Amethyst, ItemID.Topaz, ItemID.Sapphire, ItemID.Emerald, ItemID.Ruby, ItemID.Diamond, ItemID.Amber, ItemID.Acorn,
			ItemID.SoulofLight, ItemID.SoulofNight, ItemID.SoulofFlight,
		};

		static readonly HashSet<int> Travel = new()
		{
			ItemID.MagicMirror, ItemID.IceMirror, ItemID.CellPhone, ItemID.Shellphone, ItemID.ShellphoneSpawn,
			ItemID.ShellphoneOcean, ItemID.ShellphoneHell, ItemID.MagicConch, ItemID.DemonConch,
			ItemID.BugNet, ItemID.GoldenBugNet, ItemID.FireproofBugNet,
			ItemID.RecallPotion, ItemID.TeleportationPotion, ItemID.WormholePotion, ItemID.PotionOfReturn,
		};

		// 扫货不卖,点名才卖
		static string Soft(int slot, Item it)
		{
			if (slot < 10) return "热键栏";
			if (it.pick > 0 || it.axe > 0 || it.hammer > 0 || it.fishingPole > 0 || Travel.Contains(it.type)) return "工具";
			if (it.bait > 0) return "鱼饵";
			if (BuffStations.Is(it)) return "放置类增益物(篝火/心灯/水晶球等,放存钱罐里给 buff)";
			if (it.ammo > 0) return "弹药";
			if (it.damage > 0) return "武器";
			if (it.defense > 0 || it.headSlot >= 0 || it.bodySlot >= 0 || it.legSlot >= 0 || it.accessory || it.vanity || it.wingSlot > 0) return "装备";
			if (it.mountType >= 0 || it.buffType > 0 && (Main.vanityPet[it.buffType] || Main.lightPet[it.buffType]) || it.shoot > 0 && Main.projHook[it.shoot]) return "坐骑宠物钩爪";
			if (it.type is ItemID.LifeCrystal or ItemID.LifeFruit or ItemID.ManaCrystal) return "加血加魔";
			// 回忆药水不加血也没 buff,11-08 预览里被扫进去了:喝的、吃的一律不扫
			if (it.healLife > 0 || it.healMana > 0 || it.buffType > 0 && it.consumable
				|| it.consumable && it.useStyle is ItemUseStyleID.DrinkLiquid or ItemUseStyleID.EatFood) return "药水食物";
			if (ItemID.Sets.SortingPriorityBossSpawns[it.type] >= 0 || SummonMats.Contains(it.type)) return "召唤 Boss 用";
			if (Keys.Contains(it.type)) return "钥匙";
			// 锭做装备、宝石和橡实种宝石树、魂做翅膀和召唤物。扫"5银以上"会把 185 个神圣锭一起卖掉
			// 11-18 鱼报钛金锭被卖:魂、四柱碎片、水晶碎块、矿这些也归到合成材料(SellPolicy.IsCraftMaterial),扫货不扫
			if (it.createTile == TileID.MetalBars || Crafting.Contains(it.type) || SellPolicy.IsCraftMaterial(it)) return "合成材料(锭/宝石/橡实/魂/碎片)";
			if (CraftCoordinator.IsWood(it.type)) return "建材";
			if (it.createTile >= 0 && (Main.tileSolid[it.createTile] || TileID.Sets.Platforms[it.createTile] || Main.tileRope[it.createTile] || TileID.Sets.Torch[it.createTile])) return "建材";
			return null;
		}

		static string Norm(string s) => (s ?? "").Replace(" ", "").Replace("'", "").Replace("’", "").Replace("_", "").ToLowerInvariant();

		static string Key(int type) =>
			type < ItemID.Count ? (ItemID.Search.TryGetName(type, out string n) ? n : "") : ItemLoader.GetItem(type)?.Name ?? "";

		// 一个名字在背包里对应哪种物品:id、一模一样的名字优先,否则名字里含这几个字的;对上好几种就不猜
		static int Resolve(Player p, string name, out string why)
		{
			why = "";
			string q = Norm(name);
			if (q.Length == 0) { why = "空名字"; return -1; }
			var types = new HashSet<int>();
			for (int i = 0; i < 50; i++) { var it = p.inventory[i]; if (it != null && !it.IsAir) types.Add(it.type); }
			if (int.TryParse(q, out int id)) { if (types.Contains(id)) return id; why = "背包里没有"; return -1; }
			var exact = types.Where(t => Norm(Lang.GetItemNameValue(t)) == q || Norm(Key(t)) == q).ToList();
			if (exact.Count == 1) return exact[0];
			var part = types.Where(t => Norm(Lang.GetItemNameValue(t)).Contains(q) || Norm(Key(t)).Contains(q)).ToList();
			if (part.Count == 1) return part[0];
			if (part.Count == 0) { why = "背包里没有"; return -1; }
			why = "对上好几种:" + string.Join("、", part.Take(6).Select(t => Lang.GetItemNameValue(t))) + ",写全一点";
			return -1;
		}

		// keep 的名字 → 背包里对应的物品种类(背包里没有的不用管)。
		// 【类别名】(11-19 克 bug 9):souls/魂、keys/钥匙、summons/召唤物、ammo/弹药(在用武器的弹药) → 背包里这一类的全部种类,见 KeepList.CategoryToken
		public static HashSet<int> KeepTypes(List<string> names)
		{
			var set = new HashSet<int>();
			var p = Main.LocalPlayer;
			if (p == null || names == null) return set;
			foreach (var n in names)
			{
				if (KeepList.CategoryToken(n) is { } tok)
				{
					for (int i = 0; i < 58 && i < p.inventory.Length; i++)
						if (p.inventory[i] is { IsAir: false } it && KeepList.CategoryMatch(p, it, tok)) set.Add(it.type);
					continue;
				}
				int t = Resolve(p, n, out _);
				if (t >= 0) set.Add(t);
			}
			return set;
		}

		static List<Line> Plan(Player p, List<Want> wants, long minPrice, HashSet<int> keepTypes, double adj, List<(string, string)> skipped, bool policy = false)
		{
			var lines = new List<Line>();
			var taken = new HashSet<int>();   // 已经排上的格
			if (wants != null)
				foreach (var w in wants)
				{
					int type = Resolve(p, w.Name, out string why);
					if (type < 0) { skipped.Add((w.Name, why)); continue; }
					string nm = Lang.GetItemNameValue(type);
					if (keepTypes.Contains(type)) { skipped.Add((nm, "在 keep 里")); continue; }
					// 从背包后面往前卖,留下的那些在前面
					var slots = Enumerable.Range(0, 50).Where(i => p.inventory[i] is { IsAir: false } it && it.type == type).ToList();
					int total = slots.Sum(i => p.inventory[i].stack);
					int toSell = total - Math.Max(0, w.Keep);
					if (toSell <= 0) { skipped.Add((nm, $"只有 {total} 个,要留 {w.Keep}")); continue; }
					foreach (int i in slots.OrderByDescending(i => i))
					{
						if (toSell <= 0) break;
						var it = p.inventory[i];
						string hard = Hard(p, i, it, adj);
						if (hard != null) { skipped.Add((nm, hard)); continue; }
						int n = Math.Min(toSell, it.stack);
						lines.Add(new Line { Slot = i, Type = type, Count = n, Name = nm, Unit = UnitAt(it, adj) });
						taken.Add(i);
						toSell -= n;
					}
				}
			if (minPrice >= 0)
			{
				var why = new Dictionary<string, int>();
				for (int i = 0; i < 50; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir || taken.Contains(i) || keepTypes.Contains(it.type)) continue;
					long unit = UnitAt(it, adj);
					if (unit < minPrice) continue;
					string no = Hard(p, i, it, adj) ?? Soft(i, it);
					if (no != null) { why[no] = why.GetValueOrDefault(no) + 1; continue; }
					lines.Add(new Line { Slot = i, Type = it.type, Count = it.stack, Name = it.Name, Unit = unit });
				}
				foreach (var kv in why) skipped.Add(($"单价够但不扫的 {kv.Value} 格", kv.Key));
			}
			if (policy)
			{
				// 出售策略(11-15 主播定,见 SellPolicy):魔杖/宠物/矿车/不能飞的坐骑/时装/淘汰的工具和护甲。手上拿着的不卖
				for (int i = 0; i < 50; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir || taken.Contains(i) || keepTypes.Contains(it.type) || i == p.selectedItem) continue;
					string reason = SellPolicy.Why(p, it);
					if (reason == null) continue;
					string no = Hard(p, i, it, adj);
					if (no != null) { skipped.Add((it.Name, reason + ",但" + no)); continue; }
					lines.Add(new Line { Slot = i, Type = it.type, Count = it.stack, Name = it.Name + "(" + reason + ")", Unit = UnitAt(it, adj) });
					taken.Add(i);
				}
			}
			return lines;
		}

		// ---------- 接口 ----------

		static string NpcJson(Player p, NPC n) =>
			"{\"who\":" + n.whoAmI + ",\"name\":\"" + J(n.GivenOrTypeName) + "\",\"job\":\"" + J(Job(n)) + "\",\"price\":"
			+ Adj(p, n).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
			+ ",\"dist\":" + (int)(Vector2.Distance(p.Center, n.Center) / 16f) + "}";

		static void AppendLines(StringBuilder sb, List<Line> lines)
		{
			sb.Append("\"lines\":[");
			for (int i = 0; i < lines.Count; i++)
			{
				var l = lines[i];
				if (i > 0) sb.Append(',');
				sb.Append("{\"slot\":").Append(l.Slot).Append(",\"name\":\"").Append(J(l.Name)).Append("\",\"count\":").Append(l.Count)
				  .Append(",\"unit\":").Append(l.Unit).Append(",\"total\":").Append(l.Unit * l.Count)
				  .Append(",\"text\":\"").Append(J(Shop.Coins(l.Unit * l.Count))).Append("\"}");
			}
			long sum = lines.Sum(l => l.Unit * l.Count);
			sb.Append("],\"total\":").Append(sum).Append(",\"total_text\":\"").Append(J(Shop.Coins(sum))).Append('"');
		}

		static void AppendSkipped(StringBuilder sb, IEnumerable<(string name, string why)> skipped)
		{
			sb.Append(",\"skipped\":[");
			bool first = true;
			foreach (var (name, why) in skipped)
			{
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"name\":\"").Append(J(name)).Append("\",\"why\":\"").Append(J(why)).Append("\"}");
			}
			sb.Append(']');
		}

		// preview:只算不走
		public static string PreviewJson(List<Want> wants, long minPrice, HashSet<int> keep, string npc, bool policy = false)
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return "{\"ok\":false,\"error\":\"no_player\"}";
			if ((wants == null || wants.Count == 0) && minPrice < 0 && !policy) return "{\"ok\":false,\"error\":\"要给 items 或 min_price\"}";
			var n = PickNpc(p, npc, out string why);
			if (n == null) return "{\"ok\":false,\"error\":\"" + J(why) + "\"}";
			var skipped = new List<(string, string)>();
			var lines = Plan(p, wants, minPrice, keep, Adj(p, n), skipped, policy);
			// 价格是估计:原版 NPC 心情里"喜不喜欢这个环境"按【人站的地方】算,走到他身边开店时会重算。
			// 11-08 实测在 66 格外估系数 1.5,到身边按 1.28 卖,多卖 17%
			var sb = new StringBuilder("{\"ok\":true,\"preview\":true,\"estimate\":true,\"note\":\"价格按人现在站的地方估,走到 NPC 身边开店时原版按那里重算,实际以卖出为准\",\"npc\":").Append(NpcJson(p, n)).Append(',');
			AppendLines(sb, lines);
			AppendSkipped(sb, skipped);
			sb.Append(",\"npcs\":[");
			bool first = true;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var m = Main.npc[i];
				if (!m.active || !m.townNPC || !HasShop(m)) continue;
				if (!first) sb.Append(',');
				first = false;
				sb.Append(NpcJson(p, m));
			}
			sb.Append("],\"money\":\"").Append(J(Shop.Coins(Shop.Money(p)))).Append("\"}");
			return sb.ToString();
		}

		public static bool Start(List<Want> wants, long minPrice, HashSet<int> keep, string npc, out string why, bool policy = false)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy: 上一单还在卖,/sell_stop 停掉再发"; return false; }
			if ((wants == null || wants.Count == 0) && minPrice < 0 && !policy) { why = "要给 items、min_price 或 policy"; return false; }
			var n = PickNpc(p, npc, out why);
			if (n == null) return false;
			_skipped.Clear();
			_sold.Clear();
			_price = Adj(p, n);
			_lines = Plan(p, wants, minPrice, keep, _price, _skipped, policy);
			if (_lines.Count == 0)
			{
				why = "没有要卖的:" + (_skipped.Count == 0 ? "单价都不够" : string.Join(";", _skipped.Take(8).Select(s => $"{s.name} {s.why}")));
				return false;
			}
			_who = n.whoAmI;
			_walks = _wait = _next = 0;
			_gained = 0;
			Outcome = "running";
			Reason = "";
			_ph = Ph.Walk;
			DiagLog.Write($"[sell] 去 {n.GivenOrTypeName}({Job(n)} 价格系数 {_price:0.00})那里卖 {_lines.Count} 格,估计 {Shop.Coins(_lines.Sum(l => l.Unit * l.Count))}");
			return true;
		}

		// 存箱前先卖(11-15 主播"存箱前先卖"):radius 格内有开店 NPC、背包里有出售策略要卖的才开卖。
		// 卖不了(没 NPC、太远、没东西)返回 false,why 写原因,存箱照常
		// keep:这些种类不卖(11-18:/stash、/home_stash 的 keep 名单以前管不到这一步)
		public static bool StartPolicyNear(int radius, out string why, HashSet<int> keep = null)
		{
			why = "";
			keep ??= new HashSet<int>();
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "上一单还在卖"; return false; }
			var n = PickNpc(p, "", out why);
			if (n == null) return false;
			int dist = (int)(Vector2.Distance(p.Center, n.Center) / 16f);
			if (dist > radius) { why = $"最近的开店 NPC {n.GivenOrTypeName} 在 {dist} 格外"; return false; }
			var lines = Plan(p, null, -1, keep, Adj(p, n), new List<(string, string)>(), true);
			if (lines.Count == 0) { why = "没有出售策略要卖的"; return false; }
			return Start(null, -1, keep, "", out why, true);
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk && RecedingNav.Active) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			if (_ph == Ph.Shop)
			{
				var p = Main.LocalPlayer;
				if (p != null) _gained = Shop.Money(p) - _moneyBefore;
				if (BotShop.IsOpen()) BotShop.TryClose(out _);
			}
			_ph = Ph.Done;
			Outcome = outcome;
			Reason = reason;
			DiagLog.Write($"[sell] 结束 {outcome} {reason} 卖了 {_sold.Count} 格 得 {Shop.Coins(_gained)}");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			var n = Main.npc[_who];
			if (!n.active || !n.townNPC) { Finish("failed", "那个 NPC 不见了"); return; }

			if (_ph == Ph.Walk)
			{
				if (RecedingNav.Active) return;
				if (BotShop.InTalkRange(p, n))
				{
					if (!BotShop.Open(n.whoAmI)) { Finish("failed", "商店打不开:" + BotShop.Why); return; }
					_ph = Ph.Shop;
					_wait = 0;
					_moneyBefore = Shop.Money(p);
					return;
				}
				if (_walks >= MaxWalks) { Finish("failed", $"走不到 {n.GivenOrTypeName} 身边({RecedingNav.LastStop})"); return; }
				// 同买晶塔:目标是他脚下那格,走不到就往两边挪 2、4 格再试
				int[] offs = { 0, -2, 2, -4 };
				int gx = (int)(n.Center.X / 16) + offs[_walks % offs.Length], gy = (int)(n.Bottom.Y / 16) - 1;
				_walks++;
				RecedingNav.Start(gx, gy, RecedingNav.Mode.Near);
				return;
			}

			// Shop:等货架填好,然后一帧卖一格
			if (++_wait < 10) return;
			if (!BotShop.IsOpen(_who)) { Finish("failed", "商店被关了:" + BotShop.Why); return; }
			if (_next >= _lines.Count)
			{
				Finish("done", _skipped.Count > 0 ? $"有 {_skipped.Count} 项没卖" : "");
				return;
			}
			var l = _lines[_next++];
			// 排单以后背包可能变了(自动存钱、捡东西):那一格不是这种东西了就跳过
			var it = p.inventory[l.Slot];
			if (it == null || it.IsAir || it.type != l.Type) { _skipped.Add((l.Name, "那一格变了")); return; }
			int count = Math.Min(l.Count, it.stack);
			long before = Shop.Money(p);
			if (!Shop.SellSome(p, l.Slot, count, out string why)) { _skipped.Add((l.Name, why)); return; }
			_sold.Add((l.Name, count, Shop.Money(p) - before));
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var n = _who >= 0 && _who < Main.maxNPCs ? Main.npc[_who] : null;
			long gained = _ph == Ph.Shop && p != null ? Shop.Money(p) - _moneyBefore : _gained;
			var sb = new StringBuilder("{\"outcome\":\"").Append(Outcome).Append("\",\"done\":").Append(Outcome == "done" ? "true" : "false")
				.Append(",\"running\":").Append(IsRunning ? "true" : "false").Append(",\"phase\":\"").Append(_ph).Append('"');
			if (n != null && p != null && _ph != Ph.Idle)
				sb.Append(",\"npc\":{\"name\":\"").Append(J(n.GivenOrTypeName)).Append("\",\"job\":\"").Append(J(Job(n)))
				  .Append("\",\"price\":").Append(_price.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).Append('}');
			sb.Append(",\"sold\":[");
			for (int i = 0; i < _sold.Count; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append("{\"name\":\"").Append(J(_sold[i].name)).Append("\",\"count\":").Append(_sold[i].count)
				  .Append(",\"got\":").Append(_sold[i].got).Append(",\"text\":\"").Append(J(Shop.Coins(_sold[i].got))).Append("\"}");
			}
			sb.Append("],\"gained\":").Append(gained).Append(",\"gained_text\":\"").Append(J(Shop.Coins(gained))).Append('"')
			  .Append(",\"left\":").Append(Math.Max(0, _lines.Count - _next));
			AppendSkipped(sb, _skipped);
			sb.Append(",\"reason\":\"").Append(J(Reason)).Append('"');
			if (p != null) sb.Append(",\"money\":\"").Append(J(Shop.Coins(Shop.Money(p)))).Append('"');
			return sb.Append('}').ToString();
		}
	}
}
