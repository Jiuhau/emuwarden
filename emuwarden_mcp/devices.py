"""Local LDPlayer and MuMu backends for the EmuWarden lease owner."""

import base64
from concurrent.futures import ThreadPoolExecutor
import ctypes
import io
import json
import os
from pathlib import Path
import re
import socket
import struct
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET

from PIL import Image

if __package__:
    from .window_backend import DeviceError, Surface, handle, source_point, view_size, window_pid
    from .emuwarden_paths import current as paths, may_write
    from .lease_pipe import PipeError, call as pipe_call
else:
    from window_backend import DeviceError, Surface, handle, source_point, view_size, window_pid
    from emuwarden_paths import current as paths, may_write
    from lease_pipe import PipeError, call as pipe_call


LD, MUMU = paths().emulator_dirs()
ADB = LD / "adb.exe"
if not ADB.is_file():  # 只装了 MuMu
    ADB = MUMU / "nx_main" / "adb.exe"
AAPT = LD / "aapt.exe"
LDCLI = LD / "ldconsole.exe"
MUCLI = MUMU / "nx_main" / "mumu-cli.exe"
OCR_SHELL = "powershell.exe"  # 只跑自带的 ocr.ps1，不碰模拟器
OCR_SCRIPT = Path(__file__).resolve().with_name("ocr.ps1")
PACKAGE = re.compile(r"[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+\Z")
KEY = {"back": "4", "home": "3", "enter": "66"}
MIN_FREE_MB = 5000  # ensure_open 开机前要求的可用内存
LIST_SECONDS = 8  # 列全部设备时最多等多久；中控台那边 13 秒就不等了
MUMU_LIST_SECONDS = 5  # 其中 MuMu 最多等多久，平时不到 1 秒


