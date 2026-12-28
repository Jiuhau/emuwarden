# 对外接口

返回 [README](../README.md)。别的项目在照着这页用，改接口前先看这里。

### 对外接口

别的项目会直接引用安装目录的 `mcp\` 和 `EmuWarden.exe`。下面这些只能增加，不能删、不能改签名或字段含义。`tests/test_public_api.py` 固定 Python 部分。

| 模块 | 接口 |
| --- | --- |
| `devices` | `list_devices()`、`_inventory(kind=None, timeout=15)`、`DeviceError`、`ensure_open(device, timeout=90, authorize=None)`（待删，见下） |
| `job_guard` | `device_job(...)`、`shared_read(...)`、`JobUnavailable`（带 `state`）；job 的 `perform`、`running`、`started`、`serial`、`device`、`release_result`；环境变量 `EMUWARDEN_JOB_<设备>` |
| `legacy_guard` | `canonical`、`maintenance_range`、`run`、`LegacyBusy` |
| `lease_pipe` | `call(request, timeout=15)`、`PipeError` |
| `window_backend` | `DeviceError(code, message)` |
| `control` | `Control(pipe_call, backend).status()` |
| `server.py`、`python-env\Scripts\python.exe` | 文件路径（MCP 启动项） |
| `EmuWarden.exe` | `status`、`power <start\|stop\|restart> <设备>` 的 JSON 和退出码 |

**待删：`devices.ensure_open`。** 只为一个还没换新的旧装包脚本保留，它换掉后删除。新代码用 `device_job`。

管家内部的 `ld_inventory` 通过控制管道提供雷电清单。请求带 `fresh: true` 强制重查，默认合并并发请求并共用 2 秒内的成功结果。成功返回 `ok: true` 和 `text`，失败返回 `ok: false`、`state: "inventory_unavailable"` 和 `reason`。读屏、面板和公共脚本需配套新版管家。

`status` 的返回带 `api_version`（现为 1；只增字段不升版本）和程序的 `version`。`gateway_listening` 是网关这会儿接没接上端口，没接上看 `gateway_error`。`external_power` 列出不经管家发生的开关机，只记录不拦。`setup_hint` 只在没找到任何模拟器时有内容。`extra_gateway_ports` 是按环境变量额外接管的端口，`adb_port_warnings` 说明哪些 adb 命令没经过管家，`remote_present` 是现在有没有远程软件连着。`recent_events` 是最近的拦截、强制操作和绕过迹象，新的在前：`EmuWarden.exe status` 最多 20 条，MCP 的 `status` 最多 5 条。

`read` 走 ADB 通道（`backend` 是 `adb`）时多一个 `frame_source`：`ldopengl` 说明这张图由网关从雷电自带的取帧接口拿到，`device` 说明是设备上 `screencap` 出的。`backend` 是 `window` 时本来就是厂商接口，不带这个字段。

雷电内存超线时，`status` 的那台设备、`read`、`acquire`、`power` 的返回里多一个 `memory_hint`（一句提示，没超线是 `null` 或不带这个字段），`api_version` 不变。

`list_devices()` 和 `_inventory()` 一起问雷电和 MuMu。MuMu 的命令行不回话时不报错，那几行按本机文件给出，多带一个 `note` 说明原因，窗口句柄是 0，不能拿来操作；`_inventory("mumu")` 只问它一家，照样报错。

后台任务里的 Kimi：它的终端由宿主程序代起，和 `kimi.exe` 没有父子关系。网关请它会话里的 emuwarden MCP 服务作证，对上任务编号（`AGENT_TASK_ID`）就算同一个占用者。对不上按认不出受管。
