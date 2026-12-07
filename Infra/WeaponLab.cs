using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【武器实验室,测试用,等于作弊】(11-22 Port145 新武器适配)。只在单机测试世界用。
	//   /weapon_lab {"op":"dummy","npc":"Zombie","dx":12,"dy":0,"life":100000,"defense":-1,"harmless":true,"count":1}
	//        在人旁边放靶子:定在原地不动(每帧拉回)、血量改大、harmless 时不碰伤。count>1 时竖着/横着排开(spread 格)
	//   /weapon_lab {"op":"clear"}  删掉靶子
	//   /weapon_lab {"op":"reset"}  伤害统计清零(从现在开始算)
	//   /weapon_lab {"op":"stats"}  从 reset 到现在打在靶子上的伤害:按来源(物品/弹幕)分,秒伤;还有手上拿过哪些、召唤物格数
	//   /weapon_lab {"op":"classify","items":["Port145/CobWhip",...]}  自动战斗怎么认这些东西(召唤杖/哨兵/鞭子/穿墙补刀/引导...)
	public class WeaponLab : GlobalNPC
	{
		public static bool Handles(string path) => path is "/weapon_lab";

		static readonly HashSet<int> _dummies = new();
		static readonly Dictionary<int, Vector2> _anchor = new();
		static readonly Dictionary<string, (long dmg, int hits)> _by = new();
		static readonly Dictionary<string, int> _held = new();
		static uint _start;
		static long _total;
		static float _maxSlots;

		public override bool InstancePerEntity => false;

		public override void PostAI(NPC npc)
		{
			if (!_dummies.Contains(npc.whoAmI)) return;
			if (!npc.active) { _dummies.Remove(npc.whoAmI); return; }
			if (_anchor.TryGetValue(npc.whoAmI, out var a)) { npc.Center = a; npc.velocity = Vector2.Zero; }
			if (npc.life < npc.lifeMax / 2) npc.life = npc.lifeMax;
			npc.timeLeft = NPC.activeTime;
		}

		// 11-22 主播:"能把随机数固定吗,然后取消暴击"。打在靶子上的不浮动、不暴击(只管靶子)
		public static bool Fair = true;
		public override void ModifyHitByItem(NPC npc, Player player, Item item, ref NPC.HitModifiers modifiers) { if (Fair && _dummies.Contains(npc.whoAmI)) { modifiers.DamageVariationScale *= 0f; modifiers.DisableCrit(); } }
		public override void ModifyHitByProjectile(NPC npc, Projectile projectile, ref NPC.HitModifiers modifiers) { if (Fair && _dummies.Contains(npc.whoAmI)) { modifiers.DamageVariationScale *= 0f; modifiers.DisableCrit(); } }

		public override bool CanHitPlayer(NPC npc, Player target, ref int cooldownSlot) => !(_dummies.Contains(npc.whoAmI) && _harmless);
		static bool _harmless = true;

		static void Add(string key, int dmg)
		{
			_by.TryGetValue(key, out var v);
			_by[key] = (v.dmg + dmg, v.hits + 1);
			_total += dmg;
		}

		public override void OnHitByItem(NPC npc, Player player, Item item, NPC.HitInfo hit, int damageDone)
		{
			if (!(_all || _dummies.Contains(npc.whoAmI)) || player.whoAmI != Main.myPlayer) return;
			Add("item:" + item.Name, damageDone);
		}

		public override void OnHitByProjectile(NPC npc, Projectile projectile, NPC.HitInfo hit, int damageDone)
		{
			if (projectile.owner == Main.myPlayer && ProjectileID.Sets.IsAWhip[projectile.type] && _swingLive.TryGetValue(projectile.whoAmI, out bool hitAlready) && !hitAlready) { _swingLive[projectile.whoAmI] = true; _swingsHit++; }
			if (!(_all || _dummies.Contains(npc.whoAmI)) || projectile.owner != Main.myPlayer) return;
			string kind = projectile.minion ? "minion" : projectile.sentry ? "sentry" : ProjectileID.Sets.MinionShot[projectile.type] ? "minionshot" : ProjectileID.Sets.SentryShot[projectile.type] ? "sentryshot" : ProjectileID.Sets.IsAWhip[projectile.type] ? "whip" : "proj";
			Add(kind + ":" + projectile.Name, damageDone);
			// 鞭子:记打中时人和靶子碰撞箱之间隔多远(最远那下≈真射程)
			if (kind == "whip")
			{
				var p = Main.player[projectile.owner];
				float g = WeaponRotation.Gap(p, npc);
				string k = projectile.Name;
				_whipGap[k] = Math.Max(_whipGap.TryGetValue(k, out float old) ? old : 0f, g);
			}
		}

		static readonly Dictionary<string, float> _whipGap = new();
		static Vector2? _root;
		static bool _god;
		static bool _all;
		static int _swings, _swingsHit;
		static readonly Dictionary<int, bool> _swingLive = new();
		public class LabProj : GlobalProjectile
		{
			public override void OnSpawn(Projectile projectile, Terraria.DataStructures.IEntitySource source)
			{
				if (projectile.owner == Main.myPlayer && ProjectileID.Sets.IsAWhip[projectile.type]) { _swings++; _swingLive[projectile.whoAmI] = false; }
			}
		}

		// 有靶子时不刷新怪(白天史莱姆会把人引走)
		public override void EditSpawnRate(Player player, ref int spawnRate, ref int maxSpawns)
		{
			if (_dummies.Count > 0) { maxSpawns = 0; spawnRate = int.MaxValue; }
		}

		public class LabSystem : ModSystem
		{
			public override void PostUpdateEverything()
			{
				if (Main.dedServ || (_dummies.Count == 0 && !_all)) return;
				var p = Main.LocalPlayer;
				if (p == null || !p.active) return;
				if (p.itemAnimation > 0 && !p.HeldItem.IsAir)
				{
					string k = p.HeldItem.Name;
					_held[k] = (_held.TryGetValue(k, out int n) ? n : 0) + 1;
				}
				_maxSlots = Math.Max(_maxSlots, p.slotsMinions);
			}

			public override void PostUpdatePlayers()
			{
				if (_root is Vector2 at && Main.LocalPlayer?.active == true) { Main.LocalPlayer.position = at; Main.LocalPlayer.velocity = Vector2.Zero; }
				// 测狩猎/寻路(11-23):每帧补满血和气,人不死、不触发氧气保护;挨打照样被击退
				if (_god && Main.LocalPlayer is { active: true, dead: false } gp) { gp.statLife = gp.statLifeMax2; gp.breath = gp.breathMax; }
			}

			public override void OnWorldUnload() { _dummies.Clear(); _anchor.Clear(); }
		}

		static readonly JsonSerializerOptions J = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
		static (int, string) Ok(object o) => (200, JsonSerializer.Serialize(o, J));
		static (int, string) Fail(string why, int status = 400) => (status, JsonSerializer.Serialize(new { ok = false, error = why }, J));

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement.Clone();
				string op = o.TryGetProperty("op", out var v) ? v.GetString() : "stats";
				return HttpServerSystem.OnMain(() => Run(op, o), out var result, timeoutMs: 3000) ? result : Fail("game_busy", 503);
			}
			catch (Exception e) { return Fail("bad_request: " + e.Message); }
		}

		static void KillMinions(Player p)
		{
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr.active && pr.owner == p.whoAmI && (pr.minion || pr.sentry)) pr.Kill();
			}
		}

		static int Num(JsonElement o, string k, int d) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : d;
		static string Str(JsonElement o, string k) => o.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : null;

		static (int, string) Run(string op, JsonElement o)
		{
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active) return Fail("no_player", 409);
			switch (op)
			{
				case "dummy":
				{
					if (Main.netMode != NetmodeID.SinglePlayer) return Fail("singleplayer_only", 409);
					string name = Str(o, "npc") ?? "Zombie";
					int type = int.TryParse(name, out int id) ? id : NPCID.Search.TryGetId(name, out id) ? id : 0;
					if (type <= 0) return Fail("unknown_npc");
					int dx = Num(o, "dx", 12), dy = Num(o, "dy", 0), life = Num(o, "life", 100000), def = Num(o, "defense", -1), count = Math.Clamp(Num(o, "count", 1), 1, 10), spread = Num(o, "spread", 3);
					bool vertical = Str(o, "dir") == "v";
					_harmless = !(o.TryGetProperty("harmless", out var h) && h.ValueKind == JsonValueKind.False);
					var list = new List<object>();
					// 先清掉画面附近别的敌怪(不算城镇 NPC、boss)
					for (int i = 0; i < Main.maxNPCs; i++)
					{
						var on = Main.npc[i];
						if (on.active && !on.townNPC && !on.friendly && !on.boss && !_dummies.Contains(i) && Vector2.Distance(on.Center, p.Center) < 2000f) on.active = false;
					}
					for (int k = 0; k < count; k++)
					{
						var at = p.Center + new Vector2((dx + (vertical ? 0 : k * spread)) * 16f, (dy + (vertical ? -k * spread : 0)) * 16f);
						int i = NPC.NewNPC(p.GetSource_Misc("weapon_lab"), (int)at.X, (int)at.Y, type);
						if (i < 0 || i >= Main.maxNPCs) continue;
						var n = Main.npc[i];
						n.lifeMax = n.life = life;
						if (def >= 0) n.defense = n.defDefense = def;
						n.Center = at;
						_dummies.Add(i); _anchor[i] = at;
						list.Add(new { index = i, name = n.TypeName, cell = new[] { (int)(at.X / 16), (int)(at.Y / 16) }, life, defense = n.defense });
					}
					return Ok(new { ok = true, dummies = list });
				}
				case "hotbar":
				{
					// {"op":"hotbar","items":["Port145/CobWhip",...]}:快捷栏 0~9 换成这几样(其余清空),召唤物/哨兵全收掉,血蓝补满
					var names = new List<string>();
					if (o.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
						foreach (var e in arr.EnumerateArray()) names.Add(e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString());
					var got = new List<string>();
					for (int i = 0; i < 10; i++) p.inventory[i] = new Item();
					for (int i = 0; i < names.Count && i < 10; i++)
					{
						int t = int.TryParse(names[i], out int n) ? n : HttpServerSystem.ResolveItemNamePublic(names[i]);
						if (t <= 0) { got.Add("?" + names[i]); continue; }
						p.inventory[i] = new Item(t);
						got.Add(p.inventory[i].Name);
					}
					p.selectedItem = 0;
					KillMinions(p);
					p.statLife = p.statLifeMax2; p.statMana = p.statManaMax2;
					return Ok(new { ok = true, hotbar = got });
				}
				case "inv":
				{
					// {"op":"inv","items":["FlinxStaff","LesserManaPotion*20"]}:背包 10~ 起放这几样("名字*数量"),其余背包格不动
					var got = new List<string>();
					int at = 10;
					if (o.TryGetProperty("items", out var iarr) && iarr.ValueKind == JsonValueKind.Array)
						foreach (var e in iarr.EnumerateArray())
						{
							string s = e.GetString() ?? ""; int stack = 1, star = s.LastIndexOf('*');
							if (star > 0 && int.TryParse(s[(star + 1)..], out int st)) { stack = st; s = s[..star]; }
							int t = int.TryParse(s, out int n) ? n : HttpServerSystem.ResolveItemNamePublic(s);
							if (t <= 0 || at >= 50) { got.Add("?" + s); continue; }
							p.inventory[at] = new Item(t); p.inventory[at].stack = Math.Min(stack, p.inventory[at].maxStack);
							got.Add($"{at}:{p.inventory[at].Name}x{p.inventory[at].stack}"); at++;
						}
					return Ok(new { ok = true, inv = got });
				}
				case "strip":
				{
					// 测走位边界(11-23):{"op":"strip","half":20,"layers":3,"gap":11,"clear":40,"water":0}
					// 以人脚下那行为最上层,往下每 gap 行一层木平台(宽 2*half+1,下面的层每层两边各缩 3 格,像三层天桥);
					// 先把左右 half+clear、上 20 行到最底层下 30 行清成空气;water>0 时最底层下 30 行那里铺一池 water 行深的水
					int half = Num(o, "half", 20), layers = Math.Clamp(Num(o, "layers", 1), 1, 6), gap = Math.Max(3, Num(o, "gap", 11)), clr = Num(o, "clear", 40), water = Num(o, "water", 0);
					int cx = Num(o, "x", (int)(p.Center.X / 16f)), top = Num(o, "y", (int)((p.position.Y + p.height + 1f) / 16f));
					int bottom = top + (layers - 1) * gap;
					for (int x = cx - half - clr; x <= cx + half + clr; x++)
						for (int y = top - 20; y <= bottom + 30; y++)
							if (WorldGen.InWorld(x, y, 5)) { var t = Main.tile[x, y]; t.ClearEverything(); }
					for (int k = 0; k < layers; k++)
					{
						int y = top + k * gap, shrink = 3 * k;
						for (int x = cx - half + shrink; x <= cx + half - shrink; x++) WorldGen.PlaceTile(x, y, TileID.Platforms, true, true);
					}
					if (water > 0)
						for (int x = cx - half - clr; x <= cx + half + clr; x++)
							for (int y = bottom + 30 - water + 1; y <= bottom + 30; y++)
								if (WorldGen.InWorld(x, y, 5)) { var t = Main.tile[x, y]; t.LiquidType = LiquidID.Water; t.LiquidAmount = 255; }
					// 池底/最下面一行铺实心,别让水漏下去
					for (int x = cx - half - clr; x <= cx + half + clr; x++) if (WorldGen.InWorld(x, bottom + 31, 5)) WorldGen.PlaceTile(x, bottom + 31, TileID.Stone, true, true);
					WorldGen.RangeFrame(cx - half - clr, top - 20, cx + half + clr, bottom + 32);
					if (Main.netMode == NetmodeID.SinglePlayer) Liquid.QuickWater(1, top - 20, bottom + 32);
					p.position = new Vector2(cx * 16f + 8f - p.width / 2f, top * 16f - p.height); p.velocity = Vector2.Zero; p.fallStart = top - 3;
					return Ok(new { ok = true, cx, top, bottom, left = cx - half, right = cx + half, pool = water > 0 ? bottom + 30 : 0 });
				}
				case "void_arena":
				{
					// 【封口空置域】(11-23 主播:"战斗平台暂时先设置为100格x 60格, 20格 一层平台。你可以直接用代码生成一个空置域来测试","四面全部封口")。
					// {"op":"void_arena","x":中心列,"y":地板行,"w":100,"h":60,"gap":20,"wall":2}
					// 里面 w 列 × h 行(地板行上面 h 行)清成空气(方块、背景墙、液体全清);四面 wall 格厚灰砖封口(地板 = y..y+wall-1);
					// 从地板往上每 gap 行一层木平台(整宽)。人放到地板中间。只许单机、只许正常重力区(顶边不进太空层)
					if (Main.netMode != NetmodeID.SinglePlayer) return Fail("singleplayer_only", 409);
					int w = Math.Clamp(Num(o, "w", 100), 20, 400), hh = Math.Clamp(Num(o, "h", 60), 10, 200), gap = Math.Max(4, Num(o, "gap", 20)), wall = Math.Clamp(Num(o, "wall", 2), 1, 5);
					int cx = Num(o, "x", (int)(p.Center.X / 16f)), floor = Num(o, "y", (int)((p.position.Y + p.height + 1f) / 16f));
					int left = cx - w / 2, right = left + w - 1, top = floor - hh;   // 里面:列 left..right,行 top..floor-1
					// "biome":"crimson"/"corruption":封口用猩红石/黑檀石(打克脑、世吞要站在那个地形里,原版地形块计数 ≥300 就算),默认灰砖
					string biome = Str(o, "biome") ?? "";
					// 12-01:"jungle"/"丛林" 用蜂巢块(原版蜂巢块算丛林块,丛林阈值 140)。主播:"你直接在丛林里生成场地吧"——
					// 蜂王出了丛林、或者在地表线以上都会强化(aiStyle 43 的 n725),场地放在地表线以下、外壳是丛林,两样都不触发
					ushort shellType = biome is "crimson" or "猩红" ? TileID.Crimstone : biome is "corruption" or "腐化" ? TileID.Ebonstone
						: biome is "jungle" or "丛林" ? TileID.Hive : TileID.GrayBrick;
					if (shellType != TileID.GrayBrick) wall = Math.Max(wall, 4);   // 加厚到 4 格,块数够算地形
					// 原版 Player.Update 重力:位置行 < 60 + 10×(maxTilesX/4200)² + worldSurface/6 时按比例变小
					double sizeK = Main.maxTilesX / 4200.0; sizeK *= sizeK;
					int fullGravityRow = (int)Math.Ceiling(60 + 10 * sizeK + Main.worldSurface / 6.0);
					if (top < fullGravityRow + 2) return Fail($"space_layer: 顶边 {top} 行进了重力变小的区域(要 ≥ {fullGravityRow + 2})");
					if (!WorldGen.InWorld(left - wall, top - wall, 10) || !WorldGen.InWorld(right + wall, floor + wall, 10)) return Fail("out_of_world");
					for (int x = left - wall; x <= right + wall; x++)
						for (int y = top - wall; y <= floor + wall - 1; y++)
						{
							var t = Main.tile[x, y];
							t.ClearEverything();
							bool shell = x < left || x > right || y < top || y >= floor;
							if (shell) { t.HasTile = true; t.TileType = shellType; }
						}
					var layers = new List<int> { floor };
					for (int y = floor - gap; y > top + 2; y -= gap)
					{
						for (int x = left; x <= right; x++) WorldGen.PlaceTile(x, y, TileID.Platforms, true, true);
						layers.Add(y);
					}
					WorldGen.RangeFrame(left - wall - 1, top - wall - 1, right + wall + 1, floor + wall + 1);
					// 里面的敌怪清掉(城镇 NPC 不动)
					var box = new Rectangle(left * 16, top * 16, w * 16, hh * 16);
					for (int i = 0; i < Main.maxNPCs; i++) { var n = Main.npc[i]; if (n.active && !n.townNPC && !n.friendly && n.Hitbox.Intersects(box)) n.active = false; }
					int standX = Num(o, "stand_x", cx);
					p.position = new Vector2(standX * 16f + 8f - p.width / 2f, floor * 16f - p.height); p.velocity = Vector2.Zero; p.fallStart = floor - 3;
					return Ok(new { ok = true, left, right, top, floor, layers, wall, full_gravity_row = fullGravityRow, world_surface = (int)Main.worldSurface, rock_layer = (int)Main.rockLayer });
				}
				case "clear_debuffs":
					// 每场开打前清掉减益(药水病、上一场的着火中毒等),保证每场条件一样
					for (int b = 0; b < Player.MaxBuffs; b++) if (p.buffType[b] > 0 && Main.debuff[p.buffType[b]]) p.DelBuff(b--);
					p.potionDelay = 0;
					return Ok(new { ok = true });
				case "plan_stats":
					// 整场走位统计(上一场结束后保留到下一场开始),见 PlanStats.FightReport
					return Ok(new { ok = true, fight = JevariaCombat.PlanStats.FightReport(), boss_fight = Dodge.FightWasBoss });
				case "mana":
					// {"op":"mana","value":0}
					p.statMana = Math.Clamp(Num(o, "value", 0), 0, p.statManaMax2);
					return Ok(new { ok = true, mana = p.statMana, max = p.statManaMax2 });
				case "root":
					_root = o.TryGetProperty("on", out var ro) && ro.ValueKind == JsonValueKind.False ? null : p.position;
					return Ok(new { ok = true, rooted = _root.HasValue });
				case "acc":
				{
					// {"op":"acc","items":[...]}:饰品栏 3~9 换成这几样(其余清空)
					var got = new List<string>();
					var list = new List<string>();
					if (o.TryGetProperty("items", out var aarr) && aarr.ValueKind == JsonValueKind.Array) foreach (var e in aarr.EnumerateArray()) list.Add(e.GetString());
					for (int i = 3; i < 10; i++) p.armor[i] = new Item();
					for (int i = 0; i < list.Count && i < 7; i++)
					{
						int t = int.TryParse(list[i], out int n) ? n : HttpServerSystem.ResolveItemNamePublic(list[i]);
						if (t > 0) { p.armor[3 + i] = new Item(t); got.Add(p.armor[3 + i].Name); } else got.Add("?" + list[i]);
					}
					return Ok(new { ok = true, acc = got });
				}
				case "tune":
					// {"op":"tune","whip_curve":0.85}
					if (o.TryGetProperty("whip_hit", out var wc) && wc.ValueKind == JsonValueKind.Number) WeaponRotation.WhipHit = (float)wc.GetDouble();
					return Ok(new { ok = true, whip_hit = WeaponRotation.WhipHit });
				case "kill_bosses":
					for (int i = 0; i < Main.maxNPCs; i++) if (Main.npc[i].active && (Main.npc[i].boss || !Main.npc[i].townNPC && !Main.npc[i].friendly)) Main.npc[i].active = false;
					return Ok(new { ok = true });
				case "kill_minions":
					KillMinions(p);
					return Ok(new { ok = true });
				case "god":
					// {"op":"god","on":true}:每帧补满血和气(只给测试)
					_god = !(o.TryGetProperty("on", out var go) && go.ValueKind == JsonValueKind.False);
					return Ok(new { ok = true, god = _god });
				case "heal":
					p.statLife = p.statLifeMax2; p.statMana = p.statManaMax2;
					return Ok(new { ok = true, hp = p.statLife, mana = p.statMana });
				case "clear":
					foreach (int i in _dummies) if (Main.npc[i].active) { Main.npc[i].active = false; }
					_dummies.Clear(); _anchor.Clear();
					return Ok(new { ok = true });
				case "reset":
					_by.Clear(); _held.Clear(); _whipGap.Clear(); _swings = 0; _swingsHit = 0; _swingLive.Clear(); _all = o.TryGetProperty("all", out var av) && av.ValueKind == JsonValueKind.True; _total = 0; _start = Main.GameUpdateCount; _maxSlots = 0;
					return Ok(new { ok = true });
				case "stats":
				{
					float secs = Math.Max(1f / 60f, (Main.GameUpdateCount - _start) / 60f);
					return Ok(new
					{
						ok = true,
						seconds = Math.Round(secs, 1),
						total = _total,
						dps = (int)(_total / secs),
						by = _by.OrderByDescending(kv => kv.Value.dmg).Select(kv => new { src = kv.Key, dmg = kv.Value.dmg, hits = kv.Value.hits, dps = (int)(kv.Value.dmg / secs) }),
						held_frames = _held.OrderByDescending(kv => kv.Value).Select(kv => new { item = kv.Key, frames = kv.Value }),
						whip_swings = _swings, whip_swings_hit = _swingsHit,
						whip_max_gap = _whipGap.Select(kv => new { whip = kv.Key, px = (int)kv.Value }),
						tag_slots = WhipSwap.Slots(p), whip_swap = WhipSwap.Mode, whip_swap_last = WhipSwap.Last,
						tags = _dummies.Where(i => Main.npc[i].active).Take(1).SelectMany(i => Enumerable.Range(0, 10).Where(s => WeaponRotation.IsWhip(p.inventory[s])).Select(s => new { whip = p.inventory[s].Name, left = WhipSwap.TagLeft(p, p.inventory[s].type, i), value = WhipSwap.Value(p.inventory[s].type) })),
						minions = new { now = p.slotsMinions, max_seen = _maxSlots, cap = p.maxMinions },
						summon = SummonUse.Last,
						combat = Combat.Last,
						pick = WeaponRotation.LastNote,
						dummies = _dummies.Where(i => Main.npc[i].active).Select(i => new { index = i, cell = new[] { (int)(Main.npc[i].Center.X / 16), (int)(Main.npc[i].Center.Y / 16) }, life = Main.npc[i].life }),
					});
				}
				case "classify":
				{
					var ids = new List<int>();
					if (o.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
						foreach (var e in arr.EnumerateArray())
						{
							string s = e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString();
							int t = int.TryParse(s, out int n) ? n : HttpServerSystem.ResolveItemNamePublic(s);
							if (t > 0) ids.Add(t);
						}
					var rows = new List<object>();
					foreach (int t in ids)
					{
						if (!ContentSamples.ItemsByType.TryGetValue(t, out var it)) continue;
						ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr);
						string full = t < ItemID.Count ? ItemID.Search.GetName(t) : ItemLoader.GetItem(t) is { } mi ? mi.Mod.Name + "/" + mi.Name : t.ToString();
						rows.Add(new
						{
							id = t, name = it.Name, full, damage = it.damage, cls = WeaponPriority.ClassOfItem(it), sub = WeaponPriority.SubOf(it),
							minion_staff = SummonUse.IsMinionStaff(it), sentry_staff = SummonUse.IsSentryStaff(it),
							whip = it.shoot > 0 && ProjectileID.Sets.IsAWhip[it.shoot], through_wall = Combat.ThroughWall(it), sky_faller = Combat.SkyFaller(t),
							whip_reach_px = it.shoot > 0 && ProjectileID.Sets.IsAWhip[it.shoot] ? (int)WeaponRotation.WhipReachPx(p, it) : 0,
							whip_range = pr != null && it.shoot > 0 && ProjectileID.Sets.IsAWhip[it.shoot] ? pr.WhipSettings.RangeMultiplier : 0f,
							channel = WeaponRotation.Channel(it), slash = WeaponRotation.IsSlash(it), consumable = it.consumable,
							buff = it.buffType, sentry_flag = it.sentry, mana = it.mana, use = new[] { it.useTime, it.useAnimation, it.reuseDelay }, useStyle = it.useStyle,
							proj = pr == null ? null : new { name = pr.Name, ai = pr.aiStyle, minion = pr.minion, sentry = pr.sentry, slots = pr.minionSlots, tileCollide = pr.tileCollide, ownerHitCheck = pr.ownerHitCheck, timeLeft = pr.timeLeft, extra = pr.extraUpdates, penetrate = pr.penetrate },
							rank_summon = WeaponPriority.RankIn("summon", t) == int.MaxValue ? -1 : WeaponPriority.RankIn("summon", t),
							rank_magic = WeaponPriority.RankIn("magic", t) == int.MaxValue ? -1 : WeaponPriority.RankIn("magic", t),
						});
					}
					return Ok(new { ok = true, items = rows });
				}
			}
			return Fail("unknown_op");
		}
	}
}
