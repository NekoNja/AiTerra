using System.IO;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AiTerra;

// 【联机时蓝图和兴趣点放在服务器上】(11-12 主播:两个 AI 建同一座战斗平台/地狱直通车)。
// 单机时 Blueprints(工地)和 Poi(兴趣点:地狱直通车井口、录的点)跟世界存。联机时世界在服务器上,
// 客户端的 SaveWorldData/LoadWorldData 不跑:重开游戏就忘了没建完的场地和井口,两个人也互相看不见对方的工地。
//   客户端进世界 → 向服务器要一份(REQ),没回就每 5 秒再要;收到(STATE)之前不往上推,免得空列表把服务器的冲掉。
//   客户端自己的变了(每秒比一次签名)→ 整份推给服务器(PUSH)。
//   服务器收到 PUSH → 换成这份(随世界存档)→ 转给其他客户端(STATE)。后推的覆盖先推的,一两秒内两边同时改才会丢一边。
//   客户端收到 STATE → 蓝图按工地保留原对象合并(Blueprints.ApplySync),兴趣点整份换;记下签名,不当成自己的改动再推回去。
public class WorldSync : ModSystem
{
	public const byte Push = 201, State = 202, Req = 203;

	static bool _got;
	static string _sig = "";
	static int _reqTimer;

	public override void OnWorldLoad() { _got = false; _sig = ""; _reqTimer = 0; }
	public override void OnWorldUnload() => OnWorldLoad();

	static string Sig() => Blueprints.Sig() + "|" + Poi.Sig();

	static TagCompound Pack()
	{
		var tag = new TagCompound();
		Blueprints.Save(tag);
		Poi.Save(tag);
		return tag;
	}

	static void Send(byte kind, TagCompound tag, int to = -1, int ignore = -1)
	{
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(kind);
		if (tag != null)
		{
			using var ms = new MemoryStream();
			TagIO.ToStream(tag, ms);
			var bytes = ms.ToArray();
			pk.Write(bytes.Length);
			pk.Write(bytes);
		}
		pk.Send(to, ignore);
	}

	static TagCompound ReadTag(BinaryReader r)
	{
		int n = r.ReadInt32();
		var bytes = r.ReadBytes(n);
		using var ms = new MemoryStream(bytes);
		return TagIO.FromStream(ms);
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.LocalPlayer == null || !Main.LocalPlayer.active) return;
		if (!_got)
		{
			if (_reqTimer-- <= 0) { Send(Req, null); _reqTimer = 300; }
			return;
		}
		if (Main.GameUpdateCount % 60 != 0) return;
		string s = Sig();
		if (s == _sig) return;
		_sig = s;
		Send(Push, Pack());
		DiagLog.Write("[world-sync] 推给服务器:蓝图/兴趣点变了");
	}

	public static void Receive(byte kind, BinaryReader r, int sender)
	{
		if (Main.netMode == NetmodeID.Server)
		{
			if (kind == Req) { Send(State, Pack(), sender); return; }
			if (kind != Push) return;
			var tag = ReadTag(r);
			Blueprints.Load(tag);
			Poi.Load(tag);
			Send(State, tag, -1, sender);
			ModContent.GetInstance<AiTerra>().Logger.Info($"[world-sync] 玩家{sender} 推来蓝图/兴趣点,已存并转发");
			return;
		}
		if (kind != State) return;
		var st = ReadTag(r);
		Blueprints.ApplySync(st);
		Poi.Load(st);
		_got = true;
		_sig = Sig();
		DiagLog.Write("[world-sync] 收到服务器的蓝图/兴趣点");
	}
}
