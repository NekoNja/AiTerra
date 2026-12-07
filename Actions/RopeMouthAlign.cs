using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Enums;
using Terraria.ID;

namespace AiTerra
{
    // Call on the game thread, for the locally controlled player.
    // floorRow is the PLATFORM/SOLID row, not the air cell occupied by the feet.
    public static class RopeMouthAlign
    {
        public const float EpsilonPx = 0.5f;
        public const float MaxCorrectionPx = 24f;

        public static int CenterCol(Player p) => (int)MathF.Floor(p.Center.X / 16f);
        public static float TargetCenter(int col) => col * 16f + 8f;

        public static void ReleaseMovement(Player p)
        {
            p.controlLeft = p.controlRight = false;
            p.controlUp = p.controlDown = p.controlJump = false;
        }

        // Only correct X after checking the WHOLE path and its support.
        // Never changes Y, tiles, pulley, or fall-damage state.
        public static bool TrySnap(Player p, int col, int floorRow, out string why)
        {
            if (!ValidateMouth(p, col, floorRow, out why)) return false;
            float dx = TargetCenter(col) - p.Center.X;
            if (MathF.Abs(dx) > MaxCorrectionPx)
            { why = "align_too_far"; return false; }

            Vector2 start = p.position;
            int steps = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(dx) * 2f));
            for (int i = 0; i <= steps; i++)
            {
                Vector2 at = new Vector2(start.X + dx * i / steps, start.Y);
                if (!ClearAndSupported(p, at, out why)) return false;
            }

