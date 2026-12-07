using System;
using System.IO;
using System.Threading;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader;

namespace AiTerra;

// 【专用服务器存世界】(11-12 主播:同机联机直播,服务器要能存盘)。
// 原版专用服务器只有在它自己的控制台里打 save / exit 才存;start-mp.ps1 拿不到那个控制台,关的时候只能结束进程。
// 这里两条路:
//   1. 定时:每 10 分钟存一次(世界里有人才存)。
//   2. 请求文件:服务器存档目录(-tmlsavedirectory)里出现 tb_save.request 就存,存完写 tb_save.done(内容是时间和结果)。
//      start-mp.ps1 -Save 只存;-Stop 先存、等 done 再结束进程。
// 【用后台计时线程,不用 PostUpdateEverything】:没人在线时服务器不跑世界更新(11-12 实测请求文件放了 60 秒没人理)。
// 原版控制台的 save 命令也是在控制台输入线程里直接调 WorldFile.SaveWorld(),同一个用法;加锁防止定时和请求撞在一起
public class ServerSave : ModSystem
{
	const int AutoSaveMs = 10 * 60 * 1000;
	const string RequestFile = "tb_save.request";
	const string DoneFile = "tb_save.done";

	static Timer _timer;
	static readonly object _lock = new();
	static DateTime _lastAuto = DateTime.Now;

	public override void OnWorldLoad()
	{
		if (!Main.dedServ) return;
		_lastAuto = DateTime.Now;
		_timer?.Dispose();
		_timer = new Timer(_ => Tick(), null, 1000, 1000);
		Mod.Logger.Info("[server_save] watching " + Path.Combine(Main.SavePath, RequestFile) + ", auto every 10 min");
	}

	public override void OnWorldUnload() { _timer?.Dispose(); _timer = null; }
	public override void Unload() { _timer?.Dispose(); _timer = null; }

	static void Tick()
	{
		try
		{
			if (Main.ActiveWorldFileData == null) return;
			string req = Path.Combine(Main.SavePath, RequestFile);
			if (File.Exists(req))
			{
				try { File.Delete(req); } catch { }
				Save("request");
			}
			else if ((DateTime.Now - _lastAuto).TotalMilliseconds >= AutoSaveMs)
			{
				_lastAuto = DateTime.Now;
				if (AnyPlayer()) Save("auto");
			}
		}
		catch (Exception e) { ModContent.GetInstance<AiTerra>()?.Logger.Error("[server_save] tick " + e); }
	}

	static bool AnyPlayer()
	{
		for (int i = 0; i < Main.maxPlayers; i++)
			if (Main.player[i] != null && Main.player[i].active) return true;
		return false;
	}

	static void Save(string why)
	{
		if (!Monitor.TryEnter(_lock)) return;
		string result;
		var t0 = DateTime.Now;
		try
		{
			WorldFile.SaveWorld();
			result = $"ok {why} {(DateTime.Now - t0).TotalSeconds:0.0}s {Main.ActiveWorldFileData?.Path}";
			ModContent.GetInstance<AiTerra>()?.Logger.Info("[server_save] " + result);
			Console.WriteLine("[Ai terra] world saved (" + why + ")");
		}
		catch (Exception e)
		{
			result = "fail " + why + " " + e.Message;
			ModContent.GetInstance<AiTerra>()?.Logger.Error("[server_save] " + e);
		}
		finally { Monitor.Exit(_lock); }
		try { File.WriteAllText(Path.Combine(Main.SavePath, DoneFile), DateTime.Now.ToString("s") + " " + result); } catch { }
	}
}
