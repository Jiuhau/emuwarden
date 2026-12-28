"""开发者把当前源码装到本机：先出包，再用这个包装。由 publish.ps1 调用。

中控台里已经有安装包装的模拟器页、又没指定别的参数时，把包交给中控台装：程序和页面一起换。其余情况直接跑包里的安装入口。
"""
import argparse
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "setup"))
import places


def through_console(options):
    if options.root or options.paths or options.no_start or options.force:
        return False
    return bool((places.console_page() or {}).get("managed"))       # 手工放进去的中控台换不了


def main():
    places.utf8_output()
    parser = argparse.ArgumentParser(description="出包并装到本机")
    parser.add_argument("--root")
    parser.add_argument("--paths")
    parser.add_argument("--force", action="store_true")
    parser.add_argument("--no-start", action="store_true")
    parser.add_argument("--allow-dirty", action="store_true")
    options = parser.parse_args()
    out = REPO / "dist"
    before = {p: p.stat().st_mtime_ns for p in out.glob("emuwarden-*.zip")}
    packed = subprocess.run([sys.executable, str(REPO / "scripts/pack.py"), *(["--allow-dirty"] if options.allow_dirty else [])])
    if packed.returncode:
        return packed.returncode
    package = next(p for p in out.glob("emuwarden-*.zip") if before.get(p) != p.stat().st_mtime_ns)
    if through_console(options):
        code, output, errors = places.console_command("plugin", "install", str(package))
        print((output + errors).strip(), flush=True)
        return code
    with tempfile.TemporaryDirectory(prefix="emuwarden-publish-", ignore_cleanup_errors=True) as folder:
        with zipfile.ZipFile(package) as archive:
            archive.extractall(folder)
        args = [*(["--root", options.root] if options.root else []), *(["--paths", options.paths] if options.paths else []),
                *(["--force"] if options.force else []), *(["--no-start"] if options.no_start else [])]
        python = Path(folder, "app/python-env/Scripts/python.exe")
        env = {k: v for k, v in os.environ.items() if not k.startswith("AGENT_CONSOLE_PLUGIN")}
        return subprocess.run([str(python), "-I", "-B", str(Path(folder, "app/setup/main.py")), "install", *args], env=env).returncode


if __name__ == "__main__":
    sys.exit(main())
