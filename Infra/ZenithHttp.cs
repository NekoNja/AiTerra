using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;

namespace AiTerra
{
	// 【/zenith_probe 天顶世界底数】(11-29,docs/ZENITH_ADAPT_20261129.md 第 0 期)。只读,不改世界。
	//   {}                    开关、各层分界行、出生点、人的位置/重力/群系高度、黑暗计时、饥饿 buff
	//   {"lava":true}         再按 50 行一段数岩浆/水格(每 4 列抽一列,大世界要几百毫秒)
	internal static class ZenithHttp
	{
		public static bool Handles(string path) => path is "/zenith_probe";

		static readonly JsonSerializerOptions J = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

		// 原版 Player.cs:23579-23599 的重力系数(remix 除数 /1、下限 0.1;原版 /6、下限 0.25)
		public static float GravityFactorAt(float tileY)
		{
			float n4 = Main.maxTilesX / 4200f; n4 *= n4;
			double div = Main.remixWorld ? Main.worldSurface / 1.0 : Main.worldSurface / 6.0;
			float f = (float)((tileY - (60f + 10f * n4)) / div);
			float lo = Main.remixWorld ? 0.1f : 0.25f;
			return Math.Clamp(f, lo, 1f);
		}

		// 重力回到 1 的那一行
		public static int FullGravityRow()
		{
			float n4 = Main.maxTilesX / 4200f; n4 *= n4;
			double div = Main.remixWorld ? Main.worldSurface : Main.worldSurface / 6.0;
			return (int)Math.Ceiling(60f + 10f * n4 + div);
		}

