"""把 emuwarden 这个 MCP 登记到各家 AI、从各家撤掉。

写和删都交给各家自己的命令行；这里只读它们的配置，看登记没登记、指向对不对。Kimi 没有登记用的命令，
只给要粘贴的片段。自己登记过哪几处记在安装目录的 mcp-registrations.json，撤的时候只撤这几处，
而且内容还和当初登记的一样才撤：后来被改过的算用户的。
"""
import json
import os
from pathlib import Path
import shutil
import subprocess

from places import SetupError, home as user_home, is_under, may_write, paths_of, read_json, same_path, sandbox, write_json

NAME = "emuwarden"
FILE = "mcp-registrations.json"


def _claude_config(home):
    return (home or user_home()) / ".claude.json"


# home：装着别的账号时用它换配置目录。variable 是这家认的环境变量；没有的不支持换
CLIENTS = {
    "claude": {"title": "Claude Code", "variable": "CLAUDE_CONFIG_DIR", "config": _claude_config,
               "add": lambda c: ["mcp", "add", NAME, "-s", "user", "--", *c], "remove": ["mcp", "remove", NAME, "-s", "user"]},
    "codex": {"title": "Codex", "variable": "CODEX_HOME", "config": lambda home: (home or user_home() / ".codex") / "config.toml",
              "add": lambda c: ["mcp", "add", NAME, "--", *c], "remove": ["mcp", "remove", NAME]},
    "agy": {"title": "Antigravity（agy）", "variable": None, "config": lambda home: user_home() / ".gemini/config/mcp_config.json",
            "add": lambda c: ["mcp", "add", NAME, "--", *c], "remove": ["mcp", "remove", NAME]},
    "kimi": {"title": "Kimi", "variable": "KIMI_CODE_HOME", "config": lambda home: (home or user_home() / ".kimi-code") / "mcp.json",
             "add": None, "remove": None},
}


def command(root):
    """登记成什么：(python.exe, server.py)。"""
    return [str(Path(root) / "python-env" / "Scripts" / "python.exe"), str(Path(root) / "mcp" / "server.py")]


def _home(client, given):
    """配置目录：指定的 → 这家的环境变量 → 默认（None）。"""
    variable = CLIENTS[client]["variable"]
    if given and not variable:
        raise SetupError(f"{CLIENTS[client]['title']} 的命令行不能指定配置目录，只能登记到默认位置")
    # 测试里不认终端带的变量：那指的是真实账号
    value = given or (os.environ.get(variable) if variable and not sandbox() else None)
    return Path(os.path.abspath(value)) if value else None


def title(row):
    return CLIENTS[row["client"]]["title"] + (f"（{row['home']}）" if row.get("home") else "")


def config_file(client, home):
    return CLIENTS[client]["config"](Path(home) if home else None)


def current(client, home):
    """现在登记的 [命令, 参数…]；没登记是 None。配置读不懂就抛错，不当成没登记。"""
    file = config_file(client, home)
    if not file.is_file():
        return None
    try:
        text = file.read_text(encoding="utf-8-sig")
        if file.suffix == ".toml":
            import tomllib
            entry = tomllib.loads(text).get("mcp_servers", {}).get(NAME)
        else:
            entry = json.loads(text).get("mcpServers", {}).get(NAME) if text.strip() else None
    except (OSError, ValueError, AttributeError) as error:
        raise SetupError(f"无法解析 {file}：{error}") from None
    return None if entry is None else [str(entry.get("command", "")), *map(str, entry.get("args") or [])]


def same_command(a, b):
    """指向是不是同一份。Python 的 -u（输出不攒着）不影响，手工登记的常带。"""
    a, b = ([x for x in row or [] if x != "-u"] for row in (a, b))
    return bool(a and b) and len(a) == len(b) and all(same_path(x, y) for x, y in zip(a, b))


def snippet(client, root):
    program, server = command(root)
    if client == "codex":
        return f"[mcp_servers.{NAME}]\ncommand = '{program}'\nargs = ['{server}']"
    return json.dumps({"mcpServers": {NAME: {"command": program, "args": [server]}}}, ensure_ascii=False, indent=2)


def recorded(root):
    rows = (read_json(Path(root) / FILE) or {}).get("registrations", [])
    return [r for r in rows if isinstance(r, dict) and r.get("client") in CLIENTS and isinstance(r.get("command"), list)]


