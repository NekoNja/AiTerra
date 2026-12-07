using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【闲着时站在烫块上就挪开】11-11 主播:"自动战斗模块偶尔会站在火块上,或者陨石,地刺上"。
	// 走位规划器会给碰伤人块的落点扣分(DodgePlanner.HazardTouch),但小怪一两枪就倒,走位只管几帧,打完人就原地不动了——
	// 测试档在狱石上站了 10 秒掉 150 多血。
	// 刺归自动清陷阱(Harvest.TouchingTrap → StartTraps)去挖;烫的方块(TileID.Sets.TouchDamageHot:狱石、狱石砖、陨石……)
	// 有黑曜石皮时 AutoConsume 会喝,没有就一直烧。这里补最后一环:人闲着(没导航、没干活、身边没怪、脚踩实地)
	// 又连续 TouchTicks 帧碰着烫块,就在左右找最近一块不烫的落脚处,交给 nav2 走过去
	public static class HazardStepOff
	{
		const int TouchTicks = 20, CooldownTicks = 120;
		// 先搜近圈;近圈没有再搜远圈(11-29 天顶档:FTW 的酥脆蜂蜜块 230 也烫,蜂巢里整片都是,16 列内找不到就站着被烫死)
		static readonly (int cols, int rows)[] Rings = { (16, 3), (48, 8) };
		static int _touch, _cool;

		public static void Tick()
		{
			if (_cool > 0) { _cool--; return; }
			Player me = Main.LocalPlayer;
			if (Busy(me) || me.fireWalk || me.HasBuff(BuffID.ObsidianSkin) || !AutoConsume.TouchesHot(me))
			{
				_touch = 0;
				return;
			}
			_touch++;
			if (_touch < TouchTicks) return;
			_touch = 0;
			_cool = CooldownTicks;

			int col = (int)(me.Center.X / 16f);
			int feet = (int)((me.position.Y + me.height - 1f) / 16f);
			foreach (var (c, r) in Candidates(col, feet))
			{
				if (!SafeStand(c, r)) continue;
				int job = NavRunner.Go(c, r);
				DiagLog.Write($"[hazard] 站在烫块上({col},{feet}),走开到 ({c},{r}) nav#{job}");
				return;
			}
			var far = Rings[Rings.Length - 1];
			DiagLog.Write($"[hazard] 站在烫块上({col},{feet}),左右 {far.cols} 列、上下 {far.rows} 行都没找到不烫的落脚地");
		}

		// 有别的事在管身体、或者人不在地上/在空中/挂着,就不插手
		static bool Busy(Player p) =>
			p == null || !p.active || p.dead || Main.gameMenu || Manual.On || Harvest.IsRunning || RecedingNav.Active
			|| NavRunner.Busy || p.velocity.Y != 0f || p.mount.Active || p.grappling[0] >= 0 || p.pulley
			|| Dodge.FoeClose(p);

		// 候选落脚点的顺序:按圈;圈内列距从近到远,同列距先左后右;同一列里先本行,再上下各一行地往外扩(上先下后)
		static IEnumerable<(int c, int r)> Candidates(int col, int feet)
		{
			foreach (var (cols, rows) in Rings)
				for (int d = 1; d <= cols; d++)
					for (int side = -1; side <= 1; side += 2)
					{
						int c = col + side * d;
						yield return (c, feet);
						for (int k = 1; k <= rows; k++)
						{
							yield return (c, feet - k);
							yield return (c, feet + k);
						}
					}
		}

		// (c,r) 是脚所在那行:身子占 c..c+1 两列、r-2..r 三行,得空着、没水;脚下 r+1 两格踩得住;
		// 身子外扩一圈(碰撞框多一像素就会碰到)连同脚下都不能有烫块或刺
		static bool SafeStand(int c, int r)
		{
			for (int y = r - 3; y <= r + 1; y++)
				for (int x = c - 1; x <= c + 2; x++)
					if (!Predicates.InBounds(x, y) || Hurts(Main.tile[x, y])) return false;
			for (int x = c; x <= c + 1; x++)
			{
				if (!Footing(Main.tile[x, r + 1])) return false;
				for (int y = r - 2; y <= r; y++)
				{
					Tile body = Main.tile[x, y];
					if (body.LiquidAmount > 0 || Live(body) && Main.tileSolid[body.TileType] && !Main.tileSolidTop[body.TileType]) return false;
				}
			}
			return true;
		}

		// 有块且没被促动器收起
		static bool Live(Tile t) => t.HasTile && !t.IsActuated;

		static bool Hurts(Tile t) => Live(t) && (TileID.Sets.TouchDamageHot[t.TileType] || NavSnapshot.IsSpike(t.TileType));

		static bool Footing(Tile t) => Live(t) && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]);
	}
}
