using System.Text;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【盖一间能设出生点的床房】(主播 11-10:"新的接口即为建造可设置重生点的房子",打世纪之花前在地下丛林平台旁边用)。
	// 只编排:照模板 Build/Templates/spawn_house_10x8.json 盖(TemplateBuild:清场、砸野生墙、方块、墙、门、家具含床、火把),
	// 盖完走到床边,照原版 Player.TileInteractionsUse 床那段算落脚格,Player.CheckSpawn 合法就 ChangeSpawn。
	// 床要身上有(模板按 createTile==Beds 挑),没有 TemplateBuild 会报缺料
	public static class SpawnHouse
	{
		// 默认用主播 11-10 手盖、验收过的那间(平台四壁,人不会卡在侧墙格里);spawn_house_10x8 是从晶塔房切的旧版
		public const string Template = "spawn_house_user_10x7";
		enum Ph { Idle, Build, Walk, Done }
		static Ph _ph = Ph.Idle;
		static int _walkTries, _rebuilds, _x, _y, _seconds;
		static bool _longArm = true;
		static string _tpl = Template;
		static (int x, int y) _bed;
		public static string Outcome = "idle", Reason = "";
		public static (int x, int y)? Spawn;
		public static bool IsRunning => _ph is Ph.Build or Ph.Walk;

		public static bool Start(int x, int? y, int seconds, out string why, string template = null, bool longArm = true)
		{
			Stop("重新开始");
			_tpl = string.IsNullOrEmpty(template) ? Template : template;
			_longArm = longArm;
			if (!TemplateBuild.Start(_tpl, x, y, "none", new System.Collections.Generic.List<string>(), false, seconds, out why, longArm)) return false;
			_x = x; _y = TemplateBuild.Area.y; _seconds = seconds; _rebuilds = 0;
			_ph = Ph.Build;
			_walkTries = 0;
			Spawn = null;
			Outcome = "running"; Reason = "";
			DiagLog.Write($"[spawn-house] 开工 左上角({TemplateBuild.Area.x},{TemplateBuild.Area.y})");
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Build && TemplateBuild.IsRunning) TemplateBuild.Stop();
			if (_ph == Ph.Walk && RecedingNav.Active) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done;
			Outcome = outcome; Reason = reason;
			DiagLog.Write($"[spawn-house] 结束 {outcome} {reason}");
		}

		public static void Tick(Player p)
		{
			if (!IsRunning || p == null || !p.active) return;
			if (p.dead) { Finish("failed", "死了"); return; }
			if (_ph == Ph.Build)
			{
				if (TemplateBuild.IsRunning) return;
				if (TemplateBuild.Outcome != "done") { Finish("failed", $"盖房没成:{TemplateBuild.Outcome} {TemplateBuild.Reason}"); return; }
				// 有几处没弄好就接着再做一遍(11-10 实测:房子没围起来时砸野生墙"走不到墙边",围好后再做就砸掉了,木墙和火把跟着补上)
				if (TemplateBuild.Reason.Contains("没弄好") && _rebuilds < 2)
				{
					_rebuilds++;
					DiagLog.Write($"[spawn-house] {TemplateBuild.Reason},续做第{_rebuilds}遍");
					if (TemplateBuild.Start(_tpl, _x, _y, "none", new System.Collections.Generic.List<string>(), false, _seconds, out string rw, _longArm)) return;
					DiagLog.Write($"[spawn-house] 续做发不出去:{rw}");
				}
				if (FindBed() is not { } bed) { Finish("failed", "房子盖好了但没找到床(背包里有床吗)"); return; }
				_bed = bed;
				GoBed(p);
				return;
			}
			// Walk
			if (TrySet(p, out string why)) return;
			if (RecedingNav.Active) return;
			if (_walkTries >= 3) { Finish("failed", $"走不到床边或设不上:{why}"); return; }
			GoBed(p);
		}

		static void GoBed(Player p)
		{
			_walkTries++;
			_ph = Ph.Walk;
			RecedingNav.Start(_bed.x + 1, _bed.y + 1, RecedingNav.Mode.Stand);
			DiagLog.Write($"[spawn-house] 走到床边 床({_bed.x},{_bed.y}) 第{_walkTries}趟");
		}

		// 模板范围里床的左上角那格
		static (int x, int y)? FindBed()
		{
			var a = TemplateBuild.Area;
			for (int y = a.y; y < a.y + a.h; y++)
				for (int x = a.x; x < a.x + a.w; x++)
					if (Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == TileID.Beds) return (x, y);
			return null;
		}

		// 站在床 6 格内就设(同 /set_spawn 的算法:从床格推回落脚格,原版 CheckSpawn 判房间合法)
		static bool TrySet(Player p, out string why)
		{
			why = "";
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			if (System.Math.Abs(px - _bed.x - 1) + System.Math.Abs(py - _bed.y) > 6) { why = "离床太远"; return false; }
			var bt = Main.tile[_bed.x, _bed.y];
			int sx = _bed.x - bt.TileFrameX / 18 + (bt.TileFrameX >= 72 ? 5 : 2);
			int row = bt.TileFrameY / 18;
			while (row > 1) row -= 2;
			int sy = _bed.y - row + 2;
			if (!Player.CheckSpawn(sx, sy)) { why = $"床({sx},{sy})所在房间不算合法住房"; Finish("failed", why); return true; }
			if (RecedingNav.Active) RecedingNav.Stop();
			p.ChangeSpawn(sx, sy);
			Spawn = (sx, sy);
			Chatter.Say($"[AiTerra] 重生点设在床边({sx},{sy})", 120, 255, 120);
			Finish("done", $"出生点设在 ({sx},{sy})");
			return true;
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"bed\":").Append(_ph >= Ph.Walk ? $"[{_bed.x},{_bed.y}]" : "null")
			  .Append(",\"spawn\":").Append(Spawn is { } s ? $"[{s.x},{s.y}]" : "null")
			  .Append(",\"build\":").Append(TemplateBuild.StatusJson())
			  .Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append("\"}");
			return sb.ToString();
		}
	}
}
