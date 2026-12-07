using System.Text;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;

namespace AiTerra
{
	// 【右键这一格】/tile_use(11-09 直播:/interact 只会开箱,神庙祭坛回 no_chest,石头人是主播手动右键召的)。
	// 通用做法:够不着先走过去(寻路的 Interact 模式,只走到够得着),光标对准那一格,按一下右键(controlUseTile),
	// 走原版 Player.TileInteractionsCheck → TileInteractionsUse,门、拉杆、祭坛、床、晶塔之类原版怎么反应就怎么反应。
	// 按之前先松一帧:原版要 releaseUseTile(上一帧没按着)才认这一下。
	// 丛林蜥蜴祭坛 237(11-10 核对 IL,TileInteractionsUse):场上没有石头人 245、困难模式、打过世纪之花、
	// 背包 58 格里有丛林蜥蜴电池 1293 → 扣一个电池、召石头人。缺哪条这里先说清楚,不白走一趟
	public static class TileUse
	{
		const string Log = "[tile_use]";
		const int PressFrames = 2;
		const int CheckFrames = 45;

		enum Ph { Idle, Walk, Release, Press, Check, Done, Traps }
		static Ph _ph = Ph.Idle;
		static int _x, _y, _frames, _batteries0;
		static ushort _type;
		static uint _deadline;
		static bool _golemBefore;
		// 右键床:这张床对应的重生点、按之前的重生点、结果(set / already / removed / sleeping / not_set / "")
		static int _bedSX = -1, _bedSY = -1, _spawn0X = -1, _spawn0Y = -1;
		static string _spawnResult = "";
		const int BedCheckFrames = 6;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsBed => _type == TileID.Beds && _ph != Ph.Idle;
		public static bool IsRunning => _ph is Ph.Walk or Ph.Release or Ph.Press or Ph.Check or Ph.Traps;

		public static bool Start(int x, int y, int seconds, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (!Predicates.InBounds(x, y) || !Main.tile[x, y].HasTile) { why = $"no_tile(({x},{y}) 这一格是空的)"; return false; }
			_type = Main.tile[x, y].TileType;
			if (_type == TileID.LihzahrdAltar)
			{
				if (NPC.AnyNPCs(NPCID.Golem)) { why = "golem_alive(石头人已经在场)"; return false; }
				if (!Main.hardMode || !NPC.downedPlantBoss) { why = "plantera_not_downed(要先打过世纪之花,祭坛才认电池)"; return false; }
				if (Count(p, ItemID.LihzahrdPowerCell) <= 0) { why = "no_power_cell(背包里没有丛林蜥蜴电池)"; return false; }
			}
			if (IsRunning) Finish("stopped", "重新开始");
			// 11-30 bug 15:右键床 = 设重生点。点床头那半边是睡觉,挪到床尾那半边;已经是重生点就不按(再按一次原版会取消)
			_spawnResult = "";
			if (_type == TileID.Beds)
			{
				if (SpawnPoint.FootTile(x, y, out int fx, out _) && fx != x) { DiagLog.Write($"{Log} ({x},{y}) 是床头那半边(点了是睡觉),挪到床尾 ({fx},{y}) 设重生点"); x = fx; }
				SpawnPoint.OfBed(x, y, out _bedSX, out _bedSY);
				_spawn0X = p.SpawnX; _spawn0Y = p.SpawnY;
				if (p.SpawnX == _bedSX && p.SpawnY == _bedSY)
				{
					_x = x; _y = y; _spawnResult = "already";
					Finish("done", $"spawn_already(重生点本来就是这张床 ({_bedSX},{_bedSY}),没按:再右键一次原版会把重生点取消)");
					return true;
				}
			}
			_x = x; _y = y; _frames = 0;
			_batteries0 = Count(p, ItemID.LihzahrdPowerCell);
			_golemBefore = NPC.AnyNPCs(NPCID.Golem);
			_deadline = Main.GameUpdateCount + (uint)(System.Math.Clamp(seconds <= 0 ? 60 : seconds, 5, 600) * 60);
			Outcome = "running"; Reason = "";
			// 【召石巨人前先把祭坛房的陷阱清掉】(主播 11-10:"场地也是一个很大问题,你先把陷阱都挖了吧")。
			// 实测:房里 11 根木尖刺、2 块压力板没清时,走位同时要算 13~25 个威胁,30 tick 里常常一个安全的走法都没有,30~75 秒死;
			// 清掉以后威胁 2~11 个,同样的走位撑到 102 秒、头一分钟只挨 9 下
			if (_type == TileID.LihzahrdAltar && Harvest.StartTraps(GolemTrapRadius, out _, rows: GolemTrapRows))
			{
				_ph = Ph.Traps;
				DiagLog.Write($"{Log} 先清祭坛房的陷阱(半径 {GolemTrapRadius}、上下 {GolemTrapRows} 行),清完再召");
			}
			else if (InRange(p)) _ph = Ph.Release;
			else
			{
				RecedingNav.Start(x, y, RecedingNav.Mode.Interact);
				_ph = Ph.Walk;
			}
			DiagLog.Write($"{Log} 右键 ({x},{y}) {MineTable.TileName(_type)}({_type}){(_ph == Ph.Walk ? " 先走过去" : "")}");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
			DiagLog.Write($"{Log} 结束 {outcome} {reason}");
		}

