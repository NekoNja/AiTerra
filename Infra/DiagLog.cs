using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Terraria;

namespace AiTerra
{
    // 日志文件唯一的落盘出口。别处(大多在游戏线程上)只管把文字丢进队列,磁盘只由这里的后台线程碰。
    // 为什么:早年每写一行就开-写-关一次文件,一次 A* 打一千多行就让游戏线程卡 1~3 秒,
    // 平整地形那次一帧六千多行,窗口直接"未响应"。现在后台每 100ms 收一批,同一文件的行拼成一段一次写完。
    // 代价:游戏崩掉时最后不到 100ms 的日志会丢。
    internal static class LogSink
    {
        enum Kind : byte { Append, Overwrite, DeleteLogs }

        readonly struct Job
        {
            public readonly Kind What;
            public readonly string Target;
            public readonly string Body;
            public Job(Kind what, string target, string body) { What = what; Target = target; Body = body; }
        }

        const int Backlog = 200_000;   // 积压上限。磁盘追不上时宁可丢新行(记个数),也不能让内存一直涨
        const int TickMs = 100;

        static readonly ConcurrentQueue<Job> _jobs = new();
        static readonly object _spawnGate = new();
        static int _waiting, _lost;
        static Thread _worker;

        // 下面两个只有后台线程用
        static readonly HashSet<string> _knownDirs = new(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, StringBuilder> _batch = new(StringComparer.Ordinal);

        public static void Append(string file, string text) => Push(new Job(Kind.Append, file, text), mayDrop: true);
        public static void Overwrite(string file, string text) => Push(new Job(Kind.Overwrite, file, text), mayDrop: false);
        public static void DeleteLogs(string dir) => Push(new Job(Kind.DeleteLogs, dir, null), mayDrop: false);

        static void Push(Job job, bool mayDrop)
        {
            int depth = Interlocked.Increment(ref _waiting);
            if (mayDrop && depth > Backlog)
            {
                Interlocked.Decrement(ref _waiting);
                Interlocked.Increment(ref _lost);
                return;
            }
            _jobs.Enqueue(job);
            if (Volatile.Read(ref _worker) != null) return;
            lock (_spawnGate)
            {
                if (_worker != null) return;
                var t = new Thread(Loop) { IsBackground = true, Name = "AiTerraDiagLog" };
                t.Start();
                Volatile.Write(ref _worker, t);
            }
        }

        static void Loop()
        {
            for (;;)
            {
                try
                {
                    Thread.Sleep(TickMs);
                    Pump();
                }
                catch { }
            }
        }

        // 按入队顺序处理。追加类先按文件攒着;遇到覆盖/清空这种得讲先后的操作,先把攒的写掉再做它
        static void Pump()
        {
            while (_jobs.TryDequeue(out var job))
            {
                Interlocked.Decrement(ref _waiting);
                if (job.What == Kind.Append)
                {
                    if (!_batch.TryGetValue(job.Target, out var sb)) _batch[job.Target] = sb = new StringBuilder();
                    sb.Append(job.Body);
                    continue;
                }
                FlushBatch();
                try
                {
                    if (job.What == Kind.Overwrite) { MakeDirFor(job.Target); File.WriteAllText(job.Target, job.Body ?? ""); }
                    else if (Directory.Exists(job.Target))
                        foreach (string f in Directory.GetFiles(job.Target, "*.log")) File.Delete(f);
                }
                catch { }
            }
            FlushBatch();
        }

        static void FlushBatch()
        {
            if (_batch.Count == 0) return;
            int lost = Interlocked.Exchange(ref _lost, 0);
            foreach (var (file, sb) in _batch)
            {
                // 丢行的提示只挂在这一批的第一个文件末尾
                if (lost > 0) { sb.Append("[diaglog] 写盘跟不上,丢了 ").Append(lost).Append(" 行\n"); lost = 0; }
                try { MakeDirFor(file); File.AppendAllText(file, sb.ToString()); } catch { }
            }
            _batch.Clear();
        }

        static void MakeDirFor(string file)
        {
            string dir = Path.GetDirectoryName(file);
            if (string.IsNullOrEmpty(dir) || _knownDirs.Contains(dir)) return;
            Directory.CreateDirectory(dir);
            _knownDirs.Add(dir);
        }
    }

    // 诊断日志:AiTerraLogs/<这一局>/jump_trace.log(逐行文字)、nav_events.jsonl(结构化事件)、
    // runs/(单次执行的独立文件)、debug_reports/(出事时的快照)。
    // 两条铁律:写日志永远不抛异常(热路径上每帧都在调,日志坏了不能把走位/战斗带崩);永远不在调用线程上碰磁盘。
    public static class DiagLog
    {
        // 逐帧追踪默认关。候选表/邻居/分段一行几千字,开着的时候真正的事件被淹没(一份 8370 行的日志里 5000 行是它)。
        // 追具体 bug 时用 /trace 打开;EventLog 不受它影响
        public static bool Trace = false;

        // 这一局日志落在哪。不可变对象整体换,读的一方不用加锁
        sealed class Layout
        {
            public string Root, TraceFile, EventsFile, RunsDir;
            public bool Usable => Root != null;
        }

        static volatile Layout _layout;
        static volatile string _runFile;   // 非空时 Write 改写进这个单次执行文件
        static readonly HashSet<string> _takenRuns = new(StringComparer.OrdinalIgnoreCase);

