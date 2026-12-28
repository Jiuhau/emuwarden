"""装、升级、退回、卸载。源码装和拿包装走的都是这里。

换文件的办法：新文件先全放进安装目录里的 .new 并核对，再把旧的挪进 .old、新的挪出来。.old 里有一份记账，
中途失败、断电或被关掉，下一次照着它换回去；记账一删就算装成了。
"""
from contextlib import contextmanager
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time

import mcp_clients
from places import (EXE, GONE, MANIFEST, OLD, RECORD, SetupError, LEFT, NEXT, PAGE_ID, console, console_line, console_page, differences, file_hash,
                    find_root, forget_registered_exe, installed, location_file, may_write, emuwarden_paths, paths_of, program, read_json, registered_exe, remove,
                    same_path, say, state_dir, write_json)
import procs

NEW, TRASH = ".new", ".discarded"       # TRASH：换回上一版时，挪开的新版
JOURNAL = "journal.json"
DATA_FILES = ("logs", "cache", "leases-v1", "claims.json", "config.json", "console-plugin.json", "launches.json",
              "settings.ini", "state-v2.json", "web-api.json", "web-api-token", "events.jsonl", "events.alive")


@contextmanager
def only_one():
    """同一时刻只有一个安装或卸载在动。"""
    import msvcrt
    file = may_write(state_dir() / "setup.lock")
    file.parent.mkdir(parents=True, exist_ok=True)
    with file.open("a+b") as lock:
        lock.seek(0)
        try:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError:
            raise SetupError("另一个安装或卸载正在进行，等它结束再来") from None
        try:
            yield
        finally:
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)
    try:
        file.unlink()
    except OSError:
        pass        # 别的安装刚好接上在用，它用完会删


def move(source, target, root, seconds=8):
    """改名。刚关掉的程序和杀毒软件会让文件再占一小会儿，等一等；一直占着就说清是谁。"""
    may_write(Path(source).parent)
    may_write(Path(target).parent)
    deadline = time.monotonic() + seconds
    while True:
        try:
            os.rename(source, target)
            return
        except PermissionError as error:
            if time.monotonic() > deadline:
                rows = procs.processes()
                servers, others = procs.holders(root, rows)
                who = [procs.describe(p, rows) for p in (*servers, *others, *procs.trays(root))]
                raise SetupError(f"{source} 被占着，换不了。" + (
                    "占着它的是：\n" + "\n".join("  " + w for w in who) if who else
                    "没认出是谁：看看有没有终端或资源管理器窗口开在这个文件夹里，关掉再来")) from error
        time.sleep(0.3)


# ---------- 换文件 ----------
def unfinished(root):
    """
    上次换到一半留下的记账；没有要退的返回 None。读不懂就停下：.old 里是上一版唯一的一份，不能当没这回事删掉。
    """
    file = Path(root) / OLD / JOURNAL
    if not os.path.lexists(file):
        return None
    journal = read_json(file) or {}
    names, had = journal.get("names"), journal.get("had")
    if not (isinstance(names, list) and isinstance(had, list) and all(isinstance(n, str) for n in names + had)):
        raise SetupError(f"上次安装断在一半，记着换到哪一步的文件坏了：{file}\n没有动任何文件。上一版换下来的都在 {file.parent}："
                         f"退出管家，把里面除了 {JOURNAL} 的东西挪回 {root}，盖掉同名的，再删掉 {OLD}，重新来一次")
    return journal


def undo(root):
    """
    照记账换回上一版。没有记账就没有要退的。可以重复跑。新版的先整个挪开、最后再删：
    边删边换的话，有文件被占着就会剩半套。
    """
    root = Path(root)
    journal = unfinished(root)
    if not journal:
        remove(root / OLD)
        return False
    remove(root / TRASH)
    (root / TRASH).mkdir()
    for name in reversed(journal["names"]):
        kept = os.path.lexists(root / OLD / name)
        if (kept or name not in journal["had"]) and os.path.lexists(root / name):
            move(root / name, root / TRASH / name, root)
        if kept:
            move(root / OLD / name, root / name, root)
    (root / OLD / JOURNAL).unlink()
    for folder in (OLD, TRASH):
        try:
            remove(root / folder)
        except OSError:
            pass        # 已经换回去了，剩下的下次再删
    return True


def recover(root, force, hint):
    """上次断在一半的先换回去。那一版可能还在跑：先查没人在用、停管家、放开 Python，再动文件。返回停没停管家。"""
    if not unfinished(root):
        remove(root / OLD)
        return False
    if not force:
        procs.refuse_if_in_use(root, hint)
    stopped = procs.stop_tray(root)
    try:
        procs.free_python(root, say)
    except BaseException:
        if stopped:
            procs.start_tray(root)
        raise
    try:
        undo(root)
    except BaseException:
        say("还没换回原来那一版，管家先停着。处理好以后重跑一次，会接着换")
        raise
    say("上次没装完，已经先换回原来那一版")
    return stopped


