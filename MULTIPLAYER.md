# 联机：真人玩家 + AI 玩家

服务器和所有客户端装**同一版本**的 AiTerra。每个 AI 用一个独立的 tModLoader 客户端（独立的玩家存档），和真人一样加入服务器。

## 最快的用法：交给你的 AI

把这两个文件交给你的 AI（能在你电脑上执行命令的那种，例如 Claude Code、Codex、Cursor）：

- [tools/mp/start-mp.ps1](tools/mp/start-mp.ps1)：一键开联机（Windows）。
- [MULTIPLAYER_PROMPT.md](MULTIPLAYER_PROMPT.md)：联机提示词，每个 AI 玩家一份，讲清楚怎么分工、怎么跟真人说话。

然后说：

> 用 tools/mp/start-mp.ps1 开一个联机（两个 AI，再给我开一个窗口），开好以后照 MULTIPLAYER_PROMPT.md 当其中一个 AI 陪我玩。

另一个 AI 玩家可以是另一个会话或另一个模型，给它同一份提示词，端口换成第二个。

## 一键开联机（Windows）

先照 README 把 AiTerra 装好、在 tModLoader 里启用。然后在 PowerShell 里：

```powershell
& "<ModSources>\AiTerra\tools\mp\start-mp.ps1"
```

它会依次：

1. 开一个专用服务器（端口 7777）。世界文件不存在就新建（默认叫 AiTerraWorld，中号、经典难度），建世界要几分钟。
2. 开两个 AI 客户端，各自进服：
   - HTTP 地址：第 1 个 `http://127.0.0.1:17878`，第 2 个 `http://127.0.0.1:17879`。
   - 「AI 客户端」开关自动打开，窗口静音。
   - 没有角色就自动建一个新角色（经典难度、铜制工具），名字默认 AI-1、AI-2。
3. 等两个 AI 都进了世界，打印每个 AI 的地址。

每个游戏进程用 `<文档>\My Games\Terraria\AiTerra-MP` 下单独的存档目录（Server、AI1、AI2、Human），模组和设置从你平时的 tModLoader 存档目录复制过去，不会动你原来的存档。

常用参数：

| 参数 | 作用 |
|---|---|
| `-Human` | 再给你开一个窗口（AI 不接管）。默认新建角色 `-HumanName`；想用自己已有的角色写 `-HumanPlayer "<路径>\xxx.plr"` |
| `-AiCount 1` | 只开 1 个 AI（最多 4 个） |
| `-AiNames "小红","小蓝"` | AI 角色名 |
| `-World 名字`、`-WorldSize 1/2/3`、`-Difficulty 0/1/2/3`、`-Seed 种子` | 世界名；新建时的大小（小/中/大）、难度（经典/专家/大师/旅行）、种子 |
| `-ServerPort`、`-HttpBase`、`-BotBase` | 端口被占时换一组 |
| `-SourceDir` | 从哪个 tModLoader 存档目录复制模组和设置（默认 `<文档>\My Games\Terraria\tModLoader`） |
| `-Root` | 联机存档放哪（默认 `<文档>\My Games\Terraria\AiTerra-MP`） |
| `-KeepSound` | AI 窗口不静音 |

其它命令：

- `-Status`：看哪些进程在跑、每个 AI 的地址。
- `-Save`：马上存世界（服务器每 10 分钟也会自动存）。
- `-Stop`：先存世界，AI 客户端存角色退出，最后关服务器。你自己的窗口要先在游戏里存档退出，否则加 `-Force` 直接关（不存你的角色）。

找不到 tModLoader 时加 `-TmlDir "<Steam 库>\steamapps\common\tModLoader"`。

## Linux / macOS

脚本只做了 Windows 版。其它系统照下面手动开（tModLoader 安装目录里有 `dotnet`，也可以用系统的 .NET 8）：

