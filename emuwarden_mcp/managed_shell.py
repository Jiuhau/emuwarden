"""One ADB shell-v2 service per operation. Never start adb or inherit its server settings."""
import socket
import struct
import time

if __package__:
    from . import devices
else:
    import devices

Error = devices.DeviceError


def shell(device, command, *, write=False, apk=None, timeout=15):
    deadline = time.monotonic() + timeout
    row = devices._resolve(device, timeout=min(timeout, 8))
    devices._assert_bound(row, None)
    devices._check_adb_endpoint(row)
    status = devices.pipe_call({"op": "status", "device": device}, timeout=max(0.1, min(4, deadline - time.monotonic())))
    port = devices.paths().gateway_port
    if not port or not status.get("gateway_listening") or status.get("gateway_port") != port:
        raise Error("gateway_unavailable", status.get("gateway_error") or "ADB 网关未就绪")
    target = next((d for d in status["devices"] if d["device"] == device), {})
    if not target.get("running") or target.get("serial") != row["serial"]:
        raise Error("target_changed", "管家未确认该实例的 ADB 地址")
    if write:
        if status.get("global_paused"):
            raise Error("paused", "管家已暂停，未提交写入")
        if target["state"] in ("human_hold", "human_paused"):
            raise Error(target["state"], "用户正在操作或持续接管，未提交写入")
        # A held device may be ours. Only the gateway decides, on the actual service.
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=max(0.1, min(3, deadline - time.monotonic()))) as sock:
            if not status.get("gateway_pid") or devices._listener_pid("127.0.0.1", port) != status["gateway_pid"]:
                raise Error("gateway_unavailable", "ADB 监听进程与管家不一致")
            return _exchange(sock, row["serial"], command, apk, deadline)
    except (OSError, ValueError) as exc:
        state = "timeout" if isinstance(exc, TimeoutError) else "adb_error"
        raise Error("outcome_unknown" if write else state,
                    ("ADB 等待超时" if state == "timeout" else f"ADB 通信失败：{exc}") +
                    ("，请先核对结果再重试" if write else "")) from exc


def _exchange(sock, serial, command, apk, deadline):
    def limit():
        left = deadline - time.monotonic()
        if left <= 0:
            raise TimeoutError()
        sock.settimeout(left)

    def exact(n):
        data = bytearray()
        while len(data) < n:
            limit()
            chunk = sock.recv(n - len(data))
            if not chunk:
                raise OSError("连接提前关闭")
            data.extend(chunk)
        return bytes(data)

    for service in ("host:transport:" + serial, "shell,v2,raw:" + command):
        payload = service.encode()
        if len(payload) > 65535:
            raise Error("invalid_argument", "命令过长")
        limit()
        sock.sendall(b"%04x" % len(payload) + payload)
        status = exact(4)
        if status == b"FAIL":
            raise Error("adb_rejected", exact(int(exact(4), 16)).decode("utf-8", "replace")[:1000])
        if status != b"OKAY":
            raise OSError("无效 ADB 响应")

    if apk:
        while chunk := apk.read(32768):
            limit()
            sock.sendall(struct.pack("<BI", 0, len(chunk)) + chunk)
        sock.sendall(struct.pack("<BI", 4, 0))  # CLOSE_STDIN
    out, err = bytearray(), bytearray()
    while True:
        channel, length = struct.unpack("<BI", exact(5))
        if length + len(out) + len(err) > 4 * 1024 * 1024:
            raise OSError("ADB 输出超过 4 MiB")
        data = exact(length)
        if channel == 3 and length == 1:
            if data[0] or (err and command.startswith("cmd clipboard ")):
                raise Error("command_failed", (err or out)[-500:].decode("utf-8", "replace")
                            or f"Android 退出码 {data[0]}")
            return out.decode("utf-8", "replace")
        if channel not in (1, 2):
            raise OSError("无效 shell 帧")
        (out if channel == 1 else err).extend(data)
