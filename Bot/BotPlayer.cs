using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Microsoft.Xna.Framework;
using Newtonsoft.Json.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

// 原 TerrariaBotMod(作者 NekoNja&鱼在试),11-12 合并进 Ai terra(当时内部名 TerraBlind,11-29 改为 AiTerra)。
// 原来两个 mod 互不引用、靠反射找对方的类,合并后都改成直接调用。
namespace AiTerra.Bot
{    /// <summary>
    /// 在 SetControls 里应用缓存的输入，在 PostUpdate 里消费指令、自动重生/喝药、导出状态。
    /// </summary>
    // 【不自动加载,由 AiTerra.Load 手动 AddContent】。tModLoader 先自动加载、再调 Mod.Load,
    // 这样它排在所有 ModPlayer 最后:SetControls 写的控制盖过 AiTerra 的,PostUpdate 在它们之后,
    // 和原来两个 mod 时(按名字加载 AiTerra < TerrariaBotMod)的顺序一样
    [Autoload(false)]
    public class BotPlayer : ModPlayer
    {
        private bool left, right, up, down, jump, use;
        private bool hasAim;
        private float aimX, aimY;   // 瞄准点，世界坐标（像素）
        private int frameCounter;
        private int mineX = -1, mineY = -1;   // 当前挖掘目标 tile
        private long mineUntil;               // 挖到这个时间还没挖完就放弃
        private int savedSelected = -1;       // 挖掘前选中的物品栏格子
        private int placeType = 0;            // 正在放置的物品类型
        private int placeX = -1, placeY = -1; // 放置目标 tile
        private long placeUntil;              // 放置超时
        private int hotbarRequest = -1;       // 请求切换到的热键栏格子（0-9）
        private bool quickHealRequest;        // 请求按 H 喝药
        private bool inventoryOpen;           // 请求的背包开关状态（等价按 Esc 打开）
        private bool inventoryRequest;        // 有一次背包开关要执行（只执行一次，不每帧强制）
        private long inputUntil;              // 最近一条 input 指令的有效期：只有它管方向键/跳/使用/瞄准