def _run(args, timeout=15, binary=False, mutating=False):
    argv = [str(a) for a in args]
    env = {**os.environ, "ADB_MDNS": "0"}
    if not paths().isolated and argv[0] == str(ADB):
        env = {k: v for k, v in env.items() if k.upper() not in ("ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_ADDRESS")}
        env["ANDROID_ADB_SERVER_PORT"] = str(paths().gateway_port)
    if paths().isolated:
        # 不写明端口的话 adb 会去连 5037，那是正式的管家；它自己起服务时也不许往上扫本机模拟器
        if argv[0] != OCR_SHELL:
            paths().may_run(argv[0])
        env = {k: v for k, v in env.items() if k.upper() not in ("ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_ADDRESS")}
        env |= {"ANDROID_ADB_SERVER_PORT": str(paths().gateway_port), "ADB_LOCAL_TRANSPORT_MAX_PORT": "5553"}
    try:
        result = subprocess.run(
            argv,
            capture_output=True,
            timeout=timeout,
            env=env,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
    except subprocess.TimeoutExpired as e:
        raise DeviceError("outcome_unknown" if mutating else "timeout", f"{Path(argv[0]).name} 等待超时") from e
    except OSError as e:
        raise DeviceError("backend_unavailable", f"{Path(argv[0]).name} 启动失败：{e}") from e
    if result.returncode:
        output = _decode(result.stderr or result.stdout)
        error = DeviceError(
            "outcome_unknown" if mutating else "backend_unavailable",
            f"{Path(argv[0]).name} 退出码 {result.returncode}：{output[-300:]}",
        )
        error.exit_code = result.returncode
        raise error
    return result.stdout if binary else _decode(result.stdout)


def _ld_list(timeout, *, fresh=False):
    """所有进程通过管家查同一份清单。管家没回应时也不能自行启动 ldconsole。"""
    try:
        reply = pipe_call({"op": "ld_inventory", "fresh": fresh}, timeout=timeout)
    except PipeError as exc:
        raise DeviceError("inventory_unavailable", f"雷电 list2 查询失败：{exc}") from exc
    text = reply.get("text")
    if not reply.get("ok") or not isinstance(text, str) or not text.strip():
        reason = reply.get("reason") or "管家未返回有效清单"
        if "查询失败" not in reason:
            reason = f"雷电 list2 查询失败：{reason}"
        raise DeviceError("inventory_unavailable", reason)
    return text


def _decode(raw):
    try:
        return raw.decode("utf-8-sig").strip()
    except UnicodeDecodeError:
        return raw.decode("gbk", "replace").strip()


def _mu(index, *args, timeout=15, mutating=False, version=None):
    engine = ["--version", "15"] if version == "15" else []
    output = _run([MUCLI, "control", "--vmindex", index, *engine, *args], timeout, mutating=mutating)
    if output.startswith("{"):
        data = json.loads(output)
        for row in [data, *[v for v in data.values() if isinstance(v, dict)]]:
            if row.get("errcode", row.get("error_code", 0)) != 0:
                raise DeviceError(
                    "outcome_unknown" if mutating else "backend_error",
                    f"MuMu：{str(row.get('errmsg', row.get('error_msg', row)))[:300]}",
                )
    return output


def _adb_states(port=5037, timeout=1.5):
    """直接问 ADB 服务有哪些设备，不拉起 adb.exe。连不上或回应异常返回空表。"""

    def exact(sock, size):
        data = b""
        while len(data) < size:
            chunk = sock.recv(size - len(data))
            if not chunk:
                raise OSError("ADB 服务提前断开")
            data += chunk
        return data

    try:
        with socket.create_connection(("127.0.0.1", port), timeout=timeout) as sock:
            sock.sendall(b"000chost:devices")
            if exact(sock, 4) != b"OKAY":
                return {}
            body = exact(sock, int(exact(sock, 4), 16)).decode("utf-8", "replace")
    except (OSError, ValueError):
        return {}
    return dict(line.split()[:2] for line in body.splitlines() if len(line.split()) >= 2)


def _parse_ui(raw):
    """uiautomator dump 的 XML → 带文字且可用的控件 (文字, 中心 x, 中心 y)。"""
    root = ET.fromstring(raw[raw.index(b"<?xml"):])
    items = []
    for node in root.iter("node"):
        a = node.attrib
        label = a.get("text") or a.get("content-desc") or ""
        bounds = list(map(int, re.findall(r"\d+", a.get("bounds", ""))))
        if label and len(bounds) == 4 and a.get("enabled") == "true":
            items.append((label, (bounds[0] + bounds[2]) // 2, (bounds[1] + bounds[3]) // 2))
    return items


def _ui_items(row):
    """原生控件文字；读不到返回空表，由调用方改走 OCR。"""
    # 按设备上的用户分文件：root 写过的那份，普通 shell 覆盖不了
    dump = "/data/local/tmp/emuwarden-ui-$(id -u).xml"
    stamp = f"stat -c %y {dump} 2>/dev/null"
    for attempt in (0, 1):
        try:
            # 不删旧文件：删文件算写入，会占住设备。改看文件时间变没变，没变就是这次没写成。
            # MuMu（Android 15）写完 dump 后进程会段错误退出：忽略返回码，直接读文件。
            times = _adb(row, "shell", f"{stamp}; echo =; uiautomator dump --compressed {dump} >/dev/null 2>&1; {stamp}; true",
                         timeout=20).partition("=")
            if times[0].strip() and times[0].strip() == times[2].strip():
                raise DeviceError("backend_unavailable", "这次没有写出界面文件")
            return _parse_ui(_adb(row, "shell", "cat", dump, binary=True, timeout=20))
        except DeviceError as exc:
            # 切页动画中 dump 拿不到 idle 状态、不写文件：等一下重试一次
            if attempt or exc.code != "backend_unavailable":
                return []
            time.sleep(1.5)
        except (ValueError, ET.ParseError):
            return []


def parse_ld(text):
    rows = []
    for line in text.splitlines():
        if not line.strip():
            continue
        # Instance titles can contain commas. The eight numeric fields are at the end.
        fields = line.rsplit(",", 8)
        if len(fields) != 9 or "," not in fields[0]:
            raise DeviceError("inventory_unavailable", "雷电 list2 查询失败，返回了无法核实的实例")
        idx, name = fields[0].split(",", 1)
        try:
            index = int(idx)
            top, render, state, pid, backend_pid, width, height, _ = map(int, fields[1:])
        except ValueError as e:
            raise DeviceError("inventory_unavailable", "雷电 list2 查询失败，实例字段不完整") from e
        rows.append(
            dict(
                device=f"ld:{index}",
                kind="ld",
                index=index,
                name=name,
                running=state != 0 or pid > 0 or backend_pid > 0,
                serial=f"127.0.0.2:{5555 + index * 2}",
                hwnd=top,
                render_hwnd=render,
                pid=max(pid, 0),
                backend_pid=max(backend_pid, 0),
                guest_size=(width, height),
            )
        )
    return rows


def parse_mumu(data, root=MUMU):
    if not isinstance(data, dict) or data.get("errcode", 0):
        raise DeviceError("inventory_unavailable", "MuMu 实例列表查询失败")
    entries = [data] if "index" in data else list(data.values())
    rows = []
    for row in entries:
        if not isinstance(row, dict) or not str(row.get("index", "")).isdigit() or row.get("error_code", 0):
            raise DeviceError("inventory_unavailable", "MuMu 返回了无法核实的实例")
        index = int(row["index"])
        version = str(row.get("android_version", ""))
        port = row.get("adb_port")
        reported_port = bool(port)
        if not port and re.fullmatch(r"\d+\.\d+", version):
            config = root / "vms" / f"MuMuPlayer-{version}-{index}" / "configs" / "vm_config.json"
            if config.is_file():
                native = json.loads(config.read_text(encoding="utf-8-sig"))
                port = native.get("vm", {}).get("nat", {}).get("port_forward", {}).get("adb", {}).get("host_port")
        ip = row.get("adb_host_ip") or row.get("adb_ip") or "127.0.0.1"
        if ip == "0.0.0.0":
            ip = "127.0.0.1"
        serial = (
            f"{ip}:{port}"
            if ip in ("127.0.0.1", "127.0.0.2") and str(port).isdigit() and 0 < int(port) < 65536
            else None
        )

        # MuMu serializes HWNDs as hex strings, sometimes without a 0x prefix.
        def mu_hwnd(value):
            return int(value, 16) if isinstance(value, str) and value.strip() else int(value or 0)

        top = mu_hwnd(row.get("main_wnd"))
        rows.append(
            dict(
                device=f"mumu:{index}",
                kind="mumu",
                index=index,
                name=str(row.get("name") or f"MuMu #{index}"),
                running=bool(row.get("is_process_started")),
                serial=serial,
                hwnd=top,
                render_hwnd=mu_hwnd(row.get("render_wnd")),
                pid=window_pid(top) if top else 0,
                backend_pid=0,
                reported_port=reported_port,
                android_version=version,
            )
        )
    return rows


def _exited(pid):
    """进程已经退出，但还没从系统里消失。正常只有一瞬间，MuMu 被别的程序强行结束时会一直卡在这一步。"""
    kernel = ctypes.WinDLL("kernel32")
    kernel.OpenProcess.restype = ctypes.c_void_p
    process = ctypes.c_void_p(kernel.OpenProcess(0x1000, False, pid))  # PROCESS_QUERY_LIMITED_INFORMATION
    if not process:
        return False
    try:
        code = ctypes.c_ulong()
        return bool(kernel.GetExitCodeProcess(process, ctypes.byref(code))) and code.value != 259  # STILL_ACTIVE
    finally:
        kernel.CloseHandle(process)


def _mumu_from_files(reason, root=None):
    """mumu-cli 不回话时，按 MuMu 自己的配置和谁在听它的 ADB 端口认出有哪几台、开没开。窗口认不出，留 0。"""
    root = root or MUMU
    rows = []
    for folder in (root / "vms").glob("MuMuPlayer-*"):
        match = re.fullmatch(r"MuMuPlayer-(\d+\.\d+)-(\d+)", folder.name)
        if not match:
            continue
        info = {"index": match[2], "android_version": match[1]}
        try:
            info["name"] = json.loads((folder / "configs/extra_config.json").read_text(encoding="utf-8-sig"))["playerName"]
        except (OSError, ValueError, KeyError, TypeError):
            pass
        try:
            row = parse_mumu(info, root)[0]
        except (OSError, ValueError, AttributeError):  # 端口读不出来，这台照样列
            row = parse_mumu({**info, "android_version": ""}, root)[0] | {"android_version": match[1]}
        host, _, port = (row["serial"] or "").partition(":")
        pid = _listener_pid(host, int(port)) if port else None
        stuck = bool(pid) and _exited(pid)
        if stuck:
            note = "MuMu 被别的程序强行结束过，没退干净，现在用不了。让 AI 经管家开机，会先清掉它再开"
        else:
            row |= {"running": bool(pid), "pid": pid or 0}
            note = f"MuMu 的命令行没有回应（{reason}），这台的状态是按本机文件和端口认的"
        rows.append(row | {"note": note, "stuck": stuck})
    return rows


def _mumu_list(timeout):
    try:
        return parse_mumu(json.loads(_run([MUCLI, "info", "--vmindex", "all"], timeout=timeout)))
    except DeviceError as exc:
        if exc.code == "timeout" and any(row["stuck"] for row in _mumu_from_files("")):
            raise DeviceError("timeout", "MuMu 已经死了但没退干净，读屏和操作都不会有结果；用 power restart 清掉重开") from exc
        raise


def _inventory(kind=None, timeout=15):
    """kind=None 列全部：两家一起问，MuMu 不回话只少它自己的细节（那几行带 note），不拖累雷电。"""
    ask_ld, ask_mumu = LDCLI.is_file(), MUCLI.is_file()
    if kind == "ld":
        return parse_ld(_ld_list(timeout))
    if kind == "mumu":
        return _mumu_list(timeout) if ask_mumu else []

    def mumu():
        try:
            return _mumu_list(min(timeout, MUMU_LIST_SECONDS))
        except (DeviceError, ValueError) as exc:
            return _mumu_from_files(str(exc)[:120])

    with ThreadPoolExecutor(1) as pool:
        waiting = pool.submit(mumu) if ask_mumu else None
        rows = parse_ld(_ld_list(timeout)) if ask_ld else []
        return rows + (waiting.result() if waiting else [])


def _resolve(device, timeout=15, *, fresh=False):
    if not isinstance(device, str) or not re.fullmatch(r"(ld|mumu):(?:0|[1-9][0-9]{0,4})", device):
        raise DeviceError("unknown_device", "需要本机登记的模拟器设备编号")
    if fresh and device.startswith("ld:"):
        rows = parse_ld(_ld_list(timeout, fresh=True))
    else:
        rows = _inventory(device.split(":")[0], timeout=timeout)
    hit = [r for r in rows if r["device"] == device]
    if len(hit) != 1:
        raise DeviceError("unknown_device", "模拟器实例不存在或无法唯一识别")
    if hit[0]["serial"] and any(r["serial"] == hit[0]["serial"] and r["device"] != device for r in rows):
        raise DeviceError("ambiguous_serial", "多个实例共用同一 ADB 地址")
    return hit[0]


def list_devices():
    rows = _inventory(timeout=LIST_SECONDS)
    connected = _adb_states(paths().gateway_port)
    return [
        {k: v for k, v in row.items() if k not in ("backend_pid", "reported_port", "guest_size", "android_version", "stuck")}
        | {"adb_state": "offline" if row.get("stuck") else connected.get(row["serial"], "offline")}
        for row in rows
    ]


def _assert_bound(row, target):
    if not row["running"]:
        raise DeviceError("device_offline", "模拟器未运行")
    if target:
        top, pid = handle(target.get("hwnd")), handle(target.get("pid"))
        if top and top != row["hwnd"] or pid and pid != row["pid"]:
            raise DeviceError("target_changed", "设备窗口与本次授权不匹配")


def _listener_pid(host, port):
    # Windows has separate listeners for 127.0.0.1:5555 and 0.0.0.0:5555
    # on this machine. An exact bind takes precedence over the wildcard.
    size = ctypes.c_ulong()
    table = ctypes.windll.iphlpapi.GetExtendedTcpTable
    table(None, ctypes.byref(size), False, socket.AF_INET, 3, 0)  # TCP_TABLE_OWNER_PID_LISTENER
    for _ in range(3):
        if size.value < 4 or size.value > 8 * 1024 * 1024:
            return None
        buf = ctypes.create_string_buffer(size.value)
        err = table(buf, ctypes.byref(size), False, socket.AF_INET, 3, 0)
        if err == 122:
            continue
        if err:
            return None
        count = struct.unpack_from("<I", buf, 0)[0]
        if 4 + count * 24 > len(buf):
            return None
        exact = set()
        wildcard = set()
        want = int.from_bytes(socket.inet_aton(host), "little")
        for i in range(count):
            _, addr, p, _, _, pid = struct.unpack_from("<6I", buf, 4 + i * 24)
            if socket.ntohs(p & 0xFFFF) == port:
                if addr == want:
                    exact.add(pid)
                elif addr == 0:
                    wildcard.add(pid)
        found = exact or wildcard
        return next(iter(found)) if len(found) == 1 else None
    return None


def _check_adb_endpoint(row):
    if not row["serial"]:
        raise DeviceError("adb_unavailable", "该实例没有已核实的本机 ADB 地址")
    host, port = row["serial"].split(":")
    owner = _listener_pid(host, int(port))
    if row["kind"] == "ld":
        if not owner or owner != row["backend_pid"]:
            raise DeviceError("adb_unavailable", "ADB 端口归属与该雷电实例不一致")
    elif not owner or not row.get("reported_port"):
        # Offline config ports are useful for inventory, but a live action
        # must use the port actually reported by the running MuMu instance.
        raise DeviceError("adb_unavailable", "MuMu 未确认本实例正在监听的 ADB 地址")


def _adb(row, *args, **kw):
    _check_adb_endpoint(row)
    return _run([ADB, "-s", row["serial"], *args], **kw)


def _adb_attached(row, timeout=3):
    if not row["serial"] or not row["running"]:
        return False
    try:
        return _adb(row, "get-state", timeout=timeout) == "device"
    except DeviceError:
        return False


def _connect_device(row, timeout=3):
    if _adb_attached(row, timeout=timeout):
        return True
    if not row["running"] or not row["serial"]:
        return False
    try:
        _check_adb_endpoint(row)
        _run([ADB, "connect", row["serial"]], timeout=timeout)
    except DeviceError:
        return False
    return _adb_attached(row, timeout=timeout)


def _free_mb():
    class MemoryStatus(ctypes.Structure):
        _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong)] + [
            (name, ctypes.c_ulonglong)
            for name in ("total_phys", "avail_phys", "total_page", "avail_page", "total_virt", "avail_virt", "extended")
        ]

    status = MemoryStatus()
    status.length = ctypes.sizeof(status)
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status))
    return status.avail_phys // (1024 * 1024)