def _registry_accounts(folder):
    """账号登记模块（可选，AgentRegistryDir）里的 [(客户端, 配置目录)]。只读。"""
    import importlib.util
    spec = importlib.util.spec_from_file_location("agents_registry", Path(folder) / "agents_registry.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return [(row["client"], str(module.home(row))) for row in module.accounts()]


def places_to_look(root):
    """
    (要看的 [(客户端, 配置目录)], 没查到的说明)。各家默认位置、自己登记过的、当前终端用的账号、
    路径配置里写了会话目录的 Claude 账号，配了账号登记的再加上那里面的。配置目录 None 是默认位置。
    """
    paths, missed = paths_of(root), []
    found = [(c, None) for c in CLIENTS] + [(r["client"], r.get("home")) for r in recorded(root)]
    found += [(c, _home(c, None)) for c in CLIENTS] + [("claude", d.parent) for d in paths.claude_session_dirs]
    registry = paths.agent_registry_dir
    if registry and sandbox() and not is_under(registry, sandbox()):
        registry = None     # 测试里不看真实账号
    try:
        found += _registry_accounts(registry) if registry else []
    except Exception as error:      # 别人的模块，什么错都可能
        registry = None
        missed.append(f"无法读取账号登记（{error}）")
    if not registry:
        missed.append("其他位置的账号（未知目录，请逐个运行 mcp-clients.cmd register <客户端> --home <配置目录>；已正确的不会修改）")
    places = {}
    for client, home in found:
        if client not in CLIENTS:
            continue
        # 默认账号的目录写出来也还是默认位置；Claude 的配置这时在它外面
        if home and same_path(home, user_home() / {"claude": ".claude", "codex": ".codex", "agy": ".gemini", "kimi": ".kimi-code"}[client]):
            home = None
        if home and not CLIENTS[client]["variable"]:
            missed.append(f"{title({'client': client, 'home': home})}（未知配置路径）")
            continue
        places.setdefault((client, os.path.normcase(str(home)) if home else None), (client, str(home) if home else None))
    return list(places.values()), list(dict.fromkeys(missed))


def anywhere(root):
    """查得到的账号里，有没有哪处指向这一份。"""
    for client, home in places_to_look(root)[0]:
        try:
            if same_command(current(client, home), command(root)):
                return True
        except SetupError:
            continue
    return False


def _save(root, rows):
    write_json(Path(root) / FILE, {"registrations": rows})


def _program(client):
    """这家的命令行。测试时只在临时目录的 bin 里找，绝不碰真的。"""
    if box := sandbox():
        return shutil.which(client, path=str(box / "bin"))
    return shutil.which(client + ".exe") or shutil.which(client)


def _run(client, home, args):
    program = _program(client)
    if not program:
        raise SetupError(f"未找到 {client} 命令")
    may_write(program)
    may_write(config_file(client, home))
    env, variable = dict(os.environ), CLIENTS[client]["variable"]
    if box := sandbox():
        env["USERPROFILE"] = str(box / "user")
    if home:
        env[variable] = str(home)
    elif variable:
        env.pop(variable, None)
    try:
        done = subprocess.run([program, *args], capture_output=True, env=env, timeout=90, stdin=subprocess.DEVNULL,
                              creationflags=subprocess.CREATE_NO_WINDOW)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise SetupError(f"{client} 命令执行失败：{error}") from None
    return done.returncode, (done.stdout + done.stderr).decode("utf-8", "replace").strip()


def register(root, client, home, say):
    """登记一家。返回做成了没有（Kimi 这种只能自己粘贴的算没做成）。"""
    info, wanted = CLIENTS[client], command(root)
    home = _home(client, home)
    row = {"client": client, "home": str(home) if home else None, "command": wanted}
    where = title(row)
    found = current(client, home)
    rows = recorded(root)
    mine = next((r for r in rows if r["client"] == client and r.get("home") == row["home"]), None)
    if same_command(found, wanted):
        say(f"{where}：已登记且指向正确" + ("" if mine else "（非本工具登记，卸载时保留）"))
        return True
    if found and not (mine and same_command(found, mine["command"])):
        say(f"{where}：已存在其他 {NAME} 登记（{found[0]}），未修改。如需替换，请在该客户端删除旧登记后重新运行登记命令")
        return False
    if not info["add"] or not _program(client):
        say(f"{where}：" + ("不支持命令行登记" if not info["add"] else f"未找到 {client} 命令")
            + f"，请将以下内容加入 {config_file(client, home)}：\n{snippet(client, root)}")
        return False
    if found:       # 自己以前登记的，安装目录换过：先撤旧的，有的命令遇到同名不肯加
        _run(client, home, info["remove"])
    code, output = _run(client, home, info["add"](wanted))
    if not same_command(current(client, home), wanted):
        say(f"{where}：登记失败（退出码 {code}）：{output[-300:]}")
        return False
    _save(root, [r for r in rows if r is not mine] + [row])
    say(f"{where}：登记成功，重启窗口后生效")
    return True


def unregister(root, say, client=None, home=None):
    """撤掉自己登记过的。返回没撤成、要用户自己处理的。"""
    keep, problems = [], []
    home = str(_home(client, home)) if client and home else None
    for row in recorded(root):
        if client and row["client"] != client or home and row.get("home") != home:
            keep.append(row)
            continue
        where = title(row)
        try:
            found = current(row["client"], row.get("home"))
            if found is None:
                say(f"{where}：已无登记")
                continue
            if len(found) != len(row["command"]) or not same_command(found, row["command"]):
                say(f"{where}：登记内容已被修改，视为自定义配置，未移除")
                continue
            code, output = _run(row["client"], row.get("home"), CLIENTS[row["client"]]["remove"])
            if current(row["client"], row.get("home")) is not None:
                raise SetupError(f"退出码 {code}：{output[-200:]}")
            say(f"{where}：已移除")
        except SetupError as error:
            keep.append(row)
            problems.append(f"{where} 的 {NAME} 移除失败（{error}），请在 {config_file(row['client'], row.get('home'))} 中手动删除")
    if recorded(root):
        _save(root, keep)
    return problems
