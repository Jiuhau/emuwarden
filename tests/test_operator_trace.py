"""Offline fixtures matching the four native session layouts."""
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "emuwarden_mcp"))
import operator_trace as trace


def append(path, *records):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a", encoding="utf8") as out:
        for record in records:
            out.write(json.dumps(record) + "\n")


def codex(at, model="gpt-6.2-sol", effort="medium", command="adb -s emulator-5554 shell input tap 31 72"):
    return (dict(type="turn_context", payload=dict(model=model, effort=effort)),
            dict(type="response_item", timestamp=at, payload=dict(type="custom_tool_call", name="exec", input=command)))


class SessionLocation(unittest.TestCase):
    """账号登记可选：读得到以它为准，读不到按各家默认目录找。"""

    LAYOUT = {
        "claude": ".claude/projects/p/{sid}.jsonl",
        "codex": ".codex/sessions/2026/01/02/rollout-{sid}.jsonl",
        "agy": ".gemini/antigravity-cli/brain/{sid}/.system_generated/logs/transcript.jsonl",
        "kimi": ".kimi-code/sessions/w/{sid}/agents/main/wire.jsonl",
    }

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.user = Path(temp.name)
        for item in (
            patch.object(trace.Path, "home", return_value=self.user),
            patch.dict(trace.os.environ, {"CLAUDE_CONFIG_DIR": "", "CODEX_HOME": ""}),
            patch.object(trace, "paths", return_value=SimpleNamespace(claude_session_dirs=[])),
        ):
            item.start()
            self.addCleanup(item.stop)
        trace.locate.cache_clear()
        self.addCleanup(trace.locate.cache_clear)

    def test_without_registry_each_client_uses_its_default_home(self):
        with patch.object(trace, "registry", side_effect=ImportError):
            for client, layout in self.LAYOUT.items():
                with self.subTest(client=client):
                    file = self.user / layout.format(sid="s1")
                    append(file, {})
                    home, found = trace.locate(client, "s1")
                    self.assertEqual((home.name, found), (layout.split("/")[0], file))
                    with self.assertRaises(LookupError):
                        trace.locate(client, "nope")
                    with self.assertRaises(LookupError):
                        trace.locate(client, "../s1")

    def test_readable_registry_stays_authoritative(self):
        append(self.user / self.LAYOUT["claude"].format(sid="s2"), {})
        owner = {"home": "R:/home", "file": "R:/home/s2.jsonl"}
        reader = SimpleNamespace(session_owner=lambda client, sid, data: owner if sid == "known" else None)
        with patch.object(trace, "registry", return_value=(reader, {})):
            self.assertEqual(trace.locate("claude", "known"), (Path("R:/home"), Path("R:/home/s2.jsonl")))
            with self.assertRaises(LookupError):
                trace.locate("claude", "s2")


