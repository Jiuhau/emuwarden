"""No network, adb processes or live control pipe."""
import asyncio
import io
from pathlib import Path
import struct
import sys
from unittest.mock import Mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "emuwarden_mcp"))
from sandbox import Sandboxed
import devices
import managed_shell
import server
import ui_tree


ICON = ('<node class="ImageButton" content-desc="菜单" resource-id="example:id/icon" '
        'clickable="true" checked="true" enabled="false" bounds="[4,10][21,30]"/>')
XML = '<hierarchy><node bounds="[0,0][50,50]">' + ICON + '</node></hierarchy>'


class Tree(Sandboxed):
    def test_fields_filter_crop_and_cap(self):
        result = ui_tree.parse(XML, "ICON", [10, 20, 10, 10])
        self.assertEqual(result["nodes"], [dict(
            text="", content_desc="菜单", resource_id="example:id/icon", clickable=True,
            enabled=False, checked=True, scrollable=False, bounds=[4, 10, 21, 30],
            cx=12, cy=20, **{"class": "ImageButton"})])
        self.assertEqual(len(ui_tree.parse(XML)["nodes"]), 1)
        with self.assertRaises(ui_tree.Error):
            ui_tree.parse(XML, crop=[0, 0, 12, 20])
        with self.assertRaises(ui_tree.Error):
            ui_tree.parse(XML.replace("ImageButton", "android.view.SurfaceView").replace("菜单", ""))
        large = ui_tree.parse(XML.replace(ICON, ICON * 400))
        self.assertTrue(large["truncated"])
        self.assertLessEqual(len(large["nodes"]), 80)
        self.assertEqual(ui_tree.parse(XML.replace('class=', 'password="true" text="secret" class='))["nodes"][0]["text"], "")

    def test_dump_and_fallback(self):
        pipe = self.patch(server.control, "pipe_call", return_value={"ok": True, "token": "x"})
        dump = self.patch(ui_tree, "shell", return_value=XML)
        ocr = self.patch(devices, "read_screen", return_value={"source": "ocr"})
        self.assertTrue(server.control.read("ld:0", "ui_tree")["ok"])
        self.assertIn("rm -f", dump.call_args.args[1])
        for xml, state in (("<hierarchy/>", "ui_tree_empty"), ("bad", "dump_failed"), ("", "dump_failed")):
            dump.return_value = xml
            self.assertEqual(server.control.read("ld:0", "ui_tree")["state"], state)
        ocr.assert_not_called()
        dump.side_effect = devices.DeviceError("timeout", "dump timeout")
        result = server.control.read("ld:0", "ui_tree", timeout=2, fallback="ocr")
        self.assertEqual(result["fallback_reason"], "dump timeout")
        self.assertEqual(result["result"]["source"], "ocr")
        self.assertEqual(dump.call_args.kwargs["timeout"], 2)
        self.assertTrue(ocr.call_args.kwargs["ocr_only"])
        self.assertEqual([c.args[0]["op"] for c in pipe.call_args_list], ["read_begin", "read_end"] * 5)


class App(Sandboxed):
    def setUp(self):
        super().setUp()
        self.row = dict(device="ld:0", running=True, serial="fake:23004", state="available")
        self.status = dict(gateway_listening=True, gateway_pid=123, gateway_port=23001, devices=[self.row])
        self.patch(devices, "_resolve", return_value=self.row)
        self.patch(devices, "_check_adb_endpoint")
        self.patch(devices, "_listener_pid", return_value=123)
        self.patch(devices, "pipe_call", return_value=self.status)
        self.patch(devices, "paths", return_value=Mock(gateway_port=23001, isolated=True))
        self.connect = self.patch(managed_shell.socket, "create_connection")
        self.sock = self.connect.return_value.__enter__.return_value

    def invoke(self, action, output="", reject="", **kw):
        data = output.encode()
        reason = reject.encode()
        reply = (b"FAIL%04x" % len(reason) + reason if reject else
                 b"OKAY" + struct.pack("<BI", 1, len(data)) + data + struct.pack("<BIB", 3, 1, 0))
        self.sock.recv.side_effect = io.BytesIO(b"OKAY" + reply).read
        return asyncio.run(server.app("ld:0", action, **kw))

    def test_read_while_held(self):
        self.row["state"] = "human_hold"
        self.assertEqual(self.invoke("list", "package:com.app\n")["packages"], ["com.app"])
        self.assertEqual(self.invoke("foreground", "mResumedActivity: ActivityRecord{abc u0 com.app/.Home t1}")["activity"], ".Home")
        self.assertEqual(self.invoke("clipboard_get", "hello\n")["text"], "hello")
        self.assertEqual(self.connect.call_args.args[0], ("127.0.0.1", 23001))
        self.assertIn(b"shell,v2,raw:cmd clipboard get", self.sock.sendall.call_args.args[0])

    def test_write_denials_and_no_retry(self):
        for state in ("human_hold", "human_paused"):
            self.row["state"] = state
            self.assertEqual(self.invoke("clear", package="com.app")["state"], state)
        self.row["state"] = "held"
        self.status["global_paused"] = True
        self.assertFalse(self.invoke("clipboard_set", text="x")["ok"])
        self.status["global_paused"] = False
        self.assertFalse(self.invoke("launch", package="com.app; reboot")["ok"])
        self.connect.assert_not_called()
        result = self.invoke("force_stop", reject="窗口 A 正在占用", package="com.app")
        self.assertEqual(result["reason"], "窗口 A 正在占用")
        self.assertFalse(result["ok"])
        self.connect.assert_called_once()
        self.status["gateway_pid"] = 321
        self.assertEqual(self.invoke("uninstall", package="com.app")["state"], "gateway_unavailable")
        self.assertEqual(self.sock.sendall.call_count, 2)

    def test_writes_and_apk_stream(self):
        for action in ("launch", "force_stop", "clear", "uninstall"):
            self.assertTrue(self.invoke(action, "Success\n", package="com.app")["ok"])
        self.assertFalse(self.invoke("uninstall", "Failure", package="com.app")["ok"])
        self.assertTrue(self.invoke("clipboard_set", text="a'; echo hi")["ok"])
        self.assertIn(b"""'a'"'"'; echo hi'""", self.sock.sendall.call_args.args[0])
        apk = self.box / "fake.apk"
        apk.write_bytes(b"abc")
        self.assertTrue(self.invoke("install", "Success\n", apk=str(apk))["ok"])
        sent = [c.args[0] for c in self.sock.sendall.call_args_list]
        self.assertIn(b"pm install -r -S 3 -", sent[-3])
        self.assertEqual(sent[-2], struct.pack("<BI", 0, 3) + b"abc")
