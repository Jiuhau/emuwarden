"""东西都装在哪：安装目录、数据目录、安装记录、中控台公布的位置，以及安装包的清单。

安装目录里的 install.json 是安装记录（哪一版、每个文件的摘要）。
%LOCALAPPDATA%\\EmuWarden\\location.json 是固定位置的便条，写着装到了哪，不随数据目录搬家。

写和猜分开：猜出来的位置（开机自启登记的、正在跑的）只拿来看，要写就得有 --root 或安装记录写明。
测试时所有固定位置跟着 EMUWARDEN_SANDBOX 走，写之前都过 may_write（见 mcp\\emuwarden_paths.py）。
"""
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import shutil
import sys
import time

EXE = "EmuWarden.exe"
MANIFEST = "manifest.json"          # 安装包根上
RECORD = "install.json"             # 安装目录里
OLD = ".old"                        # 安装目录里，换文件时放上一版
GONE = ".removed"                   # 安装目录里，卸载时先整个挪到这儿再删；它在就是还没卸完
PAGE_ID = "emulators"
TEST_KEYS = "Software\\EmuWarden-Test\\"


def _load_paths():
    here = Path(__file__).resolve().parents[1]
    file = next(f for f in (here / "mcp/emuwarden_paths.py", here / "emuwarden_mcp/emuwarden_paths.py") if f.is_file())
    spec = importlib.util.spec_from_file_location("emuwarden_paths", file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


emuwarden_paths = _load_paths()
may_write, sandbox, testing, RealPlaceError = (
    emuwarden_paths.may_write, emuwarden_paths.sandbox, emuwarden_paths.testing, emuwarden_paths.RealPlaceError)


class SetupError(RuntimeError):
    """给用户看的原因，不带堆栈。"""


def run_key():
    """开机自启在哪个注册表键。测试用临时键名。"""
    box = sandbox()
    return TEST_KEYS + box.name if box else r"Software\Microsoft\Windows\CurrentVersion\Run"


def may_write_key(key):
    if testing() and not key.startswith(TEST_KEYS):
        raise RealPlaceError(f"测试要写注册表 {key}，不是临时键名")
    return key


def home():
    """各家 AI 配置所在的用户目录。"""
    box = sandbox()
    return box / "user" if box else Path.home()


def read_json(path, default=None):
    try:
        value = json.loads(Path(path).read_text(encoding="utf-8-sig"))
        return value if isinstance(value, dict) else default
    except (OSError, ValueError):
        return default


def write_json(path, value):
    path = may_write(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name(path.name + ".tmp")
    with temp.open("w", encoding="utf-8") as file:
        file.write(json.dumps(value, ensure_ascii=False, indent=1))
        file.flush()
        os.fsync(file.fileno())     # 断电后不会剩一个有名字没内容的文件
    os.replace(temp, path)


def local_app_data():
    if not sandbox() and not os.environ.get("LOCALAPPDATA"):
        raise SetupError("环境变量 LOCALAPPDATA 为空，无法确定写入位置")
    return Path(emuwarden_paths.local_app_data())


def state_dir():
    return local_app_data() / "EmuWarden"


def location_file():
    return state_dir() / "location.json"


def same_path(a, b):
    return os.path.normcase(os.path.abspath(a)) == os.path.normcase(os.path.abspath(b))


def is_under(path, folder):
    path, folder = (os.path.normcase(os.path.abspath(p)) for p in (path, folder))
    return path.startswith(folder.rstrip("\\") + "\\")


def registered_exe():
    """开机自启登记的程序；没登记返回 None。"""
    import winreg
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, run_key()) as key:
            return str(winreg.QueryValueEx(key, "EmuWarden")[0]).strip().strip('"') or None
    except OSError:
        return None


def forget_registered_exe():
    import winreg
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, may_write_key(run_key()), 0, winreg.KEY_SET_VALUE) as key:
        winreg.DeleteValue(key, "EmuWarden")


def installed(root):
    """装着没有。升级断在换这个文件的那一刻时，它还在 .old 里，也算装着；卸到一半的也算，得接着卸完。"""
    root = Path(root)
    return (root / EXE).is_file() or (root / OLD / EXE).is_file() or (root / GONE).is_dir()


def own_root():
    """这份脚本本身就在安装目录里时，返回那个目录；从安装包里跑返回 None。"""
    parent = Path(__file__).resolve().parents[1]
    return parent if (parent / RECORD).is_file() or (parent / OLD / RECORD).is_file() else None


def find_root(given=None, write=False):
    """
    装在哪：--root → 脚本自己所在的安装目录 → 安装记录 → 猜（开机自启登记的、正在跑的）→ 默认位置。
    要写（write）的时候不认猜的，说出来让人用 --root 点明。
    """
    if given:
        return Path(os.path.abspath(given))
    if root := own_root():
        return root
    noted = (read_json(location_file()) or {}).get("installDir")
    if noted and installed(noted):
        return Path(noted)
    default = local_app_data() / "Programs" / "EmuWarden"
    from procs import processes
    for exe in (registered_exe(), *(p.path for p in processes() if p.name.lower() == EXE.lower())):
        if exe and Path(exe).name.lower() == EXE.lower() and installed(Path(exe).parent) and (not sandbox() or is_under(exe, sandbox())):
            if write and not same_path(Path(exe).parent, default):
                raise SetupError(f"检测到 {Path(exe).parent}，但缺少安装记录。如确认是目标目录，请附加：\n  --root \"{Path(exe).parent}\"")
            return Path(exe).parent
    return default


