using EmuWarden;

/// <summary>雷电虚拟机进程内存涨太高时提醒正在用它的那一方：到线一次、每涨 1 GB 再一次，不拦不关。</summary>
static class MemoryWarnChecks
{
    const AccessClass Write = AccessClass.ForegroundWrite;

    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    sealed class NoLock : IDisposable { public void Dispose() { } }

    static long Mb(long mb) => mb * 1024 * 1024;

    static TargetResolver.EmuWindow Win(int index, int pid) => new()
    {
        Kind = "ld", Index = index, Name = $"雷电 {index}", Hwnd = (IntPtr)(0x3000 + index), Pid = pid, Proc = "dnplayer.exe",
    };

    static ClientIdentity Ai(string pane, int pid, string name) => new()
    {
        Kind = ActorKind.Codex,
        ActorKey = "codex:" + pid,
        DisplayName = name,
        Pane = pane,
        OwnerStamp = new ProcessStamp(pid, 1000 + pid),
        AiClientStamp = new ProcessStamp(pid, 1000 + pid),
    };

    static DeviceManager Make(int warnMb, Func<DateTime> clock, List<TargetResolver.EmuWindow> wins,
        List<(string Pane, string Msg)> notices) =>
        new(new EmuConfig { EnableGateway = false, AutoClose = false, LdMemoryWarnMb = warnMb }, new TargetResolver())
        {
            Now = clock,
            WindowsOverride = () => wins,
            ProcessesOverride = () => new(),
            LockDevice = _ => new NoLock(),
            StampOf = pid => new ProcessStamp(pid, 1000 + pid),
            NotifyPaneHandler = (p, m, _) => { notices.Add((p, m)); return true; },
        };

    /// <summary>后台任务：没有窗口，身份里也就没有面板。</summary>
    static ClientIdentity Background() => new()
    {
        Kind = ActorKind.Codex,
        ActorKey = "codex:7100",
        DisplayName = "Codex·后台",
        OwnerStamp = new ProcessStamp(7100, 8100),
        AiClientStamp = new ProcessStamp(7100, 8100),
    };

    static void Hold(DeviceManager mgr, string device, ClientIdentity who)
    {
        var r = mgr.AuthorizeAdb(who, device, Write, "操作屏幕");
        Assert(r.Allowed, $"{who.DisplayName} 应能占上 {device}：{r.RejectReason}");
        mgr.EndAdbCall(device, Write, r.LeaseToken, "操作屏幕");
    }

