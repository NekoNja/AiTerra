using System;
using System.Reflection;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;
using Terraria.UI;

namespace AiTerra;

// 【分享窗口时不画游戏光标】(11-17 主播:直播/Discord 共享窗口,观众别看到游戏里的鼠标,自己的操作照常)。
// 只跳过"画",不动输入:Main.mouseX/Y、PlayerInput、点击、物品使用、UI 交互全都照旧算。
//
// 11-17 用 Cecil 读 tML IL 确认,游戏光标全在这几处画(都是 SpriteBatch.Draw 那一个 9 参数重载):
//   Main.DrawCursor          —— 箭头本体。调用方:界面层 36、DoDraw(hideUI 时)、DrawMenu、DrawMap(全屏地图)、
//                               IngameOptions(设置菜单)、IngameFancyUI(成就/创意等全屏界面)。
//                               开头还有一段【不是画】的:死了或鼠标在 UI 上时 ClearSmartInteract + 清 TileInteraction,必须保留
//   Main.DrawThickCursor     —— "粗光标"描边(设置里的光标边框),返回偏移给 DrawCursor
//   Main.DrawInterface_36_Cursor —— cursorOverride 图标(Shift 快速移动、垃圾桶、收藏等)+ 调上面两个
//   跟着鼠标的物品(选项 HideCursorItems,默认一起藏):
//   Main.DrawInterface_38_MouseCarriedObject —— 手上抓着的物品(mouseItem)、拖着的 NPC 头像。
//                               后半段是【NPC 换房的点击逻辑】(MoveTownNPC),整段跳过会让换房点不动,所以只换绘制调用
//   Main.DrawInterface_40_InteractItemIcon   —— 指着箱子/门/NPC 时光标旁的物品小图标
// 【不藏】机械尺(DrawInterface_3_LaserRuler)、尺子(_4_Ruler)、方块网格(_6_TileGridOption)也跟着鼠标画,
// 11-17 实测截图里光标藏了它们还在;主播说机械尺网格自己会关,所以不管(要藏的话同样把这三个挂到 PatchItems 上)
// 所以做法是 IL 把这几处的绘制调用换成"开关开着就不画"的包装,方法里其余逻辑一行不动;
// DrawThickCursor 的返回值照算(不画也不影响别的)。
// 不处理:鼠标悬停文字(MouseText,物品说明等,算信息)、智能光标的方块高亮框(画在世界里,不是光标)、
//         拍照模式(CaptureInterface)的选框角标。
//
// 系统光标:开着 ShowSystemCursor 时让 Windows 光标显示出来,主播本机看得见指在哪。
// 原版 DoUpdate 每帧 IsMouseVisible = false(失焦且单机时 = true;我们的 BackgroundRun 让它永远当有焦点 → 永远 false),
// 所以不能在别处设一次了事 —— 把 DoUpdate 里那两处 set_IsMouseVisible 换成包装:开着就恒为 true,不来回闪。
// 【系统光标会不会被录进去看软件】:OBS 窗口采集/显示器采集都有"捕获光标/显示鼠标指针"勾选,取消就录不到;
// Discord、腾讯会议等共享窗口一般会把系统光标一起推出去 —— 那种场合把 ShowSystemCursor 关掉(游戏里就完全没光标了)。
public class HideCursor : ModSystem
{
	public static bool Hidden;            // 不画游戏光标
	public static bool HideItems = true;  // 跟着鼠标的物品图标也不画(要 Hidden 才生效)
	public static bool SystemCursor = true; // 开着 Hidden 时显示 Windows 系统光标

	public static int Patched;            // 换掉了几处绘制调用(核对 tML 版本变动用)
	public static int PatchedMouseVisible;

	static bool HideCursorNow => Hidden && !Main.dedServ;
	static bool HideItemsNow => Hidden && HideItems && !Main.dedServ;

