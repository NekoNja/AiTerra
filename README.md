# Ai terra（AiTerra）

**让任何大模型（LLM）陪你玩泰拉瑞亚的 tModLoader 模组。**

模组把泰拉瑞亚的感知、寻路、挖矿、建造、战斗、钓鱼、整理背包等做成一套**本机 HTTP 接口**，再加几条**游戏内命令**。你的 AI（Claude、DeepSeek、GPT、本地模型……只要它能发 HTTP 请求）读局势、下指令，模组负责把角色真正操作出来。模组自己不连任何在线服务，也不内置任何大模型。

之前 bug 太多，所以一直没开源；现在相对稳定了，但还有很多要修，遇到问题欢迎提 issue。以后可能会上 Steam 创意工坊，目前请按下面的方法从源码装。

> English summary: Ai terra is a tModLoader mod that exposes Terraria (pathfinding, mining, building, combat, fishing, inventory…) as a local HTTP API on `127.0.0.1:17878`, so any LLM agent that can send HTTP requests can play alongside you. Build it from source with the steps below; the docs are in Chinese. Licensed under CC BY-NC-SA 4.0; selling or paid distribution requires the author's prior permission. Streams and videos made with it (monetized too) are fine without asking, as long as you credit the mod and link this repository.

---

## 最快的用法：让你的 AI 自己装

把这个仓库的 GitHub 地址发给你的 AI（需要它能在你电脑上执行命令，例如 Claude Code、Codex、Cursor 之类的编程代理），说：

> 照这个仓库 README 里「安装步骤（给 AI 看）」把 Ai terra 装好，然后进游戏后用 HTTP 接口陪我玩。

下面的步骤就是写给 AI 照做的，人也可以照着手动做。装好以后，人怎么指挥 AI 见 [玩家手册](PLAYER_GUIDE.md)。用 DeepSeek Harness（DSH）的话，另外装 [DSH 插件](integrations/dsh-terrabind-tools/README.md)，接口会变成现成的 `tb_*` 工具。

---

## 费用

模组本身免费（个人非商业使用；商用见文末「来源与许可」）。花钱的是你的 AI 调用大模型的 token：实际跑下来大约**每小时 3~5 元人民币**（看模型价格和 AI 多久看一次局势；`/state` 回包比较大，频繁拉会更贵）。

---

## 安装步骤（给 AI 看）

### 0. 需要的东西

| 东西 | 要求 |
|---|---|
| 泰拉瑞亚 + tModLoader | Steam 上的 tModLoader（免费，需要已购买泰拉瑞亚）。开发和测试用的是 Steam 正式版 **2026.10.3.1**；更新的版本没测过，编译或加载报错时先退回这个版本（tModLoader 的 GitHub Releases 有各版本的 zip）。 |
| .NET SDK | **8.0**（命令行编译需要；`dotnet --list-sdks` 里要有 8.x）。在游戏里点「构建」则用 tModLoader 自带的，不需要另装。 |
| 操作系统 | 主要在 Windows 上测试。Linux / macOS 理论上能用，没系统测过。 |
| 其它模组 | **不需要**。和「更好的体验」（ImproveGame）、Port145（1.4.5 内容移植）等一起用时有兼容处理，但都是可选的。 |

### 1. 找到 ModSources 目录

tModLoader 的模组源码目录（下文记作 `<ModSources>`）：

- Windows：`%USERPROFILE%\Documents\My Games\Terraria\tModLoader\ModSources`
- Linux：`~/.local/share/Terraria/tModLoader/ModSources`
- macOS：`~/Library/Application Support/Terraria/tModLoader/ModSources`

如果目录不存在，或者里面没有 `tModLoader.targets`：先启动一次 tModLoader，进 **创意工坊 → 开发模组**（Workshop → Develop Mods）页面，它会自动生成这两样，然后关掉游戏。

### 2. 把仓库克隆成 `AiTerra` 文件夹

文件夹名**必须**是 `AiTerra`（tModLoader 要求文件夹名 = 模组内部名）：

```bash
cd "<ModSources>"
git clone https://github.com/NekoNja/AiTerra.git AiTerra
```

### 3. 编译

二选一：

