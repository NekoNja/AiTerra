using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【引世纪之花到场地】(11-09 主播:"我希望能有一个挖掉远处的世纪之花,然后跑回来的过程")。
	// 场地里的球茎建场地时特意留着不挖(Arena.SummonTile);这里去场地外离站位最近的一颗(或者给定那颗),
	// 敲碎召出世纪之花,再一路跑回场地中层站位、开场地框:
	//   Go    Harvest.StartTile 走过去用镐敲那一格(原版任何镐都敲得碎)。球茎没了 / 世纪之花出来了 → Back
	//   Back  开场地框(同 /arena_go 的 Dodge.SetSite),寻路回中层站位。跑的时候 Rushing:FightBreak 不停下打
	//         (Combat 照样边走边开火,同撒旦军队赶回防),寻路断了重发,最多 MaxBackTries 次
	//   Done  到了站位(或者世纪之花已经没了)。之后归战斗 + 场地框
	// arenaBulb(11-09 主播"用场地里那颗"):敲场地里留着的那颗,世纪之花就在场地里出来,不用跑。
	// 远处那颗实测跑不回来:回去要往上挖/搭 200 多行,慢动作时被贴身咬,33 秒死在半路(docs/ARENA.md)
	// 【回城回去】(11-09 主播定"床 + 魔镜"):出生点设在场地旁边(床在围好的房间里,/set_spawn),世纪之花一出来就 Recall
	// (魔镜/回忆药水,传走了才算),再从床边走到站位。世纪之花离人 4800px(300 格)以内每帧续命、穿墙追过来(原版 IL 核过),
	// 所以这时只挑离出生点 RecallMaxCells 格以内的球茎。回城没成就退回跑回去
	// 原版:球茎碎时最近的玩家在 50 格内才召唤(WorldGen.CheckJunglePlant,人就站在旁边敲);
	// 世纪之花离开地下丛林会狂暴,所以场地要在地下丛林里,跑回去的路也尽量别出丛林
	public static class PlanteraLure
	{
		enum Ph { Idle, Go, Wait, Recall, Back, Done }

		const int MaxGoTries = 3, MaxBackTries = 5;
		const int SpawnWaitTicks = 60;      // 球茎碎了等世纪之花出来
		const int SearchCols = 450, SearchRows = 300;
		const int ArriveCols = 3, ArriveRows = 2;
		// 出生点离站位这么近才算"在场地旁边";回城时球茎离出生点最多这么远(世纪之花 300 格外约 12 秒消失)
		const int SpawnNearCells = 150, RecallMaxCells = 280;

		static Ph _ph = Ph.Idle;
		static Blueprint _site;
		static (int x, int y) _bulb;
		static int _goTries, _backTries, _wait, _deaths;
		static bool _downedBefore, _recall;
		// 【边跑边等它追近再回城】(主播 11-10:"挖掉 500 格以外世纪之花,人物先往平台走,当花进入 40 格以内,再用魔镜传送回去")。
		// 世纪之花出来后先像"跑回去"那样往场地走;它追到离人 _chaseCells 格以内、而且它离出生点(床)在 RecallMaxCells 格以内,才回城。
		// 后一条是我加的保险:回城后它离人的距离就是它离床的距离,300 格外原版约 12 秒让它消失
		static bool _chaseRecall, _chaseRecalled;
		static int _chaseCells = 40;
		// 【挨了世纪之花一下再回城】(主播 11-10 开播前:"人物传送太早了,我希望能改成受到攻击后传送")。
		// 往场地跑时被世纪之花本体/钩子/触手、或它的种子/毒种子/刺球打到,下一帧回城;离人多远不再管
		static bool _plantHit, _farHitNoted;
		// 回城时它离床最多这么远(300 格续命范围 + 约 12 秒能追的余量,11-10 实测 390 追上、455 没追上)
		const int ChaseBedCells = 330;
		static string _plantHitFrom = "";

		public static void OnHurt(Terraria.DataStructures.PlayerDeathReason s)
		{
			if (!_chaseRecall || _chaseRecalled || _ph is not (Ph.Wait or Ph.Back)) return;
			bool fromPlant = s.SourceNPCIndex >= 0 && s.SourceNPCIndex < Main.maxNPCs && Main.npc[s.SourceNPCIndex] is { active: true } n
				&& n.type is NPCID.Plantera or NPCID.PlanterasHook or NPCID.PlanterasTentacle;
			fromPlant |= s.SourceProjectileType is ProjectileID.SeedPlantera or ProjectileID.PoisonSeedPlantera or ProjectileID.ThornBall;
			if (!fromPlant) return;
			_plantHit = true;
			_plantHitFrom = s.SourceNPCIndex >= 0 && s.SourceNPCIndex < Main.maxNPCs ? Main.npc[s.SourceNPCIndex].TypeName : Lang.GetProjectileName(s.SourceProjectileType).Value;
		}
		static uint _deadline, _startTick, _summonTick;
		static readonly List<string> _log = new();

		public static string Outcome = "idle";
		public static string Reason = "";
		// 【Recall 也算在跑】以前漏了它:回城一开始 Tick 就不再推进,回城完了一直停在 Recall,人待在床边不去站位
		// (11-09"回城后没去站位"、11-10 晚实测都是这个,不是 Tick 排的位置)
		public static bool IsRunning => _ph is Ph.Go or Ph.Wait or Ph.Recall or Ph.Back;
		// 正往场地跑:FightBreak 看到就不停下打
		public static bool Rushing => _ph == Ph.Back && RecedingNav.Active;

		// 出生点在场地旁边(离站位 SpawnNearCells 格内)
		// 按直线距离(11-10 大战斗平台1 床盖在底层最左边,横 95 + 竖 21 = 116 被"横竖相加"判成太远,直线只有 97)
		static bool SpawnNearSite(Player p, Blueprint s) =>
			p.SpawnX >= 0 && Sq(p.SpawnX - s.StandX) + Sq(p.SpawnY - s.StandY) <= Sq(SpawnNearCells);

		static bool PlanteraAlive() => NPC.AnyNPCs(NPCID.Plantera);

		static void Note(string s)
		{
			_log.Add(s);
			if (_log.Count > 30) _log.RemoveAt(0);
			DiagLog.Write("[plantera-lure] " + s);
		}

		// siteName 空 = 离人最近的大战斗平台/战斗平台;bulb 空 = 场地外离站位最近的一颗;arenaBulb = 场地里的那颗
		public static bool Start(string siteName, (int x, int y)? bulb, int seconds, out string why, bool arenaBulb = false, bool? recall = null, int chaseCells = 0)
		{
			_chaseRecall = chaseCells > 0 && !arenaBulb;
			_chaseRecalled = false;
			_plantHit = _farHitNoted = false;
			if (_chaseRecall) { _chaseCells = chaseCells; recall = false; }
			var p = Main.LocalPlayer;
			why = p == null || !p.active || p.dead ? "no_player" : "";
			if (why.Length > 0) return false;
			if (IsRunning) Finish("stopped", "重新开始");
			if (PlanteraAlive()) { why = "plantera_alive: 世纪之花已经在了,直接 /arena_go 回场地打"; return false; }
			if (Arena.IsRunning) { why = "building: 场地还在建(/arena_build_stop 先停)"; return false; }

			var site = siteName != null ? Arena.ByName(siteName)
				: Arena.Sites().Where(Arena.IsArena)
					.OrderBy(b => System.Math.Abs(b.StandX - Predicates.PillarCol(p)) + System.Math.Abs(b.StandY - ActExecutor.OriginCy(p))).FirstOrDefault();
			// 【报错带上现有的场地名】(11-20 联机第六天 bug 23:site=刷怪场3 回 no_site。刷怪场本来就认,
			// 是前面"加宽时删了旧蓝图 刷怪场1"让编号往前挪了:刷怪场3→刷怪场2,名字对不上)。名字里的数字不对时按种类+离人最近给个建议
			if (site == null && siteName != null)
			{
				var all = Arena.Sites();
				string names = string.Join("、", all.Select(Arena.Name));
				string kindWord = new string(siteName.TakeWhile(ch => !char.IsDigit(ch)).ToArray());
				var same = all.Where(b => Arena.Name(b).StartsWith(kindWord) && kindWord.Length > 0)
					.OrderBy(b => System.Math.Abs(b.StandX - Predicates.PillarCol(p)) + System.Math.Abs(b.StandY - ActExecutor.OriginCy(p))).FirstOrDefault();
				why = $"no_site: 没有叫 {siteName} 的场地。现有:{(names.Length > 0 ? names : "无")}"
					+ (same != null ? $";同种里离你最近的是 {Arena.Name(same)}(删过旧记录后编号会往前挪)" : "");
				return false;
			}
			if (site == null) { why = "no_site: 还没有战斗平台/大战斗平台(刷怪场要写 site 名字)"; return false; }

			// 回城:没指定就看出生点在不在场地旁边;场地里那颗不用回城
			bool useRecall = !arenaBulb && (recall ?? SpawnNearSite(p, site));
			if ((useRecall || _chaseRecall) && !SpawnNearSite(p, site)) { why = $"spawn_far: 出生点({p.SpawnX},{p.SpawnY})不在 {Arena.Name(site)} 旁边,先在场地旁边的床边 /set_spawn"; return false; }
			// 边跑边等:远处的球茎也行(不按离出生点筛),搜得更远
			var b = bulb ?? NearestBulb(site, arenaBulb, useRecall ? (p.SpawnX, p.SpawnY) : null, _chaseRecall ? 900 : SearchCols);
			if (b == null) { why = arenaBulb ? $"no_bulb: {Arena.Name(site)} 场地里没有世纪之花球茎" : useRecall ? $"no_bulb: 离出生点 {RecallMaxCells} 格内场地外没有世纪之花球茎" : $"no_bulb: {Arena.Name(site)} 周围 {SearchCols} 格内场地外没有世纪之花球茎"; return false; }
			if (!IsBulb(b.Value.x, b.Value.y)) { why = $"not_bulb: ({b.Value.x},{b.Value.y}) 不是世纪之花球茎"; return false; }

			_site = site;
			_recall = useRecall;
			_bulb = Origin(b.Value.x, b.Value.y);
			_goTries = _backTries = _wait = 0;
			// 死没死按原版死亡计数认:死的那段这里不跑(死人不 tick),复活后 p.dead 已经是 false(11-09 实测死了照样再发寻路、报 done)
			_deaths = p.numberOfDeathsPVE + p.numberOfDeathsPVP;
			_downedBefore = NPC.downedPlantBoss;
			_log.Clear();
			_startTick = Main.GameUpdateCount;
			_summonTick = 0;
			_deadline = Main.GameUpdateCount + (uint)(System.Math.Clamp(seconds <= 0 ? 600 : seconds, 60, 1800) * 60);
			Outcome = "running";
			Reason = "";
			int dist = (int)System.Math.Sqrt(Sq(_bulb.x - site.StandX) + Sq(_bulb.y - site.StandY));
			Note($"开始:场地 {Arena.Name(site)} 站位({site.StandX},{site.StandY}){(site.Finished ? "" : "(还没建完)")},球茎({_bulb.x},{_bulb.y}) 离站位 {dist} 格"
				+ (_recall ? $",出来就回城(出生点({p.SpawnX},{p.SpawnY}))"
					: _chaseRecall ? $",出来先往场地跑,挨了世纪之花一下就回城(出生点({p.SpawnX},{p.SpawnY}))"
					: ",出来就跑回去"));
			BeginGo(p);
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			if (_ph == Ph.Go && Harvest.IsRunning) Harvest.Stop("引世纪之花结束");
			if (_ph == Ph.Recall && global::AiTerra.Recall.IsRunning) global::AiTerra.Recall.Stop("引世纪之花结束");
			if (_ph == Ph.Back && RecedingNav.Active && outcome != "done") RecedingNav.Stop();
			Outcome = outcome;
			Reason = reason;
			_ph = Ph.Done;
			Note($"结束 {outcome} {reason}");
		}

		static void BeginGo(Player p)
		{
			_goTries++;
			// force:场地里那颗被蓝图保护着(Blueprints.Protects),Harvest 默认不挖
			if (!Harvest.StartTile(_bulb.x, _bulb.y, out string why, force: true, noGather: true))
			{
				Finish("failed", $"去敲球茎发不出去:{why}");
				return;
			}
			_ph = Ph.Go;
			Note($"去敲球茎({_bulb.x},{_bulb.y}) 第{_goTries}趟");
		}

		static void BeginBack(Player p)
		{
			var s = _site;
			// 同 /arena_go:开场地框(框里加分、框外不扣),寻路回中层站位
			Dodge.SetSite(Arena.Name(s), s.StandX, s.StandY, s.Bottom, Arena.TopLayerRow(s), s.Left, s.Right, s.Top, Arena.GapOf(s));
			// 下水也走(主播 11-10:"回来的寻路没有 nowater、还在尝试避水"):丛林地下水多,绕水慢得被追上咬死;能挖照旧
			RecedingNav.Start(s.StandX, s.StandY, RecedingNav.Mode.Stand, ignoreWater: true);
			_backTries++;
			_ph = Ph.Back;
			Note($"往场地跑 第{_backTries}趟:人({Predicates.PillarCol(p)},{ActExecutor.OriginCy(p)}) → 站位({s.StandX},{s.StandY}),场地框开了");
		}

		public static void Tick(Player p)
		{
			if (!IsRunning || p == null || !p.active) return;
			// 回城那一段人会一帧挪几百格,死亡判断照旧(死了计数会变)
			if (p.dead || p.numberOfDeathsPVE + p.numberOfDeathsPVP != _deaths)
			{ Finish("failed", _summonTick > 0 ? (_ph == Ph.Back ? "跑回去的路上死了" : "死了") : "去敲球茎的路上死了"); return; }
			if (Main.GameUpdateCount >= _deadline) { Finish("time_up", $"超时,停在{_ph}"); return; }

			switch (_ph)
			{
				case Ph.Go:
				{
					bool gone = !IsBulb(_bulb.x, _bulb.y);
					if (gone || PlanteraAlive())
					{
						if (Harvest.IsRunning) Harvest.Stop("球茎碎了");
						_summonTick = Main.GameUpdateCount;
						Note($"球茎碎了,用了{(Main.GameUpdateCount - _startTick) / 60}秒;等世纪之花出来");
						_ph = Ph.Wait; _wait = 0;
						return;
					}
					if (Harvest.IsRunning) return;
					if (_goTries >= MaxGoTries) { Finish("failed", $"敲不到球茎:{Harvest.Outcome} {Harvest.Reason}"); return; }
					Note($"这趟没敲到({Harvest.Outcome} {Harvest.Reason}),再去");
					BeginGo(p);
					return;
				}
				case Ph.Wait:
					if (PlanteraAlive())
					{
						Note("世纪之花出来了");
						if (_recall)
						{
							if (global::AiTerra.Recall.Start(3, out string rwhy)) { _ph = Ph.Recall; Note("回城"); return; }
							Note($"回城发不出去({rwhy}),跑回去");
						}
						BeginBack(p);
						return;
					}
					if (++_wait > SpawnWaitTicks) { Finish("failed", "球茎碎了但世纪之花没出来(原版要人在 50 格内、而且三王都打过)"); return; }
					return;
				case Ph.Recall:
					if (global::AiTerra.Recall.IsRunning) return;
					if (global::AiTerra.Recall.Outcome == "done") Note($"回城了,用了{(Main.GameUpdateCount - _summonTick) / 60}秒,人({Predicates.PillarCol(p)},{ActExecutor.OriginCy(p)});走到站位");
					else Note($"回城没成({(global::AiTerra.Recall.Outcome)} {(global::AiTerra.Recall.Reason)}),跑回去");
					BeginBack(p);
					return;
				case Ph.Back:
				{
					var s = _site;
					int pc = Predicates.PillarCol(p), cy = ActExecutor.OriginCy(p);
					if (!PlanteraAlive()) { Finish(NPC.downedPlantBoss && !_downedBefore ? "done" : "failed", NPC.downedPlantBoss && !_downedBefore ? "还没跑回去世纪之花就被打死了" : "世纪之花跑了(没打死)"); return; }
					if (_chaseRecall && !_chaseRecalled && PlanteraNear(p) is { } plant)
					{
						float toMe = Microsoft.Xna.Framework.Vector2.Distance(plant.Center, p.Center) / 16f;
						float toBed = Microsoft.Xna.Framework.Vector2.Distance(plant.Center, new Microsoft.Xna.Framework.Vector2(p.SpawnX * 16f + 8f, p.SpawnY * 16f)) / 16f;
						if (Main.GameUpdateCount % 60 == 0) Note($"往场地跑:世纪之花离人 {toMe:0} 格、离床 {toBed:0} 格");
						// 挨了世纪之花一下才回城(主播开播前改的;之前是追到 40 格内就回,嫌太早)。
						// 原版它离人 300 格外约 12 秒才消失,穿墙追得快,回城后追得上(11-10 离床 390、455 格回城都追过来了)
						// 还要它离床够近:原版它离人 300 格内每帧续命,外面约 12 秒消失。11-10 离床 390 格回城追过来了,455 格回城 11 秒后消失、场地里没 boss。
						// 挨了打但还太远就接着往场地跑;血掉到一半以下不管多远都回城保命(以前离床 281 格不回城被咬死)
						bool nearBed = toBed <= ChaseBedCells, lowHp = p.statLife < p.statLifeMax2 / 2;
						if (_plantHit && !nearBed && !lowHp && !_farHitNoted) { _farHitNoted = true; Note($"挨了{_plantHitFrom}一下,但它离床 {toBed:0} 格(>{ChaseBedCells}),回城它会消失,接着往场地跑"); }
						if (_plantHit && (nearBed || lowHp))
						{
							_chaseRecalled = true;
							if (RecedingNav.Active) RecedingNav.Stop();
							if (global::AiTerra.Recall.Start(3, out string rwhy)) { _ph = Ph.Recall; Note($"挨了{_plantHitFrom}一下(它离人 {toMe:0} 格、离床 {toBed:0} 格{(nearBed ? "" : $",血{p.statLife}不到一半,保命")}),回城"); return; }
							Note($"回城发不出去({rwhy}),接着跑");
						}
					}
					if (System.Math.Abs(pc - s.StandX) <= ArriveCols && System.Math.Abs(cy - s.StandY) <= ArriveRows && p.velocity.Y == 0f)
					{
						if (RecedingNav.Active) RecedingNav.Stop();
						Finish("done", $"回到场地了,跑了{(Main.GameUpdateCount - _summonTick) / 60}秒;交给战斗和场地框");
						return;
					}
					if (RecedingNav.Active) return;
					if (_backTries >= MaxBackTries) { Finish("failed", $"跑不回场地:{RecedingNav.LastStop},人在({pc},{cy})"); return; }
					Note($"寻路停了({RecedingNav.LastStop}),人在({pc},{cy}),再跑");
					BeginBack(p);
					return;
				}
			}
		}

		// ── 找球茎 ──

		static bool IsBulb(int x, int y) => Predicates.InBounds(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == TileID.PlanteraBulb;

		// 2×2 的左上角
		static (int x, int y) Origin(int x, int y)
		{
			var t = Main.tile[x, y];
			return (x - (t.TileFrameX / 18) % 2, y - (t.TileFrameY / 18) % 2);
		}

		static int Sq(int v) => v * v;

		// 场地外(不挨着场地)离站位最近的一颗;inside = 只要场地里的
		// from:回城时按离出生点的距离筛(RecallMaxCells 格内)
		static NPC PlanteraNear(Player p)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == NPCID.Plantera) return Main.npc[i];
			return null;
		}

		static (int x, int y)? NearestBulb(Blueprint site, bool inside = false, (int x, int y)? from = null, int searchCols = SearchCols)
		{
			(int x, int y)? best = null;
			long bestD = long.MaxValue;
			int x0 = System.Math.Max(1, site.StandX - searchCols), x1 = System.Math.Min(Main.maxTilesX - 2, site.StandX + searchCols);
			int y0 = System.Math.Max(1, site.StandY - SearchRows), y1 = System.Math.Min(Main.maxTilesY - 2, site.StandY + SearchRows);
			for (int x = x0; x <= x1; x++)
				for (int y = y0; y <= y1; y++)
				{
					var t = Main.tile[x, y];
					if (!t.HasTile || t.TileType != TileID.PlanteraBulb || t.TileFrameX % 36 != 0 || t.TileFrameY % 36 != 0) continue;
					bool inSite = x >= site.Left - 2 && x <= site.Right + 2 && y >= site.Top - 2 && y <= site.Bottom + 2;
					if (inSite != inside) continue;
					if (from is (int fx, int fy) && Sq(x - fx) + Sq(y - fy) > Sq(RecallMaxCells)) continue;
					long d = Sq(x - site.StandX) + Sq(y - site.StandY);
					if (d < bestD) { bestD = d; best = (x, y); }
				}
			return best;
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			int boss = -1, life = 0, lifeMax = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == NPCID.Plantera) { boss = i; life = Main.npc[i].life; lifeMax = Main.npc[i].lifeMax; break; }
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"running\":").Append(IsRunning ? "true" : "false")
			  .Append(",\"phase\":\"").Append(_ph).Append('"')
			  .Append(",\"site\":\"").Append(HttpServerSystem.JsonEscPublic(_site != null ? Arena.Name(_site) : "")).Append('"')
			  .Append(",\"recall\":").Append(_recall ? "true" : "false")
			  .Append(",\"chase_cells\":").Append(_chaseRecall ? _chaseCells : 0)
			  .Append(",\"chase_recalled\":").Append(_chaseRecalled ? "true" : "false")
			  .Append(",\"bulb\":[").Append(_bulb.x).Append(',').Append(_bulb.y).Append(']')
			  .Append(",\"plantera\":").Append(boss >= 0 ? $"{{\"life\":{life},\"life_max\":{lifeMax}}}" : "null");
			if (p != null && p.active)
				sb.Append(",\"me\":[").Append(Predicates.PillarCol(p)).Append(',').Append(ActExecutor.OriginCy(p)).Append(']')
				  .Append(",\"hp\":").Append(p.statLife);
			sb.Append(",\"reason\":\"").Append(HttpServerSystem.JsonEscPublic(Reason)).Append('"')
			  .Append(",\"log\":[").Append(string.Join(",", _log.Select(s => "\"" + HttpServerSystem.JsonEscPublic(s) + "\""))).Append("]}");
			return sb.ToString();
		}
	}
}
