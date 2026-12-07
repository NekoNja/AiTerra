using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace AiTerra;

// 【联机时每个人头顶显示角色名】(11-12 主播:同机两个 AI 联机,两个窗口里都要看得出谁是谁)。
// 原版 NewMultiplayerClosePlayersOverlay 只在自己入了队、对方同队时才画别人的名字,自己的名字从来不画。
// 这里在原版那层后面自己画:所有活着的玩家,包括自己。对方和自己同队时原版已经画了,跳过别重复。
// 只在联机客户端画,单机直播不受影响。配置 NameTags 可关
public class NameTags : ModSystem
{
	public static bool Enabled = true;

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int i = layers.FindIndex(l => l.Name == "Vanilla: Multiplayer Player Names");
		var layer = new LegacyGameInterfaceLayer("AiTerra: Name Tags", Draw, InterfaceScaleType.Game);
		if (i >= 0) layers.Insert(i + 1, layer);
		else layers.Add(layer);
	}

	static bool Draw()
	{
		if (!Enabled || Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu) return true;
		var me = Main.LocalPlayer;
		var font = Terraria.GameContent.FontAssets.MouseText.Value;
		for (int i = 0; i < Main.maxPlayers; i++)
		{
			var p = Main.player[i];
			if (p == null || !p.active || p.dead || p.ghost || string.IsNullOrEmpty(p.name)) continue;
			// 原版已经画了(同队的别人),不重复
			if (i != Main.myPlayer && me.team != 0 && p.team == me.team) continue;
			// 头顶往上留 8 像素;重力反转时人头朝下,名字放到脚那头
			Vector2 anchor = p.gravDir < 0 ? p.Bottom + new Vector2(0, 8 + font.MeasureString(p.name).Y) : p.Top - new Vector2(0, 8);
			Vector2 pos = anchor - Main.screenPosition;
			if (pos.X < -200 || pos.Y < -100 || pos.X > Main.screenWidth + 200 || pos.Y > Main.screenHeight + 100) continue;
			Color c = p.team != 0 ? Main.teamColor[p.team] : (i == Main.myPlayer ? new Color(255, 240, 150) : Color.White);
			Utils.DrawBorderString(Main.spriteBatch, p.name, pos, c, 1f, 0.5f, 1f);
		}
		return true;
	}
}
