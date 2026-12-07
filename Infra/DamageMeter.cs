using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;
using Terraria.UI.Chat;

namespace AiTerra
{
	// 【实时伤害统计条】(11-13 主播:"实时的输出统计条放在这个位置,显示名字以及输出,可以展开看受到伤害以及拉仇恨时间")。
	// 只算打 boss(本体、毁灭者的节、机械骷髅王的手这类 realLife 指到 boss 的、Combat.BossPart):boss 出现时清零,打完留 90 秒。
	// 每个客户端算自己的(打出去 OnHitNPC/WithProj、挨打 OnHurt、boss.target 是我的帧数),联机每 30 帧经服务器发给队友(包 208)。
	// 画在右边装备栏和死亡计数下面、小地图上面;背包开着那里是时装染料,只在背包关着时画。点标题展开/收起
	public class DamageMeter : ModSystem
	{
		public const byte Pk = 208;
		public static bool Enabled = true;
		public static bool Expanded;

		// 12-01 清单 25:Dealt 只算 boss 本体和部件;Minion 是同一场里打别的怪(克眼的仆从、史王的蓝史莱姆/尖刺史莱姆)的,分开列,
		// 免得"克对史王打了 1732、史王本体只掉 1035"这种误判。打死那一下溢出的伤害(overkill)也不算
		public sealed class Row { public string Name = ""; public long Dealt, Minion, Taken; public int AggroTicks; }
		// 这场每个 boss 本体实际掉了多少血(按 boss 自己的 life 量,和谁打的无关),对账用
		sealed class BossHp { public string Name = ""; public int Type, LifeMax, Life; public bool Gone; }
		static readonly Dictionary<int, BossHp> _bossHp = new();
		static readonly Dictionary<int, Row> _rows = new();
		static bool _fight;
		static uint _start, _end;
		const int ShowAfterTicks = 90 * 60;

		public static Row Mine(Player p)
		{
			if (!_rows.TryGetValue(p.whoAmI, out var r)) _rows[p.whoAmI] = r = new Row();
			r.Name = p.name;
			return r;
		}

		public static bool IsBossTarget(NPC n)
		{
			if (n == null || !n.active) return false;
			if (CountsAsBoss(n)) return true;
			if (n.realLife >= 0 && n.realLife < Main.maxNPCs && CountsAsBoss(Main.npc[n.realLife])) return true;
			return Combat.BossPart(n.type);
		}

		// 11-24 克文第 3 条:第四次世吞(蠕虫诱饵召的,214 秒打死)伤害统计一直没开:fight:false、seconds 停在上一场的 135、队友那几行不动。
		// 世吞的节不是 npc.boss(只在 ShouldBeCountedAsBoss 里),AnyBoss() 一直是 false:不清零、不每 30 帧同步给队友,
		// 只有自己的 Dealt 在涨(IsBossTarget 靠 BossPart 认得世吞)。这里把它们算 boss
		public static bool CountsAsBoss(NPC n) =>
			n != null && n.active && (n.boss || n.type >= 0 && n.type < NPCID.Sets.ShouldBeCountedAsBoss.Length && NPCID.Sets.ShouldBeCountedAsBoss[n.type]
				|| n.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail);

		public static bool AnyBoss()
		{
			for (int i = 0; i < Main.maxNPCs; i++) if (CountsAsBoss(Main.npc[i])) return true;
			return false;
		}

		public override void PostUpdateEverything()
		{
			if (Main.dedServ) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			bool boss = AnyBoss();
			if (boss && !_fight) { _rows.Clear(); _bossHp.Clear(); _start = Main.GameUpdateCount; DiagLog.Write("[meter] boss 出现,伤害统计清零"); }
			if (!boss && _fight) _end = Main.GameUpdateCount;
			_fight = boss;
			if (!boss) return;
			TrackBossHp();
			// 拉仇恨:有 boss 盯着我
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (CountsAsBoss(n) && n.target == p.whoAmI) { Mine(p).AggroTicks++; break; }
			}
			if (Main.netMode == NetmodeID.MultiplayerClient && Main.GameUpdateCount % 30 == 0) Send(p);
		}