def swap(root, names):
    root = may_write(root)
    (root / OLD).mkdir()
    write_json(root / OLD / JOURNAL, {"names": names, "had": [n for n in names if os.path.lexists(root / n)]})
    for name in names:
        if os.path.lexists(root / name):
            move(root / name, root / OLD / name, root)
        if os.path.lexists(root / NEW / name):      # 新版不要了的只挪走
            move(root / NEW / name, root / name, root)


def copy_in(package, names, target):
    may_write(target)
    for rel, digest in package.files.items():
        if rel.split("/")[0] in names:
            to = target / rel
            to.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(package.app / rel, to)
            if file_hash(to) != digest:
                raise SetupError(f"安装包里的 {rel} 和清单对不上，包坏了。重新下载、解压再来")


def try_python(python, modules):
    """用这份 Python 载入一遍 MCP 服务，缺依赖当场就知道。"""
    done = subprocess.run([str(python), "-I", "-c", "import sys; sys.path.insert(0,sys.argv[1]); import server,lease_pipe,devices",
                           str(modules)], capture_output=True, timeout=180, creationflags=procs.NO_WINDOW, stdin=subprocess.DEVNULL)
    if done.returncode:
        raise SetupError("包里的 Python 载入不了 MCP 服务：" + done.stderr.decode("utf-8", "replace").strip()[-600:])


def note_location(root, version, commit):
    write_json(location_file(), {"version": version, "commit": commit, "installDir": str(root),
                                 "dataDir": str(paths_of(root).data_dir)})


# ---------- 安装 ----------
FORCE_HINT = "等它们释放后再来，或加 --force 强行替换（对方会断一下；带的 Python 变了的话，用 acquire 占着的约 45 秒后会丢）"


def install(package, root=None, paths_file=None, force=False, start=True, page_folder=None):
    root = may_write(find_root(root, write=True))
    if paths_file:
        paths_file = Path(paths_file).resolve()
        try:
            emuwarden_paths.read_paths(paths_file)
        except (OSError, ValueError, emuwarden_paths.IsolationError) as error:
            raise SetupError(f"路径配置 {paths_file} 不能用：{error}") from None
        if same_path(paths_file, root / "paths.json"):
            paths_file = None
    if not paths_file:
        paths_of(root)      # 原来那份写错了的话，趁什么都没动先说
    with only_one():
        root.mkdir(parents=True, exist_ok=True)
        stopped = recover(root, force, FORCE_HINT)
        try:
            for leftover in (NEW, TRASH, GONE):
                remove(root / leftover)
            record = read_json(root / RECORD) or {}
            changed = [top for top in package.tops if any(differences(root, package.files, top))]
            stale = sorted({n.split("/")[0] for n in record.get("files", {})} - set(package.tops))
            if not changed and not stale and not paths_file and record.get("version") == package.version:
                say(f"已经装着 {package.version}，文件都对得上：{root}")
                _launch(root, package.version, start)
            else:
                _replace(package, root, changed, stale, paths_file, force, start)
        except BaseException:
            if stopped and os.path.lexists(root / OLD / JOURNAL):
                say(f"新旧两版的文件还混着，管家先停着，不要手动打开 {EXE}。按上面说的处理好，再跑一次 install.cmd，会先换回原来那一版")
            elif stopped and (root / EXE).is_file() and not procs.trays(root):
                procs.start_tray(root)
                say("原来那一版已经重新打开")
            raise
        note_location(root, package.version, package.commit)
        if page_folder:
            link_page(root, page_folder)
    what_next(root, package.version, bool(page_folder))
    return root


def _launch(root, version, start):
    if start and not procs.trays(root):
        procs.start_tray(root)
        procs.wait_ready(root, version)
        say("管家已经打开")


