"""模拟器页的数据整理。前半部分和中控台原来的 test_emulators.py 用同一组输入和期望值。"""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
from pathlib import Path
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "emuwarden_mcp"))
import console_view
from console_view import Scheduler, SchedulerError, scheduler_from, snapshot
from emuwarden_paths import Paths


class Backend:
    def __init__(self, devices):
        self.devices = devices

    def list_devices(self):
        if isinstance(self.devices, Exception):
            raise self.devices
        return json.loads(json.dumps(self.devices))


class FakeScheduler:
    def __init__(self, items):
        self.items = items

    def tasks(self):
        if isinstance(self.items, str):
            raise SchedulerError(self.items)
        return self.items


def device(name="ld:3", **extra):
    kind, index = name.split(":")
    return {"device": name, "kind": kind, "index": int(index), "name": name, "running": True,
            "serial": "127.0.0.2:5561", "pid": 23324, "adb_state": "device", **extra}


def tray(*rows, **extra):
    return {"ok": True, "api_version": 1, "devices": list(rows), **extra}


def view(devices, status, tasks=None, now=1766026000000):
    return snapshot(status, Backend(devices), None if tasks is None else FakeScheduler(tasks), now=now)


class Helpers(unittest.TestCase):
    def test_device_id_timestamp_and_owner(self):
        for raw, want in (("ld3", "ld:3"), ("LD:0", "ld:0"), ("mumu-0", "mumu:0"), ("tablet:1", None), ("", None)):
            self.assertEqual(console_view.normalize_device_id(raw), want)
        self.assertGreater(console_view.parse_timestamp_ms("2026-12-18T09:56:26.6922781+08:00"), 0)
        self.assertEqual(console_view.parse_timestamp_ms(1766026000000), 1766026000000)
        self.assertIsNone(console_view.parse_timestamp_ms("not-a-date"))
        self.assertEqual(console_view.split_owner("「子·示例」登录实测", "子·示例"), "登录实测")
        self.assertEqual(console_view.split_owner("示例登录实测", ""), "示例登录实测")
        self.assertEqual(console_view.split_owner("ignored", "w", "显式任务"), "显式任务")