		// 右键床之后:按前后 SpawnX/Y 比,照实说设上没有、没设上为什么
		static void BedResult(Player p)
		{
			if (p.SpawnX == _bedSX && p.SpawnY == _bedSY && _bedSX >= 0)
			{
				_spawnResult = "set";
				Finish("done", $"spawn_set(重生点已设在 ({_bedSX},{_bedSY}),死了在这张床复活)");
				return;
			}
			if (p.SpawnX < 0 && _spawn0X >= 0)
			{
				_spawnResult = "removed";
				Finish("failed", $"spawn_removed(重生点被取消了,原来在 ({_spawn0X},{_spawn0Y}),现在死了回世界出生点 ({Main.spawnTileX},{Main.spawnTileY});再右键一次这张床就设上)");
				return;
			}
			if (p.sleeping.isSleeping)
			{
				_spawnResult = "sleeping";
				Finish("failed", "spawn_not_set(躺下睡觉了,没设重生点:点到了床头那半边。起来后再发一次 /tile_use 点床尾)");
				return;
			}
			_spawnResult = "not_set";
			string why;
			if (_bedSX < 0) why = "认不出这张床";
			else if (SpawnPoint.Obstructed(_bedSX, _bedSY)) why = "床被挡住:床上方 3×3 格里有实心块,挖掉再设";
			else if (!WorldGen.StartRoomCheck(_bedSX, _bedSY - 1)) why = $"房子不合格:床要在合格的房屋里(背景墙铺满不漏、有门或平台出口、有光源、有桌子和椅子、大小够),可以 /room_check {{\"x\":{_bedSX},\"y\":{_bedSY - 2}}} 看缺什么";
			else why = "原因不明(房子和床看着都没问题;可能按的时候没对准或被打断),再发一次";
			Finish("failed", $"spawn_not_set(没设上,重生点还是:{SpawnPoint.Text(p)}。原因:{why})");
		}

		static bool InRange(Player p) => p.IsInTileInteractionRange(_x, _y, TileReachCheckSettings.Simple);

		static int Count(Player p, int type)
		{
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) n += p.inventory[i].stack;
			return n;
		}

		// 【石巨人在祭坛房里打】(11-10 测试:没有场地框,走位顺着上面的通道一路退出去 80 格,进了神庙走廊,
		// 65 秒被打死,16 次受击里 14 次是走廊里的小怪)。召出来以后按祭坛房的大小开一个场地框:
		// 祭坛那一行往左右量到墙,往上量到顶;站位取房间中间。石巨人没了就关
		static bool _golemSite;
		const int RoomScanCols = 80, RoomScanRows = 60;
		const int GolemTrapRadius = 45, GolemTrapRows = 40;

		static void GolemRoom(Player p)
		{
			int floor = _y;
			while (floor < Main.maxTilesY - 10 && !(Predicates.IsWall(_x, floor) && Main.tile[_x, floor].TileType != TileID.LihzahrdAltar)) floor++;
			int feet = floor - 1, body = feet - 1;
			int left = _x, right = _x, top = body;
			while (_x - left < RoomScanCols && !Predicates.IsWall(left - 1, body)) left--;
			while (right - _x < RoomScanCols && !Predicates.IsWall(right + 1, body)) right++;
			int mid = (left + right) / 2;
			while (body - top < RoomScanRows && !Predicates.IsWall(mid, top - 1)) top--;
			// gap 给 20:框按整个房间矩形开(给 10 的话框是站位左右 20 格、上下 15 格,中心正好是石巨人站的地方,人一直被挤在框边上和框外)
			Dodge.SetSite("神庙祭坛房", mid, feet, floor, -1, left, right, top, gap: 20);
			_golemSite = true;
			Dodge.RoomLock(true);
			DiagLog.Write($"{Log} 祭坛房 x{left}..{right} 顶{top} 地面{floor}({right - left + 1}×{floor - top} 格),场地框开在中间 ({mid},{feet})");
		}

