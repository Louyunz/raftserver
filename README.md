# Raft Headless Cross-Platform Dedicated Server

基于原版 Raft（Unity 2021.3.45f2）开发的无头跨平台专用服务端与直连客户端方案，**100% 兼容原版 `.rgd` 存档**，支持 **Direct TCP 直连** 与 **原版 PlayFab / Steam 联机** 自由切换，并支持生成约 **870 MB** 的独立精简服务端。
请注意，使用SteamEmu、SmartSteamEmu、GoldbergEmulator等模拟器在 Steam 上运行 Raft 的行为违反 Steam 用户协议，本项目也没有测试其可行性，请使用正版 Steam 账号运行raft服务端。

---

## 核心特性

- **双传输模式自由切换**：
  - `direct`（Direct TCP）：支持公网 IP / 局域网 / 组网直连，不依赖 PlayFab 中继；客户端直接使用**正版 64 位 SteamID**，完整保留原版 `RGD_Users.rgd` 背包存档、Steam 头像与 Steam 成就。
  - `playfab`（原版模式）：完整支持 Steam 好友加入与 Crossplay 世界代码。
- **主机幽灵化与零冲突**：
  - 服务端主机角色无敌、隐身、停放在木筏上方 `Y=300` 高空、使用 8 位随机纯字母名称与保留 HostID（`0x5241465453525631`），不与真实玩家 ID/昵称冲突、不消耗饥饿/口渴/氧气、不阻塞睡觉（`BedManager.AllPlayersSleeping`），AI 优先锁定真实玩家。
- **精简打包（`--build-lite`）**：
  - 从原版 7.4 GB 游戏目录自动提取核心逻辑，剔除 6.4 GB `*.resS` 贴图/流媒体与 149 MB 音频资源（插件内静音屏蔽 FMOD 与触觉音频），生成约 **870 MB** 独立服务端，**不改动原版游戏目录**。
- **交互式控制台（`raft-console` / `--attach`）**：
  - 支持实时日志流、彩色命令提示符 `raft> `、性能指标监控（FPS / 帧耗时 / CPU / 内存）、优雅存档关服，停服后控制台自动退出。
- **非侵入式插件**：
  - 服务端插件仅在传入 `-dedicated` 或 `RAFT_DEDICATED=1` 时激活；客户端插件默认保持原版 PlayFab/Steam 联机，按 `F8` 才打开 Direct TCP 直连面板。

---

## 目录结构

```text
raftserver/
├── build.ps1                         # 一键编译脚本（输出至 dist/）
├── scripts/
│   ├── deploy-linux.sh               # Linux 服务器端一键部署脚本（WineHQ / .NET 8 / systemd / raft-console）
│   └── deploy-remote.ps1             # Windows 本机一键编译、推送精简服务端并远程部署到 Linux VPS
├── src/
│   ├── RaftDedicated/                # 服务端 BepInEx 5 + HarmonyX 插件
│   ├── RaftDirectClient/             # 客户端直连插件（含 F8 UI、F9 管理员面板、一键安装脚本、玩家教程）
│   ├── RaftServerLauncher/           # 跨平台 .NET 8 启动器 & 交互式控制台
│   └── Shared/                       # 共享 Direct TCP 传输层、CheatSync 与 Raft_Network 桥接
└── docker/                           # Linux Docker 部署模板
```

---

## 一、编译与精简打包（Windows 开发机）

### 1. 编译全部组件
```powershell
.\build.ps1
```
编译产物位于 `dist/`：
- `dist/plugin/RaftDedicated.dll`（服务端插件）
- `dist/client/RaftDirectClient.dll`（客户端插件）
- `dist/RaftServerLauncher.dll`（跨平台 .NET 8 启动器与控制台）

### 2. 生成独立精简服务端（推荐，约 870 MB）
```powershell
# 生成精简服务端目录（不修改原版 Steam 游戏目录）
dotnet dist\RaftServerLauncher.dll --build-lite .\lite_server --world 1111 --pause-empty true

# 查看本机原版 Raft 存档
dotnet dist\RaftServerLauncher.dll --list-saves

# 导入原版世界存档到精简服务端
cd .\lite_server
dotnet RaftServerLauncher.dll --import-save "$env:USERPROFILE\AppData\LocalLow\Redbeet Interactive\Raft\User\User_<你的SteamID>\World\1111"
```

