"""后台任务的证人：替网关核对派活宿主代起的终端属于哪个后台任务。

走 ACP 的客户端（Kimi）把 shell 命令交给派活宿主代起终端，终端和客户端进程没有父子关系，两边只共有
环境变量 AGENT_TASK_ID。AI 进程多是管理员权限，EmuWarden 读不到，由同权限的 MCP 服务读了回答
「是不是同一个任务」。不改占用，也不把任务编号交出去。
"""
import ctypes as ct
from ctypes import wintypes as wt
import json
import os
import threading
import time

import lease_pipe

TASK_VAR = "AGENT_TASK_ID"
_MAX_ENV = 256 * 1024
_RETRY_SECONDS = 5


def _apis():
    kernel = ct.WinDLL("kernel32", use_last_error=True)
    ntdll = ct.WinDLL("ntdll")
    kernel.OpenProcess.argtypes = [wt.DWORD, wt.BOOL, wt.DWORD]
    kernel.OpenProcess.restype = wt.HANDLE
    kernel.ReadProcessMemory.argtypes = [wt.HANDLE, ct.c_void_p, ct.c_void_p, ct.c_size_t, ct.c_void_p]
    kernel.GetProcessTimes.argtypes = [wt.HANDLE] + [ct.POINTER(ct.c_uint64)] * 4
    kernel.CloseHandle.argtypes = [wt.HANDLE]
    ntdll.NtQueryInformationProcess.argtypes = [wt.HANDLE, ct.c_int, ct.c_void_p, wt.ULONG, ct.c_void_p]
    return kernel, ntdll


def task_of(pid: int, birth: int) -> str | None:
    """进程 pid（创建时间须是 birth，防编号复用）环境里的任务编号；没有或读不到返回 None。仅 64 位。"""
    kernel, ntdll = _apis()
    handle = kernel.OpenProcess(0x0410, False, pid)  # QUERY_INFORMATION | VM_READ
    if not handle:
        return None

    def read(address, size):
        buf = ct.create_string_buffer(size)
        return buf.raw if address and kernel.ReadProcessMemory(handle, address, buf, size, None) else None

    def pointer(address):
        raw = read(address, 8)
        return int.from_bytes(raw, "little") if raw else 0

    try:
        times = [ct.c_uint64() for _ in range(4)]
        if not kernel.GetProcessTimes(handle, *map(ct.byref, times)) or times[0].value != birth:
            return None
        basic = (ct.c_uint64 * 6)()  # PROCESS_BASIC_INFORMATION，第二格是 PEB 地址
        if ntdll.NtQueryInformationProcess(handle, 0, basic, ct.sizeof(basic), None):
            return None
        params = pointer(basic[1] + 0x20)
        if not params:
            return None
        env, size = pointer(params + 0x80), pointer(params + 0x3F0)
        block = read(env, min(size, _MAX_ENV)) if size else None
        if block is None:
            return None
        for line in block.decode("utf-16-le", "replace").split("\0"):
            name, _, value = line.partition("=")
            if name.upper() == TASK_VAR:
                return value or None
        return None
    finally:
        kernel.CloseHandle(handle)


def answer(question: dict, task: str) -> dict:
    return {"match": bool(task) and task_of(int(question["pid"]), int(question["birth"])) == task}


def _session(task: str, pipe: str, verify) -> bool:
    """接一次管道，回答到断开为止。返回 False 表示对方明说不需要证人。"""
    kernel = lease_pipe._windows()
    handle = lease_pipe._connect(kernel, time.monotonic() + 5, pipe)
    try:
        verify(kernel, handle)
        pending = bytearray()

        def send(message):
            data = (json.dumps(message, separators=(",", ":")) + "\n").encode()
            count = wt.DWORD()
            lease_pipe._check(kernel.WriteFile(handle, data, len(data), ct.byref(count), None))

        def receive():
            while b"\n" not in pending:
                chunk, count = ct.create_string_buffer(512), wt.DWORD()
                lease_pipe._check(kernel.ReadFile(handle, chunk, len(chunk), ct.byref(count), None))
                if not count.value or len(pending) > 4096:
                    raise lease_pipe.PipeError("证人管道断开")
                pending.extend(chunk.raw[:count.value])
            line, _, rest = bytes(pending).partition(b"\n")
            pending[:] = rest
            return json.loads(line.decode("utf-8-sig"))

        send({"op": "witness"})
        hello = receive()
        if not hello.get("ok"):
            return hello.get("state") != "not_needed"
        while True:
            send(answer(receive(), task))
    finally:
        kernel.CloseHandle(handle)


def serve(task: str, pipe: str = lease_pipe.PIPE, verify=lease_pipe._verify_server):
    """常驻：EmuWarden 重启或没开时隔几秒重连。"""
    while True:
        try:
            if not _session(task, pipe, verify):
                return
        except (lease_pipe.PipeError, OSError, ValueError, KeyError, TypeError):
            pass
        time.sleep(_RETRY_SECONDS)


def start():
    """只有后台任务需要：窗口里的终端本来就在客户端进程链下。"""
    task = os.environ.get(TASK_VAR)
    if os.name == "nt" and task:
        threading.Thread(target=serve, args=(task,), name="emuwarden-witness", daemon=True).start()
