using System;
using Microsoft.Xna.Framework;
using MonoMod.Cil;
using Terraria;
using Terraria.Audio;
using Terraria.ModLoader;

namespace AiTerra;

// 【切出去也继续跑】(11-06 主播:切出去游戏也要能运行,声音也别停)。原版单机失焦时三处会停(11-06 读 IL 确认,没有设置项):
//   1. Main.DoUpdate:hasFocus = IsActive,失焦且单机就 gamePaused = true 直接 return,整个世界停住
//   2. Player.Update:!hasFocus 时跳过整段输入,PlayerLoader.SetControls 也在里面 —— 就算不暂停,bot 也动不了
//   3. Main.UpdateAudio:!IsActive 就 PauseAll + 停环境音;音效看 DoUpdate 里算的 gameInactive / hasFocus 也不放
// 这里把 DoUpdate / UpdateAudio / DoDraw 里读的 Game.IsActive 换成"IsActive || 开关",游戏一直当自己有焦点:
// 1、2 一起好(hasFocus 是 DoUpdate 写的),3 也好;DoDraw 那两处是失焦时降画质、单机不刷新地图。
// 鼠标原版另有 IsActive 判断(PlayerInput.MouseInput),切出去在别的窗口点鼠标不会进游戏;键盘 SDL 只发给有焦点的窗口
public class BackgroundRun : ModSystem
{
    public static bool Enabled = true;   // Config.RunInBackground 写进来;/background_run 也能临时开关
    public static int Patched;
    static bool _lastReal = true;

    // 【后台特效也要动】(11-13 主播:"窗口在后台时特效没有效果,怒火药水不会旋转,下雨不会有雨落下")。
    // 上面三处只管了暂停/输入/声音;画面里还有一批直接读 Game.IsActive 的(11-13 读 IL):
    //   UpdateWeather(IsActive 才生成新雨滴 → 后台不下雨)、DrawInfernoRings(狱火光环转动/缩放)、DrawNPCDirect、DrawSurfaceBG(云/背景)、
    //   oldDrawWater、DrawItem(地上物品发光)、TileDrawing.Draw(花草随风摆)、PlayerDrawSet.BoringSetup_2(人物身上特效)、
    //   ModPylon.DefaultDrawPylonCrystal(晶塔晶体)、CinematicManager.Update。都是画面,换成同一个"IsActive || 开关"。
    // 不动:PlayerInput.MouseInput/GamePadInput(否则在别的窗口点鼠标会进游戏)、菜单/存档列表/选项界面、UpdatePlayTimer、DropTombstone
    static readonly (Type type, string name)[] VisualTargets =
    {
        (typeof(Main), "UpdateWeather"), (typeof(Main), "DrawInfernoRings"), (typeof(Main), "DrawNPCDirect"),
        (typeof(Main), "DrawSurfaceBG"), (typeof(Main), "oldDrawWater"), (typeof(Main), "DrawItem"),
        (typeof(Terraria.GameContent.Drawing.TileDrawing), "Draw"),
        (typeof(Terraria.DataStructures.PlayerDrawSet), "BoringSetup_2"),
        (typeof(ModPylon), "DefaultDrawPylonCrystal"),
        (typeof(Terraria.Cinematics.CinematicManager), "Update"),
    };

    public override void Load()
    {
        if (Main.dedServ) return;
        IL_Main.DoUpdate += Patch;
        IL_Main.UpdateAudio += Patch;
        IL_Main.DoDraw += Patch;
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
        foreach (var (type, name) in VisualTargets)
            foreach (var mi in type.GetMethods(all))
                if (mi.Name == name && mi.GetMethodBody() != null)
                {
                    try { MonoModHooks.Modify(mi, Patch); }
                    catch (Exception e) { Mod.Logger.Warn($"background visuals: {type.Name}.{name} 没补上:{e.Message}"); }
                }
    }

    public override void Unload()
    {
        if (Main.dedServ) return;
        IL_Main.DoUpdate -= Patch;
        IL_Main.UpdateAudio -= Patch;
        IL_Main.DoDraw -= Patch;
        Patched = 0;
    }

    static void Patch(ILContext il)
    {
        var c = new ILCursor(il);
        int n = 0;
        while (c.TryGotoNext(MoveType.After, i => i.MatchCallOrCallvirt<Game>("get_IsActive")))
        {
            c.EmitDelegate<Func<bool, bool>>(Active);
            n++;
        }
        Patched += n;
        DiagLog.Write($"[background] {il.Method.Name} 换了 {n} 处 IsActive");
    }

    static bool Active(bool real)
    {
        if (real != _lastReal)
        {
            _lastReal = real;
            if (real && Enabled) SwallowFocusClick();
            DiagLog.Write($"[background] 窗口{(real ? "回到前台" : "切到后台")},{(Enabled ? "照常运行" : "按原版暂停")}");
        }
        return real || Enabled;
    }

