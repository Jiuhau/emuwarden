"""Admission for the installed legacy CLI. Its existing command results stay intact."""
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
from pathlib import Path
import re
from emuwarden_paths import current as paths, may_write
from job_guard import JobUnavailable, device_job, shared_read


class LegacyBusy(RuntimeError):
    pass


def canonical(device, inventory=None):
    if device.kind in ("ld", "mumu") and 0 <= device.index <= 9999:
        return f"{device.kind}:{device.index}"
    if inventory is None:
        from devices import list_devices
        inventory = list_devices()
    matches = {row["device"] for row in inventory if row["serial"] == device.serial}
    # Android's local scanner labels TCP port P as emulator-(P-1).
    alternate = re.fullmatch(r"emulator-(\d+)", device.serial)
    if alternate:
        wanted = str(int(alternate[1]) + 1)
        matches.update(row["device"] for row in inventory if row.get("serial")
                       and row["serial"].rsplit(":", 1)[-1] == wanted)
    if len(matches) != 1:
        raise LegacyBusy(f"无法把 {device.serial} 唯一匹配到已登记的模拟器实例")
    return matches.pop()


class _Overlapped(ctypes.Structure):
    _fields_ = [("internal", ctypes.c_size_t), ("internal_high", ctypes.c_size_t),
                ("offset", wintypes.DWORD), ("offset_high", wintypes.DWORD), ("event", wintypes.HANDLE)]


@contextmanager
def maintenance_range(key=None, path=None):
    """Guard a legacy --done or global ADB maintenance against both scheduled jobs and live leases."""
    import msvcrt
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    api = kernel.LockFileEx
    api.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.DWORD, wintypes.DWORD,
                    wintypes.DWORD, ctypes.POINTER(_Overlapped)]
    api.restype = wintypes.BOOL
    ranges = [(0, not key)]
    if key:
        kind, number = key.split(":")
        n = int(number)
        if kind not in ("ld", "mumu") or not 0 <= n <= 9999:
            raise ValueError("无效设备编号")
        ranges.append((2 + n if kind == "ld" else 1 if n == 0 else 16384 + n, True))
    path = may_write(path or paths().lock_file)
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b") as file:
        handle = msvcrt.get_osfhandle(file.fileno())
        for offset, exclusive in ranges:
            region = _Overlapped(offset=offset)
            if not api(handle, 3 if exclusive else 1, 0, 1, 0, ctypes.byref(region)):
                error = ctypes.get_last_error()
                if error == 33:
                    raise LegacyBusy("模拟器已有使用者或维护任务，本次跳过")
                raise ctypes.WinError(error)
        yield


def run(command, device, execute, request=None, started=None):
    key = canonical(device)
    if command == "down":
        with maintenance_range(key):
            return execute()
    try:
        options = {"request": request} if request else {}
        if command in ("read", "shot", "wait", "pull"):
            with shared_read(key, **options):
                return execute()
        if command == "up":
            reply = (request or __import__("lease_pipe").call)({"op": "power", "device": key, "action": "start"}, timeout=95)
            if not reply.get("ok"):
                raise LegacyBusy(reply.get("reason") or "开机失败")
            return 0
        with device_job(key, f"模拟器脚本 {command}", **options) as job:
            return job.perform("act", execute)
    except JobUnavailable as error:
        raise LegacyBusy(str(error)) from error
