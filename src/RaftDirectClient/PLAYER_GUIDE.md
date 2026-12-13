# Raft 专用服务器 — 玩家快速接入教程

## 服务器信息
- **服务器地址（IP）**：`<服务器IP>`
- **端口（TCP）**：`27015`
- **密码**：无（如服主设置了密码请向服主获取）

> 本联机方式使用 **正版 Steam 账号 ID**，**完整保留你的原版背包/物品存档、Steam 头像与 Steam 成就**，且**不影响平时正常玩单人或原版好友联机**。

---

## 第一步：安装客户端插件（仅需一次，约 10 秒）

1. 解压服主发给你的 `RaftDirectClient-Package.zip`。
2. 右键 `install-client.ps1` → 选择 **「使用 PowerShell 运行」**（或在文件夹地址栏输入 `powershell` 回车，然后执行）：
   ```powershell
   .\install-client.ps1
   ```
   - 如果你的 Raft 不在默认 Steam 路径，请手动指定目录：
     ```powershell
     .\install-client.ps1 -RaftDir "你的Raft安装路径，例如 E:\SteamLibrary\steamapps\common\Raft"
     ```
3. 看到 `[OK] Installed RaftDirectClient.dll` 即表示安装成功。

*(手动安装方式：直接把压缩包里的 `bepinex\` 文件夹内所有文件复制到 Raft 游戏根目录，再把 `RaftDirectClient.dll` 放到 `Raft\BepInEx\plugins\` 目录即可。)*

---

## 第二步：进入服务器游玩

1. **正常通过 Steam 启动 Raft**（务必通过 Steam 启动，确保你的 SteamID 与成就生效）。
2. 进入游戏**主菜单**后，点击屏幕右上角的 **`Direct TCP Join (F8)`** 按钮（或直接按键盘 **`F8`** 键）。
3. 填写连接信息：
   - **Server IP**：`<服务器IP>`
   - **TCP Port**：`27015`
   - **Password**：留空（或填服主密码）
4. 点击 **`Connect via Direct TCP`**，等待几秒加载完世界即可进入木筏游玩！

> **提示**：
> - 连接信息会自动保存，下次进游戏按 `F8` 直接点 `Connect via Direct TCP` 即可。
> - 如果不想每次手动点，可以在 Steam → 右键 Raft → **属性 → 启动选项** 中填入：
>   ```text
>   -direct-connect <服务器IP>:27015
>   ```
>   启动游戏后会自动直连进服（想恢复正常模式时删掉该启动选项即可）。

---

## 如何切回原版 Steam / PlayFab 联机？
- **无需卸载插件**！在主菜单不点 `Connect via Direct TCP`（或点面板里的 `Reset to PlayFab Mode`），直接点原版的「加载游戏 / 加入游戏」就是 100% 原版模式。

---

## 常见问题
- **主菜单按 `F8` 没反应？**
  - 检查 Raft 根目录是否有 `winhttp.dll` 和 `BepInEx\plugins\RaftDirectClient.dll`。
  - 如果有杀软误报拦截了 `winhttp.dll`（BepInEx 加载器），请添加信任或重新运行 `install-client.ps1`。
- **提示「Steam: NOT LOGGED IN」按钮无法点击？**
  - 请先登录 Steam 客户端，并通过 Steam 启动 Raft。
- **点原版「加入游戏」里的好友提示版本不一致？**
  - 请不要走原版 Steam 好友列表加入，直接按 **`F8`** 使用 **Direct TCP Join** 面板连接 `<服务器IP>:27015`。
- **退出游戏会丢物品吗？**
  - 不会。Raft 的玩家背包/装备按你的正版 SteamID 保存在本地，且服务端每 10 分钟及玩家离开时都会自动同步保存。
