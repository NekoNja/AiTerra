using System;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
    // Same gameplay entry points as NPC chat, without synthetic mouse clicks.
    public static class NpcInteraction
    {
        static int RescueTarget(int type) => type switch
        {
            NPCID.BoundWizard => NPCID.Wizard,
            NPCID.BoundMechanic => NPCID.Mechanic,
            NPCID.BoundGoblin => NPCID.GoblinTinkerer,
            // 海边睡着的渔夫、蛛网里的发型师、被绑的高尔夫球手:原版也是点一下对话就醒/解救
            NPCID.SleepingAngler => NPCID.Angler,
            NPCID.WebbedStylist => NPCID.Stylist,
            NPCID.GolferRescue => NPCID.Golfer,
            NPCID.BartenderUnconscious => NPCID.DD2Bartender,   // 昏迷的酒馆老板(11-12 补)
            _ => -1
        };
        public static bool HasShop(NPC npc) => NPCShopDatabase.TryGetNPCShop(NPCShopDatabase.GetShopName(npc.type, "Shop"), out _);
        static bool CanTalk(NPC npc) => npc != null && npc.active
            && (NPCLoader.CanChat(npc) ?? (npc.townNPC || npc.type == NPCID.OldMan || RescueTarget(npc.type) >= 0));

        // 【npc_id 给错了也找得到人】(11-19 联机第五天 鱼 bug 8:/npc_talk 对酒馆老板永远 npc_unavailable)。
        // npc_unavailable 只在"按 npc_id 取到的那一格不是能对话的 NPC"时出(离得远是 out_of_reach),以前不带任何细节。
        // 酒馆老板的类型号 550 ≥ 200(Main.npc 只有 200 格),把类型号当 npc_id 传(/state 的 town_npcs 里 who 和 type 挨着)
        // 就一定是 null → npc_unavailable,怎么重试都一样。现在:
        //   - npc_id 那一格能对话就用它;否则把 npc_id 当类型号再找一次最近的那种 NPC(找到了在回包 note 里说明)
        //   - 也认 name(GivenName / 职业名 / 全名,如"酒馆老板")
        //   - 还是找不到:回包 detail 带上给的参数、那一格是什么、附近能对话的 NPC 列表(npc_id/type/名字/坐标/距离)
        static string _lastAsk = "", _lastNote = "";
        public static NPC Select(int? who, int? type, bool shopOnly = false, string name = null, bool checkAmbiguous = true)
        {
            _lastAsk = $"npc_id={(who.HasValue ? who.ToString() : "-")} npc_type={(type.HasValue ? type.ToString() : "-")} name={(string.IsNullOrEmpty(name) ? "-" : name)}";
            _lastNote = "";
            var p = Main.LocalPlayer;
            if (who.HasValue)
            {
                var direct = (uint)who.Value < Main.maxNPCs ? Main.npc[who.Value] : null;
                // 12-02 鱼11:who=22 想找向导(类型 22),却先当实例号点到 Main.npc[22](别的 NPC,在地狱)→ out_of_reach。
                // 实例号那格能对话、同时世界里另有类型号 = who 的 NPC:有歧义。实例号那个不在对话距离、类型号那个在 → 取类型号那个;
                // 不管取哪个,回包 note 都写清两种理解和怎么指定(type / npc_id)
                if (CanTalk(direct) && p != null && checkAmbiguous && !type.HasValue && direct.type != who.Value)
                {
                    var alt = Nearest(p, n => n.type == who.Value, shopOnly);
                    if (alt != null)
                    {
                        bool dIn = BotShop.InTalkRange(p, direct), aIn = BotShop.InTalkRange(p, alt);
                        var pick = !dIn && aIn ? alt : direct;
                        _lastNote = $"who/npc_id={who} 有歧义:当实例号是 {direct.FullName}(npc_id={direct.whoAmI},类型 {direct.type}),当类型号是 {alt.FullName}(npc_id={alt.whoAmI})。"
                            + $"这次{(pick == direct ? "按实例号" : "按类型号(实例号那个不在对话距离内,这个在)")}选了 {pick.FullName};"
                            + $"要找类型用 {{\"type\":{who}}},要指定那一个用 {{\"npc_id\":{pick.whoAmI}}},也可以给 name";
                        DiagLog.Write("[npc] " + _lastNote);
                        return pick;
                    }
                }
                if (CanTalk(direct) || p == null) return direct;
                var byType = Nearest(p, n => n.type == who.Value && (!type.HasValue || n.type == type), shopOnly);
                if (byType != null)
                {
                    _lastNote = $"npc_id={who} 那一格不是能对话的 NPC,按类型号 {who} 找到了 {byType.FullName}(npc_id={byType.whoAmI});下次直接传 npc_id={byType.whoAmI}";
                    DiagLog.Write("[npc] " + _lastNote);
                    return byType;
                }
                return direct;
            }
            if (p == null) return null;
            if (!string.IsNullOrWhiteSpace(name))
            {
                string q = name.Trim();
                return Nearest(p, n => (!type.HasValue || n.type == type) && NameMatches(n, q), shopOnly);
            }
            return Nearest(p, n => !type.HasValue || n.type == type, shopOnly);
        }

        static NPC Nearest(Player p, Func<NPC, bool> ok, bool shopOnly) =>
            Main.npc.Take(Main.maxNPCs).Where(n => CanTalk(n) && ok(n) && (!shopOnly || HasShop(n)))
                .OrderBy(n => Microsoft.Xna.Framework.Vector2.DistanceSquared(p.Center, n.Center)).FirstOrDefault();

        static bool NameMatches(NPC n, string q)
        {
            static bool Has(string s, string q) => !string.IsNullOrEmpty(s) && (s.Equals(q, StringComparison.OrdinalIgnoreCase) || s.Contains(q, StringComparison.OrdinalIgnoreCase));
            return Has(n.GivenName, q) || Has(Lang.GetNPCNameValue(n.type), q) || Has(n.FullName, q) || Has(n.TypeName, q);
        }

        // 失败时给调用方看的:给了什么、那一格是什么、附近能对话的 NPC(近的在前,最多 12 个)
        static object FailDetail(NPC npc)
        {
            var p = Main.LocalPlayer;
            object slot = npc == null ? null : new { npc_id = npc.whoAmI, active = npc.active, type = npc.type, name = npc.active ? npc.FullName : "", x = (int)(npc.Center.X / 16), y = (int)(npc.Center.Y / 16) };
            var near = p == null ? new List<object>() : Main.npc.Take(Main.maxNPCs).Where(CanTalk)
                .OrderBy(n => Microsoft.Xna.Framework.Vector2.DistanceSquared(p.Center, n.Center)).Take(12)
                .Select(n => (object)new { npc_id = n.whoAmI, type = n.type, name = n.FullName, x = (int)(n.Center.X / 16), y = (int)(n.Center.Y / 16), dist = (int)(Microsoft.Xna.Framework.Vector2.Distance(p.Center, n.Center) / 16) }).ToList();
            return new { asked = _lastAsk, slot, hint = "npc_id 是 Main.npc 的实例编号(/state town_npcs 的 who),不是类型号;也可以传 npc_type(如酒馆老板 550)或 name(如\"酒馆老板\")", talkable = near };
        }

        static string Check(NPC npc)
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null || !p.active || p.dead) return "no_player";
            if (!CanTalk(npc)) return "npc_unavailable";
            return BotShop.InTalkRange(p, npc) ? null : "out_of_reach";
        }

        // 原版开对话那几步(Talk 和酒馆老板"帮助"共用)
        static void OpenTalk(Player p, NPC npc)
        {
            Main.CancelHairWindow();
            Main.InGuideCraftMenu = Main.InReforgeMenu = false;
            Main.SetNPCShopIndex(0);
            p.chest = -1; p.sign = -1; p.tileEntityAnchor.Clear();
            p.SetTalkNPC(npc.whoAmI);
            if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncTalkNPC, number:p.whoAmI);
            InventoryUi.Close();
            Main.npcChatCornerItem = 0;
            Main.npcChatText = npc.GetChat();
        }

        public static (int Status, string Body) Talk(NPC npc, bool shop = false)
        {
            string why = Check(npc);
            if (why == "npc_unavailable") return Day2Http.Fail(why, 409, FailDetail(npc));
            if (why != null) return Day2Http.Fail(why, 409, npc == null ? null : new { npc_id = npc.whoAmI, npc_type = npc.type, name = npc.FullName, x = (int)(npc.Center.X / 16), y = (int)(npc.Center.Y / 16),
                    dist = Main.LocalPlayer == null ? -1 : (int)(Microsoft.Xna.Framework.Vector2.Distance(Main.LocalPlayer.Center, npc.Center) / 16),
                    hint = why == "out_of_reach" ? "离 NPC 太远:先走到它身边(/nav_recede {\"gx\":它的 x,\"gy\":它的 y,\"reach\":true})再发;NPC 会走动,走到后再看一眼 /state town_npcs" : null, note = _lastNote.Length > 0 ? _lastNote : null });
            var p = Main.LocalPlayer;
            if (!Main.mouseItem.IsAir && BotShop.Settle().Remaining > 0) return Day2Http.Fail("cursor_occupied", 409);
            if (shop)
            {
                if (RescueTarget(npc.type) >= 0) return Day2Http.Fail("rescue_required",409,new { npc_id=npc.whoAmI, note="POST /npc_talk first; retry the shop once rescue_pending is false" });
                bool opened = BotShop.Open(npc.whoAmI);
                HttpServerSystem.ShopLast = opened ? "opened" : "open_failed:" + BotShop.Why;
                return opened ? Day2Http.Ok(new { ok = true, accepted = true, npc_id = npc.whoAmI, name = npc.FullName, shop = ShopState() })
                    : Day2Http.Fail("shop_open_failed", 409, BotShop.Why);
            }
            _lifeAtTalk = p.statLife; _lifeAtTalkNpc = npc.whoAmI;
            OpenTalk(p, npc);
            return Day2Http.Ok(State(npc));
        }

        static object State(NPC npc)
        {
            var options = new List<object>();
            if (HasShop(npc)) options.Add(new { id = "shop", label = "商店", enabled = true });
            // 酒馆老板第二个按钮"帮助"(11-19 联机第五天 克 bug 3:以前只有 shop/close,原版第一次点送的 10 枚护卫奖章领不了)
            if (npc.type == NPCID.DD2Bartender)
            {
                bool pending = Main.LocalPlayer != null && Main.LocalPlayer.bartenderQuestLog == 0;
                options.Add(new { id = "help", label = "帮助", enabled = true, gift_pending = pending,
                    note = pending ? "这个角色第一次点送 10 枚护卫奖章(原版)" : "这个角色已经领过 10 枚奖章了(原版每个角色只送一次),再点只是听撒旦军队提示" });
            }
            if (npc.type == NPCID.OldMan) options.Add(new { id = "curse", label = "诅咒", enabled = !Main.dayTime && !NPC.AnyNPCs(NPCID.SkeletronHead) });
            if (npc.type == NPCID.Nurse) options.Add(new { id = "heal", label = "治疗", enabled = true });
            if (npc.type == NPCID.GoblinTinkerer) options.Add(new { id = "reforge", label = "重铸", enabled = true });
            if (npc.ModNPC != null)
            {
                string first = "", second = "";
                NPCLoader.SetChatButtons(ref first, ref second);
                if (first.Length > 0) options.Add(new { id = "button1", label = first, enabled = true });
                if (second.Length > 0) options.Add(new { id = "button2", label = second, enabled = true });
            }
            options.Add(new { id = "close", label = "关闭", enabled = true });
            int rescueType=RescueTarget(npc.type);
            bool? rescued=npc.type switch { NPCID.Wizard=>NPC.savedWizard,NPCID.Mechanic=>NPC.savedMech,NPCID.GoblinTinkerer=>NPC.savedGoblin,_=>(bool?)null };
            return new { ok = true, npc_id = npc.whoAmI, npc_type = npc.type, name = npc.FullName,
                rescue_pending=rescueType>=0, rescue_target_type=rescueType>=0?(int?)rescueType:null, rescued,
                x = (int)(npc.Center.X / 16), y = (int)(npc.Center.Y / 16), text = Main.npcChatText, options,
                note = _lastNote.Length > 0 ? _lastNote : null };
        }

        public static (int Status, string Body) Choose(NPC npc, string action, bool quote, int? maxPrice)
        {
            string why = Check(npc);
            if (why == "npc_unavailable") return Day2Http.Fail(why, 409, FailDetail(npc));
            if (why != null) return Day2Http.Fail(why, 409);
            var p = Main.LocalPlayer;
            if (p.talkNPC != npc.whoAmI) return Day2Http.Fail("talk_not_open", 409);
            if (action == "close")
                return BotShop.TryClose(out var settled) ? Day2Http.Ok(new { ok = true, closed = true }) : Day2Http.Fail("cursor_occupied", 409, settled);
            if (action == "shop") return Talk(npc, true);
            // 第二个按钮:哥布林"重铸"、模组 NPC 的 button2、酒馆老板"帮助"
            bool first = action is not ("reforge" or "button2" or "help");
            if (!NPCLoader.PreChatButtonClicked(first)) return Day2Http.Fail("npc_hook_rejected", 409);
            if (action == "help" && npc.type == NPCID.DD2Bartender)
            {
                var r = BartenderHelp(npc, openTalk: false);
                if (r.Why.Length > 0) return Day2Http.Fail(r.Why, 409);
                return Day2Http.Ok(new { ok = true, accepted = true, action, gift_given = r.Gave, medals_before = r.Before, medals_after = r.After, text = r.Text,
                    note = r.Gave ? (r.After - r.Before >= 10 ? "第一次点帮助:原版送了 10 枚护卫奖章,已进背包" : "原版送了 10 枚护卫奖章,背包放不下的掉在脚下了,用 /loot_go {\"items\":[3817]} 捡")
                        : "这个角色以前领过了(原版每个角色只送一次,bartenderQuestLog≠0),这次只是提示文字" });
            }
            if (action == "curse" && npc.type == NPCID.OldMan)
            {
                if (Main.dayTime) return Day2Http.Fail("night_required", 409);
                if (NPC.AnyNPCs(NPCID.SkeletronHead)) return Day2Http.Fail("boss_already_present", 409);
                // 【诊断】(11-15 主播:"骷髅王没有正确召唤"。11-14 第二场选了诅咒 130 秒后才出,中间重选几次,对话那段没留日志)
                int olds = 0; for (int oi = 0; oi < Main.maxNPCs; oi++) if (Main.npc[oi].active && Main.npc[oi].type == NPCID.OldMan) olds++;
                DiagLog.Write($"[curse] 对老人 #{npc.whoAmI} ({(int)(npc.Center.X / 16)},{(int)(npc.Center.Y / 16)}) 选诅咒 夜里={!Main.dayTime} 老人数={olds} 已有骷髅王={NPC.AnyNPCs(NPCID.SkeletronHead)} 联机={Main.netMode == NetmodeID.MultiplayerClient} 我=#{p.whoAmI}");
                if (Main.netMode == NetmodeID.SinglePlayer) NPC.SpawnSkeletron(p.whoAmI);
                // 【原版发的是 51 号(MiscDataSync),不是 SpecialFX(112)】(11-15 查 Main.GUIChatDrawInner IL:
                // 联机点诅咒 = SendData(51, -1, -1, null, myPlayer, 1f),服务器收到 51 号第二个字节是 1 才 SpawnSkeletron。
                // 以前发 112 号,服务器从来不召唤,11-14 直播"诅咒要试好几次"就是这个)
                else NetMessage.SendData(MessageID.MiscDataSync, number: p.whoAmI, number2: 1f);
                SummonTp.Arm("老人那选诅咒");
                CurseWatch.Start();
                Main.npcChatText = "";
                NPCLoader.OnChatButtonClicked(true);
                // 联机里骷髅王是服务器生成的,这一刻客户端还看不到:boss_present 一定是 false。
                // 11-14 直播以为没成又选了 2~4 次。说清楚:等 1~2 秒看 boss 事件,别马上重选
                bool mp = Main.netMode != NetmodeID.SinglePlayer;
                return Day2Http.Ok(new { ok = true, accepted = true, action, boss_present = NPC.AnyNPCs(NPCID.SkeletronHead),
                    note = mp ? "联机:已请求服务器召唤,骷髅王一两秒后才出现,这里的 boss_present 还看不到;等 2 秒看 /state 或 boss 事件,别马上重选" : "" });
            }
            if (action == "reforge" && npc.type == NPCID.GoblinTinkerer)
            {
                InventoryUi.Open(); Main.InReforgeMenu = true; Main.npcChatText = "";
                NPCLoader.OnChatButtonClicked(false);
                return Day2Http.Ok(new { ok = true, action, note = "POST /npc_reforge {slot,quote:true} to inspect price, then {slot,max_price} for one roll" });
            }
            if (action == "heal" && npc.type == NPCID.Nurse) return Heal(npc, quote, maxPrice);
            if (npc.ModNPC != null && action is "button1" or "button2")
            { NPCLoader.OnChatButtonClicked(first); return Day2Http.Ok(State(npc)); }
            return Day2Http.Fail("option_unavailable", 400);
        }

        public static (int Status, string Body) Reforge(NPC npc, int slot, bool quote, int? maxPrice)
        {
            string why = Check(npc);
            var p = Main.LocalPlayer;
            if (why != null) return Day2Http.Fail(why, 409);
            if (npc.type != NPCID.GoblinTinkerer || p.talkNPC != npc.whoAmI) return Day2Http.Fail("tinkerer_dialog_required", 409);
            if (slot < 0 || slot >= 58) return Day2Http.Fail("slot_out_of_range", 400);
            var item = p.inventory[slot];
            if (!CanReforge(item)) return Day2Http.Fail("not_reforgeable", 409);
            int price = ReforgePrice(p, item);
            if (price < 0) return Day2Http.Fail("invalid_price", 409);
            if (quote) return Day2Http.Ok(new { ok = true, quote = true, slot, item_id = item.type, name = item.Name, price });
            if (maxPrice.HasValue && price > maxPrice) return Day2Http.Fail("price_limit", 409, new { price });
            if (!p.CanAfford(price) || !p.BuyItem(price)) return Day2Http.Fail("insufficient_funds", 409, new { price });
            int before = item.prefix;
            ApplyReforge(item);
            // 头顶显示(11-18 主播:"重铸 轻快的 克苏鲁之盾")
            item.position = p.Center - item.Size / 2f;   // 原版冒字前也这么放,不然飘在地图左上角
            PopupText.NewText(PopupTextContext.ItemReforge, item, item.stack, true);   // 原版重铸特效
            ActionTags.ReforgePopup(item);
            ActionTags.Lines("reforge", "重铸花了 " + ActionTags.Coins(price) + "," + ActionTags.Left(p));
            if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: slot);
            // 4.2(11-05 直播):name 不带前缀,脚本认不出"虚幻"。加 prefix_name(前缀本身)和 full_name(带前缀的全名)
            return Day2Http.Ok(new { ok = true, slot, item_id = item.type, paid = price, old_prefix = before, prefix = item.prefix, prefix_name = ReforgeJob.PrefixName(item.prefix), name = item.Name, full_name = item.AffixName(), changed = before != item.prefix });
        }

        // 【酒馆老板"帮助"按钮】(11-19 联机第五天 克 bug 3 + 鱼 bug 8)。照原版 Main.GUIChatDrawInner 第二个按钮(npcChatFocus3,IL 核对):
        //   NPCLoader.PreChatButtonClicked(false) → NPCLoader.OnChatButtonClicked(false) → PlaySound(12) → Main.HelpText()
        //   → Main.npcChatText = Lang.BartenderHelpText(talkNPC)
        // Lang.BartenderHelpText(IL):本地玩家 bartenderQuestLog == 0 时 +1,new Item(3817) 叠 10,走 player.GetItem(NPCEntityToPlayerInventorySettings)
        //   直接进背包;放不下的 Item.NewItem 掉在脚下,联机再发 21 号包同步那件掉落物。之后返回 "BartenderSpecialText.FirstHelp"。
        //   原版就是客户端自己给的(背包在 Terraria 里由客户端做主,之后照常走背包同步),这里调的就是原版这一个函数,不自己造物品。
        //   Main.HelpText() 是向导的提示,只改 npcChatText(马上被覆盖)和向导提示序号,不调。
        // openTalk:没开着跟他的对话就先按原版开(原版钩子按 Main.LocalPlayer.TalkNPC 找 NPC,没开对话是 null);
        //   开了就调一次 PreChatButtonClicked(/npc_choose 那条路在外面已经调过,传 false)
        public static (bool Gave, int Before, int After, string Text, string Why) BartenderHelp(NPC npc, bool openTalk)
        {
            var p = Main.LocalPlayer;
            if (p == null || !p.active || p.dead) return (false, 0, 0, "", "no_player");
            if (npc == null || !npc.active || npc.type != NPCID.DD2Bartender) return (false, 0, 0, "", "not_bartender");
            if (openTalk)
            {
                if (!BotShop.InTalkRange(p, npc)) return (false, 0, 0, "", "out_of_reach");
                if (p.talkNPC != npc.whoAmI) OpenTalk(p, npc);
                if (!NPCLoader.PreChatButtonClicked(false)) return (false, 0, 0, "", "npc_hook_rejected");
            }
            int before = Dd2.Count(p, Dd2.Medal);
            bool pending = p.bartenderQuestLog == 0;
            NPCLoader.OnChatButtonClicked(false);
            Terraria.Audio.SoundEngine.PlaySound(SoundID.MenuTick);
            Main.npcChatText = Lang.BartenderHelpText(npc);
            int after = Dd2.Count(p, Dd2.Medal);
            bool gave = pending && p.bartenderQuestLog != 0;
            DiagLog.Write($"[npc] 酒馆老板 #{npc.whoAmI} 点帮助:{(gave ? "原版送奖章" : "以前领过了")},奖章 {before} → {after}");
            return (gave, before, after, Main.npcChatText, "");
        }

        public static bool CanReforge(Item item) => item != null && !item.IsAir && item.CanHavePrefixes() && ItemLoader.CanReforge(item);

        // 原版重铸价（铜币）：物品价值，按哥布林的折扣和 NPC 心情调，再除以 3。/npc_reforge 和 ReforgeJob 共用
        public static int ReforgePrice(Player p, Item item)
        {
            int price = (int)Math.Min(int.MaxValue, (long)item.value * item.stack);
            bool discount = true;
            if (ItemLoader.ReforgePrice(item, ref price, ref discount))
            {
                if (discount && p.discountAvailable) price = (int)(price * 0.8);
                price = (int)(price * p.currentShoppingSettings.PriceAdjustment) / 3;
            }
            return price;
        }

        // 原版重铸那一下：前后钩子 + 清前缀 + 随机一个
        public static void ApplyReforge(Item item)
        {
            ItemLoader.PreReforge(item);
            item.ResetPrefix(); item.Prefix(-2);
            ItemLoader.PostReforge(item);
        }

        static int _lifeAtTalk, _lifeAtTalkNpc = -1;
        static (int Status, string Body) Heal(NPC npc, bool quote, int? maxPrice)
        {
            var p = Main.LocalPlayer;
            // 一进来就记血量:模组(「更好的体验」)在 ModifyNurseHeal 里就可能已经加满了,原来在扣钱后才记,healed 一直是 0(11-18 联机第四天)
            // 对话一打开血就可能满了(实测 11-18:开对话到选治疗之间血 200→400、paid 0),所以取开对话前的血
            int before = p.talkNPC == npc.whoAmI && _lifeAtTalkNpc == npc.whoAmI ? Math.Min(p.statLife, _lifeAtTalk) : p.statLife;
            int health = Math.Max(0, p.statLifeMax2 - p.statLife), basePrice = health;
            bool removable(int i) => Main.debuff[p.buffType[i]] && p.buffTime[i] > 60 && !BuffID.Sets.NurseCannotRemoveDebuff[p.buffType[i]];
            for (int i = 0; i < p.buffType.Length; i++) if (removable(i)) basePrice += 100;
            int scale = NPC.downedGolemBoss ? 200 : NPC.downedPlantBoss ? 150 : NPC.downedMechBossAny ? 100
                : Main.hardMode ? 60 : NPC.downedBoss3 || NPC.downedQueenBee ? 25 : NPC.downedBoss2 ? 10 : NPC.downedBoss1 ? 3 : 1;
            int price = (int)Math.Min(int.MaxValue, basePrice * (double)scale * (Main.expertMode ? 2 : 1) * p.currentShoppingSettings.PriceAdjustment);
            bool removeDebuffs = true; string reason = "nurse_refused";
            if (!PlayerLoader.ModifyNurseHeal(p, npc, ref health, ref removeDebuffs, ref reason)) return Day2Http.Fail("heal_rejected", 409, reason);
            PlayerLoader.ModifyNursePrice(p, npc, health, removeDebuffs, ref price);
            if (quote) return Day2Http.Ok(new { ok = true, quote = true, price, health, remove_debuffs = removeDebuffs });
            if (price < 0 || health < 0) return Day2Http.Fail("invalid_heal_quote", 409);
            if (maxPrice.HasValue && price > maxPrice) return Day2Http.Fail("price_limit", 409, new { price });
            if (!p.CanAfford(price) || !p.BuyItem(price)) return Day2Http.Fail("insufficient_funds", 409, new { price });
            p.Heal(health);
            if (removeDebuffs) for (int i = p.buffType.Length - 1; i >= 0; i--) if (removable(i)) p.DelBuff(i);
            PlayerLoader.PostNurseHeal(p, npc, health, removeDebuffs, price);
            return Day2Http.Ok(new { ok = true, healed = p.statLife - before, life = p.statLife, paid = price });
        }

        public static object ShopState()
        {
            var p = Main.LocalPlayer;
            bool open = p != null && BotShop.IsOpen();
            var items = new List<object>();
            if (open) foreach (var item in Main.instance.shop[Main.npcShop].item)
            {
                if (item == null || item.IsAir) continue;
                p.GetItemExpectedPrice(item, out _, out long price);
                items.Add(new { type = item.type, name = item.Name, stack = item.stack, price, buy_once = item.buyOnce, special_currency = item.shopSpecialCurrency });
            }
            return new { state = HttpServerSystem.ShopLast, open, npc = p?.talkNPC ?? -1, money = p == null ? 0 : Shop.Money(p), items };
        }
    }
}
