using Terraria;

namespace AiTerra
{
	// 「眼睛」的事件通道:每帧(PostUpdateEverything)拿几样人会留意的量和上一帧比,
	// 只有真的变了、而且会影响下一步该干什么时才 PushEvent 叫醒大脑;平时一声不吭,不往 LLM 灌逐帧数据。
	// 报:挨了一下狠的、有新怪进警戒圈、踩进岩浆、血月/日食/入侵开始结束、天亮天黑。
	// 不报:回血、怪走远、时间慢慢流逝。
	public static class PerceptionDiff
	{
		const float RingPx = 16f * 60;   // 警戒圈半径:60 格
		const int BigHit = 8;           // 一帧掉血不到这么多算蹭血/噪声,不报

		// 上一帧看到的东西
		struct Seen
		{
			public int Hp, Threats, Invasion;
			public bool Lava, BloodMoon, Eclipse, Day;
		}

		static Seen _prev;
		static bool _have;   // false = 下一帧只记录不比较

		public static void Reset() { _have = false; }

		public static void Tick()
		{
			var me = Main.LocalPlayer;
			if (me is null || !me.active)
			{
				_have = false;
				return;
			}

			int nearest = ScanThreats(me, out int threats);
			var now = new Seen
			{
				Hp = me.statLife,
				Lava = me.lavaWet,
				Threats = threats,
				BloodMoon = Main.bloodMoon,
				Eclipse = Main.eclipse,
				Invasion = Main.invasionType,
				Day = Main.dayTime,
			};

			// 刚进世界/刚复活的第一帧没有可比的,只建基线
			if (_have) Report(me, _prev, now, nearest);
			_prev = now;
			_have = true;
		}

		// 事件顺序固定:受伤 → 岩浆 → 来怪 → 血月 → 日食 → 入侵 → 天亮/天黑
		static void Report(Player me, in Seen was, in Seen now, int nearest)
		{
			int lost = was.Hp - now.Hp;
			if (lost >= BigHit)
			{
				// 打人的是谁由 Dodge.OnPlayerHurt 在挨打那一刻记下;这里靠血量差发现,会晚 0~2 帧,所以放宽到 3 帧内
				bool fresh = Main.GameUpdateCount - Dodge.LastHurtTick <= 3;
				string by = fresh ? Dodge.LastHurtFrom : "";
				string tail = string.IsNullOrEmpty(by) ? "" : $",\"from\":\"{HttpServerSystem.JsonEscPublic(by)}\"";
				HttpServerSystem.PushEvent("hurt", $"{{\"hp\":{now.Hp},\"max_hp\":{me.statLifeMax2},\"lost\":{lost}{tail}}}");
			}

			if (now.Lava && !was.Lava)
				HttpServerSystem.PushEvent("hazard", "{\"kind\":\"lava\"}");

			// 只看数量变多(有东西冒出来),怪在圈里走动不算
			if (now.Threats > was.Threats)
			{
				var npc = Main.npc[nearest];
				int tiles = (int)(Gap(npc, me) / 16f);
				HttpServerSystem.PushEvent("threat",
					$"{{\"count\":{now.Threats},\"nearest\":\"{HttpServerSystem.JsonEscPublic(npc.FullName)}\",\"dist_tiles\":{tiles}}}");
			}

			if (now.BloodMoon != was.BloodMoon) Toggle("blood_moon", now.BloodMoon);
			if (now.Eclipse != was.Eclipse) Toggle("eclipse", now.Eclipse);
			if (now.Invasion != was.Invasion)
				HttpServerSystem.PushEvent("world_event", $"{{\"event\":\"invasion\",\"type\":{now.Invasion}}}");
			// 天黑意味着刷怪,人会注意到天色变了
			if (now.Day != was.Day)
				HttpServerSystem.PushEvent("world_event", now.Day ? "{\"event\":\"dawn\"}" : "{\"event\":\"dusk\"}");
		}

		static void Toggle(string name, bool on) =>
			HttpServerSystem.PushEvent("world_event", "{\"event\":\"" + name + "\",\"active\":" + (on ? "true" : "false") + "}");

		// 一趟扫完:数警戒圈里的敌对怪,同时记下最近的那只(并列取下标小的)。圈里一只都没有时返回 -1
		static int ScanThreats(Player me, out int count)
		{
			count = 0;
			int best = -1;
			float bestGap = float.MaxValue;
			for (int k = 0; k < Main.maxNPCs; k++)
			{
				var npc = Main.npc[k];
				// 友好的、城镇 NPC、血上限 ≤5 的小动物不算威胁
				if (!npc.active || npc.friendly || npc.townNPC || npc.lifeMax <= 5) continue;
				float gap = Gap(npc, me);
				if (gap <= RingPx) count++;
				if (gap < bestGap) { bestGap = gap; best = k; }
			}
			return best;
		}

		// 两个中心点的直线距离(像素)
		static float Gap(NPC npc, Player me)
		{
			var a = npc.Center;
			var b = me.Center;
			float dx = a.X - b.X;
			float dy = a.Y - b.Y;
			return System.MathF.Sqrt(dx * dx + dy * dy);
		}
	}
}
