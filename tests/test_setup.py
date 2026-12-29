"""安装、升级、退回、卸载、MCP 登记、体检。全在临时目录里，管家和各家客户端都是假的。"""
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from unittest.mock import patch
import winreg

from sandbox import REPO, Sandboxed
import doctor
import installing
import main as entry
import mcp_clients
import places
from places import Package, SetupError
import procs


def tree(root):
    return {p.relative_to(root).as_posix(): p.read_text("utf-8") for p in sorted(Path(root).rglob("*")) if p.is_file()}


class FakeManager(Sandboxed):
    """假管家：开关、应答都由测试说了算，文件照真的换。"""

    def setUp(self):
        super().setUp()
        self.root = self.box / "装 在这"
        self.running, self.started = False, []
        self.patch(installing, "say", self.say)
        self.patch(installing, "try_python")
        self.patch(procs, "trays", lambda root: [True] if self.running else [])
        self.patch(procs, "stop_tray", self.stop)
        self.patch(procs, "start_tray", self.start)
        self.patch(procs, "wait_ready", self.ready)
        self.patch(procs.free_python, "__defaults__", (0.5,))       # 少等一会儿
        self.patch(procs, "ask", lambda root, request, timeout=15: {"ok": True, "devices": self.devices})
        self.patch(procs, "processes", lambda: self.processes)
        self.devices, self.processes, self.bad_version = [], [], None

    def stop(self, root, force=False):
        was, self.running = self.running, False
        return was

    def start(self, root):
        self.running = True
        self.started.append((Path(root) / "EmuWarden.exe").read_text("utf-8"))

    def ready(self, root, version=None):
        if version == self.bad_version:
            raise SetupError("管家没有准备好")

    def install(self, version, **options):
        files = options.pop("files", {})
        folder = self.box / ("package-" + version)
        package = Package(folder if folder.exists() else self.package(version, **files))
        installing.install(package, options.pop("root", self.root), **options)


