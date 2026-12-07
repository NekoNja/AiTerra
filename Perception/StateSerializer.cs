using System.Globalization;
using System.Text;

namespace AiTerra
{
	// 把一帧 Snapshot 写成 /state 的 JSON。插件每轮都读,字段名/顺序/数字写法都是对外约定,改了插件就读错。
	// 手写而不用 System.Text.Json:中文要原样输出、浮点固定 "0.###"、一些字段(事件进度、重生点)本身已经是 JSON 片段。
	// 除了快照,少数字段是现读的(自动战斗开关、摔落记录、场地框、钱的文字、拾取开关……),那些不在快照里。
	public static class StateSerializer
	{
		// 背包不再单独列一份(省 token),只留一句话指路。11-26 P2-12:克在 /state 里找 inventory 找不到
		const string InventoryHint = "背包在 equipment.items(只列非空格,每件带 slot);鼠标上拿着的在 equipment.cursor_item";

		// 手上拿的格子是 null 时照旧写一份全默认值
		const string NullHeldTail = ",\"id\":0,\"name\":\"\",\"stack\":0,\"damage\":0,\"pick\":0,\"axe\":0,\"hammer\":0,\"create_tile\":-1,\"consumable\":false,\"category\":\"misc\"}";

		public static string ToJson(Snapshot s)
		{
			var j = new JsonOut(1024);
			if (s is null)
			{
				// 还没采到第一帧:给插件一个能解析的最小壳
				j.Begin().Key("tick").Int(0).Key("player").Raw("null").Key("equipment").Raw("null")
					.Key("buffs").BeginArr().EndArr().End();
				return j.ToString();
			}

			j.Begin();
			j.Key("tick").Int(s.Tick);
			j.Key("walk_to_edge_done").Bool(s.WalkToEdgeDone);
			WritePlayer(j, s.Player);
			WriteWorld(j, s.World);
			j.Key("inventory").Str(InventoryHint);
			WriteEquipment(j, s.Equipment);
			WriteCamera(j, s.Camera);
			WriteMovement(j, s.Movement);
			WriteLists(j, s);
			j.End();
			return j.ToString();
		}

		// ── player ───────────────────────────────────────────
		static void WritePlayer(JsonOut j, PlayerSnapshot p)
		{
			var me = Terraria.Main.LocalPlayer;
			j.Key("player").Begin();
			j.Key("hp").Int(p.Hp).Key("max_hp").Int(p.MaxHp);

			// 这几项现读,不走快照
			j.Key("auto_combat").Bool(Combat.Active);
			// feet 和 /nav2 的 gx/gy 同一口径:身体最左一列 + 脚踩的那一行,省得插件自己从像素换算
			if (me != null)
				j.Key("feet").BeginArr().Int((int)(me.position.X / 16f)).Int(Nav.Game.NavSnapshot.FeetRowOf(me)).EndArr();
			// 摔伤免疫给 move_to 决定能不能直接往下跳:马掌类(noFallDmg)或羽落都算;翅膀只有滑翔时才免,单独给 wing_time
			j.Key("no_fall_dmg").Bool(me != null && (me.noFallDmg || global::AiTerra.PhysicsSimulator.FeatherFallOf(me)));
			j.Key("wing_time").Int(me?.wingTimeMax ?? 0);
			j.Key("max_fall").Int(FallWatch.MaxFall).Key("last_fall").Int(FallWatch.LastFall);

			j.Key("mana").Int(p.Mana).Key("max_mana").Int(p.MaxMana);
			j.Vec("pos", p.PosX, p.PosY).Vec("vel", p.VelX, p.VelY);
			j.Key("width").Num(p.Width).Key("height").Num(p.Height);
			j.Key("direction").Str(p.Direction);
			j.Key("on_ground").Bool(p.OnGround).Key("in_liquid").Bool(p.InLiquid);
			j.Key("biome").Str(p.Biome);

			// 11-19 克 bug 19:层 + 全部 Zone + 两条层线(魂只在洞穴层刷)
			j.Key("layer").Str(p.Layer);
			j.Key("zones").BeginArr();
			foreach (var z in p.Zones) j.Str(z);
			j.EndArr();
			j.Key("world_surface").Int(p.WorldSurface).Key("rock_layer").Int(p.RockLayer);
			j.Key("defense").Int(p.Defense);

			// 12-01 克 bug K22:当前开着的场地框名字,空串 = 没开(出场地 60 秒自动关,/arena_leave 手动关)
			j.Key("box_on").Str(Dodge.SiteName);
			j.Key("dash_type").Int(p.DashType).Key("dash_delay").Int(p.DashDelay);
			j.Key("minion_slots").Int(p.MinionSlots).Key("max_minion_slots").Int(p.MaxMinionSlots);

			// 4.3(11-05 直播):钱存进宠物后 coins 变 0,被当成没钱。money_total 才是能花的总数,money_text 给人看
			j.Key("coins").Int(p.Coins);
			j.Key("money_total").Int(p.MoneyTotal).Key("money_text").Quoted(Shop.Coins(p.MoneyTotal));

			// 11-30 bug 15:重生点。以前看不出床有没有设上,两个人都是死一回才知道
			if (me != null) j.Key("spawn").Raw(SpawnOrNull(me));
			// 11-30 bug 14:药水病剩几秒 + 最近一口治疗药是谁喝的(满血却有药水病,多半是自动战斗或保命反射刚喝)
			j.Key("potion_sickness_s").Int(me is null ? 0 : me.potionDelay / 60);
			j.Key("last_heal").Raw(PotionLog.Json());
			// 11-30 bug 4:自动拾取被关了一整晚没人发现,开关和关掉的原因都写出来
			j.Key("auto_loot").Bool(LootPickup.Enabled);
			string why = LootPickup.OffText();
			if (why.Length != 0) j.Key("auto_loot_note").Str(why);
			j.End();
		}

