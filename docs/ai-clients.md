# 接到 AI 客户端

返回 [README](../README.md)。

## 接到你的 AI 客户端

日常操作不用接任何东西：让 AI 直接用 `adb` 就行，命令会自动经过管家。

开关机、长时间独占、省 token 的读屏，要把它的 MCP 服务登记给 AI。在安装目录里运行（后面写哪一家）：

```
mcp-clients.cmd register claude
```

| 哪一家 | 写什么 | 怎么登记 |
| --- | --- | --- |
| Claude Code | `claude` | 调它自己的 `claude mcp add` |
| Codex | `codex` | 调它自己的 `codex mcp add` |
| Antigravity | `agy` | 调它自己的 `agy mcp add` |
| Kimi | `kimi` | 它没有登记用的命令，给出一段 JSON，自己粘贴 |

登记完重开那边的窗口。装了几个账号的加 `--home <配置目录>`，每个账号登记一次（agy 只能登记到默认位置）。里面已经有别的 `emuwarden` 时不会覆盖。撤掉用 `mcp-clients.cmd unregister <哪一家>`，只撤自己登记过、后来又没人改过的。

其他支持 MCP 的客户端，自己填命令和参数（换成你的安装目录）：

```json
{ "mcpServers": { "emuwarden": { "command": "<安装目录>\\python-env\\Scripts\\python.exe", "args": ["<安装目录>\\mcp\\server.py"] } } }
```

接上后有六个工具：

| 工具 | 用途 |
| --- | --- |
| `status` | 有哪些模拟器、开没开、谁在用 |
| `power` | 开机、关机、重启。有人在用时不让关。`force=true` 能越过别的 AI 的占用和后台只读，会留记录；你本人在用时（开着持续接管，或刚在画面里动过）强制也关不了 |
| `acquire` | 先占住再干活，需要时顺便开机。`priority="update"` 给不能等的游戏更新：先请对方让出，30 秒后强行接手 |
| `release` | 用完放开。`close=true` 顺便关机 |
| `read` | 只读截屏和 OCR，可以只看一块区域、等某段文字出现。用 `mode="ui_tree"` 直接读 Android 无障碍控件 |
| `app` | 查前台、列第三方包、管理应用、读写设备剪贴板。写入自动占位，遇到冲突按提示等待 |

`read(mode="ui_tree")` 每次最多返回 80 个节点、约 24 KB。用 `filter` 匹配文字、描述、资源 ID 或类名，或用 `crop=[x,y,w,h]` 限定控件中心所在区域。节点的 `bounds=[左,上,右,下]` 和 `cx,cy` 都是设备原屏坐标。此模式不接受 `wait_for`。没有匹配控件或读取失败时默认说明原因，加 `fallback="ocr"` 可改走原有 OCR，返回 `elements` 和 `fallback_reason`。

`app` 的 `action` 选 `foreground` 查前台，`list` 列第三方包。指定 `package` 可用 `launch`、`force_stop`、`clear`、`uninstall`，后两项会删除数据。`install` 使用 `apk` 绝对路径，支持覆盖安装。设备支持 `cmd clipboard` 时用 `clipboard_get` 读取，或 `clipboard_set` 加 `text` 写入。

建议在给 AI 的项目说明里加一句：“操作模拟器直接用 adb；开关机用 emuwarden 的 power；用完 release。”

它能认出 Claude Code、Codex、Antigravity（`agy`）和 Kimi 是谁在操作。别的程序和你在终端里手敲的 adb 一样受管，气泡里显示进程名。
