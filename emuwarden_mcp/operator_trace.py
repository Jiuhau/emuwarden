"""Read-only, local tool-call attribution for the EmuWarden overlay. No prompts or tool results returned."""
import json
import os
import re
import sqlite3
import sys
from collections import deque
from contextlib import closing
from datetime import datetime
from functools import lru_cache
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I 启动时脚本目录不在搜索路径里
from emuwarden_paths import current as paths


SESSION_ID = re.compile(r"[a-z0-9][a-z0-9_-]{0,127}\Z", re.I)


def registry():
    """账号登记（可选）：有就以它为准；读不到抛异常，由 locate 改按默认目录找。"""
    configured = paths().agent_registry_dir
    if not configured:
        raise LookupError("no registry")
    directory = str(configured)
    if directory not in sys.path:
        sys.path.insert(0, directory)
    import agents_registry

    return agents_registry, agents_registry.load()


def default_homes(client):
    """各家客户端默认放会话的目录。"""
    user = Path.home()
    if client == "claude":
        homes = [os.environ.get("CLAUDE_CONFIG_DIR"), user / ".claude",
                 *[d.parent for d in paths().claude_session_dirs]]
    elif client == "codex":
        homes = [os.environ.get("CODEX_HOME"), user / ".codex"]
    else:
        homes = [user / {"agy": ".gemini", "kimi": ".kimi-code"}[client]]
    return [Path(h) for h in homes if h]


def default_locate(client, sid):
    patterns = {
        "claude": ["projects/*/{sid}.jsonl"],
        "codex": ["sessions/*/*/*/*-{sid}.jsonl", "archived_sessions/*-{sid}.jsonl"],
        "agy": ["antigravity-cli/brain/{sid}/.system_generated/logs/transcript.jsonl"],
        "kimi": ["sessions/*/{sid}/agents/main/wire.jsonl"],
    }
    if client not in patterns or not SESSION_ID.match(sid or ""):
        raise LookupError("missing session")
    hits = {}
    for home in default_homes(client):
        for pattern in patterns[client]:
            for file in home.glob(pattern.format(sid=sid)):
                hits.setdefault(os.path.realpath(file).casefold(), (home, file))
    if len(hits) != 1:  # 找不到，或几个目录都有同一会话，宁可不认
        raise LookupError("missing session")
    return next(iter(hits.values()))


@lru_cache(maxsize=24)
def locate(client, sid):
    try:
        reader, data = registry()
    except Exception:
        return default_locate(client, sid)
    owner = reader.session_owner(client, sid, data=data)
    if not owner:
        raise LookupError("missing session")
    return Path(owner["home"]), Path(owner["file"])


def sources(client, sid):
    """Only follow child ids registered by this session. Never search by project or title."""
    home, root = locate(client, sid)
    if root.suffix != ".jsonl":
        raise LookupError("no transcript")
    yield root, "", 0
    if client == "codex":
        uri = (home / "state_5.sqlite").as_uri() + "?mode=ro"
        with closing(sqlite3.connect(uri, uri=True, timeout=.1)) as db:
            # A fork can include the parent's earlier calls. Ignore everything before its birth.
            sql = """WITH RECURSIVE tree(id) AS (
                     SELECT ? UNION SELECT child_thread_id FROM thread_spawn_edges JOIN tree
                     ON parent_thread_id=tree.id)
                     SELECT t.id,t.rollout_path,t.agent_path,t.agent_nickname,t.created_at_ms
                     FROM threads t JOIN tree ON tree.id=t.id WHERE t.id<>?"""
            for key, file, path, name, created in db.execute(sql, (sid, sid)):
                label = (path or "").rsplit("/", 1)[-1] or name or key[:8]
                yield Path(file), label, created or 0
    elif client == "claude":
        for file in (root.with_suffix("") / "subagents").glob("agent-*.jsonl"):
            yield file, file.stem.removeprefix("agent-")[:8], 0
    elif client == "kimi":
        for file in root.parents[1].glob("*/wire.jsonl"):
            if file != root:
                yield file, file.parent.name, 0
    elif client == "agy":
        todo, seen = [root], {sid}
        while todo:
            for meta in (todo.pop().parents[1] / "subagents").glob("*.json"):
                record = json.loads(meta.read_bytes())
                child = record.get("conversationId")
                if child != meta.stem or child in seen or not SESSION_ID.fullmatch(child):
                    continue
                seen.add(child)
                file = home / "antigravity-cli" / "brain" / child / ".system_generated/logs/transcript.jsonl"
                todo.append(file)
                yield file, child[:8], 0


