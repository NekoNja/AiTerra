# AiTerra HTTP 接口

模组进入世界后在本机开一个 HTTP 服务,任何 LLM 代理都可以通过它读游戏状态、操控角色。本文列出全部公开接口。

## 约定

- **地址**:`http://127.0.0.1:17878/`。同一台机器开第二个游戏时,用环境变量 `AITERRA_HTTP_PORT` 换端口(1025~65535)。只监听回环地址。专用服务器不开端口。
- **坐标**:除非另外说明,都是**物块格**,x 向右增大,y 向下增大(地表在上,地狱在下)。脚下那一格叫「原点格」,`GET /origin` 可以查。
- **方法**:服务器不区分 GET/POST。本文写 `GET` 表示不用请求体、只读;写 `POST` 表示带 JSON 请求体(`Content-Type: application/json`),或者会改游戏状态。少数接口读 query string,会单独注明。
- **物品**:多数接口的 `item` 既认物品 id(数字),也认中文名或英文名。
- **参数错误**:回 `400`,形如 `{"error":"bad_params","usage":"POST /x {...}"}`。`usage` 里写的就是正确用法,照着改再发一次。主线程 2.5~3 秒内没响应(游戏暂停、窗口失焦等)时回 `503 game_busy`。
- **角色死亡**:人死着的时候,原本回 `no_player` 的接口改回 `{"ok":false,"dead":true,"respawn_in_s":N,...}`。等 `respawned` 事件后再发。
- **异步原语**:耗时的动作都是同一个模式:
  1. `POST /x` 启动,回 `{"accepted":true}` 或 `{"ok":true}`,被拒时带 `reason`/`error`;
  2. `GET /x_status` 轮询,看 `outcome`(`running` / `done` / 各自的失败原因);
  3. `POST /x_stop` 中止。
  很多任务结束时还会推一条 `task_done` 事件(带 `task` 字段),所以用 `/events` 等就行,不必死轮询。
  注意:部分 `_status` 在主线程忙时回占位 `{"outcome":"running","done":false}`,不一定真在跑。
- **急停**:`POST /halt` 下一帧停掉所有动作并切到人工模式,自动战斗也会暂停。恢复用 `POST /combat {"on":true}`。
- **开关类接口**:多数「不带参数 = 只查看」。例外:`/combat` 和 `/manual` 不带参数会**改**开关(见各自说明)。

### 事件:`/events` 长轮询与 `/ws`

- `GET /events?since=N&timeout_ms=25000&types=a,b&limit=100`(同名键也可以放进 JSON 体,query 优先)。
  - `since`:不给就回最近几条、不等待,用来拿游标;负数等于「从现在起」。
  - `timeout_ms`:默认 0,上限 30000。没有新事件就挂起等待,一来事件立刻返回。
  - `limit`:默认 100,范围 1~500。`types`:逗号分隔的事件类型过滤。
  - 回包:`{ok, now_seq, next, count, paused, events:[{seq,t,tick,type,data}], highlights?}`。下一次把 `since` 设成 `next`。
  - 带 `types` 过滤时,要紧事件(boss 结束、死亡/复活、队友聊天、闲下来、狩猎卡住等)即使不在 `types` 里也会提前返回,放在 `highlights` 里,按 `seq` 去重。
  - 缓冲是 1024 条的环形缓冲,太旧的会丢。游戏重载后 seq 从 0 重新计数:`now_seq < since` 时重置游标。
  - `paused:true` 表示主线程超过 5 秒没动(游戏暂停或卡顿)。`/events` 在单独线程上应答,长轮询不会堵住别的接口。
- `ws://127.0.0.1:17878/ws`:连上先收到 `{"type":"hello","data":{}}`,之后每条事件推送 `{"type":T,"data":{...}}`,内容和 `/events` 相同,但不带 seq。断线期间的事件用 `/events` 补拉。
- `POST /events_clear`:清空事件日志。

### 建议的工作循环

1. 开局调一次 `GET /situation`(局势简报)和 `GET /loadout`(装备和设施盘点),定计划。
2. 发一个异步原语,然后用 `GET /events?since=…&timeout_ms=25000` 等 `task_done` / 战斗 / 死亡等事件。
3. 需要细节时调小接口:`/team`、`/have`、`/item_info`、`/terrain`、`/map_rect`、`/nav2/status`、各 `_status`。
4. **少拉 `/state`**:它回整帧快照,常有几万字符。只在需要完整数据时用。
5. 出意外时先 `POST /halt`,看清楚了再 `POST /combat {"on":true}` 恢复。

---

