using System;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;
using AiTerra.Nav.Core;

namespace AiTerra.Nav.Game
{
    // 【这一趟挖不动的格】12-02 克 K9 的小修,不动规划器本身。
    // 起因 12-01 现场 212946:丛林 (2705,1118) 去孢子,MineDown (2705,1118)->(2705,1119) 卡两次只拉黑了那条边,
    // 下一轮换成 MineForward (2705,1118)->(2704,1118) 又卡两次;日志只有 "stuck progress=0.20 idle=46",看不出在挖什么、为什么挖不动。
    // 现在挖格的边失败时,把没挖掉的那格是什么、要几镐力、身上最好几镐力、手被谁占着都写进日志,并且:
    //   · 按原版公式身上最好的镐挖不动 → 立刻标上
    //   · 同一条边失败到被拉黑(NavRunner.RepeatFailBlock)→ 也标上(再规划绕回来多半还是卡它)
    // 标上的格 NavSnapshot 当 Unbreakable(跟地牢砖、镐力不够同一类),下次规划绕开。
    // 寿命跟 NavRunner 的拉黑边一样:新一趟开始时人还在上一趟终点附近、隔得不久才沿用,否则清空。
    // 那格方块种类变了(被人挖了、换了)就自动失效
    public static class BadDigCells
    {
        readonly record struct Mark(int Type, uint Tick, string Why);

        // 只有主线程写,规划线程会读 → 写时整张换新(copy-on-write),读到哪张用哪张,不加锁
        static volatile Dictionary<(int X, int Y), Mark> _cells = new();

        public static int Count => _cells.Count;

        static bool OnMap(int x, int y) => (uint)x < (uint)Main.maxTilesX && (uint)y < (uint)Main.maxTilesY;

        public static bool Contains(int x, int y)
        {
            var table = _cells;
            if (table.Count == 0 || !table.TryGetValue((x, y), out Mark m) || !OnMap(x, y)) return false;
            Tile now = Main.tile[x, y];
            return now.HasTile && now.TileType == m.Type;
        }

        // NavRunner.NoteFailedMove 在边失败时调。failCount = 这条边本趟第几次失败;banned = 这一次刚被拉黑
        public static void OnEdgeFailed(int jobId, NavEdge edge, int failCount, bool banned, string why)
        {
            if (edge?.Edits is not { Length: > 0 } edits) return;
            if (edge.Kind == EdgeKind.MineTarget) return;   // 挖的就是目标本身:挖不动是目标的事,不标
            Player me = Main.LocalPlayer;
            if (me == null) return;
            // 施工按顺序来,只看第一格还没挖掉的 Clear(后面的还没轮到)
            foreach (var e in edits)
            {
                if (e.Kind != EditKind.Clear) continue;
                int x = e.Tile.X, y = e.Tile.Y;
                if (!OnMap(x, y) || !Main.tile[x, y].HasTile) continue;   // 已经挖掉的不是它
                Explain(jobId, edge, failCount, banned, why, me, x, y);
                return;
            }
        }

        static void Explain(int jobId, NavEdge edge, int failCount, bool banned, string why, Player me, int x, int y)
        {
            int type = Main.tile[x, y].TileType;
            string tileName = TileID.Search.ContainsId(type) ? TileID.Search.GetName(type) : type.ToString();
            int pick = Pockets.Strongest(me, it => it.pick).power;
            bool canBreak = Main.tileAxe[type] || DigTable.BreakableBy(x, y, pick);
            bool sealedWall = UnbreakableWall.At(x, y);
            string lockOwner = AxisLock.Held(Ax.Use);
            string inHand = me.HeldItem is { IsAir: false } held ? held.Name : "空手";
            string wallNote = sealedWall ? ",背后是不可破坏墙(双地牢封锁墙,原版 CanKillTile=否)"
                : WorldGen.CanKillTile(x, y) ? "" : ",原版 CanKillTile=否(上面压着东西)";
            string detail = $"({x},{y}) {tileName}[{type}] 要镐力 {PickNeed.MinPick(x, y)},身上最好 {pick},按原版{(canBreak ? "挖得动" : "挖不动")};"
                + $"手上 {inHand},用手的锁在 {(lockOwner.Length > 0 ? lockOwner : "没人")},物品协调器 {(ItemUseCoordinator.IsActive ? "在忙" : "空")}"
                + wallNote;
            bool mark = banned || !canBreak;
            DiagLog.Write($"[nav2] #{jobId} {edge.Kind} 挖格没挖掉 第{failCount}次({why}):{detail}{(mark ? " → 这格本趟当挖不动,下次规划绕开" : "")}");
            if (!mark) return;
            string cause = sealedWall ? "不可破坏墙" : canBreak ? "挖了没掉" : "镐力不够";
            Put(x, y, new Mark(type, Main.GameUpdateCount, $"{edge.Kind} 失败 {failCount} 次:{cause}"));
        }

        static void Put(int x, int y, Mark m)
        {
            var copy = new Dictionary<(int X, int Y), Mark>(_cells);
            copy[(x, y)] = m;
            _cells = copy;
        }

        // NavRunner.ResetFailedMoves(新开一趟)调:carry = 人还在上一趟终点附近、隔得不久 → 留着接着认,否则清空
        public static void OnNewTrip(bool carry, int jobId)
        {
            var table = _cells;
            if (table.Count == 0) return;
            if (!carry) { _cells = new(); return; }
            string first = string.Join(" ", table.Keys.Take(6).Select(k => $"({k.X},{k.Y})"));
            DiagLog.Write($"[nav2] #{jobId} 上一趟标的 {table.Count} 格挖不动接着认:" + first);
        }

        public static string Json()
        {
            var parts = _cells.Take(20).Select(kv =>
                "{\"x\":" + kv.Key.X + ",\"y\":" + kv.Key.Y + ",\"type\":" + kv.Value.Type + ",\"why\":\"" + HttpServerSystem.JsonEscPublic(kv.Value.Why) + "\"}");
            return "[" + string.Join(",", parts) + "]";
        }
    }
}