		public static (int, string) Dispatch(string path, string payload)
		{
			bool lava = false;
			bool? dark = null, hunger = null;
			string pet = null;
			int addBuff = 0, addTicks = 600;
			int? findX = null, findY = null;
			int clearBuff = 0;
			bool traps = false;
			int asciiX = 0, asciiY = 0;
			bool surface = false;
			int arenaX = -1, arenaBottom = -1, arenaW = 600, arenaH = 200;
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var r = doc.RootElement;
				if (r.ValueKind == JsonValueKind.Object)
				{
					lava = r.TryGetProperty("lava", out var l) && l.ValueKind == JsonValueKind.True;
					// 测试开关:{"dark_guard":false} {"hunger":false} 关掉保命看原版效果;{"pet":"bank"|"inv"} 把光宠物挪进存钱罐/背包
					if (r.TryGetProperty("dark_guard", out var d) && d.ValueKind is JsonValueKind.True or JsonValueKind.False) dark = d.GetBoolean();
					if (r.TryGetProperty("hunger", out var h) && h.ValueKind is JsonValueKind.True or JsonValueKind.False) hunger = h.GetBoolean();
					// {"god":true|false} 测试用无敌(11-30 主播"开无敌吧"):不吃伤害(不设岩浆免疫,寻路照常)。只在内存里,重开游戏就没了
					if (r.TryGetProperty("god", out var gv) && gv.ValueKind is JsonValueKind.True or JsonValueKind.False)
					{ ZenithGodPlayer.On = gv.GetBoolean(); DiagLog.Write($"[zenith] 测试无敌 {(ZenithGodPlayer.On ? "开" : "关")}"); }
					if (r.TryGetProperty("pet", out var pv) && pv.ValueKind == JsonValueKind.String) pet = pv.GetString();
					// {"add_buff":333,"ticks":600} 测试:直接加一个 buff(饥饿 333/334、鱼鳃 4)
					if (r.TryGetProperty("add_buff", out var ab) && ab.TryGetInt32(out int abv)) addBuff = abv;
					// {"clear_buff":357} 测试:清掉一个 buff(白龙光宠物这类模组光宠物的 buff 不跟宠物栏走)
					// {"traps":true} 全图数 TNT 桶/巨石/死人宝箱,拿第一个 TNT 桶旁边一格验 DigTable 判挖不动
					// {"ascii_x":25,"ascii_y":20} 全图文字缩略图:每块一个字符(^岩浆 ~水 h蜂蜜 S微光 空格=空气,其余按主要方块,图例见 AsciiLegend)
					if (r.TryGetProperty("ascii_x", out var ax) && ax.TryGetInt32(out int axv)) asciiX = axv;
					if (r.TryGetProperty("ascii_y", out var ay) && ay.TryGetInt32(out int ayv)) asciiY = ayv;
					// {"surface":true} 每 200 列一个:自动地表 v2 行、走廊老做法行
					// {"arena":{"x":3900,"bottom":1640,"w":600,"h":200}} 测试用,直接生成一座大战斗平台(层距 20)并登记,外圈两格实心封死(11-29 主播:调美杜莎用)
					if (r.TryGetProperty("arena", out var ar) && ar.ValueKind == JsonValueKind.Object)
					{
						if (ar.TryGetProperty("x", out var axv2) && axv2.TryGetInt32(out int a1)) arenaX = a1;
						if (ar.TryGetProperty("bottom", out var abtm) && abtm.TryGetInt32(out int a2)) arenaBottom = a2;
						if (ar.TryGetProperty("w", out var awv) && awv.TryGetInt32(out int a3)) arenaW = a3;
						if (ar.TryGetProperty("h", out var ahv) && ahv.TryGetInt32(out int a4)) arenaH = a4;
					}
					surface = r.TryGetProperty("surface", out var sf) && sf.ValueKind == JsonValueKind.True;
					traps = r.TryGetProperty("traps", out var tr) && tr.ValueKind == JsonValueKind.True;
					if (r.TryGetProperty("clear_buff", out var cb) && cb.TryGetInt32(out int cbv)) clearBuff = cbv;
					if (r.TryGetProperty("ticks", out var tk) && tk.TryGetInt32(out int tkv)) addTicks = tkv;
					// {"find_x":..,"find_y":..} 测试:找离这格最近、站得住、周围 4 格没液体、身后有墙(洞里)的格子,结果在 found
					if (r.TryGetProperty("find_x", out var fx) && fx.TryGetInt32(out int fxv)) findX = fxv;
					if (r.TryGetProperty("find_y", out var fy) && fy.TryGetInt32(out int fyv)) findY = fyv;
				}
			}
			catch { }
			if (Main.gameMenu) return (409, "{\"ok\":false,\"error\":\"not_in_world\"}");
			bool done = HttpServerSystem.OnMain(() =>
			{
				if (dark.HasValue) DarkGuard.Enabled = dark.Value;
				if (hunger.HasValue) Hunger.Enabled = hunger.Value;
				if (pet != null) MovePet(Main.LocalPlayer, pet);
				if (clearBuff > 0) { Main.LocalPlayer.ClearBuff(clearBuff); DiagLog.Write($"[zenith] 测试:清 buff {clearBuff}"); }
				if (addBuff > 0) { Main.LocalPlayer.AddBuff(addBuff, addTicks); DiagLog.Write($"[zenith] 测试:加 buff {addBuff} {addTicks} 帧"); }
				string arenaNote = arenaX > 0 && arenaBottom > 0 ? MakeArena(arenaX, arenaBottom, arenaW, arenaH) : null;
				string found = findX.HasValue && findY.HasValue ? FindOpen(findX.Value, findY.Value) : null;
				string pr = Probe(lava);
				if (asciiX >= 4 && asciiY >= 4) pr = pr.TrimEnd('}') + ",\"ascii\":" + JsonSerializer.Serialize(Ascii(asciiX, asciiY)) + ",\"ascii_legend\":" + JsonSerializer.Serialize(AsciiLegend, J) + "}";
				if (surface)
				{
					var v2 = global::AiTerra.Nav.Game.AutoSurface.Rows(0, Main.maxTilesX - 1, out long ms);
					var old = global::AiTerra.Nav.Game.CorridorField.AutoGroundLine(0, Main.maxTilesX / 200, 200);
					var cols = new List<string>();
					for (int i = 0; i * 200 + 100 < Main.maxTilesX; i++) cols.Add("[" + (i * 200 + 100) + "," + v2[i * 200 + 100] + "," + (i < old.Length ? old[i] : -2) + "," + global::AiTerra.Terrain.RemixLayers.FloorRow(i * 200 + 100) + "]");
					pr = pr.TrimEnd('}') + ",\"surface_cols\":[" + string.Join(",", cols) + "],\"surface_ms\":" + ms + "}";
				}
				if (traps) pr = pr.TrimEnd('}') + ",\"traps\":" + TrapScan() + "}";
				if (arenaNote != null) pr = pr.TrimEnd('}') + ",\"arena\":" + JsonSerializer.Serialize(arenaNote, J) + "}";
				return found == null ? pr : pr.TrimEnd('}') + ",\"found\":" + found + "}";
			}, out string body, timeoutMs: 8000);
			return done ? (200, body) : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}