## 1. 看局势 / 感知

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `GET /health` | — | 健康检查,回 `{"ok":true}` |
| `GET /situation` | — | 局势简报:进度、自己、队友、环境、现在能做和差一步能做的事。别名 `/plan_facts` |
| `GET /loadout` | — | 中文盘点:服务器规则、身上装备和仓库、世界里已有的设施。别名 `/gear`、`/whoami` |
| `GET /state` | — | 完整状态快照(玩家、背包、附近实体等),体积很大 |
| `GET /perception_grid` | — | 最新感知网格;还没有快照时回 503 `snapshot_pending` |
| `GET /origin` | — | 原点格 `cx/cy`、地表行、出生点、速度、像素位置;游戏里高亮该格 5 秒 |
| `GET /cursor` | — | 光标相对人中心的格偏移 `mx/my`,以及光标所在格 |
| `GET /body_cols` | — | 身体占了哪几列、脚下哪一行、每列有没有支撑 |
| `GET /mine_reach` | — | 当前手长能挖到的包围盒 `lx,ly,hx,hy` |
| `POST /terrain` | `cx,cy`(默认脚下)、`w`=40、`h`=20 | 区域字符画,每行一个字符串 |
| `POST /map_rect` | `x0,y0` 必填;`w,h`=64 或 `x1,y1`;`step`=1 | 矩形区域的地图字符;最多 512×512 格,太大会提示 `required_step` |
| `POST /map_search` | 同 `/map_rect`(不带 step);`kind`、`limit`=32、`offset` | 在矩形里搜宝箱/生命水晶/墓碑/暗影珠 |
| `POST /find` | `kind`(all/chest/life_crystal/tombstone/orb)、`radius`=200、`limit`=32、`offset`、`cx,cy` | 按距离找宝箱、水晶、墓碑、暗影珠 |
| `POST /find`(群系模式) | `biome`(键名/中文/数组)或 `layer`(surface/underground/cavern/sky/underworld)、`not`、`limit`=3、`cx,cy`、`spread`=120、`max_dist`、`danger_radius`=40 | 带 `biome` 或 `layer` 时改为找该群系最近的能站点,附带危险敌怪统计 |
| `POST /find_biome` | `name`(jungle/snow/desert/dungeon/corruption/crimson/hallow) | 横向最近、头顶露天的地表入口 |
| `POST /find_tiles` | `name`(TileID 英文名)、`n`=5、`max_dist`=300、`frame_x` | 离人最近的几格某种方块 |
| `GET /tile_names` | `q`(子串) | 原版 TileID 名列表 |
| `POST /find_walls` | `wall`(brick/slab/tile、墙 id 或英文名片段)、`x,y`、`radius`=200、`n`=8 | 按背景墙找位置 |
| `POST /probe_cell` | `x,y` | 单格结构:有没有块、能不能放 |
| `POST /can_stand` | `x,y`、`width_cap`=32、`head_cap`=16 | 该格能不能站,站不住说缺什么 |
| `POST /path_cost` | `x,y` | 走到该格要挖几格、走几格;到不了回 `unreachable` |
| `POST /measure` | `x,y` | 该格所在连通块的大小(≤400 格)和外接框 |
| `POST /room_check` | `x,y` | 原版房屋检查结果 |
| `GET /npc_find` | `type`(可选) | NPC 位置列表 |
| `GET /dungeon_chests` | — | 地牢金箱普查:坐标、锁、开箱站位 |
| `POST /find_chests` | `kind`/`kinds`、`item`/`name`、`n`=10、`max_dist`、`unopened`、`opened`、`peek`、`go` | 按种类或物品找箱子;不给条件回各种类汇总;`go:true` 直接转 `/chest_take`。别名 `/find_chest` |
| `GET /chest_kinds` | — | 箱子种类表:key、中文名、位置、别名、战利品 |
| `GET /sky_islands` | — | 全图空岛:边界、箱子、未开箱数 |
| `GET /lunar_towers` | — | 四根天界柱的位置、距离、护盾、血量 |
| `GET /martian_probe` | — | 火星探测器状态、引怪点、当前位置能不能刷 |
| `GET /biome_scan` | `x,y`(默认人) | 某点各群系方块计数与阈值,对比游戏实际判定 |
| `POST /biome_map` | `op`:status/cats/at/here/find/around/edits(只读)等 | 群系地图查询;另有实测 `probe`(配 `probe_status`/`probe_stop`)和人工框标注等 op,见 usage |
| `GET /pylon_site` | `x,y`(默认脚下) | 这一格能放哪种晶塔、各环境方块数 |
| `GET /spawn_status` | — | 床重生点位置、是否有效、世界出生点 |
| `GET /world_list` | — | 世界列表 |
| `GET /boss_outcome` | — | 最近 20 条 boss 打死 / 没打死的判定和统计 |
| `GET /combat_log` | `since`=0、`limit`=50 | 战斗日志;用回包里的 `next` 增量拉 |
| `POST /render` | 区域 `x0,y0,x1,y1` 或 `x,y,w`=80`,h`=50;`light`(full/real)、`time`、`entities`、`wires`、`px`、`grid`、`name` | 把区域重画成 PNG,回 JSON:`file`(本机绝对路径)和像素/格换算,不带图片数据 |
| `POST /screenshot` | `shrink`=1(1~4)、`name` | 截当前游戏窗口存 PNG,回 `file` 路径 |