    static string Hint(DeviceManager mgr, string device)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToElement(mgr.Status(device));
        var d = json.GetProperty("devices")[0];
        Assert(json.GetProperty("api_version").GetInt32() == 1, "状态接口只增字段，版本不变");
        return d.GetProperty("memory_hint").ValueKind == System.Text.Json.JsonValueKind.Null
            ? null : d.GetProperty("memory_hint").GetString();
    }

    public static void Run(Action<string, Action> test)
    {
        test("雷电内存到线提醒占用它的窗口，每涨 1 GB 再提醒一次，没到线和原地不动都不发", () =>
        {
            var now = new DateTime(2026, 12, 26, 10, 0, 0);
            var wins = new List<TargetResolver.EmuWindow> { Win(3, 5300) };
            var notices = new List<(string Pane, string Msg)>();
            var mgr = Make(6144, () => now, wins, notices);
            mgr.Memory.TaskOf = _ => null;
            Hold(mgr, "ld:3", Ai("w1:pA", 7001, "Codex·甲"));

            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(5500)) };
            mgr.Memory.Scan();
            Assert(notices.Count == 0 && Hint(mgr, "ld:3") == null, "没到线不提醒也不加提示");

            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(6300)) };
            mgr.Memory.Scan();
            Assert(notices.Count == 1 && notices[0].Pane == "w1:pA" && notices[0].Msg.Contains("6.2GB") &&
                   notices[0].Msg.Contains("ld:3") && notices[0].Msg.Contains("power"),
                   "到线应给占用它的窗口发一条：" + string.Join("|", notices.Select(n => n.Msg)));
            Assert(Hint(mgr, "ld:3") is { } hint && hint.Contains("6.2GB"), "status 要带超限提示");

            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(6900)) };
            mgr.Memory.Scan();
            Assert(notices.Count == 1, "没涨够 1 GB 不重复提醒");

            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(7200)) };
            mgr.Memory.Scan();
            Assert(notices.Count == 2 && notices[1].Msg.Contains("7.0GB"), "再涨 1 GB 再提醒一次");

            // 这台重启过（虚拟机进程换了一个）：从头算，仍超线就再提醒
            mgr.Memory.Sample = () => new() { ["ld:3"] = (63500, Mb(7200)) };
            mgr.Memory.Scan();
            Assert(notices.Count == 3, "重启过要重新算");

            // 关掉之后提示和记账一起清掉
            mgr.Memory.Sample = () => new();
            mgr.Memory.Scan();
            Assert(Hint(mgr, "ld:3") == null, "读不到虚拟机进程就不留提示");
        });

        test("换了占用者仍超限要再提醒一次；没人占用、用户自己在用时不发", () =>
        {
            var now = new DateTime(2026, 12, 26, 10, 0, 0);
            var wins = new List<TargetResolver.EmuWindow> { Win(3, 5300) };
            var notices = new List<(string Pane, string Msg)>();
            var mgr = Make(6144, () => now, wins, notices);
            mgr.Memory.TaskOf = _ => null;
            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(6300)) };

            mgr.Memory.Scan();
            Assert(notices.Count == 0 && Hint(mgr, "ld:3") != null, "没人占用就不发，提示照留");

            Hold(mgr, "ld:3", Ai("w1:pA", 7001, "Codex·甲"));
            mgr.Memory.Scan();
            Assert(notices.Count == 1 && notices[0].Pane == "w1:pA", "甲占上后提醒甲");

            mgr.ForceRelease("ld:3");
            Hold(mgr, "ld:3", Ai("w1:pB", 7002, "Codex·乙"));
            mgr.Memory.Scan();
            Assert(notices.Count == 2 && notices[1].Pane == "w1:pB", "换了占用者，新的也要收到一次");

            mgr.ToggleHumanHold("ld:3");
            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(7300)) };
            mgr.Memory.Scan();
            Assert(notices.Count == 2, "用户在用（持续接管）时不打扰 AI");

            mgr.ToggleHumanHold("ld:3");
            mgr.Memory.Scan();
            Assert(notices.Count == 3 && notices[2].Pane == "w1:pB", "用户用完仍超限，接着提醒");
        });

        test("后台任务占着时提醒派它的主窗，写明任务编号；找不到主窗就只留提示", () =>
        {
            var now = new DateTime(2026, 12, 26, 10, 0, 0);
            var wins = new List<TargetResolver.EmuWindow> { Win(3, 5300) };
            var notices = new List<(string Pane, string Msg)>();
            var mgr = Make(6144, () => now, wins, notices);
            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(6300)) };
            mgr.Memory.TaskOf = _ => new TaskAttribution("主窗甲", "长时间跑的任务", "claude", "会话-子", "任务-123", "会话-主");
            mgr.Memory.PaneOfSession = (_, session) => session == "会话-主" ? "w1:pMain" : null;

            // 后台任务没有窗口：身份里没有面板
            Hold(mgr, "ld:3", Background());
            mgr.Memory.Scan();
            Assert(notices.Count == 1 && notices[0].Pane == "w1:pMain" && notices[0].Msg.Contains("任务-123") &&
                   notices[0].Msg.Contains("say"), "应请主窗转告：" + string.Join("|", notices.Select(n => n.Msg)));

            // 定位不到主窗：不发，提示字段照留
            var notices2 = new List<(string Pane, string Msg)>();
            var mgr2 = Make(6144, () => now, wins, notices2);
            mgr2.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(6300)) };
            mgr2.Memory.TaskOf = _ => new TaskAttribution("主窗甲", "长时间跑的任务", "claude", "会话-子", "任务-123", "会话-主");
            mgr2.Memory.PaneOfSession = (_, _) => null;
            Hold(mgr2, "ld:3", Background());
            mgr2.Memory.Scan();
            Assert(notices2.Count == 0 && Hint(mgr2, "ld:3") != null, "定位不到主窗就只留提示");
        });

        test("没送出去不算提醒过：草稿挡住、主窗一时查不到，下一轮接着发", () =>
        {
            var now = new DateTime(2026, 12, 26, 10, 0, 0);
            var wins = new List<TargetResolver.EmuWindow> { Win(3, 5300) };
            var notices = new List<(string Pane, string Msg)>();
            var mgr = Make(6144, () => now, wins, notices);
            mgr.Memory.TaskOf = _ => null;
            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(6300)) };
            Hold(mgr, "ld:3", Ai("w1:pA", 7001, "Codex·甲"));

            // 对方输入框一直有没发出去的字：这一轮发不出去
            int tries = 0;
            mgr.Memory.NotifyPaneHandler = (p, m, _) =>
            {
                tries++;
                if (tries == 1) return NoticeResult.NotSent;
                notices.Add((p, m));
                return NoticeResult.Sent;
            };
            mgr.Memory.Scan();
            Assert(tries == 1 && notices.Count == 0, "草稿挡住时不算发过");
            mgr.Memory.Scan();
            Assert(tries == 2 && notices.Count == 1, "下一轮要再试一次并送到");
            mgr.Memory.Scan();
            Assert(tries == 2, "送到之后同一档不再发");

            // 后台任务：主窗面板第一轮还没查到，第二轮查到
            var notices2 = new List<(string Pane, string Msg)>();
            var mgr2 = Make(6144, () => now, wins, notices2);
            mgr2.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(6300)) };
            mgr2.Memory.TaskOf = _ => new TaskAttribution("主窗甲", "长时间跑的任务", "claude", "会话-子", "任务-123", "会话-主");
            int looks = 0;
            mgr2.Memory.PaneOfSession = (_, _) => ++looks == 1 ? null : "w1:pMain";
            Hold(mgr2, "ld:3", Background());
            mgr2.Memory.Scan();
            Assert(notices2.Count == 0, "查不到主窗时不算发过");
            mgr2.Memory.Scan();
            Assert(notices2.Count == 1 && notices2[0].Pane == "w1:pMain", "下一轮查到了就发");
            mgr2.Memory.Scan();
            Assert(notices2.Count == 1, "发过就不再发");
        });

        test("发送命令报错时不知道对方收没收到，不重发", () =>
        {
            var now = new DateTime(2026, 12, 26, 10, 0, 0);
            var wins = new List<TargetResolver.EmuWindow> { Win(3, 5300) };
            var mgr = Make(6144, () => now, wins, new List<(string, string)>());
            mgr.Memory.TaskOf = _ => null;
            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(6300)) };
            Hold(mgr, "ld:3", Ai("w1:pA", 7001, "Codex·甲"));
            int tries = 0;
            mgr.Memory.NotifyPaneHandler = (_, _, _) => { tries++; return NoticeResult.Unknown; };

            mgr.Memory.Scan();
            mgr.Memory.Scan();
            Assert(tries == 1, "发过但不知道结果的不重发，免得对方收两遍");

            // 再涨 1 GB 还是要提醒
            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(7300)) };
            mgr.Memory.Scan();
            Assert(tries == 2, "涨到下一档照常提醒");
        });

        test("内存门槛设成 0 就完全不提醒", () =>
        {
            var now = new DateTime(2026, 12, 26, 10, 0, 0);
            var wins = new List<TargetResolver.EmuWindow> { Win(3, 5300) };
            var notices = new List<(string Pane, string Msg)>();
            var mgr = Make(0, () => now, wins, notices);
            mgr.Memory.TaskOf = _ => null;
            mgr.Memory.Sample = () => new() { ["ld:3"] = (63000, Mb(9000)) };
            Hold(mgr, "ld:3", Ai("w1:pA", 7001, "Codex·甲"));
            mgr.Memory.Scan();
            Assert(notices.Count == 0 && Hint(mgr, "ld:3") == null, "门槛 0 = 关闭");
        });

        test("多开时按命令行认各自的虚拟机进程，别的进程一概不算", () =>
        {
            Assert(MemoryWatch.KeyOfVmProcess("Ld9BoxHeadless.exe", @"""C:\leidian\LDPlayer9\Ld9BoxHeadless.exe"" --comment leidian3 --startvm") == "ld:3",
                "按 leidianN 对准自己那台");
            Assert(MemoryWatch.KeyOfVmProcess("Ld9BoxHeadless.exe", "--comment leidian0 --startvm") == "ld:0", "0 号也要认出来");
            Assert(MemoryWatch.KeyOfVmProcess("Ld9BoxHeadless.exe", "--startvm") == null, "认不出第几台就不算");
            Assert(MemoryWatch.KeyOfVmProcess("dnplayer.exe", "index=3") == null, "界面进程不是虚拟机进程");
            Assert(MemoryWatch.KeyOfVmProcess("MuMuNxHeadless.exe", "--vm MuMuPlayer-15.0-1") == null, "MuMu 不管");
            Assert(MemoryWatch.KeyOfVmProcess(null, "leidian1") == null, "读不到进程名不报错");
        });
    }
}
