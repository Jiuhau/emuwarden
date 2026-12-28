"""全部本机路径的解析处，规则与 src/AppPaths.cs 一一对应（改一边要改另一边）。

优先级：安装目录下的 paths.json → 数据目录下的 config.json → 自动发现 → 不含个人路径的默认值。
DataDir 只能来自环境变量 EMUWARDEN_DATA_DIR 或 paths.json。paths.json 的位置可用 EMUWARDEN_PATHS_FILE 改。

测试的总闸也在这里：环境变量 EMUWARDEN_SANDBOX 把所有固定位置整体改到一个临时目录（<目录>\\user 当用户目录）。
测试在跑的时候，要写的地方必须在这个目录里；没设、或落在外面，may_write 直接报错，一个字节都不写。

隔离实例和测试也找不到真模拟器：只认 paths.json、config.json 写明的、沙盒里的那一份，不能用就报错，不往别处找。
规则和起因见 src/Isolation.cs，沙盒也可以写在 paths.json 的 Sandbox 里。
"""
from functools import lru_cache
import json
import os
from pathlib import Path
import re
import string
import sys
import tempfile


SANDBOX = "EMUWARDEN_SANDBOX"


class RealPlaceError(RuntimeError):
    """测试要写到真实位置。不是给用户看的原因，不许当普通失败吞掉。"""


class IsolationError(RuntimeError):
    """隔离实例的配置会碰到真模拟器或正式的管家，不往下走。"""


def testing():
    """
    是不是测试在跑：设了临时目录，或者在源码目录里、主程序就是测试。装好的那份不看主程序：
    别的项目的测试和脚本会引用它，不归这里管。
    """
    main = sys.modules.get("__main__")
    spec, file = getattr(main, "__spec__", None), getattr(main, "__file__", None) or ""
    source = os.path.basename(os.path.dirname(os.path.abspath(__file__))) == "emuwarden_mcp"
    return bool(os.environ.get(SANDBOX)) or source and (
        bool(spec and spec.name.startswith("unittest")) or os.path.basename(file).startswith("test_"))


def _inside(path, folder):
    path, folder = (os.path.normcase(os.path.realpath(p)).rstrip("\\") for p in (path, folder))
    return path == folder or path.startswith(folder + "\\")


def real_profile():
    """当前登录账号真实的用户目录。按账号问系统：改 USERPROFILE、LOCALAPPDATA 都影响不到它。"""
    import ctypes
    from ctypes import wintypes

    kernel, token = ctypes.WinDLL("kernel32"), wintypes.HANDLE()
    kernel.GetCurrentProcess.restype = wintypes.HANDLE
    ctypes.WinDLL("advapi32").OpenProcessToken(wintypes.HANDLE(kernel.GetCurrentProcess()), 8, ctypes.byref(token))
    try:
        text, size = ctypes.create_unicode_buffer(1024), wintypes.DWORD(1024)
        if not ctypes.WinDLL("userenv").GetUserProfileDirectoryW(token, text, ctypes.byref(size)):
            raise RealPlaceError("问不到真实的用户目录，不敢写")
        return text.value
    finally:
        kernel.CloseHandle(token)


def real_local_app_data():
    # 这个键里存的是展开过的原文，不带环境变量
    return _registry("HKEY_CURRENT_USER", r"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", "Local AppData") \
        or os.path.join(real_profile(), r"AppData\Local")


def real_emulators():
    """本机真装着的模拟器。隔离实例和测试只拿它来拒绝，绝不拿来用。"""
    for found, markers in ((_discover_ld, LD_MARKERS), (_discover_mumu, MUMU_MARKERS)):
        yield from (d for d in found(os.environ) if _has(d, markers))


def real_places():
    """这台机器上真在用的固定位置，连同真模拟器的目录。"""
    local, profile = real_local_app_data(), real_profile()
    places = [os.path.join(local, name) for name in ("EmuWarden", r"Programs\EmuWarden", "AgentConsole")]
    exe = _registry("HKEY_CURRENT_USER", r"Software\Microsoft\Windows\CurrentVersion\Run", "EmuWarden")
    return places + [p for p in (exe and os.path.dirname(exe), profile) if p] + list(real_emulators())


def _overlaps(folder, place):
    # 用户目录底下的临时文件夹可以用，别的真实位置底下不行
    temp = tempfile.gettempdir()
    return _inside(place, folder) or _inside(folder, place) and not (_inside(temp, place) and _inside(folder, temp))


def sandbox():
    """测试用的临时目录；没设返回 None。选到真实位置里面、或把真实位置包进去的，报错。"""
    folder = os.environ.get(SANDBOX)
    if not folder:
        return None
    folder = os.path.realpath(folder)
    for place in real_places():
        if _overlaps(folder, place):
            raise RealPlaceError(f"{SANDBOX} 不能指到 {folder}：和真实位置 {place} 重叠")
    return Path(folder)


