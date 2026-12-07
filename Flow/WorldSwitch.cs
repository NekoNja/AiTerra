using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader;

namespace AiTerra
{
	// 换世界(世界魔镜,见 Items/WorldMirror.cs)。
	//   agent:/world_switch {"world":"名字"} → 这里把世界魔镜换上手、举起来(和回城一样,举着的时候手归这里,战斗不换武器),
	//          举到一半 WorldMirror.UseStyle 调 Fire:存档退到菜单,再进目标世界。人物不变,背包、存钱罐跟着走
	//   人手动用:Target 没指定就按世界列表(按名字排)换到下一个
	// 判据是真进了新世界(Main.ActiveWorldFileData 换了),不是键按下去了
	public class WorldSwitchSystem : Terraria.ModLoader.ModSystem
	{
		public override void OnWorldLoad() => WorldSwitch.OnWorldLoaded();
	}

	public static class WorldSwitch
	{
		const string Owner = "worldswitch";
		const int AttemptTicks = 240, MaxTries = 3;

		// 【世界魔镜平时放在宠物里】(11-06 主播):放在快捷栏/背包里,人误点一下、或者代码挥到一半换手到它,就换了世界。
		// 所以 Fetch:身上没有就先从宠物存钱罐取出来;Stow:到了新世界再放回宠物。人手动举魔镜换过去的也放回
		enum Ph { Idle, Fetch, Use, Switching, Stow, Done }
		static Ph _ph = Ph.Idle;
		static int _ticks, _tries, _slot;
		static bool _swung;
		const int StowTicks = 60 * 30, StowTries = 3;
		static int _stowTicks, _stowTries;
		static bool _stowStarted;
		static int MirrorType => ModContent.ItemType<WorldMirror>();
		static string _why = "";
		static string _fromPath = "";

		// 下一次世界魔镜要去的世界:世界名或文件名(不带 .wld);空 = 列表里下一个
		public static string Target = "";
		public static string Outcome = "idle";
		public static string Reason = "";
		public static string LastFrom = "", LastTo = "";

		public static bool IsRunning => _ph is Ph.Fetch or Ph.Use or Ph.Switching or Ph.Stow;
		public static bool HoldsHand => _ph == Ph.Use;

		public static string CurrentName => Main.ActiveWorldFileData?.Name ?? "";

		public static bool Start(string target, out string why)
		{
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : Main.netMode != Terraria.ID.NetmodeID.SinglePlayer ? "singleplayer_only" : "";
			if (why.Length > 0) return false;
			if (IsRunning) { why = "busy"; return false; }
			bool inPet = Find(p) < 0 && PetBank.InPet(p, MirrorType);
			if (Find(p) < 0 && !inPet) { why = "no_world_mirror"; return false; }
			var dest = Resolve(target, out why);
			if (dest == null) return false;
			if (dest.Path == Main.ActiveWorldFileData?.Path) { why = "already_here"; return false; }
			Target = target ?? "";
			Halt.All();
			_tries = 0;
			if (inPet)
			{
				if (!PetBank.Start("withdraw", "", 1, "", out why, MirrorType)) { why = "世界魔镜在宠物里,取不出来:" + why; return false; }
				Outcome = "running"; Reason = ""; _why = "从宠物里取世界魔镜"; _ph = Ph.Fetch;
				DiagLog.Write($"[world] 世界魔镜在宠物里,先取出来 {CurrentName} → {dest.Name}");
				return true;
			}
			Outcome = "running"; Reason = "";
			DiagLog.Write($"[world] 举世界魔镜 {CurrentName} → {dest.Name}");
			Begin();
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (_ph == Ph.Stow) { EndStow($"叫停了,世界魔镜留在身上({why})"); return; }
			if (_ph is not (Ph.Fetch or Ph.Use)) return;
			Finish("stopped", why);
		}

		// 取魔镜:等 PetBank 那边做完(小鲸鱼抱起来、存钱罐开 5~10 秒),取到了就举
		static void TickFetch(Player p)
		{
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (PetBank.IsRunning) { _why = "从宠物里取世界魔镜"; return; }
			if (Find(p) < 0) { Finish("failed", $"没从宠物里取出世界魔镜:{PetBank.Outcome} {PetBank.Reason}"); return; }
			DiagLog.Write("[world] 世界魔镜取出来了,举起来");
			Begin();
		}