		// boss 本体的血:每帧记一次。boss 走了/死了就停在最后一次看到的血量
		static void TrackBossHp()
		{
			foreach (var b in _bossHp.Values) b.Gone = true;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!CountsAsBoss(n) || n.realLife >= 0 && n.realLife != i) continue;   // 毁灭者这类共用血条的只记 realLife 指向的那节
				if (!_bossHp.TryGetValue(i, out var b) || b.Type != n.type) _bossHp[i] = b = new BossHp { Type = n.type, Name = n.TypeName };
				b.LifeMax = n.lifeMax; b.Life = n.life; b.Gone = false;
			}
		}

		// 打中的这只算 boss 本体/部件(→ Dealt),还是 boss 战期间顺手打的小怪(→ Minion)
		public static void NoteHit(Player p, NPC target, int damageDone)
		{
			if (p == null || p.whoAmI != Main.myPlayer || target == null) return;
			// 打死那一下溢出的伤害不算:OnHit 时 life 已经扣过了,负数就是溢出
			int dmg = damageDone + System.Math.Min(0, target.life);
			if (dmg <= 0) return;
			if (IsBossTarget(target)) Mine(p).Dealt += dmg;
			else if (_fight && !target.friendly && target.lifeMax > 5) Mine(p).Minion += dmg;
		}

		static void Send(Player p)
		{
			var r = Mine(p);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write((byte)p.whoAmI); pk.Write(r.Dealt); pk.Write(r.Taken); pk.Write(r.AggroTicks); pk.Write(r.Minion);
			pk.Send();
		}

		public static void Receive(BinaryReader rd, int sender)
		{
			byte who = rd.ReadByte(); long dealt = rd.ReadInt64(), taken = rd.ReadInt64(); int aggro = rd.ReadInt32(); long minion = rd.ReadInt64();
			if (Main.netMode == NetmodeID.Server)
			{
				var pk = ModContent.GetInstance<AiTerra>().GetPacket();
				pk.Write(Pk); pk.Write((byte)sender); pk.Write(dealt); pk.Write(taken); pk.Write(aggro); pk.Write(minion);
				pk.Send(-1, sender);
				return;
			}
			if (who >= Main.maxPlayers || who == Main.myPlayer || Main.player[who]?.active != true) return;
			if (!_rows.TryGetValue(who, out var r)) _rows[who] = r = new Row();
			r.Name = Main.player[who].name; r.Dealt = dealt; r.Taken = taken; r.AggroTicks = aggro; r.Minion = minion;
		}

		public override void OnWorldUnload() { _rows.Clear(); _bossHp.Clear(); _fight = false; }

		public static string Json()
		{
			uint endTick = _fight ? Main.GameUpdateCount : _end;
			float secs = System.Math.Max(1f, (endTick - _start) / 60f);
			var rows = _rows.OrderByDescending(kv => kv.Value.Dealt).Select(kv =>
				"{\"name\":\"" + HttpServerSystem.JsonEscPublic(kv.Value.Name) + "\",\"dealt\":" + kv.Value.Dealt + ",\"dps\":" + (int)(kv.Value.Dealt / secs)
				+ ",\"minion_dealt\":" + kv.Value.Minion
				+ ",\"taken\":" + kv.Value.Taken + ",\"aggro_seconds\":" + (kv.Value.AggroTicks / 60) + "}");
			var bossHp = _bossHp.Values.Select(b => "{\"name\":\"" + HttpServerSystem.JsonEscPublic(b.Name) + "\",\"type\":" + b.Type + ",\"life\":" + b.Life
				+ ",\"life_max\":" + b.LifeMax + ",\"lost\":" + System.Math.Max(0, b.LifeMax - b.Life) + ",\"present\":" + (b.Gone ? "false" : "true") + "}");
			return "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false") + ",\"expanded\":" + (Expanded ? "true" : "false") + ",\"fight\":" + (_fight ? "true" : "false")
				+ ",\"seconds\":" + (int)secs + ",\"rows\":[" + string.Join(",", rows) + "]"
				+ ",\"boss_hp\":[" + string.Join(",", bossHp) + "]"
				+ ",\"note\":\"dealt=打 boss 本体和部件(克眼本体、史王本体、骷髅王的手、世吞的节)的伤害,minion_dealt=同一场打小怪(仆从、小史莱姆)的,不算进 dealt;"
				+ "boss_hp 是 boss 自己实际掉的血(lost),所有人的 dealt 加起来应该和 lost 差不多\"}";
		}

		public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
		{
			int i = layers.FindIndex(l => l.Name == "Vanilla: Inventory");
			if (i < 0) return;
			layers.Insert(i + 1, new LegacyGameInterfaceLayer("AiTerra: Damage Meter", Draw, InterfaceScaleType.UI));
		}

		// 红盾死亡计数下面:EquipNearMap 的 SlotLayout.DefenseCenter() + 一行(死亡计数中心)+ 半个盾 + 间隙。
		// 1280×1440 窗口实测原来的估算值(90+7×56×0.85)压在红盾上(11-13)
		// 第一版按 DefenseCenter 自己算,界面缩放下 inventoryScale 跟画盾那会儿不一样,标题被红盾压住 → 改读 EquipNearMap 画完记下的底边
		static System.Reflection.FieldInfo _deathsBottom, _deathsTick;
		static bool _defLooked;
		static int TopY()
		{
			if (!_defLooked)
			{
				_defLooked = true;
				if (ModLoader.TryGetMod("EquipNearMap", out var m))
				{
					var t = m.Code?.GetType("EquipNearMap.HudMoves");
					_deathsBottom = t?.GetField("DeathsBottomY", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
					_deathsTick = t?.GetField("DeathsDrawnTick", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
				}
			}
			try
			{
				if (_deathsBottom?.GetValue(null) is float b && b > 0 && _deathsTick?.GetValue(null) is uint tk && Main.GameUpdateCount - tk < 10)
					return (int)b + 8;
			}
			catch { _deathsBottom = null; }
			return 90 + (int)(9 * 56 * 0.85f);
		}

		static string Num(long v) => v >= 100000 ? $"{v / 1000f:0}k" : v >= 10000 ? $"{v / 1000f:0.0}k" : v.ToString();

		static bool Draw()
		{
			if (!Enabled || Main.gameMenu || Main.playerInventory || Main.mapFullscreen || _rows.Count == 0) return true;
			if (!_fight && Main.GameUpdateCount - _end > ShowAfterTicks) return true;
			uint endTick = _fight ? Main.GameUpdateCount : _end;
			float secs = System.Math.Max(1f, (endTick - _start) / 60f);
			var rows = _rows.Where(kv => Main.player[kv.Key]?.active == true || kv.Key == Main.myPlayer).OrderByDescending(kv => kv.Value.Dealt).ToList();
			if (rows.Count == 0) return true;
			long total = System.Math.Max(1, rows.Sum(kv => kv.Value.Dealt));
			long top = System.Math.Max(1, rows[0].Value.Dealt);

			var font = FontAssets.MouseText.Value;
			const int W = 230, Head = 24, Line = 22, Pad = 6;
			int lines = rows.Count * (Expanded ? 2 : 1);
			int h = Head + lines * Line + Pad;
			// 右边:装备栏 2x4 + 防御/死亡计数下面(顶 90 + 7 行×47.6 左右),小地图在右下 —— 竖着放在这两者中间
			int x = Main.screenWidth - W - 12, y = TopY();
			var sb = Main.spriteBatch;
			var bg = new Rectangle(x, y, W, h);
			sb.Draw(TextureAssets.MagicPixel.Value, bg, new Color(10, 12, 28) * 0.72f);
			// 标题(点它展开/收起)
			var head = new Rectangle(x, y, W, Head);
			bool hover = head.Contains(Main.mouseX, Main.mouseY);
			if (bg.Contains(Main.mouseX, Main.mouseY)) Main.LocalPlayer.mouseInterface = true;
			if (hover && Main.mouseLeft && Main.mouseLeftRelease) { Expanded = !Expanded; Main.mouseLeftRelease = false; }
			string title = $"伤害统计  {secs:0}秒  {(Expanded ? "[收起]" : "[展开]")}";
			ChatManager.DrawColorCodedStringWithShadow(sb, font, title, new Vector2(x + Pad, y + 3), hover ? Color.Yellow : Color.White, 0f, Vector2.Zero, new Vector2(0.8f));
			int yy = y + Head;
			int idx = 0;
			foreach (var (who, r) in rows)
			{
				// 进度条:按打出去最多的那个人的比例
				float frac = r.Dealt / (float)top;
				Color bar = who == Main.myPlayer ? new Color(70, 140, 230) : new Color(220, 120, 60);
				sb.Draw(TextureAssets.MagicPixel.Value, new Rectangle(x + 2, yy + 2, (int)((W - 4) * frac), Line - 4), bar * 0.75f);
				string left = $"{r.Name}";
				string right = $"{Num(r.Dealt)} ({r.Dealt / secs:0}/秒) {r.Dealt * 100 / total}%";
				ChatManager.DrawColorCodedStringWithShadow(sb, font, left, new Vector2(x + Pad, yy + 3), Color.White, 0f, Vector2.Zero, new Vector2(0.75f));
				float rw = font.MeasureString(right).X * 0.75f;
				ChatManager.DrawColorCodedStringWithShadow(sb, font, right, new Vector2(x + W - Pad - rw, yy + 3), Color.White, 0f, Vector2.Zero, new Vector2(0.75f));
				yy += Line;
				if (Expanded)
				{
					string more = $"  小怪 {Num(r.Minion)}  承受 {Num(r.Taken)}  仇恨 {r.AggroTicks / 60f:0}秒";
					ChatManager.DrawColorCodedStringWithShadow(sb, font, more, new Vector2(x + Pad, yy + 3), new Color(200, 200, 200), 0f, Vector2.Zero, new Vector2(0.7f));
					yy += Line;
				}
				idx++;
			}
			return true;
		}
	}

	// 本机打出去的、挨的打
	public class DamageMeterPlayer : ModPlayer
	{
		// 【12-01 清单 25 真根因】tML 1.4.4 的 ModPlayer.OnHitNPC 对近战和弹幕命中都会调(PlayerLoader.OnHitAnything 那条路),
		// 弹幕命中再额外调一次 OnHitNPCWithProj。以前两边都记 → 法杖/弓/鞭子打的伤害全记两遍
		// (测试档单人克眼:dealt 7722,克眼实际掉血 3861,正好两倍)。只在这里记一次
		public override void OnHitNPC(NPC target, NPC.HitInfo hit, int damageDone)
		{
			DamageMeter.NoteHit(Player, target, damageDone);
			if (Player.whoAmI == Main.myPlayer) HuntMode.NoteHit(target);
		}

		public override void OnHurt(Player.HurtInfo info)
		{
			if (Player.whoAmI == Main.myPlayer && DamageMeter.AnyBoss()) DamageMeter.Mine(Player).Taken += info.Damage;
		}
	}
}
