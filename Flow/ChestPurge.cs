using System.Collections.Generic;
using System.Text;
using Terraria;

namespace AiTerra
{
	// 【清仓:附近箱子里的垃圾拿出来卖掉】11-15 主播:"能测试一下把家里箱子的垃圾卖掉吗"。垃圾 = 出售策略(SellPolicy)认定能卖的。
	// 这里只排流程,活都交给别人:Stash.StartTakeWhere 从箱子取策略要卖的(背包满就停)→ SellJob.StartPolicyNear 卖给附近 NPC → 有剩就再来一轮。
	// 箱子里没了、卖不掉(附近没 NPC)、或者跑满轮数就收工
	public static class ChestPurge
	{
		// 名字会原样进 /chest_purge_status 的 phase 字段,别改
		enum Ph { Idle, Take, Sell, Done }

		const int MaxRounds = 10, SellRetries = 2;

		static Ph _ph = Ph.Idle;
		static int _radius = 80;
		static int _rounds, _takenTotal, _sellFails;
		static long _gainedTotal;
		static readonly List<string> _log = new();

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph == Ph.Take || _ph == Ph.Sell;

		public static bool Start(int radius, out string why)
		{
			Player me = Main.LocalPlayer;
			if (me is not { active: true, dead: false }) { why = "no_player"; return false; }
			if (Stash.IsRunning || SellJob.IsRunning || HomeStash.IsRunning) { why = "busy: 存箱/卖东西还在跑"; return false; }
			_radius = radius;
			_rounds = 0;
			_takenTotal = 0;
			_sellFails = 0;
			_gainedTotal = 0;
			_log.Clear();
			Outcome = "running";
			Reason = "";
			// 背包里原本就有该卖的,先卖一趟腾格子
			if (SellJob.StartPolicyNear(_radius, out _))
			{
				_ph = Ph.Sell;
				Note("先卖背包里本来就有的");
				why = "";
				return true;
			}
			return NextRound(out why);
		}

		public static void Stop(string why = "外部叫停")
		{
			switch (_ph)
			{
				case Ph.Take: Stash.Stop(why); break;
				case Ph.Sell: SellJob.Stop(why); break;
				default: return;
			}
			End("stopped", why);
		}

		// 再从箱子里取一轮。返回值给 Start 用:false = 第一轮就开不了工
		static bool NextRound(out string why)
		{
			why = "";
			_rounds++;
			if (_rounds > MaxRounds)
			{
				End("done", $"跑了 {MaxRounds} 轮,箱子里可能还有");
				return true;
			}
			if (Stash.StartTakeWhere(SellPolicy.Sellable, "出售策略里的东西", _radius, out why))
			{
				_ph = Ph.Take;
				return true;
			}
			// "箱子里没有了"是正常收工;一件都没取到、又不是因为空,才算失败
			bool ok = why.StartsWith("附近箱子里没有") || _takenTotal > 0;
			End(ok ? "done" : "failed", why);
			return ok;
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			Player me = Main.LocalPlayer;
			if (me is not { active: true, dead: false }) { End("failed", "player_dead"); return; }
			if (_ph == Ph.Take) AfterTake();
			else AfterSell();
		}

		static void AfterTake()
		{
			if (Stash.IsRunning) return;
			int got = Stash.Taken;
			_takenTotal += got;
			Note(Tidy($"第 {_rounds} 轮从箱子取出 {got} 个({Stash.Outcome} {Stash.Reason})"));
			if (got <= 0)
			{
				End("done", _takenTotal > 0 ? "" : "箱子里没有要卖的");
				return;
			}
			if (SellJob.StartPolicyNear(_radius, out string sellWhy)) { _ph = Ph.Sell; return; }
			End("failed", "取出来了但卖不了:" + sellWhy);
		}

		static void AfterSell()
		{
			if (SellJob.IsRunning) return;
			_gainedTotal += SellJob.Gained;
			Note(Tidy($"卖了 {Shop.Coins(SellJob.Gained)}({SellJob.Outcome} {SellJob.Reason}):{SellJob.SoldText}"));
			if (SellJob.Outcome == "done")
			{
				_sellFails = 0;
				NextRound(out _);
				return;
			}
			// 商店被关(NPC 走开、被打断)多半是一次性的,重卖一两次(11-15 实测第 3 轮商店被关,整个流程就停了)
			_sellFails++;
			if (_sellFails <= SellRetries && SellJob.StartPolicyNear(_radius, out _))
			{
				Note($"再卖一次(第 {_sellFails} 次重试)");
				return;
			}
			End("failed", "卖东西没成:" + SellJob.Reason);
		}

		// Reason 为空时括号里会剩个空格,去掉
		static string Tidy(string s) => s.Replace(" )", ")");

		static void Note(string line)
		{
			_log.Add(line);
			DiagLog.Write("[purge] " + line);
		}

		static void End(string outcome, string reason)
		{
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			Note($"结束 {outcome} {reason} 共取出 {_takenTotal} 个,卖了 {Shop.Coins(_gainedTotal)}");
		}

		static string Esc(string s) => HttpServerSystem.JsonEscPublic(s);

		public static string StatusJson()
		{
			var o = new StringBuilder(256);
			o.Append("{\"outcome\":\"").Append(Outcome).Append('"');
			o.Append(",\"done\":").Append(Outcome == "done" ? "true" : "false");
			o.Append(",\"running\":").Append(IsRunning ? "true" : "false");
			o.Append(",\"phase\":\"").Append(_ph.ToString()).Append('"');
			o.Append(",\"rounds\":").Append(_rounds).Append(",\"taken\":").Append(_takenTotal).Append(",\"gained\":").Append(_gainedTotal);
			o.Append(",\"gained_text\":\"").Append(Esc(Shop.Coins(_gainedTotal))).Append('"');
			o.Append(",\"reason\":\"").Append(Esc(Reason)).Append('"');
			o.Append(",\"log\":[");
			string sep = "";
			foreach (string line in _log)
			{
				o.Append(sep).Append('"').Append(Esc(line)).Append('"');
				sep = ",";
			}
			return o.Append("]}").ToString();
		}
	}
}
