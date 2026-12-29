"""空白机器冒烟：临时用户目录 + 假模拟器，用真的安装包走一遍安装、启动、体检、领用、拦截、释放、升级、装坏退回、卸载。

用法：python smoke/smoke.py [安装包 zip] [--part use|upgrade|rollback]
不给包就现出一个（要 git、.NET 8 SDK、uv）。三份各用一套临时目录，不指定就一份接一份跑，约三四分钟。

装的时候 PATH 里没有 .NET、uv、Python。和正在用的 EmuWarden 互不干扰：单独的实例名（管道、单实例锁）、随机端口、
临时数据目录，只认假模拟器进程。固定位置（数据目录、开机自启、各家 AI 的登记、中控台）全改到临时目录里，
见 emuwarden_paths.py 的 EMUWARDEN_SANDBOX。假 adb 服务的进程不叫 adb，正在用的那个就算是认不出测试实例的旧版也不会
记进它的记录。跑的时候托盘里会短暂多一个图标。
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import uuid
import zipfile

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "emuwarden_mcp"))
from emuwarden_paths import real_port
sys.stdout.reconfigure(encoding="utf-8")
LABEL = ""


STARTED, PART = time.monotonic(), {"use": "使用", "upgrade": "升级", "rollback": "退回"}


def check(name, ok, detail=""):
    print(f"[{'PASS' if ok else 'FAIL'}] {time.monotonic() - STARTED:4.0f}s {LABEL}{name}" + ("" if ok else f"：{detail}"), flush=True)
    if not ok:
        raise SystemExit(1)


def free_ports(count):
    """空着的随机端口。避开隔离实例不许用的那几段（正式的管家、真模拟器），撞上会拒绝启动。"""
    socks = []
    while len(socks) < count:
        s = socket.socket()
        s.bind(("127.0.0.1", 0))
        if real_port(s.getsockname()[1]):
            s.close()
        else:
            socks.append(s)
    ports = [s.getsockname()[1] for s in socks]
    for s in socks:
        s.close()
    return ports


def listening(port):
    with socket.socket() as s:
        s.settimeout(1)
        return s.connect_ex(("127.0.0.1", port)) == 0


def run_key():
    import winreg
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Run") as key:
            return winreg.QueryValueEx(key, "EmuWarden")[0]
    except OSError:
        return None


def user_path():
    import winreg
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, "Environment") as key:
            return winreg.QueryValueEx(key, "Path")[0]
    except OSError:
        return ""


def blank_env(user):
    """去掉 AI 客户端、Herdr、派活调度留下的变量，用户目录指到临时目录。"""
    drop = ("HERDR", "AGENT", "CLAUDE", "CODEX", "KIMI", "EMUWARDEN", "ANDROID", "PYTHON", "VIRTUAL_ENV")
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(drop)}
    env.update(EMUWARDEN_SANDBOX=str(user.parent), USERPROFILE=str(user), HOME=str(user), LOCALAPPDATA=str(user / "AppData/Local"),
               APPDATA=str(user / "AppData/Roaming"), PYTHONDONTWRITEBYTECODE="1", PYTHONIOENCODING="utf-8")
    windows = Path(env.get("SystemRoot", "C:/Windows"))
    env["PATH"] = os.pathsep.join(map(str, [windows / "System32", windows]))
    return env


def entry(script, env, *args):
    """跑包里或安装目录里的一个 .cmd，和用户在终端里跑一样。"""
    line = subprocess.list2cmdline([str(script), *args])
    done = subprocess.run(f'cmd.exe /d /s /c "{line}"', env=env, capture_output=True, timeout=600, stdin=subprocess.DEVNULL)
    return done.returncode, (done.stdout + done.stderr).decode("utf-8", "replace")


def next_version(package, target, number, change):
    """照着一个解开的包做出下一版：改几个文件，清单和版本号跟着变。没改的是硬链接，改文件要先删再写。"""
    shutil.copytree(package, target, copy_function=os.link)
    change(target / "app")
    (target / "manifest.json").rename(target / "old.json")
    shutil.copyfile(target / "old.json", target / "manifest.json")
    (target / "old.json").unlink()
    manifest = json.loads((target / "manifest.json").read_text(encoding="utf-8"))
    manifest["version"], manifest["commit"] = number, "0" * 40
    manifest["files"] = {p.relative_to(target).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                         for p in target.rglob("*") if p.is_file() and p.name != "manifest.json" and "__pycache__" not in p.parts}
    (target / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    return target


def new_python(app):
    """Python 环境也变了，要整个换。"""
    (app / "python-env/Scripts/LICENSE.txt").unlink()
    (app / "python-env/Scripts/LICENSE.txt").write_text(uuid.uuid4().hex, encoding="utf-8")


def runtime_modules(pid):
    """这个进程载入的 dll 里，来自本机装的 .NET 的那些。"""
    query = f"(Get-Process -Id {pid}).Modules.FileName | Where-Object {{ $_ -like '*\\dotnet\\*' }}"
    return subprocess.run(["powershell", "-NoProfile", "-Command", query], capture_output=True, timeout=60).stdout.decode("mbcs").split()


def formal_events():
    """正在用的那个 EmuWarden 的记录，没有就是空的。只读。"""
    try:
        paths = json.loads((Path(run_key().strip('"')).parent / "paths.json").read_text(encoding="utf-8-sig"))
        folder = Path(os.path.expandvars(paths["DataDir"]))
    except (OSError, ValueError, KeyError, AttributeError):
        folder = Path(os.environ["LOCALAPPDATA"]) / "EmuWarden"
    try:
        return (folder / "events.jsonl").read_text(encoding="utf-8").splitlines()
    except OSError:
        return []


def main():
    parser = argparse.ArgumentParser(description="空白机器冒烟")
    parser.add_argument("package", nargs="?", type=Path)
    parser.add_argument("--part", choices=list(PART))
    options = parser.parse_args()
    if options.part:
        return smoke(options.package, options.part)
    with tempfile.TemporaryDirectory(prefix="emuwarden-smoke-package-", ignore_cleanup_errors=True) as folder:
        if not options.package:
            packed = subprocess.run([sys.executable, str(REPO / "scripts/pack.py"), "--allow-dirty", "--out", folder])
            check("出包", packed.returncode == 0)
            options.package = next(Path(folder).glob("emuwarden-*.zip"))
        subprocess.run(["dotnet", "build", str(REPO / "smoke/FakeEmulator/FakeEmulator.csproj"), "-c", "Release",
                        "--nologo", "-v", "quiet", "-m:2"], check=True, timeout=300)
        codes = [subprocess.run([sys.executable, __file__, str(options.package), "--part", part]).returncode for part in PART]
    check("三份都过", codes == [0, 0, 0], codes)


def smoke(archive, part):
    global LABEL
    LABEL = PART[part] + "："
    before, recorded = run_key(), len(formal_events())
    root = Path(tempfile.mkdtemp(prefix="emuwarden-smoke-"))
    install, fake = root / "app", root / "fake"
    ld, mumu, data = fake / "ld", fake / "mumu", root / "user/AppData/Local/EmuWarden"
    for folder in (root / "user/AppData/Roaming", data, root / "flags"):
        folder.mkdir(parents=True)
    env = blank_env(root / "user")
    gateway, upstream, web = free_ports(3)
    exe = install / "EmuWarden.exe"
    tray = None

    def running():
        """临时安装目录里那个管家的进程号；没有是 None。"""
        quoted = str(exe).replace("'", "''")
        out = subprocess.run(["powershell", "-NoProfile", "-Command",
                              f"(Get-Process EmuWarden -ErrorAction SilentlyContinue | Where-Object Path -eq '{quoted}').Id"],
                             capture_output=True, timeout=60).stdout.split()
        return int(out[0]) if out else None

    def healthy(text):
        """别的几项（开机自启、中控台）看的是这台机器真实的情况，不在这里判。"""
        report = json.loads(text)
        states = {row["id"]: row["state"] for row in report["checks"]}
        return report["version"] == first and all(
            states[name] == "ok" for name in ("files", "running", "gateway", "emulators", "python"))

    def version():
        return json.loads((install / "install.json").read_text(encoding="utf-8"))["version"]

    try:
        print(f"临时目录 {root}；网关 {gateway}，上游 {upstream}，页面接口 {web}")
        shutil.copytree(REPO / "smoke/FakeEmulator/bin/Release/net8.0", ld)
        shutil.copytree(ld, mumu / "nx_main")
        for name in ("ldconsole", "adb", "emutest-server", "emutest-player", "emutest-a", "emutest-b"):
            shutil.copy2(ld / "FakeEmulator.exe", ld / f"{name}.exe")
        shutil.copy2(ld / "FakeEmulator.exe", mumu / "nx_main/mumu-cli.exe")
        package = root / "解开 的包"
        with zipfile.ZipFile(archive) as opened:
            opened.extractall(package)
        first = json.loads((package / "manifest.json").read_text(encoding="utf-8"))["version"]

        instance = "smoke-" + uuid.uuid4().hex[:8]
        paths = root / "paths.json"
        paths.write_text(json.dumps({
            "Instance": instance, "Sandbox": str(root), "TestEmulatorProcess": "emutest-player.exe",
            "LdPlayerDir": str(ld), "MuMuDir": str(mumu), "DataDir": str(data),
            "ClientProcessNames": {"claude": ["emutest-a.exe"], "codex": ["emutest-b.exe"]},
        }, ensure_ascii=False, indent=1), encoding="utf-8")
        (data / "config.json").write_text(json.dumps(
            {"GatewayPort": gateway, "UpstreamPort": upstream, "WebPort": web}), encoding="utf-8")

        code, text = entry(package / "install.cmd", env, "--root", str(install), "--paths", str(paths), "--no-start")
        check("从包安装", code == 0 and exe.is_file() and (install / "mcp/server.py").is_file(), text[-2000:])

        # 运行库只能是自带的：指一个不存在的 .NET 目录，再看它实际载入了什么
        tray = subprocess.Popen([str(exe)], env=env | {"DOTNET_ROOT": str(root / "没有")}, cwd=root)
        deadline = time.monotonic() + 30
        while not listening(gateway) and time.monotonic() < deadline:
            time.sleep(0.2)
        check("启动，网关接上假 adb", listening(gateway) and tray.poll() is None)
        modules = runtime_modules(tray.pid)
        check("用的是自带的运行库", not modules, modules)

        code, text = entry(install / "doctor.cmd", env, "--json")
        check("体检：文件、进程、网关、模拟器、Python 都好", healthy(text), text)

        python = install / "python-env/Scripts/python.exe"
        if part == "use":
            actors = [subprocess.Popen(
                [str(ld / f"emutest-{role}.exe"), "run", str(python), str(REPO / "smoke/actor.py"),
                 role, str(install), str(root / "flags"), str(gateway)], env=env) for role in "ab"]
            try:
                codes = [a.wait(timeout=240) for a in actors]
            finally:
                for a in actors:
                    if a.poll() is None:
                        a.kill()
            check("两个 AI 的领用、拦截、释放、开关机", codes == [0, 0], codes)
        elif part == "upgrade":
            # 再装同一版：只核对，不重启
            code, text = entry(package / "install.cmd", env)
            check("同一版只核对不重装，也找得到装在哪", code == 0 and "已安装" in text and tray.poll() is None, text[-2000:])

            def newer(app):
                (app / "mcp/legacy_guard.py").rename(app / "mcp/renamed_guard.py")
                new_python(app)
            # 一个 AI 客户端正开着 MCP，占着 Python 环境
            server = subprocess.Popen([str(python), str(install / "mcp/server.py")], env=env, stdin=subprocess.PIPE,
                                      stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            time.sleep(1)
            second = next_version(package, root / "v2", "9.0.1", newer)
            # 装进去的 exe 自己报的还是旧版本号，等就绪那步会认出不对，所以升级只验换文件这一段
            code, text = entry(second / "install.cmd", env, "--no-start")
            tray.wait(timeout=10)
            check("升级：换成新版，删掉的旧脚本不留", code == 0 and version() == "9.0.1" and
                  not (install / "mcp/legacy_guard.py").exists() and (install / "mcp/renamed_guard.py").is_file(), text[-2000:])
            check("升级时关掉占着 Python 的 MCP 服务并说明", server.wait(timeout=5) is not None and "emuwarden 工具" in text, text[-2000:])

            code, text = entry(package / "install.cmd", env)
            check("换回原来那版并自动启动", code == 0 and version() == first and listening(gateway), text[-2000:])
        else:
            old_pid = running()

            def broken(app):
                (app / "EmuWarden.exe").unlink()
                shutil.copy2(ld / "FakeEmulator.exe", app / "EmuWarden.exe")      # 起来就退出的程序
                (app / "mcp/new_file.py").write_text("", encoding="utf-8")
                new_python(app)
            third = next_version(package, root / "v3", "9.0.2", broken)
            code, text = entry(third / "install.cmd", env)
            deadline = time.monotonic() + 30
            while not (running() and listening(gateway)) and time.monotonic() < deadline:
                time.sleep(0.3)
            check("装坏了整体退回上一版并重新打开", code == 1 and "已回滚至上一版本" in text and version() == first and
                  not (install / "mcp/new_file.py").exists() and running() not in (None, old_pid) and listening(gateway), text[-2000:])
            code, text = entry(install / "doctor.cmd", env, "--json")
            check("退回以后体检还是都好", healthy(text), text)

        code, text = entry(install / "uninstall.cmd", env)
        check("卸载先只列出要撤什么", code == 0 and exe.is_file() and running() and "--yes" in text, text[-2000:])
        code, text = entry(install / "uninstall.cmd", env, "--yes", "--remove-data")
        check("卸载", code == 0, text[-2000:])
        check("安装目录和数据目录已清掉", not install.exists() and not data.exists(),
              [str(p) for f in (install, data) if f.exists() for p in f.iterdir()])
        time.sleep(1)
        check("端口已放开", not listening(gateway) and not listening(upstream))
        check("开机自启登记没被动过", run_key() == before)
        check("没往用户 PATH 里写临时目录", root.name.lower() not in user_path().lower(), root.name)
        ours = [line for line in formal_events()[recorded:] if "fake" in line or str(upstream) in line]
        check("正在用的那个没记下冒烟的假 adb", not ours, ours)
    finally:
        # 出错时也收干净：只结束从临时目录里启动的进程
        quoted = str(root).replace("'", "''")
        subprocess.run(["powershell", "-NoProfile", "-Command",
                        f"Get-Process | Where-Object {{ $_.Path -and $_.Path.StartsWith('{quoted}', 'OrdinalIgnoreCase') }} "
                        "| Stop-Process -Force -ErrorAction SilentlyContinue"], capture_output=True, timeout=60)
        time.sleep(0.5)
        shutil.rmtree(root, ignore_errors=True)
        print("临时目录已删" if not root.exists() else f"临时目录没删干净：{root}")


if __name__ == "__main__":
    main()
