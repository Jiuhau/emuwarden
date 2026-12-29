"""Offline contract checks for EmuWarden v2 6-tool MCP control layer."""
import asyncio
from pathlib import Path
import sys
import unittest

SOURCES = Path(__file__).resolve().parents[1] / "emuwarden_mcp"
sys.path.insert(0, str(SOURCES))

from control import Control
from lease_pipe import PipeError


class Tray:
    def __init__(self):
        self.calls = []
        self.busy = False

    def __call__(self, packet, timeout=15):
        self.calls.append(packet.copy())
        op = packet["op"]
        if op == "status":
            return {
                "ok": True,
                "gateway_port": 5037,
                "upstream_port": 15037,
                "devices": [{"device": "ld:1", "state": "available"}],
            }
        if op == "power":
            return {"ok": True, "state": "started" if packet["action"] == "start" else "stopped", "device": packet["device"]}
        if op == "acquire":
            if self.busy:
                return {"ok": False, "state": "busy", "reason": "当前由 Codex·测试 占用"}
            return {"ok": True, "state": "acquired", "device": packet["device"], "lease": packet["device"] + "/tok123456", "token": "tok123456", "running": True}
        if op == "release":
            return {"ok": True, "state": "released", "device": packet.get("device"), "outcome": "closed" if packet.get("close") else "left_running"}
        if op == "read_begin":
            return {"ok": True, "state": "authorized", "token": "rtok1"}
        if op == "read_end":
            return {"ok": True, "state": "ended"}
        raise AssertionError(op)


class Backend:
    def __init__(self):
        self.reads = []

    def list_devices(self):
        return [{"device": "ld:1", "running": True, "serial": "127.0.0.2:5557"}]

    def read_screen(self, device, mode="text", filter=None, crop=None):
        self.reads.append((device, mode, filter, crop))
        elems = [{"text": "确认按钮", "x": 100, "y": 200}] if not filter or filter == "确认" else []
        res = {"device": device, "width": 960, "height": 540, "elements": elems}
        if mode in ("image", "both"):
            res["image_base64"] = "AAAA"
            res["mime_type"] = "image/jpeg"
        return res


