using Terraria;
using Terraria.GameContent.Events;
using Terraria.ID;

namespace AiTerra
{
	// 【天国物品(撒旦军团/DD2)现在能不能用、为什么不能】(11-26 主播:"使用不了天国物品时会挂机")。
	// 以前 /use_item 对它们只按一下、等 1.2 秒,回"按了一下没挥起来:原版条件不满足……",agent 看不出该干什么,反复按或者站着等。
	// 这里照原版 Player.ItemCheck_CheckCanUse(1.4.5.8 反编译核过)把条件说清楚,并且告诉 agent 该用哪个接口:
	//   埃特尼亚水晶 3828:手上用没反应,要右键水晶座 → /dd2_start
	//   埃特尼亚水晶座 3816:放置物,要对着地面放 → /dd2_start 自己放 / /place
	//   以太魔力 3822:事件里放撒旦哨兵的耗材,不能单独用
	//   撒旦哨兵魔杖(弩车/爆炸陷阱/闪电光环/火焰陷阱,ProjectileID.Sets.IsADD2Turret):
	//     事件外:这个角色没打赢过撒旦(downedDD2EventAnyDifficulty)就不让用;
	//     事件里:身上以太魔力要 ≥ 10(CheckDD2CrystalPaymentLock),鼠标下方的落脚点不能和别的哨兵叠(WouldSpotOverlapWithSentry)、不能在方块里
	public static class Dd2Items
	{
		public const int ManaPerSentry = 10;   // 原版 GetRequiredDD2CrystalsToUse:3818~3820/3824~3826/3829~3834 都是 10

		public static bool IsTurret(Item it) => it != null && !it.IsAir && it.shoot > 0 && it.shoot < ProjectileID.Sets.IsADD2Turret.Length && ProjectileID.Sets.IsADD2Turret[it.shoot];

		public static bool IsDd2(Item it) => it != null && !it.IsAir && (it.type is Dd2.CrystalItem or Dd2.StandItem or Dd2.Mana || IsTurret(it));

		// 不用按就知道用不了的(水晶、座子、以太魔力,哨兵的硬条件)。返回 true = 用不了,why 是给 agent 的中文原因 + 该用的接口。
		// aimed:agent 给了 target_wx/target_wy(对着某格用);落脚点那条只在没给目标时按当前鼠标算
		public static bool NotUsable(Player p, Item it, bool aimed, out string why)
		{
			why = "";
			if (p == null || !IsDd2(it)) return false;
			if (it.type == Dd2.CrystalItem)
			{
				why = DD2Event.Ongoing
					? "撒旦军团已经在打了,埃特尼亚水晶这时用不了。要去守就 /dd2_start(会直接接上去守,鱼用 tb_dd2 start)"
					: "埃特尼亚水晶不能拿在手上用:要右键埃特尼亚水晶座才开打。用 /dd2_start(自己去买/放座子、右键开打;鱼用 tb_dd2 start)"
						+ (Dd2.ExistingStandNote(out var c) != null ? $",世界里的座子在({c.X},{c.Y})" : ",世界里还没有座子,/dd2_start 会去酒馆老板那里买");
				return true;
			}
			if (it.type == Dd2.StandItem && !aimed)
			{
				why = "埃特尼亚水晶座是放置物,要对着地面放(加 target_wx/target_wy,或 /place)。打撒旦直接 /dd2_start,它会自己选位置放好"
					+ (Dd2.ExistingStandNote(out var c) != null ? $";世界里已经有一个在({c.X},{c.Y}),原版只认一个,别放第二个" : "");
				return true;
			}
			if (it.type == Dd2.Mana)
			{
				why = "以太魔力是撒旦军团里放撒旦哨兵的耗材(每个哨兵 10 个),不能单独用;捡到就在身上,放哨兵时自动扣";
				return true;
			}
			if (IsTurret(it))
			{
				if (!DD2Event.Ongoing && !p.downedDD2EventAnyDifficulty)
				{ why = $"{it.Name}:这个角色还没打赢过撒旦军团,事件外原版不让放撒旦哨兵(打赢一次任意难度以后才行)"; return true; }
				if (DD2Event.Ongoing)
				{
					int mana = p.CountItem(Dd2.Mana, ManaPerSentry);
					if (mana < ManaPerSentry)
					{ why = $"{it.Name}:撒旦军团里放一个要 {ManaPerSentry} 个以太魔力,身上只有 {mana} 个。以太魔力是打撒旦的怪掉的,波间去水晶两边捡;/dd2_start 守塔时会自己捡、够了自己放"; return true; }
				}
			}
			return false;
		}

		// 按了没挥起来以后的原因(落脚点、哨兵数)。空 = 说不出来
		public static string WhyNotAfter(Player p, Item it)
		{
			if (p == null || !IsTurret(it)) return "";
			if (NotUsable(p, it, false, out string hard)) return hard;
			p.FindSentryRestingSpot(it.shoot, out int wx, out int wy, out _);
			int tx = wx / 16, ty = wy / 16 - 1;
			bool aura = it.shoot is ProjectileID.DD2LightningAuraT1 or ProjectileID.DD2LightningAuraT2 or ProjectileID.DD2LightningAuraT3;
			if (DD2Event.Ongoing && Player.WouldSpotOverlapWithSentry(wx, wy, aura))
				return $"{it.Name}:鼠标下面的落脚点({tx},{ty})和已经放着的撒旦哨兵叠在一起,原版不让放。换个地方(给 target_wx/target_wy 指到空地面),或交给 /dd2_start 自己放";
			bool solid = aura ? Collision.SolidTiles(tx, tx, ty - 2, ty) : WorldGen.SolidTile(tx, ty);
			if (solid)
				return $"{it.Name}:鼠标下面的落脚点({tx},{ty})在方块里,原版不让放。对着一块露天的地面用(给 target_wx/target_wy)";
			int sentries = 0;
			foreach (var pr in Main.projectile) if (pr.active && pr.owner == p.whoAmI && pr.sentry) sentries++;
			return DD2Event.Ongoing
				? $"{it.Name}:以太魔力够、落脚点也空,按了没放出来;事件里撒旦哨兵不受上限限制,多半是鼠标离人太远(落点按人的够得着范围截)。给 target_wx/target_wy 指到身边地面再试"
				: $"{it.Name}:事件外放撒旦哨兵占普通哨兵栏,现在 {sentries}/{p.maxTurrets} 个(满了会顶掉最早的)。按了没放出来多半是鼠标没指着地面,给 target_wx/target_wy";
		}
	}
}
