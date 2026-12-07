using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// HTTP 路由共用的小工具:请求体解码、单格/连通块探测、生态签名、路线预热缓存、背包计数、物品名解析、配方树
	public partial class HttpServerSystem
	{
		#region 请求体解码

		// 11-22 坑:Git Bash 里的 curl 把 {"q":"紫晶"} 按 GBK 字节发出来,当 UTF-8 读全是乱码,/mine_lookup 就查不到。
		// 所以先严格按 UTF-8 解(带 BOM 的去掉 BOM),解不动再按 GB18030(GBK 的超集)解,连代码页都拿不到才宽松 UTF-8 兜底
		static readonly Encoding Utf8Throwing = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
		static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };
		static Encoding _gb18030;

		static string ReadBody(HttpListenerContext ctx)
		{
			byte[] payload;
			using (var sink = new MemoryStream())
			{
				ctx.Request.InputStream.CopyTo(sink);
				payload = sink.ToArray();
			}
			return DecodeBody(payload, ctx.Request.Url?.AbsolutePath);
		}

		static string DecodeBody(byte[] payload, string routeForLog)
		{
			ReadOnlySpan<byte> utf8Part = payload;
			if (utf8Part.StartsWith(Utf8Bom)) utf8Part = utf8Part.Slice(Utf8Bom.Length);
			try { return Utf8Throwing.GetString(utf8Part); }
			catch (DecoderFallbackException) { /* 不是合法 UTF-8,往下试 GBK */ }

			try
			{
				string text = LegacyChineseEncoding().GetString(payload);
				string head = text.Length > 80 ? text.Substring(0, 80) : text;
				DiagLog.Write("[http] " + routeForLog + " 请求体不是 UTF-8,按 GBK 读:" + head);
				return text;
			}
			catch (Exception e) when (e is ArgumentException || e is NotSupportedException)
			{
				return Encoding.UTF8.GetString(payload);
			}
		}

		// .NET 默认不带代码页编码,第一次用时注册一下
		static Encoding LegacyChineseEncoding()
		{
			if (_gb18030 == null)
			{
				Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
				_gb18030 = Encoding.GetEncoding(54936);
			}
			return _gb18030;
		}

		#endregion

		#region 单格探测 / 连通块

		const string OutOfBoundsJson = "{\"error\":\"out_of_bounds\"}";
		static readonly (int dx, int dy)[] FourWay = { (-1, 0), (1, 0), (0, -1), (0, 1) };

		static string JsBool(bool v) => v ? "true" : "false";

		static bool CellInBounds(int x, int y) =>
			(uint)x < (uint)Main.maxTilesX && (uint)y < (uint)Main.maxTilesY;

		// 能不能给实心方块当"靠山":实心块、平台都算
		static bool CanLeanOn(int x, int y)
		{
			if (!CellInBounds(x, y)) return false;
			Tile nb = Main.tile[x, y];
			return nb.HasTile && (Main.tileSolid[nb.TileType] || TileID.Sets.Platforms[nb.TileType]);
		}

		// 一格的结构事实。能不能放是"够用就行"的判断,不是完整的 worldgen 校验:
		// 平台只要这格不实心就能放;实心方块还得四邻里至少有一个实心块/平台能贴上去
		static string ProbeCellJson(int x, int y)
		{
			if (!CellInBounds(x, y)) return OutOfBoundsJson;
			Tile cell = Main.tile[x, y];
			bool occupied = cell.HasTile;
			bool walkable = !occupied || !Main.tileSolid[cell.TileType];
			ushort wallId = cell.WallType;

			var fields = new List<string>(10) { "\"has_tile\":" + JsBool(occupied) };
			if (occupied)
			{
				fields.Add("\"tile_type\":" + cell.TileType);
				// 半砖/斜坡在字符地图上看不出来,跳跃落点常常就差这半格
				string shape = cell.IsHalfBlock ? "half" : cell.Slope != SlopeType.Solid ? cell.Slope.ToString() : null;
				if (shape != null) fields.Add("\"shape\":\"" + shape + "\"");
				if (cell.IsActuated) fields.Add("\"actuated\":true");
			}
			bool hasAnchor = FourWay.Any(d => CanLeanOn(x + d.dx, y + d.dy));
			fields.Add("\"open\":" + JsBool(walkable));
			fields.Add("\"wall\":" + wallId);
			fields.Add("\"has_wall\":" + JsBool(wallId > 0));
			fields.Add("\"can_place_platform\":" + JsBool(walkable));
			fields.Add("\"can_place_block\":" + JsBool(walkable && hasAnchor));
			return "{" + string.Join(",", fields) + "}";
		}

		// (x,y) 所在连通块有多大:有块就量同种块(树多高、矿脉多大),空格就量这片空腔。
		// 广度优先、最多数 400 格,免得在大空洞里跑飞。回包给格数和外接框宽高
		const int BlobCountLimit = 400;

		static string MeasureBlobJson(int x, int y)
		{
			if (!CellInBounds(x, y)) return OutOfBoundsJson;
			Tile seed = Main.tile[x, y];
			bool solidMode = seed.HasTile;
			ushort seedType = seed.TileType;
			bool SameBlob(int cx, int cy)
			{
				Tile c = Main.tile[cx, cy];
				return solidMode ? c.HasTile && c.TileType == seedType : !c.HasTile || !Main.tileSolid[c.TileType];
			}

			// 起点本身一定属于这个块;邻居入队前就判归属,不属于的只记"看过"
			var looked = new HashSet<(int, int)> { (x, y) };
			var ring = new List<(int cx, int cy)> { (x, y) };
			int x0 = x, x1 = x, y0 = y, y1 = y, counted = 0;
			for (int next = 0; next < ring.Count && counted < BlobCountLimit; next++)
			{
				var (cx, cy) = ring[next];
				counted++;
				x0 = Math.Min(x0, cx); x1 = Math.Max(x1, cx);
				y0 = Math.Min(y0, cy); y1 = Math.Max(y1, cy);
				foreach (var (dx, dy) in FourWay)
				{
					int nx = cx + dx, ny = cy + dy;
					if (CellInBounds(nx, ny) && looked.Add((nx, ny)) && SameBlob(nx, ny)) ring.Add((nx, ny));
				}
			}

			return "{\"kind\":\"" + (solidMode ? "solid" : "cavity") + "\""
				+ ",\"cells\":" + counted
				+ ",\"width\":" + (x1 - x0 + 1)
				+ ",\"height\":" + (y1 - y0 + 1)
				+ ",\"capped\":" + JsBool(counted >= BlobCountLimit) + "}";
		}

		#endregion

		#region 生态签名 / 浮空岛

		// 浮空岛判定(/find_biome 只在地表线以上很高处问):往下 100 行内只要有连续 15 行以上不实心,底下就是悬空的。
		// 岛身里常夹着一两行小空洞(直播档雪原空岛 3362 列 188 行往下 20 行就有一行空),所以看整段里最长的空,不看第一段
		static bool FloatingIsland(int x, int y)
		{
			int bottom = Math.Min(Main.maxTilesY - 1, y + 100);
			int hollow = 0;
			for (int row = y; row <= bottom; row++)
			{
				Tile t = Main.tile[x, row];
				hollow = t.HasTile && Main.tileSolid[t.TileType] ? 0 : hollow + 1;
				if (hollow >= 15) return true;
			}
			return false;
		}

		// 认群系用的标志性方块,/find_biome 和 /find_descent 共用。ice/tundra 是 snow 的别名
		static readonly Dictionary<string, ushort[]> BiomeMarkers = new()
		{
			["jungle"] = new ushort[] { TileID.JungleGrass },
			["snow"] = new ushort[] { TileID.SnowBlock, TileID.IceBlock },
			["desert"] = new ushort[] { TileID.Sandstone, TileID.HardenedSand },
			["dungeon"] = new ushort[] { TileID.BlueDungeonBrick, TileID.GreenDungeonBrick, TileID.PinkDungeonBrick },
			["corruption"] = new ushort[] { TileID.CorruptGrass, TileID.Ebonstone },
			["crimson"] = new ushort[] { TileID.CrimsonGrass, TileID.Crimstone },
			["hallow"] = new ushort[] { TileID.HallowedGrass, TileID.Pearlstone },
		};

		static ushort[] BiomeSig(string biome)
		{
			string key = biome is "ice" or "tundra" ? "snow" : biome;
			// 每次给一份新数组,调用方改了也不会污染表
			return key != null && BiomeMarkers.TryGetValue(key, out ushort[] tiles) ? (ushort[])tiles.Clone() : null;
		}

		#endregion

		#region 宝藏绕道定价 / 下降场

		// 宝藏的价值按"值得为它多绕几格"算:生命水晶、金箱值得专门绕;木箱只是顺路必开(定成 40 时人贴着走过都不开)
		const int ValueHeart = 220, ValueChest = ValueHeart, ValueWoodChest = 90;
		static int TreasureValue(string kind) => kind switch
		{
			"heart" => ValueHeart,
			"wood_chest" => ValueWoodChest,
			_ => ValueChest,
		};
		// DigWalkRatio:挖一格折合走几格(场里 DigSide 26 对 MoveSide 3),把绕道折成路程用;
		// BudgetSteps:DP 把绕路预算分成多少档,够区分不同宝藏,n²B 也只是几十万次
		const int DigWalkRatio = 9, BudgetSteps = 80;
		// 全程绕路预算 = 主线长度 × 这个比例;花完就只走主线,不能光顾着收集
		const float DetourBudgetFrac = 2.55f;

		// 下降场:每格离地狱还有多远(H)。地表线上 H 最小的格就是最省事的入口
		static Dictionary<(int, int), int> _descentField;

		// 下降场按群系签名缓存(算一次是秒级,和建场地差不多;盖房前后各调一次就是两次卡顿)
		static ushort[] _ddKey;
		static string _ddWhy = "";
		static readonly object _ddLock = new();

		static bool SameSig(ushort[] a, ushort[] b) =>
			a != null && b != null && a.AsSpan().SequenceEqual(b);

		// 寻路代价:走到 (tx,ty) 要挖几格、走几格。要铺整张代价图(秒级),不能每帧调
		public static bool PathCost(int tx, int ty, out int dig, out int walk) =>
			TravelField.CostTo(Main.LocalPlayer, tx, ty, out dig, out walk);

		// StartRun 拿它判断某一站是不是已经在身后;没有下降场或没覆盖到这格给 -1
		public static int DescentH(int x, int y)
		{
			Dictionary<(int, int), int> field = _descentField;
			if (field == null || !field.TryGetValue((x, y), out int h)) return -1;
			return h;
		}

		#endregion

		#region 路线预热缓存

		// 后台先算好的路线,用"群系 + 原始请求体"认领:请求体里带着 dig_max 之类的参数,参数一变就是另一条路。
		// 一份结果只交出去一次 —— 地形随时在变,不复用旧结果
		sealed class WarmRoute
		{
			public bool Computing;
			public string Ticket;
			public string Json;
		}
		static readonly WarmRoute _warm = new();

		static string WarmTicket(string biome, string reqBody) => string.Concat(biome, "\u0001", reqBody);

		static bool StartRouteWarm(string biome, string reqBody)
		{
			lock (_warm)
			{
				if (_warm.Computing) return false;   // 上一份还没算完
				_warm.Computing = true;
				_warm.Json = null;
				_warm.Ticket = WarmTicket(biome, reqBody);
				return true;
			}
		}

		static void FinishRouteWarm(string json)
		{
			lock (_warm)
			{
				_warm.Computing = false;
				_warm.Json = json;
			}
		}

		static string TakeRouteCache(string biome, string reqBody)
		{
			lock (_warm)
			{
				bool claimable = !_warm.Computing && _warm.Json != null && _warm.Ticket == WarmTicket(biome, reqBody);
				if (!claimable) return null;
				string json = _warm.Json;
				_warm.Json = null;
				_warm.Ticket = null;
				return json;
			}
		}

		#endregion

		#region 背包计数

		// 主背包 50 格里的空格数。背包满时游戏不把任何配方算 available,available_count=0 看着像"没材料",
		// 所以合成失败都要把这个数一起报出来
		static int FreeSlots()
		{
			Player me = Main.LocalPlayer;
			return me == null ? 0 : me.inventory.Take(50).Count(slot => slot == null || slot.IsAir);
		}

		// 身上(整个 inventory 数组)某种物品一共几个
		static int StationHave(Player p, int type)
		{
			if (p == null) return 0;
			int total = 0;
			foreach (Item slot in p.inventory)
				total += slot != null && !slot.IsAir && slot.type == type ? slot.stack : 0;
			return total;
		}

		#endregion

		#region 物品名解析

		// 旧叫法:现在的显示名、内部名都对不上,但观众/AI 常这么叫(11-27:「淘气礼物」实际叫调皮礼物;
		// 地狱烙印是 1.4.4 中文名,1.4.5 改叫地狱之剑)。只收不会和别的物品撞的词,键里不带空格
		static readonly Dictionary<string, int> LegacyItemNames = new(StringComparer.OrdinalIgnoreCase)
		{
			["淘气礼物"] = ItemID.NaughtyPresent,          // 1958,开霜月
			["地狱烙印"] = ItemID.DD2SquireDemonSword,     // 3823
		};

		// 写死在文件里的名字(武器优先表、GearAdvice)只认精确匹配:Port145 没加载时 1.4.5 的物品名本来就认不出,
		// 走模糊匹配可能被换成只差一个字的原版物品,悄悄改了表(12-04 #45)。人/AI 在 HTTP 里手打的名字才走模糊
		public static int ResolveItemNameExact(string raw) => LookupItem(raw, allowFuzzy: false);

		static int ResolveItemName(string raw) => LookupItem(raw, allowFuzzy: true);

		// 所有按名字找物品的路由都汇到这里。按顺序试,先命中的算数(命中 id 可能是 0,比如内部名 "None")
		static int LookupItem(string raw, bool allowFuzzy)
		{
			raw ??= "";
			// 数字串也当 id(11-18:同一个参数一会儿 4988 一会儿 "4988",按名字查 "4988" 会报 unknown_item)
			if (HttpParams.TryIntText(raw, out long asNumber))
				return asNumber > 0 && asNumber < ItemLoader.ItemCount ? (int)asNumber : -1;

			string trimmed = raw.Trim();
			int? hit = FromLegacyName(trimmed)
				?? FromInternalName(raw)
				?? FromRecipeOutput(raw)
				?? FromVanillaDisplayName(trimmed)
				?? FromModItem(raw, trimmed);
			if (hit.HasValue) return hit.Value;

			// 护甲部位的口语叫法(蜜蜂护腿→蜜蜂护胫 等),精确匹配全落空才走
			int armor = ArmorPartAlias(trimmed);
			if (armor > 0) return armor;

			// 近似写法(流星子弹→流星弹、错一个字):唯一候选才认,多个不猜(回包里 ItemFuzzy.CandidatesJson 列候选)
			if (allowFuzzy)
			{
				int near = ItemFuzzy.Resolve(trimmed, out _);
				if (near > 0) return near;
			}
			return -1;
		}

		static int? FromLegacyName(string trimmed) =>
			LegacyItemNames.TryGetValue(trimmed.Replace(" ", ""), out int id) ? id : null;

		// 内部名:原样一次、去掉空格再一次
		static int? FromInternalName(string raw)
		{
			if (ItemID.Search.ContainsName(raw)) return ItemID.Search.GetId(raw);
			string squeezed = raw.Replace(" ", "");
			return ItemID.Search.ContainsName(squeezed) ? ItemID.Search.GetId(squeezed) : null;
		}

		// 配方产物的名字(不分大小写)
		static int? FromRecipeOutput(string raw)
		{
			string wanted = raw.ToLowerInvariant();
			for (int i = 0; i < Recipe.numRecipes; i++)
			{
				Item made = Main.recipe[i]?.createItem;
				if (made != null && (made.Name ?? "").ToLowerInvariant() == wanted) return made.type;
			}
			return null;
		}

		// 原版物品按当前语言显示名找:合成不出的东西(掉落物)上一步认不出(11-09 {"items":["暗影之魂"]} 报 unknown_item)
		static int? FromVanillaDisplayName(string trimmed)
		{
			for (int id = 1; id < ItemID.Count; id++)
				if (string.Equals(Lang.GetItemNameValue(id), trimmed, StringComparison.OrdinalIgnoreCase)) return id;
			return null;
		}

		// 模组物品:"模组名/内部名"(deepseek/DeepSeekPetDoll),或只给内部名(WorldMirror),或显示名
		static int? FromModItem(string raw, string trimmed)
		{
			if (raw.Contains('/') && ModContent.TryFind(trimmed, out ModItem byPath)) return byPath.Type;
			for (int id = ItemID.Count; id < ItemLoader.ItemCount; id++)
			{
				ModItem mi = ItemLoader.GetItem(id);
				if (mi == null) continue;
				if (string.Equals(mi.Name, trimmed, StringComparison.OrdinalIgnoreCase) || Lang.GetItemNameValue(id) == trimmed) return id;
			}
			return null;
		}

		// 护甲部位别名(12-03 第 13 条):名字以部位词结尾时,去掉部位词得到套装前缀,在同一部位(头/身/腿)的物品里
		// 找"显示名 = 前缀 + 至多 3 个字"的。认不准就不认,交给 similar_names。
		// 「蜜蜂衣」「蜜蜂帽」「蜜蜂裤」本身是原版时装名,前面精确匹配就命中了,到不了这里
		static readonly string[][] ArmorPartWords =
		{
			new[] { "头盔", "帽子", "面具", "头饰", "头罩", "兜帽", "面罩", "头带", "头冠", "帽", "盔" },
			new[] { "胸甲", "衣服", "鳞甲", "风衣", "上衣", "胸铠", "铠甲", "链甲", "衬衫", "外套", "衣", "衫", "袍" },
			new[] { "护腿", "裤子", "护胫", "腿甲", "胫甲", "长裤", "护膝", "裤" },
		};

		static string SpacelessName(int type) => (Lang.GetItemNameValue(type) ?? "").Replace(" ", "");

		static int ArmorPartAlias(string name)
		{
			string flat = (name ?? "").Trim().Replace(" ", "");
			if (flat.Length < 2) return -1;
			for (int part = 0; part < ArmorPartWords.Length; part++)
			{
				// 同一部位取最长的那个后缀(「衣服」优先于「衣」);前面至少要剩一个字
				string tail = ArmorPartWords[part]
					.Where(w => w.Length < flat.Length && flat.EndsWith(w, StringComparison.Ordinal))
					.MaxBy(w => w.Length);
				// 只认最先对上的部位,对不准也不去猜别的部位
				if (tail != null) return PickArmorPiece(part, flat.Substring(0, flat.Length - tail.Length), tail);
			}
			return -1;
		}

		static int PickArmorPiece(int part, string setPrefix, string partWord)
		{
			var pieces = new List<Item>();
			for (int id = 1; id < ItemLoader.ItemCount; id++)
			{
				if (!ContentSamples.ItemsByType.TryGetValue(id, out Item sample) || sample == null) continue;
				int slot = part switch { 0 => sample.headSlot, 1 => sample.bodySlot, _ => sample.legSlot };
				if (slot < 0) continue;
				string shown = SpacelessName(id);
				int extra = shown.Length - setPrefix.Length;
				if (extra >= 1 && extra <= 3 && shown.StartsWith(setPrefix, StringComparison.Ordinal)) pieces.Add(sample);
			}
			// 多件:先只留真护甲(有防御、不是时装 —— 「蜜蜂护腿」要的是蜜蜂护胫,不是时装蜜蜂裤);
			// 还多就留部位词和原话有共同字的(「甲虫胸甲」挑甲虫铠甲,不挑甲虫壳)
			pieces = Prefer(pieces, it => it.defense > 0 && !it.vanity);
			pieces = Prefer(pieces, it => SpacelessName(it.type).Substring(setPrefix.Length).Any(ch => partWord.Contains(ch)));
			return pieces.Count == 1 ? pieces[0].type : -1;
		}

		// 多于一个候选时按条件收窄;一个都不满足就维持原样
		static List<Item> Prefer(List<Item> pool, Func<Item, bool> keep)
		{
			if (pool.Count < 2) return pool;
			List<Item> kept = pool.Where(keep).ToList();
			return kept.Count == 0 ? pool : kept;
		}

		#endregion

		#region 配方树

		static List<Recipe> RecipesFor(int type) =>
			Main.recipe.Take(Recipe.numRecipes).Where(r => r?.createItem != null && r.createItem.type == type).ToList();

		static IEnumerable<int> IngredientTypes(Recipe r) =>
			r.requiredItem.Where(i => i != null && i.type > 0).Select(i => i.type);

		// 这条配方会不会绕回 type(或绕回正在展开的路径上)。铁锭排第一的配方是"拆铁栅栏",栅栏又要铁锭,
		// 选了它整棵树就塌成一片叶子。只判定、不写输出,否掉的候选不留痕迹。太深(>8)按"会绕回"处理
		static bool LeadsBackTo(int type, Recipe r, HashSet<int> path, int depth) =>
			depth > 8 || IngredientTypes(r).Any(mat => mat == type || path.Contains(mat) || EveryWayLoops(type, mat, path, depth + 1));

		// 原料 mat 自己能合成,而且每一种做法都绕回去 → 这条路走不通。原料不能合成(采集来的)、
		// 或者是反向配方团的采集根(木材、石块),都不算绕
		static bool EveryWayLoops(int type, int mat, HashSet<int> path, int depth)
		{
			List<Recipe> ways = RecipesFor(mat);
			if (ways.Count == 0 || IsGatherRoot(mat)) return false;
			path.Add(mat);
			try { return ways.All(w => LeadsBackTo(type, w, path, depth)); }
			finally { path.Remove(mat); }
		}

		// 采集根自己不选配方(否则木材会被"拆木平台"合出来),直接当叶子
		static Recipe PickRecipe(int type, HashSet<int> path) =>
			IsGatherRoot(type) ? null : RecipesFor(type).FirstOrDefault(r => !LeadsBackTo(type, r, path, 0));

		// 1.4.4 的反向配方:木平台/木墙/木栅栏能拆回木材、石墙拆回石块,于是木材、石块也"能合成",
		// 而那些配方的原料又是拿它们做的。旧判定把这种原料一律当"绕回去"否掉,铁镐、熔炉、木剑全成了叶子。
		// 做法:互相能做出对方的物品连成一团;团里每个成员的每条配方都只是团内互拆(没有铁矿炼铁锭这种外来做法)时,
		// 整团其实是采集来的。只把团里互拆关系最多的那个(木材、石块)认作采集根,别的成员照常合成——
		// 这样木平台还能用木材做,而铁栅栏那团因为铁锭有外来做法,不受影响,拆栅栏得铁锭照样被否掉
		static HashSet<int> _gatherRoots;
		static readonly object GatherRootsLock = new();

		static bool IsGatherRoot(int type)
		{
			HashSet<int> roots = _gatherRoots;
			if (roots == null)
				lock (GatherRootsLock)
					roots = _gatherRoots ??= ScanGatherRoots();
			return roots.Contains(type);
		}

		// 配方表加载完就不变,整张表扫一次
		static HashSet<int> ScanGatherRoots()
		{
			var waysOf = new Dictionary<int, List<Recipe>>();   // 产物 → 它的配方
			var usedIn = new Dictionary<int, HashSet<int>>();   // 原料 → 拿它做得出的产物
			foreach (Recipe r in Main.recipe.Take(Recipe.numRecipes))
			{
				int product = r?.createItem?.type ?? 0;
				if (product <= 0) continue;
				if (!waysOf.TryGetValue(product, out var ways)) waysOf[product] = ways = new List<Recipe>();
				ways.Add(r);
				foreach (int mat in IngredientTypes(r))
				{
					if (!usedIn.TryGetValue(mat, out var outs)) usedIn[mat] = outs = new HashSet<int>();
					outs.Add(product);
				}
			}

			bool Feeds(int from, int to) => usedIn.TryGetValue(from, out var outs) && outs.Contains(to);
			// x 的某条配方里、同时又拿 x 做出来的原料:互拆的另一半
			List<int> Partners(int x) => waysOf[x].SelectMany(IngredientTypes).Where(m => m != x && Feeds(x, m)).Distinct().ToList();
			bool OnlyDecrafts(int x) => waysOf[x].All(w => IngredientTypes(w).Any(m => m != x && Feeds(x, m)));

			var roots = new HashSet<int>();
			var seen = new HashSet<int>();
			foreach (int start in waysOf.Keys)
			{
				if (seen.Contains(start) || !OnlyDecrafts(start)) continue;
				// 沿互拆关系把整团找出来
				var group = new List<int>();
				var todo = new Stack<int>();
				todo.Push(start);
				seen.Add(start);
				while (todo.Count > 0)
				{
					int x = todo.Pop();
					group.Add(x);
					foreach (int p in Partners(x))
						if (seen.Add(p)) todo.Push(p);
				}
				if (!group.All(OnlyDecrafts)) continue;   // 团里有外来做法:不是采集物
				int root = group.OrderByDescending(x => Partners(x).Count).ThenBy(x => x).First();
				roots.Add(root);
			}
			return roots;
		}

		static string ItemLabel(int type)
		{
			var sample = new Item();
			sample.SetDefaults(type);
			return sample.Name ?? "";
		}

		// 把一个合成目标展开成:要去世界上弄的原料(Gather)、从底往上的合成顺序、要用到的工作站。
		// Gather/Stations 的插入顺序就是回包里的顺序
		sealed class RecipePlan
		{
			public readonly Dictionary<int, int> Gather = new();
			public readonly List<int> CraftOrder = new();
			public readonly Dictionary<int, bool> Stations = new();   // tile → 只能去世界里找(做不出来)
			readonly HashSet<int> _open = new();                       // 正在展开的链,防环
			readonly Player _owner;

			public RecipePlan(Player owner) => _owner = owner;

			void Collect(int type, int count) => Gather[type] = Gather.GetValueOrDefault(type) + count;

			public void Expand(int type, int need, int depth)
			{
				// 同一个物品在树里会出现几十次(每个砧都要一遍工作台):在链上或太深就只累加数量,不再展开
				Recipe how = depth > 12 || _open.Contains(type) ? null : PickRecipe(type, _open);
				if (how == null) { Collect(type, need); return; }

				int missing = need - StationHave(_owner, type);
				if (missing <= 0) return;
				int perCraft = Math.Max(1, how.createItem.stack);
				int crafts = (missing + perCraft - 1) / perCraft;

				_open.Add(type);
				foreach (int tile in how.requiredTile) RequireStation(tile, depth);
				foreach (Item mat in how.requiredItem)
				{
					if (mat == null || mat.type <= 0 || mat.type == type) continue;
					int lack = mat.stack * crafts - StationHave(_owner, mat.type);
					if (lack > 0) Expand(mat.type, lack, depth + 1);
				}
				_open.Remove(type);
				if (!CraftOrder.Contains(type)) CraftOrder.Add(type);
			}

			void RequireStation(int tile, int depth)
			{
				if (tile < 0 || Stations.ContainsKey(tile)) return;
				List<int> placers = Unstick.ItemsThatPlace(tile);
				// 身上有现成的最好;没有就挑一个做得出来的
				int maker = placers.FirstOrDefault(c => StationHave(_owner, c) > 0, -1);
				if (maker < 0) maker = placers.FirstOrDefault(c => PickRecipe(c, _open) != null, -1);
				// 恶魔祭坛、地狱熔炉这种做不出来,是世界里天生的:标出来让上层去找,
				// 不能递归进去,否则台子自己会被塞进"要采集的原料"
				Stations[tile] = maker < 0;
				if (maker >= 0 && StationHave(_owner, maker) <= 0) Expand(maker, 1, depth + 1);
			}
		}

		static string InternalItemName(int id) => ItemID.Search.TryGetName(id, out string n) ? n : "";

		static string BuildRecipeTree(int rootId, int qty)
		{
			int count = Math.Max(1, qty);
			var plan = new RecipePlan(Main.LocalPlayer);
			plan.Expand(rootId, count, 0);

			IEnumerable<string> gather = plan.Gather.Select(kv =>
				"{\"name\":\"" + JsonEsc(ItemLabel(kv.Key)) + "\",\"internal\":\"" + JsonEsc(InternalItemName(kv.Key))
				+ "\",\"count\":" + kv.Value + "}");
			IEnumerable<string> crafts = plan.CraftOrder.Select(id =>
				"{\"name\":\"" + JsonEsc(ItemLabel(id)) + "\",\"internal\":\"" + JsonEsc(InternalItemName(id)) + "\"}");
			IEnumerable<string> stations = plan.Stations.Select(kv =>
				"{\"tile\":\"" + JsonEsc(TileID.Search.TryGetName(kv.Key, out string tn) ? tn : kv.Key.ToString())
				+ "\",\"find_in_world\":" + JsBool(kv.Value) + "}");

			var json = new StringBuilder(256);
			json.Append("{\"goal\":\"").Append(JsonEsc(ItemLabel(rootId))).Append("\",\"qty\":").Append(count);
			json.Append(",\"gather\":[").AppendJoin(',', gather);
			json.Append("],\"craft_order\":[").AppendJoin(',', crafts);
			json.Append("],\"stations\":[").AppendJoin(',', stations);
			json.Append("],\"note\":\"").Append(RecipeTreeNote).Append("\"}");
			return json.ToString();
		}

		const string RecipeTreeNote =
			"gather 要去世界上弄到手(挖/砍/打怪/开箱);"
			+ "craft_order 是从底往上的合成顺序;"
			+ "find_in_world 的台子做不出来,要去世界里找";

		#endregion
	}
}