def _power_on(device, timeout):
    """经管家的 power 开机（管家记为自己发起）。返回这次是否由本调用开的机。"""
    if _free_mb() < MIN_FREE_MB:
        raise DeviceError("insufficient_memory", "可用内存不足，暂缓开机")
    try:
        reply = pipe_call({"op": "power", "device": device, "action": "start"}, timeout=min(95, timeout))
    except PipeError as exc:
        # 开机慢时调用方的时限可能先到，管家那边仍在开：看到实例起来了就继续等就绪
        if _resolve(device, fresh=True)["running"]:
            return True
        raise DeviceError("outcome_unknown", f"开机请求没有得到管家答复：{exc}") from exc
    state = reply.get("state")
    if not reply.get("ok") and state != "starting":
        raise DeviceError("outcome_unknown", f"管家开机失败（{state}）：{reply.get('reason')}")
    return state != "already_running"


def ensure_open(device, timeout=90, authorize=None):
    """对外接口：没开机就经管家开机，等到安卓就绪（或窗口出画面）。可在 device_job 租约内调用。"""
    if not isinstance(timeout, (int, float)) or not 1 <= timeout <= 180:
        raise DeviceError("invalid_argument", "开机等待时间应为 1–180 秒")
    started_at = time.monotonic()
    row = _resolve(device, fresh=True)
    started = not row["running"]
    if started:
        if authorize:
            authorize()
        started = _power_on(device, timeout)
    while time.monotonic() - started_at < timeout:
        if authorize:
            authorize(started=started)
        row = _resolve(device, fresh=True)
        if row["running"] and row["serial"]:
            if _connect_device(row):
                try:
                    if _adb(row, "shell", "getprop", "sys.boot_completed", timeout=4) == "1":
                        return {"device": device, "state": "ready", "started": started, "adb_ready": True}
                except DeviceError:
                    pass
        if row["running"] and time.monotonic() - started_at > min(8, timeout / 2):
            try:
                Surface(row, None).capture()
                return {"device": device, "state": "window_ready", "started": started, "adb_ready": False}
            except DeviceError:
                pass
        time.sleep(0.5)
    raise DeviceError("open_unconfirmed", "已尝试启动，等待期间未核实安卓就绪或可用的窗口画面")


