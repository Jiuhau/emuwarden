# 给开发者

返回 [README](../README.md)。别的项目引用的接口见 [interface.md](interface.md)。

项目约定见[贡献指南](https://github.com/Jiuhau/emuwarden/blob/main/CONTRIBUTING.md)。代码从 `src/DeviceManager.cs` 看起：它把各块接起来，每块管什么写在各自文件开头。

### 构建和测试

要 git、[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)、[uv](https://docs.astral.sh/uv/)。

- 出安装包：`uv run --no-project --python 3.13 python scripts/pack.py`，放在 `dist\`。先过公开扫描，再编译、装好自带的 Python、写清单。第一次要联网。发布到 GitHub Releases 时将 ZIP 和同名的 `.zip.sha256` 一起上传，引导脚本会检查文件名和完整摘要。版本号的前两段在 `VERSION` 里定，后两段按出包时间自动排。
- 装到本机：`powershell -ExecutionPolicy Bypass -File publish.ps1`。就是先出包、再用这个包装。`-InstallRoot <目录>`、`-PathsFile <文件>`、`-NoStart` 只装不启动，`-SkipLeaseCheck` 有人在用也替换（对方会短暂断流），`-AllowDirty` 带着没提交的改动出包。中控台里已经用包装过“EmuWarden”页、又没写这些参数的，交给中控台连页面一起换。
- C#：`dotnet run --project tests/EmuWarden.Tests.csproj -c Release`
- Python：在已装好依赖的环境运行 `python -m unittest discover -s tests`
- 中控台页面脚本（要 Node；`PYTHON` 可指定解释器）：`node --test tests/console_plugin.test.mjs`
- 空白环境冒烟：`python smoke/smoke.py [安装包]`。用临时用户目录和假模拟器走一遍装包、领用、拦截、释放、升级、装坏退回、卸载。和正在用的 EmuWarden 互不干扰
- 和中控台对接：`python smoke/console.py <安装包> <中控台仓库> [--commit 提交号]`。先跑过上面的冒烟（它会编译假模拟器）。从仓库导出那个提交来用，不写就是 `main` 的最新提交。用中控台的命令行装包、更新失败退回、移除、重装
- 公开前扫描个人内容：`python scripts/scan_public.py`。没带个人词表时会说“没扫个人词”，退出码是 2。扫描通过后用 `python scripts/scan_public.py --export <空目录>` 导出 HEAD，按 `scripts/public-exclude.txt` 排除内部文件，不带 Git 历史。

测试不碰真实位置：环境变量 `EMUWARDEN_SANDBOX=<临时目录>` 把数据目录、安装记录、开机自启、各家 AI 的登记、中控台位置整体改到那里，客户端命令也只在它的 `bin\` 里找。测试在跑、要写的地方却不在里面时直接报错，见 `emuwarden_paths.py` 的 `may_write` 和 `src/WriteGuard.cs`。新写的安装类测试从 `tests/sandbox.py` 的 `Sandboxed` 继承。

测试也碰不到真模拟器：开着沙盒，或 `paths.json` 里有 `Instance`（隔离实例）时，只认写明的、在沙盒里的模拟器目录，不查注册表和各个盘，不能用就报错。要起隔离实例，`paths.json` 里 `Instance`、`Sandbox`（沙盒目录）、`TestEmulatorProcess`（假模拟器的进程名）、`DataDir` 都要写，`config.json` 里三个端口都要写自己的，缺一样就不启动，原因写在标准错误里，退出码 4。规则在 `src/Isolation.cs`，Python 那边在 `emuwarden_paths.py`。

### 安装包

| 位置 | 内容 |
| --- | --- |
| `install.cmd` `uninstall.cmd` `doctor.cmd` | 装、卸、体检的入口 |
| `manifest.json` | 版本号、提交号、每个文件的摘要 |
| `plugin.json` `ui\` | 中控台的“EmuWarden”页，所以它同时是中控台认的插件包 |
| `app\` | 要装的东西：`EmuWarden.exe`（自带 .NET 运行库）、`mcp\`、`python-env\`、`setup\`（装卸、体检、登记的代码）、`licenses\`（.NET 运行库的许可） |

安装目录里的 `install.json` 是安装记录。查找 AgentConsole 时只读 `%LOCALAPPDATA%\AgentConsole\location.json`。EmuWarden 的固定位置 `%LOCALAPPDATA%\EmuWarden\location.json` 写着装在哪、哪一版、数据目录在哪，不随数据目录搬家，别的程序要找它就读这个。换文件的过程见 `setup/installing.py` 开头。
