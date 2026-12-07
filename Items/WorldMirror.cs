using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【世界魔镜】(11-06 主播):另一种魔镜,举起来、音效、动作都和魔镜一样,举到一半不是回城,而是存档换到另一个世界。
	// 去哪个世界:WorldSwitch.Target(agent 用 /world_switch 指定);没指定就按世界列表换到下一个。
	// 魔镜 + 10 个坠落之星在工作台合成(冰雪镜也行)。贴图借原版魔镜的,不另画
	public class WorldMirror : ModItem
	{
		public override string Texture => "Terraria/Images/Item_" + ItemID.MagicMirror;

		public override void SetDefaults()
		{
			// 举 90 帧、Item6 的音效、HoldUp 的动作都照抄魔镜。原版魔镜的传送是按物品 type 写死的,复制过来不会回城
			Item.CloneDefaults(ItemID.MagicMirror);
			Item.rare = ItemRarityID.LightPurple;
			Item.value = Item.sellPrice(gold: 2);
		}

		// 世界魔镜是紫色的:同一张贴图,染一下好认
		public override Color? GetAlpha(Color lightColor) => new Color(200, 150, 255, lightColor.A);

		public override void UseStyle(Player player, Rectangle heldItemFrame)
		{
			// 【只认从世界魔镜自己起手的那一下】。别的东西挥到一半时手被代码换成世界魔镜,UseStyle 也会被调到,
			// 下面的 ApplyItemTime 会让它举满 90 帧、到一半换世界。11-06 测试世界实测过:捕虫让开时把手换回魔镜,
			// 45 帧后换了世界。起手时原版用 TotalAnimationTime(useAnimation) 设 itemAnimationMax(Player.ApplyItemAnimation),
			// 对不上就是别的物品的动画
			if (player.itemAnimationMax != CombinedHooks.TotalAnimationTime(Item.useAnimation, player, Item)) return;
			// 举着的时候冒点粒子(和原版魔镜一样的那种),一半的时候动手
			if (Main.rand.NextBool())
				Dust.NewDust(player.position, player.width, player.height, DustID.MagicMirror, 0f, 0f, 150, new Color(200, 150, 255), 1.1f);
			if (player.itemTime == 0) player.ApplyItemTime(Item);
			else if (player.itemTime == player.itemTimeMax / 2 && player.whoAmI == Main.myPlayer)
			{
				for (int i = 0; i < 70; i++)
					Dust.NewDust(player.position, player.width, player.height, DustID.MagicMirror, player.velocity.X * 0.5f, player.velocity.Y * 0.5f, 150, new Color(200, 150, 255), 1.5f);
				WorldSwitch.Fire(player);
			}
		}

		public override void AddRecipes()
		{
			CreateRecipe().AddIngredient(ItemID.MagicMirror).AddIngredient(ItemID.FallenStar, 10).AddTile(TileID.WorkBenches).Register();
			CreateRecipe().AddIngredient(ItemID.IceMirror).AddIngredient(ItemID.FallenStar, 10).AddTile(TileID.WorkBenches).Register();
		}
	}
}
