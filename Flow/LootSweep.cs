using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【去捡地上的东西】/loot_go(11-08 直播:毁灭者掉的力量之魂 39 个落在中线绳底下,捡了 6 分钟)。
	// 以前没有这个工具:肥鱼发了 5 次 /loot_all(那只是"开着箱子时全拿"),自动拾取(LootPickup)又默认关着,
	// 最后靠导航路过时原版吸进包。这里是一趟明确的活:
	//   - 只捡怪物掉的(LootTag,自己扔的不捡回来);boss 掉落/稀有的先捡(rare 高的先),同一档按远近
	//   - 走到 2 格内等原版吸;没吸过来贴到那一格再等一次;两次不行就跳过,报原因
	//   - 东西泡在水里:用潜水(Harvest.StartDive,那一格空着就只捡不挖)
	//   - 怪在旁边也照捡(战斗照常打,FightBreak 照常让路)。范围默认以人为中心 60 格,可以给中心点
	//   - 指定拾取(11-09 主播:"我想让肥鱼去捡暗影之魂,那她就会自己去拾取,而不走自动拾取的流程把所有东西都捡"):
	//     给了 only 就只去捡这几种,地上的都算(不只怪掉的,点名要的就是要);别的东西不专门去捡,路过时原版吸进包的照旧
	public static class LootSweep
	{
		const string Log = "[loot-go]";
		const int PullTicks = 45;
		const int ArriveCells = 2;
		const int WideArriveCells = 4;
		static readonly HashSet<Item> _wideTried = new(ReferenceEqualityComparer.Instance);
		const int MaxStrikes = 2;
		const int MaxRadius = 200;

		enum Ph { Idle, Walk, Pull, Dive, Air, Done }

		// 【空中的东西】(11-11 四柱:柱子倒了碎片漂在半空、不落地,走到正下方的地上够不着,"走到了没吸过来"跳过 3 堆)。
		// 走到了还离它 2.5 格以上、它在人上方 → 自己按键飞过去:横向对准,在上面就按跳飞,到了旁边按跳+下悬停(悬浮板),
		// 等原版吸过来,最多 AirTicks 帧
		// 【从最高的捡起】(主播 11-11):先捡高处的,往下落着捡(同一高度带 3 格一档,再按稀有、远近)
		// 【没吸到的回头再试】(主播:"如何处理没吸到的物品"):两次都没吸到先放进 _deferred,别的捡完再回来,最多 MaxRetryRounds 轮;
		// 最后还不行才算跳过,结果里写坐标和原因
		const string Owner = "lootsweep";
		const int AirTicks = 180;
		const int MaxRetryRounds = 2;
		static int _airTicks, _retryRound;
		static readonly HashSet<Item> _deferred = new();
		static Ph _ph = Ph.Idle;
		static Item _target;
		// 出发时记下名字和数量:原版捡起来会把地上那件清成 0,事后再读就是 x0
		static string _targetLabel = "";
		static int _job, _settle, _radius;
		static bool _close;
		static uint _deadline;
		static Vector2 _center;
		static readonly Dictionary<Item, int> _strikes = new();
		static readonly HashSet<Item> _skip = new();
		static readonly List<string> _picked = new(), _skipped = new();
		// 指定拾取:只捡这几种物品(null = 怪掉的都捡)
		static HashSet<int> _only;
		static string _onlyLabel = "";
		// 谁发的这一趟(拉黑记录里写,见 Unreachable):agent 的 /loot_go、站桩 farm、打完特殊怪 fight_loot……
		static string _owner = "loot_go";
		// 【只捡中心那一圈,不跟着人走】(11-27 day12 克 bug 10:第二只石巨人后 /boss_loot go 追着 17 件飞翔之魂跑出去 125 格)。
		// 以前候选是"离中心 r 格内 或 离人 r 格内",人往外走一步、圈就跟着挪一步,一件件链着追远。strict = 只看离中心多远(BossLoot 用)
		static bool _strict;
		// 【boss 在场只捡袋子】(同上,第三只石巨人都召出来了还在追杂物):owner=boss_loot 的这一趟,boss 在场时只捡宝藏袋和离人
		// BossCloseCells 格内的东西,别的(魂、羽毛、钱……)记进 HeldForBoss,结束时交给 BossLoot 等 boss 打完再收
		const int BossCloseCells = 6;
		public static readonly HashSet<int> HeldForBoss = new();
		// 【被别的导航顶掉:先让路再续上】(同上:loot_go 报"导航被 #2128 顶掉(别的模块直接发的导航)"就结束了)。
		// agent 自己发的(tb_nav、别的任务)照旧结束;自动模块/不明模块发的,让它 YieldTicks,它走完了接着捡同一件,最多续 MaxResumes 次
		const int YieldTicks = 60 * 20, MaxResumes = 3;
		static uint _yieldUntil;
		static int _resumes;
		static string _yieldWho = "";
		// 【值钱的掉在封闭小坑里:短挖过去】(11-19 二·补5 C):魂、鳍、钥匙、海龟壳这类,普通寻路走不到时允许挖不超过 ShortDig 格
		// (禁挖区和地下狩猎共用 DigGuard:出生点/NPC 家/晶塔/微光/蓝图/直通车井);挖也到不了就拉黑、明确放弃
		const int ShortDig = 10;
		static readonly HashSet<Item> _digTried = new();
		static bool _digging;
		static string _noDigWhy;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Pull or Ph.Dive or Ph.Air;
		// Start 先把 Outcome 设成 running 再挑候选,那一下 IsRunning 还是 false
		static bool Active => IsRunning || Outcome == "running";
		// 【12-02 鱼3】这一趟是不是明确点名要这一种(agent /loot_go items、/farm 点名、撒旦奖章、捡星……):刚 /drop、刚 /give 的也照捡。
		// boss_loot 的点名是自己按"袋子 30 格内有什么"凑的,不算明确点名(刚扔的防雪大衣就是这样被捡回来的)
		public static bool NamesExplicitly(int type) => Active && _only != null && _owner != "boss_loot" && _only.Contains(type);
		// 这一趟要捡的(点名的那几种 / 没点名时怪物掉的):LootPickup.Blocks 对它们放开 /loot 的 only/skip/留格规则
		public static bool Targets(Item it) => Active && it != null && (_only != null ? _only.Contains(it.type) : LootTag.IsLoot(it));
		// 这一件的导航是不是这里发的(NavRunner.Cancel 分辨"收自己的"和"外面叫停")
		public static bool OwnsJob(int id) => IsRunning && _job != 0 && _job == id;
		// 这一趟因为背包放不下跳过的件数(FightLoot 看了去存宠物)
		public static int FullSkips;
		// 每次 Start 加一(BossLoot 认"结束的是不是自己开的那一趟")
		public static int RunId;
		public static int LastPicked => _picked.Count;

		// ───── 11-28 G5(第 9 条):boss/天界柱刚倒 → 放宽半径;钱币最后捡 ─────
		const int BigDropCells = 100, BigDropTicks = 60 * 90;
		static Vector2 _bigDropAt;
		static uint _bigDropUntil;
		static string _bigDropName = "", _widened = "";
		// boss 打死(TaskWatcher 发 boss_gone killed 时)、天界柱倒了(LunarTowers)调:记下倒在哪,BigDropTicks 内的 /loot_go 放宽到 BigDropCells 格
		public static void NoteBigDrop(Vector2 at, string name)
		{
			_bigDropAt = at; _bigDropUntil = Main.GameUpdateCount + BigDropTicks; _bigDropName = name ?? "";
			DiagLog.Write($"{Log} {name} 倒在({(int)(at.X / 16f)},{(int)(at.Y / 16f)}),{BigDropTicks / 60} 秒内捡东西半径放宽到 {BigDropCells} 格");
		}

		// 【钱币最后捡、只捡圈里的】(11-27 克 9:第一只火星飞碟掉了波涌之刃,克去捡时被钱币一路拉到东边 3506 列)。
		// 排序:非钱币先(同一档里照旧 高处先→稀有先→近的先),钱币放最后;钱币只认离中心 r 格内的(不跟着人走一步圈挪一步地链着追)
		static bool CoinLike(Item it) => it != null && it.IsACoin;

		public static bool Start(int? x, int? y, int radius, int seconds, out string why, HashSet<int> only = null, string owner = "loot_go", bool strict = false, bool widenAfterBoss = false)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (IsRunning) Finish("stopped", "重新开始");
			_wideTried.Clear();
			_owner = owner ?? "loot_go";
			_strict = strict;
			HeldForBoss.Clear();
			_yieldUntil = 0; _resumes = 0; _yieldWho = "";
			_digTried.Clear(); _digging = false;
			_radius = System.Math.Clamp(radius <= 0 ? 60 : radius, 4, MaxRadius);
			_center = x.HasValue && y.HasValue ? new Vector2(x.Value * 16f + 8f, y.Value * 16f + 8f) : p.Center;
			// 11-28 G5(第 9 条 b):boss/天界柱刚倒的 BigDropTicks 里,agent 的 /loot_go(tb_loot 默认 60 格)和柱子自动捡放宽到 BigDropCells 格
			// (鱼打完柱子 tb_loot 回"范围里没有",碎片喷得远、人离柱子也远)。只有 widenAfterBoss(HTTP /loot_go、柱子自动捡)放宽,站桩/打完怪顺手捡/撒旦奖章/落星/boss_loot 各有自己的圈不动
			_widened = "";
			if (widenAfterBoss && _radius < BigDropCells && Main.GameUpdateCount < _bigDropUntil
				&& Vector2.Distance(_center, _bigDropAt) <= (BigDropCells + _radius) * 16f)
			{
				_widened = $"{_bigDropName} 刚倒,半径 {_radius}→{BigDropCells} 格";
				_radius = BigDropCells;
			}
			_deadline = Main.GameUpdateCount + (uint)(System.Math.Clamp(seconds <= 0 ? 120 : seconds, 10, 600) * 60);
			_strikes.Clear(); _skip.Clear(); _picked.Clear(); _skipped.Clear(); FullSkips = 0;
			RunId++;
			_deferred.Clear(); _retryRound = 0;
			_only = only != null && only.Count > 0 ? only : null;
			_onlyLabel = _only == null ? "" : string.Join("、", _only.Select(t => Lang.GetItemNameValue(t)));
			Outcome = "running";
			Reason = "";
			int n = Candidates(p).Count();
			string blocked = Unreachable.Summary(kind: "item");
			DiagLog.Write($"{Log} 开始 中心({(int)(_center.X / 16f)},{(int)(_center.Y / 16f)}) 半径{_radius}格{(_widened.Length > 0 ? "(" + _widened + ")" : "")}{(_only != null ? " 只捡 " + _onlyLabel : "")} 地上值得捡的 {n} 件{(blocked.Length > 0 ? " 拉黑中不去:" + blocked : "")}");
			_ph = Ph.Walk;
			_target = null;
			if (!Next(p))
			{
				// 11-20 day6 #17:背包满时地上的东西被 Wanted 滤掉,以前报"范围里没有xx"(爬藤怪法杖就在脚下 dist=0)。装不下单独报 inventory_full
				string fullNames = "";
				int full = n == 0 ? FullCount(p, out fullNames) : 0;
				if (full > 0)
				{
					// 和 Tick 里"背包放不下"一个口径:outcome=done、reason 以 inventory_full 开头(FightLoot/站桩看 FullSkips 去存宠物,别让 Start 返回 false 断了那条路)
					FullSkips = full;
					Finish("done", $"inventory_full: 范围里有 {full} 件({fullNames})但背包放不下,先腾格子(/pet_bank deposit 或 /home_stash)");
				}
				else Finish("done", n == 0 ? (blocked.Length > 0 ? "剩下的都够不着、拉黑中:" + blocked : _only != null ? $"范围里没有{_onlyLabel}" : "范围里没有怪物掉的东西") : "都捡不了");
			}
			return true;
		}

		// 范围里本来要捡、只因背包放不下被滤掉的件数和名字(最多列 5 个)
		static int FullCount(Player p, out string names)
		{
			float r = _radius * 16f;
			IEnumerable<Item> pool = _only != null
				? Main.item.Where(i => i != null && i.active && i.stack > 0 && _only.Contains(i.type))
				: LootTag.Loot;
			var hit = new List<string>();
			int n = 0;
			foreach (var item in pool)
			{
				if (!LootPickup.OnGround(item) || Unreachable.ItemBlocked(item)) continue;
				if (Vector2.Distance(_center, item.Center) > r && (_strict || Vector2.Distance(p.Center, item.Center) > r)) continue;
				if (LootPickup.Wanted(p, item, out string why) || why != "背包放不下") continue;
				n++;
				if (hit.Count < 5) hit.Add($"{item.Name}x{item.stack}");
			}
			names = string.Join("、", hit);
			return n;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
			if (_ph == Ph.Dive && Harvest.IsRunning) Harvest.Stop("捡东西结束");
			AxisLock.Release(Owner);
			_yieldUntil = 0;
			// 11-27 bug 10:boss 在场时没捡的杂物交给 BossLoot,boss 打完、人闲着再回来收。
			// 只在自己收尾(done)或到点(time_up)时交;agent /loot_go_stop、死了、被新的一趟替掉都不交(别替 agent 做主再跑回去)
			if (_owner == "boss_loot" && HeldForBoss.Count > 0 && (outcome == "done" || reason == "time_up"))
			{
				string held = string.Join("、", HeldForBoss.Select(t => Lang.GetItemNameValue(t)));
				BossLoot.NoteLeftover(_center, _radius, HeldForBoss);
				reason = (reason.Length > 0 ? reason + ";" : "") + $"boss 在场,{held} 先没捡,boss 打完自动回来收";
				HeldForBoss.Clear();
			}
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			_target = null;
			_job = 0;
			DiagLog.Write($"{Log} 结束 {outcome} {reason} 捡到 {_picked.Count} 件 跳过 {_skipped.Count} 件");
		}

		// boss 掉落、稀有的先捡;同一档按离人远近
		static IEnumerable<Item> Candidates(Player p)
		{
			float r = _radius * 16f;
			// 指定拾取:地上这几种都算(Main.item 里找);没指定:只看怪物掉的(LootTag,自己扔的不捡回来)
			IEnumerable<Item> pool = _only != null
				? Main.item.Where(i => i != null && i.active && i.stack > 0 && _only.Contains(i.type))
				: LootTag.Loot;
			// 11-27 bug 10:boss_loot 这一趟,boss 在场时只捡袋子和离人 BossCloseCells 格内的
			bool bossHold = _owner == "boss_loot" && FightBreak.BossInPlay(p);
			foreach (var item in pool)
			{
				if (_skip.Contains(item) || !LootPickup.Wanted(p, item, out _)) continue;
				// 够不着、还在拉黑期的不去(11-19 二·补5 A:站桩每 2 秒重开一趟,对同一个魂发了 219 次寻路)
				if (Unreachable.ItemBlocked(item)) continue;
				if (Vector2.Distance(_center, item.Center) > r && (_strict || Vector2.Distance(p.Center, item.Center) > r)) continue;
				// 11-28 G5:钱币只认离中心 r 格内的(没点名要钱时),不跟着人链着追远
				if (_only == null && CoinLike(item) && Vector2.Distance(_center, item.Center) > r) continue;
				if (bossHold && HoldForBoss(p, item)) { HeldForBoss.Add(item.type); continue; }
				yield return item;
			}
		}

		// boss 在场时先不去捡的:不是宝藏袋、离人 BossCloseCells 格以外
		static bool HoldForBoss(Player p, Item it) =>
			!(it.type > 0 && it.type < Terraria.ID.ItemID.Sets.BossBag.Length && Terraria.ID.ItemID.Sets.BossBag[it.type])
			&& Vector2.Distance(p.Center, it.Center) > BossCloseCells * 16f;

		static bool Next(Player p)
		{
			// 11-28 G5:钱币排最后(先捡稀有/非钱币,克 9 被钱币拉跑没捡到波涌之刃)
			var best = Candidates(p).OrderBy(i => CoinLike(i) ? 1 : 0).ThenBy(i => (int)(i.Center.Y / 48f)).ThenByDescending(i => System.Math.Max(i.rare, 0)).ThenBy(i => Vector2.DistanceSquared(p.Center, i.Center)).FirstOrDefault();
			if (best == null && _deferred.Count > 0 && _retryRound < MaxRetryRounds)
			{
				_retryRound++;
				foreach (var d in _deferred) { _skip.Remove(d); _strikes.Remove(d); }
				DiagLog.Write($"{Log} 第{_retryRound}轮回头再试 {_deferred.Count} 件没吸到的");
				_deferred.Clear();
				return Next(p);
			}
			if (best == null) return false;
			Go(best, close: false);
			return true;
		}

		static string Name(Item item) => $"{item.Name} x{item.stack} ({(int)(item.Center.X / 16f)},{(int)(item.Center.Y / 16f)})";

		static void Go(Item item, bool close)
		{
			// 上一件在空中贴近时占着移动键,换下一件先放掉,导航才走得动
			AxisLock.Release(Owner);
			_target = item;
			_targetLabel = $"{item.Name}x{item.stack}";
			_close = close;
			_settle = 0;
			int x = (int)(item.Center.X / 16f), y = (int)(item.Center.Y / 16f);
			// 下水模式时直接导航过去(导航不避水),不走潜水
			if (!NavSnapshot.WaterMode && Harvest.InWater(x, y))
			{
				if (Harvest.StartDive(x, y, out string why)) { _ph = Ph.Dive; DiagLog.Write($"{Log} 下水捡 {Name(item)}"); return; }
				Miss(p: Main.LocalPlayer, $"在水里,潜不了:{why}", retryClose: false);
				return;
			}
			_job = NavRunner.ReserveId();
			_ph = Ph.Walk;
			_digging = false;
			DiagLog.Write($"{Log} 去捡 {Name(item)}{(close ? " 贴到那一格" : "")}");
			if (close) NavRunner.Go(_job, new StandAt(new TilePos(x, y)), nearRow: true);
			else NavRunner.Go(_job, new NearestStand(new TilePos(x, y), ArriveCells));
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			if (Main.GameUpdateCount >= _deadline) { Finish("stopped", "time_up"); return; }

			// 11-27 bug 10:让路中(被自动模块的导航顶掉了)。它还在跑就等,超时结束;它走完了接着捡同一件
			if (_yieldUntil != 0)
			{
				if (NavRunner.IsActive && NavRunner.CurrentId != _job)
				{
					if (Main.GameUpdateCount < _yieldUntil) return;
					Finish("stopped", $"导航被 {_yieldWho} 占着,让了 {YieldTicks / 60} 秒还没让出来,捡东西先停(剩下的再发 /loot_go 或 /boss_loot go)");
					return;
				}
				_yieldUntil = 0;
				_job = 0;
				if (_target != null && !LootPickup.OnGround(_target)) { _picked.Add(_targetLabel); _strikes.Remove(_target); _target = null; }
				DiagLog.Write($"{Log} {_yieldWho} 的导航停了,接着捡(第 {_resumes} 次续上)");
				if (_target != null && LootPickup.Wanted(p, _target, out _) && !(_owner == "boss_loot" && HoldForBoss(p, _target) && FightBreak.BossInPlay(p))) Go(_target, _close);
				else if (!Next(p)) Finish("done", "");
				return;
			}

			// 11-27 bug 10:boss_loot 这一趟正在追杂物,boss 来了:放下这件(不拉黑),只捡袋子,杂物等 boss 打完
			if (_owner == "boss_loot" && _target != null && Main.GameUpdateCount % 30 == 0 && HoldForBoss(p, _target) && FightBreak.BossInPlay(p))
			{
				HeldForBoss.Add(_target.type);
				DiagLog.Write($"{Log} boss 在场,先不追 {Name(_target)},只捡宝藏袋,杂物等 boss 打完");
				if (_ph == Ph.Dive && Harvest.IsRunning) Harvest.Stop("boss 在场,先不捡杂物");
				AxisLock.Release(Owner);
				if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
				_job = 0; _target = null;
				if (!Next(p)) Finish("done", "");
				return;
			}

			// 捡到了(路上就吸走了也算)
			if (_target != null && !LootPickup.OnGround(_target))
			{
				Unreachable.ClearItem(_target.type, (int)(_target.Center.X / 16f), (int)(_target.Center.Y / 16f));
				_picked.Add(_targetLabel);
				DiagLog.Write($"{Log} 捡到了 {_targetLabel}");
				_strikes.Remove(_target);
				if (NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
				_job = 0;
				if (!Next(p)) Finish("done", "");
				return;
			}
			if (_target != null && !LootPickup.Wanted(p, _target, out string notWanted))
			{
				_skip.Add(_target);
				_skipped.Add($"{_target.Name}:{notWanted}");
				if (notWanted == "背包放不下") FullSkips++;
				if (NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
				_job = 0;
				if (!Next(p)) Finish("done", notWanted == "背包放不下" ? "inventory_full" : "");
				return;
			}

			switch (_ph)
			{
				case Ph.Dive:
					if (Harvest.IsRunning) return;
					Miss(p, $"潜水没捡到:{Harvest.Outcome} {Harvest.Reason}", retryClose: false);
					return;
				case Ph.Walk:
				{
					if (NavRunner.IsActive && NavRunner.CurrentId == _job) return;
					// 11-18:写清是被谁顶掉的(以前只有 #编号,鱼看不出是狩猎抢的还是自己发的)
					if (NavRunner.IsActive)
					{
						// 11-27 bug 10:agent 自己发的(tb_nav / 交易这类 RecedingNav、别的任务)照旧让给它、结束;
						// 自动模块、不明模块直接发的:先让路 YieldTicks,它走完了接着捡(最多续 MaxResumes 次)
						string who = NavYield.NavOwner("loot_go");
						bool agentNav = RecedingNav.Active || TaskWatcher.Running().Any(t => t != "loot_go");
						if (agentNav || _resumes >= MaxResumes)
						{
							Finish("stopped", $"导航被 #{NavRunner.CurrentId} 顶掉(是 {who})" + (agentNav ? ",是 agent 自己发的,让给它" : $",已经让路续上 {_resumes} 次,不再等"));
							return;
						}
						_resumes++;
						_yieldUntil = Main.GameUpdateCount + YieldTicks;
						_yieldWho = $"#{NavRunner.CurrentId}({who})";
						DiagLog.Write($"{Log} 导航被 {_yieldWho} 顶掉,先让路(最多 {YieldTicks / 60} 秒),它走完了接着捡 {(_target != null ? Name(_target) : "")}");
						return;
					}
					var st = NavRunner.StateOf(_job);
					if (st is { State: "arrived" })
					{
						if (Airborne(p, _target)) { _ph = Ph.Air; _airTicks = AirTicks; DiagLog.Write($"{Log} {Name(_target)} 在半空,飞过去贴近"); return; }
						_ph = Ph.Pull; _settle = PullTicks; return;
					}
					if (st is { State: "cancelled" }) { Finish("stopped", "导航被叫停"); return; }
					// 【目标本身够不着】(11-19 二·补5 A/C):没路、地图不完整、12 秒没算完、空中够不着、目标挖不动、要下水……
					// 同一处再发一次也是同样的结果(直播里 0.1 秒一次连发 219 次),不再"先放着回头再试":
					// 值钱的(魂/鳍/钥匙/海龟壳……)先试一次短挖,还不行就拉黑(30 秒→2 分→5 分),站桩/狩猎/agent 都不再为它发寻路
					string code = st?.Reason ?? "";
					if (TargetFault(code) && !Unreachable.BoxedIn(code))
					{
						// 【放宽到吸取范围再试一次】(11-26 P1-6:撒旦打赢后 15 枚奖章落在水晶座顶上 (3596,216),座子不能站,
						// 2 格内没有能站的格,no_route 拉黑,dd2 连着重试几十次也捡不到)。原版吸取范围是身子外扩 42px(约 2.6 格),
						// 站在座子旁边的地上就吸得到:同一件按 WideArriveCells 格内能站的地方再找一次
						if (!_close && _wideTried.Add(_target))
						{
							int wx = (int)(_target.Center.X / 16f), wy = (int)(_target.Center.Y / 16f);
							_job = NavRunner.ReserveId();
							DiagLog.Write($"{Log} {Name(_target)} 2 格内没有能站的地方({code}),放宽到 {WideArriveCells} 格(吸取范围内)再找");
							NavRunner.Go(_job, new NearestStand(new TilePos(wx, wy), WideArriveCells));
							return;
						}
						_noDigWhy = null;
						if (!_digging && Valuable(_target) && !Unreachable.ItemDigFailed(_target) && _digTried.Add(_target) && TryShortDig(p, _target, code)) return;
						GiveUp(p, _digging ? $"{code}(短挖 {ShortDig} 格也到不了)" : _noDigWhy != null ? $"{code}(在禁挖区 {_noDigWhy},不挖)" : code);
						return;
					}
					Miss(p, $"走不到 {st?.State} {st?.Reason}", retryClose: false);
					return;
				}
				case Ph.Pull:
					if (--_settle > 0) return;
					if (Airborne(p, _target)) { _ph = Ph.Air; _airTicks = AirTicks; DiagLog.Write($"{Log} {Name(_target)} 在半空,飞过去贴近"); return; }
					Miss(p, "走到了没吸过来", retryClose: !_close);
					return;
				case Ph.Air:
					if (--_airTicks <= 0 || p.wingTimeMax <= 0 && p.velocity.Y == 0f && _airTicks < AirTicks - 30)
					{
						AxisLock.Release(Owner);
						Miss(p, p.wingTimeMax <= 0 ? "在半空,没翅膀飞不上去" : "飞过去贴了 3 秒没吸到", retryClose: false);
						return;
					}
					if (!AxisLock.Take(Owner, Ax.Move | Ax.Jump, () => IsRunning)) return;
					AirSteer(p, _target);
					return;
			}
		}

		static void Miss(Player p, string why, bool retryClose)
		{
			var item = _target;
			_job = 0;
			if (item == null) { if (!Next(p)) Finish("done", ""); return; }
			_strikes.TryGetValue(item, out int n);
			_strikes[item] = ++n;
			if (retryClose && n < MaxStrikes)
			{
				DiagLog.Write($"{Log} {Name(item)} {why},贴近再试一次");
				Go(item, close: true);
				return;
			}
			_skip.Add(item);
			if (_retryRound < MaxRetryRounds)
			{
				_deferred.Add(item);
				DiagLog.Write($"{Log} 先放着 {Name(item)}:{why},别的捡完回头再试");
			}
			else
			{
				_skipped.Add($"{item.Name}x{item.stack}({(int)(item.Center.X / 16f)},{(int)(item.Center.Y / 16f)}):{why}");
				DiagLog.Write($"{Log} 不捡了 {Name(item)}:{why}");
				// 回头再试也没成:拉黑,下一趟(站桩 2 秒后又会开一趟)别再去(11-19 二·补5 A)
				Unreachable.NoteItem(item, why, _owner);
			}
			if (!Next(p)) Finish("done", "");
		}

		static bool TargetFault(string code) => Unreachable.TargetFault(code);

		// 值得为它挖几格的:魂、钥匙、鲨鱼鳍、海龟壳、宝藏袋、粉色(5)以上稀有度
		static bool Valuable(Item it) => it != null && (KeepList.IsSoul(it) || KeepList.IsKey(it)
			|| it.type is Terraria.ID.ItemID.SharkFin or Terraria.ID.ItemID.TurtleShell
			|| Terraria.ID.ItemID.Sets.BossBag[it.type] || it.rare >= Terraria.ID.ItemRarityID.Pink);

		// 短挖:目标那一列找个落脚行(东西下面 0~2 行有地),StandAt 那里,最多挖 ShortDig 格、不放方块、不进禁挖区
		static bool TryShortDig(Player p, Item it, string firstWhy)
		{
			int x = (int)(it.Center.X / 16f), y = (int)(it.Center.Y / 16f);
			int row = y;
			for (int r = y; r <= y + 2; r++)
				if (Predicates.IsSolid(x, r + 1) || Predicates.IsSolid(x + 1, r + 1)) { row = r; break; }
			int reach = (int)(Vector2.Distance(p.Center, it.Center) / 16f) + 20;
			var guard = DigGuard.ForHunt(p, reach);
			string why = guard.Why(x, row);
			if (why != null)
			{
				DiagLog.Write($"{Log} {Name(it)} 走不到({firstWhy}),在禁挖区({why}),不挖");
				_noDigWhy = why;
				return false;
			}
			_job = NavRunner.ReserveId();
			_ph = Ph.Walk;
			_digging = true;
			DiagLog.Write($"{Log} {Name(it)} 走不到({firstWhy}),值钱:短挖过去,最多挖 {ShortDig} 格,站到 ({x},{row})");
			NavRunner.Go(_job, new StandAt(new TilePos(x, row)), noPlace: true, guard: guard, digCap: ShortDig);
			return true;
		}

		// 明确放弃:拉黑(Unreachable 逐次加长),这一趟也不再回头
		static void GiveUp(Player p, string why)
		{
			var item = _target;
			_job = 0;
			if (item != null)
			{
				_skip.Add(item);
				var e = Unreachable.NoteItem(item, why, _owner);
				if (_digging && e != null) e.DigFailed = true;
				_skipped.Add($"{item.Name}x{item.stack}({(int)(item.Center.X / 16f)},{(int)(item.Center.Y / 16f)}):够不着 {why},拉黑 {Unreachable.SecondsLeft(e)} 秒");
				DiagLog.Write($"{Log} 不捡了 {Name(item)}:够不着 {why},拉黑 {Unreachable.SecondsLeft(e)} 秒");
			}
			_digging = false;
			if (!Next(p)) Finish("done", "");
		}

		// 东西在人上方 2.5 格以外(漂着的碎片、挂在半空的)
		static bool Airborne(Player p, Item it) => it != null && it.active
			&& Vector2.Distance(p.Center, it.Center) > 40f && it.Center.Y < p.Top.Y + 8f;

		// 飞向这件东西:横向对准;在上面按跳(有翅膀就飞);差不多高了按跳+下(悬浮板悬停,别的翅膀就是慢慢落)
		static void AirSteer(Player p, Item it)
		{
			float dx = it.Center.X - p.Center.X, dy = it.Center.Y - p.Center.Y;
			p.controlLeft = dx < -10f;
			p.controlRight = dx > 10f;
			if (dy < -14f) { p.controlJump = true; p.controlDown = false; }
			else if (dy > 14f) { p.controlJump = false; }
			else { p.controlJump = true; p.controlDown = true; }
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			int left = p != null && p.active && IsRunning ? Candidates(p).Count() : 0;
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"only\":\"").Append(HttpServerSystem.JsonEscPublic(_onlyLabel)).Append('"')
			  .Append(",\"target\":\"").Append(HttpServerSystem.JsonEscPublic(_target != null ? Name(_target) : "")).Append('"')
			  .Append(",\"left\":").Append(left)
			  .Append(",\"radius\":").Append(_radius)
			  .Append(",\"widened\":\"").Append(HttpServerSystem.JsonEscPublic(_widened)).Append('"')
			  .Append(",\"picked\":[").Append(string.Join(",", _picked.Select(s => "\"" + HttpServerSystem.JsonEscPublic(s) + "\""))).Append(']')
			  .Append(",\"skipped\":[").Append(string.Join(",", _skipped.Select(s => "\"" + HttpServerSystem.JsonEscPublic(s) + "\""))).Append(']')
			  // 够不着、拉黑中的东西(11-19 二·补5 A):哪个、在哪、为什么、还拉黑几秒
			  .Append(",\"unreachable\":").Append(Unreachable.Json(kind: "item"))
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
