using System.Collections.Generic;
using Terraria;
using Color = Microsoft.Xna.Framework.Color;

namespace AiTerra
{
	// 搭柱子(/pillar):在一列里从脚下那行往上一格格放平台(或方块),共 N 格。
	// 平台挂在下面那块上,人站在地上手够得着(约 6 格)就一直往上放;够不着了就起跳,
	// 空中手更高,按绝对坐标接着放。落地、再跳、再放。
	//
	// 直接按 useItem + 光标,不走 ItemUseCoordinator:这是连续动作不是一格一格的请求。
	//   * 一直按使用键;地图上那格出现我们的方块就把光标上移 —— 方块在挥动周期早期就落地,
	//     看动画不可靠(autoReuse 的物品动画可能永远不回 0,光标就钉死在第一格)。
	//   * 跳着时每帧问一次够不够得着:够得着就放,够不着就等下一跳,绝不悬在空中干等。
	public static class PillarUp
	{
		// 这些字符串就是 /pillar_status 里的 phase 值
		const string PhIdle = "idle", PhAside = "stepaside", PhFill = "fill", PhJump = "jumprise", PhDone = "done";

		const int MaxPhaseFrames = 240;    // 单个相位的硬上限
		// 光标格这么久没往上走 = 这根柱子长不了(够不着、没料、被挡)。落地不清它,
		// 否则跳跃循环每次落地都把计时清零,永远到不了上限(以前就这么空转)
		const int NoProgressFrames = 180;

		static string _phase = PhIdle;
		static string _item = "";
		static int _slot = -1, _tile = -1;
		static int _col;                  // 整趟钉死的那一列
		static int _want, _placed;
		static int _cursor;               // 光标当前那格的行,往上递减
		static int _ground;               // 柱子最底一格(人站的那行)
		static int _phaseTicks;
		static int _cursorSeen, _cursorIdle;
		static bool _landed;              // 脚落过地,底行才可信

		// 头顶不许高过这一行再往下 2 行(-1 不限)。神庙模式搭脚手架时设成上面最低那根刺的行
		public static int CeilingRow = -1;
		public static int Placed => _placed;
		public static string Reason = "";
		// idle running done no_item blocked stuck stopped
		public static string Outcome = "idle";
		public static bool IsRunning => _phase is PhAside or PhFill or PhJump;

		// col < 0:搭在人自己那一列,先让开身子;col >= 0:就搭这一列(比如地基最后一格),
		// 调用方已经把人摆好了,不挪。总之填的时候身子不能压着这一列
		public static bool Start(string itemName, int n, int col, out string why)
		{
			Player me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;
			// 开工时把料请上热键栏一次,整趟都用这个槽,中途不再换来换去
			_slot = PlaceAction.HomeInHotbar(itemName);
			if (_slot < 0) return Refuse(itemName, "no_item", out why);
			Item held = me.inventory[_slot];
			_tile = held is { IsAir: false } ? held.createTile : -1;
			if (_tile < 0) return Refuse(itemName, "not_a_block", out why);

			(_item, _want, _placed) = (itemName, System.Math.Max(1, n), 0);
			_col = col < 0 ? ActExecutor.OriginCx(me) : col;
			_ground = _cursor = ActExecutor.OriginCy(me);
			(_phaseTicks, _cursorSeen, _cursorIdle, _landed) = (0, int.MinValue, 0, false);
			(Outcome, Reason) = ("running", "");
			DiagLog.Write($"[pillar] start {itemName} n={_want} slot={_slot} col={_col} base_y={_ground}");
			_phase = col < 0 ? PhAside : PhFill;
			return true;
		}

		static bool Refuse(string itemName, string code, out string why)
		{
			why = code;
			(Outcome, Reason) = ("no_item", itemName);
			return false;
		}

		public static void Stop()
		{
			_phase = PhIdle;
			Outcome = Outcome == "running" ? "stopped" : Outcome;
		}

		static void Enter(string phase)
		{
			_phase = phase;
			_phaseTicks = 0;
		}

		public static void Tick()
		{
			Player me = Main.LocalPlayer;
			if (!IsRunning) return;
			if (me?.active != true) { Reason = "no_player"; Finish("stuck"); return; }
			_phaseTicks++;

			// 先落地。上一根柱子最后一格是跳着放的,结束时人还在往下掉;这时取底行会取到半空,
			// 柱子就从天上开始搭了。所以等脚着地再定底行
			if (!_landed && me.velocity.Y != 0f)
			{
				if (_phaseTicks <= MaxPhaseFrames) return;
				Reason = "no_landing";
				var where = (x: ActExecutor.OriginCx(me), y: ActExecutor.OriginCy(me));
				Stuck(new Blocker(BlockKind.OutOfReach, where.x, where.y, "落不了地"));
				return;
			}
			if (!_landed)
			{
				_landed = true;
				_cursor = ActExecutor.OriginCy(me);
				_ground = _cursor;
			}

			// 全局无进展保护,不受每跳清零影响
			if (_cursor == _cursorSeen)
			{
				if (++_cursorIdle > NoProgressFrames) { Reason = "unreachable"; Stuck(Diagnose("光标不动")); return; }
			}
			else (_cursorSeen, _cursorIdle) = (_cursor, 0);

			switch (_phase)
			{
				case PhAside: StepAside(me); break;
				case PhFill: Fill(me); break;
				default: Jump(me); break;
			}
		}

