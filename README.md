# Raft Headless Cross-Platform Dedicated Server

基于原版 Raft（Unity 2021.3.45f2 + PlayFab Party）开发的无头专用服务端，**100% 兼容原版游戏存档（`.rgd`）与原版客户端**，支持 **Steam 好友加入** 和 **Crossplay 世界代码加入**，并提供 Windows 原生与 Linux（Wine / Docker）跨平台运行方案。

## 目录结构

- `src/RaftDedicated/` — BepInEx 5 + HarmonyX 无头服务端插件源码
  - 跳过主菜单，按配置自动加载原版存档或新建世界并开服
  - 主机幽灵化：无敌、隐身、不消耗饥饿/口渴/氧气，不阻塞玩家睡觉（`BedManager.AllPlayersSleeping`），AI 优先锁定真实玩家
  - 支持无人时自动暂停世界模拟（`PauseWhenEmpty`）与自定义帧率（`TargetFps`）以降低 CPU 占用
  - 支持自定义存档路径（`SavePath`），兼容任意原版 `.rgd` 存档导入导出
  - 内置本地 TCP 控制服务（默认 `127.0.0.1:27099`）与 `server_status.json` 状态输出
  - **非侵入式**：仅当传入 `-dedicated` 或环境变量 `RAFT_DEDICATED=1` 时激活，平时从 Steam 正常启动原版 Raft 完全不受影响
- `src/RaftServerLauncher/` — 跨平台 .NET 8 启动器与进程管理 CLI
  - Windows 原生运行 `Raft.exe -batchmode -nographics -dedicated`
  - Linux / macOS 自动通过 Wine（`WINEDLLOVERRIDES="winhttp=n,b"`）启动
  - 实时日志转发、交互式控制台命令、`Ctrl+C` / `SIGTERM` 优雅保存并关服
  - 内置原版存档扫描（`--list-saves`）、一键导入（`--import-save`）与精简打包（`--build-lite`）
- `src/Shared/` — 共享 Direct TCP 传输层与 `Raft_Network` 桥接补丁
  - 支持在启动时自由切换 `playfab`（原版）与 `direct`（直连 TCP/IP）传输模式
  - 直连模式下客户端直接使用真实 64 位 SteamID，完整保留原版 `RGD_Users.rgd` 背包/物品存档、Steam 头像与 Steam 成就功能
  - 服务端使用独立保留 HostID，与真实玩家 SteamID 永不冲突
- `src/RaftDirectClient/` — 客户端直连插件（`RaftDirectClient.dll`）
  - 安装后默认保持原版 PlayFab / Steam 联机不受影响
  - 在主菜单按 `F8`（或点击右上角 `Direct TCP Join` 按钮）即可输入 `IP:端口` 与密码直连服务端，或通过启动参数 `-direct-connect ip:port` 自动连接
- `docker/` — Linux 容器化部署文件（`Dockerfile`、`docker-compose.yml`、`start-linux.sh`）
- `build.ps1` — 一键编译打包脚本（输出到 `dist/`）

## 快速开始（Windows）

### 方式 A：生成独立精简服务端（推荐，仅 ~870 MB，不修改原版游戏）
从原版 7.4 GB 游戏目录自动提取核心逻辑并剔除全部 6.4 GB `.resS` 贴图/流媒体与 149 MB 音频资源：
```powershell
dotnet dist\RaftServerLauncher.dll --build-lite .\lite_server --world 1111 --pause-empty true
cd .\lite_server
dotnet RaftServerLauncher.dll --import-save "$env:USERPROFILE\AppData\LocalLow\Redbeet Interactive\Raft\User\User_<你的SteamID>\World\1111"

# 1) 使用 Direct TCP 模式开服（端口 27015，可随时切回 --transport playfab）
dotnet RaftServerLauncher.dll --no-install --transport direct --direct-port 27015

# 2) 使用原版 PlayFab / Steam 模式开服
dotnet RaftServerLauncher.dll --no-install --transport playfab
```

