"""总闸：测试在跑的时候，要写的路径或注册表键落在真实位置就直接报错，什么都不写。"""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import winreg

from sandbox import REPO, Sandboxed
import installing
import mcp_clients
import places
from places import RealPlaceError, SetupError, emuwarden_paths
import procs


class NoSandbox(unittest.TestCase):
    """忘了设临时目录的测试：固定位置一个都写不进去。"""

    def setUp(self):
        self.local = Path(emuwarden_paths.real_local_app_data())
        clean = patch.dict(os.environ, {"LOCALAPPDATA": str(self.local)})
        clean.start()
        self.addCleanup(clean.stop)
        os.environ.pop("EMUWARDEN_SANDBOX", None)

    def test_every_fixed_place_is_refused(self):
        self.assertTrue(places.testing())
        root = self.local / "Programs/EmuWarden"
        state = self.local / "EmuWarden"
        before = sorted(p.name for p in state.iterdir()) if state.is_dir() else None
        for work in (lambda: places.write_json(places.location_file(), {}),
                     lambda: places.write_json(root / "install.json", {}),
                     lambda: places.remove(self.local / "AgentConsole/plugins/emulators"),
                     lambda: installing.move(root / "mcp", root / ".old/mcp", root),
                     lambda: installing.install(None, root),
                     lambda: installing.only_one().__enter__(),
                     lambda: installing.link_page(root, self.local / "AgentConsole/plugins/emulators"),
                     lambda: procs.start_tray(root), lambda: procs.stop_tray(root),
                     lambda: mcp_clients._save(root, []),
                     lambda: mcp_clients._run("codex", None, ["mcp", "list"])):
            with self.assertRaises(RealPlaceError):
                work()
        self.assertEqual(sorted(p.name for p in state.iterdir()) if state.is_dir() else None, before)
        self.assertFalse(root.exists() and not before)

    def test_registry_key_of_the_real_autostart_is_refused(self):
        self.assertEqual(places.run_key(), r"Software\Microsoft\Windows\CurrentVersion\Run")
        with patch.object(winreg, "DeleteValue") as delete, self.assertRaises(RealPlaceError):
            places.forget_registered_exe()
        delete.assert_not_called()

    def test_mcp_side_lock_and_screenshots_are_refused(self):
        code = ("import sys; sys.path.insert(0, sys.argv[1]); import legacy_guard\n"
                "try:\n  with legacy_guard.maintenance_range(): pass\n"
                "except RuntimeError as e: print(type(e).__name__)")
        with tempfile.TemporaryDirectory() as folder:
            script = Path(folder, "test_probe.py")      # 名字是 test_ 开头就算测试
            script.write_text(code, encoding="utf-8")
            done = subprocess.run([sys.executable, str(script), str(REPO / "emuwarden_mcp")], capture_output=True, text=True)
        self.assertEqual(done.stdout.strip(), "RealPlaceError", done.stderr)


class WithSandbox(Sandboxed):
    def test_changing_the_environment_does_not_move_the_real_places(self):
        before = emuwarden_paths.real_places()
        with patch.dict(os.environ, {"USERPROFILE": str(self.user), "LOCALAPPDATA": str(self.local)}):
            self.assertEqual(emuwarden_paths.real_places(), before)
            self.assertEqual(places.may_write(self.box / "x"), self.box / "x")

    def test_fixed_places_follow_the_sandbox(self):
        self.assertEqual(places.location_file(), self.local / "EmuWarden/location.json")
        self.assertEqual(places.find_root(write=True), self.local / "Programs/EmuWarden")
        self.assertEqual(places.run_key(), "Software\\EmuWarden-Test\\" + self.box.name)
        self.assertEqual(places.paths_of(self.box / "app").data_dir, self.local / "EmuWarden")
        for client in mcp_clients.CLIENTS:
            self.assertTrue(mcp_clients.config_file(client, None).is_relative_to(self.user), client)

    def test_outside_and_links_leading_outside_are_refused(self):
        with tempfile.TemporaryDirectory() as other:
            import _winapi
            _winapi.CreateJunction(other, str(self.box / "link"))
            for path in (Path(other, "x.json"), self.box / "link/x.json"):
                with self.subTest(path=path), self.assertRaises(RealPlaceError):
                    places.write_json(path, {})
            self.assertEqual(os.listdir(other), [])
            os.rmdir(self.box / "link")

    def test_sandbox_may_not_overlap_a_real_place(self):
        local = emuwarden_paths.real_local_app_data()
        for folder in (Path(local, "EmuWarden"), Path(local, "Programs"), Path(local).anchor):
            with self.subTest(folder=folder), patch.dict(os.environ, {"EMUWARDEN_SANDBOX": str(folder)}), \
                    self.assertRaises(RealPlaceError):
                places.may_write(Path(folder, "x"))

    def test_sandbox_may_not_overlap_a_real_emulator(self):
        with tempfile.TemporaryDirectory() as folder:
            real = Path(os.path.realpath(folder), "MuMu")
            (real / "nx_main").mkdir(parents=True)
            (real / "nx_main/mumu-cli.exe").write_bytes(b"")
            self.patch(emuwarden_paths, "_discover_mumu", lambda env: [str(real)])
            for box in (real, real / "nx_main", real.parent):
                with self.subTest(box=box), patch.dict(os.environ, {"EMUWARDEN_SANDBOX": str(box)}), self.assertRaises(RealPlaceError):
                    places.may_write(box / "x")

    def test_program_in_the_sandbox_is_not_run_with_an_incomplete_setup(self):
        """没写 Instance 的那份会以正式的身份起来，--quit 会把正式的退掉。"""
        root = self.box / "app"
        root.mkdir()
        run, popen = self.patch(subprocess, "run"), self.patch(subprocess, "Popen")
        self.patch(procs, "trays", return_value=[True])
        for work in (lambda: procs.start_tray(root), lambda: procs.stop_tray(root),
                     lambda: installing.link_page(root, self.box / "page")):
            with self.assertRaisesRegex(SetupError, "Instance"):
                work()
        run.assert_not_called()
        popen.assert_not_called()

        places.write_json(root / "paths.json", {"Instance": "t1", "TestEmulatorProcess": "emutest-player.exe",
                                                "DataDir": str(self.box / "data")})
        places.write_json(self.box / "data/config.json", {"GatewayPort": 23001, "UpstreamPort": 23002, "WebPort": 23003})
        procs.start_tray(root)
        self.assertEqual(popen.call_args.args[0][1], str(root / "EmuWarden.exe"))

    def test_real_client_commands_are_never_found(self):
        self.assertIsNone(mcp_clients._program("codex"))
        self.fake_clients("codex")
        self.assertTrue(Path(mcp_clients._program("codex")).is_relative_to(self.box))


class Production(unittest.TestCase):
    def test_guard_is_off_outside_tests(self):
        env = {k: v for k, v in os.environ.items() if k != "EMUWARDEN_SANDBOX"}
        code = ("import sys, unittest; sys.path.insert(0, sys.argv[1]); import places\n"
                "print(places.testing(), places.may_write(r'C:\\anywhere'))")
        done = subprocess.run([sys.executable, "-c", code, str(REPO / "setup")], env=env, capture_output=True, text=True)
        self.assertEqual(done.stdout.split(), ["False", r"C:\anywhere"], done.stderr)


if __name__ == "__main__":
    unittest.main()