		static string SpawnOrNull(Terraria.Player p)
		{
			try { return SpawnPoint.Json(p); }
			catch { return "null"; }   // 重生点算不出来不能拖垮整份 /state
		}

		// ── world ────────────────────────────────────────────
		static void WriteWorld(JsonOut j, WorldSnapshot w)
		{
			j.Key("world").Begin();
			j.Key("day").Bool(w.DayTime);
			j.Key("clock").Str(w.Clock);
			j.Key("raining").Bool(w.Raining).Key("rain_intensity").Num(w.RainIntensity);
			j.Key("sandstorm").Bool(w.Sandstorm).Key("hardmode").Bool(w.Hardmode);
			j.Key("blood_moon").Bool(w.BloodMoon).Key("eclipse").Bool(w.Eclipse);
			j.Key("active_event").Str(w.ActiveEvent);
			j.Key("events").BeginArr();
			foreach (var e in w.Events) j.Str(e);
			j.EndArr();
			j.Key("event_wave").Int(w.EventWave);
			// 进度条本来就是一段 JSON,空的当 null
			j.Key("event_progress").Raw(string.IsNullOrEmpty(w.EventProgressJson) ? "null" : w.EventProgressJson);
			j.Key("downed").Begin()
				.Key("eye_of_cthulhu").Bool(w.DownedEyeOfCthulhu)
				.Key("evil_boss").Bool(w.DownedEvilBoss)
				.Key("skeletron").Bool(w.DownedSkeletron)
				.Key("wall_of_flesh").Bool(w.DownedWallOfFlesh)
				.End();
			j.End();
		}

