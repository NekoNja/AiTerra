using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.UI;

namespace AiTerra
{
	// 【开宝藏袋/匣子】(11-12 主播,准备打专家:boss 掉的是宝藏袋,要右键开)。
	// 不自动开(主播:"boss 结束不要自动开袋,让 agent 手动开,并且开之前检测背包容量")。
	// 开法就是原版右键:ItemSlot.TryOpenContainer(item, player) —— 宝藏袋/匣子/礼物/锁箱一个入口,扣数量、音效、联机同步都是原版的。
	// 东西从人身上掉出来再被捡进背包,背包放不下的留在地上,所以每开一个之前看空格:宝藏袋要 6 格、匣子 4 格、别的 3 格,不够就停
	// 背包里新多了宝藏袋只记一条 boss_bag 事件提醒 agent(带空格数),不替它开
	public static class OpenBags
	{
		const int StepTicks = 24;
		public static string Outcome = "idle", Reason = "", Last = "";
		static bool _running;
		static string _what = "boss";
		static int _max, _opened, _ticks;
		static readonly Dictionary<string, int> _names = new();
		public static bool IsRunning => _running;
		// 原版右键开容器(private)
		static readonly System.Reflection.MethodInfo TryOpen = typeof(ItemSlot).GetMethod("TryOpenContainer", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

		public static bool Kind(Item it, string what)
		{
			if (it == null || it.IsAir || it.favorited) return false;
			bool boss = ItemID.Sets.BossBag[it.type], crate = ItemID.Sets.IsFishingCrate[it.type];
			return what switch
			{
				"boss" => boss,
				"crates" or "crate" => crate,
				_ => boss || crate || ItemID.Sets.OpenableBag[it.type],
			};
		}

		// 开这一个至少要几个空格
		public static int NeedFree(Item it) => ItemID.Sets.BossBag[it.type] ? 6 : ItemID.Sets.IsFishingCrate[it.type] ? 4 : 3;

		public static int FreeSlots(Player p)
		{
			int n = 0;
			for (int i = 0; i < 50; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) n++;
			return n;
		}

		static int Find(Player p)
		{
			for (int i = 0; i < 58; i++) if (Kind(p.inventory[i], _what)) return i;
			return -1;
		}

		// 【11-28 克6:开袋一条龙】骑着坐骑时宠物存不了;袋子被原版自动收进虚空袋(背包满时)后 Find 找不到,要先 /void_bag withdraw,
		// 来回好几步。现在 /open_bags 自己做完:下坐骑(TryDismount)→ 背包里没有袋子就从虚空袋/宠物里取出来(StartFetch,取之前背包 10~49 没空格先腾 1 格)
		// → 空格不够就腾格子(BagRoom:虚空袋/宠物/旁边的箱子/扔垃圾)→ 开。每一步记进 steps(/open_bags {} 看)
		public static bool Start(string what, int max, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (_running) { why = "busy"; return false; }
			_what = string.IsNullOrWhiteSpace(what) ? "boss" : what.Trim().ToLowerInvariant();
			if (_what is not ("boss" or "crates" or "crate" or "all")) { why = "bad_what(boss|crates|all)"; return false; }
			_roomTries = 0; _waitRoom = false; _waitFetch = false; _fetchTries = 0; _fetchJob = ""; _fetchNote = ""; _busyWait = 0;
			_max = max; _opened = 0; _ticks = 0; _names.Clear(); _steps.Clear();
			// 0. 下坐骑:宠物(小鲸鱼)骑着坐骑一抱就放下,存/取都做不了
			if (p.mount.Active) { TryDismount(p, out string dn); Step(dn); }
			int slot = Find(p);
			int free = FreeSlots(p);
			if (slot < 0)
			{
				// 1. 背包里没有:虚空袋/宠物里有就先取出来
				int r = StartFetch(p, out string fw);
				if (r == 0) { why = "nothing_to_open" + StoredNote(p); Outcome = "failed"; Reason = why; return false; }
				if (r < 0) { why = fw; Outcome = "failed"; Reason = why; return false; }
			}
			else
			{
				int need = NeedFree(p.inventory[slot]);
				if (free < need)
				{
					// 11-21 D1:宝藏袋要 6 格、背包满了:先把杂物挪进虚空袋/宠物/够得着的箱子,腾完再开(Tick 里等)
					string rw = "";
					if (!ItemID.Sets.BossBag[p.inventory[slot].type] || !BagRoom.Start(p, need - free, out rw))
					{
						string rwNote = rw.Length > 0 ? ";自动腾不了:" + rw : "";
						why = $"inventory_full:开 {p.inventory[slot].Name} 要 {need} 个空格,现在只有 {free} 个{rwNote},先 tb_stash";
						Outcome = "failed"; Reason = why; return false;
					}
					_roomTries = 1; _waitRoom = true;
					Step("腾格子:" + BagRoom.Last);
				}
			}
			_running = true; Outcome = "running"; Last = "";
			Reason = _waitFetch ? _fetchNote : _waitRoom ? "先腾格子:" + BagRoom.Last : "";
			DiagLog.Write($"[bags] 开始开 {_what},空格 {free}" + (Reason.Length > 0 ? "," + Reason : ""));
			return true;
		}

		// 11-21 D1:等 BagRoom 腾格子;一次开袋最多腾 MaxRoomTries 回
		static bool _waitRoom;
		static int _roomTries;
		const int MaxRoomTries = 3;

		// ───── 11-28 克6:下坐骑、从虚空袋/宠物取袋子 ─────
		static bool _waitFetch;
		static int _fetchTries;
		static string _fetchJob = "", _fetchNote = "";
		const int MaxFetchTries = 4;
		static int _busyWait;
		const int BusyWaitMax = 900;
		// 这一次开袋做了哪几步(给 StatusJson 的 steps)
		static readonly List<string> _steps = new();
		static void Step(string s) { if (string.IsNullOrEmpty(s)) return; _steps.Add(s); DiagLog.Write("[bags] " + s); }

		// 悬在空中时,脚下这么多行以内有地面才下坐骑(掉十来格没有摔伤);再高就不下,宠物那一档跳过
		const int MaxDropRows = 12;

		// 下坐骑。返回 true = 现在没骑着了。note 写做了什么/为什么没下
		public static bool TryDismount(Player p, out string note)
		{
			note = "";
			if (p == null || !p.mount.Active) return true;
			int mt = p.mount.Type;
			int drop = GroundBelow(p, MaxDropRows, out bool lava);
			if (drop < 0 || lava)
			{
				note = lava ? $"骑着坐骑(#{mt}),脚下有岩浆,先不下" : $"骑着坐骑(#{mt})悬在空中,脚下 {MaxDropRows} 格内没有地面,先不下(落地后再发,或者 /broom_mode off)";
				return false;
			}
			p.mount.Dismount(p);
			note = $"下坐骑(#{mt}){(drop > 0 ? $",离地 {drop} 格掉下去" : "")}";
			return !p.mount.Active;
		}

		// 脚底往下第几行有能站的地面(实心块/平台),没有 -1;路上有岩浆 lava=true
		static int GroundBelow(Player p, int maxRows, out bool lava)
		{
			lava = false;
			int x0 = (int)(p.position.X / 16f), x1 = (int)((p.position.X + p.width - 1) / 16f);
			int y0 = (int)((p.position.Y + p.height) / 16f);
			for (int dy = 0; dy <= maxRows; dy++)
				for (int x = x0; x <= x1; x++)
				{
					int y = y0 + dy;
					if (!WorldGen.InWorld(x, y)) continue;
					var t = Main.tile[x, y];
					if (t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava) lava = true;
					if (t.HasTile && !t.IsActuated && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType])) return dy;
				}
			return -1;
		}

