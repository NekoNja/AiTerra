using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AiTerra
{
	// 按键"方面"的占用锁。按方面分而不是整个人一把锁:走路和放东西物理上能同时做,
	// 但左右键、跳、上下、手(换手+瞄准+按使用)各自只能有一个动作说了算。
	//
	// 由来:岩浆堤挑了一格开始放,寻路同一时刻把人挪走,放了 122 帧报够不着作废,堤再挑、
	// 又被挪走,列号来回跳一块没放成;pillar 也被堤填的方块挡住。三方每帧各写各的键。
	//
	// 锁是【跨帧】的:一次放置要几十帧,中途被挪走才是冲突的本体,每帧清零挡不住。
	// 谁开工谁一直拿着,干完自己 Release;忘了放的由 Sweep 按"还在跑吗"回收。
	public enum Ax
	{
		None = 0,
		Move = 1,        // 左右
		Jump = 2,        // 跳
		Vertical = 4,    // 上下(穿平台、爬绳)
		// 选中物品 + 光标 + 使用键 是一体的:拆给两个动作就会出现 A 瞄准 B 按键
		Use = 8,
	}

	public static class AxisLock
	{
		// 四个方面按位序各占一格:Move=0 Jump=1 Vertical=2 Use=3。null 表示空闲
		static readonly Ax[] Order = { Ax.Move, Ax.Jump, Ax.Vertical, Ax.Use };
		static readonly string[] _holder = new string[4];
		// 持有者名 -> 判活回调。名字直接当身份,日志里一眼能读
		static readonly Dictionary<string, Func<bool>> _liveness = new();

		static int Slot(Ax a) => a switch
		{
			Ax.Move => 0,
			Ax.Jump => 1,
			Ax.Vertical => 2,
			Ax.Use => 3,
			_ => -1,
		};

		static IEnumerable<int> SlotsOf(Ax mask)
		{
			for (int i = 0; i < Order.Length; i++)
				if ((mask & Order[i]) != 0) yield return i;
		}

		static void Remember(string owner, Func<bool> alive)
		{
			if (alive != null) _liveness[owner] = alive;
		}

		// 要的方面一次说全,全空(或本来就是自己的)才一起拿下;只拿到一半比不动还糟
		public static bool Take(string owner, Ax want, Func<bool> alive = null)
		{
			bool blocked = SlotsOf(want).Any(i => _holder[i] != null && _holder[i] != owner);
			if (blocked) return false;
			foreach (int i in SlotsOf(want)) _holder[i] = owner;
			Remember(owner, alive);
			return true;
		}

		// 交还这个持有者名下的所有方面
		public static void Release(string owner)
		{
			for (int i = 0; i < _holder.Length; i++)
				if (_holder[i] != null && _holder[i] == owner) _holder[i] = null;
			_liveness.Remove(owner);
		}

		// 只改记一个方面到自己名下,原持有者的其它方面原样留着(12-02:/use_item 要在寻路挖格时借手,
		// 直接 Release 寻路会把它的走/跳一起放掉,而寻路之外的持有者不一定每帧重拿)
		public static void Steal(string owner, Ax a, Func<bool> alive = null)
		{
			foreach (int i in SlotsOf(a)) _holder[i] = owner;
			Remember(owner, alive);
		}

		// 当前持有者;空闲时给空串
		public static string Held(Ax a)
		{
			int i = Slot(a);
			return i < 0 ? "" : _holder[i] ?? "";
		}

		public static bool Has(string owner, Ax a) => Held(a) == owner;

		// 兜底回收:判活回调说已经不跑的,替它放锁。开工/收工散在几十个文件里,难免有漏放的,不能让它卡死全局
		public static void Sweep()
		{
			if (_liveness.Count == 0) return;
			var stopped = _liveness.Where(e => !e.Value()).Select(e => e.Key).ToArray();
			foreach (string name in stopped)
			{
				DiagLog.Write($"[axis] {name} 已停但没放锁,收回");
				Release(name);
			}
		}

		// 换世界/重开:上一局的持有者不清掉会永远占着
		public static void Reset()
		{
			Array.Clear(_holder);
			_liveness.Clear();
		}

		// "Move=寻路 Jump=- Vertical=- Use=战斗 " 这种一行(每项后面带空格)
		public static string Dump()
		{
			var sb = new StringBuilder();
			for (int i = 0; i < Order.Length; i++)
			{
				string h = _holder[i];
				sb.Append(Order[i]).Append('=').Append(string.IsNullOrEmpty(h) ? "-" : h).Append(' ');
			}
			return sb.ToString();
		}
	}
}
