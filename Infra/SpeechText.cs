using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace AiTerra;

// 【对话念法:把代码缩写】(11-19 主播:"我希望能把代码部分多缩写一点"、"我的意思是,语音这块")。
// 只改念给观众听的版本(ChatVoice.ShortForSpeech 调这里),游戏聊天框照发全文,一个字不动。
// 顺序:
//   1. 去网址、反引号;坐标整段去掉:"(3202,478)"、"4250,105",连带范围框"(1650~1710,216)"、"(4700~4900, 270~290)"
//      (以前的坐标正则会把范围框里的"4900, 270"当坐标删,念成"4700~~290");"4700~4900" 念"4700到4900"。
//   2. {…}、[…] 整段(会数括号嵌套)念"参数见聊天",连着好几段只念一次;纯中文的短列表 "[海龟壳]" 直接念里面的字。
//   3. ?a=b&c=d 删;/接口名、tb_接口名 → 中文短名(Cmd 字典,字典外念"指令");tb_call 只是壳,念它 path 里的接口。
//   4. key:value:mode:patrol → "巡逻模式",常见值(Val 字典)换中文,其余整个删;key:"带引号的中文" 留中文;
//      key 后面跟中文/参数的只删 key。"(id 1106)" 这种纯英文括号删;"count 12" 这种英文词加数字一起删。
//   5. 剩下的纯英文单词删(boss、npc、Claude、全大写的短词这类留着;单个字母留着,免得 "b站" 变 "站")。
//   6. 收拾:连着的标点并成一个、空括号、句首/括号边上悬空的标点、只剩"先""或"的半句,中文旁边的空格。
// "say" 改念法的句子只做第 1 步(发话方自己写的干净版本,不再动)。
internal static class SpeechText
{
	const char P = '\u0001';                  // {…}/[…] 的占位
	const char MA = '\u0002', MB = '\u0003';  // 包住换出来的中文名,收拾时用(去重、名字和"参数见聊天"之间加逗号)
	const string Params = "参数见聊天";

	static readonly Dictionary<string, string> Cmd = new(StringComparer.OrdinalIgnoreCase)
	{
		["farm"] = "巡逻", ["mine_item"] = "挖矿", ["mine_tile"] = "挖格子", ["mine_lookup"] = "查矿", ["hunt"] = "狩猎",
		["stash"] = "存箱", ["home_stash"] = "存箱", ["pet_bank"] = "小鲸鱼", ["nav_caps"] = "寻路设置", ["nav_recede"] = "寻路",
		["nav"] = "寻路", ["arena_build"] = "建场地", ["arena_go"] = "站场地", ["swap"] = "换格子",
		["loot"] = "捡东西", ["loot_go"] = "捡东西", ["loot_all"] = "捡东西", ["summon"] = "召唤", ["recall"] = "回城",
		["tp_mate"] = "传送", ["give"] = "给东西", ["reforge"] = "重铸", ["shimmer"] = "微光", ["dd2_start"] = "撒旦军队",
		["fish"] = "钓鱼", ["chat"] = "聊天", ["say"] = "说话", ["sell"] = "卖东西", ["drop"] = "丢东西", ["find"] = "查找",
		["find_chests"] = "找箱子", ["chop"] = "砍树", ["guard"] = "跟随", ["boss_loot"] = "捡宝藏袋", ["hellevator"] = "直通车",
		["angler_auto"] = "渔夫任务", ["build_template"] = "盖房", ["collect_treasure"] = "开箱", ["tile_use"] = "右键",
		["item_use"] = "用物品", ["rope_ladder"] = "搭绳", ["map_rect"] = "看地图", ["wof_arena"] = "肉山平台",
		["mimic_summon"] = "召宝箱怪", ["combat"] = "战斗", ["unequip"] = "脱装备", ["open_bags"] = "开袋子", ["state"] = "状态",
		["team"] = "队伍", ["wait"] = "等待", ["bomb_orb"] = "炸心", ["clentaminate"] = "喷枪", ["biome_build"] = "造群系",
		["plantera_lure"] = "引世纪之花", ["hellevator_stop"] = "停直通车", ["halt"] = "停下", ["rescue_npc"] = "救NPC", ["dd2_stop"] = "停撒旦军队", ["arena_stop"] = "停建场地", ["chat_voice"] = "语音设置",
	};

