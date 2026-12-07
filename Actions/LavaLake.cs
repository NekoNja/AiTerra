using System;
using System.Collections.Generic;
using Terraria;

namespace AiTerra
{
	// 地狱岩浆湖(11-17 主播:直通车要能停在岩浆湖上方,肉山平台铺在湖面上)。
	//
	// 醉酒世界地狱中间三分之一是一整片湖(鱼与克:湖面 1666 行、2220~4200 列,1630~1665 全空)。
	// 以前直通车往下挖碰到湖,当成"井里的岩浆"一路浇、一路补井壁,把井壁修进了湖里(3368 那口井 1639~1678 灌满岩浆)。
	// 现在往下看到开阔的湖,就把终点改到湖面上方 StopClear 行;井底台子用石平台
	// (岩浆史莱姆死了留下的岩浆在实心块上会积起来,平台会漏下去;木平台主播说会烧,只用石平台)。
	//
	// 只看【井外】两侧 4~24 列:井自己那三列里的岩浆是井里灌进来的,不能拿来认湖
	public static class LavaLake
	{
		// 台子那一行 = 湖面 - StopClear。掉下去还有一秒多能钩回来;史莱姆的岩浆从平台漏进湖里,溅不到人
		public const int StopClear = 12;
		const int Near = 4, Far = 24;          // 井外这个列范围里找湖面
		const float Share = 0.6f;              // 至少这么多列的岩浆面落在同一行才算湖(地面上的小坑不算)

		// 从哪一行开始往下找:不早于 fromRow,也不高于地狱层上方 40 行(洞穴层的岩浆池不当湖)
		static int ScanTop(int fromRow) => Math.Max(fromRow, Main.UnderworldLayer - 40);

		// 岩浆面:这格是岩浆,上面那格界内、没液体、也不是实心块(平台/空气都行)
		static bool LavaFace(int x, int y) =>
			Predicates.IsLava(x, y)
			&& Predicates.InBounds(x, y - 1) && !Predicates.IsAnyLiquid(x, y - 1) && !Predicates.IsWall(x, y - 1);

		// x 这列往下第一处岩浆面的行号,没有 -1
		static int ColumnSurface(int x, int fromRow)
		{
			int last = Main.maxTilesY - 3;
			for (int y = ScanTop(fromRow); y <= last; y++)
				if (LavaFace(x, y)) return y;
			return -1;
		}

		// col 两侧井外那些列的湖面行(多数列认同的那一行),不是湖 -1
		public static int Surface(int col, int fromRow)
		{
			int probed = 0;
			var faces = new List<int>();   // 按列从左到右记下每列找到的岩浆面
			for (int x = col - Far; x <= col + Far; x++)
			{
				if (Math.Abs(x - col) < Near || !Predicates.InBounds(x, fromRow)) continue;
				probed++;
				int row = ColumnSurface(x, fromRow);
				if (row >= 0) faces.Add(row);
			}
			if (probed == 0) return -1;

			// 出现最多的那一行;一样多时取最先(最左)出现的
			int pick = -1, votes = 0;
			for (int i = 0; i < faces.Count; i++)
			{
				if (faces.IndexOf(faces[i]) != i) continue;   // 这一行前面已经数过
				int c = 0;
				foreach (int r in faces) if (r == faces[i]) c++;
				if (c > votes) (pick, votes) = (faces[i], c);
			}
			return votes >= probed * Share ? pick : -1;
		}

		// 直通车在这口井该停在哪一行(脚那一行),不是湖 -1。一般停在湖面上方 StopClear+1 行;
		// 井自己那三列里更早就见到岩浆(井里灌进来了),改停在那摊岩浆上面两行,台子正好压在岩浆顶上
		public static int StopRow(int col, int fromRow)
		{
			int lake = Surface(col, fromRow);
			if (lake < 0) return -1;
			int stop = lake - StopClear - 1;
			for (int y = ScanTop(fromRow); y < lake; y++)
			{
				bool shaftLava = Predicates.IsLava(col - 1, y) || Predicates.IsLava(col, y) || Predicates.IsLava(col + 1, y);
				if (!shaftLava) continue;
				return Math.Min(stop, y - 2);
			}
			return stop;
		}
	}
}
