using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// /control 一次请求按下的键。HTTP 线程填好整个对象再一次性换上,主线程只读
	public class ControlInput
	{
		// 收到时的 GameUpdateCount,用来判断过期
		public long Tick;
		// 方向键 + 跳 + 左右键
		public bool Left, Right, Up, Down;
		public bool Jump;
		public bool UseItem, UseTile;
		// 光标偏移(格,相对人中心);NaN = 没给
		public float Mx = float.NaN, My = float.NaN;
		// -1 = 不切格 / 不动智能光标
		public int SelectedSlot = -1, SmartCursor = -1;
	}

	// agent 的总入口:本机 HTTP 服务 + /ws 推送 + 主线程队列。
	// 路由表在 Routes{A..D}.cs,回包小工具在 Answers.cs / Helpers.cs
	public partial class HttpServerSystem : ModSystem
	{
		public static volatile Snapshot LatestSnapshot;
		public static volatile ControlInput PendingControl;

		// ───────────── 端口 ─────────────
#if NAV_PLANT_LIVE_TEST
		private const string Prefix = "http://127.0.0.1:17879/";
#else
		// 默认 17878;同一台机器开第二个游戏时用环境变量 AITERRA_HTTP_PORT(旧名 TERRABLIND_HTTP_PORT 也认)错开
		private static readonly string Prefix = $"http://127.0.0.1:{PortFromEnv()}/";
		static int PortFromEnv()
		{
			const int fallback = 17878;
			if (!int.TryParse(EnvVar.Get("HTTP_PORT"), out int wanted)) return fallback;
			return wanted is > 1024 and < 65536 ? wanted : fallback;
		}
#endif

		// ───────────── HTTP 线程交给主线程的活 ─────────────
		// 动玩家、地形、UI 的事都不能在 HTTP 线程上做,只入队,PostUpdateEverything 里取
		static readonly ConcurrentQueue<Action> _mainWork = new();
		static readonly ConcurrentQueue<(int x, int y)> _tpQueue = new();
		static readonly ConcurrentQueue<(int src, int dst)> _swapQueue = new();
		static readonly ConcurrentQueue<(int tx, int ty)> _interactQueue = new();
		public static void QueueTeleport(int x, int y) => _tpQueue.Enqueue((x, y));

		static volatile bool _haltPending;        // /halt:下一帧急停
		static volatile bool _lootAllRequested;   // /loot_all:下一帧把开着的箱子掏空
		// /interact 的结果。拒绝的原因也写在这里,调用方从 /state 的 last_interact 读
		public static volatile string LastInteract = "idle";

		// 商店四件事都改玩家状态,一律主线程做;-2 表示没人要开店
		private static volatile int _shopOpenWho = -2;
		private static volatile bool _shopSettlePending, _shopBuyPending, _shopClosePending;
		private static volatile int _shopBuyItem, _shopBuyCount;
		public static volatile string ShopLast = "idle";
		// 掏箱前腾出的背包格数。一箱 40 格多是零头,腾多了等于白扔建材
		const int LootRoom = 8;

		// 监听器和它的接收线程;_running 置 false 后接收循环自己退出
		private volatile bool _running;
		HttpListener _listener;
		Thread _thread;
		// 端口提示只说一次;AI 客户端开关上一帧的值
		bool _announced, _lastAiClient;

		// ───────────── /ws 推送 ─────────────
		// 一个 socket 同时只能有一个 SendAsync,所以每个连接配一条发送队列和一个专门的发送任务,推事件只管入队
		sealed class WsClient
		{
			public readonly WebSocket Sock;
			readonly BlockingCollection<string> _outbox = new();
			public WsClient(WebSocket sock) => Sock = sock;

			public void Offer(string msg)
			{
				try { _outbox.Add(msg); }
				catch { /* 连接正在关,丢掉 */ }
			}

			public void Seal()
			{
				try { _outbox.CompleteAdding(); } catch { }
			}

			public async Task DrainAsync()
			{
				try
				{
					foreach (string msg in _outbox.GetConsumingEnumerable())
						await Sock.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(msg)), WebSocketMessageType.Text, true, CancellationToken.None);
				}
				catch { }
			}
		}
		static readonly List<WsClient> _wsClients = new();
		static readonly object _wsLock = new();
		// agent 从 /ws 发回来的原始文本(按收到的块,不拼整条)
		public static readonly ConcurrentQueue<string> WsInbound = new();

		static string WsEnvelope(string type, string data) => "{\"type\":\"" + type + "\",\"data\":" + data + "}";

		public static void PushEvent(string type, string jsonBody = "{}")
		{
			// /events 长轮询和 /ws 必须看到同一份:先记环形缓冲,再广播
			EventBus.Record(type, jsonBody);
			string envelope = WsEnvelope(type, jsonBody);
			// 在锁里逐个入队:并发推送时每个连接收到的顺序一致
			lock (_wsLock) _wsClients.ForEach(c => c.Offer(envelope));
		}

		// ───────────── 每帧 ─────────────
		public override void PostUpdateEverything()
		{
			SyncListenerWithConfig();
			if (!AgentNetwork.ServesHttp) return;
			if (!AnnounceOnce()) return;
			if (Main.LocalPlayer is not { active: true }) return;

			if (_haltPending) { _haltPending = false; Halt.AllAndPause(); }
			while (_mainWork.TryDequeue(out var job)) job();

			EventBus.Heartbeat();    // /events 靠这个判断游戏还在跑
			PerceptionDiff.Tick();   // 世界变化 → 事件
			TaskWatcher.Tick();      // 任务结果、死亡复活、boss、NPC、背包、黄昏 → 事件
			LavaBail.Tick();         // 碰岩浆先撂下手里的活,下面的反射才抢得到手
			SurvivalReflex.Tick();   // 任何动作在跑都照管保命

			ApplyTeleports();
			ApplySwaps();
			ApplyInteracts();
			ApplyShopRequests();
			ApplyLootAll();
			TreasureGrab.Tick();
		}

		// AI 客户端开关在游戏里改了:跟着起停监听(专用服务器不管)
		void SyncListenerWithConfig()
		{
			bool want = Config.I.AiClient;
			if (Main.dedServ || want == _lastAiClient) return;
			_lastAiClient = want;
			if (!AgentNetwork.ServesHttp) Unload();
			else if (!_running) StartListener();
		}

		// 第一次能说话时在聊天里报一下端口。返回 false = 这一帧到此为止
		bool AnnounceOnce()
		{
			if (_announced || !_running) return true;
			if (Main.netMode == 2) { _announced = true; return false; }
			if (Main.LocalPlayer is not { active: true }) return false;
			Chatter.Say("[AiTerra] HTTP server listening on " + Prefix, Color.LightGreen);
			_announced = true;
			return true;
		}

		static void ApplyTeleports()
		{
			while (_tpQueue.TryDequeue(out var dest))
			{
				var me = Main.LocalPlayer;
				if (me == null) continue;
				// 脚踩 (x,y) 这一格:水平居中,脚底贴格子下沿
				float left = dest.x * 16f + 8f - me.width / 2f;
				float top = (dest.y + 1) * 16f - me.height;
				me.position.X = left;
				me.position.Y = top;
				me.velocity = Vector2.Zero;
				me.fallStart = (int)(me.position.Y / 16f);   // 不重置的话落地按出发高度算摔伤
				DiagLog.Write($"[teleport] → ({dest.x},{dest.y})");
			}
		}

		static void ApplySwaps()
		{
			static bool Valid(int s) => s >= 0 && s <= 57;
			while (_swapQueue.TryDequeue(out var pair))
				if (Valid(pair.src) && Valid(pair.dst) && pair.src != pair.dst)
					InventorySwap.SwapSlots(pair.src, pair.dst);
		}

		static void ApplyInteracts()
		{
			// 开箱的判据(锚点、陷阱箱、锁、有人在用)只认 TreasureGrab.OpenAt 一份
			while (_interactQueue.TryDequeue(out var cell))
			{
				int idx = TreasureGrab.OpenAt(cell.tx, cell.ty, out string refusal);
				LastInteract = idx >= 0 ? "opened" : refusal;
			}
		}

		static void ApplyShopRequests()
		{
			if (_shopOpenWho != -2)
			{
				int who = _shopOpenWho;
				_shopOpenWho = -2;
				ShopLast = BotShop.Open(who) ? "opened" : "open_failed:" + BotShop.Why;
				DiagLog.Write($"[shop] open who={who} -> {ShopLast}");
			}
			if (_shopSettlePending)
			{
				_shopSettlePending = false;
				var settled = BotShop.Settle();
				ShopLast = $"settle:moved={settled.Moved},remain={settled.Remaining},{settled.Why}";
				DiagLog.Write($"[shop] settle -> {ShopLast}");
			}
			if (_shopBuyPending)
			{
				_shopBuyPending = false;
				// 买一件塞一件,塞不下就停;已经买到的不退
				var bought = BotShop.Buy(_shopBuyItem, _shopBuyCount, true);
				ShopLast = $"bought:{bought.Bought},stored:{bought.Stored},unsettled:{bought.Unsettled},{bought.Why}";
				DiagLog.Write($"[shop] buy item={_shopBuyItem} x{_shopBuyCount} -> {ShopLast}");
			}
			if (_shopClosePending)
			{
				_shopClosePending = false;
				bool closed = BotShop.TryClose(out var leftover);
				ShopLast = closed ? "closed" : $"close_blocked_remain={leftover.Remaining}";
				DiagLog.Write($"[shop] close -> {ShopLast}");
			}
		}

		static void ApplyLootAll()
		{
			if (!_lootAllRequested) return;
			_lootAllRequested = false;
			if (Main.LocalPlayer.chest == -1) return;
			// 背包满时 LootAll 会把剩下的原样塞回箱子,人一走就漏了。先按保留清单清出空位
			KeepList.MakeRoom(LootRoom);
			Terraria.UI.ChestUI.LootAll();
		}

		// ───────────── 生命周期 ─────────────
		public override void Load()
		{
			bool aiClient = _lastAiClient = Config.I.AiClient;
			LatestSnapshot = null;
			// 专用服务器和真人窗口不开端口
			if (aiClient && !Main.dedServ) StartListener();
		}

		public override void OnWorldLoad()
		{
			TaskWatcher.Reset();   // 换世界:boss/NPC/背包基线重采,旧世界的差别不能当事件推
			if (!_running && AgentNetwork.ServesHttp) StartListener();
		}

		public override void OnWorldUnload()
		{
			TaskWatcher.Reset();
			StorageRoom.Stop();
			if (Config.I.AiClient) return;   // AI 客户端回主菜单也一直开着端口
			Unload();
		}

		void StartListener()
		{
			try
			{
				// 先挂上字段再 Start:Start 失败时之后的 Unload 也能把它关掉
				(_listener = new HttpListener()).Prefixes.Add(Prefix);
				_listener.Start();
				_running = true;
				(_thread = new Thread(AcceptLoop) { IsBackground = true, Name = "AiTerraHttp" }).Start();
				Mod.Logger.Info("AiTerra HTTP server listening on " + Prefix);
			}
			catch (Exception failure) { Mod.Logger.Error("AiTerra failed to start HTTP server: " + failure); }
		}

		public override void Unload()
		{
			StorageRoom.Stop();
			_running = _announced = false;
			var listener = _listener;
			_listener = null;
			foreach (Action shut in new Action[] { () => listener?.Stop(), () => listener?.Close() })
				try { shut(); } catch { }
			var thread = _thread;
			_thread = null;
			try { thread?.Join(500); } catch { }
			LatestSnapshot = null;
		}

		// ───────────── 收请求 ─────────────
		void AcceptLoop()
		{
			while (_running)
			{
				var listener = _listener;
				if (listener == null) return;
				HttpListenerContext ctx;
				try { ctx = listener.GetContext(); }
				catch { return; }

				string route = ctx.Request.Url.AbsolutePath;
				if (route == "/ws" && ctx.Request.IsWebSocketRequest)
					// 长连接,一直占到对方断开,单独一条线程
					StartHttpWorker("AiTerraWs", () => ServeWebSocket(ctx));
				else if (route == "/events")
					// 长轮询能等几十秒,放在这条线程上会把所有接口堵住
					StartHttpWorker("AiTerraEvents", () => AnswerGuarded(ctx, "AiTerra /events error: "));
				else
					AnswerGuarded(ctx, "AiTerra request error: ");
			}
		}

		static void StartHttpWorker(string name, ThreadStart body) => new Thread(body) { IsBackground = true, Name = name }.Start();

		void AnswerGuarded(HttpListenerContext ctx, string logPrefix)
		{
			try { Handle(ctx); }
			catch (Exception e)
			{
				try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
				Mod.Logger.Warn(logPrefix + e.Message);
			}
		}

		// 一个 /ws 连接从握手到断开:发送交给 WsClient 的任务,这条线程只负责收
		private void ServeWebSocket(HttpListenerContext ctx)
		{
			WebSocket sock;
			try { sock = ctx.AcceptWebSocketAsync(null).GetAwaiter().GetResult().WebSocket; }
			catch
			{
				try { ctx.Response.Close(); } catch { }
				return;
			}
			var client = new WsClient(sock);
			lock (_wsLock) _wsClients.Add(client);
			try
			{
				client.Offer(WsEnvelope("hello", "{}"));
				_ = Task.Run(client.DrainAsync);
				ReceiveUntilClosed(sock);
			}
			catch { }
			finally
			{
				lock (_wsLock) _wsClients.Remove(client);
				client.Seal();
				try { sock.Abort(); } catch { }
			}
		}

		static void ReceiveUntilClosed(WebSocket sock)
		{
			var chunk = new byte[4096];
			while (sock.State == WebSocketState.Open)
			{
				var got = sock.ReceiveAsync(new ArraySegment<byte>(chunk), CancellationToken.None).GetAwaiter().GetResult();
				if (got.MessageType == WebSocketMessageType.Close) return;
				if (got.Count == 0) continue;
				WsInbound.Enqueue(Encoding.UTF8.GetString(chunk, 0, got.Count));
			}
		}

		static readonly HashSet<string> NoStorePaths = new() { "/perception_grid", "/map_rect", "/map_search", "/find" };

		private void Handle(HttpListenerContext ctx)
		{
			var res = ctx.Response;
			// 浏览器查看器来自别的回环源;预检请求只答头,不派发
			res.Headers["Access-Control-Allow-Origin"] = "*";
			res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
			res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
			if (ctx.Request.HttpMethod == "OPTIONS")
			{
				res.StatusCode = 204;
				res.Close();
				return;
			}
			string route = ctx.Request.Url.AbsolutePath;
			if (NoStorePaths.Contains(route)) res.Headers["Cache-Control"] = "no-store";
			// GET /debug/planner:规划器调试快照,只读,HTTP 线程直接答
			if (Jev.Debugging.PlannerDebugHttp.TryHandle(ctx)) return;

			var (status, body) = DeadRewrite(Dispatch(route, ReadBody(ctx), ctx.Request.QueryString));
			byte[] payload = Encoding.UTF8.GetBytes(body);
			res.StatusCode = status;
			res.ContentType = "application/json";
			res.ContentLength64 = payload.Length;
			var output = res.OutputStream;
			output.Write(payload, 0, payload.Length);
			output.Close();
		}

		// ───────────── 死了别报 no_player ─────────────
		// 11-27 大师第六天:人死着等复活,/recall、/loot_go 回 409 no_player,鱼以为接口坏了连发。
		// 全仓库一百多处 no_player 不逐个改,在出口统一改写:本机玩家 active 且 dead 时,
		// 值为 "no_player" 的字段改成 "dead",开头补 ok/dead/was/respawn_in_s/dead_hint(已有的键不补,重复键 JsonObject 会抛)
		static readonly Regex NoPlayerValue = new(@"""(?<key>[A-Za-z_]+)""\s*:\s*""no_player""", RegexOptions.Compiled);

		public static (int Status, string Body) DeadRewrite((int Status, string Body) r)
		{
			try
			{
				if (string.IsNullOrEmpty(r.Body) || !r.Body.Contains("no_player", StringComparison.Ordinal)) return r;
				if (Main.gameMenu || Main.LocalPlayer is not { active: true, dead: true } me) return r;
				string trimmed = r.Body.TrimStart();
				if (!trimmed.StartsWith('{') || !NoPlayerValue.IsMatch(trimmed)) return r;

				int seconds = (int)Math.Ceiling(Math.Max(0, me.respawnTimer) / 60.0);
				string rewritten = NoPlayerValue.Replace(trimmed, m => $"\"{m.Groups["key"].Value}\":\"dead\"");
				string hint = JsonEsc($"人死了,还有 {seconds} 秒复活;复活后再发(等 respawned 事件或看 /team 里 me 的 hp)");
				var extras = new List<string>();
				foreach (var (key, raw) in new[]
				{
					("ok", "false"), ("dead", "true"), ("was", "\"no_player\""),
					("respawn_in_s", seconds.ToString()), ("dead_hint", "\"" + hint + "\""),
				})
					if (!rewritten.Contains($"\"{key}\":")) extras.Add($"\"{key}\":{raw}");
				if (extras.Count == 0) return (r.Status, rewritten);

				string rest = rewritten.Substring(1).TrimStart();
				string glue = rest.StartsWith("}") ? "" : ",";
				return (r.Status, "{" + string.Join(",", extras) + glue + rest);
			}
			catch { return r; }
		}

		// ───────────── 派发 ─────────────
		// 各功能自带的路由,按顺序问,先认领的先答;都不认再走 Routes{A..D}
		readonly record struct DispatchForward(Func<string, bool> Owns, Func<string, string, NameValueCollection, (int Status, string Body)> Run);

		static readonly DispatchForward[] DispatchForwards =
		{
			new(EventsHttp.Handles, (p, b, q) => EventsHttp.Dispatch(p, b, q)),
			new(IdleWatcher.Handles, (p, b, q) => IdleWatcher.Dispatch(p, b)),             // 闲下来事件(Infra/IdleWatcher.cs)
			new(BuffTable.Handles, (p, b, q) => BuffTable.Dispatch(p, b)),                 // 无尽 buff 表
			new(Loadout.Handles, (p, b, q) => Loadout.Dispatch(p, b)),                     // 开局盘点
			new(Situation.Handles, (p, b, q) => Situation.Dispatch(p, b)),                 // 局势简报
			new(SleepJob.Handles, (p, b, q) => SleepJob.Dispatch(p, b)),                   // 找床睡觉
			new(UseItemHttp.Handles, (p, b, q) => UseItemHttp.Dispatch(p, b)),             // 用东西并回包用没用出去
			new(Day2Http.Handles, (p, b, q) => Day2Http.Dispatch(p, b)),
			new(WaterBoltHttp.Handles, (p, b, q) => WaterBoltHttp.Dispatch(p, b)),         // 地牢水矢
			new(MeteorHttp.Handles, (p, b, q) => MeteorHttp.Dispatch(p, b)),               // 陨石
			new(ChilletHttp.Handles, (p, b, q) => ChilletHttp.Dispatch(p, b)),             // 疾旋鼬/龙蛋
			new(BossOutcome.Handles, (p, b, q) => BossOutcome.Dispatch(p, b)),             // boss 结局判定
			new(TeamBombGuard.Handles, (p, b, q) => TeamBombGuard.Dispatch(p, b)),         // 队友炸弹不炸 AI
			new(PrimeBombGuard.Handles, (p, b, q) => PrimeBombGuard.Dispatch(p, b)),       // 机械骷髅王炸弹不炸地形(12-06)
			new(TeamChat.Handles, (p, b, q) => TeamChat.Dispatch(p, b)),                   // 两个 AI 游戏内聊天
			new(TeamStatus.Handles, (p, b, q) => TeamStatus.Dispatch(p, b)),               // /team、/intent
			new(NurseRetreat.Handles, (p, b, q) => NurseRetreat.Dispatch(p, b)),           // 残血找护士
			new(ActionTags.Handles, (p, b, q) => ActionTags.Dispatch(p, b)),               // 头顶提示
			new(GiveJob.Handles, (p, b, q) => GiveJob.Dispatch(p, b)),                     // /give
			new(Supply.Handles, (p, b, q) => Supply.Dispatch(p, b)),                       // /need
			new(Jobs.Handles, (p, b, q) => Jobs.Dispatch(p, b)),                           // /jobs 任务板
			new(NavPlantHttp.Handles, (p, b, q) => NavPlantHttp.Dispatch(p, b)),
			new(Day3Http.Handles, (p, b, q) => Day3Http.Dispatch(p, b)),
			new(Day4Http.Handles, (p, b, q) => Day4Http.Dispatch(p, b)),
			new(BiomeHttp.Handles, (p, b, q) => BiomeHttp.Dispatch(p, b)),
			new(ZenithHttp.Handles, (p, b, q) => ZenithHttp.Dispatch(p, b)),               // 天顶世界
			new(SurfaceLineHttp.Handles, (p, b, q) => SurfaceLineHttp.Dispatch(p, b)),     // 人工地表线
			new(NavCalibHttp.Handles, (p, b, q) => NavCalibHttp.Dispatch(p, b)),           // 寻路校准
			new(NoSpawn.Handles, (p, b, q) => NoSpawn.Dispatch(p, b)),                     // 不刷怪开关
			new(RenderHttp.Handles, (p, b, q) => RenderHttp.Dispatch(p, b)),               // 区域渲染 PNG
			new(PaletteHttp.Handles, (p, b, q) => PaletteHttp.Dispatch(p, b)),             // 素材图鉴
			new(DesignHttp.Handles, (p, b, q) => DesignHttp.Dispatch(p, b)),               // 设计稿
			new(RegionMoveHttp.Handles, (p, b, q) => RegionMoveHttp.Dispatch(p, b)),       // 区域搬家
			new(BiomeMapHttp.Handles, (p, b, q) => BiomeMapHttp.Dispatch(p, b)),           // 群系地图
			new(SkyStarHttp.Handles, (p, b, q) => SkyStarHttp.Dispatch(p, b)),             // 空岛侧面、落星
			new(WeaponPriorityHttp.Handles, (p, b, q) => WeaponPriorityHttp.Dispatch(p, b)), // 武器优先表
			new(FieldSkillsHttp.Handles, (p, b, q) => FieldSkillsHttp.Dispatch(p, b)),     // 场地技能表
			new(WeaponLab.Handles, (p, b, q) => WeaponLab.Dispatch(p, b)),                 // 武器实验室
			new(ArenaHttp.Handles, (p, b, q) => ArenaHttp.Dispatch(p, b)),
			new(Dd2Http.Handles, (p, b, q) => Dd2Http.Dispatch(p, b)),                     // 撒旦军队
			new(HideCursor.Handles, (p, b, q) => HideCursor.Dispatch(p, b)),               // 共享窗口不画光标
			new(ChestFinder.Handles, (p, b, q) => ChestFinder.Dispatch(p, b)),             // 按种类找宝箱
			new(MimicHttp.Handles, (p, b, q) => MimicHttp.Dispatch(p, b)),                 // 召宝箱怪
		};

		// 自己的四段路由,按顺序问
		static readonly Func<string, string, NameValueCollection, (int Status, string Body)?>[] RouteTable =
			{ RoutesA, RoutesB, RoutesC, RoutesD };

		public static (int Status, string Body) Dispatch(string path, string payload = "{}",
			NameValueCollection query = null)
		{
			// 别名:主播说"开狩猎",agent 会发 /hunter
			if (path is "/hunter" or "/hunting") path = "/hunt";
			IdleWatcher.NoteRequest(path);   // agent 亲自发请求也算"忙"
			// 存/取箱在跑时挡掉导航类请求(Actions/StashGuard.cs)
			if (StashGuard.Check(path, payload) is { } refused) return refused;
			foreach (var fwd in DispatchForwards)
				if (fwd.Owns(path)) return fwd.Run(path, payload, query);
			foreach (var segment in RouteTable)
				if (segment(path, payload, query) is { } answer) return answer;
			return (404, "{\"error\":\"not_found\"}");
		}
	}
}