def timestamp(value):
    if isinstance(value, (float, int)):
        return int(value)
    return int(datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp() * 1000)


def decode(value):
    if isinstance(value, str):
        try:
            return json.loads(value)
        except ValueError:
            pass
    return value


def calls(client, row, state):
    """Yield the actual tool request and the model/effort in force at THAT request."""
    kind = row.get("type")
    if client == "codex":
        p = row.get("payload") or {}
        if kind == "turn_context":
            state.update(model=p.get("model"), effort=p.get("effort") or p.get("reasoning_effort"),
                         turn=p.get("turn_id"), pending=0)
        elif kind == "token_usage_record":
            # Codex records the serving model immediately after each group of tool calls.
            count = state.pop("pending", 0)
            if p.get("model") and p.get("turn_id") == state.get("turn"):
                for i in range(1, min(count, len(state["events"])) + 1):
                    at, spec, _, effort = state["events"][-i]
                    state["events"][-i] = (at, spec, p["model"], effort)
        elif kind == "response_item" and p.get("type") in ("function_call", "custom_tool_call"):
            args = p.get("input") or decode(p.get("arguments"))
            yield row["timestamp"], p.get("name"), args, state.get("model"), state.get("effort")
    elif client == "claude" and kind == "assistant":
        msg = row.get("message", {})
        for part in msg.get("content", []):
            if isinstance(part, dict) and part.get("type") == "tool_use":
                yield row["timestamp"], part.get("name"), part.get("input"), msg.get("model"), row.get("perTurnEffort") or row.get("effort")
    elif client == "agy" and kind == "PLANNER_RESPONSE":
        model = row.get("model") or ""
        effort = row.get("effort")
        match = re.fullmatch(r"(.+)-(low|medium|high|xhigh|max|ultra)", model)
        if match:
            model, effort = match.groups()
        for tool in row.get("tool_calls", []):
            name, args = tool.get("name"), tool.get("args", {})
            if name == "call_mcp_tool":
                name = f"mcp__{decode(args.get('ServerName'))}__{decode(args.get('ToolName'))}"
                args = decode(args.get("Arguments"))
            elif name == "run_command":
                args = decode(args.get("CommandLine"))
            yield row["created_at"], name, args, model, effort
    elif client == "kimi":
        if kind in ("profile.bind", "config.update"):
            if "modelAlias" in row:
                state["model"] = row["modelAlias"]
            if "thinkingEffort" in row:
                state["effort"] = row["thinkingEffort"]
        elif kind == "usage.record" and row.get("model"):
            state["model"] = row["model"]
        elif kind == "context.append_loop_event" and row.get("event", {}).get("type") == "tool.call":
            ev = row["event"]
            yield row["time"], ev.get("name"), ev.get("args"), state.get("model"), state.get("effort")


def relevant(name, args):
    name = (name or "").lower()
    if name in ("mcp__emuwarden__read", "mcp__emuwarden__acquire", "emuwarden__read", "emuwarden__acquire") and isinstance(args, dict):
        return name.split("__")[-1], str(args.get("device", "")), str(args.get("task", ""))
    if name not in ("bash", "shell", "powershell", "run_command", "exec_command", "exec", "shell_command"):
        return None
    if isinstance(args, dict):
        args = args.get("CommandLine") or args.get("cmd") or args.get("command")
    if not isinstance(args, str):
        return None
    if not re.search(r"emuwarden__|adb|shell|invoke-device|input\s|screencap|dumpsys|\.(?:py|ps1|cmd|sh|js|mjs|bat)\b", args, re.I):
        return None
    return "exec", "", args[:8192]


@lru_cache(maxsize=64)
def stream(client, file):
    # Incremental, bounded history. Store tool calls only, never messages, output or reasoning.
    return {"offset": 0, "events": deque(maxlen=256)}


