using System.Collections.Generic;
using System.IO;
using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【两人药水合起来算无尽】(主播 11-13:"虽然我打开了队伍共享,但我希望两个人的药水只要加起来有 30 个,就会获得无尽药水效果")。
	// 「更好的体验」自己只按每个人身上(背包/药水袋/存钱罐/保险箱/护卫熔炉/虚空袋)单种 ≥ 门槛 才给,共享也是"有一个人够了分给队友"。
	// 这里补上合计:每个客户端每 SendEvery 帧把自己各种增益药(消耗品、带 buff:药水、食物、灌注瓶)的数量经服务器发给别人(包 209);
	// 同队(都没进队就算所有人)合计 ≥ 门槛、而自己单独不够的,每 ApplyEvery 帧给自己续 BuffTicks 帧的 buff —— 两个人都会拿到。
	// 同一家互相顶掉的(吃饱三档、灌注瓶)只给一种。只在联机、装了 ImproveGame、无尽药水开着时生效
	public class PotionPool : ModSystem
	{
		public const byte Pk = 209;
		public static bool Enabled = true;
		const int SendEvery = 60, ApplyEvery = 20, BuffTicks = 90, StaleTicks = 300;

		static readonly Dictionary<int, (uint tick, Dictionary<int, int> counts)> _mates = new();
		// 最近一次合计给了哪些 buff(/ig_bags list 里显示)
		public static List<int> LastPooled = new();
		static string _lastLog = "";

		public static bool Active => Enabled && Main.netMode == NetmodeID.MultiplayerClient && ImproveBags.InfinitePotionsOn();

		static bool Counts(Item it) =>
			it != null && !it.IsAir && it.stack > 0 && it.consumable && it.buffType > 0 && it.healLife <= 0 && it.healMana <= 0;

		// 自己身上能算无尽的:背包 + 药水袋 + 存钱罐/保险箱/护卫熔炉/虚空袋(和 ImproveGame 认的地方一样)
		public static Dictionary<int, int> Mine(Player p)
		{
			var d = new Dictionary<int, int>();
			void Add(Item it) { if (Counts(it)) d[it.type] = d.GetValueOrDefault(it.type) + it.stack; }
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Add(p.inventory[i]);
			foreach (var it in ImproveBags.PotionBagItems(p)) Add(it);
			foreach (var ch in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
				if (ch?.item != null) foreach (var it in ch.item) Add(it);
			return d;
		}

		// 自己 + 同队队友(最近同步过来、没过期的)合计,/loadout 用(12-03)
		public static Dictionary<int, int> Total(Player p)
		{
			var total = new Dictionary<int, int>(Mine(p));
			foreach (var (who, (tick, counts)) in _mates)
			{
				if (Main.GameUpdateCount - tick > StaleTicks || who >= Main.maxPlayers || !SameSide(p, Main.player[who])) continue;
				foreach (var (t, c) in counts) total[t] = total.GetValueOrDefault(t) + c;
			}
			return total;
		}

		public override void PostUpdateEverything()
		{
			if (Main.dedServ || !Active) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (Main.GameUpdateCount % SendEvery == 0) Send(p);
			if (!p.dead && Main.GameUpdateCount % ApplyEvery == 0) Apply(p);
		}

		static void Send(Player p)
		{
			var mine = Mine(p).Where(kv => kv.Value > 0).Take(250).ToList();
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write((byte)p.whoAmI); pk.Write((byte)mine.Count);
			foreach (var (type, n) in mine) { pk.Write(type); pk.Write(n); }
			pk.Send();
		}

		public static void Receive(BinaryReader rd, int sender)
		{
			byte who = rd.ReadByte(); int n = rd.ReadByte();
			var d = new Dictionary<int, int>();
			for (int i = 0; i < n; i++) { int t = rd.ReadInt32(), c = rd.ReadInt32(); d[t] = c; }
			if (Main.netMode == NetmodeID.Server)
			{
				var pk = ModContent.GetInstance<AiTerra>().GetPacket();
				pk.Write(Pk); pk.Write((byte)sender); pk.Write((byte)d.Count);
				foreach (var (t, c) in d) { pk.Write(t); pk.Write(c); }
				pk.Send(-1, sender);
				return;
			}
			if (who >= Main.maxPlayers || who == Main.myPlayer) return;
			_mates[who] = (Main.GameUpdateCount, d);
		}

		static bool SameSide(Player me, Player other) =>
			other != null && other.active && other.whoAmI != me.whoAmI && (me.team == 0 || other.team == me.team);

		// 11-25 克 1:无尽 buff(这里合计给的每 20 帧续 90 帧;「更好的体验」自己给的也是短时间不停续)buffTime 永远只有 1 秒上下,
		// 岩浆保护(LavaWade)按剩余时间算,把它当成「快过期/没免疫」,铺桥、挖矿碰岩浆就中止。
		// 这个 buff 是不是被无尽续着:合计刚给过它,或者自己身上同种药水够门槛。半秒算一次缓存住(Mine 要翻背包和四个仓库)
		static uint _lastApply, _susAt = uint.MaxValue;
		static readonly HashSet<int> _sustained = new();
		public static bool Sustains(Player p, int buff)
		{
			if (p == null || !p.active || !ImproveBags.Loaded) return false;
			if (_susAt == uint.MaxValue || Main.GameUpdateCount - _susAt >= 30)
			{
				_susAt = Main.GameUpdateCount;
				_sustained.Clear();
				try
				{
					if (ImproveBags.InfinitePotionsOn())
					{
						if (Active && Main.GameUpdateCount - _lastApply <= ApplyEvery * 3) foreach (int b in LastPooled) _sustained.Add(b);
						int req = ImproveBags.PotionRequirement();
						foreach (var (type, n) in Mine(p))
							if (n >= req && ContentSamples.ItemsByType.TryGetValue(type, out var s) && s.buffType > 0) _sustained.Add(s.buffType);
					}
				}
				catch { }
			}
			return _sustained.Contains(buff) && p.FindBuffIndex(buff) >= 0;
		}

		static void Apply(Player p)
		{
			_lastApply = Main.GameUpdateCount;
			int req = ImproveBags.PotionRequirement();
			var mine = Mine(p);
			var total = new Dictionary<int, int>(mine);
			var from = new List<string>();
			foreach (var (who, (tick, counts)) in _mates)
			{
				if (Main.GameUpdateCount - tick > StaleTicks || !SameSide(p, Main.player[who])) continue;
				foreach (var (t, c) in counts) total[t] = total.GetValueOrDefault(t) + c;
				from.Add(Main.player[who].name);
			}
			var pooled = new List<int>();
			bool fed = false, flask = false;
			foreach (var (type, sum) in total.OrderByDescending(kv => kv.Value))
			{
				if (sum < req || mine.GetValueOrDefault(type) >= req) continue;   // 合计不够;或者自己够了(ImproveGame 自己给)
				if (!ContentSamples.ItemsByType.TryGetValue(type, out var sample) || sample.buffType <= 0) continue;
				int buff = sample.buffType;
				bool isFed = buff is BuffID.WellFed or BuffID.WellFed2 or BuffID.WellFed3;
				bool isFlask = Main.meleeBuff[buff];
				// 同一家只给一种,身上已经有同家别的(自己喝的/ImproveGame 给的)就不顶掉它
				if (isFed && (fed || HasFamily(p, buff, b => b is BuffID.WellFed or BuffID.WellFed2 or BuffID.WellFed3))) continue;
				if (isFlask && (flask || HasFamily(p, buff, b => Main.meleeBuff[b]))) continue;
				fed |= isFed; flask |= isFlask;
				p.AddBuff(buff, BuffTicks, quiet: true);
				pooled.Add(buff);
			}
			LastPooled = pooled;
			string log = string.Join("、", pooled.Select(Lang.GetBuffName));
			if (log != _lastLog)
			{
				_lastLog = log;
				DiagLog.Write($"[potionpool] 和 {string.Join("、", from)} 合计够 {req} 瓶的无尽增益:{(log.Length > 0 ? log : "无")}");
			}
		}

		// 同队队友最近报来的各种增益药数量合计(给 /buff_table 用,11-24)。没联机/没收到就是空的
		public static Dictionary<int, int> MateTotals(Player me)
		{
			var total = new Dictionary<int, int>();
			foreach (var (who, (tick, counts)) in _mates)
			{
				if (Main.GameUpdateCount - tick > StaleTicks || !SameSide(me, Main.player[who])) continue;
				foreach (var (t, c) in counts) total[t] = total.GetValueOrDefault(t) + c;
			}
			return total;
		}

		static bool HasFamily(Player p, int want, System.Func<int, bool> family)
		{
			for (int j = 0; j < Player.MaxBuffs; j++)
			{
				int b = p.buffType[j];
				if (b > 0 && b != want && p.buffTime[j] > 0 && family(b)) return true;
			}
			return false;
		}

		public override void OnWorldUnload() { _mates.Clear(); LastPooled = new(); _lastLog = ""; }
	}
}
