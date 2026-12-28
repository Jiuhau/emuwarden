using EmuWarden;

/// <summary>一个脚本进程先后领两台（资源更新同时用 ld:0 和 mumu:0），每台都得认它本人。</summary>
static class MultiLeaseChecks
{
    const AccessClass Write = AccessClass.ForegroundWrite;

    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    // 创建时间 1000+pid 与测试里的 StampOf 一致。
    static ProcInfo P(int pid, string name, string cmd) =>
        new() { Pid = pid, CreateTime = 1000 + pid, Name = name, CmdLine = cmd, Cwd = @"C:\临时" };

    static readonly ProcInfo Updater = P(901000, "python.exe", "python update.py"),
        Other = P(901100, "python.exe", "python other.py");

    static bool Ok(object r) => (bool)r.GetType().GetProperty("ok")!.GetValue(r)!;

    static string Lease(object r) => (string)r.GetType().GetProperty("token")!.GetValue(r)!;

    static ClientIdentity Id(DeviceManager mgr, bool control, params ProcInfo[] chain) =>
        IdentityResolver.FromChain(chain.ToList(), 0, mgr.FindExplicitLeasesForLineage, useProcessAsOwner: control);

    // 脚本自己发控制指令
    static ClientIdentity Me(DeviceManager mgr, ProcInfo script = null) => Id(mgr, true, script ?? Updater);

    // 脚本起的 adb
    static bool Allowed(DeviceManager mgr, string device, ProcInfo script = null)
    {
        script ??= Updater;
        var r = mgr.AuthorizeAdb(Id(mgr, false, P(script.Pid + 1, "adb.exe", "adb root"), script), device, Write, "操作");
        if (r.Allowed) mgr.EndAdbCall(device, Write, r.LeaseToken, "操作");
        return r.Allowed;
    }

    public static void Run(Action<string, Action> test, Func<List<TargetResolver.EmuWindow>, DeviceManager> makeMgr)
    {
        DeviceManager Mgr() => makeMgr(new()
        {
            new() { Kind = "ld", Index = 0, Name = "甲", Hwnd = 0x2000, Pid = 40100, Proc = "dnplayer.exe" },
            new() { Kind = "mumu", Index = 0, Name = "乙", Hwnd = 0x2001, Pid = 40101, Proc = "MuMuNxDevice.exe" },
        });

        (string A, string B) Both(DeviceManager mgr, string priority = "update")
        {
            var a = mgr.Acquire("ld:0", Me(mgr), "手工更新", "m-ld", priority, false, 0);
            var b = mgr.Acquire("mumu:0", Me(mgr), "手工更新", "m-mu", priority, false, 0);
            Assert(Ok(a) && Ok(b), "两台都应领到");
            return (Lease(a), Lease(b));
        }

        foreach (var priority in new[] { "update", "normal" })
            test($"一个进程领两台（{priority}）：两台都能写、续心跳、关机", () =>
            {
                var mgr = Mgr();
                var (a, b) = Both(mgr, priority);
                foreach (var (device, lease) in new[] { ("ld:0", a), ("mumu:0", b) })
                {
                    Assert(Allowed(mgr, device), $"自己写 {device} 被拦");
                    Assert(Ok(mgr.Heartbeat(device, null, Me(mgr))), $"{device} 心跳不认自己");
                    Assert(Ok(mgr.Heartbeat(device, lease, Me(mgr))), $"{device} 带编号心跳失败");
                    var mine = Id(mgr, true, Updater).For(device);
                    Assert(mine.ExplicitLeaseToken == lease, $"{device} 拿到的不是这台的凭证");
                }
                foreach (var device in new[] { "mumu:0", "ld:0" })
                    Assert(Ok(mgr.Power(device, "stop", Me(mgr), false)), $"关 {device} 不认自己");
            });

        test("一个进程领两台：别的进程写、释放、关机任一台都被拦", () =>
        {
            var mgr = Mgr();
            Both(mgr);
            foreach (var device in new[] { "ld:0", "mumu:0" })
            {
                Assert(!Allowed(mgr, device, Other), $"别人写 {device} 放行了");
                Assert(!Ok(mgr.Heartbeat(device, null, Me(mgr, Other))), $"别人续了 {device} 心跳");
                Assert(!Ok(mgr.Release(device, null, Me(mgr, Other), false)), $"别人释放了 {device}");
                Assert(!Ok(mgr.Power(device, "stop", Me(mgr, Other), false)), $"别人关了 {device}");
            }
        });

        test("两个进程各领一台：各自写对方那台照旧被拦", () =>
        {
            var mgr = Mgr();
            Assert(Ok(mgr.Acquire("ld:0", Me(mgr), "手工更新", "m-ld", "update", false, 0)), "领 ld:0");
            Assert(Ok(mgr.Acquire("mumu:0", Me(mgr, Other), "别的活", "o-mu", "normal", false, 0)), "领 mumu:0");
            Assert(Allowed(mgr, "ld:0") && Allowed(mgr, "mumu:0", Other), "写自己那台被拦");
            Assert(!Allowed(mgr, "mumu:0") && !Allowed(mgr, "ld:0", Other), "写对方那台放行了");
        });

        foreach (var (released, kept) in new[] { ("ld:0", "mumu:0"), ("mumu:0", "ld:0") })
            test($"一个进程领两台：释放 {released} 后 {kept} 仍归它", () =>
            {
                var mgr = Mgr();
                Both(mgr);
                Assert(Ok(mgr.Release(released, null, Me(mgr), false)), "释放失败");
                Assert(Allowed(mgr, kept) && !Allowed(mgr, kept, Other), $"{kept} 归属变了");
                Assert(Allowed(mgr, released, Other), $"{released} 没放开");
                Assert(!Allowed(mgr, released), $"{released} 被别人占下后还能写");
            });

        test("一个进程领两台：不指定设备释放，两台一起放开", () =>
        {
            var mgr = Mgr();
            Both(mgr);
            Assert(Ok(mgr.Release(null, null, Me(mgr), false)), "释放失败");
            Assert(Allowed(mgr, "ld:0", Other) && Allowed(mgr, "mumu:0", Other), "有一台没放开");
        });

        test("领一台、顺手写另一台空闲的：放开领的那台后，另一台仍认它本人", () =>
        {
            var mgr = Mgr();
            Assert(Ok(mgr.Acquire("ld:0", Me(mgr), "手工更新", "m-ld", "normal", false, 0)), "领 ld:0");
            Assert(Allowed(mgr, "mumu:0") && Allowed(mgr, "mumu:0"), "自动占位后写不了");
            Assert(Ok(mgr.Release("ld:0", null, Me(mgr), false)), "释放 ld:0");
            Assert(Allowed(mgr, "mumu:0"), "自己占的 mumu:0 不认了");
            Assert(!Allowed(mgr, "mumu:0", Other), "别人写进来了");
        });
    }
}