def may_write(path):
    """要写的路径。测试在跑、又不在临时目录里就报错。跟着联接走到底再判。"""
    if testing():
        box = sandbox()
        if not box or not _inside(path, box):
            raise RealPlaceError(f"测试要写 {path}，不在临时目录里" + (f"（{box}）" if box else f"：先设 {SANDBOX}"))
    return Path(path)


def local_app_data(env=None):
    box = sandbox() if env is None else None
    if box:
        return str(box / "user/AppData/Local")
    env = os.environ if env is None else env
    return env.get("LOCALAPPDATA") or str(Path.home() / "AppData/Local")


def _read(file):
    data = json.loads(Path(file).read_text(encoding="utf-8-sig"))
    if not isinstance(data, dict):
        raise ValueError(f"{file} 必须是 JSON 对象")
    return data


# paths.json 能写的键，同 AppPaths.Keys。InstallRoot 是以前的安装脚本写的，现在不用
KEYS = ("DataDir", "LockFile", "CacheDir", "LdPlayerDir", "MuMuDir", "HerdrBin", "SchedulerDatabase", "SchedulerPort", "AgentRegistryDir",
        "ClientProcessNames", "ClaudeSessionDirs", "RemoteProcessNames", "AppNames", "AutoReversePorts", "InstallRoot")
ISOLATION_KEYS = ("Instance", "Sandbox", "TestEmulatorProcess")


def read_paths(file, isolated=False):
    """
    读 paths.json，键名不分大小写，换成标准写法。认不出的、写重的、隔离用的三个键写了却是空的，都报错：
    当没看见的话，写错一个字的隔离实例就成了正式的，会去找真模拟器。
    """
    data, known = _read(file), {}
    names = {k.lower(): k for k in KEYS + ISOLATION_KEYS}
    isolated = isolated or any(names.get(k.lower()) in ISOLATION_KEYS for k in data)

    def bad(why):
        return (IsolationError if isolated else ValueError)(f"{file} {why}")

    for name, value in data.items():
        key = names.get(name.lower())
        if not key:
            raise bad(f"里有认不出的键 {name}，改对或删掉")
        if key in known:
            raise bad(f"里 {key} 写了两遍")
        if key in ISOLATION_KEYS and not (isinstance(value, str) and value.strip()):
            raise bad(f"里的 {key} 是空的，写上或整行删掉")
        if key == "AutoReversePorts" and not (isinstance(value, list) and
                all(type(port) is int and 1 <= port <= 65535 for port in value)):
            raise bad("的 AutoReversePorts 必须是 1 到 65535 的整数端口数组")
        known[key] = value
    return known


def _text(data, key):
    value = data.get(key)
    return os.path.expandvars(value) if isinstance(value, str) and value.strip() else None


def _registry(hive, key, name):
    try:
        import winreg

        root = getattr(winreg, hive)
        with winreg.OpenKey(root, key, 0, winreg.KEY_READ | winreg.KEY_WOW64_64KEY) as handle:
            value = winreg.QueryValueEx(handle, name)[0]
        value = value.strip().strip('"').rstrip("\\")
        return value if len(value) > 2 else None
    except (ImportError, OSError, AttributeError):
        return None


def _roots(env):
    yield env.get("ProgramFiles") or ""
    for letter in string.ascii_uppercase:
        root = f"{letter}:\\"
        try:
            import ctypes

            if ctypes.windll.kernel32.GetDriveTypeW(root) == 3:  # DRIVE_FIXED
                yield root
        except (AttributeError, OSError):
            return


def _discover_ld(env):
    yield _registry("HKEY_CURRENT_USER", r"Software\leidian\ldplayer9", "InstallDir")
    for root in _roots(env):
        yield os.path.join(root, "leidian", "LDPlayer9")
        yield os.path.join(root, "LDPlayer", "LDPlayer9")


def _discover_mumu(env):
    yield _registry(
        "HKEY_LOCAL_MACHINE",
        r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayer",
        "InstallLocation",
    )
    for root in _roots(env):
        yield os.path.join(root, "MuMu")
        yield os.path.join(root, "Netease", "MuMu")


LD_MARKERS = ("ldconsole.exe",)
MUMU_MARKERS = (os.path.join("nx_main", "mumu-cli.exe"), "mumu-cli.exe")
PROGRAMS = ("adb.exe", "ldconsole.exe", "mumu-cli.exe", r"nx_main\adb.exe", r"nx_main\mumu-cli.exe")
# 真模拟器的进程名，不能拿来当假的
REAL_PLAYERS = ("dnplayer", "ld9box", "mumu", "nemu", "hd-player", "nox", "memu")


