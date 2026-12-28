param([string]$InstallRoot, [string]$PathsFile, [switch]$SkipLeaseCheck, [switch]$NoStart, [switch]$AllowDirty)
# 开发者用：把当前源码出成安装包，再用这个包装到本机。拿到安装包的人不用这个，解压后跑里面的 install.cmd。
$ErrorActionPreference = 'Stop'
if (-not (Get-Command uv -ErrorAction SilentlyContinue)) { throw '缺少 uv：装好后重开一个终端再运行（https://docs.astral.sh/uv/）' }
$options = @()
if ($InstallRoot) { $options += '--root', $InstallRoot }
if ($PathsFile) { $options += '--paths', $PathsFile }
if ($SkipLeaseCheck) { $options += '--force' }
if ($NoStart) { $options += '--no-start' }
if ($AllowDirty) { $options += '--allow-dirty' }
& uv run --no-project --python 3.13 python (Join-Path $PSScriptRoot 'scripts\publish.py') @options
exit $LASTEXITCODE
