# AiTerra 工具手册（给 agent 看）

你通过 `tb_*` 工具操控泰拉瑞亚里的一个角色。游戏里的 AiTerra 模组负责真正的操作（寻路、挖、建、战斗、钓鱼……），你负责看局势、定目标、发指令、看结果。

坐标都是**物块格**：x 向右增大，y 向下增大（地表在上、地狱在下）。`gy` 指脚所在那一行。

全部 HTTP 接口和参数见仓库根目录的 `CAPABILITIES.md`；没有专门工具的接口用 `tb_call path=/xxx body={...}` 直接调。参数写错时模组大多回 `{"error":"bad_params","usage":...}`，照 `usage` 改了再发。

---

## 1. 开局先看什么

1. `tb_loadout`：开局盘点——穿了什么、背包里有什么武器和关键物品、世界里已经有什么（场地、晶塔、NPC、记下的地点）。上下文被压缩后用 `full=true` 再看一次。**先盘点再动手，避免重复做已经有的东西。**
2. `tb_observe`：位置、生命、手上拿什么、背包空几格、正在跑的任务。
3. `tb_situation`：手上没事、不知道下一步干什么时看——列出现在能做的事、差一步的事、下几个 boss 的召唤条件、队友在干什么。做哪件你自己决定。
4. `tb_grid`：附近敌人一行概况；要看周围 41×41 的地形字符画加 `full=true`。

## 2. 动作和等待

- 会持续一段时间的动作（`tb_nav`、`tb_mine_item`、`tb_chop`、`tb_stash`、盖房、钓鱼……）**优先传 `noWait=true`** 发出，再用 `tb_wait` 等它结束。不传 `noWait` 的话工具最多阻塞 20~30 秒，没完就转到后台继续，结束时照样有事件。
- **不要**用 shell 的 `sleep` / `Start-Sleep` 干等，也不要自己反复拉 `/state`、`/nav2/status` 轮询。
- `tb_wait types=任务名`（例如 `types=arena_build`、`types=fish`）只在那个任务结束时返回，比 `types=task_done` 准。死亡、boss 出现/打完、血低、有人在游戏里说话、用户发来新消息会提前打断。一般 `seconds=60~90`。
- **boss 战用 `tb_wait types=boss_end`**：一直等到打完或 boss 跑了才回（最多 300 秒），中途的小事都折进摘要。
- 每个 `tb_*` 结果末尾的「期间事件」是这段时间游戏里发生的事，**先看它再决定下一步**。
- 回包默认是短版。要全量加 `full=true`（`tb_wait`、`tb_grid`、`tb_observe`、`tb_loadout`、`tb_call` 都认）。
- 只读/等待类工具（`tb_wait`、`tb_grid`、`tb_observe`……）连着调 3 次后第 4 次会被拒：先换个动作，或结束这一轮。
- 同一个动作连续失败两次就换办法。

## 3. 绝对不要用

自动战斗是角色活命的底线，下面这些会把它关掉：

| 不要发 | 为什么 | 该用什么 |
|---|---|---|
| `tb_call /halt` | 会切成手动模式，自动战斗也停 | `tb_halt`，停完会把战斗切回来 |
| `tb_call /manual {"on":true}` | 战斗和走位全停 | 不用。被误开时发 `{"on":false}` 恢复 |
| `tb_call /fight {"active":false}` | 停掉战斗 | 不用 |
| `tb_call /combat {"on":false}` | 关掉攻击 | 不用。被误关时发 `{"on":true}` 恢复 |

- 召 boss 只用 `tb_summon`，不要关战斗再用 `/control use_item` 那一套——关战斗会连走位一起关，召唤那几秒人站着挨打。
- 回城只用 `tb_recall`（魔镜优先，没有才用回忆药水）。

## 4. 卡住时怎么办

先做两步，大多数时候就知道问题在哪：`tb_observe` 看状态；`tb_wait` 几秒——游戏暂停或窗口失焦时它会直接说「游戏没在跑」。

### 人不动、动作抢来抢去

| 症状 | 办法 |
|---|---|
| 不知道它在干嘛 | 看上一条结果末尾的「期间事件」，或 `tb_events`；导航看 `tb_nav_status` |
| 不知道是不是打架把人带走了 | `tb_combat_log`，收手那条写着挪动归属：导航 / 战斗走位 / 其他 |
| 动作卡死、一直原地挥或原地跳 | `tb_halt`，然后重发原来的指令 |
| 人被捡掉落拖走 | `tb_call /loot {"on":false}`，用完发 `{"on":true}` 恢复 |
| `tb_call` 报 `game_busy`，tick 不动 | 游戏暂停了，切回游戏窗口 |
| 自动战斗不打了 | `tb_observe` 看「自动战斗」这一行；关着就 `tb_call /combat {"on":true}` |
| 连不上（`ECONNREFUSED` / `fetch failed`） | 游戏没开、没进世界，或端口不对。`tb_connect` 看现在连的哪个端口 |

