using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra;

// 【11-22 主播：自动插火把判亮度时不算发光宠物的光】AI 娘皮肤(deepseek 模组)的白龙光宠物 WhiteDragonLightPet 每帧
// Lighting.AddLight(1.05,1,1.14)，飘在人头侧 3~4 格，7×7 平均亮度一直 >50，上个专家档几乎没插过火把。
// 主播要"画面上照样亮"：tML 的画面着色和 Lighting.Brightness 读的是同一张光照图，做不到只显示不计入，所以在读亮度时把宠物那份扣掉：
//   原版 LightMap.BlurLine 逐格取各光源衰减后的【最大值】(不是相加)，每走一格 ×LightDecayThroughAir，横竖各扫=曼哈顿距离。
//   宠物单独能照出的上限 = 发光 × 衰减^距离(按最慢的衰减算，穿墙只会更暗)。
//   每格每个通道：实测 ≤ 上限 → 这格的光全能由宠物解释，按 0 算；高于上限 → 有别的光源(火把/天光/岩浆)，按实测算。
// 宠物发了多少光不用猜：光宠物 AI 前后数 LightingEngine._perFrameLights 新增的条目(位置+颜色原样)。
// 所有玩家的光宠物都算(联机时队友的白龙也在旁边)，原版光宠物(妖精/鬼火等)同理。旧光照模式(复古/迷幻)没有这张表，不扣。
public sealed class PetLightGlobal : GlobalProjectile
{
	public override bool PreAI(Projectile projectile)
	{
		if (IsLightPet(projectile)) PetLight.Begin();
		return true;
	}

	public override void PostAI(Projectile projectile)
	{
		if (IsLightPet(projectile)) PetLight.End();
	}

	static bool IsLightPet(Projectile p) => !Main.dedServ && p.type >= 0
		&& p.type < ProjectileID.Sets.LightPet.Length && ProjectileID.Sets.LightPet[p.type];
}

public static class PetLight
{
	const int KeepTicks = 8;   // 光照图比 AI 晚一两帧算，人跑起来宠物位置要留几帧
	readonly record struct Emit(uint Tick, int X, int Y, Vector3 Color);
	static readonly List<Emit> Emits = new();
	static readonly FieldInfo EngineField = typeof(Lighting).GetField("_activeEngine", BindingFlags.NonPublic | BindingFlags.Static);
	static readonly FieldInfo ListField = typeof(LightingEngine).GetField("_perFrameLights", BindingFlags.NonPublic | BindingFlags.Instance);
	static readonly FieldInfo MapField = typeof(LightingEngine).GetField("_activeLightMap", BindingFlags.NonPublic | BindingFlags.Instance);
	static FieldInfo _pos, _color;
	static IList _list;
	static int _before = -1;
	public static string Source { get; private set; } = "idle";

	static ILightingEngine Engine() => EngineField?.GetValue(null) as ILightingEngine;

	internal static void Begin()
	{
		_list = null; _before = -1;
		try
		{
			if (Engine() is not LightingEngine engine || ListField == null) { Source = "legacy_lighting_unsupported"; return; }
			_list = ListField.GetValue(engine) as IList;
			_before = _list?.Count ?? -1;
		}
		catch (Exception) { _list = null; _before = -1; Source = "reflection_failed"; }
	}

	internal static void End()
	{
		var list = _list; int before = _before;
		_list = null; _before = -1;
		if (list == null || before < 0 || list.Count <= before) return;
		try
		{
			for (int i = before; i < list.Count; i++)
			{
				object light = list[i];
				if (_pos == null)
				{
					var t = light.GetType();
					_pos = t.GetField("Position"); _color = t.GetField("Color");
					if (_pos == null || _color == null) { Source = "reflection_failed"; return; }
				}
				var at = (Point)_pos.GetValue(light);
				var c = (Vector3)_color.GetValue(light);
				Emits.Add(new Emit(Main.GameUpdateCount, at.X, at.Y, c));
			}
			Source = "engine";
			if (Emits.Count > 512) Prune();
		}
		catch (Exception) { Source = "reflection_failed"; }
	}

	static void Prune() => Emits.RemoveAll(e => unchecked(Main.GameUpdateCount - e.Tick) > KeepTicks);

	public static int Recent { get { Prune(); return Emits.Count; } }

	// 宠物单独能照出的上限(原始光照值，未乘 GlobalBrightness)
	static Vector3 Ceiling(int x, int y, Vector3 decay)
	{
		Vector3 best = Vector3.Zero;
		foreach (var e in Emits)
		{
			int d = Math.Abs(x - e.X) + Math.Abs(y - e.Y);
			if (d > 40) continue;
			var v = new Vector3(e.Color.X * MathF.Pow(decay.X, d), e.Color.Y * MathF.Pow(decay.Y, d), e.Color.Z * MathF.Pow(decay.Z, d));
			best = Vector3.Max(best, v);
		}
		return best;
	}