	static readonly Dictionary<string, string> Val = new(StringComparer.OrdinalIgnoreCase)
	{
		["patrol"] = "巡逻", ["stand"] = "站桩", ["deposit"] = "存", ["withdraw"] = "取", ["help"] = "帮忙",
		["left"] = "左半", ["right"] = "右半",
	};

	// 念出来观众听得懂的英文,不删
	static readonly HashSet<string> Keep = new(StringComparer.OrdinalIgnoreCase)
	{ "boss", "npc", "ok", "buff", "debuff", "bug", "ai", "hp", "dps", "claude", "deepseek", "up", "pvp", "cd", "tp" };

	static readonly Regex Url = new(@"https?://\S+", RegexOptions.Compiled);
	// 坐标框:括号里两个数(每个可以是范围),整个去掉
	static readonly Regex CoordBox = new(@"[\(（\[]\s*-?\d{2,5}(?:\s*[~～]\s*-?\d{2,5})?\s*[,，]\s*-?\d{2,5}(?:\s*[~～]\s*-?\d{2,5})?\s*[\)）\]]", RegexOptions.Compiled);
	// 不带括号的 "3202, 478";挨着数字、小数点或 ~ 的不算(那是范围的一头)
	static readonly Regex CoordBare = new(@"(?<![\d~～.])-?\d{2,5}\s*[,，]\s*-?\d{2,5}(?![\d~～])", RegexOptions.Compiled);
	static readonly Regex Range = new(@"(?<![\d.])(\d+)\s*[~～]\s*(\d+)(?![\d.])", RegexOptions.Compiled);
	static readonly Regex Query = new(@"\?[A-Za-z_]\w*=[^\s&""]*(?:&[A-Za-z_]\w*=[^\s&""]*)*", RegexOptions.Compiled);
	static readonly Regex SlashCmd = new(@"(?<![A-Za-z0-9_/])/([A-Za-z][A-Za-z0-9_]*)", RegexOptions.Compiled);
	static readonly Regex TbCmd = new(@"(?<![A-Za-z0-9_])tb_([A-Za-z0-9_]+)", RegexOptions.Compiled);
	static readonly Regex KvQuoted = new(@"(?<![A-Za-z0-9_])[a-z_][a-z0-9_]*\s*[:：=]\s*""([^""]*)""", RegexOptions.Compiled);
	static readonly Regex KvWord = new(@"(?<![A-Za-z0-9_])([a-z_][a-z0-9_]*)\s*[:：=]\s*(-?[A-Za-z0-9_.]+)(?![A-Za-z0-9_])", RegexOptions.Compiled);
	static readonly Regex KvPrefix = new(@"(?<![A-Za-z0-9_])[a-z_][a-z0-9_]*\s*[:：=]\s*(?=[\u0001\u0002])", RegexOptions.Compiled);   // 只删后面跟参数/列表的 key("boss:去中间"是中文冒号,不删)
	static readonly Regex AsciiParen = new(@"[\(（]\s*[A-Za-z][^()（）\u0001\u0002⺀-鿿]*[\)）]", RegexOptions.Compiled);
	static readonly Regex WordNum = new(@"(?<![A-Za-z0-9_])([a-z]+)\s+\d+(?![\d.])", RegexOptions.Compiled);
	static readonly Regex Word = new(@"(?<![A-Za-z0-9_])[A-Za-z][A-Za-z0-9_'\-]*(?![A-Za-z0-9_])", RegexOptions.Compiled);
	static readonly Regex DupName = new(@"\u0002([^\u0003]+)\u0003\s*\u0002\1\u0003", RegexOptions.Compiled);
	static readonly Regex PRun = new(@"\u0001(?:[\s,，、]*(?:和|及)?[\s,，、]*\u0001)+", RegexOptions.Compiled);
	static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
	static readonly Regex CjkSpace = new(@"(?<=[⺀-￯\u0001\u0002\u0003])\s+|\s+(?=[⺀-￯\u0001\u0002\u0003])", RegexOptions.Compiled);
	static readonly Regex EmptyPair = new(@"[\(（\[【「“""]\s*[\)）\]】」”""]", RegexOptions.Compiled);
	static readonly Regex PunctRun = new(@"[，,、。：:；;！!？?…]{2,}", RegexOptions.Compiled);
	static readonly Regex AfterOpen = new(@"(?<=[\(（])[，,、。：:；;\s]+", RegexOptions.Compiled);
	static readonly Regex BeforeClose = new(@"[，,、：:；;\s]+(?=[\)）])", RegexOptions.Compiled);
	static readonly Regex Lead = new(@"^[，,、。：:；;！!？?\s]+", RegexOptions.Compiled);
	static readonly Regex Tail = new(@"[，,、：:；;\s]+$", RegexOptions.Compiled);
	static readonly Regex LoneWord = new(@"(?<=^|[，,、。：:；;！!？?（(])(?:先|再|再发|或|或者|和|用|发|就|然后)(?=[，,、。：:；;！!？?）)]|$)", RegexOptions.Compiled);
	static readonly Regex DanglingOr = new(@"(?:或者|或|和)(?=[，,。；;！!？?）)]|$)", RegexOptions.Compiled);