class Snapshot(unittest.TestCase):
    def test_tray_status_is_translated_like_the_console_did(self):
        out = view(
            [device("mumu:0", running=False, pid=0, adb_state="offline"), device("ld:3"), device("ld:0"), device("ld:1")],
            tray({"device": "ld:3", "state": "held", "owner": "「子·示例」实测翻页", "owner_action": "tap", "readers_count": 1,
                  "update_preempting": True, "window": "子·示例", "acquired_at": "2026-12-18T10:00:00+08:00"},
                 {"device": "ld:1", "state": "human_paused", "human_pause_seconds": 9},
                 {"device": "mumu:0", "state": "human_hold", "human_hold": True}),
        )
        self.assertTrue(out["ok"] and out["serviceOk"])
        self.assertEqual([d["device"] for d in out["devices"]], ["ld:0", "ld:1", "ld:3", "mumu:0"])
        by = {d["device"]: d["ownership"] for d in out["devices"]}
        self.assertEqual((by["ld:0"]["ok"], by["ld:0"]["state"]), (True, "available"))
        held = by["ld:3"]
        self.assertEqual((held["state"], held["window"], held["taskLabel"], held["readers"]), ("held", "子·示例", "实测翻页", 1))
        self.assertIn("优先接管", held["note"])
        self.assertEqual(held["acquiredAt"], 1797559200000)   # 2026-12-18 10:00 +08:00
        self.assertEqual((by["ld:1"]["paused"], by["ld:1"]["retryAfter"]), (True, 9))
        self.assertTrue(by["mumu:0"]["paused"])
        self.assertEqual(out["summary"], {"total": 4, "running": 3, "held": 1, "busy": 0, "paused": 2, "draining": 0,
                                          "queued": 0, "unknown": 0})
        self.assertEqual(out["devices"][-1]["kindLabel"], "MuMu")

    def test_queued_and_running_tasks_are_attached_to_devices(self):
        task = lambda ident, code, devices, **extra: {"id": ident, "name": ident, "client": "claude", "model": "sonnet",
                                                      "devices": devices, "status": {"code": code, "since": 1766025000000}, **extra}
        out = view([device("ld:0"), device("ld:3")], tray(), [
            task("run", "running", ["ld0"]), task("queued", "queued", ["ld3", "LD:3"]), task("done", "done", ["ld:3"])])
        self.assertEqual((out["schedulerOk"], out["schedulerError"]), (True, ""))
        ld0, ld3 = out["devices"]
        self.assertEqual([t["id"] for t in ld0["runningTasks"]], ["run"])
        self.assertEqual([t["id"] for t in ld3["queuedTasks"]], ["queued"])
        self.assertEqual(ld3["runningTasks"], [])
        self.assertEqual(out["summary"]["queued"], 1)

    def test_without_scheduler_nothing_is_reported_and_the_operator_is_the_client_name(self):
        out = view([device()], tray({"device": "ld:3", "state": "held", "owner": "Codex（demo）", "owner_action": "tap"}))
        self.assertEqual((out["schedulerOk"], out["schedulerError"]), (False, ""))
        own = out["devices"][0]["ownership"]
        self.assertEqual((own["window"], own["taskLabel"]), ("", "Codex（demo）"))

    def test_scheduler_trouble_keeps_the_devices(self):
        out = view([device()], tray(), "调度程序没启动")
        self.assertEqual((out["ok"], out["schedulerOk"], out["schedulerError"], len(out["devices"])),
                         (True, False, "调度程序没启动", 1))

    def test_a_device_can_carry_its_own_note(self):
        out = view([device("mumu:0", running=False, note="没退干净")], tray())
        self.assertEqual((out["ok"], out["serviceOk"], out["devices"][0]["ownership"]["note"]), (True, True, "没退干净"))
        busy = view([device("mumu:0", note="没有回应")], tray({"device": "mumu:0", "state": "held", "update_preempting": True}))
        self.assertIn("优先接管", busy["devices"][0]["ownership"]["note"])

    def test_devices_and_tasks_are_asked_at_the_same_time(self):
        class Slow(Backend, FakeScheduler):
            def __init__(self):
                self.devices, self.items = [device()], []

            def list_devices(self):
                time.sleep(0.4)
                return super().list_devices()

            def tasks(self):
                time.sleep(0.4)
                return super().tasks()

        began = time.monotonic()
        self.assertTrue(snapshot(tray(), Slow(), Slow())["schedulerOk"])
        self.assertLess(time.monotonic() - began, 0.7)

    def test_inventory_failure_is_explained(self):
        out = view(RuntimeError("找不到雷电"), tray())
        self.assertEqual((out["ok"], out["serviceOk"], out["devices"]), (False, False, []))
        self.assertEqual(out["error"], "RuntimeError: 找不到雷电")

    def test_recent_events_are_carried_and_old_versions_have_none(self):
        self.assertEqual(view([device()], tray())["events"], [])
        row = {"at": "2026-12-24T15:00:00.123+08:00", "kind": "block", "kind_label": "拦截", "device": "ld:3",
               "who": "Codex（demo）", "text": "操作屏幕：甲 占用中", "repeat": 3}
        out = view([device()], tray(recent_events=[row, "坏的"] + [{"kind": "bypass"}] * 20))["events"]
        self.assertEqual(len(out), 10)
        self.assertEqual(out[0], {"at": 1798095600123, "kind": "block", "kindLabel": "拦截", "device": "ld:3",
                                  "who": "Codex（demo）", "text": "操作屏幕：甲 占用中", "repeat": 3})
        self.assertEqual((out[1]["at"], out[1]["repeat"]), (None, 0))

    def test_main_reads_status_from_stdin(self):
        out = io.BytesIO()
        status = tray({"device": "ld:3", "state": "held", "owner": "「窗口」任务"})
        console_view.main(backend=Backend([device()]), now=5, stdin=io.BytesIO(json.dumps(status).encode()), stdout=out)
        result = json.loads(out.getvalue().decode("utf-8"))
        self.assertEqual((result["at"], result["devices"][0]["ownership"]["window"]), (5, "窗口"))