class Installing(FakeManager):
    def test_first_install_writes_record_and_location(self):
        self.install("2.1.1")
        record = json.loads((self.root / "install.json").read_text("utf-8"))
        self.assertEqual((record["version"], record["commit"]), ("2.1.1", "c" * 40))
        self.assertEqual(record["files"].keys(), {k for k in tree(self.root) if k != "install.json"})
        note = json.loads((self.local / "EmuWarden/location.json").read_text("utf-8"))
        self.assertEqual((note["version"], note["installDir"], note["dataDir"]),
                         ("2.1.1", str(self.root), str(self.local / "EmuWarden")))
        self.assertEqual(self.started, ["exe 2.1.1"])

    def test_same_version_is_only_checked_and_a_damaged_file_is_repaired(self):
        self.install("2.1.1")
        self.install("2.1.1", root=None)        # 凭安装记录找得到
        self.assertIn("已安装", self.output)
        self.assertEqual(len(self.started), 1)
        (self.root / "mcp/server.py").write_text("坏了", "utf-8")
        self.install("2.1.1")
        self.assertEqual((self.root / "mcp/server.py").read_text("utf-8"), "server 2.1.1")

    def test_upgrade_drops_files_the_new_version_no_longer_has(self):
        self.install("2.1.1", files={"app__mcp__old.py": "旧", "app__extra.cmd": "旧"})
        (self.root / "我的.txt").write_text("留着", "utf-8")
        self.install("2.1.2")
        now = tree(self.root)
        self.assertNotIn("mcp/old.py", now)
        self.assertNotIn("extra.cmd", now)
        self.assertEqual(now["我的.txt"], "留着")
        self.assertEqual([n for n in os.listdir(self.root) if n.startswith(".")], [])

    def test_unchanged_python_is_left_alone_and_its_servers_keep_running(self):
        self.install("2.1.1")
        free = self.patch(procs, "free_python")
        self.install("2.1.2")
        free.assert_not_called()
        self.install("2.1.3", files={"app__python-env__Scripts__Lib__a.py": "新库"})
        free.assert_called_once()

    def test_any_failing_step_puts_everything_back(self):
        paths = self.box / "paths.json"
        paths.write_text('{"AppNames":{}}', "utf-8")
        self.install("2.1.1", paths_file=paths, files={"app__extra.cmd": "旧"})
        before = tree(self.root)
        changed = self.box / "changed.json"
        changed.write_text('{"AppNames":{"a":"b"}}', "utf-8")
        new = {"app__python-env__Scripts__Lib__a.py": "新库", "app__mcp__new.py": "新", "app__added.cmd": "新"}
        real_move, count = installing.move, 0
        for step in range(1, 40):
            count = 0

            def failing(source, target, root, seconds=8):
                nonlocal count
                count += 1
                if count == step:
                    raise SetupError("故意失败")
                real_move(source, target, root)

            with self.subTest(step=step), patch.object(installing, "move", failing):
                try:
                    self.install("2.1.2", paths_file=changed, files=new)
                except SetupError:
                    self.assertEqual(tree(self.root), before)
                    self.assertTrue(self.running, "原来在跑的要重新打开")
                    continue
            break
        self.assertGreater(step, 8)     # 每一步都断过一次，最后一次不断，装成了
        self.assertEqual((self.root / "EmuWarden.exe").read_text("utf-8"), "exe 2.1.2")

    def test_new_version_that_does_not_come_up_is_rolled_back(self):
        self.install("2.1.1")
        before = tree(self.root)
        self.bad_version = "2.1.2"
        with self.assertRaises(SetupError):
            self.install("2.1.2")
        self.assertEqual(tree(self.root), before)
        self.assertEqual(self.started[-1], "exe 2.1.1")
        self.assertIn("已回滚至上一版本", self.output)

    def test_interrupted_upgrade_is_undone_next_time(self):
        self.install("2.1.1")
        before = tree(self.root)
        package = Package(self.package("2.1.2", app__added="新"))
        installing.copy_in(package, package.tops, self.root / ".new")
        places.write_json(self.root / ".new/install.json", {"version": "2.1.2"})
        real_move, moves = installing.move, []

        def killed(source, target, root, seconds=8):
            if len(moves) == 5:
                raise KeyboardInterrupt     # 像断电：没有机会收拾
            moves.append(source)
            real_move(source, target, root)

        with patch.object(installing, "move", killed), self.assertRaises(KeyboardInterrupt):
            installing.swap(self.root, [*package.tops, "install.json"])
        self.assertNotEqual({k: v for k, v in tree(self.root).items() if k[0] != "."}, before)
        self.install("2.1.1")
        self.assertIn("上次安装未完成", self.output)
        self.assertEqual(tree(self.root), before)

    def interrupted(self, stop_after=None):
        """装着 2.1.1，换 2.1.2 时像断电一样停在第几次挪动之后；None 是全换完、还没收尾，新版在跑。返回原来的样子。"""
        self.install("2.1.1", files={"app__python-env__Scripts__Lib__b.py": "旧库"})
        before = tree(self.root)
        package = Package(self.package("2.1.2", app__added="新", **{"app__python-env__Scripts__Lib__a.py": "新库"}))
        installing.copy_in(package, package.tops, self.root / ".new")
        places.write_json(self.root / ".new/install.json", {"version": "2.1.2", "files": package.files})
        real_move, moves = installing.move, []

        def killed(source, target, root, seconds=8):
            if len(moves) == stop_after:
                raise KeyboardInterrupt
            moves.append(source)
            real_move(source, target, root)

        with patch.object(installing, "move", killed):
            try:
                installing.swap(self.root, [*package.tops, "install.json"])
            except KeyboardInterrupt:
                pass
        return before

    def test_unfinished_upgrade_stops_the_running_one_before_putting_files_back(self):
        """等新版就绪时窗口被关掉，新版一直在跑。先动文件的话，Python 环境删到一半报错就成了半套。"""
        order = []
        for name in ("refuse_if_in_use", "stop_tray", "free_python"):
            real = getattr(procs, name)
            self.patch(procs, name, lambda *a, _n=name, _r=real, **k: (order.append(_n), _r(*a, **k))[1])
        real_undo = installing.undo
        self.patch(installing, "undo", lambda root: (order.append("undo"), real_undo(root))[1])
        for work in (lambda: self.install("2.1.1"), lambda: installing.Removal(self.root).carry_out()):
            with self.subTest(work=work):
                before = self.interrupted()
                order.clear()
                self.assertTrue(self.running)
                work()
                self.assertEqual(order[:4], ["refuse_if_in_use", "stop_tray", "free_python", "undo"])
                self.assertEqual(tree(self.root), before if self.root.exists() else {})
                self.assertFalse((self.root / ".old").exists() or (self.root / ".removed").exists())

    def test_unfinished_upgrade_leaves_everything_when_something_is_in_the_way(self):
        self.interrupted()
        now = tree(self.root)
        self.devices = [{"device": "ld:0", "state": "held", "owner": "甲"}]
        with self.assertRaisesRegex(SetupError, "甲 在用"):
            self.install("2.1.1")
        self.assertEqual((tree(self.root), self.running), (now, True))
        self.devices = []
        with patch.object(procs, "free_python", side_effect=SetupError("别的程序在用")), self.assertRaises(SetupError):
            self.install("2.1.1")
        self.assertEqual((tree(self.root), self.running), (now, True))      # 停了又打开了
        # 换回去时 Python 环境里有个文件被占着：整个文件夹挪不动，不会剩半套
        real_move = installing.move

        def stuck(source, target, root, seconds=8):
            if Path(source).name == "python-env":
                raise SetupError("被占着")
            real_move(source, target, root)

        with patch.object(installing, "move", stuck), self.assertRaisesRegex(SetupError, "被占着"):
            self.install("2.1.1")
        self.assertEqual({k: v for k, v in tree(self.root / "python-env").items()},
                         {"Scripts/python.exe": "python", "Scripts/Lib/a.py": "新库"})
        self.install("2.1.1")
        self.assertEqual((self.root / "python-env/Scripts/Lib/b.py").read_text("utf-8"), "旧库")

    def test_failure_after_putting_it_back_reopens_the_old_one(self):
        self.interrupted()
        with patch.object(installing, "try_python", side_effect=SetupError("包坏了")), self.assertRaises(SetupError):
            self.install("2.1.3")
        self.assertTrue(self.running)
        self.assertEqual(self.started[-1], "exe 2.1.1")

    def test_half_changed_program_is_never_opened(self):
        """先换回了旧版，接着装新版失败，再换回也失败：两版混着，不能打开，也不能说打开了。"""
        self.interrupted()
        real_move, moves = installing.move, []

        def broken(source, target, root, seconds=8):
            if (self.root / ".old/install.json").exists() or moves:     # 新版全换上以后，什么都挪不动了
                moves.append(source)
                raise SetupError("被占着")
            real_move(source, target, root)

        self.bad_version = "2.1.3"
        count = len(self.started)
        with patch.object(installing, "undo", self.once_then_broken(installing.undo, broken)), self.assertRaises(SetupError):
            self.install("2.1.3", files={"app__python-env__Scripts__Lib__a.py": "更新的库"})
        self.assertTrue((self.root / ".old/journal.json").exists())
        self.assertFalse(self.running)
        self.assertEqual(self.started[count:], ["exe 2.1.3"])       # 只有等就绪那一次
        self.assertNotIn("重新启动", self.output)
        self.assertIn("请勿手动打开", self.output)
        self.bad_version = None
        self.install("2.1.3")
        self.assertTrue(self.running)

    def once_then_broken(self, undo, broken):
        """第一次照常换回，第二次换回时挪不动。"""
        calls = []

        def work(root):
            calls.append(root)
            if len(calls) == 1:
                return undo(root)
            with patch.object(installing, "move", broken):
                return undo(root)
        return work

    def test_bad_path_settings_stop_it_before_anything_changes(self):
        self.install("2.1.1")
        places.write_json(self.root / "paths.json", {"DataDri": "x"})
        before = tree(self.root)
        with self.assertRaisesRegex(SetupError, "DataDri"):
            self.install("2.1.2")
        wrong = self.box / "wrong.json"
        places.write_json(wrong, {"Sandbox": ""})
        with self.assertRaisesRegex(SetupError, "Sandbox 是空的"):
            self.install("2.1.2", paths_file=wrong)
        self.assertEqual((tree(self.root), self.running), (before, True))

    def test_damaged_journal_never_deletes_the_only_copy(self):
        self.interrupted()
        journal = self.root / ".old/journal.json"
        for text in ("", "\0" * 40, "{}", '{"names": "mcp", "had": []}'):
            journal.write_text(text, "utf-8")
            now = tree(self.root)
            for work in (lambda: self.install("2.1.1"), lambda: self.install("2.1.1", force=True),
                         lambda: installing.Removal(self.root).carry_out(force=True), lambda: installing.undo(self.root)):
                with self.subTest(text=text), self.assertRaisesRegex(SetupError, "已损坏"):
                    work()
                self.assertEqual((tree(self.root), self.running), (now, True))

    def test_journal_is_on_disk_before_anything_moves(self):
        events = []
        real_sync, real_move = os.fsync, installing.move
        self.patch(places.os, "fsync", lambda fd: (events.append("sync"), real_sync(fd))[1])
        self.patch(installing, "move", lambda *a, **k: (events.append("move"), real_move(*a, **k))[1])
        (self.root / ".new").mkdir(parents=True)
        (self.root / ".new/a").write_text("a", "utf-8")
        installing.swap(self.root, ["a"])
        self.assertEqual(events, ["sync", "move"])

    def test_cut_off_while_the_program_itself_is_moved_still_finds_the_place(self):
        """换 EmuWarden.exe 的那一刻断掉：安装目录里暂时没有它，重跑也要回到原来的目录。"""
        self.interrupted(stop_after=1)
        self.assertFalse((self.root / "EmuWarden.exe").exists())
        self.running = False
        self.assertEqual(places.find_root(write=True), self.root)
        with self.assertRaisesRegex(SetupError, "未完成"):
            entry.installed_root(None)
        self.install("2.1.2", root=None)
        self.assertEqual((self.root / "EmuWarden.exe").read_text("utf-8"), "exe 2.1.2")
        self.assertFalse((self.local / "Programs").exists())

    def test_in_use_devices_stop_it_unless_forced(self):
        self.install("2.1.1")
        for device in ({"device": "ld:0", "state": "held", "owner": "甲"}, {"device": "ld:0", "state": "human_hold"},
                       {"device": "ld:0", "state": "available", "readers_count": 1}):
            self.devices = [device]
            with self.subTest(device=device), self.assertRaisesRegex(SetupError, "有模拟器正在使用"):
                self.install("2.1.2")
            self.assertEqual((self.root / "EmuWarden.exe").read_text("utf-8"), "exe 2.1.1")
        self.assertNotIn("45 秒", self.output)
        self.install("2.1.2", force=True)
        self.assertNotIn("45 秒", self.output)      # Python 没变，领用不会丢
        self.install("2.1.3", force=True, files={"app__python-env__Scripts__Lib__a.py": "新库"})
        self.assertIn("45 秒", self.output)

    def test_helper_of_the_manager_gets_a_moment_to_exit(self):
        """管家刚退，它起的 operator_trace.py 还没退完，不能当成别的程序。"""
        python = str(self.root / "python-env/Scripts/python.exe")
        helper = procs.Process(5, 9, "python.exe", python, f'"{python}" -I "{self.root}\\mcp\\operator_trace.py"')
        rows = [[helper], [helper], []]
        self.patch(procs, "processes", lambda: rows.pop(0) if len(rows) > 1 else rows[0])
        procs.free_python(self.root, self.say)
        self.assertEqual(rows, [[]])

    def test_other_programs_on_the_python_are_named(self):
        self.install("2.1.1")
        python = str(self.root / "python-env/Scripts/python.exe")
        self.processes = [procs.Process(1, 0, "node.exe", "C:\\node.exe", "node"),
                          procs.Process(2, 1, "python.exe", python, f'"{python}" C:\\tool.py')]
        with self.assertRaisesRegex(SetupError, r"(?s)进程 2，node.exe 开的.*tool\.py"):
            self.install("2.1.2", files={"app__python-env__Scripts__Lib__a.py": "新库"})
        self.assertEqual((self.root / "EmuWarden.exe").read_text("utf-8"), "exe 2.1.1")

    def test_mcp_servers_of_ai_clients_are_closed_and_reported(self):
        server = str(self.root / "mcp/server.py")
        rows = [procs.Process(1, 0, "claude.exe", "C:\\claude.exe", "claude"),
                procs.Process(2, 1, "python.exe", str(self.root / "python-env/Scripts/python.exe"), f'python "{server}"'),
                procs.Process(3, 2, "python.exe", "C:\\Python\\python.exe", 'python "' + server.replace("\\", "/").upper() + '"'),
                procs.Process(4, 0, "python.exe", "C:\\Python\\python.exe", "python C:\\mcp\\server.py")]
        self.processes = rows
        ended = self.patch(procs, "terminate", return_value=False)
        procs.free_python(self.root, self.say)
        self.assertEqual([c.args[0].pid for c in ended.call_args_list], [2, 3])
        self.assertIn("claude.exe", self.output)
        ended.return_value = True
        with self.assertRaisesRegex(SetupError, "请先退出对应 AI 客户端"):
            procs.free_python(self.root, self.say)

    def test_damaged_package_changes_nothing(self):
        self.install("2.1.1")
        before = tree(self.root)
        folder = self.package("2.1.2")
        (folder / "app/mcp/server.py").write_text("传坏了", "utf-8")
        with self.assertRaisesRegex(SetupError, "校验不符"):
            self.install("2.1.2")
        self.assertEqual(tree(self.root), before)
        with self.assertRaisesRegex(SetupError, "不是有效的模拟器管家安装包"):
            Package(self.box)

    def test_a_guessed_location_is_never_written(self):
        old = self.box / "以前装的"
        old.mkdir()
        (old / "EmuWarden.exe").write_text("旧", "utf-8")
        self.processes = [procs.Process(9, 0, "EmuWarden.exe", str(old / "EmuWarden.exe"), "")]
        self.assertEqual(places.find_root(), old)       # 只看可以
        with self.assertRaisesRegex(SetupError, "--root"):
            self.install("2.1.1", root=None)
        self.assertEqual(tree(old), {"EmuWarden.exe": "旧"})
        default = self.local / "Programs/EmuWarden"
        self.assertFalse(default.exists())
        default.mkdir(parents=True)     # 就在默认位置的不算猜
        (default / "EmuWarden.exe").write_text("旧", "utf-8")
        self.processes = [procs.Process(9, 0, "EmuWarden.exe", str(default / "EmuWarden.exe"), "")]
        self.install("2.1.1", root=None)
        self.assertEqual((default / "EmuWarden.exe").read_text("utf-8"), "exe 2.1.1")

    def test_page_tip_and_console_install(self):
        self.fake_console([{"id": "emulators", "version": "2.1.0"}])
        self.install("2.1.1")
        steps = [line for line in self.said if line.startswith("下一步：")]
        self.assertTrue(any("仍为 2.1.0 版" in s and "plugin install" in s for s in steps), self.said)
        self.assertTrue(any("mcp-clients.cmd" in s for s in steps), self.said)
        self.assertTrue(all("\n" not in s and len(s) <= 300 + len(str(self.box)) * 3 for s in steps), steps)
        link = self.patch(installing, "link_page")
        self.install("2.1.2", page_folder=str(self.box / "plugins/emulators"))
        link.assert_called_once()


