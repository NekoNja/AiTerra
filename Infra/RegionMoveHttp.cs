using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AiTerra
{
	// 【整块搬家:区域复制/粘贴】(11-23 主播:「把当前的家搬到新存档,3117 373 到 3211 400 整体移植到新的 145 世界」,方案 docs/HOME_MOVE_1123.md)。
	// 只在测试目录的世界副本上用:粘贴会直接覆盖目标区域,不留撤销。单机/本机主机用,联机客户端拒绝。
	//   POST /region_copy  {"x0":3117,"y0":373,"x1":3211,"y1":402,"file":"home.tbr"}   导出到 <存档目录>/AiTerra/region/<file>
	//   POST /region_paste {"file":"home.tbr","dx":0,"dy":-76,"fill_below":12,"spawn":[3195,321]}  贴到 (x0+dx,y0+dy)
	//   POST /region_check {"file":"home.tbr","dx":0,"dy":-76}   当前世界那块和文件逐格比、箱子物品比、房间判定
	//   POST /region_rooms {"x0":..,"y0":..,"x1":..,"y1":..}     列出区域里的房间,能不能住 NPC、缺什么
	// 每格存的是 tML 的五个原始数据块(方块类型、墙类型、液体、方块/墙/电线状态(含 frame、颜料、斜坡半砖、促动器、四色线)、
	// 发光/隐形涂层),模组方块/墙按「模组名/名字」记、贴的时候换回本次加载的编号。
	// 箱子物品用 ItemIO 存(模组物品、词缀、模组数据都在),标牌存文字,TileEntity 存联机同步数据 + SaveData(物品框/武器架/人偶/盘子/晶塔/模组 TE)。
	internal static class RegionMoveHttp
	{
		public static bool Handles(string path) => path is "/region_copy" or "/region_paste" or "/region_check" or "/region_rooms";

		static readonly JsonSerializerOptions JsonOpt = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, JsonOpt));
		static (int, string) Fail(string why, int status = 400) => (status, JsonSerializer.Serialize(new { ok = false, error = why }, JsonOpt));

		static int? Int(JsonElement obj, string key) =>
			obj.TryGetProperty(key, out var v) && HttpParams.TryInt(v, out long n) ? (int)n : null;
		static string S(JsonElement obj, string key, string def) =>
			obj.TryGetProperty(key, out var v) ? HttpParams.AsText(v) ?? def : def;

		static string Dir() => Path.Combine(Main.SavePath, "AiTerra", "region");
		static string FilePath(string name)
		{
			if (Path.IsPathRooted(name)) return name;
			return Path.Combine(Dir(), name);
		}

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			JsonElement p;
			try { p = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload).RootElement; }
			catch (JsonException e) { return HttpParams.BadJson(e, payload); }
			if (Main.netMode == NetmodeID.MultiplayerClient) return Fail("multiplayer_client: 只在单机/主机上用");
			Func<(int, string)> work = path switch
			{
				"/region_copy" => () => Copy(p),
				"/region_paste" => () => Paste(p),
				"/region_check" => () => Check(p),
				_ => () => Rooms(p),
			};
			if (HttpServerSystem.OnMain(() =>
			{
				try { return work(); }
				catch (Exception e) { return Fail("exception: " + e.GetType().Name + ": " + e.Message, 500); }
			}, out var answer, 20000)) return answer;
			return Fail("game_busy", 503);
		}

		// ---------- 每格原始数据 ----------
		static int Size<T>() where T : unmanaged => Marshal.SizeOf<T>();
		static readonly int CellBytes = Size<TileTypeData>() + Size<WallTypeData>() + Size<LiquidData>() + Size<TileWallWireStateData>() + Size<TileWallBrightnessInvisibilityData>();

		static void Put<T>(Stream s, Tile t) where T : unmanaged, ITileData
		{
			ref T d = ref t.Get<T>();
			s.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref d, 1)));
		}
		static void Take<T>(ReadOnlySpan<byte> src, ref int off, Tile t) where T : unmanaged, ITileData
		{
			ref T d = ref t.Get<T>();
			var dst = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref d, 1));
			src.Slice(off, dst.Length).CopyTo(dst);
			off += dst.Length;
		}
		static void WriteCell(Stream s, Tile t)
		{
			Put<TileTypeData>(s, t); Put<WallTypeData>(s, t); Put<LiquidData>(s, t);
			Put<TileWallWireStateData>(s, t); Put<TileWallBrightnessInvisibilityData>(s, t);
		}
		static void ReadCell(ReadOnlySpan<byte> src, int off, Tile t)
		{
			Take<TileTypeData>(src, ref off, t); Take<WallTypeData>(src, ref off, t); Take<LiquidData>(src, ref off, t);
			Take<TileWallWireStateData>(src, ref off, t); Take<TileWallBrightnessInvisibilityData>(src, ref off, t);
		}

		static bool In(int x, int y, int x0, int y0, int x1, int y1) => x >= x0 && x <= x1 && y >= y0 && y <= y1;

		// ---------- 导出 ----------
		static (int, string) Copy(JsonElement p)
		{
			int x0 = Int(p, "x0") ?? -1, y0 = Int(p, "y0") ?? -1, x1 = Int(p, "x1") ?? -1, y1 = Int(p, "y1") ?? -1;
			if (x0 < 1 || y0 < 1 || x1 >= Main.maxTilesX - 1 || y1 >= Main.maxTilesY - 1 || x1 < x0 || y1 < y0) return Fail("bad_rect: 要 x0,y0,x1,y1");
			string file = FilePath(S(p, "file", "region.tbr"));
			int w = x1 - x0 + 1, h = y1 - y0 + 1;

			var ms = new MemoryStream(w * h * CellBytes);
			var modTiles = new Dictionary<int, string>();
			var modWalls = new Dictionary<int, string>();
			int tiles = 0, walls = 0, liquid = 0, wires = 0, actuators = 0;
			var tileHist = new Dictionary<string, int>();
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
				{
					Tile t = Main.tile[x, y];
					WriteCell(ms, t);
					if (t.HasTile)
					{
						tiles++;
						string nm = t.TileType < TileID.Count ? t.TileType.ToString() : TileLoader.GetTile(t.TileType).FullName;
						if (t.TileType >= TileID.Count) modTiles[t.TileType] = nm;
						tileHist[nm] = tileHist.TryGetValue(nm, out int c) ? c + 1 : 1;
					}
					if (t.WallType > 0) { walls++; if (t.WallType >= WallID.Count) modWalls[t.WallType] = WallLoader.GetWall(t.WallType).FullName; }
					if (t.LiquidAmount > 0) liquid++;
					if (t.RedWire || t.BlueWire || t.GreenWire || t.YellowWire) wires++;
					if (t.HasActuator) actuators++;
				}

			// 箱子
			var chests = new List<TagCompound>();
			int itemStacks = 0, itemTotal = 0;
			for (int i = 0; i < Main.maxChests; i++)
			{
				var c = Main.chest[i];
				if (c == null || !In(c.x, c.y, x0, y0, x1, y1)) continue;
				var items = new List<TagCompound>();
				var slots = new List<int>();
				for (int s = 0; s < c.item.Length; s++)
				{
					var it = c.item[s];
					if (it == null || it.IsAir) continue;
					items.Add(ItemIO.Save(it)); slots.Add(s);
					itemStacks++; itemTotal += it.stack;
				}
				chests.Add(new TagCompound { ["x"] = c.x - x0, ["y"] = c.y - y0, ["name"] = c.name ?? "", ["items"] = items, ["slots"] = slots });
			}
			// 标牌
			var signs = new List<TagCompound>();
			for (int i = 0; i < Sign.maxSigns; i++)
			{
				var sg = Main.sign[i];
				if (sg == null || !In(sg.x, sg.y, x0, y0, x1, y1)) continue;
				signs.Add(new TagCompound { ["x"] = sg.x - x0, ["y"] = sg.y - y0, ["text"] = sg.text ?? "" });
			}
			// TileEntity
			var tes = new List<TagCompound>();
			var teNames = new List<string>();
			lock (TileEntity.EntityCreationLock)
			{
				foreach (var kv in TileEntity.ByPosition)
				{
					var te = kv.Value;
					if (!In(te.Position.X, te.Position.Y, x0, y0, x1, y1)) continue;
					var mte = te as ModTileEntity;
					var data = new TagCompound();
					te.SaveData(data);
					byte[] net = Array.Empty<byte>();
					if (mte == null)
					{
						var tms = new MemoryStream();
						using (var bw = new BinaryWriter(tms, System.Text.Encoding.UTF8, true)) TileEntity.Write(bw, te, networkSend: true);
						net = tms.ToArray();
					}
					string mod = mte?.Mod.Name ?? "Terraria", name = mte?.Name ?? te.GetType().Name;
					tes.Add(new TagCompound { ["mod"] = mod, ["name"] = name, ["type"] = te.type, ["x"] = te.Position.X - x0, ["y"] = te.Position.Y - y0, ["net"] = net, ["data"] = data });
					teNames.Add($"{mod}/{name}@{te.Position.X},{te.Position.Y}");
				}
			}

			var tag = new TagCompound
			{
				["world"] = Main.worldName ?? "",
				["x0"] = x0, ["y0"] = y0, ["w"] = w, ["h"] = h,
				["cellBytes"] = CellBytes,
				["cells"] = ms.ToArray(),
				["modTileIds"] = modTiles.Keys.ToList(), ["modTileNames"] = modTiles.Values.ToList(),
				["modWallIds"] = modWalls.Keys.ToList(), ["modWallNames"] = modWalls.Values.ToList(),
				["chests"] = chests, ["signs"] = signs, ["tes"] = tes,
				["savedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
			};
			Directory.CreateDirectory(Path.GetDirectoryName(file));
			TagIO.ToFile(tag, file);
			DiagLog.Write($"[region] 导出 ({x0},{y0})-({x1},{y1}) → {file}:方块 {tiles}、箱子 {chests.Count}({itemStacks} 堆)、标牌 {signs.Count}、TE {tes.Count}");
			return Ok(new
			{
				ok = true, file, world = Main.worldName, rect = new[] { x0, y0, x1, y1 }, cell_bytes = CellBytes,
				tiles, walls, liquid, wires, actuators,
				mod_tiles = modTiles.Values, mod_walls = modWalls.Values,
				chests = chests.Count, chest_item_stacks = itemStacks, chest_item_total = itemTotal,
				chest_list = chests.Select(c => new { x = c.GetInt("x") + x0, y = c.GetInt("y") + y0, name = c.GetString("name"), stacks = c.GetList<int>("slots").Count }),
				signs = signs.Count, tile_entities = teNames,
				tile_hist = tileHist.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
			});
		}

		// ---------- 读文件、编号换算 ----------
		sealed class Region
		{
			public int X0, Y0, W, H, CellBytes;
			public byte[] Cells;
			public Dictionary<int, int> TileMap = new(), WallMap = new();
			public List<string> Missing = new();
			public TagCompound Tag;
		}

		static Region Load(string file, out string error)
		{
			error = null;
			if (!File.Exists(file)) { error = "no_file: " + file; return null; }
			var tag = TagIO.FromFile(file);
			var r = new Region { Tag = tag, X0 = tag.GetInt("x0"), Y0 = tag.GetInt("y0"), W = tag.GetInt("w"), H = tag.GetInt("h"), CellBytes = tag.GetInt("cellBytes"), Cells = tag.GetByteArray("cells") };
			if (r.CellBytes != CellBytes) { error = $"cell_size_mismatch: 文件 {r.CellBytes} 字节/格,本次 {CellBytes}"; return null; }
			var ti = tag.GetList<int>("modTileIds"); var tn = tag.GetList<string>("modTileNames");
			for (int i = 0; i < ti.Count; i++)
			{
				if (ModContent.TryFind<ModTile>(tn[i], out var mt)) r.TileMap[ti[i]] = mt.Type;
				else { r.TileMap[ti[i]] = -1; r.Missing.Add("tile " + tn[i]); }
			}
			var wi = tag.GetList<int>("modWallIds"); var wn = tag.GetList<string>("modWallNames");
			for (int i = 0; i < wi.Count; i++)
			{
				if (ModContent.TryFind<ModWall>(wn[i], out var mw)) r.WallMap[wi[i]] = mw.Type;
				else { r.WallMap[wi[i]] = -1; r.Missing.Add("wall " + wn[i]); }
			}
			return r;
		}

		// 把文件里第 (i,j) 格写进 t,并把模组编号换成本次加载的
		static void Apply(Region r, int i, int j, Tile t)
		{
			ReadCell(r.Cells, (i * r.H + j) * r.CellBytes, t);
			if (t.HasTile && r.TileMap.TryGetValue(t.TileType, out int nt))
			{
				if (nt < 0) t.ClearTile(); else t.TileType = (ushort)nt;
			}
			if (t.WallType > 0 && r.WallMap.TryGetValue(t.WallType, out int nw))
				t.WallType = (ushort)(nw < 0 ? 0 : nw);
		}

		static void Offset(JsonElement p, Region r, out int dx, out int dy)
		{
			dx = Int(p, "dx") ?? 0; dy = Int(p, "dy") ?? 0;
			if (Int(p, "to_x") is int tx) dx = tx - r.X0;
			if (Int(p, "to_y") is int ty) dy = ty - r.Y0;
		}

		// ---------- 粘贴 ----------
		static (int, string) Paste(JsonElement p)
		{
			var r = Load(FilePath(S(p, "file", "region.tbr")), out string err);
			if (r == null) return Fail(err);
			Offset(p, r, out int dx, out int dy);
			int x0 = r.X0 + dx, y0 = r.Y0 + dy, x1 = x0 + r.W - 1, y1 = y0 + r.H - 1;
			if (x0 < 5 || y0 < 5 || x1 >= Main.maxTilesX - 5 || y1 >= Main.maxTilesY - 5) return Fail("out_of_world");
			int fillBelow = Int(p, "fill_below") ?? 12;
			var tag = r.Tag;

			// 1) 目标区域原有的箱子/标牌/TE 先去掉(只删记录,里面的东西不掉出来;目标是新世界的地表,原本应该没有)
			var removed = new List<string>();
			for (int i = 0; i < Main.maxChests; i++)
				if (Main.chest[i] is Chest c && In(c.x, c.y, x0, y0, x1, y1))
				{ removed.Add($"chest {c.x},{c.y} ({c.item.Count(it => it != null && !it.IsAir)} 堆)"); Main.chest[i] = null; }
			for (int i = 0; i < Sign.maxSigns; i++)
				if (Main.sign[i] is Sign sg && In(sg.x, sg.y, x0, y0, x1, y1)) { removed.Add($"sign {sg.x},{sg.y}"); Main.sign[i] = null; }
			lock (TileEntity.EntityCreationLock)
			{
				foreach (var te in TileEntity.ByPosition.Values.Where(te => In(te.Position.X, te.Position.Y, x0, y0, x1, y1)).ToList())
				{
					removed.Add($"te {te.GetType().Name} {te.Position.X},{te.Position.Y}");
					TileEntity.ByID.Remove(te.ID); TileEntity.ByPosition.Remove(te.Position);
				}
			}

			// 2) 逐格覆盖
			for (int i = 0; i < r.W; i++)
				for (int j = 0; j < r.H; j++)
					Apply(r, i, j, Main.tile[x0 + i, y0 + j]);

			// 3) 地基:区域最下面一行是实心的那几列,往下补土直到碰到原有的实心方块(最多 fill_below 格)
			int filled = 0;
			var fillCols = new List<int>();
			if (fillBelow > 0)
				for (int x = x0; x <= x1; x++)
				{
					Tile bottom = Main.tile[x, y1];
					if (!(bottom.HasTile && Main.tileSolid[bottom.TileType])) continue;
					int n = 0;
					for (int y = y1 + 1; y <= y1 + fillBelow && y < Main.maxTilesY - 5; y++)
					{
						Tile t = Main.tile[x, y];
						if (t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) break;
						if (t.HasTile) WorldGen.KillTile(x, y, noItem: true);
						t = Main.tile[x, y];
						t.ClearTile();
						t.TileType = TileID.Dirt;
						t.HasTile = true;
						t.LiquidAmount = 0;
						n++;
					}
					if (n > 0) { filled += n; fillCols.Add(x); }
				}

			// 4) 箱子
			var chestReport = new List<object>();
			int chestFail = 0, itemStacks = 0, itemTotal = 0;
			foreach (var c in tag.GetList<TagCompound>("chests"))
			{
				int cx = c.GetInt("x") + x0, cy = c.GetInt("y") + y0;
				int idx = Chest.CreateChest(cx, cy);
				if (idx < 0) { chestFail++; chestReport.Add(new { x = cx, y = cy, ok = false }); continue; }
				var ch = Main.chest[idx];
				ch.name = c.GetString("name");
				var items = c.GetList<TagCompound>("items");
				var slots = c.GetList<int>("slots");
				for (int k = 0; k < items.Count; k++)
				{
					var it = ItemIO.Load(items[k]);
					ch.item[slots[k]] = it;
					if (!it.IsAir) { itemStacks++; itemTotal += it.stack; }
				}
				chestReport.Add(new { x = cx, y = cy, ok = true, stacks = items.Count });
			}
			// 5) 标牌
			int signsOk = 0, signsFail = 0;
			foreach (var s in tag.GetList<TagCompound>("signs"))
			{
				int sx = s.GetInt("x") + x0, sy = s.GetInt("y") + y0;
				int id = Sign.ReadSign(sx, sy, true);
				if (id < 0) { signsFail++; continue; }
				Sign.TextSign(id, s.GetString("text"));
				signsOk++;
			}
			// 6) TileEntity
			var teReport = new List<string>();
			lock (TileEntity.EntityCreationLock)
			{
				foreach (var e in tag.GetList<TagCompound>("tes"))
				{
					string mod = e.GetString("mod"), name = e.GetString("name");
					var pos = new Point16(e.GetInt("x") + x0, e.GetInt("y") + y0);
					TileEntity te;
					try
					{
						if (mod != "Terraria")
						{
							if (!ModContent.TryFind<ModTileEntity>(mod, name, out var mte)) { teReport.Add($"缺 {mod}/{name}"); continue; }
							te = ModTileEntity.ConstructFromBase(mte);
							te.type = (byte)mte.Type;
						}
						else
						{
							var net = e.GetByteArray("net");
							using var br = new BinaryReader(new MemoryStream(net));
							te = TileEntity.Read(br, networkSend: true);
						}
						te.Position = pos;
						var data = e.GetCompound("data");
						if (data.Count > 0) te.LoadData(data);
					}
					catch (Exception ex) { teReport.Add($"{mod}/{name}@{pos.X},{pos.Y} 失败 {ex.Message}"); continue; }
					if (!te.IsTileValidForEntity(pos.X, pos.Y)) { teReport.Add($"{name}@{pos.X},{pos.Y} 方块不对"); continue; }
					te.ID = TileEntity.AssignNewID();
					TileEntity.ByID[te.ID] = te;
					TileEntity.ByPosition[pos] = te;
					teReport.Add($"{mod}/{name}@{pos.X},{pos.Y}");
				}
			}
			Main.PylonSystem.Reset();

			// 7) 边上重新算 frame:区域外 3 格 + 区域内 2 格(区域里面的 frame 是原样拷来的,不动);
			//    被切断的树、挂空的藤蔓、草在这一步按原版规则自己掉
			void Frame(int x, int y) { if (x > 1 && y > 1 && x < Main.maxTilesX - 2 && y < Main.maxTilesY - 2) { WorldGen.TileFrame(x, y, true); Framing.WallFrame(x, y, true); } }
			for (int x = x0 - 3; x <= x1 + 3; x++)
				for (int y = y0 - 3; y <= y1 + fillBelow + 1; y++)
				{
					bool edge = x <= x0 + 1 || x >= x1 - 1 || y <= y0 + 1 || y >= y1 - 1;
					if (edge) Frame(x, y);
				}
			// 树:区域外紧挨着的几列从上往下再查一遍(树干在外、树枝在里面被覆盖的情况)
			for (int x = x0 - 2; x <= x1 + 2; x++)
				if (x < x0 || x > x1)
					for (int y = y0 - 40; y <= y1 + 2; y++)
						if (y > 5 && Main.tile[x, y].HasTile && TileID.Sets.IsATreeTrunk[Main.tile[x, y].TileType]) WorldGen.TileFrame(x, y, true);

			// 8) 出生点
			string spawnNote = null;
			if (p.TryGetProperty("spawn", out var sp) && sp.ValueKind == JsonValueKind.Array && sp.GetArrayLength() == 2
				&& HttpParams.TryInt(sp[0], out long spx) && HttpParams.TryInt(sp[1], out long spy))
			{
				spawnNote = $"({Main.spawnTileX},{Main.spawnTileY}) → ({spx},{spy})";
				Main.spawnTileX = (int)spx; Main.spawnTileY = (int)spy;
			}

			Main.refreshMap = true;
			if (Main.netMode == NetmodeID.Server) NetMessage.SendTileSquare(-1, x0, y0, r.W, r.H);

			DiagLog.Write($"[region] 粘贴 → ({x0},{y0})-({x1},{y1}):箱子 {chestReport.Count - chestFail}/{chestReport.Count}、{itemStacks} 堆,补地基 {filled} 格,TE {teReport.Count}");
			return Ok(new
			{
				ok = chestFail == 0 && signsFail == 0 && r.Missing.Count == 0,
				rect = new[] { x0, y0, x1, y1 }, offset = new[] { dx, dy }, source_world = tag.GetString("world"),
				missing_mod_content = r.Missing, removed_in_target = removed,
				foundation_cells = filled, foundation_cols = fillCols.Count,
				chests = chestReport.Count - chestFail, chest_fail = chestFail, chest_item_stacks = itemStacks, chest_item_total = itemTotal,
				signs = signsOk, signs_fail = signsFail, tile_entities = teReport, spawn = spawnNote,
			});
		}

		// ---------- 核对 ----------
		static (int, string) Check(JsonElement p)
		{
			var r = Load(FilePath(S(p, "file", "region.tbr")), out string err);
			if (r == null) return Fail(err);
			Offset(p, r, out int dx, out int dy);
			int x0 = r.X0 + dx, y0 = r.Y0 + dy, x1 = x0 + r.W - 1, y1 = y0 + r.H - 1;

			// 逐格:先把文件那格解进一个临时格子再比。拿世界外的 (0,0) 格当临时格,比完放回
			Tile scratch = Main.tile[0, 0];
			var keep = new MemoryStream(); WriteCell(keep, scratch);
			byte[] keepBytes = keep.ToArray();
			// 比"有意义的"字段:普通方块(非 frameImportant)的 frame 和墙的 frame 不存盘,读档时按原版重新随机花纹,不算差异
			int same = 0, frameOnly = 0, diffInner = 0, diffEdge = 0;
			var samples = new List<string>();
			for (int i = 0; i < r.W; i++)
				for (int j = 0; j < r.H; j++)
				{
					Apply(r, i, j, scratch);
					Tile cur = Main.tile[x0 + i, y0 + j];
					var a = new MemoryStream(); WriteCell(a, scratch);
					var b = new MemoryStream(); WriteCell(b, cur);
					if (a.ToArray().AsSpan().SequenceEqual(b.ToArray())) { same++; continue; }
					if (Key(scratch) == Key(cur)) { frameOnly++; continue; }
					bool edge = i <= 1 || j <= 1 || i >= r.W - 2 || j >= r.H - 2;
					if (edge) diffEdge++; else diffInner++;
					if (samples.Count < 30)
						samples.Add($"{x0 + i},{y0 + j}{(edge ? "(边)" : "")}: 应 t{(scratch.HasTile ? scratch.TileType : -1)} f{scratch.TileFrameX},{scratch.TileFrameY} w{scratch.WallType} 实 t{(cur.HasTile ? cur.TileType : -1)} f{cur.TileFrameX},{cur.TileFrameY} w{cur.WallType}");
				}
			ReadCell(keepBytes, 0, scratch);

			// 箱子逐个比物品(类型、数量、词缀)
			var chestDiff = new List<string>();
			int chestsFound = 0, stacksExpected = 0, stacksFound = 0;
			foreach (var c in r.Tag.GetList<TagCompound>("chests"))
			{
				int cx = c.GetInt("x") + x0, cy = c.GetInt("y") + y0;
				int idx = Chest.FindChest(cx, cy);
				var items = c.GetList<TagCompound>("items"); var slots = c.GetList<int>("slots");
				stacksExpected += items.Count;
				if (idx < 0) { chestDiff.Add($"箱子 {cx},{cy} 不见了"); continue; }
				chestsFound++;
				var ch = Main.chest[idx];
				for (int k = 0; k < items.Count; k++)
				{
					var want = ItemIO.Load(items[k]);
					var got = ch.item[slots[k]];
					if (got != null && got.type == want.type && got.stack == want.stack && got.prefix == want.prefix) stacksFound++;
					else chestDiff.Add($"箱子 {cx},{cy} 格{slots[k]}: 应 {want.Name}×{want.stack} 实 {(got == null || got.IsAir ? "空" : got.Name + "×" + got.stack)}");
				}
				int extra = ch.item.Count(it => it != null && !it.IsAir) - items.Count;
				if (extra != 0) chestDiff.Add($"箱子 {cx},{cy} 多/少 {extra} 堆");
			}
			int signsFound = r.Tag.GetList<TagCompound>("signs").Count(s =>
			{
				int id = Sign.ReadSign(s.GetInt("x") + x0, s.GetInt("y") + y0, false);
				return id >= 0 && Main.sign[id].text == s.GetString("text");
			});
			int teFound = r.Tag.GetList<TagCompound>("tes").Count(e => TileEntity.ByPosition.ContainsKey(new Point16(e.GetInt("x") + x0, e.GetInt("y") + y0)));

			return Ok(new
			{
				ok = diffInner == 0 && chestDiff.Count == 0,
				rect = new[] { x0, y0, x1, y1 }, cells = r.W * r.H, same, frame_only = frameOnly, diff_inner = diffInner, diff_edge = diffEdge, diff_samples = samples,
				chests_expected = r.Tag.GetList<TagCompound>("chests").Count, chests_found = chestsFound,
				stacks_expected = stacksExpected, stacks_found = stacksFound, chest_diff = chestDiff.Take(40),
				signs_expected = r.Tag.GetList<TagCompound>("signs").Count, signs_found = signsFound,
				tes_expected = r.Tag.GetList<TagCompound>("tes").Count, tes_found = teFound,
				spawn = new[] { Main.spawnTileX, Main.spawnTileY },
				rooms = RoomList(x0, y0, x1, y1),
			});
		}

		static string Key(Tile t)
		{
			bool important = t.HasTile && Main.tileFrameImportant[t.TileType];
			return string.Join(",",
				t.HasTile ? t.TileType : -1, important ? t.TileFrameX : 0, important ? t.TileFrameY : 0, t.HasTile ? t.TileColor : 0,
				t.HasTile ? (int)t.BlockType : 0, t.HasActuator, t.IsActuated, t.IsTileInvisible, t.IsTileFullbright,
				t.WallType, t.WallType > 0 ? t.WallColor : 0, t.IsWallInvisible, t.IsWallFullbright,
				t.RedWire, t.BlueWire, t.GreenWire, t.YellowWire, t.LiquidAmount, t.LiquidAmount > 0 ? t.LiquidType : 0);
		}

		// ---------- 房间 ----------
		static List<object> RoomList(int x0, int y0, int x1, int y1)
		{
			var seen = new HashSet<(int, int, int, int)>();
			var list = new List<object>();
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
				{
					Tile t = Main.tile[x, y];
					if (t.WallType == 0 || t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) continue;
					bool shape = WorldGen.StartRoomCheck(x, y);
					var key = (WorldGen.roomX1, WorldGen.roomY1, WorldGen.roomX2, WorldGen.roomY2);
					if (!shape || seen.Contains(key)) continue;
					seen.Add(key);
					bool legal = Predicates.RoomLegal(x, y, out string why);
					list.Add(new { at = new[] { x, y }, room = new[] { key.Item1, key.Item2, key.Item3, key.Item4 }, legal, missing = why });
				}
			return list;
		}

		static (int, string) Rooms(JsonElement p)
		{
			int x0 = Int(p, "x0") ?? -1, y0 = Int(p, "y0") ?? -1, x1 = Int(p, "x1") ?? -1, y1 = Int(p, "y1") ?? -1;
			if (x0 < 1 || y0 < 1 || x1 < x0 || y1 < y0) return Fail("bad_rect");
			return Ok(new { ok = true, rooms = RoomList(x0, y0, x1, y1) });
		}
	}
}