def _await_install_adb(row, target, authorize, timeout=25):
    """Wait on this bound instance only; never repeat a submitted install."""
    deadline = time.monotonic() + timeout
    while (remaining := deadline - time.monotonic()) > 0:
        if authorize:
            authorize()
        try:
            current = _resolve(row["device"], timeout=min(3, remaining))
        except DeviceError as exc:
            if exc.code != "timeout":
                raise
        else:
            _assert_bound(current, target)
            if any(current.get(k) != row.get(k) for k in ("pid", "hwnd", "backend_pid", "android_version")) or (
                row["serial"] and current["serial"] != row["serial"]
            ):
                raise DeviceError("target_changed", "安装前模拟器通信地址或窗口已变化")
            if (remaining := deadline - time.monotonic()) > 0 and _connect_device(
                current, timeout=min(3, remaining / 3)
            ):
                if (remaining := deadline - time.monotonic()) <= 0:
                    break
                if authorize:
                    authorize()
                try:
                    # ADB's device state can appear before Android starts its
                    # package service. Check the known system package before
                    # sending the one and only install request.
                    out = _adb(current, "shell", "pm", "path", "android", timeout=min(3, remaining))
                except DeviceError:
                    pass
                else:
                    if re.search(r"^package:/[^\r\n]+\.apk\s*$", out, re.M):
                        return current
        time.sleep(max(0, min(0.5, deadline - time.monotonic())))
    raise DeviceError("adb_unavailable", "未等到该实例的 ADB 和安卓安装服务就绪，未提交安装")