class ControlV2Test(unittest.TestCase):
    def setUp(self):
        self.tray = Tray()
        self.backend = Backend()
        self.ops = Control(self.tray, self.backend)

    def test_status_and_power(self):
        st = self.ops.status("ld:1")
        self.assertTrue(st["ok"])
        self.assertEqual(st["gateway_port"], 5037)
        self.assertEqual(st["devices"][0]["ownership"]["state"], "available")

        p = self.ops.power("ld:1", "start")
        self.assertTrue(p["ok"])
        self.assertEqual(p["state"], "started")

    def test_acquire_with_optional_request_id_and_update_priority(self):
        res = self.ops.acquire("ld:1", "游戏更新", priority="update")
        self.assertTrue(res["ok"])
        self.assertEqual(self.tray.calls[-1]["priority"], "update")
        self.assertTrue(self.tray.calls[-1]["request_id"])

        rel = self.ops.release(lease=res["lease"], close=True)
        self.assertTrue(rel["ok"])
        self.assertEqual(rel["outcome"], "closed")

    def test_read_both_crop_and_wait_for(self):
        r = self.ops.read("ld:1", mode="both", crop=[10, 20, 200, 100])
        self.assertTrue(r["ok"])
        self.assertIn("image_base64", r["result"])
        self.assertEqual(self.backend.reads[-1], ("ld:1", "both", None, [10, 20, 200, 100]))
        self.assertEqual([c["op"] for c in self.tray.calls], ["read_begin", "read_end"])

        self.tray.calls.clear()
        w = self.ops.read("ld:1", mode="text", wait_for="确认", timeout=2)
        self.assertTrue(w["ok"])
        self.assertEqual(w["state"], "matched")

    def test_read_passes_through_the_memory_hint(self):
        def tray(packet, timeout=15):
            if packet["op"] == "read_begin":
                return {"ok": True, "state": "authorized", "token": "rtok1", "memory_hint": "ld:1 内存已到 6.2GB"}
            return self.tray(packet)

        hinted = Control(tray, self.backend).read("ld:1")
        self.assertEqual(hinted["memory_hint"], "ld:1 内存已到 6.2GB")
        self.assertNotIn("memory_hint", self.ops.read("ld:1"))   # 没超线就不加字段

    def test_read_marks_whether_the_frame_came_from_the_vendor_interface(self):
        """走 ADB 通道的雷电截图可能被网关换成 ldopengl 取的帧，来源要标明，不能只说 adb。"""

        def run(backend_name, vendor_frames):
            def tray(packet, timeout=15):
                if packet["op"] == "read_end":
                    answer = {"ok": True, "state": "ended"}
                    if vendor_frames is not None:
                        answer["vendor_frames"] = vendor_frames
                    return answer
                return self.tray(packet)

            backend = Backend()
            inner = backend.read_screen

            def read_screen(*a, **kw):
                return {**inner(*a, **kw), "backend": backend_name}

            backend.read_screen = read_screen
            return Control(tray, backend).read("ld:1")["result"]

        self.assertEqual(run("adb", 3)["frame_source"], "ldopengl")
        self.assertEqual(run("adb", 0)["frame_source"], "device")
        self.assertNotIn("frame_source", run("window", 3))   # 本来就是厂商接口那条路，不用再标
        self.assertNotIn("frame_source", run("adb", None))   # 老管家没报这个数就不猜

    def test_status_carries_a_few_recent_events_only_when_there_are_any(self):
        self.assertNotIn("recent_events", self.ops.status())
        events = [{"kind": "block", "text": str(i)} for i in range(20)]
        ops = Control(lambda packet, timeout=15: {"ok": True, "devices": [], "recent_events": events}, self.backend)
        self.assertEqual([e["text"] for e in ops.status()["recent_events"]], ["0", "1", "2", "3", "4"])

    def test_read_end_is_sent_again_when_the_pipe_fails(self):
        ends = []

        def flaky(packet, timeout=15):
            if packet["op"] == "read_end":
                ends.append(packet["token"])
                if len(ends) == 1:
                    raise PipeError("忙")
            return self.tray(packet)

        self.assertTrue(Control(flaky, self.backend).read("ld:1")["ok"])
        self.assertEqual(ends, ["rtok1", "rtok1"])

    def test_native_sdk_exposes_6_v2_tools(self):
        import json
        import shutil
        import tempfile
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client

        async def handshake(box):
            source = shutil.copytree(SOURCES, box / "app/mcp")
            (box / "app/paths.json").write_text(json.dumps({
                "Instance": "sdk-" + box.name, "TestEmulatorProcess": "FakeAndroid",
                "Sandbox": str(box), "DataDir": str(box / "data")}))
            (box / "data").mkdir()
            (box / "data/config.json").write_text(json.dumps({
                "GatewayPort": 23001, "UpstreamPort": 23002, "WebPort": 23003}))
            params = StdioServerParameters(command=sys.executable, args=["-B", str(source / "server.py")],
                                           env={"EMUWARDEN_SANDBOX": str(box)})
            async with stdio_client(params) as (rx, tx), ClientSession(rx, tx) as session:
                await session.initialize()
                return await session.list_tools()

        with tempfile.TemporaryDirectory() as tmp:
            tools = {t.name: t.inputSchema for t in asyncio.run(handshake(Path(tmp))).tools}
        self.assertEqual(set(tools), {"status", "power", "acquire", "release", "read", "app"})
        self.assertIn("ui_tree", tools["read"]["properties"]["mode"]["enum"])
        self.assertEqual(len(tools["app"]["properties"]["action"]["enum"]), 9)


if __name__ == "__main__":
    unittest.main()