class TrayFields(unittest.TestCase):
    """样例和管家 DeviceManager.Status() 的字段一致；页面上的字在 console_plugin.test.mjs 里核。"""
    CASES = json.loads((Path(__file__).parent / "fixtures" / "tray_status.json").read_text(encoding="utf-8"))

    def own(self, case):
        return view([device("ld:0")], self.CASES[case])["devices"][0]["ownership"]

    def test_times_label_and_window_are_carried(self):
        own = self.own("explicit_window")
        self.assertEqual((own["acquiredAt"], own["lastActionAt"]), (1797919200123, 1797924580500))
        self.assertEqual((own["window"], own["taskLabel"], own["holderName"]), ("示例主窗", "改登录页", "「示例主窗」改登录页"))

    def test_holder_name_is_empty_only_when_nobody_knows(self):
        for case, want in (("explicit", "两轮小测试"), ("implicit_session", "Claude「改登录页」"), ("implicit_client", "Codex（demo）"),
                           ("unknown_gateway", ""), ("unknown_process", ""), ("read_only", ""), ("nobody", "")):
            self.assertEqual(self.own(case)["holderName"], want, case)

    def test_nothing_is_invented_without_a_holder(self):
        for case in ("read_only", "nobody"):
            own = self.own(case)
            self.assertEqual((own["acquiredAt"], own["lastActionAt"], own["taskLabel"], own["globalPaused"]),
                             (None, None, "", False), case)

    def test_global_pause_reaches_devices_without_a_record(self):
        for case in ("paused_held", "paused_no_record"):
            out = view([device("ld:0"), device("ld:1")], self.CASES[case])
            self.assertEqual([d["ownership"]["globalPaused"] for d in out["devices"]], [True, True], case)
            self.assertEqual(out["summary"]["paused"], 2)


class Installed(unittest.TestCase):
    """常驻程序起脚本时走的分支：自己载入设备模块和路径配置。设备模块换成假的，不碰模拟器。"""

    def run_main(self, backend):
        out = io.BytesIO()
        with tempfile.TemporaryDirectory() as temp, patch.dict(sys.modules, {"devices": backend}), \
                patch("emuwarden_paths.current",
                      lambda: Paths(temp, env={"EMUWARDEN_DATA_DIR": temp + "/data"}, ld_found=lambda: (), mumu_found=lambda: ())):
            console_view.main(stdin=io.BytesIO(json.dumps(tray()).encode()), stdout=out)
        return json.loads(out.getvalue().decode("utf-8"))

    def test_loads_devices_and_paths_itself(self):
        out = self.run_main(Backend([device()]))
        self.assertEqual((out["ok"], out["schedulerError"], len(out["devices"])), (True, "", 1))

    def test_a_module_that_will_not_load_is_reported(self):
        with patch("console_view.scheduler_from", side_effect=ValueError("paths.json 写坏了")):
            out = self.run_main(Backend([device()]))
        self.assertEqual((out["ok"], out["error"]), (False, "ValueError: paths.json 写坏了"))


class SchedulerClient(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.data = self.root / "agent-scheduler"
        self.data.mkdir()

    def serve(self, status=200, reply=None):
        seen = []

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_POST(self):
                body = self.rfile.read(int(self.headers["Content-Length"]))
                seen.append((self.path, self.headers["Authorization"], json.loads(body)))
                raw = json.dumps(reply if reply is not None else {"ok": True, "result": [{"id": "a"}]}).encode()
                self.send_response(status)
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        return server.server_address[1], seen

    def paths(self, **config):
        app = self.root / "app"
        app.mkdir(exist_ok=True)
        (app / "paths.json").write_text(json.dumps({"DataDir": str(self.root / "EmuWarden"), **config}), encoding="utf-8")
        return Paths(app, env={}, ld_found=lambda: (), mumu_found=lambda: ())

    def test_not_installed_means_no_scheduler(self):
        self.assertIsNone(scheduler_from(self.paths()))

    def test_asks_list_with_its_token(self):
        (self.data / "api-token").write_text("secret\n", encoding="utf-8")
        port, seen = self.serve()
        scheduler = scheduler_from(self.paths(SchedulerPort=port))
        self.assertEqual((scheduler.data_dir, scheduler.port), (self.data, port))
        self.assertEqual(scheduler.tasks(), [{"id": "a"}])
        self.assertEqual(seen, [("/v1/list", "Bearer secret", {"limit": 200})])
        self.assertEqual(scheduler_from(self.paths(SchedulerPort=str(port))).port, port)
        self.assertEqual(scheduler_from(self.paths()).port, 6802)

    def test_errors_are_the_console_wording_and_never_carry_the_token(self):
        (self.data / "api-token").write_text("secret", encoding="utf-8")
        for status, reply, want in ((401, {}, "口令不匹配"), (500, {"ok": False, "error": {"message": "账本坏了"}}, "账本坏了")):
            port, _ = self.serve(status, reply)
            with self.assertRaises(SchedulerError) as failure:
                Scheduler(self.data, port).tasks()
            self.assertIn(want, str(failure.exception))
            self.assertNotIn("secret", str(failure.exception))
        port, _ = self.serve()
        out = snapshot(tray(), Backend([device()]), Scheduler(self.data, 1, timeout=3))
        self.assertIn("调度程序", out["schedulerError"])
        self.assertNotIn("secret", json.dumps(out))


if __name__ == "__main__":
    unittest.main()
