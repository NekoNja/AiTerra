#nullable disable
// 放入 ModSources/AiTerra/Jev/Debug/PlannerDebugHud.cs。
// 目标：tModLoader 1.4.4；需要游戏引用，不能当作纯 BCL 控制台文件编译。
// 不依赖 DodgePlanner/PlanStats 类型。规划器最终决策后调用 PlannerDebugFeed.Publish。
// HUD 主线程直接读快照；HTTP 线程也只读快照，不访问 Main/NPC/Player/Tile。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;
using Terraria.UI;

namespace AiTerra.Jev.Debugging
{
    /// <summary>一次已完成决策的值快照。距离 px；时间 tick、us；字符串应由调用方缓存。</summary>
    public struct PlannerDebugSnapshot
    {
        public bool HasValue, Active, NoSafeCandidate, JevOn;
        public long Tick, PublishedTimestamp;
        public string ActionName;
        public int Tier, FeasibleCandidates, TotalCandidates, SafeCandidates;
        public int NoSafeStreakTicks;
        public float FirstDangerTick, PredictedClearancePx, CurrentGapPx;
        public double DecisionUs;
        // 选中候选 30 tick 里站在平台上的比例；回平台倾向（0..1，-1 = 附近没平台）；离最近平台的格数（-1 = 没找到）
        public float PlatformScore, ReturnScore;
        public int PlatformDistTiles;
        // 参与推演的威胁个体数
        public int ThreatBosses, ThreatMinions, ThreatProjectiles;
        // 战斗区域：水平离中心格数（-1 = 没设区域）、半径格数、0 正常 1 软区 2 出界、"朝中心走"规则是否在接管
        public float ArenaDistTiles, ArenaRadiusTiles;
        public int ArenaZone;
        public bool ArenaRule;
    }

    /// <summary>受击那一 tick 冻结下来的规划快照。外部轮询有延迟，对受击用这个，不要用轮询到的"当前"。</summary>
    public struct PlannerDebugHit
    {
        public bool HasValue;
        public long Tick;
        public int Damage;
        public string Kind, Source;
        public PlannerDebugSnapshot Plan; // Plan.Tick == Tick 才是同一 tick 的规划
    }

    /// <summary>线程间共享快照。只在发布/复制期间持锁；不在锁内绘图、格式化、网络写入。</summary>
    public static class PlannerDebugFeed
    {
        private static readonly object Gate = new object();
        private static PlannerDebugSnapshot latest;
        private static int streakBeforeThisTick;

        /// <summary>
        /// 每个本地玩家的最终规划结果发布一次。相同 tick 重试覆盖结果，不重复累加连续计数。
        /// feasible 是成功评分的候选数，不是安全候选数。JevOn 建议表示有效意图是否参与本帧评分。
        /// predictedClearancePx 是预测下界；currentGapPx 是未膨胀的当前 AABB 有符号间距。
        /// 发布不创建字符串、不序列化、不写日志。调用方负责限定为本地受控玩家。
        /// </summary>
        public static void Publish(long tick, string actionName, int tier,
            float firstDangerTick, float predictedClearancePx, double decisionUs,
            int feasibleCandidates, int totalCandidates, bool noSafeCandidate, bool jevOn,
            float currentGapPx = float.NaN, int safeCandidates = -1, bool active = true,
            float platformScore = float.NaN, float returnScore = float.NaN, int platformDistTiles = -1,
            int threatBosses = 0, int threatMinions = 0, int threatProjectiles = 0,
            float arenaDistTiles = -1f, float arenaRadiusTiles = 0f, int arenaZone = 0, bool arenaRule = false)
        {
            lock (Gate)
            {
                if (!latest.HasValue || tick != latest.Tick)
                {
                    streakBeforeThisTick = latest.HasValue && latest.Active &&
                        tick > latest.Tick && tick - latest.Tick == 1
                        ? latest.NoSafeStreakTicks : 0;
                }
                if (!active) streakBeforeThisTick = 0;

                latest = new PlannerDebugSnapshot
                {
                    HasValue = true,
                    Active = active,
                    Tick = tick,
                    PublishedTimestamp = Stopwatch.GetTimestamp(),
                    ActionName = actionName ?? "Unknown",
                    Tier = tier,
                    FirstDangerTick = firstDangerTick,
                    PredictedClearancePx = predictedClearancePx,
                    CurrentGapPx = currentGapPx,
                    DecisionUs = decisionUs,
                    FeasibleCandidates = Math.Max(0, feasibleCandidates),
                    TotalCandidates = Math.Max(0, totalCandidates),
                    SafeCandidates = safeCandidates,
                    NoSafeCandidate = active && noSafeCandidate,
                    NoSafeStreakTicks = active && noSafeCandidate
                        ? (streakBeforeThisTick == int.MaxValue ? int.MaxValue : streakBeforeThisTick + 1)
                        : 0,
                    JevOn = jevOn,
                    PlatformScore = platformScore,
                    ReturnScore = returnScore,
                    PlatformDistTiles = platformDistTiles,
                    ThreatBosses = threatBosses,
                    ThreatMinions = threatMinions,
                    ThreatProjectiles = threatProjectiles,
                    ArenaDistTiles = arenaDistTiles,
                    ArenaRadiusTiles = arenaRadiusTiles,
                    ArenaZone = arenaZone,
                    ArenaRule = arenaRule
                };
            }
        }