            ReleaseMovement(p);
            p.position.X = TargetCenter(col) - p.width * 0.5f;
            p.velocity.X = 0f;
            return true;
        }

        // Recheck on subsequent ticks; a successful TrySnap alone is not arrival.
        public static bool IsReady(Player p, int col, int floorRow, out string why)
        {
            if (!ValidateMouth(p, col, floorRow, out why)) return false;
            if (CenterCol(p) != col || MathF.Abs(p.Center.X - TargetCenter(col)) > EpsilonPx)
            { why = "align_center_drift"; return false; }
            if (MathF.Abs(p.velocity.X) > 0.05f)
            { why = "align_still_moving"; return false; }
            return ClearAndSupported(p, p.position, out why);
        }

        private static bool ValidateMouth(Player p, int col, int floorRow, out string why)
        {
            why = "";
            if (p == null || !p.active || p.dead)
            { why = "align_no_live_player"; return false; }
            if (Main.netMode == NetmodeID.Server || p.whoAmI != Main.myPlayer)
            { why = "align_not_local_owner"; return false; }
            if (col < 2 || col >= Main.maxTilesX - 2 || floorRow < 4 || floorRow >= Main.maxTilesY - 2)
            { why = "align_out_of_world"; return false; }
            if (p.gravDir != 1f || p.mount.Active || p.grappling[0] >= 0 || p.pulley)
            { why = "align_requires_normal_standing"; return false; }
            if (p.velocity.Y != 0f || MathF.Abs(p.Bottom.Y - floorRow * 16f) > 0.25f)
            { why = "align_wrong_mouth_height"; return false; }

            Tile floor = Main.tile[col, floorRow];
            // 12-02 克 K5:平台"平不平"看 Slope(上面已经要求 SlopeType.Solid),不看 frameY。平台的 frameY 是样式行
            // (木平台 0、石平台 18*…),以前写 frameY==0 只有木平台过,克垫了石平台在 6100/6099/6102 列一直报 align_no_flat_center_support
            bool flatSupport = floor.HasUnactuatedTile && !floor.IsHalfBlock
                && floor.Slope == SlopeType.Solid
                && ((Main.tileSolid[floor.TileType] && !Main.tileSolidTop[floor.TileType])
                    || (Main.tileSolidTop[floor.TileType] && TileID.Sets.Platforms[floor.TileType])
                    // 工作台/桌子这类 solidTop 家具:只有最上一行能踩(frameY==0),照旧
                    || (Main.tileSolidTop[floor.TileType] && !TileID.Sets.Platforms[floor.TileType] && floor.TileFrameY == 0));
            // 井口正下方已经挂着绳(上次挖了一半的直井):人站在两边的井沿上,绳接着往下续(RopeDown 第一步认得"自己那格就是绳")。
            // 1105 地狱直通车第二次开工在 (4245,487) 报 align_no_flat_center_support,中间那列早挖空挂了绳
            bool ropeMouth = floor.HasTile && Main.tileRope[floor.TileType];
            if (!flatSupport && !ropeMouth)
            { why = "align_no_flat_center_support"; return false; }
            return true;
        }

        // 12-02 克 K5:align_* 短码后面接人话:井口下面那格是什么、该是什么、身上有没有土石能自己垫(reason 里以前只有短码,
        // "身上没土没石头"只在 line_why,还是上一趟留下的)
        public static string Explain(Player p, int col, int floorRow, string code)
        {
            if (string.IsNullOrEmpty(code) || p == null) return code ?? "";
            string what = "";
            if (col >= 0 && col < Main.maxTilesX && floorRow >= 0 && floorRow < Main.maxTilesY)
            {
                Tile t = Main.tile[col, floorRow];
                what = !t.HasTile ? "空的" : (TileID.Search.ContainsId(t.TileType) ? TileID.Search.GetName(t.TileType) : t.TileType.ToString())
                    + (t.IsHalfBlock ? "(半砖)" : t.Slope != SlopeType.Solid ? "(斜坡)" : "") + (t.IsActuated ? "(被虚化)" : "")
                    + (TileID.Sets.Platforms[t.TileType] ? $"(平台 frameY={t.TileFrameY})" : "");
            }
            int blocks = 0;
            for (int i = 0; i < 58 && i < p.inventory.Length; i++)
            {
                var it = p.inventory[i];
                if (it == null || it.IsAir || it.createTile < 0 || it.stack <= 0) continue;
                if (Main.tileSolid[it.createTile] && !Main.tileSolidTop[it.createTile] && !Main.tileFrameImportant[it.createTile]) blocks += it.stack;
            }
            string have = blocks > 0 ? $"身上有 {blocks} 个实心块可以垫" : "身上没有土块/石块这类实心块(存进宠物了?)";
            string hint = code switch
            {
                "align_no_flat_center_support" => $"井口正下方 ({col},{floorRow}) 是 {what};要实心块或平台(平的,不能半砖/斜坡),或者已经挂着绳。{have}:垫一块平的再开工,或站到已挂绳的井口续挖",
                "align_wrong_mouth_height" => $"人脚底不在 {floorRow} 行上沿(人在 {ActExecutor.OriginCy(p)} 行、竖直速度 {p.velocity.Y:0.##}),站稳在井口那一行再开工;井口下面是 {what}",
                "align_too_far" => $"人离 {col} 列中心超过 {MaxCorrectionPx}px,走到那一列上再开工",
                "align_body_blocked" or "align_path_has_no_support" => $"挪到 {col} 列中心的路上被挡/脚下没地(井口下面是 {what});{have}",
                "align_requires_normal_standing" => "骑着坐骑/挂着钩爪/滑轮/倒重力时不能对准,先下来站好",
                _ => $"井口下面 ({col},{floorRow}) 是 {what}",
            };
            return code + ":" + hint;
        }

        private static bool ClearAndSupported(Player p, Vector2 at, out string why)
        {
            why = "";
            if (at.X < 16f || at.Y < 16f || at.X + p.width > (Main.maxTilesX - 1) * 16f
                || at.Y + p.height > (Main.maxTilesY - 1) * 16f)
            { why = "align_body_out_of_world"; return false; }
            if (Collision.SolidCollision(at, p.width, p.height))
            { why = "align_body_blocked"; return false; }

            // Unlike velocity.Y == 0, this also proves support exists.
            Vector2 probe = Collision.TileCollision(at, new Vector2(0f, 1f), p.width, p.height,
                fallThrough: false, fall2: false, gravDir: 1);
            if (MathF.Abs(probe.Y) > 0.25f)
            { why = "align_path_has_no_support"; return false; }
            return true;
        }
    }
}
