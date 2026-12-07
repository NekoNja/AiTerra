using System;
using System.Text.Json;
using Terraria;

namespace AiTerra
{
    // 1104 直播(Claude 代播、打肉山)踩出来的几处
    internal static class Day4Http
    {
        public static bool Handles(string path) =>
            path is "/woffight" or "/wof_arena" or "/wof_arena_status" or "/wof_arena_stop" or "/wof_summon" or "/wof_summon_status" or "/wof_summon_stop" or "/set_spawn" or "/clear_spawn" or "/spawn_status"
                or "/sky_elevator" or "/sky_elevator_status" or "/sky_elevator_stop";

        static (int Status, string Body) Game(Func<(int Status, string Body)> work) =>
            HttpServerSystem.OnMain(work, out var result, timeoutMs: 2500) ? result : Day2Http.Fail("game_busy", 503);

        static bool? Bool(JsonElement obj, string key)
        {
            if (!obj.TryGetProperty(key, out var v)) return null;
            if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException(key + " must be boolean");
            return v.GetBoolean();
        }

        // 右键够得着的距离内找最近一张床
        const int BedReach = 6;

        static (int Status, string Body) SetSpawnNearBed()
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null || !p.active || p.dead) return Day2Http.Fail("no_player", 409);
            int px = ActExecutor.OriginCx(p), py = ActExecutor.OriginCy(p);
            int bx = -1, by = -1, bestD = int.MaxValue;
            for (int y = py - BedReach; y <= py + BedReach; y++)
                for (int x = px - BedReach; x <= px + BedReach; x++)
                {
                    if (!Predicates.InBounds(x, y)) continue;
                    var t = Main.tile[x, y];
                    if (!t.HasTile || t.TileType != Terraria.ID.TileID.Beds) continue;
                    int d = Math.Abs(x - px) + Math.Abs(y - py);
                    if (d < bestD) { bestD = d; bx = x; by = y; }
                }
            if (bx < 0) return Day2Http.Fail("no_bed_nearby", 409, $"身边{BedReach}格内没有床");
            // 照抄原版 Player.TileInteractionsUse 里床那段:从点到的那格推回床的落脚格。
            // frameX 0~71 床头朝左、72 起朝右;frameY 每 36 一种样式,样式内 0/1 行
            var bt = Main.tile[bx, by];
            int sx = bx - bt.TileFrameX / 18 + (bt.TileFrameX >= 72 ? 5 : 2);
            int row = bt.TileFrameY / 18;
            while (row > 1) row -= 2;
            int sy = by - row + 2;
            // 11-24:原版 Player.CheckSpawn = 床还在 + 床上方 3x3 没实心块 + WorldGen.StartRoomCheck(房间封闭、大小合适);
            // 装了「更好的体验」实测会放宽(露天平台上的床、床头堵了石块都算合法)。复活时游戏按同一个函数再查一遍,不过就回世界出生点
            if (!Player.CheckSpawn(sx, sy))
                return Day2Http.Fail("bed_not_valid", 409, $"床({sx},{sy})原版不认:{SpawnWatch.Why(sx, sy)}");
            p.ChangeSpawn(sx, sy);
            Chatter.Say($"[AiTerra] 重生点设在床边({sx},{sy})", 120, 255, 120);
            DiagLog.Write($"[spawn] 重生点 ({sx},{sy}) 床格({bx},{by})");
            return Day2Http.Ok(new { ok = true, spawn_x = sx, spawn_y = sy, bed = new[] { bx, by },
                note = "复活时游戏会再查一遍这张床(床还在、床头没被挡、房间);之后床被拆/被挡住会发 spawn_invalid 事件,/spawn_status 随时查" });
        }

        public static (int Status, string Body) Dispatch(string path, string payload)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
                var obj = doc.RootElement;
                if (obj.ValueKind != JsonValueKind.Object) return Day2Http.Fail("bad_request");

                // 打肉山模式。原来只有游戏里的聊天命令,而且是切换:外面开不了,输两次就关了。
                // {"on":true|false} 明确设置;不给 on 只看状态
                if (path == "/woffight")
                {
                    bool? on = Bool(obj, "on");
                    // {"role":"melee"|"ranged"|""} 指定分工(空 = 按身上有没有永夜刃自动认),下次开打生效
                    string role = obj.TryGetProperty("role", out var rv) && rv.ValueKind == JsonValueKind.String ? rv.GetString() : null;
                    return Game(() =>
                    {
                        if (role != null) { WofFight.RoleOverride = role; if (WofFight.On && role.Length > 0) WofFight.Role = role; }
                        if (on.HasValue) WofFight.Set(on.Value, "http");
                        return (200, WofFight.StatusJson());
                    });
                }

                // 丢向导巫毒娃娃召肉山。{"dir":-1|1 不给就自己挑有缺口的一边, "fight":true 召出来直接开打肉山模式}
                if (path == "/wof_summon")
                {
                    int dir = obj.TryGetProperty("dir", out var dv) && dv.ValueKind == JsonValueKind.Number ? Math.Sign(dv.GetInt32()) : 0;
                    bool fight = Bool(obj, "fight") ?? false;
                    return Game(() => WofSummon.Start(dir, fight, out string why)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /wof_summon_status\",\"status\":" + WofSummon.StatusJson() + "}")
                        : Day2Http.Fail("cannot_summon", 409, why));
                }
                // 肉山平台(11-17):{"col":3368,"west":900,"east":8} 从这口直通车井底沿湖面上方铺一行石平台;
                // {"go":true} 只下去(直通车滑到平台上)再走到东头召唤站。col 不给 = 记下的那座
                if (path == "/wof_arena")
                {
                    int col = obj.TryGetProperty("col", out var cv) && cv.ValueKind == JsonValueKind.Number ? cv.GetInt32() : -1;
                    int west = obj.TryGetProperty("west", out var wv) && wv.ValueKind == JsonValueKind.Number ? wv.GetInt32() : WofArena.DefaultWest;
                    int east = obj.TryGetProperty("east", out var ev) && ev.ValueKind == JsonValueKind.Number ? ev.GetInt32() : WofArena.DefaultEast;
                    bool go = Bool(obj, "go") ?? false;
                    return Game(() => WofArena.Start(col, west, east, go, out string why)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /wof_arena_status\",\"status\":" + WofArena.StatusJson() + "}")
                        : Day2Http.Fail("cannot_start", 409, why));
                }
                // 天空直通车(11-30):{"col":N,"goal":行} 都可不给(col 不给 = 记下的那口,没有就在人附近 ±120 列挑液体最少的);{"survey":true} 只勘察不开工
                if (path == "/sky_elevator")
                {
                    if (Bool(obj, "survey") == true)
                        return Game(() => { var sp = Main.LocalPlayer; return (200, SkyElevator.SurveyJson(ActExecutor.OriginCx(sp), ActExecutor.OriginCy(sp))); });
                    int scol = obj.TryGetProperty("col", out var scv) && scv.ValueKind == JsonValueKind.Number ? scv.GetInt32() : -1;
                    int sgoal = obj.TryGetProperty("goal", out var sgv) && sgv.ValueKind == JsonValueKind.Number ? sgv.GetInt32() : -1;
                    return Game(() => SkyElevator.Start(scol, sgoal, out string why)
                        ? (200, "{\"ok\":true,\"accepted\":true,\"note\":\"poll /sky_elevator_status\",\"status\":" + SkyElevator.StatusJson() + "}")
                        : Day2Http.Fail("cannot_start", 409, why));
                }
                if (path == "/sky_elevator_status") return Game(() => (200, SkyElevator.StatusJson()));
                if (path == "/sky_elevator_stop") return Game(() => { SkyElevator.Stop(); return (200, SkyElevator.StatusJson()); });
                if (path == "/wof_arena_status") return Game(() => (200, WofArena.StatusJson()));
                if (path == "/wof_arena_stop") return Game(() => { WofArena.Stop(); return (200, WofArena.StatusJson()); });
                if (path == "/wof_summon_status") return Game(() => (200, WofSummon.StatusJson()));
                if (path == "/wof_summon_stop") return Game(() => { WofSummon.Stop(); return (200, WofSummon.StatusJson()); });

                // 设重生点,等于右键身边的床。硬模式以后从地面下地狱一路都是死人的怪,
                // 1104 丛林、沙漠、竖井三条路全死了,神锤留在地狱没拿回来。桥头房子里放张床设好重生点,死了就在地狱复活
                if (path == "/set_spawn") return Game(SetSpawnNearBed);
                if (path == "/spawn_status") return Game(() =>
                {
                    var p = Main.LocalPlayer;
                    if (Main.gameMenu || p == null || !p.active) return Day2Http.Fail("no_player", 409);
                    bool bedSet = p.SpawnX >= 0 && p.SpawnY >= 0;
                    string why = bedSet ? SpawnWatch.Why(p.SpawnX, p.SpawnY) : "";
                    return Day2Http.Ok(new { ok = true, bed_spawn = bedSet, spawn = bedSet ? new[] { p.SpawnX, p.SpawnY } : null, valid = bedSet && why.Length == 0,
                        problem = why, world_spawn = new[] { Main.spawnTileX, Main.spawnTileY } });
                });

                // 取消重生点,回到世界出生点(主播 11-10:"床有取消复活点的功能吗")。等于原版在自己那张床上再右键一次。
                // 打完世纪之花把床房的重生点去掉:魔镜、回家存箱(/home_stash)就回到家里而不是丛林那张床
                if (path == "/clear_spawn") return Game(() =>
                {
                    var p = Main.LocalPlayer;
                    if (Main.gameMenu || p == null || !p.active) return Day2Http.Fail("no_player", 409);
                    int ox = p.SpawnX, oy = p.SpawnY;
                    p.RemoveSpawn();
                    Chatter.Say("[AiTerra] 重生点已取消,回到世界出生点", 120, 255, 120);
                    DiagLog.Write($"[spawn] 取消重生点(原来 ({ox},{oy})),回到世界出生点 ({Main.spawnTileX},{Main.spawnTileY})");
                    return Day2Http.Ok(new { ok = true, was = new[] { ox, oy }, world_spawn = new[] { Main.spawnTileX, Main.spawnTileY } });
                });

                return Day2Http.Fail("not_found", 404);
            }
            catch (JsonException) { return Day2Http.Fail("bad_json"); }
            catch (ArgumentException e) { return Day2Http.Fail("bad_params", 400, e.Message); }
        }
    }
}