        // 【按通道接管，不再"收到任何一行就全盘接管 2 秒"】
        // 原来 BotBridge.LastRecvTicks 是一道总门：哪怕只发 mine，也每帧把 left/right/jump/use 写成 false。
        // 本 mod 的 SetControls 排在 AiTerra 后面（按名字加载，AiTerra < TerrariaBotMod），
        // 于是 clear_spawn 每 0.35 秒一条 mine，AiTerra 的走位和攻击就整段被压掉
        // （2026-10-29 日志：规划器选 LeftSmall 400 tick，人一格没动，被史莱姆打掉一半血）。
        //   input        方向键/跳/使用/瞄准，有效期 2 秒（断连安全底线不变）
        //   mine/place   只动"选哪件工具 + 鼠标 + 使用键"，有自己的超时，不碰移动
        //   select/heal/inv/craft  一次性请求，执行一次就完
        // AiTerra 在打（Combat 这一帧有目标）时 mine/place 让开，不抢武器和使用键
        public override void SetControls()
        {
            if (Player.whoAmI != Main.myPlayer)
                return;
            // 11-30 主播:真人窗口(联机且 AiClient=false,比如主播的 Nek)不要任何 AI 介入:
            // 憋气接管、低血自动回血、Bot 桥指令都不做(和 HTTP 接口同一个开关)
            if (!AgentNetwork.CanAutomate)
                return;

            // 憋气反射优先于一切：它接管时，下面的移动/挖矿/放置这一帧都不做
            if (Oxygen.Apply(Player))
                return;

            long now = Environment.TickCount64;
            if (now < inputUntil)
            {
                Player.controlLeft = left;
                Player.controlRight = right;
                Player.controlUp = up;
                Player.controlDown = down;
                Player.controlJump = jump;
                Player.controlUseItem = use;

                // 瞄准：世界坐标转屏幕坐标写进鼠标，近战/弓朝这个点
                if (hasAim)
                {
                    Vector2 screen = new Vector2(aimX, aimY) - Main.screenPosition;
                    Main.mouseX = (int)screen.X;
                    Main.mouseY = (int)screen.Y;
                }
            }

            // 真实按键模拟：数字键切热键栏、H 键喝药（不直接改背包）
            if (hotbarRequest >= 0 && hotbarRequest < 10)
            {
                Player.selectedItem = hotbarRequest;
                hotbarRequest = -1;
            }
            if (quickHealRequest)
            {
                Player.controlQuickHeal = true;
                global::AiTerra.PotionLog.Hint("Bot 层快捷回血(按 H)");
                quickHealRequest = false;
            }

            // 背包开关：等价于玩家按 Esc 打开/关闭（只改 UI 状态，不碰物品）。执行一次，不每帧强制
            if (inventoryRequest)
            {
                Main.playerInventory = inventoryOpen;
                inventoryRequest = false;
            }

            // AiTerra 在打：挖/放先停，别把武器换成镐、别把鼠标从怪身上拽走。
            // 挖掘前记下的选中格也作废：现在手上是 Combat 选的武器，挖完不该切回旧格子
            if ((mineX >= 0 || placeType > 0) && Combat.AimTarget.HasValue)
            {
                savedSelected = -1;
                return;
            }

            // 放置：真实模拟——选中方块物品、瞄准地面、按住使用键，让游戏判定放置
            if (placeType > 0 && now < placeUntil)
            {
                if (placeX < 0 || placeY < 0 || placeX >= Main.maxTilesX || placeY >= Main.maxTilesY
                    || Main.tile[placeX, placeY].HasTile)
                {
                    placeType = 0;
                }
                else
                {
                    Vector2 target = new Vector2(placeX * 16f + 8f, placeY * 16f + 8f);
                    Vector2 screen = target - Main.screenPosition;
                    Main.mouseX = (int)screen.X;
                    Main.mouseY = (int)screen.Y;
                    Cursor.Mark();   // 机器人放的(SprayGuard:不让喷漆器染)
                    Player.controlUseItem = true;
                }
            }
            // 挖掘：真实模拟——选斧/镐、瞄准方块、按住使用键，让游戏自己判定砍伐/挖掘
            if (mineX >= 0)
            {
                if (Environment.TickCount64 > mineUntil
                    || mineX >= Main.maxTilesX || mineY >= Main.maxTilesY
                    || !Main.tile[mineX, mineY].HasTile)
                {
                    EndMining();
                }
                else
                {
                    int tool = FindTool(mineX, mineY);
                    if (tool >= 0)
                    {
                        if (savedSelected < 0) savedSelected = Player.selectedItem;
                        Player.selectedItem = tool;
                        Vector2 target = new Vector2(mineX * 16f + 8f, mineY * 16f + 8f);
                        Vector2 screen = target - Main.screenPosition;
                        Main.mouseX = (int)screen.X;
                        Main.mouseY = (int)screen.Y;
                        Player.controlUseItem = true;
                        // 不再强制站定：移动归 input 通道和 AiTerra，挖的时候照样能躲
                    }
                }
            }
        }

        // 兜底：开始挥武器前直接转向瞄准点，鼠标覆盖万一没生效，近战也朝敌人挥
        public override bool CanUseItem(Item item)
        {
            if (hasAim && Player.whoAmI == Main.myPlayer)
                Player.ChangeDir(aimX >= Player.Center.X ? 1 : -1);
            return true;
        }