		// 背包 10~49 格空格(虚空袋/宠物取东西只往这里放)
		static int FreeMain(Player p)
		{
			int n = 0;
			for (int i = 10; i < 50 && i < p.inventory.Length; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) n++;
			return n;
		}

		// 虚空袋/宠物里要开的那种袋子:(来源 void/pet, type, 一共几个)。没有返回 (null,0,0)
		static (string src, int type, int count) FindStored(Player p)
		{
			if (p.bank4?.item != null)
				foreach (var it in p.bank4.item.Take(40))
					if (Kind(it, _what)) return ("void", it.type, p.bank4.item.Take(40).Where(b => b != null && !b.IsAir && b.type == it.type).Sum(b => b.stack));
			if (p.bank?.item != null)
				foreach (var it in p.bank.item.Take(40))
					if (Kind(it, _what)) return ("pet", it.type, p.bank.item.Take(40).Where(b => b != null && !b.IsAir && b.type == it.type).Sum(b => b.stack));
			return (null, 0, 0);
		}

		// 背包里没袋子时说一句虚空袋/宠物里也没有(以前只回 nothing_to_open,看不出袋子是不是被收进虚空袋了)
		static string StoredNote(Player p) => ":背包、虚空袋、宠物里都没有" + (_what == "boss" ? "宝藏袋" : _what is "crates" or "crate" ? "匣子" : "能开的袋子/匣子");

