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
        public ManualResetEventSlim Gate;

        public (int, string) Run(string exe, string args, int timeoutMs)
        {
            lock (Calls) Calls.Add($"{exe} {args}");
            if (exe == "mumu-cli") return (0, """{"index": "1", "adb_port": 16416}""");
            Gate?.Wait(10000);
            string serial = args.Split(' ')[^1];
            return Interlocked.Decrement(ref Failures) >= 0
                ? (0, $"cannot connect to {serial}: refused")
                : (0, $"connected to {serial}");
        }

        public int Connects { get { lock (Calls) return Calls.Count(c => c.StartsWith("adb ")); } }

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
        var calls = string.Join(" | ", fake.Calls.Order());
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

    public static void UpstreamRestart()
    {
        var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int upPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int gwPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var cfg = new EmuConfig { EnableGateway = true, GatewayPort = gwPort, UpstreamPort = upPort };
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
            Assert(restarts == 0, "上游本来就在，不应重启");

            upstream.Stop();
            Assert(SpinWait.SpinUntil(() => fake.Connects >= 2, 20000), "上游重启后应重新 connect");
            Assert(restarts == 1 && fake.Connects == 2, $"重启 {restarts} 次，connect {fake.Connects} 次");
        }
        finally
        {
            gw.Dispose();
            upstream.Stop();
        }
    }
}
