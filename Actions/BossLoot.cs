using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【boss 掉落在哪、去捡】(11-13 主播:"掉落物不知道在哪里,我们可能需要一个专门接口来拾取 boss 掉落袋")。
	// 专家模式 boss 死了每人掉一个宝藏袋(原版 DropItemInstanced:联机时只发给那个人,只有他自己的客户端看得到),灵魂/心之类落在同一处。
	// /state 的 dropped_items 只列人身边一个窗口,boss 在远处死的就看不到。
	//   - 自动:世界里新出现了我的宝藏袋 → 事件 boss_loot_dropped(名字、在哪格、离我几格),agent 就知道该去哪了
	//   - /boss_loot {"op":"list"} 列出所有宝藏袋和它们旁边 NearCells 格内的东西;{"op":"go"} 去最近那个袋子那里,
	//     把袋子和旁边同一批掉落(开始时在那一圈里的那些种类)捡回来 —— 走 LootSweep 的指定拾取(联机发来的袋子没有"怪掉的"标记,
	//     普通模式会当成别人扔的不捡)。进度/结果看 /loot_go_status 和 task_done(task=loot_go)
	// 【11-21 D4/G1:报过的袋子后来 list 没有、go 报 no_boss_bag(世纪之花,两个人都是)】
	//   tML 1.4.4 原版(反编译核对):联机宝藏袋服务器那边 NewItem 后马上 active=false,只把这一格锁 54000 帧(15 分钟)不复用;
	//   客户端那份是唯一的一份。15 分钟一过服务器可能把这一格分给新掉的东西,广播过来就把本机的袋子盖掉了 —— 袋子真没了,走过去也没用。
	//   另一种:背包满、虚空袋开着自动收,袋子被原版捡进了虚空袋(地上没了、背包里也没有)。
	//   所以:报过的袋子记下最后在哪格(_known),看不到了分清是捡了(背包/虚空袋/宠物里多了)、那一格被换成别的东西、还是不明原因没了;
	//   list 列出 lost 和身上(背包/虚空袋/宠物)的袋子,go 找不到时说清最后在哪、为什么没了;联机报事件时带 15 分钟期限,10 分钟时再提醒一次
	public class BossLoot : ModSystem
	{
		const int NearCells = 30;
		// 原版 NPC.DropItemInstanced:Main.timeItemSlotCannotBeReusedFor[num] = 54000
		const int KeepSecMp = 54000 / 60, WarnAfterSec = 120, LostKeepSec = 60 * 30, MaxLost = 8;
		static readonly HashSet<(int who, int type)> _seen = new();

		static bool IsBag(Item it) => it != null && it.active && !it.IsAir && it.type > 0 && it.type < ItemID.Sets.BossBag.Length && ItemID.Sets.BossBag[it.type];

		// 11-21:报过的袋子(按 Main.item 下标)。lost 非空 = 本机看不到了
		class Known
		{
			public int type, tx, ty, held;
			public string name = "", lost = "";
			public uint first, lastSeen, lostAt;
			public bool warned;
			public HashSet<int> near = new();
		}
		static readonly Dictionary<int, Known> _known = new();

		static bool Mp => Main.netMode == NetmodeID.MultiplayerClient;

		// 身上这种袋子有几个:背包 0~57、虚空袋、宠物存钱罐
		static int Held(Player p, int type)
		{
			int n = 0;
			foreach (var it in p.inventory.Take(58)) if (it != null && !it.IsAir && it.type == type) n += it.stack;
			if (p.bank4?.item != null) foreach (var it in p.bank4.item) if (it != null && !it.IsAir && it.type == type) n += it.stack;
			if (p.bank?.item != null) foreach (var it in p.bank.item) if (it != null && !it.IsAir && it.type == type) n += it.stack;
			return n;
		}

		public override void PostUpdateEverything()
		{
			if (Main.dedServ || Main.GameUpdateCount % 30 != 0) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (!IsBag(it)) continue;
				int tx = (int)(it.Center.X / 16f), ty = (int)(it.Center.Y / 16f);
				Track(p, i, it, tx, ty);
				if (!_seen.Add((i, it.type))) continue;
				int dist = (int)(Vector2.Distance(p.Center, it.Center) / 16f);
				DiagLog.Write($"[bossloot] 掉了 {it.Name} 在 ({tx},{ty}),离我 {dist} 格");
				EventBus.Emit("boss_loot_dropped", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(it.Name) + "\",\"tile\":[" + tx + "," + ty + "],\"dist\":" + dist
					+ (Mp ? ",\"keep_sec\":" + KeepSecMp : "")
					+ ",\"hint\":\"" + HttpServerSystem.JsonEscPublic("POST /boss_loot {\"op\":\"go\"} 去捡" + (Mp ? ";联机袋子只有本机一份,要马上捡:最长 15 分钟(服务器锁格位),实测 11-25 毁灭者袋子 7 分钟、魔镜回家后就没了,别先回城" : "")) + "\"}");
			}
			// 被捡走/消失的从记录里清掉,同一格以后再掉新袋子还能报
			_seen.RemoveWhere(s => !IsBag(Main.item[s.who]) || Main.item[s.who].type != s.type);
			CheckKnown(p);
			if (!p.dead) RoomForBag(p);
			LeftoverTick(p);
			RoundTick(p);
		}

		// 看得见的袋子:记位置、旁边那批掉落的种类、身上有几个(判断后来是不是被捡了)
		static void Track(Player p, int who, Item it, int tx, int ty)
		{
			if (!_known.TryGetValue(who, out var k) || k.type != it.type || k.lost.Length > 0)
			{
				k = new Known { type = it.type, name = it.Name, first = Main.GameUpdateCount };
				_known[who] = k;
			}
			k.tx = tx; k.ty = ty; k.lastSeen = Main.GameUpdateCount;
			k.held = Held(p, it.type);
			foreach (var n in Near(it)) if (Worth(n)) k.near.Add(n.type);
			int age = (int)((Main.GameUpdateCount - k.first) / 60);
			if (Mp && !k.warned && age >= WarnAfterSec)
			{
				k.warned = true;
				DiagLog.Write($"[bossloot] {k.name} 在 ({tx},{ty}) 地上放了 {age / 60} 分钟,再不捡可能就没了(最长 15 分钟,实测 7 分钟就丢过)");
				EventBus.Emit("boss_loot_expiring", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(k.name) + "\",\"tile\":[" + tx + "," + ty + "],\"age_sec\":" + age
					+ ",\"keep_sec\":" + System.Math.Max(0, KeepSecMp - age) + ",\"hint\":\"" + HttpServerSystem.JsonEscPublic("联机宝藏袋只有本机一份,最长 15 分钟(实测 7 分钟、人传送走就可能没了);POST /boss_loot {\"op\":\"go\"} 现在去捡,别先回城") + "\"}");
			}
		}

		// 记着的袋子看不到了:分清捡了 / 那一格被换成别的 / 不明原因没了
		static void CheckKnown(Player p)
		{
			var drop = new List<int>();
			foreach (var (who, k) in _known)
			{
				if (k.lost.Length > 0)
				{
					if ((Main.GameUpdateCount - k.lostAt) / 60 > LostKeepSec) drop.Add(who);
					continue;
				}
				var cur = Main.item[who];
				if (IsBag(cur) && cur.type == k.type) continue;
				int held = Held(p, k.type);
				if (held > k.held) { DiagLog.Write($"[bossloot] {k.name} 捡到了(身上 {k.held}→{held},背包/虚空袋/宠物)"); drop.Add(who); continue; }
				int ageMin = (int)((Main.GameUpdateCount - k.first) / 3600);
				k.lost = cur != null && cur.active && !cur.IsAir
					? $"slot_reused: 本机那一格被换成了 {cur.Name}(掉了 {ageMin} 分钟;联机宝藏袋服务器只锁这一格 15 分钟,过了就会被新掉的东西占掉),袋子真没了"
					: $"gone: 本机看不到了,也不是我捡的(掉了 {ageMin} 分钟{(Mp ? ";联机袋子只有本机一份,最长 15 分钟,人走远/传送后也可能没(11-25 实测 7 分钟)" : "")})";
				k.lostAt = Main.GameUpdateCount;
				int dist = (int)(Vector2.Distance(p.Center, new Vector2(k.tx * 16f + 8f, k.ty * 16f + 8f)) / 16f);
				DiagLog.Write($"[bossloot] {k.name} 最后在 ({k.tx},{k.ty}) 不见了:{k.lost}");
				EventBus.Emit("boss_bag_lost", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(k.name) + "\",\"last_tile\":[" + k.tx + "," + k.ty + "],\"dist\":" + dist
					+ ",\"why\":\"" + HttpServerSystem.JsonEscPublic(k.lost) + "\"}");
			}
			foreach (int who in drop) _known.Remove(who);
			// 太多了只留最近的
			if (_known.Count(kv => kv.Value.lost.Length > 0) > MaxLost)
				foreach (var who in _known.Where(kv => kv.Value.lost.Length > 0).OrderBy(kv => kv.Value.lostAt).Take(_known.Count(kv => kv.Value.lost.Length > 0) - MaxLost).Select(kv => kv.Key).ToList())
					_known.Remove(who);
		}

		public override void OnWorldUnload() { _round = null; _seen.Clear(); _fullSeen.Clear(); _roomTries.Clear(); _known.Clear(); _leftover = null; _bossGoneAt = 0; }

		// 【背包满了捡不起宝藏袋:报出来 + 腾一格】(11-18 联机第四天:史莱姆皇后的袋子掉在地上,克背包满了捡不起来,
		// 只有一条 boss_loot_dropped,没人提醒也没腾格子,主播看见了说"你装备满了,袋子没捡",回家存了杂物才捡回来)。
		// 每 30 帧看一次:地上有我的宝藏袋、背包收不下(原版 ItemSpace)→
		//   1. 每个袋子发一次 inventory_full_boss_bag(袋子名、格子、离多远、这次怎么腾的)
		//   2. 腾一格:11-21 D1 先走 BagRoom(杂物挪进虚空袋 → 宠物 → 够得着的箱子);没有明摆着的杂物再照旧
		//      在背包 10~49 里按 /stash 规则本来就该存的格里挑最不值钱的一件存进宠物(PetBank 只存那一格)。
		//      没别的存取在跑才做,10 秒一次、每个袋子最多 3 次。袋子在拾取范围内原版自己就捡了,远的要 /boss_loot {"op":"go"}
		//   3. 都腾不了:只报事件,说清挡着的是什么
		static readonly HashSet<(int who, int type)> _fullSeen = new();
		static readonly Dictionary<(int who, int type), int> _roomTries = new();
		static uint _lastRoomTry;
		static string _lastLine = "";
		const int RoomTryGapTicks = 60 * 10, MaxRoomTries = 3;

		static void RoomForBag(Player p)
		{
			Item bag = null; int who = -1;
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (!IsBag(it)) continue;
				if (bag == null || Vector2.DistanceSquared(p.Center, it.Center) < Vector2.DistanceSquared(p.Center, bag.Center)) { bag = it; who = i; }
			}
			_fullSeen.RemoveWhere(s => !IsBag(Main.item[s.who]) || Main.item[s.who].type != s.type);
			if (bag == null) { _roomTries.Clear(); return; }
			if (p.ItemSpace(bag).CanTakeItem) return;
			var key = (who, bag.type);
			int tx = (int)(bag.Center.X / 16f), ty = (int)(bag.Center.Y / 16f);
			int dist = (int)(Vector2.Distance(p.Center, bag.Center) / 16f);
			string far = dist <= 6 ? "" : $",袋子离 {dist} 格,/boss_loot {{\"op\":\"go\"}} 去捡";

			string action;
			bool busy = BagRoom.Busy || PetBank.IsRunning || Stash.IsRunning || HomeStash.IsRunning || FightLoot.Active || VoidBag.IsRunning;
			int tries = _roomTries.GetValueOrDefault(key);
			if (busy) action = "虚空袋/宠物/存箱正被别的活占着,等它完了再腾";
			else if (tries >= MaxRoomTries) action = $"已经腾了 {tries} 次还是满的(自动拾取又捡满了?),要回家存箱(/home_stash)";
			else if (Main.GameUpdateCount - _lastRoomTry < RoomTryGapTicks) action = "刚腾过一次,等它存完";
			else
			{
				_lastRoomTry = Main.GameUpdateCount;
				if (BagRoom.Start(p, 1, out string rw)) { _roomTries[key] = tries + 1; action = BagRoom.Last + ",腾出一格" + far; }
				else
				{
					// 没有明摆着的杂物:照旧挑 /stash 规则该存的最不值钱一格存宠物(骑着坐骑小鲸鱼抱不起来,跳过)
					int junk = JunkSlot(p);
					if (junk < 0) action = $"腾不了({rw}),要回家存箱(/home_stash)或扔东西";
					else if (!PetBank.HasPet(p)) action = $"腾不了({rw}),要回家存箱(/home_stash)";
					else if (p.mount.Active) action = $"腾不了({rw}),骑着坐骑宠物存不了,下坐骑再试";
					else
					{
						var it = p.inventory[junk];
						string name = it.Name; int stack = it.stack;
						if (PetBank.Start("deposit", "", 0, "", out string why, onlySlot: junk))
						{
							_roomTries[key] = tries + 1;
							action = $"把背包第 {junk} 格 {name}x{stack} 存进宠物,腾出一格" + far;
						}
						else action = $"想把 {name} 存进宠物没成:{why};{rw}";
					}
				}
			}
			// 30 帧一查,同样的话不重复写日志
			string line = $"背包满了捡不起 {bag.Name}({tx},{ty}):{action}";
			if (line != _lastLine) { _lastLine = line; DiagLog.Write($"[bossloot] {line}(离 {dist} 格)"); }
			if (_fullSeen.Add(key))
				EventBus.Emit("inventory_full_boss_bag", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(bag.Name) + "\",\"tile\":[" + tx + "," + ty + "],\"dist\":" + dist
					+ ",\"free_slots\":0,\"action\":\"" + HttpServerSystem.JsonEscPublic(action) + "\",\"hint\":\"腾出格子后走近就会自动捡;远的用 POST /boss_loot {\\\"op\\\":\\\"go\\\"}\"}");
		}

		// 腾格子挑哪一件:背包 10~49 里按 /stash 规则本来就该存的(keep 规则、刚合成的、热键栏都不碰),去掉钱币、宝藏袋、合成材料,
		// 挑总价最低的(没价的杂物先走)。没有返回 -1
		static int JunkSlot(Player p)
		{
			int best = -1; long bestValue = long.MaxValue;
			foreach (int i in Stash.Storable(p, ""))
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.IsACoin || it.favorited) continue;
				if (it.type < ItemID.Sets.BossBag.Length && ItemID.Sets.BossBag[it.type]) continue;
				if (SellPolicy.IsCraftMaterial(it)) continue;
				long v = (long)System.Math.Max(0, it.value) * it.stack;
				if (v < bestValue) { bestValue = v; best = i; }
			}
			return best;
		}

		static List<Item> Bags() => Enumerable.Range(0, Main.maxItems).Select(i => Main.item[i]).Where(IsBag).ToList();

		static List<Item> Near(Item bag) => NearAt(bag.Center, bag);

		static List<Item> NearAt(Vector2 at, Item except = null) => Enumerable.Range(0, Main.maxItems).Select(i => Main.item[i])
			.Where(it => it != null && it.active && !it.IsAir && it != except && Vector2.Distance(it.Center, at) <= NearCells * 16f).ToList();

		static Vector2 TileCenter(Known k) => new(k.tx * 16f + 8f, k.ty * 16f + 8f);

		// 11-21:身上(背包/虚空袋/宠物)的宝藏袋。原版背包满、虚空袋开着自动收时,袋子会被捡进虚空袋,/open_bags 只开背包里的
		static string HeldJson(Player p, out int inVoid, out int inPet, out string names)
		{
			int inv = 0; inVoid = 0; inPet = 0;
			var n = new List<string>();
			void Tally(Item[] arr, int take, ref int c, string where)
			{
				if (arr == null) return;
				foreach (var it in arr.Take(take))
					if (IsBagType(it)) { c += it.stack; n.Add(where + it.Name + "x" + it.stack); }
			}
			Tally(p.inventory, 58, ref inv, "背包:");
			Tally(p.bank4?.item, 40, ref inVoid, "虚空袋:");
			Tally(p.bank?.item, 40, ref inPet, "宠物:");
			names = string.Join("、", n);
			return "{\"inventory\":" + inv + ",\"void_bag\":" + inVoid + ",\"pet\":" + inPet + "}";
		}

		static bool IsBagType(Item it) => it != null && !it.IsAir && it.type > 0 && it.type < ItemID.Sets.BossBag.Length && ItemID.Sets.BossBag[it.type];

		public static string ListJson(Player p)
		{
			var sb = new StringBuilder("{\"ok\":true,\"bags\":[");
			bool first = true;
			foreach (var b in Bags().OrderBy(b => Vector2.Distance(p.Center, b.Center)))
			{
				if (!first) sb.Append(','); first = false;
				var near = Near(b).GroupBy(n => n.type).Select(g => "{\"name\":\"" + HttpServerSystem.JsonEscPublic(g.First().Name) + "\",\"count\":" + g.Sum(n => n.stack) + "}");
				int who = b.whoAmI;
				string age = _known.TryGetValue(who, out var k) && k.type == b.type && k.lost.Length == 0
					? ",\"age_sec\":" + (Main.GameUpdateCount - k.first) / 60 + (Mp ? ",\"keep_sec\":" + System.Math.Max(0, KeepSecMp - (int)((Main.GameUpdateCount - k.first) / 60)) : "") : "";
				sb.Append("{\"name\":\"" + HttpServerSystem.JsonEscPublic(b.Name) + "\",\"tile\":[" + (int)(b.Center.X / 16f) + "," + (int)(b.Center.Y / 16f)
					+ "],\"dist\":" + (int)(Vector2.Distance(p.Center, b.Center) / 16f) + age + ",\"nearby\":[" + string.Join(",", near) + "]}");
			}
			// 11-21:报过、现在看不到的袋子(最后在哪、为什么没了)
			sb.Append("],\"lost\":[");
			first = true;
			foreach (var k in _known.Values.Where(k => k.lost.Length > 0).OrderByDescending(k => k.lostAt))
			{
				if (!first) sb.Append(','); first = false;
				sb.Append("{\"name\":\"" + HttpServerSystem.JsonEscPublic(k.name) + "\",\"last_tile\":[" + k.tx + "," + k.ty + "],\"dist\":" + (int)(Vector2.Distance(p.Center, TileCenter(k)) / 16f)
					+ ",\"lost_sec_ago\":" + (Main.GameUpdateCount - k.lostAt) / 60 + ",\"why\":\"" + HttpServerSystem.JsonEscPublic(k.lost) + "\"}");
			}
			sb.Append("],\"held\":").Append(HeldJson(p, out _, out _, out string heldNames));
			if (heldNames.Length > 0) sb.Append(",\"held_names\":\"").Append(HttpServerSystem.JsonEscPublic(heldNames)).Append('"');
			sb.Append('}');
			return sb.ToString();
		}

		// 【12-03 第 6 条:袋子已经在背包里】(鱼:蜂王袋子背包满时 inventory_full_boss_bag 腾了格、被吸进背包;再 /boss_loot go 报 409
		// 「世界里看不到宝藏袋,也没有记着掉过」——捡到后 CheckKnown 就把记录删了,GoLost 又只看虚空袋/宠物、不看背包)。
		// 地上没有袋子、也没有 boss 在场时留下的杂物要收,而背包 0~57 里有宝藏袋:/boss_loot go 直接回 ok + already_held,写明哪一格,下一步 /open_bags。
		// 地上还有别的袋子或者有杂物要收时返回 false,照旧走 Go
		public static bool AlreadyHeld(Player p, out string json)
		{
			json = "";
			if (p == null || Bags().Count > 0) return false;
			if (_leftover != null && !FightBreak.BossInPlay(p) && LeftoverOnGround(_leftover) > 0) return false;
			var slots = new List<string>();
			var names = new List<string>();
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (!IsBagType(it)) continue;
				slots.Add("{\"slot\":" + i + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(it.Name) + "\",\"count\":" + it.stack + "}");
				names.Add($"第 {i} 格 {it.Name}x{it.stack}");
			}
			if (slots.Count == 0) return false;
			HeldJson(p, out int inVoid, out int inPet, out _);
			string extra = (inVoid > 0 ? $";虚空袋里还有 {inVoid} 个(/void_bag withdraw 取出来)" : "") + (inPet > 0 ? $";宠物里还有 {inPet} 个(/pet_bank withdraw 取出来)" : "");
			json = "{\"ok\":true,\"already_held\":true,\"bags\":[" + string.Join(",", slots) + "],\"void_bag\":" + inVoid + ",\"pet\":" + inPet
				+ ",\"next\":\"/open_bags\",\"detail\":\"" + HttpServerSystem.JsonEscPublic("地上没有宝藏袋,袋子已经在背包里:" + string.Join("、", names) + extra + "。下一步 POST /open_bags 开袋") + "\"}";
			DiagLog.Write("[bossloot] go:袋子已经在背包里 " + string.Join("、", names));
			return true;
		}

		// 去最近的袋子那里,把袋子和旁边那一批一起捡
		public static bool Go(Player p, int seconds, out string why, out string note)
		{
			note = "";
			var bag = Bags().OrderBy(b => Vector2.Distance(p.Center, b.Center)).FirstOrDefault();
			if (bag == null)
			{
				// 11-27 bug 10:袋子已经捡了,上一趟 boss 在场时留下的杂物还在:boss 走了就去收
				if (_leftover != null && !FightBreak.BossInPlay(p) && StartLeftover(p, seconds, out why, out note)) return true;
				return GoLost(p, seconds, out why, out note);
			}
			// 12-02 鱼21/鱼3:只点名袋子和值钱的(Worth),刚 /drop、刚 /give 出去的不点名;杂物留给自动拾取按留格规则捡
			var types = new HashSet<int> { bag.type };
			var junk = new HashSet<string>();
			foreach (var n in Near(bag)) { if (Worth(n)) types.Add(n.type); else junk.Add(n.Name); }
			int tx = (int)(bag.Center.X / 16f), ty = (int)(bag.Center.Y / 16f);
			// 11-27 bug 10:只捡袋子那一圈(strict,不跟着人走),owner=boss_loot:boss 在场时 LootSweep 只捡袋子和身边 6 格内的,
			// 别的(魂/羽毛/钱……)等 boss 打完 BossLoot 自己回来收(NoteLeftover/LeftoverTick)
			bool bossOn = FightBreak.BossInPlay(p);
			if (!SweepRounds(tx, ty, NearCells, bossOn ? System.Math.Min(seconds, BossOnSeconds) : seconds, types, out why)) return false;
			note = $"去 ({tx},{ty}) 捡 {bag.Name}" + (types.Count > 1 ? "和旁边的 " + string.Join("、", types.Where(t => t != bag.type).Select(t => Lang.GetItemNameValue(t))) : "")
				+ (junk.Count > 0 ? $";旁边的 {string.Join("、", junk.Take(6))}{(junk.Count > 6 ? " 等" : "")} 不值钱/刚扔的,不专门去捡" : "")
				+ ";背包装不下时自动腾格(虚空袋→宠物→旁边箱子,最多 3 回)"
				+ (bossOn ? ";boss 在场:先只捡袋子和身边 6 格内的,别的等 boss 打完自动回来收" : $";只在袋子周围 {NearCells} 格内捡,boss 来了就先只捡袋子");
			DiagLog.Write("[bossloot] " + note);
			return true;
		}

		// ───── 11-27 day12 克 bug 10:boss 在场时没捡的杂物 ─────
		// LootSweep(owner=boss_loot)结束时把 boss 在场没去捡的种类交过来(NoteLeftover)。boss 走了 LeftoverQuietSec 秒、
		// 人闲着(没导航、agent 没发别的活、不是手动)就回那一圈收一次;LeftoverKeepSec 内没收成就算了。agent 再发 /boss_loot go 也会收
		const int BossOnSeconds = 45, LeftoverKeepSec = 60 * 5, LeftoverQuietSec = 4;
		class Leftover { public Vector2 at; public int radius; public HashSet<int> types; public uint until; }
		static Leftover _leftover;
		static uint _bossGoneAt;

		public static void NoteLeftover(Vector2 at, int radius, HashSet<int> types)
		{
			if (types == null || types.Count == 0) return;
			_leftover = new Leftover { at = at, radius = System.Math.Max(4, radius), types = new HashSet<int>(types), until = Main.GameUpdateCount + LeftoverKeepSec * 60 };
			DiagLog.Write($"[bossloot] 记下 boss 在场没捡的:{string.Join("、", types.Select(t => Lang.GetItemNameValue(t)))} 在 ({(int)(at.X / 16f)},{(int)(at.Y / 16f)}) 一带,boss 打完回来收");
		}

		static int LeftoverOnGround(Leftover lo) => Enumerable.Range(0, Main.maxItems).Select(i => Main.item[i])
			.Count(it => it != null && it.active && !it.IsAir && lo.types.Contains(it.type) && Vector2.Distance(it.Center, lo.at) <= lo.radius * 16f);

		static bool StartLeftover(Player p, int seconds, out string why, out string note)
		{
			why = note = "";
			var lo = _leftover;
			_leftover = null;
			if (lo == null || LeftoverOnGround(lo) == 0) { why = "no_leftover"; return false; }
			int tx = (int)(lo.at.X / 16f), ty = (int)(lo.at.Y / 16f);
			if (!SweepRounds(tx, ty, lo.radius, seconds, lo.types, out why)) return false;
			note = $"boss 打完了,回 ({tx},{ty}) 收刚才没捡的 " + string.Join("、", lo.types.Select(t => Lang.GetItemNameValue(t)));
			DiagLog.Write("[bossloot] " + note);
			return true;
		}

		// 每 30 帧:boss 走了、人闲着就去收
		static void LeftoverTick(Player p)
		{
			if (_leftover == null) return;
			if (Main.GameUpdateCount >= _leftover.until)
			{
				DiagLog.Write($"[bossloot] boss 在场没捡的 {string.Join("、", _leftover.types.Select(t => Lang.GetItemNameValue(t)))} {LeftoverKeepSec / 60} 分钟内没机会收,不管了(要捡发 /boss_loot go 或 /loot_go)");
				_leftover = null;
				return;
			}
			if (p.dead || FightBreak.BossInPlay(p)) { _bossGoneAt = 0; return; }
			if (_bossGoneAt == 0) { _bossGoneAt = Main.GameUpdateCount; return; }
			if (Main.GameUpdateCount - _bossGoneAt < LeftoverQuietSec * 60) return;
			if (Bags().Count > 0) return;   // 地上还有袋子:等 agent /boss_loot go(那一趟会连杂物一起捡)
			// 人闲着才自己去(和自动拾取一样的门槛):没导航、agent 没在跑别的活、不是手动、是 AI 客户端
			if (!AgentNetwork.CanAutomate || Manual.On || LootSweep.IsRunning || Nav.Game.NavRunner.IsActive
				|| NavYield.AgentBusy() != null || StateSnapshotPlayer.AnyWork()) return;
			if (StartLeftover(p, 120, out string why, out string note)) EventBus.Emit("boss_loot_resume", "{\"note\":\"" + HttpServerSystem.JsonEscPublic(note) + "\"}");
			else if (why != "no_leftover") DiagLog.Write($"[bossloot] 回去收杂物没成:{why}");
		}

		// ───── 12-02 鱼21:boss_loot 捡完背包 0 格 ─────
		// 以前把袋子 30 格内所有种类都点名,连方块、凝胶、刚扔的防雪大衣一起捡,捡完背包 0 格,开袋/再捡都要先腾。现在:
		//   · 只点名袋子和值钱的(Worth:钱、心星、袋子/宝匣、生命水晶这类、魂/钥匙/召唤物、蓝色及以上稀有度),刚 /drop、刚 /give 出去的不点名;
		//     别的(白色杂物)不专门去捡,怪物掉的照样由自动拾取按留格规则捡
		//   · 捡的过程中背包装不下(LootSweep 结束时 FullSkips>0):用开袋那套 BagRoom 腾格(虚空袋→宠物→旁边箱子→扔垃圾),腾完再捡一趟,最多 MaxRounds 回
		internal static bool Worth(Item it) =>
			it != null && !it.IsAir && !InventoryDrop.RecentlyDropped(it) && !GiveJob.RecentlyGiven(it)
			&& (LootPickup.AlwaysWanted(it) || it.rare >= ItemRarityID.Blue);

		const int MaxRounds = 3;
		sealed class Round { public int tx, ty, radius, seconds, run, n; public HashSet<int> types; public bool waitRoom; }
		static Round _round;

		// 【12-03 直播前实测】背包满、宝藏袋没捡到(boss_loot_full 报"还剩 2 件装不下"),task_done loot_go 还是 outcome:"done"。
		// 原因:LootSweep 这一趟一结束就报 done,腾格/再捡/放弃是之后 BossLoot 才定的。现在 /boss_loot go 这一单(_round)
		// 没收尾前 loot_go 一直算 running;收尾时还有放不下的 → partial,reason 写还剩几件、是什么、为什么腾不出来
		static int _partialRun = -1;
		static string _partialReason = "";
		public static string LootGoOutcome => _round != null ? "running" : _partialRun == LootSweep.RunId && _partialRun >= 0 ? "partial" : LootSweep.Outcome;
		public static string LootGoReason => _round == null && _partialRun == LootSweep.RunId && _partialRun >= 0 ? _partialReason : LootSweep.Reason;
		static void EndPartial(int full, string names, string why)
		{
			_partialRun = LootSweep.RunId;
			_partialReason = $"boss_loot_full: 还剩 {full} 件没捡到(背包放不下)" + (names.Length > 0 ? ":" + names : "") + ";" + why
				+ ";/home_stash 回家存箱,或 /drop 扔掉没用的再 /boss_loot {\"op\":\"go\"}";
			_round = null;
		}

		static bool SweepRounds(int tx, int ty, int radius, int seconds, HashSet<int> types, out string why)
		{
			_partialRun = -1;
			if (!LootSweep.Start(tx, ty, radius, seconds, out why, types, owner: "boss_loot", strict: true)) return false;
			_round = new Round { tx = tx, ty = ty, radius = radius, seconds = seconds, types = new HashSet<int>(types), run = LootSweep.RunId };
			return true;
		}

		static void RoundTick(Player p)
		{
			var r = _round;
			if (r == null) return;
			if (p.dead) { _round = null; return; }
			if (r.waitRoom)
			{
				if (BagRoom.Busy) return;
				r.waitRoom = false;
				DiagLog.Write($"[bossloot] 腾格结果:{BagRoom.Result()};再捡一趟(第 {r.n + 1} 趟)");
				if (LootSweep.IsRunning) { _round = null; return; }   // 别的活又开了一趟,不抢
				if (!LootSweep.Start(r.tx, r.ty, r.radius, r.seconds, out string w, r.types, owner: "boss_loot", strict: true)) { DiagLog.Write($"[bossloot] 再捡没开起来:{w}"); _round = null; return; }
				r.run = LootSweep.RunId;
				return;
			}
			if (LootSweep.RunId != r.run) { _round = null; return; }   // 被别的一趟顶掉了
			if (LootSweep.IsRunning || LootSweep.Outcome == "running") return;
			// FullSkips 只数"去捡的路上才发现放不下"的;开始时就放不下的被候选筛掉了,不算进去(实测:背包满时靴子、带扣留在地上,这一趟报 done)。
			// 所以再数一遍:点名的、圈里还在地上、只因为背包放不下捡不了的
			int full = System.Math.Max(LootSweep.FullSkips, LeftFull(p, r, out string fullNames));
			if (full > 0) DiagLog.Write($"[bossloot] 这一趟完了,还有 {full} 件因为背包放不下没捡:{fullNames}");
			if (LootSweep.Outcome != "done" || full <= 0) { _round = null; return; }
			if (r.n >= MaxRounds) { DiagLog.Write($"[bossloot] 腾了 {r.n} 回还是装不下 {full} 件,不腾了(要 /home_stash)"); EmitFull(p, full, $"腾了 {r.n} 回还是装不下"); EndPartial(full, fullNames, $"腾了 {r.n} 回还是装不下"); return; }
			if (!BagRoom.Start(p, System.Math.Clamp(full, 1, 6), out string why))
			{
				DiagLog.Write($"[bossloot] 背包装不下 {full} 件,腾不了:{why}");
				EmitFull(p, full, "腾不了:" + why);
				EndPartial(full, fullNames, "腾不了:" + why);
				return;
			}
			r.n++; r.waitRoom = true;
			DiagLog.Write($"[bossloot] 背包装不下 {full} 件,第 {r.n} 回腾格:{BagRoom.Last}");
		}

		static int LeftFull(Player p, Round r, out string names)
		{
			int n = 0;
			var hit = new List<string>();
			var c = new Vector2(r.tx * 16f + 8f, r.ty * 16f + 8f);
			for (int i = 0; i < Main.maxItems; i++)
			{
				var it = Main.item[i];
				if (it == null || !it.active || it.IsAir || !r.types.Contains(it.type) || Vector2.Distance(it.Center, c) > r.radius * 16f) continue;
				if (LootPickup.Wanted(p, it, out string why) || why != "背包放不下") continue;
				n++;
				if (hit.Count < 6) hit.Add($"{it.Name}x{it.stack}");
			}
			names = string.Join("、", hit);
			return n;
		}

		static void EmitFull(Player p, int full, string why) =>
			EventBus.Emit("boss_loot_full", "{\"left\":" + full + ",\"free_slots\":" + ThrowItems.FreeSlots() + ",\"why\":\"" + HttpServerSystem.JsonEscPublic(why)
				+ "\",\"hint\":\"" + HttpServerSystem.JsonEscPublic("boss_loot 还剩 " + full + " 件装不下;/home_stash 回家存箱,或 /drop 扔掉没用的再 /boss_loot {\"op\":\"go\"}") + "\"}");

		// 11-21 D4/G1:地上看不到袋子。先看身上(虚空袋/宠物里有就说去取),再看记着的:旁边那批还在就去捡那批,
		// 袋子本身说清最后在哪、为什么没了;一件都看不到就直接报 boss_bag_gone(联机客户端看不到的,走过去也不会出来)
		static bool GoLost(Player p, int seconds, out string why, out string note)
		{
			note = "";
			HeldJson(p, out int inVoid, out int inPet, out string heldNames);
			if (inVoid > 0 || inPet > 0)
			{
				// 12-05 鱼 #7:鱼看到 no_boss_bag 以为袋子被克抢了。联机宝藏袋原版按人掉(NPC.DropItemInstanced,每人一份、别人看不见捡不走),
				// 当晚两边日志都是各自捡到自己那份(身上 0→1)。在宠物/虚空袋里时把这句放最前面
				why = $"no_boss_bag_on_ground: 你的袋子已经在你自己的宠物/虚空袋里了(不是被队友捡走:联机宝藏袋每人一份,别人捡不走你的):{heldNames}。" + (inVoid > 0 ? "虚空袋里的先 /void_bag withdraw 取出来," : "") + (inPet > 0 ? "宠物里的先 /pet_bank withdraw 取出来," : "") + "再 /open_bags";
				return false;
			}
			var k = _known.Values.Where(x => x.lost.Length > 0).OrderByDescending(x => x.lostAt).FirstOrDefault();
			if (k == null) { why = "no_boss_bag: 世界里看不到你的宝藏袋,身上也没有,也没有记着掉过、后来不见的(联机宝藏袋每人一份,队友捡的是他自己那份;看看是不是已经开过了)"; return false; }
			int dist = (int)(Vector2.Distance(p.Center, TileCenter(k)) / 16f);
			var left = NearAt(TileCenter(k)).Where(it => k.near.Contains(it.type) && Worth(it)).ToList();
			if (left.Count == 0)
			{
				why = $"boss_bag_gone: {k.name} 最后在 ({k.tx},{k.ty}),离我 {dist} 格;{k.lost};旁边一起掉的也看不到了,走过去也捡不回来";
				return false;
			}
			var types = new HashSet<int>(left.Select(it => it.type));
			if (!SweepRounds(k.tx, k.ty, NearCells, seconds, types, out why)) { why = $"boss_bag_gone: {k.name} 没了({k.lost});去捡旁边剩下的也没成:{why}"; return false; }
			note = $"{k.name} 本身没了({k.lost}),去最后看到它的 ({k.tx},{k.ty}) 捡旁边剩下的 " + string.Join("、", types.Select(t => Lang.GetItemNameValue(t)));
			DiagLog.Write("[bossloot] " + note);
			return true;
		}
	}
}
