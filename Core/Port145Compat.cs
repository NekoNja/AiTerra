using System;
using System.Collections.Generic;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【和 Port145(1.4.5 移植模组)共存】(11-21 主播:Port145 全开回归查出来的,修 AiTerra 不修 Port145;回归报告 docs/PORT145_BOT_REGRESSION.md)。
	// Port145 的改动都挂在它自己的全局开关上(默认照 1.4.5 全开,主播可以在它的配置里关单个),
	// 这里用它给别的模组留的 Mod.Call("SwitchOn", 开关名) 问现在开没开。没装、旧版不认、它那边挂钩失败自己关了 → 都当关(= tML 原样)。
	// 同一个开关一帧最多问一次(巡航、走位每帧都要用)。
	public static class Port145Compat
	{
		static readonly Dictionary<string, (uint Tick, bool On)> _cache = new();

		public static bool SwitchOn(string pkg)
		{
			uint now = Main.GameUpdateCount;
			if (_cache.TryGetValue(pkg, out var c) && c.Tick == now) return c.On;
			bool on;
			try { on = ModLoader.TryGetMod("Port145", out Mod m) && m.Call("SwitchOn", pkg) is true; }
			catch (Exception) { on = false; }
			_cache[pkg] = (now, on);
			return on;
		}

		// 【1.4.5 魔力 V2】(11-23 主播:"在145当中,就算没有蓝也可以释放法术")。Port145 Content/rework-buffs/ManaV2.cs:
		// 魔力不够照样能用,魔力扣到 0、这一下 useTime/useAnimation ×2.5;用到一半喝魔力药缩回正常速度。不挂全局开关,
		// 只看它的静态开关 ReworkSwitch.Mana(默认 true,只有它的调试命令能关)。注意它只在 CheckMana 的 blockQuickMana=false 时放行,
		// 我们探测用 blockQuickMana=true(不触发自动喝药)会拿到旧规则的 false,所以要单独问这里
		// /combat_tune {"mana_v2":false}:当它没生效(回到"没蓝不放"的旧判断),对比用
		public static bool ManaV2Aware = true;
		static bool? _manaV2;
		static System.Reflection.FieldInfo _manaV2Field;
		public static bool ManaV2
		{
			get
			{
				if (_manaV2 == false || !ManaV2Aware) return false;
				try
				{
					if (_manaV2Field == null)
					{
						if (!ModLoader.TryGetMod("Port145", out Mod m)) { _manaV2 = false; return false; }
						var t = m.Code?.GetType("Port145.Content.ReworkBuffs.ReworkSwitch");
						_manaV2Field = t?.GetField("Mana", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
						if (_manaV2Field == null) { _manaV2 = false; return false; }
						_manaV2 = true;
					}
					return _manaV2Field.GetValue(null) is true;
				}
				catch (Exception) { _manaV2 = false; return false; }
			}
		}

		// 法杖这一下能不能放:蓝够,或者 1.4.5 魔力 V2(没蓝照样放,只是慢 2.5 倍)
		public static bool ManaUsable(Player p, Item it) => it.mana <= 0 || p.CheckMana(it, -1, false, true) || ManaV2;

		// 羽翼史莱姆(明胶后座)还能飞几帧。
		// tML:飞行计数上限 160,飞的时候每帧扣 1、翅膀动画再多扣 1 → 剩余帧数 = 计数 / 2。
		// Port145 rework-gear-queenslime-flight 开着(1.4.5):上限 80、每帧只扣 1 → 剩余帧数 = 计数。
		// 两边总共都约 80 帧(实测开 80 起每帧 -1、关 159 起每帧 -2)。以前一律除 2,开着时机器人以为只剩一半,飞到一半就刹车
		public static float PillionFlyFramesLeft(Player p)
		{
			if (p == null || !p.mount.Active) return 0f;
			return SwitchOn("rework-gear-queenslime-flight") ? p.mount.FlyTime : p.mount.FlyTime / 2f;
		}
	}
}
