using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;

namespace AiTerra
{
	// 【背包快满了回家存东西】(11-06 主播):回家 → 背包里该存的存进家里的箱子 → 把先前存在宠物(存钱罐)里的东西取出来,
	// 也放进家里的箱子 → 宠物空了(或者箱子放不下了)收工。钱币留在存钱罐里不动(买东西从存钱罐扣)。
	// 只编排:回城是 Recall(魔镜)或寻路(RecedingNav,远路自己会挑晶塔/传到队友),存箱是 Stash,宠物是 PetBank,每一步看它们的结果
	//
	// 【11-28 克7:魔镜回的是重生点,不一定是家】重生点在海边床 (116,278) 时,/home_stash 用魔镜把克送去了海边(家床在 (3145,308)),
	// 还在海边那个箱子 (127,277) 存了 12 格。现在先定"家"在哪(HomeTile),再看重生点是不是在家附近(SpawnIsHome):
	//   · 人已经在家附近:不回城,直接存;
	//   · 重生点在家:照旧魔镜回城(最快);
	//   · 重生点不在家:不用魔镜,寻路回家(RecedingNav 远路会比 晶塔 / 传到队友 / 魔镜 哪个省,魔镜那条按重生点算,自然不会选去海边)。
	// mirror 参数:auto(默认,上面这套)/ on(照旧一律魔镜)/ off(一律寻路)。home_x/home_y(或 home:[x,y])可以直接指定家
	public static class HomeStash
	{
		enum Ph { Idle, Recall, Walk, Stash, Unload, Done }
		static Ph _ph = Ph.Idle;
		static string _keep = "";
		static bool _all;   // 全存(11-12):不按"留在身上"的规则
		// 【只存点名的】(11-19 联机第五天 鱼 bug 3:想把快捷栏里的近战武器存回家,/stash 不动快捷栏回 nothing_to_store)。
		// 给了 only:回城后只存这几样(快捷栏里点名的也存),宠物里的东西不取出来存(别的一概不动),见 Stash.Start
		static string _only = "";
		static int _radius, _rounds, _fromPet, _storedRounds, _petWait;
		const int MaxRounds = 6, PetWaitTicks = 300;

		// 11-28 克7:家在哪、怎么回的
		static string _mirror = "auto", _homeSrc = "", _travel = "", _spawnNote = "";
		static int _homeX = -1, _homeY = -1, _walkTries;
		static bool _spawnHome;
		// 人离家这么近算"到家了";重生点离家这么近算"重生点在家"(家里的床、出生点、NPC 房子都在这一片)
		const int HomeNearCols = 40, HomeNearRows = 30, SpawnHomeCols = 60, SpawnHomeRows = 40;
		// 城镇 NPC 的家算成一片:左右这么多列、上下这么多行以内
		const int TownCols = 80, TownRows = 50;
		const int MaxWalkTries = 2;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Recall or Ph.Walk or Ph.Stash or Ph.Unload;
		// 12-02 鱼12:StashGuard 409 / /team doing 报阶段用(Recall/Walk/Stash/Unload)
		public static string PhaseName => _ph.ToString();

		// sell:存箱前先按出售策略卖(Stash 默认就卖)。11-28:以前 /home_stash 不认 {"sell":false},克在日记里写的 sell:false 其实没生效
		static bool _sell = true;

