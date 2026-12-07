using System.Collections.Generic;
using System.Linq;
using Terraria;

namespace AiTerra
{
	// 原版(1.4.4)世界生成时各种箱子的主战利品。11-18 按 IL 核对:WorldGen.AddBuriedChest 和它的 13 个调用者
	// (MakeDungeon、IslandHouse、Pyramid、templePart2、Spread.Spider、GrowLivingTreePassageRoom、MahoganyTreeBiome、
	// CaveHouse 各 HouseBuilder、GetNextJungleChestItem、hellChestItem 初始化)。详表见 docs/CHEST_FINDER_1118.md。
	// 只收主战利品和有代表性的附加物;药水/钱币/锭之类次要物品不收。
	public static class ChestLoot
	{
		public sealed class Source
		{
			public string Kind;
			public string Note;
		}

		// 地下/洞穴金箱表:金箱、蘑菇箱、花岗岩箱、大理石箱、红木箱(丛林小屋)都按深度走这张
		static readonly int[] GoldMain = { 49, 50, 53, 54, 5011, 975 };   // 再生手环 魔镜 云朵瓶 赫尔墨斯靴 链锤 鞋钉
		const string GoldNote = "地下层 6 选 1,洞穴层 7 选 1(多一个信号枪)";
		static readonly string[] GoldLike = { "gold", "mushroom", "granite", "marble", "mahogany" };

		static readonly List<(string Kind, int Item, string Note)> Table = Build();

		static List<(string, int, string)> Build()
		{
			var t = new List<(string, int, string)>();
			void Add(string k, string note, params int[] items) { foreach (int i in items) t.Add((k, i, note)); }

			Add("wood", "地表木箱 10 选 1", 280, 281, 284, 285, 953, 946, 3068, 3069, 3084, 4341);
			foreach (var k in GoldLike)
			{
				Add(k, GoldNote, GoldMain);
				Add(k, "地下层 1/20 额外给、洞穴层 7 选 1", 930);          // 信号枪
				Add(k, "地下层 1/20 额外给、洞穴层 1/15 顶替主物品", 997); // 提炼机
				Add(k, "洞穴层熔岩线以下 1/20 顶替主物品", 906);          // 熔岩护身符
			}
			Add("gold", "金字塔里的金箱 1/9(带法老长袍)", 848);
			Add("gold", "金字塔里的金箱 4/9", 857, 934);   // 沙暴瓶 飞毯
			Add("mushroom", "蘑菇箱 1/2", 4450);           // 蘑菇矿车
			Add("dungeon", "地牢加锁金箱 8 项轮换(村正→钴护盾→海蓝权杖→蓝月→魔法导弹→英勇球→金钥匙→手枪),8 个箱子各一件", 155, 156, 157, 163, 113, 3317, 327, 164);
			Add("dungeon", "地牢里第一个箱子必给,之后每个 1/3", 329);  // 暗影钥匙
			Add("dungeon", "地牢箱 1/8", 2192);                        // 骨头焊机
			Add("shadow", "地狱暗影箱 5 项轮换,前 5 个箱子各一种,要暗影钥匙", 274, 220, 112, 218, 3019);
			Add("shadow", "地狱暗影箱 1/5", 5010);    // 宝藏磁石
			Add("shadow", "地狱暗影箱 1/10", 4443, 4737);
			Add("ivy", "常春藤箱 4 项轮换(猛爪手套→疾风脚镯→再生法杖→三发猎枪)", 211, 212, 213, 964);
			Add("ivy", "常春藤箱 1/15 顶替", 2292);   // 玻璃钢钓竿
			Add("ivy", "常春藤箱 1/20 顶替", 3017);   // 花靴
			Add("ivy", "常春藤箱 1/50 顶替", 753);    // 海草
			Add("ivy", "常春藤箱 1/4 附加", 2204);    // 蜂蜜分配机
			Add("ivy", "洞穴层常春藤箱 1/6 附加", 3360, 3361);
			Add("ivy", "洞穴层常春藤箱 1/10 附加", 4426);
			Add("ice", "冰冻箱 6 选 1", 670, 724, 950, 1319, 987, 1579);
			Add("ice", "冰冻箱 1/20 顶替", 997);
			Add("ice", "冰冻箱 1/50 顶替", 669);      // 鱼(宠物)
			Add("ice", "冰冻箱 1/7 附加", 2198);      // 冰雪机
			Add("ice", "洞穴层冰冻箱 1/5 附加", 3199);  // 冰雪镜
			Add("water", "水中箱每个 1/10", 863);     // 水上漂靴
			Add("water", "水中箱 4 项轮换(芦苇呼吸管→浮游圈→三叉戟→脚蹼)", 186, 4404, 277, 187);
			Add("water", "水中箱(地下)1/2 附加", 4425, 4460);
			Add("sky", "空岛前 4 座房子依次各一个,之后 4 选 1", 159, 65, 158, 2219);
			Add("sky", "天域箱 1/3 附加", 2197);      // 天磨
			Add("sky", "天域箱 1/40 附加", 4978);     // 雏翼
			Add("living", "生命木箱 2/3(树叶魔棒+生命木魔棒一起)", 933, 832);
			Add("living", "生命木箱 1/3", 4281);      // 雀杖
			Add("web", "蛛丝箱固定", 939);            // 蛛丝吊索
			Add("desert", "地下沙漠下部的沙岩箱 3 选 1", 4061, 4062, 4276);
			Add("desert", "地下沙漠上部的沙岩箱 4 选 1", 4056, 4055, 4262, 4263);
			Add("desert", "洞穴层沙岩箱 1/7 附加", 4346);
			Add("desert", "洞穴层沙岩箱 1/15 附加", 4066);
			Add("lihzahrd", "丛林蜥蜴箱固定", 1293, 2195);
			Add("lihzahrd", "丛林蜥蜴箱 1/5", 2767);
			Add("biome", "地牢生物群系箱每种一个:丛林→食人鱼枪、腐化→腐化者之戟、猩红→吸血鬼刀、神圣→彩虹枪、冰雪→寒霜九头蛇法杖、沙漠→沙漠虎杖;要对应钥匙,打完世纪之花", 1156, 1571, 1569, 1260, 1572, 4607);
			return t;
		}

