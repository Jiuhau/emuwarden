using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using EmuWarden;

/// <summary>中控台插件：本机数据接口、读取子进程、登记与移除。只用临时目录和临时端口。</summary>
static class ConsolePluginChecks
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    static string Temp(string root, string name)
    {
        string dir = Path.Combine(root, "plugin-" + name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <param name="host">null 用本机地址；空串表示不带 Host</param>
    internal static (int Status, string Body) Http(int port, string path, string auth, string host = null, string method = "GET")
    {
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        stream.ReadTimeout = 20000;
        var request = new StringBuilder($"{method} {path} HTTP/1.1\r\n");
        if (host != "") request.Append($"Host: {host ?? $"127.0.0.1:{port}"}\r\n");
        if (auth != null) request.Append($"Authorization: {auth}\r\n");
        stream.Write(Encoding.ASCII.GetBytes(request.Append("\r\n").ToString()));
        string reply = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
        return (int.Parse(reply.Split(' ')[1]), reply[(reply.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
    }

    static Task<string> Fixed(string json) => Task.FromResult(json);

    static string Read(Func<object> status, TimeSpan limit, string program, params string[] args) =>
        ConsoleView.Read(program, args, status, limit, CancellationToken.None).GetAwaiter().GetResult();

    public static void Run(Action<string, Action> test, string root)
    {
        test("数据接口：只听回环，没带令牌、令牌错、非本机地址都拒绝，令牌只给当前用户且不进日志", () =>
        {
            string data = Temp(root, "api");
            using var api = WebApi.TryStart(data, FreePort(), _ => Fixed("{\"ok\":true,\"devices\":[]}"));
            Assert(api != null, "接口应起来");
            string file = Path.Combine(data, WebApi.TokenFileName), token = File.ReadAllText(file);
            string auth = "Bearer " + token;
            Assert(token.Length == 64, "令牌长度");

            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(e => e.Port == api.Port).ToArray();
            Assert(listeners.Length == 1 && listeners[0].Address.Equals(IPAddress.Loopback), "只能监听 127.0.0.1：" + string.Join(",", listeners.Select(l => l.Address)));

            Assert(Http(api.Port, "/emulators", null).Status == 401, "没带令牌");
            Assert(Http(api.Port, "/health", null).Status == 401, "健康检查也要令牌");
            Assert(Http(api.Port, "/emulators", "Bearer " + new string('0', 64)).Status == 401, "令牌错");
            Assert(Http(api.Port, "/emulators", token).Status == 401, "缺 Bearer");
            Assert(Http(api.Port, "/emulators", auth, host: $"evil.example:{api.Port}").Status == 403, "别的域名");
            Assert(Http(api.Port, "/emulators", auth, host: "127.0.0.1:1").Status == 403, "端口对不上");
            Assert(Http(api.Port, "/emulators", auth, host: "").Status == 403, "不带 Host");
            Assert(Http(api.Port, "/emulators", auth, method: "POST").Status == 405, "只读");
            Assert(Http(api.Port, "/other", auth).Status == 404, "没有的接口");
            var health = Http(api.Port, "/health", auth);
            Assert(health.Status == 200 && health.Body == $"{{\"ok\":true,\"version\":\"{AppPaths.Version}\"}}", "健康检查带版本号：" + health.Body);
            var view = Http(api.Port, "/emulators", auth, host: $"localhost:{api.Port}");
            Assert(view.Status == 200 && view.Body.Contains("devices"), "正常读取");
            foreach (var reply in new[] { health.Body, view.Body, Http(api.Port, "/emulators", "Bearer x").Body })
                Assert(!reply.Contains(token), "回复里不能带令牌");

            var lan = Dns.GetHostAddresses(Dns.GetHostName())
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
            if (lan != null)
            {
                using var outside = new TcpClient();
                bool connected;
                try { connected = outside.ConnectAsync(lan, api.Port).Wait(TimeSpan.FromSeconds(3)) && outside.Connected; }
                catch (AggregateException) { connected = false; }
                Assert(!connected, "用本机的局域网地址不该连得上");
            }

            var security = new FileInfo(file).GetAccessControl();
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            using var me = WindowsIdentity.GetCurrent();
            Assert(security.AreAccessRulesProtected, "不能继承上级目录的权限");
            Assert(rules.Length == 1 && rules[0].IdentityReference.Equals(me.User), "只应有当前用户一条权限");

            foreach (var log in Directory.Exists(Log.Dir) ? Directory.GetFiles(Log.Dir) : Array.Empty<string>())
                Assert(!File.ReadAllText(log).Contains(token), "日志里不能有令牌");
        });

        test("数据接口：端口被占换一个，页面说明跟着改、令牌放进页面文件夹；关掉后还原得一字不差", () =>
        {
            string data = Temp(root, "port"), page = PagePackage(Temp(root, "port-page"));
            string manifest = Path.Combine(page, "plugin.json"), copy = Path.Combine(page, WebApi.TokenFileName);
            var busy = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            busy.Start();
            int taken = ((IPEndPoint)busy.LocalEndpoint).Port;
            try
            {
                ConsolePlugin.Link(page, data, taken);
                string placed = File.ReadAllText(manifest);
                Assert(placed.Contains($"http://127.0.0.1:{taken}\"") && !File.Exists(copy), "装的时候写上端口；管家没在跑就没有令牌");
                using var api = WebApi.TryStart(data, taken, _ => Fixed("{}"));
                Assert(api != null && api.Port != taken, "应换端口");
                Assert(WebApi.LastPort(data) == api.Port, "记下实际端口");
                ConsolePlugin.Attach(data, api.Port);
                Assert((string)JsonNode.Parse(File.ReadAllText(manifest))["api"]["url"] == $"http://127.0.0.1:{api.Port}", "说明里的端口要跟着改");
                Assert(File.ReadAllText(copy) == WebApi.Token(data), "令牌放进页面文件夹");
                var rules = new FileInfo(copy).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
                Assert(rules.Count == 1, "令牌只给当前用户");
                ConsolePlugin.Detach(data);
                Assert(File.ReadAllText(manifest) == placed && !File.Exists(copy), "退出后和装的时候一模一样");

                string first = WebApi.Token(data);
                // 中控台正读着旧令牌文件时重启：稍等就能换上
                var reader = new FileStream(Path.Combine(data, WebApi.TokenFileName), FileMode.Open, FileAccess.Read, FileShare.Read);
                _ = Task.Delay(150).ContinueWith(_ => reader.Dispose());
                using var again = WebApi.TryStart(data, api.Port, _ => Fixed("{}"));
                Assert(again != null && first != WebApi.Token(data), "令牌应换新");
            }
            finally { busy.Stop(); }
        });

        test("数据接口：读取出错回 500 后照常服务，数据目录写不了时不起也不抛，关掉后端口释放", () =>
        {
            string data = Temp(root, "broken");
            int calls = 0;
            var api = WebApi.TryStart(data, FreePort(), _ => ++calls == 1 ? throw new Exception("坏了") : Fixed("{\"ok\":true}"));
            string auth = "Bearer " + File.ReadAllText(Path.Combine(data, WebApi.TokenFileName));
            Assert(Http(api.Port, "/emulators", auth).Status == 500, "出错回 500");
            Assert(Http(api.Port, "/emulators", auth).Status == 200, "下一次照常");
            api.Dispose();
            var again = new TcpListener(IPAddress.Loopback, api.Port) { ExclusiveAddressUse = true };
            again.Start();
            again.Stop();

            string notADir = Path.Combine(data, "file");
            File.WriteAllText(notADir, "x");
            Assert(WebApi.TryStart(notADir, FreePort(), _ => Fixed("{}")) == null, "起不来返回 null");
        });

        test("读取子进程：状态走标准输入，超时、坏输出、起不来都回同样形状的数据并写明原因", () =>
        {
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var echoed = JsonNode.Parse(Read(() => new { marker = 41 }, TimeSpan.FromSeconds(10), cmd, "/c", "more"));
            Assert((int)echoed["marker"] == 41, "状态原样给到子进程");
            foreach (var (json, reason) in new[]
            {
                (Read(() => new { }, TimeSpan.FromSeconds(1), cmd, "/c", "ping -n 20 127.0.0.1 >nul"), "超时"),
                (Read(() => new { }, TimeSpan.FromSeconds(10), cmd, "/c", "echo oops"), "没有返回可读结果"),
                (Read(() => new { }, TimeSpan.FromSeconds(10), "Z:\\没有\\python.exe"), "启动 EmuWarden 读取程序失败"),
                (Read(() => throw new Exception("状态坏了"), TimeSpan.FromSeconds(10), cmd, "/c", "more"), "状态坏了"),
                (ConsoleView.Installed(Temp(root, "empty"), () => new { })(CancellationToken.None).Result, "找不到 EmuWarden 的读取程序"),
            })
            {
                var data = JsonNode.Parse(json);
                Assert((bool)data["ok"] == false && ((string)data["error"]).Contains(reason), reason + " ← " + json);
                Assert(data["devices"].AsArray().Count == 0 && (int)data["summary"]["total"] == 0, "形状一致");
            }
        });

        test("旧页面：按记录清掉以前拷进去的，只删自己写的文件；中控台装的、别人的都不动，也不再自己拷", () =>
        {
            string data = Temp(root, "legacy"), plugins = Temp(root, "legacy-console");
            string Old(string name, string token = @"C:\\x\\web-api-token")
            {
                string folder = Path.Combine(plugins, name);
                Directory.CreateDirectory(Path.Combine(folder, "ui"));
                File.WriteAllText(Path.Combine(folder, "plugin.json"), """{"id":"emulators","api":{"url":"http://127.0.0.1:1","tokenFile":"TOKEN"}}""".Replace("TOKEN", token));
                foreach (var file in new[] { "emulators.js", "emulators.css" }) File.WriteAllText(Path.Combine(folder, "ui", file), "x");
                return folder;
            }
            void Record(params string[] folders) => File.WriteAllText(Path.Combine(data, "console-plugin.json"), new JsonObject
                { ["folders"] = new JsonArray(folders.Select(f => (JsonNode)f).ToArray()) }.ToJsonString());

            string old = Old("emuwarden"), keep = Path.Combine(old, "ui", "别的文件.txt"), page = PagePackage(Path.Combine(plugins, "emulators"));
            File.WriteAllText(keep, "x");
            Record(old, page);
            ConsolePlugin.Attach(data, 4321);
            Assert(File.ReadAllText(Path.Combine(old, "plugin.json")).Contains(":4321\""), "清掉之前旧页面照常能用");
            Assert(ConsolePlugin.RemoveLegacy(data).SequenceEqual(new[] { old }), "只清旧页面");
            Assert(!File.Exists(Path.Combine(old, "plugin.json")) && File.Exists(keep), "只删自己写的");
            Assert(File.Exists(Path.Combine(page, "plugin.json")), "中控台装的不动");
            Assert(ConsolePlugin.RemoveLegacy(data).Count == 0, "再清一次什么都不做");

            // 旧说明里写着带 --dir 的卸载命令，还得认
            Directory.Delete(old, true);
            Old("emuwarden");
            Assert(ConsolePlugin.RemoveLegacy(data, plugins).Count == 1 && !Directory.Exists(old), "按目录清，空了连文件夹一起删");
            // 中控台运行旧说明里的卸载命令时，当前目录就是这个页面文件夹
            string before = Directory.GetCurrentDirectory();
            foreach (var given in new[] { plugins, ".." })
            {
                Directory.SetCurrentDirectory(Old("emuwarden"));
                try
                {
                    var said = new StringWriter();
                    Assert(ConsolePlugin.Cli(new[] { "console-plugin", "remove", "--dir", given }, said) == 0 && !Directory.Exists(old), "站在里面也要删干净：" + said);
                }
                finally { Directory.SetCurrentDirectory(before); }
            }
            Old("emuwarden", "别人的");
            Assert(ConsolePlugin.RemoveLegacy(data, plugins).Count == 0 && File.Exists(Path.Combine(old, "plugin.json")), "别人的插件不删");

            var output = new StringWriter();
            Assert(ConsolePlugin.Cli(new[] { "console-plugin" }, output) == 2 &&
                ConsolePlugin.Cli(new[] { "console-plugin", "remove", "--dir" }, output) == 2 &&
                ConsolePlugin.Cli(new[] { "console-plugin", "link" }, output) == 2 &&
                ConsolePlugin.Cli(new[] { "console-plugin", "purge" }, output) == 2, "用法错误");
            output = new StringWriter();
            Assert(ConsolePlugin.Cli(new[] { "console-plugin", "install", "--dir", plugins }, output) == 2 && output.ToString().Contains("从文件安装"), "自己拷的路没了，说清改去哪装");
            bool refused = false;
            try { ConsolePlugin.Link(old, data, 1); } catch (InvalidOperationException) { refused = true; }
            Assert(refused, "不是安装包装的文件夹不接");
        });

        test("冒烟的假 adb：测试实例正在跑、位置和端口都是它的才跳过，差一样都照常记", () =>
        {
            string app = Temp(root, "test-instance"), ld = Temp(root, "test-ld"), data = Temp(root, "test-data");
            string adb = Path.Combine(ld, "adb.exe");
            File.WriteAllText(Path.Combine(ld, "ldconsole.exe"), "");
            void Config(string instance, string player) => File.WriteAllText(Path.Combine(app, "paths.json"), new JsonObject
                { ["Instance"] = instance, ["TestEmulatorProcess"] = player, ["LdPlayerDir"] = ld, ["DataDir"] = data, ["Sandbox"] = root }.ToJsonString());
            File.WriteAllText(Path.Combine(data, "config.json"), """{"UpstreamPort":4567}""");
            Config("smoke-1", "emutest-player.exe");
            Assert(TestInstances.OwnsAdb(4567, adb, [app]), "测试实例自己的 adb");
            Assert(!TestInstances.OwnsAdb(4567, adb, []), "测试实例没在跑");
            Assert(!TestInstances.OwnsAdb(4568, adb, [app]), "端口不是它的");
            Assert(!TestInstances.OwnsAdb(4567, Path.Combine(ld + "-other", "adb.exe"), [app]), "不在它的模拟器目录里");
            Config("smoke-1", null);
            Assert(!TestInstances.OwnsAdb(4567, adb, [app]), "只是换了实例名，不是测试实例");
            Config(null, "emutest-player.exe");
            Assert(!TestInstances.OwnsAdb(4567, adb, [app]), "正式安装");

            using var other = new FakeAdb();
            var ports = new AdbPortSetup
            {
                Listeners = () => [new ListenRow(BitConverter.ToUInt32(IPAddress.Loopback.GetAddressBytes()), other.Port, 77)],
                NameOf = _ => "adb.exe", CmdLineOf = _ => "",
            };
            Assert(ports.OtherServers([]).Count == 1, "来源不明的照常认出来");
            ports.OwnedByTest = (port, pid) => port == other.Port && pid == 77;
            Assert(ports.OtherServers([]).Count == 0, "测试实例的跳过");
        });

        test("总闸：测试要写真实位置就报错，一个字节都不写；经联接绕过去也拦", () =>
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            static bool Blocked(Action work)
            {
                try { work(); return false; }
                catch (InvalidOperationException e) { return e.Message.Contains("真实位置"); }
            }
            string fixedDir = Path.Combine(local, "EmuWarden"), probe = Path.Combine(fixedDir, "总闸测试-" + Guid.NewGuid().ToString("N"));
            Assert(Blocked(() => WriteGuard.Check(new AppPaths(root, _ => null).DataDir)), "默认数据目录");
            Assert(Blocked(() => WebApi.WriteOwnerOnly(probe, "x")) && !File.Exists(probe), "写令牌");
            Assert(Blocked(() => WriteGuard.Check(Path.Combine(local, "Programs", "EmuWarden", "EmuWarden.exe"))), "默认安装目录");
            Assert(Blocked(() => WriteGuard.Check(Path.Combine(local, "AgentConsole", "plugins", "x", "plugin.json"))), "中控台目录");
            Assert(Blocked(() => WriteGuard.Check(Path.Combine(local, "emu-update.lock"))), "设备锁");
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                if ((key?.GetValue("EmuWarden") as string)?.Trim('"') is { } exe)
                    Assert(Blocked(() => WriteGuard.Check(Path.Combine(Path.GetDirectoryName(exe), "paths.json"))), "本机实际装着的那份");

            string link = Path.Combine(Temp(root, "guard"), "link");
            Directory.CreateDirectory(Path.Combine(root, "guard-target"));
            var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{local}\"") { CreateNoWindow = true });
            made.WaitForExit();
            try { Assert(Blocked(() => WriteGuard.Check(Path.Combine(link, "EmuWarden", "x"))), "联接"); }
            finally { Directory.Delete(link); }
            Assert(WriteGuard.Check(Path.Combine(root, "x")) != null, "临时目录照常写");
        });
    }

    /// <summary>中控台解包后的样子：说明加文件清单。</summary>
    static string PagePackage(string folder)
    {
        Directory.CreateDirectory(folder);
        string source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../console-plugin/plugin.json"));
        File.Copy(source, Path.Combine(folder, "plugin.json"));
        File.WriteAllText(Path.Combine(folder, "manifest.json"), "{}");
        return folder;
    }
}
