using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【夜间 boss 的时间管理】(11-19 联机第五天 克 bug 4):两次都是凌晨才召机械骷髅王(01:00、23:43),打到天亮没打完,
	// 4:15 回城以后天亮它照样追到家把两人撞死。缺两样:召之前不知道还剩多少夜;打的时候不知道打不打得完。
	//
	// 原版(11-19 IL 核对 NPC.VanillaAI_Inner 机械骷髅王段、NPC.AnyDanger、TeleportPylonsSystem.HandleTeleportRequest):
	//   - 机械骷髅王只有目标死了、或离目标横/竖超过 6000px(375 格)才 ai[1]=3 撤走;没撤走时 Main.IsItDay() 就狂暴(转头、极快、高伤)。
	//     骷髅王是 2000px(125 格)。家离战斗平台 1 只有 200 格,回城根本甩不掉机械骷髅王。
	//   - boss 活着时 NPC.AnyDanger 为真,原版不让坐晶塔(服务器拒绝传送),"坐最远的晶塔撤"做不到。
	// 所以能做的是:
	//   1. /summon 召夜间 boss 前算剩余夜晚(原版夜晚 32400 帧 = 现实 9 分钟,Main.time 从 19:30 起数),太短直接拒(force 才召),偏短回 warn;
	//   2. 打的时候按 boss 血量下降速度估还要多久,估计打不完就推 boss_dawn_risk 事件(每只 boss 一次,另外天亮前 60 秒再推一次最后提醒),
	//      里面写清楚原版的撤退距离,让 agent 自己决定(拼一把 / 两人一起跑 375 格外 / 喝传送药水)
	public class NightBoss : ModSystem
	{
		const int NightTicks = 32400;   // Main.nightLength

		// 剩余夜晚(现实秒)。白天返回 -1
		public static int NightLeftSec() => Main.dayTime ? -1 : (int)((NightTicks - Main.time) / 60.0);

		// 游戏内时钟 "H:MM"
		public static string Clock()
		{
			double t = Main.time + (Main.dayTime ? 4.5 * 3600 : 19.5 * 3600);
			if (t >= 24 * 3600) t -= 24 * 3600;
			int h = (int)(t / 3600), m = (int)(t % 3600 / 60);
			return $"{h}:{m:00}";
		}

		// 夜间 boss 的召唤物 → (boss 名字、建议至少留多少现实秒、撤退要离它多少格)。
		// 建议时长按直播实测:两人打机械骷髅王 288 秒只打掉一半(11-19),机械三王都按整晚的大半算
		public static bool Info(int itemType, out string boss, out int needSec, out int fleeCells)
		{
			boss = ""; needSec = 0; fleeCells = 0;
			switch (itemType)
			{
				case ItemID.MechanicalSkull: boss = "机械骷髅王"; needSec = 420; fleeCells = 375; return true;
				case ItemID.MechanicalEye: boss = "双子魔眼"; needSec = 360; fleeCells = 375; return true;
				case ItemID.MechanicalWorm: boss = "毁灭者"; needSec = 360; fleeCells = 375; return true;
				case ItemID.ClothierVoodooDoll: boss = "骷髅王"; needSec = 240; fleeCells = 125; return true;
				case ItemID.SuspiciousLookingEye: boss = "克苏鲁之眼"; needSec = 150; fleeCells = 0; return true;
			}
			return false;
		}

		// 召之前的检查:返回 null = 放行;"" 以外的 warn 写进回包;refuse = 拒绝原因
		public static void Check(int itemType, bool force, out string warn, out string refuse)
		{
			warn = ""; refuse = null;
			if (!Info(itemType, out string boss, out int need, out int flee)) return;
			// 颠倒世界(remix,天顶也算):原版 Main.IsItDay() 恒假,夜间 boss 天亮不狂暴不走,召唤物白天也能用(11-29 实测 is_it_day=false)
			if (global::AiTerra.Terrain.RemixLayers.On) return;
			int left = NightLeftSec();
			if (left < 0) return;   // 白天:原版本来就用不了(机械召唤物 / 克眼),交给原版判
			string tail = flee > 0
				? $"天亮没打完它会狂暴;原版要两人都离它 {flee} 格以上才会走(回城离平台 1 才 200 格不够),boss 活着时晶塔也坐不了"
				: "天亮它会自己飞走";
			if (left < need / 3 && !force)
			{
				refuse = $"night_too_short(现在 {Clock()},离天亮只剩 {left} 秒,{boss} 建议留 {need} 秒以上;{tail}。等下一晚天一黑(19:30)再召;真要现在召加 \"force\":true)";
				return;
			}
			if (left < need)
				warn = $"现在 {Clock()},离天亮只剩 {left} 秒,{boss} 建议留 {need} 秒(11-19 两人打机械骷髅王 288 秒只打掉一半);{tail}";
		}

		// ── 打的时候 ──
		static int _boss = -1, _bossType;
		static readonly Queue<(uint at, int life)> _samples = new();
		static bool _riskSent, _finalSent;
		static uint _nextSample;
		const int SampleTicks = 60, WindowSamples = 30, MinSamples = 20, FinalWarnSec = 60;
		const int FightGapTicks = 60 * 20;
		static uint _noBossSince;
		// 测试/状态用:这场已经推过哪几条
		public static bool RiskSent => _riskSent;
		public static bool FinalSent => _finalSent;

		static bool IsNightBoss(int type) => type is NPCID.SkeletronPrime or NPCID.Retinazer or NPCID.Spazmatism or NPCID.TheDestroyer or NPCID.SkeletronHead or NPCID.EyeofCthulhu;

		// 这只 boss 现在的总血:双子两只加起来,其余就是本体(毁灭者体节共用头的血)
		static int LifeOf(NPC n)
		{
			if (n.type is NPCID.Retinazer or NPCID.Spazmatism)
			{
				int sum = 0;
				for (int i = 0; i < Main.maxNPCs; i++)
					if (Main.npc[i].active && Main.npc[i].type is NPCID.Retinazer or NPCID.Spazmatism) sum += System.Math.Max(0, Main.npc[i].life);
				return sum;
			}
			return System.Math.Max(0, n.life);
		}

		public static string StatusJson()
		{
			var sb = new StringBuilder("{\"night\":").Append(Main.dayTime ? "false" : "true")
				.Append(",\"clock\":\"").Append(Clock()).Append('"')
				.Append(",\"night_left_sec\":").Append(NightLeftSec())
				.Append(",\"risk_sent\":").Append(_riskSent ? "true" : "false").Append(",\"final_sent\":").Append(_finalSent ? "true" : "false");
			if (_boss >= 0 && Main.npc[_boss].active)
			{
				var (rate, est) = Estimate();
				sb.Append(",\"boss\":\"").Append(HttpServerSystem.JsonEscPublic(Main.npc[_boss].TypeName)).Append('"')
				  .Append(",\"boss_life\":").Append(LifeOf(Main.npc[_boss]))
				  .Append(",\"life_per_sec\":").Append(rate)
				  .Append(",\"est_kill_sec\":").Append(est);
			}
			return sb.Append('}').ToString();
		}

		// (每秒掉多少血, 估计还要多少秒;-1 = 样本不够或没掉血)
		static (int rate, int est) Estimate()
		{
			if (_samples.Count < MinSamples || _boss < 0) return (0, -1);
			var first = _samples.Peek();
			int now = LifeOf(Main.npc[_boss]);
			float secs = (Main.GameUpdateCount - first.at) / 60f;
			if (secs <= 0f) return (0, -1);
			float rate = (first.life - now) / secs;
			if (rate <= 1f) return ((int)rate, -1);
			return ((int)rate, (int)(now / rate));
		}

		public override void PostUpdateEverything()
		{
			if (Main.dedServ || Main.GameUpdateCount < _nextSample) return;
			_nextSample = Main.GameUpdateCount + SampleTicks;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			// 跟住同一只;没了就找下一只。
			// 12-02 鱼22:"已经提醒过"按整场战斗记,不按 NPC 下标:以前跟的那只一没(双子死一只、联机客户端上 NPC 槽位短暂失活/换号)
			// 就把已发标记清掉,换一只接着跟又推一遍,骷髅王那场 boss_dawn_risk 跳了两次。现在场上连续 FightGapTicks 没有夜间 boss 才算这场打完
			if (_boss >= 0 && (!Main.npc[_boss].active || Main.npc[_boss].type != _bossType)) { _boss = -1; _samples.Clear(); }
			if (_boss < 0)
			{
				for (int i = 0; i < Main.maxNPCs; i++)
					if (Main.npc[i].active && Main.npc[i].life > 0 && IsNightBoss(Main.npc[i].type)) { _boss = i; _bossType = Main.npc[i].type; break; }
				if (_boss < 0)
				{
					if (_noBossSince == 0) _noBossSince = Main.GameUpdateCount;
					else if ((_riskSent || _finalSent) && Main.GameUpdateCount - _noBossSince >= FightGapTicks)
					{ _riskSent = _finalSent = false; DiagLog.Write($"[nightboss] 场上 {FightGapTicks / 60} 秒没有夜间 boss,这场算打完,提醒标记清零"); }
					return;
				}
			}
			_noBossSince = 0;
			var b = Main.npc[_boss];
			_samples.Enqueue((Main.GameUpdateCount, LifeOf(b)));
			while (_samples.Count > WindowSamples) _samples.Dequeue();
			if (Main.dayTime || global::AiTerra.Terrain.RemixLayers.On) return;   // 颠倒世界天亮不狂暴,不用提醒
			int left = NightLeftSec();
			var (rate, est) = Estimate();
			// 没掉血(还没打上/打不动)只在离天亮不到 300 秒时才算,刚召出来两人还在赶路那 20 秒不报
			bool cantFinish = est < 0 ? left < 300 : est > left * 0.9f;
			if (!_riskSent && cantFinish && _samples.Count >= MinSamples)
			{
				_riskSent = true;
				Emit(b, left, rate, est, false);
			}
			else if (!_finalSent && left <= FinalWarnSec && (est < 0 || est > left))
			{
				_finalSent = true;
				Emit(b, left, rate, est, true);
			}
		}

		static void Emit(NPC b, int left, int rate, int est, bool final)
		{
			int flee = b.type == NPCID.SkeletronHead ? 125 : b.type == NPCID.EyeofCthulhu ? 0 : 375;
			string advice = flee > 0
				? $"天亮没打完会狂暴。原版要两人都离它 {flee} 格以上它才走(回城离平台只有 200 格不够);boss 活着时晶塔坐不了。要么拼输出,要么趁夜里两人一起跑出 {flee} 格(或喝传送药水)"
				: "天亮它会自己飞走,不用跑";
			string msg = $"{b.TypeName} 还剩 {LifeOf(b)} 血,每秒掉 {rate},估计还要 {(est < 0 ? "打不动" : est + " 秒")},离天亮 {left} 秒({Clock()})";
			DiagLog.Write($"[nightboss] {(final ? "天亮前最后提醒" : "可能打不完")}:{msg}。{advice}");
			EventBus.Emit("boss_dawn_risk", "{\"boss\":\"" + HttpServerSystem.JsonEscPublic(b.TypeName) + "\",\"life\":" + LifeOf(b)
				+ ",\"life_per_sec\":" + rate + ",\"est_kill_sec\":" + est + ",\"night_left_sec\":" + left + ",\"clock\":\"" + Clock() + "\""
				+ ",\"final\":" + (final ? "true" : "false") + ",\"flee_cells\":" + flee
				+ ",\"message\":\"" + HttpServerSystem.JsonEscPublic(msg) + "\",\"advice\":\"" + HttpServerSystem.JsonEscPublic(advice) + "\"}");
		}

		public override void OnWorldUnload() { _boss = -1; _samples.Clear(); _riskSent = _finalSent = false; _noBossSince = 0; }
	}
}