        private static PlannerDebugHit lastHit;

        /// <summary>受击时调用（OnHurt 在同一 tick 规划之后），把那一刻的规划快照一起冻结。</summary>
        public static void RecordHit(long tick, int damage, string kind, string source)
        {
            lock (Gate)
                lastHit = new PlannerDebugHit
                {
                    HasValue = true, Tick = tick, Damage = damage, Kind = kind, Source = source, Plan = latest
                };
        }

        public static PlannerDebugHit ReadHit()
        {
            lock (Gate) return lastHit;
        }

        /// <summary>AI 停用时发布明确的停止状态；不要继续显示上一条安全结果。</summary>
        public static void Stop(long tick, bool jevOn = false)
        {
            Publish(tick, "Off", -1, float.NaN, float.NaN, 0,
                0, 0, false, jevOn, float.NaN, -1, false);
        }

        /// <summary>返回完整的值拷贝；可在 HUD 或 HTTP 线程调用。</summary>
        public static PlannerDebugSnapshot Read()
        {
            lock (Gate) return latest;
        }

        /// <summary>世界切换/退出时清空状态及连续计数。</summary>
        public static void Reset()
        {
            lock (Gate)
            {
                latest = default(PlannerDebugSnapshot);
                lastHit = default(PlannerDebugHit);
                streakBeforeThisTick = 0;
            }
        }

        /// <summary>快照发布至今的墙钟毫秒；未发布则 NaN。暂停时也会增加。</summary>
        public static double AgeMilliseconds(PlannerDebugSnapshot snapshot)
        {
            return snapshot.HasValue
                ? Math.Max(0, Stopwatch.GetTimestamp() - snapshot.PublishedTimestamp) *
                    (1000.0 / Stopwatch.Frequency)
                : double.NaN;
        }
    }

    /// <summary>
    /// 只读客户端面板；渲染每帧进行，普通文字每 5 个游戏 tick 重建。
    /// 可拖动（按住任意处拖，移动超过 4 UI 单位才算拖）、点标题行折叠/展开；位置和折叠状态写回 Config 存盘。
    /// 鼠标用真实鼠标（PlayerInput.MouseX/Y）：AI 每 tick 会把 Main.mouseX/Y 改成瞄准点，拿它判断会误以为鼠标在面板上。
    /// 只有真实鼠标在面板里（或正按着拖）时才设 mouseInterface，面板外不碰，不影响战斗输入。
    /// </summary>
    [Autoload(Side = ModSide.Client)]
    public sealed class PlannerDebugHudSystem : ModSystem
    {
        public static bool Enabled = true;
        public static bool HideWhenInventoryOpen = true;
        public const int RefreshTicks = 5;

        private const int RowCount = 13;
        private const float Padding = 8f;
        private const float EdgeMargin = 2f;
        private const float MaxTextScale = 0.8f;
        private const float DragThreshold = 4f;
        private const double StaleAfterMs = 500;

        // 布局（UI 逻辑单位，面板左上角）。Config.OnChanged → LoadLayout；拖完/点完 → SaveLayout 写回 Config 存盘
        private static Vector2 pos = new Vector2(20, 260);
        private static bool collapsed = true;
        private static bool pressing, dragging, prevMouseLeft;
        private static Vector2 pressAt, grabOffset;
        private static bool saveFailedLogged;

