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
    /// 逐帧氧气反射。Python 轮询来不及：呼吸不到 30% 时离归零只剩约 7 秒，之后 100 血约 6 秒淹死，游戏失焦还会暂停。
    ///   ok        头在水里、呼吸不到 30%、身上没鱼鳃 → surfacing
    ///   surfacing 边跳边挖：一下一下按跳往上蹿，同时把头顶两行里挡路的格子挖掉。
    ///             附近有现成的两格宽出水通道就先游过去；没有就原地往上挖。
    ///             水不会往上流：头顶挖开一两行就是空气，露头就能喘，用不着一路挖到"现成的空气"
    ///             （06:48 那次就是规划了一整条竖井、等呼吸归零才开挖，3.5 秒血从 98 掉到 38 还没挖穿）。
    ///             呼吸回满 → ok；血掉到一半 / 3 秒头没往上也没挖掉一格（现成通道先降级成原地挖）→ emergency
    ///   emergency 喝药 + 停掉 AiTerra 所有动作（Halt.All）+ 用魔镜，直到人被传走 → recalled
    ///   recalled  保持 3 秒再回 ok；Recalls 计数 +1，Python 据此知道人已经不在原地，手里的坐标全部作废
    /// 接管期间不看"Python 2 秒内发过指令"那道门，也盖过 BotPlayer 自己的移动/挖矿/放置。
    /// 本 mod 的 SetControls 排在 AiTerra 后面，同一帧里写的控制以这里为准。
    /// </summary>
    public static class Oxygen
    {
        public static string State = "ok";
        public static int Recalls;
        public static bool HeadWet;

        private const float TriggerBreath = 0.1f;    // 呼吸低于这个比例开始上浮(11-15 主播:10%,原来 30% 还按水深提前)
        private const float BailLife = 0.5f;         // 血掉到这个比例就不挖了，喝药回城（魔镜动画还要一秒半）
        private const int SearchRows = 40;           // 找现成通道时往上最多看几行
        private const int StallFrames = 60 * 3;      // 这么久头没往上、也没挖掉一格 = 卡住
        private const int RecalledShow = 60 * 3;

        private const int DigMaxSide = 4;            // 现成通道最远找到左右第几列
        private const int DigMaxUp = 15;             // 诊断里"挖出去"最多看几行

        // 没脚蹼游不起来，要垫方块往上走，实测一行 66 帧（约 9 点气）。水越深越要早动身，
        // 再留 5 秒给规划（实测最慢 165 帧）和路上的意外
        private const int BreathPerRow = 9;
        private const int BreathMargin = 70;
        private const int TbRescueFrames = 60 * 20;  // AiTerra 带人上岸最多等这么久

        private static int _col = -1;      // 现成通道的竖井左列；-1 = 原地往上挖
        private static float _wantX = -1;  // 身体中心要对准的 x（像素）
        private static int _frames;        // 当前状态持续了几帧
        private static int _lastProgress, _bestHead;
        private static Point _digging = new Point(-1, -1);   // 正在挖的那格，挖掉了算一次进展
        private static Vector2 _startPos;
        private static bool _tbRescue;     // 这次上浮交给了 AiTerra 的导航
        private static bool _slime;        // 这次骑史莱姆浮上去(有鞍就不交给导航)
        private static bool _weMounted;    // 史莱姆是这里骑上的,出水换满气就下来
        private static bool _reopenInv;    // 救援时关掉的背包（原来是开着的），救完开回去：直播要一直开着给观众看

        // 背包开着时鼠标停在背包上会让原版吞掉“使用”，挖头顶和用魔镜都会失灵，所以救援时得关
        private static void CloseInventory()
        {
            if (Main.playerInventory) _reopenInv = true;
            Main.playerInventory = false;
        }

        private static void ReopenInventory(Player p)
        {
            if (!_reopenInv || p.dead || Main.gameMenu || Main.mapFullscreen || p.talkNPC != -1 || p.sign != -1) return;
            _reopenInv = false;
            if (!Main.playerInventory) { Main.playerInventory = true; Log("[oxygen] 救援结束，背包开回去"); }
        }
        private static readonly int[] Mirrors =
            { ItemID.MagicMirror, ItemID.IceMirror, ItemID.CellPhone, ItemID.RecallPotion };

        public static bool Active => State == "surfacing" || State == "emergency";

        // PostUpdate：判状态
        public static void Sense(Player p)
        {
            HeadWet = Collision.DrownCollision(p.position, p.width, p.height, p.gravDir);
            _frames++;
            switch (State)
            {
                case "ok":
                    // 【气低于 10% 才接手,其余 90% 一律不管】(11-15 主播:原来按水深提前接入,深水里一下去就被拉上来,水下什么活都干不了)。
                    // 有史莱姆鞍:骑上去(漂在水上)+ 挖开头顶往上浮;没有就老办法(找现成通道/原地挖/交给导航)。
                    // 直通车挂在绳上自己管换气(20% 顺着绳爬出水),阈值本来就比这里高
                    if (HeadWet && !p.gills && !p.merman && p.breath < p.breathMax * TriggerBreath)
                    {
                        _slime = global::AiTerra.Nav.Game.NavSnapshot.HasSlimeSaddle(p);
                        Log("[oxygen] triggered" + (_slime ? ",骑史莱姆挖头顶往上浮" : ",没有史莱姆鞍,老办法") + "\n" + Map(p));
                        if (_slime || !PlanSurface(p)) StayAndDig(p);
                        Enter("surfacing", p);
                    }
                    break;
                case "surfacing":
                {
                    // 气满了:泡在水里骑着史莱姆的话不下(下了又沉),交给寻路骑着浮到岸(SlimeFloat 到岸会下)
                    if (!HeadWet && p.breath >= p.breathMax) { if (p.wet && p.mount.Active) _weMounted = false; Enter("ok", p); break; }
                    // 【史莱姆:出了水站稳才下】(11-16 晚联机测试:头一出水、气回到一半就下坐骑,深水里人又沉下去,寻路从水底垫柱搭桥)。
                    // 史莱姆浮在水面上不会再淹:出水站稳、或者气满了才算救完下坐骑;还泡在水里时寻路会骑着它浮到岸(NavRunner.FloatToShore)
                    if (_slime && !HeadWet && !p.wet && p.velocity.Y == 0f) { Log("[oxygen] 史莱姆上岸站稳,救完"); Enter("ok", p); break; }
                    int head = (int)(p.position.Y / 16f);
                    if (head < _bestHead) { _bestHead = head; _lastProgress = _frames; }
                    if (_digging.X >= 0 && !Solid(_digging.X, _digging.Y))
                    { _digging = new Point(-1, -1); _lastProgress = _frames; }
                    // 没魔镜时 emergency 什么也做不了，还会把正在上岸的导航停掉
                    bool tb = TbRescuing();
                    if (p.statLife < p.statLifeMax2 * BailLife && (!tb || HasMirror(p)))
                    {
                        Log("[oxygen] life low, bail\n" + Map(p));
                        Enter("emergency", p);
                        break;
                    }
                    if (!tb && HeadWet && _frames - _lastProgress > StallFrames)
                    {
                        if (_col >= 0)
                        {
                            Log("[oxygen] route stalled, dig up in place\n" + Map(p));
                            StayAndDig(p);
                            _lastProgress = _frames;
                        }
                        else
                        {
                            Log("[oxygen] dig-up stalled\n" + Map(p));
                            Enter("emergency", p);
                        }
                    }
                    break;
                }
                case "emergency":
                    // 被传走（或死了重生）都会让位置一下跳出去很远
                    if (Vector2.Distance(p.position, _startPos) > 30 * 16) { Recalls++; Enter("recalled", p); break; }
                    // 没魔镜也可能自己游出去了
                    if (!HeadWet && p.breath >= p.breathMax) { Enter("ok", p); break; }
                    if (_frames % 60 == 0) global::AiTerra.PotionLog.By("憋气保护(溺水时回血)", () => p.QuickHeal());   // 满血或药水冷却中时原版自己不喝
                    break;
                case "recalled":
                    if (_frames > RecalledShow) Enter("ok", p);
                    break;
            }
        }

        // 【提前上浮】(11-23 大师第一天 bug 6):挖矿任务(Harvest.AirCheck)按水深算出"再不走就出不了水",叫这里提前接手。
        // 和 10% 触发走同一套:有史莱姆鞍骑上浮(实测 1 秒多出水),没有就找现成通道/交给导航。主播定的"10% 才接手"只管它自己的触发,
        // 这里是任务自己要求的。接手时 Halt.All 照常停掉 AiTerra 的动作(Harvest 在 Breathe 里等着,不收工)。返回 false = 现在接不了
        public static bool SurfaceEarly(Player p, string why)
        {
            if (State != "ok" || p == null || p.dead || !p.active) return false;
            if (!Collision.DrownCollision(p.position, p.width, p.height, p.gravDir)) return false;
            _slime = global::AiTerra.Nav.Game.NavSnapshot.HasSlimeSaddle(p);
            Log("[oxygen] early(" + why + ")" + (_slime ? ",骑史莱姆挖头顶往上浮" : ",没有史莱姆鞍,老办法") + "\n" + Map(p));
            if (_slime || !PlanSurface(p)) StayAndDig(p);
            Enter("surfacing", p);
            return true;
        }

        // SetControls：接管就写控制并返回 true
        public static bool Apply(Player p)
        {
            if (!Active) { ReopenInventory(p); return false; }
            if (TbRescuing()) return false;
            p.controlLeft = p.controlRight = p.controlUp = p.controlDown = false;
            p.controlUseItem = p.controlUseTile = false;
            // 一下一下按跳：水里每次新按下都能再往上蹿一下，按住不放只算一次
            p.controlJump = _frames % 12 < 8;
            if (_wantX >= 0) Steer(p, _wantX, 4f);
            if (State == "emergency") { UseMirror(p); return true; }
            // 【史莱姆鞍浮水】(11-15 主播:骑上史莱姆能漂在水上,再挖开头顶就出水了):没骑上就隔 10 帧按一次上坐骑
            if (_slime && !p.mount.Active && _frames % 10 == 0 && p.mount.CanMount(MountID.Slime, p))
            {
                p.QuickMount();
                if (p.mount.Active) { _weMounted = true; Log("[oxygen] 骑上史莱姆"); }
            }
            // 边跳边挖：到了竖井正下方（原地模式本来就在）才挖头顶，游过去的路上不乱挖天花板
            if (HeadWet && Math.Abs(p.Center.X - _wantX) <= 8f) DigUp(p);
            return true;
        }

        // 头顶还有几行水，就要提前多少气动身
        private static float TriggerAt(Player p)
        {
            // 穿着脚蹼游得快，不用提前。按水深提前的话，深水里 6 秒就被拉上来，路线走不完，下潜和上浮一直循环
            if (p.accFlipper) return p.breathMax * TriggerBreath;
            int cc = (int)(p.Center.X / 16f), head = (int)(p.position.Y / 16f);
            int rows = 0;
            for (int y = head - 1; y >= head - SearchRows && !Solid(cc, y) && InWorld(cc, y) && Main.tile[cc, y].LiquidAmount > 0; y--)
                rows++;
            return Math.Max(p.breathMax * TriggerBreath, rows * BreathPerRow + BreathMargin);
        }

        // 背包 0..57 里有没有任何一种回家镜
        private static bool HasMirror(Player p) => Pockets.First(p, it => Array.IndexOf(Mirrors, it.type) >= 0) >= 0;

        // AiTerra 的导航在带人上岸，这时别写控制。人上了岸也别动，等气回满。
        // 导航半路失败、人还在水里，就退回这里自己的办法
        private static bool TbRescuing()
        {
            if (!_tbRescue) return false;
            if (!HeadWet) return true;
            if (_frames < TbRescueFrames && TbBool("RescueRunning")) return true;
            Log("[oxygen] terrablind rescue ended under water, taking back");
            _tbRescue = false;
            _lastProgress = _frames;
            return false;
        }

        private const float RopeYieldFloor = 0.1f;

        private static bool TbRopeManagesBreath()
        {
            try { return RopeDown.ManagesBreath(); }
            catch (Exception e) { Log($"[oxygen] RopeDown.ManagesBreath failed: {e.Message}"); return false; }
        }

        private static bool TbBool(string method)
        {
            try
            {
                return method switch
                {
                    "RescueRunning" => RecedingNav.RescueRunning(),
                    "RescueToAir" => RecedingNav.RescueToAir(),
                    _ => false,
                };
            }
            catch (Exception e) { Log($"[oxygen] {method} failed: {e.Message}"); return false; }
        }

        // 原地往上挖：身体中线对准最近的列边界，让人正好占两列，挖出来的两格宽竖井钻得进去
        private static void StayAndDig(Player p)
        {
            _col = -1;
            _wantX = (float)Math.Round(p.Center.X / 16f) * 16f;
            Log($"[oxygen] dig up in place at x={_wantX / 16f:0.#}");
        }

        // 头顶两行里挡路的第一格：先挖紧贴头顶那一行，同一行先挖离身体中线近的。挖不动的跳过（卡住了由 Stall 兜底）
        private static void DigUp(Player p)
        {
            int pick = BestPick(p, out int slot);
            if (pick <= 0) return;
            int left = (int)(p.position.X / 16f), right = (int)((p.position.X + p.width - 1) / 16f);
            int head = (int)(p.position.Y / 16f);
            int cc = (int)(p.Center.X / 16f);
            Point target = new Point(-1, -1);
            for (int y = head - 1; y >= head - 2 && target.X < 0; y--)
                foreach (int x in new[] { cc, cc - 1, cc + 1 })
                    if (x >= left && x <= right && Solid(x, y) && Mineable(x, y, pick))
                    { target = new Point(x, y); break; }
            if (target.X < 0) return;
            _digging = target;

            if (slot >= 10)   // selectedItem 只能落在热键栏：换到 8 号格（9 号格留给魔镜）
            {
                (p.inventory[8], p.inventory[slot]) = (p.inventory[slot], p.inventory[8]);
                slot = 8;
            }
            CloseInventory();
            if (p.itemAnimation == 0) p.selectedItem = slot;
            Main.SmartCursorWanted_Mouse = false;
            Main.mouseX = (int)(target.X * 16f + 8f - Main.screenPosition.X);
            Main.mouseY = (int)(target.Y * 16f + 8f - Main.screenPosition.Y);
            // 镐是自动连挥的，按住即可。delayUseItem 被 UI 置过一次就会在按住期间自锁，先清掉
            p.delayUseItem = false;
            p.controlUseItem = true;
        }

        private static void Steer(Player p, float wantX, float tol)
        {
            if (p.Center.X < wantX - tol) p.controlRight = true;
            else if (p.Center.X > wantX + tol) p.controlLeft = true;
        }

        // ── 自己挖一条出水的路 ──────────────────────────────────────────────

        // 出水路线只有这一份规划，上浮和挖掘共用（以前上浮只看一列：人 20px 宽占两列，一格宽的缝看着通、游不进去）。
        // 竖井两列 (c, c+1)，开在身体左右 DigMaxSide 列以内：先横着从身体走到竖井（身体那三行），
        // 再沿竖井往上，直到同一行两格都是没液体的空格（= 能露头喘气）。
        //   mode 0 只要现成通道：路上一格实心都不许有 → 直接游
        //   mode 1 允许挖：实心块记进要挖的格，挖不动的一票否决；不要零挖的路线（现成通道刚才已经游过了，没游出去）
        // 挖的格数最少的胜出，同样多就挑离身体近的。why 写清楚每类候选为什么被否，给日志和诊断用
        private static bool PlanRoute(Player p, int mode, List<Point> cells, out int shaftCol, out string why)
        {
            shaftCol = -1;
            cells?.Clear();
            int pick = mode == 1 ? BestPick(p, out _) : 0;
            if (mode == 1 && pick <= 0) { why = "no_pickaxe"; return false; }
            int left = (int)(p.position.X / 16f), right = (int)((p.position.X + p.width - 1) / 16f);
            int head = (int)(p.position.Y / 16f), feet = (int)((p.position.Y + p.height - 1) / 16f);
            int maxUp = mode == 0 ? SearchRows : DigMaxUp;
            int nBlocked = 0, nHard = 0, nDeep = 0, nZero = 0;
            List<Point> best = null;
            int bestCost = int.MaxValue;
            for (int off = -DigMaxSide; off <= DigMaxSide; off++)
            {
                int c = left + off;
                var path = new List<Point>();
                int fail = 0;   // 1 = 有实心但不许挖, 2 = 挖不动/出界
                void Take(int x, int y)
                {
                    if (fail != 0) return;
                    if (!InWorld(x, y)) { fail = 2; return; }
                    if (!Solid(x, y)) return;
                    if (mode == 0) { fail = 1; return; }
                    if (!Mineable(x, y, pick)) { fail = 2; return; }
                    path.Add(new Point(x, y));
                }
                // 横向：从身体往竖井那边一列一列，近的先
                if (c + 1 > right)
                    for (int x = right + 1; x <= c + 1; x++)
                        for (int y = head; y <= feet; y++) Take(x, y);
                else if (c < left)
                    for (int x = left - 1; x >= c; x--)
                        for (int y = head; y <= feet; y++) Take(x, y);
                // 竖向：两列一起往上
                bool reached = false;
                for (int y = head; y >= head - maxUp && fail == 0 && !reached; y--)
                {
                    if (y < head) { Take(c, y); Take(c + 1, y); }
                    if (fail != 0) break;
                    reached = !Solid(c, y) && !Solid(c + 1, y)
                              && Main.tile[c, y].LiquidAmount == 0 && Main.tile[c + 1, y].LiquidAmount == 0
                              && y < head;   // 头那一行本身不算，得往上至少一行
                }
                if (fail == 1) { nBlocked++; continue; }
                if (fail == 2) { nHard++; continue; }
                if (!reached) { nDeep++; continue; }
                if (mode == 1 && path.Count == 0) { nZero++; continue; }
                int cost = path.Count * 10 + Math.Abs(off);
                if (cost < bestCost) { bestCost = cost; best = path; shaftCol = c; }
            }
            string counts = $"blocked={nBlocked} unmineable={nHard} too_deep={nDeep}" + (mode == 1 ? $" zero_dig={nZero}" : "");
            if (best == null) { why = $"none ({counts})"; return false; }
            cells?.AddRange(best);
            why = $"shaft={shaftCol},{shaftCol + 1} dig={best.Count} ({counts})";
            return true;
        }

        private static bool PlanSurface(Player p)
        {
            bool ok = PlanRoute(p, 0, null, out int c, out string why);
            Log($"[oxygen] plan surface: {why}");
            if (ok) { _col = c; _wantX = (c + 1) * 16f; }   // 两格宽竖井的中线
            return ok;
        }

        // 镐力最高的镐:返回镐力,slot 给格号(一样高取格号小的);没镐 = 0 / -1
        private static int BestPick(Player p, out int slot)
        {
            (slot, int power) = Pockets.Strongest(p, it => it.pick);
            return power;
        }

        // 这里的世界边界含最外一圈(跟 Predicates.InBounds 不同),别换
        private static bool InWorld(int x, int y) => (uint)x < (uint)Main.maxTilesX && (uint)y < (uint)Main.maxTilesY;

        // 挡人的实心块:平台不算
        private static bool Solid(int x, int y)
        {
            if (!InWorld(x, y) || !Main.tile[x, y].HasTile) return false;
            ushort kind = Main.tile[x, y].TileType;
            return Main.tileSolid[kind] && !Main.tileSolidTop[kind];
        }

        // "这把镐挖不挖得动"用 DigTable 那份（按原版公式算镐力门槛）；出异常才退回 CanKillTile
        private static bool Mineable(int x, int y, int pick)
        {
            try { return DigTable.MineableWith(x, y, pick); }
            catch { }
            return WorldGen.CanKillTile(x, y);
        }

        private static void Enter(string s, Player p)
        {
            Log($"[oxygen] {State} -> {s} breath={p.breath}/{p.breathMax} life={p.statLife}"
                + $" body=({(int)(p.position.X / 16f)},{(int)(p.position.Y / 16f)}) col={_col} wantX={_wantX / 16f:0.#}");
            if (s == "emergency") Log("[oxygen] emergency map\n" + Map(p));
            State = s;
            _frames = 0;
            if (s == "ok")
            {
                _col = -1; _wantX = -1; _tbRescue = false; _slime = false;
                if (_weMounted && p.mount.Active && p.mount.Type == MountID.Slime) { p.QuickMount(); Log("[oxygen] 换满气,下史莱姆"); }
                _weMounted = false;
            }
            if (s == "surfacing")
            {
                _bestHead = (int)(p.position.Y / 16f);
                _lastProgress = 0;
                _digging = new Point(-1, -1);
                HaltAiTerra();   // 它的动作会抢光标、使用键和移动键
                // 怎么上去交给它的导航：会垫方块、会绕路。这里的跳只在脚够得到水面时才有用。
                // 穿着脚蹼连按跳就能游上去，比导航垫方块快得多
                _tbRescue = !_slime && !p.accFlipper && TbBool("RescueToAir");
                Log($"[oxygen] terrablind rescue={_tbRescue}");
            }
            if (s == "emergency")
            {
                _tbRescue = false;
                _startPos = p.position;
                global::AiTerra.PotionLog.By("憋气保护(快淹死紧急回血)", () => p.QuickHeal());
                HaltAiTerra();
            }
        }

        private static void UseMirror(Player p)
        {
            int slot = -1;
            for (int i = 0; i < 58 && i < p.inventory.Length && slot < 0; i++)
                if (p.inventory[i] != null && !p.inventory[i].IsAir && Array.IndexOf(Mirrors, p.inventory[i].type) >= 0)
                    slot = i;
            if (slot < 0) return;
            if (slot >= 10)   // selectedItem 只能落在热键栏：换到 9 号格
            {
                (p.inventory[9], p.inventory[slot]) = (p.inventory[slot], p.inventory[9]);
                slot = 9;
            }
            CloseInventory();
            if (p.itemAnimation == 0) p.selectedItem = slot;
            // 只在手空着的帧按一下、隔帧松开：一直按住会让 delayUseItem 自锁，魔镜永远用不出来
            p.controlUseItem = p.itemAnimation == 0 && p.itemTime == 0 && _frames % 2 == 0;
        }

        // ── 诊断 ────────────────────────────────────────────────────────────

        public static string LastDiag = "";

        private static void Log(string msg) => ModContent.GetInstance<global::AiTerra.AiTerra>().Logger.Info(msg);

        // 玩家周围的格子图：@ 身体  # 实心  = 平台  ~ 水(≥半格)  - 薄水  . 空气。第一行标列号
        private static string Map(Player p)
        {
            int left = (int)(p.position.X / 16f), right = (int)((p.position.X + p.width - 1) / 16f);
            int head = (int)(p.position.Y / 16f), feet = (int)((p.position.Y + p.height - 1) / 16f);
            int x0 = left - DigMaxSide - 2, x1 = right + DigMaxSide + 2, y0 = head - DigMaxUp - 1, y1 = feet + 2;
            var sb = new StringBuilder();
            sb.Append($"cols {x0}..{x1}, rows {y0}..{y1}, body x={left}..{right} y={head}..{feet}\n");
            for (int y = y0; y <= y1; y++)
            {
                sb.Append(y.ToString().PadLeft(5)).Append(' ');
                for (int x = x0; x <= x1; x++)
                {
                    char ch;
                    if (!InWorld(x, y)) ch = ' ';
                    else if (x >= left && x <= right && y >= head && y <= feet) ch = '@';
                    else if (Solid(x, y)) ch = '#';
                    else if (Main.tile[x, y].HasTile && Main.tileSolidTop[Main.tile[x, y].TileType]) ch = '=';
                    else if (Main.tile[x, y].LiquidAmount >= 128) ch = '~';
                    else if (Main.tile[x, y].LiquidAmount > 0) ch = '-';
                    else ch = '.';
                    sb.Append(ch);
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }

        // TCP {"cmd":"oxygen_diag"}：不改状态，只把两种规划的结论和格子图写进日志和 state.oxygenDiag
        public static void Diagnose(Player p)
        {
            HeadWet = Collision.DrownCollision(p.position, p.width, p.height, p.gravDir);
            PlanRoute(p, 0, null, out _, out string surf);
            var tmp = new List<Point>();
            PlanRoute(p, 1, tmp, out _, out string dig);
            LastDiag = $"state={State} headWet={HeadWet} breath={p.breath}/{p.breathMax} pick={BestPick(p, out _)}\n"
                       + $"surface: {surf}\ndig: {dig}\n" + Map(p);
            Log("[oxygen] diag\n" + LastDiag);
        }

        // 停掉 AiTerra 正在跑的一切（寻路/pillar/item_use/盖房…），不然它下一帧接着抢手
        private static void HaltAiTerra()
        {
            try { Halt.All(); }
            catch (Exception e) { ModContent.GetInstance<global::AiTerra.AiTerra>().Logger.Warn("[oxygen] Halt.All failed: " + e.Message); }
        }
    }
}
