"""Small, typed operations. Only the gateway can grant a write."""
from pathlib import Path
import re
import shlex

import devices
from managed_shell import Error, shell


def run(device, action, package=None, apk=None, text=None):
    try:
        result = _run(device, action, package, apk, text)
        return {"ok": True, "device": device, "action": action, **result}
    except (Error, devices.PipeError, OSError, ValueError) as exc:
        return {"ok": False, "device": device, "action": action,
                "state": getattr(exc, "code", "unavailable"), "reason": str(exc)}


def _run(device, action, package, apk, text):
    if action == "foreground":
        out = shell(device, "dumpsys activity activities")
        for name in ("topResumedActivity", "mResumedActivity", "ResumedActivity"):
            hit = re.search(r"\b" + name + r"\b[^\n]*?\s([\w.]+)/([\w.$]+)", out)
            if hit:
                return {"package": hit[1], "activity": hit[2]}
        raise Error("no_foreground", "没有识别到前台 Activity")
    if action == "list":
        out = shell(device, "pm list packages -3")
        return {"packages": sorted(re.findall(r"(?m)^package:([\w.]+)", out))}
    if action in ("clipboard_get", "clipboard_set"):
        writing = action == "clipboard_set"
        if writing and (text is None or "\0" in text or len(text) > 4096):
            raise Error("invalid_argument", "请提供不含 NUL 的 text，最多 4096 字")
        command = "cmd clipboard set " + shlex.quote(text) if writing else "cmd clipboard get"
        out = shell(device, command, write=writing)
        if re.match(r"(?i)\s*(unknown command|usage:|no shell command|error:|can't find service|exception)", out):
            raise Error("clipboard_unavailable", "此 Android 系统不支持 cmd clipboard 或未授权")
        return {} if writing else {"text": out.removesuffix("\n").removesuffix("\r")}
    if action == "install":
        path = Path(apk or "")
        if not path.is_absolute() or path.suffix.lower() != ".apk" or not path.is_file():
            raise Error("invalid_argument", "apk 需要本机 APK 文件的绝对路径")
        if devices.paths().isolated and not devices.paths().in_sandbox(path):
            raise Error("invalid_argument", "隔离实例只使用沙盒内的 APK")
        with path.open("rb") as source:
            size = source.seek(0, 2)
            source.seek(0)
            out = shell(device, f"pm install -r -S {size} -", apk=source, write=True, timeout=240)
    else:
        commands = {"launch": "am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p",
                    "force_stop": "am force-stop", "clear": "pm clear", "uninstall": "pm uninstall"}
        if action not in commands or not devices.PACKAGE.fullmatch(package or ""):
            raise Error("invalid_argument", "请指定有效的 action 和应用包名 package")
        out = shell(device, f"{commands[action]} {package}", write=True, timeout=45)
    if ((action in ("clear", "install", "uninstall") and "Success" not in out.splitlines())
            or re.search(r"(?im)^(error|failure|exception)", out)):
        raise Error("command_failed", out[-500:] or "Android 未确认成功")
    return {}