		// ── equipment ────────────────────────────────────────
		static void WriteEquipment(JsonOut j, EquipmentSnapshot eq)
		{
			j.Key("equipment").Begin();
			j.Key("selected_slot").Int(eq.SelectedSlot);
			// 11-26 P0-2:鼠标上卡着东西要能看出来(那次弩车魔杖卡在鼠标上,/state 一点痕迹都没有)
			var onCursor = Terraria.Main.mouseItem;
			if (onCursor != null && !onCursor.IsAir)
				j.Key("cursor_item").Quoted(HttpServerSystem.JsonEscPublic(ItemNames.Full(onCursor) + "x" + onCursor.stack));
			j.Key("inventory_open").Bool(eq.InventoryOpen).Key("chest_open").Bool(eq.ChestOpen);
			j.Key("last_interact").Quoted(HttpServerSystem.JsonEscPublic(HttpServerSystem.LastInteract ?? ""));
			j.Key("smart_cursor").Bool(eq.SmartCursor);
			// 11-07:held_item 的 slot 写真实槽号(以前固定 -1,看着像拿在鼠标上)
			j.Key("held_item");
			if (eq.HeldItem is null) j.Raw("{\"slot\":" + eq.SelectedSlot.ToString() + NullHeldTail);
			else WriteSlot(j, eq.HeldItem, eq.SelectedSlot);

			j.Key("free_slots").Int(eq.FreeSlots);
			// items 只放有东西的格(空格占了大半,纯浪费 token),每件带绝对格号,插件照抄进 use_item 就行:
			// 热键栏 0~9、背包 10~49。4.4(11-05 直播)后钱币栏 50~53、弹药栏 54~57 也单独列出来
			j.Key("items").BeginArr();
			WriteFilled(j, eq.Hotbar, 0);
			WriteFilled(j, eq.Inventory, 10);
			j.EndArr();
			j.Key("coin_slots").BeginArr();
			WriteFilled(j, eq.Coins, 50);
			j.EndArr();
			j.Key("ammo").BeginArr();
			WriteFilled(j, eq.Ammo, 54);
			j.EndArr();
			j.Key("worn").BeginArr();
			WriteFilled(j, eq.Worn, 0);
			j.EndArr();
			j.End();
		}

		static void WriteFilled(JsonOut j, HotbarSlot[] slots, int firstSlot)
		{
			for (int k = 0; k < slots.Length; k++)
			{
				var it = slots[k];
				// 11-30 bug 24:按 id/数量判空,不按名字。名字取不到的物品(332/182/262)以前整件从列表里消失
				if (it is { Id: > 0, Stack: > 0 }) WriteSlot(j, it, firstSlot + k);
			}
		}

		static void WriteSlot(JsonOut j, HotbarSlot it, int slot)
		{
			j.Begin().Key("slot").Int(slot).Key("id").Int(it.Id).Key("name").Str(it.Name);
			// 11-26 主播:有词条的多给 prefix 和「词条 名字」全名;name 保持裸名,按名字找东西的不受影响
			if (!string.IsNullOrEmpty(it.Prefix))
				j.Key("prefix").Str(it.Prefix).Key("full_name").Str(it.Prefix + " " + it.Name);
			j.Key("stack").Int(it.Stack).Key("damage").Int(it.Damage)
				.Key("pick").Int(it.Pick).Key("axe").Int(it.Axe).Key("hammer").Int(it.Hammer)
				.Key("create_tile").Int(it.CreateTile)
				.Key("consumable").Bool(it.Consumable)
				.Key("category").Str(it.Category)
				.End();
		}

		// ── camera / movement ────────────────────────────────
		static void WriteCamera(JsonOut j, CameraSnapshot c)
		{
			j.Key("camera").Begin();
			j.Vec("screen_pos", c.ScreenPosX, c.ScreenPosY);
			j.Key("screen_size").Begin().Key("w").Int(c.ScreenWidth).Key("h").Int(c.ScreenHeight).End();
			j.Key("zoom").Num(c.Zoom);
			j.End();
		}

		static void WriteMovement(JsonOut j, MovementSnapshot m)
		{
			j.Key("movement").Begin();
			j.Key("jump_speed").Num(m.JumpSpeed).Key("jump_height").Int(m.JumpHeight);
			j.Key("gravity").Num(m.Gravity);
			j.Key("max_run_speed").Num(m.MaxRunSpeed).Key("acc_run_speed").Num(m.AccRunSpeed);
			j.Key("wing_time_max").Int(m.WingTimeMax);
			j.Key("no_fall_dmg").Bool(m.NoFallDmg).Key("lava_immune").Bool(m.LavaImmune);
			// 11-25 克 1:岩浆保护靠什么(装备免疫 / 无尽黑曜石皮 / 黑曜石皮还剩几秒 / 不免疫),现读
			j.Key("lava_wade").Quoted(LavaWade.Describe());
			j.Key("lava_time").Int(m.LavaTime).Key("extra_jumps").Int(m.ExtraJumps);
			j.End();
		}