- **命令行**（推荐给 AI）：

  ```bash
  cd "<ModSources>/AiTerra"
  dotnet build -c Release
  ```

  成功后 `AiTerra.tmod` 会出现在 tModLoader 的 `Mods` 目录（`<ModSources>` 旁边的 `Mods` 文件夹）。只想检查有没有编译错误、不打包，可以用 `dotnet msbuild AiTerra.csproj -t:Compile -p:Configuration=Release`。
- **游戏里**：创意工坊 → 开发模组 → 找到 AiTerra → 构建。

编译时游戏最好是关着的（游戏开着时 `.tmod` 可能被占用，写不进去）。

### 4. 启用模组

启动 tModLoader → 模组 → 勾选 **Ai terra** → 重新加载。
AI 也可以在**游戏关着时**直接改 `Mods/enabled.json`，往数组里加 `"AiTerra"`。

### 5. 打开 HTTP 接口

- **单人游戏**：进入任何世界后自动在 `http://127.0.0.1:17878` 开始监听（只听本机），聊天框会提示端口。
- **联机**：只在**给 AI 用的那个客户端**上打开模组配置里的「AI 客户端」（AiClient）开关，该客户端就会开端口；真人玩家自己的窗口不要开。专用服务器不开端口。同一台电脑开多个游戏时，用环境变量 `AITERRA_HTTP_PORT` 给每个游戏换端口。详见 [MULTIPLAYER.md](MULTIPLAYER.md)。
- **一键联机（Windows）**：`tools/mp/start-mp.ps1` 一条命令开好服务器和两个 AI 客户端（可以再给你开一个窗口），没有角色会自动建。把它和联机提示词 [MULTIPLAYER_PROMPT.md](MULTIPLAYER_PROMPT.md) 一起交给你的 AI，说「开个联机陪我玩」，它就能自己开服、知道怎么和别的 AI 分工。

验证：

```bash
curl -s http://127.0.0.1:17878/state
```

能拿到一大段 JSON（角色位置、血量、背包、附近的怪和地形等）就说明装好了。

---

## AI 怎么用

坐标都是**物块格**（tile）坐标，x 向右、y 向下。读状态用 GET，做动作用 POST 带 JSON。

| 想做的事 | 接口 |
|---|---|
| 看局势 | `GET /state` |
| 走到某处（自动走、跳、挖、搭、钩爪、飞） | `POST /nav_recede {"gx":1234,"gy":300}`，进度 `GET /nav2/status`，取消 `POST /nav_recede_stop` |
| 等事件（任务完成、受伤、boss、玩家指令……） | `GET /events?since=<seq>&timeout_ms=20000`（长轮询），或 WebSocket `/ws` |
| 自动战斗开 / 关 | `POST /combat {"on":true}` |
| 急停所有动作 | `POST /halt` |
| 在游戏聊天框说话 | `POST /say {"text":"我去挖铁矿了"}` |
| 挖矿、钓鱼、狩猎、合成、放置、给物品、存箱子… | `/mine_item`、`/fish`、`/hunt`、`/craft`、`/place`、`/give`、`/stash` 等 |

全部接口和参数见 [CAPABILITIES.md](CAPABILITIES.md)；最准的是源码里的路由表 `Infra/HttpServerSystem.Routes*.cs` 和各个 `Infra/*Http.cs`。接口参数写错时大多会回 `{"error":"bad_params","usage":...}` 告诉你正确写法。

建议给 AI 的工作循环：

1. `GET /state` 了解自己和周围；
2. 发一个动作（寻路、挖矿、打 boss……）；
3. 用 `/events` 长轮询等结果，期间别反复拉 `/state`（省 token）；
4. 出事了（受伤、卡住、背包满）看事件里的原因再决定下一步。

### 游戏内命令（给真人玩家）

| 命令 / 按键 | 作用 |
|---|---|
| `/tb <话>` | 给 AI 下指令，例如 `/tb 帮我砍 100 个木头`。AI 会在 `/events` 里收到 `instruction` 事件（也可以 `GET /instruction` 取）。 |
| `/halt` | 让 AI 立刻停下所有动作 |
| `P` 键 | 切换手动模式：自动战斗和走位暂停，人自己操作 |
| `/ai list`、`/ai <玩家编号> bind\|unbind\|stop…` | 联机时管理 AI 玩家 |