### 3. Windows 本机直接启动
```powershell
cd .\lite_server
# Direct TCP 模式（默认端口 27015）
dotnet RaftServerLauncher.dll --no-install --transport direct --direct-port 27015

# 或原版 PlayFab / Steam 模式
dotnet RaftServerLauncher.dll --no-install --transport playfab
```

---

## 二、Linux 云服务器部署教程（Debian 12 / Ubuntu + WineHQ）

> **重要前提**：原版 `Raft.exe` 仅提供 Windows 64 位构建且内置 Valve SteamStub 校验，必须在 **WineHQ Staging 10.x / 11.x**（64 位）下运行，并在同一 Wine 前缀中保持一个拥有 Raft 的正版 Steam 账号登录。

### 方式一：一键脚本部署（推荐）

#### A. 从 Windows 本机一键编译并远程部署到 Linux VPS（`scripts/deploy-remote.ps1`）
```powershell
# 首次完整部署（自动编译 -> 生成 870 MB 精简服 -> 流式上传 -> 远程安装 WineHQ/.NET8/systemd/raft-console）
.\scripts\deploy-remote.ps1 `
  -ServerHost "<服务器IP>" `
  -SshUser "root" `
  -SshKey "C:\path\to\id_ed25519" `
  -World "1111" `
  -DirectPort 27015 `
  -Admins "<管理员SteamID1>,<管理员SteamID2>" `
  -UploadSteamRuntime

# 后续修改代码后的秒级热更新（仅编译并上传 RaftDedicated.dll 与 RaftServerLauncher.dll 后重启）
.\scripts\deploy-remote.ps1 -ServerHost "<服务器IP>" -SshKey "C:\path\to\id_ed25519" -UpdatePluginOnly
```

#### B. 直接在 Linux 服务器上执行一键环境部署（`scripts/deploy-linux.sh`）
```bash
WORLD_NAME=1111 DIRECT_PORT=27015 TRANSPORT=direct ADMIN_STEAM_IDS="<管理员SteamID>" bash scripts/deploy-linux.sh
```
脚本会自动完成：安装 WineHQ Staging、.NET 8 Runtime、初始化 64 位 Wine 前缀、放行 `27015/tcp` 防火墙、生成 `start_steam.sh` / `run.sh` / `rcon.sh` / `raft-server.service`（带 `ExecStop=-` 防误重启）以及 `/usr/local/bin/raft-console`。

---

### 方式二：手动分步部署（参考）

### 1. 安装 WineHQ Staging、Xvfb 与 .NET 8 Runtime
> **切勿使用 Debian 12 仓库自带的旧版 `wine 8.0`**（新版 Steam CEF 与部分系统调用在 Wine 8.0 下无法登录），请安装官方 `winehq-staging`：

```bash
dpkg --add-architecture i386
apt-get update
apt-get install -y ca-certificates curl wget gnupg2 xvfb screen

mkdir -pm755 /etc/apt/keyrings
wget -qO - https://dl.winehq.org/wine-builds/winehq.key | gpg --dearmor --yes -o /etc/apt/keyrings/winehq-archive.key
# Debian 12 (bookworm)；Ubuntu 请替换为对应发行版 sources
wget -qNP /etc/apt/sources.list.d/ https://dl.winehq.org/wine-builds/debian/dists/bookworm/winehq-bookworm.sources
apt-get update
apt-get install -y --install-recommends winehq-staging
apt-get clean