	static string Name(string zh) => zh.Length == 0 ? "" : MA + zh + MB;

	// 念的版本。code=false:只去网址/坐标、范围念"到"(给 "say" 用)
	internal static string ForSpeech(string text, bool code = true)
	{
		string s = (text ?? "").Replace('`', ' ').Replace("\r", " ").Replace("\n", " ");
		s = Url.Replace(s, " ");
		s = CoordBox.Replace(s, "");
		s = CoordBare.Replace(s, "");
		s = Range.Replace(s, "$1到$2");
		if (code) s = Code(s);
		s = Tidy(s);
		return s;
	}

	static string Code(string s)
	{
		s = Brackets(s);
		s = Query.Replace(s, "");
		s = TbCmd.Replace(s, m => m.Groups[1].Value.Equals("call", StringComparison.OrdinalIgnoreCase) ? " " : " " + Name(Cmd.TryGetValue(m.Groups[1].Value, out var z) ? z : "指令") + " ");
		s = SlashCmd.Replace(s, m => " " + Name(Cmd.TryGetValue(m.Groups[1].Value, out var z) ? z : "指令") + " ");
		s = KvQuoted.Replace(s, m =>
		{
			string v = m.Groups[1].Value;
			foreach (char c in v) if (c is MA or P || (c >= '⺀' && c <= '鿿')) return " " + v + " ";
			return " ";
		});
		s = KvWord.Replace(s, m =>
		{
			if (!Val.TryGetValue(m.Groups[2].Value, out var z)) return " ";
			return " " + Name(m.Groups[1].Value.Equals("mode", StringComparison.OrdinalIgnoreCase) ? z + "模式" : z) + " ";
		});
		s = KvPrefix.Replace(s, "");
		s = AsciiParen.Replace(s, " ");
		s = WordNum.Replace(s, m => Keep.Contains(m.Groups[1].Value) || Cmd.ContainsKey(m.Groups[1].Value) || Val.ContainsKey(m.Groups[1].Value) ? m.Value : " ");
		s = Word.Replace(s, m =>
		{
			string w = m.Value;
			if (Val.TryGetValue(w, out var v)) return " " + Name(v) + " ";
			if (Cmd.TryGetValue(w, out var c)) return " " + Name(c) + " ";
			if (w.Length == 1 || Keep.Contains(w)) return w;
			bool digit = false, under = false, lower = false;
			foreach (char ch in w) { if (char.IsDigit(ch)) digit = true; else if (ch == '_') under = true; else if (char.IsLower(ch)) lower = true; }
			if (under) return " ";
			if (digit) return w;                       // T2、deepseek7 这种留着
			if (!lower && w.Length <= 4) return w;     // NPC、HP、DSH
			return " ";
		});
		s = Regex.Replace(s, @"([⺀-鿿])\s*\u0002\1", MA + "$1");                 // 用 /item_use → 用物品(不念"用用物品")
		for (int i = 0; i < 3 && DupName.IsMatch(s); i++) s = DupName.Replace(s, MA + "$1" + MB);
		s = PRun.Replace(s, P.ToString());
		s = Regex.Replace(s, @"\u0003\s*\u0001", MB + "，" + P);                                // 巡逻，参数见聊天
		s = Regex.Replace(s, @"\u0001(?=\s*[\u0002A-Za-z0-9⺀-鿿])", P + "，");         // 参数见聊天，存
		s = s.Replace(P.ToString(), Params).Replace(MA.ToString(), "").Replace(MB.ToString(), "");
		return s;
	}

