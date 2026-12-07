using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace AiTerra
{
	// /press、/keys 的执行端:按 tML 的按键名(KeyStatus 的键)替 agent 按键。
	// 和真键盘并存 --- 只往 KeyStatus 里写 true,从不写 false,所以不会把人按着的键松开。
	// 请求可以来自任何线程,先进收件箱;真正写按键在游戏线程的 PostUpdateInput。
	public class KeyPress : ModSystem
	{
		// 一次按键 = 一串逐帧的"这帧按不按",从队头往后每帧消费一个
		sealed class Press
		{
			public readonly string Key;
			public readonly int Length;
			public readonly Queue<bool> Frames;

			public Press(string key, IEnumerable<bool> frames)
			{
				Key = key;
				Frames = new Queue<bool>(frames);
				Length = Frames.Count;
			}
		}

		static readonly ConcurrentQueue<Press> _incoming = new();
		static readonly List<Press> _active = new();

		// 所有按键名的 JSON 数组(给 /keys),游戏线程第一次有机会时拍一次
		public static volatile string KeysJson = "[]";

		// 开始一次按键后,把接下来这么多帧的人物状态记进日志,方便对照按键效果(跳跃/冲刺/翅膀)
		const int TailFrames = 40;
		static string _watchKey = "";
		static int _watchFrames;

		public static void Tap(string key) => _incoming.Enqueue(new Press(key, new[] { true }));

		public static void Hold(string key, int frames) =>
			_incoming.Enqueue(new Press(key, Enumerable.Repeat(true, Math.Max(1, frames))));

		// 按-松-按,三帧
		public static void DoubleTap(string key) => _incoming.Enqueue(new Press(key, new[] { true, false, true }));

		public static void Clear()
		{
			_incoming.Clear();
			_active.Clear();
		}

		public override void PostUpdateInput()
		{
			if (!AgentNetwork.CanAutomate) return;
			// 顺序要紧:先清掉人的输入(后台/测试窗口),再写 bot 的按键
			BackgroundRun.BlockHumanInput();

			Dictionary<string, bool> keys = PlayerInput.Triggers.Current.KeyStatus;
			if (KeysJson == "[]") KeysJson = ListKeys(keys);

			Admit(keys);

			bool pressedAny = false;
			_active.RemoveAll(press =>
			{
				if (press.Frames.Dequeue()) { keys[press.Key] = true; pressedAny = true; }
				return press.Frames.Count == 0;
			});

			// UpdateInput 里已经按旧状态算过一次 JustPressed/JustReleased,改了就得重算
			if (pressedAny) PlayerInput.Triggers.Update();

			Watch(keys);
		}

		// 收件箱里的按键挪进执行表;不认识的按键名记一笔就扔
		static void Admit(Dictionary<string, bool> keys)
		{
			while (_incoming.TryDequeue(out var press))
			{
				if (!keys.ContainsKey(press.Key))
				{
					DiagLog.Write("[key] 没有这个按键 " + press.Key);
					continue;
				}
				_active.Add(press);
				_watchKey = press.Key;
				_watchFrames = press.Length + TailFrames;
				DiagLog.Write($"[key] 开始 {press.Key} {press.Length}帧");
			}
		}

		// 记这一帧写入后的按键值,以及上一帧更新完的人物状态
		static void Watch(Dictionary<string, bool> keys)
		{
			if (_watchFrames <= 0) return;
			_watchFrames--;
			Player me = Main.LocalPlayer;
			if (me == null || !me.active) return;
			keys.TryGetValue(_watchKey, out bool down);
			PlayerInput.Triggers.JustPressed.KeyStatus.TryGetValue(_watchKey, out bool fresh);
			DiagLog.Write(
				$"[key] f{Main.GameUpdateCount} {_watchKey}={down} just={fresh} ctlJump={me.controlJump}" +
				$" vy={me.velocity.Y:0.00} jump={me.jump} wing={me.wingTime:0.0}" +
				$" dashDelay={me.dashDelay} dashType={me.dashType} vx={me.velocity.X:0.00} mount={me.mount.Active}");
		}

		static string ListKeys(Dictionary<string, bool> keys) =>
			"[" + string.Join(",", keys.Keys.Select(k => "\"" + k.Replace("\"", "") + "\"")) + "]";
	}
}
