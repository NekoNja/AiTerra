using Terraria;

namespace AiTerra
{
    // 寻路之外的几处也要守的几条规矩,放一起
    public static class NavRules
    {
        // 保护地形:开着时所有寻路都不挖不搭。盖储物间、在房子附近挖坑时打开,免得从房子里穿过去
        public static bool PreserveTerrain;

        // 掉这么多行以内不会摔伤(原版 fallDamage 起算约 25 行,留余量)。防摔守卫按它拦危险的松手、下平台、走出崖边
        public const int SafeFallRows = 20;

        // 目标落地最多找多远
        public const int SnapRows = 40;

        // 把"点了一下"的目标落到真正站得住的行:
        //   站得住:原样返回;
        //   点在实心里:往上找第一个站得住的行(最多 SnapRows 行);
        //   点在半空:往下找地面,中途撞上实心(站不住的那种,比如墙缝)就放弃,返回原行。
        // 找不到都返回原行,让寻路自己报到不了
        public static int SnapGoal(int x, int y)
        {
            if (!Predicates.InBounds(x, y)) return y;
            if (CellKind.Stands(x, y)) return y;
            if (Predicates.IsSolid(x, y))
            {
                for (int up = y - 1; up >= y - SnapRows && up > 0; up--)
                    if (CellKind.Stands(x, up)) return up;
                return y;
            }
            int last = System.Math.Min(Main.maxTilesY - 2, y + 1 + SnapRows);
            for (int down = y + 1; down <= last; down++)
            {
                if (CellKind.Stands(x, down)) return down;
                if (Predicates.IsSolid(x, down)) return y;
            }
            return y;
        }

        // 身上最好的镐的镐力,没镐是 0
        public static int BestPickPower() => DigTable.BestPick(Main.LocalPlayer)?.pick ?? 0;
    }
}
