import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "emuwarden_mcp"))
import devices as d

ROW = "0,unit,123,456,1,321,654,1920,1080,280"


class LdListTests(unittest.TestCase):
    def setUp(self):
        self.process_patch = patch.object(d.subprocess, "run", side_effect=AssertionError("不得直调厂商命令"))
        self.process_patch.start()
        self.addCleanup(self.process_patch.stop)

    def test_read_and_power_use_one_entry(self):
        with patch.object(d, "pipe_call", return_value={"ok": True, "text": ROW}) as call:
            self.assertEqual(d._ld_list(8), ROW)
            call.assert_called_once_with({"op": "ld_inventory", "fresh": False}, timeout=8)
            self.assertTrue(d._resolve("ld:0", fresh=True)["running"])
            self.assertEqual(call.call_args.args[0], {"op": "ld_inventory", "fresh": True})

    def test_query_error_is_not_unknown_device(self):
        for reply in ({"ok": False, "reason": "雷电 list2 查询失败（退出码 0xc0000005）"},
                      {"ok": True, "text": ""}, {"ok": True, "text": "坏行"}):
            with self.subTest(reply=reply), patch.object(d, "pipe_call", return_value=reply):
                with self.assertRaisesRegex(d.DeviceError, "查询失败") as error:
                    d._resolve("ld:0", fresh=True)
                self.assertEqual(error.exception.code, "inventory_unavailable")

    def test_missing_instance_requires_a_valid_list(self):
        with patch.object(d, "pipe_call", return_value={"ok": True, "text": ROW}):
            with self.assertRaises(d.DeviceError) as error:
                d._resolve("ld:3", fresh=True)
            self.assertEqual(error.exception.code, "unknown_device")

    def test_no_fallback_on_pipe_failure(self):
        with patch.object(d, "pipe_call", side_effect=d.PipeError("超时")) as call:
            with self.assertRaisesRegex(d.DeviceError, "查询失败.*超时"):
                d._ld_list(8)
            self.assertEqual(call.call_count, 1)

    def test_open_checks_fresh_before_and_after_power(self):
        off = ROW.replace("1,321,654", "0,-1,-1")
        replies = [{"ok": True, "text": off}, {"ok": True, "state": "started"}, {"ok": True, "text": ROW}]
        with (patch.object(d, "pipe_call", side_effect=replies) as call,
              patch.object(d, "_free_mb", return_value=9000),
              patch.object(d, "_connect_device", return_value=True),
              patch.object(d, "_adb", return_value="1")):
            self.assertTrue(d.ensure_open("ld:0")["started"])
            requests = [item.args[0] for item in call.call_args_list]
            self.assertEqual([r["op"] for r in requests], ["ld_inventory", "power", "ld_inventory"])
            self.assertTrue(requests[0]["fresh"] and requests[2]["fresh"])


if __name__ == "__main__":
    unittest.main()
