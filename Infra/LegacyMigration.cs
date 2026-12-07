using System;
using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;
using Terraria.ModLoader.IO;

namespace AiTerra
{
	// 【从改名前的 TerraBlind 接过老数据】(2026-11-29 内部名 TerraBlind → AiTerra)。
	// 只复制、从不删:目标已经存在就跳过,旧模组的文件原样留着(两个版本还能来回切)。
	// 没装过 TerraBlind 的玩家这里什么都不做。
	public static class LegacyMigration
	{
		public const string OldName = "TerraBlind";

		// 配置:tML 在 Mod.Load 之前(AutoloadConfig)就读 ModConfigs/<模组名>_<配置名>.json,所以要在构造时复制
		public static void CopyConfig()
		{
			try
			{
				string dir = Path.Combine(Main.SavePath, "ModConfigs");
				string from = Path.Combine(dir, OldName + "_Config.json");
				string to = Path.Combine(dir, "AiTerra_Config.json");
				if (File.Exists(from) && !File.Exists(to)) File.Copy(from, to);
			}
			catch (Exception) { }   // 构造时还没有 Logger;复制不了就用默认配置
		}

		// 存档目录下的数据:群系地图、人工地表线、寻路校准、武器优先表/场地技能/设计稿/区域、睡觉倍率。日志不搬
		static readonly (string from, string to)[] Dirs =
		{
			(OldName, "AiTerra"),
			(OldName + "Biome", "AiTerraBiome"),
			(OldName + "Surface", "AiTerraSurface"),
			(OldName + "NavCalib", "AiTerraNavCalib"),
		};

		public static void CopyData(Mod mod)
		{
			try
			{
				foreach (var (from, to) in Dirs)
				{
					string src = Path.Combine(Main.SavePath, from), dst = Path.Combine(Main.SavePath, to);
					if (Directory.Exists(src) && !Directory.Exists(dst)) { CopyDir(src, dst); mod.Logger.Info($"[legacy] 复制 {src} → {dst}"); }
				}
				string sf = Path.Combine(Main.SavePath, OldName + "_sleep_rate.txt"), st = Path.Combine(Main.SavePath, "AiTerra_sleep_rate.txt");
				if (File.Exists(sf) && !File.Exists(st)) File.Copy(sf, st);
			}
			catch (Exception e) { mod.Logger.Warn("[legacy] 复制旧数据失败:" + e.Message); }
		}

		// 改名前做出来的模组物品(世界魔镜、迷宫魔杖、录制魔杖)在存档里记的是 TerraBlind/<名字>,读出来成了「卸载物品」:
		// 换回 AiTerra 里同名的物品,数量和词缀照旧。返回换了几件
		public static int FixItems(Item[] items)
		{
			int n = 0;
			if (items == null) return 0;
			foreach (var it in items)
			{
				if (it?.ModItem is not UnloadedItem u || u.ModName != OldName) continue;
				if (!ModContent.TryFind<ModItem>("AiTerra", u.ItemName, out var mi)) continue;
				int stack = it.stack, prefix = it.prefix;
				bool fav = it.favorited;
				it.SetDefaults(mi.Type);
				it.stack = Math.Max(1, Math.Min(stack, it.maxStack));
				if (prefix > 0) it.Prefix(prefix);
				it.favorited = fav;
				n++;
			}
			return n;
		}

		static void CopyDir(string src, string dst)
		{
			Directory.CreateDirectory(dst);
			foreach (string f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
			foreach (string d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
		}
	}

	// 世界存档里 TerraBlind 的数据(蓝图保护区、兴趣点、存箱账本、见过的箱子)。改名后 tML 按「模组名/系统名」
	// 找不到人接,就放进 UnloadedSystem.data 原样保存。读档(WorldIO.Load)在 OnWorldLoad 之后,所以进世界第一帧再接:
	// 有同名的 AiTerra 系统就交给它读,并从「已卸载」列表里拿掉(之后存档就存在 AiTerra 名下)
	public class LegacyWorldData : ModSystem
	{
		static bool _pending;
		public override void OnWorldLoad() => _pending = true;
		public override void OnWorldUnload() => _pending = false;

		public override void PreUpdateWorld()
		{
			if (!_pending) return;
			_pending = false;
			try
			{
				var field = typeof(UnloadedSystem).GetField("data", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
				if (field?.GetValue(ModContent.GetInstance<UnloadedSystem>()) is not IList<TagCompound> list) return;
				for (int i = list.Count - 1; i >= 0; i--)
				{
					var tag = list[i];
					if (tag.GetString("mod") != LegacyMigration.OldName) continue;
					string name = tag.GetString("name");
					if (!ModContent.TryFind<ModSystem>(Mod.Name, name, out var sys)) continue;
					sys.LoadWorldData(tag.GetCompound("data"));
					list.RemoveAt(i);
					Mod.Logger.Info($"[legacy] 世界数据 {LegacyMigration.OldName}/{name} 已交给 {Mod.Name}/{name}");
				}
			}
			catch (Exception e) { Mod.Logger.Warn("[legacy] 接旧世界数据失败:" + e); }
			try
			{
				int n = 0;
				foreach (var c in Main.chest) if (c != null) n += LegacyMigration.FixItems(c.item);
				if (n > 0) Mod.Logger.Info($"[legacy] 箱子里 {n} 件 {LegacyMigration.OldName} 物品换成 {Mod.Name} 的");
			}
			catch (Exception e) { Mod.Logger.Warn("[legacy] 换箱子里的旧物品失败:" + e.Message); }
		}
	}

	// 身上的:背包、装备、染料、杂项、存钱罐/保险箱/护卫熔炉/虚空保险库
	public class LegacyPlayerItems : ModPlayer
	{
		public override void OnEnterWorld()
		{
			if (Player.whoAmI != Main.myPlayer) return;
			try
			{
				int n = LegacyMigration.FixItems(Player.inventory) + LegacyMigration.FixItems(Player.armor) + LegacyMigration.FixItems(Player.dye)
					+ LegacyMigration.FixItems(Player.miscEquips) + LegacyMigration.FixItems(Player.miscDyes)
					+ LegacyMigration.FixItems(Player.bank.item) + LegacyMigration.FixItems(Player.bank2.item)
					+ LegacyMigration.FixItems(Player.bank3.item) + LegacyMigration.FixItems(Player.bank4.item);
				if (n > 0) Mod.Logger.Info($"[legacy] {Player.name} 身上 {n} 件 {LegacyMigration.OldName} 物品换成 {Mod.Name} 的");
			}
			catch (Exception e) { Mod.Logger.Warn("[legacy] 换身上的旧物品失败:" + e.Message); }
		}
	}
}
