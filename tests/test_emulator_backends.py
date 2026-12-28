import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from emuwarden_mcp import devices as d
from emuwarden_mcp.vendor_capture import HEADER, MAGIC
from emuwarden_mcp.window_backend import Surface, map_point, source_point, view_size


class DeviceTests(unittest.TestCase):
    def setUp(self):
        self.row = d.parse_ld("0,unit,123,456,1,321,654,1920,1080,280")[0]
        self.image = Image.new("RGB", (1920, 1080))
        self.token = "adb:ld:0:321:127.0.0.2:5555:1920x1080"

    def test_native_inventory_distinguishes_instances_and_honours_config(self):
        ld = d.parse_ld("3,a,name,0,0,0,-1,-1,1920,1080,280")[0]
        self.assertEqual(
            (ld["device"], ld["name"], ld["running"], ld["serial"]),
            ("ld:3", "a,name", False, "127.0.0.2:5561"),
        )
        with tempfile.TemporaryDirectory() as tmp:
            config = Path(tmp) / "vms/MuMuPlayer-15.0-3/configs/vm_config.json"
            config.parent.mkdir(parents=True)
            config.write_text(json.dumps({"vm": {"nat": {"port_forward": {"adb": {"host_port": "19400"}}}}}))
            mu = d.parse_mumu({"3": {"index": "3", "android_version": "15.0", "is_process_started": False}}, Path(tmp))[
                0
            ]
            self.assertEqual((mu["device"], mu["serial"]), ("mumu:3", "127.0.0.1:19400"))
        with patch.object(d, "window_pid", return_value=12):
            mu = d.parse_mumu(
                {
                    "index": 1,
                    "is_process_started": True,
                    "main_wnd": "1234",
                    "render_wnd": "0xABCD",
                    "adb_port": 16384,
                }
            )[0]
            self.assertEqual((mu["hwnd"], mu["render_hwnd"], mu["pid"]), (0x1234, 0xABCD, 12))
        with self.assertRaises(d.DeviceError):
            d.parse_ld("driver failed")

    def test_preview_coordinates_and_stale_target(self):
        self.assertEqual(view_size(1920, 1080), (960, 540))
        self.assertEqual(source_point(480, 270, (1920, 1080)), (961, 541))
        self.assertEqual(view_size(500, 1000), (480, 960))
        self.assertEqual(map_point((961, 541), (1920, 1080), (960, 540)), (480, 270))
        for x in [-1, 960, False, "123"]:
            with self.assertRaises(d.DeviceError):
                source_point(x, 10, (1920, 1080))
        with self.assertRaises(d.DeviceError):
            d._assert_bound(self.row, {"hwnd": 123, "pid": 99})

    def test_window_uses_bound_sdk_pixels_with_correct_orientation_and_channels(self):
        for kind, raw in (
            ("ld", bytes([255, 0, 0]) * 8 + bytes([0, 0, 255]) * 8),
            ("mumu", bytes([0, 0, 255, 2]) * 8 + bytes([255, 0, 0, 250]) * 8),
        ):
            row = self.row | {"kind": kind, "guest_size": (4, 4), "android_version": "15.0"}
            output = HEADER.pack(MAGIC, 4, 4) + raw
            with (
                self.subTest(kind=kind),
                patch("emuwarden_mcp.window_backend._user32"),
                patch.object(Surface, "geometry", return_value=(2, 2)),
                patch("emuwarden_mcp.window_backend.ImageGrab.grab") as grab,
                patch(
                    "emuwarden_mcp.window_backend.subprocess.run",
                    return_value=subprocess.CompletedProcess([], 0, output, b""),
                ) as run,
            ):
                surface = Surface(row, {"pid": 321, "hwnd": 123})
                image = surface.capture()
                self.assertEqual((image.getpixel((0, 0)), image.getpixel((0, 3))), ((255, 0, 0), (0, 0, 255)))
                self.assertEqual(surface.frame_id, "window:321:123:456:4x4:2x2")
                self.assertEqual(
                    run.call_args.args[0][3:],
                    [kind, "0", "321", "123", "456", "2", "2", *(["4", "4"] if kind == "ld" else ["0", "0"])],
                )
                self.assertEqual(run.call_args.kwargs["timeout"], 5)
                grab.assert_not_called()

    def test_capture_rejects_malformed_raw_frames_and_does_not_try_gdi(self):
        row = self.row | {"guest_size": (2, 2)}
        with (
            patch("emuwarden_mcp.window_backend._user32"),
            patch.object(Surface, "geometry", return_value=(2, 2)),
            patch("emuwarden_mcp.window_backend.ImageGrab.grab") as grab,
            patch("emuwarden_mcp.window_backend.subprocess.run") as run,
        ):
            surface = Surface(row, None)
            for output in [b"png-data", HEADER.pack(MAGIC, 2, 2) + b"partial", HEADER.pack(MAGIC, 8100, 8100)]:
                run.return_value = subprocess.CompletedProcess([], 0, output, b"")
                with self.assertRaises(d.DeviceError) as failure:
                    surface.capture()
                self.assertEqual(failure.exception.code, "window_capture_unavailable")
            run.side_effect = subprocess.TimeoutExpired("worker", 5)
            with self.assertRaisesRegex(d.DeviceError, "超时"):
                surface.capture()
            grab.assert_not_called()

    @unittest.skipUnless(sys.platform == "win32", "Win32 standard handles")
    def test_worker_stdout_is_reserved_for_pixels(self):
        script = """
import ctypes as c
import os
from emuwarden_mcp.vendor_capture import bind, pixel_stream

kernel = c.WinDLL('kernel32')
get_stdout = bind(kernel, 'GetStdHandle', c.c_void_p, c.c_uint32)
write = bind(kernel, 'WriteFile', c.c_int, c.c_void_p, c.c_char_p, c.c_uint32,
             c.POINTER(c.c_uint32), c.c_void_p)
with pixel_stream() as out:
    os.write(1, b'CRT diagnostics')
    n = c.c_uint32()
    assert write(get_stdout(0xFFFFFFF5), b'Win32 diagnostics', 17, c.byref(n), None)
    assert n.value == 17
    out.write(b'pixels')
"""
        result = subprocess.run(
            [sys.executable, "-c", script],
            cwd=Path(__file__).resolve().parents[1],
            capture_output=True,
            timeout=5,
            check=True,
        )
        self.assertEqual(result.stdout, b"pixels")
        self.assertEqual(result.stderr, b"CRT diagnosticsWin32 diagnostics")

    def test_mumu_tap_and_swipe_are_exact_and_never_retried(self):
        row = {"kind": "mumu", "index": 3, "android_version": "15.0"}
        surface = Mock()
        with patch.object(d, "_mu", return_value="") as mu:
            d._submit_window(row, surface, "tap", "filtered label", (10, 20), None, 160, None, None)
            mu.assert_called_once_with(
                3, "tool", "cmd", "--cmd", "input tap 10 20", version="15", timeout=8, mutating=True
            )
            surface.check_input.assert_called_once_with()
        with patch.object(d, "_mu", side_effect=d.DeviceError("outcome_unknown", "timeout")) as mu:
            with self.assertRaisesRegex(d.DeviceError, "timeout"):
                d._submit_window(row, surface, "swipe", None, (10, 20), (50, 60), 170, None, None)
            mu.assert_called_once_with(
                3, "tool", "cmd", "--cmd", "input swipe 10 20 50 60 170", version="15", timeout=8, mutating=True
            )
            surface.touch.assert_not_called()
        with patch.object(d, "_mu") as mu:
            surface.check_input.side_effect = d.DeviceError("window_minimized", "已最小化")
            with self.assertRaisesRegex(d.DeviceError, "最小化"):
                d._submit_window(row, surface, "tap", None, (10, 20), None, 160, None, None)
            mu.assert_not_called()

    def test_read_and_connect_reject_another_instances_tcp_listener(self):
        with patch.object(d, "_listener_pid", return_value=901), patch.object(d, "_run") as run:
            with self.assertRaises(d.DeviceError):
                d._adb(self.row, "get-state")
            self.assertFalse(d._connect_device(self.row))
            run.assert_not_called()
        with patch.object(d, "_listener_pid", return_value=self.row["backend_pid"]):
            d._check_adb_endpoint(self.row)

    def test_revoked_before_input_does_not_submit(self):
        checks = iter([True, False])

        def authorize():
            if not next(checks):
                raise d.DeviceError("lease_revoked", "使用权已释放")

        with (
            patch.object(d, "_resolve", return_value=self.row),
            patch.object(d, "_adb_attached", return_value=True),
            patch.object(d, "_capture", return_value=(self.image, self.token)),
            patch.object(d, "_submit_adb") as send,
        ):
            with self.assertRaisesRegex(d.DeviceError, "已释放"):
                d.act("ld:0", "tap", x=50, y=30, authorize=authorize)
            send.assert_not_called()

    def test_install_requires_package_and_version_readback(self):
        with tempfile.TemporaryDirectory() as tmp:
            apk = Path(tmp) / "app.apk"
            apk.write_bytes(b"fixture")
            badge = "package: name='com.test.fixture' versionCode='12' versionName='1.2'"
            package_service = "package:/system/framework/framework-res.apk"
            with (
                patch.object(d, "_resolve", return_value=self.row),
                patch.object(d, "_run", return_value=badge),
                patch.object(d, "_connect_device", return_value=True),
            ):
                with patch.object(
                    d, "_adb", side_effect=[package_service, "Success", "  versionCode=12 minSdk=21\n versionName=1.2"]
                ):
                    self.assertEqual(d.install("ld:0", str(apk))["state"], "installed")
                with patch.object(
                    d, "_adb", side_effect=[package_service, "Success", "  versionCode=13\n versionName=1.3"]
                ):
                    with self.assertRaisesRegex(d.DeviceError, "不一致"):
                        d.install("ld:0", str(apk))
                with patch.object(d, "_run", return_value="bad manifest"), patch.object(d, "_adb") as adb:
                    with self.assertRaises(d.DeviceError):
                        d.install("ld:0", str(apk))
                    adb.assert_not_called()

    def test_install_waits_for_the_bound_package_service_and_submits_once(self):
        with tempfile.TemporaryDirectory() as tmp:
            apk = Path(tmp) / "app.apk"
            apk.write_bytes(b"fixture")
            badge = "package: name='com.test.fixture' versionCode='12' versionName='1.2'"
            with (
                patch.object(d, "_resolve", return_value=self.row),
                patch.object(d, "_run", return_value=badge),
                patch.object(d.time, "sleep"),
                patch.object(d, "_connect_device", side_effect=[False, True, True]) as connect,
                patch.object(
                    d,
                    "_adb",
                    side_effect=[
                        "Can't find service: package",
                        "package:/system/framework/framework-res.apk",
                        "Success",
                        "versionCode=12\nversionName=1.2",
                    ],
                ) as adb,
            ):
                authorize = Mock()
                self.assertEqual(d.install("ld:0", str(apk), authorize=authorize)["state"], "installed")
                self.assertEqual(connect.call_count, 3)
                self.assertGreaterEqual(authorize.call_count, 6)
                self.assertEqual(
                    [call.args[1:3] for call in adb.call_args_list],
                    [
                        ("shell", "pm"),
                        ("shell", "pm"),
                        ("install", "-r"),
                        ("shell", "dumpsys"),
                    ],
                )

    def test_install_wait_is_bounded_and_rejects_replaced_target(self):
        with patch.object(d, "_resolve", return_value=self.row | {"pid": 777}), patch.object(d, "_adb") as api:
            with self.assertRaises(d.DeviceError) as failure:
                d._await_install_adb(self.row, None, None)
            self.assertEqual(failure.exception.code, "target_changed")
            with self.assertRaises(d.DeviceError) as failure:
                d._await_install_adb(self.row, None, None, timeout=0)
            self.assertEqual(failure.exception.code, "adb_unavailable")
            api.assert_not_called()

    def test_adb_text_never_executes_shell_metacharacters(self):
        with patch.object(d, "_adb", return_value="") as adb:
            d._submit_adb(self.row, "type", "hi; echo 'bad'", None, None, 0, None, None)
            value = adb.call_args.args[-1]
            import shlex

            self.assertEqual(shlex.split(value), ["hi;%secho%s'bad'"])
        with self.assertRaises(d.DeviceError):
            d.act("ld:0", "launch", package="com.fake; id")

    def test_backend_does_not_resend_ambiguous_input(self):
        with (
            patch.object(d, "_resolve", return_value=self.row),
            patch.object(d, "_adb_attached", return_value=True),
            patch.object(d, "_capture", return_value=(self.image, self.token)),
            patch.object(d, "_submit_adb", side_effect=d.DeviceError("outcome_unknown", "timeout")) as adb,
            patch.object(d, "_submit_window") as window,
        ):
            with self.assertRaisesRegex(d.DeviceError, "timeout"):
                d.act("ld:0", "tap", x=50, y=50)
            self.assertEqual(adb.call_count, 1)
            window.assert_not_called()
            with self.assertRaisesRegex(d.DeviceError, "重新定位"):
                d.act("ld:0", "tap", x=50, y=50, frame_id="stale")
            self.assertEqual(adb.call_count, 1)

    def test_auto_read_can_fall_back_before_mutation_and_reports_scaled_coordinates(self):
        with (
            patch.object(d, "_resolve", return_value=self.row),
            patch.object(d, "_adb_attached", return_value=True),
            patch.object(
                d,
                "_capture",
                side_effect=[d.DeviceError("adb_unavailable", "offline"), (self.image, "window:fixture")],
            ),
            patch.object(d, "_ocr", return_value=[("fixture", 960, 540)]),
        ):
            res = d.read("ld:0")
            self.assertEqual(
                (res["backend"], res["width"], res["elements"][0]),
                ("window", 960, {"text": "fixture", "x": 480, "y": 270}),
            )

    def test_blank_or_ambiguous_expected_text_is_not_verified_as_effect(self):
        with self.assertRaises(d.DeviceError):
            d._match([{"text": "OK"}, {"text": "OK"}], "OK")
        with (
            patch.object(d, "_resolve", return_value=self.row),
            patch.object(d, "_adb_attached", return_value=True),
            patch.object(d, "_capture", return_value=(self.image, self.token)),
            patch.object(d, "_read", return_value={"elements": [{"text": "finished"}]}),
            patch.object(d, "_submit_adb"),
        ):
            res = d.act("ld:0", "tap", x=12, y=12, expect="finished")
            self.assertEqual((res["state"], res["verified"]), ("submitted", False))

    @unittest.skipUnless(sys.platform == "win32", "Win32-specific integration fixture")
    def test_real_targeted_background_messages_and_minimize_guard(self):
        try:
            import win32gui as gui
            import win32con as w
        except ImportError:
            self.skipTest("run with the deployed EmuWarden Python environment (pywin32)")
        from emuwarden_mcp.window_backend import _user32

        _user32()
        # Keep the fixture entirely outside the desktop; never activate it.
        main = gui.CreateWindowEx(
            w.WS_EX_TOOLWINDOW | 0x08000000,
            "Static",
            "EmuWarden fixture",
            w.WS_POPUP | w.WS_VISIBLE,
            -30000,
            -30000,
            320,
            200,
            0,
            0,
            0,
            None,
        )
        try:
            render = gui.CreateWindow(
                "Static",
                "Owned render fixture",
                w.WS_CHILD | w.WS_VISIBLE,
                10,
                10,
                270,
                150,
                main,
                0,
                0,
                None,
            )
            events = []

            def received(hwnd, msg, wp, lp):
                if msg in (w.WM_LBUTTONDOWN, w.WM_LBUTTONUP):
                    events.append((msg, lp & 65535, (lp >> 16) & 65535))
                return gui.CallWindowProc(previous, hwnd, msg, wp, lp)

            previous = gui.SetWindowLong(render, w.GWL_WNDPROC, received)
            row = {"hwnd": main, "render_hwnd": render, "pid": os.getpid()}
            surface = Surface(row, {"hwnd": main, "pid": os.getpid()})
            self.assertEqual(surface.geometry(), (270, 150))
            surface.touch((65, 70))
            gui.PumpWaitingMessages()
            self.assertEqual(events, [(w.WM_LBUTTONDOWN, 65, 70), (w.WM_LBUTTONUP, 65, 70)])
            self.assertNotEqual(gui.GetForegroundWindow(), main)
            gui.ShowWindow(main, w.SW_SHOWMINNOACTIVE)
            with self.assertRaises(d.DeviceError) as failure:
                surface.touch((50, 50))
            self.assertEqual(failure.exception.code, "window_minimized")
            self.assertEqual(len(events), 2)
        finally:
            gui.DestroyWindow(main)


if __name__ == "__main__":
    unittest.main()
