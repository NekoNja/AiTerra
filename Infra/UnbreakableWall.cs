using System;
using System.Collections.Generic;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【1.4.5 不可破坏方块墙】(12-02 直播 bug 8:双地牢种子用这种墙把地牢背后的区域封起来,寻路、/mine_item 在 (2672,1106) 一带的泥块上一直硬挖)。
	// 原版 1.4.5 是墙 350(UnbreakableBlockWall):WorldGen.CanKillTile / Projectile.CanExplodeTile 遇到这格背景墙直接 false,
	// 前面的方块挖不动、炸不掉、不能替换/割,打倒对应 boss 后整片换成普通墙(按墙漆低 4 位的档次解封)。
	// tML 1.4.4 里它是 Port145 的模组墙 Port145.Walls.UnbreakableBlockWall(Content/g-seed-dungeon-1128/UnbreakableBlockWall.cs),
	// 编号是加载时动态分的(12-02 那局是 367),不能写死 350/367,这里按内部名 ("Port145", "UnbreakableBlockWall") 查一次缓存。
	// Port145 的 GSeedDungeonWalls(GlobalTile)已经让 WorldGen.CanKillTile / CanExplode 对这种格返回 false,
	// 但寻路快照算挖掘代价(DigTable.FramesWith)只看镐力不问 CanKillTile,于是规划出穿墙的 MineDown/MineForward,执行时挖不掉就卡住。
	// 这里给所有挖/炸判定一个便宜的统一判据:At(x,y) = 这格背景墙是不可破坏墙。寻路里每格都会调,只做一次比较。
	// 没装 Port145、或者世界里没有这种墙:At 永远 false,对别的世界没有任何影响。
	// 注意:Port145 有子开关(GSeedDungeonSwitches.Walls,默认开)能关掉这套规则;关了以后墙还在、方块其实挖得动,这里照样当挖不动(规划线程里不方便 Mod.Call)。
	public static class UnbreakableWall
	{
		public const string Name = "不可破坏墙";

		// -2 = 还没查;-1 = 没有这种墙(没装 Port145 / 旧版没这面墙);>=0 = 墙的类型号
		static volatile int _type = -2;

		public static int Type
		{
			get
			{
				int t = _type;
				return t != -2 ? t : Resolve();
			}
		}

		static int Resolve()
		{
			int t = -1;
			try
			{
				if (ModContent.TryFind<ModWall>("Port145", "UnbreakableBlockWall", out var w)) t = w.Type;
			}
			catch (Exception) { t = -1; }
			// 还在主菜单(模组可能还没加载完)时查不到先不记,进了世界再查
			if (t >= 0 || !Main.gameMenu)
			{
				_type = t;
				try { DiagLog.Write($"[unbreakable_wall] Port145 不可破坏墙 = {(t >= 0 ? "墙 " + t : "没有(没装 Port145 或旧版)")}"); } catch { }
			}
			return t;
		}

		// 这格背景墙是不可破坏墙(格子上的方块挖不动、炸不掉)。越界 false。线程安全(规划线程也调)
		public static bool At(int x, int y)
		{
			int t = _type;
			if (t == -2) t = Resolve();
			if (t < 0 || (uint)x >= (uint)Main.maxTilesX || (uint)y >= (uint)Main.maxTilesY) return false;
			return Main.tile[x, y].WallType == t;
		}

		// 这格有方块、而且被不可破坏墙护着(= 原版 CanKillTile 会因为墙 350 返回 false 的格)
		public static bool Blocks(int x, int y)
		{
			if (!At(x, y)) return false;
			return Main.tile[x, y].HasTile;
		}

		// 给回包/日志的一句话
		public static string Why(int x, int y) =>
			$"({x},{y}) 背后是{Name}(1.4.5 双地牢封锁墙,墙 {Type}),前面的方块挖不动、炸弹炸不掉,打倒对应 boss 解封后才能挖";

		// ===== 封锁圈:"目标在墙后面" =====
		// 原版 1.4.5 UnbreakableWallScan.InsideUnbreakableWalls(Port145 GSeedDungeonPlayer.Scan 同一套):
		// 从这一点往 8 个方向各走 250 格,第一面不可破坏墙是内圈(墙漆 >= 16)就记一位;任意连续 5 个方向里都有记位 = 在封锁圈里。
		// 人和目标一个在圈里、一个在圈外 = 隔着不可破坏墙,挖不过去(只能等解封,或者另有现成通道)。
		// 只在主线程用(/mine_item 选格、寻路失败的说明);按 2×2 格、每帧一份缓存
		public const int ScanDistance = 250;
		static readonly (int dx, int dy)[] Dirs = { (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1) };

		public static bool Inside(int x, int y)
		{
			if (!WorldHas()) return false;
			uint now = Main.GameUpdateCount;
			if (_insideTick != now) { _inside.Clear(); _insideTick = now; }
			long key = ((long)(x >> 1) << 32) | (uint)(y >> 1);
			if (_inside.TryGetValue(key, out bool v)) return v;
			v = Scan(x, y);
			_inside[key] = v;
			return v;
		}

		static readonly Dictionary<long, bool> _inside = new();
		static uint _insideTick = uint.MaxValue;

		static bool Scan(int x, int y)
		{
			int t = Type;
			if (t < 0) return false;
			int bits = 0;
			for (int i = 0; i < Dirs.Length; i++)
				if (LineScan(x, y, Dirs[i].dx, Dirs[i].dy, t)) bits |= 1 << i;
			for (int j = 0; j < Dirs.Length; j++)
			{
				if ((bits & 0x1F) == 0) return false;
				bits = ((bits << 1) & 0xFF) | (bits >> 7);
			}
			return true;
		}

		static bool LineScan(int x, int y, int dx, int dy, int t)
		{
			for (int n = 0; n < ScanDistance; n++)
			{
				if ((uint)x >= (uint)Main.maxTilesX || (uint)y >= (uint)Main.maxTilesY) return false;
				var tile = Main.tile[x, y];
				if (tile.WallType == t) return tile.WallColor >= 16;
				x += dx;
				y += dy;
			}
			return false;
		}

		// a、b 隔着不可破坏墙(一个在封锁圈里、一个在外面)
		public static bool Separated(int ax, int ay, int bx, int by)
		{
			if (!WorldHas()) return false;
			return Inside(ax, ay) != Inside(bx, by);
		}

		// 本地玩家和 (x,y) 隔着不可破坏墙
		public static bool BehindFromPlayer(int x, int y)
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active || !WorldHas()) return false;
			return Separated((int)(p.Center.X / 16f), (int)(p.Center.Y / 16f), x, y);
		}

		// 寻路失败时的说明:目标身体那几格就是不可破坏墙,或者人和目标隔着封锁圈。不是就返回空串
		public static string NavHint(int gx, int gy)
		{
			if (!WorldHas()) return "";
			for (int x = gx - 1; x <= gx + 1; x++)
				for (int y = gy - 3; y <= gy; y++)
					if (Blocks(x, y)) return ";" + Why(x, y);
			if (BehindFromPlayer(gx, gy))
				return $";目标 ({gx},{gy}) 和人隔着{Name}(1.4.5 双地牢封锁圈,一边在圈里一边在圈外),挖不过去、炸不开,打倒对应 boss 解封或者找现成的通道";
			return "";
		}

		// ===== 这个世界有没有这种墙(没有就不做封锁圈扫描)=====
		// 稀疏扫:墙带至少 4 格厚,横竖每 3 格看一格就一定碰得到。联机客户端区块没同步完时可能先扫成"没有",没有的话每 10 秒再扫一次
		static int _worldId = int.MinValue;
		static bool _worldHas;
		static uint _worldScanTick;

		public static bool WorldHas()
		{
			int t = Type;
			if (t < 0 || Main.gameMenu) return false;
			uint now = Main.GameUpdateCount;
			if (_worldId == Main.worldID && (_worldHas || now - _worldScanTick < 600)) return _worldHas;
			_worldId = Main.worldID;
			_worldScanTick = now;
			_worldHas = false;
			for (int x = 0; x < Main.maxTilesX && !_worldHas; x += 3)
				for (int y = 0; y < Main.maxTilesY; y += 3)
					if (Main.tile[x, y].WallType == t) { _worldHas = true; break; }
			return _worldHas;
		}
	}
}