        public override void PostUpdate()
        {
            if (Player.whoAmI != Main.myPlayer)
                return;
            if (!AgentNetwork.CanAutomate)
            {
                // 真人窗口:Bot 桥发来的指令一律丢掉,也不感知憋气、不按快速回血
                while (BotBridge.Inbox.TryDequeue(out _)) { }
                return;
            }

            // 消费所有指令（input/select/inv/craft/mine/place/heal）
            while (BotBridge.Inbox.TryDequeue(out var line))
            {
                try { HandleCommand(line); }
                catch { /* 坏消息不影响游戏 */ }
            }

            if (!Player.dead)
                Oxygen.Sense(Player);

            // 死亡不再自动重生：真实流程需要玩家点“重生”按钮
            // 低血喝药：只发“按 H”的输入，不直接回血
            if (!Player.dead && Player.statLife < Player.statLifeMax2 * 0.35f && frameCounter % 30 == 0)
            {
                quickHealRequest = true;
            }

            if (++frameCounter % 3 != 0)   // 约 20 Hz
                return;

            SendState();
        }

        private void HandleCommand(string line)
        {
            var o = JObject.Parse(line);
            var cmd = (string)o["cmd"];
            switch (cmd)
            {
                case "input":
                    left = o.Value<bool?>("left") ?? false;
                    right = o.Value<bool?>("right") ?? false;
                    up = o.Value<bool?>("up") ?? false;
                    down = o.Value<bool?>("down") ?? false;
                    jump = o.Value<bool?>("jump") ?? false;
                    use = o.Value<bool?>("use") ?? false;
                    inputUntil = Environment.TickCount64 + 2000;
                    var aim = o["aim"] as JObject;
                    hasAim = aim != null;
                    if (hasAim)
                    {
                        aimX = aim.Value<float>("x");
                        aimY = aim.Value<float>("y");
                    }
                    break;

                case "select":
                    hotbarRequest = (int)o["slot"];
                    break;

                case "inv":
                    inventoryOpen = !Main.playerInventory;
                    inventoryRequest = true;
                    break;

                case "craft":
                    // 真实流程：只打开背包，让玩家在左侧点配方（合成由鼠标点击完成）
                    inventoryOpen = true;
                    inventoryRequest = true;
                    break;

                case "heal":
                    quickHealRequest = true;
                    break;

                case "oxygen_diag":
                    Oxygen.Diagnose(Player);
                    break;

                case "favorite":
                    // 合成前临时取消收藏（收藏的矿石可能被配方检查排除），合成后再收藏回来
                    {
                        bool fav = o.Value<bool?>("value") ?? true;
                        for (int s = 0; s < Player.inventory.Length; s++)
                        {
                            var favIt = Player.inventory[s];
                            if (favIt != null && !favIt.IsAir) favIt.favorited = fav;
                        }
                    }
                    break;

                case "mine":
                    mineX = (int)o["x"];
                    mineY = (int)o["y"];
                    mineUntil = Environment.TickCount64 + 5000;
                    break;

                case "place":
                {
                    int ptype = (int)o["type"];
                    int px = (int)o["x"], py = (int)o["y"];
                    int slot = FindItemSlot(ptype);
                    // 只能用数字键切热键栏；物品在背包里就需要玩家先拖到热键栏
                    if (slot >= 0 && slot < 10)
                    {
                        hotbarRequest = slot;
                        placeType = ptype;
                        placeX = px;
                        placeY = py;
                        placeUntil = Environment.TickCount64 + 2500;
                    }
                    break;
                }

                case "trash":
                {
                    // 清空指定背包格：用于丢弃不需要/作弊来源的物品，不进世界也不掉落
                    int slot = (int)o["slot"];
                    if (slot >= 0 && slot < Player.inventory.Length)
                        Player.inventory[slot] = new Item();
                    break;
                }
            }
        }

        private int FindItemSlot(int type)
        {
            for (int i = 0; i < Player.inventory.Length; i++)
            {
                var it = Player.inventory[i];
                if (it != null && it.type == type && it.stack > 0)
                    return i;
            }
            return -1;
        }

        private void MineTile(int tx, int ty)
        {
            // 保留旧接口（真实挖掘在 SetControls 里执行），这里只设置目标
            mineX = tx;
            mineY = ty;
            mineUntil = Environment.TickCount64 + 5000;
        }

