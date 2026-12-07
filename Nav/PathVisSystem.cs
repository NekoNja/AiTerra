using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
    // 世界上的调试色块和文字,给主播看"它打算干什么"。两层:
    //   提示层(SetTiles/SetLabels):谁调谁覆盖,过期自动消失。放块位置、柱子、查询结果这类一次性提示
    //   平整预览(SetSite):/level_preview 的计划,颜色每帧按方块现状判,挖掉的不再画,剩下的就是没干完的
    // 总开关 Enabled 在模组配置里(拍视频时关)。所有填色统一压到半透明,不盖住地形
    public class PathVisSystem : ModSystem
    {
        public static bool Enabled = true;
        // 配置项"显示规划轨迹"。旧规划器删了以后没有轨迹可画,留着让老配置能读
        public static bool ShowPlanner = false;

        static readonly object Gate = new();
        static List<(int wx, int wy, Color color)> _hints = new();
        static List<(int wx, int wy, string text, Color color)> _notes = new();
        static int _hintFrames;

        public enum SiteKind : byte { Dig, Hard, Tree, Pit, Unknown, Keep }
        static List<(int wx, int wy, SiteKind kind)> _site = new();
        static int _siteFrames, _siteBase, _siteX0, _siteX1;
        static string _siteTitle = "";

        const int MaxAlpha = 90;

        // 一次性提示:新的一批整个顶掉旧的
        public static void SetTiles(List<(int wx, int wy, Color color)> tiles, int ttlFrames = 600)
        {
            var copy = tiles ?? new List<(int wx, int wy, Color color)>();
            lock (Gate) { _hints = copy; _hintFrames = ttlFrames; }
        }

        // 文字和色块共用一个寿命,取长的那个
        public static void SetLabels(List<(int wx, int wy, string text, Color color)> labels, int ttlFrames = 600)
        {
            var copy = labels ?? new List<(int wx, int wy, string text, Color color)>();
            lock (Gate) { _notes = copy; if (ttlFrames > _hintFrames) _hintFrames = ttlFrames; }
        }

        public static void SetSite(List<(int wx, int wy, SiteKind kind)> cells, int baseY, int x0, int x1, string label, int ttlFrames)
        {
            lock (Gate) { _site = cells ?? new(); _siteBase = baseY; _siteX0 = x0; _siteX1 = x1; _siteTitle = label ?? ""; _siteFrames = ttlFrames; }
        }

        public static void ClearSite() { lock (Gate) { _site = new(); _siteFrames = 0; } }

        // 每帧倒数,到 0 就不画了(列表留着,下次 Set 再换)
        public override void PostUpdateEverything()
        {
            lock (Gate)
            {
                _hintFrames = System.Math.Max(0, _hintFrames - 1);
                _siteFrames = System.Math.Max(0, _siteFrames - 1);
            }
        }

        public override void PostDrawTiles()
        {
            if (!Enabled || Main.dedServ) return;
            List<(int, int, Color)> hints; List<(int, int, string, Color)> notes; bool showHints;
            List<(int, int, SiteKind)> site; int siteBase, x0, x1; string title; bool showSite;
            lock (Gate)
            {
                showHints = _hintFrames > 0; hints = _hints; notes = _notes;
                showSite = _siteFrames > 0 && _site.Count > 0; site = _site; siteBase = _siteBase; x0 = _siteX0; x1 = _siteX1; title = _siteTitle;
            }

            var sb = Main.spriteBatch;
            sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState, DepthStencilState.None, Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);

            // 人脚下那格描一下,对坐标用
            var me = Main.LocalPlayer;
            if (me != null && me.active)
                Fill(sb, (int)((me.position.X + me.width / 2f) / 16f), (int)((me.position.Y + me.height) / 16f), new Color(255, 255, 255, 160));

            if (showSite) DrawSite(sb, site, siteBase, x0, x1, title);
            if (showHints)
            {
                foreach (var (x, y, c) in hints) Fill(sb, x, y, c);
                foreach (var (x, y, text, c) in notes)
                {
                    var at = new Vector2(x, y + 1) * 16f - Main.screenPosition;
                    bool onScreen = at.X > -300 && at.X < Main.screenWidth + 300 && at.Y > -100 && at.Y < Main.screenHeight + 100;
                    if (onScreen) Utils.DrawBorderString(sb, text, at, c, 0.75f);
                }
            }
            sb.End();
        }

        static Texture2D Pixel => Terraria.GameContent.TextureAssets.MagicPixel.Value;

        // 填一格。颜色太实的按比例压淡到 MaxAlpha
        static void Fill(SpriteBatch sb, int x, int y, Color c)
        {
            var at = new Vector2(x, y) * 16f - Main.screenPosition;
            if (at.X < -16 || at.Y < -16 || at.X > Main.screenWidth + 16 || at.Y > Main.screenHeight + 16) return;
            float fade = c.A > MaxAlpha ? MaxAlpha / (float)c.A : 1f;
            sb.Draw(Pixel, new Rectangle((int)at.X, (int)at.Y, 16, 16), c * fade);
        }

        // 平整预览配色:红=要挖 紫=镐挖不动 橙=树干 蓝=目标层下面的坑(不填) 淡绿=保护列 黄=没扫到。
        // 绿线是目标地面的上沿,标题后面跟"还剩几格",按方块现状实时数
        static void DrawSite(SpriteBatch sb, List<(int, int, SiteKind)> site, int baseY, int x0, int x1, string title)
        {
            int left = 0;
            foreach (var (x, y, kind) in site)
            {
                Color c;
                if (kind is SiteKind.Dig or SiteKind.Hard)
                {
                    if (!Predicates.IsWall(x, y)) continue;
                    left++;
                    c = kind == SiteKind.Dig ? new Color(255, 60, 60) * 0.55f : new Color(200, 60, 255) * 0.6f;
                }
                else if (kind == SiteKind.Tree)
                {
                    var t = Main.tile[x, y];
                    if (!t.HasTile || !Predicates.IsTreeTrunk(t.TileType)) continue;
                    left++;
                    c = new Color(255, 150, 0) * 0.6f;
                }
                else if (kind == SiteKind.Pit)
                {
                    if (Predicates.IsWall(x, y)) continue;
                    c = new Color(60, 140, 255) * 0.3f;
                }
                else if (kind == SiteKind.Keep) c = new Color(60, 230, 90) * 0.25f;
                else c = new Color(255, 230, 0) * 0.6f;
                Fill(sb, x, y, c);
            }
            float lineX = x0 * 16f - Main.screenPosition.X, lineY = baseY * 16f - Main.screenPosition.Y;
            int width = (x1 - x0 + 1) * 16;
            if (lineY >= -4 && lineY <= Main.screenHeight + 4 && lineX <= Main.screenWidth && lineX + width >= 0)
                sb.Draw(Pixel, new Rectangle((int)lineX, (int)lineY - 1, width, 2), new Color(60, 230, 90) * 0.9f);
            var tag = new Vector2(System.Math.Clamp(lineX, 8f, Main.screenWidth - 260f), lineY - 40f);
            if (tag.Y > -40 && tag.Y < Main.screenHeight + 40)
                Utils.DrawBorderString(sb, $"{title}  还剩{left}格", tag, Color.White, 0.75f);
        }
    }
}