# 安装轻量 .NET 8 Runtime（供 raft-console 与启动器使用）
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
chmod +x /tmp/dotnet-install.sh
/tmp/dotnet-install.sh --runtime dotnet --channel 8.0 --install-dir /opt/dotnet
ln -sf /opt/dotnet/dotnet /usr/local/bin/dotnet
rm -f /tmp/dotnet-install.sh
```

### 2. 上传精简服务端并放行防火墙
将 Windows 生成的 `lite_server/` 上传至云端 `/opt/raft-server/`，并放行 Direct TCP 端口（默认 `27015/tcp`）：
```bash
ufw allow 27015/tcp
```

### 3. 在 Wine 前缀中配置无头 Steam 常驻登录
1. 初始化 64 位 Wine 前缀（跳过 Gecko/Mono 弹窗）：
   ```bash
   export WINEARCH=win64 WINEPREFIX=/opt/raft-server/wineprefix WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=d;mshtml=d"
   xvfb-run -a /usr/bin/wineboot --init
   ```
2. 将 Windows 版 Steam 客户端运行库放至 `/opt/raft-server/steam/`，使用 Windows 版 `steamcmd.exe` 登录一次服务器专用 Steam 账号以缓存 `config/config.vdf` 令牌，并创建 `/opt/raft-server/steam/config/loginusers.vdf`（设置 `"RememberPassword" "1"`、`"AllowAutoLogin" "1"`、`"MostRecent" "1"`）与 Wine 注册表 `AutoLoginUser`。
3. 创建无浏览器后台启动脚本 `/opt/raft-server/start_steam.sh`（`-no-browser -silent` 可省下约 **1.8 GB 内存**）：
   ```bash
   #!/usr/bin/env bash
   export WINEARCH=win64
   export WINEPREFIX=/opt/raft-server/wineprefix
   export WINEDEBUG=-all
   export WINEDLLOVERRIDES="mscoree=d;mshtml=d"
   cd /opt/raft-server/steam
   exec xvfb-run -a /usr/bin/wine /opt/raft-server/steam/steam.exe \
     -noverifyfiles -nobootstrapupdate -skipinitialbootstrap -silent -no-browser -nofriendsui
   ```
   ```bash
   chmod +x /opt/raft-server/start_steam.sh
   screen -dmS steam-wine /opt/raft-server/start_steam.sh
   ```
   等待 10 秒后查看 `/opt/raft-server/steam/logs/connection_log.txt`，出现 `[Logged On] ... 'OK'` 即成功。

### 4. 配置服务端启动脚本与 `systemd` 服务
1. 创建 `/opt/raft-server/run.sh`：
   ```bash
   #!/usr/bin/env bash
   set -euo pipefail
   cd /opt/raft-server
   export WINEARCH=win64
   export WINEPREFIX=/opt/raft-server/wineprefix
   export WINEDEBUG=-all
   export WINEDLLOVERRIDES="winhttp=n,b;mscoree=d;mshtml=d"
   export RAFT_DEDICATED=1
   mkdir -p /opt/raft-server/saves

   exec xvfb-run -a /usr/bin/wine /opt/raft-server/Raft.exe \
     -batchmode -nographics -dedicated \
     -logFile "Z:\opt\raft-server\raft_unity.log" \
     -world 1111 \
     -create-if-missing true \
     -gamemode Normal \
     -transport direct \
     -direct-port 27015 \
     -max-players 10 \
     -fps 30 \
     -autosave 10 \
     -pause-empty true \
     -hide-host true \
     -control-port 27099 \
     -save-path "Z:\opt\raft-server\saves" \
     -status-file "Z:\opt\raft-server\server_status.json"
   ```
2. 创建 `/opt/raft-server/rcon.sh`（轻量本地控制客户端）：
   ```bash
   #!/usr/bin/env bash
   CMD="${1:-status}"
   exec 3<>/dev/tcp/127.0.0.1/27099 || { echo "Server control port unreachable"; exit 1; }
   printf '%s\n' "$CMD" >&3
   while IFS= read -r line <&3; do
     line="${line%$'\r'}"
     [ "$line" = "---END---" ] && break
     echo "$line"
   done
   exec 3>&-
   ```
3. 创建 `/etc/systemd/system/raft-server.service`（**注意 `ExecStop=-` 前面的减号**，避免手动 `stop` 时触发误重启）：
   ```ini
   [Unit]
   Description=Raft Headless Dedicated Server (Direct TCP)
   After=network.target

   [Service]
   Type=simple
   WorkingDirectory=/opt/raft-server
   ExecStart=/opt/raft-server/run.sh
   ExecStop=-/opt/raft-server/rcon.sh stop
   Restart=on-failure
   RestartSec=5
   TimeoutStopSec=25

   [Install]
   WantedBy=multi-user.target
   ```
   ```bash
   chmod +x /opt/raft-server/run.sh /opt/raft-server/rcon.sh
   systemctl daemon-reload
   systemctl enable --now raft-server
   ```

### 5. 安装 `raft-console` 快捷命令（支持自动拉起与自动退出）
创建 `/usr/local/bin/raft-console`：
```bash
#!/usr/bin/env bash
set -e
cd /opt/raft-server

