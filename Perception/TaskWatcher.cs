using System;
using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 眼 B 路的第二半:任务和世界的「状态跳变」变成事件。
	//
	// PerceptionDiff 管的是人能感觉到的事(掉血、来怪、天黑)。这里管的是 agent 自己发出去的活
	// 什么时候结束、为什么结束,以及几件不盯着就会漏的事:死了/复活、Boss 来了/没了、NPC 入住、
	// 背包快满、捡到了什么、快天黑、游戏刚从暂停里回来。
	//
	// 不改任何任务类:每帧读它们的 Outcome/Reason 静态量,变了就发。加一个任务 = 表里加一行。
	public static class TaskWatcher
	{
		readonly struct Task
		{
			public readonly string Name;
			public readonly Func<string> Outcome;
			public readonly Func<string> Reason;
			public Task(string name, Func<string> outcome, Func<string> reason) { Name = name; Outcome = outcome; Reason = reason; }
		}

		static readonly Task[] Tasks =
		{
			// /smash_orb 发的单(11-22 起走 OrbBomb,心被包着会自己炸)按 OrbBomb 的结果报
			// 挖矿多目标 + 开箱子(MineMulti,11-26)跑着时报它:中间一段段 Harvest/开箱子收工不推,整单完了推一次
			new("harvest", () => MineMulti.Active ? MineMulti.Outcome : OrbBomb.ViaSmash ? OrbBomb.Outcome : Harvest.Outcome, () => MineMulti.Active ? MineMulti.Reason : OrbBomb.ViaSmash ? OrbBomb.Reason : Harvest.Reason),
			new("stash", () => Stash.Outcome, () => Stash.Reason),
			new("place_anywhere", () => PlaceAnywhere.Outcome, () => PlaceAnywhere.Reason),
			new("collect_treasure", () => MineMulti.Active ? "idle" : TreasureGrab.Outcome, () => TreasureGrab.Reason),
			new("build_house", () => HouseBuilder.Outcome, () => HouseBuilder.Reason),
			new("recall", () => Recall.Outcome, () => Recall.Reason),
			new("summon", () => SummonJob.Outcome, () => SummonJob.Reason),
			new("dd2", () => Dd2Defense.Outcome, () => Dd2Defense.Reason),
			// 12-03:/boss_loot go 那一单(腾格、再捡)没收尾前算 running,收尾时还有装不下的报 partial(BossLoot.LootGoOutcome)
			new("loot_go", () => BossLoot.LootGoOutcome, () => BossLoot.LootGoReason),
			new("clentaminate", () => Clentaminate.Outcome, () => Clentaminate.Reason),
			new("biome_build", () => BiomeBuild.Outcome, () => BiomeBuild.Reason),
			new("build_template", () => TemplateBuild.Outcome == "planned" ? "idle" : TemplateBuild.Outcome, () => TemplateBuild.Reason),
			new("fish", () => Fishing.Outcome, () => Fishing.Reason),
			new("catch_bait", () => BugCatch.Outcome, () => BugCatch.Reason),
			new("bomb_orb", () => OrbBomb.BombOutcome, () => OrbBomb.BombReason),
			new("pillar", () => PillarUp.Outcome, () => PillarUp.Reason),
			new("rope_ladder", () => RopeLadder.Outcome, () => RopeLadder.Reason),
			new("rope_down", () => RopeDown.Outcome, () => RopeDown.Reason),
			// 地狱直通车:跑着时 Outcome 是 travel/digging,这里统一报 running,结束(done/failed/stopped/lava)推 task_done
			// 11-24:帮挖(HellAssist)跑的也是 Hellevator,那一趟的结果由下面 hell_help 报,这一行不报(一件事别报两次)
			new("hellevator", () => Hellevator.Helper ? "idle" : Hellevator.IsRunning ? "running" : Hellevator.Outcome, () => Hellevator.Reason),
			new("bridge", () => BridgeBuilder.Outcome, () => BridgeBuilder.Reason),
			new("sky_road", () => SkyRoad.Outcome, () => SkyRoad.Reason),
			new("storage_room", () => StorageRoom.Outcome, () => StorageRoom.Reason),
			new("fish_farm", () => FishFarm.Outcome, () => FishFarm.Reason),
			new("excavate", () => Excavate.Outcome, () => Excavate.Reason),
			new("wof_summon", () => WofSummon.Outcome, () => WofSummon.Reason),
			new("wof_arena", () => WofArena.Outcome, () => WofArena.Reason),
			new("mine", () => MineCoordinator.Outcome, () => MineCoordinator.Reason),
			// 11-18:放不下/挖不动的说明(哪格被占、缺哪格支撑、附近哪能放、镐力够不够)跟着原因一起推
			new("item_use", () => ItemUseCoordinator.Outcome, () => ItemUseCoordinator.Detail.Length > 0 ? ItemUseCoordinator.Reason + ":" + ItemUseCoordinator.Detail : ItemUseCoordinator.Reason),
			new("place", () => PlaceAction.Outcome, () => PlaceAction.Detail.Length > 0 ? PlaceAction.Reason + ":" + PlaceAction.Detail : PlaceAction.Reason),
			new("settle", () => SettleAt.Outcome, () => SettleAt.Reason),
			new("hop_up", () => HopUp.Outcome, () => ""),
			new("drop", () => DropDown.Outcome, () => DropDown.Reason),
			new("walk_place", () => WalkPlace.Outcome, () => WalkPlace.Reason),
			new("place_walls", () => PlaceWalls.Outcome, () => PlaceWalls.Reason),
			new("platform_down", () => PlatformDown.Outcome, () => PlatformDown.Reason),
			new("angler", () => AnglerRun.Outcome, () => AnglerRun.Reason),
			new("angler_auto", () => AnglerAuto.Outcome, () => AnglerAuto.Reason),
			new("house_plan", () => HousePlan.Outcome, () => HousePlan.Reason),
			new("sell", () => SellJob.Outcome, () => SellJob.Reason),
			new("void_bag", () => VoidBag.Outcome, () => VoidBag.Reason),
			// 12-02 K8:agent 发的 /pet_bank(存满了现在报 partial/failed + 没存进的)
			new("pet_bank", () => PetBank.ByAgent ? (PetBank.IsRunning ? "running" : PetBank.Outcome) : "idle", () => PetBank.Reason),
			new("rescue_npc", () => RescueNpc.Outcome, () => RescueNpc.Reason),
			new("open_bags", () => OpenBags.Outcome, () => OpenBags.Reason),
			new("gem_farm", () => GemFarm.Outcome, () => GemFarm.Reason),
			new("arena_build", () => Arena.Outcome, () => Arena.Reason),
			// 11-10:盖床房、引世纪之花、右键祭坛(tb_wait types=spawn_house 之前等不到结束,干等满时间)
			new("spawn_house", () => SpawnHouse.Outcome, () => SpawnHouse.Reason),
			new("plantera_lure", () => PlanteraLure.Outcome, () => PlanteraLure.Reason),
			new("tile_use", () => TileUse.Outcome, () => TileUse.Reason),
			// 11-12 联机:把东西交给队友
			new("give", () => GiveJob.Outcome, () => GiveJob.Reason),
			new("receive", () => GiveJob.RecvOutcome, () => GiveJob.RecvReason),
			new("hell_help", () => HellAssist.Outcome, () => HellAssist.Reason),
			// 11-24 主播:"做完晶塔后就愣在原地,tb_wait 直接就是 110 秒"。这些任务以前做完不发 task_done,
			// 鱼 tb_wait 等不到结束只能等满。名字和发起它的接口路径一样(/pylon_place 也是 place_station)
			new("place_station", () => StationPlace.IsRunning ? "running" : StationPlace.Outcome, () => StationPlace.Reason),
			new("pylon_buy", () => PylonBuy.IsRunning ? "running" : PylonBuy.Outcome, () => PylonBuy.Reason),
			new("pylon_go", () => PylonTravel.IsRunning ? "running" : PylonTravel.Outcome, () => PylonTravel.Reason),
			new("reforge", () => ReforgeJob.IsRunning ? "running" : ReforgeJob.Outcome, () => ReforgeJob.Reason),
			new("shimmer_reroll", () => ShimmerReroll.IsRunning ? "running" : ShimmerReroll.Outcome, () => ShimmerReroll.Reason),
			new("home_stash", () => HomeStash.IsRunning ? "running" : HomeStash.Outcome, () => HomeStash.Reason),
			new("farm", () => Farm.IsRunning ? "running" : Farm.Outcome, () => Farm.Reason),
			new("chest_purge", () => ChestPurge.IsRunning ? "running" : ChestPurge.Outcome, () => ChestPurge.Reason),
			new("temple_mode", () => TempleMode.IsRunning ? "running" : TempleMode.Outcome, () => TempleMode.Reason),
			new("chillet_egg", () => ChilletEgg.IsRunning ? "running" : ChilletEgg.OutcomeNow, () => ChilletEgg.ReasonNow),
			new("meteor", () => Meteor.IsRunning ? "running" : Meteor.OutcomeNow, () => Meteor.ReasonNow),
			new("plant_trees", () => PlantTrees.IsRunning ? "running" : PlantTrees.OutcomeNow, () => PlantTrees.ReasonNow),
			// 11-24:睡觉等时间(/sleep)
			new("sleep", () => SleepJob.IsRunning ? "running" : SleepJob.Outcome, () => SleepJob.Reason),
		};

		static string[] _last;
		static bool _init;
		static bool _dead;
		static long _lastTickMs;
		// 场上的 boss,按"种类"记(世界吞噬怪的头/身/尾三种并成一个,血量是各节加起来)。
		// 11-14:以前每 10 帧扫一次、只认 n.boss(吞噬怪的节平时不是 boss,整场一条事件都没有);
		// 现在每 2 帧扫、加上 NPCID.Sets.ShouldBeCountedAsBoss,最后一只没了再发一条 boss_fight_end 总结
		static readonly Dictionary<int, (string name, int life, int lifeMax)> _bosses = new();
		// 11-23:打死/跑了只认硬证据(图鉴击杀数、公告、downed 标记),见 Perception/BossOutcome.cs
		static readonly Dictionary<int, BossOutcome.Track> _track = new();
		static readonly List<BossOutcome.Gone> _fight = new();
		static long _fightStartMs;
		static readonly HashSet<int> _town = new();
		static int _freeSlots = -1;
		static Dictionary<int, int> _counts;
		static readonly Dictionary<int, int> _gained = new();
		static long _gainedSince;
		static bool _duskWarned, _hpLow;
		// 低频扫描的分频:NPC 表 200 条,不用每帧扫
		const int ScanEvery = 2, InvEvery = 30, PickupFlushMs = 4000;
		const int DuskWarnTicks = 3600;   // 天黑前一个游戏小时(真实一分钟)

		public static void Reset()
		{
			_init = false;
			_bosses.Clear(); _town.Clear(); _gained.Clear(); _fight.Clear(); _track.Clear(); BossOutcome.ResetDowned();
			_counts = null; _freeSlots = -1; _dead = false; _duskWarned = false; _hpLow = false;
		}

		public static void Tick()
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			long now = EventBus.NowMs();
			if (!_init) Init(p, now);

			// 游戏暂停时这里根本不跑,所以只能在「回来的第一帧」补一条,顺带说停了多久
			if (_lastTickMs > 0 && now - _lastTickMs > 1500)
				EventBus.Emit("game_resumed", "{\"paused_ms\":" + (now - _lastTickMs) + "}");
			_lastTickMs = now;

			Tasks_(p);
			Life(p);
			if (Main.GameUpdateCount % ScanEvery == 0) Npcs(p);
			if (Main.GameUpdateCount % InvEvery == 0) Inventory(p, now);
			Clock(p);
		}

		static void Init(Player p, long now)
		{
			_init = true;
			_last = new string[Tasks.Length];
			for (int i = 0; i < Tasks.Length; i++) _last[i] = Safe(Tasks[i].Outcome);
			_dead = p.dead;
			_lastTickMs = now;
			_bosses.Clear(); _town.Clear();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active) continue;
				if (IsBoss(n)) AddTo(_bosses, n);
				if (n.townNPC) _town.Add(n.type);
			}
			_counts = Count(p);
			_freeSlots = Free(p);
			_gained.Clear(); _gainedSince = now;
			_duskWarned = !Main.dayTime || Main.time >= Main.dayLength - DuskWarnTicks;
			_hpLow = p.statLife * 100 < p.statLifeMax2 * 35;
		}

		static string Safe(Func<string> f) { try { return f() ?? ""; } catch { return ""; } }

		// 现在在跑的任务名(给 TeamStatus 报「在干什么」)。挖一格/用一下物品/跳一下这些是大任务里的零碎动作,
		// 有别的任务在跑时不报,省得队友看到一串 mine,item_use
		static readonly HashSet<string> Minor = new() { "mine", "item_use", "hop_up", "settle", "drop", "walk_place", "place", "place_anywhere" };
		public static List<string> Running()
		{
			var all = new List<string>();
			if (!_init || _last == null) return all;
			for (int i = 0; i < Tasks.Length && i < _last.Length; i++)
				if (_last[i] == "running") all.Add(Tasks[i].Name);
			var major = all.FindAll(n => !Minor.Contains(n));
			return major.Count > 0 ? major : all;
		}

		static void Tasks_(Player p)
		{
			for (int i = 0; i < Tasks.Length; i++)
			{
				string cur = Safe(Tasks[i].Outcome);
				string prev = _last[i];
				if (cur == prev) continue;
				_last[i] = cur;
				string name = Tasks[i].Name;
				if (cur == "running")
				{
					EventBus.Emit("task_started", "{\"task\":\"" + name + "\"}");
					continue;
				}
				// 没跑过就被重置成 idle 不算结束;其余任何离开 running 的跳变都是「这活完了」
				if (cur == "idle" && prev != "running") continue;
				if (prev != "running" && cur != "done") continue;
				string reason = Safe(Tasks[i].Reason);
				// 联机:原因里写着缺什么(或材料用完了),自动向队友要(Infra/Supply.cs)
				try { Supply.OnTaskDone(name, cur, reason); } catch { }
				EventBus.Emit("task_done", "{\"task\":\"" + name + "\",\"outcome\":\"" + HttpServerSystem.JsonEscPublic(cur)
					+ "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\",\"pos\":[" + Col(p) + "," + FeetRow(p) + "]}");
			}
		}

		static void Life(Player p)
		{
			if (p.dead != _dead)
			{
				_dead = p.dead;
				if (_dead) EventBus.Emit("died", "{\"respawn_s\":" + (p.respawnTimer / 60) + ",\"pos\":[" + Col(p) + "," + FeetRow(p) + "]}");
				else EventBus.Emit("respawned", "{\"pos\":[" + Col(p) + "," + FeetRow(p) + "],\"hp\":" + p.statLife + "}");
			}
			bool low = !p.dead && p.statLife * 100 < p.statLifeMax2 * 35;
			if (low && !_hpLow)
				EventBus.Emit("hp_low", "{\"hp\":" + p.statLife + ",\"max_hp\":" + p.statLifeMax2 + "}");
			_hpLow = low;
		}

		static void Npcs(Player p)
		{
			var cur = new Dictionary<int, (string name, int life, int lifeMax)>();
			var nearest = new Dictionary<int, NPC>();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active) continue;
				if (IsBoss(n))
				{
					int fam = Family(n.type);
					AddTo(cur, n);
					if (!nearest.TryGetValue(fam, out var o) || Vector2Dist(n.Center, p.Center) < Vector2Dist(o.Center, p.Center)) nearest[fam] = n;
				}
				else if (n.townNPC && !_town.Contains(n.type))
				{
					_town.Add(n.type);
					EventBus.Emit("npc_moved_in", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(n.FullName) + "\",\"type\":" + n.type + "}");
				}
			}
			long scanMs = EventBus.NowMs();
			if (cur.Count > 0 || _bosses.Count > 0 || _fight.Count > 0) BossOutcome.ScanDowned(scanMs);
			foreach (var kv in cur)
			{
				// 进世界时已经在场的(Init 里记进了 _bosses)也要有一份证据跟踪
				if (!_track.TryGetValue(kv.Key, out var tr)) _track[kv.Key] = BossOutcome.Begin(nearest[kv.Key]);
				else BossOutcome.Update(tr, nearest[kv.Key], scanMs);
				if (!_bosses.ContainsKey(kv.Key))
				{
					// 等总结的时候又来了一只:接着算同一场(_fight 里还有没发完/没总结的就不重开计时)
					if (_bosses.Count == 0 && _fight.Count == 0) _fightStartMs = scanMs;
					var n = nearest[kv.Key];
					EventBus.Emit("boss_spawned", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(kv.Value.name) + "\",\"type\":" + kv.Key
						+ ",\"life\":" + kv.Value.life + ",\"life_max\":" + kv.Value.lifeMax + ",\"dist_tiles\":" + (int)(Vector2Dist(n.Center, p.Center) / 16f) + "}");
				}
				// 吞噬怪越打节越多,血量上限按见过的最大值记
				int maxSeen = _bosses.TryGetValue(kv.Key, out var old) ? Math.Max(old.lifeMax, kv.Value.lifeMax) : kv.Value.lifeMax;
				_bosses[kv.Key] = (kv.Value.name, kv.Value.life, maxSeen);
			}
			if (_bosses.Count > cur.Count)
			{
				var gone = new List<int>();
				foreach (var kv in _bosses) if (!cur.ContainsKey(kv.Key)) gone.Add(kv.Key);
				foreach (int type in gone)
				{
					var (name, life, lifeMax) = _bosses[type];
					_bosses.Remove(type);
					// 11-23:以前「3 秒内有公告 || 血 ≤ 10%」就算打死,克眼剩 488 血天亮跑了被判成打死。
					// 现在先记下来,等硬证据(图鉴击杀数/公告/downed,最多 BossOutcome.GoneWaitMs)再发 boss_gone
					_track.TryGetValue(type, out var tr);
					_track.Remove(type);
					_fight.Add(BossOutcome.Leave(tr, name, type, life, lifeMax, scanMs));
				}
			}
			foreach (var g in _fight)
				if (BossOutcome.Poll(g, scanMs))
				{
					g.Emitted = true;
					EventBus.Emit("boss_gone", BossOutcome.GoneJson(g, _bosses.Count));
					if (g.Killed) LootSweep.NoteBigDrop(g.LastPos, g.Name);   // 11-28 G5:刚打死的一小段时间 /loot_go 半径放宽
					DiagLog.Write($"[boss] gone: {g.Name} killed={g.Killed} {(g.Killed ? g.Evidence : g.Reason)} life {g.Life}/{g.LifeMax}");
				}
			// 最后一只也没了、每只的 boss_gone 都发了:这一场打完了,发一条总结(给 agent 一个不用自己拼的"打完了/跑了")
			if (_bosses.Count == 0 && _fight.Count > 0 && _fight.TrueForAll(g => g.Emitted))
			{
				EventBus.Emit("boss_fight_end", BossOutcome.FightEndJson(_fight, _fightStartMs, p, Col(p), FeetRow(p)));
				_fight.Clear(); _fightStartMs = 0;
			}
		}

		// 原版"已被打败"公告到了(BossDefeat 调)。判定在 BossOutcome.Poll 里读 BossDefeat.LastDefeatMs/Name
		internal static void NoteDefeat(string name) { }

		// 世界吞噬怪头/身/尾并成一种
		static int Family(int type) => type is NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail ? NPCID.EaterofWorldsHead : type;

		static bool IsBoss(NPC n) =>
			n.boss || (n.type >= 0 && n.type < NPCID.Sets.ShouldBeCountedAsBoss.Length && NPCID.Sets.ShouldBeCountedAsBoss[n.type])
			|| n.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail;

		static void AddTo(Dictionary<int, (string name, int life, int lifeMax)> d, NPC n)
		{
			int fam = Family(n.type);
			if (d.TryGetValue(fam, out var o)) d[fam] = (o.name, o.life + Math.Max(0, n.life), o.lifeMax + n.lifeMax);
			else d[fam] = (fam == n.type ? n.FullName : Lang.GetNPCNameValue(fam), Math.Max(0, n.life), n.lifeMax);
		}
		static void Inventory(Player p, long now)
		{
			int free = Free(p);
			if (_freeSlots >= 0)
			{
				if (free == 0 && _freeSlots > 0) EventBus.Emit("inventory_full", "{\"free\":0}");
				else if (free <= 5 && _freeSlots > 5) EventBus.Emit("inventory_low", "{\"free\":" + free + "}");
			}
			_freeSlots = free;

			var counts = Count(p);
			if (_counts != null)
				foreach (var kv in counts)
				{
					_counts.TryGetValue(kv.Key, out int before);
					if (kv.Value > before) _gained[kv.Key] = _gained.GetValueOrDefault(kv.Key) + (kv.Value - before);
				}
			_counts = counts;
			if (_gained.Count > 0 && now - _gainedSince >= PickupFlushMs)
			{
				var sb = new StringBuilder("{\"items\":{");
				bool first = true;
				foreach (var kv in _gained)
				{
					if (!first) sb.Append(',');
					first = false;
					sb.Append('"').Append(HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(kv.Key))).Append("\":").Append(kv.Value);
				}
				sb.Append("},\"free\":").Append(free).Append('}');
				EventBus.Emit("picked_up", sb.ToString());
				_gained.Clear();
			}
			if (_gained.Count == 0) _gainedSince = now;
		}

		static void Clock(Player p)
		{
			if (!Main.dayTime) { _duskWarned = false; return; }
			if (!_duskWarned && Main.time >= Main.dayLength - DuskWarnTicks)
			{
				_duskWarned = true;
				EventBus.Emit("dusk_soon", "{\"seconds_real\":" + (int)((Main.dayLength - Main.time) / 60) + ",\"surface\":" + (p.ZoneOverworldHeight ? "true" : "false") + "}");
			}
		}

		static Dictionary<int, int> Count(Player p)
		{
			var d = new Dictionary<int, int>();
			for (int i = 0; i < 54 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir) continue;
				d[it.type] = d.GetValueOrDefault(it.type) + it.stack;
			}
			return d;
		}

		static int Free(Player p)
		{
			int free = 0;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				if (p.inventory[i] == null || p.inventory[i].IsAir) free++;
			return free;
		}

		static int Col(Player p) => (int)((p.position.X + p.width / 2f) / 16f);
		static int FeetRow(Player p) => (int)((p.position.Y + p.height - 1) / 16f);

		static float Vector2Dist(Microsoft.Xna.Framework.Vector2 a, Microsoft.Xna.Framework.Vector2 b)
		{
			float dx = a.X - b.X, dy = a.Y - b.Y;
			return (float)Math.Sqrt(dx * dx + dy * dy);
		}
	}
}
