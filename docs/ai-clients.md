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

接上后有五个工具：

| 工具 | 用途 |
| --- | --- |
| `status` | 有哪些模拟器、开没开、谁在用 |
| `power` | 开机、关机、重启。有人在用时不让关。`force=true` 能越过别的 AI 的占用和后台只读，会留记录；你本人在用时（开着持续接管，或刚在画面里动过）强制也关不了 |
| `acquire` | 先占住再干活，需要时顺便开机。`priority="update"` 给不能等的游戏更新：先请对方让出，30 秒后强行接手 |
| `release` | 用完放开。`close=true` 顺便关机 |
| `read` | 只读截屏和 OCR，可以只看一块区域、等某段文字出现 |

建议在给 AI 的项目说明里加一句：“操作模拟器直接用 adb；开关机用 emuwarden 的 power；用完 release。”

它能认出 Claude Code、Codex、Antigravity（`agy`）和 Kimi 是谁在操作。别的程序和你在终端里手敲的 adb 一样受管，气泡里显示进程名。
