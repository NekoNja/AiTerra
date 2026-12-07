using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Terraria;

namespace AiTerra
{
	// 【测试用】记一颗弹幕的真实轨迹:布置之后,人射出的下一颗友方弹幕每帧的位置、速度、ai[0] 都记下来。
	// 拿来量重力弹道(黄金雨这类会往下坠的):多少帧后开始坠、每帧加多少速度,瞄准按量出来的数算,不靠记忆猜。
	// POST /debug_shot_trace {"ticks":90} 布置;不带 ticks 就取结果
	public static class ShotTrace
	{
		static bool _armed;
		static int _want, _proj = -1, _ticks;
		static readonly HashSet<int> _before = new();
		static readonly StringBuilder _rows = new();
		static float _x0, _y0;
		static string _what = "";

		public static void Arm(int ticks)
		{
			_armed = true; _want = ticks; _proj = -1; _ticks = 0; _rows.Clear(); _what = "";
			_before.Clear();
			for (int i = 0; i < Main.maxProjectiles; i++) if (Main.projectile[i].active) _before.Add(i);
		}

		// PostUpdate 调:这一帧原版已经把弹幕挪完了
		public static void Tick(Player p)
		{
			if (!_armed) return;
			if (_proj < 0)
			{
				for (int i = 0; i < Main.maxProjectiles; i++)
				{
					var pr = Main.projectile[i];
					if (!pr.active || pr.owner != p.whoAmI || !pr.friendly || _before.Contains(i)) continue;
					_proj = i; _x0 = pr.Center.X; _y0 = pr.Center.Y;
					_what = $"{pr.Name} type={pr.type} aiStyle={pr.aiStyle} extraUpdates={pr.extraUpdates} tileCollide={pr.tileCollide} size={pr.width}x{pr.height} scale={pr.scale:0.###} ownerHitCheck={pr.ownerHitCheck} timeLeft={pr.timeLeft} 手上={p.HeldItem.Name} 物品scale={p.HeldItem.scale:0.###} 调整后scale={p.GetAdjustedItemScale(p.HeldItem):0.###} 人 ({p.Center.X:0},{p.Center.Y:0})";
					break;
				}
				if (_proj < 0) return;
			}
			var q = Main.projectile[_proj];
			if (!q.active || _ticks >= _want) { _armed = false; return; }
			_rows.Append(string.Create(CultureInfo.InvariantCulture,
				$"[{_ticks},{q.Center.X - _x0:0.##},{q.Center.Y - _y0:0.##},{q.velocity.X:0.###},{q.velocity.Y:0.###},{q.ai[0]:0.##},{q.scale:0.###}],"));
			_ticks++;
		}

		public static string Json() =>
			"{\"ok\":true,\"armed\":" + (_armed ? "true" : "false") + ",\"what\":\"" + _what.Replace("\"", "'") + "\",\"cols\":\"tick,dx,dy,vx,vy,ai0,scale\",\"rows\":[" + _rows.ToString().TrimEnd(',') + "]}";
	}
}