	// 每个通道最慢的衰减：空气和水取大(水里蓝光衰减比空气慢)，保证是上限
	static Vector3 Decay(ILightingEngine engine)
	{
		float air = 0.91f; Vector3 water = new Vector3(0.88f, 0.96f, 1.015f) * 0.91f;
		try
		{
			if (engine is LightingEngine le && MapField?.GetValue(le) is LightMap map)
			{ air = map.LightDecayThroughAir; water = map.LightDecayThroughWater; }
		}
		catch (Exception) { }
		var d = new Vector3(Math.Max(air, water.X), Math.Max(air, water.Y), Math.Max(air, water.Z));
		return Vector3.Clamp(d, Vector3.Zero, new Vector3(0.999f));
	}

	public static float Decay() => Decay(Engine()).X;

	// 扣掉宠物光后的亮度，和 Lighting.Brightness 同一个量纲(GlobalBrightness × 三通道平均)。(cx,cy) 是采样中心
	// 被宠物盖住的格子不直接算 0：白龙比火把亮，宠物那一侧的格子里火把光全被盖住，实测插了火把还一直 26~29 < 35，
	// 站着不动每 3.8 秒又插一支。所以从周围 ±Scan 格里【没被盖住】的格子(火把本身那格最亮，总能露出来)按同样的衰减往回推：
	// 别的光 ≈ max(露出来的格子 × 衰减^距离)，再不超过实测。全黑时没有露出来的格子 → 0。
	const int Scan = 12;
	public static Func<int, int, float> BrightnessReader(int cx, int cy)
	{
		var engine = Engine();
		if (engine == null) return (_, _) => float.NaN;
		Prune();
		if (Emits.Count == 0 || engine is not LightingEngine) return (x, y) => SafeRaw(engine, x, y);
		var decay = Decay(engine);
		var pow = new Vector3[2 * Scan * 2 + 2];
		pow[0] = Vector3.One;
		for (int i = 1; i < pow.Length; i++) pow[i] = pow[i - 1] * decay;
		// 露出来的格子：每个通道单独判，没露出来的通道记 -1
		var shown = new List<(int X, int Y, Vector3 V)>();
		var cache = new Dictionary<(int, int), (Vector3 C, Vector3 O)>();
		for (int y = cy - Scan; y <= cy + Scan; y++)
			for (int x = cx - Scan; x <= cx + Scan; x++)
			{
				if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) continue;
				Vector3 c;
				try { c = engine.GetColor(x, y); }
				catch (Exception) { continue; }
				var pet = Ceiling(x, y, decay);
				// 余量：光照图 1/255 量化抖动、半格位置误差
				var o = new Vector3(c.X > pet.X * 1.03f + 0.01f ? c.X : -1f,
					c.Y > pet.Y * 1.03f + 0.01f ? c.Y : -1f, c.Z > pet.Z * 1.03f + 0.01f ? c.Z : -1f);
				cache[(x, y)] = (c, o);
				if (o.X > 0 || o.Y > 0 || o.Z > 0) shown.Add((x, y, o));
			}
		return (x, y) =>
		{
			if (!cache.TryGetValue((x, y), out var cell)) return float.NaN;
			var (c, o) = cell;
			var est = Vector3.Zero;
			if (o.X < 0 || o.Y < 0 || o.Z < 0)
				foreach (var s in shown)
				{
					int d = Math.Abs(x - s.X) + Math.Abs(y - s.Y);
					if (d >= pow.Length) continue;
					est = Vector3.Max(est, Vector3.Max(s.V, Vector3.Zero) * pow[d]);
				}
			float r = o.X >= 0 ? o.X : Math.Min(c.X, est.X);
			float g = o.Y >= 0 ? o.Y : Math.Min(c.Y, est.Y);
			float b = o.Z >= 0 ? o.Z : Math.Min(c.Z, est.Z);
			return Lighting.GlobalBrightness * (r + g + b) / 3f;
		};
	}

	static float SafeRaw(ILightingEngine engine, int x, int y)
	{
		try { var c = engine.GetColor(x, y); return Lighting.GlobalBrightness * (c.X + c.Y + c.Z) / 3f; }
		catch (Exception) { return float.NaN; }
	}

	public static void Reset() { Emits.Clear(); _list = null; _before = -1; Source = "idle"; }
}