		// 放回魔镜:到了新世界,宠物跟上来了就存进去。存不进去(被打断)再试,最后放不回去也算换世界成功,原因写在 reason
		static void TickStow(Player p)
		{
			if (p == null || !p.active) return;
			_stowTicks++;
			if (_stowStarted)
			{
				if (PetBank.IsRunning) { _why = "把世界魔镜放回宠物"; return; }
				_stowStarted = false;
				if (Find(p) < 0) { EndStow(""); return; }
				_why = $"放回宠物没成:{PetBank.Reason}";
				if (++_stowTries >= StowTries) { EndStow($"世界魔镜没放回宠物,留在身上:{PetBank.Reason}"); return; }
			}
			if (Find(p) < 0) { EndStow("", stored: false); return; }
			if (_stowTicks > StowTicks) { EndStow($"世界魔镜没放回宠物,留在身上:{_why}"); return; }
			if (p.dead) { _why = "等复活"; return; }
			if (!PetBank.HasPet(p))
			{
				_why = "没召唤能存东西的宠物";
				if (_stowTicks > 60 * 5) EndStow("没召唤能存东西的宠物,世界魔镜留在身上");
				return;
			}
			if (PetBank.IsRunning) { _why = "存钱罐在忙"; return; }
			if (p.itemAnimation > 0) { _why = "等手上挥完"; return; }
			// 刚进世界宠物还在飞过来(30 格内才开得了):隔半秒试一次
			if (_stowTicks % 30 != 0) return;
			if (!PetBank.Start("deposit", "", 0, "", out string why, MirrorType)) { _why = why; return; }
			_stowStarted = true;
			DiagLog.Write("[world] 到了,把世界魔镜放回宠物");
		}

		static void EndStow(string note, bool stored = true)
		{
			Outcome = "done"; Reason = note; _ph = Ph.Done; _why = "";
			DiagLog.Write(note.Length > 0 ? $"[world] {note}" : stored ? "[world] 世界魔镜放回宠物了" : "[world] 世界魔镜不在身上,不用放");
		}

		static void Begin() { _tries++; _ticks = 0; _swung = false; _why = ""; _ph = Ph.Use; }

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome; Reason = reason; _ph = Ph.Done;
			AxisLock.Release(Owner);
			DiagLog.Write($"[world] 结束 {outcome} {reason}");
		}