def install(device, apk, target=None, authorize=None):
    row = _resolve(device)
    _assert_bound(row, target)
    source = Path(apk)
    if not source.is_absolute() or not source.is_file() or source.suffix.lower() != ".apk":
        raise DeviceError("invalid_apk", "需要一个存在的 APK 绝对路径")
    out = _run([AAPT, "dump", "badging", str(source)], timeout=30)
    badge = re.search(r"^package: name='([^']+)' versionCode='(\d+)' versionName='([^']*)'", out, re.M)
    if not badge or not PACKAGE.fullmatch(badge[1]):
        raise DeviceError("invalid_apk", "安装前未能核实 APK 的包名和版本")
    package, code, version = badge.groups()
    current = _await_install_adb(row, target, authorize)
    if authorize:
        authorize()
    result = _adb(current, "install", "-r", str(source), timeout=240, mutating=True)
    if not re.search(r"^Success\s*$", result, re.M):
        raise DeviceError("install_unconfirmed", "ADB 没有确认完成覆盖安装")
    if authorize:
        authorize()
    result = _adb(current, "shell", "dumpsys", "package", package, timeout=20)
    installed_code = re.search(r"^\s*versionCode=(\d+)\b", result, re.M)
    installed_name = re.search(r"^\s*versionName=(.*?)\s*$", result, re.M)
    if not installed_code or not installed_name or installed_code[1] != code or installed_name[1] != version:
        raise DeviceError("install_unconfirmed", "设备回读的版本与 APK 不一致")
    return {
        "device": device,
        "state": "installed",
        "package": package,
        "version_code": code,
        "version_name": version,
    }


