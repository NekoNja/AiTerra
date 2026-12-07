using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 回城:魔镜、冰雪镜、手机、贝壳电话,最后才用回忆药水。
	// 原版镜子要举 90 帧、举到一半才传送,这期间手被换走就白举了。以前靠 tb_hold + /control use_item,
	// 自动战斗每帧换回武器,怪一多根本举不完,失败了也没人再按一次(1103 直播"掏了魔镜又没走",一分钟后才传走)。
	// 所以这里:
	//   - 举着的时候 Use 归这里,Combat 和 FightCoordinator 看到 HoldsHand 就不换手。走位照常躲
	//   - 判据是人真被传走了(一帧挪很远,或者站到出生点旁边),不是键按下去了
	//   - 一次没传走就隔一会儿再来,最多 MaxTries 次
	public static class Recall
	{
		const string Owner = "recall";
		const int DefaultTries = 5, MaxTries = 20;
		// 一次最多等这么久:镜子举 90 帧,前面还要等手上那一下挥完
		const int AttemptTicks = 180;
		const int RetryGapTicks = 20;
		// 一帧挪这么远就是传送了。冲刺鞋一帧也就几格
		const float TeleportPx = 25 * 16f;
		const int HomeCells = 6;

		static readonly int[] Tools = { ItemID.MagicMirror, ItemID.IceMirror, ItemID.CellPhone, ItemID.Shellphone, ItemID.RecallPotion };

		enum Ph { Idle, Use, Gap, Done }
		static Ph _ph = Ph.Idle;
		static int _tries, _maxTries, _ticks, _slot, _item;
		static bool _swung;
		static Vector2 _last;
		static string _why = "";

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Use or Ph.Gap;
		public static bool HoldsHand => _ph == Ph.Use;

		public static bool Start(int tries, out string why, bool halt = true)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (FindTool(p) < 0) { why = "no_recall_item"; return false; }

			// 回城就是不干手上的活了。战斗不停,Halt 本来也不碰它
			// 寻路顺路回城(MirrorRoute)时不停别的:发起寻路的任务还要接着用
			if (halt) Halt.All();
			_maxTries = System.Math.Clamp(tries <= 0 ? DefaultTries : tries, 1, MaxTries);
			_tries = 0;
			_last = p.Center;
			Outcome = "running";
			Reason = "";
			if (AtHome(p)) { Finish("done", "already_home"); return true; }
			DiagLog.Write($"[recall] 开始回城 最多{_maxTries}次");
			Begin(p);
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why);
		}

		static void Begin(Player p)
		{
			_tries++;
			_ticks = 0;
			_swung = false;
			_why = "";
			_ph = Ph.Use;
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome;
			if (outcome == "done") LastDoneTick = Main.GameUpdateCount;
			Reason = reason;
			_ph = Ph.Done;
			AxisLock.Release(Owner);
			var p = Main.LocalPlayer;
			if (p != null) p.controlUseItem = false;
			DiagLog.Write($"[recall] 结束 {outcome} {reason} 试了{_tries}次");
			CombatLog.Note("recall", $"{outcome} {reason} 试了{_tries}次");
		}

		// 每帧在 SetControls 里调,排在 Combat 前面。只写换手和按键,不碰走位
		public static void Tick(Player p)
		{
			if (!IsRunning) return;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }

			// 传走了。镜子、药水都走原版 Spawn,人一帧之内换位置
			bool jumped = Vector2.Distance(p.Center, _last) > TeleportPx;
			_last = p.Center;
			if (jumped || _swung && AtHome(p)) { Finish("done", $"第{_tries}次传走了"); return; }

			if (_ph == Ph.Gap)
			{
				if (++_ticks >= RetryGapTicks) Begin(p);
				return;
			}

			if (++_ticks > AttemptTicks || _swung && p.itemAnimation == 0)
			{
				string why = _why.Length > 0 ? _why : _swung ? "举完了没传走" : "一直没举起来";
				DiagLog.Write($"[recall] 第{_tries}次没成:{why}");
				if (_tries >= _maxTries) { Finish("failed", $"{_maxTries}次都没传走,最后一次:{why}"); return; }
				AxisLock.Release(Owner);
				_ph = Ph.Gap;
				_ticks = 0;
				return;
			}

			// 手上别的东西还在挥:等它挥完再换,半路换手原版也是白挥
			if (p.itemAnimation > 0 && p.HeldItem?.type != _item) { _why = "等手上那一下挥完"; return; }
			if (p.CCed || p.noItems) { _why = "被定身或缴械"; return; }

			if (!AxisLock.Has(Owner, Ax.Use))
			{
				// 抢过来:这一下比打怪要紧,怪多正是要回城的时候
				string holder = AxisLock.Held(Ax.Use);
				if (holder.Length > 0) AxisLock.Release(holder);
				if (!AxisLock.Take(Owner, Ax.Use, () => HoldsHand)) { _why = $"抢不到手 {AxisLock.Dump()}"; return; }
			}

			if (p.itemAnimation > 0)
			{
				// 举着呢,别松手也别换手
				_swung = true;
				p.selectedItem = _slot;
				return;
			}

			int from = FindTool(p);
			if (from < 0) { Finish("failed", "no_recall_item"); return; }
			_slot = PlaceAction.HomeSlot(from);
			_item = p.inventory[_slot].type;
			p.selectedItem = _slot;
			// 不连发的物品要先松开再按,原版才认是新的一次。隔帧按一下
			p.controlUseItem = _ticks % 2 == 1;
		}

		// 能反复用的先用,药水留着
		static int FindTool(Player p)
		{
			foreach (int type in Tools)
				for (int i = 0; i < 50 && i < p.inventory.Length; i++)
					if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) return i;
			return -1;
		}

		// 不消耗的回城工具(赶路不拿回忆药水)
		// 最近一次回城成功是哪一帧(NurseRetreat.HoldRegroup:刚回城那一阵别被追 boss 的传送拽回去)
		public static uint LastDoneTick;
		public static bool HasTool(Player p) => FindTool(p) >= 0;

		// 四种能无限回城的:魔镜、冰雪镜、手机、贝壳电话(回忆药水不算,那是消耗品)
		static bool IsMirror(Item it) => it.type switch
		{
			ItemID.MagicMirror or ItemID.IceMirror or ItemID.CellPhone or ItemID.Shellphone => true,
			_ => false,
		};

		public static bool HasMirror(Player p) => PackScan.Has(p, IsMirror);

		public static Vector2 HomeWorld(Player p)
		{
			int hx = p.SpawnX >= 0 ? p.SpawnX : Main.spawnTileX, hy = p.SpawnY >= 0 ? p.SpawnY : Main.spawnTileY;
			return new Vector2(hx * 16f + 8f, hy * 16f - 8f);
		}

		static bool AtHome(Player p)
		{
			// 【床收走了不算到家】(12-04 克日记:主播把地狱的床收了(spawn_invalid),克第一次 /recall 回 already_home——
			// SpawnX/SpawnY 还记着那张床,人就站在床边,判成"已经在重生点"不传送,血掉到 106 才第二次传回家)。
			// 原版 SpawnX/Y 要等复活/用镜子(Player.Spawn → CheckSpawn)才清掉,这之前一直是旧床。床那一格现在不是床(或者联机没同步到看不见)
			// 就不说到家了,照常举镜子:床没了原版本来就传世界出生点;床其实还在,原地传一下也不亏。
			// 不直接调 Player.CheckSpawn:床被挡住时它会往聊天框打"床被挡住"
			bool bed = p.SpawnX >= 0 && p.SpawnY >= 0;
			if (bed && !BedStands(p.SpawnX, p.SpawnY)) return false;
			int hx = bed ? p.SpawnX : Main.spawnTileX, hy = bed ? p.SpawnY : Main.spawnTileY;
			return System.Math.Abs(p.Center.X / 16f - hx) <= HomeCells && System.Math.Abs(p.Bottom.Y / 16f - hy) <= HomeCells;
		}

		static bool BedStands(int x, int y) =>
			x >= 10 && x < Main.maxTilesX - 10 && y >= 10 && y < Main.maxTilesY - 10
			&& Main.tile[x, y - 1].HasTile && TileID.Sets.IsValidSpawnPoint[Main.tile[x, y - 1].TileType];

		// 【床不在家附近要提醒】(12-04 #50:克的床在平台 2 (938,449),家在 (3224,431),/recall 回的是床,之后 home_stash 还要走 2286 列;
		// 死了复活也离队友很远)。回城 = 回重生点(床,没设床就是世界出生点),这里只提示,不自动挪床。
		// 家按 HomeStash.HomeTile 定(兴趣点「家」→ 城镇 NPC 最多的一片 → 世界出生点);床离家超过 BedFarCells 格就报
		const int BedFarCells = 300;
		public static string BedWarningJson(Player p)
		{
			if (p == null || !p.active) return "";
			bool bed = p.SpawnX >= 0 && p.SpawnY >= 0;
			int sx = bed ? p.SpawnX : Main.spawnTileX, sy = bed ? p.SpawnY : Main.spawnTileY;
			var home = HomeStash.HomeTile(p, out string src);
			int far = (int)System.Math.Sqrt((double)(sx - home.x) * (sx - home.x) + (double)(sy - home.y) * (sy - home.y));
			if (far <= BedFarCells) return "";
			string what = bed ? "床" : "重生点(世界出生点)";
			string warn = $"{what}不在家附近:{what}({sx},{sy}) 家({home.x},{home.y})({src}),隔 {far} 格。回城和死了复活都回{what}" + (bed ? ",打完 boss 记得把床挪回家" : "");
			return ",\"bed_far_from_home\":true,\"spawn\":[" + sx + "," + sy + "],\"spawn_is_bed\":" + (bed ? "true" : "false") + ",\"home\":[" + home.x + "," + home.y + "],\"bed_home_dist\":" + far
				+ ",\"bed_warning\":\"" + HttpServerSystem.JsonEscPublic(warn) + "\"";
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"tries\":").Append(_tries)
			  .Append(",\"max_tries\":").Append(_maxTries)
			  .Append(",\"waiting_on\":\"").Append(HttpServerSystem.JsonEscPublic(_why)).Append('"')
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"')
			  .Append(BedWarningJson(Main.LocalPlayer))   // 12-04 #50:床离家超过 300 格才有这几项
			  .Append('}');
			return sb.ToString();
		}
	}
}
