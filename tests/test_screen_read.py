"""The bundled read-screen path against a fake ADB and generated images; no emulator involved."""
import io
import os
from pathlib import Path
import socket
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

from PIL import Image, ImageDraw, ImageFont

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from emuwarden_mcp import devices as d
from emuwarden_mcp.emuwarden_paths import Paths

XML = (
    'UI hierchary dumped\n<?xml version="1.0" encoding="UTF-8"?><hierarchy>'
    '<node text="开始游戏" enabled="true" bounds="[100,200][300,260]"/>'
    '<node text="" content-desc="设置" enabled="true" bounds="[0,0][40,40]"/>'
    '<node text="灰掉的" enabled="false" bounds="[0,0][10,10]"/>'
    '<node text="" enabled="true" bounds="[0,0][10,10]"/></hierarchy>'
).encode()


def lettered(text="START GAME"):
    image = Image.new("RGB", (960, 540), "white")
    ImageDraw.Draw(image).text((200, 220), text, fill="black", font=ImageFont.truetype("arial.ttf", 64))
    return image


def png(image):
    stream = io.BytesIO()
    image.save(stream, format="PNG")
    return stream.getvalue()


class ScreenRead(unittest.TestCase):
    def setUp(self):
        self.row = d.parse_ld("0,unit,123,456,1,321,654,960,540,160")[0]
        self.xml = XML
        self.calls = []
        for name, value in (("_resolve", self.row), ("_connect_device", True), ("_check_adb_endpoint", None)):
            item = patch.object(d, name, return_value=value)
            item.start()
            self.addCleanup(item.stop)
        item = patch.object(d, "_run", side_effect=self.fake_adb)
        self.real_run = d._run
        item.start()
        self.addCleanup(item.stop)

    def fake_adb(self, args, **kw):
        if str(args[0]) == "powershell.exe":
            return self.real_run(args, **kw)  # the bundled OCR script on the generated image
        self.calls.append(args[3:])
        if "screencap" in args:
            return png(lettered())
        return self.xml if "cat" in args else ""

    def test_text_comes_from_the_ui_tree(self):
        result = d.read_screen("ld:0")
        self.assertEqual(result["source"], "ui")
        self.assertEqual(result["elements"], [{"text": "开始游戏", "x": 200, "y": 230}, {"text": "设置", "x": 20, "y": 20}])
        self.assertTrue(any("uiautomator dump" in str(c) for c in self.calls))

    def test_bundled_ocr_reads_the_picture_when_the_tree_is_unusable(self):
        self.assertTrue(d.OCR_SCRIPT.is_file())
        temp = tempfile.TemporaryDirectory()        # 截图缓存放这里，不进真实的数据目录
        self.addCleanup(temp.cleanup)
        for patcher in (patch.dict(os.environ, {"EMUWARDEN_SANDBOX": temp.name}), patch.object(d, "paths", lambda: Paths(temp.name))):
            patcher.start()
            self.addCleanup(patcher.stop)
        self.xml = b"ERROR: could not get idle state"
        result = d.read_screen("ld:0")
        self.assertEqual(result["source"], "ocr")
        hit = next(e for e in result["elements"] if "START" in e["text"].upper())
        self.assertTrue(200 < hit["x"] < 700 and 200 < hit["y"] < 320, hit)

    def test_failed_dump_is_retried_once(self):
        def missing(row, *args, **kw):
            raise d.DeviceError("backend_unavailable", "no file")

        with patch.object(d, "_adb", side_effect=missing) as adb, patch.object(d.time, "sleep"):
            self.assertEqual(d._ui_items(self.row), [])
        self.assertEqual(adb.call_count, 2)

    def test_stale_dump_is_not_read_and_nothing_is_deleted(self):
        """这次没写出新文件（时间没变）就不能拿旧画面当现在的；全程不用会占住设备的删文件。"""
        shells = []

        def stamps(before, after):
            def adb(row, *args, **kw):
                shells.append(args)
                return XML if "cat" in args else f"{before}\n=\n{after}\n"
            return adb

        with patch.object(d.time, "sleep"):
            with patch.object(d, "_adb", side_effect=stamps("2026-12-24 10:00:00.1", "2026-12-24 10:00:00.1")):
                self.assertEqual(d._ui_items(self.row), [])
            self.assertFalse(any("cat" in args for args in shells))
            for before in ("2026-12-24 10:00:00.1", ""):
                with patch.object(d, "_adb", side_effect=stamps(before, "2026-12-24 10:00:05.2")):
                    self.assertEqual(len(d._ui_items(self.row)), 2)
        self.assertFalse(any("rm " in str(args) for args in shells))


class AdbStates(unittest.TestCase):
    def test_reads_device_states_from_the_server_socket(self):
        server = socket.create_server(("127.0.0.1", 0))
        self.addCleanup(server.close)
        body = b"127.0.0.2:5555\tdevice\nemulator-5556\toffline\n"
        seen = []

        def serve():
            connection, _ = server.accept()
            with connection:
                seen.append(connection.recv(64))
                connection.sendall(b"OKAY" + b"%04x" % len(body) + body)

        thread = threading.Thread(target=serve, daemon=True)
        thread.start()
        port = server.getsockname()[1]
        self.assertEqual(d._adb_states(port), {"127.0.0.2:5555": "device", "emulator-5556": "offline"})
        thread.join(2)
        self.assertEqual(seen, [b"000chost:devices"])
        server.close()
        self.assertEqual(d._adb_states(port, timeout=0.3), {})


if __name__ == "__main__":
    unittest.main()
