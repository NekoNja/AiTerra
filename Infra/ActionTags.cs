using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace AiTerra;

// 【头顶显示"操作 + 物品 + 个数"】(11-18 主播:AI 出售、购买、制作、从箱子拿、重铸、微光分解/转化时,观众要在画面上看得到它干了什么)。
// 格式照主播给的例子:
//   制作 凤凰爆破枪 x1 / 重铸 轻快的 克苏鲁之盾 / 获取 石块 x1000
//   分解了 凤凰爆破枪 / 获得了 熔岩锭 x10 / 获得了 手枪 x1(一次操作多件结果,每件一行)
// 防刷屏:操作先攒着,最后一次之后 DebounceTicks 帧没新的(或者从第一件起攒满 MaxWaitTicks)才一起显示;
// 同一种操作同一件物品个数相加(卖一整包 = 每种一行),行数超过 MaxLines 只列前几行 + "…还有 N 样"。买卖带一行合计钱数。
// 画在头顶(联机时在名字标签上面),每组显示 ShowTicks 帧,最后一秒淡出;联机时发包 Pk 经服务器转给别的客户端,两边画面都看得到。
// /action_tags GET 看现在头顶显示的文字(测试用),POST {"on":false} 关
public class ActionTags : ModSystem
{
	public const byte Pk = 213;
	public static bool Enabled = true;
	const int DebounceTicks = 30, MaxWaitTicks = 120, ShowTicks = 540, FadeTicks = 90, MaxLines = 7;

	// ── 本机攒着还没显示的 ──
	sealed class Agg { public string Verb, Name; public int Count; }
	static readonly List<Agg> _counts = new();
	static readonly List<(string key, string[] lines)> _groups = new();
	static readonly Dictionary<string, long> _money = new();   // "得" / "花" → 铜币
	static uint _firstAt, _lastAt;

	// ── 每个玩家头顶正在显示的 ──
	// 分段:key 为空的是计数/钱那段(新的接在后面),有 key 的(重铸、微光)同 key 再来就原地换掉
	sealed class Shown { public List<(string key, string[] lines)> Segs = new(); public uint At; public string[] Lines => Segs.SelectMany(x => x.lines).ToArray(); }
	static readonly Dictionary<int, Shown> _shown = new();

	static bool Off => !Enabled || Main.dedServ || Main.gameMenu;

	// ── 常驻状态行(11-19 主播:尾巴钓鱼时头顶写"正在用尾巴钓鱼"加句号循环,咬钩写"上钩了!")──
	// 跟上面那种"攒一下、显示 9 秒"的不一样:状态在就一直显示,没了就消失;"。"的动画各端按帧数自己画,包里只发文字。
	// 状态行贴着头(黑边比普通提示粗,直播画面小也看得清),普通提示行(含"钓到 xx"渔获)往上让一行,渔获就在状态行上面。
	// 主播看过第一版后定的(11-19):字小一点(1.4 → 1.15);动画四步"正在用尾巴钓鱼"→"。"→"。。"→"。。。"→回到不带句号;
	// 渔获要写在"正在用尾巴钓鱼"上面一行、看得清(见 TailFishTagSystem 的"钓到")。
	// 联机:状态变了马上发、没变每 StatusResendTicks 帧补发一次(后进来的人也能看到),对方 StatusExpireTicks 帧没收到就当没了
	sealed class Status { public string Text; public uint At; public string Flash; public uint FlashAt; public int FlashTicks; }
	static readonly Dictionary<int, Status> _status = new();
	static string _myStatus;
	static uint _myStatusSentAt;
	const int StatusResendTicks = 120, StatusExpireTicks = 300, DotTicks = 30;
	const float StatusScale = 1.15f;
	static readonly Color StatusColor = new(140, 225, 255), FlashColor = new(255, 215, 60);

	// 本机这个人的状态行。text 为 null 清掉。每帧调也行:没变就不发包
	public static void SetStatus(string key, string text)
	{
		if (Main.dedServ) return;
		if (!Enabled || Main.gameMenu) text = null;
		uint now = Main.GameUpdateCount;
		bool changed = text != _myStatus;
		if (!changed && (text == null || now - _myStatusSentAt < StatusResendTicks)) return;
		_myStatus = text; _myStatusSentAt = now;
		ApplyStatus(Main.myPlayer, text);
		if (changed) DiagLog.Write(text == null ? "[tags] 头顶状态清掉" : "[tags] 头顶状态:" + text);
		SendSpecial("~status", text == null ? new[] { key ?? "" } : new[] { key ?? "", text });
	}

