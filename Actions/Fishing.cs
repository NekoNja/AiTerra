using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 自动钓鱼:走到水边,抛竿,咬钩就收,一杆接一杆。走路归 nav2。
	// 咬钩看浮标:ai[1] < 0 且 localAI[1] != 0,这时按一下使用键就是收杆(Player.ItemCheck_CheckFishingBobbers)。
	// 手里换了东西浮标就没了,所以全程拿着 Use 锁;怪贴身时 Combat 会抢走,打完这里接着抛
	public static class Fishing
	{
		enum Ph { Idle, Walk, Cast, Wait, Reel, Done }

		const string Owner = "fishing";
		// 水池小于这么多格原版不出鱼
		const int MinPond = 75;
		const int ScanCells = 80;
		const int MaxPondChecks = 60;
		// 全世界找水时隔多少格看一眼
		const int FarCols = 8, FarRows = 4, FarMargin = 20;
		// 浮标抛多远。木钓竿的出手速度够 25 格,留余量
		const int CastCells = 16;
		const int MaxMissCasts = 6;
		const int CastWaitTicks = 100;
		const int ReelWaitTicks = 90;
		// 人被战斗带离岸边这么远就走回去
		const int StrayCells = 4;
		// 第几次抛往上抬多少,按距离的比例。抛进岸上时换一个弧度
		static readonly float[] Lobs = { 0.35f, 0.15f, 0.6f, 0f, 0.9f, 0.25f };

		// 水边这么近有椅子就去坐,站到离椅子这么多格,坐下时离椅子这么近才行
		const int ChairCells = 24;
		const int ChairStandCells = 2;
		const float SitPx = 56f;
		// 离椅子这么近以内,去椅子那一段不避水(渔场地板下面就是水)。最多走几段去椅子
		const int ChairNearCells = 30, MaxChairLegs = 3;
		static int _chairLegs, _shoreLegs;

		static Ph _ph = Ph.Idle;
		// 【尾巴钓鱼】(11-19 主播:鱼用鲸尾结拿自己尾巴钓,"目前寻路跟这个配合不是很好")。见 TailFish:
		// 尾巴尖离人中心最多 40px,原来按"看得见水面"挑的岸(离水十几格)根本够不着,CanUseItem 一直拒、聊天栏刷屏、卡在 Cast 到超时。
		// 尾巴模式:找"站着尾巴就够得着水面"的岸(TailFish.StandSpot),到了差几 px 就往水边挪一点(NudgeDir),抛竿前先算够不够得着,
		// 不够就重新走,不再对着空气按;被打怪/走位带走了,回到够得着的地方再抛
		static bool _tail;
		static int _tailLegs, _nudge, _castWait;
		const int MaxTailLegs = 3, MaxNudgeTicks = 120, TailCastWaitTicks = 25;
		static (int x, int y)? _chair;
		static (int x, int y) _pond, _stand;
		static int _size, _want, _bites, _misses, _frames, _ticks, _limit;
		static bool _pressed;
		static Dictionary<int, int> _before = new();
		static string _gained = "{}";

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;

		// 钓到想要的就收工(渔夫任务:身上有任务鱼了)。每次 Start 清掉,要用在 Start 之后设
		public static System.Func<bool> Until;
		// 钓哪种液体。渔夫任务的蜂蜜鱼要钓蜂蜜
		static int _liquid = LiquidID.Water;
		public static int LastPondSize => _size;
		public static bool Standing => _ph is Ph.Cast or Ph.Wait or Ph.Reel;

		// x、y 给了就钓那片水,没给就找身边最近的。catches 钓够这么多条停,seconds 到点停。
		// goal 给了就按目标钓(钓到某样东西 / 开够几个匣子),catches、seconds 不管,限时用 goal.MaxSeconds
		public static bool Start(int? x, int? y, int catches, int seconds, out string why, bool honey = false, string bait = null, FishGoal goal = null)
		{
			Until = null;
			_liquid = honey ? LiquidID.Honey : LiquidID.Water;
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (p.GetFishingConditions().PolePower <= 0) { why = "no_fishing_pole"; return false; }
			// 【点名用哪种鱼饵】(11-20 联机第六天:鱼拿到松露虫去钓猪鲨,/fish 一直用不上它)。原版挑饵(Player.Fishing_GetBait,IL 核对):
			// 先弹药栏 54~57、再背包 0~49,第一个 bait>0 的就是。鱼第一格弹药栏放着鲸尾结(Ai娘皮肤,鲸鱼一直算饵力 35),
			// 背包里的松露虫永远轮不到。给了 bait:把那件换到弹药栏第一格(原来那件挪到它的位置),钓完换回去
			if (IsRunning) Stop("重新开始");
			_wantBait = 0; _wrongBaitTicks = 0;
			if (!string.IsNullOrWhiteSpace(bait) && !PinBait(p, bait.Trim(), out why)) return false;
			var gear = p.GetFishingConditions();
			// 11-27 联机第五天(克):点名的饵换上去了原版却挑的别的饵,别开钓(以前会悄悄用鲸尾结钓)
			if (_wantBait > 0 && gear.BaitItemType != _wantBait)
			{ why = $"bait_not_picked: 点名的 {Lang.GetItemNameValue(_wantBait)} 换到弹药栏第一格了,原版挑的还是 {BaitName(p)},没开钓"; UnpinBait(p); _wantBait = 0; return false; }
			// 身上有鲸尾结、它却不算鱼饵(克身边 12 格没有鲸鱼等):写清为什么,别只回 no_bait
			if (gear.BaitPower <= 0) { why = TailFish.KnotIdleWhy(p) ?? NoBaitWhy(p); UnpinBait(p); return false; }
			if (FindPond(p, x, y) is not { } pond) { why = "no_pond_nearby"; UnpinBait(p); return false; }
			// 【松露虫只在海边有用】(11-29 实测:克弹药栏第一格是松露虫,湖里钓 40 秒 0 咬钩,TerraBlind 对照组一样)。
			// 原版 Projectile.FishingCheck:饵是松露虫就不出鱼,只在离世界左右边 380 格内、水超过 1000 格时引猪鲨。
			// 没点名要松露虫:换一种别的饵到弹药栏第一格(钓完换回);点名了又不在海边:说清楚,不开钓
			if (gear.BaitItemType == ItemID.TruffleWorm && !OceanForTruffle(pond.x))
			{
				if (_wantBait == ItemID.TruffleWorm)
				{ why = $"truffle_worm_not_ocean: 松露虫只在海边(离世界左右边 {TruffleEdge} 格内、大片海水)引猪鲨,别的水里钓不到任何东西;水池 ({pond.x},{pond.y}) 不在海边。换别的饵,或者去海边"; UnpinBait(p); return false; }
				int other = BestBaitExcept(p, ItemID.TruffleWorm);
				if (other <= 0) { why = "no_bait: 身上只有松露虫,它只在海边引猪鲨,别的水里钓不到任何东西;先买/抓别的鱼饵"; UnpinBait(p); return false; }
				if (!PinBaitType(p, other, out why)) { UnpinBait(p); return false; }
				gear = p.GetFishingConditions();
				DiagLog.Write($"[fish] 第一个饵是松露虫、水池不在海边,自动换成 {Lang.GetItemNameValue(other)}");
			}
			if (ThrowItems.FreeSlots() == 0) { why = "inventory_full"; UnpinBait(p); return false; }
			// 按匣子数钓、要边钓边开:开一个匣子要 4 个空格,不够就别开工(11-24 实测背包剩 1 格,钓了 16 竿一个匣子都开不了)
			if (goal != null && goal.Open && goal.Crates > 0 && OpenBags.FreeSlots(p) < CrateRoom)
			{ why = $"inventory_full: 按匣子钓要边钓边开,开一个匣子要 {CrateRoom} 个空格,现在只剩 {OpenBags.FreeSlots(p)} 格。先 tb_stash(keep 写要开的匣子)腾出地方"; UnpinBait(p); return false; }

			_pond = (pond.x, pond.y);
			var kind = TailFish.Mode(p);
			_tail = kind == TailFish.Kind.Tail;
			_rodFallback = false;
			_tailLegs = _nudge = _castWait = 0;
			// 尾巴钓不坐椅子:坐下人的位置会变,尾巴够不着;而且椅子一般离水远
			_chair = _tail ? null : ChairNear(pond.x, pond.y);
			_size = pond.size;
			_realSize = RealPondSize(pond.x, pond.y);
			_want = goal != null ? int.MaxValue : System.Math.Max(1, catches);
			_limit = (goal != null ? System.Math.Max(60, goal.MaxSeconds) : System.Math.Max(10, seconds)) * 60;
			GoalBegin(p, goal);
			_bites = _misses = _frames = _ticks = 0;
			_chairLegs = 0; _shoreLegs = 0; _repicks = 0;
			_pressed = false;
			_before = Inventory(p);
			// 开工时身上的鱼饵种类:收获里不算它们(松露虫这类"更好的体验"用了不消耗的,数量会跳成一大堆,11-20 收获里报了松露虫 9971)
			_baitTypes = new HashSet<int>(p.inventory.Take(58).Where(it => it != null && !it.IsAir && it.bait > 0).Select(it => it.type));
			_noBaitTicks = 0;
			_gained = "{}";
			Outcome = "running";
			Reason = "";
			DiagLog.Write($"[fish] 开工 水池({pond.x},{pond.y}) {PondSizeText()}(原版量的 {pond.size}) {_pickNote} 渔力{gear.FinalFishingLevel} 鱼饵 {BaitDesc(p)} {(_goal != null ? "目标:" + GoalText() : $"要{_want}条")}{(kind == TailFish.Kind.Tail ? " 用尾巴钓(鲸尾结)" : kind == TailFish.Kind.Pet ? " 拿小鲸鱼当鱼饵(鲸尾结)" : "")}");
			GoShore(p);
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk) { RecedingNav.Stop(); NavRunner.Cancel(); }
			Reel(Main.LocalPlayer);
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			var p = Main.LocalPlayer;
			AxisLock.Release(Owner);
			if (p != null && p.sitting.isSitting) p.sitting.SitUp(p);
			// 目标钓鱼被叫停/失败:原因后面带上进度(开了几个匣子、出没出),agent 好决定还钓不钓
			if (_goal != null && p != null && !reason.Contains("咬钩 ")) reason = (reason.Length > 0 ? reason + "。" : "") + GoalProgress(p);
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			_gained = GainedJson(p);
			UnpinBait(p);
			KnotHome(p);
			DiagLog.Write($"[fish] 结束 {outcome} {reason} 咬钩{_bites} 收获{_gained}");
		}

		// 11-25 鱼 八:鲸尾结尾巴钓要离水面 2 格内、不隔墙,空岛水池、家附近的水都够不着,只有海边能钓;背包里明明有钓竿,也不提一句。
		// 尾巴够不着时身上有钓竿就改用钓竿(按普通钓鱼找岸,看得见水面就能抛),这一趟不再用尾巴
		static bool _rodFallback;
		static int _repicks;   // 水池的水没了、换过几次水池
		static bool RodInstead(Player p, string why)
		{
			if (!_tail || PoleSlot(p) < 0) return false;
			_tail = false; _rodFallback = true;
			_shoreLegs = 0;
			_chair = ChairNear(_pond.x, _pond.y);
			DiagLog.Write($"[fish] 尾巴钓不了({why}),身上有钓竿 {p.inventory[PoleSlot(p)].Name},改用钓竿钓");
			GoShore(p);
			return true;
		}

		static void GoShore(Player p)
		{
			var here = ((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f));
			if (_tail) { GoTailShore(p, here); return; }
			if (_chair is { } chair)
			{
				float toChair = Vector2.Distance(p.Center, new Vector2(chair.x * 16f + 8f, chair.y * 16f));
				if (toChair > SitPx && _chairLegs < MaxChairLegs)
				{
					// 椅子占着格站不上去,走到旁边再坐。
					// 【渔场里的椅子挨着水】(11-13 联机直播):渔场地板是铺在水面上的平台,水会渗进平台格,
					// 寻路的"离水 1 格"把椅子旁当成水里、改去岸上,停在门外 (4295,103) 隔着墙看不到水面,报"看不到水面"。
					// 远的时候先照常走到附近(不下水),离椅子 ChairNearCells 格以内这一段不避水,直接走进渔场
					bool near = toChair <= ChairNearCells * 16f;
					_chairLegs++;
					_ph = Ph.Walk;
					DiagLog.Write($"[fish] 去椅子 ({chair.x},{chair.y}) 第{_chairLegs}段{(near ? ",不避水" : "")}");
					NavRunner.Go(NavRunner.ReserveId(), new NearestStand(new TilePos(chair.x, chair.y), ChairStandCells), ignoreWater: near);
					return;
				}
			}
			else if (Vector2.Distance(p.Center, new Vector2(_pond.x * 16f, _pond.y * 16f)) > CastCells * 16f || SurfaceInSight(p) == null)
			{
				// 目标在水里,nav2 会停在最近的岸上
				_ph = Ph.Walk;
				// 【先挑一格看得到水面的岸】(11-15 大肥鱼:tb_fish 给了水面坐标,寻路把水里的目标改到"最近的岸",
				// 那格常常隔着坡/墙看不到水面,报"走到水边了但看不到水面",钓不了)。找不到再按老办法
				_shoreLegs++;
				if (ShoreSpot(p) is { } spot)
				{
					DiagLog.Write($"[fish] 去岸边 ({spot.x},{spot.y}),从那里看得到水面 第{_shoreLegs}段");
					RecedingNav.Start(spot.x, spot.y, RecedingNav.Mode.Stand);
				}
				else RecedingNav.Start(_pond.x, _pond.y, RecedingNav.Mode.Stand);
				return;
			}
			_stand = here;
			Sit(p);
			_ph = Ph.Cast;
			_frames = 0;
		}

		// 尾巴钓鱼找岸:站着够得着就原地钓;不然去最近的"站那儿尾巴够得着水面"的格子(最多走 MaxTailLegs 段)
		static void GoTailShore(Player p, (int x, int y) here)
		{
			if (!TailFish.BodyWet(p.position, p.width, p.height) && TailFish.Reach(p.Center, TailFish.TipReach - 1f, _liquid, out _, out _))
			{
				_stand = here;
				_ph = Ph.Cast;
				_frames = _nudge = _castWait = 0;
				return;
			}
			// 11-24 鱼文第 11 条:西边海岸太高,tb_fish 连走 3 段都够不着水("岸比水面高")。现在:给的点附近的岸不行,
			// 就沿同一片水面(TailFish.StandSpotAlong,两边各 160 列)找低一点的岸,跳过已经站过的地方,走过去;
			// 段数用完了也在失败回包里给一个应该钓得到的站位
			if (_tailLegs >= MaxTailLegs)
			{
				var alt = TailFish.StandSpotAlong(p, _pond.x, _pond.y, _liquid, here, 6);
				if (RodInstead(p, "走了 " + _tailLegs + " 段尾巴还够不到水面")) return;
				Finish("failed", $"尾巴够不到水面:走了 {_tailLegs} 段还停在 ({here.x},{here.y}),尾巴尖离人最多 2.5 格,岸比水面高或隔着墙就够不着。"
					+ (alt is { } a ? $"同一片水低一点的岸:站到 ({a.x},{a.y}) 再发 tb_fish(水面给 ({a.wx},{a.wy}))" : "这片水两边 160 列内没找到低岸,换一片水")
					+ $" {RecedingNav.LastDetail}");
				return;
			}
			(int x, int y) spot;
			if (TailFish.StandSpot(p, _pond.x, _pond.y, _liquid) is { } s0 && !(_tailLegs > 0 && System.Math.Abs(s0.x - here.x) <= 1 && System.Math.Abs(s0.y - here.y) <= 1 && _tailLegs >= 2))
				spot = s0;
			else if (TailFish.StandSpotAlong(p, _pond.x, _pond.y, _liquid, here, _tailLegs > 0 ? 6 : 0) is { } s1)
			{
				spot = (s1.x, s1.y);
				DiagLog.Write($"[fish] 水面 ({_pond.x},{_pond.y}) 附近的岸够不着,沿水面找到低岸 ({s1.x},{s1.y})(水面 {s1.wx},{s1.wy})");
			}
			else
			{
				if (RodInstead(p, "两边 160 列内没有尾巴够得着水的岸")) return;
				Finish("failed", $"尾巴够不到水面:水面 ({_pond.x},{_pond.y}) 旁边、沿水面两边 160 列内都没有站着尾巴就够得着水的岸(要离水面 2 格以内、不隔墙),换一片水;身上没有钓竿,有的话会自动改用钓竿");
				return;
			}
			_tailLegs++;
			// 那格就在脚下或隔壁:不用寻路(11-19 实测寻路去自己站的那格规划 12 秒报 budget 失败),直接进 Cast 让 NudgeDir 挪那几 px
			if (System.Math.Abs(spot.x - here.x) <= 1 && System.Math.Abs(spot.y - here.y) <= 1)
			{
				DiagLog.Write($"[fish] 尾巴钓鱼:够得着的岸 ({spot.x},{spot.y}) 就在脚边,原地挪一下 第{_tailLegs}段");
				_stand = here;
				_ph = Ph.Cast;
				_frames = _nudge = _castWait = 0;
				return;
			}
			_ph = Ph.Walk;
			DiagLog.Write($"[fish] 尾巴钓鱼:去 ({spot.x},{spot.y}),站那儿尾巴够得着水面 第{_tailLegs}段");
			RecedingNav.Start(spot.x, spot.y, RecedingNav.Mode.Stand);
		}

		// 【钓鱼时走位/寻路别拉人】(11-19 主播)。浮标在水里时连移动一起锁上:走位(Dodge)拿不到 Move 就不动,
		// 尾巴/鱼线不会被拽断。怪贴身或挨打时 Combat 抢手会连这几把锁一起收走(Combat.cs "放置以外的持有者一律抢"),那时走位照常躲。
		// 血不到一半或有 boss 在场就不锁,保命要紧
		static void HoldStill(Player p)
		{
			bool safe = p.statLife * 2 >= p.statLifeMax2 && !Main.CurrentFrameFlags.AnyActiveBossNPC;
			const Ax Feet = Ax.Move | Ax.Jump | Ax.Vertical;
			if (safe)
			{
				if (!AxisLock.Has(Owner, Ax.Move)) AxisLock.Take(Owner, Ax.Use | Feet, () => IsRunning);
			}
			else if (AxisLock.Has(Owner, Ax.Move)) { AxisLock.Release(Owner); AxisLock.Take(Owner, Ax.Use, () => IsRunning); }
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }

			_ticks++;
			if (_ph == Ph.Walk)
			{
				if (RecedingNav.Active || NavRunner.Busy) return;
				// 限时从到了水边算,路上走多久都不算
				_ticks = 0;
				_stand = ((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f));
				// 尾巴钓:到了就进 Cast,够不够得着在 TailCast 里看(差几 px 挪一下,差得远再走一段)
				if (_tail) { _ph = Ph.Cast; _frames = _nudge = _castWait = 0; return; }
				// 去椅子的第一段只走到附近:还够不着椅子就接着走下一段(这次不避水)
				if (_chair is { } ch && _chairLegs < MaxChairLegs
					&& Vector2.Distance(p.Center, new Vector2(ch.x * 16f + 8f, ch.y * 16f)) > SitPx) { GoShore(p); return; }
				if (SurfaceInSight(p) == null && _chair == null && _shoreLegs < 3 && ShoreSpot(p) is { } again
					&& (again.x != _stand.x || System.Math.Abs(again.y - _stand.y) > 1))
				{
					// 到了还看不到:从现在的位置再挑一格岸走过去(最多 3 段)
					_ph = Ph.Walk;
					_shoreLegs++;
					DiagLog.Write($"[fish] 在 ({_stand.x},{_stand.y}) 看不到水面,换到 ({again.x},{again.y}) 第{_shoreLegs}段");
					RecedingNav.Start(again.x, again.y, RecedingNav.Mode.Stand);
					return;
				}
				// 水流走了(选的时候是一股正在淌的水,或者被人放干了):从现在的位置重新找一片水,最多换 2 次
				if (SurfaceInSight(p) == null && !_tail && !PondStillThere() && _repicks < 2
					&& FindPond(p, null, null) is { } moved && (moved.x != _pond.x || moved.y != _pond.y))
				{
					_repicks++;
					DiagLog.Write($"[fish] 水池({_pond.x},{_pond.y}) 的水没了,换到 ({moved.x},{moved.y}) {moved.size}格 第{_repicks}次");
					_pond = (moved.x, moved.y);
					_size = moved.size;
					_realSize = RealPondSize(moved.x, moved.y);
					_chair = ChairNear(moved.x, moved.y);
					_chairLegs = 0; _shoreLegs = 0;
					GoShore(p);
					return;
				}
				if (SurfaceInSight(p) == null)
				{
					string nav =_chair != null ? $"去椅子走了 {_chairLegs} 段没走到,停在 ({_stand.x},{_stand.y}),看 /nav2/status" : RecedingNav.LastDetail;
					Finish("failed", $"走到水边了但看不到水面 {nav}"); return;
				}
				Sit(p);
				_ph = Ph.Cast;
				_frames = 0;
				return;
			}

			if (_goal != null) GoalTick(p);
			if (Stopping(p) is { } why) { Reel(p); Finish(why.Length == 0 || _bites > 0 || why.StartsWith("goal_reached") || why.StartsWith("crates_done") ? "done" : "failed", why); return; }

			// 手被战斗拿走时等它打完。浮标跟着手没了,打完重新抛
			if (Combat.HoldsHand || !AxisLock.Take(Owner, Ax.Use, () => IsRunning)) { _ph = Ph.Cast; _frames = 0; return; }

			if (System.Math.Abs((int)(p.Center.X / 16f) - _stand.x) > StrayCells || System.Math.Abs((int)(p.Center.Y / 16f) - _stand.y) > StrayCells)
			{
				if (LootPickup.FoeNear(p)) return;
				DiagLog.Write("[fish] 人被带走了,走回岸边");
				AxisLock.Release(Owner);
				Reel(p);
				GoShore(p);
				return;
			}

			int pole = PoleSlot(p);
			if (pole < 0) { Finish("failed", "no_fishing_pole"); return; }
			if (p.itemAnimation == 0) p.selectedItem = pole;

			var bobber = Bobber(p);
			HoldStill(p);
			switch (_ph)
			{
				case Ph.Cast: Cast(p, bobber); break;
				case Ph.Wait: Wait(p, bobber); break;
				case Ph.Reel:
					if (bobber == null || ++_frames > ReelWaitTicks) { _ph = Ph.Cast; _frames = 0; }
					break;
			}
			if (_tail) TraceBobber(p, bobber);
		}

		// 尾巴钓鱼调试:浮标没收线就没了时记一行它最后的样子和手上拿的东西(11-19 查"抛下去一秒就没了")
		static int _trackId = -1;
		static Projectile _trackProj;
		static string _trackLast = "";
		static void TraceBobber(Player p, Projectile bobber)
		{
			if (bobber != null)
			{
				_trackId = bobber.identity;
				_trackProj = bobber;
				_trackLast = $"浮标({bobber.Center.X:0},{bobber.Center.Y:0}) ai0={bobber.ai[0]} ai1={bobber.ai[1]:0} wet={bobber.wet} left={bobber.timeLeft} 人({p.Center.X:0},{p.Center.Y:0}) 手={p.HeldItem?.Name} anim={p.itemAnimation}";
				return;
			}
			if (_trackId < 0) return;
			// 被收线(还活着、ai0=1)还是直接没了(active=false)
			string how = _trackProj != null && _trackProj.active && _trackProj.identity == _trackId ? $"被收线 ai0={_trackProj.ai[0]}" : "直接消失";
			if (_ph != Ph.Reel) DiagLog.Write($"[fish] 尾巴浮标没了(没在收线,{how}) 最后:{_trackLast} 现在 人({p.Center.X:0},{p.Center.Y:0}) 手={p.HeldItem?.Name} anim={p.itemAnimation} use={p.controlUseItem} 阶段={_ph}");
			_trackId = -1;
			_trackProj = null;
		}

		// 该收工就返回原因,钓够了是空串,还要接着钓返回 null
		static string Stopping(Player p)
		{
			if (Until != null && Until()) return "";
			if (_goal != null && GoalStop(p) is { } g) return g;
			if (_bites >= _want) return "";
			if (_ticks >= _limit) return _goal != null ? $"time_up: 钓了 {_limit / 3600} 分钟到点了,{GoalProgress(p)}" : "time_up";
			// 【点名的饵钓着钓着没了 / 被别的饵顶掉,就停】(11-27 联机第五天 克:/fish {"bait":"松露虫"} 回 ok,实际用鲸尾结钓上破布。
			// 那次是小鲸鱼正被抱去开存钱罐,鲸尾结饵力临时是 0,原版挑了背包里的松露虫,PinBait 当"本来就是"没挪格;小鲸鱼放回来鲸尾结又排第一)。
			// 用完了 → bait_used_up;还有但原版挑的别的 → bait_not_picked。和没饵一样连着 2 秒才算,有人在动背包时不判
			if (_wantBait > 0)
			{
				string wrong = null;
				if (!InventoryUi.HumanHandling(p) && Main.mouseItem.IsAir)
				{
					int left = BaitCount(p, _wantBait);
					if (left == 0) wrong = $"bait_used_up: 点名的鱼饵 {Lang.GetItemNameValue(_wantBait)} 用完了,没换别的饵接着钓(现在原版会挑:{BaitName(p)})";
					else if (p.GetFishingConditions().BaitItemType != _wantBait)
						wrong = $"bait_not_picked: 点名的 {Lang.GetItemNameValue(_wantBait)} 还有 {left} 个,但原版现在挑的是 {BaitName(p)}(多半被挪了格或别的饵排到了前面),停下没接着钓";
				}
				if (wrong == null) _wrongBaitTicks = 0;
				else if (++_wrongBaitTicks >= NoBaitTicks) return wrong;
				else return null;
			}
			// 【没饵要连着 2 秒才算】(11-20:鱼开工 15 秒就报 no_bait 收工,那会儿主播正在点鱼的窗口(ui-block mouseIface),
			// 饵多半被拿到光标上/挪了格)。有人在动背包、光标上拿着东西时不判,等放回去
			if (p.GetFishingConditions().BaitPower <= 0)
			{
				if (InventoryUi.HumanHandling(p) || !Main.mouseItem.IsAir) { _noBaitTicks = 0; return null; }
				if (++_noBaitTicks >= NoBaitTicks) return NoBaitWhy(p);
				return null;
			}
			_noBaitTicks = 0;
			if (ThrowItems.FreeSlots() > 0) return null;
			// 目标钓鱼背包满了:说清进度,存完发同样的参数接着钓(已开的匣子不会重算,要重新数就少给几个)
			return _goal != null ? $"inventory_full: 背包满了,{GoalProgress(p)}。先 tb_stash 存东西,再发同样的 /fish 接着钓" : "inventory_full";
		}

		const int NoBaitTicks = 120;
		static int _noBaitTicks;
		// 11-27:这一趟点名的鱼饵(0 = 没点名,原版挑啥用啥),和它连着不对的帧数
		static int _wantBait, _wrongBaitTicks;
		static int BaitCount(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] is { IsAir: false } it && it.type == type) n += it.stack;
			return n;
		}
		static HashSet<int> _baitTypes = new();

		static string NoBaitWhy(Player p)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] is { IsAir: false } it && it.bait > 0) n += it.stack;
			return n == 0 ? "no_bait: 背包和弹药栏里没有鱼饵" : $"no_bait: 身上有鱼饵 {n} 个但原版没挑上(看 /fish_status 的 bait)";
		}

		// 原版这一竿会用哪个饵
		static string BaitName(Player p)
		{
			if (p == null) return "";
			int t = p.GetFishingConditions().BaitItemType;
			return t > 0 ? Lang.GetItemNameValue(t) : "无";
		}

		// 【11-30 传奇档第 18 条:看不出用的是哪种鱼饵】学徒/熟手/大师诱饵分格放,/fish 回包只有 ok,鱼看不出这一竿用的哪种。
		// 现在 /fish 回包和 /fish_status 都写:这一竿的饵(名字、id、饵力、还剩几个、在哪一格)、渔力、身上别的饵
		static string BaitDesc(Player p)
		{
			if (p == null) return "";
			var g = p.GetFishingConditions();
			if (g.BaitItemType <= 0) return "无";
			int slot = BaitSlotOf(p, g.BaitItemType);
			return $"{Lang.GetItemNameValue(g.BaitItemType)}(饵力 {g.BaitPower}" + (TailFish.IsKnot(slot >= 0 ? p.inventory[slot] : null) ? ",不消耗" : $",还剩 {BaitCount(p, g.BaitItemType)} 个")
				+ (slot >= 0 ? $",第 {slot} 格{(slot >= 54 ? "(弹药栏)" : "")}" : "") + ")";
		}

		// 原版挑饵的顺序:弹药栏 54~57、再背包 0~49,第一个这种饵所在的格
		static int BaitSlotOf(Player p, int type)
		{
			for (int i = 54; i < 58 && i < p.inventory.Length; i++) if (p.inventory[i] is { IsAir: false } it && it.type == type) return i;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++) if (p.inventory[i] is { IsAir: false } it && it.type == type) return i;
			return -1;
		}

		// 身上所有鱼饵(按种类合计):[{"name","id","power","count","slot"}]。鲸尾结 bait 可能临时是 0,也列上
		static string BaitsJson(Player p)
		{
			if (p == null) return "[]";
			var seen = new Dictionary<int, (int power, int count, int slot)>();
			foreach (int i in Enumerable.Range(54, 4).Concat(Enumerable.Range(0, 50)))
			{
				if (i >= p.inventory.Length || p.inventory[i] is not { IsAir: false } it || (it.bait <= 0 && !TailFish.IsKnot(it))) continue;
				seen[it.type] = seen.TryGetValue(it.type, out var s) ? (s.power, s.count + it.stack, s.slot) : (it.bait, it.stack, i);
			}
			return "[" + string.Join(",", seen.Select(kv => "{\"name\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(kv.Key)) + "\",\"id\":" + kv.Key
				+ ",\"power\":" + kv.Value.power + ",\"count\":" + kv.Value.count + ",\"slot\":" + kv.Value.slot + "}")) + "]";
		}

		// /fish 开工回包里要的:这一竿的饵、渔力、水池、挑这片水的理由(第 18、19 条)
		public static string StartInfoJson()
		{
			var p = Main.LocalPlayer;
			if (p == null) return "{}";
			var g = p.GetFishingConditions();
			var sb = new StringBuilder("{");
			sb.Append("\"bait\":\"").Append(HttpServerSystem.JsonEscPublic(BaitName(p))).Append('"')
			  .Append(",\"bait_id\":").Append(g.BaitItemType)
			  .Append(",\"bait_power\":").Append(g.BaitPower)
			  .Append(",\"bait_desc\":\"").Append(HttpServerSystem.JsonEscPublic(BaitDesc(p))).Append('"')
			  .Append(",\"power\":").Append(g.FinalFishingLevel)
			  .Append(",\"baits\":").Append(BaitsJson(p))
			  .Append(",\"pond\":[").Append(_pond.x).Append(',').Append(_pond.y).Append(']')
			  .Append(",\"pond_size\":").Append(_realSize)
			  .Append(",\"pond_size_text\":\"").Append(HttpServerSystem.JsonEscPublic(PondSizeText())).Append('"')
			  .Append(",\"pond_pick\":\"").Append(HttpServerSystem.JsonEscPublic(_pickNote)).Append('"');
			string knot = KnotWhere(p);
			if (knot.Length > 0) sb.Append(",\"knot\":\"").Append(HttpServerSystem.JsonEscPublic(knot)).Append('"');
			return sb.Append('}').ToString();
		}

		// 鲸尾结在哪一格、现在是不是这一竿的饵(第 22 条:大师诱饵换进弹药栏第一格后鲸尾结去了哪,回包里写清楚)
		static string KnotWhere(Player p)
		{
			if (p == null || TailFish.KnotType <= 0) return "";
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (TailFish.IsKnot(p.inventory[i]))
					return $"鲸尾结在第 {i} 格{(i >= 54 ? "(弹药栏)" : i < 10 ? "(快捷栏)" : "(背包)")}" + (TailFish.KnotIsBait(p) ? ",这一竿用它" : $",这一竿用的是 {BaitName(p)}");
			return "";
		}

		// 【11-30 第 22 条】点名的饵/手动换进弹药栏第一格的饵用完了、弹药栏第一格空着,鲸尾结在背包里:把它放回弹药栏第一格(它的老位置)。
		// 原版照样会挑背包里的鲸尾结,这一步只是让它回到人记得的地方,不在背包里跟着存箱/腾格的规则跑
		static void KnotHome(Player p)
		{
			if (p == null || TailFish.KnotType <= 0) return;
			if (p.inventory[BaitSlot] is { IsAir: false }) return;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				if (!TailFish.IsKnot(p.inventory[i])) continue;
				(p.inventory[BaitSlot], p.inventory[i]) = (p.inventory[i], p.inventory[BaitSlot]);
				SyncSlots(p, BaitSlot, i);
				DiagLog.Write($"[fish] 弹药栏第一格空了,鲸尾结从第 {i} 格放回弹药栏第一格");
				return;
			}
		}

		// ── 点名鱼饵:换到弹药栏第一格(54),钓完换回 ──
		const int BaitSlot = 54;
		static int _pinFrom = -1, _pinType, _pinBackType;

		static bool PinBait(Player p, string want, out string why)
		{
			why = "";
			_pinFrom = -1;
			var pool = p.inventory.Take(58).Where(it => it != null && !it.IsAir && it.bait > 0).ToList();
			string amb = "";
			int type = want is "松露虫" or "松露" ? ItemID.TruffleWorm : Stash.PickType(pool, want, out amb);
			if (type <= 0) { why = type < 0 ? "bait_ambiguous: " + amb : $"bait_not_in_inventory: 身上没有叫 {want} 的鱼饵"; return false; }
			return PinBaitType(p, type, out why);
		}

		static bool PinBaitType(Player p, int type, out string why)
		{
			why = "";
			_pinFrom = -1;
			int from = -1;
			for (int i = 54; i < 58 && from < 0; i++) if (p.inventory[i] is { IsAir: false } it && it.type == type && it.bait > 0) from = i;
			for (int i = 0; i < 50 && from < 0; i++) if (p.inventory[i] is { IsAir: false } it && it.type == type && it.bait > 0) from = i;
			if (from < 0) { why = $"bait_not_in_inventory: 身上没有 {Lang.GetItemNameValue(type)}(或它不算鱼饵)"; return false; }
			// 11-27:"本来就是"只在它已经在弹药栏第一格时才算。以前不在第一格也算(那会儿排前面的鲸尾结饵力临时是 0),
			// 等鲸尾结饵力回来就被顶掉,悄悄用鲸尾结钓了。现在不在第一格一律换过去
			if (from == BaitSlot)
			{
				if (p.GetFishingConditions().BaitItemType == type) { DiagLog.Write($"[fish] 鱼饵本来就是 {Lang.GetItemNameValue(type)}(已在弹药栏第一格)"); _wantBait = type; return true; }
				why = $"bait_not_picked: {Lang.GetItemNameValue(type)} 在弹药栏第一格,原版还是没挑它"; return false;
			}
			_wantBait = type;
			var back = p.inventory[BaitSlot];
			(p.inventory[BaitSlot], p.inventory[from]) = (p.inventory[from], back);
			SyncSlots(p, BaitSlot, from);
			_pinFrom = from; _pinType = type; _pinBackType = back?.IsAir == false ? back.type : 0;
			DiagLog.Write($"[fish] 点名鱼饵 {Lang.GetItemNameValue(type)}:从第 {from} 格换到弹药栏第一格,原来的 {(back?.IsAir == false ? back.Name : "空格")} 挪到第 {from} 格,钓完换回;现在原版挑的饵:{BaitName(p)}");
			return true;
		}

		// 原版松露虫引猪鲨的位置:离世界左右边 380 格以内(Projectile.FishingCheck)
		const int TruffleEdge = 380;
		static bool OceanForTruffle(int x) => x < TruffleEdge || x > Main.maxTilesX - TruffleEdge;

		// 身上除了 except 以外饵力最高的鱼饵(背包 + 弹药栏),没有返回 0
		static int BestBaitExcept(Player p, int except)
		{
			int best = 0, bestPower = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false } it && it.bait > bestPower && it.type != except) { best = it.type; bestPower = it.bait; }
			return best;
		}

		static void UnpinBait(Player p)
		{
			if (_pinFrom < 0 || p == null) return;
			int from = _pinFrom;
			_pinFrom = -1;
			var a = p.inventory[BaitSlot];
			var b = p.inventory[from];
			int aType = a?.IsAir == false ? a.type : 0, bType = b?.IsAir == false ? b.type : 0;
			// 鱼饵用完了(那格空了)也换回去;两格被别人动过就不动
			if ((aType == _pinType || aType == 0) && bType == _pinBackType)
			{
				(p.inventory[BaitSlot], p.inventory[from]) = (b, a);
				SyncSlots(p, BaitSlot, from);
				DiagLog.Write($"[fish] 点名鱼饵换回原位(第 {from} 格 ↔ 弹药栏第一格)");
			}
			else DiagLog.Write($"[fish] 点名鱼饵没换回:两格被动过(弹药栏第一格={aType},第{from}格={bType})");
		}

		static void SyncSlots(Player p, params int[] slots)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return;
			foreach (int s in slots) NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: s);
		}

		static void Cast(Player p, Projectile bobber)
		{
			if (bobber == null)
			{
				if (_tail) { TailCast(p); return; }
				if (p.itemAnimation > 0 || p.itemTime > 0) return;
				if (SurfaceInSight(p) is not { } spot) { Finish("failed", "看不到水面"); return; }
				if (_pressed) { _pressed = false; return; }
				float lob = Lobs[_misses % Lobs.Length];
				var target = new Vector2(spot.x * 16f + 8f, spot.y * 16f + 8f);
				float dist = Vector2.Distance(p.Center, target);
				Cursor.AimPx(target.X, target.Y - dist * lob);
				p.controlUseItem = true;
				_pressed = true;
				_frames = 0;
				return;
			}
			_castWait = _nudge = 0;
			// 尾巴抛进水了就把"没抛进"清零:那几次多半是浮标被半路收回(见 TraceBobber),不是够不着
			// 【找岸段数抛进水就清零】(11-24 按目标钓实测:段数整轮累计,钓几分钟里被打怪/走位带离岸 3 回就报"尾巴够不到水面"收工,
			// 长时间钓(until_item/crates 默认 30 分钟)撑不住。现在只算"连着几段都没抛进水")
			if (bobber.wet) { if (_tail) { _misses = 0; _tailLegs = 0; } _ph = Ph.Wait; _frames = 0; return; }
			// 落在岸上不动了,或者飞太久都没进水:收回来换个弧度
			if (++_frames > CastWaitTicks || (bobber.velocity.LengthSquared() < 0.01f && _frames > 20))
			{
				if (++_misses > MaxMissCasts) { Reel(p); Finish("failed", "抛不进水里"); return; }
				Reel(p);
				_ph = Ph.Reel;
				_frames = 0;
			}
		}

		// 尾巴抛竿:先按 Ai娘皮肤 同一套算法算尾巴够不够得着水面,够得着才按(光标摆在尾巴尖那一点,它按光标在哪边挑水);
		// 差几 px 就往水边挪一下;差得远重新找岸。不再像原来那样够不着也一直按、聊天栏刷"靠近岸边……"
		static void TailCast(Player p)
		{
			if (p.itemAnimation > 0 || p.itemTime > 0) return;
			if (_pressed) { _pressed = false; return; }
			// 泡在水里(被打下去、导航停进了浅水):人会漂,尾巴尖一跑到人背后 Ai娘皮肤 就把尾巴收回,先上岸
			bool wet = TailFish.BodyWet(p.position, p.width, p.height);
			// 人在半空(打完怪刚跳完、被击退)先等落地再看够不够得着:半空里量尾巴尖必然够不着,以前直接算一段去重新找岸
			if (!wet && System.Math.Abs(p.velocity.Y) > 0.5f && !p.sitting.isSitting) return;
			if (wet || !TailFish.Reach(p.Center, TailFish.TipReach - 1f, _liquid, out var tip, out _))
			{
				if (!wet && _nudge < MaxNudgeTicks && AxisLock.Has(Owner, Ax.Move) && TailFish.NudgeDir(p, _liquid, out int dir, out int px))
				{
					if (_nudge == 0) DiagLog.Write($"[fish] 尾巴差 {px}px 够不着水面,往{(dir > 0 ? "右" : "左")}挪");
					_nudge++;
					// 点着走:速度到 1px/帧就松手滑过去,停了再看(一直按会冲过头掉进池子)
					if (System.Math.Abs(p.velocity.X) < 1f) { p.controlLeft = dir < 0; p.controlRight = dir > 0; }
					return;
				}
				DiagLog.Write($"[fish] 尾巴够不着水面 人在 ({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}){(wet ? " 泡在水里" : "")},重新找岸");
				_nudge = 0;
				AxisLock.Release(Owner);
				GoShore(p);
				return;
			}
			// 刚挪过还在滑:停稳再抛,不然抛出去那一下人又滑出够得着的范围
			if (System.Math.Abs(p.velocity.X) > 0.3f || System.Math.Abs(p.velocity.Y) > 0.5f) return;
			// 上一竿的浮标还在往回收:这时按一下原版只会再收一次线,不出新浮标(11-19 日志"旧浮标=还在"那几次全算成了没抛进)。等它收完
			if (TailFish.MyBobber(p) != null) { _castWait = 0; return; }
			if (_castWait > 0)
			{
				// 按过了还没出浮标:Ai娘皮肤 那边拒了(和我们算的差一点)。等一会儿再按,连着几次就放弃
				if (++_castWait < TailCastWaitTicks) return;
				_castWait = 0;
				if (++_misses > MaxMissCasts) { Finish("failed", "尾巴伸不进水里:抛了几次都没出浮标(Ai娘皮肤 判定够不着水面)"); return; }
				DiagLog.Write($"[fish] 尾巴抛竿没出浮标,第{_misses}次");
				return;
			}
			Cursor.AimPx(tip.X, tip.Y);
			p.controlUseItem = true;
			_pressed = true;
			_castWait = 1;
			_frames = 0;
			DiagLog.Write($"[fish] 尾巴抛竿 尾巴尖({tip.X:0},{tip.Y:0}) 人({p.Center.X:0},{p.Center.Y:0}) 手={p.HeldItem?.Name} release={p.releaseUseItem} 旧浮标={(TailFish.MyBobber(p) != null ? "还在" : "无")}");
		}

		static void Wait(Player p, Projectile bobber)
		{
			if (bobber == null) { _ph = Ph.Cast; _frames = 0; return; }
			if (bobber.ai[1] >= 0f || bobber.localAI[1] == 0f) return;
			_bites++;
			_trackId = -1;   // 收线收回来的,不算"没了"
			p.controlUseItem = true;
			_ph = Ph.Reel;
			_frames = 0;
		}

		static void Reel(Player p)
		{
			if (p != null && Bobber(p) != null) p.controlUseItem = true;
		}

		static Projectile Bobber(Player p)
		{
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var proj = Main.projectile[i];
				if (proj.active && proj.bobber && proj.owner == p.whoAmI && proj.ai[0] == 0f) return proj;
			}
			return null;
		}

		static int PoleSlot(Player p)
		{
			int best = -1, power = 0;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.fishingPole > power) { power = it.fishingPole; best = i; }
			}
			return best < 0 ? -1 : PlaceAction.HomeSlot(best);
		}

		// 视线内最近的水面格,往水里多伸两格,不然浮标落在岸边
		static (int x, int y)? SurfaceInSight(Player p)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			(int x, int y)? best = null;
			int bestDist = int.MaxValue;
			for (int x = cx - CastCells; x <= cx + CastCells; x++)
				for (int y = cy - CastCells / 2; y <= cy + CastCells; y++)
				{
					if (!OurSurface(x, y)) continue;
					int inside = x + (x >= _pond.x ? -2 : 2);
					int d = (x - cx) * (x - cx) + (y - cy) * (y - cy);
					if (d >= bestDist) continue;
					if (!Collision.CanHitLine(p.Center, 1, 1, new Vector2(x * 16f + 8f, (y - 1) * 16f + 8f), 1, 1)
						&& !Collision.CanHitLine(p.Center, 1, 1, new Vector2(x * 16f + 8f, y * 16f + 8f), 1, 1)) continue;
					bestDist = d;
					best = (OurSurface(inside, y) ? inside : x, y);
				}
			return best;
		}

		// 水面 _pond 附近一格干的、能站、站着看得到水面的岸。离人近的优先(少走路),同样近的离水面近的优先
		static (int x, int y)? ShoreSpot(Player p)
		{
			int pcx = (int)(p.Center.X / 16f), pcy = (int)(p.Center.Y / 16f);
			// 水面格:给的那格附近真正的水面(给的坐标可能在水下几格)
			var surf = new System.Collections.Generic.List<(int x, int y)>();
			for (int x = _pond.x - CastCells; x <= _pond.x + CastCells; x++)
				for (int y = _pond.y - 6; y <= _pond.y + 6; y++)
					if (OurSurface(x, y)) surf.Add((x, y));
			if (surf.Count == 0) return null;
			(int x, int y)? best = null;
			long bestScore = long.MaxValue;
			for (int x = _pond.x - CastCells + 2; x <= _pond.x + CastCells - 2; x++)
				for (int y = _pond.y - 10; y <= _pond.y + 3; y++)
				{
					// 脚下实地或平台,身子三格干的、不实心(两列宽)
					if (!Predicates.InBounds(x, y + 1) || !Predicates.InBounds(x + 1, y - 2)) continue;
					var floor = Main.tile[x, y + 1];
					if (!floor.HasTile || !(Main.tileSolid[floor.TileType] || Main.tileSolidTop[floor.TileType])) continue;
					bool ok = true;
					for (int dx = 0; dx <= 1 && ok; dx++)
						for (int dy = 0; dy <= 2 && ok; dy++)
						{
							var t = Main.tile[x + dx, y - dy];
							if (Blocks(t) || t.LiquidAmount > 0) ok = false;
						}
					if (!ok) continue;
					var eye = new Vector2(x * 16f + 16f, (y - 1) * 16f + 8f);
					int near = int.MaxValue;
					foreach (var s in surf)
					{
						int d = (s.x - x) * (s.x - x) + (s.y - y) * (s.y - y);
						if (d >= near || d > CastCells * CastCells) continue;
						if (Collision.CanHitLine(eye, 1, 1, new Vector2(s.x * 16f + 8f, (s.y - 1) * 16f + 8f), 1, 1)) near = d;
					}
					if (near == int.MaxValue) continue;
					long score = (long)((x - pcx) * (x - pcx) + (y - pcy) * (y - pcy)) * 4 + near;
					if (score < bestScore) { bestScore = score; best = (x, y); }
				}
			return best;
		}

		// 这次要钓的那种液体的水面
		static bool OurSurface(int x, int y)
		{
			if (_liquid == LiquidID.Water) return IsSurface(x, y);
			if (!Predicates.InBounds(x, y) || !Predicates.InBounds(x, y - 1)) return false;
			var l = Main.tile[x, y];
			if (l.LiquidAmount == 0 || l.LiquidType != _liquid || Blocks(l)) return false;
			var above = Main.tile[x, y - 1];
			return above.LiquidAmount == 0 && !Blocks(above);
		}

		static int OurPondSize(int x, int y)
		{
			if (_liquid == LiquidID.Water) return PondSize(x, y);
			var (lava, honey, size) = AnglerSpots.Pond(x, y);
			return lava || !honey ? 0 : size;
		}

		static bool IsSurface(int x, int y)
		{
			if (!Predicates.InBounds(x, y) || !Predicates.InBounds(x, y - 1)) return false;
			var water = Main.tile[x, y];
			if (water.LiquidAmount == 0 || water.LiquidType != LiquidID.Water || Blocks(water)) return false;
			var above = Main.tile[x, y - 1];
			return above.LiquidAmount == 0 && !Blocks(above);
		}

		// 平台不挡浮标。渔场的水面上铺着一层平台
		static bool Blocks(Tile tile) => tile.HasTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];

		// 找水源打水用。这个矩形里的水不算,渔场不能从自己里面舀
		public static (int x, int y)? NearestPond(Player p, int radius, int minSize, int minX, int minY, int maxX, int maxY)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			var near = new List<(int x, int y, int d)>();
			for (int col = cx - radius; col <= cx + radius; col += 2)
				for (int row = cy - radius; row <= cy + radius; row++)
					if (IsSurface(col, row) && !(col >= minX && col <= maxX && row >= minY && row <= maxY))
						near.Add((col, row, (col - cx) * (col - cx) + (row - cy) * (row - cy)));
			foreach (var c in near.OrderBy(c => c.d).Take(MaxPondChecks))
				if (PondSize(c.x, c.y) >= minSize) return (c.x, c.y);
			return null;
		}

		// 身边没有就全世界找最近的,没有距离限制。空岛上打水要跑到地面。世界太大,隔着扫,太小的水坑会漏
		public static (int x, int y)? FarPond(Player p, int minSize, int minX, int minY, int maxX, int maxY)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			var seen = new HashSet<(int, int)>();
			var far = new List<(int x, int y, int d)>();
			for (int col = FarMargin; col < Main.maxTilesX - FarMargin; col += FarCols)
				for (int row = FarMargin; row < Main.maxTilesY - FarMargin; row += FarRows)
				{
					if (Main.tile[col, row].LiquidAmount == 0 || Main.tile[col, row].LiquidType != LiquidID.Water) continue;
					int top = row;
					while (top > 1 && Main.tile[col, top - 1].LiquidAmount > 0) top--;
					if (!IsSurface(col, top) || (_liquid == LiquidID.Water && !StableSurface(col, top)) || (col >= minX && col <= maxX && top >= minY && top <= maxY) || !seen.Add((col, top))) continue;
					far.Add((col, top, (col - cx) * (col - cx) / 4 + (top - cy) * (top - cy) / 4));
				}
			foreach (var c in far.OrderBy(c => c.d).Take(MaxPondChecks))
				if (PondSize(c.x, c.y) >= minSize) return (c.x, c.y);
			return null;
		}

		// 附近有椅子就坐着钓。原版坐下时能照常用钓竿
		static (int x, int y)? ChairNear(int x, int y)
		{
			(int x, int y)? best = null;
			int bestDist = int.MaxValue;
			for (int cx = x - ChairCells; cx <= x + ChairCells; cx++)
				for (int cy = y - ChairCells; cy <= y + ChairCells; cy++)
				{
					if (!Predicates.InBounds(cx, cy) || !Main.tile[cx, cy].HasTile || Main.tile[cx, cy].TileType != TileID.Chairs) continue;
					int d = (cx - x) * (cx - x) + (cy - y) * (cy - y);
					if (d < bestDist) { bestDist = d; best = (cx, cy); }
				}
			return best;
		}

		static void Sit(Player p)
		{
			if (_chair is not { } chair || p.sitting.isSitting) return;
			if (Vector2.Distance(p.Center, new Vector2(chair.x * 16f + 8f, chair.y * 16f)) > SitPx) return;
			p.sitting.SitDown(p, chair.x, chair.y);
			DiagLog.Write($"[fish] 坐下 ({chair.x},{chair.y})");
		}

		// 原版自己的量法,和实际出鱼的判定一致。方法是私有的,反射调
		static readonly MethodInfo PondState = typeof(Projectile).GetMethod("GetFishingPondState", BindingFlags.NonPublic | BindingFlags.Static);

		static int PondSize(int x, int y)
		{
			var args = new object[] { x, y, false, false, 0, 0 };
			PondState.Invoke(null, args);
			return (bool)args[2] || (bool)args[3] ? 0 : (int)args[4];
		}

		// 【只认稳定的水面】(11-29 实测:读档后洞里的水还在往下淌,开工时选中 (3100,514) 那股水流,
		// 走 3 分钟到了水已经流走,报"走到水边了但看不到水面";TerraBlind 对照组同一格同样 0 咬钩)。
		// 水面格本身接近满、下面是水或实地、左右是水或实地(池边),单列往下淌的水流和薄薄一层不算
		const int StableLiquid = 200;
		// 11-30 第 19 条:人身边 PreferNearCells 格内,水面那行不满(渔场刚灌水、水还在匀)也算,只要两边有水/墙(不是单列水流)
		const int LooseLiquid = 32;
		static bool StableSurface(int x, int y, int minLiquid = StableLiquid)
		{
			if (!OurSurface(x, y) || !Predicates.InBounds(x - 1, y + 1) || !Predicates.InBounds(x + 1, y + 1)) return false;
			if (Main.tile[x, y].LiquidAmount < minLiquid) return false;
			static bool Held(Tile t) => t.LiquidAmount > 0 || (t.HasTile && Main.tileSolid[t.TileType]);
			if (!Held(Main.tile[x, y + 1])) return false;
			// 左右至少一边也是水面(水池有宽度),另一边是水或实地
			bool l = Held(Main.tile[x - 1, y]), r = Held(Main.tile[x + 1, y]);
			return l && r && (Main.tile[x - 1, y].LiquidAmount > 0 || Main.tile[x + 1, y].LiquidAmount > 0);
		}

		// 那片水还在不在:_pond 附近还有没有水面
		static bool PondStillThere()
		{
			for (int x = _pond.x - CastCells; x <= _pond.x + CastCells; x++)
				for (int y = _pond.y - 6; y <= _pond.y + 6; y++)
					if (OurSurface(x, y)) return true;
			return false;
		}

		// 【11-30 传奇档第 19 条:/fish 不选人旁边的渔场,挑 445 格外的地下大湖】克站在空中渔场边 (3213,191),渔场刚灌完水,
		// 水面那一行还没满 200(StableSurface 不认),80 格内一片"稳定水面"都没有,就去全世界找,走了 549 格去 (3372,606)。
		// 现在不给坐标时:人身边 PreferNearCells 格内先挑 —— 渔场里的水面最先,再是稳定水面,再是不满的水面(两边有水/墙,不是单列水流);
		// 都没有才按原来的 80 格稳定水面、全世界最近。挑的理由写进 _pickNote(回包 pond_pick)
		const int PreferNearCells = 60;
		static string _pickNote = "";
		static (int x, int y, int size)? FindPond(Player p, int? x, int? y)
		{
			_pickNote = "";
			int cx = x ?? (int)(p.Center.X / 16f), cy = y ?? (int)(p.Center.Y / 16f);
			var near = new List<(int x, int y, int d)>();
			var loose = new List<(int x, int y, int d)>();
			for (int col = cx - ScanCells; col <= cx + ScanCells; col += 2)
				for (int row = cy - ScanCells; row <= cy + ScanCells; row++)
				{
					if (StableSurface(col, row)) near.Add((col, row, (col - cx) * (col - cx) + (row - cy) * (row - cy)));
					else if (StableSurface(col, row, LooseLiquid)) loose.Add((col, row, (col - cx) * (col - cx) + (row - cy) * (row - cy)));
				}

			if (x == null)
			{
				int pref = PreferNearCells * PreferNearCells;
				foreach (var c in near.Select(c => (c.x, c.y, c.d, stable: true)).Concat(loose.Select(c => (c.x, c.y, c.d, stable: false)))
					.Where(c => c.d <= pref)
					.OrderBy(c => FishFarm.InPool(c.x, c.y) ? 0 : 1).ThenBy(c => c.stable ? 0 : 1).ThenBy(c => c.d).Take(MaxPondChecks))
				{
					int size = OurPondSize(c.x, c.y);
					if (size < MinPond) continue;
					int dist = (int)System.Math.Sqrt(c.d);
					_pickNote = FishFarm.InPool(c.x, c.y) ? $"离人 {dist} 格的渔场" : c.stable ? $"离人 {dist} 格内最近的水面" : $"离人 {dist} 格的水面(水面那行还不满,可能还在灌水/匀水)";
					return (c.x, c.y, size);
				}
			}
			foreach (var c in near.OrderBy(c => c.d).Take(MaxPondChecks))
			{
				int size = OurPondSize(c.x, c.y);
				if (size >= MinPond) { _pickNote = x != null ? "给的坐标附近的水面" : $"离人 {(int)System.Math.Sqrt(c.d)} 格的水面"; return (c.x, c.y, size); }
			}
			// 给了坐标:那一片的水面不满也认(渔场刚灌完),但不换地方
			if (x != null)
			{
				foreach (var c in loose.OrderBy(c => c.d).Take(MaxPondChecks))
				{
					int size = OurPondSize(c.x, c.y);
					if (size >= MinPond) { _pickNote = "给的坐标附近的水面(水面那行还不满)"; return (c.x, c.y, size); }
				}
				return null;
			}
			if (FarPond(p, MinPond, 1, 1, 0, 0) is not { } far) return null;
			int farDist = (int)Vector2.Distance(p.Center / 16f, new Vector2(far.x, far.y));
			_pickNote = $"人身边 {ScanCells} 格内没有能钓的水面,去全世界最近的一片 ({far.x},{far.y}),离人约 {farDist} 格;要钓别处的水(比如旁边的渔场)就给 /fish {{\"x\":水面x,\"y\":水面y}}";
			return (far.x, far.y, PondSize(far.x, far.y));
		}

		// 【池塘实际多大】(11-30 第 19 条:pond_size 一直是 114514,像占位数)。查下来是「更好的体验」的不限池塘大小:
		// 原版量池塘(GetFishingPondState)的结果被它改成 114514,好让小水池也能钓 —— 那不是水量。
		// 这里自己按连通的同种液体数一遍(4 邻接),数到 RealPondCap 就停,回包写实际格数
		const int ImprovePondPlaceholder = 114514, RealPondCap = 3000;
		static int _realSize;
		static int RealPondSize(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return 0;
			var seen = new HashSet<(int, int)> { (x, y) };
			var q = new Queue<(int x, int y)>();
			q.Enqueue((x, y));
			int n = 0;
			while (q.Count > 0 && n < RealPondCap)
			{
				var (qx, qy) = q.Dequeue();
				var t = Main.tile[qx, qy];
				if (t.LiquidAmount == 0 || t.LiquidType != _liquid) continue;
				n++;
				foreach (var (nx, ny) in new[] { (qx + 1, qy), (qx - 1, qy), (qx, qy + 1), (qx, qy - 1) })
					if (Predicates.InBounds(nx, ny) && seen.Add((nx, ny))) q.Enqueue((nx, ny));
			}
			return n;
		}

		static string PondSizeText() => _realSize >= RealPondCap ? $"很大(超过 {RealPondCap} 格)" : $"{_realSize} 格";
		static string PondSizeNote() => _size == ImprovePondPlaceholder
			? $"原版量池塘的结果被「更好的体验」(不限池塘大小)改成了 114514,不是水量;实际连通的水约 {PondSizeText()}" : "";

		// ── 【按目标钓】(11-24 主播:"钓鱼一般会有一个目标,比如我在空岛钓鱼,我就想要星怒,我开 4 个空岛箱没出星怒,那我可能会考虑干别的事情") ──
		// 查下来鱼"钓几条就停"是因为 /fish 只有 count/seconds:鱼每次自己报 3~10 条,插件又把 seconds 卡在 280,钓完一轮就回去重新想,
		// 常常转去干别的。目标钓法:until_item 钓到/开出这件就停;crates 开够这么多个匣子就停(crate 限定哪种匣子,天空匣含肉后天蓝匣);
		// 两个都给就哪个先到停哪个。钓上来的匣子边钓边开(原版右键 ItemSlot.TryOpenContainer,和 /open_bags 同一个入口),
		// 限时用 max_seconds(默认 30 分钟),count/seconds 不管
		static FishGoal _goal;
		static int _goalItemBefore, _goalCrateBefore, _goalOpened, _goalOpenTicks;
		static bool _goalHit;
		static readonly Dictionary<string, int> _goalOpenedNames = new();
		const int GoalOpenEvery = 30, CrateRoom = 4;
		// 有匣子等着开、空格不够已经多少帧了;按匣子数钓时卡满 NoRoomStopTicks 就收工说清楚
		static int _goalNoRoom;
		const int NoRoomStopTicks = 600;
		static readonly MethodInfo TryOpenContainer = typeof(Terraria.UI.ItemSlot).GetMethod("TryOpenContainer", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

		// 同一种匣子肉前/肉后两个 id(天空匣/天蓝匣……),点名一种两种都算
		static readonly int[][] CratePairs =
		{
			new int[] { ItemID.WoodenCrate, ItemID.WoodenCrateHard }, new int[] { ItemID.IronCrate, ItemID.IronCrateHard },
			new int[] { ItemID.GoldenCrate, ItemID.GoldenCrateHard }, new int[] { ItemID.JungleFishingCrate, ItemID.JungleFishingCrateHard },
			new int[] { ItemID.FloatingIslandFishingCrate, ItemID.FloatingIslandFishingCrateHard }, new int[] { ItemID.CorruptFishingCrate, ItemID.CorruptFishingCrateHard },
			new int[] { ItemID.CrimsonFishingCrate, ItemID.CrimsonFishingCrateHard }, new int[] { ItemID.HallowedFishingCrate, ItemID.HallowedFishingCrateHard },
			new int[] { ItemID.DungeonFishingCrate, ItemID.DungeonFishingCrateHard }, new int[] { ItemID.FrozenCrate, ItemID.FrozenCrateHard },
			new int[] { ItemID.OasisCrate, ItemID.OasisCrateHard }, new int[] { ItemID.LavaCrate, ItemID.LavaCrateHard },
			new int[] { ItemID.OceanCrate, ItemID.OceanCrateHard },
		};

		// 匣子名字/id → 这一种的 id 集合(含肉前肉后)。"sky"/"天空"/"空岛" 都当天空匣。认不出返回 null
		public static HashSet<int> ResolveCrateKind(string spec, out string label)
		{
			label = "";
			if (string.IsNullOrWhiteSpace(spec)) return null;
			string s = spec.Trim();
			if (s is "sky" or "天空" or "空岛" or "空岛匣" or "空岛箱" or "空岛匣子" or "天空箱") s = Lang.GetItemNameValue(ItemID.FloatingIslandFishingCrate);
			int t = HttpServerSystem.ResolveItemNamePublic(s);
			if (t <= 0 || t >= ItemID.Sets.IsFishingCrate.Length || !ItemID.Sets.IsFishingCrate[t])
			{
				// 名字只给了一部分("天空"、"丛林"):在所有匣子里找名字包含它的
				t = -1;
				for (int i = 1; i < ItemID.Sets.IsFishingCrate.Length && t < 0; i++)
					if (ItemID.Sets.IsFishingCrate[i] && Lang.GetItemNameValue(i).Contains(s)) t = i;
				if (t < 0) return null;
			}
			var set = new HashSet<int> { t };
			foreach (var pair in CratePairs) if (pair.Contains(t)) foreach (int k in pair) set.Add(k);
			label = string.Join("/", set.Select(Lang.GetItemNameValue));
			return set;
		}

		static bool GoalCrate(Item it) => it != null && !it.IsAir && it.type < ItemID.Sets.IsFishingCrate.Length && ItemID.Sets.IsFishingCrate[it.type]
			&& (_goal.CrateKinds == null || _goal.CrateKinds.Contains(it.type));

		static int CountItems(Player p, System.Func<Item, bool> pick)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (pick(p.inventory[i])) n += p.inventory[i].stack;
			if (!Main.mouseItem.IsAir && pick(Main.mouseItem)) n += Main.mouseItem.stack;
			return n;
		}

		static int GoalItemCount(Player p) => _goal.Items.Length == 0 ? 0 : CountItems(p, it => it != null && !it.IsAir && _goal.Items.Contains(it.type));

		static void GoalBegin(Player p, FishGoal goal)
		{
			_goal = goal;
			_goalHit = false;
			_goalOpened = _goalOpenTicks = _goalNoRoom = 0;
			_goalOpenedNames.Clear();
			if (goal == null) return;
			_goalItemBefore = GoalItemCount(p);
			_goalCrateBefore = CountItems(p, GoalCrate);
		}

		static string ItemLabel => _goal.ItemLabel.Length > 0 ? _goal.ItemLabel : "";
		static string CrateLabel => _goal.CrateLabel.Length > 0 ? _goal.CrateLabel : "匣子";

		static string GoalText()
		{
			var parts = new List<string>();
			if (_goal.Items.Length > 0) parts.Add("钓到 " + ItemLabel);
			if (_goal.Crates > 0) parts.Add($"{(_goal.Open ? "开" : "钓")}够 {_goal.Crates} 个{CrateLabel}");
			return string.Join(" 或 ", parts) + $"(最多 {_goal.MaxSeconds / 60} 分钟{(_goal.Open ? "" : ",匣子不开")})";
		}

		// 匣子开了/钓了几个(open=false 时数钓上来的)
		static int GoalCrates(Player p) => _goal.Open ? _goalOpened : System.Math.Max(0, CountItems(p, GoalCrate) - _goalCrateBefore);

		static string OpenedNames() => _goalOpenedNames.Count == 0 ? "" : "(" + string.Join("、", _goalOpenedNames.Select(kv => $"{kv.Key}x{kv.Value}")) + ")";

		public static string GoalProgress(Player p)
		{
			if (_goal == null) return "";
			string crates = _goal.Open ? $"开了 {_goalOpened} 个{CrateLabel}{OpenedNames()}" : $"钓到 {GoalCrates(p)} 个{CrateLabel}";
			if (_goal.Crates > 0) crates += $",目标 {_goal.Crates} 个";
			string item = _goal.Items.Length == 0 ? "" : (_goalHit ? $",拿到了 {ItemLabel}" : $",没出 {ItemLabel}");
			string room = _goal.Open && _goalNoRoom > 0 ? $",有 {CountItems(p, GoalCrate)} 个{CrateLabel}等着开(开一个要 {CrateRoom} 空格,剩 {OpenBags.FreeSlots(p)})" : "";
			return $"咬钩 {_bites} 次,{crates}{item}{room}";
		}

		// 到目标了返回收工原因,没到返回 null
		static string GoalStop(Player p)
		{
			if (_goal.Items.Length > 0 && GoalItemCount(p) > _goalItemBefore)
			{
				_goalHit = true;
				return $"goal_reached: 拿到 {ItemLabel} 了。{GoalProgress(p)}";
			}
			if (_goal.Crates > 0 && GoalCrates(p) >= _goal.Crates)
				return _goal.Items.Length > 0
					? $"crates_done: {(_goal.Open ? "开" : "钓")}够 {_goal.Crates} 个{CrateLabel}还是没出 {ItemLabel},按目标收工(要接着碰运气就再发一次)。{GoalProgress(p)}"
					: $"crates_done: {(_goal.Open ? "开" : "钓")}够 {_goal.Crates} 个{CrateLabel}了。{GoalProgress(p)}";
			// 按匣子数钓、匣子开不了(空格不够)卡了 10 秒:接着钓也数不上,停下说清楚
			if (_goal.Crates > 0 && _goalNoRoom >= NoRoomStopTicks)
				return $"inventory_full: 匣子开不了,背包空格不够。{GoalProgress(p)}。先 tb_stash(keep 写要开的匣子)腾地方,再发同样的 /fish 接着钓";
			return null;
		}

		// 边钓边开匣子:隔一会儿看一眼,有要数的匣子、空格够(匣子 4 格)、没人在动背包就开一个
		static void GoalTick(Player p)
		{
			if (!_goal.Open || ++_goalOpenTicks < GoalOpenEvery) return;
			_goalOpenTicks = 0;
			if (TryOpenContainer == null || OpenBags.IsRunning || InventoryUi.HumanHandling(p) || !Main.mouseItem.IsAir) return;
			if (_goal.Crates > 0 && _goalOpened >= _goal.Crates) return;
			int slot = -1;
			for (int i = 0; i < 58 && slot < 0; i++) if (GoalCrate(p.inventory[i]) && !p.inventory[i].favorited) slot = i;
			if (slot < 0) { _goalNoRoom = 0; return; }
			var it = p.inventory[slot];
			if (OpenBags.FreeSlots(p) < OpenBags.NeedFree(it))
			{
				if (_goalNoRoom == 0) DiagLog.Write($"[fish] {it.Name} 等着开,空格只剩 {OpenBags.FreeSlots(p)}(要 {OpenBags.NeedFree(it)})");
				_goalNoRoom += GoalOpenEvery;
				return;
			}
			_goalNoRoom = 0;
			string name = it.Name;
			int type = it.type, before = it.stack;
			TryOpenContainer.Invoke(null, new object[] { it, p });
			var now = p.inventory[slot];
			if (now != null && !now.IsAir && now.type == type && now.stack >= before) return;
			_goalOpened++;
			_goalOpenedNames[name] = _goalOpenedNames.GetValueOrDefault(name) + 1;
			DiagLog.Write($"[fish] 开 {name} 第 {_goalOpened} 个{(_goal.Crates > 0 ? $"/{_goal.Crates}" : "")}");
		}

		static string GoalJson(Player p)
		{
			if (_goal == null) return "null";
			var sb = new StringBuilder("{\"items\":\"").Append(HttpServerSystem.JsonEscPublic(ItemLabel)).Append('"')
				.Append(",\"got\":").Append(_goalHit ? "true" : "false")
				.Append(",\"crates_target\":").Append(_goal.Crates)
				.Append(",\"crate_kind\":\"").Append(HttpServerSystem.JsonEscPublic(_goal.CrateLabel)).Append('"')
				.Append(",\"open\":").Append(_goal.Open ? "true" : "false")
				.Append(",\"crates\":").Append(p != null ? GoalCrates(p) : _goalOpened)
				.Append(",\"opened\":{").Append(string.Join(",", _goalOpenedNames.Select(kv => "\"" + HttpServerSystem.JsonEscPublic(kv.Key) + "\":" + kv.Value))).Append('}')
				.Append(",\"max_seconds\":").Append(_goal.MaxSeconds)
				.Append(",\"progress\":\"").Append(HttpServerSystem.JsonEscPublic(p != null ? GoalProgress(p) : "")).Append("\"}");
			return sb.ToString();
		}

		static Dictionary<int, int> Inventory(Player p)
		{
			var counts = new Dictionary<int, int>();
			foreach (var it in p.inventory.Take(58))
				if (it != null && !it.IsAir) counts[it.type] = counts.GetValueOrDefault(it.type) + it.stack;
			return counts;
		}

		static string GainedJson(Player p)
		{
			// 一竿没咬过就不会有渔获;开工时身上就有的鱼饵种类不算(不消耗的饵数量会乱跳)
			if (p == null || (_bites == 0 && (_goal == null || _goalOpened == 0))) return "{}";
			var parts = Inventory(p).Where(kv => kv.Value > _before.GetValueOrDefault(kv.Key) && !_baitTypes.Contains(kv.Key))
				.Select(kv => "\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(kv.Key)) + "\":" + (kv.Value - _before.GetValueOrDefault(kv.Key)));
			return "{" + string.Join(",", parts) + "}";
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var gear = p != null ? p.GetFishingConditions() : default;
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  // 钓法:tail 用自己尾巴(鲸尾结 + 鲸鱼)/ pet 拿自己的小鲸鱼当鱼饵(鲸尾结 + 召出小鲸鱼,11-19 起替代原来拿大肥鱼当饵)/ normal 普通鱼饵
			  .Append(",\"mode\":\"").Append(_tail ? "tail" : _rodFallback ? "rod_after_tail" : p != null && TailFish.Mode(p) == TailFish.Kind.Pet ? "pet" : "normal").Append('"')
			  .Append(",\"bites\":").Append(_bites)
			  .Append(",\"misses\":").Append(_misses)
			  .Append(",\"pond\":[").Append(_pond.x).Append(',').Append(_pond.y).Append(']')
			  // 11-30 第 19 条:pond_size 是自己数的连通水格数(以前是原版量的,开着「更好的体验」时恒为 114514);原值在 pond_size_raw
			  .Append(",\"pond_size\":").Append(_realSize)
			  .Append(",\"pond_size_text\":\"").Append(HttpServerSystem.JsonEscPublic(PondSizeText())).Append('"')
			  .Append(",\"pond_size_raw\":").Append(_size)
			  .Append(",\"pond_size_note\":\"").Append(HttpServerSystem.JsonEscPublic(PondSizeNote())).Append('"')
			  .Append(",\"pond_pick\":\"").Append(HttpServerSystem.JsonEscPublic(_pickNote)).Append('"')
			  .Append(",\"power\":").Append(gear.FinalFishingLevel)
			  // 原版这一竿用的饵(11-20:鲸尾结在弹药栏第一格时,背包里的松露虫轮不到,要 /fish {"bait":"松露虫"})
			  .Append(",\"bait\":\"").Append(HttpServerSystem.JsonEscPublic(BaitName(p))).Append('"')
			  // 11-30 第 18 条:饵的 id、饵力、剩几个在哪格,身上所有的饵,鲸尾结在哪
			  .Append(",\"bait_id\":").Append(gear.BaitItemType)
			  .Append(",\"bait_power\":").Append(gear.BaitPower)
			  .Append(",\"bait_desc\":\"").Append(HttpServerSystem.JsonEscPublic(BaitDesc(p))).Append('"')
			  .Append(",\"baits\":").Append(BaitsJson(p))
			  .Append(",\"knot\":\"").Append(HttpServerSystem.JsonEscPublic(KnotWhere(p))).Append('"')
			  // 11-27:这一趟点名的饵(没点名是 null);和 bait 不一样超过 2 秒就停
			  .Append(",\"bait_wanted\":").Append(_wantBait > 0 ? "\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(_wantBait)) + "\"" : "null")
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"')
			  // 按目标钓(until_item / crates)时的进度;普通钓法是 null
			  .Append(",\"goal\":").Append(GoalJson(p))
			  .Append(",\"gained\":").Append(IsRunning ? GainedJson(p) : _gained);
			return sb.Append('}').ToString();
		}
	}

	// /fish 的目标:Items 钓到/开出其中任一件就停;Crates>0 开够(Open=false 时是钓够)这么多个 CrateKinds 里的匣子就停(CrateKinds=null 是任何匣子)
	public sealed class FishGoal
	{
		public int[] Items = System.Array.Empty<int>();
		public string ItemLabel = "";
		public int Crates;
		public HashSet<int> CrateKinds;
		public string CrateLabel = "";
		public bool Open = true;
		public int MaxSeconds = 1800;
	}
}
