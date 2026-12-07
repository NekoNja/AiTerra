using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;

namespace AiTerra
{
	// 【买晶塔】(11-06 主播:要跑通购买流程,对应晶塔只能在对应地形买)。原版:
	//   · NPC 心情够好(商店价格系数 ≤0.9)才卖晶塔;
	//   · 卖哪种看【人跟他买的时候站在什么环境】,所以要找住在那个环境里、心情够好的 NPC,走到他身边买。
	// 这里:挑出能卖这种塔的 NPC(心情够 + 他那儿是这种环境) → 走过去 → 开商店 → 有这座塔就买一座 → 关店。
	// 没有合适的 NPC 就把每个 NPC 的心情原话报出来,看是缺邻居、太挤还是环境不对(要靠换房子解决)
	public static class PylonBuy
	{
		enum Ph { Idle, Walk, Shop, Done }
		static Ph _ph = Ph.Idle;
		static TeleportPylonType _type;
		static int _who = -1, _walks, _wait;
		const int MaxWalks = 4;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Shop;

		static string J(string s) => HttpServerSystem.JsonEscPublic(s);
		static Point16 TileOf(NPC n) => new((int)(n.Center.X / 16), (int)(n.Center.Y / 16));

		public static double Price(Player p, NPC n) => Main.ShopHelper.GetShoppingSettings(p, n).PriceAdjustment;

		// 【没有商店的 NPC 不卖晶塔】(11-16 bug 12:渔夫、护士被当成能卖晶塔,走过去报"商店打不开")。
		// 原版里向导、护士、渔夫、老人、税收官没有商店;城镇宠物(猫狗兔、城镇史莱姆)也没有。模组 NPC 一律当有
		static readonly HashSet<int> NoShop = new() { Terraria.ID.NPCID.Guide, Terraria.ID.NPCID.Nurse, Terraria.ID.NPCID.Angler, Terraria.ID.NPCID.OldMan, Terraria.ID.NPCID.TaxCollector };
		public static bool HasShop(NPC n) => !NoShop.Contains(n.type) && !Terraria.ID.NPCID.Sets.IsTownPet[n.type];