### 客户端安装（仅 Direct TCP 直连模式需要）
将 `dist/client/`（含 `RaftDirectClient.dll` 和 `install-client.ps1`）发给联机玩家，运行一次即可安装：
```powershell
.\dist\client\install-client.ps1
```
安装后正常从 Steam 启动 Raft：
- **不按按钮**：直接走原版 Steam 好友 / Crossplay 联机，完全不受影响。
- **按 `F8` 或点击右上角 `Direct TCP Join`**：输入服务器 `IP`、`端口`（默认 `27015`）和密码即可直连，使用正版 SteamID，物品存档与 Steam 成就全部正常生效。
- 也支持 Steam 启动项直连：`-direct-connect 127.0.0.1:27015 -direct-password 可选密码`。

### 方式 B：直接复用原版游戏目录

### 1. 编译（如已生成 `dist/` 可跳过）
```powershell
.\build.ps1
```

### 2. 查看并导入原版存档（可选）
列出当前机器上的原版 Raft 存档：
```powershell
dotnet dist\RaftServerLauncher.dll --list-saves
```
将原版存档复制到独立服务端存档目录（不修改你原本的存档）：
```powershell
dotnet dist\RaftServerLauncher.dll --save-path .\saves --import-save "$env:USERPROFILE\AppData\LocalLow\Redbeet Interactive\Raft\User\User_<你的SteamID>\World\<存档名>"
```
> 如果不传 `--save-path`，服务端会直接读写原版默认存档目录。

### 3. 启动无头服务端
确保 Steam 客户端已登录一个拥有 Raft 的账号，然后运行：
```powershell
dotnet dist\RaftServerLauncher.dll --world 1111 --save-path .\saves --crossplay true --pause-empty true
```
启动成功后，控制台会输出：
- `[READY] Raft Dedicated Server is LIVE!`
- `[CROSSPLAY] WORLD CODE: XXXXXX`（玩家可直接用世界代码加入，也可通过 Steam 好友列表加入）

## 控制台命令

在运行中的启动器终端直接输入，或从另一个终端通过 `--send "<命令>"` 发送：

| 命令 | 说明 |
|---|---|
| `status` | 查看服务端状态、存档名、在线人数、世界代码、暂停状态、运行时间 |
| `code` | 获取当前 Crossplay 世界代码 |
| `list` | 列出当前在线玩家名称与 PlayFab ID |
| `save` | 立即保存世界存档（原版 `.rgd` 格式） |
| `say <消息>` | 向游戏内聊天栏广播 `[Server]` 消息 |
| `kick <玩家名\|ID>` | 踢出指定玩家 |
| `pause` / `resume` | 手动暂停 / 恢复世界模拟 |
| `fps <5-120>` | 动态调整服务端模拟帧率 |
| `stop` | 优雅保存世界并退出服务端 |

## Linux / Docker 部署

由于 Raft 官方仅提供 Windows 构建且联机协议依赖 Windows 原生 `PartyWin32.dll`，Linux 服务端通过 Wine 运行：

1. 将 Windows 版 Raft 游戏目录挂载到 `docker/raft_game`，存档目录挂载到 `docker/saves`。
2. 在 Wine 前缀中登录一个拥有 Raft 的 Steam 账号（需保持登录以便生成 Steam Auth Ticket 登录 PlayFab）。
3. 启动容器：
   ```bash
   cd docker
   docker compose up -d
   docker compose logs -f
   ```
4. 远程发送管理命令：
   ```bash
   docker exec raft-dedicated dotnet /app/RaftServerLauncher.dll --send "status"
   docker exec raft-dedicated dotnet /app/RaftServerLauncher.dll --send "save"
   ```

## 配置文件 (`dist/server.json`)

首次运行会自动生成 `dist/server.json`，可直接修改默认参数：
- `GameDir`: Raft 游戏安装目录
- `WorldName`: 要加载或创建的世界名称
- `SavePath`: 自定义存档根目录（留空则使用原版默认目录）
- `GameMode`: 新建世界难度（`Normal` / `Easy` / `Hardcore` / `Creative` / `Peaceful`）
- `JoinAuth`: `AllowFriends` / `AllowAll` / `InviteOnly`
- `Crossplay`: `true` 开启世界代码联机
- `Password`: 可选房间密码
- `TargetFps`: 服务端帧率（默认 `30`）
- `AutoSaveMinutes`: 自动存档间隔（默认 `10` 分钟）
- `PauseWhenEmpty`: 无人在线时自动暂停模拟
- `ControlPort`: 本地 TCP 控制端口（默认 `27099`）
