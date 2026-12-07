using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Port = AiTerra.JevariaCombat;

namespace AiTerra
{
	// ── 【传奇难度肉前 boss 的打法规则】(12-01 下午,主播:「现有模型打传奇难度异常吃力,至少测试完史莱姆王、克苏鲁之眼」)
	// 规则只给规划器一个"偏好"(权重见各自常量),躲不开的硬安全还是规划器管。开关都在 /combat_tune(见 DodgePlanner.LegendTune)
	public static partial class Dodge
	{
		// 【克眼:一直横着跑放风筝】
		// 原版(tML NPC.cs aiStyle 4,DodgePlanner.FillEye 照抄):普通冲刺朝"起冲那一帧人在哪"直线冲(FTW 一阶段 8、二阶段 8.2~10.6 px/帧),
		// 二阶段血 < 50% 的连冲速度 20、瞄"人 − 人速度×10"(在人身后)。所以人只要一直朝一个方向满速跑:
		// 普通冲刺冲到人原来的位置时人已经走开 100 多 px,连冲瞄的点本来就在人身后;最危险的是站着打、或者正在掉头。
		// 12-01 基线三场全死:都在场地里左右小步晃、被一路压到底层再压进旁边的坑。现在:
		//   定一个方向满速跑(赫尔墨斯靴 6 px/帧),跑到离场地边 EyeTurnCells 格才掉头;
		//   它在悬停/变身(不冲)时,前面地方不到 EyeHoverTurnCells 格、身后地方多一倍以上就提前掉头,把掉头放在安全的时候;
		//   场地框对克眼放到整座场地宽(SetSiteBox),40 格宽的框跑两秒就到头。
		// 【12-01 傍晚:默认关】两组只切这一项的 A/B 都说它没用:正常模式各 4 场两边都 4 胜,开着平均挨 485 血、关着 445 血且略快;
		// 战斗重构会话 test_god 各 5 场,开着本应掉血多 45%,多出来的全是克苏鲁之仆(一直跑把仆从越拖越多,被克眼本体打的两边一样)。
		// 克眼从 0/2 到全胜靠的是场地框那几项(框底只算铺齐的层、不许掉出最底层)。关掉时克眼的场地框也回到 40 格宽。
		// /combat_tune {"eye_kite":true} 可以再开
		public static bool EyeKite = false;
		public static float EyeKiteWeight = 3f, EyeTurnCells = 12f, EyeHoverTurnCells = 45f, EyeSpinNearCells = 20f;
		static int _eyeSide;
		public static int EyeKiteTurns;

