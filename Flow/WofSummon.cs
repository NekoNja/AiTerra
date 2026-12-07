using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 丢向导巫毒娃娃召肉山,一条龙。
	//
	// 1104 手搓了四五次才丢进去:娃娃落在平台上;走位一动人又把它捡回来(丢出去的东西 600 帧后谁都能捡);
	// 缺口只有 2 格宽,娃娃飞过去落在对面桥面上。最后是挖开 7 格宽(2594~2600 第1643行)、
	// 关掉战斗、站在缺口边朝它丢,才进了岩浆。这里把那套做法固定下来:
	//   1 查条件:人在地狱、没有肉山、向导活着、身上有娃娃、面前有一段通到岩浆的缺口
	//   2 关战斗和走位,站稳
	//   3 朝缺口丢一个娃娃,盯着它:烧掉了就等肉山;落在地上就报位置
	//   4 肉山出来了还原战斗开关,要的话直接开打肉山模式
	// 缺口不自己挖:挖哪几格要看桥的样子,报清楚差什么交给调用方(/mine_tile)
	public static class WofSummon
	{
		enum Ph { Idle, Approach, Settle, Watch, WaitWof, Done }
		static bool _onArena;
		static int _walkFrames;
		static int _arenaEnd, _arenaWest, _arenaRow = -1, _walkCap = 600;
		// 12-04 #49:召完克在 (2136,1669),平台 2140~4253、第 1660 行 —— 人在西头外 4 格、平台下面 9 行,肉山出来了人还在下面。
		// 走到缺口边时跑着(冲刺速度 6px/帧),"停稳再开始"那段不按键只靠摩擦要滑五六格,从平台头滑下去落在下面的地上,站稳后照样丢了娃娃。
		// 现在:离缺口 CreepCells 格内慢慢蹭(横速超过 CreepVx 就不按);停稳时往缺口那边还滑就反着按刹车;
		// 丢娃娃前、走的路上发现人不在平台那一行上(站稳的),先寻路回平台头里面 BackIn 格,再重新走到缺口边(最多 BackMax 次)
		const int CreepCells = 6, BackIn = 3, BackMax = 2;
		const float CreepVx = 1.5f;
		static int _backTries;
		static bool _backNav;
		public const int StationBack = 8;   // 平台上等召唤的位置离尽头这么多格
		static Ph _ph = Ph.Idle;
		static int _dir, _frames, _doll = -1, _dollsBefore;
		static bool _fight, _combatWas, _dodgeWas;

		public static string Outcome = "idle";   // idle running done failed stopped
		public static string Reason = "";
		public static bool IsRunning => _ph is not (Ph.Idle or Ph.Done);

		const int MaxLead = 1;       // 缺口最多离身前这么多列,再远娃娃先落在中间的地上
		const int MinGap = 6;        // 缺口至少这么宽。娃娃丢出去能飞 4~5 格
		const int LavaScan = 40;     // 缺口下面这么多行内要见到岩浆
		const int SettleMax = 60;
		const int WatchMax = 240;
		const int WofWait = 300;

		public static string GuideMissingHint() =>
			"向导不在(死了还没复活)。他要有一间合法的空房,而且人得离开那片屏幕他才会刷出来";

		// 往 dir 方向的缺口:离身前几列开始、多宽、下面岩浆在哪行。不合格就把差什么写进 why
		static bool GapToLava(Player p, int dir, out int start, out int width, out string why)
		{
			why = ""; width = 0;
			var (bl, br) = Predicates.BodyCols(p);
			int front = dir > 0 ? br + 1 : bl - 1;
			int floor = ActExecutor.OriginCy(p) + 1;
			start = int.MinValue;
			for (int k = 0; k <= MaxLead; k++)
				if (!Predicates.IsGround(front + dir * k, floor)) { start = front + dir * k; break; }
			if (start == int.MinValue) { why = $"身前({front}列起)是地面,没有缺口"; return false; }
			while (width < 30 && !Predicates.IsGround(start + dir * width, floor)) width++;
			if (width < MinGap)
			{
				int a = System.Math.Min(start, start + dir * (width - 1)), b = System.Math.Max(start, start + dir * (width - 1));
				why = $"缺口只有{width}格宽(列{a}~{b},第{floor}行),至少要{MinGap}格";
				return false;
			}
			// 缺口前 MinGap 列底下都得直通岩浆,中间不能有平台/地接住娃娃
			for (int k = 0; k < MinGap; k++)
			{
				int c = start + dir * k;
				int y = floor;
				for (; y <= floor + LavaScan; y++)
				{
					if (Predicates.IsLava(c, y)) break;
					if (Predicates.IsGround(c, y)) { why = $"缺口下面({c},{y})有东西接着,到不了岩浆"; return false; }
				}
				if (y > floor + LavaScan) { why = $"缺口列{c}往下{LavaScan}行都没有岩浆"; return false; }
			}
			return true;
		}

		// 身前那一列(和再前一列)、身子三行里有不是平台的实心格:返回最上面那格。站在空中时不算
		const int DebrisDigMax = 60 * 20;
		static int _digFrames;
		static bool DeckBlocked(Player p, int dir, out int x, out int y)
		{
			x = y = -1;
			if (p.velocity.Y != 0f) return false;
			var (bl, br) = Predicates.BodyCols(p);
			int feet = ActExecutor.OriginCy(p);
			for (int k = 1; k <= 2; k++)
			{
				int c = dir > 0 ? br + k : bl - k;
				for (int r = feet - 2; r <= feet; r++)
					if (Predicates.IsWall(c, r)) { x = c; y = r; return true; }
			}
			return false;
		}

		// 12-04 #49:人不在平台上:脚掉到平台那一行或更低(掉下去了)、高出 8 行以上、或者身子出了两头。
		// 平台上踩着一两格碎块(脚高一两行)不算 —— 那归 DeckBlocked 挖/跳
		static bool OffDeck(Player p)
		{
			if (_arenaRow <= 0) return false;
			int cy = ActExecutor.OriginCy(p);
			if (cy >= _arenaRow || cy < _arenaRow - 8) return true;
			var (bl, br) = Predicates.BodyCols(p);
			return br < _arenaWest - 1 || bl > _arenaEnd + 1;
		}

		// 寻路回平台头里面 BackIn 格,回到 Approach 重新走到缺口边。次数用完就失败(不在平台外丢娃娃)
		static void BackToDeck(Player p, string why)
		{
			int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
			if (_backTries >= BackMax) { Finish("failed", $"{why}:人在({cx},{cy}),平台第{_arenaRow}行 {_arenaWest}~{_arenaEnd},回了{BackMax}次还是不在平台上,没丢娃娃。先 /wof_arena {{\"go\":true}} 回平台再召"); return; }
			_backTries++;
			int end = _dir > 0 ? _arenaEnd : _arenaWest;
			int tx = System.Math.Clamp(end - _dir * BackIn, _arenaWest + 1, _arenaEnd - 1);
			// 在 Settle 里关掉的战斗/走位先还原(Approach 那段本来就开着,走到缺口边再关)
			Combat.Enabled = _combatWas; Dodge.Enabled = _dodgeWas;
			if (_combatWas) Combat.Resume();
			DiagLog.Write($"[wof-summon] {why}:人({cx},{cy}) 平台第{_arenaRow}行 {_arenaWest}~{_arenaEnd},寻路回({tx},{_arenaRow - 1}) 第{_backTries}次");
			RecedingNav.Start(tx, _arenaRow - 1, RecedingNav.Mode.Stand);
			_backNav = true; _walkFrames = 0; _digFrames = 0; _frames = 0;
			_ph = Ph.Approach;
		}

		public static bool Start(int dir, bool fight, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "已经在召唤了"; return false; }
			// 11-25 鱼 十.2:同一条跑道 1656 行报"人不在地狱层"、1660 行能召。站在肉山平台上(记下的或脚下实际的)就不卡这条;
			// 不在平台上按脚那一行算(以前按身子中心,跳起来/挂绳上差几行)
			int feetRow = (int)((p.position.Y + p.height - 1f) / 16f);
			if (feetRow < Main.UnderworldLayer && !WofArena.OnPlatform(p))
			{ why = $"人不在地狱层(脚在第 {feetRow} 行,地狱层从第 {Main.UnderworldLayer} 行起),也不在肉山平台上"; return false; }
			if (NPC.AnyNPCs(NPCID.WallofFlesh)) { why = "肉山已经在了"; return false; }
			// 向导不在时娃娃丢进岩浆只是烧掉,白丢一个
			if (NPC.FindFirstNPC(NPCID.Guide) < 0) { why = GuideMissingHint(); return false; }
			if (InventoryDrop.FindSlot(p, ItemID.GuideVoodooDoll.ToString(), true) < 0) { why = "身上没有向导巫毒娃娃"; return false; }
			// 1104 第二战开打前刚喝过药回血,药水病盖住了整场,一瓶都喝不了。等它过了再召
			// 平台上:不拒,在等候位置等药水病过去再走到边上召(11-17 联机:下井路上挨了一下喝了药,两次召唤都被拒,人在东头干站着被恶魔打下岩浆)
			bool onArena0 = WofArena.OnPlatform(p);
			if (p.potionDelay > 0 && !onArena0) { why = $"药水病还有{p.potionDelay / 60 + 1}秒,过了再召"; return false; }
			// 【站在肉山平台上】(11-17):召唤站在东头,人平时在离边 StationBack 格的地方等(站在边上会被恶魔镰刀打下岩浆,
			// 联机测试两人都这么死的)。缺口不在身前就先走过去(Ph.Approach),丢完往回退
			// 11-25 克 2:两头按人站着的那条平台算(兴趣点对不上时按脚下实际平台)
			_arenaRow = -1;
			bool onArena = WofArena.OnPlatform(p) && WofArena.CurrentExtent(p, out _arenaRow, out _arenaWest, out _arenaEnd);
			if (!onArena) _arenaRow = -1;
			_backTries = 0; _backNav = false;
			if (onArena && dir == 0) dir = WofArena.SummonDir(_arenaWest, _arenaEnd);   // 离世界中心远的那头(11-30 颠倒世界西海是西头)
			if (onArena && !GapToLava(p, dir, out _, out _, out _))
			{
				_dir = dir > 0 ? 1 : -1; _fight = fight; _frames = 0; _doll = -1; _onArena = true;
				// 11-25 克 3:以前这里不清 _walkFrames,上一次走过 10 秒的,第二次一发就报"10 秒没走到"(1048951 同一帧开工就失败)。
				// 时限按离那头多远给:跑速约 10 格/秒,再加 10 秒余量
				_walkFrames = 0; _digFrames = 0;
				int fromEnd = System.Math.Abs((_dir > 0 ? _arenaEnd : _arenaWest) - ActExecutor.OriginCx(p));
				_walkCap = 60 * 10 + fromEnd * 6;
				_combatWas = Combat.Enabled; _dodgeWas = Dodge.Enabled;
				Outcome = "running"; Reason = "";
				_ph = Ph.Approach;
				DiagLog.Write($"[wof-summon] 在肉山平台上,先走到{(_dir > 0 ? "东" : "西")}头缺口边 人({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})");
				return true;
			}
			_onArena = onArena;
			if (dir == 0)
			{
				// 没指定方向:哪边有合格缺口丢哪边,都有就丢朝着的那边
				bool f = GapToLava(p, p.direction, out _, out _, out string wf);
				bool b = GapToLava(p, -p.direction, out _, out _, out string wb);
				if (!f && !b) { why = $"前面:{wf};后面:{wb}"; return false; }
				dir = f ? p.direction : -p.direction;
			}
			else if (!GapToLava(p, dir, out _, out _, out string wg)) { why = wg; return false; }

			_dir = dir > 0 ? 1 : -1; _fight = fight; _frames = 0; _doll = -1;
			// 走位一动人就会走到娃娃上把它捡回来;开火也会挪身子。召完再还原
			_combatWas = Combat.Enabled; _dodgeWas = Dodge.Enabled;
			Combat.Enabled = false; Dodge.Enabled = false; Combat.Stop();
			Outcome = "running"; Reason = "";
			_ph = Ph.Settle;
			DiagLog.Write($"[wof-summon] 开始 方向{(_dir > 0 ? "右" : "左")} 人({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}) 打肉山模式={fight}");
			return true;
		}

		public static void Stop()
		{
			if (!IsRunning) return;
			Finish("stopped", "外部叫停");
		}

		static void Finish(string outcome, string reason)
		{
			Outcome = outcome; Reason = reason;
			_ph = outcome == "done" ? Ph.Done : Ph.Idle;
			Combat.Enabled = _combatWas; Dodge.Enabled = _dodgeWas;
			if (_combatWas) Combat.Resume();
			DiagLog.Write($"[wof-summon] {outcome} {reason}");
			if (outcome == "done") Chatter.Say("[召唤肉山] 肉山出来了", 120, 255, 120);
			else Chatter.Say($"[召唤肉山] {reason}", 255, 200, 120);
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "人死了"); return; }
			_frames++;

			// 丢出去以后往回退,别在边上等(恶魔镰刀一下就把人打进岩浆)
			if (_onArena && (_ph == Ph.Watch || _ph == Ph.WaitWof))
			{
				var (rbl, rbr) = Predicates.BodyCols(p);
				int edgeGap = _dir > 0 ? _arenaEnd - rbr : rbl - _arenaWest;
				if (System.Math.Abs(edgeGap) < StationBack && p.velocity.Y == 0f) { if (_dir > 0) p.controlLeft = true; else p.controlRight = true; }
			}
			switch (_ph)
			{
				case Ph.Approach:
				{
					// 11-17:平台上不再等药水病(站着等时一直挨小怪打、一直喝药,药水病一直续,75 秒后放弃)。两个人打,开场喝不了药也比干站着强
					if (false && p.potionDelay > 0)
					{
						if (_frames > 60 * 75) { Finish("failed", "药水病一直没过"); return; }
						if (_frames % 300 == 1) DiagLog.Write($"[wof-summon] 等药水病过去 还有{p.potionDelay / 60 + 1}秒");
						_walkFrames = 0;
						return;
					}
					// 12-04 #49:回平台的寻路还在走:等它(不算走路时限)
					if (_backNav)
					{
						if (RecedingNav.Active) { _walkFrames = 0; return; }
						_backNav = false;
						DiagLog.Write($"[wof-summon] 回平台那趟结束({RecedingNav.LastStop}) 人({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}) {(OffDeck(p) ? "还不在平台上" : "在平台上了")}");
					}
					// 站稳了却不在平台那一行上(滑出平台头掉到下面、被打下去落在地上):先回平台,不从下面找缺口丢
					bool onDeck = !OffDeck(p);
					if (!onDeck && p.velocity.Y == 0f && p.grapCount == 0 && !WofArena.Falling) { BackToDeck(p, "去缺口的路上人不在平台那一行上"); return; }
					// 12-04 实测:走到平台头了还没有合格缺口(测试副本西头下面是灰烬坡、头外一格还有块木头,娃娃落不进岩浆),
					// 再往前就下了平台,回平台两次后报"人不在平台上",看不出是这头丢不了。到头就停,报这头为什么不行
					if (onDeck && p.velocity.Y == 0f)
					{
						var (hbl, hbr) = Predicates.BodyCols(p);
						if ((_dir > 0 ? hbr >= _arenaEnd : hbl <= _arenaWest) && !GapToLava(p, _dir, out _, out _, out string ew))
						{
							Finish("failed", $"走到平台{(_dir > 0 ? "东" : "西")}头({(_dir > 0 ? _arenaEnd : _arenaWest)}列)了,这头丢不进岩浆:{ew}。"
								+ $"换另一头 /wof_summon {{\"dir\":{-_dir},\"fight\":true}},或者把这头下面挖通到岩浆");
							return;
						}
					}
					_walkFrames++;
					if (onDeck && GapToLava(p, _dir, out _, out _, out _))
					{
						if (System.Math.Abs(p.velocity.X) > 0.2f)   // 停稳再开始
						{
							// 12-04 #49:还往缺口那边滑就反着按刹车(只靠摩擦冲刺速度要滑五六格,滑出平台头)
							if (p.velocity.X * _dir > 1f) { if (_dir > 0) p.controlLeft = true; else p.controlRight = true; }
							return;
						}
						Combat.Enabled = false; Dodge.Enabled = false; Combat.Stop();
						_frames = 0; _ph = Ph.Settle;
						DiagLog.Write($"[wof-summon] 走到缺口边了 人({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}),开始召唤");
						return;
					}
					// 12-03 直播前实测:上一场打完桥面上多了两行石块/灰烬(2327~2330 列、1658~1659 行),人一直按方向键顶着,
					// 不跳不挖,12 秒判失败,之后站在桥上被地狱怪打死。现在身前身子那三行有实心先挖掉(挖的时间不算走路时限,
					// 最多挖 DebrisDigMax 帧);挖不动(镐力不够/够不着)就一下一下跳过去
					if (DeckBlocked(p, _dir, out int bx, out int by))
					{
						if (_digFrames < DebrisDigMax && ClearWay.Dig(p, bx, by, "召唤路上挡路的碎块"))
						{
							_digFrames++; _walkFrames--;
							if (_digFrames == 1) DiagLog.Write($"[wof-summon] 去缺口的路上挡着碎块({bx},{by}),挖开");
							return;
						}
						p.controlJump = (_walkFrames / 15) % 2 == 0;
					}
					if (_walkFrames > _walkCap) { Finish("failed", $"{_walkCap / 60} 秒没走到平台尽头的缺口边(人在 {ActExecutor.OriginCx(p)} 列,那头在 {(_dir > 0 ? _arenaEnd : _arenaWest)} 列;{(GapToLava(p, _dir, out _, out _, out string gw) ? "" : gw)}{(DeckBlocked(p, _dir, out int fx, out int fy) ? $";身前({fx},{fy})挡着挖不开也跳不过" : "")})"); return; }
					// 12-04 #49:身前 CreepCells 格内脚下那一行断了(快到缺口):横速超过 CreepVx 就先不按,慢慢蹭过去,别冲过头
					if (p.velocity.X * _dir > CreepVx && p.velocity.Y == 0f)
					{
						var (abl, abr) = Predicates.BodyCols(p);
						int afront = _dir > 0 ? abr + 1 : abl - 1, afloor = ActExecutor.OriginCy(p) + 1;
						bool nearGap = false;
						for (int k = 0; k < CreepCells && !nearGap; k++) if (!Predicates.IsGround(afront + _dir * k, afloor)) nearGap = true;
						if (nearGap) return;
					}
					if (_dir > 0) p.controlRight = true; else p.controlLeft = true;
					return;
				}
				case Ph.Settle:
				{
					bool still = p.velocity.Y == 0f && System.Math.Abs(p.velocity.X) <= SettleAt.VxDead;
					if (!still && _frames < SettleMax) return;
					if (p.velocity.Y != 0f) { Finish("failed", "站不稳(人在空中)"); return; }
					// 12-04 #49:在肉山平台上召的,丢之前再确认还站在平台那一行上(滑下去了就回平台重走,不在平台外丢)
					if (_onArena && OffDeck(p)) { BackToDeck(p, "要丢娃娃时人不在平台那一行上"); return; }
					int slot = InventoryDrop.FindSlot(p, ItemID.GuideVoodooDoll.ToString(), true);
					if (slot < 0) { Finish("failed", "身上没有向导巫毒娃娃"); return; }
					_dollsBefore = p.CountItem(ItemID.GuideVoodooDoll, 99);
					// 丢出去的方向跟人朝向走
					p.direction = _dir;
					var (st, body) = InventoryDrop.Drop(slot, 1, true);
					// 联机客户端丢出去的东西要等服务器回包才出现在 Main.item,Drop 报 drop_not_observed 时娃娃其实已经丢了
					// (11-17 联机测试:报失败,可肉山照样出来了)。看背包少没少:少了就当丢出去了,去等肉山
					if (st != 200)
					{
						int left = InventoryDrop.FindSlot(p, ItemID.GuideVoodooDoll.ToString(), true) >= 0 ? p.CountItem(ItemID.GuideVoodooDoll, 99) : 0;
						if (body.Contains("drop_not_observed"))
						{
							DiagLog.Write($"[wof-summon] 丢出去了但还没看到物品(联机),娃娃 {_dollsBefore}→{left},直接等肉山");
							_frames = 0; _ph = Ph.WaitWof;
							return;
						}
						Finish("failed", "丢不出去:" + body); return;
					}
					_doll = -1;
					float best = float.MaxValue;
					for (int i = 0; i < Main.maxItems; i++)
					{
						var it = Main.item[i];
						if (it == null || !it.active || it.type != ItemID.GuideVoodooDoll) continue;
						float d = System.Math.Abs(it.Center.X - p.Center.X) + System.Math.Abs(it.Center.Y - p.Center.Y);
						if (d < best) { best = d; _doll = i; }
					}
					DiagLog.Write($"[wof-summon] 丢出娃娃 世界物品#{_doll}");
					_frames = 0; _ph = Ph.Watch;
					return;
				}

				case Ph.Watch:
				{
					// 肉山抢在这里之前出来也算成(娃娃一碰岩浆当帧就召)
					if (NPC.AnyNPCs(NPCID.WallofFlesh)) { Done(); return; }
					var it = _doll >= 0 ? Main.item[_doll] : null;
					if (it == null || !it.active || it.type != ItemID.GuideVoodooDoll)
					{
						DiagLog.Write($"[wof-summon] 娃娃没了(烧掉了),等肉山");
						_frames = 0; _ph = Ph.WaitWof;
						return;
					}
					// 停在地上不动了 = 被接住了。报位置,娃娃还在那儿,捡回来重来
					bool resting = it.velocity.LengthSquared() < 0.01f && !it.lavaWet;
					if (resting && _frames > 30 || _frames > WatchMax)
					{
						Finish("failed", $"娃娃落在({(int)(it.Center.X / 16f)},{(int)(it.Center.Y / 16f)}),没进岩浆");
						return;
					}
					return;
				}

				case Ph.WaitWof:
					if (NPC.AnyNPCs(NPCID.WallofFlesh)) { Done(); return; }
					if (_frames > WofWait)
						Finish("failed", NPC.FindFirstNPC(NPCID.Guide) < 0
							? "娃娃烧了,向导也没了,但没出肉山"
							: "娃娃没了但没出肉山(可能被谁捡走了)");
					return;
			}
		}

		static void Done()
		{
			Finish("done", "");
			if (_fight) WofFight.Set(true, "召唤完");
		}

		public static string StatusJson()
		{
			return "{\"outcome\":\"" + Outcome + "\",\"running\":" + (IsRunning ? "true" : "false")
				+ ",\"phase\":\"" + _ph + "\",\"reason\":\"" + Reason.Replace("\"", "'") + "\""
				+ ",\"guide_alive\":" + (NPC.FindFirstNPC(NPCID.Guide) >= 0 ? "true" : "false")
				+ ",\"wof\":" + (NPC.AnyNPCs(NPCID.WallofFlesh) ? "true" : "false") + "}";
		}
	}
}
