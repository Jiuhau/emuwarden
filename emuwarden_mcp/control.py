"""EmuWarden v2 task-facing control API."""
import re
import time
from uuid import uuid4

from lease_pipe import PipeError
import ui_tree


_DEVICE = re.compile(r"(?:ld|mumu):(?:0|[1-9]\d{0,3})\Z")
_REQUEST = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.:-]{0,95}\Z")
STATUS_API_VERSION = 1
RECENT_EVENTS = 5  # 给 AI 看的条数；完整的在管家数据目录的 events.jsonl


def checked_request(value):
    if value is None:
        return uuid4().hex
    if not isinstance(value, str) or not _REQUEST.fullmatch(value):
        raise ValueError("请求编号需为 1–96 个字母、数字、点、横线、下划线或冒号")
    return value


def split_lease(value):
    if not isinstance(value, str) or len(value) > 300:
        raise ValueError("无效的使用编号")
    device, separator, token = value.partition("/")
    if not separator or not _DEVICE.fullmatch(device) or not re.fullmatch(r"[A-Za-z0-9_-]{8,180}", token):
        raise ValueError("请提供 acquire 返回的完整 lease")
    return device, token


def _note_frame_source(result, ended):
    """走 ADB 通道的画面标明实际来源：雷电的截图可能由管家换成了厂商 ldopengl 接口取的帧。"""
    if not isinstance(result, dict) or result.get("backend") != "adb":
        return
    if not isinstance(ended, dict) or "vendor_frames" not in ended:
        return
    result["frame_source"] = "ldopengl" if ended.get("vendor_frames") else "device"