class Uninstalling(FakeManager):
    def forget_keys(self):
        winreg.DeleteKey(winreg.HKEY_CURRENT_USER, places.TEST_KEYS + self.box.name)
        try:
            winreg.DeleteKey(winreg.HKEY_CURRENT_USER, places.TEST_KEYS.rstrip("\\"))
        except OSError:
            pass        # 别的测试还在用

    def test_preview_then_remove_only_what_is_ours(self):
        self.fake_clients("codex")
        self.install("2.1.1")
        mcp_clients.register(self.root, "codex", None, self.say)
        data = self.local / "EmuWarden"
        (data / "logs").mkdir()
        (data / "别人的.txt").write_text("x", "utf-8")
        (self.root / "我的.txt").write_text("x", "utf-8")
        with winreg.CreateKey(winreg.HKEY_CURRENT_USER, places.may_write_key(places.run_key())) as key:
            winreg.SetValueEx(key, "EmuWarden", 0, winreg.REG_SZ, f'"{self.root / "EmuWarden.exe"}"')
        self.addCleanup(self.forget_keys)
        before = tree(self.root)
        removal = installing.Removal(self.root)
        plan = "\n".join(removal.plan())
        for part in ("退出运行中的管家", "Codex", "开机自动启动"):
            self.assertIn(part, plan)
        self.assertIn(str(data), "\n".join(removal.stays()))
        self.assertEqual(tree(self.root), before)

        removal.carry_out()
        self.assertEqual(tree(self.root), {"我的.txt": "x"})
        self.assertTrue((data / "logs").is_dir())
        self.assertFalse((data / "location.json").exists())
        self.assertIsNone(places.registered_exe())
        self.assertIsNone(mcp_clients.current("codex", None))
        self.assertFalse(self.running)

    def test_remove_data_deletes_the_known_files_and_only_the_link_of_a_link(self):
        self.install("2.1.1")
        data, outside = self.local / "EmuWarden", self.box / "outside"
        outside.mkdir()
        (outside / "keep.txt").write_text("x", "utf-8")
        import _winapi
        _winapi.CreateJunction(str(outside), str(data / "cache"))
        for name in ("config.json", "events.jsonl", "events-1.jsonl", "别人的.txt"):
            (data / name).write_text("{}", "utf-8")
        installing.Removal(self.root, remove_data=True).carry_out()
        self.assertFalse(self.root.exists())
        self.assertEqual(sorted(os.listdir(data)), ["别人的.txt"])
        self.assertTrue((outside / "keep.txt").is_file())

    def test_standing_in_the_folder_does_not_keep_it(self):
        """中控台在插件目录里运行命令，手动跑的也常站在安装目录里。"""
        for place, given in (("", "."), ("mcp", "..")):
            with self.subTest(place=place):
                self.install("2.1.1")
                os.chdir(self.root / place)
                with redirect_stdout(io.StringIO()):
                    self.assertEqual(entry.main(["uninstall", "--yes", "--root", given]), 0)
                self.assertFalse(self.root.exists())

    def test_held_files_put_the_program_back(self):
        self.install("2.1.1")
        before = tree(self.root)
        real_move, moved = installing.move, []

        def held(source, target, root, seconds=8):
            moved.append(source)
            if len(moved) == 3:
                raise SetupError("被占着")
            real_move(source, target, root)

        with patch.object(installing, "move", held), self.assertRaises(SetupError):
            installing.Removal(self.root).carry_out()
        self.assertEqual(tree(self.root), before)
        self.assertTrue(self.running)
        self.assertTrue((self.local / "EmuWarden/location.json").is_file())

    def test_removal_cut_off_halfway_can_be_finished(self):
        """断电时程序已经挪进 .removed：再卸要接着卸完，登记和自启也要撤掉。"""
        self.fake_clients("codex")
        for step in ("挪到一半", "挪完了还没撤登记", "删到一半"):
            with self.subTest(step=step):
                self.install("2.1.1")
                mcp_clients.register(self.root, "codex", None, self.say)
                with winreg.CreateKey(winreg.HKEY_CURRENT_USER, places.may_write_key(places.run_key())) as key:
                    winreg.SetValueEx(key, "EmuWarden", 0, winreg.REG_SZ, f'"{self.root / "EmuWarden.exe"}"')
                gone = self.root / ".removed"
                gone.mkdir()
                for name in ("EmuWarden.exe", "mcp", *(("python-env", "setup", "uninstall.cmd") if step != "挪到一半" else ())):
                    os.rename(self.root / name, gone / name)
                if step == "删到一半":
                    (gone / "EmuWarden.exe").unlink()
                self.running = False
                (self.local / "EmuWarden/location.json").unlink()     # 便条不在也凭自启找得到
                with self.assertRaisesRegex(SetupError, "--root"):
                    places.find_root(write=True)
                self.assertIn("继续卸载", "\n".join(installing.Removal(self.root).plan()))
                real_move = installing.move
                if step == "挪到一半":
                    with patch.object(installing, "move", side_effect=SetupError("被占着")), self.assertRaises(SetupError):
                        installing.Removal(self.root).carry_out()
                    self.assertFalse(self.running, "半套程序不能打开")
                    self.assertTrue((gone / "EmuWarden.exe").exists())
                installing.Removal(self.root).carry_out()
                self.assertFalse(self.root.exists())
                self.assertIsNone(places.registered_exe())
                self.assertIsNone(mcp_clients.current("codex", None))
        self.forget_keys()

    def test_in_use_devices_stop_the_removal(self):
        self.install("2.1.1")
        self.devices = [{"device": "mumu:1", "state": "held", "owner": "乙"}]
        with self.assertRaisesRegex(SetupError, "乙 在用"):
            installing.Removal(self.root).carry_out()
        self.assertTrue(self.running)

    def test_command_line_previews_without_yes_and_console_keeps_or_drops_data(self):
        self.install("2.1.1")
        shown = io.StringIO()
        with redirect_stdout(shown):
            self.assertEqual(entry.main(["uninstall"]), 0)
        self.assertIn("未执行任何修改", shown.getvalue())
        self.assertIn("\n还留着：日志、记录和设置", shown.getvalue())
        self.assertTrue(self.root.is_dir())
        (self.local / "EmuWarden/config.json").write_text("{}", "utf-8")
        console = {"AGENT_CONSOLE_PLUGIN_DIR": str(self.box / "plugins/emulators"), "AGENT_CONSOLE_ACTION": "uninstall"}
        with patch.dict(os.environ, console | {"AGENT_CONSOLE_KEEP_DATA": "1"}), redirect_stdout(io.StringIO()):
            self.assertEqual(entry.main(["uninstall", "--yes"]), 0)
            self.assertTrue((self.local / "EmuWarden/config.json").is_file())
            self.assertEqual(entry.main(["uninstall", "--yes"]), 0, "已经卸了再来一次也算成")
        self.install("2.1.2")
        with patch.dict(os.environ, console | {"AGENT_CONSOLE_KEEP_DATA": "0"}), redirect_stdout(io.StringIO()):
            self.assertEqual(entry.main(["uninstall", "--yes"]), 0)
        self.assertFalse((self.local / "EmuWarden/config.json").exists())


