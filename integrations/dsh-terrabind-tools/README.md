# dsh-terrabind-tools：AiTerra 的 DeepSeek Harness 插件

把 Ai terra（AiTerra）模组的本机 HTTP 接口包成 DeepSeek Harness（DSH）里的 `tb_*` 工具，让 DSH 里的 agent 直接玩泰拉瑞亚。

和直接让 agent 发 HTTP 比，这个插件多做了这些事：

- **54 个工具**：看局势（`tb_observe`、`tb_grid`、`tb_loadout`、`tb_situation`……）、寻路（`tb_nav`）、挖矿、砍树、钓鱼、存箱、合成、买卖、盖房、召 boss、撒旦军队……没有专门工具的接口用 `tb_call` 直接调。
- **长任务等待**：动作可以 `noWait=true` 发出，再用 `tb_wait` 等它结束；不发 `noWait` 时工具最多阻塞 20~30 秒，没完就转到后台继续，不会把整轮卡死。点停止会立刻取消。
- **事件流**：每个工具结果末尾附上「期间事件」（动作结束、导航到达/失败、掉血、来怪、死亡、boss、背包满……），小事折成一行计数。`tb_wait` 长轮询等事件；死亡、boss、有人在游戏里说话、用户发来新消息会把等待打断。
- **短回包**：`tb_grid` 默认一行、`tb_observe` 默认短版、`tb_loadout` 只回变化，要全量加 `full=true`，省 token。
- **防空转**：只读/等待类工具连着调 3 次后第 4 次拒绝，避免模型原地刷同一个查询。
- **一键联机**（Windows）：`tb_mp_start` 开本机专用服务器 + 1~4 个 AI 客户端，`tb_mp_status`、`tb_mp_stop` 管理；`tb_connect` 换连别的游戏。
- **工具手册**：[MANUAL.md](MANUAL.md)（卡住了怎么办、失败原因速查、不要用的接口），默认放进 agent 的系统提示词。

## 需要的东西

| 东西 | 版本 |
|---|---|
| DeepSeek Harness | 0.2.1-rc.3 起（0.2.x）。用到宿主自带的 `@deepseek-ai/dsh-tools`，插件本身没有别的依赖 |
| AiTerra 模组 | 本仓库；装法见仓库根目录 [README](../../README.md) |
| tModLoader | Steam 正式版 2026.10.3.1（模组开发测试用的版本） |
| 一键联机 | 另外要 Windows + Steam 版 tModLoader（PowerShell 脚本 `tools/mp/start-mp.ps1`） |

## 安装

1. 把仓库放在一个**长期保留**的地方（插件是按目录链接安装的，装完不能删这个目录）。按仓库 README 装好模组的话，插件就在
   `文档\My Games\Terraria\tModLoader\ModSources\AiTerra\integrations\dsh-terrabind-tools`。

2. 用 DSH 自带的命令行装进你的 profile（桌面版是 `desktop`）。在 PowerShell 里：

   ```powershell
   & "$env:LOCALAPPDATA\Programs\DeepSeek Harness\resources\runtime\cli\bin\dsh.cmd" plugin --profile desktop add "$([Environment]::GetFolderPath('MyDocuments'))\My Games\Terraria\tModLoader\ModSources\AiTerra\integrations\dsh-terrabind-tools"
   ```

   它会在 profile 的 `package.json` 里加一条 `link:` 依赖，并把 `dsh-terrabind-tools` 加进 `dsh.profile.bundles`。会出一条 pnpm 的 peerDependencies 警告，不用管（`@deepseek-ai/dsh-tools` 用宿主自带的那份）。
   如果 profile 里原来就有同名依赖，`add` 不会自动补 bundle，要自己把 `dsh-terrabind-tools` 加进 `~/.dsh/profiles/desktop/package.json` 的 `dsh.profile.bundles`。

3. **完全退出 DSH 再打开**（桌面版只在启动时组装插件）。

4. 进游戏、进世界，然后让 agent 调一次 `tb_connect`：显示「连上了，角色「xxx」在 (x, y)」就好了。之后可以从 `tb_loadout` 开始玩。

卸载：`dsh.cmd plugin --profile desktop remove dsh-terrabind-tools`，再重开 DSH。

检查插件有没有被组装进去（不启动界面）：

```powershell
& "$env:LOCALAPPDATA\Programs\DeepSeek Harness\resources\runtime\cli\bin\dsh.cmd" --profile desktop --dump-config
```

输出最后应该有 `- id: dsh-terrabind-tools`。

## 配置

都可以不配。要改就在 profile 目录的配置里给这一行加 `config`（参考 [cordis.patch.yml](cordis.patch.yml) 里的注释），或者设环境变量：