## 2. 移动 / 寻路

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `POST /nav2/go` | `gx,gy` 必填;`mode`(stand/near/surface/reach/mine/exact/snap,默认 stand);`no_dig`、`no_build`、`corridor`=true;reach 模式可加 `tool`、`range_boost` | 主力寻路:走/跳/挖/搭/钩/飞去目标格,回 `id`。查 `GET /nav2/status?id=N`(query),取消 `POST /nav2/cancel` |
| `POST /nav_recede` | 同 `/nav2/go`,默认 near(地表目标自动选 surface) | 分段推进的远程寻路;坐晶塔更快时回包带 `pylon_hint`。结果 `GET /nav_recede_done`(旧名 `/nav_unlimited_done`),停 `POST /nav_recede_stop` |
| `POST /surface_goal` | `x` 或 `gx` | 求该列地表落脚点 `gx,gy` |
| `POST /settle` | `col` | 刹车停稳在指定列(窄平台不冲过头)。`/settle_status`、`/settle_stop` |
| `POST /hop_up` | `row`、`col`(可选) | 一直跳到站上指定行的地面。只有 `/hop_up_status`,停用 `/halt` |
| `POST /drop` | `{}` | 从脚下平台穿下去,落到实心地面。`/drop_status`、`/drop_stop`(同一接口也能丢物品,见第 6 节) |
| `POST /platform_down` | `to`(目标行)或 `down`=12、`item` | 往下铺平台梯降到某行。`/platform_down_status`、`/platform_down_stop` |
| `POST /rope_ladder` | `item`="绳"、`n`=20 | 从脚下往上立 N 格绳并爬上去。`/rope_ladder_status`、`/rope_ladder_stop` |
| `POST /rope_down` | `goal_row` 必填、`item`、`n`、`col` | 往下挂绳、挖开两侧、爬到目标行。`/rope_down_status`、`/rope_down_stop` |
| `POST /hellevator` | `goal_row`(默认地狱中层)、`col`、`preview`、`new`、`resume`、`help` | 挖地表到地狱的竖井并挂绳;`preview` 只算绳数。`/hellevator_status`、`/hellevator_stop` |
| `POST /sky_elevator` | `col`、`goal`、`survey`(只勘察) | 往天上挖直通车。`/sky_elevator_status`、`/sky_elevator_stop` |
| `POST /sky_climb` | `x,y` 或 `find:true`;`plan`(只算) | 上空岛。`/sky_climb_status`、`/sky_climb_stop` |
| `POST /sky_side` | `x,y`(岛附近任一格)、`side`(left/right)、`plan`、`keep_chest`、`down` | 从空岛侧面上岛开箱再下来。`/sky_side_status`、`/sky_side_stop` |
| `POST /sky_road` | `shaft_x`、`loot`=true | 挂绳到空岛高度,铺平台连过去,开箱后下来。`/sky_road_status`、`/sky_road_stop` |
| `POST /hook_dig` | `x`(默认人所在列) | 挂钩爪挖穿头顶。`/hook_dig_status`、`/hook_dig_stop` |
| `POST /recall` | `tries`=5、`keep_tasks`=false | 用魔镜类物品回城,默认先停手上的任务。`/recall_status`、`/recall_stop` |
| `POST /pylon_go` | `to`(晶塔名)或 `gx,gy`(去离该格最近的塔) | 坐晶塔传送。`/pylon_go_status`、`/pylon_go_stop` |
| `GET /pylons` | — | 全部晶塔、能不能用及原因 |
| `POST /temple_mode` | `mode`(explore/farm/traps)、`scaffold`、`go_altar`、`entrance`、`clear` | 神庙:清陷阱、开箱、走到祭坛,或刷怪。别名 `/temple_route`。`/temple_mode_status`、`/temple_mode_stop` |
| `POST /fall_reset` | — | 把 `/state` 里的最大落差 `player.max_fall` 清零 |

## 3. 挖矿 / 采集

采集类任务(`/mine_item`、`/mine_vein`、`/mine_tile`、`/dive`、`/smash_*`、`/chop`、`/gem_trees`、`/clear_graves`、`/clear_traps`)共用 `GET /harvest_status` 和 `POST /harvest_stop`,结束推 `task_done`(task=harvest)。

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `POST /mine_item` | `item`(id/名字/宝石俗名)或 `tile`;`count`=0(全挖);`x,y`;`radius`=40;`find_only`、`n`;`expand`、`max_radius`;`to_void`、`smelt`;`allow_biomes`;`targets`(多目标)、`chests` | 按物品找走得到的最近矿源循环挖;`find_only` 只查。危险群系默认排除,用 `allow_biomes` 放行 |
| `POST /mine_lookup` | `q` 或 `name`、`radius`=80 | 按物品名查挖掘表:id、挖哪种格、范围内几处、最近一处 |
| `POST /mine_vein` | `x,y`(默认最近矿脉)、`radius`=16 | 把一整坨矿挖完 |
| `POST /mine_tile` | `x,y`、`force` | 挖指定一格;挨着水自动下水挖 |
| `POST /dive` | `x,y` | 下水挖掉这一格、捡起来、回原处(自己管换气) |
| `POST /mine` | `dir`(left/right/up/down)、`target_wx,target_wy` | 沿方向开路挖到目标格。`/mine_status`、`/mine_stop` |
| `POST /excavate` | `x0,x1` 或 `radius`=75;`cy`、`up`、`down`、`pct`;`trees`/`dig`/`fill` 设 false 可跳过 | 平整一片地:砍树、挖到目标层、填坑。`/excavate_status`、`/excavate_stop`。先用 `/level_preview` 看计划 |
| `POST /chop` | `trees`、`wood`(先达到的停,默认 3 棵)、`radius`=60 | 砍树 |
| `POST /cactus` | `count`=75 或 `more`、`set`(armor/full)、`radius`=300;`find_only`、`n` | 砍仙人掌,或只列位置。`/cactus_status`、`/cactus_stop` |
| `POST /gem_trees` | `gem` 或 `item`(不给=七种)、`x,y`、`find_only`、`radius`、`n`、`trees`=1 | 砍野外宝石树,或只列位置 |
| `POST /gem_find` | `radius`=300、`x,y` | 七种宝石附近各有多少(矿/露天/宝石树) |
| `POST /smash_orb` | `x,y`、`radius`=100 | 砸暗影珠 / 猩红之心,挖不动就先炸开 |
| `POST /bomb_orb` | `x,y`、`radius`=300、`max_bombs`=30 | 用炸弹炸开暗影珠 / 猩红之心。`/bomb_orb_status`、`/bomb_orb_stop` |
| `POST /smash_altar` | `x,y`、`radius`=100 | 走近换锤子砸祭坛并确认 |
| `POST /meteor` | `{}` 或 `find:true` 只列坑;`dig:true` 开挖,可加 `id`、`x,y`、`pick`(near/big)、`count`、`smelt`、`to_void`、`hot` | 找陨石坑 / 整坑挖完。`/meteor_status`、`/meteor_stop` |
| `POST /water_bolt` | `all`(挖全部书)、`count`、`force`、`find_only`、`n` | 去地牢挖书架上的水矢。`/water_bolt_status`、`/water_bolt_stop`;`GET /water_bolt_find` 只普查 |
| `POST /chillet_egg` | `{}` 只列;`get:true` 去拿最近的蛋,`open`=true、`x,y`、`no_water`、`open_only` | 找 / 拿巨型龙蛋(需加载提供 1.4.5 内容的模组)。`/chillet_egg_status`、`/chillet_egg_stop` |
| `POST /stars` | `on`、`radius`、`go`(现在去捡)、`reset` | 夜里自动捡落星的开关和统计。`/stars_stop` 只停当前这趟 |
| `POST /loot_go` | `x,y`、`radius`=60、`seconds`=120、`items`/`only` | 去捡地上掉落,boss 掉落优先。`/loot_go_status`、`/loot_go_stop` |
| `POST /boss_loot` | `op`(list/go,必填)、`seconds`=180 | 列出 / 去捡宝藏袋;go 的进度看 `/loot_go_status` |
| `POST /collect_treasure` | `x,y`、`keep_chest`=false | 走过去开箱、掏空、默认挖回空箱。`/collect_treasure_status`、`/collect_treasure_stop` |
| `POST /chest_take` | `x,y`(箱子任一格)、`item`/`name`、`count`、`keep_chest` | 走过去从箱子拿东西(家里的箱子必须点名物品)。`/chest_take_status`、`/chest_take_stop` |
| `POST /clear_graves` | `radius`=100;`auto`(复活后自动清,存配置)、`auto_status` | 挖掉附近墓碑 |
| `POST /clear_traps` | `radius`=30、`rows`=6 | 清附近的刺、神庙木刺、压力板。别名 `/clear_spikes` |
| `POST /clentaminate` | `x1,x2`(默认人所在列 ±40)、`y1,y2`、`depth`=25、`solution`、`seconds` | 用环境改造枪净化 / 转换一段区域。`/clentaminate_status`、`/clentaminate_stop` |
| `POST /plant_sites` | `x,y` 或 `x0,y0,w,h` 或 `radius`=60;`spacing`=4、`headroom`=16、`limit` | 列出可种树的位置 |
| `POST /plant_trees` | 同上,加 `count`=10 | 去种树。`/plant_trees_status`、`/plant_trees_stop` |
| `POST /pumpkin_plant` | `count`=6、`radius`=60 | 种南瓜。`/pumpkin_status`、`/pumpkin_stop` |
| `POST /pumpkin_harvest` | `radius`=80、`replant`=true、`until`、`wait_minutes` | 收南瓜,可补种、等成熟 |
| `POST /pumpkin_sites` | `radius`=60、`n`=20 | 可种位置、现有南瓜及成熟度 |

