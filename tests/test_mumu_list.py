"""MuMu 的命令行不回话时，列清单照样给出全部设备。用假目录和假命令行，不碰模拟器。"""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "emuwarden_mcp"))
import devices as d

LD = "3,unit,123,456,1,321,654,1920,1080,280"
MUMU = {"index": "0", "name": "正常", "android_version": "15.0", "is_process_started": True, "adb_port": 16384}


class MumuList(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.configs = root / "vms/MuMuPlayer-15.0-0/configs"
        self.configs.mkdir(parents=True)
        (self.configs / "vm_config.json").write_text(json.dumps({"vm": {"nat": {"port_forward": {"adb": {"host_port": "16384"}}}}}))
        (self.configs / "extra_config.json").write_text(json.dumps({"playerName": "我的 MuMu"}), encoding="utf-8")
        (root / "vms/MuMuPlayer-15.0-base").mkdir()  # 不是实例
        for name in ("ldconsole.exe", "mumu-cli.exe"):
            (root / name).write_bytes(b"")
        self.mumu = d.DeviceError("timeout", "mumu-cli.exe 等待超时")
        self.asked = []
        for name, value in (("MUMU", root), ("LDCLI", root / "ldconsole.exe"), ("MUCLI", root / "mumu-cli.exe"),
                            ("pipe_call", self.ld_list), ("_run", self.run_tool), ("_listener_pid", lambda host, port: 777 if port == 16384 else None),
                            ("_exited", lambda pid: False), ("window_pid", lambda hwnd: 777),
                            ("_adb_states", lambda port: {"127.0.0.1:16384": "device", "127.0.0.2:5561": "device"})):
            patcher = patch.object(d, name, value)
            patcher.start()
            self.addCleanup(patcher.stop)

    def ld_list(self, request, timeout):
        self.assertEqual(request["op"], "ld_inventory")
        self.asked.append(("ldconsole.exe", timeout))
        return {"ok": True, "text": LD}

    def run_tool(self, args, timeout=15, **_):
        self.asked.append((Path(args[0]).name, timeout))
        self.assertNotEqual(Path(args[0]).name, "ldconsole.exe")
        if isinstance(self.mumu, Exception):
            raise self.mumu
        return self.mumu if isinstance(self.mumu, str) else json.dumps(self.mumu)

    def test_silent_mumu_does_not_hide_anything(self):
        ld, mumu = d.list_devices()
        self.assertEqual((ld["device"], ld["running"], ld["adb_state"]), ("ld:3", True, "device"))
        self.assertNotIn("note", ld)
        self.assertEqual((mumu["device"], mumu["name"], mumu["running"], mumu["pid"], mumu["serial"], mumu["adb_state"]),
                         ("mumu:0", "我的 MuMu", True, 777, "127.0.0.1:16384", "device"))
        self.assertIn("没有回应", mumu["note"])
        self.assertNotIn("stuck", mumu)
        self.assertLessEqual(max(seconds for _, seconds in self.asked), 8)   # 管家 13 秒就不等了

    def test_any_other_trouble_is_treated_the_same(self):
        for trouble in (d.DeviceError("backend_unavailable", "退出码 1"), "不是 JSON", {"errcode": 3}):
            self.mumu = trouble
            self.assertEqual([row["device"] for row in d.list_devices()], ["ld:3", "mumu:0"], trouble)

    def test_dead_but_not_gone_is_not_running(self):
        with patch.object(d, "_exited", lambda pid: pid == 777):
            mumu = d.list_devices()[1]
            self.assertEqual((mumu["running"], mumu["pid"], mumu["adb_state"]), (False, 0, "offline"))
            self.assertIn("没退干净", mumu["note"])
            with self.assertRaises(d.DeviceError) as caught:
                d._resolve("mumu:0")
            self.assertEqual(caught.exception.code, "timeout")
            self.assertIn("power restart", str(caught.exception))

    def test_an_action_never_goes_by_the_files(self):
        with self.assertRaises(d.DeviceError) as caught:
            d._resolve("mumu:0")
        self.assertEqual(str(caught.exception), str(self.mumu))
        with self.assertRaises(d.DeviceError):
            d._check_adb_endpoint(d._inventory()[1])

    def test_broken_files_still_list_the_instance(self):
        for name in ("vm_config.json", "extra_config.json"):
            (self.configs / name).write_text("写坏了", encoding="utf-8")
        mumu = d.list_devices()[1]
        self.assertEqual((mumu["device"], mumu["name"], mumu["running"], mumu["serial"]), ("mumu:0", "MuMu #0", False, None))

    def test_answering_mumu_is_unchanged(self):
        self.mumu = MUMU
        mumu = d.list_devices()[1]
        self.assertEqual((mumu["name"], mumu["running"], mumu["adb_state"]), ("正常", True, "device"))
        self.assertNotIn("note", mumu)

    def test_both_are_asked_at_the_same_time(self):
        def slow(args, timeout=15, **_):
            time.sleep(0.5)
            return self.run_tool(args, timeout)

        def slow_ld(request, timeout):
            time.sleep(0.5)
            return self.ld_list(request, timeout)

        with patch.object(d, "_run", slow), patch.object(d, "pipe_call", slow_ld):
            began = time.monotonic()
            self.assertEqual(len(d.list_devices()), 2)
        self.assertLess(time.monotonic() - began, 0.9)


class Exited(unittest.TestCase):
    def test_only_a_finished_process_whose_handle_is_kept(self):
        child = subprocess.Popen([sys.executable, "-c", "input()"], stdin=subprocess.PIPE)
        self.assertFalse(d._exited(child.pid))
        child.communicate(b"\n")
        self.assertTrue(d._exited(child.pid))   # Popen 还拿着句柄，和没退干净时看到的一样
        self.assertFalse(d._exited(0))


if __name__ == "__main__":
    unittest.main()
