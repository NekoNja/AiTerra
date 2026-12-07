using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【队友的炸弹不炸 AI】(12-01 直播鱼 23:传奇档两次 459/260 伤害都是主播放的雷管,炸到了鱼)。
	// 原版(tML-1.4.4.9 Projectile.Damage 核对):只有 for the worthy(传奇档 = getGoodWorld)里,联机客户端看到别的玩家的友方爆炸弹幕
	// (aiStyle 16 或 ProjectileID.Sets.Explosive,炸弹/雷管/手雷/火箭……)时会对本机玩家调 BombsHurtPlayers → Player.Hurt(pvp:true,dodgeable),
	// 不看队伍、不看 PvP 开没开。Hurt 里 info.Dodgeable 时先问 PlayerLoader.FreeDodge(只在本机玩家上调),这里拦掉。
	// 主会话定的默认:只给 AI 角色免伤(本机是 AI 客户端,AgentNetwork.CanAutomate),真人(主播 Nek)照旧会被炸 —— 原版手感不动。
	// 自己的炸弹炸自己照旧(Owner == 自己);陷阱炸药桶(108/1002)原版把来源玩家写成 -1,不算队友,照旧
	public sealed class TeamBombGuard : ModPlayer
	{
		public static bool Enabled = true;
		public static int Blocked, Passed;
		public static string Last = "";

		public override bool FreeDodge(Player.HurtInfo info)
		{
			if (Player.whoAmI != Main.myPlayer) return false;
			var src = info.DamageSource;
			if (src == null) return false;
			int owner = src.SourcePlayerIndex, ptype = src.SourceProjectileType;
			if (owner < 0 || owner >= Main.maxPlayers || owner == Player.whoAmI || ptype <= 0 || ptype >= ProjectileLoader.ProjectileCount) return false;
			var mate = Main.player[owner];
			if (mate == null || !mate.active) return false;
			if (!IsExplosive(ptype)) return false;
			string pname = Lang.GetProjectileName(ptype).Value;
			if (!Enabled || !AgentNetwork.CanAutomate)
			{
				Passed++;
				Last = $"{System.DateTime.Now:HH:mm:ss} 没挡 {mate.name} 的 {pname}({ptype}) {info.Damage} 伤害({(!AgentNetwork.CanAutomate ? "真人客户端照原版" : "开关关着")})";
				DiagLog.Write($"[team-bomb] {Last}");
				return false;
			}
			Blocked++;
			Last = $"{System.DateTime.Now:HH:mm:ss} 挡掉 {mate.name} 的 {pname}({ptype}) {info.Damage} 伤害";
			DiagLog.Write($"[team-bomb] {Last}");
			return true;
		}

		public static bool IsExplosive(int ptype)
		{
			if (ProjectileID.Sets.Explosive[ptype]) return true;
			var sample = ContentSamples.ProjectilesByType.TryGetValue(ptype, out var pr) ? pr : null;
			return sample != null && sample.aiStyle == ProjAIStyleID.Explosive;
		}

		// /team_bomb:{} 看状态;{"on":false|true} 开关(不存档);
		// 测试 {"debug":"throw","to":"mate"|[x,y],"type":29}:在队友(或某格)身上放一颗本机的爆炸弹幕(默认雷管 29),按原版引信炸(雷管 5 秒,人别走开)
		public static bool Handles(string path) => path == "/team_bomb";

		public static (int Status, string Body) Dispatch(string path, string payload)
		{
			var hb = (payload ?? "").Replace(" ", "");
			string dbg = "", to = "mate"; int type = ProjectileID.Dynamite, tx = -1, ty = -1;
			try
			{
				using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				var o = doc.RootElement;
				if (o.TryGetProperty("debug", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.String) dbg = d.GetString();
				if (o.TryGetProperty("type", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Number) type = t.GetInt32();
				if (o.TryGetProperty("to", out var te))
				{
					if (te.ValueKind == System.Text.Json.JsonValueKind.Array && te.GetArrayLength() >= 2) { to = "cell"; tx = te[0].GetInt32(); ty = te[1].GetInt32(); }
					else if (te.ValueKind == System.Text.Json.JsonValueKind.String) to = te.GetString();
				}
			}
			catch { return (400, "{\"ok\":false,\"error\":\"bad_json\"}"); }
			string thrown = "";
			(int, string) Work()
			{
				if (hb.Contains("\"on\":false")) Enabled = false;
				if (hb.Contains("\"on\":true")) Enabled = true;
				// {"debug":"incoming"}:在自己身上放一颗"队友的"爆炸弹幕(owner = 队友,只在本机,不发同步包),马上炸 —— 走的是原版
				// Projectile.Damage → BombsHurtPlayers(本机玩家) → Player.Hurt → FreeDodge 同一条路。跨客户端真扔(throw)时,扔的那边先炸完
				// 发销毁包,常比这边的引信先到,这边那份就不炸了(实测真扔 4 次只炸到 1 次),测拦截用这个
				if (dbg == "incoming")
				{
					var me2 = Main.LocalPlayer;
					int mateIdx = -1;
					for (int i = 0; i < Main.maxPlayers; i++) if (i != Main.myPlayer && Main.player[i].active) { mateIdx = i; break; }
					if (mateIdx < 0) return (409, "{\"ok\":false,\"error\":\"no_mate\"}");
					int hp0 = me2.statLife;
					int idx2 = Projectile.NewProjectile(me2.GetSource_FromThis(), me2.Center, Microsoft.Xna.Framework.Vector2.Zero, type, 300, 0f, mateIdx);
					// 引信到点:原版 Update 里 timeLeft 减到 0 → Kill() → (FTW)TryGettingHitByOtherPlayersExplosives → PrepareBombToBlow + Damage() → BombsHurtPlayers。
					// 这里直接走到 Kill(),同一帧就能看到扣没扣血
					int b0 = Blocked;
					string pre = $"immune={me2.immune}/{me2.immuneTime} shimmering={me2.shimmering} god={me2.creativeGodMode}";
					if (idx2 >= 0 && idx2 < Main.maxProjectiles)
					{
						var pj = Main.projectile[idx2];
						pre += $" proj active={pj.active} owner={pj.owner} friendly={pj.friendly} size={pj.width}x{pj.height}";
						// {"direct":true}:不等原版 Kill,直接按 BombsHurtPlayers 的参数调 Player.Hurt(来源 = 队友的这颗弹幕),只测 FreeDodge 这一层
						if (hb.Contains("\"direct\":true"))
						{
							double got = me2.Hurt(Terraria.DataStructures.PlayerDeathReason.ByProjectile(mateIdx, idx2), 60, 1, pvp: true, dodgeable: pj.IsDamageDodgable());
							pre += $" direct_hurt={got}";
							pj.active = false;
						}
						else { pj.timeLeft = 0; pj.Kill(); }
						pre += $" after_kill size={pj.width}x{pj.height} dmg={pj.damage} hit_me={pj.Hitbox.Intersects(me2.Hitbox)}";
					}
					thrown = $",\"diag\":\"{HttpServerSystem.JsonEscPublic(pre)}\"";
					thrown += $",\"incoming\":{{\"proj\":{idx2},\"type\":{type},\"owner\":{mateIdx},\"owner_name\":\"{HttpServerSystem.JsonEscPublic(Main.player[mateIdx].name)}\",\"hp_before\":{hp0},\"hp_after\":{me2.statLife},\"blocked_now\":{(Blocked > b0 ? "true" : "false")},\"good_world\":{(Main.getGoodWorld ? "true" : "false")}}}";
				}
				if (dbg == "throw")
				{
					var me = Main.LocalPlayer;
					Microsoft.Xna.Framework.Vector2 at;
					if (to == "cell") at = new Microsoft.Xna.Framework.Vector2(tx * 16f + 8f, ty * 16f + 8f);
					else
					{
						Player mate = null;
						for (int i = 0; i < Main.maxPlayers; i++) if (i != Main.myPlayer && Main.player[i].active && !Main.player[i].dead) { mate = Main.player[i]; break; }
						if (mate == null) return (409, "{\"ok\":false,\"error\":\"no_mate\"}");
						at = mate.Center;
					}
					int idx = Projectile.NewProjectile(me.GetSource_FromThis(), at, Microsoft.Xna.Framework.Vector2.Zero, type, 300, 0f, Main.myPlayer);
					if (idx >= 0 && idx < Main.maxProjectiles)
					{
						// 引信用原版的(雷管 5 秒):联机同步包不带 timeLeft,改短了别的客户端那份还按原版倒计时,本机先炸先发销毁包,对方那份就不炸了
						if (Main.netMode == NetmodeID.MultiplayerClient) NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, idx);
					}
					thrown = $",\"thrown\":{{\"proj\":{idx},\"type\":{type},\"at\":[{(int)(at.X / 16f)},{(int)(at.Y / 16f)}],\"good_world\":{(Main.getGoodWorld ? "true" : "false")}}}";
				}
				return (200, "{\"ok\":true,\"enabled\":" + (Enabled ? "true" : "false") + ",\"ai_client\":" + (AgentNetwork.CanAutomate ? "true" : "false")
					+ ",\"applies\":" + (Enabled && AgentNetwork.CanAutomate ? "true" : "false") + ",\"blocked\":" + Blocked + ",\"passed\":" + Passed + ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"" + thrown
					+ ",\"note\":\"" + HttpServerSystem.JsonEscPublic("只有传奇/for the worthy 档原版才会被队友炸弹炸到;只给 AI 客户端免伤,真人照旧") + "\"}");
			}
			return HttpServerSystem.OnMain(Work, out var r, timeoutMs: 2500) ? r : (503, "{\"ok\":false,\"error\":\"game_busy\"}");
		}
	}
}
