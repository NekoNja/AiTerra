using System;
using System.IO;
using System.Linq;
using Terraria;
using Terraria.GameContent.Creative;
using Terraria.IO;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【一键联机:没有角色就自动建一个】(12-07,给 tools/mp/start-mp.ps1 用)。
	// 原版 -join <ip> -player <路径> 在模组加载完(ModLoader.OnSuccessfulLoad)才读角色文件,文件不在就停在选角色菜单。
	// 这里在加载的最后一步(PostSetupRecipes,早于 OnSuccessfulLoad)补一个:
	//   条件:设了环境变量 AITERRA_NEW_PLAYER=<角色名>,启动参数里有 -player/-plr <路径>,而且那个文件还不存在。
	//   做法:照原版「新建角色」(UICharacterCreation.FinishCreatingCharacter)那套:经典难度、铜短剑/铜镐/铜斧、
	//   模组的开局物品(PlayerLoader.GetStartingItems/SetStartInventory),写到 -player 给的那个路径(不进 Steam 云)。
	// 没设这个环境变量时什么都不做,平时启动不受影响。
	public class NewPlayerAutoCreate : ModSystem
	{
		public override void PostSetupRecipes()
		{
			if (Main.dedServ) return;
			string name = EnvVar.Get("NEW_PLAYER");
			if (string.IsNullOrWhiteSpace(name)) return;
			string path = Param("-player") ?? Param("-plr");
			if (string.IsNullOrWhiteSpace(path) || File.Exists(path)) return;
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
				var player = new Player { name = name.Trim(), difficulty = 0 };
				int n = 0;
				foreach (int type in new[] { 3507, 3509, 3506 })   // 铜短剑、铜镐、铜斧(原版新角色的开局三件)
				{
					player.inventory[n].SetDefaults(type);
					player.inventory[n++].Prefix(-1);
				}
				player.savedPerPlayerFieldsThatArentInThePlayerClass = new Player.SavedPlayerDataWithAnnoyingRules();
				CreativePowerManager.Instance.ResetDataForNewPlayer(player);
				var vanilla = player.inventory.Where(i => !i.IsAir).Select(i => i.Clone()).ToList();
				PlayerLoader.SetStartInventory(player, PlayerLoader.GetStartingItems(player, vanilla));
				var data = new PlayerFileData(path, false)
				{
					Metadata = FileMetadata.FromCurrentSettings(FileType.Player),
					Player = player,
					Name = player.name,
				};
				Player.SavePlayer(data, skipMapSave: true);
				Mod.Logger.Info($"[newplayer] 新建角色 {player.name} -> {path}");
			}
			catch (Exception e)
			{
				Mod.Logger.Warn($"[newplayer] 新建角色失败({path}):{e.Message}");
			}
		}

		static string Param(string key) =>
			Program.LaunchParameters.TryGetValue(key, out string v) && !string.IsNullOrWhiteSpace(v) ? v.Trim('"') : null;
	}
}
