using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【哪些城镇 NPC 现在不在】(11-20 联机第六天 鱼 C:哥布林工匠死了,/reforge 只说"没有哥布林,去地下救",其实他早救过,
	// 死了以后有空房会自己回来)。/npc_homes 回包的 missing 用这个:
	//   - 原版"救过"标记(savedGoblin 等,跟世界存档,联机客户端也同步)为真、现在场上没有 → 死了/还没搬回来,不用再去救
	//   - 这次开游戏后见过、现在不在的其它城镇 NPC(10 秒扫一次)
	public class TownNpcSeen : ModSystem
	{
		static readonly HashSet<int> _seen = new();
		static uint _next;

		public override void OnWorldLoad() => _seen.Clear();

		public override void PostUpdateEverything()
		{
			if (Main.dedServ || Main.GameUpdateCount < _next) return;
			_next = Main.GameUpdateCount + 600;
			foreach (var n in Main.npc)
				if (n != null && n.active && n.townNPC && !NPCID.Sets.IsTownPet[n.type]) _seen.Add(n.type);
		}

		static IEnumerable<(int type, bool saved)> Rescued()
		{
			if (NPC.savedGoblin) yield return (NPCID.GoblinTinkerer, true);
			if (NPC.savedWizard) yield return (NPCID.Wizard, true);
			if (NPC.savedMech) yield return (NPCID.Mechanic, true);
			if (NPC.savedAngler) yield return (NPCID.Angler, true);
			if (NPC.savedStylist) yield return (NPCID.Stylist, true);
			if (NPC.savedTaxCollector) yield return (NPCID.TaxCollector, true);
			if (NPC.savedBartender) yield return (NPCID.DD2Bartender, true);
			if (NPC.savedGolfer) yield return (NPCID.Golfer, true);
		}

		public static bool Alive(int type) => Main.npc.Take(Main.maxNPCs).Any(n => n.active && n.type == type);

		public static string MissingJson()
		{
			var parts = new List<string>();
			var done = new HashSet<int>();
			foreach (var (type, _) in Rescued())
			{
				done.Add(type);
				if (Alive(type)) continue;
				parts.Add("{\"job\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetNPCNameValue(type)) + "\",\"type\":" + type
					+ ",\"why\":\"已经救过(原版记着),现在不在:死了或还没搬回来\",\"how\":\"不用再去救。原版定期检查,有空的合格房子就让一个 NPC 搬进来(一次一个);没空房就先盖一间/腾一间,/npc_homes 看谁 homeless\"}");
			}
			foreach (int type in _seen)
			{
				if (done.Contains(type) || Alive(type)) continue;
				parts.Add("{\"job\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetNPCNameValue(type)) + "\",\"type\":" + type
					+ ",\"why\":\"这次开游戏后见过,现在不在:死了或被赶走\",\"how\":\"入住条件还满足、有空的合格房子时原版会让他再搬来\"}");
			}
			return "[" + string.Join(",", parts) + "]";
		}
	}
}