		static DodgeAction? EyeKiteRule(Player p, out string why)
		{
			why = "";
			if (!EyeKite) return null;
			int h = NPC.FindFirstNPC(NPCID.EyeofCthulhu);
			if (h < 0) { _eyeSide = 0; return null; }
			var n = Main.npc[h];
			bool me = n.target == p.whoAmI || (n.target < 0 || n.target >= Main.maxPlayers) && ClosestPlayer(n) == p.whoAmI;
			Vector2 d = p.Center - n.Center;
			if (!me)
			{
				// 盯队友:离它 15 格内就背着它走开,别跟队友挤在一条冲刺线上
				if (d.Length() > 15f * 16f) return null;
				why = $"克眼盯队友,离它 {d.Length() / 16f:0}格,背着它走开";
				return RuleAction(d.X >= 0f ? Dir.Right : Dir.Left, Size.Small, Size.None);
			}
			bool box = _planner.ArenaBox && _planner.ArenaRight > _planner.ArenaLeft;
			float RoomOf(int side) => !box ? 9999f * 16f : side > 0 ? _planner.ArenaRight - p.Center.X : p.Center.X - _planner.ArenaLeft;
			int ai0 = (int)n.ai[0], ai1 = (int)n.ai[1];
			bool calm = (ai0 == 0 || ai0 == 3) && ai1 == 0 || ai0 == 1 || ai0 == 2;   // 悬停 / 变身转圈:这时候掉头不迎着冲刺
			if (_eyeSide == 0) _eyeSide = RoomOf(1) >= RoomOf(-1) ? 1 : -1;
			float ahead = RoomOf(_eyeSide), behind = RoomOf(-_eyeSide);
			string turn = "";
			// 变身转圈(ai0 1/2)不冲刺,只放仆从(FTW 还反弹弹幕):人一直跑会把它甩出 60 格,打不着。离它 EyeSpinNearCells 格以外就掉头朝它跑
			bool spin = ai0 == 1 || ai0 == 2;
			int toward = d.X > 0f ? -1 : 1;
			bool approach = spin && System.MathF.Abs(d.X) > EyeSpinNearCells * 16f && RoomOf(toward) > EyeTurnCells * 16f;
			if (approach)
			{
				if (_eyeSide != toward) { _eyeSide = toward; EyeKiteTurns++; }
				turn = $"它在转圈(离{System.MathF.Abs(d.X) / 16f:0}格),朝它靠近,";
			}
			else if (ahead < EyeTurnCells * 16f && behind > ahead)
			{ _eyeSide = -_eyeSide; EyeKiteTurns++; turn = "到边掉头,"; }
			else if (calm && ahead < EyeHoverTurnCells * 16f && behind > ahead * 2f)
			{ _eyeSide = -_eyeSide; EyeKiteTurns++; turn = "趁它不冲提前掉头,"; }
			ahead = RoomOf(_eyeSide);
			why = $"克眼{(ai0 >= 3 ? "二阶段" : ai0 >= 1 ? "变身" : "一阶段")}(ai1={ai1}),{turn}往{(_eyeSide > 0 ? "右" : "左")}一直跑(前面{System.MathF.Min(ahead, 999f * 16f) / 16f:0}格)";
			return RuleAction(_eyeSide > 0 ? Dir.Right : Dir.Left, Size.Small, Size.None);
		}

		// 【史王:待在高层、同层横着拉开】
		// 原版(aiStyle 15,DodgePlanner.KingStep 照抄):FTW 史王开打时 2.5 倍大(245×230px,15×14 格),血越少越小;
		// 地上蓄力后朝人跳,普通跳只升 6.7 格,每第 4 下高跳升 17.6 格;落地时人不在它脚下就落在平台上(所以会一层层爬上来)。
		// 和人竖着差 10 格以上(或看不见人)累计 5 秒就瞬移:落点在人左右 7~10 格、再往下掉到第一块【实心】方块上 —— 平台接不住,
		// 所以在平台堆里它总是瞬移回地面。12-01 基线/上一版输的几场:人在 40 格宽的框和"离太近"规则之间来回拉扯、被它砸在身上连挨三下。
		// v6:场地框放到整座场地宽;它一开始瞬移就背着落点跑;它够得着的高度带(高跳 17.6 格)里横着不到 20 格就背着它跑;
		// 前面没地方了甩钩上一层翻过去。不再往高层爬(v5 往上爬让它一直攒瞬移计时、落在人身上,4 场全输)。和别的规则一样只是偏好,躲不开时规划器说了算
		public static bool KingKite = true;
		public static float KingKiteWeight = 2.5f, KingGapCells = 20f, KingTurnCells = 15f, KingReachCells = 18f, KingTeleClearCells = 4f;

		// 原版 aiStyle 15 的体型(不含瞬移缩放):(血比×0.5+0.75)×(FTW 时 2−(1−血比))×98
		static float KingFullWidth(NPC n)
		{
			float lf = n.lifeMax > 0 ? (float)n.life / n.lifeMax : 1f;
			float s = (lf * 0.5f + 0.75f) * (Main.getGoodWorld ? 2f - (1f - lf) : 1f);
			return 98f * s;
		}
		public static int KingKiteClimbs;

