using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【夜里捡落星】(11-22 主播:"还要有一个相关的测试,那就是对于落星的拾取")。
	// 原版(反编译核对):夜里每次事件更新 10×(地图宽/4200)/8000 的概率在全图随机一列天上生成落星(中型图一夜约 60 颗);
	// 专家/大师 1/15 的落星改落在离最近玩家 ±40 格内。落地的弹幕 12 掉一个 FallenStar(75)物品;天一亮地上的落星全消失
	// (Item.UpdateItem:dayTime 且不在被吸、没微光过)。
	// 现有拾取:自动拾取 LootPickup 只认怪物掉的(LootTag = EntitySource_Loot),落星是弹幕死亡掉的(DropAsItem),不会去捡;
	// /loot_go {"only":["落星"]} 能点名捡,但要 agent 自己想起来。这里:
	//   · 夜里、人闲着(没导航、没 agent 任务、附近 16 格没看得见的怪、没 boss)时,radius 格内有落星就交给 LootSweep 去捡(only 落星)
	//   · 不去:在岩浆里、深水里(水面往下超过 DeepWater 行)、比地表线深 60 行以上、离人竖直超过 VertCells、联机时队友离它更近
	//   · 捡的途中 agent 发了别的寻路:LootSweep 自己让(结果里写被谁顶掉),这里不再管
	//   · 统计:本次开着以来 附近掉了几颗、捡到几颗(自己去捡的 / 路过吸的)、天亮消失几颗、为捡星跑了多少格、多少秒、挨打几次
	// 开关 /stars {"on":true|false};{"radius":N} 范围(默认 60);{"go":true} 现在去捡范围里所有落星(不管闲不闲、白天也行);{} 状态
	public static class StarPickup
	{
		const string Log = "[stars]";
		// 默认开不开等主播定(11-22 先关)
		public static bool Enabled = false;
		public static int Radius = 60;
		public static int VertCells = 40;
		const int DeepWater = 6;
		const int ScanEvery = 30;
		public static int DebugRate = 1;

		// 落星记账:Item 对象 → 落地时刻/位置
		class Rec { public Item It; public uint At; public Vector2 Pos; public bool Near; public string End = ""; }
		static readonly Dictionary<Item, Rec> _stars = new();
		static int _spawned, _near, _pickedSelf, _pickedPass, _vanished, _skipped, _runs, _hits;
		static float _runCells;
		static uint _runTicks, _since;
		static bool _running;
		static Vector2 _last;
		static readonly List<string> _log = new();
		static readonly Dictionary<string, int> _skipWhy = new();

		public static void Reset()
		{
			_stars.Clear(); _log.Clear(); _skipWhy.Clear();
			_spawned = _near = _pickedSelf = _pickedPass = _vanished = _skipped = _runs = _hits = 0;
			_runCells = 0f; _runTicks = 0; _since = Main.GameUpdateCount;
		}

		public static void NoteSpawn(Item item)
		{
			if (item == null || item.type != ItemID.FallenStar || Main.dedServ) return;
			var p = Main.LocalPlayer;
			bool near = p != null && p.active && Vector2.Distance(p.Center, item.Center) <= Radius * 16f;
			_stars[item] = new Rec { It = item, At = Main.GameUpdateCount, Pos = item.Center, Near = near };
			_spawned++;
			if (near) _near++;
			if (near) Note($"落星落在 ({(int)(item.Center.X / 16f)},{(int)(item.Center.Y / 16f)}),离人 {Vector2.Distance(p.Center, item.Center) / 16f:0} 格");
		}

		public static void NotePickup(Item item, Player player)
		{
			if (item == null || item.type != ItemID.FallenStar || player == null || player.whoAmI != Main.myPlayer) return;
			bool self = _running && LootSweep.IsRunning;
			if (self) _pickedSelf += item.stack; else _pickedPass += item.stack;
			// 原版捡起是把旧对象塞进背包:按引用找记录
			foreach (var r in _stars.Values) if (ReferenceEquals(r.It, item) || r.Pos == item.Center) { r.End = self ? "捡(去捡)" : "捡(路过)"; break; }
		}

		public static void NoteHurt(Player.HurtInfo info) { if (_running) _hits++; }

		static void Note(string s)
		{
			DiagLog.Write($"{Log} {s}");
			_log.Add($"{(Main.GameUpdateCount - _since) / 60}秒 {s}");
			if (_log.Count > 40) _log.RemoveAt(0);
		}

		// 地上的落星(在世界那一格、active)
		static bool OnGround(Item it) => LootPickup.OnGround(it) && it.type == ItemID.FallenStar && it.stack > 0;

		// 这颗星去不去捡;不去的写原因
		static bool Worth(Player p, Item it, int radius, out string why)
		{
			why = "";
			var c = it.Center;
			int x = (int)(c.X / 16f), y = (int)(c.Y / 16f);
			if (Vector2.Distance(p.Center, c) > radius * 16f) { why = "太远"; return false; }
			if (System.Math.Abs(c.Y - p.Center.Y) > VertCells * 16f) { why = "上下差太多"; return false; }
			if (!WorldGen.InWorld(x, y, 5)) { why = "出界"; return false; }
			var t = Main.tile[x, y];
			if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) { why = "在岩浆里"; return false; }
			if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Water)
			{
				int top = y;
				while (top > 10 && Main.tile[x, top - 1].LiquidAmount > 0) top--;
				if (y - top > DeepWater) { why = $"在深水里(水面下 {y - top} 行)"; return false; }
			}
			if (y > Main.worldSurface + 60) { why = "在地下深处"; return false; }
			if (Unreachable.ItemBlocked(it)) { why = "够不着、拉黑中"; return false; }
			if (!LootPickup.Wanted(p, it, out string w)) { why = w; return false; }
			// 联机:队友离它更近就让队友捡
			if (Main.netMode == NetmodeID.MultiplayerClient)
			{
				float mine = Vector2.Distance(p.Center, c);
				for (int i = 0; i < Main.maxPlayers; i++)
				{
					var q = Main.player[i];
					if (q == null || !q.active || q.dead || i == p.whoAmI) continue;
					if (Vector2.Distance(q.Center, c) + 32f < mine) { why = $"{q.name} 离它更近"; return false; }
				}
			}
			return true;
		}

		static bool Idle(Player p, out string why)
		{
			why = "";
			if (Manual.On) { why = "人手动玩"; return false; }
			if (!AgentNetwork.CanAutomate) { why = "不是 AI 客户端"; return false; }
			if (StateSnapshotPlayer.AnyWork()) { why = "有活在干"; return false; }
			if (NavYield.AgentBusy() is string busy) { why = "agent 任务 " + busy; return false; }
			if (SkySide.IsRunning || SkyClimb.IsRunning) { why = "在上空岛"; return false; }
			if (LootPickup.FoeNear(p)) { why = "附近有怪"; return false; }
			if (p.pulley || p.grapCount > 0 || p.velocity.Y != 0f) { why = "不在地上"; return false; }
			return true;
		}

		public static void Tick()
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			// 记账:消失的(天亮/别人捡了/掉出界)
			// 联机客户端:落星是服务器生成发过来的,不走本地 OnSpawn,扫一遍补记
			if (Main.netMode == NetmodeID.MultiplayerClient && Main.GameUpdateCount % 15 == 0)
				foreach (var it in Main.item) if (OnGround(it) && !_stars.ContainsKey(it)) NoteSpawn(it);
			if (_stars.Count > 0 && Main.GameUpdateCount % 15 == 0)
			{
				foreach (var r in _stars.Values.Where(r => r.End.Length == 0 && !OnGround(r.It)).ToList())
				{
					// 原版捡起会把世界那一格换成新 Item;旧对象 active 还 true。NotePickup 已经写了 End;没写的按天亮/别人捡算
					r.End = Main.dayTime ? "天亮消失" : "没了(别人捡/消失)";
					if (Main.dayTime && r.Near) _vanished++;
				}
				if (_stars.Count > 300) foreach (var k in _stars.Where(kv => kv.Value.End.Length > 0).Select(kv => kv.Key).Take(100).ToList()) _stars.Remove(k);
			}
			// 自己这一趟在跑:记跑了多远
			if (_running)
			{
				if (!LootSweep.IsRunning)
				{
					_running = false;
					Note($"捡星这一趟结束:{LootSweep.Outcome} {LootSweep.Reason}(捡到 {LootSweep.LastPicked} 件)");
				}
				else
				{
					_runTicks++;
					if (!p.dead) _runCells += Vector2.Distance(_last, p.Center) / 16f;
					_last = p.Center;
				}
				return;
			}
			if (!Enabled || Main.dayTime || p.dead || Main.GameUpdateCount % ScanEvery != 0) return;
			if (!Idle(p, out _)) return;
			if (AnyBoss()) return;
			var stars = Main.item.Where(OnGround).ToList();
			if (stars.Count == 0) return;
			var want = new List<Item>();
			foreach (var it in stars)
			{
				if (Worth(p, it, Radius, out string why)) { want.Add(it); continue; }
				if (why == "太远" || why == "上下差太多") continue;
				if (_stars.TryGetValue(it, out var r) && r.End.Length == 0 && !_skipWhy.ContainsKey(why + it.whoAmI))
				{
					_skipWhy[why + it.whoAmI] = 1;
					_skipped++;
					Note($"不去捡 ({(int)(it.Center.X / 16f)},{(int)(it.Center.Y / 16f)}):{why}");
				}
			}
			if (want.Count == 0) return;
			Go(p, Radius, "自动");
		}

		static bool AnyBoss()
		{
			for (int i = 0; i < Main.maxNPCs; i++) if (Main.npc[i].active && Main.npc[i].boss) return true;
			return false;
		}

		static bool Go(Player p, int radius, string who)
		{
			var only = new HashSet<int> { ItemID.FallenStar };
			if (!LootSweep.Start(null, null, radius, 90, out string why, only, owner: "stars"))
			{ Note($"捡星没开工:{why}"); return false; }
			if (!LootSweep.IsRunning) { Note($"捡星:{LootSweep.Outcome} {LootSweep.Reason}"); return false; }
			_running = true; _runs++; _last = p.Center;
			int n = Main.item.Count(i => OnGround(i) && Vector2.Distance(p.Center, i.Center) <= radius * 16f);
			Note($"{who}去捡落星(范围 {radius} 格里 {n} 颗)");
			return true;
		}

		public static string GoNow(int radius)
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) return "{\"ok\":false,\"error\":\"no_player\"}";
			bool ok = Go(p, radius, "agent 叫");
			return "{\"ok\":" + (ok ? "true" : "false") + ",\"loot_go\":{\"outcome\":\"" + LootSweep.Outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(LootSweep.Reason) + "\"},\"status\":" + StatusJson() + "}";
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			string idleWhy = "";
			bool idle = p != null && Idle(p, out idleWhy);
			var ground = Main.item.Where(OnGround).Select(i =>
			{
				string why = "";
				bool w = p != null && Worth(p, i, Radius, out why);
				return $"{{\"x\":{(int)(i.Center.X / 16f)},\"y\":{(int)(i.Center.Y / 16f)},\"dist\":{(p == null ? 0 : (int)(Vector2.Distance(p.Center, i.Center) / 16f))},\"go\":{(w ? "true" : "false")}{(w ? "" : ",\"why\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"")}}}";
			}).Take(30);
			int have = p == null ? 0 : p.inventory.Take(58).Where(i => i != null && i.type == ItemID.FallenStar).Sum(i => i.stack);
			return "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false") + ",\"radius\":" + Radius + ",\"night\":" + (!Main.dayTime ? "true" : "false")
				+ ",\"time\":" + (int)Main.time + ",\"idle\":" + (idle ? "true" : "false") + (idle ? "" : ",\"idle_why\":\"" + HttpServerSystem.JsonEscPublic(idleWhy) + "\"")
				+ ",\"running\":" + (_running ? "true" : "false") + ",\"have\":" + have
				+ ",\"stats\":{\"seconds\":" + (Main.GameUpdateCount - _since) / 60 + ",\"spawned_world\":" + _spawned + ",\"spawned_near\":" + _near + ",\"picked_self\":" + _pickedSelf + ",\"picked_pass\":" + _pickedPass
				+ ",\"vanished_near\":" + _vanished + ",\"skipped\":" + _skipped + ",\"runs\":" + _runs + ",\"run_cells\":" + (int)_runCells + ",\"run_seconds\":" + _runTicks / 60 + ",\"hits_while_running\":" + _hits + "}"
				+ ",\"on_ground\":[" + string.Join(",", ground) + "]"
				+ ",\"log\":[" + string.Join(",", _log.TakeLast(15).Select(s => "\"" + HttpServerSystem.JsonEscPublic(s) + "\"")) + "]}";
		}
	}

	public class StarPickupTag : GlobalItem
	{
		public override void OnSpawn(Item item, IEntitySource source)
		{
			if (item.type == ItemID.FallenStar) StarPickup.NoteSpawn(item);
		}

		public override bool OnPickup(Item item, Player player)
		{
			if (item.type == ItemID.FallenStar) StarPickup.NotePickup(item, player);
			return true;
		}
	}
}
