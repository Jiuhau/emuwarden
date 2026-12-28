"""体检：只看不改。每一项是好的、要处理的，或者只是告诉你一声。"""
import json
import os
from pathlib import Path
import queue
import subprocess
import threading

import mcp_clients
from places import (EXE, RECORD, SetupError, console, console_line, console_page, differences, paths_of, read_json,
                    registered_exe, same_path)
import procs

GOOD, BAD, NOTE = "ok", "problem", "info"
MARK = {GOOD: "[好]", BAD: "[要处理]", NOTE: "[提示]"}


def answers_mcp(root, seconds=30):
    """真的起一次 server.py，按 MCP 打个招呼。返回 None 是好的，否则是原因。"""
    python, server = mcp_clients.command(root)
    if not Path(python).is_file() or not Path(server).is_file():
        return "文件不在"
    hello = {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
        "protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "emuwarden-doctor", "version": "1"}}}
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("PYTHON")} | {"PYTHONDONTWRITEBYTECODE": "1"}
    process = subprocess.Popen([python, server], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                               env=env, creationflags=procs.NO_WINDOW)
    try:
        lines = queue.Queue()
        threading.Thread(target=lambda: lines.put(process.stdout.readline()), daemon=True).start()
        process.stdin.write(json.dumps(hello).encode() + b"\n")
        process.stdin.flush()
        line = lines.get(timeout=seconds)
        if json.loads(line or b"null") and json.loads(line).get("result", {}).get("serverInfo"):
            return None
        return process.communicate(timeout=5)[1].decode("utf-8", "replace").strip()[-300:] or "没有回应"
    except queue.Empty:
        return f"{seconds} 秒没有回应"
    except (OSError, ValueError, subprocess.TimeoutExpired) as error:
        return str(error)
    finally:
        process.kill()
        process.communicate()


def check_files(root, record):
    if not record.get("files"):
        return BAD, "没有安装记录，看不出是哪一版（2.0 及更早的装法）", "用新的安装包装一遍"
    bad, extra = differences(root, record["files"])
    if bad:
        return BAD, f"{len(bad)} 个文件缺了或被改过：{'、'.join(bad[:3])}", "用同一版安装包再装一遍，只补坏的"
    if extra:
        return NOTE, f"文件都对得上，另外多出 {len(extra)} 个：{'、'.join(extra[:3])}", ""
    return GOOD, f"版本 {record['version']}（提交 {record.get('commit', '')[:7] or '未知'}），{len(record['files'])} 个文件都对得上", ""


def check_running(root, record, status):
    if status is None:
        others = [p.path for p in procs.processes() if p.name.lower() == EXE.lower() and p.path and not same_path(p.path, root / EXE)]
        return BAD, "管家没在跑" + (f"，在跑的是另一份：{others[0]}" if others else ""), f"打开 {root / EXE}"
    if not status.get("ok"):
        return BAD, f"管家在跑，但问不出状态：{status.get('error') or status.get('reason')}", "从托盘退出后重新打开"
    if record.get("version") and status.get("version") != record["version"]:
        return BAD, f"在跑的是 {status.get('version') or '更早的'} 版，装的是 {record['version']}", "从托盘退出后重新打开"
    return GOOD, "管家在跑，就是装着的这一版", ""


def check_gateway(status):
    if not status or not status.get("ok"):
        return NOTE, "管家没在跑，adb 端口没人管", ""
    port = status.get("gateway_port")
    if not port:
        return NOTE, "设置里关掉了 adb 网关，adb 命令不经过管家", ""
    if status.get("gateway_listening"):
        warnings = status.get("adb_port_warnings") or []
        if warnings:
            return BAD, f"网关接上了端口 {port}，但有些 adb 命令不经过它：{warnings[0]}", "按上面说的改，再重开管家"
        return GOOD, f"网关接上了 adb 端口 {port}", ""
    if status.get("setup_hint"):
        return NOTE, "没找到模拟器，所以没接 adb 端口", ""
    return BAD, f"网关没接上 adb 端口 {port}：{status.get('gateway_error') or '原因不明'}", "关掉占着这个端口的程序，再重开管家"


def check_emulators(paths):
    found = [f"{name} {folder}" for name, folder in (("雷电", paths.ld_dir), ("MuMu", paths.mumu_dir)) if folder]
    if found:
        return GOOD, "找到模拟器：" + "；".join(found), ""
    return BAD, "没找到雷电或 MuMu", f"装好模拟器；装在别处的，把目录写进 {paths.data_dir / 'config.json'}（写法见说明）"