def _has(directory, markers):
    return bool(directory) and any(os.path.isfile(os.path.join(directory, m)) for m in markers)


def is_real(program):
    """
    是不是拷进沙盒的真 adb、真厂商命令行，同 Isolation.IsReal。真 adb 里都有它自己的端口变量名，不管哪来的都认得出；
    厂商命令行和本机装着的逐字节比。
    """
    try:
        content = Path(program).read_bytes()
    except OSError:
        return False
    if b"ANDROID_ADB_SERVER_PORT" in content:
        return True
    others = (os.path.join(d, p) for d in real_emulators() for p in PROGRAMS)
    return bool(content) and any(os.path.isfile(f) and os.path.getsize(f) == len(content) and Path(f).read_bytes() == content for f in others)


def real_port(port):
    """正式的管家或真模拟器用的端口。"""
    return port in (5037, 15037, 6820, 7555) or 5554 <= port <= 5682 or 16384 <= port < 16384 + 32 * 64


class Paths:
    def __init__(self, install_root, env=None, ld_found=None, mumu_found=None):
        self.env = os.environ if env is None else env
        self.install_root = Path(install_root).resolve()
        self.paths_file = Path(self.env.get("EMUWARDEN_PATHS_FILE") or self.install_root / "paths.json")
        # paths.json 写坏了必须直接报错：悄悄退回默认值会换掉更新锁位置
        self._paths = read_paths(self.paths_file, bool(self.env.get(SANDBOX))) if self.paths_file.is_file() else {}
        local = local_app_data(env)
        self.data_dir = Path(
            self.env.get("EMUWARDEN_DATA_DIR") or _text(self._paths, "DataDir") or Path(local) / "EmuWarden"
        )
        try:
            config = self.data_dir / "config.json"
            self._config = _read(config) if config.is_file() else {}
        except (OSError, ValueError):
            self._config = {}
        # 测试没换掉查找函数：不许去注册表和各个盘上找，也不认正式那份 config.json 里写的目录
        self._bare_test = testing() and not (ld_found or mumu_found)
        self._ld_found = ld_found or (lambda: _discover_ld(self.env))
        self._mumu_found = mumu_found or (lambda: _discover_mumu(self.env))

    def _value(self, key):
        return _text(self._paths, key) or _text(self._config, key)

    def _path(self, key, default):
        return Path(self._value(key) or default)

    @property
    def scheduler_database(self):
        """后台调度程序的记账库，同 AppPaths.SchedulerDatabase。它的接口口令文件在同一目录。"""
        return self._path("SchedulerDatabase",
                          Path(os.path.abspath(self.data_dir)).parent / "agent-scheduler" / "scheduler.sqlite")

    @property
    def scheduler_port(self):
        """调度程序本机接口的端口。只有 Python 这边用。"""
        for source in (self._paths, self._config):
            value = source.get("SchedulerPort")
            if isinstance(value, str) and value.strip().isdigit():
                value = int(value)
            if type(value) is int and 0 < value < 65536:
                return value
        return 6802

    @property
    def lock_file(self):
        """和自动更新任务共用的设备范围锁。默认放在数据目录旁边。"""
        return self._path("LockFile", Path(os.path.abspath(self.data_dir)).parent / "emu-update.lock")

    @property
    def cache_dir(self):
        return self._path("CacheDir", self.data_dir / "cache")

    @property
    def agent_registry_dir(self):
        """可选的账号登记目录；没配返回 None，按各家默认会话目录找。"""
        value = self._value("AgentRegistryDir")
        return Path(value) if value else None

    @property
    def instance(self):
        """隔离实例名，同 AppPaths.Instance。"""
        value = _text(self._paths, "Instance")
        return value if value and re.fullmatch(r"[A-Za-z0-9_-]+", value) else None

    @property
    def sandbox(self):
        """测试用的沙盒目录，同 AppPaths.Sandbox：环境变量，或 paths.json 的 Sandbox。"""
        return self.env.get(SANDBOX) or _text(self._paths, "Sandbox")

    @property
    def isolated(self):
        """隔离实例或开着沙盒，同 AppPaths.Isolated。"""
        return bool(self.sandbox) or "Instance" in self._paths or "TestEmulatorProcess" in self._paths

    def in_sandbox(self, path):
        return bool(self.sandbox) and _inside(path, self.sandbox)

    def may_run(self, program):
        """要跑的 adb、厂商命令行。隔离时必须在沙盒里，同 Isolation.CheckProgram。"""
        if self.isolated and not self.in_sandbox(program):
            raise IsolationError(f"隔离实例要运行 {program}，不在沙盒 {self.sandbox or '（没设）'} 里，没有运行")
        if self.isolated and is_real(program):
            raise IsolationError(f"{program} 是真的，会连上正在用的模拟器，没有运行")
        return program

    @property
    def gateway_port(self):
        """ADB 网关端口，和管家读同一个 config.json。隔离时必须写明自己的；测试没写就是 0，谁也连不上。"""
        value = self._config.get("GatewayPort")
        value = value if type(value) is int and 0 < value < 65536 else None
        if self.isolated:
            if value and not real_port(value):
                return value
            if value or "Instance" in self._paths:
                raise IsolationError(f"隔离实例的 config.json 要写明自己的 GatewayPort，{value or 5037} 是正式的管家或真模拟器用的")
            return 0
        return 0 if self._bare_test else value or 5037

    @property
    def claude_session_dirs(self):
        rows = self._paths.get("ClaudeSessionDirs")
        rows = rows.values() if isinstance(rows, dict) else ()
        return [Path(os.path.expandvars(v)) for v in rows if isinstance(v, str) and v.strip()]

    def _first_dir(self, key, found, markers):
        if self.isolated:
            # 只认写明的那一个：不能用就报错，绝不退到自动发现，那找到的是真模拟器
            only = self._value(key)
            if not only:
                return None
            if not _has(only, markers):
                raise IsolationError(f"隔离实例的 {key} 写的是 {only}，里面没有 {' 或 '.join(markers)}。不会去别处找")
            for file in (only, *(os.path.join(only, m) for m in (*markers, "adb.exe", r"nx_main\adb.exe"))):
                if not self.in_sandbox(file):
                    raise IsolationError(f"隔离实例的 {key} 指到了沙盒 {self.sandbox or '（没设）'} 外面：{file}")
            return Path(only)
        if self._bare_test:
            return None
        for configured in (_text(self._paths, key), _text(self._config, key)):
            if _has(configured, markers):
                return Path(configured)
        return next((Path(d) for d in found() if _has(d, markers)), None)

    @property
    def ld_dir(self):
        return self._first_dir("LdPlayerDir", self._ld_found, LD_MARKERS)

    @property
    def mumu_dir(self):
        return self._first_dir("MuMuDir", self._mumu_found, MUMU_MARKERS)

    def emulator_dirs(self):
        """(雷电, MuMu)。没装的给一个按厂商默认目录名拼出的不存在路径，调用方照常用 is_file 判断。"""
        base = Path(self.env.get("ProgramFiles") or "Program Files")
        if self.isolated or self._bare_test:    # 厂商的默认目录里可能真装着
            base = self.install_root / "no-emulator"
        return self.ld_dir or base / "leidian/LDPlayer9", self.mumu_dir or base / "Netease/MuMu"


