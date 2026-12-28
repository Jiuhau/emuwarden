"""Path resolution on the MCP side; mirrors the AppPaths checks in tests/Program.cs."""
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "emuwarden_mcp"))
import emuwarden_paths
from emuwarden_paths import IsolationError, Paths, require_isolated
import devices
import lease_pipe


class PathResolution(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.local = str(self.root / "local")

    def paths(self, *ld, **env):
        return Paths(self.root / "app", env={"LOCALAPPDATA": self.local, **env},
                     ld_found=lambda: ld, mumu_found=lambda: ())

    def write(self, name, data):
        file = self.root / name
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(data if isinstance(data, str) else json.dumps(data), encoding="utf-8")
        return str(file.parent)

    def test_missing_config_uses_neutral_defaults(self):
        found = self.paths()
        self.assertEqual(found.data_dir, Path(self.local) / "EmuWarden")
        self.assertEqual(found.lock_file, Path(self.local) / "emu-update.lock")
        self.assertEqual(found.cache_dir, found.data_dir / "cache")
        self.assertIsNone(found.ld_dir)
        self.assertFalse((found.emulator_dirs()[0] / "ldconsole.exe").exists())
        ld = self.write("ld/ldconsole.exe", "")
        self.assertEqual(self.paths(str(self.root / "nowhere"), ld).ld_dir, Path(ld))

    def test_custom_config_priority(self):
        data = self.root / "data"
        first, second = self.write("a/ldconsole.exe", ""), self.write("b/ldconsole.exe", "")
        self.write("data/config.json", {"LdPlayerDir": second, "CacheDir": str(self.root / "c2")})
        self.write("app/paths.json", {"DataDir": str(data), "LockFile": str(self.root / "x.lock"), "LdPlayerDir": first})
        found = self.paths(second)
        self.assertEqual((found.data_dir, found.lock_file), (data, self.root / "x.lock"))
        self.assertEqual((found.ld_dir, found.cache_dir), (Path(first), self.root / "c2"))

    def test_optional_integrations_and_instance(self):
        found = self.paths()
        self.assertIsNone(found.agent_registry_dir)
        self.assertEqual((found.instance, found.gateway_port), (None, 5037))
        self.write("app/paths.json", {"Instance": "smoke-1", "DataDir": str(self.root / "d")})
        self.write("d/config.json", {"GatewayPort": 25037, "AgentRegistryDir": str(self.root / "reg")})
        found = self.paths()
        self.assertEqual((found.instance, found.gateway_port), ("smoke-1", 25037))
        self.assertEqual(found.agent_registry_dir, self.root / "reg")

    def test_auto_reverse_ports(self):
        self.write("app/paths.json", {"AutoReversePorts": [1, 65535]})
        self.paths()
        for bad in (None, 1, [True], [0], [65536], [1.5], ["8080"]):
            self.write("app/paths.json", {"AutoReversePorts": bad})
            with self.assertRaisesRegex(ValueError, "AutoReversePorts"):
                self.paths()

    def test_broken_paths_file_is_an_error(self):
        self.write("app/paths.json", "{bad")
        with self.assertRaises(ValueError):
            self.paths()


class Isolated(unittest.TestCase):
    """
    隔离实例碰不到真模拟器，和 tests/IsolationChecks.cs 一一对应。「真的模拟器」是沙盒外面的空文件，假装是自动发现找到的。
    只解析配置、只看会怎么跑，不启动任何实例、adb 或厂商命令行。
    """

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.box, outside = self.root / "box", self.root / "outside"
        self.real_ld, self.real_mumu = outside / "LDPlayer9", outside / "MuMu"
        for ld, mumu in ((self.box / "ld", self.box / "mumu"), (self.real_ld, self.real_mumu)):
            for file in (ld / "ldconsole.exe", ld / "adb.exe", mumu / "nx_main/mumu-cli.exe", mumu / "nx_main/adb.exe"):
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(b"")
        self.asked = []

    def make(self, ports=(23001, 23002, 23003), env=None, **change):
        """change 里的 None 是不写这一项。"""
        data = {"Instance": "smoke-1", "Sandbox": self.box, "TestEmulatorProcess": "emutest-player.exe",
                "DataDir": self.box / "data", "LdPlayerDir": self.box / "ld", "MuMuDir": self.box / "mumu"} | change
        app = self.box / "app"
        for folder in (app, self.box / "data"):
            folder.mkdir(exist_ok=True)
        (app / "paths.json").write_text(json.dumps({k: str(v) for k, v in data.items() if v is not None}), "utf-8")
        (self.box / "data/config.json").write_text(
            json.dumps(dict(zip(("GatewayPort", "UpstreamPort", "WebPort"), ports))), "utf-8")
        return Paths(app, env=env or {}, ld_found=lambda: self.asked.append("ld") or [str(self.real_ld)],
                     mumu_found=lambda: self.asked.append("mumu") or [str(self.real_mumu)])

    def require(self, paths):
        require_isolated(paths, real=[str(self.real_ld), str(self.real_mumu)])

    def test_everything_named_and_inside_the_sandbox_is_accepted(self):
        paths = self.make()
        self.require(paths)
        self.assertEqual((paths.ld_dir, paths.mumu_dir, paths.gateway_port), (self.box / "ld", self.box / "mumu", 23001))

    def test_unusable_folder_is_an_error_even_with_a_real_emulator_installed(self):
        # 出事那次的样子：MuMuDir 指到了假雷电的目录，里面没有 mumu-cli.exe
        for key, name, wrong in (("MuMuDir", "mumu_dir", "ld"), ("LdPlayerDir", "ld_dir", "mumu")):
            with self.subTest(key=key):
                paths = self.make(**{key: self.box / wrong})
                for work in (lambda: getattr(paths, name), paths.emulator_dirs, lambda: self.require(paths)):
                    with self.assertRaisesRegex(IsolationError, "不会去别处找"):
                        work()
        paths = self.make(LdPlayerDir=None, MuMuDir=None)
        self.assertEqual((paths.ld_dir, paths.mumu_dir), (None, None))
        for folder in paths.emulator_dirs():        # 厂商的默认目录里可能真装着
            self.assertTrue(folder.is_relative_to(self.box) and not folder.exists(), folder)
        self.assertEqual(self.asked, [], "一次都不许去自动发现")
        normal = dict(Instance=None, Sandbox=None, TestEmulatorProcess=None)
        paths = self.make(MuMuDir=self.box / "ld", **normal)
        self.assertEqual((paths.mumu_dir, paths.isolated), (self.real_mumu, False), "正式的不受影响")
        require_isolated(paths)

    def test_folders_outside_the_sandbox_are_refused_also_through_a_link(self):
        import _winapi
        link = self.box / "link"
        _winapi.CreateJunction(str(self.real_mumu), str(link))
        self.addCleanup(os.rmdir, link)
        env_only = dict(Instance=None, Sandbox=None, TestEmulatorProcess=None, env={"EMUWARDEN_SANDBOX": str(self.box)})
        for name, change in (("mumu_dir", dict(MuMuDir=self.real_mumu)), ("ld_dir", dict(LdPlayerDir=self.real_ld)),
                             ("mumu_dir", dict(MuMuDir=link)), ("ld_dir", dict(LdPlayerDir=self.real_ld, **env_only)),
                             ("ld_dir", dict(Sandbox=None))):
            with self.subTest(change=change), self.assertRaisesRegex(IsolationError, "外面"):
                getattr(self.make(**change), name)

    def test_anything_missing_or_overlapping_does_not_start(self):
        outside = self.root / "outside"
        for change in (dict(Sandbox=None), dict(Instance=None), dict(Instance="带\\斜杠"), dict(TestEmulatorProcess=None),
                       dict(TestEmulatorProcess="dnplayer.exe"), dict(TestEmulatorProcess="MuMuNxDevice.exe"),
                       dict(DataDir=outside / "data"), dict(LockFile=outside / "x.lock"), dict(CacheDir=outside / "cache"),
                       dict(Sandbox=self.root), dict(Sandbox=self.real_mumu),
                       dict(ports=()), dict(ports=(5037, 23002, 23003)), dict(ports=(23001, 15037, 23003)),
                       dict(ports=(23001, 23002, 6820)), dict(ports=(23001, 5555, 23003)), dict(ports=(16384, 23002, 23003))):
            with self.subTest(change=change), self.assertRaisesRegex(IsolationError, "不能启动"):
                self.require(self.make(**change))

    def pipe(self, paths):
        with patch.object(lease_pipe, "paths", lambda: paths):
            return lease_pipe._pipe_name()

    def rewrite(self, change):
        """照现在的 paths.json 改一改再写回去。"""
        file = self.box / "app/paths.json"
        file.write_text(json.dumps(change(json.loads(file.read_text("utf-8")))), "utf-8")

    def test_key_names_ignore_case_and_never_reach_the_real_manager(self):
        self.make()
        for spell in (str.lower, str.upper):
            self.rewrite(lambda data: {spell(k): v for k, v in data.items()})
            paths = Paths(self.box / "app", env={}, ld_found=lambda: [str(self.real_ld)], mumu_found=lambda: [str(self.real_mumu)])
            self.require(paths)
            self.assertEqual((paths.ld_dir, paths.mumu_dir), (self.box / "ld", self.box / "mumu"))
            self.assertTrue(self.pipe(paths).endswith(".smoke-1"))

    def test_blank_unknown_or_repeated_keys_are_refused(self):
        """当没看见的话，这份就成了正式的：连正式的管道、找真模拟器，退出命令会关掉正式的管家。"""
        def drop(*names):
            return lambda data: {k: v for k, v in data.items() if k not in names}
        for name, change in (
                ("留空又没写 Instance", lambda d: drop("Instance", "TestEmulatorProcess")(d) | {"Sandbox": ""}),
                ("空白", lambda d: d | {"sandbox".title(): "  "}), ("null", lambda d: d | {"Instance": None}),
                ("数字", lambda d: d | {"TestEmulatorProcess": 1}), ("小写也空", lambda d: drop("Sandbox")(d) | {"sandbox": ""}),
                ("写错一个字", lambda d: d | {"Sandbx": "x"}), ("写了两遍", lambda d: d | {"instance": "other"})):
            with self.subTest(name=name):
                self.make()
                self.rewrite(change)
                with self.assertRaises(IsolationError):
                    self.pipe(Paths(self.box / "app", env={}))
        self.make()
        self.rewrite(lambda d: {"Instnce": "a", "Sandbx": "b"})     # 一个都认不出来：不当成正式的打开
        with self.assertRaisesRegex(ValueError, "Instnce"):
            Paths(self.box / "app", env={})
        with self.assertRaises(IsolationError):
            Paths(self.box / "app", env={"EMUWARDEN_SANDBOX": str(self.box)})

    def test_real_programs_copied_into_the_sandbox_are_refused(self):
        adb, cli = self.box / "ld/adb.exe", self.box / "mumu/nx_main/mumu-cli.exe"
        for file, content in ((adb, b"MZ..ANDROID_ADB_SERVER_PORT.."), (cli, b"MZ vendor")):
            with self.subTest(file=file):
                paths = self.make()
                (self.real_mumu / "nx_main/mumu-cli.exe").write_bytes(b"MZ vendor")
                file.write_bytes(content)
                with patch.object(emuwarden_paths, "real_emulators", lambda: [str(self.real_mumu)]):
                    for work in (lambda: self.require(paths), lambda: paths.may_run(file)):
                        with self.assertRaisesRegex(IsolationError, "是真的"):
                            work()
                file.write_bytes(b"MZ fake")
                self.assertEqual(paths.may_run(file), file)

    def test_smoke_ports_avoid_the_refused_ranges(self):
        from unittest.mock import MagicMock
        sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "smoke"))
        import smoke
        offered = [5037, 5600, 16384, 18431, 23001, 6820, 7555, 15037, 23002, 23003]
        with patch.object(smoke.socket, "socket", side_effect=lambda: MagicMock(**{"getsockname.return_value": ("127.0.0.1", offered.pop(0))})):
            self.assertEqual(smoke.free_ports(3), [23001, 23002, 23003])

    def test_gateway_port_never_falls_back_to_the_real_one(self):
        for ports in ((), (5037,), (5555,)):
            with self.subTest(ports=ports), self.assertRaises(IsolationError):
                self.make(ports=ports).gateway_port
        bare = self.make(ports=(), Instance=None, TestEmulatorProcess=None)
        self.assertEqual(bare.gateway_port, 0)

    def test_programs_outside_the_sandbox_are_not_run_and_adb_gets_its_own_port(self):
        paths = self.make()
        dirty = {"ANDROID_ADB_SERVER_PORT": "5037", "ADB_SERVER_SOCKET": "tcp:127.0.0.1:5037", "ANDROID_ADB_SERVER_ADDRESS": "127.0.0.1"}
        with patch.object(devices, "paths", lambda: paths), patch.object(devices.subprocess, "run") as run, \
                patch.dict(os.environ, dirty):
            run.return_value.returncode, run.return_value.stdout = 0, b""
            for exe in (self.real_ld / "adb.exe", self.real_mumu / "nx_main/mumu-cli.exe", "adb.exe"):
                with self.subTest(exe=exe), self.assertRaisesRegex(IsolationError, "没有运行"):
                    devices._run([exe, "devices"])
            run.assert_not_called()
            devices._run([self.box / "ld/adb.exe", "devices"])
        env = run.call_args.kwargs["env"]
        self.assertEqual((env["ANDROID_ADB_SERVER_PORT"], env["ADB_LOCAL_TRANSPORT_MAX_PORT"]), ("23001", "5553"))
        self.assertFalse({"ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_ADDRESS"} & env.keys())

    def test_control_pipe_of_the_real_manager_is_never_opened(self):
        for change, want in ((dict(), r"\\.\pipe\EmuWarden.Control.v2.smoke-1"), (dict(Instance=None), None)):
            with self.subTest(change=change), patch.object(lease_pipe, "paths", lambda: self.make(**change)):
                self.assertEqual(lease_pipe._pipe_name(), want)
        with self.assertRaisesRegex(lease_pipe.PipeError, "没写 Instance"):
            lease_pipe._connect(None, float("inf"), None)

    def test_the_tests_themselves_cannot_find_a_real_emulator(self):
        with patch.object(emuwarden_paths, "_discover_ld", side_effect=AssertionError("去找真的了")), \
                patch.object(emuwarden_paths, "_discover_mumu", side_effect=AssertionError("去找真的了")):
            # 连正式那份 config.json 里写明的也不认
            self.make(Instance=None, Sandbox=None, TestEmulatorProcess=None, LdPlayerDir=self.real_ld, MuMuDir=self.real_mumu)
            paths = Paths(self.box / "app", env={})
            self.assertEqual((paths.ld_dir, paths.mumu_dir, paths.gateway_port), (None, None, 0))
        for program in (devices.LDCLI, devices.MUCLI, devices.ADB):
            self.assertFalse(program.exists(), program)


if __name__ == "__main__":
    unittest.main()
