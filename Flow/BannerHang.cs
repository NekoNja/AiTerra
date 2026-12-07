using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 闲下来就把背包里的旗子挂到身边:旗子挂起来才给加成,揣在包里只占格子。
	// 旗子吊在方块或平台底下。11-09 主播:"无法放脚底平台,我希望让他能自动周围6x6范围内找到地方把旗帜放了"——
	// 所以只找身边 Reach 格以内(脚下平台的底下也算),不专门走过去;身边没地方就留着,走到有地方再挂。
	// 主播又说"挂棋可以直接用长手挂,搜10x10范围吧":挂的那几帧手长 +ArmBonus 格(原版 5/4 → 11/10),身边 10 格都够得着。
	// 战斗场地里只许挂在层平台正下方(Arena.BannerSpotOk);以前整座场地一律不挂,人站在大战斗平台层上就永远挂不上
	public static class BannerHang
	{
		// 【独立开关,默认开】11-08 主播:"自动放棋子得和 autoloot 分开,自动放棋子可以始终开,autoloot 要偶尔关闭"。
		// 以前跟着 LootPickup.Enabled 走,/loot 一关(下水、进 NPC 房子时常关)旗子也跟着不挂。关它用 /banners {"on":false}
		public static bool Enabled = true;

		const int ScanEvery = 60, Reach = 10, ArmBonus = 6, BagSlots = 50;

		// Arm:地方找好了先空一帧,让 ResetEffects 那一下把手长加上(ArmKeep),下一帧才真放;Place:等 PlaceAction 放完
		enum Ph { Idle, Arm, Place }
		static Ph _ph = Ph.Idle;
		static (int x, int y) _spot;
		static readonly HashSet<(int, int)> _bad = new();   // 试过挂不上的格,本局不再试

		// 身边格按"离人近→列小→行小"排好,挑第一个能挂的就是最近的那格
		static readonly (int dx, int dy)[] Offsets =
			(from dx in Enumerable.Range(-Reach, 2 * Reach + 1)
			 from dy in Enumerable.Range(-Reach, 2 * Reach + 1)
			 orderby dx * dx + dy * dy, dx, dy
			 select (dx, dy)).ToArray();

		public static void Tick()
		{
			Player p = Main.LocalPlayer;
			if (p is not { active: true, dead: false }) { _ph = Ph.Idle; return; }
			if (_ph == Ph.Arm) { FireArmed(p); return; }
			if (_ph == Ph.Place) { AwaitPlaced(); return; }
			LookForSpot(p);
		}

		static void FireArmed(Player p)
		{
			int slot = BannerSlot(p);
			if (slot < 0 || Hung(_spot)) { _ph = Ph.Idle; return; }
			Item flag = p.inventory[slot];
			DiagLog.Write($"[banner] 挂 {flag.Name} ({_spot.x},{_spot.y})");
			if (PlaceAction.Start(flag.type.ToString(), _spot.x, _spot.y, 1, 0, 0, true, out _)) { _ph = Ph.Place; return; }
			_bad.Add(_spot);
			_ph = Ph.Idle;
		}

		static void AwaitPlaced()
		{
			if (PlaceAction.IsRunning) return;
			if (Hung(_spot)) DiagLog.Write($"[banner] 挂好了 ({_spot.x},{_spot.y})");
			else _bad.Add(_spot);
			_ph = Ph.Idle;
		}

		static void LookForSpot(Player p)
		{
			if (!Enabled || Manual.On || Main.GameUpdateCount % ScanEvery != 0) return;
			if (p.noBuilding) return;   // 撒旦军队的禁建区里原版挂不上
			// 打 boss 时不挂(11-13 专家毁灭者:boss 离得远、身边没小怪,FoeNear 为假,人举着僵尸旗去挂,战斗报"手上在用 僵尸旗"13 次)
			if (Dodge.InBossFight || NPC.AnyNPCs(NPCID.TheDestroyer) || Main.npc.Any(n => n != null && n.active && n.boss)) return;
			int slot = BannerSlot(p);
			if (slot < 0 || StateSnapshotPlayer.AnyWork() || LootPickup.FoeNear(p)) return;
			if (FindSpot(p, p.inventory[slot].placeStyle) is not { } spot) return;
			_spot = spot;
			_ph = Ph.Arm;
		}

		static bool Hung((int x, int y) at)
		{
			Tile t = Main.tile[at.x, at.y];
			return t.HasTile && t.TileType == TileID.Banners;
		}

		// 挂旗那几帧的长手。原版每帧 ResetEffects 把 tileRangeX/Y 打回 5/4,只能在 ResetEffects 里每帧再加(做法同 Arena.ArmKeep);
		// 挂完(或没挂上)回 Idle,下一帧就恢复原版手长。长手臂(Concessions.LongArmOn)开着时不再叠加
		public static void ArmKeep()
		{
			bool hanging = _ph == Ph.Arm || _ph == Ph.Place;
			if (!hanging || Concessions.LongArmOn) return;
			Player.tileRangeX += ArmBonus;
			Player.tileRangeY += ArmBonus;
		}

		// 背包前 50 格里第一面没收藏的旗子
		public static int BannerSlot(Player p) => Pockets.First(p, it => !it.favorited && it.createTile == TileID.Banners, BagSlots);

		// 身边能挂的格里离人最近的一格。挂不挂得住让原版 TileObject.CanPlace 说了算,不自己判
		static (int x, int y)? FindSpot(Player p, int style)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			foreach (var (dx, dy) in Offsets)
			{
				int x = cx + dx, y = cy + dy;
				if (!Predicates.InBounds(x, y) || _bad.Contains((x, y)) || !Arena.BannerSpotOk(x, y)) continue;
				Tile t = Main.tile[x, y];
				if (t.HasTile || t.LiquidAmount > 0) continue;
				if (TileObject.CanPlace(x, y, TileID.Banners, style, 0, out _, true)) return (x, y);
			}
			return null;
		}
	}
}
