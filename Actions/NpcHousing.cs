using System;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【帮 NPC 换房子】(11-06 主播:接口没有;晶塔要附近 2 个有家的 NPC)。
	// 分房子用原版住房菜单那一下:WorldGen.MoveTownNPC(房间里一格, NPC)——它自己查房子合不合格、有没有人住了。
	// 晶塔数 NPC 看的是【家】在不在塔附近、人离家 100 格以内(读 IL),所以分完还得等 NPC 回家:
	// 原版是 NPC 离家远、又不在屏幕上时自己瞬移回去(AI_007_TownEntities_TeleportToHome);bring_home 就是现在调一下这个
	public static class NpcHousing
	{
		static string J(string s) => HttpServerSystem.JsonEscPublic(s);

		// "服装商" / "Pip" / NPC 实例号 / 类型 id
		public static NPC Find(string spec)
		{
			if (string.IsNullOrWhiteSpace(spec)) return null;
			spec = spec.Trim();
			var town = Main.npc.Take(Main.maxNPCs).Where(n => n.active && n.townNPC).ToList();
			if (int.TryParse(spec, out int id))
				return town.FirstOrDefault(n => n.whoAmI == id) ?? town.FirstOrDefault(n => n.type == id);
			return town.FirstOrDefault(n => n.GivenName == spec || Lang.GetNPCNameValue(n.type) == spec)
				?? town.FirstOrDefault(n => n.GivenName.Contains(spec) || Lang.GetNPCNameValue(n.type).Contains(spec));
		}

		static string Desc(NPC n) => $"{n.GivenName}({Lang.GetNPCNameValue(n.type)})";
		static float FromHome(NPC n) => n.homeless ? -1 : Vector2.Distance(new Vector2(n.homeTileX, n.homeTileY), n.Center / 16f);

		public static string ListJson()
		{
			var sb = new StringBuilder("{\"ok\":true,\"npcs\":[");
			bool first = true;
			foreach (var n in Main.npc.Take(Main.maxNPCs).Where(n => n.active && n.townNPC))
			{
				if (!first) sb.Append(',');
				first = false;
				sb.Append("{\"who\":").Append(n.whoAmI).Append(",\"name\":\"").Append(J(n.GivenName)).Append("\",\"job\":\"").Append(J(Lang.GetNPCNameValue(n.type))).Append('"')
				  .Append(",\"at\":[").Append((int)(n.Center.X / 16)).Append(',').Append((int)(n.Center.Y / 16)).Append(']')
				  .Append(",\"homeless\":").Append(n.homeless ? "true" : "false");
				if (!n.homeless) sb.Append(",\"home\":[").Append(n.homeTileX).Append(',').Append(n.homeTileY).Append("],\"from_home\":").Append((int)FromHome(n));
				sb.Append('}');
			}
			sb.Append(']');
			// 【不在的 NPC】(11-20 联机第六天 鱼 C:哥布林工匠死了,没接口查、也不知道怎么让他回来)
			sb.Append(",\"missing\":").Append(TownNpcSeen.MissingJson());
			return sb.Append('}').ToString();
		}

		// WorldGen 里打分留下的 private 标记
		static bool PrivFlag(string name) =>
			typeof(WorldGen).GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null) is true;

		static MethodInfo _teleportHome;
		static bool TeleportHome(NPC n)
		{
			_teleportHome ??= typeof(NPC).GetMethod("AI_007_TownEntities_TeleportToHome", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
			if (_teleportHome == null || n.homeless) return false;
			_teleportHome.Invoke(n, new object[] { n.homeTileX, n.homeTileY });
			return true;
		}

		// 【StartRoomCheck 之后的房间内部范围】(11-21 主播:Port145 全开回归查出来的,修 AiTerra 不修 Port145)。
		// Port145 的 1.4.5 安家流程(开关 g-town-npc-145:home,默认开)让 roomX1..roomY2 连墙、天花板、地板一起算,每边大一格
		// (实测出生点下排房 tML [3165,470,3168,477] → 开着 [3164,469,3169,478])。上下两间共用一层楼板时,楼上住户的家点
		// (就在那层楼板上)会落进楼下那间:给楼下分人误报 room_occupied、把楼上那位改到楼下误判"本来就住这"。开着时缩回 tML 的内部范围。
		// 没装 Port145、旧版不认 SwitchOn、或它那边挂钩失败自己关了,都按 tML 原样
		static (int x1, int x2, int y1, int y2) InteriorBounds()
		{
			int x1 = WorldGen.roomX1, x2 = WorldGen.roomX2, y1 = WorldGen.roomY1, y2 = WorldGen.roomY2;
			if (Port145Compat.SwitchOn("g-town-npc-145:home")) { x1++; x2--; y1++; y2--; }
			return (x1, x2, y1, y2);
		}

		// 给 npc 分 (x,y) 所在的房间。x,y 是房间里面任意一格
		public static (int Status, string Body) Assign(string spec, int x, int y, bool bringHome, bool evict)
		{
			var n = Find(spec);
			if (n == null) return Day2Http.Fail("npc_not_found", 404, spec);
			if (evict)
			{
				WorldGen.kickOut(n.whoAmI);
				DiagLog.Write($"[housing] {Desc(n)} 被请出去了");
				return (200, $"{{\"ok\":true,\"evicted\":\"{J(Desc(n))}\",\"homeless\":{(n.homeless ? "true" : "false")}}}");
			}
			if (x <= 0 || y <= 0) return Day2Http.Fail("bad_params", 400, "要 x,y（房间里的一格）");
			// 先自己查一遍,说得清楚为什么不行;MoveTownNPC 不合格时只在聊天框冒一句
			if (!WorldGen.StartRoomCheck(x, y))
				return (200, $"{{\"ok\":false,\"error\":\"room_not_valid\",\"reason\":\"{WorldGen.roomCheckFailureReason}\",\"note\":\"用 /room_check 看缺什么\"}}");
			// 原版 IsRoomConsideredAlreadyOccupied 是 private:自己看有没有别的 NPC 的家落在这间房的范围里
			var (rx1, rx2, ry1, ry2) = InteriorBounds();
			var who = Main.npc.Take(Main.maxNPCs).FirstOrDefault(o => o.active && o.townNPC && !o.homeless && o.whoAmI != n.whoAmI
				&& o.homeTileX >= rx1 && o.homeTileX <= rx2 && o.homeTileY >= ry1 && o.homeTileY <= ry2 + 1);
			if (who != null) return (200, $"{{\"ok\":false,\"error\":\"room_occupied\",\"by\":\"{J(Desc(who))}\"}}");
			int oldX = n.homeTileX, oldY = n.homeTileY; bool wasHomeless = n.homeless;
			// 本来就住这间:原版会说"已经有人住了",这里算成功,只看要不要叫它回家
			// 家那一格记的是脚下的地板(房间内部下面一行),所以 Y 要多算一行
			bool already = !n.homeless && n.homeTileX >= rx1 && n.homeTileX <= rx2 && n.homeTileY >= ry1 && n.homeTileY <= ry2 + 1;
			if (!already)
			{
				// 原版住房菜单就是这两步:MoveTownNPC 只检查(房子合不合格、有没有人、特殊 NPC 的条件),moveRoom 才真的搬进去
				if (!WorldGen.MoveTownNPC(x, y, n.whoAmI))
				{
					// MoveTownNPC 里打分(ScoreRoom)留下的标记:有人住了 / 周围邪恶方块太多 / 分数 ≤0(找不到能站的家的位置)
					bool occupied = PrivFlag("roomOccupied"), evil = PrivFlag("roomEvil");
					string why = occupied ? "这间已经有人住了" : evil ? "周围腐化/猩红方块太多" : WorldGen.hiScore <= 0 ? "房间里找不到能当家的位置(打分≤0)" : "原版不让住";
					return (200, $"{{\"ok\":false,\"error\":\"move_rejected\",\"why\":\"{J(why)}\",\"occupied\":{(occupied ? "true" : "false")},\"evil\":{(evil ? "true" : "false")},\"score\":{WorldGen.hiScore},\"room\":[{WorldGen.roomX1},{WorldGen.roomY1},{WorldGen.roomX2},{WorldGen.roomY2}]}}");
				}
				WorldGen.moveRoom(x, y, n.whoAmI);
				// 【联机是服务器搬的】(11-15 实测:原版 moveRoom/kickOut 在客户端只发 60 号消息,服务器改完一两秒后才同步回来,
				// 这里马上看必然没变,以前一律报 move_failed,其实都搬成了)
				if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
					return (200, $"{{\"ok\":true,\"npc\":\"{J(Desc(n))}\",\"requested\":true,\"note\":\"联机由服务器搬,一两秒后生效,用 /npc_homes 看\"}}");
				if (n.homeless || n.homeTileX == oldX && n.homeTileY == oldY && !wasHomeless)
					return (200, $"{{\"ok\":false,\"error\":\"move_failed\",\"home\":[{n.homeTileX},{n.homeTileY}]}}");
			}
			bool moved = bringHome && TeleportHome(n);
			DiagLog.Write($"[housing] {Desc(n)} 住进 ({n.homeTileX},{n.homeTileY})(原来{(wasHomeless ? "没家" : $"({oldX},{oldY})")}){(moved ? ",已经瞬移回家" : "")}");
			return (200, $"{{\"ok\":true,\"npc\":\"{J(Desc(n))}\",\"already_lived_here\":{(already ? "true" : "false")},\"home\":[{n.homeTileX},{n.homeTileY}],\"was\":{(wasHomeless ? "null" : $"[{oldX},{oldY}]")}"
				+ $",\"from_home\":{(int)FromHome(n)},\"teleported_home\":{(moved ? "true" : "false")}"
				+ (moved ? "" : ",\"note\":\"它会自己走回去；离得远的话，原版会在它不在屏幕上时把它瞬移回家\"") + "}");
		}
	}
}