def paths_of(root):
    """和程序同一套规则解析出来的路径。程序是另外打开的，拿不到这个终端里的 EMUWARDEN_ 变量，这里也不认，只留沙盒。"""
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("EMUWARDEN_") or k.upper() == emuwarden_paths.SANDBOX}
    env["LOCALAPPDATA"] = str(local_app_data())
    try:
        return emuwarden_paths.Paths(root, env=env)
    except (OSError, ValueError, emuwarden_paths.IsolationError) as error:
        raise SetupError(f"无法解析路径配置 {Path(root) / 'paths.json'}：{error}。请修正配置后重试") from None


def program(root):
    """
    要运行的 EmuWarden.exe。沙盒里那份的配置不齐就不运行：没写 Instance 的会以正式的身份起来，--quit 会把正式的退掉。
    """
    may_write(root)
    try:
        emuwarden_paths.require_isolated(paths_of(root))
    except emuwarden_paths.IsolationError as error:
        raise SetupError(str(error)) from None
    return str(Path(root) / EXE)


# ---------- 文件和清单 ----------
def file_hash(path):
    with open(path, "rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def is_link(path):
    return os.path.islink(path) or os.path.isjunction(path)


def files_under(root):
    """相对路径（用 /）。跳过 Python 自己生成的缓存，不进联接。"""
    root = Path(root)
    stack = [root]
    while stack:
        with os.scandir(stack.pop()) as entries:
            for entry in entries:
                if is_link(entry.path):
                    yield Path(entry.path).relative_to(root).as_posix()
                elif entry.is_dir():
                    if entry.name != "__pycache__":
                        stack.append(Path(entry.path))
                else:
                    yield Path(entry.path).relative_to(root).as_posix()


def differences(root, files, only=None):
    """(缺的或被改过的, 多出来的)。only 只看这一个顶层文件或文件夹。"""
    root = Path(root)
    wanted = {k: v for k, v in files.items() if only is None or k.split("/")[0] == only}
    bad = []
    for rel, digest in wanted.items():
        path = root / rel
        try:
            if file_hash(path) != digest:
                bad.append(rel)
        except OSError:
            bad.append(rel)
    extra = []
    for top in {k.split("/")[0] for k in wanted if "/" in k}:
        if (root / top).is_dir():
            extra += [f"{top}/{rel}" for rel in files_under(root / top) if f"{top}/{rel}" not in wanted]
    return sorted(bad), sorted(extra)


def remove(path):
    """删文件或文件夹。联接只删联接本身，不碰它指向的地方。"""
    path = Path(path)
    may_write(path.parent)

    def unlock(function, name, error):
        if isinstance(error, FileNotFoundError):
            return
        os.chmod(name, 0o700)
        function(name)

    for attempt in range(10):
        try:
            if os.path.isjunction(path):
                os.rmdir(path)
            elif path.is_symlink() or path.is_file():
                path.chmod(0o700)
                path.unlink()
            elif path.is_dir():
                shutil.rmtree(path, onexc=unlock)
            return
        except FileNotFoundError:
            return
        except OSError:
            if attempt == 9:
                raise
            time.sleep(0.3)


class Package:
    """解开的安装包：根上是清单、插件说明和页面，app\\ 里是要装的东西。"""

    def __init__(self, root):
        self.root = Path(root)
        self.app = self.root / "app"
        manifest = read_json(self.root / MANIFEST)
        if not manifest or not isinstance(manifest.get("files"), dict) or not self.app.is_dir():
            raise SetupError(f"{self.root} 不是有效的模拟器管家安装包，或未完整解压。请重新解压安装包后重试")
        self.manifest = manifest
        self.version, self.commit = manifest["version"], manifest.get("commit", "")
        self.files = {k[4:]: v for k, v in manifest["files"].items() if k.startswith("app/")}

    @property
    def tops(self):
        return sorted({name.split("/")[0] for name in self.files})

    @classmethod
    def around_me(cls):
        """这份脚本所在的安装包；从安装目录里跑返回 None。"""
        root = Path(__file__).resolve().parents[2]
        return cls(root) if (root / MANIFEST).is_file() else None


# ---------- 中控台 ----------
def console():
    """中控台公布的位置；没装返回 None。它正在跑我们的命令时也当没有：这时回头去问它会互相等。"""
    if os.environ.get("AGENT_CONSOLE_PLUGIN_DIR"):
        return None
    found = read_json(local_app_data() / "AgentConsole" / "location.json")
    cli = (found or {}).get("cli")
    return found if isinstance(cli, list) and cli and all(isinstance(x, str) for x in cli) else None


def console_command(*args):
    import subprocess
    cli = console()["cli"]
    may_write(cli[-1])      # 测试里只能是假的中控台
    done = subprocess.run([*cli, *args], capture_output=True, timeout=900, stdin=subprocess.DEVNULL,
                          creationflags=subprocess.CREATE_NO_WINDOW)
    return done.returncode, done.stdout.decode("utf-8", "replace"), done.stderr.decode("utf-8", "replace")


def console_page():
    """中控台里的模拟器页：plugin list 给的那一行；没装是 {}；没有中控台或问不出来是 None。"""
    if not console():
        return None
    try:
        code, out, _ = console_command("plugin", "list", "--json")
        value = json.loads(out) if code == 0 else None
    except (OSError, ValueError, __import__("subprocess").TimeoutExpired):
        return None
    if not isinstance(value, dict) or not isinstance(value.get("plugins"), list):
        return None
    return next((r for r in value["plugins"] if r.get("id") == PAGE_ID), {})


def console_line(*args):
    return " ".join(f'"{x}"' if " " in x else x for x in (*console()["cli"], *args))


def say(text=""):
    print(text, flush=True)


# 这两种开头的行，中控台装完、卸完会原样显示给用户（一行一件，最多 300 字）
NEXT, LEFT = "下一步：", "还留着："


def utf8_output():
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure") and not stream.isatty():
            stream.reconfigure(encoding="utf-8", errors="replace")