        const int RecentCap = 1800;
        static readonly Queue<string> _recentEvents = new();

        static Layout Where => _layout ??= Resolve();

        static Layout Resolve()
        {
            string root = null;
            try { root = LogRoot.Dir; } catch { }
            if (string.IsNullOrEmpty(root)) return new Layout();
            return new Layout
            {
                Root = root,
                TraceFile = Path.Combine(root, "jump_trace.log"),
                EventsFile = Path.Combine(root, "nav_events.jsonl"),
                RunsDir = Path.Combine(root, "runs"),
            };
        }

        // LogRoot 换了目录就要忘掉旧路径,不然第二局还往第一局的文件里写
        internal static void ResetPaths()
        {
            _layout = null;
            _runFile = null;
        }

        public static void Write(string msg)
        {
            try
            {
                string file = _runFile ?? Where.TraceFile;
                if (file == null) return;
                LogSink.Append(file, Main.GameUpdateCount.ToString(CultureInfo.InvariantCulture) + " " + msg + "\n");
            }
            catch { }
        }

        // 高频逐帧诊断用。关着时只是一次布尔判断;但调用处的字符串插值照样会拼,热点处请自己先判 DiagLog.Trace
        public static void Trc(string msg)
        {
            if (Trace) Write(msg);
        }

        public static void JumpTrace(string msg) => Write(msg);

        // 开一个单次执行的文件 runs/<name>.log,之后的 Write 都进它,直到下一次 StartRun 或 EndRun。
        // name 由调用方拼(如 "sx_sy__gx_gy");同名的依次加 _2、_3。返回最终路径,日志目录不可用时返回 null
        public static string StartRun(string name)
        {
            try
            {
                var at = Where;
                if (!at.Usable) { _runFile = null; return null; }
                string chosen;
                lock (_takenRuns)
                {
                    chosen = Path.Combine(at.RunsDir, name + ".log");
                    int n = 1;
                    while (!_takenRuns.Add(chosen)) chosen = Path.Combine(at.RunsDir, $"{name}_{++n}.log");
                }
                LogSink.Overwrite(chosen, "");
                _runFile = chosen;
                return chosen;
            }
            catch
            {
                _runFile = null;
                return null;
            }
        }

        public static void EndRun() => _runFile = null;

        // 结构化事件:落盘一份,内存里留最近 1800 条给调试报告用
        public static void WriteEvent(string json)
        {
            try
            {
                string file = Where.EventsFile;
                if (file == null) return;
                lock (_recentEvents)
                {
                    if (_recentEvents.Count >= RecentCap) _recentEvents.Dequeue();
                    _recentEvents.Enqueue(json);
                }
                LogSink.Append(file, json + "\n");
            }
            catch { }
        }

        // 最近的 maxEvents 条事件,旧的在前
        public static List<string> FlushWindow(int maxEvents = 1200)
        {
            lock (_recentEvents)
            {
                int want = Math.Max(1, maxEvents);
                return _recentEvents.Skip(Math.Max(0, _recentEvents.Count - want)).ToList();
            }
        }

        public static string BuildReportDir()
        {
            var at = Where;
            return at.Usable ? Path.Combine(at.Root, "debug_reports") : "";
        }

        // 出事时拍一张:触发者/原因、之前的事件窗口、人物位置速度、寻路状态。文件名 <帧号>_<触发者>.json
        public static void WriteDebugReport(string triggeredBy, string triggerReason)
        {
            string dir = BuildReportDir();
            if (dir.Length == 0) return;
            try
            {
                uint tick = Main.GameUpdateCount;
                string json = ReportJson(tick, triggeredBy, triggerReason);
                string file = Path.Combine(dir, $"{tick}_{triggeredBy}.json");
                LogSink.Overwrite(file, json);
                Write("[debug] report written: " + file);
            }
            catch { }
        }

        static string ReportJson(uint tick, string by, string reason)
        {
            static string Esc(string s) => HttpServerSystem.JsonEscPublic(s ?? "");
            static string Num(float f) => f.ToString("0.##", CultureInfo.InvariantCulture);

            int tileX = 0, tileY = 0;
            float velX = 0f, velY = 0f;
            var me = Main.LocalPlayer;
            if (me != null)
            {
                // 格坐标口径:身体中线、脚底
                tileX = (int)((me.position.X + me.width * 0.5f) / 16f);
                tileY = (int)((me.position.Y + me.height) / 16f);
                velX = me.velocity.X;
                velY = me.velocity.Y;
            }
            string navState = Nav.Game.NavRunner.IsActive ? "running" : "idle";

            var o = new StringBuilder(4096);
            o.Append("{\"triggered_by\":{")
             .Append("\"reason\":\"").Append(Esc(reason)).Append("\",")
             .Append("\"triggered_by\":\"").Append(Esc(by)).Append("\",")
             .Append("\"tick\":").Append(tick).Append('}');
            o.Append(",\"pre_window\":[").AppendJoin(',', FlushWindow(300)).Append(']');
            o.Append(",\"state\":{")
             .Append($"\"px\":{tileX},\"py\":{tileY},\"vx\":{Num(velX)},\"vy\":{Num(velY)}")
             .Append(",\"nav_state\":\"").Append(navState).Append('"')
             .Append(",\"fail_reason\":\"").Append(Esc(RecedingNav.LastStop)).Append('"')
             .Append("}}");
            return o.ToString();
        }
    }
}
