using System.Collections.Generic;
using Terraria;

namespace AiTerra
{
	// 【实测每用一下打出去多少伤害】(11-07 主播:该用玛瑙爆破枪、近战的时候用了星怒)。
	// WeaponRotation 原来按"一颗子弹"算射击武器的伤害(PickAmmo 的 damage)。散弹类一枪好几颗:
	// 玛瑙爆破枪一枪 4~5 颗弹丸外加一发爆破弹,被低估好几倍,掉星星的星怒(六成命中)反而显得更划算。
	// 原版没有"一枪几颗"的字段(写在各武器自己的 Shoot 里),所以直接量:
	//   动画开头(itemAnimation 0→正)记下手上这把,这一下动画期间新出现的、自己的、有伤害的弹幕,伤害加起来,
	//   就是这一下实际打出去的伤害(算防御之前)。按武器类型滑动平均,两次以上才用。
	// PostUpdate 调(原版 ItemCheck 已经跑完,新弹幕已经生成)。只记,不改任何控制
	public static class ShotLedger
	{
		const int Window = 70;          // 一下最多看多少帧(动画再长也截住)
		const int MaxSamples = 10;      // 滑动平均的窗口
		static readonly Dictionary<int, (float Mean, int N)> _byType = new();
		static readonly int[] _ident = new int[Main.maxProjectiles];
		// 【identity 不够认人】单机里 identity 就是格子号:一发没了、这一格马上放进别的弹幕,identity 不变,
		// 以前就把镰刀的起点接到巨兽鲨子弹身上量,实测射程量成 828px(正常 218),远处的怪全算打得到
		// (11-08 晚主播:"镰刀不停在尝试射远处的敌人""移动怪到了外面还会继续打")。
		// 再看种类变没变、剩余寿命有没有一下子变长(同一发只会减少),任一变了就当换了一发
		static readonly int[] _ptype = new int[Main.maxProjectiles];
		static readonly int[] _ptime = new int[Main.maxProjectiles];
		const int RefillSlack = 30;
		static bool _ready;
		static int _useType = -1, _useLeft;
		// 上一下挥的是哪把(动画开始那一帧记)。WeaponRotation 镰刀插队要轮着来
		public static int LastUseType = -1;
		static float _useSum;
		static bool _animLast;

		// 实测的这把每用一下打出去的伤害;测得不够两次返回 null
		public static float? PerUse(int type) => _byType.TryGetValue(type, out var v) && v.N >= 2 ? v.Mean : null;

		// ── 按目标实测命中率(11-07 机械骷髅王) ──
		// 上面那份只量"打出去多少",不管打没打中。玛瑙爆破枪打毁灭者(长长一条)几乎颗颗中,量出来 ~298;
		// 打骷髅王的细手臂大半弹丸打空,还按 298 算,于是一直选它,秒伤只有 240。
		// 这里按"武器 × 怪的种类"记:打出去的弹幕伤害(Spawned)和真打中的伤害(防御前,Landed,穿透打中几节就算几节),
		// 命中率 = Landed / Spawned。WeaponRotation 选武器时乘上它。打出去的不够 MinSpawnedUses 下就不用(当 1)
		const int MinSpawnedUses = 3;
		const int DecayUses = 40;
		static readonly Dictionary<(int item, int npc), (float spawned, float landed, int uses)> _hit = new();
		static readonly int[] _projItem = new int[Main.maxProjectiles];
		static readonly int[] _projIdent = new int[Main.maxProjectiles];
		static readonly int[] _projKey = new int[Main.maxProjectiles];
		static int _useKey = -1;

		// ── 实测射程(11-08 直播:死神镰刀被选去打 20~45 格外的怪,镰刀飞一段就没了,一直空挥) ──
		// WeaponRotation 以前当所有射击武器多远都打得到。这里只量【穿墙】的弹幕(tileCollide=false):
		// 它们不会撞墙早停,消失时飞了多远就是它能打多远。撞墙的(子弹、箭)不量,不然在洞里打几枪就把射程量短了。
		// 记最近 RangeSamples 发里最远的那一发(打中怪提前消失的那几发自然被比下去)
		const int RangeSamples = 12;
		static readonly Dictionary<int, List<float>> _range = new();
		static readonly int[] _rangeItem = new int[Main.maxProjectiles];
		static readonly Microsoft.Xna.Framework.Vector2[] _rangeStart = new Microsoft.Xna.Framework.Vector2[Main.maxProjectiles];
		static readonly float[] _rangeMax = new float[Main.maxProjectiles];

		// 这把武器的弹幕实测能飞多远(像素,从出手点算);量得不够两发,或者不是穿墙弹幕,返回 null
		public static float? RangePx(int itemType)
		{
			if (!_range.TryGetValue(itemType, out var l) || l.Count < 2) return null;
			float m = 0f;
			foreach (float d in l) if (d > m) m = d;
			return m;
		}

