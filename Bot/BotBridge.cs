using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Microsoft.Xna.Framework;
using Newtonsoft.Json.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

// 原 TerrariaBotMod(作者 NekoNja&鱼在试),11-12 合并进 Ai terra(当时内部名 TerraBlind,11-29 改为 AiTerra)。
// 原来两个 mod 互不引用、靠反射找对方的类,合并后都改成直接调用。
namespace AiTerra.Bot
{    /// <summary>
    /// TCP 桥接：127.0.0.1:7777。
    /// 外部 Python 负责决策；模组只做两件事：导出状态、应用输入/指令。
    /// 断连 2 秒自动松开所有按键（安全底线）：方向键/跳/使用只认 input 指令，2 秒没有新的 input 就不再写。
    /// </summary>
    public class BotBridge : ModSystem
    {
        // 旧的 TerrariaBotMod 也开着就整块让给它:两边都开 7777 会抢端口,憋气反射也会跑两份
        public static bool Enabled => !ModLoader.HasMod("TerrariaBotMod");

        // 专用服务器上没有本地玩家,桥没用,还会在服务器开 7777 之前把端口占掉
        public override bool IsLoadingEnabled(Mod mod) => Enabled && !Main.dedServ;

        // 默认 7777。同机开两个客户端联机时,两个都要开这个桥,Terraria 服务器默认也用 7777:
        // 给每个进程设环境变量 AITERRA_BOT_PORT(旧名 TERRABLIND_BOT_PORT 也认)(和 HTTP 端口的 TERRABLIND_HTTP_PORT 一样的用法)
        public static readonly int Port =
            int.TryParse(EnvVar.Get("BOT_PORT"), out int p) && p > 1024 && p < 65536 ? p : 7777;

        public static readonly ConcurrentQueue<string> Inbox = new ConcurrentQueue<string>();
        public static readonly ConcurrentQueue<string> Outbox = new ConcurrentQueue<string>();
        public static long LastRecvTicks;
        private const int MaxQueued = 20;          // 最多攒 1 秒的 state
        private static volatile bool _hasClient;

        private static TcpListener _listener;
        private static TcpClient _client;
        private static NetworkStream _stream;
        private static Thread _thread;
        private static volatile bool _running;
        private static Mod _mod;

        public override void Load()
        {
            _mod = Mod;
            _running = true;
            _thread = new Thread(ServerLoop) { IsBackground = true, Name = "TerrariaBotBridge" };
            _thread.Start();
        }

        // 核对 BotPlayer 排在最后(SetControls 以它为准)
        public override void PostSetupContent()
        {
            var names = new List<string>();
            foreach (var mp in ModContent.GetContent<ModPlayer>())
                if (mp.Mod == Mod) names.Add(mp.Name);
            Mod.Logger.Info("[bot] ModPlayer 顺序: " + string.Join(", ", names));
        }

        public override void Unload()
        {
            _running = false;
            try { _client?.Close(); } catch { }
            try { _listener?.Stop(); } catch { }
            _thread = null;
            _mod = null;
        }

        private static void ServerLoop()
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, Port);
                _listener.Start();
                _mod.Logger.Info("[BotBridge] listening on 127.0.0.1:" + Port);

                while (_running)
                {
                    TcpClient client;
                    try
                    {
                        client = _listener.AcceptTcpClient();
                    }
                    catch (Exception)
                    {
                        break;
                    }

                    client.NoDelay = true;
                    var stream = client.GetStream();
                    _mod.Logger.Info("[BotBridge] client connected");
                    // 连上之前的 state 全是旧的，不发
                    while (Outbox.TryDequeue(out _)) { }
                    _hasClient = true;

                    var buf = new byte[16384];
                    var sb = new StringBuilder();

                    try
                    {
                        while (_running)
                        {
                            // 先读后写：客户端发完命令就断开时，写会抛异常，先写的话命令还没读就丢了
                            if (stream.DataAvailable)
                            {
                                int n = stream.Read(buf, 0, buf.Length);
                                if (n <= 0) break;
                                sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                                var all = sb.ToString();
                                int idx;
                                while ((idx = all.IndexOf('\n')) >= 0)
                                {
                                    var line = all.Substring(0, idx).Trim();
                                    all = all.Substring(idx + 1);
                                    if (line.Length > 0)
                                    {
                                        Inbox.Enqueue(line);
                                        LastRecvTicks = Environment.TickCount64;
                                    }
                                }
                                sb.Clear();
                                sb.Append(all);
                            }
                            else
                            {
                                Thread.Sleep(4);
                            }

                            while (Outbox.TryDequeue(out var msg))
                            {
                                var bytes = Encoding.UTF8.GetBytes(msg + "\n");
                                stream.Write(bytes, 0, bytes.Length);
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // 客户端断开 / 写失败，回到 accept 等待新连接
                    }
                    finally
                    {
                        _hasClient = false;
                        _mod.Logger.Info("[BotBridge] client disconnected");
                        try { client.Close(); } catch { }
                    }
                }
            }
            catch (Exception e)
            {
                _mod?.Logger.Error("[BotBridge] " + e);
            }
        }

        public static void Send(string json)
        {
            // 没人连着就不攒。以前一直攒、不设上限，连上时先灌过去十几分钟的旧 state（实测 97MB），
            // 写完才读命令，发完就断的客户端命令全丢
            if (!_hasClient) return;
            Outbox.Enqueue(json);
            while (Outbox.Count > MaxQueued && Outbox.TryDequeue(out _)) { }
        }
    }
}
