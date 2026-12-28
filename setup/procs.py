"""看本机进程：谁占着安装目录，管家在不在跑，问它有没有设备在用。只用系统自带的接口。"""
from collections import namedtuple
import ctypes as ct
from ctypes import wintypes as wt
import json
import os
from pathlib import Path
import subprocess
import sys
import time

from places import EXE, NEXT, SetupError, is_under, may_write, program, same_path, sandbox

Process = namedtuple("Process", "pid parent name path command")
NO_WINDOW = subprocess.CREATE_NO_WINDOW
PIPE_MISSING = "Windows 2"

_kernel = ct.WinDLL("kernel32", use_last_error=True)
_ntdll = ct.WinDLL("ntdll")


class _Entry(ct.Structure):
    _fields_ = [("size", wt.DWORD), ("usage", wt.DWORD), ("pid", wt.DWORD), ("heap", ct.c_size_t), ("module", wt.DWORD),
                ("threads", wt.DWORD), ("parent", wt.DWORD), ("priority", wt.LONG), ("flags", wt.DWORD),
                ("name", wt.WCHAR * 260)]


class _Text(ct.Structure):
    _fields_ = [("length", wt.USHORT), ("maximum", wt.USHORT), ("buffer", ct.c_void_p)]


_kernel.CreateToolhelp32Snapshot.restype = wt.HANDLE
_kernel.CreateToolhelp32Snapshot.argtypes = [wt.DWORD, wt.DWORD]
_kernel.Process32FirstW.argtypes = _kernel.Process32NextW.argtypes = [wt.HANDLE, ct.POINTER(_Entry)]
_kernel.OpenProcess.restype = wt.HANDLE
_kernel.OpenProcess.argtypes = [wt.DWORD, wt.BOOL, wt.DWORD]
_kernel.CloseHandle.argtypes = [wt.HANDLE]
_kernel.QueryFullProcessImageNameW.argtypes = [wt.HANDLE, wt.DWORD, wt.LPWSTR, ct.POINTER(wt.DWORD)]
_kernel.TerminateProcess.argtypes = [wt.HANDLE, wt.UINT]
_kernel.WaitForSingleObject.argtypes = [wt.HANDLE, wt.DWORD]
_ntdll.NtQueryInformationProcess.argtypes = [wt.HANDLE, ct.c_int, ct.c_void_p, wt.ULONG, ct.POINTER(wt.ULONG)]


def _image(handle):
    size = wt.DWORD(32768)
    text = ct.create_unicode_buffer(size.value)
    return text.value if _kernel.QueryFullProcessImageNameW(handle, 0, text, ct.byref(size)) else None