class Registering(Sandboxed):
    def setUp(self):
        super().setUp()
        self.root = self.box / "app"
        self.root.mkdir()
        self.wanted = mcp_clients.command(self.root)

    def register(self, client, home=None, root=None):
        return mcp_clients.register(root or self.root, client, home, self.say)

    def test_register_and_unregister_each_client(self):
        self.fake_clients("claude", "codex", "agy")
        other = str(self.box / "另一个账号")
        for client, home in (("claude", None), ("claude", other), ("codex", None), ("codex", other), ("agy", None)):
            with self.subTest(client=client, home=home):
                self.assertTrue(self.register(client, home), self.output)
                self.assertEqual(mcp_clients.current(client, home), self.wanted)
        self.assertEqual(len(mcp_clients.recorded(self.root)), 5)
        self.assertEqual(mcp_clients.unregister(self.root, self.say, "claude", other), [])
        self.assertEqual((mcp_clients.current("claude", None), mcp_clients.current("claude", other)), (self.wanted, None))
        self.assertEqual(mcp_clients.unregister(self.root, self.say), [])
        self.assertEqual(mcp_clients.recorded(self.root), [])
        self.assertIsNone(mcp_clients.current("agy", None))

    def test_entries_written_by_others_are_never_touched(self):
        self.fake_clients("claude", "codex", "agy")
        file = self.user / ".gemini/config/mcp_config.json"
        file.parent.mkdir(parents=True)
        for command in (["C:\\别的\\python.exe", "C:\\别的\\server.py"], self.wanted):
            text = json.dumps({"mcpServers": {"emuwarden": {"command": command[0], "args": command[1:]}, "x": {"command": "y"}}})
            file.write_text(text, "utf-8")
            self.assertEqual(self.register("agy"), command == self.wanted)
            mcp_clients.unregister(self.root, self.say)
            self.assertEqual(file.read_text("utf-8"), text)
        self.assertEqual(self.calls(), [])

    def test_unbuffered_flag_is_still_the_same_one(self):
        """手工登记的常带 -u，指的是同一份；但不是这里登记的那样，撤的时候不动。"""
        self.assertTrue(mcp_clients.same_command([self.wanted[0], "-u", self.wanted[1]], self.wanted))
        self.assertFalse(mcp_clients.same_command([self.wanted[0], "-u", "C:\\别的\\server.py"], self.wanted))
        self.assertFalse(mcp_clients.same_command(None, self.wanted))
        self.fake_clients("claude")
        self.register("claude")
        file = self.user / ".claude.json"
        data = json.loads(file.read_text("utf-8"))
        data["mcpServers"]["emuwarden"]["args"].insert(0, "-u")
        file.write_text(json.dumps(data), "utf-8")
        self.assertTrue(self.register("claude"))
        mcp_clients.unregister(self.root, self.say)
        self.assertEqual(json.loads(file.read_text("utf-8")), data)

    def test_entry_changed_by_the_user_afterwards_is_theirs(self):
        self.fake_clients("claude")
        self.register("claude")
        file = self.user / ".claude.json"
        text = file.read_text("utf-8").replace("server.py", "mine.py")
        file.write_text(text, "utf-8")
        self.assertEqual(mcp_clients.unregister(self.root, self.say), [])
        self.assertEqual(file.read_text("utf-8"), text)
        self.assertIn("视为自定义配置", self.output)

    def test_moved_installation_replaces_its_own_entry(self):
        self.fake_clients("claude")
        self.register("claude")
        moved = self.box / "搬了家"
        os.rename(self.root, moved)
        self.assertTrue(self.register("claude", root=moved), self.output)
        self.assertEqual(mcp_clients.current("claude", None), mcp_clients.command(moved))

    def test_without_a_command_the_snippet_is_shown_and_nothing_written(self):
        self.fake_clients("claude")
        for client in ("kimi", "codex"):
            self.said.clear()
            self.assertFalse(self.register(client))
            self.assertIn(self.wanted[1].replace("\\", "\\\\") if client == "kimi" else self.wanted[1], self.output)
            self.assertFalse(mcp_clients.config_file(client, None).exists())
        self.assertEqual(mcp_clients.recorded(self.root), [])

    def test_unreadable_config_is_a_reason_not_an_empty_one(self):
        self.fake_clients("claude")
        (self.user / ".claude.json").write_text("{坏", "utf-8")
        with self.assertRaisesRegex(SetupError, "无法解析"):
            self.register("claude")
        self.assertEqual(self.calls(), [])

    def test_a_removal_that_fails_is_kept_and_told(self):
        self.fake_clients("codex")
        self.register("codex")
        (self.box / "bin/codex.cmd").unlink()
        self.assertEqual(len(mcp_clients.unregister(self.root, self.say)), 1)
        self.assertEqual(len(mcp_clients.recorded(self.root)), 1)