## 4. 建造

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `POST /place` | `item` + `dx,dy`(相对脚下)或 `x,y`(世界格);`duration_frames` | 放一个物块/家具,验收实际落地。`/place_status`、`/place_stop`。只给 item 和世界格时转给 `/place_at` |
| `POST /place_at` | `item`、`at:[dx,dy]`(相对原点格)或 `world:[x,y]`;`n`=1、`step:[dx,dy]` | 对着格子放(可连放 n 格)。`/place_at_status`、`/place_at_stop` |
| `POST /place_anywhere` | `item`、`world`(可省,自己选位置) | 自己挪位置、清障碍后放下。`/place_anywhere_status`、`/place_anywhere_stop` |
| `POST /place_station` | `item`、`radius`=200、`near:[x,y]`、`force` | 半径内没有同种工作站才去找地方放。`/place_station_status`、`/place_station_stop` |
| `POST /walk_place` | `dest_x`、`targets:[{x,y,item}]` | 往 dest_x 走,路过时把家具放到目标格。`/walk_place_status`、`/walk_place_stop` |
| `POST /place_walls` | `item`、`cells:[[x,y],...]` | 按顺序放背景墙。`/place_walls_status`、`/place_walls_stop` |
| `POST /pillar` | `item`="木材"、`n`=9、`col` | 跳起来往脚下垫方块,垫出柱子。`/pillar_status`、`/pillar_stop` |
| `POST /bridge` | `item`="木平台"、`dir`(left/right)、`n`=10、`continue`、`row`、`from_x`、`on_ground` | 铺一段平台桥。`/bridge_status`、`/bridge_stop` |
| `POST /build_house` | `x,y`(不给=续建)、`rooms`=1、`dir`、`seconds`=270 | 按蓝图盖 NPC 房;联机缺料会向队友要。`/build_house_status`、`/build_house_stop`(`forget` 连蓝图丢掉) |
| `POST /build_template` | `x`、`y`、`template`、`pylon`(auto/none/晶塔名)、`npcs`、`dry`、`seconds` | 照模板盖房(默认带晶塔的房)。`/build_template_status`、`/build_template_stop` |
| `POST /spawn_house` | `x`、`y`、`template`、`seconds` | 盖床房,盖完设重生点。`/spawn_house_status`、`/spawn_house_stop` |
| `POST /storage_room` | `x,y,w,chest_count`(都不给=续建;至少发 `{}`) | 盖储物室(地板、工作台、箱子、火把)。`/storage_room_status`、`/storage_room_stop` |
| `POST /scan_flat` | `from_x,from_y`、`w`=14、`h`=12、`range`=200 | 找最近的平整施工地 |
| `POST /scan_house` | `from_x,from_y`、`w`=21、`h`=10、`range`=200 | 找能放下 w×h 房子的空矩形并画框 |
| `POST /level_preview` | 同 `/excavate` 的区域参数 | 只算平地计划并画预览;`POST /level_preview_clear` 清除 |
| `POST /arena_build` | `kind`(arena/bigarena/dd2arena/farm/gemfarm)、`x,y`、`layers`、`seal`、`walls`、`gap`、`preview`、`seconds` 等 | 建或续建战斗平台 / 刷怪场;`preview` 只算。`/arena_build_status`、`/arena_build_stop` |
| `GET /arena_list` | — | 所有场地、每层进度、哪个场地框开着 |
| `POST /arena_go` | `name`(不给按打分选) | 去场地中层站位并开场地框。`/arena_go_status`;`POST /arena_leave` 关框 |
| `POST /arena_remove` | `name` | 只删蓝图和兴趣点,不拆实物 |
| `POST /wof_arena` | `col`、`west`、`east`、`go` | 在地狱铺打肉山的长平台。`/wof_arena_status`、`/wof_arena_stop` |
| `POST /gem_farm` | `action`(build/plant/harvest/status/preview)、`gem`、`x,y` | 宝石农场建 / 种 / 收。`/gem_farm_status`、`/gem_farm_stop` |
| `POST /fish_farm` | `x,y`、`seconds`=270、`preview`、`source:[x,y]`、`gap` | 建 / 续建渔场。`/fish_farm_status`、`/fish_farm_stop` |
| `POST /pylon_farm` | `pylon`、`side`、`liquid`(honey)、`preview` | 在晶塔房旁扩建渔场,进度同 `/fish_farm_status` |
| `POST /biome_plan` | `target`(如 hallow_snow、mushroom_surface)、`x,y`、`spray`、`place`、`search`、`radius` | 规划人造群系,只算不施工 |
| `POST /biome_build` | 同上,加 `partial`、`seconds` | 按计划喷溶液 / 放方块。`/biome_build_status`、`/biome_build_stop`;`GET /biome_rules` 看规则表 |
| `GET /palette` | `q`、`kind`(block/platform/wall/furniture/paint)、`near:"#rrggbb"`、`have`、`limit`=40 | 查素材图鉴:名字、主色、性质 |
| `POST /palette_sheet` | `keys` 或 `blocks`/`walls`、`behind`、`px` | 摆样张拍对比图,回 PNG 路径 |
| `POST /palette_build` | — | 生成图鉴图集(单机) |
| `POST /design_preview` | `file` 或 `design:{...}`;`x,y`(给了就在实地预览)、`px`、`light`、`time` | 把设计稿摆到画布或实地拍 PNG,回警告、房间、材料、文件路径 |
| `POST /design_site` | `file`/`design`、`radius`=60、`limit`=5 | 在人附近找适合落地的位置 |
| `POST /design_build` | `file`/`design`、`x`(不给回候选位置)、`y`、`from`、`dry`、`seconds` | 按设计稿开工。`/design_build_status`、`/design_build_stop` |
| `POST /design_verify` | `file`/`design`、`x`、`y`、`picture` | 世界与设计稿逐格对比,附差异图 |
| `POST /region_copy` | `x0,y0,x1,y1`、`file` | 把区域(含箱子、标牌)导出成文件 |
| `POST /region_paste` | `file`、`dx,dy` 或 `to_x,to_y`、`fill_below`、`spawn` | 把文件覆盖粘贴到目标位置,**不能撤销** |
| `POST /region_check` | `file`、`dx,dy` 或 `to_x,to_y` | 当前世界与文件逐格对比 |
| `POST /region_rooms` | `x0,y0,x1,y1` | 区域内的房间、能否住 NPC、缺什么 |
| `POST /protect_area` | `x0,y0,x1,y1` | 标成保护区,寻路不挖 |
| `POST /nav_scaffold` | `{}` 列出;`clean`、`stop`、`forget`、`x0,y0,x1,y1` | 列出 / 拆除 / 销账寻路自己垫的方块和平台 |

