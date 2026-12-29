"""中控台「模拟器」页要的数据：把管家状态、设备清单和后台任务整理成页面字段。

常驻的 EmuWarden 起它：管家自己的 status 结果从标准输入给，设备清单用自带的 devices，排队和在跑的后台任务
向调度程序的本机接口问（没装就当没有）。整理规则从中控台的 panel_emulators.py 搬来，字段保持一致。
全程只读，不领用、不释放、不开关机。
"""
from datetime import datetime
from concurrent.futures import ThreadPoolExecutor
import http.client
import json
import re
import sys
import time

from control import Control

TASK_LIMIT = 200
EVENT_LIMIT = 10
TASK_RUNNING = ("running", "permission", "taken-over", "unverified")
SCHEDULER_TIMEOUT = 5
DEVICE_RE = re.compile(r"^(ld|mumu)[:\-_]?(\d+)$", re.IGNORECASE)
FRAC_RE = re.compile(r"(\.\d{6})\d+(?=(?:[+-]\d{2}:\d{2}|Z)?$)")
OWNER_WINDOW_RE = re.compile(r"^「([^」]+)」")
# 管家认不出发起方时给的名字（网关兜底、按进程归类兜底），后面可能跟「（项目目录）」。
UNKNOWN_HOLDERS = ("未知调用方", "来源不明", "?")


class SchedulerError(RuntimeError):
    """后台任务读不到。消息直接给人看。"""


def field(value, limit=64):
    return " ".join(value.split())[:limit] if isinstance(value, str) else ""


def normalize_device_id(value):
    """'ld3'、'mumu-0' 这类写法归到 'ld:3'、'mumu:0'。"""
    if not isinstance(value, str):
        return None
    match = DEVICE_RE.fullmatch(value.strip())
    if not match:
        return None
    return f"{match.group(1).lower()}:{int(match.group(2))}"


def parse_timestamp_ms(value):
    """ISO-8601（含 .NET 的 7 位小数秒）或毫秒数 → 毫秒整数。"""
    if type(value) in (int, float) and value > 0:
        return int(value)
    if not isinstance(value, str) or not value.strip():
        return None
    text = value.strip()
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    text = FRAC_RE.sub(r"\1", text)
    try:
        return int(datetime.fromisoformat(text).timestamp() * 1000)
    except ValueError:
        return None


def split_owner(owner, window, explicit_label=""):
    """从占用者文字（'「窗口」任务'）里把任务说明拆出来。"""
    label = field(explicit_label, 160)
    if label:
        return label
    owner_text = field(owner, 200)
    win_text = field(window, 120)
    if not owner_text:
        return ""
    prefix = f"「{win_text}」"
    if win_text and owner_text.startswith(prefix):
        rest = owner_text[len(prefix):].strip()
        if rest:
            return rest
    return owner_text


class Scheduler:
    """调度程序的本机接口。只问一个 list。"""

    def __init__(self, data_dir, port, timeout=SCHEDULER_TIMEOUT):
        self.data_dir, self.port, self.timeout = data_dir, port, timeout

    def tasks(self):
        try:
            token = (self.data_dir / "api-token").read_text(encoding="utf-8").strip()
        except (OSError, UnicodeError):
            token = ""
        if not token:
            raise SchedulerError("无法读取调度程序口令")
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=self.timeout)
        sent = False
        try:
            connection.connect()
            sent = True
            connection.request("POST", "/v1/list", json.dumps({"limit": TASK_LIMIT}).encode("utf-8"),
                               {"Authorization": "Bearer " + token, "Content-Type": "application/json"})
            response = connection.getresponse()
            status, value = response.status, json.loads(response.read())
        except TimeoutError:
            raise SchedulerError("调度程序响应超时，请查看最新状态后再决定是否重试" if sent else "无法连接调度程序") from None
        except (OSError, http.client.HTTPException):
            raise SchedulerError("与调度程序连接中断，请查看最新状态后再决定是否重试" if sent else "无法连接调度程序") from None
        except ValueError:
            raise SchedulerError("调度程序返回格式无效") from None
        finally:
            connection.close()
        if status == 401:
            raise SchedulerError("调度程序口令不匹配，请重启调度程序")
        if isinstance(value, dict) and value.get("ok") is True:
            return value.get("result")
        error = value.get("error") if isinstance(value, dict) and isinstance(value.get("error"), dict) else {}
        raise SchedulerError(field(error.get("message"), 600) or "调度程序执行失败，未返回原因")


