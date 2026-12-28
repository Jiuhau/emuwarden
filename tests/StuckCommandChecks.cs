using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EmuWarden;

/// <summary>厂商命令行卡住时，管家别的事照常；等它的结果回来时情况已经变了，不能照旧用。全用假数据，不碰模拟器和真钩子。</summary>
static class StuckCommandChecks
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    sealed class NoLock : IDisposable { public void Dispose() { } }

    static TargetResolver.EmuWindow Win(string kind, int index, int pid) => new()
        { Kind = kind, Index = index, Name = $"{kind} {index}", Hwnd = 0x6000 + pid, Pid = pid, Proc = kind == "ld" ? "dnplayer.exe" : "MuMuNxDevice.exe" };

    static ClientIdentity Id(string name, int pid) => new()
    {
        Kind = ActorKind.Codex, ActorKey = "k:" + pid, DisplayName = name,
        OwnerStamp = new(pid, 1000 + pid), AiClientStamp = new(pid, 1000 + pid), ClientStamp = new(pid + 1, 1001 + pid),
    };

    static DeviceManager Mgr(List<TargetResolver.EmuWindow> wins, EmuConfig cfg = null) =>
        new(cfg ?? new EmuConfig { EnableGateway = false }, new TargetResolver())
        {
            WindowsOverride = () => wins, ProcessesOverride = () => new(), LockDevice = _ => new NoLock(),
            StampOf = pid => new ProcessStamp(pid, pid == Environment.ProcessId ? 1 : 1000 + pid),
            PowerStartHandler = (_, _) => null, PowerStopHandler = (_, _, _) => null,
            WindowOfOverride = h => wins.FirstOrDefault(w => w.Hwnd == h), InScreenArea = (_, _, _) => true, ExactForeground = _ => true,
        };

    static string Address(int port) => $$"""{"index":"0","adb_host_ip":"127.0.0.1","adb_port":{{port}}}""";
    static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);
    static string SerialOf(object status, int at = 0) => Json(status).GetProperty("devices")[at].GetProperty("serial").GetString();
    static void Until(Func<bool> done, string what) => Assert(SpinWait.SpinUntil(done, 5000), what);

    static void Quick(string what, int limitMs, Action body)
    {
        var clock = Stopwatch.StartNew();
        body();
        Assert(clock.ElapsedMilliseconds < limitMs, $"{what}被拖住了 {clock.ElapsedMilliseconds} 毫秒");
    }

    public static void Run(Action<string, Action> test)
    {
        Stuck(test);
        Changed(test);
        Hooks(test);
    }

    static void Stuck(Action<string, Action> test)
    {
        test("mumu-cli 卡住 3 秒：网关放行只读命令、查状态、输入钩子回调、界面刷新都不等它", () =>
        {
            var wins = new List<TargetResolver.EmuWindow> { Win("ld", 0, 71000), Win("mumu", 0, 71001) };
            using var upstream = new FakeAdb(obeysKill: false);
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var cfg = new EmuConfig { EnableGateway = true, GatewayPort = port, UpstreamPort = upstream.Port };
            var mgr = Mgr(wins, cfg);
            using var gateway = new AdbGateway(cfg, mgr);
            gateway.StartUpstreamServer = () => { };
            gateway.Reconnect.Run = (_, _, _) => (0, "");
            gateway.Start();
            Assert(gateway.IsListening, gateway.LastError);

            int asked = 0;
            using var asking = new ManualResetEventSlim();
            mgr.MuMuQuery = () => { Interlocked.Increment(ref asked); asking.Set(); Thread.Sleep(3000); return (0, Address(16384)); };
            var clock = Stopwatch.StartNew();
            var acquire = Task.Run(() => Json(mgr.Acquire("mumu:0", Id("甲", 72000), "领用", "r-1", "normal", false, 0)));
            Assert(asking.Wait(2000), "领用要去查地址");

            var hook = InputHook.For(mgr);
            Quick("钩子回调", 50, () => hook.Real(wins[0].Hwnd, new(5, 5), false));
            Until(() => mgr.SnapshotForUi().Any(s => s.State.DeviceKey == "ld:0" && s.HumanPauseSeconds > 0), "点击要照样算数");
            Quick("界面刷新", 200, () => mgr.SnapshotForUi());
            Quick("网关放行只读命令", 800, () =>
            {
                using var client = new TcpClient();
                client.Connect(IPAddress.Loopback, port);
                var ns = client.GetStream();
                foreach (string service in new[] { "host:transport:127.0.0.2:5555", "shell:getprop" })
                {
                    AdbProtocol.WritePacketAsync(ns, service, default).GetAwaiter().GetResult();
                    Assert(AdbProtocol.ReadStatusAsync(ns, default).GetAwaiter().GetResult() == "OKAY", service);
                }
            });
            Quick("查状态", 900, () =>
            {
                var status = Json(mgr.Status());
                Assert(status.GetProperty("devices").GetArrayLength() == 2, "两台都要报");
                Assert(status.GetProperty("devices")[1].GetProperty("serial").ValueKind == JsonValueKind.Null, "地址还不知道就空着");
            });
            Assert(clock.ElapsedMilliseconds < 2900 && !acquire.IsCompleted, "上面这些都要在它卡着的时候做完");
            Assert(acquire.Wait(5000) && acquire.Result.GetProperty("serial").GetString() == "127.0.0.1:16384", "等到了照样给地址");
            Assert(asked == 1, "同一时间只问一次，实际 " + asked);
            Quick("地址知道以后查状态", 200, () => Assert(SerialOf(mgr.Status("mumu:0")) == "127.0.0.1:16384", "用记着的"));
        });

        test("重启一台没开的模拟器：开机那段时间不占着管家的锁", () =>
        {
            var wins = new List<TargetResolver.EmuWindow> { Win("ld", 1, 71101) };
            var mgr = Mgr(wins);
            using var booting = new ManualResetEventSlim();
            using var ready = new ManualResetEventSlim();
            mgr.PowerStartHandler = (_, _) => { booting.Set(); ready.Wait(10000); wins.Add(Win("ld", 0, 71100)); return null; };
            var restart = Task.Run(() => Json(mgr.Power("ld:0", "restart", Id("甲", 72000), false)));
            Assert(booting.Wait(3000), "没开的重启就是开机");
            var other = Task.Run(() => mgr.AuthorizeAdb(Id("乙", 72100), "ld:1", AccessClass.ForegroundWrite, "点击").Allowed);
            Assert(other.Wait(1000) && other.Result, "别的设备照常用");
            ready.Set();
            Assert(restart.Wait(5000) && restart.Result.GetProperty("state").GetString() == "started", restart.Result.ToString());
        });

        test("拉起上游 adb 服务卡着时，几条连接等同一次，不各拉一个", () =>
        {
            var upstream = new TcpListener(IPAddress.Loopback, 0);
            upstream.Start();
            int upPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var cfg = new EmuConfig { EnableGateway = true, GatewayPort = port, UpstreamPort = upPort };
            int starts = 0;
            using var gateway = new AdbGateway(cfg, Mgr(new(), cfg)) { StartUpstreamServer = () => { } };
            gateway.Reconnect.Run = (_, _, _) => (0, "");
            gateway.Start();
            gateway.StartUpstreamServer = () =>
            {
                Thread.Sleep(1500);
                upstream = new TcpListener(IPAddress.Loopback, upPort);
                upstream.Start();
                Interlocked.Increment(ref starts);
            };
            upstream.Stop();
            var clients = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            {
                using var c = new TcpClient();
                c.Connect(IPAddress.Loopback, port);
                var ns = c.GetStream();
                AdbProtocol.WritePacketAsync(ns, "host:version", default).GetAwaiter().GetResult();
                try { return AdbProtocol.ReadStatusAsync(ns, default).GetAwaiter().GetResult(); } catch (IOException) { return null; }
            })).ToArray();
            Assert(SpinWait.SpinUntil(() => starts > 0, 15000), "要去拉");
            // 假上游只接连接、不回话，接一条关一条
            var serving = Task.Run(() => { try { while (true) upstream.AcceptTcpClient().Close(); } catch (Exception) { } });
            Assert(Task.WaitAll(clients, 15000) && starts == 1, $"六条都有结果，只拉了一次，实际 {starts} 次");
            upstream.Stop();
        });
    }

    static void Changed(Action<string, Action> test)
    {
        test("关机时查开没开的那一会儿被别人领走：不清掉人家刚领的", () =>
        {
            var wins = new List<TargetResolver.EmuWindow>();
            var mgr = Mgr(wins);
            var owner = Id("甲", 72000);
            bool racing = false;
            mgr.WindowsOverride = () =>
            {
                if (racing) { racing = false; mgr.AuthorizeAdb(owner, "ld:0", AccessClass.ForegroundWrite, "点击"); }
                return wins;
            };
            racing = true;
            Assert(Json(mgr.Power("ld:0", "stop", Id("乙", 72100), false)).GetProperty("state").GetString() == "busy", "甲刚领走，要拒绝");
            Assert(Json(mgr.Status("ld:0")).GetProperty("devices")[0].GetProperty("owner").GetString() == "甲", "甲的占用要留着");
            Assert(Json(mgr.Power("ld:0", "stop", owner, false)).GetProperty("state").GetString() == "already_offline", "甲自己关，没开着就说没开着");
            Assert(Json(mgr.Status("ld:0")).GetProperty("devices")[0].GetProperty("owner").ValueKind == JsonValueKind.Null, "没变动时照旧清掉");
        });

        test("甲领用后正在开机、进程还没出来：乙关机或重启被拒，甲的占用和领用结果都不受影响", () =>
        {
            var wins = new List<TargetResolver.EmuWindow>();
            var mgr = Mgr(wins);
            using var booting = new ManualResetEventSlim();
            using var ready = new ManualResetEventSlim();
            mgr.PowerStartHandler = (_, _) => { booting.Set(); ready.Wait(10000); wins.Add(Win("ld", 0, 71250)); return null; };
            var got = Task.Run(() => Json(mgr.Acquire("ld:0", Id("甲", 72000), "领用", "r-3", "normal", true, 0)));
            Assert(booting.Wait(3000), "在开机");
            foreach (string action in new[] { "stop", "restart" })
            {
                var reply = Json(mgr.Power("ld:0", action, Id("乙", 72100), false));
                Assert(reply.GetProperty("state").GetString() == "busy" && reply.GetProperty("reason").GetString().Contains("领用"), action + "：" + reply);
            }
            ready.Set();
            Assert(got.Wait(5000) && got.Result.GetProperty("state").GetString() == "acquired", got.Result.ToString());
        });

        test("查地址途中模拟器重开了：旧结果不用；重开之后记着的旧地址也不用", () =>
        {
            var wins = new List<TargetResolver.EmuWindow> { Win("mumu", 0, 71200) };
            var mgr = Mgr(wins);
            int pid = 71200;
            mgr.MuMuQuery = () => { wins[0] = Win("mumu", 0, ++pid); return (0, Address(16384)); };
            Assert(SerialOf(mgr.Status("mumu:0")) == null, "问的时候是上一次开机，不能用");
            mgr.MuMuQuery = () => (0, Address(16416));
            Assert(SerialOf(mgr.Status("mumu:0")) == "127.0.0.1:16416", "马上重新问");
            wins[0] = Win("mumu", 0, ++pid);
            mgr.MuMuQuery = () => (-1, "超时");
            Assert(SerialOf(mgr.Status("mumu:0")) == null, "又重开过，问不到就空着，不给旧的");
        });

        test("问不到地址时沿用记着的，几秒内不反复问；按地址认设备也认得出", () =>
        {
            var wins = new List<TargetResolver.EmuWindow> { Win("mumu", 0, 71300) };
            var mgr = Mgr(wins);
            int asked = 0;
            mgr.MuMuQuery = () => { asked++; return (0, "{\"0\":" + Address(16384) + ",\"1\":{\"index\":1,\"adb_port\":0}}"); };
            Assert(mgr.ResolveDeviceKeyBySerial("127.0.0.1:16384") == "mumu:0" && asked == 1, "按地址认");
            Assert(mgr.ResolveDeviceKeyBySerial("127.0.0.1:16385") == null && asked == 1, "没有的地址，刚问过就不再问");
            Assert(SerialOf(mgr.Status("mumu:0")) == "127.0.0.1:16384" && asked == 1, "查状态也用这份");
            wins.Add(Win("mumu", 1, 71301));
            mgr.MuMuQuery = () => (0, "{\"0\":" + Address(16384) + ",\"1\":{\"index\":1,\"adb_port\":16416}}");
            Assert(mgr.ResolveDeviceKeyBySerial("127.0.0.1:16416") == "mumu:1", "问完才开起来的，按地址认时要再问，不能放跑");
        });

        test("端口刚就绪就领用：几秒前问过还没有地址的，当场再问一次；还是没有就不接着问", () =>
        {
            var mgr = Mgr(new() { Win("mumu", 0, 71350) });
            int asked = 0;
            bool ready = false;
            mgr.MuMuQuery = () => { asked++; return (0, ready ? Address(16384) : "{\"index\":\"0\"}"); };
            string Serial(string request) => Json(mgr.Acquire("mumu:0", Id("甲", 72000), "领用", request, "normal", false, 0)).GetProperty("serial").GetString();
            Assert(SerialOf(mgr.Status("mumu:0")) == null && asked == 1, "开机途中问过一次，还没有");
            Assert(Serial("r-a") == null && asked == 2, "还没就绪：只多问一次，实际 " + asked);
            Assert(SerialOf(mgr.Status("mumu:0")) == null && asked == 2, "查状态不跟着反复问");
            ready = true;
            Assert(Serial("r-a") == "127.0.0.1:16384" && asked == 3, "就绪了马上拿得到");
            Assert(Serial("r-a") == "127.0.0.1:16384" && asked == 3, "知道了就不再问");
        });

        test("等地址的时候占用被收走：领用如实说没领到，不给失效的凭证", () =>
        {
            var mgr = Mgr(new() { Win("mumu", 0, 71400) });
            using var asking = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            mgr.MuMuQuery = () => { asking.Set(); go.Wait(5000); return (0, Address(16384)); };
            var got = Task.Run(() => Json(mgr.Acquire("mumu:0", Id("甲", 72000), "领用", "r-2", "normal", false, 0)));
            Assert(asking.Wait(2000), "在查地址");
            mgr.ForceRelease("mumu:0");
            go.Set();
            Assert(got.Wait(5000) && got.Result.GetProperty("state").GetString() == "busy", got.Result.ToString());
        });
    }

    /// <summary>一串假钩子：后装的先收到，被系统摘掉的收不到。</summary>
    sealed class Chain
    {
        readonly List<(IntPtr Handle, Native.HookProc Proc)> _hooks = new();
        int _next, _at;
        public bool Swallow;   // 中间有别的程序把输入吞了
        public int Count => _hooks.Count;
        public HookGuard Guard(Action seen, List<DateTime> revived) => new(Native.WH_MOUSE_LL, (_, _, _) => seen())
        {
            Install = p => { _hooks.Insert(0, (++_next, p)); return _next; },
            Remove = h => _hooks.RemoveAll(x => x.Handle == h),
            Next = (c, w, l) => Swallow ? 1 : ++_at < _hooks.Count ? _hooks[_at].Proc(c, w, l) : 0,
            Revived = revived.Add,
        };
        public void SystemDrops() => _hooks.RemoveAt(_hooks.Count - 1);
        public void Input() { _at = 0; if (_hooks.Count > 0) _hooks.ToArray()[0].Proc(0, 0, 0); }
    }

    static void Hooks(Action<string, Action> test)
    {
        test("输入钩子被系统摘掉：对账发现、重新装上、顶上的那一下不丢，记一条；没被摘的不误报", () =>
        {
            int seen = 0;
            var revived = new List<DateTime>();
            var chain = new Chain();
            var mouse = chain.Guard(() => seen++, revived);
            var keyboard = new Chain().Guard(() => { }, new());
            Assert(mouse.Start() && keyboard.Start(), "装上");
            var check = new HookCheck(mouse, keyboard);
            uint input = 1;
            void Tick(int x) { Thread.Sleep(20); check.Tick(input, new(x, 0)); }
            Tick(0);

            chain.Input(); input++; Tick(1);
            Assert(chain.Count == 1 && seen == 1, "收到了就不用怀疑");
            Tick(1);
            Assert(chain.Count == 1, "没人动也不怀疑");

            input++; Tick(2);
            Assert(chain.Count == 2, "光标动了却没收到：装备用的");
            chain.Swallow = true; chain.Input(); chain.Swallow = false;
            Assert(chain.Count == 2 && revived.Count == 0, "被别的程序吞了的不能算数");
            chain.Input();
            Assert(chain.Count == 1 && revived.Count == 0 && seen == 2, $"原来的还在：撤掉备用的，不重复算（{seen}）");

            Tick(3);
            chain.SystemDrops();
            chain.Input(); input++; Tick(4);
            Assert(seen == 2 && chain.Count == 1, "被摘以后收不到，换上备用的");
            chain.Input();
            Assert(seen == 3 && revived.Count == 1, "确认被摘：备用的顶上，这一下要算");
            chain.Input();
            Assert(seen == 4 && chain.Count == 1 && revived.Count == 1, "之后照常，只报一次");
        });

        test("钩子重装记进事件，状态里看得到；真鼠标的回调只排队，管家的锁被占着也立刻返回", () =>
        {
            var wins = new List<TargetResolver.EmuWindow> { Win("ld", 0, 71500) };
            var mgr = Mgr(wins);
            var hook = InputHook.For(mgr);
            hook.Revived("鼠标", DateTime.Now.AddMinutes(-3));
            Until(() => mgr.Audit.Recent(5).Any(r => r.Kind == AuditLog.InputLost && r.Text.StartsWith("鼠标监听被系统摘掉")), "要留记录");

            using var locked = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            mgr.LockDevice = _ => { locked.Set(); go.Wait(5000); return new NoLock(); };
            var holding = Task.Run(() => mgr.AuthorizeAdb(Id("甲", 72000), "ld:0", AccessClass.ForegroundWrite, "点击"));
            Assert(locked.Wait(2000), "锁正被占着");
            Quick("钩子回调", 50, () => { for (int i = 0; i < 200; i++) hook.Real(wins[0].Hwnd, new(5, 5), i % 2 == 0); });
            go.Set();
            Assert(holding.Wait(3000), "放开");
            Until(() => mgr.SnapshotForUi().Single().HumanPauseSeconds > 0, "排着的点击要补上");
        });
    }
}