def read_screen(device, mode="text", filter=None, crop=None, *, ocr_only=False):
    """Parallel screen read supporting text, image, both, and lossless local crop [x, y, w, h]."""
    row = _resolve(device)
    _assert_bound(row, None)
    selected = _backend(row, "auto")
    try:
        image, frame_id = _capture(row, selected, None)
    except DeviceError:
        if selected != "adb":
            raise
        selected = "window"
        image, frame_id = _capture(row, selected, None)

    if crop is not None:
        cx, cy, cw, ch = crop
        if cx >= image.width or cy >= image.height:
            raise DeviceError("invalid_argument", f"crop 起点 ({cx},{cy}) 超出屏幕尺寸 {image.width}x{image.height}")
        x2 = min(image.width, cx + cw)
        y2 = min(image.height, cy + ch)
        image = image.crop((cx, cy, x2, y2))

    width, height = (image.width, image.height) if crop is not None else view_size(*image.size)
    result = {
        "device": device,
        "backend": selected,
        "frame_id": frame_id,
        "width": width,
        "height": height,
        "source_width": image.width,
        "source_height": image.height,
        "cropped": crop is not None,
    }

    if mode in ("text", "both"):
        items = []
        if selected == "adb" and crop is None and not ocr_only:
            items = _ui_items(row)
        if filter:
            items = [it for it in items if filter.casefold() in it[0].casefold()]
        observation = "ui"
        if not items:
            items = _ocr(image)
            observation = "ocr"
            if filter:
                items = [it for it in items if filter.casefold() in it[0].casefold()]
        ox, oy = (crop[0], crop[1]) if crop is not None else (0, 0)
        result.update(
            source=observation,
            elements=[
                {"text": label[:1000], "x": int(x * width / image.width) + ox, "y": int(y * height / image.height) + oy}
                for label, x, y in items[:300]
                if 0 <= x < image.width and 0 <= y < image.height
            ],
            truncated=len(items) > 300,
        )

    if mode in ("image", "both"):
        thumb = image.copy()
        if crop is None:
            thumb.thumbnail((width, height), Image.Resampling.LANCZOS)
        stream = io.BytesIO()
        thumb.save(stream, format="JPEG", quality=82 if crop is not None else 78)
        result.update(
            image_base64=base64.b64encode(stream.getvalue()).decode(),
            mime_type="image/jpeg",
        )
    return result


def _ocr(image):
    # Unique temporary file per request, including simultaneous requests on
    # different instances. The native OCR's boxes refer to source pixels.
    cache = may_write(paths().cache_dir / "emu-shots")
    cache.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=cache, prefix="eg-ocr-") as directory:
        image_file = Path(directory) / "frame.png"
        image.save(image_file)
        data = json.loads(
            _run(
                [
                    OCR_SHELL,
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-File",
                    OCR_SCRIPT,
                    "-ImagePath",
                    image_file,
                ],
                timeout=40,
            )
        )
    items = []
    for line in data.get("lines", []):
        words = line.get("words") or []
        if not words:
            continue
        x = min(w["x"] for w in words)
        y = min(w["y"] for w in words)
        x1 = max(w["x"] + w["width"] for w in words)
        y1 = max(w["y"] + w["height"] for w in words)
        label = re.sub(r"(?<=[^\x00-\x7f]) | (?=[^\x00-\x7f])", "", line["text"]).strip()
        if label:
            items.append((label, (x + x1) / 2, (y + y1) / 2))
    return items


def _adb_image(row):
    raw = _adb(row, "exec-out", "screencap", "-p", timeout=12, binary=True)
    try:
        return Image.open(io.BytesIO(raw)).convert("RGB")
    except OSError as e:
        raise DeviceError("adb_capture_unavailable", "ADB 返回了无效截图") from e


def _capture(row, backend, target):
    if backend == "window":
        surface = Surface(row, target)
        return surface.capture(), surface.frame_id
    image = _adb_image(row)
    return image, f"adb:{row['device']}:{row['pid']}:{row['serial']}:{image.width}x{image.height}"


def _backend(row, wanted):
    if wanted not in ("auto", "window", "adb"):
        raise DeviceError("invalid_argument", "backend 需为 auto、adb 或 window")
    if wanted != "window":
        connected = _connect_device(row)
        if wanted == "auto":
            return "adb" if connected else "window"
        if not connected:
            raise DeviceError("adb_unavailable", "此模拟器的 ADB 连接不可用")
    return wanted