def check_python(root):
    why = answers_mcp(root)
    return (GOOD, "自带的 Python 能打开 MCP 服务", "") if why is None else (
        BAD, f"MCP 服务打不开：{why}", "用同一版安装包再装一遍")


def check_registrations(root):
    wanted, recorded = mcp_clients.command(root), mcp_clients.recorded(root)
    places, missed = mcp_clients.places_to_look(root)
    good, bad = [], []
    for client, home in sorted(places, key=str):
        where = mcp_clients.title({"client": client, "home": home})
        try:
            found = mcp_clients.current(client, home)
        except SetupError as error:
            bad.append(str(error))
            continue
        if mcp_clients.same_command(found, wanted):
            good.append(where)
        elif found:
            bad.append(f"{where} 登记的是另一份（{found[0]}）")
        elif any(r["client"] == client and r.get("home") == home for r in recorded):
            bad.append(f"{where} 登记过，现在没了")
    rest = "。没查：" + "、".join(missed) if missed else ""
    if bad:
        return BAD, "；".join(bad) + rest, "在那边删掉旧的，再跑 mcp-clients.cmd register <客户端>（不在默认位置的加 --home <配置目录>）"
    if good:
        return GOOD, "登记在 " + "、".join(good) + "，指向都对" + rest, ""
    return NOTE, "查过的账号都没登记 MCP" + rest, "要用开关机、独占、读屏这几个工具，跑 mcp-clients.cmd register <客户端>"


def check_page(root, record, data_dir):
    from installing import legacy_pages
    if old := legacy_pages(data_dir):
        return BAD, f"中控台里还是以前拷进去的旧页面：{old[0]}", f"运行 {root / EXE} console-plugin remove，再到中控台的插件页装安装包"
    if not console():
        return NOTE, "没装中控台，或它还没公布自己的位置", ""
    page = console_page()
    if page is None:
        return NOTE, "中控台问不出装了哪些插件", ""
    if not page:
        return NOTE, "中控台里没装模拟器页", "在中控台的插件页选「从文件安装」，选安装包；或运行 " + console_line("plugin", "install", "<安装包 zip>")
    if page.get("version") != record.get("version"):
        return BAD, f"中控台里的页面是 {page.get('version')} 版，程序是 {record.get('version') or '更早的'} 版", "在中控台的插件页装同一版安装包；或运行 " + console_line("plugin", "install", "<安装包 zip>")
    return GOOD, f"中控台里的页面是同一版（{page['version']}）", ""


def check_autostart(root):
    exe = registered_exe()
    if not exe:
        return NOTE, "没开开机自启", "要开的话在托盘右键菜单里勾上"
    if same_path(exe, root / EXE):
        return GOOD, "开机自启指向这一份", ""
    return BAD, f"开机自启指向另一份：{exe}", "在这一份的托盘菜单里重新勾一次开机自启"


def examine(root):
    root = Path(root)
    if not (root / EXE).is_file():
        return {"ok": False, "version": "", "commit": "", "installDir": str(root), "checks": [
            {"id": "files", "state": BAD, "text": f"{root} 里没有装模拟器管家", "fix": "解压安装包，运行 install.cmd"}]}
    record = read_json(root / RECORD) or {}
    paths = paths_of(root)
    status = procs.ask(root, {"op": "status"})
    checks = [("files", lambda: check_files(root, record)), ("running", lambda: check_running(root, record, status)),
              ("gateway", lambda: check_gateway(status)), ("emulators", lambda: check_emulators(paths)),
              ("python", lambda: check_python(root)), ("mcp", lambda: check_registrations(root)),
              ("page", lambda: check_page(root, record, paths.data_dir)), ("autostart", lambda: check_autostart(root))]
    rows = []
    for name, check in checks:
        try:
            state, text, fix = check()
        except Exception as error:      # 一项查不了不耽误别的
            state, text, fix = BAD, f"这一项查不了：{error}", ""
        rows.append({"id": name, "state": state, "text": text, "fix": fix})
    return {"ok": all(r["state"] != BAD for r in rows), "version": record.get("version", ""), "commit": record.get("commit", ""),
            "installDir": str(root), "dataDir": str(paths.data_dir), "checks": rows}