		// 每个城镇 NPC:价格系数、卖不卖晶塔、他那儿能买到哪几种、心情原话
		public static string ShopsJson()
		{
			var p = Main.LocalPlayer;
			// 11-20 联机第六天 bug 28:盖了三栋房子都是 1.50,站到军火商身边、把蒸汽朋克人搬来才降到 0.89 —— 原版心情的"群系"看的是【玩家】现在站在哪(ShopHelper 用 player.ZoneXXX),
			// 邻居看 NPC 周围。人离 NPC 远时这里的 price 不是他真卖给你的价;dist 给出离多远
			var sb = new StringBuilder("{\"ok\":true,\"note\":\"NPC 心情够好（价格系数 ≤0.9）才卖晶塔；卖哪种看人站在什么环境里跟他买，here 是他那儿能买的。心情里的【群系】按你现在站的位置算(原版规则),离 NPC 远时 price 不准:站到 NPC 身边(dist 小)再看、再买\",\"you_at\":[" + (int)(p.Center.X / 16f) + "," + (int)(p.Center.Y / 16f) + "],\"npcs\":[");
			bool first = true;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || !n.townNPC) continue;
				var s = Main.ShopHelper.GetShoppingSettings(p, n);
				var here = Pylons.TypesAt(TileOf(n));
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"who\":").Append(i).Append(",\"name\":\"").Append(J(n.GivenOrTypeName)).Append('"')
				  .Append(",\"job\":\"").Append(J(Lang.GetNPCNameValue(n.type))).Append('"')
				  .Append(",\"at\":[").Append(TileOf(n).X).Append(',').Append(TileOf(n).Y).Append(']')
				  .Append(",\"homeless\":").Append(n.homeless ? "true" : "false")
				  .Append(",\"dist\":").Append((int)(Vector2.Distance(p.Center, n.Center) / 16f))
				  .Append(",\"price\":").Append(s.PriceAdjustment.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
				  .Append(",\"has_shop\":").Append(HasShop(n) ? "true" : "false")
				  .Append(",\"sells_pylons\":").Append(HasShop(n) && s.PriceAdjustment <= 0.9 ? "true" : "false")
				  .Append(",\"here\":[").Append(string.Join(",", here.Select(t => "\"" + J(Pylons.Name(t)) + "\""))).Append(']')
				  .Append(",\"mood\":\"").Append(J((s.HappinessReport ?? "").Replace("\n", " ").Trim())).Append("\"}");
			}
			return sb.Append("]}").ToString();
		}

		public static bool Start(string spec, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy"; return false; }
			var t = Pylons.ParseType(spec);
			if (t == null) { why = $"认不出「{spec}」是哪种晶塔"; return false; }
			if (t == TeleportPylonType.Victory) { why = "万能晶塔要打完月亮领主才有人卖"; return false; }
			int item = Pylons.ItemOf(t.Value);
			if (p.inventory.Take(58).Any(it => it != null && !it.IsAir && it.type == item)) { why = $"背包里已经有{Pylons.Name(t.Value)}了"; return false; }

			// 挑:心情够 + 他那儿是这种环境;多个就挑最近的
			NPC best = null; float bd = float.MaxValue;
			var notes = new List<string>();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!n.active || !n.townNPC) continue;
				if (!HasShop(n)) continue;
				double price = Price(p, n);
				bool happy = price <= 0.9;
				bool biome = Pylons.BiomeOk(t.Value, TileOf(n), out _);
				if (happy && biome)
				{
					float d = Vector2.Distance(p.Center, n.Center);
					if (d < bd) { bd = d; best = n; }
				}
				else notes.Add($"{n.GivenOrTypeName}({Lang.GetNPCNameValue(n.type)}){(happy ? "" : $" 心情不够 {price:0.00}")}{(biome ? "" : " 不在这种环境")}");
			}
			if (best == null)
			{
				why = $"没有能卖{Pylons.Name(t.Value)}的 NPC：要住在这种环境里、心情系数 ≤0.9。" + string.Join("；", notes.Take(10)) + "。看 /pylon_shops 的 mood 是哪里不满意";
				return false;
			}
			_type = t.Value; _who = best.whoAmI; _walks = 0; _wait = 0;
			Outcome = "running"; Reason = "";
			_ph = Ph.Walk;
			DiagLog.Write($"[pylon-buy] 去 {best.GivenOrTypeName} 那里买{Pylons.Name(_type)}");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk && RecedingNav.Active) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			if (_ph == Ph.Shop && BotShop.IsOpen()) BotShop.TryClose(out _);
			_ph = Ph.Done; Outcome = outcome; Reason = reason;
			DiagLog.Write($"[pylon-buy] 结束 {outcome} {reason}");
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
					_ph = Ph.Shop; _wait = 0;
					return;
				}
				if (_walks >= MaxWalks) { Finish("failed", $"走不到 {n.GivenOrTypeName} 身边({RecedingNav.LastStop})"); return; }
				// 目标是他脚下站的那格(不是身子中间:屋里那格常被判成 goal_blocked);走不到就往两边挪 2、4 格再试
				int[] offs = { 0, -2, 2, -4 };
				int gx = (int)(n.Center.X / 16) + offs[_walks % offs.Length], gy = (int)(n.Bottom.Y / 16) - 1;
				_walks++;
				RecedingNav.Start(gx, gy, RecedingNav.Mode.Near);
				return;
			}

			// Shop:等一帧商店货架填好再看
			if (++_wait < 10) return;
			int item = Pylons.ItemOf(_type);
			var shop = Main.instance.shop[Main.npcShop].item;
			bool has = shop.Any(it => it != null && !it.IsAir && it.type == item);
			if (!has)
			{
				var pylonsHere = shop.Where(it => it != null && !it.IsAir && Pylons.TypeOfItem(it.type) != null).Select(it => it.Name).ToList();
				Finish("failed", $"{n.GivenOrTypeName} 的店里没有{Pylons.Name(_type)}" + (pylonsHere.Count > 0 ? $"，只有 {string.Join("、", pylonsHere)}（人站的地方算成了别的环境）" : "（店里一座晶塔都没有：心情不够或环境不对）"));
				return;
			}
			var r = BotShop.Buy(item, 1, true);
			if (r.Bought < 1) { Finish("failed", $"买不了:{r.Why}"); return; }
			Finish("done", $"从 {n.GivenOrTypeName} 那里买了一座{Pylons.Name(_type)}");
		}

		public static string StatusJson() =>
			"{\"outcome\":\"" + Outcome + "\",\"running\":" + (IsRunning ? "true" : "false") + ",\"phase\":\"" + _ph + "\""
			+ ",\"pylon\":\"" + (_ph == Ph.Idle ? "" : J(Pylons.Name(_type))) + "\",\"reason\":\"" + J(Reason) + "\"}";
	}
}
