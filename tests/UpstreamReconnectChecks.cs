using System.Net;
using System.Net.Sockets;
using EmuWarden;

static class UpstreamReconnectChecks
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    static TargetResolver.EmuWindow Proc(string kind, int idx) => new() { Kind = kind, Index = idx, Pid = 46000 + idx };

    /// <summary>假的 adb 和 mumu-cli：记下每次调用，前 failures 次 connect 报连不上。</summary>
    sealed class Fake
    {
        public readonly List<string> Calls = new();
        public int Failures;
        public int Offline;
        public bool AlreadyConnected;
        public int ListFailures;
        public int AddFailures;
        public string List = "";
        public ManualResetEventSlim Gate;

        public (int, string) Run(string exe, string args, int timeoutMs)
        {
            lock (Calls) Calls.Add($"{exe} {args}");
            if (exe == "mumu-cli") return (0, """{"index": "1", "adb_port": 16416}""");
            if (args.EndsWith(" get-state"))
                return Interlocked.Decrement(ref Offline) >= 0 ? (1, "error: device offline") : (0, "device");
            if (args.EndsWith(" reverse --list"))
                return Interlocked.Decrement(ref ListFailures) >= 0 ? (1, "offline") : (0, List);
            if (args.Contains(" reverse --no-rebind "))
                return Interlocked.Decrement(ref AddFailures) >= 0 ? (1, "cannot bind") : (0, "");
            Gate?.Wait(10000);
            string serial = args.Split(' ')[^1];
            return Interlocked.Decrement(ref Failures) >= 0
                ? (0, $"cannot connect to {serial}: refused")
                : (0, $"{(AlreadyConnected ? "already " : "")}connected to {serial}");
        }

        public int Connects { get { lock (Calls) return Calls.Count(c => c.Contains(" connect ")); } }

        public int Adds { get { lock (Calls) return Calls.Count(c => c.Contains(" reverse --no-rebind ")); } }

        public void Attach(UpstreamReconnect r)
        {
            r.Run = Run;
            r.AdbExe = () => "adb";
            r.MuMuCliExe = () => "mumu-cli";
            r.RetryDelay = TimeSpan.FromMilliseconds(20);
        }
    }

    static Fake RunRound(int failures, params TargetResolver.EmuWindow[] running)
    {
        var mgr = new DeviceManager(new EmuConfig { EnableGateway = false }, new TargetResolver())
        {
            ProcessesOverride = () => running.ToList(),
        };
        var fake = new Fake { Failures = failures };
        var r = new UpstreamReconnect(new EmuConfig { UpstreamPort = 25037 }, mgr.RunningDeviceKeys, CancellationToken.None);
        fake.Attach(r);
        r.Trigger();
        Assert(r.Current.Wait(10000), "这一轮应当自己结束");
        return fake;
    }

    public static void OnlyRunning()
    {
        var fake = RunRound(0, Proc("ld", 2), Proc("mumu", 1));
        Assert(fake.Calls.All(c => !c.Contains("reverse")), "默认关闭转发");
        var calls = string.Join(" | ", fake.Calls.Where(c => !c.EndsWith(" get-state")).Order());
        Assert(calls == "adb -P 25037 connect 127.0.0.1:16416 | adb -P 25037 connect 127.0.0.2:5559 | mumu-cli info --vmindex 1", calls);
        Assert(RunRound(0).Calls.Count == 0, "没开着的模拟器不应有任何调用");
    }

    public static void RetryThenConnect()
    {
        var fake = RunRound(2, Proc("ld", 0));
        Assert(fake.Connects == 3, $"失败两次后第三次连上即停，实际 {fake.Connects}");
    }

    public static void GiveUp()
    {
        var fake = RunRound(int.MaxValue, Proc("ld", 0));
        Assert(fake.Connects == 6, $"一直连不上应停在 6 次，实际 {fake.Connects}");
    }

    public static void PowerEvents()
    {
        var cfg = new EmuConfig { UpstreamPort = 25037, AutoReversePorts = [8000], AutoClose = false };
        var running = new List<TargetResolver.EmuWindow>();
        var mgr = new DeviceManager(cfg, new TargetResolver())
        {
            WindowsOverride = () => new(),
            ProcessesOverride = () => running.ToList(),
            StampOf = pid => running.Any(w => w.Pid == pid) ? new ProcessStamp(pid, pid) : null,
            PowerStartHandler = (_, _) => { running.Add(Proc("ld", 1)); return null; },
            PowerStopHandler = (_, w, _) => { running.Remove(w); return null; },
            LockDevice = _ => throw new Exception("后台连接不得占设备锁"),
        };
        var r = new UpstreamReconnect(cfg, mgr.RunningDeviceKeys, CancellationToken.None);
        mgr.Reconnect = r;
        var fake = new Fake { Offline = 1, AlreadyConnected = true };
        fake.Attach(r);
        void Done(int expected)
        {
            Assert(r.Current.Wait(5000) && fake.Adds == expected, $"应补 {expected} 次，实际 {fake.Adds}");
        }

        mgr.SweepIdle();
        running.Add(Proc("ld", 0));
        mgr.SweepIdle();
        Done(1);
        Assert(fake.Connects == 2, "offline 不能算成功");
        Assert(fake.Calls.Count(c => c.EndsWith("reverse --list")) == 1, "offline 时不能查转发");
        int oldPid = running[0].Pid;
        running[0] = Proc("ld", 0);
        running[0].Pid = oldPid + 10;
        mgr.SweepIdle();
        Done(2);
        running.Add(Proc("mumu", 2));
        mgr.SweepIdle();
        Done(3);
        Assert(fake.Calls.Contains("adb -P 25037 -s 127.0.0.1:16416 reverse --no-rebind tcp:8000 tcp:8000"), "MuMu 地址");
        mgr.Power("ld:1", "start", null, false);
        Done(4);
        mgr.SweepIdle();
        mgr.Power("ld:1", "restart", null, false);
        Done(5);
        mgr.SweepIdle();
        Done(5);
        fake.Failures = int.MaxValue;
        r.RetryDelay = TimeSpan.FromMinutes(1);
        running.Add(Proc("ld", 3));
        mgr.SweepIdle();
        var pending = r.Current;
        Assert(SpinWait.SpinUntil(() => fake.Connects == 7, 5000), "启动重试");
        running.RemoveAll(w => w.Index == 3);
        mgr.SweepIdle();
        mgr.SweepIdle();
        Assert(pending.Wait(5000) && fake.Connects == 7, "关机应取消等待");
    }

    public static void PreserveMappings()
    {
        var cfg = new EmuConfig { UpstreamPort = 25037, AutoReversePorts = [8000, 8001, 8002] };
        var r = new UpstreamReconnect(cfg, () => ["ld:0"], CancellationToken.None);
        var fake = new Fake
        {
            List = "UsbFfs tcp:8000 tcp:8081\r\n tcp:8001 localabstract:service\nUsbFfs tcp:80020 tcp:8002\n",
            ListFailures = 1,
            AddFailures = 1,
        };
        fake.Attach(r);
        r.Trigger();
        Assert(r.Current.Wait(5000), "恢复超时");
        var writes = fake.Calls.Where(c => c.Contains("reverse --no-rebind")).ToArray();
        Assert(writes.Length == 2 && writes.All(c => c == "adb -P 25037 -s 127.0.0.2:5555 reverse --no-rebind tcp:8002 tcp:8002"),
            string.Join(" | ", fake.Calls));
        Assert(fake.Calls.Count(c => c.EndsWith("reverse --list")) == 3, "失败后必须重新查表");
        fake.List = "UsbFfs tcp:8000 tcp:8081\nUsbFfs tcp:8001 tcp:8001\nUsbFfs tcp:8002 tcp:9999";
        r.Trigger();
        Assert(r.Current.Wait(5000) && fake.Adds == 2, "全部存在时禁止写入");
        fake.List = "unexpected output";
        r.ReverseAttempts = 2;
        r.Trigger();
        Assert(r.Current.Wait(5000) && fake.Adds == 2, "列表不可信时禁止写入");
    }

    public static void CancelAndIsolate()
    {
        var cfg = new EmuConfig { UpstreamPort = 25037, AutoReversePorts = [8000] };
        var r = new UpstreamReconnect(cfg, () => ["ld:0"], CancellationToken.None);
        var fake = new Fake { Gate = new(false) };
        fake.Attach(r);
        r.Trigger("ld:0");
        Assert(SpinWait.SpinUntil(() => fake.Connects == 1, 5000), "未发出 connect");
        r.Cancel("ld:0");
        fake.Gate.Set();
        Assert(r.Current.Wait(5000) && fake.Calls.Count == 1, "取消后仍发命令");
        Assert(AppPaths.Current.Isolated, "需要沙盒");
        r.Run = ExternalCommand.Run;
        r.AdbExe = () => Path.Combine(AppContext.BaseDirectory, "adb.exe");
        r.Trigger("ld:0");
        Assert(r.Current.Wait(5000), "沙盒外的程序应被拒绝");
        Assert(Directory.GetFiles(Log.Dir).Any(f => File.ReadAllText(f).Contains("不在沙盒")), "没有隔离拒绝记录");
    }

    public static void UpstreamRestart()
    {
        var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int upPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int gwPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var cfg = new EmuConfig { EnableGateway = true, GatewayPort = gwPort, UpstreamPort = upPort, AutoReversePorts = [8000] };
        var mgr = new DeviceManager(cfg, new TargetResolver())
        {
            WindowsOverride = () => new(),
            ProcessesOverride = () => new() { Proc("ld", 0) },
        };
        var fake = new Fake { Gate = new ManualResetEventSlim(false) };
        var gw = new AdbGateway(cfg, mgr);
        try
        {
            fake.Attach(gw.Reconnect);
            int restarts = 0;
            gw.StartUpstreamServer = () =>
            {
                restarts++;
                upstream = new TcpListener(IPAddress.Loopback, upPort);
                upstream.Start();
            };

            gw.Start();   // connect 卡在 Gate 上，启动本身不能等它
            Assert(gw.IsListening && !gw.Reconnect.Current.IsCompleted, "网关启动不应等重连");
            fake.Gate.Set();
            Assert(gw.Reconnect.Current.Wait(10000) && fake.Connects == 1, $"启动时应连一次，实际 {fake.Connects}");
            Assert(fake.Adds == 1, "启动时补转发");
            Assert(restarts == 0, "上游本来就在，不应重启");

            upstream.Stop();
            Assert(SpinWait.SpinUntil(() => fake.Adds >= 2, 20000), "上游重启后应重新 connect");
            Assert(restarts == 1 && fake.Connects == 2, $"重启 {restarts} 次，connect {fake.Connects} 次");
        }
        finally
        {
            gw.Dispose();
            upstream.Stop();
        }
    }
}
