# 配置

返回 [README](../README.md)。

## 更多配置

路径按这个顺序取：安装目录的 `paths.json` → 数据目录的 `config.json` → 自动发现 → 默认值。值里可以写 `%环境变量%`。`paths.json` 写坏、或有认不出的键时管家不启动，会说是哪一个；键名不分大小写。示例见 [docs/paths.example.json](paths.example.json)，不想要的键删掉。装的时候可以用 `install.cmd --paths <文件>` 把你保存的配置带过去。

| 键 | 默认 |
| --- | --- |
| `LdPlayerDir` / `MuMuDir` | 注册表，再试 Program Files 和各固定盘的默认目录名 |
| `DataDir`（只认 `paths.json` 和环境变量 `EMUWARDEN_DATA_DIR`） | `%LOCALAPPDATA%\EmuWarden` |
| `CacheDir` | 数据目录下的 `cache` |
| `LockFile`（和你自己的定时更新脚本共用的设备锁） | 数据目录旁的 `emu-update.lock` |
| `AppNames`（`{"包名里的一段": "显示名"}`） | 气泡和记录只写“启动应用”；配了写成“启动应用（显示名）” |
| `ClientProcessNames`（`claude`/`codex`/`agy`/`kimi` → 进程名数组） | 只认官方进程名。用启动器改了名字就在这里登记 |
| `ClaudeSessionDirs`（进程名 → 目录） | `%USERPROFILE%\.claude\sessions` |
| `RemoteProcessNames`（数组，每项是进程名，或 `{"Name", "Args"}`；`.exe` 可省） | 只认 RustDesk；这里的是另外加的 |
| `AgentRegistryDir`（账号登记模块所在目录，可选） | 不用；按各家默认会话目录认操作者 |
| `HerdrBin` | 环境变量 `HERDR_BIN_PATH`，其次安装目录旁和 `PATH`；没有就当没装 |
| `SchedulerDatabase` / `SchedulerPort`（任务调度程序，可选） | 数据目录旁的 `agent-scheduler\scheduler.sqlite` / `6802` |

`config.json` 里还能改端口（`GatewayPort`、`UpstreamPort`、`WebPort`）和各种等待时间，字段见 `src/EmuConfig.cs`。其中 `LdMemoryWarnMb`（默认 6144）是雷电内存提醒的门槛：虚拟机进程的私有字节超过这个数（MB）就提醒正在用它的 AI，写 0 就不提醒。`LdVendorScreencap`（默认 `true`）让雷电的简单截图命令改走雷电自带的取帧接口，省掉安卓里 `screencap` 每次约 2.8 MB 的内存增长；写 `false` 就完全是原来的行为，所有截图都转给真 adb。MuMu 不受这个开关影响。
