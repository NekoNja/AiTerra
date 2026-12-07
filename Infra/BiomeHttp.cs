using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using C = AiTerra.BiomeRules.C;

namespace AiTerra
{
	// 人造群系(11-18):/biome_rules 规则表、/biome_scan 数一个点、/biome_plan 规划(+找点)、/biome_build 执行
	internal static class BiomeHttp
	{
		public static bool Handles(string path) =>
			path is "/biome_rules" or "/biome_scan" or "/biome_plan" or "/biome_build" or "/biome_build_status" or "/biome_build_stop";

		static readonly JsonSerializerOptions J = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, J));
		static (int, string) Fail(string why, int status = 409, object detail = null) =>
			(status, JsonSerializer.Serialize(new { ok = false, accepted = false, error = why, reason = why, detail }, J));

		static (int Status, string Body) Game(Func<(int Status, string Body)> work, int ms = 2500) =>
			HttpServerSystem.OnMain(work, out var result, timeoutMs: ms) ? result : Day2Http.Fail("game_busy", 503);

		static long? Number(JsonElement obj, string key)
		{
			if (!obj.TryGetProperty(key, out var n) || n.ValueKind == JsonValueKind.Null) return null;
			if (!HttpParams.TryInt(n, out long value)) throw new ArgumentException(key + " must be an integer");
			return value;
		}
		static double? Dbl(JsonElement obj, string key) =>
			obj.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number ? n.GetDouble() : null;
		static bool? Bool(JsonElement obj, string key) =>
			obj.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
		static string Text(JsonElement obj, string key) =>
			obj.TryGetProperty(key, out var s) ? HttpParams.AsText(s) ?? "" : "";

		static BiomeBuild.Opts OptsOf(JsonElement obj) => new()
		{
			Margin = Math.Clamp(Dbl(obj, "margin") ?? 0.15, 0, 1),
			MaxLayers = (int)Math.Clamp(Number(obj, "max_layers") ?? 4, 1, 10),
			MaxWidth = (int)Math.Clamp(Number(obj, "max_width") ?? 0, 0, 400),
			Spray = Bool(obj, "spray") ?? true,
			Place = Bool(obj, "place") ?? true,
		};

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var obj = doc.RootElement;
				if (obj.ValueKind != JsonValueKind.Object) return Fail("bad_request", 400);

				if (path == "/biome_rules") return Game(Rules, 5000);
				if (path == "/biome_build_status") return Game(() => Ok(BiomeBuild.StatusDict()));
				if (path == "/biome_build_stop") return Game(() => { BiomeBuild.Stop(); return Ok(BiomeBuild.StatusDict()); });

				// 数一个点:不给 x/y 就是人现在站的地方,同时报游戏里实际的数和 Zone,用来核对规则表
				if (path == "/biome_scan")
				{
					int? x = (int?)Number(obj, "x"), y = (int?)Number(obj, "y");
					return Game(() =>
					{
						var p = Main.LocalPlayer;
						if (Main.gameMenu || p == null || !p.active) return Fail("no_player");
						bool here = !x.HasValue;
						int cx = x ?? (int)(p.Center.X / 16f), cy = y ?? (int)(p.Center.Y / 16f);
						var raw = BiomeRules.RawAt(cx, cy);
						var net = BiomeRules.NetOf(raw);
						var r = BiomeRules.ScanRect(cx, cy);
						var d = new Dictionary<string, object>
						{
							["center"] = new[] { cx, cy },
							["scan"] = new { x1 = r.Left, x2 = r.Right - 1, y1 = r.Top, y2 = r.Bottom - 1, w = Main.buffScanAreaWidth, h = Main.buffScanAreaHeight },
							["biomes"] = Enumerable.Range(0, BiomeRules.N).ToDictionary(i => BiomeRules.Keys[i], i => (object)new { raw = raw[i], net = net[i], threshold = BiomeRules.Threshold((C)i), enough = net[i] >= BiomeRules.Threshold((C)i) }),
							["surface"] = cy < Main.worldSurface,
							["ug_desert_wall"] = BiomeRules.UgDesertWall(Main.tile[cx, cy].WallType),
						};
						if (here)
						{
							var live = BiomeRules.LiveNet();
							var z = BiomeRules.LiveZones(p);
							d["game"] = Enumerable.Range(0, BiomeRules.N).ToDictionary(i => BiomeRules.Keys[i], i => (object)new { count = live[i], zone = z[i] });
							d["zone_ug_desert"] = p.ZoneUndergroundDesert;
							d["calc_matches_game"] = Enumerable.Range(0, BiomeRules.N).All(i => live[i] == net[i]);
						}
						return Ok(d);
					}, 5000);
				}

				if (path == "/biome_plan" || path == "/biome_build")
				{
					string target = Text(obj, "target");
					int? x = (int?)Number(obj, "x"), y = (int?)Number(obj, "y");
					var o = OptsOf(obj);
					bool search = Bool(obj, "search") ?? false;
					int radius = (int)(Number(obj, "radius") ?? 500);
					bool partial = Bool(obj, "partial") ?? false;
					bool cells = Bool(obj, "cells") ?? false;
					int seconds = (int)(Number(obj, "seconds") ?? 900);
					return Game(() =>
					{
						var p = Main.LocalPlayer;
						if (Main.gameMenu || p == null || !p.active || p.dead) return Fail("no_player");
						var t = BiomeRules.Parse(target, out string why);
						if (t == null) return Fail(why, 400);
						int px = (int)(p.Center.X / 16f), py = (int)((p.position.Y + p.height) / 16f);
						var pl = BiomeBuild.Make(t, x ?? px, y, o, out why);
						if (pl == null) return Fail(why);
						var d = BiomeBuild.PlanDict(pl, cells);
						if (search || (!pl.Enough && path == "/biome_plan"))
							d["better_spots"] = BiomeBuild.Search(t, x ?? px, y ?? py, radius, o);
						if (path == "/biome_plan") return Ok(d);
						if (!BiomeBuild.Start(pl, o, partial, seconds, out why)) return Fail(why, 409, d);
						d["ok"] = true; d["accepted"] = true; d["note"] = "poll /biome_build_status,结束有 task_done(task=biome_build)";
						return Ok(d);
					}, 8000);
				}
				return Fail("unknown", 404);
			}
			catch (ArgumentException e) { return Fail(e.Message, 400); }
			catch (JsonException e) { return Fail("bad_json: " + e.Message, 400); }
		}

		// 规则表:阈值、扫描框、每种群系哪些方块算几格、能传染的方块、溶液转化、商店来源。全是运行时从原版表里读的
		static (int, string) Rules()
		{
			var comps = new Dictionary<string, object>();
			for (int i = 0; i < BiomeRules.N; i++)
			{
				var w = BiomeRules.Weights((C)i);
				var tiles = new List<object>();
				for (int t = 0; t < w.Length; t++)
					if (w[t] != 0) tiles.Add(new { tile = t, name = BiomeRules.TileName(t), weight = w[t], item = BiomeRules.ItemForTile(t) });
				comps[BiomeRules.Keys[i]] = new { name = BiomeRules.Names[i], zone = BiomeRules.ZoneNames[i], threshold = BiomeRules.Threshold((C)i), tiles };
			}
			var infect = new List<string>();
			for (int t = 0; t < TileID.Sets.Infectable.Length; t++) if (TileID.Sets.Infectable[t]) infect.Add($"{t}:{BiomeRules.TileName(t)}");
			var ugWalls = new List<string>();
			for (int w = 1; w < WallID.Sets.Conversion.Sandstone.Length; w++)
				if (BiomeRules.UgDesertWall(w))
				{
					var items = new List<string>();
					for (int i = 1; i < ItemID.Count; i++)
						if (ContentSamples.ItemsByType.TryGetValue(i, out var it) && it.createWall == w) items.Add($"{i}:{it.Name}");
					ugWalls.Add($"{w}:{WallID.Search.GetName(w)} 物品[{string.Join(",", items)}]");
				}
			var conv = new List<string>();
			foreach (var into in new[] { C.Corrupt, C.Crimson, C.Hallow })
				foreach (int from in new int[] { TileID.Grass, TileID.Stone, TileID.Sand, TileID.IceBlock, TileID.Sandstone, TileID.HardenedSand, TileID.JungleGrass, TileID.Ebonsand, TileID.Pearlsand })
				{
					int to = BiomeRules.Converted(from, into);
					if (to >= 0) conv.Add($"{BiomeRules.Names[(int)into]}:{BiomeRules.TileName(from)}→{BiomeRules.TileName(to)}");
				}
			var sources = new int[] { ItemID.MushroomGrassSeeds, ItemID.JungleGrassSeeds, ItemID.HallowedSeeds, ItemID.CorruptSeeds, ItemID.CrimsonSeeds, ItemID.PurpleSolution, ItemID.RedSolution, ItemID.BlueSolution, ItemID.GreenSolution, ItemID.DarkBlueSolution, ItemID.Clentaminator }
				.Concat(BiomeRules.KnownBlocks).ToDictionary(i => $"{i}:{BiomeRules.ItemName(i)}", i => BiomeRules.Source(i));
			return Ok(new
			{
				scan_area = new { w = Main.buffScanAreaWidth, h = Main.buffScanAreaHeight, centered_on = "玩家 Center 所在格" },
				cancel_rule = "神圣=神圣-腐化-猩红;腐化=腐化-神圣;猩红=猩红-神圣(都用抵消前的数,<0 归 0)。腐化和猩红不互相抵消",
				comps,
				ug_desert = "ZoneDesert 且人 Center 那格背景墙是下面这些(原生沙岩/硬化沙墙)",
				ug_desert_walls = ugWalls,
				spread = new
				{
					hardmode = Main.hardMode, allowed = WorldGen.AllowedToSpreadInfections, plantera_half = NPC.downedPlantBoss,
					rule = "困难模式每块邪恶/神圣方块随机挑 ±3 格内一格,是 Infectable 就转;附近有叶绿矿不转。隔离带 3 格宽",
					infectable = infect,
				},
				spray_conversion = conv,
				sources,
				world = new { crimson = WorldGen.crimson, drunk = Main.drunkWorld, remix = Main.remixWorld, world_surface = (int)Main.worldSurface },
			});
		}
	}
}