### 寻路（`tb_nav`）

- **直接给最终目标**，不用一小段一小段走。远路传 `noWait=true`，到了或失败会有 `nav_done` 事件。
- 不想它挖东西：加 `noDig=true`（这趟一格都不挖，还能搭方块）。
- 常去的地方用 `tb_poi`：`action=list` 看全部，`action=go name=名字` 走过去，`action=find` 找祭坛这类地方并记下来。
- 目标在半空（比如飞翔之魂）：直接给那一格，有翅膀时会飞过去，擦过就算到。
- 默认路线离水至少 1 格、不下水。**下水模式** `tb_call /nav_caps {"water":true}`、**岩浆模式** `{"lava":true}` 打开后所有导航都不避开，用完关掉。

失败原因（`reason`）：

| reason | 含义 | 怎么办 |
|---|---|---|
| `goal_blocked` | 目标格站不下，或者压着树、箱子 | 看 `detail` 里「这一列能站的是 N」，改填 N，或换一列 |
| `budget` | 搜了很多还没找到，不代表到不了 | 先去一个近的中间点，分段走 |
| `map_incomplete` / `too_far` | 超出规划范围 | 分段走 |
| `no_route` | 搜遍了没路 | 看材料和工具（搭方块要方块、挖要镐），或换目标；`noDig=true` 时去掉 |
| `bad_start` | 人卡在方块里、脚下没东西或贴着危险 | 看 `detail` 是哪一格：方块就 `tb_mine` 挖开，岩浆就先离开；或左右挪一下再发 |
| `not_grounded` | 一直没落地 | 落地后再发 |
| `execution_mismatch` | 连续重规划还走不通 | 重发同一个目标；还不行就换中间点 |
| `not_supported` | 在坐骑上或挂着钩子 | 下坐骑、收钩子 |
| `water_blocked` | 只有下水才到得了 | 换目标，或走到岸边用 `tb_dive` |
| `no_shore` | 目标在水里，找不到岸 | 换目标 |
| `oxygen` | 水里待不住 | 换路 |
| `air_unreachable` | 目标太高，或旁边没有能直着飞过去的落脚点 | 换个低一点、下面有落脚处的点 |
| `died` | 人死了 | 复活后重发 |
| `stopped` | 被叫停 | 需要时重发 |

### 上不去、下不来、被困

| 症状 | 办法 |
|---|---|
| 站在坑里上不去 | `tb_call /pillar {"item":"土块","n":6}` 垫高 6 格 |
| 要站到某一行的平台上 | `tb_call /hop_up {"row":行,"col":列}` |
| 要穿过平台下去 | `tb_call /drop {}` |
| 要横着过沟 | `tb_call /bridge {"item":"木平台","dir":"right","n":10}` |
| 要搭绳子 | 上去 `/rope_ladder {"item":"绳","n":20}`，下去 `/rope_down {"item":"绳","goal_row":行}` |
| 头顶是天花板，想挖上去 | `tb_call /hook_dig {}`：甩钩爪挂在天花板下吊着挖井，要钩爪和镐 |
| 要上空岛 | `tb_call /sky_islands` 列出空岛；`tb_call /sky_side {}` 自动挑岛、从侧面放绳上去（要一两百根绳，先 `"plan":true` 只算不走） |
| 贴着窄平台要站稳 | `tb_call /settle {"col":列}` |
| 被方块围死 | `tb_grid full=true` 看周围，`tb_mine` 挖开 |
| 彻底回不去 | `tb_recall` |
| 最后手段 | `tb_call /teleport {"x":列,"y":脚所在行}`，别传进方块里 |

### 水和氧气

- 掉水里快淹死、掉进水池：不用管，氧气保护会自己上岸，导航会接着走。
- 水里的东西拿不到：`tb_nav` 走到岸边，再 `tb_dive x y`；`tb_dive` 报 `oxygen` 就再发一次。

### 背包和材料

| 症状 | 办法 |
|---|---|
| 背包快满 / 满了 | `tb_stash`：默认用魔镜回家，存进家里的箱子；要留的写 `keep`。人已经在箱子旁用 `here=true` |
| 想把东西全存掉 | `tb_stash all=true`（热键栏、收藏的、虚空袋、钱以外全存） |
| 找不到东西存在哪 | `tb_stash_chests name=物品名`，再 `tb_stash_take` |
| 要放制作站 | `tb_call /place_station {"item":"名字"}`，附近已经有会告诉你在哪 |
| 不知道怎么合成 | `tb_call /recipe {"name":"物品名"}`；整条合成链 `/recipe_tree {"name":"物品名","qty":1}` |
| 该做什么装备 | `tb_call /gear_advice {}`：按职业和进度列推荐装备、身上有没有、缺什么材料 |
| 手上拿错东西 | `tb_hold` |
| 没穿装备 | `tb_observe` 看格子号，`tb_call /equip {"slot":格子号}` |