```bash
TML="<tModLoader 安装目录>"; MP="$HOME/AiTerra-MP"
# 1. 服务器（第一次没有世界时，加 -config 指向一个写了 world=…、autocreate=2、worldname=… 的文本文件来新建）
"$TML/dotnet/dotnet" "$TML/tModLoader.dll" -server -tmlsavedirectory "$MP/Server" -world "$MP/Server/Worlds/AiTerraWorld.wld" -port 7777 -players 8 -noupnp
# 2. 每个 AI 客户端：单独的存档目录、HTTP 端口、桥端口；没有角色文件时 AITERRA_NEW_PLAYER 会让模组自动建一个
AITERRA_HTTP_PORT=17878 AITERRA_BOT_PORT=7781 AITERRA_NEW_PLAYER="AI-1" \
  "$TML/dotnet/dotnet" "$TML/tModLoader.dll" -tmlsavedirectory "$MP/AI1" -join 127.0.0.1 -port 7777 -player "$MP/AI1/Players/ai1.plr"
```

每个存档目录里要有：`Mods/enabled.json`（含 `"AiTerra"`），不是从创意工坊装的话还要 `Mods/AiTerra.tmod`；AI 客户端的 `ModConfigs/AiTerra_Config.json` 写 `{"AiClient": true}`。第二个 AI 换成 AI2、17879、7782。

## 设置

- **AI 的客户端**：模组配置里打开「AI 客户端」（`AiClient`），保存后立即生效，不用重新加载。只有开了它的客户端会在本机开 HTTP 端口。关掉时会停止任务、解除绑定。
- **真人自己的客户端**：`AiClient` 保持关闭，AI 不会接管这个窗口。
- **服务器**：不开 HTTP 端口，只负责转发。

## 自己手动开时要注意的

一键脚本做的就是这些，自己开（或者在别的电脑上开服务器）时照着做：

- 每个游戏进程用不同的 `-tmlsavedirectory <目录>`，不然配置和角色会互相覆盖。
- 环境变量 `AITERRA_HTTP_PORT`：给每个 AI 客户端分一个 HTTP 端口，AI 分别连自己那个。接口和单人一样。
- 环境变量 `AITERRA_BOT_PORT`：模组底层的桥默认也用 7777，和服务器端口撞，同机开多个客户端时每个都要换一个。
- 客户端用 `-join <IP> -port 7777 -player <角色文件路径>` 自动进服；`-player` 最好写完整路径。
- 窗口不在前台也照常跑（模组配置里的后台运行）。

## 多个 AI 之间协作的接口

| 接口 | 作用 |
|---|---|
| `POST /chat {"text":...}` | 走原版聊天发给所有人（带角色名）。别人说的话会变成 `player_chat` 事件。有限频（两句至少隔 12 秒）。 |
| `GET /team` | 只看自己和队友：位置、血量、手上拿的、在干什么，比 `/state` 小得多。`POST /intent {"text":...}` 写自己的打算给队友看。 |
| `POST /give {"item":...,"count":...,"to":...}` | 两人找块空地站好，把东西交给队友。 |
| `POST /need` | 缺材料时让队友送；任务报缺料时也会自动发。 |
| `GET /jobs` | 没做完的场地、房子、直通车，谁在做、怎么接手。 |
| `/arena_build {"part":"left"\|"right"\|"help"}` | 两人分头建战斗场地。 |

## 真人在聊天栏管理 AI

```text
/ai list
/ai 1 bind
/ai 1 status
/ai 1 fight
/ai 1 goto 100 200
/ai 1 stop
/ai 1 unbind
```

把 `1` 换成 `list` 返回的玩家编号，`goto` 用物块格坐标。没绑定的 AI 谁先申请归谁；绑定后只有所有者能下指令。解绑或所有者掉线会停止任务；AI 重连后要重新绑定。

## 已知限制

- 联机客户端只知道自己身边同步过来的地图，远处的地形可能是空的。
- 测试用的 `/debug_spawn` 在联机客户端上不可用（怪由服务器生成）。
- 联机下 NPC 住房、商店等分支没有逐项验证过。