| 配置项 | 环境变量 | 默认 | 说明 |
|---|---|---|---|
| `port` | `AITERRA_PORT` | 17878 | 连哪个游戏。模组默认在 `127.0.0.1:17878` 监听；同一台电脑开多个游戏时每个端口不同（模组用环境变量 `AITERRA_HTTP_PORT` 换端口） |
| `base` | `AITERRA_BASE` | — | 完整地址，比如 `http://127.0.0.1:17879`，和 `port` 二选一 |
| `push` | `AITERRA_PUSH=1` | 关 | 事件自动推送进会话。关着时事件照样附在工具结果里，用 `tb_wait` 等；开着时 agent 空闲时重要事件会作为新消息推进会话。也可以让 agent 调 `tb_watch on=true` |
| `manual` | — | 开 | 把 [MANUAL.md](MANUAL.md) 放进系统提示词（约几千 token）。已经把手册写进自己的 AGENTS.md 的话设 `false` |
| `humanNames` | `TB_HUMAN_NAMES` | — | 真人玩家角色名的正则，比如 `^(Alice|Bob)$`。设了的话 boss 战里只有这些人说话才打断等待；不设时任何人说话都打断 |
| `repeatMax` | `TB_REPEAT_MAX` | 3 | 只读/等待类工具连着调几次后拒绝，0 = 不限 |
| `mpScript` | `AITERRA_MP_SCRIPT` | 自动 | 一键联机脚本路径。插件在仓库的 `integrations/` 下时自动用仓库的 `tools/mp/start-mp.ps1` |
| `mpRoot` | — | `文档\My Games\Terraria\AiTerra-MP` | 一键联机的存档总目录 |

优先级：插件配置 > 环境变量 > 默认值。agent 运行中也可以用 `tb_connect port=17879` 临时换连。

## 单人

1. tModLoader 里启用 Ai terra，进任意世界（聊天框会提示 HTTP 端口）。
2. DSH 里开个会话，告诉 agent 想干什么，比如「先盘点一下，然后去挖 30 个铁矿」。

## 联机

一个 agent 只控一个角色，所以联机时**每个 AI 角色要一个 DSH 会话 / agent**，各连各的端口。

**一键开（Windows）**：让 agent 调 `tb_mp_start`（或者自己在 PowerShell 里跑仓库的 `tools/mp/start-mp.ps1`）：

- 开 1 个专用服务器 + `ai_count` 个 AI 客户端（默认 2 个），每个 AI 客户端有自己的存档目录和 HTTP 端口：17878、17879……（`http_base` 可改）；AI 窗口默认静音。
- `human=true` 再开一个给你玩的窗口（那个窗口 AI 不接管）。
- 世界不存在就按 `world_size`、`difficulty`、`seed` 新建；AI 角色不存在就自动建。第一次要等模组加载 + 建世界 + 进服，**几分钟**。
- 开好后，调它的那个插件自动改连第 1 个 AI。第 2 个 AI 用另一个 agent：在它的插件配置里写 `port: 17879`，或者让它调 `tb_connect ai=2`。
- `tb_mp_status` 看谁在跑，`tb_mp_status save=true` 马上存世界，`tb_mp_stop` 存档并全部关掉（你自己的窗口要先在游戏里存档退出，或者 `force=true` 强关）。

**手动开**（任何系统）：照仓库的 [MULTIPLAYER.md](../../MULTIPLAYER.md) 开服务器和客户端，给 AI 用的客户端打开模组配置里的「AI 客户端」，再让插件连那个客户端的端口。

同一个 DSH 里给两个 agent 分别连不同端口：一个用插件配置的默认端口，另一个开局先调 `tb_connect port=17879`（`tb_connect` 换的是这个插件实例的连接，同一个 DSH 进程里的所有会话共用；要两个 agent 同时跑，最好开两个 DSH profile，各配各的 `port`）。

## 常见问题

| 现象 | 原因和办法 |
|---|---|
| 工具报 `fetch failed` / `ECONNREFUSED` | 游戏没开、没进世界，或端口不对。`tb_connect` 看现在连哪个；联机时只有开了「AI 客户端」的窗口有端口 |
| 工具报 `game_busy` | 游戏暂停或窗口失焦了，切回游戏窗口（模组配置里也能开后台运行） |
| agent 一直 `tb_wait` 没反应 | 看 `tb_wait` 回包里有没有「游戏没在跑」；或者 `tb_observe` 看有没有正在跑的任务 |
| DSH 里没有 `tb_*` 工具 | 没完全退出重开 DSH；或者 bundle 没加进 `dsh.profile.bundles`（见安装第 2 步）；`--dump-config` 看有没有这一行 |
| `tb_mp_start` 报找不到脚本 | 插件不在仓库的 `integrations/` 下，配 `mpScript` |
| `tb_mp_start` 报端口被占用 | 已经开着一个游戏，换 `http_base` / `server_port`，或先关掉那个游戏 |

全部 HTTP 接口见仓库的 [CAPABILITIES.md](../../CAPABILITIES.md)。

## 许可

和 AiTerra 仓库相同：CC BY-NC-SA 4.0，见仓库根目录。