# 自动检查并拉起 Wine Steam 客户端
if ! pgrep -fi "steam\.exe" >/dev/null 2>&1; then
  echo "[raft-console] 检测到 Steam 未运行，正在后台启动 Steam 客户端..."
  screen -S steam-wine -X quit 2>/dev/null || true
  screen -dmS steam-wine /opt/raft-server/start_steam.sh
  for i in $(seq 1 15); do
    if grep -q "Logged On" /opt/raft-server/steam/logs/connection_log.txt 2>/dev/null; then
      echo "[raft-console] Steam 登录就绪。"
      break
    fi
    sleep 1
  done
fi

# 自动检查并拉起 raft-server
if ! systemctl is-active --quiet raft-server; then
  echo "[raft-console] 检测到 raft-server 未运行，正在自动启动..."
  systemctl start raft-server
  for i in $(seq 1 25); do
    if (exec 3<>/dev/tcp/127.0.0.1/27099) 2>/dev/null; then
      exec 3>&-
      break
    fi
    sleep 1
  done
fi

exec dotnet /opt/raft-server/RaftServerLauncher.dll --attach --game-dir /opt/raft-server --port 27099 "$@"
```
```bash
chmod +x /usr/local/bin/raft-console
```

---

## 三、`raft-console` 交互控制台与命令说明

SSH 登录云端后直接运行：
```bash
raft-console
```
- **自动拉起**：若 Steam 或 `raft-server` 未运行，会自动拉起并接入实时日志流与 `raft> ` 提示符。
- **仅退出控制台（服务端保持后台运行）**：输入 `detach`、`exit` 或按 `Ctrl+C`。
- **优雅停服并自动退出控制台**：输入 `stop`（服务端会自动保存世界并退出，控制台检测停服后自动退出）。
- **单次远程命令（不进交互界面）**：`dotnet /opt/raft-server/RaftServerLauncher.dll --send "status"` 或 `/opt/raft-server/rcon.sh status`。

### 控制台命令列表

| 命令 | 说明 |
|---|---|
| `help` | 显示可用命令 |
| `status` | 查看服务端状态、传输模式、世界名、在线人数、暂停状态、实时 FPS / 帧耗时 / CPU / 内存与运行时间 |
| `code` | 查看 Crossplay 世界代码（仅 PlayFab 模式） |
| `list` | 列出当前在线玩家名称与 SteamID / PlayFab ID |
| `save` | 立即保存世界存档（原版 `.rgd` 格式） |
| `say <消息>` | 向游戏内聊天栏广播 `[Server]` 公告 |
| `kick <玩家名\|ID>` | 踢出指定玩家并断开其连接 |
| `pause` / `resume` | 手动暂停 / 恢复世界模拟（`Time.timeScale = 0 / 1`） |
| `fps <5-120>` | 动态调整服务端模拟帧率（默认 `30`） |
| `clear` | 清空控制台屏幕 |
| `detach` / `exit` | 断开控制台连接（服务端继续在后台运行） |
| `stop` / `quit` / `shutdown` | 优雅保存世界并关闭服务端 |

---

## 三（扩展）、`cheat` 分支专属：管理员权限、F9 面板与世界控制

`cheat` 分支在 `main` 全部功能基础上，额外提供了服务端权威的世界控制与客户端实时同步功能（通过 Direct TCP 自定义同步通道下发给所有在线玩家）。

### 1. 配置管理员权限（SteamID64）
只有管理员才能在游戏内打开并使用 **`F9` 管理员面板**：
- **启动参数**：在 `run.sh` 或启动器中传入 `-admins <SteamID1>,<SteamID2>`（或在 `server.json` 中设置 `"AdminSteamIds": "<SteamID1>,<SteamID2>"`）。
- **控制台动态管理**：在 `raft-console` 中随时增删管理员（实时生效并同步权限到客户端）：
  - `admin list`：查看当前管理员列表
  - `admin add <SteamID>`：添加管理员
  - `admin remove <SteamID>`：移除管理员

### 2. 游戏内 `F9` 管理员面板
- 安装 `cheat` 分支编译的 `RaftDirectClient.dll` 并连入服务器后，拥有管理员权限的玩家在游戏内按 **`F9`** 即可呼出可视化控制面板，实时调节并全服同步：
  - **巨浪控制**：平静 / 正常 / 风暴 / 超级巨浪 / 海啸 / 极限巨浪 / 自定义浪高倍率
  - **时间控制**：切换黎明 / 白天 / 正午 / 黄昏 / 夜晚 / 午夜，支持锁定/解锁时间与自定义流速
  - **天气控制**：晴天 / 阴天 / 雨天 / 暴风雨等实时切换与锁定
  - **时间倍率**：`timescale` 全局减速/加速
  - **玩家辅助**：无敌模式（God Mode）、一键满血满状态（Heal）

### 3. 控制台作弊/世界控制命令（`raft-console` 同样可用）

| 命令 | 说明 |
|---|---|
| `wave <calm\|normal\|storm\|super\|tsunami\|mega\|extreme\|reset\|数值>` | 调整海浪强度并同步给所有客户端 |
| `time <dawn\|day\|noon\|sunset\|night\|midnight\|freeze\|unfreeze\|speed\|0-24>` | 控制游戏时间、锁定时间或调节时间流速 |
| `weather <reset\|状态>` | 切换或重置天气并同步全服 |
| `god <on\|off>` | 开启 / 关闭管理员/全服无敌模式 |
| `heal` | 为在线玩家恢复生命/饥饿/口渴/氧气 |
| `timescale <倍率>` | 调整世界时间缩放倍率（如 `1.0` 正常、`2.0` 两倍速） |
| `admin <list\|add\|remove> [SteamID]` | 动态查看或修改管理员 SteamID 列表 |
| `cheats` / `cheat` | 查看当前生效的全部世界控制状态 |

---

## 四、客户端接入（Direct TCP）

玩家端完整说明见 [src/RaftDirectClient/PLAYER_GUIDE.md](src/RaftDirectClient/PLAYER_GUIDE.md)：
1. 将 `BepInEx` 与 `RaftDirectClient.dll` 安装到 Steam Raft 目录（或运行 `install-client.ps1`）。
2. **正常从 Steam 启动 Raft**（保证正版 SteamID、本地背包存档与 Steam 成就正常生效）。
3. 在主菜单按 **`F8`**（或点击右上角 `Direct TCP Join (F8)`）输入 `<服务器IP>` 与端口 `27015` 后点击 **`Connect via Direct TCP`**。
4. 也可在 Steam 启动选项中填写 `-direct-connect <服务器IP>:27015` 实现一键自动进服。
5. **切换回原版联机**：无需卸载插件，不点 `F8` 面板直接按原版方式游玩即可。

---

## 五、注意事项与常见问题

1. **Steam 账号规则**：Steam 不允许同一账号在两台机器同时玩同一游戏。服务器需使用独立的、拥有 Raft（或通过 Steam 家庭组共享副本）的正版 Steam 账号。
2. **报错退出码 `53`**：说明 `Raft.exe` 的 SteamStub 未检测到同 Wine 前缀中运行的 Steam 客户端。请确认 `screen -ls` 中 `steam-wine` 在线且 `connection_log.txt` 已 `Logged On`。
3. **BepInEx 必须启用 `HideManagerGameObject = true`**：Unity 2021 下未开启此项会导致插件控制对象在切场景时被销毁（`RaftServerLauncher` 与 `install-client.ps1` 会自动写入）。
4. **`systemd` 防误重启**：`ExecStop` 必须带 `-` 前缀（`ExecStop=-/opt/raft-server/rcon.sh stop`），否则在 `raft-console` 输入 `stop` 后 `systemd` 会误判失败并在 5 秒后自动拉起。
5. **内存与性能建议**：推荐至少 4 GB 内存 + 2~4 GB Swap；Steam 务必加 `-no-browser -silent`（节省约 1.8 GB 内存）；服务端建议开启 `-pause-empty true` 与 `-fps 30`，无人在线时自动暂停模拟并降低负载。
6. **存档兼容与迁移**：云端存档位于 `/opt/raft-server/saves/World/<世界名>/`，与原版 `.rgd` 100% 互通，随时可拷回本机 `%USERPROFILE%\AppData\LocalLow\Redbeet Interactive\Raft\User\User_<SteamID>\World\` 单人打开。
7. **不要走原版好友列表加入 Direct TCP 服**：云端 Direct 模式未通过 Steam 商店安装游戏清单，点原版 Steam 好友列表会提示「游戏版本不一致」，请统一按 `F8` 通过 Direct TCP 面板连接。
