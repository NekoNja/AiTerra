using System;
using System.IO;
using Terraria;
using Terraria.ModLoader;

namespace AiTerra
{
	// 日志根目录:<存档目录>/AiTerraLogs/。每进一次世界开一个 MMdd_HHmmss 子目录,这一局所有日志都进去。
	// 为什么:以前所有局都往同名文件里追加,而帧号每次进世界从 0 数,分不清哪段是哪局,读一次日志先得猜几分钟。
	// AiTerraLogs/latest.txt 里存着当前这局子目录的绝对路径,读日志的脚本先读它。
	public static class LogRoot
	{
		const string RootName = "AiTerraLogs";
		const string PointerName = "latest.txt";

		static string _session;
		static bool _legacyLinkHandled;

		// 跨平台:根目录只从 Main.SavePath 推,绝不自己拼绝对路径
		public static string Root => Path.Combine(Main.SavePath, RootName);

		// 第一次用到时才建。建不了就是空串,各日志见空串就不写
		public static string Dir => _session ??= OpenSession();

		static string OpenSession()
		{
			try
			{
				string root = Root;
				string folder = Path.Combine(root, DateTime.Now.ToString("MMdd_HHmmss"));
				Directory.CreateDirectory(folder);
				UpdatePointer(root, folder);
				return folder;
			}
			catch
			{
				return "";
			}
		}

		// 只写 latest.txt,不建软链:Windows 上软链要么没权限建,要么旧链删不掉(每次进世界都"拒绝访问"),
		// 失败还会被 tML 记成带堆栈的静默异常,看着像打断了走位。
		// 先写 .tmp 再整个换过去,读的一方不会读到半截路径。这里怎么失败都不能影响游戏
		static void UpdatePointer(string root, string folder)
		{
			string pointer = Path.Combine(root, PointerName);
			try
			{
				string staging = pointer + ".tmp";
				File.WriteAllText(staging, folder);
				File.Move(staging, pointer, overwrite: true);
			}
			catch
			{
				try { File.WriteAllText(pointer, folder); } catch { }
			}

			if (_legacyLinkHandled) return;
			_legacyLinkHandled = true;
			RemoveLegacyLink(Path.Combine(root, "latest"));
		}

		// 老版本留下过一个叫 latest 的目录软链,指向旧目录,会把人带去读旧日志。
		// 只删软链本身(目录链接得按目录删,当文件删会拒绝访问),真目录不碰,删不掉就算了
		static void RemoveLegacyLink(string path)
		{
			try
			{
				var info = new DirectoryInfo(path);
				if (!info.Exists || info.LinkTarget == null) return;
				Directory.Delete(path, recursive: false);
			}
			catch { }
		}

		// 换世界/重进:下次取 Dir 开新目录,各日志也忘掉缓存的路径
		public static void NewSession()
		{
			_session = null;
			DiagLog.ResetPaths();
			EventLog.ResetPaths();
		}
	}

	// 模组不会因为退出世界而重载,不在进世界时换目录的话,第二局会接着写第一局的目录
	public class LogRootSystem : ModSystem
	{
		public override void OnWorldLoad() => LogRoot.NewSession();

		// 战斗录像:退出世界或卸载时把正在录的那场收尾
		public override void OnWorldUnload() => FightRecorder.End("退出世界");

		public override void Unload() => FightRecorder.Unload();
	}
}
