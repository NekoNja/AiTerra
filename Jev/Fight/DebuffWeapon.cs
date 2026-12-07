using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【先上 debuff 再打】(11-06 主播):黄金雨的用处是挂灵液(减防),伤害本身不高。
	// 目标身上没有灵液 → 用黄金雨打一下;挂上了 → 换回打得到的武器(永夜刃、凤凰爆破枪…照常选)。
	// 灵液掉了再补。打出去等它飞到(WaitTicks)再看挂没挂上,不连着浇;连着 MaxMisses 发都没挂上(够不着、被挡)
	// 就不再对这只用;免疫的怪不用。武器在背包里就换到热键栏(只挤杂物格,见 PlaceAction.FreeHotbarSlot)
	public static class DebuffWeapon
	{
		// 武器 → 它挂的 debuff
		static readonly Dictionary<int, int> Table = new()
		{
			[ItemID.GoldenShower] = BuffID.Ichor,
		};

		// 打出去等这么久再看 debuff 挂上没有:黄金雨一帧 30px,60 格要 30 帧左右,再留点余量
		const int WaitTicks = 50;
		const int MaxMisses = 3;
		// 【每只最多连着浇 MaxShots 次】(主播 11-10:"灵液的喷射过于频繁,每次灵液发射不超过 2 次,然后切换到正常远程武器")。
		// 挂上了计数清零(以后掉了可以再浇一轮);两次都没挂上就不再对这只浇,换回正常武器
		const int MaxShots = 2;
		static int _shots;
		// 太远不浇:黄金雨斜着打能飞 60 多格,平着 20 多格就坠地了
		const int MaxCells = 45;

		static int _npc = -1, _npcType = -1, _misses;
		static uint _firedAt;
		// NPC 的格子会被新刷的怪接着用(同一个 whoAmI):种类变了、上一发早就过时了,都当新的一只
		// (11-06 测试:僵尸死了,新刷的装甲幻影魔接着用它的格,开头就误记了一次没挂上)
		const int StaleTicks = WaitTicks * 3;

		static void Track(NPC target)
		{
			bool stale = _firedAt != 0 && Main.GameUpdateCount - _firedAt > StaleTicks;
			if (target.whoAmI == _npc && target.type == _npcType && !stale) return;
			_npc = target.whoAmI; _npcType = target.type; _misses = 0; _firedAt = 0; _shots = 0;
		}

		// 只拿来"先挂一下"的武器(黄金雨、雨云魔杖、爬藤怪法杖、11-27 起彩虹枪):轮换和 BossFire 都不当主武器选,也不被别的武器挤出热键栏。
		// 场地技能那几把按 FieldSkills.Reserved:雨云/爬藤一直是;彩虹枪只在被当场地技能用(表里启用、总开关开)时是,停用了回到普通武器
		public static bool Applies(Item it) => it != null && !it.IsAir && (Table.ContainsKey(it.type) || FieldSkills.Reserved(it.type));

		// ── 【放雨云】(11-08 晚主播:"添加雨云魔杖,跟黄金雨差不多即可") ──
		// 魔杖 → 它的云(飞行中, 下雨中)。云飞到光标那点停下往下落雨,雨点会被方块挡,所以要放在目标正上方、中间没有实心块。
		// 目标头顶没有自己的云(或者云离它横向超过 CloudOverCells 格)就放一朵,放完换回主武器;放过 CloudGapTicks 内不再放
		static readonly Dictionary<int, (int moving, int raining)> CloudRods = new()
		{
			[ItemID.NimbusRod] = (ProjectileID.RainCloudMoving, ProjectileID.RainCloudRaining),
			[ItemID.CrimsonRod] = (ProjectileID.BloodCloudMoving, ProjectileID.BloodCloudRaining),
		};
		// 主播 11-10:"雨云魔杖放置太过频繁,5 秒放一次最多"(原来 90 帧)。11-25 起是所有场地技能(雨云 + 爬藤火墙)共用的间隔;
		// 11-27 起在 FieldSkills 表里(gap_ticks,默认 300),/field_skills 能改
		const float CloudOverCells = 4f;
		const int CloudMaxCells = 40;
		static readonly int[] CloudHeights = { 7, 5, 3 };
		public static bool IsCloudRod(Item it) => it != null && !it.IsAir && CloudRods.ContainsKey(it.type);

		// ── 【场地技能:雨云魔杖 + 爬藤怪法杖轮流放】(11-25 主播:"爬藤怪法杖我希望和雨云魔杖是同级别,轮流释放的场地技能") ──
		// 爬藤怪法杖(3014,原版 Player.ItemCheck_Shoot / Projectile aiStyle 87,tML 1.4.4.9 核对):光标点先限在可达框(横 960、竖 600px)里,
		// 从人往光标一步步走、视线断了就停在那;从那一格往下最多 30 格找实心块或平台当地面(找不到不出火墙、白扣 40 魔力),
		// 往上找天花板,火墙 = 那一列 16px 宽、从地面往上最多 15 格的咒火柱,持续 18000 帧(5 分钟),每只怪 10 帧挨一下。
		// 同一个人只留一道:新放的把旧的顶掉。所以只在目标不在现有火墙里、而且身子够得着新火墙(离地 ≤15 格)时放。
		// 和雨云共用 CloudGapTicks:5 秒最多放一个场地技能;上次放的是云这次先试火墙,反过来也一样,先试的那个现在用不上就放另一个
		public static bool IsClinger(Item it) => it != null && !it.IsAir && it.type == ItemID.ClingerStaff;
		// 这件是不是"有已知放法"的场地技能武器(只看种类,不看表里开没开)
		public static bool IsFieldRod(Item it) => it != null && !it.IsAir && FieldSkills.IsKnown(it.type);
		const int ClingerDownRows = 30, ClingerMaxRows = 15;
		// 提前量:按目标横速往前放 ClingerLeadTicks 帧,最多 ClingerLeadPx(火墙只有一格宽,跑着的怪正好撞上去)
		const int ClingerLeadTicks = 12;
		const float ClingerLeadPx = 48f;
		// 这一下放场地技能要瞄的点(世界像素)。Combat/BossFire 手上是雨云/爬藤法杖时用它代替怪的位置
		public static Microsoft.Xna.Framework.Vector2 FieldAim;
		public static string FieldWhy = "";

		// 【第 slot 格这一帧该不该瞄场地技能的点】(11-27 /field_skills):这一帧 PickField 刚挑中它,或者它正在放(按下去了、动画没完)。
		// 正在放的那一下不看表:放到一半被停用/移除,也照按下时的点放完,不会半截改瞄怪身上;放完 Combat 照常挑主武器
		public static bool AimsField(Player p, int slot, out Microsoft.Xna.Framework.Vector2 aim)
		{
			if (slot < 0 || slot >= p.inventory.Length) { aim = FieldAim; return false; }
			if (FieldSkills.Casting(p, slot, out aim)) return true;
			aim = FieldAim;
			var it = p.inventory[slot];
			return it != null && !it.IsAir && FieldSkills.PickedNow(it.type);
		}

		// 表改了:彩虹"推不出角度"的重试节流清掉(刚加回来的彩虹立刻能试)
		public static void FieldConfigChanged() { _rainbowRetryAt = 0; _rainbowWhy = ""; }

		public static int PickField(Player p, NPC target)
		{
			if (target == null || !target.active) { FieldWhy = "没目标"; return -1; }
			if (WeaponRotation.OnlyItem > 0) { FieldWhy = "只用指定武器"; return -1; }
			FieldSkills.EnsureBound(p);
			// 整张表取一次引用:这一帧从头到尾按同一张表挑(接口在主线程的帧间换表,这里不会读到半张)
			var cfg = FieldSkills.Current;
			if (!cfg.On) { FieldWhy = "场地技能总开关关着"; return -1; }
			int n = cfg.List.Count;
			if (n == 0) { FieldWhy = "场地技能表是空的"; return -1; }
			if (FieldSkills.GapLeft(cfg) > 0) { FieldWhy = "刚放过"; return -1; }
			// 表里从上次放的那把的下一把开始试(默认 雨云魔杖→猩红魔杖→爬藤怪法杖→彩虹枪→…),轮到的那把这会儿放不了
			// (停用、身上没有、自己的间隔没到、太远、被挡、头顶有云…)就接着试下一把,不会因为轮到的用不上就全都不放。
			// 一帧最多挑一把、按下去才算放(Fired),总间隔所有场地技能共用:不会两把一起放
			int start = FieldSkills.StartIndex(cfg);
			var whys = new List<string>(n);
			for (int k = 0; k < n; k++)
			{
				var e = cfg.List[(start + k) % n];
				string name = Lang.GetItemNameValue(e.Type);
				if (!e.Enabled) { whys.Add(name + ":停用"); continue; }
				int own = FieldSkills.OwnLeft(e);
				if (own > 0) { whys.Add($"{name}:自己的间隔还差{own}帧"); continue; }
				var kind = FieldSkills.KindOf(e.Type);
				if (kind == null) { whys.Add(name + ":没有放法"); continue; }
				int slot = kind.Try(p, target, e.Type, out string why);
				if (slot >= 0) { FieldWhy = why; FieldSkills.MarkPick(e.Type); return slot; }
				whys.Add(name + ":" + why);
			}
			FieldWhy = string.Join(" ", whys);
			return -1;
		}

		// 换上快捷栏(不在快捷栏时)。场地技能不硬挤:快捷栏 10 格都是要留的(最好的镐、钩爪、回城、职业前几名、别的专用武器…)就这一把先不放,轮给下一把
		// 快捷栏全是要留的时,只在场地技能之间换格:和快捷栏里另一把场地技能(先挑停用/不在表里的,再挑刚放过的那把)对调,
		// 别的东西(镐、钩爪、回城、前几名武器、召唤杖、黄金雨、地狱烙印…)一格都不动。实测(11-27):快捷栏满时彩虹枪一直进不来,
		// 不对调就永远轮不上;老办法硬挤会把职业前几名挤走
		static int FieldHome(int slot, ref string why)
		{
			var p = Main.LocalPlayer;
			int hb = PlaceAction.HomeSlot(slot, force: false);
			if (hb >= 0) return hb;
			int type = p.inventory[slot].type, best = -1;
			long bestScore = long.MinValue;
			for (int i = 0; i < 10; i++)
			{
				var o = p.inventory[i];
				if (o == null || o.IsAir || o.type == type || o.favorited || !FieldSkills.IsKnown(o.type)) continue;
				if (i == p.selectedItem && (p.itemAnimation > 0 || p.channel)) continue;
				if (!FieldSkills.Reserved(o.type) && WeaponPriority.TopOwned(p, o)) continue;   // 停用后当普通武器、又是职业前几名的彩虹枪:不动
				long score = !FieldSkills.Active(o.type) ? long.MaxValue : -FieldSkills.SinceFired(o.type);
				if (score > bestScore) { bestScore = score; best = i; }
			}
			if (best < 0) { why = "快捷栏10格都是要留的(没有别的场地技能可对调),不为它挤"; return -1; }
			string outName = p.inventory[best].Name;
			(p.inventory[best], p.inventory[slot]) = (p.inventory[slot], p.inventory[best]);
			DiagLog.Write($"[field] 快捷栏满:{p.inventory[best].Name} 换到快捷栏 {best},{outName} 回背包 {slot}(只在场地技能之间对调)");
			return best;
		}

		internal static int TryCloud(Player p, NPC target, int rod, out string why)
		{
			if (!CloudRods.TryGetValue(rod, out var kinds)) { why = "不是云魔杖"; return -1; }
			if (Microsoft.Xna.Framework.Vector2.Distance(p.Center, target.Center) > CloudMaxCells * 16f) { why = "太远"; return -1; }
			int slot = Find(p, rod);
			if (slot < 0) { why = "身上没有"; return -1; }
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr == null || !pr.active || pr.owner != p.whoAmI) continue;
				if (pr.type == kinds.moving) { why = "云还在飞"; return -1; }
				if (pr.type == kinds.raining && System.Math.Abs(pr.Center.X - target.Center.X) <= CloudOverCells * 16f && pr.Center.Y < target.Top.Y)
				{ why = "头顶有云"; return -1; }
			}
			// 云放在目标正上方,和目标之间没有实心块(雨点会被挡)。高的先试,太矮的云下面的雨来不及散开
			foreach (int h in CloudHeights)
			{
				var at = new Microsoft.Xna.Framework.Vector2(target.Center.X, target.Top.Y - h * 16f);
				int tx = (int)(at.X / 16f), ty = (int)(at.Y / 16f);
				if (tx < 1 || ty < 1 || tx >= Main.maxTilesX - 1 || ty >= Main.maxTilesY - 1) continue;
				if (Main.tile[tx, ty].HasTile && Main.tileSolid[Main.tile[tx, ty].TileType]) continue;
				if (!Collision.CanHitLine(at, 1, 1, target.position, target.width, target.height)) continue;
				why = $"放云 头顶{h}格";
				int hb = FieldHome(slot, ref why);
				if (hb >= 0) FieldAim = at;
				return hb;
			}
			why = "头顶被挡,没地方放云";
			return -1;
		}

		internal static int TryClinger(Player p, NPC target, int type, out string why)
		{
			int slot = Find(p, type);
			if (slot < 0) { why = "身上没有"; return -1; }
			// 现有的火墙(aiStyle 87 每帧把 position.Y/height 设成 ai[0]/ai[1]):目标还贴着它就不放,放了反而把它顶掉
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr == null || !pr.active || pr.owner != p.whoAmI || pr.type != ProjectileID.ClingerStaff) continue;
				float top = pr.ai[0], bottom = pr.ai[0] + pr.ai[1];
				if (System.Math.Abs(pr.Center.X - target.Center.X) <= target.width / 2f + 24f && target.Bottom.Y > top && target.Top.Y < bottom)
				{ why = "火墙还在脚下"; return -1; }
			}
			float lead = System.Math.Clamp(target.velocity.X * ClingerLeadTicks, -ClingerLeadPx, ClingerLeadPx);
			var at = new Microsoft.Xna.Framework.Vector2(target.Center.X + lead, target.Center.Y);
			// 原版先把光标限在可达框里:超出就整段缩短,落点不在怪那了
			if (System.Math.Abs(at.X - p.Center.X) > 940f || System.Math.Abs(at.Y - p.Center.Y) > 580f) { why = "太远"; return -1; }
			// 视线断了火墙就落在断的地方
			if (!Collision.CanHitLine(p.position, p.width, p.height, at, 1, 1)) { why = "被挡"; return -1; }
			int tx = (int)(at.X / 16f), ty = (int)(at.Y / 16f);
			if (tx < 1 || ty < 11 || tx >= Main.maxTilesX - 1 || ty >= Main.maxTilesY - 11) { why = "出界"; return -1; }
			int g = ty;
			while (g < Main.maxTilesY - 10 && g - ty < ClingerDownRows && !WorldGen.SolidTile(tx, g) && !TileID.Sets.Platforms[Main.tile[tx, g].TileType]) g++;
			if (!WorldGen.SolidTile(tx, g) && !TileID.Sets.Platforms[Main.tile[tx, g].TileType]) { why = $"脚下{ClingerDownRows}格没地面"; return -1; }
			int c = ty;
			while (c > 10 && ty - c < ClingerDownRows && !WorldGen.SolidTile(tx, c)) c--;
			float ground = g * 16f, ceil = c * 16f + 16f;
			float height = System.Math.Min(ground - ceil, ClingerMaxRows * 16f);
			if (height < 32f) { why = "地面和天花板挨着,立不起来"; return -1; }
			float wallTop = ground - height;
			if (target.Bottom.Y <= wallTop + 8f) { why = $"离地太高({(int)((ground - target.Bottom.Y) / 16f)}格)"; return -1; }
			why = $"放火墙 ({tx},{g}) 高{(int)(height / 16f)}格";
			int hb = FieldHome(slot, ref why);
			if (hb >= 0) FieldAim = at;
			return hb;
		}

		// ── 【彩虹枪当场地技能】(11-27 主播:"彩虹枪做成像雨云法杖那样的场地技能") ──
		// 原版(1.4.5.8 反编译 Item 1260 / Projectile 250、251 aiStyle 46 / Player.ItemCheck_Shoot):彩虹枪 40 帧一发、20 魔力,
		// 射出 RainbowFront(250,不伤怪、撞方块就没,速度每帧归一到 15.95×1.25≈19.9px)。它每帧 ai0 += 1(往上飞时再加 -vy/3),
		// 过了 30 就每帧 vy += 0.5(下落时 vx×0.95、上升时 vx×1.05)再归一,所以先直飞约 37 格(平射)再慢慢往下弯。
		// 飞的时候从第 5 帧起每 2 帧在原地留一节 RainbowBack(251,17×17、不撞墙、伤害=武器伤害、40 秒 2400 帧),
		// 所有节共用一个"每只怪 10 帧挨一下"的无敌帧:彩虹留在原地 40 秒,怪碰着每秒挨 6 下。
		// 同一个人只留一道:再开一枪原版先把自己旧的 250/251 全删掉。所以:
		//   · 旧彩虹还罩着目标(有一节离它 RainbowKeepPx 内)、或者前头还在画,就不放(放了反而把它删了)
		//   · 放之前按上面的规则逐帧推一遍弹道,扫 ±60° 挑一个"画得到目标(按它的速度外推)、顺带画到的怪最多、在目标身边留得最多"的角度
		//   · 和雨云、爬藤火墙轮流,共用 CloudGapTicks;不当主武器(Applies),其余时间照常用主武器
		// 开关:/field_skills {"disable":"彩虹枪"} 停用(或 /combat_tune {"rainbow_field":false},映射到同一项)→ 彩虹枪回到普通武器(轮换照每帧伤害选)。
		// 11-27 起存在场地技能表里(FieldSkills,按角色存档)
		public static bool IsRainbow(Item it) => it != null && !it.IsAir && it.type == ItemID.RainbowGun;
		const float RainbowMaxCells = 45f;
		const float RainbowKeepPx = 32f;     // 旧彩虹离目标这么近就算还罩着
		const float RainbowCoverPx = 64f;    // 在目标身边留下的节(评分用)
		const float RbSpeed = 15.95f * 1.25f;
		const int RbFrames = 80, RbSweepDeg = 60, RbStepDeg = 2, RbSegW = 17, RbFrontW = 15;
		const int RainbowRetryTicks = 20;    // 推不出能画到的角度:隔这么久再推(扫一遍几万次格子判断,别每帧做)
		static uint _rainbowRetryAt;
		static string _rainbowWhy = "";

		internal static int TryRainbow(Player p, NPC target, int type, out string why)
		{
			int slot = Find(p, type);
			if (slot < 0) { why = "身上没有"; return -1; }
			if (Vector2.Distance(p.Center, target.Center) > RainbowMaxCells * 16f) { why = "太远"; return -1; }
			var keep = target.Hitbox;
			keep.Inflate((int)RainbowKeepPx, (int)RainbowKeepPx);
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (pr == null || !pr.active || pr.owner != p.whoAmI) continue;
				// 前头不撞方块能飞 2400 帧(原版 timeLeft 封顶 2400):只把刚放出 90 帧内的当"还在画",飞进天上的别一直挡着
				if (pr.type == ProjectileID.RainbowFront && pr.timeLeft > 2400 - 90) { why = "彩虹还在画"; return -1; }
				if (pr.type == ProjectileID.RainbowBack && pr.Hitbox.Intersects(keep)) { why = "彩虹还罩着它"; return -1; }
			}
			if (_rainbowRetryAt != 0 && Main.GameUpdateCount < _rainbowRetryAt) { why = _rainbowWhy; return -1; }
			// 前头撞方块就没了:直线都被挡就别算了(BossFire 隔墙也不扣扳机)
			if (!Combat.ClearShot(p, target)) { why = "被挡"; return -1; }
			if (!RainbowPlan(p, target, out var dir, out why))
			{
				_rainbowRetryAt = Main.GameUpdateCount + RainbowRetryTicks;
				_rainbowWhy = why;
				return -1;
			}
			_rainbowRetryAt = 0;
			int hb = FieldHome(slot, ref why);
			// 原版只看人→光标的方向,光标放在这个方向上 10 格处(一定在画面里)
			if (hb >= 0) FieldAim = p.Center + dir * 160f;
			return hb;
		}

		// 按原版 aiStyle 46 逐帧推彩虹前头,看留下的节碰不碰得到目标。dir = 开枪方向(单位向量)
		static bool RainbowPlan(Player p, NPC target, out Vector2 dir, out string why)
		{
			dir = default;
			float reach = RbFrames * RbSpeed;
			var foes = new List<NPC>();
			for (int i = 0; i < Main.maxNPCs && foes.Count < 24; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.whoAmI == target.whoAmI || !n.CanBeChasedBy()) continue;
				if (Vector2.DistanceSquared(n.Center, p.Center) > reach * reach) continue;
				foes.Add(n);
			}
			var hitFoe = new bool[foes.Count];
			Vector2 from = p.Center;
			float baseA = (float)System.Math.Atan2(target.Center.Y - from.Y, target.Center.X - from.X);
			float bestScore = float.MinValue, bestA = 0f;
			int bestK = 0, bestFrame = 0, bestOthers = 0;
			for (int k = -RbSweepDeg; k <= RbSweepDeg; k += RbStepDeg)
			{
				float a = baseA + MathHelper.ToRadians(k);
				Vector2 pos = from, vel = new Vector2((float)System.Math.Cos(a), (float)System.Math.Sin(a)) * 16f;
				float ai0 = 0f;
				int lai = 0, hitAt = -1, cover = 0, others = 0;
				System.Array.Clear(hitFoe, 0, hitFoe.Length);
				for (int f = 1; f <= RbFrames; f++)
				{
					// 原版顺序:先数 localAI 在当前位置留一节,再改速度,最后移动
					if (++lai > 4)
					{
						lai = 3;
						var seg = new Rectangle((int)pos.X - RbSegW / 2, (int)pos.Y - RbSegW / 2, RbSegW, RbSegW);
						if (hitAt < 0)
						{
							// 彩虹画到这儿时它大概在哪:按现在的速度外推(最多 40 帧);现在的位置也算
							var tb = target.Hitbox;
							Vector2 sh = target.velocity * System.Math.Min(f, 40);
							tb.Offset((int)sh.X, (int)sh.Y);
							if (seg.Intersects(tb) || seg.Intersects(target.Hitbox)) hitAt = f;
						}
						if (Vector2.DistanceSquared(pos, target.Center) < RainbowCoverPx * RainbowCoverPx) cover++;
						for (int j = 0; j < foes.Count; j++)
							if (!hitFoe[j] && seg.Intersects(foes[j].Hitbox)) { hitFoe[j] = true; others++; }
					}
					ai0 += vel.Y < 0f ? 1f - vel.Y / 3f : 1f;
					if (ai0 > 30f)
					{
						vel.Y += 0.5f;
						vel.X *= vel.Y > 0f ? 0.95f : 1.05f;
					}
					if (vel.LengthSquared() < 0.0001f) break;
					vel = Vector2.Normalize(vel) * RbSpeed;
					pos += vel;
					if (!WorldGen.InWorld((int)(pos.X / 16f), (int)(pos.Y / 16f), 2)) break;
					if (Collision.SolidCollision(pos - new Vector2(RbFrontW / 2f), RbFrontW, RbFrontW)) break;   // 前头撞方块没了,后面不再留节
				}
				if (hitAt < 0) continue;
				// 画到目标是前提;再比顺带画到几只、在目标身边留了几节,越早画到越好,偏得少的优先
				float score = others * 50f + cover * 5f - hitAt - System.Math.Abs(k) * 0.5f;
				if (score > bestScore) { bestScore = score; bestA = a; bestK = k; bestFrame = hitAt; bestOthers = others; }
			}
			if (bestScore == float.MinValue) { why = "推了 ±60° 都画不到它(被挡/太近/弯下去了)"; return false; }
			dir = new Vector2((float)System.Math.Cos(bestA), (float)System.Math.Sin(bestA));
			why = $"放彩虹 偏{bestK}° 第{bestFrame}帧画到" + (bestOthers > 0 ? $" 顺带{bestOthers}只" : "");
			return true;
		}

		// 该先上 debuff 就返回那把武器的热键栏格,不用返回 -1。只在看得见目标、手空着时问
		// 上一次 Pick 为什么没浇(给 BossFire 每秒小结看;11-07 机械骷髅王一整场一下没浇,头又不免疫灵液)
		public static string LastWhy = "";

		public static int Pick(Player p, NPC target)
		{
			if (target == null || !target.active) { LastWhy = "没目标"; return -1; }
			if (WeaponRotation.OnlyItem > 0) { LastWhy = "只用指定武器"; return -1; }
			Track(target);
			if (System.Math.Abs(p.Center.X - target.Center.X) + System.Math.Abs(p.Center.Y - target.Center.Y) > MaxCells * 16f) { LastWhy = "太远"; return -1; }
			LastWhy = "免疫";
			foreach (var (item, buff) in Table)
			{
				if (target.buffImmune[buff]) continue;
				if (target.HasBuff(buff)) { _misses = 0; _firedAt = 0; _shots = 0; LastWhy = "已挂上"; return -1; }
				if (_shots >= MaxShots) { LastWhy = $"这只已经浇了{_shots}次"; return -1; }
				// 上一发还在飞
				if (_firedAt != 0 && Main.GameUpdateCount - _firedAt < WaitTicks) { LastWhy = "上一发在飞"; return -1; }
				if (_misses >= MaxMisses) { LastWhy = $"落空{_misses}次不再浇"; return -1; }
				int slot = Find(p, item);
				if (slot < 0) { LastWhy = "身上没有"; continue; }
				LastWhy = "浇";
				// 上一发等够了还没挂上:算落空一次
				if (_firedAt != 0)
				{
					_misses++;
					_firedAt = 0;
					DiagLog.Write($"[combat] {p.inventory[slot].Name} 没给 {target.TypeName} 挂上 debuff,第 {_misses}/{MaxMisses} 次");
					if (_misses >= MaxMisses) return -1;
				}
				return PlaceAction.HomeSlot(slot);
			}
			return -1;
		}

		// 这一帧按下去打的是挂 debuff 的武器:记下时间,等它飞到再看
		public static void Fired(Player p, Item it, NPC target)
		{
			// 只有这一帧 PickField 挑中的才算"放了场地技能"(彩虹枪停用后当普通武器打,不记成场地技能、不占总间隔)
			if (it != null && !it.IsAir && FieldSkills.PickedNow(it.type))
			{
				FieldSkills.OnFired(p, it.type, FieldAim);
				DiagLog.Write($"[combat] {(IsClinger(it) ? "放火墙" : IsRainbow(it) ? "放彩虹" : "放雨云")} {it.Name} 对 {(target != null ? target.TypeName : "?")} ({(int)(FieldAim.X / 16f)},{(int)(FieldAim.Y / 16f)}) {FieldWhy}");
				return;
			}
			FieldSkills.CastOver();   // 按下的是别的:上一下场地技能早放完了,别让它的瞄准点带到这一下
			if (it == null || it.IsAir || !Table.ContainsKey(it.type) || target == null) return;
			if (target.whoAmI != _npc || target.type != _npcType) { _npc = target.whoAmI; _npcType = target.type; _misses = 0; _shots = 0; }
			// 按下那帧和动画开始之间隔一帧,同一发可能进来两次:10 帧内只记一次
			if (_firedAt == 0 || Main.GameUpdateCount - _firedAt > 10) _shots++;
			_firedAt = Main.GameUpdateCount;
		}

		// 热键栏 + 背包(前 50 格)里第一把这种、现在用得了的;没有 -1。只对类型对上的格子问 Usable(它会顺手喝魔力药)
		static int Find(Player p, int type)
		{
			int end = System.Math.Min(50, p.inventory.Length);
			int slot = 0;
			while (slot < end && !(p.inventory[slot] is { IsAir: false } held && held.type == type && Combat.Usable(p, slot))) slot++;
			return slot < end ? slot : -1;
		}
	}
}
