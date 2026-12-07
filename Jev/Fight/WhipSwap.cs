using System;
using System.Collections.Generic;
using System.Reflection;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【切鞭】(11-22 主播:"1.4.5.8 以后标记栏成为了 1-4 个根据饰品,战斗模块我希望能适配切鞭。在不使用游戏内自动切鞭的情况下,
	// 用模块自动切鞭拿到最高收益")。
	// Port145 的 1.4.5 规则(Content/Summoner/System):标记记在玩家身上(TagEffectStack),默认 1 栏;银护腕 +1 栏且时长 ×3、
	// 莫比乌斯带 +1、邪恶臂环 +1(组合饰品各带其一),上限 5。栏满时抽一把新鞭子,最久没用的那种标记整个失效。
	// 召唤物打中被标记的怪:所有生效中的标记伤害【相加】(AddedBaseDamage += TagDamage),再乘弹幕的标记倍率。
	// 所以栏位 N 时轮着抽 N 把不同的鞭子,每只召唤物每下多吃 N 份标记伤害。
	// 做法(11-26 重写,见 Plan):只在 WeaponRotation 已经挑了鞭子、身上有召唤物时插手。收益全折成每秒伤害:
	//   鞭子自己(面板/挥一下的帧数)、标记(每下多加 × 召唤物实测每秒命中)、触发(鞭炮 4.5 份一下、迪朗达尔 +30,只有抽它时才有)。
	//   栏 1:抽别的会挤掉标记 → 只挑总收益最高的一把一直抽(以前 1 栏时鞭炮/迪朗达尔按够不够得着来回换,标记一直被挤掉);
	//   栏 N:想要的 = 标记+触发最高的 N 把,快到期/没挂的先补,都在就抽"自己+触发"最高的。
	// 走位按"接下来要抽的那把"的射程站(Want → EngageBand),切到短鞭就更贴
	// /combat_tune {"whip_swap":0|1|2}:0 关(只用 WeaponRotation 挑的那把)、1 轮流抽快捷栏里所有鞭子(对照用)、2 按上面规则(默认)
	public static class WhipSwap
	{
		public static int Mode = 2;   // 11-22 实测栏 2/3/4 比单鞭 +26%/+41%/+57%;11-26 主播要切鞭,默认开(栏 1 时只挑一把一直抽,见 Plan);/combat_tune {"whip_swap":0} 关
		public static int RefreshMarginTicks = 30;
		public static string Last = "";

		// ───── 读 Port145 的标记状态(反射,没装 Port145 时全是 0) ─────
		static bool _ready, _ok;
		static Type _playerType;
		static FieldInfo _fMax, _fStack, _fTagDamage, _fCrit, _fDur;
		static PropertyInfo _pCount, _pStateType;
		static MethodInfo _mGetState, _mTimeLeft, _mGet;
		static ModPlayer _cachedMp; static Player _cachedFor;

		static void Ready()
		{
			if (_ready) return;
			_ready = true;
			try
			{
				if (!ModLoader.TryGetMod("Port145", out var m)) return;
				var asm = m.Code;
				_playerType = asm.GetType("Port145.Summoner.SummonTagPlayer");
				var stackT = asm.GetType("Port145.Summoner.TagEffectStack");
				var stateT = asm.GetType("Port145.Summoner.TagEffectState");
				var tagsT = asm.GetType("Port145.Summoner.SummonTags");
				var whipT = asm.GetType("Port145.Summoner.WhipTagEffect");
				var uniqT = asm.GetType("Port145.Summoner.UniqueTagEffect");
				if (_playerType == null || stackT == null || stateT == null || tagsT == null) return;
				_fMax = _playerType.GetField("maxTagEffects");
				_fStack = _playerType.GetField("Stack");
				_pCount = stackT.GetProperty("ActiveEffectCount");
				_mGetState = stackT.GetMethod("GetState");
				_pStateType = stateT.GetProperty("Type");
				_mTimeLeft = stateT.GetMethod("TagTimeLeft");
				_mGet = tagsT.GetMethod("Get");
				_fTagDamage = whipT?.GetField("TagDamage");
				_fCrit = whipT?.GetField("CritChance");
				_fDur = uniqT?.GetField("TagDuration");
				_ok = _fMax != null && _fStack != null && _pCount != null && _mGetState != null && _pStateType != null && _mTimeLeft != null && _mGet != null;
				if (!_ok) DiagLog.Write("[whipswap] Port145 标记接口对不上,切鞭关闭");
			}
			catch (Exception e) { _ok = false; DiagLog.Write("[whipswap] 读 Port145 标记接口失败: " + e.Message); }
		}

		static ModPlayer TagPlayer(Player p)
		{
			if (_cachedFor == p && _cachedMp != null) return _cachedMp;
			foreach (var mp in p.ModPlayers) if (mp.GetType() == _playerType) { _cachedMp = mp; _cachedFor = p; return mp; }
			return null;
		}

		// 标记栏数(没装 Port145 = 1)
		public static int Slots(Player p)
		{
			Ready();
			if (!_ok || p == null) return 1;
			try { return TagPlayer(p) is { } mp ? Math.Max(1, (int)_fMax.GetValue(mp)) : 1; } catch { return 1; }
		}

		// 这把鞭子的标记在这只怪身上还剩几帧(栏里没有它 = 0)
		public static int TagLeft(Player p, int whipType, int npc)
		{
			Ready();
			if (!_ok || p == null || npc < 0) return 0;
			try
			{
				var stack = TagPlayer(p) is { } mp ? _fStack.GetValue(mp) : null;
				if (stack == null) return 0;
				int n = (int)_pCount.GetValue(stack);
				for (int i = 0; i < n; i++)
				{
					var st = _mGetState.Invoke(stack, new object[] { i });
					if (st != null && (int)_pStateType.GetValue(st) == whipType) return (int)_mTimeLeft.Invoke(st, new object[] { npc });
				}
			}
			catch { }
			return 0;
		}

		// ───── 召唤物打中了多少(近 5 秒,HitStats.OnHitByProjectile 调) ─────
		// 标记/触发的收益都按"召唤物每秒打几下、每下多少"折成每秒伤害,和鞭子自己的每秒伤害放一起比
		const int MinionWindow = 300;
		static readonly Queue<(ulong Tick, int Dmg)> _mhits = new();
		public static void OnMinionHit(Projectile pr, int dmg)
		{
			if (pr == null) return;
			if (ProjectileID.Sets.IsAWhip[pr.type]) { OnWhipHit(pr, dmg); return; }
			if (!(pr.minion || pr.sentry || ProjectileID.Sets.MinionShot[pr.type] || ProjectileID.Sets.SentryShot[pr.type])) return;
			_mhits.Enqueue((Main.GameUpdateCount, dmg));
			while (_mhits.Count > 400) _mhits.Dequeue();
		}

		// 每秒命中次数、每下平均伤害。实测不够(5 秒内不到 4 下)就按身上的召唤物估:每只每秒 1.5 下、伤害取弹幕面板
		public static (float Rate, float Avg) MinionStats(Player p)
		{
			ulong now = Main.GameUpdateCount;
			while (_mhits.Count > 0 && now - _mhits.Peek().Tick > MinionWindow) _mhits.Dequeue();
			if (_mhits.Count >= 4)
			{
				long sum = 0; foreach (var h in _mhits) sum += h.Dmg;
				float span = Math.Max(60f, Math.Min(MinionWindow, now - _mhits.Peek().Tick + 30f));
				return (_mhits.Count * 60f / span, sum / (float)_mhits.Count);
			}
			int n = 0; long dmg = 0;
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				if (!pr.active || pr.owner != p.whoAmI || !(pr.minion || pr.sentry) || pr.damage <= 0) continue;
				n++; dmg += pr.damage;
			}
			return n > 0 ? (n * 1.5f, dmg / (float)n) : (0f, 0f);
		}

		static readonly Dictionary<int, (float Tag, float Crit, string Kind)> _tag = new();
		// 这把鞭子的标记:标记伤害、标记暴击、特效种类(反射读 Port145 的 SummonTags,没装 Port145 全是 0)
		static (float Tag, float Crit, string Kind) TagOf(int whipType)
		{
			if (_tag.TryGetValue(whipType, out var v)) return v;
			Ready();
			v = (0f, 0f, "");
			try
			{
				var eff = _ok ? _mGet.Invoke(null, new object[] { whipType }) : null;
				if (eff != null)
				{
					float tag = _fTagDamage != null && _fTagDamage.DeclaringType.IsInstanceOfType(eff) ? (int)_fTagDamage.GetValue(eff) : 0f;
					float crit = _fCrit != null && _fCrit.DeclaringType.IsInstanceOfType(eff) ? (int)_fCrit.GetValue(eff) : 0f;
					v = (tag, crit, eff.GetType().Name);
				}
			}
			catch { }
			return _tag[whipType] = v;
		}

		// 标记挂着时召唤物每下多吃多少(标记伤害 + 暴击率 × 平均一下;暗黑收割每下另劈一道 ≈ 再一份标记;
		// 星坠/花鞭/电鳗/星座/私有物的特效按每下 +4 粗估)
		static float TagPerHit(int whipType, float avg)
		{
			var (tag, crit, kind) = TagOf(whipType);
			float v = tag + crit / 100f * avg;
			if (kind.Contains("DarkHarvest")) v += tag;
			if (kind.Contains("Starcrash") || kind.Contains("Flower") || kind.Contains("Electric") || kind.Contains("Possession") || kind.Contains("Constellation") || kind.Contains("Kaleidoscope")) v += 4f;
			return v;
		}

		// 抽一下给的"触发"(11-25 Port145 跟 1.4.6):鞭炮每挥一下,下一只打中的召唤物伤害 ×2.75(多 1.75 份)并炸一次 2.75 倍 ——
		// 但爆炸弹幕对被触发的那只设了 localNPCImmunity = -1,只炸旁边别的怪,打单体不算(11-26 实测:按 4.5 份算会只抽鞭炮,总秒伤 445 < 迪朗达尔 606);
		// 迪朗达尔每抽中一下,下一下召唤物 +30。只有抽这把的时候才有
		static float ProcPerSwing(int whipType, float avg)
		{
			string kind = TagOf(whipType).Kind;
			if (kind.Contains("Firecracker")) return 1.75f * avg;
			if (kind.Contains("SwordWhip")) return 30f;
			return 0f;
		}

		// 旧接口(/debug 和日志用):标记价值 ≈ 召唤物每下多加的伤害
		public static float Value(int whipType) => TagPerHit(whipType, 30f) + ProcPerSwing(whipType, 30f) / 3f;

		static int SwingFrames(Player p, Item it) => Math.Max(1, CombinedHooks.TotalAnimationTime(it.useAnimation, p, it) + 1);
		// 鞭子自己每秒打多少(打一只):面板伤害 / 一下的帧数
		// 【鞭子自己每下打多少:实测】(11-26:按面板算鞭炮被高估,实测单抽鞭炮每秒 88、迪朗达尔 167)。
		// 每一鞭(一个鞭子弹幕)打中目标的伤害累计,按鞭子弹幕种类记"平均每鞭多少";打过 3 鞭以上就用它
		static readonly Dictionary<int, (double Sum, int Swings)> _whipDmg = new();
		static int _lastWhipIdent = -1;
		static void OnWhipHit(Projectile pr, int dmg)
		{
			_whipDmg.TryGetValue(pr.type, out var v);
			bool newSwing = pr.identity != _lastWhipIdent;
			_lastWhipIdent = pr.identity;
			_whipDmg[pr.type] = (v.Sum + dmg, v.Swings + (newSwing ? 1 : 0));
		}
		static float OwnPerSec(Player p, Item it)
		{
			if (_whipDmg.TryGetValue(it.shoot, out var v) && v.Swings >= 3)
				return (float)(v.Sum / v.Swings) * 60f / SwingFrames(p, it);
			return p.GetWeaponDamage(it) * 60f / SwingFrames(p, it);
		}

		struct WhipPlan { public int Slot; public float TagSec, ProcSec, Own; public int Left, Frames; }

		static int _rr;
		static int _lastPickType;
		static ulong _lastLog;

		// 【要抽哪把】reach(i) = 第 i 格这一下打得到(null = 不管够不够得着,给 EngageBand 算"接下来要站进哪把的射程")。
		//   栏位 1(没戴银护腕/莫比乌斯带/邪恶臂环):抽别的就挤掉现在的标记,所以只挑一把一直抽 = 自己每秒伤害 + 标记每秒 + 触发每秒 最高的;
		//   栏位 N≥2:想要的 = 标记每秒 + 触发每秒最高的 N 把;其中有快到期/没挂上的先补(剩得最少的那把),
		//   都挂着就抽想要的里面"自己 + 触发"最高的(鞭炮的触发只有抽它才有,所以平时抽鞭炮、迪朗达尔快掉了补一下)。
		// 身上没有召唤物/哨兵:标记没用,返回 -1(交回 WeaponRotation 按优先表挑)
		static int Plan(Player p, NPC target, Func<int, bool> reach, out string why)
		{
			why = "";
			if (p == null || target == null) return -1;
			var (rate, avg) = MinionStats(p);
			if (rate <= 0f) { why = "没召唤物"; return -1; }
			var ws = new List<WhipPlan>();
			var seen = new HashSet<int>();
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (!WeaponRotation.IsWhip(it) || !Combat.Usable(p, i) || !seen.Add(it.type)) continue;
				int frames = SwingFrames(p, it);
				ws.Add(new WhipPlan
				{
					Slot = i, Frames = frames,
					TagSec = TagPerHit(it.type, avg) * rate,
					ProcSec = ProcPerSwing(it.type, avg) * Math.Min(60f / frames, rate),
					Own = OwnPerSec(p, it),
					Left = TagLeft(p, it.type, target.whoAmI),
				});
			}
			if (ws.Count == 0) return -1;
			int slots = Slots(p);
			int pick = -1;
			if (slots <= 1 || ws.Count == 1)
			{
				float best = float.MinValue;
				foreach (var w in ws)
				{
					if (reach != null && !reach(w.Slot)) continue;
					float v = w.Own + w.TagSec + w.ProcSec;
					if (v > best) { best = v; pick = w.Slot; }
				}
				if (pick >= 0) why = $"栏1 只抽 {p.inventory[pick].Name}(自己+标记+触发 {best:0}/秒,召唤物 {rate:0.0}下/秒×{avg:0})";
				return pick;
			}
			ws.Sort((a, b) => (b.TagSec + b.ProcSec).CompareTo(a.TagSec + a.ProcSec));
			if (ws.Count > slots) ws.RemoveRange(slots, ws.Count - slots);
			int refresh = -1, refreshLeft = int.MaxValue, keep = -1;
			float keepV = float.MinValue;
			foreach (var w in ws)
			{
				if (reach != null && !reach(w.Slot)) continue;
				if (w.Left < w.Frames + RefreshMarginTicks && w.Left < refreshLeft) { refresh = w.Slot; refreshLeft = w.Left; }
				float v = w.Own + w.ProcSec;
				if (v > keepV) { keepV = v; keep = w.Slot; }
			}
			pick = refresh >= 0 ? refresh : keep;
			if (pick >= 0)
				why = refresh >= 0 ? $"补标记 {p.inventory[pick].Name}(剩{refreshLeft}帧,栏{slots})" : $"标记都在,抽 {p.inventory[pick].Name}(自己+触发 {keepV:0}/秒,栏{slots})";
			return pick;
		}

		// EngageBand 用:接下来想抽的那把(不管现在够不够得着),没有 = -1
		public static int Want(Player p, NPC target)
		{
			if (Mode != 2 || target == null) return -1;
			return Plan(p, target, null, out _);
		}

		// WeaponRotation 已经挑了鞭子 picked(热键栏格)。reach(i) = 第 i 格这一下打得到。返回要换成哪一格,不换返回 -1
		public static int Choose(Player p, NPC target, int picked, Func<int, bool> reach, Func<int, float> ownRate)
		{
			if (Mode == 0 || p == null || target == null || picked < 0) return -1;
			if (Mode == 1)
			{
				if (p.slotsMinions <= 0f && p.numMinions <= 0) return -1;
				var whips = new List<int>();
				var seen = new HashSet<int>();
				for (int i = 0; i < 10; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir || it.shoot <= ProjectileID.None || !ProjectileID.Sets.IsAWhip[it.shoot] || !seen.Add(it.type)) continue;
					whips.Add(i);
				}
				if (whips.Count < 2) return -1;
				// 对照:轮流抽,打不到的跳过
				for (int k = 1; k <= whips.Count; k++)
				{
					int i = whips[(_rr + k) % whips.Count];
					if (reach(i)) { _rr = whips.IndexOf(i); Last = $"轮流 {p.inventory[i].Name}"; return i; }
				}
				return -1;
			}
			int pick = Plan(p, target, reach, out string why);
			if (pick < 0) return -1;
			Last = why;
			int type = p.inventory[pick].type;
			if (type != _lastPickType || Main.GameUpdateCount - _lastLog >= 600)
			{
				_lastPickType = type; _lastLog = Main.GameUpdateCount;
				DiagLog.Write($"[whipswap] {why} 目标 {target.TypeName} 差{WeaponRotation.Gap(p, target) / 16f:0.0}格");
			}
			return pick;
		}
	}
}
