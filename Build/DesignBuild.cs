using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Enums;
using Terraria.GameContent.Drawing;
using Terraria.GameContent.NetModules;
using Terraria.Graphics.Renderers;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.Net;
using Terraria.ObjectData;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【照设计稿盖】/design_build(11-26 主播选的第四步:"设计稿落地施工")。
	// 和照模板盖房(TemplateBuild.cs)是同一个施工器:同一条步骤队列、同样的走位/放置/砸野生墙/长手臂,不新写放置动作。不一样的只有三处:
	//   ① 选材是精确的:设计稿说这格是红瓦就必须是红瓦、这面墙是 w151 就必须是 w151(模板那边是"任何建筑块/任何住房墙都算数")。
	//   ② 顺序和动效(主播 11-26:"假设人站在左侧那么方块放置就是从人物位置朝向对角线依次放置,并且有个物块从人物体内飘出的动效")。
	//      人先站到工地一角外面,方块和背景墙混在一起按"离人那一角多远"排(横竖格数相加,等距线就是对角线),房子从人那一角往对角长出来。
	//      每放一格之前,那件物品先从人身上飘过去(原版快速堆叠时物品飞向箱子的那个粒子,联机会广播,队友也看得见),飘到了才放。
	//   ③ 锤过的形状:方块、家具都摆完以后,用锤子把该是半砖/斜坡的格一下一下敲成要的样子(Shaper)。
	//   ④ 家具朝向(11-26 主播选的"补刷漆和朝向"):原版按"放的那一下人面朝哪边"选椅子、床的左右朝向(TileObject.CanPlace 的 dir)。
	//      放家具的那一下把这个方向换成设计稿要的,人跟着转过去(联机发给服务器的放置包带的是人的朝向)。
	//   ⑤ 刷漆:带着喷漆器(player.autoPaint)时,放每一格之前把要的那罐漆换到最前、不要漆的格把喷漆器关掉,放下去就是对的颜色;
	//      没有喷漆器、或者放之前就在那儿的格,最后用漆刷(方块、家具)和漆滚(墙)一格一格补(Painter)。
	// 没做:已经铺着别种住房墙的格不换;涂层(夜明、回声)不管。
	public static partial class TemplateBuild
	{
		public sealed class ExactThing
		{
			public int Tile, Style, Alt, Paint, X, Y, W, H, OX, OY;   // X,Y:左上角(设计稿坐标);OX,OY:原版放置时光标对的那格相对左上角
			public int FX, FY;                                        // 按设计稿的摆法,左上角那格该是哪个贴图坐标(核对朝向用)
			public string Key;
		}

		public sealed class ExactPlan
		{
			public string Name;
			public int W, H;
			public int[,] Tile;        // -1 = 这格不放前景
			public bool[,] Styled;     // 按样式摆的(平台、种植盆):贴图纵坐标 = 样式×18
			public int[,] Style;
			public byte[,] Shape;      // 原版的 BlockType
			public int[,] Wall;        // 0 = 不铺墙
			public byte[,] TilePaint, WallPaint;   // 0 = 不刷
			// 设计稿点名要空着的格:Empty = 不能有方块(施工时清、验收时查),NoWall = 不能有墙。没给(null)就是没有这种格
			public bool[,] Empty, NoWall;
			public bool IsEmpty(int dx, int dy) => Empty != null && Empty[dx, dy];
			public bool IsNoWall(int dx, int dy) => NoWall != null && NoWall[dx, dy];
			public readonly List<ExactThing> Things = new();
		}

		// ---- 家具朝向 ----
		static int _dirTile = -1, _dirStyle, _dirWant;
		static uint _dirUntil;

		// 这种摆法(alt)要人朝哪边放:-1 左、1 右、0 不分左右
		internal static int DirOf(int tile, int style, int alt) => TileObjectData.GetTileData(tile, style, alt)?.Direction switch
		{
			TileObjectDirection.PlaceLeft => -1,
			TileObjectDirection.PlaceRight => 1,
			_ => 0,
		};

		static void ForceDir(ExactThing th, int dir)
		{
			_dirTile = th.Tile; _dirStyle = th.Style; _dirWant = dir; _dirUntil = Main.GameUpdateCount + 600;
		}

		internal static bool OnCanPlace(On_TileObject.orig_CanPlace orig, int x, int y, int type, int style, int dir, out TileObject objectData, bool onlyCheck, int? forcedRandom, bool checkStay)
		{
			if (_dirWant != 0 && type == _dirTile && style == _dirStyle && IsRunning && Main.GameUpdateCount <= _dirUntil)
			{
				dir = _dirWant;
				if (!onlyCheck && Main.LocalPlayer is { } p) p.direction = _dirWant;
			}
			return orig(x, y, type, style, dir, out objectData, onlyCheck, forcedRandom, checkStay);
		}

		// ---- 漆 ----
		// 原版刷漆(Player.TryPainting)用的是 FindPaintOrCoating 找到的第一罐:先弹药栏 54~57,再 0~57。
		// 要刷哪种就把那罐临时和 54 号格(弹药栏第一格)对调,换颜色/结束时调回去
		static Item _paintSwap;         // 被换出 54 号格的那件东西(记物品本身不记格号:别的动作可能又挪过背包)
		static int _sprayWas = -1;      // 开工前喷漆器开关(builderAccStatus[3])是什么,-1 = 没动过

		static void PaintRestore()
		{
			var was = _paintSwap;
			_paintSwap = null;
			if (was == null || Main.LocalPlayer is not { } p) return;
			int j = Array.IndexOf(p.inventory, was);
			if (j >= 0 && j != 54) (p.inventory[54], p.inventory[j]) = (p.inventory[j], p.inventory[54]);
		}

		static bool PaintFront(int paint)
		{
			var p = Main.LocalPlayer;
			if (p == null) return false;
			bool Is(Item it) => it != null && !it.IsAir && it.paint == paint && it.paintCoating == 0;
			if (Is(p.FindPaintOrCoating())) return true;
			PaintRestore();
			int at = -1;
			for (int i = 0; i < 58 && at < 0; i++) if (Is(p.inventory[i])) at = i;
			if (at < 0) return false;
			if (at != 54)
			{
				_paintSwap = p.inventory[54];
				(p.inventory[54], p.inventory[at]) = (p.inventory[at], p.inventory[54]);
			}
			return Is(p.FindPaintOrCoating());
		}

		// 放这一格之前:带着喷漆器的话,要漆就让它用对的那罐,不要漆就把它关掉(不然身上带着什么漆就全刷上什么漆)
		static void PaintPrep(int paint)
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.autoPaint) return;
			p.builderAccStatus[3] = paint > 0 && PaintFront(paint) ? 0 : 1;
		}

		// 正在照着盖的那份设计稿。结束时(盖完、停了、超时都算)拿它和世界逐格对一遍,结果接到计划后面的 verify 里:
		// "盖完了"不等于"和设计稿一样"——材料中途用完、哪格被挡着、旧漆刮不了,agent 不该靠再拍一张图自己找
		static ExactPlan _designPlan;

		static void DesignRelease()
		{
			PaintRestore();
			if (_sprayWas >= 0 && Main.LocalPlayer is { } p) p.builderAccStatus[3] = _sprayWas;
			_sprayWas = -1;
			SprayGuard.Want = null;
			_dirWant = 0;
			Hammer.ClearNeed();
			if (_designPlan == null) return;
			var plan = _designPlan;
			_designPlan = null;
			try
			{
				var diff = DesignDiff(plan, _ox, _oy);
				if (PlanJson.EndsWith("}") && !PlanJson.Contains("\"verify\"")) PlanJson = PlanJson[..^1] + ",\"verify\":" + DiffJson(diff) + "}";
				DiagLog.Write($"{Log} 验收:和设计稿{(diff.Count == 0 ? "一样" : $"有 {diff.Count} 处不一样:" + string.Join(";", diff.Take(6).Select(d => d.Text)))}");
			}
			catch (Exception e) { DiagLog.Write($"{Log} 验收出错:{e.GetType().Name} {e.Message}"); }
		}

		// ---- 物块飘出去 ----
		// 要对上的是两个时刻:粒子飘到落点、东西摆出来。
		//   粒子:原版快速堆叠时"物品飞向箱子"的那个(ItemTransferParticle),本机自己造、活 FxLife 帧,第 FxLand 帧上下到落点并淡出;
		//         联机时另发一份原版的粒子包给服务器转给队友(那边的时长是原版随机的 60~79 帧,差一点)。
		//   摆出来:一件从出手到摆上要几帧,墙、方块、家具各不一样,边盖边量(_fxEst)。
		// 所以:往后数,哪一件预计在 FxLand 帧以内摆上,现在就把它的粒子发出去;轮到它时粒子还远,就等到"现在出手、摆上时粒子正好到"再出手。
		// (11-26 第一版按"固定提前 14 件"发:方块一秒放 6 格看着还行,家具的粒子却在收尾那几格方块时就飞完了,主播:"家具的飞翔动画落地时,家具没有相应的摆放出来")
		const int FxLife = 60, FxLand = 53, FxGap = 2;
		sealed class FxItem { public Func<int> Item; public int X, Y, Kind; public Func<bool> Done; public uint Arrive, PutAt; }   // Kind:0 墙 1 方块 2 家具
		static readonly List<FxItem> _fx = new();
		static readonly float[] _fxEst = new float[3];
		static readonly int[] _fxErrSum = new int[3], _fxErrMax = new int[3], _fxErrN = new int[3];
		static int _fxNext, _fxSeen;
		static uint _fxLast;
		static bool _fxOn;
		// 家具的粒子先别发:方块和墙那一趟还有没放上的格,家具前面还隔着一步"补没放上的",要多久说不准
		// (11-26 联机实测:两格被史莱姆挡着补了 273 帧,家具的粒子早在那之前就飞完了,落地和摆出来差了 5 秒)
		static Func<bool> _fxHoldFurniture;

		static void FxReset(bool on)
		{
			_fx.Clear(); _fxNext = 0; _fxSeen = -1; _fxLast = 0; _fxOn = on; _fxHoldFurniture = null;
			_fxEst[0] = 8f; _fxEst[1] = 12f; _fxEst[2] = 14f;   // 11-26 实测的平均:墙 7.7 帧、方块十来帧、家具十四帧
			Array.Clear(_fxErrSum); Array.Clear(_fxErrMax); Array.Clear(_fxErrN);
		}

		static void FxEmit(int i)
		{
			var f = _fx[i];
			f.Arrive = 1;   // 不用等
			if (f.Done()) return;
			int item = f.Item();
			var p = Main.LocalPlayer;
			if (item <= 0 || p == null) return;
			var from = p.Center + Main.rand.NextVector2Circular(6f, 10f);
			var to = new Vector2(f.X * 16f + 8f, f.Y * 16f + 8f);
			var particle = new ItemTransferParticle();
			particle.Prepare(item, FxLife, from, to);
			Main.ParticleSystem_World_OverPlayers.Add(particle);
			if (Main.netMode == NetmodeID.MultiplayerClient)
				NetManager.Instance.SendToServer(NetParticlesModule.Serialize(ParticleOrchestraType.ItemTransfer,
					new ParticleOrchestraSettings { PositionInWorld = from, MovementVector = to - from, UniqueInfoPiece = item, IndexOfPlayerWhoInvokedThis = (byte)Main.myPlayer }));
			f.Arrive = Main.GameUpdateCount + FxLand;
			_fxLast = Main.GameUpdateCount;
		}

		// 每帧:第 cur 件正在做,往后数,预计 FxLand 帧以内能摆上的,粒子现在就发
		static void FxPump(int cur)
		{
			if (!_fxOn || cur >= _fx.Count) return;
			uint now = Main.GameUpdateCount;
			var c = _fx[cur];
			float eta = c.PutAt != 0 ? Math.Max(0f, _fxEst[c.Kind] - (now - c.PutAt)) : _fxEst[c.Kind];   // 当前这件还要多久
			for (int i = cur + 1; i < _fx.Count; i++)
			{
				var f = _fx[i];
				if (f.Done()) { if (f.Arrive == 0) f.Arrive = 1; _fxNext = Math.Max(_fxNext, i + 1); continue; }   // 已经摆好的不占时间
				if (i >= _fxNext)
				{
					if (f.Kind == 2 && c.Kind != 2 && _fxHoldFurniture != null && _fxHoldFurniture()) return;
					if (eta + _fxEst[f.Kind] > FxLand || now - _fxLast < FxGap) return;
					FxEmit(i);
					_fxNext = i + 1;
				}
				eta += _fxEst[f.Kind];
			}
		}

		// 轮到第 i 件:现在出手会比粒子早到就返回 true(调用方这一下先不放)
		static bool FxWait(int i)
		{
			if (!_fxOn || i < 0) return false;
			uint now = Main.GameUpdateCount;
			var f = _fx[i];
			if (_fxSeen != i)
			{
				// 上一件摆完了:按它实际用了几帧修正估计(被挡着重试那种离谱的不算),顺便记它和粒子差了几帧
				if (_fxSeen >= 0 && _fx[_fxSeen] is { PutAt: > 0 } g)
				{
					float took = now - g.PutAt;
					if (took <= Math.Max(30f, _fxEst[g.Kind] * 4f)) _fxEst[g.Kind] += (Math.Max(2f, took) - _fxEst[g.Kind]) * 0.3f;
					if (g.Arrive > 1)
					{
						int err = Math.Abs((int)now - (int)g.Arrive);
						_fxErrSum[g.Kind] += err; _fxErrN[g.Kind]++; _fxErrMax[g.Kind] = Math.Max(_fxErrMax[g.Kind], err);
					}
				}
				_fxSeen = i;
			}
			if (f.Arrive == 0) { FxEmit(i); _fxNext = Math.Max(_fxNext, i + 1); }
			FxPump(i);
			bool wait = f.Arrive > 1 && now + (uint)_fxEst[f.Kind] < f.Arrive;
			if (!wait && f.PutAt == 0) f.PutAt = now;
			return wait;
		}

		// 物块落地和东西摆出来平均差几帧(盖完写进计划里,/design_build_status 看得到)
		static string FxSyncJson()
		{
			string One(int k) => _fxErrN[k] == 0 ? "null" : "{\"n\":" + _fxErrN[k] + ",\"avg\":" + (_fxErrSum[k] / (float)_fxErrN[k]).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + ",\"max\":" + _fxErrMax[k] + "}";
			return "{\"walls\":" + One(0) + ",\"tiles\":" + One(1) + ",\"furniture\":" + One(2) + ",\"unit\":\"frames\"}";
		}

		// 等粒子不算这一步失败:借"先走过去"那条不计次数的重来(Tick 里 _approached 分支)
		static string FxHold()
		{
			_approached = true; _approachJob = 0; _approachAt = new TilePos(-1, -1);
			return null;
		}

		// ---- 精确对不对 ----
		static bool ExactTile(int wx, int wy, int id, bool styled, int style)
		{
			var t = Main.tile[wx, wy];
			return t.HasTile && t.TileType == id && (!styled || t.TileFrameY == style * 18);
		}

		// 【挡在要放方块那格里的小动物】原版不让往有生物的格里放实心块(Collision.EmptyTile 看玩家和 NPC 的碰撞箱)。
		// 路过的兔子等一会儿就走了;清场挖草刷出来的蠕虫掉在刚挖的坑里,左右两格一放上它就被夹住,等多久都出不去
		// (11-26 实测:8×4 试验间底排中间一格 (3379,322),同样的参数重跑三次都卡在这一格。主播看着说"一直放置失败""又卡在…放置上了")。
		// 像人一样把它拍掉:那格里的普通小动物算挨了一下(Player.ApplyDamageToNPC,原版的"玩家打中 NPC",联机会同步)。
		// 金色的、松露虫、七彩草蛉这些值钱或有用的不动,城镇 NPC、怪也不归这里管——把名字报出来
		static string _critterNote = "";
		static void ShooCritters(int x, int y)
		{
			if (Main.LocalPlayer is not Player p) return;
			var cell = new Rectangle(x * 16, y * 16, 16, 16);
			for (int k = 0; k < Main.maxNPCs; k++)
			{
				NPC n = Main.npc[k];
				if (n is not { active: true } || n.life <= 0 || !n.Hitbox.Intersects(cell)) continue;
				bool critter = !n.townNPC && n.damage <= 0 && n.lifeMax <= 20 && (n.catchItem > 0 || NPCID.Sets.CountsAsCritter[n.type]);
				bool precious = n.rarity > 0 || NPCID.Sets.GoldCrittersCollection.Contains(n.type)
					|| n.type == NPCID.TruffleWorm || n.type == NPCID.EmpressButterfly;
				if (!critter || precious)
				{
					// 是怪:放置占着手时战斗本来不开火(它没打到人就一直不打),请战斗这两秒先把它打掉
					bool enemy = !critter && !n.friendly && !n.townNPC && n.damage > 0 && Combat.Enabled && AgentPermissions.Attack;
					if (enemy) Combat.WorkYieldTick = Main.GameUpdateCount;
					_critterNote = $"({x},{y}) 里有{n.FullName}挡着{(critter ? "(稀有的,没动它)" : enemy ? "(已让战斗先打它)" : "")}";
					continue;
				}
				DiagLog.Write($"{Log} ({x},{y}) 里有只{n.FullName}挡着放方块,拍掉了");
				_critterNote = "";
				p.ApplyDamageToNPC(n, n.life + 10, 0f, 0, false);
			}
		}

		static string ItemName(Func<Item, bool> ok)
		{
			foreach (var kv in ContentSamples.ItemsByType)
				if (kv.Key > 0 && kv.Value != null && !kv.Value.IsAir && !ItemID.Sets.Deprecated[kv.Key] && ok(kv.Value)) return Lang.GetItemNameValue(kv.Key);
			return "?";
		}

		// ---- 设计稿落在哪、盖得对不对、放哪合适(11-26 主播:"对于agent而言,调用越简单越好") ----

		// 这格头顶上压着树(树根底下的方块原版不让挖)
		static bool UnderTree(int x, int y) => Main.tile[x, y - 1].HasTile && Main.tileAxe[Main.tile[x, y - 1].TileType];

		static bool GroundSolid(int x, int y)
		{
			var t = Main.tile[x, y];
			return t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !Main.tileFrameImportant[t.TileType];
		}

		// 天然到处都是的方块:拿它们认"这里是不是已经盖过这份设计稿"会把野地认成房子,不算数
		static bool Natural(int tile) => tile is TileID.Dirt or TileID.Stone or TileID.Grass or TileID.Sand or TileID.SnowBlock or TileID.Mud
			or TileID.ClayBlock or TileID.IceBlock or TileID.Ash or TileID.JungleGrass or TileID.Sandstone or TileID.HardenedSand;

		// 这一列附近是不是已经盖着这份设计稿的大半:是的话给出它的行。重跑补缺、验收时不给 y 也对得上
		// (不这样,"按地面放"会把盖好的屋顶当成地面,整个往上错一栋)
		static bool FindBuilt(ExactPlan plan, int x, int nearRow, out int oy)
		{
			oy = 0;
			int total = plan.Things.Count;
			for (int dx = 0; dx < plan.W; dx++)
				for (int dy = 0; dy < plan.H; dy++)
				{
					if (plan.Tile[dx, dy] >= 0 && !Natural(plan.Tile[dx, dy])) total++;
					if (plan.Wall[dx, dy] > 0 && Main.wallHouse[plan.Wall[dx, dy]]) total++;
				}
			if (total == 0) return false;
			int best = 0, bestY = 0;
			int lo = Math.Max(20, nearRow - 70), hi = Math.Min(Main.maxTilesY - 21 - plan.H, nearRow + 30);
			for (int cy = lo; cy <= hi; cy++)
			{
				int m = 0;
				for (int dx = 0; dx < plan.W; dx++)
					for (int dy = 0; dy < plan.H; dy++)
					{
						int id = plan.Tile[dx, dy], wall = plan.Wall[dx, dy];
						if (id >= 0 && !Natural(id) && ExactTile(x + dx, cy + dy, id, plan.Styled[dx, dy], plan.Style[dx, dy])) m++;
						if (wall > 0 && Main.wallHouse[wall] && Main.tile[x + dx, cy + dy].WallType == wall) m++;
					}
				foreach (var th in plan.Things)
				{
					var c = Main.tile[x + th.X, cy + th.Y];
					if (c.HasTile && c.TileType == th.Tile) m++;
				}
				if (m > best) { best = m; bestY = cy; }
			}
			if (best < Math.Max(6, total * 3 / 10)) return false;
			oy = bestY;
			return true;
		}

		// 设计稿左上角落在哪一行。y 给了就用;没给:这一列附近已经盖着它的大半就是那里;不然最后一行落在这一段地面上(各列地面的中位数)
		internal static bool DesignOrigin(ExactPlan plan, int x, int? y, out int oy, out string why)
		{
			why = ""; oy = 0;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { why = "no_player"; return false; }
			if (x < 20 || x + plan.W >= Main.maxTilesX - 20) { why = "out_of_world"; return false; }
			if (y.HasValue) oy = y.Value;
			else if (!FindBuilt(plan, x, (int)(p.Center.Y / 16f), out oy))
			{
				int top = Math.Max(10, (int)(p.Center.Y / 16f) - 60);
				var rows = new List<int>();
				for (int cx = x; cx < x + plan.W; cx++)
					for (int r = top; r < top + 200 && r < Main.maxTilesY - 10; r++)
						if (GroundSolid(cx, r)) { rows.Add(r); break; }
				if (rows.Count < plan.W / 2) { why = $"{x}..{x + plan.W - 1} 列大半找不到地面,请给 y"; return false; }
				rows.Sort();
				oy = rows[rows.Count / 2] - (plan.H - 1);
			}
			if (oy < 20 || oy + plan.H >= Main.maxTilesY - 20) { why = "out_of_world"; return false; }
			return true;
		}

		static ExactThing[,] ThingMap(ExactPlan plan)
		{
			var at = new ExactThing[plan.W, plan.H];
			foreach (var th in plan.Things)
				for (int a = 0; a < th.W; a++)
					for (int b = 0; b < th.H; b++) at[th.X + a, th.Y + b] = th;
			return at;
		}

		// 给差异清单用的名字(查一次记住)
		static readonly Dictionary<long, string> _diffNames = new();
		static string Named(long key, Func<Item, bool> ok, string fallback)
		{
			if (_diffNames.TryGetValue(key, out string s)) return s;
			s = ItemName(ok);
			return _diffNames[key] = s == "?" ? fallback : s;
		}
		static string TileNameOf(int id, bool styled, int style) =>
			Named(id * 4096L + (styled ? style + 1 : 0), it => it.createTile == id && it.createWall <= 0 && (!styled || it.placeStyle == style), $"{id} 号方块");
		static string WallNameOf(int id) => Named(-1_000_000L - id, it => it.createWall == id, $"w{id}");
		static string PaintNameOf(int id) => id == 0 ? "不带漆" : Named(-2_000_000L - id, it => it.paint == id && it.paintCoating == 0, $"{id} 号漆");
		static string ShapeNameOf(byte s) => (BlockType)s switch
		{
			BlockType.Solid => "整块", BlockType.HalfBlock => "半砖", BlockType.SlopeDownLeft => "斜坡 bl", BlockType.SlopeDownRight => "斜坡 br",
			BlockType.SlopeUpLeft => "斜坡 tl", BlockType.SlopeUpRight => "斜坡 tr", _ => s.ToString(),
		};
		static string NowTile(Tile t) => !t.HasTile ? "空着"
			: TileID.Sets.IsATreeTrunk[t.TileType] ? "树"
			: t.TileType is TileID.LeafBlock or TileID.LivingMahoganyLeaves ? "树叶"       // 放它的物品是"树叶魔棒",照搬会让人看不懂
			: t.TileType is TileID.LivingWood or TileID.LivingMahogany ? "生命木"
			: TileID.Sets.Grass[t.TileType] ? "草地"   // 放它的物品叫"草种子",直接用会让人看不懂
			: Named(t.TileType * 4096L + (TileID.Sets.Platforms[t.TileType] ? t.TileFrameY / 18 + 1 : 0),
				it => it.createTile == t.TileType && it.createWall <= 0, $"{t.TileType} 号方块");

		internal sealed class DiffCell { public int X, Y; public string Text; }

		// 这一格现在是什么(给别处报给 agent 看的名字)
		internal static string TileLabel(int x, int y) => J(NowTile(Main.tile[x, y]));

		// 世界里这一块和设计稿哪里不一样:方块、形状、漆、墙、屋里多出来的方块、家具有没有摆上、朝向、家具的漆。
		// 被实心不透明的整块方块挡住的墙漆看不见,不算
		internal static List<DiffCell> DesignDiff(ExactPlan plan, int ox, int oy)
		{
			var list = new List<DiffCell>();
			var thingAt = ThingMap(plan);
			void Add(int wx, int wy, string s) => list.Add(new DiffCell { X = wx, Y = wy, Text = $"({wx},{wy}) {s}" });
			for (int dy = 0; dy < plan.H; dy++)
				for (int dx = 0; dx < plan.W; dx++)
				{
					int wx = ox + dx, wy = oy + dy, id = plan.Tile[dx, dy], wall = plan.Wall[dx, dy];
					var t = Main.tile[wx, wy];
					bool hidesWall = false;
					if (id >= 0)
					{
						if (!ExactTile(wx, wy, id, plan.Styled[dx, dy], plan.Style[dx, dy]))
							Add(wx, wy, $"方块:要{TileNameOf(id, plan.Styled[dx, dy], plan.Style[dx, dy])},现在{NowTile(t)}");
						else
						{
							if ((byte)t.BlockType != plan.Shape[dx, dy]) Add(wx, wy, $"形状:要{ShapeNameOf(plan.Shape[dx, dy])},现在{ShapeNameOf((byte)t.BlockType)}");
							if (t.TileColor != plan.TilePaint[dx, dy]) Add(wx, wy, $"方块的漆:要{PaintNameOf(plan.TilePaint[dx, dy])},现在{PaintNameOf(t.TileColor)}");
							hidesWall = !plan.Styled[dx, dy] && plan.Shape[dx, dy] == 0 && Main.tileSolid[id] && !Main.tileSolidTop[id] && Main.tileBlockLight[id];
						}
					}
					else if (thingAt[dx, dy] == null && wall > 0 && GroundSolid(wx, wy)) Add(wx, wy, $"屋里多了一块{NowTile(t)}");
					else if (thingAt[dx, dy] == null && plan.IsEmpty(dx, dy) && t.HasTile && !Main.tileCut[t.TileType]) Add(wx, wy, $"要空着,现在有{NowTile(t)}");
					if (plan.IsNoWall(dx, dy) && t.WallType != 0) Add(wx, wy, $"墙:要没有墙,现在{WallNameOf(t.WallType)}");
					if (wall <= 0) continue;
					if (t.WallType != wall) Add(wx, wy, $"墙:要{WallNameOf(wall)},现在{(t.WallType == 0 ? "没有墙" : WallNameOf(t.WallType))}");
					else if (t.WallColor != plan.WallPaint[dx, dy] && !hidesWall) Add(wx, wy, $"墙的漆:要{PaintNameOf(plan.WallPaint[dx, dy])},现在{PaintNameOf(t.WallColor)}");
				}
			foreach (var th in plan.Things)
			{
				int cx = ox + th.X, cy = oy + th.Y;
				var corner = Main.tile[cx, cy];
				bool door = th.Tile is TileID.ClosedDoor or TileID.OpenDoor && corner.TileType is TileID.ClosedDoor or TileID.OpenDoor;
				if (!corner.HasTile || (corner.TileType != th.Tile && !door)) { Add(cx, cy, $"家具 {th.Key}:没摆上"); continue; }
				if (DirOf(th.Tile, th.Style, th.Alt) != 0 && (corner.TileFrameX != th.FX || corner.TileFrameY != th.FY)) Add(cx, cy, $"家具 {th.Key}:朝向和设计稿不一样");
				int wrong = 0;
				for (int a = 0; a < th.W; a++)
					for (int b = 0; b < th.H; b++)
					{
						var c = Main.tile[cx + a, cy + b];
						if (c.HasTile && c.TileType == corner.TileType && c.TileColor != th.Paint) wrong++;
					}
				if (wrong > 0) Add(cx, cy, $"家具 {th.Key} 的漆:要{PaintNameOf(th.Paint)},有 {wrong} 格不是");
			}
			// 导航在工地里外垫的柱子、小桥还立着的:不在设计稿的格子里,以前验收看不见
			// (11-26 树屋群:桥下留了 27 块木平台,五段验收全报"一样")。用同样的参数再 /design_build 一次会拆
			foreach (var e in NavStrays(plan, ox, oy)) Add(e.X, e.Y, $"导航垫的{NowTile(Main.tile[e.X, e.Y])}还没拆");
			return list;
		}

		// 设计稿四周 StrayMargin 格以内(或者 since 那一帧以后垫的,不管多远)、还立着、又不是设计稿自己要放的东西的导航垫块
		const int StrayMargin = 30;
		static List<NavScaffold.Entry> NavStrays(ExactPlan plan, int ox, int oy, uint since = uint.MaxValue)
		{
			var thingAt = ThingMap(plan);
			var list = new List<NavScaffold.Entry>();
			foreach (var e in NavScaffold.Standing())
			{
				int dx = e.X - ox, dy = e.Y - oy;
				bool inside = dx >= 0 && dy >= 0 && dx < plan.W && dy < plan.H;
				if (inside && (plan.Tile[dx, dy] >= 0 || thingAt[dx, dy] != null)) continue;
				bool near = dx >= -StrayMargin && dy >= -StrayMargin && dx < plan.W + StrayMargin && dy < plan.H + StrayMargin;
				if (near || e.Tick >= since) list.Add(e);
			}
			return list;
		}

		// 【设计稿施工期间、人在工地附近:导航不挖方块】(NavRunner.Go 每发一趟问一次)。照常走、飞、钩、搭平台,只是不许挖。
		// 11-26 树屋群:放隧道的墙时导航为了走近,在树冠里挖出一条三格高、二十多格长的通道,正好挖掉了要挂萤火虫瓶的那格树叶
		// (预览时那格树叶还在、挂点检查过了,施工时才报"vanilla 说放不了")。天然的东西挖了放不回去,只能不让挖;
		// 搭的平台有账(NavScaffold),收工时拆。离工地 NoMineMargin 格以外不管:从远处赶过来该挖还得挖(长手臂 30 格,干活时人都在这个圈里)。
		// 代价:工地四周是实心的(实心树冠、山体里)又关了长手臂(long_arm:false)时会够不着——宁可那几格报失败也不挖,
		// 而且每格都要等规划超时(实测一格两分多钟)。默认开着长手臂时没这个问题(同一处 16 秒盖完)
		const int NoMineMargin = 40;
		internal static bool NavNoMineNow()
		{
			if (_designPlan == null || !IsRunning || Main.LocalPlayer is not { active: true } p) return false;
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			return px >= _ox - NoMineMargin && px <= _ox + _w + NoMineMargin && py >= _oy - NoMineMargin && py <= _oy + _h + NoMineMargin;
		}

		internal static string DiffJson(List<DiffCell> d, int max = 24) =>
			"{\"ok\":" + (d.Count == 0 ? "true" : "false") + ",\"diff\":" + d.Count
			+ ",\"cells\":[" + string.Join(",", d.Take(max).Select(c => "\"" + J(c.Text) + "\"")) + "]"
			+ (d.Count > max ? ",\"more\":" + (d.Count - max) : "") + "}";

		internal sealed class Site
		{
			public int X, Y, Clear, Uneven, Gaps, Trees, Liquid, Built, Dist;
			public bool Protected;
			public double Score;
		}

		// 在 (nearX, nearRow) 左右 radius 列里找能放下这份设计稿的地方。每一列当左上角试一次,让最后一行落在那一段地面上,数:
		// 要清掉几格、地面高低差几格、最后一行下面悬空几列、压到几格别人盖的东西(住房墙、平台、家具)、几棵树、多少格水、在不在保护区。
		// 压着别人盖的东西或保护区的排最后;挨得太近的只留最好的一个
		internal static List<Site> DesignSites(ExactPlan plan, int nearX, int nearRow, int radius, int max)
		{
			var thingAt = ThingMap(plan);
			int lo = Math.Max(25, nearX - radius), hi = Math.Min(Main.maxTilesX - 26 - plan.W, nearX + radius - plan.W);
			// 每一列离 nearRow 最近的地面:起点在实心里就往上走到露头,在空气里就往下走到踩实
			var ground = new Dictionary<int, int>();
			int Ground(int x)
			{
				if (ground.TryGetValue(x, out int g)) return g;
				g = -1;
				int r = Math.Clamp(nearRow, 30, Main.maxTilesY - 30);
				if (GroundSolid(x, r)) { for (int k = 0; k < 80 && r - k > 25; k++) if (!GroundSolid(x, r - k - 1)) { g = r - k; break; } }
				else { for (int k = 1; k < 120 && r + k < Main.maxTilesY - 25; k++) if (GroundSolid(x, r + k)) { g = r + k; break; } }
				return ground[x] = g;
			}
			var all = new List<Site>();
			for (int x = lo; x <= hi; x++)
			{
				var rows = new List<int>();
				for (int dx = 0; dx < plan.W; dx++) { int g = Ground(x + dx); if (g > 0) rows.Add(g); }
				if (rows.Count < Math.Max(1, plan.W * 2 / 3)) continue;
				rows.Sort();
				int baseRow = rows[rows.Count / 2], oy = baseRow - (plan.H - 1);
				if (oy < 25 || baseRow >= Main.maxTilesY - 25) continue;
				var s = new Site { X = x, Y = oy, Uneven = rows[^1] - rows[0], Dist = Math.Abs(x + plan.W / 2 - nearX) };
				var treeCols = new HashSet<int>();
				for (int dx = 0; dx < plan.W; dx++)
				{
					// 正好压在这块地头顶上的树也算:树根底下的方块原版不让挖,要先砍它
					var above = Main.tile[x + dx, oy - 1];
					if (above.HasTile && TileID.Sets.IsATreeTrunk[above.TileType]) treeCols.Add(x + dx);
					for (int dy = 0; dy < plan.H; dy++)
					{
						int wx = x + dx, wy = oy + dy;
						var t = Main.tile[wx, wy];
						if (t.LiquidAmount > 0) s.Liquid++;
						if (t.WallType > 0 && Main.wallHouse[t.WallType]) s.Built++;
						if (t.HasTile)
						{
							if (TileID.Sets.IsATreeTrunk[t.TileType]) treeCols.Add(wx);
							else if (TileID.Sets.Platforms[t.TileType] || (Main.tileFrameImportant[t.TileType] && !Main.tileCut[t.TileType] && Main.tileContainer[t.TileType])) s.Built++;
							bool wanted = plan.Tile[dx, dy] >= 0 || thingAt[dx, dy] != null || plan.Wall[dx, dy] > 0 || plan.IsEmpty(dx, dy);
							if (wanted && !Main.tileCut[t.TileType] && !(plan.Tile[dx, dy] >= 0 && ExactTile(wx, wy, plan.Tile[dx, dy], plan.Styled[dx, dy], plan.Style[dx, dy]))) s.Clear++;
						}
					}
					if (!GroundSolid(x + dx, baseRow) && !GroundSolid(x + dx, baseRow + 1)) s.Gaps++;
				}
				s.Trees = treeCols.Count;
				s.Protected = Blueprints.Overlaps(x, oy, x + plan.W - 1, oy + plan.H - 1);
				s.Score = s.Clear + s.Uneven * 6 + s.Gaps * 4 + s.Trees * 15 + s.Liquid * 0.5 + s.Dist * 0.15 + (s.Built > 0 || s.Protected ? 100000 : 0);
				all.Add(s);
			}
			var picked = new List<Site>();
			foreach (var s in all.OrderBy(a => a.Score))
			{
				if (picked.Any(o => Math.Abs(o.X - s.X) < Math.Max(4, plan.W / 2))) continue;
				picked.Add(s);
				if (picked.Count >= max) break;
			}
			return picked;
		}

		internal static string SiteJson(Site s) =>
			"{\"x\":" + s.X + ",\"y\":" + s.Y + ",\"clear\":" + s.Clear + ",\"uneven\":" + s.Uneven + ",\"gaps\":" + s.Gaps + ",\"trees\":" + s.Trees
			+ ",\"liquid\":" + s.Liquid + ",\"built\":" + s.Built + ",\"protected\":" + (s.Protected ? "true" : "false") + ",\"dist\":" + s.Dist + "}";

		// x:设计稿左上角那一列。y 不给:设计稿最后一行落在这一段地面那一行(各列地面的中位数)。
		// from:人从哪一角开始 "left"/"right"/"auto"(人现在在工地哪半边就是哪边)
		public static bool StartDesign(ExactPlan plan, int x, int? y, string from, bool dry, int seconds, out string why, bool longArm = true, bool fx = true, bool replaceWalls = true)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (IsRunning) Finish("stopped", "重新开始");

			if (!DesignOrigin(plan, x, y, out int oy, out why)) return false;
			_ox = x; _oy = oy; _w = plan.W; _h = plan.H; _name = string.IsNullOrEmpty(plan.Name) ? "design" : plan.Name;
			int WX(int dx) => _ox + dx;
			int WY(int dy) => _oy + dy;

			_problems.Clear();
			_queue.Clear();
			_badStand.Clear();
			_critterNote = "";
			FxReset(fx);

			// 家具占着哪些格
			var thingAt = new ExactThing[plan.W, plan.H];
			foreach (var th in plan.Things)
				for (int a = 0; a < th.W; a++)
					for (int b = 0; b < th.H; b++) thingAt[th.X + a, th.Y + b] = th;
			_plan = new HashSet<(int, int)>();
			_planBlocks = new HashSet<(int, int)>();
			for (int dx = 0; dx < plan.W; dx++)
				for (int dy = 0; dy < plan.H; dy++)
				{
					if (plan.Tile[dx, dy] >= 0) { _plan.Add((dx, dy)); _planBlocks.Add((dx, dy)); }
					else if (thingAt[dx, dy] != null) _plan.Add((dx, dy));
				}

			// 人从哪一角开始:站在那一角外面两格的地面上
			int pcx = (int)(p.Center.X / 16f);
			bool left = from == "left" || (from != "right" && pcx <= _ox + _w / 2);
			int sx = left ? _ox - 2 : _ox + _w + 1, sy = _oy + _h - 1;
			int Dist(int wx, int wy) => Math.Abs(wx - sx) + Math.Abs(wy - sy);

			var need = new Dictionary<string, (Mat mat, int n)>();
			var lack = new List<string>();
			void Need(string what, Mat mat, int n = 1) => need[what] = need.TryGetValue(what, out var o) ? (o.mat, o.n + n) : (mat, n);

			// 0. 站到起点
			_queue.Enqueue(new Step
			{
				Name = $"站到{(left ? "左" : "右")}下角外面 ({sx},{sy - 1})",
				Begin = () =>
				{
					var pl = Main.LocalPlayer;
					if (Math.Abs((int)(pl.Center.X / 16f) - sx) <= 3 && Math.Abs((int)((pl.position.Y + pl.height) / 16f) - sy) <= 4) return "";
					_approachJob = NavRunner.ReserveId();
					NavRunner.Go(_approachJob, new NearestStand(new TilePos(sx, sy - 1), 4));
					return null;
				},
				Busy = () => Approaching,
				Ok = () => true,   // 没走到也接着盖(每一步自己还会走近)
			});

			// 1. 清场(从上往下):要放东西但现在是别的东西的格、家具要占的格、屋里(有墙没方块)的格、点名要空着的格。设计稿没管的格不动
			bool IsDoor(int tile) => tile is TileID.ClosedDoor or TileID.OpenDoor;
			bool WrongHere(int dx, int dy)
			{
				var t = Main.tile[WX(dx), WY(dy)];
				if (!t.HasTile) return false;
				var th = thingAt[dx, dy];
				if (plan.Tile[dx, dy] >= 0) return !ExactTile(WX(dx), WY(dy), plan.Tile[dx, dy], plan.Styled[dx, dy], plan.Style[dx, dy]);
				if (th != null) return !(t.TileType == th.Tile || IsDoor(th.Tile) && IsDoor(t.TileType));
				return (plan.Wall[dx, dy] > 0 || plan.IsEmpty(dx, dy)) && !Main.tileCut[t.TileType];
			}
			int clear = 0;
			bool needAxe = false;
			// 顺序:从起点开始,每次挖离上一格最近的(一样近先挖上面的)。
			// 11-26 主播看四树林施工:「感觉很浪费时间,人物花费了大量时间在往返」——以前整张稿子从上到下逐行扫,
			// 108 格宽的稿子里两间树冠屋、两根树干离得远,每一行都要在它们之间来回跑
			var clearCells = new List<(int x, int y)>();
			for (int dy = 0; dy < plan.H; dy++)
				for (int dx = 0; dx < plan.W; dx++)
					if (WrongHere(dx, dy)) clearCells.Add((dx, dy));
			foreach (var (dx, dy) in NearestChain(clearCells, sx - _ox, sy - _oy))
				{
					int cx = WX(dx), cy = WY(dy), fdx = dx, fdy = dy;
					clear++;
					_queue.Enqueue(new Step
					{
						Name = $"清({cx},{cy})",
						Begin = () =>
						{
							if (!WrongHere(fdx, fdy)) return "";
							// 树根底下的方块原版不让挖(报 blocked):先把压着它的树砍了。Harvest 给到树上哪一格都按根砍、整棵倒;
							// 这一下算这一步的一次尝试,下一次再来挖这格(11-26 联机冒烟:2 格小设计落在大树脚下,清场卡住)
							if (UnderTree(cx, cy)) return Harvest.StartTile(cx, cy - 1, out string tw, force: true, noGather: true) ? null : tw;
							return Harvest.StartTile(cx, cy, out string w, force: true, noGather: true) ? null : w;
						},
						Busy = () => Harvest.IsRunning,
						Ok = () => !WrongHere(fdx, fdy),
						Why = () => $"{Harvest.Outcome} {Harvest.Reason}",
					});
					if (Main.tileAxe[Main.tile[cx, cy].TileType] || UnderTree(cx, cy)) needAxe = true;
				}
			if (needAxe) Need("斧头(砍掉碍事的树)", MatOf(it => it.axe > 0));

			// 2. 要铺墙的格上是别的墙:野生墙先砸(和模板一样);别种住房墙也砸了换成设计稿的
			//    (11-26 以前不换、只报,盖出来和预览不一样;replace_walls=false 可以回到不换)
			var wildCells = new HashSet<(int x, int y)>();
			int otherWalls = 0, wildWalls = 0;
			int ox0 = _ox, oy0 = _oy;
			bool WrongWall(int wx, int wy)
			{
				int dx = wx - ox0, dy = wy - oy0;
				if (dx < 0 || dy < 0 || dx >= plan.W || dy >= plan.H) return false;
				int now = Main.tile[wx, wy].WallType;
				if (plan.IsNoWall(dx, dy)) return now != 0;   // 点名不能有墙的格:什么墙都砸
				if (plan.Wall[dx, dy] <= 0) return false;
				return now != 0 && now != plan.Wall[dx, dy] && (replaceWalls || !Main.wallHouse[now]);
			}
			for (int dx = 0; dx < plan.W; dx++)
				for (int dy = 0; dy < plan.H; dy++)
				{
					int want = plan.Wall[dx, dy], now = Main.tile[WX(dx), WY(dy)].WallType;
					if (plan.IsNoWall(dx, dy)) { if (now != 0) { wildWalls++; wildCells.Add((WX(dx), WY(dy))); } continue; }
					if (want <= 0 || now == 0 || now == want) continue;
					if (Main.wallHouse[now]) { otherWalls++; if (replaceWalls) wildCells.Add((WX(dx), WY(dy))); }
					else { wildWalls++; wildCells.Add((WX(dx), WY(dy))); }
				}
			if (wildCells.Count > 0)
				_queue.Enqueue(new Step
				{
					Name = $"砸掉不对的墙 {wildCells.Count} 格",
					Begin = () => Hammer.Start(wildCells, out string w, WrongWall) ? null : w,
					Busy = () => Hammer.IsRunning,
					Ok = () => !wildCells.Any(c => WrongWall(c.x, c.y)),
					Why = () => Hammer.Reason,
				});
			if (otherWalls > 0 && !replaceWalls) _problems.Add($"有 {otherWalls} 格已经铺着别种住房墙,没换成设计稿的墙(replace_walls 关着)");

			// 3. 方块和墙一起,从人那一角往对角推。同一格墙先铺(孤零零的平台靠背后的墙才放得上);离得一样远的先放下面的
			var wave = new List<(int d, int kind, int dx, int dy)>();   // kind:0 墙 1 前景
			for (int dx = 0; dx < plan.W; dx++)
				for (int dy = 0; dy < plan.H; dy++)
				{
					if (plan.Wall[dx, dy] > 0) wave.Add((Dist(WX(dx), WY(dy)), 0, dx, dy));
					if (plan.Tile[dx, dy] >= 0) wave.Add((Dist(WX(dx), WY(dy)), 1, dx, dy));
				}
			int tiles = 0, walls = 0;
			// 这一趟每格只试一次:放不上的(原版不让在站着生物的格里放实心块,小动物、NPC 走过就会挡一下)先跳过,整趟推完回头补
			var retry = new List<(int x, int y, Func<bool> done, Func<string> put)>();
			foreach (var (_, kind, dx, dy) in WaveByBlocks(wave, sx - _ox, sy - _oy))
			{
				int fxx = WX(dx), fyy = WY(dy), idx = _fx.Count;
				if (kind == 0)
				{
					int wall = plan.Wall[dx, dy];
					int now = Main.tile[fxx, fyy].WallType;
					if (!replaceWalls && now != 0 && now != wall && Main.wallHouse[now]) continue;   // 别种住房墙:说了不换(上面报过了)
					var wm = MatOf(it => it.createWall == wall);
					bool Laid() => Main.tile[fxx, fyy].WallType == wall;
					string Lay()
					{
						int wi = wm.Now(Main.LocalPlayer);
						if (wi <= 0) return "身上没有了";
						var one = new List<(int, int)> { (fxx, fyy) };
						if (Far(fxx, fyy) && StartApproachWalls(one)) return null;
						PaintPrep(plan.WallPaint[dx, dy]);
						return PlaceWalls.Start(wi.ToString(), one, out string w) ? null : w;
					}
					if (!Laid()) { walls++; Need($"墙 w{wall} {ItemName(wm.Ok)}", wm); }
					_fx.Add(new FxItem { Item = () => wm.Now(Main.LocalPlayer), X = fxx, Y = fyy, Kind = 0, Done = Laid });
					retry.Add((fxx, fyy, Laid, Lay));
					_queue.Enqueue(new Step
					{
						Name = $"墙({fxx},{fyy})",
						Begin = () => Laid() ? "" : FxWait(idx) ? FxHold() : Lay(),
						Busy = () => FxWait(idx) || PlaceWalls.IsRunning || Approaching,
						Ok = Laid,
						Why = () => $"{PlaceWalls.Outcome} {PlaceWalls.Reason}",
						Tries = MaxTries - 1,
					});
				}
				else
				{
					int id = plan.Tile[dx, dy], style = plan.Style[dx, dy];
					bool styled = plan.Styled[dx, dy];
					var tm = MatOf(it => it.createTile == id && it.createWall <= 0 && (!styled || it.placeStyle == style));
					bool Placed() => ExactTile(fxx, fyy, id, styled, style);
					if (!Placed()) { tiles++; Need($"{(styled ? $"{id}.{style}" : id.ToString())} {ItemName(tm.Ok)}", tm); }
					_fx.Add(new FxItem { Item = () => tm.Now(Main.LocalPlayer), X = fxx, Y = fyy, Kind = 1, Done = Placed });
					bool solid = Main.tileSolid[id] && !Main.tileSolidTop[id];
					string PutTile()
					{
						if (solid) ShooCritters(fxx, fyy);
						PaintPrep(plan.TilePaint[dx, dy]);
						return PutMat(tm, fxx, fyy);
					}
					retry.Add((fxx, fyy, Placed, PutTile));
					_queue.Enqueue(new Step
					{
						Name = $"块({fxx},{fyy})",
						Begin = () => Placed() ? "" : FxWait(idx) ? FxHold() : PutTile(),
						Busy = () => FxWait(idx) || PutBusy(),
						Ok = Placed,
						Why = () => $"{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}",
						Tries = MaxTries - 1,
					});
				}
			}

			// 3.5 回头补:上一趟没放上的轮着再试(放上一格算有进展,不算失败);还是放不上的在这里一并报
			_fxHoldFurniture = () => retry.Any(c => !c.done());
			int retryAt = 0;
			bool retryTook = false;
			string RetryLeft()
			{
				var left = retry.Where(c => !c.done()).ToList();
				return $"还有 {left.Count} 格没放上:{string.Join("、", left.Take(6).Select(c => $"({c.x},{c.y})"))}{(left.Count > 6 ? "…" : "")}"
					+ $"({PlaceAnywhere.Outcome} {PlaceAnywhere.Reason})。"
					+ (_critterNote.Length > 0 ? _critterNote + ";" : "空着、够得着却被原版拒绝的,多半是那格上站着 NPC 或怪(普通小动物会自己拍掉);")
					+ "过一会儿用同样的参数再 /design_build 一次,只会补缺的";
			}
			_queue.Enqueue(new Step
			{
				Name = "补没放上的方块和墙",
				Begin = () =>
				{
					if (!retryTook) { retryTook = true; _problems.RemoveAll(s => s.StartsWith("块(") || s.StartsWith("墙(")); }   // 上一趟记的那些归这一步管
					var left = retry.Where(c => !c.done()).ToList();
					return left.Count == 0 ? "" : left[retryAt++ % left.Count].put();
				},
				Busy = () => PutBusy() || PlaceWalls.IsRunning,
				Ok = () => retry.All(c => c.done()),
				Left = () => retry.Count(c => !c.done()),
				Why = RetryLeft,
			});

			// 4. 家具:从起点开始一件接一件挑离上一件最近的(量它的左下角);光标对 左上角+原版的落点格
			int furn = 0;
			var thingOrder = NearestChain(plan.Things.Select(t => (t.X, t.Y + t.H - 1)).ToList(), sx - _ox, sy - _oy);
			var thingsLeft = plan.Things.ToList();
			var thingsInOrder = new List<ExactThing>();
			foreach (var (tx, ty) in thingOrder)
			{
				int ti = thingsLeft.FindIndex(t => t.X == tx && t.Y + t.H - 1 == ty);
				thingsInOrder.Add(thingsLeft[ti]);
				thingsLeft.RemoveAt(ti);
			}
			foreach (var th0 in thingsInOrder)
			{
				var th = th0;
				int x0 = WX(th.X), y0 = WY(th.Y), cx = x0 + th.OX, cy = y0 + th.OY, idx = _fx.Count;
				int wantDir = DirOf(th.Tile, th.Style, th.Alt);
				var fm = MatOf(it => it.createTile == th.Tile && it.placeStyle == th.Style && it.createWall <= 0);
				bool Placed()
				{
					var t = Main.tile[x0, y0];
					return t.HasTile && (t.TileType == th.Tile || IsDoor(th.Tile) && IsDoor(t.TileType));
				}
				// 家具位上有别的东西(施工垫的方块之类)先挖掉
				List<(int x, int y)> Blockers()
				{
					var list = new List<(int, int)>();
					for (int a = 0; a < th.W; a++)
						for (int b = 0; b < th.H; b++)
						{
							var t = Main.tile[x0 + a, y0 + b];
							if (t.HasTile && t.TileType != th.Tile && !Main.tileCut[t.TileType]) list.Add((x0 + a, y0 + b));
						}
					return list;
				}
				// 它脚下(吊着的是头顶)那一排里,设计稿要放方块、现在还没放对的格。有就先不摆:
				// 硬摆的话放置原语会在那格垫一块临时方块撑住它,下次补那格时先清垫块,家具跟着掉
				// (11-26 联机实测:底排两格被史莱姆挡着,床垫着两块临时块摆上了;重跑补底排,床掉了)
				var tod = TileObjectData.GetTileData(th.Tile, th.Style, th.Alt);
				bool needBelow = tod == null || tod.AnchorBottom.type != AnchorType.None;
				bool needAbove = tod != null && tod.AnchorTop.type != AnchorType.None;
				string SupportLacking()
				{
					foreach (var (need, row) in new[] { (needBelow, th.Y + th.H), (needAbove, th.Y - 1) })
					{
						if (!need || row < 0 || row >= plan.H) continue;
						for (int a = 0; a < th.W; a++)
						{
							int dx = th.X + a;
							if (plan.Tile[dx, row] < 0) continue;
							if (!ExactTile(WX(dx), WY(row), plan.Tile[dx, row], plan.Styled[dx, row], plan.Style[dx, row]))
								return $"它{(row > th.Y ? "脚下" : "头顶")}的 ({WX(dx)},{WY(row)}) 还没放上方块,家具先不摆;那格补上以后用同样的参数再 /design_build 一次";
						}
					}
					return null;
				}
				if (!Placed()) { furn++; Need($"{th.Key} {ItemName(fm.Ok)}", fm); }
				_fx.Add(new FxItem { Item = () => fm.Now(Main.LocalPlayer), X = x0 + th.W / 2, Y = y0 + th.H / 2, Kind = 2, Done = Placed });
				_queue.Enqueue(new Step
				{
					Name = $"家具 {th.Key}({x0},{y0})",
					Begin = () =>
					{
						if (Placed()) return "";
						if (SupportLacking() is { } lacking) return lacking;
						var blk = Blockers();
						if (blk.Count > 0) return Harvest.StartTile(blk[0].x, blk[0].y, out string bw, force: true, noGather: true) ? null : bw;
						if (FxWait(idx)) return FxHold();
						if (wantDir != 0) ForceDir(th, wantDir);
						PaintPrep(th.Paint);
						return PutMat(fm, cx, cy);
					},
					Busy = () => FxWait(idx) || PutBusy() || Harvest.IsRunning,
					Ok = Placed,
					Left = () => Placed() ? 0 : Blockers().Count + 1,
					Why = () => $"{PlaceAnywhere.Outcome} {PlaceAnywhere.Reason}",
				});
			}

			// 5. 锤形状(半砖、斜坡),也从那一角往对角敲
			var shapes = new List<(int x, int y, byte want)>();
			for (int dx = 0; dx < plan.W; dx++)
				for (int dy = 0; dy < plan.H; dy++)
					if (plan.Tile[dx, dy] >= 0 && plan.Shape[dx, dy] != 0) shapes.Add((WX(dx), WY(dy), plan.Shape[dx, dy]));
			{
				var want = shapes.ToDictionary(c => (c.x, c.y), c => c.want);
				shapes = NearestChain(shapes.Select(c => (c.x, c.y)).ToList(), sx, sy).Select(c => (c.x, c.y, want[(c.x, c.y)])).ToList();
			}
			int toShape = shapes.Count(c => (byte)Main.tile[c.x, c.y].BlockType != c.want || !Main.tile[c.x, c.y].HasTile);
			if (shapes.Count > 0)
			{
				if (toShape > 0) Need("锤子(锤半砖/斜坡)", MatOf(it => it.hammer > 0));
				_queue.Enqueue(new Step
				{
					Name = $"锤形状 {shapes.Count} 格",
					Begin = () => Shaper.Left(shapes) == 0 ? "" : Shaper.Start(shapes, out string w) ? null : w,
					Busy = () => Shaper.IsRunning,
					Ok = () => Shaper.Left(shapes) == 0,
					Left = () => Shaper.Left(shapes),
					Why = () => $"还有 {Shaper.Left(shapes)} 格没敲成:{Shaper.Reason}",
				});
			}

			// 5.3 刮旧漆:设计稿这格不带漆,世界里那格(是对的东西,不会被清掉重放)却带着漆。同一格先刮前景再刮墙
			var scrapeCells = new List<(int x, int y, bool wall)>();
			for (int dx = 0; dx < plan.W; dx++)
				for (int dy = 0; dy < plan.H; dy++)
				{
					int wx = WX(dx), wy = WY(dy), id = plan.Tile[dx, dy];
					var t = Main.tile[wx, wy];
					var th = thingAt[dx, dy];
					bool frontKeepsPaint = id >= 0 ? plan.TilePaint[dx, dy] > 0 : th != null && th.Paint > 0;
					bool frontThere = id >= 0 ? ExactTile(wx, wy, id, plan.Styled[dx, dy], plan.Style[dx, dy]) : th != null && t.HasTile && t.TileType == th.Tile;
					if (!frontKeepsPaint && frontThere && t.TileColor > 0) scrapeCells.Add((wx, wy, false));
					// 前景要留着漆的格,后面的墙刮不了(漆铲先刮前景),不进这里
					if (plan.Wall[dx, dy] > 0 && plan.WallPaint[dx, dy] == 0 && t.WallType == plan.Wall[dx, dy] && t.WallColor > 0 && !frontKeepsPaint)
						scrapeCells.Add((wx, wy, true));
				}
			scrapeCells = scrapeCells.OrderBy(c => Dist(c.x, c.y)).ThenBy(c => c.wall).ToList();
			int toScrape = scrapeCells.Count;
			bool hasScraper = Scraper.ToolSlot(p) >= 0;
			if (toScrape > 0)
				_queue.Enqueue(new Step
				{
					Name = $"刮旧漆 {toScrape} 格",
					Begin = () => Scraper.Left(scrapeCells) == 0 ? "" : Scraper.Start(scrapeCells, out string w) ? null : w,
					Busy = () => Scraper.IsRunning,
					Ok = () => Scraper.Left(scrapeCells) == 0,
					Left = () => Scraper.Left(scrapeCells),
					Why = () => $"还有 {Scraper.Left(scrapeCells)} 格旧漆没刮掉:{Scraper.Reason}",
					Tries = MaxTries - 1,
				});

			// 5.5 刷漆:方块、墙、家具占的每一格(原版刷一下只刷一格)。一种颜色刷完再换下一种,同一种颜色里也从那一角往对角刷
			var paintCells = new List<(int x, int y, bool wall, byte paint)>();
			var paintNeed = new SortedDictionary<int, int>();
			bool needBrush = false, needRoller = false;
			void WantPaint(int wx, int wy, bool wall, byte paint, bool placedNow)
			{
				paintCells.Add((wx, wy, wall, paint));
				var t = Main.tile[wx, wy];
				if (placedNow && (wall ? t.WallColor : t.TileColor) == paint) return;   // 已经是这个颜色
				paintNeed[paint] = paintNeed.GetValueOrDefault(paint) + 1;
				// 带着喷漆器、这格又还没放:放的时候顺手就刷了,用不着刷子
				if (!p.autoPaint || placedNow) { if (wall) needRoller = true; else needBrush = true; }
			}
			for (int dx = 0; dx < plan.W; dx++)
				for (int dy = 0; dy < plan.H; dy++)
				{
					if (plan.Tile[dx, dy] >= 0 && plan.TilePaint[dx, dy] > 0)
						WantPaint(WX(dx), WY(dy), false, plan.TilePaint[dx, dy], ExactTile(WX(dx), WY(dy), plan.Tile[dx, dy], plan.Styled[dx, dy], plan.Style[dx, dy]));
					if (plan.Wall[dx, dy] > 0 && plan.WallPaint[dx, dy] > 0)
						WantPaint(WX(dx), WY(dy), true, plan.WallPaint[dx, dy], Main.tile[WX(dx), WY(dy)].WallType == plan.Wall[dx, dy]);
				}
			foreach (var th in plan.Things.Where(t => t.Paint > 0))
			{
				var corner = Main.tile[WX(th.X), WY(th.Y)];
				bool placedNow = corner.HasTile && corner.TileType == th.Tile;
				for (int a = 0; a < th.W; a++)
					for (int b = 0; b < th.H; b++) WantPaint(WX(th.X + a), WY(th.Y + b), false, (byte)th.Paint, placedNow);
			}
			paintCells = paintCells.OrderBy(c => c.paint).ThenBy(c => Dist(c.x, c.y)).ToList();
			foreach (var (id, n) in paintNeed)
			{
				var pm = MatOf(it => it.paint == id && it.paintCoating == 0);
				Need($"漆 {id} {ItemName(pm.Ok)}", pm, n);
			}
			if (needBrush) Need("漆刷(刷方块和家具)", MatOf(it => it.type is ItemID.Paintbrush or ItemID.SpectrePaintbrush));
			if (needRoller) Need("漆滚(刷墙)", MatOf(it => it.type is ItemID.PaintRoller or ItemID.SpectrePaintRoller));
			int toPaint = paintNeed.Values.Sum();
			if (paintCells.Count > 0)
				_queue.Enqueue(new Step
				{
					Name = $"刷漆 {paintCells.Count} 格",
					Begin = () => Painter.Left(paintCells) == 0 ? "" : Painter.Start(paintCells, out string w) ? null : w,
					Busy = () => Painter.IsRunning,
					Ok = () => Painter.Left(paintCells) == 0,
					Left = () => Painter.Left(paintCells),
					Why = () => $"还有 {Painter.Left(paintCells)} 格没刷上:{Painter.Reason}",
				});

			// 6. 清施工垫的方块:屋里(有墙、不放方块不放家具)的格,和设计稿没管、开工前本来空着的格,上面多出来的实心块;
			//    点名要空着的格上不管多出来什么;还有导航为了走近垫的柱子、小桥(平台也算,工地外面的也算——它们有账,见 NavScaffold)
			var emptyBefore = new HashSet<(int, int)>();
			int keepClear = 0;
			for (int dx = 0; dx < plan.W; dx++)
				for (int dy = 0; dy < plan.H; dy++)
				{
					if (plan.IsEmpty(dx, dy) || plan.IsNoWall(dx, dy)) keepClear++;
					if (plan.Tile[dx, dy] < 0 && thingAt[dx, dy] == null && (plan.Wall[dx, dy] > 0 || plan.IsEmpty(dx, dy) || !Main.tile[WX(dx), WY(dy)].HasTile)) emptyBefore.Add((dx, dy));
				}
			uint buildStart = Main.GameUpdateCount;
			List<(int x, int y)> Scaffold()
			{
				var list = new List<(int, int)>();
				foreach (var (dx, dy) in emptyBefore)
				{
					var t = Main.tile[WX(dx), WY(dy)];
					if (!t.HasTile) continue;
					if (plan.IsEmpty(dx, dy) ? !Main.tileCut[t.TileType] : Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !Main.tileFrameImportant[t.TileType])
						list.Add((WX(dx), WY(dy)));
				}
				foreach (var e in NavStrays(plan, ox0, oy0, buildStart))
					if (!list.Contains((e.X, e.Y))) list.Add((e.X, e.Y));
				return list;
			}
			bool facingChecked = false;
			_queue.Enqueue(new Step
			{
				Name = "清施工垫的方块",
				Begin = () =>
				{
					// 这是最后一步:顺手把"物块落地和摆出来差几帧"的统计接到计划后面,再核对一遍分左右的家具朝向对不对
					if (_fxOn && !PlanJson.Contains("\"fx_sync\"") && PlanJson.EndsWith("}"))
						PlanJson = PlanJson[..^1] + ",\"fx_sync\":" + FxSyncJson() + "}";
					if (!facingChecked)
					{
						facingChecked = true;
						var wrong = plan.Things.Where(t => DirOf(t.Tile, t.Style, t.Alt) != 0).Where(t =>
						{
							var corner = Main.tile[WX(t.X), WY(t.Y)];
							return corner.HasTile && corner.TileType == t.Tile && (corner.TileFrameX != t.FX || corner.TileFrameY != t.FY);
						}).ToList();
						if (wrong.Count > 0)
							_problems.Add($"有 {wrong.Count} 件家具摆出来的朝向和设计稿不一样:{string.Join("、", wrong.Take(5).Select(t => $"{t.Key}({WX(t.X)},{WY(t.Y)})"))}");
					}
					var left2 = Scaffold();
					if (left2.Count == 0) return "";
					// 垫的都是自己身上的材料,拆下来捡回去(清场挖出来的杂物才不捡)
					return Harvest.StartTile(left2[0].x, left2[0].y, out string w, force: true) ? null : w;
				},
				Busy = () => Harvest.IsRunning,
				Ok = () => Scaffold().Count == 0,
				Left = () => Scaffold().Count,
				Why = () => $"还剩 {Scaffold().Count} 格:{Harvest.Outcome} {Harvest.Reason}",
			});

			foreach (var (what, (mat, n)) in need)
			{
				int have = mat.Stock(p);
				if (have >= n) continue;
				// 壁炉、篝火、心灯这类放置类增益物,模组会自动收一个进存钱罐(Actions/BuffStations.cs),身上只带一个就"没有"了
				int banked = 0;
				foreach (var it in p.bank.item) if (it != null && !it.IsAir && mat.Ok(it)) banked += it.stack;
				lack.Add((have == 0 ? $"{what} 要{n}身上没有" : $"{what} 要{n}有{have}")
					+ (banked > 0 ? $"(存钱罐里有 {banked} 个:放置类增益物会被自动收一个进存钱罐,多备一个,或者先 /buff_stations 关掉)" : ""));
			}

			_total = _queue.Count;
			PlanJson = "{\"design\":\"" + J(_name) + "\",\"top_left\":[" + _ox + "," + _oy + "],\"size\":[" + _w + "," + _h + "]"
				+ ",\"start_corner\":\"" + (left ? "left" : "right") + "\",\"stand\":[" + sx + "," + (sy - 1) + "]"
				+ ",\"clear\":" + clear + ",\"wild_walls\":" + wildWalls + ",\"other_walls\":" + otherWalls + ",\"replace_walls\":" + (replaceWalls ? "true" : "false")
				+ ",\"tiles\":" + tiles + ",\"walls\":" + walls + ",\"furniture\":" + furn + ",\"shapes\":" + toShape + ",\"paint\":" + toPaint + ",\"sprayer\":" + (p.autoPaint ? "true" : "false")
				+ ",\"scrape\":" + toScrape + ",\"scraper\":" + (hasScraper ? "true" : "false")
				+ ",\"keep_clear\":" + keepClear
				+ ",\"steps\":" + _total
				+ ",\"missing\":[" + string.Join(",", lack.Select(s => "\"" + J(s) + "\"")) + "]}";
			DiagLog.Write($"{Log} 设计稿 {_name} 左上({_ox},{_oy}) {_w}×{_h} 从{(left ? "左" : "右")}下角起 清{clear} 野生墙{wildWalls} 别种住房墙{otherWalls} 方块{tiles} 墙{walls} 家具{furn} 形状{toShape} 刮漆{toScrape} 共{_total}步"
				+ (lack.Count > 0 ? " 缺:" + string.Join(";", lack) : ""));
			if (dry) { Outcome = "planned"; Reason = ""; _queue.Clear(); FxReset(false); return true; }
			if (lack.Count > 0) { why = "材料不够:" + string.Join(";", lack); _queue.Clear(); FxReset(false); return false; }

			_doneSteps = 0;
			_cur = null;
			if (longArm && !Concessions.LongArmOn) { Concessions.LongArmBegin(); _arm = true; }
			_sprayWas = p.builderAccStatus[3];
			_designPlan = plan;   // 结束时拿它和世界对一遍(DesignRelease)
			// 喷漆器只许喷"放下去的正是设计稿要的东西、而且设计稿要它带漆"的格(Core/SprayGuard.cs):
			// 放置原语垫的临时块、放墙时原版顺手填的邻格、施工中自动插的火把都不在此列,不染、不耗漆
			int gx = _ox, gy = _oy;
			SprayGuard.Want = (wx, wy, wall) =>
			{
				int dx = wx - gx, dy = wy - gy;
				if (dx < 0 || dy < 0 || dx >= plan.W || dy >= plan.H) return 0;
				var t = Main.tile[wx, wy];
				if (wall) return plan.Wall[dx, dy] > 0 && t.WallType == plan.Wall[dx, dy] ? plan.WallPaint[dx, dy] : 0;
				if (plan.Tile[dx, dy] >= 0) return t.HasTile && t.TileType == plan.Tile[dx, dy] ? plan.TilePaint[dx, dy] : 0;
				var th = thingAt[dx, dy];
				return th != null && t.HasTile && t.TileType == th.Tile ? th.Paint : 0;
			};
			_t0 = Main.GameUpdateCount;
			_deadline = Main.GameUpdateCount + (uint)(Math.Clamp(seconds <= 0 ? 1800 : seconds, 60, 3600) * 60);
			Outcome = "running";
			Reason = "";
			_ph = Ph.Run;
			_travelTries = 0;
			if (SiteDistCells(p) > TravelCells)
			{
				_ph = Ph.Travel; _travelTries = 1;
				RecedingNav.Start(SiteCx, SiteCy, RecedingNav.Mode.Stand);
				DiagLog.Write($"{Log} 离工地 {SiteDistCells(p):0} 格,先走过去到 ({SiteCx},{SiteCy})");
			}
			return true;
		}

		// ---- 刷漆 ----
		// 漆刷(方块、家具)/漆滚(墙)对着那格按住:原版每 10 帧刷一下光标所在的那一格(Player.PlaceThing_Paintbrush / PaintRoller),
		// 用的是背包里排最前的那罐漆,所以每格先 PaintFront 把要的颜色换到最前。那种漆用完了、没刷子、够不着的跳过并报出来
		static class Painter
		{
			static List<(int x, int y, bool wall, byte paint)> _cells;
			static readonly HashSet<int> _skip = new();
			static int _i, _ticks, _job, _fails;
			static bool _holding;
			public static bool IsRunning;
			public static string Reason = "";
			const int MaxTicks = 150;

			static bool Done((int x, int y, bool wall, byte paint) c)
			{
				var t = Main.tile[c.x, c.y];
				return c.wall ? t.WallType == 0 || t.WallColor == c.paint : !t.HasTile || t.TileColor == c.paint;   // 没摆上的不归这里管
			}
			public static int Left(List<(int x, int y, bool wall, byte paint)> cells) => cells.Count(c => !Done(c));

			static int ToolSlot(Player p, bool wall)
			{
				int best = -1, boost = int.MinValue;
				for (int i = 0; i < 50; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir) continue;
					bool fits = wall ? it.type is ItemID.PaintRoller or ItemID.SpectrePaintRoller : it.type is ItemID.Paintbrush or ItemID.SpectrePaintbrush;
					if (fits && it.tileBoost > boost) { boost = it.tileBoost; best = i; }
				}
				return best;
			}

			public static bool Start(List<(int x, int y, bool wall, byte paint)> cells, out string why)
			{
				why = "";
				var p = Main.LocalPlayer;
				if (cells.Any(c => !c.wall && !Done(c)) && ToolSlot(p, false) < 0) { why = "身上没有漆刷(刷方块和家具要漆刷)"; return false; }
				if (cells.Any(c => c.wall && !Done(c)) && ToolSlot(p, true) < 0) { why = "身上没有漆滚(刷墙要漆滚)"; return false; }
				_cells = cells; _skip.Clear(); _i = 0; _ticks = 0; _job = 0; _fails = 0; Reason = "";
				IsRunning = true;
				return true;
			}

			public static void Stop()
			{
				if (!IsRunning) return;
				IsRunning = false;
				Release();
				PaintRestore();
				if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
				_job = 0;
			}

			static void Release()
			{
				if (_holding && Main.LocalPlayer is { } p) p.controlUseItem = false;
				_holding = false;
				AxisLock.Release(Owner);
			}

			static bool InRange(Player p, Item it, int x, int y)
			{
				int rx = Player.tileRangeX + it.tileBoost + p.blockRange, ry = Player.tileRangeY + it.tileBoost + p.blockRange;
				return p.position.X / 16f - rx <= x && (p.position.X + p.width) / 16f + rx - 1f >= x
					&& p.position.Y / 16f - ry <= y && (p.position.Y + p.height) / 16f + ry - 2f >= y;
			}

			static void SkipCurrent(string why)
			{
				var c = _cells[_i];
				DiagLog.Write($"{Log} 漆({c.x},{c.y}) {(c.wall ? "墙" : "块")} 要 {c.paint} 号:{why},跳过");
				Reason = $"({c.x},{c.y}) {why}";
				_skip.Add(_i);
			}

			public static void Tick()
			{
				if (!IsRunning) return;
				var p = Main.LocalPlayer;
				if (p == null || !p.active || p.dead) { Stop(); return; }
				while (_i < _cells.Count && (Done(_cells[_i]) || _skip.Contains(_i))) { _i++; _ticks = 0; _fails = 0; }
				if (_i >= _cells.Count) { Stop(); return; }
				var c = _cells[_i];
				int slot = ToolSlot(p, c.wall);
				if (slot < 0) { Release(); SkipCurrent(c.wall ? "漆滚不见了" : "漆刷不见了"); return; }

				if (_job != 0)
				{
					if (NavRunner.IsActive && NavRunner.CurrentId == _job) return;
					_job = 0;
				}
				var tool = p.inventory[slot];
				if (!InRange(p, tool, c.x, c.y))
				{
					Release();
					if (++_fails > 4) { SkipCurrent("走不到够得着它的地方"); return; }
					_job = NavRunner.ReserveId();
					NavRunner.Go(_job, new NearestStand(new TilePos(c.x, c.y + 1), 3));
					return;
				}
				if (!PaintFront(c.paint)) { Release(); SkipCurrent($"身上没有 {c.paint} 号漆了"); return; }
				if (Combat.Enabled && AgentPermissions.Attack && Combat.HasTarget(p)) { Release(); return; }
				if (++_ticks > MaxTicks) { Release(); SkipCurrent("刷了半天没上色"); return; }
				if (!AxisLock.Has(Owner, Ax.Use))
				{
					string holder = AxisLock.Held(Ax.Use);
					if (holder is "combat") AxisLock.Release(holder);
					if (!AxisLock.Take(Owner, Ax.Use, () => IsRunning)) return;
				}
				p.selectedItem = PlaceAction.HomeSlot(slot);
				Cursor.AimTile(c.x, c.y);
				p.controlUseItem = true;
				_holding = true;
			}
		}

		// ---- 刮旧漆 ----
		// 设计稿这格不带漆、世界里那格原来带着漆(以前刷的、别人刷的):不刮的话盖出来和预览不一样。
		// 漆铲对着那格按住(Player.PlaceThing_PaintScrapper_TryScrapping):原版先刮前景(方块/家具)的漆,前景没漆才刮墙的。
		// 所以"前景要留着漆、只刮后面墙"的格刮不了(一刮先掉前景的漆),那种格不进这里,验收时报出来
		static class Scraper
		{
			static List<(int x, int y, bool wall)> _cells;
			static readonly HashSet<int> _skip = new();
			static int _i, _ticks, _job, _fails;
			static bool _holding;
			public static bool IsRunning;
			public static string Reason = "";
			const int MaxTicks = 150;

			static bool Done((int x, int y, bool wall) c)
			{
				var t = Main.tile[c.x, c.y];
				return c.wall ? t.WallType == 0 || t.WallColor == 0 : !t.HasTile || t.TileColor == 0;
			}
			public static int Left(List<(int x, int y, bool wall)> cells) => cells.Count(c => !Done(c));

			public static int ToolSlot(Player p)
			{
				for (int i = 0; i < 50; i++)
				{
					var it = p.inventory[i];
					if (it != null && !it.IsAir && it.type < ItemID.Sets.IsPaintScraper.Length && ItemID.Sets.IsPaintScraper[it.type]) return i;
				}
				return -1;
			}

			public static bool Start(List<(int x, int y, bool wall)> cells, out string why)
			{
				why = "";
				if (ToolSlot(Main.LocalPlayer) < 0) { why = $"身上没有漆铲,{Left(cells)} 格旧漆没刮(带一把漆铲,用同样的参数再 /design_build 一次)"; return false; }
				_cells = cells; _skip.Clear(); _i = 0; _ticks = 0; _job = 0; _fails = 0; Reason = "";
				IsRunning = true;
				return true;
			}

			public static void Stop()
			{
				if (!IsRunning) return;
				IsRunning = false;
				Release();
				if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
				_job = 0;
			}

			static void Release()
			{
				if (_holding && Main.LocalPlayer is { } p) p.controlUseItem = false;
				_holding = false;
				AxisLock.Release(Owner);
			}

			static bool InRange(Player p, Item it, int x, int y)
			{
				int rx = Player.tileRangeX + it.tileBoost + p.blockRange, ry = Player.tileRangeY + it.tileBoost + p.blockRange;
				return p.position.X / 16f - rx <= x && (p.position.X + p.width) / 16f + rx - 1f >= x
					&& p.position.Y / 16f - ry <= y && (p.position.Y + p.height) / 16f + ry - 2f >= y;
			}

			static void SkipCurrent(string why)
			{
				var c = _cells[_i];
				DiagLog.Write($"{Log} 刮漆({c.x},{c.y}) {(c.wall ? "墙" : "块")}:{why},跳过");
				Reason = $"({c.x},{c.y}) {why}";
				_skip.Add(_i);
			}

			public static void Tick()
			{
				if (!IsRunning) return;
				var p = Main.LocalPlayer;
				if (p == null || !p.active || p.dead) { Stop(); return; }
				while (_i < _cells.Count && (Done(_cells[_i]) || _skip.Contains(_i))) { _i++; _ticks = 0; _fails = 0; }
				if (_i >= _cells.Count) { Stop(); return; }
				var c = _cells[_i];
				int slot = ToolSlot(p);
				if (slot < 0) { Release(); SkipCurrent("漆铲不见了"); return; }

				if (_job != 0)
				{
					if (NavRunner.IsActive && NavRunner.CurrentId == _job) return;
					_job = 0;
				}
				var tool = p.inventory[slot];
				if (!InRange(p, tool, c.x, c.y))
				{
					Release();
					if (++_fails > 4) { SkipCurrent("走不到够得着它的地方"); return; }
					_job = NavRunner.ReserveId();
					NavRunner.Go(_job, new NearestStand(new TilePos(c.x, c.y + 1), 3));
					return;
				}
				if (Combat.Enabled && AgentPermissions.Attack && Combat.HasTarget(p)) { Release(); return; }
				if (++_ticks > MaxTicks) { Release(); SkipCurrent("刮了半天没刮掉"); return; }
				if (!AxisLock.Has(Owner, Ax.Use))
				{
					string holder = AxisLock.Held(Ax.Use);
					if (holder is "combat") AxisLock.Release(holder);
					if (!AxisLock.Take(Owner, Ax.Use, () => IsRunning)) return;
				}
				p.selectedItem = PlaceAction.HomeSlot(slot);
				Cursor.AimTile(c.x, c.y);
				p.controlUseItem = true;
				_holding = true;
			}
		}

		// ---- 锤形状 ----
		// 原版(Player.ItemCheck_UseMiningTools_TryPoundingTile):锤子对着实心块/平台敲一下换一种形状,几种形状转着圈来;
		// 两下之间要松开按键(poundRelease)。所以:按一帧 → 等挥完 → 空一帧 → 看形状对了没,不对再按。敲不动的(上面压着东西等)到次数就跳过、报出来
		// 【就近顺序】(11-26 四树林:清场逐行扫、对角波按离起点角的距离排,大稿子里几处分开的东西会被串成"来回跑")
		// 从 (x0,y0) 开始,每次挑离上一格最近的(曼哈顿);一样近先挑上面的。几千格 O(n²) 只在开工排计划时算一次
		static List<(int x, int y)> NearestChain(List<(int x, int y)> cells, int x0, int y0)
		{
			var left = new List<(int x, int y)>(cells);
			var order = new List<(int x, int y)>(cells.Count);
			int cx = x0, cy = y0;
			while (left.Count > 0)
			{
				int bi = 0;
				long bd = long.MaxValue;
				for (int i = 0; i < left.Count; i++)
				{
					var c = left[i];
					long d = (long)(Math.Abs(c.x - cx) + Math.Abs(c.y - cy)) * 4096 + c.y;
					if (d < bd) { bd = d; bi = i; }
				}
				var b = left[bi];
				left[bi] = left[^1];
				left.RemoveAt(left.Count - 1);
				order.Add(b);
				cx = b.x; cy = b.y;
			}
			return order;
		}

		// 方块和墙按块走:稿子切成 16×16 的块,从起点开始每次去离上一块收尾处最近的块;
		// 块里照旧从离人那一侧的下角往对角推(主播 11-26 要的"从人物位置朝对角线依次放置"),同一格墙先铺、一样远先放下面的
		const int WaveBlock = 16;
		static IEnumerable<(int d, int kind, int dx, int dy)> WaveByBlocks(List<(int d, int kind, int dx, int dy)> wave, int x0, int y0)
		{
			var blocks = wave.GroupBy(w => (w.dx / WaveBlock, w.dy / WaveBlock)).ToDictionary(g => g.Key, g => g.ToList());
			int cx = x0, cy = y0;
			while (blocks.Count > 0)
			{
				var key = blocks.OrderBy(kv => kv.Value.Min(w => Math.Abs(w.dx - cx) + Math.Abs(w.dy - cy))).First().Key;
				var cells = blocks[key];
				blocks.Remove(key);
				int minX = cells.Min(c => c.dx), maxX = cells.Max(c => c.dx), maxY = cells.Max(c => c.dy);
				int kx = cx <= (minX + maxX) / 2 ? minX : maxX, ky = maxY;
				var sorted = cells.OrderBy(c => Math.Abs(c.dx - kx) + Math.Abs(c.dy - ky)).ThenBy(c => c.kind).ThenByDescending(c => c.dy).ToList();
				foreach (var c in sorted) yield return c;
				cx = sorted[^1].dx; cy = sorted[^1].dy;
			}
		}

		static class Shaper
		{
			static List<(int x, int y, byte want)> _cells;
			static readonly HashSet<int> _skip = new();
			static int _i, _ticks, _hits, _job, _fails;
			static bool _holding;
			static string _diag = "";
			public static bool IsRunning;
			public static string Reason = "";
			const int MaxHits = 14, MaxTicks = 480;

			static bool Done((int x, int y, byte want) c)
			{
				var t = Main.tile[c.x, c.y];
				return !t.HasTile || (byte)t.BlockType == c.want;   // 方块没放上的不归这里管
			}
			public static int Left(List<(int x, int y, byte want)> cells) => cells.Count(c => !Done(c));

			public static bool Start(List<(int x, int y, byte want)> cells, out string why)
			{
				why = "";
				if (HammerSlot(Main.LocalPlayer) < 0) { why = "身上没有锤子(锤半砖/斜坡要锤子)"; return false; }
				_cells = cells; _skip.Clear(); _i = 0; _ticks = 0; _hits = 0; _job = 0; _fails = 0; _diag = ""; Reason = "";
				IsRunning = true;
				return true;
			}

			public static void Stop()
			{
				if (!IsRunning) return;
				IsRunning = false;
				Release();
				if (_job != 0 && NavRunner.IsActive && NavRunner.CurrentId == _job) NavRunner.Cancel();
				_job = 0;
			}

			static void Release()
			{
				if (_holding && Main.LocalPlayer is { } p) p.controlUseItem = false;
				_holding = false;
				AxisLock.Release(Owner);
			}

			static int HammerSlot(Player p)
			{
				int best = -1, power = 0;
				for (int i = 0; i < 50; i++)
				{
					var it = p.inventory[i];
					if (it != null && !it.IsAir && it.hammer > power) { power = it.hammer; best = i; }
				}
				return best;
			}

			static bool InRange(Player p, Item it, int x, int y)
			{
				int rx = Player.tileRangeX + it.tileBoost, ry = Player.tileRangeY + it.tileBoost;
				return p.position.X / 16f - rx <= x && (p.position.X + p.width) / 16f + rx - 1f >= x
					&& p.position.Y / 16f - ry <= y && (p.position.Y + p.height) / 16f + ry - 2f >= y;
			}

			static void SkipCurrent(string why)
			{
				var c = _cells[_i];
				DiagLog.Write($"{Log} 形状({c.x},{c.y}) 要 {(BlockType)c.want} 现在 {Main.tile[c.x, c.y].BlockType}:{why},跳过"
					+ (_diag.Length > 0 ? " | 最后一下:" + _diag : ""));
				Reason = $"({c.x},{c.y}) {why}";
				_skip.Add(_i);
			}

			public static void Tick()
			{
				if (!IsRunning) return;
				var p = Main.LocalPlayer;
				if (p == null || !p.active || p.dead) { Stop(); return; }
				while (_i < _cells.Count && (Done(_cells[_i]) || _skip.Contains(_i))) { _i++; _ticks = 0; _hits = 0; _fails = 0; }
				if (_i >= _cells.Count) { Stop(); return; }
				var c = _cells[_i];
				int slot = HammerSlot(p);
				if (slot < 0) { Reason = "锤子不见了"; Stop(); return; }

				if (_job != 0)
				{
					if (NavRunner.IsActive && NavRunner.CurrentId == _job) return;
					_job = 0;
				}
				var item = p.inventory[slot];
				if (!InRange(p, item, c.x, c.y))
				{
					Release();
					if (++_fails > 4) { SkipCurrent("走不到够得着它的地方"); return; }
					_job = NavRunner.ReserveId();
					NavRunner.Go(_job, new NearestStand(new TilePos(c.x, c.y + 1), 3));
					return;
				}
				if (Combat.Enabled && AgentPermissions.Attack && Combat.HasTarget(p)) { Release(); return; }
				if (++_ticks > MaxTicks || _hits > MaxHits)
				{
					Release();
					SkipCurrent(_hits == 0 ? "等了 8 秒原版都不认这一下(手一直被别的动作占着,或者那格够不着)" : $"敲了 {_hits} 下还不是要的形状");
					return;
				}

				// 还在挥(不管挥的是什么):松着手等它挥完
				if (p.itemAnimation > 0)
				{
					// 我们刚按下去的那一下:记下原版当时看到的样子,敲不成时好知道卡在哪道门(见 Player.ItemCheck_UseMiningTools)
					if (_holding)
						_diag = $"手上={p.HeldItem?.Name}(锤力 {p.HeldItem?.hammer}) 选中格={p.selectedItem} 光标格=({Player.tileTargetX},{Player.tileTargetY})"
							+ $" 原版够得着={(p.HeldItem != null && p.IsTargetTileInItemRange(p.HeldItem))} noBuilding={p.noBuilding} poundRelease={p.poundRelease}"
							+ $" toolTime={p.toolTime} anim={p.itemAnimation}/{p.itemAnimationMax} itemTime={p.itemTime}"
							+ $" 人({(int)(p.Center.X / 16f)},{(int)((p.position.Y + p.height) / 16f) - 1}) 形状={Main.tile[c.x, c.y].BlockType}";
					p.controlUseItem = false; _holding = false; return;
				}
				if (!AxisLock.Has(Owner, Ax.Use))
				{
					string holder = AxisLock.Held(Ax.Use);
					if (holder is "combat") AxisLock.Release(holder);
					if (!AxisLock.Take(Owner, Ax.Use, () => IsRunning)) return;
				}
				// 挥完以后:先拿着锤子、光标对着那格、不按键,等原版把 poundRelease 置回 true 再按下一下。
				// 原版只在"手上是工具、光标那格够得着、上一帧没按键"的帧才置(Player.ItemCheck_UseMiningTools:够不着就提前 return 了)。
				// 11-26 以前只在按键那一帧才换锤子、对光标,中间"空一帧"时光标在哪全凭运气:窗口在后台时原版不刷新鼠标,
				// 光标还停在上一下的格上,敲得成;窗口在前台、鼠标在别处,光标每帧被拉回真鼠标的位置,poundRelease 永远是 false,
				// 敲 15 下一格都不变(单机联机都一样,实测 4×2 小设计三格全败)
				p.selectedItem = PlaceAction.HomeSlot(slot);
				Cursor.AimTile(c.x, c.y);
				if (!p.poundRelease) { p.controlUseItem = false; _holding = false; return; }
				p.controlUseItem = true;
				_holding = true;
				_hits++;
			}
		}
	}
}

namespace AiTerra
{
	// 家具朝向那个钩子在这里挂上(TemplateBuild 自己不是 ModSystem)
	public class DesignBuildHooks : Terraria.ModLoader.ModSystem
	{
		public override void Load() => Terraria.On_TileObject.CanPlace += TemplateBuild.OnCanPlace;
	}
}