        private readonly string[] rows = new string[RowCount];
        private readonly Color[] colors = new Color[RowCount];
        private string collapsedRow = "";
        private Color collapsedColor = Color.White;
        private LegacyGameInterfaceLayer layer;
        private PlannerDebugSnapshot cached;
        private bool cacheValid, cachedPaused, cachedStale, cachedCollapsed;
        private long lastRefreshTick, cachedHitTick = -1;
        private float naturalWidth, collapsedWidth, naturalLineHeight = 20f;

        /// <summary>从配置读布局；正在拖的时候不覆盖。</summary>
        public static void LoadLayout(int x, int y, bool isCollapsed)
        {
            if (pressing) return;
            pos = new Vector2(x, y);
            collapsed = isCollapsed;
        }

        public override void Load()
        {
            // 缓存 layer 和方法委托，避免每次 ModifyInterfaceLayers 都 new。
            layer = new LegacyGameInterfaceLayer("AiTerra: Planner Debug",
                DrawPanel, InterfaceScaleType.UI);
        }

        public override void OnWorldLoad() { Clear(); }
        public override void OnWorldUnload() { Clear(); }
        public override void Unload() { Clear(); layer = null; }

        private void Clear()
        {
            cacheValid = false;
            pressing = dragging = false;
            PlannerDebugFeed.Reset();
        }

        public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
        {
            if (Main.dedServ || layer == null) return;
            int index = layers.Count;
            for (int i = 0; i < layers.Count; i++)
            {
                if (layers[i].Name == layer.Name) return;
                if (layers[i].Name == "Vanilla: Mouse Text")
                {
                    index = i;
                }
            }
            layers.Insert(index, layer);
        }

        private bool DrawPanel()
        {
            if (!Enabled || Main.dedServ || Main.gameMenu || Main.hideUI || Main.mapFullscreen ||
                (HideWhenInventoryOpen && Main.playerInventory))
            {
                if (pressing) EndPress(false);
                prevMouseLeft = Main.mouseLeft;
                return true;
            }

            PlannerDebugSnapshot snapshot = PlannerDebugFeed.Read();
            long nowTick = unchecked((long)Main.GameUpdateCount);
            bool paused = Main.gamePaused;
            bool stale = snapshot.HasValue && snapshot.Active && !paused &&
                PlannerDebugFeed.AgeMilliseconds(snapshot) > StaleAfterMs;

            // 风险、停用、Jev、超时/过期、折叠状态变化立即刷新，不等 5 tick。
            bool criticalChange = !cacheValid || snapshot.HasValue != cached.HasValue ||
                snapshot.Active != cached.Active || snapshot.Tier != cached.Tier ||
                snapshot.NoSafeCandidate != cached.NoSafeCandidate || snapshot.JevOn != cached.JevOn ||
                (snapshot.DecisionUs > 1000) != (cached.DecisionUs > 1000) ||
                paused != cachedPaused || stale != cachedStale || collapsed != cachedCollapsed ||
                PlannerDebugFeed.ReadHit().Tick != cachedHitTick;
            if (criticalChange || nowTick < lastRefreshTick || nowTick - lastRefreshTick >= RefreshTicks)
            {
                Rebuild(snapshot, paused, stale);
                cached = snapshot;
                cachedPaused = paused;
                cachedStale = stale;
                cachedCollapsed = collapsed;
                cacheValid = true;
                lastRefreshTick = nowTick;
            }

            // InterfaceScaleType.UI 已应用 UIScaleMatrix：这里的所有坐标都是 UI 逻辑单位，不再乘 UIScale。
            float uiScale = Math.Max(0.01f, Main.UIScale);
            float uiWidth = Main.screenWidth / uiScale;
            float uiHeight = Main.screenHeight / uiScale;
            int shownRows = collapsed ? 1 : RowCount;
            float textNatural = collapsed ? collapsedWidth : naturalWidth;
            float textScale = Math.Min(MaxTextScale, Math.Min(
                (uiWidth - 2 * EdgeMargin - 2 * Padding) / Math.Max(1, textNatural),
                (uiHeight - 2 * EdgeMargin - 2 * Padding) / Math.Max(1, shownRows * (naturalLineHeight + 4))));
            if (textScale <= 0) return true;
            float lineHeight = (naturalLineHeight + 4) * textScale;
            float width = Math.Min(uiWidth - 2 * EdgeMargin,
                Math.Max(collapsed ? 160 : 260, textNatural * textScale + 2 * Padding + 4));
            float height = shownRows * lineHeight + 2 * Padding;

            // 真实鼠标 → UI 单位
            Vector2 mouse = new Vector2(PlayerInput.MouseX / uiScale, PlayerInput.MouseY / uiScale);
            HandleMouse(mouse, width, height, lineHeight, uiWidth, uiHeight);
            pos = ClampToScreen(pos, width, height, uiWidth, uiHeight);

            Rectangle background = new Rectangle((int)pos.X, (int)pos.Y,
                (int)Math.Ceiling(width), (int)Math.Ceiling(height));
            SpriteBatch sb = Main.spriteBatch;
            // 此 layer 已由游戏 Begin/End；不要在这里另开 SpriteBatch。
            Texture2D px = TextureAssets.MagicPixel.Value;
            sb.Draw(px, background, Color.Black * (dragging ? 0.7f : 0.55f));
            Color border = Color.Gray * (pressing ? 0.9f : 0.5f);
            sb.Draw(px, new Rectangle(background.X, background.Y, background.Width, 1), border);
            sb.Draw(px, new Rectangle(background.X, background.Bottom - 1, background.Width, 1), border);
            sb.Draw(px, new Rectangle(background.X, background.Y, 1, background.Height), border);
            sb.Draw(px, new Rectangle(background.Right - 1, background.Y, 1, background.Height), border);
            Color accent = cached.Active && !cachedStale && !cachedPaused ? TierColor(cached.Tier) : Color.Gray;
            sb.Draw(px, new Rectangle(background.X + 1, background.Y + 1, 3, background.Height - 2), accent);
            Vector2 textOrigin = pos + new Vector2(Padding + 2, Padding);
            if (collapsed)
                Utils.DrawBorderString(sb, collapsedRow, textOrigin, collapsedColor, textScale);
            else
                for (int i = 0; i < RowCount; i++)
                    Utils.DrawBorderString(sb, rows[i], textOrigin + new Vector2(0, i * lineHeight), colors[i], textScale);
            return true;
        }

