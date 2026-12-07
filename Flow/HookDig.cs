using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【钩爪挂住后挖掘】(11-14 主播:"钩爪勾住物体后挖掘")。头顶是天花板(空岛底、洞顶),绳不够或不想搭绳时:
	//   甩钩爪挂到天花板底面(井旁边 2~4 列的那几格,不挂在要挖的井里),人被拉上去吊着,
	//   挂着挖 3 格宽的井(人挂在钩上居中时身子也压进隔壁列,和绳一样);够不着了就往井壁更高处再甩一次钩,
	//   挖通到上面那层(上面连着 3 格空、脚下实心)以后,钩井口旁边那一格地面、吊上去按跳出井,最后寻路站到井口旁边。
	// /hook_dig {}  从人头顶这一列往上挖穿;{"x":列} 指定列(要在钩爪够得着的地方)。/hook_dig_stop 停,/hook_dig_status 看。
	// SkyClimb 绳不够、岛底在钩爪够得着的高度时也用它
	public static class HookDig
	{
		const string Log = "[hookdig]";
		enum Ph { Idle, Aim, Pull, Dig, Exit, Land, Done }
		static Ph _ph = Ph.Idle;
		static int _col, _bottom, _surface, _hx, _hy, _tries, _digFails, _digX, _digY, _hooks;
		static bool _digIssued, _hookHeld;
		static uint _phT0, _t0;
		static readonly HashSet<(int, int)> _badHooks = new();
		public static string Outcome = "idle", Reason = "";
		public static bool IsRunning => _ph is Ph.Aim or Ph.Pull or Ph.Dig or Ph.Exit or Ph.Land;

		static bool Solid(int x, int y) => WorldGen.InWorld(x, y, 2) && Main.tile[x, y].HasTile && Main.tileSolid[Main.tile[x, y].TileType] && !Main.tile[x, y].IsActuated;
		static bool Open(int c, int y) => !Solid(c - 1, y) && !Solid(c, y) && !Solid(c + 1, y);

		static float HookRangePx(Player p) => Nav.Game.NavSnapshot.ProfileOf(p) is var pr && pr.HookRangePx > 0f ? pr.HookRangePx : 0f;

		// 人头顶这一列往上:天花板底(第一块实心)、穿过去以后能站的那一行
		public static bool Survey(Player p, int col, out int bottom, out int surface, out string why)
		{
			bottom = surface = -1; why = "";
			int head = (int)(p.position.Y / 16f);
			for (int y = head - 1; y > head - 60 && y > 10; y--) if (Solid(col - 1, y) || Solid(col, y) || Solid(col + 1, y)) { bottom = y; break; }
			if (bottom < 0) { why = "头顶 60 格内没有天花板"; return false; }
			for (int y = bottom; y > bottom - 30 && y > 10; y--)
				if (Open(col, y) && Open(col, y - 1) && Open(col, y - 2) && y < bottom) { surface = y; break; }
			if (surface < 0) { why = "天花板 30 格内挖不通(太厚)"; return false; }
			return true;
		}

		public static bool Start(int col, int bottom, int surface, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			float range = HookRangePx(p);
			if (range <= 0f) { why = "no_hook(钩爪栏没有钩爪)"; return false; }
			if (ClearWay.PickSlot(p) < 0) { why = "no_pickaxe"; return false; }
			if ((p.position.Y - (bottom + 1) * 16f) > range - 16f) { why = $"too_high(天花板离头顶 {(p.position.Y / 16f - bottom - 1):0} 格,钩爪只有 {range / 16f:0} 格)"; return false; }
			if (p.mount.Active) p.QuickMount();
			_col = col; _bottom = bottom; _surface = surface;
			_tries = _digFails = _hooks = 0; _digIssued = false; _hookHeld = false; _badHooks.Clear();
			_t0 = Main.GameUpdateCount; Outcome = "running"; Reason = "";
			DiagLog.Write($"{Log} 开始:第 {col} 列,天花板底 {bottom} 行、挖到 {surface} 行能站,钩爪 {range / 16f:0} 格");
			Go(Ph.Aim);
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			ItemUseCoordinator.Stop();
			if (_ph == Ph.Land) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done; Outcome = outcome; Reason = reason;
			var p = Main.LocalPlayer;
			if (p != null) p.controlHook = false;
			DiagLog.Write($"{Log} 结束 {outcome} {reason} 用时{(Main.GameUpdateCount - _t0) / 60}秒 甩钩{_hooks}次");
			EventBus.Emit("task_done", "{\"task\":\"hook_dig\",\"outcome\":\"" + outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\"}");
		}

		// _fresh:刚进这个阶段、还没处理过第一帧(Go 是在上一帧的 Tick 里调的,下一次进来 inPh 已经是 1,不能拿 inPh==0 判)
		static bool _fresh;
		static void Go(Ph ph) { _ph = ph; _phT0 = Main.GameUpdateCount; _fresh = true; }

		// 井里要挖的:左右两列实心;中间那列除了草藤绳都挖
		static bool NeedsDig(int x, int y)
		{
			if (!WorldGen.InWorld(x, y, 2)) return false;
			var t = Main.tile[x, y];
			if (!t.HasTile) return false;
			if (x == _col) return !Main.tileRope[t.TileType] && !Main.tileCut[t.TileType];
			return Solid(x, y);
		}

		// 钩点:井外(离井中心 2~5 列)、实心、够得着,越高越好。exit = 最后一钩,钩井口旁边那层地面
		static bool PickHook(Player p, bool exit, out int hx, out int hy)
		{
			hx = hy = -1;
			float range = HookRangePx(p) - 12f;
			int best = int.MaxValue;
			int yTop = exit ? _surface + 1 : _surface;
			for (int d = 2; d <= 5; d++)
				foreach (int x in new[] { _col - d, _col + d })
					for (int y = yTop; y <= _bottom + 2; y++)
					{
						if (!Solid(x, y) || _badHooks.Contains((x, y))) continue;
						// 钩头要从下面或侧面打到这一格:下面或靠井那一侧是空的
						int side = x < _col ? x + 1 : x - 1;
						if (Solid(x, y + 1) && Solid(side, y)) continue;
						var c = new Vector2(x * 16f + 8f, y * 16f + 8f);
						if (Vector2.Distance(c, p.Center) > range) continue;
						// 挖到哪儿钩到哪儿:比人头顶低的钩点没用(除了第一钩:天花板底面)
						if (!exit && _hooks > 0 && y * 16f >= p.position.Y) continue;
						int score = y * 4 + d;   // 越高越好,同高离井近的优先
						if (exit) score = System.Math.Abs(y - (_surface + 1)) * 4 + d;
						if (score < best) { best = score; hx = x; hy = y; }
					}
			return hx >= 0;
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			uint inPh = Main.GameUpdateCount - _phT0;
			if (Main.GameUpdateCount - _t0 > 60 * 180) { Finish("failed", "3 分钟没挖通"); return; }
			switch (_ph)
			{
				case Ph.Aim:
				case Ph.Exit:
					if (_fresh)
					{
						_fresh = false; _phT0 = Main.GameUpdateCount; inPh = 0;
						if (!PickHook(p, _ph == Ph.Exit, out _hx, out _hy))
						{
							if (_ph == Ph.Exit) { Go(Ph.Land); StartLand(); return; }
							Finish("failed", $"够得着的地方没有能钩的方块(钩爪 {HookRangePx(p) / 16f:0} 格)"); return;
						}
						_hooks++; _hookHeld = false;
						DiagLog.Write($"{Log} 甩钩 ({_hx},{_hy}){(_ph == Ph.Exit ? " 出井" : "")}");
					}
					Cursor.AimTile(_hx, _hy);
					if (!_hookHeld) p.releaseHook = true;
					p.controlHook = true; _hookHeld = true;
					bool isExit = _ph == Ph.Exit;
					// 钩头挂在这一钩瞄的那格附近(甩之前可能还挂着上一钩,按钩头位置认)
					if (HookedNear(p, _hx, _hy))
					{
						p.controlHook = false; _hookHeld = false;
						_exitPull = isExit;
						Go(Ph.Pull);
						return;
					}
					if (inPh > 45)
					{
						p.controlHook = false; _hookHeld = false;
						_badHooks.Add((_hx, _hy));
						if (++_tries > 8) { Finish("failed", "钩不上(试了 8 个钩点)"); return; }
						Go(isExit ? Ph.Exit : Ph.Aim);
					}
					return;
				case Ph.Pull:
					// 等被拉到钩点、停住(或者挂了 90 帧)
					if (p.grappling[0] < 0 && inPh > 5) { Go(_exitPull ? Ph.Land : Ph.Aim); if (_exitPull) StartLand(); return; }
					if (p.velocity.Length() > 0.3f && inPh < 90) return;
					if (_exitPull)
					{
						// 吊在井口旁边:按跳松钩往上蹦,落到岛面上再寻路站好
						p.controlJump = true; p.releaseJump = true;
						Go(Ph.Land); _landWait = 30;
						return;
					}
					Go(Ph.Dig);
					return;
				case Ph.Dig:
					DigTick(p);
					return;
				case Ph.Land:
					if (_landWait > 0) { _landWait--; if (_landWait == 0) StartLand(); return; }
					if (inPh < 10 || RecedingNav.Active) return;
					int fy = ActExecutor.OriginCy(p);
					if (fy <= _surface + 2 && p.velocity.Y == 0f && p.grappling[0] < 0) Finish("done", $"挖通了,站在 ({ActExecutor.OriginCx(p)},{fy})");
					else Finish("failed", $"挖通了但没站上去(人在第 {fy} 行,上面 {_surface};寻路 {RecedingNav.LastStop})");
					return;
			}
		}

		static bool _exitPull;

		static bool HookedNear(Player p, int hx, int hy)
		{
			var at = new Vector2(hx * 16f + 8f, hy * 16f + 8f);
			for (int i = 0; i < p.grapCount && i < p.grappling.Length; i++)
			{
				int k = p.grappling[i];
				if (k >= 0 && k < Main.maxProjectiles && Main.projectile[k].active && Vector2.Distance(Main.projectile[k].Center, at) < 30f) return true;
			}
			return false;
		}
		static int _landWait;

		static void StartLand()
		{
			for (int d = 2; d <= 6; d++)
				foreach (int x in new[] { _col - d, _col + d })
					for (int dy = 0; dy <= 2; dy++)
						foreach (int y in new[] { _surface - dy, _surface + dy })
							if (Solid(x, y + 1) && !Solid(x, y) && !Solid(x, y - 1) && !Solid(x, y - 2))
							{ RecedingNav.Start(x, y, RecedingNav.Mode.Stand); _phT0 = Main.GameUpdateCount; return; }
			RecedingNav.Start(_col, _surface, RecedingNav.Mode.Near);
			_phT0 = Main.GameUpdateCount;
		}

		static void DigTick(Player p)
		{
			if (ItemUseCoordinator.IsActive) return;
			if (_digIssued)
			{
				_digIssued = false;
				if (NeedsDig(_digX, _digY)) { if (++_digFails > 8) { Finish("failed", $"挖不动 ({_digX},{_digY})"); return; } }
				else _digFails = 0;
			}
			// 钩子掉了(挖到了钩着的那格、被打):重新甩
			if (p.grappling[0] < 0 && p.velocity.Y != 0f) { Go(Ph.Aim); return; }
			int rowY = -1;
			for (int y = _bottom; y >= _surface - 2 && rowY < 0; y--)
				for (int x = _col - 1; x <= _col + 1; x++)
					if (NeedsDig(x, y)) { rowY = y; break; }
			if (rowY < 0) { Go(Ph.Exit); return; }
			int pick = ClearWay.PickSlot(p);
			if (pick < 0) { Finish("failed", "没有镐"); return; }
			for (int x = _col - 1; x <= _col + 1; x++)
			{
				if (!NeedsDig(x, rowY)) continue;
				if (!DigTable.MineableWith(x, rowY, p.inventory[pick].pick)) { Finish("failed", $"({x},{rowY}) 镐力不够"); return; }
				if (Reach.CanMineWith(p, x, rowY, p.inventory[pick]))
				{
					_digX = x; _digY = rowY; _digIssued = true;
					ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = x, TargetWy = rowY, Slot = pick, DurationTicks = 0, Strict = true });
					return;
				}
			}
			// 够不着了:往更高处再钩
			Go(Ph.Aim);
		}

		public static string StatusJson() =>
			"{\"ok\":true,\"running\":" + (IsRunning ? "true" : "false") + ",\"phase\":\"" + _ph + "\",\"outcome\":\"" + Outcome + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason) + "\""
			+ $",\"col\":{_col},\"bottom\":{_bottom},\"surface\":{_surface},\"hooks\":{_hooks}}}";
	}
}
