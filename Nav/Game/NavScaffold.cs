using System.Collections.Generic;
using System.Text;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra.Nav.Game
{
    // 【导航垫的方块记账】(11-26 树屋群实战)。导航走不通时会自己搭柱子、搭小桥(PillarUp / Bridge / PlaceJump),搭完就留在那儿:
    // 那次关掉翅膀做行走测试,一段路被树叶挡了头,导航合了 102 块木平台,在桥下搭了 7 格柱子 + 19 格桥,留下 27 块;
    // 施工期间垫的 1 块也没清(平台不算"实心块")。它们不在设计稿的格子里,验收看不见,得自己拿 /tile_dump 一格一格找。
    // 现在:导航每放上一块就记一笔(哪格、放的什么、哪一帧、哪一趟);
    //   · 设计稿施工收工时把工地附近的、和这次施工期间垫的都拆掉(TemplateBuild 的"清施工垫的方块"那一步);
    //   · /design_verify 把工地附近还立着的报出来;
    //   · /nav_scaffold 随时看、随时拆({"clean":true})。
    // 平时赶路垫的不自动拆:直播里的机器人回头还要走那条路,拆不拆由调用方定。
    // 只记方块和平台;绳子是路不是垫脚,不记。账只在这一局里(退出世界就没了)。
    public static class NavScaffold
    {
        public readonly record struct Entry(int X, int Y, int Type, int Style, uint Tick, int Job);

        static readonly object _gate = new();
        static readonly Dictionary<(int, int), Entry> _placed = new();
        static readonly Dictionary<(int, int), (int Type, uint Until, int Job)> _pending = new();
        const int PendingTicks = 240;

        static int StyleAt(Tile t) => TileID.Sets.Platforms[t.TileType] ? t.TileFrameY / 18 : 0;

        // NavRunner.UseHand:导航正要往这格放手上这件东西。这格现在空着(或者只有草、藤这类一碰就掉的)才盯
        internal static void Watch(int x, int y, Item item, int job)
        {
            if (item == null || item.IsAir || item.createTile < 0 || Main.tileRope[item.createTile]) return;
            if (!WorldGen.InWorld(x, y, 2)) return;
            var t = Main.tile[x, y];
            if (t.HasTile && !Main.tileCut[t.TileType]) return;
            lock (_gate) _pending[(x, y)] = (item.createTile, Main.GameUpdateCount + PendingTicks, job);
        }

        static bool StillThere(in Entry e)
        {
            if (!WorldGen.InWorld(e.X, e.Y, 2)) return false;
            var t = Main.tile[e.X, e.Y];
            return t.HasTile && t.TileType == e.Type && StyleAt(t) == e.Style;
        }

        // 还立着的(那格还是当时放的那种东西)。已经不在的顺手销账。主线程上调
        public static List<Entry> Standing(Rectangle? area = null)
        {
            var list = new List<Entry>();
            lock (_gate)
            {
                List<(int, int)> gone = null;
                foreach (var e in _placed.Values)
                {
                    if (!StillThere(e)) { (gone ??= new()).Add((e.X, e.Y)); continue; }
                    if (area is { } a && !a.Contains(e.X, e.Y)) continue;
                    list.Add(e);
                }
                if (gone != null) foreach (var k in gone) _placed.Remove(k);
            }
            list.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
            return list;
        }

        // 不拆、只销账(这些垫块想留着当路)
        public static int Forget(Rectangle? area = null)
        {
            lock (_gate)
            {
                if (area == null) { int all = _placed.Count; _placed.Clear(); return all; }
                var drop = new List<(int, int)>();
                foreach (var e in _placed.Values) if (area.Value.Contains(e.X, e.Y)) drop.Add((e.X, e.Y));
                foreach (var k in drop) _placed.Remove(k);
                return drop.Count;
            }
        }

        internal static void Reset()
        {
            lock (_gate) { _placed.Clear(); _pending.Clear(); }
            _cleaning = false; _busy = false; _queue = null;
        }

        // ---- 拆 ----
        static List<(int x, int y)> _queue;
        static (int x, int y) _current;
        static bool _cleaning, _busy;
        static int _total, _removed, _failed;
        static string _lastFail = "";
        public static bool Cleaning => _cleaning;

        // 一格一格拆(Harvest 挖指定的一格,够不着自己走过去;拆下来的照常捡回来)。主线程上调
        public static bool StartClean(Rectangle? area, out string why)
        {
            why = "";
            if (TemplateBuild.IsRunning) { why = "施工器正在盖东西:收工时它自己会拆工地附近的和这次垫的"; return false; }
            if (Harvest.IsRunning && !_busy) { why = "正在挖别的东西(/harvest_status),等它完了再来"; return false; }
            _queue = Standing(area).ConvertAll(e => (e.X, e.Y));
            _total = _queue.Count; _removed = 0; _failed = 0; _lastFail = ""; _busy = false;
            _cleaning = _total > 0;
            if (_cleaning) DiagLog.Write($"[navscaffold] 开始拆导航垫的 {_total} 格");
            return true;
        }

        public static void StopClean()
        {
            if (_cleaning && _busy) Harvest.Stop("外部叫停");
            _cleaning = false; _busy = false; _queue = null;
        }

        internal static void Tick()
        {
            if (_pending.Count > 0)
                lock (_gate)
                {
                    List<(int, int)> drop = null;
                    foreach (var kv in _pending)
                    {
                        var t = Main.tile[kv.Key.Item1, kv.Key.Item2];
                        if (t.HasTile && t.TileType == kv.Value.Type)
                        {
                            _placed[kv.Key] = new Entry(kv.Key.Item1, kv.Key.Item2, t.TileType, StyleAt(t), Main.GameUpdateCount, kv.Value.Job);
                            (drop ??= new()).Add(kv.Key);
                        }
                        else if (Main.GameUpdateCount > kv.Value.Until) (drop ??= new()).Add(kv.Key);
                    }
                    if (drop != null) foreach (var k in drop) _pending.Remove(k);
                }
            if (!_cleaning) return;
            if (_busy)
            {
                if (Harvest.IsRunning) return;
                _busy = false;
                bool there;
                lock (_gate) there = _placed.TryGetValue(_current, out var e) && StillThere(e);
                if (there) { _failed++; _lastFail = $"({_current.x},{_current.y}) {Harvest.Outcome} {Harvest.Reason}"; }
                else { _removed++; lock (_gate) _placed.Remove(_current); }
            }
            while (_queue != null && _queue.Count > 0)
            {
                var next = _queue[0];
                _queue.RemoveAt(0);
                bool there;
                lock (_gate) there = _placed.TryGetValue(next, out var e) && StillThere(e);
                if (!there) { _removed++; continue; }   // 已经不在了
                if (Harvest.StartTile(next.x, next.y, out string why, force: true)) { _current = next; _busy = true; return; }
                _failed++; _lastFail = $"({next.x},{next.y}) {why}";
            }
            _cleaning = false;
            DiagLog.Write($"[navscaffold] 拆完:拆掉 {_removed} 格,没拆成 {_failed} 格 {_lastFail}");
        }

        // 主线程上调
        public static string StatusJson(Rectangle? area = null, int max = 80)
        {
            var list = Standing(area);
            var sb = new StringBuilder("{\"ok\":true,\"standing\":").Append(list.Count).Append(",\"cells\":[");
            for (int i = 0; i < list.Count && i < max; i++)
            {
                var e = list[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"at\":[").Append(e.X).Append(',').Append(e.Y).Append("],\"what\":\"").Append(TemplateBuild.TileLabel(e.X, e.Y))
                    .Append("\",\"tile\":").Append(e.Type).Append(",\"nav\":").Append(e.Job).Append(",\"seconds_ago\":").Append((Main.GameUpdateCount - e.Tick) / 60).Append('}');
            }
            sb.Append(']');
            if (list.Count > max) sb.Append(",\"more\":").Append(list.Count - max);
            sb.Append(",\"cleaning\":").Append(_cleaning ? "true" : "false");
            if (_cleaning || _total > 0)
                sb.Append(",\"clean\":{\"total\":").Append(_total).Append(",\"removed\":").Append(_removed).Append(",\"failed\":").Append(_failed)
                    .Append(",\"left\":").Append((_queue?.Count ?? 0) + (_busy ? 1 : 0)).Append(",\"last_fail\":\"").Append(_lastFail.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\"}");
            sb.Append(",\"note\":\"导航走不通时自己垫的方块和平台里还立着的(只记这一局的,绳子不算)。{\\\"clean\\\":true} 一格一格拆掉并捡回来,")
                .Append("{\\\"forget\\\":true} 不拆只销账;都可以带 x0,y0,x1,y1 只管一块。设计稿施工收工时会自己拆工地附近的\"}");
            return sb.ToString();
        }
    }

    public sealed class NavScaffoldSystem : ModSystem
    {
        public override void PostUpdateEverything() => NavScaffold.Tick();
        public override void OnWorldUnload() => NavScaffold.Reset();
    }
}