def scheduler_from(paths):
    """没装调度程序（数据目录里没有它的口令文件）返回 None：页面不提它，也不报错。"""
    data_dir = paths.scheduler_database.parent
    return Scheduler(data_dir, paths.scheduler_port) if (data_dir / "api-token").is_file() else None


def _task_entry(task):
    status = task.get("status") if isinstance(task.get("status"), dict) else {}
    return {
        "id": field(task.get("id"), 80),
        "name": field(task.get("name"), 120) or "未命名任务",
        "parentName": field(task.get("parentName"), 120),
        "client": field(task.get("client"), 40),
        "account": field(task.get("account"), 60),
        "model": field(task.get("model"), 80),
        "statusCode": field(status.get("code"), 32),
        "statusLabel": field(status.get("label"), 40),
        "since": parse_timestamp_ms(status.get("since")),
        "waitingFor": field(status.get("waitingFor"), 120),
    }


def _scheduler_devices(scheduler):
    if scheduler is None:
        return False, "", {}, {}
    try:
        items = scheduler.tasks()
    except SchedulerError as err:
        return False, str(err), {}, {}
    except Exception as err:
        return False, field(str(err), 200), {}, {}
    running, queued = {}, {}
    for task in items if isinstance(items, list) else []:
        if not isinstance(task, dict):
            continue
        code = (task.get("status") or {}).get("code")
        if code != "queued" and code not in TASK_RUNNING:
            continue
        target = queued if code == "queued" else running
        entry = _task_entry(task)
        seen = set()
        for raw_dev in task.get("devices") or []:
            key = normalize_device_id(raw_dev)
            if key and key not in seen:
                seen.add(key)
                target.setdefault(key, []).append(entry)
    return True, "", running, queued


def _holder_name(owner):
    """页面「被谁占着」能写的名字；认不出来返回空串。"""
    return "" if re.sub(r"（[^（）]*）$", "", owner) in UNKNOWN_HOLDERS else owner


def _from_v2(own, tray_ok, global_paused=False):
    """管家 v2 的单台状态（没有 'ok' 键）转成页面用的形状。

    状态：available / held / human_hold / human_paused / closing。空字典表示管家没有这台的记录，即没人占。
    """
    state = own.get("state") or "available"
    owner = field(own.get("owner"), 200)
    match = OWNER_WINDOW_RE.match(owner)
    readers = own.get("readers_count")
    if type(readers) is not int:
        readers = len(own["readers"]) if isinstance(own.get("readers"), list) else 0
    out = {
        "ok": bool(tray_ok),
        "state": "available",
        "owner": owner,
        "window": field(own.get("window"), 120) or (match.group(1) if match else ""),
        "holder_name": _holder_name(owner),
        "label": own.get("label"),
        "acquired_at": own.get("acquired_at"),
        "last_action": own.get("owner_action"),
        "last_action_at": own.get("last_action_at"),
        "global_paused": bool(global_paused or own.get("global_paused")),
        "readers": readers,
        "auto_close_in": own.get("auto_close_in"),
    }
    if not tray_ok:
        out["state"] = "ownership_unknown"
    elif state == "held":
        out["state"] = "held"
    elif state == "human_hold":
        out.update(paused=True, reason="已开启持续接管，AI 暂停操作")
    elif state == "human_paused":
        out.update(paused=True, retry_after=own.get("human_pause_seconds"))
    elif state == "closing":
        out.update(state="busy", reason="正在关机")
    if own.get("update_preempting"):
        out["note"] = "游戏更新优先接管中，原占用方须暂停写入并释放占用"
    return out


