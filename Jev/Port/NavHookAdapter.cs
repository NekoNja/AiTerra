using System;
using Microsoft.Xna.Framework;
using Terraria;
using AiTerra.Nav.Core;
using AiTerra.Nav.Game;

namespace AiTerra.JevariaCombat;

// 【战斗 ↔ 寻路钩爪仿真的只读适配层】(11-23 战斗长期判断重构,docs/COMBAT_LONGTERM_1123.md)。
// 战斗模块对 Nav/Core 只在这里调用,不改它(寻路会话在改 Grapple.cs);那边签名变了只改这个文件。
// 规则(寻路那边按原版逐条核对过,见 Nav/Core/HookSprint.cs 文件头、Grapple.cs):
//  · 钩头从人中心朝瞄准点以 shootSpeed 直飞,每帧先看离人中心超没超射程、再看中心 10×10 小框压到的格,第一格能挂的就挂;
//    挂上时钩头被摆到那格中心(半砖低 4 像素),人朝它拉。
//  · 拉力按钩爪种类:普通 11、蝙蝠钩 14、487/935 12、月钩 16(NavSnapshot.HookOf)。
//  · 挂着按跳:Port145 1.4.5 规则(直播默认开)= 上一帧速度 <2 才是一次满跳,否则只松钩、速度原样留着(竖直 +0.01);
//    tML 规则 = 拉力竖直分量恰好 0 才半跳,否则同样只松钩。
internal static class NavHookAdapter
{
    static NavProfile _profile;
    static ulong _profileTick;
    static int _profilePlayer = -1;

    // 寻路档案(钩爪射程、钩速、拉力、跳规则)。ProfileOf 要翻背包,半秒刷一次
    public static NavProfile Profile(Player p)
    {
        if (_profile == null || _profilePlayer != p.whoAmI || Main.GameUpdateCount - _profileTick >= 30)
        {
            _profile = NavSnapshot.ProfileOf(p);
            _profileTick = Main.GameUpdateCount;
            _profilePlayer = p.whoAmI;
        }
        return _profile;
    }

    public static bool GrappleJump145(Player p) => Profile(p).GrappleJump145;
    public static float PullSpeed(Player p) => Profile(p).HookPullSpeed > 0f ? Profile(p).HookPullSpeed : 11f;

    static readonly Func<int, int, NavCell> LiveCell = NavSnapshot.CellAt;

    // 钩头从 from 朝 aim 飞(按实时地图):挂上返回钩头被摆到的中心和飞了几帧;飞出射程/碰到未加载的格返回 null。
    // flySpeed = 钩头每帧走的像素(含 extraUpdates),rangePx = 射程
    public static (Vector2 Head, int Ticks, Point Tile)? Fly(Player p, Vector2 from, Vector2 aim, float flySpeed, float rangePx)
    {
        var prof = Profile(p) with { HookShootSpeed = flySpeed, HookRangePx = rangePx };
        bool unk = false;
        var tile = GrappleSim.FlyHook(LiveCell, prof, from.X, from.Y, aim.X, aim.Y, out int ticks, ref unk);
        if (tile is not TilePos t) return null;
        var cell = NavSnapshot.CellAt(t.X, t.Y);
        var head = new Vector2(t.X * 16f + 8f, (float)GrappleSim.HookCenterY(cell, t.Y));
        return (head, Math.Max(1, ticks), new Point(t.X, t.Y));
    }
}
