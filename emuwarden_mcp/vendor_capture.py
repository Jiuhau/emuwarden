"""One-shot, pixel-only subprocess for the two installed render SDKs.

Native handle layouts come from MaaXYZ/EmulatorExtras (LD/dnopengl and
Mumu/external_renderer_ipc). Keep vendor DLLs out of the MCP process.
"""

import ctypes as c
import os
from pathlib import Path
import struct
import sys


if __package__:
    from .emuwarden_paths import current as paths
else:
    from emuwarden_paths import current as paths


LD_ROOT, MUMU_ROOT = paths().emulator_dirs()
MUMU_ENGINE = MUMU_ROOT / "nx_device" / "15.0"
HEADER = struct.Struct("<4sII")
MAGIC = b"EGF1"


def valid_size(width, height):
    return 2 <= width <= 8192 and 2 <= height <= 8192 and width * height <= 4096 * 4096


def bind(dll, name, result, *arguments):
    func = getattr(dll, name)
    func.restype = result
    func.argtypes = arguments
    return func


def ld_pixels(index, pid, size):
    if c.sizeof(c.c_void_p) != 8 or not valid_size(*size):
        raise ValueError("LDPlayer SDK requires x64 and valid list2 dimensions")
    dll = c.CDLL(str(LD_ROOT / "ldopengl64.dll"))
    create = bind(dll, "CreateScreenShotInstance", c.c_void_p, c.c_uint32, c.c_uint32)
    obj = create(index, pid)
    if not obj:
        raise OSError("LDPlayer SDK rejected the indexed PID")
    # MSVC x64 vtable: deleting destructor, cap, release. Use release(),
    # never free a vendor pointer ourselves. Only the documented BGR frame
    # is copied, using the selected list2 row's guest dimensions.
    vtable = c.cast(obj, c.POINTER(c.POINTER(c.c_void_p))).contents
    capture = c.CFUNCTYPE(c.c_void_p, c.c_void_p)(vtable[1])
    release = c.CFUNCTYPE(None, c.c_void_p)(vtable[2])
    try:
        pixels = capture(obj)
        if not pixels:
            raise OSError("LDPlayer SDK did not return a frame")
        return size, c.string_at(pixels, size[0] * size[1] * 3)
    finally:
        release(obj)


def mumu_pixels(index):
    dll = c.CDLL(str(MUMU_ENGINE / "shell" / "sdk" / "external_renderer_ipc.dll"))
    connect = bind(dll, "nemu_connect", c.c_int, c.c_wchar_p, c.c_int)
    disconnect = bind(dll, "nemu_disconnect", None, c.c_int)
    capture = bind(
        dll,
        "nemu_capture_display",
        c.c_int,
        c.c_int,
        c.c_uint,
        c.c_int,
        c.POINTER(c.c_int),
        c.POINTER(c.c_int),
        c.POINTER(c.c_ubyte),
    )
    handle = connect(str(MUMU_ROOT), index)
    if handle <= 0:
        raise OSError("MuMu SDK rejected the indexed Android 15 instance")
    try:
        width, height = c.c_int(), c.c_int()
        dimensions = c.byref(width), c.byref(height)
        code = capture(handle, 0, 0, *dimensions, None)
        size = width.value, height.value
        if code or not valid_size(*size):
            raise OSError(f"MuMu SDK could not read display dimensions ({code})")
        pixels = (c.c_ubyte * (size[0] * size[1] * 4))()
        code = capture(handle, 0, len(pixels), *dimensions, pixels)
        if code or size != (width.value, height.value):
            raise OSError(f"MuMu SDK did not return a stable display frame ({code})")
        return size, bytes(pixels)
    finally:
        disconnect(handle)


def pixel_stream():
    # The MuMu SDK can print diagnostics to stdout (including on success).
    # Keep the inherited pixel pipe open on a private fd and redirect both
    # CRT stdout and Win32 STD_OUTPUT_HANDLE before loading the SDK.
    import msvcrt

    out = os.fdopen(os.dup(sys.stdout.fileno()), "wb")
    try:
        os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
        set_stdout = bind(c.WinDLL("kernel32", use_last_error=True), "SetStdHandle", c.c_int, c.c_uint32, c.c_void_p)
        if not set_stdout(0xFFFFFFF5, msvcrt.get_osfhandle(sys.stderr.fileno())):  # STD_OUTPUT_HANDLE == -11
            raise c.WinError(c.get_last_error())
    except BaseException:
        out.close()
        raise
    return out


def main(argv, out):
    # Only the parent resolves a registered inventory row; the worker cannot
    # take a DLL path, display ID, shell command, or arbitrary SDK function.
    from window_backend import Surface

    kind, *args = argv
    index, pid, hwnd, render, ww, wh, gw, gh = map(int, args)
    if kind not in ("ld", "mumu") or not 0 <= index <= 99999 or not 0 < pid <= 0xFFFFFFFF:
        raise ValueError("Invalid vendor frame target")
    surface = Surface({"pid": pid, "hwnd": hwnd, "render_hwnd": render}, None)
    if surface.shape != (ww, wh):
        raise ValueError("Render geometry changed before capture")
    size, pixels = ld_pixels(index, pid, (gw, gh)) if kind == "ld" else mumu_pixels(index)
    surface.check()
    out.write(HEADER.pack(MAGIC, *size))
    out.write(pixels)


if __name__ == "__main__":
    try:
        with pixel_stream() as out:
            main(sys.argv[1:], out)
    except Exception as exc:
        print(str(exc), file=sys.stderr)
        sys.exit(1)