def _normalize_device(raw, running_tasks, queued_tasks, tray_ok=True, all_paused=False):
    device = field(raw.get("device"), 32)
    kind = field(raw.get("kind"), 16).lower()
    if kind not in ("ld", "mumu") and ":" in device:
        kind = device.split(":", 1)[0].lower()
    kind_label = "雷电" if kind == "ld" else "MuMu" if kind == "mumu" else (kind or "模拟器")
    own = raw.get("ownership") if isinstance(raw.get("ownership"), dict) else {}
    if "ok" not in own:
        own = _from_v2(own, tray_ok, all_paused)
    own_ok = own.get("ok") is True
    own_state = field(own.get("state"), 32) or ("available" if own_ok else "ownership_unknown")
    reason = field(own.get("reason"), 300)
    window = field(own.get("window"), 120)
    owner = field(own.get("owner"), 200)
    task_label = split_owner(owner, window, own.get("label") or "")
    paused = bool(own.get("paused"))
    retry_after = own.get("retry_after")
    retry_after = int(retry_after) if type(retry_after) in (int, float) and retry_after > 0 else 0
    global_paused = bool(own.get("global_paused")) or ("观察已暂停" in reason)
    draining = bool(own.get("draining"))
    readers = own.get("readers")
    readers = int(readers) if type(readers) is int and readers > 0 else 0
    auto_close = own.get("auto_close_in")
    auto_close_in = int(auto_close) if type(auto_close) in (int, float) and auto_close >= 0 else None
    index = raw.get("index")
    index = int(index) if type(index) is int else 0
    pid = raw.get("pid")
    pid = int(pid) if type(pid) is int and pid > 0 else 0
    return {
        "device": device,
        "kind": kind,
        "kindLabel": kind_label,
        "index": index,
        "name": field(raw.get("name"), 120) or device,
        "running": bool(raw.get("running")),
        "serial": field(raw.get("serial"), 64),
        "adbState": field(raw.get("adb_state"), 32) or "offline",
        "pid": pid,
        "ownership": {
            "ok": own_ok,
            "state": own_state,
            "owner": owner,
            "window": window,
            "holderName": field(own.get("holder_name"), 200),
            "taskLabel": task_label,
            "acquiredAt": parse_timestamp_ms(own.get("acquired_at")),
            "lastContactAt": parse_timestamp_ms(own.get("last_contact")),
            "lastAction": field(own.get("last_action"), 160),
            "lastActionAt": parse_timestamp_ms(own.get("last_action_at")),
            "paused": paused,
            "retryAfter": retry_after,
            "globalPaused": global_paused,
            "draining": draining,
            "readers": readers,
            "autoCloseIn": auto_close_in,
            "reason": reason,
            "note": field(own.get("note"), 300) or field(raw.get("note"), 300),
        },
        "runningTasks": running_tasks,
        "queuedTasks": queued_tasks,
    }


def _events(tray):
    """最近的拦截、强制操作和绕过迹象，新的在前。旧版管家没有这个字段，返回空表。"""
    rows = tray.get("recent_events") if isinstance(tray, dict) else None
    out = []
    for row in rows if isinstance(rows, list) else []:
        if not isinstance(row, dict):
            continue
        repeat = row.get("repeat")
        out.append({
            "at": parse_timestamp_ms(row.get("at")),
            "kind": field(row.get("kind"), 32),
            "kindLabel": field(row.get("kind_label"), 20),
            "device": field(row.get("device"), 32),
            "who": field(row.get("who"), 120),
            "text": field(row.get("text"), 300),
            "repeat": repeat if type(repeat) is int and repeat > 0 else 0,
        })
    return out[:EVENT_LIMIT]


def _sort_key(item):
    return (0 if item["kind"] == "ld" else 1 if item["kind"] == "mumu" else 2, item["index"], item["device"])