		static readonly Dictionary<string, string> Briefs = new()
		{
			["wood"] = "地表木箱 10 选 1:长矛、吹管、木制回旋镖、金属带扣、攀爬爪、伞、植物纤维绳索宝典、火花魔棒、雷达、梯凳(地牢墙上的木箱是地牢的金钥匙箱)",
			["gold"] = "地下/洞穴金箱:再生手环、魔镜、云朵瓶、赫尔墨斯靴、链锤、鞋钉(洞穴层加信号枪),少见提炼机、熔岩护身符(熔岩线下);金字塔里是沙暴瓶/飞毯/法老套",
			["dungeon"] = "地牢金箱 8 项轮换:村正、钴护盾、海蓝权杖、蓝月、魔法导弹、英勇球、金钥匙、手枪;第一个必给暗影钥匙。上锁要金钥匙,开一个用一把",
			["dungeon_locked"] = "同 dungeon:还锁着、没人开过的地牢金箱",
			["shadow"] = "地狱暗影箱 5 项轮换:暗黑长戟、阳炎之怒、火之花、烈焰火鞭、地狱之翼弓;另有宝藏磁石 1/5。要暗影钥匙(不消耗,地牢箱子里拿)",
			["ivy"] = "常春藤箱 4 项轮换:猛爪手套、疾风脚镯、再生法杖、三发猎枪;少见玻璃钢钓竿 1/15、花靴 1/20、海草 1/50;常附蜂蜜分配机",
			["mahogany"] = "丛林小屋的红木箱:按深度用金箱表(不是常春藤箱那张)",
			["ice"] = "冰冻箱 6 选 1:冰雪回旋镖、冰雪刃、溜冰鞋、雪球炮、暴雪瓶、疾风雪靴;附冰雪机 1/7,洞穴层冰雪镜 1/5",
			["water"] = "水中箱:水上漂靴 1/10,否则 4 项轮换芦苇呼吸管、浮游圈、三叉戟、脚蹼",
			["sky"] = "空岛:前 4 座房子依次闪亮红气球、星怒、幸运马掌、天界磁石,之后随机;常附天磨 1/3,必有一幅画和云",
			["mushroom"] = "蘑菇箱:按深度用金箱表,另 1/2 蘑菇矿车或一套蘑菇时装",
			["living"] = "生命木箱:树叶魔棒+生命木魔棒(2/3)或雀杖(1/3)",
			["web"] = "蛛丝箱:蛛丝吊索",
			["desert"] = "沙岩箱:沙漠下部 风暴长矛/霹雳法杖/韧皮雕像,上部 远古凿子/沙丘行者靴/耍蛇者长笛/魔法海螺",
			["granite"] = "花岗岩箱:按深度用金箱表",
			["marble"] = "大理石箱:按深度用金箱表",
			["lihzahrd"] = "丛林蜥蜴箱:丛林蜥蜴电池+丛林蜥蜴熔炉,日耀碑牌 1/5",
			["biome"] = "地牢生物群系箱每种一个:食人鱼枪(丛林)、腐化者之戟/吸血鬼刀、彩虹枪(神圣)、寒霜九头蛇法杖(冰雪)、沙漠虎杖(沙漠);醉酒世界两种邪恶都有。要对应钥匙,打完世纪之花",
			["other"] = "玩家放的箱子,没有固定战利品",
		};

		public static List<Source> SourcesOf(int item) =>
			Table.Where(r => r.Item == item).Select(r => new Source { Kind = r.Kind, Note = r.Note }).ToList();

		public static string Brief(string kind) => Briefs.TryGetValue(kind, out var b) ? b : null;
	}
}