## 5. 战斗 / boss / 事件

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `POST /combat` | `on`(不写当 true)、`minions`、`sentries`、`view_cap`(auto/on/off) | 自动战斗和躲避总开关。**`{}` 会打开战斗并退出人工模式**;只给 minions/sentries/view_cap 时不动 on |
| `POST /fight` | `max_dist`=20;`{"active":false}` 停 | 开启自动战斗(除 `active:false` 外任何请求都会开)。`GET /fight_active` 查 |
| `POST /hunt` | `on`、`radius`、`mode`(normal/underground/anchor)、`center`、`target_npcs`、`want_items`、`until_item`、`retreat_hp`、`dig` 等 | 狩猎:附近没怪就去找。参数很多,不带参数回当前全部设置。别名 `/hunter`、`/hunting` |
| `POST /farm` | `mode`(stand/patrol)、`x,y`、`bx,by`(patrol 必填)、`radius`=40、`seconds`=600、`items`、`want:[{item,count}]` | 站桩或巡逻刷怪,攒够就停。`/farm_status`、`/farm_stop` |
| `POST /summon` | `item`、`tries`=3、`force`、`here`、`walk`=true、`day` | 用召唤物召 boss,不在合适地形会先走过去。`/summon_status`、`/summon_stop` |
| `POST /summon_site` | `item` | 只读:这里能不能召、要求什么群系、会走去哪 |
| `POST /wof_summon` | `dir`、`fight`=false | 丢向导巫毒娃娃召唤血肉墙。`/wof_summon_status`、`/wof_summon_stop` |
| `POST /woffight` | `on`、`role`(melee/ranged) | 血肉墙战斗模式开关和分工 |
| `POST /plantera_lure` | `site`、`bulb:[x,y]`、`seconds`=600 | 敲世纪之花球茎召出来再回场地站位。`/plantera_lure_status`、`/plantera_lure_stop` |
| `POST /mimic_summon` | `key`、`chest`、`x,y` | 放箱子→放钥匙→关箱,召宝箱怪。`/mimic_summon_status`、`/mimic_summon_stop` |
| `POST /dd2_start` | `site`、`x,y`、`crystals`、`max_returns`、`buy`、`sentry`、`force` | 撒旦军队守塔全流程。`/dd2_status`、`/dd2_stop`;`POST /dd2_skip` 跳过波间休息 |
| `GET /dd2_check` | `site`、`x,y` | 守塔前检查:门位、难度、酒馆老板、钱、背包 |
| `GET /dd2_scan` | `site`、`x0,x1,y0,y1`、`step` | 扫可以放水晶座的位置 |
| `POST /weapon_class` | `class`(melee/yoyo/ranged/magic/summon,空=关)、`player` | 查看 / 设置职业 |
| `POST /weapon_priority` | `class`、`all`、`move`+`to`、`hotbar_keep`、`apply` | 武器优先表查看 / 调整 |
| `POST /weapon_only` | `item`(0 或 "" 恢复轮换) | 锁定只用一种武器 |
| `POST /weapon_rotation` | `on` | 武器穿插轮换开关 |
| `POST /field_skills` | `on`、`add`/`remove`/`move`+`to`、`order`、`enable`/`disable`、`gap` | 场地技能表(如召唤哨兵、法杖铺场)配置 |
| `POST /parry` | `on`、`all`、`guard`、`dash`、`raise_at`、`guard_at`、`dash_at` | 盾牌格挡 / 冲刺格挡开关 |
| `POST /quick_heal` | `force` | 手动喝治疗药 |
| `POST /nurse_retreat` | `on`、`boss_auto`、`hp_pct`=50、`return_pct`=75、`go` | 残血回城找护士治疗再传回。`/nurse_retreat_status`、`/nurse_retreat_stop` |
| `POST /auto_consume` | `on`、`drink_buffs`(true/false/auto) | 自动用消耗品 / 喝增益药开关 |
| `POST /damage_meter` | `on`、`expanded` | 伤害统计开关,回这一场的数据 |
| `POST /combat_tune` | 大量布尔 / 数值调参键 | 战斗走位调参,不带参数回当前值。一般不需要动 |
| `POST /prime_bomb` | `on` | 机械骷髅王的炸弹不炸方块(默认开) |
| `POST /rescue_npc` | `op`(list/go/stop)、`who` | 列出或去解救被困 NPC |
| `POST /open_bags` | `op`(list/open/stop)、`what`(boss/crates/all)、`count` | 开宝藏袋 / 匣子 |
| `POST /spray_guard` | `on` | 防止自己放的东西被喷漆器染色 |

