"""Cooperative EmuWarden v2 admission for local Python scripts (including update priority)."""
from contextlib import contextmanager
import json
import os
import re
import threading
from uuid import uuid4

from lease_pipe import PipeError, call


class JobUnavailable(RuntimeError):
    def __init__(self, state, reason):
        self.state = state
        super().__init__(reason or state)


def _ok(reply):
    if not reply.get("ok"):
        raise JobUnavailable(reply.get("state", "unconfirmed"), reply.get("reason"))
    return reply


def _checked_call(*args, **kwargs):
    try:
        return call(*args, **kwargs)
    except PipeError as error:
        raise JobUnavailable("unavailable", str(error)) from error


@contextmanager
def _keep_alive(request, packet):
    stop = threading.Event()

    def beat():
        while not stop.wait(10):
            try:
                reply = request(packet, timeout=4)
                if reply.get("state") in ("invalid_lease", "released"):
                    break
            except (PipeError, JobUnavailable, OSError):
                continue

    worker = threading.Thread(target=beat, name="EmuWarden heartbeat", daemon=True)
    worker.start()
    try:
        yield
    finally:
        stop.set()


@contextmanager
def shared_read(device, request=_checked_call):
    """Pin an online instance against idle shutdown without occupying foreground."""
    receipt = _ok(request({"op": "read_begin", "device": device, "label": "脚本只读"}))
    token = receipt["token"]
    try:
        yield receipt, (lambda: {"ok": True})
    finally:
        try:
            request({"op": "read_end", "device": device, "token": token})
        except PipeError:
            pass


class DeviceJob:
    def __init__(self, key, owner, receipt, request):
        self.device = key
        self.running = bool(receipt.get("running"))
        self.serial = receipt.get("serial")
        # 这次领用是不是由本次开的机；继承父进程租约时为 False
        self.started = bool(receipt.get("started"))
        self.release_result = None
        self._route = {"device": key, "owner_pid": owner, "lease": receipt["token"]}
        self._request = request

    def perform(self, action, callback, *, started=None, succeeded=None, request_id=None):
        """Run one device action. Under v2 gateway, ADB commands automatically pass with the active lease."""
        return callback()


@contextmanager
def device_job(device, label, *, priority="normal", start_if_off=True, close=False, request=_checked_call):
    """Acquire a v2 device lease (supports priority='update'). Inherited child processes automatically inherit identity."""
    if not re.fullmatch(r"(?:ld|mumu):(?:0|[1-9][0-9]{0,3})", device):
        raise ValueError("需要稳定的设备编号，如 ld:0、mumu:0")
    marker = "EMUWARDEN_JOB_" + device.upper().replace(":", "_")
    inherited = os.environ.get(marker)
    if inherited is None:
        owner = os.getpid()
        receipt = _ok(
            request(
                {
                    "op": "acquire",
                    "device": device,
                    "owner_pid": owner,
                    "label": label,
                    "priority": priority,
                    "start_if_off": bool(start_if_off),
                    "request_id": uuid4().hex,
                },
                timeout=95,
            )
        )
    else:
        data = json.loads(inherited)
        owner, token = data["owner_pid"], data["lease"]
        receipt = {"token": token, "running": True}
    job = DeviceJob(device, owner, receipt, request)
    if inherited is None:
        os.environ[marker] = json.dumps({"owner_pid": owner, "lease": receipt["token"]})
    failure = None
    try:
        if inherited is None:
            with _keep_alive(request, {**job._route, "op": "heartbeat"}):
                yield job
        else:
            yield job
    except BaseException as error:
        failure = error
        raise
    finally:
        if inherited is None:
            os.environ.pop(marker, None)
            try:
                job.release_result = _ok(request({**job._route, "op": "release", "close": close}, timeout=65))
            except Exception as cleanup:
                if failure is None:
                    raise
                failure.add_note("模拟器释放结果待核实：" + str(cleanup))
