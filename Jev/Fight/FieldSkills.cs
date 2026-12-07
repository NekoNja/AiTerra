using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【场地技能:战斗中随时可改】(11-27 主播:"场地技能 我希望也能做成在战斗中更改的那种，然后不会有问题")
	// 以前三类场地技能(雨云类、爬藤火墙、彩虹)写死在 DebuffWeapon 里轮流放,只有彩虹有个不存档的开关。现在:
	//   · 一张按角色存的轮换表(field_skills\<角色名>.json):每把 启用/停用、自己的最短间隔;表的顺序 = 轮换顺序;总开关、总间隔。
	//   · /field_skills 接口(Infra/FieldSkillsHttp.cs)打架时随时改,改完下一帧就按新表来。
	// 【线程】接口在 HTTP 线程收到,整个改动排到主线程(HttpServerSystem.OnMain,在 PostUpdate 里跑,不在战斗那一帧的中间)一次做完。
	//   表本身是"整张换":先在副本上改、校验全过了再把引用换过去,旧表不再改动。所以别的线程就算读到,也只会读到旧的或新的一整张,
	//   不会读到改到一半的;接口里有一项不认识就整个不改。
	// 【正在放的那一下被停用/移除】三类都不是按住型(useStyle 1/5、channel=false,原版第一帧就出弹幕),"那一下"按下去时已经出手了。
	//   不硬砍动画(原版没有干净的取消,硬清 itemAnimation 会留下半截的 itemTime/朝向),只保证:
	//   ① 这一下的瞄准点固定在按下时那点直到动画放完(Casting 不看表,停用了也不会中途改瞄别处、甩到怪身上);
	//   ② 放完不再按;动画一结束 Combat/BossFire 照常挑主武器(这一下的手本来就归战斗,走位、躲避、钩爪不经过这里);
	//   ③ 换上快捷栏的那根留在原格,不换回去(换来换去才会撞别的活)。
	// 【只认有已知放法的】Kinds 里登记的类别才能进表,别的武器拒绝并说明。要加新类别:在 Kinds 里加一项(物品、说明、TryFn 放法),
	//   TryFn 返回"这一下用哪一格"(PlaceAction.HomeSlot(..., force:false) 换上快捷栏)并设 DebuffWeapon.FieldAim,放不了返回 -1 和原因。
	public static class FieldSkills
	{
		public delegate int TryFn(Player p, NPC target, int itemType, out string why);

		public sealed class Kind
		{
			public string Id, Zh, How;
			public int[] Items;
			// 停用/移出表以后:true = 当普通武器进主武器轮换(彩虹枪,和以前 rainbow_field:false 一样);false = 哪儿都不用(雨云、爬藤只会放场地)
			public bool WeaponWhenOff;
			public TryFn Try;
		}

		public static readonly Kind[] Kinds =
		{
			new Kind { Id = "cloud", Zh = "雨云类", Items = new int[] { ItemID.NimbusRod, ItemID.CrimsonRod }, Try = DebuffWeapon.TryCloud,
				How = "目标头顶 7/5/3 格里第一个没被挡的地方放一朵云;头顶已有自己的云、云还在飞、40 格外不放" },
			new Kind { Id = "clinger", Zh = "爬藤火墙", Items = new int[] { ItemID.ClingerStaff }, Try = DebuffWeapon.TryClinger,
				How = "目标脚下立一道咒火墙(按横速提前 12 帧);目标还在旧火墙里、离地 >15 格、脚下 30 格没地面、视线断了不放" },
			new Kind { Id = "rainbow", Zh = "彩虹", Items = new int[] { ItemID.RainbowGun }, Try = DebuffWeapon.TryRainbow, WeaponWhenOff = true,
				How = "逐帧推彩虹弹道、扫 ±60° 挑画得到目标的角度;旧彩虹还罩着它/前头还在画/推不出角度不放" },
		};

		public sealed class Entry
		{
			public int Type;
			public bool Enabled = true;
			public int MinGap;   // 这一把自己的最短间隔(帧);0 = 只看总间隔
			public Entry Clone() => (Entry)MemberwiseClone();
		}

		public sealed class FieldCfg
		{
			public bool On = true;
			public int Gap = DefaultGap;
			public List<Entry> List = new();
			public FieldCfg Clone() => new() { On = On, Gap = Gap, List = List.Select(e => e.Clone()).ToList() };
			public int IndexOf(int type) => List.FindIndex(e => e.Type == type);
		}

		// 主播 11-10:"雨云魔杖放置太过频繁,5 秒放一次最多"。所有场地技能共用
		public const int DefaultGap = 300, MinGapTicks = 60, MaxGapTicks = 36000;
		// 一下动画最长按这么久算(彩虹 40 帧、爬藤 24、雨云 22;慢速 debuff 也不过 2 倍)
		const int CastMaxTicks = 120;

		static FieldCfg Defaults() => new() { List = Kinds.SelectMany(k => k.Items).Select(t => new Entry { Type = t }).ToList() };
		static volatile FieldCfg _cfg = Defaults();

		public static FieldCfg Current => _cfg;
		public static bool On => _cfg.On;
		public static int Gap => _cfg.Gap;

		public static Kind KindOf(int type)
		{
			foreach (var k in Kinds) foreach (int t in k.Items) if (t == type) return k;
			return null;
		}
		public static bool IsKnown(int type) => KindOf(type) != null;
		public static Entry EntryOf(int type) => _cfg.List.Find(e => e.Type == type);
		// 现在会被当场地技能放:总开关开着、在表里、启用
		public static bool Active(int type) { var c = _cfg; return c.On && c.List.Exists(e => e.Type == type && e.Enabled); }
		// 不进主武器轮换、不被别的武器挤出快捷栏(DebuffWeapon.Applies 用):雨云/爬藤一直是;彩虹只在被当场地技能用时是
		public static bool Reserved(int type) { var k = KindOf(type); return k != null && (!k.WeaponWhenOff || Active(type)); }

		// ───── 运行时(只在主线程动) ─────
		static uint _lastAt;                      // 上次放任何一个场地技能(总间隔)
		static int _lastType = -1, _lastIdx = -1; // 上次放的是哪把、当时排第几(那把被移除了就从顶上它位置的那把接着轮)
		static readonly Dictionary<int, uint> _firedAt = new();
		static int _pickType = -1; static uint _pickTick;           // 这一帧 PickField 挑中的(按下去那帧才记成"放了")
		static int _castType = -1, _castSlot = -1; static uint _castAt; static Vector2 _castAim;   // 正在放的那一下

		static void ResetRuntime()
		{
			_lastAt = 0; _lastType = -1; _lastIdx = -1; _firedAt.Clear();
			_pickType = -1; _castType = -1; _castSlot = -1;
		}

		// 从哪一把开始试:上次放的那把的下一把
		public static int StartIndex(FieldCfg c)
		{
			int n = c.List.Count;
			if (n == 0) return 0;
			int i = c.IndexOf(_lastType);
			if (i >= 0) return (i + 1) % n;
			return _lastIdx >= 0 ? _lastIdx % n : 0;
		}

		public static int GapLeft(FieldCfg c) => _lastAt == 0 ? 0 : Math.Max(0, c.Gap - (int)(Main.GameUpdateCount - _lastAt));
		public static int OwnLeft(Entry e) => e.MinGap <= 0 || !_firedAt.TryGetValue(e.Type, out uint at) ? 0 : Math.Max(0, e.MinGap - (int)(Main.GameUpdateCount - at));

		// 这把多少帧前放过;没放过返回一个很大的数
		public static long SinceFired(int type) => _firedAt.TryGetValue(type, out uint at) ? (long)(Main.GameUpdateCount - at) : 1L << 40;

		public static void MarkPick(int type) { _pickType = type; _pickTick = Main.GameUpdateCount; }
		public static bool PickedNow(int type) => type > 0 && type == _pickType && _pickTick == Main.GameUpdateCount;

		public static void OnFired(Player p, int type, Vector2 aim)
		{
			uint now = Main.GameUpdateCount;
			_lastAt = now; _firedAt[type] = now;
			_lastType = type; _lastIdx = _cfg.IndexOf(type);
			_castType = type; _castSlot = p.selectedItem; _castAt = now; _castAim = aim;
			_pickType = -1;
		}

		public static void CastOver() { _castType = -1; _castSlot = -1; }

		// 第 slot 格这会儿是不是正在放的那一下(按下去之后、动画还没完)。不看表:停用/移除了也照样把这一下放完,瞄准点不变
		public static bool Casting(Player p, int slot, out Vector2 aim)
		{
			aim = _castAim;
			if (_castType <= 0) return false;
			uint age = Main.GameUpdateCount - _castAt;
			if (age > CastMaxTicks || (p.itemAnimation <= 0 && age > 2)) { _castType = -1; return false; }
			return slot == _castSlot && p.selectedItem == _castSlot && slot >= 0 && slot < p.inventory.Length && p.inventory[slot]?.type == _castType;
		}

		// ───── 绑定角色、读写文件 ─────
		public static volatile bool NeedBind = true;
		static string _bound = "", _path = "";
		static DateTime _mtime;
		public static string LoadError = "", LoadWarn = "";
		public static string FilePath => _path;
		public static string BoundPlayer => _bound;

		public static void EnsureBound(Player p)
		{
			if (p == null || Main.gameMenu || p.whoAmI != Main.myPlayer) return;
			string name = p.name ?? "";
			if (!NeedBind && name == _bound) return;
			NeedBind = false;
			_bound = name;
			_path = ResolvePath(name);
			ResetRuntime();
			_cfg = Defaults();
			_mtime = default;
			Reload();
			DiagLog.Write($"[field] 角色 {name} 的场地技能表:{(File.Exists(_path) ? _path : "没有文件,用默认(" + _path + ")")} → {Summary(_cfg)}");
		}

		// 文件改过(主播手改)才重读。读坏了保持上一次的,报在 load_error
		public static void Reload()
		{
			try
			{
				if (_path.Length == 0 || !File.Exists(_path)) { LoadError = ""; return; }
				var mt = File.GetLastWriteTimeUtc(_path);
				if (mt == _mtime) return;
				var warn = new List<string>();
				_cfg = Parse(File.ReadAllText(_path, Encoding.UTF8), warn);
				_mtime = mt;
				LoadError = "";
				LoadWarn = string.Join(";", warn);
			}
			catch (Exception e) { LoadError = e.Message; }
		}

		// 和武器优先表同一个放法:联机三目录(…\X\Server、ClientA、ClientB)和直播主目录都归到 tModLoader-MP 那层,按角色一人一个文件,
		// 两个 AI 各写各的,不会互相盖掉。单人/测试目录放在自己的存档目录下
		static string ResolvePath(string player)
		{
			string save = Main.SavePath.TrimEnd('/', '\\');
			string leaf = Path.GetFileName(save);
			string parent = Path.GetDirectoryName(save) ?? save;
			string dir;
			if (leaf is "ClientA" or "ClientB" or "Server") dir = Path.Combine(parent, "field_skills");
			else if (leaf == "tModLoader" && Directory.Exists(Path.Combine(parent, "tModLoader-MP"))) dir = Path.Combine(parent, "tModLoader-MP", "field_skills");
			else dir = Path.Combine(save, "AiTerra", "field_skills");
			var safe = new StringBuilder();
			foreach (char ch in string.IsNullOrWhiteSpace(player) ? "_" : player.Trim())
				safe.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
			return Path.Combine(dir, safe + ".json");
		}

		public static int ResolveSpec(string s)
		{
			s = (s ?? "").Trim();
			if (s.Length == 0) return -1;
			if (int.TryParse(s, out int id)) return id > 0 && id < ItemLoader.ItemCount ? id : -1;
			if (ItemID.Search.TryGetId(s, out id)) return id;
			return HttpServerSystem.ResolveItemNamePublic(s);
		}

		static FieldCfg Parse(string text, List<string> warn)
		{
			var root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }).AsObject();
			var c = new FieldCfg();
			if (root["on"] is JsonValue on && on.TryGetValue(out bool b)) c.On = b;
			if (root["gap_ticks"] is JsonValue g && g.TryGetValue(out int gi)) c.Gap = Math.Clamp(gi, MinGapTicks, MaxGapTicks);
			if (root["skills"] is not JsonArray arr) { c.List = Defaults().List; return c; }
			foreach (var n in arr)
			{
				if (n is not JsonObject o) continue;
				string spec = o["item"] is JsonValue iv && iv.TryGetValue(out string s) ? s : o["item"]?.ToJsonString();
				int t = ResolveSpec(spec);
				if (t <= 0) { warn.Add("认不出 " + spec); continue; }
				if (KindOf(t) == null) { warn.Add($"{Lang.GetItemNameValue(t)} 没有已知放法,跳过"); continue; }
				if (c.IndexOf(t) >= 0) continue;
				var e = new Entry { Type = t };
				if (o["enabled"] is JsonValue ev && ev.TryGetValue(out bool eb)) e.Enabled = eb;
				if (o["min_gap_ticks"] is JsonValue mv && mv.TryGetValue(out int mg)) e.MinGap = Math.Clamp(mg, 0, MaxGapTicks);
				c.List.Add(e);
			}
			return c;
		}

		public static string KeyOf(int type) =>
			type < ItemID.Count ? ItemID.Search.GetName(type) : ItemLoader.GetItem(type) is { } mi ? mi.Mod.Name + "/" + mi.Name : type.ToString();

		static void Save(FieldCfg c)
		{
			if (_path.Length == 0) return;
			var skills = new JsonArray();
			foreach (var e in c.List)
				skills.Add(new JsonObject { ["item"] = KeyOf(e.Type), ["name"] = Lang.GetItemNameValue(e.Type), ["enabled"] = e.Enabled, ["min_gap_ticks"] = e.MinGap });
			var root = new JsonObject
			{
				["说明"] = "场地技能轮换表(按角色一份,AiTerra Jev/Fight/FieldSkills.cs)。用 /field_skills 改;手改也行,下次调接口时重读。"
					+ "skills 从上往下轮流放;enabled=false 停用;min_gap_ticks 这一把自己的最短间隔(帧,60=1秒),0=只看总间隔;gap_ticks 所有场地技能共用的总间隔;on 总开关",
				["player"] = _bound,
				["on"] = c.On,
				["gap_ticks"] = c.Gap,
				["skills"] = skills,
			};
			Directory.CreateDirectory(Path.GetDirectoryName(_path));
			string tmp = _path + ".tmp";
			File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n", new UTF8Encoding(false));
			File.Move(tmp, _path, overwrite: true);
			_mtime = File.GetLastWriteTimeUtc(_path);
		}

		// 改好的副本换上去(主线程)。换之前先把文件里手改过的读进来,接口在它上面改(FieldSkillsHttp 先 Reload 再 Clone)
		public static void Commit(FieldCfg c, string note)
		{
			_cfg = c;
			if (_castType > 0 && !Active(_castType))
				DiagLog.Write($"[field] 正在放的 {Lang.GetItemNameValue(_castType)} 被停用/移除:这一下已经出手,照按下时的瞄准点放完,放完换回主武器,不再放");
			if (_pickType > 0 && !Active(_pickType)) _pickType = -1;
			DebuffWeapon.FieldConfigChanged();
			try { Save(c); LoadError = ""; }
			catch (Exception e) { LoadError = "存盘失败:" + e.Message; }
			// 彩虹枪停用后回到普通武器(反过来也一样):快捷栏归属变了,让武器优先表下次空闲/打架时重查一遍
			WeaponPriority.MarkPending();
			DiagLog.Write($"[field] 改了:{note} → {Summary(c)}");
		}

		// /combat_tune {"rainbow_field":..} 兼容:映射到表里彩虹枪那一项(不在表里、要开就加到最后)
		public static void SetRainbowCompat(bool on)
		{
			var c = _cfg.Clone();
			int i = c.IndexOf(ItemID.RainbowGun);
			if (i >= 0) c.List[i].Enabled = on;
			else if (on) c.List.Add(new Entry { Type = ItemID.RainbowGun });
			else return;
			Commit(c, $"combat_tune rainbow_field={(on ? "true" : "false")}");
		}

		public static string Summary(FieldCfg c) =>
			$"{(c.On ? "开" : "关")} 间隔{c.Gap}帧 [" + string.Join(" → ", c.List.Select(e => Lang.GetItemNameValue(e.Type) + (e.Enabled ? "" : "(停用)") + (e.MinGap > 0 ? $"(自己≥{e.MinGap}帧)" : ""))) + "]";

		// ───── 给 /field_skills 看的状态 ─────
		public static object Status(Player p)
		{
			var c = _cfg;
			uint now = Main.GameUpdateCount;
			int n = c.List.Count, start = StartIndex(c);
			Item[] inv = p.inventory;
			List<int> Slots(int type) { var l = new List<int>(); for (int i = 0; i < 50 && i < inv.Length; i++) if (inv[i] != null && !inv[i].IsAir && inv[i].type == type) l.Add(i); return l; }
			string next = null, nextWhy = null; int nextId = 0;
			for (int k = 0; k < n && next == null; k++)
			{
				var e = c.List[(start + k) % n];
				if (!e.Enabled || Slots(e.Type).Count == 0 || OwnLeft(e) > 0) continue;
				next = Lang.GetItemNameValue(e.Type); nextId = e.Type;
			}
			if (!c.On) nextWhy = "总开关关着,一个都不放";
			else if (WeaponRotation.OnlyItem > 0) nextWhy = $"/weapon_only 只用 {Lang.GetItemNameValue(WeaponRotation.OnlyItem)},场地技能不放";
			else if (next == null) nextWhy = "表里启用的都不在身上(或自己的间隔没到)";
			else nextWhy = "轮到的那把这会儿放不了(太远/被挡/头顶有云/火墙还在…)就让下一把";
			bool casting = _castType > 0 && p.itemAnimation > 0 && now - _castAt <= CastMaxTicks;
			return new
			{
				ok = true,
				player = _bound,
				on = c.On,
				gap_ticks = c.Gap,
				gap_sec = Math.Round(c.Gap / 60.0, 2),
				ready_in_ticks = GapLeft(c),
				last = _lastType > 0 ? new { id = _lastType, name = Lang.GetItemNameValue(_lastType), ago_ticks = (int)(now - _lastAt) } : null,
				next,
				next_id = nextId,
				next_note = nextWhy,
				casting = casting ? new { id = _castType, name = Lang.GetItemNameValue(_castType), slot = _castSlot, anim_left = p.itemAnimation, still_active = Active(_castType) } : null,
				last_why = DebuffWeapon.FieldWhy,
				weapon_only = WeaponRotation.OnlyItem,
				// 手上这会儿什么状态(查"有没有卡在使用状态/鼠标上拿着东西")
				hand = new { selected = p.selectedItem, held = p.HeldItem?.IsAir == false ? p.HeldItem.Name : "", item_animation = p.itemAnimation, item_time = p.itemTime, channel = p.channel, mouse_item = Main.mouseItem?.IsAir == false ? Main.mouseItem.Name : "" },
				list = c.List.Select((e, i) =>
				{
					var s = Slots(e.Type);
					var k = KindOf(e.Type);
					return new
					{
						pos = i + 1,
						id = e.Type,
						name = Lang.GetItemNameValue(e.Type),
						kind = k?.Id,
						kind_zh = k?.Zh,
						enabled = e.Enabled,
						on_body = s.Count > 0,
						slots = s,
						in_hotbar = s.Any(x => x < 10),
						last_ago_ticks = _firedAt.TryGetValue(e.Type, out uint at) ? (int?)(int)(now - at) : null,
						min_gap_ticks = e.MinGap,
						own_ready_in = OwnLeft(e),
						when_off = k != null && k.WeaponWhenOff ? "停用后当普通武器(进主武器轮换)" : "停用后不用",
					};
				}).ToList(),
				kinds = Kinds.Select(k => new { id = k.Id, zh = k.Zh, items = k.Items.Select(t => new { id = t, name = Lang.GetItemNameValue(t), listed = c.IndexOf(t) >= 0 }).ToList(), how = k.How }).ToList(),
				file = _path,
				load_error = LoadError,
				load_warn = LoadWarn,
			};
		}
	}

	public class FieldSkillsSystem : ModSystem
	{
		public override void OnWorldLoad() => FieldSkills.NeedBind = true;
	}
}
