"""模拟器管家的安装、卸载、体检和 MCP 登记。各个 .cmd 和中控台的插件命令都从这里进。

    install    [--root 目录] [--paths 文件] [--no-start] [--force]
    uninstall  [--root 目录] [--yes] [--remove-data] [--force]     不带 --yes 只列出要撤什么
    doctor     [--root 目录] [--json]
    mcp        register|unregister <claude|codex|agy|kimi> [--home 配置目录] ；list
    start | stop [--force]                                        给中控台用

退出码：0 成功（体检是都好），1 没成，2 用法不对。
"""
import argparse
import ctypes
import json
import os
from pathlib import Path
import sys
import tempfile
import time
import traceback

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.dont_write_bytecode = True

import doctor
import installing
import mcp_clients
from places import EXE, LEFT, Package, SetupError, find_root, installed, say, utf8_output
import procs


def from_console():
    """中控台在跑哪个动作；不是它叫起来的返回 None。"""
    return os.environ.get("AGENT_CONSOLE_ACTION") if os.environ.get("AGENT_CONSOLE_PLUGIN_DIR") else None


def installed_root(given):
    root = find_root(given, write=True)
    if not (root / EXE).is_file():
        raise SetupError(f"上次安装或卸载断在一半（{root}）。解压安装包，再跑一次 install.cmd，或用包里的 uninstall.cmd 卸完" if installed(root) else f"没装模拟器管家（找过 {root}）")
    return root


def install(options):
    package = Package.around_me()
    if not package:
        raise SetupError("这里不是安装包。解压安装包，运行里面的 install.cmd")
    page = os.environ.get("AGENT_CONSOLE_PLUGIN_DIR") if from_console() else None
    installing.install(package, options.root, options.paths, options.force, not options.no_start, page)


def uninstall(options):
    action = from_console()
    root = find_root(options.root, write=True)
    if action and not installed(root):
        say("程序早就不在了，没有要撤的")
        return 0
    removal = installing.Removal(root, options.remove_data or action and os.environ.get("AGENT_CONSOLE_KEEP_DATA") == "0")
    say("要撤掉的：" if not options.yes else "正在撤掉：")
    for line in removal.plan():
        say("  " + line)
    for line in removal.stays():
        say(LEFT + line)
    if not options.yes:
        say("\n现在什么都没动。确定要卸，加 --yes 再跑一次。")
        return 0
    removal.carry_out(options.force)
    say(f"\n卸掉了 {root}。下一次运行 adb，它会自己起一个普通的 adb 服务。")


def check(options):
    result = doctor.examine(find_root(options.root))
    if options.json:
        say(json.dumps(result, ensure_ascii=False))
    else:
        say(f"模拟器管家 {result['version'] or '（版本不明）'}，{result['installDir']}")
        for row in result["checks"]:
            say(f"{doctor.MARK[row['state']]} {row['text']}")
            if row["fix"]:
                say(f"    怎么办：{row['fix']}")
        say("都好。" if result["ok"] else "有要处理的，见上面标着「要处理」的几项。")
    return 0 if result["ok"] else 1


def clients(options):
    root = installed_root(options.root)
    if options.what == "list":
        for row in mcp_clients.recorded(root):
            say(mcp_clients.title(row))
        return 0
    if not options.client:
        raise SetupError("写明是哪一家：" + "、".join(mcp_clients.CLIENTS))
    if options.what == "register":
        return 0 if mcp_clients.register(root, options.client, options.home, say) else 1
    problems = mcp_clients.unregister(root, say, options.client, options.home)
    for line in problems:
        say(line)
    return 1 if problems else 0


def start(options):
    root = installed_root(options.root)
    if not procs.trays(root):
        procs.start_tray(root)


def stop(options):
    root = installed_root(options.root)
    if not options.force:
        procs.refuse_if_in_use(root, "等它们释放后再停")
    procs.stop_tray(root)


def wait_for_key():
    """双击打开的窗口跑完就没了，等用户看一眼。最多等两分钟，免得没人在时一直挂着。"""
    if not (sys.stdin and sys.stdin.isatty() and sys.stdout.isatty()):
        return
    pids = (ctypes.c_ulong * 8)()
    if ctypes.windll.kernel32.GetConsoleProcessList(pids, 8) > 2:       # 有别的终端程序在，不是双击开的
        return
    import msvcrt
    print("\n按任意键关闭…", flush=True)
    deadline = time.monotonic() + 120
    while not msvcrt.kbhit() and time.monotonic() < deadline:
        time.sleep(0.1)


def main(argv=None):
    utf8_output()
    parser = argparse.ArgumentParser(prog="emuwarden", description="模拟器管家的安装、卸载、体检和 MCP 登记")
    commands = parser.add_subparsers(dest="command", required=True)

    def command(name, run, **options):
        sub = commands.add_parser(name)
        sub.add_argument("--root", help="安装目录")
        sub.set_defaults(run=run)
        for flag, text in options.items():
            sub.add_argument("--" + flag.replace("_", "-"), action="store_true", help=text)
        return sub

    command("install", install, no_start="只装不启动", force="有模拟器在用也替换").add_argument("--paths", help="写成安装目录里的 paths.json")
    command("uninstall", uninstall, yes="真的卸载", remove_data="日志、记录和设置一起删", force="有模拟器在用也卸载")
    command("doctor", check, json="给程序用的格式")
    sub = command("mcp", clients)
    sub.add_argument("what", choices=["register", "unregister", "list"])
    sub.add_argument("client", nargs="?", choices=list(mcp_clients.CLIENTS))
    sub.add_argument("--home", help="这家的配置目录（装了几个账号时用）")
    command("start", start)
    command("stop", stop, force="有模拟器在用也停")
    options = parser.parse_args(argv)
    # 中控台在插件目录里运行这些命令，手动跑的也可能就在安装目录里：站在里面就删不掉它，先走开
    for name in ("root", "paths", "home"):
        if getattr(options, name, None):
            setattr(options, name, os.path.abspath(getattr(options, name)))
    os.chdir(tempfile.gettempdir())
    try:
        return options.run(options) or 0
    except SetupError as error:
        print(error, file=sys.stderr, flush=True)
    except OSError as error:
        print(f"{error.filename or ''} {error.strerror or error}".strip(), file=sys.stderr, flush=True)
    except Exception as error:      # 中控台只给用户看最后几行，所以人话放在堆栈后面
        traceback.print_exc()
        print(f"出了没料到的错（{type(error).__name__}），上面几行是给修的人看的。管家现在能不能用，运行 doctor.cmd 看", file=sys.stderr, flush=True)
    finally:
        if options.command in ("install", "uninstall", "doctor"):
            wait_for_key()
    return 1


if __name__ == "__main__":
    sys.exit(main())