class Control:
    def __init__(self, pipe_call, backend):
        self.pipe_call = pipe_call
        self.backend = backend

    def status(self, device=None):
        if device is not None and not _DEVICE.fullmatch(device):
            raise ValueError("请使用合法设备编号，如 ld:0 或 mumu:0")
        roster = self.backend.list_devices()
        try:
            tray = self.pipe_call({"op": "status", "device": device})
        except PipeError as exc:
            return {"ok": False, "state": "tray_unavailable", "api_version": STATUS_API_VERSION,
                    "reason": str(exc), "devices": roster}

        by_dev = {d["device"]: d for d in tray.get("devices", [])}
        merged = []
        for item in roster:
            if device is not None and item["device"] != device:
                continue
            own = by_dev.get(item["device"], {})
            merged.append({**item, "ownership": own})
        if device is not None and not merged:
            return {"ok": False, "state": "device_not_found", "device": device}
        return {
            "ok": tray.get("ok", True),
            "api_version": tray.get("api_version", STATUS_API_VERSION),
            "global_paused": tray.get("global_paused", False),
            "external_power": tray.get("external_power", []),
            "gateway_port": tray.get("gateway_port", 0),
            "upstream_port": tray.get("upstream_port", 0),
            **({"setup_hint": tray["setup_hint"]} if tray.get("setup_hint") else {}),
            **{key: tray[key] for key in ("extra_gateway_ports", "adb_port_warnings", "remote_present") if tray.get(key)},
            **({"recent_events": tray["recent_events"][:RECENT_EVENTS]} if tray.get("recent_events") else {}),
            "devices": merged,
        }

    def power(self, device, action, force=False):
        if not _DEVICE.fullmatch(device or ""):
            raise ValueError("请指定设备编号，如 ld:0 或 mumu:0")
        if action not in ("start", "stop", "restart"):
            raise ValueError("action 必须是 start、stop 或 restart")
        return self.pipe_call(
            {"op": "power", "device": device, "action": action, "force": bool(force)},
            timeout=95,
        )

    def acquire(self, device, task, priority="normal", start_if_off=True, wait_seconds=0, request_id=None):
        if not _DEVICE.fullmatch(device or ""):
            raise ValueError("请从 status 选择实例编号，如 ld:0 或 mumu:0")
        if not isinstance(task, str) or not task.strip() or len(task) > 120:
            raise ValueError("任务名称应在 1–120 字之间")
        if priority not in ("normal", "update"):
            raise ValueError("priority 必须是 normal 或 update")
        if not 0 <= wait_seconds <= 90:
            raise ValueError("wait_seconds 应在 0–90 之间")
        req_id = checked_request(request_id)
        timeout = 95 if (priority == "update" or wait_seconds > 0 or start_if_off) else 20
        return self.pipe_call(
            {
                "op": "acquire",
                "device": device,
                "label": task.strip(),
                "priority": priority,
                "start_if_off": bool(start_if_off),
                "wait_seconds": int(wait_seconds),
                "request_id": req_id,
            },
            timeout=timeout,
        )

    def release(self, device=None, lease=None, close=False):
        token = None
        if lease is not None:
            dev_from_lease, token = split_lease(lease)
            if device is not None and device != dev_from_lease:
                raise ValueError("device 与 lease 中的设备不一致")
            device = dev_from_lease
        if device is not None and not _DEVICE.fullmatch(device):
            raise ValueError("请指定合法设备编号")
        return self.pipe_call(
            {"op": "release", "device": device, "lease": token, "close": bool(close)},
            timeout=65,
        )

    def read(self, device, mode="text", filter=None, crop=None, wait_for=None, timeout=10, fallback="none"):
        if not _DEVICE.fullmatch(device or ""):
            raise ValueError("请指定合法设备编号")
        if fallback not in ("none", "ocr") or (mode == "ui_tree" and wait_for):
            raise ValueError("fallback 应为 none 或 ocr，ui_tree 不支持 wait_for")
        if mode not in ("text", "image", "both", "ui_tree"):
            raise ValueError("mode 必须是 text、image、both 或 ui_tree")
        if crop is not None:
            if not isinstance(crop, (list, tuple)) or len(crop) != 4 or any(type(v) is not int or v < 0 for v in crop):
                raise ValueError("crop 必须是 4 个非负整数 [x, y, w, h]")
            if crop[2] <= 0 or crop[3] <= 0:
                raise ValueError("crop 宽高必须大于 0")
        if not isinstance(timeout, (int, float)) or not 1 <= timeout <= 60:
            raise ValueError("timeout 应在 1–60 秒之间")

        try:
            receipt = self.pipe_call({"op": "read_begin", "device": device, "label": "读屏辅助"})
        except PipeError as exc:
            return {"ok": False, "device": device, "state": "tray_unavailable", "reason": str(exc)}
        if not receipt.get("ok"):
            return receipt

        token = receipt["token"]
        # 这台内存超线时管家会给一句提示，原样带回去（见 MemoryWatch）
        hint = {"memory_hint": receipt["memory_hint"]} if receipt.get("memory_hint") else {}
        reply = {}
        try:
            if mode == "ui_tree":
                try:
                    result = ui_tree.snapshot(device, filter, crop, timeout)
                except (ui_tree.Error, PipeError) as exc:
                    if fallback != "ocr":
                        raise
                    hint["fallback_reason"] = str(exc)
                    result = self.backend.read_screen(device, mode="text", filter=filter, crop=crop, ocr_only=True)
                reply = {"ok": True, "state": "completed", "device": device, "result": result, **hint}
                return reply
            if wait_for:
                deadline = time.monotonic() + timeout
                while True:
                    result = self.backend.read_screen(device, mode=mode, filter=wait_for, crop=crop)
                    if result.get("elements"):
                        result["matched_wait_for"] = wait_for
                        reply = {"ok": True, "state": "matched", "device": device, "result": result, **hint}
                        return reply
                    if time.monotonic() >= deadline:
                        reply = {
                            "ok": False,
                            "state": "wait_timeout",
                            "device": device,
                            "reason": f"等待文字「{wait_for}」出现超时（{timeout} 秒）",
                            "result": result,
                            **hint,
                        }
                        return reply
                    time.sleep(0.4)
            result = self.backend.read_screen(device, mode=mode, filter=filter, crop=crop)
            reply = {"ok": True, "state": "completed", "device": device, "result": result, **hint}
            return reply
        except Exception as exc:
            reply = {"ok": False, "device": device, "state": getattr(exc, "code", "backend_error"), "reason": str(exc), **hint}
            return reply
        finally:
            for _ in range(2):  # 没送到的话这台会一直显示有人在读
                try:
                    done = self.pipe_call({"op": "read_end", "device": device, "token": token})
                    _note_frame_source(reply.get("result"), done)
                    break
                except PipeError:
                    pass