## 6. 物品 / 背包 / 合成 / 商店

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `POST /have` | `id` 或 `name`/`item`、`n`=1 | 身上有几个(含虚空袋、宠物存钱罐、箱子记录、地上掉落) |
| `POST /item_info` | `name`/`item`/`id` 或 `slot` | 物品属性;认不出回候选 |
| `POST /use_item` | `item` 或 `slot` | 拿上手用一下,最多等约 5.5 秒,回 used/consumed/effect |
| `POST /item_use` | `target_wx,target_wy`、`slot` 或 `item`、`duration_ticks` | 拿某物对着某格使用;boss 召唤物自动转 `/summon`,不给格子转 `/use_item`。`/item_use_status`、`/item_use_stop` |
| `POST /hold` | `item` 或 `slot` | 把东西拿到手上 |
| `POST /equip` | `slot` 或 `item`;`replace`(顶替哪件饰品)、`vanity` | 穿装备,穿完才回包 |
| `POST /unequip` | `item` / `armor_slot`(0~2 护甲、3~9 饰品、10~19 时装)/ `what`(armor/accessories/vanity/all) | 脱回背包 |
| `POST /accessory_fill` | — | 从背包挑饰品戴满空饰品格 |
| `POST /swap?src=A&dst=B` | query:`src`、`dst`(背包格 0~57) | 交换两个背包格 |
| `POST /drop` | `item` 或 `slot`、`count`;`{"cursor":true}` 清鼠标 | 丢背包物品(带 item/slot 时)。只丢物品用 `/drop_item` |
| `POST /craft` | `item_id`/`item_name`、`amount`=1、`force` | 合成,同步回结果 |
| `POST /recipe` | `item` | 查配方:材料、工作台、身上有多少 |
| `POST /recipe_tree` | `name`、`qty`=1 | 配方展开到原材料:采集清单、合成顺序、工作台 |
| `POST /gear_advice` | `class`、`stage` | 装备建议 |
| `GET /buff_table` | `detail`=true | 增益药无尽表(持有量、门槛、配方)和放置物增益现状。别名 `/buffs_table`、`/infinite_buffs` |
| `POST /stash` | `radius`=80、`all`、`sell`=true、`keep`、`only` | 把用不上的东西存进附近箱子。`/stash_status`、`/stash_stop` |
| `POST /stash_take` | `item`/`name`、`count`=0(全部)、`radius`=80 | 从附近箱子取东西,进度同 `/stash_status` |
| `GET /stash_list` | `radius`=80 | 附近箱子里有什么 |
| `GET /stash_chests` | `name` | 存过东西的箱子清单 |
| `POST /home_stash` | `keep`、`radius`、`all`、`only`、`mirror`、`home:[x,y]`、`sell`、`force` | 回家把背包存进箱子。`/home_stash_status`、`/home_stash_stop` |
| `POST /chest_purge` | `radius`=80 | 把附近箱子里该卖的东西拿出来卖。`/chest_purge_status`、`/chest_purge_stop` |
| `POST /container_info` | `x,y` | 够得着的箱子里的物品和空格数 |
| `POST /container_take` / `POST /container_put` | `id`、`count`=-1(全部)、`x,y` | 从箱子按 id 取 / 存(仅单机) |
| `POST /interact` | `x,y` | 右键一格(开箱、开门等);结果看 `/state` 的 `last_interact` |
| `POST /loot_all` | — | 把开着的箱子掏空 |
| `POST /pet_bank` | `op`(list/open/close/deposit/withdraw/auto_coins,必填)、`item`/`items`、`count`、`keep` | 宠物存钱罐存取 |
| `POST /void_bag` | `op`(list/open/close/deposit/withdraw/auto,必填)、`item`、`count`、`on` | 虚空袋存取和自动收纳 |
| `POST /inv_tidy` | `on`、`summons`、`weapons`、`hotbar`、`always_keep` 等 | 背包整理规则 |
| `POST /shimmer` | `op`(check/status,不给=转换)、`item`、`count`、`go`=true | 丢进微光转换;`check` 只看会变成什么。完成推 `shimmer_done` |
| `POST /shimmer_reroll` | `item` 或 `slot`、`want`(词条数组)、`max`=30、`mode`(recraft/shimmer) | 反复刷词条。`/shimmer_reroll_status`、`/shimmer_reroll_stop` |
| `POST /reforge` | `item` 或 `slot`、`target`、`budget`/`budget_gold`、`max_tries`=30、`quote` | 找哥布林重铸到目标词缀。`/reforge_status`、`/reforge_stop` |
| `POST /sell` | `items`、`keep`、`min_price`、`npc`、`preview` | 卖东西给 NPC;`preview` 只算。`/sell_status`、`/sell_stop` |
| `POST /shop_open` | NPC:`who`(下标)/`type`/`name` | 直接打开该 NPC 的商店,回货单。别名 `/open_shop` |
| `GET /shop_state` | — | 当前商店、钱、货单 |
| `POST /shop_buy` | `item`、`amount`=1、`force` | 按原版逻辑购买,回 bought/stored。别名 `/buy` |
| `GET /shop_list` | — | 背包每格能卖多少钱 |
| `POST /shop_sell` | `slot` | 把整格卖给开着的商店 |
| `POST /shop_settle` / `POST /shop_close` | — | 把鼠标上的东西放回背包 / 关商店,结果看 `/shop_state` |