def read_file(device, path, target, authorize):
    """Read a bounded prefix. No free-form command, shell operators or local destination."""
    if not isinstance(path, str) or not re.fullmatch(r"/[\w./@+ =,-]{1,1023}", path) or ".." in path.split("/"):
        raise DeviceError("invalid_argument", "请指定设备上的普通文件绝对路径")
    row = _resolve(device)
    _assert_bound(row, target)
    _backend(row, "adb")
    authorize()
    # adb shell joins arguments as a command. The allowlist excludes single quotes.
    limit = 65536
    raw = _adb(row, "shell", "head", "-c", str(limit+1), "'"+path+"'", binary=True, timeout=12)
    authorize()
    return {"path": path, "truncated": len(raw)>limit, "bytes": min(len(raw), limit),
            "base64": base64.b64encode(raw[:limit]).decode("ascii")}


def _read(device, backend, mode, query, target):
    row = _resolve(device)
    _assert_bound(row, target)
    selected = _backend(row, backend)
    try:
        image, frame_id = _capture(row, selected, target)
    except DeviceError:
        # A read can safely fall back; a submitted click never takes this path.
        if selected != "adb" or backend != "auto":
            raise
        selected = "window"
        image, frame_id = _capture(row, selected, target)
    width, height = view_size(*image.size)
    result = {
        "device": device,
        "backend": selected,
        "frame_id": frame_id,
        "width": width,
        "height": height,
        "source_width": image.width,
        "source_height": image.height,
    }
    if mode == "image":
        image.thumbnail((width, height), Image.Resampling.LANCZOS)
        stream = io.BytesIO()
        image.save(stream, format="JPEG", quality=78)
        return result | {
            "image_base64": base64.b64encode(stream.getvalue()).decode(),
            "mime_type": "image/jpeg",
        }
    if mode not in ("text", "ocr"):
        raise DeviceError("invalid_argument", "mode 需为 text、ocr 或 image")
    items = []
    if selected == "adb" and mode == "text":
        items = _ui_items(row)
    if query:
        items = [it for it in items if query.casefold() in it[0].casefold()]
    observation = "ui"
    if not items:
        items = _ocr(image)
        observation = "ocr"
        if query:
            items = [it for it in items if query.casefold() in it[0].casefold()]
    result.update(
        source=observation,
        elements=[
            {"text": label[:1000], "x": int(x * width / image.width), "y": int(y * height / image.height)}
            for label, x, y in items[:300]
            if 0 <= x < image.width and 0 <= y < image.height
        ],
        truncated=len(items) > 300,
    )
    return result


def read(device, backend="auto", mode="text", filter=None, target=None, authorize=None):
    if authorize:
        authorize()
    result = _read(device, backend, mode, filter, target)
    if authorize:
        authorize()
    return result


def _match(items, text):
    exact = [v for v in items if v["text"].casefold() == text.casefold()]
    matches = exact or [v for v in items if text.casefold() in v["text"].casefold()]
    if len(matches) > 1:
        raise DeviceError("ambiguous_text", "多处匹配该文字，请先读屏并指定坐标")
    return matches[0] if matches else None


def _submit_window(row, surf, action, text, p1, p2, duration_ms, key, package):
    mumu = row["kind"] == "mumu"
    if mumu and action in ("tap", "swipe"):
        if row.get("android_version") not in ("15", "15.0"):
            raise DeviceError("window_unavailable", "不能确认 MuMu Android 15 输入目标")
        points = p1 if action == "tap" else (*p1, *p2, duration_ms)
        # MuMu accepts a command string, so expose only these two typed
        # gestures and integers already mapped into the bound guest frame.
        if any(type(part) is not int or part < 0 for part in points):
            raise DeviceError("invalid_coordinates", "MuMu 手势参数无效")
        cmd = " ".join(("input", action, *map(str, points)))
        surf.check_input()
        _mu(row["index"], "tool", "cmd", "--cmd", cmd, version="15", timeout=8, mutating=True)
    elif action == "tap":
        surf.touch(p1)
    elif action == "swipe":
        surf.touch(p1, p2, duration_ms)
    elif action == "type":
        surf.type(text)
    elif action == "key":
        if mumu and key in ("home", "back"):
            surf.check_input()
            _mu(row["index"], "tool", "func", "--name", "go_" + key, version="15", mutating=True)
        else:
            surf.key(key)
    elif action == "launch":
        surf.check_input()
        if mumu:
            _mu(row["index"], "app", "launch", "--package", package, version="15", mutating=True)
        else:
            _run([LDCLI, "runapp", "--index", row["index"], "--packagename", package], mutating=True)


def _submit_adb(row, action, text, p1, p2, duration_ms, key, package):
    import shlex

    if action == "tap":
        args = ["input", "tap", *p1]
    elif action == "swipe":
        args = ["input", "swipe", *p1, *p2, duration_ms]
    elif action == "type":
        if not text.isascii() or "%s" in text:
            raise DeviceError("unsupported_text", "此文本不能由 adb input text 原样输入，可显式选择窗口输入")
        # adb shell joins argv before sending it to Android's shell.
        args = ["input", "text", shlex.quote(text.replace(" ", "%s"))]
    elif action == "key":
        args = ["input", "keyevent", KEY[key]]
    else:
        args = ["monkey", "-p", package, "-c", "android.intent.category.LAUNCHER", "1"]
    out = _adb(row, "shell", *args, timeout=25, mutating=True)
    if action == "launch" and ("monkey aborted" in out.lower() or "no activities" in out.lower()):
        raise DeviceError("launch_failed", "没有可启动的 Activity")


