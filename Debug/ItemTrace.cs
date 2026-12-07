using System.Collections.Generic;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【调试:地上某种物品是怎么没的】(11-19 测撒旦军队胜利奖章:原版按玩家实例化掉的 15 枚,客户端约 100 帧后从地上消失,也没进背包)。
	// /debug_item_trace {"type":3817} 开、{"type":0} 关。开着时每帧扫 Main.item 里这一种:出现、消失、同一格被换成新对象、数量变化都记一行,
	// 同时记身上(背包、钱币弹药栏、鼠标、存钱罐/保险箱/护卫熔炉/虚空袋)这一种的总数变化
	public class ItemTrace : ModSystem
	{
		public static int Type;
		static readonly Dictionary<int, (Item obj, int stack, bool inst, int owner)> _seen = new();
		static int _have = -1;

		public static void Set(int type)
		{
			Type = type; _seen.Clear(); _have = -1;
			DiagLog.Write(type > 0 ? $"[itemtrace] 开始追踪 {Lang.GetItemNameValue(type)}({type})" : "[itemtrace] 关");
		}

		static int Count(Item[] arr)
		{
			int n = 0;
			if (arr == null) return 0;
			foreach (var it in arr) if (it != null && !it.IsAir && it.type == Type) n += it.stack;
			return n;
		}

		public override void PostUpdateEverything()
		{
			if (Type <= 0 || Main.dedServ) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				bool here = it != null && it.active && it.type == Type;
				bool had = _seen.TryGetValue(i, out var old);
				if (here && !had)
					DiagLog.Write($"[itemtrace] 出现 #{i} x{it.stack} 在({(int)(it.Center.X / 16f)},{(int)(it.Center.Y / 16f)}) instanced={it.instanced} 归属={it.playerIndexTheItemIsReservedFor} keep={it.keepTime} noGrab={it.noGrabDelay} 离人{(int)(Microsoft.Xna.Framework.Vector2.Distance(it.Center, p.Center) / 16f)}格");
				else if (!here && had)
				{
					string why = it == null ? "格子空了" : !ReferenceEquals(it, old.obj) ? $"这一格换成了新对象(type {it.type} active {it.active})" : !it.active ? "active=false" : $"变成 type {it.type}";
					DiagLog.Write($"[itemtrace] 消失 #{i} x{old.stack}:{why};离人{(it != null ? (int)(Microsoft.Xna.Framework.Vector2.Distance(it.Center, p.Center) / 16f) : -1)}格");
				}
				else if (here && (!ReferenceEquals(it, old.obj) || it.stack != old.stack || it.playerIndexTheItemIsReservedFor != old.owner))
					DiagLog.Write($"[itemtrace] 变了 #{i} x{old.stack}→x{it.stack} 同一对象={ReferenceEquals(it, old.obj)} 归属 {old.owner}→{it.playerIndexTheItemIsReservedFor} instanced={it.instanced}");
				if (here) _seen[i] = (it, it.stack, it.instanced, it.playerIndexTheItemIsReservedFor);
				else if (had) _seen.Remove(i);
			}
			int have = Count(p.inventory) + (Main.mouseItem?.type == Type ? Main.mouseItem.stack : 0)
				+ Count(p.bank.item) + Count(p.bank2.item) + Count(p.bank3.item) + Count(p.bank4.item);
			if (have != _have)
			{
				if (_have >= 0) DiagLog.Write($"[itemtrace] 身上(含存钱罐/虚空袋)总数 {_have}→{have}");
				_have = have;
			}
		}

		public override void OnWorldUnload() { _seen.Clear(); _have = -1; }
	}
}
