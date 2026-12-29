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
MARK = {GOOD: "[正常]", BAD: "[要处理]", NOTE: "[提示]"}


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
        return BAD, "缺少安装记录，无法识别版本（2.0 及更早版本未保存安装记录）", "请使用新版安装包重新安装"
    bad, extra = differences(root, record["files"])
    if bad:
        return BAD, f"{len(bad)} 个文件缺失或被修改：{'、'.join(bad[:3])}", "用同版本安装包重新安装，修复异常文件"
    if extra:
        return NOTE, f"文件校验通过，另有 {len(extra)} 个文件：{'、'.join(extra[:3])}", ""
    return GOOD, f"版本 {record['version']}（提交 {record.get('commit', '')[:7] or '未知'}），{len(record['files'])} 个文件校验通过", ""


def check_running(root, record, status):
    if status is None:
        others = [p.path for p in procs.processes() if p.name.lower() == EXE.lower() and p.path and not same_path(p.path, root / EXE)]
        return BAD, "管家未运行" + (f"，当前运行的是另一份：{others[0]}" if others else ""), f"打开 {root / EXE}"
    if not status.get("ok"):
        return BAD, f"管家运行中，但无法获取状态：{status.get('error') or status.get('reason')}", "在托盘菜单选「退出」，再启动管家"
    if record.get("version") and status.get("version") != record["version"]:
        return BAD, f"运行中版本为 {status.get('version') or '较早'}，已安装版本为 {record['version']}", "在托盘菜单选「退出」，再启动管家"
    return GOOD, "管家运行中，版本一致", ""


def check_gateway(status):
    if not status or not status.get("ok"):
        return NOTE, "管家未运行，adb 端口未被接管", ""
    port = status.get("gateway_port")
    if not port:
        return NOTE, "已关闭 adb 网关，adb 命令不经过管家", ""
    if status.get("gateway_listening"):
        warnings = status.get("adb_port_warnings") or []
        if warnings:
            return BAD, f"网关已监听端口 {port}，但部分 adb 命令未经过管家：{warnings[0]}", "按提示修改后重启管家"
        return GOOD, f"网关已监听 adb 端口 {port}", ""
    if status.get("setup_hint"):
        return NOTE, "未找到模拟器，未接管 adb 端口", ""
    return BAD, f"网关未监听 adb 端口 {port}：{status.get('gateway_error') or '原因不明'}", "若端口被占用，先关闭占用程序。排除故障后重启管家"


def check_emulators(paths):
    found = [f"{name} {folder}" for name, folder in (("雷电", paths.ld_dir), ("MuMu", paths.mumu_dir)) if folder]
    if found:
        return GOOD, "已找到模拟器：" + "；".join(found), ""
    return BAD, "未找到雷电或 MuMu", f"请安装模拟器。自定义安装目录请填入 {paths.data_dir / 'config.json'}（写法见配置说明），再重启管家"


def check_python(root):
    why = answers_mcp(root)
    return (GOOD, "内置 Python 可正常启动 MCP 服务", "") if why is None else (
        BAD, f"MCP 服务无法启动：{why}", "使用同版本安装包重新安装")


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
            bad.append(f"{where} 原先的登记已丢失")
    rest = "。未检查：" + "、".join(missed) if missed else ""
    if bad:
        return BAD, "；".join(bad) + rest, "在对应客户端删除旧登记后运行 mcp-clients.cmd register <客户端>（自定义目录加 --home <配置目录>）"
    if good:
        return GOOD, "登记在 " + "、".join(good) + "，指向正确" + rest, ""
    return NOTE, "已检查账号均未登记 MCP" + rest, "如需开关机、独占、读屏工具，运行 mcp-clients.cmd register <客户端>"


def check_page(root, record, data_dir):
    from installing import legacy_pages
    if old := legacy_pages(data_dir):
        return BAD, f"中控台存在旧版手动复制的页面：{old[0]}", f"运行 \"{root / EXE}\" console-plugin remove 后，在中控台「插件管理」页点击「刷新」，再用「从文件安装」选择安装包"
    if not console():
        return NOTE, "未安装中控台，或尚未写入位置信息", ""
    page = console_page()
    if page is None:
        return NOTE, "无法从中控台获取插件列表", ""
    if not page:
        return NOTE, "中控台未安装模拟器页", "在中控台「插件管理」页点击「从文件安装」，选择安装包，或运行 " + console_line("plugin", "install", "<安装包 zip>")
    if page.get("version") != record.get("version"):
        return BAD, f"中控台页面版本（{page.get('version')}）与程序版本（{record.get('version') or '较早'}）不一致", "在中控台「插件管理」页用「从文件安装」选择同版本安装包，或运行 " + console_line("plugin", "install", "<安装包 zip>")
    return GOOD, f"中控台页面版本一致（{page['version']}）", ""


def check_autostart(root):
    exe = registered_exe()
    if not exe:
        return NOTE, "未开启开机自启", "在托盘右键菜单勾选「开机自动启动」"
    if same_path(exe, root / EXE):
        return GOOD, "开机自启指向当前安装", ""
    return BAD, f"开机自启指向其他位置：{exe}", "启动此目录中的管家，在托盘菜单勾选「开机自动启动」"


def examine(root):
    root = Path(root)
    if not (root / EXE).is_file():
        return {"ok": False, "version": "", "commit": "", "installDir": str(root), "checks": [
            {"id": "files", "state": BAD, "text": f"{root} 未安装模拟器管家", "fix": "请解压安装包并运行 install.cmd"}]}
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
            state, text, fix = BAD, f"检查失败：{error}", ""
        rows.append({"id": name, "state": state, "text": text, "fix": fix})
    return {"ok": all(r["state"] != BAD for r in rows), "version": record.get("version", ""), "commit": record.get("commit", ""),
            "installDir": str(root), "dataDir": str(paths.data_dir), "checks": rows}