		// 松键、按右键那几帧光标要一直对着这一格,Combat 不许瞄别处、不许开火
		public static bool HoldsCursor => IsRunning && (_ph == Ph.Release || _ph == Ph.Press);

		// 每帧在 SetControls 里调(同 Clentaminate)
		public static void Tick(Player p)
		{
			if (_golemSite && !NPC.AnyNPCs(NPCID.Golem)) { _golemSite = false; Dodge.RoomLock(false); if (Dodge.SiteName == "神庙祭坛房") Dodge.ClearSite("石巨人没了"); }
			if (!IsRunning || p == null || !p.active) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			if (Main.GameUpdateCount >= _deadline) { if (_ph == Ph.Walk) RecedingNav.Stop(); Finish("failed", "time_up"); return; }
			if (_ph != Ph.Check && (!Main.tile[_x, _y].HasTile || Main.tile[_x, _y].TileType != _type)) { Finish("failed", "那一格的东西没了"); return; }

			switch (_ph)
			{
				case Ph.Traps:
					if (Harvest.IsRunning) return;
					if (InRange(p)) { _ph = Ph.Release; _frames = 0; }
					else { RecedingNav.Start(_x, _y, RecedingNav.Mode.Interact); _ph = Ph.Walk; }
					return;
				case Ph.Walk:
					if (p.velocity.Y == 0f && InRange(p)) { RecedingNav.Stop(); _ph = Ph.Release; _frames = 0; return; }
					if (RecedingNav.Active) return;
					if (!InRange(p)) { Finish("failed", $"走不到够得着的地方:{RecedingNav.LastStop}"); return; }
					_ph = Ph.Release; _frames = 0;
					return;
				case Ph.Release:
					p.controlUseTile = false;
					Cursor.AimTile(_x, _y);
					if (++_frames >= 2) { _ph = Ph.Press; _frames = 0; }
					return;
				case Ph.Press:
					if (!InRange(p)) { Finish("failed", "按的时候够不着了(被打退?)再发一次"); return; }
					Cursor.AimTile(_x, _y);
					p.controlUseTile = true;
					if (++_frames >= PressFrames) { _ph = Ph.Check; _frames = 0; }
					return;
				case Ph.Check:
					p.controlUseTile = false;
					if (_type == TileID.LihzahrdAltar)
					{
						// 11-27 克:以前写死"电池扣了 1 个",「更好的体验」召唤物不消耗时电池其实还在(/have 1293 还是 1),克以为用掉了跑去神庙刷电池。
						// 改成数按之前和现在的电池,照实说扣没扣
						if (!_golemBefore && NPC.AnyNPCs(NPCID.Golem))
						{
							GolemRoom(p);
							int batNow = Count(p, ItemID.LihzahrdPowerCell), batUsed = _batteries0 - batNow;
							Finish("done", "summoned_golem(石头人出来了," + (batUsed > 0 ? $"电池扣了 {batUsed} 个,还剩 {batNow} 个" : $"电池没扣,还是 {batNow} 个(「更好的体验」召唤物不消耗这类)") + ")");
							return;
						}
						if (++_frames >= CheckFrames)
							Finish("failed", Count(p, ItemID.LihzahrdPowerCell) < _batteries0 ? "电池扣了但没看到石头人" : "按了右键,祭坛没反应");
						return;
					}
					if (_type == TileID.Beds)
					{
						// 原版在按下那一帧的 TileInteractionsUse 里就改了 SpawnX/Y;多等几帧再比
						if (++_frames < BedCheckFrames) return;
						BedResult(p);
						return;
					}
					Finish("done", "pressed(右键按过了,这种物件的效果自己看状态确认)");
					return;
			}
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"done\":").Append(Outcome == "done" ? "true" : "false")
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"tile\":[").Append(_x).Append(',').Append(_y).Append(']')
			  .Append(",\"tile_type\":").Append(_type)
			  .Append(",\"tile_name\":\"").Append(HttpServerSystem.JsonEscPublic(_ph == Ph.Idle ? "" : MineTable.TileName(_type))).Append('"')
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"');
			if (_type == TileID.Beds && _ph != Ph.Idle)
			{
				var p = Main.LocalPlayer;
				sb.Append(",\"spawn_set\":").Append(_spawnResult == "set" || _spawnResult == "already" ? "true" : "false")
				  .Append(",\"spawn_result\":\"").Append(_spawnResult).Append('"');
				if (p != null) sb.Append(",\"spawn\":").Append(SpawnPoint.Json(p));
			}
			sb.Append('}');
			return sb.ToString();
		}
	}

	// 【重生点】(11-30 传奇档 bug 15:/tile_use 右键床只回 pressed,/state 里也看不到重生点,鱼和克都是死一次才确认)。
	// 原版(tML 1.4.4.9 反编译 Player.cs:30993~31045,右键床 79):
	//   · 点在床「床头那半边」(IsHoveringOverABottomSideOfABed=false)是躺下睡觉,不设重生点;点「床尾那半边」才设
	//   · 床尾点下去:这张床已经是重生点 → RemoveSpawn(取消!);否则 CheckSpawn 过了 → ChangeSpawn
	//   · CheckSpawn:床上方 3×3 不能有实心块(「床被挡住」),WorldGen.StartRoomCheck 要过(合格房屋:墙、门、光源、桌椅、够大)
	//   · SpawnX/SpawnY = -1 表示没设床,死了回世界出生点 (Main.spawnTileX, spawnTileY)
	// 重生点存在玩家身上(每个世界一条),右键哪张床都行,不认「谁的床」
	public static class SpawnPoint
	{
		// 这张床设成重生点时 SpawnX/SpawnY 会是多少(照原版那段算)。不是床返回 false
		public static bool OfBed(int x, int y, out int sx, out int sy)
		{
			sx = sy = -1;
			if (!Predicates.InBounds(x, y)) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile || t.TileType != TileID.Beds) return false;
			sx = x - t.TileFrameX / 18 + (t.TileFrameX >= 72 ? 5 : 2);
			sy = y - (t.TileFrameY / 18) % 2 + 2;
			return true;
		}

		// 同一张床上、点下去会设重生点(床尾那半边)的一格:离 (x,y) 最近的。找不到返回 false
		public static bool FootTile(int x, int y, out int fx, out int fy)
		{
			fx = x; fy = y;
			if (!OfBed(x, y, out int sx, out int sy)) return false;
			for (int d = 0; d <= 3; d++)
				foreach (int cx in d == 0 ? new[] { x } : new[] { x - d, x + d })
				{
					if (!OfBed(cx, y, out int sx2, out int sy2) || sx2 != sx || sy2 != sy) continue;
					if (Player.IsHoveringOverABottomSideOfABed(cx, y)) { fx = cx; return true; }
				}
			return false;
		}

		static bool BedAt(int sx, int sy) =>
			Predicates.InBounds(sx, sy - 1) && Main.tile[sx, sy - 1].HasTile && TileID.Sets.IsValidSpawnPoint[Main.tile[sx, sy - 1].TileType];

		// 床上方 3×3 被实心块挡住(原版 CheckSpawn_Internal 第二段,这里不弹聊天提示)
		public static bool Obstructed(int sx, int sy)
		{
			for (int i = sx - 1; i <= sx + 1; i++)
				for (int j = sy - 3; j < sy; j++)
				{
					if (!Predicates.InBounds(i, j)) return true;
					var t = Main.tile[i, j];
					if (t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) return true;
				}
			return false;
		}

		// 【世界出生点旁边有床】(12-02 鱼16/K18:克进服 /state 写"没设床",人却出生在雪地床 (3619,785) 旁边,看着像重生点字段乱了。
		// /state 每次现读 SpawnX/Y,不是缓存;更像是那张床就在世界出生点边上 —— 没设成重生点、死了回世界出生点,看起来也在床边)。
		// 没设床时顺手查世界出生点 BedNearCells 格内有没有床,有就写清楚"那张床没设成重生点"
		const int BedNearCells = 30;
		public static (int x, int y, int d)? BedNearWorldSpawn()
		{
			int sx = Main.spawnTileX, sy = Main.spawnTileY;
			(int, int, int)? best = null;
			for (int x = System.Math.Max(5, sx - BedNearCells); x <= System.Math.Min(Main.maxTilesX - 6, sx + BedNearCells); x++)
				for (int y = System.Math.Max(5, sy - BedNearCells); y <= System.Math.Min(Main.maxTilesY - 6, sy + BedNearCells); y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || !TileID.Sets.IsValidSpawnPoint[t.TileType]) continue;
					// 床 4×2:换成"站在床上设重生点"那一格(和 Player.SpawnX/Y 一个口径:左下角往右 1、下面一行)
					int ox = x - t.TileFrameX % 72 / 18, oy = y - t.TileFrameY % 36 / 18 + 1;
					int d = System.Math.Max(System.Math.Abs(ox + 1 - sx), System.Math.Abs(oy + 1 - sy));
					if (best == null || d < best.Value.Item3) best = (ox + 1, oy + 1, d);
				}
			return best;
		}

		public static string Text(Player p)
		{
			if (p.SpawnX < 0 || p.SpawnY < 0)
			{
				string bed = BedNearWorldSpawn() is (int bx, int by, int bd) ? $";世界出生点旁 {bd} 格有床 ({bx},{by}),但没设成重生点(要设就 /tile_use 那张床)" : "";
				return $"没设床,死了回世界出生点 ({Main.spawnTileX},{Main.spawnTileY}){bed}";
			}
			return BedAt(p.SpawnX, p.SpawnY) ? $"床 ({p.SpawnX},{p.SpawnY})"
				: $"记着床 ({p.SpawnX},{p.SpawnY}),但那里已经没有床了,死了会回世界出生点 ({Main.spawnTileX},{Main.spawnTileY})";
		}

		public static string Json(Player p)
		{
			bool bed = p.SpawnX >= 0 && p.SpawnY >= 0;
			bool ok = bed && BedAt(p.SpawnX, p.SpawnY);
			return "{\"x\":" + (bed ? p.SpawnX : Main.spawnTileX) + ",\"y\":" + (bed ? p.SpawnY : Main.spawnTileY)
				+ ",\"bed\":" + (bed ? "true" : "false") + ",\"bed_ok\":" + (ok ? "true" : "false")
				+ ",\"world_spawn\":[" + Main.spawnTileX + "," + Main.spawnTileY + "]"
				+ ",\"text\":\"" + HttpServerSystem.JsonEscPublic(Text(p)) + "\"}";
		}
	}
}

