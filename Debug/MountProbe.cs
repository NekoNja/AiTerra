using Terraria;

namespace AiTerra
{
	// 测试用:量坐骑/冲刺的逐帧物理。/debug_mount {"up":60,"down":90,"right":false,"mount":true,"dash_at":0}:
	// mount=true 先骑上坐骑栏里的坐骑;先按住跳 up 帧,再按住下 down 帧;right=true 全程按右;
	// dash_at>0 在第 dash_at 帧请求往右冲刺(DashGuard,克苏鲁之盾这类)。每帧把速度、位置记进日志([mountprobe]),完了下坐骑。
	// 11-10 核对鞍;11-16 加横向/冲刺(寻路冲刺边、蜜蜂坐骑建模)
	public static class MountProbe
	{
		static int _up, _down, _t = -1, _dashAt, _hover;
		static bool _idle;
		static bool _right, _mount, _rejump;   // rejump(11-23 量骑疾旋鼬能不能二段跳):hover 那段改成"松一帧再按住跳",不按下

		public static bool Start(int up, int down, bool right = false, bool mount = true, int dashAt = 0, int type = -1, int hover = 0, bool rejump = false)
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) return false;
			_up = System.Math.Clamp(up, 0, 600); _idle = down < 0; _down = System.Math.Clamp(System.Math.Abs(down), 0, 600); _hover = System.Math.Clamp(hover, 0, 600); _t = 0;
			_right = right; _mount = mount; _dashAt = dashAt; _rejump = rejump;
			// type >= 0:直接骑这只(11-18 量羽翼史莱姆:坐骑栏里是史莱姆鞍时 QuickMount 骑的是它)
			if (mount && type >= 0 && !(p.mount.Active && p.mount.Type == type)) { if (p.mount.Active) p.mount.Dismount(p); p.mount.SetMount(type, p); }
			if (mount && !p.mount.Active) p.QuickMount();
			if (!mount && p.mount.Active) p.mount.Dismount(p);
			DiagLog.Write($"[mountprobe] 开始 坐骑={p.mount.Active}/{p.mount.Type} 先按跳{_up}帧 再按下{_down}帧 按右={_right} 冲刺@{_dashAt} dashType={DashGuard.DashTypeSeen}");
			if (p.mount.Active && p.mount.Type >= 0 && p.mount.Type < Mount.mounts.Length && Mount.mounts[p.mount.Type] is { } md)
				DiagLog.Write($"[mountprobe] 坐骑数据 hover={md.usesHover} flyMax={md.flightTimeMax} fatigueMax={md.fatigueMax} run={md.runSpeed} dash={md.dashSpeed} acc={md.acceleration}"
					+ $" jumpH={md.jumpHeight} jumpS={md.jumpSpeed} fallDmg={md.fallDamage} heightBoost={md.heightBoost} 人高={p.height} 宽={p.width} 跳帧static={Player.jumpHeight} 跳速static={Player.jumpSpeed}");
			return true;
		}

		public static void Tick(Player p)
		{
			if (_t < 0 || p == null) return;
			if (_t >= _up + _hover + _down || _mount && !p.mount.Active)
			{
				DiagLog.Write($"[mountprobe] 结束 t={_t} 坐骑={p.mount.Active}");
				if (_mount && p.mount.Active) p.mount.Dismount(p);
				_t = -1;
				return;
			}
			// 先按跳 _up 帧,再跳+下 _hover 帧(11-18 主播:羽翼史莱姆"按住下+空格可以达到类似悬浮板的效果"),最后只按下 _down 帧
			bool up = _t < _up, hov = !up && _t < _up + _hover;
			p.controlLeft = p.controlUp = false;
			p.controlRight = _right;
			p.controlJump = up || hov;
			// _down < 0:最后那段什么都不按(量空闲下落)
			p.controlDown = !up && (hov || _down > 0 && _mount && !_idle);
			if (_rejump && hov) { p.controlJump = _t != _up; p.controlDown = false; }
			if (_dashAt > 0 && _t == _dashAt) DashGuard.Request(p, 1, "mountprobe");
			DiagLog.Write($"[mountprobe] {(up ? "跳" : hov ? "悬" : "下")} t={_t} vx={p.velocity.X:0.000} vy={p.velocity.Y:0.000} x={p.position.X:0.00} y={p.position.Y:0.00} jump={p.jump}"
				+ $" fly={(p.mount.Active ? p.mount.FlyTime : -1)} wing={p.wingTime:0.0} fatigue={(p.mount.Active ? p.mount._fatigue : -1):0.0} run={p.maxRunSpeed:0.00} acc={p.accRunSpeed:0.00} dashDelay={p.dashDelay} grav={p.gravity:0.00} 落地={(p.velocity.Y == 0f)}");
			_t++;
		}
	}
}