        // 按下（本帧刚按下且在面板里）→ 记起点；按住移动超过阈值 = 拖；松开时没拖过且起点在标题行 = 点击折叠/展开
        private static void HandleMouse(Vector2 mouse, float width, float height, float lineHeight,
            float uiWidth, float uiHeight)
        {
            bool inside = mouse.X >= pos.X && mouse.X <= pos.X + width && mouse.Y >= pos.Y && mouse.Y <= pos.Y + height;
            bool justPressed = Main.mouseLeft && !prevMouseLeft;
            prevMouseLeft = Main.mouseLeft;
            if (!pressing && justPressed && inside)
            {
                pressing = true;
                dragging = false;
                pressAt = mouse;
                grabOffset = mouse - pos;
            }
            if (pressing)
            {
                if (Main.mouseLeft)
                {
                    if (!dragging && Vector2.Distance(mouse, pressAt) > DragThreshold) dragging = true;
                    if (dragging) pos = ClampToScreen(mouse - grabOffset, width, height, uiWidth, uiHeight);
                }
                else
                {
                    bool onTitle = pressAt.Y - pos.Y <= Padding + lineHeight;
                    bool toggled = !dragging && onTitle;
                    if (toggled) collapsed = !collapsed;
                    EndPress(dragging || toggled);
                }
            }
            // 只在真实鼠标落在面板上（或正拖着）时挡住点击穿透；面板外不碰，战斗输入照常
            if ((inside || pressing) && Main.LocalPlayer != null) Main.LocalPlayer.mouseInterface = true;
        }

        private static void EndPress(bool changed)
        {
            pressing = false;
            dragging = false;
            if (changed) SaveLayout();
        }

        private static Vector2 ClampToScreen(Vector2 p, float width, float height, float uiWidth, float uiHeight)
        {
            float maxX = Math.Max(EdgeMargin, uiWidth - width - EdgeMargin);
            float maxY = Math.Max(EdgeMargin, uiHeight - height - EdgeMargin);
            return new Vector2(MathHelper.Clamp(p.X, EdgeMargin, maxX), MathHelper.Clamp(p.Y, EdgeMargin, maxY));
        }