		const string AsciiLegend = "^岩浆 ~水 h蜂蜜 S微光 空格空气 #石/土 g草(森林) j丛林 m蘑菇 c猩红 e腐化 H神圣 a灰烬/狱石 d沙 i雪冰 b蜂巢 D地牢砖 w木/生命木 o矿/宝石 x其它方块";
		static char Group(int t)
		{
			switch (t)
			{
				case TileID.Grass: return 'g';
				case TileID.JungleGrass: case TileID.Mud: return 'j';
				case TileID.MushroomGrass: return 'm';
				case TileID.CrimsonGrass: case TileID.Crimstone: case TileID.CrimsonHardenedSand: case TileID.CrimsonSandstone: case TileID.FleshIce: case TileID.Crimsand: return 'c';
				case TileID.CorruptGrass: case TileID.Ebonstone: case TileID.Ebonsand: case TileID.CorruptHardenedSand: case TileID.CorruptSandstone: case TileID.CorruptIce: return 'e';
				case TileID.HallowedGrass: case TileID.Pearlstone: case TileID.Pearlsand: case TileID.HallowHardenedSand: case TileID.HallowSandstone: case TileID.HallowedIce: return 'H';
				case TileID.Ash: case TileID.Hellstone: case TileID.AshGrass: return 'a';
				case TileID.Sand: case TileID.HardenedSand: case TileID.Sandstone: return 'd';
				case TileID.SnowBlock: case TileID.IceBlock: return 'i';
				case TileID.Hive: case TileID.CrispyHoneyBlock: case TileID.HoneyBlock: return 'b';
				case TileID.Stone: case TileID.Dirt: case TileID.ClayBlock: case TileID.Silt: case TileID.Slush: case TileID.Granite: case TileID.Marble: return '#';
				case TileID.WoodBlock: case TileID.LivingWood: case TileID.LeafBlock: case TileID.LivingMahogany: case TileID.LivingMahoganyLeaves: return 'w';
			}
			if (Main.tileDungeon[t]) return 'D';
			if (TileID.Sets.Ore[t] || Main.tileSpelunker[t]) return 'o';
			return 'x';
		}

		static string Ascii(int sx, int sy)
		{
			var sb = new System.Text.StringBuilder();
			var cnt = new Dictionary<char, int>();
			for (int y0 = 0; y0 < Main.maxTilesY; y0 += sy)
			{
				sb.Append((y0).ToString().PadLeft(4)).Append(' ');
				for (int x0 = 0; x0 < Main.maxTilesX; x0 += sx)
				{
					int air = 0, lava = 0, water = 0, honey = 0, shim = 0, n = 0;
					cnt.Clear();
					for (int y = y0; y < Math.Min(Main.maxTilesY, y0 + sy); y += 2)
						for (int x = x0; x < Math.Min(Main.maxTilesX, x0 + sx); x += 2)
						{
							n++;
							var t = Main.tile[x, y];
							if (t.LiquidAmount > 64)
							{
								if (t.LiquidType == LiquidID.Lava) lava++; else if (t.LiquidType == LiquidID.Water) water++; else if (t.LiquidType == LiquidID.Honey) honey++; else shim++;
							}
							if (!t.HasTile || !Main.tileSolid[t.TileType]) { air++; continue; }
							char g = Group(t.TileType);
							cnt[g] = cnt.GetValueOrDefault(g) + 1;
						}
					char c;
					if (lava * 8 > n) c = '^';
					else if (shim * 10 > n) c = 'S';
					else if (honey * 4 > n) c = 'h';
					else if (water * 3 > n) c = '~';
					else if (air * 10 > n * 7) c = ' ';
					else c = cnt.Count == 0 ? ' ' : cnt.OrderByDescending(kv => kv.Value).First().Key;
					sb.Append(c);
				}
				sb.Append('\n');
			}
			return sb.ToString();
		}

