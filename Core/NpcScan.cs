using System;
using Terraria;

namespace AiTerra
{
	// 在 Main.npc[0..maxNPCs) 里挑"最近的某种 NPC"。距离怎么量由调用方给(像素平方、格数都行),
	// 只比大小:更小才换,一样近的留下标小的
	public static class NpcScan
	{
		public static int Nearest(Func<NPC, bool> which, Func<NPC, float> metric, out float best)
		{
			int found = -1;
			best = float.MaxValue;
			for (int k = 0; k < Main.maxNPCs; k++)
			{
				NPC n = Main.npc[k];
				if (n is not { active: true } || !which(n)) continue;
				float m = metric(n);
				if (m < best) (found, best) = (k, m);
			}
			return found;
		}
	}
}