def _command(handle):
    data = ct.create_string_buffer(70000)
    if _ntdll.NtQueryInformationProcess(handle, 60, data, len(data), ct.byref(wt.ULONG())):
        return ""
    text = _Text.from_buffer(data)
    return ct.wstring_at(text.buffer, text.length // 2) if text.buffer else ""


def processes():
    """本机进程；看不了的（别的用户的）路径是 None。"""
    snapshot = _kernel.CreateToolhelp32Snapshot(2, 0)
    entry = _Entry(size=ct.sizeof(_Entry))
    rows = []
    try:
        more = _kernel.Process32FirstW(snapshot, ct.byref(entry))
        while more:
            handle = _kernel.OpenProcess(0x1000, False, entry.pid) if entry.pid > 4 else None
            path, command = None, ""
            if handle:
                try:
                    path, command = _image(handle), _command(handle)
                finally:
                    _kernel.CloseHandle(handle)
            rows.append(Process(entry.pid, entry.parent, entry.name, path, command))
            more = _kernel.Process32NextW(snapshot, ct.byref(entry))
    finally:
        _kernel.CloseHandle(snapshot)
    return rows


def terminate(process, seconds=5):
    """结束这个进程。编号已经换了人的不动。返回还在不在。"""
    if box := sandbox():        # 测试只能结束临时目录里的程序
        if os.path.normcase(str(box)) not in os.path.normcase(f"{process.path} {process.command}"):
            may_write(process.path)
    handle = _kernel.OpenProcess(0x1000 | 0x0001 | 0x00100000, False, process.pid)
    if not handle:
        return any(p.pid == process.pid and p.path == process.path for p in processes())
    try:
        if _image(handle) != process.path:
            return False
        _kernel.TerminateProcess(handle, 1)
        return _kernel.WaitForSingleObject(handle, int(seconds * 1000)) != 0
    finally:
        _kernel.CloseHandle(handle)


def trays(root):
    exe = Path(root) / EXE
    return [p for p in processes() if p.path and same_path(p.path, exe) and "console-plugin" not in p.command]


# ---------- 谁占着 Python 环境 ----------
def holders(root, rows=None):
    """(AI 客户端开的 MCP 服务, 别的在用这份 Python 的程序)。"""
    root, rows = Path(root), processes() if rows is None else rows
    server = os.path.normcase(str(root / "mcp" / "server.py"))
    env = root / "python-env"
    servers, others = [], []
    for p in rows:
        if p.pid == os.getpid():
            continue
        if server in os.path.normcase(p.command.replace("/", "\\")) and p.name.lower().startswith("python"):
            servers.append(p)
        elif p.path and is_under(p.path, env):
            others.append(p)
    return servers, others


def describe(process, rows):
    """「python.exe（进程 12，claude.exe 开的）：命令行」"""
    parent = next((p for p in rows if p.pid == process.parent), None)
    by = f"，{parent.name} 开的" if parent else ""
    command = " ".join(process.command.split())
    return f"{process.name}（进程 {process.pid}{by}）：{command[:200]}"


def owner_of(process, rows):
    """往上找到第一个不是 python、命令行外壳的程序名。"""
    seen, current = set(), process
    while current and current.pid not in seen:
        seen.add(current.pid)
        if not current.name.lower().startswith(("python", "uv", "cmd", "sh.", "bash", "conhost")):
            return current.name
        current = next((p for p in rows if p.pid == current.parent), None)
    return process.name


def free_python(root, say, seconds=5):
    """
    关掉占着 Python 环境的 MCP 服务，它们归 AI 客户端管，重新连接就回来。别的程序在用就停下说清是谁。
    管家刚退时，它起的小脚本要过一会儿才退完，所以等几秒再下结论。
    """
    deadline = time.monotonic() + seconds
    while True:
        rows = processes()
        servers, others = holders(root, rows)
        if not others or time.monotonic() > deadline:
            break
        time.sleep(0.3)
    if others:
        raise SetupError("有别的程序正在用这里的 Python，先关掉它们再来：\n"
                         + "\n".join("  " + describe(p, rows) for p in others))
    if not servers:
        return
    owners = sorted({owner_of(p, rows) for p in servers})
    left = [p for p in servers if terminate(p)]
    if left:
        raise SetupError("这几个 MCP 服务关不掉，先退出开着它们的 AI 客户端再来：\n"
                         + "\n".join("  " + describe(p, rows) for p in left))
    say(f"{NEXT}关掉了 AI 客户端开着的 emuwarden 工具（{'、'.join(owners)}），在那边重新连接 MCP 或重开窗口才能再用")


# ---------- 管家 ----------
def ask(root, request, timeout=15):
    """问正在跑的管家。用它自己目录里的脚本，走单独的进程；没在跑返回 None。"""
    code = ("import json,sys\nsys.path.insert(0,sys.argv[1])\nimport lease_pipe\n"
            "try: r=lease_pipe.call(json.loads(sys.argv[2]),timeout=float(sys.argv[3]))\n"
            "except Exception as e: r={'ok':False,'error':str(e)}\n"
            "sys.stdout.reconfigure(encoding='utf-8'); print(json.dumps(r,ensure_ascii=False))")
    done = subprocess.run([sys.executable, "-I", "-B", "-c", code, str(Path(root) / "mcp"), json.dumps(request), str(timeout)],
                          capture_output=True, timeout=timeout + 20, creationflags=NO_WINDOW, stdin=subprocess.DEVNULL)
    try:
        reply = json.loads(done.stdout.decode("utf-8"))
    except ValueError:
        error = done.stderr.decode("utf-8", "replace").strip().splitlines()
        return {"ok": False, "error": error[-1] if error else "没有回答"}
    return None if PIPE_MISSING in str(reply.get("error", "")) else reply


def devices_in_use(root):
    """有人在用的设备，一台一句；问不出来就抛错。"""
    reply = ask(root, {"op": "status"})
    if reply is None:
        return []
    if not reply.get("ok"):
        raise SetupError(f"问不到管家的状态（{reply.get('error') or reply.get('reason')}），不知道有没有模拟器在用")
    busy = []
    for d in reply.get("devices", []):
        if d.get("state") == "human_hold":
            busy.append(f"{d['device']}：你开着持续接管")
        elif d.get("state") == "held":
            busy.append(f"{d['device']}：{d.get('owner') or '有人'} 在用")
        elif d.get("readers_count") or d.get("readers"):
            busy.append(f"{d['device']}：有后台只读任务")
    return busy


def refuse_if_in_use(root, hint):
    if trays(root) and (busy := devices_in_use(root)):
        raise SetupError("还有模拟器在用，没有动手：\n" + "\n".join("  " + line for line in busy) + "\n" + hint)


def stop_tray(root, force=False, seconds=10):
    """让管家退出并等它退完。返回它原来在不在跑。"""
    may_write(root)
    running = trays(root)
    if not running:
        return False
    subprocess.run([program(root), "--quit"], timeout=30, creationflags=NO_WINDOW, stdin=subprocess.DEVNULL)
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if not trays(root):
            return True
        time.sleep(0.2)
    if force:
        for process in trays(root):
            terminate(process)
    if trays(root):
        raise SetupError("管家没有退出。从托盘菜单点「退出」后再来")
    return True


def start_tray(root):
    """经资源管理器打开：普通权限，也不挂在现在这个程序下面。"""
    exe = program(root)
    explorer = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "explorer.exe"
    subprocess.Popen([str(explorer), exe], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                     stderr=subprocess.DEVNULL)


def wait_ready(root, version=None, seconds=60, absent=30):
    """等到控制面有应答、网关接上端口、版本对得上。返回状态；不行就说明卡在哪。连着 absent 秒没见到进程就不等了。"""
    deadline, seen, why = time.monotonic() + seconds, time.monotonic(), "没有启动，或者起来就退出了"
    while time.monotonic() < deadline and time.monotonic() < seen + absent:
        if trays(root):
            seen = time.monotonic()
        reply = ask(root, {"op": "status"}, timeout=5)
        if reply and reply.get("ok"):
            # 一个模拟器都没装时网关不接管端口，控制面有应答就算装好
            if version and reply.get("version") != version:
                why = f"应答的是版本 {reply.get('version')}"
            elif not reply.get("gateway_port") or reply.get("setup_hint") or reply.get("gateway_listening"):
                return reply
            else:
                why = f"网关没接上端口 {reply['gateway_port']}：{reply.get('gateway_error') or '还没好'}"
        elif reply:
            why = reply.get("error") or reply.get("reason") or why
        time.sleep(0.4)
    raise SetupError(f"管家没有准备好：{why}")