## 7. 钓鱼

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `POST /fish` | `x,y`(不给找最近的水)、`count`=20、`seconds`=240、`bait`、`until_item`、`crates`、`crate`、`open_crates`=true、`max_seconds` | 走到水边自动钓鱼,回饵、渔力、水池信息。`/fish_status`、`/fish_stop` |
| `GET /angler` | — | 今天的任务鱼、是否已交、身上有没有 |
| `POST /angler_turn_in` | — | 走到渔夫那里交任务鱼;进度看 `/angler` |
| `POST /angler_auto` | `duo`=true | 渔夫任务全流程:找水、钓、交。`/angler_auto_status`、`/angler_auto_stop` |
| `POST /catch_bait` | `count`=10、`radius`=60、`seconds`、`only`、`patrol` | 用虫网抓鱼饵。`/catch_bait_status`、`/catch_bait_stop` |
| `POST /auto_catch` | `on`、`radius` | 空闲时自动抓虫开关 |

渔场建造见第 4 节 `/fish_farm`、`/pylon_farm`。

## 8. NPC / 晶塔 / 传送 / 重生点

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `POST /npc_talk` | `who`(下标)/`type`/`name` | 打开对话,回文本和可选项 |
| `POST /npc_choose` | `option`(shop/help/heal/curse/reforge/button1/button2/close)、`quote`、`max_price` | 点对话按钮 |
| `POST /npc_reforge` | `slot`、`quote`、`max_price` | 和哥布林对话中重铸一次 |
| `GET /npc_homes` | — | 所有 NPC 住房 |
| `POST /npc_home` | `npc`、`x,y`、`bring_home`、`evict` | 给 NPC 分房或请出 |
| `GET /pylon_shops` | — | 哪些 NPC 心情够好、会卖晶塔 |
| `POST /pylon_buy` | `type` | 找 NPC 走过去买晶塔。`/pylon_buy_status`、`/pylon_buy_stop` |
| `POST /pylon_place` | `item`、`x,y` | 放晶塔并检查群系和 NPC 数 |
| `POST /tile_use` | `x,y`、`seconds`=60 | 走过去右键一格(右键床=设重生点)。`/tile_use_status`、`/tile_use_stop` |
| `POST /set_spawn` / `POST /clear_spawn` | — | 在身边 6 格内找床设重生点 / 取消重生点 |
| `POST /sleep` | `until`(dusk/dawn/noon/midnight/"19:30")、`max_s`=900、`x,y`、`find`、`force` | 找床睡到目标时间。`/sleep_status`、`/sleep_stop` |
| `POST /world_switch` | `world` | 用世界魔镜换世界(单机)。`/world_switch_status` |
| `GET /poi` | `kind` | 已存的兴趣点 |
| `POST /poi_add` | `name`、`kind`、`note`、`x,y`(默认脚下) | 存兴趣点 |
| `POST /poi_get` / `POST /poi_remove` | `name` | 取最近的同名兴趣点 / 删除 |
| `POST /poi_find` | `what`、`name` | 找群系或方块的最近一处,可顺手存成兴趣点 |