namespace AiTerra
{
	// 12-02 鱼16/K18:进世界时把重生点记进日志(SpawnX/Y、玩家文件里这个世界存的那条、床还在不在、世界出生点、旁边的床),
	// 下次"开播时重生点变回世界出生点"能直接对日志。原版进世界 Player.Spawn → FindSpawn 读 spX/spY(按世界名+世界 id 存),
	// CheckSpawn 不过(那里没床/床上面被挡)就把 SpawnX/Y 置 -1;联机客户端刚进服时床那块地图可能还没下来,也会被这里清掉
	public sealed class SpawnLogPlayer : Terraria.ModLoader.ModPlayer
	{
		public override void OnEnterWorld()
		{
			if (Player.whoAmI != Main.myPlayer) return;
			try
			{
				var p = Player;
				int saved = -1;
				for (int i = 0; i < 200 && p.spN[i] != null; i++)
					if (p.spN[i] == Main.worldName && p.spI[i] == Main.worldID) { saved = i; break; }
				string file = saved >= 0 ? $"({p.spX[saved]},{p.spY[saved]})" : "没有";
				// 不调原版 CheckSpawn(被挡时会往聊天里发"床被挡住"),只看床还在不在、上方 3×3 有没有被挡;原版另外还要床在合格的房间里(StartRoomCheck)
				int fx = saved >= 0 ? p.spX[saved] : -1, fy = saved >= 0 ? p.spY[saved] : -1;
				bool bedThere = saved >= 0 && fy > 1 && WorldGen.InWorld(fx, fy - 1, 10) && Main.tile[fx, fy - 1].HasTile && TileID.Sets.IsValidSpawnPoint[Main.tile[fx, fy - 1].TileType];
				bool chk = bedThere && !SpawnPoint.Obstructed(fx, fy);
				string near = SpawnPoint.BedNearWorldSpawn() is (int bx, int by, int bd) ? $"({bx},{by}) 离世界出生点 {bd} 格" : "30 格内没有";
				DiagLog.Write($"[spawn] 进世界「{Main.worldName}」#{Main.worldID}:SpawnX/Y=({p.SpawnX},{p.SpawnY}),玩家文件里这个世界的重生点={file}"
					+ (saved >= 0 ? $"(床{(bedThere ? (chk ? "在、上方没挡" : "在、但上方被挡") : "不在(或那块地图还没下来)")};原版另外要床在合格的房间里,不合格进世界时 SpawnX/Y 会被清成 -1)" : "")
					+ $",世界出生点=({Main.spawnTileX},{Main.spawnTileY}),世界出生点旁的床:{near};/state 写:{SpawnPoint.Text(p)}");
			}
			catch (System.Exception e) { DiagLog.Write("[spawn] 进世界记重生点出错:" + e.Message); }
		}
	}
}
