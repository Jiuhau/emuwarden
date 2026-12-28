# 给 AI 的安装说明

你在帮用户安装 **模拟器管家（EmuWarden）**：一个 Windows 托盘程序，让几个 AI 共用本机的雷电 9 / MuMu 12 模拟器而不互相抢。

## 会改哪些东西

- 程序装到 `%LOCALAPPDATA%\Programs\EmuWarden`，数据写在 `%LOCALAPPDATA%\EmuWarden`。
- 装完自动启动，**接管本机 adb 端口 `127.0.0.1:5037`**，原来占着的 adb 服务会被请走；`ANDROID_ADB_SERVER_PORT` 一类变量指到的本机端口同样接管。
- 安装全局鼠标键盘监听（判断用户是不是在操作模拟器）。
- 只有另外运行登记命令时，才改 AI 客户端的 MCP 配置。

## 动手前

不确定就问用户，别猜。任何一项不满足就停下并告诉用户。

1. 系统是 64 位 Windows 10 或 11。
2. 装了雷电模拟器 9 或 MuMu 模拟器 12。
3. 用户给了安装包路径，或授权从 [EmuWarden 最新发布](https://github.com/Jiuhau/emuwarden/releases/latest) 下载 `emuwarden-<版本>.zip`。核对[源码仓库](https://github.com/Jiuhau/emuwarden)和发布版本。可选的[配套中控台 AgentConsole](https://github.com/Jiuhau/agent-console)也能安装这个包。
4. 问清现在有没有任务正在用 adb 或模拟器。有的话等它结束再装。
5. 看 `%LOCALAPPDATA%\EmuWarden\location.json` 在不在。在就是装过：先跑那个安装目录里的 `doctor.cmd --json`，告诉用户现在的版本，确认要升级再继续。

## 安装

用 PowerShell 核对安装包的 SHA-256。将 `Hash` 与对应版本发布页的完整摘要比较，缺少摘要或不一致就停下。核对通过后再执行解压和安装。

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath "<zip 路径>"
```

```powershell
$dir = Join-Path $env:TEMP "emuwarden-setup-$(Get-Random)"
Expand-Archive -LiteralPath "<zip 路径>" -DestinationPath $dir
& "$dir\install.cmd"
```

用户指定了安装位置时加 `--root "<目录>"`。

- 退出码 0 是成功。
- 提示有模拟器正被占用：告诉用户是谁，等释放。**不要自己加 `--force`。**
- 别的失败：按输出里的提示处理，最多再试一次。不要手工挪安装目录里的文件，不要手改记录文件。装坏时它会自己退回上一版。

## 验证

```powershell
& "$env:LOCALAPPDATA\Programs\EmuWarden\doctor.cmd" --json
```

装到别处的换成那个目录。退出码 0 是都好；否则看 `checks` 里 `state` 为 `problem` 的项，`fix` 写了怎么办。

提示没找到模拟器时，问用户装在哪，在 `%LOCALAPPDATA%\EmuWarden\config.json` 里写 `LdPlayerDir` 或 `MuMuDir`（反斜杠写两个；文件已存在就只加这一项），让用户从托盘退出后重新打开。

## 登记 MCP（问过用户再做）

```powershell
& "$env:LOCALAPPDATA\Programs\EmuWarden\mcp-clients.cmd" register claude   # 或 codex、agy、kimi
```

- 装了多个账号的加 `--home "<配置目录>"`（agy 不支持）。
- Kimi，或找不到那家的命令时，它只打印一段配置，退出码是 1：把那段**合并**进它指出的文件，不要覆盖原有内容。
- 已经有别的 `emuwarden` 登记时它不会覆盖，告诉用户。
- 登记完要重开那个客户端的窗口。

## 向用户汇报

- 装了哪一版、装在哪、体检结果。
- 登记了哪几家。
- 要用户自己做的：重开 AI 窗口；想开机自启就在托盘右键菜单里勾选。
- 一句提醒：它只防误操作，不防故意绕过。
- 建议用户在项目说明里加：“操作模拟器直接用 adb；开关机用 emuwarden 的 power；用完 release。”

## 更新与卸载

- 更新：解压新包，再跑一次它的 `install.cmd`。
- 卸载：先运行安装目录里的 `uninstall.cmd`（只预览），把输出给用户看，用户同意后再运行 `uninstall.cmd --yes`。只有用户明确要删数据时才加 `--remove-data`。