		// ── 各种列表 ─────────────────────────────────────────
		static void WriteLists(JsonOut j, Snapshot s)
		{
			j.Key("buffs").BeginArr();
			foreach (var b in s.Buffs)
				j.Begin().Key("id").Int(b.Id).Key("name").Str(b.Name).Key("time_left").Num(b.TimeLeft).End();
			j.EndArr();

			j.Key("enemies").BeginArr();
			foreach (var e in s.Enemies)
			{
				j.Begin().Key("who").Int(e.WhoAmI).Key("type").Int(e.Type).Key("name").Str(e.Name);
				j.Vec("pos", e.PosX, e.PosY).Vec("vel", e.VelX, e.VelY);
				j.Key("w").Num(e.Width).Key("h").Num(e.Height);
				j.Key("hp").Int(e.Hp).Key("max_hp").Int(e.MaxHp).Key("boss").Bool(e.Boss);
				j.Key("sx").Num(e.ScreenX).Key("sy").Num(e.ScreenY);
				j.End();
			}
			j.EndArr();

			j.Key("town_npcs").BeginArr();
			foreach (var n in s.TownNpcs)
			{
				j.Begin().Key("who").Int(n.WhoAmI).Key("type").Int(n.Type)
					.Key("name").Str(n.Name).Key("display_name").Str(n.DisplayName);
				j.Vec("pos", n.PosX, n.PosY).Key("homeless").Bool(n.Homeless).End();
			}
			j.EndArr();

			if (s.Tiles is { } win) WriteTiles(j, win);

			j.Key("objects").BeginArr();
			foreach (var o in s.Objects)
			{
				j.Begin().Key("tx").Int(o.TileX).Key("ty").Int(o.TileY).Key("type").Int(o.Type).Key("name").Str(o.Name);
				j.Vec("pos", o.PosX, o.PosY);
				if (o.Height > 0) j.Key("height").Int(o.Height);   // 没高度的不写,省字
				j.End();
			}
			j.EndArr();

			j.Key("detected_tiles").BeginArr();
			foreach (var d in s.DetectedTiles)
				j.Begin().Key("name").Str(d.Name).Key("tx").Int(d.TileX).Key("ty").Int(d.TileY)
					.Key("rel_x").Int(d.RelX).Key("rel_y").Int(d.RelY).End();
			j.EndArr();

			j.Key("available_recipes").BeginArr();
			foreach (var r in s.AvailableRecipes)
			{
				j.Begin().Key("item_id").Int(r.ItemId).Key("item_name").Str(r.ItemName).Key("result_stack").Int(r.ResultStack);
				j.Key("ingredients").BeginArr();
				foreach (var ing in r.Ingredients) j.Begin().Key("name").Str(ing.Name).Key("count").Int(ing.Count).End();
				j.EndArr().End();
			}
			j.EndArr();

			// 4.7:nearby_stations = 此刻能用来合成的;stations_around = 35 格内每类最近一个的坐标
			j.Key("nearby_stations").BeginArr();
			foreach (var name in s.NearbyStations) j.Str(name);
			j.EndArr();
			j.Key("stations_around").BeginArr();
			foreach (var st in s.StationsAround)
				j.Begin().Key("kind").Str(st.Kind).Key("x").Int(st.X).Key("y").Int(st.Y).Key("dist").Int(st.Dist).End();
			j.EndArr();

			j.Key("dropped_items").BeginArr();
			foreach (var d in s.DroppedItems)
			{
				j.Begin().Key("who").Int(d.WhoAmI).Key("type").Int(d.Type).Key("name").Str(d.Name).Key("stack").Int(d.Stack);
				j.Vec("pos", d.PosX, d.PosY);
				j.Key("tile").BeginArr().Int(d.TileX).Int(d.TileY).EndArr();
				j.Key("dist").Int(d.Dist).Key("rare").Int(d.Rare).Key("loot").Bool(d.Loot);
				j.End();
			}
			j.EndArr();
		}

