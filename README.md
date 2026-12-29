# EmuWarden

在 Windows 上多开雷电或 MuMu，EmuWarden 让多个 AI 并行读屏、按实例独占 ADB 写入，你一接手就让路，还能空闲自动关机、提醒雷电内存超限，并通过 MCP 用低 Token 的 UI 树或 OCR 读屏。

[![MIT License](https://img.shields.io/badge/license-MIT-green)](LICENSE)
![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-blue)
[![GitHub Release](https://img.shields.io/github/v/release/Jiuhau/emuwarden)](https://github.com/Jiuhau/emuwarden/releases/latest)

**简体中文** | [English](README.en.md) | [日本語](README.ja.md)

**PowerShell 一行安装** · 信任仓库脚本后运行。默认装最新版，指定版本在行末加 `-Version <发布标签>`。缺少同版 `.zip.sha256` 或校验不符即停止。安装会中断现有 ADB 会话。

```powershell
& ([scriptblock]::Create((Invoke-RestMethod https://raw.githubusercontent.com/Jiuhau/emuwarden/main/scripts/bootstrap.ps1)))
```

![可选配套工具 Agent Console 的 EmuWarden 页面，展示模拟器占用状态和拦截记录（演示数据）。](docs/images/console-page.png)

<sub>可选配套工具 Agent Console 的 EmuWarden 页面，展示模拟器占用状态和拦截记录（演示数据）。</sub>

## 核心能力

| 功能 | 行为 |
| --- | --- |
| ADB 网关与读写锁 | 网关监听 `127.0.0.1:5037`，将请求转发至本机 ADB 服务（15037）。只读命令并行执行。写入按实例独占，冲突时返回持有者和空闲时长。未知命令按写入处理。多实例运行时，写入需指定 `adb -s <序列号>`。 |
| 人工优先 | 在模拟器画面内操作时，AI 前台操作暂停 30 秒。可通过气泡或托盘持续接管或释放。暂停或接管期间，强制关机和重启请求也会被拒绝。 |
| MCP 工具 | `status` 查询状态，`power` 管理电源，`acquire` 独占实例，`release` 释放占用，`read` 截屏、识别文字或等待指定文字出现。 `app` 管理应用和剪贴板。 |
| 空闲关机 | 默认连续空闲 5 分钟后关机，最后 60 秒可取消。读写操作、逆向工具活动、人工操作和远程会话均计为活动。持续接管期间暂停计时。 |
| 内存告警 | 雷电虚拟机私有内存超过 6 GiB 时通知当前 AI 持有者，此后每增加 1 GiB 再提醒。阈值可配置，告警不触发重启。 |

- `read(device="ld:0", mode="ui_tree", fallback="ocr")` — 按原屏坐标返回控件和点击中心，可按文字、描述、ID、类名或中心所在区域筛选。游戏没有原生控件时可回退 OCR。
- `app(device="ld:0", action="foreground")` — 查询前台和第三方包，按包名启动、强停、清数据或卸载，按绝对路径安装 APK。剪贴板需系统支持 `cmd clipboard`。写入遵守独占锁和人工优先，清数据和卸载会丢数据。
  - `foreground`, `list`, `clipboard_get`, `clipboard_set(text)`
  - `launch(package)`, `force_stop(package)`, `clear(package)`, `uninstall(package)`, `install(apk)`

## 配套项目

| 项目 | 职责 |
| --- | --- |
| [agent-console](https://github.com/jiuhau/agent-console) | 管理代理任务和插件，展示模拟器状态。 |
| [herdwarden](https://github.com/jiuhau/herdwarden) | 管理 Herdr 窗口和任务调度，提供窗口名与任务信息。 |
| [emuwarden](https://github.com/jiuhau/emuwarden) | 独立运行，管理模拟器访问和电源。 |

## 安装与校验

支持 64 位 Windows 10/11、雷电 9 或 MuMu 12。安装包内置运行库和 Python，支持离线安装。可执行文件未签名。

1. 从[最新发布](https://github.com/Jiuhau/emuwarden/releases/latest)下载 `emuwarden-<版本>.zip`。
2. 在下载目录运行以下 PowerShell 命令，将占位符替换为实际版本号。

   ```powershell
   Get-FileHash -Algorithm SHA256 -LiteralPath ".\emuwarden-<版本>.zip"
   ```

3. 将完整哈希值与该版本发布页的 SHA-256 核对。若不一致，停止安装。
4. 解压后在解压目录执行 `install.cmd`。安装后自动启动并接管 5037，会中断正在运行的 ADB 会话。

- 默认安装目录 `%LOCALAPPDATA%\Programs\EmuWarden`
- 数据目录 `%LOCALAPPDATA%\EmuWarden`

## 使用与维护

直接使用 `adb` 即可。托盘菜单可设置开机启动、关闭自动关机或强制释放占用。气泡显示当前持有者和操作。 隐式占用在持有者连续 10 分钟未发命令后释放。显式占用依赖心跳。紧急更新可用 `priority="update"` 请求优先接管。

在安装目录执行以下命令注册 MCP 服务 `emuwarden`，然后重启客户端。将 `claude` 替换为 `codex` 或 `agy` 可注册其他客户端。Kimi 需手动粘贴生成的 JSON。

```cmd
mcp-clients.cmd register claude
```

若自动发现失败，网关不会接管 5037。在数据目录的 `config.json` 中设置 `LdPlayerDir` 或 `MuMuDir`，重启 `EmuWarden.exe`。ADB 版本冲突时使用模拟器自带的 `adb.exe`。

使用 `install.cmd --root <目录>` 指定安装位置。更新失败时自动回滚至上一版。

更新时重新运行 `install.cmd`，保留设置和记录。安装目录下的 `doctor.cmd` 执行只读检查。用 `uninstall.cmd` 预览卸载范围，执行 `uninstall.cmd --yes` 确认卸载。追加 `--remove-data` 删除数据。手动注册的 MCP 配置需自行移除。

## 安全边界

EmuWarden 用于防止误操作。需要强隔离时请使用独立账户或虚拟机。该项目独立于模拟器和 AI 客户端厂商，厂商更新可能影响兼容性。

### 做不到什么

以下访问方式可能绕过写入保护。

- 网关只约束受管模拟器的写命令。真机和无法识别的目标直接转发。暂停门禁、禁用网关或端口冲突时，写入保护不可用。
- `adb forward`、`reverse` 和 `tcp:`、`localabstract:`、`jdwp:` 通道按只读放行。仅记录通道创建者，通道内的指令仍可修改设备。
- 厂商命令行、直连 15037 或模拟器端口、另起 ADB 服务均可绕过网关。程序分别每 50 毫秒、2 秒、30 秒检查一次，短暂操作可能漏记。启动时可提示部分 ADB 地址配置异常。
- 桌面模拟输入仅记录和提示。远程软件在场时按人工输入处理。直接发送窗口消息的点击无法检测。

## 数据与隐私

程序仅通过本机回环地址通信，无遥测和自动更新。AI 客户端负责处理请求的截图和 OCR 文字。

程序读取进程列表、命令行、本机连接表和 Claude Code 会话状态。为显示模型名，仅在内存中处理四种客户端的本地工具调用记录。可选查询 Herdr 和 Herdwarden 的窗口及任务信息。

全局鼠标和键盘监听用于识别画面内操作，不记录按键内容。日志、占用状态和事件记录包含窗口名、任务说明和动作类别，不保存完整命令。

## 文档索引

[安装指南](install.md) · [AI 客户端](docs/ai-clients.md) · [日常使用](docs/usage.md) · [配置](docs/configuration.md) · [维护](docs/maintenance.md) · [接口](docs/interface.md) · [开发](docs/development.md)

[贡献指南](https://github.com/Jiuhau/emuwarden/blob/main/CONTRIBUTING.md) · [更新记录](https://github.com/Jiuhau/emuwarden/blob/main/CHANGELOG.md) · [安全报告](https://github.com/Jiuhau/emuwarden/blob/main/SECURITY.md)

许可证 [MIT](LICENSE)。
