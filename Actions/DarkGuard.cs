using System;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【饥荒世界黑暗保命】(11-29 天顶第 1 期,docs/ZENITH_ADAPT_20261129.md 一-2)。
	// 原版 DontStarveDarknessDamageDealer:人物中心那格亮度(Lighting.GetColor 的向量长度)< 0.1 时 darknessTimer 每帧 +1,
	// 到 120(2 秒)以后每 61 帧挨一下 250 伤害;FTW 下没有文字提示。光宠物、手上的火把都算亮。
	// 自动照明(AutoLighting)按周围平均亮度插火把,而且要给寻路、挖矿、盖房让路,2 秒内来不及,这里单独兜底:
	// 计时到 Trigger 帧(还没开始扣血)就按顺序:
	//   1. 喝光芒药水(当场生效,不占手)
	//   2. 光宠物栏空着、背包里有光宠物 → 戴上
	//   3. 手上举火把/荧光棒/蜡烛(PreItemCheck 里换手,原版 ItemCheck_EmitHeldItemLight 当帧就亮),顺便叫自动照明插一支;
	//      举 HoldTicks 帧放下,还黑的话计时重新从 0 数,到 Trigger 又举起来 —— 一直到不了 120
	// 举着光的时候 Combat 不开火(HoldsHand),比挨 250/秒划算
	public static class DarkGuard
	{
		public static bool Enabled = true;
		public const int Trigger = 30;
		const int HoldTicks = 240;
		const string Log = "[dark]";

		static int _home = -1, _borrowedFrom = -1, _prevSel = -1, _type;
		static Item _displaced;
		static uint _until, _noLightLogAt, _petTriedAt;
		public static int Shines, Pets, Holds;
		static string _last = "";

		public static bool Applies => Main.dontStarveWorld;
		public static int Timer => DontStarveDarknessDamageDealer.darknessTimer;
		public static bool HoldsHand => _home >= 0;

		// 普通火把/蜡烛沾水不亮,水下火把、荧光棒在水里也亮;挂在滑轮上都不亮(Player.ItemCheck_EmitHeldItemLight)
		static bool Glows(Player p, Item it)
		{
			if (it == null || it.IsAir || it.stack <= 0 || p.pulley) return false;
			int t = it.type;
			if (t is ItemID.Glowstick or ItemID.StickyGlowstick or ItemID.BouncyGlowstick or ItemID.SpelunkerGlowstick or ItemID.FairyGlowstick) return true;
			if (ItemID.Sets.Torches[t]) return !p.wet || ItemID.Sets.WaterTorches[p.BiomeTorchHoldStyle(t)];
			if (t is ItemID.Candle or ItemID.PlatinumCandle or ItemID.WaterCandle or ItemID.PeaceCandle or ItemID.ShadowCandle) return !p.wet;
			return false;
		}

		static int FindGlow(Player p)
		{
			int best = -1;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				if (!Glows(p, p.inventory[i])) continue;
				// 火把比荧光棒亮,有火把先举火把;快捷栏里的先用,不用挪格子
				bool torch = ItemID.Sets.Torches[p.inventory[i].type];
				if (best < 0) { best = i; continue; }
				bool bestTorch = ItemID.Sets.Torches[p.inventory[best].type];
				if (torch && !bestTorch || torch == bestTorch && i < 10 && best >= 10) best = i;
			}
			return best;
		}

		static Item FindShine(Player p)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false, type: ItemID.ShinePotion } it && it.stack > 0) return it;
			foreach (var it in ImproveBags.PotionBagItems(p))
				if (it is { IsAir: false, type: ItemID.ShinePotion } && it.stack > 0) return it;
			return null;
		}

		// PreItemCheck 每帧调(本地玩家、能自动)
		public static void Frame(Player p)
		{
			if (!Enabled || !Applies || p.dead || Manual.On || InventoryUi.HumanHandling(p)) { if (HoldsHand) Release(p, "停用"); return; }
			if (HoldsHand) { KeepHolding(p); return; }
			if (Timer < Trigger) return;

			// 1. 光芒药水
			if (!p.HasBuff(BuffID.Shine) && FindShine(p) is Item shine && CombinedHooks.CanUseItem(p, shine))
			{
				AutoConsume.Drink(p, shine);
				Shines++;
				Note(p, "黑处喝光芒药水");
				return;
			}
			// 2. 光宠物(一次没亮起来就别每帧换,隔 10 秒再试)
			if ((p.miscEquips[1] == null || p.miscEquips[1].IsAir) && Main.GameUpdateCount - _petTriedAt > 600)
			{
				for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir || it.buffType <= 0 || !Main.lightPet[it.buffType]) continue;
					_petTriedAt = Main.GameUpdateCount;
					(p.miscEquips[1], p.inventory[i]) = (it, new Item());
					if (Main.netMode == NetmodeID.MultiplayerClient)
					{
						NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: i);
						NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: PlayerItemSlotID.Misc0 + 1);
					}
					Pets++;
					Note(p, $"黑处戴上光宠物 {it.Name}");
					return;
				}
			}
			// 3. 举光源
			if (p.itemAnimation > 0) return;   // 挥到一半换手原版不认,等这一下挥完
			int slot = FindGlow(p);
			if (slot < 0)
			{
				if (Main.GameUpdateCount - _noLightLogAt > 600)
				{
					_noLightLogAt = Main.GameUpdateCount;
					Note(p, $"黑处没有光源(光芒药水/光宠物/火把/荧光棒都没有),计时 {Timer},到 120 开始每秒扣 250");
				}
				AutoLighting.Request();
				return;
			}
			_prevSel = p.selectedItem;
			_borrowedFrom = -1; _displaced = null;
			if (slot >= 10)
			{
				int home = -1;
				for (int i = 0; i < 10; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) { home = i; break; }
				if (home < 0) home = 9;
				_borrowedFrom = slot; _displaced = p.inventory[home];
				InventorySwap.SwapSlots(slot, home);
				slot = home;
			}
			_home = slot;
			_type = p.inventory[slot].type;
			_until = Main.GameUpdateCount + HoldTicks;
			Holds++;
			p.selectedItem = slot;
			p.controlUseItem = false;
			AutoLighting.Request();
			Note(p, $"黑处举起 {p.inventory[slot].Name}(计时 {Timer})");
		}

		static void KeepHolding(Player p)
		{
			var it = p.inventory[_home];
			if (it == null || it.IsAir || it.type != _type || !Glows(p, it)) { Release(p, "手上的光源不亮了(沾水/用完)"); return; }
			if (Main.GameUpdateCount >= _until) { Release(p, null); return; }
			if (p.itemAnimation == 0) p.selectedItem = _home;
			p.controlUseItem = false;
			p.releaseUseItem = false;
		}

		static void Release(Player p, string why)
		{
			if (_borrowedFrom >= 0 && _home >= 0 && ReferenceEquals(p.inventory[_borrowedFrom], _displaced))
				InventorySwap.SwapSlots(_borrowedFrom, _home);
			if (_prevSel >= 0 && p.itemAnimation == 0) p.selectedItem = _prevSel;
			if (why != null) DiagLog.Write($"{Log} 放下光源:{why}");
			_home = _borrowedFrom = _prevSel = -1; _displaced = null;
		}

		static void Note(Player p, string s)
		{
			_last = s;
			int x = (int)(p.Center.X / 16f), y = (int)(p.Center.Y / 16f);
			DiagLog.Write($"{Log} {s} @({x},{y})");
		}

		public static void Reset() { _home = _borrowedFrom = _prevSel = -1; _displaced = null; }

		// /situation 一行
		public static string Line(Player p)
		{
			if (!Applies) return "";
			bool pet = p.miscEquips[1] != null && !p.miscEquips[1].IsAir;
			int shine = 0, glow = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir) continue;
				if (it.type == ItemID.ShinePotion) shine += it.stack;
				else if (i < 50 && Glows(p, it)) glow += it.stack;
			}
			foreach (var it in ImproveBags.PotionBagItems(p)) if (it is { IsAir: false, type: ItemID.ShinePotion }) shine += it.stack;
			string src = pet ? "光宠物" + p.miscEquips[1].Name : "没戴光宠物";
			return $"黑暗:站在暗处 2 秒后每秒扣 250 血;{src},光芒药水{shine},火把/荧光棒{glow}{(!pet && shine == 0 && glow == 0 ? "(没有光源!)" : "")}";
		}

		public static string StatusJson() =>
			"{\"applies\":" + (Applies ? "true" : "false") + ",\"on\":" + (Enabled ? "true" : "false") + ",\"timer\":" + Timer
			+ ",\"holding\":" + (HoldsHand ? "true" : "false") + ",\"shines\":" + Shines + ",\"pets\":" + Pets + ",\"holds\":" + Holds
			+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(_last) + "\""
			// 自动照明插火把要先抢控制权(LightingController waiting_control_owner),这里顺带报谁占着
			+ ",\"axis\":\"" + HttpServerSystem.JsonEscPublic(AxisLock.Dump()) + "\",\"lighting_reason\":\"" + HttpServerSystem.JsonEscPublic(AutoLightingReason()) + "\"}";

		static string AutoLightingReason()
		{
			try { using var d = System.Text.Json.JsonDocument.Parse(AutoLighting.StatusJson()); return d.RootElement.TryGetProperty("reason", out var r) ? r.ToString() : ""; }
			catch { return ""; }
		}
	}

	// 【FTW 鱼鳃反过来】(Player.cs:21746:gills 时 flag = getGoodWorld && !flag):在 FTW(天顶也算)里鱼鳃让人水下能呼吸、
	// 上岸反而淹死。水下挖矿会自己喝鱼鳃(Harvest.DrinkGills),上岸后没人管就一直掉气。头一出水就摘掉(原版右键 buff 也能取消)
	public static class GillsGuard
	{
		public static int Removed;
		public static void Tick(Player p)
		{
			if (!Main.getGoodWorld || p.dead) return;
			int bi = p.FindBuffIndex(BuffID.Gills);
			if (bi < 0) return;
			if (Collision.DrownCollision(p.position, p.width, p.height, p.gravDir)) return;   // 头还在水里
			p.DelBuff(bi);
			Removed++;
			DiagLog.Write($"[gills] FTW 世界上岸了,摘掉鱼鳃(不摘会在岸上淹死) 气{p.breath}/{p.breathMax}");
		}
	}

	public sealed class DarkGuardPlayer : ModPlayer
	{
		public override bool PreItemCheck()
		{
			if (Player.whoAmI == Main.myPlayer && AgentNetwork.CanAutomate) DarkGuard.Frame(Player);
			return true;
		}

		public override void OnEnterWorld() => DarkGuard.Reset();
	}
}