		static bool OwnShot(int itemType, int projType)
		{
			if (projType == Terraria.ID.ProjectileID.TitaniumStormShard) return false;
			if (!Terraria.ID.ContentSamples.ItemsByType.TryGetValue(itemType, out var it)) return true;
			return it.useAmmo > 0 || it.shoot <= 0 || it.shoot == projType;
		}

		static bool UsesAmmo(int itemType) =>
			Terraria.ID.ContentSamples.ItemsByType.TryGetValue(itemType, out var it) && it.useAmmo > 0;

		static void RecordRange(int item, float d)
		{
			if (UsesAmmo(item)) return;
			if (item <= 0 || d < 16f) return;
			if (!_range.TryGetValue(item, out var l)) _range[item] = l = new List<float>();
			l.Add(d);
			if (l.Count > RangeSamples) l.RemoveAt(0);
		}

		// 蠕虫各节算一种(毁灭者头身尾都算头);别的按自己的种类 —— 骷髅王的细手臂和大头命中率差很多,不能合并
		public static int Key(NPC n) => n == null ? -1 : n.aiStyle == 6 || n.aiStyle == 37 ? BossBook.Canonical(n.type) : n.type;

		public static float? HitRatio(int itemType, NPC target)
		{
			if (target == null || !_hit.TryGetValue((itemType, Key(target)), out var v) || v.uses < MinSpawnedUses || v.spawned <= 0f) return null;
			return System.Math.Clamp(v.landed / v.spawned, 0.05f, 3f);
		}

		// 自己的弹幕打中怪(StateSnapshotPlayer.OnHitNPCWithProj 调)
		public static void Landed(Projectile proj, NPC target, NPC.HitInfo hit)
		{
			if (proj == null || target == null) return;
			int i = proj.whoAmI;
			if (i < 0 || i >= Main.maxProjectiles || _projIdent[i] != proj.identity || _projItem[i] < 0 || _projKey[i] < 0) return;
			// 算到"打出去时瞄的那种怪"头上:瞄骷髅王手臂却打中了头,对"打手臂"来说也算打出了伤害
			var k = (_projItem[i], _projKey[i]);
			_hit.TryGetValue(k, out var v);
			_hit[k] = (v.spawned, v.landed + hit.SourceDamage, v.uses);
		}

		public static string DumpHits()
		{
			var sb = new System.Text.StringBuilder();
			// 只列 boss 和 boss 部位(小怪一大串,同名的僵尸变种还各占一条)
			foreach (var ((item, npc), v) in _hit)
				if (v.uses > 0 && (Combat.BossPart(npc) || Terraria.ID.ContentSamples.NpcsByNetId.TryGetValue(npc, out var sn) && sn.boss)) sb.Append(Terraria.Lang.GetItemNameValue(item)).Append('→').Append(Terraria.Lang.GetNPCNameValue(npc))
				  .Append(' ').Append(v.spawned > 0 ? (v.landed / v.spawned).ToString("0.00") : "-").Append('×').Append(v.uses).Append(' ');
			return sb.ToString().TrimEnd();
		}

		// 用过至少一次(哪怕没打出弹幕)
		public static bool Tried(int type) => _byType.ContainsKey(type);

		// 日志/调试:每把的实测
		public static string Dump()
		{
			var sb = new System.Text.StringBuilder();
			foreach (var (type, v) in _byType)
				sb.Append(Terraria.Lang.GetItemNameValue(type)).Append(' ').Append(v.Mean.ToString("0")).Append('×').Append(v.N).Append(' ');
			foreach (var (type, l) in _range)
				if (RangePx(type) is { } r) sb.Append(Terraria.Lang.GetItemNameValue(type)).Append(" 射程").Append((r / 16f).ToString("0.0")).Append("格×").Append(l.Count).Append(' ');
			return sb.ToString().TrimEnd();
		}