    // 【点回窗口的那一下不能算挥东西】(11-06 实测:手上是世界魔镜,主播点一下游戏窗口就换了世界,来回换了 18 次)。
    // 原版失焦时每帧 delayUseItem = true、mouseLeftRelease = false,点回来那一下要松开才算;我们让它一直"有焦点",
    // 这层保护没了。不能照抄 delayUseItem:它在 SetControls 之后才查,bot 正按着用(挖矿)时会一直清不掉。
    // 所以只吞【人的鼠标】:回到前台起,到物理左右键都松开为止(最多 3 秒),每帧在玩家更新前把鼠标那几个触发清掉。
    // 人的点击是 Player.Update 里 Triggers.Current.CopyInto 进 controlUseItem 的,bot 的 SetControls 在那之后,不受影响
    static bool _swallow;
    static int _swallowFrames;
    const int MaxSwallowFrames = 180;

    static void SwallowFocusClick()
    {
        _swallow = true; _swallowFrames = 0;
        Main.mouseLeftRelease = false;
        Main.mouseRightRelease = false;
        Main.mouseMiddleRelease = false;
        Main.mouseXButton1Release = false;
        Main.mouseXButton2Release = false;
    }

    public override void PreUpdatePlayers()
    {
        if (!_swallow) return;
        var m = Microsoft.Xna.Framework.Input.Mouse.GetState();
        bool held = m.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed || m.RightButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        if (!held || ++_swallowFrames > MaxSwallowFrames)
        {
            _swallow = false;
            if (_swallowFrames > 0) DiagLog.Write($"[background] 点回窗口的那一下吞掉了({_swallowFrames} 帧)");
            return;
        }
        var cur = Terraria.GameInput.PlayerInput.Triggers.Current;
        cur.MouseLeft = false;
        cur.MouseRight = false;
        Main.mouseLeft = false; Main.mouseRight = false;
        Main.mouseLeftRelease = false; Main.mouseRightRelease = false;
    }

    // 【AI 窗口不吃人的鼠标键盘】(12-02 主播:测试开的新窗口不在前台,我在别处点左键它也会用东西,用了魔镜测试位置就变了)。
    // AI 窗口(CanAutomate)里,窗口没有真焦点时,或者设了环境变量 AITERRA_NO_HUMAN_INPUT=1(测试窗口用,有焦点也不吃),
    // 每帧输入更新完就把人的鼠标键、滚轮(后台滚轮会换快捷栏)、按键触发全清掉。
    // bot 不经过这些:移动/使用都在 SetControls 里写 control*,全仓库没有模拟鼠标点击;KeyPress 的按键注入在这之后写,不受影响。
    // 由 KeyPress.PostUpdateInput 开头调(要排在它注入按键之前)
    public static readonly bool IgnoreHuman = EnvVar.Get("NO_HUMAN_INPUT") == "1";
    static bool _blocking;
    internal static void BlockHumanInput()
    {
        if (Main.dedServ || Main.gameMenu || !AgentNetwork.CanAutomate) return;
        bool block = IgnoreHuman || !RealFocus;
        if (block != _blocking)
        {
            _blocking = block;
            DiagLog.Write(block ? $"[background] 不吃人的鼠标键盘({(IgnoreHuman ? "AITERRA_NO_HUMAN_INPUT=1" : "窗口没有焦点")})" : "[background] 窗口有焦点,人的鼠标键盘照常");
        }
        if (!block) return;
        var t = Terraria.GameInput.PlayerInput.Triggers;
        t.Current.Reset();
        t.Update();   // 按清空后的 Current 重算 JustPressed/JustReleased(快捷回血、数字键换栏这些看 JustPressed)
        Main.mouseLeft = Main.mouseRight = Main.mouseMiddle = Main.mouseXButton1 = Main.mouseXButton2 = false;
        Main.mouseLeftRelease = Main.mouseRightRelease = false;
        Terraria.GameInput.PlayerInput.ScrollWheelDelta = 0;
        Terraria.GameInput.PlayerInput.ScrollWheelDeltaForUI = 0;
    }

    // 真实焦点(不经过上面的替换)
    public static bool RealFocus => Main.instance != null && Main.instance.IsActive;

    public static string StatusJson()
    {
        bool? music = null;
        if (Main.audioSystem is LegacyAudioSystem las && Main.curMusic > 0 && Main.curMusic < las.AudioTracks.Length && las.AudioTracks[Main.curMusic] is { } t)
            music = t.IsPlaying && !t.IsPaused;
        return "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false")
            + ",\"patched\":" + Patched
            + ",\"window_focused\":" + (RealFocus ? "true" : "false")
            + ",\"has_focus\":" + (Main.hasFocus ? "true" : "false")
            + ",\"paused\":" + (Main.gamePaused ? "true" : "false")
            + ",\"music\":" + Main.curMusic + ",\"music_playing\":" + (music.HasValue ? (music.Value ? "true" : "false") : "null")
            + ",\"tick\":" + Main.GameUpdateCount + "}";
    }
}
