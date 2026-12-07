using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using AiTerra.JevariaCombat;

namespace AiTerra.Tactic
{
	// 战术层给出的目标(30 帧有效)。坐标都是格
	public readonly record struct TacticGoal(
		int LayerRow, int ZoneLeft, int ZoneRight,   // 想站的那层(平台所在行 = 脚下那行)和横向区间
		int BandMin, int BandMax,                    // 离 boss 的距离带(格)
		int KiteDir,                                 // 往哪边绕:-1 左 / 1 右
		bool ClearMinions,                           // 先清小怪
		string Resource,                             // 喝药/魔力药/补召唤的提示(影子模式只记)
		bool Retreat,
		ulong MadeTick, string Why)
	{
		public Vector2 TargetPx => new((ZoneLeft + ZoneRight + 1) * 8f, LayerRow * 16f - 24f);
	}

	// 【战术层】(11-23 长期判断重构第 2 步,docs/COMBAT_LONGTERM_1123.md)。boss 战里每 30 帧算一次"接下来几秒站哪",
	// 在战斗区各层平台上每 4 格取一个站位打分:离 boss 的距离带、射程、地面 boss 时站高一点、离墙/场地边的余地(别被逼到角落)、
	// 这一场挨过打的地方、走过去的代价(换层另加)。
	// Mode:Off 不算;Shadow 只算、写 [tactic] 日志(默认);On 把目标交给走位(第 3 步才接)。/combat_tune {"tactic":"off|shadow|on"}
	public static class TacticBrain
	{
		public enum TacticMode { Off, Shadow, On }
		public static TacticMode Mode = TacticMode.Off;   // 11-23 统一包前改默认关(主协调):影子模式还没实测,测试里用 {"tactic":"shadow"|"on"} 打开
		public const int Period = 30;
		public static TacticGoal? Goal { get; private set; }

		static ulong _lastTick, _lastLog;
		static int _bossWho = -1;
		static string _lastKey = "";
		static readonly List<(ulong Tick, Vector2 At, int Dmg)> _hits = new();
		static readonly Queue<(ulong Tick, int Life)> _bossLife = new();

		public static void Reset()
		{
			Goal = null; _bossWho = -1; _lastKey = ""; _hits.Clear(); _bossLife.Clear();
		}

		// Dodge.OnPlayerHurt 调:记挨打的位置(这一场里那附近扣分)
		public static void OnHurt(Player p, int dmg)
		{
			if (Mode == TacticMode.Off || p == null) return;
			_hits.Add((Main.GameUpdateCount, p.Center, dmg));
			if (_hits.Count > 64) _hits.RemoveAt(0);
		}

		public static void Tick(Player p, NPC boss, DodgePlanner pl)
		{
			if (Mode == TacticMode.Off || p == null || boss == null || !boss.active) { Goal = null; return; }
			ulong now = Main.GameUpdateCount;
			if (boss.whoAmI != _bossWho) { Reset(); _bossWho = boss.whoAmI; }
			if (Goal.HasValue && now - _lastTick < Period) return;
			_lastTick = now;
			_bossLife.Enqueue((now, boss.life));
			while (_bossLife.Count > 0 && now - _bossLife.Peek().Tick > 600) _bossLife.Dequeue();
			long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			Goal = Decide(p, boss, pl, now, out string state);
			double us = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1e6 / System.Diagnostics.Stopwatch.Frequency;
			PlanStats.Count("tactic_us", us);
			PlanStats.Count("tactic_n");
			if (Goal is { } g)
			{
				// 人在不在目标区里(同一层 ±1 行、横向在区间里)
				int feet = (int)((p.position.Y + p.height + 1f) / 16f), cx = (int)(p.Center.X / 16f);
				if (Math.Abs(feet - g.LayerRow) <= 1 && cx >= g.ZoneLeft && cx <= g.ZoneRight) PlanStats.Count("tactic_in_goal");
				string key = $"{g.LayerRow}|{g.ZoneLeft / 8}|{g.KiteDir}|{g.ClearMinions}|{g.Retreat}|{g.Resource}";
				if (key != _lastKey || now - _lastLog >= 120)
				{
					_lastKey = key; _lastLog = now;
					DiagLog.Write($"[tactic] {(Mode == TacticMode.Shadow ? "影子 " : "")}目标 第{LayerName(pl, g.LayerRow)}层(行{g.LayerRow}) x{g.ZoneLeft}~{g.ZoneRight} 距离带{g.BandMin}~{g.BandMax}格 绕{(g.KiteDir < 0 ? "左" : "右")}"
						+ $"{(g.ClearMinions ? " 先清小怪" : "")}{(g.Retreat ? " 撤远" : "")}{(g.Resource.Length > 0 ? " " + g.Resource : "")} | {state} | {g.Why} | {us:0}μs");
				}
			}
		}

