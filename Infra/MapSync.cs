using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【联机全图同步】(11-17 主播:"有什么办法可以把全图都同步了吗")。原版联机服务器只把玩家附近的区块(200×150 格)发给客户端,
	// 远处在客户端是空白,寻路只能按"没同步"去猜(估地面线放航点、走近了才发现是座山/湖,挖进去、重算)。
	// 客户端进服后发一个请求(212),服务器把全图区块每帧发 PerTick 块(原版 NetMessage.SendSection:发过的跳过、自己记"已发"),
	// 发完一行补一次 TileFrameSection(11)让客户端把这几块的方块外形算好。中等世界 384 块,几秒钟发完,本机几 MB。
	// 只填地形,小地图迷雾不受影响。/map_sync 手动触发或看进度
	public class MapSync : ModSystem
	{
		public const byte Pk = 212;
		const int PerTick = 3;
		public static bool AutoOnJoin = true;

		// 服务器:每个客户端还要发的区块
		static readonly Dictionary<int, Queue<(int X, int Y)>> _queues = new();
		static readonly Dictionary<int, int> _total = new();

		// 包 212 第二个字节分种类(12-03 加):0 = 客户端要全图;1 = 服务器告诉客户端"陨石落在 (x,y)"(Actions/Meteor.cs,前面已经把那一片区块重发过了)
		public const byte SubRequest = 0, SubMeteor = 1;

		public static void Request()
		{
			if (Main.netMode != NetmodeID.MultiplayerClient) return;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk);
			pk.Write(SubRequest);
			pk.Send();
			DiagLog.Write("[mapsync] 向服务器要全图区块");
		}

		// 【服务器:把一片地方的区块整块重发给所有客户端】(12-03 修 12-02 bug 3:陨石落在 (5111,466),客户端 /meteor 报全图没有、也没有 meteor_landed)。
		// 原版服务器只给"它记着已经发过这块区块"的客户端发方块变化(RemoteClient.TileSections + SectionRange 只看方块包四个角),
		// 而服务器液体沉降(Liquid 的 panic 结算,"Settling liquids")、进困难模式时会把所有客户端的这张表清空,
		// 之后远处的变化一律不发,客户端看到的还是旧地形、自己却以为同步过了(MapSync.Progress 照样 100%)。
		// 陨石原版又只发落点 ±20 格的方块包(坑外圈到 ~31 格),所以这里不管表上怎么记,把盖住 (x0,y0)-(x1,y1) 的区块清掉标记重新整块发一遍。返回发了几块
		public static int Resend(int x0, int y0, int x1, int y1)
		{
			if (Main.netMode != NetmodeID.Server) return 0;
			int sx0 = System.Math.Clamp(Netplay.GetSectionX(System.Math.Max(0, x0)), 0, Main.maxSectionsX - 1);
			int sx1 = System.Math.Clamp(Netplay.GetSectionX(System.Math.Min(Main.maxTilesX - 1, x1)), 0, Main.maxSectionsX - 1);
			int sy0 = System.Math.Clamp(Netplay.GetSectionY(System.Math.Max(0, y0)), 0, Main.maxSectionsY - 1);
			int sy1 = System.Math.Clamp(Netplay.GetSectionY(System.Math.Min(Main.maxTilesY - 1, y1)), 0, Main.maxSectionsY - 1);
			int n = 0;
			for (int who = 0; who < Main.maxPlayers; who++)
			{
				var c = Netplay.Clients[who];
				if (c == null || !c.IsActive) continue;
				for (int x = sx0; x <= sx1; x++)
					for (int y = sy0; y <= sy1; y++)
					{
						c.TileSections[x, y] = false;   // SendSection 见到"已发过"就跳过
						NetMessage.SendSection(who, x, y);
						NetMessage.SendData(MessageID.TileFrameSection, who, -1, null, x, y, x, y);
						n++;
					}
			}
			return n;
		}

		public static void Receive(BinaryReader reader, int whoAmI)
		{
			byte sub = reader.ReadByte();
			if (sub == SubMeteor)
			{
				int mx = reader.ReadInt32(), my = reader.ReadInt32();
				if (Main.netMode == NetmodeID.MultiplayerClient) Meteor.OnServerLanded(mx, my);
				return;
			}
			if (Main.netMode != NetmodeID.Server) return;
			int sx = Main.maxSectionsX, sy = Main.maxSectionsY;
			var q = new Queue<(int, int)>();
			// 从这个玩家所在的那一行往外排:近的先到
			var p = Main.player[whoAmI];
			int px = p != null && p.active ? Netplay.GetSectionX((int)(p.Center.X / 16f)) : sx / 2;
			int py = p != null && p.active ? Netplay.GetSectionY((int)(p.Center.Y / 16f)) : sy / 2;
			var all = new List<(int X, int Y, int D)>();
			for (int x = 0; x < sx; x++)
				for (int y = 0; y < sy; y++)
					all.Add((x, y, System.Math.Abs(x - px) + System.Math.Abs(y - py)));
			all.Sort((a, b) => a.D.CompareTo(b.D));
			foreach (var s in all) q.Enqueue((s.X, s.Y));
			_queues[whoAmI] = q;
			_total[whoAmI] = q.Count;
			System.Console.WriteLine($"[AiTerra] mapsync: client {whoAmI} 要全图,{q.Count} 块");
		}

		public override void PostUpdateEverything()
		{
			if (Main.netMode != NetmodeID.Server || _queues.Count == 0) return;
			var done = new List<int>();
			foreach (var (who, q) in _queues)
			{
				var c = Netplay.Clients[who];
				if (c == null || !c.IsActive) { done.Add(who); continue; }
				int sent = 0;
				while (q.Count > 0 && sent < PerTick)
				{
					var (x, y) = q.Dequeue();
					if (c.TileSections[x, y]) continue;   // 已经有了,不算数
					NetMessage.SendSection(who, x, y);
					NetMessage.SendData(MessageID.TileFrameSection, who, -1, null, x, y, x, y);
					sent++;
				}
				if (q.Count == 0) { done.Add(who); System.Console.WriteLine($"[AiTerra] mapsync: client {who} 全图发完"); }
			}
			foreach (int w in done) _queues.Remove(w);
		}

		// 客户端:已经同步的区块比例
		public static (int Loaded, int Total) Progress()
		{
			int sx = Main.maxSectionsX, sy = Main.maxSectionsY, n = 0;
			for (int x = 0; x < sx; x++)
				for (int y = 0; y < sy; y++)
					if (Main.netMode != NetmodeID.MultiplayerClient || Main.sectionManager.SectionLoaded(x, y)) n++;
			return (n, sx * sy);
		}
	}

	// 客户端进服就要一次
	public class MapSyncPlayer : ModPlayer
	{
		public override void OnEnterWorld()
		{
			if (MapSync.AutoOnJoin && Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI == Main.myPlayer) MapSync.Request();
		}
	}
}