def _replace(package, root, changed, stale, paths_file, force, start):
    fresh = root / NEW
    try:
        copy_in(package, changed, fresh)
        pick = lambda name: (fresh if name in changed else root) / name
        try_python(pick("python-env") / "Scripts" / "python.exe", pick("mcp"))
        if paths_file:
            shutil.copyfile(paths_file, fresh / "paths.json")
        fresh.mkdir(exist_ok=True)
        write_json(fresh / RECORD, {"version": package.version, "commit": package.commit,
                                    "installedAt": time.strftime("%Y-%m-%d %H:%M:%S"), "files": package.files})
        if force:
            say("[!] 没查有没有人在用：换文件期间别人占着的设备会断一下，占用登记靠状态文件恢复")
            if "python-env" in changed:
                say("[!] 这次带的 Python 变了，AI 客户端开着的 emuwarden 工具会被关掉：用 acquire 占着的，约 45 秒后就放开了，要重新领")
        else:
            procs.refuse_if_in_use(root, FORCE_HINT)
        was_running = False
        try:
            was_running = procs.stop_tray(root)
            if "python-env" in changed:
                procs.free_python(root, say)
            swap(root, [*changed, *stale, *(["paths.json"] if paths_file else []), RECORD])
            if start:
                procs.start_tray(root)
                procs.wait_ready(root, package.version)
        except BaseException as error:
            _go_back(root, was_running, error)
            raise
        (root / OLD / JOURNAL).unlink()     # 到这里才算装成
    finally:
        remove(fresh)
    try:
        remove(root / OLD)
    except OSError:
        say(f"上一版的文件还占着，没删完：{root / OLD}（下次安装时会接着删）")
    say(f"模拟器管家 {package.version} 装好了：{root}" + ("" if start else f"（没有启动，运行 {root / EXE} 打开）"))
    if start and (hint := (procs.ask(root, {"op": "status"}) or {}).get("setup_hint")):
        say(NEXT + hint)


def _go_back(root, was_running, error):
    say(f"没装成：{error}")
    try:
        procs.stop_tray(root, force=True)
        undone = undo(root)
        say("已经换回上一版" if undone else "原来的文件没动过")
    except (OSError, SetupError) as second:
        say(f"换回上一版时又出错：{second}。旧文件都在 {root / OLD}，处理好后重跑一次安装会接着换回")
        return
    if was_running and (root / EXE).is_file():
        procs.start_tray(root)
        say("上一版已经重新打开")


# ---------- 中控台里的那一页 ----------
def link_page(root, folder):
    may_write(folder)
    done = subprocess.run([program(root), "console-plugin", "link", "--dir", str(folder)], capture_output=True, timeout=60,
                          creationflags=procs.NO_WINDOW, stdin=subprocess.DEVNULL)
    if done.returncode:
        raise SetupError("中控台的页面没接上：" + done.stdout.decode("utf-8", "replace").strip()[-300:])


def what_next(root, version, from_console):
    """装完还要用户接着做的事，一行一件。"""
    if old := legacy_pages(paths_of(root).data_dir):
        say(f"{NEXT}中控台里还有以前拷进去的旧页面（{old[0]}）。先运行 \"{root / EXE}\" console-plugin remove 清掉，再在中控台的插件页装这个安装包")
    elif not from_console and console():
        page = console_page()
        if page is not None and page.get("version") != version:
            say(NEXT + (f"中控台里的页面还是 {page['version']} 版，" if page else "要在中控台里看模拟器，")
                + "在中控台的插件页选「从文件安装」，选这个安装包；或运行 " + console_line("plugin", "install", "<安装包 zip>"))
    if not mcp_clients.anywhere(root):
        say(f"{NEXT}要让 AI 用开关机、独占、读屏这几个工具，把 MCP 登记给它：运行 \"{root / 'mcp-clients.cmd'}\" register claude"
            "（或 codex、agy、kimi）。只用 adb 的不用登记")


# ---------- 卸载 ----------
def data_items(data_dir):
    data_dir = Path(data_dir)
    if not data_dir.is_dir():
        return []
    return [p for p in sorted(data_dir.iterdir())
            if p.name in DATA_FILES or p.name.startswith("events-") and p.suffix == ".jsonl"]


def legacy_pages(data_dir):
    record = read_json(Path(data_dir) / "console-plugin.json") or {}
    return [f for f in record.get("folders", []) if isinstance(f, str) and (Path(f) / "plugin.json").is_file()]


