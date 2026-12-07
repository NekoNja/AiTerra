using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	public partial class HttpServerSystem
	{
		// 路由第 1 段(/state … /smash_altar)。认不出的路径回 null,Dispatch 接着问下一段
		static (int Status, string Body)? RoutesA(string path, string payload, NameValueCollection query) =>
			RouteSegmentA.Table.TryGetValue(path, out var handler) ? handler(new RouteSegmentA.Req(path, payload, query)) : null;

		// 第 1 段的处理函数都放在这里:一个路径一个小函数,表在最下面
		static class RouteSegmentA
		{
			internal sealed class Req
			{
				public readonly string Path, Payload;
				public readonly NameValueCollection Query;
				public Req(string path, string payload, NameValueCollection query) { Path = path; Payload = payload; Query = query; }

				public int? Int(string key) => BodyInt(Payload, key);
				public string Str(string key) => BodyStr(Payload, key);
				// "key": true / false(冒号两边可以有空白)
				public bool Is(string key, bool value) => Regex.IsMatch(Payload ?? "", "\"" + key + "\"\\s*:\\s*" + (value ? "true" : "false"));
				// 去掉空格后的请求体。老接口靠它做子串匹配;请求体是 null 时照样抛(和以前一样回 500)
				public string Squashed => Payload.Replace(" ", "");
				public string SquashedOrEmpty => (Payload ?? "").Replace(" ", "");
			}

			// ───────── 回包常量 ─────────
			const string Ok = "{\"ok\":true}";
			const string Busy = "{\"ok\":false,\"error\":\"game_busy\"}";
			const string BusyCn = "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"主线程没响应,游戏可能暂停了\"}";
			const string BusyReason = "{\"ok\":false,\"reason\":\"game_busy\"}";
			const string BusyPaused = "{\"ok\":false,\"error\":\"game_busy\",\"detail\":\"Game thread did not respond within 2500ms; the game may be paused.\"}";
			const string NoPlayer = "{\"error\":\"no_player\"}";

			// ───────── 主线程小工具 ─────────
			// 主线程算出整个回包;超时 503
			static (int Status, string Body) Main503((Func<(int Status, string Body)> work, string busy) job, int timeoutMs = 3000) =>
				OnMain(job.work, out var answer, timeoutMs) ? answer : (503, job.busy);

			// 主线程算出回包正文;超时 503
			static (int Status, string Body) Text503(Func<string> work, string busy, int timeoutMs = 3000) =>
				OnMain(work, out string text, timeoutMs) ? (200, text) : (503, busy);

			// 主线程算出回包正文;超时也是 200,正文换成 game_busy(这几个接口一直这么回)
			static (int Status, string Body) Text200(Func<string> work, int timeoutMs = 3000)
			{
				OnMain(work, out string text, timeoutMs);
				return (200, text ?? Busy);
			}

			static string Esc(string s) => JsonEsc(s);
			// 没给的坐标用人所在的格(只在需要时才读玩家)
			static (int x, int y) CenterOr(int? x, int? y)
			{
				var pl = Main.LocalPlayer;
				return (x ?? (int)(pl.Center.X / 16f), y ?? (int)(pl.Center.Y / 16f));
			}

			// ───────── 只读的感知类 ─────────
			delegate bool RequestParser<T>(string payload, out T request, out string error);

			// 解析失败 400 原样回解析器的错误;主线程 2.5 秒内没答 503
			static (int Status, string Body) Captured<T>(string payload, RequestParser<T> parse, Func<T, (int Status, string Body)> capture)
			{
				if (!parse(payload, out T request, out string error)) return (400, error);
				return OnMain(() => capture(request), out var answer, timeoutMs: 2500) ? answer : (503, BusyPaused);
			}

			static (int, string) State(Req r) => (200, StateSerializer.ToJson(LatestSnapshot));
			static (int, string) PerceptionGrid(Req r) => PerceptionGridSystem.ReadJson();
			static (int, string) MapRectRoute(Req r) => Captured<MapRectRequest>(r.Payload, (string p, out MapRectRequest q, out string e) => MapRectRequest.TryParse(p, out q, out e), MapRect.Capture);
			static (int, string) MapSearchRoute(Req r) => Captured<MapSearchRequest>(r.Payload, MapSearchRequest.TryParse, MapSearch.Capture);

			// 带 biome/layer 的按群系找地方(Infra/BiomeMapHttp.cs);其余照旧找宝箱/生命水晶/墓碑/暗影珠
			static (int, string) Find(Req r) => BiomeMapHttp.IsBiomeFind(r.Payload)
				? BiomeMapHttp.AgentFind(r.Payload)
				: Captured<FindRequest>(r.Payload, FindRequest.TryParse, FindTreasures.Capture);

			// 地牢金箱普查:数量、坐标、锁、开箱站位,不读内容
			static (int, string) DungeonChestList(Req r) =>
				OnMain(() => DungeonChests.Capture(), out var answer, timeoutMs: 2500) ? answer : (503, BusyPaused);

			static (int, string) Cursor(Req r)
			{
				if (Main.LocalPlayer is not { active: true } p) return (200, NoPlayer);
				float worldX = Main.mouseX + Main.screenPosition.X;
				float worldY = Main.mouseY + Main.screenPosition.Y;
				// 光标相对人中心的偏移(格),和 /control 的 mx/my 同一口径
				float offX = (worldX - p.position.X - p.width / 2f) / 16f;
				float offY = (worldY - p.position.Y - p.height / 2f) / 16f;
				int cellX = (int)(worldX / 16f), cellY = (int)(worldY / 16f);
				return (200, "{\"mx\":" + offX.ToString("F3") + ",\"my\":" + offY.ToString("F3") + ",\"tile_x\":" + cellX + ",\"tile_y\":" + cellY + "}");
			}

			// 能挖到的范围(包围盒)。tML 没有 GetTileRegion,只好逐格问 Reach.CanMine(原版挥镐也是这个判据)。
			// 手长来自 tileRange + tileBoost + blockRange,和镐无关;镐只管挖不挖得动
			static (int, string) MineReach(Req r)
			{
				if (Main.LocalPlayer is not { active: true } p) return (200, NoPlayer);
				int boost = (p.HeldItem?.tileBoost ?? 0) + p.blockRange;
				int midX = (int)((p.position.X + p.width / 2f) / 16f);
				int midY = (int)((p.position.Y + p.height / 2f) / 16f);
				int span = Player.tileRangeX + Player.tileRangeY + boost + 4;
				int? minX = null, minY = null, maxX = null, maxY = null;
				for (int dx = -span; dx <= span; dx++)
					for (int dy = -span; dy <= span; dy++)
					{
						int x = midX + dx, y = midY + dy;
						if (!Reach.CanMine(p, x, y)) continue;
						minX = Math.Min(minX ?? x, x); maxX = Math.Max(maxX ?? x, x);
						minY = Math.Min(minY ?? y, y); maxY = Math.Max(maxY ?? y, y);
					}
				if (minX == null) return (200, "{\"error\":\"no_reach\"}");
				return (200, $"{{\"lx\":{minX},\"ly\":{minY},\"hx\":{maxX},\"hy\":{maxY}}}");
			}

			// 逐帧追踪开关(默认关:开着时候选表一行几千字,真正的事件全被淹)
			static (int, string) Trace(Req r)
			{
				string s = r.Squashed;
				if (s.Contains("\"on\":true")) DiagLog.Trace = true;
				else if (s.Contains("\"on\":false")) DiagLog.Trace = false;
				return (200, "{\"trace\":" + (DiagLog.Trace ? "true" : "false") + "}");
			}

			static (int, string) EventsClear(Req r) { EventLog.Clear(); return (200, Ok); }
			// 挖掘表在主线程 PostUpdateEverything 里导出(要读地形)
			static (int, string) DigTable(Req r) { DigTableSystem.Pending = true; return (200, Ok); }

			// 存档后退出整个游戏(改完代码重新打包用)。SaveAndQuit 在后台线程存完才回调,关窗口得回主线程
			static (int, string) Quit(Req r)
			{
				MainThread.Queue(() => WorldGen.SaveAndQuit(() => MainThread.Queue(() => Main.instance.Exit())));
				return (200, "{\"ok\":true,\"note\":\"saving world and player, then exiting\"}");
			}

			// ───────── 穿戴 ─────────
			// {"slot":45} 穿背包那一格;{"item":"名字或id"} 在背包里找(11-20 鱼 B);饰品可加 replace,头身腿可加 vanity。
			// 主线程穿完才回话(以前入队就报 ok,没穿上也看不出来)
			static (int, string) Equip(Req r)
			{
				int? slot = r.Int("slot");
				var replaceHit = Regex.Match(r.Payload ?? "", "\"replace\"\\s*:\\s*\"([^\"]+)\"");
				string replace = replaceHit.Success ? replaceHit.Groups[1].Value : null;
				string raw = "";
				int item = slot.HasValue ? 0 : HttpParams.PayloadItem(r.Payload, "item", out raw);

				if (slot == null && item != 0)
				{
					if (!OnMain(() => EquipFindSlot(Main.LocalPlayer, item, raw), out int found)) found = -2;
					if (found >= 0) slot = found;
					else return EquipNotInBag(r, item, raw, found == -2);
				}
				if (slot == null)
					return (400, "{\"error\":\"bad_params\",\"usage\":\"POST /equip {\\\"slot\\\":45} 或 {\\\"item\\\":\\\"名字或id\\\"},饰品可加 replace\"}");
				int chosen = slot.Value;
				return Main503((() => EquipAnswer(chosen, replace, r.Is("vanity", true)), BusyCn));
			}

			// 背包里没找到:身上已经穿着(含时装栏)就说在哪一格(12-03 第 5 条),否则 409
			static (int, string) EquipNotInBag(Req r, int item, string raw, bool busy)
			{
				bool vanity = r.Is("vanity", true);
				if (!busy && OnMain(() => EquipWornAnswer(Main.LocalPlayer, item, raw, vanity), out var worn) && worn is { } answer)
					return answer;
				if (busy) return (503, Busy);
				return (409, "{\"ok\":false,\"error\":\"item_not_in_inventory\",\"item\":\"" + Esc(raw) + "\",\"detail\":\"背包里没有这件,身上也没穿着(存在小鲸鱼/箱子里的先拿出来)\"}");
			}

			// 脱回背包(11-12 主播):item 一件、armor_slot 一格(0~2 护甲 3~9 饰品 10~19 时装)、what 一整类;放不下的写在 left_on
			static (int, string) Unequip(Req r)
			{
				string item = r.Str("item") ?? r.Int("item")?.ToString();
				int? armorSlot = r.Int("armor_slot");
				string what = r.Str("what");
				if (item == null && armorSlot == null && what == null)
					return (400, "{\"ok\":false,\"error\":\"bad_params\",\"usage\":\"POST /unequip {\\\"item\\\":\\\"名字或id\\\"} | {\\\"armor_slot\\\":3} | {\\\"what\\\":\\\"armor|accessories|vanity|all\\\"}\"}");
				return Main503((() => UnequipAnswer(item, armorSlot, what), BusyCn));
			}

			// 空着的饰品格从背包挑来戴满(规则在 AccessoryFill;恶魔之心吃完也会自动做一次),回包列这次新戴上的
			static (int, string) AccessoryFillRoute(Req r) => Main503((() =>
			{
				var p = Main.LocalPlayer;
				if (p == null || !p.active || p.dead) return (409, "{\"ok\":false,\"error\":\"no_player\"}");
				string WornName(int i) => p.armor[i]?.IsAir == false ? p.armor[i].Name : "";
				var wasEmpty = Enumerable.Range(3, 7).Where(i => WornName(i) == "").ToList();
				AccessoryFill.Fill(p);
				var added = wasEmpty.Where(i => p.armor[i]?.IsAir == false)
					.Select(i => "{\"armor_slot\":" + i + ",\"name\":\"" + Esc(p.armor[i].Name) + "\"}");
				return (200, "{\"ok\":true,\"equipped\":[" + string.Join(",", added) + "]}");
			}, Busy));

			// 测试用换装(会清背包):{"op":"list"} / {"op":"apply","class":..,"stage":..} / {"op":"restore"}
			static (int, string) DebugLoadout(Req r)
			{
				string op = r.Str("op") ?? "list";
				string cls = r.Str("class") ?? "";
				string stage = r.Str("stage") ?? "";
				return Main503((() =>
				{
					var p = Main.LocalPlayer;
					if (p == null || !p.active) return (409, "{\"ok\":false,\"error\":\"no_player\"}");
					if (op == "list") return (200, Loadouts.ListJson());
					bool ok = false;
					string result = op switch
					{
						"restore" => Loadouts.Restore(p, out ok),
						"apply" => Loadouts.Apply(p, cls, stage, out ok),
						_ => "bad_op",
					};
					return (ok ? 200 : 409, "{\"ok\":" + (ok ? "true" : "false") + ",\"result\":\"" + Esc(result) + "\"}");
				}, Busy));
			}

			// ───────── 开袋 / 救 NPC ─────────
			// 宝藏袋/匣子只由 agent 手动开(11-12)。op 不给时:带了 what 或 count 就是开,否则只看
			static (int, string) OpenBagsRoute(Req r)
			{
				string what = r.Str("what");
				string op = r.Str("op") ?? (what != null || r.Int("count") != null ? "open" : "list");
				what ??= "boss";
				int count = r.Int("count") ?? 0;
				return Main503((() =>
				{
					if (op == "open")
					{
						bool started = OpenBags.Start(what, count, out string why);
						return started
							? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"等 task_done(task=open_bags)\",\"status\":" + OpenBags.StatusJson() + "}")
							: (409, "{\"ok\":false,\"error\":\"" + Esc(why) + "\",\"status\":" + OpenBags.StatusJson() + "}");
					}
					if (op == "stop") OpenBags.Stop("agent 叫停");
					string status = OpenBags.StatusJson();
					// 空参数只看不开(12-04 #48:直播两次把 {} 当成开了)。回包开头就写明这是查看,last/outcome 是上一回的
					if (op == "list" && status.StartsWith("{"))
						status = "{\"note\":\"这是查看,没开(空参数 {} 只查看)。开宝藏袋用 {\\\"what\\\":\\\"boss\\\"},开匣子 {\\\"what\\\":\\\"crates\\\"},都开 {\\\"what\\\":\\\"all\\\"};outcome/last 是上一回开袋的结果,不是这一次\",\"opened\":false,\"action\":\"list\"," + status.Substring(1);
					return (200, status);
				}, Busy));
			}

			// 被困 NPC(11-12):op list/go/stop,who 指定哪个;NPC 不在加载范围先走到最后见到它的地方(12-04 #43)
			static (int, string) RescueNpcRoute(Req r)
			{
				int? who = r.Int("who");
				string op = r.Str("op") ?? (who != null ? "go" : "list");
				return Main503((() =>
				{
					if (op == "go")
					{
						if (!RescueNpc.Start(who, out string why))
							return (409, "{\"ok\":false,\"error\":\"" + why + "\",\"status\":" + RescueNpc.ListJson() + "}");
						var sb = new StringBuilder("{\"ok\":true,\"accepted\":true");
						if (RescueNpc.Approaching) sb.Append(",\"walking_to_last_seen\":true,\"detail\":\"").Append(Esc(RescueNpc.ApproachNote)).Append('"');
						sb.Append(",\"note\":\"等 task_done(task=rescue_npc)\",\"status\":").Append(RescueNpc.ListJson()).Append('}');
						return (200, sb.ToString());
					}
					if (op == "stop") RescueNpc.Stop("agent 叫停");
					return (200, RescueNpc.ListJson());
				}, Busy));
			}

			// ───────── 背包 / 按键 / 交互 ─────────
			static (int, string) Swap(Req r)
			{
				var q = r.Query ?? new NameValueCollection();
				if (!int.TryParse(q["src"], out int src) || !int.TryParse(q["dst"], out int dst))
					return (400, "{\"error\":\"bad_params\",\"usage\":\"GET /swap?src=15&dst=0\"}");
				_swapQueue.Enqueue((src, dst));   // 主线程换
				return (200, $"{{\"ok\":true,\"src\":{src},\"dst\":{dst}}}");
			}

			static readonly (string Key, Action<ControlInput> Press)[] ControlKeys =
			{
				("left", c => c.Left = true), ("right", c => c.Right = true),
				("up", c => c.Up = true), ("down", c => c.Down = true),
				("jump", c => c.Jump = true), ("use_item", c => c.UseItem = true), ("use_tile", c => c.UseTile = true),
			};

			static readonly Regex ControlKeyNames = new("\"keys?\":(?:\\[([^\\]]*)\\]|\"([a-z_]+)\")", RegexOptions.Compiled);

			// {"left":true,...}、{"key":"use_item"}、{"keys":["left","jump"]} 都认(11-20 鱼:只写 key 时一个键都没认出来);
			// 另有 selected_slot、mx/my(光标偏移,格)、sc、jump_place。什么都没给 = 松手(11-15)
			static (int, string) Control(Req r)
			{
				string s = r.Squashed;
				var named = new HashSet<string>();
				foreach (Match m in ControlKeyNames.Matches(s))
				{
					string list = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
					foreach (string piece in list.Split(',')) named.Add(piece.Trim('"'));
				}
				var ci = new ControlInput { SelectedSlot = -1 };
				bool anyKey = false;
				foreach (var (key, press) in ControlKeys)
					if (s.Contains("\"" + key + "\":true") || named.Contains(key)) { press(ci); anyKey = true; }
				if (s.Contains("\"jump_place\":true")) StateSnapshotPlayer.JumpPlaceEnabled = true;
				if (ci.UseItem) AgentHold.Touch();

				var slotHit = Regex.Match(s, "\"selected_slot\"\\s*:\\s*(\\d+)");
				if (slotHit.Success)
				{
					ci.SelectedSlot = int.Parse(slotHit.Groups[1].Value);
					// 切到炸弹/药水那一格:一会儿之内战斗别给换走(AgentHold)
					if (Main.LocalPlayer is { } holder && ci.SelectedSlot is >= 0 and < 10) AgentHold.Set(holder.inventory[ci.SelectedSlot]);
				}
				var mxHit = Regex.Match(s, "\"mx\":(-?[0-9.]+)");
				var myHit = Regex.Match(s, "\"my\":(-?[0-9.]+)");
				if (mxHit.Success) ci.Mx = float.Parse(mxHit.Groups[1].Value, CultureInfo.InvariantCulture);
				if (myHit.Success) ci.My = float.Parse(myHit.Groups[1].Value, CultureInfo.InvariantCulture);
				var scHit = Regex.Match(s, "\"sc\":(\\d+)");
				if (scHit.Success) ci.SmartCursor = int.Parse(scHit.Groups[1].Value);
				ci.Tick = (long)Main.GameUpdateCount;

				bool release = !anyKey && !slotHit.Success && !mxHit.Success && !myHit.Success && !scHit.Success && !s.Contains("jump_place");
				PendingControl = release ? null : ci;
				// 手上的东西按了也没用就说出来(11-19 鱼 bug 9:拿光明钥匙按 use_item 一直回 ok)
				string useWarn = ci.UseItem ? MimicSummon.UseWarning(Main.LocalPlayer, ci.SelectedSlot) : null;
				if (release && Regex.IsMatch(s, "\"[A-Za-z_]+\":"))
					// 请求体有字段却一个都不认:多半参数名写错了,别装作松手成功
					return (400, "{\"ok\":false,\"error\":\"no_known_keys\",\"detail\":\"" + Esc("一个键都没认出来,什么也没按(已松开所有键)。认的写法:{\"use_item\":true} / {\"key\":\"use_item\"} / {\"keys\":[\"left\",\"jump\"]},还有 selected_slot、mx/my。想用一件东西并知道用没用出去,发 /use_item {\"item\":\"名字或id\"}") + "\"}");
				if (release) return (200, "{\"ok\":true,\"released\":true}");
				if (useWarn != null) return (200, "{\"ok\":true,\"warn\":\"" + Esc(useWarn) + "\"}");
				return (200, ci.UseItem ? "{\"ok\":true,\"note\":\"只是按下使用键,不保证用出去;要回包说清楚用没用出去用 /use_item\"}" : Ok);
			}

			// 开箱/开门这类右键:排队给主线程,结果(包括被拒的原因)在 /state 的 last_interact。
			// x/y、tile_x/tile_y、tx/ty 都认,数字字符串也认(12-02 鱼15)
			static (int, string) Interact(Req r)
			{
				_ = r.Squashed;
				int? x = HttpParams.PayloadInt(r.Payload, "tile_x") ?? HttpParams.PayloadInt(r.Payload, "x") ?? HttpParams.PayloadInt(r.Payload, "tx");
				int? y = HttpParams.PayloadInt(r.Payload, "tile_y") ?? HttpParams.PayloadInt(r.Payload, "y") ?? HttpParams.PayloadInt(r.Payload, "ty");
				if (x is not int tx || y is not int ty)
					return (400, "{\"error\":\"bad_params\",\"usage\":\"POST /interact {\\\"x\\\":N,\\\"y\\\":N}(世界格坐标;tile_x/tile_y 也认)\"}");
				LastInteract = "pending";
				_interactQueue.Enqueue((tx, ty));
				return (200, "{\"ok\":true,\"tile_x\":" + tx + ",\"tile_y\":" + ty + ",\"note\":\"read last_interact from /state\"}");
			}

			static Match NumberField(string squashed, string key, bool signed = true) =>
				Regex.Match(squashed, "\"" + key + "\"\\s*:\\s*(" + (signed ? "-?" : "") + "\\d+)");

			// 相对人的 (dx,dy) 放东西,持续若干帧
			static (int, string) Place(Req r)
			{
				string s = r.Squashed;
				Match[] parts = { NumberField(s, "dx"), NumberField(s, "dy"), NumberField(s, "slot", false), NumberField(s, "duration_frames", false) };
				if (!parts.All(m => m.Success))
					return (400, "{\"error\":\"bad_params\",\"usage\":\"POST /place {dx,dy,slot,duration_frames,smart_cursor?}\"}");
				int[] v = parts.Select(m => int.Parse(m.Groups[1].Value)).ToArray();
				PlaceCoordinator.Start(new PlaceRequest { Dx = v[0], Dy = v[1], Slot = v[2], RemainingFrames = v[3] });
				return (200, Ok);
			}

			static (int, string) PlaceStop(Req r) { PlaceCoordinator.Stop(); return (200, Ok); }

			// 沿方向开路挖到目标格
			static (int, string) Mine(Req r)
			{
				string s = r.Squashed;
				var dirHit = Regex.Match(s, "\"dir\"\\s*:\\s*\"(left|right|up|down)\"");
				var xHit = NumberField(s, "target_wx");
				var yHit = NumberField(s, "target_wy");
				if (!dirHit.Success || !xHit.Success || !yHit.Success)
					return (400, "{\"error\":\"bad_params\",\"usage\":\"POST /mine {\\\"dir\\\":\\\"down\\\",\\\"target_wx\\\":N,\\\"target_wy\\\":N}\"}");
				MineDir dir = dirHit.Groups[1].Value switch { "left" => MineDir.Left, "right" => MineDir.Right, "up" => MineDir.Up, _ => MineDir.Down };
				var me = Main.LocalPlayer;
				int tx = int.Parse(xHit.Groups[1].Value), ty = int.Parse(yHit.Groups[1].Value);
				// 目标要格坐标。老 tb_mine 传像素(×16),出了地图范围保护就失效,往下挖一路挖到洞才停:超界就按像素折回
				if (tx >= Main.maxTilesX || ty >= Main.maxTilesY) { tx /= 16; ty /= 16; }
				// 生命水晶不实心,按着方向键会穿过去,扫描窗口一过就报 done、水晶还在。
				// 状态也写上:调用方接着轮询 /mine_status 不能读到上一回的 done
				if (tx >= 0 && ty >= 0 && Main.tile[tx, ty] is { HasTile: true } cell && cell.TileType == TileID.Heart)
				{
					string why = $"({tx},{ty}) 是生命水晶,/mine 只开路,人会穿过去挖不掉。用 tb_mine 或 /mine_tile";
					MineCoordinator.Outcome = "use_mine_tile";
					MineCoordinator.Reason = why;
					return (200, "{\"ok\":false,\"error\":\"use_mine_tile\",\"detail\":\"" + Esc(why) + "\",\"x\":" + tx + ",\"y\":" + ty + "}");
				}
				MineCoordinator.Start(new MineRequest
				{
					Dir = dir,
					StartWx = (int)(me.Center.X / 16f),
					StartWy = (int)((me.position.Y + me.height) / 16f) - 1,
					TargetWx = tx,
					TargetWy = ty,
				});
				return (200, Ok);
			}

			static (int, string) MineStatus(Req r) => (200, MineCoordinator.StatusJson());
			static (int, string) MineStop(Req r) { MineCoordinator.Stop(); return (200, Ok); }

			// ───────── 战斗 ─────────
			static (int, string) Fight(Req r)
			{
				string s = r.Squashed;
				if (s.Contains("\"active\":false")) FightCoordinator.Stop();
				else
				{
					var distHit = Regex.Match(s, "\"max_dist\":([0-9.]+)");
					float reach = distHit.Success ? float.Parse(distHit.Groups[1].Value, CultureInfo.InvariantCulture) : 20f;
					Combat.Resume();
					FightCoordinator.Start(reach);
				}
				return (200, Ok);
			}

			static (int, string) FightActive(Req r) => (200, "{\"active\":" + (FightCoordinator.IsActive ? "true" : "false") + "}");

			static (int, string) DamageMeterRoute(Req r)
			{
				// {"expanded":true|false} 展开收起,{"on":false} 关;回包是这一场的数据
				var expanded = Regex.Match(r.Payload ?? "", "\"expanded\"\\s*:\\s*(true|false)");
				var on = Regex.Match(r.Payload ?? "", "\"on\"\\s*:\\s*(true|false)");
				if (expanded.Success) DamageMeter.Expanded = expanded.Groups[1].Value == "true";
				if (on.Success) DamageMeter.Enabled = on.Groups[1].Value == "true";
				return Text503(DamageMeter.Json, Busy);
			}

			// ───────── 宝箱 / 容器 ─────────
			// 一条龙:走过去→开箱→掏空→验收;掏空后默认把空箱挖回来(11-14),{"keep_chest":true} 不挖
			static (int, string) CollectTreasure(Req r)
			{
				int? x = r.Int("x"), y = r.Int("y");
				TreasureGrab.KeepChest = r.Is("keep_chest", true);
				if (x == null || y == null) return (400, "{\"ok\":false,\"reason\":\"bad_params\"}");
				return Text503(() => TreasureGrab.Start(x.Value, y.Value, out string why) ? Ok : "{\"ok\":false,\"reason\":\"" + Esc(why) + "\"}", BusyReason, 2500);
			}

			static (int, string) CollectTreasureStatus(Req r) => Text503(TreasureGrab.StatusJson, BusyReason, 2500);
			static (int, string) CollectTreasureStop(Req r) => Text503(() => { TreasureGrab.Stop(); return Ok; }, BusyReason, 2500);

			static (int, string) LootAll(Req r) { _lootAllRequested = true; return (200, Ok); }

			// 容器坐标不给就用人所在那一格
			static int ContainerCoord(string squashed, string key, Player me, Func<Player, float> axis, int fallbackWithoutPlayer = 0)
			{
				var hit = NumberField(squashed, key);
				return hit.Success ? int.Parse(hit.Groups[1].Value) : me != null ? (int)(axis(me) / 16f) : fallbackWithoutPlayer;
			}

			static (int, string) ContainerInfo(Req r)
			{
				string s = r.Squashed;
				var me = Main.LocalPlayer;
				int x = ContainerCoord(s, "x", me, pl => pl.Center.X), y = ContainerCoord(s, "y", me, pl => pl.Center.Y);
				string info = ContainerOps.Info(x, y, out string why);
				return (200, info != null ? "{\"ok\":true," + info + "}" : "{\"ok\":false,\"reason\":\"" + Esc(why) + "\"}");
			}

			delegate int ContainerMove(int x, int y, int id, int count, out string why);

			// /container_take 和 /container_put 只差方向和字段名
			static (int, string) ContainerTransfer(Req r, ContainerMove move, string countField)
			{
				string s = r.Squashed;
				var me = Main.LocalPlayer;
				int x = ContainerCoord(s, "x", me, pl => pl.Center.X);
				int y = ContainerCoord(s, "y", me, pl => pl.Center.Y);
				var idHit = NumberField(s, "id");
				int id = idHit.Success ? int.Parse(idHit.Groups[1].Value) : 0;
				var countHit = NumberField(s, "count");
				int count = countHit.Success ? int.Parse(countHit.Groups[1].Value) : -1;
				if (id <= 0) return (200, "{\"ok\":false,\"reason\":\"bad_id\"}");
				int n = move(x, y, id, count, out string why);
				string reason = "\"reason\":\"" + Esc(why) + "\"}";
				return (200, n >= 0 ? "{\"ok\":true,\"" + countField + "\":" + n + ",\"requested\":" + count + "," + reason : "{\"ok\":false," + reason);
			}

			// ───────── 照明 / 开关 ─────────
			static void OnOff(string squashed, Action<bool> set)
			{
				if (squashed.Contains("\"on\":true")) set(true);
				if (squashed.Contains("\"on\":false")) set(false);
			}

			// 召出 boss 后自动传到队友身边(11-15,联机默认开)
			static (int, string) SummonTpRoute(Req r)
			{
				OnOff(r.SquashedOrEmpty, v => SummonTp.Enabled = v);
				return (200, "{\"ok\":true,\"on\":" + (SummonTp.Enabled ? "true" : "false") + ",\"last\":\"" + Esc(SummonTp.Last) + "\"}");
			}

			// 水下拿/扔荧光棒(11-15 主播要取消,默认关)
			static (int, string) LiquidLight(Req r)
			{
				OnOff(r.SquashedOrEmpty, v => LiquidLighting.Enabled = v);
				return (200, "{\"ok\":true,\"on\":" + (LiquidLighting.Enabled ? "true" : "false") + "}");
			}

			static bool IsJsonBool(JsonElement e) => e.ValueKind is JsonValueKind.True or JsonValueKind.False;

			// {"on":bool} 开关自动照明;{"exclude_pet_light":bool} 判亮度时扣不扣宠物光(11-22,默认扣),可单发也可和 on 一起
			static (int, string) Lighting(Req r)
			{
				try
				{
					using var doc = JsonDocument.Parse(r.Payload);
					var root = doc.RootElement;
					bool petGiven = root.TryGetProperty("exclude_pet_light", out var pet) && IsJsonBool(pet);
					if (petGiven) AutoLighting.SetExcludePetLight(pet.GetBoolean());
					bool onPresent = root.TryGetProperty("on", out var on);
					if (petGiven && !onPresent)
						return (200, "{\"accepted\":true,\"exclude_pet_light\":" + (AutoLighting.ExcludePetLight ? "true" : "false") + "}");
					if (!onPresent || !IsJsonBool(on)) return (400, "{\"accepted\":false,\"reason\":\"expected_boolean_on\"}");
					AutoLighting.SetEnabled(on.GetBoolean());
					return (200, "{\"accepted\":true}");
				}
				catch (JsonException) { return (400, "{\"accepted\":false,\"reason\":\"bad_json\"}"); }
			}

			// 只为兼容留着:真正放没放上由照明管理器异步核实
			static (int, string) TorchHere(Req r)
			{
				AutoLighting.Request();
				return (200, "{\"accepted\":true,\"status_url\":\"/lighting/status\"}");
			}

			// 12-05 #9:是不是"只剩自己扛 boss"在主线程上判;{"force":true} 不拦
			static (int, string) QuickHeal(Req r)
			{
				bool force = r.SquashedOrEmpty.Contains("\"force\":true");
				return OnMain(() => SurvivalReflex.ManualHeal(Main.LocalPlayer, force), out string text, 2500)
					? (200, text) : (200, "{\"ok\":false,\"reason\":\"game_busy\"}");
			}

			// ───────── 测试用 ─────────
			// 换渔夫任务 {"fish":2450};{"list":true} 或不给 fish 列全部任务鱼
			static (int, string) DebugAngler(Req r)
			{
				int? fish = r.Int("fish");
				bool list = r.SquashedOrEmpty.Contains("\"list\":true") || fish == null;
				return Text200(() => list ? AnglerAuto.QuestListJson() : AnglerAuto.DebugQuest(fish.Value));
			}

			// {"id":2002,"count":30} 放进背包第一个空格;{"list_mod":"ImproveGame"} 列那个模组的物品;{"clear_slot":10} 清一格
			static (int, string) DebugItem(Req r)
			{
				int? id = r.Int("id");
				int count = r.Int("count") ?? 1;
				return Text200(() =>
				{
					var p = Main.LocalPlayer;
					var modHit = Regex.Match(r.Payload ?? "", "\"list_mod\"\\s*:\\s*\"([^\"]+)\"");
					if (modHit.Success) return ModItemListJson(modHit.Groups[1].Value);
					if (BodyInt(r.Payload, "clear_slot") is int clear && clear >= 0 && clear < 58)
					{
						string was = p.inventory[clear]?.Name ?? "";
						p.inventory[clear] = new Item();
						return "{\"ok\":true,\"cleared\":" + clear + ",\"was\":\"" + Esc(was) + "\"}";
					}
					if (id is not int type || type <= 0 || type >= Terraria.ModLoader.ItemLoader.ItemCount) return "{\"ok\":false,\"error\":\"bad_id\"}";
					int free = Enumerable.Range(0, 50).FirstOrDefault(i => p.inventory[i] == null || p.inventory[i].IsAir, -1);
					if (free < 0) return "{\"ok\":false,\"error\":\"inventory_full\"}";
					var given = new Item();
					p.inventory[free] = given;
					given.SetDefaults(type);
					given.stack = Math.Clamp(count, 1, given.maxStack);
					return "{\"ok\":true,\"slot\":" + free + ",\"name\":\"" + Esc(Lang.GetItemNameValue(type)) + "\",\"stack\":" + given.stack + "}";
				});
			}

			static string ModItemListJson(string modName)
			{
				var rows = new List<string>();
				for (int t = ItemID.Count; t < Terraria.ModLoader.ItemLoader.ItemCount; t++)
					if (Terraria.ModLoader.ItemLoader.GetItem(t) is { } mi && mi.Mod.Name == modName)
						rows.Add("[" + t + ",\"" + Esc(mi.Name) + "\",\"" + Esc(Lang.GetItemNameValue(t)) + "\"]");
				return "{\"ok\":true,\"items\":[" + string.Join(",", rows) + "]}";
			}

			// 调试(11-15 查直通车岩浆):一行一串字符。# 实心 R 绳 P 平台 o 别的不实心 . 空;
			// 空格里有液体写 L/W/H(岩浆/水/蜂蜜),实心格里藏着液体写小写;? 联机没加载;地图外是空格
			static (int, string) TilesDump(Req r)
			{
				int? x0 = r.Int("x0"), y0 = r.Int("y0"), x1 = r.Int("x1"), y1 = r.Int("y1");
				if (x0 == null || y0 == null || x1 == null || y1 == null || x1 - x0 > 120 || y1 - y0 > 120)
					return (400, "{\"ok\":false,\"error\":\"bad_params(最多 120×120)\"}");
				var rows = new StringBuilder();
				OnMain(() =>
				{
					for (int ty = y0.Value; ty <= y1.Value; ty++)
					{
						if (ty != y0.Value) rows.Append(',');
						rows.Append('"').Append(ty).Append(' ');
						for (int tx = x0.Value; tx <= x1.Value; tx++) rows.Append(DumpChar(tx, ty));
						rows.Append('"');
					}
					return "";
				}, out _);
				return (200, "{\"ok\":true,\"x0\":" + x0 + ",\"y0\":" + y0 + ",\"rows\":[" + rows + "]}");
			}

			static char DumpChar(int x, int y)
			{
				if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return ' ';
				if (Main.netMode == NetmodeID.MultiplayerClient && !Main.sectionManager.TileLoaded(x, y)) return '?';
				var t = Main.tile[x, y];
				char liquid = t.LiquidAmount == 0 ? '\0' : t.LiquidType switch { LiquidID.Lava => 'L', LiquidID.Honey => 'H', _ => 'W' };
				bool solid = t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !t.IsActuated;
				if (solid) return liquid == '\0' ? '#' : char.ToLower(liquid);
				if (liquid != '\0') return liquid;
				if (!t.HasTile) return '.';
				if (Main.tileRope[t.TileType]) return 'R';
				return TileID.Sets.Platforms[t.TileType] ? 'P' : 'o';
			}

			// ───────── 采集类(进度都看 /harvest_status) ─────────
			// 砍树:trees 几棵 / wood 多少木头,先到先停,都不给砍 3 棵。给 cactus 或 set 就改成砍仙人掌(11-22,同 /cactus)
			static (int, string) Chop(Req r)
			{
				if (r.Int("cactus") is int || r.Str("set") != null) return CactusStart(r.Payload);
				int trees = r.Int("trees") ?? 0, wood = r.Int("wood") ?? 0;
				if (trees == 0 && wood == 0) trees = 3;
				int radius = r.Int("radius") ?? 60;
				return HarvestStart((out string why) => Harvest.StartChop(trees, wood, radius, out why));
			}

			// 砍仙人掌(11-22,Actions/CactusJob.cs):cactus 身上攒到几个、set armor=75/full=100、more 再多几个;radius 默认 300。
			// {"find_only":true} 只列附近的仙人掌
			static (int, string) Cactus(Req r)
			{
				if (!r.Is("find_only", true)) return CactusStart(r.Payload);
				int radius = Math.Clamp(r.Int("radius") ?? 300, 1, 1500);
				int n = Math.Clamp(r.Int("n") ?? 10, 1, 100);
				return Text200(() =>
				{
					var (cx, cy) = CenterOr(null, null);
					return CactusJob.FindJson(cx, cy, radius, n);
				}, 8000);
			}

			static (int, string) CactusStatus(Req r) => Text200(() => CactusJob.StatusJson());
			static (int, string) CactusStop(Req r) => Text200(() => { CactusJob.Stop(); return CactusJob.StatusJson(); });

			// 种南瓜/收南瓜(11-22,Actions/PumpkinFarm.cs)
			static (int, string) Pumpkin(Req r) => PumpkinFarm.Http(r.Path, r.Payload);

			// 把一坨矿挖完;x,y 指定哪一坨,不给挖身边最近的
			static (int, string) MineVein(Req r)
			{
				int? x = r.Int("x"), y = r.Int("y");
				int radius = r.Int("radius") ?? 16;
				return HarvestStart((out string why) => Harvest.StartVein(x, y, radius, out why));
			}

			// 挖指定的一格(水晶、矿、树都行;/mine 只开路不保证挖到这格)。
			// 挨着水就换潜水那套:下水挖、憋气保险、挖完回岸(11-05)。连发时说清顶掉了哪一单、怎么看结果(11-23 克 bug 6)
			static (int, string) MineTile(Req r)
			{
				int? x = r.Int("x"), y = r.Int("y");
				if (x == null || y == null) return (400, "{\"ok\":false,\"error\":\"bad_params\"}");
				string displaced = null;
				var (status, body) = HarvestStart((out string why) =>
				{
					displaced = Harvest.RunningLabel;
					bool dive = Harvest.InWater(x.Value, y.Value) && !global::AiTerra.Nav.Game.NavSnapshot.WaterMode;
					return dive ? Harvest.StartDive(x.Value, y.Value, out why) : Harvest.StartTile(x.Value, y.Value, out why, force: r.Is("force", true));
				});
				if (!body.StartsWith(Ok)) return (status, body);
				string replacedJson = displaced == null ? "" : ",\"replaced\":\"" + Esc(displaced) + " 那一单被这次顶掉了,没挖完\"";
				const string poll = "等 /harvest_status 的 outcome 不是 running(或 task_done task=harvest)再发下一格;cells_now/removed 是那格现在的真实状态。/item_use_status 只是最近一下挥镐,target.at 是哪一格";
				return (status, "{\"ok\":true,\"at\":[" + x + "," + y + "]" + replacedJson + ",\"note\":\"" + Esc(poll) + "\"}");
			}

			// 挖掘查询表(11-08):{"q":"明胶水晶"} → 物品 id、挖哪种格、radius(默认 80)内几处、最近一处;item 交给 /mine_item
			static (int, string) MineLookup(Req r)
			{
				string q = r.Str("q") ?? r.Str("name");
				int radius = Math.Clamp(r.Int("radius") ?? 80, 1, 300);
				if (string.IsNullOrEmpty(q))
					return (400, "{\"ok\":false,\"error\":\"bad_params\",\"usage\":\"POST /mine_lookup {\\\"q\\\":\\\"明胶水晶\\\"}\"}");
				return Text200(() => MineTable.LookupJson(q, radius));
			}

			// 野外宝石树(11-22):gem 名字或 item id,不给 = 七种都算。find_only 只找(radius 默认 300 最大 1500);
			// 否则砍最近的 trees 棵(默认 1 最多 20,radius 默认 150 最大 600)
			static (int, string) GemTreesRoute(Req r)
			{
				var gems = GemTrees.Parse(r.Str("gem"), r.Int("item"));
				int? x = r.Int("x"), y = r.Int("y");
				bool findOnly = r.Is("find_only", true);
				int radius = Math.Clamp(r.Int("radius") ?? (findOnly ? 300 : 150), 1, findOnly ? 1500 : 600);
				int n = Math.Clamp(r.Int("n") ?? 10, 1, 100);
				int trees = Math.Clamp(r.Int("trees") ?? 1, 1, 20);
				if (gems == null)
					return (400, "{\"ok\":false,\"error\":\"unknown_gem\",\"detail\":\"" + Esc("认不出宝石,写 紫晶/黄玉/蓝玉/翡翠/红玉/钻石/琥珀,或 item 给宝石 id(177~182、999),不给 = 七种都算") + "\"}");
				if (!findOnly) return HarvestStart((out string why) => GemTrees.StartChop(gems, x, y, radius, trees, out why), 8000);
				return Text200(() =>
				{
					var (px, py) = CenterOr(x, y);
					return GemTrees.FindJson(gems, px, py, radius, n);
				}, 8000);
			}

			// 七种宝石身边各有多少(矿/露天/宝石树),按估计能拿到的从多到少(11-22)
			static (int, string) GemFind(Req r)
			{
				int radius = Math.Clamp(r.Int("radius") ?? 300, 1, 1500);
				int? x = r.Int("x"), y = r.Int("y");
				return Text200(() =>
				{
					var (px, py) = CenterOr(x, y);
					return GemTrees.SummaryJson(px, py, radius);
				}, 8000);
			}

			// 下水把这一格挖了、捡了再回原处(寻路本身不下水)
			static (int, string) Dive(Req r)
			{
				int? x = r.Int("x"), y = r.Int("y");
				if (x == null || y == null) return (400, "{\"ok\":false,\"error\":\"bad_params\"}");
				return HarvestStart((out string why) => Harvest.StartDive(x.Value, y.Value, out why));
			}

			// 砸暗影珠/猩红之心:挖得过去直接砸,被挖不动的石头包着且有炸弹就先炸开(11-22,OrbBomb)
			static (int, string) SmashOrb(Req r)
			{
				int? x = r.Int("x"), y = r.Int("y");
				int radius = r.Int("radius") ?? 100;
				return HarvestStart((out string why) => OrbBomb.Start(x, y, radius, out why, viaSmash: true));
			}

			// 砸祭坛(11-05):走近、换锤力够 80 的锤子、砸、确认 6 格都没了;在水里就下水砸
			static (int, string) SmashAltar(Req r)
			{
				int? x = r.Int("x"), y = r.Int("y");
				int radius = r.Int("radius") ?? 100;
				return HarvestStart((out string why) => Harvest.StartAltar(x, y, radius, out why));
			}

			// ───────── /mine_item ─────────
			// 按物品挖(11-08 起陆续加):item 认数字/数字字符串/名字/宝石俗名;tile 直接给格种类;count 不给 = 范围内全挖;
			// find_only 只找;targets 多种一起挖 + "chests" 顺手开箱(11-26,Flow/MineMulti.cs)。
			// 半径规则(11-30 传奇档第一天,鱼给 radius 照样跑出几百格死在路上):给了 radius 就是硬上限,
			// 要放宽另给 expand:true 或 max_radius;没给 radius 照旧从 40 起放宽。radius:0 + x,y = 只挖这一格(11-18)
			static (int, string) MineItem(Req r)
			{
				var a = new MineItemArgs(r);
				var targets = MineMulti.ParseTargets(r.Payload, out int chests, out string targetErr, out string targetNote);
				(int Status, string Body) res;
				if (targetErr != null) res = (400, "{\"ok\":false,\"error\":\"" + Esc(targetErr) + "\"}");
				else if (targets != null) res = MineItemMulti(r, a, targets, chests, targetNote);
				else if (a.Item is < 0)
					res = (400, "{\"ok\":false,\"error\":\"unknown_item\",\"detail\":\"" + Esc("认不出物品:" + a.ItemRaw + "。item 给物品 id(数字或数字字符串都行)或名字,先用 /mine_lookup 查")
						+ "\",\"candidates\":" + ItemFuzzy.CandidatesJson(a.ItemRaw) + "}");
				else if (a.Item == null && a.Tile == null)
					res = (400, "{\"ok\":false,\"error\":\"bad_params\",\"usage\":\"POST /mine_item {\\\"item\\\":4988,\\\"count\\\":1}\"}");
				else res = a.FindOnly ? MineItemFind(r, a) : MineItemDig(r, a);

				string body = res.Body;
				// 挖格表里没有、但有怪会掉(毒刺 ← 黄蜂):带上 hint 和 droppers,指去 /hunt(12-04 #46)
				if (targets == null && a.Item is int wanted && wanted > 0 && body != null && body.Contains("not_in_table") && body.EndsWith("}")
					&& OnMain(() => ItemDropHint.ForItem(wanted), out var drop) && drop is { } dh)
					body = WithTail(body, ",\"hint\":\"" + Esc(dh.hint) + "\",\"droppers\":" + dh.droppersJson + ",\"use\":\"/hunt\"");
				// radius 被截了要说清问了多少、用了多少、为什么(12-02 K10)
				if (!a.Exact && a.RadiusRaw is int asked && asked != a.Radius && body != null && body.Length > 1 && body[0] == '{' && body.EndsWith("}"))
					body = WithTail(body, ",\"radius_clamped\":{\"asked\":" + asked + ",\"used\":" + a.Radius + ",\"why\":\"" + Esc(ClampWhy(asked, a.FindOnly)) + "\"}");
				return (res.Status, body);
			}

			static string WithTail(string json, string tail) => json.Substring(0, json.Length - 1) + tail + "}";

			static string ClampWhy(int asked, bool findOnly)
			{
				if (asked < 1) return "radius 至少 1(要只挖一格:radius:0 同时给 x,y)";
				if (findOnly) return "find_only 搜索半径最大 1500";
				return "开挖时 radius 最大 300(太远路上容易死)。要找更远的:先 find_only:true 看(最大 1500),或者走近了再挖;"
					+ "要在 300 挖完后自动往外放宽:加 \"expand\":true 或 \"max_radius\":N(最大 1500)";
			}

			sealed class MineItemArgs
			{
				public int? Item, Tile, X, Y, RadiusRaw, MaxRaw;
				public string ItemRaw = "";
				public bool FindOnly, Exact, RadiusGiven, Expand;
				public int Radius, Count, N;

				public MineItemArgs(Req r)
				{
					Item = r.Int("item");
					Tile = r.Int("tile");
					if (Item == null)
					{
						int byName = HttpParams.PayloadItem(r.Payload, "item", out ItemRaw);
						// 宝石俗名:游戏里红玉显示"鲁比"、蓝玉显示"萨菲"(11-22)
						if (byName < 0 && GemTrees.Parse(ItemRaw, null) is { Count: 1 } gem) byName = gem[0].Item;
						if (byName != 0) Item = byName;
					}
					X = r.Int("x");
					Y = r.Int("y");
					FindOnly = r.Is("find_only", true);
					RadiusRaw = r.Int("radius");
					Exact = RadiusRaw is <= 0 && X != null && Y != null;
					Radius = Exact ? 0 : Math.Clamp(RadiusRaw ?? 40, 1, FindOnly ? 1500 : 300);
					Count = Math.Max(0, r.Int("count") ?? 0);
					N = Math.Clamp(r.Int("n") ?? 10, 1, 100);
					RadiusGiven = RadiusRaw != null;
					MaxRaw = r.Int("max_radius");
					Expand = !r.Is("expand", false) && (r.Is("expand", true) || MaxRaw != null || !RadiusGiven);
				}

				public MineTable.MineOpts Options(Req r, int minMax) => new()
				{
					Expand = Expand,
					RadiusGiven = RadiusGiven,
					MaxRadius = Math.Clamp(MaxRaw ?? 1000, minMax, 1500),
					// to_void 不给 = 身上有虚空袋就用
					ToVoid = r.Is("to_void", true) ? true : r.Is("to_void", false) ? false : null,
					Smelt = r.Is("smelt", true),
					// 危险群系默认排除,allow_biomes 放行(11-23,Actions/MineDanger.cs)
					Danger = MineDanger.Ctx.From(MineDanger.PayloadList(r.Payload, "allow_biomes")),
				};
			}

			// 点名不挖的格:skip / exclude 数组。lenient 时还认 {"x":..,"y":..} 和 "x,y" 字符串(11-26 P1-4)
			static List<(int x, int y)> SkipCells(string payload, bool lenient)
			{
				var cells = new List<(int x, int y)>();
				try
				{
					using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
					var root = doc.RootElement;
					foreach (string key in new[] { "skip", "exclude" })
					{
						if (lenient && root.ValueKind != JsonValueKind.Object) continue;
						if (!root.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array) continue;
						foreach (var e in list.EnumerateArray())
						{
							if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() >= 2 && e[0].TryGetInt32(out int ax) && e[1].TryGetInt32(out int ay))
								cells.Add((ax, ay));
							else if (!lenient) continue;
							else if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("x", out var ex) && e.TryGetProperty("y", out var ey) && ex.TryGetInt32(out int ox) && ey.TryGetInt32(out int oy))
								cells.Add((ox, oy));
							else if (e.ValueKind == JsonValueKind.String && e.GetString().Split(',', '，') is { Length: 2 } two
								&& int.TryParse(two[0].Trim(), out int sx) && int.TryParse(two[1].Trim(), out int sy))
								cells.Add((sx, sy));
						}
					}
				}
				catch (JsonException) { }
				return cells;
			}

			static (int, string) MineItemMulti(Req r, MineItemArgs a, List<(int item, int count)> targets, int chests, string targetNote)
			{
				var opts = a.Options(r, Math.Max(1, a.Radius));
				var skip = SkipCells(r.Payload, lenient: false);
				int radius = Math.Max(1, a.Radius);
				if (targets.Count == 0 && chests <= 0)
					return (400, "{\"ok\":false,\"error\":\"bad_params\",\"detail\":\"" + Esc("targets 是空的") + "\"}");
				if (a.FindOnly)
					return Text200(() =>
					{
						var (cx, cy) = CenterOr(a.X, a.Y);
						var each = targets.Select(t => MineTable.Resolve(t.item, null, out var srcs, out string label, out string why)
							? MineTable.FindJson(srcs, label, cx, cy, radius, a.N, opts.Danger)
							: "{\"ok\":false,\"item\":" + t.item + ",\"error\":\"" + Esc(why) + "\"}").ToList();
						string chestNote = chests > 0 ? ",\"chests_note\":\"" + Esc("箱子用 /find_chests 看") + "\"" : "";
						return "{\"ok\":true,\"targets\":[" + string.Join(",", each) + "]" + chestNote + "}";
					}, 8000);

				bool viaMulti = chests > 0;
				var (status, body) = HarvestStart((out string why) =>
				{
					MineMulti.Skip.Clear(); MineMulti.Skip.AddRange(skip);
					Harvest.PendingSkip.Clear(); Harvest.PendingSkip.AddRange(skip);
					return viaMulti
						? MineMulti.Start(targets, chests, a.X, a.Y, radius, opts.MaxRadius, opts, out why)
						: MineTable.StartDigMulti(targets, a.X, a.Y, radius, out why, opts);
				}, 8000);
				if (body != Ok) return (status, body);
				var sb = new StringBuilder("{\"ok\":true");
				if (Harvest.IsRunning) sb.Append(MineTable.LastStartJson);
				sb.Append(",\"targets\":[")
					.Append(string.Join(",", targets.Select(t => "{\"item\":" + t.item + ",\"name\":\"" + Esc(MineTable.ItemName(t.item)) + "\",\"count\":" + t.count + "}")))
					.Append(']');
				sb.Append(",\"chests\":").Append(chests == int.MaxValue ? -1 : chests);
				if (targetNote != null) sb.Append(",\"note\":\"").Append(Esc(targetNote)).Append('"');
				sb.Append(",\"poll\":\"").Append(Esc("/harvest_status(targets 每样进度" + (viaMulti ? ",multi 里看开箱子" : "") + "),结束推一次 task_done(task=harvest)")).Append("\"}");
				return (status, sb.ToString());
			}

			static (int, string) MineItemFind(Req r, MineItemArgs a) => Text200(() =>
			{
				if (!MineTable.Resolve(a.Item, a.Tile, out var srcs, out string label, out string why))
					return "{\"ok\":false,\"error\":\"" + Esc(why) + "\"}";
				var (cx, cy) = CenterOr(a.X, a.Y);
				return MineTable.FindJson(srcs, label, cx, cy, a.Radius, a.N, MineDanger.Ctx.From(MineDanger.PayloadList(r.Payload, "allow_biomes")));
			}, 5000);

			// 按"走得到的最近矿脉"循环挖(11-19);可选 expand/max_radius/to_void/smelt/allow_biomes/skip。
			// 放宽半径时一次扫上百万格,给 8 秒(3 秒会回 game_busy,活却可能已经开工)
			static (int, string) MineItemDig(Req r, MineItemArgs a)
			{
				var opts = a.Options(r, a.Radius);
				var skip = SkipCells(r.Payload, lenient: true);
				var (status, body) = HarvestStart((out string why) =>
				{
					Harvest.PendingSkip.Clear(); Harvest.PendingSkip.AddRange(skip);
					if (skip.Count > 0) DiagLog.Write($"[harvest] 这单点名跳过 {skip.Count} 处:" + string.Join(" ", skip.Select(c => $"({c.x},{c.y})")));
					return MineTable.StartDig(a.Item, a.Tile, a.X, a.Y, a.Radius, a.Count, out why, opts);
				}, 8000);
				// 开工了:带上候选格、群系、危险群系去掉多少(StartDig 在主线程上写的)
				if (body == Ok && MineTable.LastStartJson.Length > 0) body = "{\"ok\":true" + MineTable.LastStartJson + "}";
				return (status, body);
			}

			// ───────── 路由表 ─────────
			internal static readonly Dictionary<string, Func<Req, (int Status, string Body)>> Table = BuildTable();

			static Dictionary<string, Func<Req, (int Status, string Body)>> BuildTable()
			{
				var t = new Dictionary<string, Func<Req, (int Status, string Body)>>
				{
					["/state"] = State,
					["/perception_grid"] = PerceptionGrid,
					["/map_rect"] = MapRectRoute,
					["/find"] = Find,
					["/quit"] = Quit,
					["/dungeon_chests"] = DungeonChestList,
					["/map_search"] = MapSearchRoute,
					["/trace"] = Trace,
					["/events_clear"] = EventsClear,
					["/digtable"] = DigTable,
					["/cursor"] = Cursor,
					["/mine_reach"] = MineReach,
					["/equip"] = Equip,
					["/unequip"] = Unequip,
					["/damage_meter"] = DamageMeterRoute,
					["/debug_loadout"] = DebugLoadout,
					["/accessory_fill"] = AccessoryFillRoute,
					["/open_bags"] = OpenBagsRoute,
					["/rescue_npc"] = RescueNpcRoute,
					["/swap"] = Swap,
					["/fight"] = Fight,
					["/fight_active"] = FightActive,
					["/collect_treasure"] = CollectTreasure,
					["/collect_treasure_status"] = CollectTreasureStatus,
					["/collect_treasure_stop"] = CollectTreasureStop,
					["/loot_all"] = LootAll,
					["/lighting/status"] = _ => (200, AutoLighting.StatusJson()),
					["/lighting/liquid"] = _ => (200, LiquidLighting.StatusJson()),
					["/lighting/candidates"] = _ => (200, AutoLighting.CandidatesJson()),
					["/summon_tp"] = SummonTpRoute,
					["/debug_angler"] = DebugAngler,
					["/debug_item"] = DebugItem,
					["/liquid_light"] = LiquidLight,
					["/lighting"] = Lighting,
					["/torch_here"] = TorchHere,
					["/container_info"] = ContainerInfo,
					["/container_take"] = q => ContainerTransfer(q, ContainerOps.Take, "taken"),
					["/container_put"] = q => ContainerTransfer(q, ContainerOps.Put, "put"),
					["/quick_heal"] = QuickHeal,
					["/control"] = Control,
					["/interact"] = Interact,
					["/place"] = Place,
					["/place_stop"] = PlaceStop,
					["/mine"] = Mine,
					["/mine_status"] = MineStatus,
					["/mine_stop"] = MineStop,
					["/chop"] = Chop,
					["/cactus"] = Cactus,
					["/cactus_status"] = CactusStatus,
					["/cactus_stop"] = CactusStop,
					["/mine_vein"] = MineVein,
					["/mine_tile"] = MineTile,
					["/tiles_dump"] = TilesDump,
					["/mine_lookup"] = MineLookup,
					["/mine_item"] = MineItem,
					["/gem_trees"] = GemTreesRoute,
					["/gem_find"] = GemFind,
					["/dive"] = Dive,
					["/smash_orb"] = SmashOrb,
					["/smash_altar"] = SmashAltar,
				};
				foreach (string p in new[] { "/pumpkin_plant", "/pumpkin_harvest", "/pumpkin_status", "/pumpkin_stop", "/pumpkin_sites", "/pumpkin_debug_grow" })
					t[p] = Pumpkin;
				return t;
			}
		}
	}
}
