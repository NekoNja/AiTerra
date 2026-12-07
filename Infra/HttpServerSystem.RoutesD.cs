using System;
using System.Collections.Generic;
using System.Collections.Specialized;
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
		// 第 4 段路由:物品/地形/兴趣点查询、商店、盖房、平地、天路、按键。认不出的路径回 null,Dispatch 再问别处。
		static (int Status, string Body)? RoutesD(string path, string payload, NameValueCollection query) =>
			SegmentD.Route(path, payload);

		// 每个接口一个处理函数,查表分发。回包是插件和手册认的格式,字段顺序、转义、状态码都别动。
		static class SegmentD
		{
			// ── 分发 ──

			public static (int Status, string Body)? Route(string path, string payload)
			{
				// /build_house 一个路径两套实现:带 "legacy":true 走老的爬柱流程,其余按蓝图盖
				if (path == "/build_house")
					return Flat(payload ?? "").Contains("\"legacy\":true") ? HouseLegacy(payload) : HousePlanned(payload);
				return Handlers.TryGetValue(path, out var handler) ? handler(payload) : null;
			}

			static readonly Dictionary<string, Func<string, (int Status, string Body)>> Handlers = new()
			{
				["/item_info"] = ItemInfo,
				["/find_biome"] = FindBiome,
				["/weapon_rotation"] = WeaponRotationSwitch,
				["/lunar_towers"] = _ => MainOr(() => LunarTowers.StatusJson(Main.LocalPlayer)),
				["/martian_probe"] = _ => MainOr(() => MartianProbe.StatusJson(Main.LocalPlayer)),
				["/weapon_only"] = WeaponOnly,
				["/debug_weapon_info"] = DebugWeaponInfo,
				["/poi"] = p => Ok(Poi.ListJson(BodyStr(p, "kind"), Main.LocalPlayer)),
				["/poi_add"] = PoiAdd,
				["/poi_remove"] = p => Ok(Poi.Remove(BodyStr(p, "name") ?? "") ? OkTrue : "{\"ok\":false,\"error\":\"not_saved\"}"),
				["/poi_get"] = PoiGet,
				["/poi_find"] = PoiFind,
				["/descent_h"] = DescentH,
				["/tile_names"] = TileNames,
				["/find_tiles"] = FindTiles,
				["/probe_cell"] = p => CellQuery(Flat(p), ProbeCellJson),
				["/body_cols"] = BodyCols,
				["/can_stand"] = CanStand,
				["/scan_flat"] = ScanFlat,
				["/path_cost"] = PathCost,
				["/shop_open"] = ShopOpen,
				["/shop_buy"] = ShopBuy,
				["/shop_settle"] = _ => { _shopSettlePending = true; return Ok(ShopQueued); },
				["/shop_close"] = _ => { _shopClosePending = true; return Ok(ShopQueued); },
				["/shop_state"] = ShopState,
				["/shop_list"] = ShopList,
				["/shop_sell"] = ShopSell,
				["/halt"] = HaltNow,
				["/teleport"] = Teleport,
				["/storage_room"] = StorageRoomStart,
				["/storage_room_status"] = _ => Ok(StorageRoom.StatusJson()),
				["/storage_room_stop"] = StorageRoomStop,
				["/build_house_status"] = HouseStatus,
				["/build_house_stop"] = HouseStop,
				["/scan_house"] = ScanHouse,
				["/level_preview"] = LevelPreview,
				["/level_preview_clear"] = _ => { PathVisSystem.ClearSite(); return Ok(OkTrue); },
				["/excavate"] = ExcavateStart,
				["/excavate_status"] = _ => Ok(Excavate.StatusJson()),
				["/excavate_stop"] = _ => { Excavate.Stop(); return Ok(OkTrue); },
				["/sky_road"] = SkyRoadStart,
				["/sky_road_status"] = _ => Ok(SkyRoad.StatusJson()),
				["/sky_road_stop"] = _ => { SkyRoad.Stop(); return Ok(OkTrue); },
				["/room_check"] = p => CellQuery(Flat(p), Predicates.RoomJson),
				["/have"] = Have,
				["/npc_find"] = p => Ok(Predicates.NpcJson(Num(Flat(p), "type", -1))),
				["/measure"] = p => CellQuery(Flat(p), MeasureBlobJson),
				["/keys"] = _ => Ok(KeyPress.KeysJson),
				["/press"] = Press,
			};

			// ── 共用小工具 ──

			const string OkTrue = "{\"ok\":true}";
			const string BadParams = "{\"error\":\"bad_params\"}";
			const string BusyOk = "{\"ok\":false,\"error\":\"game_busy\"}";
			const string ShopQueued = "{\"accepted\":true,\"note\":\"poll /shop_state\"}";

			static (int Status, string Body) Ok(string body) => (200, body);
			static (int Status, string Body) Bad(string body) => (400, body);

			// 很多老接口先把空格全删了再抠数字(所以 "x": -5 也认);有的不删。哪个删哪个不删跟着老口径走。
			// payload 为 null 时这里会抛,老代码也一样
			static string Flat(string payload) => payload.Replace(" ", "");

			static string Capture(string text, string pattern)
			{
				var m = Regex.Match(text, pattern);
				return m.Success ? m.Groups[1].Value : null;
			}

			// 只认裸数字("x":12),不认引号里的数字 —— 和 BodyInt 不同,老接口就是这么约定的
			static string Digits(string text, string key, bool signed = true) =>
				Capture(text, "\"" + key + "\"\\s*:\\s*(" + (signed ? "-?" : "") + "\\d+)");

			static int Num(string text, string key, int fallback, bool signed = true) =>
				Digits(text, key, signed) is string d ? int.Parse(d) : fallback;

			// 在主线程算一段 JSON;排不上队(或者算出 null)就回 game_busy
			static (int Status, string Body) MainOr(Func<string> work)
			{
				OnMain(work, out string body);
				return Ok(body ?? BusyOk);
			}

			// {"x":..,"y":..} 两个都要有,缺一个就 400
			static (int Status, string Body) CellQuery(string flat, Func<int, int, string> answer)
			{
				string sx = Digits(flat, "x"), sy = Digits(flat, "y");
				if (sx == null || sy == null) return Bad(BadParams);
				return Ok(answer(int.Parse(sx), int.Parse(sy)));
			}

			static string Refused(string why) => new JsonObj().Bool("accepted", false).Str("reason", why).Done();

			static int OriginX(Player p) => p != null ? ActExecutor.OriginCx(p) : 0;
			static int OriginY(Player p, int below = 0) => p != null ? ActExecutor.OriginCy(p) + below : 0;

			// 顺序追加字段的 JSON 对象。数字用默认 ToString(和老的字符串拼接同一个口径),字符串过 JsonEsc
			sealed class JsonObj
			{
				readonly StringBuilder _text = new StringBuilder(96);
				bool _started;

				StringBuilder Key(string name)
				{
					_text.Append(_started ? ',' : '{');
					_started = true;
					return _text.Append('"').Append(name).Append("\":");
				}

				public JsonObj Int(string name, long value) { Key(name).Append(value); return this; }
				public JsonObj Bool(string name, bool value) { Key(name).Append(value ? "true" : "false"); return this; }
				public JsonObj Str(string name, string value) { Key(name).Append('"').Append(JsonEsc(value)).Append('"'); return this; }
				public JsonObj Raw(string name, string json) { Key(name).Append(json); return this; }
				public JsonObj Pair(string name, long a, long b) { Key(name).Append('[').Append(a).Append(',').Append(b).Append(']'); return this; }

				public string Done()
				{
					if (!_started) _text.Append('{');
					return _text.Append('}').ToString();
				}
			}

			static string JArr(IEnumerable<string> items) => "[" + string.Join(",", items) + "]";

			// ── /item_info ──
			// {"slot":18} 看背包那一格;{"name"/"item"/"id":...} 先落到物品 id(数字、内部名、显示名、模组物品都认,
			// 和 /loot_go、/shimmer 一个口径),背包里有就报背包那件(带词缀和数量),没有就现造一件报属性。
			// 11-19 克 bug 12:以前只按背包里的显示名精确比,海龟壳不在身上就 found:false;\uXXXX 转义也不认。

			static readonly (string Key, Func<Item, string> Read)[] ItemStats =
			{
				("stack", i => i.stack.ToString()),
				("damage", i => i.damage.ToString()),
				("pick", i => i.pick.ToString()),
				("axe", i => i.axe.ToString()),
				("hammer", i => i.hammer.ToString()),
				("createTile", i => i.createTile.ToString()),
				("createWall", i => i.createWall.ToString()),
				("consumable", i => i.consumable ? "true" : "false"),
				("healLife", i => i.healLife.ToString()),
				("healMana", i => i.healMana.ToString()),
				("useStyle", i => i.useStyle.ToString()),
				("use_time", i => i.useTime.ToString()),
				("use_animation", i => i.useAnimation.ToString()),
				("auto_reuse", i => i.autoReuse ? "true" : "false"),
				("no_melee", i => i.noMelee ? "true" : "false"),
				("shoot", i => i.shoot.ToString()),
				("mana", i => i.mana.ToString()),
			};

			static (int? Slot, string Query) ItemInfoArgs(string payload)
			{
				try
				{
					using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
					var root = doc.RootElement;
					if (root.ValueKind != JsonValueKind.Object) return (null, "");
					int? slot = root.TryGetProperty("slot", out var s) && HttpParams.TryInt(s, out long n) ? (int)n : null;
					// 三个键按 name、item、id 的顺序,第一个给出非空文本的算数
					string query = "";
					foreach (string key in new[] { "name", "item", "id" })
					{
						if (query.Length > 0) break;
						if (root.TryGetProperty(key, out var v)) query = HttpParams.AsText(v) ?? "";
					}
					return (slot, query);
				}
				catch (JsonException)
				{
					// 坏 JSON 退回正则抠,只认 slot 和 name
					string text = payload ?? "";
					string slotText = Capture(text, "\"slot\"\\s*:\\s*(\\d+)");
					int? slot = slotText != null ? int.Parse(slotText) : null;
					return (slot, Capture(text, "\"name\"\\s*:\\s*\"([^\"]+)\"") ?? "");
				}
			}

			// 主线程上找物品,结果留在字段里给 HTTP 线程拼回包
			sealed class ItemLookup
			{
				public Item Item;
				public bool Held;
				public int Have;
				public string Err = "";

				bool Fail(string why) { Err = why; return false; }

				static int CountOf(Item[] bag, int type)
				{
					int total = 0;
					foreach (var c in bag)
						if (c != null && !c.IsAir && c.type == type) total += c.stack;
					return total;
				}

				public bool Run(int? slot, string query)
				{
					var me = Main.LocalPlayer;
					if (me == null) return Fail("no_player");
					var bag = me.inventory;
					if (slot is int at)
					{
						Item = at >= 0 && at < bag.Length ? bag[at] : null;
						Held = Item != null && !Item.IsAir;
						if (Held) Have = CountOf(bag, Item.type);
						return true;
					}
					if (query.Trim().Length == 0) return Fail("bad_params");
					int type = ResolveItemName(query);
					if (type <= 0)
					{
						// 名字解析不出来时,最后按背包里的显示名(不分大小写)再认一次
						string lower = query.Trim().ToLowerInvariant();
						var same = bag.FirstOrDefault(c => c != null && !c.IsAir && (c.Name ?? "").ToLowerInvariant() == lower);
						type = same?.type ?? 0;
					}
					if (type <= 0) return Fail("unknown_item");
					Item = bag.FirstOrDefault(c => c != null && !c.IsAir && c.type == type);
					Have = CountOf(bag, type);
					Held = Item != null;
					if (!Held)
					{
						Item = new Item();
						Item.SetDefaults(type);
					}
					return true;
				}
			}

			static string InternalName(Item it) =>
				it.ModItem != null ? it.ModItem.FullName
				: ItemID.Search.TryGetName(it.type, out string n) ? n : "";

			static (int Status, string Body) ItemInfo(string payload)
			{
				var (slot, query) = ItemInfoArgs(payload);
				var look = new ItemLookup();
				if (!OnMain(() => look.Run(slot, query), out bool ran, timeoutMs: 2500))
					return (503, "{\"found\":false,\"error\":\"game_busy\"}");

				var it = look.Item;
				if (!ran || it == null || it.IsAir)
				{
					var miss = new JsonObj().Bool("found", false);
					if (look.Err.Length > 0) miss.Str("error", look.Err);
					miss.Str("query", query);
					bool badArgs = look.Err == "bad_params";
					if (badArgs) miss.Str("usage", "POST /item_info {\"name\":\"海龟壳\"} 或 {\"item\":1328} 或 {\"slot\":18}");
					if (look.Err == "unknown_item") miss.Raw("candidates", ItemFuzzy.CandidatesJson(query));   // 12-04 #45:认不出给候选
					return (badArgs ? 400 : 200, miss.Done());
				}

				var o = new JsonObj().Bool("found", true).Str("name", it.Name ?? "").Int("type", it.type)
					.Str("internal", InternalName(it)).Bool("in_inventory", look.Held).Int("have", look.Have);
				foreach (var (key, read) in ItemStats) o.Raw(key, read(it));
				return Ok(o.Str("tooltip", ItemTooltipText(it)).Done());
			}

			// ── /find_biome ──
			// 找生态是查询不是探索:整张图都能读。要的是【地表入口】—— 标志块头顶露天、离人横向最近的那块,
			// 这样寻路是走过去不是往下打洞(取质心会落到洞穴层)。

			static bool OpenAbove(int x, int y)
			{
				for (int up = y - 1; up >= Math.Max(0, y - 5); up--)
				{
					var a = Main.tile[x, up];
					if (a.HasTile && Main.tileSolid[a.TileType]) return false;
				}
				return true;
			}

			static (int Count, int X, int Y) SurfaceEntrance(HashSet<ushort> sig)
			{
				var me = Main.LocalPlayer;
				int home = me != null ? (int)(me.Center.X / 16f) : Main.maxTilesX / 2;
				int rows = Math.Min((int)Main.worldSurface, Main.maxTilesY);
				double islandLine = Main.worldSurface * 0.65;
				int count = 0, bestX = -1, bestY = -1, bestGap = int.MaxValue;
				// 隔一格抽样;同样近时先扫到的(列小、行小)赢
				for (int x = 0; x < Main.maxTilesX; x += 2)
				{
					int gap = Math.Abs(x - home);
					for (int y = 0; y < rows; y += 2)
					{
						var t = Main.tile[x, y];
						if (!t.HasTile || !sig.Contains(t.TileType)) continue;
						count++;   // count 报的是抽样到的标志块总数,不管露不露天
						if (gap >= bestGap || !OpenAbove(x, y)) continue;
						// 11-22 大师档:/find_biome snow 挑中了离家近的雪原空岛,真雪原在 1000 格外。
						// 地表线以上很高、底下整段悬空的是浮空岛,不算
						if (y < islandLine && FloatingIsland(x, y)) continue;
						bestGap = gap; bestX = x; bestY = y;
					}
				}
				return (count, bestX, bestY);
			}

			static (int Status, string Body) FindBiome(string payload)
			{
				string biome = Capture(payload, "\"name\"\\s*:\\s*\"([a-zA-Z_]+)\"")?.ToLowerInvariant() ?? "";
				var sig = BiomeSig(biome);
				if (sig == null) return Bad(new JsonObj().Str("error", "unknown_biome").Str("name", biome).Done());
				var (count, x, y) = SurfaceEntrance(new HashSet<ushort>(sig));
				// 报标志块上方那格:站在它上面
				return Ok(x < 0 ? new JsonObj().Bool("found", false).Int("count", count).Done()
					: new JsonObj().Bool("found", true).Int("x", x).Int("y", y - 1).Int("count", count).Done());
			}

			// ── 武器 ──

			static (int Status, string Body) WeaponRotationSwitch(string payload)
			{
				// 穿插武器开关,默认开;只有带 "on" 时才改,GET 只看
				string flat = Flat(payload ?? "");
				if (flat.Contains("\"on\":")) WeaponRotation.Enabled = flat.Contains("\"on\":true");
				return Ok(new JsonObj().Bool("ok", true).Bool("on", WeaponRotation.Enabled).Done());
			}

			// 文本形式的 item:没给 → -1(不改);空串 → 0(恢复轮换);数字或名字 → id(认不出算 0)
			static int WeaponFromText(string text) => text switch
			{
				null => -1,
				"" => 0,
				_ when int.TryParse(text, out int n) => n,
				_ => Math.Max(0, ResolveItemName(text)),
			};

			// 12-04 #40:跟鼠标飞的武器(魔法导弹、烈焰火鞭、彩虹魔杖这类,弹幕 aiStyle 9)自动战斗瞄不准。
			// GuidedShot.IsGuided 受 /combat_tune guided 开关影响,关了时按同一条件自己再判一次
			static bool MouseSteered(int type)
			{
				if (!ContentSamples.ItemsByType.TryGetValue(type, out var sample)) return false;
				if (GuidedShot.IsGuided(sample)) return true;
				return sample.channel && sample.shoot > 0
					&& ContentSamples.ProjectilesByType.TryGetValue(sample.shoot, out var proj) && proj.aiStyle == 9;
			}

			static (int Status, string Body) WeaponOnly(string payload)
			{
				// 11-11:只用一种武器。{"item":0} 或 {"item":""} 恢复轮换,{} 只看;不存档
				int wanted = BodyInt(payload, "item") ?? WeaponFromText(BodyStr(payload, "item"));
				if (wanted >= 0 && (payload ?? "").Contains("\"item\"")) WeaponRotation.OnlyItem = wanted;
				int only = WeaponRotation.OnlyItem;
				var o = new JsonObj().Bool("ok", true).Int("item", only).Str("name", only > 0 ? Lang.GetItemNameValue(only) : "");
				if (only > 0 && MouseSteered(only))
					o.Bool("guided", true).Str("warning", "这类武器要跟鼠标引导,自动战斗打不准,必要时会临时换武器");
				return Ok(o.Done());
			}

			static (int Status, string Body) DebugWeaponInfo(string payload)
			{
				// 测试用(11-18):{"items":[675,"泰拉刃"]} 列原版字段和自动战斗的归类,只读
				string inner = Regex.Match(payload ?? "", "\\[(.*)\\]", RegexOptions.Singleline) is { Success: true } m ? m.Groups[1].Value : "";
				var ids = inner.Split(',')
					.Select(piece => piece.Trim().Trim('"').Trim())
					.Where(s => s.Length > 0)
					.Select(s => int.TryParse(s, out int n) ? n : ResolveItemName(s))
					.Where(id => id > 0)
					.ToList();
				return Ok(OnMain(() => WeaponRotation.InfoJson(Main.LocalPlayer, ids), out string body) ? body : BusyOk);
			}

			// ── 兴趣点 ──

			static (int Status, string Body) PoiAdd(string payload)
			{
				// 不给坐标就记脚下那格;同名是改
				string name = BodyStr(payload, "name");
				var me = Main.LocalPlayer;
				if (string.IsNullOrEmpty(name)) return Ok("{\"ok\":false,\"error\":\"no_name\"}");
				int x = BodyInt(payload, "x") ?? (int)(me.position.X / 16f);
				int y = BodyInt(payload, "y") ?? Nav.Game.NavSnapshot.FeetRowOf(me);
				bool replaced = Poi.Add(name, BodyStr(payload, "kind"), x, y, BodyStr(payload, "note"));
				return Ok(new JsonObj().Bool("ok", true).Int("x", x).Int("y", y).Bool("replaced", replaced).Done());
			}

			static (int Status, string Body) PoiGet(string payload)
			{
				// 多个匹配取最近的,matched 是一共几个
				var me = Main.LocalPlayer;
				var hit = Poi.Resolve(BodyStr(payload, "name") ?? "", me, out int matched);
				if (hit == null) return Ok("{\"found\":false}");
				return Ok(new JsonObj().Bool("found", true).Int("matched", matched).Raw("point", Poi.Json(hit, me)).Done());
			}

			// 地形名交给 /find_biome(走完整的 Dispatch);方块按真实路程挑最快到的一处
			static string PoiLocate(string what, Player me)
			{
				string lower = what.ToLowerInvariant();
				if (Poi.BiomeNames.TryGetValue(lower, out string biome))
					return Dispatch("/find_biome", "{\"name\":\"" + biome + "\"}").Body;
				string tileName = Poi.TileNames.TryGetValue(lower, out string alias) ? alias : what;
				if (!TileID.Search.TryGetId(tileName, out int type))
					return new JsonObj().Bool("found", false).Str("error", "unknown_name").Str("what", what).Done();
				var hit = Poi.FindTile(type, me);
				if (hit == null) return "{\"found\":false,\"error\":\"none_in_world\"}";
				// 11-25 克 11:从地狱挑的最快一处,回城后没重挑,一路挖珍珠石。写明是按哪个起点挑的;要挖得多也说一声
				string note = "按现在站的位置挑的最快一处;回城、传送、坐晶塔以后起点变了,要再发一次 /poi_find 重挑";
				if (hit.Dig > 40) note += $"。这一处路上要挖约 {hit.Dig} 格,挖得慢,可以先走地表去附近再找";
				var o = new JsonObj().Bool("found", true).Int("x", hit.X).Int("y", hit.Y).Pair("tile", hit.TileX, hit.TileY)
					.Bool("routed", hit.Routed).Int("dig", hit.Dig).Int("walk", hit.Walk).Int("compared", hit.Compared);
				if (me != null) o.Pair("from", ActExecutor.OriginCx(me), ActExecutor.OriginCy(me));
				else o.Raw("from", "[0,0]");
				return o.Str("note", note).Done();
			}

			static (int Status, string Body) PoiFind(string payload)
			{
				string what = BodyStr(payload, "what") ?? "";
				string body = PoiLocate(what, Main.LocalPlayer);
				// 给了 name 且找到了,就顺手录成兴趣点;坐标从回包里读回来
				string saveAs = BodyStr(payload, "name");
				if (!string.IsNullOrEmpty(saveAs) && body.Contains("\"found\":true"))
					Poi.Add(saveAs, BodyStr(payload, "kind") ?? what, BodyInt(body, "x").Value, BodyInt(body, "y").Value, BodyStr(payload, "note"));
				return Ok(body);
			}

			// ── 地形查询 ──

			static (int Status, string Body) DescentH(string payload)
			{
				// 上次 /descent_route 那张地狱带场在这一格的 H;-1 = 不在场里。"走过头了没"看场不看脚本位置
				var field = _descentField;
				string sx = Digits(payload, "x"), sy = Digits(payload, "y");
				if (field == null || sx == null || sy == null) return Bad("{\"error\":\"no_descent_route\"}");
				var cell = (int.Parse(sx), int.Parse(sy));
				return Ok(new JsonObj().Int("h", field.TryGetValue(cell, out int h) ? h : -1).Done());
			}

			static (int Status, string Body) TileNames(string payload)
			{
				// {"q":"heart"} → 名字里含这个子串的原版 TileID 名;不给 q 列全部。先认准名字再 /find_tiles
				string q = Capture(payload, "\"q\"\\s*:\\s*\"([^\"]*)\"")?.Trim().ToLowerInvariant() ?? "";
				var names = Enumerable.Range(0, TileID.Count)
					.Select(id => TileID.Search.TryGetName(id, out string n) ? n : null)
					.Where(n => n != null && (q.Length == 0 || n.ToLowerInvariant().Contains(q)))
					.Select(n => "\"" + JsonEsc(n) + "\"");
				return Ok(new JsonObj().Raw("names", JArr(names)).Done());
			}

			// 以 (cx,cy) 为心、半径 r 的方框一圈,按列从左到右、列内从上到下,地图外的格子不报
			static void Ring(int cx, int cy, int r, Action<int, int> visit)
			{
				int top = cy - r, bottom = cy + r;
				int xFrom = Math.Max(0, cx - r), xTo = Math.Min(Main.maxTilesX - 1, cx + r);
				for (int x = xFrom; x <= xTo; x++)
				{
					if (x == cx - r || x == cx + r)
					{
						int yTo = Math.Min(Main.maxTilesY - 1, bottom);
						for (int y = Math.Max(0, top); y <= yTo; y++) visit(x, y);
						continue;
					}
					if (top >= 0 && top < Main.maxTilesY) visit(x, top);
					if (bottom >= 0 && bottom < Main.maxTilesY) visit(x, bottom);
				}
			}

			static (int Status, string Body) FindTiles(string payload)
			{
				// {"name":"Iron","n":5,"max_dist":300} → 离人最近的几格这种方块(原版 TileID 名),按曼哈顿距离排
				string asked = Capture(payload, "\"name\"\\s*:\\s*\"([A-Za-z0-9_]+)\"");
				int limit = Num(payload, "n", 5, signed: false);
				int radius = Num(payload, "max_dist", 300, signed: false);
				var me = Main.LocalPlayer;
				// 11-05:丛林孢子和丛林草是同一种方块,只差样式(孢子 frameX=144)。frame_x 只要那一种样式
				int frame = Num(payload, "frame_x", -1, signed: false);
				string tileName = asked ?? "";
				if (tileName is "JungleSpores" or "JungleSpore") { tileName = "JunglePlants"; frame = 144; }

				if (asked == null || me == null)
					return Bad(new JsonObj().Str("error", "bad_params").Str("usage", "POST /find_tiles {\"name\":\"Iron\",\"n\":5,\"max_dist\":300}").Done());
				if (!TileID.Search.TryGetId(tileName, out int type))
					return Bad(new JsonObj().Str("error", "unknown_tile_name").Str("name", asked).Done());

				int cx = (int)(me.Center.X / 16f), cy = (int)(me.Center.Y / 16f);
				bool chests = type == TileID.Containers || type == TileID.Containers2;
				var hits = new List<(int X, int Y, int Dist, string Kind)>();
				void Consider(int x, int y)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || t.TileType != type) return;
					if (frame >= 0 && t.TileFrameX != frame) return;
					if (InHive(x, y)) return;   // 蜂巢里的不要,进去出不来
					string kind = null;
					if (chests)
					{
						// 箱子 2x2 只认左上角那格;锁着的、Containers 第 16 种样式不要;顺手用样式报箱子种类
						if (t.TileFrameX % 36 != 0 || t.TileFrameY % 36 != 0) return;
						if (Chest.IsLocked(x, y)) return;
						int style = t.TileFrameX / 36;
						if (type == TileID.Containers && style == 16) return;
						kind = ChestKindName(type, style);
					}
					hits.Add((x, y, Math.Abs(x - cx) + Math.Abs(y - cy), kind));
				}

				// 9.9(11-05):一圈圈方框是切比雪夫距离,报的是曼哈顿,凑够 n 个就停会漏更近的。
				// 凑够以后接着扫,直到圈半径超过第 n 近的距离。每圈开头排一次序(次数要和老做法一致,排序不稳定)
				Comparison<(int X, int Y, int Dist, string Kind)> nearer = (a, b) => a.Dist.CompareTo(b.Dist);
				int lastRing = Math.Max(Math.Max(cx, Main.maxTilesX - 1 - cx), Math.Max(cy, Main.maxTilesY - 1 - cy));
				for (int r = 0; r <= radius; r++)
				{
					if (hits.Count >= limit)
					{
						hits.Sort(nearer);
						if (r > hits[limit - 1].Dist) break;
					}
					else if (r > lastRing) break;   // 圈已整个出了地图,还没凑够也不会再多了
					Ring(cx, cy, r, Consider);
				}
				hits.Sort(nearer);
				if (hits.Count > limit) hits.RemoveRange(limit, hits.Count - limit);

				var list = hits.Select(h =>
				{
					var one = new JsonObj().Int("x", h.X).Int("y", h.Y).Int("dist", h.Dist);
					return (h.Kind != null ? one.Str("kind", h.Kind) : one).Done();
				});
				var o = new JsonObj().Raw("tiles", JArr(list));
				if (hits.Count == 0)
				{
					// 名字有效才走到这儿。报出扫过的半径和地图尺寸,分清"半径内没有"和"这世界没有"
					bool wholeMap = radius >= Main.maxTilesX && radius >= Main.maxTilesY;
					o.Bool("empty", true).Bool("name_valid", true).Int("searched_radius", radius)
						.Pair("world", Main.maxTilesX, Main.maxTilesY)
						.Str("note", wholeMap ? "名字有效,全图扫完一个没有,这世界就是没有这种 tile,别再换距离重扫"
							: "名字有效,但只扫了半径 " + radius + " 格。要确认全世界有没有,把 max_dist 开到比地图还大");
				}
				return Ok(o.Done());
			}

			static (int Status, string Body) BodyCols(string payload)
			{
				// 人此刻压住哪几列(20px 宽,看亚像素位置跨 2 或 3 列)。列号统一从这里读,别各处自己 floor
				var me = Main.LocalPlayer;
				if (me == null || !me.active) return Bad("{\"error\":\"no_player\"}");
				var (left, right) = Predicates.BodyCols(me);
				int feet = (int)((me.position.Y + me.height) / 16f);
				var cols = new List<string>();
				for (int c = left; c <= right; c++)
					cols.Add(new JsonObj().Int("x", c).Bool("support", Predicates.IsGround(c, feet)).Done());
				return Ok(new JsonObj().Int("left", left).Int("right", right).Int("span", right - left + 1).Int("feet_row", feet)
					.Int("center_col", Predicates.PillarCol(me)).Raw("px", me.position.X.ToString("0.##"))
					.Raw("cols", JArr(cols)).Done());
			}

			// 一格的全部几何判断,站不住时说明缺什么(没地面/头顶不够/岩浆)
			static (int Status, string Body) CanStand(string payload)
			{
				string flat = Flat(payload);
				return CellQuery(flat, (x, y) => Predicates.CellJson(x, y,
					Num(flat, "width_cap", 32, signed: false), Num(flat, "head_cap", 16, signed: false)));
			}

			static (int Status, string Body) ScanFlat(string payload)
			{
				// 找施工地:最近一处 w 列能站、头顶 h 行空、hazard_r 内没危险。替代写死的建造坐标
				string flat = Flat(payload);
				var me = Main.LocalPlayer;
				int fx = Num(flat, "from_x", OriginX(me)), fy = Num(flat, "from_y", OriginY(me));
				int w = Num(flat, "w", 14), h = Num(flat, "h", 12), hazard = Num(flat, "hazard_r", 0), range = Num(flat, "range", 200);
				bool found = Predicates.ScanFlat(fx, fy, w, h, hazard, range, out int ax, out int ay, out int scanned);
				var o = new JsonObj().Bool("found", found).Pair("from", fx, fy)
					.Raw("want", new JsonObj().Int("w", w).Int("h", h).Int("hazard_r", hazard).Done());
				if (found) o.Pair("at", ax, ay).Pair("span", ax, ax + w - 1);
				return Ok(o.Int("scanned", scanned).Done());
			}

			static (int Status, string Body) PathCost(string payload)
			{
				// 走到 (x,y) 真实要挖几格、走几格。直线 25 格的东西可能隔着山要绕几百格
				string flat = Flat(payload);
				string sx = Digits(flat, "x"), sy = Digits(flat, "y");
				var me = Main.LocalPlayer;
				if (sx == null || sy == null || me == null) return Bad("{\"ok\":false,\"reason\":\"bad_request\"}");
				if (!TravelField.CostTo(me, int.Parse(sx), int.Parse(sy), out int dig, out int walk))
					return Ok("{\"ok\":false,\"reason\":\"unreachable\"}");
				return Ok(new JsonObj().Bool("ok", true).Int("dig", dig).Int("walk", walk).Done());
			}

			// ── 商店 ──
			// 开店/买/安置/关店只在这里记一笔,真正动玩家状态的在主线程 Tick 里做,结果看 /shop_state

			static (int Status, string Body) ShopOpen(string payload)
			{
				// who 是 Main.npc 的下标,不是 NPC type
				string who = Digits(Flat(payload), "who");
				if (who == null)
					return Bad(new JsonObj().Str("error", "bad_params").Str("usage", "POST /shop_open {\"who\":N}").Done());
				_shopOpenWho = int.Parse(who);
				return Ok(ShopQueued);
			}

			static (int Status, string Body) ShopBuy(string payload)
			{
				// {"item":ItemID,"amount":N},价格、折扣、背包满都按原版点击走(BotShop)
				string flat = Flat(payload);
				string item = Digits(flat, "item");
				if (item == null)
					return Bad(new JsonObj().Str("error", "bad_params").Str("usage", "POST /shop_buy {\"item\":ItemID,\"amount\":N}").Done());
				_shopBuyItem = int.Parse(item);
				_shopBuyCount = Num(flat, "amount", 1, signed: false);
				ShopLast = "pending";
				_shopBuyPending = true;   // 最后置位:主线程看到它时前面几项都已写好
				return Ok(ShopQueued);
			}

			// 原版标价(买入价);取不到就当 0
			static long BuyPrice(Player me, Item offer)
			{
				try
				{
					me.GetItemExpectedPrice(offer, out _, out long buy);
					return buy;
				}
				catch { return 0; }
			}

			static (int Status, string Body) ShopState(string payload)
			{
				// 当前商店的货和状态(/shop_list 是背包卖价,两回事)
				var me = Main.LocalPlayer;
				bool open = me != null && Main.npcShop > 0 && me.talkNPC >= 0;
				var o = new JsonObj().Str("state", ShopLast).Bool("open", open)
					.Int("npc", me != null ? me.talkNPC : -1).Int("money", me != null ? Shop.Money(me) : 0);
				var goods = new List<string>();
				if (open)
				{
					var stock = Main.instance.shop[Main.npcShop].item;
					for (int i = 0; i < stock.Length; i++)
					{
						var offer = stock[i];
						if (offer == null || offer.IsAir) continue;
						long price = BuyPrice(me, offer);
						goods.Add(new JsonObj().Int("slot", i).Int("type", offer.type).Str("name", offer.Name ?? "")
							.Int("stack", offer.stack).Int("price", price).Str("price_text", Shop.Coins(price))
							.Bool("buy_once", offer.buyOnce).Done());
					}
				}
				return Ok(o.Raw("items", JArr(goods)).Done());
			}

			static (int Status, string Body) ShopList(string payload)
			{
				// 背包每格能卖多少(卖价=原价/5,不是 item.value)和身上的钱;卖不掉的不列
				var me = Main.LocalPlayer;
				long cash = me != null ? Shop.Money(me) : 0;
				var o = new JsonObj().Bool("open", me != null && me.talkNPC >= 0).Int("money", cash)
					.Str("money_text", me != null ? Shop.Coins(cash) : "");
				var rows = new List<string>();
				if (me != null)
				{
					var bag = me.inventory;
					for (int i = 0; i < bag.Length; i++)
					{
						var it = bag[i];
						if (it == null || it.IsAir) continue;
						long unit = Shop.SellUnit(me, it);
						if (unit <= 0) continue;
						long total = unit * it.stack;
						rows.Add(new JsonObj().Int("slot", i).Str("name", it.Name).Int("type", it.type).Int("stack", it.stack)
							.Int("unit", unit).Int("total", total).Str("text", Shop.Coins(total)).Done());
					}
				}
				return Ok(o.Raw("items", JArr(rows)).Done());
			}

			static (int Status, string Body) ShopSell(string payload)
			{
				// {"slot":N} 整格卖。原版 SellItem 塞不下钱会整包回滚,不会东西没了钱也没拿到
				string slot = Digits(Flat(payload), "slot", signed: false);
				var me = Main.LocalPlayer;
				if (slot == null) return Ok("{\"ok\":false,\"reason\":\"need_slot\"}");
				if (me == null) return Ok("{\"ok\":false,\"reason\":\"no_player\"}");
				long before = Shop.Money(me);
				bool sold = Shop.Sell(me, int.Parse(slot), out string why);
				long after = Shop.Money(me);
				if (!sold) return Ok(new JsonObj().Bool("ok", false).Str("reason", why).Done());
				return Ok(new JsonObj().Bool("ok", true).Int("gained", after - before).Int("money", after)
					.Str("money_text", Shop.Coins(after)).Done());
			}

			// ── 控制 ──

			static (int Status, string Body) HaltNow(string payload)
			{
				// 急停要停几十个原语、动控制权锁,只置位交给主线程。急停会切 Manual,自动战斗跟着停;
				// 11-04 停完以为还在自动打差点被打死,所以回包写明怎么恢复
				_haltPending = true;
				return Ok(new JsonObj().Bool("ok", true).Bool("manual", true).Bool("combat_paused", true)
					.Str("note", "自动战斗和走位已暂停,恢复用 POST /combat {\"on\":true}").Done());
			}

			static (int Status, string Body) Teleport(string payload)
			{
				// 只为跳过前面环节单独测后面用。入队,主线程放人
				string flat = Flat(payload);
				string sx = Digits(flat, "x"), sy = Digits(flat, "y");
				if (sx == null || sy == null) return Ok("{\"ok\":false,\"reason\":\"need x and y\"}");
				int x = int.Parse(sx), y = int.Parse(sy);
				bool inside = x > 0 && y > 0 && Main.maxTilesX - x > 1 && Main.maxTilesY - y > 1;
				if (!inside) return Ok("{\"ok\":false,\"reason\":\"out of world\"}");
				_tpQueue.Enqueue((x, y));
				return Ok(new JsonObj().Bool("ok", true).Int("x", x).Int("y", y).Done());
			}

			static (int Status, string Body) Press(string payload)
			{
				// {"key":"Jump","mode":"tap|hold|double","frames":20}
				string key = Capture(payload, "\"key\"\\s*:\\s*\"([^\"]+)\"");
				string mode = Capture(payload, "\"mode\"\\s*:\\s*\"(\\w+)\"") ?? "tap";
				if (key == null) return Bad(BadParams);
				switch (mode)
				{
					case "hold": KeyPress.Hold(key, Num(payload, "frames", 20, signed: false)); break;
					case "double": KeyPress.DoubleTap(key); break;
					default: KeyPress.Tap(key); break;
				}
				return Ok("{\"accepted\":true}");
			}

			// ── 储物间 ──

			static (int Status, string Body) StorageRoomStart(string payload)
			{
				// 和 /build_house 一样只启动编排,地形和背包操作留给主线程 Tick
				try
				{
					using var doc = JsonDocument.Parse(payload);
					var root = doc.RootElement;
					if (root.ValueKind != JsonValueKind.Object) throw new JsonException("need object");
					int Arg(string key, int fallback)
					{
						if (!root.TryGetProperty(key, out var v)) return fallback;
						return v.TryGetInt32(out int n) ? n : throw new JsonException("need integer " + key);
					}
					var me = Main.LocalPlayer;
					// 一个坐标都不给时,有没盖完的蓝图就接着盖
					bool placed = root.TryGetProperty("x", out _) || root.TryGetProperty("y", out _);
					var resume = placed ? null : Blueprints.Find(Blueprints.Storage, null, null);
					int x = Arg("x", resume?.X ?? OriginX(me));
					int y = Arg("y", resume?.Y ?? OriginY(me, 1));
					int w = Arg("w", resume?.Size ?? StorageRoom.DefaultWidth);
					int chests = Math.Clamp(Arg("chest_count", resume?.Count ?? StorageRoom.MaxChests), 0, StorageRoom.MaxChests);
					if (!StorageRoom.Start(x, y, w, chests, out string why)) return Ok(Refused(why));
					return Ok(new JsonObj().Bool("accepted", true).Pair("corner", x, y).Int("w", w).Int("chest_count", chests)
						.Str("note", "poll /storage_room_status").Done());
				}
				catch (Exception e) when (e is JsonException or InvalidOperationException)
				{
					return Bad("{\"accepted\":false,\"reason\":\"invalid_storage_room_json\"}");
				}
			}

			static (int Status, string Body) StorageRoomStop(string payload)
			{
				// forget 连没盖完的蓝图一起放弃,寻路也不再绕着它
				if ((payload ?? "").Contains("forget")) StorageRoom.Forget();
				else StorageRoom.Stop();
				return Ok(OkTrue);
			}

			// ── 盖房 ──

			static (int Status, string Body) HousePlanned(string payload)
			{
				// 按蓝图盖,进度看 /build_house_status;不给坐标时有没盖完的就接着盖
				int? x = BodyInt(payload, "x"), y = BodyInt(payload, "y");
				int rooms = BodyInt(payload, "rooms") ?? 1;
				int dir = BodyInt(payload, "dir") ?? 1;
				int seconds = BodyInt(payload, "seconds") ?? 270;
				string why = "";
				bool Begin()
				{
					// 开工先停采集:11-08 砍树还在跑,打地板时把人带到 60 格外,地板补不上
					Harvest.Stop("盖房开工");
					return HousePlan.Start(x, y, rooms, dir, seconds, out why);
				}
				if (!OnMain(Begin, out bool started)) return Ok(Refused("game_busy"));
				if (started) return Ok("{\"accepted\":true,\"note\":\"poll /build_house_status\"}");
				// 联机时被拒是因为缺料,就自动向队友要(Infra/Supply.cs)
				string asked = why.StartsWith("缺") && OnMain(() => Supply.AskText(why, "盖房缺料"), out string reply) ? reply : "";
				var o = new JsonObj().Bool("accepted", false).Str("reason", why);
				if (asked.Length > 0) o.Str("asked_teammates", asked);
				return Ok(o.Done());
			}

			static (int Status, string Body) HouseLegacy(string payload)
			{
				// 老流程:rooms=4 是地表那座 21 宽的,rooms=1 是肉山桥起点那间;编排全在 HouseBuilder
				string flat = Flat(payload);
				var me = Main.LocalPlayer;
				int rooms = Num(flat, "rooms", 4), dir = Num(flat, "dir", 1);
				int x = Num(flat, "x", OriginX(me)), y = Num(flat, "y", OriginY(me, 1));
				if (!HouseBuilder.Start(rooms, dir, x, y, out string why)) return Ok(Refused(why));
				return Ok(new JsonObj().Bool("accepted", true).Int("rooms", rooms).Pair("corner", x, y)
					.Str("note", "poll /build_house_status").Done());
			}

			static (int Status, string Body) HouseStatus(string payload)
			{
				if (!HousePlan.Used) return Ok(HouseBuilder.StatusJson());
				OnMain(HousePlan.StatusJson, out string body);
				return Ok(body ?? "{\"outcome\":\"running\",\"done\":false}");
			}

			static (int Status, string Body) HouseStop(string payload)
			{
				// 两套都停;forget 连没盖完的蓝图一起放弃
				bool forget = (payload ?? "").Contains("forget");
				OnMain(() =>
				{
					if (forget) HousePlan.Forget();
					else HousePlan.Stop();
					return true;
				}, out bool _);
				HouseBuilder.Stop();
				return Ok(OkTrue);
			}

			static (int Status, string Body) ScanHouse(string payload)
			{
				// 房子就是 w×h 的矩形,(x,y) 是左下角,只要求里面全空;悬空也行,施工时垫平台
				string flat = Flat(payload);
				var me = Main.LocalPlayer;
				int fx = Num(flat, "from_x", OriginX(me)), fy = Num(flat, "from_y", OriginY(me));
				int w = Num(flat, "w", 21), h = Num(flat, "h", 10), range = Num(flat, "range", 200);
				bool found = Predicates.ScanHouse(fx, fy, w, h, range, out int left, out int bottom, out int scanned);
				var o = new JsonObj().Bool("found", found).Pair("from", fx, fy)
					.Raw("want", new JsonObj().Int("w", w).Int("h", h).Done());
				// at 是左下角;顺带给出 top/right 两条边(都含自己那格),省得调用方算错
				if (found) o.Pair("at", left, bottom).Int("top", bottom - h + 1).Int("right", left + w - 1);
				string body = o.Int("scanned", scanned).Done();
				// 画出来:找到了画选中的框,没找到画出发点的框,一眼看出被什么挡了
				if (found) Predicates.VisualizeBox(left, bottom, w, h, $"house {w}x{h}");
				else Predicates.VisualizeBox(fx, fy, w, h, "NO SITE (from here)");
				return Ok(body);
			}

			// ── 平地 / 挖平 ──
			// 两个接口参数一样:{"x0","x1"} 或 {"radius":75}(以人为中心),cy=扫描中心行(默认脚下地面),
			// up/down 往上下扫几行(默认 40),pct 目标层分位(默认 70),base_y 直接指定目标层,protect:true 保护人造方块所在列

			readonly record struct LevelArea(int X0, int X1, int Cy, int Up, int Down, int Pct, int BaseY);

			static LevelArea AreaOf(string flat, Player me)
			{
				int mid = ActExecutor.OriginCx(me), half = Num(flat, "radius", 75);
				return new LevelArea(Num(flat, "x0", mid - half), Num(flat, "x1", mid + half),
					Num(flat, "cy", ActExecutor.OriginCy(me) + 1), Num(flat, "up", 40), Num(flat, "down", 40),
					Num(flat, "pct", 70), Num(flat, "base_y", -1));
			}

			static (int Status, string Body) LevelPreview(string payload)
			{
				// 只算计划、画彩色预览,不挖。cells:true 列出格子
				string flat = Flat(payload);
				var me = Main.LocalPlayer;
				if (me == null || !me.active) return Ok("{\"ok\":false,\"why\":\"no_player\"}");
				var a = AreaOf(flat, me);
				int pickSlot = ClearWay.PickSlot(me);
				int pickPower = pickSlot >= 0 ? me.inventory[pickSlot].pick : 0;
				var plan = LevelPlan.Compute(a.X0, a.X1, a.Cy, a.Up, a.Down, a.Pct, pickPower, a.BaseY, flat.Contains("\"protect\":true"));
				LevelPlan.Draw(plan, Num(flat, "ttl", 36000));
				DiagLog.Write("[level] " + LevelPlan.Label(plan));
				return Ok(LevelPlan.Json(plan, flat.Contains("\"cells\":true")));
			}

			static (int Status, string Body) ExcavateStart(string payload)
			{
				// 照同一份计划从左往右:砍树 → 挖到目标层 → 填坑;trees/dig/fill:false 关掉某一段
				string flat = Flat(payload);
				var me = Main.LocalPlayer;
				if (me == null || !me.active) return Ok("{\"accepted\":false,\"reason\":\"no_player\"}");
				var a = AreaOf(flat, me);
				bool started = Excavate.Start(a.X0, a.X1, a.Cy, a.Up, a.Down, a.Pct, a.BaseY,
					!flat.Contains("\"trees\":false"), !flat.Contains("\"dig\":false"), !flat.Contains("\"fill\":false"),
					flat.Contains("\"protect\":true"), out string why);
				if (!started) return Ok(Refused(why));
				return Ok(new JsonObj().Bool("accepted", true).Str("note", "poll /excavate_status").Raw("status", Excavate.StatusJson()).Done());
			}

			// ── 天路 ──

			static (int Status, string Body) SkyRoadStart(string payload)
			{
				// 出生点附近一根绳直上空岛高度,顶上往两侧铺平台到最远的岛,开箱,再顺绳下来。
				// shaft_x 不给就自己挑竖井列;loot:false 不开箱;材料用完 outcome 报 out_of_material,下趟接着铺
				string flat = Flat(payload);
				bool started = SkyRoad.Start(Num(flat, "shaft_x", -1), !flat.Contains("\"loot\":false"), out string why);
				var o = started
					? new JsonObj().Bool("accepted", true).Str("note", "poll /sky_road_status")
					: new JsonObj().Bool("accepted", false).Str("reason", why);
				return Ok(o.Raw("status", SkyRoad.StatusJson()).Done());
			}

			// ── 背包 ──

			// 文本形式的物品:空 → 0;纯数字直接用;名字到主线程解析(认不出 0)
			static int ItemIdFromText(string name)
			{
				if (string.IsNullOrWhiteSpace(name)) return 0;
				string t = name.Trim();
				if (int.TryParse(t, out int n)) return n;
				return OnMain(() => ResolveItemName(t), out int found) ? found : 0;
			}

			static (int Status, string Body) Have(string payload)
			{
				// 身上有几个某物品。{"id":N},11-28 起也认 {"name":"日耀碎片"}、{"item":...}、{"id":"3458"}
				string flat = Flat(payload);
				string idText = Digits(flat, "id", signed: false);
				string name = idText != null ? null : BodyStr(payload, "name") ?? BodyStr(payload, "item") ?? BodyStr(payload, "id");
				int id = idText != null ? int.Parse(idText) : ItemIdFromText(name);
				if (id <= 0)
				{
					if (string.IsNullOrWhiteSpace(name)) return Bad(BadParams);
					return Bad(new JsonObj().Str("error", "unknown_item").Str("name", name)
						.Raw("candidates", ItemFuzzy.CandidatesJson(name)).Done());   // 12-04 #45:给候选
				}
				int want = Num(flat, "n", 1, signed: false);
				// 11-28:在主线程数(背包、虚空袋、宠物、箱子、地上),细节见 Predicates.HaveJson
				if (!OnMain(() => Predicates.HaveJson(id, want), out string body)) return (503, BusyOk);
				return Ok(body);
			}
		}
	}
}