模组配置里还能开关自动还手、boss 躲闪、后台运行（切出窗口也继续跑）、隐藏光标等。

**玩家手册**：怎么指挥 AI 定点刷怪、守护你、盖战斗平台、造房子，以及几个 AI 自己不一定想得到的功能，见 [PLAYER_GUIDE.md](PLAYER_GUIDE.md)。

---

## 目录

| 目录 | 内容 |
|---|---|
| `Nav/` | 寻路：走、跳、挖、搭、钩爪、飞行统一按帧数估价；`Nav/Core` 是纯逻辑，带离线测试 |
| `Jev/` | 战斗：选武器、瞄准、躲弹幕、boss 走位 |
| `Actions/`、`Flow/`、`Build/` | 挖矿、钓鱼、合成、建房、战斗场地等动作和流程 |
| `Perception/`、`Terrain/` | 局势快照、群系、地表线 |
| `Infra/` | HTTP 服务、事件、配置、联机 |
| `Bot/` | 憋气保护等底层反射 |
| `tests/`、`Nav/Core/tests/`、`tools/regress/` | 离线测试和游戏内回归脚本 |
| `tools/mp/` | 一键联机脚本（配合 MULTIPLAYER_PROMPT.md） |
| `integrations/dsh-terrabind-tools/` | DeepSeek Harness（DSH）插件：把接口包成 `tb_*` 工具，带事件流、长任务等待和一键联机。用 DSH 的话照它的 README 装 |

---

## 鸣谢

- **[TerraBlind](https://github.com/Reisenbug/TerraBlind)（作者 Stardust）**：Ai terra 是从 TerraBlind 起步的。用本机 HTTP 接口让游戏外的 AI 操控泰拉瑞亚角色的思路，以及最早的寻路、物理模拟、感知、HTTP 服务骨架，都来自 TerraBlind。没有它就没有这个模组，非常感谢。
- **[tModLoader](https://github.com/tModLoader/tModLoader)**：模组加载器和开发工具。
- **[泰拉瑞亚 Wiki](https://terraria.wiki.gg/zh/)**：职业配装数据和大量游戏规则的参考。
- **Re-Logic**：泰拉瑞亚的开发商。

---

## 来源与许可

Copyright (C) 2026 NekoNja&鱼在试

本仓库按 **知识共享 署名-非商业性使用-相同方式共享 4.0（CC BY-NC-SA 4.0）** 发布，详见 [LICENSE](LICENSE)。简单说：

- 可以免费下载、使用、修改、转发；转发或发布改版时要署名（NekoNja&鱼在试 + 本仓库地址），改版也要按同样的许可发布。
- **商用须事先取得作者同意**：出售本模组或改版、打包进收费产品或整合包等。需要商业授权请在 GitHub 上联系 NekoNja。
- **直播、做视频可以直接用，有收入也行，不用申请**，只要在直播间简介、视频简介或内容里写明出处：`使用模组 Ai terra（作者 NekoNja&鱼在试）：https://github.com/NekoNja/AiTerra`
- 不带收入的个人游玩、学习研究、非盈利分享不用申请。
- 本作品按原样提供，不提供任何担保。

本模组最初基于 Stardust 的 [TerraBlind](https://github.com/Reisenbug/TerraBlind)，之后大量改写和新增，底层也在逐步重写。源自 TerraBlind 的那部分代码原本以 MIT 许可发布，其版权声明和许可文本保留在 [LICENSES/TerraBlind-MIT.txt](LICENSES/TerraBlind-MIT.txt)。

`Data/class_setups.json` 和 `Data/weapon_priority.json` 里的职业配装阶段整理自泰拉瑞亚 Wiki「职业设置」页，Wiki 内容是 CC BY-NC-SA 3.0，改编后随本仓库按 4.0 发布，见 [LICENSES/Terraria-Wiki-CC-BY-NC-SA-3.0.txt](LICENSES/Terraria-Wiki-CC-BY-NC-SA-3.0.txt)。部分游戏规则（钓鱼掉落、交互距离等）照原版泰拉瑞亚的行为实现，泰拉瑞亚及其素材版权归 Re-Logic 所有。除创意工坊预览图 `icon_workshop.png` 里的一块游戏画面外，本仓库不包含任何游戏素材；这张图只用于创意工坊页面，不打进模组包。
