using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 按调用方给的顺序一格一格铺背景墙,上一格了结才动下一格。顺序要紧:原版墙的合并/蔓延和放置先后有关,
	// 不能"够得着哪格先放哪格"。
	//
	// 人不挪窝(调用方先把人放到屋里的桌子上之类的位置):站着够得着就放;够不着就按住跳,一进射程就放
	// (从矮家具上放高处的墙要跳一下)。墙可以落在自己身子里,所以不用让位。
	public static class PlaceWalls
	{
		// 一格最多试这么多帧(跳着也够不着、锤不掉),到了就放弃这格、接着下一格,最后报 incomplete
		const int CellBudget = 240;

		public static string Reason = "";

		static bool _on;
		static int _useSlot = -1;
		static int _wantWall = -1;
		static readonly List<(int wx, int wy)> _todo = new();
		static int _at;           // 当前第几格(严格按序)
		static int _done;
		static int _tries;        // 当前格已经试了几帧
		static int _hammer = -1;  // 拆野生墙用的锤子所在快捷栏格(跨趟沿用,失效了再找)

		public static int Placed => _done;
		public static bool IsRunning => _on;
		public static string Outcome = "idle";   // idle running done no_item incomplete stopped

		public static bool Start(string itemName, List<(int, int)> cells, out string why)
		{
			var me = Main.LocalPlayer;
			why = me is null ? "no_player" : "";
			if (me is null) return false;

			_useSlot = PlaceAction.HomeInHotbar(itemName);
			if (_useSlot < 0) return Refuse(out why, "no_item", itemName);
			Item wallItem = me.inventory[_useSlot];
			_wantWall = wallItem is { IsAir: false } ? wallItem.createWall : -1;
			if (_wantWall < 0) return Refuse(out why, "not_a_wall", itemName);

			_todo.Clear();
			foreach (var c in cells) _todo.Add(c);
			_at = _done = _tries = 0;
			_on = true;
			(Outcome, Reason) = ("running", "");
			DiagLog.Write($"[walls] 开工 {itemName} 墙种={_wantWall} 槽{_useSlot} 共{_todo.Count}格");
			return true;
		}

		static bool Refuse(out string why, string code, string itemName)
		{
			why = code;
			(Outcome, Reason) = ("no_item", itemName);
			return false;
		}

		public static void Stop()
		{
			_on = false;
			Outcome = Outcome == "running" ? "stopped" : Outcome;
		}

		// 这格的背景墙就是我们这种。原版蔓延可能顺手铺满邻格,那也没关系:"这格好了"只看这格
		static bool Ours(int col, int row) => Inside(col, row) && Main.tile[col, row].WallType == _wantWall;

		// 这格了结(放上了、算数了、或者放弃了),推进到下一格
		static void NextCell(bool counts)
		{
			if (counts) _done++;
			_at++;
			_tries = 0;
		}

		// 够得着就选中 slot、瞄准、挥;够不着就跳(不按下,会从家具上掉下去),每帧重新量
		static void Swing(Player me, int slot, int col, int row)
		{
			if (Reach.CanPlace(me, col, row))
			{
				me.selectedItem = slot;
				Cursor.AimTile(col, row);
				me.controlUseItem |= me.itemTime == 0;
			}
			else me.controlJump = true;
		}

		public static void Tick()
		{
			if (!_on) return;
			var me = Main.LocalPlayer;
			if (me is not { active: true })
			{
				Reason = "no_player";
				Outcome = "incomplete";
				_on = false;
				return;
			}

			if (_at >= _todo.Count)
			{
				Outcome = _done >= _todo.Count ? "done" : "incomplete";
				_on = false;
				DiagLog.Write($"[walls] 收工 {Outcome} 放上 {_done}/{_todo.Count}");
				return;
			}

			var (col, row) = _todo[_at];
			// 已经是我们的墙(自己放的,或者前面那格蔓延过来的):计数、按序前进
			if (Ours(col, row)) { NextCell(true); return; }

			ushort present = Main.tile[col, row].WallType;
			if (present == 0 || present == _wantWall)
			{
				if (++_tries > CellBudget)
				{
					// 跳着也放不上:跳过这格(最后报 incomplete),别卡死;顺序照样守住,只在真放弃后才往下走
					DiagLog.Write($"[walls] 第{_at}格 ({col},{row}) 够不着,跳过");
					NextCell(false);
					return;
				}
				Swing(me, _useSlot, col, row);
				return;
			}

			// 【这格已经有别的墙】(11-06 主播:盖房不拆原有背景墙,可野生墙上放不了我们的墙、也不算合格房屋墙)。
			// 别人放的房屋墙直接算数;野生墙先锤掉,空了下一帧再放我们的
			if (Main.wallHouse[present]) { NextCell(true); return; }
			if (!HammerStillThere(me)) _hammer = FindHammer(me);
			if (_hammer < 0)
			{
				DiagLog.Write($"[walls] ({col},{row}) 是野生墙 {present},身上没锤子拆不了,跳过");
				Reason = "野生墙要锤子拆";
				NextCell(false);
				return;
			}
			if (++_tries > CellBudget)
			{
				DiagLog.Write($"[walls] ({col},{row}) 野生墙 {present} 锤不掉,跳过");
				NextCell(false);
				return;
			}
			Swing(me, _hammer, col, row);
			if (_tries == 1 && Reach.CanPlace(me, col, row)) DiagLog.Write($"[walls] ({col},{row}) 是野生墙 {present},先锤掉");
		}

		static bool HammerStillThere(Player me) => _hammer >= 0 && me.inventory[_hammer] is { hammer: > 0 };

		// 身上锤力最高的锤子(一样高取靠前的),换上快捷栏(选中只认 0~9)
		static int FindHammer(Player me)
		{
			Item best = null;
			foreach (Item it in me.inventory)
			{
				if (it == null || it.IsAir || it.hammer <= 0) continue;
				if (best == null || it.hammer > best.hammer) best = it;
			}
			return best == null ? -1 : PlaceAction.HomeInHotbar(best.type.ToString());
		}

		public static string StatusJson()
		{
			var me = Main.LocalPlayer;
			var j = new StringBuilder();
			j.Append($"{{\"outcome\":\"{Outcome}\",\"running\":{(_on ? "true" : "false")}");
			j.Append($",\"placed\":{_done},\"cells\":{_todo.Count},\"i\":{_at},\"reason\":\"{Reason}\"");
			if (_at < _todo.Count) j.Append($",\"current\":[{_todo[_at].wx},{_todo[_at].wy}]");
			if (me != null) j.Append($",\"origin\":[{ActExecutor.OriginCx(me)},{ActExecutor.OriginCy(me)}]");
			return j.Append('}').ToString();
		}

		static bool Inside(int col, int row) => (uint)col < (uint)Main.maxTilesX && (uint)row < (uint)Main.maxTilesY;
	}
}