class Examining(Sandboxed):
    STATUS = {"ok": True, "version": "2.1.1", "gateway_port": 5037, "gateway_listening": True, "devices": []}

    def setUp(self):
        super().setUp()
        self.root = self.box / "app"
        package = Package(self.package("2.1.1"))
        installing.copy_in(package, package.tops, self.root)
        places.write_json(self.root / "install.json", {"version": "2.1.1", "commit": "c" * 40, "files": package.files})
        ld = self.box / "ld"
        ld.mkdir()
        (ld / "ldconsole.exe").write_text("", "utf-8")
        places.write_json(self.root / "paths.json", {"LdPlayerDir": str(ld)})
        self.status = dict(self.STATUS)
        self.patch(procs, "ask", lambda root, request, timeout=15: self.status)
        self.patch(procs, "processes", return_value=[])
        self.patch(doctor, "answers_mcp", return_value=None)

    def states(self):
        self.result = doctor.examine(self.root)
        return {row["id"]: row["state"] for row in self.result["checks"]}

    def text(self, name):
        return next(row["text"] + row["fix"] for row in self.result["checks"] if row["id"] == name)

    def test_healthy_and_read_only(self):
        before = tree(self.box)
        states = self.states()
        self.assertTrue(self.result["ok"], self.result)
        self.assertEqual({k for k, v in states.items() if v == "ok"}, {"files", "running", "gateway", "emulators", "python"})
        self.assertEqual(tree(self.box), before)

    def test_each_problem_is_found_with_a_way_out(self):
        self.fake_console([{"id": "emulators", "version": "2.1.0"}])
        (self.root / "mcp/server.py").write_text("改过", "utf-8")
        self.status |= {"version": "2.0.0", "gateway_listening": False, "gateway_error": "端口被占"}
        places.write_json(self.user / ".claude.json", {"mcpServers": {"emuwarden": {"command": "C:\\旧\\python.exe", "args": ["C:\\旧\\server.py"]}}})
        places.write_json(self.root / "paths.json", {"LdPlayerDir": "", "MuMuDir": ""})
        self.patch(doctor, "answers_mcp", return_value="缺 mcp")
        self.patch(doctor, "registered_exe", return_value=str(self.box / "别处/EmuWarden.exe"))
        states = self.states()
        self.assertFalse(self.result["ok"])
        self.assertEqual(set(states.values()), {"problem"}, states)
        self.assertTrue(all(row["fix"] for row in self.result["checks"]))
        for name, part in (("files", "server.py"), ("running", "2.0.0"), ("gateway", "端口被占"), ("mcp", "Claude Code"),
                           ("page", "2.1.0"), ("autostart", "别处")):
            self.assertIn(part, self.text(name))

    def test_other_accounts_are_looked_up_and_the_rest_is_named(self):
        self.states()
        self.assertIn("未检查：其他位置的账号", self.text("mcp"))
        wanted, second, third = mcp_clients.command(self.root), self.box / "账号二", self.box / "账号三"
        for home, command in ((second, [wanted[0], "-u", wanted[1]]), (third, ["C:\\旧\\python.exe", "C:\\旧\\server.py"])):
            places.write_json(home / ".claude.json", {"mcpServers": {"emuwarden": {"command": command[0], "args": command[1:]}}})
        (self.box / "reg").mkdir()
        (self.box / "reg/agents_registry.py").write_text(
            "def accounts(): return [{'client': c, 'home': h} for c, h in "
            f"[('claude', {str(self.user / '.claude')!r}), ('claude', {str(third)!r}), ('agy', {str(self.box / 'agy2')!r}), ('dsh', 'x')]]\n"
            "def home(row): return row['home']\n", "utf-8")
        paths = places.read_json(self.root / "paths.json")
        places.write_json(self.root / "paths.json", paths | {"ClaudeSessionDirs": {"claude-b.exe": str(second / "sessions")}})
        self.assertEqual(self.states()["mcp"], "ok")
        self.assertIn(f"Claude Code（{second}）", self.text("mcp"))
        places.write_json(self.root / "paths.json", paths | {"AgentRegistryDir": str(self.box / "reg")})
        self.assertEqual(self.states()["mcp"], "problem")
        text = self.text("mcp")
        self.assertIn(f"Claude Code（{third}） 登记的是另一份", text)
        self.assertIn("未检查：Antigravity（agy）", text)
        self.assertNotIn("其他位置", text)

    def test_not_running_old_page_and_not_installed(self):
        self.status = None
        self.assertEqual(self.states()["running"], "problem")
        page = self.box / "plugins/emuwarden"
        places.write_json(page / "plugin.json", {"id": "emulators"})
        places.write_json(self.local / "EmuWarden/console-plugin.json", {"folders": [str(page)]})
        self.assertEqual(self.states()["page"], "problem")
        self.assertIn("console-plugin remove", self.text("page"))
        self.root = self.box / "空的"
        self.assertEqual(self.states(), {"files": "problem"})

    def test_command_line_output_and_exit_codes(self):
        for argv in (["doctor", "--root", str(self.root)], ["doctor", "--root", str(self.root), "--json"]):
            shown = io.StringIO()
            with redirect_stdout(shown):
                self.assertEqual(entry.main(argv), 0)
        self.assertTrue(json.loads(shown.getvalue())["ok"])
        self.status = None
        with redirect_stdout(io.StringIO()):
            self.assertEqual(entry.main(["doctor", "--root", str(self.root)]), 1)

    def test_a_server_that_cannot_start_is_reported(self):
        with patch.object(mcp_clients, "command", return_value=[sys.executable, str(self.box / "broken.py")]):
            (self.box / "broken.py").write_text("raise SystemExit('缺依赖')", "utf-8")
            import importlib
            self.assertIn("缺依赖", importlib.reload(doctor).answers_mcp(self.root))


