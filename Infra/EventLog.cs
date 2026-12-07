using System;
using System.IO;
using Terraria;

namespace AiTerra
{
    // 事件的类别,决定进哪个 events/<类别>.log
    public enum Ev
    {
        Exec,       // 一步走完了没有(HIT/MISS)
        Plan,       // 挑了哪条边,或者为什么无边可挑
        Place,      // 放块结果
        Dig,        // 挖块结果
        Fail,       // 执行器自己报没进展
        Sentinel,   // 卡死救援
        Field,      // 构建场花了多久
        Goal,       // 目标换了/到了
        Craft,      // 合成
        House,      // 盖房
        Loot,       // 开箱、捡东西
        Combat,     // 战斗:开打、换目标、给导航让路、收手、挪了几格
        Misc,
    }

    // 事件层,和 DiagLog 的逐帧追踪分开:这里一件事一行,给人直接读。
    // 为什么按类别分文件:同类事件要跨时间看规律。当初卡死救援触发了 132 次,散在 132 个 runs 文件里,啥也看不出来。
    // 每条同时进 events/all.log(按时间)和 events/<类别>.log(按类别)。写盘走 LogSink 后台线程,调用方不碰磁盘。
    public static class EventLog
    {
        // 解析好的路径整体换,ResetPaths 时丢掉。Folder 为空串表示日志目录不可用、什么都不写
        sealed class Paths
        {
            public string Folder = "";
            public string Timeline;
            public string[] PerKind;
        }

        static readonly string[] _tags = Array.ConvertAll(Enum.GetNames(typeof(Ev)), n => n.ToLowerInvariant());
        static volatile Paths _paths;

        internal static void ResetPaths() => _paths = null;

        static Paths Current => _paths ??= Build();

        static Paths Build()
        {
            string root = null;
            try { root = LogRoot.Dir; } catch { }
            if (string.IsNullOrEmpty(root)) return new Paths();
            string folder = Path.Combine(root, "events");
            return new Paths
            {
                Folder = folder,
                Timeline = Path.Combine(folder, "all.log"),
                PerKind = Array.ConvertAll(_tags, t => Path.Combine(folder, t + ".log")),
            };
        }

        static string Tag(Ev e) => (uint)e < (uint)_tags.Length ? _tags[(int)e] : e.ToString().ToLowerInvariant();

        // agent 需要知道的类别(卡住、没进展、目标变化、合成/盖房/开箱/战斗)顺带推进事件流,同类一秒最多一条。
        // exec/plan/place/dig 这种逐边的太碎,只进文件
        static bool PushesToAgent(Ev e) => e switch
        {
            Ev.Sentinel or Ev.Fail or Ev.Goal or Ev.Craft or Ev.House or Ev.Loot or Ev.Combat => true,
            _ => false,
        };

        public static void W(Ev e, string msg)
        {
            var at = Current;
            if (at.Folder.Length == 0) return;
            string tag = Tag(e);
            try
            {
                string line = Main.GameUpdateCount + " [" + tag + "] " + msg + "\n";
                LogSink.Append(at.Timeline, line);
                string own = (uint)e < (uint)at.PerKind.Length ? at.PerKind[(int)e] : Path.Combine(at.Folder, tag + ".log");
                LogSink.Append(own, line);
            }
            catch { }
            if (!PushesToAgent(e)) return;
            try { EventBus.Forward("log_" + tag, msg); } catch { }
        }

        // 删掉 events/ 下所有 .log。排在已经入队的行后面执行,所以清之前记的不会在清之后冒出来
        public static void Clear()
        {
            var at = Current;
            if (at.Folder.Length > 0) LogSink.DeleteLogs(at.Folder);
        }
    }
}