		// 站到柱子那一列左边:身子不能压着那一列(方块放不进碰撞箱),又要近到够得着底格
		static void StepAside(Player me)
		{
			int bodyRight = (int)((me.position.X + me.width - 1) / 16f);
			if (_phaseTicks > MaxPhaseFrames) { Reason = "cant_position"; Stuck(Diagnose("站不到位")); return; }
			if (bodyRight >= _col) { me.controlLeft = true; return; }         // 压着或在右边:往左让
			if (bodyRight < _col - 1 && !Reach.CanPlace(me, _col, _ground))    // 离太远够不着底格:往右靠
			{
				me.controlRight = true;
				return;
			}
			Enter(PhFill);
		}

		static void Fill(Player me)
		{
			// 站着够不着了,剩下的跳着放
			if (!Reach.CanPlace(me, _col, _cursor)) { Enter(PhJump); return; }
			if (_phaseTicks > MaxPhaseFrames) { Reason = "fill_stall"; Stuck(Diagnose("填不上")); return; }
			Swing(me);
		}

		static void Jump(Player me)
		{
			bool reach = Reach.CanPlace(me, _col, _cursor);
			// 天花板线(11-20 神庙:顶上一排刺,带翅膀按住跳一路飞上去顶在刺上,每 40 帧扣 25 血被扎死)。
			// 头离 CeilingRow 不到 2 行就松开跳
			bool nearCeiling = CeilingRow >= 0 && (int)(me.position.Y / 16f) <= CeilingRow + 2;
			me.controlJump = !nearCeiling;
			if (_phaseTicks > MaxPhaseFrames) { Reason = "jump_unreached"; Stuck(Diagnose("跳着也够不到")); return; }
			if (reach) { Swing(me); return; }
			// 这一帧够不着:落地了就算一跳结束,重新计这一跳;否则继续上升
			if (me.velocity.Y == 0f && _phaseTicks > 4) _phaseTicks = 0;
		}

		// 瞄准当前格、按使用。地图上那格已经是我们的方块就立刻上移光标(看地图,不看动画)
		static void Swing(Player me)
		{
			Aim(me);
			if (Filled(_cursor) && !Advance()) return;
			if (me.itemTime == 0) me.controlUseItem = true;
		}

		static bool Filled(int row)
		{
			// 这里按整张图的边界(含最外一圈),不用 Predicates.InBounds 那个内缩一圈的口径
			if ((uint)_col >= (uint)Main.maxTilesX || (uint)row >= (uint)Main.maxTilesY) return false;
			var t = Main.tile[_col, row];
			return t.HasTile && t.TileType == _tile;
		}

		static void Aim(Player me)
		{
			if (_slot <= 9) me.selectedItem = _slot;
			Cursor.AimTile(_col, _cursor);
			// 调试用:把光标格涂色,屏幕上一眼看出在瞄哪格。绿 = 已放好,黄 = 还在放
			var tint = Filled(_cursor) ? new Color(0, 255, 0, 200) : new Color(255, 220, 0, 200);
			PathVisSystem.SetTiles(new List<(int, int, Color)> { (_col, _cursor, tint) }, ttlFrames: 6);
		}

		// 记一格,光标上移;够数了收工返回 false
		static bool Advance()
		{
			if (++_placed >= _want) { Finish("done"); return false; }
			_cursor--;
			_phaseTicks = 0;
			return true;
		}

		// 卡住归类:光标格是砖 = 地形(挖);压在自己身子里 = 让开;其余 = 够不着
		static Blocker Diagnose(string detail)
		{
			var kind = BlockKind.OutOfReach;
			Player me = Main.LocalPlayer;
			if (Predicates.IsWall(_col, _cursor)) kind = BlockKind.Terrain;
			else if (me != null && InBody(me, _col, _cursor)) kind = BlockKind.SelfInWay;
			return new Blocker(kind, _col, _cursor, detail);
		}

		static bool InBody(Player me, int x, int y)
		{
			var (left, right) = Predicates.BodyCols(me);
			int feet = ActExecutor.OriginCy(me);
			return x >= left && x <= right && y >= feet - 2 && y <= feet;
		}

		// 卡住只从这里出:Unstick 接手了就清相位计时和无进展计时重来,救不了才收工
		static void Stuck(Blocker b)
		{
			if (Unstick.Handle("pillar", b)) { _phaseTicks = 0; _cursorIdle = 0; return; }
			Finish("stuck");
		}

		static void Finish(string outcome)
		{
			Outcome = outcome;
			_phase = PhDone;
			DiagLog.Write($"[pillar] {outcome} placed={_placed}/{_want} reason={Reason}");
		}

		public static string StatusJson()
		{
			var sb = MotionJson.Head(Outcome, IsRunning)
				.Str("phase", _phase).Str("item", _item)
				.Num("placed", _placed).Num("wanted", _want)
				.Str("reason", Reason)
				.Num("col", _col).Cell("cursor", _col, _cursor);
			return MotionJson.Body(sb, Main.LocalPlayer, "on_ground", pl => pl.velocity.Y == 0f);
		}
	}
}