		static DodgeAction? KingKiteRule(Player p, out string why)
		{
			why = "";
			if (!KingKite) return null;
			int h = NPC.FindFirstNPC(NPCID.KingSlime);
			if (h < 0) return null;
			var n = Main.npc[h];
			if (n.ai[1] == 6f) return null;   // 刚瞬移落地那 30 帧交给规划器
			bool me = n.target == p.whoAmI || (n.target < 0 || n.target >= Main.maxPlayers) && ClosestPlayer(n) == p.whoAmI;
			bool box = _planner.ArenaBox && _planner.ArenaRight > _planner.ArenaLeft;
			float RoomOf(int side) => !box ? 9999f * 16f : side > 0 ? _planner.ArenaRight - p.Center.X : p.Center.X - _planner.ArenaLeft;
			Vector2 d = p.Center - n.Center;
			// 【瞬移:提前跑开落点】ai1=5 是 60 帧缩小,第 60 帧出现在落点(单机 localAI[1..2];联机按 DodgePlanner 记下的"被盯玩家脚底"猜)。
			// 人离太久(原版 localAI0 ≥ 360)它直接落在人脚下,出现时 2.5 倍大(15 格宽):规划器只看 30 帧,看见时往往已经跑不出一个身位。
			// 一开始缩就背着落点横着跑,跑出 KingTeleClearCells 格就不管了
			if (n.ai[1] == 5f)
			{
				if (!Port.DodgePlanner.KingTeleDest(n, out Vector2 dest)) return null;
				float dx = p.Center.X - dest.X;
				float clear = KingFullWidth(n) * 0.5f + p.width * 0.5f + KingTeleClearCells * 16f;   // 缩小中的宽度不算,按落地后长回去的算
				if (System.MathF.Abs(dx) > clear) return null;
				int side = dx >= 0f ? 1 : -1;
				if (RoomOf(side) < KingTurnCells * 16f) side = -side;
				why = $"史王瞬移中(第{n.ai[0]:0}/60帧),落点离我{dx / 16f:0}格,往{(side > 0 ? "右" : "左")}跑开";
				return RuleAction(side > 0 ? Dir.Right : Dir.Left, Size.Small, Size.None);
			}
			float gapX = System.MathF.Abs(d.X) - n.width * 0.5f - p.width * 0.5f;
			// 它够得着的高度带:人脚底比它头顶高出不到 KingReachCells 格(高跳能升 17.6 格),到它脚底下 2 格(落下来/穿平台)
			bool band = p.Bottom.Y > n.Top.Y - KingReachCells * 16f && p.Top.Y < n.Bottom.Y + 2f * 16f;
			int away = d.X >= 0f ? 1 : -1;
			int layer = _planner.LayerNow, top = _planner.ArenaLayers - 1;
			if (band && gapX < KingGapCells * 16f)
			{
				if (RoomOf(away) < KingTurnCells * 16f && box && layer >= 0 && layer < top)
				{
					KingKiteClimbs++;
					why = $"史王贴着({gapX / 16f:0}格),{(away > 0 ? "右" : "左")}边没地方,往上换层";
					return RuleAction(Dir.Up, Size.None, Size.Medium);
				}
				why = $"史王{(me ? "" : "(盯队友)")}够得着我(高差{(n.Top.Y - p.Bottom.Y) / 16f:0}格),横着只隔{gapX / 16f:0}格,背着它往{(away > 0 ? "右" : "左")}跑";
				return RuleAction(away > 0 ? Dir.Right : Dir.Left, Size.Small, Size.None);
			}
			return null;
		}

		public static string LegendRulesJson() =>
			"{\"eye_kite\":" + (EyeKite ? "true" : "false") + ",\"eye_kite_turns\":" + EyeKiteTurns + ",\"king_kite\":" + (KingKite ? "true" : "false") + ",\"king_climbs\":" + KingKiteClimbs + "}";
	}
}