        // 写回 AiTerra_Config.json。tML 没有公开的存盘 API，用 ConfigManager.Save（internal）；不触发 OnChanged
        private static void SaveLayout()
        {
            var config = global::AiTerra.Config.I;
            if (config == null) return;
            config.PlannerHudX = (int)Math.Round(pos.X);
            config.PlannerHudY = (int)Math.Round(pos.Y);
            config.PlannerHudCollapsed = collapsed;
            try
            {
                MethodInfo save = typeof(ConfigManager).GetMethod("Save",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(ModConfig) }, null);
                if (save != null) save.Invoke(null, new object[] { config });
                else if (!saveFailedLogged)
                {
                    saveFailedLogged = true;
                    global::AiTerra.DiagLog.Write("[hud] 找不到 ConfigManager.Save，面板位置只在本次游戏内有效");
                }
            }
            catch (Exception e)
            {
                if (!saveFailedLogged)
                {
                    saveFailedLogged = true;
                    global::AiTerra.DiagLog.Write("[hud] 面板位置存盘失败: " + (e.InnerException ?? e).Message);
                }
            }
        }

        /// <summary>只在节流到期或关键状态变化时格式化字符串、测量文字。</summary>
        private void Rebuild(PlannerDebugSnapshot s, bool paused, bool stale)
        {
            bool usable = s.HasValue && s.Active;
            for (int i = 0; i < RowCount; i++) colors[i] = Color.White;
            string tier = s.Tier == 0 ? "0 安全" : s.Tier == 1 ? "1 前12帧安全" :
                s.Tier == 2 ? "2 危险" : "无可执行结果";
            rows[0] = "[-] AI | 动作: " + (s.HasValue ? s.ActionName : "等待规划器");
            rows[1] = "tier: " + (usable ? tier : "停止/无数据");
            rows[2] = "首危: " + (!usable || s.Tier < 0 || s.Tier > 2 ? "--" :
                s.FirstDangerTick > 30 ? ">30 tick" : Number(s.FirstDangerTick, "0.0") + " tick");
            rows[3] = "预测净空下界: " + (usable ? Number(s.PredictedClearancePx, "0.0") : "--") + " px";
            rows[4] = "当前AABB间距: " + (usable ? Number(s.CurrentGapPx, "0.0") : "--") + " px";
            rows[5] = "本次决策: " + (usable ? Number(s.DecisionUs, "0.0") : "--") + " us";
            rows[6] = "可行候选: " + s.FeasibleCandidates.ToString(CultureInfo.InvariantCulture) + "/" +
                s.TotalCandidates.ToString(CultureInfo.InvariantCulture) +
                (s.SafeCandidates >= 0 ? "  安全:" + s.SafeCandidates.ToString(CultureInfo.InvariantCulture) : "");
            rows[7] = "连续无安全: " + s.NoSafeStreakTicks.ToString(CultureInfo.InvariantCulture) + " tick";
            rows[8] = "Jev: " + (s.JevOn ? "on" : "off");
            rows[9] = "数据: " + (!s.HasValue ? "尚未发布" : paused ? "游戏暂停" :
                !s.Active ? "规划器停止" : stale ? "STALE / 已过期" :
                "tick " + s.Tick.ToString(CultureInfo.InvariantCulture));

            int threats = s.ThreatBosses + s.ThreatMinions + s.ThreatProjectiles;
            rows[10] = "威胁: boss" + s.ThreatBosses.ToString(CultureInfo.InvariantCulture) +
                " 小怪" + s.ThreatMinions.ToString(CultureInfo.InvariantCulture) +
                " 弹幕" + s.ThreatProjectiles.ToString(CultureInfo.InvariantCulture) +
                " | 站台 " + (usable ? Number(s.PlatformScore * 100, "0") : "--") + "%" +
                " 回台 " + (usable && s.ReturnScore >= 0 ? Number(s.ReturnScore, "0.00") : "--") +
                " 最近平台 " + (usable && s.PlatformDistTiles >= 0 ? s.PlatformDistTiles.ToString(CultureInfo.InvariantCulture) + "格" : "--");
            PlannerDebugHit hit = PlannerDebugFeed.ReadHit();
            cachedHitTick = hit.Tick;
            rows[11] = !hit.HasValue ? "上次受击: --" :
                "上次受击: tick " + hit.Tick.ToString(CultureInfo.InvariantCulture) + " " +
                hit.Damage.ToString(CultureInfo.InvariantCulture) + "血 " + hit.Source +
                (hit.Plan.HasValue && hit.Plan.Active && hit.Plan.Tick == hit.Tick
                    ? " | 当时 T" + hit.Plan.Tier.ToString(CultureInfo.InvariantCulture) + " " + hit.Plan.ActionName +
                      " AABB " + Number(hit.Plan.CurrentGapPx, "0")
                    : " | 那 tick 没有规划快照");
            bool hasArena = usable && s.ArenaDistTiles >= 0;
            rows[12] = "场地: " + (!hasArena ? "--" :
                "离中心 " + Number(s.ArenaDistTiles, "0") + "/" + Number(s.ArenaRadiusTiles, "0") + "格 " +
                (s.ArenaZone == 2 ? "出界" : s.ArenaZone == 1 ? "软区" : "正常") + (s.ArenaRule ? " | 规则:往回走" : ""));
            colors[12] = !hasArena ? Color.Gray : s.ArenaZone == 2 ? Color.Red : s.ArenaZone == 1 ? Color.Orange : Color.White;
            colors[10] = usable && s.ReturnScore >= 0 && s.PlatformScore <= 0 ? Color.Orange : Color.White;
            colors[11] = hit.HasValue ? Color.Salmon : Color.Gray;

            colors[1] = usable ? TierColor(s.Tier) : Color.Gray;
            if (usable && s.PredictedClearancePx < 0) colors[3] = Color.Orange;
            if (usable && s.CurrentGapPx < 0) colors[4] = Color.Red;
            colors[5] = usable && s.DecisionUs > 1000 ? Color.Red : Color.White;
            colors[7] = s.NoSafeStreakTicks > 0 ? Color.Red : Color.White;
            colors[8] = s.JevOn ? Color.LightSkyBlue : Color.Gray;
            colors[9] = stale ? Color.Orange : Color.Gray;

            // 折叠时一行：[+] AI | tier0 | RightSmall | 320us（暂停/停止/过期直接写状态）
            if (!s.HasValue) collapsedRow = "[+] AI | 等待规划器";
            else if (!s.Active) collapsedRow = "[+] AI | 停止";
            else
                collapsedRow = "[+] AI | " + (s.Tier >= 0 && s.Tier <= 2 ? "tier" + s.Tier.ToString(CultureInfo.InvariantCulture) : "--") +
                    " | " + s.ActionName + " | " + Number(s.DecisionUs, "0") + "us" +
                    " | 威胁" + threats.ToString(CultureInfo.InvariantCulture) +
                    (s.ArenaZone == 2 ? " | 出界" : s.ArenaZone == 1 ? " | 软区" : "") +
                    (s.NoSafeStreakTicks > 0 ? " | 无安全" + s.NoSafeStreakTicks.ToString(CultureInfo.InvariantCulture) : "") +
                    (paused ? " | 暂停" : stale ? " | STALE" : "");
            collapsedColor = !usable || paused || stale ? Color.Gray :
                s.CurrentGapPx < 0 || s.NoSafeStreakTicks > 0 ? Color.Red : TierColor(s.Tier);

            naturalWidth = 0;
            var font = FontAssets.MouseText.Value;
            naturalLineHeight = Math.Max(1, font.MeasureString("中文Ag").Y);
            for (int i = 0; i < RowCount; i++)
                naturalWidth = Math.Max(naturalWidth, font.MeasureString(rows[i]).X);
            collapsedWidth = font.MeasureString(collapsedRow).X;
        }

