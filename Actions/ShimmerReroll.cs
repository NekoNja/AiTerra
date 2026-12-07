using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【微光刷词条一条龙】(11-26 主播:"把微光刷词条做成更简单的功能")。
	// 以前要 agent 自己一轮轮来:/shimmer 拆 → 等产物进包 → 走到台子 → /craft → 看词条 → 不满意再来,第四天鱼刷烈火手套/鸟妖之翼/星星面纱各几十轮,
	// 中间还因为拆完马上合丢过材料(P0-3)。现在一条命令:
	//   /shimmer_reroll {"item":"永夜刃","want":["神话","传奇"],"max":50}
	//   mode "recraft"(默认):扔进微光拆成材料 → 材料全进包了 → 就近台子合回来(合成原版随机词条)→ 是想要的词条就停,不是接着拆;
	//   mode "shimmer":只扔进微光换东西不重合(整组变的、拆了不合),want 写物品名或词条,出了就停;不给 want 就把这一堆转一次。
	// 规矩(主播:绝不能丢材料):
	//   开工前先查清楚:背包空位够不够装拆出来的东西、这件能不能拆、拆出来的材料能不能合回同一件、要什么台子、台子离微光多远。哪条不行先报原因再停;
	//   每轮拆之前再查一次空位;拆完材料没收全不合(报还缺什么、地上有什么);合之前空格不到 2 不合(原版满包合成会先把东西扔地上)。
	// 每轮记下拿到的词条(rounds),结束发 shimmer_reroll_done 事件,/shimmer_reroll_status 看全部轮次和最终结果
	public static class ShimmerReroll
	{
		enum Ph { Idle, GoDip, Dip, WaitDip, GoCraft, Craft, Done }
		static Ph _ph = Ph.Idle;
		public static string Outcome = "idle", Reason = "";
		public static bool IsRunning => _ph is not (Ph.Idle or Ph.Done);

		static string _mode = "recraft";
		static int _type, _max, _round, _walkTicks, _waitTicks, _walks, _perDip;
		static Item _item;               // 当前这一件(recraft:每轮合出来的新对象)
		static string _startName = "";
		static Recipe _recipe;           // 拆/合用的那张配方(拆解配方就是合成它的配方)
		static readonly HashSet<int> _targets = new();
		static readonly List<string> _wantNames = new();   // shimmer 模式:想要的物品名
		const int CraftFreeSlots = 2;   // recraft 合之前要空着的格数(原版满包合成会先把东西扔地上)
		static readonly List<string> _rounds = new();      // 每轮一条 JSON
		static string _final = "";
		static (int x, int y) _shore;

		const int MaxWalkTicks = 60 * 90, MaxWalks = 3, StationFarCells = 60, DefaultMax = 30;

		static string J(string s) => HttpServerSystem.JsonEscPublic(s ?? "");

		// ---- 开工 ----
		public static bool Start(string spec, int slot, string want, int max, string mode, int perDip, bool go, out string why, out string json)
		{
			why = ""; json = "";
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy"; json = "\"status\":" + StatusJson(); return false; }
			if (ShimmerItems.Busy || ShimmerItems.Going) { why = "shimmer_busy"; return false; }
			_mode = (mode ?? "").Trim().ToLowerInvariant() is "shimmer" or "transform" or "换物" or "微光" ? "shimmer" : "recraft";
			int s = FindSlot(p, spec, slot);
			if (s < 0)
			{
				bool worn = p.armor.Skip(3).Take(7).Any(a => Match(a, spec));
				why = worn ? "item_equipped" : "item_not_in_inventory";
				json = "\"detail\":\"" + J(worn ? $"「{spec}」戴在身上,先 /unequip 脱到背包再刷" : $"背包里没有「{spec}」(收藏的也算,只看背包 0~57 格)") + "\"";
				return false;
			}
			var item = p.inventory[s];
			_type = item.type;
			string pv = ShimmerItems.Preview(item.type, 1);
			if (pv.Length == 0) { why = "cannot_shimmer"; json = "\"detail\":\"" + J($"{ItemNames.Full(item)} 不能放进微光(原版 CanShimmer 不认)") + "\""; return false; }
			var outs = ShimmerItems.ExpectedOutputs(item.type, _mode == "shimmer" ? Math.Max(1, perDip > 0 ? Math.Min(perDip, item.stack) : item.stack) : 1);

			_targets.Clear(); _wantNames.Clear();
			var tokens = SplitWant(want);
			if (_mode == "recraft")
			{
				int r = Terraria.GameContent.ShimmerTransforms.GetDecraftingRecipeIndex(EquivType(item));
				if (r < 0 || !pv.StartsWith("拆成"))
				{ why = "not_decraftable"; json = "\"detail\":\"" + J($"{ItemNames.Full(item)} 微光里不是拆成材料({pv}),没法拆了再合;只想换东西用 mode:\"shimmer\"") + "\""; return false; }
				_recipe = Main.recipe[r];
				if (_recipe.createItem.type != item.type || _recipe.createItem.stack != 1)
				{ why = "recipe_mismatch"; json = "\"detail\":\"" + J($"拆它用的配方做的是 {_recipe.createItem.Name}x{_recipe.createItem.stack},不是一件 {item.Name},合不回同一件") + "\""; return false; }
				// 12-03 第 2 条:Port145「1.4.5 堆叠 9999」把原版 maxStack=1 的武器/饰品都改成 9999 并设 AllowReforgeForStackableItem,
				// 以前只看 maxStack>1 就把幽灵靴、马掌气球、天界手铐当成「能叠没词条」。改按 tML CanHavePrefixes(maxStack==1 或 AllowReforgeForStackableItem)判
				if (!item.CanHavePrefixes()) { why = "no_prefix_item"; json = "\"detail\":\"" + J($"{item.Name} 能叠、没有词条,刷不了") + "\""; return false; }
				int[] rollable = ReforgeJob.Rollable(item);
				if (rollable.Length == 0) { why = "no_rollable_prefix"; json = "\"detail\":\"" + J($"{item.Name} 没有能出的词条") + "\""; return false; }
				var best = ReforgeJob.Best(item, rollable);
				var keys = tokens.Select(ReforgeJob.Alias).ToList();
				if (keys.Count == 0 || keys.Any(t => t is "best" or "最好" or "最佳")) foreach (int b in best) _targets.Add(b);
				if (keys.Remove("top2")) foreach (int t in ReforgeJob.Tiers(item, rollable).Skip(1).Take(1).SelectMany(x => x)) _targets.Add(t);
				foreach (string t in keys.Where(t => t is not ("best" or "最好" or "最佳")))
				{
					var hit = rollable.Where(id => ReforgeJob.PrefixKeys(id).Any(k => string.Equals(k, t, StringComparison.OrdinalIgnoreCase))).ToList();
					if (hit.Count == 0)
					{
						why = "prefix_not_possible";
						json = "\"prefix\":\"" + J(t) + "\",\"possible\":[" + string.Join(",", rollable.Select(id => "\"" + J(ReforgeJob.PrefixName(id)) + "\"")) + "]";
						return false;
					}
					foreach (int h in hit) _targets.Add(h);
				}
				if (_targets.Contains(item.prefix)) { why = "already_target"; json = "\"detail\":\"" + J($"已经是 {ItemNames.Full(item)} 了") + "\""; return false; }
			}
			else
			{
				foreach (string t in tokens)
				{
					string a = ReforgeJob.Alias(t);
					var hit = Enumerable.Range(1, Math.Max(0, PrefixLoader.PrefixCount - 1)).Where(id => ReforgeJob.PrefixKeys(id).Any(k => string.Equals(k, a, StringComparison.OrdinalIgnoreCase))).ToList();
					if (hit.Count > 0) foreach (int h in hit) _targets.Add(h); else _wantNames.Add(t);
				}
			}

			// 微光在哪、能不能走过去
			// 11-28 G5(第 8 条):和 /shimmer 一样,身边 250 格没有就用全图已知最近的那处(ShimmerItems.KnownShimmer);go 默认开(Day3Http)
			var near = ShimmerItems.KnownShimmer(p, out string nsrc);
			bool here = ShimmerItems.NearShimmer(p, ShimmerItems.ShoreReachX, ShimmerItems.ShoreReachY) || p.shimmerWet;
			if (!here && near == null) { why = "no_shimmer_nearby"; json = "\"detail\":\"" + J(ShimmerItems.NoShimmerText()) + "\""; return false; }
			if (!here && !go)
			{
				int fx = (int)(p.Center.X / 16f), fy = (int)(p.Center.Y / 16f);
				int dist = (int)Math.Round(Math.Sqrt((double)(near.Value.x - fx) * (near.Value.x - fx) + (double)(near.Value.y - fy) * (near.Value.y - fy)));
				why = "too_far_from_shimmer";
				json = "\"detail\":\"" + J($"人在({fx},{fy}),最近{(nsrc == "map" ? "已知" : "")}的微光在({near.Value.x},{near.Value.y}),直线约 {dist} 格,要在微光 {ShimmerItems.ShoreReachX} 格内;去掉 \"go\":false 就自己走过去") + "\"";
				return false;
			}
			if (near is { } nn0)
			{
				var nn = ShimmerItems.SurfaceOf(nn0.x, nn0.y);   // 湖面那一行,岸边落脚点按湖面找
				_shore = ShimmerItems.ShoreSpot(p, nn.x, nn.y) ?? (nn.x, nn.y);
			}
			else _shore = ((int)(p.Center.X / 16f), (int)(p.Bottom.Y / 16f) - 1);

			// 空位:拆出来的东西装得下吗(拿去拆的那格会空出来)
			int need = ShimmerItems.SlotsNeeded(p, outs, item.stack <= (_mode == "shimmer" && perDip > 0 ? perDip : item.stack) ? s : -1);
			int free = ShimmerItems.FreeMainSlots(p) + (item.stack <= 1 ? 1 : 0);
			// 12-03 实测:recraft 拆完到合之前 Craft 阶段还要空 2 格(CraftFreeSlots),开工只查拆出来放得下,
			// 走到微光拆完才报"合之前背包空格不到 2 格"。开工就把这 2 格算上
			int craftSpare = _mode == "recraft" ? CraftFreeSlots : 0;
			if (need + craftSpare > free)
			{
				why = "inventory_full";
				json = "\"detail\":\"" + J($"拆出来要 {need} 格({string.Join("、", outs.Select(o => Lang.GetItemNameValue(o.Key) + "x" + o.Value))})"
					+ (craftSpare > 0 ? $",合回去前还要空 {craftSpare} 格" : "")
					+ $",背包空格算上它自己那格只有 {free} 格;先 /stash 或 /pet_bank 腾 {need + craftSpare - free} 格") + "\"";
				return false;
			}

			// 台子:recraft 要合回来,台子离微光太远就不干(来回跑太久,中途背包里一直是散的材料)
			string stationNote = "";
			if (_mode == "recraft")
			{
				foreach (int t in _recipe.requiredTile.Where(t => t >= 0))
				{
					var st = NearestStation(t, _shore.x, _shore.y, 200);
					string label = StationLabel(t);
					if (st == null)
					{ why = "no_station"; json = "\"detail\":\"" + J($"微光({_shore.x},{_shore.y}) 200 格内没有{label},合不回来。先在微光边放一个(/place_station)") + "\""; return false; }
					int d = Math.Max(Math.Abs(st.Value.x - _shore.x), Math.Abs(st.Value.y - _shore.y));
					if (d > StationFarCells)
					{ why = "station_too_far"; json = "\"detail\":\"" + J($"最近的{label}在({st.Value.x},{st.Value.y}),离微光岸边({_shore.x},{_shore.y}) {d} 格,每轮来回太远。先在微光边放一个{label}(/place_station)再刷") + "\""; return false; }
					stationNote += $"{label}({st.Value.x},{st.Value.y}) 离微光 {d} 格;";
				}
				if (_recipe.Conditions.Any(c => !c.IsMet()))
				{ why = "recipe_condition"; json = "\"detail\":\"" + J("合回来的配方条件不满足:" + string.Join("、", _recipe.Conditions.Where(c => !c.IsMet()).Select(c => c.Description.Value))) + "\""; return false; }
			}

			_item = item; _startName = ItemNames.Full(item);
			_max = max > 0 ? Math.Min(max, 500) : _mode == "shimmer" && _wantNames.Count == 0 && _targets.Count == 0 ? 1 : DefaultMax;
			_perDip = _mode == "shimmer" ? (perDip > 0 ? perDip : _wantNames.Count + _targets.Count > 0 ? 1 : item.stack) : 1;
			_round = 0; _walks = 0; _rounds.Clear(); _final = "";
			Outcome = "running"; Reason = "";
			_ph = here ? Ph.Dip : Ph.GoDip;
			if (_ph == Ph.GoDip) BeginWalk(_shore.x, _shore.y);
			string tg = _targets.Count > 0 ? string.Join("/", _targets.Select(ReforgeJob.PrefixName)) : "";
			DiagLog.Write($"[reroll] 开始 {_mode}:{_startName}(槽{s}) 想要 {(tg.Length > 0 ? tg : "")}{string.Join("/", _wantNames)} 最多 {_max} 轮;{stationNote}");
			json = "\"item\":\"" + J(_startName) + "\",\"mode\":\"" + _mode + "\",\"want\":[" + string.Join(",", _targets.Select(id => "\"" + J(ReforgeJob.PrefixName(id)) + "\"").Concat(_wantNames.Select(w => "\"" + J(w) + "\""))) + "]"
				+ ",\"max\":" + _max + ",\"becomes\":\"" + J(pv) + "\",\"slots_needed\":" + (need + craftSpare) + ",\"free_slots\":" + free
				+ (stationNote.Length > 0 ? ",\"stations\":\"" + J(stationNote) + "\"" : "") + ",\"shore\":[" + _shore.x + "," + _shore.y + "]";
			return true;
		}

		static List<string> SplitWant(string want) =>
			(want ?? "").Split(new[] { '|', ',', '，', '、', '/', ';', '；' }, StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).Where(t => t.Length > 0).ToList();

		static readonly System.Reflection.MethodInfo EquivMI = typeof(Item).GetMethod("GetShimmerEquivalentType", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
		static int EquivType(Item it) => EquivMI?.Invoke(it, null) is int v ? v : it.type;

		static bool Match(Item it, string spec)
		{
			if (it == null || it.IsAir || string.IsNullOrWhiteSpace(spec)) return false;
			spec = spec.Trim();
			if (int.TryParse(spec, out int id)) return it.type == id;
			return it.Name == spec || ItemNames.Full(it) == spec || it.AffixName() == spec || Lang.GetItemNameValue(it.type) == spec
				|| ItemID.Search.TryGetName(it.type, out string en) && string.Equals(en, spec, StringComparison.OrdinalIgnoreCase);
		}

		static int FindSlot(Player p, string spec, int slot)
		{
			if (slot >= 0) return slot < 58 && p.inventory[slot] is { IsAir: false } ? slot : -1;
			for (int i = 0; i < 58; i++) if (Match(p.inventory[i], spec)) return i;
			// 名字认不出:按 ResolveItemName(内部名、英文、模组物品)再找一遍
			int t = HttpServerSystem.ResolveItemNamePublic(spec ?? "");
			if (t > 0) for (int i = 0; i < 58; i++) if (p.inventory[i] is { IsAir: false } it && it.type == t) return i;
			return -1;
		}

		static int SlotOf(Player p, Item it)
		{
			for (int i = 0; i < 58; i++) if (ReferenceEquals(p.inventory[i], it)) return i;
			return -1;
		}

		static (int x, int y)? NearestStation(int tile, int cx, int cy, int r)
		{
			(int x, int y)? best = null; long bd = long.MaxValue;
			for (int x = Math.Max(1, cx - r); x <= Math.Min(Main.maxTilesX - 2, cx + r); x++)
				for (int y = Math.Max(1, cy - r); y <= Math.Min(Main.maxTilesY - 2, cy + r); y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || !StationPlace.CountsAs(t.TileType, tile)) continue;
					long d = (long)(x - cx) * (x - cx) + (long)(y - cy) * (y - cy);
					if (d < bd) { bd = d; best = (x, y); }
				}
			return best;
		}

		static string StationLabel(int tile)
		{
			foreach (int it in Unstick.ItemsThatPlace(tile)) { string n = Lang.GetItemNameValue(it); if (!string.IsNullOrEmpty(n)) return n; }
			return TileID.Search.ContainsId(tile) ? TileID.Search.GetName(tile) : tile.ToString();
		}

		static void BeginWalk(int x, int y)
		{
			_walkTicks = 0; _walks++;
			// 11-28 G5:去全图已知的远处微光时按距离放宽每趟时限(以前固定 90 秒,远路坐晶塔走一半就被叫停重来)
			var p = Main.LocalPlayer;
			_walkLimit = p != null ? Math.Max(MaxWalkTicks, (int)ShimmerItems.WalkLimitTicks(p, x, y)) : MaxWalkTicks;
			RecedingNav.Start(x, y, RecedingNav.Mode.Stand, resumable: true);
		}
		static int _walkLimit = MaxWalkTicks;

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph is Ph.GoDip or Ph.GoCraft && RecedingNav.Active) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done;
			Outcome = outcome; Reason = reason;
			var p = Main.LocalPlayer;
			if (_mode == "recraft") _final = _item != null && !_item.IsAir && p != null && SlotOf(p, _item) >= 0 ? ItemNames.Full(_item) : _final;
			ActionTags.Lines("shimmer_reroll", $"微光刷词条 {_round} 轮" + (_final.Length > 0 ? $",现在是 {_final}" : "") + (outcome == "done" ? "" : $"({reason})"));
			DiagLog.Write($"[reroll] 结束 {outcome}:{reason} 共 {_round} 轮 最后 {_final}");
			EventBus.Emit("shimmer_reroll_done", StatusJson());
		}

		// 材料齐不齐(背包+虚空袋,配方组照原版算),缺什么
		static List<string> MissingMaterials(Player p)
		{
			var miss = new List<string>();
			foreach (var need in _recipe.requiredItem)
			{
				if (need == null || need.IsAir) continue;
				int have = 0;
				void Scan(IEnumerable<Item> items) { foreach (var it in items) if (it != null && !it.IsAir && (it.type == need.type || _recipe.AcceptedByItemGroups(it.type, need.type))) have += it.stack; }
				Scan(p.inventory.Take(58));
				if (p.useVoidBag() && p.bank4?.item != null) Scan(p.bank4.item);
				if (have < need.stack) miss.Add($"{need.Name}(要 {need.stack} 有 {have})");
			}
			return miss;
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { Finish("failed", "no_player"); return; }
			if (p.dead) { Finish("failed", "死了,停下(材料/物品还在背包或墓碑旁)"); return; }

			switch (_ph)
			{
				case Ph.GoDip:
				case Ph.GoCraft:
				{
					if (RecedingNav.Active && ++_walkTicks < _walkLimit) return;
					if (RecedingNav.Active) RecedingNav.Stop();
					if (_ph == Ph.GoDip)
					{
						if (ShimmerItems.Allowed(p, out string why0) && (ShimmerItems.NearShimmer(p, ShimmerItems.ShoreReachX, ShimmerItems.ShoreReachY) || p.shimmerWet)) { _ph = Ph.Dip; return; }
						if (_walks >= MaxWalks) { Finish("failed", $"走不到微光边({RecedingNav.LastStop} {RecedingNav.LastDetail});{why0}"); return; }
						BeginWalk(_shore.x, _shore.y); return;
					}
					CraftCoordinator.Refresh();
					if (StationsOk(p)) { _ph = Ph.Craft; return; }
					if (_walks >= MaxWalks) { Finish("failed", $"走不到台子旁边({RecedingNav.LastStop} {RecedingNav.LastDetail}),材料在背包里没丢"); return; }
					WalkToStation(p); return;
				}
				case Ph.Dip:
				{
					if (ShimmerItems.Busy || ShimmerItems.Going) return;
					int slot = SlotOf(p, _item);
					if (slot < 0) { Finish("failed", $"{_startName} 不在背包里了"); return; }
					int take = Math.Min(_perDip, _item.stack);
					var outs = ShimmerItems.ExpectedOutputs(_type, take);
					int need = ShimmerItems.SlotsNeeded(p, outs, take >= _item.stack ? slot : -1);
					int free = ShimmerItems.FreeMainSlots(p) + (take >= _item.stack && slot < 50 ? 1 : 0);
					if (need > free) { Finish("failed", $"背包空格不够:这轮拆出来要 {need} 格,只有 {free} 格,先腾地方(东西都在背包里)"); return; }
					string before = ItemNames.Full(_item);
					string r = ShimmerItems.Start(p, _type, take, slot, out bool ok);
					if (!ok) { Finish("failed", "放不进微光:" + r); return; }
					_round++;
					_waitTicks = 0;
					_dipFrom = before;
					_ph = Ph.WaitDip;
					return;
				}
				case Ph.WaitDip:
				{
					if (ShimmerItems.Busy) return;
					var gained = ShimmerItems.LastGained.ToList();
					string got = string.Join("、", gained.Select(g => g.Name + (g.Count > 1 ? "x" + g.Count : "")));
					if (_mode == "shimmer")
					{
						bool hit = gained.Any(g => _targets.Contains(g.Prefix) || _wantNames.Any(w => g.Name.Contains(w)));
						Record(_dipFrom, got, gained.FirstOrDefault().Prefix, hit);
						if (ShimmerItems.LastOnGround.Count > 0) { Finish("failed", "有产物没进包,停下:" + string.Join("、", ShimmerItems.LastOnGround) + "(/loot_go 去捡)"); return; }
						var next = gained.FirstOrDefault(g => _targets.Contains(g.Prefix) || _wantNames.Any(w => g.Name.Contains(w)));
						if (hit) { _final = next.Name; Finish("done", $"第 {_round} 轮换到 {next.Name}"); return; }
						_final = got;
						int s2 = FindSlot(p, _type.ToString(), -1);
						if (_round >= _max || s2 < 0) { Finish(_wantNames.Count + _targets.Count == 0 ? "done" : "failed", s2 < 0 ? $"{_round} 轮,{Lang.GetItemNameValue(_type)} 用完了,换到 {_final}" : _wantNames.Count + _targets.Count == 0 ? $"转了 {_round} 轮,换到 {_final}" : $"{_round} 轮到上限没换到想要的,最后一轮换到 {_final}"); return; }
						_item = p.inventory[s2];
						_ph = Ph.Dip;
						return;
					}
					// recraft:材料要全进包
					var miss = MissingMaterials(p);
					if (miss.Count > 0)
					{
						if (++_waitTicks < 120) return;   // ShimmerItems 已经等过一轮,再给 2 秒
						Record(_dipFrom, "拆出 " + got, 0, false);
						Finish("failed", "拆完材料没收全,不合:缺 " + string.Join("、", miss)
							+ (ShimmerItems.LastOnGround.Count > 0 ? ";地上还有 " + string.Join("、", ShimmerItems.LastOnGround) + "(/loot_go 去捡)" : ";地上也没找到(可能漂进微光了)"));
						return;
					}
					_pendingGot = got;
					CraftCoordinator.Refresh();
					_walks = 0;
					if (StationsOk(p)) _ph = Ph.Craft;
					else { _ph = Ph.GoCraft; WalkToStation(p); }
					return;
				}
				case Ph.Craft:
				{
					if (ShimmerItems.FreeMainSlots(p) < CraftFreeSlots)
					{ Finish("failed", $"合之前背包空格不到 {CraftFreeSlots} 格(原版满包合成会先把东西扔地上),没合;材料都在背包里:{_pendingGot}"); return; }
					int made = CraftCoordinator.Craft(_type, 1);
					if (made < 1 || CraftCoordinator.LastMadeItems.Count == 0)
					{
						Finish("failed", $"合不回来({CraftCoordinator.LastStop}):" + (CraftCoordinator.MissingJson(_type) ?? "") + ";材料在背包里");
						return;
					}
					_item = CraftCoordinator.LastMadeItems[0];
					// 12-03:Port145 堆叠开着时,合出来的和包里同种同词条的那件会并成一摞,这个对象就空了;改认并进去的那摞(下一轮从那摞里拿一件拆)
					if (_item == null || _item.IsAir || SlotOf(p, _item) < 0)
					{
						int pf = CraftCoordinator.LastMade.Count > 0 ? CraftCoordinator.LastMade[0].Prefix : -1;
						for (int i = 0; i < 58; i++)
							if (p.inventory[i] is { IsAir: false } st && st.type == _type && st.prefix == pf) { _item = st; break; }
						if (_item == null || _item.IsAir) { Finish("failed", "合出来了但在背包里找不到那件(可能并进了别的一摞),停下"); return; }
					}
					string now = ItemNames.Full(_item);
					bool hit = _targets.Contains(_item.prefix);
					Record(_dipFrom, now, _item.prefix, hit);
					_final = now;
					DiagLog.Write($"[reroll] 第 {_round} 轮:{_dipFrom} → 拆 {_pendingGot} → 合出 {now}{(hit ? "(要的)" : "")}");
					if (hit) { Finish("done", $"第 {_round} 轮刷出 {now}"); return; }
					if (_round >= _max) { Finish("failed", $"刷了 {_round} 轮没出想要的,现在是 {now}"); return; }
					_walks = 0;
					if (ShimmerItems.NearShimmer(p, ShimmerItems.ShoreReachX, ShimmerItems.ShoreReachY) || p.shimmerWet) _ph = Ph.Dip;
					else { _ph = Ph.GoDip; BeginWalk(_shore.x, _shore.y); }
					return;
				}
			}
		}

		static string _dipFrom = "", _pendingGot = "";

		static bool StationsOk(Player p) => _recipe.requiredTile.All(t => t < 0 || p.adjTile[t]);

		static void WalkToStation(Player p)
		{
			int t = _recipe.requiredTile.FirstOrDefault(tt => tt >= 0 && !p.adjTile[tt]);
			int fx = (int)((p.position.X + p.width / 2) / 16f), fy = (int)((p.position.Y + p.height) / 16f);
			var st = NearestStation(t, fx, fy, 200);
			if (st == null) { Finish("failed", $"附近找不到{StationLabel(t)},材料在背包里"); return; }
			int rx = 4, ry = 3;
			if (p.ateArtisanBread) { rx += 4; ry += 4; }
			var stand = CraftCoordinator.StandSpot(st.Value.x, st.Value.y, rx, ry, fx, fy);
			if (stand is { } sp) BeginWalk(sp.x, sp.feet);
			else { _walkTicks = 0; _walks++; RecedingNav.Start(st.Value.x, st.Value.y, RecedingNav.Mode.Near, resumable: true); }
			_ph = Ph.GoCraft;
		}

		static void Record(string from, string got, int prefix, bool hit)
		{
			_rounds.Add("{\"n\":" + _round + ",\"from\":\"" + J(from) + "\",\"got\":\"" + J(got) + "\""
				+ (prefix > 0 ? ",\"prefix\":\"" + J(ReforgeJob.PrefixName(prefix)) + "\"" : _mode == "recraft" ? ",\"prefix\":\"无前缀\"" : "")
				+ ",\"hit\":" + (hit ? "true" : "false") + "}");
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder("{\"outcome\":\"").Append(Outcome).Append("\",\"running\":").Append(IsRunning ? "true" : "false")
				.Append(",\"phase\":\"").Append(_ph).Append("\",\"mode\":\"").Append(_mode).Append('"')
				.Append(",\"item\":\"").Append(J(_startName)).Append('"')
				.Append(",\"want\":[").Append(string.Join(",", _targets.Select(id => "\"" + J(ReforgeJob.PrefixName(id)) + "\"").Concat(_wantNames.Select(w => "\"" + J(w) + "\"")))).Append(']')
				.Append(",\"round\":").Append(_round).Append(",\"max\":").Append(_max)
				.Append(",\"final\":\"").Append(J(_final)).Append('"')
				.Append(",\"rounds\":[").Append(string.Join(",", _rounds)).Append(']')
				.Append(",\"reason\":\"").Append(J(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
