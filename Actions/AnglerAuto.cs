using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 渔夫任务一条龙(11-15 主播:"渔夫任务能跑通,两个人一起交,吃两份奖励")。
	// 看今天要什么鱼 → 问服务器哪里的水能钓(AnglerSpots,服务器有整张图)→ 走过去 → 到了核对地形 → 钓到任务鱼为止
	// → 两人模式等队友也钓到(等的时候接着钓普通鱼)→ 一起回去找渔夫交。
	// 原版每人每天都能交一次、各领各的奖励,任务鱼每人要自己钓一条(身上有了就钓不到第二条)。
	// 两人模式:开工的一方把水池坐标发给队友,队友是 AI 客户端并且闲着就自动跟着做;忙就记 angler_invite 事件让它的 agent 决定
	public static class AnglerAuto
	{
		public const byte Pk = 211;
		enum Msg : byte { SpotReq, SpotRep, Invite, Join, Got, Quit, RouteReq, RouteRep, DebugQuest }
		enum Ph { Idle, Ask, Beach, Lure, Rescue, Walk, Fish, Bait, Wait, Home, Give, Recv, TurnIn, Done }

		const int AskTimeout = 15 * 60, WaitMateMax = 15 * 60 * 60, FishSeconds = 15 * 60, MaxSpots = 4;

		static Ph _ph = Ph.Idle;
		static int _baitTries, _retries, _fish, _reqId, _frames, _spotIdx, _mate = -1;
		static bool _mateDone, _wasDead, _duo, _mateGot, _mateQuit, _invited, _zoneChecked;
		static string _mateWhy = "";
		static List<AnglerSpots.Spot> _spots = new();
		static readonly List<(int x, int y)> _tried = new();
		static readonly List<string> _log = new();
		static AnglerSpots.Spot _spot;

		public static string Outcome = "idle", Reason = "";
		public static bool IsRunning => _ph is not (Ph.Idle or Ph.Done);

		static void Log(string s)
		{
			_log.Add(s);
			if (_log.Count > 12) _log.RemoveAt(0);
			DiagLog.Write("[angler_auto] " + s);
		}

		// duo:两个人一起做。spot 给了就钓那里(队友邀请时带过来的)
		public static bool Start(bool duo, out string why, (int x, int y)? spot = null, bool invited = false, bool recvOnly = false)
		{
			var p = Main.LocalPlayer;
			why = "";
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "already_running"; return false; }
			int fish = AnglerRun.QuestFish;
			if (AnglerRun.DoneToday(p)) { why = "done_today:今天已经交过,黎明换任务"; return false; }
			int who = AnglerRun.FindAngler();
			// 没救过渔夫:原版要醒着的渔夫在世界里才出任务鱼(FishingCheck_ProbeForQuestFish 看 AnyNPCs(369)),先去海边等他刷出来再救
			bool rescue = who < 0 || Main.npc[who].type == NPCID.SleepingAngler;
			if (AnglerSpots.RuleFor(fish) is not { } rule) { why = "unknown_fish:" + Lang.GetItemNameValue(fish); return false; }
			bool has = p.HasItem(fish);
			if (!has && !recvOnly)
			{
				var gear = p.GetFishingConditions();
				if (gear.PolePower <= 0) { why = "no_fishing_pole"; return false; }
				// 没鱼饵不拒绝:走到水边先抓虫(见 Walk 阶段)。要有虫网
				if (gear.BaitPower <= 0 && !HasBugNet(p)) { why = "no_bait:身上没鱼饵也没虫网"; return false; }
				if (ThrowItems.FreeSlots() < 6) { why = "inventory_full:钓鱼加领奖励要 6 个空格,先 /stash"; return false; }
			}
			Stop("重新开始");
			_fish = fish;
			_duo = duo && Main.netMode == NetmodeID.MultiplayerClient;
			_invited = invited;
			_mateGot = _mateQuit = false; _mateWhy = "";
			_retries = 0; _baitTries = 0;
			_mateCount = 0; _sentCount = -1; _giveTries = 0;
			_mateDone = false;
			_spots = new(); _tried.Clear(); _log.Clear(); _spotIdx = 0; _zoneChecked = false;
			Outcome = "running"; Reason = "";
			Log($"今天要 {Lang.GetItemNameValue(fish)}({AnglerSpots.Describe(rule)}){(has ? ",身上已经有了" : "")}{(_duo ? ",两人一起" : "")}");
			_given = spot;
			if (recvOnly)
			{
				// 队友身上有多的任务鱼,叫我回家等着收
				_mateCount = 2; _give = false;
				_ph = Ph.Home; _frames = 0;
				Log("队友有多的任务鱼,回城等它给");
				if (!Recall.Start(3, out string rw, halt: false)) Log("回不了城(" + rw + "),就在这里等");
				return true;
			}
			if (rescue)
			{
				if (who >= 0) StartRescue(who);
				else { Log("世界里没有渔夫(还没救过),先去海边等睡着的渔夫刷出来"); AskBeach(p); }
				return true;
			}
			AfterRescue(p);
			return true;
		}

		static (int x, int y)? _given;
		static bool _beachAsk;
		const int LureMax = 10 * 60 * 60;

		static void AfterRescue(Player p)
		{
			int mine = MyCount(p);
			if (!_duo && mine >= 1) { Got(p); return; }
			// 两人模式身上已经有 2 条以上(更好的体验能重复钓):叫队友回家等着收(Invite 坐标 -1),自己回城给它一条
			if (_duo && mine >= 2)
			{
				Send(Msg.Invite, w => { w.Write(_fish); w.Write(-1); w.Write(-1); });
				_sentCount = mine; Send(Msg.Got, w => w.Write(mine));
				Share(p);
				return;
			}
			if (_given is { } s) { _spots = new() { new AnglerSpots.Spot(s.x, s.y, 0, "队友给的") }; _spotIdx = 0; GoSpot(p); }
			else Ask(p);
		}

		static void AskBeach(Player p)
		{
			_ph = Ph.Ask; _frames = 0; _beachAsk = true;
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			if (Main.netMode != NetmodeID.MultiplayerClient)
			{
				var b = AnglerSpots.Beach(px, py);
				OnSpots(b is { } bb ? new() { bb } : new(), "没找到海滩");
				return;
			}
			_reqId++;
			Send(Msg.SpotReq, w => { w.Write(_reqId); w.Write(-1); w.Write(px); w.Write(py); w.Write((byte)0); });
		}

		static void StartRescue(int who)
		{
			if (!RescueNpc.Start(who, out string why)) { Finish("failed", "救不了渔夫:" + why); return; }
			_ph = Ph.Rescue; _frames = 0;
			Log($"看到睡着的渔夫 ({(int)(Main.npc[who].Center.X / 16f)},{(int)(Main.npc[who].Center.Y / 16f)}),去叫醒");
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph is Ph.Walk or Ph.Beach or Ph.TurnIn) StopTravel();
			if (_ph == Ph.Rescue) RescueNpc.Stop(why);
			if (_ph == Ph.Bait) BugCatch.Stop();
			if (_ph == Ph.Home) Recall.Stop(why);
			if (_ph == Ph.Give) GiveJob.Stop(why);
			if (_ph is Ph.Fish or Ph.Wait) Fishing.Stop(why);
			if (_ph == Ph.TurnIn) AnglerRun.Stop(why);
			Finish("stopped", why);
		}

		static void Finish(string outcome, string why)
		{
			_ph = Ph.Done;
			Outcome = outcome; Reason = why;
			Log($"结束 {outcome} {why}");
			if (_duo && outcome != "done") Send(Msg.Quit, w => w.Write(why ?? ""));
			if (_duo && outcome == "done") Send(Msg.Quit, w => w.Write("交完了"));
		}

		// ---------- 问水池 ----------
		static void Ask(Player p)
		{
			_ph = Ph.Ask; _frames = 0;
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			if (Main.netMode != NetmodeID.MultiplayerClient)
			{
				var spots = AnglerSpots.Find(_fish, px, py, _tried, MaxSpots, out string why);
				OnSpots(spots, why);
				return;
			}
			_reqId++;
			Send(Msg.SpotReq, w =>
			{
				w.Write(_reqId); w.Write(_fish); w.Write(px); w.Write(py);
				w.Write((byte)System.Math.Min(_tried.Count, 40));
				for (int i = 0; i < _tried.Count && i < 40; i++) { w.Write(_tried[i].x); w.Write(_tried[i].y); }
			});
		}

		static void OnSpots(List<AnglerSpots.Spot> spots, string why)
		{
			if (_ph != Ph.Ask) return;
			if (_beachAsk)
			{
				_beachAsk = false;
				if (spots.Count == 0) { Finish("failed", "没有渔夫,也找不到海滩去等他"); return; }
				_spot = spots[0];
				_ph = Ph.Beach; _frames = 0;
				Log($"去 ({_spot.x},{_spot.y}) {_spot.desc}");
				Travel(_spot.x, _spot.y);
				return;
			}
			if (spots.Count == 0) { Finish("failed", "找不到能钓的水:" + why); return; }
			_spots = spots; _spotIdx = 0;
			Log("能钓的水:" + string.Join(" | ", spots.ConvertAll(s => $"({s.x},{s.y}) {s.desc}")));
			GoSpot(Main.LocalPlayer);
		}

		static void GoSpot(Player p)
		{
			if (_spotIdx >= _spots.Count)
			{
				if (_tried.Count >= 8) { Finish("failed", "试了 " + _tried.Count + " 处水都不行"); return; }
				Ask(p); return;
			}
			_spot = _spots[_spotIdx];
			_tried.Add((_spot.x, _spot.y));
			_zoneChecked = false;
			_ph = Ph.Walk; _frames = 0;
			Log($"去 ({_spot.x},{_spot.y}) {_spot.desc}");
			if (_duo && !_invited) Send(Msg.Invite, w => { w.Write(_fish); w.Write(_spot.x); w.Write(_spot.y); });
			Travel(_spot.x, _spot.y);
		}

		static void NextSpot(Player p, string why)
		{
			Log($"({_spot.x},{_spot.y}) 不行:{why}");
			if (Fishing.IsRunning) Fishing.Stop("换地方");
			_spotIdx++;
			GoSpot(p);
		}

		// ---------- 远路(联机分段) ----------
		static readonly List<(int x, int y)> _legs = new();
		static int _leg, _legFrames, _legFails, _routeReq;
		static bool _awaitRoute;
		static (int x, int y) _travelTo;

		// 去 (x,y)。联机并且横着超过 200 列:先问服务器沿地表的分段点,一段一段走
		// 【远路先比晶塔和魔镜】(11-15 主播:"钓鱼的寻路有没有接入晶塔")。分段走时每段不到 150 列,RecedingNav 里那道比较(250 格以上)
		// 永远轮不到。所以分段之前先拿整趟比一次(PylonRoute.Intercept):划算就先坐塔/回城,落地后从新位置重新要分段点
		static bool _hop;
		static void Travel(int x, int y, bool afterHop = false)
		{
			var p = Main.LocalPlayer;
			_legs.Clear(); _leg = 0; _legFails = 0; _legFrames = 0;
			_travelTo = (x, y);
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			_hop = false;
			if (!afterHop && Main.netMode == NetmodeID.MultiplayerClient && System.Math.Abs(x - px) > 200
				&& PylonRoute.Intercept(x, y, RecedingNav.Mode.Stand, 0, false, false, false, true, false))
			{
				_hop = true;
				Log("远路先" + PylonRoute.Last + ",落地后接着走");
				return;
			}
			if (Main.netMode == NetmodeID.MultiplayerClient && System.Math.Abs(x - px) > 200)
			{
				_awaitRoute = true;
				_routeReq++;
				Send(Msg.RouteReq, w => { w.Write(_routeReq); w.Write(px); w.Write(py); w.Write(x); w.Write(y); });
				return;
			}
			_awaitRoute = false;
			_legs.Add((x, y));
			NavLeg();
		}

		static void NavLeg()
		{
			var l = _legs[_leg];
			_legFrames = 0;
			// 中间段也避水(11-15 试过不避水:没脚蹼下 26 行深的湖会沉底,防溺水一进水就拉回岸边;没翅膀时过大湖只能搭桥)
			// 【去水池的最后一段不避水】(11-15 全任务测试:骷髅鱼的洞穴水 8 处都报"无法保持身体离水至少2格",水边都靠不过去)。
			// 只有去钓鱼的水那一段(_ph == Walk 且是最后一段);中间段、去海滩、去渔夫照旧避水
			bool toPond = _ph == Ph.Walk && _leg == _legs.Count - 1;
			RecedingNav.Start(l.x, l.y, RecedingNav.Mode.Stand, resumable: true, ignoreWater: toPond);
		}

		static void OnRoute(int id, List<(int x, int y)> pts)
		{
			if (!_awaitRoute || id != _routeReq) return;
			_awaitRoute = false;
			_legs.Clear(); _legs.AddRange(pts); _leg = 0;
			if (_legs.Count == 0) _legs.Add(_travelTo);
			Log($"远路分 {_legs.Count} 段走(服务器给的地表点):" + string.Join(" ", _legs.ConvertAll(l => $"({l.x},{l.y})")));
			NavLeg();
		}

		// 还在路上返回 true。最后一段走完(到没到由调用的看距离)返回 false
		static bool Traveling(Player p)
		{
			if (_hop)
			{
				if (PylonRoute.IsRunning || Recall.IsRunning || PylonTravel.IsRunning) return true;
				// 坐完塔/回完城:PylonRoute 会接着发一趟到终点的整段寻路(远的话 snapshot_limit),停掉,按分段从这里走
				_hop = false;
				RecedingNav.Stop();
				Log($"{PylonRoute.Last} 完了,从 ({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}) 接着走");
				Travel(_travelTo.x, _travelTo.y, afterHop: true);
				return true;
			}
			if (_awaitRoute)
			{
				if (++_legFrames > AskTimeout) { _awaitRoute = false; _legs.Clear(); _legs.Add(_travelTo); Log("服务器没回分段点,直接走"); NavLeg(); }
				return true;
			}
			if (_legs.Count == 0) return false;
			if (RecedingNav.Active || Nav.Game.NavRunner.Busy || ++_legFrames < 30) return true;
			if (_leg >= _legs.Count - 1) return false;
			// 人已经在终点 40 格内(被传送、坐了塔、回了城):剩下的分段点不走了,直接去终点
			if (Vector2.Distance(p.Center, new Vector2(_travelTo.x * 16f, _travelTo.y * 16f)) < 40 * 16f)
			{
				Log("已经在终点附近,剩下的分段不走了");
				_leg = _legs.Count - 1; NavLeg(); return true;
			}
			var l = _legs[_leg];
			bool near = Vector2.Distance(p.Center, new Vector2(l.x * 16f, l.y * 16f)) < 30 * 16f;
			if (!near && ++_legFails <= 2) { Log($"第 {_leg + 1} 段没到 ({l.x},{l.y}),再走一次:{RecedingNav.LastDetail}"); NavLeg(); return true; }
			if (!near) Log($"第 {_leg + 1} 段没到 ({l.x},{l.y}),跳到下一段");
			_legFails = 0;
			_leg++;
			NavLeg();
			return true;
		}

		static void StopTravel()
		{
			_awaitRoute = false; _legs.Clear();
			if (_hop) { _hop = false; PylonRoute.Stop("渔夫任务停了"); }
			if (RecedingNav.Active) RecedingNav.Stop();
		}

		// ---------- 每帧 ----------
		public static void Tick()
		{
			if (!IsRunning || Main.LocalPlayer is not { active: true } p) return;
			// 死了等复活,复活后回到同一处水接着(寻路/钓鱼自己会断)
			if (p.dead) { _frames = 0; _wasDead = true; return; }
			if (_wasDead)
			{
				_wasDead = false;
				if (_ph is Ph.Walk or Ph.Fish) { Log("复活了,回去接着钓"); if (Fishing.IsRunning) Fishing.Stop("死了"); GoSpot(p); return; }
				if (_ph is Ph.Beach or Ph.Lure) { Log("复活了,回海滩接着等"); _ph = Ph.Beach; Travel(_spot.x, _spot.y); return; }
			}
			_frames++;
			// 【黎明换任务】(11-15 实测:两人拿着鲶鱼走去海边,路上过了黎明,任务换成小丑鱼,到了交不了 no_quest_fish)。
			// 任务鱼变了(或者今天已经交过了)就按新的从头来:换鱼、重新找水,两人模式不变
			if (_ph is not (Ph.Done or Ph.Idle) && AnglerRun.QuestFish != _fish && !AnglerRun.IsRunning)
			{
				int old = _fish;
				Log($"黎明换任务了:{Lang.GetItemNameValue(old)} → {Lang.GetItemNameValue(AnglerRun.QuestFish)},重新来");
				StopTravel(); if (Fishing.IsRunning) Fishing.Stop("换任务"); if (GiveJob.IsRunning) GiveJob.Stop("换任务");
				_fish = AnglerRun.QuestFish;
				if (AnglerSpots.RuleFor(_fish) == null) { Finish("failed", "新任务鱼不认识:" + Lang.GetItemNameValue(_fish)); return; }
				_mateCount = 0; _sentCount = -1; _mateGot = false; _mateQuit = false; _spots = new(); _tried.Clear(); _spotIdx = 0; _given = null;
				AfterRescue(p);
				return;
			}
			// 走路、抓虫的时候队友那边也可能已经够了(11-15 实测:鱼钓到 2 条,Claude 还在往水边走,一直没发现)
			if (_duo && _ph is Ph.Walk or Ph.Bait && Enough(p))
			{
				StopTravel(); if (BugCatch.IsRunning) BugCatch.Stop();
				Share(p);
				return;
			}
			switch (_ph)
			{
				case Ph.Ask:
					if (_frames > AskTimeout) Finish("failed", "服务器 15 秒没回水池位置(服务器的模组是不是旧版?)");
					break;
				case Ph.Beach:
					if (Traveling(p)) return;
					if (Vector2.Distance(p.Center, new Vector2(_spot.x * 16f, _spot.y * 16f)) > 30 * 16f)
					{
						if (++_retries > 4) { Finish("failed", "走不到海滩:" + RecedingNav.LastDetail); return; }
						Log("还没到海滩,接着走:" + RecedingNav.LastDetail);
						_frames = 0;
						Travel(_spot.x, _spot.y);
						return;
					}
					_retries = 0;
					_ph = Ph.Lure; _frames = 0;
					Log($"到海滩了 ({(int)(p.Center.X / 16f)},{(int)(p.Center.Y / 16f)}),等睡着的渔夫刷出来(原版刷在离人 60~85 格的沙滩或海面上)");
					break;
				case Ph.Lure:
					if (_frames % 30 != 0) return;
					for (int i = 0; i < Main.maxNPCs; i++)
					{
						var n = Main.npc[i];
						if (!n.active) continue;
						if (n.type == NPCID.SleepingAngler) { StartRescue(i); return; }
						if (n.type == NPCID.Angler) { Log("渔夫已经醒了"); AfterRescue(p); return; }
					}
					if (_frames > LureMax) Finish("failed", $"在海滩等了 {LureMax / 3600} 分钟渔夫没刷出来");
					break;
				case Ph.Rescue:
					if (RescueNpc.IsRunning) return;
					if (RescueNpc.Outcome == "done") { Log("渔夫救出来了"); AfterRescue(p); return; }
					Finish("failed", "救渔夫没成:" + RescueNpc.Reason);
					break;
				case Ph.Walk:
					if (Traveling(p)) return;
					{
						float d = Vector2.Distance(p.Center, new Vector2(_spot.x * 16f, _spot.y * 16f));
						if (d > 40 * 16f) { NextSpot(p, "走不到,停在 " + (int)(d / 16f) + " 格外:" + RecedingNav.LastDetail); return; }
						bool honey = AnglerSpots.RuleFor(_fish)?.need == AnglerSpots.Need.Honey;
						if (!Fishing.Start(_spot.x, _spot.y, 500, FishSeconds, out string why, honey))
						{
							if (why == "no_bait" && ++_baitTries <= 3 && BugCatch.Start(8, 60, 150, out _)) { _ph = Ph.Bait; _frames = 0; Log("身上没鱼饵,先抓虫"); return; }
							NextSpot(p, "钓不了:" + why); return;
						}
						Fishing.Until = () => Enough(Main.LocalPlayer);
						_ph = Ph.Fish; _frames = 0;
						Log("开钓");
					}
					break;
				case Ph.Fish:
				{
					int mine = MyCount(p);
					if (_duo && mine != _sentCount) { _sentCount = mine; Send(Msg.Got, w => w.Write(mine)); if (mine > 0) Log($"身上有 {mine} 条任务鱼了"); }
					if (Enough(p)) { if (Fishing.IsRunning) Fishing.Stop("任务鱼够了"); Share(p); return; }
					// 钓鱼停了(出错),身上已经有了:站着等队友
					if (!Fishing.IsRunning && _duo && mine >= 1) { _ph = Ph.Wait; _frames = 0; Log($"钓鱼停了({Fishing.Reason}),身上有 {mine} 条,等队友"); return; }
				}
					if (Fishing.IsRunning)
					{
						// 站定开始抛竿以后核对一次地形(地形看人站的地方)
						if (!_zoneChecked && Fishing.Standing)
						{
							_zoneChecked = true;
							var rule = AnglerSpots.RuleFor(_fish).Value;
							var z = AnglerSpots.Of(p);
							int bx = (int)(p.Center.X / 16f);
							string no = AnglerSpots.Fits(rule, z, bx, _spot.y, System.Math.Max(_spot.size, Fishing.LastPondSize), rule.need == AnglerSpots.Need.Honey);
							if (no != null) { NextSpot(p, "到了一看" + no); return; }
							Log($"地形对:{z} 渔力 {p.GetFishingConditions().FinalFishingLevel}");
						}
						return;
					}
					// 钓鱼停了还没有任务鱼
					if (Fishing.Reason == "oxygen" && ++_retries <= 3) { Log("憋气上岸了,回去接着钓"); GoSpot(p); return; }
					// 【鱼饵用完先抓虫】(11-15 实测:Claude 钓了几分钟鱼饵用完,任务直接失败,队友只好自己交)。虫网抓附近小动物再回同一处接着钓
					if (Fishing.Reason == "no_bait" && ++_baitTries <= 3)
					{
						if (BugCatch.Start(8, 60, 150, out string bwhy)) { _ph = Ph.Bait; _frames = 0; Log("鱼饵用完了,先抓虫当鱼饵"); return; }
						Finish("failed", "鱼饵用完了,也抓不了虫:" + bwhy); return;
					}
					if (Fishing.Reason is "no_bait" or "inventory_full") { Finish("failed", "钓鱼停了:" + Fishing.Reason); return; }
					if (Fishing.Reason == "time_up") { Finish("failed", $"钓了 {FishSeconds / 60} 分钟没钓到任务鱼"); return; }
					NextSpot(p, "钓鱼停了:" + Fishing.Outcome + " " + Fishing.Reason);
					break;
				case Ph.Bait:
					if (BugCatch.IsRunning) return;
					if (p.GetFishingConditions().BaitPower <= 0) { Finish("failed", "鱼饵用完了,抓虫也没抓到:" + BugCatch.Outcome); return; }
					Log("抓到鱼饵了,回去接着钓");
					GoSpot(p);
					break;
				case Ph.Wait:
					if (_mateCount >= 1 || _mateQuit || _frames > WaitMateMax)
					{
						if (Fishing.IsRunning) Fishing.Stop("队友好了");
						if (_mateCount < 1) Log(_mateQuit ? "队友不做了(" + _mateWhy + "),自己去交" : "等队友 15 分钟了,自己去交");
						TurnIn(p);
						return;
					}
					break;
				case Ph.Home:
					if (Recall.IsRunning) return;
					if (!_give) { _ph = Ph.Recv; _frames = 0; Log("回到家了,等队友把任务鱼给过来"); return; }
					// 等队友也回到身边(30 格内,最多 30 秒)再交易
					if (_mate >= 0 && Main.player[_mate].active && Vector2.Distance(p.Center, Main.player[_mate].Center) > 30 * 16f && _frames < 30 * 60) return;
					StartGive(p);
					break;
				case Ph.Give:
					if (GiveJob.IsRunning) return;
					if (GiveJob.Outcome == "done") { Log("任务鱼给队友了"); _sentCount = MyCount(p); Send(Msg.Got, w => w.Write(_sentCount)); TurnIn(p); return; }
					if (++_giveTries <= 3) { Log("交易没成(" + GiveJob.Reason + "),再试"); StartGive(p); return; }
					Log("给不了队友(" + GiveJob.Reason + "),自己先去交");
					TurnIn(p);
					break;
				case Ph.Recv:
					if (MyCount(p) >= 1) { _sentCount = MyCount(p); Send(Msg.Got, w => w.Write(_sentCount)); Log("收到队友给的任务鱼"); TurnIn(p); return; }
					if (_mateQuit) { Finish("failed", "队友不做了,没给过来:" + _mateWhy); return; }
					if (_frames > 4 * 60 * 60) Finish("failed", "等了 4 分钟队友没把任务鱼给过来");
					break;
				case Ph.TurnIn:
					if (!_turnStarted)
					{
						if (Traveling(p)) return;
						_turnStarted = true;
						if (!AnglerRun.StartTurnIn(out string twhy)) { Finish("failed", "交不了:" + twhy); return; }
						return;
					}
					if (AnglerRun.IsRunning) return;
					if (AnglerRun.Outcome == "done") { Finish("done", _duo ? (_mateGot ? (_mateDone ? "两人都交了" : "我交了,队友手上也有任务鱼在交(它那份看它的 /angler_auto)") : "自己交了,队友没交:" + _mateWhy) : ""); return; }
					Finish("failed", "交任务没成:" + AnglerRun.Reason);
					break;
			}
		}

		// ---------- 分任务鱼(11-15 主播:"更好的体验"能重复钓任务鱼,多的及时分给队友,够了及时回家交) ----------
		static int _mateCount, _sentCount, _giveTries;
		static bool _give;
		public static bool WantsGift => _ph == Ph.Recv;

		// 身上这条任务鱼几条(背包 0~57,不含鼠标上的)
		static int MyCount(Player p) => PackScan.Count(p, _fish);

		// 单人:有 1 条就够。两人:合起来 2 条就够(多的分),队友不做了自己有 1 条也够
		static bool Enough(Player p)
		{
			int mine = MyCount(p);
			if (!_duo) return mine >= 1;
			return mine + _mateCount >= 2 || _mateQuit && mine >= 1;
		}

		static void Share(Player p)
		{
			int mine = MyCount(p);
			if (!_duo || _mateQuit || mine >= 1 && _mateCount >= 1) { Got(p); return; }
			// 一方 2 条一方 0 条:都先回城(主播:先回城再交易),多的那个在家给
			_give = mine >= 2;
			_ph = Ph.Home; _frames = 0; _giveTries = 0;
			// 渔夫离家比离这里近才回城(11-15 实测:渔夫在海边、两人也在海边钓,回城交易完又得走 2700 格回来)。不然就地交易
			int who = AnglerRun.FindAngler();
			bool home = who >= 0 && Vector2.Distance(Recall.HomeWorld(p), Main.npc[who].Center) < Vector2.Distance(p.Center, Main.npc[who].Center);
			Log((_give ? $"身上 {mine} 条、队友 0 条:" : $"队友有 {_mateCount} 条、我 0 条:") + (home ? "回城" : "就在这里") + (_give ? "给队友一条" : "等它给"));
			if (home && !Recall.Start(3, out string rwhy, halt: false)) Log("回不了城(" + rwhy + "),就在这里" + (_give ? "给" : "等"));
		}

		static void StartGive(Player p)
		{
			string to = _mate >= 0 && Main.player[_mate].active ? Main.player[_mate].name : "";
			if (!GiveJob.Start(_fish.ToString(), 1, to, out string why)) { Log("交易开不了:" + why); TurnIn(p); return; }
			_ph = Ph.Give; _frames = 0;
			Log($"把 1 条 {Lang.GetItemNameValue(_fish)} 给 {(to.Length > 0 ? to : "队友")}");
		}

		static void Got(Player p)
		{
			int mine = MyCount(p);
			Log($"身上有 {mine} 条任务鱼" + (_duo ? $",队友 {_mateCount} 条" : ""));
			EventBus.Emit("angler_fish_caught", "{\"fish\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(_fish)) + "\",\"count\":" + mine + "}");
			if (_duo) { _sentCount = mine; Send(Msg.Got, w => w.Write(mine)); }
			if (_duo && _mateCount < 1 && !_mateQuit) { _ph = Ph.Wait; _frames = 0; Log("等队友也钓到再一起交"); return; }
			TurnIn(p);
		}

		// 身上有没有虫网(普通/金/防火三种任一)
		static bool HasBugNet(Player p) => PackScan.Has(p, it => it.type switch
		{
			ItemID.BugNet or ItemID.GoldenBugNet or ItemID.FireproofBugNet => true,
			_ => false,
		});

		static bool _turnStarted;

		static void TurnIn(Player p)
		{
			int who = AnglerRun.FindAngler();
			if (who < 0) { Finish("failed", "渔夫不见了"); return; }
			_ph = Ph.TurnIn; _frames = 0; _turnStarted = false;
			var n = Main.npc[who];
			Travel((int)(n.Center.X / 16f), (int)(n.Center.Y / 16f));
			Log("回去找渔夫交");
		}

		// ---------- 联网 ----------
		static void Send(Msg m, System.Action<BinaryWriter> body)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write((byte)m); pk.Write((byte)Main.myPlayer);
			body(pk);
			pk.Send();
		}

		public static void Receive(BinaryReader r, int sender)
		{
			var m = (Msg)r.ReadByte();
			byte from = r.ReadByte();
			if (Main.netMode == NetmodeID.Server)
			{
				if (m == Msg.DebugQuest) { SetQuest(r.ReadInt32()); System.Console.WriteLine($"[AiTerra] 玩家 {sender} 把渔夫任务换成 {Lang.GetItemNameValue(AnglerRun.QuestFish)}"); return; }
				if (m == Msg.RouteReq)
				{
					int id = r.ReadInt32(), fx = r.ReadInt32(), fy = r.ReadInt32(), tx = r.ReadInt32(), ty = r.ReadInt32();
					var pts = AnglerSpots.Route(fx, fy, tx, ty);
					var pk = ModContent.GetInstance<AiTerra>().GetPacket();
					pk.Write(Pk); pk.Write((byte)Msg.RouteRep); pk.Write((byte)255);
					pk.Write(id); pk.Write((byte)System.Math.Min(pts.Count, 250));
					for (int i = 0; i < pts.Count && i < 250; i++) { pk.Write(pts[i].x); pk.Write(pts[i].y); }
					pk.Send(sender);
					return;
				}
				if (m == Msg.SpotReq)
				{
					int id = r.ReadInt32(), fish = r.ReadInt32(), x = r.ReadInt32(), y = r.ReadInt32();
					int n = r.ReadByte();
					var ex = new List<(int, int)>();
					for (int i = 0; i < n; i++) ex.Add((r.ReadInt32(), r.ReadInt32()));
					var sw = System.Diagnostics.Stopwatch.StartNew();
					string why = "";
					var spots = fish == -1 ? (AnglerSpots.Beach(x, y) is { } b ? new List<AnglerSpots.Spot> { b } : new List<AnglerSpots.Spot>())
						: AnglerSpots.Find(fish, x, y, ex, MaxSpots, out why);
					if (fish == -1 && spots.Count == 0) why = "没找到海滩";
					System.Console.WriteLine($"[AiTerra] 玩家 {sender} 找 {(fish == -1 ? "海滩" : Lang.GetItemNameValue(fish))} 的水:{spots.Count} 处 {sw.ElapsedMilliseconds}ms {why}");
					var pk = ModContent.GetInstance<AiTerra>().GetPacket();
					pk.Write(Pk); pk.Write((byte)Msg.SpotRep); pk.Write((byte)255);
					pk.Write(id); pk.Write((byte)spots.Count);
					foreach (var s in spots) { pk.Write(s.x); pk.Write(s.y); pk.Write(s.size); pk.Write(s.desc); }
					pk.Write(why ?? "");
					pk.Send(sender);
					return;
				}
				// 其余转给别的玩家,带上是谁发的
				var relay = ModContent.GetInstance<AiTerra>().GetPacket();
				relay.Write(Pk); relay.Write((byte)m); relay.Write((byte)sender);
				switch (m)
				{
					case Msg.Invite: relay.Write(r.ReadInt32()); relay.Write(r.ReadInt32()); relay.Write(r.ReadInt32()); break;
					case Msg.Join: relay.Write(r.ReadBoolean()); relay.Write(r.ReadString()); break;
					case Msg.Got: relay.Write(r.ReadInt32()); break;
					case Msg.Quit: relay.Write(r.ReadString()); break;
					default: return;
				}
				relay.Send(-1, sender);
				return;
			}
			switch (m)
			{
				case Msg.SpotRep:
				{
					int id = r.ReadInt32(), n = r.ReadByte();
					var spots = new List<AnglerSpots.Spot>();
					for (int i = 0; i < n; i++) spots.Add(new AnglerSpots.Spot(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadString()));
					string why = r.ReadString();
					if (id == _reqId) OnSpots(spots, why);
					break;
				}
				case Msg.RouteRep:
				{
					int id = r.ReadInt32(), n = r.ReadByte();
					var pts = new List<(int x, int y)>();
					for (int i = 0; i < n; i++) pts.Add((r.ReadInt32(), r.ReadInt32()));
					OnRoute(id, pts);
					break;
				}
				case Msg.Invite:
				{
					int fish = r.ReadInt32(), x = r.ReadInt32(), y = r.ReadInt32();
					OnInvite(from, fish, x, y);
					break;
				}
				case Msg.Join:
				{
					bool ok = r.ReadBoolean(); string why = r.ReadString();
					if (!IsRunning || !_duo) break;
					_mate = from;
					if (!ok) { _mateQuit = true; _mateWhy = why; Log($"{Main.player[from].name} 不来:{why}"); }
					else { _mateQuit = false; _mateWhy = ""; Log($"{Main.player[from].name} 一起来钓"); }
					break;
				}
				case Msg.Got:
				{
					int n = r.ReadInt32();
					if (n == _mateCount) break;
					_mateCount = n; _mateGot = n >= 1;
					if (IsRunning) Log($"{Main.player[from].name} 身上有 {n} 条任务鱼");
				}
					break;
				case Msg.Quit:
				{
					string why = r.ReadString();
					if (!IsRunning) break;
					if (why == "交完了") { _mateDone = true; _mateGot = true; _mateCount = System.Math.Max(_mateCount, 1); Log($"{Main.player[from].name} 交完了"); break; }
					_mateQuit = true; _mateWhy = why;
					Log($"{Main.player[from].name} 不做了:{why}");
					break;
				}
			}
		}

		static void OnInvite(int from, int fish, int x, int y)
		{
			string name = Main.player[from]?.name ?? "队友";
			if (IsRunning)
			{
				// 两边各自开了:认对方当队友,接着钓自己的
				if (_duo) { _mate = from; _mateQuit = false; _mateWhy = ""; Send(Msg.Join, w => { w.Write(true); w.Write(""); }); }
				return;
			}
			var p = Main.LocalPlayer;
			var tasks = TaskWatcher.Running();
			tasks.RemoveAll(t => t is "angler_auto" or "receive");
			string busy = !AgentNetwork.CanAutomate ? "不是 AI 客户端" : tasks.Count > 0 ? "在忙:" + string.Join(",", tasks)
				: RecedingNav.Active ? "在忙:寻路" : p.dead ? "死了" : "";
			string ev = "{\"from\":\"" + HttpServerSystem.JsonEscPublic(name) + "\",\"fish\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(fish))
				+ "\",\"spot\":[" + x + "," + y + "]";
			_inviteWhy = "";
			if (busy.Length == 0 && Start(true, out _inviteWhy, x < 0 ? null : (x, y), invited: true, recvOnly: x < 0))
			{
				_mate = from;
				Send(Msg.Join, w => { w.Write(true); w.Write(""); });
				EventBus.Emit("angler_invite", ev + ",\"auto\":true}");
				if (!AgentNetwork.CanAutomate) Main.NewText($"[渔夫任务] {name} 叫你一起去 ({x},{y}) 钓 {Lang.GetItemNameValue(fish)}", 120, 200, 255);
				return;
			}
			string no = busy.Length > 0 ? busy : _inviteWhy;
			Send(Msg.Join, w => { w.Write(false); w.Write(no); });
			EventBus.Emit("angler_invite", ev + ",\"auto\":false,\"reason\":\"" + HttpServerSystem.JsonEscPublic(no) + "\"}");
			if (!AgentNetwork.CanAutomate) Main.NewText($"[渔夫任务] {name} 叫你一起去 ({x},{y}) 钓 {Lang.GetItemNameValue(fish)}", 120, 200, 255);
			DiagLog.Write($"[angler_auto] {name} 邀请一起钓鱼,没跟:{no}");
		}

		static string _inviteWhy = "";

		// ---------- 测试:换任务(11-15 主播:"你能改任务吗,把所有的任务都测试一下") ----------
		// 服务器(或单机)改 Main.anglerQuest,清掉今天交过的名单,像原版换任务一样 SendAnglerQuest 给每个人
		static void SetQuest(int fish)
		{
			int idx = System.Array.IndexOf(Main.anglerQuestItemNetIDs, fish);
			if (idx < 0) return;
			Main.anglerQuest = idx;
			Main.anglerWhoFinishedToday.Clear();
			Main.anglerQuestFinished = false;
			if (Main.netMode == NetmodeID.Server) NetMessage.SendAnglerQuest(-1);
		}

		public static string DebugQuest(int fish)
		{
			if (System.Array.IndexOf(Main.anglerQuestItemNetIDs, fish) < 0) return "{\"ok\":false,\"error\":\"not_quest_fish\"}";
			if (Main.netMode == NetmodeID.MultiplayerClient) { Send(Msg.DebugQuest, w => w.Write(fish)); Main.anglerQuestFinished = false; }
			else SetQuest(fish);
			return "{\"ok\":true,\"fish\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(fish)) + "\",\"id\":" + fish + "}";
		}

		// 原版 Main.AnglerQuestSwap 跳过的(11-15 IL):这个世界原版会不会出这条
		public static string Eligible(int f)
		{
			bool hm = Main.hardMode, crim = WorldGen.crimson;
			// 醉酒世界(11-15 主播:"这个世界是醉酒世界,猩红和腐化都有"):原版只看 WorldGen.crimson,这个开关每次读世界会换,两边的鱼都会轮到
			bool drunk = Main.drunkWorld;
			bool boss = NPC.downedBoss1 || NPC.downedBoss2 || NPC.downedBoss3 || hm || NPC.downedSlimeKing || NPC.downedQueenBee;
			if (f == 2454 && (!hm || crim)) return "要困难模式+腐化世界";
			if (f == 2457 && crim && !drunk) return "腐化世界才有";
			if (f == 2463 && (!hm || !crim)) return "要困难模式+猩红世界";
			if (f is 2462 or 2465 or 2468 or 2471 or 2473 or 2480 or 2483 or 2484 && !hm) return "要困难模式";
			if (f == 2477 && !crim && !drunk) return "猩红世界才有";
			if (f == 2485 && crim && !drunk) return "腐化世界才有";
			if (f is 2476 or 2453 or 2473 && !boss) return "要先打过一个 boss";
			return null;
		}

		public static string QuestListJson()
		{
			var sb = new StringBuilder("{\"ok\":true,\"current\":" + AnglerRun.QuestFish + ",\"quests\":[");
			for (int i = 0; i < Main.anglerQuestItemNetIDs.Length; i++)
			{
				int f = Main.anglerQuestItemNetIDs[i];
				string no = Eligible(f);
				if (i > 0) sb.Append(',');
				sb.Append("{\"id\":").Append(f).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(f))).Append("\",\"where\":\"")
				  .Append(AnglerSpots.RuleFor(f) is { } r ? HttpServerSystem.JsonEscPublic(AnglerSpots.Describe(r)) : "?").Append("\",\"vanilla\":").Append(no == null ? "true" : "false")
				  .Append(",\"why\":\"").Append(HttpServerSystem.JsonEscPublic(no ?? "")).Append("\"}");
			}
			return sb.Append("]}").ToString();
		}

		public static string StatusJson()
		{
			Player p = Main.LocalPlayer;
			// 还没开工时 _fish 是 0,报今天渔夫要的那条
			int quest = _fish != 0 ? _fish : AnglerRun.QuestFish;
			string done = Outcome == "done" ? "true" : "false";
			var sb = new StringBuilder("{\"outcome\":\"");
			sb.Append(Outcome).Append("\",\"done\":").Append(done)
			  .Append(",\"phase\":\"").Append(_ph.ToString())
			  .Append("\",\"fish\":\"").Append(HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(quest)))
			  .Append("\",\"where\":\"").Append(AnglerSpots.RuleFor(quest) is { } r ? HttpServerSystem.JsonEscPublic(AnglerSpots.Describe(r)) : "").Append('"')
			  .Append(",\"has_fish\":").Append(p != null && p.HasItem(quest) ? "true" : "false")
			  .Append(",\"duo\":").Append(_duo ? "true" : "false")
			  .Append(",\"mate_got\":").Append(_mateGot ? "true" : "false")
			  .Append(",\"mate_quit\":\"").Append(HttpServerSystem.JsonEscPublic(_mateQuit ? _mateWhy : "")).Append('"')
			  .Append(",\"spot\":").Append(_spots.Count > 0 ? $"[{_spot.x},{_spot.y}]" : "null")
			  .Append(",\"spot_desc\":\"").Append(HttpServerSystem.JsonEscPublic(_spots.Count > 0 ? _spot.desc : "")).Append('"')
			  .Append(",\"zone_now\":\"").Append(p != null ? AnglerSpots.Of(p).ToString() : "").Append('"')
			  .Append(",\"fishing\":").Append(Fishing.StatusJson())
			  .Append(",\"turned_in_session\":").Append(AnglerRun.TotalTurnedIn)
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"')
			  .Append(",\"log\":[");
			for (int i = 0; i < _log.Count; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(HttpServerSystem.JsonEscPublic(_log[i])).Append('"'); }
			return sb.Append("]}").ToString();
		}
	}
}
