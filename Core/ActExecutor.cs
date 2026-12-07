using Terraria;

namespace AiTerra
{
	// 人站在哪一格:所有"相对人"的坐标都以它为 [0,0],[0,1] 就是脚踩的那块。
	// 原来这里还有一套调试用的动作脚本(/act),12-04 主播定删掉;只剩这两个换算,几百处调用照旧走这个类名
	public static class ActExecutor
	{
		const float Cell = 16f;

		// 列:身体 20 像素宽,通常压着两三列,取压得最多的那列;正好一边一半时算左边那列
		public static int OriginCx(Player p)
		{
			float left = p.position.X, right = left + p.width;
			int leftCol = (int)(left / Cell);
			int rightCol = (int)((right - 1) / Cell);

			// 从右往左比,用 >= 让平手时靠左的那列胜出
			int chosen = leftCol;
			float most = float.NegativeInfinity;
			for (int col = rightCol; col >= leftCol; col--)
			{
				float colLeft = col * Cell;
				float covered = System.MathF.Min(right, colLeft + Cell) - System.MathF.Max(left, colLeft);
				if (covered >= most)
				{
					most = covered;
					chosen = col;
				}
			}
			return chosen;
		}

		// 行:脚底往上抬 2 像素再取格。站在地上时得到的是人占着的那格,而不是脚下的地面
		public static int OriginCy(Player p)
		{
			float feet = p.position.Y + p.height;
			return (int)((feet - 2f) / Cell);
		}
	}
}