		static string LayerName(DodgePlanner pl, int row)
		{
			var rows = new List<int>(pl.ZoneLayerRows);
			rows.Sort((a, b) => b.CompareTo(a));   // 最底层 = 第 1 层
			int i = rows.IndexOf(row);
			return i >= 0 ? (i + 1).ToString() : "?";
		}

		static TacticGoal? Decide(Player p, NPC boss, DodgePlanner pl, ulong now, out string state)
		{
			state = "";
			if (!pl.ZoneOn || pl.ZoneLayerRows.Count == 0) { state = "没量出战斗区"; return null; }
			var info = BossBook.Of(boss.type);
			float reachPx = WeaponRotation.MaxReachPx(p);
			int reach = reachPx > 0f ? (int)(reachPx / 16f) : 30;
			int keepMin = info.KeepMin > 0 ? info.KeepMin : 8, keepMax = info.KeepMax > 0 ? info.KeepMax : 30;
			int bandMax = Math.Max(keepMin + 4, Math.Min(keepMax, reach - 3));
			int bandMin = Math.Min(keepMin, bandMax - 4);
			// 近 5 秒挨打多:拉远一点(不超过射程)
			int recent = 0, recentDmg = 0;
			foreach (var h in _hits) if (now - h.Tick <= 300) { recent++; recentDmg += h.Dmg; }
			if (recent >= 2) { bandMin = Math.Min(bandMin + 4, bandMax - 2); }
			float hpFrac = p.statLifeMax2 > 0 ? (float)p.statLife / p.statLifeMax2 : 1f;
			bool potionReady = p.potionDelay <= 0;
			bool retreat = hpFrac < 0.3f && !potionReady;
			if (retreat) { bandMin = Math.Min(bandMax, bandMin + 8); }
			var est = pl.Tracker.Estimate;
			bool dashing = est.Phase == BossPhase.Dash;
			bool ground = !boss.noGravity;
			float farInvuln = FarInvulnTiles(boss.type);

			int zl = pl.ZoneLeft, zr = pl.ZoneRight;
			Vector2 bc = boss.Center;
			int px = (int)(p.Center.X / 16f), pfeet = (int)((p.position.Y + p.height + 1f) / 16f);
			int curLayer = NearestLayer(pl, pfeet);
			int bestRow = curLayer, bestX = px;
			float best = float.MaxValue;
			string bestWhy = "";
			foreach (int row in pl.ZoneLayerRows)
			{
				for (int x = zl + 3; x <= zr - 3; x += 4)
				{
					var c = new Vector2(x * 16f + 8f, row * 16f - 24f);
					float d = Vector2.Distance(c, bc) / 16f;
					// 距离带按碰撞箱边缘算(BossBook 的 KeepMin/KeepMax 是边缘间距)
					float dEdge = MathF.Max(0f, d - MathF.Max(boss.width, boss.height) / 32f);
					float s = 0f;
					if (dEdge < bandMin) s += (bandMin - dEdge) * 1.5f; else if (dEdge > bandMax) s += (dEdge - bandMax) * 1.0f;
					if (d > reach) s += (d - reach) * 2f;
					// 离远了无敌的 boss(中心距,原版):超过就打不动,重罚
					if (farInvuln > 0f && d > farInvuln) s += (d - farInvuln) * 6f + 10f;
					// 偏向距离带中间(贴着下沿时 boss 一动就进带内)
					s += MathF.Abs(dEdge - (bandMin + bandMax) * 0.5f) * 0.15f;
					// 走过去的那条直线别穿过 boss(11-23 骷髅王:目标定在 boss 另一边,往目标走就是往它身上撞,开了反而挨打多 63%)
					float pass = SegDist(p.Center, c, bc) / 16f - MathF.Max(boss.width, boss.height) / 32f;
					if (pass < bandMin) s += (bandMin - pass) * 0.8f;
					// 地面 boss:站得比它高 6 格以上
					if (ground) { float above = (bc.Y - c.Y) / 16f; if (above < 6f) s += (6f - above) * 0.8f; }
					// 余地:背对 boss 那一侧离场地边不到 15 格扣分(会被逼到角落)
					int room = c.X >= bc.X ? zr - x : x - zl;
					if (room < 15) s += (15 - room) * 0.5f;
					// 这一场挨过打的地方(近 20 秒,6 格内)
					foreach (var h in _hits) if (now - h.Tick <= 1200 && Vector2.Distance(h.At, c) < 6f * 16f) s += 3f;
					// 走过去的代价:横向每格 0.05,换一层 2.5;冲刺中换层不算贵(本来就要让开冲撞线)
					s += Math.Abs(x - px) * 0.05f;
					if (row != curLayer) s += dashing ? 1f : 2.5f;
					if (s < best) { best = s; bestRow = row; bestX = x; bestWhy = $"分{s:0.0} 离boss{d:0}格 余地{room}格"; }
				}
			}
			int kite = (zr - bestX) >= (bestX - zl) ? 1 : -1;
			if (bestX > bc.X / 16f) kite = 1; else if (bestX < bc.X / 16f) kite = -1;
			// 小怪:20 格内非 boss 敌怪 3 只以上
			int minions = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n.active && !n.friendly && !n.townNPC && !n.boss && n.lifeMax > 5 && n.damage > 0 && Vector2.Distance(n.Center, p.Center) < 20f * 16f) minions++;
			}
			bool clear = minions >= 3;
			var res = new List<string>();
			if (hpFrac < 0.5f && potionReady) res.Add(dashing ? "血低,冲刺过了再喝药" : "血低,现在喝药");
			if (p.statManaMax2 > 0 && p.statMana < p.statManaMax2 * 0.25f && p.HeldItem?.DamageType == DamageClass.Magic) res.Add("魔力低,喝魔力药");
			if (p.maxMinions - p.slotsMinions >= 1f) res.Add($"召唤栏空{p.maxMinions - p.slotsMinions:0}格");
			float bossDps = 0f;
			if (_bossLife.Count >= 2)
			{
				var first = _bossLife.Peek();
				bossDps = (first.Life - boss.life) / Math.Max(1f, (now - first.Tick) / 60f);
			}
			state = $"现在 第{LayerName(pl, curLayer)}层 x{px} 离boss{Vector2.Distance(p.Center, bc) / 16f:0}格 射程{reach}格 血{hpFrac * 100:0}% 近5秒挨打{recent}次/{recentDmg}血 秒伤{bossDps:0}{(dashing ? " boss冲刺中" : "")}{(minions > 0 ? $" 小怪{minions}" : "")}";
			return new TacticGoal(bestRow, Math.Max(zl, bestX - 4), Math.Min(zr, bestX + 4), bandMin, bandMax, kite, clear,
				string.Join(",", res), retreat, now, bestWhy);
		}

		// 【离远了就无敌的 boss】(中心距,格)。鹿角怪(原版 AI_123_Deerclops,1.4.5 反编译核对):目标离它 ≥450px 每帧 +1、近了每帧 −1,
		// 攒到 30 帧就 dontTakeDamage(暗影状态)。11-23 封口场地测试:克躲到最上层(离它 36~51 格),它一直无敌,战斗模块按规矩不打它,秒伤 2。
		// 留 2 格余量
		public static float FarInvulnTiles(int type) => type == NPCID.Deerclops ? 450f / 16f - 2f : 0f;

		// 点 q 到线段 a-b 的距离(像素)
		static float SegDist(Vector2 a, Vector2 b, Vector2 q)
		{
			Vector2 ab = b - a;
			float l2 = ab.LengthSquared();
			float t = l2 > 1e-3f ? Math.Clamp(Vector2.Dot(q - a, ab) / l2, 0f, 1f) : 0f;
			return Vector2.Distance(q, a + ab * t);
		}

		static int NearestLayer(DodgePlanner pl, int feet)
		{
			int best = pl.ZoneLayerRows[0], bd = int.MaxValue;
			foreach (int r in pl.ZoneLayerRows)
			{
				// 人在两层之间按下面那层算(要落到那里)
				int d = r >= feet ? r - feet : (feet - r) * 3;
				if (d < bd) { bd = d; best = r; }
			}
			return best;
		}
	}
}