		// 从虚空袋/宠物把袋子取回背包。1 = 起了一个活(取袋子或先腾 1 格,Tick 里等);0 = 哪里都没有;-1 = 有但取不出来(why)
		static int StartFetch(Player p, out string why)
		{
			why = "";
			var (src, type, n) = FindStored(p);
			if (src == null) return 0;
			string where = src == "void" ? "虚空袋" : "宠物";
			string label = $"{Lang.GetItemNameValue(type)}x{n}";
			if (_fetchTries >= MaxFetchTries) { why = $"{where}里还有 {label},取了 {_fetchTries} 回没取出来:{_fetchNote}"; return -1; }
			// 取出来要背包 10~49 有一格空的
			if (FreeMain(p) == 0)
			{
				string rw = "";
				if (_roomTries < MaxRoomTries && BagRoom.Start(p, 1, out rw))
				{
					_roomTries++; _waitRoom = true;
					Step($"{where}里有 {label},背包 10~49 没空格,先腾 1 格:{BagRoom.Last}");
					return 1;
				}
				why = $"inventory_full:{where}里有 {label},背包 10~49 格没空位取不出来" + (rw.Length > 0 ? ";自动腾不了:" + rw : "") + ",先 tb_stash 或 /home_stash";
				return -1;
			}
			// 11-28 实测:开袋掉的钱触发"背包满存宠物",宠物存钱罐正开着时 VoidBag/PetBank 都会拒绝 → 以前直接报失败。
			// 现在先等它们关上(最多 BusyWaitMax 帧),不算一次取袋子
			if (VoidBag.IsRunning || PetBank.IsRunning)
			{
				if (_busyWait >= BusyWaitMax) { why = $"{where}里有 {label},取不出来:等了 {BusyWaitMax / 60} 秒,{(PetBank.IsRunning ? "宠物存钱罐" : "虚空袋")}还开着"; _fetchNote = why; return -1; }
				_fetchJob = "busy"; _waitFetch = true;
				_fetchNote = $"{where}里有 {label},{(PetBank.IsRunning ? "宠物存钱罐" : "虚空袋")}正开着(别的活在存取),等它关上再取";
				Step(_fetchNote);
				return 1;
			}
			bool ok;
			string w;
			if (src == "void")
			{
				if (!VoidBag.Has(p)) { why = $"{where}里有 {label},可是背包里没有虚空袋,打不开它:" + VoidBag.NoBagWhy; return -1; }
				ok = VoidBag.Start("withdraw", "", 0, "", out w, need: new Dictionary<int, int> { [type] = n });
			}
			else
			{
				if (p.mount.Active && !TryDismount(p, out string dn)) { why = $"{where}里有 {label},{dn},宠物取不了"; return -1; }
				ok = PetBank.Start("withdraw", "", 0, "", out w, onlyType: type);
			}
			_fetchTries++;
			if (!ok) { why = $"{where}里有 {label},取不出来:{w}"; _fetchNote = why; return -1; }
			_fetchJob = src; _waitFetch = true;
			_fetchNote = $"先从{where}取出 {label}";
			Step(_fetchNote);
			return 1;
		}