		// 测试用:直接改格子生成一座大战斗平台(Blueprints.BigArena,层距 20)。内部清空(方块/墙/液体),中线一列挂绳,
		// 每 20 行一层木平台(中线那格是绳),底边一行灰砖地板;外圈 2 格灰砖封死(顶、底、左右)。登记成建好的场地,/arena_go、召唤地点、走位场地框都认
		static string MakeArena(int cx, int bottom, int w, int h)
		{
			if (Main.netMode != NetmodeID.SinglePlayer) return "只在单人测试档用";
			int gap = Arena.Spec(Blueprints.BigArena).gap;
			int layers = System.Math.Max(1, h / gap);
			int left = cx - w / 2, right = left + w - 1, top = bottom - h + 1;
			if (left < 45 || right > Main.maxTilesX - 45 || top < 45 || bottom > Main.maxTilesY - 45) return "超出世界边界";
			const int Shell = 2;
			ushort brick = TileID.GrayBrick;
			for (int x = left - Shell; x <= right + Shell; x++)
				for (int y = top - Shell; y <= bottom + Shell; y++)
				{
					var t = Main.tile[x, y];
					t.ClearEverything();
					bool shell = x < left || x > right || y < top || y > bottom;
					if (shell || y == bottom) { t.HasTile = true; t.TileType = brick; continue; }
					if (x == cx) { t.HasTile = true; t.TileType = TileID.Rope; continue; }
					int d = bottom - y;
					if (d > 0 && d % gap == 0 && d / gap < layers) { t.HasTile = true; t.TileType = TileID.Platforms; }
				}
			WorldGen.RangeFrame(left - Shell - 1, top - Shell - 1, right + Shell + 1, bottom + Shell + 1);
			var b = new Blueprint
			{
				Kind = Blueprints.BigArena, X = cx, Y = bottom - h / 2, Size = layers, Count = 1 | 2 | 8 | 32,
				Left = left, Right = right, Top = top, Bottom = bottom, Finished = true,
			};
			b.StandX = cx + 2; b.StandY = Arena.LayerRow(b, Arena.MidLayer(b)) - 1;
			Blueprints.Add(b);
			string note = $"{Arena.Name(b)}:x {left}~{right},y {top}~{bottom},{layers} 层(层距 {gap}),站位({b.StandX},{b.StandY}),外圈 {Shell} 格灰砖";
			DiagLog.Write("[zenith] 测试:直接生成 " + note);
			return note;
		}