class LastWords(unittest.TestCase):
    def test_unexpected_error_ends_with_plain_words(self):
        """中控台只把命令最后打印的几行给用户看，堆栈不能排在最后。"""
        words = io.StringIO()
        with patch.object(entry, "installed_root", side_effect=KeyError("x")), redirect_stderr(words):
            self.assertEqual(entry.main(["stop"]), 1)
        lines = words.getvalue().strip().splitlines()
        self.assertTrue(lines[0].startswith("Traceback"))
        self.assertIn("doctor.cmd", lines[-1])


class PackageFiles(unittest.TestCase):
    def test_plugin_commands_stay_inside_the_package_and_start_has_a_stop(self):
        manifest = json.loads((REPO / "console-plugin/plugin.json").read_text("utf-8"))
        self.assertEqual(set(manifest["manage"]), {"install", "uninstall", "start", "stop", "health"})     # 没有 autostart
        for name in ("install", "uninstall", "start", "stop"):
            command = manifest["manage"][name]["command"]
            self.assertEqual(command[0], "app/python-env/Scripts/python.exe")     # 中控台只在包里找用 / 写的
            self.assertEqual((command[3], command[4]), ("app/setup/main.py", name))
        self.assertEqual(manifest["api"]["tokenFile"], "web-api-token")
        self.assertNotRegex(json.dumps(manifest), r"[A-Za-z]:\\\\|%LOCALAPPDATA%")

    def test_bundled_python_ignores_packages_from_the_user_folder(self):
        """用户目录里的包排在自带的前面，它一升级管家的工具就跟着坏。PYTHONPATH 是用户自己指定的，留着。"""
        with tempfile.TemporaryDirectory() as box:
            box = Path(box).resolve()
            site_dir = box / f"base/Python{sys.version_info[0]}{sys.version_info[1]}/site-packages"
            for folder in (site_dir, box / "linked", box / "given"):
                folder.mkdir(parents=True)
            (site_dir / "more.pth").write_text(str(box / "linked"), "utf-8")
            environment = {k: v for k, v in os.environ.items() if not k.upper().startswith("PYTHON")}
            environment |= {"PYTHONUSERBASE": str(box / "base"), "PYTHONPATH": str(box / "given"), "PYTHONIOENCODING": "utf-8"}
            # 跑测试的可能就是已经带着这份 sitecustomize 的 Python：先占住这个名字，造出没有它时的样子，再单独跑它
            code = ("import json,runpy,sys\nsys.modules['sitecustomize']=sys\nimport site\nsite.main()\nbefore=sys.path[1:]\n"
                    "runpy.run_path(sys.argv[1])\nprint(json.dumps([before,sys.path,site.ENABLE_USER_SITE]))")
            done = subprocess.run([sys._base_executable, "-S", "-c", code, str(REPO / "packaging/sitecustomize.py")],
                                  env=environment, capture_output=True, cwd=box)
            before, after, enabled = json.loads(done.stdout.decode("utf-8") or self.fail(done.stderr.decode("utf-8", "replace")))
        self.assertIn(str(site_dir).lower(), [p.lower() for p in before], "没造出用户目录在前面的样子，下面就白测了")
        mine = [p for p in after if p.lower().startswith(str(box).lower())]
        self.assertEqual(mine, [str(box / "given")])
        self.assertTrue(any(p.lower().endswith("lib") for p in after), "自带的不能一起删掉")
        self.assertFalse(enabled)

    def test_links_between_packaged_documents_all_resolve(self):
        import re
        import runpy
        packed = {f.resolve() for f in runpy.run_path(str(REPO / "scripts/pack.py"))["documents"]()}
        self.assertIn((REPO / "docs/paths.example.json").resolve(), packed)
        self.assertNotIn((REPO / "AGENTS.md").resolve(), packed)
        broken = [f"{file.name} → {link}" for file in sorted(packed) if file.suffix == ".md"
                  for link in re.findall(r"\]\(([^)#\s]+)", file.read_text("utf-8"))
                  if "://" not in link and (file.parent / link).resolve() not in packed]
        self.assertEqual(broken, [])

    def test_version_has_one_home(self):
        self.assertRegex((REPO / "VERSION").read_text("utf-8").strip(), r"^\d+\.\d+$")
        import runpy
        version, clock = runpy.run_path(str(REPO / "scripts/pack.py"))["version"], []
        with patch("time.time", lambda: clock[-1]):
            made = []
            for moment in (1798156800, 1798156802, 1798243199, 1798243200, 1861315200):     # 差两秒、跨天、跨年
                clock.append(moment)
                made.append([int(n) for n in version().split(".")])
        self.assertEqual(made, sorted(made))
        self.assertEqual(len({tuple(m) for m in made}), len(made))
        self.assertTrue(all(n < 65535 for m in made for n in m))
        self.assertIn("VERSION", (REPO / "src/EmuWarden.csproj").read_text("utf-8"))

    def test_scan_says_when_personal_words_were_not_scanned(self):
        environment = {k: v for k, v in os.environ.items() if k != "EMUWARDEN_SCAN_WORDS"}
        code = ("import runpy, sys, pathlib; sys.argv = ['scan']; scan = runpy.run_path(%r); "
                "scan['main'].__globals__['words_file'] = lambda given: None; sys.exit(scan['main']())" % str(REPO / "scripts/scan_public.py"))
        done = subprocess.run([sys.executable, "-c", code], env=environment, capture_output=True, cwd=REPO)
        text = done.stdout.decode("utf-8")
        self.assertEqual(done.returncode, 2, text)
        self.assertIn("没扫个人词", text)


if __name__ == "__main__":
    unittest.main()
