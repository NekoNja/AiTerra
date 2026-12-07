using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【四柱定位】(11-11 主播:"准确定位4柱相关模块")。打死拜月教徒后原版 WorldGen.TriggerLunarApocalypse 在世界里放四根天界柱,
	// 它们是一直活着的 NPC(不因离人远而消失),所以直接扫 Main.npc 就是准确位置,不用猜、不用看地图。
	// 护盾:NPC.ShieldStrengthTower{Solar,Vortex,Nebula,Stardust},满值 NPC.LunarShieldPowerMax;在柱子附近杀它那一系的怪,
	// 怪死时飞出一发 TowerDamageBolt(629)打到柱子上扣 1(IL:Projectile.Kill 里写 ShieldStrengthTower*)。护盾到 0 柱子才能被打。
	// 柱子活着 = NPC.TowerActive*;打掉 = NPC.downedTower*。四根都打掉后月亮领主来
	//   /lunar_towers 看四根柱子的格子坐标、离人多远、往哪走、护盾、血量
	//   每秒把活着的柱子登记成兴趣点"日耀柱/星旋柱/星云柱/星尘柱"(kind lunar_tower,坐标是柱子正下方第一块能站的地),
	//   打掉了就删掉;寻路 tb_nav 用兴趣点名字就能去
	public static class LunarTowers
	{
		public readonly struct Kind
		{
			public readonly int Type;
			public readonly string Key, Name;
			public Kind(int type, string key, string name) { Type = type; Key = key; Name = name; }
		}

		public static readonly Kind[] Kinds =
		{
			new(NPCID.LunarTowerSolar, "solar", "日耀柱"),
			new(NPCID.LunarTowerVortex, "vortex", "星旋柱"),
			new(NPCID.LunarTowerNebula, "nebula", "星云柱"),
			new(NPCID.LunarTowerStardust, "stardust", "星尘柱"),
		};

		public static int Shield(int type) => type switch
		{
			NPCID.LunarTowerSolar => NPC.ShieldStrengthTowerSolar,
			NPCID.LunarTowerVortex => NPC.ShieldStrengthTowerVortex,
			NPCID.LunarTowerNebula => NPC.ShieldStrengthTowerNebula,
			NPCID.LunarTowerStardust => NPC.ShieldStrengthTowerStardust,
			_ => 0,
		};

		public static bool Active(int type) => type switch
		{
			NPCID.LunarTowerSolar => NPC.TowerActiveSolar,
			NPCID.LunarTowerVortex => NPC.TowerActiveVortex,
			NPCID.LunarTowerNebula => NPC.TowerActiveNebula,
			NPCID.LunarTowerStardust => NPC.TowerActiveStardust,
			_ => false,
		};

		public static bool Downed(int type) => type switch
		{
			NPCID.LunarTowerSolar => NPC.downedTowerSolar,
			NPCID.LunarTowerVortex => NPC.downedTowerVortex,
			NPCID.LunarTowerNebula => NPC.downedTowerNebula,
			NPCID.LunarTowerStardust => NPC.downedTowerStardust,
			_ => false,
		};

		public static NPC Find(int type)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == type) return Main.npc[i];
			return null;
		}

		// 名字/英文/id → 柱子种类,认不出 0
		public static int Resolve(string s)
		{
			if (string.IsNullOrWhiteSpace(s)) return 0;
			s = s.Trim().ToLowerInvariant();
			foreach (var k in Kinds)
				if (s == k.Key || s == k.Name || k.Name.StartsWith(s) || s == k.Type.ToString()) return k.Type;
			return 0;
		}

		// 柱子正下方第一块能站的地(脚站的那一行),找不到就柱子底下那一格
		public static Point StandBelow(NPC n)
		{
			int x = (int)(n.Center.X / 16f), y0 = (int)(n.Bottom.Y / 16f);
			for (int y = y0; y < y0 + 80 && y < Main.maxTilesY - 1; y++)
			{
				var t = Main.tile[x, y + 1];
				if (t.HasTile && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) && !t.IsActuated) return new Point(x, y);
			}
			return new Point(x, y0);
		}

		static string Dir(Vector2 d)
		{
			string h = d.X < -8 * 16 ? "左" : d.X > 8 * 16 ? "右" : "";
			string v = d.Y < -8 * 16 ? "上" : d.Y > 8 * 16 ? "下" : "";
			return h + v == "" ? "就在附近" : h + v;
		}

		public static string StatusJson(Player p)
		{
			var sb = new StringBuilder();
			sb.Append("{\"cultist_downed\":").Append(NPC.downedAncientCultist ? "true" : "false")
			  .Append(",\"apocalypse\":").Append(NPC.LunarApocalypseIsUp ? "true" : "false")
			  .Append(",\"shield_max\":").Append(NPC.LunarShieldPowerMax)
			  .Append(",\"towers\":[");
			bool first = true;
			foreach (var k in Kinds)
			{
				var n = Find(k.Type);
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"key\":\"").Append(k.Key).Append("\",\"name\":\"").Append(k.Name).Append('"')
				  .Append(",\"active\":").Append(Active(k.Type) ? "true" : "false")
				  .Append(",\"downed\":").Append(Downed(k.Type) ? "true" : "false")
				  .Append(",\"shield\":").Append(Shield(k.Type));
				if (n != null)
				{
					var stand = StandBelow(n);
					Vector2 d = p != null ? n.Center - p.Center : Vector2.Zero;
					sb.Append(",\"tile\":[").Append((int)(n.Center.X / 16f)).Append(',').Append((int)(n.Center.Y / 16f)).Append(']')
					  .Append(",\"stand\":[").Append(stand.X).Append(',').Append(stand.Y).Append(']')
					  .Append(",\"life\":").Append(n.life).Append(",\"life_max\":").Append(n.lifeMax)
					  .Append(",\"vulnerable\":").Append(n.dontTakeDamage ? "false" : "true")
					  .Append(",\"dist_tiles\":").Append((int)(d.Length() / 16f))
					  .Append(",\"dx\":").Append((int)(d.X / 16f)).Append(",\"dy\":").Append((int)(d.Y / 16f))
					  .Append(",\"dir\":\"").Append(Dir(d)).Append('"');
				}
				sb.Append('}');
			}
			sb.Append("]}");
			return sb.ToString();
		}

		// 每秒一次:活着的柱子登记成兴趣点,没了删掉;出现/护盾破/打掉各记一行日志
		static readonly int[] _lastShield = { -1, -1, -1, -1 };
		static readonly bool[] _lastSeen = new bool[4];
		static readonly Vector2[] _lastPos = new Vector2[4];

		// 四种碎片(刷柱子时站桩顺手捡)
		public static readonly int[] Fragments = { ItemID.FragmentSolar, ItemID.FragmentVortex, ItemID.FragmentNebula, ItemID.FragmentStardust };

		// 【柱子场地框】(11-11 主播:"越跑越远了,是不是还得给每个柱子稍微加个限制让角色在附近")。
		// 人进到活柱子 SiteCells 格内就以柱子正下方能站的地为中心开场地框(Dodge 的 40×30 框:出框扣分、身边没危险时拉回来),
		// 柱子没了或人走远(框本身 120 格外不生效)就撤。已经有别的场地框(战斗平台)时不动它
		const int SiteCells = 120;
		static string _siteName = "";

		static void UpdateSite(Player pl)
		{
			if (pl == null || !pl.active || pl.dead) return;
			NPC best = null; Kind bk = default; float bd = SiteCells * 16f;
			foreach (var k in Kinds)
			{
				var n = Find(k.Type);
				if (n == null) continue;
				float d = Vector2.Distance(n.Center, pl.Center);
				if (d < bd) { bd = d; best = n; bk = k; }
			}
			string cur = Dodge.SiteName;
			if (best != null)
			{
				string want = bk.Name + "场地";
				if (cur == want) return;
				if (cur.Length > 0 && cur != _siteName) return;   // 别人开的框(战斗平台)不抢
				var stand = StandBelow(best);
				Dodge.SetSite(want, stand.X, stand.Y);
				_siteName = want;
				DiagLog.Write($"[towers] 开场地框 {want} 中心({stand.X},{stand.Y})");
			}
			else if (_siteName.Length > 0 && cur == _siteName)
			{
				Dodge.ClearSite("柱子没了或走远了");
				DiagLog.Write($"[towers] 撤场地框 {_siteName}");
				_siteName = "";
			}
		}

		public static void Tick()
		{
			if (Main.GameUpdateCount % 60 != 0) return;
			UpdateSite(Main.LocalPlayer);
			for (int i = 0; i < Kinds.Length; i++)
			{
				var k = Kinds[i];
				var n = Find(k.Type);
				int sh = Shield(k.Type);
				if (n != null)
				{
					var stand = StandBelow(n);
					var old = Poi.Find(k.Name);
					if (old == null || old.X != stand.X || old.Y != stand.Y)
						Poi.Add(k.Name, "lunar_tower", stand.X, stand.Y, $"天界柱正下方能站的地;柱子中心({(int)(n.Center.X / 16f)},{(int)(n.Center.Y / 16f)})");
					if (!_lastSeen[i]) DiagLog.Write($"[towers] {k.Name} 在 ({(int)(n.Center.X / 16f)},{(int)(n.Center.Y / 16f)}) 护盾 {sh}/{NPC.LunarShieldPowerMax},登记兴趣点 ({stand.X},{stand.Y})");
					if (_lastShield[i] > 0 && sh == 0) DiagLog.Write($"[towers] {k.Name} 护盾破了,能打了");
				}
				else if (_lastSeen[i])
				{
					Poi.Remove(k.Name);
					DiagLog.Write($"[towers] {k.Name} 没了{(Downed(k.Type) ? "(打掉了)" : "")}");
					// 【柱子掉的碎片自动捡】(11-11 主播:"四柱的掉落物没有拾取")。柱子倒了会在原地喷一大堆碎片,
					// 人在 200 格内就扫一遍柱子周围 60 格(怪物掉的都捡),最多 90 秒
					// 11-28 G5(第 9 条 b):柱子倒了记下来,90 秒内的 /loot_go(tb_loot)半径放宽到 100 格(下面这趟自动捡也跟着放宽)
					//(不看 Downed:联机客户端 downed 标记跟着世界数据包来,常比柱子消失晚;柱子本来也不会自己走掉)
					LootSweep.NoteBigDrop(_lastPos[i], k.Name);
					var pl = Main.LocalPlayer;
					if (pl != null && pl.active && !pl.dead && Vector2.Distance(pl.Center, _lastPos[i]) < 200 * 16f)
					{
						// 在柱子底下站桩刷怪的那一趟到此为止(柱子没了,护盾也不用破了),先收掉再去捡
						if (Farm.IsRunning) Farm.Stop("柱子打掉了,去捡掉落");
						bool ok = LootSweep.Start((int)(_lastPos[i].X / 16f), (int)(_lastPos[i].Y / 16f), 60, 90, out string why, widenAfterBoss: true);
						DiagLog.Write($"[towers] 捡 {k.Name} 的掉落:{(ok ? "开始" : why)}");
					}
				}
				if (n != null) _lastPos[i] = n.Center;
				_lastSeen[i] = n != null;
				_lastShield[i] = sh;
			}
		}
	}

	public class LunarTowerSystem : ModSystem
	{
		public override void PostUpdateWorld() => LunarTowers.Tick();
	}
}