def act(
    device,
    action,
    backend="auto",
    text=None,
    x=None,
    y=None,
    x2=None,
    y2=None,
    key=None,
    package=None,
    duration_ms=350,
    expect=None,
    timeout=8,
    frame_id=None,
    target=None,
    authorize=None,
):
    if action not in ("tap", "swipe", "type", "key", "launch"):
        raise DeviceError("invalid_argument", "不支持的模拟器操作")
    if (
        type(duration_ms) is not int
        or not 50 <= duration_ms <= 5000
        or type(timeout) not in (int, float)
        or not 0 <= timeout <= 60
        or (expect is not None and (not isinstance(expect, str) or not 0 < len(expect) <= 512))
    ):
        raise DeviceError("invalid_argument", "时间或确认文字参数无效")
    if action == "type" or (action == "tap" and text is not None):
        if not isinstance(text, str) or not 0 < len(text) <= 1024 or any(ord(c) < 32 or ord(c) == 127 for c in text):
            raise DeviceError("invalid_argument", "文本为空、过长或含控制字符")
    if action == "key" and key not in KEY:
        raise DeviceError("invalid_argument", "仅接受 back、home、enter")
    if action == "launch" and (not isinstance(package, str) or not PACKAGE.fullmatch(package)):
        raise DeviceError("invalid_argument", "应用包名无效")
    if action == "tap" and text is not None and (x is not None or y is not None):
        raise DeviceError("invalid_argument", "点击请选择文字或坐标")
    if authorize:
        authorize()
    row = _resolve(device)
    _assert_bound(row, target)
    selected = _backend(row, backend)
    if backend == "auto" and action == "type" and (not text.isascii() or "%s" in text):
        selected = "window"
    # Establish a readable frame before committing any input. Fall back only
    # when preflight fails and we have not submitted anything to the target.
    try:
        image, bound_frame = _capture(row, selected, target)
    except DeviceError:
        if backend != "auto" or selected != "adb":
            raise
        selected = "window"
        image, bound_frame = _capture(row, selected, target)
    if frame_id and frame_id != bound_frame:
        raise DeviceError("frame_changed", "请基于本次读回的尺寸和输入通道重新定位")
    if action == "tap" and text:
        before = _read(device, selected, "text", text, target)
        if before["frame_id"] != bound_frame:
            raise DeviceError("frame_changed", "查找点击目标时画面尺寸已变化")
        hit = _match(before["elements"], text)
        if not hit:
            raise DeviceError("text_not_found", "当前画面未找到指定文字")
        x, y = hit["x"], hit["y"]
    p1 = source_point(x, y, image.size) if action in ("tap", "swipe") else None
    p2 = source_point(x2, y2, image.size) if action == "swipe" else None
    preexisting = False
    if expect:
        preexisting = bool(_read(device, selected, "text", expect, target)["elements"])
    current = _resolve(device)
    _assert_bound(current, target)
    if any(
        current.get(k) != row.get(k) for k in ("serial", "pid", "hwnd", "render_hwnd", "guest_size", "android_version")
    ):
        raise DeviceError("target_changed", "提交前发现设备窗口发生变化")
    if selected == "window":
        surf = Surface(current, target, authorize)
        surf.check_input()
        surf.capture()
        if surf.frame_id != bound_frame:
            raise DeviceError("frame_changed", "窗口尺寸已变化")
        _submit_window(current, surf, action, text, p1, p2, duration_ms, key, package)
    else:
        _, now_frame = _capture(current, "adb", target)
        if now_frame != bound_frame:
            raise DeviceError("frame_changed", "安卓画面尺寸已变化")
        if authorize:
            authorize()
        _submit_adb(current, action, text, p1, p2, duration_ms, key, package)
    result = {"device": device, "backend": selected, "action": action, "state": "submitted"}
    if not expect:
        return result
    if preexisting:
        return result | {"verified": False, "reason": "expected_text_already_present"}
    deadline = time.monotonic() + timeout
    while True:
        if authorize:
            authorize()
        try:
            post = _read(device, selected, "text", expect, target)
            if post["elements"]:
                return result | {"state": "verified", "verified": True, "matched": expect}
        except (DeviceError, ValueError, OSError, subprocess.SubprocessError) as exc:
            return result | {"state": "outcome_unknown", "verified": False, "reason": str(exc)}
        if time.monotonic() >= deadline:
            return result | {
                "state": "outcome_unknown",
                "verified": False,
                "reason": "expected_text_not_found",
            }
        time.sleep(0.35)