def events(client, file):
    state = stream(client, file)
    stat = file.stat()
    if state.get("ino") != stat.st_ino or state["offset"] > stat.st_size:
        state.clear()
        state.update(ino=stat.st_ino, offset=0, events=deque(maxlen=256))
    if state["offset"] == stat.st_size:
        return state["events"]
    with file.open("rb") as f:
        f.seek(state["offset"])
        while line := f.readline():
            if not line.endswith(b"\n"):
                break
            state["offset"] = f.tell()
            # Avoid decoding large screenshots, tool outputs and history unrelated to calls.
            if not any(k in line for k in (b'turn_context', b'token_usage_record', b'function_call"', b'custom_tool_call"', b'tool_use"',
                                           b'tool_calls"', b'tool.call"', b'usage.record', b'profile.bind', b'config.update')):
                continue
            try:
                for when, name, args, model, effort in calls(client, json.loads(line), state):
                    spec = relevant(name, args)
                    if spec:
                        state["events"].append((timestamp(when), spec, model, effort))
                        if client == "codex":
                            state["pending"] = state.get("pending", 0) + 1
            except (ValueError, TypeError, AttributeError, KeyError):
                continue
    return state["events"]


def matches(q, spec, at):
    name, device, text = spec
    op = q["op"]
    # Antigravity timestamps a block when generation starts. Other clients log at dispatch.
    window = 30000 if q["client"] == "agy" else 5000
    if name != "exec":
        return (op == name and device == q["device"] and
                (op != "acquire" or text == q["label"]) and -500 <= q["at"] - at <= window)
    script = q.get("script")
    launched = script and q.get("started") and -500 <= q["started"] - at <= window
    timely = -500 <= q["at"] - at <= window
    if not launched and not timely:
        return False
    devices = set(re.findall(r"\b(?:ld|mumu):\d+\b", text))
    if devices and q["device"] not in devices:
        return False
    serial = q.get("serial")
    if serial and re.search(r"""-s\s+['"]?(?:127\.[\d.]+:\d+|emulator-\d+)""", text) and serial not in text:
        return False
    if launched:
        if re.search(r"(?<![\w.-])" + re.escape(script) + r"(?![\w.-])", text, re.I):
            return True
    if not timely:
        return False
    if op in ("acquire", "read"):
        # Codex code mode can pass device as a variable. Require the actual tool and a distinguishing argument.
        return ("emuwarden__" + op in text and
                (q["label"] in text if op == "acquire" else q["device"] in devices))
    service = q.get("service") or ""
    if not re.match(r"^(?:shell|exec)(?:,[^:]*)?:", service):
        return False
    command = service.partition(":")[2]
    def normalize(s):
        s = re.sub(r"""['"]\s*,\s*['"]""", " ", s)
        return " ".join(re.sub(r"""\\?['"\x60]""", "", s).lower().split())
    command = normalize(command)
    # Require the actual command, including coordinates/arguments, not just a nearby AI message.
    if len(command) < 5 or not re.search(r"adb|shell|invoke-device|input\s|screencap|dumpsys", text, re.I):
        return False
    return bool(re.search(r"(?<![\w.-])" + re.escape(command) + r"(?![\w.-])", normalize(text)))


def resolve(q):
    client = q["client"]
    candidates = set()
    for file, agent, born in sources(client, q["session"]):
        # Windows may keep mtime at creation time until the AI closes its handle.
        if not file.is_file():
            continue
        for at, spec, model, effort in events(client, file):
            if at >= born and matches(q, spec, at):
                candidates.add((str(file), agent, model, effort))
    if len(candidates) != 1:
        return None
    _, agent, model, effort = candidates.pop()
    if not model or not re.fullmatch(r"[a-zA-Z0-9_.:/+-]{1,96}", str(model)):
        return None
    if not isinstance(effort, str) or not re.fullmatch(r"[a-zA-Z0-9_-]{1,16}", effort):
        effort = "档位未知"
    return {"Agent": agent[:28], "Model": model, "Effort": effort}


if __name__ == "__main__":
    for request in sys.stdin.buffer:
        try:
            answer = resolve(json.loads(request))
        except Exception:
            answer = None
        print(json.dumps(answer), flush=True)
