"""One request per authenticated, current-user EmuWarden v2 control pipe connection (Windows)."""
import ctypes as ct
from ctypes import wintypes as wt
import json
import os
from pathlib import Path
import time


if __package__:
    from .emuwarden_paths import current as paths
else:
    from emuwarden_paths import current as paths


def _pipe_name():
    instance = paths().instance
    if paths().isolated and not instance:
        return None     # 不带实例名的管道是正式那份的
    return r"\\.\pipe\EmuWarden.Control.v2" + (f".{instance}" if instance else "")


PIPE = _pipe_name()
MAX_RESPONSE = 512 * 1024


class PipeError(RuntimeError):
    pass


def _windows():
    kernel = ct.WinDLL("kernel32", use_last_error=True)
    signatures = {
        "WaitNamedPipeW": ([wt.LPCWSTR, wt.DWORD], wt.BOOL),
        "CreateFileW": ([wt.LPCWSTR, wt.DWORD, wt.DWORD, wt.LPVOID, wt.DWORD, wt.DWORD, wt.HANDLE], wt.HANDLE),
        "GetNamedPipeServerProcessId": ([wt.HANDLE, ct.POINTER(wt.ULONG)], wt.BOOL),
        "OpenProcess": ([wt.DWORD, wt.BOOL, wt.DWORD], wt.HANDLE),
        "QueryFullProcessImageNameW": ([wt.HANDLE, wt.DWORD, wt.LPWSTR, ct.POINTER(wt.DWORD)], wt.BOOL),
        "WriteFile": ([wt.HANDLE, wt.LPCVOID, wt.DWORD, ct.POINTER(wt.DWORD), wt.LPVOID], wt.BOOL),
        "PeekNamedPipe": ([wt.HANDLE, wt.LPVOID, wt.DWORD, wt.LPVOID, ct.POINTER(wt.DWORD), wt.LPVOID], wt.BOOL),
        "ReadFile": ([wt.HANDLE, wt.LPVOID, wt.DWORD, ct.POINTER(wt.DWORD), wt.LPVOID], wt.BOOL),
        "CloseHandle": ([wt.HANDLE], wt.BOOL),
    }
    for name, (params, result) in signatures.items():
        fn = getattr(kernel, name)
        fn.argtypes = params
        fn.restype = result
    return kernel


def _check(result):
    if not result:
        raise ct.WinError(ct.get_last_error())


def _verify_server(kernel, handle):
    pid = wt.ULONG()
    _check(kernel.GetNamedPipeServerProcessId(handle, ct.byref(pid)))
    process = kernel.OpenProcess(0x1000, False, pid.value)
    _check(process)
    try:
        size = wt.DWORD(32768)
        image = ct.create_unicode_buffer(size.value)
        _check(kernel.QueryFullProcessImageNameW(process, 0, image, ct.byref(size)))
        expected = Path(__file__).resolve().parent.parent / "EmuWarden.exe"
        if not expected.is_file() or not os.path.samefile(image.value, expected):
            raise PipeError("管道进程与本机安装的 EmuWarden 不匹配")
    finally:
        kernel.CloseHandle(process)


def _connect(kernel, deadline, pipe=PIPE):
    """打开一条控制管道；实例都在忙就等到 deadline。"""
    if not pipe:
        raise PipeError("隔离实例没写 Instance，不去连正式的管家")
    while time.monotonic() < deadline:
        handle = kernel.CreateFileW(pipe, 0xC0000000, 0, None, 3, 0x00110000, None)
        if handle != wt.HANDLE(-1).value:
            return handle
        error = ct.get_last_error()
        if error != 231:
            raise PipeError(f"EmuWarden 服务未连接（Windows {error}）")
        kernel.WaitNamedPipeW(pipe, 250)
    raise PipeError("等待 EmuWarden 控制服务超时")


def call(request: dict, timeout: float = 15) -> dict:
    """Send one JSON command to EmuWarden.Control.v2 and return the tray's decision."""
    if os.name != "nt":
        raise PipeError("EmuWarden 需要在 Windows 上运行")
    packet = (json.dumps(request, ensure_ascii=False, separators=(",", ":")) + "\n").encode()
    if len(packet) > 16384:
        raise ValueError("控制请求超过 16384 字节")
    k = _windows()
    deadline = time.monotonic() + timeout
    handle = None
    try:
        handle = _connect(k, deadline)
        _verify_server(k, handle)
        count = wt.DWORD()
        _check(k.WriteFile(handle, packet, len(packet), ct.byref(count), None))
        if count.value != len(packet):
            raise PipeError("EmuWarden 未收到完整请求")
        buf = bytearray()
        while time.monotonic() < deadline:
            available = wt.DWORD()
            _check(k.PeekNamedPipe(handle, None, 0, None, ct.byref(available), None))
            if not available.value:
                time.sleep(0.025)
                continue
            chunk = ct.create_string_buffer(min(available.value, 16384))
            _check(k.ReadFile(handle, chunk, len(chunk), ct.byref(count), None))
            buf.extend(chunk.raw[:count.value])
            if len(buf) > MAX_RESPONSE:
                raise PipeError("EmuWarden 响应过大")
            if b"\n" in buf:
                result = json.loads(buf.split(b"\n", 1)[0].decode("utf-8-sig"))
                if not isinstance(result, dict) or not isinstance(result.get("ok"), bool):
                    raise PipeError("EmuWarden 响应格式不完整")
                return result
        raise PipeError("EmuWarden 未在时限内响应控制请求")
    except (OSError, UnicodeError, ValueError) as exc:
        raise PipeError(f"EmuWarden 通信失败：{exc}") from exc
    finally:
        if handle:
            k.CloseHandle(handle)
