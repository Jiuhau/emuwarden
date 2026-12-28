import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "emuwarden_mcp"))
import legacy_guard as guard
from job_guard import JobUnavailable, device_job


class LegacyGuardV2Test(unittest.TestCase):
    device = SimpleNamespace(kind="ld", index=3, serial="127.0.0.2:5561")

    def test_same_instance_with_two_serials_and_ambiguous_devices(self):
        inventory = [{"device": "ld:3", "serial": "127.0.0.2:5561"}]
        alternate = SimpleNamespace(kind=None, serial="emulator-5560")
        self.assertEqual(guard.canonical(alternate, inventory), "ld:3")
        inventory.append({"device": "mumu:1", "serial": "127.0.0.1:5561"})
        with self.assertRaises(guard.LegacyBusy):
            guard.canonical(alternate, inventory)

    def test_denied_commands_never_run(self):
        with self.assertRaises(guard.LegacyBusy):
            guard.run(
                "tap",
                self.device,
                lambda: self.fail("should not execute"),
                lambda req, **_: {"ok": False, "state": "busy"},
            )

    def test_up_uses_power_start_and_install_uses_acquire_release(self):
        calls = []

        def request(req, **_):
            calls.append(req)
            return {"ok": True, "running": True, "token": "tok1234567890", "state": "released"}

        self.assertEqual(guard.run("up", self.device, lambda: 0, request), 0)
        self.assertEqual([c["op"] for c in calls], ["power"])
        self.assertEqual(calls[0]["action"], "start")
        calls.clear()

        self.assertEqual(guard.run("install", self.device, lambda: 0, request), 0)
        self.assertEqual([c["op"] for c in calls], ["acquire", "release"])
        self.assertFalse(calls[-1]["close"])

    def test_shared_commands_never_acquire_or_close(self):
        for command in ("read", "wait", "shot", "pull"):
            calls = []

            def request(req, **_):
                calls.append(req["op"])
                return {"ok": True, "token": "rtok1"}

            self.assertEqual(guard.run(command, self.device, lambda: 0, request), 0)
            self.assertEqual(calls, ["read_begin", "read_end"])

    def test_nested_job_inherits_env_and_only_outer_releases(self):
        calls = []

        def request(req, **_):
            calls.append(req)
            return {"ok": True, "running": True, "token": "f" * 32, "state": "released"}

        with device_job("ld:3", "test", priority="update", request=request):
            with device_job("ld:3", "child", request=request) as child:
                child.perform("act", lambda: "ok")
        self.assertEqual([r["op"] for r in calls], ["acquire", "release"])
        self.assertEqual(calls[0]["priority"], "update")

    @unittest.skipUnless(sys.platform == "win32", "native Windows lock")
    def test_legacy_cleanup_interlocks_per_device_and_with_global_maintenance(self):
        with tempfile.TemporaryDirectory() as folder, patch.dict(os.environ, {"EMUWARDEN_SANDBOX": folder}):
            path = Path(folder) / "fixture.lock"
            with guard.maintenance_range("ld:0", path):
                with self.assertRaises(guard.LegacyBusy), guard.maintenance_range("ld:0", path):
                    self.fail("duplicate owner")
                with self.assertRaises(guard.LegacyBusy), guard.maintenance_range(path=path):
                    self.fail("global maintenance must wait")
                with guard.maintenance_range("mumu:0", path):
                    pass


if __name__ == "__main__":
    unittest.main()