class Attribution(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.home = Path(temp.name)
        self.main = self.home / "agents/main/wire.jsonl"
        self.main.parent.mkdir(parents=True)
        self.main.touch()
        locator = patch.object(trace, "locate", return_value=(self.home, self.main))
        locator.start()
        self.addCleanup(locator.stop)
        self.q = dict(device="ld:0", serial="emulator-5554", at=100000, session="root",
                      op="adb", service="shell,v2,raw:input tap 31 72")

    def resolve(self, client, **extra):
        return trace.resolve(dict(self.q, client=client) | extra)

    def codex_child(self):
        child = self.home / "child.jsonl"
        db = sqlite3.connect(self.home / "state_5.sqlite")
        db.executescript("""
            CREATE TABLE thread_spawn_edges(parent_thread_id, child_thread_id);
            CREATE TABLE threads(id,rollout_path,agent_path,agent_nickname,created_at_ms);
            INSERT INTO thread_spawn_edges VALUES ('root','child');
        """)
        db.execute("INSERT INTO threads VALUES ('child',?,'/root/tester','Nickname',95000)", (str(child),))
        db.commit()
        db.close()
        return child

    def test_codex_fork_history_and_change_of_model(self):
        child = self.codex_child()
        append(child, *codex(94000))
        self.assertIsNone(self.resolve("codex", at=94050))
        append(child, *codex(99990))
        self.assertEqual(self.resolve("codex"), dict(Agent="tester", Model="gpt-6.2-sol", Effort="medium"))
        append(self.main, *codex(109000, "gpt-6.3-astra", "high"))
        self.assertEqual(self.resolve("codex", at=109500), dict(Agent="", Model="gpt-6.3-astra", Effort="high"))
        self.assertEqual(self.resolve("codex")["Agent"], "tester")

    def test_two_agents_same_action_unknown(self):
        child = self.codex_child()
        append(child, *codex(99800))
        append(self.main, *codex(99990))
        self.assertIsNone(self.resolve("codex"))

    def test_codex_usage_overrides_turn_model(self):
        self.codex_child()
        append(self.main, *codex(99900), dict(type="token_usage_record", payload=dict(model="serving-model")))
        self.assertEqual(self.resolve("codex")["Model"], "serving-model")

    def test_agy_escaped_python_command_and_numeric_boundary(self):
        line = json.dumps('subprocess.run([adb, "shell", "input", "tap", "31", "72"])')
        append(self.main, dict(type="PLANNER_RESPONSE", model="gemini-4-neon-xhigh", created_at=94000,
                               tool_calls=[dict(name="run_command", args=dict(CommandLine=line))]))
        self.assertEqual(self.resolve("agy")["Effort"], "xhigh")
        self.assertIsNone(self.resolve("agy", service="shell:input tap 31 7"))

    def test_codex_device_action_and_timestamp_must_match(self):
        self.codex_child()
        append(self.main, *codex(99800))
        for change in (dict(serial="emulator-5556"), dict(at=120000), dict(service="shell:input tap 31 7"),
                       dict(service="shell:input tap 31 73"), dict(service="shell:")):
            self.assertIsNone(self.resolve("codex", **change))

    def test_codex_acquire_code_mode(self):
        self.codex_child()
        append(self.main, *codex(99800, command='tools.mcp__emuwarden__acquire({device:"ld:0",task:"复现"})'))
        self.assertEqual(self.resolve("codex", op="acquire", label="复现")["Effort"], "medium")
        self.assertIsNone(self.resolve("codex", op="acquire", label="别的任务"))

    def test_claude_agent_real_tool_use_only(self):
        child = self.main.with_suffix("") / "subagents/agent-123456789.jsonl"
        tool = dict(type="tool_use", name="mcp__emuwarden__acquire", input=dict(device="ld:0", task="领机"))
        append(self.main, dict(type="user", message=dict(content=[tool])))
        append(child, dict(type="assistant", timestamp=99900, effort="high", perTurnEffort="medium",
                           message=dict(model="claude-sonnet-5-5", content=[tool])))
        self.assertEqual(self.resolve("claude", op="acquire", label="领机"),
                         dict(Agent="12345678", Model="claude-sonnet-5-5", Effort="medium"))
        self.assertIsNone(self.resolve("claude", op="acquire", label="领机", device="ld:1"))

    def test_agy_follows_subagent_actual_model_not_requested_alias(self):
        meta = self.main.parents[1] / "subagents/sub.json"
        append(meta, dict(conversationId="sub", subagentDescriptor=dict(typeName="flash")))
        child = self.home / "antigravity-cli/brain/sub/.system_generated/logs/transcript.jsonl"
        append(child, dict(type="PLANNER_RESPONSE", model="gemini-4-hydrogen-tiered-high", created_at=92800,
                           tool_calls=[dict(name="call_mcp_tool", args=dict(
                               ServerName='"emuwarden"', ToolName='"read"', Arguments='{"device":"ld:0"}'))]))
        self.assertEqual(self.resolve("agy", op="read"),
                         dict(Agent="sub", Model="gemini-4-hydrogen-tiered", Effort="high"))

    def test_kimi_subagent_usage_and_delayed_record(self):
        child = self.main.parents[1] / "agent-2/wire.jsonl"
        append(child, dict(type="profile.bind", thinkingEffort="high", modelAlias="alias"),
               dict(type="usage.record", model="kimi-code/k3"))
        self.assertIsNone(self.resolve("kimi"))
        append(child, dict(type="context.append_loop_event", time=99800, event=dict(type="tool.call", name="Bash",
                           args=dict(command="adb shell input tap 31 72"))))
        self.assertEqual(self.resolve("kimi"), dict(Agent="agent-2", Model="kimi-code/k3", Effort="high"))

    def test_script_start_and_missing_effort(self):
        append(self.main, dict(type="assistant", timestamp=10000, message=dict(model="claude-sonnet-5-5",
               content=[dict(type="tool_use", name="Bash", input=dict(command="python smoke.py"))])))
        self.assertIsNone(self.resolve("claude", script="smoke.py", started=20000))
        self.assertEqual(self.resolve("claude", script="smoke.py", started=10001)["Effort"], "档位未知")
