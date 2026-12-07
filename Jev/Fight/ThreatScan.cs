using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 附近敌人和敌方弹幕的客观数据(位置、伤害、速度、几帧到),给 Jev 和战斗层看。
	// 这里只量不判:哪只危险由 Jev 按怪名自己判断
	public static class ThreatScan
	{
		// 视野/攻击距离(格,横竖相加)。主播 11-07 要 1.5 倍(30→45),11-11 再扩 30%(→59);狙击射程另算(Combat.SniperCells)
		public const int RangeCells = 59;

		// 两格之间的直线上有没有实心块(起点不算、终点算,最多走 256 格)。项目里没有现成的视线判断,自己走一条整数直线
		public static bool Blocked(int x0, int y0, int x1, int y1)
		{
			int spanX = Math.Abs(x1 - x0), spanY = -Math.Abs(y1 - y0);
			int dirX = x0 < x1 ? 1 : -1, dirY = y0 < y1 ? 1 : -1;
			int acc = spanX + spanY;
			int cx = x0, cy = y0;
			for (int walked = 0; walked < 256 && (cx != x1 || cy != y1); walked++)
			{
				int twice = acc + acc;
				if (twice > spanY) { acc += spanY; cx += dirX; }
				if (twice < spanX) { acc += spanX; cy += dirY; }
				if (Predicates.IsSolid(cx, cy)) return true;
			}
			return false;
		}

		// 威胁分 =(伤害占我当前血量的百分比 + 速度×2)× 1/(距离+1),骷髅王的手再 +100。
		// 伤害按当前血量算:同样 30 点,满血是擦伤、残血是致命。
		// 不加血量项:毁灭者 8 万血,加了它在 250 格外也压过身边两个王。
		// 速度也要按距离折算:不然 22 格外往竖井里掉的僵尸比贴脸咬人的分高(11-01)。
		// 手在场就先打手:手不掉头一直无敌
		public static float Score(Player p, NPC npc, int dist)
		{
			float bite = npc.damage / (float)Math.Max(1, p.statLife) * 100f;
			float rush = Speed(npc.velocity) * 2f;
			float falloff = 1f / (dist + 1f);
			float handBonus = npc.type == NPCID.SkeletronHand ? 100f : 0f;
			return (bite + rush) * falloff + handBonus;
		}

		// 附近敌人 JSON 数组。boss 不受距离限制:双子分开飞,另一只常在圈外,滤掉它就只躲得开一只眼
		public static string Json(Player p, int atCx, int atCy)
		{
			var items = new List<string>();
			for (int slot = 0; slot < Main.maxNPCs; ++slot)
			{
				NPC foe = Main.npc[slot];
				if (!Hostile(foe)) continue;
				var (nx, ny) = CellOf(foe.Center);
				int dist = Manhattan(nx, ny, atCx, atCy);
				if (dist > RangeCells && !foe.boss) continue;
				bool walled = Blocked(atCx, atCy, nx, ny);
				items.Add(new JsonObject()
					.Text("name", foe.TypeName ?? "?")
					.Number("damage", foe.damage)
					.Number("damage_pct_of_my_hp", PercentOfLife(foe.damage, p))
					.Raw("speed", Speed(foe.velocity).ToString("0.0"))
					.Number("distance_cells", dist)
					.Flag("flies", foe.noGravity)
					.Flag("behind_blocks", walled)
					.Flag("boss", foe.boss)
					.Close());
			}
			return "[" + string.Join(",", items) + "]";
		}

		// 敌方弹幕 JSON 数组,最多 12 发,按几帧打到我排序(最快的先报):喷火一次几十发,
		// 按下标截断的话名额全被远处火星占掉,要命的那发反而报不出来。
		// 只报朝我来的(飞走的不占名额);但 6 格内的不管朝哪都报(火焰扫过来时不算"朝我",可人就站在里面);
		// 圈外的只要算得出会打到我也报(人常停在 38 格外,弹幕是从 boss 那边飞来的)
		public static string ProjJson(Player p, int atCx, int atCy)
		{
			var queue = new List<(int Eta, Projectile Shot)>();
			for (int slot = 0; slot < Main.maxProjectiles; ++slot)
			{
				Projectile shot = Main.projectile[slot];
				if (shot is not { active: true, hostile: true } || shot.damage <= 0) continue;
				var (sx, sy) = CellOf(shot.Center);
				int dist = Manhattan(sx, sy, atCx, atCy);
				int eta = FramesToReach(p, shot);
				if (dist > RangeCells && eta < 0) continue;
				if (dist > 6 && !Closing(sx, sy, atCx, atCy, shot.velocity)) continue;
				queue.Add((eta < 0 ? int.MaxValue : eta, shot));
			}
			// 用 List.Sort(不稳定);同样几帧到的几发之间的先后和以前一样
			queue.Sort((a, b) => a.Eta.CompareTo(b.Eta));

			var items = new List<string>();
			foreach (var (_, shot) in queue)
			{
				if (items.Count == 12) break;
				var (sx, sy) = CellOf(shot.Center);
				int eta = FramesToReach(p, shot);
				// 报每帧的实际位移:一帧走 extraUpdates+1 次,只看 velocity 会说慢了
				float mult = shot.extraUpdates + 1;
				items.Add(new JsonObject()
					.Text("name", (shot.Name ?? "?").Replace("\"", ""))
					.Number("damage_percent_of_my_hp", PercentOfLife(shot.damage, p))
					.Number("cells_to_my_right", sx - atCx)
					.Number("cells_above_me", atCy - sy)
					.Number("speed_to_the_right", (int)(shot.velocity.X * mult * 60f / 16f))
					.Number("speed_upward", (int)(-shot.velocity.Y * mult * 60f / 16f))
					.Raw("frames_until_it_hits_me", eta < 0 ? "\"not heading at me\"" : eta.ToString())
					.Close());
			}
			return "[" + string.Join(",", items) + "]";
		}

		// 按当前速度再过几帧碰到我;不朝我来 / 超过 600 帧返回 -1,已经碰着返回 0。
		// 和 Dodge.FramesToHit 同一套:弹幕一帧走 extraUpdates+1 次(魔焰眼喷火是 4 倍),不乘会把到达时间高估、预警永远来不及;
		// 不靠近的轴不能给 9999 再取最大,否则平着飞来的弹幕永远算"没威胁"
		public static int FramesToReach(Player p, Projectile pr)
		{
			Vector2 me = p.Center, it = pr.Center;
			float gapX = Gap(it.X, me.X, pr.width, p.width);
			float gapY = Gap(it.Y, me.Y, pr.height, p.height);
			if (gapX <= 0f && gapY <= 0f) return 0;
			float mult = pr.extraUpdates + 1;
			float closeX = Approach(it.X, me.X, pr.velocity.X * mult);
			float closeY = Approach(it.Y, me.Y, pr.velocity.Y * mult);
			if (closeX < 0.1f && closeY < 0.1f) return -1;
			float tx = AxisFrames(gapX, closeX), ty = AxisFrames(gapY, closeY);
			if (tx < 0f || ty < 0f) return -1;
			float t = Math.Max(tx, ty);
			return t > 600f ? -1 : (int)t;
		}

		// 圈内(横竖相加 RangeCells 格)的敌人个数,boss 也按距离算
		public static int Count(Player p, int atCx, int atCy)
		{
			int total = 0;
			for (int slot = 0; slot < Main.maxNPCs; ++slot)
			{
				NPC foe = Main.npc[slot];
				if (!Hostile(foe)) continue;
				var (nx, ny) = CellOf(foe.Center);
				if (Manhattan(nx, ny, atCx, atCy) <= RangeCells) total++;
			}
			return total;
		}

		// 算敌人:活着、不是城镇 NPC/友方、不是 5 血以下又没伤害的小动物
		static bool Hostile(NPC npc) =>
			npc is { active: true, townNPC: false, friendly: false } && (npc.lifeMax > 5 || npc.damage != 0);

		static (int X, int Y) CellOf(Vector2 c) => ((int)(c.X / 16f), (int)(c.Y / 16f));

		static int Manhattan(int ax, int ay, int bx, int by) => Math.Abs(ax - bx) + Math.Abs(ay - by);

		static float Speed(Vector2 v) => Math.Abs(v.X) + Math.Abs(v.Y);

		static int PercentOfLife(int damage, Player p) => (int)(damage * 100f / Math.Max(1, p.statLife));

		// 弹幕所在格相对我那一格,横或竖有一维在往我这边飞(阈值 0.1px/帧)
		static bool Closing(int sx, int sy, int atCx, int atCy, Vector2 v) =>
			sx < atCx && v.X > 0.1f || sx > atCx && v.X < -0.1f
			|| sy < atCy && v.Y > 0.1f || sy > atCy && v.Y < -0.1f;

		// 两个碰撞箱在这一轴上还隔着几 px(负数 = 已经重叠)
		static float Gap(float a, float b, int sizeA, int sizeB) => Math.Abs(a - b) - (sizeA + sizeB) * 0.5f;

		// 这一轴每帧朝我靠近多少 px(背向就是 0)
		static float Approach(float from, float to, float v) => (from > to) == (v < 0) ? Math.Abs(v) : 0f;

		// 这一轴还要几帧合拢:已重叠 0,不靠近 -1
		static float AxisFrames(float gap, float close) => gap <= 0f ? 0f : close > 0.1f ? gap / close : -1f;

		// 拼一个 JSON 对象。值原样写入,数字按当前区域格式(和以前的 StringBuilder.Append 一样),字符串不转义
		sealed class JsonObject
		{
			readonly StringBuilder _text = new StringBuilder("{");

			public JsonObject Raw(string key, string value)
			{
				if (_text.Length > 1) _text.Append(',');
				_text.Append('"').Append(key).Append("\":").Append(value);
				return this;
			}

			public JsonObject Number(string key, int value) => Raw(key, value.ToString());

			public JsonObject Text(string key, string value) => Raw(key, "\"" + value + "\"");

			public JsonObject Flag(string key, bool value) => Raw(key, value ? "true" : "false");

			public string Close() => _text.Append('}').ToString();
		}
	}
}