	// 本机这个人头顶闪一句(盖住状态行 ticks 帧,开头放大一下),例如"上钩了!"
	public static void Flash(string key, string text, int ticks)
	{
		if (Off || string.IsNullOrEmpty(text)) return;
		ApplyFlash(Main.myPlayer, text, ticks);
		DiagLog.Write("[tags] 头顶闪:" + text);
		SendSpecial("~flash", new[] { key ?? "", text, ticks.ToString() });
	}

	static void ApplyStatus(int who, string text)
	{
		if (text == null)
		{
			if (_status.TryGetValue(who, out var old)) { old.Text = null; if (old.Flash == null) _status.Remove(who); }
			return;
		}
		if (!_status.TryGetValue(who, out var s)) _status[who] = s = new Status();
		s.Text = text; s.At = Main.GameUpdateCount;
	}

	static void ApplyFlash(int who, string text, int ticks)
	{
		if (!_status.TryGetValue(who, out var s)) _status[who] = s = new Status { At = Main.GameUpdateCount };
		s.Flash = text; s.FlashAt = Main.GameUpdateCount; s.FlashTicks = System.Math.Clamp(ticks, 10, 600);
	}

	static void SendSpecial(string segKey, string[] lines)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(Pk); pk.Write((byte)Main.myPlayer); Write(pk, new List<(string key, string[] lines)> { (segKey, lines) });
		pk.Send();
	}

	// 这个人头顶现在要画哪句状态(闪的那句优先)。pop:闪的头 12 帧从大缩回来
	static bool StatusLine(int who, out string text, out bool flash, out float pop)
	{
		text = null; flash = false; pop = 0f;
		if (!_status.TryGetValue(who, out var s)) return false;
		uint now = Main.GameUpdateCount;
		if (s.Flash != null && now - s.FlashAt < (uint)s.FlashTicks)
		{
			text = s.Flash; flash = true; pop = 1f - MathHelper.Clamp((now - s.FlashAt) / 12f, 0f, 1f);
			return true;
		}
		if (s.Text == null) return false;
		text = s.Text;
		return true;
	}

	static void DrawOutlined(string text, Vector2 at, Color color, float scale, Vector2 origin)
	{
		var font = Terraria.GameContent.FontAssets.MouseText.Value;
		float r = 2.2f * scale;   // 黑边比普通提示粗:直播画面缩小后还看得清
		for (int i = 0; i < 8; i++)
		{
			var off = new Vector2((float)System.Math.Cos(i * MathHelper.PiOver4), (float)System.Math.Sin(i * MathHelper.PiOver4)) * r;
			ReLogic.Graphics.DynamicSpriteFontExtensionMethods.DrawString(Main.spriteBatch, font, text, at + off, Color.Black * (color.A / 255f), 0f, origin, scale, Microsoft.Xna.Framework.Graphics.SpriteEffects.None, 0f);
		}
		ReLogic.Graphics.DynamicSpriteFontExtensionMethods.DrawString(Main.spriteBatch, font, text, at, color, 0f, origin, scale, Microsoft.Xna.Framework.Graphics.SpriteEffects.None, 0f);
	}

	// 【重铸用原版特效】(11-18 主播:"重铸的特效直接用原版吧")。原版重铸时头顶冒一条带前缀的名字(按稀有度上色)往上飘,
	// 连刷时一条一条消失。本机就用原版那条(ReforgeJob / NpcInteraction 自己调 PopupText.NewText(ItemReforge));
	// 原版这条只在本机冒,联机时对方画面里没有 → 发包 key "~popup",对方收到物品种类和前缀后同样调原版 PopupText.NewText(ItemReforge),在这个人身上冒一条
	public static void ReforgePopup(Item it)
	{
		if (Off || it == null || it.IsAir || Main.netMode != NetmodeID.MultiplayerClient) return;
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(Pk); pk.Write((byte)Main.myPlayer); Write(pk, new List<(string key, string[] lines)> { ("~popup", new[] { it.type.ToString(), it.prefix.ToString() }) });
		pk.Send();
	}

	static void RemotePopup(int who, string[] l)
	{
		var p = who >= 0 && who < Main.maxPlayers ? Main.player[who] : null;
		if (p == null || !p.active || l.Length == 0) return;
		if (!int.TryParse(l[0], out int type) || type <= 0 || type >= ItemLoader.ItemCount) return;
		int prefix = l.Length > 1 && int.TryParse(l[1], out int pr) ? pr : 0;
		// 跟本机一样直接走原版那一步:一件同种同前缀的物品放到这个人身上,调 PopupText.NewText(ItemReforge)
		var it = new Item(); it.SetDefaults(type); if (prefix > 0) it.Prefix(prefix);
		it.position = p.Center - it.Size / 2f;
		PopupText.NewText(PopupTextContext.ItemReforge, it, it.stack, true);
	}

	static void Touch()
	{
		uint now = Main.GameUpdateCount;
		if (_counts.Count == 0 && _groups.Count == 0 && _money.Count == 0) _firstAt = now;
		_lastAt = now;
	}

	// 计数类:"出售 石块 x50"。同一操作同一物品(名字含前缀)个数相加
	public static void Count(string verb, int type, int n, string name = null)
	{
		if (Off || n <= 0) return;
		name ??= Lang.GetItemNameValue(type);
		Touch();
		var a = _counts.FirstOrDefault(x => x.Verb == verb && x.Name == name);
		if (a == null) _counts.Add(new Agg { Verb = verb, Name = name, Count = n });
		else a.Count += n;
	}

	// 买卖的钱:sign = "得"(卖)或 "花"(买、重铸)
	public static void Money(string sign, long copper)
	{
		if (Off || copper <= 0) return;
		Touch();
		_money[sign] = _money.GetValueOrDefault(sign) + copper;
	}

	// 整组几行(微光、重铸)。同一个 key 还没显示又来一次就换成新的(连刷重铸只显示最后一次)
	public static void Lines(string key, params string[] lines)
	{
		if (Off || lines == null || lines.Length == 0) return;
		Touch();
		int i = _groups.FindIndex(g => g.key == key);
		if (i >= 0) _groups[i] = (key, lines); else _groups.Add((key, lines));
	}

	// 【剩余的钱】(11-18 主播:"剩余金钱也要写,归入花销里面,只显示剩余铂金和黄金")。
	// 身上 + 存钱罐/保险箱/护卫熔炉/虚空袋里的钱都算(原版买东西也从这些里面扣),只写铂和金,不到 1 金写 0金
	public static string Left(Player p)
	{
		if (p == null) return "";
		long c = Utils.CoinsCount(out _, p.inventory, 58, 57, 56, 55, 54);   // 跟原版 BuyItem 一样不算弹药栏和鼠标格
		foreach (var bank in new[] { p.bank, p.bank2, p.bank3, p.bank4 }) if (bank?.item != null) c += Utils.CoinsCount(out _, bank.item);
		long pl = c / 1000000, g = c / 10000 % 100;
		return "剩 " + (pl > 0 ? pl + "铂" : "") + (pl > 0 && g == 0 ? "" : g + "金");
	}

	public static string Coins(long c)
	{
		if (c <= 0) return "0铜";
		var sb = new StringBuilder();
		long pl = c / 1000000, g = c / 10000 % 100, s = c / 100 % 100, cu = c % 100;
		if (pl > 0) sb.Append(pl).Append("铂");
		if (g > 0) sb.Append(g).Append("金");
		if (s > 0) sb.Append(s).Append("银");
		if (cu > 0 && pl == 0) sb.Append(cu).Append("铜");
		return sb.ToString();
	}

	static List<(string key, string[] lines)> Compose()
	{
		var segs = new List<(string key, string[] lines)>();
		var lines = new List<string>();
		int room = MaxLines - _groups.Sum(g => g.lines.Length) - (_money.Count > 0 ? 1 : 0);
		if (room < 2) room = 2;
		if (_counts.Count <= room) lines.AddRange(_counts.Select(a => $"{a.Verb} {a.Name} x{a.Count}"));
		else
		{
			lines.AddRange(_counts.Take(room - 1).Select(a => $"{a.Verb} {a.Name} x{a.Count}"));
			var rest = _counts.Skip(room - 1).ToList();
			lines.Add($"…还有 {rest.Count} 样(共 {rest.Sum(a => a.Count)} 件)");
		}
		if (_money.Count > 0)
			lines.Add(string.Join(",", _money.Select(kv => (kv.Key == "得" ? "共得 " : "共花 ") + Coins(kv.Value))) + (_money.ContainsKey("花") ? "," + Left(Main.LocalPlayer) : ""));
		if (lines.Count > 0) segs.Add(("", lines.ToArray()));
		segs.AddRange(_groups);
		return segs;
	}

	public override void PostUpdateEverything()
	{
		if (Main.dedServ) return;
		uint now = Main.GameUpdateCount;
		foreach (var k in _shown.Where(kv => now - kv.Value.At > ShowTicks || Main.player[kv.Key] == null || !Main.player[kv.Key].active).Select(kv => kv.Key).ToList())
			_shown.Remove(k);
		// 状态行:闪完的清掉闪那句;别人的状态 StatusExpireTicks 帧没补发就当没了(掉线、包丢了)
		foreach (var (who, st) in _status.ToList())
		{
			if (st.Flash != null && now - st.FlashAt >= (uint)st.FlashTicks) st.Flash = null;
			if (st.Text != null && who != Main.myPlayer && now - st.At > StatusExpireTicks) st.Text = null;
			if ((st.Text == null && st.Flash == null) || Main.player[who] == null || !Main.player[who].active) _status.Remove(who);
		}
		if (_counts.Count == 0 && _groups.Count == 0 && _money.Count == 0) return;
		if (now - _lastAt < DebounceTicks && now - _firstAt < MaxWaitTicks) return;
		var segs = Compose();
		_counts.Clear(); _groups.Clear(); _money.Clear();
		if (!Enabled || segs.Count == 0) return;
		Show(Main.myPlayer, segs);
		DiagLog.Write("[tags] 头顶:" + string.Join(" / ", segs.SelectMany(x => x.lines)));
		if (Main.netMode == NetmodeID.MultiplayerClient)
		{
			var pk = Mod.GetPacket();
			pk.Write(Pk); pk.Write((byte)Main.myPlayer); Write(pk, segs);
			pk.Send();
		}
	}

	static void Write(BinaryWriter w, List<(string key, string[] lines)> segs)
	{
		w.Write((byte)segs.Count);
		foreach (var (key, lines) in segs) { w.Write(key ?? ""); w.Write((byte)lines.Length); foreach (var l in lines) w.Write(l); }
	}

	static List<(string key, string[] lines)> Read(BinaryReader r)
	{
		var segs = new List<(string key, string[] lines)>();
		int n = r.ReadByte();
		for (int i = 0; i < n; i++)
		{
			string key = r.ReadString(); int m = r.ReadByte();
			var lines = new string[m];
			for (int k = 0; k < m; k++) { string s = r.ReadString(); lines[k] = s.Length > 80 ? s.Substring(0, 80) : s; }
			segs.Add((key, lines));
		}
		return segs;
	}

	static void Show(int who, List<(string key, string[] lines)> segs)
	{
		// 上一组还在显示:有 key 的原地换掉(连刷重铸只留最后一次),没 key 的接在后面(最新的贴着头);总行数封顶,先丢最旧的段
		var cur = _shown.TryGetValue(who, out var old) && Main.GameUpdateCount - old.At < ShowTicks - FadeTicks ? old.Segs : new List<(string key, string[] lines)>();
		foreach (var fl in segs.Where(x => x.key == "~popup")) RemotePopup(who, fl.lines);
		// 对方的状态行 / 闪一句(见 SetStatus、Flash):lines = [key, 文字] / [key](清掉) / [key, 文字, 帧数]
		foreach (var st in segs.Where(x => x.key == "~status")) ApplyStatus(who, st.lines.Length >= 2 ? st.lines[1] : null);
		foreach (var fl in segs.Where(x => x.key == "~flash" && x.lines.Length >= 3))
			ApplyFlash(who, fl.lines[1], int.TryParse(fl.lines[2], out int ft) ? ft : 90);
		segs = segs.Where(x => !x.key.StartsWith("~")).ToList();
		if (segs.Count == 0) return;
		foreach (var seg in segs)
		{
			int i = seg.key.Length > 0 ? cur.FindIndex(x => x.key == seg.key) : -1;
			if (i >= 0) cur[i] = seg; else cur.Add(seg);
		}
		while (cur.Count > 1 && cur.Sum(x => x.lines.Length) > MaxLines + 2) cur.RemoveAt(0);
		_shown[who] = new Shown { Segs = cur, At = Main.GameUpdateCount };
	}

	public static void Receive(BinaryReader r, int sender)
	{
		byte who = r.ReadByte();
		var segs = Read(r);
		if (Main.netMode == NetmodeID.Server)
		{
			if (sender < 0 || sender >= Main.maxPlayers) return;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write((byte)sender); Write(pk, segs);
			pk.Send(-1, sender);
			return;
		}
		if (who < Main.maxPlayers && who != Main.myPlayer && Enabled) Show(who, segs);
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int i = layers.FindIndex(l => l.Name == "Vanilla: Multiplayer Player Names");
		var layer = new LegacyGameInterfaceLayer("AiTerra: Action Tags", Draw, InterfaceScaleType.Game);
		if (i >= 0) layers.Insert(i + 1, layer); else layers.Add(layer);
	}

	// 【每种动作一个颜色】(11-18 主播:"重铸是一个颜色,购买是一个颜色,获得是一个颜色")。按行开头的字认,联机收到的文字也一样上色。
	// "…还有 N 样"跟上一行同色;重铸那组的"第 N 次,共花""花了"跟重铸同色,买东西的"共花"跟购买同色,卖东西的"共得"跟出售同色
	static readonly (string head, Color color)[] Palette =
	{
		("出售", new Color(120, 235, 120)),   // 绿
		("共得", new Color(120, 235, 120)),
		("购买", new Color(255, 165, 70)),    // 橙
		("共花", new Color(255, 165, 70)),
		("制作", new Color(110, 200, 255)),   // 天蓝
		("获取", new Color(255, 240, 130)),   // 淡黄(从箱子/宠物拿)
		("重铸", new Color(220, 130, 255)),   // 紫
		("重铸花了", new Color(220, 130, 255)),
		("分解了", new Color(255, 110, 190)), // 粉(微光)
		("转化了", new Color(255, 110, 190)),
		("获得了", new Color(140, 255, 230)), // 青(微光拿到的)
		("钓到", new Color(150, 255, 140)),   // 嫩绿(尾巴钓鱼的渔获,11-19 主播:写在"正在用尾巴钓鱼"上面一行)
	};
	static readonly Color TextColor = new(255, 228, 120);
	public static Color ColorOf(string line, Color prev)
	{
		if (line.StartsWith("…")) return prev;
		foreach (var (head, c) in Palette) if (line.StartsWith(head)) return c;
		return TextColor;
	}
	const float Scale = 1.1f;

	static bool Draw()
	{
		if (!Enabled || Main.gameMenu || (_shown.Count == 0 && _status.Count == 0)) return true;
		var font = Terraria.GameContent.FontAssets.MouseText.Value;
		uint now = Main.GameUpdateCount;
		// 状态行(尾巴钓鱼):贴着头画,粗黑边;"。"零到三个按帧数四步循环(主播定:第一步不带句号)。点之前那段文字居中,加点时字不左右晃
		foreach (var who in _status.Keys)
		{
			var p = Main.player[who];
			if (p == null || !p.active || p.dead || p.ghost || !StatusLine(who, out string text, out bool flash, out float pop)) continue;
			float lift0 = 22f + (Main.netMode == NetmodeID.MultiplayerClient && NameTags.Enabled ? 24f : 0f);
			Vector2 at = p.Top - new Vector2(0, lift0) - Main.screenPosition;
			if (at.Y < -40 || at.Y > Main.screenHeight + 40 || at.X < -400 || at.X > Main.screenWidth + 400) continue;
			string full = flash ? text : text + new string('。', (int)(now / DotTicks % 4));
			Vector2 size = font.MeasureString(text);
			DrawOutlined(full, at, flash ? FlashColor : StatusColor, StatusScale * (1f + 0.3f * pop), new Vector2(size.X / 2f, size.Y));
		}
		foreach (var (who, s) in _shown)
		{
			var p = Main.player[who];
			if (p == null || !p.active || p.dead || p.ghost) continue;
			uint age = now - s.At;
			float alpha = age > ShowTicks - FadeTicks ? MathHelper.Clamp((ShowTicks - age) / (float)FadeTicks, 0f, 1f) : 1f;
			if (alpha <= 0f) continue;
			// 联机时名字标签画在头顶 8px 处(NameTags),这里再往上让出一行;再多抬 14px 躲开头顶飞的宠物
			float lift = 22f + (Main.netMode == NetmodeID.MultiplayerClient && NameTags.Enabled ? 24f : 0f);
			// 头顶有状态行(尾巴钓鱼)就再往上让它一行
			if (StatusLine(who, out _, out _, out _)) lift += font.LineSpacing * StatusScale;
			float lineH = font.LineSpacing * Scale;
			Vector2 baseAt = p.Top - new Vector2(0, lift) - Main.screenPosition;
			Color prev = TextColor;
			for (int k = 0; k < s.Lines.Length; k++)
			{
				Color c = prev = ColorOf(s.Lines[k], prev);
				// 最后一行贴着头,往上一行一行排
				var pos = baseAt - new Vector2(0, (s.Lines.Length - 1 - k) * lineH);
				if (pos.Y < -40 || pos.Y > Main.screenHeight + 40 || pos.X < -400 || pos.X > Main.screenWidth + 400) continue;
				// 渔获那行(钓到 xx)用状态行那种粗黑边,直播画面小也看得清(11-19 主播:"渔获看不清")
				if (s.Lines[k].StartsWith("钓到"))
				{
					Vector2 sz = font.MeasureString(s.Lines[k]);
					DrawOutlined(s.Lines[k], pos, c * alpha, Scale, new Vector2(sz.X / 2f, sz.Y));
				}
				else Utils.DrawBorderString(Main.spriteBatch, s.Lines[k], pos, c * alpha, Scale, 0.5f, 1f);
			}
		}
		return true;
	}

	public override void OnWorldUnload() { _counts.Clear(); _groups.Clear(); _money.Clear(); _shown.Clear(); _status.Clear(); _myStatus = null; }

	internal static bool Handles(string path) => path == "/action_tags";

	internal static (int Status, string Body) Dispatch(string path, string payload)
	{
		if (!string.IsNullOrWhiteSpace(payload))
		{
			try
			{
				using var doc = System.Text.Json.JsonDocument.Parse(payload);
				if (doc.RootElement.TryGetProperty("on", out var on) && (on.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) Enabled = on.GetBoolean();
			}
			catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }
		}
		bool ok = HttpServerSystem.OnMain(() =>
		{
			var sb = new StringBuilder("{\"ok\":true,\"on\":").Append(Enabled ? "true" : "false").Append(",\"shown\":[");
			bool first = true;
			foreach (var (who, s) in _shown)
			{
				if (!first) sb.Append(','); first = false;
				sb.Append("{\"who\":").Append(who).Append(",\"name\":\"").Append(HttpServerSystem.JsonEscPublic(Main.player[who]?.name ?? ""))
				  .Append("\",\"age_ticks\":").Append(Main.GameUpdateCount - s.At).Append(",\"lines\":[")
				  .Append(string.Join(",", s.Lines.Select(l => "\"" + HttpServerSystem.JsonEscPublic(l) + "\""))).Append("]}");
			}
			// 原版上浮文字(重铸特效、捡东西)现在有哪些,测试用
			sb.Append("],\"popups\":[").Append(string.Join(",", Main.popupText.Where(t => t != null && t.active).Select(t => "\"" + HttpServerSystem.JsonEscPublic($"{t.name} @({(int)(t.position.X / 16)},{(int)(t.position.Y / 16)}) a{t.alpha:0.00} s{t.scale:0.00} life{t.lifeTime} ctx{t.context}") + "\"")));
			// 状态行(尾巴钓鱼):text 是不带"。"的那段,flash 是正在闪的那句(上钩了!)
			sb.Append("],\"status\":[").Append(string.Join(",", _status.Select(kv => "{\"who\":" + kv.Key + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(Main.player[kv.Key]?.name ?? "")
				+ "\",\"text\":" + (kv.Value.Text == null ? "null" : "\"" + HttpServerSystem.JsonEscPublic(kv.Value.Text) + "\"")
				+ ",\"flash\":" + (kv.Value.Flash == null ? "null" : "\"" + HttpServerSystem.JsonEscPublic(kv.Value.Flash) + "\"") + "}")));
			sb.Append("],\"pending\":").Append(_counts.Count + _groups.Count).Append('}');
			return sb.ToString();
		}, out string body, timeoutMs: 2500);
		return ok ? (200, body) : Day2Http.Fail("game_busy", 503);
	}
}
