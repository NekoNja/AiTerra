using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 一只 boss 的资料。数值那几项 Dodge.Rule 每帧照着执行(0 / false = 不约束);HowItFights 只是给 agent 读的一段英文说明,
	// 它照不照做没人管,所以真要守住的东西必须落在数值上。
	// 11-04 起 14 只都有数值,除克苏鲁之眼外都是按原版打法估的起步值,没逐个实测:
	//   ChargeSpeed 大约取它冲刺速度的六成,巡航时够不着、一起冲就过线;
	//   KeepMin/KeepMax 是碰撞箱【边缘】之间的水平间距(格),不是中心距 —— 史莱姆王 6 格宽,写 8 就是边上空 8 格;
	//   MaxAbove 只给"人太高会脱战/该贴地打"的 boss。
	// 调参看 jump_trace.log:"[dodge] 规则接管 charge X px/f" 没出现就调低 ChargeSpeed,巡航也出现就调高;
	// too far / too close 来回跳就把距离带放宽
	public class BossInfo
	{
		public string HowItFights = "";
		public float ChargeSpeed = 4.5f;   // px/帧,速度到这里才算起冲
		public bool Charges;               // 冲刺型:冲过来时让出它的冲刺线
		// 头常年悬在人头顶的(骷髅王、机械骷髅王):整只在我上方几格时水平间距为 0 也不算贴脸。
		// 真打到人的是手拍下来和头转圈撞,那两样按 Charges 躲(1104 骷髅王不这么分,too close 接管 351 次,人在它脚下小跳一整场还挨 13 下)
		public bool Hovers;
		public int KeepMin, KeepMax;       // 水平距离带,格
		public int MaxAbove;               // 人比它高出这么多格以上就往下走
	}

	public static class BossBook
	{
		// /bossbook 切换:关掉后 For 一律给空串(只停说明文字,数值约束照旧),对照"说明到底有没有用"
		public static bool UseKnowledge = true;

		// 资料表。顺序有用:Seed 补配置时,没有 boss 标志的那几条按这里的顺序追加
		static readonly Dictionary<int, BossInfo> Book = BuildBook();

		static Dictionary<int, BossInfo> BuildBook()
		{
			var book = new Dictionary<int, BossInfo>();
			void Add(int id, string text, int min = 0, int max = 0, int above = 0, float charge = 0f, bool hovers = false)
			{
				// charge 给了(>0)就是冲刺型,速度就是它;没给 = 不冲,速度留默认
				var info = new BossInfo { HowItFights = text, KeepMin = min, KeepMax = max, MaxAbove = above, Hovers = hovers };
				if (charge > 0f) { info.Charges = true; info.ChargeSpeed = charge; }
				book.Add(id, info);
			}
			// 克苏鲁之眼:唯一实测过的一条。离太远/飞太高它就算脱战消失,所以带要收得住
			Add(NPCID.EyeofCthulhu, Notes.EyeofCthulhu, min: 20, max: 30, above: 25, charge: 4.5f);
			// 石巨人:11-10 实测拳头在身子两边蓄力,贴身时一出手就到脸上;18 格外拳头要飞十几帧,来得及让。
			// 祭坛房 65 格宽,上限别放到 40 以外的墙角
			Add(NPCID.Golem, Notes.Golem, min: 18, max: 40);
			// 史莱姆王:跳和传送不算冲刺;离远了它直接传送到身上。1104_134830 边上只空 2~3 格时被连压 69 血,下限起步 8
			Add(NPCID.KingSlime, Notes.KingSlime, min: 8, max: 30);
			// 克苏鲁之脑:二阶段传到身边再上下撞(约 8px/帧);猩红洞矮,飞高只会顶天花板
			Add(NPCID.BrainofCthulhu, Notes.BrainofCthulhu, min: 8, max: 30, above: 12, charge: 5f);
			// 世界吞噬者:头出土冲人约 8px/帧,身段归到头上(见 Canon)。不设下限:身段从脚下深处穿过时水平差很小,
			// 设了会被"太近"赶着满场跑,而这场光靠规划器本来就 0 受击
			Add(NPCID.EaterofWorldsHead, Notes.EaterofWorldsHead, max: 45, above: 25, charge: 5f);
			// 骷髅王:手拍 6~8px/帧,二阶段头转圈撞 9 以上;手也归到头上,手一加速就按冲刺躲
			Add(NPCID.SkeletronHead, Notes.SkeletronHead, min: 12, max: 35, above: 20, charge: 5f, hovers: true);
			// 双子(激光眼归这条):魔焰眼冲 11~15px/帧,激光眼一阶段 9 左右;说明里 30 格内危险、守 40 格,带取 25~50,空战不限高
			Add(NPCID.Spazmatism, Notes.Spazmatism, min: 25, max: 50, charge: 6f);
			// 毁灭者:头直冲 8~10px/帧;身子极长,上限 60 免得被"太远"拉回去撞身子;不设下限,理由同世吞
			Add(NPCID.TheDestroyer, Notes.TheDestroyer, max: 60, charge: 5f);
			// 机械骷髅王:二阶段头转圈 10px/帧,锯和钳子也扑人(都归到头上)
			Add(NPCID.SkeletronPrime, Notes.SkeletronPrime, min: 15, max: 40, charge: 5f, hovers: true);
			// 世纪之花:一阶段 3~4px/帧,二阶段扑人 6~7;钩子也归这条,甩得快又常钉在人旁边,速度门槛抬到 6 少误判。
			// 下限 35 是 11-09 主播定的("距离拉开远一倍就很好打了例如35格";平台2 上人在它 10~20 格,种子 12 次 302 血)。
			// 钩子/触手钉在旁边墙上不会被算太近:Dodge.Rule 盯它们时按本体量距离
			Add(NPCID.Plantera, Notes.Plantera, min: 35, max: 45, above: 12, charge: 6f);
			// 光之女皇:11-11 起步值没调过。会横冲穿过人。不设水平带:她悬在头顶只横偏 0~150px,
			// 设了 22 格就一直判太近往外推,推到场地尽头被困(11-11 第四场)
			Add(NPCID.HallowBoss, Notes.HallowBoss, charge: 12f);
			// 蜂王:横冲 12~16px/帧,标准冲刺型;出丛林会狂暴别拉太远;她在头顶放蜂时人在下面,别反过来高她太多
			Add(NPCID.QueenBee, Notes.QueenBee, min: 12, max: 40, above: 20, charge: 6f);
			// 独眼巨鹿:地面慢走不冲刺。人离远或飞高它就下碎屑雨、再远进无敌影子状态,所以只管"别远、别高";脚下没接触伤害,不设下限
			Add(NPCID.Deerclops, Notes.Deerclops, max: 15, above: 8);
			// 饿鬼(比肉山近时 Boss() 取到它):脱落的会扑人。不设上限 —— 离它远是好事,追肉山的距离归肉山那条
			Add(NPCID.TheHungry, Notes.TheHungry, min: 8, charge: 4f);
			// 肉山:只横推,不算冲刺。60 格宽的带取中间(近了被饿鬼和嘴咬,远了被激光扫);竖直没意义,不设高度。
			// 扔雷管那段的手归 WofFight,走位照这条
			Add(NPCID.WallofFlesh, Notes.WallofFlesh, min: 20, max: 45);
			return book;
		}

		// 部件 → 本体。Boss() 拿到的可能是蠕虫中间一节、骷髅王的手,资料按本体那条查
		static readonly Dictionary<int, int> BodyOf = BuildBodies();

		static Dictionary<int, int> BuildBodies()
		{
			var map = new Dictionary<int, int>();
			void Parts(int body, params int[] parts) { foreach (int part in parts) map[part] = body; }
			Parts(NPCID.TheDestroyer, NPCID.TheDestroyerBody, NPCID.TheDestroyerTail, NPCID.Probe);
			Parts(NPCID.SkeletronPrime, NPCID.PrimeCannon, NPCID.PrimeSaw, NPCID.PrimeVice, NPCID.PrimeLaser);
			Parts(NPCID.EaterofWorldsHead, NPCID.EaterofWorldsBody, NPCID.EaterofWorldsTail);
			Parts(NPCID.SkeletronHead, NPCID.SkeletronHand);
			// 肉眼归肉山;饿鬼 II 归饿鬼那条(饿鬼自己不往肉山归,它有单独的距离)
			Parts(NPCID.WallofFlesh, NPCID.WallofFleshEye);
			Parts(NPCID.TheHungry, NPCID.TheHungryII);
			Parts(NPCID.Spazmatism, NPCID.Retinazer);
			Parts(NPCID.Golem, NPCID.GolemHead, NPCID.GolemFistLeft, NPCID.GolemFistRight, NPCID.GolemHeadFree);
			Parts(NPCID.Plantera, NPCID.PlanterasTentacle, NPCID.PlanterasHook);
			// 11-28 G4:月总头/手/真眼归心核。Dodge.TrackArena 按 Canonical 比"是不是同一只",不归一的话焦点每换一块
			// 战斗区域就按人当时的位置重设一次(11-27 日志 "战斗区域 中心(3598,271)…for 月亮领主")。表里没有月总,距离带不受影响
			Parts(NPCID.MoonLordCore, NPCID.MoonLordHead, NPCID.MoonLordHand, NPCID.MoonLordFreeEye);
			return map;
		}

		// 天顶世界的机械魔美杜莎(11-29):本体是机械骷髅王,毁灭者的头钉在它下面、双子挂两边。它在场时这几样全归机械骷髅王,
		// 走位焦点在它们之间换不会重设战斗区域
		static readonly HashSet<int> MechQueenLimbs = new()
		{
			NPCID.TheDestroyer, NPCID.TheDestroyerBody, NPCID.TheDestroyerTail, NPCID.Probe, NPCID.Retinazer, NPCID.Spazmatism,
		};

		static int Canon(int npcType)
		{
			if (NPC.IsMechQueenUp && MechQueenLimbs.Contains(npcType)) return NPCID.SkeletronPrime;
			return BodyOf.TryGetValue(npcType, out int body) ? body : npcType;
		}

		public static int Canonical(int npcType) => Canon(npcType);

		// 查不到时给的空资料(全 0,不约束)。别改它的字段:所有查不到的 boss 共用这一份
		static readonly BossInfo Blank = new();

		public static BossInfo Of(int npcType) => Book.TryGetValue(Canon(npcType), out var info) ? info : Blank;

		// 配置里的覆盖,按 NPC id 存(配置写的是名字,解析一次,之后查表不比字符串)
		static readonly Dictionary<int, BossOverride> Overrides = new();

		// 给配置列表补齐:游戏里每只 boss 一条(含模组 boss,ContentSamples 里 SetDefaults 过的实例 boss 标志是准的),
		// 再补资料表里有、却不带 boss 标志的(世吞的头、饿鬼)。已经有同名条目的不动
		public static void Seed(List<BossOverride> list)
		{
			if (list == null) return;
			var named = new HashSet<string>(list.Where(o => o?.Boss != null).Select(o => o.Boss));
			var flagged = ContentSamples.NpcsByNetId.Where(kv => kv.Value != null && kv.Value.boss).Select(kv => kv.Key);
			foreach (int id in flagged.Concat(Book.Keys))
			{
				string name = Lang.GetNPCNameValue(id);
				if (string.IsNullOrWhiteSpace(name) || !named.Add(name)) continue;
				string text = Book.TryGetValue(id, out var info) ? info.HowItFights ?? "" : "";
				list.Add(new BossOverride { Boss = name, Enabled = true, HowItFights = text });
			}
		}

		public static void SetOverrides(List<BossOverride> list)
		{
			Overrides.Clear();
			if (list == null) return;
			foreach (var entry in list.Where(e => e != null && !string.IsNullOrWhiteSpace(e.Boss)))
			{
				int id = IdOf(entry.Boss.Trim());
				if (id != 0) Overrides[id] = entry;
				else DiagLog.Write($"[bossbook] \"{entry.Boss}\" 对不上任何 boss,这条没用上");
			}
			int disabled = Overrides.Values.Count(e => !e.Enabled);
			DiagLog.Write($"[bossbook] {Overrides.Count} 条,其中 {disabled} 条关着");
		}

		// 名字 → id,所有 NPC 都认(不只表里那些);认不出 = 0
		static int IdOf(string name) => ContentSamples.NpcsByNetId.Keys.FirstOrDefault(id => Lang.GetNPCNameValue(id) == name);

		// 覆盖也按本体查:部件跟着本体那条走
		static BossOverride Override(int npcType) => Overrides.GetValueOrDefault(Canon(npcType));

		// 场上每只有说明的 boss 一段(按本体去重),锁定的那只排第一
		public static List<(string Name, string Text)> OnField(int lockedType)
		{
			var done = new HashSet<int>();
			var result = new List<(string Name, string Text)>();
			var onField = Main.npc.Take(Main.maxNPCs).Where(n => n != null && n.active && !n.friendly).Select(n => n.type);
			foreach (int body in onField.Prepend(lockedType).Select(Canon))
			{
				if (!done.Add(body)) continue;
				string text = For(body);
				if (!string.IsNullOrEmpty(text)) result.Add((Lang.GetNPCNameValue(body), text));
			}
			return result;
		}

		// 这只 boss 现在该给 agent 的说明:开关关着给空;配置覆盖了就按覆盖(关掉的条目给空);没覆盖用表里的
		public static string For(int npcType) => !UseKnowledge ? "" : Override(npcType) switch
		{
			null => Of(npcType).HowItFights,
			{ Enabled: true } custom => custom.HowItFights,
			_ => "",
		};

		// 各 boss 的英文说明原文(数据,一个字都别改:配置里留空的条目、对照实验都按这些原文走)
		static class Notes
		{
			public const string EyeofCthulhu =
				"The Eye of Cthulhu usually hovers above the player, winds up for a moment, then charges "
				+ "in a straight line at where the player is. It takes horizontal speed. Standing still "
				+ "waiting for it to come down means getting hit. It also summons Servant minions. Keep it "
				+ "within about 20-30 cells horizontally and never gain more than ~25 cells of height above "
				+ "it: if the gap opens past 40 cells, or I climb far above it, it counts as having left the "
				+ "fight and despawns, so staying in range matters more than maximizing distance. The arena "
				+ "floors are about 6 cells apart; use them to reset height instead of flying straight up.";

			public const string Golem =
				"Golem fights inside the Lihzahrd altar room. Its two fists wind up next to its body for "
				+ "half a second, then fly in a straight line at where the player was (speed 12, up to 20 "
				+ "when it is hurt) and do not home. Standing next to the body means a fist lands the frame "
				+ "it launches, so keep 18+ cells away horizontally. In phase two the head detaches, hovers "
				+ "and fires eye beams.";

			public const string KingSlime =
				"King Slime in one sentence: keep away from it and never stop. It teleports onto the "
				+ "player, and touching it after the teleport hurts. Standing still makes that easy to eat, "
				+ "so keep moving at all times.";

			public const string BrainofCthulhu =
				"The Brain of Cthulhu has two phases. In phase one the Brain itself is invulnerable; "
				+ "attack the Creepers on the field and clear them all first. The Brain shows itself the "
				+ "moment they are gone. Creepers are one-time and do not respawn. In phase two the Brain "
				+ "teleports near the player and then rams. Touching a Creeper or the Brain hurts the whole "
				+ "fight. The arena is a square room; backing off soon hits a wall, so just opening distance "
				+ "does not work well here. While Creepers remain and I use a melee weapon, being below them "
				+ "is safer than above; they ram along the line from the Brain to the player. Keep them on "
				+ "the line between me and the Brain when possible.";

			public const string EaterofWorldsHead =
				"The Eater of Worlds is a worm dozens of segments long; it tunnels through walls and dirt, "
				+ "and its whole body hurts on contact. Nothing fancy: just do not touch it. No need to go "
				+ "far away. Keep a distance where it cannot graze me and keep shooting. The distance you "
				+ "are given is to the nearest segment, not the head. The body does contact damage too.";

			public const string SkeletronHead =
				"Skeletron has a head and two hands. Hit the hands first while both are there. After one "
				+ "hand is down it starts firing skull shots on curved paths, faster once both hands are "
				+ "gone. Then watch the shots and dodge them. Every so often its head suddenly spins at high "
				+ "speed and rams. Stay away from the head when it moves fast; once it speeds up, stay off "
				+ "its path. Keep distance from both the hands and the head. The grappling hook can "
				+ "instantly change direction or gain height, avoiding the one sweeping in. Only running "
				+ "left and right on the ground leaves one dimension to dodge in, and the homing skulls will "
				+ "hit us a lot. The hook can go up, or down-left and down-right. In this fight, changing "
				+ "height often dodges better than running sideways. Once both hands are down, vertical "
				+ "movement is more useful.";

			public const string Spazmatism =
				"The Twins are two eyes flying separately; attack Spazmatism first. Avoiding contact comes "
				+ "first. Phase one movement: when I close in it backs off, when I back off it follows, so "
				+ "the horizontal distance cannot really be controlled; moving toward it only runs me "
				+ "head-on into its shots. Within 30 cells is dangerous: its flamethrower reaches there and "
				+ "its charges leave no time to react; stay farther, about 40 cells. In phase one Spazmatism "
				+ "chases me whenever it is not charging: never stop moving vertically. Dodging a charge "
				+ "needs a change of direction both horizontally and vertically; it locks onto where I was "
				+ "when the charge started. The Spazmatism health_percent in threats at or below 50 means "
				+ "phase two: it sheds its shell, then loops between breathing fire and charging six times "
				+ "in a row. The fire is a continuous stream, not separate shots; standing in it hurts every "
				+ "frame, so the moment the fire starts hitting me, leave; the closer I am, the worse it "
				+ "burns. In phase two, stay away from Spazmatism at all times, not only while it breathes "
				+ "fire. Those six charges hurt more than the fire, and each one will get close for an "
				+ "instant; dodge that by changing direction: it locks onto where I was when the charge "
				+ "started, so one step sideways or vertically makes it miss. How to tell it is charging: "
				+ "Spazmatism's speed_cells_per_second in threats close to its top_speed_in_the_last_second "
				+ "is the charge itself; when the speed drops, that round of charges is over, which is the "
				+ "window to open distance and deal damage. Spazmatism's shots carry a debuff, so one hit "
				+ "costs more than its damage number. Retinazer's danger is its ram, not its laser. It keeps "
				+ "its distance in both phases; its laser barely hurts in phase one and only a little more "
				+ "in phase two, not worth scrambling to dodge; but one ram is a big chunk of health. Treat "
				+ "both eyes as things that ram, and do not ignore Retinazer just because I am fighting "
				+ "Spazmatism. There are always two eyes on the field; count both when dodging. threats "
				+ "shows where the other one is. Running from one often runs straight into the other; the "
				+ "real dodge is toward the side where neither is. When caught between the two, get away "
				+ "from Spazmatism first.";

			public const string TheDestroyer =
				"The Destroyer is a very long mechanical worm. Its head must never hit me, and stay away "
				+ "from the body too. Clear the Probe minions if needed.";

			public const string SkeletronPrime =
				"Stay away from "
				+ "Skeletron Prime's head.";

			public const string Plantera =
				"Plantera has two phases; it enters phase two at half health. In phase one circle around "
				+ "it: keep about 40 cells away and keep moving along the circle, looping up-left and "
				+ "down-right. What matters is that my path always wraps around it. In phase two stop "
				+ "circling and just open distance and dodge normally. In phase two it grows tentacles; a "
				+ "tentacle hurts more than the body, and they lash out right next to me. threats shows "
				+ "where the tentacles are; being far from the body is not being far from a tentacle, so "
				+ "measure distance to the nearest tentacle.";

			public const string HallowBoss =
				"The Empress of Light must be fought at night; during the day every attack does 9999 "
				+ "damage. She dashes horizontally through the player, fires homing prismatic bolts, lays "
				+ "down walls of ethereal lances that freeze for one second as a warning then fly straight, "
				+ "spins sun-dance beams out from her centre, and leaves everlasting rainbow trails that "
				+ "spiral outward. Keep moving sideways along the arena instead of standing under her.";

			public const string QueenBee =
				"When Queen Bee hovers above my head, move horizontally. When it is at about my height and "
				+ "charging sideways at me, move vertically.";

			public const string Deerclops =
				"Stay level with the boss as much as possible. It does little damage and there is no "
				+ "contact damage under its feet. Always stay within a few cells of it.";

			public const string TheHungry =
				"The Hungry are a string of minions hanging off the Wall of Flesh; they reach far and hurt "
				+ "on contact. Keep a safe distance of ten cells from them. When this conflicts with the "
				+ "Wall of Flesh distance rule, this one wins.";

			public const string WallofFlesh =
				"The Wall of Flesh is a wall spanning the whole screen, pushing from one end of the "
				+ "Underworld to the other; it only moves horizontally and never stops. A string of minions "
				+ "called The Hungry hangs off it, reaching far, and they hurt on contact too. Run away from "
				+ "it, shooting as I go. The distance is a band of about 60 cells, and neither end is safe: "
				+ "too far and its laser sweeps me, too close and The Hungry hit me. Overshoot and come "
				+ "back, too close and back off, always staying in the middle of the band; read the Wall of "
				+ "Flesh's cells_to_my_right in threats to tell which end I have drifted to. Whenever its "
				+ "laser shows up in incoming_projectiles, keep moving without a pause; stopping for a "
				+ "moment gets me swept. That does not mean running far away. The goal is to keep moving "
				+ "inside the band, not to open distance. The lower its health, the faster it pushes. The "
				+ "arena is completely flat, and jumping is pointless: it neither dodges it nor reaches it,";
		}
	}

	// /bossbook:开关 boss 说明(对照实验),只改 BossBook.UseKnowledge
	public class BossKnowledgeCommand : ModCommand
	{
		const string Verb = "bossbook";
		public override CommandType Type => CommandType.Chat;
		public override string Command => Verb;
		public override string Usage => "/" + Verb;
		public override string Description => "开关 boss 背板,用来做对照实验";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			bool on = BossBook.UseKnowledge = !BossBook.UseKnowledge;
			Main.NewText("[AiTerra] boss playbook " + (on ? "ON" : "OFF"), 200, 200, 120);
			DiagLog.Write("[bossbook] UseKnowledge=" + on);
		}
	}
}