		public static void Observe(Player p)
		{
			if (p == null || !p.active) return;
			// 第一次调用先把现有弹幕记成"见过",不然开局场上的弹幕全算进第一下
			if (!_ready)
			{
				for (int i = 0; i < Main.maxProjectiles; i++)
				{
					var p0 = Main.projectile[i];
					_ident[i] = p0.active ? p0.identity : -1;
					_ptype[i] = p0.active ? p0.type : -1;
					_ptime[i] = p0.active ? p0.timeLeft : 0;
				}
				_ready = true;
			}

			bool anim = p.itemAnimation > 0;
			if (anim && !_animLast)
			{
				Commit();
				var held = p.HeldItem;
				if (held != null && !held.IsAir && held.damage > 0 && held.pick == 0 && held.axe == 0 && held.hammer == 0) LastUseType = held.type;
				// 只量会射东西的武器;工具、方块、药水不记
				if (held != null && !held.IsAir && held.damage > 0 && held.shoot > Terraria.ID.ProjectileID.None
					&& held.pick == 0 && held.axe == 0 && held.hammer == 0)
				{
					_useType = held.type;
					_useSum = 0f;
					_useLeft = System.Math.Min(Window, p.itemAnimation + 2);
					// 这一下打的是谁(战斗当前目标),打出去的伤害记到"这把 × 这种怪"
					// 打 boss 走 BossFire,不设 Combat.Target(11-07 第三场骷髅王:一下没记上)
					int t = BossFire.Target >= 0 ? BossFire.Target : Combat.Target;
					_useKey = t >= 0 && t < Main.maxNPCs && Main.npc[t].active ? Key(Main.npc[t]) : -1;
				}
			}
			_animLast = anim;

			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				int id = pr.active ? pr.identity : -1;
				bool same = id == _ident[i] && (!pr.active || pr.type == _ptype[i] && pr.timeLeft <= _ptime[i] + RefillSlack);
				if (pr.active) _ptime[i] = pr.timeLeft;
				if (same)
				{
					if (_rangeItem[i] > 0 && pr.active)
						_rangeMax[i] = System.MathF.Max(_rangeMax[i], Microsoft.Xna.Framework.Vector2.Distance(pr.Center, _rangeStart[i]));
					continue;
				}
				// 这一格换了弹幕(原来那颗没了):量到的射程记下来
				if (_rangeItem[i] > 0) { RecordRange(_rangeItem[i], _rangeMax[i]); _rangeItem[i] = 0; }
				_ident[i] = id;
				_ptype[i] = pr.active ? pr.type : -1;
				if (_useType < 0 || !pr.active || pr.owner != p.whoAmI || !pr.friendly || pr.hostile
					|| pr.minion || pr.sentry || pr.damage <= 0) { if (id >= 0) { _projItem[i] = -1; _projKey[i] = -1; _projIdent[i] = id; } continue; }
				// 【只认这把武器自己的弹幕】(11-09:钛金套的碎片 TitaniumStormShard 打中怪时冒出来、绕着人转、不撞墙,
				// 出现时手上正挥镰刀就记成镰刀的,跟着人飞到几十格外,镰刀实测射程又被撑大,打完宝箱怪对着远处史莱姆空挥)。
				// 不用弹药的武器只认它 shoot 的那种;用弹药的(枪弓)子弹种类看弹药,照旧认,只排除钛金碎片
				if (!OwnShot(_useType, pr.type)) { _projItem[i] = -1; _projKey[i] = -1; _projIdent[i] = id; continue; }
				_useSum += pr.damage;
				// 记下这颗弹幕是哪把打的,打中时算到它头上
				_projItem[i] = _useType; _projKey[i] = _useKey; _projIdent[i] = id;
				// 【用弹药的(枪弓)不量射程】(11-18 联机第四天:克的发条式突击步枪 + 水晶子弹,子弹打中冒出的水晶碎片不撞墙,
				// 被当成"枪的穿墙弹幕"量出射程 15.9 格,16 格外的怪一律"哪把都打不到",大半晚上不开枪;霰弹枪量成 12.7 格)。
				// 子弹、箭本身撞墙,本来就不量;不撞墙的只会是碎片、分裂弹这种二次弹幕,不代表枪能打多远
				// 11-18:会收回来的(回旋镖 3、链式 13 如致胜炮、链球 15)、飞一段就停的镰刀(18:冰雪镰刀)、剑气(191:泰拉刃)撞墙也量 —— 飞出去最远那一下就是它够得着的距离(鱼的致胜炮没量过,
				// 被当成 41 格射程,39 格外一直空打)
				if ((!pr.tileCollide || pr.aiStyle is 3 or 13 or 15 or 18 or 191) && !UsesAmmo(_useType)) { _rangeItem[i] = _useType; _rangeStart[i] = pr.Center; _rangeMax[i] = 0f; }
				if (_useKey >= 0)
				{
					var k = (_useType, _useKey);
					_hit.TryGetValue(k, out var hv);
					_hit[k] = (hv.spawned + pr.damage, hv.landed, hv.uses);
				}
			}

			if (_useType >= 0 && --_useLeft <= 0) Commit();
		}

		static void Commit()
		{
			if (_useType < 0) return;
			_byType.TryGetValue(_useType, out var v);
			int n = System.Math.Min(v.N + 1, MaxSamples);
			float mean = v.N == 0 ? _useSum : v.Mean + (_useSum - v.Mean) / n;
			_byType[_useType] = (mean, v.N + 1);
			if (_useKey >= 0 && _useSum > 0f)
			{
				var k = (_useType, _useKey);
				_hit.TryGetValue(k, out var hv);
				// 老数据慢慢淡掉:攒到 DecayUses 下就整体减半,换了打法、换了站位能重新量出来
				if (hv.uses + 1 >= DecayUses) _hit[k] = (hv.spawned * 0.5f, hv.landed * 0.5f, (hv.uses + 1) / 2);
				else _hit[k] = (hv.spawned, hv.landed, hv.uses + 1);
			}
			_useType = -1;
		}
	}
}