		// 场上活着的 boss(本体或蠕虫头);没有 null
		public static NPC LiveBoss()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n != null && n.active && n.boss && !n.friendly && n.life > 0) return n;
			}
			return null;
		}

		public static bool Start(string keep, int radius, out string why, bool all = false, string only = "", string mirror = "auto", int homeX = -1, int homeY = -1, bool sell = true, bool force = false)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : IsRunning ? "busy" : "";
			if (why.Length > 0) return false;
			// 【boss 在场不回家存箱】(12-05 克 #16:复活后发了 home_stash,存箱期间 /tp_mate 被 StashGuard 409,
			// 要先 /home_stash_stop 才传得回去,队友在场上少一个人)。boss 活着(哪里都算)就拒,带 force 照存
			if (!force && LiveBoss() is NPC lb)
			{
				why = $"boss_active:{lb.FullName} 还在场({lb.life}/{lb.lifeMax}),现在回家存箱队友少一个人;先 /tp_mate 回去打,打完再存。真要存加 \"force\":true";
				DiagLog.Write("[homestash] 不开工:" + why);
				return false;
			}
			_keep = keep ?? ""; _radius = radius <= 0 ? 40 : radius; _all = all; _only = only ?? "";
			_mirror = mirror is "on" or "off" ? mirror : "auto";
			_sell = sell;
			if (_only.Length > 0) DiagLog.Write($"[homestash] 只存点名的:{string.Join("|", Stash.SplitKeep(_only))}");
			_rounds = 0; _fromPet = 0; _storedRounds = 0; _petWait = 0; _walkTries = 0; _travel = ""; _petNote = "";
			Outcome = "running"; Reason = "";
			if (_keep.Length > 0) DiagLog.Write($"[homestash] keep 名单:{string.Join("|", Stash.SplitKeep(_keep))}");

			// 家在哪
			if (homeX >= 0 && homeY >= 0 && Predicates.InBounds(homeX, homeY)) { _homeX = homeX; _homeY = homeY; _homeSrc = "调用方给的 home"; }
			else
			{
				var home = HomeTile(p, out _homeSrc);
				_homeX = home.x; _homeY = home.y;
			}
			_spawnHome = SpawnIsHome(p, out _spawnNote);
			DiagLog.Write($"[homestash] 家 ({_homeX},{_homeY})({_homeSrc});{_spawnNote};mirror={_mirror}");

			// 1. 已经在家附近:直接存
			if (AtHome(p))
			{
				_travel = "already_home";
				DiagLog.Write($"[homestash] 人已经在家附近,不回城,直接存(半径 {_radius})");
				StashOnce(p);
				if (_ph == Ph.Done && Outcome == "failed") { why = Reason; return false; }
				return true;
			}
			// 2. 重生点在家(或者调用方要求 mirror:on):魔镜回城
			bool useMirror = _mirror == "on" || _mirror == "auto" && _spawnHome;
			if (useMirror)
			{
				if (Recall.Start(5, out why))
				{
					_travel = "mirror";
					_ph = Ph.Recall;
					DiagLog.Write($"[homestash] 开始:先魔镜回城,存箱半径 {_radius}");
					return true;
				}
				if (_mirror == "on") { Outcome = "failed"; Reason = "回不了城:" + why; return false; }
				DiagLog.Write($"[homestash] 魔镜回不了城({why}),改走回家");
			}
			else if (_mirror == "auto") DiagLog.Write($"[homestash] 重生点不在家,不用魔镜(会回到重生点),寻路回家");
			// 3. 寻路回家
			if (!StartWalk(p, out why)) { Outcome = "failed"; Reason = why; return false; }
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk) RecedingNav.Stop();
			Recall.Stop(why); Stash.Stop(why);
			Stash.ForceSlots.Clear();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
			Stash.ForceSlots.Clear();
			DiagLog.Write($"[homestash] 结束 {outcome} {reason} 从宠物取出 {_fromPet} 个,存箱 {_storedRounds} 轮");
		}

		// ───── 11-28 克7:家在哪 ─────

		// 家:① 录过的兴趣点「家」/home(/poi 录);② 有家的城镇 NPC 最密的那一片(取离那一片中心最近的那间房);③ 世界出生点。
		// 重生点(床)不算:它正是要判断"是不是在家"的那个东西
		public static (int x, int y) HomeTile(Player p, out string src)
		{
			foreach (string n in new[] { "家", "home", "老家", "基地" })
				if (Poi.Find(n) is { } pt) { src = $"兴趣点「{pt.Name}」"; return (pt.X, pt.Y); }
			var homes = new List<(int x, int y)>();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n != null && n.active && n.townNPC && !n.homeless && n.homeTileX > 0 && n.homeTileY > 0) homes.Add((n.homeTileX, n.homeTileY));
			}
			if (homes.Count > 0)
			{
				List<(int x, int y)> Near((int x, int y) h) => homes.Where(o => System.Math.Abs(o.x - h.x) <= TownCols && System.Math.Abs(o.y - h.y) <= TownRows).ToList();
				var best = homes.OrderByDescending(h => Near(h).Count).First();
				var members = Near(best);
				if (members.Count >= 2 || homes.Count == 1)
				{
					double mx = members.Average(m => m.x), my = members.Average(m => m.y);
					var c = members.OrderBy(m => (m.x - mx) * (m.x - mx) + (m.y - my) * (m.y - my)).First();
					src = $"城镇 NPC 最多的一片({members.Count} 个 NPC 的家)";
					return (c.x, c.y - 1);
				}
			}
			src = "世界出生点";
			return (Main.spawnTileX, Main.spawnTileY - 1);
		}

		// 重生点(床,没设就是世界出生点)离家近不近:近 = 魔镜回城就是回家
		static bool SpawnIsHome(Player p, out string note)
		{
			bool bed = p.SpawnX >= 0 && p.SpawnY >= 0;
			int sx = bed ? p.SpawnX : Main.spawnTileX, sy = bed ? p.SpawnY : Main.spawnTileY;
			bool home = System.Math.Abs(sx - _homeX) <= SpawnHomeCols && System.Math.Abs(sy - _homeY) <= SpawnHomeRows;
			note = $"重生点({(bed ? "床" : "世界出生点")}) ({sx},{sy}){(home ? "在家附近" : $"不在家附近(离家 {System.Math.Abs(sx - _homeX)} 列)")}";
			return home;
		}

		static bool AtHome(Player p)
		{
			int px = (int)(p.Center.X / 16f), py = (int)(p.Bottom.Y / 16f);
			return System.Math.Abs(px - _homeX) <= HomeNearCols && System.Math.Abs(py - _homeY) <= HomeNearRows;
		}

		static bool StartWalk(Player p, out string why)
		{
			why = "";
			if (!Predicates.InBounds(_homeX, _homeY)) { why = $"家的坐标 ({_homeX},{_homeY}) 不在世界里"; return false; }
			if (_walkTries >= MaxWalkTries) { why = $"走了 {_walkTries} 回没到家:{RecedingNav.LastStop}"; return false; }
			_walkTries++;
			// 和回城一样:不干手上的活了(Halt 不停 HomeStash 自己)
			Halt.All();
			RecedingNav.Start(_homeX, _homeY, RecedingNav.Mode.Near, resumable: true);
			_travel = "walk";
			_ph = Ph.Walk;
			DiagLog.Write($"[homestash] 开始:寻路回家 ({_homeX},{_homeY}) 第 {_walkTries} 回,存箱半径 {_radius}");
			return true;
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (_ph == Ph.Recall)
			{
				if (Recall.IsRunning) return;
				if (Recall.Outcome != "done") { Finish("failed", "回城没成:" + Recall.Reason); return; }
				// 魔镜送到的是重生点:万一不在家(mirror:on 时、或者床刚被拆),改走回家
				if (!AtHome(p) && _mirror != "on")
				{
					DiagLog.Write($"[homestash] 魔镜回到 ({(int)(p.Center.X / 16f)},{(int)(p.Bottom.Y / 16f)}),不在家附近,改寻路回家");
					if (!StartWalk(p, out string ww)) Finish("failed", ww);
					return;
				}
				StashOnce(p);
				return;
			}
			if (_ph == Ph.Walk)
			{
				// 寻路被别人换了目标(agent 自己发了 tb_nav 之类):不抢回来,收工说清楚
				// 11-30 bug 3:HTTP 来的 /nav、/loot_go、/tp_mate 存箱期间已经被 StashGuard 拒了;还被换掉的 = 带 force 打断的或游戏里别的东西,报出是谁
				if (RecedingNav.Active && (RecedingNav.RequestedWx != _homeX || RecedingNav.RequestedWy != _homeY))
				{
					string who = StashGuard.RecentNav();
					Finish("stopped", $"回家的寻路被换成去 ({RecedingNav.RequestedWx},{RecedingNav.RequestedWy}) 了"
						+ (who.Length > 0 ? $"({who})" : "(不是 HTTP 导航请求换的,多半是游戏里别的动作)") + ",存箱没做完;要接着存再发 /home_stash");
					return;
				}
				if (RecedingNav.Active) return;
				if (AtHome(p)) { DiagLog.Write("[homestash] 走到家了"); StashOnce(p); return; }
				DiagLog.Write($"[homestash] 寻路结束但没到家:{RecedingNav.LastStop}");
				if (!StartWalk(p, out string wwhy))
				{
					string who = StashGuard.RecentNav();
					Finish("failed", "回不了家:" + wwhy + (RecedingNav.LastStop == "stopped" ? "(寻路是被叫停的" + (who.Length > 0 ? "," + who : "") + ")" : ""));
				}
				return;
			}
			if (_ph == Ph.Unload)
			{
				// 等宠物那边取完(小鲸鱼要先抱起来、存钱罐开了才取)
				if (PetBank.IsRunning) return;
				if (PetBank.Outcome != "done" || PetBank.LastMoved <= 0) { Finish("done", "宠物里的东西取不出来:" + PetBank.Reason); return; }
				_fromPet += PetBank.LastMoved;
				foreach (int s in PetBank.LastSlots) Stash.ForceSlots.Add(s);
				StashOnce(p);
				return;
			}
			if (Stash.IsRunning) return;
			// 这一轮存完了:有从宠物取出来没存进去的(箱子满了),就停,别再往外取
			// keep 名单里的从宠物取出来也留身上(11-18 联机第四天 bug:keep 写了石平台/羽毛,宠物里取出来的照样整格存进箱子),不算"放不下"
			// 11-19:魂、钥匙、boss 召唤物从宠物取出来也留身上(克 bug 9),见 Stash.StaysOnBody
			var keepList = Stash.SplitKeep(_keep);
			Stash.ForceSlots.RemoveWhere(s => p.inventory[s] == null || p.inventory[s].IsAir || Stash.StaysOnBody(p, p.inventory[s], keepList) || Stash.WeaponStays(p, s));
			if (Stash.ForceSlots.Count > 0) { Finish("done", $"家里的箱子放不下了,从宠物取出的还有 {Stash.ForceSlots.Count} 格在背包里,要多放箱子。{Stash.Reason}"); return; }
			Stash.ForceSlots.Clear();
			// 点名只存几样:存完就收工,宠物里的不动
			if (_only.Length > 0)
			{
				if (Stash.Outcome == "done") Finish("done", "");
				else Finish("failed", $"存箱子:{Stash.Outcome} {Stash.Reason}".TrimEnd());
				return;
			}
			if (PetBank.ItemCount(p) == 0) { Finish("done", ""); return; }
			if (PetBank.FindPet(p) == null)
			{
				// 刚回城宠物还在原地,等它瞬移跟过来
				if (PetBank.HasPet(p) && ++_petWait <= PetWaitTicks) return;
				Finish("done", PetBank.HasPet(p) ? "宠物一直没跟过来,宠物里的东西没取" : "没带宠物,宠物里的东西没取");
				return;
			}
			_petWait = 0;
			if (++_rounds > MaxRounds) { Finish("done", $"取了 {MaxRounds} 轮还没取完"); return; }
			// 11-28 克6:骑着坐骑时小鲸鱼一抱就放下,先下坐骑(站地上/离地不高才下)
			if (p.mount.Active && OpenBags.TryDismount(p, out string dn)) DiagLog.Write("[homestash] " + dn);
			// 【先估家里箱子放不放得下】(11-28 单人实测返工:家里 17 个箱子全满,还从宠物倒出 69 件,存不进去全留在背包里)。
			// 按箱子剩的空格挑要取的种类(一种占宠物几格就算几格),放不下的那几种留在宠物里,结果里说清楚
			var plan = PlanWithdraw(p, keepList, out string planNote);
			if (planNote.Length > 0) _petNote = planNote;
			if (plan == null) { Finish("done", planNote); return; }
			string want = plan.Count == 0 ? "" : string.Join(",", plan);
			if (!PetBank.Start("withdraw", want, 0, "", out string why)) { Finish("done", "宠物里的东西取不出来:" + why + (planNote.Length > 0 ? ";" + planNote : "")); return; }
			_ph = Ph.Unload;
		}

		// 宠物里没取的说明(给 Finish 的 reason 和 status 的 pet_note)
		static string _petNote = "";

		// 这一轮从宠物取哪几种。返回 null = 一种都不取(note 说为什么);空列表 = 全取(箱子够放);否则 = 只取这几种的 id。
		// 不取的:钱币、放置类增益物(BuffStations,留罐里给 buff)、取出来也要留身上的(Stash.StaysOnBody:keep、魂/钥匙/召唤物、四柱碎片……)
		static List<string> PlanWithdraw(Player p, string[] keepList, out string note)
		{
			note = "";
			// 一种东西在宠物里占几格,按宠物里的顺序
			var kinds = new List<(int type, int slots, int stack)>();
			foreach (var it in p.bank.item.Take(40))
			{
				if (it == null || it.IsAir || it.IsACoin || BuffStations.Is(it) || Stash.StaysOnBody(p, it, keepList)) continue;
				int k = kinds.FindIndex(x => x.type == it.type);
				if (k < 0) kinds.Add((it.type, 1, it.stack));
				else kinds[k] = (it.type, kinds[k].slots + 1, kinds[k].stack + it.stack);
			}
			if (kinds.Count == 0) { note = "宠物里剩下的都是钱/放置类增益物/要留身上的,不取"; return null; }
			int room = Stash.ChestRoomNear(p, _radius);
			int invFree = 0;
			for (int i = 10; i < 50 && i < p.inventory.Length; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) invFree++;
			int budget = System.Math.Min(room, invFree);
			int need = kinds.Sum(x => x.slots);
			// 12-05:放得下也按种类点名取,不发"全取"。全取会把召唤物/魂/钥匙这些要留在小鲸鱼里的也倒出来
			// (主播:小鲸鱼搬箱子时不搬召唤物;以前倒出来以后 StaysOnBody 不存,就全堆在背包里了)
			if (budget >= need) return kinds.Select(x => x.type.ToString()).ToList();
			var take = new List<string>();
			int used = 0;
			foreach (var x in kinds)
			{
				if (used + x.slots > budget) continue;
				used += x.slots;
				take.Add(x.type.ToString());
			}
			var left = kinds.Where(x => !take.Contains(x.type.ToString())).ToList();
			string leftText = string.Join("、", left.Take(8).Select(x => $"{Lang.GetItemNameValue(x.type)}x{x.stack}")) + (left.Count > 8 ? $" 等 {left.Count} 种" : "");
			string why = room < invFree ? $"家里箱子只剩 {room} 格空位" : $"背包 10~49 只剩 {invFree} 格空位";
			note = $"{why},宠物里要取的 {kinds.Count} 种占 {need} 格放不下,{(take.Count == 0 ? "一种都没取" : $"这轮只取 {take.Count} 种 {used} 格")};留在宠物里:{leftText}。要全取先清箱子(/chest_purge)或放新箱子";
			DiagLog.Write("[homestash] " + note);
			return take.Count == 0 ? null : take;
		}

		static void StashOnce(Player p)
		{
			_storedRounds++;
			if (!Stash.Start(_radius, _keep, out string why, _all, sellFirst: _sell, only: _only))
			{
				// 背包里没东西要存不算失败;家附近没箱子才是
				if (why == "nothing_to_store") { _ph = Ph.Stash; return; }
				Finish("failed", "存箱子:" + why);
				return;
			}
			_ph = Ph.Stash;
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append("\",\"from_pet\":").Append(_fromPet)
			  .Append(",\"stash_rounds\":").Append(_storedRounds)
			  // 解析后的 keep 名单(11-18:让调用方看得到 keep 真的认上了哪几项)
			  .Append(",\"keep\":[").Append(string.Join(",", Stash.SplitKeep(_keep).Select(k => "\"" + HttpServerSystem.JsonEscPublic(k) + "\""))).Append(']')
			  .Append(",\"only\":[").Append(string.Join(",", Stash.SplitKeep(_only).Select(k => "\"" + HttpServerSystem.JsonEscPublic(k) + "\""))).Append(']')
			  // 11-28 克7:家在哪、怎么认的、重生点在不在家、这次怎么回的(already_home / mirror / walk)
			  .Append(",\"home\":[").Append(_homeX).Append(',').Append(_homeY).Append(']')
			  .Append(",\"home_src\":\"").Append(HttpServerSystem.JsonEscPublic(_homeSrc)).Append('"')
			  .Append(",\"spawn_is_home\":").Append(_spawnHome ? "true" : "false")
			  .Append(",\"spawn\":\"").Append(HttpServerSystem.JsonEscPublic(_spawnNote)).Append('"')
			  .Append(",\"mirror\":\"").Append(_mirror).Append('"')
			  .Append(",\"travel\":\"").Append(_travel).Append('"')
			  // 11-28 返工:家里箱子空位不够时宠物里哪些没取、为什么
			  .Append(",\"pet_note\":\"").Append(HttpServerSystem.JsonEscPublic(_petNote)).Append('"')
			  .Append(",\"stash\":\"").Append(HttpServerSystem.JsonEscPublic(Stash.Outcome + " " + Stash.Reason)).Append('"')
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