        private int FindTool(int tx, int ty)
        {
            bool isTree = Main.tile[tx, ty].TileType == TileID.Trees;
            int best = -1, bestPower = -1;
            for (int i = 0; i < 10; i++)
            {
                var it = Player.inventory[i];
                if (it == null || it.IsAir) continue;
                int power = isTree ? it.axe : it.pick;
                if (power > bestPower) { bestPower = power; best = i; }
            }
            return best;
        }

        private void EndMining()
        {
            mineX = -1;
            mineY = -1;
            if (savedSelected >= 0)
            {
                Player.selectedItem = savedSelected;
                savedSelected = -1;
            }
        }

        private void SendState()
        {
            var sb = new StringBuilder(2048);
            sb.Append("{\"cmd\":\"state\"");
            sb.Append(",\"hp\":").Append(Player.statLife);
            sb.Append(",\"hpMax\":").Append(Player.statLifeMax2);
            sb.Append(",\"mp\":").Append(Player.statMana);
            sb.Append(",\"x\":").Append((int)Player.Center.X);
            sb.Append(",\"y\":").Append((int)Player.Center.Y);
            sb.Append(",\"dir\":").Append(Player.direction);
            sb.Append(",\"selected\":").Append(Player.selectedItem);
            sb.Append(",\"dead\":").Append(Player.dead ? "true" : "false");
            sb.Append(",\"respawnTimer\":").Append(Player.respawnTimer);
            sb.Append(",\"difficulty\":").Append(Player.difficulty);
            sb.Append(",\"day\":").Append(Main.dayTime ? "true" : "false");
            sb.Append(",\"breath\":").Append(Player.breath);
            sb.Append(",\"breathMax\":").Append(Player.breathMax);
            sb.Append(",\"wet\":").Append(Player.wet ? "true" : "false");
            sb.Append(",\"headWet\":").Append(Oxygen.HeadWet ? "true" : "false");
            sb.Append(",\"oxygen\":\"").Append(Oxygen.State).Append('"');
            sb.Append(",\"recalls\":").Append(Oxygen.Recalls);
            sb.Append(",\"oxygenDiag\":\"").Append(EscapeJson(Oxygen.LastDiag).Replace("\n", "\\n")).Append('"');

            // 玩家周围 ±5 格（水平）、±3 格（垂直）的平均/最大亮度
            {
                int pcx = (int)(Player.Center.X / 16f);
                int pcy = (int)(Player.Center.Y / 16f);
                int sum = 0, cnt = 0, maxv = 0;
                for (int dx = -5; dx <= 5; dx++)
                {
                    for (int dy = -3; dy <= 3; dy++)
                    {
                        int x = pcx + dx, y = pcy + dy;
                        if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) continue;
                        var c = Lighting.GetColor(x, y);
                        int v = (c.R + c.G + c.B) / 3;
                        sum += v; cnt++;
                        if (v > maxv) maxv = v;
                    }
                }
                int avg = cnt > 0 ? sum / cnt : 0;
                sb.Append(",\"light\":").Append(avg * 100 / 255);
                sb.Append(",\"lightMax\":").Append(maxv * 100 / 255);
            }

            // 物品栏（前 50 格）
            sb.Append(",\"inv\":[");
            int invCount = 0;
            for (int s = 0; s < 50 && s < Player.inventory.Length; s++)
            {
                var it = Player.inventory[s];
                if (it == null || it.IsAir) continue;
                if (invCount > 0) sb.Append(',');
                sb.Append("{\"slot\":").Append(s)
                  .Append(",\"type\":").Append(it.type)
                  .Append(",\"name\":\"").Append(EscapeJson(Lang.GetItemNameValue(it.type))).Append('"')
                  .Append(",\"stack\":").Append(it.stack)
                  .Append(",\"damage\":").Append(it.damage)
                  .Append(",\"pick\":").Append(it.pick)
                  .Append(",\"axe\":").Append(it.axe)
                  .Append(",\"hammer\":").Append(it.hammer)
                  .Append(",\"useTime\":").Append(it.useTime)
                  .Append(",\"ammo\":").Append(it.ammo)
                  .Append('}');
                invCount++;
            }
            sb.Append(']');