## 9. 事件与控制

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `GET /events` | 见上文 | 事件长轮询 |
| `GET /ws` | WebSocket | 事件推送 |
| `POST /halt` | — | 急停所有动作,切人工模式 |
| `POST /manual` | `on`(不写当 false) | 人工模式开关(开着时战斗和躲避不接管) |
| `POST /control` | `left/right/up/down/jump/use_item/use_tile`(bool)、`selected_slot`、`mx,my`(光标格偏移)、`sc`(智能光标);`{}` 松开所有键 | 直接按键,持续生效直到下一次请求 |
| `GET /keys` | — | 可按的键名列表 |
| `POST /press` | `key`、`mode`(tap/hold/double)、`frames`=20 | 模拟按一次键 |
| `POST /say` | `text`、`bot` | 角色头顶冒一句话 |
| `POST /chat` | `text` | 发游戏聊天(≤200 字,有限频) |
| `POST /instruction` | — | 从游戏内指令队列取一条(取了就没了),空时 `instruction:null` |
| `POST /idle` | `on`、`after_s`=20、`repeat_s`、`snooze_s`、`wake_at`、`wake_in_s`、`standby` | 「闲下来」事件:没有任务时推 `idle` 事件;可设定时唤醒 |
| `POST /afk` | `on`、`after_s`=90、`busy_after_s`=240 | 原地不动看门狗:卡住不动时推 `afk` 事件 |
| `POST /action_tags` | `on` | 头顶显示「操作 + 物品 + 个数」提示 |

## 10. 联机协作

两个 AI 客户端(或 AI 与真人)同队时使用。

| 接口 | 主要参数 | 做什么 / 回什么 |
|---|---|---|
| `GET /team` | — | 自己和队友的位置、血量、在做什么、打算 |
| `POST /intent` | `text`(空串清掉) | 写自己的打算(≤60 字,10 分钟过期)同步给队友 |
| `GET /jobs` | — | 没做完的共享工作(场地、房子、直通车)和接手方法 |
| `POST /give` | `item`、`count`(0=全部)、`to`、`keep_favorited` | 当面把物品交给队友。`/give_status`、`/give_stop`;接收方 `/receive_status`、`/receive_stop` |
| `POST /need` | `items:[{item,count}]` 或 `text`、`why` | 把缺的清单发给队友,队友自动补 |
| `POST /tp_mate` | `who` | 队内传送到队友身边 |
| `POST /guard` | `who`;`stop` | 跟随守护队友;`/guard_stop` |
| `POST /map_sync` | `request` | 向服务器要全图区块 |
| `POST /summon_tp` | `on` | 召出 boss 后自动传到队友身边 |
| `POST /team_bomb` | `on` | 队友的爆炸物不伤自己 |
| `POST /ig_bags` | `op`(list/share/withdraw/auto/deposit)、`what`(potion/banner) | 「更好的体验」模组的药水袋 / 旗帜盒收纳(需加载该模组) |

## 11. 配置开关

不带参数调用都会回当前状态(`/combat`、`/manual` 除外,见第 5、9 节)。

| 接口 | 主要参数 | 做什么 |
|---|---|---|
| `POST /nav_caps` | 布尔键:`wings`、`hook`、`water`、`swim`、`lava`、`pylon`、`mirror`、`bomb`、`broom` 等几十个 | 寻路能力开关,只影响规划;不带参数回全部键 |
| `POST /nav_backend` | `corridor` | 远程两级寻路开关 |
| `POST /broom_mode` | `on`、`combat`、`hunt` | 飞行坐骑(扫帚类)悬停赶路 |
| `POST /chillet` | `mount`、`nav`、`combat`、`charge`、`parry` 等 | 疾旋鼬坐骑开关和统计 |
| `POST /loot` | `on`、`minutes`、`only`、`skip`、`reserve` | 空闲自动捡掉落的规则 |
| `POST /banners` | `on` | 空闲自动挂旗 |
| `POST /quick_respawn` | `on` | 快速复活 |
| `POST /lighting` | `on`、`exclude_pet_light` | 自动插火把;`GET /lighting/status`、`/lighting/candidates` |
| `POST /liquid_light` | `on` | 水下扔荧光棒;`GET /lighting/liquid` |
| `POST /torch_here` | — | 请自动照明在这里补光(兼容旧接口) |
| `POST /inventory_ui` | `auto_close_s`、`respawn_open`、`open` | 背包自动关闭 / 复活后打开 |
| `POST /background_run` | `on` | 窗口切到后台也继续跑(不存盘) |
| `POST /buff_stations` | `on` | 放置类增益物收进存钱罐 |
| `POST /hide_cursor` | `on`、`items`、`system_cursor`、`save` | 不画游戏光标和跟随鼠标的物品图标 |
| `POST /chat_voice` | `mode`、`url`、`speaker`、`max_chars`、`preview` | 外部语音 / TTS 服务的地址和开关(不存盘) |

## 12. 其它

| 接口 | 主要参数 | 做什么 |
|---|---|---|
| `POST /quit` | — | 存档后退出游戏 |
| `POST /surface_line` | `op`(list/add/here/break/undo/erase/clear/row/draw)、`points` | 人工地表线:给地表判断不准的地方手画一条线 |

---

## 调试用

开发和测试用,会作弊或直接改世界,正常游玩不要调。参数见各自 usage。

- 刷 / 删物品与状态:`/debug_item`、`/debug_give`、`/debug_take`、`/debug_hp`、`/debug_kill`、`/debug_loadout`、`/debug_spawn`、`/debug_tile`、`/debug_time`、`/debug_wind`、`/debug_angler`、`/debug_downed`、`/debug_mount`、`/debug_invasion`、`/debug_dd2`、`/water_bolt_debug`、`/pumpkin_debug_grow`、`/teleport`、`/no_spawn`、`/god_toggle`、`/zenith_probe`、`/weapon_lab`
- 查看 / 导出:`/debug_npc`、`/debug_weapon_info`、`/debug_shot_trace`、`/debug_item_trace`、`/emp_hits`、`/tiles_dump`、`/tile_dump`、`/digtable`、`/trace`、`/weapon_catalog`、`/angler_spots`、`GET /debug/planner`(唯一只认 GET 的接口)
- 调参 / 记录:`/fight_rec`(战斗录像)、`/nav_calib`(寻路校准,会传送和挖)
