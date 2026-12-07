using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【光之女皇受击统计】(11-12 主播:"用夜光来测试,给被击次数和类型上钩子,然后进化")。
	// 夜里挨打不死、一场能打完,拿"每分钟挨几下、各是什么打的"当躲避好坏的分数。
	// 每场女皇:按 来源(长戟/七彩矢/彩虹/太阳舞/本体)× 她当时的招式(ai0)计数;女皇出现开始、没了(死/走/人死)结束,
	// 结束写一行 [emphits],/emp_hits 读当前这场或上一场
	public static class EmpressHits
	{
		static bool _on;
		static uint _start, _end;
		static int _hits, _dmg, _deaths, _lifeMin = int.MaxValue, _lifeMax;
		static bool _killed, _day;
		static readonly Dictionary<string, int> _bySrc = new(), _byState = new(), _byPair = new();
		static string _last = "{}";

		public static string StateName(int st) => st switch
		{
			0 => "出场", 1 => "选招", 2 => "七彩矢", 3 => "招3", 4 => "长戟4", 5 => "彩虹", 6 => "太阳舞", 7 => "长戟墙",
			8 or 9 => "冲刺", 10 => "换阶段", 11 => "长戟11", 12 => "七彩矢12", 13 => "离场", _ => "招" + st
		};

		static string SrcName(Player.HurtInfo info)
		{
			var s = info.DamageSource;
			if (s.SourceNPCIndex >= 0 && s.SourceNPCIndex < Main.maxNPCs && Main.npc[s.SourceNPCIndex]?.type == NPCID.HallowBoss) return "本体";
			return s.SourceProjectileType switch
			{
				ProjectileID.FairyQueenLance => "长戟",
				ProjectileID.HallowBossRainbowStreak => "七彩矢",
				ProjectileID.HallowBossLastingRainbow => "彩虹",
				ProjectileID.FairyQueenSunDance => "太阳舞",
				> 0 => "弹幕" + s.SourceProjectileType,
				_ => s.SourceNPCIndex >= 0 ? "小怪" : "其他"
			};
		}

		// Dodge.Tick 每帧调:女皇出现/消失
		public static void Tick()
		{
			int e = NPC.FindFirstNPC(NPCID.HallowBoss);
			if (e >= 0)
			{
				_seen = Main.GameUpdateCount;
				var n = Main.npc[e];
				if (!_on) Begin();
				_lifeMin = System.Math.Min(_lifeMin, n.life);
				_lifeMax = n.lifeMax;
				_day |= ShieldParry.EmpressEnraged();
			}
			else if (_on && Main.GameUpdateCount - _lastSeen() > 240) End();
		}

		static uint _seen;
		static bool _wasDead;
		static uint _lastSeen() => _seen;

		static void Begin()
		{
			_on = true; _start = Main.GameUpdateCount; _hits = _dmg = _deaths = 0; _killed = _day = false;
			_lifeMin = int.MaxValue; _lifeMax = 0;
			_bySrc.Clear(); _byState.Clear(); _byPair.Clear();
		}

		public static void OnHurt(Player.HurtInfo info)
		{
			int e = NPC.FindFirstNPC(NPCID.HallowBoss);
			if (!_on || e < 0 && Main.GameUpdateCount - _seen > 240) return;
			string src = SrcName(info);
			string st = e >= 0 ? StateName((int)Main.npc[e].ai[0]) : "死后";
			_hits++; _dmg += info.Damage;
			// 死后 Dodge.Tick 不跑,死亡在挨打这一刻按"伤害 ≥ 剩的血"记
			if (Main.LocalPlayer != null && info.Damage >= Main.LocalPlayer.statLife) _deaths++;
			Inc(_bySrc, src); Inc(_byState, st); Inc(_byPair, src + "@" + st);
		}

		public static void OnPlayerDeath() { if (_on) _deaths++; }
		public static void OnKill() { if (_on) _killed = true; }

		static void Inc(Dictionary<string, int> d, string k) => d[k] = d.TryGetValue(k, out int v) ? v + 1 : 1;

		// 每帧在女皇在场时刷新"最后见到"
		public static void Seen() => _seen = Main.GameUpdateCount;

		static void End()
		{
			_on = false; _end = Main.GameUpdateCount;
			_last = Json(false);
			DiagLog.Write($"[emphits] {(_day ? "白天" : "夜里")} {(_killed ? "打死" : "没打死")} {Secs(false):0}秒 受击{_hits}次{_dmg}血 死{_deaths} 每分钟{PerMin(false):0.0} 女皇最低血{(_lifeMin == int.MaxValue ? -1 : _lifeMin)}"
				+ $" | 来源 {Fmt(_bySrc)} | 招式 {Fmt(_byState)} | 组合 {Fmt(_byPair)}");
		}

		static float Secs(bool live) => ((live ? Main.GameUpdateCount : _end) - _start) / 60f;
		static float PerMin(bool live) => Secs(live) > 1f ? _hits * 60f / Secs(live) : 0f;
		static string Fmt(Dictionary<string, int> d) => string.Join(" ", d.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}{kv.Value}"));
		static string JsonMap(Dictionary<string, int> d) => "{" + string.Join(",", d.OrderByDescending(kv => kv.Value).Select(kv => $"\"{kv.Key}\":{kv.Value}")) + "}";

		static string Json(bool live)
		{
			var sb = new StringBuilder();
			sb.Append("{\"running\":").Append(live ? "true" : "false")
			  .Append(",\"day\":").Append(_day ? "true" : "false")
			  .Append(",\"killed\":").Append(_killed ? "true" : "false")
			  .Append(",\"secs\":").Append(Secs(live).ToString("0.0"))
			  .Append(",\"hits\":").Append(_hits).Append(",\"damage\":").Append(_dmg).Append(",\"deaths\":").Append(_deaths)
			  .Append(",\"per_min\":").Append(PerMin(live).ToString("0.00"))
			  .Append(",\"emp_life_min\":").Append(_lifeMin == int.MaxValue ? -1 : _lifeMin).Append(",\"emp_life_max\":").Append(_lifeMax)
			  .Append(",\"by_src\":").Append(JsonMap(_bySrc)).Append(",\"by_state\":").Append(JsonMap(_byState)).Append(",\"by_pair\":").Append(JsonMap(_byPair)).Append('}');
			return sb.ToString();
		}

		public static string StatusJson() => _on ? Json(true) : _last;
		public static bool Lingering => _on;
	}
}