            // 可合成配方（最多 30 个）
            sb.Append(",\"craftable\":[");
            int cc = 0;
            try
            {
                Recipe.FindRecipes();
                for (int i = 0; i < Main.numAvailableRecipes && cc < 30; i++)
                {
                    var r = Main.recipe[Main.availableRecipe[i]];
                    if (r == null || r.createItem == null) continue;
                    if (cc > 0) sb.Append(',');
                    sb.Append("{\"idx\":").Append(i)
                      .Append(",\"result\":{\"type\":").Append(r.createItem.type)
                      .Append(",\"name\":\"").Append(EscapeJson(Lang.GetItemNameValue(r.createItem.type))).Append('"')
                      .Append(",\"stack\":").Append(r.createItem.stack).Append('}')
                      .Append(",\"ingredients\":[");
                    for (int k = 0; k < r.requiredItem.Count; k++)
                    {
                        var need = r.requiredItem[k];
                        if (need == null || need.type == 0) continue;
                        if (k > 0) sb.Append(',');
                        int have = 0;
                        for (int s = 0; s < Player.inventory.Length; s++)
                            if (Player.inventory[s] != null && Player.inventory[s].type == need.type)
                                have += Player.inventory[s].stack;
                        sb.Append("{\"type\":").Append(need.type)
                          .Append(",\"name\":\"").Append(EscapeJson(Lang.GetItemNameValue(need.type))).Append('"')
                          .Append(",\"need\":").Append(need.stack)
                          .Append(",\"have\":").Append(have)
                          .Append('}');
                    }
                    sb.Append("]}");
                    cc++;
                }
            }
            catch { }
            sb.Append(']');

            // 附近树干
            sb.Append(",\"trees\":[");
            int tc = 0;
            int px = (int)(Player.Center.X / 16f);
            int py = (int)(Player.Center.Y / 16f);
            for (int dx = -32; dx <= 32 && tc < 40; dx++)
            {
                for (int dy = -24; dy <= 24 && tc < 40; dy++)
                {
                    int tx = px + dx, ty = py + dy;
                    if (tx < 0 || ty < 0 || tx >= Main.maxTilesX || ty >= Main.maxTilesY) continue;
                    var t = Main.tile[tx, ty];
                    if (t.HasTile && t.TileType == TileID.Trees)
                    {
                        if (tc > 0) sb.Append(',');
                        sb.Append("{\"x\":").Append(tx).Append(",\"y\":").Append(ty).Append('}');
                        tc++;
                    }
                }
            }
            sb.Append(']');

            // 敌对 NPC
            sb.Append(",\"npcs\":[");
            int count = 0;
            for (int i = 0; i < Main.npc.Length; i++)
            {
                var npc = Main.npc[i];
                if (!npc.CanBeChasedBy())
                    continue;
                if (npc.Distance(Player.Center) > 900f)
                    continue;
                if (count > 0) sb.Append(',');
                sb.Append("{\"i\":").Append(i)
                  .Append(",\"type\":").Append(npc.type)
                  .Append(",\"x\":").Append((int)npc.Center.X)
                  .Append(",\"y\":").Append((int)npc.Center.Y)
                  .Append(",\"hp\":").Append(npc.life)
                  .Append(",\"hpMax\":").Append(npc.lifeMax)
                  .Append(",\"fly\":").Append(npc.noGravity ? "true" : "false")
                  .Append('}');
                count++;
                if (count >= 20) break;
            }

            sb.Append("]}");
            BotBridge.Send(sb.ToString());
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