		// 每行是若干段 [类型, 标志位, 连续格数]
		static void WriteTiles(JsonOut j, TileWindowSnapshot win)
		{
			j.Key("tiles").Begin();
			j.Key("origin").Begin().Key("x").Int(win.OriginTileX).Key("y").Int(win.OriginTileY).End();
			j.Key("w").Int(win.Width).Key("h").Int(win.Height);
			j.Key("rows").BeginArr();
			foreach (var row in win.Rows)
			{
				j.BeginArr();
				foreach (var run in row) j.BeginArr().Int(run.Type).Int(run.SFlags).Int(run.Count).EndArr();
				j.EndArr();
			}
			j.EndArr();
			j.End();
		}

		// 小型 JSON 拼接器:自己记逗号。Key() 之后紧跟的值不加逗号,其余同层的值之间自动加。
		// 整数按当前文化格式化(和以前的 StringBuilder.Append(int) 一样),浮点一律文化无关 "0.###"
		sealed class JsonOut
		{
			readonly StringBuilder _sb;
			bool _needComma;    // 同层前面已经有值
			bool _afterKey;     // 刚写完 "key":,下一个值直接跟

			public JsonOut(int capacity) { _sb = new StringBuilder(capacity); }
			public override string ToString() => _sb.ToString();

			StringBuilder Lead()
			{
				if (_afterKey) _afterKey = false;
				else if (_needComma) _sb.Append(',');
				return _sb;
			}

			JsonOut Done() { _needComma = true; return this; }

			public JsonOut Key(string name)
			{
				Lead().Append('"').Append(name).Append("\":");
				_afterKey = true;
				return this;
			}

			public JsonOut Begin() { Lead().Append('{'); _needComma = false; return this; }
			public JsonOut End() { _sb.Append('}'); return Done(); }
			public JsonOut BeginArr() { Lead().Append('['); _needComma = false; return this; }
			public JsonOut EndArr() { _sb.Append(']'); return Done(); }

			public JsonOut Int(long v) { Lead().Append(v); return Done(); }
			public JsonOut Bool(bool v) { Lead().Append(v ? "true" : "false"); return Done(); }
			public JsonOut Num(float v) { Lead().Append(CultureInfo.InvariantCulture, $"{v:0.###}"); return Done(); }
			public JsonOut Raw(string json) { Lead().Append(json); return Done(); }
			// 已经处理过(或约定不转义)的文本,只加引号
			public JsonOut Quoted(string text) { Lead().Append('"').Append(text).Append('"'); return Done(); }
			public JsonOut Str(string text)
			{
				Lead().Append('"');
				Escape(_sb, text);
				_sb.Append('"');
				return Done();
			}

			public JsonOut Vec(string name, float x, float y) => Key(name).Begin().Key("x").Num(x).Key("y").Num(y).End();

			// null 当空串。只转义 " \ 和控制字符;中文等非 ASCII 原样写
			static void Escape(StringBuilder sb, string text)
			{
				if (text is null) return;
				int clean = 0;   // [clean, i) 是不用转义、还没写出去的一段
				for (int i = 0; i < text.Length; i++)
				{
					char c = text[i];
					if (c >= ' ' && c != '"' && c != '\\') continue;
					sb.Append(text, clean, i - clean);
					clean = i + 1;
					string esc = c switch
					{
						'"' => "\\\"",
						'\\' => "\\\\",
						'\n' => "\\n",
						'\r' => "\\r",
						'\t' => "\\t",
						_ => null,
					};
					if (esc != null) sb.Append(esc);
					else sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
				}
				sb.Append(text, clean, text.Length - clean);
			}
		}
	}
}