def require_isolated(paths, real=None):
    """
    运行隔离实例之前的总检查，和 Isolation.Require、RequirePorts 一样；正式的什么都不查。
    real：真在用的位置，测试替换。
    """
    if not paths.isolated:
        return

    def must(ok, why):
        if not ok:
            raise IsolationError("隔离实例不能启动：" + why)

    must(paths.sandbox, "paths.json 里没写 Sandbox（沙盒目录）")
    for place in real_places() if real is None else real:
        must(not _overlaps(paths.sandbox, place), f"沙盒 {paths.sandbox} 和真实位置 {place} 重叠")
    must(paths.instance, "paths.json 里没写 Instance，会用到正式那份的管道和退出信号")
    player = _text(paths._paths, "TestEmulatorProcess")
    must(player, "没写 TestEmulatorProcess（假模拟器的进程名），会把真模拟器当成自己的")
    must(not player.lower().startswith(REAL_PLAYERS), f"TestEmulatorProcess 写的 {player} 是真模拟器的进程名")
    for name, path in (("安装目录", paths.install_root), ("数据目录", paths.data_dir), ("设备锁", paths.lock_file),
                       ("缓存目录", paths.cache_dir)):
        must(paths.in_sandbox(path), f"{name} {path} 不在沙盒 {paths.sandbox} 里")
    for key in ("GatewayPort", "UpstreamPort", "WebPort"):
        port = paths._config.get(key)
        must(type(port) is int and 0 < port < 65536 and not real_port(port),
             f"config.json 要写明自己的 {key}，不能是默认的或真模拟器用的（现在是 {port}）")
    for folder in filter(None, (paths.ld_dir, paths.mumu_dir)):     # 配了却不能用、或在沙盒外面，取目录这一步就会报错
        for program in PROGRAMS:
            must(not is_real(folder / program), f"{folder / program} 是真的，会连上正在用的模拟器。沙盒里只能放假的")


@lru_cache(maxsize=1)
def current():
    """安装后本文件在 <安装目录>\\mcp\\ 下，与 EmuWarden.exe 读同一个 paths.json。"""
    return Paths(Path(__file__).resolve().parent.parent)
