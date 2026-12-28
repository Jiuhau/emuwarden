"""Other projects import these from the installed mcp directory. Removing or re-signing one breaks them.

Before changing an entry here, search the callers (docs/interface.md「对外接口」).
"""
import importlib
import inspect
import json
import os
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

SOURCES = Path(__file__).resolve().parents[1] / "emuwarden_mcp"
sys.path.insert(0, str(SOURCES))
import devices
import job_guard

SIGNATURES = {
    "devices": {
        "ensure_open": "(device, timeout=90, authorize=None)",
        "list_devices": "()",
        "_inventory": "(kind=None, timeout=15)",
    },
    "job_guard": {
        "device_job": "(device, label, *, priority='normal', start_if_off=True, close=False, request=<fn>)",
        "shared_read": "(device, request=<fn>)",
    },
    "legacy_guard": {
        "canonical": "(device, inventory=None)",
        "maintenance_range": "(key=None, path=None)",
        "run": "(command, device, execute, request=None, started=None)",
    },
    "lease_pipe": {"call": "(request: dict, timeout: float = 15) -> dict"},
}
CLASSES = {
    "devices": ["DeviceError"],
    "job_guard": ["JobUnavailable"],
    "legacy_guard": ["LegacyBusy"],
    "lease_pipe": ["PipeError"],
    "window_backend": ["DeviceError"],
    "control": ["Control"],
}


def signature(function):
    text = str(inspect.signature(function))
    return __import__("re").sub(r"<function [^>]*>", "<fn>", text)


class PublicApi(unittest.TestCase):
    def test_functions_and_signatures(self):
        for name, functions in SIGNATURES.items():
            module = importlib.import_module(name)
            for function, expected in functions.items():
                with self.subTest(f"{name}.{function}"):
                    self.assertEqual(signature(getattr(module, function)), expected)

    def test_classes_and_job_members(self):
        for name, classes in CLASSES.items():
            module = importlib.import_module(name)
            for item in classes:
                self.assertTrue(inspect.isclass(getattr(module, item)), f"{name}.{item}")
        self.assertEqual(job_guard.JobUnavailable("busy", "x").state, "busy")
        self.assertEqual(devices.DeviceError("c", "m").code, "c")
        self.assertEqual(signature(job_guard.DeviceJob.perform),
                         "(self, action, callback, *, started=None, succeeded=None, request_id=None)")
        job = job_guard.DeviceJob("ld:0", 1, {"token": "t", "running": True, "serial": "s"}, None)
        self.assertEqual((job.device, job.running, job.serial, job.release_result), ("ld:0", True, "s", None))
        self.assertIs(job.started, False)
        self.assertTrue(callable(importlib.import_module("control").Control.status))
        self.assertTrue((SOURCES / "server.py").is_file())


class JobStarted(unittest.TestCase):
    """job.started: true only when this very acquisition booted the device."""

    def test_reports_the_receipt_and_is_false_for_an_inherited_lease(self):
        def request(reply):
            return lambda packet, timeout=15: reply if packet["op"] == "acquire" else {"ok": True}

        for started in (True, False):
            reply = {"ok": True, "token": "t", "running": True, "started": started}
            with patch.dict(os.environ), self.subTest(started=started):
                os.environ.pop("EMUWARDEN_JOB_LD_0", None)
                with job_guard.device_job("ld:0", "x", request=request(reply)) as job:
                    self.assertIs(job.started, started)
                    with job_guard.device_job("ld:0", "child", request=request(reply)) as child:
                        self.assertIs(child.started, False)


class EnsureOpen(unittest.TestCase):
    """Fake inventory, pipe and ADB; no emulator is touched."""

    OFF = {"device": "ld:0", "running": False, "serial": "127.0.0.2:5555"}
    ON = OFF | {"running": True}

    def run_open(self, rows, reply=None, free=99999, **kw):
        pipe = []

        def call(request, timeout=15):
            pipe.append((request, timeout))
            if isinstance(reply, Exception):
                raise reply
            return reply

        with (
            patch.object(devices, "_resolve", side_effect=rows),
            patch.object(devices, "pipe_call", side_effect=call),
            patch.object(devices, "_free_mb", return_value=free),
            patch.object(devices, "_connect_device", return_value=True),
            patch.object(devices, "_adb", return_value="1"),
        ):
            return devices.ensure_open("ld:0", **kw), pipe

    def test_starts_through_the_tray_inside_a_held_lease(self):
        seen = []
        with patch.dict(os.environ, {"EMUWARDEN_JOB_LD_0": json.dumps({"owner_pid": 1, "lease": "t"})}):
            result, pipe = self.run_open([self.OFF, self.ON], {"ok": True, "state": "started"},
                                         authorize=lambda **kw: seen.append(kw))
        self.assertEqual(result, {"device": "ld:0", "state": "ready", "started": True, "adb_ready": True})
        self.assertEqual(pipe, [({"op": "power", "device": "ld:0", "action": "start"}, 90)])
        self.assertEqual(seen, [{}, {"started": True}])

    def test_running_device_is_not_started(self):
        result, pipe = self.run_open([self.ON, self.ON])
        self.assertEqual((result["started"], pipe), (False, []))

    def test_slow_boot_keeps_waiting(self):
        result, _ = self.run_open([self.OFF, self.ON], {"ok": False, "state": "starting"})
        self.assertEqual(result["state"], "ready")
        result, _ = self.run_open([self.OFF, self.ON, self.ON], devices.PipeError("timeout"))
        self.assertTrue(result["started"])

    def test_errors_are_device_errors_with_the_old_codes(self):
        for code, rows, kw in (
            ("invalid_argument", [], {"timeout": 0}),
            ("insufficient_memory", [self.OFF], {"free": 100}),
            ("outcome_unknown", [self.OFF], {"reply": {"ok": False, "state": "start_failed", "reason": "x"}}),
            ("outcome_unknown", [self.OFF, self.OFF], {"reply": devices.PipeError("no tray")}),
        ):
            with self.subTest(code=code, kw=kw), self.assertRaises(devices.DeviceError) as failure:
                self.run_open(rows, **kw)
            self.assertEqual(failure.exception.code, code)


if __name__ == "__main__":
    unittest.main()
