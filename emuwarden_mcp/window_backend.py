"""Operate on a vendor-reported render child without activating any window."""

import ctypes
from ctypes import wintypes
from pathlib import Path
import subprocess
import sys
import time

from PIL import Image, ImageGrab

if __package__:
    from .vendor_capture import HEADER, MAGIC, valid_size
else:
    from vendor_capture import HEADER, MAGIC, valid_size


class DeviceError(RuntimeError):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


def view_size(width, height):
    factor = min(1, 960 / max(width, height))
    return max(1, round(width * factor)), max(1, round(height * factor))


def source_point(x, y, shape):
    width, height = shape
    vw, vh = view_size(width, height)
    if type(x) is not int or type(y) is not int or not (0 <= x < vw and 0 <= y < vh):
        raise DeviceError("invalid_coordinates", f"坐标需落在 {vw} × {vh} 画面内")
    return min(width - 1, int((x + 0.5) * width / vw)), min(height - 1, int((y + 0.5) * height / vh))


def map_point(point, before, after):
    return tuple(min(out - 1, (2 * p + 1) * out // (2 * inp)) for p, inp, out in zip(point, before, after))


def _user32():
    u = ctypes.WinDLL("user32", use_last_error=True)
    u.GetAncestor.argtypes = [wintypes.HWND, wintypes.UINT]
    u.GetAncestor.restype = wintypes.HWND
    u.SetThreadDpiAwarenessContext.argtypes = [ctypes.c_void_p]
    u.SetThreadDpiAwarenessContext.restype = ctypes.c_void_p
    # Measure the physical, content-only client rect even on scaled monitors.
    u.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
    return u


def handle(value):
    if isinstance(value, str):
        return int(value, 16 if value.lower().startswith("0x") else 10)
    return int(value or 0)


def window_pid(hwnd):
    pid = wintypes.DWORD()
    if hwnd:
        _user32().GetWindowThreadProcessId(wintypes.HWND(hwnd), ctypes.byref(pid))
    return pid.value


class Surface:
    def __init__(self, row, target, authorize=None):
        self.main = row["hwnd"]
        self.kind = row.get("kind")
        self.index = row.get("index")
        self.version = row.get("android_version")
        self.guest_size = row.get("guest_size")
        self.render = row["render_hwnd"]
        self.pid = row["pid"]
        self.authorize = authorize
        if not all([self.main, self.render, self.pid]):
            raise DeviceError("window_unavailable", "模拟器尚未报告可核验的渲染窗口")
        if target and (handle(target.get("hwnd")) != self.main or handle(target.get("pid")) != self.pid):
            raise DeviceError("target_changed", "设备窗口与 EmuWarden 授权目标不一致")
        self.u = _user32()
        self.shape = self.geometry()
        self.source_shape = self.shape

    @property
    def frame_id(self):
        sw, sh = self.source_shape
        ww, wh = self.shape
        return f"window:{self.pid}:{self.main}:{self.render}:{sw}x{sh}:{ww}x{wh}"

    def geometry(self):
        u = self.u
        main, render = wintypes.HWND(self.main), wintypes.HWND(self.render)
        if (
            window_pid(self.main) != self.pid
            or window_pid(self.render) != self.pid
            or (self.main != self.render and not u.IsChild(main, render))
        ):
            raise DeviceError("target_changed", "模拟器渲染窗口已替换")
        if u.IsIconic(main):
            raise DeviceError("window_minimized", "窗口已最小化，请恢复后重新读屏")
        if not u.IsWindowVisible(render) or not u.IsWindowEnabled(main) or not u.IsWindowEnabled(render):
            raise DeviceError("window_unavailable", "渲染区域不可见或被模态窗口阻挡")
        rect = wintypes.RECT()
        if not u.GetClientRect(render, ctypes.byref(rect)) or not (
            1 < rect.right <= 16384 and 1 < rect.bottom <= 16384
        ):
            raise DeviceError("window_unavailable", "渲染区域尺寸无效")
        return rect.right, rect.bottom

    def check(self):
        if self.geometry() != self.shape:
            raise DeviceError("frame_changed", "画面尺寸变化，请重新读屏")

    def check_input(self):
        if self.authorize:
            self.authorize()
        self.check()

    def capture(self):
        self.check()
        try:
            if self.kind in ("ld", "mumu"):
                # PrintWindow can return a stale launch advert. SDK pixels
                # come directly from this indexed guest, even when occluded.
                image = self.vendor_capture()
            else:
                image = ImageGrab.grab(window=self.render).convert("RGB")
        finally:
            self.check()
        w, h = image.size
        ww, wh = self.shape
        if abs(w * wh - h * ww) > 2 * max(w, h):
            raise DeviceError("frame_changed", "模拟器画面比例与渲染区域不一致，请重新读屏")
        if not self.has_pixels(image):
            raise DeviceError("window_capture_unavailable", "后台窗口截图是空白或纯色，无法核实内容")
        self.source_shape = image.size
        return image

    @staticmethod
    def has_pixels(image):
        return any(hi - lo >= 2 for lo, hi in image.getextrema())

    def vendor_capture(self):
        if type(self.index) is not int or not 0 <= self.index <= 99999:
            raise DeviceError("target_changed", "无法核定厂商截图实例编号")
        if self.kind == "ld":
            if not self.guest_size or not valid_size(*self.guest_size):
                raise DeviceError("window_capture_unavailable", "雷电未报告有效的安卓画面尺寸")
            guest_size, channels, rawmode = self.guest_size, 3, "BGR"
        else:
            if self.version not in ("15", "15.0"):
                raise DeviceError("window_capture_unavailable", "当前仅支持本机 MuMu Android 15 的窗口截图")
            guest_size, channels, rawmode = (0, 0), 4, "RGBX"
        worker = Path(__file__).resolve().with_name("vendor_capture.py")
        args = [self.index, self.pid, self.main, self.render, *self.shape, *guest_size]
        try:
            r = subprocess.run(
                [sys.executable, "-E", str(worker), self.kind, *map(str, args)],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                timeout=5,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
        except subprocess.TimeoutExpired as e:
            raise DeviceError("window_capture_unavailable", "厂商截图 SDK 超时，已终止本次截图") from e
        except OSError as e:
            raise DeviceError("window_capture_unavailable", "厂商截图子进程无法启动") from e
        if r.returncode:
            detail = r.stderr.decode("utf-8", "replace").strip().splitlines()
            suffix = f"，{detail[-1][:160]}" if detail else ""
            raise DeviceError("window_capture_unavailable", f"厂商截图 SDK 失败（{r.returncode}）{suffix}")
        if len(r.stdout) >= HEADER.size:
            magic, width, height = HEADER.unpack_from(r.stdout)
            if (
                magic == MAGIC
                and valid_size(width, height)
                and (self.kind != "ld" or (width, height) == guest_size)
                and len(r.stdout) == HEADER.size + width * height * channels
            ):
                # Both vendor buffers are bottom-up. RGBX drops MuMu's alpha.
                return Image.frombytes("RGB", (width, height), r.stdout[HEADER.size :], "raw", rawmode, 0, -1)
        raise DeviceError("window_capture_unavailable", "厂商 SDK 未返回有效的像素帧")

    def send(self, message, wparam, lparam, releasing=False):
        if releasing:
            self.check()
        else:
            self.check_input()
        ctypes.set_last_error(0)
        # Queuing a message is only a submission. A caller-supplied screen
        # postcondition is verified independently by devices.act.
        if not self.u.PostMessageW(
            wintypes.HWND(self.render), message, wintypes.WPARAM(wparam), wintypes.LPARAM(lparam)
        ):
            err = ctypes.get_last_error()
            code = "needs_foreground" if err == 5 else "input_unconfirmed"
            raise DeviceError(code, f"后台窗口输入被拒绝（Windows {err}）；未自动重发")

    def touch(self, start, end=None, duration_ms=350):
        def pack(point):
            return point[0] | point[1] << 16

        start = map_point(start, self.source_shape, self.shape)
        if end:
            end = map_point(end, self.source_shape, self.shape)
        self.send(0x0201, 1, pack(start))  # WM_LBUTTONDOWN
        last = start
        try:
            if end:
                n = max(2, min(40, duration_ms // 20))
                for i in range(1, n + 1):
                    time.sleep(duration_ms / (n * 1000))
                    last = tuple(round(a + (b - a) * i / n) for a, b in zip(start, end))
                    self.send(0x0200, 1, pack(last))
            else:
                time.sleep(0.045)
        finally:
            # If ownership changes in the middle of a gesture, release only
            # its outstanding button on the same identity-checked renderer.
            self.send(0x0202, 0, pack(last), releasing=True)

    def key(self, name):
        vk = {"back": 0x1B, "enter": 0x0D, "home": 0x24}[name]
        scan = self.u.MapVirtualKeyW(vk, 0)
        self.send(0x0100, vk, 1 | (scan << 16))
        self.send(0x0101, vk, 1 | (scan << 16) | 0xC0000000, releasing=True)

    def type(self, text):
        raw = text.encode("utf-16le")
        for i in range(0, len(raw), 2):
            self.send(0x0102, int.from_bytes(raw[i : i + 2], "little"), 1)
