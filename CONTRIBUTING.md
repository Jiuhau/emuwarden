# 贡献指南

在 Windows 10/11 x64 上使用 Git、.NET 8 SDK、uv 和 Python 3.13。以下命令在仓库根目录用 PowerShell 运行。

## 构建与离线测试

首次准备依赖和构建需要联网。安装包输出到 `dist`，构建过程不安装 EmuWarden。

```powershell
uv venv --python 3.13 "$env:TEMP\emuwarden-tests"
uv pip install --python "$env:TEMP\emuwarden-tests\Scripts\python.exe" -r emuwarden_mcp/requirements.txt -c packaging/constraints.txt
dotnet build tests/EmuWarden.Tests.csproj -c Release
python scripts/pack.py
```

依赖准备好后可离线运行。按改动选择测试，安装和路径测试使用临时目录。中控台页面测试需要 Node.js。

```powershell
dotnet run --project tests/EmuWarden.Tests.csproj -c Release --no-build
& "$env:TEMP\emuwarden-tests\Scripts\python.exe" -m unittest discover -s tests -p test_setup.py
& "$env:TEMP\emuwarden-tests\Scripts\python.exe" -m unittest discover -s tests -p test_paths.py
node --test tests/console_plugin.test.mjs
```

## 提交前

每个提交只处理一件事，用简短标题说明改动。PR 写明原因、影响和实际跑过的检查。不要提交真实设备串号、本机路径、个人词表、凭据或私密日志。

把个人词表放在仓库外，每行一个词。通过 `EMUWARDEN_SCAN_WORDS` 指定文件，或使用仓库旁的 `<仓库名>-local/scan-words.txt`。运行 `python scripts/scan_public.py`，确认退出码 0、命中 0。退出码 1 表示有命中，2 表示缺少个人词表。提交后用 `python scripts/scan_public.py --export <空目录>` 导出公开源码。