		public static void Stop(string why)
		{
			if (!_running) return;
			Finish(_opened > 0 ? "done" : "stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_running = false; Outcome = outcome; Reason = reason;
			Last = $"开了 {_opened} 个:" + string.Join("、", _names.Select(kv => $"{kv.Key}x{kv.Value}"));
			DiagLog.Write($"[bags] {outcome} {reason} {Last}");
		}

		public static void Tick()
		{
			Watch();
			if (!_running) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (_waitRoom)
			{
				if (BagRoom.Busy) return;
				_waitRoom = false;
				DiagLog.Write($"[bags] 腾格子完了:{BagRoom.Result()},空格 {FreeSlots(p)}");
			}
			// 11-28 克6:等虚空袋/宠物把袋子取出来
			if (_waitFetch && _fetchJob == "busy")
			{
				if (VoidBag.IsRunning || PetBank.IsRunning) { _busyWait++; return; }
				_waitFetch = false; _fetchJob = "";
				DiagLog.Write("[bags] 存钱罐/虚空袋关了,接着取袋子");
			}
			if (_waitFetch)
			{
				if (_fetchJob == "void" ? VoidBag.IsRunning : PetBank.IsRunning) return;
				_waitFetch = false;
				string res = _fetchJob == "void" ? $"虚空袋 {VoidBag.Outcome} {VoidBag.Reason} {VoidBag.Last}" : $"宠物 {PetBank.Outcome} {PetBank.Reason} {PetBank.Last}";
				_fetchNote = "取袋子:" + res.Trim();
				Step(_fetchNote);
			}
			// 一个一个开,中间留几帧让掉出来的东西捡进背包,也看得清
			if (++_ticks < StepTicks || p.itemAnimation > 0) return;
			_ticks = 0;
			if (_max > 0 && _opened >= _max) { Finish("done", ""); return; }
			int slot = Find(p);
			if (slot < 0)
			{
				// 背包里的开完了(或者一开始就没有):虚空袋/宠物里还有就接着取出来开
				int r = StartFetch(p, out string fw);
				if (r > 0) { Reason = _waitFetch ? _fetchNote : "先腾格子:" + BagRoom.Last; return; }
				if (r < 0) { Finish(_opened > 0 ? "done" : "failed", fw); return; }
				Finish(_opened > 0 ? "done" : "failed", _opened > 0 ? "" : "nothing_to_open" + StoredNote(p));
				return;
			}
			var it = p.inventory[slot];
			int need = NeedFree(it), free = FreeSlots(p);
			if (free < need)
			{
				// 11-21 D1:宝藏袋先自动腾格子(最多 MaxRoomTries 回),腾不了再停,说清卡在哪
				string rw = "";
				if (ItemID.Sets.BossBag[it.type] && _roomTries < MaxRoomTries && BagRoom.Start(p, need - free, out rw))
				{
					_roomTries++; _waitRoom = true; Reason = "先腾格子:" + BagRoom.Last;
					DiagLog.Write($"[bags] {it.Name} 要 {need} 格剩 {free},第 {_roomTries} 回腾格子:{BagRoom.Last}");
					return;
				}
				if (ItemID.Sets.BossBag[it.type] && rw.Length == 0 && _roomTries >= MaxRoomTries) rw = $"已经腾了 {_roomTries} 回还不够(自动拾取又捡满了?)";
				Finish(_opened > 0 ? "done" : "failed", $"inventory_full:还剩 {it.Name} 没开(要 {need} 空格,剩 {free})" + (rw.Length > 0 ? ";自动腾不了:" + rw : "") + ",先 tb_stash 再开");
				return;
			}
			string name = it.Name;
			int before = it.stack;
			if (TryOpen == null) { Finish("failed", "原版 ItemSlot.TryOpenContainer 找不到"); return; }
			TryOpen.Invoke(null, new object[] { it, p });
			// 锁箱没钥匙这类:原版直接 return,数量不变
			if (p.inventory[slot].type == it.type && p.inventory[slot].stack >= before && !it.IsAir)
			{
				Finish(_opened > 0 ? "done" : "failed", $"{name} 开不了(锁箱要钥匙?)");
				return;
			}
			_opened++;
			_names[name] = _names.GetValueOrDefault(name) + 1;
		}

		// ── 提醒:背包里的宝藏袋变多了 ──
		static int _lastBags = -1;
		static uint _nextWatch;

		static void Watch()
		{
			if (Main.GameUpdateCount < _nextWatch) return;
			_nextWatch = Main.GameUpdateCount + 120;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			int bags = 0;
			var names = new List<string>();
			for (int i = 0; i < 58; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || !ItemID.Sets.BossBag[it.type]) continue;
				bags += it.stack;
				names.Add(it.Name);
			}
			// 11-28:正在开袋时(从虚空袋/宠物取出来的)不算"新拿到袋子",不推 boss_bag
			if (_lastBags >= 0 && bags > _lastBags && !_running)
			{
				int free = FreeSlots(p);
				EventBus.Emit("boss_bag", "{\"bags\":" + bags + ",\"names\":[" + string.Join(",", names.Select(n => "\"" + HttpServerSystem.JsonEscPublic(n) + "\"")) + "],\"inventory_free\":" + free
					+ ",\"hint\":\"" + HttpServerSystem.JsonEscPublic(free >= 6 ? "POST /open_bags 开" : "背包空格不够;POST /open_bags 会先把杂物(方块/墙/时装/墓碑)挪进虚空袋/宠物/旁边箱子再开,都存不下就扔明显的垃圾(墓碑/普通方块/淘汰的旧装备),还不够再 tb_stash") + "\"}");
				DiagLog.Write($"[bags] 背包里宝藏袋 {_lastBags}→{bags},空格 {free}");
			}
			_lastBags = bags;
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder("{\"ok\":true,\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(_running ? "true" : "false")
				.Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\",\"last\":\"").Append(HttpServerSystem.JsonEscPublic(Last)).Append('"')
				// 11-28 克6:这一次(或上一次)开袋自己做了哪几步:下坐骑、腾格子、从虚空袋/宠物取袋子
				.Append(",\"steps\":[").Append(string.Join(",", _steps.Select(s => "\"" + HttpServerSystem.JsonEscPublic(s) + "\""))).Append(']');
			if (p != null)
			{
				// 虚空袋/宠物里收着的、能开的(/open_bags 会先取出来再开)
				var stored = new List<string>();
				if (p.bank4?.item != null) foreach (var it in p.bank4.item.Take(40)) if (Kind(it, "all")) stored.Add("{\"in\":\"void_bag\",\"name\":\"" + HttpServerSystem.JsonEscPublic(it.Name) + "\",\"stack\":" + it.stack + "}");
				if (p.bank?.item != null) foreach (var it in p.bank.item.Take(40)) if (Kind(it, "all")) stored.Add("{\"in\":\"pet\",\"name\":\"" + HttpServerSystem.JsonEscPublic(it.Name) + "\",\"stack\":" + it.stack + "}");
				sb.Append(",\"stored\":[").Append(string.Join(",", stored)).Append(']');
				sb.Append(",\"mounted\":").Append(p.mount.Active ? "true" : "false");
				sb.Append(",\"inventory_free\":").Append(FreeSlots(p)).Append(",\"openable\":[");
				bool first = true;
				for (int i = 0; i < 58; i++)
				{
					var it = p.inventory[i];
					if (!Kind(it, "all")) continue;
					if (!first) sb.Append(',');
					first = false;
					sb.Append("{\"slot\":").Append(i).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(it.Name)).Append("\",\"stack\":").Append(it.stack)
						.Append(",\"kind\":\"").Append(ItemID.Sets.BossBag[it.type] ? "boss" : ItemID.Sets.IsFishingCrate[it.type] ? "crate" : "other").Append("\",\"need_free\":").Append(NeedFree(it)).Append('}');
				}
				sb.Append(']');
			}
			return sb.Append('}').ToString();
		}
	}

	// 【背包满了腾几格给宝藏袋】(11-21 D1,联机第七天:原版自动拾取把云块、木刺、时装、墓碑全捡进来,背包一晚上都满,
	// 宝藏袋捡不起、开不了(开要 6 格))。只挪不扔不卖,挪的是明摆着的杂物:
	//   · 只看背包 10~49 格,而且得是 /stash 规则本来就该存的(Stash.Storable:热键栏、收藏的、keep 规则、刚合成的、宝藏袋都不在里面)
	//   · 杂物 = 墓碑、时装、一堆以上的方块/墙(家具/工作站这种 frameImportant 的不算;钱币、弹药不算)
	//   · 墓碑/时装先走,再是不是合成材料的方块,矿这类合成材料最后;同一档先挪不值钱的
	// 去处按顺序:虚空袋 → 宠物(骑着坐骑时小鲸鱼一抱就放下,跳过)→ 站着够得着、有空格的箱子(不走路)
	// → 11-27 第 4 档:都存不下,扔明摆着的垃圾(见 TrashSlots;只扔不卖,扔在脚边 2 分钟不捡回来)。
	// 都是异步的:Start 起一个存放活就返回 true,调用方等 Busy 变 false 再数空格(扔垃圾当帧做完,Busy 直接是 false)
	public static class BagRoom
	{
		const int InvFrom = 10, InvEnd = 50, ChestReach = 8;
		static string _job = "";
		public static string Last = "";

		public static bool Busy => _job switch
		{
			"void" => VoidBag.IsRunning,
			"pet" => PetBank.IsRunning,
			"chest" => Stash.IsRunning,
			_ => false,
		};

		// 上一回腾完的结果(给日志)
		public static string Result() => _job switch
		{
			"void" => $"虚空袋 {VoidBag.Outcome} {VoidBag.Reason}".TrimEnd(),
			"pet" => $"宠物 {PetBank.Outcome} {PetBank.Reason}".TrimEnd(),
			"chest" => $"箱子 {Stash.Outcome} {Stash.Reason}".TrimEnd(),
			"drop" => Last,   // 11-27:扔垃圾是当帧做完的
			_ => "",
		};

		// 0 = 墓碑/时装,1 = 普通方块/墙,2 = 是合成材料的方块(矿、沙这类),-1 = 不是杂物
		static int Tier(Item it)
		{
			if (it == null || it.IsAir || it.favorited || it.IsACoin || it.ammo > 0) return -1;
			if (it.type < ItemID.Sets.BossBag.Length && ItemID.Sets.BossBag[it.type]) return -1;
			if (it.createTile == TileID.Tombstones) return 0;
			if (it.vanity) return 0;
			if (it.stack <= 1) return -1;
			bool wall = it.createWall > 0;
			bool block = it.createTile >= 0 && it.createTile < Main.tileFrameImportant.Length && !Main.tileFrameImportant[it.createTile];
			if (!wall && !block) return -1;
			return SellPolicy.IsCraftMaterial(it) ? 2 : 1;
		}

		public static List<int> JunkSlots(Player p) =>
			Stash.Storable(p, "").Where(i => i >= InvFrom && i < InvEnd && Tier(p.inventory[i]) >= 0)
				.OrderBy(i => Tier(p.inventory[i]))
				.ThenBy(i => (long)System.Math.Max(0, p.inventory[i].value) * p.inventory[i].stack)
				.ToList();

		// 11-28 克6:杂物以外、按 /stash 规则本来就该存的格(背包 10~49),不值钱的在前。宝藏袋/匣子/能开的袋子、虚空袋本身、
		// 药水袋旗帜盒、收藏的、钱币都不挪(Storable 已经挡了大部分,这里再兜一层)
		static List<int> SpareSlots(Player p, List<int> junk)
		{
			var skip = new HashSet<int>(junk);
			return Stash.Storable(p, "").Where(i => i >= InvFrom && i < InvEnd && !skip.Contains(i) && p.inventory[i] is { IsAir: false } it
					&& !it.favorited && !it.IsACoin && !VoidBag.IsBagItself(it) && !ImproveBags.IsContainer(it)
					&& !(it.type < ItemID.Sets.BossBag.Length && (ItemID.Sets.BossBag[it.type] || ItemID.Sets.OpenableBag[it.type] || ItemID.Sets.IsFishingCrate[it.type])))
				.OrderBy(i => (long)System.Math.Max(0, p.inventory[i].value) * p.inventory[i].stack)
				.ToList();
		}

		// 【11-28 单人实测返工:最后一档"留着备用"的】鱼背包有 珍珠沙块×89、沙块×11、木材/红木/阴森木、凝胶×113,差 1 格开不了袋:
		// 存箱规则故意留着它们 —— 沙、凝胶算弹药(沙枪/火焰喷射器)、木材是盖房材料(Stash.Keep),所以上面两档都不挪。
		// 开袋差格子时退一步:手上没有用它的武器的弹药(KeepList.InUseAmmo 为假)、木材(最大那一堆留着)也可以挪进虚空袋/宠物。
		// 土块、石块(寻路垫块)、平台、火把、绳子、药水、鱼饵照旧不动
		static List<int> SoftSlots(Player p, HashSet<int> skip)
		{
			int bigWood = -1, most = 0;
			for (int i = 0; i < InvEnd && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false } w && CraftCoordinator.IsWood(w.type) && w.stack > most) { most = w.stack; bigWood = i; }
			var list = new List<int>();
			for (int i = InvFrom; i < InvEnd && i < p.inventory.Length; i++)
			{
				if (skip.Contains(i) || i == bigWood) continue;
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.favorited || it.IsACoin || KeepList.Category(it) != null || KeepList.IsLunarMaterial(it)) continue;
				if (it.type is ItemID.DirtBlock or ItemID.StoneBlock || it.bait > 0 || it.healLife > 0 || it.healMana > 0) continue;
				bool unusedAmmo = it.ammo > 0 && !it.notAmmo && !KeepList.InUseAmmo(p, it);
				if (unusedAmmo || CraftCoordinator.IsWood(it.type)) list.Add(i);
			}
			return list.OrderBy(i => (long)System.Math.Max(0, p.inventory[i].value) * p.inventory[i].stack).ToList();
		}

		// 背包 10~49 格里挡着的(不是杂物的)前几种,腾不了时报出来
		public static string Blockers(Player p)
		{
			var names = new Dictionary<string, int>();
			for (int i = InvFrom; i < InvEnd && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir) continue;
				names[it.Name] = names.GetValueOrDefault(it.Name) + 1;
			}
			return string.Join("、", names.OrderByDescending(kv => kv.Value).Take(8).Select(kv => kv.Value > 1 ? $"{kv.Key}({kv.Value}格)" : kv.Key))
				+ (names.Count > 8 ? $" 等 {names.Count} 种" : "");
		}

		static string Names(Player p, List<int> slots) =>
			string.Join("、", slots.Select(i => $"{p.inventory[i].Name}x{p.inventory[i].stack}"));

		// 腾 k 格。true = 起了一个存放活(等 Busy);false = 腾不了,why 说卡在哪
		public static bool Start(Player p, int k, out string why)
		{
			why = "";
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (k <= 0) { why = "不用腾"; return false; }
			if (Busy || VoidBag.IsRunning || PetBank.IsRunning || Stash.IsRunning || HomeStash.IsRunning || SellJob.IsRunning)
			{ why = "虚空袋/宠物/存箱正被别的活占着"; return false; }
			var junk = JunkSlots(p);
			// 【11-28 克6:杂物不够时,"本来就该存的"也挪进虚空袋/宠物】以前只挪方块/墙/时装/墓碑,背包里全是装备材料时一格都腾不出,
			// 克只能手动丢泥块/粘土/铅矿。虚空袋和宠物都跟着人走,挪进去不算丢:/stash 规则本来就该存的(Stash.Storable:
			// 快捷栏、收藏、keep、魂/钥匙/召唤物、法表前几名武器、四柱碎片、药水弹药、宝藏袋都不在里面)按不值钱的先挪。
			// 只进虚空袋/宠物;旁边的箱子、扔垃圾两档照旧只认杂物/垃圾
			var spare = SpareSlots(p, junk);
			// 11-28 返工:再退一步,没在用的弹药(沙、凝胶……)和木材(最大那堆留着),见 SoftSlots
			var soft = SoftSlots(p, new HashSet<int>(junk.Concat(spare)));
			if (junk.Count == 0 && spare.Count == 0 && soft.Count == 0)
			{
				// 11-27:没有能挪的杂物,看看有没有能扔的旧装备(淘汰的工具护甲、纪念章)
				var none = new List<string> { "背包 10~49 格里没有明摆着的杂物(方块/墙/时装/墓碑),也没有按存箱规则该存的东西,占着的是:" + Blockers(p) };
				if (DropTrash(p, k, none)) return true;
				why = string.Join(";", none) + ";" + Advice(p);
				return false;
			}
			var cand = junk.Concat(spare).Concat(soft).ToList();
			var notes = new List<string>();
			// 1. 虚空袋
			if (VoidBag.Has(p))
			{
				int room = VoidBag.FreeSlots(p);
				var take = cand.Take(System.Math.Min(k, room)).ToList();
				if (take.Count == 0) notes.Add("虚空袋满了");
				else
				{
					string names = Names(p, take);
					if (VoidBag.Start("deposit", "", 0, "", out string w, slots: take)) return Began("void", $"把 {names} 存进虚空袋");
					notes.Add("虚空袋:" + w);
				}
			}
			else notes.Add("没有虚空袋");
			// 2. 宠物存钱罐(小鲸鱼骑着坐骑时抱不起来)。11-28 克6:先试着下坐骑(站在地上/离地不高才下,见 OpenBags.TryDismount)
			string dn = "";
			if (p.mount.Active && !OpenBags.TryDismount(p, out dn)) notes.Add(dn + ",宠物存不了");
			else if (PetBank.FindPet(p) == null) notes.Add(PetBank.HasPet(p) ? "宠物离太远" : "没带能存东西的宠物");
			else
			{
				if (dn.Length > 0) DiagLog.Write("[bagroom] " + dn);
				int room = PetBank.FreeSlots(p);
				var take = cand.Take(System.Math.Min(k, room)).ToList();
				if (take.Count == 0) notes.Add("宠物满了");
				else
				{
					string names = Names(p, take);
					if (PetBank.Start("deposit", "", 0, "", out string w, slots: take)) return Began("pet", $"把 {names} 存进宠物");
					notes.Add("宠物:" + w);
				}
			}
			// 3. 站着够得着的箱子(只放杂物:野外旁边的箱子不知道是谁的,装备材料别往里塞)
			if (junk.Count > 0)
			{
				var take = junk.Take(k).ToList();
				string names = Names(p, take);
				if (Stash.StartSlots(ChestReach, take, out string w)) return Began("chest", $"把 {names} 存进旁边的箱子");
				notes.Add("箱子:" + w);
			}
			// 4. 都存不下:扔掉明摆着的垃圾(11-27,见 TrashSlots)
			if (DropTrash(p, k, notes)) return true;
			why = string.Join(";", notes) + ";" + Advice(p);
			return false;
		}

		// ───── 11-27 day12 克 bug 9:背包、宠物、虚空袋全满,宝藏袋开不了 ─────
		// 石巨人后 open_bags 报"要 6 空格,剩 5;自动腾不了:虚空袋满了;宠物满了;箱子:no_chest_nearby",传回家 /stash 才开完;
		// 宠物里堆的是精金胸甲、夜视头盔、深度计×2、石块、花岗岩这类旧杂物。加第 4 档:存都存不下时把【明摆着的垃圾】扔在脚边
		// (InventoryDrop:联机走原版 DropSelectedItem,2 分钟内、25 格内自动拾取不捡回来,要捡回来 /loot_go 点名)。垃圾只认:
		//   0 墓碑;1 土石类普通方块(白名单 JunkBlocks:土、石、黑檀石、猩红石、珍珠石、灰烬、泥、雪、冰、大理石、花岗岩、沙岩……;
		//     木材、黏土、蛛网、沙、矿、墙都不扔),身上最大那堆留着(寻路垫块、搭桥要用);
		//   2 出售策略(SellPolicy.Why)判成 时装 / 纪念章 / 淘汰的镐斧锤钓竿 / 淘汰的护甲 的。
		// 都先过 /stash 的"留在身上"规则(Stash.Storable:热键栏、收藏、keep、魂/钥匙/召唤物、刚合成的、在用的武器和弹药、药水……都不在里面)。
		// 第 2 档另外不扔 RecentPickTicks(20 分钟)内捡到的种类(刚开袋/刚打 boss 拿到的东西还没来得及看);墓碑和普通方块不看这条
		public const uint RecentPickTicks = 60 * 60 * 20;
		static readonly Dictionary<int, uint> _picked = new();
		public static void NotePicked(int type) { if (type > 0) _picked[type] = Main.GameUpdateCount; }
		public static void ClearPicked() => _picked.Clear();
		static bool RecentlyPicked(int type) => _picked.TryGetValue(type, out uint t) && Main.GameUpdateCount - t < RecentPickTicks;

		// 普通方块只认这张白名单(挖矿/狩猎路上原版自己吸进来的土石类)。木材、黏土、蛛网、沙(沙是弹药)、玻璃、墙这些
		// 要么是合成/建造材料、要么是施工器会用的,一概不扔
		static readonly HashSet<int> JunkBlocks = new()
		{
			ItemID.DirtBlock, ItemID.StoneBlock, ItemID.EbonstoneBlock, ItemID.CrimstoneBlock, ItemID.PearlstoneBlock,
			ItemID.AshBlock, ItemID.MudBlock, ItemID.SiltBlock, ItemID.SlushBlock, ItemID.SnowBlock,
			ItemID.IceBlock, ItemID.PurpleIceBlock, ItemID.PinkIceBlock, ItemID.RedIceBlock, ItemID.Marble, ItemID.Granite,
			ItemID.Sandstone, ItemID.HardenedSand, ItemID.CorruptHardenedSand, ItemID.CrimsonHardenedSand,
			ItemID.CorruptSandstone, ItemID.CrimsonSandstone, ItemID.HallowHardenedSand, ItemID.HallowSandstone,
		};

		static bool PlainBlock(Item it) => it != null && !it.IsAir && JunkBlocks.Contains(it.type);

		static readonly HashSet<string> TrashReasons = new() { "时装", "纪念章", "淘汰的镐", "淘汰的斧", "淘汰的锤", "淘汰的钓竿", "淘汰的护甲" };

		// 0 墓碑 / 1 土石类普通方块 / 2 时装纪念章淘汰工具护甲;-1 不是垃圾
		static int TrashTier(Player p, Item it)
		{
			if (it == null || it.IsAir || it.favorited || it.IsACoin || it.ammo > 0) return -1;
			if (it.type < ItemID.Sets.BossBag.Length && (ItemID.Sets.BossBag[it.type] || ItemID.Sets.OpenableBag[it.type])) return -1;
			if (VoidBag.IsBagItself(it) || ImproveBags.IsContainer(it)) return -1;
			if (it.createTile == TileID.Tombstones) return 0;
			if (PlainBlock(it)) return 1;
			if (SellPolicy.Why(p, it) is { } w && TrashReasons.Contains(w) && !RecentlyPicked(it.type) && !SellPolicy.RecentlyObtained(it.type)) return 2;
			return -1;
		}

		// 能扔的格(背包 10~49),先墓碑、再土石方块、再旧装备;同档先扔不值钱的。最大那堆土石方块留着(背包 0~49 里数)
		public static List<int> TrashSlots(Player p)
		{
			int keep = -1, most = 0;
			for (int i = 0; i < InvEnd && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (PlainBlock(it) && it.stack > most) { most = it.stack; keep = i; }
			}
			return Stash.Storable(p, "").Where(i => i >= InvFrom && i < InvEnd && i != keep && TrashTier(p, p.inventory[i]) >= 0)
				.OrderBy(i => TrashTier(p, p.inventory[i]))
				.ThenBy(i => (long)System.Math.Max(0, p.inventory[i].value) * p.inventory[i].stack)
				.ToList();
		}

		static bool DropTrash(Player p, int k, List<string> notes)
		{
			var trash = TrashSlots(p);
			if (trash.Count == 0) { notes.Add("也没有能扔的明显垃圾(墓碑/土石方块/时装/纪念章/淘汰的工具护甲;最大那堆土石留着,20 分钟内捡到的旧装备不算)"); return false; }
			var dropped = new List<string>();
			string fail = null;
			foreach (int s in trash.Take(k))
			{
				var it = p.inventory[s];
				string nm = $"{it.Name}x{it.stack}";
				var (st, body) = InventoryDrop.Drop(s, null, allowFavorited: false, allowBuilding: true);
				if (st == 200) dropped.Add(nm);
				else { fail = body; break; }
			}
			if (dropped.Count == 0) { notes.Add("扔垃圾没成:" + fail); return false; }
			return Began("drop", $"存不下了,把垃圾 {string.Join("、", dropped)} 扔在脚边(2 分钟内不自动捡回来,要回来用 /loot_go)");
		}

		// 腾不了时给 agent 的建议:回家存、身上还能扔什么、宠物里堆着的旧东西
		public static string Advice(Player p)
		{
			var tips = new List<string> { "可以 /home_stash 回家存箱(或 tb_stash)再开" };
			var petJunk = new Dictionary<string, int>();
			if (p.bank?.item != null)
				foreach (var it in p.bank.item.Take(40))
				{
					if (it == null || it.IsAir || it.IsACoin || BuffStations.Is(it)) continue;
					if (it.createTile == TileID.Tombstones || PlainBlock(it) || SellPolicy.Why(p, it) != null)
						petJunk[it.Name] = petJunk.GetValueOrDefault(it.Name) + it.stack;
				}
			if (petJunk.Count > 0)
				tips.Add("宠物里的旧东西 " + string.Join("、", petJunk.Take(6).Select(kv => kv.Value > 1 ? $"{kv.Key}x{kv.Value}" : kv.Key))
					+ (petJunk.Count > 6 ? $" 等 {petJunk.Count} 种" : "") + " 可以 /pet_bank withdraw 取出来 /sell 卖掉或 /drop 扔掉,给宠物腾位置");
			return string.Join(";", tips);
		}

		static bool Began(string job, string what)
		{
			_job = job; Last = what;
			DiagLog.Write("[bagroom] " + what);
			return true;
		}
	}

	// 11-27 day12 克 bug 9:记下本机人物捡起来的种类和时间(宝藏袋/宝匣开出来的东西原版也是掉在人身上再捡进包),
	// BagRoom 扔旧装备时 20 分钟内捡到的不扔
	public class BagRoomPickupTag : Terraria.ModLoader.GlobalItem
	{
		public override bool OnPickup(Item item, Player player)
		{
			if (item != null && player != null && player.whoAmI == Main.myPlayer && Main.netMode != NetmodeID.Server) BagRoom.NotePicked(item.type);
			return true;
		}
	}

	public class BagRoomSystem : Terraria.ModLoader.ModSystem
	{
		public override void OnWorldUnload() => BagRoom.ClearPicked();
	}
}