	// {…}/[…] 整段换成占位(数嵌套;没合上的一直到句末)。纯中文短列表 [海龟壳] 念里面的字
	static string Brackets(string s)
	{
		var sb = new StringBuilder(s.Length);
		for (int i = 0; i < s.Length; i++)
		{
			char c = s[i];
			if (c != '{' && c != '[') { sb.Append(c); continue; }
			int depth = 0, j = i;
			for (; j < s.Length; j++)
			{
				if (s[j] is '{' or '[') depth++;
				else if (s[j] is '}' or ']') { depth--; if (depth == 0) break; }
			}
			string inner = j < s.Length ? s.Substring(i + 1, j - i - 1) : s.Substring(i + 1);
			string list = c == '[' ? ReadableList(inner) : null;
			sb.Append(list != null ? Name(list) : P.ToString());
			i = j;
		}
		return sb.ToString();
	}

	static string ReadableList(string inner)
	{
		string t = inner.Replace("\"", "").Replace("'", "").Replace("“", "").Replace("”", "").Trim();
		if (t.Length == 0 || t.Length > 20) return null;
		foreach (char c in t) if (c < 128 && (char.IsLetterOrDigit(c) || c is ':' or '=' or '{' or '[' or '_')) return null;
		return Regex.Replace(t, @"[,，、\s]+", "、");
	}

	static string Tidy(string s)
	{
		s = Spaces.Replace(s, " ");
		s = CjkSpace.Replace(s, "");
		s = Regex.Replace(s, @"\s+(?=[,.:;!?)\]])|(?<=[(\[])\s+", "");
		for (int round = 0; round < 3; round++)
		{
			string before = s;
			s = EmptyPair.Replace(s, "");
			s = AfterOpen.Replace(s, "");
			s = BeforeClose.Replace(s, "");
			s = PunctRun.Replace(s, m => MergePunct(m.Value));
			s = LoneWord.Replace(s, "");
			s = DanglingOr.Replace(s, "");
			s = Lead.Replace(s, "");
			s = Tail.Replace(s, "");
			s = Regex.Replace(s, @"(?<=[。！？!?；])[，,、：:；;]+", "");
			if (s == before) break;
		}
		return s.Trim();
	}

	// 连着的标点并成一个:有句号类的留第一个句号类,否则有逗号类的念逗号,同一个"！！""？？""……"照留
	static string MergePunct(string run)
	{
		bool same = true;
		foreach (char c in run) if (c != run[0]) { same = false; break; }
		if (same && run[0] is '！' or '!' or '？' or '?' or '…') return run;
		foreach (char c in run) if (c is '。' or '！' or '!' or '？' or '?' or '；' or ';') return c == ';' ? "；" : c.ToString();
		foreach (char c in run) if (c is '，' or ',' or '、') return "，";
		return run[0].ToString();
	}
}