        private static Color TierColor(int tier)
        {
            return tier == 0 ? new Color(80, 220, 120) :
                tier == 1 ? new Color(255, 200, 80) :
                tier == 2 ? new Color(255, 80, 80) : Color.Gray;
        }

        private static string Number(double value, string format)
        {
            return double.IsNaN(value) || double.IsInfinity(value)
                ? "--" : value.ToString(format, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>可选：复用已有 HTTP 服务器的 GET /debug/planner，不创建监听器或后台线程。</summary>
    public static class PlannerDebugHttp
    {
        /// <summary>在 HTTP 工作线程调用；每请求序列化一次，不占用游戏更新线程。</summary>
        public static byte[] GetJsonBytes()
        {
            PlannerDebugSnapshot s = PlannerDebugFeed.Read();
            double age = PlannerDebugFeed.AgeMilliseconds(s);
            bool usable = s.HasValue && s.Active;
            bool hasTier = usable && s.Tier >= 0 && s.Tier <= 2;
            // 显式投影成属性 DTO：System.Text.Json 默认不序列化上述 public 字段。
            // 非有限数用 null 表示，避免 NaN/Infinity 导致标准 JSON 序列化失败。
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                hasValue = s.HasValue,
                active = s.Active,
                tick = s.Tick,
                action = s.ActionName ?? "",
                tier = usable ? (int?)s.Tier : null,
                horizonTicks = 30,
                firstDangerTick = hasTier && s.FirstDangerTick <= 30
                    ? Finite(s.FirstDangerTick) : null,
                predictedClearanceLowerBoundPx = usable ? Finite(s.PredictedClearancePx) : null,
                currentAabbGapPx = usable ? Finite(s.CurrentGapPx) : null,
                decisionUs = usable ? Finite(s.DecisionUs) : null,
                feasibleCandidates = s.FeasibleCandidates,
                totalCandidates = s.TotalCandidates,
                safeCandidates = s.SafeCandidates >= 0 ? (int?)s.SafeCandidates : null,
                noSafeCandidate = s.NoSafeCandidate,
                noSafeStreakTicks = s.NoSafeStreakTicks,
                jevOn = s.JevOn,
                platformScore = usable ? Finite(s.PlatformScore) : null,
                returnScore = usable && s.ReturnScore >= 0 ? Finite(s.ReturnScore) : null,
                nearestPlatformTiles = usable && s.PlatformDistTiles >= 0 ? (int?)s.PlatformDistTiles : null,
                threats = new
                {
                    bosses = s.ThreatBosses,
                    minions = s.ThreatMinions,
                    projectiles = s.ThreatProjectiles,
                    total = s.ThreatBosses + s.ThreatMinions + s.ThreatProjectiles
                },
                arena = usable && s.ArenaDistTiles >= 0 ? new
                {
                    distTiles = Finite(s.ArenaDistTiles),
                    radiusTiles = Finite(s.ArenaRadiusTiles),
                    zone = s.ArenaZone == 2 ? "outside" : s.ArenaZone == 1 ? "soft" : "inside",
                    returnRule = s.ArenaRule
                } : null,
                lastHit = LastHitDto(),
                ageMs = Finite(age),
                stale = usable && age > 500
            });
        }

        // 受击那一 tick 冻结的快照；plan 为 null = 那一 tick 没有规划（AI 没在驾驶）
        private static object LastHitDto()
        {
            PlannerDebugHit h = PlannerDebugFeed.ReadHit();
            if (!h.HasValue) return null;
            PlannerDebugSnapshot p = h.Plan;
            bool same = p.HasValue && p.Active && p.Tick == h.Tick;
            return new
            {
                tick = h.Tick,
                damage = h.Damage,
                kind = h.Kind,
                source = h.Source,
                plan = same ? new
                {
                    action = p.ActionName,
                    tier = p.Tier,
                    firstDangerTick = p.FirstDangerTick <= 30 ? Finite(p.FirstDangerTick) : null,
                    predictedClearanceLowerBoundPx = Finite(p.PredictedClearancePx),
                    currentAabbGapPx = Finite(p.CurrentGapPx),
                    safeCandidates = p.SafeCandidates,
                    threats = p.ThreatBosses + p.ThreatMinions + p.ThreatProjectiles
                } : null
            };
        }

        /// <summary>
        /// HttpListener 路由适配。返回 true 表示已处理且已关闭响应；false 则交回原路由。
        /// 其他服务器框架可直接使用 GetJsonBytes()，无需采用本方法。
        /// </summary>
        public static bool TryHandle(HttpListenerContext context)
        {
            if (context.Request.Url == null || context.Request.Url.AbsolutePath != "/debug/planner")
                return false;
            HttpListenerResponse response = context.Response;
            try
            {
                response.Headers["Cache-Control"] = "no-store";
                if (context.Request.HttpMethod != "GET")
                {
                    response.StatusCode = 405;
                    response.Headers["Allow"] = "GET";
                    response.ContentLength64 = 0;
                }
                else
                {
                    byte[] body = GetJsonBytes();
                    response.StatusCode = 200;
                    response.ContentType = "application/json; charset=utf-8";
                    response.ContentLength64 = body.Length;
                    response.OutputStream.Write(body, 0, body.Length);
                }
            }
            catch (IOException) { }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                try { response.Close(); }
                catch (ObjectDisposedException) { }
                catch (HttpListenerException) { }
                catch (IOException) { }
            }
            return true;
        }

        private static double? Finite(double value)
        {
            return double.IsNaN(value) || double.IsInfinity(value) ? (double?)null : value;
        }
    }
}
