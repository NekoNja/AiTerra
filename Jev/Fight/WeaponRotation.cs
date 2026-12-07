using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【穿插武器】手只有一只,轮着用几把时秒伤是它们的平均,加伤害的只有空档。
	// 原版的空档只有一种:所有射弹共用一个 itemTime,发一颗要等它走完,再按这把的 useTime 重新计,
	// 挥砍不看它。所以星怒发完星星到下一颗之间,可以换快刀接着砍。
	// 反过来这段时间换远程或法术没用:打不出来,打出来了也是把下一颗星星往后推
	// (实测星怒穿插火花魔棒:星星少四分之一,加上火花的伤害总数持平)。
	// 不排轮换表:手每次空下来(itemAnimation==0)算一遍这一下能打出多少、占手多久,取每帧伤害最高的。
	// 挥到一半绝不换,所以不卡手。目标在墙后不走这里,还是只用穿墙武器
	public static class WeaponRotation
	{
		// /weapon_rotation 关掉就退回老的选法
		public static bool Enabled = true;

		// 按下去到动画开始差一帧
		const int PressFrames = 1;
		const float ShortSwordReachPx = 16f, SpearReachPx = 96f;

		// 上一次 Pick 的说明(日志用):选了哪把、每帧多少、为什么别的不行
		public static string LastNote = "";
		// 最近一次 PickTier 挑中那把的每帧伤害(手雷拿它比,见 Grenades)
		public static float LastRate;

		// 热键栏里这一下打得到的里面最划算的,什么都打不到时返回 -1(调用方就不出手)。
		// 看不看得见都走这里:枪弓要弹道通(clear),近战要够得着且原版判打得到,穿墙武器(星怒)隔墙也算、按 HitChance 折算
		// 【星怒只补伤害】(11-07 主播:偶尔一路用星怒打到怪死;星怒本身不参与攻击判断)。分两档:
		//   第一档:除穿墙武器(星怒这类)以外的里挑;
		//   第一档这一下哪把都打不到,才看第二档:穿墙武器只当近战挥一下(够得着才算),挥的时候照样掉星星,算白送的伤害。
		//   掉星星本身不算进评分,所以不会因为星星能隔墙砸就一直用它
		// 【只用指定武器】(11-11 主播:"只用狙击枪,这次过了,输出很快")。/weapon_only {"item":id},0 = 照常轮换。
		// 开着时只挑热键栏里这一种(狙击也不受"只在一条线上/别的够不着"那条限制),黄金雨/雨云也不放
		public static int OnlyItem;

		// 【持续开火的武器】(11-11 主播:"自动战斗不会使用星璇机枪")。星璇机枪这类 channel 武器要一直按住,
		// 手持的枪弹幕才持续发子弹;松手它就收掉。原来隔帧点按,一下只出一两发,账本又按"第一下打出多少"记,
		// 数值很低,轮换里永远选不上
		// 11-12 主播:"战斗系统对悠悠球的适配性太差了,可以说是基本没有"。悠悠球(和彩虹魔杖、链球这类)也是 channel:
		// 按住才留在外面打,一松手就收回。原来只认带弹药的,悠悠球扔出去下一帧就松手,伤害几乎为零
		public static bool Channel(Item it) => it != null && !it.IsAir && it.channel && !Port145Weapons.Slash(it.type);   // 11-22:燧石点按出斩击,不按住蓄力

		public static bool IsWhip(Item it) => it != null && !it.IsAir && it.shoot > ProjectileID.None && ProjectileID.Sets.IsAWhip[it.shoot];

		public static bool IsYoyo(Item it) => it != null && !it.IsAir && it.shoot > 0 && ItemID.Sets.Yoyo[it.type];

		// 【鞭子射程按每条鞭子算】(11-22 主播:"对鞭子的范围进行准确的预计,不要出现过远打不到怪,然后一直空挥的情况")。
		// 以前所有鞭子一律 180px:锥鞭(蛛网鞭)只有 9 格、星座 33 格,短的站在打不到的地方空挥,长的被低估一半往怪身上凑。
		// 射程照 wiki「鞭」类型表的「范围(格)」(https://terraria.wiki.gg/zh/wiki/鞭,1.4.5 数值;Port145 按 1.4.5 改了老鞭子),
		// 乘身上的鞭子射程加成(黑曜石/提基/星尘套 +30%、莫比乌斯带/衔尾蛇指环 +10%,原版都记在 whipRangeMultiplier)。
		// 表里没有的模组鞭子按原版挥鞭公式估:鞭梢 ≈ 射速 × 2×useAnimation × 射程倍率(和表里 1.4.5 鞭子对得上,误差一成以内)。
		// 鞭梢只在挥到最远那一瞬间够得着:碰撞箱之间按 WhipHit × 范围 − 半个人宽算(定住人和靶子逐格实测标定,见 docs/PORT145_COMBAT_1122.md)
		public static float WhipHit = 0.95f;
		static System.Collections.Generic.Dictionary<int, float> _whipTiles;
		static System.Collections.Generic.Dictionary<int, float> WhipTiles()
		{
			if (_whipTiles != null) return _whipTiles;
			var d = new System.Collections.Generic.Dictionary<int, float>
			{
				[ItemID.BlandWhip] = 11, [ItemID.ThornWhip] = 15, [ItemID.BoneWhip] = 18, [ItemID.FireWhip] = 21, [ItemID.CoolWhip] = 23,
				[ItemID.SwordWhip] = 24, [ItemID.ScytheWhip] = 28, [ItemID.MaceWhip] = 28, [ItemID.RainbowWhip] = 33,
			};
			if (ModLoader.TryGetMod("Port145", out var m))
				foreach (var (n, t) in new (string, float)[] { ("CobWhip", 9), ("SlimeWhip", 11), ("CorruptWhip", 14), ("CrimsonWhip", 13), ("MeteorWhip", 17),
					("FlowerWhip", 27), ("EelWhip", 30), ("ConstellationWhip", 33), ("MoonLordWhip", 34) })
					if (m.TryFind<ModItem>(n, out var mi)) d[mi.Type] = t;
			return _whipTiles = d;
		}
		const float WhipReachFallbackPx = 180f;
		// 鞭梢离人中心最远多少 px(不含身上的射程加成)
		public static float WhipTipPx(Item it)
		{
			if (it == null || it.IsAir || it.shoot <= ProjectileID.None) return WhipReachFallbackPx;
			if (WhipTiles().TryGetValue(it.type, out float tiles)) return tiles * 16f;
			if (!ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr)) return WhipReachFallbackPx;
			float range = pr.WhipSettings.RangeMultiplier > 0f ? pr.WhipSettings.RangeMultiplier : 1f;
			int anim = ContentSamples.ItemsByType.TryGetValue(it.type, out var sample) && sample.useAnimation > 0 ? sample.useAnimation : it.useAnimation;
			float speed = it.shootSpeed > 0f ? it.shootSpeed : 4f;
			return speed * 2f * anim * range;
		}
		// 碰撞箱之间最多隔多少还打得到
		public static float WhipReachPx(Player p, Item it) =>
			System.MathF.Max(40f, WhipHit * WhipTipPx(it) * (p?.whipRangeMultiplier ?? 1f) - (p?.width ?? 20) / 2f);

		// 悠悠球绳长:原版 AI_099 用 ProjectileID.Sets.YoyosMaximumRange,戴了白绳(yoyoString)×1.25+30
		public static float YoyoRangePx(Player p, Item it)
		{
			float r = it.shoot > 0 ? ProjectileID.Sets.YoyosMaximumRange[it.shoot] : 0f;
			if (r <= 0f) r = 200f;
			if (p.yoyoString) r = r * 1.25f + 30f;
			return r;
		}

		// 【热键栏里最远能打多远】(px,中心距)。走位"射程外主动靠近"用(11-13 主播:没被 boss 盯上的那个人不往前凑,法师输出浪费)。
		// 射击武器:实测射程(ShotLedger.RangePx)减余量;没量过的按 AttackCells(横+竖 59 格)折成直线约七成;悠悠球按绳长;近战按刀长/斩击
		// 【按本职业武器的射程走位】(11-23 大师第一天 克 bug 16:克是法师,快捷栏里有木弓。走位按"最远那把"靠近 boss,木弓射得远,
		// 人站在钻石法杖射程外,开火时只有木弓打得到,last_pick 一直是木弓)。登记了魔法/远程职业、快捷栏里有能用的本职业武器时,
		// 只按本职业的武器算射程(够不着就往 boss 靠到法杖射程);本职业的一把都用不了(没蓝)才按全部。
		// 近战/悠悠球/召唤不改:近战贴脸、召唤师为补鞭子标记往 boss 身上贴都太危险(召唤物才是输出),照旧按最远那把站
		public static float MaxReachPx(Player p)
		{
			string cls = WeaponPriority.Active(p) ? WeaponPriority.MyClass : "";
			if (cls == "magic" || cls == "ranged")
			{
				float own = MaxReachPx(p, onClassOnly: true);
				if (own > 0f) return own;
			}
			return MaxReachPx(p, onClassOnly: false);
		}

		static float MaxReachPx(Player p, bool onClassOnly)
		{
			float best = 0f;
			for (int i = 0; i < 10; i++)
			{
				if (!Fits(p, i)) continue;
				var it = p.inventory[i];
				if (onClassOnly && (Combat.SupplementOnly(it) || !WeaponPriority.OnClass(p, it))) continue;
				float r;
				if (IsYoyo(it)) r = YoyoRangePx(p, it);
				else if (IsSlash(it)) r = SlashReachPx(p, it);
				else if (it.shoot > ProjectileID.None && ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var proj))
				{
					if (proj.minion || proj.sentry) continue;
					if (proj.aiStyle == ProjAIStyleID.ShortSword) r = ShortSwordReachPx;
					else if (proj.aiStyle == ProjAIStyleID.Spear) r = SpearReachPx;
					else if (ProjectileID.Sets.IsAWhip[it.shoot]) r = WhipReachPx(p, it);
					else
					{
						float cap = Combat.AttackCells * 16f * 0.7f;
						r = ShotLedger.RangePx(it.type) is { } mr && !Channel(it) ? System.MathF.Min(cap, mr - Combat.RangeMarginCells * 16f) : cap;
						// 【没实测过的按弹幕数据估】,和开火那边(ShotLands)同一个数(11-18 测试:鱼的烈焰回旋镖开火按 18 格算,
						// 这里按 41 格算,鱼站在 18~31 格之间走位以为打得到、不往 boss 靠,开火又说打不到,一半时间干站着)
						if ((ShotLedger.RangePx(it.type) == null || Channel(it)) && EstimatedRangePx(it, proj) is { } est) r = System.MathF.Min(r, est);
						if (Returning(proj) && ShotLedger.RangePx(it.type) is { } mrr && EstimatedRangePx(it, proj) is { } est2) r = System.MathF.Min(cap, System.MathF.Max(mrr, est2));
					}
				}
				else r = Combat.SwingReachPx(it);
				if (r > best) best = r;
			}
			return best;
		}

		// 【测试用】这些武器的原版字段和自动战斗的归类(/debug_weapon_info)
		public static string InfoJson(Player p, System.Collections.Generic.List<int> ids)
		{
			var sb = new System.Text.StringBuilder("{\"ok\":true,\"items\":[");
			bool first = true;
			foreach (int id in ids)
			{
				if (!ContentSamples.ItemsByType.TryGetValue(id, out var it)) continue;
				ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr);
				if (!first) sb.Append(','); first = false;
				string esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
				sb.Append($"{{\"id\":{id},\"name\":\"{esc(it.Name)}\",\"damage\":{it.damage},\"useTime\":{it.useTime},\"useAnimation\":{it.useAnimation},\"reuseDelay\":{it.reuseDelay},\"autoReuse\":{(it.autoReuse ? "true" : "false")},\"useStyle\":{it.useStyle},\"noMelee\":{(it.noMelee ? "true" : "false")},\"channel\":{(it.channel ? "true" : "false")},\"useAmmo\":{it.useAmmo},\"mana\":{it.mana},\"shootSpeed\":{it.shootSpeed:0.##},\"shootsEveryUse\":{(it.shootsEveryUse ? "true" : "false")},\"melee\":{(it.CountsAsClass(Terraria.ModLoader.DamageClass.Melee) ? "true" : "false")},\"shoot\":{it.shoot}");
				if (pr != null)
					sb.Append($",\"proj\":{{\"name\":\"{esc(pr.Name)}\",\"aiStyle\":{pr.aiStyle},\"tileCollide\":{(pr.tileCollide ? "true" : "false")},\"timeLeft\":{pr.timeLeft},\"extraUpdates\":{pr.extraUpdates},\"penetrate\":{pr.penetrate},\"ownerHitCheck\":{(pr.ownerHitCheck ? "true" : "false")},\"size\":[{pr.width},{pr.height}],\"localImmune\":{(pr.usesLocalNPCImmunity ? pr.localNPCHitCooldown : -99)},\"idImmune\":{(pr.usesIDStaticNPCImmunity ? pr.idStaticNPCHitCooldown : -99)},\"whip\":{(ProjectileID.Sets.IsAWhip[it.shoot] ? "true" : "false")},\"yoyo\":{(ItemID.Sets.Yoyo[id] ? "true" : "false")}}}");
				float? est = pr != null ? EstimatedRangePx(it, pr) : null;
				sb.Append($",\"ours\":{{\"slash\":{(IsSlash(it) ? "true" : "false")},\"through_wall\":{(Combat.ThroughWall(it) ? "true" : "false")},\"sky_faller\":{(Combat.SkyFaller(id) ? "true" : "false")},\"channel\":{(Channel(it) ? "true" : "false")},\"est_range_cells\":{(est is float e ? (e / 16f).ToString("0.0") : "null")},\"measured_range_cells\":{(ShotLedger.RangePx(id) is float m ? (m / 16f).ToString("0.0") : "null")},\"measured_per_use\":{(ShotLedger.PerUse(id) is float u ? u.ToString("0") : "null")},\"swing_reach_px\":{Combat.SwingReachPx(it):0},\"slash_reach_px\":{(p != null ? SlashReachPx(p, it) : 0):0}}}}}");
			}
			return sb.Append("]}").ToString();
		}

		// 悠悠球贴着怪大约每这么多帧打一下(本地无敌帧),拿它估每帧伤害
		const float YoyoHitEvery = 12f;

		public static int Pick(Player p, NPC target)
		{
			if (!Enabled) return -1;
			if (OnlyItem > 0)
			{
				_sniperOk = true;
				int only = PickTier(p, target, wallTier: Combat.SupplementOnly(ContentSamples.ItemsByType.TryGetValue(OnlyItem, out var oi) ? oi : null), onlyType: OnlyItem);
				_sniperOk = false;
				// 【锁了跟鼠标飞的武器、打不出伤害:临时换】(12-04 #40:/weapon_only 锁魔法导弹补毒刺,基本打不中,被黄蜂叮死)。
				// 只管这类武器:这一下它打不到(怪在鼠标够不着的地方 GuidedShot.InControl、没蓝),或者刚按了几秒一下没打中
				// (GuidedShot.LockBackedOff),就按平常的轮换挑一把;锁定本身不动,条件恢复(够得着、临时换的时间到)就换回它
				string why = GuidedShot.IsGuidedType(OnlyItem) ? GuidedLockWhy(p, target, only) : null;
				if (why != null)
				{
					string lockNote = LastNote; float lockRate = LastRate;
					int alt = PickFree(p, target);
					if (alt >= 0 && p.inventory[alt].type != OnlyItem)
					{
						LastNote = $"锁的 {Lang.GetItemNameValue(OnlyItem)}{why},临时换 " + LastNote;
						return alt;
					}
					LastNote = lockNote; LastRate = lockRate;
				}
				if (only < 0) LastNote = $"只用 {Lang.GetItemNameValue(OnlyItem)}:" + LastNote;
				return only;
			}
			return PickFree(p, target);
		}

		// 锁的导引武器为什么这一下该临时换(null = 不换)
		static string GuidedLockWhy(Player p, NPC target, int only)
		{
			if (GuidedShot.LockBackedOff) return GuidedShot.LockWhy;
			if (only >= 0 || p.itemTime > 0) return null;   // itemTime 没走完是在等这一下,不算打不到
			return target != null && !GuidedShot.InControl(p, target) ? "够不着(鼠标被夹在人周围,怪在外面)" : "这一下打不到";
		}

		// 不锁武器时的挑法(/weapon_only 没开,或者锁的导引武器临时换)
		static int PickFree(Player p, NPC target)
		{
			// 【狙击只在两种时候用】(主播 11-10):目标和别的怪排在一条枪线上(两只以上,狙击能穿透),或者别的远程都够不着(超出 Combat.AttackCells、
			// 只有狙击打得到)。平时用其他远程。贴脸、近战够得着的还是走原来的规则
			_sniperOk = false;
			int best = PickTier(p, target, wallTier: false);
			bool bestIsMelee = best >= 0 && (!p.inventory[best].noMelee || IsSlash(p.inventory[best]));
			string plain = LastNote;
			bool stacked = !bestIsMelee && Combat.Stacked(p, target);
			if ((best < 0 || stacked) && HasSniper(p))
			{
				_sniperOk = true;
				int withSniper = PickTier(p, target, wallTier: false, sniperOnly: true);
				_sniperOk = false;
				if (withSniper >= 0) { LastNote = $"狙击({(stacked ? "两只以上在一条线上" : "别的远程够不着")}) " + LastNote; return withSniper; }
				LastNote = plain;
			}
			// 撒旦军队:第一档(枪)这一下打不到时,镰刀按它的弹幕射程用(11-09 第七场巨兽鲨没子弹,镰刀只当近战挥,79 秒只出手 57 下)
			if (best < 0 && Dd2.Active && Dd2.IsFoe(target) && Dd2Aoe(p, target, need: 1) is >= 0 and var solo)
			{ LastNote = $"枪打不到用穿透 {p.inventory[solo].Name}"; return solo; }
			if (best < 0)
			{
				string first = LastNote;
				// 第一档这一下哪把都打不到(悠悠球够不着、没有远程):补刀位的星怒不再只限 10 格(11-12 主播:"boss 在悠悠球范围外时并没有用星怒补伤害")
				best = PickTier(p, target, wallTier: true, anyStarRange: true);
				if (best >= 0) LastNote = "补刀 " + LastNote;
				else LastNote = first;
				return best;
			}
			// 【镰刀插队】(11-08 主播:"镰刀也是补刀位,镰刀可以插队,如果怪物过近的话可以双切镰刀+远程")。
			// 怪离得近(中心 CutInCells 格内)、补刀位里有直着穿墙的(镰刀这类,不是星怒那种天上掉的)打得到:
			// 上一下没用它就这一下用它,用过了就换回第一档那把,两把轮着来
			// 【撒旦军队扎堆用穿透的】(主播 11-09:"群攻武器比如死神镰刀会优于巨兽鲨")。守水晶时镰刀这类直着穿透的补刀位
			// 够得着这只、它射程里有 ≥2 只撒旦军队的怪,就一直用它,不和主武器轮换。只在 Dd2.Active 时
			int aoe = Dd2.Active && Dd2.IsFoe(target) ? Dd2Aoe(p, target) : -1;
			if (aoe >= 0) { LastNote = $"扎堆用穿透 {p.inventory[aoe].Name} " + LastNote; return aoe; }
			// 镰刀插队(11-08 的做法:怪近了镰刀和远程轮着用)11-10 主播收回:远程为主,镰刀只在看不到目标时补伤。
			// 看得见时一律用第一档;CutIn 留着没删,万一要改回去
			// 【切鞭】(11-22,见 WhipSwap):挑中的是鞭子、身上有召唤物时,按标记栏在"这一下打得到"的几把鞭子里轮着补标记
			if (WhipSwap.Mode > 0 && best >= 0 && IsWhip(p.inventory[best]))
			{
				float wg = Gap(p, target);
				bool wclear = Combat.CanSeeTarget(p, target) && Combat.ClearShot(p, target);
				int sw = WhipSwap.Choose(p, target, best,
					i => IsWhip(p.inventory[i]) && Fits(p, i) && !TooFarFor(p, p.inventory[i], target) && ShotLands(p, p.inventory[i], wg, wclear),
					i => ShotValue(p, p.inventory[i]) / (float)System.Math.Max(1, CycleFrames(p, p.inventory[i], wg)));
				if (sw >= 0 && sw != best) { LastNote = WhipSwap.Last + " | " + LastNote; return sw; }
			}
			return best;
		}

		const float CutInCells = 10f;

		static int Dd2Aoe(Player p, NPC target, int need = 2)
		{
			float gap = Gap(p, target);
			bool clear = Combat.CanSeeTarget(p, target) && Combat.ClearShot(p, target);
			int best = -1; float bestDamage = 0f;
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (!Fits(p, i) || !Combat.SupplementOnly(it) || Combat.SkyFaller(it.type) || !ShotLands(p, it, gap, clear)) continue;
				if (Dd2Target.FoesNear(p.Center, Combat.PierceReachPx(it.type)) < need) continue;
				float d = p.GetWeaponDamage(it);
				if (d > bestDamage) { bestDamage = d; best = i; }
			}
			return best;
		}

		static int CutIn(Player p, NPC target)
		{
			if (Microsoft.Xna.Framework.Vector2.Distance(p.Center, target.Center) / 16f > CutInCells) return -1;
			float gap = Gap(p, target);
			bool clear = Combat.CanSeeTarget(p, target) && Combat.ClearShot(p, target);
			int best = -1; float bestDamage = 0f;
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (!Fits(p, i) || !Combat.SupplementOnly(it) || Combat.SkyFaller(it.type) || !ShotLands(p, it, gap, clear)) continue;
				float d = p.GetWeaponDamage(it);
				if (d > bestDamage) { bestDamage = d; best = i; }
			}
			return best;
		}

		static int PickTier(Player p, NPC target, bool wallTier, bool sniperOnly = false, int onlyType = 0, bool anyStarRange = false)
		{
			float gap = Gap(p, target);
			bool seen = Combat.CanSeeTarget(p, target);
			bool clear = seen && Combat.ClearShot(p, target);
			// 第二档:星星只在 StarfuryCells 格内算(主播:星怒索敌 10 格),再远只当近战挥
			bool starRange = anyStarRange || Microsoft.Xna.Framework.Vector2.Distance(p.Center, target.Center) / 16f <= Combat.StarfuryCells;
			_wormTarget = WormSegment(target);
			int shooter = Shooter(p, gap, clear, target, wallTier, starRange, sniperOnly, onlyType);
			int best = -1;
			float bestRate = 0f;
			var note = new System.Text.StringBuilder();
			for (int i = 0; i < 10; i++)
			{
				if (!Fits(p, i) || Combat.SupplementOnly(p.inventory[i]) != wallTier || TooFarFor(p, p.inventory[i], target)) continue;
				var it = p.inventory[i];
				if (sniperOnly && !IsSniper(it)) continue;
				if (onlyType > 0 && it.type != onlyType) continue;
				// 【镰刀只在看不到目标时补伤】(主播 11-10)。直着穿墙的补刀位(死神镰刀这类,不是天上掉的星怒)看得见时不用;
				// 撒旦军队里照旧(那是 11-09 另定的打法,见 Dd2Aoe)
				if (wallTier && seen && !Combat.SkyFaller(it.type) && !(Dd2.Active && Dd2.IsFoe(target))) continue;
				int frames = CycleFrames(p, it, gap);
				// 普通挥砍:够得着,而且原版判打得到(隔着实心墙砍不到,穿墙的怪除外)
				float dealt = !it.noMelee && gap <= Combat.SwingReachPx(it) && CanHitThrough(p, target, slash: false) ? p.GetWeaponDamage(it) : 0f;
				// 斩击剑(永夜刃这类)的伤害全在斩击上,够得着、原版判打得到就算,不跟射击武器抢 itemTime
				if (IsSlash(it)) { if (gap <= SlashReachPx(p, it) && CanHitThrough(p, target, slash: true)) dealt += SlashDamage(p, it); }
				// 动画走完之前 itemTime 到 0 就赶得上这一发
				else if (i == shooter && p.itemTime < frames) dealt += ShotValue(p, it, gap) * HitChance(it, target) * WormMult(it);
				float rate = dealt / frames;
				if (rate > 0f) note.Append($"{it.Name}{rate:0.00} ");
				// 【武器优先表】(11-19)打得到的几把里,本职业排序表靠前的先用;排名一样/不归排序管才比每帧伤害
				if (PreferRanked(p, it, rate, best >= 0 ? p.inventory[best] : null, bestRate, gap)
					?? (rate > bestRate || (rate == bestRate && rate > 0f && i == p.selectedItem)))
				{
					bestRate = rate;
					best = i;
				}
			}
			LastRate = best >= 0 ? bestRate : 0f;
			LastNote = best < 0 ? $"都打不到 差{gap:0}px{(clear ? "" : " 弹道不通")}" : $"差{gap:0}px{(clear ? "" : " 弹道不通")} 每帧 {note.ToString().TrimEnd()}";
			return best;
		}

		// 射击武器这一下打出去的伤害:实测过就用实测的(ShotLedger,散弹枪一枪好几颗、玛瑙爆破枪还带一发爆破弹),
		// 没测过的先按模型、再乘 UntriedBoost 让它先用上两下测出真数。以前只按一颗子弹算,
		// 玛瑙爆破枪被低估好几倍,掉星星的星怒反而"更划算"(11-07 主播:该用玛瑙的时候用星怒)
		const float UntriedBoost = 3f;
		// 持续开火的(星璇机枪):不看账本(账本只量第一下动画窗口里冒出来的弹幕),按"这段动画时间里每隔 useTime 一发子弹"算
		const float GuidedTypicalGapPx = 18f * 16f;
		static float ShotValue(Player p, Item it, float gap = GuidedTypicalGapPx) =>   // 12-04 #39:gap 给跟鼠标飞的按真实距离折算(见 GuidedShot.FlyFrames),没给按典型的 18 格
			GuidedShot.IsGuided(it) ? GuidedShot.RatePerFrame(p, it, gap, ShotDamage(p, it)) * HandFrames(p, it)   // 11-26 彩虹魔杖这类:一发打几下、飞过去要时间(见 GuidedShot)
			: IsYoyo(it) ? ShotDamage(p, it) * HandFrames(p, it) / YoyoHitEvery
			// 11-30 蓄力法杖(冰川之牙):一轮只出满蓄的一发(×4),一轮 = 蓄满 + 出手后占手(见 Port145Weapons.ChargeShot)
			: Port145Weapons.ChargeShot(it.type) ? ShotDamage(p, it) * Port145Weapons.ChargeMult * HandFrames(p, it) / Port145Weapons.ChargeCycleFrames(p, it)
			: Channel(it) ? ShotDamage(p, it) * HandFrames(p, it) / (float)System.Math.Max(1, CombinedHooks.TotalUseTime(it.useTime, p, it))
			: ShotLedger.PerUse(it.type) is { } measured ? measured : ShotDamage(p, it) * (ShotLedger.Tried(it.type) ? 1f : UntriedBoost);

		// 手雷这类打一发少一个,留给人自己决定。
		// 挂 debuff 的武器(黄金雨)不进轮换:只在目标没挂上时由 DebuffWeapon 拿出来浇一下,挂上了换"能打到的武器"
		// (11-06 主播)。不然和永夜刃每帧伤害打平(都是 1.58),贴身照样一直浇黄金雨
		static bool Fits(Player p, int i) => Combat.Usable(p, i) && !p.inventory[i].consumable && !DebuffWeapon.Applies(p.inventory[i])
			// 12-03:打肉山远程分工不用鞭子(烈焰火鞭射程十来格,够得着时人已经贴着饿鬼了)
			&& !(WofFight.NoWhips && IsWhip(p.inventory[i]));

		// 【斩击剑】1.4.4 的永夜刃、真永夜刃、断钢剑、泰拉刃这类:挥一下放出一道斩击弹幕(aiStyle 190),
		// 物品本身 noMelee,伤害全在斩击上。11-06 测试存档 /debug_shot_trace 量的永夜刃:弹幕 972、tileCollide=false、
		// ownerHitCheck=true(原版只打人"打得到"的怪,隔着实心墙打不到)、scale 1→1.19。
		// 以前它按"射击武器"算,每帧伤害里只有一把射击武器记弹幕伤害:有凤凰爆破枪时永夜刃记成 0,
		// 怪一贴近,星怒凭挥砍伤害赢了它(11-06 主播:怪接近时用星怒不用永夜刃)。现在按近战算,够得着就记
		const int SlashAiStyle = 190;
		// 斩击是一个扇形,半径约 94px × scale(从人中心算)。打个八折再减掉半个身子宽,当"碰撞箱之间最多隔多少"
		const float SlashConePx = 94f;

		public static bool IsSlash(Item it) =>
			it != null && !it.IsAir && it.shoot > ProjectileID.None
			&& (Port145Weapons.Slash(it.type) || ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr) && pr.aiStyle == SlashAiStyle);

		public static float SlashReachPx(Player p, Item it) =>
			IsSlash(it) ? 0.8f * SlashConePx * p.GetAdjustedItemScale(it) - p.width / 2f : 0f;

		// 原版这一下打不打得到:斩击要人能"打到"怪(ownerHitCheck,Collision.CanHit);
		// 普通挥砍也一样,只有穿墙的怪(noTileCollide:钻地的虫子、幽灵)隔着墙也砍得到
		static bool CanHitThrough(Player p, NPC n, bool slash) =>
			(!slash && n.noTileCollide) || Collision.CanHit(p.position, p.width, p.height, n.position, n.width, n.height);

		// 热键栏里最好的远程(射得远的:不算短剑、矛、鞭子、随从)每帧伤害不比最好的近战差。
		// 走位规划器用它决定要不要往怪身上贴(Combat.MeleeReachPx)
		public static bool RangedBeatsMelee(Player p)
		{
			float melee = 0f, shot = 0f;
			for (int i = 0; i < 10; i++)
			{
				if (!Fits(p, i)) continue;
				var it = p.inventory[i];
				int frames = HandFrames(p, it);
				if (!it.noMelee || IsSlash(it)) melee = System.MathF.Max(melee, p.GetWeaponDamage(it) / (float)frames);
				// 悠悠球按"够得着时"算(绳长内都能打),不然 1000px 外判打不到,星怒挥砍反倒显得划算,走位就往 boss 身上贴
				if (!IsSlash(it) && !Combat.SupplementOnly(it) && ShotLands(p, it, IsYoyo(it) ? 0f : 1000f, true))
					shot = System.MathF.Max(shot, ShotValue(p, it) * HitChance(it) / (float)System.Math.Max(frames, CombinedHooks.TotalUseTime(it.useTime, p, it)));
			}
			return shot > 0f && shot >= melee;
		}

		// 【诊断:每把为什么这一下不算】(11-18 联机第四天:克 29000 帧报"哪把都打不到(差300px 打得到)",看不出是哪一条把枪划掉的)。
		// Combat 不出手时隔一阵记一行
		public static string Explain(Player p, NPC target)
		{
			var sb = new System.Text.StringBuilder();
			float gap = Gap(p, target);
			bool seen = Combat.CanSeeTarget(p, target), clear = seen && Combat.ClearShot(p, target);
			sb.Append($"差{gap:0}px 横竖{Combat.CellsTo(p, target)}格 看得见={seen} 弹道通={clear} 画面内={Combat.InView(p, target)} itemTime={p.itemTime} reuse={p.reuseDelay} |");
			_wormTarget = WormSegment(target);
			int shooter = Shooter(p, gap, clear, target, false);
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.damage <= 0) continue;
				string why;
				if (!Combat.Usable(p, i)) why = "不可用(没弹药/没蓝/工具)";
				else if (!Fits(p, i)) why = "消耗品或 debuff 武器";
				else if (TooFarFor(p, it, target)) why = "TooFarFor";
				else if (it.shoot > ProjectileID.None && !IsSlash(it) && !ShotLands(p, it, gap, clear)) why = $"ShotLands=否(射程 {(ShotLedger.RangePx(it.type) is { } r ? (r / 16f).ToString("0.0") + "格" : "未量")})";
				else if (it.shoot > ProjectileID.None && !IsSlash(it) && i != shooter) why = $"不是这一下的射手(射手槽{shooter})";
				else why = $"可以 每下{ShotValue(p, it, gap):0} 命中{HitChance(it, target):0.00}";
				sb.Append($" [{i}]{it.Name}:{why}");
			}
			return sb.ToString();
		}

		// 热键栏里有近战武器(挥砍或斩击剑,不是短剑/矛这种射出去的)
		public static bool HasMelee(Player p)
		{
			for (int i = 0; i < 10; i++)
				if (Fits(p, i) && (!p.inventory[i].noMelee || IsSlash(p.inventory[i]))) return true;
			return false;
		}

		// 看不见的目标(人和怪中心那条线被挡):近战够得着、原版又判打得到,就用近战,选每帧伤害最高的那把;不然返回 -1,
		// 调用方换穿墙武器。"看不见"只看中心那条线,钻地的虫子、台阶下面的怪、擦着方块角的都算看不见
		public static int MeleeInReach(Player p, NPC target)
		{
			float gap = Gap(p, target);
			int best = -1;
			float bestRate = 0f;
			for (int i = 0; i < 10; i++)
			{
				if (!Fits(p, i)) continue;
				var it = p.inventory[i];
				bool slash = IsSlash(it);
				if (it.noMelee && !slash) continue;
				if (gap > (slash ? SlashReachPx(p, it) : Combat.SwingReachPx(it)) || !CanHitThrough(p, target, slash)) continue;
				float rate = (slash ? SlashDamage(p, it) : p.GetWeaponDamage(it)) / (float)HandFrames(p, it);
				if (rate > bestRate) { bestRate = rate; best = i; }
			}
			return best;
		}

		// 日志用:离目标差多少 px、热键栏里刀最长的那把能挥多远
		public static string ReachNote(Player p, NPC target)
		{
			var sb = new System.Text.StringBuilder($"差{Gap(p, target):0}px");
			sb.Append(Collision.CanHit(p.position, p.width, p.height, target.position, target.width, target.height) ? " 打得到" : " 隔墙");
			for (int i = 0; i < 10; i++)
			{
				if (!Fits(p, i)) continue;
				var it = p.inventory[i];
				bool slash = IsSlash(it);
				if (it.noMelee && !slash) continue;
				sb.Append($" {it.Name}{(slash ? "斩击" : "刀长")}{(slash ? SlashReachPx(p, it) : Combat.SwingReachPx(it)):0}px/每帧{p.GetWeaponDamage(it) / (float)HandFrames(p, it):0.00}");
			}
			return sb.ToString();
		}

		// 从天上落下来的(星怒、流星法杖、暴雪法杖这类穿墙武器):落点在光标那一行,怪一动就砸空,
		// 贴身打会动的怪远不如直接砍/射准。比每帧伤害时按这个比例算(11-06 主播:常用星怒,伤害跟不上)
		// 星星从屏幕上方落到光标要好几十帧,目标在这段时间里跑开就砸空:按目标当前速度再折一次,
		// 站着不动 0.6,每帧跑 1px 约 0.36,跑 3px 约 0.2(11-07 主播:海盗贴脸了还在掉星星,不用玛瑙或近战)
		const float FallingShotHit = 0.6f;
		const float FallingSpeedHalf = 1.5f;
		// 打这种怪实测过命中率(ShotLedger.HitRatio:打出去的弹幕伤害里真打中了多少)就用实测的,没测过才用上面的模型。
		// 11-07 机械骷髅王:玛瑙爆破枪打毁灭者颗颗中、打细手臂大半打空,只按"打出去多少"算就永远选它
		// 11-30 蓄力法杖(冰川之牙)不用账本的命中率,按全中算:账本按出手时弹幕的伤害记"打出去多少"(没蓄力的 1 倍),打中时已经 ×4;
		// 蓄力时原版每帧把弹幕寿命拉回 300,"打出去"那头也记不准。实测单只定住的靶子 13 发全中,账本记成 1.5,估值 3.09/帧(实际 1.93)
		static float HitChance(Item it, NPC target = null) =>
			Port145Weapons.ChargeShot(it.type) ? 1f
			: target != null && ShotLedger.HitRatio(it.type, target) is { } measured ? measured
			: !Combat.SupplementOnly(it) ? 1f
			: FallingShotHit / (1f + (target == null ? 0f : target.velocity.Length()) / FallingSpeedHalf);

		// 【武器优先表 + 跟鼠标飞的远距离折扣】(12-04 #39)。第七把肉山克的魔法表里烈焰火鞭排在恶魔之镰前面,
		// 优先表(WeaponPriority.Prefer)不看每帧伤害,45 格外烈焰火鞭实测 166/秒、恶魔之镰 485/秒,照样一直用烈焰火鞭。
		// 现在:表里选中的那把是跟鼠标飞的、这个距离已经打了折(GuidedShot.FarFactor < 1),折完每帧还不如另一把,就按每帧伤害比;
		// 近处不打折,照旧听表的
		// 【蠕虫类 boss 给穿透武器加权】(12-05 #13:毁灭者时克拿着水晶风暴(碎片不穿透)打一长串体节,背包里的魔法飞刀(穿 2)没用上)。
		// 目标是毁灭者/世界吞噬怪/别的蠕虫 boss 的体节时,穿透弹幕一发能连打几节:每帧伤害按"一发打几节"(穿透数,无限穿按 WormPierceCap)乘上去,
		// 而且穿不穿透不一样的两把不走武器优先表(表是按单体伤害排的),直接比乘过的每帧伤害
		const int WormPierceCap = 4;
		static bool _wormTarget;
		public static bool WormSegment(NPC n)
		{
			if (n == null || !n.active) return false;
			if (n.type is NPCID.TheDestroyer or NPCID.TheDestroyerBody or NPCID.TheDestroyerTail
				or NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail) return true;
			return n.realLife >= 0 && n.realLife < Main.maxNPCs && n.realLife != n.whoAmI && Main.npc[n.realLife].active && Main.npc[n.realLife].boss;
		}
		// 一发能打几节:弹幕穿透数(-1 无限 → WormPierceCap);鞭子不算(召唤师的伤害在仆从上)
		public static int WormHits(Item it)
		{
			if (it == null || it.IsAir || it.shoot <= ProjectileID.None || !ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr)) return 1;
			if (ProjectileID.Sets.IsAWhip[it.shoot]) return 1;
			int pen = pr.penetrate < 0 ? WormPierceCap : pr.penetrate;
			return System.Math.Clamp(pen, 1, WormPierceCap);
		}
		static float WormMult(Item it) => _wormTarget ? WormHits(it) : 1f;

		static bool? PreferRanked(Player p, Item cand, float candRate, Item cur, float curRate, float gap)
		{
			// 蠕虫体节:穿透和不穿透的两把直接比乘过穿透数的每帧伤害(见 WormHits)
			if (_wormTarget && cur != null && (WormHits(cand) > 1) != (WormHits(cur) > 1)) return null;
			bool? r = WeaponPriority.Prefer(p, cand, candRate, cur, curRate);
			if (r is not bool won) return null;
			Item w = won ? cand : cur;
			float wr = won ? candRate : curRate, lr = won ? curRate : candRate;
			if (wr < lr && GuidedShot.FarFactor(p, w, gap) < 1f) return candRate > curRate;
			return r;
		}

		// itemTime 只有一个,只让每帧射弹伤害最高的那把用
		static int Shooter(Player p, float gap, bool clear, NPC target, bool wall, bool starRange = true, bool sniperOnly = false, int onlyType = 0)
		{
			int best = -1;
			float bestRate = 0f;
			for (int i = 0; i < 10; i++)
			{
				if (!Fits(p, i) || IsSlash(p.inventory[i]) || Combat.SupplementOnly(p.inventory[i]) != wall || !ShotLands(p, p.inventory[i], gap, clear) || TooFarFor(p, p.inventory[i], target)) continue;   // 星怒的星星只在第二档算(只补伤害)
				if (sniperOnly && !IsSniper(p.inventory[i])) continue;
				if (onlyType > 0 && p.inventory[i].type != onlyType) continue;
				var it = p.inventory[i];
				// 星怒这类天上掉的,补刀位只在 StarfuryCells 格内算(镰刀按自己的实测射程,ShotLands 已经管了)
				if (wall && !starRange && Combat.SkyFaller(it.type)) continue;
				float rate = ShotValue(p, it, gap) * HitChance(it, target) * WormMult(it) / (float)System.Math.Max(CycleFrames(p, it, gap), CombinedHooks.TotalUseTime(it.useTime, p, it));
				if (!(PreferRanked(p, it, rate, best >= 0 ? p.inventory[best] : null, bestRate, gap) ?? rate > bestRate)) continue;   // 武器优先表(11-19)
				bestRate = rate;
				best = i;
			}
			return best;
		}

		// 一下占手多少帧:动画 + 松开重按 + reuseDelay(11-18 主播:"散弹枪一直没用,应该优先用散弹"。发条式突击步枪三连发动画 12 帧,
		// 打完还要等 reuseDelay 14 帧才能再按,以前不算这段,步枪每帧伤害被高估一倍,一直压着霰弹枪)
		static int HandFrames(Player p, Item it) => CombinedHooks.TotalAnimationTime(it.useAnimation, p, it) + PressFrames + System.Math.Max(0, it.reuseDelay);

		// 【一下要占多少帧才能出下一下】(11-18 主播:"鱼的自动战斗只使用回旋镖而不使用永夜刃")。回旋镖原版飞着的时候不让再扔,
		// 真正的出手间隔是"飞出去再飞回来"(AI_003:飞出去最多 30 帧,打中东西就往回收),不是挥手动画那 15 帧。
		// 以前按动画算,烈焰回旋镖每帧 2.71 > 永夜刃 1.77,贴脸也扔回旋镖、扔出去以后手干等。其余武器照旧按动画
		static int CycleFrames(Player p, Item it, float gap)
		{
			int frames = HandFrames(p, it);
			if (it == null || it.shoot <= ProjectileID.None || !ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var proj)
				|| proj.aiStyle != ProjAIStyleID.Boomerang) return frames;
			float perTick = System.MathF.Max(1f, it.shootSpeed * (1 + proj.extraUpdates));
			float outTicks = System.MathF.Min(BoomerangOutTicks, (gap + 16f) / perTick);
			// 能同时扔好几个的(香蕉回旋镖 10、光辉飞盘 5):没扔满就按挥手动画算
			if (BoomerangMax(it.type) > 1 && p.ownedProjectileCounts[it.shoot] < BoomerangMax(it.type) - 1) return frames;
			return System.Math.Max(frames, (int)(2f * outTicks) + BoomerangCatchTicks);
		}
		// 回旋镖飞回到手里、原版放开再扔大约多几帧
		const int BoomerangCatchTicks = 8;
		// 原版同一种回旋镖最多同时飞几个(wiki:香蕉回旋镖 10、光辉飞盘 5,其余 1)
		public static int BoomerangMax(int itemType) => itemType == ItemID.Bananarang ? 10 : itemType == ItemID.LightDisc ? 5 : 1;

		// 斩击剑一下的伤害:实测过(ShotLedger,斩击弹幕一下常打中同一只两次)就用实测的,封顶面板的 2 倍(实测里有一下砍中几只的);
		// 没测过按面板。以前一律按面板,永夜刃面板 1.77/帧,实测约 3.3/帧,被回旋镖比下去
		const float SlashMeasuredCap = 2f;
		static float SlashDamage(Player p, Item it)
		{
			float face = p.GetWeaponDamage(it);
			return ShotLedger.PerUse(it.type) is { } m && m > 0f ? System.MathF.Min(m, face * SlashMeasuredCap) : face;
		}

		// 只在近处用的武器(11-08 主播:"暗影焰妖娃需要设定为怪物8格内再出手,否则用远程武器")。
		// 怪(中心到中心)超过这么多格就不算候选,远处由别的远程武器打
		const float HexDollCells = 8f;
		static bool TooFarFor(Player p, Item it, NPC target)
		{
			if (it == null || target == null) return false;
			// 所有武器的上限:画面外的不打(主播 11-13,见 Combat.InView)
			if (!Combat.InView(p, target)) return true;
			if (it.type == ItemID.ShadowFlameHexDoll) return Vector2.Distance(p.Center, target.Center) / 16f > HexDollCells;
			// 【蜂膝弓】(11-17 主播):人在水里(含微光)不用,目标在水里或微光里也不用(蜜蜂进水就没用了)
			if (it.type == ItemID.BeesKnees && BeeBowBlocked(p, target)) return true;
			// 有蜂膝弓而且这一下用得上时,优先蜂膝弓,不用熔火之怒(11-17 主播)
			if (it.type == ItemID.MoltenFury && BeeBowReady(p, target)) return true;
			// 狙击:没轮到它(见 Pick)就不算候选
			if (IsSniper(it)) return !_sniperOk;
			// 【跟鼠标走的法术】(11-26):鼠标被原版夹在人周围,怪在那块外面导弹飞不到(见 GuidedShot.InControl)
			if (GuidedShot.IsGuided(it) && !GuidedShot.InControl(p, target)) return true;
			// 【鞭子按鞭梢伸满那一刻算】(11-22 主播:不要过远打不到怪还一直空挥)。鞭梢挥到 2/3 才伸到最远,这十几二十帧里怪(和人)
			// 还在动:按两边的相对速度推一下,那时候够不着就不挥。实测史莱姆王只按当前距离判,脉鞭 10 鞭空 5 鞭
			if (it.shoot > ProjectileID.None && ProjectileID.Sets.IsAWhip[it.shoot])
			{
				float t = 2f / 3f * CombinedHooks.TotalAnimationTime(it.useAnimation, p, it);
				var shift = (target.velocity - p.velocity) * t;
				if (GapShifted(p, target, shift) > WhipReachPx(p, it)) return true;
			}
			// 别的射击武器只打 Combat.AttackCells 以内的(和选目标同一把尺子:横格 + 竖格);再远是狙击的事
			if (it.shoot > ProjectileID.None && !IsSlash(it) && Combat.CellsTo(p, target) > Combat.AttackCells) return true;
			return false;
		}

		static bool InLiquid(Vector2 at)
		{
			int x = (int)(at.X / 16f), y = (int)(at.Y / 16f);
			return WorldGen.InWorld(x, y) && Main.tile[x, y].LiquidAmount > 0;
		}
		public static bool BeeBowBlocked(Player p, NPC target) =>
			p.wet || p.shimmerWet || InLiquid(p.Center)
			|| target != null && (target.wet || target.shimmerWet || InLiquid(target.Center));
		// 热键栏里有能用的蜂膝弓,这一下也轮得到它(不在水里、射程/画面够)
		static bool BeeBowReady(Player p, NPC target)
		{
			for (int i = 0; i < 10; i++)
				if (p.inventory[i]?.type == ItemID.BeesKnees && Fits(p, i) && !TooFarFor(p, p.inventory[i], target)) return true;
			return false;
		}

		static bool _sniperOk;
		public static bool IsSniper(Item it) => it != null && !it.IsAir && it.type == ItemID.SniperRifle;
		// 热键栏里有狙击而且打得出去(有子弹)
		public static bool HasSniper(Player p)
		{
			for (int i = 0; i < 10; i++)
				if (IsSniper(p.inventory[i]) && Fits(p, i)) return true;
			return false;
		}

		static float ShotDamage(Player p, Item it) =>
			it.useAmmo > AmmoID.None && p.PickAmmo(it, out _, out _, out int shot, out _, out _, true) ? shot : p.GetWeaponDamage(it);

		// 怪挪了 shift 以后碰撞箱之间隔多远
		static float GapShifted(Player p, NPC n, Vector2 shift)
		{
			var c = n.Center + shift;
			float dx = System.MathF.Max(0f, System.MathF.Abs(p.Center.X - c.X) - (p.width + n.width) / 2f);
			float dy = System.MathF.Max(0f, System.MathF.Abs(p.Center.Y - c.Y) - (p.height + n.height) / 2f);
			return new Vector2(dx, dy).Length();
		}

		// 碰撞箱之间隔多远
		public static float Gap(Player p, NPC n)
		{
			float dx = System.MathF.Max(0f, System.MathF.Abs(p.Center.X - n.Center.X) - (p.width + n.width) / 2f);
			float dy = System.MathF.Max(0f, System.MathF.Abs(p.Center.Y - n.Center.Y) - (p.height + n.height) / 2f);
			return new Vector2(dx, dy).Length();
		}

		// 按弹幕数据估射程(像素,碰撞箱间距)。回旋镖(aiStyle 3)原版飞出去 30 帧就往回收;寿命短的弹幕(剑气、挥砍附带的)
		// 按"速度 × 寿命"。都按每帧多次更新(extraUpdates)放大。其余(子弹、箭)不估,返回 null
		const int BoomerangOutTicks = 30, ShortLivedTicks = 120;
		const float ChainDefaultCells = 20f;
		static bool Returning(Projectile proj) => proj != null && proj.aiStyle is 3 or 13 or 15;
		static float? EstimatedRangePx(Item it, Projectile proj)
		{
			if (it == null || proj == null) return null;
			if (Port145Weapons.RangePx(it.type) is float fixedR) return fixedR;   // 11-22 Port145(电弧涌动的弹幕只活 1 帧,按寿命估成 0.4 格)
			// 射速 0 的短命弹幕(1.4.4 魔光剑 974:aiStyle 188、寿命 30 帧、不撞墙,在人前方约 46+36px 处出一道斩击):
			// 只比刀长一点,按刀长 + 3 格
			if (it.shootSpeed <= 0f) return proj.timeLeft > 0 && proj.timeLeft <= ShortLivedTicks ? Combat.SwingReachPx(it) + 48f : null;
			float perTick = it.shootSpeed * (1 + proj.extraUpdates);
			if (proj.aiStyle == ProjAIStyleID.Boomerang) return perTick * BoomerangOutTicks * 0.9f;
			// 链式(13:致胜炮、鱼叉这类)、链球(15):飞出去一段就收回,没量过先按 ChainDefaultCells 格算(ShotLedger 会量出真数)
			if (proj.aiStyle is 13 or 15) return ChainDefaultCells * 16f;
			// 11-18:镰刀类(18:冰雪镰刀、死神镰刀)飞一段就停,没量过按穿墙镰刀的默认射程(主播:"冰雪镰刀沿用死亡镰刀")
			if (proj.aiStyle == 18) return Combat.DefaultPierceCells * 16f;
			// 握在手里持续出的近战(75):日耀喷发剑甩出去约 16 格,星光这类刺击约 8 格。远程的(幻影弓、星璇机枪、最后的棱镜)不估
			if (proj.aiStyle == 75 && it.useAmmo <= 0 && it.mana <= 0) return (it.shoot == ProjectileID.SolarWhipSword ? 16f : 8f) * 16f;
			if (proj.timeLeft > 0 && proj.timeLeft <= ShortLivedTicks) return perTick * proj.timeLeft * 0.8f;
			return null;
		}

		static bool ShotLands(Player p, Item it, float gap, bool clear)
		{
			if (it.shoot <= ProjectileID.None || !(clear || Combat.ThroughWall(it))) return false;
			// 悠悠球:绳子够得着(留 1 格余量),弹道要通(悠悠球碰墙)
			if (IsYoyo(it)) return gap + 8f <= YoyoRangePx(p, it) - 16f;
			if (!ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var proj)) return true;
			// 召唤武器出来的是随从,挥一下不算打到人
			if (proj.minion || proj.sentry) return false;
			// 实测射程(只量穿墙弹幕,见 ShotLedger.RangePx):够不着就不算打得到,远处交给枪。
			// 11-08 直播死神镰刀被选去打 20~45 格外的怪,一直空挥(主播:"打很远的地方的人不会用远程武器")
			// 还没量出来的穿墙弹幕(镰刀这类)先按 DefaultPierceCells 算,别第一下就去打 27 格外的
			// 实测射程减 2 格才算打得到(Combat.PierceReachPx;11-08 晚主播:镰刀还会打超出范围的人)
			// 持续开火的(星旋机枪)射出的是拿在手里的枪弹幕,账本量到的"射程"是枪离人多远(22.7 格),不是子弹能飞多远,不用它(11-11)
			float? range = Combat.ThroughWall(it) && !Combat.SkyFaller(it.type) ? Combat.PierceReachPx(it.type)
				: !Channel(it) && !ProjectileID.Sets.IsAWhip[it.shoot] && ShotLedger.RangePx(it.type) is { } mr ? mr - Combat.RangeMarginCells * 16f : null;   // 11-22:账本给鞭子量出 12.9 格的"射程",长鞭 15 格外一下都不挥;鞭子只按 WhipReachPx
			// 【没实测过的按弹幕数据估射程】(11-14 主播:"回旋镖会打范围外的敌人、近战武器在范围外攻击")。肥鱼 11-13 冰雪回旋镖出手
			// 2632 次,距离中位 21 格、最远 59 格(实际射程约 20 格);魔光剑(1.4.4 挥砍带一道短程不撞墙的弹幕,被当穿墙武器、
			// 按默认穿墙射程算)打 9 格外看不见的怪。实测过的照旧用实测,没测过的取"估计"和原来的较小值
			if ((ShotLedger.RangePx(it.type) == null || Channel(it)) && EstimatedRangePx(it, proj) is { } est)
				range = range is { } r0 ? System.MathF.Min(r0, est) : est;
			// 【会收回来的,实测射程只当下限】(11-18 实测:香蕉回旋镖打中怪就提前往回飞,"飞最远那一下"量成 13 格,估算 27 格,13 格外就不扔了)。
			// 回旋镖 3、链式 13、链球 15:取实测和估算里大的那个
			if (Returning(proj) && ShotLedger.RangePx(it.type) is { } mrr && EstimatedRangePx(it, proj) is { } est2) range = System.MathF.Max(mrr, est2);
			// 12-04 #39 实测根因:恶魔之镰 12-01 起不算穿墙(Combat.ScytheThroughWall=false),射程不再走 PierceReachPx 里的 AcceleratingReachPx(40 格),
			// 落到上面「镰刀类 aiStyle 18 按 DefaultPierceCells 12 格」和账本(量的是打中的怪离多远,偏短)。单机副本只剩烈焰火鞭+恶魔之镰,
			// 40 格的怪一直用烈焰火鞭——恶魔之镰根本进不了候选。直播第七把它一下没用也是这个。越飞越快的镰刀按 AcceleratingCells 算
			// 账本量到更远的(打肉山 45~50 格打中过)说明真能飞那么远,取大的,别把肉山锁恶魔之镰(WofFight.RoleStage)卡在 40 格
			if (Combat.AcceleratingReachPx(it.type) is float acc) range = System.MathF.Max(acc, ShotLedger.RangePx(it.type) ?? 0f);
			if (range is { } r && gap + 8f > r) return false;
			// 回旋镖飞着的时候原版不让再扔,手会干等
			if (proj.aiStyle == ProjAIStyleID.Boomerang && p.ownedProjectileCounts[it.shoot] >= BoomerangMax(it.type)) return false;
			if (proj.aiStyle == ProjAIStyleID.ShortSword) return gap <= ShortSwordReachPx;
			if (proj.aiStyle == ProjAIStyleID.Spear) return gap <= SpearReachPx;
			return !ProjectileID.Sets.IsAWhip[it.shoot] || gap <= WhipReachPx(p, it);
		}
	}
}
