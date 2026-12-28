using System.Net;
using System.Text.Json.Nodes;
using EmuWarden;

/// <summary>
/// 隔离实例碰不到真模拟器。只解析配置、只问判断函数，不启动任何实例、adb 或厂商命令行；
/// 「真的模拟器」是沙盒外面的空文件，假装是自动发现找到的。
/// </summary>
static class IsolationChecks
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    static string Why(Action work)
    {
        try { work(); return null; }
        catch (IsolationException e) { return e.Message; }
    }

    static string Touch(string dir, params string[] names)
    {
        foreach (var name in names)
        {
            string file = Path.Combine(dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, "");
        }
        return dir;
    }

    static readonly string[] Ld = { "ldconsole.exe", "adb.exe" }, MuMu = { @"nx_main\mumu-cli.exe", @"nx_main\adb.exe" };

    public static void Run(Action<string, Action> test, string root)
    {
        string box = Path.Combine(root, "iso-box"), outside = Path.Combine(root, "iso-outside"), app = Path.Combine(box, "app");
        string realLd = Path.Combine(outside, "LDPlayer9"), realMu = Path.Combine(outside, "MuMu");

        // finder：自动发现「找到」真模拟器。discovered 记它被问了几次
        AppPaths Make(Action<JsonObject> change = null, Dictionary<string, string> env = null, Action asked = null)
        {
            Touch(realLd, Ld);
            Touch(realMu, MuMu);
            var config = new JsonObject
            {
                ["Instance"] = "smoke-1", ["Sandbox"] = box, ["TestEmulatorProcess"] = "emutest-player.exe",
                ["DataDir"] = Path.Combine(box, "data"),
                ["LdPlayerDir"] = Touch(Path.Combine(box, "ld"), Ld), ["MuMuDir"] = Touch(Path.Combine(box, "mumu"), MuMu),
            };
            change?.Invoke(config);
            Directory.CreateDirectory(app);
            File.WriteAllText(Path.Combine(app, "paths.json"), config.ToJsonString());
            return new AppPaths(app, (env ?? new()).GetValueOrDefault, () => { asked?.Invoke(); return [realLd]; }, () => { asked?.Invoke(); return [realMu]; });
        }
        void Require(AppPaths p) => Isolation.Require(p, () => [realLd, realMu]);

        test("隔离：都写明、都在沙盒里才启动", () =>
        {
            var p = Make();
            Require(p);
            Assert(p.LdPlayerDir == Path.Combine(box, "ld") && p.MuMuDir == Path.Combine(box, "mumu"), "用配置的那两个");
        });

        test("隔离：配置的模拟器目录不能用时报错，本机装着真的也不去找（雷电、MuMu 各一遍）", () =>
        {
            int asked = 0;
            // 出事那次的样子：MuMuDir 指到了假雷电的目录，里面没有 mumu-cli.exe
            var p = Make(c => c["MuMuDir"] = Path.Combine(box, "ld"), asked: () => asked++);
            Assert(Why(() => _ = p.MuMuDir)?.Contains("不会去别处找") == true, "MuMu 应报错");
            Assert(Why(() => Require(p)) != null, "MuMu 不能用就不启动");
            p = Make(c => c["LdPlayerDir"] = Path.Combine(box, "mumu"), asked: () => asked++);
            Assert(Why(() => _ = p.LdPlayerDir)?.Contains("不会去别处找") == true, "雷电应报错");
            Assert(Why(() => Require(p)) != null, "雷电不能用就不启动");
            // 没写的就是没有
            p = Make(c => { c.Remove("MuMuDir"); c.Remove("LdPlayerDir"); }, asked: () => asked++);
            Assert(p.MuMuDir == null && p.LdPlayerDir == null, "没写就当没装");
            Assert(asked == 0, "一次都不许去自动发现");
            // 同样的配置，正式的管家照旧退到自动发现
            p = Make(c => { c.Remove("Instance"); c.Remove("Sandbox"); c.Remove("TestEmulatorProcess"); c["MuMuDir"] = Path.Combine(box, "ld"); });
            Assert(p.MuMuDir == realMu && !p.Isolated, "正式的不受影响");
        });

        test("隔离：模拟器目录、adb 落在沙盒外面就报错，经联接绕出去也算", () =>
        {
            Assert(Why(() => _ = Make(c => c["MuMuDir"] = realMu).MuMuDir)?.Contains("外面") == true, "MuMu 直接指到真的");
            Assert(Why(() => _ = Make(c => c["LdPlayerDir"] = realLd).LdPlayerDir)?.Contains("外面") == true, "雷电直接指到真的");
            Assert(Why(() => _ = Make(c => { c.Remove("Instance"); c.Remove("Sandbox"); c["LdPlayerDir"] = realLd; },
                new() { ["EMUWARDEN_SANDBOX"] = box }).LdPlayerDir)?.Contains("外面") == true, "只开着环境变量也一样");
            string link = Path.Combine(box, "link");
            var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{realMu}\"") { CreateNoWindow = true });
            made.WaitForExit();
            try { Assert(Why(() => _ = Make(c => c["MuMuDir"] = link).MuMuDir)?.Contains("外面") == true, "联接"); }
            finally { Directory.Delete(link); }
        });

        test("隔离：缺沙盒、实例名、假进程名，或沙盒和真实位置重叠，都不启动", () =>
        {
            foreach (var (what, change) in new (string, Action<JsonObject>)[]
            {
                ("没写 Sandbox", c => c.Remove("Sandbox")),
                ("没写 Instance", c => c.Remove("Instance")),
                ("Instance 写坏", c => c["Instance"] = @"带\斜杠"),
                ("没写假进程名", c => c.Remove("TestEmulatorProcess")),
                ("假进程名是真的", c => c["TestEmulatorProcess"] = "dnplayer.exe"),
                ("假进程名是真的", c => c["TestEmulatorProcess"] = "MuMuNxDevice.exe"),
                ("数据目录在外面", c => c["DataDir"] = Path.Combine(outside, "data")),
                ("设备锁在外面", c => c["LockFile"] = Path.Combine(outside, "x.lock")),
                ("沙盒包住了真模拟器", c => c["Sandbox"] = root),
                ("沙盒就是真模拟器", c => c["Sandbox"] = realMu),
            })
                Assert(Why(() => Require(Make(change)))?.Contains("没有启动") == true, what);
            Assert(AppPaths.RealEmulators().All(d => Why(() => Isolation.Require(Make(c => c["Sandbox"] = d))) != null), "本机真装着的也算重叠");
        });

        test("隔离：键名不分大小写；写空、写错、写重的不启动，绝不连到正式的管道", () =>
        {
            const string pipe = "EmuWarden.Control.v2", quit = @"Local\EmuWarden.Quit";
            string file = Path.Combine(app, "paths.json");
            JsonObject Now() => JsonNode.Parse(File.ReadAllText(file)).AsObject();
            AppPaths Open(JsonObject data, Dictionary<string, string> env = null)
            {
                File.WriteAllText(file, data.ToJsonString());
                var p = new AppPaths(app, (env ?? new()).GetValueOrDefault, () => [realLd], () => [realMu]);
                Require(p);
                return p;
            }
            foreach (var spell in new Func<string, string>[] { s => s.ToLowerInvariant(), s => s.ToUpperInvariant() })
            {
                Make();
                var p = Open(new JsonObject(Now().Select(kv => KeyValuePair.Create(spell(kv.Key), kv.Value?.DeepClone()))));
                Assert(p.Scoped(pipe) == pipe + ".smoke-1" && p.Scoped(quit) == quit + ".smoke-1", "用自己的管道和退出信号");
                Assert(p.LdPlayerDir == Path.Combine(box, "ld") && p.MuMuDir == Path.Combine(box, "mumu"), "用自己的假目录");
            }
            foreach (var (what, change) in new (string, Action<JsonObject>)[]
            {
                ("Sandbox 留空又没写 Instance", d => { d["Sandbox"] = ""; d.Remove("Instance"); d.Remove("TestEmulatorProcess"); }),
                ("空白", d => d["Sandbox"] = "  "), ("null", d => d["Instance"] = null), ("数字", d => d["TestEmulatorProcess"] = 1),
                ("小写也空", d => { d.Remove("Sandbox"); d["sandbox"] = ""; }), ("写错一个字", d => d["Sandbx"] = "x"), ("写了两遍", d => d["instance"] = "other"),
            })
            {
                Make();
                var data = Now();
                change(data);
                Assert(Why(() => Open(data).Scoped(pipe))?.Contains("没有启动") == true, what);
            }
            // 一个隔离的键都认不出来：不当成正式的打开；开着沙盒时按隔离实例报
            bool refused = false;
            try { Open(new JsonObject { ["Instnce"] = "a", ["Sandbx"] = "b" }); } catch (InvalidDataException) { refused = true; }
            Assert(refused, "认不出的键");
            Assert(Why(() => Open(new JsonObject { ["Instnce"] = "a" }, new() { ["EMUWARDEN_SANDBOX"] = box })) != null, "开着沙盒");
        });

        test("隔离：真 adb、真厂商命令行拷进沙盒也不认", () =>
        {
            string adb = Path.Combine(box, "ld", "adb.exe"), cli = Path.Combine(box, "mumu", "nx_main", "mumu-cli.exe");
            var p = Make();
            try
            {
                File.WriteAllText(adb, "MZ..ANDROID_ADB_SERVER_PORT..");
                Assert(Why(() => Require(p))?.Contains("是真的") == true, "不启动");
                Assert(Why(() => Isolation.CheckProgram(adb, p))?.Contains("是真的") == true, "不运行");
                File.WriteAllText(adb, "MZ fake");
                Require(p);
                Isolation.CheckProgram(adb, p);
                string vendor = Path.Combine(outside, "Vendor");
                File.WriteAllText(Path.Combine(Touch(vendor, MuMu), "nx_main", "mumu-cli.exe"), "MZ vendor tool");
                File.WriteAllText(cli, "MZ vendor tool");
                Assert(Isolation.IsReal(cli, () => [vendor]), "和装着的一模一样");
                Assert(!Isolation.IsReal(adb, () => [vendor]), "假的照用");
            }
            finally { File.WriteAllText(adb, ""); File.WriteAllText(cli, ""); }
        });

        test("隔离：端口没写明自己的就不启动，免得抢 5037、退出时结束正式的上游 adb", () =>
        {
            var p = Make();
            EmuConfig Ports(int gateway, int upstream, int web) => new() { GatewayPort = gateway, UpstreamPort = upstream, WebPort = web };
            Assert(Why(() => Isolation.RequirePorts(p, Ports(23001, 23002, 23003))) == null, "自己的端口");
            Assert(Why(() => Isolation.RequirePorts(p, new EmuConfig())) != null, "默认值");
            foreach (var bad in new[] { Ports(5037, 23002, 23003), Ports(23001, 15037, 23003), Ports(23001, 23002, 6820), Ports(23001, 5555, 23003), Ports(16384, 23002, 23003) })
                Assert(Why(() => Isolation.RequirePorts(p, bad)) != null, $"{bad.GatewayPort} {bad.UpstreamPort} {bad.WebPort}");
            Assert(Why(() => Isolation.RequirePorts(Make(c => { c.Remove("Instance"); c.Remove("Sandbox"); c.Remove("TestEmulatorProcess"); }), new EmuConfig())) == null, "正式的照用默认");
        });

        test("隔离：端口被沙盒外面的程序占着就不共用、不请它退出", () =>
        {
            var p = Make();
            uint lo = BitConverter.ToUInt32(IPAddress.Loopback.GetAddressBytes());
            // 随便一个肯定在沙盒外面的进程
            using var explorer = System.Diagnostics.Process.GetProcessesByName("svchost").First();
            Assert(!Isolation.MayUsePort(4000, p, () => [new ListenRow(lo, 4000, explorer.Id)]), "外面的程序占着");
            Assert(Isolation.MayUsePort(4000, p, () => [new ListenRow(lo, 4000, Environment.ProcessId), new ListenRow(lo, 4001, explorer.Id)]), "自己听着的");
            Assert(Isolation.MayUsePort(4000, p, () => []), "没人听");
            Assert(!Isolation.OwnsProcess(explorer.Id, p), "外面的进程不归它关");
        });

        test("隔离：adb、厂商命令行、Herdr 不在沙盒里就不运行，也不从环境变量和 PATH 捡", () =>
        {
            var p = Make();
            foreach (var exe in new[] { Path.Combine(realLd, "adb.exe"), Path.Combine(realMu, "nx_main", "mumu-cli.exe"), "adb.exe" })
                Assert(Why(() => Isolation.CheckProgram(exe, p))?.Contains("没有运行") == true, exe);
            Assert(Why(() => Isolation.CheckProgram(Path.Combine(box, "ld", "adb.exe"), p)) == null, "沙盒里的照常");
            // 真正运行的那一处也接上了闸：测试程序的沙盒是临时目录，系统的 cmd 在外面
            Assert(Why(() => ExternalCommand.Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0", 5000)) != null, "ExternalCommand");
            string herdr = Path.Combine(Touch(outside, "herdr.exe"), "herdr.exe");
            Assert(Make(env: new() { ["HERDR_BIN_PATH"] = herdr, ["PATH"] = outside }).HerdrExe == null, "不捡外面的 Herdr");
        });

        test("隔离：开机、关机、连接只能落到沙盒里的假模拟器", () =>
        {
            // 开关机和 connect 全走 ExternalCommand，配置里的程序只能来自 FirstDir；这里把最后一道也验了。路径在测试的沙盒外面，本来也不存在
            string elsewhere = Path.Combine(Path.GetTempPath(), "emuwarden-nowhere-" + Guid.NewGuid().ToString("N"));
            foreach (var (exe, args) in new[]
            {
                ("ldconsole.exe", "launch --index 0"), ("ldconsole.exe", "quit --index 0"),
                ("mumu-cli.exe", "control --vmindex 0 shutdown"), ("adb.exe", "connect 127.0.0.1:5555"),
            })
                Assert(Why(() => ExternalCommand.Run(Path.Combine(elsewhere, exe), args, 1000))?.Contains("没有运行") == true, exe + " " + args);
            // 不是沙盒里的进程，不发关机命令，也不结束它
            using var outsider = System.Diagnostics.Process.GetProcessesByName("svchost").First();
            var real = new TargetResolver.EmuWindow { Kind = "ld", Index = 0, Pid = outsider.Id, Proc = "dnplayer.exe" };
            foreach (var key in new[] { "ld:0", "mumu:0", "test:0" })
                Assert(EmulatorCommands.Close(new EmuConfig(), key, real, true, Make()) == "不是这个隔离实例的模拟器，没有关", key);
        });

        test("测试程序自己也找不到真模拟器：不查注册表和各个盘", () =>
        {
            Assert(AppPaths.Current.LdPlayerDir == null && AppPaths.Current.MuMuDir == null && new EmuConfig().PreferredAdbExe == null, "测试进程");
            string bare = Path.Combine(box, "bare");
            Directory.CreateDirectory(bare);
            var plain = new AppPaths(bare, _ => null);
            Assert(plain.LdPlayerDir == null && plain.MuMuDir == null, "没配置就是没有");
        });

        test("上游 adb 的启动参数：隔离时不许它自己往上扫本机模拟器", () =>
        {
            using var gw = new AdbGateway(new EmuConfig { EnableGateway = false, UpstreamPort = 25001 }, new DeviceManager(new EmuConfig { EnableGateway = false }, new TargetResolver()));
            Assert(gw.UpstreamStartInfo("adb.exe").Environment["ADB_LOCAL_TRANSPORT_MAX_PORT"] == "5553", "扫描上限在 5555 以下");
        });
    }
}
