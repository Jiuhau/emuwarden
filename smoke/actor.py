"""冒烟里的一个 AI：经安装目录里的 MCP 服务和 ADB 网关做事。由 smoke.py 启动，不单独运行。"""
import asyncio
import json
import os
from pathlib import Path
import socket
import sys
import time

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

ROLE, INSTALL, FLAGS, PORT = sys.argv[1], Path(sys.argv[2]), Path(sys.argv[3]), int(sys.argv[4])
DEVICE, SERIAL = "ld:37", "127.0.0.2:5629"
sys.stdout.reconfigure(encoding="utf-8")


def check(name, ok, detail=""):
    print(f"[{'PASS' if ok else 'FAIL'}] {ROLE.upper()} {name}" + ("" if ok else f"：{detail}"), flush=True)
    if not ok:
        sys.exit(1)


def adb(command):
    """经网关在假设备上跑一条 shell，返回 (状态, 正文)。"""
    with socket.create_connection(("127.0.0.1", PORT), timeout=15) as sock:
        stream = sock.makefile("rb")

        def send(service):
            data = service.encode()
            sock.sendall(b"%04x" % len(data) + data)
            status = stream.read(4).decode()
            if status != "OKAY":
                return status, stream.read(int(stream.read(4), 16)).decode("utf-8", "replace")
            return status, ""

        status, reason = send("host:transport:" + SERIAL)
        if status != "OKAY":
            return status, reason
        status, reason = send("shell:" + command)
        return (status, reason) if status != "OKAY" else (status, stream.read().decode("utf-8", "replace"))


def signal(name):
    (FLAGS / name).touch()


def wait_for(name, seconds=90):
    deadline = time.monotonic() + seconds
    while not (FLAGS / name).exists():
        if time.monotonic() > deadline:
            check(f"等对方 {name}", False, "超时")
        time.sleep(0.1)


async def main():
    server = StdioServerParameters(command=sys.executable, args=[str(INSTALL / "mcp/server.py")], env=dict(os.environ))
    async with stdio_client(server) as (read, write), ClientSession(read, write) as session:
        await session.initialize()

        async def tool(name, **arguments):
            return json.loads((await session.call_tool(name, arguments)).content[0].text)

        tools = {t.name for t in (await session.list_tools()).tools}
        check("MCP 接上，六个工具齐全", tools == {"status", "power", "acquire", "release", "read", "app"}, tools)
        if ROLE == "a":
            seen = await tool("status")
            check("状态里只有假模拟器", [d["device"] for d in seen["devices"]] == [DEVICE], seen)
            check("开机", (await tool("power", device=DEVICE, action="start")).get("ok"))
            got = await tool("acquire", device=DEVICE, task="冒烟领用")
            check("领用", got.get("ok"), got)
            status, body = adb("input tap 1 2")
            check("持有者经网关写入放行", status == "OKAY" and "input tap" in body, (status, body))
            signal("held")
            wait_for("blocked")
            gone = await tool("release", device=DEVICE)
            check("释放", gone.get("ok"), gone)
            signal("released")
            wait_for("finished")
            # 对方刚做过只读，算后台任务还没过期时管家不让关机，等它过期
            for _ in range(60):
                off = await tool("power", device=DEVICE, action="stop")
                if off.get("ok"):
                    break
                await asyncio.sleep(2)
            check("只读过期后关机", off.get("ok"), off)
        else:
            wait_for("held")
            status, reason = adb("input tap 3 4")
            check("别人占着时写入被拦，并说出是谁、在做什么", status == "FAIL" and "冒烟领用" in reason, (status, reason))
            status, body = adb("getprop ro.product.model")
            check("只读照常放行", status == "OKAY", (status, body))
            busy = await tool("acquire", device=DEVICE, task="冒烟抢占")
            check("别人占着时领用被拒", not busy.get("ok") and busy.get("state") == "busy", busy)
            off = await tool("power", device=DEVICE, action="stop")
            check("别人占着时不能关机", not off.get("ok"), off)
            signal("blocked")
            wait_for("released")
            status, body = adb("input tap 5 6")
            check("释放后写入放行", status == "OKAY", (status, body))
            gone = await tool("release", device=DEVICE)
            check("释放自己的隐式占用", gone.get("ok"), gone)
            signal("finished")


asyncio.run(main())