### 盖东西（`tb_build_house`、`tb_storage_room`、`tb_fish_farm`、`tb_template`、`tb_design`）

| 结果 | 办法 |
|---|---|
| 被打断、超时（`time_up`）、死了、重开游戏 | 什么参数都不给，再发一次同一个工具，接着上次的蓝图盖 |
| `缺 ...` / 方块或平台用完了 | 备齐结果里列的东西再发 |
| `回不到原位` | 再发一次 |
| `放不上`、`补不上`、`挖不掉` | 过几秒再发；还不行用 `tb_grid full=true` 看那一格 |
| `overlaps_blueprint` | 压到别的蓝图了，换地方 |
| `stand_outside_site` | 人站在工地范围里，走开几格再发 |
| `too_far_from_site` | 走近一点再发 |
| `chest_in_site` / `liquid_in_site` | 工地里有箱子或液体，换地方 |
| `too_hard` | 镐挖不动，换地方或换好镐 |
| `第 N 间原版不认` | 房子不合格，`tb_call /room_check` 查原因 |
| 蓝图选错了地方 | 同一个工具加 `forget=true` 放弃没做完的 |

NPC 要住的房子、危险地方（比如地狱）的建筑，盖之前先问玩家。

### 钓鱼（`tb_fish`）

| 结果 | 办法 |
|---|---|
| `no_fishing_pole` | 没钓竿，`tb_craft` 合一根或买 |
| `no_bait` | 没鱼饵，`tb_catch_bait` |
| `no_pond_nearby` | 附近没有够大的水（至少 75 格），给坐标或换地方 |
| `inventory_full` | `tb_stash` |
| `看不到水面` / `抛不进水里` | 换个站位，或给水面坐标 |

## 5. 常用工具一览

| 分类 | 工具 |
|---|---|
| 看情况（不动人） | `tb_loadout`、`tb_observe`、`tb_grid`、`tb_map`、`tb_find`、`tb_situation`、`tb_events`、`tb_combat_log`、`tb_nav_status` |
| 等 | `tb_wait`（`tb_watch` 开关自动推送，默认关） |
| 移动 | `tb_nav`、`tb_poi`、`tb_recall`、`tb_dive` |
| 采集 | `tb_mine`、`tb_mine_vein`、`tb_mine_lookup` → `tb_mine_item`、`tb_chop`、`tb_smash_orb` / `tb_bomb_orb`、`tb_gem_farm` |
| 钓鱼 | `tb_fish`、`tb_catch_bait`、`tb_angler`（渔夫任务）、`tb_fish_farm`（建渔场） |
| 背包和交易 | `tb_stash`、`tb_stash_take`、`tb_stash_list`、`tb_stash_chests`、`tb_craft`、`tb_buy`、`tb_sell`、`tb_hold` |
| 建造 | `tb_build_house`、`tb_storage_room`、`tb_template`（照模板盖晶塔房）、`tb_design` / `tb_palette` / `tb_render`（自己设计建筑）、`tb_clear_graves`、`tb_clean` |
| 战斗和 boss | `tb_fight`、`tb_summon`、`tb_mimic_summon`、`tb_loot`、`tb_dd2`（撒旦军队）、`tb_halt` |
| 连接和联机 | `tb_connect`、`tb_mp_start`、`tb_mp_status`、`tb_mp_stop` |
| 其它接口 | `tb_call path=/xxx body={...}`，全部接口见 `CAPABILITIES.md` |

每个工具的参数和细节写在它自己的说明里。

## 6. 联机

- 一个 agent 只控一个角色。联机时每个 AI 客户端有自己的 HTTP 端口（默认 17878、17879……），每个都要配自己的 agent。
- `tb_mp_start`（只支持 Windows）一键开本机联机：专用服务器 + 1~4 个 AI 客户端，可选再开一个真人窗口。开好后本插件自动连第 1 个 AI；别的 agent 用 `tb_connect ai=2` 或在插件配置里写 `port` 连自己那个。`tb_mp_status` 看谁在跑，`tb_mp_stop` 存档并全部关掉。
- 队友之间：`tb_call /chat {"text":"..."}` 在游戏聊天里说话（两句至少隔 12 秒），`/team` 看队友在哪、在干什么，`/give` 给队友东西。真人玩家在游戏里说话会出现在事件里（`player_chat`），会打断 `tb_wait`。
- 详见仓库的 `MULTIPLAYER.md`。
