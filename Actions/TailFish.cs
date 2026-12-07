using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【鲸尾结尾巴钓鱼】(11-19 主播:"我新加了模组就是可以让鱼用自己尾巴钓鱼,我希望能适配我们当前的/fish,目前寻路跟这个配合不是很好。
	// 然后我希望钓鱼时,头上要写,正在用尾巴钓鱼。。。……然后上来后要写,上钩了!")。
	// 尾巴钓鱼在主播自己的模组「Ai娘皮肤」(内部名 deepseek,0.18.0 起)里:第一格弹药栏(54)放「鲸尾结」当鱼饵,
	//   - 鲸鱼(名字 Deepseek 开头 + 数字,或穿 DeepSeek 娘/短发鲸娘女仆裙)抛竿 = 背对池塘,尾巴伸进身边的水里(Tail);
	//   - 别的人(克)抛竿、身边有自己召出来的小鲸鱼(小鲸鱼玩偶/橘色女仆玩偶的宠物)= 小鲸鱼拴在线上当鱼饵,一脸慌乱,钓上来放"关小鲸鱼"的语音(Pet)。
	//     (Ai娘皮肤 0.18.2 起,主播 11-19:"把deepseek(队友)当成鱼饵改成,用小鲸鱼当成鱼饵";0.18.0/0.18.1 是克把 12 格内的大肥鱼扔出去)
	// 这边不引用那个模组的类型(没装照样编、照样跑),按物品种类和名字认;尾巴够不够得着照它的 TailFishing.FindWater 原样算。
	// 11-19 实测:/fish 原来按"看得见水面"挑岸,停在离水 13 格的地方,尾巴伸不过去,
	// 原版那边 CanUseItem 一直拒绝、聊天栏刷"靠近岸边,鲸尾只能探到身边 3 格内的水面。",/fish 卡在 Cast 等到超时。
	// 离水一格的岸也够不着:尾巴尖离人中心最多 40px,水面比地板低半格就差几 px
	public static class TailFish
	{
		public enum Kind { Normal, Tail, Pet }

		// deepseek TailFishing.TipReach = 3*16-8:尾巴尖离人中心最多 40px
		public const float TipReach = 40f;
		// 挑站位时留的余量。11-19 实测余量 5px 太多:离水一格的岸,水面比地板低半格时正好差这几 px,整片水报"没有够得着的岸"。
		// 导航停偏的那几 px 交给 Fishing.TailCast 的 NudgeDir 往水边挪
		public const float StandMargin = 1f;

		static int _knot = -2, _dress = -2, _shortDress = -2, _claudeDress = -2;
		static int Find(ref int cache, string name)
		{
			if (cache == -2) cache = ModContent.TryFind<ModItem>("deepseek", name, out var mi) ? mi.Type : -1;
			return cache;
		}
		public static int KnotType => Find(ref _knot, "WhaleKnot");

		// 11-30 传奇档第 22 条:这件是不是鲸尾结。它的 bait 会跟着小鲸鱼在不在身边在 35 和 0 之间变(小鲸鱼被抱去开存钱罐、死了、没召出来就是 0),
		// "bait>0 就留身上"那类规则在那几秒里认不出它。存箱/存宠物/卖/腾格扔东西一律按这个认,不看 bait
		public static bool IsKnot(Item it) => it != null && !it.IsAir && KnotType > 0 && it.type == KnotType;

		// 鲸尾结现在就是原版选中的鱼饵。它不当饵时(没有能用的玩法)自己把 bait 改成 0,原版就挑下一个鱼饵了
		public static bool KnotIsBait(Player p) => KnotType > 0 && p.GetFishingConditions().BaitItemType == KnotType;

		public static bool HasKnot(Player p)
		{
			if (KnotType <= 0) return false;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && p.inventory[i].type == KnotType) return true;
			return false;
		}

		static int Dress(Player p) => p.armor[11].IsAir ? p.armor[1].type : p.armor[11].type;

		static bool Named(Player p, string name)
		{
			if (!p.name.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return false;
			foreach (char c in p.name.AsSpan(name.Length))
				if (c < '0' || c > '9') return false;
			return true;
		}

		// 和 deepseek WhaleFishingPlayer.IsWhale / IsClaude 同一套认法
		public static bool IsWhale(Player p)
		{
			if (Named(p, "Deepseek") || p.name == "鱼") return true;
			int d = Dress(p);
			return d > 0 && (d == Find(ref _dress, "DeepSeekDress") || d == Find(ref _shortDress, "ShortWhaleDress"));
		}
		public static bool IsClaude(Player p) => Named(p, "Claude") || p.name == "克" || (Dress(p) > 0 && Dress(p) == Find(ref _claudeDress, "ClaudeDress"));

		// 现在抛竿会是哪种钓法
		// 【总开关,这一包默认关】(11-19 主播:"尾巴钓鱼等 Ai娘皮肤 0.18.2 发布再上,这一包不动 deepseek.tmod")。
		// 直播的 Ai娘皮肤 还是 0.18.0(鲸尾结拿大肥鱼当饵),新流程(找尾巴够得着的岸、小鲸鱼当饵、头顶状态行)要和 0.18.2 一起上。
		// 关着时 /fish 走原来的普通流程;0.18.2 部署那一包把它改成 true
		// 11-23 主播:「yes next package」—— 下一个统一包和 Ai娘皮肤 0.18.2(tModLoader-TailSP\Mods\deepseek.tmod,md5 823a3b36)一起上,打开
		public static bool Enabled = true;

		public static Kind Mode(Player p)
		{
			if (!Enabled || p == null || !KnotIsBait(p)) return Kind.Normal;
			return IsWhale(p) ? Kind.Tail : Kind.Pet;
		}

		// 身上有鲸尾结但它现在不算鱼饵:给 /fish 的 no_bait 写清为什么。
		// 鲸鱼一直能用尾巴钓;别人要先召出自己的小鲸鱼(被抱着打开存钱罐时也不算)。装的是 0.18.0/0.18.1 的话还是旧规则(12 格内要有鲸鱼)
		public static string KnotIdleWhy(Player p)
		{
			if (!Enabled) return null;
			if (!HasKnot(p) || KnotIsBait(p)) return null;
			if (IsWhale(p)) return "no_bait:鲸尾结现在不能用(人死了或 Ai娘皮肤 版本不对)";
			return "no_bait:鲸尾结要先召出自己的小鲸鱼(小鲸鱼玩偶或橘色女仆玩偶放进宠物栏)才算鱼饵;小鲸鱼正被抱着开存钱罐时也不行";
		}

		// ── 尾巴够不够得着水面:照 deepseek TailFishing.Surface / FindWater 原样算 ──
		static bool Surface(int x, int y, out float top)
		{
			top = 0;
			if (!WorldGen.InWorld(x, y, 2)) return false;
			Tile t = Main.tile[x, y];
			if (t.LiquidAmount == 0 || Main.tile[x, y - 1].LiquidAmount != 0 ||
				(t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType])) return false;
			top = y * 16 + 16f * (1 - t.LiquidAmount / 255f);
			return true;
		}

		// center = 人的中心,side = 光标在哪边(1 右、-1 左),reach = 尾巴尖最远多少 px。liquid < 0 不挑液体(原版那边除了微光都认)
		public static bool TipFrom(Vector2 center, int side, float reach, int liquid, out Vector2 tip)
		{
			Point tile = center.ToTileCoordinates();
			tip = default;
			float best = float.MaxValue;
			for (int x = tile.X - 3; x <= tile.X + 3; x++)
				for (int y = tile.Y - 3; y <= tile.Y + 3; y++)
				{
					if (!Surface(x, y, out float top) || Main.tile[x, y].LiquidType == LiquidID.Shimmer) continue;
					if (liquid >= 0 && Main.tile[x, y].LiquidType != liquid) continue;
					float tx = Math.Clamp(center.X + side * 30, x * 16 + 2, x * 16 + 14);
					var point = new Vector2(tx, top + 2f);
					float dx = point.X - center.X, d2 = Vector2.DistanceSquared(point, center);
					if (Math.Abs(dx) < 6 || d2 > reach * reach || !Collision.CanHitLine(center, 1, 1, point, 1, 1)) continue;
					float score = Math.Abs(Math.Abs(dx) - 26) + Math.Abs(point.Y - center.Y) * .3f;
					if (Math.Sign(dx) != side) score += 100;
					if (score < best) { best = score; tip = point; }
				}
			return best != float.MaxValue;
		}

		// 两边都试,水在哪边就朝哪边(side 用来摆光标:原版那边按光标在人的哪边挑)
		public static bool Reach(Vector2 center, float reach, int liquid, out Vector2 tip, out int side)
		{
			side = 1;
			if (TipFrom(center, 1, reach, liquid, out tip) && tip.X >= center.X) return true;
			if (TipFrom(center, -1, reach, liquid, out var left) && left.X < center.X) { tip = left; side = -1; return true; }
			if (TipFrom(center, 1, reach, liquid, out tip)) { side = tip.X >= center.X ? 1 : -1; return true; }
			return false;
		}

		// 人站在 (x, y) 这一格(脚在 y 行、地板 y+1)时的中心。/teleport 和寻路 Stand 都是站在格子正中
		public static Vector2 CenterAt(int x, int y) => new(x * 16 + 8f, (y + 1) * 16f - 21f);

		static bool Floor(int x, int y)
		{
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			return t.HasUnactuatedTile && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]);
		}

		// 能站:脚下有地(实心或平台),20×42 的人放在那一格正中不碰实心
		public static bool CanStand(int x, int y, out bool wetFeet)
		{
			wetFeet = false;
			if (!Predicates.InBounds(x - 1, y - 3) || !Predicates.InBounds(x + 1, y + 1)) return false;
			if (!Floor(x, y + 1)) return false;
			var pos = CenterAt(x, y) - new Vector2(10, 21);
			if (Collision.SolidCollision(pos, 20, 42)) return false;
			// 头和身子不能泡在水里;只有脚那一格有水(浅水边)也行,排在干岸后面
			for (int dy = 1; dy <= 2; dy++)
				if (Main.tile[x, y - dy].LiquidAmount > 0) return false;
			wetFeet = Main.tile[x, y].LiquidAmount > 0;
			return true;
		}

		// 水面 (px, py) 附近,站着尾巴就够得着那片水的格子。离人近的优先,脚泡水的排后面
		public static (int x, int y)? StandSpot(Player p, int px, int py, int liquid)
		{
			int pcx = (int)(p.Center.X / 16f), pcy = (int)(p.Center.Y / 16f);
			(int x, int y)? best = null;
			long bestScore = long.MaxValue;
			for (int x = px - 24; x <= px + 24; x++)
				for (int y = py - 5; y <= py + 3; y++)
				{
					if (!CanStand(x, y, out bool wet)) continue;
					// 格子正中够不着、往水边偏几 px 够得着也算(到了 NudgeDir 会挪过去)
					bool ok = false;
					foreach (int off in new[] { 0, 4, -4, 8, -8 })
					{
						var c = CenterAt(x, y) + new Vector2(off, 0);
						if (off != 0 && Collision.SolidCollision(c - new Vector2(10, 21), 20, 42)) continue;
						if (Reach(c, TipReach - StandMargin, liquid, out _, out _)) { ok = true; break; }
					}
					if (!ok) continue;
					long score = (long)(x - pcx) * (x - pcx) + (long)(y - pcy) * (y - pcy) + (wet ? 400 : 0);
					if (score < bestScore) { bestScore = score; best = (x, y); }
				}
			return best;
		}

		// 11-24:StandSpot 只看一个点左右 24 列。这里沿同一种液体的水面走(两边各 Range 列,每 32 列一处),在那儿问 StandSpot,
		// 取离人最近、又不在 avoid(已经失败过的站位)avoidR 格内的。返回站位和对着钓的水面格
		public static (int x, int y, int wx, int wy)? StandSpotAlong(Player p, int px, int py, int liquid, (int x, int y) avoid, int avoidR, int range = 160)
		{
			(int x, int y, int wx, int wy)? best = null;
			int bestD = int.MaxValue;
			for (int d = 0; d <= range; d += 32)
				foreach (int s in d == 0 ? new[] { 1 } : new[] { -1, 1 })
				{
					int x = px + s * d;
					if (!Predicates.InBounds(x, py)) continue;
					// 这一列 py 附近这种液体的水面行
					int wy = -1;
					for (int y = py - 12; y <= py + 12; y++)
					{
						if (!Predicates.InBounds(x, y)) continue;
						var t = Main.tile[x, y];
						if (t.LiquidAmount > 0 && t.LiquidType == liquid && (!Predicates.InBounds(x, y - 1) || Main.tile[x, y - 1].LiquidAmount == 0)) { wy = y; break; }
					}
					if (wy < 0) continue;
					if (StandSpot(p, x, wy, liquid) is not { } sp) continue;
					if (avoidR > 0 && System.Math.Abs(sp.x - avoid.x) <= avoidR && System.Math.Abs(sp.y - avoid.y) <= avoidR) continue;
					int dist = System.Math.Abs(sp.x - (int)(p.Center.X / 16f)) + System.Math.Abs(sp.y - (int)(p.Center.Y / 16f));
					if (dist < bestD) { bestD = dist; best = (sp.x, sp.y, x, wy); }
				}
			return best;
		}

		// 身子(不算脚下那一行地板)泡没泡在液体里
		public static bool BodyWet(Vector2 pos, int w, int h)
		{
			for (int x = (int)(pos.X / 16f); x <= (int)((pos.X + w - 1) / 16f); x++)
				for (int y = (int)(pos.Y / 16f); y <= (int)((pos.Y + h - 1) / 16f); y++)
					if (Predicates.InBounds(x, y) && Main.tile[x, y].LiquidAmount > 0) return true;
			return false;
		}

		// 差几 px 够不着(导航停偏了):往哪边挪多少就够得着。只挪 MaxNudgePx 以内,挪过去脚下还得有地、不碰墙、身子不泡水。
		// 11-19 实测:原来一直按方向键,人带着速度冲过头掉进池子,泡在水里尾巴一抛就被 Ai娘皮肤 收回(尾巴尖跑到人背后)
		public const int MaxNudgePx = 28;
		public static bool NudgeDir(Player p, int liquid, out int dir, out int px)
		{
			dir = 0; px = 0;
			for (int step = 2; step <= MaxNudgePx; step += 2)
				foreach (int s in new[] { 1, -1 })
				{
					var c = p.Center + new Vector2(s * step, 0);
					if (!Reach(c, TipReach - 2f, liquid, out _, out _)) continue;
					var pos = p.position + new Vector2(s * step, 0);
					if (Collision.SolidCollision(pos, p.width, p.height) || BodyWet(pos, p.width, p.height)) continue;
					int fy = (int)((pos.Y + p.height + 2) / 16f);
					bool ground = false;
					for (int fx = (int)(pos.X / 16f); fx <= (int)((pos.X + p.width - 1) / 16f) && !ground; fx++) ground = Floor(fx, fy);
					if (!ground) continue;
					dir = s; px = step;
					return true;
				}
			return false;
		}

		// 自己的浮标(收线回来那一段也算,头顶提示别在收线时闪掉)
		public static Projectile MyBobber(Player p, bool inWaterOnly = false)
		{
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var proj = Main.projectile[i];
				if (proj.active && proj.bobber && proj.owner == p.whoAmI && (!inWaterOnly || proj.ai[0] == 0f)) return proj;
			}
			return null;
		}
	}

	// 【头顶提示:正在用尾巴钓鱼 → 。→ 。。→ 。。。循环,咬钩"上钩了!",渔获写在上面一行】(11-19 主播)。
	// 不管是 /fish、渔夫任务还是主播手动钓,只要本机这个人在用鲸尾结钓,头顶就写;联机走 ActionTags 的包 213 发给对方,两边窗口都看得到。
	// 状态行由 ActionTags.SetStatus 管("。"的动画各端自己按帧数画),咬钩那一下 ActionTags.Flash 显示"上钩了!"一秒半
	public class TailFishTagSystem : ModSystem
	{
		const int GraceTicks = 120;   // 收线到下一竿之间浮标没了一会儿,别让提示一闪一闪
		const int FlashTicks = 100;
		static uint _lastSeen;
		static TailFish.Kind _kind;
		static bool _bitten;

		public static string StatusText(TailFish.Kind k) => k switch
		{
			TailFish.Kind.Tail => "正在用尾巴钓鱼",
			TailFish.Kind.Pet => "正在拿小鲸鱼当鱼饵",   // 11-19 主播改玩法:拿小鲸鱼(宠物)当饵,不再拿大肥鱼
			_ => null,
		};

		public override void PostUpdateEverything()
		{
			if (Main.dedServ || Main.gameMenu || TailFish.KnotType <= 0) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			uint now = Main.GameUpdateCount;
			var bob = p.dead ? null : TailFish.MyBobber(p);
			var kind = bob != null ? TailFish.Mode(p) : TailFish.Kind.Normal;
			if (kind != TailFish.Kind.Normal) { _kind = kind; _lastSeen = now; }
			else if (_kind != TailFish.Kind.Normal && (p.dead || now - _lastSeen > GraceTicks || !TailFish.KnotIsBait(p))) _kind = TailFish.Kind.Normal;
			ActionTags.SetStatus("tailfish", StatusText(_kind));

			// 咬钩:原版 FishingCheck 把 ai[1] 设成负数、localAI[1] 记上钩的东西(联机时 ai[1] 会同步,localAI 不会,所以只在本机判)
			bool bitten = bob != null && kind != TailFish.Kind.Normal && bob.ai[0] == 0f && bob.ai[1] < 0f && bob.localAI[1] != 0f;
			if (bitten && !_bitten)
			{
				ActionTags.Flash("tailfish", "上钩了!", FlashTicks);
				DiagLog.Write($"[tailfish] 上钩了 {(kind == TailFish.Kind.Tail ? "尾巴" : "拿小鲸鱼当饵")} 浮标({(int)(bob.Center.X / 16)},{(int)(bob.Center.Y / 16)})");
				_bagAtBite = Bag(p);
				_biteAt = now;
				_biteNpc = bob.localAI[1] < 0f ? -(int)bob.localAI[1] : 0;
				_npcShown = false;
			}
			// 被收线的那一下咬着的是怪(原版钓上来的是敌怪):写一行
			if (_biteNpc > 0 && !_npcShown && _bitten && bob != null && bob.ai[0] >= 1f)
			{
				_npcShown = true;
				ActionTags.Lines("fishcatch", "钓到 " + Lang.GetNPCNameValue(_biteNpc) + "(怪)");
			}
			_bitten = bitten;
			Catch(p, now);
		}

		// 【渔获写在"正在用尾巴钓鱼"上面一行】(11-19 主播:"渔获看不清,渔获需要在:正在用尾巴钓鱼 上面")。
		// 原版钓上来只在人身上冒一条小的上浮字,和头顶提示叠在一起看不清。咬钩时记下背包,之后 CatchTicks 帧里背包多出来的(不算钱)
		// 就是钓上来的,走 ActionTags.Count("钓到", …):普通提示行画在状态行上面、粗黑边,联机对方也看得到
		const int CatchTicks = 180;
		static Dictionary<int, int> _bagAtBite;
		static uint _biteAt;
		static int _biteNpc;
		static bool _npcShown;

		static Dictionary<int, int> Bag(Player p)
		{
			var d = new Dictionary<int, int>();
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.IsACoin) continue;
				d[it.type] = d.GetValueOrDefault(it.type) + it.stack;
			}
			return d;
		}

		static void Catch(Player p, uint now)
		{
			if (_bagAtBite == null) return;
			if (now - _biteAt > CatchTicks || p.dead) { _bagAtBite = null; return; }
			var cur = Bag(p);
			foreach (var (type, n) in cur)
			{
				int gained = n - _bagAtBite.GetValueOrDefault(type);
				if (gained <= 0) continue;
				ActionTags.Count("钓到", type, gained);
				DiagLog.Write($"[tailfish] 钓到 {Lang.GetItemNameValue(type)} x{gained}");
			}
			_bagAtBite = cur;   // 记过的不再记,同一竿后到的(宝匣开出来的不算,这里只看背包)接着记
		}

		public override void OnWorldUnload() { _kind = TailFish.Kind.Normal; _bitten = false; _bagAtBite = null; _biteNpc = 0; }
	}
}