		static string TrapScan()
		{
			int tnt = 0, boulder = 0, dmc = 0; int fx = -1, fy = -1;
			for (int x = 0; x < Main.maxTilesX; x++)
				for (int y = 0; y < Main.maxTilesY; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile) continue;
					if (t.TileType == TileID.TNTBarrel) { tnt++; if (fx < 0) { fx = x; fy = y; } }
					else if (DigTable.IsBoulder(t.TileType) && t.TileFrameX % 36 == 0 && t.TileFrameY % 36 == 0) boulder++;
					else if (t.TileType == TileID.Containers2 && t.TileFrameX % 36 == 0 && t.TileFrameY % 36 == 0 && WorldGen.IsChestRigged(x, y)) dmc++;
				}
			string near = "null";
			if (fx >= 0)
			{
				var cells = new List<string>();
				foreach (var (dx, dy) in new[] { (0, 1), (1, 0), (-1, 0), (2, 1), (3, 1) })
				{
					int x = fx + dx, y = fy + dy;
					if (!Predicates.InBounds(x, y)) continue;
					var t = Main.tile[x, y];
					cells.Add("{\"x\":" + x + ",\"y\":" + y + ",\"tile\":" + (t.HasTile ? t.TileType : -1) + ",\"trap_cell\":" + (DigTable.TrapCell(x, y) ? "true" : "false") + ",\"cost\":" + DigTable.CostFrames(x, y) + "}");
				}
				near = "[" + string.Join(",", cells) + "]";
			}
			return "{\"tnt_tiles\":" + tnt + ",\"boulders\":" + boulder + ",\"dead_mans_chests\":" + dmc + ",\"first_tnt\":[" + fx + "," + fy + "],\"near_first_tnt\":" + near + "}";
		}

		static string FindOpen(int x0, int y0)
		{
			for (int r = 0; r <= 80; r++)
				for (int dx = -r; dx <= r; dx++)
					for (int dy = -r; dy <= r; dy++)
					{
						if (System.Math.Max(System.Math.Abs(dx), System.Math.Abs(dy)) != r) continue;
						int x = x0 + dx, y = y0 + dy;
						if (!Predicates.CanStand(x, y) || Main.tile[x, y].WallType == 0) continue;
						bool wet = false;
						for (int a = -4; a <= 4 && !wet; a++) for (int b = -4; b <= 4 && !wet; b++) if (Predicates.InBounds(x + a, y + b) && Main.tile[x + a, y + b].LiquidAmount > 0) wet = true;
						if (!wet) return "[" + x + "," + y + "]";
					}
			return "null";
		}

		static void MovePet(Player p, string where)
		{
			var pet = p.miscEquips[1];
			if (pet == null || pet.IsAir) return;
			Item[] dst = where == "bank" ? p.bank.item : p.inventory;
			int n = where == "bank" ? dst.Length : 50;
			for (int i = 0; i < n; i++)
				if (dst[i] == null || dst[i].IsAir) { dst[i] = pet; p.miscEquips[1] = new Item(); DiagLog.Write($"[zenith] 测试:光宠物 {pet.Name} 挪进{(where == "bank" ? "存钱罐" : "背包")}第{i}格"); return; }
		}

		static string Probe(bool lava)
		{
			var p = Main.LocalPlayer;
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			var c = Lighting.GetColor(px, py).ToVector3();
			var buffs = new List<object>();
			for (int i = 0; i < Player.MaxBuffs; i++)
				if (p.buffType[i] > 0 && p.buffTime[i] > 0 && (BuffID.Sets.IsFedState[p.buffType[i]] || p.buffType[i] is BuffID.Shine or BuffID.Gills or BuffID.NightOwl))
					buffs.Add(new { id = p.buffType[i], name = Lang.GetBuffName(p.buffType[i]), ticks = p.buffTime[i] });
			object lavaBands = null;
			if (lava)
			{
				var bands = new List<object>();
				for (int y0 = 0; y0 < Main.maxTilesY; y0 += 50)
				{
					int lv = 0, wt = 0, hn = 0, sh = 0;
					for (int y = y0; y < Math.Min(Main.maxTilesY, y0 + 50); y++)
						for (int x = 0; x < Main.maxTilesX; x += 4)
						{
							var t = Main.tile[x, y];
							if (t.LiquidAmount == 0) continue;
							switch (t.LiquidType)
							{
								case LiquidID.Lava: lv++; break;
								case LiquidID.Water: wt++; break;
								case LiquidID.Honey: hn++; break;
								default: sh++; break;
							}
						}
					bands.Add(new { y0, lava = lv, water = wt, honey = hn, shimmer = sh });
				}
				lavaBands = bands;
			}
			return JsonSerializer.Serialize(new
			{
				ok = true,
				world = Main.worldName,
				flags = new
				{
					zenith = Main.zenithWorld, ftw = Main.getGoodWorld, remix = Main.remixWorld, drunk = Main.drunkWorld,
					bees = Main.notTheBeesWorld, no_traps = Main.noTrapsWorld, tenth = Main.tenthAnniversaryWorld,
					dont_starve = Main.dontStarveWorld, game_mode = Main.GameMode, master = Main.masterMode, expert = Main.expertMode,
					crimson = WorldGen.crimson,
				},
				layers = new
				{
					max_x = Main.maxTilesX, max_y = Main.maxTilesY,
					world_surface = Main.worldSurface, rock_layer = Main.rockLayer, underworld = Main.UnderworldLayer,
					top_death_row = (640f + 16f - p.height) / 16f,
					full_gravity_row = FullGravityRow(),
				},
				spawn = new { x = Main.spawnTileX, y = Main.spawnTileY },
				player = new
				{
					x = px, y = py, gravity = p.gravity, gravity_factor = GravityFactorAt(p.position.Y / 16f),
					life = p.statLife, life_max = p.statLifeMax2,
					// 机器人跳跃表用的重力(NavSnapshot.SkyGravity × 原版基础)和顶上 30 行的寻路格是不是墙(颠倒世界即死线)
					nav_gravity = global::AiTerra.Nav.Game.NavSnapshot.ProfileOf(p).Gravity,
					ceiling_wall_row30 = global::AiTerra.Nav.Game.NavSnapshot.CellAt(px, 30).Flags.ToString(),
					remix_floor_here = global::AiTerra.Terrain.RemixLayers.FloorRow(px),
					grav_dir = p.gravDir, forced_gravity = p.forcedGravity, brain_of_gravity = NPC.brainOfGravity, mech_queen = NPC.mechQueen,
					reflect = ReflectGuard.StatusJson(),
					overworld = p.ZoneOverworldHeight, dirt = p.ZoneDirtLayerHeight, rock = p.ZoneRockLayerHeight, underworld = p.ZoneUnderworldHeight,
					sky = p.ZoneSkyHeight, forest = p.ZoneForest, jungle = p.ZoneJungle, corrupt = p.ZoneCorrupt, crimson = p.ZoneCrimson, hallow = p.ZoneHallow,
					wet = p.wet, gills = p.gills, light_pet = p.miscEquips[1]?.IsAir == false ? p.miscEquips[1].Name : null,
				},
				darkness = new
				{
					light_center = c.Length(), safe = c.Length() >= 0.1f,
					timer = DontStarveDarknessDamageDealer.darknessTimer, hit_timer = DontStarveDarknessDamageDealer.darknessHitTimer,
				},
				fed = buffs,
				day = Main.dayTime, time = Main.time, is_it_day = Main.IsItDay(),
				liquid_bands_step4 = lavaBands,
			}, J);
		}
	}
}
