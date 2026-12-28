"""安装、登记这类测试共用的临时环境：固定位置全改到临时目录，客户端命令和中控台都是假的。"""
import hashlib
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "setup"))

# 学各家命令行的脾气：Claude 遇到同名不肯加，另两家直接覆盖；配置写在各自真实的位置和格式里
FAKE_CLIENT = r'''
import json, os, sys
from pathlib import Path
who, args, home = sys.argv[1], sys.argv[2:], Path(os.environ["USERPROFILE"])
with (Path(__file__).parent / "calls.txt").open("a", encoding="utf-8") as log:
    log.write(json.dumps([who, *args]) + "\n")
if who == "claude":
    base = os.environ.get("CLAUDE_CONFIG_DIR"); file = (Path(base) if base else home) / ".claude.json"
elif who == "codex":
    file = Path(os.environ.get("CODEX_HOME") or home / ".codex") / "config.toml"
else:
    file = home / ".gemini/config/mcp_config.json"
file.parent.mkdir(parents=True, exist_ok=True)
if who == "codex":
    import tomllib
    data = tomllib.loads(file.read_text("utf-8")) if file.is_file() else {}
    servers = data.setdefault("mcp_servers", {})
else:
    data = json.loads(file.read_text("utf-8")) if file.is_file() else {}
    servers = data.setdefault("mcpServers", {})
if args[1] == "add":
    if who == "claude" and args[2] in servers:
        sys.exit("already exists")
    command = args[args.index("--") + 1:]
    servers[args[2]] = {"command": command[0], "args": command[1:]}
elif servers.pop(args[2], None) is None:
    sys.exit("not found")
if who == "codex":
    file.write_text("".join(f"[mcp_servers.{n}]\ncommand = '{s['command']}'\nargs = {json.dumps(s['args'])}\n" for n, s in servers.items()), "utf-8")
else:
    file.write_text(json.dumps(data), "utf-8")
'''


class Sandboxed(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="emuwarden-test-", ignore_cleanup_errors=True)
        self.addCleanup(temp.cleanup)
        self.box = Path(os.path.realpath(temp.name))
        environment = patch.dict(os.environ, {"EMUWARDEN_SANDBOX": str(self.box)})
        environment.start()
        self.addCleanup(environment.stop)
        os.environ.pop("AGENT_CONSOLE_PLUGIN_DIR", None)
        self.local, self.user = self.box / "user/AppData/Local", self.box / "user"
        self.local.mkdir(parents=True)
        self.said = []
        self.addCleanup(os.chdir, os.getcwd())      # 装卸命令会换当前目录；先换回来，临时目录才删得掉

    def say(self, text=""):
        self.said.append(str(text))

    @property
    def output(self):
        return "\n".join(self.said)

    def patch(self, *args, **options):
        patcher = patch.object(*args, **options)
        self.addCleanup(patcher.stop)
        return patcher.start()

    def fake_clients(self, *names):
        folder = self.box / "bin"
        folder.mkdir()
        (folder / "fake.py").write_text(FAKE_CLIENT, encoding="utf-8")
        for name in names:
            (folder / f"{name}.cmd").write_text(f'@"{sys.executable}" -I "%~dp0fake.py" {name} %*\n', encoding="utf-8")

    def calls(self):
        file = self.box / "bin/calls.txt"
        return [json.loads(line) for line in file.read_text("utf-8").splitlines()] if file.is_file() else []

    def fake_console(self, plugins):
        folder = self.local / "AgentConsole"
        folder.mkdir()
        (folder / "cli.py").write_text("import json, sys\n"
                                       f"print(json.dumps({{'ok': True, 'plugins': {plugins!r}}}) if sys.argv[1:] == ['plugin', 'list', '--json'] else '')\n", "utf-8")
        (folder / "location.json").write_text(json.dumps({"cli": [sys.executable, str(folder / "cli.py")]}), "utf-8")

    def package(self, version, name=None, **files):
        """解开的安装包。files 里的双下划线当路径分隔，值是内容，None 是不要这个文件。"""
        root = self.box / (name or "package-" + version)
        content = {"app/EmuWarden.exe": "exe " + version, "app/mcp/server.py": "server " + version, "app/mcp/lease_pipe.py": "same",
                   "app/python-env/Scripts/python.exe": "python", "app/python-env/Scripts/Lib/a.py": "lib",
                   "app/setup/main.py": "setup", "app/uninstall.cmd": "cmd", "plugin.json": "{}"}
        content |= {k.replace("__", "/"): v for k, v in files.items()}
        digests = {}
        for rel, text in content.items():
            if text is not None:
                (root / rel).parent.mkdir(parents=True, exist_ok=True)
                (root / rel).write_text(text, encoding="utf-8", newline="")
                digests[rel] = hashlib.sha256(text.encode()).hexdigest()
        (root / "manifest.json").write_text(json.dumps({"version": version, "commit": "c" * 40, "files": digests}), "utf-8")
        return root
