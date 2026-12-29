"""出安装包：dist/emuwarden-<版本>.zip，拿到的人不用装 .NET、uv、Python，也不用联网。

    python scripts/pack.py [--out 目录] [--words 个人词表] [--allow-dirty]

要 git、.NET 8 SDK、uv。第一次要联网取运行库和 Python，以后用本机缓存。慢或连不上就给这几个工具配代理或镜像：
HTTPS_PROXY（都认）、UV_PYTHON_INSTALL_MIRROR（Python）、UV_DEFAULT_INDEX（Python 依赖）。

版本号：仓库根目录 VERSION 里是前两段，后两段按出包时间排（2026 年起的天数、当天过了几个两秒），
所以每次出包都不同，后出的总比先出的大。哪个提交出的写在清单里。
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import csv
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import zipfile

REPO = Path(__file__).resolve().parents[1]
PYTHON = "3.13.18"
# Python 里用不到的：图形界面、测试、头文件、装包工具
DROP_PYTHON = ("BUILD", "include", "libs", "tcl", "Scripts", "Lib/test", "Lib/idlelib", "Lib/tkinter", "Lib/turtledemo", "Lib/turtle.py",
               "Lib/ensurepip", "Lib/EXTERNALLY-MANAGED", "Lib/site-packages", "DLLs/_tkinter.pyd")
DROP_GLOBS = ("DLLs/tcl*.dll", "DLLs/tk*.dll", "DLLs/_test*.pyd", "DLLs/_ctypes_test.pyd")
DROP_PACKAGES = ("pythonwin", "PyWin32.chm", "win32/demos", "win32/test", "win32com/demos", "win32com/test", "win32com/HTML")


def run(*command, **options):
    done = subprocess.run([str(c) for c in command], capture_output=True, **options)
    if done.returncode:
        text = (done.stdout + done.stderr).decode("utf-8", "replace").strip()
        raise SystemExit(f"没出成包：{Path(str(command[0])).name} {command[1]} 退出码 {done.returncode}\n{text[-3000:]}")
    return done.stdout.decode("utf-8", "replace").strip()


def git(*args):
    return run("git", "-C", REPO, *args)


def version():
    base = (REPO / "VERSION").read_text(encoding="utf-8").strip()
    if not re.fullmatch(r"\d+\.\d+", base):
        raise SystemExit("VERSION 里要写成两段数字，如 2.1")
    seconds = int(time.time()) - 1767225600      # 2026-01-01 00:00 UTC
    return f"{base}.{seconds // 86400}.{seconds % 86400 // 2}"


def scan(words):
    """公开扫描。返回扫没扫个人词；有命中就停。"""
    done = subprocess.run([sys.executable, str(REPO / "scripts/scan_public.py"), *(["--words", words] if words else [])],
                          capture_output=True)
    print(done.stdout.decode("utf-8", "replace").strip(), flush=True)
    if done.returncode not in (0, 2):
        raise SystemExit("公开扫描没过，先处理上面的命中。" + done.stderr.decode("utf-8", "replace").strip())
    return done.returncode == 0


def build_exe(build, number):
    out = build / "exe"
    run("dotnet", "publish", REPO / "src/EmuWarden.csproj", "-c", "Release", "-r", "win-x64", "--self-contained", "true",
        "-p:PublishSingleFile=true", f"-p:Version={number}", "-o", out, "--nologo", "-v", "quiet", "-m:4")
    return out / "EmuWarden.exe"      # 旁边那几个 dll 是 WPF 的，这个程序不用


def copy_dotnet_licenses(target):
    """程序里带着 .NET 运行库，它的许可要一起给。出包用的是哪几个运行库包，问编译工具。"""
    answer = run("dotnet", "msbuild", REPO / "src/EmuWarden.csproj", "-t:ResolveFrameworkReferences", "-getItem:ResolvedRuntimePack",
                 "-p:RuntimeIdentifier=win-x64", "-p:SelfContained=true", "-p:Configuration=Release")
    rows = json.loads(answer[answer.index("{"):])["Items"]["ResolvedRuntimePack"]      # 前面可能有警告
    # 网页框架那份只是列出来，没打进程序
    packs = {row["Identity"]: Path(row["PackageDirectory"]) for row in rows if row["FrameworkName"] != "Microsoft.AspNetCore.App"}
    if not packs:
        raise SystemExit("没出成包：问不出用了哪几个 .NET 运行库，许可文件带不上")
    for name, folder in packs.items():
        files = [f for f in folder.iterdir() if f.is_file() and f.name.lower().startswith(("license", "third-party"))]
        if not any(f.name.lower().startswith("license") for f in files):
            raise SystemExit(f"没出成包：{folder} 里没有许可文件")
        for file in files:
            copy(file, target / f"{name}-{file.stem}.txt")


def build_python(build, cache):
    """一份能直接拷走用的 Python，依赖已经装好。放在 python-env\\Scripts：和以前的位置一样，登记过的 MCP 不用改。"""
    cache.mkdir(parents=True, exist_ok=True)
    source = cache / f"cpython-{PYTHON}-windows-x86_64-none"
    if not (source / "python.exe").is_file():
        run("uv", "python", "install", PYTHON, "--install-dir", cache, "--no-bin", "--no-registry")   # 不往注册表里登记这份 Python
    target = build / "python"
    drop = {(source / name).resolve() for name in DROP_PYTHON} | {f for glob in DROP_GLOBS for f in source.glob(glob)}
    shutil.copytree(source, target, ignore=lambda folder, names: [
        n for n in names if n == "__pycache__" or Path(folder, n) in drop])
    (target / "Lib/site-packages").mkdir()
    run("uv", "pip", "install", "--python", target / "python.exe", "--break-system-packages", "--link-mode", "copy", "--no-compile",
        "-r", REPO / "emuwarden_mcp/requirements.txt", "-c", REPO / "packaging/constraints.txt")
    site = target / "Lib/site-packages"
    shutil.rmtree(target / "Scripts", ignore_errors=True)       # 命令行启动器里写死了这台机器的路径
    for name in DROP_PACKAGES:
        path = site / name
        shutil.rmtree(path) if path.is_dir() else path.unlink(missing_ok=True)
    for record in site.glob("*.dist-info/RECORD"):              # 清单里去掉删了的，别的字节每次出包都一样
        with record.open(encoding="utf-8", newline="") as file:
            rows = [r for r in csv.reader(file) if r and (site / r[0]).exists()]
        with record.open("w", encoding="utf-8", newline="") as file:
            csv.writer(file, lineterminator="\n").writerows(sorted(rows))
    copy(REPO / "packaging/sitecustomize.py", target / "Lib/sitecustomize.py")
    return target


def check_python(app, scratch):
    """照各家 AI 的启动方式（不带 -I）载入一遍：依赖齐全，而且没用到这台电脑上别处的包。"""
    decoy = scratch / f"Python{PYTHON.replace('.', '')[:3]}/site-packages"
    decoy.mkdir(parents=True)
    for name in ("mcp", "anyio", "pydantic", "PIL"):
        (decoy / f"{name}.py").write_text("raise SystemExit('用了用户目录里的包')", encoding="utf-8")
    environment = {k: v for k, v in os.environ.items() if not k.upper().startswith("PYTHON")} | {"PYTHONUSERBASE": str(scratch)}
    run(app / "python-env/Scripts/python.exe", "-B", "-c",
        "import sys; sys.path.insert(0,sys.argv[1]); import server,lease_pipe,devices,console_view", app / "mcp", env=environment)


def file_hash(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def documents():
    """随包的文档。AGENTS.md 是给改这个仓库的人看的，不带：别人的 AI 在解压目录里会把它当成自己的规矩。"""
    for name in ("LICENSE", "README.md", "README.en.md", "README.ja.md", "install.md", "docs"):
        source = REPO / name
        yield from sorted(p for p in source.rglob("*") if p.is_file()) if source.is_dir() else [source]


def copy(source, target):
    target.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(source, target)


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="出安装包")
    parser.add_argument("--out", type=Path, default=REPO / "dist", help="包放哪，默认 dist")
    parser.add_argument("--words", help="个人词表，传给公开扫描")
    parser.add_argument("--allow-dirty", action="store_true", help="有没提交的改动也出包（只供自己试）")
    options = parser.parse_args()
    started = time.monotonic()
    for tool, where in (("git", "https://git-scm.com"), ("dotnet", "https://dotnet.microsoft.com/download/dotnet/8.0（要 .NET 8 SDK）"),
                        ("uv", "https://docs.astral.sh/uv/")):
        if not shutil.which(tool):
            raise SystemExit(f"缺少 {tool}：装好后重开一个终端再运行，{where}")
    commit = git("rev-parse", "HEAD")
    if git("status", "--porcelain"):
        if not options.allow_dirty:
            raise SystemExit("有没提交的改动，包里就说不清是哪一版。先提交，或加 --allow-dirty 只供自己试")
        commit += "-dirty"
    number = version()
    scanned = scan(options.words)

    out = options.out.resolve()
    build = out / "build"
    shutil.rmtree(build, ignore_errors=True)
    package = build / "package"
    app = package / "app"
    app.mkdir(parents=True)
    with ThreadPoolExecutor() as pool:
        exe, python = pool.submit(build_exe, build, number), pool.submit(build_python, build, out / "python")
        copy(exe.result(), app / "EmuWarden.exe")
        copy_dotnet_licenses(app / "licenses")
        (app / "python-env").mkdir()
        os.rename(python.result(), app / "python-env/Scripts")

    for file in sorted((REPO / "emuwarden_mcp").iterdir()):
        if file.suffix in (".py", ".ps1", ".txt"):
            copy(file, app / "mcp" / file.name)
    for file in sorted((REPO / "setup").glob("*.py")):
        copy(file, app / "setup" / file.name)
    for file in (REPO / "packaging/installed").glob("*.cmd"):
        copy(file, app / file.name)
    for file in (REPO / "packaging").glob("*.cmd"):
        copy(file, package / file.name)
    for file in documents():
        copy(file, package / file.relative_to(REPO))
    shutil.copytree(REPO / "console-plugin/ui", package / "ui")
    page = (REPO / "console-plugin/plugin.json").read_text(encoding="utf-8")
    page, count = re.subn(r'("version"\s*:\s*")[^"]*(")', rf"\g<1>{number}\g<2>", page, count=1)
    if count != 1:
        raise SystemExit("console-plugin/plugin.json 里没有版本号可换")
    (package / "plugin.json").write_text(page, encoding="utf-8", newline="\n")

    check_python(app, build / "user")
    files = {p.relative_to(package).as_posix(): file_hash(p) for p in sorted(package.rglob("*")) if p.is_file()}
    (package / "manifest.json").write_text(json.dumps({
        "name": "emulators", "version": number, "commit": commit, "builtAt": time.strftime("%Y-%m-%d %H:%M:%S"),
        "personalWordsScanned": scanned, "files": files}, ensure_ascii=False, indent=1), encoding="utf-8", newline="\n")

    target = out / f"emuwarden-{number}.zip"
    partial = target.with_suffix(".part")
    with zipfile.ZipFile(partial, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
        for name in ["manifest.json", *files]:
            archive.write(package / name, name)
    os.replace(partial, target)
    digest = file_hash(target)
    target.with_suffix(".zip.sha256").write_text(f"{digest}  {target.name}\n", encoding="ascii")
    shutil.rmtree(build, ignore_errors=True)
    print(f"出好了：{target}\n版本 {number}，提交 {commit[:7]}{'（带没提交的改动）' if commit.endswith('-dirty') else ''}，"
          f"{len(files)} 个文件，{target.stat().st_size / 1048576:.0f} MB，用了 {time.monotonic() - started:.0f} 秒，"
          f"SHA-256 {digest}")


if __name__ == "__main__":
    main()