def _failed(at, message, scheduler_ok, scheduler_error):
    return {
        "ok": False,
        "at": at,
        "error": message,
        "serviceOk": False,
        "serviceError": message,
        "schedulerOk": scheduler_ok,
        "schedulerError": scheduler_error,
        "summary": {"total": 0, "running": 0, "held": 0, "busy": 0, "paused": 0, "draining": 0, "queued": 0, "unknown": 0},
        "devices": [],
    }


def snapshot(tray, backend, scheduler=None, now=None):
    """页面要的整份数据。tray 是管家 status 的结果，backend 提供 list_devices()。"""
    at = int(now if now is not None else time.time() * 1000)
    # 两边一起问：各自都可能等上几秒，管家 13 秒就不等了
    with ThreadPoolExecutor(1) as pool:
        waiting = pool.submit(_scheduler_devices, scheduler)
        try:
            raw = Control(lambda request, timeout=15: tray, backend).status()
        except Exception as exc:
            raw = exc
        sched_ok, sched_err, running_map, queued_map = waiting.result()
    try:
        if isinstance(raw, Exception):
            raise raw
        if not isinstance(raw, dict) or not isinstance(raw.get("devices"), list):
            return _failed(at, "EmuWarden 状态接口返回格式无效", sched_ok, sched_err)
        if raw.get("error"):
            return _failed(at, field(raw["error"], 300), sched_ok, sched_err)
    except Exception as exc:
        return _failed(at, field(f"{type(exc).__name__}: {exc}", 300), sched_ok, sched_err)

    devices = []
    for item in raw["devices"]:
        if not isinstance(item, dict) or not item.get("device"):
            continue
        key = normalize_device_id(item["device"]) or str(item["device"])
        devices.append(_normalize_device(item, running_map.get(key, []), queued_map.get(key, []), raw.get("ok") is not False,
                                         bool(raw.get("global_paused"))))
    devices.sort(key=_sort_key)

    bad_own = [d["ownership"]["reason"] for d in devices if not d["ownership"]["ok"]]
    service_ok = (raw.get("ok") is not False) and not bad_own
    service_err = "" if service_ok else (next((r for r in bad_own if r), "") or "EmuWarden 未连接")
    summary = {
        "total": len(devices),
        "running": sum(1 for d in devices if d["running"]),
        "held": sum(1 for d in devices if d["ownership"]["state"] == "held"),
        "busy": sum(1 for d in devices if d["ownership"]["state"] == "busy"),
        "paused": sum(1 for d in devices if d["ownership"]["paused"] or d["ownership"]["globalPaused"]),
        "draining": sum(1 for d in devices if d["ownership"]["draining"]),
        "queued": sum(len(d["queuedTasks"]) for d in devices),
        "unknown": sum(1 for d in devices if not d["ownership"]["ok"]),
    }
    return {
        "ok": True,
        "at": at,
        "error": "",
        "serviceOk": service_ok,
        "serviceError": service_err,
        "schedulerOk": sched_ok,
        "schedulerError": sched_err,
        "summary": summary,
        "devices": devices,
        "events": _events(tray),
    }


class _Broken:
    """设备清单模块载不进来时，让页面照常拿到原因。"""

    def __init__(self, error):
        self.error = error

    def list_devices(self):
        raise self.error


def main(backend=None, scheduler=None, now=None, stdin=None, stdout=None):
    stdin = stdin or sys.stdin.buffer
    stdout = stdout or sys.stdout.buffer
    tray = json.loads(stdin.read().decode("utf-8-sig"))
    if backend is None:
        try:
            import devices as backend
            import emuwarden_paths

            scheduler = scheduler_from(emuwarden_paths.current())
        except Exception as exc:
            backend = _Broken(exc)
    stdout.write((json.dumps(snapshot(tray, backend, scheduler, now), ensure_ascii=False) + "\n").encode("utf-8"))


if __name__ == "__main__":
    main()