class Removal:
    """先算出要撤什么，列给人看；确认了再照着做。"""

    def __init__(self, root, remove_data=False):
        self.root = Path(root)
        if not installed(self.root):
            raise SetupError(f"{self.root} 里没有 {EXE}，什么都没删。用 --root 指定安装目录")
        self.remove_data = remove_data
        paths = paths_of(self.root)
        self.data_dir, self.cache_dir, self.lock_file = paths.data_dir, paths.cache_dir, paths.lock_file
        self.names = self._names()
        self.halfway = not (self.root / EXE).is_file() and (self.root / GONE).is_dir()      # 上次卸到一半
        rows = procs.processes()
        self.running = bool(procs.trays(self.root))
        self.servers = procs.holders(self.root, rows)[0]
        self.clients = mcp_clients.recorded(self.root)
        exe = registered_exe()
        self.autostart = bool(exe) and same_path(exe, self.root / EXE)
        self.pages = legacy_pages(self.data_dir)
        self.data = data_items(self.data_dir) if remove_data else []

    def _names(self):
        record = read_json(self.root / RECORD) or {}
        tops = {n.split("/")[0] for n in record.get("files", {})} or {EXE, "mcp", "python-env"}
        return [n for n in sorted(tops) if os.path.lexists(self.root / n)]

    def plan(self):
        if self.halfway:
            yield "上次卸载断在一半，接着卸完"
        yield f"删掉 {self.root} 里的 {'、'.join(self.names + [GONE] * self.halfway)}"
        if self.running:
            yield "退出正在跑的管家（adb 端口放开，开着的模拟器不关）"
        if self.servers:
            yield f"关掉 AI 客户端开着的 {len(self.servers)} 个 emuwarden 工具进程"
        for row in self.clients:
            yield f"撤掉登记在 {mcp_clients.title(row)} 里的 MCP"
        if self.autostart:
            yield "撤掉开机自启"
        for folder in self.pages:
            yield f"删掉以前拷进中控台的旧页面 {folder}"
        if self.remove_data:
            yield f"删掉 {self.data_dir} 里的日志、记录和设置（{len(self.data)} 项）" + (
                "，还有 paths.json" if (self.root / "paths.json").is_file() else "")

    def stays(self):
        if not self.remove_data:
            if self.data_dir.is_dir():
                yield f"日志、记录和设置：{self.data_dir}（要一起删加 --remove-data）"
            if (self.root / "paths.json").is_file():
                yield f"你的路径配置：{self.root / 'paths.json'}（重装到同一个目录会接着用）"
        if self.lock_file.exists():
            yield f"和你的更新脚本共用的设备锁：{self.lock_file}"
        if not same_path(self.cache_dir, self.data_dir / "cache") and self.cache_dir.is_dir():
            yield f"你自己指定的缓存目录：{self.cache_dir}"
        yield "你手工写进各家 AI 的 emuwarden 登记，要自己删"
        if console() and (page := console_page()) and page.get("canRemove"):
            yield "中控台里的模拟器页：在中控台的插件页卸载，或运行 " + console_line("plugin", "remove", PAGE_ID)

    def carry_out(self, force=False):
        with only_one():
            problems = self._carry_out(force)
        for folder in (self.root, state_dir(), *([self.data_dir] if self.remove_data else [])):
            try:
                folder.rmdir()      # 只删空的
            except OSError:
                pass
        if problems:
            raise SetupError("程序删掉了，下面这些要自己处理：\n" + "\n".join("  " + p for p in problems))

    def _carry_out(self, force):
        for place in (self.root, *([self.data_dir] if self.remove_data else []), *self.pages):
            may_write(place)
        root, gone = self.root, self.root / GONE
        hint = "等它们释放后再卸载，或加 --force"
        recover(root, force, hint)
        self.names = self._names()      # 换回去以后才是要删的那一版
        if not force:
            procs.refuse_if_in_use(root, hint)
        procs.stop_tray(root)
        moved = []
        try:
            if not self.halfway:
                remove(gone)
            procs.free_python(root, say)
            if self.pages and (root / EXE).is_file():
                subprocess.run([program(root), "console-plugin", "remove"], timeout=60, creationflags=procs.NO_WINDOW,
                               stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
            gone.mkdir(exist_ok=True)
            for name in self.names:
                move(root / name, gone / name, root)
                moved.append(name)
        except BaseException:
            if self.halfway:        # 上次已经删掉一部分，还原不了了
                say("这次也没卸完，程序已经用不了。处理好以后再卸一次，会接着来")
                raise
            for name in reversed(moved):
                move(gone / name, root / name, root)
            try:
                remove(gone)
            except OSError:
                pass
            if self.running:
                procs.start_tray(root)
            say("没卸成，程序还是原样")
            raise
        problems = mcp_clients.unregister(root, say)
        if self.autostart:
            forget_registered_exe()
        extra = [RECORD, mcp_clients.FILE, OLD, NEW, TRASH, *(["paths.json"] if self.remove_data else [])]
        for path in (*(root / n for n in extra), *self.data, gone):      # gone 最后删：它在，断了以后就还知道没卸完
            try:
                remove(path)
            except OSError as error:
                problems.append(f"{path} 没删掉：{error.strerror}")
        # 固定位置的便条最后删：前面要是失败了，重来时还找得到装在哪
        note = read_json(location_file()) or {}
        if not problems and same_path(note.get("installDir") or root, root):
            remove(location_file())
        return problems
