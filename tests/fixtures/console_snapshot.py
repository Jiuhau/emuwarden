"""给插件页脚本测试用：标准输入一份管家 status，输出页面要的整份数据。只有一台假的 ld:0。"""
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "emuwarden_mcp"))
import console_view


class Backend:
    def list_devices(self):
        return [{"device": "ld:0", "kind": "ld", "index": 0, "name": "甲", "running": True,
                 "serial": "127.0.0.1:5555", "pid": 2000, "adb_state": "device"}]


console_view.main(backend=Backend(), now=int(sys.argv[1]))