		// 每帧在 SetControls 里调,排在 Combat 前面(和 Recall 一样)
		public static void Tick(Player p)
		{
			if (_ph == Ph.Fetch) { TickFetch(p); return; }
			if (_ph == Ph.Stow) { TickStow(p); return; }
			if (_ph != Ph.Use) return;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }
			if (++_ticks > AttemptTicks || _swung && p.itemAnimation == 0)
			{
				string why = _why.Length > 0 ? _why : _swung ? "举完了没换世界" : "一直没举起来";
				if (_tries >= MaxTries) { Finish("failed", $"{MaxTries}次都没换成,最后一次:{why}"); return; }
				DiagLog.Write($"[world] 第{_tries}次没成:{why},再来");
				AxisLock.Release(Owner);
				Begin();
				return;
			}
			if (p.itemAnimation > 0 && p.HeldItem?.type != ModContent.ItemType<WorldMirror>()) { _why = "等手上那一下挥完"; return; }
			if (p.CCed || p.noItems) { _why = "被定身或缴械"; return; }
			if (!AxisLock.Has(Owner, Ax.Use))
			{
				string holder = AxisLock.Held(Ax.Use);
				if (holder.Length > 0) AxisLock.Release(holder);
				if (!AxisLock.Take(Owner, Ax.Use, () => HoldsHand)) { _why = $"抢不到手 {AxisLock.Dump()}"; return; }
			}
			if (p.itemAnimation > 0) { _swung = true; p.selectedItem = _slot; return; }
			int from = Find(p);
			if (from < 0) { Finish("failed", "no_world_mirror"); return; }
			_slot = PlaceAction.HomeSlot(from);
			p.selectedItem = _slot;
			p.controlUseItem = _ticks % 2 == 1;   // 隔帧按,和回城一样
		}

		// 世界魔镜举到一半:存档退到菜单,再进目标世界
		public static void Fire(Player p)
		{
			if (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer) { Main.NewText("世界魔镜只能在单人模式用", 255, 120, 120); return; }
			var dest = Resolve(Target, out string why);
			if (dest == null) { Main.NewText($"世界魔镜:找不到要去的世界({why})", 255, 120, 120); if (_ph == Ph.Use) Finish("failed", why); return; }
			if (dest.Path == Main.ActiveWorldFileData?.Path) { Main.NewText("已经在这个世界了", 255, 200, 120); if (_ph == Ph.Use) Finish("failed", "already_here"); return; }
			string path = dest.Path, name = dest.Name;
			LastFrom = CurrentName; LastTo = name; _fromPath = Main.ActiveWorldFileData?.Path ?? "";
			_ph = Ph.Switching; Outcome = "switching"; Reason = "";
			AxisLock.Release(Owner);
			Target = "";
			DiagLog.Write($"[world] 换世界 {LastFrom} → {name},先存档");
			// 存世界和人物都在后台线程做完才回调;进新世界要回主线程
			WorldGen.SaveAndQuit(() => MainThread.Queue(() => Enter(path, name)));
		}

		static void Enter(string path, string name)
		{
			Main.LoadWorlds();
			var data = Main.WorldList.FirstOrDefault(w => w.Path == path);
			if (data == null) { Outcome = "failed"; Reason = $"存完档找不到 {name}"; _ph = Ph.Done; return; }
			Main.ActivePlayerFileData?.SetAsActive();
			data.SetAsActive();
			Main.menuMode = 10;
			WorldGen.playWorld();
		}

		// 进了新世界(ModSystem.OnWorldLoad 调):记结果
		public static void OnWorldLoaded()
		{
			if (_ph != Ph.Switching) return;
			bool moved = Main.ActiveWorldFileData != null && Main.ActiveWorldFileData.Path != _fromPath;
			DiagLog.Write($"[world] 到了 {CurrentName}({(moved ? "done" : "failed")})");
			if (!moved) { Outcome = "failed"; Reason = "进的还是原来的世界"; _ph = Ph.Done; return; }
			// 到了先别报 done:世界魔镜放回宠物以后才算完(outcome=stowing,running=true)
			Outcome = "stowing"; Reason = ""; _why = "";
			_stowTicks = 0; _stowTries = 0; _stowStarted = false;
			_ph = Ph.Stow;
		}

		// 目标世界:世界名(不分大小写)或文件名;空 = 按名字排的下一个
		static WorldFileData Resolve(string target, out string why)
		{
			why = "";
			Main.LoadWorlds();
			var list = Main.WorldList.Where(w => w != null && w.IsValid).OrderBy(w => w.Name, System.StringComparer.OrdinalIgnoreCase).ToList();
			if (list.Count == 0) { why = "no_worlds"; return null; }
			if (!string.IsNullOrWhiteSpace(target))
			{
				string t = target.Trim();
				var hit = list.FirstOrDefault(w => string.Equals(w.Name, t, System.StringComparison.OrdinalIgnoreCase))
					?? list.FirstOrDefault(w => string.Equals(Path.GetFileNameWithoutExtension(w.Path), t, System.StringComparison.OrdinalIgnoreCase));
				if (hit == null) why = $"no_such_world:{t}(有:{string.Join("、", list.Select(w => w.Name))})";
				return hit;
			}
			string cur = Main.ActiveWorldFileData?.Path ?? "";
			int i = list.FindIndex(w => w.Path == cur);
			return list[(i + 1) % list.Count];
		}

		static int Find(Player p)
		{
			int type = ModContent.ItemType<WorldMirror>();
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				if (p.inventory[i] != null && !p.inventory[i].IsAir && p.inventory[i].type == type) return i;
			return -1;
		}

		public static string ListJson()
		{
			Main.LoadWorlds();
			var sb = new StringBuilder("{\"ok\":true,\"current\":\"").Append(HttpServerSystem.JsonEscPublic(CurrentName)).Append("\",\"worlds\":[");
			bool first = true;
			foreach (var w in Main.WorldList.Where(w => w != null).OrderBy(w => w.Name, System.StringComparer.OrdinalIgnoreCase))
			{
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"name\":\"").Append(HttpServerSystem.JsonEscPublic(w.Name)).Append("\",\"file\":\"")
				  .Append(HttpServerSystem.JsonEscPublic(Path.GetFileNameWithoutExtension(w.Path))).Append("\",\"size\":\"")
				  .Append(w.WorldSizeX).Append('x').Append(w.WorldSizeY).Append("\",\"current\":")
				  .Append(w.Path == Main.ActiveWorldFileData?.Path ? "true" : "false").Append('}');
			}
			return sb.Append("]}").ToString();
		}

		public static string StatusJson() =>
			"{\"outcome\":\"" + Outcome + "\",\"running\":" + (IsRunning ? "true" : "false")
			+ ",\"current\":\"" + HttpServerSystem.JsonEscPublic(CurrentName) + "\",\"from\":\"" + HttpServerSystem.JsonEscPublic(LastFrom)
			+ "\",\"to\":\"" + HttpServerSystem.JsonEscPublic(LastTo) + "\",\"target\":\"" + HttpServerSystem.JsonEscPublic(Target)
			+ "\",\"waiting_on\":\"" + HttpServerSystem.JsonEscPublic(_why) + "\",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason) + "\"}";
	}
}