	static readonly MethodInfo SbDraw = typeof(SpriteBatch).GetMethod("Draw", new[] {
		typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float),
		typeof(Vector2), typeof(float), typeof(SpriteEffects), typeof(float) });
	static readonly MethodInfo SlotDraw = typeof(ItemSlot).GetMethod("Draw", BindingFlags.Static | BindingFlags.Public, null, new[] {
		typeof(SpriteBatch), typeof(Item).MakeByRefType(), typeof(int), typeof(Vector2), typeof(Color) }, null);
	static readonly MethodInfo SlotDrawIcon = typeof(ItemSlot).GetMethod("DrawItemIcon", BindingFlags.Static | BindingFlags.Public, null, new[] {
		typeof(Item), typeof(int), typeof(SpriteBatch), typeof(Vector2), typeof(float), typeof(float), typeof(Color) }, null);

	public override void Load()
	{
		if (Main.dedServ) return;
		IL_Main.DrawCursor += PatchCursor;
		IL_Main.DrawThickCursor += PatchCursor;
		IL_Main.DrawInterface_36_Cursor += PatchCursor;
		IL_Main.DrawInterface_38_MouseCarriedObject += PatchItems;
		IL_Main.DrawInterface_40_InteractItemIcon += PatchItems;
		IL_Main.DoUpdate += PatchMouseVisible;
	}

	public override void Unload()
	{
		if (Main.dedServ) return;
		IL_Main.DrawCursor -= PatchCursor;
		IL_Main.DrawThickCursor -= PatchCursor;
		IL_Main.DrawInterface_36_Cursor -= PatchCursor;
		IL_Main.DrawInterface_38_MouseCarriedObject -= PatchItems;
		IL_Main.DrawInterface_40_InteractItemIcon -= PatchItems;
		IL_Main.DoUpdate -= PatchMouseVisible;
		Hidden = false;
		Patched = PatchedMouseVisible = 0;
	}

	static void PatchCursor(ILContext il) => Replace(il, items: false);
	static void PatchItems(ILContext il) => Replace(il, items: true);

	// 原地改 opcode/operand,指令对象不变,跳转目标不受影响
	static void Replace(ILContext il, bool items)
	{
		var c = new ILCursor(il);
		int n = 0;
		while (c.TryGotoNext(MoveType.Before, i => i.MatchCallOrCallvirt(SbDraw) || i.MatchCall(SlotDraw) || i.MatchCall(SlotDrawIcon)))
		{
			var ins = c.Next;
			var target = (Mono.Cecil.MethodReference)ins.Operand;
			string wrapper = target.Name switch
			{
				"DrawItemIcon" => nameof(ItemDrawIcon),
				"Draw" when target.DeclaringType.Name == nameof(ItemSlot) => nameof(ItemSlotDraw),
				_ => items ? nameof(ItemSbDraw) : nameof(CursorSbDraw),
			};
			ins.OpCode = OpCodes.Call;
			ins.Operand = il.Import(typeof(HideCursor).GetMethod(wrapper, BindingFlags.Static | BindingFlags.NonPublic));
			c.Index++;
			n++;
		}
		Patched += n;
		DiagLog.Write($"[hide_cursor] {il.Method.Name} 换了 {n} 处绘制");
	}

	static void PatchMouseVisible(ILContext il)
	{
		var setter = typeof(Game).GetProperty(nameof(Game.IsMouseVisible)).GetSetMethod();
		var c = new ILCursor(il);
		int n = 0;
		while (c.TryGotoNext(MoveType.Before, i => i.MatchCallOrCallvirt(setter)))
		{
			c.Next.OpCode = OpCodes.Call;
			c.Next.Operand = il.Import(typeof(HideCursor).GetMethod(nameof(SetMouseVisible), BindingFlags.Static | BindingFlags.NonPublic));
			c.Index++;
			n++;
		}
		PatchedMouseVisible += n;
		DiagLog.Write($"[hide_cursor] {il.Method.Name} 换了 {n} 处 IsMouseVisible");
	}

	// ---- 包装:参数和被替换的方法一一对应(实例方法的 this 变成第一个参数) ----

	static void CursorSbDraw(SpriteBatch sb, Texture2D tex, Vector2 pos, Rectangle? src, Color color, float rot, Vector2 origin, float scale, SpriteEffects fx, float depth)
	{
		if (!HideCursorNow) sb.Draw(tex, pos, src, color, rot, origin, scale, fx, depth);
	}

	static void ItemSbDraw(SpriteBatch sb, Texture2D tex, Vector2 pos, Rectangle? src, Color color, float rot, Vector2 origin, float scale, SpriteEffects fx, float depth)
	{
		if (!HideItemsNow) sb.Draw(tex, pos, src, color, rot, origin, scale, fx, depth);
	}

	static void ItemSlotDraw(SpriteBatch sb, ref Item item, int context, Vector2 pos, Color light)
	{
		if (!HideItemsNow) ItemSlot.Draw(sb, ref item, context, pos, light);
	}

	// 返回值是最终缩放;第 40 层拿去算后面弹药小图标的位置,不画时随便给个原缩放
	static float ItemDrawIcon(Item item, int context, SpriteBatch sb, Vector2 pos, float scale, float sizeLimit, Color env)
	{
		if (!HideItemsNow) return ItemSlot.DrawItemIcon(item, context, sb, pos, scale, sizeLimit, env);
		return scale;
	}

	static void SetMouseVisible(Game game, bool visible)
	{
		game.IsMouseVisible = visible || (HideCursorNow && SystemCursor);
	}

	// ---- 配置 / HTTP ----

	public static void Apply(bool hidden, bool items, bool systemCursor)
	{
		bool was = Hidden;
		Hidden = hidden; HideItems = items; SystemCursor = systemCursor;
		// 关掉时立刻把系统光标收回去(否则要等下一帧 DoUpdate);开着且要系统光标就立刻显示
		if (Main.instance != null && !Main.dedServ)
			Main.instance.IsMouseVisible = Hidden && SystemCursor;
		if (was != Hidden) DiagLog.Write($"[hide_cursor] 游戏光标{(Hidden ? "隐藏" : "恢复")} 物品图标{(HideItems ? "一起藏" : "照画")} 系统光标{(SystemCursor ? "显示" : "不显示")}");
	}

	public static bool Handles(string path) => path == "/hide_cursor";

	// POST /hide_cursor {"on":true|false, "items":true|false, "system_cursor":true|false, "save":true}
	// 不给的字段不变;什么都不给就只看状态。默认 save=true:写回模组配置,重启后还是这个状态
	public static (int Status, string Body) Dispatch(string path, string payload)
	{
		try
		{
			using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
			var obj = doc.RootElement;
			if (obj.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_request");
			bool? on = Bool(obj, "on"), items = Bool(obj, "items"), sys = Bool(obj, "system_cursor"), save = Bool(obj, "save");
			bool changed = on.HasValue || items.HasValue || sys.HasValue;
			bool saved = false;
			if (changed)
			{
				// 只改几个静态量;存盘走主线程,免得和游戏里打开的配置界面撞
				if (!HttpServerSystem.OnMain(() =>
				{
					Apply(on ?? Hidden, items ?? HideItems, sys ?? SystemCursor);
					if (save ?? true) saved = SaveToConfig();
					return true;
				}, out _, timeoutMs: 2500))
					return Day2Http.Fail("game_busy", 503);
			}
			return Day2Http.Ok(new
			{
				ok = true,
				on = Hidden,
				items = HideItems,
				system_cursor = SystemCursor,
				saved,
				patched_draws = Patched,
				patched_mouse_visible = PatchedMouseVisible,
				note = "只是不画游戏光标,鼠标坐标和点击照常;系统光标要不要录进去看录屏软件(OBS 取消'捕获光标')",
			});
		}
		catch (ArgumentException e) { return Day2Http.Fail("bad_request", 400, e.Message); }
		catch (JsonException) { return Day2Http.Fail("bad_json"); }
	}

	static bool? Bool(JsonElement obj, string key)
	{
		if (!obj.TryGetProperty(key, out var v)) return null;
		if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException(key + " must be boolean");
		return v.GetBoolean();
	}

	// 写回 AiTerra_Config.json(ConfigManager.Save 是 internal,同 PlannerDebugHud 的做法;不触发 OnChanged)
	static bool SaveToConfig()
	{
		var config = Config.I;
		if (config == null) return false;
		config.HideCursor = Hidden;
		config.HideCursorItems = HideItems;
		config.HideCursorShowSystemCursor = SystemCursor;
		try
		{
			var m = typeof(ConfigManager).GetMethod("Save", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(ModConfig) }, null);
			if (m == null) { DiagLog.Write("[hide_cursor] 找不到 ConfigManager.Save,只在本次游戏内有效"); return false; }
			m.Invoke(null, new object[] { config });
			return true;
		}
		catch (Exception e)
		{
			DiagLog.Write("[hide_cursor] 存配置失败: " + (e.InnerException ?? e).Message);
			return false;
		}
	}
}
